using BenchmarkDotNet.Attributes;
using CalcDb.Benchmarks.Infrastructure;

namespace CalcDb.Benchmarks.Workloads;

/// <summary>
/// ADO bulk read benchmarks (v1.3.1-master-plan §4.1, Perf-4): measures ADODB <c>Recordset.Open</c>,
/// <c>GetRows()</c>, and <c>GetString()</c> over mixed-type 10-column rows on ACE (<c>msado15.dll</c>) and CalcDb.
/// </summary>
public class AdoBenchmarks : DaoBenchmarkBase
{
    private const string WideSql = "SELECT Id, I4, Dbl, Cur, Dt, Txt1, Txt2, OptLong, OptTxt, Flag FROM WideT";
    // GetString currently admits Null, Long (VT_I4), and Text (VT_BSTR) cells; project 10 columns of those types
    // so both ACE 16 and CalcDb execute full 10-column GetRows + GetString end-to-end (Perf-4).
    private const string WideGetStringSql = "SELECT Id, I4, Txt1, Txt2, OptLong, OptTxt, Id + 1 AS Id2, I4 + 2 AS I4B, Txt1 AS Txt3, OptTxt AS OptTxt2 FROM WideT";
    private AdoSession? _session;

    [Params(500, 4000)]
    public int N { get; set; }

    [GlobalSetup]
    public void GlobalSetup() => SetupFor(Engine);

    public void SetupFor(EngineKind engine)
    {
        string fixture = PerfFixtureFactory.GetWideFixture(N);
        _session = new AdoSession(engine);
        _session.OpenFixtureCopy(fixture, readOnly: true);
    }

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        _session?.Dispose();
        _session = null;
    }

    [Benchmark, STAThread]
    public long AdoGetRows() => _session!.RunGetRows(WideSql);

    [Benchmark, STAThread]
    public long AdoGetString() => _session!.RunGetString(WideGetStringSql);

    [Benchmark, STAThread]
    public long AdoGetRowsAndGetString() => _session!.RunGetRowsAndGetString(WideGetStringSql);
}
