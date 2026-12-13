using System.Text.Json;
using CalcDb.Catalog;
using CalcDb.Catalog.Repair;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Tests.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values.Scalar;

namespace CalcDb.Isam.Tests.Catalog;

/// <summary>
/// Wave 76 regression tests for BUG-CRB-116: unified <see cref="ColumnDescriptor.UsesLongValueStorage"/> across
/// ACE-authored (<c>TypeCode == 10 Text, CalculatedResultType == 12 Memo</c>;
/// <c>evidence/r-q74-lab-ready-gate/calc-memo-decimal-empty-accdb</c> <c>60435d744e.a1</c>) and CalcDb-authored
/// Calculated Memo columns in Format, ISAM (<c>CompileRelease</c>), Compactor, DamageClassifier, and SchemaWriter
/// (<c>CompileCreateIndex</c>, <c>AlterDropColumn</c>).
/// </summary>
public sealed class Wave76CalcMemoLvalTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    [Fact]
    public void ColumnDescriptor_UsesLongValueStorage_covers_ordinary_and_calculated_memo_only()
    {
        static ColumnDescriptor Col(byte typeCode, byte extFlags, byte? calcResult) => new()
        {
            Name = "C",
            TypeCode = typeCode,
            PhysicalNumber = 0,
            VariableIndex = 0,
            ColumnId = 0,
            TypeInfo = 0,
            Flags = 0x02,
            ExtendedFlags = extFlags,
            FixedOffset = 0,
            Length = 0,
            IsFixed = false,
            CalculatedResultType = calcResult,
        };

        Assert.True(Col(NativeTypes.Memo, 0x00, null).UsesLongValueStorage);
        Assert.True(Col(NativeTypes.Ole, 0x00, null).UsesLongValueStorage);
        Assert.True(Col(NativeTypes.Memo, 0xC0, NativeTypes.Memo).UsesLongValueStorage);
        Assert.True(Col(NativeTypes.Text, 0xC0, NativeTypes.Memo).UsesLongValueStorage);

        Assert.False(Col(NativeTypes.Text, 0x00, null).UsesLongValueStorage);
        Assert.False(Col(NativeTypes.Text, 0xC0, NativeTypes.Text).UsesLongValueStorage);
        Assert.False(Col(NativeTypes.Long, 0xC0, NativeTypes.Long).UsesLongValueStorage);
        Assert.False(Col(NativeTypes.Binary, 0x00, null).UsesLongValueStorage);
    }

    [Fact]
    public void CompileRelease_reclaims_ACE_authored_Calculated_Memo_LVAL_pages()
    {
        // evidence/r-q74-lab-ready-gate/calc-memo-decimal-empty-accdb (60435d744e.a1 handle pc3):
        // TC has ordinary Memo M plus ACE-authored Calculated Memo columns CM and CMDirect
        // (TypeCode == 10 Text, ExtendedFlags == 0xC0, CalculatedResultType == 12 Memo) with live LVAL pages.
        byte[] acePopulated = ReadCalcMemoSnapshot("pc3");
        using var session = new MemorySession(acePopulated);

        CatalogSnapshot cat = CatalogBootstrap.Open(session.Cache, D, session.Pages, out CatalogFailure? catFail, readProperties: true)!;
        Assert.Null(catFail);
        CatalogEntry tcEntry = cat.Entries.Single(e => e.Name == "TC");
        TableDefinition tcRaw = TableDefDecoder.Decode(
            TableDefSegmentView.Open((uint)tcEntry.Id, p => CopyPin(session.Cache.Pin(p).Pin!), D, 64, out _)!,
            (uint)tcEntry.Id,
            D,
            out _)!;
        PropertyBlob tcProps = PropertyBlob.Read(tcEntry.Properties!, out _)!;
        TableDefinition tcTable = ScalarCodecs.BindCalculatedResults(tcRaw, tcProps, D.Payload);

        ColumnDescriptor cmCol = tcTable.Columns.Single(c => c.Name == "CM");
        ColumnDescriptor cmDirectCol = tcTable.Columns.Single(c => c.Name == "CMDirect");
        Assert.Equal(NativeTypes.Text, cmCol.TypeCode);
        Assert.Equal(NativeTypes.Memo, cmCol.CalculatedResultType);
        Assert.True(cmCol.UsesLongValueStorage);
        Assert.True(cmDirectCol.UsesLongValueStorage);

        // Verify Calculated Memo LVAL maps have non-empty owned pages before CompileRelease.
        LvalColumnMapSpec cmMap = tcTable.LongValueMaps.Single(m => m.PhysicalNumber == cmCol.PhysicalNumber);
        LvalColumnMapSpec cmDirectMap = tcTable.LongValueMaps.Single(m => m.PhysicalNumber == cmDirectCol.PhysicalNumber);
        IReadOnlyList<uint> cmOwnedBefore = UsageMaps.Pages(new PageSource(session.Cache), D, cmMap.OwnedMap, session.Pages, out _)!;
        IReadOnlyList<uint> cmDirectOwnedBefore = UsageMaps.Pages(new PageSource(session.Cache), D, cmDirectMap.OwnedMap, session.Pages, out _)!;
        Assert.NotEmpty(cmOwnedBefore);
        Assert.NotEmpty(cmDirectOwnedBefore);

        var binder = new ExpressionRuleBinder(new ExpressionContext(
            7177,
            TextCompareMode.Database,
            DatabaseCollation.For(new TextSortOrder(1033, 0, 0)),
            ExpressionUse.Query));
        using MutationSemantics sem = MutationSemantics.Compile("TC", tcTable, tcProps, binder, D.IndexDescriptor);
        var footprints = new TableFootprints(session.Cache, D, tcTable, session.Pages);
        var writer = new SameWidthWriter(footprints);

        // Direct CompileRelease must include Calculated Memo LVAL pages in ReleasedAtClose.
        CompiledChange directCompiled = writer.CompileRelease(sem, out int directRows);
        Assert.NotNull(directCompiled.Change);
        Assert.Equal(5, directRows);
        Assert.Contains(cmOwnedBefore[0], directCompiled.Change!.ReleasedAtClose);
        Assert.Contains(cmDirectOwnedBefore[0], directCompiled.Change.ReleasedAtClose);

        // Execute whole-table DeleteEveryRow via EditFrame + Close commit and verify every LVAL map is empty and Inspector is clean.
        var ctx = new TableEditContext(
            sem,
            new StoredUniqueProbe(session.Cache, D, tcTable, session.Pages),
            7177,
            hasRelationships: false,
            footprints: footprints);
        using var cursor = TableCursor.Open(session.Cache, D, tcTable, session.Pages, 1, out _)!;
        var frame = new EditFrame(ctx, cursor, session.Workspace);
        UpdateOutcome deleted = frame.DeleteEveryRow(out int releasedRows);
        Assert.True(deleted.Succeeded, $"{deleted.Error} {deleted.Open} {deleted.Detail}");
        Assert.Equal(5, releasedRows);

        (MutationOpen closeOpen, string? closeDetail) = session.Workspace.PublishCloseCommit(session.Cache);
        Assert.Equal(MutationOpen.None, closeOpen);
        Assert.Null(closeDetail);

        foreach (LvalColumnMapSpec lv in tcTable.LongValueMaps)
        {
            IReadOnlyList<uint> lvOwnedAfter = UsageMaps.Pages(new PageSource(session.Cache), D, lv.OwnedMap, session.Pages, out _)!;
            IReadOnlyList<uint> lvFreeAfter = UsageMaps.Pages(new PageSource(session.Cache), D, lv.FreeMap, session.Pages, out _)!;
            Assert.Empty(lvOwnedAfter);
            Assert.Empty(lvFreeAfter);
        }

        InspectionReport report = Inspector.Inspect(session.File.Snapshot(), D);
        Assert.Equal(ProfileRefusal.None, report.Refusal);
        Assert.Empty(report.Problems);
    }

    [Fact]
    public void DatabaseCompactor_refuses_Calculated_Memo_cleanly_without_copying_raw_LVAL_pointers()
    {
        // evidence/r-q74-lab-ready-gate/calc-memo-decimal-empty-accdb (60435d744e.a1 handle pc3):
        // Unmodified pc3 has Ace2010 header (0x03) -> ACCDB->ACCDB refuses NotModelled.CompactSourceFormat and
        // ACCDB->Jet4 returns ACE 3818 (ComplexToJet4). When the same ACE-authored Calculated Memo TableDef/LVAL
        // payload enters BuildUserTable (Ace2007 header 0x02), it refuses cleanly as NotModelled.CompactCalculatedMemo
        // rather than copying raw 16-byte LVAL pointers across files.
        byte[] acePopulated = ReadCalcMemoSnapshot("pc3");

        CompactResult ace2010Same = DatabaseCompactor.Compact(acePopulated, new CompactRequest(FileFormat.Ace2007), D);
        Assert.False(ace2010Same.Succeeded);
        Assert.Equal(CompactFailureKind.NotModelled, ace2010Same.FailureKind);
        Assert.Equal("NotModelled.CompactSourceFormat", ace2010Same.NotModelledTag);

        CompactResult toJet4 = DatabaseCompactor.Compact(acePopulated, new CompactRequest(FileFormat.Jet4), D);
        Assert.False(toJet4.Succeeded);
        Assert.Equal(CompactFailureKind.ComplexToJet4, toJet4.FailureKind);

        byte[] ace2007Header = [.. acePopulated];
        ace2007Header[D.Header.Version.Offset] = 0x02; // FileFormat.Ace2007 so Compact reaches TryReadRawRows + BuildUserTable
        CompactResult sameFormat = DatabaseCompactor.Compact(ace2007Header, new CompactRequest(FileFormat.Ace2007), D);
        Assert.False(sameFormat.Succeeded);
        Assert.Equal(CompactFailureKind.NotModelled, sameFormat.FailureKind);
        Assert.Equal("NotModelled.CompactCalculatedMemo", sameFormat.NotModelledTag);
    }

    [Fact]
    public void DamageClassifier_audits_ACE_authored_Calculated_Memo_LVALs_and_detects_LVAL_damage()
    {
        // evidence/r-q74-lab-ready-gate/calc-memo-decimal-empty-accdb (60435d744e.a1 handle pc3):
        // Row 5 stores a 320-char Calculated Memo LVAL (>64B external single-row LVAL) in CM and CMDirect.
        // Set header version to Ace2007 (0x02) so DamageClassifier audits the ACE-authored TC TableDef and rows.
        byte[] acePopulated = ReadCalcMemoSnapshot("pc3");
        byte[] ace2007Header = [.. acePopulated];
        ace2007Header[D.Header.Version.Offset] = 0x02;

        DamageAuditReport cleanAudit = DamageClassifier.Audit(ace2007Header, RepairPolicy.Default, D);
        Assert.False(cleanAudit.IsUnrecoverable);
        Assert.False(cleanAudit.HasAnyDamage);

        // Corrupt the LVAL page owned by CMDirect and verify DamageClassifier detects TruncatedLongValueChain
        // instead of silently salvaging the raw 16-byte LVAL pointer bytes.
        uint cmDirectLvalPage;
        using (var file = new MemoryDatabaseFile(ace2007Header, D.PageSize))
        {
            var cache = new PageCache(file, file.Incarnation, D.PageSize, 256);
            CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out _, readProperties: true)!;
            CatalogEntry tcEntry = cat.Entries.Single(e => e.Name == "TC");
            TableDefinition tcRaw = TableDefDecoder.Decode(
                TableDefSegmentView.Open((uint)tcEntry.Id, p => CopyPin(cache.Pin(p).Pin!), D, 64, out _)!,
                (uint)tcEntry.Id,
                D,
                out _)!;
            PropertyBlob tcProps = PropertyBlob.Read(tcEntry.Properties!, out _)!;
            TableDefinition tcTable = ScalarCodecs.BindCalculatedResults(tcRaw, tcProps, D.Payload);
            ColumnDescriptor cmDirect = tcTable.Columns.Single(c => c.Name == "CMDirect");
            LvalColumnMapSpec lvMap = tcTable.LongValueMaps.Single(m => m.PhysicalNumber == cmDirect.PhysicalNumber);
            cmDirectLvalPage = UsageMaps.Pages(new PageSource(cache), D, lvMap.OwnedMap, file.PageCount, out _)![0];
        }

        byte[] damaged = [.. ace2007Header];
        // Corrupt the LVAL page header signature ("LVAL" -> 0xFF) so AuditLongValue fails cleanly.
        int pageStart = (int)cmDirectLvalPage * D.PageSize;
        damaged[pageStart] = 0xFF;
        damaged[pageStart + 4] = 0x00;

        DamageAuditReport damagedAudit = DamageClassifier.Audit(damaged, RepairPolicy.Default, D);
        Assert.True(damagedAudit.HasAnyDamage);
        Assert.Contains(damagedAudit.Entries, e =>
            e.ObjectName == "TC"
            && e.DamageClass == DamageClass.TruncatedLongValueChain
            && e.PageNumbers.Contains(cmDirectLvalPage));
    }

    [Fact]
    public void SchemaWriter_CreateIndex_succeeds_and_DropColumn_refuses_on_ACE_authored_Calculated_Memo_table()
    {
        // evidence/r-q74-lab-ready-gate/calc-memo-decimal-empty-accdb (60435d744e.a1 handle pc1):
        // TC has 1 ordinary Memo (M) + 2 ACE-authored Calculated Memo columns (CM, CMDirect, TypeCode=10, ResultType=12)
        // and 3 LongValueMaps. CREATE INDEX on ordinary column A must succeed; dropping CMDirect must refuse by name.
        byte[] aceDdl = ReadCalcMemoSnapshot("pc1");
        using var session = new MemorySession(aceDdl);
        SchemaWriter writer = session.Writer();

        SchemaOutcome dropCalcMemoSql = writer.AlterDropColumn(
            session.Workspace,
            new AlterDropColumnRequest("TC", "CMDirect", SchemaRoute.Sql),
            0);
        Assert.False(dropCalcMemoSql.Succeeded);
        Assert.Contains("NotModelled.DropCalculatedMemoColumn", dropCalcMemoSql.Refused?.NotWritten);

        SchemaOutcome dropCalcMemoDao = writer.AlterDropColumn(
            session.Workspace,
            new AlterDropColumnRequest("TC", "CMDirect", SchemaRoute.Dao),
            0);
        Assert.False(dropCalcMemoDao.Succeeded);
        Assert.Contains("NotModelled.DropCalculatedMemoColumn", dropCalcMemoDao.Refused?.NotWritten);

        SchemaOutcome ixOutcome = writer.CreateIndex(
            session.Workspace,
            new CreateIndexRequest("TC", new NewIndex("IX_A", ["A"], PrimaryKey: false), SchemaRoute.Sql),
            0);
        Assert.True(ixOutcome.Succeeded, $"{ixOutcome.Refused} {ixOutcome.Accepted}");

        if (session.Workspace.NeedsCloseCommit(session.Cache))
        {
            (MutationOpen closeOpen, string? closeDetail) = session.Workspace.PublishCloseCommit(session.Cache);
            Assert.Equal(MutationOpen.None, closeOpen);
            Assert.Null(closeDetail);
        }

        InspectionReport report = Inspector.Inspect(session.File.Snapshot(), D);
        Assert.Equal(ProfileRefusal.None, report.Refusal);
        Assert.Empty(report.Problems);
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

        public SchemaWriter Writer()
        {
            // Deliberately pass readProperties: false to prove SchemaWriter.Table binds CalculatedResultType from live LvProp too!
            CatalogSnapshot cat = CatalogBootstrap.Open(Cache, D, Math.Max(Pages, Cache.KnownExtentPages), out _, readProperties: false)!;
            return new SchemaWriter(Cache, D, cat, Pages, new TextSortOrder(1033, 0, 0));
        }

        public void Dispose()
        {
            Workspace.Dispose();
            File.Dispose();
        }
    }

    private static byte[] ReadCalcMemoSnapshot(string handleName)
    {
        string recPath = Directory.GetFiles(
            Path.Combine(ReplayFixture.Root(), "evidence", "r-q74-lab-ready-gate", "calc-memo-decimal-empty-accdb"),
            "*.a1.json").Single();
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(recPath));
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            if (ev.TryGetProperty("op", out JsonElement op) && op.ValueKind == JsonValueKind.String && op.GetString() == "read"
                && ev.TryGetProperty("handle", out JsonElement h) && h.ValueKind == JsonValueKind.String && h.GetString() == handleName
                && ev.TryGetProperty("bytes", out JsonElement bytes))
            {
                return Convert.FromHexString(bytes.GetString()!);
            }
        }
        throw new InvalidOperationException($"Handle '{handleName}' not found in {recPath}.");
    }

    private static ReadOnlyMemory<byte> CopyPin(PagePin pin)
    {
        using (pin)
        {
            return pin.Bytes.ToArray();
        }
    }
}
