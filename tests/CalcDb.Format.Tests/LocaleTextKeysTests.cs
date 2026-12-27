using CalcDb.Format;

namespace CalcDb.Format.Tests;

/// <summary>
/// Locale text key encoding tests for Danish (<c>0x0406</c>), Norwegian (<c>0x0414</c>),
/// German (<c>0x0407</c>), and General (<c>1033, 0, 1</c>) from <c>evidence/r-q67-ready-gate</c>.
/// </summary>
public sealed class LocaleTextKeysTests
{
    private static byte[] EncodeLocale(TextSortOrder sortOrder, string text, bool ascending = true)
    {
        byte[] buf = new byte[LocaleTextKeys.MaxFieldBytesFor(text.Length)];
        Assert.True(LocaleTextKeys.TryEncode(sortOrder, text, ascending, buf, out int written), $"TryEncode failed for '{text}' under {sortOrder}");
        return buf[..written];
    }

    [Fact]
    public void Norwegian_0x0414_weights_match_ACE_r_q67()
    {
        // evidence/r-q67-ready-gate/sort3-np-and-delete-burst-accdb (ed7353154e.a1.json q67-no-0414 page 45):
        // Note: LocaleTextKeys.TryEncode writes marker 0x7F + payload + trailing 0x00.
        TextSortOrder nb = new(LocaleTextKeys.NorwegianId, 0, 0);

        Assert.Equal([0x7F, 0x4A, 0x01, 0x00], EncodeLocale(nb, "a"));
        Assert.Equal([0x7F, 0x78, 0x01, 0x00], EncodeLocale(nb, "z"));
        Assert.Equal([0x7F, 0x79, 0x04, 0x01, 0x00], EncodeLocale(nb, "æ"));
        Assert.Equal([0x7F, 0x79, 0x06, 0x01, 0x00], EncodeLocale(nb, "ø"));
        Assert.Equal([0x7F, 0x79, 0x09, 0x01, 0x00], EncodeLocale(nb, "å"));
        Assert.Equal([0x7F, 0x79, 0x09, 0x01, 0x03, 0x00], EncodeLocale(nb, "aa"));
        Assert.Equal([0x7F, 0x79, 0x09, 0x01, 0x03, 0x00], EncodeLocale(nb, "AA"));
        Assert.Equal([0x7F, 0x79, 0x09, 0x01, 0x03, 0x00], EncodeLocale(nb, "Aa"));

        // Strict ordering: a < z < æ < ø < å < aa, with 'å' distinct from "aa".
        byte[] kA = EncodeLocale(nb, "a");
        byte[] kZ = EncodeLocale(nb, "z");
        byte[] kAe = EncodeLocale(nb, "æ");
        byte[] kOslash = EncodeLocale(nb, "ø");
        byte[] kAring = EncodeLocale(nb, "å");
        byte[] kAa = EncodeLocale(nb, "aa");

        Assert.True(kA.AsSpan().SequenceCompareTo(kZ) < 0);
        Assert.True(kZ.AsSpan().SequenceCompareTo(kAe) < 0);
        Assert.True(kAe.AsSpan().SequenceCompareTo(kOslash) < 0);
        Assert.True(kOslash.AsSpan().SequenceCompareTo(kAring) < 0);
        Assert.True(kAring.AsSpan().SequenceCompareTo(kAa) < 0);

        // Unrecorded non-ASCII in 0x0414 remains refused.
        byte[] buf = new byte[64];
        Assert.False(LocaleTextKeys.TryEncode(nb, "ž", true, buf, out _));
    }

    [Fact]
    public void Danish_0x0406_and_German_0x0407_sorts_and_groups_match_ACE_r_q67()
    {
        // evidence/r-q67-ready-gate/fgi-fgp-fold-and-locale-extra-accdb (2beab66e9a.a1.json q67-loc-0406 / q67-loc-0407):
        TextSortOrder da = new(LocaleTextKeys.DanishId, 0, 0);
        TextSortOrder de = new(LocaleTextKeys.GermanId, 0, 0);

        string[] daOrdered =
        [
            "a", "ae", "b", "o", "oe", "ß", "u", "ue", "ü", "z", "ä", "ø", "ö", "å", "aa",
            "α", "ά", "β", "ς", "а", "б", "в", "е", "ё", "я",
        ];

        for (int i = 1; i < daOrdered.Length; i++)
        {
            byte[] prev = EncodeLocale(da, daOrdered[i - 1]);
            byte[] curr = EncodeLocale(da, daOrdered[i]);
            Assert.True(
                prev.AsSpan().SequenceCompareTo(curr) < 0,
                $"Expected '{daOrdered[i - 1]}' < '{daOrdered[i]}' in Danish 0x0406");
        }

        // Exact equivalence merges matching g06 (Count = 26 including Null): ß == ss, ς == σ, я == Я; å != aa.
        Assert.Equal(EncodeLocale(da, "ß"), EncodeLocale(da, "ss"));
        Assert.Equal(EncodeLocale(da, "ς"), EncodeLocale(da, "σ"));
        Assert.Equal(EncodeLocale(da, "я"), EncodeLocale(da, "Я"));
        Assert.NotEqual(EncodeLocale(da, "å"), EncodeLocale(da, "aa"));

        // German 0x0407 accepts the recorded extended characters ('ø', Greek, Cyrillic) from 2beab66e9a.a1.json o07/g07:
        // ä < å < aa < ae < b < o < ö < ø < oe < ß=ss < u < ü < ue < z < Greek < Cyrillic.
        string[] deOrdered =
        [
            "a", "ä", "å", "aa", "ae", "b", "o", "ö", "ø", "oe", "ß", "u", "ü", "ue", "z",
            "α", "ά", "β", "ς", "а", "б", "в", "е", "ё", "я",
        ];
        for (int i = 1; i < deOrdered.Length; i++)
        {
            byte[] prev = EncodeLocale(de, deOrdered[i - 1]);
            byte[] curr = EncodeLocale(de, deOrdered[i]);
            Assert.True(
                prev.AsSpan().SequenceCompareTo(curr) < 0,
                $"Expected '{deOrdered[i - 1]}' < '{deOrdered[i]}' in German 0x0407");
        }
        Assert.Equal(EncodeLocale(de, "ß"), EncodeLocale(de, "ss"));
        Assert.Equal(EncodeLocale(de, "ς"), EncodeLocale(de, "σ"));
        Assert.Equal(EncodeLocale(de, "я"), EncodeLocale(de, "Я"));

        // Unrecorded tokens stay refused.
        byte[] buf = new byte[64];
        Assert.False(LocaleTextKeys.TryEncode(da, "ž", true, buf, out _));
        Assert.False(LocaleTextKeys.TryEncode(de, "ž", true, buf, out _));
    }

