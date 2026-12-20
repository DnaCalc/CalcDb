using System.Text;
using CalcDb.Evidence;

namespace CalcDb.Corpus.Tests;

/// <summary>
/// Wave 150 corpus comparison tests for <see cref="CallTraceComparison.GeneratedConstraintNamesNormalization"/>
/// (<c>II-15 §12</c>, <c>R-CAT-1</c>, <c>R-SQL-2</c>,
/// <c>evidence/r-q86-ready-gate/ddl-fk-unique-no-pk-empty-multidrop-accdb</c>,
/// <c>evidence/r-q55-cat-pct/ddl-unnamed-pk-accdb</c>):
/// canonicalizes ACE's random uppercase-hex unnamed constraint names (<c>Index_&lt;8HEX&gt;_&lt;4HEX&gt;_&lt;4HEX&gt;</c>
/// and <c>Rel_&lt;8HEX&gt;_&lt;4HEX&gt;_&lt;4HEX&gt;</c>) per capture by first-seen ordinal while preserving exact
/// named index/relation comparisons, uppercase-hex strictness, standalone-BSTR boundaries, and within-capture identity.
/// </summary>
public sealed class Wave150GeneratedConstraintNameComparisonTests
{
    private const string CalcDbModule = "CalcDb.dll";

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

    private static CapturedValue Bstr(string text)
    {
        byte[] bytes = Encoding.Unicode.GetBytes(text);
        return new CapturedValue
        {
            Vt = 8,
            ByteLength = bytes.Length,
            Bytes = Convert.ToHexStringLower(bytes),
            Text = text,
        };
    }

    private static InvokeEvent NameCall(int seq, string path, string target, string returnedName) =>
        new()
        {
            Seq = seq,
            ProgramPath = path,
            Target = target,
            Member = "Name",
            Flags = 2,
            Args = [],
            InvokeHresult = "0x00000000",
            Result = Bstr(returnedName),
        };

    private static Capture MakeCapture(string attemptDir, string? implementation, params CaptureEvent[] calls)
    {
        var events = new List<CaptureEvent>(calls)
        {
            new ModulesEvent
            {
                Seq = calls.Length + 1,
                ProgramPath = "99",
                Label = "end",
                Complete = true,
                BytesNeeded = 8,
                BytesProvided = 8,
                ModulePaths = implementation is null ? [] : [@"C:\deploy\" + CalcDbModule],
                Identities = [],
            },
        };
        return new Capture
        {
            AttemptId = (implementation ?? "ace") + ".a1",
            WorkerGeneration = 1,
            QuestionKey = "qk1-synthetic",
            Environment = ((EnvironmentReceipt)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(EnvironmentReceipt)))
                with
            { AttemptDirectory = attemptDir, Implementation = implementation },
            Events = events,
            Artifacts = [],
            Execution = Execution.ReturnedSuccess,
            CaptureErrors = [],
        };
    }

