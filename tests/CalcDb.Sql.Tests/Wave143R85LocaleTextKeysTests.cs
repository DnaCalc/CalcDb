using System.Security.Cryptography;
using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Values;
using CalcDb.Expressions;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 143 Track 2 / <c>r-q85-ready-gate</c> parity tests for French (<c>0x040C</c>), Spanish (<c>0x040A</c>),
/// Danish (<c>0x0406</c>), and Czech (<c>0x0405</c>) locale text index keys, SQL <c>ORDER BY</c>, table-type
/// <c>ix_w</c> scan order, DAO <c>Seek</c>, exact ACE 16 B-tree key byte equality, and zero-finding
/// <see cref="NativeImageComparison"/> (<c>R-SORT-3</c>, <c>SORT-CHECK</c>, <c>W-04/weight-tables-per-sort-order</c>;
/// <c>evidence/r-q85-ready-gate/locale-text-keys-french-spanish-danish-czech-accdb</c> <c>8f142b2930.a1</c>).
/// </summary>
public sealed class Wave143R85LocaleTextKeysTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    private const string R85LocaleRelPath =
        @"evidence\r-q85-ready-gate\locale-text-keys-french-spanish-danish-czech-accdb\r-q85-ready-gate.locale-text-keys-french-spanish-danish-czech-accdb.8f142b2930.a1.json";

    [Theory]
    [InlineData(
        "pFr",
        LocaleTextKeys.FrenchId,
        (ushort)1252,
        new[] { "1:cote", "2:côte", "4:coté", "3:côté", "5:été", "6:œuvre" },
        new[] { "côte|2|côte", "côté|3|côté" },
        "ÿ")]
    [InlineData(
        "pEs",
        LocaleTextKeys.SpanishId,
        (ushort)1252,
        new[] { "1:arbol", "2:árbol", "4:cano", "3:caña", "6:cielo", "5:chico", "8:luna", "7:llave" },
        new[] { "árbol|2|árbol" },
        "Ñ")]
    [InlineData(
        "pDa",
        LocaleTextKeys.DanishId,
        (ushort)1252,
        new[] { "1:a", "2:z", "3:æ", "4:Æble", "5:ø", "6:å", "7:aa" },
        new[] { "Æble|4|Æble" },
        "é")]
    [InlineData(
        "pCs",
        LocaleTextKeys.CzechId,
        (ushort)1250,
        new[] { "1:cesky", "2:český", "4:hroch", "3:chata", "5:řeka", "6:žluť" },
        new[] { "český|2|český" },
        "Ť")]
    public void R_q85_french_spanish_danish_czech_btree_keys_order_seek_and_native_image_match_ace16_8f14(
        string handleName,
        ushort expectedLcid,
        ushort expectedCodePage,
        string[] expectedOrdered,
        string[] seekChecks,
        string unrecordedRefusalSample)
    {
        // evidence/r-q85-ready-gate/locale-text-keys-french-spanish-danish-czech-accdb/r-q85-ready-gate.locale-text-keys-french-spanish-danish-czech-accdb.8f142b2930.a1.json
        byte[] aceBytes = ReadHandle(R85LocaleRelPath, handleName);
        TextSortOrder sortOrder = new(expectedLcid, 0, 0);

        // 1. Verify ACE 16 retained snapshot standalone and extract exact ix_w leaf B-tree entry bytes directly from page 45.
        NativeImageReport aceReport = NativeImageInspector.VerifyStandalone(aceBytes, D);
        Assert.DoesNotContain(aceReport.Findings, static f => f.Severity == StructuralSeverity.Fault);

        using (var aceDb = new WritableSqlFixture(aceBytes, readOnly: true))
        {
            Assert.Equal(expectedLcid, aceDb.SchemaSortOrder!.Value.Identifier);
            AssertIxWLeafKeyBytesMatchLocaleTextKeys(aceBytes, aceDb, sortOrder, expectedOrdered);
            AssertOrderIndexScanAndSeek(aceDb, expectedOrdered, seekChecks);
        }

        // 2. Synthesize a fresh ACCDB with the exact locale/code page, execute the probe's DDL + INSERTs, and verify:
        //    - CollatingOrder / SchemaSortOrder
        //    - SQL ORDER BY W
        //    - Table-type ix_w scan order
        //    - DAO Seek("=", ...)
        //    - Exact ix_w B-tree entry byte match against ACE 16
        //    - 0 findings in NativeImageComparison against ACE 16's retained image.
        Assert.True(NewDatabaseRequest.TryGetNativeCodePage(sortOrder, out ushort nativeCp));
        Assert.Equal(expectedCodePage, nativeCp);
        ulong ts = BitConverter.DoubleToUInt64Bits(new DateTime(2027, 1, 1).ToOADate());
        byte[] blank = NewDatabaseSynthesizer.SynthesizeImage(new NewDatabaseRequest(FileFormat.Ace2007, sortOrder, nativeCp, ts), D);

        using var db = new WritableSqlFixture(blank);
        Assert.Equal(expectedLcid, db.SchemaSortOrder!.Value.Identifier);
        Assert.True(ActionExecutor.Execute("CREATE TABLE Words (Id LONG PRIMARY KEY, W TEXT(30))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE INDEX ix_w ON Words (W)", db).Succeeded);

        using (var aceRead = new WritableSqlFixture(aceBytes, readOnly: true))
        {
            foreach (CapturedValue[] row in aceRead.ReadSelect("SELECT Id, W FROM Words ORDER BY Id"))
            {
                string escaped = row[1].Text!.Replace("'", "''", StringComparison.Ordinal);
                ActionOutcome ins = ActionExecutor.Execute($"INSERT INTO Words (Id, W) VALUES ({row[0].Integer}, '{escaped}')", db);
                Assert.True(ins.Succeeded, ins.Failure?.ToString());
            }
        }

        AssertOrderIndexScanAndSeek(db, expectedOrdered, seekChecks);

        byte[] calcDbBytes = db.Image.Snapshot();
        AssertIxWLeafKeyBytesMatchLocaleTextKeys(calcDbBytes, db, sortOrder, expectedOrdered);

        NativeImageVerdict verdict = NativeImageComparison.Compare(aceBytes, calcDbBytes, D, maxFindings: 64);
        Assert.Equal(ComparisonStatus.Matched, verdict.Status);
        Assert.Empty(verdict.Findings);

        // 3. Negative boundary: unrecorded characters fail closed across INSERT publication, Seek, and DatabaseCollation.
        ActionOutcome refusedInsert = ActionExecutor.Execute($"INSERT INTO Words (Id, W) VALUES (99, '{unrecordedRefusalSample}')", db);
        Assert.False(refusedInsert.Succeeded);
        Assert.NotNull(refusedInsert.Failure);
        Assert.Equal("NotModelled.Edit.Publication", refusedInsert.Failure!.NotModelled);

        DatabaseCollation? collation = DatabaseCollation.For(sortOrder);
        Assert.NotNull(collation);
        Assert.False(collation!.TryCompare(unrecordedRefusalSample, "a", out _));

        TableDefinition wordsDef = db.Table("Words")!;
        using TableCursor? seekCursor = db.OpenCursor(wordsDef, out string? openFail);
        Assert.Null(openFail);
        Assert.NotNull(seekCursor);
        Assert.Equal(IndexRefusal.None, seekCursor!.SetIndex("ix_w"));
        Assert.Equal(
            IndexRefusal.SortOrderNotModelled,
            seekCursor.Seek(SeekOperator.Equal, [new SeekKey(KeyValue.OfText(unrecordedRefusalSample.AsMemory()))], out _));
    }

    private static void AssertIxWLeafKeyBytesMatchLocaleTextKeys(
        byte[] imageBytes,
        WritableSqlFixture db,
        TextSortOrder sortOrder,
        string[] expectedOrdered)
    {
        TableDefinition wordsDef = db.Table("Words")!;
        LogicalIndex ixW = wordsDef.LogicalIndexes.Single(static l => string.Equals(l.Name, "ix_w", StringComparison.OrdinalIgnoreCase));
        PhysicalIndex phys = wordsDef.PhysicalOf(ixW)!;

        ReadOnlySpan<byte> rootPageBytes = imageBytes.AsSpan(checked((int)phys.RootPage * D.PageSize), D.PageSize);
        IndexPage? leaf = IndexPages.Decode(rootPageBytes, D, out string? decodeFail);
        Assert.Null(decodeFail);
        Assert.NotNull(leaf);
        Assert.True(leaf!.IsLeaf);

        byte[][] entries = IndexPages.Entries(leaf);
        Assert.Equal(expectedOrdered.Length, entries.Length);

        byte[] encodedBuf = new byte[LocaleTextKeys.MaxFieldBytesFor(255)];
        for (int i = 0; i < expectedOrdered.Length; i++)
        {
            string[] parts = expectedOrdered[i].Split(':', 2);
            string word = parts[1];

            // Each non-unique leaf entry ends with a 4-byte RowId pointer (3-byte big-endian page + 1-byte slot).
            byte[] fullEntry = entries[i];
            Assert.True(fullEntry.Length > 4, $"Entry {i} ('{word}') too short: {fullEntry.Length} bytes");
            byte[] aceKeyBytes = fullEntry[..^4];

            Assert.True(
                LocaleTextKeys.TryEncode(sortOrder, word, ascending: true, encodedBuf, out int written, TextKeyExtent.IndexedPrefix),
                $"LocaleTextKeys.TryEncode failed for '{word}' under {sortOrder}");
            Assert.Equal(aceKeyBytes, encodedBuf[..written]);
        }
    }

    private static void AssertOrderIndexScanAndSeek(
        WritableSqlFixture db,
        string[] expectedOrdered,
        string[] seekChecks)
    {
        // SQL ORDER BY W
        List<CapturedValue[]> ordered = db.ReadSelect("SELECT Id, W FROM Words ORDER BY W");
        Assert.Equal<string>(expectedOrdered, [.. ordered.Select(static r => $"{r[0].Integer}:{r[1].Text}")]);

        // Table-type ix_w scan order
        TableDefinition wordsDef = db.Table("Words")!;
        using TableCursor? cursor = db.OpenCursor(wordsDef, out string? openFail);
        Assert.Null(openFail);
        Assert.NotNull(cursor);
        Assert.Equal(IndexRefusal.None, cursor!.SetIndex("ix_w"));

        var scanned = new List<string>();
        for (MoveOutcome m = cursor.MoveFirst(); m == MoveOutcome.Moved; m = cursor.MoveNext())
        {
            scanned.Add($"{cursor.Read("Id").Value!.Integer}:{cursor.Read("W").Value!.Text}");
        }
        Assert.Equal<string>(expectedOrdered, scanned);

        // DAO Seek("=", ...)
        foreach (string spec in seekChecks)
        {
            string[] parts = spec.Split('|');
            string arg = parts[0];
            long expectedId = long.Parse(parts[1]);
            string expectedW = parts[2];

            Assert.Equal(IndexRefusal.None, cursor.Seek(SeekOperator.Equal, [new SeekKey(KeyValue.OfText(arg.AsMemory()))], out bool found));
            Assert.True(found, $"Seek('=' '{arg}') failed");
            Assert.Equal(expectedId, cursor.Read("Id").Value!.Integer);
            Assert.Equal(expectedW, cursor.Read("W").Value!.Text);
        }
    }

    private static byte[] ReadHandle(string relPath, string handleName)
    {
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(Path.Combine(SqlFixture.Root(), relPath));
        HandleEvent ev = record.Capture!.Events.OfType<HandleEvent>()
            .First(e => e.Op == "read" && e.Handle == handleName && e.Bytes is { Length: > 0 });
        byte[] bytes = Convert.FromHexString(ev.Bytes!);
        Assert.Equal(ev.BytesSha256, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        return bytes;
    }
}
