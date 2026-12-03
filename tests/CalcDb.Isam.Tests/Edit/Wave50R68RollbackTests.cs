using System.Security.Cryptography;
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

namespace CalcDb.Isam.Tests.Edit;

/// <summary>
/// Wave 50 Track B (<c>r-q68-ready-gate</c>) Phase 1 partial-failure rollback vs partial-commit replay tests
/// (<c>evidence/r-q68-ready-gate/adox-autogenerate-and-ado-ddl-guid-accdb/r-q68-ready-gate.adox-autogenerate-and-ado-ddl-guid-accdb.4081d67d77.a1.json</c>).
/// </summary>
public sealed class Wave50R68RollbackTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    private const string R68AdoxRelPath =
        @"evidence\r-q68-ready-gate\adox-autogenerate-and-ado-ddl-guid-accdb\r-q68-ready-gate.adox-autogenerate-and-ado-ddl-guid-accdb.4081d67d77.a1.json";

    private sealed class MemoryTarget(IPositionedFile file) : IPublicationTarget
    {
        public IPositionedFile? Writable(PageCache target, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            failure = null;
            return file;
        }
    }

    private static byte[] ReadHandle(string relPath, string handleName)
    {
        string root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "CalcDb.slnx")))
        {
            root = Path.GetDirectoryName(root)!;
        }
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(Path.Combine(root, relPath));
        HandleEvent ev = record.Capture!.Events.OfType<HandleEvent>()
            .First(e => e.Op == "read" && e.Handle == handleName && e.Bytes is { Length: > 0 });
        byte[] bytes = Convert.FromHexString(ev.Bytes!);
        Assert.Equal(ev.BytesSha256, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        return bytes;
    }

    private static (TableDefinition Table, PropertyBlob? Props) LoadTable(PageCache cache, ulong pageCount, string name)
    {
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, pageCount, out _, readProperties: true)!;
        CatalogEntry entry = cat.LocalTables(D).Single(e => e.Name == name);
        TableDefinition def = TableDefDecoder.Decode(
            TableDefSegmentView.Open((uint)entry.Id, p => { using PagePin? pin = cache.Pin(p).Pin; return pin?.Bytes.ToArray(); }, D, 16, out _)!,
            (uint)entry.Id,
            D,
            out _)!;
        PropertyBlob? blob = entry.Properties is { Length: > 0 } ? PropertyBlob.Read(entry.Properties, out _) : null;
        return (def, blob);
    }

    private static (TableEditContext Context, MutationSemantics Semantics) CreateContext(
        byte[] image,
        PageCache cache,
        CatalogSnapshot cat,
        ulong pageCount,
        string name,
        TableDefinition td,
        PropertyBlob? props,
        IReadOnlyList<Relationship> allRels)
    {
        TextSortOrder sortOrder = DatabaseHeader.Decode(image.AsSpan(0, D.PageSize), D).SortOrder;
        var binder = new ExpressionRuleBinder(new ExpressionContext(7177, TextCompareMode.Database, DatabaseCollation.For(sortOrder), ExpressionUse.Query));
        IReadOnlyList<CheckConstraintCatalogEntry>? catalogChecks = CheckConstraintCatalog.Read(cache, D, cat, pageCount, out _);
        CatalogCheckConstraint[]? tableChecks = catalogChecks is null
            ? null
            : [.. catalogChecks
                .Where(c => string.Equals(c.TableName, name, StringComparison.OrdinalIgnoreCase))
                .Select(c => new CatalogCheckConstraint(c.Name, c.Expression, c.NotAdmitted, c.Id))];
        MutationSemantics sem = MutationSemantics.Compile(name, td, props, binder, D.IndexDescriptor, tableChecks);
        var relCtx = new CatalogRelationshipContext(
            cache,
            D,
            allRels,
            pageCount,
            relTableName =>
            {
                (TableDefinition relTd, PropertyBlob? relProps) = LoadTable(cache, pageCount, relTableName);
                MutationSemantics relSem = MutationSemantics.Compile(relTableName, relTd, relProps, binder, D.IndexDescriptor);
                return new TableEditContext(relSem, new StoredUniqueProbe(cache, D, relTd, pageCount), 7177, hasRelationships: false, footprints: new TableFootprints(cache, D, relTd, pageCount));
            });
        IRelationshipProbe? rels = relCtx.ForTable(name, td);
        var ctx = new TableEditContext(
            sem,
            new StoredUniqueProbe(cache, D, td, pageCount),
            7177,
            hasRelationships: rels is not null,
            footprints: new TableFootprints(cache, D, td, pageCount),
            relationships: rels);
        return (ctx, sem);
    }

    [Fact]
    public void R_q68_partial_failure_rollback_vs_partial_commit_matches_pgm1_byte_exact_and_ck_3317()
    {
        // 1. pgm0 -> pgm1: G=1 (dbFailOnError=128) refPhys=0 -> 3022; G=2 (128) refPhys!=0 -> 3022 rollback;
        //    G=2 (Options=0) partial-commit 2 of 3; UPDATE T SET ID = ID + 1 (128) -> 3200.
        byte[] pgm0 = ReadHandle(R68AdoxRelPath, "pgm0");
        byte[] pgm1 = ReadHandle(R68AdoxRelPath, "pgm1");

        using (var file = new MemoryDatabaseFile([.. pgm0], D.PageSize))
        {
            var cache = new PageCache(file, file.Incarnation, D.PageSize, 256);
            cache.NoteExtent(file.PageCount);
            CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out _, readProperties: true)!;
            IReadOnlyList<Relationship> allRels = RelationshipCatalog.Read(cache, D, cat, file.PageCount, out _)!;
            (TableDefinition tDef, PropertyBlob? tProps) = LoadTable(cache, file.PageCount, "T");
            (TableDefinition sDef, _) = LoadTable(cache, file.PageCount, "S");
            ColumnDescriptor sIdCol = sDef.Columns.Single(c => c.Name == "ID");
            ColumnDescriptor sVCol = sDef.Columns.Single(c => c.Name == "V");
            ColumnDescriptor sGCol = sDef.Columns.Single(c => c.Name == "G");

            var sRows = new List<(long Id, string V, long G)>();
            using (var scanCur = TableCursor.Open(new PageSource(cache), D, sDef, file.PageCount, 1, out _)!)
            {
                scanCur.MoveFirst();
                while (!scanCur.Eof)
                {
                    sRows.Add((scanCur.Read(sIdCol).Value.Integer, scanCur.Read(sVCol).Value.Text!, scanCur.Read(sGCol).Value.Integer));
                    scanCur.MoveNext();
                }
            }

            using var ws = new TransactionCoordinator(new LockerId(1)) { Publisher = new MemoryTarget(file), Clock = static () => TimeSpan.Zero };

            (int? ErrorNumber, int Committed) RunBatchInsert(long group, bool failOnError)
            {
                cache.NoteExtent(file.PageCount);
                (TableDefinition curT, _) = LoadTable(cache, file.PageCount, "T");
                (TableEditContext ctx, MutationSemantics tSem) = CreateContext(pgm0, cache, cat, file.PageCount, "T", curT, tProps, allRels);
                using (tSem)
                using (StatementScope stmt = ws.BeginStatement(isInsertSelect: true))
                {
                    if (failOnError)
                    {
                        Assert.Null(ws.BeginTrans());
                    }
                    using var insCur = TableCursor.Open(new PageSource(cache, ws), D, curT, file.PageCount, 1, out _)!;
                    using var frame = new EditFrame(ctx, insCur, ws) { ConflictSource = MutationErrorSource.Database };
                    int? lastErr = null;
                    int okCount = 0;
                    foreach ((long id, string v, long _) in sRows.Where(r => r.G == group))
                    {
                        Assert.True(frame.AddNew().Succeeded);
                        frame.AssignNative(curT.Columns.Single(c => c.Name == "ID"), new NativeValue(NativeKind.Long) { Integer = id });
                        frame.AssignNative(curT.Columns.Single(c => c.Name == "V"), new NativeValue(NativeKind.Text) { Text = v });
                        frame.AssignNative(curT.Columns.Single(c => c.Name == "N"), new NativeValue(NativeKind.Long) { Integer = group });
                        UpdateOutcome o = frame.Update();
                        if (!o.Succeeded)
                        {
                            lastErr = o.Error?.Number;
                            Assert.True(frame.CancelUpdate().Succeeded);
                            if (failOnError)
                            {
                                break;
                            }
                        }
                        else
                        {
                            okCount++;
                        }
                    }
                    if (failOnError)
                    {
                        Assert.True(ws.Rollback().Succeeded);
                    }
                    Assert.True(stmt.Complete().Succeeded);
                    return (lastErr, okCount);
                }
            }

            // Call 154: INSERT INTO T SELECT ID, V FROM S WHERE G = 1 ORDER BY K (128) -> row 1 fails 3022 (0 bytes written).
            (int? err1, _) = RunBatchInsert(1, failOnError: true);
            Assert.Equal(3022, err1);

            // Call 155: INSERT INTO T SELECT ID, V FROM S WHERE G = 2 ORDER BY K (128) -> row 1 accepted, row 2 fails 3022 -> statement rollback.
            (int? err2, _) = RunBatchInsert(2, failOnError: true);
            Assert.Equal(3022, err2);

            // Call 157: G = 2 with Options = 0 -> skips ID=4 (3022) and commits ID=10 ('g2a') and ID=11 ('g2c').
            (int? err3, int committed3) = RunBatchInsert(2, failOnError: false);
            Assert.Equal(3022, err3);
            Assert.Equal(2, committed3);

            // Call 163: UPDATE T SET ID = ID + 1 (128) -> fails 3200 (FK child required on C) -> 0 bytes written.
            cache.NoteExtent(file.PageCount);
            (TableDefinition curT4, _) = LoadTable(cache, file.PageCount, "T");
            (TableEditContext ctx4, MutationSemantics sem4) = CreateContext(pgm0, cache, cat, file.PageCount, "T", curT4, tProps, allRels);
            using (sem4)
            using (StatementScope stmt4 = ws.BeginStatement(isInsertSelect: false))
            {
                Assert.Null(ws.BeginTrans());
                using var updCur = TableCursor.Open(new PageSource(cache, ws), D, curT4, file.PageCount, 1, out _)!;
                using var frame4 = new EditFrame(ctx4, updCur, ws) { ConflictSource = MutationErrorSource.Database };
                ColumnDescriptor idCol4 = curT4.Columns.Single(c => c.Name == "ID");
                Assert.Equal(MoveOutcome.Moved, updCur.MoveFirst());
                long curId = updCur.Read(idCol4).Value.Integer;
                Assert.True(frame4.Edit().Succeeded);
                frame4.AssignNative(idCol4, new NativeValue(NativeKind.Long) { Integer = curId + 1 });
                UpdateOutcome uo = frame4.Update();
                Assert.False(uo.Succeeded);
                Assert.Equal(3200, uo.Error?.Number);
                Assert.True(frame4.CancelUpdate().Succeeded);
                Assert.True(ws.Rollback().Succeeded);
                Assert.True(stmt4.Complete().Succeeded);
            }

            if (ws.NeedsCloseCommit(cache))
            {
                Assert.Equal(MutationOpen.None, ws.PublishCloseCommit(cache).Open);
            }
            byte[] actual = file.Snapshot();
            Assert.Equal(pgm1.Length, actual.Length);
            Assert.Equal(pgm1, actual);
        }

        // 2. pgg1 Ck: CHECK constraint CHK_V (V > 0) triggers 3317 (CheckConstraintViolated) on row 2 after row 1 succeeded -> rollback.
        byte[] pgg1 = ReadHandle(R68AdoxRelPath, "pgg1");
        using (var file = new MemoryDatabaseFile([.. pgg1], D.PageSize))
        {
            var cache = new PageCache(file, file.Incarnation, D.PageSize, 256);
            cache.NoteExtent(file.PageCount);
            CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out _, readProperties: true)!;
            (TableDefinition ckDef, PropertyBlob? ckProps) = LoadTable(cache, file.PageCount, "Ck");
            (TableEditContext ctx, MutationSemantics ckSem) = CreateContext(pgg1, cache, cat, file.PageCount, "Ck", ckDef, ckProps, []);
            using var ws = new TransactionCoordinator(new LockerId(1)) { Publisher = new MemoryTarget(file), Clock = static () => TimeSpan.Zero };

            using (ckSem)
            using (StatementScope stmt = ws.BeginStatement(isInsertSelect: true))
            {
                Assert.Null(ws.BeginTrans());
                using var cur = TableCursor.Open(new PageSource(cache, ws), D, ckDef, file.PageCount, 1, out _)!;
                using var frame = new EditFrame(ctx, cur, ws) { ConflictSource = MutationErrorSource.Database };
                Assert.True(frame.AddNew().Succeeded);
                frame.AssignNative(ckDef.Columns.Single(c => c.Name == "ID"), new NativeValue(NativeKind.Long) { Integer = 1 });
                frame.AssignNative(ckDef.Columns.Single(c => c.Name == "V"), new NativeValue(NativeKind.Long) { Integer = 10 });
                Assert.True(frame.Update().Succeeded);

                Assert.True(frame.AddNew().Succeeded);
                frame.AssignNative(ckDef.Columns.Single(c => c.Name == "ID"), new NativeValue(NativeKind.Long) { Integer = 2 });
                frame.AssignNative(ckDef.Columns.Single(c => c.Name == "V"), new NativeValue(NativeKind.Long) { Integer = -5 });
                UpdateOutcome o2 = frame.Update();
                Assert.False(o2.Succeeded);
                Assert.Equal(3317, o2.Error?.Number);
                Assert.True(frame.CancelUpdate().Succeeded);
                Assert.True(ws.Rollback().Succeeded);
                Assert.True(stmt.Complete().Succeeded);
            }

            // Confirm Ck still has 0 committed rows after rollback (reached TableDef.RowCount=1 persists per ACE rollback counter rule).
            using (var verifyCur = TableCursor.Open(new PageSource(cache), D, ckDef, file.PageCount, 1, out _))
            {
                Assert.NotNull(verifyCur);
                Assert.Equal(MoveOutcome.NoCurrentRecord, verifyCur!.MoveFirst());
            }

            // Call 149: Options=0 partial commit on Ck skips ID=2 (V=-5, 3317) and commits ID=1 (10) and ID=3 (30).
            cache.NoteExtent(file.PageCount);
            (TableDefinition ckDef2, _) = LoadTable(cache, file.PageCount, "Ck");
            (TableEditContext ctx2, MutationSemantics ckSem2) = CreateContext(pgg1, cache, cat, file.PageCount, "Ck", ckDef2, ckProps, []);
            using (ckSem2)
            using (StatementScope stmt2 = ws.BeginStatement(isInsertSelect: true))
            {
                using var cur2 = TableCursor.Open(new PageSource(cache, ws), D, ckDef2, file.PageCount, 1, out _)!;
                using var frame2 = new EditFrame(ctx2, cur2, ws) { ConflictSource = MutationErrorSource.Database };
                ColumnDescriptor idCol = ckDef2.Columns.Single(c => c.Name == "ID");
                ColumnDescriptor vCol = ckDef2.Columns.Single(c => c.Name == "V");
                (long Id, long V)[] srcRows = [(1, 10), (2, -5), (3, 30)];
                int committed = 0;
                foreach ((long idVal, long vVal) in srcRows)
                {
                    Assert.True(frame2.AddNew().Succeeded);
                    frame2.AssignNative(idCol, new NativeValue(NativeKind.Long) { Integer = idVal });
                    frame2.AssignNative(vCol, new NativeValue(NativeKind.Long) { Integer = vVal });
                    UpdateOutcome o = frame2.Update();
                    if (o.Succeeded)
                    {
                        committed++;
                    }
                    else
                    {
                        Assert.Equal(3317, o.Error?.Number);
                        Assert.True(frame2.CancelUpdate().Succeeded);
                    }
                }
                Assert.Equal(2, committed);
                Assert.True(stmt2.Complete().Succeeded);
            }

            cache.NoteExtent(file.PageCount);
            (TableDefinition ckDef3, _) = LoadTable(cache, file.PageCount, "Ck");
            using var scanCk = TableCursor.Open(new PageSource(cache), D, ckDef3, file.PageCount, 1, out _)!;
            var actualCk = new List<(long Id, long V)>();
            Assert.Equal(MoveOutcome.Moved, scanCk.MoveFirst());
            while (!scanCk.Eof)
            {
                actualCk.Add((scanCk.Read(ckDef3.Columns.Single(c => c.Name == "ID")).Value.Integer, scanCk.Read(ckDef3.Columns.Single(c => c.Name == "V")).Value.Integer));
                scanCk.MoveNext();
            }
            Assert.Equal([(1L, 10L), (3L, 30L)], actualCk);
        }
    }
}
