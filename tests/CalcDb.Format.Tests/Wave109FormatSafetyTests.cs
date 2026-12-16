using System.Buffers.Binary;
using CalcDb.Evidence;

namespace CalcDb.Format.Tests;

/// <summary>
/// Wave 109 Track 2 Format safety tests (II-04 §3, II-05 §§4–5, II-06 §5, R-SORT-3, W-04):
/// long-string positional weights past offset 8,189, <see cref="RowEncoder.TryRewriteAlteredColumn"/> pre-mutation
/// and stackalloc bounds validation, <see cref="DatabaseProtection"/> finite creation-DATE validation, and
/// <see cref="PropertyBlob.Encode"/> ushort overflow guards.
/// </summary>
public sealed class Wave109FormatSafetyTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TextKeys_long_string_positional_offsets_do_not_wrap_modulo_65536(bool generalLegacy)
    {
        SortDescriptor sort = generalLegacy ? SortDescriptors.GeneralLegacy : SortDescriptors.General;

        // Before Wave 109, offset 16384 wrapped (ushort)(0x8007 + 4 * 16384) == 0x8007 == offset 0,
        // causing "-aaaa..." and "aaaa...-" to produce identical keys and compare equal.
        string prefixHyphen = "-" + new string('a', 16384);
        string suffixHyphen = new string('a', 16384) + "-";
        string noHyphen = new string('a', 16384);

        Assert.True(TextOrder.Compare(sort, noHyphen, prefixHyphen) < 0);
        Assert.True(TextOrder.Compare(sort, noHyphen, suffixHyphen) < 0);
        Assert.True(TextOrder.Compare(sort, prefixHyphen, suffixHyphen) < 0);
        Assert.True(TextOrder.Compare(sort, suffixHyphen, prefixHyphen) > 0);

        // Strictly monotonic ordering across the 8189 -> 8190 -> 8191 -> 8192 -> 16384 boundary.
        int[] offsets = [0, 1, 255, 8189, 8190, 8191, 8192, 16384, 20000];
        const int totalA = 20000;
        string[] samples = offsets.Select(o => new string('a', o) + "-" + new string('a', totalA - o)).ToArray();
        for (int i = 0; i < samples.Length - 1; i++)
        {
            Assert.True(
                TextOrder.Compare(sort, samples[i], samples[i + 1]) < 0,
                $"Expected offset {offsets[i]} to sort before offset {offsets[i + 1]}.");
            Assert.True(
                TextOrder.Compare(sort, samples[i + 1], samples[i]) > 0,
                $"Expected offset {offsets[i + 1]} to sort after offset {offsets[i]}.");
        }

        // Verify descending WholeSeekArgument keys strictly reverse ascending order.
        var codec = new FieldKeyCodec(NativeTypes.Text, sort);
        byte[] keyPrefixDesc = new byte[codec.MaxFieldBytesFor(prefixHyphen.Length)];
        byte[] keySuffixDesc = new byte[codec.MaxFieldBytesFor(suffixHyphen.Length)];
        Assert.True(IndexKeys.TryWriteField(keyPrefixDesc, codec, ascending: false, KeyValue.OfText(prefixHyphen.AsMemory()), out int lenP, TextKeyExtent.WholeSeekArgument));
        Assert.True(IndexKeys.TryWriteField(keySuffixDesc, codec, ascending: false, KeyValue.OfText(suffixHyphen.AsMemory()), out int lenS, TextKeyExtent.WholeSeekArgument));
        Assert.True(keyPrefixDesc.AsSpan(0, lenP).SequenceCompareTo(keySuffixDesc.AsSpan(0, lenS)) > 0);

        // Same wide offset with two different unprintables, and 1 vs 2 unprintables past offset 8190.
        string ctrlAt16384 = new string('a', 16384) + "\u0001";
        string twoHyphens = new string('a', 16384) + "-" + new string('a', 10) + "-";
        string oneHyphenSamePrim = new string('a', 16384) + "-" + new string('a', 10);
        Assert.NotEqual(0, TextOrder.Compare(sort, ctrlAt16384, suffixHyphen));
        Assert.True(TextOrder.Compare(sort, oneHyphenSamePrim, twoHyphens) < 0);
    }

    [Fact]
    public void TextKeys_indexed_prefix_bytes_remain_exact_and_locale_long_strings_stay_monotonic()
    {
        // IndexedPrefix keys (<= 255 units) stay on the native 2-byte positional encoding
        // (II-05 §5.2 witness 80 0B 06 03 for U+0001 after 'a'; hyphen '-' weight is 0x82).
        var codec = new FieldKeyCodec(NativeTypes.Text, SortDescriptors.GeneralLegacy);
        byte[] key0 = new byte[codec.MaxFieldBytes];
        byte[] key1 = new byte[codec.MaxFieldBytes];
        Assert.True(IndexKeys.TryWriteField(key0, codec, ascending: true, KeyValue.OfText("\u0001a".AsMemory()), out int len0, TextKeyExtent.IndexedPrefix));
        Assert.True(IndexKeys.TryWriteField(key1, codec, ascending: true, KeyValue.OfText("a\u0001".AsMemory()), out int len1, TextKeyExtent.IndexedPrefix));
        Assert.Equal("7f4a010101018007060300", Convert.ToHexStringLower(key0.AsSpan(0, len0)));
        Assert.Equal("7f4a01010101800b060300", Convert.ToHexStringLower(key1.AsSpan(0, len1)));

        Assert.True(IndexKeys.TryWriteField(key0, codec, ascending: true, KeyValue.OfText("-a".AsMemory()), out len0, TextKeyExtent.IndexedPrefix));
        Assert.True(IndexKeys.TryWriteField(key1, codec, ascending: true, KeyValue.OfText("a-".AsMemory()), out len1, TextKeyExtent.IndexedPrefix));
        Assert.Equal("7f4a010101018007068200", Convert.ToHexStringLower(key0.AsSpan(0, len0)));
        Assert.Equal("7f4a01010101800b068200", Convert.ToHexStringLower(key1.AsSpan(0, len1)));

        // LocaleTextKeys under WholeSeekArgument also uses the non-wrapping wide positional encoding.
        var german = new TextSortOrder(LocaleTextKeys.GermanId, 0, 0);
        string left = "-" + new string('a', 16384);
        string right = new string('a', 16384) + "-";
        byte[] bufA = new byte[LocaleTextKeys.MaxFieldBytesFor(left.Length)];
        byte[] bufB = new byte[LocaleTextKeys.MaxFieldBytesFor(right.Length)];
        Assert.True(LocaleTextKeys.TryEncode(german, left, ascending: true, bufA, out int la, TextKeyExtent.WholeSeekArgument));
        Assert.True(LocaleTextKeys.TryEncode(german, right, ascending: true, bufB, out int lb, TextKeyExtent.WholeSeekArgument));
        Assert.True(bufA.AsSpan(0, la).SequenceCompareTo(bufB.AsSpan(0, lb)) < 0);
    }

    [Fact]
    public void RowEncoder_TryRewriteAlteredColumn_validates_bounds_before_stackalloc_or_mutating_workBuffer()
    {
        TableDefinition oldTable = MakeTable(
            maxColumns: 2,
            variableColumns: 0,
            columns:
            [
                FixedCol("ID", 0, NativeTypes.Long, 4, 0),
                FixedCol("V", 1, NativeTypes.Long, 4, 4),
            ]);
        byte[] oldRow = Convert.FromHexString("0200010000000a00000003");
        byte[] sentinel = new byte[RowEncoder.MaxOrdinaryRowBytes];
        Array.Fill(sentinel, (byte)0xA5);

        // 1. Huge VariableColumns (500_000 > newC) must fail cleanly without stackalloc overflow or touching workBuffer.
        TableDefinition hugeVarTable = MakeTable(
            maxColumns: 3,
            variableColumns: 500_000,
            columns:
            [
                FixedCol("ID", 0, NativeTypes.Long, 4, 0),
                VarCol("V", 2, NativeTypes.Text, 50, 0),
            ]);
        byte[] work1 = (byte[])sentinel.Clone();
        Assert.False(RowEncoder.TryRewriteAlteredColumn(
            oldRow, oldTable, hugeVarTable, hugeVarTable.Columns[1], EncodedField.OfBytes([0x41, 0x00]), D, work1, out int written1, out string? fail1));
        Assert.Equal(0, written1);
        Assert.NotNull(fail1);
        Assert.Equal(sentinel, work1);

        // 2. Oversized variable payload (exceeds MaxOrdinaryRowBytes) must fail before touching workBuffer.
        TableDefinition varTable = MakeTable(
            maxColumns: 3,
            variableColumns: 1,
            columns:
            [
                FixedCol("ID", 0, NativeTypes.Long, 4, 0),
                VarCol("V", 2, NativeTypes.Text, 255, 0),
            ]);
        byte[] work2 = (byte[])sentinel.Clone();
        byte[] tooLargePayload = new byte[RowEncoder.MaxOrdinaryRowBytes];
        Assert.False(RowEncoder.TryRewriteAlteredColumn(
            oldRow, oldTable, varTable, varTable.Columns[1], EncodedField.OfBytes(tooLargePayload), D, work2, out int written2, out string? fail2));
        Assert.Equal(0, written2);
        Assert.NotNull(fail2);
        Assert.Equal(sentinel, work2);

        // 3. Wrong fixed byte width must fail before touching workBuffer.
        TableDefinition fixedDoubleTable = MakeTable(
            maxColumns: 3,
            variableColumns: 0,
            columns:
            [
                FixedCol("ID", 0, NativeTypes.Long, 4, 0),
                FixedCol("V", 2, NativeTypes.Double, 8, 8),
            ]);
        byte[] work3 = (byte[])sentinel.Clone();
        Assert.False(RowEncoder.TryRewriteAlteredColumn(
            oldRow, oldTable, fixedDoubleTable, fixedDoubleTable.Columns[1], EncodedField.OfBytes([1, 2, 3, 4]), D, work3, out int written3, out string? fail3));
        Assert.Equal(0, written3);
        Assert.NotNull(fail3);
        Assert.Equal(sentinel, work3);

        // 4. Out-of-range VariableIndex must fail before touching workBuffer.
        TableDefinition badVarIdxTable = MakeTable(
            maxColumns: 3,
            variableColumns: 1,
            columns:
            [
                FixedCol("ID", 0, NativeTypes.Long, 4, 0),
                VarCol("V", 2, NativeTypes.Text, 50, 2),
            ]);
        byte[] work4 = (byte[])sentinel.Clone();
        Assert.False(RowEncoder.TryRewriteAlteredColumn(
            oldRow, oldTable, badVarIdxTable, badVarIdxTable.Columns[1], EncodedField.OfBytes([0x41, 0x00]), D, work4, out int written4, out string? fail4));
        Assert.Equal(0, written4);
        Assert.NotNull(fail4);
        Assert.Equal(sentinel, work4);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(1e20)]
    [InlineData(-1e20)]
    [InlineData(2147483648.0)]
    [InlineData(-2147483649.0)]
    public void DatabaseProtection_rejects_non_finite_or_out_of_range_creation_date_without_mutating_page0(double badCreationDate)
    {
        // Jet 4 MDB fixture page 0
        byte[] mdb = ArtifactStore.ForRepository(Path.GetDirectoryName(NativeFixtureTests.Evidence())!)
            .ReadAll("99da59149c57559b5658a9a08625236a936808d2be0ead100da977bd3716bdb4");
        byte[] mdbPage0 = mdb[..D.PageSize];
        SetCreationDate(mdbPage0, badCreationDate);
        byte[] mdbBefore = (byte[])mdbPage0.Clone();

        DatabaseProtectionInfo? mdbInfo = DatabaseProtection.Inspect(mdbPage0, D);
        Assert.NotNull(mdbInfo);
        Assert.Equal(DatabaseProtectionKind.UnsupportedProvider, mdbInfo.Kind);
        Assert.Contains("creation DATE", mdbInfo.FailureDetail);

        Assert.Throws<ArgumentException>(() =>
        {
            Span<byte> sid = stackalloc byte[2];
            DatabaseProtection.ApplyJet4HeaderProtection(mdbPage0, "pw", ReadOnlySpan<byte>.Empty, D, sid);
        });
        Assert.Equal(mdbBefore, mdbPage0);

        // ACCDB page 0 (create from MDB page 0 by updating ACE version/magic via an existing ACCDB fixture)
        byte[] accdb = ArtifactStore.ForRepository(Path.GetDirectoryName(NativeFixtureTests.Evidence())!)
            .ReadAll("476bf9ec945ded0309c840bdffcd19ee8d2211039e1674ac4a0b4d5590231587");
        byte[] accdbPage0 = accdb[..D.PageSize];
        SetCreationDate(accdbPage0, badCreationDate);
        byte[] accdbBefore = (byte[])accdbPage0.Clone();

        DatabaseProtectionInfo? accdbInfo = DatabaseProtection.Inspect(accdbPage0, D);
        Assert.NotNull(accdbInfo);
        Assert.Equal(DatabaseProtectionKind.UnsupportedProvider, accdbInfo.Kind);
        Assert.Contains("creation DATE", accdbInfo.FailureDetail);

        Assert.Throws<ArgumentException>(() => DatabaseProtection.ApplyAccdbAgileHeaderProtection(accdbPage0, "pw", D));
        Assert.Equal(accdbBefore, accdbPage0);
    }

    [Fact]
    public void PropertyBlob_Encode_guards_ushort_overflow_on_payload_names_and_dictionary_count()
    {
        // Boundary: 65527-byte payload (ushort.MaxValue - 8) succeeds and round-trips cleanly.
        byte[] maxPayload = new byte[ushort.MaxValue - 8];
        maxPayload[0] = 0x11;
        maxPayload[^1] = 0xEE;
        byte[] encodedMax = PropertyBlob.Encode([new PropertyMap(PropertySectionKind.ObjectValues, "", [new StoredProperty("Big", 0, NativeTypes.Binary, maxPayload)])]);
        PropertyBlob? decodedMax = PropertyBlob.Read(encodedMax, out string? readErr);
        Assert.NotNull(decodedMax);
        Assert.Null(readErr);
        Assert.Equal(maxPayload.Length, decodedMax.ObjectMap!.Properties[0].Payload.Length);

        // Overflow: 65528-byte payload and 65536-byte payload throw ArgumentOutOfRangeException (never wrap modulo 65536).
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PropertyBlob.Encode([new PropertyMap(PropertySectionKind.ObjectValues, "", [new StoredProperty("TooBig", 0, NativeTypes.Binary, new byte[ushort.MaxValue - 7])])]));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PropertyBlob.Encode([new PropertyMap(PropertySectionKind.ObjectValues, "", [new StoredProperty("Wrap64K", 0, NativeTypes.Binary, new byte[65536])])]));

        // Boundary: 32767-char name (65534 UTF-16 bytes) succeeds and round-trips; 32768-char name (65536 bytes) throws.
        string maxName = new('N', ushort.MaxValue / 2);
        byte[] encodedMaxName = PropertyBlob.Encode([maxName], []);
        PropertyBlob? decodedMaxName = PropertyBlob.Read(encodedMaxName, out string? nameReadErr);
        Assert.NotNull(decodedMaxName);
        Assert.Null(nameReadErr);
        Assert.Equal(maxName, decodedMaxName.Names[0]);

        string tooLongName = new('N', (ushort.MaxValue / 2) + 1);
        Assert.Throws<ArgumentOutOfRangeException>(() => PropertyBlob.Encode([tooLongName], []));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PropertyBlob.Encode([new PropertyMap(PropertySectionKind.ColumnValues, tooLongName, [])]));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PropertyBlob.Encode([new PropertyMap(PropertySectionKind.ObjectValues, "", [new StoredProperty(tooLongName, 0, NativeTypes.Boolean, [1])])]));

        // Dictionary ordinal overflow (> 65536 distinct names).
        string[] tooManyNames = Enumerable.Range(0, ushort.MaxValue + 2).Select(i => $"P{i}").ToArray();
        Assert.Throws<ArgumentOutOfRangeException>(() => PropertyBlob.Encode(tooManyNames, []));
    }

    private static void SetCreationDate(Span<byte> storedPage0, double dateValue)
    {
        byte[] decoded = HeaderMask.Decode(storedPage0, D);
        BinaryPrimitives.WriteUInt64LittleEndian(
            decoded.AsSpan(DatabaseHeaderEncoder.CreationDateOffset),
            BitConverter.DoubleToUInt64Bits(dateValue));
        HeaderMask.Encode(decoded, D).CopyTo(storedPage0);
    }

    private static ColumnDescriptor FixedCol(string name, int phys, byte typeCode, int length, int fixedOffset) =>
        new() { Name = name, TypeCode = typeCode, PhysicalNumber = phys, VariableIndex = 0, ColumnId = phys, TypeInfo = 0, Flags = 0x01, ExtendedFlags = 0, FixedOffset = fixedOffset, Length = length, IsFixed = true, Ordinal = phys };

    private static ColumnDescriptor VarCol(string name, int phys, byte typeCode, int length, int varIndex) =>
        new() { Name = name, TypeCode = typeCode, PhysicalNumber = phys, VariableIndex = varIndex, ColumnId = phys, TypeInfo = 0, Flags = 0x00, ExtendedFlags = 0, FixedOffset = 0, Length = length, IsFixed = false, Ordinal = phys };

    private static TableDefinition MakeTable(int maxColumns, int variableColumns, IReadOnlyList<ColumnDescriptor> columns) =>
        new()
        {
            FirstPage = 50,
            Segments = [],
            RowCount = 0,
            AutoNumber = 0,
            TableType = 0x4E,
            MaxColumns = maxColumns,
            VariableColumns = variableColumns,
            ColumnCount = columns.Count,
            LogicalIndexCount = 0,
            RealIndexCount = 0,
            OwnedMap = new RowLocator(0, 0),
            FreeMap = new RowLocator(0, 0),
            Columns = columns,
        };
}
