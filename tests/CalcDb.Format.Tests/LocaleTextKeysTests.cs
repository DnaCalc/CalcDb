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
}
