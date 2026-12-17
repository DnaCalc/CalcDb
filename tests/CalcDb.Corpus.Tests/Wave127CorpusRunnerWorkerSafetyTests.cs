using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Oracle.Runner;
using CalcDb.Storage;

namespace CalcDb.Corpus.Tests;

/// <summary>
/// Wave 127 Track 2 verification tests covering:
/// <list type="bullet">
/// <item><see cref="NativeImageComparison"/> <c>AutoNumber</c>/<c>ComplexAutoNumber</c> comparison and case-insensitive <c>ComparePropertyBlobs</c> (<c>BUG-CRB-087</c>).</item>
/// <item><see cref="ReductionProgram"/> multi-owner <see cref="Release"/> tracking and <see cref="LoopUntil.Body"/> bindings (<c>BUG-CRB-097</c>).</item>
/// <item><see cref="CallTraceComparison.HeldIdentities"/> exact <c>"event" == "release"</c> and <see cref="EnumEvent"/> item bindings, plus <see cref="NativeImageInspector"/> <c>AllocationInvalidDataPage</c> (<c>BUG-CRB-097</c>, <c>BUG-CRB-106</c>).</item>
/// <item><see cref="ReduceCommand"/> <c>--rule</c> / <c>calls.structural</c> support and <see cref="Reducer.Rule"/> (<c>BUG-CRB-088</c>).</item>
/// <item><c>CompareSetCommand --record</c> baseline guard and <c>tools/</c> dirty check (<c>BUG-CRB-088</c>).</item>
/// <item><c>Program.RunBatchQuestion</c> pruned-attempt verdict reuse, <c>Program.FreezeNamed</c> multi-colon roles, and <see cref="OwnedWorker.RefreshRunActivePids"/> (<c>BUG-CRB-088</c>, <c>BUG-CRB-106</c>).</item>
/// <item><c>CalcDb.Oracle.Worker.Dispatch.CaptureElements</c> <c>VT_DECIMAL</c> (14) and COM interface (<c>9</c>/<c>13</c>) <c>SAFEARRAY</c> capture (<c>BUG-CRB-106</c>).</item>
/// </list>
/// </summary>
public sealed class Wave127CorpusRunnerWorkerSafetyTests : IDisposable
{
    private const string ChangedA2 = "de31304d60a95c2411d2e4b25133248b7e15ed83779ec6f0846af0cfd1c48a6e";
    private const string CompactedA2 = "a022b45d8cae0ea01dd96e2ab5b11e75312b1e29a97a642ebea31527fcf3c124";
    private const string Ado1bMain = "612dea90cd639ee52fd6abacf9033b19957eb30aa50f187b3774d50a74e33ea7";

    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly DateTime FixedTs = DateTime.SpecifyKind(new DateTime(2026, 12, 1, 12, 0, 0), DateTimeKind.Utc);
    private static readonly ulong FixedTsBits = BitConverter.DoubleToUInt64Bits(FixedTs.ToOADate());
    private static readonly ArtifactStore RepoArtifacts = ArtifactStore.ForRepository(RepoRoot());
    private static Assembly? s_workerAssembly;

    private readonly string _root;

    public Wave127CorpusRunnerWorkerSafetyTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "calcdb-w127-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static string RepoRoot()
    {
        for (string? dir = AppContext.BaseDirectory; dir is not null; dir = Path.GetDirectoryName(dir))
        {
            if (File.Exists(Path.Combine(dir, "CalcDb.slnx")))
            {
                return dir;
            }
        }
        throw new InvalidOperationException("Repository root not found.");
    }

    private static Assembly LoadWorkerAssembly()
    {
        if (s_workerAssembly is not null)
        {
            return s_workerAssembly;
        }
        string primaryConfig = AppContext.BaseDirectory.Contains(
            Path.DirectorySeparatorChar + "Release" + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase)
            ? "Release"
            : "Debug";
        string secondaryConfig = primaryConfig == "Release" ? "Debug" : "Release";
        string repo = RepoRoot();
        string primary = Path.Combine(repo, "src", "CalcDb.Oracle.Worker", "bin", primaryConfig, "net11.0-windows", "win-x64", "CalcDb.Oracle.Worker.dll");
        string path = File.Exists(primary)
            ? primary
            : Path.Combine(repo, "src", "CalcDb.Oracle.Worker", "bin", secondaryConfig, "net11.0-windows", "win-x64", "CalcDb.Oracle.Worker.dll");
        Assert.True(File.Exists(path), $"Expected CalcDb.Oracle.Worker assembly at '{path}'.");
        s_workerAssembly = Assembly.LoadFrom(path);
        return s_workerAssembly;
    }

    private sealed class MemorySession : IPublicationTarget, IDisposable
    {
        public MemoryDatabaseFile File { get; }
        public PageCache Cache { get; }
        public TransactionCoordinator Workspace { get; }
        public ulong Pages { get; private set; }

        public MemorySession(byte[] startBytes)
        {
            File = new MemoryDatabaseFile([.. startBytes], D.PageSize);
            Cache = new PageCache(File, File.Incarnation, D.PageSize, 256);
            Pages = File.PageCount;
            Workspace = new TransactionCoordinator(new LockerId(1)) { Publisher = this, Clock = static () => TimeSpan.Zero };
        }

        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            failure = null;
            return File;
        }

        public SchemaWriter Writer()
        {
            Pages = Math.Max(Pages, Math.Max(File.PageCount, Cache.KnownExtentPages));
            CatalogSnapshot cat = CatalogBootstrap.Open(Cache, D, Pages, out CatalogFailure? fail, readProperties: true)!;
            Assert.True(cat is not null, fail?.Detail);
            return new SchemaWriter(Cache, D, cat, Pages, NewDatabaseRequest.GeneralSort);
        }

        public void Close()
        {
            if (Workspace.NeedsCloseCommit(Cache))
            {
                Assert.Equal(MutationOpen.None, Workspace.PublishCloseCommit(Cache).Open);
            }
            Pages = Math.Max(Pages, Math.Max(File.PageCount, Cache.KnownExtentPages));
        }

