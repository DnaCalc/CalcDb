using System.Buffers.Binary;
using System.Text;

namespace CalcDb.Format.Tests;

/// <summary>
/// Malformed-format corpus across every decoder in <see cref="CalcDb.Format"/> (W-04/description-inspector,
/// T-FMT-02..14, T-EVID-17-adjacent): truncated, zeroed, cyclic, negative-cast, overflow-length, and corrupt inputs must
/// produce structured refusals or typed <see cref="FormatViolationException"/> without unhandled bounds/overflow/EOF exceptions.
/// </summary>
public sealed class MalformedFormatCorpusTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    [Fact]
    public void Corrupt_truncated_zeroed_and_mismatched_headers_are_refused_structurally()
    {
        // T-FMT-01 / T-FMT-07: ProfileSelector never throws on short, zeroed, or corrupt headers.
        Assert.Equal(ProfileRefusal.TooShort, ProfileSelector.Select(ReadOnlySpan<byte>.Empty, out FileProfile? p0, D));
        Assert.Null(p0);
        Assert.Equal(ProfileRefusal.TooShort, ProfileSelector.Select(new byte[23], out _, D));

        byte[] zeroPage = new byte[D.PageSize];
        Assert.Equal(ProfileRefusal.BadMagic, ProfileSelector.Select(zeroPage, out _, D));

        byte[] badSig = new byte[D.PageSize];
        D.Header.MagicBytes.CopyTo(badSig, 0);
        Assert.Equal(ProfileRefusal.UnknownSignature, ProfileSelector.Select(badSig, out _, D));

        byte[] jet3 = new byte[D.PageSize];
        D.Header.MagicBytes.CopyTo(jet3, 0);
        D.Header.JetSignature.CopyTo(jet3, D.Header.SignatureOffset);
        jet3[D.Header.Version.Offset] = 0x00;
        Assert.Equal(ProfileRefusal.Jet3Excluded, ProfileSelector.Select(jet3, out _, D));

        byte[] unknownVer = (byte[])jet3.Clone();
        unknownVer[D.Header.Version.Offset] = 0x04;
        Assert.Equal(ProfileRefusal.UnknownVersion, ProfileSelector.Select(unknownVer, out _, D));

        byte[] mismatchJet = (byte[])jet3.Clone();
        mismatchJet[D.Header.Version.Offset] = 0x02;
        Assert.Equal(ProfileRefusal.SignatureVersionMismatch, ProfileSelector.Select(mismatchJet, out _, D));

        byte[] mismatchAce = new byte[D.PageSize];
        D.Header.MagicBytes.CopyTo(mismatchAce, 0);
        D.Header.AceSignature.CopyTo(mismatchAce, D.Header.SignatureOffset);
        mismatchAce[D.Header.Version.Offset] = 0x01;
        Assert.Equal(ProfileRefusal.SignatureVersionMismatch, ProfileSelector.Select(mismatchAce, out _, D));

        // T-EVID-17-adjacent: truncated page-0 headers refuse without IndexOutOfRangeException or EndOfStreamException.
        Assert.False(DatabaseHeader.TryDecode(new byte[100], D, out DatabaseHeader? shortHdr, out string? shortFail));
        Assert.Null(shortHdr);
        Assert.False(string.IsNullOrEmpty(shortFail));
        Assert.Throws<FormatViolationException>(() => DatabaseHeader.Decode(new byte[100], D));

        // HeaderMask decode/encode on truncated/zeroed spans is bounded and self-inverse.
        byte[] thirty = new byte[30];
        byte[] masked30 = HeaderMask.Decode(thirty, D);
        Assert.Equal(HeaderMask.Bytes(6), masked30[D.Header.MaskStart..]);
        Assert.Equal(thirty, HeaderMask.Encode(masked30, D));

        // Inspector handles empty, short (< pageSize), valid-prefix truncated, and trailing-byte files cleanly.
        Assert.Equal(ProfileRefusal.TooShort, Inspector.Inspect(Array.Empty<byte>(), D).Refusal);
        byte[] shortValidHeader = new byte[120];
        D.Header.MagicBytes.CopyTo(shortValidHeader, 0);
        D.Header.AceSignature.CopyTo(shortValidHeader, D.Header.SignatureOffset);
        shortValidHeader[D.Header.Version.Offset] = 0x02;
        InspectionReport shortReport = Inspector.Inspect(shortValidHeader, D);
        Assert.Equal(ProfileRefusal.None, shortReport.Refusal);
        Assert.Null(shortReport.Header);
        Assert.Equal(0, shortReport.PageCount);
        Assert.Equal(120, shortReport.TrailingBytes);
        Assert.Contains(shortReport.Problems, p => p.Contains("120 bytes", StringComparison.Ordinal));
    }

    [Fact]
    public void Header_mask_and_protection_decoders_refuse_corrupt_crypto_and_password_metadata()
    {
        // T-FMT-08: confirm HeaderMask RC4 keystream first byte (II-03 §1.2) and sort bytes (R-FMT-1 FMT1-COLLATING).
        byte[] mask = HeaderMask.Bytes(D.Header.MaskLength);
        Assert.Equal((byte)0xB5, mask[0]);
        Assert.Equal(D.Header.MaskLength, mask.Length);

        byte[] page0 = new byte[D.PageSize];
        DatabaseHeaderEncoder.EncodeAccdb2007(page0, new TextSortOrder(1033, 0, 1), 1252, 0UL, D, stackalloc byte[2]);
        Assert.Equal((byte)(0x09 ^ mask[D.Header.SortIdentifier.Offset - D.Header.MaskStart]), page0[D.Header.SortIdentifier.Offset]);
        Assert.Equal((byte)(0x04 ^ mask[D.Header.SortIdentifier.Offset + 1 - D.Header.MaskStart]), page0[D.Header.SortIdentifier.Offset + 1]);
        Assert.Equal(new TextSortOrder(1033, 0, 1), DatabaseHeader.Decode(page0, D).SortOrder);

        // Zeroed / short headers fail DatabaseProtection cleanly.
        Assert.Null(DatabaseProtection.Inspect(new byte[D.PageSize - 1], D));
        Assert.Null(DatabaseProtection.Inspect(new byte[D.PageSize], D));
        Assert.False(DatabaseProtection.TryAuthenticate(new byte[100], "pw", out DatabaseProtectionInfo? authInfo, out _, out string? authFail, D));
        Assert.Null(authInfo);
        Assert.False(string.IsNullOrEmpty(authFail));

        // Corrupt ACCDB crypto descriptor lengths and malformed XML fail with UnsupportedProvider, never throwing.
        byte[] badLen = (byte[])page0.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(badLen.AsSpan(DatabaseProtection.CryptoInfoLengthOffset), 4);
        DatabaseProtectionInfo? badLenInfo = DatabaseProtection.Inspect(badLen, D);
        Assert.Equal(DatabaseProtectionKind.UnsupportedProvider, badLenInfo!.Kind);

        byte[] hugeLen = (byte[])page0.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(hugeLen.AsSpan(DatabaseProtection.CryptoInfoLengthOffset), 4090);
        Assert.Equal(DatabaseProtectionKind.UnsupportedProvider, DatabaseProtection.Inspect(hugeLen, D)!.Kind);

        byte[] badXml = (byte[])page0.Clone();
        byte[] decoded = HeaderMask.Decode(badXml, D);
        decoded[DatabaseProtection.EncodingKeyOffset] = 0x11;
        HeaderMask.Encode(decoded, D).CopyTo(badXml, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(badXml.AsSpan(DatabaseProtection.CryptoInfoLengthOffset), 20);
        BinaryPrimitives.WriteUInt16LittleEndian(badXml.AsSpan(DatabaseProtection.CryptoInfoLengthOffset + 2), 4);
        BinaryPrimitives.WriteUInt16LittleEndian(badXml.AsSpan(DatabaseProtection.CryptoInfoLengthOffset + 4), 4);
        BinaryPrimitives.WriteInt32LittleEndian(badXml.AsSpan(DatabaseProtection.CryptoInfoLengthOffset + 6), 0x40);
        Encoding.UTF8.GetBytes("<not-xml!!!!").CopyTo(badXml, DatabaseProtection.CryptoInfoLengthOffset + 10);
        Assert.Equal(DatabaseProtectionKind.UnsupportedProvider, DatabaseProtection.Inspect(badXml, D)!.Kind);
    }

    [Fact]
    public void Malformed_TableDef_counts_cycles_offsets_names_and_updater_bounds_fail_cleanly()
    {
        // T-FMT-02 / T-FMT-09: TableDefSegmentView refuses zeroed, short, wrong-kind, cyclic, and over-budget chains.
        byte[] wrongKind = new byte[D.PageSize];
        wrongKind[0] = 0x01;
        Assert.Null(TableDefSegmentView.Open(2, _ => wrongKind, D, 4, out string? kindFail));
        Assert.Contains("not a TableDef", kindFail, StringComparison.Ordinal);

        Assert.Null(TableDefSegmentView.Open(2, _ => new byte[128], D, 4, out _));

        byte[] p2 = new byte[D.PageSize];
        p2[0] = 0x02;
        BinaryPrimitives.WriteUInt32LittleEndian(p2.AsSpan(4), 3);
        byte[] p3 = new byte[D.PageSize];
        p3[0] = 0x02;
        BinaryPrimitives.WriteUInt32LittleEndian(p3.AsSpan(4), 2);
        var cyclePages = new Dictionary<uint, ReadOnlyMemory<byte>> { [2] = p2, [3] = p3 };
        Assert.Null(TableDefSegmentView.Open(2, p => cyclePages.TryGetValue(p, out ReadOnlyMemory<byte> m) ? m : null, D, 8, out string? cycleFail));
        Assert.Contains("cycle", cycleFail, StringComparison.Ordinal);
        Assert.Null(TableDefSegmentView.Open(2, p => cyclePages.TryGetValue(p, out ReadOnlyMemory<byte> m) ? m : null, D, 1, out string? budgetFail));
        Assert.Contains("budget", budgetFail, StringComparison.Ordinal);

        // Regression for uint->int sign wraparound in RealIndexCount and LogicalIndexCount (0xFFFFFFFF == -1 if signed).
        byte[] tdef = new byte[D.PageSize];
        tdef[0] = 0x02;
        D.TableDef.RealIndexCount.Write(tdef, 0xFFFF_FFFFu);
        TableDefSegmentView negRealView = TableDefSegmentView.Open(2, _ => tdef, D, 4, out _)!;
        Assert.Null(TableDefDecoder.Decode(negRealView, 2, D, out string? realFail));
        Assert.Contains("real indexes", realFail, StringComparison.Ordinal);

        // Minimal 0-column stream with negative-looking LogicalIndexCount = 0xFFFFFFFF.
        byte[] tdefNegLogical = new byte[D.PageSize];
        tdefNegLogical[0] = 0x02;
        D.TableDef.LogicalIndexCount.Write(tdefNegLogical, 0xFFFF_FFFFu);
        TableDefSegmentView negLogicalView = TableDefSegmentView.Open(2, _ => tdefNegLogical, D, 4, out _)!;
        Assert.Null(TableDefDecoder.Decode(negLogicalView, 2, D, out string? logicalFail));
        Assert.Contains("logical indexes", logicalFail, StringComparison.Ordinal);

        // Huge ColumnCount exceeding stream length, odd UTF-16 name length, and > MaxNameBytes length.
        byte[] tdefColsOverflow = new byte[D.PageSize];
        tdefColsOverflow[0] = 0x02;
        D.TableDef.ColumnCount.Write(tdefColsOverflow, 500);
        TableDefSegmentView colsOverflowView = TableDefSegmentView.Open(2, _ => tdefColsOverflow, D, 4, out _)!;
        Assert.Null(TableDefDecoder.Decode(colsOverflowView, 2, D, out _));

        byte[] tdefBadName = new byte[D.PageSize];
        tdefBadName[0] = 0x02;
        D.TableDef.ColumnCount.Write(tdefBadName, 1);
        int nameAt = D.TableDef.RealIndexRecordsOffset + D.Column.BlockBytes;
        BinaryPrimitives.WriteUInt16LittleEndian(tdefBadName.AsSpan(nameAt), 3); // odd UTF-16 length
        TableDefSegmentView oddNameView = TableDefSegmentView.Open(2, _ => tdefBadName, D, 4, out _)!;
        Assert.Null(TableDefDecoder.Decode(oddNameView, 2, D, out string? nameFail));
        Assert.Contains("impossible byte length", nameFail, StringComparison.Ordinal);

        // TableDefUpdater bounds against negative/overflow index and row-count underflow.
        Assert.False(TableDefUpdater.TryReadEntryCount(tdefBadName, -1, D, out _));
        Assert.False(TableDefUpdater.TryReadEntryCount(tdefBadName, int.MaxValue / 4, D, out _));
        Assert.False(TableDefUpdater.TryReadUniqueEntryCount(tdefBadName, int.MaxValue / 4, D, out _));
        Assert.False(TableDefUpdater.TryUpdateCounts(tdefBadName, -1, null, [], [], D, out string? underflowFail));
        Assert.Contains("out of range", underflowFail, StringComparison.Ordinal);
        Assert.False(TableDefUpdater.TryUpdateCounts(tdefBadName, 0, null, [int.MaxValue / 4], [], D, out _));
    }

    [Fact]
    public void Malformed_data_page_slots_and_row_envelopes_refuse_without_out_of_bounds_exceptions()
    {
        // T-FMT-06 / T-FMT-10: CheckedSlot refuses short pages, wrong kind, LVAL mismatch, bad slot/rowCount, out-of-range offsets.
        Assert.Null(DataPages.CheckedSlot(new byte[100], 0, D, out _));
        byte[] page = new byte[D.PageSize];
        Assert.Null(DataPages.CheckedSlot(page, 0, D, out _)); // kind 0x00

        page[0] = 0x01;
        D.DataPage.RowCount.Write(page, 2);
        BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(14), 4097); // slot 0 start past PageSize
        Assert.Null(DataPages.CheckedSlot(page, 0, D, out _));

        BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(14), 4000);
        BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(16), 4050); // slot 1 start 4050 > slot 0 start 4000 => end < start
        Assert.Null(DataPages.CheckedSlot(page, 1, D, out _));

        BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(16), 10); // inside [0, 18) directory
        Assert.Null(DataPages.CheckedSlot(page, 1, D, out _));

        Assert.Null(DataPages.CheckedSlot(page, -1, D, out _));
        Assert.Null(DataPages.CheckedSlot(page, 2, D, out _));

        D.DataPage.RowCount.Write(page, 257);
        Assert.Null(DataPages.CheckedSlot(page, 0, D, out _));

        // T-FMT-06 / MaskBit regression: negative physical column index never indexes before MaskStart.
        byte[] validRow = Convert.FromHexString("04002A000000480069000A000A000600020007");
        Assert.True(RowEnvelope.TryOpen(validRow, D, out RowEnvelope env, out _));
        Assert.False(env.MaskBit(-1));
        Assert.False(env.MaskBit(-1000));
        Assert.False(env.MaskBit(4));
        Assert.Equal(FieldOutcome.Malformed, env.ReadField(new ColumnDescriptor
        {
            Name = "Neg",
            TypeCode = NativeTypes.Long,
            PhysicalNumber = -1,
            VariableIndex = 0,
            ColumnId = 0,
            TypeInfo = 0,
            Flags = 1,
            ExtendedFlags = 0,
            FixedOffset = 0,
            Length = 4,
            IsFixed = true,
        }, 6).Outcome);

        Assert.False(RowEnvelope.TryOpen(ReadOnlySpan<byte>.Empty, D, out _, out _));
        Assert.False(RowEnvelope.TryOpen([0x01], D, out _, out _));
        Assert.False(RowEnvelope.TryOpen([0xFF, 0xFF, 0x00], D, out _, out _));

        byte[] eodPastTrailer = Convert.FromHexString("02002A000000FFFF0000010003");
        Assert.True(RowEnvelope.TryOpen(eodPastTrailer, D, out RowEnvelope badVarEnv, out _));
        FieldRead varBad = badVarEnv.ReadField(new ColumnDescriptor
        {
            Name = "V",
            TypeCode = NativeTypes.Text,
            PhysicalNumber = 1,
            VariableIndex = 0,
            ColumnId = 1,
            TypeInfo = 0,
            Flags = 0,
            ExtendedFlags = 0,
            FixedOffset = 0,
            Length = 10,
            IsFixed = false,
        }, 6);
        Assert.Equal(FieldOutcome.Malformed, varBad.Outcome);
    }

    [Fact]
    public void Malformed_long_values_usage_maps_property_blobs_and_index_pages_refuse_without_exceptions()
    {
        // T-FMT-11: LongValuePlan refuses short (<12B), invalid high nibble, and overflowing inline lengths.
        Assert.Null(LongValuePlan.Inspect([], out _));
        Assert.Null(LongValuePlan.Inspect(new byte[11], out _));

        byte[] badFlag = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(badFlag, 0xC000_0005u);
        Assert.Null(LongValuePlan.Inspect(badFlag, out string? lvFlagFail));
        Assert.Contains("0xC0000000", lvFlagFail, StringComparison.Ordinal);

        byte[] inlineOverflow = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(inlineOverflow, 0x8000_0020u); // claims 32 bytes, only 4 inline bytes follow
        Assert.Null(LongValuePlan.Inspect(inlineOverflow, out _));

        byte[] inlineHuge = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(inlineHuge, 0xBFFF_FFFFu);
        Assert.Null(LongValuePlan.Inspect(inlineHuge, out _));

        // T-FMT-12: MapDeclaration & MapPages refuse empty, short inline, unknown type, and truncated/unaligned type 1 references.
        Assert.Null(MapDeclaration.Decode([], D, out _));
        Assert.Null(MapDeclaration.Decode([0x00, 0x01, 0x02], D, out _));
        Assert.Null(MapDeclaration.Decode([0x02, 0x00, 0x00, 0x00, 0x00], D, out _));
        Assert.Null(MapDeclaration.Decode([0x01], D, out _));
        Assert.Null(MapDeclaration.Decode([0x01, 0x28, 0x00], D, out _));
        Assert.Null(MapDeclaration.Decode([0x01, 0x28, 0x00, 0x00, 0x00, 0x99], D, out _));

        byte[] refMapPage = new byte[D.PageSize];
        DataPages.Initialize(refMapPage, 0, D);
        Assert.True(DataPages.TryAppendRow(refMapPage, [0x01, 0x28, 0x00, 0x00, 0x00], D, out _, out _));
        Assert.False(MapPages.TryInlineBit(refMapPage, 0, 5, D, out _, out _, out string? refBitFail));
        Assert.Contains("reference declaration", refBitFail, StringComparison.Ordinal);
        Assert.Null(MapPages.InlinePages(refMapPage, 0, D, out _));

        // T-FMT-13: PropertyBlob refuses missing signature, truncated sections, >= 0x80000000 overflow lengths, and corrupt records.
        Assert.Null(PropertyBlob.Read([], out _));
        Assert.Null(PropertyBlob.Read("NOPE00"u8, out _));
        Assert.Null(PropertyBlob.Read([0x4D, 0x52, 0x32, 0x00, 0x01], out _));

        byte[] hugeSection = new byte[16];
        "MR2\0"u8.CopyTo(hugeSection);
        BinaryPrimitives.WriteUInt32LittleEndian(hugeSection.AsSpan(4), 0x8000_0006u);
        Assert.Null(PropertyBlob.Read(hugeSection, out string? secFail));
        Assert.Contains("declares", secFail, StringComparison.Ordinal);

        byte[] valueBeforeNames = new byte[10];
        "MR2\0"u8.CopyTo(valueBeforeNames);
        BinaryPrimitives.WriteUInt32LittleEndian(valueBeforeNames.AsSpan(4), 6);
        BinaryPrimitives.WriteUInt16LittleEndian(valueBeforeNames.AsSpan(8), (ushort)PropertySectionKind.ObjectValues);
        Assert.Null(PropertyBlob.Read(valueBeforeNames, out _));

        byte[] hugeBlock = new byte[22];
        "MR2\0"u8.CopyTo(hugeBlock);
        BinaryPrimitives.WriteUInt32LittleEndian(hugeBlock.AsSpan(4), 8); // name section length = 8
        BinaryPrimitives.WriteUInt16LittleEndian(hugeBlock.AsSpan(8), (ushort)PropertySectionKind.Names); // name section kind 0x0080
        BinaryPrimitives.WriteUInt16LittleEndian(hugeBlock.AsSpan(10), 0); // 0 name bytes
        BinaryPrimitives.WriteUInt32LittleEndian(hugeBlock.AsSpan(12), 10); // value section length = 10
        BinaryPrimitives.WriteUInt16LittleEndian(hugeBlock.AsSpan(16), (ushort)PropertySectionKind.ColumnValues); // value section kind 0x0001
        BinaryPrimitives.WriteUInt32LittleEndian(hugeBlock.AsSpan(18), 0x8000_0010u); // map-name block overflow
        Assert.Null(PropertyBlob.Read(hugeBlock, out string? blkFail));
        Assert.Contains("map-name block", blkFail, StringComparison.Ordinal);

        // T-FMT-14: IndexPages refuses short pages, wrong kind, bit 0, past-area boundary, invalid prefix, and short leaf/interior entries.
        Assert.Null(IndexPages.Decode(new byte[D.PageSize - 1], D, out _));
        byte[] badIdxKind = new byte[D.PageSize];
        badIdxKind[0] = 0x01;
        Assert.Null(IndexPages.Decode(badIdxKind, D, out _));

        byte[] shortLeafEntry = new byte[D.PageSize];
        shortLeafEntry[0] = D.IndexPage.LeafKind;
        shortLeafEntry[D.IndexPage.EntryMaskOffset] = 0x08; // bit 3 => entry length 3 < 4-byte leaf trailer
        Assert.Null(IndexPages.Decode(shortLeafEntry, D, out string? leafShortFail));
        Assert.Contains("trailer", leafShortFail, StringComparison.Ordinal);

        byte[] shortInteriorEntry = new byte[D.PageSize];
        shortInteriorEntry[0] = D.IndexPage.InteriorKind;
        shortInteriorEntry[D.IndexPage.EntryMaskOffset] = 0x80; // bit 7 => entry length 7 < 8-byte interior trailer
        Assert.Null(IndexPages.Decode(shortInteriorEntry, D, out string? intShortFail));
        Assert.Contains("trailer", intShortFail, StringComparison.Ordinal);

        // BUG-REV-110: cyclic TableDef chains (self-loop and 2-page cycle where every page is in continuations) are still
        // inspected via unvisited 0x02 tracking and recorded in Problems instead of being skipped silently.
        byte[] cyclicFile = new byte[3 * D.PageSize];
        DatabaseHeaderEncoder.EncodeAccdb2007(cyclicFile.AsSpan(0, D.PageSize), new TextSortOrder(1033, 0, 1), 1252, 0UL, D, stackalloc byte[2]);
        cyclicFile[1 * D.PageSize] = 0x02;
        D.TableDef.NextPage.Write(cyclicFile.AsSpan(1 * D.PageSize, D.PageSize), 2);
        cyclicFile[2 * D.PageSize] = 0x02;
        D.TableDef.NextPage.Write(cyclicFile.AsSpan(2 * D.PageSize, D.PageSize), 1);

        InspectionReport cyclicReport = Inspector.Inspect(cyclicFile, D);
        Assert.Contains(cyclicReport.Problems, p => p.Contains("cycle", StringComparison.OrdinalIgnoreCase));
    }
}