    private static Capture RewriteGeneratedNamesAsCandidate(Capture oracle, IReadOnlyDictionary<string, string> replacements)
    {
        var events = new List<CaptureEvent>(oracle.Events.Count);
        foreach (CaptureEvent ev in oracle.Events)
        {
            if (ev is ModulesEvent m)
            {
                events.Add(m with { ModulePaths = [@"C:\deploy\" + CalcDbModule], Identities = [] });
                continue;
            }
            if (ev is InvokeEvent inv && inv.Result is { Vt: 8, Bytes: { } hex } res)
            {
                string decoded = Encoding.Unicode.GetString(Convert.FromHexString(hex));
                if (replacements.TryGetValue(decoded, out string? replacement))
                {
                    byte[] newBytes = Encoding.Unicode.GetBytes(replacement);
                    events.Add(inv with
                    {
                        Result = res with
                        {
                            ByteLength = newBytes.Length,
                            Bytes = Convert.ToHexStringLower(newBytes),
                            Text = replacement,
                        },
                    });
                    continue;
                }
            }
            events.Add(ev);
        }
        return oracle with
        {
            AttemptId = "calcdb.a1",
            Environment = oracle.Environment with { Implementation = "calcdb" },
            Events = events,
        };
    }

    [Fact]
    public void Q86_ddl_fk_unique_no_pk_record_matches_with_different_random_Index_and_Rel_hex_suffixes()
    {
        string recordPath = Path.Combine(
            RepoRoot(),
            "evidence",
            "r-q86-ready-gate",
            "ddl-fk-unique-no-pk-empty-multidrop-accdb",
            "r-q86-ready-gate.ddl-fk-unique-no-pk-empty-multidrop-accdb.fe54e1aabd.a1.json");
        EvidenceRecord retained = EvidenceJson.Read<EvidenceRecord>(recordPath);
        Assert.NotNull(retained.Capture);

        // Substitute distinct valid uppercase random-hex names on candidate matching calls 58[0].0, 95[0].0, and 100[1].0.
        var replacements = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Index_EC5909E9_A0D5_4AA7"] = "Index_0F23DF6A_A164_4CB0",
            ["Rel_0F91B47A_D3A7_4189"] = "Rel_2A6C968E_24E1_4FFA",
        };
        Capture candidate = RewriteGeneratedNamesAsCandidate(retained.Capture!, replacements);

        ComparisonRecord traceVerdict = CallTraceComparison.Compare(
            "r-q86-ready-gate/ddl-fk-unique-no-pk-empty-multidrop-accdb",
            "oracle", retained.Capture!,
            "candidate", candidate,
            CalcDbModule,
            CallTraceComparison.Rule);
        Assert.Equal(ComparisonStatus.Matched, traceVerdict.Status);
        Assert.Empty(traceVerdict.Differences);
        Assert.Contains(traceVerdict.Notes, n => n.StartsWith(CallTraceComparison.GeneratedConstraintNamesNormalization, StringComparison.Ordinal));

        ComparisonRecord structuralVerdict = CallTraceComparison.Compare(
            "r-q86-ready-gate/ddl-fk-unique-no-pk-empty-multidrop-accdb",
            "oracle", retained.Capture!,
            "candidate", candidate,
            CalcDbModule,
            CallTraceComparison.StructuralRule);
        Assert.Equal(ComparisonStatus.Matched, structuralVerdict.Status);
        Assert.Empty(structuralVerdict.Differences);
        Assert.Contains(structuralVerdict.Notes, n => n.StartsWith(CallTraceComparison.GeneratedConstraintNamesNormalization, StringComparison.Ordinal));
    }

    [Fact]
    public void Q55_ddl_unnamed_pk_record_matches_with_different_random_Index_hex_suffixes()
    {
        string recordPath = Path.Combine(
            RepoRoot(),
            "evidence",
            "r-q55-cat-pct",
            "ddl-unnamed-pk-accdb",
            "r-q55-cat-pct-ddl-unnamed-pk-accdb.a1.json");
        EvidenceRecord retained = EvidenceJson.Read<EvidenceRecord>(recordPath);
        Assert.NotNull(retained.Capture);

        var replacements = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Index_FDF57D55_8F79_4A6E"] = "Index_11111111_2222_3333",
            ["Index_CE726583_0565_43E2"] = "Index_44444444_5555_6666",
            ["Index_6957B23C_33B9_4568"] = "Index_77777777_8888_9999",
        };
        Capture candidate = RewriteGeneratedNamesAsCandidate(retained.Capture!, replacements);

        ComparisonRecord verdict = CallTraceComparison.Compare(
            "r-q55-cat-pct/ddl-unnamed-pk-accdb",
            "oracle", retained.Capture!,
            "candidate", candidate,
            CalcDbModule,
            CallTraceComparison.StructuralRule);
        Assert.Equal(ComparisonStatus.Matched, verdict.Status);
        Assert.Empty(verdict.Differences);
        Assert.Contains(verdict.Notes, n => n.StartsWith(CallTraceComparison.GeneratedConstraintNamesNormalization, StringComparison.Ordinal));
    }

    [Fact]
    public void Within_capture_identity_mismatch_between_fk_index_and_relation_still_fails()
    {
        // Oracle returns the same Rel_ name for both the FK index (95[0].0) and MSysRelationships (100[1].0);
        // candidate returns two distinct Rel_ names -> ordinal #1 vs #2 catches the inconsistency.
        Capture oracle = MakeCapture(@"C:\a", null,
            NameCall(1, "95[0].0", "ix", "Rel_0F91B47A_D3A7_4189"),
            NameCall(2, "100[1].0", "rel", "Rel_0F91B47A_D3A7_4189"));
        Capture candidate = MakeCapture(@"C:\b", "calcdb",
            NameCall(1, "95[0].0", "ix", "Rel_2A6C968E_24E1_4FFA"),
            NameCall(2, "100[1].0", "rel", "Rel_99999999_AAAA_BBBB"));

        ComparisonRecord verdict = CallTraceComparison.Compare("synthetic/rel-identity", "oracle", oracle, "candidate", candidate, CalcDbModule);
        Assert.Equal(ComparisonStatus.Mismatched, verdict.Status);
        Assert.Contains(verdict.Differences, d => d.Path.StartsWith("100[1].0 ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Index_EC5909E9_A0D5_4AA7", "UQ_A")] // named index vs generated index
    [InlineData("Index_EC5909E9_A0D5_4AA7", "Index_ec5909e9_a0d5_4aa7")] // lowercase hex rejected
    [InlineData("Index_EC5909E9_A0D5_4AA7", "Rel_EC5909E9_A0D5_4AA7")] // Index_ vs Rel_ mismatch
    [InlineData("Rel_0F91B47A_D3A7_4189", "FK_Dp2")] // named relation vs generated relation
    [InlineData("Rel_0F91B47A_D3A7_4189", "Rel_0f91b47a_d3a7_4189")] // lowercase Rel_ hex rejected
    [InlineData("prefix Index_EC5909E9_A0D5_4AA7", "prefix Index_0F23DF6A_A164_4CB0")] // embedded name stays strict
    [InlineData("Index_EC5909E9_A0D5_4AA7_1234", "Index_0F23DF6A_A164_4CB0_5678")] // wrong length stays strict
    [InlineData("Index_ZZZZZZZZ_0000_0000", "Index_AAAAAAAA_0000_0000")] // non-hex stays strict
    public void Named_lowercase_embedded_or_malformed_constraint_names_stay_strict(string oracleName, string candidateName)
    {
        Capture oracle = MakeCapture(@"C:\a", null, NameCall(1, "58[0].0", "ix", oracleName));
        Capture candidate = MakeCapture(@"C:\b", "calcdb", NameCall(1, "58[0].0", "ix", candidateName));

        ComparisonRecord verdict = CallTraceComparison.Compare("synthetic/strict", "oracle", oracle, "candidate", candidate, CalcDbModule);
        Assert.Equal(ComparisonStatus.Mismatched, verdict.Status);
        Assert.NotEmpty(verdict.Differences);
    }

    private static Capture PermuteQ89RelationsAndRewriteNames(
        Capture oracle,
        IReadOnlyDictionary<string, string> replacements,
        int[] accdbOrder,
        int[] mdbOrder,
        Action<List<CaptureEvent>>? mutateAfter = null)
    {
        Capture rewritten = RewriteGeneratedNamesAsCandidate(oracle, replacements);
        var events = new List<CaptureEvent>(rewritten.Events);
        PermuteLoop(events, "61", accdbOrder);
        PermuteLoop(events, "144", mdbOrder);
        mutateAfter?.Invoke(events);
        return rewritten with { Events = events };

        static void PermuteLoop(List<CaptureEvent> evs, string prefix, int[] order)
        {
            var blocks = new Dictionary<int, List<CaptureEvent>>();
            int spanStart = -1;
            int spanEnd = -1;
            for (int i = 0; i < evs.Count; i++)
            {
                string pp = evs[i].ProgramPath;
                if (!pp.StartsWith(prefix + "[", StringComparison.Ordinal))
                {
                    continue;
                }
                int close = pp.IndexOf(']', prefix.Length + 1);
                if (close < 0)
                {
                    continue;
                }
                int idx = int.Parse(pp.AsSpan(prefix.Length + 1, close - prefix.Length - 1), System.Globalization.CultureInfo.InvariantCulture);
                if (spanStart < 0)
                {
                    spanStart = i;
                }
                spanEnd = i + 1;
                if (!blocks.TryGetValue(idx, out List<CaptureEvent>? list))
                {
                    blocks[idx] = list = [];
                }
                list.Add(evs[i]);
            }
            Assert.True(spanStart >= 0 && blocks.Count == order.Length);
            int[] origSeqs = [.. evs.GetRange(spanStart, spanEnd - spanStart).Select(e => e.Seq)];
            var rebuilt = new List<CaptureEvent>(origSeqs.Length);
            int seqPos = 0;
            for (int newIdx = 0; newIdx < order.Length; newIdx++)
            {
                int oldIdx = order[newIdx];
                string oldPfx = $"{prefix}[{oldIdx}].";
                string newPfx = $"{prefix}[{newIdx}].";
                List<CaptureEvent> blk = blocks[oldIdx];
                for (int j = 0; j < blk.Count; j++)
                {
                    CaptureEvent ev = blk[j];
                    string np = newPfx + ev.ProgramPath[oldPfx.Length..];
                    int seq = origSeqs[seqPos++];
                    if (j == 0 && ev is InvokeEvent inv && inv.Args.Count == 1)
                    {
                        string idxStr = newIdx.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        rebuilt.Add(inv with { Seq = seq, ProgramPath = np, Args = [inv.Args[0] with { Integer = idxStr, Display = inv.Args[0].Display is null ? null : idxStr }] });
                    }
                    else
                    {
                        rebuilt.Add(ev with { Seq = seq, ProgramPath = np });
                    }
                }
            }
            for (int k = 0; k < rebuilt.Count; k++)
            {
                evs[spanStart + k] = rebuilt[k];
            }
        }
    }

    private static CaptureEvent[] MakeRelationLoopEvents(
        ref int seq,
        string loopPrefix,
        int itemIndex,
        string relName,
        string tableName,
        string foreignTableName,
        string typeIid = "{00000089-0000-0010-8000-00AA006D2EA4}",
        string relBind = "r")
    {
        string idxText = itemIndex.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string id = "u" + (seq + 100).ToString(System.Globalization.CultureInfo.InvariantCulture);
        return
        [
            new InvokeEvent
            {
                Seq = seq++,
                ProgramPath = $"{loopPrefix}[{idxText}].item",
                Target = "rels",
                Member = "Item",
                Flags = 3,
                Args = [new CapturedValue { Vt = 3, Integer = idxText }],
                InvokeHresult = "0x00000000",
                Bind = relBind,
                Result = new CapturedValue { Vt = 9, Identity = id, TypeName = "_Relation", TypeIid = typeIid },
            },
            NameCall(seq++, $"{loopPrefix}[{idxText}].0", relBind, relName),
            new InvokeEvent
            {
                Seq = seq++,
                ProgramPath = $"{loopPrefix}[{idxText}].1",
                Target = relBind,
                Member = "Table",
                Flags = 2,
                Args = [],
                InvokeHresult = "0x00000000",
                Result = Bstr(tableName),
            },
            new InvokeEvent
            {
                Seq = seq++,
                ProgramPath = $"{loopPrefix}[{idxText}].2",
                Target = relBind,
                Member = "ForeignTable",
                Flags = 2,
                Args = [],
                InvokeHresult = "0x00000000",
                Result = Bstr(foreignTableName),
            },
            new ReleaseEvent
            {
                Seq = seq++,
                ProgramPath = $"{loopPrefix}[{idxText}].release",
                Target = relBind,
                ReturnedCount = 0,
            },
        ];
    }

    [Fact]
    public void Q89_ddl_char_zero_col_and_unnamed_fk_matches_when_Rel_GUID_relations_enumerate_in_different_order()
    {
        // evidence/r-q89-ready-gate/ddl-char-fixed-and-zero-col-fk-ref-accdb-mdb (f7209ae831.a1 calls 61[0..2], 66/71/76, 144[0..2]):
        // Oracle enumerated ACCDB Relations as [Cc31, Cc29, Cc30] and MDB Relations as [Cc29, Cc30, Cc31] by random GUID.
        // Candidate generates different random GUIDs sorting ACCDB as [Cc29, Cc30, Cc31] and MDB as [Cc31, Cc29, Cc30].
        string recordPath = Path.Combine(
            RepoRoot(),
            "evidence",
            "r-q89-ready-gate",
            "ddl-char-fixed-and-zero-col-fk-ref-accdb-mdb",
            "r-q89-ready-gate.ddl-char-fixed-and-zero-col-fk-ref-accdb-mdb.f7209ae831.a1.json");
        EvidenceRecord retained = EvidenceJson.Read<EvidenceRecord>(recordPath);
        Assert.NotNull(retained.Capture);

        var replacements = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            // ACCDB: Cc29 < Cc30 < Cc31 (oracle was [0]=Cc31, [1]=Cc29, [2]=Cc30)
            ["Rel_393E35F0_91D3_4E83"] = "Rel_11111111_AAAA_4001", // Cc29
            ["Rel_73C1E0B1_A922_4140"] = "Rel_22222222_BBBB_4002", // Cc30
            ["Rel_028EF141_83C3_47FC"] = "Rel_33333333_CCCC_4003", // Cc31
            // MDB: Cc31 < Cc29 < Cc30 (oracle was [0]=Cc29, [1]=Cc30, [2]=Cc31)
            ["Rel_F60DB37F_1DE1_44BD"] = "Rel_01010101_DDDD_4004", // Cc31
            ["Rel_130368F0_DF97_4098"] = "Rel_55555555_EEEE_4005", // Cc29
            ["Rel_F3247DB6_5C2E_477E"] = "Rel_99999999_FFFF_4006", // Cc30
        };
        Capture candidate = PermuteQ89RelationsAndRewriteNames(
            retained.Capture!,
            replacements,
            accdbOrder: [1, 2, 0],
            mdbOrder: [2, 0, 1]);

        ComparisonRecord traceVerdict = CallTraceComparison.Compare(
            "r-q89-ready-gate/ddl-char-fixed-and-zero-col-fk-ref-accdb-mdb",
            "oracle", retained.Capture!,
            "candidate", candidate,
            CalcDbModule,
            CallTraceComparison.Rule);
        Assert.Equal(ComparisonStatus.Matched, traceVerdict.Status);
        Assert.Empty(traceVerdict.Differences);
        Assert.Contains(traceVerdict.Notes, n => n.Contains("canonically ordered 6/6 contiguous generated Rel_ Relations-loop item(s)", StringComparison.Ordinal));

        ComparisonRecord structuralVerdict = CallTraceComparison.Compare(
            "r-q89-ready-gate/ddl-char-fixed-and-zero-col-fk-ref-accdb-mdb",
            "oracle", retained.Capture!,
            "candidate", candidate,
            CalcDbModule,
            CallTraceComparison.StructuralRule);
        Assert.Equal(ComparisonStatus.Matched, structuralVerdict.Status);
        Assert.Empty(structuralVerdict.Differences);
    }

    [Fact]
    public void Q89_permuted_Rel_GUID_relations_still_catch_fk_index_cross_wiring_and_property_mismatches()
    {
        string recordPath = Path.Combine(
            RepoRoot(),
            "evidence",
            "r-q89-ready-gate",
            "ddl-char-fixed-and-zero-col-fk-ref-accdb-mdb",
            "r-q89-ready-gate.ddl-char-fixed-and-zero-col-fk-ref-accdb-mdb.f7209ae831.a1.json");
        EvidenceRecord retained = EvidenceJson.Read<EvidenceRecord>(recordPath);
        Assert.NotNull(retained.Capture);

        var replacements = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Rel_393E35F0_91D3_4E83"] = "Rel_11111111_AAAA_4001", // Cc29
            ["Rel_73C1E0B1_A922_4140"] = "Rel_22222222_BBBB_4002", // Cc30
            ["Rel_028EF141_83C3_47FC"] = "Rel_33333333_CCCC_4003", // Cc31
            ["Rel_F60DB37F_1DE1_44BD"] = "Rel_01010101_DDDD_4004", // Cc31
            ["Rel_130368F0_DF97_4098"] = "Rel_55555555_EEEE_4005", // Cc29
            ["Rel_F3247DB6_5C2E_477E"] = "Rel_99999999_FFFF_4006", // Cc30
        };

        // 1. Cross-wire Cc29's FK index (66[0].0) to Cc30's Rel_ name -> within-capture ordinal mismatch MUST fail.
        Capture crossWired = PermuteQ89RelationsAndRewriteNames(
            retained.Capture!,
            replacements,
            accdbOrder: [1, 2, 0],
            mdbOrder: [2, 0, 1],
            mutateAfter: evs =>
            {
                int idx66 = evs.FindIndex(e => e.ProgramPath == "66[0].0");
                Assert.True(idx66 >= 0);
                evs[idx66] = ((InvokeEvent)evs[idx66]) with { Result = Bstr("Rel_22222222_BBBB_4002") };
            });
        ComparisonRecord crossVerdict = CallTraceComparison.Compare(
            "r-q89-cross-wire",
            "oracle", retained.Capture!,
            "candidate", crossWired,
            CalcDbModule,
            CallTraceComparison.StructuralRule);
        Assert.Equal(ComparisonStatus.Mismatched, crossVerdict.Status);
        Assert.Contains(crossVerdict.Differences, d => d.Path.StartsWith("66[0].0 ", StringComparison.Ordinal));

        // 2. Mutate ForeignTable of Cc30 -> Cc99 -> MUST fail.
        Capture badForeignTable = PermuteQ89RelationsAndRewriteNames(
            retained.Capture!,
            replacements,
            accdbOrder: [1, 2, 0],
            mdbOrder: [2, 0, 1],
            mutateAfter: evs =>
            {
                int idxFt = evs.FindIndex(e => e is InvokeEvent inv && inv.ProgramPath == "61[1].2" && inv.Member == "ForeignTable");
                Assert.True(idxFt >= 0);
                evs[idxFt] = ((InvokeEvent)evs[idxFt]) with { Result = Bstr("Cc99") };
            });
        ComparisonRecord ftVerdict = CallTraceComparison.Compare(
            "r-q89-bad-ft",
            "oracle", retained.Capture!,
            "candidate", badForeignTable,
            CalcDbModule,
            CallTraceComparison.StructuralRule);
        Assert.Equal(ComparisonStatus.Mismatched, ftVerdict.Status);
        Assert.NotEmpty(ftVerdict.Differences);
    }

