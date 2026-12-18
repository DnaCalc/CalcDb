using System.Text;
using CalcDb.Format;

namespace CalcDb.Format.Tests;

/// <summary>
/// Wave 153 Track 1 (<c>R-FMT-2</c>, <c>II-04 §6</c>): verifies the shared
/// <see cref="TextCodec.MeasureEncodedLengthUtf16Le"/> helper extracted from <c>RowBinding</c> matches
/// <see cref="TextCodec.TryEncode(ReadOnlySpan{char}, TextCompressionPolicy, out byte[]?, out string?)"/> and
/// <see cref="TextCodec.WillCompressUtf16Le"/> across all <see cref="TextCompressionPolicy"/> modes and edge inputs.
/// </summary>
public sealed class Wave153TextCodecMeasureTests
{
    [Theory]
    [InlineData("")]
    [InlineData("a")]
    [InlineData("ab")]
    [InlineData("abc")]
    [InlineData("hello world")]
    [InlineData("\u00e9")]
    [InlineData("\u00e9\u00e9")]
    [InlineData("\u4e2d")]
    [InlineData("\u4e2d\u6587")]
    [InlineData("a\u4e2db")]
    [InlineData("abc\u4e2ddef\u6587ghi")]
    [InlineData("\u4e2da\u6587b")]
    [InlineData("\uFEFFabc")]
    [InlineData("\uFEFF\u4e2d")]
    [InlineData("a\u0000b")]
    [InlineData("\u0100abc")]
    [InlineData("\uD800")]
    [InlineData("T\uD800")]
    public void MeasureEncodedLengthUtf16Le_matches_TryEncode_length_under_every_policy(string text)
    {
        byte[] utf16 = Encoding.Unicode.GetBytes(text);
        foreach (TextCompressionPolicy policy in new[]
        {
            TextCompressionPolicy.Uncompressed,
            TextCompressionPolicy.CompressIfNotLonger,
            TextCompressionPolicy.CompressIfShorter,
        })
        {
            Assert.True(TextCodec.TryEncode(text, policy, out byte[]? encoded, out string? failure), failure);
            Assert.NotNull(encoded);
            int measured = TextCodec.MeasureEncodedLengthUtf16Le(utf16, policy);
            Assert.Equal(encoded!.Length, measured);

            bool willCompress = TextCodec.WillCompressUtf16Le(utf16, policy);
            bool actuallyCompressed = encoded.Length >= 2 && encoded[0] == 0xFF && encoded[1] == 0xFE
                && !(utf16.Length >= 2 && utf16[0] == 0xFF && utf16[1] == 0xFE && encoded.AsSpan().SequenceEqual(utf16));
            Assert.Equal(actuallyCompressed, willCompress);
        }
    }

    [Fact]
    public void MeasureEncodedLengthUtf16Le_handles_two_char_tie_and_odd_length_spans()
    {
        // 2 ASCII chars: rawLen = 4, compressedLen = 2 (FF FE) + 2 = 4 (tie: <= compresses, < stays uncompressed).
        byte[] twoAscii = Encoding.Unicode.GetBytes("ab");
        Assert.Equal(4, TextCodec.MeasureEncodedLengthUtf16Le(twoAscii, TextCompressionPolicy.CompressIfNotLonger));
        Assert.True(TextCodec.WillCompressUtf16Le(twoAscii, TextCompressionPolicy.CompressIfNotLonger));
        Assert.Equal(4, TextCodec.MeasureEncodedLengthUtf16Le(twoAscii, TextCompressionPolicy.CompressIfShorter));
        Assert.False(TextCodec.WillCompressUtf16Le(twoAscii, TextCompressionPolicy.CompressIfShorter));

        // 3 ASCII chars: rawLen = 6, compressedLen = 5 -> both policies compress to 5 bytes.
        byte[] threeAscii = Encoding.Unicode.GetBytes("abc");
        Assert.Equal(5, TextCodec.MeasureEncodedLengthUtf16Le(threeAscii, TextCompressionPolicy.CompressIfNotLonger));
        Assert.Equal(5, TextCodec.MeasureEncodedLengthUtf16Le(threeAscii, TextCompressionPolicy.CompressIfShorter));
        Assert.Equal(6, TextCodec.MeasureEncodedLengthUtf16Le(threeAscii, TextCompressionPolicy.Uncompressed));

        // Odd-length malformed UTF-16LE byte spans fall back safely to raw span length without throwing.
        byte[] odd = [0x41, 0x00, 0x42];
        Assert.Equal(3, TextCodec.MeasureEncodedLengthUtf16Le(odd, TextCompressionPolicy.CompressIfNotLonger));
        Assert.False(TextCodec.WillCompressUtf16Le(odd, TextCompressionPolicy.CompressIfNotLonger));
    }
}
