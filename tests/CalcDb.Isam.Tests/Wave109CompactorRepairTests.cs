using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using CalcDb.Catalog;
using CalcDb.Catalog.Repair;
using CalcDb.Evidence;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Isam.Tests;

/// <summary>
/// Wave 109 Track 1 regression tests (<c>II-04</c>, <c>II-05</c>, <c>II-06</c>, <c>II-14 §25</c>, <c>F-175</c>,
/// <c>T-PLAT-49</c>, <c>R-REBUILD-1</c>, <c>R-ENC-1</c>):
/// <list type="bullet">
///   <item>Compactor <c>BigInt</c> index keys and truncated fixed-width column guards in <see cref="DatabaseCompactor.TryEncodeIndexField"/>.</item>
///   <item><see cref="DamageClassifier"/> B-tree interior separator fence, cross-leaf monotonic order, and leaf peer-chain invariants.</item>
///   <item><see cref="DamageClassifier"/> contested core system-table page refusal and damaged system-index <see cref="SalvageEntry"/> emission.</item>
///   <item><see cref="ConservativeRepairer.Salvage"/> atomic <c>(ConceptualTableID, FlatTableID)</c> complex-column pair suppression.</item>
///   <item><see cref="DamageClassifier"/> semantic LVAL suppression for catalog object types <c>1, 4, 5, 6, 9</c>, orphaned <c>Type = 9</c>
///   <c>CHECK</c> constraint filtering, and wide composite <c>Text(255)</c> key buffer safety.</item>
///   <item>ACCDB-to-Jet 4 modern scalar refusal (<c>BigInt</c>/<c>ExtendedDateTime</c>), leading <c>DATABASE=</c> connect normalization
///   with compression preservation, and <see cref="DatabasePasswordService"/> custom <c>&gt; 2</c>-byte SID refusal.</item>
/// </list>
/// </summary>
public sealed class Wave109CompactorRepairTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly DateTime FixedTimestamp = new(2026, 12, 16, 10, 0, 0, DateTimeKind.Unspecified);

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

    private static NativeVariant I8(long value) => new() { Vt = (ushort)VarType.I8, Int64 = value };

    private static unsafe NativeVariant Bstr(string text, List<OwnedVariant> cleanup)
    {
        OwnedVariant owned = OwnedVariant.FromText(text);
        cleanup.Add(owned);
        return *owned.Pointer;
    }

    private static string RepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir, "CalcDb.slnx")))
            {
                return dir;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        throw new InvalidOperationException("Repository root CalcDb.slnx not found.");
    }

    private static TableDefinition DecodeTableDef(byte[] image, uint tdefPage)
    {
        TableDefSegmentView seg = TableDefSegmentView.Open(tdefPage, p => image.AsMemory((int)(p * D.PageSize), D.PageSize), D, 16, out string? fail)!;
        Assert.NotNull(seg);
        TableDefinition? def = TableDefDecoder.Decode(seg, tdefPage, D, out fail);
        Assert.True(def is not null, fail);
        return def!;
    }

    // -------------------------------------------------------------------------
    // Bundle 1.1: BigInt index keys & truncated fixed-width column guards
    // -------------------------------------------------------------------------

    [Fact]
    public void Compactor_BigInt_index_keys_roundtrip_and_truncated_fixed_columns_fail_cleanly()
    {
        // Part A: BigInt indexed column compacts cleanly ACCDB -> ACCDB and preserves exact signed Int64 index order.
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        ulong dateBits = BitConverter.DoubleToUInt64Bits(FixedTimestamp.ToOADate());
        using (var session = new MemorySession(empty))
        {
            Assert.True(session.Writer().CreateTable(
                session.Workspace,
                new CreateTableRequest(
                    "BigTable",
                    [new NewField("ID", NewFieldType.Long), new NewField("BigVal", NewFieldType.BigInt)],
                    SchemaRoute.Sql,
                    Indexes: [new NewIndex("PK_BigTable", ["ID"], PrimaryKey: true)]),
                dateBits, dateBits).Succeeded);
            session.Close();

            Assert.True(session.Writer().CreateIndex(
                session.Workspace,
                new CreateIndexRequest("BigTable", new NewIndex("IX_BigVal", ["BigVal"], PrimaryKey: false, Unique: false), SchemaRoute.Sql),
                dateBits).Succeeded);
            session.Close();

            (TableDefinition def, TableEditContext ctx, MutationSemantics sem) = session.OpenTable("BigTable");
            using (sem)
            using (var cursor = TableCursor.Open(session.Cache, D, def, session.Pages, 1, out _)!)
            {
                var frame = new EditFrame(ctx, cursor, session.Workspace);
                long[] vals = [long.MaxValue, -500000000000L, 0L, 42L, long.MinValue];
                for (int i = 0; i < vals.Length; i++)
                {
                    Assert.True(frame.AddNew().Succeeded);
                    Assert.True(frame.Assign(def.Columns[0], I4(i + 1)).Succeeded);
                    Assert.True(frame.Assign(def.Columns[1], I8(vals[i])).Succeeded);
                    Assert.True(frame.Update().Succeeded);
                }
            }
            session.Close();

            byte[] ace2007BigInt = session.Snapshot();
            ace2007BigInt[D.Header.Version.Offset] = 0x02; // Ace2007 header so Compact exercises BigInt index key encoding (Wave76 pattern)
            CompactResult compacted = DatabaseCompactor.Compact(ace2007BigInt, new CompactRequest(FileFormat.Ace2007), D);
            Assert.True(compacted.Succeeded, $"{compacted.FailureKind} {compacted.NotModelledTag} {compacted.Detail}");
            Assert.NotNull(compacted.Image);
            Assert.Empty(Inspector.Inspect(compacted.Image!, D).Problems);

            using var dstFile = new MemoryDatabaseFile(compacted.Image!, D.PageSize);
            var dstCache = new PageCache(dstFile, dstFile.Incarnation, D.PageSize, 64);
            CatalogSnapshot cat = CatalogBootstrap.Open(dstCache, D, dstFile.PageCount, out _, readProperties: false)!;
            CatalogEntry entry = cat.LocalTables(D).Single(t => t.Name == "BigTable");
            TableDefinition dstDef = DecodeTableDef(compacted.Image!, (uint)entry.Id);
            PhysicalIndex bigIx = dstDef.PhysicalIndexes.Single(p =>
                dstDef.LogicalIndexes.Any(l => l.PhysicalNumber == p.Number && l.Name == "IX_BigVal"));

            var nav = new IndexNavigator(new PageSource(dstCache), D, bigIx, dstDef.FirstPage);
            var ordered = new List<long>();
            IndexPosition? pos = nav.First();
            while (pos is { } p)
            {
                using RowView? rv = RowResolver.Resolve(new PageSource(dstCache), D, p.Row, out _);
                Assert.NotNull(rv);
                NativeValue v = FieldDecoder.Read(rv!.Value, dstDef, dstDef.Columns[1], new PageSource(dstCache), D);
                ordered.Add(v.Integer);
                pos = nav.Next(p);
            }
            Assert.Null(nav.LastFailure);
            Assert.Equal([long.MinValue, -500000000000L, 0L, 42L, long.MaxValue], ordered);
        }

        // Part B: Corrupt variable-stored row delivering truncated bytes for an indexed BigInt (4 < 8) or Numeric (10 < 17)
        // column must fail cleanly with CompactFailureKind.Malformed (never throwing or fabricating 0 for Numeric!).
        foreach ((NewFieldType fieldType, int truncatedLen) in new[]
        {
            (NewFieldType.BigInt, 4),
            (NewFieldType.Decimal, 10),
        })
        {
            byte[] srcDb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
            using var tSession = new MemorySession(srcDb);
            NewField colSpec = fieldType == NewFieldType.Decimal
                ? new NewField("Val", fieldType, Precision: 18, Scale: 2)
                : new NewField("Val", fieldType);
            SchemaRoute createRoute = fieldType == NewFieldType.Decimal ? SchemaRoute.Ado : SchemaRoute.Sql;
            SchemaOutcome createOut = tSession.Writer().CreateTable(
                tSession.Workspace,
                new CreateTableRequest(
                    "TruncT",
                    [new NewField("ID", NewFieldType.Long), colSpec],
                    createRoute,
                    Indexes: [new NewIndex("PK_TruncT", ["ID"], PrimaryKey: true)]),
                dateBits, dateBits);
            Assert.True(createOut.Succeeded, $"{createOut.Refused} {createOut.Accepted}");
            tSession.Close();

            Assert.True(tSession.Writer().CreateIndex(
                tSession.Workspace,
                new CreateIndexRequest("TruncT", new NewIndex("IX_TruncT_Val", ["Val"], PrimaryKey: false, Unique: false), SchemaRoute.Sql),
                dateBits).Succeeded);
            tSession.Close();

            byte[] corrupt = tSession.Snapshot();
            corrupt[D.Header.Version.Offset] = 0x02; // Ace2007 header so Compact reaches TryEncodeIndexField / TryMakeKeyValue
            (TableDefinition origDef, _, _) = tSession.OpenTable("TruncT");

            // Rewrite TruncT's TDEF with Val stored in the variable region (Flags & ~0x01, VariableColumns = 1)
            // and write a single row whose Val variable slice is truncated to truncatedLen bytes.
            ColumnDescriptor idCol = origDef.Columns.Single(c => c.Name == "ID");
            ColumnDescriptor valCol = origDef.Columns.Single(c => c.Name == "Val");
            var varValSpec = new TableDefSpec(
                TableType: origDef.TableType,
                RowCount: 1,
                AutoNumber: origDef.AutoNumber,
                MaxColumns: (ushort)origDef.MaxColumns,
                VariableColumns: 1,
                OwnedMap: origDef.OwnedMap,
                FreeMap: origDef.FreeMap,
                Columns:
                [
                    new ColumnSpec(idCol.Name, idCol.TypeCode, (ushort)idCol.PhysicalNumber, 0, (ushort)idCol.ColumnId, idCol.TypeInfo, idCol.Flags, idCol.ExtendedFlags, (ushort)idCol.FixedOffset, (ushort)idCol.Length),
                    new ColumnSpec(valCol.Name, valCol.TypeCode, (ushort)valCol.PhysicalNumber, 0, (ushort)valCol.ColumnId, valCol.TypeInfo, (byte)(valCol.Flags & ~0x01), valCol.ExtendedFlags, 0, (ushort)valCol.Length),
                ],
                PhysicalIndexes:
                [
                    .. origDef.PhysicalIndexes.Select(static p => new PhysicalIndexSpec([.. p.Columns], p.OwnedMap, p.RootPage, p.Flags, p.EntryCount, p.UniqueEntryCount, p.ExtendedFlags)),
                ],
                LogicalIndexes:
                [
                    .. origDef.LogicalIndexes.Select(static l => new LogicalIndexSpec(l.Name, (uint)l.Number, (uint)l.PhysicalNumber, l.IndexType, l.RelatedTableType, l.RelatedIndex, l.RelatedTable, l.UpdateAction, l.DeleteAction)),
                ],
                LvalColumnMaps: []);
            TableDefEncoder.Encode(corrupt.AsSpan((int)(origDef.FirstPage * D.PageSize), D.PageSize), varValSpec, D);

            TableDefinition patchedDef = DecodeTableDef(corrupt, origDef.FirstPage);
            byte[] idBytes = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(idBytes, 1);
            byte[] shortValBytes = new byte[truncatedLen];
            shortValBytes[0] = 0x55;
            Assert.True(RowEncoder.TryEncode(
                patchedDef,
                [EncodedField.OfBytes(idBytes), EncodedField.OfBytes(shortValBytes)],
                D,
                out byte[]? rowBytes,
                out string? rowFail), rowFail);

            // Allocate a new data page at end of file and mark it owned by TruncT.
            uint newDataPage = (uint)(corrupt.Length / D.PageSize);
            byte[] extended = new byte[corrupt.Length + D.PageSize];
            corrupt.CopyTo(extended, 0);
            Span<byte> dpSpan = extended.AsSpan((int)(newDataPage * D.PageSize), D.PageSize);
            DataPages.Initialize(dpSpan, origDef.FirstPage, D);
            Assert.True(DataPages.TryAppendRow(dpSpan, rowBytes!, D, out _, out string? appFail), appFail);
            Assert.True(MapPages.TryInlineBit(extended.AsSpan((int)(origDef.OwnedMap.Page * D.PageSize), D.PageSize), origDef.OwnedMap.Row, newDataPage, D, out int ownOff, out byte ownMask, out _));
            extended[(int)(origDef.OwnedMap.Page * D.PageSize) + ownOff] |= ownMask;

            CompactResult failRes = DatabaseCompactor.Compact(extended, new CompactRequest(FileFormat.Ace2007), D);
            Assert.False(failRes.Succeeded);
            Assert.Null(failRes.Image);
            Assert.Equal(CompactFailureKind.Malformed, failRes.FailureKind);
        }
    }

    // -------------------------------------------------------------------------
    // Bundle 1.2: B-tree separator fence, cross-leaf ordering & peer correspondence
    // -------------------------------------------------------------------------

    [Fact]
    public void AuditPhysicalIndex_detects_swapped_multi_leaf_children_fence_violation_and_peer_mismatch()
    {
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        ulong dateBits = BitConverter.DoubleToUInt64Bits(FixedTimestamp.ToOADate());
        using var session = new MemorySession(empty);

        Assert.True(session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest(
                "WideIdx",
                [new NewField("ID", NewFieldType.Long), new NewField("K", NewFieldType.Text, Size: 80)],
                SchemaRoute.Sql,
                Indexes: [new NewIndex("PK_WideIdx", ["ID"], PrimaryKey: true)]),
            dateBits, dateBits).Succeeded);
        session.Close();

        Assert.True(session.Writer().CreateIndex(
            session.Workspace,
            new CreateIndexRequest("WideIdx", new NewIndex("IX_WideIdx_K", ["K"], PrimaryKey: false, Unique: false), SchemaRoute.Sql),
            dateBits).Succeeded);
        session.Close();

        (TableDefinition def, TableEditContext ctx, MutationSemantics sem) = session.OpenTable("WideIdx");
        var cleanup = new List<OwnedVariant>();
        try
        {
            using (sem)
            using (var cursor = TableCursor.Open(session.Cache, D, def, session.Pages, 1, out _)!)
            {
                var frame = new EditFrame(ctx, cursor, session.Workspace);
                for (int i = 0; i < 120; i++)
                {
                    Assert.True(frame.AddNew().Succeeded);
                    Assert.True(frame.Assign(def.Columns[0], I4(i + 1)).Succeeded);
                    Assert.True(frame.Assign(def.Columns[1], Bstr($"KEY_{i:D4}_" + new string((char)('A' + (i % 26)), 55), cleanup)).Succeeded);
                    Assert.True(frame.Update().Succeeded);
                }
            }
        }
        finally
        {
            foreach (OwnedVariant ov in cleanup) ov.Dispose();
        }
        session.Close();

        // Compact once so the multi-leaf B-tree layout is canonical (interior root + >= 2 leaves).
        CompactResult compacted = DatabaseCompactor.Compact(session.Snapshot(), new CompactRequest(FileFormat.Ace2007), D);
        Assert.True(compacted.Succeeded);
        byte[] clean = compacted.Image!;

        Assert.Equal(RepairStatus.CleanNoRepairNeeded, ConservativeRepairer.Salvage(clean).Manifest.Status);

        using var mem = new MemoryDatabaseFile(clean, D.PageSize);
        var cache = new PageCache(mem, mem.Incarnation, D.PageSize, 128);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, mem.PageCount, out _, readProperties: false)!;
        CatalogEntry entry = cat.LocalTables(D).Single(t => t.Name == "WideIdx");
        TableDefinition cleanDef = DecodeTableDef(clean, (uint)entry.Id);
        PhysicalIndex kIx = cleanDef.PhysicalIndexes.Single(p =>
            cleanDef.LogicalIndexes.Any(l => l.PhysicalNumber == p.Number && l.Name == "IX_WideIdx_K"));

        IndexPage root = IndexPages.Decode(clean.AsSpan((int)(kIx.RootPage * D.PageSize), D.PageSize), D, out _)!;
        Assert.False(root.IsLeaf);
        Assert.True(root.Count >= 1);
        uint leftChild = root.Entry(0).ChildPage!.Value;
        uint rightChild = root.Count >= 2 ? root.Entry(1).ChildPage!.Value : root.TailChild;

        // Case A: swap child0 and child1 in the interior root (keeping leaf peer pointers unchanged -> peer mismatch + fence violation).
        byte[] swappedChildrenOnly = [.. clean];
        {
            byte[][] intEntries = [.. IndexPages.Entries(root)];
            uint newTail = root.TailChild;
            if (root.Count >= 2)
            {
                BinaryPrimitives.WriteUInt32BigEndian(intEntries[0].AsSpan(intEntries[0].Length - 4), rightChild);
                BinaryPrimitives.WriteUInt32BigEndian(intEntries[1].AsSpan(intEntries[1].Length - 4), leftChild);
            }
            else
            {
                BinaryPrimitives.WriteUInt32BigEndian(intEntries[0].AsSpan(intEntries[0].Length - 4), rightChild);
                newTail = leftChild;
            }
            Span<byte> rootSpan = swappedChildrenOnly.AsSpan((int)(kIx.RootPage * D.PageSize), D.PageSize);
            IndexPages.InitializeLeaf(rootSpan, cleanDef.FirstPage, D);
            Assert.True(IndexPages.TryMakeInterior(rootSpan, intEntries, newTail, root.Level, D, out _));
        }

        ConservativeRepairResult resA = ConservativeRepairer.Salvage(swappedChildrenOnly);
        Assert.Equal(RepairStatus.SalvagedWithManifest, resA.Manifest.Status);
        Assert.False(resA.Manifest.IsLossless);
        Assert.Equal(1, resA.Manifest.RebuiltIndexCount);
        Assert.NotNull(resA.DestinationImage);
        Assert.Empty(Inspector.Inspect(resA.DestinationImage!, D).Problems);

        // Case B: ALSO rewrite leaf peer links so the swapped order has reciprocal matching peer links;
        // AuditPhysicalIndex MUST STILL catch the interior separator fence & cross-leaf order inversion!
        byte[] swappedWithPeers = [.. swappedChildrenOnly];
        {
            IndexPage oldLeft = IndexPages.Decode(clean.AsSpan((int)(leftChild * D.PageSize), D.PageSize), D, out _)!;
            IndexPage oldRight = IndexPages.Decode(clean.AsSpan((int)(rightChild * D.PageSize), D.PageSize), D, out _)!;
            uint afterRight = oldRight.NextPeer;
            // New order: rightChild -> leftChild -> afterRight
            IndexPages.SetPeers(swappedWithPeers.AsSpan((int)(rightChild * D.PageSize), D.PageSize), 0u, leftChild, D);
            IndexPages.SetPeers(swappedWithPeers.AsSpan((int)(leftChild * D.PageSize), D.PageSize), rightChild, afterRight, D);
            if (afterRight != 0)
            {
                IndexPage afterPage = IndexPages.Decode(swappedWithPeers.AsSpan((int)(afterRight * D.PageSize), D.PageSize), D, out _)!;
                IndexPages.SetPeers(swappedWithPeers.AsSpan((int)(afterRight * D.PageSize), D.PageSize), leftChild, afterPage.NextPeer, D);
            }
        }

        ConservativeRepairResult resB = ConservativeRepairer.Salvage(swappedWithPeers);
        Assert.Equal(RepairStatus.SalvagedWithManifest, resB.Manifest.Status);
        Assert.False(resB.Manifest.IsLossless);
        Assert.Equal(1, resB.Manifest.RebuiltIndexCount);
        Assert.NotNull(resB.DestinationImage);
        Assert.Equal(RepairStatus.CleanNoRepairNeeded, ConservativeRepairer.Salvage(resB.DestinationImage!).Manifest.Status);
    }

    // -------------------------------------------------------------------------
    // Bundle 1.3: Contested core system pages & damaged system-index SalvageEntry
    // -------------------------------------------------------------------------

    [Fact]
    public void Salvage_refuses_contested_core_system_table_page_without_trusting_traversal_order()
    {
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        ulong dateBits = BitConverter.DoubleToUInt64Bits(FixedTimestamp.ToOADate());
        using var session = new MemorySession(empty);

        Assert.True(session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest(
                "Claimant",
                [new NewField("ID", NewFieldType.Long)],
                SchemaRoute.Sql,
                Indexes: [new NewIndex("PK_Claimant", ["ID"], PrimaryKey: true)]),
            dateBits, dateBits).Succeeded);
        session.Close();

        byte[] source = session.Snapshot();
        (TableDefinition claimantDef, _, _) = session.OpenTable("Claimant");

        // Make Claimant's OwnedMap also claim MSysObjects data page 17 -> DuplicatePageOwnership on core system table!
        byte[] damaged = [.. source];
        Assert.True(MapPages.TryInlineBit(
            damaged.AsSpan((int)(claimantDef.OwnedMap.Page * D.PageSize), D.PageSize),
            claimantDef.OwnedMap.Row,
            17u,
            D,
            out int bitOff,
            out byte bitMask,
            out _));
        damaged[(int)(claimantDef.OwnedMap.Page * D.PageSize) + bitOff] |= bitMask;

        ConservativeRepairResult result = ConservativeRepairer.Salvage(damaged);

        Assert.Equal(RepairStatus.UnrecoverableFormat, result.Manifest.Status);
        Assert.Null(result.DestinationImage);
        Assert.False(result.Manifest.IsLossless);
        Assert.Contains(result.Manifest.Entries, e =>
            e.DamageClass == DamageClass.DuplicatePageOwnership
            && e.RecoveryAction == "RefuseContestedCoreSystemTableOwnership"
            && e.ObjectName == "MSysObjects");
        Assert.Contains(result.Manifest.Entries, e =>
            e.DamageClass == DamageClass.DuplicatePageOwnership
            && e.ObjectName == "Claimant"
            && e.PageNumbers.Contains(17u));
    }

    [Theory]
    [InlineData(10u, "MSysACEs")]
    [InlineData(12u, "MSysQueries")]
    [InlineData(14u, "MSysRelationships")]
    public void Salvage_records_damaged_system_index_entry_even_when_rebuild_policy_disabled(uint indexRootPage, string systemTableName)
    {
        byte[] clean = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        byte[] damaged = [.. clean];
        BinaryPrimitives.WriteUInt32LittleEndian(
            damaged.AsSpan((int)(indexRootPage * D.PageSize) + D.IndexPage.Owner.Offset),
            9999u);

        var noRebuild = new RepairPolicy { AllowIndexRebuildOnVerifiedRows = false };
        ConservativeRepairResult result = ConservativeRepairer.Salvage(damaged, noRebuild);

        Assert.Equal(RepairStatus.SalvagedWithManifest, result.Manifest.Status);
        Assert.False(result.Manifest.IsLossless);
        Assert.Equal(0, result.Manifest.RebuiltIndexCount);
        Assert.Contains(result.Manifest.Entries, e =>
            e.DamageClass == DamageClass.DamagedIndexWithVerifiedRows
            && e.ObjectName == systemTableName
            && e.OutcomeKind == SalvageOutcomeKind.Uncertain
            && e.RecoveryAction == "RecordDamagedSystemIndexRebuildDisabled");
    }

    // -------------------------------------------------------------------------
    // Bundle 1.4: Atomic (ConceptualTableID, FlatTableID) complex-column pairs
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Salvage_suppresses_complex_conceptual_and_flat_table_pair_atomically_in_both_directions(bool corruptConceptual)
    {
        // Retained ACE complex-column fixture r-cplx-rebuild-cx-mv-text (MSysComplexColumns + hidden f_<hex>_* flat table).
        const string mvFixtureSha = "2233efae95e2757c5009cbf3df66b9232d3440de6b5176e0ec4ed8ff730d81ba";
        byte[] source = ArtifactStore.ForRepository(RepoRoot()).ReadAll(mvFixtureSha);

        TableDefinition ccDef = DecodeTableDef(source, 18);
        using var srcMem = new MemoryDatabaseFile(source, D.PageSize);
        var srcCache = new PageCache(srcMem, srcMem.Incarnation, D.PageSize, 128);
        CatalogSnapshot srcCat = CatalogBootstrap.Open(srcCache, D, srcMem.PageCount, out _, readProperties: false)!;

        ColumnDescriptor colConc = ccDef.Columns.Single(c => c.Name == "ConceptualTableID");
        ColumnDescriptor colFlat = ccDef.Columns.Single(c => c.Name == "FlatTableID");
        int conceptualId = 0;
        int flatId = 0;
        foreach (RowView rv in RowResolver.Scan(new PageSource(srcCache), D, ccDef, srcMem.PageCount, []))
        {
            using (rv)
            {
                conceptualId = (int)FieldDecoder.Read(rv, ccDef, colConc, new PageSource(srcCache), D).Integer;
                flatId = (int)FieldDecoder.Read(rv, ccDef, colFlat, new PageSource(srcCache), D).Integer;
                break;
            }
        }
        Assert.True(conceptualId > 0 && flatId > 0);
        string concName = srcCat.Entries.Single(e => e.Id == conceptualId).Name;
        string flatName = srcCat.Entries.Single(e => e.Id == flatId).Name;

        // Corrupt either the conceptual table's TDEF page or its hidden f_* flat backing table's TDEF page.
        uint targetPage = (uint)(corruptConceptual ? conceptualId : flatId);
        byte[] damaged = [.. source];
        damaged[(int)(targetPage * D.PageSize)] = 0xEE; // corrupt TableDef page kind

        ConservativeRepairResult result = ConservativeRepairer.Salvage(damaged);

        Assert.Equal(RepairStatus.SalvagedWithManifest, result.Manifest.Status);
        Assert.False(result.Manifest.IsLossless);
        Assert.NotNull(result.DestinationImage);

        string expectedAction = corruptConceptual
            ? "SuppressOrphanedComplexFlatTable"
            : "SuppressComplexConceptualTableWithDamagedBacking";
        Assert.Contains(result.Manifest.Entries, e => e.RecoveryAction == expectedAction);

        // Destination must have zero Inspector problems, clean re-audit, and NEITHER conceptual NOR flat orphan table!
        InspectionReport inspect = Inspector.Inspect(result.DestinationImage!, D);
        Assert.Equal(ProfileRefusal.None, inspect.Refusal);
        Assert.Empty(inspect.Problems);
        Assert.Equal(RepairStatus.CleanNoRepairNeeded, ConservativeRepairer.Salvage(result.DestinationImage!).Manifest.Status);

        using var dstMem = new MemoryDatabaseFile(result.DestinationImage!, D.PageSize);
        var dstCache = new PageCache(dstMem, dstMem.Incarnation, D.PageSize, 128);
        CatalogSnapshot dstCat = CatalogBootstrap.Open(dstCache, D, dstMem.PageCount, out _, readProperties: false)!;
        Assert.DoesNotContain(dstCat.LocalTables(D), t => string.Equals(t.Name, concName, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(dstCat.LocalTables(D), t => string.Equals(t.Name, flatName, StringComparison.OrdinalIgnoreCase));
        foreach (CatalogEntry tbl in dstCat.LocalTables(D))
        {
            TableDefinition td = DecodeTableDef(result.DestinationImage!, (uint)tbl.Id);
            Assert.DoesNotContain(td.Columns, c => c.TypeCode == NativeTypes.Complex);
            Assert.False(tbl.Name.StartsWith("f_", StringComparison.OrdinalIgnoreCase), $"Orphaned flat table '{tbl.Name}' survived.");
        }
    }

    // -------------------------------------------------------------------------
    // Bundle 2.1: Suppress damaged MSysObjects semantic LVAL objects (Type 1, 4, 9)
    // -------------------------------------------------------------------------

    [Fact]
    public void Salvage_suppresses_MSysObjects_semantic_LVAL_damage_for_Type_4_Type_9_and_LvProp_instead_of_stripping_to_NULL()
    {
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        ulong dateBits = BitConverter.DoubleToUInt64Bits(FixedTimestamp.ToOADate());
        using var session = new MemorySession(empty);

        Assert.True(session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest(
                "IntactTable",
                [new NewField("ID", NewFieldType.Long)],
                SchemaRoute.Sql,
                Indexes: [new NewIndex("PK_IntactTable", ["ID"], PrimaryKey: true)]),
            dateBits, dateBits).Succeeded);
        session.Close();

        byte[] source = session.Snapshot();

        // Build a synthetic external LVAL descriptor pointing to an out-of-bounds page (0x00FFFF, slot 0)
        // so AuditLongValue fails cleanly with TruncatedLongValueChain.
        byte[] brokenExternalLval = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(brokenExternalLval.AsSpan(0, 4), 200u | 0x4000_0000u); // SingleExternal, length 200
        new RowLocator(0x00FFFFu, 0).Encode(brokenExternalLval.AsSpan(4, 4));

        // Inject:
        //  1) Type = 4 (ODBC linked table) with broken Connect LVAL
        //  2) Type = 9 (SQL CHECK constraint) with broken Connect LVAL
        //  3) Type = 5 (QueryDef) with broken LvProp LVAL
        byte[] damaged = InsertMSysObjectsRowWithRawLvals(source, 0x0020_0001, "OdbcBroken", type: 4, parentId: 0x0F000001, flags: 0,
            rawConnectLval: brokenExternalLval, rawLvPropLval: null, foreignName: "dbo.Remote");
        damaged = InsertMSysObjectsRowWithRawLvals(damaged, 0x0020_0002, "CK_Broken", type: 9, parentId: CheckConstraintCatalog.RecordedParentId,
            flags: CheckConstraintCatalog.RecordedFlags, rawConnectLval: brokenExternalLval, rawLvPropLval: null, foreignName: "IntactTable\0");
        damaged = InsertMSysObjectsRowWithRawLvals(damaged, 0x0020_0003, "QryBroken", type: 5, parentId: 0x0F000001, flags: 0,
            rawConnectLval: null, rawLvPropLval: brokenExternalLval, foreignName: null);

        ConservativeRepairResult result = ConservativeRepairer.Salvage(damaged);

        Assert.Equal(RepairStatus.SalvagedWithManifest, result.Manifest.Status);
        Assert.False(result.Manifest.IsLossless);
        Assert.NotNull(result.DestinationImage);
        Assert.Contains(result.Manifest.Entries, e => e.ObjectName == "OdbcBroken" && e.DamageClass == DamageClass.TruncatedLongValueChain);
        Assert.Contains(result.Manifest.Entries, e => e.ObjectName == "CK_Broken" && e.DamageClass == DamageClass.TruncatedLongValueChain);
        Assert.Contains(result.Manifest.Entries, e => e.ObjectName == "QryBroken" && e.DamageClass == DamageClass.TruncatedLongValueChain);

        InspectionReport inspect = Inspector.Inspect(result.DestinationImage!, D);
        Assert.Empty(inspect.Problems);

        using var dstMem = new MemoryDatabaseFile(result.DestinationImage!, D.PageSize);
        var dstCache = new PageCache(dstMem, dstMem.Incarnation, D.PageSize, 64);
        CatalogSnapshot dstCat = CatalogBootstrap.Open(dstCache, D, dstMem.PageCount, out _, readProperties: true)!;
        Assert.Contains(dstCat.LocalTables(D), t => t.Name == "IntactTable");
        Assert.DoesNotContain(dstCat.Entries, e => e.Name is "OdbcBroken" or "CK_Broken" or "QryBroken");
    }

    private static byte[] InsertMSysObjectsRowWithRawLvals(
        byte[] source,
        int objectId,
        string name,
        short type,
        int parentId,
        int flags,
        byte[]? rawConnectLval,
        byte[]? rawLvPropLval,
        string? foreignName)
    {
        byte[] image = [.. source];
        byte[] decodedPage0 = HeaderMask.Decode(image.AsSpan(0, D.PageSize), D);
        byte[] sidKey = new byte[2];
        DatabaseHeaderEncoder.DeriveSidKeystream(decodedPage0, sidKey);
        ulong creationBits = BinaryPrimitives.ReadUInt64LittleEndian(decodedPage0.AsSpan(DatabaseHeaderEncoder.CreationDateOffset));
        TableDefinition objectsDef = DecodeTableDef(image, 2);

        byte[] maskedAdmin = DefaultAdminSecurity.Admin.ToArray();
        for (int i = 0; i < maskedAdmin.Length && i < sidKey.Length; i++) maskedAdmin[i] ^= sidKey[i];

        byte[] idBytes = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(idBytes, objectId);
        byte[] parentBytes = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(parentBytes, parentId);
        byte[] flagsBytes = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(flagsBytes, flags);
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
                "ForeignName" when foreignName is not null => EncodedField.OfBytes(Encoding.Unicode.GetBytes(foreignName)),
                "Connect" when rawConnectLval is not null => EncodedField.OfBytes(rawConnectLval),
                "LvProp" when rawLvPropLval is not null => EncodedField.OfBytes(rawLvPropLval),
                _ => EncodedField.Null,
            };
        }

        Assert.True(RowEncoder.TryEncode(objectsDef, fields, D, out byte[]? rowBytes, out string? encFail), encFail);
        Assert.True(DataPages.TryAppendRow(image.AsSpan(17 * D.PageSize, D.PageSize), rowBytes!, D, out byte slot, out string? appFail), appFail);

        byte[] keyBuf = new byte[512];
        Assert.True(IndexKeys.TryWriteField(keyBuf, NativeTypes.Long, true, new KeyValue(KeyValueKind.Integer, Integer: parentId), out int pLen));
        SortDescriptor genSort = SortDescriptors.For(NewDatabaseRequest.GeneralLegacySort, out _)!;
        Assert.True(IndexKeys.TryWriteField(keyBuf.AsSpan(pLen), new FieldKeyCodec(NativeTypes.Text, genSort), true, KeyValue.OfText(name.AsMemory()), out int nLen));
        int fullLen0 = IndexKeys.FinishComposite(keyBuf, pLen + nLen);
        byte[] full0 = new byte[fullLen0 + 4];
        keyBuf.AsSpan(0, fullLen0).CopyTo(full0);
        WriteLeafTrailer(full0.AsSpan(fullLen0), 17u, slot);

        IndexPage ix0 = IndexPages.Decode(image.AsSpan(7 * D.PageSize, D.PageSize), D, out _)!;
        var entries0 = IndexPages.Entries(ix0).ToList();
        entries0.Add(full0);
        entries0.Sort(static (a, b) => IndexKeys.Compare(a, b));
        Assert.True(IndexPages.TryWriteEntries(image.AsSpan(7 * D.PageSize, D.PageSize), entries0, 0, D, out string? ix0Fail), ix0Fail);

        Assert.True(IndexKeys.TryWriteField(keyBuf, NativeTypes.Long, true, new KeyValue(KeyValueKind.Integer, Integer: objectId), out int idLen));
        byte[] full1 = new byte[idLen + 4];
        keyBuf.AsSpan(0, idLen).CopyTo(full1);
        WriteLeafTrailer(full1.AsSpan(idLen), 17u, slot);

        IndexPage ix1 = IndexPages.Decode(image.AsSpan(8 * D.PageSize, D.PageSize), D, out _)!;
        var entries1 = IndexPages.Entries(ix1).ToList();
        entries1.Add(full1);
        entries1.Sort(static (a, b) => IndexKeys.Compare(a, b));
        Assert.True(IndexPages.TryWriteEntries(image.AsSpan(8 * D.PageSize, D.PageSize), entries1, 0, D, out string? ix1Fail), ix1Fail);

        return image;
    }

    private static void WriteLeafTrailer(Span<byte> dest4, uint page, byte slot)
    {
        dest4[0] = (byte)(page >> 16);
        dest4[1] = (byte)(page >> 8);
        dest4[2] = (byte)page;
        dest4[3] = slot;
    }

    // -------------------------------------------------------------------------
    // Bundle 2.2: Filter orphaned Type = 9 SQL CHECK constraints
    // -------------------------------------------------------------------------

    [Fact]
    public void Salvage_filters_orphaned_Type_9_check_constraints_and_ACEs_when_owning_table_suppressed()
    {
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        ulong dateBits = BitConverter.DoubleToUInt64Bits(FixedTimestamp.ToOADate());
        using var session = new MemorySession(empty);

        Assert.True(session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest(
                "Guarded",
                [new NewField("ID", NewFieldType.Long)],
                SchemaRoute.Ado,
                Indexes: [new NewIndex("PK_Guarded", ["ID"], PrimaryKey: true)],
                CheckConstraint: new NewCheckConstraint("CK_Guarded_Pos", "ID", "[ID] > 0")),
            dateBits, dateBits).Succeeded);
        session.Close();

        Assert.True(session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest(
                "Survivor",
                [new NewField("ID", NewFieldType.Long)],
                SchemaRoute.Ado,
                Indexes: [new NewIndex("PK_Survivor", ["ID"], PrimaryKey: true)],
                CheckConstraint: new NewCheckConstraint("CK_Survivor_Pos", "ID", "[ID] > 0")),
            dateBits, dateBits).Succeeded);
        session.Close();

        byte[] source = session.Snapshot();
        (TableDefinition guardedDef, _, _) = session.OpenTable("Guarded");

        // Corrupt Guarded's TDEF page so Guarded is suppressed while Survivor remains intact.
        byte[] damaged = [.. source];
        damaged[(int)(guardedDef.FirstPage * D.PageSize)] = 0xCC;

        ConservativeRepairResult result = ConservativeRepairer.Salvage(damaged);

        Assert.Equal(RepairStatus.SalvagedWithManifest, result.Manifest.Status);
        Assert.NotNull(result.DestinationImage);
        Assert.Contains(result.Manifest.Entries, e =>
            e.DamageClass == DamageClass.BrokenCatalogLink
            && e.ObjectName == "CK_Guarded_Pos"
            && e.RecoveryAction == "SuppressOrphanedCheckConstraint");

        InspectionReport inspect = Inspector.Inspect(result.DestinationImage!, D);
        Assert.Empty(inspect.Problems);

        using var dstMem = new MemoryDatabaseFile(result.DestinationImage!, D.PageSize);
        var dstCache = new PageCache(dstMem, dstMem.Incarnation, D.PageSize, 64);
        CatalogSnapshot dstCat = CatalogBootstrap.Open(dstCache, D, dstMem.PageCount, out _, readProperties: true)!;
        Assert.DoesNotContain(dstCat.Entries, e => e.Name is "Guarded" or "CK_Guarded_Pos");
        Assert.Contains(dstCat.Entries, e => e.Name == "Survivor");

        IReadOnlyList<CheckConstraintCatalogEntry>? checks = CheckConstraintCatalog.Read(dstCache, D, dstCat, dstMem.PageCount, out string? chkFail);
        Assert.True(checks is not null, chkFail);
        CheckConstraintCatalogEntry singleCheck = Assert.Single(checks!);
        Assert.Equal("CK_Survivor_Pos", singleCheck.Name);
        Assert.Equal("Survivor", singleCheck.TableName);
        Assert.Null(singleCheck.NotAdmitted);
    }

    // -------------------------------------------------------------------------
    // Bundle 2.3: Composite Text(255) keyBuf overflow prevention
    // -------------------------------------------------------------------------

    [Fact]
    public void Compactor_and_Repair_handle_composite_wide_Text255_sharp_s_index_without_keyBuf_overflow()
    {
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        ulong dateBits = BitConverter.DoubleToUInt64Bits(FixedTimestamp.ToOADate());
        using var session = new MemorySession(empty);

        var cols = new List<NewField> { new("ID", NewFieldType.Long) };
        for (int c = 1; c <= 10; c++)
        {
            cols.Add(new NewField($"C{c}", NewFieldType.Text, Size: 255, UnicodeCompression: true));
        }

        SchemaOutcome wtOut = session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest(
                "WideText",
                cols,
                SchemaRoute.Ado,
                Indexes: [new NewIndex("PK_WideText", ["ID"], PrimaryKey: true)]),
            dateBits, dateBits);
        Assert.True(wtOut.Succeeded, $"{wtOut.Refused} {wtOut.Accepted}");
        session.Close();

        Assert.True(session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest(
                "TriggerRepair",
                [new NewField("ID", NewFieldType.Long)],
                SchemaRoute.Sql,
                Indexes: [new NewIndex("PK_Trigger", ["ID"], PrimaryKey: true)]),
            dateBits, dateBits).Succeeded);
        session.Close();

        string sharpS255A = new string('\u00DF', 255);
        string sharpS255B = new string('\u00DF', 254) + "Z";

        (TableDefinition wtDef, TableEditContext wtCtx, MutationSemantics wtSem) = session.OpenTable("WideText");
        var cleanup = new List<OwnedVariant>();
        try
        {
            using (wtSem)
            using (var cursor = TableCursor.Open(session.Cache, D, wtDef, session.Pages, 1, out _)!)
            {
                var frame = new EditFrame(wtCtx, cursor, session.Workspace);
                foreach ((int id, string c10) in new[] { (1, sharpS255A), (2, sharpS255B) })
                {
                    Assert.True(frame.AddNew().Succeeded);
                    Assert.True(frame.Assign(wtDef.Columns[0], I4(id)).Succeeded);
                    for (int c = 1; c <= 9; c++)
                    {
                        Assert.True(frame.Assign(wtDef.Columns[c], Bstr(sharpS255A, cleanup)).Succeeded);
                    }
                    Assert.True(frame.Assign(wtDef.Columns[10], Bstr(c10, cleanup)).Succeeded);
                    Assert.True(frame.Update().Succeeded);
                }
            }
        }
        finally
        {
            foreach (OwnedVariant ov in cleanup) ov.Dispose();
        }
        session.Close();

        // Add a real 10-column composite UNIQUE index (C1..C10) to WideText's TableDef so total raw composite key
        // exceeds 10,000 bytes (well beyond 4,096 / 8,192), then build canonical B-tree via DatabaseCompactor.Compact.
        byte[] with10ColIndex = session.Snapshot();
        TableDefinition srcWt = DecodeTableDef(with10ColIndex, wtDef.FirstPage);
        var colSpecs = new List<ColumnSpec>(srcWt.Columns.Count);
        foreach (ColumnDescriptor cd in srcWt.Columns)
        {
            colSpecs.Add(new ColumnSpec(cd.Name, cd.TypeCode, (ushort)cd.PhysicalNumber, (ushort)cd.VariableIndex, (ushort)cd.ColumnId, cd.TypeInfo, cd.Flags, cd.ExtendedFlags, (ushort)cd.FixedOffset, (ushort)cd.Length));
        }
        PhysicalIndex pk = srcWt.PhysicalIndexes[0];
        var ix10Cols = new List<IndexColumn>(10);
        for (int c = 1; c <= 10; c++)
        {
            ix10Cols.Add(new IndexColumn(srcWt.Columns[c].PhysicalNumber, Ascending: true, Flags: 0x01));
        }
        var updatedSpec = new TableDefSpec(
            TableType: srcWt.TableType,
            RowCount: srcWt.RowCount,
            AutoNumber: srcWt.AutoNumber,
            MaxColumns: (ushort)srcWt.MaxColumns,
            VariableColumns: (ushort)srcWt.VariableColumns,
            OwnedMap: srcWt.OwnedMap,
            FreeMap: srcWt.FreeMap,
            Columns: colSpecs,
            PhysicalIndexes:
            [
                new PhysicalIndexSpec(
                    [.. pk.Columns],
                    pk.OwnedMap, pk.RootPage, pk.Flags, pk.EntryCount, pk.UniqueEntryCount, pk.ExtendedFlags),
                new PhysicalIndexSpec(ix10Cols, pk.OwnedMap, pk.RootPage, Flags: 0x81),
            ],
            LogicalIndexes:
            [
                new LogicalIndexSpec("PK_WideText", 0, 0, IndexType: 1),
                new LogicalIndexSpec("IX_Wide10", 1, 1, IndexType: 0),
            ],
            LvalColumnMaps: []);
        TableDefEncoder.Encode(with10ColIndex.AsSpan((int)(srcWt.FirstPage * D.PageSize), D.PageSize), updatedSpec, D);

        // 1. DatabaseCompactor.Compact handles 10x Text(255) sharp-s without overflow and Inspector is clean.
        CompactResult compacted = DatabaseCompactor.Compact(with10ColIndex, new CompactRequest(FileFormat.Ace2007), D);
        Assert.True(compacted.Succeeded, $"{compacted.FailureKind} {compacted.Detail}");
        Assert.Empty(Inspector.Inspect(compacted.Image!, D).Problems);

        // 2. Clean audit verifies the 10-column wide composite index cleanly without keyBuf overflow.
        Assert.Equal(RepairStatus.CleanNoRepairNeeded, ConservativeRepairer.Salvage(compacted.Image!).Manifest.Status);

        // 3. Corrupt TriggerRepair's index so ConservativeRepairer runs CanBuildPhysicalIndex + rebuild on WideText.
        // WideText's IX_Wide10 MUST survive intact (NOT falsely suppressed!).
        byte[] damaged = [.. compacted.Image!];
        using (var cMem = new MemoryDatabaseFile(damaged, D.PageSize))
        {
            var cCache = new PageCache(cMem, cMem.Incarnation, D.PageSize, 64);
            CatalogSnapshot cCat = CatalogBootstrap.Open(cCache, D, cMem.PageCount, out _, readProperties: false)!;
            CatalogEntry trigEntry = cCat.LocalTables(D).Single(t => t.Name == "TriggerRepair");
            TableDefinition trigDef = DecodeTableDef(damaged, (uint)trigEntry.Id);
            BinaryPrimitives.WriteUInt32LittleEndian(
                damaged.AsSpan((int)(trigDef.PhysicalIndexes[0].RootPage * D.PageSize) + D.IndexPage.Owner.Offset),
                7777u);
        }

        ConservativeRepairResult salvaged = ConservativeRepairer.Salvage(damaged);
        Assert.Equal(RepairStatus.SalvagedWithManifest, salvaged.Manifest.Status);
        Assert.NotNull(salvaged.DestinationImage);
        Assert.DoesNotContain(salvaged.Manifest.Entries, e => e.ObjectName == "WideText");
        Assert.Empty(Inspector.Inspect(salvaged.DestinationImage!, D).Problems);

        using var dstMem = new MemoryDatabaseFile(salvaged.DestinationImage!, D.PageSize);
        var dstCache = new PageCache(dstMem, dstMem.Incarnation, D.PageSize, 64);
        CatalogSnapshot dstCat = CatalogBootstrap.Open(dstCache, D, dstMem.PageCount, out _, readProperties: false)!;
        CatalogEntry dstWt = dstCat.LocalTables(D).Single(t => t.Name == "WideText");
        TableDefinition dstWtDef = DecodeTableDef(salvaged.DestinationImage!, (uint)dstWt.Id);
        Assert.Contains(dstWtDef.LogicalIndexes, l => l.Name == "IX_Wide10");
    }

    // -------------------------------------------------------------------------
    // Bundle 3.1: ACCDB->Jet4 BigInt/ExtendedDateTime guard & Connect normalization
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(NewFieldType.BigInt)]
    [InlineData(NewFieldType.DateTime2)]
    public void Compactor_refuses_BigInt_and_ExtendedDateTime_ACCDB_to_Jet4_downgrade_with_NotModelled(NewFieldType modernType)
    {
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        ulong dateBits = BitConverter.DoubleToUInt64Bits(FixedTimestamp.ToOADate());
        using var session = new MemorySession(empty);

        Assert.True(session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest(
                "ModernTable",
                [new NewField("ID", NewFieldType.Long), new NewField("ModernCol", modernType)],
                SchemaRoute.Sql,
                Indexes: [new NewIndex("PK_Modern", ["ID"], PrimaryKey: true)]),
            dateBits, dateBits).Succeeded);
        session.Close();

        byte[] modernDb = session.Snapshot();

        // Native Ace2016/Ace2019 header refuses via NotModelled.CompactSourceFormat.
        CompactResult nativeRes = DatabaseCompactor.Compact(modernDb, new CompactRequest(FileFormat.Jet4), D);
        Assert.False(nativeRes.Succeeded);
        Assert.Null(nativeRes.Image);
        Assert.Equal(CompactFailureKind.NotModelled, nativeRes.FailureKind);
        Assert.Equal("NotModelled.CompactSourceFormat", nativeRes.NotModelledTag);

        // Even with an Ace2007 header (0x02), the isAccdbToMdb guard refuses BigInt/ExtendedDateTime via NotModelled.CompactModernTypesToJet4
        // rather than emitting a corrupt Jet 4 MDB.
        byte[] ace2007Header = [.. modernDb];
        ace2007Header[D.Header.Version.Offset] = 0x02;
        CompactResult res = DatabaseCompactor.Compact(ace2007Header, new CompactRequest(FileFormat.Jet4), D);

        Assert.False(res.Succeeded);
        Assert.Null(res.Image);
        Assert.Equal(CompactFailureKind.NotModelled, res.FailureKind);
        Assert.Equal("NotModelled.CompactModernTypesToJet4", res.NotModelledTag);
    }

    [Fact]
    public void NormalizeLinkedConnectPayload_handles_leading_DATABASE_and_preserves_compression()
    {
        // Keep the expanded Connect string <= 64 bytes (Inline LVAL) so inline compression preservation is tested
        // on MSysObjects.Connect (ExtendedFlags=0x00, where SingleRow LVALs must stay uncompressed UTF-16LE).
        string workDir = Path.Combine(Path.GetPathRoot(Path.GetTempPath()) ?? Path.DirectorySeparatorChar.ToString(), "w109");
        string expectedFull = Path.GetFullPath(Path.Combine(workDir, @"sub\back.accdb"));

        byte[] baseDb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);

        // 1. Leading "DATABASE=..." (no leading semicolon), uncompressed UTF-16LE inline LVAL.
        byte[] rawLeading = LongValuePlan.EncodeInline(Encoding.Unicode.GetBytes(@"DATABASE=sub\back.accdb;PWD=secret"));
        // 2. Leading "DATABASE=..." in Jet compressed form (0xFF 0xFE) inline LVAL.
        Assert.True(TextCodec.TryEncode(@"DATABASE=sub\back.accdb", TextCompressionPolicy.CompressIfShorter, out byte[]? compPayload, out _));
        Assert.True(compPayload![0] == 0xFF && compPayload[1] == 0xFE);
        byte[] compLeading = LongValuePlan.EncodeInline(compPayload);
        // 3. Infix ";DATABASE=..." inline LVAL.
        byte[] rawInfix = LongValuePlan.EncodeInline(Encoding.Unicode.GetBytes(@";DATABASE=sub\back.accdb"));
        // 4. Unrelated "MYDATABASE=..." stays untouched.
        byte[] rawUnrelated = LongValuePlan.EncodeInline(Encoding.Unicode.GetBytes(@"MYDATABASE=sub\back.accdb"));

        byte[] withLinks = InsertMSysObjectsRowWithRawLvals(baseDb, 0x0030_0001, "LnkLeading", type: 6, parentId: 0x0F000001, flags: 0,
            rawConnectLval: rawLeading, rawLvPropLval: null, foreignName: "Remote1");
        withLinks = InsertMSysObjectsRowWithRawLvals(withLinks, 0x0030_0002, "LnkCompressed", type: 6, parentId: 0x0F000001, flags: 0,
            rawConnectLval: compLeading, rawLvPropLval: null, foreignName: "Remote2");
        withLinks = InsertMSysObjectsRowWithRawLvals(withLinks, 0x0030_0003, "LnkInfix", type: 6, parentId: 0x0F000001, flags: 0,
            rawConnectLval: rawInfix, rawLvPropLval: null, foreignName: "Remote3");
        withLinks = InsertMSysObjectsRowWithRawLvals(withLinks, 0x0030_0004, "LnkUnrelated", type: 6, parentId: 0x0F000001, flags: 0,
            rawConnectLval: rawUnrelated, rawLvPropLval: null, foreignName: "Remote4");

        CompactResult compacted = DatabaseCompactor.Compact(
            withLinks,
            new CompactRequest(FileFormat.Ace2007, WorkingDirectory: workDir),
            D);
        Assert.True(compacted.Succeeded, $"{compacted.FailureKind} {compacted.Detail}");
        Assert.NotNull(compacted.Image);
        Assert.Empty(Inspector.Inspect(compacted.Image!, D).Problems);

        // Read back the raw Connect payloads from destination MSysObjects and verify both decoded text and compression preservation.
        using var dstMem = new MemoryDatabaseFile(compacted.Image!, D.PageSize);
        var dstCache = new PageCache(dstMem, dstMem.Incarnation, D.PageSize, 64);
        var src = new PageSource(dstCache);
        TableDefinition objDef = DecodeTableDef(compacted.Image!, 2);
        ColumnDescriptor colName = objDef.Columns.Single(c => c.Name == "Name");
        ColumnDescriptor colConn = objDef.Columns.Single(c => c.Name == "Connect");

        var connectByName = new Dictionary<string, (byte[] Raw, string Text)>(StringComparer.Ordinal);
        foreach (RowView rv in RowResolver.Scan(src, D, objDef, dstMem.PageCount, []))
        {
            using (rv)
            {
                string nm = FieldDecoder.Read(rv, objDef, colName, src, D).Text ?? "";
                if (!nm.StartsWith("Lnk", StringComparison.Ordinal)) continue;
                Assert.True(RowEnvelope.TryOpen(rv.Body, D, out RowEnvelope env, out _));
                FieldRead fr = env.ReadField(colConn, objDef.KnownFixedEnd(env.ColumnCount, D));
                Assert.Equal(FieldOutcome.Bytes, fr.Outcome);
                ReadOnlySpan<byte> fieldSlice = rv.Body.Slice(fr.Start, fr.End - fr.Start);
                LongValuePlan? plan = LongValuePlan.Inspect(fieldSlice, out string? planFail);
                Assert.True(plan is not null, planFail);
                byte[]? rawPayload = LongValueReader.Read(plan!, fieldSlice, src, D, 1 << 20, out TraversalFailure? lvFail);
                Assert.True(rawPayload is not null, lvFail?.Predicate);
                TextDecode td = TextCodec.Decode(rawPayload!);
                Assert.True(td.Succeeded, td.Failure);
                connectByName[nm] = (rawPayload!, td.Text!);
            }
        }

        Assert.Equal($"DATABASE={expectedFull};PWD=secret", connectByName["LnkLeading"].Text);
        Assert.False(connectByName["LnkLeading"].Raw.Length >= 2 && connectByName["LnkLeading"].Raw[0] == 0xFF && connectByName["LnkLeading"].Raw[1] == 0xFE);

        Assert.Equal($"DATABASE={expectedFull}", connectByName["LnkCompressed"].Text);
        Assert.True(connectByName["LnkCompressed"].Raw.Length >= 2 && connectByName["LnkCompressed"].Raw[0] == 0xFF && connectByName["LnkCompressed"].Raw[1] == 0xFE);

        Assert.Equal($";DATABASE={expectedFull}", connectByName["LnkInfix"].Text);
        Assert.Equal(@"MYDATABASE=sub\back.accdb", connectByName["LnkUnrelated"].Text);

        // CatalogBootstrap.Open (via FieldDecoder.Read + AllowCompressedText) must decode every normalized Connect cleanly.
        CatalogSnapshot? dstCat = CatalogBootstrap.Open(dstCache, D, dstMem.PageCount, out CatalogFailure? catFail, readProperties: false);
        Assert.Null(catFail);
        Assert.NotNull(dstCat);
        Assert.Equal($"DATABASE={expectedFull};PWD=secret", dstCat!.Entries.Single(e => e.Name == "LnkLeading").Connect);
        Assert.Equal($"DATABASE={expectedFull}", dstCat.Entries.Single(e => e.Name == "LnkCompressed").Connect);
        Assert.Equal($";DATABASE={expectedFull}", dstCat.Entries.Single(e => e.Name == "LnkInfix").Connect);
        Assert.Equal(@"MYDATABASE=sub\back.accdb", dstCat.Entries.Single(e => e.Name == "LnkUnrelated").Connect);
    }

    // -------------------------------------------------------------------------
    // Bundle 3.4: DatabasePasswordService custom >2-byte SID refusal & workspace read
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ChangeJet4Password_refuses_custom_gt2_byte_Owner_or_SID_before_writing_any_page(bool corruptMSysObjectsOwner)
    {
        byte[] mdb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.Jet4MdbGeneral(FixedTimestamp), D);
        byte[] modified = InjectCustomFourByteSid(mdb, corruptMSysObjectsOwner);
        byte[] hashBefore = SHA256.HashData(modified);

        using var session = new MemorySession(modified);
        CatalogSnapshot cat = CatalogBootstrap.Open(session.Cache, D, session.Pages, out _, readProperties: false)!;

        NewPasswordOutcome outcome = DatabasePasswordService.ChangePassword(
            session.Cache,
            session.Workspace,
            cat,
            session.Pages,
            D,
            readOnly: false,
            exclusiveSession: true,
            oldPassword: "",
            newPassword: "secret");

        Assert.False(outcome.Succeeded);
        Assert.Equal("NotModelled.NewPasswordCustomSid", outcome.NotModelledTag);
        Assert.Equal(hashBefore, SHA256.HashData(session.Snapshot()));
        Assert.Equal(0, session.File.Writes);
    }

    [Fact]
    public void ChangeJet4Password_succeeds_on_default_2_byte_SIDs_and_updates_overlay_and_disk_cleanly()
    {
        byte[] mdb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.Jet4MdbGeneral(FixedTimestamp), D);
        using var session = new MemorySession(mdb);
        ulong dateBits = BitConverter.DoubleToUInt64Bits(FixedTimestamp.ToOADate());

        // Create a user table (leaves a pending deferred close-commit in workspace before NewPassword pre-flight).
        Assert.True(session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest(
                "T_Pwd",
                [new NewField("ID", NewFieldType.Long)],
                SchemaRoute.Sql,
                Indexes: [new NewIndex("PK_T_Pwd", ["ID"], PrimaryKey: true)]),
            dateBits, dateBits).Succeeded);
        session.Close();

        CatalogSnapshot cat = CatalogBootstrap.Open(session.Cache, D, session.Pages, out _, readProperties: false)!;
        NewPasswordOutcome setPwd = DatabasePasswordService.ChangePassword(
            session.Cache,
            session.Workspace,
            cat,
            session.Pages,
            D,
            readOnly: false,
            exclusiveSession: true,
            oldPassword: "",
            newPassword: "alpha");
        Assert.True(setPwd.Succeeded, $"{setPwd.ErrorNumber} {setPwd.NotModelledTag} {setPwd.NotModelledDetail} {setPwd.Accepted}");

        byte[] afterSet = session.Snapshot();
        DatabaseProtectionInfo? info = DatabaseProtection.Inspect(afterSet.AsSpan(0, D.PageSize), D);
        Assert.NotNull(info);
        Assert.Equal("alpha", info!.Jet4Password);
    }

    private static byte[] InjectCustomFourByteSid(byte[] sourceMdb, bool inMSysObjects)
    {
        byte[] image = [.. sourceMdb];
        uint tdefPage = inMSysObjects ? 2u : 3u;
        string sidColName = inMSysObjects ? "Owner" : "SID";
        TableDefinition tdef = DecodeTableDef(image, tdefPage);
        uint dataPage = MapPages.InlinePages(
            image.AsSpan((int)(tdef.OwnedMap.Page * D.PageSize), D.PageSize),
            tdef.OwnedMap.Row,
            D,
            out _)![0];

        // Read first live row, replace Owner/SID with a 4-byte custom workgroup SID, append as a new row slot.
        ReadOnlySpan<byte> dpSpan = image.AsSpan((int)(dataPage * D.PageSize), D.PageSize);
        SlotView slot0 = DataPages.CheckedSlot(dpSpan, 0, D, out _)!.Value;
        ReadOnlySpan<byte> body = dpSpan.Slice(slot0.Start, slot0.Length);
        Assert.True(RowEnvelope.TryOpen(body, D, out RowEnvelope env, out _));
        int knownFixedEnd = tdef.KnownFixedEnd(env.ColumnCount, D);

        var fields = new EncodedField[tdef.Columns.Count];
        for (int i = 0; i < tdef.Columns.Count; i++)
        {
            ColumnDescriptor col = tdef.Columns[i];
            if (string.Equals(col.Name, sidColName, StringComparison.Ordinal))
            {
                fields[i] = EncodedField.OfBytes([0x01, 0x02, 0x03, 0x04]);
                continue;
            }
            FieldRead fr = env.ReadField(col, knownFixedEnd);
            fields[i] = fr.Outcome switch
            {
                FieldOutcome.Null => EncodedField.Null,
                FieldOutcome.Boolean => EncodedField.OfBoolean(fr.Value),
                FieldOutcome.Bytes => EncodedField.OfBytes(body.Slice(fr.Start, fr.End - fr.Start).ToArray()),
                _ => throw new InvalidOperationException($"Unexpected field outcome {fr.Outcome}"),
            };
        }

        Assert.True(RowEncoder.TryEncode(tdef, fields, D, out byte[]? encodedRow, out string? encFail), encFail);
        Assert.True(DataPages.TryAppendRow(image.AsSpan((int)(dataPage * D.PageSize), D.PageSize), encodedRow!, D, out _, out string? appFail), appFail);
        return image;
    }
}
