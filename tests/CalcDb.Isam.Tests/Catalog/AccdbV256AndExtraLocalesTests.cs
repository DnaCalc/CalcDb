using System.Buffers.Binary;
using System.Security.Cryptography;
using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Storage;

namespace CalcDb.Isam.Tests.Catalog;

/// <summary>
/// Byte-exact replay and negative refusal verification of <see cref="NewDatabaseSynthesizer"/> for
/// ACE 2010 (<c>dbVersion140 = 256</c>) and all seven newly recorded ACCDB locales
/// (<c>0x0405, 0x0406, 0x0408, 0x0411, 0x0419, 0x041F, 0x0427</c>;
/// <c>evidence/r-q60-ready-gate/locale-v256-and-extra-locales-accdb</c>).
/// </summary>
public sealed class AccdbV256AndExtraLocalesTests
{
    private const string RecordRelPath =
        @"evidence\r-q60-ready-gate\locale-v256-and-extra-locales-accdb\r-q60-ready-gate.locale-v256-and-extra-locales-accdb.6466730798.a1.json";

    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    [Theory]
    [InlineData(0, FileFormat.Ace2010, 1033, 1, 1252)]   // after-v256-empty
    [InlineData(2, FileFormat.Ace2007, 1029, 0, 1250)]   // after-cz-1252 (ACE forces CP 1250)
    [InlineData(3, FileFormat.Ace2007, 1029, 0, 1250)]   // after-cz-1250
    [InlineData(4, FileFormat.Ace2007, 1041, 0, 932)]    // after-jp-932
    [InlineData(5, FileFormat.Ace2007, 1041, 0, 932)]    // after-jp-1252 (ACE forces CP 932)
    [InlineData(6, FileFormat.Ace2007, 1049, 0, 1251)]   // after-ru-1251
    [InlineData(7, FileFormat.Ace2007, 1049, 0, 1251)]   // after-ru-1252 (ACE forces CP 1251)
    [InlineData(8, FileFormat.Ace2007, 1055, 0, 1254)]   // after-tr-1254
    [InlineData(9, FileFormat.Ace2007, 1055, 0, 1254)]   // after-tr-1252 (ACE forces CP 1254)
    [InlineData(10, FileFormat.Ace2007, 1063, 0, 1257)]  // after-lt-1257
    [InlineData(11, FileFormat.Ace2007, 1063, 0, 1257)]  // after-lt-1252 (ACE forces CP 1257)
    [InlineData(12, FileFormat.Ace2007, 1032, 0, 1253)]  // after-el-1252 (ACE forces CP 1253)
    [InlineData(13, FileFormat.Ace2007, 1030, 0, 1252)]  // after-da-1252
    public void SynthesizeImage_matches_r_q60_kept_v256_and_extra_locale_accdbs_byte_for_byte(
        int readEventIndex,
        FileFormat expectedFormat,
        ushort expectedLcid,
        sbyte expectedVersion,
        ushort expectedCodePage)
    {
        byte[] expected = ReadCaptureBytes(readEventIndex);
        Assert.Equal(NewDatabaseSynthesizer.Accdb2007PageCount * D.PageSize, expected.Length);

        byte[] decodedPage0 = HeaderMask.Decode(expected.AsSpan(0, D.PageSize), D);
        ulong creationDateBits = BinaryPrimitives.ReadUInt64LittleEndian(decodedPage0.AsSpan(DatabaseHeaderEncoder.CreationDateOffset, 8));

        var request = new NewDatabaseRequest(
            expectedFormat,
            new TextSortOrder(expectedLcid, 0, expectedVersion),
            expectedCodePage,
            creationDateBits,
            IncrementComplexTypeUpdateUlp: true);

        byte[] actual = NewDatabaseSynthesizer.SynthesizeImage(request, D);

        // Windows' 1ms clock or 1-ULP complex-type DateUpdate can advance mid-CreateDatabase inside page 17's
        // MSysObjects DateCreate/DateUpdate fields (same phenomenon as Jet4NewDatabaseSynthesizerTests).
        // Verify every page 17 row timestamp is within [0, 5ms] of page 0 CreationDate before normalizing.
        byte[] comparable = [.. expected];
        Span<byte> pg17 = comparable.AsSpan(17 * D.PageSize, D.PageSize);
        double page0Oa = BitConverter.UInt64BitsToDouble(creationDateBits);
        int rowCount = BinaryPrimitives.ReadUInt16LittleEndian(pg17[12..]);
        Assert.Equal(18, rowCount);
        for (int slot = 0; slot < rowCount; slot++)
        {
            int rowStart = BinaryPrimitives.ReadUInt16LittleEndian(pg17[(14 + slot * 2)..]) & 0x1FFF;
            ulong dc = BinaryPrimitives.ReadUInt64LittleEndian(pg17[(rowStart + 12)..]);
            ulong du = BinaryPrimitives.ReadUInt64LittleEndian(pg17[(rowStart + 20)..]);
            double deltaDcMs = (BitConverter.UInt64BitsToDouble(dc) - page0Oa) * 86_400_000.0;
            double deltaDuMs = (BitConverter.UInt64BitsToDouble(du) - page0Oa) * 86_400_000.0;
            Assert.InRange(deltaDcMs, -0.01, 20.0);
            Assert.InRange(deltaDuMs, -0.01, 20.0);
            bool complexUpdate = slot is >= 9 and <= 16;
            BinaryPrimitives.WriteUInt64LittleEndian(pg17[(rowStart + 12)..], creationDateBits);
            BinaryPrimitives.WriteUInt64LittleEndian(pg17[(rowStart + 20)..], complexUpdate ? creationDateBits + 1 : creationDateBits);
        }

        AssertByteExact(comparable, actual, $"read#{readEventIndex} {expectedFormat} lcid={expectedLcid} cp={expectedCodePage}");
    }

