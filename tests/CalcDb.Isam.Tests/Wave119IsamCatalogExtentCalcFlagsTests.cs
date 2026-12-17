using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json;
using CalcDb.Catalog;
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
/// Wave 119 Track 1 regression tests covering:
/// <list type="bullet">
///   <item><b>Bundle 1 (<c>BUG-CRB-078</c>, <c>BUG-CRB-135</c>):</b>
///     <see cref="SameWidthWriter.Compile"/> session reserved-extent reuse and <c>ReservedExtentPages</c> propagation,
///     <see cref="TransactionCoordinator.CommitTransCore"/> pre-effect staging/overlay scope safety,
///     <see cref="EditFrame"/> <c>AfterRowMutation</c> failure before deferred close edits,
///     <see cref="StoredUniqueProbe"/> non-ASCII/descending/compound <c>&gt; 255</c>-unit <c>Memo</c> prefix probing
///     (<c>r-q-fmt-sort/memo-prefix-accdb</c>, <c>r-sort-3b/memo-index-ddl</c>, <c>r-sort-3b/create-memo</c>, <c>r-sort-3b/memo-text255-key</c>),
///     <see cref="LongValueReader.Read"/> deleted/overflow LVAL slot rejection,
///     DAO Calculated Memo (<c>TypeCode=10</c>, <c>CalculatedResultType=12</c>) runtime-error / snapshot <c>SameRow</c> / chained-LVAL freeing,
///     and <see cref="PopulationFamily"/> <c>HadDelete</c> rollback transition to <see cref="PopulationRollbackKind.Unrecorded"/>.</item>
///   <item><b>Bundle 2 (CP32 <c>SchemaTableFlagsMismatch</c> + Catalog follow-ups):</b>
///     ACE 16 host table <c>MSysObjects.Flags</c> bit <c>0x00040000</c> across all 12 sealed complex/history records
///     and <see cref="SchemaWriter"/> set/clear round-trips,
///     <see cref="SchemaWriter.AlterModifyColumn"/> <c>NotModelled.DdlCalculatedColumn</c> guard, and
///     <see cref="DatabaseCompactor"/> Agile-encrypted <c>dayMask</c> SID keystream restoration.</item>
/// </list>
/// </summary>
public sealed class Wave119IsamCatalogExtentCalcFlagsTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly DateTime FixedTimestamp = new(2026, 12, 17, 10, 0, 0, DateTimeKind.Unspecified);

    private static ulong FixedTsBits => BitConverter.DoubleToUInt64Bits(FixedTimestamp.ToOADate());

    private static string FindRepoRoot()
    {
        string dir = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(dir, "CalcDb.slnx")))
        {
            dir = Path.GetDirectoryName(dir)!;
        }
        return dir;
    }

    private static byte[] LoadFrozenFixture(string name)
    {
        string root = FindRepoRoot();
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "probes", "fixtures.json")));
        JsonElement entry = doc.RootElement.TryGetProperty("fixtures", out JsonElement group)
            ? group.GetProperty(name)
            : doc.RootElement.GetProperty(name);
        string sha = entry.GetProperty("sha256").GetString()!;
        string gzPath = Path.Combine(root, "evidence", "artifacts", sha + ".gz");
        using FileStream fs = File.OpenRead(gzPath);
        using var gz = new GZipStream(fs, CompressionMode.Decompress);
        using var ms = new MemoryStream();
        gz.CopyTo(ms);
        return ms.ToArray();
    }

    private static byte[] ReadKeptHandle(string relRecordPath, string handleName)
    {
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(Path.Combine(FindRepoRoot(), relRecordPath));
        HandleEvent ev = record.Capture!.Events
            .OfType<HandleEvent>()
            .First(e => e.Op == "read" && e.Handle == handleName && e.Bytes is { Length: > 0 });
        return Convert.FromHexString(ev.Bytes!);
    }

    private static NativeVariant I4(int value) => new() { Vt = (ushort)VarType.I4, Int64 = (uint)value };

    private static unsafe NativeVariant Bstr(string text, List<OwnedVariant> cleanup)
    {
        OwnedVariant owned = OwnedVariant.FromText(text);
        cleanup.Add(owned);
        return *owned.Pointer;
    }

    private sealed class TogglePublisher(IPositionedFile file) : IPublicationTarget
    {
        public bool FailWritable { get; set; }
        public IPositionedFile? OverrideFile { get; set; }

        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            if (FailWritable)
            {
                failure = "injected pre-effect writable lease failure";
                return null;
            }
            failure = null;
            return OverrideFile ?? file;
        }
    }

    private sealed class FaultAfterFirstWriteFile(IPositionedFile inner) : IPositionedFile
    {
        private int _writes;

        public bool FailSecondWrite { get; set; }

        public ulong Incarnation => inner.Incarnation;

        public FileIdentity Identity => inner.Identity;

        public TransferReceipt ReadAt(ulong offset, Memory<byte> buffer, CancellationToken cancellation = default) =>
            inner.ReadAt(offset, buffer, cancellation);

        public TransferReceipt WriteAt(ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default)
        {
            if (FailSecondWrite && ++_writes >= 2)
            {
                return new TransferReceipt
                {
                    FileIncarnation = Incarnation,
                    RequestId = 1,
                    RequestGeneration = 1,
                    Attempted = new ByteRange(offset, offset + (ulong)buffer.Length),
                    Status = TransferStatus.Failed,
                    ProvenPrefixBytes = 0,
                    NativeError = 1117,
                    PossibleEffect = new ByteRange(offset, offset + (ulong)buffer.Length),
                };
            }
            return inner.WriteAt(offset, buffer, cancellation);
        }

        public FileOperationResult Flush() => inner.Flush();

        public ulong GetExtent() => inner.GetExtent();

        public FileOperationResult SetExtent(ulong extent) => inner.SetExtent(extent);

        public void Dispose() { }
    }

    private sealed class MemorySession : IPublicationTarget, IDisposable
    {
        public MemoryDatabaseFile File { get; }
        public PageCache Cache { get; }
        public TransactionCoordinator Workspace { get; }
        public TogglePublisher Toggle { get; }
        public ulong Pages { get; private set; }

        public MemorySession(byte[] startBytes, bool useTogglePublisher = false)
        {
            File = new MemoryDatabaseFile([.. startBytes], D.PageSize);
            Cache = new PageCache(File, File.Incarnation, D.PageSize, 256);
            Pages = File.PageCount;
            Toggle = new TogglePublisher(File);
            Workspace = new TransactionCoordinator(new LockerId(1))
            {
                Publisher = useTogglePublisher ? Toggle : this,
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
            CatalogSnapshot cat = CatalogBootstrap.Open(Cache, D, Pages, out _, readProperties: false)!;
            return new SchemaWriter(Cache, D, cat, Pages, NewDatabaseRequest.GeneralLegacySort);
        }

        public (TableDefinition Table, TableEditContext Context, MutationSemantics Semantics) OpenTable(string name)
        {
            SyncExtent();
            CatalogSnapshot cat = CatalogBootstrap.Open(Cache, D, Pages, out _, readProperties: true)!;
            CatalogEntry entry = cat.Entries.Single(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase) && e.ParentId == cat.TablesContainer);
            TableDefSegmentView seg = TableDefSegmentView.Open((uint)entry.Id, page =>
            {
                using PagePin pin = Cache.Pin(page).Pin!;
                return pin.Bytes.ToArray();
            }, D, 16, out _)!;
            TableDefinition raw = TableDefDecoder.Decode(seg, (uint)entry.Id, D, out _)!;
            PropertyBlob? props = entry.Properties is { Length: > 0 } rawProps ? PropertyBlob.Read(rawProps, out _) : null;
            if (props is not null && raw.Columns.Any(c => ScalarCodecs.IsCalculated(c, D.Payload)))
            {
                raw = ScalarCodecs.BindCalculatedResults(raw, props, D.Payload);
            }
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
            SyncExtent();
        }

        public byte[] Snapshot() => File.Snapshot();

        public void Dispose()
        {
            Workspace.Dispose();
            File.Dispose();
        }
    }

    // -------------------------------------------------------------------------
    // Bundle 1 Item 1: SameWidthWriter.Compile reserved extent & ReservedExtentPages
    // -------------------------------------------------------------------------

    [Fact]
    public void BUG_CRB_078_Update_reuses_session_reserved_extent_and_propagates_newly_reserved_extent_pages()
    {
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        using var s = new MemorySession(empty);
        SchemaOutcome created = s.Writer().CreateTable(
            s.Workspace,
            new CreateTableRequest(
                "T",
                [new NewField("ID", NewFieldType.Long), new NewField("M", NewFieldType.Memo)],
                SchemaRoute.Sql,
                [new NewIndex("PK_T", ["ID"], PrimaryKey: true)]),
            FixedTsBits,
            FixedTsBits);
        Assert.True(created.Succeeded, created.Refused?.NotWritten ?? created.Accepted.Detail);
        s.Close();

        // Insert a base row with a small inline Memo so T has a data page.
        (TableDefinition table, TableEditContext ctx, MutationSemantics sem) = s.OpenTable("T");
        var cleanup = new List<OwnedVariant>();
        try
        {
            using (sem)
            using (TableCursor cur = TableCursor.Open(s.Cache, D, table, s.Pages, 1, out _)!)
            {
                using var frame = new EditFrame(ctx, cur, s.Workspace);
                ColumnDescriptor idCol = table.Columns.Single(c => c.Name == "ID");
                ColumnDescriptor mCol = table.Columns.Single(c => c.Name == "M");

                Assert.True(frame.AddNew().Succeeded);
                Assert.True(frame.Assign(idCol, I4(1)).Succeeded);
                Assert.True(frame.Assign(mCol, Bstr("seed", cleanup)).Succeeded);
                UpdateOutcome ins = frame.Update();
                Assert.True(ins.Succeeded, ins.Detail ?? ins.Error?.Describe());

                Assert.True(frame.AddNew().Succeeded);
                Assert.True(frame.Assign(idCol, I4(2)).Succeeded);
                Assert.True(frame.Assign(mCol, Bstr("inline-target", cleanup)).Succeeded);
                UpdateOutcome ins2 = frame.Update();
                Assert.True(ins2.Succeeded, ins2.Detail ?? ins2.Error?.Describe());
                s.Close();
            }

            // Re-open in a fresh session and trigger a reusable 32-page session extent reservation via a long rule LVAL spill.
            using var s2 = new MemorySession(s.Snapshot());
            SchemaOutcome ruleOut = s2.Writer().SetTableValidationProperty(
                s2.Workspace,
                "T",
                FieldValidationProperty.ValidationText,
                new string('R', 90),
                FixedTsBits);
            Assert.True(ruleOut.Succeeded, ruleOut.Refused?.NotWritten ?? ruleOut.Accepted.Detail);
            s2.SyncExtent();
            IReadOnlyList<uint> reservedBefore = s2.Workspace.SessionReservedPages(s2.Cache);
            Assert.NotEmpty(reservedBefore);
            Assert.True(s2.Workspace.HasReusableExtentSession(s2.Cache));

            // 1. Edit+Update growing M from inline -> chained LVAL must consume from sessionReservedPages (not fail "past the extent").
            (TableDefinition t2, TableEditContext ctx2, MutationSemantics sem2) = s2.OpenTable("T");
            using (sem2)
            using (TableCursor cur2 = TableCursor.Open(s2.Cache, D, t2, s2.Pages, 1, out _)!)
            {
                using var frame2 = new EditFrame(ctx2, cur2, s2.Workspace);
                ColumnDescriptor mCol2 = t2.Columns.Single(c => c.Name == "M");
                Assert.Equal(MoveOutcome.Moved, cur2.MoveFirst());
                Assert.True(frame2.Edit().Succeeded);
                string chain1 = new('A', 4200); // uncompressed UTF-16 = 8400B -> chained LVAL (3 pages)
                Assert.True(frame2.Assign(mCol2, Bstr(chain1, cleanup)).Succeeded);
                UpdateOutcome upd1 = frame2.Update();
                Assert.True(upd1.Succeeded, upd1.Detail ?? upd1.Error?.Describe());
                Assert.NotNull(upd1.Change?.Physical);
                Assert.Equal(3, upd1.Change!.Physical!.ConsumedReservedPages.Count);
                Assert.Equal(reservedBefore.Take(3).ToArray(), upd1.Change.Physical.ConsumedReservedPages);
                Assert.Equal(reservedBefore.Count - 3, s2.Workspace.SessionReservedPages(s2.Cache).Count);

                // 2. Exhaust all but 1 remaining reserved page, then UPDATE row to a 3-page chained LVAL across the extent boundary!
                s2.SyncExtent();
                IReadOnlyList<uint> remainingNow = s2.Workspace.SessionReservedPages(s2.Cache);
                Assert.True(remainingNow.Count >= 2);
                int toConsume = remainingNow.Count - 1;
                ColumnDescriptor idCol2 = t2.Columns.Single(c => c.Name == "ID");
                for (int k = 0; k < toConsume; k++)
                {
                    // 1500 uncompressed UTF-16 chars = 3000B -> 1 single-row LVAL page each from the reserved extent.
                    Assert.True(frame2.AddNew().Succeeded);
                    Assert.True(frame2.Assign(idCol2, I4(100 + k)).Succeeded);
                    Assert.True(frame2.Assign(mCol2, Bstr(new string('S', 1500), cleanup)).Succeeded);
                    UpdateOutcome fill = frame2.Update();
                    Assert.True(fill.Succeeded, fill.Detail ?? fill.Error?.Describe());
                }
                Assert.Single(s2.Workspace.SessionReservedPages(s2.Cache));

                // Now UPDATE row 2 (inline -> 8400B chained = 3 new LVAL pages) across the extent boundary!
                Assert.Equal(MoveOutcome.Moved, cur2.MoveFirst());
                Assert.Equal(MoveOutcome.Moved, cur2.MoveNext());
                Assert.Equal(2, cur2.Read(idCol2).Value.Integer);
                Assert.True(frame2.Edit().Succeeded);
                Assert.True(frame2.Assign(mCol2, Bstr(new string('Z', 4200), cleanup)).Succeeded);
                UpdateOutcome updCross = frame2.Update();
                Assert.True(updCross.Succeeded, updCross.Detail ?? updCross.Error?.Describe());
                PhysicalChange crossPhys = updCross.Change!.Physical!;
                Assert.Single(crossPhys.ConsumedReservedPages);
                Assert.True(crossPhys.HasReservedExtent);
                Assert.NotEmpty(crossPhys.ReservedExtentPages);
                foreach (uint rp in crossPhys.ReservedExtentPages)
                {
                    Assert.Contains(rp, crossPhys.ReleasedAtClose);
                }
                Assert.Equal(crossPhys.ReservedExtentPages, s2.Workspace.SessionReservedPages(s2.Cache));
            }

            s2.Close();
            Assert.Empty(Inspector.Inspect(s2.Snapshot(), D).Problems);
        }
        finally
        {
            foreach (OwnedVariant ov in cleanup) ov.Dispose();
        }
    }

    // -------------------------------------------------------------------------
    // Bundle 1 Item 2: TransactionCoordinator.CommitTransCore & EditFrame.AfterRowMutation
    // -------------------------------------------------------------------------

    [Fact]
    public void BUG_CRB_078_CommitTransCore_retains_pending_close_and_rollback_state_on_pre_effect_failure_and_clears_on_publish()
    {
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        using var s = new MemorySession(empty, useTogglePublisher: true);
        SchemaOutcome created = s.Writer().CreateTable(
            s.Workspace,
            new CreateTableRequest(
                "T",
                [new NewField("ID", NewFieldType.Long), new NewField("Val", NewFieldType.Long)],
                SchemaRoute.Sql,
                [new NewIndex("PK_T", ["ID"], PrimaryKey: true)]),
            FixedTsBits,
            FixedTsBits);
        Assert.True(created.Succeeded, created.Refused?.NotWritten ?? created.Accepted.Detail);
        s.Close();

        (TableDefinition table, TableEditContext ctx, MutationSemantics sem) = s.OpenTable("T");
        using (sem)
        using (TableCursor cur = TableCursor.Open(s.Cache, D, table, s.Pages, 1, out _)!)
        {
            using var frame = new EditFrame(ctx, cur, s.Workspace);
            ColumnDescriptor idCol = table.Columns.Single(c => c.Name == "ID");
            ColumnDescriptor valCol = table.Columns.Single(c => c.Name == "Val");

            Assert.True(frame.AddNew().Succeeded);
            Assert.True(frame.Assign(idCol, I4(1)).Succeeded);
            Assert.True(frame.Assign(valCol, I4(10)).Succeeded);
            Assert.True(frame.Update().Succeeded);
            s.Close();

            // Queue a deferred close TableDefCountsDelta(+1) edit on T's TableDef page (simulating deferred count commit).
            PageEdit deferredCountEdit = new(table.FirstPage, new TableDefCountsDelta(+1, null, [], [], D), PageRole.Catalog);
            s.Workspace.AppendDeferredCloseEdits(s.Cache, [deferredCountEdit]);
            Assert.Single(s.Workspace.PeekDeferredCloseEdits(s.Cache));

            // BeginTrans -> modify row 1 AND touch T's TableDef via a second insert so T's TableDef is in p.Overlay.ChangedPages.
            Assert.Null(s.Workspace.BeginTrans());
            Assert.True(frame.AddNew().Succeeded);
            Assert.True(frame.Assign(idCol, I4(2)).Succeeded);
            Assert.True(frame.Assign(valCol, I4(20)).Succeeded);
            Assert.True(frame.Update().Succeeded);

            // Fail ResolveOutermostCore BEFORE native effects via Writable returning null.
            s.Toggle.FailWritable = true;
            ResolutionOutcome failedCommit = s.Workspace.CommitTrans();
            Assert.Equal(MutationOpen.Publication, failedCommit.Open);

            // Deferred close edit MUST NOT have been dropped before native publication!
            Assert.Single(s.Workspace.PeekDeferredCloseEdits(s.Cache));

            // Now restore publisher and publish pending overlay -> CompletePublishedParticipant clears the staged close edit cleanly!
            s.Toggle.FailWritable = false;
            ResolutionReceipt receipt = s.Workspace.ResolveOutermost();
            Assert.Equal(ResolutionLogicalOutcome.Committed, receipt.LogicalScopeOutcome);
            Assert.Null(receipt.PrimaryError);
            Assert.Empty(s.Workspace.PeekDeferredCloseEdits(s.Cache));
        }
    }

    [Fact]
    public void BUG_CRB_078_CommitTransCore_rolls_back_staged_overlay_edits_on_pre_publish_edit_failure()
    {
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        using var s = new MemorySession(empty);
        SchemaOutcome created = s.Writer().CreateTable(
            s.Workspace,
            new CreateTableRequest(
                "T",
                [new NewField("ID", NewFieldType.Long)],
                SchemaRoute.Sql,
                [new NewIndex("PK_T", ["ID"], PrimaryKey: true)]),
            FixedTsBits,
            FixedTsBits);
        Assert.True(created.Succeeded, created.Refused?.NotWritten ?? created.Accepted.Detail);
        s.Close();

        (TableDefinition table, TableEditContext ctx, MutationSemantics sem) = s.OpenTable("T");
        using (sem)
        using (TableCursor cur = TableCursor.Open(s.Cache, D, table, s.Pages, 1, out _)!)
        {
            using var frame = new EditFrame(ctx, cur, s.Workspace);
            ColumnDescriptor idCol = table.Columns.Single(c => c.Name == "ID");

            // Queue two deferred close edits on table.FirstPage: the second (applied first in reverse order) succeeds (+1),
            // and the first (applied second) fails (negative row count below 0), exercising mid-loop rollback!
            PageEdit failingEdit = new(table.FirstPage, new TableDefCountsDelta(-99, null, [], [], D), PageRole.Catalog);
            PageEdit validEdit = new(table.FirstPage, new TableDefCountsDelta(+1, null, [], [], D), PageRole.Catalog);
            s.Workspace.AppendDeferredCloseEdits(s.Cache, [failingEdit, validEdit]);

            Assert.Null(s.Workspace.BeginTrans());
            Assert.True(frame.AddNew().Succeeded);
            Assert.True(frame.Assign(idCol, I4(1)).Succeeded);
            Assert.True(frame.Update().Succeeded);

            // Snapshot TableDef row count in the overlay before CommitTrans fails.
            byte[] overlayTdefBefore;
            using (PagePin pin = new PageSource(s.Cache, s.Workspace.OverlayOf(s.Cache)).Pin(table.FirstPage).Pin!)
            {
                overlayTdefBefore = pin.Bytes.ToArray();
            }

            Assert.Throws<FormatViolationException>(() => s.Workspace.CommitTrans());
            // Depth-1 frame stays intact, both deferred close edits stay intact, and p.Overlay was NOT half-mutated!
            Assert.Equal(1, s.Workspace.Depth);
            Assert.Equal(2, s.Workspace.PeekDeferredCloseEdits(s.Cache).Count);
            using (PagePin pinAfter = new PageSource(s.Cache, s.Workspace.OverlayOf(s.Cache)).Pin(table.FirstPage).Pin!)
            {
                Assert.Equal(overlayTdefBefore, pinAfter.Bytes.ToArray());
            }
            Assert.True(s.Workspace.Rollback().Succeeded);
        }
    }

    [Fact]
    public void BUG_CRB_078_EditFrame_AfterRowMutation_failure_does_not_queue_deferred_close_edits()
    {
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        using var s = new MemorySession(empty);
        SchemaOutcome created = s.Writer().CreateTable(
            s.Workspace,
            new CreateTableRequest(
                "T",
                [new NewField("ID", NewFieldType.Long)],
                SchemaRoute.Sql,
                [new NewIndex("PK_T", ["ID"], PrimaryKey: true)]),
            FixedTsBits,
            FixedTsBits);
        Assert.True(created.Succeeded, created.Refused?.NotWritten ?? created.Accepted.Detail);
        s.Close();

        (TableDefinition table, TableEditContext ctx, MutationSemantics sem) = s.OpenTable("T");
        ctx.AfterRowMutation = static (_, _, _, _) => new UpdateOutcome(new MutationError(MutationError.Duplicate, MutationErrorSource.Database));
        using (sem)
        using (TableCursor cur = TableCursor.Open(s.Cache, D, table, s.Pages, 1, out _)!)
        {
            using var frame = new EditFrame(ctx, cur, s.Workspace) { DeferInsertTableDefCounts = true };
            ColumnDescriptor idCol = table.Columns.Single(c => c.Name == "ID");
            Assert.True(frame.AddNew().Succeeded);
            Assert.True(frame.Assign(idCol, I4(1)).Succeeded);
            UpdateOutcome failed = frame.Update();
            Assert.False(failed.Succeeded);
            Assert.Equal(MutationError.Duplicate, failed.Error?.Number);
            Assert.Empty(s.Workspace.PeekDeferredCloseEdits(s.Cache));
            Assert.True(frame.CancelUpdate().Succeeded);
        }
    }

    // -------------------------------------------------------------------------
    // Bundle 1 Item 3: StoredUniqueProbe > 255-unit non-ASCII / descending / compound Memo
    // -------------------------------------------------------------------------

    [Fact]
    public void BUG_CRB_135_StoredUniqueProbe_handles_non_ASCII_descending_and_compound_Memo_over_255_and_refuses_unmodelled_sort()
    {
        // R-SORT-3 (evidence/r-q-fmt-sort/memo-prefix-accdb calls 89-206;
        // evidence/r-sort-3b/memo-index-ddl calls 65-69, 149-217; create-memo & memo-text255-key).
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        using var s = new MemorySession(empty);
        SchemaOutcome created = s.Writer().CreateTable(
            s.Workspace,
            new CreateTableRequest(
                "MT",
                [new NewField("ID", NewFieldType.Long), new NewField("Grp", NewFieldType.Long), new NewField("MD", NewFieldType.Memo), new NewField("MC", NewFieldType.Memo)],
                SchemaRoute.Sql,
                [new NewIndex("PK_MT", ["ID"], PrimaryKey: true)]),
            FixedTsBits,
            FixedTsBits);
        Assert.True(created.Succeeded, created.Refused?.NotWritten ?? created.Accepted.Detail);
        s.Close();

        SchemaOutcome uxAsc = s.Writer().CreateIndex(
            s.Workspace,
            new CreateIndexRequest("MT", new NewIndex("UX_MC", ["MC"], PrimaryKey: false, Unique: true), SchemaRoute.Sql),
            FixedTsBits);
        Assert.True(uxAsc.Succeeded, uxAsc.Refused?.NotWritten ?? uxAsc.Accepted.Detail);
        s.Close();

        (TableDefinition table, TableEditContext ctx, MutationSemantics sem) = s.OpenTable("MT");
        var cleanup = new List<OwnedVariant>();
        try
        {
            string m254 = new('m', 254);
            string widePrefix255 = "\u00E9" + m254; // 255 UTF-16 units with non-ASCII U+00E9

            using (sem)
            using (TableCursor cur = TableCursor.Open(s.Cache, D, table, s.Pages, 1, out _)!)
            {
                using var frame = new EditFrame(ctx, cur, s.Workspace);
                ColumnDescriptor idCol = table.Columns.Single(c => c.Name == "ID");
                ColumnDescriptor grpCol = table.Columns.Single(c => c.Name == "Grp");
                ColumnDescriptor mdCol = table.Columns.Single(c => c.Name == "MD");
                ColumnDescriptor mcCol = table.Columns.Single(c => c.Name == "MC");

                // End-to-end EditFrame: non-ASCII > 255 Memo inserts cleanly and collides 3022 on matching 255-unit prefix.
                Assert.True(frame.AddNew().Succeeded);
                Assert.True(frame.Assign(idCol, I4(1)).Succeeded);
                Assert.True(frame.Assign(grpCol, I4(10)).Succeeded);
                Assert.True(frame.Assign(mdCol, Bstr(widePrefix255 + "x", cleanup)).Succeeded);
                Assert.True(frame.Assign(mcCol, Bstr(widePrefix255 + "a", cleanup)).Succeeded);
                UpdateOutcome u1 = frame.Update();
                Assert.True(u1.Succeeded, u1.Detail ?? u1.Error?.Describe());

                Assert.True(frame.AddNew().Succeeded);
                Assert.True(frame.Assign(idCol, I4(2)).Succeeded);
                Assert.True(frame.Assign(grpCol, I4(10)).Succeeded);
                Assert.True(frame.Assign(mdCol, Bstr("distinct-md", cleanup)).Succeeded);
                Assert.True(frame.Assign(mcCol, Bstr(widePrefix255 + "b", cleanup)).Succeeded);
                UpdateOutcome dupAsc = frame.Update();
                Assert.False(dupAsc.Succeeded);
                Assert.Equal(MutationError.Duplicate, dupAsc.Error?.Number);
                Assert.True(frame.CancelUpdate().Succeeded);
            }

            // Build real descending Memo (r-sort-3b/memo-index-ddl IX_MKD ON MI (MK DESC)) and compound (Grp, MC)
            // B-tree index leaves and verify StoredUniqueProbe returns Taken/Free (not NotModelled) on > 255-unit non-ASCII keys!
            PhysicalIndex ascPhys = table.PhysicalIndexes.Single(p => p.Number == 1);
            LogicalIndex ascLog = table.LogicalIndexes.Single(l => l.Name == "UX_MC");
            ColumnDescriptor grpDescCol = table.Columns.Single(c => c.Name == "Grp");
            ColumnDescriptor mcDescCol = table.Columns.Single(c => c.Name == "MC");

            byte[] descLeafBytes = new byte[D.PageSize];
            IndexPages.InitializeLeaf(descLeafBytes, table.FirstPage, D);
            IndexColumn descIdxCol = new(mcDescCol.PhysicalNumber, Ascending: false, Flags: 0x00);
            byte[] descKey = IndexEntryInsert.EncodeKey(
                [mcDescCol],
                [descIdxCol],
                [new NativeValue(NativeKind.Text) { Text = widePrefix255 + "x" }],
                out string? keyFail)!;
            Assert.Null(keyFail);
            Assert.True(IndexPages.TryWriteEntries(descLeafBytes, [IndexEntryInsert.EncodeEntry(descKey, new RowId(44, 0))], prefixLength: 0, D, out _));

            byte[] compLeafBytes = new byte[D.PageSize];
            IndexPages.InitializeLeaf(compLeafBytes, table.FirstPage, D);
            IndexColumn compGrpCol = new(grpDescCol.PhysicalNumber, Ascending: true, Flags: 0x01);
            IndexColumn compMemoCol = new(mcDescCol.PhysicalNumber, Ascending: true, Flags: 0x01);
            byte[] compKey = IndexEntryInsert.EncodeKey(
                [grpDescCol, mcDescCol],
                [compGrpCol, compMemoCol],
                [new NativeValue(NativeKind.Long) { Integer = 10 }, new NativeValue(NativeKind.Text) { Text = widePrefix255 + "a" }],
                out string? compKeyFail)!;
            Assert.Null(compKeyFail);
            Assert.True(IndexPages.TryWriteEntries(compLeafBytes, [IndexEntryInsert.EncodeEntry(compKey, new RowId(44, 0))], prefixLength: 0, D, out _));

            s.SyncExtent();
            uint descLeafPage = (uint)s.Pages;
            uint compLeafPage = descLeafPage + 1;
            byte[] withLeaves = new byte[(compLeafPage + 1) * D.PageSize];
            s.Snapshot().CopyTo(withLeaves, 0);
            descLeafBytes.CopyTo(withLeaves, (int)(descLeafPage * D.PageSize));
            compLeafBytes.CopyTo(withLeaves, (int)(compLeafPage * D.PageSize));

            var descPhys = new PhysicalIndex(9, [descIdxCol], ascPhys.OwnedMap, descLeafPage, ascPhys.Flags, 1, 1, 0);
            var compPhys = new PhysicalIndex(10, [compGrpCol, compMemoCol], ascPhys.OwnedMap, compLeafPage, ascPhys.Flags, 1, 1, 0);
            LogicalIndex descLog = ascLog with { Name = "UX_MC_DESC", Number = 9, PhysicalNumber = 9 };
            LogicalIndex compLog = ascLog with { Name = "UX_GRP_MC", Number = 10, PhysicalNumber = 10 };
            TableDefinition extTable = table with
            {
                PhysicalIndexes = [.. table.PhysicalIndexes, descPhys, compPhys],
                LogicalIndexes = [.. table.LogicalIndexes, descLog, compLog],
            };
            var extBinder = new ExpressionRuleBinder(new ExpressionContext(
                7177, TextCompareMode.Database, DatabaseCollation.For(NewDatabaseRequest.GeneralLegacySort), ExpressionUse.Query));
            using MutationSemantics extSem = MutationSemantics.Compile("MT", extTable, null, extBinder, D.IndexDescriptor);
            IndexCheck uxDescCheck = extSem.Indexes.Single(ix => ix.Logical.Name == "UX_MC_DESC");
            IndexCheck uxCompCheck = extSem.Indexes.Single(ix => ix.Logical.Name == "UX_GRP_MC");
            using var extMem = new MemoryDatabaseFile(withLeaves, D.PageSize);
            var extCache = new PageCache(extMem, extMem.Incarnation, D.PageSize, 64);
            var extProbe = new StoredUniqueProbe(extCache, D, extTable, extMem.PageCount);

            // Descending > 255 non-ASCII Memo: same 255-unit prefix -> Taken; differing 255-unit prefix -> Free.
            Assert.Equal(UniqueAnswer.Taken, extProbe.Probe(uxDescCheck, [new NativeValue(NativeKind.Text) { Text = widePrefix255 + "y" }], self: null, s.Workspace));
            Assert.Equal(UniqueAnswer.Free, extProbe.Probe(uxDescCheck, [new NativeValue(NativeKind.Text) { Text = "\u00E9" + new string('m', 253) + "z" }], self: null, s.Workspace));

            // Compound (Grp, Memo) > 255 non-ASCII Memo: same Grp + same 255-unit prefix -> Taken; different Grp -> Free.
            Assert.Equal(UniqueAnswer.Taken, extProbe.Probe(uxCompCheck, [new NativeValue(NativeKind.Long) { Integer = 10 }, new NativeValue(NativeKind.Text) { Text = widePrefix255 + "z" }], self: null, s.Workspace));
            Assert.Equal(UniqueAnswer.Free, extProbe.Probe(uxCompCheck, [new NativeValue(NativeKind.Long) { Integer = 11 }, new NativeValue(NativeKind.Text) { Text = widePrefix255 + "z" }], self: null, s.Workspace));

            // Unmodelled sort order on a Memo column stays refused as UniqueAnswer.NotModelled (MutationOpen.UniqueIndex).
            ColumnDescriptor unmodelledMemoCol = table.Columns.Single(c => c.Name == "MC") with { TextSort = new TextSortOrder(0x040B, 0, 0) };
            TableDefinition unmodelledTable = table with
            {
                Columns = [.. table.Columns.Select(c => c.Name == "MC" ? unmodelledMemoCol : c)],
            };
            using MutationSemantics unmodelledSem = MutationSemantics.Compile("MT", unmodelledTable, null, extBinder, D.IndexDescriptor);
            IndexCheck uxMcCheck = unmodelledSem.Indexes.Single(ix => ix.Logical.Name == "UX_MC");
            var probe = new StoredUniqueProbe(s.Cache, D, unmodelledTable, s.Pages);
            UniqueAnswer unmodelledAnswer = probe.Probe(
                uxMcCheck,
                [new NativeValue(NativeKind.Text) { Text = "\u00E9" + new string('m', 260) }],
                self: null,
                s.Workspace);
            Assert.Equal(UniqueAnswer.NotModelled, unmodelledAnswer);
        }
        finally
        {
            foreach (OwnedVariant ov in cleanup) ov.Dispose();
        }
    }

    // -------------------------------------------------------------------------
    // Bundle 1 Item 4: LongValueReader.Read deleted/overflow LVAL slot guard
    // -------------------------------------------------------------------------

    [Fact]
    public void BUG_CRB_135_LongValueReader_Read_rejects_deleted_and_overflow_LVAL_slots()
    {
        byte[] image = new byte[3 * D.PageSize];
        Span<byte> lvalPage = image.AsSpan(2 * D.PageSize, D.PageSize);
        DataPages.InitializeLval(lvalPage, stamp: 0, D);
        byte[] payload = "hello-lval-world"u8.ToArray();
        Assert.True(DataPages.TryAppendRow(lvalPage, payload, D, out byte slot0, out _, lval: true));
        Assert.True(DataPages.TryAppendRow(lvalPage, payload, D, out byte slot1, out _, lval: true));

        // Mark slot0 deleted (0x4000) and slot1 overflow (0x8000).
        int slot0Off = D.DataPage.SlotBase + (slot0 * D.DataPage.SlotEntryBytes);
        int slot1Off = D.DataPage.SlotBase + (slot1 * D.DataPage.SlotEntryBytes);
        ushort w0 = BinaryPrimitives.ReadUInt16LittleEndian(lvalPage[slot0Off..]);
        ushort w1 = BinaryPrimitives.ReadUInt16LittleEndian(lvalPage[slot1Off..]);
        BinaryPrimitives.WriteUInt16LittleEndian(lvalPage[slot0Off..], (ushort)(w0 | 0x4000));
        BinaryPrimitives.WriteUInt16LittleEndian(lvalPage[slot1Off..], (ushort)(w1 | 0x8000));

        using var mem = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(mem, mem.Incarnation, D.PageSize, 16);
        var source = new PageSource(cache);

        var deletedPlan = new LongValuePlan(LongValueForm.SingleRow, (uint)payload.Length, new RowLocator(2, slot0), 0, 0);
        byte[]? deletedRead = LongValueReader.Read(deletedPlan, [], source, D, 1024, out TraversalFailure? delFail);
        Assert.Null(deletedRead);
        Assert.NotNull(delFail);
        Assert.Contains("not a live row", delFail!.Predicate);

        var overflowPlan = new LongValuePlan(LongValueForm.SingleRow, (uint)payload.Length, new RowLocator(2, slot1), 0, 0);
        byte[]? overflowRead = LongValueReader.Read(overflowPlan, [], source, D, 1024, out TraversalFailure? ovfFail);
        Assert.Null(overflowRead);
        Assert.NotNull(ovfFail);
        Assert.Contains("not a live row", ovfFail!.Predicate);
    }

    // -------------------------------------------------------------------------
    // Bundle 1 Item 5: DAO Calculated Memo (TypeCode == 10, CalculatedResultType == 12)
    // -------------------------------------------------------------------------

    [Fact]
    public void BUG_CRB_135_Calculated_Memo_guards_runtime_errors_snapshot_SameRow_and_chained_LVAL_free()
    {
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        using var s = new MemorySession(empty);
        var calcBinder = new ExpressionRuleBinder(new ExpressionContext(
            7177, TextCompareMode.Database, DatabaseCollation.For(NewDatabaseRequest.GeneralLegacySort), ExpressionUse.Query));
        SchemaOutcome created = s.Writer().CreateTable(
            s.Workspace,
            new CreateTableRequest(
                "CalcM",
                [
                    new NewField("ID", NewFieldType.Long),
                    new NewField("Div", NewFieldType.Long),
                    new NewField("Src", NewFieldType.Memo),
                    new NewField("CM", NewFieldType.Memo, Expression: "IIf([Div] = 0, 1 / 0, [Src])"),
                ],
                SchemaRoute.Dao,
                [new NewIndex("PK_CalcM", ["ID"], PrimaryKey: true)],
                RuleBinder: calcBinder),
            FixedTsBits,
            FixedTsBits);
        Assert.True(created.Succeeded, created.Refused?.NotWritten ?? created.Accepted.Detail);
        s.Close();

        (TableDefinition table, TableEditContext ctx, MutationSemantics sem) = s.OpenTable("CalcM");
        ColumnDescriptor idCol = table.Columns.Single(c => c.Name == "ID");
        ColumnDescriptor divCol = table.Columns.Single(c => c.Name == "Div");
        ColumnDescriptor srcCol = table.Columns.Single(c => c.Name == "Src");
        ColumnDescriptor cmCol = table.Columns.Single(c => c.Name == "CM");
        Assert.Equal(NativeTypes.Memo, cmCol.CalculatedResultType);
        Assert.True(cmCol.UsesLongValueStorage);

        // Also exercise the DAO Calculated Memo descriptor shape (TypeCode == 10 Text, CalculatedResultType == 12 Memo)
        // directly across EditFrame, RowBinding.SameRow, and SameWidthWriter.RemoveLongValue!
        ColumnDescriptor daoCalcMemoCol = cmCol with { TypeCode = NativeTypes.Text };
        Assert.Equal(NativeTypes.Text, daoCalcMemoCol.TypeCode);
        Assert.Equal(NativeTypes.Memo, daoCalcMemoCol.CalculatedResultType);
        Assert.True(daoCalcMemoCol.UsesLongValueStorage);
        TableDefinition daoTable = table with
        {
            Columns = [.. table.Columns.Select(c => c.Name == "CM" ? daoCalcMemoCol : c)],
        };
        CatalogSnapshot catNow = CatalogBootstrap.Open(s.Cache, D, s.Pages, out _, readProperties: true)!;
        PropertyBlob calcProps = PropertyBlob.Read(catNow.Entries.Single(e => e.Name == "CalcM").Properties!, out _)!;
        using MutationSemantics daoSem = MutationSemantics.Compile("CalcM", daoTable, calcProps, calcBinder, D.IndexDescriptor);
        var daoCtx = new TableEditContext(daoSem, new StoredUniqueProbe(s.Cache, D, daoTable, s.Pages), 7177, false, new TableFootprints(s.Cache, D, daoTable, s.Pages));
        idCol = daoTable.Columns.Single(c => c.Name == "ID");
        divCol = daoTable.Columns.Single(c => c.Name == "Div");
        srcCol = daoTable.Columns.Single(c => c.Name == "Src");
        cmCol = daoCalcMemoCol;

        var cleanup = new List<OwnedVariant>();
        try
        {
            using (sem)
            using (TableCursor cur = TableCursor.Open(s.Cache, D, daoTable, s.Pages, 1, out _)!)
            {
                using var frame = new EditFrame(daoCtx, cur, s.Workspace);

                // 1. Runtime error on DAO Calculated Memo (TypeCode=10, ResultType=12) must NOT emit NativeKind.CalculatedError.
                Assert.True(frame.AddNew().Succeeded);
                Assert.True(frame.Assign(idCol, I4(1)).Succeeded);
                Assert.True(frame.Assign(divCol, I4(0)).Succeeded);
                Assert.True(frame.Assign(srcCol, Bstr("x", cleanup)).Succeeded);
                FieldResult liveErrRead = frame.Read(cmCol);
                Assert.NotEqual(NativeKind.CalculatedError, liveErrRead.Value.Kind);
                UpdateOutcome errUpd = frame.Update();
                Assert.False(errUpd.Succeeded);
                Assert.Equal(MutationOpen.ColumnType, errUpd.Open);
                Assert.True(frame.CancelUpdate().Succeeded);

                // 2. Insert a single-row LVAL DAO Calculated Memo row, verify snapshot SameRow detects same-length LVAL edit!
                string longA = new('A', 200);
                string longB = new('B', 200);
                Assert.True(frame.AddNew().Succeeded);
                Assert.True(frame.Assign(idCol, I4(1)).Succeeded);
                Assert.True(frame.Assign(divCol, I4(1)).Succeeded);
                Assert.True(frame.Assign(srcCol, Bstr(longA, cleanup)).Succeeded);
                UpdateOutcome okIns = frame.Update();
                Assert.True(okIns.Succeeded, okIns.Detail ?? okIns.Error?.Describe());
                RowId insertedRow = okIns.Change!.Inserted!.Value;
                s.SyncExtent();

                using ReadView snapView = s.Cache.RegisterView().View!;
                using var binding = new RowBinding(new PageSource(s.Cache), D, daoTable);
                Assert.True(binding.SameRow(insertedRow, snapView));

                // Update Src from 200 'A's to 200 'B's (same-length LVAL rewrite on DAO Calculated Memo) via a cursor opened at the updated extent.
                using TableCursor curAfter = TableCursor.Open(s.Cache, D, daoTable, s.Pages, 1, out _)!;
                using var frameAfter = new EditFrame(daoCtx, curAfter, s.Workspace);
                Assert.Equal(MoveOutcome.Moved, curAfter.MoveFirst());
                Assert.True(frameAfter.Edit().Succeeded);
                Assert.True(frameAfter.Assign(srcCol, Bstr(longB, cleanup)).Succeeded);
                UpdateOutcome okUpd = frameAfter.Update();
                Assert.True(okUpd.Succeeded, okUpd.Detail ?? okUpd.Error?.Describe());
                s.SyncExtent();

                // SameRow detects the updated LVAL content on the DAO Calculated Memo column!
                using var bindingAfter = new RowBinding(new PageSource(s.Cache), D, daoTable);
                Assert.False(bindingAfter.SameRow(insertedRow, snapView));
                Assert.Equal(longB, curAfter.Read(cmCol).Value.Text);
            }
            s.Close();

            // 3. Verify SameWidthWriter.CompileDelete frees a chained (> 3816B) LVAL on a DAO Calculated Memo column
            //    (TypeCode == 10 Text, CalculatedResultType == 12 Memo) instead of refusing it as OLE!
            {
                using var sc = new MemorySession(NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D));
                Assert.True(sc.Writer().CreateTable(
                    sc.Workspace,
                    new CreateTableRequest("CMDel", [new NewField("ID", NewFieldType.Long), new NewField("M", NewFieldType.Memo)], SchemaRoute.Sql, [new NewIndex("PK_CMDel", ["ID"], PrimaryKey: true)]),
                    FixedTsBits,
                    FixedTsBits).Succeeded);
                sc.Close();
                (TableDefinition cmDef, TableEditContext cmCtx, MutationSemantics cmSem) = sc.OpenTable("CMDel");
                RowId chainedRow;
                using (cmSem)
                using (TableCursor cmCur = TableCursor.Open(sc.Cache, D, cmDef, sc.Pages, 1, out _)!)
                {
                    using var cmFrame = new EditFrame(cmCtx, cmCur, sc.Workspace);
                    Assert.True(cmFrame.AddNew().Succeeded);
                    Assert.True(cmFrame.Assign(cmDef.Columns[0], I4(1)).Succeeded);
                    Assert.True(cmFrame.Assign(cmDef.Columns[1], Bstr(new string('Q', 4200), cleanup)).Succeeded);
                    UpdateOutcome insChained = cmFrame.Update();
                    Assert.True(insChained.Succeeded, insChained.Detail ?? insChained.Error?.Describe());
                    chainedRow = insChained.Change!.Inserted!.Value;
                }
                sc.Close();
                TableDefinition calcMemoShapedDef = cmDef with
                {
                    Columns = [.. cmDef.Columns.Select(c => c.Name == "M" ? c with { TypeCode = NativeTypes.Text, CalculatedResultType = NativeTypes.Memo } : c)],
                };
                using MutationSemantics calcMemoDelSem = MutationSemantics.Compile("CMDel", calcMemoShapedDef, null, calcBinder, D.IndexDescriptor);
                var delWriter = new SameWidthWriter(new TableFootprints(sc.Cache, D, calcMemoShapedDef, sc.Pages));
                CompiledChange delCompiled = delWriter.CompileDelete(calcMemoDelSem, chainedRow);
                Assert.NotNull(delCompiled.Change);
                Assert.Null(delCompiled.NotWritten);
            }
            Assert.Empty(Inspector.Inspect(s.Snapshot(), D).Problems);
        }
        finally
        {
            foreach (OwnedVariant ov in cleanup) ov.Dispose();
        }
    }

    // -------------------------------------------------------------------------
    // Bundle 1 Item 6: PopulationFamily HadDelete on PopulationSavepoint
    // -------------------------------------------------------------------------

    [Fact]
    public void BUG_CRB_135_PopulationFamily_HadDelete_transitions_to_Unrecorded_after_Delete_Move_AddNew_Rollback()
    {
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        using var s = new MemorySession(empty);
        SchemaOutcome created = s.Writer().CreateTable(
            s.Workspace,
            new CreateTableRequest(
                "PD",
                [new NewField("ID", NewFieldType.Long)],
                SchemaRoute.Sql,
                [new NewIndex("PK_PD", ["ID"], PrimaryKey: true)]),
            FixedTsBits,
            FixedTsBits);
        Assert.True(created.Succeeded, created.Refused?.NotWritten ?? created.Accepted.Detail);
        s.Close();

        (TableDefinition table, TableEditContext ctx, MutationSemantics sem) = s.OpenTable("PD");
        using (sem)
        {
            using (TableCursor seedCur = TableCursor.Open(s.Cache, D, table, s.Pages, 1, out _)!)
            {
                using var seedFrame = new EditFrame(ctx, seedCur, s.Workspace);
                ColumnDescriptor idCol = table.Columns.Single(c => c.Name == "ID");
                for (int i = 1; i <= 3; i++)
                {
                    Assert.True(seedFrame.AddNew().Succeeded);
                    Assert.True(seedFrame.Assign(idCol, I4(i)).Succeeded);
                    Assert.True(seedFrame.Update().Succeeded);
                }
            }
            s.Close();

            var dynSource = new PageSource(s.Cache, s.Workspace);
            using PopulationCursor dyn = PopulationCursor.Open(dynSource, D, table, s.Pages, forwardOnly: false, out _)!;
            Assert.Equal(MoveOutcome.Moved, dyn.MoveLast()); // populate complete store (3 rows)
            Assert.Equal(MoveOutcome.Moved, dyn.MoveFirst());
            using var frame = new EditFrame(ctx, dyn, s.Workspace);
            ColumnDescriptor idColDyn = table.Columns.Single(c => c.Name == "ID");

            Assert.Null(s.Workspace.BeginTrans());
            // Delete row 1 -> MoveNext (clears Deleted position tag!) -> AddNew+Update -> Rollback.
            Assert.True(frame.Delete().Succeeded);
            Assert.Equal(MoveOutcome.Moved, dyn.MoveNext());
            Assert.True(frame.AddNew().Succeeded);
            Assert.True(frame.Assign(idColDyn, I4(99)).Succeeded);
            Assert.True(frame.Update().Succeeded);

            Assert.True(s.Workspace.Rollback().Succeeded);
            Assert.NotNull(dyn.UnrecordedRollback);
            Assert.Contains("Delete", dyn.UnrecordedRollback);
        }
    }

    // -------------------------------------------------------------------------
    // Bundle 2 Item 1: CP32 Host Complex Table MSysObjects.Flags (0x00040000)
    // -------------------------------------------------------------------------

    [Fact]
    public void CP32_complex_host_table_flags_0x00040000_match_sealed_ACE16_records_and_SchemaWriter()
    {
        static CatalogEntry GetEntry(byte[] img, string name)
        {
            using var mem = new MemoryDatabaseFile(img, D.PageSize);
            var cache = new PageCache(mem, mem.Incarnation, D.PageSize, 128);
            CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, mem.PageCount, out CatalogFailure? fail, readProperties: false)!;
            Assert.Null(fail);
            return cat.Entries.Single(e => e.Name == name);
        }

        // 1. Verify ALL sealed ACE 16 frozen fixtures.
        Assert.Equal(0x00040000, GetEntry(LoadFrozenFixture("r-cplx-rebuild-cx-types"), "MByte").Flags);
        Assert.Equal(0x00000000, GetEntry(LoadFrozenFixture("r-cplx-rebuild-cx-types"), "MInteger").Flags);
        Assert.Equal(0x00040000, GetEntry(LoadFrozenFixture("r-cplx-rebuild-cx-attach"), "T").Flags);
        Assert.Equal(0x00040000, GetEntry(LoadFrozenFixture("r-cplx-rebuild-cx-mv-text"), "T").Flags);
        Assert.Equal(0x00000000, GetEntry(LoadFrozenFixture("r-cplx-rebuild-cx-history"), "T").Flags);
        Assert.Equal(0x00000000, GetEntry(LoadFrozenFixture("r-cplx-rebuild-cx-calc"), "T").Flags);
        Assert.Equal(0x00040000, GetEntry(LoadFrozenFixture("r-fix-cat-txn-cx-history-accdb"), "T").Flags);
        Assert.Equal(0x00040000, GetEntry(LoadFrozenFixture("r-q2-ado-misc-cx"), "T").Flags);
        Assert.Equal(0x00000000, GetEntry(LoadFrozenFixture("r-fmt-1-accdb-calculated"), "T").Flags);

        byte[] cxTypes8 = LoadFrozenFixture("r-fix-cat-txn-cx-types-accdb");
        foreach (string tbl in new[] { "MByte", "MInteger", "MLong", "MSingle", "MDouble", "MGuid", "MDecimal", "MText" })
        {
            Assert.Equal(0x00040000, GetEntry(cxTypes8, tbl).Flags);
        }

        // 2. Verify kept-page transitions in r-q63, r-q65, and r-q68 (including pgh1 -> pgh2 clearing 0x00040000 -> 0).
        string r63 = @"evidence\r-q63-ready-gate\complex-fields-and-column-history-accdb\r-q63-ready-gate.complex-fields-and-column-history-accdb.a1.json";
        Assert.Equal(0x00000000, GetEntry(ReadKeptHandle(r63, "pg1"), "T").Flags);
        Assert.Equal(0x00040000, GetEntry(ReadKeptHandle(r63, "pg2"), "T").Flags);
        Assert.Equal(0x00040000, GetEntry(ReadKeptHandle(r63, "pg3"), "T").Flags);
        Assert.Equal(0x00040000, GetEntry(ReadKeptHandle(r63, "pg4"), "T").Flags);

        string r65 = @"evidence\r-q65-ready-gate\complex-fields-bookmark-and-appendonly-edges-accdb\r-q65-ready-gate.complex-fields-bookmark-and-appendonly-edges-accdb.18c6720253.a1.json";
        Assert.Equal(0x00000000, GetEntry(ReadKeptHandle(r65, "pgc0"), "T").Flags);
        Assert.Equal(0x00040000, GetEntry(ReadKeptHandle(r65, "pgc1"), "T").Flags);
        Assert.Equal(0x00000000, GetEntry(ReadKeptHandle(r65, "pgh0"), "H").Flags);
        Assert.Equal(0x00040000, GetEntry(ReadKeptHandle(r65, "pgh1"), "H").Flags);
        Assert.Equal(0x00000000, GetEntry(ReadKeptHandle(r65, "pgh2"), "H").Flags);

        string r68 = @"evidence\r-q68-ready-gate\edit-pub-and-cx-history-persist-accdb\r-q68-ready-gate.edit-pub-and-cx-history-persist-accdb.50cf0fcf65.a1.json";
        Assert.Equal(0x00000000, GetEntry(ReadKeptHandle(r68, "pgcx0"), "T").Flags);
        Assert.Equal(0x00040000, GetEntry(ReadKeptHandle(r68, "pgcx1"), "T").Flags);
        Assert.Equal(0x00000000, GetEntry(ReadKeptHandle(r68, "pgh0"), "H").Flags);
        Assert.Equal(0x00040000, GetEntry(ReadKeptHandle(r68, "pgh1"), "H").Flags);

        // 3. Verify SchemaWriter sets 0x00040000 on ComplexByte/ComplexText/Attachment/AppendOnly=True and clears on AppendOnly=False!
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        using var s = new MemorySession(empty);
        Assert.True(s.Writer().CreateTable(
            s.Workspace,
            new CreateTableRequest("MByte", [new NewField("ID", NewFieldType.Counter), new NewField("Name", NewFieldType.Text, Size: 20)], SchemaRoute.Sql, [new NewIndex("PK_MByte", ["ID"], PrimaryKey: true)]),
            FixedTsBits,
            FixedTsBits).Succeeded);
        s.Close();
        Assert.Equal(0x00000000, GetEntry(s.Snapshot(), "MByte").Flags);

        Assert.True(s.Writer().AddField(s.Workspace, new AddFieldRequest("MByte", new NewField("V", NewFieldType.ComplexByte), SchemaRoute.Dao), FixedTsBits).Succeeded);
        s.Close();
        Assert.Equal(0x00040000, GetEntry(s.Snapshot(), "MByte").Flags);

        // VersionHistory AppendOnly = True -> 0x00040000, then AppendOnly = False -> 0x00000000.
        Assert.True(s.Writer().CreateTable(
            s.Workspace,
            new CreateTableRequest("H", [new NewField("ID", NewFieldType.Counter), new NewField("M", NewFieldType.Memo)], SchemaRoute.Sql, [new NewIndex("PK_H", ["ID"], PrimaryKey: true)]),
            FixedTsBits,
            FixedTsBits).Succeeded);
        s.Close();
        Assert.Equal(0x00000000, GetEntry(s.Snapshot(), "H").Flags);

        Assert.True(s.Writer().SetFieldAppendOnly(s.Workspace, "H", "M", appendOnly: true, FixedTsBits).Succeeded);
        s.Close();
        Assert.Equal(0x00040000, GetEntry(s.Snapshot(), "H").Flags);

        Assert.True(s.Writer().SetFieldAppendOnly(s.Workspace, "H", "M", appendOnly: false, FixedTsBits).Succeeded);
        s.Close();
        Assert.Equal(0x00000000, GetEntry(s.Snapshot(), "H").Flags);

        // Preserve unrelated host MSysObjects.Flags bits (e.g. dbHiddenObject 0x00000001) across set and clear of 0x00040000!
        Assert.True(s.Writer().CreateTable(
            s.Workspace,
            new CreateTableRequest("H2", [new NewField("ID", NewFieldType.Counter), new NewField("M", NewFieldType.Memo)], SchemaRoute.Sql, [new NewIndex("PK_H2", ["ID"], PrimaryKey: true)]),
            FixedTsBits,
            FixedTsBits).Succeeded);
        s.Close();
        Assert.True(s.Writer().SetTableAttributes(s.Workspace, new SetTableAttributesRequest("H2", 1, SchemaRoute.Dao), FixedTsBits).Succeeded);
        s.Close();
        Assert.Equal(0x00000001, GetEntry(s.Snapshot(), "H2").Flags);
        SchemaOutcome aoSet = s.Writer().SetFieldAppendOnly(s.Workspace, "H2", "M", appendOnly: true, FixedTsBits);
        Assert.True(aoSet.Succeeded, aoSet.Refused?.NotWritten ?? aoSet.Accepted.Detail);
        s.Close();
        Assert.Equal(0x00040001, GetEntry(s.Snapshot(), "H2").Flags);
        SchemaOutcome aoClr = s.Writer().SetFieldAppendOnly(s.Workspace, "H2", "M", appendOnly: false, FixedTsBits);
        Assert.True(aoClr.Succeeded, aoClr.Refused?.NotWritten ?? aoClr.Accepted.Detail);
        s.Close();
        Assert.Equal(0x00000001, GetEntry(s.Snapshot(), "H2").Flags);
        Assert.Empty(Inspector.Inspect(s.Snapshot(), D).Problems);
    }

    // -------------------------------------------------------------------------
    // Bundle 2 Item 2: SchemaWriter.AlterModifyColumn calculated-column guard
    // -------------------------------------------------------------------------

    [Fact]
    public void Wave115_SchemaWriter_AlterModifyColumn_refuses_calculated_column_with_DdlCalculatedColumn()
    {
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        using var s = new MemorySession(empty);
        var calcBinder = new ExpressionRuleBinder(new ExpressionContext(
            7177, TextCompareMode.Database, DatabaseCollation.For(NewDatabaseRequest.GeneralLegacySort), ExpressionUse.Query));
        SchemaOutcome created = s.Writer().CreateTable(
            s.Workspace,
            new CreateTableRequest(
                "CalcT",
                [
                    new NewField("ID", NewFieldType.Long),
                    new NewField("A", NewFieldType.Long),
                    new NewField("C", NewFieldType.Long, Expression: "[A] + 1"),
                ],
                SchemaRoute.Dao,
                [new NewIndex("PK_CalcT", ["ID"], PrimaryKey: true)],
                RuleBinder: calcBinder),
            FixedTsBits,
            FixedTsBits);
        Assert.True(created.Succeeded, created.Refused?.NotWritten ?? created.Accepted.Detail);
        s.Close();

        byte[] before = s.Snapshot();
        AlterModifyColumnRequest[] requests =
        [
            new("CalcT", "C", AlterColumnKind.ModifyTypeOrSize, SchemaRoute.Sql, TargetType: NewFieldType.Double),
            new("CalcT", "C", AlterColumnKind.SetRequired, SchemaRoute.Sql),
            new("CalcT", "C", AlterColumnKind.ClearRequiredNoOp, SchemaRoute.Sql),
            new("CalcT", "C", AlterColumnKind.SetDefault, SchemaRoute.Ado, DefaultValue: "0"),
            new("CalcT", "C", AlterColumnKind.DropDefault, SchemaRoute.Ado),
            new("CalcT", "C", AlterColumnKind.ReseedCounter, SchemaRoute.Sql, CounterSeed: 10, CounterIncrement: 1),
        ];

        foreach (AlterModifyColumnRequest req in requests)
        {
            SchemaOutcome outcome = s.Writer().AlterModifyColumn(s.Workspace, req, FixedTsBits);
            Assert.False(outcome.Succeeded);
            Assert.NotNull(outcome.Refused);
            Assert.Contains("NotModelled.DdlCalculatedColumn", outcome.Refused.Value.NotWritten);
        }
        Assert.Equal(before, s.Snapshot());
    }

    // -------------------------------------------------------------------------
    // Bundle 2 Item 3: DatabaseCompactor Agile-encrypted SID keystream restoration
    // -------------------------------------------------------------------------

    [Fact]
    public void Wave118_DatabaseCompactor_restores_dayMask_SID_keystream_for_AccdbAgileEncrypted_source()
    {
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        using var s = new MemorySession(empty);
        SchemaOutcome created = s.Writer().CreateTable(
            s.Workspace,
            new CreateTableRequest(
                "SecretT",
                [new NewField("ID", NewFieldType.Long)],
                SchemaRoute.Sql,
                [new NewIndex("PK_SecretT", ["ID"], PrimaryKey: true)]),
            FixedTsBits,
            FixedTsBits);
        Assert.True(created.Succeeded, created.Refused?.NotWritten ?? created.Accepted.Detail);
        s.Close();

        // Step 1: Compact plaintext ACCDB into an Agile-encrypted ACCDB (password "pw123").
        CompactResult encryptedRes = DatabaseCompactor.Compact(
            s.Snapshot(),
            new CompactRequest(FileFormat.Ace2007, TargetPassword: "pw123", CreationDateBits: FixedTsBits),
            D);
        Assert.True(encryptedRes.Succeeded, encryptedRes.Detail);
        byte[] encryptedImg = encryptedRes.Image!;
        Assert.Equal(DatabaseProtectionKind.AccdbAgileEncrypted, DatabaseProtection.Inspect(encryptedImg.AsSpan(0, D.PageSize), D)!.Kind);

        // Step 2: Compact the Agile-encrypted ACCDB back to plaintext (ClearPassword: true).
        CompactResult decryptedRes = DatabaseCompactor.Compact(
            encryptedImg,
            new CompactRequest(FileFormat.Ace2007, SourcePassword: "pw123", ClearPassword: true, CreationDateBits: FixedTsBits),
            D);
        Assert.True(decryptedRes.Succeeded, decryptedRes.Detail);
        byte[] plainImg = decryptedRes.Image!;
        Assert.Empty(Inspector.Inspect(plainImg, D).Problems);

        // Verify MSysObjects.Owner and MSysACEs.SID unmask cleanly to DefaultAdminSecurity.Admin / Users / Admins!
        byte[] decodedPlain0 = HeaderMask.Decode(plainImg.AsSpan(0, D.PageSize), D);
        byte[] plainKeystream = new byte[2];
        DatabaseHeaderEncoder.DeriveSidKeystream(decodedPlain0, plainKeystream);

        using var mem = new MemoryDatabaseFile(plainImg, D.PageSize);
        var cache = new PageCache(mem, mem.Incarnation, D.PageSize, 128);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, mem.PageCount, out CatalogFailure? catFail, readProperties: false)!;
        Assert.Null(catFail);

        IReadOnlyList<SystemRow> objRows = SystemTables.Read(
            cache,
            D,
            cat,
            mem.PageCount,
            "MSysObjects",
            [("Name", NativeTypes.Text), ("Owner", NativeTypes.Binary)],
            out string? objFail)!;
        Assert.Null(objFail);
        SystemRow secretObj = objRows.Single(r => string.Equals(r[0].Text, "SecretT", StringComparison.Ordinal));
        Assert.Equal(DefaultAdminSecurity.Admin, DefaultAdminSecurity.Mask(secretObj[1].Bytes!, plainKeystream));

        CatalogEntry secretEntry = cat.Entries.Single(e => e.Name == "SecretT");
        IReadOnlyList<SystemRow> aceRows = SystemTables.Read(
            cache,
            D,
            cat,
            mem.PageCount,
            "MSysACEs",
            [("ObjectId", NativeTypes.Long), ("SID", NativeTypes.Binary)],
            out string? aceFail)!;
        Assert.Null(aceFail);
        byte[][] unmaskedSids = [.. aceRows
            .Where(r => r[0].Integer == secretEntry.Id)
            .Select(r => DefaultAdminSecurity.Mask(r[1].Bytes!, plainKeystream))];
        Assert.Equal(DefaultAdminSecurity.NewTableAces.Count, unmaskedSids.Length);
        foreach ((byte[] expectedSid, _) in DefaultAdminSecurity.NewTableAces)
        {
            Assert.Contains(unmaskedSids, actual => actual.SequenceEqual(expectedSid));
        }
    }

    [Fact]
    public void BUG_CRB_078_ResolveLiveRollback_clears_staged_commit_removals_so_next_commit_reapplies_deferred_close_edit()
    {
        // Gate 4 Major #1 regression: if CommitTrans folds a deferred close edit into the overlay,
        // publication fails mid-write (entering NeedsResolution), and the caller recovers via
        // ResolveLiveRollback, _stagedCommitRemovals must be cleared so a subsequent CommitTrans
        // re-applies the deferred close edit instead of silently skipping it!
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        using var s = new MemorySession(empty, useTogglePublisher: true);
        SchemaOutcome created = s.Writer().CreateTable(
            s.Workspace,
            new CreateTableRequest(
                "T",
                [new NewField("ID", NewFieldType.Long), new NewField("Val", NewFieldType.Long)],
                SchemaRoute.Sql,
                [new NewIndex("PK_T", ["ID"], PrimaryKey: true)]),
            FixedTsBits,
            FixedTsBits);
        Assert.True(created.Succeeded, created.Refused?.NotWritten ?? created.Accepted.Detail);
        s.Close();

        (TableDefinition table, TableEditContext ctx, MutationSemantics sem) = s.OpenTable("T");
        using (sem)
        using (TableCursor cur = TableCursor.Open(s.Cache, D, table, s.Pages, 1, out _)!)
        {
            using var frame = new EditFrame(ctx, cur, s.Workspace);
            ColumnDescriptor idCol = table.Columns.Single(c => c.Name == "ID");
            ColumnDescriptor valCol = table.Columns.Single(c => c.Name == "Val");

            Assert.True(frame.AddNew().Succeeded);
            Assert.True(frame.Assign(idCol, I4(1)).Succeeded);
            Assert.True(frame.Assign(valCol, I4(10)).Succeeded);
            Assert.True(frame.Update().Succeeded);
            s.Close();

            // Queue a deferred close TableDefCountsDelta(+1) edit on T's TableDef page (row count currently 1).
            PageEdit deferredCountEdit = new(table.FirstPage, new TableDefCountsDelta(+1, null, [], [], D), PageRole.Catalog);
            s.Workspace.AppendDeferredCloseEdits(s.Cache, [deferredCountEdit]);
            Assert.Single(s.Workspace.PeekDeferredCloseEdits(s.Cache));

            // Transaction 1: insert row 2 (modifies data page + PK page + T's TableDef) and fail the 2nd page write
            // so CommitTrans enters NeedsResolution after staging the deferred close edit removal.
            Assert.Null(s.Workspace.BeginTrans());
            Assert.True(frame.AddNew().Succeeded);
            Assert.True(frame.Assign(idCol, I4(2)).Succeeded);
            Assert.True(frame.Assign(valCol, I4(20)).Succeeded);
            Assert.True(frame.Update().Succeeded);

            var faultFile = new FaultAfterFirstWriteFile(s.File) { FailSecondWrite = true };
            s.Toggle.OverrideFile = faultFile;
            ResolutionOutcome failedCommit = s.Workspace.CommitTrans();
            Assert.Equal(MutationOpen.Publication, failedCommit.Open);
            Assert.Single(s.Workspace.UnresolvedAttempts);

            // Recover via ResolveLiveRollback using the healthy underlying file.
            s.Toggle.OverrideFile = null;
            ResolutionReceipt rbReceipt = s.Workspace.ResolveLiveRollback();
            Assert.Equal(ResolutionLogicalOutcome.RolledBack, rbReceipt.LogicalScopeOutcome);
            Assert.Empty(s.Workspace.UnresolvedAttempts);
            // The deferred close edit was NOT published, so it must still be queued.
            Assert.Single(s.Workspace.PeekDeferredCloseEdits(s.Cache));

            // Transaction 2: insert row 3 and commit cleanly. The deferred close +1 edit MUST be re-folded into
            // T's TableDef (not skipped by stale _stagedCommitRemovals) so on-disk RowCount becomes 1 (row 1) + 1 (row 3) + 1 (deferred) = 3!
            Assert.Null(s.Workspace.BeginTrans());
            Assert.True(frame.AddNew().Succeeded);
            Assert.True(frame.Assign(idCol, I4(3)).Succeeded);
            Assert.True(frame.Assign(valCol, I4(30)).Succeeded);
            Assert.True(frame.Update().Succeeded);

            ResolutionOutcome committed = s.Workspace.CommitTrans();
            Assert.True(committed.Succeeded, committed.Detail);
            Assert.Empty(s.Workspace.PeekDeferredCloseEdits(s.Cache));
            s.Close();

            using var verifyFile = new MemoryDatabaseFile(s.Snapshot(), D.PageSize);
            var verifyCache = new PageCache(verifyFile, verifyFile.Incarnation, D.PageSize, 64);
            TableDefSegmentView seg = TableDefSegmentView.Open(table.FirstPage, page =>
            {
                using PagePin pin = verifyCache.Pin(page).Pin!;
                return pin.Bytes.ToArray();
            }, D, 16, out _)!;
            TableDefinition reloaded = TableDefDecoder.Decode(seg, table.FirstPage, D, out _)!;
            Assert.Equal(3u, reloaded.RowCount);
        }
    }
}
