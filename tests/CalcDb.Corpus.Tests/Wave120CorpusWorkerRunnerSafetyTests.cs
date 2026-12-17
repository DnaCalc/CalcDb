using System.Buffers.Binary;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using CalcDb.Corpus;
using CalcDb.Evidence;
using CalcDb.Oracle.Runner;

namespace CalcDb.Corpus.Tests;

/// <summary>
/// Wave 120 corpus, oracle worker, and oracle runner safety tests (W-01/corpus-comparison, II-15 §§8, 12–14, 23,
/// R-ORACLE-1, R-TEST-1, T-INT-35):
/// <list type="bullet">
/// <item><see cref="FixtureManifest.FixtureId"/> and <see cref="RowComparer.EncodeExactRow"/> / <see cref="RowComparer.CompareMultiset"/> exact UTF-16LE code-unit encoding preserving unpaired surrogates.</item>
/// <item><c>TypeDescriber</c> bounded <c>stackalloc</c> heap fallback, null-BSTR handling and leak-free cleanup, and null inner <c>TYPEDESC</c> guards.</item>
/// <item>Cross-rule <c>calls.structural</c> artifact preservation when a subsequent <c>calls.trace</c> run reuses a sealed candidate attempt.</item>
/// <item><see cref="Program.AskCommand"/> / <see cref="Program.ResolveRequiredInputPaths"/> / <see cref="Program.ReadInputBytes"/> input resolution (<c>--repo</c> <see cref="ArtifactStore"/> fallback), fail-fast on missing hashes, and SHA-256 verification.</item>
/// </list>
/// </summary>
public sealed class Wave120CorpusWorkerRunnerSafetyTests : IDisposable
{
    private const string ModuleSha = "aaaa1111bbbb2222cccc3333dddd4444eeee5555ffff66660000111122223333";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "calcdb-w120-corpus-" + Guid.NewGuid().ToString("N"));
    private static Assembly? s_workerAssembly;

    public Wave120CorpusWorkerRunnerSafetyTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (!Directory.Exists(_root))
        {
            return;
        }
        try
        {
            foreach (string file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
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

    private static string ReferenceValidFixtureId(FixtureManifest manifest)
    {
        static void WriteInt64(IncrementalHash h, long v)
        {
            Span<byte> b = stackalloc byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(b, v);
            h.AppendData(b);
        }
        static void WriteField(IncrementalHash h, string text)
        {
            byte[] bytes = Encoding.Unicode.GetBytes(text);
            WriteInt64(h, bytes.Length);
            h.AppendData(bytes);
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        WriteField(hash, FixtureManifest.Schema);
        WriteInt64(hash, manifest.Files.Count);
        foreach (FixtureFile f in manifest.Files)
        {
            WriteField(hash, f.Role);
            WriteField(hash, f.LogicalName);
            WriteInt64(hash, f.Length);
            WriteField(hash, f.Sha256);
            WriteField(hash, f.Kind);
        }
        WriteInt64(hash, manifest.AbsentPaths.Count);
        foreach (string p in manifest.AbsentPaths)
        {
            WriteField(hash, p);
        }
        WriteInt64(hash, manifest.ExternalDependencies.Count);
        foreach (string d in manifest.ExternalDependencies)
        {
            WriteField(hash, d);
        }
        return "fx1-" + Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    [Fact]
    public void FixtureManifest_FixtureId_preserves_valid_digests_and_distinguishes_unpaired_surrogates()
    {
        // 1. Valid UTF-16 strings (ASCII, BMP non-ASCII, valid surrogate pair, empty) match legacy Encoding.Unicode digest byte-for-byte.
        var valid = new FixtureManifest
        {
            Files =
            [
                new FixtureFile("main", "caf\u00E9-\u20AC-\U0001D11E.accdb", 4096, new string('a', 64), "accdb"),
                new FixtureFile("empty", "", 0, new string('b', 64), "bin"),
            ],
            AbsentPaths = ["lock-\u00E4.laccdb"],
            ExternalDependencies = ["dep-\U0001F600"],
        };
        Assert.Equal(ReferenceValidFixtureId(valid), valid.FixtureId());

        // 2. Distinct unpaired surrogates and U+FFFD must produce distinct FixtureIds (never silently collapsed to U+FFFD).
        var highD800 = new FixtureManifest { Files = [new FixtureFile("main", "a\uD800b.accdb", 4096, new string('c', 64), "accdb")] };
        var highD801 = new FixtureManifest { Files = [new FixtureFile("main", "a\uD801b.accdb", 4096, new string('c', 64), "accdb")] };
        var lowDFFF = new FixtureManifest { Files = [new FixtureFile("main", "a\uDFFFb.accdb", 4096, new string('c', 64), "accdb")] };
        var replacement = new FixtureManifest { Files = [new FixtureFile("main", "a\uFFFDb.accdb", 4096, new string('c', 64), "accdb")] };

        string[] ids = [highD800.FixtureId(), highD801.FixtureId(), lowDFFF.FixtureId(), replacement.FixtureId()];
        Assert.Equal(4, ids.Distinct(StringComparer.Ordinal).Count());

        // Also distinct in AbsentPaths and ExternalDependencies.
        var absA = new FixtureManifest { Files = [], AbsentPaths = ["\uD800"] };
        var absB = new FixtureManifest { Files = [], AbsentPaths = ["\uD801"] };
        Assert.NotEqual(absA.FixtureId(), absB.FixtureId());

        var depA = new FixtureManifest { Files = [], ExternalDependencies = ["\uDC00"] };
        var depB = new FixtureManifest { Files = [], ExternalDependencies = ["\uDC01"] };
        Assert.NotEqual(depA.FixtureId(), depB.FixtureId());
    }

    [Fact]
    public void RowComparer_EncodeExactRow_and_CompareMultiset_preserve_exact_Utf16Le_code_units()
    {
        // Valid UTF-16 strings remain compatible with UTF-16LE encoding (ASCII, BMP, valid surrogate pair).
        CapturedValue validVal = new() { Vt = 8, Bytes = "caf\u00E9-\u20AC-\U0001D11E", ByteLength = 16 };
        byte[] encodedValid = RowComparer.EncodeExactRow([validVal]);
        byte[] validUtf16Le = Encoding.Unicode.GetBytes(validVal.Bytes!);
        Assert.True(encodedValid.AsSpan().IndexOf(validUtf16Le) >= 0);

        // Unpaired surrogates must encode to their exact 16-bit LE code units rather than U+FFFD (0xFD 0xFF).
        CapturedValue surD800 = new() { Vt = 8, Bytes = "x\uD800y", ByteLength = 6 };
        CapturedValue surD801 = new() { Vt = 8, Bytes = "x\uD801y", ByteLength = 6 };
        CapturedValue surFFFD = new() { Vt = 8, Bytes = "x\uFFFDy", ByteLength = 6 };

        byte[] eD800 = RowComparer.EncodeExactRow([surD800]);
        byte[] eD801 = RowComparer.EncodeExactRow([surD801]);
        byte[] eFFFD = RowComparer.EncodeExactRow([surFFFD]);

        Assert.NotEqual(eD800, eD801);
        Assert.NotEqual(eD800, eFFFD);
        Assert.NotEqual(eD801, eFFFD);

        // Exact UTF-16LE bytes for "x\uD800y": 78 00 00 D8 79 00.
        Assert.True(eD800.AsSpan().IndexOf((byte[])[0x78, 0x00, 0x00, 0xD8, 0x79, 0x00]) >= 0);
        Assert.True(eD801.AsSpan().IndexOf((byte[])[0x78, 0x00, 0x01, 0xD8, 0x79, 0x00]) >= 0);

        ComparisonRecord mismatch = RowComparer.CompareMultiset(
            "surrogate-multiset",
            "oracle",
            "candidate",
            [[surD800]],
            [[surD801]]);
        Assert.Equal(ComparisonStatus.Mismatched, mismatch.Status);

        ComparisonRecord matched = RowComparer.CompareMultiset(
            "surrogate-multiset-match",
            "oracle",
            "candidate",
            [[surD800]],
            [[surD800]]);
        Assert.Equal(ComparisonStatus.Matched, matched.Status);
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetNamesDelegate(nint self, int memid, nint rgBstrNames, uint cMaxNames, nint pcNames);

    [Fact]
    public void TypeDescriber_guards_large_names_null_bstrs_and_null_inner_typedesc()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assembly worker = LoadWorkerAssembly();
        Type describerType = worker.GetType("CalcDb.Oracle.Worker.TypeDescriber", throwOnError: true)!;
        MethodInfo namesMethod = describerType.GetMethod("Names", BindingFlags.Static | BindingFlags.NonPublic)!;
        MethodInfo takeBstrMethod = describerType.GetMethod("TakeBstr", BindingFlags.Static | BindingFlags.NonPublic)!;
        MethodInfo documentationMethod = describerType.GetMethod("Documentation", BindingFlags.Static | BindingFlags.NonPublic)!;
        MethodInfo functionMethod = describerType.GetMethod("Function", BindingFlags.Instance | BindingFlags.NonPublic)!;
        MethodInfo typeNameMethod = describerType.GetMethod("TypeName", BindingFlags.Instance | BindingFlags.NonPublic, [typeof(nint), typeof(nint)])!;

        // 1. TakeBstr handles null (0) cleanly without throwing ArgumentNullException, and frees valid BSTRs.
        Assert.Null(takeBstrMethod.Invoke(null, [(nint)0]));
        nint bstr = Marshal.StringToBSTR("hello-bstr");
        Assert.Equal("hello-bstr", takeBstrMethod.Invoke(null, [bstr]));

        // 2. Names with max > 64 (heap fallback) and embedded null BSTR slots returns "" for null slots and frees valid BSTRs.
        const int RequestedMax = 96;
        uint observedMax = 0;
        GetNamesDelegate getNames = (nint self, int memid, nint rgBstrNames, uint cMaxNames, nint pcNames) =>
        {
            observedMax = cMaxNames;
            int toFill = (int)Math.Min(cMaxNames, 70);
            for (int i = 0; i < toFill; i++)
            {
                // Mix null BSTRs (unnamed parameters) with real Win32 BSTR allocations.
                nint ptr = (i % 3 == 1) ? 0 : Marshal.StringToBSTR($"p{i}");
                Marshal.WriteIntPtr(rgBstrNames, i * IntPtr.Size, ptr);
            }
            Marshal.WriteInt32(pcNames, toFill);
            return 0;
        };

        nint funcDesc = Marshal.AllocHGlobal(96);
        bool releasedFuncDesc = false;
        GetFuncDescDelegate getFuncDesc = (nint self, uint index, nint ppFuncDesc) =>
        {
            // FUNCDESC layout on x64: memid=0, lprgelemdescParam(16)=0 (null!), cParams(36)=2, elemdescFunc(48)=VT_VOID(24).
            for (int off = 0; off < 96; off += 8)
            {
                Marshal.WriteInt64(funcDesc, off, 0);
            }
            Marshal.WriteInt32(funcDesc, 0, 7);
            Marshal.WriteIntPtr(funcDesc, 16, 0); // null parameter array despite cParams=2
            Marshal.WriteInt16(funcDesc, 36, 2);
            Marshal.WriteInt16(funcDesc, 48 + 8, 24); // VT_VOID
            Marshal.WriteIntPtr(ppFuncDesc, 0, funcDesc);
            return 0;
        };
        ReleaseFuncDescDelegate releaseFuncDesc = (nint self, nint pFuncDesc) =>
        {
            if (pFuncDesc == funcDesc)
            {
                releasedFuncDesc = true;
            }
        };
        GetDocumentationDelegate getDocumentation = (nint self, int memid, nint pbstrName, nint pbstrDocString, nint pdwHelpContext, nint pbstrHelpFile) =>
        {
            if (pbstrName != 0)
            {
                Marshal.WriteIntPtr(pbstrName, 0, Marshal.StringToBSTR("DocName"));
            }
            if (pbstrDocString != 0)
            {
                Marshal.WriteIntPtr(pbstrDocString, 0, 0); // null help string
            }
            return 0;
        };

        GCHandle pinDelegate = GCHandle.Alloc(getNames);
        GCHandle pinGetFunc = GCHandle.Alloc(getFuncDesc);
        GCHandle pinReleaseFunc = GCHandle.Alloc(releaseFuncDesc);
        GCHandle pinDoc = GCHandle.Alloc(getDocumentation);
        nint vtbl = Marshal.AllocHGlobal(IntPtr.Size * 22);
        nint fakeTi = Marshal.AllocHGlobal(IntPtr.Size);
        nint ptrDescNull = Marshal.AllocHGlobal(16);
        nint safeArrayDescNull = Marshal.AllocHGlobal(16);
        nint i4Desc = Marshal.AllocHGlobal(16);
        nint ptrToI4Desc = Marshal.AllocHGlobal(16);
        nint cyclicDesc = Marshal.AllocHGlobal(16);
        try
        {
            for (int i = 0; i < 22; i++)
            {
                Marshal.WriteIntPtr(vtbl, i * IntPtr.Size, 0);
            }
            Marshal.WriteIntPtr(vtbl, 5 * IntPtr.Size, Marshal.GetFunctionPointerForDelegate(getFuncDesc));
            Marshal.WriteIntPtr(vtbl, 7 * IntPtr.Size, Marshal.GetFunctionPointerForDelegate(getNames));
            Marshal.WriteIntPtr(vtbl, 12 * IntPtr.Size, Marshal.GetFunctionPointerForDelegate(getDocumentation));
            Marshal.WriteIntPtr(vtbl, 20 * IntPtr.Size, Marshal.GetFunctionPointerForDelegate(releaseFuncDesc));
            Marshal.WriteIntPtr(fakeTi, 0, vtbl);

            string[] names = (string[])namesMethod.Invoke(null, [fakeTi, 1, RequestedMax])!;
            Assert.Equal((uint)RequestedMax, observedMax);
            Assert.Equal(70, names.Length);
            Assert.Equal("p0", names[0]);
            Assert.Equal("", names[1]);
            Assert.Equal("p2", names[2]);
            Assert.Equal("p69", names[69]);

            // Documentation handles valid + null BSTRs cleanly without leaking or double-freeing.
            (string? docName, string? docHelp) = ((string?, string?))documentationMethod.Invoke(null, [fakeTi, -1])!;
            Assert.Equal("DocName", docName);
            Assert.Null(docHelp);

            // 3. TypeName guards null typedesc, VT_PTR (26) with inner == 0, VT_SAFEARRAY (27) with inner == 0,
            // cyclic VT_PTR chains, and still decodes valid VT_PTR -> VT_I4 identically.
            object describer = Activator.CreateInstance(describerType, [null, 0x0409])!;

            // Function guards null lprgelemdescParam when cParams > 0 instead of AV'ing, and still releases FUNCDESC.
            var funcInfo = (FunctionInfo)functionMethod.Invoke(describer, [fakeTi, 0u])!;
            Assert.True(releasedFuncDesc);
            Assert.Equal("p0", funcInfo.Name);
            Assert.Empty(funcInfo.Parameters);

            // TYPEDESC layout on x64: offset 0 = union (nint inner), offset 8 = ushort vt.
            Marshal.WriteIntPtr(ptrDescNull, 0, 0);
            Marshal.WriteInt16(ptrDescNull, 8, 26); // VT_PTR

            Marshal.WriteIntPtr(safeArrayDescNull, 0, 0);
            Marshal.WriteInt16(safeArrayDescNull, 8, 27); // VT_SAFEARRAY

            Marshal.WriteIntPtr(i4Desc, 0, 0);
            Marshal.WriteInt16(i4Desc, 8, 3); // VT_I4

            Marshal.WriteIntPtr(ptrToI4Desc, 0, i4Desc);
            Marshal.WriteInt16(ptrToI4Desc, 8, 26); // VT_PTR -> VT_I4

            Marshal.WriteIntPtr(cyclicDesc, 0, cyclicDesc);
            Marshal.WriteInt16(cyclicDesc, 8, 26); // self-referential VT_PTR

            Assert.Equal("<null>", (string)typeNameMethod.Invoke(describer, [fakeTi, (nint)0])!);
            Assert.Equal("PTR <null>", (string)typeNameMethod.Invoke(describer, [fakeTi, ptrDescNull])!);
            Assert.Equal("SAFEARRAY <null>", (string)typeNameMethod.Invoke(describer, [fakeTi, safeArrayDescNull])!);
            Assert.Equal("PTR VT_I4", (string)typeNameMethod.Invoke(describer, [fakeTi, ptrToI4Desc])!);
            Assert.EndsWith("<max-depth>", (string)typeNameMethod.Invoke(describer, [fakeTi, cyclicDesc])!, StringComparison.Ordinal);
        }
        finally
        {
            Marshal.FreeHGlobal(funcDesc);
            Marshal.FreeHGlobal(cyclicDesc);
            Marshal.FreeHGlobal(ptrToI4Desc);
            Marshal.FreeHGlobal(i4Desc);
            Marshal.FreeHGlobal(safeArrayDescNull);
            Marshal.FreeHGlobal(ptrDescNull);
            Marshal.FreeHGlobal(fakeTi);
            Marshal.FreeHGlobal(vtbl);
            pinDoc.Free();
            pinReleaseFunc.Free();
            pinGetFunc.Free();
            pinDelegate.Free();
        }
    }

    [Fact]
    public void Reusing_structural_candidate_attempt_under_calls_trace_preserves_artifacts_and_prunes_inputs_and_work()
    {
        string storeRoot = Path.Combine(_root, "store-reuse");
        string evidenceDir = Path.Combine(_root, "evidence-reuse");
        Directory.CreateDirectory(Path.Combine(evidenceDir, "artifacts"));

        var store = new JobStore(storeRoot);
        var impl = new ImplementationSelection("calcdb", @"C:\deploy", ModuleSha);
        var question = new Question
        {
            Probe = "r-w120/structural-reuse",
            BookRefs = ["W-01", "R-ORACLE-1"],
            Description = "cross-rule artifact preservation test",
            CallerSurface = "native-idispatch/x64",
            InvokeLcid = 0x0409,
            ObservationRecipe = [],
            Program = [new ObserveFiles("mid")],
        };

        string token = Program.TokenOf(question, ImplementationSelection.CalcDbEnvironment);
        store.SubmitOrQuery(token, question, ImplementationSelection.CalcDbEnvironment);
        AttemptRecord attempt = store.PrepareAttempt(token, "rev-test", "book-v1.1", impl);
        store.MarkRunning(token);
        string attemptDir = store.AttemptDirectory(attempt.AttemptId);

        // Populate inputs/, work/, and artifacts/ (both observed-db-snapshot and output-file).
        Directory.CreateDirectory(Path.Combine(attemptDir, "inputs"));
        Directory.CreateDirectory(Path.Combine(attemptDir, "work"));
        Directory.CreateDirectory(Path.Combine(attemptDir, "artifacts"));
        File.WriteAllBytes(Path.Combine(attemptDir, "inputs", "seed.accdb"), new byte[128]);
        File.WriteAllBytes(Path.Combine(attemptDir, "work", "scratch.laccdb"), new byte[64]);

        byte[] obsBytes = "observed-db-snapshot-bytes"u8.ToArray();
        byte[] outBytes = "final-output-db-bytes"u8.ToArray();
        string obsPath = Path.Combine(attemptDir, "artifacts", "obs-mid.accdb");
        string outPath = Path.Combine(attemptDir, "artifacts", "out.accdb");
        File.WriteAllBytes(obsPath, obsBytes);
        File.WriteAllBytes(outPath, outBytes);
        string obsSha = Hashing.Sha256Hex(obsBytes);
        string outSha = Hashing.Sha256Hex(outBytes);

        // Write a complete capture referencing the observed-db-snapshot and seal the attempt.
        var capture = new Capture
        {
            AttemptId = attempt.AttemptId,
            WorkerGeneration = attempt.WorkerGeneration,
            QuestionKey = attempt.QuestionKey,
            Environment = new EnvironmentReceipt
            {
                Implementation = "calcdb",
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
            },
            Events =
            [
                new ModulesEvent { Seq = 1, ProgramPath = "0", Label = "ident", Complete = true, BytesNeeded = 8, BytesProvided = 8, ModulePaths = ["x"], Identities = [] },
                new ModulesEvent { Seq = 2, ProgramPath = "end", Label = "deliberate-truncation", Deliberate = true, Complete = false, BytesNeeded = 80, BytesProvided = 8, ModulePaths = ["x"], Identities = [] },
                new FilesEvent
                {
                    Seq = 3,
                    ProgramPath = "1",
                    Label = "mid",
                    Files = [new FileObservation { RelativePath = "work/obs-mid.accdb", Length = obsBytes.Length, Sha256 = obsSha, LastWriteUtc = "2026-12-17T00:00:00Z" }],
                },
            ],
            Artifacts =
            [
                new ArtifactRef("observed:1:mid:obs-mid.accdb", "observed-db-snapshot", "artifacts/obs-mid.accdb", obsBytes.Length, obsSha),
                new ArtifactRef("output:out.accdb", "output-file", "artifacts/out.accdb", outBytes.Length, outSha),
            ],
            Execution = Execution.ReturnedSuccess,
            CaptureErrors = [],
        };
        string capturePath = Path.Combine(attemptDir, "capture.json");
        File.WriteAllText(capturePath, EvidenceJson.Serialize(capture));
        byte[] captureBytes = File.ReadAllBytes(capturePath);
        EvidenceJson.TryCreateNew(
            Path.Combine(attemptDir, "receipts", "started.json"),
            new StartedReceipt(attempt.AttemptId, attempt.WorkerGeneration, 1, DateTimeOffset.UtcNow));
        EvidenceJson.TryCreateNew(
            Path.Combine(attemptDir, "receipts", "returned.json"),
            new ReturnedReceipt(attempt.AttemptId, attempt.WorkerGeneration, Hashing.Sha256Hex(captureBytes), captureBytes.LongLength, DateTimeOffset.UtcNow));
        CaptureManifest sealedManifest = store.Seal(
            attempt,
            [new OwnerReport { Participant = "a", Launched = true, ProcessId = 1, Ownership = "test", ExitCode = 0, ExitObserved = true }]);
        Assert.True(sealedManifest.IsComplete);

        // Subsequent calls.trace batch run reuses the sealed attempt (without --rerun or --keep-candidate-files).
        var setup = new Program.AttemptSetup("rev-test", "book-v1.1", impl);
        Program.BatchRun traceRun = Program.RunBatchQuestion(
            store,
            Options.Parse([]),
            _root,
            evidenceDir,
            ImplementationSelection.CalcDbEnvironment,
            setup,
            question,
            compare: true,
            CallTraceComparison.Rule);

        Assert.Equal(sealedManifest.AttemptId, traceRun.Manifest.AttemptId);
        // Working inputs/ and work/ are pruned, while preserved artifacts/ remain intact for verify-ace & calls.structural reuse.
        Assert.False(Directory.Exists(Path.Combine(attemptDir, "inputs")));
        Assert.False(Directory.Exists(Path.Combine(attemptDir, "work")));
        Assert.True(File.Exists(obsPath));
        Assert.True(File.Exists(outPath));

        var retained = new ArtifactStore(Path.Combine(evidenceDir, "artifacts"), Path.Combine(storeRoot, "cas"));
        Assert.False(Program.NeedsRerunBecausePruned(store, retained, sealedManifest));
        Assert.False(Program.NeedsRerunForMissingObservedDbSnapshots(store, retained, sealedManifest));

        // verify-ace still discovers the preserved database artifacts on disk.
        var compareRun = new CompareSet.Run(
            "w120",
            CallTraceComparison.StructuralRule.Key,
            ModuleSha,
            "test",
            DateTimeOffset.UtcNow,
            [new CompareSet.Entry("r-w120", "r-w120/structural-reuse", ComparisonStatus.Matched.ToString(), 0, "", "")]);
        IReadOnlyList<VerifyAceCommand.CandidateDbArtifact> collected = VerifyAceCommand.CollectCandidateArtifacts(store, compareRun);
        Assert.Equal(2, collected.Count);

        // Fresh (non-reused) calls.trace attempts still prune artifacts/; explicit PruneCandidateWorkingFiles default still prunes artifacts/.
        Assert.False(Program.ShouldPreserveCandidateArtifacts(reused: false, sealedManifest));
        Assert.True(Program.ShouldPreserveCandidateArtifacts(reused: true, sealedManifest));
        Program.PruneAttemptResult fullPrune = Program.PruneCandidateWorkingFiles(store, sealedManifest.AttemptId);
        Assert.True(fullPrune.Pruned);
        Assert.False(Directory.Exists(Path.Combine(attemptDir, "artifacts")));
    }

    [Fact]
    public void AskCommand_resolves_inputs_with_repo_ArtifactStore_fallback_verifies_sha_and_fails_fast_when_missing()
    {
        string storeRoot = Path.Combine(_root, "store-ask");
        string repoRoot = Path.Combine(_root, "repo-ask");
        string repoArtifactsDir = Path.Combine(repoRoot, "evidence", "artifacts");
        Directory.CreateDirectory(repoArtifactsDir);

        // Seed fixture A in store CAS, fixture B ONLY in --repo's ArtifactStore (.gz), and fixture C nowhere.
        var store = new JobStore(storeRoot);
        string srcA = Path.Combine(_root, "a.accdb");
        string srcB = Path.Combine(_root, "b.accdb");
        byte[] bytesA = "fixture-A-content-bytes"u8.ToArray();
        byte[] bytesB = "fixture-B-retained-gz-bytes"u8.ToArray();
        File.WriteAllBytes(srcA, bytesA);
        File.WriteAllBytes(srcB, bytesB);

        FixtureInput inputA = store.ImportContent(srcA, "a", "a.accdb", provenance: null);
        string shaB = new ArtifactStore(repoArtifactsDir, Path.Combine(_root, "seed-cas")).Put(srcB);
        var inputB = new FixtureInput("b", "b.accdb", shaB, bytesB.Length);
        var inputMissing = new FixtureInput("missing", "missing.accdb", new string('9', 64), 16);

        var qPresent = new Question
        {
            Probe = "r-w120/ask-present",
            BookRefs = ["R-ORACLE-1"],
            Description = "ask input resolution test",
            CallerSurface = "native-idispatch/x64",
            InvokeLcid = 0x0409,
            ObservationRecipe = [],
            Inputs = [inputA, inputB],
            Program = [new ObserveModules("m")],
        };

        // 1. store.FindContent misses B, but --repo ArtifactStore fallback locates B and ReadInputBytes reads exact verified bytes.
        Assert.Null(store.FindContent(shaB));
        Options repoOptions = Options.Parse(["--via", "broker", "--repo", repoRoot]);
        List<(string Sha256, string Path)> resolved = Program.ResolveRequiredInputPaths(
            store,
            repoOptions,
            Path.Combine(_root, "unused-artifacts"),
            [qPresent]);
        Assert.Equal(2, resolved.Count);
        Assert.Equal(bytesA, Program.ReadInputBytes(resolved[0].Path, inputA.Sha256));
        Assert.Equal(bytesB, Program.ReadInputBytes(resolved[1].Path, inputB.Sha256));

        // 2. ReadInputBytes detects corrupted content on disk instead of uploading under the wrong SHA-256.
        string corruptPath = Path.Combine(_root, "corrupt.bin");
        File.WriteAllBytes(corruptPath, "corrupted"u8.ToArray());
        Assert.Throws<IOException>(() => Program.ReadInputBytes(corruptPath, inputA.Sha256));

        // 3. Missing input fails fast with FileNotFoundException BEFORE attempting any broker pipe connection.
        var qMissing = qPresent with { Probe = "r-w120/ask-missing", Inputs = [inputA, inputMissing] };
        string questionFile = Path.Combine(_root, "missing.question.json");
        File.WriteAllText(questionFile, EvidenceJson.Serialize(qMissing));
        FileNotFoundException ex = Assert.Throws<FileNotFoundException>(() => Program.AskCommand(
            store,
            Options.Parse(["--via", "broker", "--question", questionFile, "--pipe", "calcdb-nonexistent-pipe-" + Guid.NewGuid().ToString("N"), "--repo", repoRoot]),
            Path.Combine(_root, "unused-artifacts")));
        Assert.Contains(inputMissing.Sha256, ex.Message, StringComparison.Ordinal);
        Assert.Contains("missing.accdb", ex.Message, StringComparison.Ordinal);
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDocumentationDelegate(nint self, int memid, nint pbstrName, nint pbstrDocString, nint pdwHelpContext, nint pbstrHelpFile);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetFuncDescDelegate(nint self, uint index, nint ppFuncDesc);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void ReleaseFuncDescDelegate(nint self, nint pFuncDesc);
}