    [Fact]
    public void General_v256_sort_descriptor_encodes_replacement_character_matching_ACE()
    {
        // evidence/r-q67-ready-gate/fgi-fgp-fold-and-locale-extra-accdb (2beab66e9a.a1.json q67-v256 pgv page 50):
        // U+FFFD (row 30 0f, ID=16) encodes as 7F 01 00; U+3042 'あ' (row 30 1d, ID=30) encodes as 7F 7F 02 01 01 01 FF 02 80 FF 80 00.
        var codec = new FieldKeyCodec(NativeTypes.Text, SortDescriptors.General);
        byte[] buf = new byte[codec.MaxFieldBytes];
        Assert.True(IndexKeys.TryWriteField(buf, codec, ascending: true, KeyValue.OfText("\uFFFD".AsMemory()), out int fffdLen));
        Assert.Equal([0x7F, 0x01, 0x00], buf[..fffdLen]);
        Assert.True(IndexKeys.TryWriteField(buf, codec, ascending: true, KeyValue.OfText("あ".AsMemory()), out int kanaLen));
        Assert.Equal([0x7F, 0x7F, 0x02, 0x01, 0x01, 0x01, 0xFF, 0x02, 0x80, 0xFF, 0x80, 0x00], buf[..kanaLen]);
    }

    [Fact]
    public void Czech_Swedish_Japanese_and_German_r_sort_3_overrides_match_ACE_bytes()
    {
        // evidence/r-sort-3/compact-accdb-to-accdb-czech (12e34cd2): U+0308 modifier 0x03, ë (51 sec 05), İ (59 sec 04), Ǆ/ǅ/ǆ (4F 79 05).
        TextSortOrder cz = new(LocaleTextKeys.CzechId, 0, 0);
        Assert.Equal([0x7F, 0x01, 0x03, 0x00], EncodeLocale(cz, "\u0308"));
        Assert.Equal([0x7F, 0x64, 0x01, 0x05, 0x00], EncodeLocale(cz, "o\u0308"));
        Assert.Equal([0x7F, 0x51, 0x01, 0x05, 0x00], EncodeLocale(cz, "ë"));
        Assert.Equal([0x7F, 0x59, 0x01, 0x04, 0x00], EncodeLocale(cz, "İ"));
        Assert.Equal([0x7F, 0x4F, 0x79, 0x05, 0x01, 0x00], EncodeLocale(cz, "Ǆ"));
        Assert.Equal([0x80, 0xB0, 0x86, 0xFA, 0xFE, 0xFF, 0x00], EncodeLocale(cz, "ǅ", ascending: false));
        Assert.Equal([0x7F, 0x4F, 0x79, 0x05, 0x01, 0x00], EncodeLocale(cz, "ǆ"));

        // evidence/r-sort-3/compact-accdb-to-accdb-swedish (27de8234): ø/Ø -> 79 08 (sec 1E).
        TextSortOrder sv = new(LocaleTextKeys.SwedishId, 0, 0);
        Assert.Equal([0x7F, 0x79, 0x08, 0x01, 0x1E, 0x00], EncodeLocale(sv, "ø"));
        Assert.Equal([0x7F, 0x79, 0x08, 0x01, 0x1E, 0x00], EncodeLocale(sv, "Ø"));
        Assert.Equal([0x80, 0x86, 0xF7, 0xFE, 0xE1, 0xFF, 0x00], EncodeLocale(sv, "ø", ascending: false));

        // evidence/r-sort-3/compact-accdb-to-accdb-japanese (dabd64cc): recorded Kanji weights + multi-char "一二".
        TextSortOrder jp = new(LocaleTextKeys.JapaneseId, 0, 0);
        Assert.Equal([0x7F, 0x81, 0x56, 0x01, 0x00], EncodeLocale(jp, "一"));
        Assert.Equal([0x7F, 0x81, 0x56, 0x89, 0xF6, 0x01, 0x00], EncodeLocale(jp, "一二"));
        Assert.Equal([0x7F, 0x82, 0xB6, 0x01, 0x00], EncodeLocale(jp, "漢"));
        Assert.Equal([0x80, 0x7D, 0x49, 0xFE, 0xFF, 0x00], EncodeLocale(jp, "漢", ascending: false));
        Assert.Equal([0x7F, 0x84, 0xDC, 0x01, 0x00], EncodeLocale(jp, "国"));
        Assert.Equal([0x7F, 0x85, 0x61, 0x01, 0x00], EncodeLocale(jp, "三"));
        Assert.Equal([0x7F, 0x88, 0xBA, 0x01, 0x00], EncodeLocale(jp, "中"));
        Assert.Equal([0x7F, 0x88, 0xD1, 0x01, 0x00], EncodeLocale(jp, "丁"));
        Assert.Equal([0x7F, 0x89, 0xF6, 0x01, 0x00], EncodeLocale(jp, "二"));
        Assert.Equal([0x7F, 0x8F, 0x47, 0x01, 0x00], EncodeLocale(jp, "國"));
        Assert.Equal([0x7F, 0x98, 0x6A, 0x01, 0x00], EncodeLocale(jp, "豈"));

        // evidence/r-sort-3/compact-accdb-to-accdb-german (067c40ba): r-sort-3 corpus chars encode via GeneralLegacy; unrecorded tokens stay refused.
        TextSortOrder de = new(LocaleTextKeys.GermanId, 0, 0);
        Assert.Equal([0x7F, 0xC0, 0xB6, 0x01, 0x00], EncodeLocale(de, "漢"));
        byte[] buf = new byte[64];
        Assert.False(LocaleTextKeys.TryEncode(cz, "\u05D0", true, buf, out _));
        Assert.False(LocaleTextKeys.TryEncode(sv, "\u05D0", true, buf, out _));
        Assert.False(LocaleTextKeys.TryEncode(jp, "\u05D0", true, buf, out _));
        Assert.False(LocaleTextKeys.TryEncode(de, "\u05D0", true, buf, out _));
    }

    [Fact]
    public void Polish_0x0415_weights_and_digraphs_match_r_q73_q2_ACE_bytes()
    {
        // evidence/r-q73-lab-ready-gate/textkeys-general-modifier-prolonged-and-polish-accdb-mdb (r-q73-q2.a1 after-polish-close p45/p46):
        // BUG-HRV-050: Polish 1045/0 key bytes and ordering; ch/cz keep separate Latin primaries; unrecorded uppercase 'Ę'/'Ń' stay refused.
        TextSortOrder pl = new(LocaleTextKeys.PolishId, 0, 0);
        Assert.Equal([0x7F, 0x4B, 0x03, 0x01, 0x00], EncodeLocale(pl, "ą"));
        Assert.Equal([0x7F, 0x4E, 0x02, 0x01, 0x00], EncodeLocale(pl, "ć"));
        Assert.Equal([0x7F, 0x4D, 0x57, 0x01, 0x00], EncodeLocale(pl, "ch"));
        Assert.Equal([0x7F, 0x4D, 0x78, 0x01, 0x00], EncodeLocale(pl, "cz"));
        Assert.Equal([0x7F, 0x5F, 0x05, 0x01, 0x00], EncodeLocale(pl, "ł"));
        Assert.Equal([0x7F, 0x65, 0x02, 0x01, 0x00], EncodeLocale(pl, "ó"));
        Assert.Equal([0x7F, 0x6C, 0x07, 0x01, 0x00], EncodeLocale(pl, "ś"));
        Assert.Equal([0x7F, 0x79, 0x03, 0x01, 0x00], EncodeLocale(pl, "ź"));
        Assert.Equal([0x7F, 0x79, 0x04, 0x01, 0x00], EncodeLocale(pl, "ż"));
        Assert.Equal([0x7F, 0x5F, 0x05, 0x65, 0x02, 0x4F, 0x79, 0x03, 0x01, 0x00], EncodeLocale(pl, "Łódź"));
        Assert.Equal([0x7F, 0x79, 0x04, 0x65, 0x02, 0x5F, 0x05, 0x4E, 0x02, 0x01, 0x00], EncodeLocale(pl, "Żółć"));

        // evidence/r-q95-ready-gate/sort-nonlatin-locales-and-kana-accents-accdb-mdb (a8bbf5906f.a1 after-polish):
        // Ą -> 4B 03, Ć -> 4E 02, ę -> 52 02, ń -> 63 03; unrecorded uppercase 'Ę'/'Ń' stay refused.
        Assert.Equal([0x7F, 0x4B, 0x03, 0x01, 0x00], EncodeLocale(pl, "Ą"));
        Assert.Equal([0x7F, 0x4E, 0x02, 0x01, 0x00], EncodeLocale(pl, "Ć"));
        Assert.Equal([0x7F, 0x52, 0x02, 0x01, 0x00], EncodeLocale(pl, "ę"));
        Assert.Equal([0x7F, 0x63, 0x03, 0x01, 0x00], EncodeLocale(pl, "ń"));

        byte[] buf = new byte[64];
        Assert.False(LocaleTextKeys.TryEncode(pl, "Ę", true, buf, out _));
        Assert.False(LocaleTextKeys.TryEncode(pl, "Ń", true, buf, out _));
    }

