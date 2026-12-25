using System.Buffers.Binary;
using System.Text.Json;
using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Isam.Tests;

/// <summary>
/// Wave 188 Track 1 (<c>R-COMPLEX-1</c>, <c>R-SQL-2</c>, <c>R-REBUILD-1</c>):
/// kept-snapshot replay and negative-boundary proofs for
/// <c>evidence/r-q101-ready-gate/edit-complex-row-delete-accdb</c> (<c>c0d0f99ec8.a1</c>):
/// <list type="bullet">
///   <item>DAO dynaset <c>Delete</c> inside <c>BeginTrans</c> + <c>Rollback</c> (byte-identical 0-byte diff against <c>after-dao-rollback</c>)
///     and <c>CommitTrans</c> + autocommit table-type <c>Delete</c> (<c>after-dao-deletes</c>, 0 <see cref="NativeImageComparison"/> findings).</item>
///   <item>Filtered SQL <c>DELETE</c> single-row (<c>after-sql-single-delete</c>) and multi-row + unfiltered <c>DELETE FROM TAll</c>
///     (<c>after-sql-multi-and-all-delete</c>) across all 4 complex/VH backing types (<c>dbComplexText</c> 109, <c>dbComplexLong</c> 104,
///     <c>dbAttachment</c> 101, and <c>AppendOnly=True</c> VersionHistory <c>Memo</c> 12).</item>
///   <item><see cref="DatabaseCompactor.Compact"/> producing 0 <see cref="Inspector"/> problems and 0 <see cref="NativeImageComparison"/>
///     findings against <c>after-compact</c>.</item>
///   <item>Unrecorded neighbours (relationships, nested <c>Depth &gt; 1</c>, transactional table-type <c>Delete</c>,
///     explicit-txn SQL <c>DELETE</c>, direct <c>CompileDelete</c>/<c>CompileRelease</c>) stay refused by name.</item>
/// </list>
/// </summary>
public sealed class Wave188R101ComplexRowDeleteTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    [Fact]
    public void R_q101_complex_row_delete_replays_all_6_kept_snapshots_with_zero_findings()
    {
        Dictionary<string, byte[]> snaps = ReadAllDbSnapshots(
            "r-q101-ready-gate",
            "edit-complex-row-delete-accdb");

        byte[] beforeDeletes = snaps["before-deletes"];
        byte[] oracleAfterRollback = snaps["after-dao-rollback"];
        byte[] oracleAfterDaoDeletes = snaps["after-dao-deletes"];
        byte[] oracleAfterSqlSingle = snaps["after-sql-single-delete"];
        byte[] oracleAfterSqlMultiAll = snaps["after-sql-multi-and-all-delete"];
        byte[] oracleAfterCompact = snaps["after-compact"];

        Assert.Equal(beforeDeletes, oracleAfterRollback);
        Assert.Empty(Inspector.Inspect(beforeDeletes, D).Problems);

        byte[] working = (byte[])beforeDeletes.Clone();

        // Point 1: DAO BeginTrans -> dynaset Delete(ID=1) -> Rollback -> Close (byte-identical restoration).
        using (var s1 = new MemorySession(working))
        {
            Assert.Null(s1.Workspace.BeginTrans());
            (TableDefinition tDef, TableEditContext tCtx, MutationSemantics tSem) = s1.OpenTable("TMix");
            using (tSem)
            using (PopulationCursor dyn = PopulationCursor.Open(new PageSource(s1.Cache, s1.Workspace), D, tDef, s1.Pages, forwardOnly: false, out TraversalFailure? dynFail)!)
            {
                Assert.Null(dynFail);
                Assert.True(FindRowById(dyn, tDef, 1));
                using var frame = new EditFrame(tCtx, dyn, s1.Workspace);
                UpdateOutcome del = frame.Delete();
                Assert.True(del.Succeeded, del.Detail ?? del.Error?.ToString());
            }
            ResolutionOutcome rb = s1.Workspace.Rollback();
            Assert.True(rb.Succeeded, $"{rb.Error} {rb.Open} {rb.Detail}");
            s1.Close();
            working = s1.Snapshot();
        }
        Assert.Equal(oracleAfterRollback, working);
        AssertNativeImageMatched("after-dao-rollback", oracleAfterRollback, working);

        // Point 2: DAO BeginTrans -> dynaset Delete(ID=1) -> CommitTrans, then autocommit table-type Seek+Delete(ID=2) -> Close.
        using (var s2 = new MemorySession(working))
        {
            Assert.Null(s2.Workspace.BeginTrans());
            (TableDefinition tDef1, TableEditContext tCtx1, MutationSemantics tSem1) = s2.OpenTable("TMix");
            using (tSem1)
            using (PopulationCursor dyn = PopulationCursor.Open(new PageSource(s2.Cache, s2.Workspace), D, tDef1, s2.Pages, forwardOnly: false, out TraversalFailure? dynFail)!)
            {
                Assert.Null(dynFail);
                Assert.True(FindRowById(dyn, tDef1, 1));
                using var frame = new EditFrame(tCtx1, dyn, s2.Workspace);
                UpdateOutcome del = frame.Delete();
                Assert.True(del.Succeeded, del.Detail ?? del.Error?.ToString());
            }
            ResolutionOutcome cm = s2.Workspace.CommitTrans();
            Assert.True(cm.Succeeded, $"{cm.Error} {cm.Open} {cm.Detail}");

            (TableDefinition tDef2, TableEditContext tCtx2, MutationSemantics tSem2) = s2.OpenTable("TMix");
            using (tSem2)
            using (TableCursor tbl = TableCursor.Open(new PageSource(s2.Cache, s2.Workspace), D, tDef2, s2.Pages, 0, out TraversalFailure? tblFail)!)
            {
                Assert.Null(tblFail);
                Assert.Equal(IndexRefusal.None, tbl.SetIndex("PK_TMix"));
                Assert.Equal(IndexRefusal.None, tbl.Seek(SeekOperator.Equal, [new SeekKey(EntryKeys.ValueOf(new NativeValue(NativeKind.Long) { Integer = 2 })!.Value)], out bool found));
                Assert.True(found);
                using var frame = new EditFrame(tCtx2, tbl, s2.Workspace);
                UpdateOutcome del = frame.Delete();
                Assert.True(del.Succeeded, del.Detail ?? del.Error?.ToString());
            }
            s2.Close();
            working = s2.Snapshot();
        }
        Assert.Empty(Inspector.Inspect(working, D).Problems);
        AssertNativeImageMatched("after-dao-deletes", oracleAfterDaoDeletes, working);

        // Point 3: SQL single-row DELETE FROM TMix WHERE ID = 3 (dbFailOnError=128) -> Close.
        using (var s3 = new MemorySession(working))
        {
            (TableDefinition tDef, TableEditContext tCtx, MutationSemantics tSem) = s3.OpenTable("TMix");
            using (tSem)
            using (TableCursor cur = TableCursor.Open(new PageSource(s3.Cache, s3.Workspace), D, tDef, s3.Pages, 0, out _)!)
            {
                Assert.True(FindRowById(cur, tDef, 3));
                using var frame = new EditFrame(tCtx, cur, s3.Workspace) { ConflictSource = MutationErrorSource.Database };
                using StatementScope stmt = s3.Workspace.BeginStatement();
                UpdateOutcome del = frame.Delete();
                Assert.True(del.Succeeded, del.Detail ?? del.Error?.ToString());
                Assert.True(stmt.Complete().Succeeded);
            }
            s3.Close();
            working = s3.Snapshot();
        }
        Assert.Empty(Inspector.Inspect(working, D).Problems);
        AssertNativeImageMatched("after-sql-single-delete", oracleAfterSqlSingle, working);

        // Point 4: SQL multi-row DELETE FROM TMix WHERE ID IN (4, 5) (option=0), DELETE FROM TAll (option=0),
        // and DELETE FROM TAll (option=128, 0 rows) -> Close.
        using (var s4 = new MemorySession(working))
        {
            foreach (int targetId in new[] { 4, 5 })
            {
                (TableDefinition tDef, TableEditContext tCtx, MutationSemantics tSem) = s4.OpenTable("TMix");
                using (tSem)
                using (TableCursor cur = TableCursor.Open(new PageSource(s4.Cache, s4.Workspace), D, tDef, s4.Pages, 0, out _)!)
                {
                    Assert.True(FindRowById(cur, tDef, targetId));
                    using var frame = new EditFrame(tCtx, cur, s4.Workspace) { ConflictSource = MutationErrorSource.Database };
                    using StatementScope stmt = s4.Workspace.BeginStatement();
                    UpdateOutcome del = frame.Delete();
                    Assert.True(del.Succeeded, del.Detail ?? del.Error?.ToString());
                    Assert.True(stmt.Complete().Succeeded);
                }
            }

            // Unfiltered DELETE FROM TAll (option=0 -> 2 rows, then option=128 -> 0 rows).
            for (int pass = 0; pass < 2; pass++)
            {
                (TableDefinition tallDef, TableEditContext tallCtx, MutationSemantics tallSem) = s4.OpenTable("TAll");
                using (tallSem)
                using (TableCursor cur = TableCursor.Open(new PageSource(s4.Cache, s4.Workspace), D, tallDef, s4.Pages, 0, out _)!)
                {
                    using var frame = new EditFrame(tallCtx, cur, s4.Workspace) { ConflictSource = MutationErrorSource.Database };
                    using StatementScope stmt = s4.Workspace.BeginStatement();
                    UpdateOutcome delAll = frame.DeleteEveryRow(out int removed);
                    Assert.True(delAll.Succeeded, delAll.Detail ?? delAll.Error?.ToString());
                    Assert.Equal(pass == 0 ? 2 : 0, removed);
                    Assert.True(stmt.Complete().Succeeded);
                }
            }
            s4.Close();
            working = s4.Snapshot();
        }
        Assert.Empty(Inspector.Inspect(working, D).Problems);
        AssertNativeImageMatched("after-sql-multi-and-all-delete", oracleAfterSqlMultiAll, working);

        // Point 5: CompactDatabase matches oracle after-compact with 0 findings and 0 Inspector problems.
        CompactResult compacted = DatabaseCompactor.Compact(working, new CompactRequest(TargetFormat: FileFormat.Ace2007), D);
        Assert.True(compacted.Succeeded, $"{compacted.FailureKind} {compacted.NotModelledTag}: {compacted.Detail}");
        Assert.Empty(Inspector.Inspect(compacted.Image!, D).Problems);
        AssertNativeImageMatched("after-compact", oracleAfterCompact, compacted.Image!);
    }

    [Fact]
    public void R_q101_complex_row_delete_negative_boundaries_stay_refused_by_name()
    {
        Dictionary<string, byte[]> snaps = ReadAllDbSnapshots(
            "r-q101-ready-gate",
            "edit-complex-row-delete-accdb");
        byte[] beforeDeletes = snaps["before-deletes"];

        using var s = new MemorySession((byte[])beforeDeletes.Clone());
        (TableDefinition tDef, TableEditContext tCtx, MutationSemantics tSem) = s.OpenTable("TMix");
        using (tSem)
        {
            byte[] initial = s.Snapshot();
            using TableCursor cur = TableCursor.Open(new PageSource(s.Cache, s.Workspace), D, tDef, s.Pages, 0, out _)!;
            Assert.True(FindRowById(cur, tDef, 1));
            RowId firstRow = cur.CurrentRow!.Value;
            using var tblFrame = new EditFrame(tCtx, cur, s.Workspace);

            // 1. Nested BeginTrans (depth 2) dynaset Delete stays refused by name.
            using (PopulationCursor dyn = PopulationCursor.Open(new PageSource(s.Cache, s.Workspace), D, tDef, s.Pages, forwardOnly: false, out _)!)
            {
                Assert.True(FindRowById(dyn, tDef, 1));
                using var dynFrame = new EditFrame(tCtx, dyn, s.Workspace);
                Assert.Null(s.Workspace.BeginTrans());
                Assert.Null(s.Workspace.BeginTrans());
                try
                {
                    UpdateOutcome depth2 = dynFrame.Delete();
                    Assert.False(depth2.Succeeded);
                    Assert.Equal(MutationOpen.ColumnType, depth2.Open);
                    Assert.Contains("NotModelled.Edit.ComplexRowDelete", depth2.Detail, StringComparison.Ordinal);
                }
                finally
                {
                    Assert.True(s.Workspace.Rollback().Succeeded);
                    Assert.True(s.Workspace.Rollback().Succeeded);
                }
            }

            // 2. Transactional table-type (TableCursor) Delete (depth 1) stays refused by name.
            Assert.Null(s.Workspace.BeginTrans());
            try
            {
                UpdateOutcome txnTbl = tblFrame.Delete();
                Assert.False(txnTbl.Succeeded);
                Assert.Equal(MutationOpen.ColumnType, txnTbl.Open);
                Assert.Contains("NotModelled.Edit.ComplexRowDelete", txnTbl.Detail, StringComparison.Ordinal);

                // 3. Explicit-transaction SQL DELETE stays refused by name.
                using StatementScope stmt = s.Workspace.BeginStatement();
                UpdateOutcome txnSql = tblFrame.Delete();
                Assert.False(txnSql.Succeeded);
                Assert.Equal(MutationOpen.ColumnType, txnSql.Open);
                Assert.Contains("NotModelled.Edit.ComplexRowDelete", txnSql.Detail, StringComparison.Ordinal);
                stmt.Abort();

                // 4. Unfiltered DeleteEveryRow inside BeginTrans stays refused by name.
                using StatementScope stmtAll = s.Workspace.BeginStatement();
                UpdateOutcome txnAll = tblFrame.DeleteEveryRow(out int removed);
                Assert.False(txnAll.Succeeded);
                Assert.Equal(0, removed);
                Assert.Equal(MutationOpen.ColumnType, txnAll.Open);
                Assert.Contains("NotModelled.Edit.ComplexRowDelete", txnAll.Detail, StringComparison.Ordinal);
                stmtAll.Abort();
            }
            finally
            {
                Assert.True(s.Workspace.Rollback().Succeeded);
            }

            // 5. Unfiltered DeleteEveryRow outside statement stays refused by name.
            UpdateOutcome nonStmtAll = tblFrame.DeleteEveryRow(out int nonStmtRemoved);
            Assert.False(nonStmtAll.Succeeded);
            Assert.Equal(0, nonStmtRemoved);
            Assert.Equal(MutationOpen.ColumnType, nonStmtAll.Open);
            Assert.Contains("NotModelled.Edit.ComplexRowDelete", nonStmtAll.Detail, StringComparison.Ordinal);

            // 6. Direct RowWriter.CompileDelete / CompileRelease without allow flags stay refused.
            CompiledChange directDel = tCtx.Writer!.CompileDelete(tSem, firstRow);
            Assert.Null(directDel.Change);
            Assert.Contains("NotModelled.Edit.ComplexRowDelete", directDel.NotWritten, StringComparison.Ordinal);

            CompiledChange directRel = tCtx.Writer.CompileRelease(tSem, out int relRows);
            Assert.Null(directRel.Change);
            Assert.Equal(0, relRows);
            Assert.Contains("NotModelled.Edit.ComplexRowDelete", directRel.NotWritten, StringComparison.Ordinal);

            Assert.Equal(initial, s.Snapshot());
        }
    }

    private static bool FindRowById(IRecordCursor cur, TableDefinition def, int id)
    {
        ColumnDescriptor idCol = def.FindColumn("ID")!;
        for (MoveOutcome m = cur.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
        {
            FieldResult v = cur.Read(idCol);
            if (v.Succeeded && v.Value.Kind == NativeKind.Long && (int)v.Value.Integer == id)
            {
                return true;
            }
        }
        return false;
    }

    private static void AssertNativeImageMatched(string context, byte[] oracleImage, byte[] candidateImage)
    {
        NativeImageVerdict verdict = NativeImageComparison.Compare(oracleImage, candidateImage, D);
        Assert.True(
            verdict.Status == ComparisonStatus.Matched && verdict.Findings.Count == 0,
            $"{context}: NativeImageComparison {verdict.Status} ({verdict.Findings.Count} finding(s)): "
            + string.Join("; ", verdict.Findings.Take(10).Select(f => $"{f.View}/{f.Code}@{f.Path}: {f.Message}")));
    }

    private static Dictionary<string, byte[]> ReadAllDbSnapshots(string folder, string question)
    {
        string dir = Path.Combine(RepoRoot(), "evidence", folder, question);
        string recordPath = Directory.GetFiles(dir, "*.json").OrderBy(f => f, StringComparer.Ordinal).First();
        using FileStream stream = File.OpenRead(recordPath);
        using JsonDocument doc = JsonDocument.Parse(stream);
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        string? currentLabel = null;
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            string kind = ev.GetProperty("event").GetString()!;
            if (kind == "files")
            {
                currentLabel = ev.GetProperty("label").GetString()!;
            }
            else if (kind == "handle"
                && currentLabel is not null
                && ev.TryGetProperty("op", out JsonElement op) && op.GetString() == "read"
                && ev.TryGetProperty("bytes", out JsonElement bytesEl))
            {
                byte[] bytes = Convert.FromHexString(bytesEl.GetString()!);
                if (bytes.Length >= D.PageSize)
                {
                    result[currentLabel] = bytes;
                    currentLabel = null;
                }
            }
        }
        return result;
    }

    private static string RepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir, "evidence")) && Directory.Exists(Path.Combine(dir, "src")))
            {
                return dir;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        throw new InvalidOperationException("Repository root not found.");
    }

    private sealed class MemorySession : IPublicationTarget, IDisposable
    {
        private readonly MemoryDatabaseFile _file;

        public MemorySession(byte[] image)
        {
            _file = new MemoryDatabaseFile([.. image], D.PageSize);
            Cache = new PageCache(_file, _file.Incarnation, D.PageSize, 256);
            Pages = _file.PageCount;
            Workspace = new TransactionCoordinator(new LockerId(1))
            {
                Publisher = this,
                Clock = static () => TimeSpan.Zero,
            };
        }

        public PageCache Cache { get; }
        public TransactionCoordinator Workspace { get; }
        public ulong Pages { get; private set; }

        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            failure = null;
            return _file;
        }

        public (TableDefinition Table, TableEditContext Context, MutationSemantics Semantics) OpenTable(string name)
        {
            Pages = Math.Max(Pages, Cache.KnownExtentPages);
            CatalogSnapshot cat = CatalogBootstrap.Open(Cache, D, Pages, out CatalogFailure? catFail, readProperties: true)!;
            Assert.Null(catFail);
            CatalogEntry entry = cat.Entries.Single(e => e.ParentId == cat.TablesContainer && string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));
            var source = new PageSource(Cache, Workspace);
            TableDefSegmentView view = TableDefSegmentView.Open((uint)entry.Id, pg =>
            {
                using PagePin? pin = source.Pin(pg).Pin;
                return pin is null ? null : pin.Bytes.ToArray();
            }, D, 64, out string? vFail)!;
            Assert.Null(vFail);
            TableDefinition def = TableDefDecoder.Decode(view, (uint)entry.Id, D, out string? dFail)!;
            Assert.Null(dFail);
            PropertyBlob? blob = entry.Properties is { Length: > 0 } raw ? PropertyBlob.Read(raw, out _) : null;
            var binder = new ExpressionRuleBinder(new ExpressionContext(
                7177, TextCompareMode.Database, DatabaseCollation.For(NewDatabaseRequest.GeneralLegacySort), ExpressionUse.Query));
            MutationSemantics sem = MutationSemantics.Compile(entry.Name, def, blob, binder, D.IndexDescriptor);
            var ctx = new TableEditContext(
                sem,
                new StoredUniqueProbe(Cache, D, def, Pages),
                7177,
                hasRelationships: false,
                footprints: new TableFootprints(Cache, D, def, Pages));
            return (def, ctx, sem);
        }

        public void Close()
        {
            if (Workspace.NeedsCloseCommit(Cache))
            {
                (MutationOpen open, string? detail) = Workspace.PublishCloseCommit(Cache);
                Assert.Equal(MutationOpen.None, open);
                Assert.Null(detail);
            }
            Pages = _file.PageCount;
        }

        public byte[] Snapshot() => _file.Snapshot();

        public void Dispose()
        {
            _file.Dispose();
        }
    }
}
