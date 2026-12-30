namespace CalcDb.Perf;

/// <summary>
/// A performance case (II-15 F-202 <c>PerformanceCase</c>): the semantic case it times, the fixture, the surface, the
/// exact loop body and output consumer, the declared member expansion and the cleanup boundary. Versioned by
/// <see cref="Schema"/>; a case file never changes once results cite it (a changed body is a new case name).
/// </summary>
/// <param name="SemanticTwin">The oracle question that captures the same reads with full typed capture: the equality
/// oracle. The timing sink is a body check only (II-15 §26, T-EVID-35).</param>
/// <param name="Surface"><c>native-vtable/x64</c> (the declared dual interface, as early-bound VBA calls it) or
/// <c>native-idispatch/x64</c> (IDispatch::Invoke with DISPIDs resolved once at setup).</param>
/// <param name="Body"><c>cached-field</c>, <c>named</c>, <c>ordinal</c>, <c>cached-fields</c>, <c>repeated</c>, <c>seek</c>, <c>getrows</c>, <c>invalidation-requery</c>, <c>edit-loop</c>, <c>row-loop-all-cols</c>, <c>open-movelast-getrows</c>, <c>sql-open-drain</c>, <c>qdf-param-loop</c>, or <c>ado-getrows-getstring</c> (II-15 §26, T-OBJ-75, T-INT-63, v1.3.1-master-plan §4.1).</param>
/// <param name="Consumer"><c>xor-clng</c> (VariantChangeType to VT_I4, XOR into the sink), <c>xor-length</c> (SysStringLen of a BSTR result, XOR into the sink), or <c>xor-mixed</c> (deterministic mixed-type VARIANT parity digest).</param>
/// <param name="Repeat">For <c>repeated</c>: Value reads per row; otherwise 1.</param>
/// <param name="Passes">Traversals per process; pass 0 follows the open (session-cold), later passes are resident.</param>
/// <param name="BatchSize">For <c>getrows</c>: rows requested per GetRows call (T-OBJ-75).</param>
public sealed record PerformanceCase(
    string Schema,
    string Name,
    IReadOnlyList<string> BookRefs,
    string SemanticTwin,
    CaseFixture Fixture,
    string Table,
    int RecordsetType,
    string Surface,
    string Body,
    string Field,
    int FieldOrdinal,
    int Repeat,
    string Consumer,
    int Passes,
    long MaxRows,
    string Description,
    string? Index = null,
    int BatchSize = 100,
    int PrePassDelayMs = 0,
    int ColumnCount = 1,
    string? QueryText = null)
{
    public const string CurrentSchema = "calcdb.perf-case/1";

    /// <summary>SQL text when <see cref="QueryText"/> is set, otherwise <see cref="Table"/> (table, saved query, or SQL).</summary>
    public string EffectiveSource => string.IsNullOrEmpty(QueryText) ? Table : QueryText;

    /// <summary>Public member entries of one pass over <paramref name="rows"/> rows (II-15 §26: 3n+1 for a cached Field; T-OBJ-75/T-INT-63 bulk, requery, edit, SQL, QueryDef, and ADO loops).</summary>
    public long DeclaredEntries(long rows) => Body switch
    {
        "cached-field" => 3 * rows + 1,
        "repeated" => (2 + Repeat) * rows + 1,
        "cached-fields" => 4 * rows + 1,
        "named" or "ordinal" => 5 * rows + 1,
        "seek" => 3 * rows,
        "getrows" => (rows == 0 ? 0 : 2 * ((rows + BatchSize - 1) / BatchSize)) + 1,
        "invalidation-requery" => 3 * rows,
        "edit-loop" => 5 * rows + 1,
        "row-loop-all-cols" => ((2 + ColumnCount) * rows) + 1,
        "open-movelast-getrows" => 6,
        "sql-open-drain" => 4 + ColumnCount + ((2 + ColumnCount) * rows),
        "qdf-param-loop" => 6 * rows,
        "ado-getrows-getstring" => 5,
        _ => throw new InvalidDataException("unknown body " + Body),
    };

    public string DeclaredExpansion => Body switch
    {
        "cached-field" => "3n+1: EOF, Value, MoveNext per row and the final EOF",
        "repeated" => $"{2 + Repeat}n+1: EOF, {Repeat} Value, MoveNext per row and the final EOF",
        "cached-fields" => "4n+1: EOF, Item, Value, MoveNext per row and the final EOF; Fields acquired at setup",
        "named" or "ordinal" => "5n+1: EOF, Fields, Item, Value, MoveNext per row and the final EOF",
        "seek" => "3n: Seek \"=\", NoMatch, Value per key; Index set at setup",
        "getrows" => $"2*ceil(n/{BatchSize})+1: EOF and GetRows({BatchSize}) per batch and the final EOF",
        "invalidation-requery" => "3n: Requery, EOF, Value per iteration",
        "edit-loop" => "5n+1: EOF, Edit, Value=, Update, MoveNext per row and the final EOF",
        "row-loop-all-cols" => $"{2 + ColumnCount}n+1: EOF, {ColumnCount} cached Field.Value, MoveNext per row and the final EOF",
        "open-movelast-getrows" => "6: OpenRecordset, MoveLast, RecordCount, MoveFirst, GetRows(RecordCount), Close",
        "sql-open-drain" => $"{2 + ColumnCount}n+{4 + ColumnCount}: OpenRecordset, Fields, {ColumnCount} Item, EOF+{ColumnCount} Value+MoveNext per row, final EOF, Close",
        "qdf-param-loop" => $"6n: Parameters, Item(0), Value=, OpenRecordset, GetRows({BatchSize}), Close per iteration",
        "ado-getrows-getstring" => "5: Open, GetRows, MoveFirst, GetString, Close",
        _ => "unknown",
    };

    public void Validate()
    {
        if (Schema != CurrentSchema)
        {
            throw new InvalidDataException($"case schema {Schema}, expected {CurrentSchema}");
        }
        if (Surface is not ("native-vtable/x64" or "native-idispatch/x64"))
        {
            throw new InvalidDataException("unknown surface " + Surface);
        }
        if (Consumer is not ("xor-clng" or "xor-length" or "xor-mixed"))
        {
            throw new InvalidDataException("unknown consumer " + Consumer);
        }
        if (BatchSize < 1)
        {
            throw new InvalidDataException("batchSize must be positive");
        }
        if (PrePassDelayMs < 0)
        {
            throw new InvalidDataException("prePassDelayMs must be non-negative");
        }
        if (ColumnCount < 1)
        {
            throw new InvalidDataException("columnCount must be positive");
        }
        if (string.IsNullOrWhiteSpace(EffectiveSource))
        {
            throw new InvalidDataException("table or queryText must be non-empty");
        }
        if (Fixture.Recipe is { } recipe && !SyntheticFixtures.IsKnownRecipe(recipe))
        {
            throw new InvalidDataException("unknown fixture recipe " + recipe);
        }
        _ = DeclaredEntries(1);
        if (Body == "seek" && string.IsNullOrEmpty(Index))
        {
            throw new InvalidDataException("a seek body names its Index");
        }
        if (Body == "edit-loop" && Consumer == "xor-mixed")
        {
            throw new InvalidDataException("edit-loop requires consumer xor-clng or xor-length");
        }
        if (Body == "ado-getrows-getstring" && Surface != "native-idispatch/x64")
        {
            throw new InvalidDataException("ado-getrows-getstring requires surface native-idispatch/x64");
        }
        if (Body is ("open-movelast-getrows" or "sql-open-drain" or "qdf-param-loop") && Surface != "native-vtable/x64")
        {
            throw new InvalidDataException($"{Body} requires surface native-vtable/x64");
        }
        if (Passes < 1 || MaxRows < 1 || Repeat < 1)
        {
            throw new InvalidDataException("passes, maxRows and repeat must be positive");
        }
    }
}

