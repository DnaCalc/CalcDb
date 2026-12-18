using CalcDb.Evidence;
using CalcDb.Format;

namespace CalcDb.Format.Tests;

/// <summary>
/// Wave 134 Track 1 (<c>BUG-REV-092</c> item 1, <c>R-SORT-3</c>, <c>II-05</c>):
/// verifies ACE 16's mod-256 unsigned byte wrap of stacked combining-mark secondary weights against all 9
/// <c>IX_S</c> leaf page 45 keys in
/// <c>evidence/r-q80-ready-gate/stacked-combining-marks-index-accdb</c> (<c>d744886997.a1</c>).
/// </summary>
public sealed class Wave134R80StackedCombiningMarksTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    [Fact]
    public void Stacked_combining_marks_wrap_secondary_weight_mod_256_matching_all_9_IX_S_p45_keys_in_d744886997()
    {
        string recordPath = Path.Combine(
            RepoRoot(),
            "evidence",
            "r-q80-ready-gate",
            "stacked-combining-marks-index-accdb",
            "r-q80-ready-gate.stacked-combining-marks-index-accdb.d744886997.a1.json");
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(recordPath);
        Assert.NotNull(record.Capture);

        HandleEvent read = record.Capture.Events.OfType<HandleEvent>().Single(static e => e.Op == "read" && e.Bytes is { Length: > 0 });
        byte[] image = Convert.FromHexString(read.Bytes!);

        // Decode TableDef T (page 42) to get the exact TextSortOrder of column S and IX_S leaf page 45.
        TableDefSegmentView seg = TableDefSegmentView.Open(42u, p => image.AsMemory((int)(p * D.PageSize), D.PageSize), D, 16, out string? segFail)!;
        Assert.True(seg is not null, segFail);
        TableDefinition tDef = TableDefDecoder.Decode(seg!, 42u, D, out string? defFail)!;
        Assert.True(tDef is not null, defFail);
        ColumnDescriptor sCol = tDef.FindColumn("S")!;
        LogicalIndex ixS = tDef.FindIndex("IX_S")!;
        PhysicalIndex physS = tDef.PhysicalOf(ixS)!;
        Assert.Equal(45u, physS.RootPage);

        IndexPage leaf = IndexPages.Decode(image.AsSpan(45 * D.PageSize, D.PageSize), D, out string? leafFail)!;
        Assert.True(leaf is not null, leafFail);
        Assert.True(leaf!.IsLeaf);
        Assert.Equal(9, leaf.Count);

        FieldKeyCodec? codec = IndexKeys.CodecFor(sCol, out KeyCodecRefusal refusal, ascending: true);
        Assert.Equal(KeyCodecRefusal.None, refusal);
        Assert.NotNull(codec);

        // The 9 rows inserted into T (ID 1..9), in the exact ACE 16 ORDER BY S, ID order recorded in d744886997.a1:
        //   ID=1 ("e",        0 marks)     -> 7F 51 01 00       (secondary omitted = base 0x02)
        //   ID=6 ("e"+22x301, 22 marks)    -> 7F 51 01 0A 00    (0x02 + 22*0x0C = 0x10A -> 0x0A mod 256!)
        //   ID=2 ("e"+1x301,  1 mark)      -> 7F 51 01 0E 00    (0x02 +  1*0x0C = 0x0E)
        //   ID=7 ("e"+25x301, 25 marks)    -> 7F 51 01 2E 00    (0x02 + 25*0x0C = 0x12E -> 0x2E mod 256!)
        //   ID=3 ("e"+10x301, 10 marks)    -> 7F 51 01 7A 00    (0x02 + 10*0x0C = 0x7A)
        //   ID=4 ("e"+20x301, 20 marks)    -> 7F 51 01 F2 00    (0x02 + 20*0x0C = 0xF2)
        //   ID=5 ("e"+21x301, 21 marks)    -> 7F 51 01 FE 00    (0x02 + 21*0x0C = 0xFE)
        //   ID=9 ("e"+22x301+"a")          -> 7F 51 4A 01 0A 00 (wraps before 21x + "a"!)
        //   ID=8 ("e"+21x301+"a")          -> 7F 51 4A 01 FE 00
        (int Id, int Slot, string Text, string ExpectedHex)[] expectedInOrder =
        [
            (1, 0, "e",                                          "7F510100"),
            (6, 5, "e" + new string('\u0301', 22),               "7F51010A00"),
            (2, 1, "e" + new string('\u0301', 1),                "7F51010E00"),
            (7, 6, "e" + new string('\u0301', 25),               "7F51012E00"),
            (3, 2, "e" + new string('\u0301', 10),               "7F51017A00"),
            (4, 3, "e" + new string('\u0301', 20),               "7F5101F200"),
            (5, 4, "e" + new string('\u0301', 21),               "7F5101FE00"),
            (9, 8, "e" + new string('\u0301', 22) + "a",         "7F514A010A00"),
            (8, 7, "e" + new string('\u0301', 21) + "a",         "7F514A01FE00"),
        ];

        var encodedById = new List<(int Id, byte[] Key)>(expectedInOrder.Length);
        byte[] keyBuf = new byte[512];
        for (int i = 0; i < expectedInOrder.Length; i++)
        {
            (int id, int slot, string text, string expectedHex) = expectedInOrder[i];
            IndexEntryView aceEntry = leaf.Entry(i);
            Assert.Equal(46u, aceEntry.DataPage);
            Assert.Equal((byte)slot, aceEntry.RowSlot);

            byte[] aceKeyBytes = aceEntry.Key.ToArray();
            Assert.Equal(expectedHex, Convert.ToHexString(aceKeyBytes));

            Assert.True(
                IndexKeys.TryWriteField(keyBuf, codec!.Value, ascending: true, KeyValue.OfText(text.AsMemory()), out int written),
                $"IndexKeys.TryWriteField failed for ID={id}");
            byte[] ourKey = keyBuf[..written];
            Assert.Equal(aceKeyBytes, ourKey);
            encodedById.Add((id, ourKey));
        }

        // Verify sorting our encoded keys matches ACE 16's exact ORDER BY S, ID sequence: [1, 6, 2, 7, 3, 4, 5, 9, 8].
        int[] sortedIds =
        [
            .. encodedById
                .OrderBy(static x => x.Key, Comparer<byte[]>.Create(static (a, b) => a.AsSpan().SequenceCompareTo(b.AsSpan())))
                .Select(static x => x.Id),
        ];
        Assert.Equal([1, 6, 2, 7, 3, 4, 5, 9, 8], sortedIds);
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