    [Fact]
    public void Non_english_collations_0x040C_0x040A_0x0406_0x041F_0x0413_match_r_q75_keys_and_consistency_invariants()
    {
        // evidence/r-q75-lab-ready-gate/non-english-collations-keys-accdb/r-q75-lab-ready-gate.non-english-collations-keys-accdb.7c93677578.a1.json (page 45):
        // 1. French 0x040C: backward secondary stream with ô (sec 0x12), ë (sec 0x13), ç (sec 0x1C), œ = oe (64 51).
        TextSortOrder fr = new(LocaleTextKeys.FrenchId, 0, 0);
        Assert.Equal([0x7F, 0x4A, 0x01, 0x0F, 0x00], EncodeLocale(fr, "à"));
        Assert.Equal([0x7F, 0x4D, 0x64, 0x51, 0x6F, 0x69, 0x01, 0x00], EncodeLocale(fr, "cœur"));
        Assert.Equal(EncodeLocale(fr, "coeur"), EncodeLocale(fr, "cœur"));
        Assert.Equal([0x7F, 0x4D, 0x64, 0x6D, 0x51, 0x01, 0x00], EncodeLocale(fr, "cote"));
        Assert.Equal([0x7F, 0x4D, 0x64, 0x6D, 0x51, 0x01, 0x02, 0x02, 0x12, 0x00], EncodeLocale(fr, "côte"));
        Assert.Equal([0x7F, 0x4D, 0x64, 0x6D, 0x51, 0x01, 0x0E, 0x00], EncodeLocale(fr, "coté"));
        Assert.Equal([0x7F, 0x4D, 0x64, 0x6D, 0x51, 0x01, 0x0E, 0x02, 0x12, 0x00], EncodeLocale(fr, "côté"));
        Assert.Equal([0x7F, 0x51, 0x5E, 0x51, 0x71, 0x51, 0x01, 0x02, 0x02, 0x0F, 0x02, 0x0E, 0x00], EncodeLocale(fr, "élève"));
        Assert.Equal([0x7F, 0x55, 0x4A, 0x69, 0x4D, 0x64, 0x62, 0x01, 0x02, 0x02, 0x1C, 0x00], EncodeLocale(fr, "garçon"));
        Assert.Equal([0x7F, 0x62, 0x64, 0x51, 0x5E, 0x01, 0x02, 0x13, 0x00], EncodeLocale(fr, "Noël"));

        // 2. Spanish 0x040A: año < árbol (á = 4A sec 0E) < caña < cielo < chico < luna < llama < nino < niño.
        TextSortOrder es = new(LocaleTextKeys.SpanishId, 0, 0);
        Assert.Equal([0x7F, 0x4A, 0x69, 0x4C, 0x64, 0x5E, 0x01, 0x0E, 0x00], EncodeLocale(es, "árbol"));
        Assert.Equal([0x7F, 0x4E, 0x04, 0x59, 0x4D, 0x64, 0x01, 0x00], EncodeLocale(es, "chico"));
        Assert.Equal([0x7F, 0x5F, 0x04, 0x4A, 0x60, 0x4A, 0x01, 0x00], EncodeLocale(es, "llama"));
        Assert.Equal([0x7F, 0x62, 0x59, 0x63, 0x04, 0x64, 0x01, 0x00], EncodeLocale(es, "niño"));

        // 3. Danish 0x0406: æ/Æ = 79 04 (sec 02), ä/Ä = 79 04 (sec 13), ø/Ø = 79 06 (sec 02), ö/Ö = 79 06 (sec 13), å = 79 09 (sec 02), aa = 79 09 (sec 03).
        TextSortOrder da = new(LocaleTextKeys.DanishId, 0, 0);
        Assert.Equal([0x7F, 0x76, 0x4C, 0x51, 0x69, 0x01, 0x7B, 0x00], EncodeLocale(da, "über"));
        Assert.Equal([0x7F, 0x79, 0x04, 0x4C, 0x5E, 0x51, 0x01, 0x00], EncodeLocale(da, "æble"));
        Assert.Equal([0x7F, 0x79, 0x04, 0x4C, 0x5E, 0x51, 0x01, 0x00], EncodeLocale(da, "Æble"));
        Assert.Equal([0x7F, 0x79, 0x04, 0x66, 0x66, 0x5E, 0x51, 0x01, 0x13, 0x00], EncodeLocale(da, "äpple"));
        Assert.Equal([0x7F, 0x79, 0x06, 0x55, 0x4A, 0x01, 0x13, 0x00], EncodeLocale(da, "öga"));
        Assert.Equal([0x7F, 0x79, 0x06, 0x5E, 0x01, 0x00], EncodeLocale(da, "øl"));
        Assert.Equal([0x7F, 0x79, 0x09, 0x69, 0x01, 0x00], EncodeLocale(da, "år"));
        Assert.Equal([0x7F, 0x79, 0x09, 0x69, 0x01, 0x03, 0x00], EncodeLocale(da, "aar"));

        // 4. Turkish 0x041F: I/ı = 58 06, İ = 59, ç = 4E 03, ğ = 56 02, ö = 65 02, ş = 6C 07, ü = 70 03.
        TextSortOrder tr = new(LocaleTextKeys.TurkishId, 0, 0);
        Assert.Equal([0x7F, 0x4A, 0x56, 0x02, 0x4A, 0x4E, 0x03, 0x01, 0x00], EncodeLocale(tr, "ağaç"));
        Assert.Equal([0x7F, 0x4E, 0x03, 0x4A, 0x76, 0x01, 0x00], EncodeLocale(tr, "çay"));
        Assert.Equal([0x7F, 0x58, 0x06, 0x5E, 0x58, 0x06, 0x5C, 0x01, 0x00], EncodeLocale(tr, "ılık"));
        Assert.Equal(EncodeLocale(tr, "ılık"), EncodeLocale(tr, "Ilık"));
        Assert.Equal([0x7F, 0x59, 0x6B, 0x6D, 0x4A, 0x62, 0x4C, 0x6F, 0x5E, 0x01, 0x00], EncodeLocale(tr, "İstanbul"));
        Assert.Equal(EncodeLocale(tr, "İstanbul"), EncodeLocale(tr, "istanbul"));
        Assert.Equal([0x7F, 0x65, 0x02, 0x56, 0x02, 0x5E, 0x51, 0x01, 0x00], EncodeLocale(tr, "öğle"));
        Assert.Equal([0x7F, 0x6C, 0x07, 0x51, 0x5C, 0x51, 0x69, 0x01, 0x00], EncodeLocale(tr, "şeker"));
        Assert.Equal([0x7F, 0x70, 0x03, 0x78, 0x70, 0x03, 0x60, 0x01, 0x00], EncodeLocale(tr, "üzüm"));

        // 5. Dutch 0x0413: 'ij' uses separate Latin primaries (59 5B), no digraph override.
        TextSortOrder nl = new(LocaleTextKeys.DutchId, 0, 0);
        Assert.Equal([0x7F, 0x59, 0x5B, 0x6B, 0x01, 0x00], EncodeLocale(nl, "ijs"));
        Assert.Equal([0x7F, 0x59, 0x5B, 0x6B, 0x6B, 0x51, 0x5E, 0x01, 0x00], EncodeLocale(nl, "ijssel"));

        // 6. Collation key/compare consistency invariants across all 5 locales:
        //    - strict total order matches ACE GetRows ORDER BY W, Id
        //    - descending keys strictly reverse ascending key order (except equality)
        //    - Null sorts before non-Null ascending and after non-Null descending
        //    - trailing U+0020 spaces trimmed identically on WholeSeekArgument
        (TextSortOrder Order, string[] OrderedWords)[] suites =
        [
            (fr, ["à", "cote", "côte", "coté", "côté", "è", "élève", "été", "garçon", "Noël"]),
            (es, ["año", "árbol", "caña", "cielo", "chico", "luna", "llama", "nino", "niño"]),
            (da, ["über", "zebra", "æble", "äpple", "öga", "øl", "år", "aar"]),
            (tr, ["ağaç", "çay", "güneş", "ılık", "ırmak", "İstanbul", "öğle", "şehir", "şeker", "üzüm"]),
            (nl, ["ijs", "ijssel", "ik", "ya", "ypsilon", "zaal"]),
        ];
        byte[] nullAsc = new byte[8];
        byte[] nullDesc = new byte[8];
        foreach ((TextSortOrder order, string[] words) in suites)
        {
            Assert.True(LocaleTextKeys.TryEncodeField(order, KeyValue.Null, ascending: true, nullAsc, out int na));
            Assert.True(LocaleTextKeys.TryEncodeField(order, KeyValue.Null, ascending: false, nullDesc, out int nd));
            for (int i = 0; i < words.Length; i++)
            {
                byte[] ai = EncodeLocale(order, words[i], ascending: true);
                byte[] di = EncodeLocale(order, words[i], ascending: false);
                Assert.True(nullAsc.AsSpan(0, na).SequenceCompareTo(ai) < 0);
                Assert.True(di.AsSpan().SequenceCompareTo(nullDesc.AsSpan(0, nd)) < 0);
                Assert.Equal(ai, EncodeLocale(order, words[i] + "  ", ascending: true));
                for (int j = i + 1; j < words.Length; j++)
                {
                    byte[] aj = EncodeLocale(order, words[j], ascending: true);
                    byte[] dj = EncodeLocale(order, words[j], ascending: false);
                    Assert.True(ai.AsSpan().SequenceCompareTo(aj) < 0, $"{order}: expected '{words[i]}' < '{words[j]}'");
                    Assert.True(di.AsSpan().SequenceCompareTo(dj) > 0, $"{order}: expected desc '{words[i]}' > '{words[j]}'");
                }
            }
        }
    }

