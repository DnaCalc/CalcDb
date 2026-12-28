using BenchmarkDotNet.Attributes;
using CalcDb.Benchmarks.Infrastructure;
using Pia = Microsoft.Office.Interop.Access.Dao;

namespace CalcDb.Benchmarks.Workloads;

[MutationBenchmark]
public class CatalogBenchmarks : DaoBenchmarkBase
{
    private DaoSession? _session;
    private string _fixturePath = "";
    private string[] _executeSqls = [];
    private string[] _createTableSqls = [];

    [Params(50, 200)]
    public int Objects { get; set; }

    [GlobalSetup]
    public void GlobalSetup() => SetupEngine(Engine);

    public void SetupEngine(EngineKind engine)
    {
        _fixturePath = PerfFixtureFactory.GetCatalogFixture(Objects);
        _session = new DaoSession(engine);

        _executeSqls = new string[32];
        for (int i = 0; i < _executeSqls.Length; i++)
        {
            _executeSqls[i] = $"UPDATE T0001 SET V = V + 1 WHERE Id = {i + 1}";
        }

        _createTableSqls = new string[10];
        for (int i = 0; i < _createTableSqls.Length; i++)
        {
            _createTableSqls[i] = $"CREATE TABLE NewBench{i:D2} (Id LONG, V LONG)";
        }
    }

    [IterationSetup]
    public void IterationSetup() => _session!.OpenFixtureCopy(_fixturePath, readOnly: false);

    [IterationCleanup]
    public void IterationCleanup()
    {
        _session?.SafeRollbackIfNeeded();
        _session?.CloseDatabaseAndDeleteCopy();
    }

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        _session?.Dispose();
        _session = null;
    }

    /// <summary>CAT-03 / CAT-04 / CAT-13: First acquisition and full enumeration of TableDefs and their Fields (O(N^2) insertion sort + scans).</summary>
    [Benchmark, STAThread]
    public long EnumerateTableDefsAndFields()
    {
        Pia.TableDefs? tds = null;
        try
        {
            tds = _session!.Database.TableDefs;
            int count = tds.Count;
            long total = 0;
            for (int i = 0; i < count; i++)
            {
                Pia.TableDef? td = null;
                Pia.Fields? fields = null;
                try
                {
                    td = tds[i];
                    string name = td.Name;
                    if (name.StartsWith("MSys", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    fields = td.Fields;
                    total += name.Length + fields.Count;
                }
                finally
                {
                    DaoRelease.Release(ref fields);
                    DaoRelease.Release(ref td);
                }
            }
            return total;
        }
        finally
        {
            DaoRelease.Release(ref tds);
        }
    }

    /// <summary>CAT-02 / CAT-03 / CAT-22: First acquisition and full enumeration of QueryDefs (O(N^2) insertion sort).</summary>
    [Benchmark, STAThread]
    public long EnumerateQueryDefs()
    {
        Pia.QueryDefs? qds = null;
        try
        {
            qds = _session!.Database.QueryDefs;
            int count = qds.Count;
            long total = 0;
            for (int i = 0; i < count; i++)
            {
                Pia.QueryDef? qd = null;
                try
                {
                    qd = qds[i];
                    total += qd.Name.Length + qd.SQL.Length;
                }
                finally
                {
                    DaoRelease.Release(ref qd);
                }
            }
            return total;
        }
        finally
        {
            DaoRelease.Release(ref qds);
        }
    }

    /// <summary>CAT-02: Ordinary Database.Execute statements when C unrelated saved QueryDefs exist.</summary>
    [Benchmark, STAThread]
    public long ExecuteWithManyQueryDefs()
    {
        Pia.Database db = _session!.Database;
        long total = 0;
        for (int i = 0; i < _executeSqls.Length; i++)
        {
            db.Execute(_executeSqls[i], Pia.RecordsetOptionEnum.dbFailOnError);
            total += db.RecordsAffected;
        }
        return total;
    }

    /// <summary>CAT-01 / CAT-03 / CAT-07: Batch CREATE TABLE in a database already containing C tables.</summary>
    [Benchmark, STAThread]
    public long CreateTablesBatch()
    {
        Pia.Database db = _session!.Database;
        for (int i = 0; i < _createTableSqls.Length; i++)
        {
            db.Execute(_createTableSqls[i], Pia.RecordsetOptionEnum.dbFailOnError);
        }
        return _createTableSqls.Length;
    }

    /// <summary>CAT-07 / CAT-19: CREATE INDEX on populated table T0001 (exposes O(E*P) SchemaWriter lock list).</summary>
    [Benchmark, STAThread]
    public long CreateIndexPopulated()
    {
        _session!.Database.Execute("CREATE INDEX IX_Pad ON T0001 (Pad)", Pia.RecordsetOptionEnum.dbFailOnError);
        return 1;
    }
}
