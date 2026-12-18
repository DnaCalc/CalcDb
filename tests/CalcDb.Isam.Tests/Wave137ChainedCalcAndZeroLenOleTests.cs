using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Tests.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using System.Security.Cryptography;

namespace CalcDb.Isam.Tests;

/// <summary>
/// Wave 137 Track 1 ISAM tests closing <c>evidence/r-q81-ready-gate/chained-calc-column-and-zero-len-ole-accdb</c>
/// (<c>0ed0144840.a1</c>, <c>BUG-HRV-094</c> + <c>BUG-HRV-097</c>):
/// <list type="bullet">
/// <item>2-deep and 3-deep chained calculated columns evaluate in topological order on <c>AddNew</c>, <c>Edit</c>,
/// and live <see cref="EditFrame.Read"/> before <c>Update</c>, including when downstream columns appear at lower
/// ordinals than their upstream dependencies.</item>
/// <item>Circular calculated-column dependencies stored on disk are detected at <see cref="MutationSemantics.Compile"/>
/// and refused with ACE 3883 (<see cref="MutationError.InvalidCalculatedExpression"/>) instead of infinite recursion.</item>
/// <item>Writing 0-length <c>VT_ARRAY|VT_UI1</c> to <c>BINARY(4)</c> and <c>LONGBINARY</c> on the DAO route stores
/// <c>Null</c> identically to ACE's kept <c>after-writes</c> page 52 (<c>0ed0144840.a1</c>).</item>
/// </list>
/// </summary>
public sealed class Wave137ChainedCalcAndZeroLenOleTests
{
    private const string EmptyAccdb = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string R81RecordRelPath = @"evidence\r-q81-ready-gate\chained-calc-column-and-zero-len-ole-accdb\r-q81-ready-gate.chained-calc-column-and-zero-len-ole-accdb.0ed0144840.a1.json";
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    private static byte[] ReadHandle(string relPath, string handleName)
    {
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(Path.Combine(ReplayFixture.Root(), relPath));
        HandleEvent ev = record.Capture!.Events.OfType<HandleEvent>()
            .First(e => e.Op == "read" && e.Handle == handleName && e.Bytes is { Length: > 0 });
        byte[] bytes = Convert.FromHexString(ev.Bytes!);
        Assert.Equal(ev.BytesSha256, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        return bytes;
    }

    private static ExpressionRuleBinder MakeBinder() => new(new ExpressionContext(
        7177,
        TextCompareMode.Database,
        DatabaseCollation.For(new TextSortOrder(1033, 0, 0)),
        ExpressionUse.Query));

    private static NativeVariant I4(int value) => new() { Vt = (ushort)VarType.I4, Int64 = (uint)value };

    private static unsafe NativeVariant Bstr(string text, List<OwnedVariant> cleanup)
    {
        OwnedVariant owned = OwnedVariant.FromText(text);
        cleanup.Add(owned);
        return *owned.Pointer;
    }

    private static unsafe NativeVariant ByteArray(byte[] bytes, List<OwnedVariant> cleanup)
    {
        nint psa = SafeArrays.Create(VarType.UI1, (0, bytes.Length));
        if (bytes.Length > 0)
        {
            bytes.CopyTo(new Span<byte>(SafeArrays.ElementPointer(psa, 0), bytes.Length));
        }
        OwnedVariant owned = OwnedVariant.TakeArray(psa, VarType.UI1);
        cleanup.Add(owned);
        return *owned.Pointer;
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
            CatalogSnapshot cat = CatalogBootstrap.Open(Cache, D, Math.Max(Pages, Cache.KnownExtentPages), out _, readProperties: false)!;
            return new SchemaWriter(Cache, D, cat, Pages, new TextSortOrder(1033, 0, 0));
        }

        public (TableDefinition Table, PropertyBlob? Props, TableEditContext Context, MutationSemantics Semantics) OpenTable(string name, IMutationRuleBinder binder)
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
            TableDefinition bound = ScalarCodecs.BindCalculatedResults(raw, props, D.Payload);
            MutationSemantics sem = MutationSemantics.Compile(name, bound, props, binder, D.IndexDescriptor);
            var footprints = new TableFootprints(Cache, D, bound, Pages);
            var probe = new StoredUniqueProbe(Cache, D, bound, Pages);
            var ctx = new TableEditContext(sem, probe, 7177, hasRelationships: false, footprints: footprints);
            return (bound, props, ctx, sem);
        }

