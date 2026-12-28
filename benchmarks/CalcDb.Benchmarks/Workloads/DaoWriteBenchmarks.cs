using BenchmarkDotNet.Attributes;
using CalcDb.Benchmarks.Infrastructure;
using Pia = Microsoft.Office.Interop.Access.Dao;

namespace CalcDb.Benchmarks.Workloads;

[MutationBenchmark]
public class DaoWriteBenchmarks : DaoBenchmarkBase
{
    private DaoSession? _session;
    private string _daoOpsFixture = "";
    private string _fkFixture = "";
    private string _cascadeFixture = "";
    private string[] _insertStrings = [];
    private string[] _pointUpdateSql = [];

    [Params(500, 2000)]
    public int N { get; set; }

    [GlobalSetup]
    public void GlobalSetup() => SetupEngine(Engine);

    public void SetupEngine(EngineKind engine)
    {
        _daoOpsFixture = PerfFixtureFactory.GetDaoOpsFixture(N);
        _fkFixture = PerfFixtureFactory.GetForeignKeyFixture(N);
        _cascadeFixture = PerfFixtureFactory.GetCascadeFixture(N);
        _session = new DaoSession(engine);

        string pad = new('z', 112);
        _insertStrings = new string[N];
        for (int i = 0; i < N; i++)
        {
            _insertStrings[i] = pad + (i + 1).ToString("D8");
        }

        const int pointUpdates = 100;
        _pointUpdateSql = new string[pointUpdates];
        for (int i = 0; i < pointUpdates; i++)
        {
            int targetId = Math.Min(N, Math.Max(1, ((i + 1) * N) / pointUpdates));
            _pointUpdateSql[i] = $"UPDATE T SET V = V + 1 WHERE Id = {targetId}";
        }
    }

    [IterationSetup(Targets = [nameof(InsertRowsInTransaction), nameof(UpdateIndexedPayload), nameof(SelectAddNew), nameof(UpdateByPrimaryKey), nameof(DeleteFiltered)])]
    public void SetupDaoOpsIteration() => _session!.OpenFixtureCopy(_daoOpsFixture, readOnly: false);

    [IterationSetup(Target = nameof(InsertForeignKey))]
    public void SetupFkIteration() => _session!.OpenFixtureCopy(_fkFixture, readOnly: false);

    [IterationSetup(Target = nameof(CascadeDelete))]
    public void SetupCascadeIteration() => _session!.OpenFixtureCopy(_cascadeFixture, readOnly: false);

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

    /// <summary>ISAM-02/03/04/05 / COM-02/03 / FMT-01/02/06: Bulk AddNew/Update inside an explicit transaction.</summary>
    [Benchmark, STAThread]
    public long InsertRowsInTransaction()
    {
        Pia.Workspace ws = _session!.Workspace;
        Pia.Recordset? rs = null;
        Pia.Fields? fields = null;
        Pia.Field? fId = null, fV = null, fD = null, fFlag = null, fS = null;
        try
        {
            ws.BeginTrans();
            rs = _session.Database.OpenRecordset("AddT", Pia.RecordsetTypeEnum.dbOpenTable);
            fields = rs.Fields;
            fId = fields["Id"];
            fV = fields["V"];
            fD = fields["D"];
            fFlag = fields["Flag"];
            fS = fields["S"];

            string[] strings = _insertStrings;
            for (int i = 0; i < N; i++)
            {
                int id = i + 1;
                rs.AddNew();
                fId.Value = id;
                fV.Value = id % 97;
                fD.Value = 1;
                fFlag.Value = id % 2;
                fS.Value = strings[i];
                rs.Update();
            }
            ws.CommitTrans(0);
            return N;
        }
        finally
        {
            DaoRelease.Release(ref fS);
            DaoRelease.Release(ref fFlag);
            DaoRelease.Release(ref fD);
            DaoRelease.Release(ref fV);
            DaoRelease.Release(ref fId);
            DaoRelease.Release(ref fields);
            DaoRelease.CloseAndReleaseRecordset(ref rs);
        }
    }

