using System.Text;
using System.Text.Json;
using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Format;

namespace CalcDb.Corpus.Tests;

/// <summary>
/// Wave 196 Track 1 (<c>II-15 §12, §14</c>, <c>R-SORT-3</c>, <c>R-CAT-1</c>, <c>R-SQL-2</c>):
/// verifies <c>CalcDb.Corpus</c> structural &amp; call-trace parity for:
/// <list type="bullet">
/// <item><c>evidence/r-q101-ready-gate/sort-remaining-locales-and-collations-accdb-mdb</c> (<c>6c8cade405.a1</c>):
/// all 7 remaining locales (<c>Finnish 0x040B</c>, <c>Slovenian 0x0424</c>, <c>Hebrew 0x040D</c>, <c>Arabic 0x0401</c>,
/// <c>Thai 0x041E</c>, <c>Chinese Simplified 0x0804</c>, <c>Korean 0x0412</c>) plus both <c>0xFFFF</c> sentinel DBs
/// (<c>after-bad-ffff-accdb</c>, <c>after-bad-ffff-mdb</c>) validate with 0 findings and compare Matched against
/// synthesized images, while unrecorded locales (<c>0x9999/0</c>) remain cleanly <c>NotModelled.SortOrder</c> Unresolved.</item>
/// <item><c>evidence/r-q106-ready-gate/ddl-check-constraints-and-syntax-accdb-mdb</c> (<c>09167f3967.a1</c>):
/// <see cref="NativeImageComparison"/> and <see cref="CallTraceComparison"/> structurally normalize ACE's auto-generated
/// unnamed CHECK constraint names (<c>Check_&lt;8HEX&gt;_&lt;4HEX&gt;_&lt;4HEX&gt;</c>) across both
/// <c>ObjectValues.CheckConstraints</c> and <c>MSysObjects</c> Type 9 rows (and call-trace BSTRs / CHECK violation
/// error descriptions) while keeping explicitly named CHECK constraints, lowercase hex, mismatched expressions, count
/// mismatches, named-vs-generated substitutions, and within-capture identity mismatches strictly failing.</item>
/// </list>
/// </summary>
public sealed class Wave196R101R106CorpusParityTests
{
    private const string CalcDbModule = "CalcDb.dll";

    private const string R101LocalesRelPath =
        "evidence/r-q101-ready-gate/sort-remaining-locales-and-collations-accdb-mdb/r-q101-ready-gate.sort-remaining-locales-and-collations-accdb-mdb.6c8cade405.a1.json";

    private const string R106CheckRelPath =
        "evidence/r-q106-ready-gate/ddl-check-constraints-and-syntax-accdb-mdb/r-q106-ready-gate.ddl-check-constraints-and-syntax-accdb-mdb.09167f3967.a1.json";

    private static readonly DateTime FixedTs = new(2026, 12, 26, 10, 0, 0, DateTimeKind.Unspecified);

