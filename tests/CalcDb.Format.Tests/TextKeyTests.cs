using System.Text;

namespace CalcDb.Format.Tests;

/// <summary>
/// W-04/weight-tables-per-sort-order: the compiled General-family sort descriptors and the Text key codec against the
/// book's source-derived witnesses (II-05 §§5–6, F-33; T-IDX-04 framing, T-IDX-25 coverage). These witnesses are the
/// pinned reference's behaviour, not native expectations: the native comparison is CalcDb.Isam.Tests'
/// NativeTextKeyTests over retained ACE files (R-SORT-3).
/// </summary>
public sealed class TextKeyTests
{
    private static string Key(SortDescriptor sort, string text, bool ascending = true)
    {
        var codec = new FieldKeyCodec(NativeTypes.Text, sort);
        byte[] key = new byte[codec.MaxFieldBytes];
        Assert.True(IndexKeys.TryWriteField(key, codec, ascending, KeyValue.OfText(text.AsMemory()), out int written));
        return Convert.ToHexString(key, 0, written);
    }

    private static SortDescriptor G => SortDescriptors.General;
    private static SortDescriptor L => SortDescriptors.GeneralLegacy;

    private static string SeekKey(SortDescriptor sort, string text)
    {
        var codec = new FieldKeyCodec(NativeTypes.Text, sort);
        byte[] key = new byte[codec.MaxFieldBytesFor(text.Length)];
        Assert.True(IndexKeys.TryWriteField(key, codec, true, KeyValue.OfText(text.AsMemory()), out int written, TextKeyExtent.WholeSeekArgument));
        return Convert.ToHexString(key, 0, written);
    }

    [Theory]
    [InlineData(TextSortFamily.General)]
    [InlineData(TextSortFamily.General97)]
    public void A_Seek_argument_is_encoded_whole_and_a_stored_value_cut_to_255_units(TextSortFamily family)
    {
        // R-CURSOR-1 CUR-SEEK (r-cursor-1-seek-keys/over-length-text-keys): A×256 is a different key from the stored A×255;
        // trailing blanks go in both extents; a 100,000-unit argument encodes (its scratch is rented, not stacked).
        SortDescriptor sort = family == TextSortFamily.General ? G : SortDescriptors.General97;
        string a255 = new('A', 255);
        Assert.Equal(Key(sort, a255), Key(sort, a255 + "x"));
        Assert.NotEqual(Key(sort, a255), SeekKey(sort, a255 + "A"));
        Assert.Equal(Key(sort, a255), SeekKey(sort, a255 + "   "));
        Assert.Equal(Key(sort, "abc"), SeekKey(sort, "abc"));
        Assert.True(SeekKey(sort, new string('A', 100_000)).Length > 2 * 100_000);
    }

    [Fact]
    public void Descriptors_compile_from_the_pinned_inputs_and_cover_every_code_unit()
    {
        // T-IDX-25 (structure only): 65,536 unit rows per order; the inputs are the A-01 identities, checked at load.
        foreach (SortDescriptor sort in new[] { G, L, SortDescriptors.General97 })
        {
            Assert.All(sort.Inputs, i => Assert.Matches("^[0-9a-f]{64}$", i.Sha256));
            Assert.Matches("^[0-9a-f]{64}$", sort.ContentHash);
            Assert.DoesNotContain(sort.Inputs, i => i.Sha256 == sort.ContentHash);
            int classified = 0;
            for (int c = 0; c < 65536; c++)
            {
                classified += Enum.IsDefined(sort.ClassOf((char)c)) ? 1 : 0;
            }
            Assert.Equal(65536, classified);
        }
        Assert.Equal(["S-JACK-RES-GEN", "S-JACK-RES-GEN-EXT"], G.Inputs.Select(i => i.SourceId));
        Assert.Equal(["S-JACK-RES-GENLEG", "S-JACK-RES-GENLEG-EXT"], L.Inputs.Select(i => i.SourceId));
        Assert.Equal(["S-JACK-RES-GEN97", "S-JACK-RES-GEN97-MAP"], SortDescriptors.General97.Inputs.Select(i => i.SourceId));
        Assert.Equal("be0a2139b087a227d14cafd4ea231306a5a3a862", SortDescriptors.SourceCommit);
    }

