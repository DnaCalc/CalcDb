using System.Buffers.Binary;
using System.Text;

using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using System.Text.Json;
using System.IO.Compression;

namespace CalcDb.Corpus.Tests;

/// <summary>
/// Wave 154 Track 1 Corpus structural comparison tests for VersionHistory canonicalization:
/// <list type="bullet">
/// <item>End-to-end replay of <c>evidence/r-q77-lab-ready-gate/compactor-complex-self-fk-insert-select-and-group-expr</c>
/// (<c>354891b4ce.a1</c>) <c>after-cx-src-close</c> and <c>after-cx-compact</c> returning <see cref="ComparisonStatus.Matched"/>
/// with <c>0</c> findings across independent random <c>VersionHistory_&lt;guid&gt;</c> / <c>MSysComplexTypeVH_&lt;32hex&gt;</c> /
/// <c>Modified_&lt;guid&gt;</c> / <c>f_&lt;32hex&gt;_VersionHistory_*</c> GUIDs, dynamic page IDs, and wall-clock timestamps.</item>
/// <item>Sealed <c>evidence/r-fix-cat-txn/create-cx-history-accdb</c> (<c>f1375ec3f6.a1</c>) matching a freshly created
/// AppendOnly table with independent random GUIDs.</item>
/// <item>Negative tests proving real schema, row payload, timestamp-nullability, orphan-row, <c>MSysComplexColumns</c>
/// type-object, <c>MSysComplexTypeVH_*</c> schema, and <c>MSysACEs</c> faults still fail.</item>
/// </list>
/// </summary>
public sealed class Wave154VersionHistoryComparisonTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly DateTime FixedTs = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly ulong FixedDateBits = BitConverter.DoubleToUInt64Bits(FixedTs.ToOADate());

    private static string RepoRoot()
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "CalcDb.slnx")))
            {
                return dir.FullName;
            }
        }
        throw new InvalidOperationException("Repository root not found.");
    }

    private static byte[] LoadArtifactBySha(string sha256)
    {
        string path = Path.Combine(RepoRoot(), "evidence", "artifacts", sha256 + ".gz");
        using FileStream fs = File.OpenRead(path);
        using var gz = new GZipStream(fs, CompressionMode.Decompress);
        using var ms = new MemoryStream();
        gz.CopyTo(ms);
        return ms.ToArray();
    }

    private static Dictionary<string, byte[]> ReadR77Snapshots()
    {
        string recordPath = Path.Combine(
            RepoRoot(),
            "evidence",
            "r-q77-lab-ready-gate",
            "compactor-complex-self-fk-insert-select-and-group-expr",
            "r-q77-lab-ready-gate.compactor-complex-self-fk-insert-select-and-group-expr.354891b4ce.a1.json");
        var snapshots = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        using FileStream stream = File.OpenRead(recordPath);
        using JsonDocument doc = JsonDocument.Parse(stream);
        string? lastLabel = null;
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            string kind = ev.GetProperty("event").GetString()!;
            if (kind == "files" && ev.TryGetProperty("label", out JsonElement labelEl))
            {
                lastLabel = labelEl.GetString();
            }
            else if (kind == "handle"
                && lastLabel is not null
                && ev.TryGetProperty("op", out JsonElement opEl) && opEl.GetString() == "read"
                && ev.TryGetProperty("bytes", out JsonElement bytesEl)
                && !snapshots.ContainsKey(lastLabel))
            {
                snapshots[lastLabel] = Convert.FromHexString(bytesEl.GetString()!);
            }
        }
        return snapshots;
    }

    private sealed class DirectPub(MemoryDatabaseFile file) : IPublicationTarget
    {
        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            failure = null;
            return file;
        }
    }

    private sealed class NoRules : IMutationRuleBinder
    {
        public static readonly NoRules Instance = new();
        public IFieldDefault? BindDefault(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted) { notAdmitted = "no-default"; return null; }
        public IMutationRule? BindFieldRule(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted) { notAdmitted = "no-field-rule"; return null; }
        public IMutationRule? BindTableRule(TableDefinition table, string text, out string? notAdmitted) { notAdmitted = "no-table-rule"; return null; }
    }

    private static byte[] BuildSyntheticAppendOnlyImage(
        Guid vhGuid,
        Guid vhTypeGuid,
        Guid vhModGuid,
        Guid flatGuid,
        DateTime historyTimestamp,
        string[]? noteHistory = null,
        bool addExtraMemoCol = false,
        bool includeIdCounter = true)
    {
        byte[] img = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTs), D);
        using var file = new MemoryDatabaseFile(img, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 256);
        var pub = new DirectPub(file);
        using var ws = new TransactionCoordinator(new LockerId(1)) { Publisher = pub, Clock = static () => TimeSpan.Zero };

        ulong pages = file.PageCount;
        List<NewField> cols =
        [
            new("ID", includeIdCounter ? NewFieldType.Counter : NewFieldType.Long),
            new("Title", NewFieldType.Text, Size: 20),
            new("Notes", NewFieldType.Memo),
        ];
        if (addExtraMemoCol)
        {
            cols.Add(new NewField("ExtraMemo", NewFieldType.Memo));
        }

        SchemaOutcome create = new SchemaWriter(cache, D, CatalogBootstrap.Open(cache, D, pages, out _)!, pages, NewDatabaseRequest.GeneralLegacySort)
            .CreateTable(
                ws,
                new CreateTableRequest("T", cols, SchemaRoute.Sql, [new NewIndex("PK_T", ["ID"], PrimaryKey: true)]),
                FixedDateBits,
                FixedDateBits);
        Assert.True(create.Succeeded, create.Refused?.NotWritten ?? create.Accepted.Detail);
        pages = create.ExtentPages;

        SchemaOutcome ao = new SchemaWriter(cache, D, CatalogBootstrap.Open(cache, D, pages, out _)!, pages, NewDatabaseRequest.GeneralLegacySort)
            .SetFieldAppendOnly(
                ws,
                "T",
                "Notes",
                appendOnly: true,
                FixedDateBits,
                vhGuidOverride: vhGuid,
                vhTypeGuidOverride: vhTypeGuid,
                vhModifiedGuidOverride: vhModGuid,
                flatGuidOverride: flatGuid);
        Assert.True(ao.Succeeded, ao.Refused?.NotWritten ?? ao.Accepted.Detail);
        pages = ao.ExtentPages;

        if (addExtraMemoCol)
        {
            SchemaOutcome ao2 = new SchemaWriter(cache, D, CatalogBootstrap.Open(cache, D, pages, out _)!, pages, NewDatabaseRequest.GeneralLegacySort)
                .SetFieldAppendOnly(ws, "T", "ExtraMemo", appendOnly: true, FixedDateBits);
            Assert.True(ao2.Succeeded, ao2.Refused?.NotWritten ?? ao2.Accepted.Detail);
            pages = ao2.ExtentPages;
        }

        if (noteHistory is { Length: > 0 })
        {
            ulong histBits = BitConverter.DoubleToUInt64Bits(historyTimestamp.ToOADate());
            CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, pages, out _, readProperties: true)!;
            CatalogEntry tEntry = cat.LocalTables(D).Single(e => e.Name == "T");
            byte[] snap = file.Snapshot();
            TableDefSegmentView seg = TableDefSegmentView.Open((uint)tEntry.Id, p => snap.AsMemory((int)(p * D.PageSize), D.PageSize), D, 64, out _)!;
            TableDefinition def = TableDefDecoder.Decode(seg, (uint)tEntry.Id, D, out _)!;
            PropertyBlob blob = PropertyBlob.Read(tEntry.Properties!, out _)!;

            using MutationSemantics sem = MutationSemantics.Compile("T", def, blob, NoRules.Instance, D.IndexDescriptor);
            var ctx = new TableEditContext(sem, new StoredUniqueProbe(cache, D, def, pages), 1033, false, new TableFootprints(cache, D, def, pages))
            {
                AfterRowMutation = (w, kind, newVals, oldVals) =>
                    ComplexVersionHistory.RecordIfNeeded(
                        cache, D, cat, file.PageCount, 1033, sem, tEntry.Id, NoRules.Instance, w, kind, newVals, oldVals,
                        nowDateBits: () => histBits),
            };
            using PopulationCursor cur = PopulationCursor.Open(new PageSource(cache, ws), D, def, pages, forwardOnly: false, out _)!;
            using var frame = new EditFrame(ctx, cur, ws);

            Assert.True(frame.AddNew().Succeeded);
            if (!includeIdCounter)
            {
                Assert.True(frame.AssignNative(def.FindColumn("ID")!, new NativeValue(NativeKind.Long) { Integer = 1, Bits = 1 }).Succeeded);
            }
            Assert.True(frame.AssignNative(def.FindColumn("Title")!, new NativeValue(NativeKind.Text) { Text = "row1" }).Succeeded);
            Assert.True(frame.AssignNative(def.FindColumn("Notes")!, new NativeValue(NativeKind.Text) { Text = noteHistory[0] }).Succeeded);
            UpdateOutcome ins = frame.Update();
            Assert.True(ins.Succeeded, ins.Detail ?? ins.Error?.ToString());

            for (int i = 1; i < noteHistory.Length; i++)
            {
                Assert.Equal(MoveOutcome.Moved, cur.MoveFirst());
                Assert.True(frame.Edit().Succeeded);
                Assert.True(frame.AssignNative(def.FindColumn("Notes")!, new NativeValue(NativeKind.Text) { Text = noteHistory[i] }).Succeeded);
                UpdateOutcome upd = frame.Update();
                Assert.True(upd.Succeeded, upd.Detail ?? upd.Error?.ToString());
            }
        }

        if (ws.NeedsCloseCommit(cache))
        {
            Assert.Equal(MutationOpen.None, ws.PublishCloseCommit(cache).Open);
        }
        return file.Snapshot();
    }

    private static void AssertMatched(string context, NativeImageVerdict verdict)
    {
        Assert.True(
            verdict.Status == ComparisonStatus.Matched && verdict.Findings.Count == 0,
            $"{context}: expected Matched (0 findings), got {verdict.Status} ({verdict.Findings.Count} finding(s)): "
            + string.Join(" || ", verdict.Findings.Select(f => $"{f.View}/{f.Code}@{f.Path}: {f.Message} [exp={f.Expected} act={f.Actual}]")));
    }

    [Fact]
    public void R77_after_cx_src_close_and_after_cx_compact_match_with_zero_findings()
    {
        // evidence/r-q77-lab-ready-gate/compactor-complex-self-fk-insert-select-and-group-expr (354891b4ce.a1):
        // Verify standalone + CompactDatabase on kept after-cx-src-close compared against kept after-cx-compact.
        Dictionary<string, byte[]> snaps = ReadR77Snapshots();
        byte[] aceCxSrc = snaps["after-cx-src-close"];
        byte[] aceCxCompact = snaps["after-cx-compact"];

        NativeImageReport srcReport = NativeImageInspector.VerifyStandalone(aceCxSrc, D);
        Assert.True(srcReport.IsValid, string.Join("; ", srcReport.Findings.Select(f => $"{f.Code}@{f.Path}: {f.Message}")));
        NativeImageReport compactReport = NativeImageInspector.VerifyStandalone(aceCxCompact, D);
        Assert.True(compactReport.IsValid, string.Join("; ", compactReport.Findings.Select(f => $"{f.Code}@{f.Path}: {f.Message}")));

        // 1. Compacting kept after-cx-src-close matches ACE 16's after-cx-compact with 0 findings despite dynamic MSysComplexTypeVH_* page ID.
        CompactResult compacted = DatabaseCompactor.Compact(
            aceCxSrc,
            new CompactRequest(FileFormat.Ace2007, CreationDateBits: FixedDateBits),
            D);
        Assert.True(compacted.Succeeded, $"{compacted.FailureKind} {compacted.NotModelledTag} {compacted.Detail}");
        AssertMatched("r-q77 after-cx-compact", NativeImageComparison.Compare(aceCxCompact, compacted.Image!, D));

        // 2. Comparing after-cx-src-close against itself and after-cx-compact against itself matches,
        //    and ACE's VersionHistory_<guid> column/index/type-table/flat-table names all match our strict predicates.
        AssertMatched("r-q77 src vs src", NativeImageComparison.Compare(aceCxSrc, aceCxSrc, D));
        AssertMatched("r-q77 compact vs compact", NativeImageComparison.Compare(aceCxCompact, aceCxCompact, D));

        InspectedTable tcx = srcReport.UserTables.Single(t => t.Entry.Name == "TCx");
        ColumnDescriptor vhCol = tcx.Definition.Columns.Single(c => c.Name.StartsWith("VersionHistory_", StringComparison.Ordinal));
        Assert.Equal("VersionHistory_F5F8918F-0A3F-4DA9-AE71-184EE5012880", vhCol.Name);
        Assert.True(NativeImageComparison.IsGeneratedVersionHistoryColumnName(vhCol.Name), vhCol.Name);
        LogicalIndex vhIdx = tcx.Definition.LogicalIndexes.Single(l => l.Name.StartsWith("VersionHistory_", StringComparison.Ordinal));
        Assert.True(NativeImageComparison.IsGeneratedVersionHistoryIndexName(vhIdx.Name, vhCol.Name), $"index={vhIdx.Name} col={vhCol.Name}");
        // Gate 4 Finding 1: unrecorded {VersionHistory_GUID36}_{12-HEX} format must NOT be accepted.
        Assert.False(NativeImageComparison.IsGeneratedVersionHistoryIndexName($"{vhCol.Name}_0123456789AB", vhCol.Name));
        InspectedTable vhType = srcReport.SystemTables.Single(t => t.Entry.Name.StartsWith("MSysComplexTypeVH_", StringComparison.Ordinal));
        Assert.True(NativeImageComparison.IsGeneratedVersionHistoryTypeTableName(vhType.Entry.Name), vhType.Entry.Name);
        ColumnDescriptor vhMod = vhType.Definition.Columns.Single(c => c.Name.StartsWith("Modified_", StringComparison.Ordinal));
        Assert.Equal("Modified_F9B5E312-4155-4c59-9AAE-391C1B295827", vhMod.Name);
        Assert.True(NativeImageComparison.IsGeneratedVersionHistoryModifiedColumnName(vhMod.Name), vhMod.Name);
    }

    [Fact]
    public void Create_cx_history_accdb_canonicalizes_vh_type_and_flat_guids_with_zero_schema_findings_and_preserves_row_diffs()
    {
        // evidence/r-fix-cat-txn/create-cx-history-accdb (f1375ec3f6.a1):
        // ACE 16 emits fixed VersionHistory_F5F8918F-0A3F-4DA9-AE71-184EE5012880 and Modified_F9B5E312-4155-4c59-9AAE-391C1B295827,
        // while randomizing MSysComplexTypeVH_<32hex>, f_<32hex>_VersionHistory_*, and host VersionHistory_*_<32hex> index.
        // With Wave 155 SchemaWriter ACE 16 VersionHistory parity (_VersionHistory_*, lowercase 4c59 Modified_*, FixedOffset=0,
        // VariableIndex), independent random vhTypeGuid & flatGuid yield ZERO View 1 CatalogAndSchema findings against ACE 16,
        // while missing logical rows still surface honestly as View 2 LogicalRows faults.
        byte[] oracleBytes = LoadArtifactBySha("348cc538f83ba1b15d56e4f3a509ba8e8f586df9e3cf0b2cd34fd6593bf19d1a");
        byte[] candidateBytes = BuildSyntheticAppendOnlyImage(
            vhGuid: Guid.Parse("F5F8918F-0A3F-4DA9-AE71-184EE5012880"),
            vhTypeGuid: Guid.Parse("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"),
            vhModGuid: Guid.Parse("F9B5E312-4155-4C59-9AAE-391C1B295827"),
            flatGuid: Guid.Parse("BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB"),
            historyTimestamp: FixedTs);

        NativeImageVerdict verdict = NativeImageComparison.Compare(oracleBytes, candidateBytes, D);
        Assert.Equal(ComparisonStatus.Mismatched, verdict.Status);

        // Zero VersionHistory schema findings across MSysComplexTypeVH_*, f_*_VersionHistory_*, host VersionHistory_*
        // column/index, MSysComplexColumns, MSysACEs, and Owner across distinct MSysComplexTypeVH & flat GUIDs!
        // The only View 1 differences left are the synthetic empty-SQL-Notes setup vs oracle's 3-row DAO-AddField Notes
        // (table[T].AutoNumber, table[T].ComplexAutoNumber, table[T].col[3:Notes] sort 1033/0/0 vs 0/0/0, plus
        // AllowZeroLength/Required on Notes which DAO AddField writes and SQL-created AppendOnly Memo omits per
        // evidence/r-q110-ready-gate/ddl-compact-and-field-properties-edges-accdb-mdb ac089f671a.a1 hao1->hao2).
        StructuralFinding[] schemaFindings = [.. verdict.Findings.Where(f => f.View == StructuralView.CatalogAndSchema)];
        Assert.Equal(5, schemaFindings.Length);
        Assert.Contains(schemaFindings, f => f.Code == "SchemaAutoNumberMismatch" && f.Path == "table[T].AutoNumber");
        Assert.Contains(schemaFindings, f => f.Code == "SchemaComplexAutoNumberMismatch" && f.Path == "table[T].ComplexAutoNumber");
        Assert.Contains(schemaFindings, f => f.Code == "SchemaColumnMismatch" && f.Path == "table[T].col[3:Notes]");
        Assert.Contains(schemaFindings, f => f.Code == "SchemaMissingProperty" && f.Path == "table[T].Properties.ColumnValues[Notes].AllowZeroLength");
        Assert.Contains(schemaFindings, f => f.Code == "SchemaMissingProperty" && f.Path == "table[T].Properties.ColumnValues[Notes].Required");

        // Missing logical rows (oracle has rows in T / f_*_VersionHistory_*, synthetic candidate is empty) still fail View 2 honestly.
        Assert.Contains(verdict.Findings, f => f.View == StructuralView.LogicalRows && f.Severity == StructuralSeverity.Fault);
    }

    [Fact]
    public void VersionHistory_canonicalization_matches_across_distinct_vh_type_flat_guids_and_timestamps_and_catches_all_real_faults()
    {
        Guid aceVhGuid = Guid.Parse("F5F8918F-0A3F-4DA9-AE71-184EE5012880");
        Guid aceModGuid = Guid.Parse("F9B5E312-4155-4C59-9AAE-391C1B295827");

        byte[] left = BuildSyntheticAppendOnlyImage(
            vhGuid: aceVhGuid,
            vhTypeGuid: Guid.Parse("11111111222233334444555555555555"),
            vhModGuid: aceModGuid,
            flatGuid: Guid.Parse("99999999888877776666555555555555"),
            historyTimestamp: new DateTime(2025, 1, 10, 8, 30, 0, DateTimeKind.Utc),
            noteHistory: ["v1", "v2", "v3"]);

        byte[] right = BuildSyntheticAppendOnlyImage(
            vhGuid: aceVhGuid,
            vhTypeGuid: Guid.Parse("FEDCBA9876543210FEDCBA9876543210"),
            vhModGuid: aceModGuid,
            flatGuid: Guid.Parse("0123456789ABCDEF0123456789ABCDEF"),
            historyTimestamp: new DateTime(2026, 12, 19, 17, 45, 12, DateTimeKind.Utc),
            noteHistory: ["v1", "v2", "v3"]);

        // Positive: distinct MSysComplexTypeVH_<32hex>, f_<32hex>_*, host VersionHistory_*_<32hex> index, and wall-clock timestamps all match!
        AssertMatched("synthetic VH distinct type/flat GUIDs & timestamps", NativeImageComparison.Compare(left, right, D));
        CompactResult leftCompacted = DatabaseCompactor.Compact(left, new CompactRequest(FileFormat.Ace2007, CreationDateBits: FixedDateBits), D);
        Assert.True(leftCompacted.Succeeded, leftCompacted.Detail);
        CompactResult rightCompacted = DatabaseCompactor.Compact(right, new CompactRequest(FileFormat.Ace2007, CreationDateBits: FixedDateBits), D);
        Assert.True(rightCompacted.Succeeded, rightCompacted.Detail);
        AssertMatched("synthetic VH compacted distinct type/flat GUIDs & timestamps", NativeImageComparison.Compare(leftCompacted.Image!, rightCompacted.Image!, D));

        // Negative 0a (Gate 4 Finding 1): mismatched VersionHistory_<GUID36> column name STILL fails View 1 (not wildcard-erased).
        byte[] wrongVhGuid = BuildSyntheticAppendOnlyImage(
            vhGuid: Guid.Parse("87654321-AAAA-BBBB-CCCC-DDDDDDDDDDDD"),
            vhTypeGuid: Guid.Parse("FEDCBA9876543210FEDCBA9876543210"),
            vhModGuid: aceModGuid,
            flatGuid: Guid.Parse("0123456789ABCDEF0123456789ABCDEF"),
            historyTimestamp: new DateTime(2026, 12, 19, 17, 45, 12, DateTimeKind.Utc),
            noteHistory: ["v1", "v2", "v3"]);
        NativeImageVerdict wrongVhGuidVerdict = NativeImageComparison.Compare(left, wrongVhGuid, D);
        Assert.Equal(ComparisonStatus.Mismatched, wrongVhGuidVerdict.Status);
        Assert.Contains(wrongVhGuidVerdict.Findings, f => f.Code == "SchemaColumnMismatch" && f.Path.Contains("VersionHistory_", StringComparison.Ordinal));

        // Negative 0b (Gate 4 Finding 1): mismatched Modified_<GUID36> column name STILL fails View 1 (not wildcard-erased).
        byte[] wrongModGuid = BuildSyntheticAppendOnlyImage(
            vhGuid: aceVhGuid,
            vhTypeGuid: Guid.Parse("FEDCBA9876543210FEDCBA9876543210"),
            vhModGuid: Guid.Parse("0F1E2D3C-4B5A-6978-8796-A5B4C3D2E1F0"),
            flatGuid: Guid.Parse("0123456789ABCDEF0123456789ABCDEF"),
            historyTimestamp: new DateTime(2026, 12, 19, 17, 45, 12, DateTimeKind.Utc),
            noteHistory: ["v1", "v2", "v3"]);
        NativeImageVerdict wrongModGuidVerdict = NativeImageComparison.Compare(left, wrongModGuid, D);
        Assert.Equal(ComparisonStatus.Mismatched, wrongModGuidVerdict.Status);
        Assert.Contains(wrongModGuidVerdict.Findings, f => f.Code == "SchemaComplexColumnMismatch" && f.Severity == StructuralSeverity.Fault);

        // Negative 1: Memo payload mismatch in f_*_VersionHistory_* STILL fails View 2.
        byte[] wrongPayload = BuildSyntheticAppendOnlyImage(
            vhGuid: aceVhGuid,
            vhTypeGuid: Guid.Parse("FEDCBA9876543210FEDCBA9876543210"),
            vhModGuid: aceModGuid,
            flatGuid: Guid.Parse("0123456789ABCDEF0123456789ABCDEF"),
            historyTimestamp: new DateTime(2026, 12, 19, 17, 45, 12, DateTimeKind.Utc),
            noteHistory: ["v1", "v2_tampered", "v3"]);
        NativeImageVerdict payloadVerdict = NativeImageComparison.Compare(left, wrongPayload, D);
        Assert.Equal(ComparisonStatus.Mismatched, payloadVerdict.Status);
        Assert.Contains(payloadVerdict.Findings, f => f.View == StructuralView.LogicalRows && f.Severity == StructuralSeverity.Fault);

        // Negative 2: Missing history version row STILL fails View 2.
        byte[] missingRow = BuildSyntheticAppendOnlyImage(
            vhGuid: aceVhGuid,
            vhTypeGuid: Guid.Parse("FEDCBA9876543210FEDCBA9876543210"),
            vhModGuid: aceModGuid,
            flatGuid: Guid.Parse("0123456789ABCDEF0123456789ABCDEF"),
            historyTimestamp: new DateTime(2026, 12, 19, 17, 45, 12, DateTimeKind.Utc),
            noteHistory: ["v1", "v3"]);
        NativeImageVerdict missingRowVerdict = NativeImageComparison.Compare(left, missingRow, D);
        Assert.Equal(ComparisonStatus.Mismatched, missingRowVerdict.Status);
        Assert.Contains(missingRowVerdict.Findings, f => f.View == StructuralView.LogicalRows && f.Severity == StructuralSeverity.Fault);

        // Negative 3: Extra AppendOnly Memo column in MSysComplexTypeVH_* / f_*_VersionHistory_* STILL fails View 1.
        byte[] extraMemo = BuildSyntheticAppendOnlyImage(
            vhGuid: aceVhGuid,
            vhTypeGuid: Guid.Parse("FEDCBA9876543210FEDCBA9876543210"),
            vhModGuid: aceModGuid,
            flatGuid: Guid.Parse("0123456789ABCDEF0123456789ABCDEF"),
            historyTimestamp: FixedTs,
            noteHistory: ["v1", "v2", "v3"],
            addExtraMemoCol: true);
        NativeImageVerdict extraMemoVerdict = NativeImageComparison.Compare(left, extraMemo, D);
        Assert.Equal(ComparisonStatus.Mismatched, extraMemoVerdict.Status);
        Assert.Contains(extraMemoVerdict.Findings, f => f.Code == "SchemaComplexColumnMismatch" && f.Severity == StructuralSeverity.Fault);

        // Negative 4: Corrupted MSysComplexColumns.ComplexTypeObjectID (pointing to nonexistent page 999) STILL fails View 1.
        byte[] badTypeObj = (byte[])right.Clone();
        NativeImageReport rightReport = NativeImageInspector.VerifyStandalone(badTypeObj, D);
        InspectedTable cc = rightReport.SystemTables.Single(t => t.Entry.Name == "MSysComplexColumns");
        int typeColOff = cc.Definition.FindColumn("ComplexTypeObjectID")!.FixedOffset;
        RowId ccRid = cc.Rows[0].Root;
        int ccPageOff = (int)(ccRid.Page * (long)D.PageSize);
        SlotView ccSlot = DataPages.CheckedSlot(badTypeObj.AsSpan(ccPageOff, D.PageSize), ccRid.Row, D, out _)!.Value;
        BinaryPrimitives.WriteInt32LittleEndian(badTypeObj.AsSpan(ccPageOff + ccSlot.Start + 2 + typeColOff, 4), 999);
        NativeImageVerdict badTypeVerdict = NativeImageComparison.Compare(left, badTypeObj, D);
        Assert.Equal(ComparisonStatus.Mismatched, badTypeVerdict.Status);
        Assert.Contains(badTypeVerdict.Findings, f => f.Code == "SchemaComplexColumnsBadTypeObject" && f.Severity == StructuralSeverity.Fault);

        // Negative 5: Mutating MSysACEs.FInheritable on MSysComplexTypeVH_* (false -> true) STILL fails View 1.
        byte[] badVhAce = (byte[])right.Clone();
        InspectedTable vhType = rightReport.SystemTables.Single(t => t.Entry.Name.StartsWith("MSysComplexTypeVH_", StringComparison.Ordinal));
        InspectedTable aces = rightReport.SystemTables.Single(t => t.Entry.Name == "MSysACEs");
        int aceObjIdx = aces.Definition.FindColumn("ObjectId")!.Ordinal;
        int aceInhCol = aces.Definition.FindColumn("FInheritable")!.Ordinal;
        InspectedRow vhAceRow = aces.Rows.First(r => r.Values[aceObjIdx].Kind == NativeKind.Long && r.Values[aceObjIdx].Integer == vhType.Entry.Id);
        int acePageOff = (int)(vhAceRow.Root.Page * (long)D.PageSize);
        SlotView aceSlot = DataPages.CheckedSlot(badVhAce.AsSpan(acePageOff, D.PageSize), vhAceRow.Root.Row, D, out _)!.Value;
        Span<byte> aceBytes = badVhAce.AsSpan(acePageOff + aceSlot.Start, aceSlot.Length);
        // Boolean column FInheritable is encoded in the trailing null-bitmap bit at its column ordinal.
        int nullBytes = (aces.Definition.Columns.Count + 7) / 8;
        int bitPos = aceInhCol;
        aceBytes[aceBytes.Length - nullBytes + (bitPos / 8)] ^= (byte)(1 << (bitPos % 8));
        NativeImageVerdict badAceVerdict = NativeImageComparison.Compare(left, badVhAce, D);
        Assert.Equal(ComparisonStatus.Mismatched, badAceVerdict.Status);
        Assert.Contains(badAceVerdict.Findings, f => f.Code is "SchemaMissingAce" or "SchemaExtraAce" && f.Severity == StructuralSeverity.Fault);

        // Negative 6: Orphan row in f_*_VersionHistory_* (ComplexID not referenced by parent T) STILL fails View 2.
        byte[] orphanVh = (byte[])right.Clone();
        InspectedTable vhFlat = rightReport.UserTables.Single(t => t.Entry.Name.Contains("_VersionHistory_", StringComparison.Ordinal));
        RowId vhRow0 = vhFlat.Rows[0].Root;
        int vhPageOff = (int)(vhRow0.Page * (long)D.PageSize);
        SlotView vhSlot = DataPages.CheckedSlot(orphanVh.AsSpan(vhPageOff, D.PageSize), vhRow0.Row, D, out _)!.Value;
        Span<byte> vhRowBytes = orphanVh.AsSpan(vhPageOff + vhSlot.Start, vhSlot.Length);
        // Overwrite the 4-byte ComplexID (value 1) with unreferenced ComplexID 777 in the variable column payload.
        int idColVarIdx = vhFlat.Definition.Columns.Single(c => (c.ExtendedFlags & 0x08) != 0).VariableIndex;
        int varCountOff = vhSlot.Length - ((vhFlat.Definition.Columns.Count + 7) / 8) - 2;
        ushort varCount = BinaryPrimitives.ReadUInt16LittleEndian(vhRowBytes.Slice(varCountOff, 2));
        Assert.True(idColVarIdx < varCount);
        int varTableStart = varCountOff - 2 * (varCount + 1);
        ushort idStart = BinaryPrimitives.ReadUInt16LittleEndian(vhRowBytes.Slice(varTableStart + 2 * (varCount - idColVarIdx), 2));
        BinaryPrimitives.WriteInt32LittleEndian(vhRowBytes.Slice(idStart, 4), 777);
        NativeImageVerdict orphanVerdict = NativeImageComparison.Compare(left, orphanVh, D);
        Assert.Equal(ComparisonStatus.Mismatched, orphanVerdict.Status);
        Assert.Contains(orphanVerdict.Findings, f => f.Code == "ComplexOrphanFlatRow" && f.Severity == StructuralSeverity.Fault);

        // Negative 7: Nulling Modified_<GUID> timestamp in f_*_VersionHistory_* STILL fails View 2 (valid OA DateTime != Null).
        byte[] nullMod = (byte[])right.Clone();
        ColumnDescriptor modCol = vhFlat.Definition.Columns.Single(c => c.Name.StartsWith("Modified_", StringComparison.Ordinal));
        int modColIdx = modCol.Ordinal;
        Span<byte> nullModRowBytes = nullMod.AsSpan(vhPageOff + vhSlot.Start, vhSlot.Length);
        int vhNullBytes = (vhFlat.Definition.Columns.Count + 7) / 8;
        nullModRowBytes[nullModRowBytes.Length - vhNullBytes + (modColIdx / 8)] &= (byte)~(1 << (modColIdx % 8));
        NativeImageVerdict nullModVerdict = NativeImageComparison.Compare(left, nullMod, D);
        Assert.Equal(ComparisonStatus.Mismatched, nullModVerdict.Status);
        Assert.Contains(nullModVerdict.Findings, f => f.View == StructuralView.LogicalRows && f.Severity == StructuralSeverity.Fault);

        // Negative 8 (Gate 4 Finding 5): Out-of-OA-range finite DateTime (1e300) in Modified_<GUID> STILL fails View 2.
        byte[] badOaMod = (byte[])right.Clone();
        Span<byte> badOaRowBytes = badOaMod.AsSpan(vhPageOff + vhSlot.Start, vhSlot.Length);
        int modVarIdx = modCol.VariableIndex;
        Assert.True(modVarIdx < varCount);
        ushort modStart = BinaryPrimitives.ReadUInt16LittleEndian(badOaRowBytes.Slice(varTableStart + 2 * (varCount - modVarIdx), 2));
        BinaryPrimitives.WriteInt64LittleEndian(badOaRowBytes.Slice(modStart, 8), BitConverter.DoubleToInt64Bits(1e300));
        NativeImageVerdict badOaVerdict = NativeImageComparison.Compare(left, badOaMod, D);
        Assert.Equal(ComparisonStatus.Mismatched, badOaVerdict.Status);
        Assert.Contains(badOaVerdict.Findings, f => f.View == StructuralView.LogicalRows && f.Severity == StructuralSeverity.Fault);
    }
}
