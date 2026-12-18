using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Oracle.Runner;
using CalcDb.Storage;

namespace CalcDb.Corpus.Tests;

/// <summary>
/// Wave 125 Track 2 Bundle 1 regression tests (<c>BUG-CRB-115</c>, <c>BUG-CRB-124</c>, <c>NativeImageInspector</c> Agile dedup):
/// <list type="bullet">
///   <item><see cref="CallTraceComparison"/> provenance detection for <c>MSADOX.DLL</c>, <c>MSJET40.DLL</c>, <c>MSJRO.DLL</c>, and <c>MSADCE.DLL</c>,
///     and per-event live <c>AdoBindings</c> lifetime tracking across <c>ReleaseEvent</c>, non-ADO rebinds, <c>ADOX.*</c>,
///     ADODB/ADOX CLSIDs on <c>Activate</c>/<c>TypeCreate</c>, and <c>EnumEvent</c> item propagation.</item>
///   <item><see cref="NativeImageComparison"/> <c>CompareQueries</c> (<c>SchemaQueryNameMismatch</c> / <c>SchemaQueryFlagsMismatch</c>),
///     <c>CompareRelationships</c> complex flat-table GUID canonicalization, and <c>CompareLogicalRowMultisets</c> logical
///     multi-value set parity with orphan-row enforcement; plus <see cref="NativeImageInspector"/> Agile SID keystream dedup.</item>
///   <item><see cref="ShowPages"/> multi-file <c>RelativePath</c> attribution in <c>--diff input</c> and reverse-chronological
///     <c>Covering</c> (latest read wins).</item>
///   <item><see cref="CompareStops"/> pruned-prefix binary search, capture-free <c>files</c>/TSV stop classification, and
///     <c>create</c>/<c>ActivationEvent</c> classification by <c>ProgId</c>/<c>Class</c> and HRESULT.</item>
/// </list>
/// </summary>
public sealed class Wave125CorpusRunnerProvenanceSafetyTests : IDisposable
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly DateTime FixedTs = new(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);
    private static readonly ulong FixedTsBits = BitConverter.DoubleToUInt64Bits(FixedTs.ToOADate());
    private const string ModuleSha = "aaaa1111bbbb2222cccc3333dddd4444eeee5555ffff66660000111122223333";
    private const string IidIMarshal = "{00000003-0000-0000-C000-000000000046}";
    private const string IidIDispatch = "{00020400-0000-0000-C000-000000000046}";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "calcdb-w125-corpus-" + Guid.NewGuid().ToString("N"));

    public Wave125CorpusRunnerProvenanceSafetyTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static string FindRepoRoot()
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

    private static byte[] LoadArtifactBySha(string sha256)
    {
        string gzPath = Path.Combine(FindRepoRoot(), "evidence", "artifacts", sha256 + ".gz");
        using FileStream fs = File.OpenRead(gzPath);
        using var gz = new GZipStream(fs, CompressionMode.Decompress);
        using var ms = new MemoryStream();
        gz.CopyTo(ms);
        return ms.ToArray();
    }

    private static EnvironmentReceipt MakeEnv(string dir, string? impl = null)
    {
        var env = (EnvironmentReceipt)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(EnvironmentReceipt));
        return env with { AttemptDirectory = dir, Implementation = impl };
    }

    private static Capture MakeCapture(string id, bool candidate, string[] modules, params CaptureEvent[] events)
    {
        string? impl = candidate ? "calcdb" : null;
        var all = new List<CaptureEvent>(events.Length + 1)
        {
            new ModulesEvent
            {
                Seq = 0,
                ProgramPath = "0",
                Label = "loaded",
                Complete = true,
                BytesNeeded = 16,
                BytesProvided = 16,
                ModulePaths = modules,
                Identities = [],
            },
        };
        all.AddRange(events);
        return new Capture
        {
            AttemptId = id,
            WorkerGeneration = 1,
            QuestionKey = "qk1-w125",
            Environment = MakeEnv(@"C:\runs\" + id, impl),
            Events = all,
            Artifacts = [],
            Execution = Execution.ReturnedSuccess,
            CaptureErrors = [],
        };
    }

    // -------------------------------------------------------------------------
    // 1. CallTraceComparison: Provenance & Per-event AdoBindings (BUG-CRB-115)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(@"C:\Program Files\Common Files\System\ado\msadox.dll")]
    [InlineData(@"C:\Windows\System32\MSJET40.DLL")]
    [InlineData(@"C:\Program Files\Common Files\System\ado\MSJRO.DLL")]
    [InlineData(@"C:\Program Files\Common Files\System\msadc\msadce.dll")]
    public void CallTraceComparison_Provenance_fails_when_candidate_loads_native_ADOX_Jet_JRO_or_ADCE(string forbiddenDll)
    {
        Capture oracle = MakeCapture("o.a1", candidate: false, [forbiddenDll]);
        Capture candidate = MakeCapture("c.a1", candidate: true, [@"C:\native\CalcDb.dll", forbiddenDll]);

        ComparisonRecord verdict = CallTraceComparison.Compare("prov-case", "o.a1", oracle, "c.a1", candidate, "CalcDb.dll");
        Assert.Equal(ComparisonStatus.Mismatched, verdict.Status);
        Assert.NotNull(verdict.FirstDifference);
        Assert.Equal("provenance", verdict.FirstDifference!.Kind);
        Assert.Equal("modules", verdict.FirstDifference.Path);
        Assert.Equal(forbiddenDll, verdict.FirstDifference.Actual);
    }

    [Fact]
    public void CallTraceComparison_AdoBindings_tracks_Release_and_rebind_so_DAO_never_inherits_ADO_apartment_suppression()
    {
        static CreateEvent Create(int seq, string path, string progId, string bind) => new()
        {
            Seq = seq,
            ProgramPath = path,
            ProgId = progId,
            ClsidFromProgIdHresult = EvidenceSlim.SOk,
            CoCreateInstanceHresult = EvidenceSlim.SOk,
            Bind = bind,
            Registration = new RegistrationView("test"),
        };
        static ReleaseEvent Rel(int seq, string path, string target) => new()
        {
            Seq = seq,
            ProgramPath = path,
            Target = target,
            ReturnedCount = 0,
            Implicit = false,
        };
        static InterfacesEvent Qi(int seq, string path, string target, string marshalHr) => new()
        {
            Seq = seq,
            ProgramPath = path,
            Target = target,
            Results = new Dictionary<string, string>(StringComparer.Ordinal) { [IidIMarshal] = marshalHr, [IidIDispatch] = EvidenceSlim.SOk },
        };

        // Case A: "rs" holds ADODB.Recordset -> QI differs on IMarshal (accepted); then Release("rs") + rebind "rs" to DAO -> QI differs on IMarshal (MUST FAIL!).
        Capture oracleReleasedRebind = MakeCapture("o1.a1", false, [@"C:\ace\MSADO15.DLL"],
            Create(1, "1", "ADODB.Recordset", "rs"),
            Qi(2, "2", "rs", EvidenceSlim.SOk),
            Rel(3, "3", "rs"),
            Create(4, "4", "DAO.DBEngine.120", "rs"),
            Qi(5, "5", "rs", EvidenceSlim.SOk));
        Capture candReleasedRebind = MakeCapture("c1.a1", true, [@"C:\native\CalcDb.dll"],
            Create(1, "1", "ADODB.Recordset", "rs"),
            Qi(2, "2", "rs", "0x80004002"),
            Rel(3, "3", "rs"),
            Create(4, "4", "DAO.DBEngine.120", "rs"),
            Qi(5, "5", "rs", "0x80004002"));

        ComparisonRecord v1 = CallTraceComparison.Compare("rebind-after-release", "o1.a1", oracleReleasedRebind, "c1.a1", candReleasedRebind, "CalcDb.dll");
        Assert.Equal(ComparisonStatus.Mismatched, v1.Status);
        Assert.Contains("5", v1.FirstDifference!.Path, StringComparison.Ordinal);

        // Case B: direct overwrite of "rs" without prior Release by a non-ADO InvokeEvent also clears ADO status.
        InvokeEvent DaoInvokeBind(int seq, string path) => new()
        {
            Seq = seq,
            ProgramPath = path,
            Target = "eng",
            Member = "OpenDatabase",
            Flags = 1,
            Args = [],
            InvokeHresult = EvidenceSlim.SOk,
            Bind = "rs",
        };
        Capture oracleOverwrite = MakeCapture("o2.a1", false, [@"C:\ace\MSADO15.DLL"],
            Create(1, "1", "DAO.DBEngine.120", "eng"),
            Create(2, "2", "ADODB.Recordset", "rs"),
            DaoInvokeBind(3, "3"),
            Qi(4, "4", "rs", EvidenceSlim.SOk));
        Capture candOverwrite = MakeCapture("c2.a1", true, [@"C:\native\CalcDb.dll"],
            Create(1, "1", "DAO.DBEngine.120", "eng"),
            Create(2, "2", "ADODB.Recordset", "rs"),
            DaoInvokeBind(3, "3"),
            Qi(4, "4", "rs", "0x80004002"));

        ComparisonRecord v2 = CallTraceComparison.Compare("rebind-overwrite", "o2.a1", oracleOverwrite, "c2.a1", candOverwrite, "CalcDb.dll");
        Assert.Equal(ComparisonStatus.Mismatched, v2.Status);
        Assert.Contains("4", v2.FirstDifference!.Path, StringComparison.Ordinal);
    }

    [Fact]
    public void CallTraceComparison_recognizes_ADOX_CLSID_activations_and_EnumEvent_item_propagation()
    {
        static InterfacesEvent Qi(int seq, string path, string target, string marshalHr) => new()
        {
            Seq = seq,
            ProgramPath = path,
            Target = target,
            Results = new Dictionary<string, string>(StringComparer.Ordinal) { [IidIMarshal] = marshalHr, [IidIDispatch] = EvidenceSlim.SOk },
        };

        // 1. ADOX.Catalog CreateEvent + CLSID ActivationEvent (IMarshal refused on candidate) + TypeCreate by CLSID + EnumEvent item binding.
        static ActivationEvent MakeAct(int seq, string path, string route, string cls, string clsid, string iid, string[] steps, string? bind) => new()
        {
            Seq = seq,
            ProgramPath = path,
            Route = route,
            Class = cls,
            Clsid = clsid,
            ClsCtx = route == "typecreate" ? null : 1u,
            Iid = iid,
            Aggregate = false,
            Steps = steps,
            Bind = bind,
        };

        const string adoxCatalogClsid = "{00000602-0000-0010-8000-00AA006D2EA4}";
        const string adoConnClsid = "{00000514-0000-0010-8000-00AA006D2EA4}";

        Capture Build(bool cand)
        {
            string hr = cand ? "0x80004002" : EvidenceSlim.SOk;
            return MakeCapture(cand ? "c.a1" : "o.a1", cand, cand ? [@"C:\native\CalcDb.dll"] : [@"C:\ace\MSADOX.DLL"],
                new CreateEvent
                {
                    Seq = 1,
                    ProgramPath = "1",
                    ProgId = "ADOX.Catalog",
                    Clsid = adoxCatalogClsid,
                    ClsidFromProgIdHresult = EvidenceSlim.SOk,
                    CoCreateInstanceHresult = EvidenceSlim.SOk,
                    Bind = "cat",
                    Registration = new RegistrationView("test"),
                },
                Qi(2, "2", "cat", hr),
                // Direct ADOX.Catalog activation requesting IMarshal (accepted difference)
                MakeAct(3, "3", "cocreate", "ADOX.Catalog", adoxCatalogClsid, IidIMarshal,
                    ["CLSIDFromProgID 0x00000000", "CoCreateInstance " + hr], null),
                // Direct ADODB.Connection activation by CLSID (no "ADODB." prefix!) binding "cn"
                MakeAct(4, "4", "cocreate", adoConnClsid, adoConnClsid, IidIDispatch,
                    ["CoCreateInstance 0x00000000", "QueryInterface(IDispatch) 0x00000000"], "cn"),
                Qi(5, "5", "cn", hr),
                // TypeCreate by ADODB CLSID requesting IMarshal
                MakeAct(6, "6", "typecreate", adoConnClsid, adoConnClsid, IidIMarshal,
                    ["IDispatch.GetTypeInfo 0x00000000", "ITypeInfo.CreateInstance " + hr], null),
                // Enumerate over ADOX collection "cat" binding item "tbl" across body, then implicit release
                new EnumEvent
                {
                    Seq = 7,
                    ProgramPath = "7",
                    Target = "cat",
                    NewEnumHresult = EvidenceSlim.SOk,
                    EnumVariantHresult = EvidenceSlim.SOk,
                    Steps = [],
                },
                new EnumEvent
                {
                    Seq = 8,
                    ProgramPath = "7[0].next",
                    Target = "cat",
                    NewEnumHresult = EvidenceSlim.SOk,
                    Steps = [new EnumStep("Next", EvidenceSlim.SOk) { Fetched = 1, Item = new CapturedValue { Vt = 9, Identity = "u1" } }],
                },
                Qi(9, "7[0].0", "tbl", hr),
                new ReleaseEvent { Seq = 10, ProgramPath = "7[0].release", Target = "tbl", ReturnedCount = 0, Implicit = true });
        }

        ComparisonRecord verdict = CallTraceComparison.Compare("adox-clsid-enum", "o.a1", Build(false), "c.a1", Build(true), "CalcDb.dll");
        Assert.Equal(ComparisonStatus.AcceptedDifference, verdict.Status);
        Assert.Empty(verdict.Differences);
        Assert.True(verdict.Notes.Count >= 5);

        // 2. Nested Enumerate: outer DAO collection explicitly releases early, inner ADO collection has implicit release at 7[0].0[0].release.
        //    Outer must NOT steal inner's binding ("innerItem"), so innerItem remains ADO while outerItem remains DAO!
        Capture BuildNested(bool cand)
        {
            string hr = cand ? "0x80004002" : EvidenceSlim.SOk;
            return MakeCapture(cand ? "cn.a1" : "on.a1", cand, cand ? [@"C:\native\CalcDb.dll"] : [@"C:\ace\ACEDAO.DLL", @"C:\ace\MSADO15.DLL"],
                new CreateEvent { Seq = 1, ProgramPath = "1", ProgId = "DAO.DBEngine.120", ClsidFromProgIdHresult = EvidenceSlim.SOk, CoCreateInstanceHresult = EvidenceSlim.SOk, Bind = "daoCol", Registration = new RegistrationView("test") },
                new CreateEvent { Seq = 2, ProgramPath = "2", ProgId = "ADODB.Connection", ClsidFromProgIdHresult = EvidenceSlim.SOk, CoCreateInstanceHresult = EvidenceSlim.SOk, Bind = "adoCol", Registration = new RegistrationView("test") },
                new EnumEvent { Seq = 3, ProgramPath = "7[0].next", Target = "daoCol", NewEnumHresult = EvidenceSlim.SOk, Steps = [new EnumStep("Next", EvidenceSlim.SOk) { Fetched = 1, Item = new CapturedValue { Vt = 9, Identity = "u1" } }] },
                new ReleaseEvent { Seq = 4, ProgramPath = "7[0].0", Target = "outerItem", ReturnedCount = 0, Implicit = false },
                new EnumEvent { Seq = 5, ProgramPath = "7[0].1[0].next", Target = "adoCol", NewEnumHresult = EvidenceSlim.SOk, Steps = [new EnumStep("Next", EvidenceSlim.SOk) { Fetched = 1, Item = new CapturedValue { Vt = 9, Identity = "u2" } }] },
                Qi(6, "7[0].1[0].0", "innerItem", hr),
                new ReleaseEvent { Seq = 7, ProgramPath = "7[0].1[0].release", Target = "innerItem", ReturnedCount = 0, Implicit = true });
        }
        ComparisonRecord nestedVerdict = CallTraceComparison.Compare("nested-enum", "on.a1", BuildNested(false), "cn.a1", BuildNested(true), "CalcDb.dll");
        Assert.Equal(ComparisonStatus.AcceptedDifference, nestedVerdict.Status);
    }

    // -------------------------------------------------------------------------
    // 2. NativeImageComparison & NativeImageInspector (BUG-CRB-124 + Agile dedup)
    // -------------------------------------------------------------------------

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

    [Fact]
    public void NativeImageComparison_CompareQueries_detects_name_casing_and_flags_mismatches()
    {
        byte[] BuildWithQuery(string queryName, int? overrideFlags = null)
        {
            byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTs), D);
            using var s = new MemorySession(empty);
            SchemaOutcome t = s.Writer().CreateTable(s.Workspace,
                new CreateTableRequest("T", [new NewField("ID", NewFieldType.Long)], SchemaRoute.Sql, [new NewIndex("PK_T", ["ID"], PrimaryKey: true)]),
                FixedTsBits, FixedTsBits);
            Assert.True(t.Succeeded);
            s.Close();

            SchemaOutcome q = s.Writer().CreateQueryDef(s.Workspace,
                new CreateQueryDefRequest(queryName, QueryFamily.Select,
                [
                    new QueryRow(default, 0, 0x00, null, 0, null, null, null, null),
                    new QueryRow(default, 0, 0x05, null, null, null, "T", null, null),
                    new QueryRow(default, 0, 0x06, "T.ID", null, null, null, null, null),
                    new QueryRow(default, 0, 0xFF, null, null, null, null, null, null),
                ]),
                FixedTsBits, FixedTsBits, out _);
            Assert.True(q.Succeeded, q.Refused?.NotWritten ?? q.Accepted.Detail);
            s.Close();

            byte[] img = s.Snapshot();
            if (overrideFlags is { } flags)
            {
                NativeImageReport rep = NativeImageInspector.VerifyStandalone(img, D);
                InspectedTable msysObjects = rep.SystemTables.Single(st => st.Entry.Name == "MSysObjects");
                ColumnDescriptor flagsCol = msysObjects.Definition.Columns.Single(c => c.Name == "Flags");
                int nameIdx = msysObjects.Definition.Columns.ToList().FindIndex(c => c.Name == "Name");
                InspectedRow qRow = msysObjects.Rows.Single(r => r.Values[nameIdx].Kind == NativeKind.Text && r.Values[nameIdx].Text == queryName);
                int pageOff = (int)(qRow.Root.Page * (long)D.PageSize);
                SlotView slot = DataPages.CheckedSlot(img.AsSpan(pageOff, D.PageSize), qRow.Root.Row, D, out _)!.Value;
                BinaryPrimitives.WriteInt32LittleEndian(img.AsSpan(pageOff + slot.Start + D.Row.FixedBase + flagsCol.FixedOffset, 4), flags);
            }
            return img;
        }

        byte[] upper = BuildWithQuery("QSelect");
        byte[] lower = BuildWithQuery("qselect");
        NativeImageVerdict nameCase = NativeImageComparison.Compare(upper, lower, D);
        Assert.Equal(ComparisonStatus.Mismatched, nameCase.Status);
        Assert.Contains(nameCase.Findings, f => f.Code == "SchemaQueryNameMismatch");

        byte[] hiddenFlags = BuildWithQuery("QSelect", overrideFlags: 0x00000008);
        NativeImageVerdict flagsDiff = NativeImageComparison.Compare(upper, hiddenFlags, D);
        Assert.Equal(ComparisonStatus.Mismatched, flagsDiff.Status);
        Assert.Contains(flagsDiff.Findings, f => f.Code == "SchemaQueryFlagsMismatch");

        NativeImageVerdict same = NativeImageComparison.Compare(upper, upper, D);
        Assert.Equal(ComparisonStatus.Matched, same.Status);
    }

    [Fact]
    public void NativeImageComparison_CompareRelationships_canonicalizes_complex_flat_table_GUIDs()
    {
        byte[] BuildWithComplexRelation(Guid flatGuid, int relAttrs = 0)
        {
            byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTs), D);
            using var s = new MemorySession(empty);
            Assert.True(s.Writer().CreateTable(s.Workspace,
                new CreateTableRequest("T", [new NewField("ID", NewFieldType.Long)], SchemaRoute.Dao, [new NewIndex("PK_T", ["ID"], PrimaryKey: true)]),
                FixedTsBits, FixedTsBits).Succeeded);
            s.Close();
            Assert.True(s.Writer().AddField(s.Workspace,
                new AddFieldRequest("T", new NewField("Tags", NewFieldType.ComplexText, Size: 255), SchemaRoute.Dao, ComplexFlatGuid: flatGuid),
                FixedTsBits).Succeeded);
            s.Close();

            // Insert a system/internal relationship row in MSysRelationships referencing the hidden f_<32hex>_Tags table.
            CatalogSnapshot cat = CatalogBootstrap.Open(s.Cache, D, s.Pages, out _, readProperties: true)!;
            CatalogEntry flatEntry = cat.Entries.Single(e => e.Name.StartsWith("f_", StringComparison.Ordinal));
            string relName = $"Rel_{flatEntry.Name}";
            InsertRow(s, "MSysRelationships", new Dictionary<string, NativeValue>(StringComparer.OrdinalIgnoreCase)
            {
                ["szRelationship"] = new NativeValue(NativeKind.Text) { Text = relName },
                ["szObject"] = new NativeValue(NativeKind.Text) { Text = flatEntry.Name },
                ["szColumn"] = new NativeValue(NativeKind.Text) { Text = "_Tags" },
                ["szReferencedObject"] = new NativeValue(NativeKind.Text) { Text = "T" },
                ["szReferencedColumn"] = new NativeValue(NativeKind.Text) { Text = "Tags" },
                ["grbit"] = new NativeValue(NativeKind.Long) { Integer = relAttrs, Bits = unchecked((uint)relAttrs) },
                ["icolumn"] = new NativeValue(NativeKind.Long) { Integer = 0 },
                ["ccolumn"] = new NativeValue(NativeKind.Long) { Integer = 1 },
            });
            s.Close();
            return s.Snapshot();
        }

        byte[] left = BuildWithComplexRelation(Guid.Parse("11111111-2222-3333-4444-555555555555"));
        byte[] right = BuildWithComplexRelation(Guid.Parse("AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE"));

        NativeImageVerdict matched = NativeImageComparison.Compare(left, right, D);
        Assert.True(matched.Status == ComparisonStatus.Matched, string.Join("; ", matched.Findings.Select(f => $"{f.Code}@{f.Path}: {f.Message}")));

        byte[] wrongAttrs = BuildWithComplexRelation(Guid.Parse("AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE"), relAttrs: 2);
        NativeImageVerdict mismatched = NativeImageComparison.Compare(left, wrongAttrs, D);
        Assert.Equal(ComparisonStatus.Mismatched, mismatched.Status);
        Assert.Contains(mismatched.Findings, f => f.Code == "SchemaRelationMismatch");
    }

    [Fact]
    public void NativeImageComparison_complex_logical_rows_normalize_ComplexID_and_surrogate_PK_while_catching_swaps_and_orphans()
    {
        // Sealed ACE 16 artifact with complex multi-value table T + f_01FC41F822EC46FBB2AA258B0BE6F2F9_Tags (evidence/r-q2-ado-misc/create-cx, 7391ca9d)
        byte[] cxOracle = LoadArtifactBySha("7391ca9d00849fadfc817b9cada3e6bbac51f544df98522eba5fa5e4ec447bf1");
        NativeImageReport report = NativeImageInspector.VerifyStandalone(cxOracle, D);
        Assert.True(report.IsValid, string.Join("; ", report.Findings.Select(f => $"{f.Code}@{f.Path}: {f.Message}")));

        // 1. Renumbering ComplexID (parent T.Tags + flat _Tags) AND surrogate PK (T_Tags) in a copy with matching ComplexAutoNumber must STILL MATCH!
        byte[] renumbered = BuildComplexDataCopy(
            parentRows: [(1, 2), (2, 1)],
            flatRows: [(2, 101, "alpha"), (2, 102, "beta"), (1, 103, "gamma")],
            Guid.Parse("AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE"));
        byte[] baseline = BuildComplexDataCopy(
            parentRows: [(1, 1), (2, 2)],
            flatRows: [(1, 1, "alpha"), (1, 2, "beta"), (2, 3, "gamma")],
            Guid.Parse("11111111-2222-3333-4444-555555555555"));

        NativeImageVerdict renumberedVerdict = NativeImageComparison.Compare(baseline, renumbered, D);
        Assert.True(renumberedVerdict.Status == ComparisonStatus.Matched,
            string.Join("; ", renumberedVerdict.Findings.Select(f => $"{f.Code}@{f.Path}: {f.Message}")));

        // 2. Swapping multi-value sets between parent rows (same flat payloads overall, wrong parent ownership!) MUST FAIL!
        byte[] swapped = BuildComplexDataCopy(
            parentRows: [(1, 2), (2, 1)],
            flatRows: [(2, 101, "gamma"), (1, 102, "alpha"), (1, 103, "beta")],
            Guid.Parse("AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE"));
        NativeImageVerdict swappedVerdict = NativeImageComparison.Compare(baseline, swapped, D);
        Assert.Equal(ComparisonStatus.Mismatched, swappedVerdict.Status);
        Assert.Contains(swappedVerdict.Findings, f => f.View == StructuralView.LogicalRows && f.Path == "table[T].rows");

        // 3. Adding an orphan flat row (ComplexID=999 unreferenced by parent T) MUST FAIL with ComplexOrphanFlatRow!
        byte[] withOrphan = BuildComplexDataCopy(
            parentRows: [(1, 2), (2, 1)],
            flatRows: [(2, 101, "alpha"), (2, 102, "beta"), (1, 103, "gamma"), (999, 104, "orphan")],
            Guid.Parse("AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE"));
        NativeImageVerdict orphanVerdict = NativeImageComparison.Compare(baseline, withOrphan, D);
        Assert.Equal(ComparisonStatus.Mismatched, orphanVerdict.Status);
        Assert.Contains(orphanVerdict.Findings, f => f.View == StructuralView.LogicalRows && f.Code == "ComplexOrphanFlatRow");

        // 4. Sealed ACE 16 r-cplx-rebuild/create-cx-types artifact stays valid & Matched.
        byte[] cxTypes = LoadArtifactBySha("8c339477e43749d38aab9cac9837171ce904fc5fbeb485e98944154edfa13053");
        NativeImageVerdict cxTypesSelf = NativeImageComparison.Compare(cxTypes, cxTypes, D);
        Assert.Equal(ComparisonStatus.Matched, cxTypesSelf.Status);

        // 5. Wave 145 Track 2 (evidence/r-q80-ready-gate/compact-complex-all-deleted-rows-accdb d1d4396056.a1):
        //    ACE 16's unfiltered DELETE FROM TAllDel leaves 3 orphan rows in f_*_TAllDel_Tags before and after
        //    CompactDatabase. Symmetric matching orphans produce 0 findings, while oracle-only or mismatched orphans
        //    (different ComplexID or payload) still fail ComplexOrphanFlatRow.
        string q80Path = Path.Combine(
            FindRepoRoot(),
            "evidence",
            "r-q80-ready-gate",
            "compact-complex-all-deleted-rows-accdb",
            "r-q80-ready-gate.compact-complex-all-deleted-rows-accdb.d1d4396056.a1.json");
        EvidenceRecord q80Rec = EvidenceJson.Read<EvidenceRecord>(q80Path);
        HandleEvent[] q80Reads = [.. q80Rec.Capture!.Events.OfType<HandleEvent>().Where(static e => e.Op == "read" && e.Bytes is { Length: > 0 })];
        Assert.Equal(2, q80Reads.Length);
        byte[] aceBeforeCompact = Convert.FromHexString(q80Reads[0].Bytes!);
        byte[] aceAfterCompact = Convert.FromHexString(q80Reads[1].Bytes!);

        NativeImageVerdict selfBefore = NativeImageComparison.Compare(aceBeforeCompact, aceBeforeCompact, D);
        Assert.True(selfBefore.Status == ComparisonStatus.Matched && selfBefore.Findings.Count == 0,
            string.Join("; ", selfBefore.Findings.Select(f => $"{f.Code}@{f.Path}: {f.Message}")));
        NativeImageVerdict selfAfter = NativeImageComparison.Compare(aceAfterCompact, aceAfterCompact, D);
        Assert.True(selfAfter.Status == ComparisonStatus.Matched && selfAfter.Findings.Count == 0,
            string.Join("; ", selfAfter.Findings.Select(f => $"{f.Code}@{f.Path}: {f.Message}")));

        // Oracle-only orphan (oracle has orphan 999, candidate does not) MUST still fail ComplexOrphanFlatRow!
        NativeImageVerdict oracleOnlyOrphan = NativeImageComparison.Compare(withOrphan, baseline, D);
        Assert.Equal(ComparisonStatus.Mismatched, oracleOnlyOrphan.Status);
        Assert.Contains(oracleOnlyOrphan.Findings, f => f.View == StructuralView.LogicalRows && f.Code == "ComplexOrphanFlatRow");

        // Mismatched orphan payload (both have orphan ComplexID=999, different payload) MUST fail ComplexOrphanFlatRow!
        byte[] withDifferentOrphan = BuildComplexDataCopy(
            parentRows: [(1, 2), (2, 1)],
            flatRows: [(2, 101, "alpha"), (2, 102, "beta"), (1, 103, "gamma"), (999, 104, "other-orphan")],
            Guid.Parse("AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE"));
        NativeImageVerdict mismatchedOrphan = NativeImageComparison.Compare(withOrphan, withDifferentOrphan, D);
        Assert.Equal(ComparisonStatus.Mismatched, mismatchedOrphan.Status);
        Assert.Contains(mismatchedOrphan.Findings, f => f.View == StructuralView.LogicalRows && f.Code == "ComplexOrphanFlatRow");
    }

    private static void InsertRow(MemorySession s, string tableName, Dictionary<string, NativeValue> byName)
    {
        CatalogSnapshot cat = CatalogBootstrap.Open(s.Cache, D, s.Pages, out _, readProperties: true)!;
        CatalogEntry entry = cat.Entries.Single(e => string.Equals(e.Name, tableName, StringComparison.OrdinalIgnoreCase));
        TableDefSegmentView view = TableDefSegmentView.Open((uint)entry.Id, pg =>
        {
            using PagePin? p = s.Cache.Pin(pg).Pin;
            return p?.Bytes.ToArray();
        }, D, (int)s.Pages, out _)!;
        TableDefinition def = TableDefDecoder.Decode(view, (uint)entry.Id, D, out _)!;
        var blobSource = new PageSource(s.Cache, overlay: null);
        PropertyBlob? props = entry.Properties is { Length: > 0 } raw ? PropertyBlob.Read(raw, out _) : null;
        using MutationSemantics sem = MutationSemantics.Compile(entry.Name, def, props, NoRules.Instance, D.IndexDescriptor);
        var ctx = new TableEditContext(sem, new StoredUniqueProbe(s.Cache, D, def, s.Pages), 1033, hasRelationships: false, new TableFootprints(s.Cache, D, def, s.Pages));
        using TableCursor cursor = TableCursor.Open(blobSource, D, def, s.Pages, 0, out _)!;
        using var frame = new EditFrame(ctx, cursor, s.Workspace);
        Assert.True(frame.AddNew().Succeeded);
        foreach ((string colName, NativeValue val) in byName)
        {
            ColumnDescriptor col = def.Columns.Single(c => string.Equals(c.Name, colName, StringComparison.OrdinalIgnoreCase));
            EditOutcome assign = frame.AssignNative(col, val);
            Assert.True(assign.Succeeded, assign.Detail);
        }
        UpdateOutcome upd = frame.Update();
        Assert.True(upd.Succeeded, upd.Detail);
    }

    private static byte[] BuildComplexDataCopy(
        (int Id, int ComplexId)[] parentRows,
        (int ComplexId, int FlatPk, string Value)[] flatRows,
        Guid flatGuid)
    {
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTs), D);
        using var s = new MemorySession(empty);
        Assert.True(s.Writer().CreateTable(s.Workspace,
            new CreateTableRequest("T", [new NewField("ID", NewFieldType.Long)], SchemaRoute.Dao, [new NewIndex("PK_T", ["ID"], PrimaryKey: true)]),
            FixedTsBits, FixedTsBits).Succeeded);
        s.Close();
        Assert.True(s.Writer().AddField(s.Workspace,
            new AddFieldRequest("T", new NewField("Tags", NewFieldType.ComplexText, Size: 255), SchemaRoute.Dao, ComplexFlatGuid: flatGuid),
            FixedTsBits).Succeeded);
        s.Close();

        CatalogSnapshot cat = CatalogBootstrap.Open(s.Cache, D, s.Pages, out _, readProperties: true)!;
        CatalogEntry flatEntry = cat.Entries.Single(e => e.Name.StartsWith("f_", StringComparison.Ordinal));
        TableDefSegmentView fView = TableDefSegmentView.Open((uint)flatEntry.Id, pg =>
        {
            using PagePin? p = s.Cache.Pin(pg).Pin;
            return p?.Bytes.ToArray();
        }, D, (int)s.Pages, out _)!;
        TableDefinition fDef = TableDefDecoder.Decode(fView, (uint)flatEntry.Id, D, out _)!;
        string idColName = fDef.Columns.Single(c => (c.ExtendedFlags & 0x08) != 0).Name;
        string fkColName = fDef.Columns.Single(c => (c.ExtendedFlags & 0x04) != 0).Name;

        foreach ((int id, int cid) in parentRows)
        {
            InsertRow(s, "T", new Dictionary<string, NativeValue>(StringComparer.OrdinalIgnoreCase)
            {
                ["ID"] = new NativeValue(NativeKind.Long) { Integer = id, Bits = unchecked((uint)id) },
                ["Tags"] = new NativeValue(NativeKind.Long) { Integer = cid, Bits = unchecked((uint)cid) },
            });
            s.Close();
        }
        foreach ((int cid, int fk, string val) in flatRows)
        {
            InsertRow(s, flatEntry.Name, new Dictionary<string, NativeValue>(StringComparer.OrdinalIgnoreCase)
            {
                [idColName] = new NativeValue(NativeKind.Long) { Integer = cid, Bits = unchecked((uint)cid) },
                [fkColName] = new NativeValue(NativeKind.Long) { Integer = fk, Bits = unchecked((uint)fk) },
                ["Value"] = new NativeValue(NativeKind.Text) { Text = val },
            });
            s.Close();
        }
        return s.Snapshot();
    }

    [Fact]
    public void NativeImageInspector_Agile_SID_keystream_uses_DatabaseHeaderEncoder_and_matches_plain_security_descriptors()
    {
        byte[] plain = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTs), D);
        byte[] encrypted = NewDatabaseSynthesizer.SynthesizeImage(
            NewDatabaseRequest.AccdbGeneral(FixedTs) with { Password = "pw125" },
            D);

        NativeImageVerdict verdict = NativeImageComparison.Compare(
            plain,
            encrypted,
            D,
            options: new NativeImageInspectionOptions(Passwords: ["pw125"]));
        Assert.True(verdict.Status == ComparisonStatus.Matched, string.Join("; ", verdict.Findings.Select(f => $"{f.Code}@{f.Path}: {f.Message}")));
        Assert.NotNull(verdict.OracleReport!.SidKeystream);
        Assert.NotNull(verdict.CandidateReport!.SidKeystream);
        Assert.False(verdict.OracleReport.SidKeystream!.AsSpan().SequenceEqual(verdict.CandidateReport.SidKeystream));
    }

    // -------------------------------------------------------------------------
    // 3. ShowPages: multi-file --diff input & reverse-chronological Covering
    // -------------------------------------------------------------------------

    [Fact]
    public void ShowPages_attributes_multi_file_RelativePath_in_diff_input_and_Covering_prefers_latest_read()
    {
        byte[] fileA = Enumerable.Repeat((byte)0x10, 4096).ToArray();
        byte[] fileB = Enumerable.Repeat((byte)0x20, 4096).ToArray();
        byte[] modA = (byte[])fileA.Clone();
        modA[7] = 0x11;
        byte[] modB = (byte[])fileB.Clone();
        modB[9] = 0x22;

        string shaA = Hashing.Sha256Hex(fileA);
        string shaB = Hashing.Sha256Hex(fileB);
        string pathA = Path.Combine(_root, "a.accdb");
        string pathB = Path.Combine(_root, "b.accdb");
        File.WriteAllBytes(pathA, fileA);
        File.WriteAllBytes(pathB, fileB);

        var question = new Question
        {
            Probe = "test/multi-input",
            BookRefs = ["II-15"],
            Description = "two inputs without main role",
            CallerSurface = "native-idispatch/x64",
            InvokeLcid = 0x0409,
            ObservationRecipe = [],
            Inputs =
            [
                new FixtureInput("left", "a.accdb", shaA, fileA.Length),
                new FixtureInput("right", "b.accdb", shaB, fileB.Length),
            ],
            Program = [],
        };

        // Point "p1" reads page 0 twice on h1 (stale 0xAA, then updated 0xBB, then partial patch at offset 5 -> 0xCC).
        byte[] stale = Enumerable.Repeat((byte)0xAA, 4096).ToArray();
        byte[] fresher = Enumerable.Repeat((byte)0xBB, 4096).ToArray();
        byte[] patch = [0xCC];
        byte[] p2Expected = (byte[])fresher.Clone();
        p2Expected[5] = 0xCC;
        p2Expected[12] = 0xDD;

        var capture = new Capture
        {
            AttemptId = "sp125.a1",
            WorkerGeneration = 1,
            QuestionKey = question.Key(),
            Environment = MakeEnv(@"C:\runs\sp125"),
            Events =
            [
                new FilesEvent { Seq = 1, ProgramPath = "0", Label = "after-a", Files = [] },
                new HandleEvent { Seq = 2, ProgramPath = "1", Op = "open", Handle = "ha", RelativePath = "inputs/a.accdb", Success = true, AtUtc = DateTimeOffset.UnixEpoch },
                new HandleEvent { Seq = 3, ProgramPath = "2", Op = "read", Handle = "ha", RelativePath = "inputs/a.accdb", Offset = 0, BytesRead = 4096, Bytes = Convert.ToHexStringLower(modA), BytesSha256 = Hashing.Sha256Hex(modA), Success = true, AtUtc = DateTimeOffset.UnixEpoch },
                new HandleEvent { Seq = 4, ProgramPath = "3", Op = "close", Handle = "ha", RelativePath = "inputs/a.accdb", Success = true, AtUtc = DateTimeOffset.UnixEpoch },
                new FilesEvent { Seq = 5, ProgramPath = "4", Label = "after-b", Files = [] },
                new HandleEvent { Seq = 6, ProgramPath = "5", Op = "open", Handle = "hb", RelativePath = "inputs/b.accdb", Success = true, AtUtc = DateTimeOffset.UnixEpoch },
                new HandleEvent { Seq = 7, ProgramPath = "6", Op = "read", Handle = "hb", RelativePath = "inputs/b.accdb", Offset = 0, BytesRead = 4096, Bytes = Convert.ToHexStringLower(modB), BytesSha256 = Hashing.Sha256Hex(modB), Success = true, AtUtc = DateTimeOffset.UnixEpoch },
                new HandleEvent { Seq = 8, ProgramPath = "7", Op = "close", Handle = "hb", RelativePath = "inputs/b.accdb", Success = true, AtUtc = DateTimeOffset.UnixEpoch },
                new FilesEvent { Seq = 9, ProgramPath = "8", Label = "p1", Files = [] },
                new HandleEvent { Seq = 10, ProgramPath = "9", Op = "open", Handle = "h1", RelativePath = "inputs/a.accdb", Success = true, AtUtc = DateTimeOffset.UnixEpoch },
                new HandleEvent { Seq = 11, ProgramPath = "10", Op = "read", Handle = "h1", RelativePath = "inputs/a.accdb", Offset = 0, BytesRead = 4096, Bytes = Convert.ToHexStringLower(stale), BytesSha256 = Hashing.Sha256Hex(stale), Success = true, AtUtc = DateTimeOffset.UnixEpoch },
                new HandleEvent { Seq = 12, ProgramPath = "11", Op = "read", Handle = "h1", RelativePath = "inputs/a.accdb", Offset = 0, BytesRead = 4096, Bytes = Convert.ToHexStringLower(fresher), BytesSha256 = Hashing.Sha256Hex(fresher), Success = true, AtUtc = DateTimeOffset.UnixEpoch },
                new HandleEvent { Seq = 13, ProgramPath = "12", Op = "read", Handle = "h1", RelativePath = "inputs/a.accdb", Offset = 5, BytesRead = 1, Bytes = Convert.ToHexStringLower(patch), BytesSha256 = Hashing.Sha256Hex(patch), Success = true, AtUtc = DateTimeOffset.UnixEpoch },
                new HandleEvent { Seq = 14, ProgramPath = "13", Op = "close", Handle = "h1", RelativePath = "inputs/a.accdb", Success = true, AtUtc = DateTimeOffset.UnixEpoch },
                new FilesEvent { Seq = 15, ProgramPath = "14", Label = "p2", Files = [] },
                new HandleEvent { Seq = 16, ProgramPath = "15", Op = "open", Handle = "h2", RelativePath = "inputs/a.accdb", Success = true, AtUtc = DateTimeOffset.UnixEpoch },
                new HandleEvent { Seq = 17, ProgramPath = "16", Op = "read", Handle = "h2", RelativePath = "inputs/a.accdb", Offset = 0, BytesRead = 4096, Bytes = Convert.ToHexStringLower(p2Expected), BytesSha256 = Hashing.Sha256Hex(p2Expected), Success = true, AtUtc = DateTimeOffset.UnixEpoch },
                new HandleEvent { Seq = 18, ProgramPath = "17", Op = "close", Handle = "h2", RelativePath = "inputs/a.accdb", Success = true, AtUtc = DateTimeOffset.UnixEpoch },
            ],
            Artifacts = [],
            Execution = Execution.ReturnedSuccess,
            CaptureErrors = [],
        };

        string? Locate(string sha) => sha == shaA ? pathA : sha == shaB ? pathB : null;

        // 1. Multi-file --diff input matches inputs/a.accdb and inputs/b.accdb individually without needing role="main".
        string inputDiff = ShowPages.Render(capture, question, new PagesRequest(new HashSet<long> { 0 }, "input"), Locate);
        Assert.Contains("== after-a against input: 1 bytes differ", inputDiff, StringComparison.Ordinal);
        Assert.Contains("page 0 offset 7: 10 -> 11", inputDiff, StringComparison.Ordinal);
        Assert.Contains("== after-b against input: 1 bytes differ", inputDiff, StringComparison.Ordinal);
        Assert.Contains("page 0 offset 9: 20 -> 22", inputDiff, StringComparison.Ordinal);

        // 2. --diff p1 must use the latest reads (fresher 0xBB + patch 0xCC at offset 5), so ONLY offset 12 (bb -> dd) differs!
        string pointDiff = ShowPages.Render(capture, question, new PagesRequest(new HashSet<long> { 0 }, "p1"), Locate);
        Assert.Contains("== p2 against p1: 1 bytes differ", pointDiff, StringComparison.Ordinal);
        Assert.Contains("page 0 offset 12: bb -> dd", pointDiff, StringComparison.Ordinal);
        Assert.DoesNotContain("aa ->", pointDiff, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // 4. CompareStops: pruned prefix, purged capture fallback, create/activation
    // -------------------------------------------------------------------------

    [Fact]
    public void CompareStops_handles_pruned_prefix_purged_file_diffs_and_classifies_create_and_activation()
    {
        var store = new JobStore(Path.Combine(_root, "stops-store"));
        DateTimeOffset runAt = new(2026, 12, 17, 10, 0, 0, TimeSpan.Zero);

        static string StageAttempt(JobStore s, string caseId, string sha, DateTimeOffset prepared, string eventsJson, int gen)
        {
            string token = $"{caseId.Replace('/', '.')}.0123456789.calcdb";
            string aid = $"{token}.a{gen}";
            string jobPath = Path.Combine(s.Root, "jobs", token + ".json");
            List<string> attempts = File.Exists(jobPath) ? CompareStops.ReadJobAttempts(jobPath) : [];
            attempts.Add(aid);
            File.WriteAllText(jobPath,
                $$"""{"schema":"calcdb.job/1","token":"{{token}}","questionKey":"qk1-01234567890000000000000000000000000000000000000000000000000000","requestedEnvironment":"windows-x64-calcdb-local","acceptedUtc":"{{prepared:O}}","state":"complete","attempts":[{{string.Join(",", attempts.Select(a => $"\"{a}\""))}}]}""");
            string dir = s.AttemptDirectory(aid);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "attempt.json"),
                $$$"""{"schema":"calcdb.attempt/1","attemptId":"{{{aid}}}","token":"{{{token}}}","questionKey":"qk1-01234567890000000000000000000000000000000000000000000000000000","workerGeneration":{{{gen}}},"toolingRevision":"t","bookRevision":"b","preparedUtc":"{{{prepared:O}}}","implementation":{"name":"calcdb","deploymentDirectory":"C:\\n","moduleSha256":"{{{sha}}}"}}""");
            File.WriteAllText(Path.Combine(dir, "capture.json"),
                $$"""{"schema":"calcdb.capture/1","attemptId":"{{aid}}","workerGeneration":{{gen}},"questionKey":"qk1-01234567890000000000000000000000000000000000000000000000000000","environment":{},"events":[{{eventsJson}}],"artifacts":[],"execution":"ReturnedFailure","captureErrors":[]}""");
            return aid;
        }

        // 1. Pruned prefix [0..3] all deleted, index 4 (a5) is live and < cutoff, [5..8] are >= cutoff.
        const string otherSha = "0000000000000000000000000000000000000000000000000000000000000001";
        for (int g = 1; g <= 9; g++)
        {
            DateTimeOffset ts = g <= 5 ? runAt.AddMinutes(-(10 - g)) : runAt.AddMinutes(g);
            string aid = StageAttempt(store, "f-prune/q1", g == 5 ? ModuleSha : otherSha, ts, "", g);
            if (g <= 4)
            {
                File.Delete(Path.Combine(store.AttemptDirectory(aid), "attempt.json"));
            }
        }
        Dictionary<string, List<string>> jobs = CompareStops.IndexCalcDbJobs(store.Root);
        var bsRun = new CompareSet.Run("pruned", CallTraceComparison.Rule.Key, ModuleSha, "src", runAt, []);
        string? found = CompareStops.FindCandidateAttempt(store, bsRun, "f-prune/q1", jobs);
        Assert.NotNull(found);
        Assert.EndsWith(".a5", found, StringComparison.Ordinal);

        // 2. Stage create & ActivationEvent captures.
        StageAttempt(store, "f-act/create-adox", ModuleSha, runAt.AddSeconds(-5),
            """{"event":"create","programPath":"1","progId":"ADOX.Catalog","clsidFromProgIdHresult":"0x00000000","coCreateInstanceHresult":"0x80040154"}""", 1);
        StageAttempt(store, "f-act/act-conn", ModuleSha, runAt.AddSeconds(-4),
            """{"event":"activation","programPath":"2","route":"cocreate","class":"ADODB.Connection","iid":"{00000003-0000-0000-C000-000000000046}","steps":["CLSIDFromProgID 0x00000000","CoCreateInstance 0x80004002"]}""", 1);

        var run = new CompareSet.Run("w125-stops", CallTraceComparison.StructuralRule.Key, ModuleSha, "src", runAt,
        [
            // Purged attempt: files diff must classify directly without capture.json!
            new("f-purged", "f-purged/file-plain", nameof(ComparisonStatus.Mismatched), 1, "files", "3 $.files[0].sha256 [files]: expected \"aaa\" actual \"bbb\""),
            new("f-purged", "f-purged/file-fault", nameof(ComparisonStatus.Mismatched), 1, "files", "3 $.files[0].sha256 [files]: expected \"oracle bytes not retained; aaa\" actual \"candidate-structural-fault: HeaderBad at page 0; bbb\""),
            new("f-purged", "f-purged/tsv-notmodelled", nameof(ComparisonStatus.Mismatched), 1, "NotModelled.SomeFeature", "4 $.invokeHresult [call]: expected \"0x00000000\" actual \"0x80020009\""),
            new("f-purged", "f-purged/call-purged", nameof(ComparisonStatus.Mismatched), 1, "OpenRecordset", "4 $.invokeHresult [call]: expected \"0x00000000\" actual \"0x80020009\""),
            // Create & ActivationEvent classified by ProgId/Class & HRESULT!
            new("f-act", "f-act/create-adox", nameof(ComparisonStatus.Mismatched), 1, "create", "1 $.coCreateInstanceHresult [create]: expected \"0x00000000\" actual \"0x80040154\""),
            new("f-act", "f-act/act-conn", nameof(ComparisonStatus.Mismatched), 1, "activation", "2 $.steps[1] [ActivationEvent]: expected \"CoCreateInstance 0x00000000\" actual \"CoCreateInstance 0x80004002\""),
            new("f-act", "f-act/missing-peer", nameof(ComparisonStatus.Mismatched), 1, "participant", "b:capture [participant]: expected capture.b.json actual (missing)"),
        ]);

        CompareStops.Report report = CompareStops.Analyze(store, run);
        Dictionary<string, CompareStops.QuestionStop> byCase = report.Stops.ToDictionary(s => s.CaseId, StringComparer.Ordinal);

        Assert.Equal(CompareStops.FileDiffStop, byCase["f-purged/file-plain"].Stop);
        Assert.Equal(CompareStops.FileDiffStructuralFaultStop, byCase["f-purged/file-fault"].Stop);
        Assert.Equal("NotModelled.SomeFeature", byCase["f-purged/tsv-notmodelled"].Stop);
        Assert.Equal(CompareStops.AttemptMissingStop, byCase["f-purged/call-purged"].Stop);
        Assert.Equal("OpenRecordset", byCase["f-purged/call-purged"].Detail);

        Assert.Equal("(create:ADOX.Catalog:0x80040154)", byCase["f-act/create-adox"].Stop);
        Assert.Equal("ADOX.Catalog 0x80040154", byCase["f-act/create-adox"].Detail);
        Assert.Equal("(activation:ADODB.Connection:0x80004002)", byCase["f-act/act-conn"].Stop);
        Assert.Equal("ADODB.Connection CoCreateInstance 0x80004002", byCase["f-act/act-conn"].Detail);
        Assert.Equal(CompareStops.ParticipantStop, byCase["f-act/missing-peer"].Stop);
    }
}
