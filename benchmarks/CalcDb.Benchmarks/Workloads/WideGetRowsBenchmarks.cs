using BenchmarkDotNet.Attributes;
using CalcDb.Benchmarks.Infrastructure;
using Pia = Microsoft.Office.Interop.Access.Dao;

namespace CalcDb.Benchmarks.Workloads;

/// <summary>
/// Wide 10-column mixed-type DAO <c>GetRows</c> and <c>MoveNext</c> benchmarks (v1.3.1-master-plan §4.1, Perf-1/2/4):
/// measures <c>MoveLast -&gt; RecordCount -&gt; MoveFirst -&gt; GetRows(RecordCount)</c> and cached-field VBA loops across
/// <c>dbOpenSnapshot</c> and <c>dbOpenDynaset</c>.
/// </summary>
public class WideGetRowsBenchmarks : DaoBenchmarkBase
{
    private const string WideSql = "SELECT Id, I4, Dbl, Cur, Dt, Txt1, Txt2, OptLong, OptTxt, Flag FROM WideT";
    private DaoSession? _session;

    [Params(1000, 4000)]
    public int N { get; set; }

    [GlobalSetup]
    public void GlobalSetup() => SetupFor(Engine);

    public void SetupFor(EngineKind engine)
    {
        string fixture = PerfFixtureFactory.GetWideFixture(N);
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
    public long SnapshotMoveLastGetRows() => RunMoveLastGetRows(Pia.RecordsetTypeEnum.dbOpenSnapshot);

    [Benchmark, STAThread]
    public long DynasetMoveLastGetRows() => RunMoveLastGetRows(Pia.RecordsetTypeEnum.dbOpenDynaset);

    [Benchmark, STAThread]
    public long SnapshotMoveNextWideLoop() => RunMoveNextWideLoop(Pia.RecordsetTypeEnum.dbOpenSnapshot);

    [Benchmark, STAThread]
    public long DynasetMoveNextWideLoop() => RunMoveNextWideLoop(Pia.RecordsetTypeEnum.dbOpenDynaset);

    private long RunMoveLastGetRows(Pia.RecordsetTypeEnum rsType)
    {
        Pia.Recordset? rs = null;
        try
        {
            rs = _session!.Database.OpenRecordset(WideSql, rsType);
            rs.MoveLast();
            int count = rs.RecordCount;
            rs.MoveFirst();
            var arr = (object[,])rs.GetRows(count);
            int cols = arr.GetLength(0);
            int rows = arr.GetLength(1);
            long sink = 0;
            for (int r = 0; r < rows; r++)
            {
                for (int c = 0; c < cols; c++)
                {
                    sink ^= DigestCell(arr[c, r]);
                }
            }
            return sink;
        }
        finally
        {
            DaoRelease.CloseAndReleaseRecordset(ref rs);
        }
    }

    private long RunMoveNextWideLoop(Pia.RecordsetTypeEnum rsType)
    {
        Pia.Recordset? rs = null;
        Pia.Fields? fields = null;
        Pia.Field?[] cached = new Pia.Field?[10];
        try
        {
            rs = _session!.Database.OpenRecordset(WideSql, rsType);
            fields = rs.Fields;
            for (int c = 0; c < 10; c++)
            {
                cached[c] = fields[c];
            }
            long sink = 0;
            while (!rs.EOF)
            {
                for (int c = 0; c < 10; c++)
                {
                    sink ^= DigestCell(cached[c]!.Value);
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

    private static long DigestCell(object? v) => v switch
    {
        null or DBNull => 0x5A5A5A5AL,
        int i => i,
        short s => s,
        long l => l,
        double d => (long)Math.Round(d * 100.0),
        decimal m => decimal.ToOACurrency(m),
        DateTime dt => (long)Math.Round(dt.ToOADate() * 86400.0),
        bool b => b ? 1L : 0L,
        string s => s.Length,
        _ => 0L,
    };
}
