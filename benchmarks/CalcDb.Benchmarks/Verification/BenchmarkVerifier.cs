using System.Diagnostics;
using System.Globalization;
using CalcDb.Benchmarks.Infrastructure;
using CalcDb.Benchmarks.Workloads;

namespace CalcDb.Benchmarks.Verification;

public sealed record ParityCheckResult(
    string CaseName,
    bool Passed,
    long? AceValue,
    long? CalcDbValue,
    double AceMs,
    double CalcDbMs,
    string? Error);

/// <summary>
/// Executes every benchmark workload directly through both ACE and CalcDb on STA and asserts exact parity.
/// </summary>
public static class BenchmarkVerifier
{
    public static int RunAll(string? filter = null)
    {
        DaoEngineFactory.EnsureSta();
        var results = new List<ParityCheckResult>();

        void RunCase(string name, Func<EngineKind, long> run)
        {
            if (!string.IsNullOrWhiteSpace(filter) &&
                !name.Contains(filter, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            long? aceVal = null, calcVal = null;
            double aceMs = 0, calcMs = 0;
            string? error = null;
            try
            {
                var sw = Stopwatch.StartNew();
                aceVal = run(EngineKind.Ace);
                sw.Stop();
                aceMs = sw.Elapsed.TotalMilliseconds;
            }
            catch (Exception ex)
            {
                error = $"ACE error: {ex.GetType().Name}: {ex.Message}";
            }

            if (error is null)
            {
                try
                {
                    var sw = Stopwatch.StartNew();
                    calcVal = run(EngineKind.CalcDb);
                    sw.Stop();
                    calcMs = sw.Elapsed.TotalMilliseconds;
                }
                catch (Exception ex)
                {
                    error = $"CalcDb error: {ex.GetType().Name}: {ex.Message}";
                }
            }

            bool passed = error is null && aceVal == calcVal;
            if (error is null && aceVal != calcVal)
            {
                error = $"Value mismatch: ACE={aceVal}, CalcDb={calcVal}";
            }
            var result = new ParityCheckResult(name, passed, aceVal, calcVal, aceMs, calcMs, error);
            results.Add(result);

            string status = passed ? "MATCH" : "FAIL ";
            string ratio = passed && aceMs > 0.01 ? string.Create(CultureInfo.InvariantCulture, $"{calcMs / aceMs,6:F2}x") : "   n/a";
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"[{status}] {name,-42} ACE={aceMs,8:F1} ms  CalcDb={calcMs,8:F1} ms  ({ratio})  val={calcVal?.ToString(CultureInfo.InvariantCulture) ?? "-"}  {error ?? ""}"));
        }

        // 1. DaoReadBenchmarks (N=500, 2000)
        foreach (int n in new[] { 500, 2000 })
        {
            RunCase($"DaoRead.SnapshotScan(N={n})", e => RunRead(new DaoReadBenchmarks { N = n }, b => b.SetupFor(e), b => b.SnapshotScan(), b => b.GlobalCleanup()));
            RunCase($"DaoRead.SnapshotGetRows(N={n})", e => RunRead(new DaoReadBenchmarks { N = n }, b => b.SetupFor(e), b => b.SnapshotGetRows(), b => b.GlobalCleanup()));
            RunCase($"DaoRead.IndexedBookmarks(N={n})", e => RunRead(new DaoReadBenchmarks { N = n }, b => b.SetupFor(e), b => b.IndexedBookmarks(), b => b.GlobalCleanup()));
            RunCase($"DaoRead.SelectBookmarks(N={n})", e => RunRead(new DaoReadBenchmarks { N = n }, b => b.SetupFor(e), b => b.SelectBookmarks(), b => b.GlobalCleanup()));
        }

        // 2. JoinBenchmarks (N=500)
        RunCase("Join.JoinPrimary(N=500)", e => RunRead(new JoinBenchmarks { N = 500 }, b => b.SetupFor(e), b => b.JoinPrimary(), b => b.GlobalCleanup()));
        RunCase("Join.JoinComma(N=500)", e => RunRead(new JoinBenchmarks { N = 500 }, b => b.SetupFor(e), b => b.JoinComma(), b => b.GlobalCleanup()));
        RunCase("Join.JoinIndexedText(N=500)", e => RunRead(new JoinBenchmarks { N = 500 }, b => b.SetupFor(e), b => b.JoinIndexedText(), b => b.GlobalCleanup()));
        RunCase("Join.JoinThreeTables(N=500)", e => RunRead(new JoinBenchmarks { N = 500 }, b => b.SetupFor(e), b => b.JoinThreeTables(), b => b.GlobalCleanup()));

        // 3. QueryBenchmarks (N=500)
        RunCase("Query.NotInSubquery(N=500)", e => RunRead(new QueryBenchmarks { N = 500 }, b => b.SetupFor(e), b => b.NotInSubquery(), b => b.GlobalCleanup()));
        RunCase("Query.ScalarSubquery(N=500)", e => RunRead(new QueryBenchmarks { N = 500 }, b => b.SetupFor(e), b => b.ScalarSubquery(), b => b.GlobalCleanup()));
        RunCase("Query.CorrelatedExists(N=500)", e => RunRead(new QueryBenchmarks { N = 500 }, b => b.SetupFor(e), b => b.CorrelatedExists(), b => b.GlobalCleanup()));
        RunCase("Query.GroupDescending(N=500)", e => RunRead(new QueryBenchmarks { N = 500 }, b => b.SetupFor(e), b => b.GroupDescending(), b => b.GlobalCleanup()));

        // 4. ExpressionBenchmarks (Small)
        RunCase("Expr.AliasExpansion(Small)", e => RunRead(new ExpressionBenchmarks { Scale = WorkloadScale.Small }, b => b.SetupFor(e), b => b.AliasExpansion(), b => b.GlobalCleanup()));
        RunCase("Expr.VariableWidthInStr(Small)", e => RunRead(new ExpressionBenchmarks { Scale = WorkloadScale.Small }, b => b.SetupFor(e), b => b.VariableWidthInStr(), b => b.GlobalCleanup()));
        RunCase("Expr.DynamicLike(Small)", e => RunRead(new ExpressionBenchmarks { Scale = WorkloadScale.Small }, b => b.SetupFor(e), b => b.DynamicLike(), b => b.GlobalCleanup()));

        // 5. DaoWriteBenchmarks (N=500)
        RunCase("Write.InsertRowsInTransaction(N=500)", e => RunMutation(new DaoWriteBenchmarks { N = 500 }, b => b.SetupEngine(e), b => b.SetupDaoOpsIteration(), b => b.InsertRowsInTransaction(), b => b.IterationCleanup(), b => b.GlobalCleanup()));
        RunCase("Write.UpdateIndexedPayload(N=500)", e => RunMutation(new DaoWriteBenchmarks { N = 500 }, b => b.SetupEngine(e), b => b.SetupDaoOpsIteration(), b => b.UpdateIndexedPayload(), b => b.IterationCleanup(), b => b.GlobalCleanup()));
        RunCase("Write.SelectAddNew(N=500)", e => RunMutation(new DaoWriteBenchmarks { N = 500 }, b => b.SetupEngine(e), b => b.SetupDaoOpsIteration(), b => b.SelectAddNew(), b => b.IterationCleanup(), b => b.GlobalCleanup()));
        RunCase("Write.UpdateByPrimaryKey(N=500)", e => RunMutation(new DaoWriteBenchmarks { N = 500 }, b => b.SetupEngine(e), b => b.SetupDaoOpsIteration(), b => b.UpdateByPrimaryKey(), b => b.IterationCleanup(), b => b.GlobalCleanup()));
        RunCase("Write.DeleteFiltered(N=500)", e => RunMutation(new DaoWriteBenchmarks { N = 500 }, b => b.SetupEngine(e), b => b.SetupDaoOpsIteration(), b => b.DeleteFiltered(), b => b.IterationCleanup(), b => b.GlobalCleanup()));
        RunCase("Write.InsertForeignKey(N=500)", e => RunMutation(new DaoWriteBenchmarks { N = 500 }, b => b.SetupEngine(e), b => b.SetupFkIteration(), b => b.InsertForeignKey(), b => b.IterationCleanup(), b => b.GlobalCleanup()));
        RunCase("Write.CascadeDelete(N=500)", e => RunMutation(new DaoWriteBenchmarks { N = 500 }, b => b.SetupEngine(e), b => b.SetupCascadeIteration(), b => b.CascadeDelete(), b => b.IterationCleanup(), b => b.GlobalCleanup()));

        // 6. TransactionBenchmarks (Pages=128)
        RunCase("Txn.CommitDirtyExistingPages(P=128)", e => RunMutation(new TransactionBenchmarks { Pages = 128 }, b => b.SetupEngine(e), b => b.SetupExistingCommit(), b => b.CommitDirtyExistingPages(), b => b.IterationCleanup(), b => b.GlobalCleanup()));
        RunCase("Txn.CommitDirtyGrowthPages(P=128)", e => RunMutation(new TransactionBenchmarks { Pages = 128 }, b => b.SetupEngine(e), b => b.SetupGrowthCommit(), b => b.CommitDirtyGrowthPages(), b => b.IterationCleanup(), b => b.GlobalCleanup()));
        RunCase("Txn.ReadWithPendingChanges(P=128)", e => RunMutation(new TransactionBenchmarks { Pages = 128 }, b => b.SetupEngine(e), b => b.SetupReadWithPending(), b => b.ReadWithPendingChanges(), b => b.IterationCleanup(), b => b.GlobalCleanup()));

        // 7. LongValueBenchmarks (64 KiB)
        RunCase("LongValue.GetChunkOle(64K)", e => RunRead(new LongValueReadBenchmarks { SizeBytes = 65536 }, b => b.SetupFor(e), b => b.GetChunkOle(), b => b.GlobalCleanup()));
        RunCase("LongValue.GetChunkMemo(64K)", e => RunRead(new LongValueReadBenchmarks { SizeBytes = 65536 }, b => b.SetupFor(e), b => b.GetChunkMemo(), b => b.GlobalCleanup()));
        RunCase("LongValue.AppendChunkOle(64K)", e => RunMutation(new LongValueWriteBenchmarks { SizeBytes = 65536 }, b => b.SetupEngine(e), b => b.IterationSetup(), b => b.AppendChunkOle(), b => b.IterationCleanup(), b => b.GlobalCleanup()));
        RunCase("LongValue.AppendChunkMemo(64K)", e => RunMutation(new LongValueWriteBenchmarks { SizeBytes = 65536 }, b => b.SetupEngine(e), b => b.IterationSetup(), b => b.AppendChunkMemo(), b => b.IterationCleanup(), b => b.GlobalCleanup()));

        // 8. CatalogBenchmarks (Objects=50)
        RunCase("Catalog.EnumerateTableDefs(C=50)", e => RunMutation(new CatalogBenchmarks { Objects = 50 }, b => b.SetupEngine(e), b => b.IterationSetup(), b => b.EnumerateTableDefsAndFields(), b => b.IterationCleanup(), b => b.GlobalCleanup()));
        RunCase("Catalog.EnumerateQueryDefs(C=50)", e => RunMutation(new CatalogBenchmarks { Objects = 50 }, b => b.SetupEngine(e), b => b.IterationSetup(), b => b.EnumerateQueryDefs(), b => b.IterationCleanup(), b => b.GlobalCleanup()));
        RunCase("Catalog.ExecuteWithManyQueryDefs(C=50)", e => RunMutation(new CatalogBenchmarks { Objects = 50 }, b => b.SetupEngine(e), b => b.IterationSetup(), b => b.ExecuteWithManyQueryDefs(), b => b.IterationCleanup(), b => b.GlobalCleanup()));
        RunCase("Catalog.CreateTablesBatch(C=50)", e => RunMutation(new CatalogBenchmarks { Objects = 50 }, b => b.SetupEngine(e), b => b.IterationSetup(), b => b.CreateTablesBatch(), b => b.IterationCleanup(), b => b.GlobalCleanup()));
        RunCase("Catalog.CreateIndexPopulated(C=50)", e => RunMutation(new CatalogBenchmarks { Objects = 50 }, b => b.SetupEngine(e), b => b.IterationSetup(), b => b.CreateIndexPopulated(), b => b.IterationCleanup(), b => b.GlobalCleanup()));

        // 9. AdoBenchmarks (N=500)
        RunCase("Ado.GetRows(N=500)", e => RunRead(new AdoBenchmarks { N = 500 }, b => b.SetupFor(e), b => b.AdoGetRows(), b => b.GlobalCleanup()));
        RunCase("Ado.GetString(N=500)", e => RunRead(new AdoBenchmarks { N = 500 }, b => b.SetupFor(e), b => b.AdoGetString(), b => b.GlobalCleanup()));
        RunCase("Ado.GetRowsAndGetString(N=500)", e => RunRead(new AdoBenchmarks { N = 500 }, b => b.SetupFor(e), b => b.AdoGetRowsAndGetString(), b => b.GlobalCleanup()));

        // 10. PreparedQueryLoopBenchmarks (Iterations=100)
        RunCase("PreparedQuery.QueryDefParamLoop(I=100)", e => RunRead(new PreparedQueryLoopBenchmarks { Iterations = 100 }, b => b.SetupFor(e), b => b.QueryDefParamLoop(), b => b.GlobalCleanup()));
        RunCase("PreparedQuery.AdHocSqlParamLoop(I=100)", e => RunRead(new PreparedQueryLoopBenchmarks { Iterations = 100 }, b => b.SetupFor(e), b => b.AdHocSqlParamLoop(), b => b.GlobalCleanup()));

        // 11. WideGetRowsBenchmarks (N=1000)
        RunCase("WideGetRows.SnapshotMoveLastGetRows(N=1000)", e => RunRead(new WideGetRowsBenchmarks { N = 1000 }, b => b.SetupFor(e), b => b.SnapshotMoveLastGetRows(), b => b.GlobalCleanup()));
        RunCase("WideGetRows.DynasetMoveLastGetRows(N=1000)", e => RunRead(new WideGetRowsBenchmarks { N = 1000 }, b => b.SetupFor(e), b => b.DynasetMoveLastGetRows(), b => b.GlobalCleanup()));
        RunCase("WideGetRows.SnapshotMoveNextWideLoop(N=1000)", e => RunRead(new WideGetRowsBenchmarks { N = 1000 }, b => b.SetupFor(e), b => b.SnapshotMoveNextWideLoop(), b => b.GlobalCleanup()));
        RunCase("WideGetRows.DynasetMoveNextWideLoop(N=1000)", e => RunRead(new WideGetRowsBenchmarks { N = 1000 }, b => b.SetupFor(e), b => b.DynasetMoveNextWideLoop(), b => b.GlobalCleanup()));

        // 12. LargeJoinAndSpillBenchmarks (N=2000)
        RunCase("LargeJoin.DerivedJoinPk(N=2000)", e => RunRead(new LargeJoinAndSpillBenchmarks { N = 2000 }, b => b.SetupFor(e), b => b.DerivedJoinPk(), b => b.GlobalCleanup()));
        RunCase("LargeJoin.StarJoin4Way(N=2000)", e => RunRead(new LargeJoinAndSpillBenchmarks { N = 2000 }, b => b.SetupFor(e), b => b.StarJoin4Way(), b => b.GlobalCleanup()));
        RunCase("LargeJoin.Top50Ordered(N=2000)", e => RunRead(new LargeJoinAndSpillBenchmarks { N = 2000 }, b => b.SetupFor(e), b => b.Top50Ordered(), b => b.GlobalCleanup()));
        RunCase("LargeJoin.GroupByHighCard(N=2000)", e => RunRead(new LargeJoinAndSpillBenchmarks { N = 2000 }, b => b.SetupFor(e), b => b.GroupByHighCard(), b => b.GlobalCleanup()));

        int passedCount = results.Count(r => r.Passed);
        Console.WriteLine();
        Console.WriteLine($"Verification summary: {passedCount}/{results.Count} cases matched ACE.");
        return passedCount == results.Count ? 0 : 1;
    }

    private static long RunRead<T>(T bench, Action<T> setup, Func<T, long> exec, Action<T> cleanup)
    {
        setup(bench);
        try
        {
            return exec(bench);
        }
        finally
        {
            cleanup(bench);
        }
    }

    private static long RunMutation<T>(T bench, Action<T> globalSetup, Action<T> iterSetup, Func<T, long> exec, Action<T> iterCleanup, Action<T> globalCleanup)
    {
        globalSetup(bench);
        try
        {
            iterSetup(bench);
            try
            {
                return exec(bench);
            }
            finally
            {
                iterCleanup(bench);
            }
        }
        finally
        {
            globalCleanup(bench);
        }
    }
}
