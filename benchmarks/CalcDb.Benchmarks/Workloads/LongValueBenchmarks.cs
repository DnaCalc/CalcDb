using BenchmarkDotNet.Attributes;
using CalcDb.Benchmarks.Infrastructure;
using Pia = Microsoft.Office.Interop.Access.Dao;

namespace CalcDb.Benchmarks.Workloads;

public class LongValueReadBenchmarks : DaoBenchmarkBase
{
    private DaoSession? _session;
    private Pia.Recordset? _rs;
    private Pia.Fields? _fields;
    private Pia.Field? _oleField;
    private Pia.Field? _memoField;

    [Params(65536, 262144)]
    public int SizeBytes { get; set; }

    [GlobalSetup]
    public void GlobalSetup() => SetupFor(Engine);

    public void SetupFor(EngineKind engine)
    {
        string fixture = PerfFixtureFactory.GetLongValueFixture(SizeBytes);
        _session = new DaoSession(engine);
        _session.OpenFixtureCopy(fixture, readOnly: true);
        _rs = _session.Database.OpenRecordset("LongT", Pia.RecordsetTypeEnum.dbOpenTable);
        _rs.MoveFirst();
        _fields = _rs.Fields;
        _oleField = _fields["B"];
        _memoField = _fields["M"];
    }

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        DaoRelease.Release(ref _memoField);
        DaoRelease.Release(ref _oleField);
        DaoRelease.Release(ref _fields);
        DaoRelease.CloseAndReleaseRecordset(ref _rs);
        _session?.Dispose();
        _session = null;
    }

    /// <summary>FMT-04 / COM-14: Sequential 4 KiB GetChunk over OLE LONGBINARY (currently O(L^2/k)).</summary>
    [Benchmark, STAThread]
    public long GetChunkOle()
    {
        const int chunkSize = 4096;
        Pia.Field field = _oleField!;
        int total = field.FieldSize;
        long sum = 0;
        for (int offset = 0; offset < total; offset += chunkSize)
        {
            var chunk = (byte[])field.GetChunk(offset, chunkSize);
            sum += chunk.Length + chunk[0] + chunk[^1];
        }
        return sum;
    }

    /// <summary>FMT-04 / COM-14: Sequential 2K-char GetChunk over Memo (currently O(L^2/k)).</summary>
    [Benchmark, STAThread]
    public long GetChunkMemo()
    {
        const int chunkChars = 2048;
        Pia.Field field = _memoField!;
        int totalChars = SizeBytes / 2;
        long sum = 0;
        for (int offset = 0; offset < totalChars; offset += chunkChars)
        {
            var chunk = (string)field.GetChunk(offset, chunkChars);
            if (chunk.Length == 0)
            {
                break;
            }
            sum += chunk.Length + chunk[0] + chunk[^1];
        }
        return sum;
    }
}

[MutationBenchmark]
public class LongValueWriteBenchmarks : DaoBenchmarkBase
{
    private DaoSession? _session;
    private string _fixturePath = "";
    private byte[][]? _oleChunks;
    private string[]? _memoChunks;

    [Params(65536, 262144)]
    public int SizeBytes { get; set; }

    [GlobalSetup]
    public void GlobalSetup() => SetupEngine(Engine);

    public void SetupEngine(EngineKind engine)
    {
        _fixturePath = PerfFixtureFactory.GetLongValueFixture(SizeBytes);
        _session = new DaoSession(engine);

        byte[] fullBytes = PerfFixtureFactory.MakeDeterministicBytes(SizeBytes);
        const int oleChunkSize = 4096;
        int oleCount = (fullBytes.Length + oleChunkSize - 1) / oleChunkSize;
        _oleChunks = new byte[oleCount][];
        for (int i = 0; i < oleCount; i++)
        {
            int start = i * oleChunkSize;
            int len = Math.Min(oleChunkSize, fullBytes.Length - start);
            _oleChunks[i] = fullBytes.AsSpan(start, len).ToArray();
        }

        string fullMemo = PerfFixtureFactory.MakeDeterministicMemo(SizeBytes / 2);
        const int memoChunkChars = 2048;
        int memoCount = (fullMemo.Length + memoChunkChars - 1) / memoChunkChars;
        _memoChunks = new string[memoCount];
        for (int i = 0; i < memoCount; i++)
        {
            int start = i * memoChunkChars;
            int len = Math.Min(memoChunkChars, fullMemo.Length - start);
            _memoChunks[i] = fullMemo.Substring(start, len);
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

    /// <summary>FMT-05 / FMT-07 / COM-14: Sequential 4 KiB AppendChunk for OLE LONGBINARY (currently O(L^2/k)).</summary>
    [Benchmark, STAThread]
    public long AppendChunkOle()
    {
        Pia.Recordset? rs = null;
        Pia.Fields? fields = null;
        Pia.Field? fId = null;
        Pia.Field? fB = null;
        try
        {
            rs = _session!.Database.OpenRecordset("LongT", Pia.RecordsetTypeEnum.dbOpenTable);
            fields = rs.Fields;
            fId = fields["Id"];
            fB = fields["B"];
            rs.AddNew();
            fId.Value = 2;
            byte[][] chunks = _oleChunks!;
            for (int i = 0; i < chunks.Length; i++)
            {
                fB.AppendChunk(chunks[i]);
            }
            rs.Update();
            rs.MoveLast();
            return fB.FieldSize;
        }
        finally
        {
            DaoRelease.Release(ref fB);
            DaoRelease.Release(ref fId);
            DaoRelease.Release(ref fields);
            DaoRelease.CloseAndReleaseRecordset(ref rs);
        }
    }

    /// <summary>FMT-05 / COM-14: Sequential 2K-char AppendChunk for Memo (currently O(L^2/k)).</summary>
    [Benchmark, STAThread]
    public long AppendChunkMemo()
    {
        Pia.Recordset? rs = null;
        Pia.Fields? fields = null;
        Pia.Field? fId = null;
        Pia.Field? fM = null;
        try
        {
            rs = _session!.Database.OpenRecordset("LongT", Pia.RecordsetTypeEnum.dbOpenTable);
            fields = rs.Fields;
            fId = fields["Id"];
            fM = fields["M"];
            rs.AddNew();
            fId.Value = 2;
            string[] chunks = _memoChunks!;
            for (int i = 0; i < chunks.Length; i++)
            {
                fM.AppendChunk(chunks[i]);
            }
            rs.Update();
            rs.MoveLast();
            return fM.FieldSize;
        }
        finally
        {
            DaoRelease.Release(ref fM);
            DaoRelease.Release(ref fId);
            DaoRelease.Release(ref fields);
            DaoRelease.CloseAndReleaseRecordset(ref rs);
        }
    }
}
