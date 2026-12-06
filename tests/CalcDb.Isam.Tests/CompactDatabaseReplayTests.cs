using System.Buffers.Binary;
using System.Security.Cryptography;
using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Storage;

namespace CalcDb.Isam.Tests;

/// <summary>
/// Byte-exact replay verification for:
/// 1. <see cref="NewDatabaseSynthesizer"/> recorded non-General locales (Spanish 0x040A, Swedish 0x041D, German 0x0407)
///    on both ACCDB 2007 and Jet 4 MDB against kept ACE pages in <c>evidence/r-q51-codecs-props-compact/</c> and
///    <c>evidence/r-q53-conv-abspos-subq-loc/</c>.
/// 2. <see cref="DatabaseCompactor"/> across all six kept ACE compact records in
///    <c>evidence/r-q51-codecs-props-compact/compact-*</c> (ACCDB->ACCDB, MDB->MDB, ACCDB->MDB, MDB->ACCDB with
///    MSysCompactError, and DstLocale Spanish on ACCDB &amp; MDB), plus structural/Inspector verification on rich fixtures.
/// </summary>
public sealed class CompactDatabaseReplayTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    [Theory]
    [InlineData(@"evidence\r-q51-codecs-props-compact\locale-create-spanish-accdb\r-q51-codecs-props-compact.locale-create-spanish-accdb.0e5a92f09c.a1.json", FileFormat.Ace2007, 1034)]
    [InlineData(@"evidence\r-q51-codecs-props-compact\locale-create-spanish-mdb\r-q51-codecs-props-compact.locale-create-spanish-mdb.da2c71e6be.a1.json", FileFormat.Jet4, 1034)]
    [InlineData(@"evidence\r-q53-conv-abspos-subq-loc\createdb-swedish-041d-accdb\r-q53-conv-abspos-subq-loc.createdb-swedish-041d-accdb.c4042814fb.a1.json", FileFormat.Ace2007, 1053)]
    [InlineData(@"evidence\r-q53-conv-abspos-subq-loc\createdb-swedish-041d-mdb\r-q53-conv-abspos-subq-loc.createdb-swedish-041d-mdb.e9412db7ec.a1.json", FileFormat.Jet4, 1053)]
    [InlineData(@"evidence\r-q53-conv-abspos-subq-loc\createdb-german-0407-accdb\r-q53-conv-abspos-subq-loc.createdb-german-0407-accdb.0cfcc5f2d1.a1.json", FileFormat.Ace2007, 1031)]
    [InlineData(@"evidence\r-q53-conv-abspos-subq-loc\createdb-german-0407-mdb\r-q53-conv-abspos-subq-loc.createdb-german-0407-mdb.981225c13e.a1.json", FileFormat.Jet4, 1031)]
    public void SynthesizeImage_matches_recorded_non_General_locale_empty_images_byte_for_byte(
        string relativeRecordPath,
        FileFormat format,
        ushort sortId)
    {
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(Path.Combine(RepoRoot(), relativeRecordPath));
        Assert.NotNull(record.Capture);
        HandleEvent firstRead = record.Capture.Events
            .OfType<HandleEvent>()
            .First(static e => e.Op == "read" && e.Bytes is { Length: > 0 });

        byte[] expected = Convert.FromHexString(firstRead.Bytes!);
        Assert.Equal(firstRead.BytesSha256, Convert.ToHexStringLower(SHA256.HashData(expected)));

        int expectedPages = format == FileFormat.Jet4
            ? NewDatabaseSynthesizer.Jet4MdbPageCount
            : NewDatabaseSynthesizer.Accdb2007PageCount;
        Assert.Equal(expectedPages * D.PageSize, expected.Length);

        byte[] decodedPage0 = HeaderMask.Decode(expected.AsSpan(0, D.PageSize), D);
        ulong creationDateBits = BinaryPrimitives.ReadUInt64LittleEndian(decodedPage0.AsSpan(DatabaseHeaderEncoder.CreationDateOffset, 8));

        // Normalize any mid-CreateDatabase 1ms Windows clock tick in MSysObjects DateCreate/DateUpdate
        // (verified within [0, 2] ms of page 0 creationDateBits, as in Jet4NewDatabaseSynthesizerTests).
        byte[] comparable = NormalizeCloseClockTicks(expected, creationDateBits, format);

        var sortOrder = new TextSortOrder(sortId, 0, 0);
        var request = new NewDatabaseRequest(format, sortOrder, NewDatabaseRequest.WesternCodePage, creationDateBits);
        byte[] actual = NewDatabaseSynthesizer.SynthesizeImage(request, D);

        AssertByteExact(comparable, actual, Path.GetFileName(relativeRecordPath));
    }

    [Theory]
    [InlineData(@"evidence\r-q51-codecs-props-compact\compact-accdb-to-accdb\r-q51-codecs-props-compact.compact-accdb-to-accdb.e0ced080d5.a1.json", FileFormat.Ace2007, 0)]
    [InlineData(@"evidence\r-q51-codecs-props-compact\compact-mdb-to-mdb\r-q51-codecs-props-compact.compact-mdb-to-mdb.b1cd2a5641.a1.json", FileFormat.Jet4, 0)]
    [InlineData(@"evidence\r-q51-codecs-props-compact\compact-accdb-to-mdb\r-q51-codecs-props-compact.compact-accdb-to-mdb.7822643fec.a1.json", FileFormat.Jet4, 0)]
    [InlineData(@"evidence\r-q51-codecs-props-compact\compact-mdb-to-accdb\r-q51-codecs-props-compact.compact-mdb-to-accdb.6528b83b97.a1.json", FileFormat.Ace2007, 0)]
    [InlineData(@"evidence\r-q51-codecs-props-compact\compact-dstlocale-spanish-accdb\r-q51-codecs-props-compact.compact-dstlocale-spanish-accdb.34e09a2a2e.a1.json", FileFormat.Ace2007, 1034)]
    [InlineData(@"evidence\r-q51-codecs-props-compact\compact-dstlocale-spanish-mdb\r-q51-codecs-props-compact.compact-dstlocale-spanish-mdb.7780c917e5.a1.json", FileFormat.Jet4, 1034)]
    public void Compact_matches_r_q51_kept_ACE_compacted_images_byte_for_byte(
        string relativeRecordPath,
        FileFormat targetFormat,
        ushort targetSortId)
    {
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(Path.Combine(RepoRoot(), relativeRecordPath));
        Assert.NotNull(record.Capture);
        HandleEvent[] reads = [.. record.Capture.Events.OfType<HandleEvent>().Where(static e => e.Op == "read" && e.Bytes is { Length: > 0 })];
        Assert.True(reads.Length >= 3, $"Expected at least 3 read events (before-src, after-src, after-dst), got {reads.Length}.");

        byte[] sourceBytes = Convert.FromHexString(reads[0].Bytes!);
        byte[] expectedDst = Convert.FromHexString(reads[2].Bytes!);

        byte[] decodedDstPage0 = HeaderMask.Decode(expectedDst.AsSpan(0, D.PageSize), D);
        ulong dstCreationDateBits = BinaryPrimitives.ReadUInt64LittleEndian(decodedDstPage0.AsSpan(DatabaseHeaderEncoder.CreationDateOffset, 8));

        var request = new CompactRequest(
            TargetFormat: targetFormat,
            TargetSortOrder: targetSortId == 0 ? null : new TextSortOrder(targetSortId, 0, 0),
            TargetCodePage: NewDatabaseRequest.WesternCodePage,
            CreationDateBits: dstCreationDateBits);

        CompactResult result = DatabaseCompactor.Compact(sourceBytes, request, D);
        Assert.True(result.Succeeded, $"Compact failed: {result.FailureKind} {result.NotModelledTag} {result.Detail}");
        Assert.NotNull(result.Image);

        // Inspector must find zero problems on our compacted output.
        InspectionReport report = Inspector.Inspect(result.Image!, D);
        Assert.Equal(ProfileRefusal.None, report.Refusal);
        Assert.Empty(report.Problems);

        // Normalize mid-compact clock ticks on newly synthesized ACCDB complex rows / MSysCompactError in MDB->ACCDB
        // (verified within [0, 50] ms of page 0 creationDateBits; existing source objects keep exact source timestamps).
        byte[] comparable = NormalizeCloseClockTicks(expectedDst, dstCreationDateBits, targetFormat, maxDeltaMs: 100.0);

        AssertByteExact(comparable, result.Image!, Path.GetFileName(relativeRecordPath));
    }

    [Fact]
    public void Compact_refuses_unrecognized_and_encrypted_inputs()
    {
        CompactResult empty = DatabaseCompactor.Compact([], new CompactRequest(FileFormat.Ace2007), D);
        Assert.Equal(CompactFailureKind.UnrecognizedFormat, empty.FailureKind);

        CompactResult garbage = DatabaseCompactor.Compact(new byte[4096], new CompactRequest(FileFormat.Ace2007), D);
        Assert.Equal(CompactFailureKind.UnrecognizedFormat, garbage.FailureKind);

        // Synthetic password-protected Jet 4 MDB header: flip one password byte in decoded [0x42..0x6A).
        byte[] mdb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.Jet4MdbGeneral(), D);
        byte[] decoded = HeaderMask.Decode(mdb.AsSpan(0, D.PageSize), D);
        decoded[DatabaseHeaderEncoder.PasswordOffset] ^= 0x41;
        HeaderMask.Encode(decoded, D).CopyTo(mdb, 0);

        CompactResult pwd = DatabaseCompactor.Compact(mdb, new CompactRequest(FileFormat.Jet4), D);
        Assert.Equal(CompactFailureKind.NotPlaintext, pwd.FailureKind);
    }

    [Fact]
    public void TryEncodeLocaleTextKey_preserves_internal_spaces_and_refuses_unrecorded_Swedish_w()
    {
        // General Legacy primary weight for internal U+0020 space is 0x07 (S7, 1 byte).
        Span<byte> bufA = stackalloc byte[64];
        Span<byte> bufB = stackalloc byte[64];

        Assert.True(NewDatabaseSynthesizer.TryEncodeLocaleTextKey(NewDatabaseRequest.SpanishSort, "a ch", true, bufA, out int lenA));
        Assert.True(NewDatabaseSynthesizer.TryEncodeLocaleTextKey(NewDatabaseRequest.SpanishSort, "ach", true, bufB, out int lenB));
        Assert.False(bufA[..lenA].SequenceEqual(bufB[..lenB]));
        Assert.Equal(lenB + 1, lenA);

        Assert.True(NewDatabaseSynthesizer.TryEncodeLocaleTextKey(NewDatabaseRequest.SwedishSort, "å b", true, bufA, out lenA));
        Assert.True(NewDatabaseSynthesizer.TryEncodeLocaleTextKey(NewDatabaseRequest.SwedishSort, "åb", true, bufB, out lenB));
        Assert.False(bufA[..lenA].SequenceEqual(bufB[..lenB]));
        Assert.Equal(lenB + 1, lenA);

        // r-q63-ready-gate 0185fad55b (sv-041D P44): Swedish 'w'/'W' shares primary 0x71 with secondary 0x03; unrecorded U+05D0 refused.
        Assert.True(NewDatabaseSynthesizer.TryEncodeLocaleTextKey(NewDatabaseRequest.SwedishSort, "w", true, bufA, out int swLen));
        Assert.Equal([0x7F, 0x71, 0x01, 0x03, 0x00], bufA[..swLen].ToArray());
        Assert.True(NewDatabaseSynthesizer.TryEncodeLocaleTextKey(NewDatabaseRequest.SwedishSort, "W", true, bufA, out _));
        Assert.True(NewDatabaseSynthesizer.TryEncodeLocaleTextKey(NewDatabaseRequest.SwedishSort, "åw", true, bufA, out _));
        Assert.False(NewDatabaseSynthesizer.TryEncodeLocaleTextKey(NewDatabaseRequest.SwedishSort, "\u05D0", true, bufA, out _));
    }

    [Theory]
    [InlineData("71871f1208eafe91bc87a34e249585fe670567ff3718d44f829471df00e2e70e", "r-enc-link-linked")]
    [InlineData("8130651568b6327971c34d1dfa19cced7db0327f04e7705777be1295f535798c", "r-cplx-rebuild-rb-rich2-accdb")]
    public void Compact_preserves_linked_tables_external_LvProp_queries_and_relationships_with_clean_Inspector(string fixtureSha, string label)
    {
        // Finding #1 & #6: verify MSysObjects LVAL physical IDs, page-6 slot order, external >64-byte LvProp,
        // linked-table Database/Connect columns, MSysQueries, and MSysRelationships UniqueEntryCount.
        byte[] srcBytes = ArtifactStore.ForRepository(RepoRoot()).ReadAll(fixtureSha);
        CompactResult result = DatabaseCompactor.Compact(srcBytes, new CompactRequest(FileFormat.Ace2007), D);
        Assert.True(result.Succeeded, $"{label}: {result.FailureKind} {result.NotModelledTag} {result.Detail}");
        Assert.NotNull(result.Image);

        InspectionReport report = Inspector.Inspect(result.Image!, D);
        Assert.Equal(ProfileRefusal.None, report.Refusal);
        Assert.True(report.Problems.Count == 0, $"{label}: Inspector reported: {string.Join("; ", report.Problems)}");

        var file = new MemoryDatabaseFile(result.Image!, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 256);
        CatalogSnapshot? catalog = CatalogBootstrap.Open(cache, D, file.PageCount, out CatalogFailure? failure, readProperties: true);
        Assert.True(catalog is not null, $"{label}: CatalogBootstrap failed: {failure}");

        if (label == "r-cplx-rebuild-rb-rich2-accdb")
        {
            // Verify external >64-byte LvProp survived compact and MSysQueries/MSysRelationships UniqueEntryCount > 0.
            Assert.Contains(catalog.Entries, static e => e.Properties is { Length: > 64 });
            TableDefinition queriesTdef = report.TableDefs.Single(static t => t.FirstPage == 4);
            Assert.True(queriesTdef.RowCount > 0);
            Assert.True(queriesTdef.PhysicalIndexes[0].UniqueEntryCount > 0);
            TableDefinition relsTdef = report.TableDefs.Single(static t => t.FirstPage == 5);
            Assert.True(relsTdef.RowCount > 0);
            Assert.All(relsTdef.PhysicalIndexes, static p => Assert.True(p.UniqueEntryCount > 0));
        }
        else if (label == "r-enc-link-linked")
        {
            Assert.Contains(catalog.Entries, static e => e.Type == 6);
        }
    }

    [Fact]
    public void Compact_r_cat_1_queries_orders_MSysQueries_rows_matching_ACE_compacted_artifact()
    {
        // evidence/r-cat-1/create-accdb-queries (d53c7ee6e0f1) -> create-accdb-queries-compacted (07064241ab31):
        // CompactDatabase writes MSysQueries rows in [0x00, 0xFF, ascending Attribute] order per query (fixing QAlias et al.).
        ArtifactStore store = ArtifactStore.ForRepository(RepoRoot());
        byte[] orig = store.ReadAll("d53c7ee6e0f16c69107e0be625e15f985312a22f5c03c74b05cb7f6744550b01");
        byte[] aceCompacted = store.ReadAll("07064241ab3105bc00d944a5442aa0a7fea4b9bbad5c137692cbae72f5a9955c");

        CompactResult res = DatabaseCompactor.Compact(orig, new CompactRequest(FileFormat.Ace2007), D);
        Assert.True(res.Succeeded, $"{res.FailureKind} {res.NotModelledTag} {res.Detail}");
        Assert.Empty(Inspector.Inspect(res.Image!, D).Problems);

        static QueryCatalog ReadQueries(byte[] img)
        {
            var f = new MemoryDatabaseFile(img, D.PageSize);
            var c = new PageCache(f, f.Incarnation, D.PageSize, 256);
            CatalogSnapshot cat = CatalogBootstrap.Open(c, D, f.PageCount, out _)!;
            return QueryCatalog.Read(c, D, cat, f.PageCount, out _)!;
        }

        QueryCatalog expected = ReadQueries(aceCompacted);
        QueryCatalog actual = ReadQueries(res.Image!);
        Assert.Equal(expected.Queries.Count, actual.Queries.Count);
        foreach (SavedQuery oq in expected.Queries)
        {
            SavedQuery cq = Assert.Single(actual.Queries, q => q.Name == oq.Name);
            Assert.Equal(oq.Rows.Count, cq.Rows.Count);
            for (int i = 0; i < oq.Rows.Count; i++)
            {
                QueryRow er = oq.Rows[i];
                QueryRow ar = cq.Rows[i];
                Assert.Equal(er.Attribute, ar.Attribute);
                Assert.Equal(er.Flag, ar.Flag);
                Assert.Equal(er.LvExtra, ar.LvExtra);
                Assert.Equal(er.Expression, ar.Expression);
                Assert.Equal(er.Name1, ar.Name1);
                Assert.Equal(er.Name2, ar.Name2);
                Assert.Equal(er.Order, ar.Order);
            }
        }
    }

    private static byte[] NormalizeCloseClockTicks(byte[] image, ulong page0DateBits, FileFormat format, double maxDeltaMs = 100.0)
    {
        byte[] copy = [.. image];
        Span<byte> pg17 = copy.AsSpan(17 * D.PageSize, D.PageSize);
        double page0Oa = BitConverter.UInt64BitsToDouble(page0DateBits);
        int rowCount = BinaryPrimitives.ReadUInt16LittleEndian(pg17[12..]);
        for (int slot = 0; slot < rowCount; slot++)
        {
            int rowStart = BinaryPrimitives.ReadUInt16LittleEndian(pg17[(14 + (slot * 2))..]) & 0x1FFF;
            int objId = BinaryPrimitives.ReadInt32LittleEndian(pg17[(rowStart + 2)..]);
            ulong dc = BinaryPrimitives.ReadUInt64LittleEndian(pg17[(rowStart + 12)..]);
            ulong du = BinaryPrimitives.ReadUInt64LittleEndian(pg17[(rowStart + 20)..]);
            double deltaDcMs = (BitConverter.UInt64BitsToDouble(dc) - page0Oa) * 86_400_000.0;
            double deltaDuMs = (BitConverter.UInt64BitsToDouble(du) - page0Oa) * 86_400_000.0;
            if (deltaDcMs >= -maxDeltaMs && deltaDcMs <= maxDeltaMs && deltaDuMs >= -maxDeltaMs && deltaDuMs <= maxDeltaMs)
            {
                bool isScalarComplex = format == FileFormat.Ace2007 && objId is 23 or 25 or 27 or 29 or 31 or 33 or 35 or 37;
                BinaryPrimitives.WriteUInt64LittleEndian(pg17[(rowStart + 12)..], page0DateBits);
                BinaryPrimitives.WriteUInt64LittleEndian(pg17[(rowStart + 20)..], isScalarComplex ? page0DateBits + 1UL : page0DateBits);
            }
        }
        return copy;
    }

    private static void AssertByteExact(byte[] expected, byte[] actual, string label)
    {
        Assert.True(
            expected.Length == actual.Length,
            $"{label}: expected {expected.Length} bytes ({expected.Length / D.PageSize} pages), actual {actual.Length} bytes ({actual.Length / D.PageSize} pages).");

        var diffPages = new List<string>();
        int totalDiffs = 0;
        int pageCount = expected.Length / D.PageSize;
        for (int p = 0; p < pageCount; p++)
        {
            int pageDiffs = 0;
            int firstOff = -1;
            int baseOff = p * D.PageSize;
            for (int o = 0; o < D.PageSize; o++)
            {
                if (expected[baseOff + o] != actual[baseOff + o])
                {
                    if (firstOff < 0)
                    {
                        firstOff = o;
                    }
                    pageDiffs++;
                    totalDiffs++;
                }
            }
            if (pageDiffs > 0)
            {
                diffPages.Add($"p{p}({pageDiffs}B @0x{firstOff:X4}: exp=0x{expected[baseOff + firstOff]:X2} act=0x{actual[baseOff + firstOff]:X2})");
            }
        }

        Assert.True(
            totalDiffs == 0,
            $"{label}: {totalDiffs} byte diffs across {diffPages.Count} page(s): {string.Join(", ", diffPages.Take(12))}");
    }

    private static string RepoRoot()
    {
        string dir = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(dir, "CalcDb.slnx")))
        {
            dir = Directory.GetParent(dir)?.FullName
                ?? throw new InvalidOperationException("Could not locate repository root (CalcDb.slnx).");
        }
        return dir;
    }

    private const string R61SrcGenAccdbSha = "7d752481c2a7b9370550cbb3373f9a192dec2e587b2fa967a3708f769f8be323";
    private const string R61SrcGenMdbSha = "28f3fa34d6409df1d06737ad032779d9182984946b61e9ba612067c10a297129";
    private const string R61De128AccdbSha = "8a3bd12a493b1aea0d4588a9e16a64ad525507f5233b55069be6caa1d9064151";
    private const string R61Sv128AccdbSha = "9ed6b6ff8073e52da1b94200bc0a24e130fe70645ff384bac756f33de972e115";
    private const string R61Cz1250AccdbSha = "fed959b499f92eeb2f1f164e92b03612ea649099a576fbaf0be8f2c3b69c719d";
    private const string R61Jp932AccdbSha = "f842f6718bc556626a0da5b645919914e4fd6dc8ad8a53cda92deea55aad8f36";
    private const string R61De64MdbSha = "50cf3d01d5640b4f476433770bbcc28335e50190535988dd462179cddd9530df";

    private static readonly Lazy<Dictionary<string, byte[]>> R61CompactReads = new(() =>
    {
        string path = Path.Combine(
            RepoRoot(),
            @"evidence\r-q61-ready-gate\compact-locales-and-sortorder-accdb-mdb\r-q61-ready-gate.compact-locales-and-sortorder-accdb-mdb.384812b39c.a1.json");
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(path);
        var map = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (HandleEvent e in record.Capture!.Events.OfType<HandleEvent>())
        {
            if (e.Op == "read" && e.Bytes is { Length: > 0 } && e.BytesSha256 is { Length: > 0 })
            {
                map.TryAdd(e.BytesSha256, Convert.FromHexString(e.Bytes));
            }
        }
        return map;
    });

    [Theory]
    [InlineData("de-128.accdb", R61SrcGenAccdbSha, R61De128AccdbSha, FileFormat.Ace2007, 0x0407, 1252)]
    [InlineData("sv-128.accdb", R61SrcGenAccdbSha, R61Sv128AccdbSha, FileFormat.Ace2007, 0x041D, 1252)]
    [InlineData("cz-1250-128.accdb", R61SrcGenAccdbSha, R61Cz1250AccdbSha, FileFormat.Ace2007, 0x0405, 1250)]
    [InlineData("cz-1252-128.accdb", R61SrcGenAccdbSha, "5fd28436f85f60dd2ddee0a2d5f27ebf5b370fcd83bd7cca28b0ce51c5d16e80", FileFormat.Ace2007, 0x0405, 1252)]
    [InlineData("jp-932-128.accdb", R61SrcGenAccdbSha, R61Jp932AccdbSha, FileFormat.Ace2007, 0x0411, 932)]
    [InlineData("jp-1252-128.accdb", R61SrcGenAccdbSha, "be08d72aa6640ffc1bb5daebf5c08d5483e44e266dca2022802ba0bb0fff0f76", FileFormat.Ace2007, 0x0411, 1252)]
    [InlineData("de-to-sv-128.accdb", R61De128AccdbSha, "9fcd20a864fd507e37d781e3c4ea0bb47c0cf5b4d16c3b4d444776caef372925", FileFormat.Ace2007, 0x041D, 1252)]
    [InlineData("sv-to-cz-128.accdb", R61Sv128AccdbSha, "b8e6ed1309770a1291bd0c4c66189653448348f04e098c6dcdc180f8bde22624", FileFormat.Ace2007, 0x0405, 1250)]
    [InlineData("cz-to-jp-128.accdb", R61Cz1250AccdbSha, "f96ff8e6581883e631cafa95f59746ff8d259564c3809ec828be1442f949ea83", FileFormat.Ace2007, 0x0411, 932)]
    [InlineData("jp-to-gen-128.accdb", R61Jp932AccdbSha, "07adfda14fd7f44c9c2532d3b466094b344c0827a9478e29d1dee694b7a1a5ad", FileFormat.Ace2007, 0x0409, 1252)]
    [InlineData("de-64.mdb", R61SrcGenMdbSha, R61De64MdbSha, FileFormat.Jet4, 0x0407, 1252)]
    [InlineData("sv-64.mdb", R61SrcGenMdbSha, "79c5581bb9ecfaf3af453b1ed571a482b6870a56beff2fd3a994577b3a162250", FileFormat.Jet4, 0x041D, 1252)]
    [InlineData("cz-1250-64.mdb", R61SrcGenMdbSha, "e4efc438a9896c9017b20e244643bbd1e2cc9c0d521e35053b6f5af2d1ef20b6", FileFormat.Jet4, 0x0405, 1250)]
    [InlineData("jp-932-64.mdb", R61SrcGenMdbSha, "eff28b97e4a4b2732ec247faf9a1f22d9edae721309419345801c58ebc6a73ee", FileFormat.Jet4, 0x0411, 932)]
    [InlineData("accdb-to-de-64.mdb", R61SrcGenAccdbSha, "87972f9861c9959ee6732cd7dcb2355dc23c593200d30abfb7ad42c9b0bbccc5", FileFormat.Jet4, 0x0407, 1252)]
    [InlineData("mdb-de-to-sv-128.accdb", R61De64MdbSha, "42b83194b0c6b9c0e578c4a0cba59a277d4c08912a94dccac755d66f4eeda120", FileFormat.Ace2007, 0x041D, 1252)]
    [InlineData("de-short-128.accdb", R61SrcGenAccdbSha, "2cc4ff6e250205c8fd5658179b4dee6facee19582f30feabd70282bb499b1004", FileFormat.Ace2007, 0x0407, 0)]
    [InlineData("de-preserve-128.accdb", R61De128AccdbSha, "c3454fd6f3904e7e9537f35849956d67745e5e9a4bcbfe644f3b6254cd1a7697", FileFormat.Ace2007, 0, 0)]
    public void Compact_matches_r_q61_384812b39c_locales_chains_and_cross_format_byte_for_byte(
        string caseName,
        string sourceSha,
        string expectedSha,
        FileFormat targetFormat,
        ushort targetSortId,
        ushort targetCodePage)
    {
        byte[] sourceBytes = R61CompactReads.Value[sourceSha];
        byte[] expectedDst = R61CompactReads.Value[expectedSha];

        byte[] decodedDstPage0 = HeaderMask.Decode(expectedDst.AsSpan(0, D.PageSize), D);
        ulong dstCreationDateBits = BinaryPrimitives.ReadUInt64LittleEndian(decodedDstPage0.AsSpan(DatabaseHeaderEncoder.CreationDateOffset, 8));

        var request = new CompactRequest(
            TargetFormat: targetFormat,
            TargetSortOrder: targetSortId == 0 ? null : new TextSortOrder(targetSortId, 0, 0),
            TargetCodePage: targetCodePage == 0 ? null : targetCodePage,
            CreationDateBits: dstCreationDateBits);

        CompactResult result = DatabaseCompactor.Compact(sourceBytes, request, D);
        Assert.True(result.Succeeded, $"{caseName}: {result.FailureKind} {result.NotModelledTag} {result.Detail}");
        Assert.NotNull(result.Image);

        InspectionReport report = Inspector.Inspect(result.Image!, D);
        Assert.Equal(ProfileRefusal.None, report.Refusal);
        Assert.Empty(report.Problems);

        byte[] comparable = NormalizeCloseClockTicks(expectedDst, dstCreationDateBits, targetFormat, maxDeltaMs: 100.0);
        AssertByteExact(comparable, result.Image!, caseName);
    }

    [Fact]
    public void TryEncodeLocaleTextKey_matches_r_q61_384812b39c_Czech_Japanese_German_Swedish_tokens_and_refuses_unrecorded()
    {
        Span<byte> buf = stackalloc byte[64];

        // Czech: 'č' -> 4E 03, 'ch' -> 58 03, 'Ch' -> 58 03 (r-q63 0185fad55b), 'ř' -> 6A 04; unrecorded U+05D0 refused.
        Assert.True(NewDatabaseSynthesizer.TryEncodeLocaleTextKey(NewDatabaseRequest.CzechSort, "č", true, buf, out int czLen));
        Assert.Equal([0x7F, 0x4E, 0x03, 0x01, 0x00], buf[..czLen].ToArray());
        Assert.True(NewDatabaseSynthesizer.TryEncodeLocaleTextKey(NewDatabaseRequest.CzechSort, "ch", true, buf, out int czChLen));
        Assert.Equal([0x7F, 0x58, 0x03, 0x01, 0x00], buf[..czChLen].ToArray());
        Assert.True(NewDatabaseSynthesizer.TryEncodeLocaleTextKey(NewDatabaseRequest.CzechSort, "Ch", true, buf, out _));
        Assert.True(NewDatabaseSynthesizer.TryEncodeLocaleTextKey(NewDatabaseRequest.CzechSort, "ř", true, buf, out int czRLen));
        Assert.Equal([0x7F, 0x6A, 0x04, 0x01, 0x00], buf[..czRLen].ToArray());
        Assert.False(NewDatabaseSynthesizer.TryEncodeLocaleTextKey(NewDatabaseRequest.CzechSort, "\u05D0", true, buf, out _));

        // Japanese: '亜' primary 81 08, r-sort-3 kanji/kana chars allowed; unrecorded U+05D0 refused.
        Assert.True(NewDatabaseSynthesizer.TryEncodeLocaleTextKey(NewDatabaseRequest.JapaneseSort, "亜", true, buf, out int jpLen));
        Assert.Equal([0x7F, 0x81, 0x08, 0x01, 0x00], buf[..jpLen].ToArray());
        Assert.False(NewDatabaseSynthesizer.TryEncodeLocaleTextKey(NewDatabaseRequest.JapaneseSort, "\u05D0", true, buf, out _));

        // German & Swedish admit the recorded non-native test tokens ('å', 'č', 'ß', 'あ', 'ア', '亜').
        Assert.True(NewDatabaseSynthesizer.TryEncodeLocaleTextKey(NewDatabaseRequest.GermanSort, "亜", true, buf, out _));
        Assert.True(NewDatabaseSynthesizer.TryEncodeLocaleTextKey(NewDatabaseRequest.SwedishSort, "亜", true, buf, out _));
    }
}
