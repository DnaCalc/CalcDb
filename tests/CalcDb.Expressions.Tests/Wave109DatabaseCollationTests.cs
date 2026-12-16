using CalcDb.Format;

namespace CalcDb.Expressions.Tests;

/// <summary>
/// Wave 109 Track 2 collation parity tests (II-05 §§4–5, II-10 §4, R-SORT-3):
/// <see cref="DatabaseCollation.For"/> admits all 20 valid non-General locales supported by
/// <see cref="LocaleTextKeys.IsSupported"/> (excluding <see cref="LocaleTextKeys.InvalidId"/>),
/// enforces each locale's recorded character/digraph repertoire, and preserves non-wrapping positional
/// ordering for strings longer than 8,191 characters.
/// </summary>
public sealed class Wave109DatabaseCollationTests
{
    public static TheoryData<ushort, string> AllTwentyRecordedNonGeneralLocales => new()
    {
        { LocaleTextKeys.GermanId, "German (1031)" },
        { LocaleTextKeys.FrenchId, "French (1036)" },
        { LocaleTextKeys.SwedishId, "Swedish (1053)" },
        { LocaleTextKeys.CzechId, "Czech (1029)" },
        { LocaleTextKeys.JapaneseId, "Japanese (1041)" },
        { LocaleTextKeys.SpanishId, "Spanish (1034)" },
        { LocaleTextKeys.TurkishId, "Turkish (1055)" },
        { LocaleTextKeys.LithuanianId, "Lithuanian (1063)" },
        { LocaleTextKeys.HungarianId, "Hungarian (1038)" },
        { LocaleTextKeys.RussianId, "Russian (1049)" },
        { LocaleTextKeys.GreekId, "Greek (1032)" },
        { LocaleTextKeys.DanishId, "Danish (1030)" },
        { LocaleTextKeys.NorwegianId, "Norwegian (1044)" },
        { LocaleTextKeys.DutchId, "Dutch (1043)" },
        { LocaleTextKeys.UkEnglishId, "UK English (2057)" },
        { LocaleTextKeys.EstonianId, "Estonian (1061)" },
        { LocaleTextKeys.LatvianId, "Latvian (1062)" },
        { LocaleTextKeys.FinnishId, "Finnish (1035)" },
        { LocaleTextKeys.IcelandicId, "Icelandic (1039)" },
        { LocaleTextKeys.PolishId, "Polish (1045)" },
    };

    [Theory]
    [MemberData(nameof(AllTwentyRecordedNonGeneralLocales))]
    public void DatabaseCollation_For_admits_all_twenty_recorded_locales_and_orders_ascii(ushort lcid, string _)
    {
        var order = new TextSortOrder(lcid, 0, 0);
        Assert.True(LocaleTextKeys.IsSupported(order));

        DatabaseCollation? collation = DatabaseCollation.For(order);
        Assert.NotNull(collation);
        Assert.Equal(order, collation.Order);

        Assert.True(collation.TryCompare("alpha", "ALPHA  ", out int eq));
        Assert.Equal(0, eq);
        Assert.True(collation.TryCompare("alpha", "beta", out int lt));
        Assert.True(lt < 0);
    }

    [Fact]
    public void DatabaseCollation_For_refuses_InvalidId_unrecorded_locales_and_non_zero_version()
    {
        Assert.Null(DatabaseCollation.For(new TextSortOrder(LocaleTextKeys.InvalidId, 0, 0)));
        Assert.Null(DatabaseCollation.For(new TextSortOrder(1040, 0, 0))); // Italian (unrecorded)
        Assert.Null(DatabaseCollation.For(new TextSortOrder(LocaleTextKeys.HungarianId, 0, 1)));
        Assert.Null(DatabaseCollation.For(new TextSortOrder(LocaleTextKeys.HungarianId, 1, 0)));
    }

    [Fact]
    public void Newly_admitted_locales_enforce_recorded_repertoire_and_fail_closed_outside_it()
    {
        // Hungarian (1038/0): admits ASCII and recorded 'ty' digraph; refuses unrecorded 'cs' digraph and non-ASCII.
        DatabaseCollation hu = DatabaseCollation.For(new TextSortOrder(LocaleTextKeys.HungarianId, 0, 0))!;
        Assert.True(hu.TryCompare("MSysComplexType_Short", "msyscomplextype_short", out int huEq));
        Assert.Equal(0, huEq);
        Assert.True(hu.TryCompare("tz", "ty", out int huTy));
        Assert.True(huTy < 0); // 'ty' sorts after 'tz' in Hungarian (LocaleTextKeys Hungarian override 0x70 0x05)
        Assert.False(hu.TryCompare("cs", "cz", out _));
        Assert.False(hu.TryCompare("á", "a", out _));

        // Latvian (1062/0), Finnish (1035/0), Icelandic (1039/0): admit ASCII and refuse unrecorded non-ASCII.
        foreach (ushort id in new[] { LocaleTextKeys.LatvianId, LocaleTextKeys.FinnishId, LocaleTextKeys.IcelandicId })
        {
            DatabaseCollation col = DatabaseCollation.For(new TextSortOrder(id, 0, 0))!;
            Assert.True(col.TryCompare("Abc", "abc ", out int cmp));
            Assert.Equal(0, cmp);
            Assert.False(col.TryCompare("ä", "a", out _));
        }
    }

    [Theory]
    [InlineData(1033)]
    [InlineData(LocaleTextKeys.GermanId)]
    [InlineData(LocaleTextKeys.HungarianId)]
    public void DatabaseCollation_TryCompare_distinguishes_long_strings_past_offset_16384(ushort lcid)
    {
        DatabaseCollation col = DatabaseCollation.For(new TextSortOrder(lcid, 0, 0))!;
        string prefixHyphen = "-" + new string('a', 16384);
        string suffixHyphen = new string('a', 16384) + "-";

        Assert.True(col.TryCompare(prefixHyphen, suffixHyphen, out int cmp));
        Assert.True(cmp < 0);
        Assert.True(col.TryCompare(suffixHyphen, prefixHyphen, out int rev));
        Assert.True(rev > 0);
    }
}
