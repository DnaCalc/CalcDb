using System.Buffers.Binary;
using System.Security.Cryptography;
using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Oracle.Runner;
using CalcDb.Storage;
using CalcDb.Values;
using Xunit.Abstractions;

namespace CalcDb.Corpus.Tests;

/// <summary>
/// II-15 §14 4-view structural verification (<see cref="NativeImageInspector"/>, <see cref="NativeImageComparison"/>)
/// and <c>calls.structural@2</c> (<see cref="CallTraceComparison.StructuralRule"/>): positive controls over retained
/// native ACE/Jet 4 fixtures and compacted/rebuilt layouts, and negative/damaged synthetic mutators covering all 4 views.
/// </summary>
public sealed class NativeImageComparisonTests(ITestOutputHelper output)
{
    private const string ChangedA2 = "de31304d60a95c2411d2e4b25133248b7e15ed83779ec6f0846af0cfd1c48a6e";
    private const string ChangedA3 = "acf5b9df6d88086f7ae7613080b920e3ec21cfd61e85c1bf8e2f8f75e6d1bfaa";
    private const string CompactedA2 = "a022b45d8cae0ea01dd96e2ab5b11e75312b1e29a97a642ebea31527fcf3c124";
    private const string CompactedA3 = "e8041261426ab93ec4888266a7f54d3df4a0d0e8a11b884710e0eb3c7a11d030";
    private const string Ado1bMain = "612dea90cd639ee52fd6abacf9033b19957eb30aa50f187b3774d50a74e33ea7";
    private const string Ado1bMdb = "4a447e7517e51e0ed2b734fd8a20d32ab22e83f427667a4f0e8fb2ff0b544bf7";
    private const string CatQueries = "d53c7ee6e0f16c69107e0be625e15f985312a22f5c03c74b05cb7f6744550b01";
    private const string CatQueriesCompacted = "07064241ab3105bc00d944a5442aa0a7fea4b9bbad5c137692cbae72f5a9955c";
    private const string CatEmpty = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string FmtEmpty = "c1e6c777efb0a240a6929e3d9d410e7ef32152e60cd01e620b0b0cfa71d44559";
    private const string MdbCatEmpty = "99da59149c57559b5658a9a08625236a936808d2be0ead100da977bd3716bdb4";
    private const string MdbFmtEmpty = "6b0a3d10ba22784f2e52995246efb394d3303b9a1019434f68a4e318aa503369";

    private static readonly ArtifactStore Store = FindStore();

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

    private static ArtifactStore FindStore() => ArtifactStore.ForRepository(RepoRoot());

    private static byte[] Bytes(string sha) => Store.ReadAll(sha);

    [Theory]
    [InlineData(FmtEmpty, "empty-accdb-1")]
    [InlineData(CatEmpty, "empty-accdb-2")]
    [InlineData(MdbFmtEmpty, "empty-mdb-1")]
    [InlineData(MdbCatEmpty, "empty-mdb-2")]
    [InlineData(ChangedA2, "changed-lval-accdb")]
    [InlineData(CompactedA2, "compacted-lval-accdb")]
    [InlineData(Ado1bMain, "ado-1b-main-accdb")]
    [InlineData(Ado1bMdb, "ado-1b-mdb")]
    [InlineData(CatQueries, "cat-1-queries-accdb")]
    [InlineData(CatQueriesCompacted, "cat-1-queries-compacted-accdb")]
    public void Real_native_fixtures_pass_VerifyStandalone(string sha, string label)
    {
        NativeImageReport report = NativeImageInspector.VerifyStandalone(Bytes(sha));
        foreach (StructuralFinding f in report.Findings)
        {
            output.WriteLine($"{label}: [{f.Severity}] {f.View}/{f.Code} at {f.Path}: {f.Message}");
        }
        Assert.True(report.IsValid, $"{label}: {string.Join("; ", report.Findings.Select(f => $"{f.Code}@{f.Path}: {f.Message}"))}");
    }

    [Theory]
    [InlineData(FmtEmpty, CatEmpty)]
    [InlineData(MdbFmtEmpty, MdbCatEmpty)]
    [InlineData(ChangedA2, ChangedA3)]
    [InlineData(CompactedA2, CompactedA3)]
    public void Structurally_identical_native_repeats_match_under_Compare(string firstSha, string secondSha)
    {
        NativeImageVerdict verdict = NativeImageComparison.Compare(Bytes(firstSha), Bytes(secondSha));
        Assert.Equal(ComparisonStatus.Matched, verdict.Status);
        Assert.Empty(verdict.Findings);
    }

    [Theory]
    [InlineData(Ado1bMain, FileFormat.Ace2007)]
    [InlineData(Ado1bMdb, FileFormat.Jet4)]
    public void Compacted_rebuilt_layout_with_different_physical_allocation_matches_original(string sourceSha, FileFormat targetFormat)
    {
        byte[] source = Bytes(sourceSha);
        CompactResult compacted = DatabaseCompactor.Compact(source, new CompactRequest(targetFormat, CreationDateBits: BitConverter.DoubleToUInt64Bits(new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc).ToOADate())));
        Assert.True(compacted.Succeeded, compacted.Detail);

        // Physical bytes and page placements differ, but 4-view structural verification matches.
        Assert.False(source.AsSpan().SequenceEqual(compacted.Image));
        NativeImageReport strictCompacted = NativeImageInspector.VerifyStandalone(compacted.Image!, options: NativeImageInspectionOptions.Strict);
        Assert.True(strictCompacted.IsValid, string.Join("; ", strictCompacted.Findings.Select(f => $"{f.Code}@{f.Path}: {f.Message}")));

