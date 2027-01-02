using System.Diagnostics;
using System.Runtime.InteropServices;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Foundation;
using CalcDb.Foundation.Diagnostics;
using CalcDb.Sql;
using CalcDb.Sql.Planning;
using CalcDb.Sql.Spill;
using CalcDb.Values;
using Xunit.Abstractions;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave W226 Phase L1B COM Performance Tails tests (<c>II-15</c>, <c>W-08</c>, <c>W-14</c>, <c>T-OBJ-75</c>,
/// <c>T-INT-63</c>; <c>docs/work/perf-v1.3.1-baseline.md</c> §7 &amp; <c>docs/work/v1.4.2-plan.md</c>;
/// <c>evidence/r-q124-getrows-ceiling/</c>, <c>evidence/r-q127-dao-ado-cursor/</c>):
/// <list type="bullet">
/// <item><b>Target 1 (<c>qdf-param-loop-1000</c>):</b> Deferred <c>ReadOnlyFirstView</c> overlay on uncontested
/// read-only ORDER BY snapshots, <c>HasAnyPendingExternalPages</c> / initial raw page-0 snapshot in
/// <c>ComDatabaseSession</c>, shared <c>ConnectionPointHub.Empty</c>, value-type <c>SelectKeysetState</c>, and
/// cached <c>PreboundSelectMetadata</c> (derived specs, stand column, field names) — cutting per-iteration
/// <c>Q_ByCategory</c> allocations from ~192 KB/iter to ~21 KB/iter (&lt; 60 KB/iter) while preserving exact
/// <c>ReadOnlyFirstView</c> isolation, schema invalidation, and transaction rollback visibility.</item>
/// <item><b>Target 2 (<c>sql-dynaset-getrows-uptime-100k</c>):</b> Direct 2D <c>SAFEARRAY</c> and pooled chunk-span
/// <c>ExecuteDirectBaseGetRows</c> with zero-<c>CallResult</c> <c>DaoFieldValueCodec.TryReadSelectBaseColumnDirect</c>,
/// batched cursor-state updates, and elimination of phantom <c>DiskPage0Differs</c> <c>RefreshFromDisk</c> after
/// <c>dbPageTimeout</c> uptime — preserving exact parity across ACCDB &amp; Jet 4 MDB, partial chunks, interleaved
/// movement, bookmarks, sibling delete/update, <c>Decimal(38)</c>, <c>dbSeeChanges</c>, <c>r-q124</c>, and
/// <c>r-q127</c>.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave226ComPerfTailsTests(ITestOutputHelper output) : ComManagedTestBase
{
    private const int DbFailOnError = 128;
    private const int DbSeeChanges = 512;

    // =========================================================================
    // Target 1: QueryDef parameterized loop allocation budget, parity,
    //           ReadOnlyFirstView isolation, schema invalidation & rollback
    // =========================================================================

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void QdfParamLoop_1000_iters_low_alloc_both_ReadOnly_and_ReadWrite_with_exact_parity(bool readOnly)
    {
        string dbPath = CreateFreshDatabase($"w226-qdf-ro-{readOnly}.accdb", DbVersion120);
        SeedQdfItemsDatabase(dbPath);

        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = OpenDaoPath(dbPath, exclusive: false, readOnly: readOnly, engine: eng);
        try
        {
            DispatchObject qdefs = Recover<DispatchObject>(Ok(Get(db, "QueryDefs")));
            QueryDefObject qdf = (QueryDefObject)Item(qdefs, "Q_ByCategory");

            int baselineViews = db.Session.Cache.CaptureRetentionAccounting().RegisteredViews;

            // Warm 2 iterations to prime PreparedPlanCache, QueryDef prebound metadata, and ReadOnlyFirstView.
            for (int w = 1; w <= 2; w++)
            {
                DispatchObject prmsW = Recover<DispatchObject>(Ok(Get(qdf, "Parameters")));
                DispatchObject prmW = Item(prmsW, 0);
                Ok(Put(prmW, "Value", w));
                SelectRecordsetObject rsW = Recover<SelectRecordsetObject>(Ok(Method(qdf, "OpenRecordset", DbOpenSnapshot)));
                using (OwnedVariant gw = TakeArray(Ok(Method(rsW, "GetRows", 100))))
                {
                    Assert.Equal([(0, 3), (0, 20)], SafeArrays.Shape(gw.Pointer->Pointer));
                }
                Ok(Method(rsW, "Close"));
            }

            int expectedViewsAfterWarm = readOnly ? baselineViews + 1 : baselineViews;
            Assert.Equal(expectedViewsAfterWarm, db.Session.Cache.CaptureRetentionAccounting().RegisteredViews);

            PreparedPlanCache cache = db.Session.PlanCache;
            long hitsBefore = cache.Hits;
            long missesBefore = cache.Misses;
            long rbBefore = CostCounters.Current.RowBinds;
            long fdBefore = CostCounters.Current.FieldDecodes;

            long totalRows = 0;
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            var sw = Stopwatch.StartNew();

            for (int cat = 1; cat <= 1000; cat++)
            {
                DispatchObject prms = Recover<DispatchObject>(Ok(Get(qdf, "Parameters")));
                DispatchObject prm = Item(prms, 0);
                Ok(Put(prm, "Value", cat));
                SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(qdf, "OpenRecordset", DbOpenSnapshot)));
                using (OwnedVariant grid = TakeArray(Ok(Method(rs, "GetRows", 100))))
                {
                    nint psa = grid.Pointer->Pointer;
                    Assert.Equal([(0, 3), (0, 20)], SafeArrays.Shape(psa));
                    NativeVariant* basePtr = (NativeVariant*)SafeArrays.ElementPointer(psa, 0, 0);
                    int expectedFirstId = ((cat - 1) * 20) + 1;
                    Assert.Equal(expectedFirstId, (int)basePtr[0].Int64);
                    Assert.Equal(expectedFirstId + 19, (int)basePtr[(19 * 3) + 0].Int64);
                    Assert.Equal("C1", Marshal.PtrToStringBSTR(basePtr[2].Pointer));
                    totalRows += 20;
                }
                Ok(Method(rs, "Close"));
            }

            sw.Stop();
            long allocBytes = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
            double kbPerIter = allocBytes / 1000.0 / 1024.0;
            long rbDelta = CostCounters.Current.RowBinds - rbBefore;
            long fdDelta = CostCounters.Current.FieldDecodes - fdBefore;

            output.WriteLine(
                $"W226 qdf-param-loop-1000 (readOnly={readOnly}): elapsed={sw.ElapsedMilliseconds} ms, " +
                $"totalAlloc={allocBytes / (1024.0 * 1024.0):F2} MB ({kbPerIter:F2} KB/iter), " +
                $"rowBinds={rbDelta / 1000.0:F1}/iter, fieldDecodes={fdDelta / 1000.0:F1}/iter");

            Assert.Equal(20_000, totalRows);
            Assert.Equal(missesBefore, cache.Misses);
            Assert.Equal(hitsBefore + 1000, cache.Hits);
            // Deferred ReadOnlyFirstView overlay eliminates double row binds (80 -> 40/iter).
            Assert.Equal(40_000L, rbDelta);
            Assert.Equal(80_000L, fdDelta);
            // Must remain well under the < 60 KB/iter target (measured ~21 KB/iter Release, ~25 KB/iter Debug).
            Assert.True(kbPerIter < 45.0, $"Expected < 45 KB/iter managed allocations (readOnly={readOnly}), got {kbPerIter:F2} KB/iter");
            // ReadView retention must never leak across 1,000 opens/closes.
            Assert.Equal(expectedViewsAfterWarm, db.Session.Cache.CaptureRetentionAccounting().RegisteredViews);
        }
        finally
        {
            Ok(Method(db, "Close"));
        }
    }

    [Fact]
    public void ReadOnlyFirstView_deferred_overlay_preserves_isolation_across_peer_writes_Requery_and_Close()
    {
        string dbPath = CreateFreshDatabase("w226-rofirst-isolation.accdb", DbVersion120);
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject seed = OpenDaoPath(dbPath, exclusive: false, readOnly: false, engine: eng);
        try
        {
            Ok(Method(seed, "Execute", "CREATE TABLE T (Id LONG CONSTRAINT PK_T PRIMARY KEY, V LONG, Tag TEXT(16))", DbFailOnError));
            for (int i = 1; i <= 5; i++)
            {
                Ok(Method(seed, "Execute", $"INSERT INTO T VALUES ({i}, {i * 10}, 'Init-{i}')", DbFailOnError));
            }
            Ok(Method(seed, "CreateQueryDef", "Q_T", "PARAMETERS pMin Long; SELECT Id, V, Tag FROM T WHERE Id >= [pMin] ORDER BY Id;"));
        }
        finally
        {
            Ok(Method(seed, "Close"));
        }

        // Open dbRo FIRST so ReadOnlyFirstView is registered at S0, then open peer dbRw on the shared session.
        DatabaseObject dbRo = OpenDaoPath(dbPath, exclusive: false, readOnly: true, engine: eng);
        DatabaseObject dbRw = OpenDaoPath(dbPath, exclusive: false, readOnly: false, engine: eng);
        try
        {
            int viewsBefore = dbRo.Session.Cache.CaptureRetentionAccounting().RegisteredViews;
            DispatchObject qdefs = Recover<DispatchObject>(Ok(Get(dbRo, "QueryDefs")));
            QueryDefObject qdf = (QueryDefObject)Item(qdefs, "Q_T");
            DispatchObject p0 = Item(Recover<DispatchObject>(Ok(Get(qdf, "Parameters"))), 0);
            Ok(Put(p0, "Value", 1));

            // 1. Open snapshot BEFORE any peer write -> borrows ReadOnlyFirstView without creating PrivateOverlay.
            SelectRecordsetObject snap1 = Recover<SelectRecordsetObject>(Ok(Method(qdf, "OpenRecordset", DbOpenSnapshot)));
            Assert.Equal(viewsBefore + 1, dbRo.Session.Cache.CaptureRetentionAccounting().RegisteredViews);

            // Read row 0 on uncontested fast path.
            Assert.Equal(1, Int32Value(Ok(Get(snap1, "Collect", 0))));
            Assert.Equal(10, Int32Value(Ok(Get(snap1, "Collect", "V"))));
            Assert.Equal("Init-1", TextValue(Ok(Get(snap1, "Collect", "Tag"))));

            // 2. Peer dbRw commits UPDATE and DELETE (advancing PublishedSerial beyond ReadOnlyFirstView.Serial).
            Ok(Method(dbRw, "Execute", "UPDATE T SET V = 999, Tag = 'MUT' WHERE Id = 1", DbFailOnError));
            Ok(Method(dbRw, "Execute", "DELETE FROM T WHERE Id = 2", DbFailOnError));

            // 3. snap1 MUST lazily materialize its isolated overlay over borrowed ReadOnlyFirstView and keep pre-commit values!
            Assert.Equal(10, Int32Value(Ok(Get(snap1, "Collect", "V"))));
            Assert.Equal("Init-1", TextValue(Ok(Get(snap1, "Collect", "Tag"))));

            Ok(Method(snap1, "FindFirst", "V = 20"));
            Assert.False(BoolValue(Ok(Get(snap1, "NoMatch"))));
            Assert.Equal(2, Int32Value(Ok(Get(snap1, "Collect", "Id"))));
            Assert.Equal("Init-2", TextValue(Ok(Get(snap1, "Collect", "Tag"))));

            Ok(Method(snap1, "MoveFirst"));
            using (OwnedVariant grid1 = TakeArray(Ok(Method(snap1, "GetRows", 10))))
            {
                nint psa = grid1.Pointer->Pointer;
                Assert.Equal([(0, 3), (0, 5)], SafeArrays.Shape(psa));
                NativeVariant* basePtr = (NativeVariant*)SafeArrays.ElementPointer(psa, 0, 0);
                Assert.Equal(10, (int)basePtr[(0 * 3) + 1].Int64);
                Assert.Equal("Init-1", Marshal.PtrToStringBSTR(basePtr[(0 * 3) + 2].Pointer));
                Assert.Equal(20, (int)basePtr[(1 * 3) + 1].Int64);
                Assert.Equal("Init-2", Marshal.PtrToStringBSTR(basePtr[(1 * 3) + 2].Pointer));
            }

            // 4. Closing snap1 must NOT dispose dbRo's owned ReadOnlyFirstView!
            Ok(Method(snap1, "Close"));
            Assert.Equal(viewsBefore + 1, dbRo.Session.Cache.CaptureRetentionAccounting().RegisteredViews);

            // 5. Opening a SECOND snapshot after dbRw committed MUST still see ReadOnlyFirstView (5 pre-commit rows),
            //    and calling Requery() refreshes cleanly to post-commit state (4 rows, Id=1 has V=999).
            SelectRecordsetObject snap2 = Recover<SelectRecordsetObject>(Ok(Method(qdf, "OpenRecordset", DbOpenSnapshot)));
            try
            {
                using (OwnedVariant grid2 = TakeArray(Ok(Method(snap2, "GetRows", 10))))
                {
                    Assert.Equal([(0, 3), (0, 5)], SafeArrays.Shape(grid2.Pointer->Pointer));
                    NativeVariant* basePtr = (NativeVariant*)SafeArrays.ElementPointer(grid2.Pointer->Pointer, 0, 0);
                    Assert.Equal(10, (int)basePtr[(0 * 3) + 1].Int64);
                }

                Ok(Method(snap2, "Requery"));
                using (OwnedVariant grid3 = TakeArray(Ok(Method(snap2, "GetRows", 10))))
                {
                    Assert.Equal([(0, 3), (0, 4)], SafeArrays.Shape(grid3.Pointer->Pointer));
                    NativeVariant* basePtr = (NativeVariant*)SafeArrays.ElementPointer(grid3.Pointer->Pointer, 0, 0);
                    Assert.Equal(1, (int)basePtr[(0 * 3) + 0].Int64);
                    Assert.Equal(999, (int)basePtr[(0 * 3) + 1].Int64);
                    Assert.Equal("MUT", Marshal.PtrToStringBSTR(basePtr[(0 * 3) + 2].Pointer));
                }
            }
            finally
            {
                Ok(Method(snap2, "Close"));
            }
            Assert.Equal(viewsBefore + 1, dbRo.Session.Cache.CaptureRetentionAccounting().RegisteredViews);
        }
        finally
        {
            Ok(Method(dbRw, "Close"));
            Ok(Method(dbRo, "Close"));
        }
    }

    [Fact]
    public void QueryDef_prebound_metadata_invalidates_on_SQL_rewrite_DDL_and_respects_transaction_rollback()
    {
        string dbPath = CreateFreshDatabase("w226-qdf-schema-txn.accdb", DbVersion120);
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = OpenDaoPath(dbPath, exclusive: false, readOnly: false, engine: eng);
        try
        {
            Ok(Method(db, "Execute", "CREATE TABLE S (Id LONG CONSTRAINT PK_S PRIMARY KEY, V LONG, Label TEXT(20))", DbFailOnError));
            Ok(Method(db, "Execute", "INSERT INTO S VALUES (1, 100, 'One')", DbFailOnError));
            Ok(Method(db, "Execute", "INSERT INTO S VALUES (2, 200, 'Two')", DbFailOnError));

            Ok(Method(
                db,
                "CreateQueryDef",
                "Q_S",
                "PARAMETERS pId Long; SELECT Id, V FROM S WHERE Id = [pId] ORDER BY Id;"));
            // Close and reopen after CreateQueryDef so the deferred catalog commit flushes before BeginTrans.
            Ok(Method(db, "Close"));
            db = OpenDaoPath(dbPath, exclusive: false, readOnly: false, engine: eng);
            QueryDefObject qdf = (QueryDefObject)Item(Recover<DispatchObject>(Ok(Get(db, "QueryDefs"))), "Q_S");
            DispatchObject p0 = Item(Recover<DispatchObject>(Ok(Get(qdf, "Parameters"))), 0);
            Ok(Put(p0, "Value", 1));

            // 1. Prime cached PreboundSelectMetadata (FieldNames, FastScalarStandCol, DerivedSpec).
            SelectRecordsetObject rs1 = Recover<SelectRecordsetObject>(Ok(Method(qdf, "OpenRecordset", DbOpenSnapshot)));
            Assert.Equal(2, (short)Ok(Get(Recover<DispatchObject>(Ok(Get(rs1, "Fields"))), "Count")).Scalar.Int64);
            Assert.Equal(100, Int32Value(Ok(Get(rs1, "Collect", "V"))));
            Ok(Method(rs1, "Close"));

            // 2. Transaction visibility + rollback safety.
            Ok(Method(db.Workspace, "BeginTrans"));
            Ok(Method(db, "Execute", "UPDATE S SET V = 777 WHERE Id = 1", DbFailOnError));
            SelectRecordsetObject rsTxn = Recover<SelectRecordsetObject>(Ok(Method(qdf, "OpenRecordset", DbOpenSnapshot)));
            Assert.Equal(777, Int32Value(Ok(Get(rsTxn, "Collect", "V"))));
            Ok(Method(rsTxn, "Close"));
            Ok(Method(db.Workspace, "Rollback"));

            SelectRecordsetObject rsAfterRb = Recover<SelectRecordsetObject>(Ok(Method(qdf, "OpenRecordset", DbOpenSnapshot)));
            Assert.Equal(100, Int32Value(Ok(Get(rsAfterRb, "Collect", "V"))));
            Ok(Method(rsAfterRb, "Close"));

            // 3. Schema DDL (ALTER TABLE ADD COLUMN) + QueryDef.SQL rewrite invalidates cached PreboundSelectMetadata cleanly.
            Ok(Method(db, "Execute", "ALTER TABLE S ADD COLUMN Extra LONG", DbFailOnError));
            Ok(Method(db, "Execute", "UPDATE S SET Extra = 55 WHERE Id = 1", DbFailOnError));
            Ok(Put(qdf, "SQL", "PARAMETERS pId Long; SELECT Label, Extra, Id FROM S WHERE Id = [pId] ORDER BY Id;"));

            // Re-read parameter after SQL rewrite and verify new column order, cached FieldNames, and FastScalarStandCol.
            DispatchObject p0After = Item(Recover<DispatchObject>(Ok(Get(qdf, "Parameters"))), 0);
            Ok(Put(p0After, "Value", 1));
            SelectRecordsetObject rs2 = Recover<SelectRecordsetObject>(Ok(Method(qdf, "OpenRecordset", DbOpenSnapshot)));
            try
            {
                Assert.Equal("One", TextValue(Ok(Get(rs2, "Collect", "Label"))));
                Assert.Equal(55, Int32Value(Ok(Get(rs2, "Collect", "Extra"))));
                using OwnedVariant grid = TakeArray(Ok(Method(rs2, "GetRows", 5)));
                Assert.Equal([(0, 3), (0, 1)], SafeArrays.Shape(grid.Pointer->Pointer));
                NativeVariant* basePtr = (NativeVariant*)SafeArrays.ElementPointer(grid.Pointer->Pointer, 0, 0);
                Assert.Equal("One", Marshal.PtrToStringBSTR(basePtr[0].Pointer));
                Assert.Equal(55, (int)basePtr[1].Int64);
                Assert.Equal(1, (int)basePtr[2].Int64);
            }
            finally
            {
                Ok(Method(rs2, "Close"));
            }
        }
        finally
        {
            Ok(Method(db, "Close"));
        }
    }

    // =========================================================================
    // Target 2: Single-table Dynaset & Snapshot Direct GetRows parity
    //           (ACCDB & Jet 4 MDB, partial chunks, bookmarks, delete/update,
    //            uptime PageTimeout, Decimal(38), dbSeeChanges, r-q124, r-q127)
    // =========================================================================

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DirectBaseGetRows_wide_multitype_Dynaset_and_Snapshot_parity_chunks_bookmarks_and_rq124_rq127(bool mdb)
    {
        string dbPath = CreateFreshDatabase(mdb ? "w226-wide.mdb" : "w226-wide.accdb", mdb ? DbVersion40 : DbVersion120);
        SeedWideMultiTypeTable(dbPath, rowCount: 650, mdb);

        const string sql = "SELECT Id, I4, Dbl, Cur, Dt, Txt1, Txt2, OptLong, OptTxt, Flag FROM WideW226";
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = OpenDaoPath(dbPath, exclusive: false, readOnly: false, engine: eng);
        try
        {
            // Clean DB after PageTimeout window must NOT trigger phantom DiskPage0Differs RefreshFromDisk!
            Thread.Sleep(30);
            Assert.False(db.Session.IsPageTimeoutExpired(10), $"Clean {(mdb ? "MDB" : "ACCDB")} must not trigger phantom PageTimeout refresh.");

            foreach (int rsType in new[] { DbOpenDynaset, DbOpenSnapshot })
            {
                // 1. Full MoveLast -> RecordCount -> MoveFirst -> GetRows(650) (Direct 2D SAFEARRAY path).
                SelectRecordsetObject rsFull = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", sql, rsType)));
                try
                {
                    Ok(Method(rsFull, "MoveLast"));
                    Assert.Equal(650, Int32Value(Ok(Get(rsFull, "RecordCount"))));
                    Ok(Method(rsFull, "MoveFirst"));

                    long fdBefore = CostCounters.Current.FieldDecodes;
                    long allocBefore = GC.GetAllocatedBytesForCurrentThread();
                    using (OwnedVariant grid = TakeArray(Ok(Method(rsFull, "GetRows", 650))))
                    {
                        long fdDelta = CostCounters.Current.FieldDecodes - fdBefore;
                        long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
                        Assert.Equal(650 * 10L, fdDelta);
                        // Direct SAFEARRAY path allocates near-zero managed heap bytes.
                        Assert.True(allocDelta < 16_384, $"Expected < 16 KB managed alloc in Direct GetRows, got {allocDelta} B");
                        VerifyWideGrid(grid.Pointer->Pointer, expectedRows: 650);
                    }

                    Assert.True(BoolValue(Ok(Get(rsFull, "EOF"))));
                    // r-q127: Collect(0) at EOF fails DAO 3021 from DAO.Recordset without IErrorInfo.
                    AssertDaoFailure(Get(rsFull, "Collect", 0), 3021, "DAO.Recordset", DaoErrors.NoCurrentRecord, publishesErrorInfo: false);

                    // r-q124: 3035 ceiling still precedes EOF 3021.
                    int nMax10 = (int)(uint.MaxValue / (10L * 24L));
                    AssertDaoFailure(Method(rsFull, "GetRows", nMax10 + 1), 3035, "DAO.Recordset", DaoErrors.SystemResourceExceeded, publishesErrorInfo: false);
                    AssertDaoFailure(Method(rsFull, "GetRows", 1), 3021, "DAO.Recordset", DaoErrors.NoCurrentRecord, publishesErrorInfo: false);

                    // MoveFirst after full GetRows restores Collect & bookmarks cleanly.
                    Ok(Method(rsFull, "MoveFirst"));
                    int firstId = Int32Value(Ok(Get(rsFull, "Collect", 0)));
                    Assert.Equal($"A-{firstId:D4}", TextValue(Ok(Get(rsFull, "Collect", "Txt1"))));
                }
                finally
                {
                    Ok(Method(rsFull, "Close"));
                }

                // 2. Streaming partial chunks (WITHOUT MoveLast first -> exercises chunk-span DaoGetRowsBuffer path!)
                //    interleaved with MoveNext, Bookmark save/restore, and MovePrevious.
                SelectRecordsetObject rsChunk = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", sql + " ORDER BY Id", rsType)));
                try
                {
                    // Chunk 1: rows 1..17
                    using (OwnedVariant g1 = TakeArray(Ok(Method(rsChunk, "GetRows", 17))))
                    {
                        VerifyOrderedWideGrid(g1.Pointer->Pointer, startId: 1, expectedRows: 17);
                    }
                    // Cursor now stands on row 18.
                    Assert.Equal(18, Int32Value(Ok(Get(rsChunk, "Collect", "Id"))));
                    Assert.Equal(17, Int32Value(Ok(Get(rsChunk, "AbsolutePosition"))));

                    // Save bookmark on row 18 (Dynaset supports arbitrary intermediate bookmarks), MoveNext to row 19, then GetRows(33) -> rows 19..51.
                    byte[]? bm18 = rsType == DbOpenDynaset ? BookmarkBytes(Ok(Get(rsChunk, "Bookmark"))) : null;
                    Ok(Method(rsChunk, "MoveNext"));
                    Assert.Equal(19, Int32Value(Ok(Get(rsChunk, "Collect", "Id"))));

                    using (OwnedVariant g2 = TakeArray(Ok(Method(rsChunk, "GetRows", 33))))
                    {
                        VerifyOrderedWideGrid(g2.Pointer->Pointer, startId: 19, expectedRows: 33);
                    }
                    // Cursor now stands on row 52.
                    Assert.Equal(52, Int32Value(Ok(Get(rsChunk, "Collect", "Id"))));

                    // Restore bookmark to row 18 and read 5 rows (18..22) on Dynaset.
                    if (bm18 is not null)
                    {
                        Ok(Put(rsChunk, "Bookmark", bm18));
                        Assert.Equal(18, Int32Value(Ok(Get(rsChunk, "Collect", "Id"))));
                        using (OwnedVariant g3 = TakeArray(Ok(Method(rsChunk, "GetRows", 5))))
                        {
                            VerifyOrderedWideGrid(g3.Pointer->Pointer, startId: 18, expectedRows: 5);
                        }
                        Assert.Equal(23, Int32Value(Ok(Get(rsChunk, "Collect", "Id"))));
                    }

                    // Move to row 648 and request more rows than remain (10) -> returns 3 rows (648..650) and hits EOF.
                    Ok(Method(rsChunk, "MoveLast"));
                    Ok(Method(rsChunk, "Move", -2));
                    Assert.Equal(648, Int32Value(Ok(Get(rsChunk, "Collect", "Id"))));
                    using (OwnedVariant gTail = TakeArray(Ok(Method(rsChunk, "GetRows", 10))))
                    {
                        VerifyOrderedWideGrid(gTail.Pointer->Pointer, startId: 648, expectedRows: 3);
                    }
                    Assert.True(BoolValue(Ok(Get(rsChunk, "EOF"))));
                }
                finally
                {
                    Ok(Method(rsChunk, "Close"));
                }
            }
        }
        finally
        {
            Ok(Method(db, "Close"));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DirectBaseGetRows_Dynaset_handles_sibling_delete_row0_and_later_row_and_live_update_visibility(bool mdb)
    {
        string dbPath = CreateFreshDatabase(mdb ? "w226-dyn-del.mdb" : "w226-dyn-del.accdb", mdb ? DbVersion40 : DbVersion120);
        SeedWideMultiTypeTable(dbPath, rowCount: 10, mdb);

        const string sql = "SELECT Id, I4, Txt1 FROM WideW226 ORDER BY Id";
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = OpenDaoPath(dbPath, exclusive: false, readOnly: false, engine: eng);
        try
        {
            // 1. Sibling DELETE of later row (Id=3) + sibling UPDATE of live row (Id=4) after MoveLast -> Direct SAFEARRAY shrink path!
            SelectRecordsetObject dyn = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", sql, DbOpenDynaset)));
            try
            {
                Ok(Method(dyn, "MoveLast"));
                Assert.Equal(10, Int32Value(Ok(Get(dyn, "RecordCount"))));
                Ok(Method(dyn, "MoveFirst"));

                Ok(Method(db, "Execute", "DELETE FROM WideW226 WHERE Id = 3", DbFailOnError));
                Ok(Method(db, "Execute", "UPDATE WideW226 SET I4 = 9999, Txt1 = 'UPDATED' WHERE Id = 4", DbFailOnError));

                using (OwnedVariant grid = TakeArray(Ok(Method(dyn, "GetRows", 10))))
                {
                    nint psa = grid.Pointer->Pointer;
                    Assert.Equal([(0, 3), (0, 9)], SafeArrays.Shape(psa));
                    NativeVariant* basePtr = (NativeVariant*)SafeArrays.ElementPointer(psa, 0, 0);
                    int[] expectedIds = [1, 2, 4, 5, 6, 7, 8, 9, 10];
                    for (int r = 0; r < expectedIds.Length; r++)
                    {
                        Assert.Equal(expectedIds[r], (int)basePtr[(r * 3) + 0].Int64);
                    }
                    // Row index 2 is Id=4 -> sees live sibling UPDATE!
                    Assert.Equal(9999, (int)basePtr[(2 * 3) + 1].Int64);
                    Assert.Equal("UPDATED", Marshal.PtrToStringBSTR(basePtr[(2 * 3) + 2].Pointer));
                }
                Assert.True(BoolValue(Ok(Get(dyn, "EOF"))));
            }
            finally
            {
                Ok(Method(dyn, "Close"));
            }

            // 2. Sibling DELETE of current row 0 -> returns degenerate [0+0, 0+3] leaving BOF/EOF False!
            SelectRecordsetObject dynRow0 = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", sql, DbOpenDynaset)));
            try
            {
                Ok(Method(dynRow0, "MoveLast"));
                Ok(Method(dynRow0, "MoveFirst"));
                Ok(Method(db, "Execute", "DELETE FROM WideW226 WHERE Id = 1", DbFailOnError));

                using (OwnedVariant emptyGrid = TakeArray(Ok(Method(dynRow0, "GetRows", 5))))
                {
                    Assert.Equal([(0, 0), (0, 3)], SafeArrays.Shape(emptyGrid.Pointer->Pointer));
                }
                Assert.False(BoolValue(Ok(Get(dynRow0, "BOF"))));
                Assert.False(BoolValue(Ok(Get(dynRow0, "EOF"))));
            }
            finally
            {
                Ok(Method(dynRow0, "Close"));
            }
        }
        finally
        {
            Ok(Method(db, "Close"));
        }
    }

    [Fact]
    public void DirectBaseGetRows_preserves_Decimal38_dbSeeChanges_and_rq124_unshrunk_boundary()
    {
        string dbPath = CreateFreshDatabase("w226-direct-edges.accdb", DbVersion120);
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = OpenDaoPath(dbPath, exclusive: false, readOnly: false, engine: eng);
        try
        {
            Ok(Method(db, "Execute", "CREATE TABLE EdgeD (Id LONG CONSTRAINT PK_EdgeD PRIMARY KEY, Txt TEXT(20))", DbFailOnError));
            DispatchObject td = Item(Recover<DispatchObject>(Ok(Get(db, "TableDefs"))), "EdgeD");
            DispatchObject tdFields = Recover<DispatchObject>(Ok(Get(td, "Fields")));
            DispatchObject decField = Recover<DispatchObject>(Ok(Method(td, "CreateField", "Dec38", 20)));
            Ok(Method(tdFields, "Append", decField));
            Ok(Method(db, "Close"));
            db = OpenDaoPath(dbPath, exclusive: false, readOnly: false, engine: eng);

            Ok(Method(db, "Execute", "INSERT INTO EdgeD (Id, Txt, Dec38) VALUES (1, 'Row1', NULL)", DbFailOnError));
            Ok(Method(db, "Execute", "INSERT INTO EdgeD (Id, Txt, Dec38) VALUES (2, 'Row2', 12345)", DbFailOnError));
            Ok(Method(db, "Execute", "INSERT INTO EdgeD (Id, Txt, Dec38) VALUES (3, 'Row3', NULL)", DbFailOnError));

            // 1. Decimal(38) on row 1 (index 1) stops cleanly after row 0 without leaking Row2's BSTR!
            SelectRecordsetObject rsDec = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT Id, Txt, Dec38 FROM EdgeD ORDER BY Id", DbOpenDynaset)));
            try
            {
                Ok(Method(rsDec, "MoveLast"));
                Ok(Method(rsDec, "MoveFirst"));
                using (OwnedVariant grid = TakeArray(Ok(Method(rsDec, "GetRows", 3))))
                {
                    Assert.Equal([(0, 3), (0, 1)], SafeArrays.Shape(grid.Pointer->Pointer));
                    NativeVariant* basePtr = (NativeVariant*)SafeArrays.ElementPointer(grid.Pointer->Pointer, 0, 0);
                    Assert.Equal(1, (int)basePtr[0].Int64);
                    Assert.Equal("Row1", Marshal.PtrToStringBSTR(basePtr[1].Pointer));
                    Assert.Equal((ushort)VarType.Null, basePtr[2].Vt);
                }
                // Cursor stays positioned on failing row 2 (Id=2), EOF=False.
                Assert.False(BoolValue(Ok(Get(rsDec, "EOF"))));
                Assert.Equal(2, Int32Value(Ok(Get(rsDec, "Collect", "Id"))));
            }
            finally
            {
                Ok(Method(rsDec, "Close"));
            }

            // 2. dbSeeChanges (Options = 512) Dynaset still captures row token after partial GetRows and detects 3197 on Edit/Update!
            SelectRecordsetObject rsSee = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT Id, Txt FROM EdgeD ORDER BY Id", DbOpenDynaset, DbSeeChanges)));
            try
            {
                using (OwnedVariant g1 = TakeArray(Ok(Method(rsSee, "GetRows", 1))))
                {
                    Assert.Equal([(0, 2), (0, 1)], SafeArrays.Shape(g1.Pointer->Pointer));
                }
                // Positioned on Id=2. External update modifies Id=2 -> dbSeeChanges Edit() detects 3197 (WriteConflict) immediately!
                Ok(Method(db, "Execute", "UPDATE EdgeD SET Txt = 'OTHER' WHERE Id = 2", DbFailOnError));
                CallResult editRes = Method(rsSee, "Edit");
                Assert.NotNull(editRes.Failure);
                Assert.Equal(3197, editRes.Failure!.Number);
            }
            finally
            {
                Ok(Method(rsSee, "Close"));
            }

            // 3. r-q124: ShouldReturnUnshrunk threshold check with 10-col wide table semantics (no over-allocation on huge count).
            Assert.True(DaoGetRowsRules.ShouldReturnUnshrunk(colCount: 3, count: 30_000_000, actualRows: 3));
            Assert.False(DaoGetRowsRules.ShouldReturnUnshrunk(colCount: 3, count: 30_000_000, actualRows: 0));
            Assert.False(DaoGetRowsRules.ShouldReturnUnshrunk(colCount: 10, count: 100_000, actualRows: 100_000));
        }
        finally
        {
            Ok(Method(db, "Close"));
        }
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private void SeedQdfItemsDatabase(string dbPath)
    {
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = OpenDaoPath(dbPath, exclusive: false, readOnly: false, engine: eng);
        try
        {
            Ok(Method(db, "Execute", "CREATE TABLE H100 (N LONG CONSTRAINT PK_H100 PRIMARY KEY)", DbFailOnError));
            for (int n = 0; n < 100; n++)
            {
                Ok(Method(db, "Execute", $"INSERT INTO H100 VALUES ({n})", DbFailOnError));
            }
            Ok(Method(db, "Execute", "CREATE TABLE H20 (N LONG CONSTRAINT PK_H20 PRIMARY KEY)", DbFailOnError));
            for (int n = 0; n < 20; n++)
            {
                Ok(Method(db, "Execute", $"INSERT INTO H20 VALUES ({n})", DbFailOnError));
            }
            Ok(Method(db, "Execute", "CREATE TABLE H10 (N LONG CONSTRAINT PK_H10 PRIMARY KEY)", DbFailOnError));
            for (int n = 0; n < 10; n++)
            {
                Ok(Method(db, "Execute", $"INSERT INTO H10 VALUES ({n})", DbFailOnError));
            }

            Ok(Method(db, "Execute",
                "CREATE TABLE Items (" +
                "ItemId LONG CONSTRAINT PK_Items PRIMARY KEY, " +
                "CategoryId LONG, " +
                "Amount DOUBLE, " +
                "Code TEXT(24))",
                DbFailOnError));
            Ok(Method(db, "Execute", "CREATE INDEX IX_Items_Category ON Items (CategoryId)", DbFailOnError));

            Ok(Method(db, "Execute",
                "INSERT INTO Items (ItemId, CategoryId, Amount, Code) " +
                "SELECT (a.N * 10 + b.N) * 20 + c.N + 1, a.N * 10 + b.N + 1, (c.N + 1) * 0.5, 'C' & CStr(c.N + 1) " +
                "FROM H100 AS a, H10 AS b, H20 AS c",
                DbFailOnError));

            Ok(Method(db, "CreateQueryDef", "Q_ByCategory",
                "PARAMETERS pCat Long; SELECT ItemId, Amount, Code FROM Items WHERE CategoryId = [pCat] ORDER BY ItemId;"));
        }
        finally
        {
            Ok(Method(db, "Close"));
        }
    }

    private void SeedWideMultiTypeTable(string dbPath, int rowCount, bool mdb)
    {
        ExecuteAdoDdl(
            dbPath,
            "CREATE TABLE WideW226 (" +
            "Id LONG CONSTRAINT PK_WideW226 PRIMARY KEY, " +
            "I4 LONG, " +
            "Dbl DOUBLE, " +
            "Cur CURRENCY, " +
            "Dt DATETIME, " +
            "Txt1 TEXT(40), " +
            "Txt2 TEXT(40), " +
            "OptLong LONG, " +
            "OptTxt TEXT(30), " +
            "Flag BIT)");

        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = OpenDaoPath(dbPath, exclusive: false, readOnly: false, engine: eng);
        try
        {
            RecordsetObject tbl = Recover<RecordsetObject>(Ok(Method(db, "OpenRecordset", "WideW226", DbOpenTable)));
            DispatchObject flds = Recover<DispatchObject>(Ok(Get(tbl, "Fields")));
            DispatchObject[] f = new DispatchObject[10];
            for (int c = 0; c < 10; c++)
            {
                f[c] = Item(flds, c);
            }
            for (int i = 1; i <= rowCount; i++)
            {
                Ok(Method(tbl, "AddNew"));
                Ok(Put(f[0], "Value", i));
                Ok(Put(f[1], "Value", i * 7));
                Ok(Put(f[2], "Value", i * 0.25d));
                Ok(Put(f[3], "Value", i * 1.50d));
                Ok(Put(f[4], "Value", $"2026-03-{(i % 28) + 1:00}"));
                Ok(Put(f[5], "Value", $"A-{i:D4}"));
                Ok(Put(f[6], "Value", $"B-{i % 100:D3}"));
                if (i % 3 != 0)
                {
                    Ok(Put(f[7], "Value", i * 11));
                }
                if (i % 5 != 0)
                {
                    Ok(Put(f[8], "Value", $"O-{i:D4}"));
                }
                Ok(Put(f[9], "Value", (i & 1) == 0));
                Ok(Method(tbl, "Update"));
            }
            Ok(Method(tbl, "Close"));
        }
        finally
        {
            Ok(Method(db, "Close"));
        }
    }

    private static void VerifyWideGrid(nint psa, int expectedRows)
    {
        Assert.Equal([(0, 10), (0, expectedRows)], SafeArrays.Shape(psa));
        NativeVariant* basePtr = (NativeVariant*)SafeArrays.ElementPointer(psa, 0, 0);
        HashSet<int> seenIds = new(expectedRows);
        for (int r = 0; r < expectedRows; r++)
        {
            NativeVariant* row = basePtr + (r * 10);
            int id = (int)row[0].Int64;
            Assert.True(seenIds.Add(id), $"Duplicate Id={id}");
            VerifyWideRow(row, id);
        }
    }

    private static void VerifyOrderedWideGrid(nint psa, int startId, int expectedRows)
    {
        Assert.Equal([(0, 10), (0, expectedRows)], SafeArrays.Shape(psa));
        NativeVariant* basePtr = (NativeVariant*)SafeArrays.ElementPointer(psa, 0, 0);
        for (int r = 0; r < expectedRows; r++)
        {
            NativeVariant* row = basePtr + (r * 10);
            int expectedId = startId + r;
            Assert.Equal(expectedId, (int)row[0].Int64);
            VerifyWideRow(row, expectedId);
        }
    }

    private static void VerifyWideRow(NativeVariant* row, int id)
    {
        Assert.Equal((ushort)VarType.I4, row[0].Vt);
        Assert.Equal(id * 7, (int)row[1].Int64);
        Assert.Equal(id * 0.25d, row[2].Double);
        Assert.Equal((long)(id * 15_000L), row[3].Int64);
        Assert.Equal((ushort)VarType.Date, row[4].Vt);
        Assert.Equal($"A-{id:D4}", Marshal.PtrToStringBSTR(row[5].Pointer));
        Assert.Equal($"B-{id % 100:D3}", Marshal.PtrToStringBSTR(row[6].Pointer));
        if (id % 3 != 0)
        {
            Assert.Equal((ushort)VarType.I4, row[7].Vt);
            Assert.Equal(id * 11, (int)row[7].Int64);
        }
        else
        {
            Assert.Equal((ushort)VarType.Null, row[7].Vt);
        }
        if (id % 5 != 0)
        {
            Assert.Equal((ushort)VarType.Bstr, row[8].Vt);
            Assert.Equal($"O-{id:D4}", Marshal.PtrToStringBSTR(row[8].Pointer));
        }
        else
        {
            Assert.Equal((ushort)VarType.Null, row[8].Vt);
        }
        Assert.Equal((ushort)VarType.Bool, row[9].Vt);
        Assert.Equal((id & 1) == 0 ? -1 : 0, (short)row[9].Int64);
    }

    private static byte[] BookmarkBytes(CallResult result)
    {
        Assert.Null(result.Failure);
        Assert.NotNull(result.Value);
        using OwnedVariant owned = result.Value!;
        nint psa = owned.Pointer->Pointer;
        (int lower, int count) = SafeArrays.Shape(psa)[0];
        byte[] bytes = new byte[count];
        new ReadOnlySpan<byte>(SafeArrays.ElementPointer(psa, lower), count).CopyTo(bytes);
        return bytes;
    }

    private void ExecuteAdoDdl(string dbPath, string ddl)
    {
        var cn = OpenAceConnection(dbPath);
        try
        {
            Ok(Method(cn, "Execute", ddl));
        }
        finally
        {
            Ok(Method(cn, "Close"));
        }
    }

    private string CreateFreshDatabase(string fileName, int dbVersion)
    {
        string dir = CreateTempDir("w226-com-perf-");
        string path = Path.Combine(dir, fileName);
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject created = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", path, DbLangGeneral, dbVersion)));
        Ok(Method(created, "Close"));
        return path;
    }

    private static void AssertDaoFailure(CallResult result, int expectedNumber, string expectedSource, string expectedDescription, bool publishesErrorInfo)
    {
        Assert.NotNull(result.Failure);
        Failure f = result.Failure!;
        Assert.Equal(FailureKind.Dao, f.Kind);
        Assert.Equal(expectedNumber, f.Number);
        Assert.Equal(expectedSource, f.Source);
        Assert.Equal(expectedDescription, f.Description);
        Assert.Equal(publishesErrorInfo, f.PublishesErrorInfo);
    }

    private static OwnedVariant TakeArray(CallResult result)
    {
        Assert.Null(result.Failure);
        Assert.NotNull(result.Value);
        return result.Value!;
    }
}
