namespace CalcDb.Format.Tests;

/// <summary>
/// Boundary-bit and word-boundary edge-case coverage for <see cref="IndexPages.Decode"/>'s 64-bit
/// <c>TrailingZeroCount</c> / <c>PopCount</c> mask scanner (II-05 §2, w195-speed).
/// </summary>
public sealed class Wave195IndexPagesDecodeTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    [Fact]
    public void Decode_handles_empty_mask_and_rejects_nonzero_prefix_on_empty_mask()
    {
        byte[] page = new byte[D.PageSize];
        IndexPages.InitializeLeaf(page, owner: 42, D);

        IndexPage? empty = IndexPages.Decode(page, D, out string? failure);
        Assert.NotNull(empty);
        Assert.Null(failure);
        Assert.Equal(0, empty!.Count);
        Assert.Equal(0, empty.PrefixLength);
        Assert.True(empty.Prefix.IsEmpty);
        Assert.Equal(42u, empty.Owner);
        Assert.True(empty.IsLeaf);

        D.IndexPage.PrefixLength.Write(page, 1);
        Assert.Null(IndexPages.Decode(page, D, out string? prefixFail));
        Assert.Contains("empty page with prefix length 1", prefixFail, StringComparison.Ordinal);
    }

    [Fact]
    public void Decode_refuses_boundary_bit_0_even_when_out_of_range_bits_are_also_set()
    {
        byte[] page = new byte[D.PageSize];
        IndexPages.InitializeLeaf(page, owner: 10, D);
        SetMaskBit(page, 0);

        Assert.Null(IndexPages.Decode(page, D, out string? fail0));
        Assert.Equal("boundary bit 0 cannot end a nonempty entry", fail0);

        // Bit 0 must still be reported before any out-of-range bit past EntryAreaBytes.
        SetMaskBit(page, D.IndexPage.EntryAreaBytes + 1);
        Assert.Null(IndexPages.Decode(page, D, out string? failBoth));
        Assert.Equal("boundary bit 0 cannot end a nonempty entry", failBoth);
    }

    [Fact]
    public void Decode_handles_64bit_word_boundaries_and_max_bit_index_on_leaf_and_interior_pages()
    {
        // Leaf page: boundaries at 63 (word 0 MSB), 64 (word 1 LSB), 127, 128, 3583 (word 55 MSB),
        // 3584 (trailing byte 448 LSB), 3615 (trailing byte 451 MSB), and 3616 (exact EntryAreaBytes, byte 452 bit 0).
        int[] leafEnds = [63, 64, 127, 128, 3583, 3584, 3615, 3616];
        VerifyBoundarySet(leafEnds, isLeaf: true, prefixLength: 4);

        // Interior page (8-byte trailer): same word boundaries with prefixLength = 8 so 1-byte suffixes still meet trailer >= 8.
        int[] interiorEnds = [63, 64, 127, 128, 3583, 3584, 3615, 3616];
        VerifyBoundarySet(interiorEnds, isLeaf: false, prefixLength: 8);
    }

    [Fact]
    public void Decode_handles_full_valid_mask_across_every_word_and_trailing_byte()
    {
        byte[] page = new byte[D.PageSize];
        IndexPages.InitializeLeaf(page, owner: 77, D);
        const int prefixLength = 4;
        D.IndexPage.PrefixLength.Write(page, prefixLength);
        D.IndexPage.FreeCount.Write(page, 0);

        // Fill entry area with deterministic non-zero payload bytes.
        Span<byte> area = page.AsSpan(D.IndexPage.EntryAreaOffset, D.IndexPage.EntryAreaBytes);
        for (int i = 0; i < area.Length; i++)
        {
            area[i] = (byte)((i * 13 + 7) & 0xFF);
        }

        // Set every valid boundary bit from 4 through 3616 inclusive (3,613 entries across all 56 ulongs + 5 tail bytes).
        for (int b = 4; b <= D.IndexPage.EntryAreaBytes; b++)
        {
            SetMaskBit(page, b);
        }

        IndexPage? decoded = IndexPages.Decode(page, D, out string? failure);
        Assert.NotNull(decoded);
        Assert.Null(failure);
        Assert.Equal(D.IndexPage.EntryAreaBytes - 3, decoded!.Count);
        Assert.Equal(prefixLength, decoded.PrefixLength);

        for (int i = 0; i < decoded.Count; i++)
        {
            IndexEntryView entry = decoded.Entry(i);
            int expectedEnd = i + 4;
            Assert.Equal(expectedEnd, entry.End);
            if (i == 0)
            {
                Assert.True(entry.FullBytes().AsSpan().SequenceEqual(area[..4]));
            }
            else
            {
                byte[] full = entry.FullBytes();
                Assert.Equal(5, full.Length);
                Assert.True(full.AsSpan(0, 4).SequenceEqual(area[..4]));
                Assert.Equal(area[expectedEnd - 1], full[4]);
            }
        }

        // Full mask with bit 0 also set refuses bit 0; full mask with bit 3617..3623 refuses 3617.
        byte[] allFF = (byte[])page.Clone();
        allFF.AsSpan(D.IndexPage.EntryMaskOffset, D.IndexPage.EntryMaskBytes).Fill(0xFF);
        Assert.Null(IndexPages.Decode(allFF, D, out string? allFFFail));
        Assert.Equal("boundary bit 0 cannot end a nonempty entry", allFFFail);

        allFF[D.IndexPage.EntryMaskOffset] = 0xFE; // clear bit 0 only
        Assert.Null(IndexPages.Decode(allFF, D, out string? pastAreaFail));
        Assert.Equal($"boundary {D.IndexPage.EntryAreaBytes + 1} claims an end outside the {D.IndexPage.EntryAreaBytes}-byte entry area", pastAreaFail);
    }

    [Fact]
    public void Decode_refuses_out_of_range_bits_in_trailing_bytes_and_full_64bit_words_in_ascending_order()
    {
        // Every out-of-range bit in byte 452 (bits 3617..3623) must be refused with the exact bit number.
        for (int badBit = D.IndexPage.EntryAreaBytes + 1; badBit < D.IndexPage.EntryMaskBytes * 8; badBit++)
        {
            byte[] page = new byte[D.PageSize];
            IndexPages.InitializeLeaf(page, owner: 12, D);
            SetMaskBit(page, D.IndexPage.EntryAreaBytes); // valid max bit 3616
            SetMaskBit(page, badBit);
            Assert.Null(IndexPages.Decode(page, D, out string? failure));
            Assert.Equal($"boundary {badBit} claims an end outside the {D.IndexPage.EntryAreaBytes}-byte entry area", failure);
        }

        // Multiple out-of-range bits must report the lowest invalid bit, and before any short-entry trailer check.
        {
            byte[] page = new byte[D.PageSize];
            IndexPages.InitializeLeaf(page, owner: 12, D);
            SetMaskBit(page, 2); // would fail leaf 4-byte trailer if reached
            SetMaskBit(page, 3622);
            SetMaskBit(page, 3618);
            Assert.Null(IndexPages.Decode(page, D, out string? failure));
            Assert.Equal($"boundary 3618 claims an end outside the {D.IndexPage.EntryAreaBytes}-byte entry area", failure);
        }

        // Exercise the 64-bit word loop's out-of-range path directly with a descriptor whose EntryAreaBytes ends inside a ulong word.
        FormatDescriptor smallAreaDescriptor = D with
        {
            IndexPage = D.IndexPage with
            {
                EntryMaskBytes = 24, // 3 full ulong words (bits 0..191)
                EntryAreaBytes = 100, // splits word 1 (bits 64..127); word 2 (bits 128..191) is entirely past EntryAreaBytes
            },
        };

        // Valid bit at exact limit 100 inside word 1.
        {
            byte[] page = new byte[smallAreaDescriptor.PageSize];
            IndexPages.InitializeLeaf(page, owner: 5, smallAreaDescriptor);
            SetMaskBit(page, 63, smallAreaDescriptor);
            SetMaskBit(page, 100, smallAreaDescriptor);
            IndexPage? ok = IndexPages.Decode(page, smallAreaDescriptor, out string? fail);
            Assert.NotNull(ok);
            Assert.Null(fail);
            Assert.Equal(2, ok!.Count);
            Assert.Equal(63, ok.Entry(0).End);
            Assert.Equal(100, ok.Entry(1).End);
        }

        // Invalid bit 101 inside word 1 (limit >= 0).
        {
            byte[] page = new byte[smallAreaDescriptor.PageSize];
            IndexPages.InitializeLeaf(page, owner: 5, smallAreaDescriptor);
            SetMaskBit(page, 100, smallAreaDescriptor);
            SetMaskBit(page, 101, smallAreaDescriptor);
            SetMaskBit(page, 127, smallAreaDescriptor);
            Assert.Null(IndexPages.Decode(page, smallAreaDescriptor, out string? fail));
            Assert.Equal("boundary 101 claims an end outside the 100-byte entry area", fail);
        }

        // Invalid bit 130 inside word 2 (limit < 0, entire word beyond EntryAreaBytes).
        {
            byte[] page = new byte[smallAreaDescriptor.PageSize];
            IndexPages.InitializeLeaf(page, owner: 5, smallAreaDescriptor);
            SetMaskBit(page, 100, smallAreaDescriptor);
            SetMaskBit(page, 130, smallAreaDescriptor);
            Assert.Null(IndexPages.Decode(page, smallAreaDescriptor, out string? fail));
            Assert.Equal("boundary 130 claims an end outside the 100-byte entry area", fail);
        }
    }

    private static void VerifyBoundarySet(int[] expectedEnds, bool isLeaf, int prefixLength)
    {
        byte[] page = new byte[D.PageSize];
        IndexPages.InitializeLeaf(page, owner: 99, D);
        if (!isLeaf)
        {
            D.DataPage.Kind.Write(page, D.IndexPage.InteriorKind);
            D.IndexPage.Level.Write(page, 1);
            D.IndexPage.TailChild.Write(page, 55);
        }
        D.IndexPage.PrefixLength.Write(page, (ulong)prefixLength);
        D.IndexPage.FreeCount.Write(page, (ulong)(D.IndexPage.EntryAreaBytes - expectedEnds[^1]));

        Span<byte> area = page.AsSpan(D.IndexPage.EntryAreaOffset, D.IndexPage.EntryAreaBytes);
        for (int i = 0; i < area.Length; i++)
        {
            area[i] = (byte)((i * 31 + 3) & 0xFF);
        }
        foreach (int end in expectedEnds)
        {
            SetMaskBit(page, end);
        }

        IndexPage? decoded = IndexPages.Decode(page, D, out string? failure);
        Assert.NotNull(decoded);
        Assert.Null(failure);
        Assert.Equal(isLeaf, decoded!.IsLeaf);
        Assert.Equal(expectedEnds.Length, decoded.Count);
        Assert.Equal(prefixLength, decoded.PrefixLength);

        int prevEnd = 0;
        for (int i = 0; i < expectedEnds.Length; i++)
        {
            IndexEntryView entry = decoded.Entry(i);
            Assert.Equal(expectedEnds[i], entry.End);
            byte[] full = entry.FullBytes();
            if (i == 0)
            {
                Assert.True(full.AsSpan().SequenceEqual(area[..expectedEnds[0]]));
            }
            else
            {
                Assert.Equal(prefixLength + (expectedEnds[i] - prevEnd), full.Length);
                Assert.True(full.AsSpan(0, prefixLength).SequenceEqual(area[..prefixLength]));
                Assert.True(full.AsSpan(prefixLength).SequenceEqual(area[prevEnd..expectedEnds[i]]));
            }
            prevEnd = expectedEnds[i];
        }

        // Verify round-trip bit-exact parity with TryWriteEntries using ascending keys matching the boundary lengths.
        byte[][] entries = IndexPages.Entries(decoded);
        byte[] prefix = area[..prefixLength].ToArray();
        for (int i = 0; i < entries.Length; i++)
        {
            prefix.CopyTo(entries[i], 0);
            if (entries[i].Length > prefixLength)
            {
                entries[i][prefixLength] = (byte)(0x10 + i);
            }
        }
        byte[] rebuilt = new byte[D.PageSize];
        IndexPages.InitializeLeaf(rebuilt, owner: 99, D);
        if (!isLeaf)
        {
            D.DataPage.Kind.Write(rebuilt, D.IndexPage.InteriorKind);
            D.IndexPage.Level.Write(rebuilt, 1);
            D.IndexPage.TailChild.Write(rebuilt, 55);
        }
        Assert.True(IndexPages.TryWriteEntries(rebuilt, entries, prefixLength, D, out string? writeFail), writeFail);
        IndexPage? roundTripped = IndexPages.Decode(rebuilt, D, out string? rtFail);
        Assert.NotNull(roundTripped);
        Assert.Null(rtFail);
        Assert.Equal(expectedEnds.Length, roundTripped!.Count);
        for (int i = 0; i < expectedEnds.Length; i++)
        {
            Assert.Equal(expectedEnds[i], roundTripped.Entry(i).End);
            Assert.Equal(entries[i], roundTripped.Entry(i).FullBytes());
        }
    }

    private static void SetMaskBit(byte[] page, int bit, FormatDescriptor? descriptor = null)
    {
        FormatDescriptor d = descriptor ?? D;
        page[d.IndexPage.EntryMaskOffset + (bit / 8)] |= (byte)(1 << (bit % 8));
    }
}