        NativeImageVerdict verdict = NativeImageComparison.Compare(source, compacted.Image!);
        foreach (StructuralFinding f in verdict.Findings)
        {
            output.WriteLine($"[{f.Severity}] {f.View}/{f.Code} at {f.Path}: {f.Message} (exp={f.Expected}, act={f.Actual})");
        }
        Assert.Equal(ComparisonStatus.Matched, verdict.Status);
    }

    [Fact]
    public void Synthetic_mutator_a_flipped_logical_row_value_fails_multiset_comparison_and_index_key()
    {
        byte[] oracle = Bytes(Ado1bMdb);
        byte[] mutated = (byte[])oracle.Clone();
        NativeImageReport report = NativeImageInspector.VerifyStandalone(mutated);
        Assert.True(report.IsValid);

        // Locate a user table row with a Long or Integer fixed field and flip a byte in its payload.
        InspectedTable table = report.UserTables.First(t => t.Rows.Count > 0 && t.Definition.Columns.Any(c => c.TypeCode == NativeTypes.Long && c.IsFixed));
        ColumnDescriptor longCol = table.Definition.Columns.First(c => c.TypeCode == NativeTypes.Long && c.IsFixed);
        InspectedRow targetRow = table.Rows[0];

        FormatDescriptor d = FormatDescriptor.Jet4Family;
        int pageOffset = (int)(targetRow.Root.Page * (long)d.PageSize);
        SlotView slot = DataPages.CheckedSlot(mutated.AsSpan(pageOffset, d.PageSize), targetRow.Root.Row, d, out _)!.Value;
        int fieldOffset = pageOffset + slot.Start + d.Row.FixedBase + longCol.FixedOffset;
        mutated[fieldOffset] ^= 0x01;

        NativeImageVerdict verdict = NativeImageComparison.Compare(oracle, mutated);
        Assert.Equal(ComparisonStatus.Mismatched, verdict.Status);
        Assert.Contains(verdict.Findings, f => f.View == StructuralView.LogicalRows && f.Code is "RowMissingInCandidate" or "RowExcessInCandidate" or "RowMultiplicityMismatch");
    }

    [Fact]
    public void Synthetic_mutator_b_missing_index_entry_fails_VerifyStandalone_and_Compare()
    {
        byte[] oracle = Bytes(Ado1bMain);
        byte[] mutated = (byte[])oracle.Clone();
        FormatDescriptor d = FormatDescriptor.Jet4Family;
        NativeImageReport report = NativeImageInspector.VerifyStandalone(mutated, d);
        Assert.True(report.IsValid);

        // Pick a user table with a leaf index holding >= 2 entries, remove the last entry by clearing its boundary bit
        // and updating FreeCount so page-level framing stays valid while the entry is logically missing.
        InspectedTable table = report.UserTables.First(t => t.Definition.PhysicalIndexes.Count > 0 && t.Rows.Count >= 2);
        PhysicalIndex phys = table.Definition.PhysicalIndexes[0];
        uint root = phys.RootPage;
        int rootOffset = (int)(root * (long)d.PageSize);
        IndexPage ip = IndexPages.Decode(mutated.AsSpan(rootOffset, d.PageSize), d, out _)!;
        Assert.True(ip.IsLeaf && ip.Count >= 2);
        byte[][] kept = [.. IndexPages.Entries(ip).Take(ip.Count - 1)];
        Assert.True(IndexPages.TryWriteEntries(mutated.AsSpan(rootOffset, d.PageSize), kept, ip.PrefixLength, d, out string? fail), fail);

        NativeImageReport bad = NativeImageInspector.VerifyStandalone(mutated, d);
        Assert.False(bad.IsValid);
        Assert.Contains(bad.Findings, f => f.View == StructuralView.BTreeIndexes && f.Code == "BTreeMissingEntry");

        NativeImageVerdict cmp = NativeImageComparison.Compare(oracle, mutated, d);
        Assert.Equal(ComparisonStatus.Mismatched, cmp.Status);
        Assert.Contains(cmp.Findings, f => f.Code == "BTreeMissingEntry");
    }

    [Fact]
    public void Synthetic_mutator_c_flipped_index_key_byte_fails_VerifyStandalone_with_BTreeKeyMismatch()
    {
        byte[] oracle = Bytes(Ado1bMain);
        byte[] mutated = (byte[])oracle.Clone();
        FormatDescriptor d = FormatDescriptor.Jet4Family;
        NativeImageReport report = NativeImageInspector.VerifyStandalone(mutated, d);
        Assert.True(report.IsValid);

        InspectedTable table = report.UserTables.First(t => t.Definition.PhysicalIndexes.Count > 0 && t.Rows.Count >= 2);
        PhysicalIndex phys = table.Definition.PhysicalIndexes[0];
        int rootOffset = (int)(phys.RootPage * (long)d.PageSize);
        IndexPage ip = IndexPages.Decode(mutated.AsSpan(rootOffset, d.PageSize), d, out _)!;
        Assert.True(ip.IsLeaf && ip.Count >= 2);
        byte[][] entries = IndexPages.Entries(ip);
        // Flip a key byte in the first entry while preserving strict sort order or flipping a low non-order-breaking bit.
        // Entry 0's first byte after prefix or last key byte: flip bit 0 of the byte before the 4-byte RID trailer.
        int lastKeyByte = entries[0].Length - 5;
        entries[0][lastKeyByte] ^= 0x01;
        // Re-sort or ensure order stays valid if needed; check order first:
        if (IndexKeys.Compare(entries[0], entries[1]) >= 0)
        {
            entries[0][lastKeyByte] ^= 0x02;
        }
        Assert.True(IndexPages.TryWriteEntries(mutated.AsSpan(rootOffset, d.PageSize), entries, prefixLength: 0, d, out string? fail), fail);

        NativeImageReport bad = NativeImageInspector.VerifyStandalone(mutated, d);
        Assert.False(bad.IsValid);
        Assert.Contains(bad.Findings, f => f.View == StructuralView.BTreeIndexes && f.Code == "BTreeKeyMismatch");
    }

    [Fact]
    public void Synthetic_mutator_d_allocation_corruption_live_page_marked_free_and_double_owned()
    {
        byte[] oracle = Bytes(Ado1bMain);
        FormatDescriptor d = FormatDescriptor.Jet4Family;
        NativeImageReport report = NativeImageInspector.VerifyStandalone(oracle, d);
        Assert.True(report.IsValid);

        // (1) Live data page marked free in Page 1 global usage map.
        InspectedTable table = report.UserTables.First(t => t.Rows.Count > 0);
        uint livePage = table.Rows[0].Root.Page;
        byte[] markedFree = (byte[])oracle.Clone();
        Assert.True(MapPages.TryInlineBit(markedFree.AsSpan(d.PageSize, d.PageSize), d.Map.GlobalFreeSlot, livePage, d, out int bitOff, out byte bitMask, out string? fail), fail);
        markedFree[d.PageSize + bitOff] |= bitMask;

        NativeImageReport freeReport = NativeImageInspector.VerifyStandalone(markedFree, d);
        Assert.False(freeReport.IsValid);
        Assert.Contains(freeReport.Findings, f => f.View == StructuralView.AllocationAndOpaque && f.Code == "AllocationLivePageMarkedFree");

        // (2) Double-owned page claimed by two tables' OwnedMaps.
        InspectedTable secondTable = report.UserTables.First(t => t.Definition.FirstPage != table.Definition.FirstPage);
        byte[] doubleOwned = (byte[])oracle.Clone();
        int secondMapOffset = (int)(secondTable.Definition.OwnedMap.Page * (long)d.PageSize);
        Assert.True(MapPages.TryInlineBit(doubleOwned.AsSpan(secondMapOffset, d.PageSize), secondTable.Definition.OwnedMap.Row, livePage, d, out int ownOff, out byte ownMask, out string? ownFail), ownFail);
        doubleOwned[secondMapOffset + ownOff] |= ownMask;

        NativeImageReport dblReport = NativeImageInspector.VerifyStandalone(doubleOwned, d);
        Assert.False(dblReport.IsValid);
        Assert.Contains(dblReport.Findings, f => f.View == StructuralView.AllocationAndOpaque && f.Code == "AllocationDoubleOwnedPage");
    }

    [Fact]
    public void Synthetic_mutator_e_dangling_lval_locator_fails_VerifyStandalone()
    {
        byte[] oracle = Bytes(ChangedA2);
        byte[] mutated = (byte[])oracle.Clone();
        FormatDescriptor d = FormatDescriptor.Jet4Family;
        NativeImageReport report = NativeImageInspector.VerifyStandalone(mutated, d);
        Assert.True(report.IsValid);

        // Locate the chained LVAL row in ChangedA2 and point its LVAL RowLocator to an out-of-range page.
        InspectedTable table = report.UserTables.First(t => t.Definition.Columns.Any(c => c.TypeCode is NativeTypes.Memo or NativeTypes.Ole));
        ColumnDescriptor lvCol = table.Definition.Columns.First(c => c.TypeCode is NativeTypes.Memo or NativeTypes.Ole);
        bool mutatedField = false;
        foreach (InspectedRow r in table.Rows)
        {
            int pageOffset = (int)(r.Root.Page * (long)d.PageSize);
            SlotView slot = DataPages.CheckedSlot(mutated.AsSpan(pageOffset, d.PageSize), r.Root.Row, d, out _)!.Value;
            Span<byte> body = mutated.AsSpan(pageOffset + slot.Start, slot.Length);
            if (!RowEnvelope.TryOpen(body, d, out RowEnvelope env, out _))
            {
                continue;
            }
            FieldRead fr = env.ReadField(lvCol, table.Definition.KnownFixedEnd(env.ColumnCount, d));
            if (fr.Outcome != FieldOutcome.Bytes)
            {
                continue;
            }
            LongValuePlan? plan = LongValuePlan.Inspect(body[fr.Start..fr.End], out _);
            if (plan is { Form: LongValueForm.SingleRow or LongValueForm.Chain })
            {
                // Overwrite the 4-byte locator at +4 with page 99999, slot 0.
                new RowLocator(99999, 0).Encode(body.Slice(fr.Start + 4, 4));
                mutatedField = true;
                break;
            }
        }
        Assert.True(mutatedField);

        NativeImageReport bad = NativeImageInspector.VerifyStandalone(mutated, d);
        Assert.False(bad.IsValid);
        Assert.Contains(bad.Findings, f => f.View == StructuralView.AllocationAndOpaque && f.Code == "LvalDanglingLocator");
    }

    [Fact]
    public void Synthetic_mutator_f_mutated_opaque_header_region_fails_VerifyStandalone()
    {
        byte[] oracle = Bytes(FmtEmpty);
        FormatDescriptor d = FormatDescriptor.Jet4Family;

        // Mutate unmasked reserved byte at 0x15 (between version byte and MaskStart 0x18).
        byte[] badReserved = (byte[])oracle.Clone();
        badReserved[0x15] = 0x77;
        NativeImageReport r1 = NativeImageInspector.VerifyStandalone(badReserved, d);
        Assert.False(r1.IsValid);
        Assert.Contains(r1.Findings, f => f.View == StructuralView.AllocationAndOpaque && f.Code == "OpaqueHeaderReservedPrefixNonZero");

        // Mutate post-mask signature byte at 0x9C ("4.0\0").
        byte[] badSig = (byte[])oracle.Clone();
        badSig[DatabaseHeaderEncoder.FormatStringOffset] = (byte)'X';
        NativeImageReport r2 = NativeImageInspector.VerifyStandalone(badSig, d);
        Assert.False(r2.IsValid);
        Assert.Contains(r2.Findings, f => f.View == StructuralView.AllocationAndOpaque && f.Code == "OpaqueHeaderSignatureMismatch");

        // Mutate Jet3 version code (0x14 = 0) -> Jet3Excluded.
        byte[] badJet3 = (byte[])oracle.Clone();
        badJet3[d.Header.Version.Offset] = 0;
        NativeImageReport r3 = NativeImageInspector.VerifyStandalone(badJet3, d);
        Assert.False(r3.IsValid);
        Assert.Contains(r3.Findings, f => f.View == StructuralView.AllocationAndOpaque && f.Code == "OpaqueHeaderProfileRefused");
    }

    [Theory]
    [InlineData("c875186a30d15756bfd03332da860ad60a9f6e14c470d0cf585e5617d8ae08a3", "r-cat-1b-base")]
    [InlineData("cc095f8e207636d049b8d5e8afcff06625121cad872eca665dd1dd4e4779e86a", "r-cat-1b-idx")]
    [InlineData("be06e19621bcda37f44443957e7765d2e0df92472ccdeca0a2b1697704944cc4", "r-cat-1b-props")]
    [InlineData("54d09662048f566a7c2de5f0128cf3b8891a6e0452d18f60ec7a6f247b552616", "r-cat-1b-qd")]
    [InlineData("476bf9ec945ded0309c840bdffcd19ee8d2211039e1674ac4a0b4d5590231587", "r-cat-1b-rel")]
    [InlineData("8130651568b6327971c34d1dfa19cced7db0327f04e7705777be1295f535798c", "r-cplx-rebuild-rb-rich2-accdb")]
    [InlineData("6d3b3e376679e9ccc7dda38b3ba75ffa32463d2f45a48ac5f43e9ff5139384fe", "r-cplx-rebuild-rb-rich2-mdb")]
    [InlineData("e314691a5f9c8ca68bdfe73c3f1b96f7ff82fa049ab1ea16e28598d4c4481fd3", "r-cplx-rebuild-rb-bloat-accdb")]
    [InlineData("a2a0e4a45275ec61bb66b147c54515867a546bbac9f4c4c4f1a1770091fc44e5", "r-cplx-rebuild-rb-bloat-mdb")]
    [InlineData("52e5b58aebdf37d88325330a998618b814cb6faa1b3e7dcc57affca4a07b740c", "r-q43-lval-accdb")]
    [InlineData("4e2bc707070cff64d5e7fd2a35a90a08be178a398dcaf68bd5089af3e5017bf5", "r-q43-lval-mdb")]
    [InlineData("9e6d7fef54d6266aa7de8cd28de98b108ae11210d457fa77a5cf0592330e19e2", "r-q51-compact-src-accdb")]
    [InlineData("4f376a15626af66b80cc2ee702eaf49ad0de1fe46b69bd38bd8825f696921f30", "r-q51-compact-src-mdb")]
    [InlineData("433b610ae464f91cac0b1c0fe1b261b3db57b1e01e0177cd2045591ead422f3a", "r-sort-3-corpus-accdb")]
    [InlineData("3e2357003d810aa2065a6ce8ab49034dae83b23885abdeeacca3619087bccc0c", "r-sort-3-corpus-mdb")]
    [InlineData("2ec61b52fa5353786532ef390bd5b77c0b25c9d08a7911089640429ea8dde627", "r-sort-3-nums-accdb")]
    [InlineData("e1fbbfadbb0efa0bbd5eacb402f97b7ae1477130c1a76a1d9ecfd7aace7f79d0", "r-sort-3-nums-mdb")]
    [InlineData("2d6aaa96fc19907e35fd6f4aec902fadd895345b74eac46955089e05ec8f83f6", "r-sort-3b-locale-general-mdb")]
    [InlineData("b3d92d52ac8e5ec84585b25d656969a06c0eda71bbdadfe9244a637a4f54c606", "r-fmt-1-accdb-bigint")]
    [InlineData("434dad97c7467e3f184605cdf99af3b007d2a99fa8ab8f4c892c8484a8dbcad3", "r-fmt-1-accdb-calculated")]
    [InlineData("dd114816e817de98fc5378b765bf543836b73e3d41e88b2645ef3f2de85c4a1f", "r-fmt-1-accdb-datetime2")]
    [InlineData("3b6017b13069230351473bb73f11057788686aa038fad3195ccbd35693472b03", "r-fmt-1-accdb-decimal")]
    [InlineData("9eb0cca7fcb3a5d6269d2225d7168b541d526732579c6e4062579c9f90663be6", "r-fmt-1-accdb-renamed-dropped")]
    [InlineData("596d2a937dc6c99a4797b20eab39a2473973a65aa2c7e5885230c18b0c352ea0", "r-fmt-2-pres-1-world-accdb")]
    [InlineData("0e8c663199f5d60f859bd2fee936b2235455bbbaf4cade1f9b68f9e2f093532d", "r-fmt-2-pres-1-world-mdb")]
    [InlineData("d48d70496a9558d99a010792456ee05208f3c019d853c64818df5f513ca11a47", "r-q37-props-accdb")]
    [InlineData("68629049f2f5b868afc17978f19153e4b68ed4dbb599e13b5ea96b8aaa04c813", "r-q37-props-mdb")]
    [InlineData("f4232ac752cc4e2355b57df308a327468c52dc4545a1af050baaf1ed173d5f0a", "r-def-cat-txn-lksrc-accdb")]
    [InlineData("33654d2b5a9d2a6d651965e2483f36feed41eccde4b0482c30439060cfd8fee0", "r-def-cat-txn-lksrc-mdb")]
    public void Real_diverse_native_fixtures_pass_VerifyStandalone(string sha, string label)
    {
        NativeImageReport report = NativeImageInspector.VerifyStandalone(Bytes(sha));
        foreach (StructuralFinding f in report.Findings)
        {
            output.WriteLine($"{label}: [{f.Severity}] {f.View}/{f.Code} at {f.Path}: {f.Message}");
        }
        Assert.True(report.IsValid, $"{label}: {string.Join("; ", report.Findings.Select(f => $"{f.Code}@{f.Path}: {f.Message}"))}");
    }

    [Fact]
    public void Non_general_collation_fixture_validates_recorded_German_and_emits_unresolved_for_unrecorded_char()
    {
        // evidence/r-sort-3/compact-accdb-to-accdb-german (067c40ba) proves all characters in 6724a04c (r-sort-3b-locale-german, 1031/0)
        // encode via GeneralLegacy, so 6724a04c passes cleanly; mutating '漢' (U+6F22) in the row payload to unrecorded U+05D0
        // resolves honestly as NotModelled.SortOrder (Unresolved), never a false BTreeKeyEncodeFailed Fault.
        byte[] german = Bytes("6724a04ce9fdd8012863119d239a22aeca39032908d1091dc7811d27cfb07296");
        NativeImageReport report = NativeImageInspector.VerifyStandalone(german);
        Assert.True(report.IsValid, string.Join("; ", report.Findings.Select(f => $"{f.Code}@{f.Path}: {f.Message}")));

        byte[] unrecordedGerman = (byte[])german.Clone();
        InspectedTable tTable = report.UserTables.Single(t => t.Entry.Name == "T");
        int hanRowIdx = tTable.Rows.ToList().FindIndex(r => r.Values.Any(v => v.Kind == NativeKind.Text && v.Text == "漢"));
        Assert.True(hanRowIdx >= 0);
        RowId hanRid = tTable.Rows[hanRowIdx].Root;
        FormatDescriptor d = FormatDescriptor.Jet4Family;
        int pageOff = (int)(hanRid.Page * (long)d.PageSize);
        SlotView slot = DataPages.CheckedSlot(unrecordedGerman.AsSpan(pageOff, d.PageSize), hanRid.Row, d, out _)!.Value;
        Span<byte> rowSpan = unrecordedGerman.AsSpan(pageOff + slot.Start, slot.Length);
        int hanPos = rowSpan.IndexOf(new byte[] { 0x22, 0x6F });
        Assert.True(hanPos >= 0);
        rowSpan[hanPos] = 0xD0;
        rowSpan[hanPos + 1] = 0x05;

        NativeImageReport unresolvedReport = NativeImageInspector.VerifyStandalone(unrecordedGerman, d);
        Assert.False(unresolvedReport.IsValid);
        Assert.DoesNotContain(unresolvedReport.Findings, f => f.Severity == StructuralSeverity.Fault);
        Assert.Contains(unresolvedReport.Findings, f => f.Severity == StructuralSeverity.Unresolved && f.Code == "NotModelled.SortOrder");
    }

    [Theory]
    [InlineData(FileFormat.Jet4)]
    [InlineData(FileFormat.Ace2007)]
    public void Synthesized_empty_databases_pass_VerifyStandalone(FileFormat format)
    {
        var ts = DateTime.SpecifyKind(new DateTime(2026, 12, 1), DateTimeKind.Utc);
        NewDatabaseRequest request = format == FileFormat.Jet4 ? NewDatabaseRequest.Jet4MdbGeneral(ts) : NewDatabaseRequest.AccdbGeneral(ts);
        byte[] bytes = NewDatabaseSynthesizer.SynthesizeImage(request);
        NativeImageReport report = NativeImageInspector.VerifyStandalone(bytes);
        Assert.True(report.IsValid, string.Join("; ", report.Findings.Select(f => $"{f.Code}@{f.Path}: {f.Message}")));
    }

    [Fact]
    public void Calls_structural_rule_matches_compacted_image_while_calls_trace_mismatches()
    {
        Assert.Equal("calls.trace@14", CallTraceComparison.Rule.Key);
        Assert.Equal("calls.structural@2", CallTraceComparison.StructuralRule.Key);

        byte[] oracleDb = Bytes(Ado1bMain);
        CompactResult compacted = DatabaseCompactor.Compact(oracleDb, new CompactRequest(FileFormat.Ace2007, CreationDateBits: BitConverter.DoubleToUInt64Bits(new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc).ToOADate())));
        Assert.True(compacted.Succeeded, compacted.Detail);
        byte[] candidateDb = compacted.Image!;
        Assert.False(oracleDb.AsSpan().SequenceEqual(candidateDb));

        string oracleSha = Convert.ToHexStringLower(SHA256.HashData(oracleDb));
        string candidateSha = Convert.ToHexStringLower(SHA256.HashData(candidateDb));

        Capture oracleCapture = CaptureWithOutput("oracle", "out.accdb", oracleSha, oracleDb.Length);
        Capture candidateCapture = CaptureWithOutput("cand", "out.accdb", candidateSha, candidateDb.Length);

        ComparisonRecord strictTrace = CallTraceComparison.Compare(
            "structural-case",
            "oracle.a1",
            oracleCapture,
            "cand.a1",
            candidateCapture,
            candidateModule: null,
            CallTraceComparison.Rule,
            oracleFiles: sha => sha == oracleSha ? oracleDb : null,
            candidateFiles: sha => sha == candidateSha ? candidateDb : null);

        Assert.Equal(CallTraceComparison.Rule.Key, strictTrace.Rule);
        Assert.Equal(ComparisonStatus.Mismatched, strictTrace.Status);
        Assert.Equal("files", strictTrace.FirstDifference?.Kind);

        ComparisonRecord structural = CallTraceComparison.Compare(
            "structural-case",
            "oracle.a1",
            oracleCapture,
            "cand.a1",
            candidateCapture,
            candidateModule: null,
            CallTraceComparison.StructuralRule,
            oracleFiles: sha => sha == oracleSha ? oracleDb : null,
            candidateFiles: sha => sha == candidateSha ? candidateDb : null);

        Assert.Equal(CallTraceComparison.StructuralRule.Key, structural.Rule);
        Assert.Equal(ComparisonStatus.Matched, structural.Status);
        Assert.Contains(structural.Notes, n => n.Contains(CallTraceComparison.StructuralNormalization, StringComparison.Ordinal));
    }

    [Fact]
    public void Calls_structural_rule_fails_on_structural_corruption_and_call_mismatch()
    {
        byte[] oracleDb = Bytes(Ado1bMdb);
        byte[] corruptedDb = (byte[])oracleDb.Clone();
        NativeImageReport report = NativeImageInspector.VerifyStandalone(corruptedDb);
        InspectedTable table = report.UserTables.First(t => t.Rows.Count > 0 && t.Definition.Columns.Any(c => c.TypeCode == NativeTypes.Long && c.IsFixed));
        ColumnDescriptor longCol = table.Definition.Columns.First(c => c.TypeCode == NativeTypes.Long && c.IsFixed);
        FormatDescriptor d = FormatDescriptor.Jet4Family;
        int pageOffset = (int)(table.Rows[0].Root.Page * (long)d.PageSize);
        SlotView slot = DataPages.CheckedSlot(corruptedDb.AsSpan(pageOffset, d.PageSize), table.Rows[0].Root.Row, d, out _)!.Value;
        corruptedDb[pageOffset + slot.Start + d.Row.FixedBase + longCol.FixedOffset] ^= 0x01;

        string oracleSha = Convert.ToHexStringLower(SHA256.HashData(oracleDb));
        string corruptedSha = Convert.ToHexStringLower(SHA256.HashData(corruptedDb));

        ComparisonRecord badFile = CallTraceComparison.Compare(
            "corrupted-file-case",
            "oracle.a1",
            CaptureWithOutput("oracle", "db.mdb", oracleSha, oracleDb.Length),
            "cand.a1",
            CaptureWithOutput("cand", "db.mdb", corruptedSha, corruptedDb.Length),
            candidateModule: null,
            CallTraceComparison.StructuralRule,
            oracleFiles: sha => sha == oracleSha ? oracleDb : null,
            candidateFiles: sha => sha == corruptedSha ? corruptedDb : null);

        Assert.Equal(ComparisonStatus.Mismatched, badFile.Status);
        Assert.Equal("files", badFile.FirstDifference?.Kind);
        Assert.Contains(badFile.Notes, n => n.Contains(CallTraceComparison.StructuralNormalization, StringComparison.Ordinal));

        // Call-level error mismatch still fails even under calls.structural@2.
        ComparisonRecord badCall = CallTraceComparison.Compare(
            "bad-call-case",
            "oracle.a1",
            CaptureWithOutput("oracle", "db.mdb", oracleSha, oracleDb.Length, hresult: "0x00000000"),
            "cand.a1",
            CaptureWithOutput("cand", "db.mdb", oracleSha, oracleDb.Length, hresult: "0x80020009"),
            candidateModule: null,
            CallTraceComparison.StructuralRule,
            oracleFiles: sha => sha == oracleSha ? oracleDb : null,
            candidateFiles: sha => sha == oracleSha ? oracleDb : null);

        Assert.Equal(ComparisonStatus.Mismatched, badCall.Status);
        Assert.Equal("call", badCall.FirstDifference?.Kind);
    }

    [Fact]
    public void View2_multiset_comparison_breaks_digest_collisions_by_canonical_bytes()
    {
        byte[] oracle = Bytes(ChangedA2);
        byte[] mutated = (byte[])oracle.Clone();
        NativeImageReport report = NativeImageInspector.VerifyStandalone(mutated);
        Assert.True(report.IsValid);

        // Using a constant 0 digest forces every row into the same hash bucket, exercising the §13 byte-comparison tie-breaker.
        NativeImageVerdict same = NativeImageComparison.Compare(oracle, oracle, digest: _ => 42UL);
        Assert.Equal(ComparisonStatus.Matched, same.Status);

        InspectedTable table = report.UserTables.First(t => t.Rows.Count > 0 && t.Definition.Columns.Any(c => c.TypeCode == NativeTypes.Long && c.IsFixed));
        ColumnDescriptor longCol = table.Definition.Columns.First(c => c.TypeCode == NativeTypes.Long && c.IsFixed);
        FormatDescriptor d = FormatDescriptor.Jet4Family;
        int pageOffset = (int)(table.Rows[0].Root.Page * (long)d.PageSize);
        SlotView slot = DataPages.CheckedSlot(mutated.AsSpan(pageOffset, d.PageSize), table.Rows[0].Root.Row, d, out _)!.Value;
        mutated[pageOffset + slot.Start + d.Row.FixedBase + longCol.FixedOffset] ^= 0x01;

        NativeImageVerdict diff = NativeImageComparison.Compare(oracle, mutated, d, digest: _ => 42UL);
        Assert.Equal(ComparisonStatus.Mismatched, diff.Status);
        Assert.Contains(diff.Findings, f => f.View == StructuralView.LogicalRows);
    }

    [Fact]
    public void Compare_detects_querydef_and_relation_schema_differences()
    {
        byte[] withQueries = Bytes(CatQueries);
        byte[] withoutQueries = Bytes(CatEmpty);
        NativeImageVerdict qDiff = NativeImageComparison.Compare(withQueries, withoutQueries);
        Assert.Equal(ComparisonStatus.Mismatched, qDiff.Status);
        Assert.Contains(qDiff.Findings, f => f.View == StructuralView.CatalogAndSchema && f.Code.StartsWith("Schema", StringComparison.Ordinal));

        byte[] withRels = Bytes("476bf9ec945ded0309c840bdffcd19ee8d2211039e1674ac4a0b4d5590231587"); // r-cat-1b-rel
        byte[] baseNoRel = Bytes("c875186a30d15756bfd03332da860ad60a9f6e14c470d0cf585e5617d8ae08a3"); // r-cat-1b-base
        NativeImageVerdict rDiff = NativeImageComparison.Compare(withRels, baseNoRel);
        Assert.Equal(ComparisonStatus.Mismatched, rDiff.Status);
        Assert.Contains(rDiff.Findings, f => f.View == StructuralView.CatalogAndSchema && f.Code == "SchemaMissingRelation");
    }

    [Fact]
    public void Failed_ddl_rollback_fixture_detects_stale_catalog_rowcount()
    {
        // r-cplx-rebuild-rb-rich-mdb failed DDL mid-execution; VerifyStandalone flags ACE's stale MSysObjects/MSysACEs
        // RowCount when RequireExactTableDefRowCount is true, and records it as an informational note when false.
        byte[] bytes = Bytes("08fa09985711660d4c8492455bd5cb5ffadc96a062b5bf2ed41a7ca6c54d6fd7");

        NativeImageReport relaxed = NativeImageInspector.VerifyStandalone(bytes);
        Assert.True(relaxed.IsValid, string.Join("; ", relaxed.Findings.Select(f => $"{f.Code}@{f.Path}: {f.Message}")));
        Assert.Contains(relaxed.Notes, n => n.Contains("SchemaRowCountMismatch", StringComparison.Ordinal));

        NativeImageReport strict = NativeImageInspector.VerifyStandalone(bytes, options: NativeImageInspectionOptions.Strict);
        Assert.False(strict.IsValid);
        Assert.Contains(strict.Findings, f => f.View == StructuralView.CatalogAndSchema && f.Code == "SchemaRowCountMismatch");

        // r-str-ado-act/create-ado3-accdb intermediate ACE capture with stale TableDef.RowCount passes relaxed inspection.
        NativeImageReport ado3 = NativeImageInspector.VerifyStandalone(Bytes("64cd6881b60bf53773e28a4af30ef2063023c078713261ff8a23fc15bf50487a"));
        Assert.True(ado3.IsValid, string.Join("; ", ado3.Findings.Select(f => $"{f.Code}@{f.Path}: {f.Message}")));
    }

    [Fact]
    public void Cli_options_and_commands_wire_structural_rule_and_inspect_image()
    {
        // Program.ResolveComparisonRule
        Assert.Equal(CallTraceComparison.Rule.Key, Oracle.Runner.Program.ResolveComparisonRule(Options.Parse([])).Key);
        Assert.Equal(CallTraceComparison.Rule.Key, Oracle.Runner.Program.ResolveComparisonRule(Options.Parse(["--rule", "calls.trace"])).Key);
        Assert.Equal(CallTraceComparison.StructuralRule.Key, Oracle.Runner.Program.ResolveComparisonRule(Options.Parse(["--rule", "calls.structural"])).Key);
        Assert.Throws<ArgumentException>(() => Oracle.Runner.Program.ResolveComparisonRule(Options.Parse(["--rule", "unknown.rule"])));

        byte[] source = Bytes(Ado1bMain);
        CompactResult compacted = DatabaseCompactor.Compact(source, new CompactRequest(FileFormat.Ace2007, CreationDateBits: BitConverter.DoubleToUInt64Bits(new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc).ToOADate())));
        Assert.True(compacted.Succeeded);
        byte[] rebuilt = compacted.Image!;

        // FileCompareCommand.ShowFileVerdict with and without --structural
        Assert.False(Oracle.Runner.Program.ShowFileVerdict("strict-clock-only", source, rebuilt, identical: false, structural: false));
        Assert.True(Oracle.Runner.Program.ShowFileVerdict("structural", source, rebuilt, identical: false, structural: true));

        // InspectImageCommand.Run on valid & damaged temp files
        string dir = Path.Combine(Path.GetTempPath(), "calcdb-inspect-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string goodPath = Path.Combine(dir, "good.accdb");
            string badPath = Path.Combine(dir, "bad.accdb");
            File.WriteAllBytes(goodPath, source);
            byte[] bad = (byte[])source.Clone();
            bad[DatabaseHeaderEncoder.FormatStringOffset] = (byte)'Z';
            File.WriteAllBytes(badPath, bad);

            var store = new JobStore(dir);
            Assert.Equal(0, InspectImageCommand.Run(store, Options.Parse(["--path", goodPath])));
            Assert.Equal(1, InspectImageCommand.Run(store, Options.Parse(["--path", badPath])));

            // --strict-row-count flags stale TableDef.RowCount on r-cplx-rebuild-rb-rich-mdb while default passes.
            string stalePath = Path.Combine(dir, "stale-rowcount.mdb");
            File.WriteAllBytes(stalePath, Bytes("08fa09985711660d4c8492455bd5cb5ffadc96a062b5bf2ed41a7ca6c54d6fd7"));
            Assert.Equal(0, InspectImageCommand.Run(store, Options.Parse(["--path", stalePath])));
            Assert.Equal(1, InspectImageCommand.Run(store, Options.Parse(["--path", stalePath, "--strict-row-count"])));

            // FileCompare --expected --actual --structural vs without --structural
            File.WriteAllBytes(Path.Combine(dir, "rebuilt.accdb"), rebuilt);
            Assert.Equal(1, Oracle.Runner.Program.FileCompare(store, Options.Parse(["--expected", goodPath, "--actual", Path.Combine(dir, "rebuilt.accdb")]), dir));
            Assert.Equal(0, Oracle.Runner.Program.FileCompare(store, Options.Parse(["--expected", goodPath, "--actual", Path.Combine(dir, "rebuilt.accdb"), "--structural"]), dir));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Encrypted_and_cfbf_databases_emit_NotModelled_Encryption_Unresolved_without_false_faults()
    {
        // Plain control passes standalone.
        NativeImageReport plain = NativeImageInspector.VerifyStandalone(Bytes("54628728f059907da98964f71aea686192e5959cf03db9807be92d465725c500"));
        Assert.True(plain.IsValid);

        // Passwordless Jet 4 dbEncrypt (Option=66, r-enc-link/create-enc-mdb-enc) authenticates with null password
        // and passes all 4 structural views without requiring opts.Passwords (BUG-CRB-022).
        byte[] encMdb = Bytes("20f88681b4ca4259276d3c1ca6dfece582a0ec48b44f81b5fff3bb98b2c293cf");
        NativeImageReport encReport = NativeImageInspector.VerifyStandalone(encMdb);
        Assert.True(encReport.IsValid, string.Join("; ", encReport.Findings.Select(f => $"{f.Code}@{f.Path}: {f.Message}")));
        Assert.Contains("decrypted-image (Jet4Encrypted)", encReport.Notes);

        NativeImageVerdict encVerdict = NativeImageComparison.Compare(encMdb, encMdb);
        Assert.Equal(ComparisonStatus.Matched, encVerdict.Status);

        // Password-protected encrypted MDB (r-enc-link/create-enc-mdb-pwd) resolves as Unresolved without false Faults
        // when no matching password is supplied.
        byte[] pwdMdb = Bytes("c396c631ea52e500d8de33bb4281f463f89886571eb084ff1510bca217174908");
        NativeImageReport pwdReport = NativeImageInspector.VerifyStandalone(pwdMdb);
        Assert.False(pwdReport.IsValid);
        Assert.DoesNotContain(pwdReport.Findings, f => f.Severity == StructuralSeverity.Fault);
        Assert.Contains(pwdReport.Findings, f => f.Severity == StructuralSeverity.Unresolved && f.Code == "NotModelled.Encryption");

        NativeImageVerdict pwdVerdict = NativeImageComparison.Compare(pwdMdb, pwdMdb);
        Assert.Equal(ComparisonStatus.Unresolved, pwdVerdict.Status);

        // CFBF-wrapped encrypted ACCDB magic D0 CF 11 E0 A1 B1 1A E1 emits NotModelled.Encryption (Unresolved).
        byte[] cfbf = new byte[FormatDescriptor.Jet4Family.PageSize * 2];
        new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 }.CopyTo(cfbf, 0);
        NativeImageReport cfbfReport = NativeImageInspector.VerifyStandalone(cfbf);
        Assert.False(cfbfReport.IsValid);
        Assert.DoesNotContain(cfbfReport.Findings, f => f.Severity == StructuralSeverity.Fault);
        Assert.Contains(cfbfReport.Findings, f => f.Severity == StructuralSeverity.Unresolved && f.Code == "NotModelled.Encryption");
    }

    [Fact]
    public void Structural_rule_includes_kept_read_clock_normalization_and_CompareStops_maps_Unresolved()
    {
        Assert.Contains(CallTraceComparison.StructuralRule.Normalizations, n => n.Name == CallTraceComparison.ClockNormalization);
        Assert.Contains(CallTraceComparison.StructuralRule.Normalizations, n => n.Name == CallTraceComparison.StructuralNormalization);
        Assert.Equal("(unresolved)", CompareStops.UnresolvedStop);
    }

    [Fact]
    public void Calls_structural_rule_normalizes_HandleEvent_kept_reads_outside_clock_fields()
    {
        // Two native repeats created at different timestamps (FmtEmpty vs CatEmpty) plus a compacted output file:
        // HandleEvent page-0 nativeRead differs only in ACE clock fields, and FilesEvent differs physically but matches structurally.
        byte[] db1 = Bytes(FmtEmpty);
        byte[] db2 = Bytes(CatEmpty);
        CompactResult compacted = DatabaseCompactor.Compact(db2, new CompactRequest(FileFormat.Ace2007, CreationDateBits: BitConverter.DoubleToUInt64Bits(new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc).ToOADate())));
        Assert.True(compacted.Succeeded);
        byte[] compactedDb = compacted.Image!;

        string sha1 = Convert.ToHexStringLower(SHA256.HashData(db1));
        string compactedSha = Convert.ToHexStringLower(SHA256.HashData(compactedDb));
        byte[] page0A = db1[..4096];
        byte[] page0B = db2[..4096];
        Assert.False(page0A.AsSpan().SequenceEqual(page0B));

        Capture oracle = CaptureWithOutputAndKeptRead("oracle", "out.accdb", sha1, db1.Length, page0A);
        Capture candidate = CaptureWithOutputAndKeptRead("cand", "out.accdb", compactedSha, compactedDb.Length, page0B);

        ComparisonRecord verdict = CallTraceComparison.Compare(
            "kept-read-structural-case",
            "oracle.a1",
            oracle,
            "cand.a1",
            candidate,
            candidateModule: null,
            CallTraceComparison.StructuralRule,
            oracleFiles: sha => sha == sha1 ? db1 : null,
            candidateFiles: sha => sha == compactedSha ? compactedDb : null);

        Assert.Equal(ComparisonStatus.Matched, verdict.Status);
        Assert.Contains(verdict.Notes, n => n.Contains(CallTraceComparison.ClockNormalization, StringComparison.Ordinal));
        Assert.Contains(verdict.Notes, n => n.Contains(CallTraceComparison.StructuralNormalization, StringComparison.Ordinal));
    }

    [Fact]
    public void Calls_structural_rule_verifies_candidate_standalone_when_oracle_bytes_not_retained_and_CompareStops_classifies()
    {
        byte[] cleanCandidate = Bytes(ChangedA2);
        string oracleSha = new string('a', 64);
        string cleanSha = Convert.ToHexStringLower(SHA256.HashData(cleanCandidate));

        Capture oracleCapture = CaptureWithOutput("oracle", "out.accdb", oracleSha, cleanCandidate.Length + 4096);
        Capture cleanCandCapture = CaptureWithOutput("cand", "out.accdb", cleanSha, cleanCandidate.Length);

        ComparisonRecord cleanRecord = CallTraceComparison.Compare(
            "no-oracle-clean",
            "oracle.a1",
            oracleCapture,
            "cand.a1",
            cleanCandCapture,
            candidateModule: null,
            CallTraceComparison.StructuralRule,
            oracleFiles: _ => null,
            candidateFiles: sha => sha == cleanSha ? cleanCandidate : null);

        // Must NEVER fake Matched when oracle bytes were not retained.
        Assert.Equal(ComparisonStatus.Mismatched, cleanRecord.Status);
        Assert.Equal("files", cleanRecord.FirstDifference?.Kind);
        Assert.Contains("candidate-valid-standalone; oracle bytes not retained", cleanRecord.FirstDifference?.Actual, StringComparison.Ordinal);
        Assert.Contains(cleanRecord.Notes, n => n.Contains("candidate-valid-standalone; oracle bytes not retained", StringComparison.Ordinal));

        CompareSet.Entry cleanEntry = CompareSet.FromComparison("f-test", cleanRecord, oracleCapture);
        (string cleanStop, string? cleanDetail) = CompareStops.ClassifyFromInvokes(
            CompareStops.ParseFirstDifference(cleanEntry.First), [], cleanEntry.First);
        Assert.Equal(CompareStops.FileDiffNoOracleBytesStop, cleanStop);
        Assert.Equal("candidate-valid-standalone; oracle bytes not retained", cleanDetail);

        // Damaged candidate with missing oracle bytes must surface structural fault and classify as (file-diff:structural-fault).
        byte[] damagedCandidate = (byte[])cleanCandidate.Clone();
        damagedCandidate[DatabaseHeaderEncoder.FormatStringOffset] = (byte)'X';
        string damagedSha = Convert.ToHexStringLower(SHA256.HashData(damagedCandidate));
        Capture damagedCandCapture = CaptureWithOutput("cand-bad", "out.accdb", damagedSha, damagedCandidate.Length);

        ComparisonRecord damagedRecord = CallTraceComparison.Compare(
            "no-oracle-damaged",
            "oracle.a1",
            oracleCapture,
            "cand-bad.a1",
            damagedCandCapture,
            candidateModule: null,
            CallTraceComparison.StructuralRule,
            oracleFiles: _ => null,
            candidateFiles: sha => sha == damagedSha ? damagedCandidate : null);

        Assert.Equal(ComparisonStatus.Mismatched, damagedRecord.Status);
        Assert.Equal("files", damagedRecord.FirstDifference?.Kind);
        Assert.Contains("OpaqueHeaderSignatureMismatch", damagedRecord.FirstDifference?.Actual, StringComparison.Ordinal);
        Assert.Contains(damagedRecord.Notes, n => n.Contains("OpaqueHeaderSignatureMismatch", StringComparison.Ordinal));

        CompareSet.Entry damagedEntry = CompareSet.FromComparison("f-test", damagedRecord, oracleCapture);
        (string damagedStop, string? damagedDetail) = CompareStops.ClassifyFromInvokes(
            CompareStops.ParseFirstDifference(damagedEntry.First), [], damagedEntry.First);
        Assert.Equal(CompareStops.FileDiffStructuralFaultStop, damagedStop);
        Assert.Contains("OpaqueHeaderSignatureMismatch", damagedDetail, StringComparison.Ordinal);

        // Two-sided structural fault also classifies as (file-diff:structural-fault).
        ComparisonRecord pairFaultRecord = CallTraceComparison.Compare(
            "pair-fault",
            "oracle.a1",
            CaptureWithOutput("oracle", "out.accdb", cleanSha, cleanCandidate.Length),
            "cand-bad.a1",
            damagedCandCapture,
            candidateModule: null,
            CallTraceComparison.StructuralRule,
            oracleFiles: sha => sha == cleanSha ? cleanCandidate : null,
            candidateFiles: sha => sha == damagedSha ? damagedCandidate : null);

        CompareSet.Entry pairFaultEntry = CompareSet.FromComparison("f-test", pairFaultRecord, oracleCapture);
        (string pairStop, string? pairDetail) = CompareStops.ClassifyFromInvokes(
            CompareStops.ParseFirstDifference(pairFaultEntry.First), [], pairFaultEntry.First);
        Assert.Equal(CompareStops.FileDiffStructuralFaultStop, pairStop);
        Assert.Contains("OpaqueHeaderSignatureMismatch", pairDetail, StringComparison.Ordinal);
    }

    [Fact]
    public void Runner_auto_keeps_candidate_files_and_detects_pruned_outputs_for_structural_rule()
    {
        Assert.False(Oracle.Runner.Program.ShouldKeepCandidateFiles(Options.Parse([]), CallTraceComparison.Rule));
        Assert.True(Oracle.Runner.Program.ShouldKeepCandidateFiles(Options.Parse(["--keep-candidate-files"]), CallTraceComparison.Rule));
        Assert.True(Oracle.Runner.Program.ShouldKeepCandidateFiles(Options.Parse([]), CallTraceComparison.StructuralRule));

        string dir = Path.Combine(Path.GetTempPath(), "calcdb-prune-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var store = new JobStore(dir);
            var retained = new ArtifactStore(Path.Combine(dir, "retained"), Path.Combine(dir, "cas"));
            string attemptId = "test.a1";
            string attemptDir = store.AttemptDirectory(attemptId);
            string artifactRel = "artifacts/output_out.accdb";
            string artifactPath = Path.Combine(attemptDir, artifactRel);
            Directory.CreateDirectory(Path.GetDirectoryName(artifactPath)!);
            File.WriteAllBytes(artifactPath, [1, 2, 3, 4]);
            string sha = Hashing.Sha256File(artifactPath);

            var manifest = new CaptureManifest
            {
                AttemptId = attemptId,
                Token = "test",
                QuestionKey = "qk1-test",
                WorkerGeneration = 1,
                Execution = Execution.ReturnedSuccess,
                Capture = "Complete",
                Problems = [],
                Artifacts = [new ArtifactRef("output:out.accdb", "output-file", artifactRel, 4, sha)],
                Owner = new OwnerReport { Ownership = "test" },
                SealedUtc = DateTimeOffset.UtcNow,
            };

            Assert.False(Oracle.Runner.Program.NeedsRerunBecausePruned(store, retained, manifest));
            File.Delete(artifactPath);
            Assert.True(Oracle.Runner.Program.NeedsRerunBecausePruned(store, retained, manifest));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void QueryRowsSignature_normalizes_attribute_group_order_while_preserving_within_attribute_order()
    {
        RowId dummy = default;
        var creationOrder = new List<QueryRow>
        {
            new(dummy, 1, 0x00, null, 0, null, null, null, [0, 0, 0, 1]),
            new(dummy, 1, 0xFF, null, null, null, null, null, [0, 0, 0, 1]),
            new(dummy, 1, 0x06, "ID", 0, null, null, null, [0, 0, 0, 1]),
            new(dummy, 1, 0x06, "S", 0, null, null, null, [0, 0, 0, 2]),
            new(dummy, 1, 0x05, null, null, null, "T", null, [0, 0, 0, 1]),
            new(dummy, 1, 0x0B, "ID", null, null, null, null, [0, 0, 0, 1]),
        };
        var compactOrder = new List<QueryRow>
        {
            new(dummy, 1, 0x00, null, 0, null, null, null, [0, 0, 0, 1]),
            new(dummy, 1, 0xFF, null, null, null, null, null, [0, 0, 0, 1]),
            new(dummy, 1, 0x05, null, null, null, "T", null, [0, 0, 0, 1]),
            new(dummy, 1, 0x06, "ID", 0, null, null, null, [0, 0, 0, 1]),
            new(dummy, 1, 0x06, "S", 0, null, null, null, [0, 0, 0, 2]),
            new(dummy, 1, 0x0B, "ID", null, null, null, null, [0, 0, 0, 1]),
        };
        var swappedSameAttr = new List<QueryRow>
        {
            new(dummy, 1, 0x00, null, 0, null, null, null, [0, 0, 0, 1]),
            new(dummy, 1, 0xFF, null, null, null, null, null, [0, 0, 0, 1]),
            new(dummy, 1, 0x05, null, null, null, "T", null, [0, 0, 0, 1]),
            new(dummy, 1, 0x06, "S", 0, null, null, null, [0, 0, 0, 2]),
            new(dummy, 1, 0x06, "ID", 0, null, null, null, [0, 0, 0, 1]),
            new(dummy, 1, 0x0B, "ID", null, null, null, null, [0, 0, 0, 1]),
        };

        Assert.Equal(NativeImageComparison.QueryRowsSignature(creationOrder), NativeImageComparison.QueryRowsSignature(compactOrder));
        Assert.NotEqual(NativeImageComparison.QueryRowsSignature(creationOrder), NativeImageComparison.QueryRowsSignature(swappedSameAttr));
    }

    [Fact]
    public void QueryRowsSignature_normalizes_where_attribute_0x08_lvextra_while_preserving_other_attributes()
    {
        RowId dummy = default;
        var baseline = new List<QueryRow>
        {
            new(dummy, 1, 0x00, null, 0, 1, null, null, [0, 0, 0, 1]),
            new(dummy, 1, 0x01, "Expr", null, 10, null, null, [0, 0, 0, 1]),
            new(dummy, 1, 0x05, null, null, 20, "T", null, [0, 0, 0, 1]),
            new(dummy, 1, 0x06, "ID", 0, 30, null, null, [0, 0, 0, 1]),
            new(dummy, 1, 0x08, "ID = ?", null, 505, null, null, [0, 0, 0, 1]),
            new(dummy, 1, 0xFF, null, null, 40, null, null, [0, 0, 0, 1]),
        };
        var volatileWhereLvExtra = new List<QueryRow>
        {
            new(dummy, 1, 0x00, null, 0, 1, null, null, [0, 0, 0, 1]),
            new(dummy, 1, 0x01, "Expr", null, 10, null, null, [0, 0, 0, 1]),
            new(dummy, 1, 0x05, null, null, 20, "T", null, [0, 0, 0, 1]),
            new(dummy, 1, 0x06, "ID", 0, 30, null, null, [0, 0, 0, 1]),
            new(dummy, 1, 0x08, "ID = ?", null, 718, null, null, [0, 0, 0, 1]),
            new(dummy, 1, 0xFF, null, null, 40, null, null, [0, 0, 0, 1]),
        };

        Assert.Equal(
            NativeImageComparison.QueryRowsSignature(baseline),
            NativeImageComparison.QueryRowsSignature(volatileWhereLvExtra));

        foreach (byte strictAttr in new byte[] { 0x00, 0x01, 0x05, 0x06, 0xFF })
        {
            var modified = new List<QueryRow>(baseline);
            int idx = modified.FindIndex(r => r.Attribute == strictAttr);
            QueryRow orig = modified[idx];
            modified[idx] = orig with { LvExtra = (orig.LvExtra ?? 0) + 1 };
            Assert.NotEqual(
                NativeImageComparison.QueryRowsSignature(baseline),
                NativeImageComparison.QueryRowsSignature(modified));
        }
    }

    [Fact]
    public void Canonical_unnamed_primary_key_names_match_valid_shapes_only_and_CatQueries_compacts_equivalently()
    {
        Assert.True(NativeImageComparison.IsGeneratedUnnamedPrimaryKeyName("Index_01234567_89AB_CDEF"));
        Assert.True(NativeImageComparison.IsGeneratedUnnamedPrimaryKeyName("Index_deadbeef_cafe_babe"));
        Assert.False(NativeImageComparison.IsGeneratedUnnamedPrimaryKeyName("PrimaryKey"));
        Assert.False(NativeImageComparison.IsGeneratedUnnamedPrimaryKeyName("Index_0123456G_89AB_CDEF"));
        Assert.False(NativeImageComparison.IsGeneratedUnnamedPrimaryKeyName("Index_01234567-89AB-CDEF"));
        Assert.False(NativeImageComparison.IsGeneratedUnnamedPrimaryKeyName("Index_01234567_89AB_CDEFF"));

        Assert.True(NativeImageComparison.IsGeneratedUnnamedForeignKeyName("Rel_0F91B47A_D3A7_4189"));
        Assert.True(NativeImageComparison.IsGeneratedUnnamedForeignKeyName("Rel_deadbeef_cafe_babe"));
        Assert.False(NativeImageComparison.IsGeneratedUnnamedForeignKeyName("FK_Dp2"));
        Assert.False(NativeImageComparison.IsGeneratedUnnamedForeignKeyName("Rel_0123456G_89AB_CDEF"));
        Assert.False(NativeImageComparison.IsGeneratedUnnamedForeignKeyName("Rel_01234567-89AB-CDEF"));
        Assert.False(NativeImageComparison.IsGeneratedUnnamedForeignKeyName("Rel_01234567_89AB_CDEFF"));

        byte[] src = Bytes(CatQueries);
        CompactResult compacted = DatabaseCompactor.Compact(src, new CompactRequest(FileFormat.Ace2007, CreationDateBits: BitConverter.DoubleToUInt64Bits(new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc).ToOADate())));
        Assert.True(compacted.Succeeded, compacted.Detail);
        NativeImageVerdict verdict = NativeImageComparison.Compare(src, compacted.Image!);
        Assert.Equal(ComparisonStatus.Matched, verdict.Status);
    }

    [Fact]
    public void Open_database_deferred_global_free_calibration_accepts_ace_mid_session_delete_with_lock_file_and_rejects_closed_or_leaked()
    {
        // Positive control on ACE's own retained open-after-delete bytes (evidence/r-q17-growth/retire-delete-au1-read-open):
        // ACE clears table Au1's OwnedMap/FreeMap for page 110 mid-session while leaving page 110 allocated in page 1 (GlobalUsageMap) until Close().
        string recordPath = Directory.GetFiles(
            Path.Combine(RepoRoot(), "evidence", "r-q17-growth", "retire-delete-au1-read-open"),
            "*.json").Single();
        Capture capture = EvidenceJson.Read<EvidenceRecord>(recordPath).Capture!;
        byte[] openAfterDelete = Bytes("4f42d3faa7c46ac394eaa6c8a62df0cbec4bbf1af93e84ea7f794fb2b98303be");
        foreach (HandleEvent he in capture.Events.OfType<HandleEvent>())
        {
            if (he.Handle == "pg-open-after-delete" && he.Op == "read" && he.Bytes is { Length: > 0 } hex && he.Offset is long offset)
            {
                byte[] patch = Convert.FromHexString(hex);
                patch.CopyTo(openAfterDelete, (int)offset);
            }
        }
        string openSha = Convert.ToHexStringLower(SHA256.HashData(openAfterDelete));
        FilesEvent aceOpenFiles = capture.Events.OfType<FilesEvent>().Single(f => f.Label == "open-after-delete");
        Assert.Equal(aceOpenFiles.Files[0].Sha256, openSha);

        // Standalone Default and Strict (and closed-DB comparison without lock file) remain strict Fault on page 110.
        NativeImageReport strictDefault = NativeImageInspector.VerifyStandalone(openAfterDelete);
        Assert.False(strictDefault.IsValid);
        Assert.Contains(strictDefault.Faults, f => f.Code == "AllocationUnreachableAllocatedPage" && f.Path == "page[110]");

        NativeImageReport strictExplicit = NativeImageInspector.VerifyStandalone(openAfterDelete, options: NativeImageInspectionOptions.Strict);
        Assert.False(strictExplicit.IsValid);
        Assert.Contains(strictExplicit.Faults, f => f.Code == "AllocationUnreachableAllocatedPage" && f.Path == "page[110]");

        // With AllowDeferredGlobalFreeOnOpenDatabase = true, table Au1's OwnedMap-freed page 110 becomes an informational note.
        NativeImageReport openCalibrated = NativeImageInspector.VerifyStandalone(
            openAfterDelete,
            options: new NativeImageInspectionOptions(AllowDeferredGlobalFreeOnOpenDatabase: true));
        Assert.True(openCalibrated.IsValid, string.Join("; ", openCalibrated.Findings.Select(f => $"{f.Code}@{f.Path}: {f.Message}")));
        Assert.Contains(openCalibrated.Notes, n => n.Contains("AllocationUnreachableAllocatedPage (informational, deferred-global-free): page[110]", StringComparison.Ordinal));

        // Negative control 1 (closed image): CallTraceComparison.StructuralRule without companion .laccdb stays strict Fault.
        byte[] cleanBytes = Bytes(ChangedA2);
        string cleanSha = Convert.ToHexStringLower(SHA256.HashData(cleanBytes));
        Capture cleanClosedCapture = CaptureWithOutput("clean-closed", "inputs/db.accdb", cleanSha, cleanBytes.Length);
        Capture openBytesWithoutLock = CaptureWithOutput("no-lock", "inputs/db.accdb", openSha, openAfterDelete.Length);
        ComparisonRecord closedRecord = CallTraceComparison.Compare(
            "closed-no-lock",
            "oracle.a1",
            cleanClosedCapture,
            "cand.a1",
            openBytesWithoutLock,
            candidateModule: null,
            CallTraceComparison.StructuralRule,
            oracleFiles: sha => sha == cleanSha ? cleanBytes : null,
            candidateFiles: sha => sha == openSha ? openAfterDelete : null);
        Assert.Equal(ComparisonStatus.Mismatched, closedRecord.Status);
        Assert.Contains("AllocationUnreachableAllocatedPage", closedRecord.FirstDifference?.Actual ?? "", StringComparison.Ordinal);

        // Positive control (open image): CallTraceComparison.StructuralRule WITH companion .laccdb accepts ACE's open-after-delete bytes.
        Capture openWithLockA = CaptureWithOutputAndLock("open-a", "inputs/db.accdb", openSha, openAfterDelete.Length);
        Capture openWithLockB = CaptureWithOutputAndLock("open-b", "inputs/db.accdb", openSha, openAfterDelete.Length);
        ComparisonRecord openPairRecord = CallTraceComparison.Compare(
            "open-with-lock",
            "oracle.a1",
            openWithLockA,
            "cand.a1",
            openWithLockB,
            candidateModule: null,
            CallTraceComparison.StructuralRule,
            oracleFiles: sha => sha == openSha ? openAfterDelete : null,
            candidateFiles: sha => sha == openSha ? openAfterDelete : null);
        Assert.Equal(ComparisonStatus.Matched, openPairRecord.Status);

        // Negative control 2 (genuinely leaked/corrupt unowned page even while open with .laccdb):
        // Corrupting page 110's Owner to a bogus non-catalog TableDef ID (0x7FFFFFFF) must STILL fail AllocationUnreachableAllocatedPage.
        byte[] leakedPage = (byte[])openAfterDelete.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(leakedPage.AsSpan((110 * 4096) + FormatDescriptor.Jet4Family.DataPage.Owner.Offset, 4), 0x7FFFFFFFu);
        string leakedSha = Convert.ToHexStringLower(SHA256.HashData(leakedPage));

        NativeImageReport leakedOpenReport = NativeImageInspector.VerifyStandalone(
            leakedPage,
            options: new NativeImageInspectionOptions(AllowDeferredGlobalFreeOnOpenDatabase: true));
        Assert.False(leakedOpenReport.IsValid);
        Assert.Contains(leakedOpenReport.Faults, f => f.Code == "AllocationUnreachableAllocatedPage" && f.Path == "page[110]");

        Capture leakedWithLock = CaptureWithOutputAndLock("leaked-lock", "inputs/db.accdb", leakedSha, leakedPage.Length);
        ComparisonRecord leakedRecord = CallTraceComparison.Compare(
            "open-leaked-fault",
            "oracle.a1",
            openWithLockA,
            "cand.a1",
            leakedWithLock,
            candidateModule: null,
            CallTraceComparison.StructuralRule,
            oracleFiles: sha => sha == openSha ? openAfterDelete : null,
            candidateFiles: sha => sha == leakedSha ? leakedPage : null);
        Assert.Equal(ComparisonStatus.Mismatched, leakedRecord.Status);
        Assert.Contains("AllocationUnreachableAllocatedPage", leakedRecord.FirstDifference?.Actual ?? "", StringComparison.Ordinal);
    }

    private static Capture CaptureWithOutputAndLock(string dir, string relPath, string sha256, long length)
    {
        string lockRelPath = Path.ChangeExtension(relPath, relPath.EndsWith(".mdb", StringComparison.OrdinalIgnoreCase) ? ".ldb" : ".laccdb").Replace('\\', '/');
        string lockSha = Convert.ToHexStringLower(SHA256.HashData(new byte[64]));
        Capture baseCap = CaptureWithOutput(dir, relPath, sha256, length);
        FilesEvent filesEvent = (FilesEvent)baseCap.Events[^1];
        var updatedFiles = new FileObservation[]
        {
            filesEvent.Files[0],
            new FileObservation
            {
                RelativePath = lockRelPath,
                Length = 64,
                Sha256 = lockSha,
                ArtifactRole = "lockfile:" + lockRelPath,
            },
        };
        CaptureEvent[] events = [.. baseCap.Events];
        events[^1] = filesEvent with { Label = "open-after-delete", Files = updatedFiles };
        return baseCap with { Events = events };
    }

    private static Capture CaptureWithOutputAndKeptRead(string dir, string relPath, string sha256, long length, byte[] page0Bytes) => new()
    {
        AttemptId = dir + ".a1",
        WorkerGeneration = 1,
        QuestionKey = "qk1-structural-read-test",
        Environment = ((EnvironmentReceipt)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(EnvironmentReceipt)))
            with
        { AttemptDirectory = @"C:\runs\" + dir },
        Events =
        [
            new InvokeEvent { Seq = 1, ProgramPath = "0", Target = "eng", Member = "OpenDatabase", Flags = 1, Args = [], InvokeHresult = "0x00000000" },
            new FilesEvent
            {
                Seq = 2,
                ProgramPath = "1",
                Label = "after-close",
                Files =
                [
                    new FileObservation
                    {
                        RelativePath = relPath,
                        Length = length,
                        Sha256 = sha256,
                        ArtifactRole = "output:" + relPath,
                    },
                ],
            },
            new HandleEvent
            {
                Seq = 3,
                ProgramPath = "2",
                Op = "open",
                Handle = "pg",
                RelativePath = relPath,
                Success = true,
                AtUtc = DateTimeOffset.UtcNow,
            },
            new HandleEvent
            {
                Seq = 4,
                ProgramPath = "3",
                Op = "read",
                Handle = "pg",
                RelativePath = relPath,
                Success = true,
                AtUtc = DateTimeOffset.UtcNow,
                Offset = 0,
                BytesRead = page0Bytes.Length,
                BytesSha256 = Convert.ToHexStringLower(SHA256.HashData(page0Bytes)),
                Bytes = Convert.ToHexStringLower(page0Bytes),
            },
            new HandleEvent
            {
                Seq = 5,
                ProgramPath = "4",
                Op = "close",
                Handle = "pg",
                RelativePath = relPath,
                Success = true,
                AtUtc = DateTimeOffset.UtcNow,
            },
        ],
        Artifacts =
        [
            new ArtifactRef("output:" + relPath, "output-file", relPath, length, sha256),
        ],
        Execution = "ReturnedSuccess",
        CaptureErrors = [],
    };

    private static Capture CaptureWithOutput(string dir, string relPath, string sha256, long length, string hresult = "0x00000000") => new()
    {
        AttemptId = dir + ".a1",
        WorkerGeneration = 1,
        QuestionKey = "qk1-structural-test",
        Environment = ((EnvironmentReceipt)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(EnvironmentReceipt)))
            with
        { AttemptDirectory = @"C:\runs\" + dir },
        Events =
        [
            new InvokeEvent { Seq = 1, ProgramPath = "0", Target = "eng", Member = "OpenDatabase", Flags = 1, Args = [], InvokeHresult = hresult },
            new FilesEvent
            {
                Seq = 2,
                ProgramPath = "1",
                Label = "after-close",
                Files =
                [
                    new FileObservation
                    {
                        RelativePath = relPath,
                        Length = length,
                        Sha256 = sha256,
                        ArtifactRole = "output:" + relPath,
                    },
                ],
            },
        ],
        Artifacts =
        [
            new ArtifactRef("output:" + relPath, "output-file", relPath, length, sha256),
        ],
        Execution = "ReturnedSuccess",
        CaptureErrors = [],
    };

    [Fact]
    public void Ace2010_reserved_minor_byte_01_and_standalone_encryption_are_not_structural_faults()
    {
        byte[] oracle = Bytes(FmtEmpty);
        FormatDescriptor d = FormatDescriptor.Jet4Family;

        // Ace2010+ (0x14 == 0x03) legitimately uses 0x15 == 0x01 after Agile encryption/clear
        // (evidence/r-q64-ready-gate/database-newpassword-and-encryption-accdb-mdb).
        byte[] ace2010 = (byte[])oracle.Clone();
        ace2010[d.Header.Version.Offset] = 0x03;
        ace2010[d.Header.Version.Offset + 1] = 0x01;
        NativeImageReport r0301 = NativeImageInspector.VerifyStandalone(ace2010, d);
        Assert.DoesNotContain(r0301.Findings, f => f.Code == "OpaqueHeaderReservedPrefixNonZero");

        // Non-0x01 reserved byte on Ace2010+ still faults.
        byte[] badAce2010 = (byte[])ace2010.Clone();
        badAce2010[d.Header.Version.Offset + 1] = 0x02;
        NativeImageReport rBad = NativeImageInspector.VerifyStandalone(badAce2010, d);
        Assert.Contains(rBad.Findings, f => f.Code == "OpaqueHeaderReservedPrefixNonZero");

        // Non-plaintext encrypted page 2 without retained oracle bytes yields candidate-unresolved-standalone (not fault).
        byte[] encrypted = (byte[])oracle.Clone();
        encrypted[d.PageSize * 2] = 0xB3;
        NativeImageReport rEnc = NativeImageInspector.VerifyStandalone(encrypted, d);
        Assert.Empty(rEnc.Faults);
        Assert.Contains(rEnc.Findings, f => f.Severity == StructuralSeverity.Unresolved && f.Code == "NotModelled.Encryption");

        string candSha = Convert.ToHexStringLower(SHA256.HashData(encrypted));
        Capture oCap = CaptureWithOutput("r-enc-o", "work/enc.accdb", "0001", encrypted.Length);
        Capture cCap = CaptureWithOutput("r-enc-c", "work/enc.accdb", candSha, encrypted.Length);
        ComparisonRecord cmp = CallTraceComparison.Compare(
            "r-enc/standalone",
            "oracle.a1",
            oCap,
            "cand.a1",
            cCap,
            candidateModule: null,
            CallTraceComparison.StructuralRule,
            oracleFiles: _ => null,
            candidateFiles: sha => sha == candSha ? encrypted : null);
        Assert.Contains(cmp.Differences, diff => diff.Kind == "files" && diff.Actual.Contains("candidate-unresolved-standalone: NotModelled.Encryption at ", StringComparison.Ordinal));
        Assert.DoesNotContain(cmp.Differences, diff => diff.Actual.Contains("candidate-structural-fault:", StringComparison.Ordinal));
    }

    [Fact]
    public void Uk_english_0809_and_invalid_0xffff_sentinel_fixtures_validate_cleanly_while_unrecorded_locale_remains_unresolved()
    {
        // evidence/r-sort-3/create-locale-spellings: r-sort-3-locale-4.accdb (;LANGID=0x0809, UkEnglishId 2057) encodes via full GeneralLegacy.
        byte[] ukAccdb = Bytes("46f8344560e2cf2b7cac377043bc4358fe309c7978eae8eac443e928f50ee34c");
        NativeImageReport ukReport = NativeImageInspector.VerifyStandalone(ukAccdb);
        Assert.True(ukReport.IsValid, string.Join("; ", ukReport.Findings.Select(f => $"{f.Code}@{f.Path}: {f.Message}")));
        Assert.Empty(ukReport.Findings);

        // evidence/r-dao-1-err-1/create-workspace-route: r-dao-1-err-1-badlocale.accdb (;LANGID=0xFFFF) and
        // evidence/r-q101-ready-gate/sort-remaining-locales-and-collations-accdb-mdb (6c8cade405.a1 after-bad-ffff-accdb/mdb):
        // InvalidId 65535/0 ASCII MSysObjects keys match ACE 16 byte-for-byte via LocaleTextKeys and validate cleanly.
        byte[] badLocale = Bytes("4c9af0872fad7eacb15feaddd8a42f82102e2cf10cbe158ba3373acb21cf0ccd");
        NativeImageReport badReport = NativeImageInspector.VerifyStandalone(badLocale);
        Assert.True(badReport.IsValid, string.Join("; ", badReport.Findings.Select(f => $"{f.Severity}:{f.Code}@{f.Path}: {f.Message}")));
        Assert.Empty(badReport.Findings);

        // Mutating page 2's MSysObjects Text/Memo column sort orders from 0xFFFF/0 to an unrecorded locale (0x8888/0)
        // still resolves cleanly as NotModelled.SortOrder (Unresolved), never a false Fault.
        byte[] unrecordedLocale = [.. badLocale];
        FormatDescriptor d = FormatDescriptor.Jet4Family;
        Span<byte> pg2 = unrecordedLocale.AsSpan(2 * d.PageSize, d.PageSize);
        int realIndexCount = (int)d.TableDef.RealIndexCount.Read(pg2);
        int columnCount = (int)d.TableDef.ColumnCount.Read(pg2);
        int colBase = d.TableDef.RealIndexRecordsOffset + (realIndexCount * d.TableDef.RealIndexRecordBytes);
        int patched = 0;
        int sortIdOff = d.Column.SortIdentifier.Offset;
        for (int c = 0; c < columnCount; c++)
        {
            int entryOff = colBase + (c * d.Column.BlockBytes);
            byte typeCode = pg2[entryOff];
            if (typeCode is NativeTypes.Text or NativeTypes.Memo
                && pg2[entryOff + sortIdOff] == 0xFF && pg2[entryOff + sortIdOff + 1] == 0xFF
                && pg2[entryOff + sortIdOff + 2] == 0x00 && pg2[entryOff + sortIdOff + 3] == 0x00)
            {
                pg2[entryOff + sortIdOff] = 0x88;
                pg2[entryOff + sortIdOff + 1] = 0x88;
                patched++;
            }
        }
        Assert.True(patched > 0);
        NativeImageReport unrecordedReport = NativeImageInspector.VerifyStandalone(unrecordedLocale);
        Assert.DoesNotContain(unrecordedReport.Findings, f => f.Severity == StructuralSeverity.Fault);
        Assert.Contains(unrecordedReport.Findings, f => f.Severity == StructuralSeverity.Unresolved && f.Code == "NotModelled.SortOrder");
        Assert.False(unrecordedReport.IsValid);
    }

    [Fact]
    public void R_fmt_1_unknown_and_corrupt_database_layouts_produce_explicit_outcomes_without_crashing()
    {
        FormatDescriptor d = FormatDescriptor.Jet4Family;
        byte[] valid = Bytes(FmtEmpty);

        // 1. Empty / short / unaligned database lengths.
        NativeImageReport emptyReport = NativeImageInspector.VerifyStandalone(Array.Empty<byte>(), d);
        Assert.Equal(ProfileRefusal.TooShort, emptyReport.ProfileRefusal);
        Assert.Contains(emptyReport.Findings, f => f.Severity == StructuralSeverity.Fault && f.Code == "OpaqueHeaderInvalidExtent");

        byte[] unaligned = [.. valid, 0xAA];
        NativeImageReport unalignedReport = NativeImageInspector.VerifyStandalone(unaligned, d);
        Assert.Equal(ProfileRefusal.TooShort, unalignedReport.ProfileRefusal);
        Assert.Contains(unalignedReport.Findings, f => f.Severity == StructuralSeverity.Fault && f.Code == "OpaqueHeaderInvalidExtent");

        // 2. Truncated Jet 3 2048-byte database still surfaces Jet3Excluded refusal alongside extent fault.
        byte[] jet3Short = new byte[2048];
        d.Header.MagicBytes.CopyTo(jet3Short);
        d.Header.JetSignature.CopyTo(jet3Short.AsSpan(d.Header.SignatureOffset));
        jet3Short[d.Header.Version.Offset] = 0;
        NativeImageReport jet3Report = NativeImageInspector.VerifyStandalone(jet3Short, d);
        Assert.Equal(ProfileRefusal.Jet3Excluded, jet3Report.ProfileRefusal);
        Assert.Contains(jet3Report.Findings, f => f.Code == "OpaqueHeaderInvalidExtent");
        Assert.Contains(jet3Report.Findings, f => f.Code == "OpaqueHeaderProfileRefused");

        // 3. Unknown version byte and garbage magic of page-aligned length.
        byte[] unknownVersion = (byte[])valid.Clone();
        unknownVersion[d.Header.Version.Offset] = 0x7F;
        NativeImageReport unknownReport = NativeImageInspector.VerifyStandalone(unknownVersion, d);
        Assert.Equal(ProfileRefusal.UnknownVersion, unknownReport.ProfileRefusal);
        Assert.Contains(unknownReport.Findings, f => f.Severity == StructuralSeverity.Fault && f.Code == "OpaqueHeaderProfileRefused");

        byte[] garbage = new byte[d.PageSize];
        garbage[0] = 0x5A;
        NativeImageReport garbageReport = NativeImageInspector.VerifyStandalone(garbage, d);
        Assert.Equal(ProfileRefusal.BadMagic, garbageReport.ProfileRefusal);
        Assert.Contains(garbageReport.Findings, f => f.Severity == StructuralSeverity.Fault && f.Code == "OpaqueHeaderProfileRefused");

        // 4. Invalid descriptor PageSize (0 and too-small for header) never crashes with DivideByZeroException/out-of-range.
        FormatDescriptor zeroPage = d with { PageSize = 0 };
        NativeImageReport zeroPageReport = NativeImageInspector.VerifyStandalone(valid, zeroPage);
        Assert.False(zeroPageReport.IsValid);
        Assert.Contains(zeroPageReport.Findings, f => f.Code == "OpaqueHeaderInvalidExtent");

        FormatDescriptor tinyPage = d with { PageSize = 64 };
        NativeImageReport tinyPageReport = NativeImageInspector.VerifyStandalone(valid, tinyPage);
        Assert.False(tinyPageReport.IsValid);
        Assert.Contains(tinyPageReport.Findings, f => f.Code == "OpaqueHeaderInvalidExtent");

        // 5. NativeImageComparison.Compare never silently returns Matched even if maxFindings is 0.
        NativeImageVerdict truncatedVerdict = NativeImageComparison.Compare(garbage, garbage, d, maxFindings: 0);
        Assert.Equal(ComparisonStatus.Mismatched, truncatedVerdict.Status);
        Assert.True(truncatedVerdict.FindingsTruncated);
        Assert.Empty(truncatedVerdict.Findings);

        // 6. FileImageComparison handles identical unknown/corrupt layouts, profile mismatches, out-of-range slice offsets, and invalid page sizes explicitly.
        FileImageVerdict equalUnknown = FileImageComparison.Compare(unknownVersion, unknownVersion);
        Assert.True(equalUnknown.EqualOutsideClock);
        Assert.Contains(equalUnknown.Notes, n => n.Contains("compared strictly", StringComparison.Ordinal) && n.Contains("UnknownVersion", StringComparison.Ordinal));

        byte[] mdb = Bytes("2d6aaa96fc19907e35fd6f4aec902fadd895345b74eac46955089e05ec8f83f6");
        byte[] sameGarbage = new byte[valid.Length];
        ClockFieldMap mdbMap = AceClockFields.Find(mdb, out _)!;
        ClockFieldMap validMap = AceClockFields.Find(valid, out _)!;
        FileImageVerdict formatMismatchEqualSlice = FileImageComparison.CompareSliceFromMaps(0, sameGarbage.AsSpan(0, 64), sameGarbage.AsSpan(0, 64), validMap, mdbMap);
        Assert.True(formatMismatchEqualSlice.EqualOutsideClock);
        Assert.Contains(formatMismatchEqualSlice.Notes, n => n.Contains("profile mismatch", StringComparison.Ordinal));
        FileImageVerdict oobSlice = FileImageComparison.CompareSliceFromMaps(valid.Length + 4096, valid.AsSpan(0, 64), valid.AsSpan(0, 64), validMap, validMap);
        Assert.True(oobSlice.EqualOutsideClock);
        Assert.Contains(oobSlice.Notes, n => n.Contains("outside normalized map extents", StringComparison.Ordinal));

        FileImageVerdict badPageSlice = FileImageComparison.CompareSliceFromMaps(0, valid.AsSpan(0, 64), garbage.AsSpan(0, 64), validMap with { PageSize = 0 }, validMap);
        Assert.False(badPageSlice.EqualOutsideClock);
        Assert.Equal("page size", badPageSlice.Difference);
    }

    [Fact]
    public void Complex_hidden_flat_table_and_index_GUIDs_canonicalize_while_missing_or_wrong_linkage_still_fails()
    {
        // Deliverable 1 (evidence/r-q2-ado-misc/create-cx, 7391ca9d): ACE assigns independent random 32-hex GUIDs to
        // f_<32hex>_<Field> and <Field>_<32hex>. Canonicalizing via MSysComplexColumns + Complex column index must match
        // across distinct GUIDs while catching missing MSysComplexColumns linkage, mismatched metadata, or wrong flat rows.
        FormatDescriptor d = FormatDescriptor.Jet4Family;
        byte[] buildComplexImage(Guid flatGuid)
        {
            var localTs = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
            ulong ts = BitConverter.DoubleToUInt64Bits(localTs.ToOADate());
            byte[] img = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(localTs), d);
            using var file = new MemoryDatabaseFile(img, d.PageSize);
            var cache = new PageCache(file, file.Incarnation, d.PageSize, 256);
            var pub = new DirectPublicationTarget(file);
            using var ws = new TransactionCoordinator(new LockerId(1)) { Publisher = pub, Clock = static () => TimeSpan.Zero };

            ulong pages = file.PageCount;
            CatalogSnapshot cat0 = CatalogBootstrap.Open(cache, d, pages, out _)!;
            var writer = new SchemaWriter(cache, d, cat0, pages, NewDatabaseRequest.GeneralLegacySort);

            SchemaOutcome create = writer.CreateTable(
                ws,
                new CreateTableRequest(
                    "T",
                    [new NewField("ID", NewFieldType.Long), new NewField("Name", NewFieldType.Text, Size: 50)],
                    SchemaRoute.Dao,
                    Indexes: [new NewIndex("PK_T", ["ID"], PrimaryKey: true)]),
                ts,
                ts);
            Assert.True(create.Succeeded, create.Refused?.NotWritten ?? create.Accepted.Detail);
            pages = create.ExtentPages;

            CatalogSnapshot cat1 = CatalogBootstrap.Open(cache, d, pages, out _)!;
            var writer2 = new SchemaWriter(cache, d, cat1, pages, NewDatabaseRequest.GeneralLegacySort);
            SchemaOutcome appendCx = writer2.AddField(
                ws,
                new AddFieldRequest("T", new NewField("Tags", NewFieldType.ComplexText, Size: 255), SchemaRoute.Dao, ComplexFlatGuid: flatGuid),
                ts);
            Assert.True(appendCx.Succeeded, appendCx.Refused?.NotWritten ?? appendCx.Accepted.Detail);
            if (ws.NeedsCloseCommit(cache))
            {
                Assert.Equal(MutationOpen.None, ws.PublishCloseCommit(cache).Open);
            }
            return file.Snapshot();
        }

        byte[] left = buildComplexImage(Guid.Parse("01FC41F8-22EC-46FB-B2AA-258B0BE6F2F9"));
        byte[] right = buildComplexImage(Guid.Parse("593A5006-346B-4EF5-AC2F-531E29A5B160"));
        NativeImageVerdict matched = NativeImageComparison.Compare(left, right, d);
        Assert.True(matched.Status == ComparisonStatus.Matched, string.Join("; ", matched.Findings.Select(f => $"{f.Code}@{f.Path}: {f.Message}")));
        Assert.Empty(matched.Findings);

        // Real ACE complex table with populated rows (evidence/r-q2-ado-misc/create-cx, 7391ca9d):
        // VerifyStandalone passes, schema matches `right` despite different GUIDs (failing only on the 3 missing rows in both T and flat table),
        // and mutating a hidden flat table row fails View 2.
        byte[] cxOracle = Bytes("7391ca9d00849fadfc817b9cada3e6bbac51f544df98522eba5fa5e4ec447bf1");
        NativeImageReport cxOracleReport = NativeImageInspector.VerifyStandalone(cxOracle, d);
        Assert.True(cxOracleReport.IsValid, string.Join("; ", cxOracleReport.Findings.Select(f => $"{f.Code}@{f.Path}: {f.Message}")));

        NativeImageVerdict schemaMatchesAcrossGuids = NativeImageComparison.Compare(cxOracle, right, d);
        Assert.Equal(ComparisonStatus.Mismatched, schemaMatchesAcrossGuids.Status);
        Assert.DoesNotContain(schemaMatchesAcrossGuids.Findings, f => f.Code is "SchemaMissingTable" or "SchemaExtraTable" or "SchemaMissingIndex" or "SchemaExtraIndex" or "SchemaMissingComplexColumn" or "SchemaExtraComplexColumn" or "SchemaComplexColumnMismatch");
        Assert.DoesNotContain(schemaMatchesAcrossGuids.Findings, f => f.Code == "SchemaColumnMismatch" && f.Path.StartsWith("table[f_", StringComparison.Ordinal));
        Assert.Contains(schemaMatchesAcrossGuids.Findings, f => f.View == StructuralView.LogicalRows && f.Path.Contains("f_01FC41F822EC46FBB2AA258B0BE6F2F9_Tags", StringComparison.Ordinal));

        byte[] wrongFlatRow = (byte[])cxOracle.Clone();
        InspectedTable flatTable = cxOracleReport.UserTables.Single(t => t.Entry.Name.StartsWith("f_", StringComparison.Ordinal));
        RowId flatRid = flatTable.Rows[0].Root;
        int flatOff = (int)(flatRid.Page * (long)d.PageSize);
        SlotView flatSlot = DataPages.CheckedSlot(wrongFlatRow.AsSpan(flatOff, d.PageSize), flatRid.Row, d, out _)!.Value;
        Span<byte> flatRowSpan = wrongFlatRow.AsSpan(flatOff + flatSlot.Start, flatSlot.Length);
        int alphaPos = flatRowSpan.IndexOf(System.Text.Encoding.Unicode.GetBytes("alpha"));
        Assert.True(alphaPos >= 0);
        System.Text.Encoding.Unicode.GetBytes("gamma").CopyTo(flatRowSpan[alphaPos..]);
        NativeImageVerdict rowMismatch = NativeImageComparison.Compare(cxOracle, wrongFlatRow, d);
        Assert.Equal(ComparisonStatus.Mismatched, rowMismatch.Status);
        Assert.Contains(rowMismatch.Findings, f => f.View == StructuralView.LogicalRows && f.Severity == StructuralSeverity.Fault);

        // Wrong MSysComplexColumns linkage metadata must stop cleanly and emit Faults.
        byte[] brokenLink = (byte[])right.Clone();
        NativeImageReport rightReport = NativeImageInspector.VerifyStandalone(brokenLink, d);
        InspectedTable cc = rightReport.SystemTables.Single(t => t.Entry.Name == "MSysComplexColumns");
        RowId ccRid = cc.Rows[0].Root;
        int ccOff = (int)(ccRid.Page * (long)d.PageSize);
        SlotView ccSlot = DataPages.CheckedSlot(brokenLink.AsSpan(ccOff, d.PageSize), ccRid.Row, d, out _)!.Value;
        Span<byte> ccRowBytes = brokenLink.AsSpan(ccOff + ccSlot.Start, ccSlot.Length);
        BinaryPrimitives.WriteInt32LittleEndian(ccRowBytes[(2 + 4)..], 99);
        NativeImageVerdict linkMismatch = NativeImageComparison.Compare(left, brokenLink, d);
        Assert.Equal(ComparisonStatus.Mismatched, linkMismatch.Status);
        Assert.Contains(linkMismatch.Findings, f => f.Code == "SchemaComplexColumnsDangling" && f.Severity == StructuralSeverity.Fault);
        Assert.Contains(linkMismatch.Findings, f => f.Code == "SchemaMissingComplexColumn" && f.Severity == StructuralSeverity.Fault);
    }

    [Theory]
    [InlineData("12e34cd24301812f8078ad3e9cc8383d8cfd604ddbe7f204d292d09d1134a214", "czech-1029")]
    [InlineData("067c40ba1c54687d42d202f5b3da231cd8d704f8878d79acee92e58b0e47766d", "german-1031")]
    [InlineData("dabd64cc71c83c015fd66e9fb7085a8bb3115ae25e300837850a74791523543b", "japanese-1041")]
    [InlineData("27de8234e14d56eef2259febed0715b01fa647f36e9e25f0bd20471f55dde1f4", "swedish-1053")]
    public void Retained_r_sort_3_compacted_locale_databases_validate_cleanly_and_compact_roundtrips(string sha, string label)
    {
        byte[] oracleBytes = Bytes(sha);
        NativeImageReport report = NativeImageInspector.VerifyStandalone(oracleBytes);
        Assert.True(report.IsValid, $"{label}: " + string.Join("; ", report.Findings.Select(f => $"{f.Code}@{f.Path}: {f.Message}")));

        ulong ts = BitConverter.DoubleToUInt64Bits(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc).ToOADate());
        byte[] srcCorpus = Bytes("433b610ae464f91cac0b1c0fe1b261b3db57b1e01e0177cd2045591ead422f3a");
        CompactResult compacted = DatabaseCompactor.Compact(
            srcCorpus,
            new CompactRequest(FileFormat.Ace2007, TargetSortOrder: report.SortOrder, TargetCodePage: report.CodePage, CreationDateBits: ts));
        Assert.True(compacted.Succeeded, $"{label} compact failed: {compacted.Detail}");

        NativeImageVerdict cmp = NativeImageComparison.Compare(oracleBytes, compacted.Image!);
        Assert.Equal(ComparisonStatus.Matched, cmp.Status);
    }

    [Fact]
    public void Danish_0406_empty_database_validates_MSysObjects_index_without_NotModelled_SortOrder()
    {
        var ts = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        byte[] danish = NewDatabaseSynthesizer.SynthesizeImage(
            NewDatabaseRequest.Accdb(NewDatabaseRequest.DanishSort, 1252, ts));
        NativeImageReport report = NativeImageInspector.VerifyStandalone(danish);
        Assert.True(report.IsValid, string.Join("; ", report.Findings.Select(f => $"{f.Code}@{f.Path}: {f.Message}")));
    }

    [Fact]
    public void Agile_encrypted_accdb_decrypts_cleanly_with_trace_password_and_stays_unresolved_without_it()
    {
        FormatDescriptor d = FormatDescriptor.Jet4Family;
        var ts = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        byte[] plain = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(ts), d);
        byte[] encrypted = (byte[])plain.Clone();
        IFormatPageCipher cipher = DatabaseProtection.ApplyAccdbAgileHeaderProtection(encrypted.AsSpan(0, d.PageSize), "pwl", d);
        int pageCount = encrypted.Length / d.PageSize;
        for (int p = 1; p < pageCount; p++)
        {
            int off = p * d.PageSize;
            cipher.Encode((uint)p, plain.AsSpan(off, d.PageSize), encrypted.AsSpan(off, d.PageSize));
        }

        // Without password (or with wrong password): stays honestly Unresolved (NotModelled.Encryption, 0 Faults).
        NativeImageReport noPwd = NativeImageInspector.VerifyStandalone(encrypted, d);
        Assert.Empty(noPwd.Faults);
        Assert.Contains(noPwd.Findings, f => f.Severity == StructuralSeverity.Unresolved && f.Code == "NotModelled.Encryption");

        NativeImageReport wrongPwd = NativeImageInspector.VerifyStandalone(encrypted, d, new NativeImageInspectionOptions(Passwords: ["wrong"]));
        Assert.Empty(wrongPwd.Faults);
        Assert.Contains(wrongPwd.Findings, f => f.Severity == StructuralSeverity.Unresolved && f.Code == "NotModelled.Encryption");

        // With trace password: authenticates and verifies all 4 views cleanly.
        NativeImageReport withPwd = NativeImageInspector.VerifyStandalone(encrypted, d, new NativeImageInspectionOptions(Passwords: ["pwl"]));
        Assert.True(withPwd.IsValid, string.Join("; ", withPwd.Findings.Select(f => $"{f.Code}@{f.Path}: {f.Message}")));
        Assert.Contains(withPwd.Notes, n => n.Contains("decrypted-image", StringComparison.Ordinal));

        // CallTraceComparison.StructuralRule extracts NewPassword / OpenDatabase ;pwd= from trace.
        string encSha = Convert.ToHexStringLower(SHA256.HashData(encrypted));
        Capture makeCap(string dir, string sha) => new()
        {
            AttemptId = dir + ".a1",
            WorkerGeneration = 1,
            QuestionKey = "qk1-enc-test",
            Execution = "ReturnedSuccess",
            CaptureErrors = [],
            Environment = ((EnvironmentReceipt)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(EnvironmentReceipt)))
                with
            { AttemptDirectory = @"C:\runs\" + dir },
            Events =
            [
                new InvokeEvent
                {
                    Seq = 1,
                    ProgramPath = "0",
                    Target = "d",
                    Member = "NewPassword",
                    Flags = 1,
                    Args = [new CapturedValue { Vt = 8, Text = "" }, new CapturedValue { Vt = 8, Text = "pwl" }],
                    InvokeHresult = "0x00000000",
                },
                new FilesEvent
                {
                    Seq = 2,
                    ProgramPath = "1",
                    Label = "after-close",
                    Files =
                    [
                        new FileObservation
                        {
                            RelativePath = "work/scratch-life.accdb",
                            Length = encrypted.Length,
                            Sha256 = sha,
                            ArtifactRole = "output:work/scratch-life.accdb",
                        },
                    ],
                },
            ],
            Artifacts = [new ArtifactRef("output:work/scratch-life.accdb", "output-file", "work/scratch-life.accdb", encrypted.Length, sha)],
        };

        ComparisonRecord cmp = CallTraceComparison.Compare(
            "r-q-ado-misc/enc-life-held-cursor-accdb",
            "oracle.a1",
            makeCap("o-enc", "0001"),
            "cand.a1",
            makeCap("c-enc", encSha),
            candidateModule: null,
            CallTraceComparison.StructuralRule,
            oracleFiles: _ => null,
            candidateFiles: sha => sha == encSha ? encrypted : null);
        Assert.Contains(cmp.Differences, diff => CallTraceComparison.IsValidStandaloneFileDifference(diff));
        Assert.DoesNotContain(cmp.Differences, diff => diff.Actual.Contains("NotModelled.Encryption", StringComparison.Ordinal));
    }

    [Fact]
    public void Calls_structural_v2_compares_midrun_HandleEvent_reads_structurally_and_preserves_logical_faults()
    {
        // Rule resolution accepts calls.structural, calls.structural@1, and calls.structural@2.
        Assert.Equal(CallTraceComparison.StructuralRule, Oracle.Runner.Program.ResolveComparisonRule(Options.Parse(["--rule", "calls.structural"])));
        Assert.Equal(CallTraceComparison.StructuralRule, Oracle.Runner.Program.ResolveComparisonRule(Options.Parse(["--rule", "calls.structural@1"])));
        Assert.Equal(CallTraceComparison.StructuralRule, Oracle.Runner.Program.ResolveComparisonRule(Options.Parse(["--rule", "calls.structural@2"])));
        Assert.Throws<ArgumentException>(() => Oracle.Runner.Program.ResolveComparisonRule(Options.Parse(["--rule", "calls.structural@99"])));

        // Build two structurally equal images with different byte lengths (compacted + 1 trailing free page) and a page-0 0xE02 counter diff.
        byte[] oracleDb = Bytes(Ado1bMain);
        CompactResult compacted = DatabaseCompactor.Compact(
            oracleDb,
            new CompactRequest(FileFormat.Ace2007, CreationDateBits: BitConverter.DoubleToUInt64Bits(new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc).ToOADate())));
        Assert.True(compacted.Succeeded, compacted.Detail);
        FormatDescriptor d = FormatDescriptor.Jet4Family;
        byte[] candDb = new byte[compacted.Image!.Length + d.PageSize];
        compacted.Image.CopyTo(candDb, 0);
        // Mark the extra trailing page free in page-1 GlobalUsageMap so candDb is a structurally valid larger file.
        uint extraPage = (uint)(compacted.Image.Length / d.PageSize);
        SlotView gmapSlot = DataPages.CheckedSlot(candDb.AsSpan(d.PageSize, d.PageSize), 0, d, out _)!.Value;
        candDb[d.PageSize + gmapSlot.Start + 5 + ((int)extraPage / 8)] |= (byte)(1 << ((int)extraPage % 8));
        candDb[0xE02] ^= 0x05; // different page-0 header counter (non-clock byte)
        Assert.NotEqual(oracleDb.Length, candDb.Length);

        string oSha = Convert.ToHexStringLower(SHA256.HashData(oracleDb));
        string cSha = Convert.ToHexStringLower(SHA256.HashData(candDb));

        static HandleEvent MakeRead(int seq, string path, string relPath, long offset, byte[] slice) => new()
        {
            Seq = seq,
            ProgramPath = path,
            Handle = "h1",
            Op = "read",
            RelativePath = relPath,
            Offset = offset,
            BytesRead = slice.Length,
            Bytes = slice.Length > 0 ? Convert.ToHexStringLower(slice) : null,
            BytesSha256 = slice.Length > 0 ? Convert.ToHexStringLower(SHA256.HashData(slice)) : null,
            Success = true,
            AtUtc = DateTimeOffset.UnixEpoch,
        };

        var env = (EnvironmentReceipt)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(EnvironmentReceipt));
        Capture MakeCapture(string id, CaptureEvent[] events) => new()
        {
            AttemptId = id,
            WorkerGeneration = 1,
            QuestionKey = "qk-structural-v2-handle",
            Environment = env with { AttemptDirectory = @"C:\runs\" + id },
            Events = events,
            Artifacts = [],
            Execution = "ReturnedSuccess",
            CaptureErrors = [],
        };

        // 1. FilesEvent + full-file HandleEvent (different BytesRead) + 8-byte 0xE02 read + 0-byte EOF read:
        //    also test HandleEvent BEFORE FilesEvent in the same sub-block!
        Capture oracleWithFiles = MakeCapture("o1",
        [
            MakeRead(1, "0", "work/t.accdb", 0xE02, oracleDb[0xE02..(0xE02 + 8)]),
            new FilesEvent { Seq = 2, ProgramPath = "1", Label = "after-write", Files = [new FileObservation { RelativePath = "work/t.accdb", Length = oracleDb.Length, Sha256 = oSha }] },
            MakeRead(3, "2", "work/t.accdb", 0, oracleDb),
            MakeRead(4, "3", "work/t.accdb", oracleDb.Length, []),
        ]);
        Capture candWithFiles = MakeCapture("c1",
        [
            MakeRead(1, "0", "work/t.accdb", 0xE02, candDb[0xE02..(0xE02 + 8)]),
            new FilesEvent { Seq = 2, ProgramPath = "1", Label = "after-write", Files = [new FileObservation { RelativePath = "work/t.accdb", Length = candDb.Length, Sha256 = cSha }] },
            MakeRead(3, "2", "work/t.accdb", 0, candDb),
            MakeRead(4, "3", "work/t.accdb", oracleDb.Length, candDb.Length > oracleDb.Length ? candDb[oracleDb.Length..Math.Min(candDb.Length, oracleDb.Length + 8)] : []),
        ]);

        // Under calls.trace@14: MUST still mismatch (unchanged exact-byte behavior).
        ComparisonRecord strictRes = CallTraceComparison.Compare("h-files", "o1", oracleWithFiles, "c1", candWithFiles, null, CallTraceComparison.Rule,
            oracleFiles: sha => sha == oSha ? oracleDb : null,
            candidateFiles: sha => sha == cSha ? candDb : null);
        Assert.Equal(ComparisonStatus.Mismatched, strictRes.Status);

        // Under calls.structural@2: matches structurally across pre-FilesEvent, FilesEvent, full read, and EOF read!
        ComparisonRecord structRes = CallTraceComparison.Compare("h-files", "o1", oracleWithFiles, "c1", candWithFiles, null, CallTraceComparison.StructuralRule,
            oracleFiles: sha => sha == oSha ? oracleDb : null,
            candidateFiles: sha => sha == cSha ? candDb : null);
        Assert.Equal(ComparisonStatus.Matched, structRes.Status);

        // 2. Standalone mid-run full-file HandleEvent (NO enclosing FilesEvent): matches structurally when equivalent.
        Capture oracleStandaloneRead = MakeCapture("o2", [MakeRead(1, "0", "work/t.accdb", 0, oracleDb)]);
        Capture candStandaloneRead = MakeCapture("c2", [MakeRead(1, "0", "work/t.accdb", 0, candDb)]);
        ComparisonRecord standaloneMatch = CallTraceComparison.Compare("h-standalone-ok", "o2", oracleStandaloneRead, "c2", candStandaloneRead, null, CallTraceComparison.StructuralRule);
        Assert.Equal(ComparisonStatus.Matched, standaloneMatch.Status);

        // 3. Standalone mid-run full-file HandleEvent with a REAL logical row diff MUST STILL FAIL with structural-fault!
        byte[] oracleMdb = Bytes(Ado1bMdb);
        byte[] mutatedMdb = (byte[])oracleMdb.Clone();
        NativeImageReport mdbReport = NativeImageInspector.VerifyStandalone(mutatedMdb);
        InspectedTable tbl = mdbReport.UserTables.First(t => t.Rows.Count > 0 && t.Definition.Columns.Any(c => c.IsFixed && !t.Definition.PhysicalIndexes.Any(ix => ix.Columns.Any(ic => ic.PhysicalNumber == c.PhysicalNumber))));
        ColumnDescriptor col = tbl.Definition.Columns.First(c => c.IsFixed && !tbl.Definition.PhysicalIndexes.Any(ix => ix.Columns.Any(ic => ic.PhysicalNumber == c.PhysicalNumber)));
        int pageOff = (int)(tbl.Rows[0].Root.Page * (long)d.PageSize);
        SlotView sv = DataPages.CheckedSlot(mutatedMdb.AsSpan(pageOff, d.PageSize), tbl.Rows[0].Root.Row, d, out _)!.Value;
        mutatedMdb[pageOff + sv.Start + d.Row.FixedBase + col.FixedOffset] ^= 0x01;

        Capture oracleRowRead = MakeCapture("o3", [MakeRead(1, "0", "work/t.mdb", 0, oracleMdb)]);
        Capture candRowRead = MakeCapture("c3", [MakeRead(1, "0", "work/t.mdb", 0, mutatedMdb)]);
        ComparisonRecord rowFault = CallTraceComparison.Compare("h-standalone-fault", "o3", oracleRowRead, "c3", candRowRead, null, CallTraceComparison.StructuralRule);
        Assert.Equal(ComparisonStatus.Mismatched, rowFault.Status);
        Assert.Equal("HandleEvent", rowFault.FirstDifference?.Kind);
        Assert.Contains("structural-fault: Row", rowFault.FirstDifference?.Actual, StringComparison.Ordinal);

        CompareSet.Entry faultEntry = CompareSet.FromComparison("f-handle", rowFault, oracleRowRead);
        (string stop, string? detail) = CompareStops.ClassifyFromInvokes(CompareStops.ParseFirstDifference(faultEntry.First), [], faultEntry.First, faultEntry.Stop);
        Assert.Equal(CompareStops.FileDiffStructuralFaultStop, stop);
        Assert.Contains("Row", detail, StringComparison.Ordinal);

        // 4. Multi-FilesEvent SHA-256 reuse (r-q61-ready-gate pattern): an unchanged earlier database whose bytes were
        //    reconstructed from nativeRead at event 1 is reused by SHA-256 at event 3 without repeating nativeRead.
        Capture oracleMulti = MakeCapture("o4",
        [
            new FilesEvent { Seq = 1, ProgramPath = "0", Label = "p1", Files = [new FileObservation { RelativePath = "work/a.accdb", Length = oracleDb.Length, Sha256 = oSha }] },
            MakeRead(2, "1", "work/a.accdb", 0, oracleDb),
            new InvokeEvent { Seq = 3, ProgramPath = "2", Target = "db", Member = "Close", Flags = 1, Args = [], InvokeHresult = "0x00000000" },
            new FilesEvent { Seq = 4, ProgramPath = "3", Label = "p2", Files = [new FileObservation { RelativePath = "work/a.accdb", Length = oracleDb.Length, Sha256 = oSha }] },
        ]);
        Capture candMulti = MakeCapture("c4",
        [
            new FilesEvent { Seq = 1, ProgramPath = "0", Label = "p1", Files = [new FileObservation { RelativePath = "work/a.accdb", Length = candDb.Length, Sha256 = cSha }] },
            MakeRead(2, "1", "work/a.accdb", 0, candDb),
            new InvokeEvent { Seq = 3, ProgramPath = "2", Target = "db", Member = "Close", Flags = 1, Args = [], InvokeHresult = "0x00000000" },
            new FilesEvent { Seq = 4, ProgramPath = "3", Label = "p2", Files = [new FileObservation { RelativePath = "work/a.accdb", Length = candDb.Length, Sha256 = cSha }] },
        ]);
        ComparisonRecord reusedMatch = CallTraceComparison.Compare("multi-sha-reuse", "o4", oracleMulti, "c4", candMulti, null, CallTraceComparison.StructuralRule);
        Assert.Equal(ComparisonStatus.Matched, reusedMatch.Status);

        // 5. Conflicting overlapping HandleEvent reads in Case B multi-read assembly MUST refuse assembly rather than silently overwriting!
        byte[] corruptedPage0 = (byte[])candDb[..4096].Clone();
        corruptedPage0[0xE02] ^= 0xFF;
        Capture oraOverlap = MakeCapture("o5",
        [
            MakeRead(1, "0", "work/t.accdb", 0, oracleDb[..4096]),
            MakeRead(2, "1", "work/t.accdb", 0, oracleDb[..4096]),
            MakeRead(3, "2", "work/t.accdb", 4096, oracleDb[4096..]),
        ]);
        Capture candOverlap = MakeCapture("c5",
        [
            MakeRead(1, "0", "work/t.accdb", 0, corruptedPage0),
            MakeRead(2, "1", "work/t.accdb", 0, candDb[..4096]),
            MakeRead(3, "2", "work/t.accdb", 4096, candDb[4096..]),
        ]);
        ComparisonRecord overlapConflict = CallTraceComparison.Compare("overlap-conflict", "o5", oraOverlap, "c5", candOverlap, null, CallTraceComparison.StructuralRule);
        Assert.Equal(ComparisonStatus.Mismatched, overlapConflict.Status);
    }

    [Theory]
    [InlineData("r-q37-valrule-put/long-rule-spill-lval-accdb", "after-put2-open", true)]
    [InlineData("r-q37-valrule-put/long-rule-spill-lval-accdb", "after-close", false)]
    [InlineData("r-q37-valrule-put/long-rule-spill-lval-mdb", "after-put2-open", true)]
    [InlineData("r-q37-valrule-put/remove-rule-only-accdb", "after-remove-open", true)]
    [InlineData("r-q39-querydef-bytes/delete-querydef-accdb", "after-delete-open", true)]
    [InlineData("r-q39-querydef-bytes/delete-querydef-accdb", "after-s2-close", false)]
    [InlineData("r-q45-querydef-stream-rollback/qd-del-expr-lval-accdb", "after-del-open", true)]
    [InlineData("r-q49-dt2-draftprops/draft-props-errors-accdb", "after-all-err-appends-live", true)]
    [InlineData("r-q49-dt2-draftprops/draft-props-errors-accdb", "after-close", false)]
    [InlineData("r-q49-dt2-draftprops/draft-props-errors-mdb", "after-all-err-appends-live", true)]
    [InlineData("r-q49-dt2-draftprops/held-tabledefs-dao-mutations-accdb", "after-delete-t1-live", true)]
    [InlineData("r-q53-conv-abspos-subq-loc/txnddl-commit-rollback-accdb", "p2-after-commit-live", true)]
    [InlineData("r-q54-excl-ddl-ix-cmd/drop-populated-indexed-lval-accdb", "after-drop-ts-live", true)]
    [InlineData("r-q54-excl-ddl-ix-cmd/qd-deferred-then-ddl-accdb", "after-qd3-then-drop", true)]
    [InlineData("r-q72-polish-ready-gate/interior-free-multi-ddl-and-index-accdb", "after-zdn1", true)]
    [InlineData("r-q72-polish-ready-gate/lvprop-3page-chain-and-second-extent-accdb", "after-ptext-same", true)]
    public void Sealed_ACE_oracle_records_with_deferred_global_free_pages_inspect_cleanly_and_stay_strict_when_closed(
        string probeRelativePath,
        string filesLabel,
        bool isOpenSnapshot)
    {
        string recordDir = Path.Combine(RepoRoot(), "evidence", probeRelativePath.Replace('/', Path.DirectorySeparatorChar));
        string recordFile = Directory.EnumerateFiles(recordDir, "*.json").Order(StringComparer.Ordinal).First();
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(recordFile);
        Assert.NotNull(record.Capture);

        CaptureEvent[] events = [.. record.Capture!.Events];
        int feIdx = Array.FindIndex(events, e => e is FilesEvent fe && string.Equals(fe.Label, filesLabel, StringComparison.Ordinal));
        Assert.True(feIdx >= 0, $"FilesEvent '{filesLabel}' not found in {probeRelativePath}.");
        FilesEvent filesEvent = (FilesEvent)events[feIdx];

        // Find the full-file kept nativeRead immediately following this FilesEvent.
        HandleEvent? fullRead = null;
        for (int k = feIdx + 1; k < events.Length && events[k] is HandleEvent h; k++)
        {
            if (h.Op == "read" && h.Success && h.Offset == 0 && h.Bytes is not null && h.BytesRead >= 16 * 4096)
            {
                fullRead = h;
                break;
            }
        }
        Assert.NotNull(fullRead);
        byte[] image = Convert.FromHexString(fullRead!.Bytes!);

        bool hasLockFile = filesEvent.Files.Any(f =>
            f.RelativePath.EndsWith(".laccdb", StringComparison.OrdinalIgnoreCase)
            || f.RelativePath.EndsWith(".ldb", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(isOpenSnapshot, hasLockFile);

        NativeImageReport report = NativeImageInspector.VerifyStandalone(
            image,
            options: new NativeImageInspectionOptions(AllowDeferredGlobalFreeOnOpenDatabase: isOpenSnapshot));
        Assert.True(report.IsValid, $"{probeRelativePath}@{filesLabel}: " + string.Join("; ", report.Findings.Select(f => $"{f.Code}@{f.Path}: {f.Message}")));

        if (isOpenSnapshot)
        {
            // Prove that the exact same deferred-global-free pages remain strictly flagged when closed.
            Assert.Contains(report.Notes, n => n.Contains("deferred-global-free", StringComparison.Ordinal));
            NativeImageReport closedReport = NativeImageInspector.VerifyStandalone(
                image,
                options: new NativeImageInspectionOptions(AllowDeferredGlobalFreeOnOpenDatabase: false));
            Assert.Contains(closedReport.Findings, f => f.Code == "AllocationUnreachableAllocatedPage" && f.Severity == StructuralSeverity.Fault);
        }
    }

    [Fact]
    public void NativeImageInspector_keeps_live_page_free_and_unrecorded_leaked_pages_strict_even_when_open()
    {
        FormatDescriptor d = FormatDescriptor.Jet4Family;
        var ts = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        byte[] clean = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(ts), d);
        var openOpts = new NativeImageInspectionOptions(AllowDeferredGlobalFreeOnOpenDatabase: true);

        // 1. Live owned page marked free in page-1 GlobalUsageMap MUST STILL FAIL even with AllowDeferredGlobalFreeOnOpenDatabase=true.
        byte[] liveMarkedFree = (byte[])clean.Clone();
        // Page 1 slot 0 holds the global usage map bitmap: set bit for page 2 (MSysObjects, live owned!).
        SlotView mapSlot = DataPages.CheckedSlot(liveMarkedFree.AsSpan(d.PageSize, d.PageSize), 0, d, out _)!.Value;
        liveMarkedFree[d.PageSize + mapSlot.Start + 5] |= 1 << 2; // page 2 bit
        NativeImageReport liveFreeReport = NativeImageInspector.VerifyStandalone(liveMarkedFree, d, openOpts);
        Assert.Contains(liveFreeReport.Findings, f => f.Code == "AllocationLivePageMarkedFree" && f.Path == "page[2]" && f.Severity == StructuralSeverity.Fault);

        // Helper: append one globally-allocated (not marked free in page-1) unowned page at the end of clean.
        byte[] AppendUnownedAllocatedPage(Action<Span<byte>> fillPage)
        {
            byte[] extended = new byte[clean.Length + d.PageSize];
            clean.CopyTo(extended, 0);
            uint newPage = (uint)(clean.Length / d.PageSize);
            // Clear the trailing free bit in page-1 GlobalUsageMap so newPage is globally allocated.
            SlotView slot = DataPages.CheckedSlot(extended.AsSpan(d.PageSize, d.PageSize), 0, d, out _)!.Value;
            int bitOffset = (int)newPage;
            extended[d.PageSize + slot.Start + 5 + (bitOffset / 8)] &= (byte)~(1 << (bitOffset % 8));
            fillPage(extended.AsSpan((int)(newPage * d.PageSize), d.PageSize));
            return extended;
        }

        // 2. Arbitrary unrecognized page kind (0xFF) MUST STILL FAIL even while open.
        byte[] corruptKind = AppendUnownedAllocatedPage(p => { p[0] = 0xFF; p[1] = 0x01; });
        NativeImageReport corruptReport = NativeImageInspector.VerifyStandalone(corruptKind, d, openOpts);
        Assert.Contains(corruptReport.Findings, f => f.Code == "AllocationUnreachableAllocatedPage" && f.Severity == StructuralSeverity.Fault);

        // 3. Unowned live TableDef page (kind=0x02, not in MSysObjects and not a 0x08 continuation) MUST STILL FAIL even while open.
        byte[] leakedTdef = AppendUnownedAllocatedPage(p => { p[0] = 0x02; p[1] = 0x01; });
        NativeImageReport tdefReport = NativeImageInspector.VerifyStandalone(leakedTdef, d, openOpts);
        Assert.Contains(tdefReport.Findings, f => f.Code == "AllocationUnreachableAllocatedPage" && f.Severity == StructuralSeverity.Fault);

        // 4. Data page with unknown non-live, non-released owner (owner=999) MUST STILL FAIL even while open.
        byte[] unknownOwner = AppendUnownedAllocatedPage(p =>
        {
            p[0] = 0x01;
            p[1] = 0x01;
            BinaryPrimitives.WriteUInt32LittleEndian(p[4..], 999);
        });
        NativeImageReport ownerReport = NativeImageInspector.VerifyStandalone(unknownOwner, d, openOpts);
        Assert.Contains(ownerReport.Findings, f => f.Code == "AllocationUnreachableAllocatedPage" && f.Severity == StructuralSeverity.Fault);

        // 5. Usage-map page (kind=0x01, owner=0) that still has a LIVE (non-deleted) slot MUST STILL FAIL even while open.
        byte[] liveMapSlot = AppendUnownedAllocatedPage(p =>
        {
            p[0] = 0x01;
            p[1] = 0x01;
            BinaryPrimitives.WriteUInt16LittleEndian(p[12..], 1); // rowCount = 1
            BinaryPrimitives.WriteUInt16LittleEndian(p[14..], 0x0FBB); // live (not 0x8000 deleted)
        });
        NativeImageReport liveMapReport = NativeImageInspector.VerifyStandalone(liveMapSlot, d, openOpts);
        Assert.Contains(liveMapReport.Findings, f => f.Code == "AllocationUnreachableAllocatedPage" && f.Severity == StructuralSeverity.Fault);

        // 6. Zeroed reserved-extent page is informational when open, but MUST FAIL when closed!
        byte[] zeroPage = AppendUnownedAllocatedPage(_ => { });
        NativeImageReport zeroOpen = NativeImageInspector.VerifyStandalone(zeroPage, d, openOpts);
        Assert.True(zeroOpen.IsValid, string.Join("; ", zeroOpen.Findings.Select(f => f.Message)));
        NativeImageReport zeroClosed = NativeImageInspector.VerifyStandalone(zeroPage, d, new NativeImageInspectionOptions(AllowDeferredGlobalFreeOnOpenDatabase: false));
        Assert.Contains(zeroClosed.Findings, f => f.Code == "AllocationUnreachableAllocatedPage" && f.Severity == StructuralSeverity.Fault);
    }

    private sealed class DirectPublicationTarget(IPositionedFile file) : IPublicationTarget
    {
        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            failure = null;
            return file;
        }
    }

    [Fact]
    public void R_q109_lang9999_accdb_verifies_standalone_and_matches_synthesized_schema_with_zero_findings()
    {
        // evidence/r-q109-ready-gate/sort-memo-indexing-and-collation-corners-accdb-mdb (88d96758fb.a1 calls 6-15, h9999):
        // lang-9999.accdb has 0x9999/0 MSysObjects (populated ASCII keys) and empty user table T9 with indexed S TEXT(20).
        string recordPath = Path.Combine(
            RepoRoot(),
            "evidence",
            "r-q109-ready-gate",
            "sort-memo-indexing-and-collation-corners-accdb-mdb",
            "r-q109-ready-gate.sort-memo-indexing-and-collation-corners-accdb-mdb.88d96758fb.a1.json");
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(recordPath);
        HandleEvent kept = record.Capture!.Events.OfType<HandleEvent>().Last(h =>
            h.Op == "read" && h.Handle == "h9999" && h.Success && h.Bytes is not null);
        byte[] oracle = Convert.FromHexString(kept.Bytes!);

        NativeImageReport oracleReport = NativeImageInspector.VerifyStandalone(oracle);
        Assert.True(
            oracleReport.IsValid && oracleReport.Findings.Count == 0,
            string.Join("; ", oracleReport.Findings.Select(f => $"{f.Severity}:{f.Code}@{f.Path}: {f.Message}")));

        // Build an equivalent lang-9999.accdb via NewDatabaseSynthesizer + SchemaWriter (T9 + PK_T9 + IX_S).
        FormatDescriptor d = FormatDescriptor.Jet4Family;
        var localTs = new DateTime(2026, 12, 26, 10, 0, 0, DateTimeKind.Utc);
        ulong ts = BitConverter.DoubleToUInt64Bits(localTs.ToOADate());
        byte[] img = NewDatabaseSynthesizer.SynthesizeImage(
            NewDatabaseRequest.Accdb(NewDatabaseRequest.UnsupportedLang9999Sort, codePage: 0) with { CreationDateBits = ts },
            d);
        using var file = new MemoryDatabaseFile(img, d.PageSize);
        var cache = new PageCache(file, file.Incarnation, d.PageSize, 256);
        var pub = new DirectPublicationTarget(file);
        using var ws = new TransactionCoordinator(new LockerId(1)) { Publisher = pub, Clock = static () => TimeSpan.Zero };

        ulong pages = file.PageCount;
        CatalogSnapshot cat0 = CatalogBootstrap.Open(cache, d, pages, out _)!;
        var writer0 = new SchemaWriter(cache, d, cat0, pages, NewDatabaseRequest.UnsupportedLang9999Sort);
        SchemaOutcome createOut = writer0.CreateTable(
            ws,
            new CreateTableRequest(
                "T9",
                [new NewField("ID", NewFieldType.Long), new NewField("S", NewFieldType.Text, Size: 20)],
                SchemaRoute.Sql,
                Indexes: [new NewIndex("PK_T9", ["ID"], PrimaryKey: true)]),
            ts,
            ts);
        Assert.True(createOut.Succeeded, createOut.Refused?.NotWritten ?? createOut.Accepted.Detail);
        pages = createOut.ExtentPages;

        CatalogSnapshot cat1 = CatalogBootstrap.Open(cache, d, pages, out _)!;
        var writer1 = new SchemaWriter(cache, d, cat1, pages, NewDatabaseRequest.UnsupportedLang9999Sort);
        SchemaOutcome idxOut = writer1.CreateIndex(
            ws,
            new CreateIndexRequest("T9", new NewIndex("IX_S", ["S"], PrimaryKey: false), SchemaRoute.Sql),
            ts);
        Assert.True(idxOut.Succeeded, idxOut.Refused?.NotWritten ?? idxOut.Accepted.Detail);
        if (ws.NeedsCloseCommit(cache))
        {
            Assert.Equal(MutationOpen.None, ws.PublishCloseCommit(cache).Open);
        }
        byte[] candidate = file.Snapshot();

        NativeImageVerdict verdict = NativeImageComparison.Compare(oracle, candidate, d);
        Assert.True(
            verdict.Status == ComparisonStatus.Matched && verdict.Findings.Count == 0,
            $"status={verdict.Status}; findings={string.Join("; ", verdict.Findings.Select(f => $"{f.Severity}:{f.Code}@{f.Path}: {f.Message}"))}");

        // Negative boundary: a non-empty user table with an indexed 0x9999/0 Text column MUST remain NotModelled.SortOrder (Unresolved).
        byte[] nonEmptyUser = [.. Bytes(Ado1bMain)];
        NativeImageReport adoInspected = NativeImageInspector.VerifyStandalone(nonEmptyUser, d);
        bool patchedUser = false;
        foreach (InspectedTable t in adoInspected.UserTables)
        {
            if (t.Rows.Count == 0)
            {
                continue;
            }
            var indexedCols = t.Definition.PhysicalIndexes.SelectMany(p => p.Columns).Select(c => c.PhysicalNumber).ToHashSet();
            Span<byte> tdefPage = nonEmptyUser.AsSpan((int)t.Definition.FirstPage * d.PageSize, d.PageSize);
            int rIdxCount = (int)d.TableDef.RealIndexCount.Read(tdefPage);
            int cCount = (int)d.TableDef.ColumnCount.Read(tdefPage);
            int cBase = d.TableDef.RealIndexRecordsOffset + (rIdxCount * d.TableDef.RealIndexRecordBytes);
            int sortOff = d.Column.SortIdentifier.Offset;
            for (int c = 0; c < cCount; c++)
            {
                int entryOff = cBase + (c * d.Column.BlockBytes);
                byte tc = tdefPage[entryOff];
                ushort physNum = BinaryPrimitives.ReadUInt16LittleEndian(tdefPage.Slice(entryOff + 5, 2));
                if (tc == NativeTypes.Text && indexedCols.Contains(physNum))
                {
                    tdefPage[entryOff + sortOff] = 0x99;
                    tdefPage[entryOff + sortOff + 1] = 0x99;
                    tdefPage[entryOff + sortOff + 2] = 0x00;
                    tdefPage[entryOff + sortOff + 3] = 0x00;
                    patchedUser = true;
                }
            }
            if (patchedUser)
            {
                break;
            }
        }
        Assert.True(patchedUser);
        NativeImageReport nonEmptyReport = NativeImageInspector.VerifyStandalone(nonEmptyUser);
        Assert.DoesNotContain(nonEmptyReport.Findings, f => f.Severity == StructuralSeverity.Fault);
        Assert.Contains(nonEmptyReport.Findings, f => f.Severity == StructuralSeverity.Unresolved && f.Code == "NotModelled.SortOrder");
        Assert.False(nonEmptyReport.IsValid);

        // Negative boundary (Gate 4 Finding #2): Jet 4 MDB with MSysObjects patched to 0x9999/0 MUST remain NotModelled.SortOrder (Unresolved).
        byte[] mdbLang9999 = [.. Bytes(MdbCatEmpty)];
        Span<byte> mdbPg2 = mdbLang9999.AsSpan(2 * d.PageSize, d.PageSize);
        int mdbRIdx = (int)d.TableDef.RealIndexCount.Read(mdbPg2);
        int mdbCols = (int)d.TableDef.ColumnCount.Read(mdbPg2);
        int mdbColBase = d.TableDef.RealIndexRecordsOffset + (mdbRIdx * d.TableDef.RealIndexRecordBytes);
        int mdbSortOff = d.Column.SortIdentifier.Offset;
        int mdbPatched = 0;
        for (int c = 0; c < mdbCols; c++)
        {
            int entryOff = mdbColBase + (c * d.Column.BlockBytes);
            if (mdbPg2[entryOff] is NativeTypes.Text or NativeTypes.Memo)
            {
                mdbPg2[entryOff + mdbSortOff] = 0x99;
                mdbPg2[entryOff + mdbSortOff + 1] = 0x99;
                mdbPg2[entryOff + mdbSortOff + 2] = 0x00;
                mdbPg2[entryOff + mdbSortOff + 3] = 0x00;
                mdbPatched++;
            }
        }
        Assert.True(mdbPatched > 0);
        NativeImageReport mdbReport = NativeImageInspector.VerifyStandalone(mdbLang9999);
        Assert.DoesNotContain(mdbReport.Findings, f => f.Severity == StructuralSeverity.Fault);
        Assert.Contains(mdbReport.Findings, f => f.Severity == StructuralSeverity.Unresolved && f.Code == "NotModelled.SortOrder");
        Assert.False(mdbReport.IsValid);
    }

    [Theory]
    [InlineData("ha0", "ha1", "ha2")]
    [InlineData("hm0", "hm1", "hm2")]
    public void R_q108_appendchunk_kept_snapshots_verify_standalone_and_match_row4_empty_memo_structurally(
        string setupHandle,
        string afterAppendHandle,
        string afterReadOnlyHandle)
    {
        // evidence/r-q108-ready-gate/ado-appendchunk-and-readonly-actions-accdb-mdb (1f936240d0.a1):
        // ha0/ha1/ha2 (ACCDB) and hm0/hm1/hm2 (Jet 4 MDB) all verify standalone with 0 findings;
        // Row 4 (ID=4, failed odd-byte VT_UI1 AppendChunk on Memo) persists M="" (empty string, NOT NULL).
        string recordPath = Path.Combine(
            RepoRoot(),
            "evidence",
            "r-q108-ready-gate",
            "ado-appendchunk-and-readonly-actions-accdb-mdb",
            "r-q108-ready-gate.ado-appendchunk-and-readonly-actions-accdb-mdb.1f936240d0.a1.json");
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(recordPath);
        byte[] ReadHandle(string hName)
        {
            HandleEvent ev = record.Capture!.Events.OfType<HandleEvent>().Last(h =>
                h.Op == "read" && h.Handle == hName && h.Success && h.Bytes is not null);
            return Convert.FromHexString(ev.Bytes!);
        }

        byte[] setupBytes = ReadHandle(setupHandle);
        byte[] afterAppendBytes = ReadHandle(afterAppendHandle);
        byte[] afterRoBytes = ReadHandle(afterReadOnlyHandle);
        FormatDescriptor d = FormatDescriptor.Jet4Family;

        foreach ((string label, byte[] img) in new[] { (setupHandle, setupBytes), (afterAppendHandle, afterAppendBytes), (afterReadOnlyHandle, afterRoBytes) })
        {
            NativeImageReport rep = NativeImageInspector.VerifyStandalone(img, d);
            Assert.True(
                rep.IsValid && rep.Findings.Count == 0,
                $"{label}: {string.Join("; ", rep.Findings.Select(f => $"{f.Severity}:{f.Code}@{f.Path}: {f.Message}"))}");
        }

        // Verify Row 4 in ACE's kept after-appendchunk snapshot has M == "" (Text) rather than Null.
        NativeImageReport afterRep = NativeImageInspector.VerifyStandalone(afterAppendBytes, d);
        InspectedTable tableT = Assert.Single(afterRep.UserTables, t => string.Equals(t.Entry.Name, "T", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(10, tableT.Rows.Count);
        InspectedRow row4 = Assert.Single(tableT.Rows, r => r.Values[0].Kind == NativeKind.Long && r.Values[0].Integer == 4);
        Assert.Equal(NativeKind.LongBinary, row4.Values[1].Kind);
        Assert.Equal(new byte[] { 0x41, 0x42 }, row4.Values[1].Bytes);
        Assert.Equal(NativeKind.Text, row4.Values[2].Kind);
        Assert.Equal("", row4.Values[2].Text);

        byte[] BuildWithRow4Memo(string? row4Memo)
        {
            using var file = new MemoryDatabaseFile([.. setupBytes], d.PageSize);
            var cache = new PageCache(file, file.Incarnation, d.PageSize, 256);
            var pub = new DirectPublicationTarget(file);
            using var ws = new TransactionCoordinator(new LockerId(1)) { Publisher = pub, Clock = static () => TimeSpan.Zero };

            (int Id, byte[]? B, string? M)[] rows =
            [
                (1, [0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07], "Hello World"),
                (2, [0x41, 0x00, 0x42, 0x00, 0x43, 0x00, 0x44, 0x00], "X"),
                (3, [0x41, 0x00, 0x42, 0x00, 0x43, 0x00], "AB"),
                (4, [0x41, 0x42], row4Memo),
                (5, null, ""),
                (6, null, null),
                (7, null, null),
                (8, null, null),
                (20, [0xAA, 0x55, 0xCC, 0xDD], "Cli Batch"),
                (21, [0x41, 0x00, 0x42, 0x00, 0x43, 0x00, 0x44, 0x00], "AB"),
            ];

            foreach ((int id, byte[]? b, string? m) in rows)
            {
                ulong extent = Math.Max(file.PageCount, cache.KnownExtentPages);
                CatalogSnapshot cat = CatalogBootstrap.Open(cache, d, extent, out _, readProperties: true)!;
                CatalogEntry entryT = cat.Entries.Single(e => string.Equals(e.Name, "T", StringComparison.OrdinalIgnoreCase));
                TableDefSegmentView view = TableDefSegmentView.Open((uint)entryT.Id, pg =>
                {
                    using PagePin? p = cache.Pin(pg).Pin;
                    return p?.Bytes.ToArray();
                }, d, (int)extent, out _)!;
                TableDefinition tdT = TableDefDecoder.Decode(view, (uint)entryT.Id, d, out _)!;
                var blobSource = new PageSource(cache, overlay: null);
                PropertyBlob? props = entryT.Properties is { Length: > 0 } raw ? PropertyBlob.Read(raw, out _) : null;
                using MutationSemantics sem = MutationSemantics.Compile(entryT.Name, tdT, props, NoRules.Instance, d.IndexDescriptor);
                var editCtx = new TableEditContext(sem, new StoredUniqueProbe(cache, d, tdT, extent), 1033, hasRelationships: false, new TableFootprints(cache, d, tdT, extent));
                using TableCursor cursor = TableCursor.Open(blobSource, d, tdT, extent, 0, out _)!;
                using var frame = new EditFrame(editCtx, cursor, ws);
                Assert.True(frame.AddNew().Succeeded);
                Assert.True(frame.AssignNative(tdT.Columns[0], new NativeValue(NativeKind.Long) { Integer = id }).Succeeded);
                if (b is not null)
                {
                    Assert.True(frame.AssignNative(tdT.Columns[1], new NativeValue(NativeKind.LongBinary) { Bytes = b }).Succeeded);
                }
                if (m is not null)
                {
                    Assert.True(frame.AssignNative(tdT.Columns[2], new NativeValue(NativeKind.Text) { Text = m }).Succeeded);
                }
                UpdateOutcome upd = frame.Update();
                Assert.True(upd.Succeeded, upd.Detail);
            }
            return file.Snapshot();
        }

        // Exact 10 rows with ID=4 M="" matches ACE's kept snapshot with 0 findings.
        byte[] matchedCandidate = BuildWithRow4Memo("");
        NativeImageVerdict matched = NativeImageComparison.Compare(afterAppendBytes, matchedCandidate, d);
        Assert.True(
            matched.Status == ComparisonStatus.Matched && matched.Findings.Count == 0,
            $"{afterAppendHandle}: status={matched.Status}; findings={string.Join("; ", matched.Findings.Select(f => $"{f.Severity}:{f.Code}@{f.Path}: {f.Message}"))}");

        // Negative control: ID=4 with M=NULL reproduces the RowExcessInCandidate/RowMissingInCandidate fault on table[T].rows.
        byte[] nullRow4Candidate = BuildWithRow4Memo(null);
        NativeImageVerdict mismatched = NativeImageComparison.Compare(afterAppendBytes, nullRow4Candidate, d);
        Assert.Equal(ComparisonStatus.Mismatched, mismatched.Status);
        Assert.Contains(mismatched.Findings, f => f.Code == "RowExcessInCandidate" && f.Path == "table[T].rows");
        Assert.Contains(mismatched.Findings, f => f.Code == "RowMissingInCandidate" && f.Path == "table[T].rows");
    }

    private sealed class NoRules : IMutationRuleBinder
    {
        public static readonly NoRules Instance = new();
        public IFieldDefault? BindDefault(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted) { notAdmitted = "no-default"; return null; }
        public IMutationRule? BindFieldRule(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted) { notAdmitted = "no-field-rule"; return null; }
        public IMutationRule? BindTableRule(TableDefinition table, string text, out string? notAdmitted) { notAdmitted = "no-table-rule"; return null; }
    }
}
