using CalcDb.Evidence;
using CalcDb.Format;
using System.Text;

namespace CalcDb.Format.Tests;

/// <summary>
/// Wave 160 Track 1 (<c>b999</c>, <c>R-SORT-3</c>, <c>SORT-DERIVE</c>, <c>II-05 §5</c>):
/// verifies byte-exact write keys for all 52 kana / prolonged-mark / General (1033/1) / General 97 rows
/// in <c>evidence/r-q90-ready-gate/sort-kana-and-general97-write-keys-accdb-mdb</c> (<c>72f3b3a08e.a1</c>)
/// across ACCDB 128 (<c>p1-128</c>, General Legacy 1033/0), ACCDB 256 (<c>p1-256</c>, General 1033/1),
/// and Jet 4 MDB 64 (<c>p1-64</c>, General Legacy 1033/0).
/// </summary>
public sealed class Wave160R90SortKanaAndGeneral97Tests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    private static readonly (int Id, string K)[] Rows =
    [
        (1, "あー"), (2, "いー"), (3, "うー"), (4, "えー"), (5, "おー"),
        (6, "かー"), (7, "きー"), (8, "くー"), (9, "けー"), (10, "こー"),
        (11, "さー"), (12, "しー"), (13, "すー"), (14, "せー"), (15, "そー"),
        (16, "たー"), (17, "なー"), (18, "にー"), (19, "ぬー"), (20, "ねー"),
        (21, "のー"), (22, "はー"), (23, "まー"), (24, "みー"), (25, "むー"),
        (26, "めー"), (27, "もー"), (28, "やー"), (29, "らー"), (30, "りー"),
        (31, "るー"), (32, "れー"), (33, "ろー"), (34, "わー"), (35, "をー"),
        (36, "んー"), (37, "ヴー"), (38, "ｱｰ"), (39, "ｶｰ"), (40, "ｻｰ"),
        (41, "ー"), (42, "ｰ"), (43, "aéー"), (44, "ーa"), (45, "カéー"),
        (46, "éー"), (47, "Áー"), (48, "Æé"), (49, "Œé"), (50, "ße"),
        (51, "カAー"), (52, "Aカー"),
    ];

    [Theory]
    [InlineData("p1-128", "q90-p4-128.accdb")]
    [InlineData("p1-256", "q90-p4-256.accdb")]
    [InlineData("p1-64", "q90-p4-64.mdb")]
    public void All_52_IX_e_keys_match_ace_bytes_exact(string pointName, string fileName)
    {
        string recordPath = Path.Combine(
            RepoRoot(),
            "evidence",
            "r-q90-ready-gate",
            "sort-kana-and-general97-write-keys-accdb-mdb",
            "r-q90-ready-gate.sort-kana-and-general97-write-keys-accdb-mdb.72f3b3a08e.a1.json");
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(recordPath);
        byte[] image = ReadSnapshotBytes(record, fileName, pointName);

        // Find TableDef T by scanning or reading MSysObjects (table T is created right after CreateDatabase).
        uint tdefPage = FindTablePage(image, "T");
        TableDefSegmentView seg = TableDefSegmentView.Open(tdefPage, p => image.AsMemory((int)(p * D.PageSize), D.PageSize), D, 16, out string? segFail)!;
        Assert.True(seg is not null, segFail);
        TableDefinition tDef = TableDefDecoder.Decode(seg!, tdefPage, D, out string? defFail)!;
        Assert.True(tDef is not null, defFail);

        ColumnDescriptor kCol = tDef.FindColumn("K")!;
        LogicalIndex ixE = tDef.FindIndex("IX_é")!;
        PhysicalIndex physE = tDef.PhysicalOf(ixE)!;

        // Collect all leaf entries across peer leaves.
        var aceKeysBySlot = new Dictionary<int, byte[]>();
        var aceOrderSlots = new List<int>();
        uint leafPage = physE.RootPage;
        while (leafPage != 0)
        {
            IndexPage page = IndexPages.Decode(image.AsSpan((int)(leafPage * D.PageSize), D.PageSize), D, out string? lfFail)!;
            Assert.True(page is not null, lfFail);
            Assert.True(page!.IsLeaf);
            for (int i = 0; i < page.Count; i++)
            {
                IndexEntryView entry = page.Entry(i);
                aceKeysBySlot[entry.RowSlot] = entry.Key.ToArray();
                aceOrderSlots.Add(entry.RowSlot);
            }
            leafPage = page.NextPeer;
        }

        Assert.Equal(Rows.Length, aceKeysBySlot.Count);

        FieldKeyCodec? codec = IndexKeys.CodecFor(kCol, out KeyCodecRefusal refusal, ascending: true);
        Assert.Equal(KeyCodecRefusal.None, refusal);
        Assert.NotNull(codec);

        var diffs = new StringBuilder();
        byte[] keyBuf = new byte[512];
        for (int i = 0; i < Rows.Length; i++)
        {
            (int id, string text) = Rows[i];
            byte[] aceKey = aceKeysBySlot[i];
            Assert.True(IndexKeys.TryWriteField(keyBuf, codec!.Value, ascending: true, KeyValue.OfText(text.AsMemory()), out int written));
            byte[] ourKey = keyBuf[..written];
            if (!aceKey.AsSpan().SequenceEqual(ourKey))
            {
                diffs.AppendLine($"[{pointName}] ID={id} ({text}) ACE={Convert.ToHexString(aceKey)} OUR={Convert.ToHexString(ourKey)}");
            }
        }
        Assert.True(diffs.Length == 0, diffs.ToString());
    }

    private static uint FindTablePage(byte[] image, string name)
    {
        for (uint p = 1; p < (uint)(image.Length / D.PageSize); p++)
        {
            if (image[p * D.PageSize] != 0x02)
            {
                continue;
            }
            TableDefSegmentView? seg = TableDefSegmentView.Open(p, pg => image.AsMemory((int)(pg * D.PageSize), D.PageSize), D, 4, out _);
            TableDefinition? td = seg is null ? null : TableDefDecoder.Decode(seg, p, D, out _);
            if (td is not null && td.FindColumn("K") is not null && td.FindIndex("IX_é") is not null)
            {
                return p;
            }
        }
        throw new InvalidOperationException($"TableDef {name} not found");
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
