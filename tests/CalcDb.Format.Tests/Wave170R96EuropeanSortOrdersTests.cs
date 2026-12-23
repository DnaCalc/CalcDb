using CalcDb.Evidence;
using CalcDb.Format;
using System.Text;

namespace CalcDb.Format.Tests;

/// <summary>
/// Wave 170 (<c>R-SORT-3</c>, <c>II-05 §5</c>):
/// verifies byte-exact index leaf keys against all 16 kept European/Latin locale ACE 16 databases in
/// <c>evidence/r-q96-ready-gate/r-sort-3-bulk-insert-packing-and-mdb-sort-orders-kept-pages</c> (<c>c313cd5030.a1</c>):
/// German Phonebook (<c>0x00010407</c> ACCDB), German (<c>0x0407</c> MDB), Spanish Modern (<c>0x0C0A</c> ACCDB &amp; MDB),
/// Traditional Spanish (<c>0x040A</c> MDB), Hungarian (<c>0x040E</c> ACCDB &amp; MDB), Czech (<c>0x0405</c> MDB),
/// Danish/Norwegian (<c>0x0406</c> MDB), Swedish/Finnish (<c>0x041D</c> MDB), Icelandic (<c>0x040F</c> MDB),
/// Dutch (<c>0x0413</c> ACCDB &amp; MDB), French (<c>0x040C</c> MDB), and Italian (<c>0x0410</c> ACCDB &amp; MDB).
/// </summary>
public sealed class Wave170R96EuropeanSortOrdersTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    private static readonly string[] DePhoneAccdbRows = ["a", "A", "ä", "Ä", "ae", "o", "ö", "oe", "u", "ü", "ue", "ß", "ss", "b"];
    private static readonly string[] De0407MdbRows = ["a", "ä", "ae", "o", "ö", "oe", "u", "ü", "ue", "ß", "ss"];
    private static readonly string[] EsModAccdbRows = ["ca", "ch", "cz", "d", "la", "ll", "lz", "n", "ñ", "Ñ", "nz", "o"];
    private static readonly string[] EsModMdbRows = ["ca", "ch", "cz", "la", "ll", "lz", "n", "ñ", "o"];
    private static readonly string[] EsTradMdbRows = ["ca", "ch", "cz", "la", "ll", "lz", "n", "ñ", "o"];
    private static readonly string[] HuAccdbRows = ["a", "á", "c", "cs", "cz", "d", "dz", "dzs", "gy", "ly", "ny", "o", "ó", "ö", "ő", "sz", "ty", "u", "ú", "ü", "ű", "zs"];
    private static readonly string[] HuMdbRows = ["c", "cs", "cz", "o", "ó", "ö", "ő", "u", "ü", "ű"];
    private static readonly string[] CsMdbRows = ["c", "č", "ch", "h", "hz", "i", "r", "ř", "s", "š", "z", "ž", "ě", "ů"];
    private static readonly string[] DaMdbRows = ["a", "aa", "æ", "ä", "ø", "ö", "å", "y", "ü", "z"];
    private static readonly string[] SvMdbRows = ["a", "å", "ä", "ö", "ø", "v", "w", "y", "ü", "z"];
    private static readonly string[] IsMdbRows = ["d", "ð", "e", "t", "þ", "æ", "ö", "z"];
    private static readonly string[] NlAccdbRows = ["i", "ij", "ĳ", "ik", "y", "ya", "e", "ë"];
    private static readonly string[] NlMdbRows = ["i", "ij", "ĳ", "ik", "y"];
    private static readonly string[] FrMdbRows = ["cote", "côte", "coté", "côté", "pêche", "péché", "ç", "œ", "oe"];
    private static readonly string[] ItAccdbRows = ["a", "à", "á", "e", "è", "é", "o", "ò", "u", "ù"];
    private static readonly string[] ItMdbRows = ["a", "à", "e", "è", "é"];

    [Theory]
    [InlineData("after-de-phone-accdb", "q96-p3-de-phone-accdb.accdb", "de-phone-accdb")]
    [InlineData("after-de-0407-mdb", "q96-p3-de-0407-mdb.mdb", "de-0407-mdb")]
    [InlineData("after-es-mod-accdb", "q96-p3-es-mod-accdb.accdb", "es-mod-accdb")]
    [InlineData("after-es-mod-mdb", "q96-p3-es-mod-mdb.mdb", "es-mod-mdb")]
    [InlineData("after-es-trad-mdb", "q96-p3-es-trad-mdb.mdb", "es-trad-mdb")]
    [InlineData("after-hu-accdb", "q96-p3-hu-accdb.accdb", "hu-accdb")]
    [InlineData("after-hu-mdb", "q96-p3-hu-mdb.mdb", "hu-mdb")]
    [InlineData("after-cs-mdb", "q96-p3-cs-mdb.mdb", "cs-mdb")]
    [InlineData("after-da-mdb", "q96-p3-da-mdb.mdb", "da-mdb")]
    [InlineData("after-sv-mdb", "q96-p3-sv-mdb.mdb", "sv-mdb")]
    [InlineData("after-is-mdb", "q96-p3-is-mdb.mdb", "is-mdb")]
    [InlineData("after-nl-accdb", "q96-p3-nl-accdb.accdb", "nl-accdb")]
    [InlineData("after-nl-mdb", "q96-p3-nl-mdb.mdb", "nl-mdb")]
    [InlineData("after-fr-mdb", "q96-p3-fr-mdb.mdb", "fr-mdb")]
    [InlineData("after-it-accdb", "q96-p3-it-accdb.accdb", "it-accdb")]
    [InlineData("after-it-mdb", "q96-p3-it-mdb.mdb", "it-mdb")]
    public void All_european_IX_S_keys_match_ace_bytes_exact(string pointName, string fileName, string rowSet)
    {
        string[] rows = rowSet switch
        {
            "de-phone-accdb" => DePhoneAccdbRows,
            "de-0407-mdb" => De0407MdbRows,
            "es-mod-accdb" => EsModAccdbRows,
            "es-mod-mdb" => EsModMdbRows,
            "es-trad-mdb" => EsTradMdbRows,
            "hu-accdb" => HuAccdbRows,
            "hu-mdb" => HuMdbRows,
            "cs-mdb" => CsMdbRows,
            "da-mdb" => DaMdbRows,
            "sv-mdb" => SvMdbRows,
            "is-mdb" => IsMdbRows,
            "nl-accdb" => NlAccdbRows,
            "nl-mdb" => NlMdbRows,
            "fr-mdb" => FrMdbRows,
            "it-accdb" => ItAccdbRows,
            "it-mdb" => ItMdbRows,
            _ => throw new ArgumentOutOfRangeException(nameof(rowSet)),
        };

        string recordPath = Path.Combine(
            RepoRoot(),
            "evidence",
            "r-q96-ready-gate",
            "r-sort-3-bulk-insert-packing-and-mdb-sort-orders-kept-pages",
            "r-q96-ready-gate.r-sort-3-bulk-insert-packing-and-mdb-sort-orders-kept-pages.c313cd5030.a1.json");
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
                diffs.AppendLine($"[{pointName} sort=0x{sortOrder.Identifier:X4}/{sortOrder.Reserved}/{sortOrder.Version}] ID={i + 1} ({text}) REFUSED ACE={Convert.ToHexString(aceKey)}");
                continue;
            }
            byte[] ourKey = keyBuf[..written];
            if (!aceKey.AsSpan().SequenceEqual(ourKey))
            {
                diffs.AppendLine($"[{pointName} sort=0x{sortOrder.Identifier:X4}/{sortOrder.Reserved}/{sortOrder.Version}] ID={i + 1} ({text}) ACE={Convert.ToHexString(aceKey)} OUR={Convert.ToHexString(ourKey)}");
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
            else if (seenPoint && ev is HandleEvent he && he.Op == "read" && he.Bytes is { Length: > 0 }
                && (he.RelativePath?.EndsWith(fileName, StringComparison.OrdinalIgnoreCase) ?? false))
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

    [Fact]
    public void European_sort_orders_refuse_unrecorded_neighbours_cleanly()
    {
        byte[] buf = new byte[128];

        // German Phonebook (0x00010407): unrecorded non-ASCII Ö, Ü, é stay refused; normal German 0x0407/0/0 does not expand ä to ae.
        var dePhone = new TextSortOrder(LocaleTextKeys.GermanId, LocaleTextKeys.GermanPhonebookReserved, 0);
        Assert.True(LocaleTextKeys.IsSupported(dePhone));
        Assert.False(LocaleTextKeys.TryEncode(dePhone, "Ö", ascending: true, buf, out _));
        Assert.False(LocaleTextKeys.TryEncode(dePhone, "é", ascending: true, buf, out _));
        Assert.False(LocaleTextKeys.IsSupported(new TextSortOrder(LocaleTextKeys.GermanId, 2, 0)));

        // Normal German (0x0407/0/0) vs German Phonebook (0x00010407): ä stays single primary 4A + secondary 13 in 0x0407/0/0.
        Assert.True(LocaleTextKeys.TryEncode(new TextSortOrder(LocaleTextKeys.GermanId, 0, 0), "ä", ascending: true, buf, out int deNormalLen));
        Assert.Equal("7F4A011300", Convert.ToHexString(buf.AsSpan(0, deNormalLen)));
        Assert.True(LocaleTextKeys.TryEncode(dePhone, "ä", ascending: true, buf, out int dePhoneLen));
        Assert.Equal("7F4A510100", Convert.ToHexString(buf.AsSpan(0, dePhoneLen)));

        // Spanish Modern (0x0C0A): ch/ll do NOT contract, unrecorded non-ASCII stays refused.
        var esMod = new TextSortOrder(LocaleTextKeys.SpanishModernId, 0, 0);
        Assert.False(LocaleTextKeys.TryEncode(esMod, "é", ascending: true, buf, out _));

        // Italian (0x0410): unrecorded non-ASCII stays refused.
        var it = new TextSortOrder(LocaleTextKeys.ItalianId, 0, 0);
        Assert.False(LocaleTextKeys.TryEncode(it, "î", ascending: true, buf, out _));

        // Icelandic (0x040F): unrecorded non-ASCII stays refused.
        var icelandic = new TextSortOrder(LocaleTextKeys.IcelandicId, 0, 0);
        Assert.False(LocaleTextKeys.TryEncode(icelandic, "ý", ascending: true, buf, out _));

        // Hungarian (0x040E): unrecorded non-ASCII, uppercase/mixed-case digraphs, geminates (ccs/Ccs/ddzs), and overlapping boundaries (dzsz/csz/szs/szS) stay refused.
        var hu = new TextSortOrder(LocaleTextKeys.HungarianId, 0, 0);
        Assert.False(LocaleTextKeys.TryEncode(hu, "é", ascending: true, buf, out _));
        Assert.False(LocaleTextKeys.TryEncode(hu, "CS", ascending: true, buf, out _));
        Assert.False(LocaleTextKeys.TryEncode(hu, "dzS", ascending: true, buf, out _));
        Assert.False(LocaleTextKeys.TryEncode(hu, "tY", ascending: true, buf, out _));
        foreach (string unrecordedHu in new[] { "ccs", "Ccs", "ddz", "ddzs", "Ddzs", "ggy", "lly", "nny", "ssz", "tty", "zzs", "dzsz", "csz", "szs", "szS" })
        {
            Assert.False(LocaleTextKeys.TryEncode(hu, unrecordedHu, ascending: true, buf, out _), $"Hungarian should refuse unrecorded '{unrecordedHu}'");
        }

        // Dutch (0x0413): unrecorded non-ASCII stays refused.
        var nl = new TextSortOrder(LocaleTextKeys.DutchId, 0, 0);
        Assert.False(LocaleTextKeys.TryEncode(nl, "é", ascending: true, buf, out _));
    }
}