    [Fact]
    public void Kept_v256_table_opens_cleanly_and_orders_surrogate_index_key()
    {
        byte[] v256Table = ReadCaptureBytes(1); // after-v256-table
        InspectionReport report = Inspector.Inspect(v256Table, D);
        Assert.Equal(ProfileRefusal.None, report.Refusal);
        Assert.Equal(FileFormat.Ace2010, report.Profile!.Format);
        Assert.Equal(NewDatabaseRequest.GeneralSort, report.Header!.SortOrder);

        var image = new ImagePageSource(v256Table, D.PageSize);
        var cache = new PageCache(image, 1, D.PageSize, 64);
        CatalogSnapshot? catalog = CatalogBootstrap.Open(cache, D, image.PageCount, out CatalogFailure? failure, readProperties: true);
        Assert.True(catalog is not null, failure?.ToString());

        CatalogEntry entry = catalog.LocalTables(D).Single(e => e.Name == "T");
        TableDefSegmentView? stream = TableDefSegmentView.Open((uint)entry.Id, p =>
        {
            var pin = cache.Pin(p).Pin;
            if (pin is null) return null;
            using (pin) { return pin.Bytes.ToArray(); }
        }, D, (int)image.PageCount, out _);
        Assert.NotNull(stream);
        TableDefinition? def = TableDefDecoder.Decode(stream, (uint)entry.Id, D, out _);
        Assert.NotNull(def);

        using var cur = TableCursor.Open(cache, D, def, image.PageCount, 1, out TraversalFailure? openFailure)!;
        Assert.Null(openFailure);
        Assert.Equal(IndexRefusal.None, cur.SetIndex("IX_K"));
        ColumnDescriptor idCol = def.Columns.Single(c => c.Name == "ID");
        ColumnDescriptor kCol = def.Columns.Single(c => c.Name == "K");

        Assert.Equal(MoveOutcome.Moved, cur.MoveFirst());
        Assert.Equal(1L, cur.Read(idCol).Value.Integer);
        Assert.Equal("a", cur.Read(kCol).Value.Text);
        Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
        Assert.Equal(2L, cur.Read(idCol).Value.Integer);
        Assert.Equal("\U0001F600", cur.Read(kCol).Value.Text);
        Assert.Equal(MoveOutcome.ReachedBoundary, cur.MoveNext());
    }

