using System.Buffers.Binary;
using System.Text.Json.Nodes;
using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Storage;

namespace CalcDb.Corpus.Tests;

/// <summary>
/// Phase 4 corpus comparison integrity tests (II-15 §§5, 12, 14; F-193; W-01/corpus-comparison):
/// intra-event unheld COM identity aliasing in <see cref="CallTraceComparison.HeldIdentities"/>,
/// surrogate-safe and odd-byte-safe <c>&lt;attempt&gt;</c> BSTR splicing in <see cref="CallTraceComparison"/>,
/// and <see cref="NativeImageInspector"/> / <see cref="NativeImageComparison"/> completeness for linked tables
/// (<c>Type == 4</c> ODBC and <c>Type == 6</c> Access), SQL <c>CHECK</c> constraints (<c>Type == 9</c>), and
/// <c>MSysObjects.Flags</c> on local tables and QueryDefs.
/// </summary>
public sealed class Wave112CorpusIntegrityTests
{
    private const string CalcDbModule = "CalcDb.dll";
    private const string CatQueriesSha = "d53c7ee6e0f16c69107e0be625e15f985312a22f5c03c74b05cb7f6744550b01";
    private const string LinkedFixtureSha = "71871f1208eafe91bc87a34e249585fe670567ff3718d44f829471df00e2e70e";
    private const string CheckAccdbFixtureSha = "3616122cce29bd4b057713e17102cbcde53bad9f8f4f28fb479849313e87615e";
    private const string CheckMdbFixtureSha = "7bd7ceb48b5ea4897446fa758617b0f44b31a4aa4fe744c07dcb05ddbc8a523c";

    private static readonly ArtifactStore Store = ArtifactStore.ForRepository(RepoRoot());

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

    private static byte[] Bytes(string sha) => Store.ReadAll(sha);

    [Fact]
    public void HeldIdentities_preserves_intra_event_unheld_COM_identity_aliasing_and_separates_cross_event_unheld_lifetimes()
    {
        // Within a single unheld event (EnumEvent items, SAFEARRAY of VT_DISPATCH, result + byRefAfter),
        // [u4, u4] must relabel to [o1, o1] while [u4, u5] relabels to [o1, o2].
        JsonNode aliasedEvent = JsonNode.Parse("""{"target":"flds","items":[{"vt":9,"identity":"u4"},{"vt":9,"identity":"u4"}]}""")!;
        JsonNode distinctEvent = JsonNode.Parse("""{"target":"flds","items":[{"vt":9,"identity":"u4"},{"vt":9,"identity":"u5"}]}""")!;

        JsonNode[] aliasedResult = CallTraceComparison.HeldIdentities([aliasedEvent]);
        JsonNode[] distinctResult = CallTraceComparison.HeldIdentities([distinctEvent]);

        Assert.Equal("o1", aliasedResult[0]["items"]![0]!["identity"]!.GetValue<string>());
        Assert.Equal("o1", aliasedResult[0]["items"]![1]!["identity"]!.GetValue<string>());
        Assert.Equal("o1", distinctResult[0]["items"]![0]!["identity"]!.GetValue<string>());
        Assert.Equal("o2", distinctResult[0]["items"]![1]!["identity"]!.GetValue<string>());

        // Across two separate events with no held binding, reused unheld address u4 still starts a new lifetime.
        JsonNode[] crossEventReused = CallTraceComparison.HeldIdentities([
            JsonNode.Parse("""{"target":"r1","member":"Fields","result":{"vt":9,"identity":"u4"}}""")!,
            JsonNode.Parse("""{"target":"r2","member":"Fields","result":{"vt":9,"identity":"u4"}}""")!,
        ]);
        JsonNode[] crossEventFresh = CallTraceComparison.HeldIdentities([
            JsonNode.Parse("""{"target":"r1","member":"Fields","result":{"vt":9,"identity":"u4"}}""")!,
            JsonNode.Parse("""{"target":"r2","member":"Fields","result":{"vt":9,"identity":"u9"}}""")!,
        ]);
        Assert.Equal("o1", crossEventReused[0]["result"]!["identity"]!.GetValue<string>());
        Assert.Equal("o2", crossEventReused[1]["result"]!["identity"]!.GetValue<string>());
        Assert.Equal("o1", crossEventFresh[0]["result"]!["identity"]!.GetValue<string>());
        Assert.Equal("o2", crossEventFresh[1]["result"]!["identity"]!.GetValue<string>());

        // Held binding (u1) combined with unheld intra-event alias (u4, u4) in the same event:
        // u1 keeps its held label o1 while u4 aliases to [o2, o2].
        JsonNode[] mixed = CallTraceComparison.HeldIdentities([
            JsonNode.Parse("""{"target":"db","member":"Open","result":{"vt":9,"identity":"u1"},"bind":"rs"}""")!,
            JsonNode.Parse("""{"target":"rs","member":"Batch","result":{"vt":9,"identity":"u1"},"byRefAfter":[{"vt":9,"identity":"u4"},{"vt":9,"identity":"u4"}]}""")!,
        ]);
        Assert.Equal("o1", mixed[1]["result"]!["identity"]!.GetValue<string>());
        Assert.Equal("o2", mixed[1]["byRefAfter"]![0]!["identity"]!.GetValue<string>());
        Assert.Equal("o2", mixed[1]["byRefAfter"]![1]!["identity"]!.GetValue<string>());
    }