/// <summary>
/// The fixture by content: either an <c>evidence/artifacts</c> file addressed by its SHA-256, or a deterministic
/// synthetic ACE 16 fixture identified by <see cref="Recipe"/> and cached under
/// <c>%LOCALAPPDATA%\CalcDb\perf-fixtures\&lt;recipe&gt;\fixture.accdb</c>.
/// </summary>
public sealed record CaseFixture(string FileName, string Sha256, long Length, string Provenance, string? Recipe = null);

/// <summary>The shape a sample actually met (F-202 <c>Shape</c>): rows consumed, the field's declared type and size, file pages.</summary>
public sealed record Shape(long Rows, int FieldType, int FieldSize, long FileLength, long FilePages, int RecordsetType);

/// <summary>
/// What ran (F-202 <c>RunConfiguration</c>; II-15 §29). <see cref="EngineModule"/> is the module that owns the DBEngine
/// vtable the program obtained: it proves which implementation answered (II-15 §26).
/// </summary>
public sealed record RunConfiguration(
    string Implementation,
    ModuleIdentity EngineModule,
    ModuleIdentity Client,
    string ClientSource,
    string Runtime,
    string Os,
    string Architecture,
    int ProcessorCount,
    string Processor,
    string Gc,
    string Compilation,
    string Instrumentation,
    string Preparation,
    string Desktop);