    [Fact]
    public void Named_relations_and_non_Relation_collections_are_never_reordered()
    {
        // 1. Named relations swapped -> MUST fail.
        int s1 = 1;
        Capture namedOracle = MakeCapture(@"C:\a", null,
        [
            .. MakeRelationLoopEvents(ref s1, "61", 0, "FK_Alpha", "One", "Cc29"),
            .. MakeRelationLoopEvents(ref s1, "61", 1, "FK_Beta", "One", "Cc30"),
        ]);
        int s2 = 1;
        Capture namedCandidate = MakeCapture(@"C:\b", "calcdb",
        [
            .. MakeRelationLoopEvents(ref s2, "61", 0, "FK_Beta", "One", "Cc30"),
            .. MakeRelationLoopEvents(ref s2, "61", 1, "FK_Alpha", "One", "Cc29"),
        ]);
        ComparisonRecord namedVerdict = CallTraceComparison.Compare("synthetic/named-rels", "oracle", namedOracle, "candidate", namedCandidate, CalcDbModule);
        Assert.Equal(ComparisonStatus.Mismatched, namedVerdict.Status);

        // 2. Non-_Relation collection (_Index IID) with Rel_<GUID> names swapped -> MUST fail.
        const string daoIndexIid = "{00000059-0000-0010-8000-00AA006D2EA4}";
        int s3 = 1;
        Capture idxOracle = MakeCapture(@"C:\a", null,
        [
            .. MakeRelationLoopEvents(ref s3, "66", 0, "Rel_028EF141_83C3_47FC", "One", "Cc31", typeIid: daoIndexIid),
            .. MakeRelationLoopEvents(ref s3, "66", 1, "Rel_393E35F0_91D3_4E83", "One", "Cc29", typeIid: daoIndexIid),
        ]);
        int s4 = 1;
        Capture idxCandidate = MakeCapture(@"C:\b", "calcdb",
        [
            .. MakeRelationLoopEvents(ref s4, "66", 0, "Rel_11111111_AAAA_4001", "One", "Cc29", typeIid: daoIndexIid),
            .. MakeRelationLoopEvents(ref s4, "66", 1, "Rel_33333333_CCCC_4003", "One", "Cc31", typeIid: daoIndexIid),
        ]);
        ComparisonRecord idxVerdict = CallTraceComparison.Compare("synthetic/non-rel-iid", "oracle", idxOracle, "candidate", idxCandidate, CalcDbModule);
        Assert.Equal(ComparisonStatus.Mismatched, idxVerdict.Status);

        // 3. Mixed named + contiguous generated Rel_<GUID> run: only the contiguous Rel_ run [1..2] reorders; named [0]/[3] stay pinned.
        int s5 = 1;
        Capture mixedOracle = MakeCapture(@"C:\a", null,
        [
            .. MakeRelationLoopEvents(ref s5, "61", 0, "FK_Alpha", "One", "T0"),
            .. MakeRelationLoopEvents(ref s5, "61", 1, "Rel_028EF141_83C3_47FC", "One", "Cc31"),
            .. MakeRelationLoopEvents(ref s5, "61", 2, "Rel_393E35F0_91D3_4E83", "One", "Cc29"),
            .. MakeRelationLoopEvents(ref s5, "61", 3, "Z_Beta", "One", "T3"),
        ]);
        int s6 = 1;
        Capture mixedCandidate = MakeCapture(@"C:\b", "calcdb",
        [
            .. MakeRelationLoopEvents(ref s6, "61", 0, "FK_Alpha", "One", "T0"),
            .. MakeRelationLoopEvents(ref s6, "61", 1, "Rel_11111111_AAAA_4001", "One", "Cc29"),
            .. MakeRelationLoopEvents(ref s6, "61", 2, "Rel_33333333_CCCC_4003", "One", "Cc31"),
            .. MakeRelationLoopEvents(ref s6, "61", 3, "Z_Beta", "One", "T3"),
        ]);
        ComparisonRecord mixedVerdict = CallTraceComparison.Compare("synthetic/mixed-rels", "oracle", mixedOracle, "candidate", mixedCandidate, CalcDbModule);
        Assert.Equal(ComparisonStatus.Matched, mixedVerdict.Status);
        Assert.Empty(mixedVerdict.Differences);

        // 4. Unsorted raw Rel_<GUID> run in candidate (Rel_FFFF... before Rel_0000...) is NOT canonically reordered so
        // a Relations sorting bug surfaces immediately (Gate 4 Finding #5).
        int s7 = 1;
        Capture sortedOracle = MakeCapture(@"C:\a", null,
        [
            .. MakeRelationLoopEvents(ref s7, "61", 0, "Rel_028EF141_83C3_47FC", "One", "Cc31"),
            .. MakeRelationLoopEvents(ref s7, "61", 1, "Rel_393E35F0_91D3_4E83", "One", "Cc29"),
        ]);
        int s8 = 1;
        Capture unsortedCandidate = MakeCapture(@"C:\b", "calcdb",
        [
            .. MakeRelationLoopEvents(ref s8, "61", 0, "Rel_FFFFFFFF_BBBB_4002", "One", "Cc31"),
            .. MakeRelationLoopEvents(ref s8, "61", 1, "Rel_00000001_AAAA_4001", "One", "Cc29"),
        ]);
        ComparisonRecord unsortedVerdict = CallTraceComparison.Compare("synthetic/unsorted-rels", "oracle", sortedOracle, "candidate", unsortedCandidate, CalcDbModule);
        Assert.Equal(ComparisonStatus.Mismatched, unsortedVerdict.Status);
        Assert.NotEmpty(unsortedVerdict.Differences);
    }
}