    [Fact]
    public void Estonian_1061_weights_order_and_refusals_match_r_q77_ee68()
    {
        // evidence/r-q77-lab-ready-gate/estonian-1061-and-digraph-case-collations/r-q77-lab-ready-gate.estonian-1061-and-digraph-case-collations.ee68f07012.a1.json
        // (q77-et.accdb after-et-close page 45, II-04, R-SORT-3).
        TextSortOrder et = new(LocaleTextKeys.EstonianId, 0, 0);

        Assert.Equal([0x7F, 0x6C, 0x06, 0x01, 0x00], EncodeLocale(et, "š"));
        Assert.Equal([0x7F, 0x6C, 0x06, 0x01, 0x00], EncodeLocale(et, "Š"));
        Assert.Equal([0x7F, 0x6C, 0x07, 0x01, 0x00], EncodeLocale(et, "Z"));
        Assert.Equal([0x7F, 0x6C, 0x07, 0x01, 0x00], EncodeLocale(et, "z"));
        Assert.Equal([0x7F, 0x6C, 0x08, 0x01, 0x00], EncodeLocale(et, "ž"));
        Assert.Equal([0x7F, 0x6C, 0x08, 0x01, 0x00], EncodeLocale(et, "Ž"));
        Assert.Equal([0x7F, 0x70, 0x03, 0x01, 0x00], EncodeLocale(et, "V"));
        Assert.Equal([0x7F, 0x70, 0x03, 0x01, 0x00], EncodeLocale(et, "v"));
        Assert.Equal([0x7F, 0x70, 0x03, 0x01, 0x03, 0x00], EncodeLocale(et, "W"));
        Assert.Equal([0x7F, 0x70, 0x03, 0x01, 0x03, 0x00], EncodeLocale(et, "w"));
        Assert.Equal([0x7F, 0x70, 0x03, 0x4C, 0x4A, 0x01, 0x00], EncodeLocale(et, "VBA"));
        Assert.Equal([0x7F, 0x51, 0x6D, 0x70, 0x03, 0x64, 0x69, 0x4F, 0x6B, 0x01, 0x02, 0x02, 0x03, 0x00], EncodeLocale(et, "EtWords"));
        Assert.Equal([0x7F, 0x71, 0x01, 0x00], EncodeLocale(et, "õ"));
        Assert.Equal([0x7F, 0x71, 0x01, 0x00], EncodeLocale(et, "Õ"));
        Assert.Equal([0x7F, 0x72, 0x02, 0x01, 0x00], EncodeLocale(et, "ä"));
        Assert.Equal([0x7F, 0x72, 0x02, 0x01, 0x00], EncodeLocale(et, "Ä"));
        Assert.Equal([0x7F, 0x73, 0x01, 0x00], EncodeLocale(et, "ö"));
        Assert.Equal([0x7F, 0x73, 0x01, 0x00], EncodeLocale(et, "Ö"));
        Assert.Equal([0x7F, 0x74, 0x02, 0x01, 0x00], EncodeLocale(et, "ü"));
        Assert.Equal([0x7F, 0x74, 0x02, 0x01, 0x00], EncodeLocale(et, "Ü"));
        Assert.Equal([0x7F, 0x75, 0x01, 0x00], EncodeLocale(et, "X"));
        Assert.Equal([0x7F, 0x76, 0x01, 0x00], EncodeLocale(et, "Y"));

        string[] ordered = ["A", "R", "S", "š", "Z", "ž", "T", "U", "V", "W", "VBA", "õ", "ä", "ö", "ü", "X", "Y"];
        for (int i = 1; i < ordered.Length; i++)
        {
            byte[] prev = EncodeLocale(et, ordered[i - 1]);
            byte[] curr = EncodeLocale(et, ordered[i]);
            Assert.True(prev.AsSpan().SequenceCompareTo(curr) < 0, $"Estonian: expected '{ordered[i - 1]}' < '{ordered[i]}'");
        }

        // Unrecorded non-ASCII code units in Estonian stay refused cleanly.
        byte[] buf = new byte[64];
        Assert.False(LocaleTextKeys.TryEncode(et, "ę", true, buf, out _));
        Assert.False(LocaleTextKeys.TryEncode(et, "ą", true, buf, out _));
        Assert.False(LocaleTextKeys.TryEncode(et, "☺", true, buf, out _));
    }

