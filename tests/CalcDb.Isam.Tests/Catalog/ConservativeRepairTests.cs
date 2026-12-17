using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CalcDb.Catalog;
using CalcDb.Catalog.Repair;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Isam.Tests.Catalog;

/// <summary>
/// Verification of <see cref="ConservativeRepairer"/>, <see cref="DamageClassifier"/>, and
/// <see cref="SalvageManifest"/> across ACCDB (<see cref="FileFormat.Ace2007"/>) and Jet 4 MDB
/// (<see cref="FileFormat.Jet4"/>) (W-L4/conservative-repair, II-14 §25, Figure F-175, T-PLAT-49, T-PLAT-50, R-REBUILD-1).
/// </summary>
public sealed class ConservativeRepairTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly DateTime FixedTimestamp = new(2026, 11, 20, 10, 0, 0, DateTimeKind.Unspecified);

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
            Pages = Math.Max(Pages, Cache.KnownExtentPages);
            CatalogSnapshot cat = CatalogBootstrap.Open(Cache, D, Pages, out _, readProperties: false)!;
            return new SchemaWriter(Cache, D, cat, Pages, NewDatabaseRequest.GeneralLegacySort);
        }

        public (TableDefinition Table, TableEditContext Context, MutationSemantics Semantics) OpenTable(string name)
        {
            Pages = Math.Max(Pages, Cache.KnownExtentPages);
            CatalogSnapshot cat = CatalogBootstrap.Open(Cache, D, Pages, out _, readProperties: true)!;
            CatalogEntry entry = cat.Entries.Single(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase) && e.ParentId == cat.TablesContainer);
            TableDefSegmentView seg = TableDefSegmentView.Open((uint)entry.Id, page =>
            {
                using PagePin pin = Cache.Pin(page).Pin!;
                return pin.Bytes.ToArray();
            }, D, 16, out _)!;
            TableDefinition raw = TableDefDecoder.Decode(seg, (uint)entry.Id, D, out _)!;
            PropertyBlob? props = entry.Properties is { Length: > 0 } rawProps ? PropertyBlob.Read(rawProps, out _) : null;
            var binder = new ExpressionRuleBinder(new ExpressionContext(
                7177, TextCompareMode.Database, DatabaseCollation.For(NewDatabaseRequest.GeneralLegacySort), ExpressionUse.Query));
            MutationSemantics sem = MutationSemantics.Compile(name, raw, props, binder, D.IndexDescriptor);
            var footprints = new TableFootprints(Cache, D, raw, Pages);
            var probe = new StoredUniqueProbe(Cache, D, raw, Pages);
            var ctx = new TableEditContext(sem, probe, 7177, hasRelationships: false, footprints: footprints);
            return (raw, ctx, sem);
        }

        public void Close()
        {
            if (Workspace.NeedsCloseCommit(Cache))
            {
                Assert.Equal(MutationOpen.None, Workspace.PublishCloseCommit(Cache).Open);
            }
            Pages = Math.Max(File.PageCount, Cache.KnownExtentPages);
        }

        public byte[] Snapshot() => File.Snapshot();

        public void Dispose()
        {
            Workspace.Dispose();
            File.Dispose();
        }
    }

    private static NativeVariant I4(int value) => new() { Vt = (ushort)VarType.I4, Int64 = (uint)value };

    private static unsafe NativeVariant Bstr(string text, List<OwnedVariant> cleanup)
    {
        OwnedVariant owned = OwnedVariant.FromText(text);
        cleanup.Add(owned);
        return *owned.Pointer;
    }

    private static byte[] BuildSampleDatabase(FileFormat format, bool withMemo = false, bool withSecondTable = false)
    {
        NewDatabaseRequest req = format == FileFormat.Ace2007
            ? NewDatabaseRequest.AccdbGeneral(FixedTimestamp)
            : NewDatabaseRequest.Jet4MdbGeneral(FixedTimestamp);
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(req, D);
        ulong dateBits = BitConverter.DoubleToUInt64Bits(FixedTimestamp.ToOADate());

        using var session = new MemorySession(empty);
        var fields = new List<NewField>
        {
            new("ID", NewFieldType.Long),
            new("K", NewFieldType.Text, Size: 40),
        };
        if (withMemo)
        {
            fields.Add(new NewField("Notes", NewFieldType.Memo));
        }

        SchemaOutcome t1 = session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest(
                "Items",
                fields,
                SchemaRoute.Sql,
                Indexes:
                [
                    new NewIndex("PK_Items", ["ID"], PrimaryKey: true),
                ]),
            dateCreateBits: dateBits,
            dateUpdateBits: dateBits);
        Assert.True(t1.Succeeded, $"{t1.Refused} {t1.Accepted}");
        session.Close();

        SchemaOutcome ix1 = session.Writer().CreateIndex(
            session.Workspace,
            new CreateIndexRequest("Items", new NewIndex("IX_Items_K", ["K"], PrimaryKey: false, Unique: false), SchemaRoute.Sql),
            dateUpdateBits: dateBits);
        Assert.True(ix1.Succeeded, $"{ix1.Refused} {ix1.Accepted}");
        session.Close();

        (TableDefinition table, TableEditContext ctx, MutationSemantics sem) = session.OpenTable("Items");
        using (sem)
        using (var cursor = TableCursor.Open(session.Cache, D, table, session.Pages, 1, out _))
        {
            Assert.NotNull(cursor);
            var frame = new EditFrame(ctx, cursor!, session.Workspace);
            var cleanup = new List<OwnedVariant>();
            try
            {
                (int Id, string K, string? Note)[] rows =
                [
                    (10, "bravo", "short intact note"),
                    (20, "alpha", withMemo ? new string('Z', 5000) : "second"),
                    (30, "charlie", "third"),
                    (40, "delta", "fourth"),
                ];
                foreach ((int id, string k, string? note) in rows)
                {
                    Assert.True(frame.AddNew().Succeeded);
                    Assert.True(frame.Assign(table.Columns[0], I4(id)).Succeeded);
                    Assert.True(frame.Assign(table.Columns[1], Bstr(k, cleanup)).Succeeded);
                    if (withMemo && note is not null)
                    {
                        Assert.True(frame.Assign(table.Columns[2], Bstr(note, cleanup)).Succeeded);
                    }
                    UpdateOutcome upd = frame.Update();
                    Assert.True(upd.Succeeded, $"{upd.Error} {upd.Detail}");
                }
            }
            finally
            {
                foreach (OwnedVariant o in cleanup) o.Dispose();
            }
        }
        session.Close();

        if (withSecondTable)
        {
            SchemaOutcome t2 = session.Writer().CreateTable(
                session.Workspace,
                new CreateTableRequest(
                    "Other",
                    [new NewField("ID", NewFieldType.Long), new NewField("Label", NewFieldType.Text, Size: 20)],
                    SchemaRoute.Sql,
                    Indexes: [new NewIndex("PK_Other", ["ID"], PrimaryKey: true)]),
                dateCreateBits: dateBits,
                dateUpdateBits: dateBits);
            Assert.True(t2.Succeeded, $"{t2.Refused} {t2.Accepted}");
            session.Close();

            (TableDefinition otherDef, TableEditContext otherCtx, MutationSemantics otherSem) = session.OpenTable("Other");
            using (otherSem)
            using (var cursor = TableCursor.Open(session.Cache, D, otherDef, session.Pages, 1, out _))
            {
                Assert.NotNull(cursor);
                var frame = new EditFrame(otherCtx, cursor!, session.Workspace);
                var cleanup = new List<OwnedVariant>();
                try
                {
                    Assert.True(frame.AddNew().Succeeded);
                    Assert.True(frame.Assign(otherDef.Columns[0], I4(101)).Succeeded);
                    Assert.True(frame.Assign(otherDef.Columns[1], Bstr("other-one", cleanup)).Succeeded);
                    Assert.True(frame.Update().Succeeded);
                }
                finally
                {
                    foreach (OwnedVariant o in cleanup) o.Dispose();
                }
            }
            session.Close();
        }

        return session.Snapshot();
    }

    private static (CatalogSnapshot Catalog, TableDefinition Table, List<(int Id, string K, string? Note)> Rows) ReadItemsTable(byte[] image)
    {
        using var file = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 128);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out CatalogFailure? catFail, readProperties: true)!;
        Assert.True(cat is not null, catFail?.ToString());
        CatalogEntry entry = cat.LocalTables(D).Single(t => t.Name == "Items");
        TableDefSegmentView seg = TableDefSegmentView.Open((uint)entry.Id, p =>
        {
            using PagePin pin = cache.Pin(p).Pin!;
            return pin.Bytes.ToArray();
        }, D, 16, out _)!;
        TableDefinition table = TableDefDecoder.Decode(seg, (uint)entry.Id, D, out _)!;

        var rows = new List<(int, string, string?)>();
        using var cursor = TableCursor.Open(cache, D, table, file.PageCount, 1, out _)!;
        Assert.NotNull(cursor);
        MoveOutcome mv = cursor.MoveFirst();
        while (mv == MoveOutcome.Moved)
        {
            int id = (int)cursor.Read(table.Columns[0]).Value.Integer;
            string k = cursor.Read(table.Columns[1]).Value.Text ?? "";
            string? note = table.Columns.Count > 2 ? cursor.Read(table.Columns[2]).Value.Text : null;
            rows.Add((id, k, note));
            mv = cursor.MoveNext();
        }
        return (cat, table, rows);
    }

    // -------------------------------------------------------------------------
    // 1. Clean ACCDB & Jet 4 MDB controls (T-PLAT-49)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(FileFormat.Ace2007)]
    [InlineData(FileFormat.Jet4)]
    public void Salvage_clean_database_returns_CleanNoRepairNeeded_lossless_and_touches_no_source_bytes(FileFormat format)
    {
        byte[] source = BuildSampleDatabase(format, withMemo: true, withSecondTable: true);
        byte[] sourceBeforeHash = SHA256.HashData(source);

        ConservativeRepairResult result = ConservativeRepairer.Salvage(source);

        Assert.Equal(sourceBeforeHash, SHA256.HashData(source));
        Assert.Equal(RepairStatus.CleanNoRepairNeeded, result.Manifest.Status);
        Assert.True(result.Manifest.IsLossless);
        Assert.Equal(format, result.Manifest.Format);
        Assert.Equal(AccessFailureKind.None, result.Manifest.AccessFailureKind);
        Assert.Empty(result.Manifest.Entries);
        Assert.Equal(0, result.Manifest.RebuiltIndexCount);
        Assert.Equal(0, result.Manifest.SuppressedObjectCount);
        Assert.NotNull(result.DestinationImage);
        Assert.NotSame(source, result.DestinationImage);

        InspectionReport inspect = Inspector.Inspect(result.DestinationImage!, D);
        Assert.Equal(ProfileRefusal.None, inspect.Refusal);
        Assert.Empty(inspect.Problems);

        (_, _, List<(int Id, string K, string? Note)> rows) = ReadItemsTable(result.DestinationImage!);
        Assert.Equal(4, rows.Count);
        Assert.Equal(5000, rows.Single(r => r.Id == 20).Note!.Length);
    }

    // -------------------------------------------------------------------------
    // 2. Damaged index with independently verified complete rows (T-PLAT-49 / F-175)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(FileFormat.Ace2007)]
    [InlineData(FileFormat.Jet4)]
    public void Salvage_damaged_index_with_verified_rows_rebuilds_index_and_records_non_lossless_manifest(FileFormat format)
    {
        byte[] source = BuildSampleDatabase(format);
        (_, TableDefinition itemsDef, _) = ReadItemsTable(source);
        uint ixRoot = itemsDef.PhysicalIndexes[1].RootPage;

        // Surgically corrupt the secondary index root page owner/boundary without touching any data row.
        byte[] damaged = [.. source];
        int ixOffset = (int)(ixRoot * (long)D.PageSize);
        BinaryPrimitives.WriteUInt32LittleEndian(damaged.AsSpan(ixOffset + D.IndexPage.Owner.Offset), 9999u);

        ConservativeRepairResult result = ConservativeRepairer.Salvage(damaged);

        Assert.Equal(RepairStatus.SalvagedWithManifest, result.Manifest.Status);
        Assert.False(result.Manifest.IsLossless);
        Assert.Equal(1, result.Manifest.RebuiltIndexCount);
        SalvageEntry ixEntry = Assert.Single(result.Manifest.Entries, e => e.DamageClass == DamageClass.DamagedIndexWithVerifiedRows);
        Assert.Equal(SalvageOutcomeKind.VerifiedRetained, ixEntry.OutcomeKind);
        Assert.Equal("RebuildIndexFromVerifiedRows", ixEntry.RecoveryAction);
        Assert.Equal("Items", ixEntry.ObjectName);
        Assert.NotNull(result.DestinationImage);

        InspectionReport inspect = Inspector.Inspect(result.DestinationImage!, D);
        Assert.Equal(ProfileRefusal.None, inspect.Refusal);
        Assert.Empty(inspect.Problems);

        // Verify all rows AND index scan on rebuilt destination index.
        using var dstFile = new MemoryDatabaseFile(result.DestinationImage!, D.PageSize);
        var dstCache = new PageCache(dstFile, dstFile.Incarnation, D.PageSize, 128);
        CatalogSnapshot cat = CatalogBootstrap.Open(dstCache, D, dstFile.PageCount, out _, readProperties: false)!;
        CatalogEntry itemsEntry = cat.LocalTables(D).Single(t => t.Name == "Items");
        TableDefSegmentView seg = TableDefSegmentView.Open((uint)itemsEntry.Id, p =>
        {
            using PagePin pin = dstCache.Pin(p).Pin!;
            return pin.Bytes.ToArray();
        }, D, 16, out _)!;
        TableDefinition dstTable = TableDefDecoder.Decode(seg, (uint)itemsEntry.Id, D, out _)!;
        PhysicalIndex kIndex = dstTable.PhysicalIndexes.Single(p =>
            dstTable.LogicalIndexes.Any(l => l.PhysicalNumber == p.Number && l.Name == "IX_Items_K"));

        var nav = new IndexNavigator(new PageSource(dstCache), D, kIndex, dstTable.FirstPage);
        var orderedKeys = new List<string>();
        IndexPosition? pos = nav.First();
        while (pos is { } p)
        {
            using RowView? rv = RowResolver.Resolve(new PageSource(dstCache), D, p.Row, out _);
            Assert.NotNull(rv);
            NativeValue kv = FieldDecoder.Read(rv!.Value, dstTable, dstTable.Columns[1], new PageSource(dstCache), D);
            orderedKeys.Add(kv.Text!);
            pos = nav.Next(p);
        }
        Assert.Null(nav.LastFailure);
        Assert.Equal(["alpha", "bravo", "charlie", "delta"], orderedKeys);
    }

    [Fact]
    public void Salvage_damaged_index_alongside_damaged_data_row_does_not_claim_complete_verified_rows()
    {
        byte[] source = BuildSampleDatabase(FileFormat.Ace2007, withMemo: true);
        (_, TableDefinition itemsDef, _) = ReadItemsTable(source);
        uint ixRoot = itemsDef.PhysicalIndexes[1].RootPage;

        byte[] damaged = [.. source];
        // 1. Corrupt index root page.
        BinaryPrimitives.WriteUInt32LittleEndian(damaged.AsSpan((int)(ixRoot * D.PageSize) + D.IndexPage.Owner.Offset), 9999u);
        // 2. Also corrupt row data page slot count or LVAL chain so rows are NOT independently verified complete.
        uint lvalPage = FindChainedLvalFirstPage(damaged, itemsDef);
        damaged[(int)(lvalPage * D.PageSize) + 4] = (byte)'X'; // break "LVAL" magic

        ConservativeRepairResult result = ConservativeRepairer.Salvage(damaged);

        Assert.Equal(RepairStatus.SalvagedWithManifest, result.Manifest.Status);
        Assert.False(result.Manifest.IsLossless);
        Assert.Equal(0, result.Manifest.RebuiltIndexCount);
        Assert.DoesNotContain(result.Manifest.Entries, e =>
            e.DamageClass == DamageClass.DamagedIndexWithVerifiedRows
            && e.OutcomeKind == SalvageOutcomeKind.VerifiedRetained
            && e.RecoveryAction == "RebuildIndexFromVerifiedRows");
    }

    // -------------------------------------------------------------------------
    // 3. Truncated / cyclic LVAL chain (T-PLAT-49 / F-175)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(FileFormat.Ace2007)]
    [InlineData(FileFormat.Jet4)]
    public void Salvage_truncated_lval_chain_retains_verified_prefix_without_zero_padding_or_intact_publication(FileFormat format)
    {
        byte[] source = BuildSampleDatabase(format, withMemo: true);
        (_, TableDefinition itemsDef, _) = ReadItemsTable(source);
        uint firstLvalPage = FindChainedLvalFirstPage(source, itemsDef);

        // Truncate the LVAL chain: zero out the 4-byte next-page locator at the start of chunk 1 row.
        byte[] damaged = [.. source];
        ReadOnlySpan<byte> pageSpan = damaged.AsSpan((int)(firstLvalPage * D.PageSize), D.PageSize);
        SlotView slot0 = DataPages.CheckedSlot(pageSpan, 0, D, out _)!.Value;
        byte[] expectedPrefix = damaged.AsSpan((int)(firstLvalPage * D.PageSize) + slot0.Start + 4, slot0.Length - 4).ToArray();
        Assert.True(expectedPrefix.Length > 0 && expectedPrefix.Length < 5000);
        damaged.AsSpan((int)(firstLvalPage * D.PageSize) + slot0.Start, 4).Clear();

        ConservativeRepairResult result = ConservativeRepairer.Salvage(damaged);

        Assert.Equal(RepairStatus.SalvagedWithManifest, result.Manifest.Status);
        Assert.False(result.Manifest.IsLossless);
        Assert.True(result.Manifest.EvidencedLossCount >= 1);

        SalvageEntry lvalEntry = Assert.Single(result.Manifest.Entries, e => e.DamageClass == DamageClass.TruncatedLongValueChain);
        Assert.Equal(SalvageOutcomeKind.EvidencedLoss, lvalEntry.OutcomeKind);
        Assert.NotNull(lvalEntry.RetainedFragmentBytes);
        // Exact prefix retained, NEVER zero-padded to declared 10,000-byte UTF-16 length!
        Assert.Equal(expectedPrefix, lvalEntry.RetainedFragmentBytes);

        // Destination must NOT publish the truncated prefix as intact row 20, while preserving intact rows 10, 30, 40.
        Assert.NotNull(result.DestinationImage);
        InspectionReport inspect = Inspector.Inspect(result.DestinationImage!, D);
        Assert.Empty(inspect.Problems);
        (_, _, List<(int Id, string K, string? Note)> dstRows) = ReadItemsTable(result.DestinationImage!);
        Assert.DoesNotContain(dstRows, r => r.Id == 20);
        Assert.Equal([10, 30, 40], dstRows.Select(r => r.Id).Order());
    }

    [Fact]
    public void Salvage_cyclic_lval_chain_terminates_within_policy_bound_and_retains_prefix_once()
    {
        byte[] source = BuildSampleDatabase(FileFormat.Ace2007, withMemo: true);
        (_, TableDefinition itemsDef, _) = ReadItemsTable(source);
        uint firstLvalPage = FindChainedLvalFirstPage(source, itemsDef);

        // Make chunk 1 point back to itself (cycle!).
        byte[] damaged = [.. source];
        ReadOnlySpan<byte> pageSpan = damaged.AsSpan((int)(firstLvalPage * D.PageSize), D.PageSize);
        SlotView slot0 = DataPages.CheckedSlot(pageSpan, 0, D, out _)!.Value;
        byte[] expectedPrefix = damaged.AsSpan((int)(firstLvalPage * D.PageSize) + slot0.Start + 4, slot0.Length - 4).ToArray();
        new RowLocator(firstLvalPage, 0).Encode(damaged.AsSpan((int)(firstLvalPage * D.PageSize) + slot0.Start, 4));

        var boundedPolicy = new RepairPolicy { MaxLvalChainPages = 8 };
        ConservativeRepairResult result = ConservativeRepairer.Salvage(damaged, boundedPolicy);

        Assert.Equal(RepairStatus.SalvagedWithManifest, result.Manifest.Status);
        Assert.False(result.Manifest.IsLossless);
        SalvageEntry cycleEntry = Assert.Single(result.Manifest.Entries, e => e.DamageClass == DamageClass.TruncatedLongValueChain);
        Assert.Equal(SalvageOutcomeKind.Uncertain, cycleEntry.OutcomeKind);
        Assert.Contains("cycle", cycleEntry.DefectEvidence, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(expectedPrefix, cycleEntry.RetainedFragmentBytes);
        Assert.NotNull(result.DestinationImage);
        (_, _, List<(int Id, string K, string? Note)> dstRows) = ReadItemsTable(result.DestinationImage!);
        Assert.DoesNotContain(dstRows, r => r.Id == 20);
    }

    private static uint FindChainedLvalFirstPage(byte[] image, TableDefinition table)
    {
        using var file = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 64);
        var source = new PageSource(cache);
        ColumnDescriptor memoCol = table.Columns.Single(c => c.TypeCode == NativeTypes.Memo);
        var failures = new List<TraversalFailure>();
        foreach (RowView rv in RowResolver.Scan(source, D, table, file.PageCount, failures))
        {
            using (rv)
            {
                if (!RowEnvelope.TryOpen(rv.Body, D, out RowEnvelope env, out _)) continue;
                int knownFixedEnd = RowEnvelope.KnownFixedEnd(table.Columns, env.ColumnCount, D);
                FieldRead fr = env.ReadField(memoCol, knownFixedEnd);
                if (fr.Outcome != FieldOutcome.Bytes) continue;
                LongValuePlan? plan = LongValuePlan.Inspect(rv.Body.Slice(fr.Start, fr.End - fr.Start), out _);
                if (plan is { Form: LongValueForm.Chain })
                {
                    return plan.First.Page;
                }
            }
        }
        throw new InvalidOperationException("No chained LVAL found in sample table.");
    }

    // -------------------------------------------------------------------------
    // 4. Duplicate physical page ownership (T-PLAT-49 / F-175)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(FileFormat.Ace2007)]
    [InlineData(FileFormat.Jet4)]
    public void Salvage_duplicate_page_ownership_preserves_both_competing_claims_as_Uncertain_order_independently(FileFormat format)
    {
        byte[] source = BuildSampleDatabase(format, withSecondTable: true);
        (CatalogSnapshot cat, TableDefinition itemsDef, _) = ReadItemsTable(source);
        CatalogEntry otherEntry = cat.LocalTables(D).Single(t => t.Name == "Other");
        TableDefinition otherDef = TableDefDecoder.Decode(
            TableDefSegmentView.Open((uint)otherEntry.Id, p => source.AsMemory((int)(p * D.PageSize), D.PageSize), D, 16, out _)!,
            (uint)otherEntry.Id, D, out _)!;

        uint contestedDataPage = MapPages.InlinePages(
            source.AsSpan((int)(itemsDef.OwnedMap.Page * D.PageSize), D.PageSize), itemsDef.OwnedMap.Row, D, out _)![0];

        // Surgically make Other's OwnedMap ALSO claim Items' data page (duplicate ownership!).
        byte[] damaged = [.. source];
        Assert.True(MapPages.TryInlineBit(
            damaged.AsSpan((int)(otherDef.OwnedMap.Page * D.PageSize), D.PageSize),
            otherDef.OwnedMap.Row,
            contestedDataPage,
            D,
            out int bitOffset,
            out byte bitMask,
            out _));
        damaged[(int)(otherDef.OwnedMap.Page * D.PageSize) + bitOffset] |= bitMask;

        ConservativeRepairResult result = ConservativeRepairer.Salvage(damaged);

        Assert.Equal(RepairStatus.SalvagedWithManifest, result.Manifest.Status);
        Assert.False(result.Manifest.IsLossless);

        SalvageEntry[] dupEntries = [.. result.Manifest.Entries.Where(e => e.DamageClass == DamageClass.DuplicatePageOwnership)];
        Assert.Equal(2, dupEntries.Length);
        Assert.All(dupEntries, e => Assert.Equal(SalvageOutcomeKind.Uncertain, e.OutcomeKind));
        Assert.Contains(dupEntries, e => e.ObjectName == "Items" && e.PageNumbers.Contains(contestedDataPage));
        Assert.Contains(dupEntries, e => e.ObjectName == "Other" && e.PageNumbers.Contains(contestedDataPage));

        // Neither table is silently awarded the contested page in the destination.
        Assert.NotNull(result.DestinationImage);
        using var dstFile = new MemoryDatabaseFile(result.DestinationImage!, D.PageSize);
        var dstCache = new PageCache(dstFile, dstFile.Incarnation, D.PageSize, 64);
        CatalogSnapshot dstCat = CatalogBootstrap.Open(dstCache, D, dstFile.PageCount, out _, readProperties: false)!;
        Assert.DoesNotContain(dstCat.LocalTables(D), t => t.Name is "Items" or "Other");
    }

    // -------------------------------------------------------------------------
    // 5. Broken catalog link with recognizable TDEF/data page (T-PLAT-49 / F-175)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(FileFormat.Ace2007)]
    [InlineData(FileFormat.Jet4)]
    public void Salvage_broken_catalog_link_records_recognizable_orphan_as_Uncertain_without_inventing_name(FileFormat format)
    {
        byte[] source = BuildSampleDatabase(format, withSecondTable: true);
        (CatalogSnapshot cat, _, _) = ReadItemsTable(source);
        CatalogEntry otherEntry = cat.LocalTables(D).Single(t => t.Name == "Other");
        uint orphanTdefPage = (uint)otherEntry.Id;

        // Surgically delete Other's MSysObjects row slot (mark slot deleted in page 17) so its TDEF + data pages are orphaned.
        byte[] damaged = [.. source];
        Assert.True(DataPages.TryDeleteSlot(
            damaged.AsSpan(17 * D.PageSize, D.PageSize),
            otherEntry.Root.Row,
            D,
            out string? delFail));
        Assert.Null(delFail);

        ConservativeRepairResult result = ConservativeRepairer.Salvage(damaged);

        Assert.Equal(RepairStatus.SalvagedWithManifest, result.Manifest.Status);
        Assert.False(result.Manifest.IsLossless);

        SalvageEntry orphanEntry = Assert.Single(
            result.Manifest.Entries,
            e => e.DamageClass == DamageClass.BrokenCatalogLink && e.OutcomeKind == SalvageOutcomeKind.Uncertain);
        Assert.Null(orphanEntry.ObjectName); // Never invents object name!
        Assert.Contains(orphanTdefPage, orphanEntry.PageNumbers);
        Assert.Contains($"candidate-orphan-tdef-page:{orphanTdefPage}", orphanEntry.DestinationAssociation);

        // BUG-CRB-069: cross-table catalog audit also catches Other's now-dangling MSysACEs entry.
        SalvageEntry orphanAceEntry = Assert.Single(
            result.Manifest.Entries,
            e => e.DamageClass == DamageClass.BrokenCatalogLink && e.RecoveryAction == "ReportOrphanedAceCatalogLink");
        Assert.Equal(SalvageOutcomeKind.EvidencedLoss, orphanAceEntry.OutcomeKind);
        Assert.Equal((int)orphanTdefPage, orphanAceEntry.NativeObjectId);

        Assert.NotNull(result.DestinationImage);
        InspectionReport inspect = Inspector.Inspect(result.DestinationImage!, D);
        Assert.Empty(inspect.Problems);
        (CatalogSnapshot dstCat, _, List<(int Id, string K, string? Note)> dstRows) = ReadItemsTable(result.DestinationImage!);
        Assert.Single(dstCat.LocalTables(D), t => t.Name == "Items");
        Assert.DoesNotContain(dstCat.LocalTables(D), t => t.Name == "Other");
        Assert.Equal(4, dstRows.Count);
    }

    // -------------------------------------------------------------------------
    // 6. Allocation map mismatch (T-PLAT-49 / F-175)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(FileFormat.Ace2007)]
    [InlineData(FileFormat.Jet4)]
    public void Salvage_allocation_mismatch_audits_unvisited_and_conflicting_pages_without_assuming_free(FileFormat format)
    {
        byte[] source = BuildSampleDatabase(format);
        (_, TableDefinition itemsDef, _) = ReadItemsTable(source);
        uint itemsDataPage = MapPages.InlinePages(
            source.AsSpan((int)(itemsDef.OwnedMap.Page * D.PageSize), D.PageSize), itemsDef.OwnedMap.Row, D, out _)![0];

        // 1. Append an unvisited allocated page (kind 0x00, bit cleared in Page 1 global free map).
        // 2. Also mark Items' owned data page as free in Page 1 global free map!
        uint newPage = (uint)(source.Length / D.PageSize);
        byte[] damaged = new byte[source.Length + D.PageSize];
        source.CopyTo(damaged, 0);

        Assert.True(MapPages.TryInlineBit(damaged.AsSpan(D.PageSize, D.PageSize), 0, newPage, D, out int freeNewOff, out byte freeNewMask, out _));
        damaged[D.PageSize + freeNewOff] &= (byte)~freeNewMask; // mark unvisited page as allocated (not free)

        Assert.True(MapPages.TryInlineBit(damaged.AsSpan(D.PageSize, D.PageSize), 0, itemsDataPage, D, out int freeOwnOff, out byte freeOwnMask, out _));
        damaged[D.PageSize + freeOwnOff] |= freeOwnMask; // mark owned page as free

        ConservativeRepairResult result = ConservativeRepairer.Salvage(damaged);

        Assert.Equal(RepairStatus.SalvagedWithManifest, result.Manifest.Status);
        Assert.False(result.Manifest.IsLossless);

        SalvageEntry[] allocEntries = [.. result.Manifest.Entries.Where(e => e.DamageClass == DamageClass.AllocationMismatch)];
        Assert.True(allocEntries.Length >= 2);
        Assert.Contains(allocEntries, e => e.PageNumbers.Contains(newPage) && e.OutcomeKind == SalvageOutcomeKind.Uncertain);
        Assert.Contains(allocEntries, e => e.PageNumbers.Contains(itemsDataPage) && e.OutcomeKind == SalvageOutcomeKind.Uncertain);

        Assert.NotNull(result.DestinationImage);
        InspectionReport inspect = Inspector.Inspect(result.DestinationImage!, D);
        Assert.Empty(inspect.Problems);
    }

    // -------------------------------------------------------------------------
    // 7. Opaque front-end damage (T-PLAT-49 / F-175)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(FileFormat.Ace2007)]
    [InlineData(FileFormat.Jet4)]
    public void Salvage_opaque_front_end_damage_preserves_raw_bytes_unresolved_without_executing_macros_or_udfs(FileFormat format)
    {
        byte[] baseDb = BuildSampleDatabase(format);

        // Inject an opaque front-end object row (Type = -32768 Form, Name = "Form_Main") into MSysObjects
        // carrying opaque LvProp bytes that are NOT valid MR2 (simulating front-end damage), while keeping MSysObjects clean.
        byte[] corruptOpaqueProp = [0xDE, 0xAD, 0xBE, 0xEF, 0x01, 0x02, 0x03, 0x04];
        byte[] dbWithFrontEnd = InsertOpaqueFrontEndRowIntoMSysObjects(
            baseDb, objectId: 0x0010_0001, name: "Form_Main", type: -32768,
            lvProp: corruptOpaqueProp, lvModule: "Option Compare Database\r\nMsgBox \"BOOM\""u8.ToArray());

        ConservativeRepairResult result = ConservativeRepairer.Salvage(dbWithFrontEnd);

        Assert.Equal(RepairStatus.SalvagedWithManifest, result.Manifest.Status);
        Assert.False(result.Manifest.IsLossless);
        SalvageEntry feEntry = Assert.Single(result.Manifest.Entries, e => e.DamageClass == DamageClass.OpaqueFrontEndDamage);
        Assert.Equal("Form_Main", feEntry.ObjectName);
        Assert.Equal(SalvageOutcomeKind.Uncertain, feEntry.OutcomeKind);
        Assert.Equal(corruptOpaqueProp, feEntry.RetainedFragmentBytes);

        // Verify opaque bytes survive into destination without running any macros/modules, and table rows stay intact.
        Assert.NotNull(result.DestinationImage);
        (CatalogSnapshot dstCat, _, List<(int Id, string K, string? Note)> dstRows) = ReadItemsTable(result.DestinationImage!);
        Assert.Equal(4, dstRows.Count);
        CatalogEntry formEntry = dstCat.Entries.Single(e => e.Name == "Form_Main");
        Assert.Equal(corruptOpaqueProp, formEntry.Properties);
    }

    private static byte[] InsertOpaqueFrontEndRowIntoMSysObjects(
        byte[] source,
        int objectId,
        string name,
        short type,
        byte[]? lvProp,
        byte[]? lvModule)
    {
        byte[] image = [.. source];
        byte[] decodedPage0 = HeaderMask.Decode(image.AsSpan(0, D.PageSize), D);
        byte[] sidKey = new byte[2];
        DatabaseHeaderEncoder.DeriveSidKeystream(decodedPage0, sidKey);
        ulong creationBits = BinaryPrimitives.ReadUInt64LittleEndian(decodedPage0.AsSpan(DatabaseHeaderEncoder.CreationDateOffset));

        TableDefSegmentView seg = TableDefSegmentView.Open(2, p => image.AsMemory((int)(p * D.PageSize), D.PageSize), D, 16, out _)!;
        TableDefinition objectsDef = TableDefDecoder.Decode(seg, 2, D, out _)!;

        byte[] maskedAdmin = DefaultAdminSecurity.Admin.ToArray();
        for (int i = 0; i < maskedAdmin.Length && i < sidKey.Length; i++) maskedAdmin[i] ^= sidKey[i];

        byte[] idBytes = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(idBytes, objectId);
        byte[] parentBytes = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(parentBytes, 0x0F000001);
        byte[] flagsBytes = new byte[4];
        byte[] typeBytes = new byte[2];
        BinaryPrimitives.WriteInt16LittleEndian(typeBytes, type);
        byte[] dateBytes = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(dateBytes, creationBits);

        var fields = new EncodedField[objectsDef.Columns.Count];
        for (int i = 0; i < objectsDef.Columns.Count; i++)
        {
            ColumnDescriptor col = objectsDef.Columns[i];
            fields[i] = col.Name switch
            {
                "Id" => EncodedField.OfBytes(idBytes),
                "ParentId" => EncodedField.OfBytes(parentBytes),
                "Name" => EncodedField.OfBytes(Encoding.Unicode.GetBytes(name)),
                "Type" => EncodedField.OfBytes(typeBytes),
                "Flags" => EncodedField.OfBytes(flagsBytes),
                "DateCreate" or "DateUpdate" => EncodedField.OfBytes(dateBytes),
                "Owner" => EncodedField.OfBytes(maskedAdmin),
                "LvModule" when lvModule is not null => EncodedField.OfBytes(LongValuePlan.EncodeInline(lvModule)),
                "LvProp" when lvProp is not null => EncodedField.OfBytes(LongValuePlan.EncodeInline(lvProp)),
                _ => EncodedField.Null,
            };
        }

        Assert.True(RowEncoder.TryEncode(objectsDef, fields, D, out byte[]? rowBytes, out string? encFail), encFail);
        Assert.True(DataPages.TryAppendRow(image.AsSpan(17 * D.PageSize, D.PageSize), rowBytes!, D, out byte slot, out string? appFail), appFail);

        // Update MSysObjects index 0 (ParentIdName on page 7) and index 1 (Id on page 8) cleanly.
        byte[] keyBuf = new byte[512];
        Assert.True(IndexKeys.TryWriteField(keyBuf, NativeTypes.Long, true, new KeyValue(KeyValueKind.Integer, Integer: 0x0F000001), out int pLen));
        SortDescriptor genSort = SortDescriptors.For(NewDatabaseRequest.GeneralLegacySort, out _)!;
        Assert.True(IndexKeys.TryWriteField(keyBuf.AsSpan(pLen), new FieldKeyCodec(NativeTypes.Text, genSort), true, KeyValue.OfText(name.AsMemory()), out int nLen));
        int fullLen0 = IndexKeys.FinishComposite(keyBuf, pLen + nLen);
        byte[] full0 = new byte[fullLen0 + 4];
        keyBuf.AsSpan(0, fullLen0).CopyTo(full0);
        full0[fullLen0] = 0;
        full0[fullLen0 + 1] = 0;
        full0[fullLen0 + 2] = 17;
        full0[fullLen0 + 3] = slot;

        IndexPage ix0 = IndexPages.Decode(image.AsSpan(7 * D.PageSize, D.PageSize), D, out _)!;
        var entries0 = IndexPages.Entries(ix0).ToList();
        entries0.Add(full0);
        entries0.Sort(static (a, b) => IndexKeys.Compare(a, b));
        Assert.True(IndexPages.TryWriteEntries(image.AsSpan(7 * D.PageSize, D.PageSize), entries0, 0, D, out string? ix0Fail), ix0Fail);

        Assert.True(IndexKeys.TryWriteField(keyBuf, NativeTypes.Long, true, new KeyValue(KeyValueKind.Integer, Integer: objectId), out int idLen));
        byte[] full1 = new byte[idLen + 4];
        keyBuf.AsSpan(0, idLen).CopyTo(full1);
        full1[idLen] = 0;
        full1[idLen + 1] = 0;
        full1[idLen + 2] = 17;
        full1[idLen + 3] = slot;

        IndexPage ix1 = IndexPages.Decode(image.AsSpan(8 * D.PageSize, D.PageSize), D, out _)!;
        var entries1 = IndexPages.Entries(ix1).ToList();
        entries1.Add(full1);
        entries1.Sort(static (a, b) => IndexKeys.Compare(a, b));
        Assert.True(IndexPages.TryWriteEntries(image.AsSpan(8 * D.PageSize, D.PageSize), entries1, 0, D, out string? ix1Fail), ix1Fail);

        return image;
    }

    // -------------------------------------------------------------------------
    // 8. Determinism check (T-PLAT-49 / II-14 §25)
    // -------------------------------------------------------------------------

    [Fact]
    public void Salvage_identical_damaged_input_produces_byte_identical_manifest_and_destination()
    {
        byte[] source = BuildSampleDatabase(FileFormat.Ace2007, withMemo: true);
        (_, TableDefinition itemsDef, _) = ReadItemsTable(source);
        uint ixRoot = itemsDef.PhysicalIndexes[1].RootPage;
        uint firstLval = FindChainedLvalFirstPage(source, itemsDef);

        byte[] damaged = [.. source];
        BinaryPrimitives.WriteUInt32LittleEndian(damaged.AsSpan((int)(ixRoot * D.PageSize) + D.IndexPage.Owner.Offset), 8888u);
        SlotView s0 = DataPages.CheckedSlot(damaged.AsSpan((int)(firstLval * D.PageSize), D.PageSize), 0, D, out _)!.Value;
        damaged.AsSpan((int)(firstLval * D.PageSize) + s0.Start, 4).Clear();

        ConservativeRepairResult r1 = ConservativeRepairer.Salvage(damaged);
        Thread.Sleep(15);
        ConservativeRepairResult r2 = ConservativeRepairer.Salvage(damaged);

        Assert.Equal(RepairStatus.SalvagedWithManifest, r1.Manifest.Status);
        Assert.Equal(r1.Manifest.ToJson(), r2.Manifest.ToJson());
        Assert.NotNull(r1.DestinationImage);
        Assert.NotNull(r2.DestinationImage);
        Assert.Equal(r1.DestinationImage!, r2.DestinationImage!);

        // Verify JSON parses cleanly and contains deterministic enum names.
        using JsonDocument doc = JsonDocument.Parse(r1.Manifest.ToJson());
        Assert.Equal("SalvagedWithManifest", doc.RootElement.GetProperty("Status").GetString());
        Assert.False(doc.RootElement.GetProperty("IsLossless").GetBoolean());
    }

    // -------------------------------------------------------------------------
    // 9. Corrupt header / encrypted refusal
    // -------------------------------------------------------------------------

    [Fact]
    public void Salvage_refuses_corrupt_header_truncated_and_encrypted_inputs()
    {
        ConservativeRepairResult shortRes = ConservativeRepairer.Salvage(new byte[100]);
        Assert.Equal(RepairStatus.UnrecoverableFormat, shortRes.Manifest.Status);
        Assert.Null(shortRes.DestinationImage);
        Assert.Contains(shortRes.Manifest.Entries, e => e.DamageClass == DamageClass.CorruptHeaderOrPageBounds);

        ConservativeRepairResult badHeader = ConservativeRepairer.Salvage(new byte[4096]);
        Assert.Equal(RepairStatus.UnrecoverableFormat, badHeader.Manifest.Status);
        Assert.Null(badHeader.DestinationImage);
        Assert.Contains(badHeader.Manifest.Entries, e => e.DamageClass == DamageClass.CorruptHeaderOrPageBounds);

        byte[] pwdMdb = NewDatabaseSynthesizer.SynthesizeImage(
            new NewDatabaseRequest(FileFormat.Jet4, NewDatabaseRequest.GeneralLegacySort, NewDatabaseRequest.WesternCodePage,
                BitConverter.DoubleToUInt64Bits(FixedTimestamp.ToOADate()), IncrementComplexTypeUpdateUlp: false, Password: "secret"),
            D);
        ConservativeRepairResult encRes = ConservativeRepairer.Salvage(pwdMdb);
        Assert.Equal(RepairStatus.UnrecoverableFormat, encRes.Manifest.Status);
        Assert.Null(encRes.DestinationImage);
        Assert.Contains(encRes.Manifest.Entries, e => e.DamageClass == DamageClass.CorruptHeaderOrPageBounds);

        // ACCDB Agile-encrypted input must also refuse cleanly as UnrecoverableFormat.
        byte[] encAccdb = NewDatabaseSynthesizer.SynthesizeImage(
            new NewDatabaseRequest(FileFormat.Ace2007, NewDatabaseRequest.GeneralLegacySort, NewDatabaseRequest.WesternCodePage,
                BitConverter.DoubleToUInt64Bits(FixedTimestamp.ToOADate()), IncrementComplexTypeUpdateUlp: true, Password: "secret"),
            D);
        ConservativeRepairResult accdbEncRes = ConservativeRepairer.Salvage(encAccdb);
        Assert.Equal(RepairStatus.UnrecoverableFormat, accdbEncRes.Manifest.Status);
        Assert.Null(accdbEncRes.DestinationImage);
        Assert.Contains(accdbEncRes.Manifest.Entries, e => e.DamageClass == DamageClass.CorruptHeaderOrPageBounds);
    }

    [Fact]
    public void Salvage_policy_disabling_index_rebuild_suppresses_damaged_index_without_rebuild()
    {
        byte[] source = BuildSampleDatabase(FileFormat.Ace2007);
        (_, TableDefinition itemsDef, _) = ReadItemsTable(source);
        uint ixRoot = itemsDef.PhysicalIndexes[1].RootPage;

        byte[] damaged = [.. source];
        BinaryPrimitives.WriteUInt32LittleEndian(damaged.AsSpan((int)(ixRoot * D.PageSize) + D.IndexPage.Owner.Offset), 9999u);

        var noRebuild = new RepairPolicy { AllowIndexRebuildOnVerifiedRows = false };
        ConservativeRepairResult result = ConservativeRepairer.Salvage(damaged, noRebuild);

        Assert.Equal(RepairStatus.SalvagedWithManifest, result.Manifest.Status);
        Assert.False(result.Manifest.IsLossless);
        Assert.Equal(0, result.Manifest.RebuiltIndexCount);
        Assert.True(result.Manifest.SuppressedObjectCount >= 1);
        SalvageEntry entry = Assert.Single(result.Manifest.Entries, e => e.DamageClass == DamageClass.DamagedIndexWithVerifiedRows);
        Assert.Equal(SalvageOutcomeKind.Uncertain, entry.OutcomeKind);
        Assert.Equal("SuppressDamagedIndexWithoutCompleteRowClaim", entry.RecoveryAction);
        Assert.NotNull(result.DestinationImage);
        (_, TableDefinition dstDef, List<(int Id, string K, string? Note)> dstRows) = ReadItemsTable(result.DestinationImage!);
        Assert.Equal(4, dstRows.Count);
        Assert.Single(dstDef.PhysicalIndexes); // Only PK_Items remains; damaged IX_Items_K was suppressed
    }

    [Fact]
    public void Salvage_duplicate_page_ownership_on_index_page_deduplicates_manifest_claims_and_remaps_fk_when_earlier_index_suppressed()
    {
        byte[] baseDb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        ulong dateBits = BitConverter.DoubleToUInt64Bits(FixedTimestamp.ToOADate());
        using var session = new MemorySession(baseDb);

        // Parent table with LogicalIndex #0 = IX_Parent_Code, LogicalIndex #1 = PK_Parent (or vice versa),
        // then Child table with FK referencing Parent's PK_Parent!
        Assert.True(session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest(
                "Parent",
                [new NewField("ID", NewFieldType.Long), new NewField("Code", NewFieldType.Long)],
                SchemaRoute.Sql,
                Indexes: [new NewIndex("PK_Parent", ["ID"], PrimaryKey: true)]),
            dateBits, dateBits).Succeeded);
        session.Close();

        Assert.True(session.Writer().CreateIndex(
            session.Workspace,
            new CreateIndexRequest("Parent", new NewIndex("IX_Parent_Code", ["Code"], PrimaryKey: false, Unique: false), SchemaRoute.Sql),
            dateBits).Succeeded);
        session.Close();

        Assert.True(session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest(
                "Child",
                [new NewField("CID", NewFieldType.Long), new NewField("PID", NewFieldType.Long)],
                SchemaRoute.Sql,
                Indexes: [new NewIndex("PK_Child", ["CID"], PrimaryKey: true)],
                ForeignKey: new NewForeignKey("FK_Child_Parent", ["PID"], "Parent", ["ID"])),
            dateBits, dateBits).Succeeded);
        session.Close();

        // Also add an unrelated table whose data page collides with Parent's IX_Parent_Code index page.
        Assert.True(session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest(
                "Bystander",
                [new NewField("BID", NewFieldType.Long)],
                SchemaRoute.Sql,
                Indexes: [new NewIndex("PK_Bystander", ["BID"], PrimaryKey: true)]),
            dateBits, dateBits).Succeeded);
        session.Close();

        byte[] source = session.Snapshot();
        using var mem = new MemoryDatabaseFile(source, D.PageSize);
        var cache = new PageCache(mem, mem.Incarnation, D.PageSize, 64);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, mem.PageCount, out _, readProperties: false)!;
        CatalogEntry parentEntry = cat.LocalTables(D).Single(t => t.Name == "Parent");
        CatalogEntry bystanderEntry = cat.LocalTables(D).Single(t => t.Name == "Bystander");
        TableDefinition parentDef = TableDefDecoder.Decode(
            TableDefSegmentView.Open((uint)parentEntry.Id, p => source.AsMemory((int)(p * D.PageSize), D.PageSize), D, 16, out _)!,
            (uint)parentEntry.Id, D, out _)!;
        TableDefinition bystanderDef = TableDefDecoder.Decode(
            TableDefSegmentView.Open((uint)bystanderEntry.Id, p => source.AsMemory((int)(p * D.PageSize), D.PageSize), D, 16, out _)!,
            (uint)bystanderEntry.Id, D, out _)!;

        // Force Parent's IX_Parent_Code index (LogicalIndex #1, or check which one is not PK) to share Bystander's PK index page!
        LogicalIndex codeLog = parentDef.LogicalIndexes.Single(l => l.Name == "IX_Parent_Code");
        LogicalIndex pkLog = parentDef.LogicalIndexes.Single(l => l.Name == "PK_Parent");
        uint codeIxRoot = parentDef.PhysicalIndexes[codeLog.PhysicalNumber].RootPage;
        uint bystanderIxMapPage = bystanderDef.PhysicalIndexes[0].OwnedMap.Page;
        byte bystanderIxMapRow = bystanderDef.PhysicalIndexes[0].OwnedMap.Row;

        byte[] damaged = [.. source];
        Assert.True(MapPages.TryInlineBit(
            damaged.AsSpan((int)(bystanderIxMapPage * D.PageSize), D.PageSize),
            bystanderIxMapRow,
            codeIxRoot,
            D,
            out int bitOff,
            out byte bitMask,
            out _));
        damaged[(int)(bystanderIxMapPage * D.PageSize) + bitOff] |= bitMask;

        ConservativeRepairResult result = ConservativeRepairer.Salvage(damaged);

        Assert.Equal(RepairStatus.SalvagedWithManifest, result.Manifest.Status);
        // Exactly 2 DuplicatePageOwnership claims (no duplicate identical emissions!).
        SalvageEntry[] dupClaims = [.. result.Manifest.Entries.Where(e => e.DamageClass == DamageClass.DuplicatePageOwnership)];
        Assert.Equal(2, dupClaims.Length);
        Assert.Contains(dupClaims, e => e.ObjectName == "Parent");
        Assert.Contains(dupClaims, e => e.ObjectName == "Bystander");

        Assert.NotNull(result.DestinationImage);
        using var dstFile = new MemoryDatabaseFile(result.DestinationImage!, D.PageSize);
        var dstCache = new PageCache(dstFile, dstFile.Incarnation, D.PageSize, 64);
        CatalogSnapshot dstCat = CatalogBootstrap.Open(dstCache, D, dstFile.PageCount, out _, readProperties: false)!;
        CatalogEntry dstParentEntry = dstCat.LocalTables(D).Single(t => t.Name == "Parent");
        CatalogEntry dstChildEntry = dstCat.LocalTables(D).Single(t => t.Name == "Child");
        TableDefinition dstParent = TableDefDecoder.Decode(
            TableDefSegmentView.Open((uint)dstParentEntry.Id, p => result.DestinationImage!.AsMemory((int)(p * D.PageSize), D.PageSize), D, 16, out _)!,
            (uint)dstParentEntry.Id, D, out _)!;
        TableDefinition dstChild = TableDefDecoder.Decode(
            TableDefSegmentView.Open((uint)dstChildEntry.Id, p => result.DestinationImage!.AsMemory((int)(p * D.PageSize), D.PageSize), D, 16, out _)!,
            (uint)dstChildEntry.Id, D, out _)!;

        LogicalIndex dstParentPk = dstParent.LogicalIndexes.Single(l => l.Name == "PK_Parent");
        LogicalIndex dstParentFkSide = dstParent.LogicalIndexes.Single(l => l.IndexType == D.IndexDescriptor.ForeignKeyType && l.RelatedTableType == 0x01);
        LogicalIndex dstChildFk = dstChild.LogicalIndexes.Single(l => l.Name == "FK_Child_Parent");
        Assert.DoesNotContain(dstParent.LogicalIndexes, l => l.Name == "IX_Parent_Code");
        Assert.Equal((uint)dstParentEntry.Id, dstChildFk.RelatedTable);
        Assert.Equal((uint)dstParentFkSide.Number, dstChildFk.RelatedIndex);
        Assert.Equal((uint)dstChildEntry.Id, dstParentFkSide.RelatedTable);
        Assert.Equal((uint)dstChildFk.Number, dstParentFkSide.RelatedIndex);
        Assert.Equal(dstParentPk.PhysicalNumber, dstParentFkSide.PhysicalNumber);
        Assert.True(pkLog.Number >= 0);
    }

    // -------------------------------------------------------------------------
    // 10. T-PLAT-50: Access & transport failures via IPositionedFile
    // -------------------------------------------------------------------------

    public enum FaultMode
    {
        None,
        BusyThrow,
        BusyReceipt,
        AccessDeniedThrow,
        AccessDeniedReceipt,
        ExternalReplacementIdentity,
        ExternalReplacementExtent,
        ExternalReplacementIncarnation,
        InterruptedCancelled,
        InterruptedShortRead,
        InterruptedEof,
        IoFailureThrow,
        IoFailureReceipt,
    }

    private sealed class FaultingPositionedFile(byte[] image, FaultMode mode) : IPositionedFile
    {
        private int _reads;
        private ulong _incarnation = 1;
        private FileIdentity _identity = new("vol-1", "file-1", "test");
        private ulong _extent = (ulong)image.Length;

        public ulong Incarnation => _incarnation;
        public FileIdentity Identity => _identity;

        public ulong GetExtent()
        {
            if (mode == FaultMode.BusyThrow && _reads == 0)
            {
                throw new IOException("The process cannot access the file because it is being used by another process.", unchecked((int)0x80070020));
            }
            if (mode == FaultMode.AccessDeniedThrow)
            {
                throw new UnauthorizedAccessException("Access to the path is denied.");
            }
            return _extent;
        }

        public TransferReceipt ReadAt(ulong offset, Memory<byte> buffer, CancellationToken cancellation = default)
        {
            _reads++;
            return mode switch
            {
                FaultMode.BusyReceipt => Receipt(offset, buffer.Length, TransferStatus.Failed, 0, nativeError: 32),
                FaultMode.AccessDeniedReceipt => Receipt(offset, buffer.Length, TransferStatus.Failed, 0, nativeError: 5),
                FaultMode.IoFailureThrow => throw new IOException("Hardware I/O error on read."),
                FaultMode.IoFailureReceipt => Receipt(offset, buffer.Length, TransferStatus.Failed, 0, nativeError: 1117),
                FaultMode.InterruptedCancelled => Receipt(offset, buffer.Length, TransferStatus.Cancelled, 0),
                FaultMode.InterruptedShortRead => CopyAndReceipt(offset, buffer, Math.Max(0, buffer.Length / 2), TransferStatus.Complete),
                FaultMode.InterruptedEof => Receipt(offset, buffer.Length, TransferStatus.EndOfFile, 0),
                FaultMode.ExternalReplacementIncarnation => Receipt(offset, buffer.Length, TransferStatus.Complete, (ulong)buffer.Length, incarnationOverride: 99),
                FaultMode.ExternalReplacementIdentity => MutateIdentityAndRead(offset, buffer),
                FaultMode.ExternalReplacementExtent => MutateExtentAndRead(offset, buffer),
                _ => CopyAndReceipt(offset, buffer, buffer.Length, TransferStatus.Complete),
            };
        }

        private TransferReceipt MutateIdentityAndRead(ulong offset, Memory<byte> buffer)
        {
            TransferReceipt r = CopyAndReceipt(offset, buffer, buffer.Length, TransferStatus.Complete);
            _identity = new FileIdentity("vol-1", "file-replaced", "test");
            return r;
        }

        private TransferReceipt MutateExtentAndRead(ulong offset, Memory<byte> buffer)
        {
            TransferReceipt r = CopyAndReceipt(offset, buffer, buffer.Length, TransferStatus.Complete);
            _extent += (ulong)D.PageSize;
            return r;
        }

        private TransferReceipt CopyAndReceipt(ulong offset, Memory<byte> buffer, int provenBytes, TransferStatus status)
        {
            if (provenBytes > 0 && offset < (ulong)image.Length)
            {
                int avail = (int)Math.Min((ulong)provenBytes, (ulong)image.Length - offset);
                image.AsSpan((int)offset, avail).CopyTo(buffer.Span);
                provenBytes = avail;
            }
            return Receipt(offset, buffer.Length, status, (ulong)provenBytes);
        }

        private TransferReceipt Receipt(ulong offset, int requested, TransferStatus status, ulong proven, int? nativeError = null, ulong? incarnationOverride = null) =>
            new()
            {
                FileIncarnation = incarnationOverride ?? _incarnation,
                RequestId = (ulong)_reads,
                RequestGeneration = 1,
                Attempted = new ByteRange(offset, offset + (ulong)requested),
                Status = status,
                ProvenPrefixBytes = proven,
                NativeError = nativeError,
            };

        public TransferReceipt WriteAt(ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default) =>
            throw new NotSupportedException();

        public FileOperationResult Flush() => throw new NotSupportedException();
        public FileOperationResult SetExtent(ulong extent) => throw new NotSupportedException();
        public void Dispose() { }
    }

    [Theory]
    [InlineData(FaultMode.BusyThrow, AccessFailureKind.BusyOrLocked)]
    [InlineData(FaultMode.BusyReceipt, AccessFailureKind.BusyOrLocked)]
    [InlineData(FaultMode.AccessDeniedThrow, AccessFailureKind.AccessDenied)]
    [InlineData(FaultMode.AccessDeniedReceipt, AccessFailureKind.AccessDenied)]
    [InlineData(FaultMode.ExternalReplacementIdentity, AccessFailureKind.ExternalReplacement)]
    [InlineData(FaultMode.ExternalReplacementExtent, AccessFailureKind.ExternalReplacement)]
    [InlineData(FaultMode.ExternalReplacementIncarnation, AccessFailureKind.ExternalReplacement)]
    [InlineData(FaultMode.InterruptedCancelled, AccessFailureKind.InterruptedRead)]
    [InlineData(FaultMode.InterruptedShortRead, AccessFailureKind.InterruptedRead)]
    [InlineData(FaultMode.InterruptedEof, AccessFailureKind.InterruptedRead)]
    [InlineData(FaultMode.IoFailureThrow, AccessFailureKind.IoFailure)]
    [InlineData(FaultMode.IoFailureReceipt, AccessFailureKind.IoFailure)]
    public void SalvageFile_access_and_transport_failures_return_AccessOrTransportFailure_with_zero_corruption_diagnoses(
        FaultMode mode,
        AccessFailureKind expectedKind)
    {
        byte[] clean = BuildSampleDatabase(FileFormat.Ace2007);
        using var file = new FaultingPositionedFile(clean, (FaultMode)mode);

        ConservativeRepairResult result = ConservativeRepairer.SalvageFile(file);

        Assert.Equal(RepairStatus.AccessOrTransportFailure, result.Manifest.Status);
        Assert.Equal(expectedKind, result.Manifest.AccessFailureKind);
        Assert.False(result.Manifest.IsLossless);
        Assert.Null(result.DestinationImage);
        Assert.Empty(result.Manifest.Entries);
        Assert.Equal(0, result.Manifest.VerifiedRetainedCount);
        Assert.Equal(0, result.Manifest.EvidencedLossCount);
        Assert.Equal(0, result.Manifest.UncertainCount);
    }

    [Fact]
    public void SalvageFile_clean_positioned_file_succeeds_without_mutating_source()
    {
        byte[] clean = BuildSampleDatabase(FileFormat.Jet4);
        using var file = new MemoryDatabaseFile(clean, D.PageSize);

        ConservativeRepairResult result = ConservativeRepairer.SalvageFile(file);

        Assert.Equal(RepairStatus.CleanNoRepairNeeded, result.Manifest.Status);
        Assert.True(result.Manifest.IsLossless);
        Assert.Equal(AccessFailureKind.None, result.Manifest.AccessFailureKind);
        Assert.Equal(0, file.Writes);
        Assert.Equal(0, file.Flushes);
        Assert.NotNull(result.DestinationImage);
    }

    [Fact]
    public void SalvageFile_zero_byte_file_is_UnrecoverableFormat_not_transport_failure()
    {
        using var emptyFile = new MemoryDatabaseFile([], D.PageSize);

        ConservativeRepairResult result = ConservativeRepairer.SalvageFile(emptyFile);

        Assert.Equal(RepairStatus.UnrecoverableFormat, result.Manifest.Status);
        Assert.Equal(AccessFailureKind.None, result.Manifest.AccessFailureKind);
        Assert.Null(result.DestinationImage);
        Assert.Contains(result.Manifest.Entries, e => e.DamageClass == DamageClass.CorruptHeaderOrPageBounds);
    }

    [Fact]
    public void Salvage_retains_unique_index_with_multiple_null_keys_and_checks_SchemaWriter_CheckConstraint_fixes()
    {
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        ulong dateBits = BitConverter.DoubleToUInt64Bits(FixedTimestamp.ToOADate());
        using var session = new MemorySession(empty);

        // 1. Verify FormC-equivalent CHECK constraint column name in SchemaWriter.CreateTable + AcceptSchemaChange exception recovery.
        var formCReq = new CreateTableRequest(
            "T_Chk",
            [new NewField("F\u00e9", NewFieldType.Long)],
            SchemaRoute.Ado,
            Indexes: [new NewIndex("PK_T_Chk", ["F\u00e9"], PrimaryKey: true)],
            CheckConstraint: new NewCheckConstraint("CK_1", "Fe\u0301", "[F\u00e9] > 0"));
        SchemaWriter writerChk = session.Writer();
        Assert.Null(writerChk.Check(formCReq));
        SchemaOutcome chkOut = writerChk.CreateTable(session.Workspace, formCReq, dateBits, dateBits);
        Assert.True(chkOut.Succeeded, chkOut.Refused?.NotWritten ?? chkOut.Accepted.Detail);
        session.Close();

        // Guard: ADO CREATE TABLE ... CHECK inside BeginTrans refuses cleanly without mutating overlay.
        Assert.Null(session.Workspace.BeginTrans());
        SchemaOutcome inTxnChk = session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest(
                "T_Chk_Txn",
                [new NewField("ID", NewFieldType.Long)],
                SchemaRoute.Ado,
                Indexes: [new NewIndex("PK_T_Chk_Txn", ["ID"], PrimaryKey: true)],
                CheckConstraint: new NewCheckConstraint("CK_Txn", "ID", "[ID] > 0")),
            dateBits,
            dateBits);
        Assert.False(inTxnChk.Succeeded);
        Assert.NotNull(inTxnChk.Refused);
        Assert.Empty(session.Workspace.Participants);
        Assert.True(session.Workspace.Rollback().Succeeded);

        // AcceptSchemaChange must call op.Abandon() on unexpected exception so the Workspace does not wedge.
        Assert.Throws<InvalidOperationException>(() =>
            session.Workspace.AcceptSchemaChange(session.Cache, default!, _ => throw new InvalidOperationException("compile boom")));
        OperationFrame? opAfter = session.Workspace.BeginOperation(out MutationError? opErr);
        Assert.Null(opErr);
        Assert.NotNull(opAfter);
        opAfter!.Abandon();

        // 2. BUG-REV-009: Table T with unique non-PK index on Code holding multiple Null rows (1, NULL), (2, NULL), (3, "a").
        Assert.True(session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest(
                "T_NullUq",
                [new NewField("ID", NewFieldType.Long), new NewField("Code", NewFieldType.Text, Size: 20)],
                SchemaRoute.Sql,
                Indexes:
                [
                    new NewIndex("PK_T_NullUq", ["ID"], PrimaryKey: true),
                    new NewIndex("UQ_T_NullUq_Code", ["Code"], PrimaryKey: false, Unique: true),
                ]),
            dateBits,
            dateBits).Succeeded);
        session.Close();

        Assert.True(session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest(
                "Damaged",
                [new NewField("ID", NewFieldType.Long)],
                SchemaRoute.Sql,
                Indexes: [new NewIndex("PK_Damaged", ["ID"], PrimaryKey: true)]),
            dateBits,
            dateBits).Succeeded);
        session.Close();

        (TableDefinition uqDef, TableEditContext uqCtx, _) = session.OpenTable("T_NullUq");
        ColumnDescriptor idCol = uqDef.Columns.Single(c => c.Name == "ID");
        ColumnDescriptor codeCol = uqDef.Columns.Single(c => c.Name == "Code");
        var cleanup = new List<OwnedVariant>();
        try
        {
            using var cursor = TableCursor.Open(new PageSource(session.Cache), D, uqDef, session.Pages, 1, out _)!;
            using var frame = new EditFrame(uqCtx, cursor, session.Workspace);
            for (int rowId = 1; rowId <= 3; rowId++)
            {
                Assert.True(frame.AddNew().Succeeded);
                Assert.True(frame.Assign(idCol, I4(rowId)).Succeeded);
                if (rowId == 3)
                {
                    Assert.True(frame.Assign(codeCol, Bstr("a", cleanup)).Succeeded);
                }
                Assert.True(frame.Update().Succeeded);
            }
        }
        finally
        {
            foreach (OwnedVariant ov in cleanup) ov.Dispose();
        }
        session.Close();

        // Corrupt Damaged's PK index page so Salvage runs full repair path.
        byte[] source = session.Snapshot();
        (TableDefinition dmgDef, _, _) = session.OpenTable("Damaged");
        uint dmgIxRoot = dmgDef.PhysicalIndexes[0].RootPage;
        byte[] damaged = [.. source];
        BinaryPrimitives.WriteUInt32LittleEndian(damaged.AsSpan((int)(dmgIxRoot * D.PageSize) + D.IndexPage.Owner.Offset), 9999u);

        ConservativeRepairResult result = ConservativeRepairer.Salvage(damaged);
        Assert.NotNull(result.DestinationImage);
        Assert.DoesNotContain(result.Manifest.Entries, e => e.ObjectName == "T_NullUq");

        using var salvagedMem = new MemoryDatabaseFile(result.DestinationImage!, D.PageSize);
        var salvagedCache = new PageCache(salvagedMem, salvagedMem.Incarnation, D.PageSize, 64);
        CatalogSnapshot salvagedCat = CatalogBootstrap.Open(salvagedCache, D, salvagedMem.PageCount, out _, readProperties: false)!;
        CatalogEntry salvagedEntry = salvagedCat.LocalTables(D).Single(t => t.Name == "T_NullUq");
        TableDefinition salvagedDef = TableDefDecoder.Decode(
            TableDefSegmentView.Open((uint)salvagedEntry.Id, p => result.DestinationImage!.AsMemory((int)(p * D.PageSize), D.PageSize), D, 16, out _)!,
            (uint)salvagedEntry.Id, D, out _)!;
        Assert.Equal(2, salvagedDef.PhysicalIndexes.Count);
        Assert.Contains(salvagedDef.LogicalIndexes, l => l.Name == "UQ_T_NullUq_Code");
    }

    [Fact]
    public void Salvage_zero_verified_row_table_suppression_emits_entry_and_prunes_broken_fk_physical_index()
    {
        // II-14 §25 / ConservativeRepairer:
        // 1) A table whose rows are unreadable/unverified increments SuppressedTableCount and records SuppressTableWithNoVerifiedRows.
        // 2) Pass 2 broken FK suppression prunes unreferenced PhysicalIndexes and remaps LogicalIndex.PhysicalNumber.
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(
            new NewDatabaseRequest(FileFormat.Ace2007, NewDatabaseRequest.GeneralLegacySort, NewDatabaseRequest.WesternCodePage,
                BitConverter.DoubleToUInt64Bits(FixedTimestamp.ToOADate()), IncrementComplexTypeUpdateUlp: false),
            D);
        using var session = new MemorySession(empty);
        ulong dateBits = 0x40E6A2B93C4A6224UL;

        Assert.True(session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest(
                "Parents",
                [new NewField("ID", NewFieldType.Long)],
                SchemaRoute.Sql,
                Indexes: [new NewIndex("PK_Parents", ["ID"], PrimaryKey: true)]),
            dateBits,
            dateBits).Succeeded);
        session.Close();

        Assert.True(session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest(
                "Children",
                [new NewField("Cid", NewFieldType.Long), new NewField("PId", NewFieldType.Long)],
                SchemaRoute.Sql,
                Indexes: [new NewIndex("PK_Children", ["Cid"], PrimaryKey: true)],
                ForeignKey: new NewForeignKey("FK_Ch_Pa", ["PId"], "Parents", ["ID"])),
            dateBits,
            dateBits).Succeeded);
        session.Close();

        (TableDefinition pDef, TableEditContext pCtx, _) = session.OpenTable("Parents");
        using (var pCur = TableCursor.Open(new PageSource(session.Cache), D, pDef, session.Pages, 1, out _)!)
        using (var pFrame = new EditFrame(pCtx, pCur, session.Workspace))
        {
            Assert.True(pFrame.AddNew().Succeeded);
            Assert.True(pFrame.Assign(pDef.Columns[0], I4(1)).Succeeded);
            Assert.True(pFrame.Update().Succeeded);
        }
        session.Close();

        (TableDefinition cDef, TableEditContext cCtx, _) = session.OpenTable("Children");
        using (var cCur = TableCursor.Open(new PageSource(session.Cache), D, cDef, session.Pages, 1, out _)!)
        using (var cFrame = new EditFrame(cCtx, cCur, session.Workspace))
        {
            Assert.True(cFrame.AddNew().Succeeded);
            Assert.True(cFrame.Assign(cDef.Columns[0], I4(10)).Succeeded);
            Assert.True(cFrame.Assign(cDef.Columns[1], I4(1)).Succeeded);
            Assert.True(cFrame.Update().Succeeded);
        }
        session.Close();

        // Find Parents' data page and corrupt it so zero rows of Parents verify while TDEF stays readable.
        byte[] damaged = session.Snapshot();
        var pOwned = MapPages.InlinePages(damaged.AsSpan((int)pDef.OwnedMap.Page * D.PageSize, D.PageSize), pDef.OwnedMap.Row, D, out _)
            ?? throw new InvalidOperationException("Parents owned map expected inline");
        Assert.NotEmpty(pOwned);
        uint pDataPage = pOwned[0];
        damaged[(int)(pDataPage * D.PageSize)] = 0x99; // invalid page kind on Parents' only data page

        ConservativeRepairResult result = ConservativeRepairer.Salvage(damaged);
        Assert.NotNull(result.DestinationImage);
        Assert.True(result.Manifest.SuppressedObjectCount >= 1);
        Assert.Contains(result.Manifest.Entries, e =>
            e.ObjectName == "Parents"
            && e.DamageClass == DamageClass.CorruptHeaderOrPageBounds
            && e.RecoveryAction == "SuppressTableWithNoVerifiedRows");
        Assert.Contains(result.Manifest.Entries, e =>
            e.ObjectName == "Children"
            && e.DamageClass == DamageClass.BrokenCatalogLink
            && e.RecoveryAction == "SuppressBrokenForeignKeyConstraint");

        InspectionReport report = Inspector.Inspect(result.DestinationImage!, D);
        Assert.Empty(report.Problems);

        using var outMem = new MemoryDatabaseFile(result.DestinationImage!, D.PageSize);
        var outCache = new PageCache(outMem, outMem.Incarnation, D.PageSize, 64);
        CatalogSnapshot outCat = CatalogBootstrap.Open(outCache, D, outMem.PageCount, out _, readProperties: false)!;
        CatalogEntry chOut = outCat.LocalTables(D).Single(t => t.Name == "Children");
        TableDefinition chOutDef = TableDefDecoder.Decode(
            TableDefSegmentView.Open((uint)chOut.Id, p => result.DestinationImage!.AsMemory((int)(p * D.PageSize), D.PageSize), D, 16, out _)!,
            (uint)chOut.Id, D, out _)!;
        Assert.Single(chOutDef.PhysicalIndexes);
        Assert.Single(chOutDef.LogicalIndexes);
        Assert.Equal(0, chOutDef.PhysicalIndexes[0].Number);
        Assert.Equal(0, chOutDef.LogicalIndexes[0].PhysicalNumber);
    }
}
