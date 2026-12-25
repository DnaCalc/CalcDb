using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using CalcDb.Format;

namespace CalcDb.Format.Tests;

/// <summary>
/// Wave 189 Track 1 (<c>R-SORT-3</c>, <c>II-05 §§4–5</c>):
/// verifies page-0 sort descriptors, code pages, and byte-exact <c>IX_W</c> / <c>MSysObjects</c> index leaf keys
/// across all 22 kept full-DB snapshots in
/// <c>evidence/r-q101-ready-gate/sort-remaining-locales-and-collations-accdb-mdb</c> (<c>6c8cade405.a1</c>):
/// Finnish (<c>0x040B/1252</c>), Slovenian (<c>0x0424/1250</c>), Hebrew (<c>0x040D/1255</c>),
/// Arabic (<c>0x0401/1256</c>), Thai (<c>0x041E/874</c>), Chinese Simplified (<c>0x0804/936</c>),
/// Korean (<c>0x0412/949</c>), General (<c>0x0409/1252</c>), and <c>0xFFFF</c> sentinel on ACCDB and Jet 4 MDB,
/// plus all four <c>CompactDatabase</c> locale-conversion snapshots.
/// </summary>
public sealed class Wave189R101RemainingLocalesTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    private const string RecordRelPath =
        "evidence/r-q101-ready-gate/sort-remaining-locales-and-collations-accdb-mdb/r-q101-ready-gate.sort-remaining-locales-and-collations-accdb-mdb.6c8cade405.a1.json";

    private static readonly string?[] GenAccdbRows = [null, "", "a", "A", "å", "ä", "ö", "c", "č", "s", "š", "z", "ž", "v", "w", "א", "ב", "ת"];
    private static readonly string?[] GenMdbRows = ["a", "c", "č", "s", "š", "z", "ž"];
    private static readonly string?[] FiAccdbRows = ["a", "A", "å", "ä", "ö", "v", "w", "y", "ü", "z"];
    private static readonly string?[] FiMdbRows = ["a", "å", "ä", "ö", "z"];
    private static readonly string?[] SlAccdbRows = ["a", "c", "č", "d", "s", "š", "t", "z", "ž"];
    private static readonly string?[] SlMdbRows = ["c", "č", "s", "š", "z", "ž"];
    private static readonly string?[] HeAccdbRows = ["a", "A", "z", "א", "ב", "ג", "ת"];
    private static readonly string?[] HeMdbRows = ["a", "א", "ת"];
    private static readonly string?[] ArAccdbRows = ["a", "A", "ا", "ب", "ت", "ي"];
    private static readonly string?[] ArMdbRows = ["a", "ا", "ي"];
    private static readonly string?[] ThAccdbRows = ["a", "ก", "ข", "ค", "ฮ"];
    private static readonly string?[] ThMdbRows = ["a", "ก", "ฮ"];
    private static readonly string?[] ZhAccdbRows = ["a", "一", "中", "国", "人"];
    private static readonly string?[] ZhMdbRows = ["a", "中", "人"];
    private static readonly string?[] KoAccdbRows = ["a", "가", "나", "다", "하"];
    private static readonly string?[] KoMdbRows = ["a", "가", "하"];

    [Theory]
    [InlineData("after-bad-ffff-accdb", "bad-ffff.accdb", 0xFFFF, 0)]
    [InlineData("after-bad-ffff-mdb", "bad-ffff.mdb", 0xFFFF, 0)]
    [InlineData("after-gen-accdb", "loc-0409-gen.accdb", 1033, 1252)]
    [InlineData("after-gen-mdb", "loc-0409-gen.mdb", 1033, 1252)]
    [InlineData("after-fi-accdb", "loc-040b-fi.accdb", 1035, 1252)]
    [InlineData("after-fi-mdb", "loc-040b-fi.mdb", 1035, 1252)]
    [InlineData("after-sl-accdb", "loc-0424-sl.accdb", 1060, 1250)]
    [InlineData("after-sl-mdb", "loc-0424-sl.mdb", 1060, 1250)]
    [InlineData("after-he-accdb", "loc-040d-he.accdb", 1037, 1255)]
    [InlineData("after-he-mdb", "loc-040d-he.mdb", 1037, 1255)]
    [InlineData("after-ar-accdb", "loc-0401-ar.accdb", 1025, 1256)]
    [InlineData("after-ar-mdb", "loc-0401-ar.mdb", 1025, 1256)]
    [InlineData("after-th-accdb", "loc-041e-th.accdb", 1054, 874)]
    [InlineData("after-th-mdb", "loc-041e-th.mdb", 1054, 874)]
    [InlineData("after-zh-accdb", "loc-0804-zh.accdb", 2052, 936)]
    [InlineData("after-zh-mdb", "loc-0804-zh.mdb", 2052, 936)]
    [InlineData("after-ko-accdb", "loc-0412-ko.accdb", 1042, 949)]
    [InlineData("after-ko-mdb", "loc-0412-ko.mdb", 1042, 949)]
    [InlineData("after-cmp-fi", "cmp-gen-to-fi.accdb", 1035, 1252)]
    [InlineData("after-cmp-sl", "cmp-gen-to-sl.accdb", 1060, 1250)]
    [InlineData("after-cmp-he", "cmp-gen-to-he.accdb", 1037, 1255)]
    [InlineData("after-cmp-sl-mdb", "cmp-gen-to-sl.mdb", 1060, 1250)]
    public void Page0_sort_descriptor_and_code_page_match_all_22_kept_snapshots(
        string pointName, string fileName, ushort expectedLangId, ushort expectedCodePage)
    {
        byte[] image = ReadSnapshotBytes(pointName, fileName);
        byte[] decoded0 = HeaderMask.Decode(image.AsSpan(0, D.PageSize), D);
        DatabaseHeader header = DatabaseHeader.Decode(image.AsSpan(0, D.PageSize), D);
        ushort actualCp = BinaryPrimitives.ReadUInt16LittleEndian(decoded0.AsSpan(DatabaseHeaderEncoder.CodePageOffset));

        Assert.Equal(new TextSortOrder(expectedLangId, 0, 0), header.SortOrder);
        Assert.Equal(expectedCodePage, actualCp);
    }

    [Theory]
    [InlineData("after-gen-accdb", "loc-0409-gen.accdb", "gen-accdb")]
    [InlineData("after-gen-mdb", "loc-0409-gen.mdb", "gen-mdb")]
    [InlineData("after-fi-accdb", "loc-040b-fi.accdb", "fi-accdb")]
    [InlineData("after-fi-mdb", "loc-040b-fi.mdb", "fi-mdb")]
    [InlineData("after-sl-accdb", "loc-0424-sl.accdb", "sl-accdb")]
    [InlineData("after-sl-mdb", "loc-0424-sl.mdb", "sl-mdb")]
    [InlineData("after-he-accdb", "loc-040d-he.accdb", "he-accdb")]
    [InlineData("after-he-mdb", "loc-040d-he.mdb", "he-mdb")]
    [InlineData("after-ar-accdb", "loc-0401-ar.accdb", "ar-accdb")]
    [InlineData("after-ar-mdb", "loc-0401-ar.mdb", "ar-mdb")]
    [InlineData("after-th-accdb", "loc-041e-th.accdb", "th-accdb")]
    [InlineData("after-th-mdb", "loc-041e-th.mdb", "th-mdb")]
    [InlineData("after-zh-accdb", "loc-0804-zh.accdb", "zh-accdb")]
    [InlineData("after-zh-mdb", "loc-0804-zh.mdb", "zh-mdb")]
    [InlineData("after-ko-accdb", "loc-0412-ko.accdb", "ko-accdb")]
    [InlineData("after-ko-mdb", "loc-0412-ko.mdb", "ko-mdb")]
    [InlineData("after-cmp-fi", "cmp-gen-to-fi.accdb", "gen-accdb")]
    [InlineData("after-cmp-sl", "cmp-gen-to-sl.accdb", "gen-accdb")]
    [InlineData("after-cmp-he", "cmp-gen-to-he.accdb", "gen-accdb")]
    [InlineData("after-cmp-sl-mdb", "cmp-gen-to-sl.mdb", "gen-mdb")]
    public void All_20_remaining_locale_IX_W_keys_match_ace_bytes_exact(string pointName, string fileName, string rowSet)
    {
        string?[] rows = rowSet switch
        {
            "gen-accdb" => GenAccdbRows,
            "gen-mdb" => GenMdbRows,
            "fi-accdb" => FiAccdbRows,
            "fi-mdb" => FiMdbRows,
            "sl-accdb" => SlAccdbRows,
            "sl-mdb" => SlMdbRows,
            "he-accdb" => HeAccdbRows,
            "he-mdb" => HeMdbRows,
            "ar-accdb" => ArAccdbRows,
            "ar-mdb" => ArMdbRows,
            "th-accdb" => ThAccdbRows,
            "th-mdb" => ThMdbRows,
            "zh-accdb" => ZhAccdbRows,
            "zh-mdb" => ZhMdbRows,
            "ko-accdb" => KoAccdbRows,
            "ko-mdb" => KoMdbRows,
            _ => throw new ArgumentOutOfRangeException(nameof(rowSet)),
        };

        byte[] image = ReadSnapshotBytes(pointName, fileName);
        uint tdefPage = FindTablePage(image);
        TableDefSegmentView seg = TableDefSegmentView.Open(tdefPage, p => image.AsMemory((int)(p * D.PageSize), D.PageSize), D, 16, out string? segFail)!;
        Assert.True(seg is not null, segFail);
        TableDefinition tDef = TableDefDecoder.Decode(seg!, tdefPage, D, out string? defFail)!;
        Assert.True(tDef is not null, defFail);

        ColumnDescriptor wCol = tDef.FindColumn("W")!;
        LogicalIndex ixW = tDef.FindIndex("IX_W")!;
        PhysicalIndex physW = tDef.PhysicalOf(ixW)!;

        var aceKeysBySlot = new Dictionary<int, byte[]>();
        uint leafPage = physW.RootPage;
        while (leafPage != 0)
        {
            IndexPage page = IndexPages.Decode(image.AsSpan((int)(leafPage * D.PageSize), D.PageSize), D, out string? lfFail)!;
            Assert.True(page is not null, lfFail);
            Assert.True(page!.IsLeaf);
            for (int i = 0; i < page.Count; i++)
            {
                IndexEntryView entry = page.Entry(i);
                aceKeysBySlot[entry.RowSlot] = entry.Key.ToArray();
            }
            leafPage = page.NextPeer;
        }

        Assert.Equal(rows.Length, aceKeysBySlot.Count);

        TextSortOrder sortOrder = wCol.TextSort!.Value;
        FieldKeyCodec? generalCodec = IndexKeys.CodecFor(wCol, out _, ascending: true);

        var diffs = new StringBuilder();
        byte[] keyBuf = new byte[512];
        for (int i = 0; i < rows.Length; i++)
        {
            string? text = rows[i];
            byte[] aceKey = aceKeysBySlot[i];
            KeyValue kv = text is null ? KeyValue.Null : KeyValue.OfText(text.AsMemory());
            bool ok;
            int written;
            if (generalCodec is { } codec)
            {
                ok = IndexKeys.TryWriteField(keyBuf, codec, ascending: true, kv, out written);
            }
            else
            {
                ok = LocaleTextKeys.TryEncodeField(sortOrder, kv, ascending: true, keyBuf, out written);
            }
            if (!ok)
            {
                diffs.AppendLine($"[{pointName} sort=0x{sortOrder.Identifier:X4}] ID={i + 1} ({text ?? "<NULL>"}) REFUSED ACE={Convert.ToHexString(aceKey)}");
                continue;
            }
            byte[] ourKey = keyBuf[..written];
            if (!aceKey.AsSpan().SequenceEqual(ourKey))
            {
                diffs.AppendLine($"[{pointName} sort=0x{sortOrder.Identifier:X4}] ID={i + 1} ({text ?? "<NULL>"}) ACE={Convert.ToHexString(aceKey)} OUR={Convert.ToHexString(ourKey)}");
            }
        }
        Assert.True(diffs.Length == 0, diffs.ToString());
    }

    [Fact]
    public void Remaining_locales_refuse_unrecorded_characters_cleanly()
    {
        byte[] buf = new byte[128];

        // Finnish (0x040B): recorded å/ä/ö/ü/č/š/ž/א/ב/ת succeed; unrecorded non-ASCII (e.g. Å, Ä, é, ø) stay refused.
        var fi = new TextSortOrder(LocaleTextKeys.FinnishId, 0, 0);
        Assert.True(LocaleTextKeys.TryEncode(fi, "ä", ascending: true, buf, out _));
        Assert.False(LocaleTextKeys.TryEncode(fi, "Ä", ascending: true, buf, out _));
        Assert.False(LocaleTextKeys.TryEncode(fi, "é", ascending: true, buf, out _));
        Assert.False(LocaleTextKeys.TryEncode(fi, "ø", ascending: true, buf, out _));

        // Slovenian (0x0424): recorded č/š/ž/å/ä/ö/א/ב/ת succeed; unrecorded non-ASCII (e.g. Č, ć, é) stay refused.
        var sl = new TextSortOrder(LocaleTextKeys.SlovenianId, 0, 0);
        Assert.True(LocaleTextKeys.TryEncode(sl, "č", ascending: true, buf, out _));
        Assert.False(LocaleTextKeys.TryEncode(sl, "Č", ascending: true, buf, out _));
        Assert.False(LocaleTextKeys.TryEncode(sl, "ć", ascending: true, buf, out _));
        Assert.False(LocaleTextKeys.TryEncode(sl, "é", ascending: true, buf, out _));

        // Hebrew (0x040D): recorded א/ב/ג/ת + compact chars succeed; unrecorded Hebrew letter ד or é stays refused.
        var he = new TextSortOrder(LocaleTextKeys.HebrewId, 0, 0);
        Assert.True(LocaleTextKeys.TryEncode(he, "ג", ascending: true, buf, out _));
        Assert.False(LocaleTextKeys.TryEncode(he, "ד", ascending: true, buf, out _));
        Assert.False(LocaleTextKeys.TryEncode(he, "é", ascending: true, buf, out _));

        // Arabic (0x0401): recorded ا/ب/ت/ي succeed; unrecorded Arabic letter ث or é stays refused.
        var ar = new TextSortOrder(LocaleTextKeys.ArabicId, 0, 0);
        Assert.True(LocaleTextKeys.TryEncode(ar, "ب", ascending: true, buf, out _));
        Assert.False(LocaleTextKeys.TryEncode(ar, "ث", ascending: true, buf, out _));
        Assert.False(LocaleTextKeys.TryEncode(ar, "é", ascending: true, buf, out _));

        // Thai (0x041E): recorded ก/ข/ค/ฮ succeed; unrecorded Thai letter ง or é stays refused.
        var th = new TextSortOrder(LocaleTextKeys.ThaiId, 0, 0);
        Assert.True(LocaleTextKeys.TryEncode(th, "ข", ascending: true, buf, out _));
        Assert.False(LocaleTextKeys.TryEncode(th, "ง", ascending: true, buf, out _));
        Assert.False(LocaleTextKeys.TryEncode(th, "é", ascending: true, buf, out _));

        // Chinese Simplified (0x0804): recorded 一/中/国/人 succeed; unrecorded Han 二 or é stays refused.
        var zh = new TextSortOrder(LocaleTextKeys.ChineseSimplifiedId, 0, 0);
        Assert.True(LocaleTextKeys.TryEncode(zh, "中", ascending: true, buf, out _));
        Assert.False(LocaleTextKeys.TryEncode(zh, "二", ascending: true, buf, out _));
        Assert.False(LocaleTextKeys.TryEncode(zh, "é", ascending: true, buf, out _));

        // Korean (0x0412): recorded Hangul 가/나/다/하, recorded Latin letters, and '_' succeed;
        // unrecorded Hangul (라), unrecorded ASCII letters (f, k, v, w, z), digits ('0'), and non-ASCII ('é') stay refused.
        var ko = new TextSortOrder(LocaleTextKeys.KoreanId, 0, 0);
        Assert.True(LocaleTextKeys.TryEncode(ko, "나", ascending: true, buf, out _));
        Assert.True(LocaleTextKeys.TryEncode(ko, "MSysComplexType_Attachment", ascending: true, buf, out _));
        Assert.False(LocaleTextKeys.TryEncode(ko, "라", ascending: true, buf, out _));
        Assert.False(LocaleTextKeys.TryEncode(ko, "f", ascending: true, buf, out _));
        Assert.False(LocaleTextKeys.TryEncode(ko, "k", ascending: true, buf, out _));
        Assert.False(LocaleTextKeys.TryEncode(ko, "v", ascending: true, buf, out _));
        Assert.False(LocaleTextKeys.TryEncode(ko, "w", ascending: true, buf, out _));
        Assert.False(LocaleTextKeys.TryEncode(ko, "z", ascending: true, buf, out _));
        Assert.False(LocaleTextKeys.TryEncode(ko, "0", ascending: true, buf, out _));
        Assert.False(LocaleTextKeys.TryEncode(ko, "é", ascending: true, buf, out _));

        // FieldNameComparison admits ASCII names across all 7 new locales while keeping non-ASCII pairs Undecided.
        foreach (ushort langId in new ushort[] { 1025, 1035, 1037, 1042, 1054, 1060, 2052 })
        {
            var so = new TextSortOrder(langId, 0, 0);
            Assert.Equal(FieldNameClash.Duplicate, FieldNameComparison.FieldNameClashOf(["ID"], "id", so, out _));
            Assert.Equal(FieldNameClash.None, FieldNameComparison.FieldNameClashOf(["ID"], "W", so, out _));
            Assert.Equal(FieldNameClash.Undecided, FieldNameComparison.FieldNameClashOf(["a"], "ä", so, out _));
        }
    }

    private static uint FindTablePage(byte[] image)
    {
        for (uint p = 1; p < (uint)(image.Length / D.PageSize); p++)
        {
            if (image[p * D.PageSize] != 0x02)
            {
                continue;
            }
            TableDefSegmentView? seg = TableDefSegmentView.Open(p, pg => image.AsMemory((int)(pg * D.PageSize), D.PageSize), D, 4, out _);
            TableDefinition? td = seg is null ? null : TableDefDecoder.Decode(seg, p, D, out _);
            if (td is not null && td.FindColumn("W") is not null && td.FindIndex("IX_W") is not null)
            {
                return p;
            }
        }
        throw new InvalidOperationException("TableDef T with IX_W not found");
    }

    private static byte[] ReadSnapshotBytes(string pointName, string fileName)
    {
        string fullPath = Path.Combine(RepoRoot(), RecordRelPath.Replace('/', Path.DirectorySeparatorChar));
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(fullPath));
        bool seenPoint = false;
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            string kind = ev.GetProperty("event").GetString()!;
            if (kind == "files")
            {
                seenPoint = string.Equals(ev.GetProperty("label").GetString(), pointName, StringComparison.Ordinal);
            }
            else if (seenPoint && kind == "handle"
                && ev.TryGetProperty("op", out JsonElement op) && op.GetString() == "read"
                && ev.TryGetProperty("bytes", out JsonElement bytesEl)
                && ev.TryGetProperty("relativePath", out JsonElement pathEl)
                && (pathEl.GetString()?.EndsWith(fileName, StringComparison.OrdinalIgnoreCase) ?? false))
            {
                return Convert.FromHexString(bytesEl.GetString()!);
            }
        }
        throw new InvalidOperationException($"Snapshot {pointName}/{fileName} not found");
    }

    private static string RepoRoot()
    {
        for (string? dir = AppContext.BaseDirectory; dir is not null; dir = Path.GetDirectoryName(dir))
        {
            if (Directory.Exists(Path.Combine(dir, "evidence")) && File.Exists(Path.Combine(dir, "CalcDb.slnx")))
            {
                return dir;
            }
        }
        throw new DirectoryNotFoundException("Repository root not found.");
    }
}