    [Fact]
    public void Digraph_mixed_case_xY_never_contracts_across_Danish_Norwegian_Czech_Spanish_r_q77_ee68()
    {
        // evidence/r-q77-lab-ready-gate/estonian-1061-and-digraph-case-collations/r-q77-lab-ready-gate.estonian-1061-and-digraph-case-collations.ee68f07012.a1.json
        // (q77-da, q77-nb, q77-cs, q77-es after-*-close page 45, II-04, R-SORT-3).
        TextSortOrder da = new(LocaleTextKeys.DanishId, 0, 0);
        TextSortOrder nb = new(LocaleTextKeys.NorwegianId, 0, 0);
        foreach (TextSortOrder nordic in new[] { da, nb })
        {
            Assert.Equal([0x7F, 0x4A, 0x4A, 0x01, 0x00], EncodeLocale(nordic, "aA"));
            Assert.Equal([0x7F, 0x4F, 0x4A, 0x6D, 0x4A, 0x4A, 0x4D, 0x4D, 0x51, 0x6B, 0x6B, 0x66, 0x4A, 0x55, 0x51, 0x6B, 0x01, 0x00], EncodeLocale(nordic, "DataAccessPages"));
            Assert.Equal([0x7F, 0x79, 0x09, 0x01, 0x03, 0x00], EncodeLocale(nordic, "aa"));
            Assert.Equal([0x7F, 0x79, 0x09, 0x01, 0x03, 0x00], EncodeLocale(nordic, "Aa"));
            Assert.Equal([0x7F, 0x79, 0x09, 0x01, 0x03, 0x00], EncodeLocale(nordic, "AA"));
            string[] nordicOrder = ["aA", "ab", "az", "DataAccessPages", "Datb", "za", "aa"];
            for (int i = 1; i < nordicOrder.Length; i++)
            {
                Assert.True(EncodeLocale(nordic, nordicOrder[i - 1]).AsSpan().SequenceCompareTo(EncodeLocale(nordic, nordicOrder[i])) < 0);
            }
        }

        TextSortOrder cs = new(LocaleTextKeys.CzechId, 0, 0);
        Assert.Equal([0x7F, 0x4D, 0x57, 0x01, 0x00], EncodeLocale(cs, "cH"));
        Assert.Equal([0x7F, 0x58, 0x03, 0x01, 0x00], EncodeLocale(cs, "ch"));
        Assert.Equal([0x7F, 0x58, 0x03, 0x01, 0x00], EncodeLocale(cs, "Ch"));
        Assert.Equal([0x7F, 0x58, 0x03, 0x01, 0x00], EncodeLocale(cs, "CH"));
        Assert.Equal([0x7F, 0x76, 0x01, 0x0E, 0x00], EncodeLocale(cs, "ý"));
        Assert.Equal([0x7F, 0x79, 0x05, 0x01, 0x00], EncodeLocale(cs, "ž"));
        string[] csOrder = ["cH", "ci", "cz", "č", "h", "ch", "i", "ř", "ý", "ž"];
        for (int i = 1; i < csOrder.Length; i++)
        {
            Assert.True(EncodeLocale(cs, csOrder[i - 1]).AsSpan().SequenceCompareTo(EncodeLocale(cs, csOrder[i])) < 0);
        }

        TextSortOrder es = new(LocaleTextKeys.SpanishId, 0, 0);
        Assert.Equal([0x7F, 0x4D, 0x57, 0x01, 0x00], EncodeLocale(es, "cH"));
        Assert.Equal([0x7F, 0x4E, 0x04, 0x01, 0x00], EncodeLocale(es, "ch"));
        Assert.Equal([0x7F, 0x4E, 0x04, 0x01, 0x00], EncodeLocale(es, "Ch"));
        Assert.Equal([0x7F, 0x4E, 0x04, 0x01, 0x00], EncodeLocale(es, "CH"));
        Assert.Equal([0x7F, 0x5E, 0x5E, 0x01, 0x00], EncodeLocale(es, "lL"));
        Assert.Equal([0x7F, 0x5F, 0x04, 0x01, 0x00], EncodeLocale(es, "ll"));
        Assert.Equal([0x7F, 0x5F, 0x04, 0x01, 0x00], EncodeLocale(es, "Ll"));
        Assert.Equal([0x7F, 0x5F, 0x04, 0x01, 0x00], EncodeLocale(es, "LL"));
        string[] esOrder = ["cH", "ci", "cz", "ch", "d", "lL", "lm", "lz", "ll", "m"];
        for (int i = 1; i < esOrder.Length; i++)
        {
            Assert.True(EncodeLocale(es, esOrder[i - 1]).AsSpan().SequenceCompareTo(EncodeLocale(es, esOrder[i])) < 0);
        }
    }

    [Fact]
    public void Turkish_0x041F_uppercase_diacritics_and_unrecorded_pl_lt_upper_refusals_match_r_q77_ee68()
    {
        // evidence/r-q77-lab-ready-gate/estonian-1061-and-digraph-case-collations/r-q77-lab-ready-gate.estonian-1061-and-digraph-case-collations.ee68f07012.a1.json
        // (q77-tr.accdb after-tr-close page 45, II-04, R-SORT-3).
        TextSortOrder tr = new(LocaleTextKeys.TurkishId, 0, 0);
        Assert.Equal([0x7F, 0x4E, 0x03, 0x01, 0x00], EncodeLocale(tr, "Ç"));
        Assert.Equal(EncodeLocale(tr, "ç"), EncodeLocale(tr, "Ç"));
        Assert.Equal([0x7F, 0x56, 0x02, 0x01, 0x00], EncodeLocale(tr, "Ğ"));
        Assert.Equal(EncodeLocale(tr, "ğ"), EncodeLocale(tr, "Ğ"));
        Assert.Equal([0x7F, 0x58, 0x06, 0x01, 0x00], EncodeLocale(tr, "ı"));
        Assert.Equal([0x7F, 0x58, 0x06, 0x01, 0x00], EncodeLocale(tr, "I"));
        Assert.Equal([0x7F, 0x59, 0x01, 0x00], EncodeLocale(tr, "İ"));
        Assert.Equal([0x7F, 0x59, 0x01, 0x00], EncodeLocale(tr, "i"));
        Assert.Equal([0x7F, 0x65, 0x02, 0x01, 0x00], EncodeLocale(tr, "Ö"));
        Assert.Equal(EncodeLocale(tr, "ö"), EncodeLocale(tr, "Ö"));
        Assert.Equal([0x7F, 0x6C, 0x07, 0x01, 0x00], EncodeLocale(tr, "Ş"));
        Assert.Equal(EncodeLocale(tr, "ş"), EncodeLocale(tr, "Ş"));
        Assert.Equal([0x7F, 0x70, 0x03, 0x01, 0x00], EncodeLocale(tr, "Ü"));
        Assert.Equal(EncodeLocale(tr, "ü"), EncodeLocale(tr, "Ü"));

        string[] trOrder = ["C", "Ç", "G", "Ğ", "ı", "İ", "O", "Ö", "S", "Ş", "U", "Ü"];
        for (int i = 1; i < trOrder.Length; i++)
        {
            Assert.True(EncodeLocale(tr, trOrder[i - 1]).AsSpan().SequenceCompareTo(EncodeLocale(tr, trOrder[i])) < 0);
        }

        // Polish 0x0415 (remaining unrecorded uppercase diacritics: Ą/Ć recorded in r-q95 a8bbf5906f.a1) & Lithuanian 0x0427 uppercase diacritics stay refused.
        byte[] buf = new byte[64];
        TextSortOrder pl = new(LocaleTextKeys.PolishId, 0, 0);
        foreach (string ch in new[] { "Ę", "Ń", "Ó", "Ś", "Ź" })
        {
            Assert.False(LocaleTextKeys.TryEncode(pl, ch, true, buf, out _));
        }
        TextSortOrder lt = new(LocaleTextKeys.LithuanianId, 0, 0);
        foreach (string ch in new[] { "Ą", "Č", "Š", "Æ" })
        {
            Assert.False(LocaleTextKeys.TryEncode(lt, ch, true, buf, out _));
        }
    }