    [Fact]
    public void CallTraceComparison_detects_intra_event_unheld_COM_identity_aliasing_mismatch()
    {
        const string dir = @"C:\runs\a1";
        Capture oracle = MakeCapture(dir, null,
            new EnumEvent
            {
                Seq = 1,
                ProgramPath = "0",
                Target = "coll",
                NewEnumHresult = "0x00000000",
                Steps =
                [
                    new EnumStep("Next", "0x00000000") { Fetched = 1, Item = new CapturedValue { Vt = 9, VtName = "VT_DISPATCH", Identity = "u4" } },
                    new EnumStep("Next", "0x00000000") { Fetched = 1, Item = new CapturedValue { Vt = 9, VtName = "VT_DISPATCH", Identity = "u4" } },
                    new EnumStep("Next", "0x00000001") { Fetched = 0 },
                ],
            });
        Capture candidate = MakeCapture(dir, "calcdb",
            new EnumEvent
            {
                Seq = 1,
                ProgramPath = "0",
                Target = "coll",
                NewEnumHresult = "0x00000000",
                Steps =
                [
                    new EnumStep("Next", "0x00000000") { Fetched = 1, Item = new CapturedValue { Vt = 9, VtName = "VT_DISPATCH", Identity = "u4" } },
                    new EnumStep("Next", "0x00000000") { Fetched = 1, Item = new CapturedValue { Vt = 9, VtName = "VT_DISPATCH", Identity = "u5" } },
                    new EnumStep("Next", "0x00000001") { Fetched = 0 },
                ],
            });

        ComparisonRecord verdict = CallTraceComparison.Compare("w112/alias", "ace", oracle, "calcdb", candidate, CalcDbModule);
        Assert.Equal(ComparisonStatus.Mismatched, verdict.Status);
        Assert.NotNull(verdict.FirstDifference);
        Assert.Contains("steps[1].item.identity", verdict.FirstDifference.Path, StringComparison.Ordinal);
    }

