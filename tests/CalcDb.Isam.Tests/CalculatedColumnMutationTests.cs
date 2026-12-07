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

namespace CalcDb.Isam.Tests;

/// <summary>
/// Phase 1 ISAM mutation tests for:
/// <list type="bullet">
/// <item><c>r-q59</c> / <c>calc-types</c> / <c>calc-recompute</c> / <c>calc-magnitudes</c>: calculated-column insert,
/// recompute on Edit, 3164 direct assign refusal, 3883 dangling expression refusal, runtime evaluation error refusal.</item>
/// <item><c>r-def-cursor-dao/prov-inconsistent-referential-integrity</c>: 3058 <c>NullInIndex</c> beats 3201 <c>RelatedRecordRequired</c>.</item>
/// <item><c>r-q-fmt-sort/wide-accdb</c>: 3047 <c>RecordTooLarge</c> when an ordinary row exceeds 4,060 bytes.</item>
/// </list>
/// </summary>
public sealed class CalculatedColumnMutationTests
{
    private const string EmptyAccdb = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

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

    [Fact]
    public void Calculated_columns_insert_recompute_refuse_3164_and_persist_r_q59_values()
    {
        byte[] empty = ArtifactStore.ForRepository(ReplayFixture.Root()).ReadAll(EmptyAccdb);
        using var session = new MemorySession(empty);
        ExpressionRuleBinder binder = MakeBinder();

        SchemaOutcome created = session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest(
                "CD",
                [
                    new NewField("ID", NewFieldType.Long),
                    new NewField("A", NewFieldType.Long),
                    new NewField("B", NewFieldType.Text, Size: 20),
                    new NewField("C", NewFieldType.Text, Size: 40, Expression: "[B] & '-' & [A]"),
                    new NewField("D", NewFieldType.Long, Expression: "[A] * 1000"),
                    new NewField("E", NewFieldType.Decimal, Expression: "[A] * 100000000000000"),
                ],
                SchemaRoute.Dao,
                RuleBinder: binder),
            dateCreateBits: 0x40E6A2B93C4A6224UL,
            dateUpdateBits: 0x40E6A2B93C4A6224UL);
        Assert.True(created.Succeeded, $"{created.Refused} {created.Accepted}");
        session.Close();