    [Fact]
    public void French_Spanish_Danish_and_Czech_r_q85_keys_order_and_negative_boundaries_match_ACE_8f14()
    {
        // evidence/r-q85-ready-gate/locale-text-keys-french-spanish-danish-czech-accdb/r-q85-ready-gate.locale-text-keys-french-spanish-danish-czech-accdb.8f142b2930.a1.json
        // (pFr/pEs/pDa/pCs page 45 ix_w B-tree entries, R-SORT-3, SORT-CHECK, W-04/weight-tables-per-sort-order).

        // 1. French 0x040C (1036/0): backward diacritic secondary-weight reversal + œ -> 64 51 expansion.
        TextSortOrder fr = new(LocaleTextKeys.FrenchId, 0, 0);
        Assert.Equal([0x7F, 0x4D, 0x64, 0x6D, 0x51, 0x01, 0x00], EncodeLocale(fr, "cote"));
        Assert.Equal([0x7F, 0x4D, 0x64, 0x6D, 0x51, 0x01, 0x02, 0x02, 0x12, 0x00], EncodeLocale(fr, "côte"));
        Assert.Equal([0x7F, 0x4D, 0x64, 0x6D, 0x51, 0x01, 0x0E, 0x00], EncodeLocale(fr, "coté"));
        Assert.Equal([0x7F, 0x4D, 0x64, 0x6D, 0x51, 0x01, 0x0E, 0x02, 0x12, 0x00], EncodeLocale(fr, "côté"));
        Assert.Equal([0x7F, 0x51, 0x6D, 0x51, 0x01, 0x0E, 0x02, 0x0E, 0x00], EncodeLocale(fr, "été"));
        Assert.Equal([0x7F, 0x64, 0x51, 0x6F, 0x71, 0x69, 0x51, 0x01, 0x00], EncodeLocale(fr, "œuvre"));
        AssertStrictOrder(fr, ["cote", "côte", "coté", "côté", "été", "œuvre"]);

        // 2. Spanish 0x040A (1034/0): á secondary, ñ -> 63 04, ch -> 4E 04, ll -> 5F 04.
        TextSortOrder es = new(LocaleTextKeys.SpanishId, 0, 0);
        Assert.Equal([0x7F, 0x4A, 0x69, 0x4C, 0x64, 0x5E, 0x01, 0x00], EncodeLocale(es, "arbol"));
        Assert.Equal([0x7F, 0x4A, 0x69, 0x4C, 0x64, 0x5E, 0x01, 0x0E, 0x00], EncodeLocale(es, "árbol"));
        Assert.Equal([0x7F, 0x4D, 0x4A, 0x62, 0x64, 0x01, 0x00], EncodeLocale(es, "cano"));
        Assert.Equal([0x7F, 0x4D, 0x4A, 0x63, 0x04, 0x4A, 0x01, 0x00], EncodeLocale(es, "caña"));
        Assert.Equal([0x7F, 0x4D, 0x59, 0x51, 0x5E, 0x64, 0x01, 0x00], EncodeLocale(es, "cielo"));
        Assert.Equal([0x7F, 0x4E, 0x04, 0x59, 0x4D, 0x64, 0x01, 0x00], EncodeLocale(es, "chico"));
        Assert.Equal([0x7F, 0x5E, 0x6F, 0x62, 0x4A, 0x01, 0x00], EncodeLocale(es, "luna"));
        Assert.Equal([0x7F, 0x5F, 0x04, 0x4A, 0x71, 0x51, 0x01, 0x00], EncodeLocale(es, "llave"));
        AssertStrictOrder(es, ["arbol", "árbol", "cano", "caña", "cielo", "chico", "luna", "llave"]);

        // 3. Danish 0x0406 (1030/0): a < z < æ < Æble < ø < å < aa.
        TextSortOrder da = new(LocaleTextKeys.DanishId, 0, 0);
        Assert.Equal([0x7F, 0x4A, 0x01, 0x00], EncodeLocale(da, "a"));
        Assert.Equal([0x7F, 0x78, 0x01, 0x00], EncodeLocale(da, "z"));
        Assert.Equal([0x7F, 0x79, 0x04, 0x01, 0x00], EncodeLocale(da, "æ"));
        Assert.Equal([0x7F, 0x79, 0x04, 0x4C, 0x5E, 0x51, 0x01, 0x00], EncodeLocale(da, "Æble"));
        Assert.Equal([0x7F, 0x79, 0x06, 0x01, 0x00], EncodeLocale(da, "ø"));
        Assert.Equal([0x7F, 0x79, 0x09, 0x01, 0x00], EncodeLocale(da, "å"));
        Assert.Equal([0x7F, 0x79, 0x09, 0x01, 0x03, 0x00], EncodeLocale(da, "aa"));
        AssertStrictOrder(da, ["a", "z", "æ", "Æble", "ø", "å", "aa"]);

        // 4. Czech 0x0405 (1029/0): č -> 4E 03, ch -> 58 03, ř -> 6A 04, ž -> 79 05, ý -> 76 sec 0E, ť -> 6D sec 14.
        TextSortOrder cs = new(LocaleTextKeys.CzechId, 0, 0);
        Assert.Equal([0x7F, 0x4D, 0x51, 0x6B, 0x5C, 0x76, 0x01, 0x00], EncodeLocale(cs, "cesky"));
        Assert.Equal([0x7F, 0x4E, 0x03, 0x51, 0x6B, 0x5C, 0x76, 0x01, 0x02, 0x02, 0x02, 0x02, 0x0E, 0x00], EncodeLocale(cs, "český"));
        Assert.Equal([0x7F, 0x57, 0x69, 0x64, 0x58, 0x03, 0x01, 0x00], EncodeLocale(cs, "hroch"));
        Assert.Equal([0x7F, 0x58, 0x03, 0x4A, 0x6D, 0x4A, 0x01, 0x00], EncodeLocale(cs, "chata"));
        Assert.Equal([0x7F, 0x6A, 0x04, 0x51, 0x5C, 0x4A, 0x01, 0x00], EncodeLocale(cs, "řeka"));
        Assert.Equal([0x7F, 0x79, 0x05, 0x5E, 0x6F, 0x6D, 0x01, 0x02, 0x02, 0x02, 0x14, 0x00], EncodeLocale(cs, "žluť"));
        Assert.Equal([0x7F, 0x6D, 0x01, 0x14, 0x00], EncodeLocale(cs, "ť"));
        Assert.Equal([0x80, 0x92, 0xFE, 0xEB, 0xFF, 0x00], EncodeLocale(cs, "ť", ascending: false));
        AssertStrictOrder(cs, ["cesky", "český", "hroch", "chata", "řeka", "žluť"]);

        // 5. Negative boundaries: unrecorded characters (incl. uppercase 'Ť', 'Ž', 'Ř', 'Š', 'Ý', 'Ñ', 'Œ') and unsupported
        //    sort versions/reserved bytes fail closed as NotModelled.SortOrder (TryEncode == false).
        byte[] buf = new byte[64];
        // Czech 'ě' and 'ů' are now recorded in evidence/r-q96-ready-gate/r-sort-3-bulk-insert-packing-and-mdb-sort-orders-kept-pages (c313cd5030.a1 after-cs-mdb).
        foreach (string unrecorded in new[] { "Ť", "Ž", "Ř", "Š", "Ý", "ď", "ň", "α", "я", "\u05D0" })
        {
            Assert.False(LocaleTextKeys.TryEncode(cs, unrecorded, true, buf, out _), $"Czech should refuse unrecorded '{unrecorded}'");
        }
        foreach (string unrecorded in new[] { "ÿ", "ù", "î", "ï", "Œ", "ž", "ť", "α", "я", "\u05D0" })
        {
            Assert.False(LocaleTextKeys.TryEncode(fr, unrecorded, true, buf, out _), $"French should refuse unrecorded '{unrecorded}'");
        }
        foreach (string unrecorded in new[] { "Ñ", "í", "ó", "ú", "ž", "ť", "α", "я", "\u05D0" })
        {
            Assert.False(LocaleTextKeys.TryEncode(es, unrecorded, true, buf, out _), $"Spanish should refuse unrecorded '{unrecorded}'");
        }
        foreach (string unrecorded in new[] { "é", "ž", "ť", "œ", "亜", "\u05D0" })
        {
            Assert.False(LocaleTextKeys.TryEncode(da, unrecorded, true, buf, out _), $"Danish should refuse unrecorded '{unrecorded}'");
        }
        foreach (ushort id in new[] { LocaleTextKeys.FrenchId, LocaleTextKeys.SpanishId, LocaleTextKeys.DanishId, LocaleTextKeys.CzechId })
        {
            Assert.False(LocaleTextKeys.TryEncode(new TextSortOrder(id, 0, 1), "a", true, buf, out _));
            Assert.False(LocaleTextKeys.TryEncode(new TextSortOrder(id, 1, 0), "a", true, buf, out _));
        }

        static void AssertStrictOrder(TextSortOrder order, string[] words)
        {
            for (int i = 1; i < words.Length; i++)
            {
                byte[] prevAsc = EncodeLocale(order, words[i - 1], ascending: true);
                byte[] currAsc = EncodeLocale(order, words[i], ascending: true);
                Assert.True(prevAsc.AsSpan().SequenceCompareTo(currAsc) < 0, $"{order}: expected '{words[i - 1]}' < '{words[i]}'");

                byte[] prevDesc = EncodeLocale(order, words[i - 1], ascending: false);
                byte[] currDesc = EncodeLocale(order, words[i], ascending: false);
                Assert.True(prevDesc.AsSpan().SequenceCompareTo(currDesc) > 0, $"{order}: expected desc '{words[i - 1]}' > '{words[i]}'");
            }
        }
    }