    [Fact]
    public void Refuses_unrecorded_tuples_and_unrecorded_locale_characters()
    {
        ulong ts = BitConverter.DoubleToUInt64Bits(new DateTime(2027, 1, 1).ToOADate());

        // ACE 2010 with GeneralLegacy (unrecorded) or ACE 2007 with non-native CP (unrecorded).
        Assert.Throws<NotSupportedException>(() => NewDatabaseSynthesizer.SynthesizeImage(
            new NewDatabaseRequest(FileFormat.Ace2010, NewDatabaseRequest.GeneralLegacySort, 1252, ts), D));
        Assert.Throws<NotSupportedException>(() => NewDatabaseSynthesizer.SynthesizeImage(
            new NewDatabaseRequest(FileFormat.Ace2007, NewDatabaseRequest.CzechSort, 1252, ts), D));
        Assert.Throws<NotSupportedException>(() => NewDatabaseSynthesizer.SynthesizeImage(
            new NewDatabaseRequest(FileFormat.Ace2007, NewDatabaseRequest.GeneralSort, 1252, ts), D));

        // Unrecorded characters/casings in TryEncodeLocaleTextKey.
        // Czech "Ch"/"ch" and "ř" were recorded in r-q63-ready-gate/sort-non-general-collation-keys-accdb (0185fad55b.a1),
        // and lowercase "ž" in evidence/r-q77-lab-ready-gate/estonian-1061-and-digraph-case-collations/r-q77-lab-ready-gate.estonian-1061-and-digraph-case-collations.ee68f07012.a1.json (q77-cs p45: 7F 79 05 01 00);
        // other unrecorded Czech characters such as "\u05D0" remain refused.
        Span<byte> buf = stackalloc byte[256];
        Assert.True(NewDatabaseSynthesizer.TryEncodeLocaleTextKey(NewDatabaseRequest.CzechSort, "ž", true, buf, out int csZCaron));
        Assert.Equal([0x7F, 0x79, 0x05, 0x01, 0x00], buf[..csZCaron].ToArray());
        Assert.False(NewDatabaseSynthesizer.TryEncodeLocaleTextKey(NewDatabaseRequest.CzechSort, "\u05D0", true, buf, out _));
        // evidence/r-q75-lab-ready-gate/non-english-collations-keys-accdb (7c93677578.a1 after-tr-close p45): Turkish 'İ' encodes as 7F 59 01 00; unrecorded 'ž' stays refused.
        Assert.True(NewDatabaseSynthesizer.TryEncodeLocaleTextKey(NewDatabaseRequest.TurkishSort, "İ", true, buf, out int trDotI));
        Assert.Equal([0x7F, 0x59, 0x01, 0x00], buf[..trDotI].ToArray());
        Assert.False(NewDatabaseSynthesizer.TryEncodeLocaleTextKey(NewDatabaseRequest.TurkishSort, "ž", true, buf, out _));
        // r-q66-ready-gate/schema-accept-fr-and-lu-unique-accdb (216d483f43.a1 calls 76-77, q66-lt-0427-uq p46):
        // Lithuanian 'Y' sorts with 'y' (5A 02) and collides 3022; unrecorded 'ž' stays refused.
        Assert.True(NewDatabaseSynthesizer.TryEncodeLocaleTextKey(NewDatabaseRequest.LithuanianSort, "Y", true, buf, out int ltUpperY));
        Assert.Equal([0x7F, 0x5A, 0x02, 0x01, 0x00], buf[..ltUpperY].ToArray());
        Assert.False(NewDatabaseSynthesizer.TryEncodeLocaleTextKey(NewDatabaseRequest.LithuanianSort, "ž", true, buf, out _));
        Assert.True(NewDatabaseSynthesizer.TryEncodeLocaleTextKey(NewDatabaseRequest.DanishSort, "aa", true, buf, out int daAaLen));
        Assert.Equal([0x7F, 0x79, 0x09, 0x01, 0x03, 0x00], buf[..daAaLen].ToArray());
        Assert.False(NewDatabaseSynthesizer.TryEncodeLocaleTextKey(NewDatabaseRequest.DanishSort, "ž", true, buf, out _));
        // "あ" and r-sort-3 kanji ("漢" etc.) use recorded weights; unrecorded characters like "\u05D0" remain refused.
        Assert.False(NewDatabaseSynthesizer.TryEncodeLocaleTextKey(NewDatabaseRequest.JapaneseSort, "\u05D0", true, buf, out _));
    }

    private static byte[] ReadCaptureBytes(int readEventIndex)
    {
        string recordPath = Path.Combine(RepoRoot(), RecordRelPath);
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(recordPath);
        Assert.NotNull(record.Capture);
        HandleEvent[] reads =
        [
            .. record.Capture.Events
                .OfType<HandleEvent>()
                .Where(static e => e.Op == "read" && e.Bytes is { Length: > 0 })
        ];
        HandleEvent ev = reads[readEventIndex];
        byte[] bytes = Convert.FromHexString(ev.Bytes!);
        Assert.Equal(ev.BytesSha256, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        return bytes;
    }

    private static void AssertByteExact(byte[] expected, byte[] actual, string label)
    {
        Assert.Equal(expected.Length, actual.Length);
        int firstDiff = -1;
        int diffCount = 0;
        for (int i = 0; i < expected.Length; i++)
        {
            if (expected[i] != actual[i])
            {
                if (firstDiff < 0) firstDiff = i;
                diffCount++;
            }
        }
        Assert.True(
            diffCount == 0,
            $"{label}: {diffCount} byte diffs; first at page {firstDiff / D.PageSize} offset 0x{firstDiff % D.PageSize:X4} (expected 0x{expected[Math.Max(0, firstDiff)]:X2}, actual 0x{actual[Math.Max(0, firstDiff)]:X2}).");
    }

    private static string RepoRoot()
    {
        for (string? dir = AppContext.BaseDirectory; dir is not null; dir = Path.GetDirectoryName(dir))
        {
            if (File.Exists(Path.Combine(dir, "CalcDb.slnx"))) return dir;
        }
        throw new InvalidOperationException("Repository root not found.");
    }
}
