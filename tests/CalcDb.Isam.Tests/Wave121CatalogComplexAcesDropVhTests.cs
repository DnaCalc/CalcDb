using System.Buffers.Binary;
using System.IO.Compression;
using CalcDb.Catalog;
using CalcDb.Catalog.Repair;
using CalcDb.Corpus;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;

namespace CalcDb.Isam.Tests;

/// <summary>
/// Wave 121 Track 1 regression tests covering:
/// <list type="bullet">
///   <item><b>Bundle 1 (CP33 <c>SchemaExtraAce</c>, Agile <c>DefaultAdminSecurity.Keystream</c>, <c>CompileAppendComplexField</c> <c>MaxColumns</c>):</b>
///     ACE 16 <c>MSysACEs.FInheritable</c> parity (<c>true</c> on <c>f_*</c> hidden complex/VersionHistory flat tables,
///     <c>false</c> on <c>MSysComplexTypeVH_*</c> type tables) verified via <see cref="NativeImageComparison.Compare"/>
///     against sealed ACE 16 artifacts (<c>evidence/r-cplx-rebuild/create-cx-types</c>,
///     <c>evidence/r-cplx-rebuild/create-cx-attach</c>, <c>evidence/r-fix-cat-txn/create-cx-history-accdb</c>);
///     <see cref="DefaultAdminSecurity.Keystream"/> Agile empty-password <c>dayMask</c> restoration;
///     <c>CompileAppendComplexField</c> / <c>TryValidateAppendSchemaState</c> <c>MaxColumns</c> and <c>&gt;= 255</c> guards.</item>
///   <item><b>Bundle 2 (<c>BUG-CRB-107</c>):</b>
///     <see cref="SchemaWriter.DropTable"/> multi-segment <c>TableDef</c> refusal (<c>NotModelled.DropMultiSegmentTableDef</c>),
///     type-1 (<c>0x01</c>) <c>FreeMap</c> refusal on table and LVAL <c>FreeMap</c> (<c>NotModelled.DropType1FreeMap</c>),
///     <c>complexBackingTables</c> <c>TryReadTableLvProp</c> validation (admitting ACE 16's 65-byte <c>SingleRow</c>
///     <c>ColumnValues</c> <c>LvProp</c> on Attachment flat tables while refusing chained or non-<c>ColumnValues</c>
///     <c>LvProp</c> before mutation), <see cref="ConservativeRepairer"/> <c>MSysComplexColumns</c> filtering on suppressed
///     <c>ComplexTypeObjectID</c>, <see cref="DatabaseCompactor.Compact"/> ACCDB-to-Jet-4 refusal on orphaned
///     <c>MSysComplexTypeVH_*</c> (<c>NotModelled.CompactOrphanComplexBackingToJet4</c>), and
///     <see cref="CatalogObjectClassifier.IsRestrictedComplexSystemTableName"/>.</item>
/// </list>
/// </summary>
public sealed class Wave121CatalogComplexAcesDropVhTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly DateTime FixedTimestamp = new(2026, 12, 17, 10, 0, 0, DateTimeKind.Unspecified);
    private static readonly ulong FixedTsBits = BitConverter.DoubleToUInt64Bits(FixedTimestamp.ToOADate());

    private static string FindRepoRoot()
    {
        string dir = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(dir, "CalcDb.slnx")))
        {
            dir = Path.GetDirectoryName(dir)!;
        }
        return dir;
    }

    private static byte[] LoadArtifactBySha(string sha256)
    {
        string gzPath = Path.Combine(FindRepoRoot(), "evidence", "artifacts", sha256 + ".gz");
        using FileStream fs = File.OpenRead(gzPath);
        using var gz = new GZipStream(fs, CompressionMode.Decompress);
        using var ms = new MemoryStream();
        gz.CopyTo(ms);
        return ms.ToArray();
    }

    private sealed class MemorySession : IPublicationTarget, IDisposable
    {
        public MemoryDatabaseFile File { get; }
        public PageCache Cache { get; }
        public TransactionCoordinator Workspace { get; }
        public ulong Pages { get; private set; }

        public MemorySession(byte[] startBytes)
        {
            File = new MemoryDatabaseFile([.. startBytes], D.PageSize);
            Cache = new PageCache(File, File.Incarnation, D.PageSize, 256);
            Pages = File.PageCount;
            Workspace = new TransactionCoordinator(new LockerId(1))
            {
                Publisher = this,
                Clock = static () => TimeSpan.Zero,
            };
        }

        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            failure = null;
            return File;
        }

        public void SyncExtent() => Pages = Math.Max(Pages, Math.Max(File.PageCount, Cache.KnownExtentPages));

        public SchemaWriter Writer()
        {
            SyncExtent();
            CatalogSnapshot cat = CatalogBootstrap.Open(Cache, D, Pages, out CatalogFailure? fail, readProperties: true)!;
            Assert.True(cat is not null, fail?.Detail);
            return new SchemaWriter(Cache, D, cat, Pages, NewDatabaseRequest.GeneralSort);
        }

        public void Close()
        {
            if (Workspace.NeedsCloseCommit(Cache))
            {
                Assert.Equal(MutationOpen.None, Workspace.PublishCloseCommit(Cache).Open);
            }
            SyncExtent();
        }

        public byte[] Snapshot() => File.Snapshot();

        public void Dispose() => File.Dispose();
    }

    private static byte[] CreateEmptyAccdb() =>
        NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);

    private static string FailureText(SchemaOutcome outcome) =>
        outcome.Refused?.NotWritten ?? outcome.Accepted.Detail ?? $"error={outcome.Refused?.Error ?? outcome.Accepted.Error?.Number}";

    private static ReadOnlyMemory<byte>? ReadPage(PageCache cache, uint pg)
    {
        using PagePin? pin = cache.Pin(pg).Pin;
        return pin?.Bytes.ToArray();
    }

    private static void WriteComplexTableWithIdAndName(MemorySession s, string tableName, NewField? complexField = null)
    {
        SchemaOutcome created = s.Writer().CreateTable(
            s.Workspace,
            new CreateTableRequest(
                tableName,
                [new NewField("ID", NewFieldType.Counter), new NewField("Name", NewFieldType.Text, Size: 20)],
                SchemaRoute.Sql,
                [new NewIndex($"PK_{tableName}", ["ID"], PrimaryKey: true)]),
            FixedTsBits,
            FixedTsBits);
        Assert.True(created.Succeeded, FailureText(created));
        s.Close();

        if (complexField is not null)
        {
            SchemaOutcome appended = s.Writer().AddField(
                s.Workspace,
                new AddFieldRequest(tableName, complexField, SchemaRoute.Dao),
                FixedTsBits);
            Assert.True(appended.Succeeded, FailureText(appended));
            s.Close();
        }
    }

    [Fact]
    public void Complex_flat_table_MSysACEs_match_sealed_create_cx_types_artifact_with_zero_ace_findings()
    {
        // Sealed ACE 16 artifact from evidence/r-cplx-rebuild/create-cx-types/r-cplx-rebuild.create-cx-types.187b06d254.a1.json.
        byte[] oracleBytes = LoadArtifactBySha("8c339477e43749d38aab9cac9837171ce904fc5fbeb485e98944154edfa13053");

        using var s = new MemorySession(CreateEmptyAccdb());
        WriteComplexTableWithIdAndName(s, "MByte", new NewField("V", NewFieldType.ComplexByte));
        foreach (string extra in new[] { "MInteger", "MLong", "MSingle", "MDouble", "MGuid", "MDecimal", "MText" })
        {
            WriteComplexTableWithIdAndName(s, extra);
        }
        byte[] candidateBytes = s.Snapshot();

        NativeImageVerdict verdict = NativeImageComparison.Compare(oracleBytes, candidateBytes, D, maxFindings: 128);
        Assert.False(verdict.FindingsTruncated);
        List<StructuralFinding> aceFindings = [.. verdict.Findings.Where(f =>
            f.Path.Contains("MSysACEs", StringComparison.OrdinalIgnoreCase)
            || f.Code.Contains("Ace", StringComparison.OrdinalIgnoreCase))];
        Assert.Empty(aceFindings);
    }

    [Fact]
    public void Attachment_flat_table_MSysACEs_match_sealed_create_cx_attach_artifact_with_zero_ace_findings()
    {
        // Sealed ACE 16 artifact from evidence/r-cplx-rebuild/create-cx-attach/r-cplx-rebuild.create-cx-attach.43d2bea5ba.a1.json.
        byte[] oracleBytes = LoadArtifactBySha("971cacdd54cbb1bad8f9a18b022f5e0949d442fee63430a3165e9ddef5e61485");

        using var s = new MemorySession(CreateEmptyAccdb());
        WriteComplexTableWithIdAndName(s, "T", new NewField("Att", NewFieldType.Attachment));
        byte[] candidateBytes = s.Snapshot();

        NativeImageVerdict verdict = NativeImageComparison.Compare(oracleBytes, candidateBytes, D, maxFindings: 128);
        Assert.False(verdict.FindingsTruncated);
        List<StructuralFinding> aceFindings = [.. verdict.Findings.Where(f =>
            f.Path.Contains("MSysACEs", StringComparison.OrdinalIgnoreCase)
            || f.Code.Contains("Ace", StringComparison.OrdinalIgnoreCase))];
        Assert.Empty(aceFindings);
    }

    [Fact]
    public void VersionHistory_type_and_flat_table_MSysACEs_match_sealed_create_cx_history_accdb_artifact()
    {
        // Sealed ACE 16 artifact from evidence/r-fix-cat-txn/create-cx-history-accdb/r-fix-cat-txn.create-cx-history-accdb.f1375ec3f6.a1.json:
        // MSysComplexTypeVH_* has FInheritable=false; f_*_VersionHistory_* has FInheritable=true.
        byte[] oracleBytes = LoadArtifactBySha("348cc538f83ba1b15d56e4f3a509ba8e8f586df9e3cf0b2cd34fd6593bf19d1a");

        using var s = new MemorySession(CreateEmptyAccdb());
        SchemaOutcome created = s.Writer().CreateTable(
            s.Workspace,
            new CreateTableRequest(
                "T",
                [new NewField("ID", NewFieldType.Counter), new NewField("Title", NewFieldType.Text, Size: 20), new NewField("Notes", NewFieldType.Memo)],
                SchemaRoute.Sql,
                [new NewIndex("PK_T", ["ID"], PrimaryKey: true)]),
            FixedTsBits,
            FixedTsBits);
        Assert.True(created.Succeeded, FailureText(created));
        s.Close();

        SchemaOutcome ao = s.Writer().SetFieldAppendOnly(
            s.Workspace,
            "T",
            "Notes",
            appendOnly: true,
            FixedTsBits,
            vhGuidOverride: new Guid("F5F8918F-0A3F-4DA9-AE71-184EE5012880"),
            vhTypeGuidOverride: new Guid("59B0EB2D-D3F0-4CFF-9504-0F50D225FBC3"));
        Assert.True(ao.Succeeded, FailureText(ao));
        s.Close();

        byte[] candidateBytes = s.Snapshot();
        NativeImageVerdict verdict = NativeImageComparison.Compare(oracleBytes, candidateBytes, D, maxFindings: 128);
        Assert.False(verdict.FindingsTruncated);
        List<StructuralFinding> aceFindings = [.. verdict.Findings.Where(f =>
            f.Path.Contains("MSysACEs", StringComparison.OrdinalIgnoreCase)
            || f.Code.Contains("Ace", StringComparison.OrdinalIgnoreCase))];
        Assert.Empty(aceFindings);

        // Also verify explicitly on the candidate catalog that MSysComplexTypeVH_* has FInheritable=false
        // and f_*_VersionHistory_* has FInheritable=true.
        CatalogSnapshot cat = CatalogBootstrap.Open(s.Cache, D, s.Pages, out _, readProperties: true)!;
        int vhTypeId = cat.Entries.Single(e => e.Name.StartsWith("MSysComplexTypeVH_", StringComparison.OrdinalIgnoreCase)).Id;
        int vhFlatId = cat.Entries.Single(e => CatalogObjectClassifier.IsHiddenComplexFlatTableName(e.Name)).Id;
        IReadOnlyList<SystemRow> aces = SystemTables.Read(s.Cache, D, cat, s.Pages, "MSysACEs", [("ObjectId", NativeTypes.Long), ("FInheritable", NativeTypes.Boolean)], out string? readFail)!;
        Assert.Null(readFail);
        Assert.All(aces.Where(r => r[0].Integer == vhTypeId), r => Assert.False(r[1].Boolean));
        Assert.All(aces.Where(r => r[0].Integer == vhFlatId), r => Assert.True(r[1].Boolean));
    }

    [Fact]
    public void DefaultAdminSecurity_Keystream_folds_agile_password_fill_bytes()
    {
        byte[] plainImage = CreateEmptyAccdb();
        byte[] plainPage0 = plainImage[..D.PageSize];
        byte[] plainKs = DefaultAdminSecurity.Keystream(plainPage0, D);

        byte[] agilePage0 = (byte[])plainPage0.Clone();
        var material = new AgileEncryptionMaterial(
            EncodingKey: [0xA7, 0x19, 0x22, 0x8F],
            KeyDataSalt: [2, 4, 6, 8, 10, 12, 14, 16, 18, 20, 22, 24, 26, 28, 30, 32],
            VerifierSalt: [32, 30, 28, 26, 24, 22, 20, 18, 16, 14, 12, 10, 8, 6, 4, 2],
            VerifierHashInput: [11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26],
            DocumentKey: Enumerable.Range(10, 32).Select(static i => (byte)i).ToArray());
        _ = DatabaseProtection.ApplyAccdbAgileHeaderProtection(agilePage0, "OpenSesame1!", D, material);

        // ACE 16 derives SID keystreams uniformly via DeriveSidKeystream(decodedPage0) including the Agile
        // EncodingKey[0] ^ dayMask password bytes (evidence/r-enc-link/create-enc-accdb-pwd 662616842c.a1).
        byte[] expectedAgileKs = new byte[2];
        DatabaseHeaderEncoder.DeriveSidKeystream(HeaderMask.Decode(agilePage0, D), expectedAgileKs);
        byte[] agileKs = DefaultAdminSecurity.Keystream(agilePage0, D);
        Assert.NotEqual(plainKs, agileKs);
        Assert.Equal(expectedAgileKs, agileKs);
    }

    [Fact]
    public void AppendComplexField_after_DropColumn_refuses_explicitly_without_colliding_column_numbers()
    {
        using var s = new MemorySession(CreateEmptyAccdb());
        SchemaOutcome created = s.Writer().CreateTable(
            s.Workspace,
            new CreateTableRequest(
                "T",
                [new NewField("ID", NewFieldType.Long), new NewField("A", NewFieldType.Long), new NewField("B", NewFieldType.Memo)],
                SchemaRoute.Sql,
                [new NewIndex("PK_T", ["ID"], PrimaryKey: true)]),
            FixedTsBits,
            FixedTsBits);
        Assert.True(created.Succeeded, FailureText(created));
        s.Close();

        SchemaOutcome dropped = s.Writer().AlterDropColumn(s.Workspace, new AlterDropColumnRequest("T", "A", SchemaRoute.Sql), FixedTsBits);
        Assert.True(dropped.Succeeded, FailureText(dropped));
        s.Close();

        // MaxColumns is now 3 while Columns.Count is 2: both complex append and AppendOnly toggle must refuse explicitly.
        SchemaOutcome complexAfterDrop = s.Writer().AddField(
            s.Workspace,
            new AddFieldRequest("T", new NewField("Tags", NewFieldType.ComplexText), SchemaRoute.Dao),
            FixedTsBits);
        Assert.False(complexAfterDrop.Succeeded);
        Assert.Contains("NotModelled.ComplexAppendAfterDropColumn", FailureText(complexAfterDrop), StringComparison.Ordinal);

        SchemaOutcome aoAfterDrop = s.Writer().SetFieldAppendOnly(s.Workspace, "T", "B", appendOnly: true, FixedTsBits);
        Assert.False(aoAfterDrop.Succeeded);
        Assert.Contains("NotModelled.ComplexAppendAfterDropColumn", FailureText(aoAfterDrop), StringComparison.Ordinal);

        // Table definition must remain completely intact (MaxColumns=3, columns ID@0 and B@2).
        CatalogSnapshot cat = CatalogBootstrap.Open(s.Cache, D, s.Pages, out _, readProperties: true)!;
        CatalogEntry entry = cat.Entries.Single(e => e.Name == "T");
        TableDefSegmentView view = TableDefSegmentView.Open((uint)entry.Id, pg => ReadPage(s.Cache, pg), D, 64, out _)!;
        TableDefinition def = TableDefDecoder.Decode(view, (uint)entry.Id, D, out _)!;
        Assert.Equal(3, def.MaxColumns);
        Assert.Equal([0, 2], def.Columns.Select(c => c.PhysicalNumber));
    }

    [Fact]
    public void AppendComplexField_refuses_when_MaxColumns_reaches_255_limit()
    {
        byte[] image;
        uint tdefPage;
        using (var s = new MemorySession(CreateEmptyAccdb()))
        {
            SchemaOutcome created = s.Writer().CreateTable(
                s.Workspace,
                new CreateTableRequest("TMax", [new NewField("ID", NewFieldType.Long)], SchemaRoute.Sql),
                FixedTsBits,
                FixedTsBits);
            Assert.True(created.Succeeded, FailureText(created));
            s.Close();
            CatalogSnapshot cat = CatalogBootstrap.Open(s.Cache, D, s.Pages, out _, readProperties: true)!;
            tdefPage = (uint)cat.Entries.Single(e => e.Name == "TMax").Id;
            image = s.Snapshot();
        }

        // Bump TableDef.MaxColumns (offset 41 in ACCDB TDEF) to 255 to exercise the >= 255 limit guard.
        int tdefOff = (int)tdefPage * D.PageSize;
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(tdefOff + 41, 2), 255);

        using var m = new MemorySession(image);
        SchemaOutcome res = m.Writer().AddField(
            m.Workspace,
            new AddFieldRequest("TMax", new NewField("Tags", NewFieldType.ComplexText), SchemaRoute.Dao),
            FixedTsBits);
        Assert.False(res.Succeeded);
        Assert.Contains("NotModelled.MaxColumnsLimit", FailureText(res), StringComparison.Ordinal);
        Assert.Equal(image, m.Snapshot());
    }

    [Fact]
    public void DropTable_refuses_multi_segment_TableDef_without_leaking_continuation_pages()
    {
        byte[] image;
        using (var s = new MemorySession(CreateEmptyAccdb()))
        {
            SchemaOutcome created = s.Writer().CreateTable(
                s.Workspace,
                new CreateTableRequest("TMulti", [new NewField("ID", NewFieldType.Long)], SchemaRoute.Sql),
                FixedTsBits,
                FixedTsBits);
            Assert.True(created.Succeeded, FailureText(created));
            s.Close();
            image = s.Snapshot();
        }

        // Split TMulti's single-page TableDef across two continuation segments (tdefPage -> contPage)
        // and mark contPage allocated in Page 1.
        uint tdefPage;
        using (var probeFile = new MemoryDatabaseFile(image, D.PageSize))
        {
            var probeCache = new PageCache(probeFile, 1, D.PageSize, 64);
            CatalogSnapshot cat = CatalogBootstrap.Open(probeCache, D, (ulong)(image.Length / D.PageSize), out _)!;
            tdefPage = (uint)cat.Entries.Single(e => e.Name == "TMulti").Id;
        }
        uint contPage = (uint)(image.Length / D.PageSize);
        byte[] grown = new byte[image.Length + D.PageSize];
        Buffer.BlockCopy(image, 0, grown, 0, image.Length);

        int tdefOff = (int)tdefPage * D.PageSize;
        int contOff = (int)contPage * D.PageSize;
        int streamLen = BinaryPrimitives.ReadInt32LittleEndian(grown.AsSpan(tdefOff + 8, 4));
        int splitAt = streamLen - 16;
        Assert.True(splitAt > 64);

        grown[contOff] = 0x02;
        grown[contOff + 1] = 0x01;
        int tailLen = streamLen - splitAt;
        BinaryPrimitives.WriteUInt16LittleEndian(grown.AsSpan(contOff + 2, 2), (ushort)(D.PageSize - 8 - tailLen));
        BinaryPrimitives.WriteUInt32LittleEndian(grown.AsSpan(contOff + 4, 4), 0u);
        Buffer.BlockCopy(grown, tdefOff + 8 + splitAt, grown, contOff + 8, tailLen);

        BinaryPrimitives.WriteUInt16LittleEndian(grown.AsSpan(tdefOff + 2, 2), (ushort)(D.PageSize - 8 - splitAt));
        BinaryPrimitives.WriteUInt32LittleEndian(grown.AsSpan(tdefOff + 4, 4), contPage);
        grown.AsSpan(tdefOff + 8 + splitAt, tailLen).Clear();

        // Mark contPage allocated in Page 1 global usage map (slot 0).
        int p1Off = D.PageSize;
        ushort slot0Ptr = (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(grown.AsSpan(p1Off + 14, 2)) & 0x1FFF);
        int bitByteOffset = p1Off + slot0Ptr + 5 + (int)(contPage / 8);
        grown[bitByteOffset] &= (byte)~(1 << (int)(contPage % 8));

        using var m = new MemorySession(grown);
        TableDefSegmentView? segView = TableDefSegmentView.Open(tdefPage, pg => ReadPage(m.Cache, pg), D, 64, out string? svFail);
        Assert.True(segView is not null, svFail);
        TableDefinition? def = TableDefDecoder.Decode(segView!, tdefPage, D, out string? tdFail);
        Assert.True(def is not null, tdFail);
        Assert.Equal(2, def!.Segments.Count);

        SchemaOutcome drop = m.Writer().DropTable(m.Workspace, new DropTableRequest("TMulti", SchemaRoute.Sql));
        Assert.False(drop.Succeeded);
        Assert.Contains("NotModelled.DropMultiSegmentTableDef", FailureText(drop), StringComparison.Ordinal);
        Assert.Equal(grown, m.Snapshot());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DropTable_refuses_type1_FreeMap_on_table_or_lval_without_leaking_bitmap_pages(bool corruptLvalFreeMap)
    {
        byte[] image;
        using (var s = new MemorySession(CreateEmptyAccdb()))
        {
            SchemaOutcome created = s.Writer().CreateTable(
                s.Workspace,
                new CreateTableRequest("TFm", [new NewField("ID", NewFieldType.Long), new NewField("M", NewFieldType.Memo)], SchemaRoute.Sql),
                FixedTsBits,
                FixedTsBits);
            Assert.True(created.Succeeded, FailureText(created));
            s.Close();
            image = s.Snapshot();
        }

        uint mapPage;
        byte targetSlot;
        using (var probeFile = new MemoryDatabaseFile(image, D.PageSize))
        {
            var probeCache = new PageCache(probeFile, 1, D.PageSize, 64);
            CatalogSnapshot cat = CatalogBootstrap.Open(probeCache, D, (ulong)(image.Length / D.PageSize), out _)!;
            CatalogEntry entry = cat.Entries.Single(e => e.Name == "TFm");
            TableDefSegmentView view = TableDefSegmentView.Open((uint)entry.Id, pg => ReadPage(probeCache, pg), D, 64, out _)!;
            TableDefinition def = TableDefDecoder.Decode(view, (uint)entry.Id, D, out _)!;
            mapPage = def.OwnedMap.Page;
            targetSlot = corruptLvalFreeMap ? def.LongValueMaps[0].FreeMap.Row : def.FreeMap.Row;
        }

        // Append a synthetic 0x05 usage-map bitmap page at EOF and rewrite the FreeMap slot to type-1 (0x01) pointing to it.
        uint bmpPage = (uint)(image.Length / D.PageSize);
        byte[] grown = new byte[image.Length + D.PageSize];
        Buffer.BlockCopy(image, 0, grown, 0, image.Length);
        int bmpOff = (int)bmpPage * D.PageSize;
        grown[bmpOff] = 0x05;
        grown[bmpOff + 1] = 0x01;

        int mpOff = (int)mapPage * D.PageSize;
        ushort slotStart = (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(grown.AsSpan(mpOff + 14 + (targetSlot * 2), 2)) & 0x1FFF);
        ushort slotEnd = targetSlot == 0
            ? (ushort)D.PageSize
            : (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(grown.AsSpan(mpOff + 14 + ((targetSlot - 1) * 2), 2)) & 0x1FFF);
        int slotLen = slotEnd - slotStart;
        Assert.True(slotLen >= 5);
        grown.AsSpan(mpOff + slotStart, slotLen).Clear();
        grown[mpOff + slotStart] = 0x01; // Type-1 reference usage map
        BinaryPrimitives.WriteUInt32LittleEndian(grown.AsSpan(mpOff + slotStart + 1, 4), bmpPage);

        using var t = new MemorySession(grown);
        SchemaOutcome drop = t.Writer().DropTable(t.Workspace, new DropTableRequest("TFm", SchemaRoute.Sql));
        Assert.False(drop.Succeeded);
        Assert.Contains("NotModelled.DropType1FreeMap", FailureText(drop), StringComparison.Ordinal);
        Assert.Equal(grown, t.Snapshot());
    }

    [Fact]
    public void DropTable_validates_complex_backing_LvProp_admitting_attachment_SingleRow_and_refusing_unrecorded_sections()
    {
        // 1. Positive control: Attachment table (whose f_*_Att backing table has ACE 16's 65-byte SingleRow
        // ColumnValues LvProp) drops cleanly at depth 0 and produces a standalone-clean image.
        using (var ok = new MemorySession(CreateEmptyAccdb()))
        {
            WriteComplexTableWithIdAndName(ok, "TAtt", new NewField("Att", NewFieldType.Attachment));
            SchemaOutcome dropped = ok.Writer().DropTable(ok.Workspace, new DropTableRequest("TAtt", SchemaRoute.Sql));
            Assert.True(dropped.Succeeded, FailureText(dropped));
            ok.Close();
            NativeImageReport report = NativeImageInspector.VerifyStandalone(ok.Snapshot(), D);
            Assert.Empty(report.Findings);
        }

        // 2. Negative guard: if a complex backing table's MSysObjects.LvProp carries an unrecorded ObjectValues section,
        // DropTable must refuse before mutating any pages (NotModelled.DropComplexBackingLvProp).
        byte[] image;
        using (var bad = new MemorySession(CreateEmptyAccdb()))
        {
            WriteComplexTableWithIdAndName(bad, "TMv", new NewField("Tags", NewFieldType.ComplexText));
            image = bad.Snapshot();
        }

        // Locate f_*_Tags's exact MSysObjects row slot via CatalogEntry.Root and rewrite its inline LvProp
        // section kind from ColumnValues (0x0001) to ObjectValues (0x0000).
        RowId flatRoot;
        using (var probeFile = new MemoryDatabaseFile(image, D.PageSize))
        {
            var probeCache = new PageCache(probeFile, 1, D.PageSize, 64);
            CatalogSnapshot cat = CatalogBootstrap.Open(probeCache, D, (ulong)(image.Length / D.PageSize), out _)!;
            flatRoot = cat.Entries.Single(e => CatalogObjectClassifier.IsHiddenComplexFlatTableName(e.Name)).Root;
        }
        int rowPageOff = (int)flatRoot.Page * D.PageSize;
        SlotView flatSlot = DataPages.CheckedSlot(image.AsSpan(rowPageOff, D.PageSize), flatRoot.Row, D, out string? slotFail)!.Value;
        Assert.Null(slotFail);
        int mr2Idx = -1;
        for (int i = rowPageOff + flatSlot.Start; i <= rowPageOff + flatSlot.End - 4; i++)
        {
            if (image[i] == (byte)'M' && image[i + 1] == (byte)'R' && image[i + 2] == (byte)'2' && image[i + 3] == 0)
            {
                mr2Idx = i;
                break;
            }
        }
        Assert.True(mr2Idx > 0);
        int namesLen = BinaryPrimitives.ReadInt32LittleEndian(image.AsSpan(mr2Idx + 4, 4));
        int valSecOff = mr2Idx + 4 + namesLen;
        Assert.Equal((ushort)PropertySectionKind.ColumnValues, BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(valSecOff + 4, 2)));
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(valSecOff + 4, 2), (ushort)PropertySectionKind.ObjectValues);

        using var m = new MemorySession(image);
        SchemaOutcome drop = m.Writer().DropTable(m.Workspace, new DropTableRequest("TMv", SchemaRoute.Sql));
        Assert.False(drop.Succeeded);
        Assert.Contains("NotModelled.DropComplexBackingLvProp", FailureText(drop), StringComparison.Ordinal);
        Assert.Equal(image, m.Snapshot());
    }

    [Fact]
    public void ConservativeRepairer_drops_MSysComplexColumns_rows_when_ComplexTypeObjectID_is_suppressed()
    {
        byte[] image;
        using (var s = new MemorySession(CreateEmptyAccdb()))
        {
            SchemaOutcome created = s.Writer().CreateTable(
                s.Workspace,
                new CreateTableRequest(
                    "THist",
                    [new NewField("ID", NewFieldType.Counter), new NewField("Notes", NewFieldType.Memo)],
                    SchemaRoute.Sql,
                    [new NewIndex("PK_THist", ["ID"], PrimaryKey: true)]),
                FixedTsBits,
                FixedTsBits);
            Assert.True(created.Succeeded, FailureText(created));
            s.Close();

            SchemaOutcome ao = s.Writer().SetFieldAppendOnly(s.Workspace, "THist", "Notes", appendOnly: true, FixedTsBits);
            Assert.True(ao.Succeeded, FailureText(ao));
            s.Close();
            image = s.Snapshot();
        }

        // Corrupt the MSysComplexTypeVH_* TableDef page so DamageClassifier/ConservativeRepairer suppresses its ID.
        int vhTypeId;
        using (var probeFile = new MemoryDatabaseFile(image, D.PageSize))
        {
            var probeCache = new PageCache(probeFile, 1, D.PageSize, 64);
            CatalogSnapshot cat = CatalogBootstrap.Open(probeCache, D, (ulong)(image.Length / D.PageSize), out _)!;
            vhTypeId = cat.Entries.Single(e => e.Name.StartsWith("MSysComplexTypeVH_", StringComparison.OrdinalIgnoreCase)).Id;
        }
        image[vhTypeId * D.PageSize] = 0xFF;

        ConservativeRepairResult repaired = ConservativeRepairer.Salvage(image);
        Assert.NotNull(repaired.DestinationImage);

        // Verify repaired image has zero dangling MSysComplexColumns rows and passes standalone inspection.
        NativeImageReport report = NativeImageInspector.VerifyStandalone(repaired.DestinationImage!, D);
        Assert.Empty(report.Findings);

        using var outFile = new MemoryDatabaseFile(repaired.DestinationImage!, D.PageSize);
        var outCache = new PageCache(outFile, 1, D.PageSize, 64);
        ulong outPages = (ulong)(repaired.DestinationImage!.Length / D.PageSize);
        CatalogSnapshot outCat = CatalogBootstrap.Open(outCache, D, outPages, out _)!;
        IReadOnlyList<SystemRow> ccRows = SystemTables.Read(
            outCache, D, outCat, outPages, "MSysComplexColumns",
            [("ComplexTypeObjectID", NativeTypes.Long)], out string? ccFail)!;
        Assert.Null(ccFail);
        Assert.Empty(ccRows);
    }

    [Fact]
    public void DatabaseCompactor_refuses_ACCDB_to_Jet4_when_orphaned_MSysComplexTypeVH_remains_after_DropTable()
    {
        byte[] accdbWithOrphanVh;
        using (var s = new MemorySession(CreateEmptyAccdb()))
        {
            SchemaOutcome created = s.Writer().CreateTable(
                s.Workspace,
                new CreateTableRequest(
                    "Tcx",
                    [new NewField("ID", NewFieldType.Counter), new NewField("Notes", NewFieldType.Memo)],
                    SchemaRoute.Sql,
                    [new NewIndex("PK_Tcx", ["ID"], PrimaryKey: true)]),
                FixedTsBits,
                FixedTsBits);
            Assert.True(created.Succeeded, FailureText(created));
            s.Close();

            SchemaOutcome ao = s.Writer().SetFieldAppendOnly(s.Workspace, "Tcx", "Notes", appendOnly: true, FixedTsBits);
            Assert.True(ao.Succeeded, FailureText(ao));
            s.Close();

            // DROP TABLE Tcx removes Tcx, f_*_VersionHistory_*, and the MSysComplexColumns row,
            // while retaining MSysComplexTypeVH_<guid> (Flags = 0x80030000, TableType = 0x4E) per
            // evidence/r-q73-lab-ready-gate/drop-table-after-drop-index-and-complex-drop-accdb/r-q73-q4.a1.json.
            SchemaOutcome dropped = s.Writer().DropTable(s.Workspace, new DropTableRequest("Tcx", SchemaRoute.Sql));
            Assert.True(dropped.Succeeded, FailureText(dropped));
            s.Close();
            accdbWithOrphanVh = s.Snapshot();
        }

        CompactResult jet4Result = DatabaseCompactor.Compact(accdbWithOrphanVh, new CompactRequest(
            TargetFormat: FileFormat.Jet4,
            TargetSortOrder: NewDatabaseRequest.GeneralLegacySort,
            CreationDateBits: FixedTsBits));
        Assert.False(jet4Result.Succeeded);
        Assert.Equal(CompactFailureKind.NotModelled, jet4Result.FailureKind);
        Assert.Equal("NotModelled.CompactOrphanComplexBackingToJet4", jet4Result.NotModelledTag);
    }

    [Fact]
    public void CatalogObjectClassifier_IsRestrictedComplexSystemTableName_covers_MSysComplexTypeVH_and_built_ins()
    {
        Assert.True(CatalogObjectClassifier.IsRestrictedComplexSystemTableName("MSysComplexColumns"));
        Assert.True(CatalogObjectClassifier.IsRestrictedComplexSystemTableName("msyscomplexcolumns"));
        Assert.True(CatalogObjectClassifier.IsRestrictedComplexSystemTableName("MSysComplexType_Text"));
        Assert.True(CatalogObjectClassifier.IsRestrictedComplexSystemTableName("MSysComplexTypeVH_59B0EB2DD3F04CFF95040F50D225FBC3"));
        Assert.True(CatalogObjectClassifier.IsRestrictedComplexSystemTableName("msyscomplextypevh_0123456789abcdef0123456789abcdef"));

        Assert.False(CatalogObjectClassifier.IsRestrictedComplexSystemTableName(""));
        Assert.False(CatalogObjectClassifier.IsRestrictedComplexSystemTableName("MSysObjects"));
        Assert.False(CatalogObjectClassifier.IsRestrictedComplexSystemTableName("Orders"));
        Assert.False(CatalogObjectClassifier.IsRestrictedComplexSystemTableName("MSysComplexType"));
        Assert.False(CatalogObjectClassifier.IsRestrictedComplexSystemTableName("MSysComplexTypeUser"));
        Assert.False(CatalogObjectClassifier.IsRestrictedComplexSystemTableName("f_0123456789ABCDEF0123456789ABCDEF_V"));
    }
}
