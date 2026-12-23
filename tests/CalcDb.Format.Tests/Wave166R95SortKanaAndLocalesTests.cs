using CalcDb.Evidence;
using CalcDb.Format;
using System.Text;

namespace CalcDb.Format.Tests;

/// <summary>
/// Wave 166 Track 2 (<c>R-SORT-3</c>, <c>II-05 §5</c>):
/// verifies byte-exact index leaf keys against all 8 kept ACE 16 databases in
/// <c>evidence/r-q95-ready-gate/sort-nonlatin-locales-and-kana-accents-accdb-mdb</c> (<c>a8bbf5906f.a1</c>):
/// General Legacy (128), General (256), Jet 4 MDB (64), Greek (0x0408), Cyrillic (0x0419),
/// Polish (0x0415), Turkish (0x041F), and Japanese (0x0411).
/// </summary>
public sealed class Wave166R95SortKanaAndLocalesTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    private static readonly string[] GenRows =
    [
        "ー", "ｰ", "あ", "あー", "あｰ", "ああ", "い", "いー", "いい", "う",
        "うー", "うう", "か", "かー", "かあ", "がー", "ア", "アー", "アｰ", "アア",
        "イ", "イー", "カ", "カー", "Æé", "aeé", "Ǣ", "ǣ", "Æ", "Œé",
        "oeé", "Œ", "ß", "ss", "SS", "ĳ", "ij", "\u0301", "a\u0301", "á",
        "a", "\u0301a",
    ];

    private static readonly string[] GreekRows =
    [
        "Α", "α", "Ά", "ά", "Β", "β", "Γ", "Δ", "Ε", "έ",
        "Ζ", "Η", "Σ", "σ", "ς", "Ω", "ω", "ώ", "a", "A",
    ];

    private static readonly string[] CyrillicRows =
    [
        "А", "а", "Б", "б", "Е", "е", "Ё", "ё", "Ж", "И",
        "Й", "й", "Ъ", "Ы", "Ь", "Я", "я", "a", "A",
    ];

    private static readonly string[] PolishRows =
    [
        "a", "A", "ą", "Ą", "b", "c", "ć", "Ć", "e", "ę",
        "l", "ł", "Ł", "n", "ń", "o", "ó", "s", "ś", "z",
        "ź", "ż", "Ż",
    ];

    private static readonly string[] TurkishRows =
    [
        "c", "C", "ç", "Ç", "g", "ğ", "Ğ", "h", "ı", "I",
        "i", "İ", "j", "o", "ö", "Ö", "s", "ş", "u", "ü",
    ];

    private static readonly string[] JapaneseRows =
    [
        "ー", "ｰ", "あ", "あー", "ああ", "い", "いー", "う", "うー", "か",
        "かー", "が", "がー", "ア", "アー", "イ", "イー", "カ", "カー", "ｶ",
        "ｶｰ", "a", "A", "亜", "一",
    ];

    [Theory]
    [InlineData("after-gen128", "q95-p2-gen128.accdb", "gen")]
    [InlineData("after-gen256", "q95-p2-gen256.accdb", "gen")]
    [InlineData("after-mdb64", "q95-p2-mdb64.mdb", "gen")]
    [InlineData("after-greek", "q95-p2-greek.accdb", "greek")]
    [InlineData("after-cyrillic", "q95-p2-cyrillic.accdb", "cyrillic")]
    [InlineData("after-polish", "q95-p2-polish.accdb", "polish")]
    [InlineData("after-turkish", "q95-p2-turkish.accdb", "turkish")]
    [InlineData("after-japanese", "q95-p2-japanese.accdb", "japanese")]
    public void All_IX_S_keys_match_ace_bytes_exact(string pointName, string fileName, string rowSet)
    {
        string[] rows = rowSet switch
        {
            "gen" => GenRows,
            "greek" => GreekRows,
            "cyrillic" => CyrillicRows,
            "polish" => PolishRows,
            "turkish" => TurkishRows,
            "japanese" => JapaneseRows,
            _ => throw new ArgumentOutOfRangeException(nameof(rowSet)),
        };

        string recordPath = Path.Combine(
            RepoRoot(),
            "evidence",
            "r-q95-ready-gate",
            "sort-nonlatin-locales-and-kana-accents-accdb-mdb",
            "r-q95-ready-gate.sort-nonlatin-locales-and-kana-accents-accdb-mdb.a8bbf5906f.a1.json");
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(recordPath);
        byte[] image = ReadSnapshotBytes(record, fileName, pointName);

        uint tdefPage = FindTablePage(image);
        TableDefSegmentView seg = TableDefSegmentView.Open(tdefPage, p => image.AsMemory((int)(p * D.PageSize), D.PageSize), D, 16, out string? segFail)!;
        Assert.True(seg is not null, segFail);
        TableDefinition tDef = TableDefDecoder.Decode(seg!, tdefPage, D, out string? defFail)!;
        Assert.True(tDef is not null, defFail);

        ColumnDescriptor sCol = tDef.FindColumn("S")!;
        LogicalIndex ixS = tDef.FindIndex("IX_S")!;
        PhysicalIndex physS = tDef.PhysicalOf(ixS)!;

        var aceKeysBySlot = new Dictionary<int, byte[]>();
        uint leafPage = physS.RootPage;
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

        TextSortOrder sortOrder = sCol.TextSort!.Value;
        FieldKeyCodec? generalCodec = IndexKeys.CodecFor(sCol, out _, ascending: true);

        var diffs = new StringBuilder();
        byte[] keyBuf = new byte[512];
        for (int i = 0; i < rows.Length; i++)
        {
            string text = rows[i];
            byte[] aceKey = aceKeysBySlot[i];
            bool ok;
            int written;
            if (generalCodec is { } codec)
            {
                ok = IndexKeys.TryWriteField(keyBuf, codec, ascending: true, KeyValue.OfText(text.AsMemory()), out written);
            }
            else
            {
                ok = LocaleTextKeys.TryEncode(sortOrder, text, ascending: true, keyBuf, out written);
            }
            if (!ok)
            {
                diffs.AppendLine($"[{pointName}] ID={i + 1} ({text}) REFUSED ACE={Convert.ToHexString(aceKey)}");
                continue;
            }
            byte[] ourKey = keyBuf[..written];
            if (!aceKey.AsSpan().SequenceEqual(ourKey))
            {
                diffs.AppendLine($"[{pointName}] ID={i + 1} ({text}) ACE={Convert.ToHexString(aceKey)} OUR={Convert.ToHexString(ourKey)}");
            }
        }
        Assert.True(diffs.Length == 0, diffs.ToString());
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
            if (td is not null && td.FindColumn("S") is not null && td.FindIndex("IX_S") is not null)
            {
                return p;
            }
        }
        throw new InvalidOperationException("TableDef K with IX_S not found");
    }

    private static byte[] ReadSnapshotBytes(EvidenceRecord record, string fileName, string pointName)
    {
        bool seenPoint = false;
        foreach (CaptureEvent ev in record.Capture!.Events)
        {
            if (ev is FilesEvent fse && string.Equals(fse.Label, pointName, StringComparison.Ordinal))
            {
                seenPoint = true;
            }
            else if (seenPoint && ev is HandleEvent he && he.Op == "read" && he.Bytes is { Length: > 0 } && (he.RelativePath?.EndsWith(fileName, StringComparison.OrdinalIgnoreCase) ?? false))
            {
                return Convert.FromHexString(he.Bytes);
            }
        }
        throw new InvalidOperationException($"Snapshot {pointName}/{fileName} not found");
    }

    private static string RepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir, "evidence")) && File.Exists(Path.Combine(dir, "CalcDb.slnx")))
            {
                return dir;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        throw new DirectoryNotFoundException("Repository root not found.");
    }
}
