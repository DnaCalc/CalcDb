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
/// Wave 187 Track 1 (<c>R-CAT-1</c>, <c>R-EXPR-1</c>, <c>R-TXN-1</c>, <c>W-05</c>):
/// <list type="bullet">
///   <item>Draft <c>TableDefs.Append</c> clock-default range checks for <c>Byte</c>, <c>YesNo</c>, and <c>Integer</c>
///   (<c>evidence/r-q99-ready-gate/expr-clock-default-and-find-accdb</c>, <c>c68b9d07f5.a1</c> calls 60..300).</item>
///   <item>ACCDB <c>DECIMAL(18, 4)</c> clock-default (<c>=Timer()</c>, <c>=Date()</c>, <c>=Now()</c>, <c>=Time()</c>)
///   scale truncation to 4 fractional digits (<c>c68b9d07f5.a1</c> calls 391..539).</item>
///   <item>Non-exclusive ACCDB depth-1 <c>BeginTrans</c> eager AutoNumber counter persistence across two workspaces
///   (<c>evidence/r-lock-3-4-txn/write-alloc-counter-rollback</c>, <c>e2ab27fc67.a1</c> call 34: IDs 3, 4, 5, 6).</item>
/// </list>
/// </summary>
public sealed class Wave187ClockDefaultAndRollbackCounterTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly DateTime FixedTs = new(2026, 3, 27, 12, 0, 0, DateTimeKind.Utc);
    private static readonly ulong FixedTsBits = BitConverter.DoubleToUInt64Bits(FixedTs.ToOADate());
    private const string RLock34MainSha = "d13aa3a9aa41e0498f91377b1d936ddef59367392f9827944b37c17c0a7a6a44";

    [Fact]
    public void Draft_TableDefs_Append_clock_default_range_check_matches_r_q99_overflow_matrix()
    {
        // Fixed clock at 2026-04-01 10:00:00 (Timer() = 36000.0 > 32767, Date() = 46113, Now() = 46113.41666..., Time() = 0.41666...):
        using IDisposable clock1 = ExpressionProgram.PushClock(() => new DateTime(2026, 4, 1, 10, 0, 0, DateTimeKind.Unspecified));
        byte[] baseImg = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTs), D);

        // Byte (0..255): Timer()=36000, Timer()+40000, Date(), Now() overflow (6); Time()=0.4167 succeeds.
        foreach (string expr in new[] { "=Timer()", "=Timer() + 40000", "=Date()", "=Now()" })
        {
            SchemaOutcome r = TryCreateDraftTableWithDefault(baseImg, "TB", NewFieldType.Byte, expr);
            Assert.NotNull(r.Refused);
            Assert.Equal(6, r.Refused!.Value.Error);
            Assert.Equal("Overflow", r.Refused!.Value.Message);
        }
        Assert.True(TryCreateDraftTableWithDefault(baseImg, "TB_OK", NewFieldType.Byte, "=Time()").Succeeded);

        // YesNo (-32768..32767): Timer()=36000, Timer()+40000, Date(), Now() overflow (6); Time() succeeds.
        foreach (string expr in new[] { "=Timer()", "=Timer() + 40000", "=Date()", "=Now()" })
        {
            SchemaOutcome r = TryCreateDraftTableWithDefault(baseImg, "TY", NewFieldType.YesNo, expr);
            Assert.NotNull(r.Refused);
            Assert.Equal(6, r.Refused!.Value.Error);
            Assert.Equal("Overflow", r.Refused!.Value.Message);
        }
        Assert.True(TryCreateDraftTableWithDefault(baseImg, "TY_OK", NewFieldType.YesNo, "=Time()").Succeeded);

        // Integer/Short (r-q95 Date/Now/Time defaults): Date()=46113 and Now() overflow (6); Time()=0.4167 succeeds.
        foreach (string expr in new[] { "=Date()", "=Now()" })
        {
            SchemaOutcome intDate = TryCreateDraftTableWithDefault(baseImg, "TI_DT", NewFieldType.Short, expr);
            Assert.NotNull(intDate.Refused);
            Assert.Equal(6, intDate.Refused!.Value.Error);
        }
        Assert.True(TryCreateDraftTableWithDefault(baseImg, "TI_OK", NewFieldType.Short, "=Time()").Succeeded);

        // At 01:00:00 (Timer()=3600), YesNo refuses NotModelled.YesNoClockDefaultRange for the unprobed (255, 32767] band.
        using IDisposable clock2 = ExpressionProgram.PushClock(() => new DateTime(2026, 4, 1, 1, 0, 0, DateTimeKind.Unspecified));
        SchemaOutcome yesNoMid = TryCreateDraftTableWithDefault(baseImg, "TY_MID", NewFieldType.YesNo, "=Timer()");
        Assert.NotNull(yesNoMid.Refused);
        Assert.Null(yesNoMid.Refused!.Value.Error);
        Assert.StartsWith("NotModelled.YesNoClockDefaultRange", yesNoMid.Refused!.Value.NotWritten);
    }

    [Fact]
    public void Accdb_Decimal_18_4_clock_defaults_round_to_4_fractional_digits_and_refuse_unrecorded_scales()
    {
        // Clock with sub-millisecond fractional component so Timer() / Now() / Time() have > 4 fractional digits:
        // 2026-04-01 01:02:03.456789 -> Timer() (VT_R4 3723.457) / Now() / Time() scale-round (half-to-even) to scale 4.
        using IDisposable clock = ExpressionProgram.PushClock(() => new DateTime(2026, 4, 1, 1, 2, 3, 456, 789, DateTimeKind.Unspecified));
        byte[] image = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTs), D);

        var mem = new MemoryDatabaseFile([.. image], D.PageSize);
        var session = new Session(mem, lockerId: 1);
        // Match c68b9d07f5.a1 calls 18..53: ADO CREATE TABLE DECIMAL(18, 4), then set DefaultValue on each field.
        SchemaOutcome create = session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest(
                "TDec",
                [
                    new NewField("ID", NewFieldType.Long),
                    new NewField("DTimer", NewFieldType.Decimal, Precision: 18, Scale: 4),
                    new NewField("DDate", NewFieldType.Decimal, Precision: 18, Scale: 4),
                    new NewField("DNow", NewFieldType.Decimal, Precision: 18, Scale: 4),
                    new NewField("DTime", NewFieldType.Decimal, Precision: 18, Scale: 4),
                ],
                SchemaRoute.Ado,
                [new NewIndex("PK_TDec", ["ID"], PrimaryKey: true)]),
            FixedTsBits,
            FixedTsBits);
        Assert.True(create.Succeeded, create.Refused?.ToString());
        foreach ((string colName, string defExpr) in new[] { ("DTimer", "=Timer()"), ("DDate", "=Date()"), ("DNow", "=Now()"), ("DTime", "=Time()") })
        {
            SchemaOutcome setDef = session.Writer().SetFieldMetadata(
                session.Workspace,
                "TDec",
                colName,
                FieldMetadataProperty.DefaultValue,
                defaultValue: defExpr,
                dateUpdateBits: FixedTsBits);
            Assert.True(setDef.Succeeded, $"{colName}: {setDef.Refused}");
        }
        session.Close();

        var ruleBinder = new ExpressionRuleBinder(new ExpressionContext(7177, TextCompareMode.Database, DatabaseCollation.For(NewDatabaseRequest.GeneralSort), ExpressionUse.Query));
        (TableDefinition tdef, PropertyBlob? props) = session.LoadTable("TDec");
        using (MutationSemantics sem = MutationSemantics.Compile("TDec", tdef, props, ruleBinder, D.IndexDescriptor))
        {
            var ctx = new TableEditContext(sem, new StoredUniqueProbe(session.Cache, D, tdef, session.Pages), 7177, hasRelationships: false, new TableFootprints(session.Cache, D, tdef, session.Pages));
            using TableCursor cursor = TableCursor.Open(new PageSource(session.Cache), D, tdef, session.Pages, 0, out _)!;
            using var frame = new EditFrame(ctx, cursor, session.Workspace);

            Assert.True(frame.AddNew().Succeeded);
            Assert.True(frame.AssignNative(tdef.Columns[0], new NativeValue(NativeKind.Long) { Integer = 1 }).Succeeded);
            UpdateOutcome upd = frame.Update();
            Assert.True(upd.Succeeded, upd.Detail ?? upd.Error?.ToString());
        }

        (TableDefinition tdefAfter, _) = session.LoadTable("TDec");
        using (TableCursor readCur = TableCursor.Open(new PageSource(session.Cache), D, tdefAfter, session.Pages, 0, out _)!)
        {
            Assert.False(readCur.Eof);
            NativeDecimal vTimer = readCur.Read(tdefAfter.Columns[1]).Value.Decimal;
            NativeDecimal vDate = readCur.Read(tdefAfter.Columns[2]).Value.Decimal;
            NativeDecimal vNow = readCur.Read(tdefAfter.Columns[3]).Value.Decimal;
            NativeDecimal vTime = readCur.Read(tdefAfter.Columns[4]).Value.Decimal;

            static decimal AsDec(NativeDecimal d) => new DecimalValue(d.Scale, d.Negative, d.High32, d.Low64).ToDecimal();

            // Timer() returns VT_R4 (7-digit Single precision: 3723.456789 -> 3723.457) rounded to scale 4 -> 3723.4570.
            Assert.Equal(3723.4570m, AsDec(vTimer));
            Assert.Equal((byte)4, vTimer.Scale);
            // Date() = 2026-04-01 OA date = 46113.
            Assert.Equal(46113m, AsDec(vDate));
            // Now() = 46113 + 3723.456789/86400 = 46113.04309556... -> 46113.0431.
            Assert.Equal(46113.0431m, AsDec(vNow));
            // Time() = 3723.456789/86400 = 0.04309556... -> 0.0431.
            Assert.Equal(0.0431m, AsDec(vTime));
        }

        // Also verify EditFrame's scale-4 fallback directly when a custom IFieldDefault returns an unrounded Double
        // (matching EditFrame.cs:596-610 when DecimalScaleTruncation fires on ACCDB DECIMAL(18, 4) clock defaults).
        using (MutationSemantics semFallback = MutationSemantics.Compile("TDec", tdefAfter, props, new RawDoubleClockBinder(3723.456789), D.IndexDescriptor))
        {
            var ctxFb = new TableEditContext(semFallback, new StoredUniqueProbe(session.Cache, D, tdefAfter, session.Pages), 7177, hasRelationships: false, new TableFootprints(session.Cache, D, tdefAfter, session.Pages));
            using TableCursor cursorFb = TableCursor.Open(new PageSource(session.Cache), D, tdefAfter, session.Pages, 0, out _)!;
            using var frameFb = new EditFrame(ctxFb, cursorFb, session.Workspace);
            Assert.True(frameFb.AddNew().Succeeded);
            Assert.True(frameFb.AssignNative(tdefAfter.Columns[0], new NativeValue(NativeKind.Long) { Integer = 2 }).Succeeded);
            UpdateOutcome updFb = frameFb.Update();
            Assert.True(updFb.Succeeded, updFb.Detail ?? updFb.Error?.ToString());
        }

        (TableDefinition tdefAfter2, _) = session.LoadTable("TDec");
        using (TableCursor readCur2 = TableCursor.Open(new PageSource(session.Cache), D, tdefAfter2, session.Pages, 0, out _)!)
        {
            bool foundRow2 = false;
            while (!readCur2.Eof)
            {
                if (readCur2.Read(tdefAfter2.Columns[0]).Value.Integer == 2)
                {
                    NativeDecimal fbTimer = readCur2.Read(tdefAfter2.Columns[1]).Value.Decimal;
                    Assert.Equal(3723.4568m, new DecimalValue(fbTimer.Scale, fbTimer.Negative, fbTimer.High32, fbTimer.Low64).ToDecimal());
                    Assert.Equal((byte)4, fbTimer.Scale);
                    foundRow2 = true;
                    break;
                }
                if (readCur2.MoveNext() != MoveOutcome.Moved)
                {
                    break;
                }
            }
            Assert.True(foundRow2);
        }

        // Unrecorded DECIMAL(18, 2) with RawDoubleClockBinder stays refused by EditFrame (MutationOpen.Default).
        SchemaOutcome createDec2 = session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest(
                "TDec2",
                [new NewField("ID", NewFieldType.Long), new NewField("D2", NewFieldType.Decimal, Precision: 18, Scale: 2)],
                SchemaRoute.Ado,
                [new NewIndex("PK_TDec2", ["ID"], PrimaryKey: true)]),
            FixedTsBits,
            FixedTsBits);
        Assert.True(createDec2.Succeeded, createDec2.Refused?.ToString());
        Assert.True(session.Writer().SetFieldMetadata(session.Workspace, "TDec2", "D2", FieldMetadataProperty.DefaultValue, defaultValue: "=Now()", dateUpdateBits: FixedTsBits).Succeeded);
        session.Close();

        (TableDefinition tdef2, PropertyBlob? props2) = session.LoadTable("TDec2");
        using (MutationSemantics sem2 = MutationSemantics.Compile("TDec2", tdef2, props2, new RawDoubleClockBinder(3723.456789), D.IndexDescriptor))
        {
            var ctx2 = new TableEditContext(sem2, new StoredUniqueProbe(session.Cache, D, tdef2, session.Pages), 7177, hasRelationships: false, new TableFootprints(session.Cache, D, tdef2, session.Pages));
            using TableCursor cursor2 = TableCursor.Open(new PageSource(session.Cache), D, tdef2, session.Pages, 0, out _)!;
            using var frame2 = new EditFrame(ctx2, cursor2, session.Workspace);
            EditOutcome add2 = frame2.AddNew();
            Assert.False(add2.Succeeded);
            Assert.Equal(MutationOpen.Default, add2.Open);
        }
    }

    [Fact]
    public void Write_alloc_counter_rollback_two_workspaces_persists_eager_AutoNumber_matching_r_lock_3_4_txn()
    {
        // Replays evidence/r-lock-3-4-txn/write-alloc-counter-rollback (e2ab27fc67.a1):
        // Table C starts with rows (1, "c1"), (2, "c2") and next AutoNumber = 3.
        // Two independent non-exclusive workspaces (A and B) share the same backing file:
        // 1. A BeginTrans -> AddNew() allocates ID=3 (eagerly persisted on shared file!), Update("a-in-txn").
        // 2. B refreshes from shared file -> AddNew() sees persisted 3, allocates ID=4 (persisted!), CancelUpdate().
        // 3. A Rollback() -> row 3 is rolled back, AutoNumber counter stays >= 4.
        // 4. B AddNew() -> ID=5, Update("b-after-rollback").
        // 5. A refreshes -> AddNew() -> ID=6 (call 34 in e2ab27fc67.a1!), Update("a-after-rollback").
        // Final rows in C: (1, "c1"), (2, "c2"), (5, "b-after-rollback"), (6, "a-after-rollback").
        byte[] fixtureBytes = ArtifactStore.ForRepository(RepoRoot()).ReadAll(RLock34MainSha);
        var sharedFile = new MemoryDatabaseFile([.. fixtureBytes], D.PageSize);

        var sessionA = new Session(sharedFile, lockerId: 1);
        var sessionB = new Session(sharedFile, lockerId: 2);

        // Step 1: A BeginTrans -> AddNew(3) -> Update
        Assert.Null(sessionA.Workspace.BeginTrans());
        (TableDefinition cA1, PropertyBlob? pA1) = sessionA.LoadTable("C");
        using (MutationSemantics semA1 = MutationSemantics.Compile("C", cA1, pA1, NoRules.Instance, D.IndexDescriptor))
        {
            var ctxA1 = new TableEditContext(semA1, new StoredUniqueProbe(sessionA.Cache, D, cA1, sessionA.Pages), 1033, hasRelationships: false, new TableFootprints(sessionA.Cache, D, cA1, sessionA.Pages));
            using TableCursor curA1 = TableCursor.Open(new PageSource(sessionA.Cache), D, cA1, sessionA.Pages, 0, out _)!;
            using var frameA1 = new EditFrame(ctxA1, curA1, sessionA.Workspace);
            Assert.True(frameA1.AddNew().Succeeded);
            Assert.Equal(3L, frameA1.Read(cA1.Columns[0]).Value.Integer);
            Assert.True(frameA1.AssignNative(cA1.Columns[1], new NativeValue(NativeKind.Text) { Text = "a-in-txn" }).Succeeded);
            UpdateOutcome updA1 = frameA1.Update();
            Assert.True(updA1.Succeeded, updA1.Detail ?? updA1.Error?.ToString());
        }

        // Step 2: B refreshes from shared file -> AddNew allocates ID=4 (proving A eagerly persisted 3 at AddNew!)
        sessionB.ResetCache();
        (TableDefinition cB1, PropertyBlob? pB1) = sessionB.LoadTable("C");
        using (MutationSemantics semB1 = MutationSemantics.Compile("C", cB1, pB1, NoRules.Instance, D.IndexDescriptor))
        {
            var ctxB1 = new TableEditContext(semB1, new StoredUniqueProbe(sessionB.Cache, D, cB1, sessionB.Pages), 1033, hasRelationships: false, new TableFootprints(sessionB.Cache, D, cB1, sessionB.Pages));
            using TableCursor curB1 = TableCursor.Open(new PageSource(sessionB.Cache), D, cB1, sessionB.Pages, 0, out _)!;
            using var frameB1 = new EditFrame(ctxB1, curB1, sessionB.Workspace);
            Assert.True(frameB1.AddNew().Succeeded);
            Assert.Equal(4L, frameB1.Read(cB1.Columns[0]).Value.Integer);
            frameB1.CancelUpdate();
        }

        // Step 3: A Rollback()
        ResolutionOutcome rb = sessionA.Workspace.Rollback();
        Assert.True(rb.Succeeded, rb.ToString());

        // Step 4: B AddNew() -> ID=5, Update("b-after-rollback")
        sessionB.ResetCache();
        (TableDefinition cB2, PropertyBlob? pB2) = sessionB.LoadTable("C");
        using (MutationSemantics semB2 = MutationSemantics.Compile("C", cB2, pB2, NoRules.Instance, D.IndexDescriptor))
        {
            var ctxB2 = new TableEditContext(semB2, new StoredUniqueProbe(sessionB.Cache, D, cB2, sessionB.Pages), 1033, hasRelationships: false, new TableFootprints(sessionB.Cache, D, cB2, sessionB.Pages));
            using TableCursor curB2 = TableCursor.Open(new PageSource(sessionB.Cache), D, cB2, sessionB.Pages, 0, out _)!;
            using var frameB2 = new EditFrame(ctxB2, curB2, sessionB.Workspace);
            Assert.True(frameB2.AddNew().Succeeded);
            Assert.Equal(5L, frameB2.Read(cB2.Columns[0]).Value.Integer);
            Assert.True(frameB2.AssignNative(cB2.Columns[1], new NativeValue(NativeKind.Text) { Text = "b-after-rollback" }).Succeeded);
            UpdateOutcome updB2 = frameB2.Update();
            Assert.True(updB2.Succeeded, updB2.Detail ?? updB2.Error?.ToString());
        }

        // Step 5: A refreshes from shared file -> AddNew() -> ID=6 (call 34!), Update("a-after-rollback")
        sessionA.ResetCache();
        (TableDefinition cA2, PropertyBlob? pA2) = sessionA.LoadTable("C");
        using (MutationSemantics semA2 = MutationSemantics.Compile("C", cA2, pA2, NoRules.Instance, D.IndexDescriptor))
        {
            var ctxA2 = new TableEditContext(semA2, new StoredUniqueProbe(sessionA.Cache, D, cA2, sessionA.Pages), 1033, hasRelationships: false, new TableFootprints(sessionA.Cache, D, cA2, sessionA.Pages));
            using TableCursor curA2 = TableCursor.Open(new PageSource(sessionA.Cache), D, cA2, sessionA.Pages, 0, out _)!;
            using var frameA2 = new EditFrame(ctxA2, curA2, sessionA.Workspace);
            Assert.True(frameA2.AddNew().Succeeded);
            Assert.Equal(6L, frameA2.Read(cA2.Columns[0]).Value.Integer);
            Assert.True(frameA2.AssignNative(cA2.Columns[1], new NativeValue(NativeKind.Text) { Text = "a-after-rollback" }).Succeeded);
            UpdateOutcome updA2 = frameA2.Update();
            Assert.True(updA2.Succeeded, updA2.Detail ?? updA2.Error?.ToString());
        }

        // Verify final rows in C: (1, "c1"), (2, "c2"), (5, "b-after-rollback"), (6, "a-after-rollback")
        sessionA.ResetCache();
        (TableDefinition cFinal, _) = sessionA.LoadTable("C");
        var rows = new List<(long Id, string? V)>();
        using (TableCursor curFinal = TableCursor.Open(new PageSource(sessionA.Cache), D, cFinal, sessionA.Pages, 0, out _)!)
        {
            while (!curFinal.Eof)
            {
                long idVal = curFinal.Read(cFinal.Columns[0]).Value.Integer;
                NativeValue vVal = curFinal.Read(cFinal.Columns[1]).Value;
                rows.Add((idVal, vVal.Kind == NativeKind.Null ? null : vVal.Text));
                if (curFinal.MoveNext() != MoveOutcome.Moved)
                {
                    break;
                }
            }
        }
        rows.Sort((x, y) => x.Id.CompareTo(y.Id));
        Assert.Equal([(1L, "c1"), (2L, "c2"), (5L, "b-after-rollback"), (6L, "a-after-rollback")], rows);
    }

    private static SchemaOutcome TryCreateDraftTableWithDefault(byte[] baseImage, string tableName, NewFieldType fieldType, string defaultExpr)
    {
        var mem = new MemoryDatabaseFile([.. baseImage], D.PageSize);
        var session = new Session(mem, lockerId: 1);
        var ruleBinder = new ExpressionRuleBinder(new ExpressionContext(7177, TextCompareMode.Database, DatabaseCollation.For(NewDatabaseRequest.GeneralSort), ExpressionUse.Query));
        return session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest(
                tableName,
                [
                    new NewField("ID", NewFieldType.Long),
                    new NewField("V", fieldType, DefaultValue: defaultExpr),
                ],
                SchemaRoute.Dao,
                RuleBinder: ruleBinder),
            FixedTsBits,
            FixedTsBits);
    }

    private sealed class RawDoubleClockBinder(double val) : IMutationRuleBinder
    {
        public IFieldDefault? BindDefault(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted)
        {
            notAdmitted = null;
            return new RawDoubleDefault(val);
        }
        public IMutationRule? BindFieldRule(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted) { notAdmitted = null; return null; }
        public IMutationRule? BindTableRule(TableDefinition table, string text, out string? notAdmitted) { notAdmitted = null; return null; }

        private sealed class RawDoubleDefault(double val) : IFieldDefault
        {
            public bool Sample(out NativeVariant value, out string? failure)
            {
                value = new NativeVariant { Vt = (ushort)VarType.R8, Double = val };
                failure = null;
                return true;
            }
            public void Dispose() { }
        }
    }

    private sealed class NoRules : IMutationRuleBinder
    {
        public static NoRules Instance { get; } = new();
        public IFieldDefault? BindDefault(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted) { notAdmitted = null; return null; }
        public IMutationRule? BindFieldRule(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted) { notAdmitted = null; return null; }
        public IMutationRule? BindTableRule(TableDefinition table, string text, out string? notAdmitted) { notAdmitted = null; return null; }
    }

    private sealed class Session : IPublicationTarget
    {
        private readonly MemoryDatabaseFile _mem;
        public PageCache Cache { get; private set; }
        public TransactionCoordinator Workspace { get; }
        public ulong Pages => Math.Max(_mem.PageCount, Cache.KnownExtentPages);

        public Session(MemoryDatabaseFile mem, int lockerId)
        {
            _mem = mem;
            Cache = new PageCache(_mem, _mem.Incarnation, D.PageSize, 256);
            Workspace = new TransactionCoordinator(new LockerId((ushort)lockerId)) { Publisher = this, Clock = static () => TimeSpan.Zero };
        }

        public void ResetCache() => Cache = new PageCache(_mem, _mem.Incarnation, D.PageSize, 256);

        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            failure = null;
            return _mem;
        }

        public SchemaWriter Writer()
        {
            CatalogSnapshot cat = CatalogBootstrap.Open(Cache, D, Pages, out CatalogFailure? fail, readProperties: true)!;
            Assert.True(cat is not null, fail?.Detail);
            return new SchemaWriter(Cache, D, cat, Pages, NewDatabaseRequest.GeneralSort);
        }

        public (TableDefinition Table, PropertyBlob? Properties) LoadTable(string tableName)
        {
            CatalogSnapshot cat = CatalogBootstrap.Open(Cache, D, Pages, out CatalogFailure? fail, readProperties: true)!;
            Assert.True(cat is not null, fail?.Detail);
            CatalogEntry entry = cat.Entries.Single(e => string.Equals(e.Name, tableName, StringComparison.OrdinalIgnoreCase));
            TableDefSegmentView view = TableDefSegmentView.Open((uint)entry.Id, pg =>
            {
                using PagePin? p = Cache.Pin(pg).Pin;
                return p?.Bytes.ToArray();
            }, D, (int)Pages, out _)!;
            TableDefinition def = TableDefDecoder.Decode(view, (uint)entry.Id, D, out _)!;
            PropertyBlob? props = entry.Properties is { Length: > 0 } raw ? PropertyBlob.Read(raw, out _) : null;
            return (def, props);
        }

        public void Close()
        {
            if (Workspace.NeedsCloseCommit(Cache))
            {
                (MutationOpen open, string? detail) = Workspace.PublishCloseCommit(Cache);
                Assert.Equal(MutationOpen.None, open);
                Assert.Null(detail);
            }
        }
    }

    private static string RepoRoot()
    {
        for (string? d = AppContext.BaseDirectory; d is not null; d = Path.GetDirectoryName(d))
        {
            if (File.Exists(Path.Combine(d, "CalcDb.slnx")))
            {
                return d;
            }
        }
        throw new InvalidOperationException("Repository root not found.");
    }
}
