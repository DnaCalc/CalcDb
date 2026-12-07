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
        // BUG-HRV-050: Polish 1045/0 key bytes and ordering; ch/cz keep separate Latin primaries; unrecorded 'ę'/'ń' stay refused.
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

        byte[] buf = new byte[64];
        Assert.False(LocaleTextKeys.TryEncode(pl, "ę", true, buf, out _));
        Assert.False(LocaleTextKeys.TryEncode(pl, "ń", true, buf, out _));
    }
}