        public byte[] Snapshot() => File.Snapshot();
        public void Dispose() => File.Dispose();
    }

    private sealed class NoRules : IMutationRuleBinder
    {
        public static NoRules Instance { get; } = new();
        public IFieldDefault? BindDefault(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted) { notAdmitted = null; return null; }
        public IMutationRule? BindFieldRule(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted) { notAdmitted = null; return null; }
        public IMutationRule? BindTableRule(TableDefinition table, string text, out string? notAdmitted) { notAdmitted = null; return null; }
    }

    private static byte[] BuildSingleTableImage(FileFormat format, byte[]? tableProperties = null)
    {
        NewDatabaseRequest req = format == FileFormat.Jet4
            ? NewDatabaseRequest.Jet4MdbGeneral(FixedTs)
            : NewDatabaseRequest.AccdbGeneral(FixedTs);
        byte[] image = NewDatabaseSynthesizer.SynthesizeImage(req, D);
        using var s = new MemorySession(image);
        SchemaOutcome created = s.Writer().CreateTable(
            s.Workspace,
            new CreateTableRequest(
                "T",
                [new NewField("ID", NewFieldType.Counter), new NewField("Name", NewFieldType.Text, Size: 50)],
                SchemaRoute.Sql,
                [new NewIndex("PK_T", ["ID"], PrimaryKey: true)]),
            FixedTsBits,
            FixedTsBits);
        Assert.True(created.Succeeded, created.Refused?.NotWritten ?? created.Accepted.Detail);
        s.Close();

        if (tableProperties is not null)
        {
            CatalogSnapshot cat = CatalogBootstrap.Open(s.Cache, D, s.Pages, out _, readProperties: true)!;
            CatalogEntry objEntry = cat.Entries.Single(e => e.Name == "MSysObjects");
            TableDefSegmentView view = TableDefSegmentView.Open((uint)objEntry.Id, pg =>
            {
                using PagePin? p = s.Cache.Pin(pg).Pin;
                return p?.Bytes.ToArray();
            }, D, (int)s.Pages, out _)!;
            TableDefinition def = TableDefDecoder.Decode(view, (uint)objEntry.Id, D, out _)!;
            ColumnDescriptor nameCol = def.Columns.Single(c => c.Name == "Name");
            ColumnDescriptor lvPropCol = def.Columns.Single(c => c.Name == "LvProp");
            var blobSource = new PageSource(s.Cache, overlay: null);
            using MutationSemantics sem = MutationSemantics.Compile("MSysObjects", def, null, NoRules.Instance, D.IndexDescriptor);
            var ctx = new TableEditContext(sem, new StoredUniqueProbe(s.Cache, D, def, s.Pages), 1033, hasRelationships: false, new TableFootprints(s.Cache, D, def, s.Pages));
            using TableCursor cursor = TableCursor.Open(blobSource, D, def, s.Pages, 0, out _)!;
            bool found = false;
            for (MoveOutcome move = cursor.MoveFirst(); move == MoveOutcome.Moved; move = cursor.MoveNext())
            {
                NativeValue nameVal = cursor.Read(nameCol).Value;
                if (nameVal.Kind == NativeKind.Text && nameVal.Text == "T")
                {
                    using var frame = new EditFrame(ctx, cursor, s.Workspace);
                    Assert.True(frame.Edit().Succeeded);
                    EditOutcome assign = frame.AssignNative(lvPropCol, new NativeValue(NativeKind.LongBinary) { Bytes = tableProperties });
                    Assert.True(assign.Succeeded, assign.Detail);
                    UpdateOutcome upd = frame.Update();
                    Assert.True(upd.Succeeded, upd.Detail);
                    found = true;
                    break;
                }
            }
            Assert.True(found);
            s.Close();
        }
        return s.Snapshot();
    }

    private static EnvironmentReceipt MakeEnv(string attemptDir, string? implementation) => new()
    {
        Implementation = implementation,
        WorkerSha256 = new string('1', 64),
        ToolingRevision = "rev-test",
        BookRevision = "book-v1.1",
        Runtime = ".NET",
        RuntimeVersion = "11.0",
        OsVersion = "Windows",
        OsDescription = "Windows 11",
        ProcessArchitecture = "X64",
        ProcessId = 1,
        ThreadId = 1,
        SessionId = 1,
        ApartmentType = "STA",
        UserDefaultLcid = 1033,
        ThreadLocale = 1033,
        AnsiCodePage = 1252,
        OemCodePage = 437,
        CurrentCulture = "en-US",
        WindowStation = "WinSta0",
        Desktop = "Default",
        UserLabel = "user",
        MachineLabel = "host",
        Elevated = false,
        TempPath = Path.GetTempPath(),
        WorkerPath = "worker.exe",
        AttemptDirectory = attemptDir,
    };

    // -------------------------------------------------------------------------
    // Bundle A — Item 1: AutoNumber / ComplexAutoNumber & ComparePropertyBlobs
    // -------------------------------------------------------------------------

    [Fact]
    public void NativeImageComparison_detects_AutoNumber_and_ComplexAutoNumber_mismatches()
    {
        // 1. Sealed ACE fixtures: ChangedA2 (T.AutoNumber=3 after deleted row 3) vs CompactedA2 (T.AutoNumber=2)
        //    must report SchemaAutoNumberMismatch, while CompactedA2 vs CalcDb Compact(ChangedA2) matches.
        byte[] changedA2 = RepoArtifacts.ReadAll(ChangedA2);
        byte[] compactedA2 = RepoArtifacts.ReadAll(CompactedA2);

        NativeImageVerdict uncompactedVsCompacted = NativeImageComparison.Compare(changedA2, compactedA2, D);
        Assert.Equal(ComparisonStatus.Mismatched, uncompactedVsCompacted.Status);
        Assert.Contains(uncompactedVsCompacted.Findings, f =>
            f.View == StructuralView.CatalogAndSchema
            && f.Code == "SchemaAutoNumberMismatch"
            && f.Path == "table[T].AutoNumber"
            && f.Expected == "3"
            && f.Actual == "2");

        CompactResult calcCompacted = DatabaseCompactor.Compact(changedA2, new CompactRequest(FileFormat.Ace2007, CreationDateBits: FixedTsBits));
        Assert.True(calcCompacted.Succeeded, calcCompacted.Detail);
        NativeImageVerdict aceVsCalcCompacted = NativeImageComparison.Compare(compactedA2, calcCompacted.Image!, D);
        Assert.Equal(ComparisonStatus.Matched, aceVsCalcCompacted.Status);

        // 2. ACCDB: mutating AutoNumber and ComplexAutoNumber emits distinct findings.
        byte[] accdbOracle = BuildSingleTableImage(FileFormat.Ace2007);
        NativeImageReport accdbReport = NativeImageInspector.VerifyStandalone(accdbOracle, D);
        Assert.True(accdbReport.IsValid);
        uint accdbTdefPage = accdbReport.UserTables.Single(t => t.Entry.Name == "T").Definition.FirstPage;

        byte[] accdbDiffAuto = (byte[])accdbOracle.Clone();
        D.TableDef.AutoNumber.Write(accdbDiffAuto.AsSpan((int)(accdbTdefPage * D.PageSize), D.PageSize), 17u);
        NativeImageVerdict autoVerdict = NativeImageComparison.Compare(accdbOracle, accdbDiffAuto, D);
        Assert.Equal(ComparisonStatus.Mismatched, autoVerdict.Status);
        Assert.Contains(autoVerdict.Findings, f =>
            f.Code == "SchemaAutoNumberMismatch" && f.Path == "table[T].AutoNumber" && f.Expected == "0" && f.Actual == "17");

        byte[] accdbDiffComplex = (byte[])accdbOracle.Clone();
        D.TableDef.ComplexAutoNumber.Write(accdbDiffComplex.AsSpan((int)(accdbTdefPage * D.PageSize), D.PageSize), 5u);
        NativeImageVerdict complexVerdict = NativeImageComparison.Compare(accdbOracle, accdbDiffComplex, D);
        Assert.Equal(ComparisonStatus.Mismatched, complexVerdict.Status);
        Assert.Contains(complexVerdict.Findings, f =>
            f.Code == "SchemaComplexAutoNumberMismatch" && f.Path == "table[T].ComplexAutoNumber" && f.Expected == "0" && f.Actual == "5");

        // 3. Jet 4 MDB: AutoNumber is compared, while ACCDB-only ComplexAutoNumber is ignored.
        byte[] mdbOracle = BuildSingleTableImage(FileFormat.Jet4);
        NativeImageReport mdbReport = NativeImageInspector.VerifyStandalone(mdbOracle, D);
        Assert.True(mdbReport.IsValid);
        uint mdbTdefPage = mdbReport.UserTables.Single(t => t.Entry.Name == "T").Definition.FirstPage;

        byte[] mdbDiffAuto = (byte[])mdbOracle.Clone();
        D.TableDef.AutoNumber.Write(mdbDiffAuto.AsSpan((int)(mdbTdefPage * D.PageSize), D.PageSize), 9u);
        NativeImageVerdict mdbAutoVerdict = NativeImageComparison.Compare(mdbOracle, mdbDiffAuto, D);
        Assert.Equal(ComparisonStatus.Mismatched, mdbAutoVerdict.Status);
        Assert.Contains(mdbAutoVerdict.Findings, f => f.Code == "SchemaAutoNumberMismatch" && f.Path == "table[T].AutoNumber");

        byte[] mdbDiffComplex = (byte[])mdbOracle.Clone();
        D.TableDef.ComplexAutoNumber.Write(mdbDiffComplex.AsSpan((int)(mdbTdefPage * D.PageSize), D.PageSize), 5u);
        NativeImageVerdict mdbComplexVerdict = NativeImageComparison.Compare(mdbOracle, mdbDiffComplex, D);
        Assert.Equal(ComparisonStatus.Matched, mdbComplexVerdict.Status);
    }

    [Fact]
    public void NativeImageComparison_ComparePropertyBlobs_normalizes_case_and_detects_duplicates()
    {
        byte[] oracleBlob = PropertyBlob.Encode([
            new PropertyMap(PropertySectionKind.ColumnValues, "Name", [new StoredProperty("Required", 0x01, NativeTypes.Boolean, [0x01])]),
        ]);
        byte[] caseVariedBlob = PropertyBlob.Encode([
            new PropertyMap(PropertySectionKind.ColumnValues, "NAME", [new StoredProperty("required", 0x01, NativeTypes.Boolean, [0x01])]),
        ]);
        byte[] caseVariedDiffPayloadBlob = PropertyBlob.Encode([
            new PropertyMap(PropertySectionKind.ColumnValues, "name", [new StoredProperty("REQUIRED", 0x01, NativeTypes.Boolean, [0x00])]),
        ]);
        byte[] duplicatePropBlob = PropertyBlob.Encode([
            new PropertyMap(PropertySectionKind.ColumnValues, "Name", [
                new StoredProperty("Required", 0x01, NativeTypes.Boolean, [0x01]),
                new StoredProperty("required", 0x01, NativeTypes.Boolean, [0x01]),
            ]),
        ]);
        byte[] duplicateMapBlob = PropertyBlob.Encode([
            new PropertyMap(PropertySectionKind.ColumnValues, "Name", [new StoredProperty("Required", 0x01, NativeTypes.Boolean, [0x01])]),
            new PropertyMap(PropertySectionKind.ColumnValues, "NAME", [new StoredProperty("Required", 0x01, NativeTypes.Boolean, [0x01])]),
        ]);

        byte[] oracleImg = BuildSingleTableImage(FileFormat.Ace2007, oracleBlob);
        byte[] caseVariedImg = BuildSingleTableImage(FileFormat.Ace2007, caseVariedBlob);
        byte[] diffPayloadImg = BuildSingleTableImage(FileFormat.Ace2007, caseVariedDiffPayloadBlob);
        byte[] dupPropImg = BuildSingleTableImage(FileFormat.Ace2007, duplicatePropBlob);
        byte[] dupMapImg = BuildSingleTableImage(FileFormat.Ace2007, duplicateMapBlob);

        NativeImageVerdict matched = NativeImageComparison.Compare(oracleImg, caseVariedImg, D);
        Assert.True(matched.Matched, string.Join("; ", matched.Findings.Select(f => $"{f.Code}@{f.Path}: {f.Message}")));

        NativeImageVerdict mismatch = NativeImageComparison.Compare(oracleImg, diffPayloadImg, D);
        Assert.Equal(ComparisonStatus.Mismatched, mismatch.Status);
        Assert.Contains(mismatch.Findings, f => f.Code == "SchemaPropertyMismatch");
        Assert.DoesNotContain(mismatch.Findings, f => f.Code is "SchemaExtraProperty" or "SchemaMissingProperty" or "SchemaExtraPropertyMap" or "SchemaMissingPropertyMap");

        NativeImageVerdict dupProp = NativeImageComparison.Compare(oracleImg, dupPropImg, D);
        Assert.Equal(ComparisonStatus.Mismatched, dupProp.Status);
        Assert.Contains(dupProp.Findings, f => f.Code == "SchemaDuplicateProperty");

        NativeImageVerdict dupMap = NativeImageComparison.Compare(oracleImg, dupMapImg, D);
        Assert.Equal(ComparisonStatus.Mismatched, dupMap.Status);
        Assert.Contains(dupMap.Findings, f => f.Code == "SchemaDuplicatePropertyMap");
    }

    // -------------------------------------------------------------------------
    // Bundle A — Item 2: ReductionProgram multi-owner Release & LoopUntil.Body
    // -------------------------------------------------------------------------

    private static Question MakeQuestion(params Operation[] program) => new()
    {
        Probe = "w127/reduction-test",
        BookRefs = ["T-EVID-31"],
        Description = "synthetic",
        CallerSurface = "native-idispatch/x64",
        InvokeLcid = 1033,
        ObservationRecipe = ["excepinfo"],
        Program = program,
    };

    private static Invoke Call(string target, string member, string? bind = null) =>
        new(target, member, DispatchKind.MethodOrGet, []) { Bind = bind };

    [Fact]
    public void ReductionProgram_tracks_multi_owner_Release_chains_and_LoopUntil_body_bindings()
    {
        // (1) Rebinding without intermediate release: dropping later binder (3) while keeping earlier binder (1)
        //     must still keep Release("x") at 4.
        Question rebindSingleRelease = MakeQuestion(
            new CreateObject("DAO.DBEngine.120", "eng"),
            Call("eng", "First", "x"),
            Call("x", "UseFirst"),
            Call("eng", "Second", "x"),
            new Release("x"),
            Call("eng", "Anchor"));
        var p1 = new ReductionProgram(rebindSingleRelease, anchor: 5);
        Assert.Equal([0, 1, 2, 4, 5], p1.Closure([2]));
        Assert.Equal([0, 3, 4, 5], p1.Closure([3]));
        Assert.Equal([0, 5], p1.Closure([]));

        // (2) Two bind/release pairs: dropping second binder (3) keeps first Release("x") at 2 and drops second Release("x") at 4.
        Question twoPairs = MakeQuestion(
            new CreateObject("DAO.DBEngine.120", "eng"),
            Call("eng", "First", "x"),
            new Release("x"),
            Call("eng", "Second", "x"),
            new Release("x"),
            Call("eng", "Anchor"));
        var p2 = new ReductionProgram(twoPairs, anchor: 5);
        Assert.Equal([0, 1, 2, 5], p2.Closure([1]));
        Assert.Equal([0, 3, 4, 5], p2.Closure([3]));
        Assert.Equal([0, 1, 2, 3, 4, 5], p2.Closure([1, 3]));
        Assert.Equal([0, 5], p2.Closure([]));

        // (3) LoopUntil.Body binds "row" into outer scope; Release("row") after the loop must stay kept.
        Question loopBind = MakeQuestion(
            new CreateObject("DAO.DBEngine.120", "eng"),
            Call("eng", "OpenRecordset", "rs"),
            new LoopUntil("rs", "EOF", 5, [Call("rs", "Fields", "row")]),
            new Release("row"),
            Call("eng", "Anchor"));
        var p3 = new ReductionProgram(loopBind, anchor: 4);
        Assert.Equal([0, 1, 2, 3, 4], p3.Closure([]));

        // (4) Top-level binding before a LoopUntil that conditionally rebinds the same name:
        //     a later use must still keep the prior top-level binding because the loop may execute 0 iterations.
        Question conditionalRebind = MakeQuestion(
            new CreateObject("DAO.DBEngine.120", "eng"),
            Call("eng", "OpenRecordset", "rs"),
            Call("eng", "DefaultRow", "row"),
            new LoopUntil("rs", "EOF", 5, [Call("rs", "Fields", "row")]),
            Call("row", "Count"));
        var p4 = new ReductionProgram(conditionalRebind, anchor: 4);
        Assert.Equal([0, 1, 2, 3, 4], p4.Closure([]));

        // (5) Consecutive duplicate Release("x") with no intervening binder must stay in Closure(Units)
        //     so baseline reduction never drops an operation before running a trial.
        Question doubleRelease = MakeQuestion(
            new CreateObject("DAO.DBEngine.120", "eng"),
            Call("eng", "Open", "x"),
            new Release("x"),
            new Release("x"),
            Call("eng", "Anchor"));
        var p5 = new ReductionProgram(doubleRelease, anchor: 4);
        Assert.Equal([0, 1, 2, 3, 4], p5.Closure(p5.Units));
        Assert.Equal([0, 1, 2, 3, 4], p5.Closure([]));

        // (6) Release as the anchor stays kept along with its reaching binder.
        Question releaseAnchor = MakeQuestion(
            new CreateObject("DAO.DBEngine.120", "eng"),
            Call("eng", "Noise"),
            Call("eng", "Open", "x"),
            new Release("x"));
        var p6 = new ReductionProgram(releaseAnchor, anchor: 3);
        Assert.Equal([0, 2, 3], p6.Closure([]));
        Assert.Equal([0, 1, 2, 3], p6.Closure(p6.Units));
    }

    // -------------------------------------------------------------------------
    // Bundle A — Item 3: HeldIdentities exact release/EnumEvent & InvalidDataPage
    // -------------------------------------------------------------------------

    [Fact]
    public void HeldIdentities_only_unbinds_on_release_event_and_tracks_EnumEvent_item_bindings()
    {
        // (1) InterfacesEvent, TypeEvent, and ConnectionEvent all carry "target" without "member"/"newEnumHresult";
        //     none of them may release the held binding on "sf".
        JsonNode[] events =
        [
            JsonNode.Parse("""{"event":"invoke","target":"rs","member":"Fields","result":{"vt":9,"identity":"u4"},"bind":"sf"}""")!,
            JsonNode.Parse("""{"event":"interfaces","target":"sf","results":[]}""")!,
            JsonNode.Parse("""{"event":"type","target":"sf","name":"Fields"}""")!,
            JsonNode.Parse("""{"event":"connection","op":"advise","name":"c1","target":"sf","steps":[]}""")!,
            JsonNode.Parse("""{"event":"invoke","target":"rs","member":"Fields","result":{"vt":9,"identity":"u4"}}""")!,
            JsonNode.Parse("""{"event":"release","target":"sf","returnedCount":0,"implicit":false}""")!,
            JsonNode.Parse("""{"event":"invoke","target":"rs","member":"Fields","result":{"vt":9,"identity":"u4"}}""")!,
        ];
        JsonNode[] normalized = CallTraceComparison.HeldIdentities(events);
        Assert.Equal("o1", normalized[0]["result"]!["identity"]!.GetValue<string>());
        Assert.Equal("o1", normalized[4]["result"]!["identity"]!.GetValue<string>());
        Assert.Equal("o2", normalized[6]["result"]!["identity"]!.GetValue<string>());

        // (2) Retained EnumEvent (no "bind" property, matched via implicit ReleaseEvent at "<itemPath>release"):
        //     the enumerated item stays held across body events and releases cleanly at "<itemPath>release".
        JsonNode[] retainedEnum =
        [
            JsonNode.Parse("""{"event":"invoke","target":"rs","member":"Fields","result":{"vt":9,"identity":"u1"},"bind":"f","programPath":"1"}""")!,
            JsonNode.Parse("""{"event":"enum","target":"fs","newEnumHresult":"0x00000000","steps":[{"op":"Next","hresult":"0x00000000","fetched":1,"item":{"vt":9,"identity":"u11"}}],"programPath":"2[0].next"}""")!,
            JsonNode.Parse("""{"event":"invoke","target":"f","member":"Self","result":{"vt":9,"identity":"u11"},"programPath":"2[0].0"}""")!,
            JsonNode.Parse("""{"event":"release","target":"f","returnedCount":0,"implicit":true,"programPath":"2[0].release"}""")!,
            JsonNode.Parse("""{"event":"invoke","target":"rs","member":"AfterEnum","result":{"vt":9,"identity":"u11"},"programPath":"3"}""")!,
            JsonNode.Parse("""{"event":"invoke","target":"rs","member":"CheckOverwrittenOuter","result":{"vt":9,"identity":"u1"},"programPath":"4"}""")!,
        ];
        JsonNode[] enumNorm = CallTraceComparison.HeldIdentities(retainedEnum);
        Assert.Equal("o1", enumNorm[0]["result"]!["identity"]!.GetValue<string>());
        Assert.Equal("o2", enumNorm[1]["steps"]![0]!["item"]!["identity"]!.GetValue<string>());
        Assert.Equal("o2", enumNorm[2]["result"]!["identity"]!.GetValue<string>()); // still held inside 2[0].*
        Assert.Equal("o3", enumNorm[4]["result"]!["identity"]!.GetValue<string>()); // released after 2[0].release
        Assert.Equal("o4", enumNorm[5]["result"]!["identity"]!.GetValue<string>()); // u1 was overwritten when 2[0].next rebound "f"
    }

    [Fact]
    public void NativeImageInspector_emits_AllocationInvalidDataPage_for_zeroed_or_non_data_pages_in_OwnedMap()
    {
        byte[] oracle = RepoArtifacts.ReadAll(Ado1bMain);
        NativeImageReport baseline = NativeImageInspector.VerifyStandalone(oracle, D);
        Assert.True(baseline.IsValid);
        InspectedTable table = baseline.UserTables.First(t => t.Rows.Count > 0);
        uint dataPage = table.Rows[0].Root.Page;
        int pageOffset = (int)(dataPage * (long)D.PageSize);

        // (1) Released page kind (0x09) emits AllocationReleasedPageStillOwned only.
        byte[] releasedCopy = (byte[])oracle.Clone();
        releasedCopy[pageOffset + D.DataPage.Kind.Offset] = D.DataPage.ReleasedDataKind;
        NativeImageReport releasedReport = NativeImageInspector.VerifyStandalone(releasedCopy, D);
        Assert.False(releasedReport.IsValid);
        Assert.Contains(releasedReport.Findings, f => f.Code == "AllocationReleasedPageStillOwned" && f.Path == $"table[{table.Entry.Name}].page[{dataPage}]");
        Assert.DoesNotContain(releasedReport.Findings, f => f.Code == "AllocationInvalidDataPage" && f.Path == $"table[{table.Entry.Name}].page[{dataPage}]");

        // (2) Zeroed page (kind 0x00) in OwnedMap emits AllocationInvalidDataPage.
        byte[] zeroedCopy = (byte[])oracle.Clone();
        zeroedCopy.AsSpan(pageOffset, D.PageSize).Clear();
        NativeImageReport zeroedReport = NativeImageInspector.VerifyStandalone(zeroedCopy, D);
        Assert.False(zeroedReport.IsValid);
        Assert.Contains(zeroedReport.Findings, f => f.Code == "AllocationInvalidDataPage" && f.Path == $"table[{table.Entry.Name}].page[{dataPage}]");

        // (3) LVAL page (kind 0x01 with "LVAL" owner marker) in table OwnedMap emits AllocationInvalidDataPage.
        byte[] lvalCopy = (byte[])oracle.Clone();
        lvalCopy[pageOffset + D.DataPage.Kind.Offset] = 0x01;
        "LVAL"u8.CopyTo(lvalCopy.AsSpan(pageOffset + D.DataPage.Owner.Offset, 4));
        NativeImageReport lvalReport = NativeImageInspector.VerifyStandalone(lvalCopy, D);
        Assert.False(lvalReport.IsValid);
        Assert.Contains(lvalReport.Findings, f => f.Code == "AllocationInvalidDataPage" && f.Path == $"table[{table.Entry.Name}].page[{dataPage}]");
    }

    // -------------------------------------------------------------------------
    // Bundle B — Item 4: ReduceCommand --rule & calls.structural support
    // -------------------------------------------------------------------------

    [Fact]
    public void ReduceCommand_supports_rule_option_structural_dispatch_keepObservedDbFiles_and_ReductionRecord_Rule()
    {
        string storeRoot = Path.Combine(_root, "reduce-store");
        string evidenceDir = Path.Combine(_root, "reduce-evidence");
        Directory.CreateDirectory(storeRoot);
        Directory.CreateDirectory(evidenceDir);
        var store = new JobStore(storeRoot);

        Question original = new()
        {
            Probe = "r-w127/reduce-structural",
            BookRefs = ["T-EVID-31"],
            Description = "reduce structural test",
            CallerSurface = "native-idispatch/x64",
            InvokeLcid = 1033,
            ObservationRecipe = ["excepinfo"],
            Program =
            [
                new CreateObject("DAO.DBEngine.120", "eng"),
                Call("eng", "Noise"),
                Call("eng", "FailOp"),
            ],
        };
        string questionPath = Path.Combine(_root, "reduce-structural.question.json");
        EvidenceJson.WriteAtomic(questionPath, original);

        // Seed retained oracle record.
        string oracleAttemptId = "r-w127.reduce-structural.oracle.a1";
        Capture oracleCapture = MakeSimpleCapture(oracleAttemptId, original.Key(), @"C:\runs\o", "0x00000000", null);
        var oracleRecord = new EvidenceRecord
        {
            RecordId = oracleAttemptId,
            RetainedUtc = DateTimeOffset.UtcNow,
            Probe = original.Probe,
            BookRefs = original.BookRefs,
            Description = original.Description,
            Token = "oracle-token",
            QuestionKey = original.Key(),
            Question = original,
            Manifest = new CaptureManifest
            {
                AttemptId = oracleAttemptId,
                Token = "oracle-token",
                QuestionKey = original.Key(),
                WorkerGeneration = 1,
                Execution = Execution.ReturnedSuccess,
                Capture = "Complete",
                Problems = [],
                Artifacts = [],
                Owner = new OwnerReport { Ownership = "test" },
                SealedUtc = DateTimeOffset.UtcNow,
            },
            Capture = oracleCapture,
            Artifacts = [],
        };
        string recordPath = Program.RecordPath(evidenceDir, original, oracleAttemptId);
        Directory.CreateDirectory(Path.GetDirectoryName(recordPath)!);
        EvidenceJson.WriteAtomic(recordPath, oracleRecord);

        // Seed comparisons.jsonl with a structural mismatch followed by a trace match so --rule calls.structural must filter.
        string calcPrefix = Program.TokenOf(original, ImplementationSelection.CalcDbEnvironment) + ".a";
        var structuralDiff = new Difference("2 $.invokeHresult", "\"0x00000000\"", "\"0x80020009\"", "call");
        var structuralVerdict = new ComparisonRecord
        {
            CaseId = original.Probe,
            OracleCapture = oracleAttemptId,
            CandidateCapture = calcPrefix + "1",
            Rule = CallTraceComparison.StructuralRule.Key,
            Status = ComparisonStatus.Mismatched,
            FirstDifference = structuralDiff,
            Differences = [structuralDiff],
        };
        var traceVerdict = new ComparisonRecord
        {
            CaseId = original.Probe,
            OracleCapture = oracleAttemptId,
            CandidateCapture = calcPrefix + "2",
            Rule = CallTraceComparison.Rule.Key,
            Status = ComparisonStatus.Matched,
        };
        string ledgerPath = Path.Combine(storeRoot, "comparisons.jsonl");
        EvidenceJson.AppendLine(ledgerPath, structuralVerdict);
        EvidenceJson.AppendLine(ledgerPath, traceVerdict);

        Assert.Equal(CallTraceComparison.StructuralRule.Key, ReduceCommand.LatestVerdict(storeRoot, calcPrefix, "calls.structural")?.Rule);
        Assert.Equal(CallTraceComparison.Rule.Key, ReduceCommand.LatestVerdict(storeRoot, calcPrefix, "calls.trace")?.Rule);
        Assert.Equal(CallTraceComparison.Rule.Key, ReduceCommand.LatestVerdict(storeRoot, calcPrefix)?.Rule);

        // Run ReduceCommand with --rule calls.structural and verify keepObservedDbFiles=true and ReductionRecord.Rule.
        var observedKeepFlags = new List<(string Env, bool Keep)>();
        CaptureManifest FakeRun(string token, string env, Question q, bool keepObserved)
        {
            observedKeepFlags.Add((env, keepObserved));
            store.SubmitOrQuery(token, q, env);
            ImplementationSelection? impl = env == ImplementationSelection.CalcDbEnvironment
                ? new ImplementationSelection("calcdb", @"C:\deploy", new string('a', 64))
                : null;
            AttemptRecord attempt = store.PrepareAttempt(token, "rev", "book", impl);
            string dir = store.AttemptDirectory(attempt.AttemptId);
            // Fail FailOp on CalcDb so both baseline and reduced question keep the defining failure.
            Capture capture = MakeSimpleCapture(
                attempt.AttemptId,
                q.Key(),
                dir,
                env == ImplementationSelection.CalcDbEnvironment ? "0x80020009" : "0x00000000",
                env == ImplementationSelection.CalcDbEnvironment ? "CalcDb.dll" : null,
                q.Program);
            string capturePath = Path.Combine(dir, "capture.json");
            File.WriteAllText(capturePath, EvidenceJson.Serialize(capture));
            byte[] captureBytes = File.ReadAllBytes(capturePath);
            EvidenceJson.TryCreateNew(Path.Combine(dir, "receipts", "started.json"), new StartedReceipt(attempt.AttemptId, 1, 1, DateTimeOffset.UtcNow));
            EvidenceJson.TryCreateNew(Path.Combine(dir, "receipts", "returned.json"), new ReturnedReceipt(attempt.AttemptId, 1, Hashing.Sha256Hex(captureBytes), captureBytes.LongLength, DateTimeOffset.UtcNow));
            return store.Seal(attempt, [new OwnerReport { Participant = "a", Launched = true, ProcessId = 1, Ownership = "test", ExitCode = 0, ExitObserved = true }]);
        }

        int exit = ReduceCommand.Run(
            store,
            Options.Parse(["--question", questionPath, "--rule", "calls.structural", "--max-trials", "5"]),
            evidenceDir,
            FakeRun);
        Assert.Equal(0, exit);
        Assert.NotEmpty(observedKeepFlags);
        Assert.All(observedKeepFlags, pair => Assert.True(pair.Keep));

        string reductionFile = Assert.Single(Directory.EnumerateFiles(Path.Combine(storeRoot, "reductions"), "*.json"));
        ReductionRecord reduced = EvidenceJson.Read<ReductionRecord>(reductionFile);
        Assert.Equal(CallTraceComparison.StructuralRule.Key, reduced.Rule);
        Assert.Equal([0, 2], reduced.KeptOperations);
    }

    private static Capture MakeSimpleCapture(
        string attemptId,
        string questionKey,
        string attemptDir,
        string failOpHresult,
        string? candidateModule,
        IReadOnlyList<Operation>? program = null)
    {
        var events = new List<CaptureEvent>
        {
            new ModulesEvent
            {
                Seq = 1,
                ProgramPath = "end",
                Label = "ident",
                Complete = true,
                BytesNeeded = 8,
                BytesProvided = 8,
                ModulePaths = candidateModule is null ? [@"C:\ace\ACECORE.DLL"] : [@"C:\deploy\" + candidateModule],
                Identities = [],
            },
            new ModulesEvent
            {
                Seq = 2,
                ProgramPath = "end",
                Label = "deliberate-truncation",
                Deliberate = true,
                Complete = false,
                BytesNeeded = 80,
                BytesProvided = 8,
                ModulePaths = [@"C:\worker.exe"],
                Identities = [],
            },
        };
        int seq = 2;
        IReadOnlyList<Operation> ops = program ?? [new CreateObject("DAO.DBEngine.120", "eng"), Call("eng", "Noise"), Call("eng", "FailOp")];
        for (int i = 0; i < ops.Count; i++)
        {
            string p = i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            switch (ops[i])
            {
                case CreateObject c:
                    events.Add(new CreateEvent
                    {
                        Seq = ++seq,
                        ProgramPath = p,
                        ProgId = c.ProgId,
                        ClsidFromProgIdHresult = "0x00000000",
                        CoCreateInstanceHresult = "0x00000000",
                        Bind = c.Bind,
                        Object = new CapturedValue { Vt = 9, VtName = "VT_DISPATCH", Identity = "u1" },
                        Registration = new RegistrationView("test"),
                    });
                    break;
                case Invoke inv:
                    events.Add(new InvokeEvent
                    {
                        Seq = ++seq,
                        ProgramPath = p,
                        Target = inv.Target,
                        Member = inv.Member,
                        Flags = 3,
                        Args = [],
                        InvokeHresult = inv.Member == "FailOp" ? failOpHresult : "0x00000000",
                    });
                    break;
            }
        }
        return new Capture
        {
            AttemptId = attemptId,
            WorkerGeneration = 1,
            QuestionKey = questionKey,
            Environment = MakeEnv(attemptDir, candidateModule is null ? null : "calcdb"),
            Events = events,
            Artifacts = [],
            Execution = Execution.ReturnedSuccess,
            CaptureErrors = [],
        };
    }

    // -------------------------------------------------------------------------
    // Bundle B — Item 5: CompareSetCommand --record guard & tools/ dirty check
    // -------------------------------------------------------------------------

    [Fact]
    public void CompareSetCommand_ValidateRecordBaseline_guards_core_baseline_and_dirty_check_covers_tools_and_slnx()
    {
        string repo = RepoRoot();
        string defaultSet = Path.Combine(repo, "probes", "compare-set.json");
        string wideSet = Path.Combine(repo, "probes", "compare-set-wide.json");

        // Valid default core trace run passes guard.
        Program.ValidateRecordBaseline(Options.Parse(["--record"]), repo, defaultSet, CallTraceComparison.Rule);

        // --diff with --record is refused.
        Assert.Throws<ArgumentException>(() =>
            Program.ValidateRecordBaseline(Options.Parse(["--record", "--diff", "prev-run"]), repo, defaultSet, CallTraceComparison.Rule));

        // Partial --dirs run is refused.
        Assert.Throws<ArgumentException>(() =>
            Program.ValidateRecordBaseline(Options.Parse(["--record", "--dirs", "r-fmt-1"]), repo, defaultSet, CallTraceComparison.Rule));

        // Non-default --set (wide or custom) is refused.
        Assert.Throws<ArgumentException>(() =>
            Program.ValidateRecordBaseline(Options.Parse(["--record", "--set", wideSet]), repo, wideSet, CallTraceComparison.Rule));

        // Non-trace --rule (calls.structural) is refused.
        Assert.Throws<ArgumentException>(() =>
            Program.ValidateRecordBaseline(Options.Parse(["--record", "--rule", "calls.structural"]), repo, defaultSet, CallTraceComparison.StructuralRule));

        // Dirty status check covers src, tools, Directory.Build.props, global.json, and CalcDb.slnx.
        Assert.Contains(" src ", Program.CompareSetDirtyStatusArgs, StringComparison.Ordinal);
        Assert.Contains(" tools ", Program.CompareSetDirtyStatusArgs, StringComparison.Ordinal);
        Assert.Contains(" Directory.Build.props ", Program.CompareSetDirtyStatusArgs, StringComparison.Ordinal);
        Assert.Contains(" global.json ", Program.CompareSetDirtyStatusArgs, StringComparison.Ordinal);
        Assert.EndsWith(" CalcDb.slnx", Program.CompareSetDirtyStatusArgs, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // Bundle B — Item 6: Pruned verdict reuse, FreezeNamed roles, OwnedWorker PIDs
    // -------------------------------------------------------------------------

    [Fact]
    public void RunBatchQuestion_reuses_recorded_verdict_after_candidate_pruning_without_rerunning()
    {
        string storeRoot = Path.Combine(_root, "warm-store");
        string evidenceDir = Path.Combine(_root, "warm-evidence");
        Directory.CreateDirectory(storeRoot);
        Directory.CreateDirectory(evidenceDir);
        var store = new JobStore(storeRoot);

        string moduleSha = new string('c', 64);
        var impl = new ImplementationSelection("calcdb", @"C:\deploy", moduleSha);
        Question question = new()
        {
            Probe = "r-w127/warm-prune-reuse",
            BookRefs = ["T-EVID-02"],
            Description = "warm prune reuse test",
            CallerSurface = "native-idispatch/x64",
            InvokeLcid = 1033,
            ObservationRecipe = ["excepinfo"],
            Program = [new ObserveModules("m")],
        };

        // Seed retained oracle record.
        string oracleAttemptId = "r-w127.warm-prune-reuse.oracle.a1";
        Capture oracleCapture = MakeSimpleCapture(oracleAttemptId, question.Key(), @"C:\runs\oracle", "0x00000000", null, []);
        var oracleRecord = new EvidenceRecord
        {
            RecordId = oracleAttemptId,
            RetainedUtc = DateTimeOffset.UtcNow,
            Probe = question.Probe,
            BookRefs = question.BookRefs,
            Description = question.Description,
            Token = "oracle-tok",
            QuestionKey = question.Key(),
            Question = question,
            Manifest = new CaptureManifest
            {
                AttemptId = oracleAttemptId,
                Token = "oracle-tok",
                QuestionKey = question.Key(),
                WorkerGeneration = 1,
                Execution = Execution.ReturnedSuccess,
                Capture = "Complete",
                Problems = [],
                Artifacts = [],
                Owner = new OwnerReport { Ownership = "test" },
                SealedUtc = DateTimeOffset.UtcNow,
            },
            Capture = oracleCapture,
            Artifacts = [],
        };
        string oracleRecordPath = Program.RecordPath(evidenceDir, question, oracleAttemptId);
        Directory.CreateDirectory(Path.GetDirectoryName(oracleRecordPath)!);
        EvidenceJson.WriteAtomic(oracleRecordPath, oracleRecord);

        // Seed a sealed complete candidate attempt with an output artifact, then prune its working/artifact dirs.
        string token = Program.TokenOf(question, ImplementationSelection.CalcDbEnvironment);
        store.SubmitOrQuery(token, question, ImplementationSelection.CalcDbEnvironment);
        AttemptRecord attempt = store.PrepareAttempt(token, "rev", "book", impl);
        string attemptDir = store.AttemptDirectory(attempt.AttemptId);
        string outPath = Path.Combine(attemptDir, "artifacts", "output_out.accdb");
        Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
        byte[] outBytes = "candidate-output-bytes"u8.ToArray();
        File.WriteAllBytes(outPath, outBytes);
        string outSha = Hashing.Sha256Hex(outBytes);
        Capture candCapture = MakeSimpleCapture(attempt.AttemptId, question.Key(), attemptDir, "0x00000000", "CalcDb.dll", []) with
        {
            Artifacts = [new ArtifactRef("output:out.accdb", "output-file", "artifacts/output_out.accdb", outBytes.Length, outSha)],
        };
        string candCapturePath = Path.Combine(attemptDir, "capture.json");
        File.WriteAllText(candCapturePath, EvidenceJson.Serialize(candCapture));
        byte[] candCaptureBytes = File.ReadAllBytes(candCapturePath);
        EvidenceJson.TryCreateNew(Path.Combine(attemptDir, "receipts", "started.json"), new StartedReceipt(attempt.AttemptId, 1, 1, DateTimeOffset.UtcNow));
        EvidenceJson.TryCreateNew(Path.Combine(attemptDir, "receipts", "returned.json"), new ReturnedReceipt(attempt.AttemptId, 1, Hashing.Sha256Hex(candCaptureBytes), candCaptureBytes.LongLength, DateTimeOffset.UtcNow));
        CaptureManifest sealedManifest = store.Seal(attempt, [new OwnerReport { Participant = "a", Launched = true, ProcessId = 1, Ownership = "test", ExitCode = 0, ExitObserved = true }]);
        Assert.True(sealedManifest.IsComplete);

        // Record the comparison verdict in comparisons.jsonl, then prune candidate artifacts (matching Run 1 of batch --compare).
        var recordedVerdict = new ComparisonRecord
        {
            CaseId = question.Probe,
            OracleCapture = oracleAttemptId,
            CandidateCapture = sealedManifest.AttemptId,
            Rule = CallTraceComparison.Rule.Key,
            Status = ComparisonStatus.Matched,
            Notes = ["cached-from-run-1"],
        };
        EvidenceJson.AppendLine(Path.Combine(storeRoot, "comparisons.jsonl"), recordedVerdict);
        Program.PruneAttemptResult pruned = Program.PruneCandidateWorkingFiles(store, sealedManifest.AttemptId);
        Assert.True(pruned.Pruned);
        var retained = new ArtifactStore(Path.Combine(evidenceDir, "artifacts"), Path.Combine(storeRoot, "cas"));
        Assert.True(Program.NeedsRerunBecausePruned(store, retained, sealedManifest));

        // Run 2 without --rerun: must reuse the pruned attempt & recorded verdict without calling RunAttempt.
        // Pass a nonexistent --worker path so any unexpected re-execution fails immediately.
        string bogusWorker = Path.Combine(_root, "nonexistent-worker.exe");
        var setup = new Program.AttemptSetup("rev", "book", impl);
        Program.BatchRun warmRun = Program.RunBatchQuestion(
            store,
            Options.Parse(["--worker", bogusWorker]),
            _root,
            evidenceDir,
            ImplementationSelection.CalcDbEnvironment,
            setup,
            question,
            compare: true,
            CallTraceComparison.Rule);
        Assert.Equal(sealedManifest.AttemptId, warmRun.Manifest.AttemptId);
        Assert.NotNull(warmRun.Verdict);
        Assert.Equal(ComparisonStatus.Matched, warmRun.Verdict!.Status);
        Assert.Contains("cached-from-run-1", warmRun.Verdict.Notes);
        Assert.NotNull(warmRun.Oracle);

        // LoadRecordedVerdicts ignores malformed tail lines and evicts older Matched entries superseded by EvidenceIncomplete.
        string resilientStoreRoot = Path.Combine(_root, "resilient-ledger");
        Directory.CreateDirectory(resilientStoreRoot);
        string resilientLedger = Path.Combine(resilientStoreRoot, "comparisons.jsonl");
        EvidenceJson.AppendLine(resilientLedger, recordedVerdict);
        EvidenceJson.AppendLine(resilientLedger, recordedVerdict with { CandidateCapture = "other.a1", Status = ComparisonStatus.Matched });
        EvidenceJson.AppendLine(resilientLedger, recordedVerdict with { Status = ComparisonStatus.EvidenceIncomplete });
        File.AppendAllText(resilientLedger, "{\"caseId\":\"truncated-tail\"");
        Dictionary<(string CandidateCapture, string OracleCapture, string Rule), ComparisonRecord> loadedVerdicts = Program.LoadRecordedVerdicts(resilientStoreRoot);
        Assert.False(loadedVerdicts.ContainsKey((sealedManifest.AttemptId, oracleAttemptId, CallTraceComparison.Rule.Key)));
        Assert.True(loadedVerdicts.ContainsKey(("other.a1", oracleAttemptId, CallTraceComparison.Rule.Key)));

        // --rerun, --keep-candidate-files, or --rule calls.structural must NOT reuse the pruned attempt:
        // each prepares a fresh attempt (which seals NotStarted against the bogus worker path).
        foreach ((string label, string[] cliArgs, ComparisonRule rule) in new (string, string[], ComparisonRule)[]
        {
            ("rerun", ["--worker", bogusWorker, "--rerun"], CallTraceComparison.Rule),
            ("keep-files", ["--worker", bogusWorker, "--keep-candidate-files"], CallTraceComparison.Rule),
            ("structural", ["--worker", bogusWorker], CallTraceComparison.StructuralRule),
        })
        {
            string subStoreRoot = Path.Combine(_root, "warm-store-" + label);
            var subStore = new JobStore(subStoreRoot);
            subStore.SubmitOrQuery(token, question, ImplementationSelection.CalcDbEnvironment);
            AttemptRecord subAttempt = subStore.PrepareAttempt(token, "rev", "book", impl);
            string subDir = subStore.AttemptDirectory(subAttempt.AttemptId);
            string subOut = Path.Combine(subDir, "artifacts", "output_out.accdb");
            Directory.CreateDirectory(Path.GetDirectoryName(subOut)!);
            File.WriteAllBytes(subOut, outBytes);
            Capture subCapture = MakeSimpleCapture(subAttempt.AttemptId, question.Key(), subDir, "0x00000000", "CalcDb.dll", []) with
            {
                Artifacts = [new ArtifactRef("output:out.accdb", "output-file", "artifacts/output_out.accdb", outBytes.Length, outSha)],
            };
            string subCapPath = Path.Combine(subDir, "capture.json");
            File.WriteAllText(subCapPath, EvidenceJson.Serialize(subCapture));
            byte[] subCapBytes = File.ReadAllBytes(subCapPath);
            EvidenceJson.TryCreateNew(Path.Combine(subDir, "receipts", "started.json"), new StartedReceipt(subAttempt.AttemptId, 1, 1, DateTimeOffset.UtcNow));
            EvidenceJson.TryCreateNew(Path.Combine(subDir, "receipts", "returned.json"), new ReturnedReceipt(subAttempt.AttemptId, 1, Hashing.Sha256Hex(subCapBytes), subCapBytes.LongLength, DateTimeOffset.UtcNow));
            CaptureManifest subManifest = subStore.Seal(subAttempt, [new OwnerReport { Participant = "a", Launched = true, ProcessId = 1, Ownership = "test", ExitCode = 0, ExitObserved = true }]);
            EvidenceJson.AppendLine(Path.Combine(subStoreRoot, "comparisons.jsonl"), recordedVerdict with { CandidateCapture = subManifest.AttemptId });
            Assert.True(Program.PruneCandidateWorkingFiles(subStore, subManifest.AttemptId).Pruned);

            Program.BatchRun freshRun = Program.RunBatchQuestion(
                subStore,
                Options.Parse(cliArgs),
                _root,
                evidenceDir,
                ImplementationSelection.CalcDbEnvironment,
                setup,
                question,
                compare: true,
                rule);
            Assert.NotEqual(subManifest.AttemptId, freshRun.Manifest.AttemptId);
            Assert.Equal(Execution.NotStarted, freshRun.Manifest.Execution);
        }
    }

    [Fact]
    public void FreezeNamed_handles_single_and_multi_colon_roles_changed_input_and_rejects_invalid_names()
    {
        string storeRoot = Path.Combine(_root, "freeze-store");
        string fakeRepo = Path.Combine(_root, "freeze-repo");
        Directory.CreateDirectory(Path.Combine(fakeRepo, "probes"));
        Directory.CreateDirectory(Path.Combine(fakeRepo, "evidence", "artifacts"));
        var store = new JobStore(storeRoot);

        string seedFile = Path.Combine(_root, "seed.accdb");
        File.WriteAllBytes(seedFile, "seed-db"u8.ToArray());
        FixtureInput input = store.ImportContent(seedFile, "main", "r-cat-1-accdb-empty.accdb", provenance: null);

        Question question = new()
        {
            Probe = "r-w127/freeze-roles",
            BookRefs = ["T-EVID-02"],
            Description = "freeze role test",
            CallerSurface = "native-idispatch/x64",
            InvokeLcid = 1033,
            ObservationRecipe = [],
            Inputs = [input],
            Program = [new ObserveModules("m")],
        };
        store.SubmitOrQuery("freeze-tok", question, "windows-x64-ace-local");
        AttemptRecord attempt = store.PrepareAttempt("freeze-tok", "rev", "book");
        string attemptDir = store.AttemptDirectory(attempt.AttemptId);
        string snapPath = Path.Combine(attemptDir, "artifacts", "snapshot_after_my-fixture.accdb");
        Directory.CreateDirectory(Path.GetDirectoryName(snapPath)!);
        byte[] snapBytes = "snapshot-payload"u8.ToArray();
        File.WriteAllBytes(snapPath, snapBytes);
        string snapSha = Hashing.Sha256Hex(snapBytes);

        var manifest = new CaptureManifest
        {
            AttemptId = attempt.AttemptId,
            Token = "freeze-tok",
            QuestionKey = question.Key(),
            WorkerGeneration = 1,
            Execution = Execution.ReturnedSuccess,
            Capture = "Complete",
            Problems = [],
            Artifacts = [new ArtifactRef("snapshot:after:my-fixture.accdb", "file-snapshot", "artifacts/snapshot_after_my-fixture.accdb", snapBytes.Length, snapSha)],
            Owner = new OwnerReport { Ownership = "test" },
            SealedUtc = DateTimeOffset.UtcNow,
        };

        Assert.Equal("foo.accdb", Program.ExtractFreezeFileName(store, manifest, new ArtifactRef("output:foo.accdb", "output-file", "artifacts/x", 1, snapSha)));
        Assert.Equal("foo.accdb", Program.ExtractFreezeFileName(store, manifest, new ArtifactRef("snapshot:after-write:foo.accdb", "file-snapshot", "artifacts/x", 1, snapSha)));
        Assert.Equal("foo.laccdb", Program.ExtractFreezeFileName(store, manifest, new ArtifactRef("lockfile:mid:foo.laccdb", "lockfile-snapshot", "artifacts/x", 1, snapSha)));
        Assert.Equal("foo.accdb", Program.ExtractFreezeFileName(store, manifest, new ArtifactRef("b:output:foo.accdb", "output-file", "artifacts/x", 1, snapSha)));
        Assert.Equal("foo.accdb", Program.ExtractFreezeFileName(store, manifest, new ArtifactRef("observed:3:work:mid:foo.accdb", "observed-db-snapshot", "artifacts/x", 1, snapSha)));
        Assert.Equal("r-cat-1-accdb-empty.accdb", Program.ExtractFreezeFileName(store, manifest, new ArtifactRef("changed-input:main", "changed-input", "artifacts/x", 1, snapSha)));
        Assert.Equal("r-cat-1-accdb-empty.accdb", Program.ExtractFreezeFileName(store, manifest, new ArtifactRef("b:changed-input:main", "changed-input", "artifacts/x", 1, snapSha)));
        Assert.Equal("r-cat-1-accdb-empty.accdb", Program.ExtractFreezeFileName(store, manifest, new ArtifactRef("b-changed-input:main", "changed-input", "artifacts/x", 1, snapSha)));

        Assert.Throws<ArgumentException>(() => Program.ExtractFreezeFileName(store, manifest, new ArtifactRef("output:", "output-file", "artifacts/x", 1, snapSha)));
        Assert.Throws<ArgumentException>(() => Program.ExtractFreezeFileName(store, manifest, new ArtifactRef("output:..", "output-file", "artifacts/x", 1, snapSha)));
        Assert.Throws<ArgumentException>(() => Program.ExtractFreezeFileName(store, manifest, new ArtifactRef("output:dir/foo.accdb", "output-file", "artifacts/x", 1, snapSha)));
        Assert.Throws<ArgumentException>(() => Program.ExtractFreezeFileName(store, manifest, new ArtifactRef("output:dir\\foo.accdb", "output-file", "artifacts/x", 1, snapSha)));
        Assert.Throws<ArgumentException>(() => Program.ExtractFreezeFileName(store, manifest, new ArtifactRef("changed-input:bad:role", "changed-input", "artifacts/x", 1, snapSha)));
        Assert.Throws<ArgumentException>(() => Program.ExtractFreezeFileName(store, manifest, new ArtifactRef("output:CON", "output-file", "artifacts/x", 1, snapSha)));
        Assert.Throws<ArgumentException>(() => Program.ExtractFreezeFileName(store, manifest, new ArtifactRef("output:NUL.accdb", "output-file", "artifacts/x", 1, snapSha)));
        Assert.Throws<ArgumentException>(() => Program.ExtractFreezeFileName(store, manifest, new ArtifactRef("output:COM1.mdb", "output-file", "artifacts/x", 1, snapSha)));
        Assert.Throws<ArgumentException>(() => Program.ExtractFreezeFileName(store, manifest, new ArtifactRef("output:foo.", "output-file", "artifacts/x", 1, snapSha)));
        Assert.Throws<ArgumentException>(() => Program.ExtractFreezeFileName(store, manifest, new ArtifactRef("output:foo ", "output-file", "artifacts/x", 1, snapSha)));

        // End-to-end FreezeNamed on a multi-colon snapshot role writes clean FileName and fixture key.
        Program.FreezeNamed(store, fakeRepo, manifest, manifest.Artifacts[0]);
        var registry = EvidenceJson.Read<Dictionary<string, FixtureInput>>(Path.Combine(fakeRepo, "probes", "fixtures.json"));
        Assert.True(registry.TryGetValue("my-fixture", out FixtureInput? frozen));
        Assert.Equal("my-fixture.accdb", frozen!.FileName);
        Assert.Equal(snapSha, frozen.Sha256);
    }

    [Fact]
    public void OwnedWorker_RefreshRunActivePids_unions_job_processes_and_drops_exited_job_children()
    {
        var pids = new HashSet<int> { 100, 999 };
        OwnedWorker.RefreshRunActivePids(pids, workerProcessIds: [100, 101], claimedProcessIds: [200], jobProcessIds: [100, 300, 301]);
        Assert.Equal([100, 101, 200, 300, 301], pids.Order().ToArray());

        OwnedWorker.RefreshRunActivePids(pids, workerProcessIds: [100, 101], claimedProcessIds: [200], jobProcessIds: [100, 301]);
        Assert.Equal([100, 101, 200, 301], pids.Order().ToArray());
    }

    // -------------------------------------------------------------------------
    // Bundle B — Item 7: Worker Dispatch.CaptureElements VT_DECIMAL & COM SAFEARRAYs
    // -------------------------------------------------------------------------

    [DllImport("oleaut32.dll")]
    private static extern nint SafeArrayCreateVector(ushort vt, int lBound, uint cElements);

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayPutElement(nint psa, int[] rgIndices, nint pv);

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayDestroy(nint psa);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeDecimal
    {
        public ushort Reserved;
        public byte Scale;
        public byte Sign;
        public uint Hi32;
        public ulong Lo64;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int QueryInterfaceDelegate(nint self, ref Guid riid, out nint ppv);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint AddRefReleaseDelegate(nint self);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetTypeInfoCountDelegate(nint self, out uint pctinfo);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetTypeInfoDelegate(nint self, uint iTInfo, int lcid, out nint ppTInfo);

    [Fact]
    public void Dispatch_CaptureElements_captures_VT_DECIMAL_and_COM_interface_SAFEARRAYs_without_leaking()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        Assembly worker = LoadWorkerAssembly();
        Type dispatchType = worker.GetType("CalcDb.Oracle.Worker.Dispatch", throwOnError: true)!;
        object dispatch = Activator.CreateInstance(dispatchType, 1033)!;
        MethodInfo captureElements = dispatchType.GetMethod("CaptureElements", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;

        // (1) VT_DECIMAL (14) SAFEARRAY: preserve all 16 bytes (Scale, Sign, Hi32, Lo64).
        nint decPsa = SafeArrayCreateVector(14, 0, 2);
        Assert.NotEqual(0, decPsa);
        nint decBuf = Marshal.AllocHGlobal(Marshal.SizeOf<NativeDecimal>());
        try
        {
            Marshal.StructureToPtr(new NativeDecimal { Reserved = 0, Scale = 5, Sign = 0x80, Hi32 = 0x12345678u, Lo64 = 0xFEDCBA9876543210ul }, decBuf, fDeleteOld: false);
            Assert.Equal(0, SafeArrayPutElement(decPsa, [0], decBuf));
            Marshal.StructureToPtr(new NativeDecimal { Reserved = 0, Scale = 2, Sign = 0x00, Hi32 = 0u, Lo64 = 4250ul }, decBuf, fDeleteOld: false);
            Assert.Equal(0, SafeArrayPutElement(decPsa, [1], decBuf));

            var decCaptured = (CapturedValue)captureElements.Invoke(dispatch, [0x2000 | 14, decPsa, (ushort)14, new List<ArrayBound> { new(0, 2) }])!;
            Assert.Null(decCaptured.Unsupported);
            Assert.NotNull(decCaptured.Array?.Elements);
            Assert.Equal(2, decCaptured.Array!.Elements!.Count);
            Assert.Equal(new DecimalParts(5, 0x80, 0x12345678u, 0xFEDCBA9876543210ul), decCaptured.Array.Elements[0].Decimal);
            Assert.Equal(new DecimalParts(2, 0x00, 0u, 4250ul), decCaptured.Array.Elements[1].Decimal);
        }
        finally
        {
            Marshal.FreeHGlobal(decBuf);
            _ = SafeArrayDestroy(decPsa);
        }

        // (2) VT_UNKNOWN (13) and VT_DISPATCH (9) SAFEARRAYs with unmanaged COM vtable stub + null slot:
        //     preserve canonical COM identity aliasing and release every SafeArrayGetElement-AddRef'd reference.
        int refCount = 1; // test's own baseline hold
        Guid iidIUnknown = new("00000000-0000-0000-C000-000000000046");
        Guid iidIDispatch = new("00020400-0000-0000-C000-000000000046");
        QueryInterfaceDelegate qi = (nint self, ref Guid riid, out nint ppv) =>
        {
            if (riid == iidIUnknown || riid == iidIDispatch)
            {
                Interlocked.Increment(ref refCount);
                ppv = self;
                return 0;
            }
            ppv = 0;
            return unchecked((int)0x80004002); // E_NOINTERFACE
        };
        AddRefReleaseDelegate addRef = _ => (uint)Interlocked.Increment(ref refCount);
        AddRefReleaseDelegate release = _ => (uint)Interlocked.Decrement(ref refCount);
        GetTypeInfoCountDelegate getTypeInfoCount = (nint _, out uint pctinfo) =>
        {
            pctinfo = 0;
            return unchecked((int)0x80004001); // E_NOTIMPL
        };
        GetTypeInfoDelegate getTypeInfo = (nint _, uint _, int _, out nint ppTInfo) =>
        {
            ppTInfo = 0;
            return unchecked((int)0x80004001); // E_NOTIMPL
        };

        nint vtbl = Marshal.AllocHGlobal(5 * nint.Size);
        nint stub = Marshal.AllocHGlobal(nint.Size);
        try
        {
            Marshal.WriteIntPtr(vtbl, 0 * nint.Size, Marshal.GetFunctionPointerForDelegate(qi));
            Marshal.WriteIntPtr(vtbl, 1 * nint.Size, Marshal.GetFunctionPointerForDelegate(addRef));
            Marshal.WriteIntPtr(vtbl, 2 * nint.Size, Marshal.GetFunctionPointerForDelegate(release));
            Marshal.WriteIntPtr(vtbl, 3 * nint.Size, Marshal.GetFunctionPointerForDelegate(getTypeInfoCount));
            Marshal.WriteIntPtr(vtbl, 4 * nint.Size, Marshal.GetFunctionPointerForDelegate(getTypeInfo));
            Marshal.WriteIntPtr(stub, 0, vtbl);

            foreach (ushort elemVt in (ushort[])[13, 9])
            {
                nint psa = SafeArrayCreateVector(elemVt, 0, 3);
                Assert.NotEqual(0, psa);
                try
                {
                    Assert.Equal(0, SafeArrayPutElement(psa, [0], stub));
                    Assert.Equal(0, SafeArrayPutElement(psa, [1], stub));
                    Assert.Equal(0, SafeArrayPutElement(psa, [2], 0));

                    int refCountBefore = Volatile.Read(ref refCount);
                    Assert.Equal(3, refCountBefore); // baseline + 2 array slots

                    var captured = (CapturedValue)captureElements.Invoke(dispatch, [0x2000 | elemVt, psa, elemVt, new List<ArrayBound> { new(0, 3) }])!;
                    Assert.Null(captured.Unsupported);
                    Assert.NotNull(captured.Array?.Elements);
                    Assert.Equal(3, captured.Array!.Elements!.Count);
                    Assert.NotNull(captured.Array.Elements[0].Identity);
                    Assert.Equal(captured.Array.Elements[0].Identity, captured.Array.Elements[1].Identity);
                    Assert.Equal("null interface pointer", captured.Array.Elements[2].Display);
                    Assert.Equal(refCountBefore, Volatile.Read(ref refCount)); // zero COM reference leaks
                }
                finally
                {
                    _ = SafeArrayDestroy(psa);
                }
                Assert.Equal(1, Volatile.Read(ref refCount)); // only test's baseline hold remains after SafeArrayDestroy
            }
        }
        finally
        {
            Marshal.FreeHGlobal(stub);
            Marshal.FreeHGlobal(vtbl);
            GC.KeepAlive(qi);
            GC.KeepAlive(addRef);
            GC.KeepAlive(release);
            GC.KeepAlive(getTypeInfoCount);
            GC.KeepAlive(getTypeInfo);
        }
    }
}
