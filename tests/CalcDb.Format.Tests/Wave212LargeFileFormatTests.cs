using System.Buffers.Binary;
using CalcDb.Format;

namespace CalcDb.Format.Tests;

/// <summary>
/// Wave 212 Track 2 format tests (<c>A-04 §§6.1, 6.7</c>, <c>P10</c>, <c>Wide250</c> 3-page TableDef <c>Inspector</c> regression).
/// </summary>
public sealed class Wave212LargeFileFormatTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly TextSortOrder GeneralLegacySort = new(TextSortOrder.GeneralIdentifier, 0, 0);

    [Fact]
    public void Inspector_Wide250_3page_TableDef_reports_single_table_and_zero_spurious_continuation_findings()
    {
        // Build a 250-column TableDef (ID LONG + C001..C249 TEXT(20), > 8,500 B -> true 3-page TableDef chain).
        // TypeInfo for TEXT carries sort identifier 1033 (0x0409) in low 16 bits.
        var columns = new List<ColumnSpec>(250)
        {
            new("ID", NativeTypes.Long, 0, 0, 0, 0, Flags: 0x01, ExtendedFlags: 0x00, FixedOffset: 0, Length: 4),
        };
        for (int i = 1; i <= 249; i++)
        {
            columns.Add(new ColumnSpec(
                $"C{i:D3}",
                NativeTypes.Text,
                (ushort)i,
                (ushort)(i - 1),
                (ushort)i,
                TypeInfo: TextSortOrder.GeneralIdentifier,
                Flags: 0x02,
                ExtendedFlags: 0x01,
                FixedOffset: 0,
                Length: 40));
        }

        var spec = new TableDefSpec(
            TableType: 0x4E,
            RowCount: 3,
            AutoNumber: 0,
            MaxColumns: 250,
            VariableColumns: 249,
            OwnedMap: new RowLocator(45, 0),
            FreeMap: new RowLocator(45, 1),
            Columns: columns,
            PhysicalIndexes: [],
            LogicalIndexes: [],
            LvalColumnMaps: []);

        int streamLen = TableDefEncoder.EncodedLength(spec, D);
        int neededPages = TableDefEncoder.RequiredPageCount(streamLen, D);
        Assert.Equal(3, neededPages);

        // Minimal valid ACCDB image: page 0 (Ace2016 header), pages 42->43->44 = Wide250 3-page TableDef.
        const int totalPages = 46;
        byte[] image = new byte[totalPages * D.PageSize];
        DatabaseHeaderEncoder.Encode(
            image.AsSpan(0, D.PageSize),
            FileFormat.Ace2016,
            GeneralLegacySort,
            1252,
            0UL,
            D,
            stackalloc byte[2]);

        byte[][] tdefPages = [new byte[D.PageSize], new byte[D.PageSize], new byte[D.PageSize]];
        uint[] tdefPageNums = [42u, 43u, 44u];
        TableDefEncoder.EncodePages(tdefPages, tdefPageNums, spec, D);
        for (int i = 0; i < 3; i++)
        {
            tdefPages[i].CopyTo(image, (int)tdefPageNums[i] * D.PageSize);
        }

        // Verify all 3 pages carry kind=0x02 and link 42 -> 43 -> 44 -> 0.
        Assert.Equal(0x02, image[42 * D.PageSize]);
        Assert.Equal(0x02, image[43 * D.PageSize]);
        Assert.Equal(0x02, image[44 * D.PageSize]);
        Assert.Equal(43u, (uint)D.TableDef.NextPage.Read(image.AsSpan(42 * D.PageSize, D.PageSize)));
        Assert.Equal(44u, (uint)D.TableDef.NextPage.Read(image.AsSpan(43 * D.PageSize, D.PageSize)));
        Assert.Equal(0u, (uint)D.TableDef.NextPage.Read(image.AsSpan(44 * D.PageSize, D.PageSize)));

        InspectionReport report = Inspector.Inspect(image, D);
        Assert.Equal(ProfileRefusal.None, report.Refusal);
        Assert.Empty(report.Problems);
        Assert.Equal(3, report.PageKinds[0x02]);
        // Continuation pages 43 and 44 must NOT be reported as standalone TableDefs.
        TableDefinition single = Assert.Single(report.TableDefs);
        Assert.Equal(42u, single.FirstPage);
        Assert.Equal(250, single.Columns.Count);
        Assert.Equal("ID", single.Columns[0].Name);
        Assert.Equal("C249", single.Columns[249].Name);
    }

    [Fact]
    public void AccdbAgilePageCipher_pooled_AES_roundtrips_pages_across_2G_32G_and_64G_and_disposes_cleanly()
    {
        AgileEncryptionMaterial mat = AgileEncryptionMaterial.CreateRandom();
        using var cipher = new AccdbAgilePageCipher(mat.DocumentKey, mat.EncodingKey, mat.KeyDataSalt);

        ulong[] testPages = [1UL, 524_286UL, 524_287UL, 524_288UL, 0x0080_0000UL, 0x00FF_FFFFUL];
        byte[] plain = new byte[D.PageSize];
        byte[] enc = new byte[D.PageSize];
        byte[] dec = new byte[D.PageSize];

        foreach (ulong pg in testPages)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(plain, pg);
            for (int i = 8; i < plain.Length; i++)
            {
                plain[i] = (byte)((pg + (ulong)i) & 0xFF);
            }

            cipher.Encode(pg, plain, enc);
            Assert.False(plain.AsSpan().SequenceEqual(enc), $"Encrypted page {pg} must differ from plaintext.");

            cipher.Decode(pg, enc, dec);
            Assert.True(plain.AsSpan().SequenceEqual(dec), $"Decrypted page {pg} must match original plaintext.");
        }

        // Verify page 0 passes through untouched and Transforms(0) == false.
        Assert.False(cipher.Transforms(0));
        Assert.True(cipher.Transforms(0x00FF_FFFFUL));
        cipher.Encode(0, plain, enc);
        Assert.True(plain.AsSpan().SequenceEqual(enc));
    }
}
