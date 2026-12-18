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
}
