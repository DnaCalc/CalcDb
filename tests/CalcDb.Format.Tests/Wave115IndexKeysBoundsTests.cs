using CalcDb.Format;

namespace CalcDb.Format.Tests;

/// <summary>
/// Wave 115 Track 1 (<c>BUG-CRB-125</c>, <c>II-05 §§4–6</c>, <c>R-SORT-3</c>): verifies the non-throwing
/// <see cref="IndexKeys.TryWriteField(Span{byte}, FieldKeyCodec, bool, KeyValue, out int, TextKeyExtent)"/>
/// contract across empty, undersized, exact, and oversized destination buffers for all scalar, numeric,
/// chunked-byte, and General-family text codecs (including long accented keys using pooled scratch).
/// </summary>
public sealed class Wave115IndexKeysBoundsTests
{
    [Fact]
    public void TryWriteField_scalar_and_null_rejects_empty_and_undersized_buffers_without_throwing()
    {
        (byte Type, KeyValue Value, int ExpectedLen)[] cases =
        [
            (NativeTypes.Byte, new KeyValue(KeyValueKind.Integer, Integer: 42), 2),
            (NativeTypes.Integer, new KeyValue(KeyValueKind.Integer, Integer: -1234), 3),
            (NativeTypes.Long, new KeyValue(KeyValueKind.Integer, Integer: 123456), 5),
            (NativeTypes.Complex, new KeyValue(KeyValueKind.Integer, Integer: 7), 5),
            (NativeTypes.BigInt, new KeyValue(KeyValueKind.Integer, Integer: 1L << 48), 9),
            (NativeTypes.Currency, new KeyValue(KeyValueKind.ScaledCurrency, Integer: 999900), 9),
            (NativeTypes.Single, new KeyValue(KeyValueKind.FloatBits, Bits: BitConverter.SingleToUInt32Bits(3.5f)), 5),
            (NativeTypes.Double, new KeyValue(KeyValueKind.FloatBits, Bits: BitConverter.DoubleToUInt64Bits(-12.25)), 9),
            (NativeTypes.DateTime, new KeyValue(KeyValueKind.FloatBits, Bits: BitConverter.DoubleToUInt64Bits(45000.5)), 9),
            (NativeTypes.Boolean, new KeyValue(KeyValueKind.Boolean, Boolean: true), 2),
        ];

        foreach ((byte type, KeyValue val, int expectedLen) in cases)
        {
            foreach (bool asc in new[] { true, false })
            {
                // Null on 0-byte buffer returns false without throwing; 1-byte buffer succeeds.
                Assert.False(IndexKeys.TryWriteField(Span<byte>.Empty, type, asc, KeyValue.Null, out int wNullEmpty));
                Assert.Equal(0, wNullEmpty);
                byte[] one = [0xAA];
                Assert.True(IndexKeys.TryWriteField(one, type, asc, KeyValue.Null, out int wNull));
                Assert.Equal(1, wNull);
                Assert.Equal(asc ? (byte)0x00 : (byte)0xFF, one[0]);

                // Non-null on 0..expectedLen-1 returns false without throwing or mutating buffer.
                for (int len = 0; len < expectedLen; len++)
                {
                    byte[] small = new byte[len];
                    Array.Fill(small, (byte)0x55);
                    Assert.False(IndexKeys.TryWriteField(small, type, asc, val, out int wSmall));
                    Assert.Equal(0, wSmall);
                    Assert.All(small, b => Assert.Equal((byte)0x55, b));
                }

                // Exact buffer length succeeds.
                byte[] exact = new byte[expectedLen];
                Assert.True(IndexKeys.TryWriteField(exact, type, asc, val, out int wExact));
                Assert.Equal(expectedLen, wExact);
            }
        }
    }

