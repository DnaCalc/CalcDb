using System.Text;
using BenchmarkDotNet.Attributes;
using CalcDb.Benchmarks.Infrastructure;
using Pia = Microsoft.Office.Interop.Access.Dao;

namespace CalcDb.Benchmarks.Workloads;

public enum WorkloadScale
{
    Small,
    Large,
}

public class ExpressionBenchmarks : DaoBenchmarkBase
{
    private DaoSession? _session;
    private Pia.Database? _exprDb;
    private Pia.Database? _searchDb;
    private Pia.Database? _likeDb;
    private string? _workDir;
    private string _aliasSql = "";

    [Params(WorkloadScale.Small, WorkloadScale.Large)]
    public WorkloadScale Scale { get; set; }

    [GlobalSetup]
    public void GlobalSetup() => SetupFor(Engine);

    public void SetupFor(EngineKind engine)
    {
        int depth = Scale == WorkloadScale.Small ? 4 : 10;
        _aliasSql = BuildAliasSql(depth);
        int sizeBytes = Scale == WorkloadScale.Small ? 65536 : 262144;
        int n = Scale == WorkloadScale.Small ? 500 : 2000;

        _session = new DaoSession(engine);
        _workDir = Path.Combine(Path.GetTempPath(), "CalcDb.Benchmarks", $"expr-{Environment.ProcessId}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_workDir);

        string exprCopy = Path.Combine(_workDir, "expr.accdb");
        string searchCopy = Path.Combine(_workDir, "search.accdb");
        string likeCopy = Path.Combine(_workDir, "like.accdb");
        File.Copy(PerfFixtureFactory.GetExprAliasFixture(), exprCopy, overwrite: true);
        File.Copy(PerfFixtureFactory.GetLongValueFixture(sizeBytes), searchCopy, overwrite: true);
        File.Copy(PerfFixtureFactory.GetRelationalFixture(n), likeCopy, overwrite: true);

        _exprDb = _session.Workspace.OpenDatabase(exprCopy, false, true);
        _searchDb = _session.Workspace.OpenDatabase(searchCopy, false, true);
        _likeDb = _session.Workspace.OpenDatabase(likeCopy, false, true);
    }

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        DaoRelease.CloseAndReleaseDatabase(ref _likeDb);
        DaoRelease.CloseAndReleaseDatabase(ref _searchDb);
        DaoRelease.CloseAndReleaseDatabase(ref _exprDb);
        _session?.Dispose();
        _session = null;
        if (_workDir is not null && Directory.Exists(_workDir))
        {
            try { Directory.Delete(_workDir, recursive: true); } catch { }
            _workDir = null;
        }
    }

    /// <summary>SQL-15 / EXPR-01: Chained calculated aliases (currently O(2^D) instruction expansion).</summary>
    [Benchmark, STAThread]
    public long AliasExpansion()
    {
        Pia.Recordset? rs = null;
        Pia.Fields? fields = null;
        Pia.Field? fLast = null;
        try
        {
            rs = _exprDb!.OpenRecordset(_aliasSql, Pia.RecordsetTypeEnum.dbOpenForwardOnly);
            fields = rs.Fields;
            fLast = fields[fields.Count - 1];
            double sum = 0;
            while (!rs.EOF)
            {
                sum += Convert.ToDouble(fLast.Value);
                rs.MoveNext();
            }
            return (long)Math.Round(sum * 1000.0);
        }
        finally
        {
            DaoRelease.Release(ref fLast);
            DaoRelease.Release(ref fields);
            DaoRelease.CloseAndReleaseRecordset(ref rs);
        }
    }

    /// <summary>EXPR-04 / EXPR-13: Case-insensitive InStr over variable-width collation string (ß) without match (O(L^3)).</summary>
    [Benchmark, STAThread]
    public long VariableWidthInStr()
    {
        Pia.Recordset? rs = null;
        Pia.Fields? fields = null;
        Pia.Field? f0 = null;
        try
        {
            rs = _searchDb!.OpenRecordset("SELECT InStr(1, [M], 'z', 1) AS Pos FROM SearchT", Pia.RecordsetTypeEnum.dbOpenForwardOnly);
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

    /// <summary>EXPR-14 / SQL-42d: Dynamic LIKE pattern compiled from column value per row.</summary>
    [Benchmark, STAThread]
    public long DynamicLike()
    {
        Pia.Recordset? rs = null;
        Pia.Fields? fields = null;
        Pia.Field? f0 = null;
        try
        {
            rs = _likeDb!.OpenRecordset("SELECT Id FROM H WHERE S LIKE Pat", Pia.RecordsetTypeEnum.dbOpenForwardOnly);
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

    private static string BuildAliasSql(int depth)
    {
        var sb = new StringBuilder("SELECT X AS A0");
        for (int i = 1; i <= depth; i++)
        {
            sb.Append($", [A{i - 1}]+[A{i - 1}] AS A{i}");
        }
        sb.Append(" FROM ExprT");
        return sb.ToString();
    }
}