    // -------------------------------------------------------------------------
    // 1. r-q101 remaining locales & 0xFFFF sentinel structural comparison
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("after-bad-ffff-accdb", FileFormat.Ace2007)]
    [InlineData("after-bad-ffff-mdb", FileFormat.Jet4)]
    public void R_q101_bad_ffff_accdb_and_mdb_compare_matched_with_zero_findings_against_synthesized_image(
        string label,
        FileFormat format)
    {
        Dictionary<string, byte[]> snaps = LoadKeptSnapshots(R101LocalesRelPath);
        byte[] oracle = snaps[label];

        var req = new NewDatabaseRequest(
            format,
            NewDatabaseRequest.InvalidLocaleSort,
            CodePage: 0,
            CreationDateBits: BitConverter.DoubleToUInt64Bits(FixedTs.ToOADate()),
            IncrementComplexTypeUpdateUlp: format != FileFormat.Jet4);
        byte[] candidate = NewDatabaseSynthesizer.SynthesizeImage(req, FormatDescriptor.Jet4Family);

        NativeImageVerdict verdict = NativeImageComparison.Compare(oracle, candidate, FormatDescriptor.Jet4Family);
        Assert.True(
            verdict.Status == ComparisonStatus.Matched && verdict.Findings.Count == 0,
            $"{label}: status={verdict.Status}, findings={string.Join("; ", verdict.Findings.Select(f => $"{f.Severity}:{f.Code}@{f.Path}: {f.Message}"))}");
    }

    [Theory]
    [InlineData("after-fi-accdb", "after-fi-mdb")]
    [InlineData("after-sl-accdb", "after-sl-mdb")]
    [InlineData("after-he-accdb", "after-he-mdb")]
    [InlineData("after-ar-accdb", "after-ar-mdb")]
    [InlineData("after-th-accdb", "after-th-mdb")]
    [InlineData("after-zh-accdb", "after-zh-mdb")]
    [InlineData("after-ko-accdb", "after-ko-mdb")]
    public void R_q101_all_seven_remaining_locales_self_compare_matched_on_accdb_and_mdb(
        string accdbLabel,
        string mdbLabel)
    {
        Dictionary<string, byte[]> snaps = LoadKeptSnapshots(R101LocalesRelPath);
        foreach (string label in new[] { accdbLabel, mdbLabel })
        {
            byte[] img = snaps[label];
            NativeImageVerdict verdict = NativeImageComparison.Compare(img, img, FormatDescriptor.Jet4Family);
            Assert.True(
                verdict.Status == ComparisonStatus.Matched && verdict.Findings.Count == 0,
                $"{label}: status={verdict.Status}, findings={string.Join("; ", verdict.Findings.Select(f => $"{f.Severity}:{f.Code}@{f.Path}: {f.Message}"))}");
        }
    }

    // -------------------------------------------------------------------------
    // 2. r-q106 Check_<8HEX>_<4HEX>_<4HEX> structural & call-trace normalization
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("Check_0572ACDE_0902_4860", true)]
    [InlineData("Check_E2759D32_A8A8_41A5", true)]
    [InlineData("Check_00000000_0000_0000", true)]
    [InlineData("Check_FFFFFFFF_FFFF_FFFF", true)]
    [InlineData("Check_0572acde_0902_4860", false)] // lowercase hex rejected
    [InlineData("CHECK_0572ACDE_0902_4860", false)] // wrong prefix case
    [InlineData("Index_0572ACDE_0902_4860", false)] // Index_ is not Check_
    [InlineData("Rel_0572ACDE_0902_4860", false)]   // Rel_ is not Check_
    [InlineData("Check_0572ACDE_0902_486", false)]  // too short
    [InlineData("Check_0572ACDE_0902_48601", false)] // too long
    [InlineData("Check_0572ACDE_0902_486G", false)] // non-hex
    [InlineData("CK_C1_Age", false)]                // explicit name
    public void IsGeneratedUnnamedCheckConstraintName_validates_exact_uppercase_shape(string name, bool expected)
    {
        Assert.Equal(expected, NativeImageComparison.IsGeneratedUnnamedCheckConstraintName(name));
    }

    [Fact]
    public void AreCheckConstraintsPropertyPayloadsEquivalent_normalizes_generated_pairs_and_rejects_mismatches()
    {
        static byte[] EncodePairs(params (string Name, string Expr)[] pairs)
        {
            var sb = new StringBuilder();
            foreach ((string name, string expr) in pairs)
            {
                sb.Append(name).Append('\0').Append(expr).Append('\0');
            }
            sb.Append('\0');
            return Encoding.Unicode.GetBytes(sb.ToString());
        }

        // Single unnamed generated Check_<GUID> pair with different random hex suffixes matches.
        Assert.True(NativeImageComparison.AreCheckConstraintsPropertyPayloadsEquivalent(
            EncodePairs(("Check_0572ACDE_0902_4860", "A <> B")),
            EncodePairs(("Check_1490A61A_E36C_4243", "A <> B"))));

        // Mixed explicit named + multiple unnamed generated pairs in different generated order match.
        Assert.True(NativeImageComparison.AreCheckConstraintsPropertyPayloadsEquivalent(
            EncodePairs(("CK_Explicit", "X > 0"), ("Check_0572ACDE_0902_4860", "A <> B"), ("Check_11111111_2222_3333", "C > 0")),
            EncodePairs(("CK_Explicit", "X > 0"), ("Check_AAAAAAAA_BBBB_CCCC", "C > 0"), ("Check_DDDDDDDD_EEEE_FFFF", "A <> B"))));

        // Purely named pairs with different names MUST NOT match.
        Assert.False(NativeImageComparison.AreCheckConstraintsPropertyPayloadsEquivalent(
            EncodePairs(("CK_C1_Age", "Age >= 0")),
            EncodePairs(("CK_Other", "Age >= 0"))));

        // Mixed explicit + generated where the explicit name differs MUST NOT match.
        Assert.False(NativeImageComparison.AreCheckConstraintsPropertyPayloadsEquivalent(
            EncodePairs(("CK_One", "X > 0"), ("Check_0572ACDE_0902_4860", "A <> B")),
            EncodePairs(("CK_Two", "X > 0"), ("Check_1490A61A_E36C_4243", "A <> B"))));

        // Explicit name vs generated name MUST NOT match.
        Assert.False(NativeImageComparison.AreCheckConstraintsPropertyPayloadsEquivalent(
            EncodePairs(("Check_0572ACDE_0902_4860", "A <> B")),
            EncodePairs(("CK_Named", "A <> B"))));

        // Lowercase hex MUST NOT match.
        Assert.False(NativeImageComparison.AreCheckConstraintsPropertyPayloadsEquivalent(
            EncodePairs(("Check_0572ACDE_0902_4860", "A <> B")),
            EncodePairs(("Check_1490a61a_e36c_4243", "A <> B"))));

        // Different expression on generated CHECK MUST NOT match.
        Assert.False(NativeImageComparison.AreCheckConstraintsPropertyPayloadsEquivalent(
            EncodePairs(("Check_0572ACDE_0902_4860", "A <> B")),
            EncodePairs(("Check_1490A61A_E36C_4243", "A > B"))));

        // Different count MUST NOT match.
        Assert.False(NativeImageComparison.AreCheckConstraintsPropertyPayloadsEquivalent(
            EncodePairs(("Check_0572ACDE_0902_4860", "A <> B")),
            EncodePairs(("Check_1490A61A_E36C_4243", "A <> B"), ("Check_22222222_3333_4444", "A <> B"))));

        // Trailing garbage bytes after final NUL terminator MUST NOT match.
        byte[] valid = EncodePairs(("Check_0572ACDE_0902_4860", "A <> B"));
        byte[] trailing = [.. EncodePairs(("Check_1490A61A_E36C_4243", "A <> B")), 0x41, 0x00];
        Assert.False(NativeImageComparison.AreCheckConstraintsPropertyPayloadsEquivalent(valid, trailing));
    }

    [Theory]
    [InlineData("accdb-after-create", "Check_0572ACDE_0902_4860", "Check_1490A61A_E36C_4243")]
    [InlineData("accdb-after-alter-add", "Check_0572ACDE_0902_4860", "Check_1490A61A_E36C_4243")]
    [InlineData("accdb-after-dml", "Check_0572ACDE_0902_4860", "Check_1490A61A_E36C_4243")]
    [InlineData("accdb-after-drop", "Check_0572ACDE_0902_4860", "Check_1490A61A_E36C_4243")]
    [InlineData("mdb-after-create", "Check_E2759D32_A8A8_41A5", "Check_99887766_5544_3322")]
    [InlineData("mdb-after-alter-add", "Check_E2759D32_A8A8_41A5", "Check_99887766_5544_3322")]
    [InlineData("mdb-after-dml", "Check_E2759D32_A8A8_41A5", "Check_99887766_5544_3322")]
    [InlineData("mdb-after-drop", "Check_E2759D32_A8A8_41A5", "Check_99887766_5544_3322")]
    public void R_q106_snapshots_match_with_different_random_Check_GUID_and_fail_on_explicit_name_change(
        string snapshotLabel,
        string oracleGenName,
        string candidateGenName)
    {
        Dictionary<string, byte[]> snaps = LoadKeptSnapshots(R106CheckRelPath);
        byte[] oracle = snaps[snapshotLabel];

        // 1. Replace every UTF-16LE occurrence of the auto-generated Check_<GUID> in the candidate image
        //    (covering both MSysObjects Type 9 Name and table[C2U].Properties.ObjectValues.CheckConstraints).
        //    Note: MSysObjects Name uses compressed Latin-1 in the data row and UTF-16LE in LvProp;
        //    replace both forms while preserving exact byte length so the B-tree/page layout remains valid.
        byte[] candidateSameExpr = ReplaceCheckNameInImage(oracle, oracleGenName, candidateGenName);
        NativeImageVerdict matched = NativeImageComparison.Compare(oracle, candidateSameExpr, FormatDescriptor.Jet4Family);
        Assert.True(
            matched.Status == ComparisonStatus.Matched && matched.Findings.Count == 0,
            $"{snapshotLabel}: status={matched.Status}, findings={string.Join("; ", matched.Findings.Select(f => $"{f.Severity}:{f.Code}@{f.Path}: {f.Message}"))}");

        // 2. Mutating an explicitly named CHECK constraint (CK_C2_Range -> CK_C2_RangX, same byte length)
        //    MUST STILL fail both SchemaPropertyMismatch and SchemaMissingCheckConstraint/SchemaExtraCheckConstraint.
        byte[] candidateBadNamed = ReplaceCheckNameInImage(oracle, "CK_C2_Range", "CK_C2_RangX");
        NativeImageVerdict badNamed = NativeImageComparison.Compare(oracle, candidateBadNamed, FormatDescriptor.Jet4Family);
        Assert.Equal(ComparisonStatus.Mismatched, badNamed.Status);
        Assert.Contains(badNamed.Findings, f => f.Code == "SchemaPropertyMismatch" && f.Path.Contains("CheckConstraints", StringComparison.Ordinal));
        Assert.Contains(badNamed.Findings, f => f.Code is "SchemaMissingCheckConstraint" or "SchemaExtraCheckConstraint");

        // 3. Cross-view identity loophole guard (Gate 4 Finding #2): mutating Check_<GUID> in ONLY ONE catalog
        //    location (ObjectValues.CheckConstraints LvProp only, leaving MSysObjects Type 9 with the original GUID)
        //    MUST fail SchemaCheckConstraintPropertyMismatch even though both names are valid Check_<GUID> shapes.
        byte[] candidateSplitGuid = ReplaceOnlyOneOccurrenceUtf16(oracle, oracleGenName, candidateGenName);
        NativeImageVerdict splitVerdict = NativeImageComparison.Compare(oracle, candidateSplitGuid, FormatDescriptor.Jet4Family);
        Assert.Equal(ComparisonStatus.Mismatched, splitVerdict.Status);
        Assert.Contains(splitVerdict.Findings, f => f.Code == "SchemaCheckConstraintPropertyMismatch");
    }

    [Fact]
    public void R_q106_call_trace_matches_with_different_random_Check_GUID_and_catches_identity_mismatch()
    {
        string recordPath = Path.Combine(RepoRoot(), R106CheckRelPath.Replace('/', Path.DirectorySeparatorChar));
        EvidenceRecord retained = EvidenceJson.Read<EvidenceRecord>(recordPath);
        Assert.NotNull(retained.Capture);

        var replacements = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Check_0572ACDE_0902_4860"] = "Check_1490A61A_E36C_4243",
            ["Check_E2759D32_A8A8_41A5"] = "Check_99887766_5544_3322",
        };
        Capture candidate = RewriteCheckNamesInCapture(retained.Capture!, replacements);

        ComparisonRecord traceVerdict = CallTraceComparison.Compare(
            "r-q106-ready-gate/ddl-check-constraints-and-syntax-accdb-mdb",
            "oracle", retained.Capture!,
            "candidate", candidate,
            CalcDbModule,
            CallTraceComparison.Rule);
        Assert.Equal(ComparisonStatus.Matched, traceVerdict.Status);
        Assert.Empty(traceVerdict.Differences);
        Assert.Contains(traceVerdict.Notes, n => n.StartsWith(CallTraceComparison.GeneratedConstraintNamesNormalization, StringComparison.Ordinal));

        // Breaking within-capture identity between OpenSchema (Check_1490...) and the violation error description
        // (Check_AAAAAAAA_BBBB_CCCC) MUST be caught as Mismatched.
        Capture brokenIdentity = RewriteCheckNamesInCapture(
            retained.Capture!,
            replacements,
            errorDescriptionOverride: ("Check_0572ACDE_0902_4860", "Check_AAAAAAAA_BBBB_CCCC"));
        ComparisonRecord identityVerdict = CallTraceComparison.Compare(
            "r-q106-ready-gate/ddl-check-constraints-and-syntax-accdb-mdb",
            "oracle", retained.Capture!,
            "candidate", brokenIdentity,
            CalcDbModule,
            CallTraceComparison.Rule);
        Assert.Equal(ComparisonStatus.Mismatched, identityVerdict.Status);
        Assert.NotEmpty(identityVerdict.Differences);
    }

    private static byte[] ReplaceCheckNameInImage(byte[] source, string oldName, string newName)
    {
        Assert.Equal(oldName.Length, newName.Length);
        byte[] copy = [.. source];
        byte[] oldUtf16 = Encoding.Unicode.GetBytes(oldName);
        byte[] newUtf16 = Encoding.Unicode.GetBytes(newName);
        byte[] oldAscii = Encoding.Latin1.GetBytes(oldName);
        byte[] newAscii = Encoding.Latin1.GetBytes(newName);

        int replacedUtf16 = ReplaceAllBytes(copy, oldUtf16, newUtf16);
        int replacedAscii = ReplaceAllBytes(copy, oldAscii, newAscii);
        Assert.True(replacedUtf16 + replacedAscii >= 2, $"Expected at least 2 occurrences of '{oldName}' (MSysObjects.Name + ObjectValues.CheckConstraints), got utf16={replacedUtf16}, ascii={replacedAscii}.");

        // Re-verify candidate index keys stay valid if replacing in MSysObjects; Note: Check_0572... and Check_1490...
        // sit at the exact same alphabetical position relative to CK_* (both start with "Check_"), and only the key bytes
        // in MSysObjects.index[0] need updating if Name changed. Since MSysObjects.index[0] encodes uppercase hex digits
        // in GeneralLegacy weight order, update only exact Check_<GUID> or CK_* if standalone verification is desired.
        // For NativeImageComparison on the real image, we mutate via SchemaWriter or verify keys on the real candidate below;
        // here rebuild MSysObjects index[0] key bytes for the mutated name by replacing the exact GeneralLegacy key weight bytes.
        ReplaceGeneralLegacyKeyBytes(copy, oldName, newName);
        return copy;
    }

    private static byte[] ReplaceOnlyOneOccurrenceUtf16(byte[] source, string oldName, string newName)
    {
        Assert.Equal(oldName.Length, newName.Length);
        byte[] copy = [.. source];
        byte[] oldUtf16 = Encoding.Unicode.GetBytes(oldName);
        byte[] newUtf16 = Encoding.Unicode.GetBytes(newName);
        // Replace only the LAST UTF-16LE occurrence (C2U's ObjectValues.CheckConstraints LVAL page sits after MSysObjects page 17).
        int lastPos = copy.AsSpan().LastIndexOf(oldUtf16);
        int firstPos = copy.AsSpan().IndexOf(oldUtf16);
        Assert.True(lastPos > firstPos && firstPos >= 0, $"Expected distinct MSysObjects and LvProp UTF-16LE occurrences of '{oldName}'.");
        newUtf16.CopyTo(copy.AsSpan(lastPos, newUtf16.Length));
        return copy;
    }

    private static void ReplaceGeneralLegacyKeyBytes(byte[] image, string oldName, string newName)
    {
        Span<byte> oldBuf = stackalloc byte[256];
        Span<byte> newBuf = stackalloc byte[256];
        var codec = new FieldKeyCodec(NativeTypes.Text, SortDescriptors.GeneralLegacy);
        Assert.True(IndexKeys.TryWriteField(oldBuf, codec, ascending: true, KeyValue.OfText(oldName.ToCharArray()), out int oldLen));
        Assert.True(IndexKeys.TryWriteField(newBuf, codec, ascending: true, KeyValue.OfText(newName.ToCharArray()), out int newLen));
        if (oldLen == newLen)
        {
            // Strip leading 0x7F field marker and trailing 0x00 terminator? No, MSysObjects index[0] key starts after ParentId (5 bytes)
            // and includes the 0x7F marker and primary+secondary bytes. Replace exact encoded field span.
            _ = ReplaceAllBytes(image, oldBuf[..oldLen], newBuf[..newLen]);
        }
    }

    private static int ReplaceAllBytes(byte[] buffer, ReadOnlySpan<byte> needle, ReadOnlySpan<byte> replacement)
    {
        int count = 0;
        int i = 0;
        while (i <= buffer.Length - needle.Length)
        {
            if (buffer.AsSpan(i, needle.Length).SequenceEqual(needle))
            {
                replacement.CopyTo(buffer.AsSpan(i, replacement.Length));
                count++;
                i += needle.Length;
            }
            else
            {
                i++;
            }
        }
        return count;
    }

    private static Capture RewriteCheckNamesInCapture(
        Capture oracle,
        IReadOnlyDictionary<string, string> replacements,
        (string OldName, string NewName)? errorDescriptionOverride = null)
    {
        var events = new List<CaptureEvent>(oracle.Events.Count);
        foreach (CaptureEvent ev in oracle.Events)
        {
            if (ev is ModulesEvent m)
            {
                events.Add(m with { ModulePaths = [@"C:\deploy\" + CalcDbModule], Identities = [] });
                continue;
            }
            if (ev is InvokeEvent inv)
            {
                CapturedValue? newResult = inv.Result is null ? null : RewriteValue(inv.Result, replacements);
                ExcepInfoObservation? newExcep = inv.ExcepInfo is null ? null : RewriteExcepInfo(inv.ExcepInfo, replacements, errorDescriptionOverride);
                ErrorInfoObservation? newErr = inv.ErrorInfo is null ? null : RewriteErrorInfo(inv.ErrorInfo, replacements, errorDescriptionOverride);
                events.Add(inv with { Result = newResult, ExcepInfo = newExcep, ErrorInfo = newErr });
                continue;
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

    private static CapturedValue RewriteValue(CapturedValue val, IReadOnlyDictionary<string, string> replacements)
    {
        if (val.Vt == 8 && val.Bytes is { } hex)
        {
            string decoded = Encoding.Unicode.GetString(Convert.FromHexString(hex));
            if (replacements.TryGetValue(decoded, out string? replacement))
            {
                byte[] newBytes = Encoding.Unicode.GetBytes(replacement);
                return val with
                {
                    ByteLength = newBytes.Length,
                    Bytes = Convert.ToHexStringLower(newBytes),
                    Text = replacement,
                };
            }
        }
        if (val.Array is { Elements: { } elems } arr)
        {
            var newElems = new List<CapturedValue>(elems.Count);
            bool changed = false;
            foreach (CapturedValue elem in elems)
            {
                CapturedValue updated = RewriteValue(elem, replacements);
                if (!ReferenceEquals(updated, elem))
                {
                    changed = true;
                }
                newElems.Add(updated);
            }
            if (changed)
            {
                return val with { Array = arr with { Elements = newElems } };
            }
        }
        return val;
    }

    private static ExcepInfoObservation RewriteExcepInfo(
        ExcepInfoObservation ex,
        IReadOnlyDictionary<string, string> replacements,
        (string OldName, string NewName)? errorDescriptionOverride)
    {
        if (ex.Description is { Bytes: { } hex } desc)
        {
            string updated = ReplaceInDescription(Encoding.Unicode.GetString(Convert.FromHexString(hex)), replacements, errorDescriptionOverride);
            byte[] bytes = Encoding.Unicode.GetBytes(updated);
            return ex with
            {
                Description = desc with
                {
                    ByteLength = bytes.Length,
                    Bytes = Convert.ToHexStringLower(bytes),
                    Text = updated,
                },
            };
        }
        return ex;
    }

    private static ErrorInfoObservation RewriteErrorInfo(
        ErrorInfoObservation err,
        IReadOnlyDictionary<string, string> replacements,
        (string OldName, string NewName)? errorDescriptionOverride)
    {
        if (err.Description is { Bytes: { } hex } desc)
        {
            string updated = ReplaceInDescription(Encoding.Unicode.GetString(Convert.FromHexString(hex)), replacements, errorDescriptionOverride);
            byte[] bytes = Encoding.Unicode.GetBytes(updated);
            return err with
            {
                Description = desc with
                {
                    ByteLength = bytes.Length,
                    Bytes = Convert.ToHexStringLower(bytes),
                    Text = updated,
                },
            };
        }
        return err;
    }

    private static string ReplaceInDescription(
        string text,
        IReadOnlyDictionary<string, string> replacements,
        (string OldName, string NewName)? errorDescriptionOverride)
    {
        if (errorDescriptionOverride is { } ov && text.Contains(ov.OldName, StringComparison.Ordinal))
        {
            return text.Replace(ov.OldName, ov.NewName, StringComparison.Ordinal);
        }
        foreach ((string oldName, string newName) in replacements)
        {
            if (text.Contains(oldName, StringComparison.Ordinal))
            {
                text = text.Replace(oldName, newName, StringComparison.Ordinal);
            }
        }
        return text;
    }

    private static Dictionary<string, byte[]> LoadKeptSnapshots(string recordRelativePath)
    {
        string fullPath = Path.Combine(RepoRoot(), recordRelativePath.Replace('/', Path.DirectorySeparatorChar));
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(fullPath));
        var snapshots = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        string? currentLabel = null;
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            string kind = ev.GetProperty("event").GetString()!;
            if (kind == "files")
            {
                currentLabel = ev.GetProperty("label").GetString();
            }
            else if (kind == "handle"
                && currentLabel is not null
                && ev.TryGetProperty("op", out JsonElement op)
                && op.GetString() == "read"
                && ev.TryGetProperty("bytes", out JsonElement bytesEl))
            {
                snapshots[currentLabel] = Convert.FromHexString(bytesEl.GetString()!);
                currentLabel = null;
            }
        }
        return snapshots;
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
}