    [Fact]
    public void GetCoverage_and_HasExplicitWeightOverrides_truthfully_match_actual_encoder_behavior_for_every_sort_order()
    {
        // W-04/international-key-domain (H-08): cross-check every recorded locale tier, sentinel, General descriptor,
        // and unrecorded neighbor against actual TryEncode / GeneralLegacy behavior so coverage metadata cannot drift.
        TextSortOrder generalLegacy = new(1033, 0, 0);
        TextSortOrder generalV256 = new(1033, 0, 1);
        Assert.Equal(LocaleTextKeyCoverage.GeneralFullTable, LocaleTextKeys.GetCoverage(generalLegacy));
        Assert.Equal(LocaleTextKeyCoverage.GeneralFullTable, LocaleTextKeys.GetCoverage(generalV256));
        Assert.True(LocaleTextKeys.IsUserTableSupported(generalLegacy));
        Assert.True(LocaleTextKeys.IsUserTableSupported(generalV256));
        Assert.False(LocaleTextKeys.HasExplicitWeightOverrides(generalLegacy));
        Assert.False(LocaleTextKeys.HasExplicitWeightOverrides(generalV256));

        // 0x9999/0 catalog-only unsupported-OS sentinel (ACE 3228): IsSupported == false, IsUserTableSupported == false, IsCatalogSupported == true.
        TextSortOrder lang9999 = new(LocaleTextKeys.UnsupportedLang9999Id, 0, 0);
        Assert.Equal(LocaleTextKeyCoverage.CatalogOnlyUnsupportedSentinel, LocaleTextKeys.GetCoverage(lang9999));
        Assert.False(LocaleTextKeys.IsSupported(lang9999));
        Assert.False(LocaleTextKeys.IsUserTableSupported(lang9999));
        Assert.True(LocaleTextKeys.IsCatalogSupported(lang9999));
        Assert.False(LocaleTextKeys.HasExplicitWeightOverrides(lang9999));
        Assert.Equal(EncodeLocale(generalLegacy, "MSysObjects"), EncodeLocale(lang9999, "MSysObjects"));
        byte[] probeBuf = new byte[64];
        Assert.False(LocaleTextKeys.TryEncode(lang9999, "ä", true, probeBuf, out _));

        // 0xFFFF/0 invalid-LANGID corpus-validation sentinel (r-q62/r-q101): IsSupported == true for corpus validation,
        // IsUserTableSupported == false, ASCII-only.
        TextSortOrder invalidFfff = new(LocaleTextKeys.InvalidId, 0, 0);
        Assert.Equal(LocaleTextKeyCoverage.InvalidSentinelAsciiOnly, LocaleTextKeys.GetCoverage(invalidFfff));
        Assert.True(LocaleTextKeys.IsSupported(invalidFfff));
        Assert.False(LocaleTextKeys.IsUserTableSupported(invalidFfff));
        Assert.True(LocaleTextKeys.IsCatalogSupported(invalidFfff));
        Assert.False(LocaleTextKeys.HasExplicitWeightOverrides(invalidFfff));
        Assert.Equal(EncodeLocale(generalLegacy, "Alpha"), EncodeLocale(invalidFfff, "Alpha"));
        Assert.False(LocaleTextKeys.TryEncode(invalidFfff, "ä", true, probeBuf, out _));

        // Unrecorded locales, versions, and reserved bytes -> Unsupported & fail closed.
        TextSortOrder[] unrecordedOrders =
        [
            new(0x0416, 0, 0), // Portuguese (unrecorded)
            new(0x0407, 2, 0), // German reserved=2 (unrecorded)
            new(LocaleTextKeys.FrenchId, 0, 1), // non-General version=1 (unrecorded)
            new(LocaleTextKeys.UnsupportedLang9999Id, 0, 1),
        ];
        foreach (TextSortOrder u in unrecordedOrders)
        {
            Assert.Equal(LocaleTextKeyCoverage.Unsupported, LocaleTextKeys.GetCoverage(u));
            Assert.False(LocaleTextKeys.IsSupported(u));
            Assert.False(LocaleTextKeys.IsCatalogSupported(u));
            Assert.False(LocaleTextKeys.IsUserTableSupported(u));
            Assert.False(LocaleTextKeys.HasExplicitWeightOverrides(u));
            Assert.False(LocaleTextKeys.TryEncode(u, "a", true, probeBuf, out _));
        }

        // Strictly ASCII-only recorded locale: Latvian (0x0426).
        TextSortOrder lv = new(LocaleTextKeys.LatvianId, 0, 0);
        Assert.Equal(LocaleTextKeyCoverage.AsciiOnlyRecorded, LocaleTextKeys.GetCoverage(lv));
        Assert.True(LocaleTextKeys.IsSupported(lv));
        Assert.True(LocaleTextKeys.IsUserTableSupported(lv));
        Assert.False(LocaleTextKeys.HasExplicitWeightOverrides(lv));
        Assert.Equal(EncodeLocale(generalLegacy, "Latvia"), EncodeLocale(lv, "Latvia"));
        foreach (string nonAscii in new[] { "ā", "č", "ä", "é", "א", "一", "가" })
        {
            Assert.False(LocaleTextKeys.TryEncode(lv, nonAscii, true, probeBuf, out _));
        }

        // Full GeneralLegacy base-table recorded locales: UK English, Russian, Greek.
        foreach (ushort id in new[] { LocaleTextKeys.UkEnglishId, LocaleTextKeys.RussianId, LocaleTextKeys.GreekId })
        {
            TextSortOrder order = new(id, 0, 0);
            Assert.Equal(LocaleTextKeyCoverage.GeneralLegacyFullTableRecorded, LocaleTextKeys.GetCoverage(order));
            Assert.True(LocaleTextKeys.IsSupported(order));
            Assert.True(LocaleTextKeys.IsUserTableSupported(order));
            Assert.False(LocaleTextKeys.HasExplicitWeightOverrides(order));
            foreach (string text in new[] { "Alpha", "я", "α", "☃" })
            {
                Assert.Equal(EncodeLocale(generalLegacy, text), EncodeLocale(order, text));
            }
        }

        // RecordedSampledNonAscii locales WITH explicit weight/digraph/secondary overrides (19 locales):
        // every entry MUST differ from GeneralLegacy on its recorded override witness AND refuse unrecorded '☃'.
        (TextSortOrder Order, string OverrideWitness)[] explicitOverrideLocales =
        [
            (new(LocaleTextKeys.GermanId, LocaleTextKeys.GermanPhonebookReserved, 0), "ä"),
            (new(LocaleTextKeys.FrenchId, 0, 0), "côté"),
            (new(LocaleTextKeys.SwedishId, 0, 0), "å"),
            (new(LocaleTextKeys.CzechId, 0, 0), "ch"),
            (new(LocaleTextKeys.JapaneseId, 0, 0), "亜"),
            (new(LocaleTextKeys.SpanishId, 0, 0), "ñ"),
            (new(LocaleTextKeys.SpanishModernId, 0, 0), "ñ"),
            (new(LocaleTextKeys.TurkishId, 0, 0), "ı"),
            (new(LocaleTextKeys.LithuanianId, 0, 0), "y"),
            (new(LocaleTextKeys.HungarianId, 0, 0), "cs"),
            (new(LocaleTextKeys.DanishId, 0, 0), "æ"),
            (new(LocaleTextKeys.NorwegianId, 0, 0), "æ"),
            (new(LocaleTextKeys.EstonianId, 0, 0), "õ"),
            (new(LocaleTextKeys.FinnishId, 0, 0), "å"),
            (new(LocaleTextKeys.IcelandicId, 0, 0), "ð"),
            (new(LocaleTextKeys.PolishId, 0, 0), "ą"),
            (new(LocaleTextKeys.SlovenianId, 0, 0), "č"),
            (new(LocaleTextKeys.ChineseSimplifiedId, 0, 0), "国"),
            (new(LocaleTextKeys.KoreanId, 0, 0), "가"),
        ];
        foreach ((TextSortOrder order, string witness) in explicitOverrideLocales)
        {
            Assert.Equal(LocaleTextKeyCoverage.RecordedSampledNonAscii, LocaleTextKeys.GetCoverage(order));
            Assert.True(LocaleTextKeys.IsSupported(order));
            Assert.True(LocaleTextKeys.IsUserTableSupported(order));
            Assert.True(LocaleTextKeys.HasExplicitWeightOverrides(order), $"Expected HasExplicitWeightOverrides == true for {order}");
            byte[] locBytes = EncodeLocale(order, witness);
            byte[] genBytes = EncodeLocale(generalLegacy, witness);
            Assert.NotEqual(genBytes, locBytes);
            Assert.False(LocaleTextKeys.TryEncode(order, "☃", true, probeBuf, out _), $"{order} must fail closed on unrecorded '☃'");
        }

        // RecordedSampledNonAscii locales verified identical to GeneralLegacy on their sampled non-ASCII repertoire (6 locales):
        // every entry MUST match GeneralLegacy on its recorded non-ASCII witness AND refuse unrecorded '☃'.
        (TextSortOrder Order, string RecordedWitness)[] generalBaseSampledLocales =
        [
            (new(LocaleTextKeys.GermanId, 0, 0), "ä"),
            (new(LocaleTextKeys.ItalianId, 0, 0), "à"),
            (new(LocaleTextKeys.DutchId, 0, 0), "ë"),
            (new(LocaleTextKeys.HebrewId, 0, 0), "א"),
            (new(LocaleTextKeys.ArabicId, 0, 0), "ا"),
            (new(LocaleTextKeys.ThaiId, 0, 0), "ก"),
        ];
        foreach ((TextSortOrder order, string witness) in generalBaseSampledLocales)
        {
            Assert.Equal(LocaleTextKeyCoverage.RecordedSampledNonAscii, LocaleTextKeys.GetCoverage(order));
            Assert.True(LocaleTextKeys.IsSupported(order));
            Assert.True(LocaleTextKeys.IsUserTableSupported(order));
            Assert.False(LocaleTextKeys.HasExplicitWeightOverrides(order), $"Expected HasExplicitWeightOverrides == false for {order}");
            Assert.Equal(EncodeLocale(generalLegacy, witness), EncodeLocale(order, witness));
            Assert.False(LocaleTextKeys.TryEncode(order, "☃", true, probeBuf, out _), $"{order} must fail closed on unrecorded '☃'");
        }
    }
}
