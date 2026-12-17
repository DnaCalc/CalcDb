using CalcDb.Format;

namespace CalcDb.Format.Tests;

/// <summary>
/// Wave 121 format regression tests covering:
/// <list type="bullet">
///   <item>Case-insensitive <see cref="PropertyBlob.Map"/> and <see cref="ScalarCodecs.BindCalculatedResults"/>
///     (<c>ResultType</c> lookup) (<c>BUG-CRB-107</c>).</item>
///   <item><see cref="DatabaseHeaderEncoder.DeriveSidKeystream(ReadOnlySpan{byte}, Span{byte}, bool)"/> and
///     <see cref="DatabaseHeaderEncoder.DeriveSidKeystreamFromStoredPage0"/> restoring the empty-password
///     creation-day mask on ACCDB Agile-encrypted files
///     (<c>evidence/r-q64-ready-gate/database-newpassword-and-encryption-accdb-mdb</c>).</item>
/// </list>
/// </summary>
public sealed class Wave121FormatPropBlobAndSystemTablesTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly TextSortOrder GeneralSort = new(1033, 0, 1);
    private static readonly TextSortOrder GeneralLegacySort = new(1033, 0, 0);

    [Fact]
    public void PropertyBlob_Map_matches_column_and_index_names_case_insensitively()
    {
        byte[] encoded = PropertyBlob.Encode(
        [
            new PropertyMap(PropertySectionKind.ColumnValues, "AmountTotal", [new StoredProperty("ResultType", 0x01, NativeTypes.Byte, [NativeTypes.Long])]),
            new PropertyMap(PropertySectionKind.IndexValues, "PK_Orders", [new StoredProperty("Primary", 0x01, NativeTypes.Boolean, [0x01])]),
        ]);

        PropertyBlob? blob = PropertyBlob.Read(encoded, out string? failure);
        Assert.True(blob is not null, failure);

        Assert.NotNull(blob.Map(PropertySectionKind.ColumnValues, "AmountTotal"));
        Assert.NotNull(blob.Map(PropertySectionKind.ColumnValues, "amounttotal"));
        Assert.NotNull(blob.Map(PropertySectionKind.ColumnValues, "AMOUNTTOTAL"));
        Assert.Null(blob.Map(PropertySectionKind.IndexValues, "amounttotal"));

        Assert.NotNull(blob.Map(PropertySectionKind.IndexValues, "pk_orders"));
        Assert.NotNull(blob.Map(PropertySectionKind.IndexValues, "PK_ORDERS"));
        Assert.Null(blob.Map(PropertySectionKind.ColumnValues, "pk_orders"));
    }

    [Fact]
    public void ScalarCodecs_BindCalculatedResults_matches_column_and_ResultType_case_insensitively()
    {
        var calcCol = new ColumnDescriptor
        {
            Ordinal = 0,
            PhysicalNumber = 0,
            VariableIndex = 0,
            ColumnId = 0,
            TypeCode = NativeTypes.Text,
            Length = 510,
            FixedOffset = 0,
            IsFixed = false,
            Flags = 0x03,
            ExtendedFlags = 0xC0,
            TypeInfo = 0x00000409,
            Name = "CalcCol",
        };
        var table = new TableDefinition
        {
            FirstPage = 42,
            Segments = [new StreamSegment(42, 8, 64, 0)],
            TableType = 0x4E,
            RowCount = 0,
            AutoNumber = 0,
            MaxColumns = 1,
            VariableColumns = 1,
            ColumnCount = 1,
            LogicalIndexCount = 0,
            RealIndexCount = 0,
            OwnedMap = new RowLocator(43, 0),
            FreeMap = new RowLocator(43, 1),
            Columns = [calcCol],
        };

        byte[] encoded = PropertyBlob.Encode(
        [
            new PropertyMap(PropertySectionKind.ColumnValues, "calccol", [new StoredProperty("resulttype", 0x01, NativeTypes.Byte, [NativeTypes.Double])]),
        ]);
        PropertyBlob? blob = PropertyBlob.Read(encoded, out string? failure);
        Assert.True(blob is not null, failure);

        TableDefinition bound = ScalarCodecs.BindCalculatedResults(table, blob, D.Payload);
        Assert.Equal(NativeTypes.Double, bound.Columns[0].CalculatedResultType);
    }

    [Fact]
    public void DeriveSidKeystreamFromStoredPage0_restores_agile_empty_password_dayMask()
    {
        byte[] plainPage0 = new byte[D.PageSize];
        byte[] plainKeystream = new byte[2];
        ulong creationBits = BitConverter.DoubleToUInt64Bits(new DateTime(2026, 12, 17, 10, 0, 0, DateTimeKind.Unspecified).ToOADate());
        DatabaseHeaderEncoder.EncodeAccdb2007(plainPage0, GeneralSort, 1252, creationBits, D, plainKeystream);

        byte[] agilePage0 = (byte[])plainPage0.Clone();
        var material = new AgileEncryptionMaterial(
            EncodingKey: [0x5A, 0x3C, 0x71, 0x9E],
            KeyDataSalt: [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16],
            VerifierSalt: [16, 15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1],
            VerifierHashInput: [21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32, 33, 34, 35, 36],
            DocumentKey: Enumerable.Range(1, 32).Select(static i => (byte)i).ToArray());
        _ = DatabaseProtection.ApplyAccdbAgileHeaderProtection(agilePage0, "AgileSecret1!", D, material);

        // Without Agile flag, decoded[0x42..0x6A] contains EncodingKey[0] ^ dayMask so raw DeriveSidKeystream diverges.
        byte[] decodedAgile = HeaderMask.Decode(agilePage0, D);
        byte[] rawAgileKs = new byte[2];
        DatabaseHeaderEncoder.DeriveSidKeystream(decodedAgile, rawAgileKs, accdbAgileEncrypted: false);
        Assert.NotEqual(plainKeystream, rawAgileKs);

        // With Agile flag and via DeriveSidKeystreamFromStoredPage0, the original empty-password SID keystream is recovered.
        byte[] restoredKs = new byte[2];
        DatabaseHeaderEncoder.DeriveSidKeystream(decodedAgile, restoredKs, accdbAgileEncrypted: true);
        Assert.Equal(plainKeystream, restoredKs);

        byte[] fromStoredKs = new byte[2];
        DatabaseHeaderEncoder.DeriveSidKeystreamFromStoredPage0(agilePage0, D, fromStoredKs);
        Assert.Equal(plainKeystream, fromStoredKs);
    }

    [Fact]
    public void DeriveSidKeystreamFromStoredPage0_preserves_jet4_password_keystream()
    {
        byte[] jet4Page0 = new byte[D.PageSize];
        byte[] initialKs = new byte[2];
        ulong creationBits = BitConverter.DoubleToUInt64Bits(new DateTime(2026, 12, 17, 10, 0, 0, DateTimeKind.Unspecified).ToOADate());
        DatabaseHeaderEncoder.Encode(jet4Page0, FileFormat.Jet4, GeneralLegacySort, 1252, creationBits, D, initialKs);

        byte[] expectedJet4Ks = new byte[2];
        DatabaseProtection.ApplyJet4HeaderProtection(jet4Page0, "JetPwd99", [], D, expectedJet4Ks);
        Assert.NotEqual(initialKs, expectedJet4Ks);

        byte[] derived = new byte[2];
        DatabaseHeaderEncoder.DeriveSidKeystreamFromStoredPage0(jet4Page0, D, derived);
        Assert.Equal(expectedJet4Ks, derived);
    }
}
