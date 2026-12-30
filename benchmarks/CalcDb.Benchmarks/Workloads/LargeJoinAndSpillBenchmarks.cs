using BenchmarkDotNet.Attributes;
using CalcDb.Benchmarks.Infrastructure;
using Pia = Microsoft.Office.Interop.Access.Dao;

namespace CalcDb.Benchmarks.Workloads;

/// <summary>
/// Large join, Top-N, and high-cardinality aggregation benchmarks (v1.3.1-master-plan §4.1, Perf-5/6/10):
/// derived-table x PK join, 4-way star schema join, <c>TOP 50 ORDER BY</c>, and high-cardinality <c>GROUP BY + DISTINCT</c>.
/// </summary>
public class LargeJoinAndSpillBenchmarks : DaoBenchmarkBase
{
    private DaoSession? _session;

    [Params(2000, 5000)]
    public int N { get; set; }

    [GlobalSetup]
    public void GlobalSetup() => SetupFor(Engine);

    public void SetupFor(EngineKind engine)
    {
        string fixture = PerfFixtureFactory.GetLargeJoinFixture(N);
        _session = new DaoSession(engine);
        _session.OpenFixtureCopy(fixture, readOnly: true);
    }

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        _session?.Dispose();
        _session = null;
    }

    [Benchmark, STAThread]
    public long DerivedJoinPk() => DrainQuery(
        "SELECT s.ShareholderId, s.HolderName, h.TotalShares " +
        "FROM (SELECT ShareholderId, SUM(Shares) AS TotalShares FROM Holdings GROUP BY ShareholderId) AS h " +
        "INNER JOIN Shareholders AS s ON h.ShareholderId = s.ShareholderId " +
        "ORDER BY h.TotalShares DESC, s.ShareholderId ASC",
        3);

    [Benchmark, STAThread]
    public long StarJoin4Way() => DrainQuery(
        "SELECT f.SaleId, r.RegionCode, p.CategoryCode, c.ChannelName, f.Amount " +
        "FROM ((FactSales AS f INNER JOIN DimRegion AS r ON f.RegionId = r.RegionId) " +
        "INNER JOIN DimProduct AS p ON f.ProductId = p.ProductId) " +
        "INNER JOIN DimChannel AS c ON f.ChannelId = c.ChannelId " +
        "WHERE r.Active = 1 AND p.Tier = 1 AND c.IsOnline = 1 " +
        "ORDER BY f.SaleId",
        5);

    [Benchmark, STAThread]
    public long Top50Ordered() => DrainQuery(
        "SELECT TOP 50 Id, Val, Tag FROM BigT ORDER BY Val DESC, Id ASC",
        3);

    [Benchmark, STAThread]
    public long GroupByHighCard() => DrainQuery(
        "SELECT DISTINCT GrpKey, COUNT(*) AS Cnt, SUM(Val) AS TotalVal FROM BigT GROUP BY GrpKey",
        3);

    private long DrainQuery(string sql, int colCount)
    {
        Pia.Recordset? rs = null;
        Pia.Fields? fields = null;
        Pia.Field?[] cached = new Pia.Field?[colCount];
        try
        {
            rs = _session!.Database.OpenRecordset(sql, Pia.RecordsetTypeEnum.dbOpenSnapshot);
            fields = rs.Fields;
            for (int c = 0; c < colCount; c++)
            {
                cached[c] = fields[c];
            }
            long sink = 0;
            while (!rs.EOF)
            {
                for (int c = 0; c < colCount; c++)
                {
                    object? v = cached[c]!.Value;
                    sink ^= v switch
                    {
                        null or DBNull => 0x5A5A5A5AL,
                        int i => i,
                        long l => l,
                        double d => (long)Math.Round(d * 100.0),
                        string s => s.Length,
                        _ => 0L,
                    };
                }
                rs.MoveNext();
            }
            return sink;
        }
        finally
        {
            for (int c = 0; c < cached.Length; c++)
            {
                DaoRelease.Release(ref cached[c]);
            }
            DaoRelease.Release(ref fields);
            DaoRelease.CloseAndReleaseRecordset(ref rs);
        }
    }
}
