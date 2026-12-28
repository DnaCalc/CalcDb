using BenchmarkDotNet.Attributes;
using CalcDb.Benchmarks.Infrastructure;
using Pia = Microsoft.Office.Interop.Access.Dao;

namespace CalcDb.Benchmarks.Workloads;

public class QueryBenchmarks : DaoBenchmarkBase
{
    private DaoSession? _session;

    [Params(500, 2000)]
    public int N { get; set; }

    [GlobalSetup]
    public void GlobalSetup() => SetupFor(Engine);

    public void SetupFor(EngineKind engine)
    {
        string fixture = PerfFixtureFactory.GetRelationalFixture(N);
        _session = new DaoSession(engine);
        _session.OpenFixtureCopy(fixture, readOnly: true);
    }

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        _session?.Dispose();
        _session = null;
    }

    /// <summary>SQL-04 / EXPR-07: Uncorrelated NOT IN subquery (currently re-executes inner SELECT per outer row, O(N*M)).</summary>
    [Benchmark, STAThread]
    public long NotInSubquery() => DrainSingleInt("SELECT Id FROM L WHERE Id NOT IN (SELECT Id FROM Miss)", Pia.RecordsetTypeEnum.dbOpenForwardOnly);

    /// <summary>SQL-05 / EXPR-07: Uncorrelated scalar aggregate subquery (recomputed per outer row, O(N*M)).</summary>
    [Benchmark, STAThread]
    public long ScalarSubquery()
    {
        Pia.Recordset? rs = null;
        Pia.Fields? fields = null;
        Pia.Field? f0 = null;
        Pia.Field? f1 = null;
        try
        {
            rs = _session!.Database.OpenRecordset(
                "SELECT L.Id, (SELECT Max(R.V) FROM R) AS Mx FROM L",
                Pia.RecordsetTypeEnum.dbOpenForwardOnly);
            fields = rs.Fields;
            f0 = fields[0];
            f1 = fields[1];
            long sum = 0;
            while (!rs.EOF)
            {
                sum += Convert.ToInt64(f0.Value) + Convert.ToInt64(f1.Value);
                rs.MoveNext();
            }
            return sum;
        }
        finally
        {
            DaoRelease.Release(ref f1);
            DaoRelease.Release(ref f0);
            DaoRelease.Release(ref fields);
            DaoRelease.CloseAndReleaseRecordset(ref rs);
        }
    }

    /// <summary>SQL-06 / EXPR-07: Correlated NOT EXISTS on primary key (currently full-scans Miss per outer row, O(N*M)).</summary>
    [Benchmark, STAThread]
    public long CorrelatedExists() => DrainSingleInt(
        "SELECT L.Id FROM L WHERE NOT EXISTS (SELECT 1 FROM Miss WHERE Miss.Id = L.Id)",
        Pia.RecordsetTypeEnum.dbOpenForwardOnly);

    /// <summary>SQL-07 / EXPR-08: GROUP BY on descending unindexed keys (currently O(G^2) sorted-list middle insertions).</summary>
    [Benchmark, STAThread]
    public long GroupDescending()
    {
        Pia.Recordset? rs = null;
        Pia.Fields? fields = null;
        Pia.Field? f0 = null;
        Pia.Field? f1 = null;
        try
        {
            rs = _session!.Database.OpenRecordset(
                "SELECT K, Count(*) AS C FROM H GROUP BY K",
                Pia.RecordsetTypeEnum.dbOpenSnapshot);
            fields = rs.Fields;
            f0 = fields[0];
            f1 = fields[1];
            long sum = 0;
            while (!rs.EOF)
            {
                sum += Convert.ToInt64(f0.Value) + Convert.ToInt64(f1.Value);
                rs.MoveNext();
            }
            return sum;
        }
        finally
        {
            DaoRelease.Release(ref f1);
            DaoRelease.Release(ref f0);
            DaoRelease.Release(ref fields);
            DaoRelease.CloseAndReleaseRecordset(ref rs);
        }
    }

    private long DrainSingleInt(string sql, Pia.RecordsetTypeEnum rsType)
    {
        Pia.Recordset? rs = null;
        Pia.Fields? fields = null;
        Pia.Field? f0 = null;
        try
        {
            rs = _session!.Database.OpenRecordset(sql, rsType);
            fields = rs.Fields;
            f0 = fields[0];
            long sum = 0;
            while (!rs.EOF)
            {
                sum += Convert.ToInt64(f0.Value);
                rs.MoveNext();
            }
            return sum;
        }
        finally
        {
            DaoRelease.Release(ref f0);
            DaoRelease.Release(ref fields);
            DaoRelease.CloseAndReleaseRecordset(ref rs);
        }
    }
}
