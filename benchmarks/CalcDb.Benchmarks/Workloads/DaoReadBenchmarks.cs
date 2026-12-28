using BenchmarkDotNet.Attributes;
using CalcDb.Benchmarks.Infrastructure;
using Pia = Microsoft.Office.Interop.Access.Dao;

namespace CalcDb.Benchmarks.Workloads;

/// <summary>Marker attribute for benchmark classes that mutate database state or require fresh per-iteration opens.</summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class MutationBenchmarkAttribute : Attribute;

public class DaoReadBenchmarks : DaoBenchmarkBase
{
    private DaoSession? _session;
    private Pia.Recordset? _tableRs;
    private Pia.Fields? _tableFields;
    private Pia.Field? _tableIdField;
    private Array[]? _tableBookmarks;

    private Pia.Recordset? _selectRs;
    private Pia.Fields? _selectFields;
    private Pia.Field? _selectIdField;
    private Array[]? _selectBookmarks;

    [Params(500, 2000)]
    public int N { get; set; }

    [GlobalSetup]
    public void GlobalSetup() => SetupFor(Engine);

    public void SetupFor(EngineKind engine)
    {
        string fixture = PerfFixtureFactory.GetDaoOpsFixture(N);
        _session = new DaoSession(engine);
        _session.OpenFixtureCopy(fixture, readOnly: true);

        // Prepare table-type indexed cursor and reverse-ordered bookmarks for IndexedBookmarks (COM-06 / ISAM-12 / FMT-03).
        _tableRs = _session.Database.OpenRecordset("T", Pia.RecordsetTypeEnum.dbOpenTable);
        _tableRs.Index = "PK_T";
        _tableFields = _tableRs.Fields;
        _tableIdField = _tableFields["Id"];
        var tMarks = new List<Array>(N);
        _tableRs.MoveFirst();
        while (!_tableRs.EOF)
        {
            tMarks.Add(_tableRs.get_Bookmark());
            _tableRs.MoveNext();
        }
        tMarks.Reverse();
        _tableBookmarks = [.. tMarks];

        // Prepare ordered dynaset SELECT cursor and reverse-ordered bookmarks for SelectBookmarks (COM-07 / COM-13).
        _selectRs = _session.Database.OpenRecordset("SELECT Id, V FROM T ORDER BY Id", Pia.RecordsetTypeEnum.dbOpenDynaset);
        _selectFields = _selectRs.Fields;
        _selectIdField = _selectFields["Id"];
        var sMarks = new List<Array>(N);
        _selectRs.MoveFirst();
        while (!_selectRs.EOF)
        {
            sMarks.Add(_selectRs.get_Bookmark());
            _selectRs.MoveNext();
        }
        sMarks.Reverse();
        _selectBookmarks = [.. sMarks];
    }

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        DaoRelease.Release(ref _selectIdField);
        DaoRelease.Release(ref _selectFields);
        DaoRelease.CloseAndReleaseRecordset(ref _selectRs);

        DaoRelease.Release(ref _tableIdField);
        DaoRelease.Release(ref _tableFields);
        DaoRelease.CloseAndReleaseRecordset(ref _tableRs);

        _session?.Dispose();
        _session = null;
    }

    /// <summary>COM-01 / EXPR-02: Unordered SELECT snapshot sequential scan (exposes O(N^2) prefix replay past 500-row frontier).</summary>
    [Benchmark, STAThread]
    public long SnapshotScan()
    {
        Pia.Recordset? rs = null;
        Pia.Fields? fields = null;
        Pia.Field? fId = null;
        Pia.Field? fX = null;
        try
        {
            rs = _session!.Database.OpenRecordset("SELECT Id, V + 1 AS X FROM T", Pia.RecordsetTypeEnum.dbOpenSnapshot);
            fields = rs.Fields;
            fId = fields[0];
            fX = fields[1];
            long sum = 0;
            while (!rs.EOF)
            {
                sum += Convert.ToInt64(fId.Value) + Convert.ToInt64(fX.Value);
                rs.MoveNext();
            }
            return sum;
        }
        finally
        {
            DaoRelease.Release(ref fX);
            DaoRelease.Release(ref fId);
            DaoRelease.Release(ref fields);
            DaoRelease.CloseAndReleaseRecordset(ref rs);
        }
    }

    /// <summary>COM-01 / COM-10: Unordered SELECT snapshot drained via GetRows(N).</summary>
    [Benchmark, STAThread]
    public long SnapshotGetRows()
    {
        Pia.Recordset? rs = null;
        try
        {
            rs = _session!.Database.OpenRecordset("SELECT Id, V, S FROM T", Pia.RecordsetTypeEnum.dbOpenSnapshot);
            var rows = (object[,])rs.GetRows(N);
            int rowCount = rows.GetLength(1);
            long sum = 0;
            for (int r = 0; r < rowCount; r++)
            {
                sum += Convert.ToInt64(rows[0, r]) + Convert.ToInt64(rows[1, r]) + ((string)rows[2, r]).Length;
            }
            return sum;
        }
        finally
        {
            DaoRelease.CloseAndReleaseRecordset(ref rs);
        }
    }

    /// <summary>COM-06 / ISAM-12 / FMT-03: Indexed table bookmark restoration in reverse order.</summary>
    [Benchmark, STAThread]
    public long IndexedBookmarks()
    {
        Pia.Recordset rs = _tableRs!;
        Pia.Field fId = _tableIdField!;
        Array[] marks = _tableBookmarks!;
        long sum = 0;
        for (int i = 0; i < marks.Length; i++)
        {
            Array bm = marks[i];
            rs.set_Bookmark(ref bm);
            sum += Convert.ToInt64(fId.Value);
        }
        return sum;
    }

    /// <summary>COM-07 / COM-13: Populated SELECT dynaset bookmark restoration in reverse order.</summary>
    [Benchmark, STAThread]
    public long SelectBookmarks()
    {
        Pia.Recordset rs = _selectRs!;
        Pia.Field fId = _selectIdField!;
        Array[] marks = _selectBookmarks!;
        long sum = 0;
        for (int i = 0; i < marks.Length; i++)
        {
            Array bm = marks[i];
            rs.set_Bookmark(ref bm);
            sum += Convert.ToInt64(fId.Value);
        }
        return sum;
    }
}
