using BenchmarkDotNet.Attributes;
using CalcDb.Benchmarks.Infrastructure;
using Pia = Microsoft.Office.Interop.Access.Dao;

namespace CalcDb.Benchmarks.Workloads;

/// <summary>
/// Prepared <c>QueryDef</c> parameter-loop benchmarks (v1.3.1-master-plan §4.1, Perf-7): measures repeated
/// <c>qdf.Parameters(0) = i : Set rs = qdf.OpenRecordset() : rs.GetRows() : rs.Close</c> versus ad-hoc SQL re-execution.
/// </summary>
public class PreparedQueryLoopBenchmarks : DaoBenchmarkBase
{
    private const int CategoryCount = 200;
    private const int RowsPerCategory = 10;

    private DaoSession? _session;
    private Pia.QueryDefs? _queryDefs;
    private Pia.QueryDef? _qdf;

    [Params(100, 500)]
    public int Iterations { get; set; }

    [GlobalSetup]
    public void GlobalSetup() => SetupFor(Engine);

    public void SetupFor(EngineKind engine)
    {
        string fixture = PerfFixtureFactory.GetPreparedQueryFixture(CategoryCount, RowsPerCategory);
        _session = new DaoSession(engine);
        _session.OpenFixtureCopy(fixture, readOnly: true);
        _queryDefs = _session.Database.QueryDefs;
        _qdf = _queryDefs["Q_ByCategory"];
    }

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        DaoRelease.Release(ref _qdf);
        DaoRelease.Release(ref _queryDefs);
        _session?.Dispose();
        _session = null;
    }

    [Benchmark, STAThread]
    public long QueryDefParamLoop()
    {
        Pia.QueryDef qdf = _qdf!;
        long sum = 0;
        for (int i = 0; i < Iterations; i++)
        {
            int cat = 1 + (i % CategoryCount);
            Pia.Parameters? prms = null;
            Pia.Parameter? prm = null;
            Pia.Recordset? rs = null;
            try
            {
                prms = qdf.Parameters;
                prm = prms[0];
                prm.Value = cat;
                rs = qdf.OpenRecordset(Pia.RecordsetTypeEnum.dbOpenSnapshot);
                var arr = (object[,])rs.GetRows(100);
                int count = arr.GetLength(1);
                for (int r = 0; r < count; r++)
                {
                    sum += Convert.ToInt64(arr[0, r]);
                }
            }
            finally
            {
                DaoRelease.CloseAndReleaseRecordset(ref rs);
                DaoRelease.Release(ref prm);
                DaoRelease.Release(ref prms);
            }
        }
        return sum;
    }

    [Benchmark, STAThread]
    public long AdHocSqlParamLoop()
    {
        Pia.Database db = _session!.Database;
        long sum = 0;
        for (int i = 0; i < Iterations; i++)
        {
            int cat = 1 + (i % CategoryCount);
            Pia.Recordset? rs = null;
            try
            {
                rs = db.OpenRecordset(
                    $"SELECT ItemId, Amount, Code FROM Items WHERE CategoryId = {cat} ORDER BY ItemId",
                    Pia.RecordsetTypeEnum.dbOpenSnapshot);
                var arr = (object[,])rs.GetRows(100);
                int count = arr.GetLength(1);
                for (int r = 0; r < count; r++)
                {
                    sum += Convert.ToInt64(arr[0, r]);
                }
            }
            finally
            {
                DaoRelease.CloseAndReleaseRecordset(ref rs);
            }
        }
        return sum;
    }
}
