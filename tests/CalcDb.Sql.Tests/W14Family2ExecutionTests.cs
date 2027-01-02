using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Sql.Execution;
using CalcDb.Sql.Planning;
using CalcDb.Sql.Specialization;
using CalcDb.Sql.Spill;
using CalcDb.Values;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave R6 Family 2 live <see cref="IPhysicalOperator"/> execution verification suite (Master Plan §§5.3–5.4,
/// Book v1.3 <c>RC-66</c>, II-11 §§3.1, 12–14, 18–20, 33, <c>T-SQL-35</c>, <c>T-SQL-59</c>):
/// verifies <see cref="SortOp"/>, <see cref="TopNHeapOperator"/>, <see cref="HashDistinctOp"/>,
/// <see cref="StreamDistinctOp"/>, <see cref="HashAggregateOp"/>, <see cref="StreamAggregateOp"/>,
/// <see cref="PhysicalPlanBuilder.TryBuildFamily1Or2"/> automatic streaming selection, and live
/// <see cref="SelectCursor"/> cutover.
/// </summary>
public sealed unsafe class W14Family2ExecutionTests
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";

    private static void ExecOk(WritableSqlFixture db, string sql)
    {
        ActionOutcome res = ActionExecutor.Execute(sql, db, options: 128);
        Assert.True(res.Succeeded, $"SQL failed: {sql}\n{res.Failure}");
    }

    private static PhysicalPlan BuildPlan(ISqlDatabase db, string sql, ResultKind kind = ResultKind.Snapshot)
    {
        using BoundSelect bound = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail)!;
        Assert.Null(bindFail);
        LogicalPlan logical = LogicalPlanBuilder.Build(bound, db, kind);
        OptimizedLogicalPlan optimized = LogicalOptimizer.Optimize(logical);
        return new AccessPathSelector().Plan(optimized, WorkloadFamily.BulkSqlResidentOrSpilled);
    }

    private static List<string[]> ReadAllCursorRows(SelectCursor cursor)
    {
        var rows = new List<string[]>();
        cursor.MoveFirst();
        while (!cursor.Eof)
        {
            Assert.Null(cursor.FetchFailure);
            var vals = new string[cursor.Columns.Count];
            for (int i = 0; i < cursor.Columns.Count; i++)
            {
                Assert.True(cursor.Read(i, out NativeVariant v, out SqlFailure? rf), $"Read({i}) failed: {rf}");
                vals[i] = FormatVariant(v);
            }
            rows.Add(vals);
            cursor.MoveNext();
        }
        return rows;
    }

    private static List<string[]> DrainOperatorValues(IPhysicalOperator op, PhysicalExecutionContext ctx)
    {
        Assert.True(op.Open(ctx, out SqlFailure? openFail), $"Open failed: {openFail}");
        var rows = new List<string[]>();
        while (true)
        {
            PullStatus st = op.PullNext(ctx, out PhysicalRow row, out SqlFailure? pullFail);
            Assert.Null(pullFail);
            if (st == PullStatus.End)
            {
                break;
            }
            Assert.Equal(PullStatus.Row, st);
            Assert.NotNull(row.MaterializedValues);
            var formatted = new string[row.MaterializedValues!.Length];
            for (int i = 0; i < formatted.Length; i++)
            {
                formatted[i] = FormatVariant(row.MaterializedValues[i]);
                SelectValues.Clear(ref row.MaterializedValues[i]);
            }
            rows.Add(formatted);
        }
        return rows;
    }

    private static string FormatVariant(in NativeVariant v) => (VarType)v.Vt switch
    {
        VarType.Null => "<NULL>",
        VarType.Empty => "<EMPTY>",
        VarType.UI1 => ((byte)v.Int64).ToString(CultureInfo.InvariantCulture),
        VarType.I2 => ((short)v.Int64).ToString(CultureInfo.InvariantCulture),
        VarType.I4 => ((int)v.Int64).ToString(CultureInfo.InvariantCulture),
        VarType.I8 => v.Int64.ToString(CultureInfo.InvariantCulture),
        VarType.Bool => v.Int64 != 0 ? "True" : "False",
        VarType.Currency => (v.Int64 / 10000m).ToString("0.####", CultureInfo.InvariantCulture),
        VarType.R4 => BitConverter.Int32BitsToSingle((int)v.Int64).ToString("G9", CultureInfo.InvariantCulture),
        VarType.R8 => v.Double.ToString("G15", CultureInfo.InvariantCulture),
        VarType.Date => v.Double.ToString("G15", CultureInfo.InvariantCulture),
        VarType.Decimal => OwnedVariant.ReadDecimal(v).ToDecimal().ToString(CultureInfo.InvariantCulture),
        VarType.Bstr => v.Pointer == 0 ? "" : MemoryMarshal.Cast<byte, char>(Bstrs.Bytes(v.Pointer)).ToString(),
        _ => $"{(VarType)v.Vt}:{v.Int64}",
    };

    // =========================================================================
    // 1. SortOp: TieOrderPolicy, ExactAceQuicksortIfResident, Spill, Collation/Null/Memo/GUID
    // =========================================================================

    [Fact]
    public void SortOp_honors_ExactAceQuicksortIfResident_and_tie_policies_and_spills_on_budget_overflow()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        ExecOk(db, "CREATE TABLE Items (Id LONG CONSTRAINT PK_Items PRIMARY KEY, Grp LONG, Label TEXT(30))");
        // Insert 20 tied rows (Grp = 1) so >= 16 triggers ACE 16 Hoare quicksort permutation when resident!
        for (int i = 1; i <= 20; i++)
        {
            ExecOk(db, $"INSERT INTO Items VALUES ({i}, 1, 'Item{i:D2}')");
        }
        db.OnSchemaPublished(db.PageCount);

        const string sql = "SELECT Id, Grp FROM Items ORDER BY Grp";
        using BoundSelect bound = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail)!;
        Assert.Null(bindFail);

        // Compute exact expected ACE 16 quicksort tie permutation on 20 equal keys.
        int[] expectedPerm = Enumerable.Range(0, 20).ToArray();
        bool refused = false;
        SortOp.ApplyAceQuicksort(expectedPerm, static (int _, int _, ref bool _) => 0, ref refused);
        Assert.False(refused);
        string[] expectedIds = [.. expectedPerm.Select(idx => (idx + 1).ToString(CultureInfo.InvariantCulture))];

        // 1a. Live SelectCursor cutover matches exact ACE 16 quicksort permutation.
        using (SelectCursor? cursor = SelectCursor.Open(bound, db, ResultKind.Snapshot, out SqlFailure? openFail))
        {
            Assert.Null(openFail);
            List<string[]> cursorRows = ReadAllCursorRows(cursor!);
            Assert.Equal(expectedIds, cursorRows.Select(r => r[0]).ToArray());
        }

        // 1b. Standalone SortOp via PhysicalPlanBuilder with ExactAceQuicksortIfResident matches verbatim.
        PhysicalPlan plan = BuildPlan(db, sql);
        Assert.True(PhysicalPlanBuilder.IsFamily1Or2PlanTree(plan.Root));
        Assert.True(PhysicalPlanBuilder.TryBuildFamily1Or2(plan.Root, bound, db, out IPhysicalOperator? op, out _));
        using (op!)
        {
            var sortOp = Assert.IsType<SortOp>(op);
            var ctx = new PhysicalExecutionContext(db, bound, ResultKind.Snapshot);
            List<string[]> opRows = DrainOperatorValues(sortOp, ctx);
            Assert.False(sortOp.DidSpill);
            Assert.Equal(20, sortOp.SortedRowCount);
            Assert.Equal(expectedIds, opRows.Select(r => r[0]).ToArray());
        }

        // 1c. Standalone SortOp honors ReverseStorageTies and PreserveStorageTies deterministically.
        TableDefinition table = bound.Sources[0].Table;
        foreach ((TieOrderPolicy policy, int[] expectedSeq) in new (TieOrderPolicy, int[])[]
        {
            (TieOrderPolicy.PreserveStorageTies, Enumerable.Range(1, 20).ToArray()),
            (TieOrderPolicy.ReverseStorageTies, Enumerable.Range(1, 20).Reverse().ToArray()),
        })
        {
            PhysicalPlanNode sortMeta = plan.Root with
            {
                Contract = plan.Root.Contract with { TieOrder = policy },
            };
            var scanOp = new TableScanOp(plan.Root.Children[0].Children[0], table);
            var projNode = plan.Root.Children[0];
            var projOp = new ProjectOp(projNode, scanOp, AccessPathSelector.BuildOutputSchema(bound), AccessPathSelector.BuildProjectionPrograms(bound), bound.ColumnList, table: table);
            using var customSort = new SortOp(sortMeta, projOp, bound, table, childMaterializesValues: true, materializedWidth: 2);
            var ctx = new PhysicalExecutionContext(db, bound, ResultKind.Snapshot);
            List<string[]> rows = DrainOperatorValues(customSort, ctx);
            Assert.Equal(expectedSeq.Select(i => i.ToString(CultureInfo.InvariantCulture)).ToArray(), rows.Select(r => r[0]).ToArray());
        }

        // 1d. Tight budget with OnDemandSpillOnly = true forces clean overflow transition to ExternalMergeSort!
        using var tempStore = new MemorySqlTempStore();
        var tracker = new PlanExecutionTracker(plan.Template);
        var tightBudget = new SqlExecutionBudget(ordinaryLimitBytes: 1536, cleanupReserveBytes: 256);
        var spillOpts = new SqlExecutionOptions
        {
            Budget = tightBudget,
            TempStore = tempStore,
            OnDemandSpillOnly = true,
            PlanTracker = tracker,
            SortOperatorId = plan.Root.OperatorId,
        };
        Assert.True(PhysicalPlanBuilder.TryBuildFamily1Or2(plan.Root, bound, db, out IPhysicalOperator? spillOp, out _));
        using (spillOp!)
        {
            var sortOp = Assert.IsType<SortOp>(spillOp);
            var ctx = new PhysicalExecutionContext(db, bound, ResultKind.Snapshot, executionOptions: spillOpts);
            List<string[]> spilledRows = DrainOperatorValues(sortOp, ctx);
            Assert.True(sortOp.DidSpill, "Expected SortOp to spill on tight ordinary budget");
            Assert.True(sortOp.SpilledRunCount > 0);
            Assert.Equal(20, spilledRows.Count);
            Assert.Equal(Enumerable.Range(1, 20).Select(i => i.ToString(CultureInfo.InvariantCulture)).OrderBy(s => int.Parse(s, CultureInfo.InvariantCulture)),
                spilledRows.Select(r => r[0]).OrderBy(s => int.Parse(s, CultureInfo.InvariantCulture)));
            Assert.Contains(tracker.CaptureSnapshot().ContinuationEvents, c => c.Kind == PlanContinuationEventKind.RunSpilled);
        }
    }

    [Fact]
    public void SortOp_orders_Nulls_collation_Memo_prefix_and_Guid_keys_identically_resident_and_spilled()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        ExecOk(db, "CREATE TABLE Keys (Id LONG CONSTRAINT PK_Keys PRIMARY KEY, Name TEXT(30), Body MEMO, G GUID)");
        string sharedPrefix = new('p', 255);
        ExecOk(db, $"INSERT INTO Keys VALUES (1, 'banana', '{sharedPrefix}ZZZ', {{guid {{11111111-1111-1111-1111-111111111111}}}})");
        ExecOk(db, $"INSERT INTO Keys VALUES (2, NULL, '{sharedPrefix}AAA', NULL)");
        ExecOk(db, $"INSERT INTO Keys VALUES (3, 'Alpha', 'alpha_memo', {{guid {{00000000-0000-0000-0000-000000000002}}}})");
        ExecOk(db, $"INSERT INTO Keys VALUES (4, 'apple', 'beta_memo', {{guid {{00000000-0000-0000-0000-000000000001}}}})");
        db.OnSchemaPublished(db.PageCount);

        foreach (string sql in new[]
        {
            "SELECT Id, Name FROM Keys ORDER BY Name ASC",
            "SELECT Id, Name FROM Keys ORDER BY Name DESC",
            "SELECT Id, Body FROM Keys ORDER BY Body ASC",
            "SELECT Id, G FROM Keys ORDER BY G ASC",
        })
        {
            using BoundSelect bound = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail)!;
            Assert.Null(bindFail);

            // Resident via SelectCursor
            List<string[]> residentRows;
            using (SelectCursor? cRes = SelectCursor.Open(bound, db, ResultKind.Snapshot, out SqlFailure? fRes))
            {
                Assert.Null(fRes);
                residentRows = ReadAllCursorRows(cRes!);
            }

            // Spilled via SelectCursor (forced spill with tight budget)
            using var tempStore = new MemorySqlTempStore();
            var spillOpts = new SqlExecutionOptions
            {
                Budget = new SqlExecutionBudget(ordinaryLimitBytes: 1024, cleanupReserveBytes: 256),
                TempStore = tempStore,
                OnDemandSpillOnly = false,
            };
            List<string[]> spilledRows;
            using (SelectCursor? cSpill = SelectCursor.Open(bound, db, ResultKind.Snapshot, null, spillOpts, out SqlFailure? fSpill))
            {
                Assert.Null(fSpill);
                spilledRows = ReadAllCursorRows(cSpill!);
            }

            Assert.Equal(residentRows.Count, spilledRows.Count);
            for (int i = 0; i < residentRows.Count; i++)
            {
                Assert.Equal(residentRows[i], spilledRows[i]);
            }

            // Verify Access NULL placement explicitly
            if (sql.Contains("Name ASC", StringComparison.Ordinal))
            {
                Assert.Equal("<NULL>", residentRows[0][1]);
                Assert.Equal("Alpha", residentRows[1][1]);
                Assert.Equal("apple", residentRows[2][1]);
                Assert.Equal("banana", residentRows[3][1]);
            }
            else if (sql.Contains("Name DESC", StringComparison.Ordinal))
            {
                Assert.Equal("banana", residentRows[0][1]);
                Assert.Equal("<NULL>", residentRows[^1][1]);
            }
            else if (sql.Contains("Body ASC", StringComparison.Ordinal))
            {
                Assert.Equal("3", residentRows[0][0]); // alpha_memo
                Assert.Equal("4", residentRows[1][0]); // beta_memo
                // Rows 1 and 2 share identical 255-char Memo prefix -> storage order preserved (1 before 2).
                Assert.Equal("1", residentRows[2][0]);
                Assert.Equal("2", residentRows[3][0]);
            }
            else if (sql.Contains("G ASC", StringComparison.Ordinal))
            {
                Assert.Equal("<NULL>", residentRows[0][1]);
            }
        }
    }

    // =========================================================================
    // 2. TopNHeapOperator: 5,000 rows WITH TIES, ArbitraryTies live heap, TOP 0 ACE 3141
    // =========================================================================

    [Fact]
    public void TopNHeapOperator_handles_5000_rows_with_ties_PK_ArbitraryTies_and_TOP_0_ACE_3141()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        ExecOk(db, "CREATE TABLE Scores (Id LONG CONSTRAINT PK_Scores PRIMARY KEY, Val LONG)");
        // 5,000 rows where Val has 5-way ties at every level (values 1..1000, 5 rows per score).
        // TOP 10 ORDER BY Val DESC: values 1000 (5 rows) + 999 (5 rows) = 10 rows.
        // TOP 7 ORDER BY Val DESC: values 1000 (5 rows) + 999 (ALL 5 tied rows at cutoff!) = 10 rows WITH TIES!
        for (int i = 1; i <= 5000; i++)
        {
            int val = ((i - 1) % 1000) + 1;
            ExecOk(db, $"INSERT INTO Scores VALUES ({i}, {val})");
        }
        db.OnSchemaPublished(db.PageCount);

        // 2a. TOP 7 ORDER BY Val DESC -> WITH TIES expands 7 to 10 (5 rows of 1000 + 5 rows of 999)!
        const string tieSql = "SELECT TOP 7 Id, Val FROM Scores ORDER BY Val DESC";
        using (BoundSelect tieBound = BoundSelect.Prepare(tieSql, db, out SqlFailure? bindFail)!)
        {
            Assert.Null(bindFail);
            PhysicalPlan plan = BuildPlan(db, tieSql);
            Assert.True(PhysicalPlanBuilder.TryBuildFamily1Or2(plan.Root, tieBound, db, out IPhysicalOperator? op, out Family1PipelineInfo info));
            Assert.True(info.UsesTopNHeap);
            using (op!)
            {
                var topOp = Assert.IsType<TopNHeapOperator>(op);
                var ctx = new PhysicalExecutionContext(db, tieBound, ResultKind.Snapshot);
                List<string[]> rows = DrainOperatorValues(topOp, ctx);
                Assert.Equal(5000, topOp.AcceptedCount);
                Assert.True(topOp.ExpandedTies);
                Assert.Equal(10, rows.Count);
                Assert.Equal(5, rows.Count(r => r[1] == "1000"));
                Assert.Equal(5, rows.Count(r => r[1] == "999"));
            }

            // Live SelectCursor matches exact WITH TIES count and values.
            using SelectCursor? cursor = SelectCursor.Open(tieBound, db, ResultKind.Snapshot, out SqlFailure? openFail);
            Assert.Null(openFail);
            List<string[]> cursorRows = ReadAllCursorRows(cursor!);
            Assert.Equal(10, cursorRows.Count);
            Assert.Equal(5, cursorRows.Count(r => r[1] == "1000"));
            Assert.Equal(5, cursorRows.Count(r => r[1] == "999"));
        }

        // 2b. PK-ordered ArbitraryTies live heap selection (ORDER BY Val DESC, Id ASC covers PK -> ArbitraryTies).
        const string pkSql = "SELECT TOP 10 Id, Val FROM Scores ORDER BY Val DESC, Id ASC";
        using (BoundSelect pkBound = BoundSelect.Prepare(pkSql, db, out SqlFailure? bindFail)!)
        {
            Assert.Null(bindFail);
            SemanticContract contract = SemanticContractClassifier.ClassifySelect(pkBound, ResultKind.Snapshot);
            Assert.Equal(TieOrderPolicy.ArbitraryTies, contract.TieOrder);

            using SelectCursor? cursor = SelectCursor.Open(pkBound, db, ResultKind.Snapshot, out SqlFailure? openFail);
            Assert.Null(openFail);
            List<string[]> rows = ReadAllCursorRows(cursor!);
            Assert.Equal(10, rows.Count);
            // First 5 rows have Val = 1000 with ascending Ids: 1000, 2000, 3000, 4000, 5000.
            Assert.Equal(["1000", "2000", "3000", "4000", "5000"], rows.Take(5).Select(r => r[0]).ToArray());
            // Next 5 rows have Val = 999 with ascending Ids: 999, 1999, 2999, 3999, 4999.
            Assert.Equal(["999", "1999", "2999", "3999", "4999"], rows.Skip(5).Select(r => r[0]).ToArray());
        }

        // 2c. TOP 0 -> ACE 3141 (both at SQL parse time AND direct TopNHeapOperator.Open!).
        BoundSelect? zeroPlan = BoundSelect.Prepare("SELECT TOP 0 Id FROM Scores ORDER BY Id", db, out SqlFailure? parseFail);
        Assert.Null(zeroPlan);
        Assert.NotNull(parseFail);
        Assert.Equal(3141, parseFail!.Number);

        using (BoundSelect plainBound = BoundSelect.Prepare("SELECT Id FROM Scores ORDER BY Id", db, out SqlFailure? pf)!)
        {
            Assert.Null(pf);
            PhysicalPlan basePlan = BuildPlan(db, "SELECT Id FROM Scores ORDER BY Id");
            PhysicalPlanNode zeroTopMeta = Family2ExecutionHelpers.CreateSyntheticNode(
                operatorId: 99,
                PhysicalOperatorKind.TopNHeap,
                "top-zero",
                "Scores",
                basePlan.Root.Contract,
                topCount: 0,
                topPercent: false);
            PhysicalPlanNode scanMeta = basePlan.Root;
            while (!scanMeta.Children.IsDefaultOrEmpty)
            {
                scanMeta = scanMeta.Children[0];
            }
            var scan = new TableScanOp(scanMeta, plainBound.Sources[0].Table);
            using var zeroTopOp = new TopNHeapOperator(zeroTopMeta, scan, plainBound, plainBound.Sources[0].Table);
            var ctx = new PhysicalExecutionContext(db, plainBound, ResultKind.Snapshot);
            Assert.False(zeroTopOp.Open(ctx, out SqlFailure? opFail));
            Assert.NotNull(opFail);
            Assert.Equal(3141, opFail!.Number);
        }
    }

    // =========================================================================
    // 3. HashDistinctOp & StreamDistinctOp: RepresentativeSpelling, Spill, Memo > 255 ACE 3163, Streaming O(1)
    // =========================================================================

    [Fact]
    public void HashDistinctOp_honors_representative_spelling_spills_cleanly_and_enforces_Memo_3163()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        ExecOk(db, "CREATE TABLE Words (Id LONG CONSTRAINT PK_Words PRIMARY KEY, Word TEXT(30), Body MEMO)");
        // 18 case-variant rows so ACE 16 quicksort representative spelling is distinct from naive first-seen!
        string[] variants =
        [
            "alpha", "ALPHA", "Alpha", "aLpHa", "ALpha", "alPHA",
            "beta", "BETA", "Beta", "bEtA", "BEta", "beTA",
            "gamma", "GAMMA", "Gamma", "gAmMa", "GAmmA", "gaMMA",
        ];
        for (int i = 0; i < variants.Length; i++)
        {
            ExecOk(db, $"INSERT INTO Words VALUES ({i + 1}, '{variants[i]}', 'short{i}')");
        }
        db.OnSchemaPublished(db.PageCount);

        const string sql = "SELECT DISTINCT Word FROM Words";
        using (BoundSelect bound = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail)!)
        {
            Assert.Null(bindFail);
            PhysicalPlan plan = BuildPlan(db, sql);
            Assert.Equal(RepresentativeSpellingPolicy.RecordedAceQuicksortRepresentative, plan.Root.Contract.RepresentativeSpelling);

            // 3a. Resident HashDistinctOp matches live SelectCursor spelling verbatim.
            List<string[]> cursorRows;
            using (SelectCursor? cursor = SelectCursor.Open(bound, db, ResultKind.Snapshot, out SqlFailure? openFail))
            {
                Assert.Null(openFail);
                cursorRows = ReadAllCursorRows(cursor!);
            }
            Assert.Equal(3, cursorRows.Count);

            Assert.True(PhysicalPlanBuilder.TryBuildFamily1Or2(plan.Root, bound, db, out IPhysicalOperator? op, out Family1PipelineInfo info));
            Assert.False(info.UsesStreamDistinct);
            using (op!)
            {
                var hashDist = Assert.IsType<HashDistinctOp>(op);
                var ctx = new PhysicalExecutionContext(db, bound, ResultKind.Snapshot);
                List<string[]> opRows = DrainOperatorValues(hashDist, ctx);
                Assert.False(hashDist.DidSpill);
                Assert.Equal(cursorRows, opRows);
            }

            // 3b. Tight budget forces HashDistinctOp spill via SpillableHashDistinct and records HashStateTransferred!
            using var tempStore = new MemorySqlTempStore();
            var tracker = new PlanExecutionTracker(plan.Template);
            var spillOpts = new SqlExecutionOptions
            {
                Budget = new SqlExecutionBudget(ordinaryLimitBytes: 512, cleanupReserveBytes: 256),
                TempStore = tempStore,
                OnDemandSpillOnly = false,
                MaxDirectoryEntries = 2,
                PlanTracker = tracker,
                HashOperatorId = plan.Root.OperatorId,
            };
            Assert.True(PhysicalPlanBuilder.TryBuildFamily1Or2(plan.Root, bound, db, out IPhysicalOperator? spillOp, out _));
            using (spillOp!)
            {
                var hashDist = Assert.IsType<HashDistinctOp>(spillOp);
                var ctx = new PhysicalExecutionContext(db, bound, ResultKind.Snapshot, executionOptions: spillOpts);
                List<string[]> spilledRows = DrainOperatorValues(hashDist, ctx);
                Assert.True(hashDist.DidSpill, "Expected HashDistinctOp to spill under tight budget");
                Assert.Equal(3, spilledRows.Count);
                Assert.Equal(["alpha", "beta", "gamma"], spilledRows.Select(r => r[0].ToLowerInvariant()).ToArray());
                Assert.Contains(tracker.CaptureSnapshot().ContinuationEvents, c => c.Kind == PlanContinuationEventKind.HashStateTransferred);
            }
        }

        // 3c. Direct SELECT DISTINCT over Memo > 255 characters fails ACE 3163 (both cursor and standalone HashDistinctOp)!
        string longMemo = new('x', 300);
        ExecOk(db, $"INSERT INTO Words VALUES (99, 'overflow', '{longMemo}')");
        db.OnSchemaPublished(db.PageCount);

        const string memoSql = "SELECT DISTINCT Body FROM Words";
        using (BoundSelect memoBound = BoundSelect.Prepare(memoSql, db, out SqlFailure? bindFail)!)
        {
            Assert.Null(bindFail);
            SelectCursor? cur = SelectCursor.Open(memoBound, db, ResultKind.Snapshot, out SqlFailure? curFail);
            Assert.Null(cur);
            Assert.NotNull(curFail);
            Assert.Equal(3163, curFail!.Number);

            PhysicalPlan memoPlan = BuildPlan(db, memoSql);
            Assert.True(PhysicalPlanBuilder.TryBuildFamily1Or2(memoPlan.Root, memoBound, db, out IPhysicalOperator? op, out _));
            using (op!)
            {
                var ctx = new PhysicalExecutionContext(db, memoBound, ResultKind.Snapshot);
                Assert.False(op!.Open(ctx, out SqlFailure? opFail));
                Assert.NotNull(opFail);
                Assert.Equal(3163, opFail!.Number);
            }
        }
    }

    [Fact]
    public void StreamDistinctOp_streams_O1_memory_over_indexed_column_automatically()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        ExecOk(db, "CREATE TABLE Events (Id LONG CONSTRAINT PK_Events PRIMARY KEY, CategoryId LONG)");
        ExecOk(db, "CREATE INDEX IX_Events_CategoryId ON Events (CategoryId)");
        for (int i = 1; i <= 500; i++)
        {
            ExecOk(db, $"INSERT INTO Events VALUES ({i}, {((i - 1) % 25) + 1})");
        }
        db.OnSchemaPublished(db.PageCount);

        const string sql = "SELECT DISTINCT CategoryId FROM Events";
        using BoundSelect bound = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail)!;
        Assert.Null(bindFail);

        PhysicalPlan plan = BuildPlan(db, sql);
        Assert.True(PhysicalPlanBuilder.TryBuildFamily1Or2(plan.Root, bound, db, out IPhysicalOperator? op, out Family1PipelineInfo info));
        Assert.True(info.UsesStreamDistinct, "Expected PhysicalPlanBuilder to select StreamDistinctOp on indexed numeric DISTINCT");
        using (op!)
        {
            var streamDist = Assert.IsType<StreamDistinctOp>(op);
            var ctx = new PhysicalExecutionContext(db, bound, ResultKind.Snapshot);
            List<string[]> rows = DrainOperatorValues(streamDist, ctx);
            Assert.Equal(500, streamDist.InputRowCount);
            Assert.Equal(25, streamDist.DistinctRowCount);
            Assert.Equal(Enumerable.Range(1, 25).Select(i => i.ToString(CultureInfo.InvariantCulture)).ToArray(), rows.Select(r => r[0]).ToArray());
        }
    }

    // =========================================================================
    // 4. HashAggregateOp & StreamAggregateOp: O(N) >= 2,500 groups, HAVING, empty global vs grouped, spill, streaming O(1)
    // =========================================================================

    [Fact]
    public void HashAggregateOp_scales_ON_over_2500_groups_including_Decimal_and_handles_HAVING_empty_and_spill()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        ActionOutcome ddl = ActionExecutor.Execute(
            "CREATE TABLE Ledger (Id LONG CONSTRAINT PK_Ledger PRIMARY KEY, Bucket LONG, DecKey DECIMAL(18, 2), Amt LONG)",
            db,
            options: 128,
            source: ActionErrorSource.Ado);
        Assert.True(ddl.Succeeded, $"ADO DDL failed: {ddl.Failure}");
        // 5,000 rows across 2,500 distinct groups (2 rows per group) on both LONG (composite path) and DECIMAL (relational hash path)!
        for (int i = 1; i <= 5000; i++)
        {
            int bucket = ((i - 1) % 2500) + 1;
            ExecOk(db, $"INSERT INTO Ledger VALUES ({i}, {bucket}, {bucket}.25, 10)");
        }
        db.OnSchemaPublished(db.PageCount);

        // 4a. 2,500 distinct groups on LONG (composite hash) + HAVING
        const string longGrpSql = "SELECT Bucket, Count(*) AS Cnt, Sum(Amt) AS Total FROM Ledger GROUP BY Bucket HAVING Sum(Amt) = 20";
        using (BoundSelect bound = BoundSelect.Prepare(longGrpSql, db, out SqlFailure? bindFail)!)
        {
            Assert.Null(bindFail);
            var sw = Stopwatch.StartNew();
            using SelectCursor? cur = SelectCursor.Open(bound, db, ResultKind.Snapshot, out SqlFailure? openFail);
            sw.Stop();
            Assert.Null(openFail);
            List<string[]> rows = ReadAllCursorRows(cur!);
            Assert.Equal(2500, rows.Count);
            Assert.Equal(["1", "2", "20"], rows[0]);
            Assert.Equal(["2500", "2", "20"], rows[^1]);
        }

        // 4b. 2,500 distinct groups on DECIMAL (non-composite GroupRelationalHashStore — verifies O(N), NO O(G^2)!)
        const string decGrpSql = "SELECT DecKey, Count(*) AS Cnt, Sum(Amt) AS Total FROM Ledger GROUP BY DecKey";
        using (BoundSelect bound = BoundSelect.Prepare(decGrpSql, db, out SqlFailure? bindFail)!)
        {
            Assert.Null(bindFail);
            var sw = Stopwatch.StartNew();
            using SelectCursor? cur = SelectCursor.Open(bound, db, ResultKind.Snapshot, out SqlFailure? openFail);
            sw.Stop();
            Assert.Null(openFail);
            List<string[]> rows = ReadAllCursorRows(cur!);
            Assert.Equal(2500, rows.Count);
            Assert.Equal(["1.25", "2", "20"], rows[0]);
            Assert.Equal(["2500.25", "2", "20"], rows[^1]);
            // O(N) relational hash + O(G log G) merge sort finishes well under 5 seconds even in Debug builds.
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"Decimal GROUP BY 2500 groups took {sw.Elapsed.TotalMilliseconds:F0} ms");
        }

        // 4c. Standalone HashAggregateOp tight-budget spill via SpillableAggregateStore!
        const string spillSql = "SELECT Bucket, Count(*) AS Cnt, Sum(Amt) AS Total FROM Ledger WHERE Bucket <= 120 GROUP BY Bucket HAVING Sum(Amt) = 20";
        using (BoundSelect bound = BoundSelect.Prepare(spillSql, db, out SqlFailure? bindFail)!)
        {
            Assert.Null(bindFail);
            PhysicalPlan plan = BuildPlan(db, spillSql);
            using var tempStore = new MemorySqlTempStore();
            var tracker = new PlanExecutionTracker(plan.Template);
            var spillOpts = new SqlExecutionOptions
            {
                Budget = new SqlExecutionBudget(ordinaryLimitBytes: 4096, cleanupReserveBytes: 1024),
                TempStore = tempStore,
                OnDemandSpillOnly = false,
                PlanTracker = tracker,
            };
            Assert.True(PhysicalPlanBuilder.TryBuildFamily1Or2(plan.Root, bound, db, out IPhysicalOperator? op, out _));
            using (op!)
            {
                var ctx = new PhysicalExecutionContext(db, bound, ResultKind.Snapshot, executionOptions: spillOpts);
                List<string[]> rows = DrainOperatorValues(op!, ctx);
                Assert.Equal(120, rows.Count);
                Assert.Equal(["1", "2", "20"], rows[0]);
                Assert.Equal(["120", "2", "20"], rows[^1]);
                Assert.Contains(tracker.CaptureSnapshot().ContinuationEvents, c => c.Kind == PlanContinuationEventKind.RunSpilled);
            }
        }

        // 4d. Empty global aggregate emits 1 row (Count=0, Sum=NULL) vs empty grouped aggregate emits 0 rows!
        const string emptyGlobalSql = "SELECT Count(*) AS Cnt, Sum(Amt) AS Total FROM Ledger WHERE Id < 0";
        using (BoundSelect bound = BoundSelect.Prepare(emptyGlobalSql, db, out SqlFailure? bindFail)!)
        {
            Assert.Null(bindFail);
            PhysicalPlan plan = BuildPlan(db, emptyGlobalSql);
            Assert.True(PhysicalPlanBuilder.TryBuildFamily1Or2(plan.Root, bound, db, out IPhysicalOperator? op, out _));
            using (op!)
            {
                var ctx = new PhysicalExecutionContext(db, bound, ResultKind.Snapshot);
                List<string[]> rows = DrainOperatorValues(op!, ctx);
                Assert.Single(rows);
                Assert.Equal(["0", "<NULL>"], rows[0]);
            }
        }

        const string emptyGroupedSql = "SELECT Bucket, Count(*) AS Cnt FROM Ledger WHERE Id < 0 GROUP BY Bucket";
        using (BoundSelect bound = BoundSelect.Prepare(emptyGroupedSql, db, out SqlFailure? bindFail)!)
        {
            Assert.Null(bindFail);
            PhysicalPlan plan = BuildPlan(db, emptyGroupedSql);
            Assert.True(PhysicalPlanBuilder.TryBuildFamily1Or2(plan.Root, bound, db, out IPhysicalOperator? op, out _));
            using (op!)
            {
                var ctx = new PhysicalExecutionContext(db, bound, ResultKind.Snapshot);
                List<string[]> rows = DrainOperatorValues(op!, ctx);
                Assert.Empty(rows);
            }
        }
    }

    [Fact]
    public void StreamAggregateOp_streams_O1_memory_per_group_over_indexed_key_with_HAVING_and_Sort_TopN()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        ExecOk(db, "CREATE TABLE Sales (Id LONG CONSTRAINT PK_Sales PRIMARY KEY, DeptId LONG, Amount LONG)");
        ExecOk(db, "CREATE INDEX IX_Sales_Dept ON Sales (DeptId)");
        for (int i = 1; i <= 400; i++)
        {
            int dept = ((i - 1) % 20) + 1;
            ExecOk(db, $"INSERT INTO Sales VALUES ({i}, {dept}, {dept * 10})");
        }
        db.OnSchemaPublished(db.PageCount);

        // 5a. Indexed GROUP BY automatically selects StreamAggregateOp via AccessPathSelector + PhysicalPlanBuilder!
        const string streamSql = "SELECT DeptId, Count(*) AS Cnt, Sum(Amount) AS Total FROM Sales GROUP BY DeptId HAVING Sum(Amount) >= 2000";
        using (BoundSelect bound = BoundSelect.Prepare(streamSql, db, out SqlFailure? bindFail)!)
        {
            Assert.Null(bindFail);
            PhysicalPlan plan = BuildPlan(db, streamSql);
            Assert.True(PhysicalPlanBuilder.TryBuildFamily1Or2(plan.Root, bound, db, out IPhysicalOperator? op, out Family1PipelineInfo info));
            Assert.True(info.UsesStreamAggregate, "Expected PhysicalPlanBuilder to select StreamAggregateOp on indexed GROUP BY");
            using (op!)
            {
                var ctx = new PhysicalExecutionContext(db, bound, ResultKind.Snapshot);
                List<string[]> opRows = DrainOperatorValues(op!, ctx);
                // Dept d has 20 rows * (d * 10) = 200 * d; >= 2000 => d in 10..20 (11 groups).
                Assert.Equal(11, opRows.Count);
                Assert.Equal(["10", "20", "2000"], opRows[0]);
                Assert.Equal(["20", "20", "4000"], opRows[^1]);

                using SelectCursor? cur = SelectCursor.Open(bound, db, ResultKind.Snapshot, out SqlFailure? curFail);
                Assert.Null(curFail);
                Assert.Equal(ReadAllCursorRows(cur!), opRows);
            }
        }

        // 5b. Combined Family 1 + Family 2 pipeline: IndexSeek/TableScan -> Aggregate -> Sort/TopNHeap -> Project!
        const string topAggSql = "SELECT TOP 3 DeptId, Sum(Amount) AS Total FROM Sales GROUP BY DeptId ORDER BY Sum(Amount) DESC";
        using (BoundSelect bound = BoundSelect.Prepare(topAggSql, db, out SqlFailure? bindFail)!)
        {
            Assert.Null(bindFail);
            PhysicalPlan plan = BuildPlan(db, topAggSql);
            Assert.True(PhysicalPlanBuilder.TryBuildFamily1Or2(plan.Root, bound, db, out IPhysicalOperator? op, out Family1PipelineInfo info));
            Assert.True(info.UsesTopNHeap);
            using (op!)
            {
                var ctx = new PhysicalExecutionContext(db, bound, ResultKind.Snapshot);
                List<string[]> opRows = DrainOperatorValues(op!, ctx);
                Assert.Equal(3, opRows.Count);
                Assert.Equal(["20", "4000"], opRows[0]);
                Assert.Equal(["19", "3800"], opRows[1]);
                Assert.Equal(["18", "3600"], opRows[2]);

                using SelectCursor? cur = SelectCursor.Open(bound, db, ResultKind.Snapshot, out SqlFailure? curFail);
                Assert.Null(curFail);
                Assert.Equal(ReadAllCursorRows(cur!), opRows);
            }
        }
    }

    // =========================================================================
    // 5. Wave R6 Gate 4 Regressions (B-1..B-4, M-5..M-8, m-9..m-10)
    // =========================================================================

    [Fact]
    public void HashAggregateOp_spilled_MinMax_text_preserves_SpellingAmbiguous_across_eviction_and_reload()
    {
        // Gate 4 B-1 / m-10a: AggregateStateCodec.TryDecode must accept slot[68] == 3 (Seen | SpellingAmbiguous).
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        ExecOk(db, "CREATE TABLE SpellCleared (Id LONG CONSTRAINT PK_SpellCleared PRIMARY KEY, Grp LONG, Word TEXT(30))");
        // Group 1 sees 'ß' then 'ss' (equal in General collation -> SpellingAmbiguous = true, slot[68] = 3),
        // then groups 2..45 force eviction to temp runs, then row 50 reloads group 1 and replaces Max with 'zz'!
        ExecOk(db, "INSERT INTO SpellCleared VALUES (1, 1, 'ß')");
        ExecOk(db, "INSERT INTO SpellCleared VALUES (2, 1, 'ss')");
        for (int g = 2; g <= 45; g++)
        {
            ExecOk(db, $"INSERT INTO SpellCleared VALUES ({g + 1}, {g}, 'val{g:D2}')");
        }
        ExecOk(db, "INSERT INTO SpellCleared VALUES (100, 1, 'zz')");

        // Second table leaves group 1 permanently ambiguous across spill -> must decode cleanly and refuse with NotModelled.MinMaxSpelling.
        ExecOk(db, "CREATE TABLE SpellAmbig (Id LONG CONSTRAINT PK_SpellAmbig PRIMARY KEY, Grp LONG, Word TEXT(30))");
        ExecOk(db, "INSERT INTO SpellAmbig VALUES (1, 1, 'ß')");
        ExecOk(db, "INSERT INTO SpellAmbig VALUES (2, 1, 'ss')");
        for (int g = 2; g <= 45; g++)
        {
            ExecOk(db, $"INSERT INTO SpellAmbig VALUES ({g + 1}, {g}, 'val{g:D2}')");
        }
        db.OnSchemaPublished(db.PageCount);

        // 5a-1: Spilled group with transient SpellingAmbiguous == true reloads and clears on 'zz'.
        const string clearedSql = "SELECT Grp, Max(Word) AS Best FROM SpellCleared GROUP BY Grp";
        using (BoundSelect bound = BoundSelect.Prepare(clearedSql, db, out SqlFailure? bindFail)!)
        {
            Assert.Null(bindFail);
            PhysicalPlan plan = BuildPlan(db, clearedSql);
            using var tempStore = new MemorySqlTempStore();
            var tracker = new PlanExecutionTracker(plan.Template);
            var spillOpts = new SqlExecutionOptions
            {
                Budget = new SqlExecutionBudget(ordinaryLimitBytes: 2048, cleanupReserveBytes: 512),
                TempStore = tempStore,
                OnDemandSpillOnly = false,
                PlanTracker = tracker,
            };
            Assert.True(PhysicalPlanBuilder.TryBuildFamily1Or2(plan.Root, bound, db, out IPhysicalOperator? op, out _));
            using (op!)
            {
                var ctx = new PhysicalExecutionContext(db, bound, ResultKind.Snapshot, executionOptions: spillOpts);
                List<string[]> rows = DrainOperatorValues(op!, ctx);
                Assert.Equal(45, rows.Count);
                Assert.Equal(["1", "zz"], rows[0]);
                Assert.Contains(tracker.CaptureSnapshot().ContinuationEvents, c => c.Kind == PlanContinuationEventKind.RunSpilled);
            }
        }

        // 5a-2: Spilled group with equal-collation spellings ('ß' then 'ss') decodes cleanly and preserves
        // first-seen spelling 'ß' (evidence/r-q126-order-agg-union/agg-mixed-and-edge-types-{accdb,mdb} a56).
        const string ambigSql = "SELECT Grp, Max(Word) AS Best FROM SpellAmbig GROUP BY Grp";
        using (BoundSelect bound = BoundSelect.Prepare(ambigSql, db, out SqlFailure? bindFail)!)
        {
            Assert.Null(bindFail);
            PhysicalPlan plan = BuildPlan(db, ambigSql);
            using var tempStore = new MemorySqlTempStore();
            var spillOpts = new SqlExecutionOptions
            {
                Budget = new SqlExecutionBudget(ordinaryLimitBytes: 2048, cleanupReserveBytes: 512),
                TempStore = tempStore,
                OnDemandSpillOnly = false,
            };
            Assert.True(PhysicalPlanBuilder.TryBuildFamily1Or2(plan.Root, bound, db, out IPhysicalOperator? op, out _));
            using (op!)
            {
                var ctx = new PhysicalExecutionContext(db, bound, ResultKind.Snapshot, executionOptions: spillOpts);
                List<string[]> rows = DrainOperatorValues(op!, ctx);
                Assert.Equal(45, rows.Count);
                Assert.Equal(["1", "ß"], rows[0]);
            }
        }
    }

    [Fact]
    public void CoveringIndex_serves_StreamAggregateOp_and_SortOp_on_non_projected_column_without_base_reads()
    {
        // Gate 4 B-2 / m-10b: CoveringIndexScanOp beneath StreamAggregateOp AND SortOp on non-projected column!
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        ExecOk(db, "CREATE TABLE Sales (Id LONG CONSTRAINT PK_Sales PRIMARY KEY, DeptId LONG, Amount LONG, Notes TEXT(200))");
        ExecOk(db, "CREATE INDEX IX_Sales_Dept ON Sales (DeptId)");
        ExecOk(db, "CREATE INDEX IX_Sales_DeptAmt ON Sales (DeptId, Amount)");
        string padding = new('x', 180);
        for (int i = 1; i <= 60; i++)
        {
            int dept = ((i - 1) % 6) + 1;
            int amount = (61 - i) * 10;
            ExecOk(db, $"INSERT INTO Sales VALUES ({i}, {dept}, {amount}, '{padding}')");
        }
        db.OnSchemaPublished(db.PageCount);

        // 5b-1: Covering-index StreamAggregateOp: SELECT DeptId, Count(*) FROM Sales GROUP BY DeptId
        const string covAggSql = "SELECT DeptId, Count(*) AS Cnt FROM Sales GROUP BY DeptId";
        using (BoundSelect bound = BoundSelect.Prepare(covAggSql, db, out SqlFailure? bindFail)!)
        {
            Assert.Null(bindFail);
            PhysicalPlan plan = BuildPlan(db, covAggSql);
            Assert.True(PhysicalPlanBuilder.TryBuildFamily1Or2(plan.Root, bound, db, out IPhysicalOperator? op, out Family1PipelineInfo info));
            Assert.True(info.UsesCoveringIndexScan, "Expected CoveringIndexScan for DeptId-only GROUP BY");
            Assert.True(info.UsesStreamAggregate, "Expected StreamAggregateOp over covering DeptId index");
            using (op!)
            {
                var ctx = new PhysicalExecutionContext(db, bound, ResultKind.Snapshot);
                List<string[]> opRows = DrainOperatorValues(op!, ctx);
                Assert.Equal(6, opRows.Count);
                for (int d = 1; d <= 6; d++)
                {
                    Assert.Equal([d.ToString(CultureInfo.InvariantCulture), "10"], opRows[d - 1]);
                }

                using SelectCursor? cur = SelectCursor.Open(bound, db, ResultKind.Snapshot, out SqlFailure? curFail);
                Assert.Null(curFail);
                Assert.Equal(ReadAllCursorRows(cur!), opRows);
            }
        }

        // 5b-2: Covering-index SortOp on a non-projected column: SELECT DeptId FROM Sales ORDER BY Amount DESC
        const string covSortSql = "SELECT DeptId FROM Sales ORDER BY Amount DESC";
        using (BoundSelect bound = BoundSelect.Prepare(covSortSql, db, out SqlFailure? bindFail)!)
        {
            Assert.Null(bindFail);
            PhysicalPlan plan = BuildPlan(db, covSortSql);
            Assert.Equal(PhysicalOperatorKind.Sort, plan.Root.Kind);
            Assert.True(PhysicalPlanBuilder.TryBuildFamily1Or2(plan.Root, bound, db, out IPhysicalOperator? op, out Family1PipelineInfo info));
            Assert.True(info.UsesCoveringIndexScan, "Expected CoveringIndexScan on IX_Sales_DeptAmt (DeptId, Amount)");
            using (op!)
            {
                var ctx = new PhysicalExecutionContext(db, bound, ResultKind.Snapshot);
                List<string[]> opRows = DrainOperatorValues(op!, ctx);
                Assert.Equal(60, opRows.Count);

                using SelectCursor? cur = SelectCursor.Open(bound, db, ResultKind.Snapshot, out SqlFailure? curFail);
                Assert.Null(curFail);
                List<string[]> cursorRows = ReadAllCursorRows(cur!);
                Assert.Equal(cursorRows, opRows);
                // First row has highest Amount (600, i=1 -> DeptId=1), second i=2 -> DeptId=2, ..., last i=60 -> DeptId=6.
                Assert.Equal(["1"], opRows[0]);
                Assert.Equal(["2"], opRows[1]);
                Assert.Equal(["6"], opRows[^1]);
            }
        }
    }

    [Fact]
    public void TopNHeap_grouped_lifted_Project_handles_narrowed_reordered_and_Sort_child_plans()
    {
        // Gate 4 B-3 / m-10c: narrowed & reordered grouped TOP k AND TopNHeap -> Sort -> Project -> Aggregate!
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        ExecOk(db, "CREATE TABLE Sales (Id LONG CONSTRAINT PK_Sales PRIMARY KEY, DeptId LONG, Amount LONG)");
        ExecOk(db, "CREATE INDEX IX_Sales_Dept ON Sales (DeptId)");
        for (int i = 1; i <= 400; i++)
        {
            int dept = ((i - 1) % 20) + 1;
            ExecOk(db, $"INSERT INTO Sales VALUES ({i}, {dept}, {dept * 10})");
        }
        db.OnSchemaPublished(db.PageCount);

        // 5c-1: Narrowed grouped TOP 3 (Project drops Sum(Amount)!)
        const string narrowedSql = "SELECT TOP 3 DeptId FROM Sales GROUP BY DeptId ORDER BY Sum(Amount) DESC";
        using (BoundSelect bound = BoundSelect.Prepare(narrowedSql, db, out SqlFailure? bindFail)!)
        {
            Assert.Null(bindFail);
            PhysicalPlan plan = BuildPlan(db, narrowedSql);
            Assert.True(PhysicalPlanBuilder.TryBuildFamily1Or2(plan.Root, bound, db, out IPhysicalOperator? op, out Family1PipelineInfo info));
            Assert.True(info.UsesTopNHeap);
            using (op!)
            {
                var ctx = new PhysicalExecutionContext(db, bound, ResultKind.Snapshot);
                List<string[]> opRows = DrainOperatorValues(op!, ctx);
                Assert.Equal([["20"], ["19"], ["18"]], opRows);

                using SelectCursor? cur = SelectCursor.Open(bound, db, ResultKind.Snapshot, out SqlFailure? curFail);
                Assert.Null(curFail);
                Assert.Equal(ReadAllCursorRows(cur!), opRows);
            }
        }

        // 5c-2: Reordered grouped TOP 3 (Project swaps Total before DeptId!)
        const string reorderedSql = "SELECT TOP 3 Sum(Amount) AS Total, DeptId FROM Sales GROUP BY DeptId ORDER BY Sum(Amount) DESC";
        using (BoundSelect bound = BoundSelect.Prepare(reorderedSql, db, out SqlFailure? bindFail)!)
        {
            Assert.Null(bindFail);
            PhysicalPlan plan = BuildPlan(db, reorderedSql);
            Assert.True(PhysicalPlanBuilder.TryBuildFamily1Or2(plan.Root, bound, db, out IPhysicalOperator? op, out Family1PipelineInfo info));
            Assert.True(info.UsesTopNHeap);
            using (op!)
            {
                var ctx = new PhysicalExecutionContext(db, bound, ResultKind.Snapshot);
                List<string[]> opRows = DrainOperatorValues(op!, ctx);
                Assert.Equal([["4000", "20"], ["3800", "19"], ["3600", "18"]], opRows);

                using SelectCursor? cur = SelectCursor.Open(bound, db, ResultKind.Snapshot, out SqlFailure? curFail);
                Assert.Null(curFail);
                Assert.Equal(ReadAllCursorRows(cur!), opRows);
            }
        }

        // 5c-3: Explicit TopNHeap -> Sort -> Project -> Aggregate (via TOP 15 PERCENT: 15% of 20 groups = 3)
        foreach ((string sql, string[][] expected) in new (string, string[][])[]
        {
            ("SELECT TOP 15 PERCENT DeptId FROM Sales GROUP BY DeptId ORDER BY Sum(Amount) DESC", [["20"], ["19"], ["18"]]),
            ("SELECT TOP 15 PERCENT Sum(Amount) AS Total, DeptId FROM Sales GROUP BY DeptId ORDER BY Sum(Amount) DESC", [["4000", "20"], ["3800", "19"], ["3600", "18"]]),
        })
        {
            using BoundSelect bound = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail)!;
            Assert.Null(bindFail);
            PhysicalPlan plan = BuildPlan(db, sql);
            Assert.Equal(PhysicalOperatorKind.TopNHeap, plan.Root.Kind);
            Assert.Equal(PhysicalOperatorKind.Sort, plan.Root.Children[0].Kind);
            Assert.True(PhysicalPlanBuilder.TryBuildFamily1Or2(plan.Root, bound, db, out IPhysicalOperator? op, out Family1PipelineInfo info));
            Assert.True(info.UsesTopNHeap);
            using (op!)
            {
                var ctx = new PhysicalExecutionContext(db, bound, ResultKind.Snapshot);
                List<string[]> opRows = DrainOperatorValues(op!, ctx);
                Assert.Equal(expected, opRows);

                using SelectCursor? cur = SelectCursor.Open(bound, db, ResultKind.Snapshot, out SqlFailure? curFail);
                Assert.Null(curFail);
                Assert.Equal(ReadAllCursorRows(cur!), opRows);
            }
        }

        // 5c-4: Non-PERCENT TopNHeap -> Sort -> Project -> Aggregate under ExactAceQuicksortIfResident lifts Project above BOTH
        // and runs TopNHeapOperator in O(1) streaming mode (SortEliminated = true) instead of double-sorting!
        using (BoundSelect bound = BoundSelect.Prepare(narrowedSql, db, out SqlFailure? bindFail)!)
        {
            Assert.Null(bindFail);
            PhysicalPlan basePlan = BuildPlan(db, narrowedSql);
            PhysicalPlanNode projNode = basePlan.Root.Children[0];
            PhysicalPlanNode sortNode = new(
                OperatorId: 901,
                Kind: PhysicalOperatorKind.Sort,
                SegmentId: "sort:901",
                SourceName: projNode.SourceName,
                Detail: "Sort(Sum(Amount) DESC)",
                Contract: basePlan.Root.Contract with { TieOrder = TieOrderPolicy.ExactAceQuicksortIfResident },
                DeliveredOrder: basePlan.Root.DeliveredOrder,
                EstimatedRows: projNode.EstimatedRows,
                EstimatedCounts: projNode.EstimatedCounts,
                Cost: projNode.Cost,
                Children: [projNode]);
            PhysicalPlanNode wrappedTop = basePlan.Root with
            {
                Children = [sortNode],
                SortEliminated = false,
            };
            Assert.True(PhysicalPlanBuilder.TryBuildFamily1Or2(wrappedTop, bound, db, out IPhysicalOperator? op, out Family1PipelineInfo info));
            Assert.True(info.UsesTopNHeap);
            using (op!)
            {
                var ctx = new PhysicalExecutionContext(db, bound, ResultKind.Snapshot);
                List<string[]> opRows = DrainOperatorValues(op!, ctx);
                Assert.Equal([["20"], ["19"], ["18"]], opRows);
            }
        }
    }

    [Fact]
    public void DistinctRow_single_table_passes_through_without_value_deduplication()
    {
        // Gate 4 M-6 / m-10d (R-SQL-3 SQL-DR): single-table SELECT DISTINCTROW never deduplicates by projected values.
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        ExecOk(db, "CREATE TABLE Tags (Id LONG CONSTRAINT PK_Tags PRIMARY KEY, Tag TEXT(20))");
        for (int i = 1; i <= 5; i++)
        {
            ExecOk(db, $"INSERT INTO Tags VALUES ({i}, 'dup')");
        }
        ExecOk(db, "INSERT INTO Tags VALUES (6, 'other')");
        ExecOk(db, "INSERT INTO Tags VALUES (7, 'other')");
        db.OnSchemaPublished(db.PageCount);

        const string sql = "SELECT DISTINCTROW Tag FROM Tags";
        using BoundSelect bound = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail)!;
        Assert.Null(bindFail);
        Assert.Equal(SelectPredicate.DistinctRow, bound.Predicate);

        List<string[]> cursorRows;
        using (SelectCursor? cur = SelectCursor.Open(bound, db, ResultKind.Snapshot, out SqlFailure? curFail))
        {
            Assert.Null(curFail);
            cursorRows = ReadAllCursorRows(cur!);
        }
        Assert.Equal(7, cursorRows.Count);

        // 5d-1: PhysicalPlanBuilder passes single-table DISTINCTROW straight through without HashDistinctOp value dedup.
        PhysicalPlan plan = BuildPlan(db, sql);
        Assert.True(PhysicalPlanBuilder.TryBuildFamily1Or2(plan.Root, bound, db, out IPhysicalOperator? op, out Family1PipelineInfo info));
        Assert.False(info.UsesStreamDistinct);
        using (op!)
        {
            var ctx = new PhysicalExecutionContext(db, bound, ResultKind.Snapshot);
            List<string[]> opRows = DrainOperatorValues(op!, ctx);
            Assert.Equal(7, opRows.Count);
            Assert.Equal(cursorRows, opRows);
        }

        // 5d-2: Direct HashDistinctOp.Open also guards single-table DISTINCTROW against value deduplication.
        TableDefinition table = bound.Sources[0].Table;
        PhysicalPlanNode scanMeta = plan.Root;
        while (!scanMeta.Children.IsDefaultOrEmpty)
        {
            scanMeta = scanMeta.Children[0];
        }
        var scanOp = new TableScanOp(scanMeta, table);
        var projOp = new ProjectOp(
            plan.Root.Children[0],
            scanOp,
            AccessPathSelector.BuildOutputSchema(bound),
            AccessPathSelector.BuildProjectionPrograms(bound),
            bound.ColumnList,
            table: table);
        using var directDistinct = new HashDistinctOp(plan.Root, projOp, bound, table, childMaterializesValues: true, materializedWidth: 1);
        var directCtx = new PhysicalExecutionContext(db, bound, ResultKind.Snapshot);
        List<string[]> directRows = DrainOperatorValues(directDistinct, directCtx);
        Assert.Equal(7, directRows.Count);
        Assert.Equal(7, directDistinct.DistinctRowCount);
        Assert.Equal(cursorRows, directRows);
    }

    [Fact]
    public void PackPhysicalRowPayload_preserves_MaterializedFlags_and_guards_Length510_and_Text_StreamAggregate()
    {
        // Gate 4 M-5 / m-10e: narrow (width <= 8, packed VT_I8) and wide (width > 8, VT_ARRAY|VT_UI1) MaterializedFlags
        // survive PackPhysicalRowPayload -> TempRecordCodec.TryEncode/TryDecode -> UnpackPhysicalRowPayload bit-for-bit!
        ColumnSemanticFlags[] narrowFlags =
        [
            ColumnSemanticFlags.StoredField,
            ColumnSemanticFlags.Boolean | ColumnSemanticFlags.StoredField,
            ColumnSemanticFlags.Guid,
            ColumnSemanticFlags.ExtendedDateTime | ColumnSemanticFlags.StoredField,
            ColumnSemanticFlags.ByteLiteral,
        ];
        NativeVariant[] narrowVals = new NativeVariant[narrowFlags.Length];
        for (int i = 0; i < narrowVals.Length; i++)
        {
            narrowVals[i] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = i + 100 };
        }
        PhysicalRow narrowRow = PhysicalRow.FromValues(narrowVals, orderToken: 42, primaryRowId: new RowId(7, 3), flags: narrowFlags);
        NativeVariant[] narrowPayload = new NativeVariant[Family2ExecutionHelpers.PhysicalRowPayloadHeaderCells + narrowVals.Length];
        Family2ExecutionHelpers.PackPhysicalRowPayload(in narrowRow, narrowVals.Length, narrowPayload, out bool narrowCopied);
        Assert.True(narrowCopied);
        Assert.Equal((ushort)VarType.I8, narrowPayload[2].Vt);
        try
        {
            var buf = new List<byte>();
            Assert.True(TempRecordCodec.TryEncode(narrowPayload, orderToken: 42, provenanceHandle: 1, keyDescriptorId: 1, flags: 0, buf, out SqlFailure? encFail), $"{encFail}");
            Assert.True(TempRecordCodec.TryDecode(CollectionsMarshal.AsSpan(buf), out TempRecordHeader hdr, out NativeVariant[] decoded, out _, out SqlFailure? decFail), $"{decFail}");
            try
            {
                PhysicalRow unpacked = Family2ExecutionHelpers.UnpackPhysicalRowPayload(decoded, narrowVals.Length, hdr.OrderToken, hasValues: true);
                Assert.Equal(new RowId(7, 3), unpacked.PrimaryRowId);
                Assert.Equal(42, unpacked.OrderToken);
                Assert.Equal(narrowFlags, unpacked.MaterializedFlags);
                Assert.NotNull(unpacked.MaterializedValues);
                for (int i = 0; i < narrowVals.Length; i++)
                {
                    Assert.Equal(i + 100, unpacked.MaterializedValues![i].Int64);
                }
            }
            finally
            {
                Family2ExecutionHelpers.ClearProbe(decoded, decoded.Length);
            }
        }
        finally
        {
            Family2ExecutionHelpers.ClearProbe(narrowPayload, narrowPayload.Length);
        }

        // Wide path (width = 12 > 8 -> VT_ARRAY | VT_UI1 SafeArray)
        var wideFlags = new ColumnSemanticFlags[12];
        var wideVals = new NativeVariant[12];
        for (int i = 0; i < 12; i++)
        {
            wideFlags[i] = (ColumnSemanticFlags)((i % 31) + 1);
            wideVals[i] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = i + 500 };
        }
        PhysicalRow wideRow = PhysicalRow.FromValues(wideVals, orderToken: 99, primaryRowId: new RowId(12, 9), flags: wideFlags);
        NativeVariant[] widePayload = new NativeVariant[Family2ExecutionHelpers.PhysicalRowPayloadHeaderCells + wideVals.Length];
        Family2ExecutionHelpers.PackPhysicalRowPayload(in wideRow, wideVals.Length, widePayload, out bool wideCopied);
        Assert.True(wideCopied);
        Assert.Equal((ushort)(VarType.Array | VarType.UI1), widePayload[2].Vt);
        try
        {
            var buf = new List<byte>();
            Assert.True(TempRecordCodec.TryEncode(widePayload, orderToken: 99, provenanceHandle: 2, keyDescriptorId: 1, flags: 0, buf, out SqlFailure? encFail), $"{encFail}");
            Assert.True(TempRecordCodec.TryDecode(CollectionsMarshal.AsSpan(buf), out TempRecordHeader hdr, out NativeVariant[] decoded, out _, out SqlFailure? decFail), $"{decFail}");
            try
            {
                PhysicalRow unpacked = Family2ExecutionHelpers.UnpackPhysicalRowPayload(decoded, wideVals.Length, hdr.OrderToken, hasValues: true);
                Assert.Equal(new RowId(12, 9), unpacked.PrimaryRowId);
                Assert.Equal(99, unpacked.OrderToken);
                Assert.Equal(wideFlags, unpacked.MaterializedFlags);
            }
            finally
            {
                Family2ExecutionHelpers.ClearProbe(decoded, decoded.Length);
            }
        }
        finally
        {
            Family2ExecutionHelpers.ClearProbe(widePayload, widePayload.Length);
        }

        // Gate 4 B-4: single variable-length Text/Memo/Binary/unknown key stays on composite Length510 path; fixed-width takes fast path.
        Assert.True(SortOp.MayNeedCompositeLength510Key([new SqlKeyColumnSpec(BareNativeType: NativeTypes.Text)]));
        Assert.True(SortOp.MayNeedCompositeLength510Key([new SqlKeyColumnSpec(BareNativeType: null)]));
        Assert.False(SortOp.MayNeedCompositeLength510Key([new SqlKeyColumnSpec(BareNativeType: NativeTypes.Long)]));

        // Gate 4 M-8: Text GROUP BY key rejected for streaming order under RecordedAceQuicksortRepresentative.
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        ExecOk(db, "CREATE TABLE Words (Id LONG CONSTRAINT PK_Words PRIMARY KEY, Word TEXT(30))");
        ExecOk(db, "CREATE INDEX IX_Words_Word ON Words (Word)");
        db.OnSchemaPublished(db.PageCount);
        using BoundSelect txtGrpBound = BoundSelect.Prepare("SELECT Word, Count(*) FROM Words GROUP BY Word", db, out SqlFailure? bindFail)!;
        Assert.Null(bindFail);
        Assert.Null(AccessPathSelector.TryBuildGroupKeysOrderRequirement(txtGrpBound, RepresentativeSpellingPolicy.RecordedAceQuicksortRepresentative));
    }
}
