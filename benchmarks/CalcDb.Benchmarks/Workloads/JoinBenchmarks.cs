using BenchmarkDotNet.Attributes;
using CalcDb.Benchmarks.Infrastructure;
using Pia = Microsoft.Office.Interop.Access.Dao;

namespace CalcDb.Benchmarks.Workloads;

public class JoinBenchmarks : DaoBenchmarkBase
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

    /// <summary>SQL-01 / EXPR-05: Primary-key INNER JOIN (currently O(N*M) nested loop, 4M pairs at N=2000).</summary>
    [Benchmark, STAThread]
    public long JoinPrimary() => RunScalarCount("SELECT Count(*) AS C FROM L INNER JOIN R ON L.Id = R.Id");

    /// <summary>SQL-02 / EXPR-06: Comma-style equality join (currently materializes O(N*M) Cartesian product).</summary>
    [Benchmark, STAThread]
    public long JoinComma() => RunScalarCount("SELECT Count(*) AS C FROM L, R WHERE L.Id = R.Id");

    /// <summary>SQL-08 / EXPR-05: Indexed Text INNER JOIN with disjoint prefixes (exposes repeated key encoding per unsuccessful pair).</summary>
    [Benchmark, STAThread]
    public long JoinIndexedText() => RunScalarCount("SELECT Count(*) AS C FROM TL INNER JOIN TR ON TL.Txt = TR.Txt");

    /// <summary>SQL-03: Three-table nested join (O(M^3) candidate combinations).</summary>
    [Benchmark, STAThread]
    public long JoinThreeTables() => RunScalarCount(
        "SELECT Count(*) AS C FROM (J1 INNER JOIN J2 ON J1.K = J2.K) INNER JOIN J3 ON J2.Id = J3.Id");

    private long RunScalarCount(string sql)
    {
        Pia.Recordset? rs = null;
        Pia.Fields? fields = null;
        Pia.Field? f0 = null;
        try
        {
            rs = _session!.Database.OpenRecordset(sql, Pia.RecordsetTypeEnum.dbOpenSnapshot);
            fields = rs.Fields;
            f0 = fields[0];
            return Convert.ToInt64(f0.Value);
        }
        finally
        {
            DaoRelease.Release(ref f0);
            DaoRelease.Release(ref fields);
            DaoRelease.CloseAndReleaseRecordset(ref rs);
        }
    }
}