        (TableDefinition table, _, TableEditContext ctx, MutationSemantics sem) = session.OpenTable("CD", binder);
        using (sem)
        using (var cursor = TableCursor.Open(session.Cache, D, table, session.Pages, 1, out _))
        {
            Assert.NotNull(cursor);
            var frame = new EditFrame(ctx, cursor!, session.Workspace);
            var cleanup = new List<OwnedVariant>();
            try
            {
                // 1. AddNew + direct put on calculated column fails 3164 DAO.Field and keeps EditMode.
                Assert.True(frame.AddNew().Succeeded);
                ColumnDescriptor idCol = table.Columns[0];
                ColumnDescriptor aCol = table.Columns[1];
                ColumnDescriptor bCol = table.Columns[2];
                ColumnDescriptor cCol = table.Columns[3];
                ColumnDescriptor dCol = table.Columns[4];
                ColumnDescriptor eCol = table.Columns[5];

                EditOutcome putCalc = frame.Assign(cCol, Bstr("manual", cleanup));
                Assert.False(putCalc.Succeeded);
                Assert.Equal(MutationError.ReadOnlyCalculatedField, putCalc.Error?.Number);
                Assert.Equal(MutationErrorSource.Field, putCalc.Error?.Source);
                Assert.Equal(EditMode.AddNew, frame.Mode);

                Assert.True(frame.Assign(idCol, I4(1)).Succeeded);
                Assert.True(frame.Assign(aCol, I4(5)).Succeeded);
                Assert.True(frame.Assign(bCol, Bstr("x", cleanup)).Succeeded);
                UpdateOutcome ins1 = frame.Update();
                Assert.True(ins1.Succeeded, $"{ins1.Error} {ins1.Detail}");

                // Row 2 with Null A and Null B -> C="-", D=Null, E=Null.
                Assert.True(frame.AddNew().Succeeded);
                Assert.True(frame.Assign(idCol, I4(2)).Succeeded);
                UpdateOutcome ins2 = frame.Update();
                Assert.True(ins2.Succeeded, $"{ins2.Error} {ins2.Detail}");

                session.Close();

                using var read1 = TableCursor.Open(session.Cache, D, table, session.Pages, 1, out _)!;
                Assert.Equal(MoveOutcome.Moved, read1.MoveFirst());
                Assert.Equal("x-5", read1.Read(cCol).Value.Text);
                Assert.Equal(5000L, read1.Read(dCol).Value.Integer);
                Assert.Equal(new NativeDecimal(false, 500_000_000_000_000, 0), read1.Read(eCol).Value.Decimal);

                Assert.Equal(MoveOutcome.Moved, read1.MoveNext());
                Assert.Equal("-", read1.Read(cCol).Value.Text);
                Assert.Equal(NativeKind.Null, read1.Read(dCol).Value.Kind);
                Assert.Equal(NativeKind.Null, read1.Read(eCol).Value.Kind);

                // Edit row 1: A = 6 -> recomputes C="x-6", D=6000, E=600000000000000.
                Assert.Equal(MoveOutcome.Moved, read1.MoveFirst());
                var editFrame = new EditFrame(ctx, read1, session.Workspace);
                Assert.True(editFrame.Edit().Succeeded);
                Assert.True(editFrame.Assign(aCol, I4(6)).Succeeded);
                UpdateOutcome upd1 = editFrame.Update();
                Assert.True(upd1.Succeeded, $"{upd1.Error} {upd1.Detail}");

                // Assigning A = 3_000_000 overflows [A] * 1000 (Long) -> writes ACE 39-byte inline error 6 (Overflow)
                // per evidence/r-q61-ready-gate/calc-excl-and-eval-errors-accdb (2cc45b2b5b.a1, calc-eval.accdb pages 47-48).
                Assert.Equal(MoveOutcome.Moved, read1.MoveFirst());
                var ovfFrame = new EditFrame(ctx, read1, session.Workspace);
                Assert.True(ovfFrame.Edit().Succeeded);
                Assert.True(ovfFrame.Assign(aCol, I4(3_000_000)).Succeeded);
                UpdateOutcome ovf = ovfFrame.Update();
                Assert.True(ovf.Succeeded, $"{ovf.Error} {ovf.Detail}");

                session.Close();
                using var read2 = TableCursor.Open(session.Cache, D, table, session.Pages, 1, out _)!;
                Assert.Equal(MoveOutcome.Moved, read2.MoveFirst());
                Assert.Equal("x-3000000", read2.Read(cCol).Value.Text);
                FieldResult dErr = read2.Read(dCol);
                Assert.Null(dErr.Failure);
                Assert.Equal(NativeKind.CalculatedError, dErr.Value.Kind);
                Assert.Equal(6L, dErr.Value.Integer);
                Assert.Equal(new NativeDecimal(false, UInt128.Parse("300000000000000000000"), 0), read2.Read(eCol).Value.Decimal);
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
    public void Calculated_Memo_and_all_scalar_types_round_trip()
    {
        byte[] empty = ArtifactStore.ForRepository(ReplayFixture.Root()).ReadAll(EmptyAccdb);
        using var session = new MemorySession(empty);
        ExpressionRuleBinder binder = MakeBinder();

        SchemaOutcome created = session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest(
                "CTAll",
                [
                    new NewField("ID", NewFieldType.Long),
                    new NewField("A", NewFieldType.Long),
                    new NewField("CBool", NewFieldType.YesNo, Expression: "[A] > 3"),
                    new NewField("CByte", NewFieldType.Byte, Expression: "[A]"),
                    new NewField("CSgl", NewFieldType.Single, Expression: "[A] / 2"),
                    new NewField("CDbl", NewFieldType.Double, Expression: "[A] / 3"),
                    new NewField("CCur", NewFieldType.Currency, Expression: "[A] * 1.5"),
                    new NewField("CDate", NewFieldType.DateTime, Expression: "DateSerial(2000, 1, [A])"),
                    new NewField("CDec", NewFieldType.Decimal, Expression: "[A] / 3"),
                    new NewField("CMemo", NewFieldType.Memo, Expression: "String(300, 'm')"),
                ],
                SchemaRoute.Dao,
                RuleBinder: binder),
            dateCreateBits: 0x40E6A2B93C4A6224UL,
            dateUpdateBits: 0x40E6A2B93C4A6224UL);
        Assert.True(created.Succeeded, $"{created.Refused} {created.Accepted}");
        session.Close();

        (TableDefinition table, _, TableEditContext ctx, MutationSemantics sem) = session.OpenTable("CTAll", binder);
        using (sem)
        using (var cursor = TableCursor.Open(session.Cache, D, table, session.Pages, 1, out _))
        {
            var frame = new EditFrame(ctx, cursor!, session.Workspace);
            Assert.True(frame.AddNew().Succeeded);
            Assert.True(frame.Assign(table.Columns[0], I4(1)).Succeeded);
            Assert.True(frame.Assign(table.Columns[1], I4(5)).Succeeded);
            UpdateOutcome ins = frame.Update();
            Assert.True(ins.Succeeded, $"{ins.Error} {ins.Detail}");
            session.Close();

            using var read = TableCursor.Open(session.Cache, D, table, session.Pages, 1, out _)!;
            Assert.Equal(MoveOutcome.Moved, read.MoveFirst());
            FieldResult cBool = read.Read(table.Columns[2]);
            Assert.True(cBool.Failure is null && cBool.Value.Kind == NativeKind.Boolean, $"CBool failure={cBool.Failure}, kind={cBool.Value.Kind}");
            Assert.True(cBool.Value.Boolean);
            Assert.Equal(5L, read.Read(table.Columns[3]).Value.Integer);
            Assert.Equal(2.5f, BitConverter.UInt32BitsToSingle((uint)read.Read(table.Columns[4]).Value.Bits));
            Assert.Equal(5.0 / 3.0, BitConverter.UInt64BitsToDouble(read.Read(table.Columns[5]).Value.Bits), 12);
            Assert.Equal(75_000L, read.Read(table.Columns[6]).Value.Integer); // Currency scaled x10000
            Assert.Equal(new DateTime(2000, 1, 5).ToOADate(), BitConverter.UInt64BitsToDouble(read.Read(table.Columns[7]).Value.Bits), 12);
            NativeDecimal dec = read.Read(table.Columns[8]).Value.Decimal;
            Assert.Equal((byte)14, dec.Scale);
            Assert.Equal(new string('m', 300), read.Read(table.Columns[9]).Value.Text);
        }
    }

    [Fact]
    public void Wide_ordinary_row_exceeding_4060_bytes_fails_3047_RecordTooLarge()
    {
        // evidence/r-q-fmt-sort/wide-accdb (calls 139, 155, 171): WT8 with ID LONG + 8 x TEXT(255) fails 3047.
        byte[] empty = ArtifactStore.ForRepository(ReplayFixture.Root()).ReadAll(EmptyAccdb);
        using var session = new MemorySession(empty);
        List<NewField> fields = [new("ID", NewFieldType.Long)];
        for (int i = 1; i <= 8; i++)
        {
            fields.Add(new($"T{i}", NewFieldType.Text, Size: 255));
        }
        SchemaOutcome created = session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest("WT8", fields, SchemaRoute.Sql, Indexes: [new NewIndex("PK_WT8", ["ID"], PrimaryKey: true)]),
            dateCreateBits: 0x40E6A2B93C4A6224UL,
            dateUpdateBits: 0x40E6A2B93C4A6224UL);
        Assert.True(created.Succeeded, $"{created.Refused} {created.Accepted}");
        session.Close();

        (TableDefinition table, _, TableEditContext ctx, MutationSemantics sem) = session.OpenTable("WT8", MakeBinder());
        using (sem)
        using (var cursor = TableCursor.Open(session.Cache, D, table, session.Pages, 1, out _))
        {
            var frame = new EditFrame(ctx, cursor!, session.Workspace) { ConflictSource = MutationErrorSource.Database };
            Assert.True(frame.AddNew().Succeeded);
            Assert.True(frame.Assign(table.Columns[0], I4(1)).Succeeded);
            var cleanup = new List<OwnedVariant>();
            try
            {
                string s255 = new('x', 255);
                for (int i = 1; i <= 8; i++)
                {
                    Assert.True(frame.Assign(table.Columns[i], Bstr(s255, cleanup)).Succeeded);
                }
                UpdateOutcome ins = frame.Update();
                Assert.False(ins.Succeeded);
                Assert.True(ins.Error is not null, $"Open={ins.Open}, Detail={ins.Detail}");
                Assert.Equal(MutationError.RecordTooLarge, ins.Error?.Number);
                Assert.Equal(MutationErrorSource.Database, ins.Error?.Source);
                Assert.Equal("Record is too large.", ins.Error?.Describe());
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
    public void Null_in_nullable_FK_with_DisallowNull_index_reports_3058_over_3201()
    {
        // evidence/r-def-cursor-dao/prov-inconsistent-referential-integrity (call 29):
        // Null in a nullable FK column with an IgnoreNulls=False (DisallowNull) index and no Null parent fails 3058, not 3201.
        byte[] empty = ArtifactStore.ForRepository(ReplayFixture.Root()).ReadAll(EmptyAccdb);
        using var session = new MemorySession(empty);
        SchemaOutcome parentCreated = session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest("P", [new NewField("ID", NewFieldType.Long)], SchemaRoute.Sql,
                Indexes: [new NewIndex("PK_P", ["ID"], PrimaryKey: true)]),
            dateCreateBits: 0x40E6A2B93C4A6224UL,
            dateUpdateBits: 0x40E6A2B93C4A6224UL);
        Assert.True(parentCreated.Succeeded);
        session.Close();

        SchemaOutcome childCreated = session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest("C", [new NewField("ID", NewFieldType.Long), new NewField("PID", NewFieldType.Long)], SchemaRoute.Sql,
                Indexes: [new NewIndex("PK_C", ["ID"], PrimaryKey: true)]),
            dateCreateBits: 0x40E6A2B93C4A6224UL,
            dateUpdateBits: 0x40E6A2B93C4A6224UL);
        Assert.True(childCreated.Succeeded);
        session.Close();

        // Add DisallowNull non-unique index on PID matching r-def-cursor-dao/prov-inconsistent-referential-integrity.
        SchemaOutcome ixCreated = session.Writer().CreateIndex(
            session.Workspace,
            new CreateIndexRequest("C", new NewIndex("IX_PID_NoNull", ["PID"], PrimaryKey: false, Unique: false, DisallowNull: true), SchemaRoute.Sql),
            dateUpdateBits: 0x40E6A2B93C4A6224UL);
        Assert.True(ixCreated.Succeeded, $"{ixCreated.Refused} {ixCreated.Accepted}");
        session.Close();

        (TableDefinition cTable, _, TableEditContext _, MutationSemantics sem) = session.OpenTable("C", MakeBinder());
        using (sem)
        {
            var footprints = new TableFootprints(session.Cache, D, cTable, session.Pages);
            var probe = new StoredUniqueProbe(session.Cache, D, cTable, session.Pages);
            var relCtx = new CatalogRelationshipContext(
                session.Cache,
                D,
                [new Relationship("FK_C_P", "P", "C", 0, [new RelationshipColumn("ID", "PID", 0)])],
                session.Pages,
                _ => null);
            IRelationshipProbe? rels = relCtx.ForTable("C", cTable);
            Assert.NotNull(rels);
            var ctx = new TableEditContext(sem, probe, 7177, hasRelationships: true, footprints: footprints, relationships: rels);

            using var cursor = TableCursor.Open(session.Cache, D, cTable, session.Pages, 1, out _)!;
            var frame = new EditFrame(ctx, cursor, session.Workspace);
            Assert.True(frame.AddNew().Succeeded);
            Assert.True(frame.Assign(cTable.Columns[0], I4(1)).Succeeded);
            UpdateOutcome refused = frame.Update();
            Assert.False(refused.Succeeded);
            Assert.Equal(MutationError.NullInIndex, refused.Error?.Number);
        }
    }

    [Fact]
    public void Calculated_runtime_eval_errors_6_11_13_write_exact_inline_structs_and_round_trip()
    {
        // evidence/r-q61-ready-gate/calc-excl-and-eval-errors-accdb (2cc45b2b5b.a1) calc-eval.accdb pages 47-48:
        // INSERT with Overflow (6), Div0 (11), TypeMismatch (13) succeeds and writes exact 39-byte inline structs.
        byte[] empty = ArtifactStore.ForRepository(ReplayFixture.Root()).ReadAll(EmptyAccdb);
        using var session = new MemorySession(empty);
        ExpressionRuleBinder binder = MakeBinder();

        SchemaOutcome created = session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest(
                "CTErr",
                [
                    new NewField("ID", NewFieldType.Long),
                    new NewField("A", NewFieldType.Long),
                    new NewField("B", NewFieldType.Text, Size: 20),
                    new NewField("COvf", NewFieldType.Long, Expression: "[A] * 1000"),
                    new NewField("CDiv", NewFieldType.Double, Expression: "100 / [A]"),
                    new NewField("CType", NewFieldType.Long, Expression: "[B] * 2"),
                ],
                SchemaRoute.Dao,
                RuleBinder: binder),
            dateCreateBits: 0x40E6A2B93C4A6224UL,
            dateUpdateBits: 0x40E6A2B93C4A6224UL);
        Assert.True(created.Succeeded, $"{created.Refused} {created.Accepted}");
        session.Close();

        (TableDefinition table, _, TableEditContext ctx, MutationSemantics sem) = session.OpenTable("CTErr", binder);
        using (sem)
        using (var cursor = TableCursor.Open(session.Cache, D, table, session.Pages, 1, out _))
        {
            var cleanup = new List<OwnedVariant>();
            try
            {
                var frame = new EditFrame(ctx, cursor!, session.Workspace);

                // Row 1: Overflow (A = 3_000_000 -> [A] * 1000 = error 6), B = "12" (valid -> 24), CDiv = 100 / 3_000_000.
                Assert.True(frame.AddNew().Succeeded);
                Assert.True(frame.Assign(table.Columns[0], I4(1)).Succeeded);
                Assert.True(frame.Assign(table.Columns[1], I4(3_000_000)).Succeeded);
                Assert.True(frame.Assign(table.Columns[2], Bstr("12", cleanup)).Succeeded);
                UpdateOutcome r1 = frame.Update();
                Assert.True(r1.Succeeded, $"{r1.Error} {r1.Open} {r1.Detail}");

                // Row 2: Div0 (A = 0 -> 100 / 0 = error 11) + TypeMismatch (B = "not-a-num" -> "not-a-num" * 2 = error 13).
                Assert.True(frame.AddNew().Succeeded);
                Assert.True(frame.Assign(table.Columns[0], I4(2)).Succeeded);
                Assert.True(frame.Assign(table.Columns[1], I4(0)).Succeeded);
                Assert.True(frame.Assign(table.Columns[2], Bstr("not-a-num", cleanup)).Succeeded);
                UpdateOutcome r2 = frame.Update();
                Assert.True(r2.Succeeded, $"{r2.Error} {r2.Open} {r2.Detail}");

                session.Close();

                using var read = TableCursor.Open(session.Cache, D, table, session.Pages, 1, out _)!;
                Assert.Equal(MoveOutcome.Moved, read.MoveFirst());
                FieldResult r1Ovf = read.Read(table.Columns[3]);
                Assert.Equal(NativeKind.CalculatedError, r1Ovf.Value.Kind);
                Assert.Equal(6L, r1Ovf.Value.Integer);
                Assert.Equal(24L, read.Read(table.Columns[5]).Value.Integer);

                Assert.Equal(MoveOutcome.Moved, read.MoveNext());
                FieldResult r2Div = read.Read(table.Columns[4]);
                Assert.Equal(NativeKind.CalculatedError, r2Div.Value.Kind);
                Assert.Equal(11L, r2Div.Value.Integer);
                FieldResult r2Type = read.Read(table.Columns[5]);
                Assert.Equal(NativeKind.CalculatedError, r2Type.Value.Kind);
                Assert.Equal(13L, r2Type.Value.Integer);

                // Verify the exact 39-byte inline structs appear on disk bytes after Commit.
                byte[] disk = session.File.Snapshot();
                Assert.True(ContainsSequence(disk, ScalarCodecs.EncodeCalculatedError(6, D.Payload)));
                Assert.True(ContainsSequence(disk, ScalarCodecs.EncodeCalculatedError(11, D.Payload)));
                Assert.True(ContainsSequence(disk, ScalarCodecs.EncodeCalculatedError(13, D.Payload)));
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
    public void Empty_calculated_text_and_memo_payload_decodes_as_null()
    {
        // BUG-HRV-052: 0-byte inner payload inside a 23-byte calculated Text/Memo blob represents Null (VT_NULL)
        // per evidence/r-fmt-1/read-accdb-calculated and lab-hrv-b15 (ucanaccess-alterTable.accdb eee), while
        // encoding non-null "" into calculated Text/Memo stays refused (NotModelled.CalculatedEmptyText).
        byte[] empty = ArtifactStore.ForRepository(ReplayFixture.Root()).ReadAll(EmptyAccdb);
        using var session = new MemorySession(empty);
        ExpressionRuleBinder binder = MakeBinder();

        SchemaOutcome created = session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest(
                "CTNull",
                [
                    new NewField("ID", NewFieldType.Long),
                    new NewField("T", NewFieldType.Text, Size: 20, AllowZeroLength: true),
                    new NewField("CT", NewFieldType.Text, Size: 40, Expression: "[T]"),
                    new NewField("CM", NewFieldType.Memo, Expression: "[T]"),
                ],
                SchemaRoute.Dao,
                RuleBinder: binder),
            dateCreateBits: 0x40E6A2B93C4A6224UL,
            dateUpdateBits: 0x40E6A2B93C4A6224UL);
        Assert.True(created.Succeeded, $"{created.Refused} {created.Accepted}");
        session.Close();

        (TableDefinition table, _, TableEditContext ctx, MutationSemantics sem) = session.OpenTable("CTNull", binder);
        byte[] emptyCalcText = ScalarCodecs.WrapCalculated([], D.Payload);
        byte[] emptyCalcMemo = LongValuePlan.EncodeInline(emptyCalcText);
        RowId rowId;
        using (sem)
        using (var cursor = TableCursor.Open(session.Cache, D, table, session.Pages, 1, out _))
        {
            var frame = new EditFrame(ctx, cursor!, session.Workspace);
            var cleanup = new List<OwnedVariant>();
            try
            {
                // Encoding "" into calculated Text is refused cleanly (NotModelled.CalculatedEmptyText) instead of
                // emitting a 23-byte N=0 wrapper that ReadCalculated decodes as Null.
                Assert.False(FieldEncoder.TryEncodeCalculated(new NativeValue(NativeKind.Text) { Text = "" }, table.Columns[2], D, out _, out string? calcEmptyFail));
                Assert.StartsWith("NotModelled.CalculatedEmptyText", calcEmptyFail, StringComparison.Ordinal);

                // Write a real row with T="x", then replace CT and CM on the data page with 23-byte N=0 payloads.
                Assert.True(frame.AddNew().Succeeded);
                Assert.True(frame.Assign(table.Columns[0], I4(1)).Succeeded);
                Assert.True(frame.Assign(table.Columns[1], Bstr("x", cleanup)).Succeeded);
                UpdateOutcome inserted = frame.Update();
                Assert.True(inserted.Succeeded, $"{inserted.Error} {inserted.Open} {inserted.Detail}");
                session.Close();
            }
            finally
            {
                foreach (OwnedVariant o in cleanup)
                {
                    o.Dispose();
                }
            }

            using var locate = TableCursor.Open(session.Cache, D, table, session.Pages, 1, out _)!;
            Assert.Equal(MoveOutcome.Moved, locate.MoveFirst());
            rowId = locate.CurrentRow!.Value;
        }

        byte[] idBytes = [1, 0, 0, 0];
        Assert.True(TextCodec.TryEncode("x", TextCompressionPolicy.CompressIfNotLonger, out byte[]? xBytes, out string? xFail), xFail);
        Assert.True(
            RowEncoder.TryEncode(
                table,
                [
                    EncodedField.OfBytes(idBytes),
                    EncodedField.OfBytes(xBytes!),
                    EncodedField.OfBytes(emptyCalcText),
                    EncodedField.OfBytes(emptyCalcMemo),
                ],
                D,
                out byte[]? patchedRow,
                out string? rowFail),
            rowFail);

        byte[] image = session.File.Snapshot();
        Span<byte> dataPage = image.AsSpan(checked((int)rowId.Page * D.PageSize), D.PageSize);
        Assert.True(DataPages.TryReplaceRow(dataPage, rowId.Row, patchedRow!, D, out string? repFail), repFail);

        using var patched = new MemorySession(image);
        (TableDefinition patchedTable, _, _, MutationSemantics patchedSem) = patched.OpenTable("CTNull", binder);
        using (patchedSem)
        using (var read = TableCursor.Open(patched.Cache, D, patchedTable, patched.Pages, 1, out _))
        {
            Assert.NotNull(read);
            Assert.Equal(MoveOutcome.Moved, read!.MoveFirst());
            FieldResult calcText = read.Read(patchedTable.Columns[2]);
            Assert.True(calcText.Succeeded, calcText.Failure?.ToString());
            Assert.Equal(NativeKind.Null, calcText.Value.Kind);
            FieldResult calcMemo = read.Read(patchedTable.Columns[3]);
            Assert.True(calcMemo.Succeeded, calcMemo.Failure?.ToString());
            Assert.Equal(NativeKind.Null, calcMemo.Value.Kind);
        }
    }

    private static bool ContainsSequence(byte[] haystack, byte[] needle)
    {
        for (int i = 0; i <= haystack.Length - needle.Length; i++)
        {
            if (haystack.AsSpan(i, needle.Length).SequenceEqual(needle))
            {
                return true;
            }
        }
        return false;
    }
}