public sealed record ModuleIdentity(string Path, string Sha256)
{
    public string? FileVersion { get; init; }
}

/// <summary>Raw QPC readings of one interval; converted outside the timed body with the sample's frequency.</summary>
public sealed record Interval(long StartTicks, long EndTicks)
{
    public long Ticks => EndTicks - StartTicks;
}

/// <summary>
/// One pass over the recordset: its raw interval, the rows consumed, the sink, the member entries the client made
/// (exact, counted by the client) and the cost vector of the pass (CalcDb's counters; unavailable for ACE).
/// </summary>
public sealed record Pass(int Index, Interval Interval, long Rows, long Sink, long TextUnits, long ClientEntries, long ClientReleases, CostVector Cost);

/// <summary>
/// Executed SQL plan diagnostics (II-15 §32 T-EVID-38): names the operator graph actually executed, demanded input
/// rows/bytes, spill volume/files, and completion disposition. <see cref="IsActualExecutedPath"/> must be <c>true</c>
/// for a measured run; a prior planner estimate cannot substitute for the measured path.
/// </summary>
public sealed record SqlPlanCostMetrics(
    string Graph,
    bool IsActualExecutedPath,
    long DemandedRows,
    long DemandedBytes,
    long SpillBytes,
    long SpillFiles,
    string Completion);

/// <summary>
/// Helpers projecting <see cref="SqlPlanCostMetrics"/> compatibly into <c>calcdb.cost-counters/1</c>
/// (<see cref="CostVector"/>) without altering existing counter names or breaking prior schemas (T-EVID-38).
/// </summary>
public static class SqlPlanCostCounters
{
    public const string Schema = "calcdb.cost-counters/1";
    public const string DemandedRowsName = "sql.plan.demanded-rows";
    public const string DemandedBytesName = "sql.plan.demanded-bytes";
    public const string SpillBytesName = "sql.plan.spill-bytes";
    public const string SpillFilesName = "sql.plan.spill-files";

    private const string PlanScope = "one SQL statement execution (measured actual plan path, T-EVID-38)";

    public static IReadOnlyList<CounterReading> ReadingsFor(SqlPlanCostMetrics metrics) =>
    [
        new(DemandedRowsName, "rows", "exact", PlanScope, 0, metrics.DemandedRows),
        new(DemandedBytesName, "bytes", "exact", PlanScope, 0, metrics.DemandedBytes),
        new(SpillBytesName, "bytes", "exact", PlanScope, 0, metrics.SpillBytes),
        new(SpillFilesName, "files", "exact", PlanScope, 0, metrics.SpillFiles),
    ];

    public static CostVector WithSqlPlan(CostVector baseVector, SqlPlanCostMetrics metrics)
    {
        var merged = new List<CounterReading>(baseVector.Counters.Count + 4);
        foreach (CounterReading c in baseVector.Counters)
        {
            if (c.Name is not (DemandedRowsName or DemandedBytesName or SpillBytesName or SpillFilesName))
            {
                merged.Add(c);
            }
        }
        merged.AddRange(ReadingsFor(metrics));
        string schema = baseVector.Schema == CostVector.NoCounters ? Schema : baseVector.Schema;
        return new CostVector(schema, merged, baseVector.Unavailable) { SqlPlan = metrics };
    }
}

