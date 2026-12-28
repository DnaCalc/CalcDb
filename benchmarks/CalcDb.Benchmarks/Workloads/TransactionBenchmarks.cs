using BenchmarkDotNet.Attributes;
using CalcDb.Benchmarks.Infrastructure;
using Pia = Microsoft.Office.Interop.Access.Dao;

namespace CalcDb.Benchmarks.Workloads;

[MutationBenchmark]
public class TransactionBenchmarks : DaoBenchmarkBase
{
    private DaoSession? _session;
    private string _fixturePath = "";

    [Params(128, 512)]
    public int Pages { get; set; }

    [GlobalSetup]
    public void GlobalSetup() => SetupEngine(Engine);

    public void SetupEngine(EngineKind engine)
    {
        _fixturePath = PerfFixtureFactory.GetTransactionFixture(Pages);
        _session = new DaoSession(engine);
    }

    [IterationSetup(Target = nameof(CommitDirtyExistingPages))]
    public void SetupExistingCommit()
    {
        _session!.OpenFixtureCopy(_fixturePath, readOnly: false);
        _session.Workspace.BeginTrans();
        _session.Database.Execute("UPDATE Wide SET Marker = Marker + 1", Pia.RecordsetOptionEnum.dbFailOnError);
    }

    [IterationSetup(Target = nameof(CommitDirtyGrowthPages))]
    public void SetupGrowthCommit()
    {
        _session!.OpenFixtureCopy(_fixturePath, readOnly: false);
        _session.Workspace.BeginTrans();
        _session.Database.Execute("INSERT INTO WideDst SELECT * FROM Wide", Pia.RecordsetOptionEnum.dbFailOnError);
    }

    [IterationSetup(Target = nameof(ReadWithPendingChanges))]
    public void SetupReadWithPending()
    {
        _session!.OpenFixtureCopy(_fixturePath, readOnly: false);
        _session.Workspace.BeginTrans();
        _session.Database.Execute("UPDATE Wide SET Marker = Marker + 1", Pia.RecordsetOptionEnum.dbFailOnError);
    }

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

    /// <summary>FMT-01 / FMT-02 / ISAM-03: CommitTrans on P dirty existing pages (isolates O(P^2) ProgramCompiler.Compile).</summary>
    [Benchmark, STAThread]
    public long CommitDirtyExistingPages()
    {
        _session!.Workspace.CommitTrans(0);
        return Pages;
    }

    /// <summary>FMT-01 / FMT-02 / ISAM-03: CommitTrans on P newly appended growth pages (isolates O(P^2) growth-edge fanout).</summary>
    [Benchmark, STAThread]
    public long CommitDirtyGrowthPages()
    {
        _session!.Workspace.CommitTrans(0);
        return Pages;
    }

    /// <summary>COM-03 / COM-11 / ISAM-14: Reading unrelated 512-row table T while P changes are pending in transaction.</summary>
    [Benchmark, STAThread]
    public long ReadWithPendingChanges()
    {
        Pia.Recordset? rs = null;
        Pia.Fields? fields = null;
        Pia.Field? fId = null;
        Pia.Field? fV = null;
        try
        {
            rs = _session!.Database.OpenRecordset("SELECT Id, V, S FROM T ORDER BY Id", Pia.RecordsetTypeEnum.dbOpenSnapshot);
            fields = rs.Fields;
            fId = fields[0];
            fV = fields[1];
            long sum = 0;
            while (!rs.EOF)
            {
                sum += Convert.ToInt64(fId.Value) + Convert.ToInt64(fV.Value);
                rs.MoveNext();
            }
            return sum;
        }
        finally
        {
            DaoRelease.Release(ref fV);
            DaoRelease.Release(ref fId);
            DaoRelease.Release(ref fields);
            DaoRelease.CloseAndReleaseRecordset(ref rs);
        }
    }
}