    /// <summary>ISAM-01 / FMT-03 / COM-06: Indexed table cursor Edit/Update of non-key payload (currently O(N^2) index restarts).</summary>
    [Benchmark, STAThread]
    public long UpdateIndexedPayload()
    {
        Pia.Workspace ws = _session!.Workspace;
        Pia.Recordset? rs = null;
        Pia.Fields? fields = null;
        Pia.Field? fV = null;
        try
        {
            ws.BeginTrans();
            rs = _session.Database.OpenRecordset("T", Pia.RecordsetTypeEnum.dbOpenTable);
            rs.Index = "PK_T";
            fields = rs.Fields;
            fV = fields["V"];
            long updated = 0;
            rs.MoveFirst();
            while (!rs.EOF)
            {
                rs.Edit();
                fV.Value = Convert.ToInt32(fV.Value) + 1;
                rs.Update();
                updated++;
                rs.MoveNext();
            }
            ws.CommitTrans(0);
            return updated;
        }
        finally
        {
            DaoRelease.Release(ref fV);
            DaoRelease.Release(ref fields);
            DaoRelease.CloseAndReleaseRecordset(ref rs);
        }
    }

    /// <summary>COM-08: Dynaset SELECT AddNew loop after MoveLast (currently O(N*K) position restoration).</summary>
    [Benchmark, STAThread]
    public long SelectAddNew()
    {
        int toAdd = N / 5;
        Pia.Workspace ws = _session!.Workspace;
        Pia.Recordset? rs = null;
        Pia.Fields? fields = null;
        Pia.Field? fId = null, fV = null;
        try
        {
            ws.BeginTrans();
            rs = _session.Database.OpenRecordset("SELECT Id, V FROM T ORDER BY Id", Pia.RecordsetTypeEnum.dbOpenDynaset);
            rs.MoveLast();
            fields = rs.Fields;
            fId = fields["Id"];
            fV = fields["V"];
            for (int i = 1; i <= toAdd; i++)
            {
                rs.AddNew();
                fId.Value = N + i;
                fV.Value = i % 97;
                rs.Update();
            }
            ws.CommitTrans(0);
            return toAdd;
        }
        finally
        {
            DaoRelease.Release(ref fV);
            DaoRelease.Release(ref fId);
            DaoRelease.Release(ref fields);
            DaoRelease.CloseAndReleaseRecordset(ref rs);
        }
    }

    /// <summary>SQL-11 / COM-04 / ISAM-06: 100 primary-key point UPDATEs (currently full-table scan per statement).</summary>
    [Benchmark, STAThread]
    public long UpdateByPrimaryKey()
    {
        Pia.Database db = _session!.Database;
        string[] sqls = _pointUpdateSql;
        long total = 0;
        for (int i = 0; i < sqls.Length; i++)
        {
            db.Execute(sqls[i], Pia.RecordsetOptionEnum.dbFailOnError);
            total += db.RecordsAffected;
        }
        return total;
    }

    /// <summary>SQL-12 / SQL-13 / ISAM-09 / ISAM-10 / FMT-19: Filtered DELETE on table with duplicate secondary index.</summary>
    [Benchmark, STAThread]
    public long DeleteFiltered()
    {
        Pia.Database db = _session!.Database;
        db.Execute("DELETE FROM DelT WHERE Flag = 1", Pia.RecordsetOptionEnum.dbFailOnError);
        return db.RecordsAffected;
    }

    /// <summary>CAT-05 / ISAM-07 / SQL-21: Child inserts under enforced foreign key (currently expands parent UsageMaps per insert).</summary>
    [Benchmark, STAThread]
    public long InsertForeignKey()
    {
        int toInsert = N / 2;
        Pia.Workspace ws = _session!.Workspace;
        Pia.Recordset? rs = null;
        Pia.Fields? fields = null;
        Pia.Field? fId = null, fParent = null, fV = null;
        try
        {
            ws.BeginTrans();
            rs = _session.Database.OpenRecordset("ChildT", Pia.RecordsetTypeEnum.dbOpenTable);
            fields = rs.Fields;
            fId = fields["Id"];
            fParent = fields["ParentId"];
            fV = fields["V"];
            for (int i = 1; i <= toInsert; i++)
            {
                rs.AddNew();
                fId.Value = i;
                fParent.Value = i;
                fV.Value = i % 97;
                rs.Update();
            }
            ws.CommitTrans(0);
            return toInsert;
        }
        finally
        {
            DaoRelease.Release(ref fV);
            DaoRelease.Release(ref fParent);
            DaoRelease.Release(ref fId);
            DaoRelease.Release(ref fields);
            DaoRelease.CloseAndReleaseRecordset(ref rs);
        }
    }

    /// <summary>CAT-06 / ISAM-08 / FMT-24: Cascade DELETE of parent with N children (currently O(N^2) duplicate detection).</summary>
    [Benchmark, STAThread]
    public long CascadeDelete()
    {
        Pia.Database db = _session!.Database;
        db.Execute("DELETE FROM ParentT WHERE Id = 1", Pia.RecordsetOptionEnum.dbFailOnError);
        return db.RecordsAffected;
    }
}