/// <summary>
/// A cost vector (F-202 <c>CostVector</c>): every counter with its unit, exactness, scope and start/end values;
/// <see cref="Unavailable"/> names what this implementation cannot attribute (T-EVID-41: never reported as zero).
/// </summary>
/// <param name="Schema">The counter schema, or <c>none</c> for an implementation without counters.</param>
public sealed record CostVector(string Schema, IReadOnlyList<CounterReading> Counters, IReadOnlyList<string> Unavailable)
{
    public const string NoCounters = "none";

    /// <summary>Optional executed SQL plan diagnostics (T-EVID-38) attached compatibly onto <c>calcdb.cost-counters/1</c>.</summary>
    public SqlPlanCostMetrics? SqlPlan { get; init; }
}

public sealed record CounterReading(string Name, string Unit, string Exactness, string Scope, long Start, long End)
{
    public long Delta => End - Start;
}

/// <summary>Copying the fixture to a new path (II-15 F-204): the copy is timed and checked; it is not a cold-cache claim.</summary>
public sealed record FixtureCopy(string Source, string Destination, string Sha256, Interval Interval);

/// <summary>
/// One attempted sample (F-202 <c>Sample</c>): block, position and variant identity, its outcome and every raw reading.
/// A failed sample keeps its disposition and whatever it measured (II-15 §29); what it did not reach stays absent.
/// </summary>
public sealed record Sample(
    string Schema,
    string RunId,
    string Case,
    int Block,
    int Position,
    string Variant,
    string Outcome,
    long QpcFrequency,
    long ProcessStartUtcTicks,
    IReadOnlyList<Pass> Passes)
{
    public const string CurrentSchema = "calcdb.perf-sample/1";

    public string? Failure { get; init; }
    public FixtureCopy? Copy { get; init; }
    public Interval? Open { get; init; }
    public Interval? Acquire { get; init; }
    public Interval? Close { get; init; }
    public Shape? Shape { get; init; }
    public RunConfiguration? Configuration { get; init; }
}

/// <summary>The block plan of a run: the seed and the recorded random order of each block (II-15 §29 paired blocks).</summary>
public sealed record RunPlan(string Schema, string RunId, string Case, string CaseSha256, int Seed, IReadOnlyList<string> Variants, IReadOnlyList<IReadOnlyList<string>> Orders, string Deployment, string CreatedUtc, string? Deployment2 = null)
{
    public const string CurrentSchema = "calcdb.perf-plan/1";
}

/// <summary>One journal line per attempt: its identity, the launcher's exit and the analysis eligibility.</summary>
public sealed record JournalEntry(int Block, int Position, string Variant, string SamplePath, int LauncherExit, string Disposition, string Note);

/// <summary>Canonical caller-lane names exercised under <c>T-INT-63</c> and <c>T-EVID-34</c>.</summary>
public static class ClientLaneNames
{
    public const string Net48 = "net48";
    public const string Net10 = "net10";
    public const string CalcVbaVm3 = "calcvba-vm3";
    public const string CalcVbaJit = "calcvba-jit";
}

/// <summary>
/// One timed pass on an actual client caller lane (II-13 §34 <c>T-INT-63</c>), separating cold (<see cref="IsColdPass"/>)
/// from warm traversals and recording boundary crossings, allocations, copied bytes, page work, and retained memory.
/// </summary>
public sealed record ClientLanePass(
    int Index,
    bool IsColdPass,
    Interval Interval,
    long Rows,
    long Sink,
    long ClientEntries,
    long BoundaryCrossings,
    long Allocations,
    long CopyBytes,
    long PageWork,
    long PeakRetainedBytes,
    CostVector Cost);

/// <summary>
/// One process-isolated client-lane measurement sample (<c>T-INT-63</c>: .NET 4.8, .NET 10, CalcVBA vm3/jit).
/// </summary>
public sealed record ClientLaneSample(
    string Schema,
    string RunId,
    string Case,
    int Block,
    int Position,
    string Lane,
    string Implementation,
    string Outcome,
    long QpcFrequency,
    IReadOnlyList<ClientLanePass> Passes,
    string? Failure = null,
    long? PostCloseRetainedBytes = null)
{
    public const string CurrentSchema = "calcdb.perf-lane-sample/1";
}
