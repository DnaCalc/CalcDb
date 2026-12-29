using System.Runtime.InteropServices;

using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Sql.Spill;
using CalcDb.Values;
using CalcDb.Foundation;
using CalcDb.Expressions;
using CalcDb.Expressions.Host;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 219A (Book v1.3 <c>RC-66</c> <c>SemanticContract</c>): verifies deterministic, row-complete execution
/// after lifting <c>NotModelled.RowOrder</c> and <c>NotModelled.DynasetOrder.*</c>, including:
/// <list type="bullet">
/// <item><c>UNION</c> / <c>UNION ALL</c> + <c>ORDER BY</c> ties, multi-table <c>INNER</c>/<c>LEFT</c> joins with ties,
/// <c>GROUP BY</c>, <c>DISTINCT</c>, and <c>TOP N</c> tie-inclusion semantics (both in-memory and spilled).</item>
/// <item>Unordered dynaset <c>IgnoreNulls</c> completeness: <c>IgnoreNulls</c> PK and secondary indexes are never walked
/// for unordered scans, preserving all <c>NULL</c>-key rows.</item>
/// <item>Previously refused <c>DynasetOrder.*</c> shapes: compound index without PK, <c>WHERE col = 1 OR col = 2</c>,
/// parameterized PK range, leading-wildcard <c>LIKE '*a'</c>, stale <c>DistinctCount</c>, and both-sides-multi-page join dynaset.</item>
/// </list>
/// </summary>
public sealed class Wave219OrderFreedomTests
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";

    [Fact]
    public void Union_and_union_all_with_order_by_ties_preserve_exact_multiset_and_key_order()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        ExecOk(db, "CREATE TABLE U1 (ID LONG CONSTRAINT PK_U1 PRIMARY KEY, K LONG, Tag TEXT(10))");
        ExecOk(db, "CREATE TABLE U2 (ID LONG CONSTRAINT PK_U2 PRIMARY KEY, K LONG, Tag TEXT(10))");
        for (int i = 1; i <= 12; i++)
        {
            ExecOk(db, $"INSERT INTO U1 VALUES ({i}, {i % 3}, 'a{i:00}')");
            ExecOk(db, $"INSERT INTO U2 VALUES ({i + 100}, {i % 3}, 'b{i:00}')");
        }
        // Duplicate row for UNION (dedup) verification:
        ExecOk(db, "INSERT INTO U2 VALUES (1, 1, 'a01')");

        // UNION ALL ... ORDER BY K with ties across 25 rows.
        (int Id, int K)[] unionAll = ReadIntPairs(
            db,
            "SELECT ID, K FROM U1 UNION ALL SELECT ID, K FROM U2 ORDER BY K ASC",
            ResultKind.Snapshot);
        Assert.Equal(25, unionAll.Length);
        AssertMonotonicAsc(unionAll.Select(static r => r.K));
        var expectedAll = Enumerable.Range(1, 12).Select(i => (i, i % 3))
            .Concat(Enumerable.Range(1, 12).Select(i => (i + 100, i % 3)))
            .Append((1, 1))
            .OrderBy(static r => r.Item1).ThenBy(static r => r.Item2)
            .ToArray();
        Assert.Equal(expectedAll, unionAll.OrderBy(static r => r.Id).ThenBy(static r => r.K).ToArray());

        // UNION (distinct) ... ORDER BY K DESC with ties across 24 distinct rows (duplicate (1, 1) collapsed).
        (int Id, int K)[] unionDistinct = ReadIntPairs(
            db,
            "SELECT ID, K FROM U1 UNION SELECT ID, K FROM U2 ORDER BY K DESC",
            ResultKind.Dynaset);
        Assert.Equal(24, unionDistinct.Length);
        AssertMonotonicDesc(unionDistinct.Select(static r => r.K));
        var expectedDistinct = Enumerable.Range(1, 12).Select(i => (i, i % 3))
            .Concat(Enumerable.Range(1, 12).Select(i => (i + 100, i % 3)))
            .OrderBy(static r => r.Item1).ThenBy(static r => r.Item2)
            .ToArray();
        Assert.Equal(expectedDistinct, unionDistinct.OrderBy(static r => r.Id).ThenBy(static r => r.K).ToArray());
    }

    [Fact]
    public void Joins_groupby_distinct_and_top_with_ties_preserve_exact_top_tie_inclusion()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        ExecOk(db, "CREATE TABLE P (PID LONG CONSTRAINT PK_P PRIMARY KEY, Grp LONG, Label TEXT(10))");
        ExecOk(db, "CREATE TABLE C (CID LONG CONSTRAINT PK_C PRIMARY KEY, PID LONG, Score LONG)");

        // 6 parents, 24 children -> deliberate tie groups at Score = 100 (3 rows), 80 (5 rows), 50 (8 rows), 10 (8 rows).
        for (int p = 1; p <= 6; p++)
        {
            ExecOk(db, $"INSERT INTO P VALUES ({p}, {(p <= 3 ? 1 : 2)}, 'P{p}')");
        }
        int cid = 1;
        for (int i = 0; i < 3; i++) ExecOk(db, $"INSERT INTO C VALUES ({cid++}, {(i % 3) + 1}, 100)");
        for (int i = 0; i < 5; i++) ExecOk(db, $"INSERT INTO C VALUES ({cid++}, {(i % 4) + 1}, 80)");
        for (int i = 0; i < 8; i++) ExecOk(db, $"INSERT INTO C VALUES ({cid++}, {(i % 5) + 1}, 50)");
        for (int i = 0; i < 8; i++) ExecOk(db, $"INSERT INTO C VALUES ({cid++}, {(i % 5) + 1}, 10)");
        // Parent 6 has no children -> tests LEFT JOIN NULL extension + ties.

        // 1. TOP 5 on INNER JOIN ORDER BY Score DESC: top 3 are 100, ranks 4..8 are ALL tied at 80 => exact 8 rows (WITH TIES)!
        foreach (ResultKind kind in new[] { ResultKind.Snapshot, ResultKind.Dynaset, ResultKind.ForwardOnly })
        {
            (int Cid, int Score)[] top5 = ReadIntPairs(
                db,
                "SELECT TOP 5 C.CID, C.Score FROM P INNER JOIN C ON P.PID = C.PID ORDER BY C.Score DESC",
                kind);
            Assert.Equal(8, top5.Length);
            AssertMonotonicDesc(top5.Select(static r => r.Score));
            Assert.Equal(3, top5.Count(static r => r.Score == 100));
            Assert.Equal(5, top5.Count(static r => r.Score == 80));
            Assert.Equal(Enumerable.Range(1, 8).ToArray(), top5.Select(static r => r.Cid).Order().ToArray());
        }

        // 2. Spilled external merge sort TOP 5 WITH TIES on the same joined query must also return exact 8 rows!
        using (BoundSelect? plan = BoundSelect.Prepare(
            "SELECT TOP 5 C.CID, C.Score FROM P INNER JOIN C ON P.PID = C.PID ORDER BY C.Score DESC",
            db,
            out SqlFailure? bf))
        {
            Assert.Null(bf);
            using var tempStore = new MemorySqlTempStore();
            var options = new SqlExecutionOptions
            {
                Budget = new SqlExecutionBudget(ordinaryLimitBytes: 512, cleanupReserveBytes: 8192, residentDirectoryLimitBytes: 2048),
                TempStore = tempStore,
                MaxDirectoryEntries = 4,
                MaxMergeFanIn = 2,
            };
            using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, null, options, out SqlFailure? of);
            Assert.Null(of);
            var spilledTop = new List<(int Cid, int Score)>();
            while (!cur!.Eof)
            {
                Assert.True(cur.Read(0, out NativeVariant v0, out SqlFailure? f0), f0?.ToString());
                Assert.True(cur.Read(1, out NativeVariant v1, out SqlFailure? f1), f1?.ToString());
                spilledTop.Add(((int)v0.Int64, (int)v1.Int64));
                cur.MoveNext();
            }
            Assert.Equal(8, spilledTop.Count);
            AssertMonotonicDesc(spilledTop.Select(static r => r.Score));
            Assert.Equal(Enumerable.Range(1, 8).ToArray(), spilledTop.Select(static r => r.Cid).Order().ToArray());
        }

        // 3. LEFT JOIN with ORDER BY ties (includes parent 6 with NULL Score -> last under DESC).
        (int Pid, int? Score)[] leftJoin = ReadNullableSecondIntPairs(
            db,
            "SELECT P.PID, C.Score FROM P LEFT JOIN C ON P.PID = C.PID ORDER BY C.Score DESC",
            ResultKind.Dynaset);
        Assert.Equal(25, leftJoin.Length);
        Assert.Equal((6, (int?)null), leftJoin[^1]);
        AssertMonotonicDesc(leftJoin[..24].Select(static r => r.Score!.Value));

        // 4. GROUP BY with ties + TOP 2 WITH TIES: parents 1..5 have counts (7, 6, 6, 3, 2) -> TOP 2 includes both 6s (3 rows).
        (int Pid, int Cnt)[] grpTop2 = ReadIntPairs(
            db,
            "SELECT TOP 2 PID, Count(*) AS Cnt FROM C GROUP BY PID ORDER BY Count(*) DESC",
            ResultKind.Snapshot);
        Assert.Equal(3, grpTop2.Length);
        Assert.Equal(7, grpTop2[0].Cnt);
        Assert.Equal(6, grpTop2[1].Cnt);
        Assert.Equal(6, grpTop2[2].Cnt);
        Assert.Equal([2, 3], grpTop2[1..].Select(static r => r.Pid).Order().ToArray());

        // 5. DISTINCT + ORDER BY ties over joined table:
        // Grp 1 (PID 1..3) has Scores {100, 80, 50, 10}; Grp 2 (PID 4..5) has Scores {80, 50, 10} -> exact 7 distinct pairs.
        (int Grp, int Score)[] distJoin = ReadIntPairs(
            db,
            "SELECT DISTINCT P.Grp, C.Score FROM P INNER JOIN C ON P.PID = C.PID ORDER BY C.Score DESC",
            ResultKind.Dynaset);
        Assert.Equal(7, distJoin.Length);
        AssertMonotonicDesc(distJoin.Select(static r => r.Score));
    }

    [Fact]
    public void Unordered_dynaset_with_ignore_nulls_index_returns_all_rows_including_null_keys()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        ExecOk(db, "CREATE TABLE TIgn (ID LONG, K LONG, Label TEXT(10))");
        ExecOk(db, "CREATE INDEX IX_Ign ON TIgn (K) WITH IGNORE NULL");

        // Insert 4 non-NULL rows and 4 NULL-key rows interleaved.
        ExecOk(db, "INSERT INTO TIgn VALUES (1, Null, 'n1')");
        ExecOk(db, "INSERT INTO TIgn VALUES (2, 30, 'v30')");
        ExecOk(db, "INSERT INTO TIgn VALUES (3, Null, 'n2')");
        ExecOk(db, "INSERT INTO TIgn VALUES (4, 10, 'v10')");
        ExecOk(db, "INSERT INTO TIgn VALUES (5, Null, 'n3')");
        ExecOk(db, "INSERT INTO TIgn VALUES (6, 20, 'v20')");
        ExecOk(db, "INSERT INTO TIgn VALUES (7, Null, 'n4')");
        ExecOk(db, "INSERT INTO TIgn VALUES (8, 10, 'v10b')");

        int[] expectedAll = [1, 2, 3, 4, 5, 6, 7, 8];

        // 1. SQL SELECT * on Dynaset MUST return all 8 rows (never walk IX_Ign which omits the 4 NULL rows!).
        (int Id, int? K)[] sqlDyn = ReadNullableSecondIntPairs(db, "SELECT ID, K FROM TIgn", ResultKind.Dynaset);
        Assert.Equal(expectedAll, sqlDyn.Select(static r => r.Id).Order().ToArray());
        Assert.Equal(4, sqlDyn.Count(static r => r.K is null));

        // 2. ISAM PopulationCursor.Open (DAO OpenRecordset("TIgn", dbOpenDynaset)) MUST return all 8 rows!
        TableDefinition tIgn = db.Table("TIgn")!;
        using (PopulationCursor? pop = PopulationCursor.Open(
            new PageSource(db.Cache),
            FormatDescriptor.Jet4Family,
            tIgn,
            db.Image.PageCount,
            forwardOnly: false,
            out TraversalFailure? popFail,
            snapshot: false))
        {
            Assert.Null(popFail);
            Assert.NotNull(pop);
            ColumnDescriptor idCol = tIgn.Columns.Single(c => c.Name == "ID");
            ColumnDescriptor kCol = tIgn.Columns.Single(c => c.Name == "K");
            var ids = new List<int>();
            int nullCount = 0;
            while (!pop!.Eof)
            {
                FieldResult idRes = pop.Read(idCol);
                FieldResult kRes = pop.Read(kCol);
                Assert.True(idRes.Succeeded);
                Assert.True(kRes.Succeeded);
                ids.Add((int)idRes.Value.Integer);
                if (kRes.Value.Kind == NativeKind.Null)
                {
                    nullCount++;
                }
                _ = pop.MoveNext();
            }
            Assert.Equal(expectedAll, ids.Order().ToArray());
            Assert.Equal(4, nullCount);
        }

        // 3. Synthetic IgnoreNulls primary key on TIgn must ALSO skip the IgnoreNulls PK and return all 8 rows.
        TableDefinition syntheticIgnoreNullsPk = tIgn with
        {
            LogicalIndexes = [tIgn.LogicalIndexes[0] with { IndexType = FormatDescriptor.Jet4Family.IndexDescriptor.PrimaryKeyType }],
        };
        var overlayDb = new SingleTableOverlayDatabase(db, "TIgn", syntheticIgnoreNullsPk);
        (int Id, int? K)[] pkIgnDyn = ReadNullableSecondIntPairs(overlayDb, "SELECT ID, K FROM TIgn", ResultKind.Dynaset);
        Assert.Equal(expectedAll, pkIgnDyn.Select(static r => r.Id).Order().ToArray());
        Assert.Equal(4, pkIgnDyn.Count(static r => r.K is null));

        // 4. IgnoreNulls range WHERE (WHERE K >= 10): NULL rows do not match K >= 10, all 4 matching non-NULL rows returned.
        (int Id, int? K)[] rangeDyn = ReadNullableSecondIntPairs(db, "SELECT ID, K FROM TIgn WHERE K >= 10", ResultKind.Dynaset);
        Assert.Equal([2, 4, 6, 8], rangeDyn.Select(static r => r.Id).Order().ToArray());
    }

    [Fact]
    public void Previously_refused_dynaset_order_shapes_execute_deterministically_with_exact_multiset()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);

        // 1. Compound index without PK.
        ExecOk(db, "CREATE TABLE TComp (A LONG, B LONG, V TEXT(10))");
        ExecOk(db, "CREATE INDEX IX_Comp ON TComp (A, B DESC)");
        ExecOk(db, "INSERT INTO TComp VALUES (2, 10, 'r1')");
        ExecOk(db, "INSERT INTO TComp VALUES (1, 30, 'r2')");
        ExecOk(db, "INSERT INTO TComp VALUES (1, 20, 'r3')");
        ExecOk(db, "INSERT INTO TComp VALUES (3, Null, 'r4')");
        Assert.Equal([1, 1, 2, 3], ReadInts(db, "SELECT A FROM TComp", ResultKind.Dynaset).Order().ToArray());
        Assert.Equal([1, 1, 2], ReadInts(db, "SELECT A FROM TComp WHERE A <= 2", ResultKind.Dynaset).Order().ToArray());

        // 2. WHERE col = 1 OR col = 2 on indexed column.
        ExecOk(db, "CREATE TABLE TOr (ID LONG CONSTRAINT PK_TOr PRIMARY KEY, K LONG)");
        ExecOk(db, "CREATE INDEX IX_TOr_K ON TOr (K)");
        for (int i = 1; i <= 10; i++)
        {
            ExecOk(db, $"INSERT INTO TOr VALUES ({i}, {i % 4})");
        }
        Assert.Equal([1, 2, 5, 6, 9, 10], ReadInts(db, "SELECT ID FROM TOr WHERE K = 1 OR K = 2", ResultKind.Dynaset).Order().ToArray());

        // 3. Parameterized PK range on single-column PK.
        using (BoundSelect? plan = BoundSelect.Prepare("PARAMETERS lo Long, hi Long; SELECT ID FROM TOr WHERE ID >= lo AND ID <= hi", db, out SqlFailure? bf))
        {
            Assert.Null(bf);
            NativeVariant lo = new() { Vt = (ushort)VarType.I4, Int64 = 3 };
            NativeVariant hi = new() { Vt = (ushort)VarType.I4, Int64 = 7 };
            using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Dynaset, [lo, hi], out SqlFailure? of);
            Assert.Null(of);
            var ids = new List<int>();
            while (!cur!.Eof)
            {
                Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
                ids.Add((int)v.Int64);
                cur.MoveNext();
            }
            Assert.Equal([3, 4, 5, 6, 7], ids.Order().ToArray());
        }

        // 4. Leading-wildcard LIKE '*a' on indexed Text column.
        ExecOk(db, "CREATE TABLE TLike (ID LONG CONSTRAINT PK_TLike PRIMARY KEY, Name TEXT(20))");
        ExecOk(db, "CREATE INDEX IX_TLike_N ON TLike (Name)");
        ExecOk(db, "INSERT INTO TLike VALUES (1, 'alpha')");
        ExecOk(db, "INSERT INTO TLike VALUES (2, 'beta')");
        ExecOk(db, "INSERT INTO TLike VALUES (3, 'gamma')");
        ExecOk(db, "INSERT INTO TLike VALUES (4, 'delta')");
        ExecOk(db, "INSERT INTO TLike VALUES (5, 'epsilon')");
        Assert.Equal([1, 2, 3, 4], ReadInts(db, "SELECT ID FROM TLike WHERE Name LIKE '*a'", ResultKind.Dynaset).Order().ToArray());

        // 5. Stale DistinctCount counter (two non-PK single-column indexes with stale UniqueEntryCount).
        ExecOk(db, "CREATE TABLE TStale (ID LONG, A LONG, B LONG)");
        ExecOk(db, "CREATE INDEX IX_Stale_A ON TStale (A)");
        ExecOk(db, "CREATE INDEX IX_Stale_B ON TStale (B)");
        for (int i = 1; i <= 8; i++)
        {
            ExecOk(db, $"INSERT INTO TStale VALUES ({i}, {i % 2}, {i % 4})");
        }
        TableDefinition tStale = db.Table("TStale")!;
        PhysicalIndex[] stalePhys = tStale.PhysicalIndexes.Select(pi => pi with { UniqueEntryCount = 1 }).ToArray();
        var staleDb = new SingleTableOverlayDatabase(db, "TStale", tStale with { PhysicalIndexes = stalePhys });
        Assert.Equal(Enumerable.Range(1, 8).ToArray(), ReadInts(staleDb, "SELECT ID FROM TStale", ResultKind.Dynaset).Order().ToArray());

        // 6. Both-sides-multi-page join dynaset.
        ExecOk(db, "CREATE TABLE MpA (K LONG CONSTRAINT PK_MpA PRIMARY KEY, Pad TEXT(200))");
        ExecOk(db, "CREATE TABLE MpB (K LONG CONSTRAINT PK_MpB PRIMARY KEY, Pad TEXT(200))");
        string pad = new('z', 190);
        for (int i = 1; i <= 30; i++)
        {
            ExecOk(db, $"INSERT INTO MpA VALUES ({i}, '{pad}')");
            ExecOk(db, $"INSERT INTO MpB VALUES ({i}, '{pad}')");
        }
        Assert.True(db.OpenRows(db.Table("MpA")!, out _)!.Scan.Navigator.PageCount > 1);
        Assert.True(db.OpenRows(db.Table("MpB")!, out _)!.Scan.Navigator.PageCount > 1);
        (int A, int B)[] mpJoined = ReadIntPairs(
            db,
            "SELECT MpA.K, MpB.K FROM MpA INNER JOIN MpB ON MpA.K = MpB.K",
            ResultKind.Dynaset);
        Assert.Equal(
            Enumerable.Range(1, 30).Select(i => (i, i)).ToArray(),
            mpJoined.OrderBy(static r => r.A).ToArray());
    }

    private static void ExecOk(WritableSqlFixture db, string sql)
    {
        ActionOutcome res = ActionExecutor.Execute(sql, db, options: 128);
        Assert.True(res.Succeeded, $"{sql}: {res.Failure}");
    }

    private static int[] ReadInts(ISqlDatabase db, string sql, ResultKind kind)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bf);
        Assert.True(bf is null, $"{sql}: {bf}");
        using SelectCursor? cur = SelectCursor.Open(plan!, db, kind, [], out SqlFailure? of);
        Assert.True(of is null, $"{sql}: {of}");
        var list = new List<int>();
        while (!cur!.Eof)
        {
            Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? rf), $"{sql}: {rf}");
            list.Add((int)v.Int64);
            cur.MoveNext();
            Assert.Null(cur.FetchFailure);
        }
        return [.. list];
    }

    private static (int, int)[] ReadIntPairs(ISqlDatabase db, string sql, ResultKind kind)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bf);
        Assert.True(bf is null, $"{sql}: {bf}");
        using SelectCursor? cur = SelectCursor.Open(plan!, db, kind, [], out SqlFailure? of);
        Assert.True(of is null, $"{sql}: {of}");
        var list = new List<(int, int)>();
        while (!cur!.Eof)
        {
            Assert.True(cur.Read(0, out NativeVariant v0, out SqlFailure? f0), $"{sql}: {f0}");
            Assert.True(cur.Read(1, out NativeVariant v1, out SqlFailure? f1), $"{sql}: {f1}");
            list.Add(((int)v0.Int64, (int)v1.Int64));
            cur.MoveNext();
            Assert.Null(cur.FetchFailure);
        }
        return [.. list];
    }

    private static (int, int?)[] ReadNullableSecondIntPairs(ISqlDatabase db, string sql, ResultKind kind)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bf);
        Assert.True(bf is null, $"{sql}: {bf}");
        using SelectCursor? cur = SelectCursor.Open(plan!, db, kind, [], out SqlFailure? of);
        Assert.True(of is null, $"{sql}: {of}");
        var list = new List<(int, int?)>();
        while (!cur!.Eof)
        {
            Assert.True(cur.Read(0, out NativeVariant v0, out SqlFailure? f0), $"{sql}: {f0}");
            Assert.True(cur.Read(1, out NativeVariant v1, out SqlFailure? f1), $"{sql}: {f1}");
            int? second = v1.Vt == (ushort)VarType.Null ? null : (int)v1.Int64;
            list.Add(((int)v0.Int64, second));
            cur.MoveNext();
            Assert.Null(cur.FetchFailure);
        }
        return [.. list];
    }

    private static void AssertMonotonicAsc(IEnumerable<int> keys)
    {
        int prev = int.MinValue;
        foreach (int k in keys)
        {
            Assert.True(k >= prev, $"Expected ASC monotonicity: {k} >= {prev}");
            prev = k;
        }
    }

    private static void AssertMonotonicDesc(IEnumerable<int> keys)
    {
        int prev = int.MaxValue;
        foreach (int k in keys)
        {
            Assert.True(k <= prev, $"Expected DESC monotonicity: {k} <= {prev}");
            prev = k;
        }
    }

    private sealed class SingleTableOverlayDatabase(ISqlDatabase inner, string tableName, TableDefinition replacement) : ISqlDatabase
    {
        public TableDefinition? Table(string name) =>
            string.Equals(name, tableName, StringComparison.OrdinalIgnoreCase) ? replacement : inner.Table(name);

        public bool IsQuery(string name) => inner.IsQuery(name);

        public RowReader? OpenRows(TableDefinition table, out string? failure) => inner.OpenRows(table, out failure);

        public IndexNavigator? OpenIndex(TableDefinition table, PhysicalIndex index, out string? failure) => inner.OpenIndex(table, index, out failure);

        public CalcDb.Values.Scalar.ExpressionContext Context => inner.Context;
    }

    [Fact]
    public void Top_level_unordered_join_evaluates_projected_udf_lazily_on_read_not_eagerly_at_open()
    {
        // Gate 4 Finding 1 regression: top-level cursors skip Ambiguous(rows) at Open, so projected UDFs/volatiles
        // on unordered joins are NOT eagerly invoked during Open and are evaluated lazily on Read.
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        ExecOk(db, "CREATE TABLE LA (ID LONG CONSTRAINT PK_LA PRIMARY KEY)");
        ExecOk(db, "CREATE TABLE LB (ID LONG CONSTRAINT PK_LB PRIMARY KEY)");
        ExecOk(db, "INSERT INTO LA VALUES (1)");
        ExecOk(db, "INSERT INTO LA VALUES (2)");
        ExecOk(db, "INSERT INTO LB VALUES (10)");
        ExecOk(db, "INSERT INTO LB VALUES (20)");

        int udfCalls = 0;
        string cap = HostCapabilityIds.OptInDnaHost("Wave219Host", "TrackLazy");
        var publisher = new SandboxPolicyPublisher(SandboxPolicy.CreateOptInDnaHost([cap], SandboxMode.Mode2, allowAccessHostFunctions: true));
        using var scope = new HostOperationScope();
        var registry = new HostFunctionRegistry();
        using var owner = new DelegateInvokerOwner("Wave219Host", req =>
        {
            udfCalls++;
            int arg = (int)req.Arguments[0].ReadBorrowedVariant().Int64;
            return HostInvokeOutcome.Success(OwnedVariant.FromDouble((arg * 100.0) + udfCalls));
        });
        registry.Register(new FunctionRegistration
        {
            CanonicalName = "TrackLazy",
            ProviderIdentity = "Wave219Host",
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            ArgumentContracts = [ArgumentContract.ByValTyped("id", 0, VarType.I4)],
            PolicyCapabilityIdentity = cap,
            InvokerOwner = owner,
        });
        publisher.GrantCapability(cap);
        ExpressionHostContext hostCtx = ExpressionHostContext.OptInDnaHost(registry, publisher, operationScope: scope);

        using BoundSelect? plan = BoundSelect.Prepare(
            "SELECT LA.ID, TrackLazy(LA.ID) AS U FROM LA, LB",
            db,
            out SqlFailure? bindFail,
            hostContext: hostCtx);
        Assert.Null(bindFail);

        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? openFail);
        Assert.Null(openFail);
        // Zero eager UDF calls at Open!
        Assert.Equal(0, udfCalls);

        Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
        Assert.True(cur.Read(1, out _, out SqlFailure? rf0), rf0?.ToString());
        Assert.Equal(1, udfCalls);

        int rows = 1;
        while (cur.MoveNext() == MoveOutcome.Moved)
        {
            Assert.True(cur.Read(1, out _, out SqlFailure? rf), rf?.ToString());
            rows++;
        }
        Assert.Equal(4, rows);
        Assert.Equal(4, udfCalls);
    }

    private sealed class DelegateInvokerOwner(
        string providerIdentity,
        Func<HostInvokeRequest, HostInvokeOutcome> invoke) : IHostInvokerOwner
    {
        public string ProviderIdentity { get; } = providerIdentity;
        public long ProviderIncarnation => 1;
        public HostApartmentContext ApartmentContext => HostApartmentContext.Portable;
        public IHostInvokerOwner Retain() => this;
        public HostInvokeOutcome Invoke(HostInvokeRequest request) => invoke(request);
        public void Dispose()
        {
        }
    }
}
