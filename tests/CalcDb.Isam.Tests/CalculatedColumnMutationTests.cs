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
    public void Empty_calculated_text_returns_null_and_empty_calculated_memo_returns_empty_string()
    {
        // evidence/r-q74-lab-ready-gate/calc-memo-decimal-empty-accdb (60435d744e.a1):
        // - Empty/"" calculated Text encodes a 23-byte zero wrapper and reads back VT_NULL (NativeKind.Null).
        // - Empty/"" calculated Memo encodes an inline LVAL wrapping a 23-byte zero wrapper and reads back VT_BSTR "".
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
                Assert.True(FieldEncoder.TryEncodeCalculated(new NativeValue(NativeKind.Text) { Text = "" }, table.Columns[2], D, out EncodedField encodedEmptyText, out string? calcEmptyFail), calcEmptyFail);
                Assert.Equal(emptyCalcText, encodedEmptyText.Bytes);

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
            Assert.Equal(NativeKind.Text, calcMemo.Value.Kind);
            Assert.Equal("", calcMemo.Value.Text);
        }
    }

    [Fact]
    public void R_q74_calculated_memo_decimal_243_cap_and_column_facts_match_oracle()
    {
        // evidence/r-q74-lab-ready-gate/calc-memo-decimal-empty-accdb (60435d744e.a1):
        const string q = "calc-memo-decimal-empty-accdb";
        const string card = "r-q74-lab-ready-gate";
        ExpressionRuleBinder binder = MakeBinder();

        static byte[] ReadKeptHandle(string cardName, string questionName, string handle)
        {
            string folder = Path.Combine(ReplayFixture.Root(), "evidence", cardName, questionName);
            string record = Directory.GetFiles(folder, "*.a1.json").Single();
            using System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(record));
            foreach (System.Text.Json.JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
            {
                if (ev.TryGetProperty("op", out System.Text.Json.JsonElement op) && op.ValueKind == System.Text.Json.JsonValueKind.String && op.GetString() == "read"
                    && ev.TryGetProperty("handle", out System.Text.Json.JsonElement h) && h.ValueKind == System.Text.Json.JsonValueKind.String && h.GetString() == handle
                    && ev.TryGetProperty("bytes", out System.Text.Json.JsonElement bytes))
                {
                    return Convert.FromHexString(bytes.GetString()!);
                }
            }
            throw new InvalidOperationException($"{cardName}/{questionName}: no {handle} read in record");
        }

        byte[] dmlImage = ReadKeptHandle(card, q, "pc3");
        using (var session = new MemorySession(dmlImage))
        {
            (TableDefinition table, _, _, MutationSemantics sem) = session.OpenTable("TC", binder);
            using (sem)
            using (var cursor = TableCursor.Open(session.Cache, D, table, session.Pages, 1, out _))
            {
                Assert.NotNull(cursor);
                ColumnDescriptor cCur = table.Columns.Single(c => c.Name == "CCur");
                ColumnDescriptor cSng = table.Columns.Single(c => c.Name == "CSng");
                ColumnDescriptor cDbl = table.Columns.Single(c => c.Name == "CDbl");
                ColumnDescriptor ct = table.Columns.Single(c => c.Name == "CT");
                ColumnDescriptor ctDirect = table.Columns.Single(c => c.Name == "CTDirect");
                ColumnDescriptor cm = table.Columns.Single(c => c.Name == "CM");
                ColumnDescriptor cmDirect = table.Columns.Single(c => c.Name == "CMDirect");
                ColumnDescriptor cDec = table.Columns.Single(c => c.Name == "CDec");
                ColumnDescriptor idCol = table.Columns.Single(c => c.Name == "ID");

                Assert.Equal(5, ColumnFacts.DaoType(cCur));
                Assert.Equal(8, ColumnFacts.Size(cCur));
                Assert.Equal(6, ColumnFacts.DaoType(cSng));
                Assert.Equal(4, ColumnFacts.Size(cSng));
                Assert.Equal(7, ColumnFacts.DaoType(cDbl));
                Assert.Equal(8, ColumnFacts.Size(cDbl));
                Assert.Equal(10, ColumnFacts.DaoType(ct));
                Assert.Equal(243, ColumnFacts.Size(ct));
                Assert.Equal(243, ColumnFacts.Size(ctDirect));
                Assert.Equal(12, ColumnFacts.DaoType(cm));
                Assert.Equal(0, ColumnFacts.Size(cm));
                Assert.Equal(12, ColumnFacts.DaoType(cmDirect));
                Assert.Equal(0, ColumnFacts.Size(cmDirect));
                Assert.Equal(20, ColumnFacts.DaoType(cDec));
                Assert.Equal(16, ColumnFacts.Size(cDec));

                var byId = new Dictionary<int, (FieldResult Ct, FieldResult CtDirect, FieldResult Cm, FieldResult CmDirect, FieldResult CDec)>();
                for (MoveOutcome m = cursor!.MoveFirst(); m == MoveOutcome.Moved; m = cursor.MoveNext())
                {
                    int id = (int)cursor.Read(idCol).Value.Integer;
                    byId[id] = (cursor.Read(ct), cursor.Read(ctDirect), cursor.Read(cm), cursor.Read(cmDirect), cursor.Read(cDec));
                }

                // Rows 1, 2, 3: empty/Null S & M => CT/CTDirect are Null, CM/CMDirect are ""
                Assert.Equal(NativeKind.Null, byId[1].Ct.Value.Kind);
                Assert.Equal(NativeKind.Null, byId[1].CtDirect.Value.Kind);
                Assert.Equal(NativeKind.Text, byId[1].Cm.Value.Kind);
                Assert.Equal("", byId[1].Cm.Value.Text);
                Assert.Equal("", byId[1].CmDirect.Value.Text);
                Assert.Equal(NativeKind.Null, byId[2].CtDirect.Value.Kind);
                Assert.Equal("", byId[2].Cm.Value.Text);
                Assert.Equal("", byId[2].CmDirect.Value.Text);
                Assert.Equal(NativeKind.Null, byId[3].CtDirect.Value.Kind);
                Assert.Equal("", byId[3].CmDirect.Value.Text);

                // Row 4: CT is "short" ([S] & ""), CM and CMDirect are "Wayne, Bruce=Wayne"
                Assert.Equal("short", byId[4].Ct.Value.Text);
                Assert.Equal("Wayne, Bruce=Wayne", byId[4].Cm.Value.Text);
                Assert.Equal("Wayne, Bruce=Wayne", byId[4].CmDirect.Value.Text);

                // Row 5: 311-char M preserves full length in CM/CMDirect, CDec is 16B Decimal
                Assert.Equal("longrow", byId[5].CtDirect.Value.Text);
                Assert.Equal(311, byId[5].Cm.Value.Text?.Length);
                Assert.Equal(311, byId[5].CmDirect.Value.Text?.Length);
                Assert.Equal(NativeKind.Decimal, byId[5].CDec.Value.Kind);
            }

            (TableDefinition longTbl, _, _, MutationSemantics longSem) = session.OpenTable("TCLongTxt", binder);
            using (longSem)
            using (var longCursor = TableCursor.Open(session.Cache, D, longTbl, session.Pages, 1, out _))
            {
                Assert.NotNull(longCursor);
                ColumnDescriptor ctFromM = longTbl.Columns.Single(c => c.Name == "CTFromM");
                ColumnDescriptor mCol = longTbl.Columns.Single(c => c.Name == "M");
                Assert.Equal(243, ColumnFacts.Size(ctFromM));
                Assert.Equal(MoveOutcome.Moved, longCursor!.MoveFirst());
                Assert.Equal(311, longCursor.Read(mCol).Value.Text?.Length);
                Assert.Equal(243, longCursor.Read(ctFromM).Value.Text?.Length);
            }
        }

        // Write path from after-calc-ddl-close (pc1): empty "", Null, inline, and >243 chars recompute and read back cleanly.
        byte[] ddlImage = ReadKeptHandle(card, q, "pc1");
        using (var writeSession = new MemorySession(ddlImage))
        {
            (TableDefinition table, _, TableEditContext ctx, MutationSemantics sem) = writeSession.OpenTable("TCLongTxt", binder);
            ColumnDescriptor idCol = table.Columns.Single(c => c.Name == "ID");
            ColumnDescriptor mCol = table.Columns.Single(c => c.Name == "M");
            ColumnDescriptor ctFromM = table.Columns.Single(c => c.Name == "CTFromM");

            using (sem)
            using (var cursor = TableCursor.Open(writeSession.Cache, D, table, writeSession.Pages, 1, out _))
            {
                var frame = new EditFrame(ctx, cursor!, writeSession.Workspace);
                var cleanup = new List<OwnedVariant>();
                try
                {
                    Assert.True(frame.AddNew().Succeeded);
                    Assert.True(frame.Assign(idCol, I4(10)).Succeeded);
                    Assert.True(frame.Assign(mCol, Bstr("", cleanup)).Succeeded);
                    UpdateOutcome u10 = frame.Update();
                    Assert.True(u10.Succeeded, $"{u10.Error} {u10.Open} {u10.Detail}");

                    string longM = new('b', 311);
                    Assert.True(frame.AddNew().Succeeded);
                    Assert.True(frame.Assign(idCol, I4(11)).Succeeded);
                    Assert.True(frame.Assign(mCol, Bstr(longM, cleanup)).Succeeded);
                    UpdateOutcome u11 = frame.Update();
                    Assert.True(u11.Succeeded, $"{u11.Error} {u11.Open} {u11.Detail}");
                    writeSession.Close();
                }
                finally
                {
                    foreach (OwnedVariant o in cleanup)
                    {
                        o.Dispose();
                    }
                }
            }

            using var verifyCursor = TableCursor.Open(writeSession.Cache, D, table, writeSession.Pages, 1, out _)!;
            var written = new Dictionary<int, FieldResult>();
            for (MoveOutcome m = verifyCursor.MoveFirst(); m == MoveOutcome.Moved; m = verifyCursor.MoveNext())
            {
                int id = (int)verifyCursor.Read(idCol).Value.Integer;
                written[id] = verifyCursor.Read(ctFromM);
            }
            Assert.Equal(NativeKind.Null, written[10].Value.Kind);
            Assert.Equal(243, written[11].Value.Text?.Length);
        }

        // Write path for TC (empty/Null/311-char M -> CM & CMDirect):
        using (var tcWriteSession = new MemorySession(ddlImage))
        {
            (TableDefinition table, _, TableEditContext ctx, MutationSemantics sem) = tcWriteSession.OpenTable("TC", binder);
            using MutationSemantics semLifetime = sem;
            ColumnDescriptor idCol = table.Columns.Single(c => c.Name == "ID");
            ColumnDescriptor aCol = table.Columns.Single(c => c.Name == "A");
            ColumnDescriptor sCol = table.Columns.Single(c => c.Name == "S");
            ColumnDescriptor mCol = table.Columns.Single(c => c.Name == "M");
            ColumnDescriptor ctDirect = table.Columns.Single(c => c.Name == "CTDirect");
            ColumnDescriptor cmDirect = table.Columns.Single(c => c.Name == "CMDirect");

            using (var cursor = TableCursor.Open(tcWriteSession.Cache, D, table, tcWriteSession.Pages, 1, out _))
            {
                var frame = new EditFrame(ctx, cursor!, tcWriteSession.Workspace);
                var cleanup = new List<OwnedVariant>();
                try
                {
                    Assert.True(frame.AddNew().Succeeded);
                    Assert.True(frame.Assign(idCol, I4(10)).Succeeded);
                    Assert.True(frame.Assign(aCol, I4(1)).Succeeded);
                    Assert.True(frame.Assign(sCol, Bstr("", cleanup)).Succeeded);
                    Assert.True(frame.Assign(mCol, Bstr("", cleanup)).Succeeded);
                    UpdateOutcome u10 = frame.Update();
                    Assert.True(u10.Succeeded, $"{u10.Error} {u10.Open} {u10.Detail}");

                    string longM = new('b', 311);
                    Assert.True(frame.AddNew().Succeeded);
                    Assert.True(frame.Assign(idCol, I4(11)).Succeeded);
                    Assert.True(frame.Assign(aCol, I4(-3)).Succeeded);
                    Assert.True(frame.Assign(sCol, Bstr("ok", cleanup)).Succeeded);
                    Assert.True(frame.Assign(mCol, Bstr(longM, cleanup)).Succeeded);
                    UpdateOutcome u11 = frame.Update();
                    Assert.True(u11.Succeeded, $"{u11.Error} {u11.Open} {u11.Detail}");
                    tcWriteSession.Close();
                }
                finally
                {
                    foreach (OwnedVariant o in cleanup)
                    {
                        o.Dispose();
                    }
                }
            }

            using (var verifyCursor = TableCursor.Open(tcWriteSession.Cache, D, table, tcWriteSession.Pages, 1, out _)!)
            {
                var written = new Dictionary<int, (FieldResult CtDirect, FieldResult CmDirect)>();
                for (MoveOutcome m = verifyCursor.MoveFirst(); m == MoveOutcome.Moved; m = verifyCursor.MoveNext())
                {
                    int id = (int)verifyCursor.Read(idCol).Value.Integer;
                    written[id] = (verifyCursor.Read(ctDirect), verifyCursor.Read(cmDirect));
                }
                Assert.Equal(NativeKind.Null, written[10].CtDirect.Value.Kind);
                Assert.Equal("", written[10].CmDirect.Value.Text);
                Assert.Equal("ok", written[11].CtDirect.Value.Text);
                Assert.Equal(311, written[11].CmDirect.Value.Text?.Length);
            }

            // Rewriting a non-empty inline calculated Memo to Null writes the 23B zero wrapper so CMDirect reads "".
            using (var add12 = TableCursor.Open(tcWriteSession.Cache, D, table, tcWriteSession.Pages, 1, out _)!)
            {
                var f12 = new EditFrame(ctx, add12, tcWriteSession.Workspace);
                var c12 = new List<OwnedVariant>();
                try
                {
                    Assert.True(f12.AddNew().Succeeded);
                    Assert.True(f12.Assign(idCol, I4(12)).Succeeded);
                    Assert.True(f12.Assign(aCol, I4(2)).Succeeded);
                    Assert.True(f12.Assign(sCol, Bstr("keep", c12)).Succeeded);
                    Assert.True(f12.Assign(mCol, Bstr("hi", c12)).Succeeded);
                    UpdateOutcome u12 = f12.Update();
                    Assert.True(u12.Succeeded, $"{u12.Error} {u12.Open} {u12.Detail}");
                    tcWriteSession.Close();
                }
                finally
                {
                    foreach (OwnedVariant o in c12)
                    {
                        o.Dispose();
                    }
                }
            }

            using (var editCursor = TableCursor.Open(tcWriteSession.Cache, D, table, tcWriteSession.Pages, 1, out _)!)
            {
                var editFrame = new EditFrame(ctx, editCursor, tcWriteSession.Workspace);
                for (MoveOutcome m = editCursor.MoveFirst(); m == MoveOutcome.Moved; m = editCursor.MoveNext())
                {
                    if ((int)editCursor.Read(idCol).Value.Integer == 12)
                    {
                        Assert.True(editFrame.Edit().Succeeded);
                        Assert.True(editFrame.Assign(mCol, new NativeVariant { Vt = (ushort)VarType.Null }).Succeeded);
                        UpdateOutcome u12Null = editFrame.Update();
                        Assert.True(u12Null.Succeeded, $"{u12Null.Error} {u12Null.Open} {u12Null.Detail}");
                        break;
                    }
                }
                tcWriteSession.Close();
            }

            using var afterUpdCursor = TableCursor.Open(tcWriteSession.Cache, D, table, tcWriteSession.Pages, 1, out _)!;
            for (MoveOutcome m = afterUpdCursor.MoveFirst(); m == MoveOutcome.Moved; m = afterUpdCursor.MoveNext())
            {
                if ((int)afterUpdCursor.Read(idCol).Value.Integer == 12)
                {
                    FieldResult cmAfter = afterUpdCursor.Read(cmDirect);
                    Assert.Equal(NativeKind.Text, cmAfter.Value.Kind);
                    Assert.Equal("", cmAfter.Value.Text);
                }
            }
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