        public void Close()
        {
            if (Workspace.NeedsCloseCommit(Cache))
            {
                Assert.Equal(MutationOpen.None, Workspace.PublishCloseCommit(Cache).Open);
            }
            Pages = Math.Max(File.PageCount, Cache.KnownExtentPages);
        }

        public void Dispose()
        {
            Workspace.Dispose();
            File.Dispose();
        }
    }

    /// <summary>
    /// Test-only binder used solely when authoring pre-existing on-disk ACCDB fixtures with out-of-order or cyclic
    /// stored expressions (bypassing admission-time forward-reference rejection so open-time topological sorting and
    /// cycle detection can be exercised directly against real stored pages).
    /// </summary>
    private sealed class PreExistingFixtureBinder(ExpressionRuleBinder inner) : IMutationRuleBinder
    {
        public IFieldDefault? BindDefault(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted) =>
            inner.BindDefault(table, column, text, out notAdmitted);

        public IMutationRule? BindFieldRule(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted) =>
            inner.BindFieldRule(table, column, text, out notAdmitted);

        public IMutationRule? BindTableRule(TableDefinition table, string text, out string? notAdmitted) =>
            inner.BindTableRule(table, text, out notAdmitted);

        public ICalculatedExpression? BindCalculated(TableDefinition table, ColumnDescriptor column, string expressionText, bool admissionOnly, out CalculatedBindStatus status, out string? detail) =>
            inner.BindCalculated(table, column, expressionText, admissionOnly: false, out status, out detail);

        public string? FindMissingCalculatedField(TableDefinition table, ColumnDescriptor column, string expressionText) =>
            inner.FindMissingCalculatedField(table, column, expressionText);
    }

    [Fact]
    public void Chained_calculated_columns_compute_topologically_and_recompute_live_and_on_update()
    {
        // Replays evidence/r-q81-ready-gate/chained-calc-column-and-zero-len-ole-accdb (0ed0144840.a1 calls 4..40)
        // at the ISAM layer: 3-deep chain Summary -> AllNames -> LastFirst, plus out-of-order on-disk declaration.
        byte[] empty = ArtifactStore.ForRepository(ReplayFixture.Root()).ReadAll(EmptyAccdb);
        using var session = new MemorySession(empty);
        ExpressionRuleBinder binder = MakeBinder();

        // Real admission binder refuses forward calculated references in draft CreateTable (NotModelled) so circular
        // graphs can never be admitted via TableDefs.Append without catalog validation.
        CreateTableRequest reverseRequest = new(
            "PeopleReverse",
            [
                new NewField("ID", NewFieldType.Long),
                new NewField("FirstName", NewFieldType.Text, Size: 30),
                new NewField("LastName", NewFieldType.Text, Size: 30),
                new NewField("Summary", NewFieldType.Memo, Expression: "'Summary: ' & [AllNames]"),
                new NewField("AllNames", NewFieldType.Memo, Expression: "[LastName] & ', ' & [FirstName] & '=' & [LastFirst]"),
                new NewField("LastFirst", NewFieldType.Text, Size: 100, Expression: "[LastName] & ', ' & [FirstName]"),
            ],
            SchemaRoute.Dao,
            RuleBinder: binder);
        SchemaOutcome refusedForward = session.Writer().CreateTable(
            session.Workspace,
            reverseRequest,
            dateCreateBits: 0x40E6A2B93C4A6224UL,
            dateUpdateBits: 0x40E6A2B93C4A6224UL);
        Assert.False(refusedForward.Succeeded);
        Assert.Null(refusedForward.Refused?.Error);
        Assert.Contains("NotModelled.ForwardCalculatedColumnReference", refusedForward.Refused?.NotWritten);

        // Simulate an already-stored ACCDB where Summary (ordinal 3) precedes AllNames (ordinal 4) and LastFirst (ordinal 5),
        // then open and mutate it using the real ExpressionRuleBinder.
        SchemaOutcome created = session.Writer().CreateTable(
            session.Workspace,
            reverseRequest with { RuleBinder = new PreExistingFixtureBinder(binder) },
            dateCreateBits: 0x40E6A2B93C4A6224UL,
            dateUpdateBits: 0x40E6A2B93C4A6224UL);
        Assert.True(created.Succeeded, $"{created.Refused} {created.Accepted}");
        session.Close();

        (TableDefinition table, _, TableEditContext ctx, MutationSemantics sem) = session.OpenTable("PeopleReverse", binder);
        using (sem)
        {
            ColumnDescriptor idCol = table.Columns[0];
            ColumnDescriptor firstCol = table.Columns[1];
            ColumnDescriptor lastCol = table.Columns[2];
            ColumnDescriptor summaryCol = table.Columns[3];
            ColumnDescriptor allNamesCol = table.Columns[4];
            ColumnDescriptor lastFirstCol = table.Columns[5];

            // Topological order must be LastFirst (5) -> AllNames (4) -> Summary (3).
            Assert.Equal([lastFirstCol.Ordinal, allNamesCol.Ordinal, summaryCol.Ordinal], sem.CalculatedEvaluationOrder);

            using var cursor = TableCursor.Open(session.Cache, D, table, session.Pages, 1, out _)!;
            var frame = new EditFrame(ctx, cursor, session.Workspace);
            var cleanup = new List<OwnedVariant>();
            try
            {
                // AddNew row 1: live Read during AddNew before Update must evaluate the full 3-deep chain.
                Assert.True(frame.AddNew().Succeeded);
                Assert.True(frame.Assign(idCol, I4(1)).Succeeded);
                Assert.True(frame.Assign(firstCol, Bstr("Ada", cleanup)).Succeeded);
                Assert.True(frame.Assign(lastCol, Bstr("Lovelace", cleanup)).Succeeded);
                Assert.Equal("Lovelace, Ada", frame.Read(lastFirstCol).Value.Text);
                Assert.Equal("Lovelace, Ada=Lovelace, Ada", frame.Read(allNamesCol).Value.Text);
                Assert.Equal("Summary: Lovelace, Ada=Lovelace, Ada", frame.Read(summaryCol).Value.Text);
                UpdateOutcome ins1 = frame.Update();
                Assert.True(ins1.Succeeded, $"{ins1.Error} {ins1.Detail}");

                // AddNew row 2: Alan Turing.
                Assert.True(frame.AddNew().Succeeded);
                Assert.True(frame.Assign(idCol, I4(2)).Succeeded);
                Assert.True(frame.Assign(firstCol, Bstr("Alan", cleanup)).Succeeded);
                Assert.True(frame.Assign(lastCol, Bstr("Turing", cleanup)).Succeeded);
                UpdateOutcome ins2 = frame.Update();
                Assert.True(ins2.Succeeded, $"{ins2.Error} {ins2.Detail}");
                session.Close();

                using var read1 = TableCursor.Open(session.Cache, D, table, session.Pages, 1, out _)!;
                Assert.Equal(MoveOutcome.Moved, read1.MoveFirst());
                Assert.Equal("Lovelace, Ada", read1.Read(lastFirstCol).Value.Text);
                Assert.Equal("Lovelace, Ada=Lovelace, Ada", read1.Read(allNamesCol).Value.Text);
                Assert.Equal("Summary: Lovelace, Ada=Lovelace, Ada", read1.Read(summaryCol).Value.Text);

                // Edit row 1: FirstName = 'Augusta' -> live Read + persisted Update cascade-recompute all 3 levels.
                var editFrame = new EditFrame(ctx, read1, session.Workspace);
                Assert.True(editFrame.Edit().Succeeded);
                Assert.True(editFrame.Assign(firstCol, Bstr("Augusta", cleanup)).Succeeded);
                Assert.Equal("Lovelace, Augusta", editFrame.Read(lastFirstCol).Value.Text);
                Assert.Equal("Lovelace, Augusta=Lovelace, Augusta", editFrame.Read(allNamesCol).Value.Text);
                Assert.Equal("Summary: Lovelace, Augusta=Lovelace, Augusta", editFrame.Read(summaryCol).Value.Text);
                UpdateOutcome upd1 = editFrame.Update();
                Assert.True(upd1.Succeeded, $"{upd1.Error} {upd1.Detail}");
                session.Close();

                using var read2 = TableCursor.Open(session.Cache, D, table, session.Pages, 1, out _)!;
                Assert.Equal(MoveOutcome.Moved, read2.MoveFirst());
                Assert.Equal("Lovelace, Augusta", read2.Read(lastFirstCol).Value.Text);
                Assert.Equal("Lovelace, Augusta=Lovelace, Augusta", read2.Read(allNamesCol).Value.Text);
                Assert.Equal("Summary: Lovelace, Augusta=Lovelace, Augusta", read2.Read(summaryCol).Value.Text);

                Assert.Equal(MoveOutcome.Moved, read2.MoveNext());
                Assert.Equal("Turing, Alan", read2.Read(lastFirstCol).Value.Text);
                Assert.Equal("Turing, Alan=Turing, Alan", read2.Read(allNamesCol).Value.Text);
                Assert.Equal("Summary: Turing, Alan=Turing, Alan", read2.Read(summaryCol).Value.Text);
            }
            finally
            {
                foreach (OwnedVariant o in cleanup)
                {
                    o.Dispose();
                }
            }
        }
    }

    [Fact]
    public void Circular_calculated_columns_on_disk_are_marked_InvalidExpression_and_refuse_3883()
    {
        // A table on disk with circular calculated columns (C1 -> [C2], C2 -> [C1], plus C3 -> [C1]) must never
        // recurse infinitely: MutationSemantics.Compile marks all cyclic/dependent columns InvalidExpression and
        // EditFrame.Update refuses with ACE 3883 (InvalidCalculatedExpression).
        byte[] empty = ArtifactStore.ForRepository(ReplayFixture.Root()).ReadAll(EmptyAccdb);
        using var session = new MemorySession(empty);
        ExpressionRuleBinder binder = MakeBinder();

        CreateTableRequest cycleRequest = new(
            "CycleTable",
            [
                new NewField("ID", NewFieldType.Long),
                new NewField("A", NewFieldType.Long),
                new NewField("C1", NewFieldType.Long, Expression: "[C2] + 1"),
                new NewField("C2", NewFieldType.Long, Expression: "[C1] + 1"),
                new NewField("C3", NewFieldType.Long, Expression: "[C1] + [A]"),
                new NewField("Good", NewFieldType.Long, Expression: "[A] * 2"),
            ],
            SchemaRoute.Dao,
            RuleBinder: binder);

        // Admission with real ExpressionRuleBinder refuses the circular draft table before writing any pages.
        SchemaOutcome refusedCycle = session.Writer().CreateTable(
            session.Workspace,
            cycleRequest,
            dateCreateBits: 0x40E6A2B93C4A6224UL,
            dateUpdateBits: 0x40E6A2B93C4A6224UL);
        Assert.False(refusedCycle.Succeeded);
        Assert.Null(refusedCycle.Refused?.Error);
        Assert.Contains("NotModelled.ForwardCalculatedColumnReference", refusedCycle.Refused?.NotWritten);

        // Simulate a pre-existing on-disk table with circular calculated columns and open with the real binder.
        SchemaOutcome created = session.Writer().CreateTable(
            session.Workspace,
            cycleRequest with { RuleBinder = new PreExistingFixtureBinder(binder) },
            dateCreateBits: 0x40E6A2B93C4A6224UL,
            dateUpdateBits: 0x40E6A2B93C4A6224UL);
        Assert.True(created.Succeeded, $"{created.Refused} {created.Accepted}");
        session.Close();

        (TableDefinition table, _, TableEditContext ctx, MutationSemantics sem) = session.OpenTable("CycleTable", binder);
        using (sem)
        {
            Assert.Equal(CalculatedBindStatus.Admitted, sem.Columns.Single(c => c.Column.Name == "Good").CalculatedStatus);
            Assert.Equal(CalculatedBindStatus.InvalidExpression, sem.Columns.Single(c => c.Column.Name == "C1").CalculatedStatus);
            Assert.Equal(CalculatedBindStatus.InvalidExpression, sem.Columns.Single(c => c.Column.Name == "C2").CalculatedStatus);
            Assert.Equal(CalculatedBindStatus.InvalidExpression, sem.Columns.Single(c => c.Column.Name == "C3").CalculatedStatus);
            Assert.Null(sem.Columns.Single(c => c.Column.Name == "C1").Calculated);
            Assert.Null(sem.Columns.Single(c => c.Column.Name == "C2").Calculated);
            Assert.Null(sem.Columns.Single(c => c.Column.Name == "C3").Calculated);

            using var cursor = TableCursor.Open(session.Cache, D, table, session.Pages, 1, out _)!;
            var frame = new EditFrame(ctx, cursor, session.Workspace);
            Assert.True(frame.AddNew().Succeeded);
            Assert.True(frame.Assign(table.Columns[0], I4(1)).Succeeded);
            Assert.True(frame.Assign(table.Columns[1], I4(10)).Succeeded);

            // Live Read of Good works; cyclic C1 falls back cleanly without recursing.
            Assert.Equal(20L, frame.Read(table.Columns[5]).Value.Integer);
            Assert.Equal(NativeKind.Null, frame.Read(table.Columns[2]).Value.Kind);

            UpdateOutcome upd = frame.Update();
            Assert.False(upd.Succeeded);
            Assert.Equal(MutationError.InvalidCalculatedExpression, upd.Error?.Number);
        }
    }

    [Fact]
    public void Upstream_broken_or_failing_calculated_column_propagates_to_downstream_chained_columns()
    {
        byte[] empty = ArtifactStore.ForRepository(ReplayFixture.Root()).ReadAll(EmptyAccdb);
        ExpressionRuleBinder binder = MakeBinder();

        // 1. Dropping FirstName breaks LastFirst -> propagates InvalidExpression to AllNames and Summary.
        using (var session = new MemorySession(empty))
        {
            SchemaOutcome created = session.Writer().CreateTable(
                session.Workspace,
                new CreateTableRequest(
                    "People",
                    [
                        new NewField("ID", NewFieldType.Long),
                        new NewField("FirstName", NewFieldType.Text, Size: 30),
                        new NewField("LastName", NewFieldType.Text, Size: 30),
                        new NewField("LastFirst", NewFieldType.Text, Size: 100, Expression: "[LastName] & ', ' & [FirstName]"),
                        new NewField("AllNames", NewFieldType.Memo, Expression: "[LastName] & '=' & [LastFirst]"),
                        new NewField("Summary", NewFieldType.Memo, Expression: "'Summary: ' & [AllNames]"),
                    ],
                    SchemaRoute.Dao,
                    RuleBinder: binder),
                dateCreateBits: 0x40E6A2B93C4A6224UL,
                dateUpdateBits: 0x40E6A2B93C4A6224UL);
            Assert.True(created.Succeeded, $"{created.Refused} {created.Accepted}");
            session.Close();

            SchemaOutcome dropped = session.Writer().AlterDropColumn(
                session.Workspace,
                new AlterDropColumnRequest("People", "FirstName", SchemaRoute.Sql),
                dateUpdateBits: 0x40E6A2B93C4A6224UL);
            Assert.True(dropped.Succeeded, $"{dropped.Refused} {dropped.Accepted}");
            session.Close();

            (TableDefinition table, _, _, MutationSemantics sem) = session.OpenTable("People", binder);
            using (sem)
            {
                Assert.Equal(CalculatedBindStatus.InvalidExpression, sem.Columns.Single(c => c.Column.Name == "LastFirst").CalculatedStatus);
                Assert.Equal(CalculatedBindStatus.InvalidExpression, sem.Columns.Single(c => c.Column.Name == "AllNames").CalculatedStatus);
                Assert.Equal(CalculatedBindStatus.InvalidExpression, sem.Columns.Single(c => c.Column.Name == "Summary").CalculatedStatus);
                Assert.Null(sem.Columns.Single(c => c.Column.Name == "AllNames").Calculated);
                Assert.Null(sem.Columns.Single(c => c.Column.Name == "Summary").Calculated);
                Assert.NotNull(table);
            }
        }

        // 2. Live EditFrame.Read must not fabricate a downstream chained value with Null when an upstream Memo fails Div0.
        using (var liveSession = new MemorySession(empty))
        {
            SchemaOutcome created = liveSession.Writer().CreateTable(
                liveSession.Workspace,
                new CreateTableRequest(
                    "LiveFail",
                    [
                        new NewField("ID", NewFieldType.Long),
                        new NewField("A", NewFieldType.Long),
                        new NewField("UpstreamMemo", NewFieldType.Memo, Expression: "[A] / 0"),
                        new NewField("DownstreamText", NewFieldType.Text, Size: 50, Expression: "'prefix:' & [UpstreamMemo]"),
                    ],
                    SchemaRoute.Dao,
                    RuleBinder: binder),
                dateCreateBits: 0x40E6A2B93C4A6224UL,
                dateUpdateBits: 0x40E6A2B93C4A6224UL);
            Assert.True(created.Succeeded, $"{created.Refused} {created.Accepted}");
            liveSession.Close();

            (TableDefinition table, _, TableEditContext ctx, MutationSemantics sem) = liveSession.OpenTable("LiveFail", binder);
            using (sem)
            using (var cursor = TableCursor.Open(liveSession.Cache, D, table, liveSession.Pages, 1, out _)!)
            {
                var frame = new EditFrame(ctx, cursor, liveSession.Workspace);
                Assert.True(frame.AddNew().Succeeded);
                Assert.True(frame.Assign(table.Columns[0], I4(1)).Succeeded);
                Assert.True(frame.Assign(table.Columns[1], I4(5)).Succeeded);
                // Must NOT fabricate "prefix:" from a Null placeholder for UpstreamMemo.
                Assert.Equal(NativeKind.Null, frame.Read(table.Columns[3]).Value.Kind);
            }
        }
    }

    [Fact]
    public void R_q81_kept_image_reads_chained_people_and_zero_len_bins_and_isam_writes_match_ace_null_layout()
    {
        // 1. Read ACE's kept after-writes database from evidence/r-q81-ready-gate/chained-calc-column-and-zero-len-ole-accdb
        // (0ed0144840.a1 handle p0) directly through ISAM and verify both People and Bins rows.
        byte[] aceImage = ReadHandle(R81RecordRelPath, "p0");
        ExpressionRuleBinder binder = MakeBinder();

        using (var aceSession = new MemorySession(aceImage))
        {
            (TableDefinition peopleTable, _, _, MutationSemantics peopleSem) = aceSession.OpenTable("People", binder);
            using (peopleSem)
            using (var cur = TableCursor.Open(aceSession.Cache, D, peopleTable, aceSession.Pages, 1, out _)!)
            {
                Assert.Equal(MoveOutcome.Moved, cur.MoveFirst());
                Assert.Equal(1L, cur.Read(peopleTable.Columns[0]).Value.Integer);
                Assert.Equal("Augusta", cur.Read(peopleTable.Columns[1]).Value.Text);
                Assert.Equal("Lovelace", cur.Read(peopleTable.Columns[2]).Value.Text);
                Assert.Equal("Lovelace, Augusta", cur.Read(peopleTable.Columns[3]).Value.Text);
                Assert.Equal("Lovelace, Augusta=Lovelace, Augusta", cur.Read(peopleTable.Columns[4]).Value.Text);
                Assert.Equal("Summary: Lovelace, Augusta=Lovelace, Augusta", cur.Read(peopleTable.Columns[5]).Value.Text);

                Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
                Assert.Equal(2L, cur.Read(peopleTable.Columns[0]).Value.Integer);
                Assert.Equal("Turing, Alan", cur.Read(peopleTable.Columns[3]).Value.Text);
                Assert.Equal("Turing, Alan=Turing, Alan", cur.Read(peopleTable.Columns[4]).Value.Text);
                Assert.Equal("Summary: Turing, Alan=Turing, Alan", cur.Read(peopleTable.Columns[5]).Value.Text);
            }

            (TableDefinition binsTable, _, _, MutationSemantics binsSem) = aceSession.OpenTable("Bins", binder);
            using (binsSem)
            using (var cur = TableCursor.Open(aceSession.Cache, D, binsTable, aceSession.Pages, 1, out _)!)
            {
                Assert.Equal(MoveOutcome.Moved, cur.MoveFirst());
                Assert.Equal(1L, cur.Read(binsTable.Columns[0]).Value.Integer);
                Assert.Equal(NativeKind.Null, cur.Read(binsTable.Columns[1]).Value.Kind);
                Assert.Equal(NativeKind.Null, cur.Read(binsTable.Columns[2]).Value.Kind);

                Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
                Assert.Equal(2L, cur.Read(binsTable.Columns[0]).Value.Integer);
                Assert.Equal(NativeKind.Null, cur.Read(binsTable.Columns[1]).Value.Kind);
                Assert.Equal(NativeKind.Null, cur.Read(binsTable.Columns[2]).Value.Kind);

                Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
                Assert.Equal(3L, cur.Read(binsTable.Columns[0]).Value.Integer);
                Assert.Equal([0x01, 0x02, 0x03, 0x00], cur.Read(binsTable.Columns[1]).Value.Bytes);
                Assert.Equal([0x0A, 0x14, 0x1E], cur.Read(binsTable.Columns[2]).Value.Bytes);
            }
        }

        // 2. Write the exact same 3 Bins rows via ISAM EditFrame (DAO route: allowEmptyLongBinary = false) and verify
        // row 2 (0-length VT_ARRAY|VT_UI1) stores Null identically to row 1 and ACE's page 52.
        byte[] empty = ArtifactStore.ForRepository(ReplayFixture.Root()).ReadAll(EmptyAccdb);
        using var writeSession = new MemorySession(empty);
        SchemaOutcome binsCreated = writeSession.Writer().CreateTable(
            writeSession.Workspace,
            new CreateTableRequest(
                "Bins",
                [
                    new NewField("ID", NewFieldType.Long),
                    new NewField("BinCol", NewFieldType.Binary, Size: 4),
                    new NewField("OleCol", NewFieldType.Ole),
                ],
                SchemaRoute.Sql,
                Indexes: [new NewIndex("PK_Bins", ["ID"], PrimaryKey: true)]),
            dateCreateBits: 0x40E6A2B93C4A6224UL,
            dateUpdateBits: 0x40E6A2B93C4A6224UL);
        Assert.True(binsCreated.Succeeded, $"{binsCreated.Refused} {binsCreated.Accepted}");
        writeSession.Close();

        (TableDefinition wBins, _, TableEditContext wCtx, MutationSemantics wSem) = writeSession.OpenTable("Bins", binder);
        using (wSem)
        using (var cursor = TableCursor.Open(writeSession.Cache, D, wBins, writeSession.Pages, 1, out _)!)
        {
            var frame = new EditFrame(wCtx, cursor, writeSession.Workspace);
            var cleanup = new List<OwnedVariant>();
            try
            {
                var vtNull = new NativeVariant { Vt = (ushort)VarType.Null };
                Assert.True(frame.AddNew().Succeeded);
                Assert.True(frame.Assign(wBins.Columns[0], I4(1), allowEmptyBstrBinaryNull: true, allowDaoConversions: true).Succeeded);
                Assert.True(frame.Assign(wBins.Columns[1], vtNull, allowEmptyBstrBinaryNull: true, allowDaoConversions: true).Succeeded);
                Assert.True(frame.Assign(wBins.Columns[2], vtNull, allowEmptyBstrBinaryNull: true, allowDaoConversions: true).Succeeded);
                Assert.True(frame.Update().Succeeded);

                Assert.True(frame.AddNew().Succeeded);
                Assert.True(frame.Assign(wBins.Columns[0], I4(2), allowEmptyBstrBinaryNull: true, allowDaoConversions: true).Succeeded);
                Assert.True(frame.Assign(wBins.Columns[1], ByteArray([], cleanup), allowEmptyBstrBinaryNull: true, allowDaoConversions: true).Succeeded);
                Assert.True(frame.Assign(wBins.Columns[2], ByteArray([], cleanup), allowEmptyBstrBinaryNull: true, allowDaoConversions: true).Succeeded);
                Assert.True(frame.Update().Succeeded);

                Assert.True(frame.AddNew().Succeeded);
                Assert.True(frame.Assign(wBins.Columns[0], I4(3), allowEmptyBstrBinaryNull: true, allowDaoConversions: true).Succeeded);
                Assert.True(frame.Assign(wBins.Columns[1], ByteArray([0x01, 0x02, 0x03], cleanup), allowEmptyBstrBinaryNull: true, allowDaoConversions: true).Succeeded);
                Assert.True(frame.Assign(wBins.Columns[2], ByteArray([0x0A, 0x14, 0x1E], cleanup), allowEmptyBstrBinaryNull: true, allowDaoConversions: true).Succeeded);
                Assert.True(frame.Update().Succeeded);
            }
            finally
            {
                foreach (OwnedVariant owned in cleanup)
                {
                    owned.Dispose();
                }
            }
            writeSession.Close();

            using var verify = TableCursor.Open(writeSession.Cache, D, wBins, writeSession.Pages, 1, out _)!;
            Assert.Equal(MoveOutcome.Moved, verify.MoveFirst());
            Assert.Equal(NativeKind.Null, verify.Read(wBins.Columns[1]).Value.Kind);
            Assert.Equal(NativeKind.Null, verify.Read(wBins.Columns[2]).Value.Kind);

            Assert.Equal(MoveOutcome.Moved, verify.MoveNext());
            Assert.Equal(2L, verify.Read(wBins.Columns[0]).Value.Integer);
            Assert.Equal(NativeKind.Null, verify.Read(wBins.Columns[1]).Value.Kind);
            Assert.Equal(NativeKind.Null, verify.Read(wBins.Columns[2]).Value.Kind);

            Assert.Equal(MoveOutcome.Moved, verify.MoveNext());
            Assert.Equal(3L, verify.Read(wBins.Columns[0]).Value.Integer);
            Assert.Equal([0x01, 0x02, 0x03, 0x00], verify.Read(wBins.Columns[1]).Value.Bytes);
            Assert.Equal([0x0A, 0x14, 0x1E], verify.Read(wBins.Columns[2]).Value.Bytes);
        }
    }
}
