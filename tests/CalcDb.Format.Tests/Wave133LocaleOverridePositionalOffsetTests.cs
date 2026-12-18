using System.Buffers.Binary;
using CalcDb.Format;

namespace CalcDb.Format.Tests;

/// <summary>
/// Wave 133 Track 2 format tests for <c>BUG-REV-092</c> (item 2: multi-placeholder locale override positional
/// <c>offset</c> advance in <see cref="TextKeys"/> and <see cref="LocaleTextKeys.TryGetOverrideAdvance"/>,
/// II-05 §§4-5, W-04, R-SORT-3).
/// </summary>
public sealed class Wave133LocaleOverridePositionalOffsetTests
{
    private static readonly TextSortOrder Czech = new(LocaleTextKeys.CzechId, 0, 0);

    [Theory]
    [InlineData('Ǆ')]
    [InlineData('ǅ')]
    [InlineData('ǆ')]
    public void Czech_multi_placeholder_dz_caron_advances_positional_offset_by_SecondaryCount(char dzCaron)
    {
        // Czech 'Ǆ'/'ǅ'/'ǆ' overrides emit primary 4F 79 05 (d + ž) with SecondaryCount = 2 placeholders (02 02).
        // A following unprintable positional character ('-') must therefore sit at positional offset 2 (0x8007 + 4*2 = 0x800F),
        // matching "dž-a" rather than offset 1 (0x800B).
        string withOverride = $"{dzCaron}-a";
        string expanded = "dž-a";

        byte[] overrideBuf = new byte[LocaleTextKeys.MaxFieldBytesFor(withOverride.Length)];
        byte[] expandedBuf = new byte[LocaleTextKeys.MaxFieldBytesFor(expanded.Length)];

        Assert.True(LocaleTextKeys.TryEncode(Czech, withOverride.AsSpan(), ascending: true, overrideBuf, out int overrideLen, TextKeyExtent.WholeSeekArgument));
        Assert.True(LocaleTextKeys.TryEncode(Czech, expanded.AsSpan(), ascending: true, expandedBuf, out int expandedLen, TextKeyExtent.WholeSeekArgument));

        byte[] overrideKey = overrideBuf[..overrideLen];
        byte[] expandedKey = expandedBuf[..expandedLen];
        Assert.Equal(expandedKey, overrideKey);

        // Verify the positional header bytes explicitly: primary + 0x01 (end primary) + empty secondary +
        // 0x01 0x01 (flags separator) + 0x01 (no flags, start positional) + <pos_hi> <pos_lo> where pos = (0x8000 | 7) + 4 * 2 = 0x800F.
        int posMarker = overrideKey.AsSpan().IndexOf(new byte[] { 0x01, 0x01, 0x01, 0x01 });
        Assert.True(posMarker >= 0, "Expected level-4 positional section for '-'");
        ushort posHeader = BinaryPrimitives.ReadUInt16BigEndian(overrideKey.AsSpan(posMarker + 4, 2));
        Assert.Equal((ushort)((0x8000 | 7) + 4 * 2), posHeader);
    }

    [Fact]
    public void TryGetOverrideAdvance_propagates_SecondaryCount_for_single_digraph_and_multi_placeholder_overrides()
    {
        Assert.True(LocaleTextKeys.TryGetOverrideAdvance(Czech, "ǆa".AsSpan(), 0, out int advDz, out int offDz));
        Assert.Equal(1, advDz);
        Assert.Equal(2, offDz);

        Assert.True(LocaleTextKeys.TryGetOverrideAdvance(Czech, "cha".AsSpan(), 0, out int advCh, out int offCh));
        Assert.Equal(2, advCh);
        Assert.Equal(1, offCh);

        Assert.True(LocaleTextKeys.TryGetOverrideAdvance(Czech, "ča".AsSpan(), 0, out int advC, out int offC));
        Assert.Equal(1, advC);
        Assert.Equal(1, offC);

        Assert.False(LocaleTextKeys.TryGetOverrideAdvance(Czech, "ab".AsSpan(), 0, out int advNone, out int offNone));
        Assert.Equal(0, advNone);
        Assert.Equal(0, offNone);
    }
}
