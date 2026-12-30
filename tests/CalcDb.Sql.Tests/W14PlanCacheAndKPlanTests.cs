using CalcDb.Expressions;
using CalcDb.Foundation;
using CalcDb.Sql.Planning;
using CalcDb.Sql.Specialization;
using CalcDb.Sql.Spill;
using CalcDb.Values;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Work Package W-14 Phase 4 (<c>W-14/plan-cache-kplan-and-cleanup</c>, Book v1.3 <c>RC-66</c>, II-11 §§31–34,
/// <c>K-PLAN</c>, <c>T-SQL-82</c>, <c>T-SQL-83</c>, <c>T-EVID-38</c>): verifies <see cref="PreparedPlanCache"/>
/// (bounded LRU, full key dimensions, immutable template reuse with distinct <c>ExecutionId</c>s, automatic DDL
/// invalidation, targeted table invalidation, concurrent invalidation staleness guard), <see cref="SelectCursor.ExplainPlan"/>,
/// live <see cref="SelectCursor.CaptureInstalledPlanDiagnostic"/> honesty (index seek vs table scan fallback,
/// index-only extrema, multi-table DPccp + spilled Grace-Hash, demanded row counters, and completion transitions),
/// and live <see cref="PreparedPlanCache"/> + <see cref="SelectCursor"/> unification.
/// </summary>
public sealed class W14PlanCacheAndKPlanTests
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";

    private static void ExecOk(WritableSqlFixture db, string sql)
    {
        ActionOutcome res = ActionExecutor.Execute(sql, db, options: 128);
        Assert.True(res.Succeeded, $"SQL failed: {sql}\n{res.Failure}");
    }

    private static WritableSqlFixture CreateFixture()
    {
        var db = new WritableSqlFixture(EmptyAccdbSha);
        ExecOk(db, "CREATE TABLE Orders (OrderId LONG CONSTRAINT PK_Orders PRIMARY KEY, CustId LONG, Amount LONG, Tag TEXT(20))");
        ExecOk(db, "CREATE INDEX IX_Orders_CustId ON Orders (CustId)");
        ExecOk(db, "CREATE TABLE Customers (CustId LONG CONSTRAINT PK_Cust PRIMARY KEY, Tier LONG, Name TEXT(30))");
        ExecOk(db, "CREATE TABLE Audit (AuditId LONG, Label TEXT(30))");

        for (int c = 1; c <= 15; c++)
        {
            ExecOk(db, $"INSERT INTO Customers VALUES ({c}, {c % 3}, 'Cust{c}')");
        }
        for (int o = 1; o <= 60; o++)
        {
            ExecOk(db, $"INSERT INTO Orders VALUES ({o}, {(o % 15) + 1}, {o * 10}, 'T{o % 5}')");
        }
        for (int a = 1; a <= 160; a++)
        {
            ExecOk(db, $"INSERT INTO Audit VALUES ({a}, 'Label{a}')");
        }
        db.OnSchemaPublished(db.PageCount);
        return db;
    }

    [Fact]
    public void PreparedPlanCache_NormalizeQueryKey_CollapsesUnquotedWhitespaceAndPreservesLiterals()
    {
        string k1 = PreparedPlanCache.NormalizeQueryKey("  SELECT   OrderId,  'a   b'  FROM  [My  Table]  WHERE  Tag = \"x  y\" ; ; ");
        string k2 = PreparedPlanCache.NormalizeQueryKey("SELECT OrderId, 'a   b' FROM [My  Table] WHERE Tag = \"x  y\"");
        Assert.Equal(k2, k1);

        // Bracketed identifier containing '[' must stay inside brackets until ']'.
        string bracketed = PreparedPlanCache.NormalizeQueryKey("SELECT [a[  b] FROM T");
        Assert.Equal("SELECT [a[  b] FROM T", bracketed);

        // Gate 4 B-3: Backtick-quoted identifiers preserve internal whitespace and apostrophes verbatim.
        string bt2 = PreparedPlanCache.NormalizeQueryKey("SELECT `a  b` FROM T WHERE `O'Brien  Col` = 1");
        string bt1 = PreparedPlanCache.NormalizeQueryKey("SELECT `a b` FROM T WHERE `O'Brien  Col` = 1");
        Assert.NotEqual(bt1, bt2);
        Assert.Equal("SELECT `a  b` FROM T WHERE `O'Brien  Col` = 1", bt2);

        // Gate 4 m-3: Access Double suffix (1#) is not mistaken for an unclosed date literal.
        string dblSuffix = PreparedPlanCache.NormalizeQueryKey("SELECT  1#   +   2#  FROM   T");
        Assert.Equal("SELECT 1# + 2# FROM T", dblSuffix);

        // Date literals (#...#) still preserve internal whitespace verbatim.
        string dateLit = PreparedPlanCache.NormalizeQueryKey("SELECT  #2026-01-01   12:00:00#  FROM  T");
        Assert.Equal("SELECT #2026-01-01   12:00:00# FROM T", dateLit);

        // Escaped single quotes inside string literal preserve internal spaces.
        string escaped = PreparedPlanCache.NormalizeQueryKey("SELECT  'it''s   spaced'  FROM  T;");
        Assert.Equal("SELECT 'it''s   spaced' FROM T", escaped);
    }

    [Fact]
    public void PreparedPlanCache_SharesImmutableTemplateWithDistinctExecutionIdsAndBoundedLru()
    {
        using WritableSqlFixture db = CreateFixture();
        var cache = new PreparedPlanCache(capacity: 2);

        using BoundSelect? q1 = BoundSelect.Prepare("SELECT OrderId FROM Orders WHERE CustId = 5", db, out SqlFailure? f1);
        using BoundSelect? q2 = BoundSelect.Prepare("SELECT CustId FROM Customers WHERE Tier = 1", db, out SqlFailure? f2);
        using BoundSelect? q3 = BoundSelect.Prepare("SELECT AuditId FROM Audit WHERE AuditId = 3", db, out SqlFailure? f3);
        Assert.Null(f1);
        Assert.Null(f2);
        Assert.Null(f3);

        CachedQueryPlan p1First = cache.GetOrPlan(q1!, db, ResultKind.Snapshot);
        CachedQueryPlan p1Second = cache.GetOrPlan(q1!, db, ResultKind.Snapshot);
        Assert.Same(p1First, p1Second);
        Assert.Same(p1First.PhysicalPlan, p1Second.PhysicalPlan);
        Assert.Same(p1First.Template, p1Second.Template);
        // Gate 4 M-2: cached plans detach transient OptimizedLogicalPlan/BoundSelect graphs.
        Assert.Null(p1First.PhysicalPlan.LogicalPlan);
        Assert.Equal(1, cache.Misses);
        Assert.Equal(1, cache.Hits);

        // T-SQL-82: shared immutable template produces distinct ExecutionIds and isolated runtime counters.
        PlanExecutionTracker execA = p1First.BeginExecution();
        PlanExecutionTracker execB = p1Second.BeginExecution();
        Assert.NotEqual(execA.ExecutionId, execB.ExecutionId);
        Assert.Equal(p1First.Template.PlanId, execA.CaptureSnapshot().PlanId);
        Assert.Equal(p1First.Template.PlanId, execB.CaptureSnapshot().PlanId);

        execA.MarkExecutionStarted(p1First.PhysicalPlan.Root.OperatorId);
        execA.CountersFor(p1First.PhysicalPlan.Root.OperatorId).AddInputOccurrences(42);
        execA.MarkCompleted("Completed");

        InstalledPlanDiagnostic snapA = execA.CaptureSnapshot();
        InstalledPlanDiagnostic snapB = execB.CaptureSnapshot();
        Assert.True(snapA.HasExecuted);
        Assert.Equal(42, snapA.ExportSqlPlanCounters().DemandedRows);
        Assert.False(snapB.HasExecuted);
        Assert.Equal("NotExecuted", snapB.CompletionDisposition);
        Assert.Equal(0, snapB.ExportSqlPlanCounters().DemandedRows);

        // LRU eviction: capacity = 2 -> touch q2 (MRU: q2, q1), touch q1 (MRU: q1, q2), insert q3 -> evicts q2!
        CachedQueryPlan p2 = cache.GetOrPlan(q2!, db, ResultKind.Snapshot);
        _ = cache.GetOrPlan(q1!, db, ResultKind.Snapshot); // refreshes q1 to MRU
        _ = cache.GetOrPlan(q3!, db, ResultKind.Snapshot); // evicts q2
        Assert.Equal(2, cache.Count);
        Assert.Equal(1, cache.Evictions);
        Assert.True(cache.TryGet(p1First.Key, out CachedQueryPlan? stillP1));
        Assert.Same(p1First, stillP1);
        Assert.False(cache.TryGet(p2.Key, out _));
    }

    [Fact]
    public void PreparedPlanCache_KeySeparatesWildcardModeCursorKindWorkloadFamilyAndSchemaGeneration()
    {
        using WritableSqlFixture db = CreateFixture();
        var cache = new PreparedPlanCache();

        using BoundSelect? ansi89 = BoundSelect.Prepare("SELECT OrderId FROM Orders WHERE Tag LIKE 'T*'", db, out SqlFailure? f1, ansi92Like: false);
        using BoundSelect? ansi92 = BoundSelect.Prepare("SELECT OrderId FROM Orders WHERE Tag LIKE 'T*'", db, out SqlFailure? f2, ansi92Like: true);
        Assert.Null(f1);
        Assert.Null(f2);

        PlanCacheKey k89 = cache.BuildKey(ansi89!, db, ResultKind.Snapshot, WorkloadFamily.BulkSqlResidentOrSpilled);
        PlanCacheKey k92 = cache.BuildKey(ansi92!, db, ResultKind.Snapshot, WorkloadFamily.BulkSqlResidentOrSpilled);
        PlanCacheKey kDyn = cache.BuildKey(ansi89!, db, ResultKind.Dynaset, WorkloadFamily.BulkSqlResidentOrSpilled);
        PlanCacheKey kNav = cache.BuildKey(ansi89!, db, ResultKind.Snapshot, WorkloadFamily.DirectDaoRowLoop);

        Assert.NotEqual(k89, k92);
        Assert.Equal(SqlWildcardMode.Ansi89, k89.WildcardMode);
        Assert.Equal(SqlWildcardMode.Ansi92, k92.WildcardMode);
        Assert.NotEqual(k89, kDyn);
        Assert.NotEqual(k89, kNav);
        Assert.Contains("Text:", k89.CollationKey, StringComparison.Ordinal);
        Assert.Contains("Use:", k89.CollationKey, StringComparison.Ordinal);

        CachedQueryPlan p89 = cache.GetOrPlan(ansi89!, db, ResultKind.Snapshot);
        CachedQueryPlan p92 = cache.GetOrPlan(ansi92!, db, ResultKind.Snapshot);
        CachedQueryPlan pDyn = cache.GetOrPlan(ansi89!, db, ResultKind.Dynaset);
        Assert.NotSame(p89, p92);
        Assert.NotSame(p89, pDyn);
        Assert.Equal(3, cache.Count);
    }

    [Fact]
    public void PreparedPlanCache_AutomaticallyInvalidatesOnDdlAndRecompilesWithNewIndex()
    {
        using WritableSqlFixture db = CreateFixture();
        PreparedPlanCache cache = db.PlanCache;
        long genBefore = cache.CurrentSchemaGeneration;

        // Before CREATE INDEX on Audit(AuditId): AuditId = 5 must plan a TableScan.
        using (BoundSelect? b1 = BoundSelect.Prepare("SELECT AuditId, Label FROM Audit WHERE AuditId = 5", db, out SqlFailure? f1))
        {
            Assert.Null(f1);
            CachedQueryPlan c1 = cache.GetOrPlan(b1!, db, ResultKind.Snapshot);
            Assert.Equal(genBefore, c1.SchemaGeneration);
            Assert.False(HasPhysicalKind(c1.PhysicalPlan, PhysicalOperatorKind.IndexSeek));
            Assert.True(HasPhysicalKind(c1.PhysicalPlan, PhysicalOperatorKind.TableScan));

            // Second call hits the cache.
            CachedQueryPlan c1Hit = cache.GetOrPlan(b1!, db, ResultKind.Snapshot);
            Assert.Same(c1, c1Hit);
            Assert.Equal(1, cache.Hits);
        }

        // Real DDL: CREATE INDEX automatically invalidates db.PlanCache and advances SchemaGeneration!
        ExecOk(db, "CREATE INDEX IX_Audit_Id ON Audit (AuditId)");
        Assert.True(cache.CurrentSchemaGeneration > genBefore);
        Assert.Equal(0, cache.Count);

        long genAfterCreate = cache.CurrentSchemaGeneration;
        using (BoundSelect? b2 = BoundSelect.Prepare("SELECT AuditId, Label FROM Audit WHERE AuditId = 5", db, out SqlFailure? f2))
        {
            Assert.Null(f2);
            CachedQueryPlan c2 = cache.GetOrPlan(b2!, db, ResultKind.Snapshot);
            Assert.Equal(genAfterCreate, c2.SchemaGeneration);
            Assert.True(HasPhysicalKind(c2.PhysicalPlan, PhysicalOperatorKind.IndexSeek),
                $"Expected IndexSeek after CREATE INDEX, got:\n{c2.PhysicalPlan.FormatPlan()}");
        }

        // Real DDL: DROP INDEX automatically invalidates again and returns to TableScan.
        ExecOk(db, "DROP INDEX IX_Audit_Id ON Audit");
        Assert.True(cache.CurrentSchemaGeneration > genAfterCreate);
        Assert.Equal(0, cache.Count);

        using (BoundSelect? b3 = BoundSelect.Prepare("SELECT AuditId, Label FROM Audit WHERE AuditId = 5", db, out SqlFailure? f3))
        {
            Assert.Null(f3);
            CachedQueryPlan c3 = cache.GetOrPlan(b3!, db, ResultKind.Snapshot);
            Assert.False(HasPhysicalKind(c3.PhysicalPlan, PhysicalOperatorKind.IndexSeek));
            Assert.True(HasPhysicalKind(c3.PhysicalPlan, PhysicalOperatorKind.TableScan));
        }

        // Real DDL: ALTER TABLE ADD COLUMN, CREATE VIEW, DROP VIEW, and SELECT INTO also invalidate db.PlanCache automatically.
        long genBeforeAlter = cache.CurrentSchemaGeneration;
        ExecOk(db, "ALTER TABLE Audit ADD COLUMN Extra LONG");
        Assert.True(cache.CurrentSchemaGeneration > genBeforeAlter);
        Assert.Equal(0, cache.Count);

        long genBeforeView = cache.CurrentSchemaGeneration;
        ActionOutcome createViewRes = ActionExecutor.Execute("CREATE VIEW V_AuditTop AS SELECT AuditId, Label FROM Audit", db, options: 128, source: ActionErrorSource.Ado);
        Assert.True(createViewRes.Succeeded, $"CREATE VIEW failed: {createViewRes.Failure}");
        Assert.True(cache.CurrentSchemaGeneration > genBeforeView);

        long genBeforeDropView = cache.CurrentSchemaGeneration;
        ActionOutcome dropViewRes = ActionExecutor.Execute("DROP VIEW V_AuditTop", db, options: 128, source: ActionErrorSource.Ado);
        Assert.True(dropViewRes.Succeeded, $"DROP VIEW failed: {dropViewRes.Failure}");
        Assert.True(cache.CurrentSchemaGeneration > genBeforeDropView);

        long genBeforeSelectInto = cache.CurrentSchemaGeneration;
        ExecOk(db, "SELECT AuditId, Label INTO AuditCopy FROM Audit WHERE AuditId <= 5");
        Assert.True(cache.CurrentSchemaGeneration > genBeforeSelectInto);
    }

    [Fact]
    public void PreparedPlanCache_PreDdlBoundSelectAndCursor_NeverPoisonPostDdlCache()
    {
        // Gate 4 B-1 regression test: a BoundSelect/SelectCursor created before CREATE INDEX must NOT admit a
        // stale TableScan plan into db.PlanCache under the post-DDL schema generation!
        using WritableSqlFixture db = CreateFixture();
        PreparedPlanCache cache = db.PlanCache;

        using BoundSelect? preDdlBound = BoundSelect.Prepare("SELECT AuditId, Label FROM Audit WHERE AuditId = 5", db, out SqlFailure? f1);
        Assert.Null(f1);
        long preGen = preDdlBound!.BoundSchemaGeneration;
        Assert.True(preGen > 0);

        using SelectCursor? preDdlCursor = SelectCursor.Open(preDdlBound, db, ResultKind.Snapshot, null, out SqlFailure? of1);
        Assert.Null(of1);

        // Execute DDL while preDdlBound and preDdlCursor are still alive.
        ExecOk(db, "CREATE INDEX IX_Audit_Id ON Audit (AuditId)");
        Assert.True(cache.CurrentSchemaGeneration > preGen);
        Assert.Equal(0, cache.Count);

        // Lazily capturing diagnostics on preDdlCursor or calling GetOrPlan(preDdlBound) must NOT poison the cache!
        InstalledPlanDiagnostic preDiag = preDdlCursor!.CaptureInstalledPlanDiagnostic();
        Assert.True(preDiag.HasExecuted);
        Assert.Equal(0, cache.Count);

        CachedQueryPlan staleReturn = cache.GetOrPlan(preDdlBound, db, ResultKind.Snapshot);
        Assert.Equal(preGen, staleReturn.SchemaGeneration);
        Assert.Equal(0, cache.Count);

        // Fresh post-DDL prepare MUST compile and cache an IndexSeek!
        using BoundSelect? postDdlBound = BoundSelect.Prepare("SELECT AuditId, Label FROM Audit WHERE AuditId = 5", db, out SqlFailure? f2);
        Assert.Null(f2);
        CachedQueryPlan postCached = cache.GetOrPlan(postDdlBound!, db, ResultKind.Snapshot);
        Assert.Equal(cache.CurrentSchemaGeneration, postCached.SchemaGeneration);
        Assert.True(HasPhysicalKind(postCached.PhysicalPlan, PhysicalOperatorKind.IndexSeek));
        Assert.Equal(1, cache.Count);
    }

    [Fact]
    public void PreparedPlanCache_InvalidateTable_EvictsOnlyReferencingPlansAndBlocksConcurrentStaleAdmit()
    {
        using WritableSqlFixture db = CreateFixture();
        var cache = new PreparedPlanCache();

        using BoundSelect? qOrders = BoundSelect.Prepare("SELECT OrderId FROM Orders WHERE CustId = 3", db, out SqlFailure? f1);
        using BoundSelect? qCustomers = BoundSelect.Prepare("SELECT CustId FROM Customers WHERE Tier = 1", db, out SqlFailure? f2);
        using BoundSelect? qJoin = BoundSelect.Prepare("SELECT o.OrderId, c.Name FROM Orders AS o INNER JOIN Customers AS c ON o.CustId = c.CustId", db, out SqlFailure? f3);
        Assert.Null(f1);
        Assert.Null(f2);
        Assert.Null(f3);

        CachedQueryPlan pOrders = cache.GetOrPlan(qOrders!, db);
        CachedQueryPlan pCustomers = cache.GetOrPlan(qCustomers!, db);
        CachedQueryPlan pJoin = cache.GetOrPlan(qJoin!, db);
        Assert.Equal(3, cache.Count);

        // Invalidate only Orders: Orders and Orders+Customers join must be evicted, while Customers stays cached and hits!
        int removed = cache.InvalidateTable("orders");
        Assert.Equal(2, removed);
        Assert.Equal(1, cache.Count);

        CachedQueryPlan pCustomersAgain = cache.GetOrPlan(qCustomers!, db);
        Assert.Same(pCustomers, pCustomersAgain);
        Assert.Equal(1, cache.Hits);

        // Concurrent invalidation guard: if InvalidateTable fires while planFactory runs, stale plan must NOT enter cache.
        PlanCacheKey key = cache.BuildKey(qOrders!, db);
        CachedQueryPlan staleReturned = cache.GetOrAdd(
            key,
            () =>
            {
                cache.InvalidateTable("Orders");
                return pOrders.PhysicalPlan;
            },
            referencedTables: ["Orders"]);
        Assert.Same(pOrders.PhysicalPlan, staleReturned.PhysicalPlan);
        Assert.False(cache.TryGet(key, out _));
    }

    [Fact]
    public void SelectCursor_ExplainPlanAndLiveDiagnostics_HonestSeekFallbackCountersAndLifecycle()
    {
        using WritableSqlFixture db = CreateFixture();

        // 1. Pre-execution ExplainPlan: SchemaVersion == 1, HasExecuted == false, never claims ExecutedIndexSeek.
        using BoundSelect? indexedPlan = BoundSelect.Prepare("SELECT OrderId, Amount FROM Orders WHERE CustId = 5", db, out SqlFailure? bf1);
        Assert.Null(bf1);

        (PhysicalPlan explained, InstalledPlanDiagnostic preDiag) = SelectCursor.ExplainPlan(indexedPlan!, db, ResultKind.Snapshot);
        Assert.Equal(InstalledPlanDiagnostic.CurrentSchemaVersion, preDiag.SchemaVersion);
        Assert.False(preDiag.HasExecuted);
        Assert.Equal("NotExecuted", preDiag.CompletionDisposition);
        Assert.False(preDiag.ExportSqlPlanCounters().IsActualExecutedPath);
        Assert.Equal(0, preDiag.ExportSqlPlanCounters().DemandedRows);
        InstalledOperatorNode? seekNode = preDiag.OperatorGraph.FirstOrDefault(static n => n.Kind == PlanOperatorKind.IndexSeek);
        Assert.NotNull(seekNode);
        Assert.False(preDiag.ExecutedIndexSeek(seekNode!.OperatorId));

        // 2. Live execution on indexed WHERE: ExecutedIndexSeek == true, demanded rows advance, lifecycle transitions.
        using (SelectCursor? cursor = SelectCursor.Open(indexedPlan!, db, ResultKind.Snapshot, null, out SqlFailure? openFail))
        {
            Assert.Null(openFail);
            Assert.NotNull(cursor);

            InstalledPlanDiagnostic midDiag = cursor!.CaptureInstalledPlanDiagnostic();
            Assert.True(midDiag.HasExecuted);
            Assert.Equal("Running", midDiag.CompletionDisposition);
            Assert.True(midDiag.ExecutedIndexSeek(seekNode.OperatorId));
            Assert.NotNull(cursor.InstalledPhysicalPlan);
            Assert.Same(explained, cursor.InstalledPhysicalPlan); // reused from db.PlanCache!

            int count = 0;
            cursor.MoveFirst();
            while (!cursor.Eof)
            {
                count++;
                cursor.MoveNext();
            }
            Assert.Equal(4, count);

            InstalledPlanDiagnostic endDiag = cursor.CaptureInstalledPlanDiagnostic();
            Assert.Equal("Completed", endDiag.CompletionDisposition);
            SqlPlanCounterExport counters = endDiag.ExportSqlPlanCounters();
            Assert.True(counters.IsActualExecutedPath);
            Assert.Equal(4, counters.DemandedRows);
        }

        // 3. Early dispose without reaching EOF transitions CompletionDisposition to "Disposed".
        InstalledPlanDiagnostic afterEarlyDispose;
        using (SelectCursor? earlyCursor = SelectCursor.Open(indexedPlan!, db, ResultKind.Snapshot, null, out SqlFailure? openFail2))
        {
            Assert.Null(openFail2);
            earlyCursor!.MoveFirst();
            _ = earlyCursor.CaptureInstalledPlanDiagnostic();
            earlyCursor.Dispose();
            afterEarlyDispose = earlyCursor.CaptureInstalledPlanDiagnostic();
        }
        Assert.Equal("Disposed", afterEarlyDispose.CompletionDisposition);

        // 4. Unindexed table scan NEVER claims ExecutedIndexSeek.
        using BoundSelect? scanPlan = BoundSelect.Prepare("SELECT AuditId, Label FROM Audit WHERE AuditId = 5", db, out SqlFailure? bf2);
        Assert.Null(bf2);
        using (SelectCursor? scanCursor = SelectCursor.Open(scanPlan!, db, ResultKind.Snapshot, null, out SqlFailure? scanFail))
        {
            Assert.Null(scanFail);
            InstalledPlanDiagnostic scanDiag = scanCursor!.CaptureInstalledPlanDiagnostic();
            Assert.True(scanDiag.HasExecuted);
            Assert.All(scanDiag.OperatorGraph, n => Assert.False(scanDiag.ExecutedIndexSeek(n.OperatorId)));
        }

        // 5. Gate 4 B-2: Dynaset full B-tree index scan (streamIndex without seek) NEVER claims ExecutedIndexSeek == true.
        using BoundSelect? dynFullPlan = BoundSelect.Prepare("SELECT OrderId, Amount FROM Orders", db, out SqlFailure? bfDyn);
        Assert.Null(bfDyn);
        using (SelectCursor? dynCursor = SelectCursor.Open(dynFullPlan!, db, ResultKind.Dynaset, null, out SqlFailure? dynFail))
        {
            Assert.Null(dynFail);
            InstalledPlanDiagnostic dynDiag = dynCursor!.CaptureInstalledPlanDiagnostic();
            Assert.True(dynDiag.HasExecuted);
            Assert.All(dynDiag.OperatorGraph, n => Assert.False(dynDiag.ExecutedIndexSeek(n.OperatorId)));
        }

        // 6. Wave R5 live CoveringIndexScanOp: SELECT OrderId FROM Orders ORDER BY OrderId executes directly through
        //    CoveringIndexScanOp with zero base-table RowReader opens and zero QualifiedPhysicalSegmentReplaced events!
        using BoundSelect? coveringPlan = BoundSelect.Prepare("SELECT OrderId FROM Orders ORDER BY OrderId", db, out SqlFailure? bfCov);
        Assert.Null(bfCov);
        using (SelectCursor? covCursor = SelectCursor.Open(coveringPlan!, db, ResultKind.Snapshot, null, out SqlFailure? covFail))
        {
            Assert.Null(covFail);
            Assert.True(covCursor!.ExecutedCoveringIndexScan);
            InstalledPlanDiagnostic covDiag = covCursor.CaptureInstalledPlanDiagnostic();
            Assert.True(covDiag.HasExecuted);
            PhysicalPlanNode? covNode = covCursor.InstalledPhysicalPlan!.EnumerateNodes()
                .FirstOrDefault(static n => n.Kind == PhysicalOperatorKind.CoveringIndexScan);
            Assert.NotNull(covNode);
            Assert.DoesNotContain(covDiag.ContinuationEvents,
                e => e.OperatorId == covNode!.OperatorId
                     && e.Kind == PlanContinuationEventKind.QualifiedPhysicalSegmentReplaced);
        }

        // 7. Index-only extrema live K-PLAN diagnostic (Gate 4 M-6: explicitly assert IndexOnlyExtrema node).
        using BoundSelect? extremaPlan = BoundSelect.Prepare("SELECT MAX(OrderId) FROM Orders", db, out SqlFailure? bf3);
        Assert.Null(bf3);
        using (SelectCursor? extremaCursor = SelectCursor.Open(extremaPlan!, db, ResultKind.Snapshot, null, out SqlFailure? extFail))
        {
            Assert.Null(extFail);
            extremaCursor!.MoveFirst();
            Assert.True(extremaCursor.Read(0, out NativeVariant maxVal, out SqlFailure? rf));
            Assert.Null(rf);
            Assert.Equal(60, (int)maxVal.Int64);
            extremaCursor.MoveNext();

            InstalledPlanDiagnostic extDiag = extremaCursor.CaptureInstalledPlanDiagnostic();
            Assert.True(extDiag.HasExecuted);
            Assert.Equal("Completed", extDiag.CompletionDisposition);
            Assert.True(HasPhysicalKind(extremaCursor.InstalledPhysicalPlan!, PhysicalOperatorKind.IndexOnlyExtrema));
            Assert.DoesNotContain(extDiag.ContinuationEvents, static e => e.Kind == PlanContinuationEventKind.QualifiedPhysicalSegmentReplaced);
        }

        // 8. Gate 4 M-3: external PlanTracker terminal disposition ("Failed") is NEVER overwritten by Dispose().
        PlanExecutionTracker externalTracker = explained.Template.BeginExecution();
        externalTracker.MarkExecutionStarted(explained.Root.OperatorId);
        var extOpts = new SqlExecutionOptions { PlanTracker = externalTracker };
        using (SelectCursor? extCursor = SelectCursor.Open(indexedPlan!, db, ResultKind.Snapshot, null, extOpts, out SqlFailure? extOpenFail))
        {
            Assert.Null(extOpenFail);
            externalTracker.MarkCompleted("Failed");
        }
        Assert.Equal("Failed", externalTracker.CaptureSnapshot().CompletionDisposition);
    }

    [Fact]
    public void SelectCursor_LiveDiagnostics_RecordsRunSpilledAndSpillBytesOnMultiTableGraceHashSpill()
    {
        using WritableSqlFixture db = CreateFixture();
        using var tempStore = new MemorySqlTempStore();
        var options = new SqlExecutionOptions
        {
            Budget = new SqlExecutionBudget(ordinaryLimitBytes: 1024, cleanupReserveBytes: 4096),
            TempStore = tempStore,
            PlanCache = db.PlanCache,
        };

        const string sql =
            "SELECT o.OrderId, c.Name, a.Label " +
            "FROM (Orders AS o INNER JOIN Customers AS c ON o.CustId = c.CustId) " +
            "INNER JOIN Audit AS a ON c.CustId = a.AuditId";
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bf);
        Assert.Null(bf);

        using SelectCursor? cursor = SelectCursor.Open(plan!, db, ResultKind.Snapshot, null, options, out SqlFailure? openFail);
        Assert.Null(openFail);
        Assert.NotNull(cursor);

        // Gate 4 M-3: before reading to EOF on an eagerly materialized join cursor, disposition is Running (not Completed).
        InstalledPlanDiagnostic beforeMove = cursor!.CaptureInstalledPlanDiagnostic();
        Assert.Equal("Running", beforeMove.CompletionDisposition);

        int rows = 0;
        cursor.MoveFirst();
        while (!cursor.Eof)
        {
            rows++;
            cursor.MoveNext();
        }
        Assert.Equal(60, rows);

        InstalledPlanDiagnostic diag = cursor.CaptureInstalledPlanDiagnostic();
        Assert.True(diag.HasExecuted);
        Assert.Equal("Completed", diag.CompletionDisposition);
        Assert.Contains(diag.ContinuationEvents, static e => e.Kind == PlanContinuationEventKind.RunSpilled);

        // Gate 4 M-4: ExportSqlPlanCounters() MUST report real non-zero SpillBytes and SpillFiles!
        SqlPlanCounterExport exported = diag.ExportSqlPlanCounters();
        Assert.Equal(60, exported.DemandedRows);
        Assert.True(exported.SpillBytes > 0, $"Expected SpillBytes > 0, got {exported.SpillBytes}");
        Assert.True(exported.SpillFiles > 0, $"Expected SpillFiles > 0, got {exported.SpillFiles}");
    }

    [Fact]
    public void PreparedPlanCache_AndLiveSelectCursor_UnifyPhysicalPlanAndDynasetProvenance()
    {
        using WritableSqlFixture db = CreateFixture();
        using BoundSelect? plan = BoundSelect.Prepare("SELECT OrderId, Amount FROM Orders WHERE CustId = 5", db, out SqlFailure? bf);
        Assert.Null(bf);

        var cache = new PreparedPlanCache();
        var opts = new SqlExecutionOptions { PlanCache = cache };

        using SelectCursor? cur1 = SelectCursor.Open(plan!, db, ResultKind.Snapshot, null, opts, out SqlFailure? f1);
        using SelectCursor? cur2 = SelectCursor.Open(plan!, db, ResultKind.Snapshot, null, opts, out SqlFailure? f2);
        Assert.Null(f1);
        Assert.Null(f2);

        // Wave R8: InstalledPhysicalPlan is populated directly at Open (before CaptureInstalledPlanDiagnostic!)
        // and reused identically from PreparedPlanCache across executions with distinct ExecutionIds.
        Assert.NotNull(cur1!.InstalledPhysicalPlan);
        Assert.Same(cur1.InstalledPhysicalPlan, cur2!.InstalledPhysicalPlan);
        Assert.Equal(1, cache.Misses);
        Assert.Equal(1, cache.Hits);
        Assert.True(HasPhysicalKind(cur1.InstalledPhysicalPlan!, PhysicalOperatorKind.IndexSeek));

        InstalledPlanDiagnostic d1 = cur1.CaptureInstalledPlanDiagnostic();
        InstalledPlanDiagnostic d2 = cur2.CaptureInstalledPlanDiagnostic();
        Assert.Equal(d1.PlanId, d2.PlanId);
        Assert.NotEqual(d1.ExecutionId, d2.ExecutionId);
        Assert.Same(cur1.InstalledPhysicalPlan, cur2.InstalledPhysicalPlan);

        // Gate 4 M-5: Dynaset cursor kind propagates update provenance (forbids covering-only index scan).
        using BoundSelect? covCandidate = BoundSelect.Prepare("SELECT OrderId FROM Orders", db, out SqlFailure? bfCov);
        Assert.Null(bfCov);
        using SelectCursor? updatableCur = SelectCursor.Open(covCandidate!, db, ResultKind.Dynaset, null, opts, out SqlFailure? fUpd);
        Assert.Null(fUpd);
        Assert.NotNull(updatableCur!.InstalledPhysicalPlan);
        Assert.Equal(ResultKind.Dynaset, updatableCur.InstalledPhysicalPlan!.CursorKind);
        Assert.False(updatableCur.InstalledPhysicalPlan.Root.Contract.AllowsCoveringIndexScan);
        Assert.False(HasPhysicalKind(updatableCur.InstalledPhysicalPlan, PhysicalOperatorKind.CoveringIndexScan));
    }

    private static bool HasPhysicalKind(PhysicalPlan plan, PhysicalOperatorKind kind) =>
        plan.EnumerateNodes().Any(n => n.Kind == kind);
}
