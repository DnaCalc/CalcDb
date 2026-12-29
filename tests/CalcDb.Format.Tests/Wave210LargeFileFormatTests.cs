using System.Buffers.Binary;
using CalcDb.Format;

namespace CalcDb.Format.Tests;

/// <summary>
/// Wave 210 Track 1 (<c>W-13/large-file-core</c>, Book v1.2 Addendum <c>A-04</c>, <c>Astra C1</c>):
/// format-layer Large-File Mode lifecycle, Page 0 <c>0x80</c> seal, Agile preservation, Jet 4 refusal,
/// <c>Type 0x01</c> 513-pointer 64 GiB reference maps, <c>RowLocator</c> 24-bit bounds, <c>D-LARGE-6</c> row caps,
/// and multi-segment <c>TableDefUsageMapLocator</c> patching.
/// </summary>
public sealed class Wave210LargeFileFormatTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly ulong SampleCreationDateBits = BitConverter.DoubleToUInt64Bits(new DateTime(2026, 12, 28, 12, 0, 0, DateTimeKind.Unspecified).ToOADate());

    private static byte[] MakeHeader(FileFormat format, bool ace2010AgileFlag = true)
    {
        byte[] page0 = new byte[D.PageSize];
        Span<byte> sid = stackalloc byte[2];
        DatabaseHeaderEncoder.Encode(page0, format, new TextSortOrder(1033, 0, format == FileFormat.Ace2010 ? (sbyte)1 : (sbyte)0), 1252, SampleCreationDateBits, D, sid, ace2010AgileFlag);
        return page0;
    }

    [Theory]
    [InlineData(FileFormat.Ace2007, 0x02, 0x82)]
    [InlineData(FileFormat.Ace2010, 0x03, 0x83)]
    [InlineData(FileFormat.Ace2016, 0x05, 0x85)]
    [InlineData(FileFormat.Ace2019, 0x06, 0x86)]
    public void Sealed_accdb_headers_select_underlying_format_with_IsLargeFileSealed_and_preserve_Agile_flag(
        FileFormat format,
        byte unsealedCode,
        byte sealedCode)
    {
        byte[] page0 = MakeHeader(format);
        Assert.Equal(unsealedCode, page0[D.Header.Version.Offset]);
        byte byte21Before = page0[D.Header.Version.Offset + 1];

        Assert.Equal(ProfileRefusal.None, ProfileSelector.Select(page0, out FileProfile? unsealedProfile, D));
        Assert.NotNull(unsealedProfile);
        Assert.Equal(format, unsealedProfile!.Format);
        Assert.Equal(unsealedCode, unsealedProfile.VersionCode);
        Assert.False(unsealedProfile.IsLargeFileSealed);
        Assert.Equal(unsealedCode, unsealedProfile.RawVersionByte);

        Assert.True(DatabaseHeader.TrySetLargeFileSeal(page0, D, out string? sealFailure), sealFailure);
        Assert.Equal(sealedCode, page0[D.Header.Version.Offset]);
        Assert.Equal(byte21Before, page0[D.Header.Version.Offset + 1]);

        Assert.Equal(ProfileRefusal.None, ProfileSelector.Select(page0, out FileProfile? sealedProfile, D));
        Assert.NotNull(sealedProfile);
        Assert.Equal(format, sealedProfile!.Format);
        Assert.Equal(unsealedCode, sealedProfile.VersionCode);
        Assert.True(sealedProfile.IsLargeFileSealed);
        Assert.Equal(sealedCode, sealedProfile.RawVersionByte);

        // Idempotent when already sealed.
        byte[] snapshot = page0.ToArray();
        Assert.True(DatabaseHeader.TrySetLargeFileSeal(page0, D, out string? secondFailure), secondFailure);
        Assert.Equal(snapshot, page0);
    }

    [Fact]
    public void Jet4_mdb_with_0x80_seal_bit_is_refused_by_ProfileSelector_and_TrySetLargeFileSeal()
    {
        byte[] mdbPage0 = MakeHeader(FileFormat.Jet4);
        Assert.Equal(0x01, mdbPage0[D.Header.Version.Offset]);

        // TrySetLargeFileSeal refuses Jet 4 MDB without mutating Page 0.
        Assert.False(DatabaseHeader.TrySetLargeFileSeal(mdbPage0, D, out string? failure));
        Assert.Contains("Jet 4 MDB", failure!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0x01, mdbPage0[D.Header.Version.Offset]);

        // Raw 0x81 on Jet 4 MDB signature is refused cleanly by ProfileSelector.
        mdbPage0[D.Header.Version.Offset] = 0x81;
        Assert.Equal(ProfileRefusal.UnknownVersion, ProfileSelector.Select(mdbPage0, out FileProfile? refusedProfile, D));
        Assert.Null(refusedProfile);

        // 0x81 even under ACE signature is refused cleanly.
        byte[] acePage0 = MakeHeader(FileFormat.Ace2007);
        acePage0[D.Header.Version.Offset] = 0x81;
        Assert.Equal(ProfileRefusal.UnknownVersion, ProfileSelector.Select(acePage0, out FileProfile? aceRefused, D));
        Assert.Null(aceRefused);

        // 0x80 (sealed Jet 3) is refused cleanly as UnknownVersion, not Jet3Excluded.
        acePage0[D.Header.Version.Offset] = 0x80;
        Assert.Equal(ProfileRefusal.UnknownVersion, ProfileSelector.Select(acePage0, out _, D));
    }

    [Fact]
    public void Agile_encryption_and_seal_preserve_each_other_across_Ace2007_Ace2010_Ace2016_Ace2019()
    {
        AgileEncryptionMaterial material = new(
            EncodingKey: [0x11, 0x22, 0x33, 0x44],
            KeyDataSalt: [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16],
            VerifierSalt: [16, 15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1],
            VerifierHashInput: [9, 8, 7, 6, 5, 4, 3, 2, 1, 0, 1, 2, 3, 4, 5, 6],
            DocumentKey: Enumerable.Range(0, 32).Select(i => (byte)(i + 1)).ToArray());

        // Encrypt Ace2007 -> 03 01, then seal -> 83 01, verify authentication still succeeds.
        byte[] page2007 = MakeHeader(FileFormat.Ace2007);
        _ = DatabaseProtection.ApplyAccdbAgileHeaderProtection(page2007, "Secret!2026", D, material);
        Assert.Equal(0x03, page2007[20]);
        Assert.Equal(0x01, page2007[21]);

        Assert.True(DatabaseHeader.TrySetLargeFileSeal(page2007, D, out string? fail), fail);
        Assert.Equal(0x83, page2007[20]);
        Assert.Equal(0x01, page2007[21]);
        Assert.True(DatabaseProtection.TryAuthenticate(page2007, "Secret!2026", out DatabaseProtectionInfo? info, out _, out string? authFail, D), authFail);
        Assert.NotNull(info);
        Assert.True(info!.Profile.IsLargeFileSealed);
        Assert.Equal(FileFormat.Ace2010, info.Profile.Format);

        // Sealed Ace2016 (0x85) and Ace2019 (0x86):
        // - preserveModernVersion: true (CompactDatabase ;pwd=secret, LFM-ENCRYPT-VER cdb10b69b3.a1) keeps 0x85/0x86 + [21]=0x00;
        // - preserveModernVersion: false (in-place NewPassword, r-q76 + LFM-ENCRYPT-VER) writes 0x83 0x01 while STILL preserving bit 0x80!
        foreach ((FileFormat fmt, byte expectedSealed) in new[] { (FileFormat.Ace2016, (byte)0x85), (FileFormat.Ace2019, (byte)0x86) })
        {
            byte[] page = MakeHeader(fmt);
            Assert.True(DatabaseHeader.TrySetLargeFileSeal(page, D, out _));
            Assert.Equal(expectedSealed, page[20]);

            _ = DatabaseProtection.ApplyAccdbAgileHeaderProtection(page, "Strong#99", D, material, preserveModernVersion: true);
            Assert.Equal(expectedSealed, page[20]);
            Assert.Equal(0x00, page[21]);
            Assert.True(DatabaseProtection.TryAuthenticate(page, "Strong#99", out DatabaseProtectionInfo? modernInfo, out _, out string? modernFail, D), modernFail);
            Assert.Equal(fmt, modernInfo!.Profile.Format);
            Assert.True(modernInfo.Profile.IsLargeFileSealed);

            // Clearing password with preserveModernVersion: true also preserves 0x80 seal and modern base version.
            _ = DatabaseProtection.ApplyAccdbAgileHeaderProtection(page, "", D, preserveModernVersion: true);
            Assert.Equal(expectedSealed, page[20]);
            Assert.Equal(ProfileRefusal.None, ProfileSelector.Select(page, out FileProfile? clearedProfile, D));
            Assert.Equal(fmt, clearedProfile!.Format);
            Assert.True(clearedProfile.IsLargeFileSealed);

            // In-place NewPassword path (preserveModernVersion: false) writes 0x83 0x01 preserving the 0x80 seal bit.
            _ = DatabaseProtection.ApplyAccdbAgileHeaderProtection(page, "InPlace#1", D, material, preserveModernVersion: false);
            Assert.Equal(0x83, page[20]);
            Assert.Equal(0x01, page[21]);
            Assert.True(DatabaseProtection.TryAuthenticate(page, "InPlace#1", out DatabaseProtectionInfo? inPlaceInfo, out _, out string? inPlaceFail, D), inPlaceFail);
            Assert.Equal(FileFormat.Ace2010, inPlaceInfo!.Profile.Format);
            Assert.True(inPlaceInfo.Profile.IsLargeFileSealed);
        }
    }

    [Fact]
    public void LargeFileAdmissionPolicy_classifies_all_four_states_including_Astra_C1_UnsealedOversizedRecovery()
    {
        byte[] accdb = MakeHeader(FileFormat.Ace2007);

        // 1. Standard (<= 524,287 pages, no property, no seal).
        LargeFileAdmissionDecision standard = LargeFileAdmissionPolicy.Evaluate(accdb, LargeFileMode.StandardMaxPages, hasLargeFileProperty: false, D);
        Assert.Equal(LargeFileState.Standard, standard.State);
        Assert.True(standard.AllowsSharedReadWrite);
        Assert.True(standard.AllowsReadOnlyInspection);
        Assert.False(standard.AllowsExclusiveRecoveryAndSeal);
        Assert.Equal(LargeFileMode.StandardMaxPages, standard.EffectiveMaxPages);

        // 2. LargeCapable (<= 524,287 pages, CalcDbLargeFile=True, no seal).
        LargeFileAdmissionDecision capable = LargeFileAdmissionPolicy.Evaluate(accdb, LargeFileMode.StandardMaxPages, hasLargeFileProperty: true, D);
        Assert.Equal(LargeFileState.LargeCapable, capable.State);
        Assert.True(capable.AllowsSharedReadWrite);
        Assert.True(capable.AllowsReadOnlyInspection);
        Assert.True(capable.AllowsExclusiveRecoveryAndSeal);
        Assert.Equal(LargeFileMode.StandardMaxPages, capable.EffectiveMaxPages);

        // 3. Astra C1: UnsealedOversizedRecovery (extent > 524,287 pages, 0x80 CLEAR) — NEVER admitted as shared RW!
        LargeFileAdmissionDecision oversizedWithProp = LargeFileAdmissionPolicy.Evaluate(accdb, LargeFileMode.StandardMaxPages + 1UL, hasLargeFileProperty: true, D);
        Assert.Equal(LargeFileState.UnsealedOversizedRecovery, oversizedWithProp.State);
        Assert.False(oversizedWithProp.AllowsSharedReadWrite);
        Assert.True(oversizedWithProp.AllowsReadOnlyInspection);
        Assert.True(oversizedWithProp.AllowsExclusiveRecoveryAndSeal);
        Assert.False(oversizedWithProp.MissingLargeFileProperty);
        Assert.Contains("LFM-OVER2G", oversizedWithProp.FailureDetail!, StringComparison.Ordinal);

        LargeFileAdmissionDecision oversizedWithoutProp = LargeFileAdmissionPolicy.Evaluate(accdb, LargeFileMode.StandardMaxPages + 100UL, hasLargeFileProperty: false, D);
        Assert.Equal(LargeFileState.UnsealedOversizedRecovery, oversizedWithoutProp.State);
        Assert.False(oversizedWithoutProp.AllowsSharedReadWrite);
        Assert.True(oversizedWithoutProp.AllowsReadOnlyInspection);
        Assert.True(oversizedWithoutProp.AllowsExclusiveRecoveryAndSeal);
        Assert.True(oversizedWithoutProp.MissingLargeFileProperty);

        // 4. LargeActive (0x80 SET, up to 16,777,216 pages = 64 GiB).
        Assert.True(DatabaseHeader.TrySetLargeFileSeal(accdb, D, out _));
        LargeFileAdmissionDecision active = LargeFileAdmissionPolicy.Evaluate(accdb, LargeFileMode.LargeFileMaxPages, hasLargeFileProperty: true, D);
        Assert.Equal(LargeFileState.LargeActive, active.State);
        Assert.True(active.AllowsSharedReadWrite);
        Assert.True(active.AllowsReadOnlyInspection);
        Assert.Equal(LargeFileMode.LargeFileMaxPages, active.EffectiveMaxPages);
        Assert.False(active.MissingLargeFileProperty);

        // Sealed LargeActive with missing property still opens LargeActive, flagging MissingLargeFileProperty.
        LargeFileAdmissionDecision orphanActive = LargeFileAdmissionPolicy.Evaluate(accdb, 600_000UL, hasLargeFileProperty: false, D);
        Assert.Equal(LargeFileState.LargeActive, orphanActive.State);
        Assert.True(orphanActive.AllowsSharedReadWrite);
        Assert.True(orphanActive.MissingLargeFileProperty);

        // Beyond 64 GiB (16,777,217 pages) is refused cleanly.
        LargeFileAdmissionDecision over64G = LargeFileAdmissionPolicy.Evaluate(accdb, LargeFileMode.LargeFileMaxPages + 1UL, hasLargeFileProperty: true, D);
        Assert.False(over64G.AllowsSharedReadWrite);
        Assert.False(over64G.AllowsReadOnlyInspection);
        Assert.False(over64G.AllowsExclusiveRecoveryAndSeal);

        // Oversized Jet 4 MDB: read-only inspection only, NEVER shared RW, NEVER sealable.
        byte[] mdb = MakeHeader(FileFormat.Jet4);
        LargeFileAdmissionDecision oversizedMdb = LargeFileAdmissionPolicy.Evaluate(mdb, LargeFileMode.StandardMaxPages + 1UL, hasLargeFileProperty: false, D);
        Assert.Equal(LargeFileState.UnsealedOversizedRecovery, oversizedMdb.State);
        Assert.False(oversizedMdb.AllowsSharedReadWrite);
        Assert.True(oversizedMdb.AllowsReadOnlyInspection);
        Assert.False(oversizedMdb.AllowsExclusiveRecoveryAndSeal);
    }

    [Fact]
    public void Type01_reference_map_encodes_decodes_up_to_513_pointers_with_64bit_byte_offsets_and_refuses_514()
    {
        Assert.Equal(513, MapDeclaration.MaxReferencePointers(D));
        Assert.Equal(32_736L, MapDeclaration.PerBitmapCapacity(D));

        // Build a full 513-pointer Type 0x01 declaration (2,053 bytes) spanning 0..64 GiB.
        uint[] ptrs = new uint[LargeFileMode.MaxReferenceMapPointers];
        ptrs[0] = 44u;
        ptrs[16] = 523_776u; // 2 GiB boundary block
        ptrs[256] = 8_388_608u; // 32 GiB sign-bit boundary (0x0080_0000)
        ptrs[512] = 16_760_832u; // 64 GiB final block

        byte[] encoded = MapDeclaration.EncodeReference(ptrs, D);
        Assert.Equal(2053, encoded.Length);
        Assert.Equal(0x01, encoded[0]);

        MapDeclaration? decoded = MapDeclaration.Decode(encoded, D, out string? failure);
        Assert.Null(failure);
        Assert.NotNull(decoded);
        Assert.False(decoded!.IsInline);
        Assert.Equal(513, decoded.BitmapPages.Count);
        Assert.Equal(44u, decoded.BitmapPages[0]);
        Assert.Equal(523_776u, decoded.BitmapPages[16]);
        Assert.Equal(8_388_608u, decoded.BitmapPages[256]);
        Assert.Equal(16_760_832u, decoded.BitmapPages[512]);

        // Verify 64-bit AbsoluteByte math well past int.MaxValue (2 GiB, 32 GiB, 64 GiB - 1).
        var loc2G = decoded.ReferenceLocation(524_288u, D);
        Assert.NotNull(loc2G);
        Assert.Equal(523_776u, loc2G!.Value.BitmapPage);
        Assert.Equal(((long)523_776 * D.PageSize) + D.Map.BitmapPageBodyOffset + ((524_288L - 523_776L) / 8L), loc2G.Value.AbsoluteByte);

        var loc32G = decoded.ReferenceLocation(8_388_608u, D);
        Assert.NotNull(loc32G);
        Assert.Equal(8_388_608u, loc32G!.Value.BitmapPage);
        Assert.Equal(((long)8_388_608 * D.PageSize) + D.Map.BitmapPageBodyOffset + ((8_388_608L - (256L * 32_736L)) / 8L), loc32G.Value.AbsoluteByte);
        Assert.True(loc32G.Value.AbsoluteByte > int.MaxValue);

        var loc64GMax = decoded.ReferenceLocation(LargeFileMode.LargeFileMaxPageNumber, D);
        Assert.NotNull(loc64GMax);
        Assert.Equal(16_760_832u, loc64GMax!.Value.BitmapPage);
        Assert.Equal(((long)16_760_832 * D.PageSize) + D.Map.BitmapPageBodyOffset + ((16_777_215L - 16_760_832L) / 8L), loc64GMax.Value.AbsoluteByte);
        Assert.True(loc64GMax.Value.AbsoluteByte > int.MaxValue);

        // 514 pointers exceed the 64 GiB ceiling and are refused on both encode and decode.
        uint[] tooMany = new uint[LargeFileMode.MaxReferenceMapPointers + 1];
        Assert.Throws<ArgumentOutOfRangeException>(() => MapDeclaration.EncodeReference(tooMany, D));

        byte[] raw514 = new byte[1 + (tooMany.Length * 4)];
        raw514[0] = 0x01;
        Assert.Null(MapDeclaration.Decode(raw514, D, out string? decodeRefusal));
        Assert.Contains("514", decodeRefusal!, StringComparison.Ordinal);
    }

    [Fact]
    public void RowLocator_and_TableDefUpdater_enforce_24bit_page_and_signed_32bit_row_ceilings()
    {
        // 24-bit RowLocator ceiling (0x00FF_FFFF succeeds, 0x0100_0000 throws).
        Span<byte> buf = stackalloc byte[4];
        var maxLoc = new RowLocator(LargeFileMode.LargeFileMaxPageNumber, 0xFE);
        maxLoc.Encode(buf);
        Assert.Equal(maxLoc, RowLocator.Decode(buf));
        Assert.Equal(0xFFFFFFFEu, maxLoc.ToWord());

        var overLoc = new RowLocator(LargeFileMode.LargeFileMaxPages, 0);
        Assert.Throws<InvalidOperationException>(() => overLoc.ToWord());
        Assert.Throws<InvalidOperationException>(() =>
        {
            Span<byte> b = stackalloc byte[4];
            overLoc.Encode(b);
        });

        // D-LARGE-6: TableDef RowCount refuses crossing int.MaxValue, while UniqueEntryCount (w1) clamps at int.MaxValue.
        byte[] tdefPage = new byte[D.PageSize];
        var spec = new TableDefSpec(
            TableType: 0x4E,
            RowCount: int.MaxValue,
            AutoNumber: 0,
            MaxColumns: 1,
            VariableColumns: 0,
            OwnedMap: new RowLocator(43, 0),
            FreeMap: new RowLocator(43, 1),
            Columns: [new ColumnSpec("ID", NativeTypes.Long, 0, 0, 0, 0, 0x01, 0, 0, 4)],
            PhysicalIndexes: [new PhysicalIndexSpec([new IndexColumn(0, true, 0x01)], new RowLocator(43, 2), 44, 0x01, EntryCount: 0, UniqueEntryCount: int.MaxValue)],
            LogicalIndexes: [new LogicalIndexSpec("PK", 0, 0, 0x01)],
            LvalColumnMaps: []);
        TableDefEncoder.Encode(tdefPage, spec, D);

        Assert.False(TableDefUpdater.TryUpdateCounts(tdefPage, +1, null, [], D, out string? rowCapFail));
        Assert.Contains("2147483647", rowCapFail!, StringComparison.Ordinal);

        // Zero row delta with UniqueEntryCount increment clamps w1 at int.MaxValue instead of wrapping negative.
        Assert.True(TableDefUpdater.TryUpdateCounts(tdefPage, 0, null, [0], D, out string? w1Fail), w1Fail);
        Assert.True(TableDefUpdater.TryReadUniqueEntryCount(tdefPage, 0, D, out uint w1));
        Assert.Equal((uint)int.MaxValue, w1);
    }

    [Fact]
    public void TableDefUsageMapLocator_handles_straddling_multi_page_TableDef_locator_patch()
    {
        // Build a 2-page TableDef where a trailing LVAL column map locator straddles the page 0 -> page 1 boundary
        // (logical offsets 4094..4097: bytes 4094..4095 on page 42, bytes 4096..4097 -> page 46 offsets 8..9).
        List<ColumnSpec> cols = [];
        for (int i = 0; i < 62; i++)
        {
            cols.Add(new ColumnSpec($"ColumnNameLong_{i:D3}", NativeTypes.Long, (ushort)i, 0, (ushort)i, 0, 0x01, 0, (ushort)(i * 4), 4));
        }
        // Adjust first column name length so the LVAL FreeMap locator lands straddling logical offset 4096.
        var lvalMap = new LvalColumnMapSpec(62, new RowLocator(43, 2), new RowLocator(43, 3));
        cols.Add(new ColumnSpec("MemoCol", NativeTypes.Memo, 62, 0, 62, 0x00000409, 0x02, 0x01, 0, 0));

        TableDefSpec BuildSpec(string padName)
        {
            List<ColumnSpec> list = [.. cols];
            list[0] = list[0] with { Name = padName };
            return new TableDefSpec(
                TableType: 0x4E,
                RowCount: 0,
                AutoNumber: 0,
                MaxColumns: (ushort)list.Count,
                VariableColumns: 1,
                OwnedMap: new RowLocator(43, 0),
                FreeMap: new RowLocator(43, 1),
                Columns: list,
                PhysicalIndexes: [],
                LogicalIndexes: [],
                LvalColumnMaps: [lvalMap]);
        }

        // Compute exact padding so LVAL FreeMap starts at logical offset 4094 (straddling 4096 across pages 42 and 46).
        TableDefSpec probeSpec = BuildSpec("A");
        int probeLen = TableDefEncoder.EncodedLength(probeSpec, D);
        // LVAL record is 10 bytes + 2-byte FF FF terminator at the end; FreeMap is at (totalLength - 2 - 4) = totalLength - 6.
        int currentFreeMapOffset = probeLen - 6;
        int targetFreeMapOffset = 4094;
        int deltaChars = (targetFreeMapOffset - currentFreeMapOffset) / 2;
        Assert.True(deltaChars > 0 && deltaChars < 60, $"Unexpected deltaChars={deltaChars} from probeLen={probeLen}");
        TableDefSpec straddleSpec = BuildSpec(new string('A', 1 + deltaChars));
        Assert.Equal(4100, TableDefEncoder.EncodedLength(straddleSpec, D));

        byte[] p42 = new byte[D.PageSize];
        byte[] p46 = new byte[D.PageSize];
        TableDefEncoder.EncodePages([p42, p46], [42u, 46u], straddleSpec, D);

        TableDefSegmentView? view = TableDefSegmentView.Open(
            42u,
            p => p == 42u ? p42 : p == 46u ? p46 : null,
            D,
            maxPages: 16,
            out string? openFail);
        Assert.Null(openFail);
        Assert.NotNull(view);

        Assert.True(TableDefUsageMapLocator.TryFindLocatorOffset(view!, lvalMap.FreeMap, D, out long offset, out string? findFail), findFail);
        Assert.Equal(4094L, offset);

        var relocated = new RowLocator(0x0080_1234u, 0);
        Assert.True(TableDefUsageMapLocator.TryBuildLocatorPatches(view!, offset, relocated, out var patches, out string? patchFail), patchFail);
        Assert.Equal(2, patches.Count);
        Assert.Equal(42u, patches[0].Page);
        Assert.Equal(4094, patches[0].PageOffset);
        Assert.Equal(2, patches[0].Bytes.Length);
        Assert.Equal(46u, patches[1].Page);
        Assert.Equal(8, patches[1].PageOffset);
        Assert.Equal(2, patches[1].Bytes.Length);

        // Apply patches and confirm TableDefDecoder decodes the exact relocated 24-bit locator.
        patches[0].Bytes.CopyTo(p42.AsSpan(patches[0].PageOffset));
        patches[1].Bytes.CopyTo(p46.AsSpan(patches[1].PageOffset));
        TableDefSegmentView? updatedView = TableDefSegmentView.Open(42u, p => p == 42u ? p42 : p == 46u ? p46 : null, D, 16, out _);
        TableDefinition? decoded = TableDefDecoder.Decode(updatedView!, 42u, D, out string? decodeFail);
        Assert.Null(decodeFail);
        Assert.Equal(relocated, decoded!.LongValueMaps[0].FreeMap);
    }
}
