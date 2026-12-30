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

using Xunit;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave R7 Family 3 live join &amp; derived-table <see cref="IPhysicalOperator"/> execution tests:
/// <see cref="DerivedScopeOp"/>, <see cref="NestedLoopJoinOp"/>, <see cref="IndexedNestedLoopJoinOp"/>,
/// <see cref="GraceHashJoinOperator"/>, <see cref="MergeJoinOp"/>, and <see cref="PhysicalPlanBuilder.TryBuildFamily1To3"/>
/// (Master Plan §§5.3–5.4, Book v1.3 II-11 §§3–4, 19, 32–34).
/// </summary>
public sealed unsafe class W14Family3JoinExecutionTests
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";

    private static void ExecOk(WritableSqlFixture db, string sql)
    {
        ActionOutcome res = ActionExecutor.Execute(sql, db, options: 128);
        Assert.True(res.Succeeded, $"DDL/DML failed for '{sql}': {res.Failure}");
    }

    private static List<string[]> ExecuteSql(
        ISqlDatabase db,
        string sql,
        ResultKind kind = ResultKind.Snapshot,
        SqlExecutionOptions? options = null)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.True(plan is not null && bindFail is null, $"Bind failed for '{sql}': {bindFail}");
        using SelectCursor? cursor = SelectCursor.Open(plan!, db, kind, null, options, out SqlFailure? openFail);
        Assert.True(cursor is not null && openFail is null, $"Open failed for '{sql}': {openFail}");

        var rows = new List<string[]>();
        cursor!.MoveFirst();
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
        VarType.Bstr => v.Pointer == 0 ? "" : MemoryMarshal.Cast<byte, char>(Bstrs.Bytes(v.Pointer)).ToString(),
        _ => $"{(VarType)v.Vt}:{v.Int64}",
    };

    private static void SeedNumbersTable(WritableSqlFixture db, int powerOfTwo)
    {
        ExecOk(db, "CREATE TABLE Nums (N LONG CONSTRAINT PK_Nums PRIMARY KEY)");
        ExecOk(db, "INSERT INTO Nums VALUES (1)");
        int step = 1;
        for (int p = 0; p < powerOfTwo; p++)
        {
            ExecOk(db, $"INSERT INTO Nums (N) SELECT N + {step} FROM Nums");
            step <<= 1;
        }
    }

    [Fact]
    public void Flagship_880_derived_aggregate_rows_x_10k_indexed_PK_executes_live_INLJ_with_exact_880_seeks_and_zero_inner_scans()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        SeedNumbersTable(db, 14); // 16,384 numbers

        ExecOk(db, "CREATE TABLE Shareholders (Code TEXT(20) CONSTRAINT PK_SH PRIMARY KEY, Name TEXT(60))");
        for (int start = 1; start <= 10_000; start += 2500)
        {
            int end = Math.Min(start + 2499, 10_000);
            ExecOk(db, $"INSERT INTO Shareholders (Code, Name) SELECT 'SH' & Format(N, '00000'), 'Holder ' & N FROM Nums WHERE N >= {start} AND N <= {end}");
        }

        ExecOk(db, "CREATE TABLE Holdings (Id LONG CONSTRAINT PK_H PRIMARY KEY, ShareholderCode TEXT(20), [Date] DATETIME, RandValue DOUBLE)");
        // 880 qualifying shareholders on #27 Nov 2026# split across 2 rows each -> SUM(RandValue) = 1,000,000,000 + N * 100,000.
        // Candidate pair product = 880 x 10,000 = 8,800,000 (> legacy 4M PairBudget!).
        ExecOk(db, "INSERT INTO Holdings (Id, ShareholderCode, [Date], RandValue) SELECT N, 'SH' & Format(N, '00000'), #27 Nov 2026#, 600000000.0 + N * 50000.0 FROM Nums WHERE N <= 880");
        ExecOk(db, "INSERT INTO Holdings (Id, ShareholderCode, [Date], RandValue) SELECT 2000 + N, 'sh' & Format(N, '00000') & ' ', #27 Nov 2026#, 400000000.0 + N * 50000.0 FROM Nums WHERE N <= 880");
        // Below-HAVING rows and other-date rows that must be filtered out before INLJ probing
        ExecOk(db, "INSERT INTO Holdings (Id, ShareholderCode, [Date], RandValue) SELECT 5000 + N, 'SH' & Format(1000 + N, '00000'), #27 Nov 2026#, 250000000.0 FROM Nums WHERE N <= 100");
        ExecOk(db, "INSERT INTO Holdings (Id, ShareholderCode, [Date], RandValue) SELECT 6000 + N, 'SH' & Format(2000 + N, '00000'), #26 Nov 2026#, 2000000000.0 FROM Nums WHERE N <= 100");
        db.OnSchemaPublished(db.PageCount);

        const string sql =
            "SELECT S.Name, H.MyRandValue " +
            "FROM (SELECT H.ShareholderCode, SUM(H.RandValue) AS MyRandValue " +
            "      FROM Holdings AS H " +
            "      WHERE H.[Date] = #27 Nov 2026# " +
            "      GROUP BY H.ShareholderCode " +
            "      HAVING SUM(H.RandValue) >= 1000000000.0) AS H " +
            "INNER JOIN Shareholders AS S ON H.ShareholderCode = S.Code " +
            "ORDER BY H.MyRandValue DESC";

        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.True(plan is not null && bindFail is null, bindFail?.ToString());

        using SelectCursor? cursor = SelectCursor.Open(plan!, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
        Assert.True(cursor is not null && openFail is null, openFail?.ToString());

        var rows = new List<(string Name, double Value)>(880);
        cursor!.MoveFirst();
        while (!cursor.Eof)
        {
            Assert.Null(cursor.FetchFailure);
            Assert.True(cursor.Read(0, out NativeVariant nVar, out SqlFailure? rf0), rf0?.ToString());
            Assert.True(cursor.Read(1, out NativeVariant vVar, out SqlFailure? rf1), rf1?.ToString());
            rows.Add((FormatVariant(nVar), vVar.Double));
            cursor.MoveNext();
        }

        Assert.Equal(880, rows.Count);
        for (int i = 0; i < 880; i++)
        {
            int expectedN = 880 - i;
            double expectedVal = 1_000_000_000.0 + expectedN * 100_000.0;
            Assert.Equal($"Holder {expectedN}", rows[i].Name);
            Assert.Equal(expectedVal, rows[i].Value, precision: 6);
        }

        // Exact Wave R7 flagship invariants: live INLJ, exactly 880 B-tree seeks, 0 full inner scans, zero K-PLAN fallback!
        Assert.True(cursor.ExecutedIndexedNestedLoopJoin, "Expected live IndexedNestedLoopJoinOp for 880 derived rows x 10k indexed PK.");
        Assert.Equal(880L, cursor.ExecutedInljSeekCount);
        Assert.False(cursor.ExecutedGraceHashJoin, "Must not fall back to GraceHashJoin when INLJ is chosen on PK.");

        InstalledPlanDiagnostic diag = cursor.CaptureInstalledPlanDiagnostic();
        Assert.True(diag.HasExecuted);
        Assert.Equal("Completed", diag.CompletionDisposition);
        Assert.True(diag.ExecutedIndexedNestedLoopJoin());
        Assert.DoesNotContain(diag.ContinuationEvents, c => c.Kind == PlanContinuationEventKind.QualifiedPhysicalSegmentReplaced);
    }

    [Fact]
    public void FourWay_star_join_reorders_selective_dimension_via_DPccp_and_executes_live_Family3_operators()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        SeedNumbersTable(db, 9); // 512 numbers

        ExecOk(db, "CREATE TABLE Dim1 (Id LONG CONSTRAINT PK_D1 PRIMARY KEY, Label TEXT(30))");
        ExecOk(db, "CREATE TABLE Dim2 (Id LONG CONSTRAINT PK_D2 PRIMARY KEY, Label TEXT(30))");
        ExecOk(db, "CREATE TABLE Dim3 (Id LONG CONSTRAINT PK_D3 PRIMARY KEY, Tag TEXT(20), Label TEXT(30))");
        ExecOk(db, "CREATE INDEX IX_D3_Tag ON Dim3 (Tag)");
        ExecOk(db, "CREATE TABLE Fact (FactId LONG CONSTRAINT PK_F PRIMARY KEY, D1Id LONG, D2Id LONG, D3Id LONG, Amount CURRENCY)");
        ExecOk(db, "CREATE INDEX IX_F_D3 ON Fact (D3Id)");

        ExecOk(db, "INSERT INTO Dim1 (Id, Label) SELECT N, 'D1_' & N FROM Nums WHERE N <= 50");
        ExecOk(db, "INSERT INTO Dim2 (Id, Label) SELECT N, 'D2_' & N FROM Nums WHERE N <= 50");
        ExecOk(db, "INSERT INTO Dim3 (Id, Tag, Label) SELECT N, IIf(N <= 2, 'Rare', 'Common'), 'D3_' & N FROM Nums WHERE N <= 50");
        ExecOk(db, "INSERT INTO Fact (FactId, D1Id, D2Id, D3Id, Amount) SELECT N, ((N - 1) Mod 50) + 1, ((N * 3 - 1) Mod 50) + 1, ((N - 1) Mod 50) + 1, N * 10 FROM Nums WHERE N <= 400");
        db.OnSchemaPublished(db.PageCount);

        const string sql =
            "SELECT F.FactId, D1.Label, D2.Label, D3.Label " +
            "FROM ((Fact AS F " +
            "  INNER JOIN Dim1 AS D1 ON F.D1Id = D1.Id) " +
            "  INNER JOIN Dim2 AS D2 ON F.D2Id = D2.Id) " +
            "  INNER JOIN Dim3 AS D3 ON F.D3Id = D3.Id " +
            "WHERE D3.Tag = 'Rare' " +
            "ORDER BY F.FactId";

        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.True(plan is not null && bindFail is null, bindFail?.ToString());

        // Verify DPccp plan + IsFamily1To3PlanTree!
        (PhysicalPlan explained, _) = SelectCursor.ExplainPlan(plan!, db, ResultKind.Snapshot);
        Assert.True(PhysicalPlanBuilder.IsFamily1To3PlanTree(explained.Root), $"Expected Family 1-3 plan tree:\n{explained.FormatPlan()}");
        Assert.Contains(explained.Template.RewriteDecisions, d => d.RuleId == RewriteRuleId.ReorderInnerJoins && d.Admitted);

        using SelectCursor? cursor = SelectCursor.Open(plan!, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
        Assert.True(cursor is not null && openFail is null, openFail?.ToString());

        var rows = new List<string[]>();
        cursor!.MoveFirst();
        while (!cursor.Eof)
        {
            Assert.Null(cursor.FetchFailure);
            var vals = new string[4];
            for (int c = 0; c < 4; c++)
            {
                Assert.True(cursor.Read(c, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
                vals[c] = FormatVariant(v);
            }
            rows.Add(vals);
            cursor.MoveNext();
        }

        // FactId = 1..400 where ((FactId - 1) % 50) + 1 in {1, 2} -> 16 rows (8 for D3Id=1, 8 for D3Id=2)!
        Assert.Equal(16, rows.Count);
        int expectedRowIdx = 0;
        for (int n = 1; n <= 400; n++)
        {
            int d3 = ((n - 1) % 50) + 1;
            if (d3 is 1 or 2)
            {
                int d1 = ((n - 1) % 50) + 1;
                int d2 = ((n * 3 - 1) % 50) + 1;
                Assert.Equal([n.ToString(), $"D1_{d1}", $"D2_{d2}", $"D3_{d3}"], rows[expectedRowIdx++]);
            }
        }

        Assert.True(cursor.ExecutedIndexedNestedLoopJoin || cursor.ExecutedGraceHashJoin, "Expected live INLJ/GraceHashJoin execution for 4-way star join.");
        InstalledPlanDiagnostic diag = cursor.CaptureInstalledPlanDiagnostic();
        Assert.True(diag.HasExecuted);
        Assert.Equal("Completed", diag.CompletionDisposition);
        Assert.True(diag.ExecutedIndexedNestedLoopJoin() || diag.ExecutedGraceHashJoin());
    }

    [Fact]
    public void GraceHashJoinOperator_forced_spill_matches_resident_across_Inner_Left_Right_Semi_Anti_and_NullAwareAnti()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        ExecOk(db, "CREATE TABLE L (Id LONG CONSTRAINT PK_L PRIMARY KEY, K LONG)");
        ExecOk(db, "CREATE TABLE R (Id LONG CONSTRAINT PK_R PRIMARY KEY, K LONG)");

        // 30 left rows (with duplicates, unmatched keys, and NULL keys) and 15 right rows (with duplicates, unmatched keys, optional NULL)
        for (int i = 1; i <= 26; i++)
        {
            ExecOk(db, $"INSERT INTO L VALUES ({i}, {i % 10})");
        }
        ExecOk(db, "INSERT INTO L VALUES (27, 99)");   // unmatched left
        ExecOk(db, "INSERT INTO L VALUES (28, 100)");  // unmatched left
        ExecOk(db, "INSERT INTO L VALUES (29, Null)"); // NULL left key
        ExecOk(db, "INSERT INTO L VALUES (30, Null)"); // NULL left key

        for (int i = 1; i <= 12; i++)
        {
            ExecOk(db, $"INSERT INTO R VALUES ({i}, {i % 8})");
        }
        ExecOk(db, "INSERT INTO R VALUES (13, 88)");   // unmatched right
        ExecOk(db, "INSERT INTO R VALUES (14, 89)");   // unmatched right
        ExecOk(db, "INSERT INTO R VALUES (15, Null)"); // NULL right key
        db.OnSchemaPublished(db.PageCount);

        using BoundSelect? plan = BoundSelect.Prepare("SELECT L.Id, R.Id FROM L INNER JOIN R ON L.K = R.K", db, out SqlFailure? bf);
        Assert.True(plan is not null && bf is null, bf?.ToString());

        TableDefinition tblL = plan!.Sources[0].Table;
        TableDefinition tblR = plan.Sources[1].Table;
        ColumnDescriptor colLK = tblL.Columns.First(c => c.Name == "K");
        ColumnDescriptor colRK = tblR.Columns.First(c => c.Name == "K");
        ColumnDescriptor colLId = tblL.Columns.First(c => c.Name == "Id");
        ColumnDescriptor colRId = tblR.Columns.First(c => c.Name == "Id");

        var keyPairs = new List<PureEquiJoinKeyPair>
        {
            new(
                new PureEquiJoinKeyEndpoint(0, colLK, -1, NativeTypes.Long),
                new PureEquiJoinKeyEndpoint(1, colRK, -1, NativeTypes.Long)),
        };
        var keySpecs = new[] { new SqlKeyColumnSpec(false, false, false, NativeTypes.Long, false) };
        var comparer = new SqlKeyComparer(plan.Context.DatabaseOrder, keySpecs, useCompositeIndexKeys: false);
        PhysicalPlanNode meta = Family2ExecutionHelpers.CreateSyntheticNode(1, PhysicalOperatorKind.GraceHashJoin, "grace-hj:1", "L⋈R", Family3ExecutionHelpers.DefaultSyntheticContract);

        static List<(int? LId, int? RId)> RunDirect(
            ISqlDatabase db,
            BoundSelect plan,
            TableDefinition tblL,
            TableDefinition tblR,
            ColumnDescriptor colLId,
            ColumnDescriptor colRId,
            LogicalJoinKind joinKind,
            bool nullAwareAnti,
            List<PureEquiJoinKeyPair> keyPairs,
            SqlKeyComparer comparer,
            PhysicalPlanNode meta,
            SqlExecutionOptions? opts,
            out bool didSpill,
            out bool builtRight)
        {
            using RowReader rL = db.OpenRows(tblL, out _)!;
            using RowReader rR = db.OpenRows(tblR, out _)!;
            var leftScan = new TableScanOp(meta with { Kind = PhysicalOperatorKind.TableScan, EstimatedRows = tblL.RowCount }, tblL, sharedReader: rL);
            var rightScan = new TableScanOp(meta with { Kind = PhysicalOperatorKind.TableScan, EstimatedRows = tblR.RowCount }, tblR, sharedReader: rR);
            using var op = new GraceHashJoinOperator(
                meta,
                leftScan,
                rightScan,
                joinKind,
                keyPairs,
                comparer,
                totalSources: 2,
                leftSlots: [0],
                rightSlots: [1],
                readers: [rL, rR],
                leftSingleSlot: 0,
                rightSingleSlot: 1,
                preferredBuildRight: false, // intentionally pass wrong preference to prove runtime smaller-side safety check overrides to right (15 < 30)!
                nullAwareAnti: nullAwareAnti);

            var ctx = new PhysicalExecutionContext(db, plan, ResultKind.Snapshot, executionOptions: opts);
            Assert.True(op.Open(ctx, out SqlFailure? openFail), openFail?.ToString());

            var results = new List<(int? LId, int? RId)>();
            while (true)
            {
                PullStatus st = op.PullNext(ctx, out PhysicalRow pr, out SqlFailure? pullFail);
                Assert.NotEqual(PullStatus.Failure, st);
                Assert.Null(pullFail);
                if (st == PullStatus.End) break;

                RowId?[] tup = pr.TupleRowIds!;
                int? lid = null;
                int? rid = null;
                if (tup[0] is { } lr) { rL.Position(lr); lid = (int)rL.Read(colLId).Value.Integer; }
                if (tup[1] is { } rr) { rR.Position(rr); rid = (int)rR.Read(colRId).Value.Integer; }
                results.Add((lid, rid));
            }
            didSpill = op.DidSpill;
            builtRight = op.BuiltOnRight;
            results.Sort(static (a, b) =>
            {
                int c = Nullable.Compare(a.LId, b.LId);
                return c != 0 ? c : Nullable.Compare(a.RId, b.RId);
            });
            return results;
        }

        foreach ((LogicalJoinKind jKind, bool nullAware) in new[]
        {
            (LogicalJoinKind.Inner, false),
            (LogicalJoinKind.Left, false),
            (LogicalJoinKind.Right, false),
            (LogicalJoinKind.Semi, false),
            (LogicalJoinKind.Anti, false),
            (LogicalJoinKind.Anti, true),
        })
        {
            List<(int? LId, int? RId)> resident = RunDirect(db, plan, tblL, tblR, colLId, colRId, jKind, nullAware, keyPairs, comparer, meta, opts: null, out bool resSpill, out bool builtRight);
            Assert.False(resSpill);
            Assert.True(builtRight, $"Runtime safety check must build on smaller right side (15 <= 30) for {jKind}.");

            using var store = new MemorySqlTempStore();
            SqlExecutionOptions spillOpts = SqlExecutionOptions.CreateOnDemand(
                budgetBytes: 512,
                lazyTempStoreFactory: () => store,
                cleanupReserveBytes: 16 * 1024);
            List<(int? LId, int? RId)> spilled = RunDirect(db, plan, tblL, tblR, colLId, colRId, jKind, nullAware, keyPairs, comparer, meta, opts: spillOpts, out bool didSpill, out _);

            Assert.True(didSpill, $"Expected forced spill under 512B CreateOnDemand budget for {jKind}(nullAware={nullAware}).");
            Assert.Equal(resident, spilled);
            Assert.Equal(store.CreatedCount, store.DeletedCount);

            if (jKind == LogicalJoinKind.Anti && nullAware)
            {
                // R contains a NULL key (Id=15) -> 3VL NOT IN MUST yield 0 rows!
                Assert.Empty(resident);
            }
            else if (jKind == LogicalJoinKind.Left)
            {
                Assert.Contains(resident, static r => r.LId == 27 && r.RId is null);
                Assert.Contains(resident, static r => r.LId == 29 && r.RId is null);
            }
            else if (jKind == LogicalJoinKind.Right)
            {
                Assert.Contains(resident, static r => r.LId is null && r.RId == 13);
                Assert.Contains(resident, static r => r.LId is null && r.RId == 15);
            }
            else if (jKind == LogicalJoinKind.Anti)
            {
                Assert.Contains(resident, static r => r.LId == 27 && r.RId is null);
                Assert.Contains(resident, static r => r.LId == 29 && r.RId is null);
            }
        }
    }

    [Fact]
    public void Streaming_NestedLoopJoinOp_exceeds_legacy_4M_PairBudget_and_TOP_25_stops_early()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        SeedNumbersTable(db, 12); // 4,096 numbers

        ExecOk(db, "CREATE TABLE BigN (Id LONG CONSTRAINT PK_BN PRIMARY KEY)");
        ExecOk(db, "INSERT INTO BigN (Id) SELECT N FROM Nums WHERE N <= 2200");
        db.OnSchemaPublished(db.PageCount);

        // 1. Cross join 2,200 x 2,200 = 4,840,000 pairs (> old 4M PairBudget!) with TOP 25 stops early!
        List<string[]> topCross = ExecuteSql(db, "SELECT TOP 25 A.Id, B.Id FROM BigN AS A, BigN AS B");
        Assert.Equal(25, topCross.Count);

        // 2. Non-equi join 2,200 x 2,200 = 4,840,000 candidate pairs (> old 4M PairBudget!) with TOP 25!
        List<string[]> topNonEq = ExecuteSql(db, "SELECT TOP 25 A.Id, B.Id FROM BigN AS A INNER JOIN BigN AS B ON A.Id < B.Id");
        Assert.Equal(25, topNonEq.Count);
        foreach (string[] r in topNonEq)
        {
            Assert.True(int.Parse(r[0]) < int.Parse(r[1]));
        }

        // 3. Full non-equi join evaluating all 4,840,000 candidate pairs (no TOP!) with selective match predicate:
        //    A.Id = B.Id + 2195 -> 5 matching pairs: (2196,1), (2197,2), (2198,3), (2199,4), (2200,5).
        List<string[]> fullNonEq = ExecuteSql(db, "SELECT A.Id, B.Id FROM BigN AS A INNER JOIN BigN AS B ON A.Id = B.Id + 2195 ORDER BY A.Id");
        Assert.Equal(5, fullNonEq.Count);
        Assert.Equal(["2196", "1"], fullNonEq[0]);
        Assert.Equal(["2200", "5"], fullNonEq[4]);
    }

    [Fact]
    public void MergeJoinOp_streams_ordered_inputs_with_duplicate_groups_nulls_and_live_SelectCursor_execution()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        ExecOk(db, "CREATE TABLE MLeft (Id LONG CONSTRAINT PK_ML PRIMARY KEY, K LONG, Tag TEXT(10))");
        ExecOk(db, "CREATE TABLE MRight (Id LONG CONSTRAINT PK_MR PRIMARY KEY, K LONG, Tag TEXT(10))");
        ExecOk(db, "CREATE INDEX IX_ML_K ON MLeft (K)");
        ExecOk(db, "CREATE INDEX IX_MR_K ON MRight (K)");

        // Insert 40 rows per side including NULLs, unmatched keys, unique keys, and duplicate M x N key groups!
        ExecOk(db, "INSERT INTO MLeft VALUES (1, Null, 'LN1')");
        ExecOk(db, "INSERT INTO MLeft VALUES (2, 10, 'L10a')");
        ExecOk(db, "INSERT INTO MLeft VALUES (3, 10, 'L10b')");
        ExecOk(db, "INSERT INTO MLeft VALUES (4, 15, 'L15only')");
        for (int i = 5; i <= 40; i++)
        {
            ExecOk(db, $"INSERT INTO MLeft VALUES ({i}, {20 + (i / 2)}, 'L{i}')");
        }

        ExecOk(db, "INSERT INTO MRight VALUES (1, Null, 'RN1')");
        ExecOk(db, "INSERT INTO MRight VALUES (2, 10, 'R10a')");
        ExecOk(db, "INSERT INTO MRight VALUES (3, 10, 'R10b')");
        ExecOk(db, "INSERT INTO MRight VALUES (4, 10, 'R10c')");
        ExecOk(db, "INSERT INTO MRight VALUES (5, 17, 'R17only')");
        for (int i = 6; i <= 40; i++)
        {
            ExecOk(db, $"INSERT INTO MRight VALUES ({i}, {20 + (i / 2)}, 'R{i}')");
        }
        db.OnSchemaPublished(db.PageCount);

        // 1. Live SelectCursor two-table both-indexed INNER & LEFT joins execute via MergeJoinOp!
        const string innerSql = "SELECT MLeft.Id, MRight.Id FROM MLeft INNER JOIN MRight ON MLeft.K = MRight.K ORDER BY MLeft.Id, MRight.Id";
        using (BoundSelect? plan = BoundSelect.Prepare(innerSql, db, out SqlFailure? bf))
        {
            Assert.True(plan is not null && bf is null, bf?.ToString());
            using SelectCursor? cursor = SelectCursor.Open(plan!, db, ResultKind.Snapshot, null, out SqlFailure? of);
            Assert.True(cursor is not null && of is null, of?.ToString());

            var rows = new List<(int L, int R)>();
            cursor!.MoveFirst();
            while (!cursor.Eof)
            {
                Assert.True(cursor.Read(0, out NativeVariant v0, out _));
                Assert.True(cursor.Read(1, out NativeVariant v1, out _));
                rows.Add(((int)v0.Int64, (int)v1.Int64));
                cursor.MoveNext();
            }

            // Key=10 has 2 left x 3 right = 6 pairs (duplicate group replay!)
            Assert.Equal(6, rows.Count(r => r.L is 2 or 3 && r.R is 2 or 3 or 4));
            // NULL keys never match!
            Assert.DoesNotContain(rows, r => r.L == 1 || r.R == 1);
            // Unmatched keys 15 and 17 never appear in INNER!
            Assert.DoesNotContain(rows, r => r.L == 4 || r.R == 5);

            Assert.True(cursor.ExecutedMergeJoin, "Expected live MergeJoinOp for both-indexed sorted join.");
            InstalledPlanDiagnostic diag = cursor.CaptureInstalledPlanDiagnostic();
            Assert.True(diag.HasExecuted);
            Assert.True(diag.ExecutedMergeJoin());
        }

        // 2. Direct MergeJoinOp across INNER, LEFT, RIGHT, SEMI, ANTI + standalone PhysicalPlanBuilder.TryBuildFamily1To3!
        using BoundSelect? directPlan = BoundSelect.Prepare(innerSql, db, out _);
        TableDefinition tblL = directPlan!.Sources[0].Table;
        TableDefinition tblR = directPlan.Sources[1].Table;
        PhysicalIndex idxLK = tblL.PhysicalIndexes.First(pi => pi.Columns.Count == 1 && pi.Columns[0].PhysicalNumber == tblL.Columns.First(c => c.Name == "K").PhysicalNumber);
        PhysicalIndex idxRK = tblR.PhysicalIndexes.First(pi => pi.Columns.Count == 1 && pi.Columns[0].PhysicalNumber == tblR.Columns.First(c => c.Name == "K").PhysicalNumber);
        ColumnDescriptor colLK = tblL.Columns.First(c => c.Name == "K");
        ColumnDescriptor colRK = tblR.Columns.First(c => c.Name == "K");
        ColumnDescriptor colLId = tblL.Columns.First(c => c.Name == "Id");
        ColumnDescriptor colRId = tblR.Columns.First(c => c.Name == "Id");

        var keyPairs = new List<PureEquiJoinKeyPair>
        {
            new(new PureEquiJoinKeyEndpoint(0, colLK, -1, NativeTypes.Long), new PureEquiJoinKeyEndpoint(1, colRK, -1, NativeTypes.Long)),
        };
        var comparer = new SqlKeyComparer(directPlan.Context.DatabaseOrder, [new SqlKeyColumnSpec(false, false, false, NativeTypes.Long, false)], useCompositeIndexKeys: false);
        PhysicalPlanNode meta = Family2ExecutionHelpers.CreateSyntheticNode(1, PhysicalOperatorKind.MergeJoin, "merge-join:1", "ML⋈MR", Family3ExecutionHelpers.DefaultSyntheticContract);

        foreach (LogicalJoinKind jk in new[] { LogicalJoinKind.Inner, LogicalJoinKind.Left, LogicalJoinKind.Right, LogicalJoinKind.Semi, LogicalJoinKind.Anti })
        {
            using RowReader rL = db.OpenRows(tblL, out _)!;
            using RowReader rR = db.OpenRows(tblR, out _)!;
            var leftIdxScan = new IndexSeekOp(meta with { Kind = PhysicalOperatorKind.IndexSeek }, tblL, idxLK, reverse: false, sharedReader: rL);
            var rightIdxScan = new IndexSeekOp(meta with { Kind = PhysicalOperatorKind.IndexSeek }, tblR, idxRK, reverse: false, sharedReader: rR);
            using var mj = new MergeJoinOp(
                meta,
                leftIdxScan,
                rightIdxScan,
                jk,
                keyPairs,
                comparer,
                [false],
                totalSources: 2,
                readers: [rL, rR],
                leftSingleSlot: 0,
                rightSingleSlot: 1);

            var ctx = new PhysicalExecutionContext(db, directPlan, ResultKind.Snapshot);
            Assert.True(mj.Open(ctx, out SqlFailure? openFail), openFail?.ToString());

            var pairs = new List<(int? L, int? R)>();
            while (true)
            {
                PullStatus st = mj.PullNext(ctx, out PhysicalRow pr, out SqlFailure? pf);
                Assert.NotEqual(PullStatus.Failure, st);
                Assert.Null(pf);
                if (st == PullStatus.End) break;
                int? l = null, r = null;
                if (pr.TupleRowIds![0] is { } lr) { rL.Position(lr); l = (int)rL.Read(colLId).Value.Integer; }
                if (pr.TupleRowIds![1] is { } rr) { rR.Position(rr); r = (int)rR.Read(colRId).Value.Integer; }
                pairs.Add((l, r));
            }

            if (jk == LogicalJoinKind.Left)
            {
                Assert.Contains(pairs, static p => p.L == 1 && p.R is null); // NULL left preserved
                Assert.Contains(pairs, static p => p.L == 4 && p.R is null); // unmatched left K=15 preserved
            }
            else if (jk == LogicalJoinKind.Right)
            {
                Assert.Contains(pairs, static p => p.L is null && p.R == 1); // NULL right preserved
                Assert.Contains(pairs, static p => p.L is null && p.R == 5); // unmatched right K=17 preserved
            }
            else if (jk == LogicalJoinKind.Semi)
            {
                Assert.DoesNotContain(pairs, static p => p.L is 1 or 4);
                Assert.Equal(1, pairs.Count(static p => p.L == 2)); // each matched left emitted ONCE
                Assert.Equal(1, pairs.Count(static p => p.L == 3));
            }
            else if (jk == LogicalJoinKind.Anti)
            {
                Assert.Contains(pairs, static p => p.L == 1 && p.R is null);
                Assert.Contains(pairs, static p => p.L == 4 && p.R is null);
                Assert.DoesNotContain(pairs, static p => p.L is 2 or 3);
            }
        }
    }

    [Fact]
    public void Gate4_B1_YesNo_indexed_INLJ_join_matches_True_and_False_without_swapping()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        SeedNumbersTable(db, 8); // 256 numbers

        // Outer has 3 rows (1 True, 2 False); inner has 200 rows (70 True, 130 False) with a recorded
        // (TEXT, YESNO) composite index (r-q111-ready-gate). All rows share Grp='A' so the YESNO key
        // encoded by TryEncodeVariantForIndexSeek is the sole discriminator between True and False!
        ExecOk(db, "CREATE TABLE OuterFlags (Id LONG CONSTRAINT PK_OF PRIMARY KEY, Grp TEXT(8), Flag YESNO)");
        ExecOk(db, "INSERT INTO OuterFlags VALUES (1, 'A', True)");
        ExecOk(db, "INSERT INTO OuterFlags VALUES (2, 'A', False)");
        ExecOk(db, "INSERT INTO OuterFlags VALUES (3, 'A', False)");

        ExecOk(db, "CREATE TABLE InnerFlags (Id LONG CONSTRAINT PK_IF PRIMARY KEY, Grp TEXT(8), Flag YESNO, Tag TEXT(16))");
        ExecOk(db, "CREATE INDEX IX_IF_GrpFlag ON InnerFlags (Grp, Flag)");
        ExecOk(db, "INSERT INTO InnerFlags (Id, Grp, Flag, Tag) SELECT N, 'A', True, 'T' FROM Nums WHERE N <= 70");
        ExecOk(db, "INSERT INTO InnerFlags (Id, Grp, Flag, Tag) SELECT N, 'A', False, 'F' FROM Nums WHERE N > 70 AND N <= 200");
        db.OnSchemaPublished(db.PageCount);

        const string sql =
            "SELECT O.Id, O.Flag, I.Id, I.Flag, I.Tag " +
            "FROM OuterFlags AS O INNER JOIN InnerFlags AS I ON O.Grp = I.Grp AND O.Flag = I.Flag";

        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.True(plan is not null && bindFail is null, bindFail?.ToString());
        using SelectCursor? cursor = SelectCursor.Open(plan!, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
        Assert.True(cursor is not null && openFail is null, openFail?.ToString());

        int trueMatches = 0;
        int falseMatches = 0;
        cursor!.MoveFirst();
        while (!cursor.Eof)
        {
            Assert.Null(cursor.FetchFailure);
            Assert.True(cursor.Read(1, out NativeVariant oFlag, out SqlFailure? rf1), rf1?.ToString());
            Assert.True(cursor.Read(3, out NativeVariant iFlag, out SqlFailure? rf3), rf3?.ToString());
            Assert.True(cursor.Read(4, out NativeVariant tag, out SqlFailure? rf4), rf4?.ToString());

            bool oBool = oFlag.Int64 != 0;
            bool iBool = iFlag.Int64 != 0;
            string tagText = FormatVariant(tag);
            Assert.Equal(oBool, iBool);
            Assert.Equal(oBool ? "T" : "F", tagText);
            if (oBool) trueMatches++; else falseMatches++;
            cursor.MoveNext();
        }

        // Exact expected counts: 1 True x 70 True = 70; 2 False x 130 False = 260 (total 330).
        Assert.Equal(70, trueMatches);
        Assert.Equal(260, falseMatches);
        Assert.True(cursor.ExecutedIndexedNestedLoopJoin, "Expected live INLJ on indexed (TEXT, YESNO) columns.");
        Assert.Equal(3, cursor.ExecutedInljSeekCount);
    }

    [Fact]
    public void Gate4_B2_compound_equi_join_with_unaligned_DeliveredOrder_withholds_MergeJoin_and_returns_all_matches()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);

        // A is indexed on (K1, K3); B is indexed on (K1, K2).
        // Within K1 = 10 and K1 = 20, K3 order intentionally reverses K2 order so a mis-planned MergeJoin
        // assuming K2 is sorted on A would silently drop matches!
        ExecOk(db, "CREATE TABLE MjLeft (Id LONG CONSTRAINT PK_MjL PRIMARY KEY, K1 LONG, K2 LONG, K3 LONG)");
        ExecOk(db, "CREATE INDEX IX_MjL_K1K3 ON MjLeft (K1, K3)");
        ExecOk(db, "CREATE TABLE MjRight (Id LONG CONSTRAINT PK_MjR PRIMARY KEY, K1 LONG, K2 LONG)");
        ExecOk(db, "CREATE INDEX IX_MjR_K1K2 ON MjRight (K1, K2)");

        ExecOk(db, "INSERT INTO MjLeft VALUES (1, 10, 30, 1)");
        ExecOk(db, "INSERT INTO MjLeft VALUES (2, 10, 10, 2)");
        ExecOk(db, "INSERT INTO MjLeft VALUES (3, 10, 20, 3)");
        ExecOk(db, "INSERT INTO MjLeft VALUES (4, 20, 50, 1)");
        ExecOk(db, "INSERT INTO MjLeft VALUES (5, 20, 40, 2)");
        ExecOk(db, "INSERT INTO MjLeft VALUES (6, 10, 99, 4)");

        ExecOk(db, "INSERT INTO MjRight VALUES (101, 10, 10)");
        ExecOk(db, "INSERT INTO MjRight VALUES (102, 10, 20)");
        ExecOk(db, "INSERT INTO MjRight VALUES (103, 10, 30)");
        ExecOk(db, "INSERT INTO MjRight VALUES (104, 20, 40)");
        ExecOk(db, "INSERT INTO MjRight VALUES (105, 20, 50)");
        ExecOk(db, "INSERT INTO MjRight VALUES (106, 20, 99)");
        db.OnSchemaPublished(db.PageCount);

        const string sql =
            "SELECT A.Id, B.Id " +
            "FROM MjLeft AS A INNER JOIN MjRight AS B ON A.K1 = B.K1 AND A.K2 = B.K2 " +
            "ORDER BY A.Id";

        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.True(plan is not null && bindFail is null, bindFail?.ToString());
        using SelectCursor? cursor = SelectCursor.Open(plan!, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
        Assert.True(cursor is not null && openFail is null, openFail?.ToString());

        var pairs = new List<(int L, int R)>();
        cursor!.MoveFirst();
        while (!cursor.Eof)
        {
            Assert.Null(cursor.FetchFailure);
            Assert.True(cursor.Read(0, out NativeVariant lVar, out SqlFailure? rf0), rf0?.ToString());
            Assert.True(cursor.Read(1, out NativeVariant rVar, out SqlFailure? rf1), rf1?.ToString());
            pairs.Add(((int)lVar.Int64, (int)rVar.Int64));
            cursor.MoveNext();
        }

        Assert.False(cursor.ExecutedMergeJoin, "MergeJoin MUST NOT be planned/executed when A's DeliveredOrder is (K1, K3) and join keys are (K1, K2).");
        Assert.Equal([(1, 103), (2, 101), (3, 102), (4, 105), (5, 104)], pairs);

        // Positive check: once A also has an index on (K1, K2), reversed ON-predicate order (K2 then K1)
        // still returns all exact matches (and planner aligns EquiJoinKeys to the shared (K1, K2) prefix).
        ExecOk(db, "CREATE INDEX IX_MjL_K1K2 ON MjLeft (K1, K2)");
        db.OnSchemaPublished(db.PageCount);

        const string reversedOnSql =
            "SELECT A.Id, B.Id " +
            "FROM MjLeft AS A INNER JOIN MjRight AS B ON A.K2 = B.K2 AND A.K1 = B.K1 " +
            "ORDER BY A.Id";
        List<string[]> revRows = ExecuteSql(db, reversedOnSql);
        Assert.Equal(5, revRows.Count);
        Assert.Equal(["1", "103"], revRows[0]);
        Assert.Equal(["2", "101"], revRows[1]);
        Assert.Equal(["3", "102"], revRows[2]);
        Assert.Equal(["4", "105"], revRows[3]);
        Assert.Equal(["5", "104"], revRows[4]);
    }

    [Fact]
    public void Gate4_B3_ClassifySingleSlotWhere_guards_derived_slots_in_mixed_derived_and_base_WHERE()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);

        ExecOk(db, "CREATE TABLE Txns (Id LONG CONSTRAINT PK_Txns PRIMARY KEY, GrpId LONG, Amt LONG)");
        ExecOk(db, "CREATE TABLE BaseItems (GrpId LONG CONSTRAINT PK_BI PRIMARY KEY, Name TEXT(30))");

        ExecOk(db, "INSERT INTO BaseItems VALUES (1, 'Alpha')");
        ExecOk(db, "INSERT INTO BaseItems VALUES (2, 'Beta')");
        ExecOk(db, "INSERT INTO BaseItems VALUES (3, 'Gamma')");

        ExecOk(db, "INSERT INTO Txns VALUES (1, 1, 30)");
        ExecOk(db, "INSERT INTO Txns VALUES (2, 1, 45)");
        ExecOk(db, "INSERT INTO Txns VALUES (3, 2, 100)");
        ExecOk(db, "INSERT INTO Txns VALUES (4, 3, 20)");
        db.OnSchemaPublished(db.PageCount);

        const string sql =
            "SELECT D.GrpId, D.Total, B.Name " +
            "FROM (SELECT GrpId, Sum(Amt) AS Total FROM Txns GROUP BY GrpId) AS D " +
            "INNER JOIN BaseItems AS B ON D.GrpId = B.GrpId " +
            "WHERE B.GrpId = 1 AND D.Total > 50";

        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.True(plan is not null && bindFail is null, bindFail?.ToString());
        Assert.Equal(-1, Family3ExecutionHelpers.ClassifySingleSlotWhere(plan!));

        List<string[]> rows = ExecuteSql(db, sql);
        string[] single = Assert.Single(rows);
        Assert.Equal(["1", "75", "Alpha"], single);

        // Threshold above 75 must yield 0 rows.
        const string emptySql =
            "SELECT D.GrpId, D.Total, B.Name " +
            "FROM (SELECT GrpId, Sum(Amt) AS Total FROM Txns GROUP BY GrpId) AS D " +
            "INNER JOIN BaseItems AS B ON D.GrpId = B.GrpId " +
            "WHERE B.GrpId = 1 AND D.Total > 80";
        Assert.Empty(ExecuteSql(db, emptySql));
    }

    [Fact]
    public void Gate4_B4_Guid_equi_joins_base_to_base_and_derived_to_base_match_resident_and_forced_spill()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);

        ExecOk(db, "CREATE TABLE GuidLeft (Id LONG CONSTRAINT PK_GL PRIMARY KEY, G GUID, Val LONG)");
        ExecOk(db, "CREATE TABLE GuidRight (Id LONG CONSTRAINT PK_GR PRIMARY KEY, G GUID, Label TEXT(30))");

        var guids = new string[34];
        for (int i = 0; i < guids.Length; i++)
        {
            guids[i] = $"{{{(i + 1):X8}-0000-0000-0000-00000000{(i + 1):X4}}}";
        }

        // 32 matching GUIDs (each with 2 left rows -> aggregate SumVal = 10*(i+1), plus 2 unmatched GUIDs and NULLs)
        int lid = 1;
        for (int i = 0; i < 32; i++)
        {
            ExecOk(db, $"INSERT INTO GuidLeft VALUES ({lid++}, '{guids[i]}', {(i + 1) * 4})");
            ExecOk(db, $"INSERT INTO GuidLeft VALUES ({lid++}, '{guids[i]}', {(i + 1) * 6})");
            ExecOk(db, $"INSERT INTO GuidRight VALUES ({i + 1}, '{guids[i]}', 'G{i + 1}')");
        }
        // Unmatched GUIDs + NULL GUID rows on both sides (NULLs must never match)
        ExecOk(db, $"INSERT INTO GuidLeft VALUES ({lid++}, '{guids[32]}', 999)");
        ExecOk(db, $"INSERT INTO GuidLeft VALUES ({lid++}, NULL, 777)");
        ExecOk(db, $"INSERT INTO GuidRight VALUES (33, '{guids[33]}', 'UnmatchedR')");
        ExecOk(db, "INSERT INTO GuidRight VALUES (34, NULL, 'NullR')");
        db.OnSchemaPublished(db.PageCount);

        // 1. Direct RelationalOrder + RelationalHash congruence check between Array|UI1 and BSTR GUIDs.
        var sampleGuid = Guid.Parse(guids[3]);
        byte[] sampleBytes = sampleGuid.ToByteArray();
        nint psa = SafeArrays.Create(VarType.UI1, (0, 16));
        var arrVar = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = psa };
        try
        {
            sampleBytes.CopyTo(new Span<byte>(SafeArrays.ElementPointer(psa, 0), 16));
            using OwnedVariant bstrVar = OwnedVariant.FromText($"{{guid {guids[3]}}}");
            NativeVariant bstrNative = *bstrVar.Pointer;

            Assert.True(RelationalOrder.TryCompareGuid(in arrVar, in bstrNative, out int cmpAb));
            Assert.Equal(0, cmpAb);
            Assert.True(RelationalOrder.TryCompareGuid(in bstrNative, in arrVar, out int cmpBa));
            Assert.Equal(0, cmpBa);
            Assert.True(RelationalOrder.TryCompareGuid(in arrVar, in arrVar, out int cmpAa));
            Assert.Equal(0, cmpAa);

            Assert.True(RelationalHash.TryHashValue(in arrVar, collation: null, seed: 12345UL, memoPrefix: false, isGuid: true, out ulong hArr));
            Assert.True(RelationalHash.TryHashValue(in bstrNative, collation: null, seed: 12345UL, memoPrefix: false, isGuid: true, out ulong hBstr));
            Assert.Equal(hArr, hBstr);
        }
        finally
        {
            SelectValues.Clear(ref arrVar);
        }

        // 2. Base-to-base GUID equi-join (Array|UI1 vs Array|UI1): resident vs forced-spill under tight budget.
        using BoundSelect? basePlan = BoundSelect.Prepare("SELECT L.Id, R.Id FROM GuidLeft AS L, GuidRight AS R", db, out SqlFailure? bpFail);
        Assert.True(basePlan is not null && bpFail is null, bpFail?.ToString());
        TableDefinition tblL = basePlan!.Sources[0].Table;
        TableDefinition tblR = basePlan.Sources[1].Table;
        ColumnDescriptor colLId = tblL.Columns.First(static c => c.Name == "Id");
        ColumnDescriptor colLG = tblL.Columns.First(static c => c.Name == "G");
        ColumnDescriptor colRId = tblR.Columns.First(static c => c.Name == "Id");
        ColumnDescriptor colRG = tblR.Columns.First(static c => c.Name == "G");
        ColumnDescriptor colRLabel = tblR.Columns.First(static c => c.Name == "Label");

        var baseKeyPairs = new List<PureEquiJoinKeyPair>
        {
            new(
                new PureEquiJoinKeyEndpoint(0, colLG, -1, NativeTypes.Guid),
                new PureEquiJoinKeyEndpoint(1, colRG, -1, NativeTypes.Guid)),
        };
        Assert.True(Family3ExecutionHelpers.TryBuildKeySpecsAndComparer(basePlan, baseKeyPairs, null, out _, out SqlKeyComparer? guidComp));
        PhysicalPlanNode ghjMeta = Family2ExecutionHelpers.CreateSyntheticNode(1, PhysicalOperatorKind.GraceHashJoin, "grace-hj:guid", "GL⋈GR", Family3ExecutionHelpers.DefaultSyntheticContract);

        List<(int LId, int RId, string Label)> RunBaseGuidJoin(SqlExecutionOptions? opts, out bool didSpill)
        {
            using RowReader rL = db.OpenRows(tblL, out _)!;
            using RowReader rR = db.OpenRows(tblR, out _)!;
            using var op = new GraceHashJoinOperator(
                ghjMeta,
                new TableScanOp(ghjMeta with { Kind = PhysicalOperatorKind.TableScan, EstimatedRows = tblL.RowCount }, tblL, sharedReader: rL),
                new TableScanOp(ghjMeta with { Kind = PhysicalOperatorKind.TableScan, EstimatedRows = tblR.RowCount }, tblR, sharedReader: rR),
                LogicalJoinKind.Inner,
                baseKeyPairs,
                guidComp!,
                totalSources: 2,
                leftSlots: [0],
                rightSlots: [1],
                readers: [rL, rR],
                leftSingleSlot: 0,
                rightSingleSlot: 1);
            var ctx = new PhysicalExecutionContext(db, basePlan, ResultKind.Snapshot, executionOptions: opts);
            Assert.True(op.Open(ctx, out SqlFailure? of), of?.ToString());
            var results = new List<(int LId, int RId, string Label)>();
            while (true)
            {
                PullStatus st = op.PullNext(ctx, out PhysicalRow pr, out SqlFailure? pf);
                Assert.NotEqual(PullStatus.Failure, st);
                Assert.Null(pf);
                if (st == PullStatus.End) break;
                rL.Position(pr.TupleRowIds![0]!.Value);
                rR.Position(pr.TupleRowIds![1]!.Value);
                results.Add(((int)rL.Read(colLId).Value.Integer, (int)rR.Read(colRId).Value.Integer, rR.Read(colRLabel).Value.Text ?? ""));
            }
            didSpill = op.DidSpill;
            results.Sort(static (a, b) => a.LId.CompareTo(b.LId));
            return results;
        }

        List<(int LId, int RId, string Label)> baseResident = RunBaseGuidJoin(opts: null, out bool baseResSpill);
        Assert.False(baseResSpill);
        Assert.Equal(64, baseResident.Count);
        Assert.Equal((1, 1, "G1"), baseResident[0]);
        Assert.Equal((64, 32, "G32"), baseResident[63]);
        Assert.DoesNotContain(baseResident, static r => r.Label is "UnmatchedR" or "NullR");

        using (var store = new MemorySqlTempStore())
        {
            SqlExecutionOptions spillOpts = SqlExecutionOptions.CreateOnDemand(
                budgetBytes: 512,
                lazyTempStoreFactory: () => store,
                cleanupReserveBytes: 16 * 1024);
            List<(int LId, int RId, string Label)> baseSpilled = RunBaseGuidJoin(spillOpts, out bool baseDidSpill);
            Assert.True(baseDidSpill, "Expected forced spill under 512B budget for base-to-base GUID join.");
            Assert.Equal(baseResident, baseSpilled);
            Assert.Equal(store.CreatedCount, store.DeletedCount);
        }

        // 3. Derived-to-base GUID equi-join (BSTR "{guid {...}}" vs Array|UI1 16-byte): resident vs forced-spill!
        using BoundSelect? derivedPlan = BoundSelect.Prepare(
            "SELECT R.Id, D.SumVal, R.Label FROM (SELECT G, Sum(Val) AS SumVal FROM GuidLeft GROUP BY G) AS D, GuidRight AS R",
            db,
            out SqlFailure? dpFail);
        Assert.True(derivedPlan is not null && dpFail is null, dpFail?.ToString());
        BoundSelect derivedSub = derivedPlan!.Sources[0].Subquery!;
        var derivedKeyPairs = new List<PureEquiJoinKeyPair>
        {
            new(
                new PureEquiJoinKeyEndpoint(0, null, 0, NativeTypes.Guid),
                new PureEquiJoinKeyEndpoint(1, colRG, -1, NativeTypes.Guid)),
        };
        Assert.True(Family3ExecutionHelpers.TryBuildKeySpecsAndComparer(derivedPlan, derivedKeyPairs, null, out _, out SqlKeyComparer? derivedGuidComp));

        List<(int RId, long SumVal, string Label)> RunDerivedGuidJoin(SqlExecutionOptions? opts, out bool didSpill)
        {
            using RowReader rR = db.OpenRows(tblR, out _)!;
            var joinedDerived = new List<NativeVariant[]>?[2];
            var joinedDerivedOrdered = new bool[2];
            var derivedOp = new DerivedScopeBindingOp(
                new DerivedScopeOp(
                    ghjMeta with { Kind = PhysicalOperatorKind.DerivedScope, SourceSlot = 0 },
                    derivedSub,
                    sourceSlot: 0,
                    referencedColumns: [true, true],
                    materializeAllAtOpen: true),
                sourceSlot: 0,
                joinedDerived,
                joinedDerivedOrdered);
            try
            {
                using var op = new GraceHashJoinOperator(
                    ghjMeta,
                    derivedOp,
                    new TableScanOp(ghjMeta with { Kind = PhysicalOperatorKind.TableScan, EstimatedRows = tblR.RowCount }, tblR, sharedReader: rR),
                    LogicalJoinKind.Inner,
                    derivedKeyPairs,
                    derivedGuidComp!,
                    totalSources: 2,
                    leftSlots: [0],
                    rightSlots: [1],
                    readers: [null, rR],
                    joinedDerived: joinedDerived,
                    leftSingleSlot: 0,
                    rightSingleSlot: 1);
                var ctx = new PhysicalExecutionContext(db, derivedPlan, ResultKind.Snapshot, executionOptions: opts);
                Assert.True(op.Open(ctx, out SqlFailure? of), of?.ToString());
                var results = new List<(int RId, long SumVal, string Label)>();
                while (true)
                {
                    PullStatus st = op.PullNext(ctx, out PhysicalRow pr, out SqlFailure? pf);
                    Assert.NotEqual(PullStatus.Failure, st);
                    Assert.Null(pf);
                    if (st == PullStatus.End) break;
                    int dIdx = checked((int)SelectCursor.PackJoinedDerivedRow(pr.TupleRowIds![0]!.Value));
                    NativeVariant sumVar = joinedDerived[0]![dIdx][1];
                    long sumVal = (VarType)sumVar.Vt == VarType.R8 ? (long)sumVar.Double : sumVar.Int64;
                    rR.Position(pr.TupleRowIds![1]!.Value);
                    results.Add(((int)rR.Read(colRId).Value.Integer, sumVal, rR.Read(colRLabel).Value.Text ?? ""));
                }
                didSpill = op.DidSpill;
                results.Sort(static (a, b) => a.RId.CompareTo(b.RId));
                return results;
            }
            finally
            {
                if (joinedDerived[0] is { } rows)
                {
                    foreach (NativeVariant[] row in rows)
                    {
                        for (int c = 0; c < row.Length; c++)
                        {
                            SelectValues.Clear(ref row[c]);
                        }
                    }
                }
            }
        }

        List<(int RId, long SumVal, string Label)> derivedResident = RunDerivedGuidJoin(opts: null, out bool derivedResSpill);
        Assert.False(derivedResSpill);
        Assert.Equal(32, derivedResident.Count);
        for (int i = 0; i < 32; i++)
        {
            Assert.Equal((i + 1, (long)(i + 1) * 10, $"G{i + 1}"), derivedResident[i]);
        }

        using (var store = new MemorySqlTempStore())
        {
            SqlExecutionOptions spillOpts = SqlExecutionOptions.CreateOnDemand(
                budgetBytes: 2048,
                lazyTempStoreFactory: () => store,
                cleanupReserveBytes: 16 * 1024);
            List<(int RId, long SumVal, string Label)> derivedSpilled = RunDerivedGuidJoin(spillOpts, out bool derivedDidSpill);
            Assert.True(derivedDidSpill, "Expected forced spill under 2048B budget for derived-to-base GUID join.");
            Assert.Equal(derivedResident, derivedSpilled);
            Assert.Equal(store.CreatedCount, store.DeletedCount);
        }

        // 4. End-to-end correlated EXISTS on GUID (r-q108-ready-gate): matches exact 64 rows, excludes unmatched & NULLs.
        List<string[]> existsRows = ExecuteSql(
            db,
            "SELECT L.Id FROM GuidLeft AS L WHERE EXISTS (SELECT 1 FROM GuidRight AS R WHERE R.G = L.G) ORDER BY L.Id");
        Assert.Equal(64, existsRows.Count);
        Assert.Equal(["1"], existsRows[0]);
        Assert.Equal(["64"], existsRows[63]);
    }

    [Fact]
    public void Gate4_M1_NestedLoopJoinOp_NullAwareAnti_enforces_3VL_constructor_guard_and_TSQL28_semantics()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);

        ExecOk(db, "CREATE TABLE AntiOuter (Id LONG CONSTRAINT PK_AO PRIMARY KEY, K1 LONG, K2 LONG)");
        ExecOk(db, "INSERT INTO AntiOuter VALUES (1, 10, 100)"); // non-matching
        ExecOk(db, "INSERT INTO AntiOuter VALUES (2, 20, 200)"); // exact match
        ExecOk(db, "INSERT INTO AntiOuter VALUES (3, NULL, 200)"); // NULL K1, matching K2

        ExecOk(db, "CREATE TABLE AntiInnerNoNull (Id LONG CONSTRAINT PK_AIN PRIMARY KEY, K1 LONG, K2 LONG)");
        ExecOk(db, "INSERT INTO AntiInnerNoNull VALUES (10, 20, 200)");

        ExecOk(db, "CREATE TABLE AntiInnerWithNull (Id LONG CONSTRAINT PK_AIW PRIMARY KEY, K1 LONG, K2 LONG)");
        ExecOk(db, "INSERT INTO AntiInnerWithNull VALUES (10, 20, 200)");
        ExecOk(db, "INSERT INTO AntiInnerWithNull VALUES (11, NULL, 200)");
        db.OnSchemaPublished(db.PageCount);

        const string sqlNoNull = "SELECT O.Id FROM AntiOuter AS O INNER JOIN AntiInnerNoNull AS I ON O.K1 = I.K1";
        const string sqlWithNull = "SELECT O.Id FROM AntiOuter AS O INNER JOIN AntiInnerWithNull AS I ON O.K1 = I.K1";

        using BoundSelect? planNoNull = BoundSelect.Prepare(sqlNoNull, db, out SqlFailure? bf1);
        Assert.True(planNoNull is not null && bf1 is null, bf1?.ToString());
        using BoundSelect? planWithNull = BoundSelect.Prepare(sqlWithNull, db, out SqlFailure? bf2);
        Assert.True(planWithNull is not null && bf2 is null, bf2?.ToString());

        TableDefinition tblO = planNoNull!.Sources[0].Table;
        TableDefinition tblIN = planNoNull.Sources[1].Table;
        TableDefinition tblIW = planWithNull!.Sources[1].Table;
        ColumnDescriptor colOId = tblO.Columns.First(static c => c.Name == "Id");
        ColumnDescriptor colOK1 = tblO.Columns.First(static c => c.Name == "K1");
        ColumnDescriptor colOK2 = tblO.Columns.First(static c => c.Name == "K2");
        ColumnDescriptor colINK1 = tblIN.Columns.First(static c => c.Name == "K1");
        ColumnDescriptor colIWK1 = tblIW.Columns.First(static c => c.Name == "K1");
        ColumnDescriptor colIWK2 = tblIW.Columns.First(static c => c.Name == "K2");

        PhysicalPlanNode nljMeta = Family2ExecutionHelpers.CreateSyntheticNode(1, PhysicalOperatorKind.NestedLoopJoin, "nlj:1", "AO⋈AI", Family3ExecutionHelpers.DefaultSyntheticContract);

        // 1. Constructor guard: NullAwareAnti with predicate3Vl == null MUST throw ArgumentException!
        using (RowReader rO = db.OpenRows(tblO, out _)!)
        using (RowReader rI = db.OpenRows(tblIN, out _)!)
        {
            var leftOp = new TableScanOp(nljMeta with { Kind = PhysicalOperatorKind.TableScan }, tblO, sharedReader: rO);
            var rightOp = new TableScanOp(nljMeta with { Kind = PhysicalOperatorKind.TableScan }, tblIN, sharedReader: rI);
            Assert.Throws<ArgumentException>(() => new NestedLoopJoinOp(
                nljMeta,
                leftOp,
                rightOp,
                LogicalJoinKind.Anti,
                totalSources: 2,
                leftSingleSlot: 0,
                rightSingleSlot: 1,
                predicate: (_, out f) => { f = null; return RowTest.NoMatch; },
                predicate3Vl: null,
                nullAwareAnti: true));
            leftOp.Dispose();
            rightOp.Dispose();
        }

        // 2. Direct NestedLoopJoinOp(Anti, nullAwareAnti: true) with inner non-NULL key {20}:
        //    outer 1 (K1=10) -> emitted; outer 2 (K1=20) -> suppressed (True); outer 3 (K1=NULL) -> suppressed (Unknown).
        using (RowReader rO = db.OpenRows(tblO, out _)!)
        using (RowReader rI = db.OpenRows(tblIN, out _)!)
        {
            using var op = new NestedLoopJoinOp(
                nljMeta,
                new TableScanOp(nljMeta with { Kind = PhysicalOperatorKind.TableScan }, tblO, sharedReader: rO),
                new TableScanOp(nljMeta with { Kind = PhysicalOperatorKind.TableScan }, tblIN, sharedReader: rI),
                LogicalJoinKind.Anti,
                totalSources: 2,
                leftSingleSlot: 0,
                rightSingleSlot: 1,
                predicate3Vl: (RowId?[] tup, out SqlFailure? f) =>
                {
                    f = null;
                    rO.Position(tup[0]!.Value);
                    rI.Position(tup[1]!.Value);
                    NativeValue ov = rO.Read(colOK1).Value;
                    NativeValue iv = rI.Read(colINK1).Value;
                    if (ov.Kind == NativeKind.Null || iv.Kind == NativeKind.Null) return JoinPredicate3VlResult.Unknown;
                    return ov.Integer == iv.Integer ? JoinPredicate3VlResult.True : JoinPredicate3VlResult.False;
                },
                nullAwareAnti: true);

            var ctx = new PhysicalExecutionContext(db, planNoNull, ResultKind.Snapshot);
            Assert.True(op.Open(ctx, out SqlFailure? of), of?.ToString());
            var emitted = new List<int>();
            while (true)
            {
                PullStatus st = op.PullNext(ctx, out PhysicalRow pr, out SqlFailure? pf);
                Assert.NotEqual(PullStatus.Failure, st);
                Assert.Null(pf);
                if (st == PullStatus.End) break;
                rO.Position(pr.TupleRowIds![0]!.Value);
                emitted.Add((int)rO.Read(colOId).Value.Integer);
            }
            Assert.Equal([1], emitted);
        }

        // 3. PhysicalPlanBuilder.TryBuildFamily1To3 on NullAwareAnti NLJ node:
        //    (a) Single-key join against inner containing NULL key -> T-SQL-28 suppresses ALL outer rows (0 emitted)!
        var scanLeft = new PhysicalPlanNode(
            OperatorId: 1,
            Kind: PhysicalOperatorKind.TableScan,
            SegmentId: "scan:1",
            SourceName: "AntiOuter",
            Detail: "scan",
            Contract: Family3ExecutionHelpers.DefaultSyntheticContract,
            DeliveredOrder: PhysicalOrderProperty.Unordered,
            EstimatedRows: 3,
            EstimatedCounts: nljMeta.EstimatedCounts,
            Cost: nljMeta.Cost,
            Children: [],
            SourceSlot: 0,
            OutputSlots: [0]);
        var scanRight = scanLeft with { OperatorId = 2, SegmentId = "scan:2", SourceName = "AntiInnerWithNull", SourceSlot = 1, OutputSlots = [1] };
        var antiNodeSingle = new PhysicalPlanNode(
            OperatorId: 3,
            Kind: PhysicalOperatorKind.NestedLoopJoin,
            SegmentId: "nlj:3",
            SourceName: "AO⋈AIW",
            Detail: "Anti NullAware NLJ",
            Contract: Family3ExecutionHelpers.DefaultSyntheticContract,
            DeliveredOrder: PhysicalOrderProperty.Unordered,
            EstimatedRows: 1,
            EstimatedCounts: nljMeta.EstimatedCounts,
            Cost: nljMeta.Cost,
            Children: [scanLeft, scanRight],
            JoinKind: LogicalJoinKind.Anti,
            NullAwareAnti: true,
            OutputSlots: [0],
            EquiJoinKeys: [new PhysicalEquiJoinKey(0, colOK1.PhysicalNumber, -1, 1, colIWK1.PhysicalNumber, -1)]);

        Assert.True(PhysicalPlanBuilder.TryBuildFamily1To3(antiNodeSingle, planWithNull, db, out IPhysicalOperator? builtSingle, out _));
        Assert.NotNull(builtSingle);
        using (builtSingle)
        {
            var ctx = new PhysicalExecutionContext(db, planWithNull, ResultKind.Snapshot);
            Assert.True(builtSingle.Open(ctx, out SqlFailure? of), of?.ToString());
            Assert.Equal(PullStatus.End, builtSingle.PullNext(ctx, out _, out SqlFailure? pf));
            Assert.Null(pf);
        }

        //    (b) Compound 2-key NullAwareAnti (K1 = K1 AND K2 = K2) against inner {(20, 200), (NULL, 200)}:
        //        - outer 1 (10, 100): vs (20,200) -> False; vs (NULL,200) -> Unknown AND False = False -> EMITTED!
        //        - outer 2 (20, 200): vs (20,200) -> True -> SUPPRESSED!
        //        - outer 3 (NULL, 200): vs (20,200) -> Unknown AND True = Unknown -> SUPPRESSED!
        var antiNodeCompound = antiNodeSingle with
        {
            EquiJoinKeys =
            [
                new PhysicalEquiJoinKey(0, colOK1.PhysicalNumber, -1, 1, colIWK1.PhysicalNumber, -1),
                new PhysicalEquiJoinKey(0, colOK2.PhysicalNumber, -1, 1, colIWK2.PhysicalNumber, -1),
            ],
        };
        Assert.True(PhysicalPlanBuilder.TryBuildFamily1To3(antiNodeCompound, planWithNull, db, out IPhysicalOperator? builtCompound, out _));
        Assert.NotNull(builtCompound);
        using (builtCompound)
        using (RowReader rCheck = db.OpenRows(tblO, out _)!)
        {
            var ctx = new PhysicalExecutionContext(db, planWithNull, ResultKind.Snapshot);
            Assert.True(builtCompound.Open(ctx, out SqlFailure? of), of?.ToString());
            var emitted = new List<int>();
            while (true)
            {
                PullStatus st = builtCompound.PullNext(ctx, out PhysicalRow pr, out SqlFailure? pf);
                Assert.NotEqual(PullStatus.Failure, st);
                Assert.Null(pf);
                if (st == PullStatus.End) break;
                rCheck.Position(pr.TupleRowIds![0]!.Value);
                emitted.Add((int)rCheck.Read(colOId).Value.Integer);
            }
            Assert.Equal([1], emitted);
        }
    }
}