    [Theory]
    [InlineData(1033, 1, TextSortFamily.General)]
    [InlineData(1033, 0, TextSortFamily.GeneralLegacy)]
    [InlineData(1033, -1, TextSortFamily.General97)]
    public void The_General_family_is_selected_by_identifier_and_version(int identifier, int version, TextSortFamily family)
    {
        // II-05 §4 table; the byte at +2 is not interpreted.
        Assert.Equal(family, SortDescriptors.Family(new TextSortOrder((ushort)identifier, 0x5A, (sbyte)version), out SortOrderRefusal refusal));
        Assert.Equal(SortOrderRefusal.None, refusal);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1033, 2)]
    [InlineData(1029, 1)]
    [InlineData(1053, 0)]
    [InlineData(1041, 1)]
    public void Other_descriptors_are_NotModelled_SortOrder_never_a_fallback(int identifier, int version)
    {
        // T-IDX-06 / T-CAT-05: identifier zero, an unexplained version and tailored orders get the named refusal.
        Assert.Null(SortDescriptors.For(new TextSortOrder((ushort)identifier, 0, (sbyte)version), out SortOrderRefusal refusal));
        Assert.Equal(SortOrderRefusal.NotModelled, refusal);
    }

    [Theory]
    [InlineData("A", "7F4A0100", "80B5FEFF00")]
    [InlineData("Aé", "7F4A5101020E00", "80B5AEFEFDF1FF00")]
    public void General_Legacy_matches_the_II_05_5_1_witnesses(string text, string ascending, string descending)
    {
        Assert.Equal(ascending, Key(L, text));
        Assert.Equal(descending, Key(L, text, ascending: false));
    }

    [Theory]
    [InlineData("A", "7F0E020100", "80F1FDFEFF00")]
    [InlineData("Aé", "7F0E020E2101020E00", "80F1FDF1DEFEFDF1FF00")]
    public void General_matches_the_II_05_5_1_witnesses(string text, string ascending, string descending)
    {
        Assert.Equal(ascending, Key(G, text));
        Assert.Equal(descending, Key(G, text, ascending: false));
    }

    [Fact]
    public void Case_combining_marks_NUL_and_trailing_spaces_follow_the_table()
    {
        // II-05 §5.1: A and a share primary weights; e + U+0301 equals é; NUL and trailing U+0020 carry no weight.
        foreach (SortDescriptor sort in new[] { G, L })
        {
            Assert.Equal(Key(sort, "A"), Key(sort, "a"));
            Assert.Equal(Key(sort, "é"), Key(sort, "é"));
            Assert.Equal(Key(sort, "A"), Key(sort, "A\u0000"));
            Assert.Equal(Key(sort, "A"), Key(sort, "A  "));
            Assert.NotEqual(Key(sort, "A"), Key(sort, "A\t"));
            Assert.NotEqual(Key(sort, "A"), Key(sort, " A"));
        }
        // Æ is the expansion of A E in both (primary bytes equal), and an internal space is a weight.
        Assert.StartsWith("7F0E020E21", Key(G, "Æ"));
        Assert.StartsWith("7F07020E02", Key(G, " A"));
        Assert.Equal(Key(G, ""), Key(G, " "));
    }

    [Fact]
    public void Unprintable_positions_count_units_with_inline_bytes()
    {
        // BUG-HRV-009: Northwind.MDB leaf 790[43] + lab-hrv-b2.northwind-mdb-eszett-seek.750a001efd.a1 prove ACE 16
        // GeneralLegacy advances the positional offset by all placeholders emitted for multi-letter Latin expansions
        // (Æ -> 4A 51, 2 placeholders -> next offset 0x0F, matching AE\u0001).
        Assert.Equal("7F4A510101010180" + "0F0603" + "00", Key(L, "Æ\u0001"));
        Assert.Equal("7F4A510101010180" + "0F0603" + "00", Key(L, "AE\u0001"));
    }

    [Fact]
    public void GeneralLegacy_eszett_and_non_latin_two_byte_weights_emit_expected_placeholders_and_offsets()
    {
        // BUG-HRV-009: Northwind.MDB leaf 790[43] / lab-hrv-b2.northwind-mdb-eszett-seek.750a001efd.a1 ("NuNuCa Nuß-Nougat-Creme")
        // 'ß' (6B6B) emits 2 placeholders and advances positional offset by 2 so '-' and '-' get 8033 and 804B.
        string eszettKey = Key(L, "NuNuCa Nuß-Nougat-Creme");
        Assert.Contains("8033", eszettKey);
        Assert.Contains("804B", eszettKey);
        Assert.DoesNotContain("802F", eszettKey);
        Assert.DoesNotContain("8047", eszettKey);

        // BUG-HRV-019: Greek Alpha (U+0391 -> 79 0C) and accented Greek words ("Πλήθος" in ucanaccess-badDb.accdb
        // MSysObjects leaf 7 slot 55 / lab-hrv-b17.ucanaccess-badDb-greek-seek) + Japanese/CJK ("漢字仮名交じり文" in
        // jackcess-testUnicodeCompV2003.mdb leaf 57 slot 7 / lab-hrv-b4) emit 1 placeholder per 2-byte non-Latin character
        // and advance positional offset by 1 (offset=1 -> 0x0B for "\u0391\u0001").
        Assert.Equal("7F790C01010101800B060300", Key(L, "\u0391\u0001"));
        Assert.EndsWith("0102020500", Key(L, "Πλήθος"));
        Assert.Equal("7FC0B6ACACA00DA5479FBE7F137F43B6F6010202020202030101FF0280FF8000", Key(L, "漢字仮名交じり文"));
    }

    [Fact]
    public void General_weights_surrogates_per_unit()
    {
        // II-05 §5.3: the pair D83D DE00, unit by unit, not as a scalar.
        Assert.Equal("7FB03FB6FC013F3F00", Key(G, "😀"));
        // General – Legacy gives both halves no weight; General ignores U+D880..U+DB7F high surrogates.
        Assert.Equal(Key(L, ""), Key(L, "😀"));
        Assert.Equal(TextRecordClass.Ignored, G.ClassOf('\uD900'));
        Assert.Equal(TextRecordClass.International, G.ClassOf('\uDB80'));
    }

    [Fact]
    public void General_97_packs_secondaries_into_nibbles()
    {
        // II-05 §5.3: A is significant (G 60), é primary 66 with nibble 4; descending complements and adds no 00.
        Assert.Equal("7F60660240", Key(SortDescriptors.General97, "Aé"));
        Assert.Equal("809F99FDBF", Key(SortDescriptors.General97, "Aé", ascending: false));
        Assert.Equal("7F6000", Key(SortDescriptors.General97, "A"));
        // An unmapped extended unit is ignored; a mapped one takes its base record (U+0152 maps into the base table).
        Assert.Equal(TextRecordClass.Ignored, SortDescriptors.General97.ClassOf('Ѐ'));
        Assert.NotEqual(TextRecordClass.Ignored, SortDescriptors.General97.ClassOf('Œ'));
    }

    [Fact]
    public void Only_the_first_255_units_are_indexed_then_trailing_spaces_removed()
    {
        string a255 = new('A', 255);
        Assert.Equal(Key(G, a255), Key(G, a255 + "B"));
        Assert.Equal(Key(G, new string('A', 254)), Key(G, new string('A', 254) + " " + "B"));
    }

    [Fact]
    public void A_compound_key_with_mixed_directions_and_Null_is_figure_F_33()
    {
        // F-33: (Long ASC, Text General DESC, nullable Long ASC) for (42, "Aé", Null): sixteen key bytes.
        Span<byte> key = stackalloc byte[64];
        Assert.True(IndexKeys.TryWriteField(key, NativeTypes.Long, true, new KeyValue(KeyValueKind.Integer, Integer: 42), out int a));
        Assert.True(IndexKeys.TryWriteField(key[a..], new FieldKeyCodec(NativeTypes.Text, G), false, KeyValue.OfText("Aé".AsMemory()), out int b));
        Assert.True(IndexKeys.TryWriteField(key[(a + b)..], NativeTypes.Long, true, KeyValue.Null, out int c));
        Assert.Equal("7F8000002A" + "80F1FDF1DEFEFDF1FF00" + "00", Convert.ToHexString(key[..(a + b + c)]));
    }

    private static string Finished(byte[] key)
    {
        int length = IndexKeys.FinishComposite(key, key.Length);
        return Convert.ToHexString(key, 0, length);
    }

    private static byte[] TextKey(int count, params byte[] tail)
    {
        string encoded = Key(G, new string('A', count));
        return [.. Convert.FromHexString(encoded), .. tail];
    }

    [Fact]
    public void Long_keys_are_shortened_to_508_bytes_and_a_digest_of_the_rest()
    {
        // II-05 §6 bit-by-bit fixtures where the final byte is 00 (the pinned rule and ACE's agree); the others follow
        // ACE (r-sort-3/create-keys-accdb, NativeTextKeyTests): the final byte is part of the digest.
        byte[] a253 = TextKey(253);
        Assert.Equal(509, a253.Length);
        Assert.Equal(Convert.ToHexString(a253), Finished((byte[])a253.Clone()));
        byte[] a253Null = TextKey(253, 0x00);
        Assert.Equal(510, a253Null.Length);
        Assert.Equal(Convert.ToHexString(a253Null), Finished((byte[])a253Null.Clone()));
        byte[] a254 = TextKey(254);
        Assert.Equal(511, a254.Length);
        Assert.Equal(Convert.ToHexString(a254, 0, 508) + "0F81", Finished(a254));
        byte[] a255 = TextKey(255);
        Assert.Equal(513, a255.Length);
        Assert.Equal(Convert.ToHexString(a255, 0, 508) + "27A5", Finished(a255));
        // The pinned rule gives FC B8 (CC excluded); ACE's adds CC into the first digest byte.
        byte[] synthetic = [.. new byte[508], 0xAA, 0xBB, 0xCC];
        Assert.Equal(Convert.ToHexString(new byte[508]) + "30B8", Finished(synthetic));
        // The pinned rule's collision of (A×255, Long 1) and (A×255, Long 2) at 91 58 does not happen in ACE.
        byte[] long1 = TextKey(255, 0x7F, 0x80, 0x00, 0x00, 0x01);
        byte[] long2 = TextKey(255, 0x7F, 0x80, 0x00, 0x00, 0x02);
        Assert.EndsWith("9058", Finished(long1));
        Assert.EndsWith("9358", Finished(long2));
    }

    [Fact]
    public void Leading_unprintable_modifiers_and_general_prolonged_marks_match_r_q73_q2_ACE_bytes()
    {
        // evidence/r-q73-lab-ready-gate/textkeys-general-modifier-prolonged-and-polish-accdb-mdb (r-q73-q2.a1):
        // BUG-HRV-034: leading UnprintableModifier starts secondary without advancing positional offset on 1033/1 and 1033/0.
        Assert.Equal("7F010101018007068200", Key(G, "\u3099-"));
        Assert.Equal("7F010101018007068200", Key(G, "\u309A-"));
        Assert.Equal("7F010C0101018007068200", Key(G, "\u0301-"));
        Assert.Equal("7F0E2101010E00", Key(G, "\u3099é"));

        Assert.Equal("7F010101018007068200", Key(L, "\u3099-"));
        Assert.Equal("7F010C0101018007068200", Key(L, "\u0301-"));
        Assert.Equal("7F5101010E00", Key(L, "\u3099é"));

        // BUG-HRV-035: General (1033/1) derives prolonged mark (U+30FC / U+FF70) identically to GeneralLegacy using General's primaries.
        Assert.Equal("7FFFFF0100", Key(G, "\u30FC"));
        Assert.Equal("7FFFFF01010101800B068200", Key(G, "\u30FC-"));
        Assert.Equal("7F7F0A7F02010101FF9C0280FF8000", Key(G, "カー"));
        Assert.Equal("7F7F0B7F03010101FF9C0280FF8000", Key(G, "キー"));
        Assert.Equal("7F7F027F02010101FF9C0280FF8000", Key(G, "ア\uFF70"));
        Assert.Equal("7F0E020E020100", Key(G, "Aー"));
    }

    private const string PinnedGeneralHash = "ae42cb01460e33fb59fe0dfe623da0193422932ad5ac5f1932e57d901c48daa7";

    private const string PinnedGeneralLegacyHash = "e3012db19c13580f9eeb9d1d13ba838d80d34035d35575e96778062cc78756de";

    private const string PinnedGeneral97Hash = "16f0869a1d3c74154590bad871cad2212906276f76b91688096d5a27e6b1e4bf";

    [Fact]
    public void Pinned_sort_descriptors_keep_exact_content_hash_record_count_and_crlf_parity()
    {
        // W-04/weight-tables-per-sort-order, PRD-05: span-based compiler and lazy ContentHash preserve bit-exact output.
        Assert.Equal(56_357, G.RecordCount);
        Assert.Equal(PinnedGeneralHash, G.ContentHash);
        Assert.Same(G.ContentHash, G.ContentHash);

        Assert.Equal(35_888, L.RecordCount);
        Assert.Equal(PinnedGeneralLegacyHash, L.ContentHash);
        Assert.Same(L.ContentHash, L.ContentHash);

        Assert.Equal(141, SortDescriptors.General97.RecordCount);
        Assert.Equal(PinnedGeneral97Hash, SortDescriptors.General97.ContentHash);
        Assert.Same(SortDescriptors.General97.ContentHash, SortDescriptors.General97.ContentHash);

        // CRLF + extra trailing newlines compile to the exact same bit-for-bit descriptor.
        byte[] legBaseCrlf = ToCrlfWithTrailingBlankLines(SortDescriptors.LoadResourceBytes(SortDescriptors.LegBase));
        byte[] legExtCrlf = ToCrlfWithTrailingBlankLines(SortDescriptors.LoadResourceBytes(SortDescriptors.LegExt));
        SortDescriptor crlfLegacy = SortTableCompiler.CompileGeneralFamily(
            TextSortFamily.GeneralLegacy,
            legBaseCrlf,
            legExtCrlf,
            [SortDescriptors.LegBase, SortDescriptors.LegExt]);
        Assert.Equal(L.RecordCount, crlfLegacy.RecordCount);
        Assert.Equal(PinnedGeneralLegacyHash, crlfLegacy.ContentHash);

        byte[] g97BaseCrlf = ToCrlfWithTrailingBlankLines(SortDescriptors.LoadResourceBytes(SortDescriptors.G97Base));
        byte[] g97MapCrlf = ToCrlfWithTrailingBlankLines(SortDescriptors.LoadResourceBytes(SortDescriptors.G97Map));
        SortDescriptor crlfG97 = SortTableCompiler.CompileGeneral97(
            g97BaseCrlf,
            g97MapCrlf,
            [SortDescriptors.G97Base, SortDescriptors.G97Map]);
        Assert.Equal(SortDescriptors.General97.RecordCount, crlfG97.RecordCount);
        Assert.Equal(PinnedGeneral97Hash, crlfG97.ContentHash);
    }

    [Fact]
    public void SortTableCompiler_rejects_malformed_inputs_with_InvalidDataException()
    {
        SortSourceIdentity[] dummyInputs =
        [
            new SortSourceIdentity("TEST-BASE", "base.txt", 0, "0"),
            new SortSourceIdentity("TEST-EXT", "ext.txt", 0, "0"),
        ];

        byte[] validBase = BuildRepeatedLines("X", 256);
        byte[] validExt = BuildRepeatedLines("X", 0x10000 - 256 - 0x800);

        // Wrong family argument
        Assert.Throws<ArgumentException>(() => SortTableCompiler.CompileGeneralFamily(TextSortFamily.General97, validBase, validExt, dummyInputs));

        // Bad record counts (empty, too few, too many)
        Assert.Throws<InvalidDataException>(() => SortTableCompiler.CompileGeneralFamily(TextSortFamily.General, [], validExt, dummyInputs));
        Assert.Throws<InvalidDataException>(() => SortTableCompiler.CompileGeneralFamily(TextSortFamily.General, BuildRepeatedLines("X", 255), validExt, dummyInputs));
        Assert.Throws<InvalidDataException>(() => SortTableCompiler.CompileGeneralFamily(TextSortFamily.General, BuildRepeatedLines("X", 257), validExt, dummyInputs));
        Assert.Throws<InvalidDataException>(() => SortTableCompiler.CompileGeneralFamily(TextSortFamily.General, validBase, BuildRepeatedLines("X", 10), dummyInputs));

        // Malformed records in base table (empty line, invalid class, bad shapes, invalid hex)
        string[] badRecords =
        [
            "",
            "Q4A",
            "X1",
            "I4A",
            "I4A,1,2",
            "Z4A,1",
            "Z4A,1,2",
            "Z4A,1,1,",
            "P",
            "P1234",
            "P" + new string('A', 512),
            "S4G",
            "SG",
            "I4A,ZZ",
            "U!",
            "Z4A,0G,1",
            "s4A",
        ];
        foreach (string bad in badRecords)
        {
            byte[] badBase = BuildLinesWithReplacement("X", 256, 7, bad);
            Assert.Throws<InvalidDataException>(() => SortTableCompiler.CompileGeneralFamily(TextSortFamily.General, badBase, validExt, dummyInputs));
        }

        // Non-ASCII byte inside hex field is rejected
        byte[] nonAsciiBase = BuildLinesWithReplacement("X", 256, 3, "S4A");
        int s4aOffset = Encoding.ASCII.GetString(nonAsciiBase).IndexOf("S4A", StringComparison.Ordinal);
        nonAsciiBase[s4aOffset + 2] = 0xFF;
        Assert.Throws<InvalidDataException>(() => SortTableCompiler.CompileGeneralFamily(TextSortFamily.General, nonAsciiBase, validExt, dummyInputs));

        // General 97 grammar violations (disallowed class, bad secondary nibble)
        Assert.Throws<InvalidDataException>(() => SortTableCompiler.CompileGeneral97(BuildLinesWithReplacement("X", 256, 5, "U03"), "338,140\n"u8, dummyInputs));
        Assert.Throws<InvalidDataException>(() => SortTableCompiler.CompileGeneral97(BuildLinesWithReplacement("X", 256, 5, "P0C"), "338,140\n"u8, dummyInputs));
        Assert.Throws<InvalidDataException>(() => SortTableCompiler.CompileGeneral97(BuildLinesWithReplacement("X", 256, 5, "Z4A,1,"), "338,140\n"u8, dummyInputs));
        Assert.Throws<InvalidDataException>(() => SortTableCompiler.CompileGeneral97(BuildLinesWithReplacement("X", 256, 5, "I66,10"), "338,140\n"u8, dummyInputs));
        Assert.Throws<InvalidDataException>(() => SortTableCompiler.CompileGeneral97(BuildLinesWithReplacement("X", 256, 5, "I66,"), "338,140\n"u8, dummyInputs));
        Assert.Throws<InvalidDataException>(() => SortTableCompiler.CompileGeneral97(BuildLinesWithReplacement("X", 256, 5, "I66,0102"), "338,140\n"u8, dummyInputs));

        // General 97 malformed mappings
        string[] badMappings = ["", "338", "abc,140", "338,xyz", "255,10", "65536,10", "338,-1", "338,256", "338,140,1"];
        foreach (string badMap in badMappings)
        {
            byte[] mapBytes = Encoding.ASCII.GetBytes(badMap + "\n");
            Assert.Throws<InvalidDataException>(() => SortTableCompiler.CompileGeneral97(validBase, mapBytes, dummyInputs));
        }

        // Valid odd-length hex, lowercase hex, interior CR, empty optional hex fields, and trailing-comma fields
        byte[] edgeBase = BuildLinesWithReplacements(
            "X",
            256,
            [
                (1, "S7"),
                (2, "S4\ra"),
                (3, "I4A,"),
                (4, "Z4A,,"),
                (5, "Z4A,,1"),
                (6, "S4B,ignored"),
            ]);
        SortDescriptor compiled = SortTableCompiler.CompileGeneralFamily(TextSortFamily.General, edgeBase, validExt, dummyInputs);
        Assert.Equal(TextRecordClass.Simple, compiled.ClassOf('\u0001'));
        Assert.Equal("7F070100", Key(compiled, "\u0001"));
        Assert.Equal(TextRecordClass.Simple, compiled.ClassOf('\u0002'));
        Assert.Equal("7F4A0100", Key(compiled, "\u0002"));
        Assert.Equal(TextRecordClass.International, compiled.ClassOf('\u0003'));
        Assert.Equal("7F4A0100", Key(compiled, "\u0003"));
        Assert.Equal(TextRecordClass.InternationalFlagged, compiled.ClassOf('\u0004'));
        Assert.Equal(TextRecordClass.InternationalFlagged, compiled.ClassOf('\u0005'));
        Assert.Equal("7F4B0100", Key(compiled, "\u0006"));
    }

    [Fact]
    public void CompileGeneralFamily_stays_within_bounded_allocation_budget_and_hashes_lazily()
    {
        // RQ-PERF-01/02, The Plan §3.2: steady-state compilation allocates only the final descriptor arrays
        // (_directory + _records + _payload: ~1.54 MB General, ~1.05 MB GeneralLegacy vs 38.9 MB / 24.8 MB previously)
        // and defers ContentHash serialization/SHA-256 until first read.
        byte[] genBase = SortDescriptors.LoadResourceBytes(SortDescriptors.GenBase);
        byte[] genExt = SortDescriptors.LoadResourceBytes(SortDescriptors.GenExt);
        SortSourceIdentity[] genInputs = [SortDescriptors.GenBase, SortDescriptors.GenExt];

        byte[] legBase = SortDescriptors.LoadResourceBytes(SortDescriptors.LegBase);
        byte[] legExt = SortDescriptors.LoadResourceBytes(SortDescriptors.LegExt);
        SortSourceIdentity[] legInputs = [SortDescriptors.LegBase, SortDescriptors.LegExt];

        // Warm JIT + ArrayPool once
        SortDescriptor warmGen = SortTableCompiler.CompileGeneralFamily(TextSortFamily.General, genBase, genExt, genInputs);
        Assert.Equal(PinnedGeneralHash, warmGen.ContentHash);
        SortDescriptor warmLeg = SortTableCompiler.CompileGeneralFamily(TextSortFamily.GeneralLegacy, legBase, legExt, legInputs);
        Assert.Equal(PinnedGeneralLegacyHash, warmLeg.ContentHash);

        // Measure across three runs and take the minimum so a concurrent Gen2 GC clearing ArrayPool TLS cannot flake.
        long genAllocated = long.MaxValue;
        SortDescriptor compiledGen = null!;
        for (int i = 0; i < 3; i++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            compiledGen = SortTableCompiler.CompileGeneralFamily(TextSortFamily.General, genBase, genExt, genInputs);
            genAllocated = Math.Min(genAllocated, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        long legAllocated = long.MaxValue;
        SortDescriptor compiledLeg = null!;
        for (int i = 0; i < 3; i++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            compiledLeg = SortTableCompiler.CompileGeneralFamily(TextSortFamily.GeneralLegacy, legBase, legExt, legInputs);
            legAllocated = Math.Min(legAllocated, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        Assert.Equal(56_357, compiledGen.RecordCount);
        Assert.Equal(35_888, compiledLeg.RecordCount);

        // Final arrays alone are ~1.54 MB (General) and ~1.05 MB (GeneralLegacy); keep tight cap well below old 38.9 MB / 24.8 MB
        Assert.InRange(genAllocated, 1_000_000, 2_200_000);
        Assert.InRange(legAllocated, 700_000, 1_600_000);

        // First ContentHash read computes lazily (allocating serialization buffer + hex string); second read allocates zero bytes
        long firstHashBefore = GC.GetAllocatedBytesForCurrentThread();
        string firstHash = compiledGen.ContentHash;
        long firstHashAlloc = GC.GetAllocatedBytesForCurrentThread() - firstHashBefore;
        Assert.Equal(PinnedGeneralHash, firstHash);
        Assert.True(firstHashAlloc > 1_000_000);

        long hashBefore = GC.GetAllocatedBytesForCurrentThread();
        string cachedHash = compiledGen.ContentHash;
        long hashSecondAlloc = GC.GetAllocatedBytesForCurrentThread() - hashBefore;
        Assert.Equal(PinnedGeneralHash, cachedHash);
        Assert.Equal(0, hashSecondAlloc);

        Assert.Equal(PinnedGeneralLegacyHash, compiledLeg.ContentHash);
    }

    private static byte[] ToCrlfWithTrailingBlankLines(byte[] lfBytes) =>
        Encoding.ASCII.GetBytes(Encoding.ASCII.GetString(lfBytes).Replace("\n", "\r\n", StringComparison.Ordinal) + "\r\n\r\n");

    private static byte[] BuildRepeatedLines(string line, int count)
    {
        var sb = new StringBuilder((line.Length + 1) * count);
        for (int i = 0; i < count; i++)
        {
            sb.Append(line).Append('\n');
        }
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    private static byte[] BuildLinesWithReplacement(string fill, int count, int replaceIndex, string replacement) =>
        BuildLinesWithReplacements(fill, count, [(replaceIndex, replacement)]);

    private static byte[] BuildLinesWithReplacements(string fill, int count, (int Index, string Value)[] replacements)
    {
        var sb = new StringBuilder((fill.Length + 1) * count + 64);
        for (int i = 0; i < count; i++)
        {
            string value = fill;
            foreach ((int idx, string rep) in replacements)
            {
                if (idx == i)
                {
                    value = rep;
                    break;
                }
            }
            sb.Append(value).Append('\n');
        }
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    [Fact]
    public void SortTableCompiler_builder_growth_preserves_every_record_and_payload_slice()
    {
        // Deterministically exercise all four Builder growth paths:
        // 1. GrowRecords: 33,000 unique records in ~252 KB input (estimatedRecords < 32,768 -> _records starts at 32,768 and doubles).
        // 2. GrowRecordBuckets & GrowSliceTable: 46,000 unique records in ~305 KB input (bucketCapacity 65,536, growAt 45,875).
        // 3. EnsurePayloadCapacity: General97 with 256 x 8-byte primaries (2,048 bytes > initial 512-byte payload buffer).
        SortSourceIdentity[] dummyInputs =
        [
            new SortSourceIdentity("GROW-BASE", "base.txt", 0, "0"),
            new SortSourceIdentity("GROW-EXT", "ext.txt", 0, "0"),
        ];

        static SortDescriptor CompileWithUniqueCount(int uniqueExtCount, SortSourceIdentity[] inputs)
        {
            var baseSb = new StringBuilder(256 * 5);
            for (int i = 0; i < 256; i++)
            {
                baseSb.Append('S').Append((i + 1).ToString("X", System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
            }
            int extCount = 0x10000 - 256 - 0x800;
            var extSb = new StringBuilder(extCount * 6);
            for (int i = 0; i < extCount; i++)
            {
                if (i < uniqueExtCount)
                {
                    extSb.Append('S').Append((0x101 + i).ToString("X", System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
                }
                else
                {
                    extSb.Append("X\n");
                }
            }
            return SortTableCompiler.CompileGeneralFamily(
                TextSortFamily.GeneralLegacy,
                Encoding.ASCII.GetBytes(baseSb.ToString()),
                Encoding.ASCII.GetBytes(extSb.ToString()),
                inputs);
        }

        SortDescriptor grewRecords = CompileWithUniqueCount(33_000, dummyInputs);
        Assert.Equal(256 + 33_000 + 1, grewRecords.RecordCount);
        Assert.Equal("7F01010100", Key(grewRecords, "\u0100"));
        Assert.Equal("7F81E80100", Key(grewRecords, (char)(0x0100 + 32_999) + ""));
        Assert.Equal(TextRecordClass.Ignored, grewRecords.ClassOf((char)(0x0100 + 33_000)));

        SortDescriptor grewBuckets = CompileWithUniqueCount(46_000, dummyInputs);
        Assert.Equal(256 + 46_000 + 1, grewBuckets.RecordCount);
        Assert.Equal("7F01010100", Key(grewBuckets, "\u0100"));
        Assert.Equal("7FB4B00100", Key(grewBuckets, (char)(0x0100 + 45_999) + ""));
        Assert.Equal(TextRecordClass.Ignored, grewBuckets.ClassOf('\uD800'));

        var g97BaseSb = new StringBuilder(256 * 18);
        for (int i = 0; i < 256; i++)
        {
            g97BaseSb.Append("S11223344556677").Append(i.ToString("X2", System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
        }
        SortDescriptor grewPayload = SortTableCompiler.CompileGeneral97(
            Encoding.ASCII.GetBytes(g97BaseSb.ToString()),
            "338,140\n"u8,
            dummyInputs);
        Assert.Equal(257, grewPayload.RecordCount);
        Assert.Equal("7F112233445566778C00", Key(grewPayload, "\u0152"));
    }
}