    [Fact]
    public void Attempt_directory_normalization_preserves_unpaired_UTF16_surrogates_and_odd_trailing_bytes()
    {
        const string oracleDir = @"C:\runs\short";
        const string candidateDir = @"C:\runs\much-longer-candidate-dir";

        // 1. Unpaired UTF-16 surrogates (0xD800 vs 0xD801) after an attempt path.
        byte[] oracleSurrogateA = Utf16LeWithRawUnits(oracleDir + @"\inputs\db.accdb;", 0xD800, 'Z');
        byte[] candidateSurrogateA = Utf16LeWithRawUnits(candidateDir + @"\inputs\db.accdb;", 0xD800, 'Z');
        byte[] candidateSurrogateB = Utf16LeWithRawUnits(candidateDir + @"\inputs\db.accdb;", 0xD801, 'Z');

        ComparisonRecord sameSurrogate = CallTraceComparison.Compare(
            "w112/surrogate-same",
            "ace",
            MakeCapture(oracleDir, null, MakeInvoke(CapturedValue.FromBstrBytes(oracleSurrogateA))),
            "calcdb",
            MakeCapture(candidateDir, "calcdb", MakeInvoke(CapturedValue.FromBstrBytes(candidateSurrogateA))),
            CalcDbModule);
        Assert.Equal(ComparisonStatus.Matched, sameSurrogate.Status);

        ComparisonRecord diffSurrogate = CallTraceComparison.Compare(
            "w112/surrogate-diff",
            "ace",
            MakeCapture(oracleDir, null, MakeInvoke(CapturedValue.FromBstrBytes(oracleSurrogateA))),
            "calcdb",
            MakeCapture(candidateDir, "calcdb", MakeInvoke(CapturedValue.FromBstrBytes(candidateSurrogateB))),
            CalcDbModule);
        Assert.Equal(ComparisonStatus.Mismatched, diffSurrogate.Status);

        // Verify raw normalized bytes actually retain exact 0xD800 (00 d8) rather than U+FFFD (fd ff).
        JsonNode normalized = CallTraceComparison.Normalized(MakeInvoke(CapturedValue.FromBstrBytes(oracleSurrogateA)), oracleDir);
        string hex = normalized["result"]!["bytes"]!.GetValue<string>();
        Assert.Contains("00d8", hex, StringComparison.Ordinal);
        Assert.DoesNotContain("fdff", hex, StringComparison.Ordinal);

        // 2. Odd-length BSTRs with a trailing odd byte after a forward-slash attempt path.
        byte[] oracleOddA = [.. Utf16LeWithRawUnits("C:/runs/short/inputs/db.accdb"), 0xAB];
        byte[] candidateOddA = [.. Utf16LeWithRawUnits("C:/runs/much-longer-candidate-dir/inputs/db.accdb"), 0xAB];
        byte[] candidateOddB = [.. Utf16LeWithRawUnits("C:/runs/much-longer-candidate-dir/inputs/db.accdb"), 0xAC];

        ComparisonRecord sameOdd = CallTraceComparison.Compare(
            "w112/odd-same",
            "ace",
            MakeCapture(oracleDir, null, MakeInvoke(CapturedValue.FromBstrBytes(oracleOddA))),
            "calcdb",
            MakeCapture(candidateDir, "calcdb", MakeInvoke(CapturedValue.FromBstrBytes(candidateOddA))),
            CalcDbModule);
        Assert.Equal(ComparisonStatus.Matched, sameOdd.Status);

        ComparisonRecord diffOdd = CallTraceComparison.Compare(
            "w112/odd-diff",
            "ace",
            MakeCapture(oracleDir, null, MakeInvoke(CapturedValue.FromBstrBytes(oracleOddA))),
            "calcdb",
            MakeCapture(candidateDir, "calcdb", MakeInvoke(CapturedValue.FromBstrBytes(candidateOddB))),
            CalcDbModule);
        Assert.Equal(ComparisonStatus.Mismatched, diffOdd.Status);

        JsonNode normalizedOdd = CallTraceComparison.Normalized(MakeInvoke(CapturedValue.FromBstrBytes(oracleOddA)), oracleDir);
        string oddHex = normalizedOdd["result"]!["bytes"]!.GetValue<string>();
        Assert.EndsWith("ab", oddHex, StringComparison.Ordinal);
        Assert.Equal(("<attempt>/inputs/db.accdb".Length * 2) + 1, normalizedOdd["result"]!["byteLength"]!.GetValue<int>());

        // 3. VT_BYREF|VT_BSTR (0x4008) also splices surrogate-safely, while non-BSTR VT_UI1 ArrayValue.Bytes is never altered.
        CapturedValue byRefBstr = CapturedValue.FromBstrBytes(oracleSurrogateA) with { Vt = 0x4008, VtName = "VT_BYREF|VT_BSTR" };
        JsonNode normalizedByRef = CallTraceComparison.Normalized(MakeInvoke(byRefBstr), oracleDir);
        Assert.Contains("00d8", normalizedByRef["result"]!["bytes"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.DoesNotContain("fdff", normalizedByRef["result"]!["bytes"]!.GetValue<string>(), StringComparison.Ordinal);

        string rawArrayHex = Convert.ToHexStringLower(oracleSurrogateA);
        var ui1Array = new CapturedValue
        {
            Vt = 0x2011,
            VtName = "VT_ARRAY|VT_UI1",
            Array = new ArrayValue(17, [new ArrayBound(0, oracleSurrogateA.Length)]) { Bytes = rawArrayHex },
        };
        JsonNode normalizedUi1 = CallTraceComparison.Normalized(MakeInvoke(ui1Array), oracleDir);
        Assert.Equal(rawArrayHex, normalizedUi1["result"]!["array"]!["bytes"]!.GetValue<string>());
    }

    [Fact]
    public void NativeImageInspector_and_Comparison_inspect_and_compare_Type6_and_Type4_linked_tables()
    {
        byte[] baseImage = Bytes(LinkedFixtureSha);
        NativeImageReport baseReport = NativeImageInspector.VerifyStandalone(baseImage);
        Assert.True(baseReport.IsValid, string.Join("; ", baseReport.Findings));
        Assert.Equal(2, baseReport.LinkedTables.Count);
        InspectedLinkedTable linked = Assert.Single(baseReport.LinkedTables, t => t.Entry.Name == "LKP" && t.Entry.Type == 6);
        Assert.False(string.IsNullOrEmpty(linked.Connect));
        Assert.False(string.IsNullOrEmpty(linked.ForeignName));
        Assert.False(string.IsNullOrEmpty(linked.Database));

        // Identical image matches cleanly.
        NativeImageVerdict sameVerdict = NativeImageComparison.Compare(baseImage, baseImage);
        Assert.Equal(ComparisonStatus.Matched, sameVerdict.Status);

        // Mutating MSysObjects.Flags on the Type 6 linked table is detected by NativeImageComparison.
        byte[] mutatedFlags = MutateMSysObjectsInt32Column(baseImage, linked.Entry.Root, "Flags", linked.Entry.Flags ^ 0x08);
        NativeImageVerdict flagsVerdict = NativeImageComparison.Compare(baseImage, mutatedFlags);
        Assert.Equal(ComparisonStatus.Mismatched, flagsVerdict.Status);
        Assert.Contains(flagsVerdict.Findings, f => f.Code == "SchemaLinkedTableMismatch");

        // Converting Type 6 -> Type 4 (ODBC) exercises NativeImageInspector's direct MSysObjects Type 4 decoding
        // (Connect, Database, ForeignName) and flags the Type mismatch against the Type 6 oracle.
        byte[] odbcImage = MutateMSysObjectsInt16Column(baseImage, linked.Entry.Root, "Type", 4);
        NativeImageReport odbcReport = NativeImageInspector.VerifyStandalone(odbcImage);
        Assert.True(odbcReport.IsValid, string.Join("; ", odbcReport.Findings));
        InspectedLinkedTable odbcLinked = Assert.Single(odbcReport.LinkedTables, t => t.Entry.Type == 4);
        Assert.Equal(linked.Entry.Name, odbcLinked.Entry.Name);
        Assert.Equal(linked.Database, odbcLinked.Database);
        Assert.Equal(linked.ForeignName, odbcLinked.ForeignName);
        Assert.Equal(linked.Connect, odbcLinked.Connect);

        NativeImageVerdict typeVerdict = NativeImageComparison.Compare(baseImage, odbcImage);
        Assert.Equal(ComparisonStatus.Mismatched, typeVerdict.Status);
        Assert.Contains(typeVerdict.Findings, f => f.Code == "SchemaLinkedTableMismatch" && f.Expected!.Contains("type=6", StringComparison.Ordinal) && f.Actual!.Contains("type=4", StringComparison.Ordinal));

        // Two Type 4 images with differing Flags also mismatch cleanly.
        byte[] odbcFlagsMutated = MutateMSysObjectsInt32Column(odbcImage, linked.Entry.Root, "Flags", linked.Entry.Flags ^ 0x20000000);
        NativeImageVerdict odbcFlagsVerdict = NativeImageComparison.Compare(odbcImage, odbcFlagsMutated);
        Assert.Equal(ComparisonStatus.Mismatched, odbcFlagsVerdict.Status);
        Assert.Contains(odbcFlagsVerdict.Findings, f => f.Code == "SchemaLinkedTableMismatch");

        // Missing/extra linked table detection (comparing a DB with linked tables against one without).
        byte[] noLinksImage = Bytes(CatQueriesSha);
        NativeImageVerdict missingLinkVerdict = NativeImageComparison.Compare(baseImage, noLinksImage);
        Assert.Contains(missingLinkVerdict.Findings, f => f.Code == "SchemaMissingLinkedTable" && f.Path == "linkedTable[LKP]");
        NativeImageVerdict extraLinkVerdict = NativeImageComparison.Compare(noLinksImage, baseImage);
        Assert.Contains(extraLinkVerdict.Findings, f => f.Code == "SchemaExtraLinkedTable" && f.Path == "linkedTable[LKP]");
    }

    [Theory]
    [InlineData(CheckAccdbFixtureSha)]
    [InlineData(CheckMdbFixtureSha)]
    public void NativeImageInspector_and_Comparison_inspect_and_compare_SQL_CHECK_constraints(string fixtureSha)
    {
        byte[] baseImage = Bytes(fixtureSha);
        NativeImageReport baseReport = NativeImageInspector.VerifyStandalone(baseImage);
        Assert.True(baseReport.IsValid, string.Join("; ", baseReport.Findings));
        Assert.NotEmpty(baseReport.CheckConstraints);
        CheckConstraintCatalogEntry check = baseReport.CheckConstraints[0];
        Assert.Equal(CheckConstraintCatalog.RecordedFlags, check.Flags);
        Assert.Equal(CheckConstraintCatalog.RecordedParentId, check.ParentId);
        Assert.False(string.IsNullOrEmpty(check.TableName));
        Assert.False(string.IsNullOrEmpty(check.Expression));
        Assert.Null(check.NotAdmitted);

        NativeImageVerdict sameVerdict = NativeImageComparison.Compare(baseImage, baseImage);
        Assert.Equal(ComparisonStatus.Matched, sameVerdict.Status);

        // Mutating MSysObjects.Flags on a Type 9 CHECK constraint row alters both Flags and NotAdmitted
        // and is caught by NativeImageComparison.
        byte[] mutatedFlags = MutateMSysObjectsInt32Column(baseImage, check.Root, "Flags", check.Flags ^ 0x01);
        NativeImageReport mutatedReport = NativeImageInspector.VerifyStandalone(mutatedFlags);
        Assert.True(mutatedReport.IsValid, string.Join("; ", mutatedReport.Findings));
        CheckConstraintCatalogEntry mutatedCheck = Assert.Single(mutatedReport.CheckConstraints, c => c.Name == check.Name);
        Assert.NotNull(mutatedCheck.NotAdmitted);

        NativeImageVerdict verdict = NativeImageComparison.Compare(baseImage, mutatedFlags);
        Assert.Equal(ComparisonStatus.Mismatched, verdict.Status);
        Assert.Contains(verdict.Findings, f => f.Code == "SchemaCheckConstraintMismatch" && f.Path == $"check[{check.Name}]");

        // Missing/extra CHECK constraint detection (comparing against a DB without CHECK constraints).
        byte[] noChecksImage = Bytes(CatQueriesSha);
        NativeImageVerdict missingCheck = NativeImageComparison.Compare(baseImage, noChecksImage);
        Assert.Contains(missingCheck.Findings, f => f.Code == "SchemaMissingCheckConstraint" && f.Path == $"check[{check.Name}]");
        NativeImageVerdict extraCheck = NativeImageComparison.Compare(noChecksImage, baseImage);
        Assert.Contains(extraCheck.Findings, f => f.Code == "SchemaExtraCheckConstraint" && f.Path == $"check[{check.Name}]");
    }

    [Fact]
    public void NativeImageComparison_detects_MSysObjects_Flags_differences_on_local_tables_and_QueryDefs()
    {
        byte[] baseImage = Bytes(CatQueriesSha);
        NativeImageReport baseReport = NativeImageInspector.VerifyStandalone(baseImage);
        Assert.True(baseReport.IsValid, string.Join("; ", baseReport.Findings));
        Assert.NotEmpty(baseReport.UserTables);
        Assert.NotEmpty(baseReport.Queries);

        // 1. Toggle hidden bit (0x08) on a user table's MSysObjects.Flags.
        InspectedTable table = baseReport.UserTables[0];
        byte[] mutatedTableFlags = MutateMSysObjectsInt32Column(baseImage, table.Entry.Root, "Flags", table.Entry.Flags ^ 0x08);
        NativeImageVerdict tableVerdict = NativeImageComparison.Compare(baseImage, mutatedTableFlags);
        Assert.Equal(ComparisonStatus.Mismatched, tableVerdict.Status);
        Assert.Contains(tableVerdict.Findings, f => f.Code == "SchemaTableFlagsMismatch" && f.Path == $"table[{table.Entry.Name}].Flags");

        // 2. Toggle hidden bit (0x08) on a QueryDef's MSysObjects.Flags (outside FlagClass mask 0xF0 so FlagClass is unchanged!).
        SavedQuery query = baseReport.Queries[0];
        byte[] mutatedQueryFlags = MutateMSysObjectsInt32Column(baseImage, query.Entry.Root, "Flags", query.Entry.Flags ^ 0x08);
        NativeImageVerdict queryVerdict = NativeImageComparison.Compare(baseImage, mutatedQueryFlags);
        Assert.Equal(ComparisonStatus.Mismatched, queryVerdict.Status);
        Assert.Contains(queryVerdict.Findings, f => f.Code == "SchemaQueryFlagsMismatch" && f.Path == $"query[{query.Name}].Flags");
        Assert.DoesNotContain(queryVerdict.Findings, f => f.Code == "SchemaQueryFamilyMismatch");
    }

    private static byte[] MutateMSysObjectsInt32Column(byte[] image, RowId rowRoot, string columnName, int newValue)
    {
        FormatDescriptor d = FormatDescriptor.Jet4Family;
        byte[] copy = image.ToArray();
        int offset = LocateFixedColumnByteOffsetInRow(copy, d, rowRoot, columnName, expectedLength: 4);
        BinaryPrimitives.WriteInt32LittleEndian(copy.AsSpan(offset, 4), newValue);
        return copy;
    }

    private static byte[] MutateMSysObjectsInt16Column(byte[] image, RowId rowRoot, string columnName, short newValue)
    {
        FormatDescriptor d = FormatDescriptor.Jet4Family;
        byte[] copy = image.ToArray();
        int offset = LocateFixedColumnByteOffsetInRow(copy, d, rowRoot, columnName, expectedLength: 2);
        BinaryPrimitives.WriteInt16LittleEndian(copy.AsSpan(offset, 2), newValue);
        return copy;
    }

    private static int LocateFixedColumnByteOffsetInRow(byte[] image, FormatDescriptor d, RowId rowRoot, string columnName, int expectedLength)
    {
        var pageSource = new PageCache(new ImagePageSource(image, d.PageSize), 1, d.PageSize, 64);
        CatalogSnapshot catalog = CatalogBootstrap.Open(pageSource, d, (ulong)(image.Length / d.PageSize), out _)
            ?? throw new InvalidOperationException("Failed to open catalog.");
        ColumnDescriptor col = catalog.ObjectTable.Columns.Single(c => c.Name == columnName);
        Assert.True(col.IsFixed);
        Assert.Equal(expectedLength, col.Length);

        var source = new PageSource(pageSource);
        using RowView? resolved = RowResolver.Resolve(source, d, rowRoot, out TraversalFailure? fail);
        Assert.Null(fail);
        Assert.True(resolved.HasValue);
        RowId dataLoc = resolved.Value.Data;

        int pageOffset = checked((int)(dataLoc.Page * (long)d.PageSize));
        ReadOnlySpan<byte> page = image.AsSpan(pageOffset, d.PageSize);
        SlotView? slot = DataPages.CheckedSlot(page, dataLoc.Row, d, out string? slotFail);
        Assert.Null(slotFail);
        Assert.True(slot.HasValue);
        Assert.False(slot.Value.Overflow);
        Assert.True(slot.Value.Length >= d.Row.FixedBase + col.FixedOffset + expectedLength);
        return pageOffset + slot.Value.Start + d.Row.FixedBase + col.FixedOffset;
    }

    private static byte[] Utf16LeWithRawUnits(string prefix, params int[] extraCodeUnits)
    {
        byte[] bytes = new byte[(prefix.Length + extraCodeUnits.Length) * 2];
        for (int i = 0; i < prefix.Length; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(i * 2, 2), prefix[i]);
        }
        for (int i = 0; i < extraCodeUnits.Length; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan((prefix.Length + i) * 2, 2), (ushort)extraCodeUnits[i]);
        }
        return bytes;
    }

    private static InvokeEvent MakeInvoke(CapturedValue result) => new()
    {
        Seq = 1,
        ProgramPath = "0",
        Target = "obj",
        Member = "Value",
        Flags = 2,
        Args = [],
        InvokeHresult = "0x00000000",
        Result = result,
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
                with { AttemptDirectory = attemptDir, Implementation = implementation },
            Events = events,
            Artifacts = [],
            Execution = Execution.ReturnedSuccess,
            CaptureErrors = [],
        };
    }
}