    [Fact]
    public void TryWriteField_numeric_and_chunked_rejects_empty_and_undersized_buffers_without_throwing()
    {
        var numCodec = new FieldKeyCodec(NativeTypes.Numeric, null, 1 + IndexKeys.NumericPayloadBytes);
        KeyValue numVal = KeyValue.OfNumeric(new NativeDecimal(Negative: false, Magnitude: 123456, Scale: 2));
        Assert.False(IndexKeys.TryWriteField(Span<byte>.Empty, numCodec, true, KeyValue.Null, out _));
        Assert.False(IndexKeys.TryWriteField(new byte[17], numCodec, true, numVal, out int wNumShort));
        Assert.Equal(0, wNumShort);
        byte[] numExact = new byte[18];
        Assert.True(IndexKeys.TryWriteField(numExact, numCodec, true, numVal, out int wNumExact));
        Assert.Equal(18, wNumExact);

        var guidCodec = new FieldKeyCodec(NativeTypes.Guid, null, IndexKeys.ChunkedFieldBytes(16));
        KeyValue guidVal = KeyValue.OfBytes(Guid.Parse("01020304-0506-0708-090A-0B0C0D0E0F10").ToByteArray());
        Assert.False(IndexKeys.TryWriteField(Span<byte>.Empty, guidCodec, true, KeyValue.Null, out _));
        Assert.False(IndexKeys.TryWriteField(new byte[18], guidCodec, true, guidVal, out int wGuidShort));
        Assert.Equal(0, wGuidShort);
        byte[] guidExact = new byte[19];
        Assert.True(IndexKeys.TryWriteField(guidExact, guidCodec, true, guidVal, out int wGuidExact));
        Assert.Equal(19, wGuidExact);

        var binCodec = new FieldKeyCodec(NativeTypes.Binary, null, IndexKeys.ChunkedFieldBytes(10));
        KeyValue binVal = KeyValue.OfBytes(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 });
        Assert.False(IndexKeys.TryWriteField(Span<byte>.Empty, binCodec, true, binVal, out _));
        Assert.False(IndexKeys.TryWriteField(new byte[18], binCodec, true, binVal, out _));
        Assert.True(IndexKeys.TryWriteField(new byte[19], binCodec, true, binVal, out int wBin));
        Assert.Equal(19, wBin);
    }

    [Fact]
    public void TryWriteField_text_handles_empty_short_exact_and_long_accented_seek_arguments_without_throwing()
    {
        foreach (SortDescriptor sort in new[] { SortDescriptors.GeneralLegacy, SortDescriptors.General })
        {
            var codec = new FieldKeyCodec(NativeTypes.Text, sort);
            string accented255 = new string('é', 255);
            KeyValue textVal = KeyValue.OfText(accented255.AsMemory());

            // Empty destination returns false without throwing.
            Assert.False(IndexKeys.TryWriteField(Span<byte>.Empty, codec, ascending: true, textVal, out int wEmpty));
            Assert.Equal(0, wEmpty);
            Assert.False(IndexKeys.TryWriteField(Span<byte>.Empty, codec, ascending: true, KeyValue.Null, out int wNullEmpty));
            Assert.Equal(0, wNullEmpty);

            // Encode into a full buffer to get exact length.
            byte[] full = new byte[codec.MaxFieldBytes];
            Assert.True(IndexKeys.TryWriteField(full, codec, ascending: true, textVal, out int exactLen));
            Assert.True(exactLen > 255);

            // Destination shorter than exactLen returns false without throwing or mutating destination.
            byte[] shortBuf = new byte[exactLen - 1];
            Array.Fill(shortBuf, (byte)0xCC);
            Assert.False(IndexKeys.TryWriteField(shortBuf, codec, ascending: true, textVal, out int wShort));
            Assert.Equal(0, wShort);
            Assert.All(shortBuf, b => Assert.Equal((byte)0xCC, b));

            // Destination of exact actual length (< MaxPayloadBytes) succeeds via scratch buffer and matches full encoding.
            byte[] exactBuf = new byte[exactLen];
            Assert.True(IndexKeys.TryWriteField(exactBuf, codec, ascending: true, textVal, out int wExact));
            Assert.Equal(exactLen, wExact);
            Assert.Equal(full[..exactLen], exactBuf);

            // Very long WholeSeekArgument (> 8192 max payload bytes -> exercises ArrayPool<byte>.Shared rent/return).
            string longSeek = new string('é', 2000);
            KeyValue longVal = KeyValue.OfText(longSeek.AsMemory());
            Assert.False(IndexKeys.TryWriteField(new byte[64], codec, ascending: true, longVal, out int wLongShort, TextKeyExtent.WholeSeekArgument));
            Assert.Equal(0, wLongShort);

            byte[] largeBuf = new byte[codec.MaxFieldBytesFor(longSeek.Length)];
            Assert.True(IndexKeys.TryWriteField(largeBuf, codec, ascending: true, longVal, out int longExactLen, TextKeyExtent.WholeSeekArgument));
            byte[] exactLongBuf = new byte[longExactLen];
            Assert.True(IndexKeys.TryWriteField(exactLongBuf, codec, ascending: true, longVal, out int wLongExact, TextKeyExtent.WholeSeekArgument));
            Assert.Equal(longExactLen, wLongExact);
            Assert.Equal(largeBuf[..longExactLen], exactLongBuf);
        }
    }
}
