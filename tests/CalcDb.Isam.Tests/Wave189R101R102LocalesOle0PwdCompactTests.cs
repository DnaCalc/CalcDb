using System.Buffers.Binary;
using System.Text.Json;
using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Expressions;
using CalcDb.Catalog.Repair;

namespace CalcDb.Isam.Tests;

/// <summary>
/// Wave 189 Track 1 regression tests covering:
/// <list type="bullet">
/// <item>Deliverable 1 (<c>R-SORT-3</c>): <c>evidence/r-q101-ready-gate/sort-remaining-locales-and-collations-accdb-mdb</c> (<c>6c8cade405.a1</c>) —
/// <see cref="NewDatabaseSynthesizer"/> creation, <c>CREATE TABLE/INDEX</c>, <c>IX_W</c> scan &amp; <c>Seek("=")</c> parity across all 7 newly recorded locales
/// (Finnish, Slovenian, Hebrew, Arabic, Thai, Chinese Simplified, Korean) on ACCDB and Jet 4 MDB, <c>0xFFFF</c> sentinel synthesis, and
/// <see cref="DatabaseCompactor.Compact"/> locale conversions (<c>General -&gt; Finnish/Slovenian/Hebrew</c> ACCDB, <c>General -&gt; Slovenian</c> MDB).</item>
/// <item>Deliverable 2 (<c>R-FMT-2</c>): <c>evidence/r-q101-ready-gate/ado-appendchunk-and-binary-cursor-accdb</c> (<c>ac0e9be10d.a1</c> page 45) —
/// non-null 0-byte <see cref="NativeTypes.Ole"/> writes exact 12-byte inline LV header <c>00 00 00 80 00 00 00 00 00 00 00 00</c> on ACCDB while
/// preserving DAO default <c>Null</c> and Jet 4 MDB refusal.</item>
/// <item>Deliverable 3 (<c>R-ENC-1</c>, <c>R-REBUILD-1</c>): <c>evidence/r-q102-ready-gate/pwd-newpassword-and-compact-fragmented-accdb-mdb</c> (<c>7874121c9e.a1</c>) —
/// <see cref="DatabasePasswordService.ChangePassword"/> (<c>3621</c>, <c>3027</c>, <c>3031</c>, 20-char max vs 21-char refusal, <c>"" -&gt; "pw1" -&gt; "pw2" -&gt; ""</c>)
/// and <see cref="DatabaseCompactor.Compact"/> on multi-extent fragmented ACCDB (<c>466 -&gt; 137</c> pages) and Jet 4 MDB (<c>443 -&gt; 114</c> pages).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave189R101R102LocalesOle0PwdCompactTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    private const string R101LocalesPath =
        "evidence/r-q101-ready-gate/sort-remaining-locales-and-collations-accdb-mdb/r-q101-ready-gate.sort-remaining-locales-and-collations-accdb-mdb.6c8cade405.a1.json";

    private const string R101OlePath =
        "evidence/r-q101-ready-gate/ado-appendchunk-and-binary-cursor-accdb/r-q101-ready-gate.ado-appendchunk-and-binary-cursor-accdb.ac0e9be10d.a1.json";

    private const string R102PwdFragPath =
        "evidence/r-q102-ready-gate/pwd-newpassword-and-compact-fragmented-accdb-mdb/r-q102-ready-gate.pwd-newpassword-and-compact-fragmented-accdb-mdb.7874121c9e.a1.json";

    private static readonly DateTime FixedTs = new(2026, 12, 25, 10, 0, 0, DateTimeKind.Unspecified);

    // -------------------------------------------------------------------------
    // Deliverable 1: r-q101 remaining locales (Create, Index Scan, Seek, Compact)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("after-bad-ffff-accdb", "bad-ffff.accdb", FileFormat.Ace2007)]
    [InlineData("after-bad-ffff-mdb", "bad-ffff.mdb", FileFormat.Jet4)]
    public void Bad_ffff_accdb_and_mdb_synthesize_byte_identical_to_ace16(string pointName, string fileName, FileFormat format)
    {
        byte[] ace = ReadSnapshotBytes(R101LocalesPath, pointName, fileName);
        byte[] decoded0 = HeaderMask.Decode(ace.AsSpan(0, D.PageSize), D);
        ulong creationBits = BinaryPrimitives.ReadUInt64LittleEndian(decoded0.AsSpan(DatabaseHeaderEncoder.CreationDateOffset));

        var req = new NewDatabaseRequest(
            format,
            NewDatabaseRequest.InvalidLocaleSort,
            CodePage: 0,
            CreationDateBits: creationBits,
            IncrementComplexTypeUpdateUlp: format != FileFormat.Jet4);
        byte[] ours = NewDatabaseSynthesizer.SynthesizeImage(req, D);

        // Normalize ACE's per-row MSysObjects DateCreate/DateUpdate millisecond drift on page 17 (within 20 ms of
        // page 0 CreationDate), matching SchemaWriterTests.Wave44R62.
        byte[] comparable = [.. ace];
        Span<byte> pg17 = comparable.AsSpan(17 * D.PageSize, D.PageSize);
        double page0Oa = BitConverter.UInt64BitsToDouble(creationBits);
        int rowCount = BinaryPrimitives.ReadUInt16LittleEndian(pg17[12..]);
        for (int slot = 0; slot < rowCount; slot++)
        {
            int rowStart = BinaryPrimitives.ReadUInt16LittleEndian(pg17[(14 + (slot * 2))..]) & 0x1FFF;
            ulong dc = BinaryPrimitives.ReadUInt64LittleEndian(pg17[(rowStart + 12)..]);
            ulong du = BinaryPrimitives.ReadUInt64LittleEndian(pg17[(rowStart + 20)..]);
            Assert.InRange((BitConverter.UInt64BitsToDouble(dc) - page0Oa) * 86_400_000.0, -0.01, 20.0);
            Assert.InRange((BitConverter.UInt64BitsToDouble(du) - page0Oa) * 86_400_000.0, -0.01, 20.0);
            bool complexUpdate = format != FileFormat.Jet4 && slot is >= 9 and <= 16;
            BinaryPrimitives.WriteUInt64LittleEndian(pg17[(rowStart + 12)..], creationBits);
            BinaryPrimitives.WriteUInt64LittleEndian(pg17[(rowStart + 20)..], complexUpdate ? creationBits + 1 : creationBits);
        }

        Assert.Equal(comparable, ours);
    }

    [Theory]
    [InlineData(FileFormat.Ace2007, 1035, 1252, new[] { "a", "A", "å", "ä", "ö", "v", "w", "y", "ü", "z" }, new[] { 1, 2, 6, 7, 8, 9, 10, 3, 4, 5 }, "ä", 4)]
    [InlineData(FileFormat.Jet4, 1035, 1252, new[] { "a", "å", "ä", "ö", "z" }, new[] { 1, 5, 2, 3, 4 }, "ä", 3)]
    [InlineData(FileFormat.Ace2007, 1060, 1250, new[] { "a", "c", "č", "d", "s", "š", "t", "z", "ž" }, new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9 }, "č", 3)]
    [InlineData(FileFormat.Jet4, 1060, 1250, new[] { "c", "č", "s", "š", "z", "ž" }, new[] { 1, 2, 3, 4, 5, 6 }, "ž", 6)]
    [InlineData(FileFormat.Ace2007, 1037, 1255, new[] { "a", "A", "z", "א", "ב", "ג", "ת" }, new[] { 1, 2, 3, 4, 5, 6, 7 }, "ב", 5)]
    [InlineData(FileFormat.Jet4, 1037, 1255, new[] { "a", "א", "ת" }, new[] { 1, 2, 3 }, "א", 2)]
    [InlineData(FileFormat.Ace2007, 1025, 1256, new[] { "a", "A", "ا", "ب", "ت", "ي" }, new[] { 1, 2, 3, 4, 5, 6 }, "ب", 4)]
    [InlineData(FileFormat.Jet4, 1025, 1256, new[] { "a", "ا", "ي" }, new[] { 1, 2, 3 }, "ا", 2)]
    [InlineData(FileFormat.Ace2007, 1054, 874, new[] { "a", "ก", "ข", "ค", "ฮ" }, new[] { 1, 2, 3, 4, 5 }, "ข", 3)]
    [InlineData(FileFormat.Jet4, 1054, 874, new[] { "a", "ก", "ฮ" }, new[] { 1, 2, 3 }, "ก", 2)]
    [InlineData(FileFormat.Ace2007, 2052, 936, new[] { "a", "一", "中", "国", "人" }, new[] { 1, 4, 5, 2, 3 }, "中", 3)]
    [InlineData(FileFormat.Jet4, 2052, 936, new[] { "a", "中", "人" }, new[] { 1, 3, 2 }, "中", 2)]
    [InlineData(FileFormat.Ace2007, 1042, 949, new[] { "a", "가", "나", "다", "하" }, new[] { 2, 3, 4, 5, 1 }, "나", 3)]
    [InlineData(FileFormat.Jet4, 1042, 949, new[] { "a", "가", "하" }, new[] { 2, 3, 1 }, "가", 2)]
    public void Synthesized_locale_databases_match_ace16_index_order_and_seek(
        FileFormat format,
        ushort langId,
        ushort codePage,
        string[] values,
        int[] expectedIdOrder,
        string seekTarget,
        int expectedSeekId)
    {
        var sortOrder = new TextSortOrder(langId, 0, 0);
        NewDatabaseRequest req = format == FileFormat.Ace2007
            ? NewDatabaseRequest.Accdb(sortOrder, codePage, FixedTs)
            : NewDatabaseRequest.Jet4Mdb(sortOrder, codePage, FixedTs);
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(req, D);

        using var s = new EncryptedMemorySession(empty, sortOrder);
        SchemaOutcome created = s.Writer().CreateTable(
            s.Workspace,
            new CreateTableRequest(
                "T",
                [new NewField("ID", NewFieldType.Long), new NewField("W", NewFieldType.Text, Size: 30)],
                SchemaRoute.Sql,
                Indexes: [new NewIndex("PK_T", ["ID"], PrimaryKey: true)]),
            dateCreateBits: req.CreationDateBits,
            dateUpdateBits: req.CreationDateBits);
        Assert.True(created.Succeeded, $"{created.Refused} {created.Accepted}");
        s.Close();

        SchemaOutcome ixCreated = s.Writer().CreateIndex(
            s.Workspace,
            new CreateIndexRequest("T", new NewIndex("IX_W", ["W"], PrimaryKey: false), SchemaRoute.Sql),
            req.CreationDateBits);
        Assert.True(ixCreated.Succeeded, $"{ixCreated.Refused} {ixCreated.Accepted}");
        s.Close();

        TableDefinition def = DecodeTableDef(s, "T");
        using MutationSemantics sem = MutationSemantics.Compile("T", def, null, NoRules.Instance, D.IndexDescriptor);
        var ctx = new TableEditContext(sem, new StoredUniqueProbe(s.Cache, D, def, s.Pages), langId, hasRelationships: false, new TableFootprints(s.Cache, D, def, s.Pages));
        using (TableCursor cur = TableCursor.Open(new PageSource(s.Cache), D, def, s.Pages, 0, out _)!)
        using (var frame = new EditFrame(ctx, cur, s.Workspace))
        {
            for (int i = 0; i < values.Length; i++)
            {
                Assert.True(frame.AddNew().Succeeded);
                Assert.True(frame.AssignNative(def.Columns[0], new NativeValue(NativeKind.Long) { Integer = i + 1 }).Succeeded);
                Assert.True(frame.AssignNative(def.Columns[1], new NativeValue(NativeKind.Text) { Text = values[i] }).Succeeded);
                UpdateOutcome upd = frame.Update();
                Assert.True(upd.Succeeded, $"{upd.Error} {upd.Detail}");
            }
        }
        s.Close();

        // Verify IX_W scan order and Seek("=").
        TableDefinition finalDef = DecodeTableDef(s, "T");
        using (TableCursor scan = TableCursor.Open(new PageSource(s.Cache), D, finalDef, s.Pages, 0, out _)!)
        {
            Assert.Equal(IndexRefusal.None, scan.SetIndex("IX_W"));
            var actualOrder = new List<int>();
            for (MoveOutcome m = scan.MoveFirst(); m == MoveOutcome.Moved; m = scan.MoveNext())
            {
                actualOrder.Add((int)scan.Read(finalDef.Columns[0]).Value.Integer);
            }
            Assert.Equal(expectedIdOrder, actualOrder);

            Assert.Equal(IndexRefusal.None, scan.Seek(SeekOperator.Equal, [new SeekKey(KeyValue.OfText(seekTarget.AsMemory()))], out bool found));
            Assert.True(found);
            Assert.Equal(expectedSeekId, (int)scan.Read(finalDef.Columns[0]).Value.Integer);
        }

        // Verify DatabaseCollation (SQL ORDER BY W, ID) matches the exact ACE 16 row order.
        DatabaseCollation? collation = DatabaseCollation.For(sortOrder);
        Assert.NotNull(collation);
        int[] collationOrder =
        [
            .. Enumerable.Range(0, values.Length)
                .OrderBy(i => values[i], Comparer<string>.Create((a, b) => collation!.Compare(a, b)))
                .ThenBy(i => i)
                .Select(i => i + 1),
        ];
        Assert.Equal(expectedIdOrder, collationOrder);

        // Strict standalone verification must produce 0 findings.
        NativeImageReport report = NativeImageInspector.VerifyStandalone(s.Snapshot(), D, NativeImageInspectionOptions.Strict);
        Assert.True(report.IsValid, string.Join("; ", report.Findings.Select(f => $"{f.Code}@{f.Path}: {f.Message}")));
        Assert.Empty(report.Findings);
    }

    [Theory]
    [InlineData("after-gen-accdb", "loc-0409-gen.accdb", "after-cmp-fi", "cmp-gen-to-fi.accdb", FileFormat.Ace2007, 1035, 1252)]
    [InlineData("after-gen-accdb", "loc-0409-gen.accdb", "after-cmp-sl", "cmp-gen-to-sl.accdb", FileFormat.Ace2007, 1060, 1250)]
    [InlineData("after-gen-accdb", "loc-0409-gen.accdb", "after-cmp-he", "cmp-gen-to-he.accdb", FileFormat.Ace2007, 1037, 1255)]
    [InlineData("after-gen-mdb", "loc-0409-gen.mdb", "after-cmp-sl-mdb", "cmp-gen-to-sl.mdb", FileFormat.Jet4, 1060, 1250)]
    public void CompactDatabase_locale_conversions_match_ace16_with_zero_findings(
        string srcPoint, string srcFile,
        string dstPoint, string dstFile,
        FileFormat format, ushort targetLangId, ushort targetCodePage)
    {
        byte[] srcImage = ReadSnapshotBytes(R101LocalesPath, srcPoint, srcFile);
        byte[] aceDst = ReadSnapshotBytes(R101LocalesPath, dstPoint, dstFile);

        var targetSort = new TextSortOrder(targetLangId, 0, 0);
        CompactResult compacted = DatabaseCompactor.Compact(
            srcImage,
            new CompactRequest(format, TargetSortOrder: targetSort, TargetCodePage: targetCodePage),
            D);
        Assert.True(compacted.Succeeded, $"{compacted.FailureKind} {compacted.NotModelledTag} {compacted.Detail}");

        NativeImageVerdict cmp = NativeImageComparison.Compare(aceDst, compacted.Image!, D, options: NativeImageInspectionOptions.Strict);
        Assert.Equal(ComparisonStatus.Matched, cmp.Status);
        Assert.Empty(cmp.Findings);
    }

    [Fact]
    public void CompactDatabase_refuses_unrecorded_locale_conversions_as_NotModelled_SortOrder()
    {
        byte[] genAccdb = ReadSnapshotBytes(R101LocalesPath, "after-gen-accdb", "loc-0409-gen.accdb");
        byte[] genMdb = ReadSnapshotBytes(R101LocalesPath, "after-gen-mdb", "loc-0409-gen.mdb");

        // Finnish & Hebrew compact are recorded on ACCDB only -> Jet 4 MDB and Ace2010 stay refused.
        CompactResult fiMdb = DatabaseCompactor.Compact(genMdb, new CompactRequest(FileFormat.Jet4, TargetSortOrder: NewDatabaseRequest.FinnishSort, TargetCodePage: 1252), D);
        Assert.Equal("NotModelled.SortOrder", fiMdb.NotModelledTag);

        CompactResult heMdb = DatabaseCompactor.Compact(genMdb, new CompactRequest(FileFormat.Jet4, TargetSortOrder: NewDatabaseRequest.HebrewSort, TargetCodePage: 1255), D);
        Assert.Equal("NotModelled.SortOrder", heMdb.NotModelledTag);

        // Shared TryResolveCompactTargetCodePage(FileFormat, ...) enforces the same format gate for ConservativeRepairer.
        Assert.True(NewDatabaseRequest.TryResolveCompactTargetCodePage(FileFormat.Ace2007, NewDatabaseRequest.FinnishSort, 1252, out _));
        Assert.True(NewDatabaseRequest.TryResolveCompactTargetCodePage(FileFormat.Ace2007, NewDatabaseRequest.HebrewSort, 1255, out _));
        Assert.True(NewDatabaseRequest.TryResolveCompactTargetCodePage(FileFormat.Ace2007, NewDatabaseRequest.SlovenianSort, 1250, out _));
        Assert.True(NewDatabaseRequest.TryResolveCompactTargetCodePage(FileFormat.Jet4, NewDatabaseRequest.SlovenianSort, 1250, out _));
        Assert.False(NewDatabaseRequest.TryResolveCompactTargetCodePage(FileFormat.Jet4, NewDatabaseRequest.FinnishSort, 1252, out _));
        Assert.False(NewDatabaseRequest.TryResolveCompactTargetCodePage(FileFormat.Jet4, NewDatabaseRequest.HebrewSort, 1255, out _));
        Assert.False(NewDatabaseRequest.TryResolveCompactTargetCodePage(FileFormat.Ace2010, NewDatabaseRequest.FinnishSort, 1252, out _));
        Assert.False(NewDatabaseRequest.TryResolveCompactTargetCodePage(FileFormat.Ace2010, NewDatabaseRequest.HebrewSort, 1255, out _));
        Assert.False(NewDatabaseRequest.TryResolveCompactTargetCodePage(FileFormat.Ace2010, NewDatabaseRequest.SlovenianSort, 1250, out _));

        // Gate 4 Finding #2: damaged Jet 4 MDB with Finnish (0x040B) or Hebrew (0x040D) stays refused in ConservativeRepairer.
        foreach ((string pt, string fn) in new[] { ("after-fi-mdb", "loc-040b-fi.mdb"), ("after-he-mdb", "loc-040d-he.mdb") })
        {
            byte[] damaged = [.. ReadSnapshotBytes(R101LocalesPath, pt, fn)];
            // Flip an entry on page 22 (IX_W leaf) so DamageClassifier routes through Salvage instead of clean Compact.
            damaged[(22 * D.PageSize) + 0x1E1] ^= 0x01;
            ConservativeRepairResult rep = ConservativeRepairer.Salvage(damaged, RepairPolicy.Default, D);
            Assert.Null(rep.DestinationImage);
            Assert.Equal(RepairStatus.UnsupportedCapability, rep.Manifest.Status);
            Assert.Equal("NotModelled.SortOrder", rep.Manifest.NotModelledTag);
        }

        // Gate 4 Finding #3: Korean 0x0412 logical index insertion admits pairs separated on recorded Korean chars
        // (IX_W vs PK_T) while refusing pairs whose comparison reaches unwitnessed ASCII letters (IX_v vs IX_w, IX_f vs IX_g).
        NewDatabaseRequest koReq = NewDatabaseRequest.Accdb(NewDatabaseRequest.KoreanSort, 949, FixedTs);
        using (var koSession = new EncryptedMemorySession(NewDatabaseSynthesizer.SynthesizeImage(koReq, D), NewDatabaseRequest.KoreanSort))
        {
            SchemaOutcome tCreated = koSession.Writer().CreateTable(
                koSession.Workspace,
                new CreateTableRequest(
                    "T",
                    [new NewField("ID", NewFieldType.Long), new NewField("W", NewFieldType.Text, Size: 30)],
                    SchemaRoute.Sql,
                    Indexes: [new NewIndex("PK_T", ["ID"], PrimaryKey: true)]),
                dateCreateBits: koReq.CreationDateBits,
                dateUpdateBits: koReq.CreationDateBits);
            Assert.True(tCreated.Succeeded);
            koSession.Close();

            SchemaOutcome ixW = koSession.Writer().CreateIndex(
                koSession.Workspace,
                new CreateIndexRequest("T", new NewIndex("IX_W", ["W"], PrimaryKey: false), SchemaRoute.Sql),
                koReq.CreationDateBits);
            Assert.True(ixW.Succeeded);
            koSession.Close();

            SchemaOutcome ixV = koSession.Writer().CreateIndex(
                koSession.Workspace,
                new CreateIndexRequest("T", new NewIndex("IX_v", ["W"], PrimaryKey: false), SchemaRoute.Sql),
                koReq.CreationDateBits);
            Assert.False(ixV.Succeeded);
            Assert.NotNull(ixV.Refused?.NotWritten);
        }

        // Arabic, Thai, Chinese Simplified, Korean compact targets are not recorded -> refused.
        foreach ((TextSortOrder sort, ushort cp) in new[]
        {
            (NewDatabaseRequest.ArabicSort, (ushort)1256),
            (NewDatabaseRequest.ThaiSort, (ushort)874),
            (NewDatabaseRequest.ChineseSimplifiedSort, (ushort)936),
            (NewDatabaseRequest.KoreanSort, (ushort)949),
        })
        {
            CompactResult res = DatabaseCompactor.Compact(genAccdb, new CompactRequest(FileFormat.Ace2007, TargetSortOrder: sort, TargetCodePage: cp), D);
            Assert.Equal("NotModelled.SortOrder", res.NotModelledTag);
        }
    }

    // -------------------------------------------------------------------------
    // Deliverable 2: r-q101 0-byte NativeTypes.Ole inline LV header (ac0e9be10d.a1 page 45)
    // -------------------------------------------------------------------------

    [Fact]
    public void Zero_byte_ole_writes_exact_12_byte_inline_header_on_accdb_and_stays_refused_on_mdb()
    {
        byte[] afterPart1 = ReadSnapshotBytes(R101OlePath, "after-part1-appendchunk", "q101-p2-ado-bin.accdb");
        byte[] afterPart2 = ReadSnapshotBytes(R101OlePath, "after-part2-binary-cursor", "q101-p2-ado-bin.accdb");

        // 1. Direct FieldEncoder check: exact 12-byte inline LV header 00 00 00 80 00 00 00 00 00 00 00 00.
        var oleCol = new ColumnDescriptor
        {
            Name = "LBin",
            TypeCode = NativeTypes.Ole,
            PhysicalNumber = 3,
            VariableIndex = 1,
            ColumnId = 3,
            TypeInfo = 0,
            Flags = 0,
            ExtendedFlags = 0,
            FixedOffset = 0,
            Length = 0,
            IsFixed = false,
        };
        Assert.True(FieldEncoder.TryEncodeVariable(new NativeValue(NativeKind.LongBinary) { Bytes = [] }, oleCol, D, out byte[]? encoded, out string? encFail), encFail);
        Assert.Equal(new byte[] { 0x00, 0x00, 0x00, 0x80, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 }, encoded);

        // 2. Replay ac0e9be10d.a1 Part 2 final state from after-part1-appendchunk:
        //    Row 1: Bin16=a1a2a3a4 (zero-padded 16B), VBin=Null, LBin=99887766
        //    Row 2: Bin16=Null, VBin=Null, LBin=0-byte non-null (allowEmptyLongBinary: true)
        //    Row 3: Bin16=Null, VBin=Null, LBin=Null
        using var s = new EncryptedMemorySession(afterPart1, NewDatabaseRequest.GeneralLegacySort);
        TableDefinition def = DecodeTableDef(s, "T");
        using MutationSemantics sem = MutationSemantics.Compile("T", def, null, NoRules.Instance, D.IndexDescriptor);
        var ctx = new TableEditContext(sem, new StoredUniqueProbe(s.Cache, D, def, s.Pages), 1033, hasRelationships: false, new TableFootprints(s.Cache, D, def, s.Pages));
        var cleanup = new List<OwnedVariant>();
        try
        {
            using TableCursor cur = TableCursor.Open(new PageSource(s.Cache), D, def, s.Pages, 0, out _)!;
            using var frame = new EditFrame(ctx, cur, s.Workspace);

            Assert.Equal(MoveOutcome.Moved, cur.MoveFirst());
            Assert.Equal(1L, cur.Read(def.Columns[0]).Value.Integer);
            Assert.True(frame.Edit().Succeeded);
            Assert.True(frame.Assign(def.Columns[1], MakeByteArray([0xA1, 0xA2, 0xA3, 0xA4], cleanup)).Succeeded);
            Assert.True(frame.Assign(def.Columns[2], new NativeVariant { Vt = (ushort)VarType.Null }).Succeeded);
            Assert.True(frame.Assign(def.Columns[3], MakeByteArray([0x99, 0x88, 0x77, 0x66], cleanup)).Succeeded);
            UpdateOutcome u1 = frame.Update();
            Assert.True(u1.Succeeded, $"{u1.Error} {u1.Detail}");

            Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
            Assert.Equal(2L, cur.Read(def.Columns[0]).Value.Integer);
            Assert.True(frame.Edit().Succeeded);
            Assert.True(frame.Assign(def.Columns[3], MakeByteArray([], cleanup), allowEmptyLongBinary: true).Succeeded);
            UpdateOutcome u2 = frame.Update();
            Assert.True(u2.Succeeded, $"{u2.Error} {u2.Detail}");

            Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
            Assert.Equal(3L, cur.Read(def.Columns[0]).Value.Integer);
            Assert.True(frame.Edit().Succeeded);
            Assert.True(frame.Assign(def.Columns[1], new NativeVariant { Vt = (ushort)VarType.Null }).Succeeded);
            Assert.True(frame.Assign(def.Columns[2], new NativeVariant { Vt = (ushort)VarType.Null }).Succeeded);
            Assert.True(frame.Assign(def.Columns[3], new NativeVariant { Vt = (ushort)VarType.Null }).Succeeded);
            UpdateOutcome u3 = frame.Update();
            Assert.True(u3.Succeeded, $"{u3.Error} {u3.Detail}");
        }
        finally
        {
            foreach (OwnedVariant ov in cleanup) ov.Dispose();
        }
        s.Close();

        // Read back Row 2: non-null 0-byte LongBinary.
        using (TableCursor verify = TableCursor.Open(new PageSource(s.Cache), D, def, s.Pages, 0, out _)!)
        {
            Assert.Equal(MoveOutcome.Moved, verify.MoveFirst());
            Assert.Equal(MoveOutcome.Moved, verify.MoveNext());
            Assert.Equal(2L, verify.Read(def.Columns[0]).Value.Integer);
            var lbin = verify.Read(def.Columns[3]);
            Assert.Equal(NativeKind.LongBinary, lbin.Value.Kind);
            Assert.NotNull(lbin.Value.Bytes);
            Assert.Empty(lbin.Value.Bytes!);
        }

        // Exact 0-finding NativeImageComparison parity against ACE 16's after-part2-binary-cursor!
        NativeImageVerdict cmp = NativeImageComparison.Compare(afterPart2, s.Snapshot(), D, options: NativeImageInspectionOptions.Strict);
        Assert.Equal(ComparisonStatus.Matched, cmp.Status);
        Assert.Empty(cmp.Findings);

        // 3. Negative boundary: Jet 4 MDB keeps 0-byte non-null OLE honestly refused (NotModelled.Edit.Publication).
        byte[] emptyMdb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.Jet4MdbGeneral(FixedTs), D);
        using var mdbSession = new EncryptedMemorySession(emptyMdb, NewDatabaseRequest.GeneralLegacySort);
        SchemaOutcome mdbCreated = mdbSession.Writer().CreateTable(
            mdbSession.Workspace,
            new CreateTableRequest(
                "TM",
                [new NewField("ID", NewFieldType.Long), new NewField("LBin", NewFieldType.Ole)],
                SchemaRoute.Sql,
                Indexes: [new NewIndex("PK_TM", ["ID"], PrimaryKey: true)]),
            dateCreateBits: 0x40E6A2B93C4A6224UL,
            dateUpdateBits: 0x40E6A2B93C4A6224UL);
        Assert.True(mdbCreated.Succeeded);
        mdbSession.Close();

        TableDefinition mDef = DecodeTableDef(mdbSession, "TM");
        using MutationSemantics mSem = MutationSemantics.Compile("TM", mDef, null, NoRules.Instance, D.IndexDescriptor);
        var mCtx = new TableEditContext(mSem, new StoredUniqueProbe(mdbSession.Cache, D, mDef, mdbSession.Pages), 1033, hasRelationships: false, new TableFootprints(mdbSession.Cache, D, mDef, mdbSession.Pages));
        var mCleanup = new List<OwnedVariant>();
        try
        {
            using TableCursor mCur = TableCursor.Open(new PageSource(mdbSession.Cache), D, mDef, mdbSession.Pages, 0, out _)!;
            using var mFrame = new EditFrame(mCtx, mCur, mdbSession.Workspace);
            Assert.True(mFrame.AddNew().Succeeded);
            Assert.True(mFrame.AssignNative(mDef.Columns[0], new NativeValue(NativeKind.Long) { Integer = 1 }).Succeeded);
            Assert.True(mFrame.Assign(mDef.Columns[1], MakeByteArray([], mCleanup), allowEmptyLongBinary: true).Succeeded);
            UpdateOutcome mUpd = mFrame.Update();
            Assert.False(mUpd.Succeeded);
            Assert.Equal(MutationOpen.Publication, mUpd.Open);
            Assert.Contains("MDB", mUpd.Detail, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            foreach (OwnedVariant ov in mCleanup) ov.Dispose();
        }
    }

    // -------------------------------------------------------------------------
    // Deliverable 3: r-q102 DatabasePasswordService + fragmented CompactDatabase
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("accdb-pwd-initial", "accdb-pwd-20char", "accdb-pwd-pw1", "accdb-pwd-pw2", "accdb-pwd-cleared", "q102-p4-pwd.accdb")]
    [InlineData("mdb-pwd-initial", "mdb-pwd-20char", "mdb-pwd-pw1", "mdb-pwd-pw2", "mdb-pwd-cleared", "q102-p4-pwd.mdb")]
    public void Password_roundtrip_and_guards_match_ace16_r_q102_accdb_and_mdb(
        string initialLabel, string p20Label, string pw1Label, string pw2Label, string clearedLabel, string fileName)
    {
        byte[] aceInitial = ReadSnapshotBytes(R102PwdFragPath, initialLabel, fileName);
        byte[] ace20 = ReadSnapshotBytes(R102PwdFragPath, p20Label, fileName);
        byte[] acePw1 = ReadSnapshotBytes(R102PwdFragPath, pw1Label, fileName);
        byte[] acePw2 = ReadSnapshotBytes(R102PwdFragPath, pw2Label, fileName);
        byte[] aceCleared = ReadSnapshotBytes(R102PwdFragPath, clearedLabel, fileName);

        using var s = new EncryptedMemorySession(aceInitial, NewDatabaseRequest.GeneralLegacySort);

        CatalogSnapshot cat = CatalogBootstrap.Open(s.Cache, D, s.Pages, out _, readProperties: true)!;

        // Shared open -> 3621; Read-only -> 3027; wrong old password -> 3031; 21-char password -> 3031.
        Assert.Equal(3621, DatabasePasswordService.ChangePassword(s.Cache, s.Workspace, cat, s.Pages, D, readOnly: false, exclusiveSession: false, "", "pw1", encryptedFile: s.EncryptedFile).ErrorNumber);
        Assert.Equal(3027, DatabasePasswordService.ChangePassword(s.Cache, s.Workspace, cat, s.Pages, D, readOnly: true, exclusiveSession: true, "", "pw1", encryptedFile: s.EncryptedFile).ErrorNumber);
        Assert.Equal(3031, DatabasePasswordService.ChangePassword(s.Cache, s.Workspace, cat, s.Pages, D, readOnly: false, exclusiveSession: true, "wrong", "pw1", encryptedFile: s.EncryptedFile).ErrorNumber);
        Assert.Equal(3031, DatabasePasswordService.ChangePassword(s.Cache, s.Workspace, cat, s.Pages, D, readOnly: false, exclusiveSession: true, "", "123456789012345678901", encryptedFile: s.EncryptedFile).ErrorNumber);

        // 1. "" -> 20-char max password
        const string maxPwd = "12345678901234567890";
        NewPasswordOutcome r20 = DatabasePasswordService.ChangePassword(s.Cache, s.Workspace, cat, s.Pages, D, readOnly: false, exclusiveSession: true, "", maxPwd, encryptedFile: s.EncryptedFile);
        Assert.True(r20.Succeeded, r20.NotModelledDetail ?? r20.ErrorDescription ?? r20.Accepted.Detail);
        s.Close();
        AssertMatched(ace20, s.Snapshot(), maxPwd);

        // 2. 20-char -> "" -> "pw1"
        cat = CatalogBootstrap.Open(s.Cache, D, s.Pages, out _, readProperties: true)!;
        NewPasswordOutcome rClr20 = DatabasePasswordService.ChangePassword(s.Cache, s.Workspace, cat, s.Pages, D, readOnly: false, exclusiveSession: true, maxPwd, "", encryptedFile: s.EncryptedFile);
        Assert.True(rClr20.Succeeded, rClr20.NotModelledDetail ?? rClr20.ErrorDescription ?? rClr20.Accepted.Detail);
        s.Close();

        cat = CatalogBootstrap.Open(s.Cache, D, s.Pages, out _, readProperties: true)!;
        NewPasswordOutcome rPw1 = DatabasePasswordService.ChangePassword(s.Cache, s.Workspace, cat, s.Pages, D, readOnly: false, exclusiveSession: true, "", "pw1", encryptedFile: s.EncryptedFile);
        Assert.True(rPw1.Succeeded, rPw1.NotModelledDetail ?? rPw1.ErrorDescription ?? rPw1.Accepted.Detail);
        s.Close();
        AssertMatched(acePw1, s.Snapshot(), "pw1");

        // Wrong old password against protected DB -> 3031.
        cat = CatalogBootstrap.Open(s.Cache, D, s.Pages, out _, readProperties: true)!;
        Assert.Equal(3031, DatabasePasswordService.ChangePassword(s.Cache, s.Workspace, cat, s.Pages, D, readOnly: false, exclusiveSession: true, "bad", "pw2", encryptedFile: s.EncryptedFile).ErrorNumber);

        // 3. "pw1" -> "pw2"
        NewPasswordOutcome rPw2 = DatabasePasswordService.ChangePassword(s.Cache, s.Workspace, cat, s.Pages, D, readOnly: false, exclusiveSession: true, "pw1", "pw2", encryptedFile: s.EncryptedFile);
        Assert.True(rPw2.Succeeded, rPw2.NotModelledDetail ?? rPw2.ErrorDescription ?? rPw2.Accepted.Detail);
        s.Close();
        AssertMatched(acePw2, s.Snapshot(), "pw2");

        // 4. "pw2" -> ""
        cat = CatalogBootstrap.Open(s.Cache, D, s.Pages, out _, readProperties: true)!;
        NewPasswordOutcome rCleared = DatabasePasswordService.ChangePassword(s.Cache, s.Workspace, cat, s.Pages, D, readOnly: false, exclusiveSession: true, "pw2", "", encryptedFile: s.EncryptedFile);
        Assert.True(rCleared.Succeeded, rCleared.NotModelledDetail ?? rCleared.ErrorDescription ?? rCleared.Accepted.Detail);
        s.Close();
        AssertMatched(aceCleared, s.Snapshot(), password: null);
    }

    [Theory]
    [InlineData("accdb-frag-before-compact", "q102-p4-frag.accdb", "accdb-frag-after-compact", "q102-p4-frag-compacted.accdb", FileFormat.Ace2007, 466, 137)]
    [InlineData("mdb-frag-before-compact", "q102-p4-frag.mdb", "mdb-frag-after-compact", "q102-p4-frag-compacted.mdb", FileFormat.Jet4, 443, 114)]
    public void CompactDatabase_fragmented_multi_extent_accdb_and_mdb_match_ace16_with_zero_findings(
        string beforeLabel, string beforeFile,
        string afterLabel, string afterFile,
        FileFormat format, int expectedBeforePages, int aceAfterPages)
    {
        byte[] before = ReadSnapshotBytes(R102PwdFragPath, beforeLabel, beforeFile);
        byte[] aceAfter = ReadSnapshotBytes(R102PwdFragPath, afterLabel, afterFile);

        Assert.Equal(expectedBeforePages, before.Length / D.PageSize);
        Assert.Equal(aceAfterPages, aceAfter.Length / D.PageSize);

        CompactResult compacted = DatabaseCompactor.Compact(before, new CompactRequest(format), D);
        Assert.True(compacted.Succeeded, $"{compacted.FailureKind} {compacted.NotModelledTag} {compacted.Detail}");

        int ourAfterPages = compacted.Image!.Length / D.PageSize;
        Assert.True(ourAfterPages < expectedBeforePages / 2, $"Expected significant page shrinkage from {expectedBeforePages}, got {ourAfterPages}");

        // Exact 0-finding NativeImageComparison parity against ACE 16's compacted snapshot!
        NativeImageVerdict cmp = NativeImageComparison.Compare(aceAfter, compacted.Image!, D, options: NativeImageInspectionOptions.Strict);
        Assert.Equal(ComparisonStatus.Matched, cmp.Status);
        Assert.Empty(cmp.Findings);

        // Verify surviving rows, 2204-char LVAL Memos, and IX_FragA_K Seek("=", "KA-051") -> ID=51.
        using var s = new EncryptedMemorySession(compacted.Image!, NewDatabaseRequest.GeneralLegacySort);
        TableDefinition fragA = DecodeTableDef(s, "FragA");
        TableDefinition fragB = DecodeTableDef(s, "FragB");

        using (TableCursor curA = TableCursor.Open(new PageSource(s.Cache), D, fragA, s.Pages, 0, out _)!)
        {
            Assert.Equal(IndexRefusal.None, curA.SetIndex("IX_FragA_K"));
            int countA = 0;
            int totalBodyLen = 0;
            for (MoveOutcome m = curA.MoveFirst(); m == MoveOutcome.Moved; m = curA.MoveNext())
            {
                countA++;
                string body = curA.Read(fragA.Columns[3]).Value.Text!;
                Assert.Equal(2204, body.Length);
                totalBodyLen += body.Length;
            }
            Assert.Equal(20, countA);
            Assert.Equal(44080, totalBodyLen);

            Assert.Equal(IndexRefusal.None, curA.Seek(SeekOperator.Equal, [new SeekKey(KeyValue.OfText("KA-051".AsMemory()))], out bool found51));
            Assert.True(found51);
            Assert.Equal(51L, curA.Read(fragA.Columns[0]).Value.Integer);
            string body51 = curA.Read(fragA.Columns[3]).Value.Text!;
            Assert.StartsWith("cccc", body51, StringComparison.Ordinal);
            Assert.EndsWith("-051", body51, StringComparison.Ordinal);
        }

        using (TableCursor curB = TableCursor.Open(new PageSource(s.Cache), D, fragB, s.Pages, 0, out _)!)
        {
            int countB = 0;
            int totalMemoLen = 0;
            for (MoveOutcome m = curB.MoveFirst(); m == MoveOutcome.Moved; m = curB.MoveNext())
            {
                countB++;
                string memo = curB.Read(fragB.Columns[2]).Value.Text!;
                Assert.Equal(2204, memo.Length);
                totalMemoLen += memo.Length;
            }
            Assert.Equal(20, countB);
            Assert.Equal(44080, totalMemoLen);
        }
    }

    private static void AssertMatched(byte[] oracle, byte[] candidate, string? password)
    {
        NativeImageInspectionOptions opts = password is null
            ? NativeImageInspectionOptions.Strict
            : NativeImageInspectionOptions.Strict with { Passwords = [password] };
        NativeImageVerdict cmp = NativeImageComparison.Compare(oracle, candidate, D, options: opts);
        Assert.True(
            cmp.Status == ComparisonStatus.Matched && cmp.Findings.Count == 0,
            $"Status={cmp.Status}; findings: " + string.Join("; ", cmp.Findings.Select(f => $"{f.Severity}:{f.Code}@{f.Path}: {f.Message}")));
    }

    private static NativeVariant MakeByteArray(byte[] data, List<OwnedVariant> cleanup)
    {
        nint psa = SafeArrays.Create(VarType.UI1, (0, data.Length));
        if (data.Length > 0)
        {
            byte* p = (byte*)SafeArrays.ElementPointer(psa, 0);
            for (int i = 0; i < data.Length; i++) p[i] = data[i];
        }
        OwnedVariant owned = OwnedVariant.TakeArray(psa, VarType.UI1);
        cleanup.Add(owned);
        return *owned.Pointer;
    }

    private static TableDefinition DecodeTableDef(EncryptedMemorySession s, string tableName)
    {
        CatalogSnapshot cat = CatalogBootstrap.Open(s.Cache, D, s.Pages, out _, readProperties: true)!;
        CatalogEntry entry = cat.Entries.Single(e => string.Equals(e.Name, tableName, StringComparison.OrdinalIgnoreCase));
        TableDefSegmentView view = TableDefSegmentView.Open((uint)entry.Id, pg =>
        {
            using PagePin? p = s.Cache.Pin(pg).Pin;
            return p?.Bytes.ToArray();
        }, D, (int)s.Pages, out _)!;
        return TableDefDecoder.Decode(view, (uint)entry.Id, D, out _)!;
    }

    private static byte[] ReadSnapshotBytes(string recordRelPath, string pointName, string fileName)
    {
        string fullPath = Path.Combine(RepoRoot(), recordRelPath.Replace('/', Path.DirectorySeparatorChar));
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
        throw new InvalidOperationException($"Snapshot {pointName}/{fileName} not found in {recordRelPath}");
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

    private sealed class NoRules : IMutationRuleBinder
    {
        public static NoRules Instance { get; } = new();
        public IFieldDefault? BindDefault(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted) { notAdmitted = null; return null; }
        public IMutationRule? BindFieldRule(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted) { notAdmitted = null; return null; }
        public IMutationRule? BindTableRule(TableDefinition table, string text, out string? notAdmitted) { notAdmitted = null; return null; }
    }

    private sealed class EncryptedMemorySession : IPublicationTarget, IDisposable
    {
        private readonly MemoryDatabaseFile _mem;
        private readonly TextSortOrder _sortOrder;
        public EncryptedDatabaseFile EncryptedFile { get; }
        public PageCache Cache { get; }
        public TransactionCoordinator Workspace { get; }
        public ulong Pages { get; private set; }

        public EncryptedMemorySession(byte[] image, TextSortOrder sortOrder)
        {
            _mem = new MemoryDatabaseFile([.. image], D.PageSize);
            _sortOrder = sortOrder;
            EncryptedFile = new EncryptedDatabaseFile(_mem, _mem, D.PageSize, IdentityFormatPageCipher.Instance);
            Cache = new PageCache(EncryptedFile, _mem.Incarnation, D.PageSize, 512);
            Pages = _mem.PageCount;
            Workspace = new TransactionCoordinator(new LockerId(1)) { Publisher = this, Clock = static () => TimeSpan.Zero };
        }

        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            failure = null;
            return EncryptedFile;
        }

        public SchemaWriter Writer()
        {
            Pages = Math.Max(Pages, Math.Max(_mem.PageCount, Cache.KnownExtentPages));
            CatalogSnapshot cat = CatalogBootstrap.Open(Cache, D, Pages, out CatalogFailure? fail, readProperties: true)!;
            Assert.True(cat is not null, fail?.Detail);
            return new SchemaWriter(Cache, D, cat, Pages, _sortOrder);
        }

        public void Close()
        {
            if (Workspace.NeedsCloseCommit(Cache))
            {
                Assert.Equal(MutationOpen.None, Workspace.PublishCloseCommit(Cache).Open);
            }
            Pages = Math.Max(Pages, Math.Max(_mem.PageCount, Cache.KnownExtentPages));
        }

        public byte[] Snapshot() => _mem.Snapshot();

        public void Dispose() => _mem.Dispose();
    }
}
