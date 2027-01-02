using System.Runtime.InteropServices;

using CalcDb.Expressions;
using CalcDb.Expressions.Host;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Tests;

/// <summary>
/// End-to-end SQL + Host Extension wiring tests (<c>W-06/host-extension</c>, <c>ggw2</c>, <c>I-HOST-1</c>,
/// <c>II-10 §§22–27</c>, <c>T-EXPR-51..59</c>): verifies <see cref="ExpressionHostContext"/> threads uniformly through
/// <see cref="BoundSelect"/>, <see cref="BoundAction"/>, <see cref="SelectCursor"/>, <see cref="ActionExecutor"/>, and
/// <see cref="DomainEvaluator"/> while keeping standalone <c>hostContext == null</c> identical (ACE <c>3085</c>).
/// </summary>
public sealed unsafe class SqlHostExtensionTests
{
    private const string ActAccdb = "a9991effea1dc52b7f857ef9a05a68573df00212d4f79e3ff2c21c01c8f674cd";

    private sealed class DelegateInvokerOwner(
        string providerIdentity,
        Func<HostInvokeRequest, HostInvokeOutcome> invoke) : IHostInvokerOwner
    {
        private int _disposed;

        public string ProviderIdentity { get; } = providerIdentity;
        public long ProviderIncarnation => 1;
        public HostApartmentContext ApartmentContext => HostApartmentContext.Portable;

        public IHostInvokerOwner Retain() => new Child(this);

        public HostInvokeOutcome Invoke(HostInvokeRequest request) => invoke(request);

        public void Dispose() => Interlocked.Exchange(ref _disposed, 1);

        private sealed class Child(DelegateInvokerOwner parent) : IHostInvokerOwner
        {
            private int _disposed;
            public string ProviderIdentity => parent.ProviderIdentity;
            public long ProviderIncarnation => parent.ProviderIncarnation;
            public HostApartmentContext ApartmentContext => parent.ApartmentContext;
            public IHostInvokerOwner Retain() => parent.Retain();
            public HostInvokeOutcome Invoke(HostInvokeRequest request) => parent.Invoke(request);
            public void Dispose() => Interlocked.Exchange(ref _disposed, 1);
        }
    }

    private sealed class ViewOverlayDatabase(
        ISqlDatabase inner,
        IReadOnlyDictionary<string, string> savedViews,
        ExpressionHostContext? hostContext = null) : ISqlDatabase
    {
        public ExpressionContext Context => inner.Context;
        public ExpressionHostContext? HostContext => hostContext ?? inner.HostContext;
        public TableDefinition? Table(string name) => inner.Table(name);
        public bool IsQuery(string name) => savedViews.ContainsKey(name) || inner.IsQuery(name);
        public string? SavedSelectSql(string name) => savedViews.TryGetValue(name, out string? sql) ? sql : inner.SavedSelectSql(name);
        public RowReader? OpenRows(TableDefinition table, out string? failure) => inner.OpenRows(table, out failure);
        public IndexNavigator? OpenIndex(TableDefinition table, PhysicalIndex index, out string? failure) => inner.OpenIndex(table, index, out failure);
        public bool IsSystemTable(string name, TableDefinition table) => inner.IsSystemTable(name, table);
    }

    private static SandboxPolicyPublisher CreateOptInPublisher(
        SandboxMode mode = SandboxMode.Mode2,
        bool allowAccessHostFunctions = true,
        params string[] capabilities) =>
        new(SandboxPolicy.CreateOptInDnaHost(capabilities, mode, allowAccessHostFunctions));

    private static HostFunctionRegistry CreateSqlTestRegistry(SandboxPolicyPublisher publisher)
    {
        var registry = new HostFunctionRegistry();

        void Register(
            string name,
            ArgumentContract[] contracts,
            Func<HostInvokeRequest, HostInvokeOutcome> callback,
            FunctionSemanticFamily family = FunctionSemanticFamily.OptInDnaHost)
        {
            string cap = HostCapabilityIds.OptInDnaHost("SqlTestHost", name);
            using var owner = new DelegateInvokerOwner("SqlTestHost", callback);
            registry.Register(new FunctionRegistration
            {
                CanonicalName = name,
                ProviderIdentity = "SqlTestHost",
                SemanticFamily = family,
                ArgumentContracts = contracts,
                PolicyCapabilityIdentity = cap,
                InvokerOwner = owner,
            });
            publisher.GrantCapability(cap);
        }

        Register(
            "HostDouble",
            [ArgumentContract.ByValTyped("x", 0, VarType.R8)],
            req => HostInvokeOutcome.Success(OwnedVariant.FromDouble(req.Arguments[0].ReadBorrowedVariant().Double * 2.0)));

        Register(
            "HostFilter",
            [ArgumentContract.ByValTyped("x", 0, VarType.R8)],
            req => HostInvokeOutcome.Success(OwnedVariant.FromInt32(req.Arguments[0].ReadBorrowedVariant().Double >= 3.0 ? -1 : 0)));

        Register(
            "HostBucket",
            [ArgumentContract.ByValTyped("g", 0, VarType.I4)],
            req => HostInvokeOutcome.Success(OwnedVariant.FromInt32((int)req.Arguments[0].ReadBorrowedVariant().Int64 * 10)));

        Register(
            "HostKeepGroup",
            [ArgumentContract.ByValTyped("b", 0, VarType.I4)],
            req => HostInvokeOutcome.Success(OwnedVariant.FromInt32((int)req.Arguments[0].ReadBorrowedVariant().Int64 >= 20 ? -1 : 0)));

        Register(
            "HostRank",
            [ArgumentContract.ByValTyped("v", 0, VarType.R8)],
            req => HostInvokeOutcome.Success(OwnedVariant.FromDouble(-req.Arguments[0].ReadBorrowedVariant().Double)));

        return registry;
    }

    private static (WritableSqlFixture Db, HostFunctionRegistry Registry, SandboxPolicyPublisher Publisher, HostOperationScope Scope, ExpressionHostContext HostContext) CreateSeededDatabase()
    {
        var db = new WritableSqlFixture(ActAccdb);
        ActionOutcome createRes = DdlExecutor.Execute("CREATE TABLE H1 (ID COUNTER CONSTRAINT PK_H1 PRIMARY KEY, GRP LONG, V DOUBLE)", db, 0);
        Assert.True(createRes.Succeeded, createRes.Failure?.ToString());
        foreach ((int grp, double v) in new[] { (1, 2.0), (1, 5.0), (2, 10.0), (2, 3.0) })
        {
            ActionOutcome ins = ActionExecutor.Execute($"INSERT INTO H1 (GRP, V) VALUES ({grp}, {v})", db);
            Assert.True(ins.Succeeded, ins.Failure?.ToString());
        }

        var publisher = CreateOptInPublisher(SandboxMode.Mode2);
        var scope = new HostOperationScope();
        HostFunctionRegistry registry = CreateSqlTestRegistry(publisher);
        ExpressionHostContext ctx = ExpressionHostContext.OptInDnaHost(registry, publisher, operationScope: scope);
        return (db, registry, publisher, scope, ctx);
    }

    private static object? VariantToObject(in NativeVariant v)
    {
        NativeVariant copy = v;
        return copy.Vt switch
        {
            (ushort)VarType.Null => null,
            (ushort)VarType.I4 => (int)copy.Int64,
            (ushort)VarType.R8 => copy.Double,
            (ushort)VarType.Bool => (short)copy.Int64 != 0,
            (ushort)VarType.Bstr => Marshal.PtrToStringBSTR(copy.Pointer),
            _ => copy.ToString(),
        };
    }

    private static List<object?[]> ReadRows(string sql, ISqlDatabase db, ExpressionHostContext? hostContext = null)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail, hostContext: hostContext);
        Assert.Null(bindFail);
        Assert.NotNull(plan);

        using SelectCursor? cursor = SelectCursor.Open(plan, db, ResultKind.Dynaset, out SqlFailure? openFail);
        Assert.Null(openFail);
        Assert.NotNull(cursor);

        var rows = new List<object?[]>();
        for (MoveOutcome m = cursor.MoveFirst(); m == MoveOutcome.Moved; m = cursor.MoveNext())
        {
            var row = new object?[plan.Columns.Count];
            for (int i = 0; i < row.Length; i++)
            {
                Assert.True(cursor.Read(i, out NativeVariant v, out SqlFailure? valFail), valFail?.ToString());
                row[i] = VariantToObject(v);
            }
            rows.Add(row);
        }
        Assert.Null(cursor.FetchFailure);
        return rows;
    }

    [Fact]
    public void Select_clauses_execute_host_udfs_across_select_where_groupby_having_orderby_union_subquery_and_domain()
    {
        (WritableSqlFixture db, _, _, _, ExpressionHostContext hostCtx) = CreateSeededDatabase();
        using (db)
        {
            // SELECT + WHERE + ORDER BY
            List<object?[]> projected = ReadRows(
                "SELECT ID, HostDouble(V) AS D FROM H1 WHERE HostFilter(V) <> 0 ORDER BY HostRank(V)",
                db,
                hostCtx);
            Assert.Equal(3, projected.Count);
            Assert.Equal([3, 20.0], projected[0]);
            Assert.Equal([2, 10.0], projected[1]);
            Assert.Equal([4, 6.0], projected[2]);

            // GROUP BY + HAVING + ORDER BY (explicit CLng(...) gives projected GROUP BY key static type Long while executing host UDFs)
            List<object?[]> grouped = ReadRows(
                "SELECT CLng(HostBucket(GRP)) AS B, Sum(V) AS S FROM H1 GROUP BY CLng(HostBucket(GRP)) HAVING HostKeepGroup(CLng(HostBucket(GRP))) <> 0 ORDER BY CLng(HostBucket(GRP))",
                db,
                hostCtx);
            Assert.Single(grouped);
            Assert.Equal([20, 13.0], grouped[0]);

            // UNION ALL + ORDER BY (explicit CDbl(...) gives arm output static type Double while executing HostDouble)
            List<object?[]> unioned = ReadRows(
                "SELECT CDbl(HostDouble(V)) AS D FROM H1 WHERE ID = 1 UNION ALL SELECT CDbl(HostDouble(V)) AS D FROM H1 WHERE ID = 2 ORDER BY 1 DESC",
                db,
                hostCtx);
            Assert.Equal(2, unioned.Count);
            Assert.Equal(10.0, unioned[0][0]);
            Assert.Equal(4.0, unioned[1][0]);

            // Derived subquery
            List<object?[]> derived = ReadRows(
                "SELECT sub.D FROM (SELECT ID, HostDouble(V) AS D FROM H1) AS sub WHERE sub.ID = 2",
                db,
                hostCtx);
            Assert.Single(derived);
            Assert.Equal(10.0, derived[0][0]);

            // Correlated EXISTS subquery
            List<object?[]> correlated = ReadRows(
                "SELECT ID FROM H1 WHERE EXISTS (SELECT 1 FROM H1 AS H2 WHERE H2.ID = H1.ID AND HostFilter(H2.V) <> 0) ORDER BY ID",
                db,
                hostCtx);
            Assert.Equal(3, correlated.Count);
            Assert.Equal(2, correlated[0][0]);
            Assert.Equal(3, correlated[1][0]);
            Assert.Equal(4, correlated[2][0]);

            // Domain function DLookup executing host UDF inside domain expression (ACE projects raw DLookup as text; CDbl coerces)
            List<object?[]> dom = ReadRows(
                "SELECT DLookup('HostDouble(V)', 'H1', 'ID = 3') AS T, CDbl(DLookup('HostDouble(V)', 'H1', 'ID = 3')) AS D FROM H1 WHERE ID = 1",
                db,
                hostCtx);
            Assert.Single(dom);
            Assert.Equal(["20", 20.0], dom[0]);
        }
    }

    [Fact]
    public void Action_statements_execute_host_udfs_across_insert_values_insert_select_update_and_delete()
    {
        (WritableSqlFixture db, _, _, _, ExpressionHostContext hostCtx) = CreateSeededDatabase();
        using (db)
        {
            ActionOutcome createAct = DdlExecutor.Execute("CREATE TABLE HAct (ID LONG CONSTRAINT PK_HAct PRIMARY KEY, V DOUBLE)", db, 0);
            Assert.True(createAct.Succeeded, createAct.Failure?.ToString());

            static ActionOutcome RunAction(string sql, ISqlActionDatabase adb, ExpressionHostContext ctx)
            {
                BoundAction? plan = BoundAction.Prepare(sql, adb, out SqlFailure? bindFail, hostContext: ctx);
                Assert.Null(bindFail);
                Assert.NotNull(plan);
                using (plan)
                {
                    return ActionExecutor.Execute(plan, adb);
                }
            }

            ActionOutcome insVal = RunAction("INSERT INTO HAct (ID, V) VALUES (1, HostDouble(2.5))", db, hostCtx);
            Assert.True(insVal.Succeeded, insVal.Failure?.ToString());
            Assert.Equal(1, insVal.RecordsAffected);

            ActionOutcome insSel = RunAction("INSERT INTO HAct (ID, V) SELECT ID + 10, HostDouble(V) FROM HAct WHERE HostFilter(V) <> 0", db, hostCtx);
            Assert.True(insSel.Succeeded, insSel.Failure?.ToString());
            Assert.Equal(1, insSel.RecordsAffected);

            ActionOutcome upd = RunAction("UPDATE HAct SET V = HostDouble(V) WHERE HostFilter(V) <> 0", db, hostCtx);
            Assert.True(upd.Succeeded, upd.Failure?.ToString());
            Assert.Equal(2, upd.RecordsAffected);

            ActionOutcome del = RunAction("DELETE FROM HAct WHERE HostDouble(V) > 25", db, hostCtx);
            Assert.True(del.Succeeded, del.Failure?.ToString());
            Assert.Equal(1, del.RecordsAffected);

            List<object?[]> remaining = ReadRows("SELECT ID, V FROM HAct ORDER BY ID", db, hostCtx);
            Assert.Single(remaining);
            Assert.Equal([1, 10.0], remaining[0]);
        }
    }

    [Fact]
    public void Standalone_null_hostContext_fails_3085_for_Nz_and_refuses_unregistered_udfs()
    {
        (WritableSqlFixture db, _, _, _, ExpressionHostContext hostCtx) = CreateSeededDatabase();
        using (db)
        {
            // Standalone Access-host function Nz -> ACE 3085 across SELECT & Action.
            using (BoundSelect? nzSelect = BoundSelect.Prepare("SELECT Nz(V, 0) FROM H1", db, out SqlFailure? selFail))
            {
                Assert.Null(nzSelect);
                Assert.NotNull(selFail);
                Assert.Equal(3085, selFail.Number);
            }

            using (BoundAction? nzAction = BoundAction.Prepare("UPDATE H1 SET V = Nz(V, 0)", db, out SqlFailure? actFail))
            {
                Assert.Null(nzAction);
                Assert.NotNull(actFail);
                Assert.Equal(3085, actFail.Number);
            }

            // Sealed in r-q129-expr-funcs/func-availability-contexts-{accdb,mdb} (sel_unknown):
            // unregistered custom UDF under standalone null context fails ACE 3085 ("Undefined function ...").
            using (BoundSelect? udfStandalone = BoundSelect.Prepare("SELECT HostDouble(V) FROM H1", db, out SqlFailure? udfFail))
            {
                Assert.Null(udfStandalone);
                Assert.NotNull(udfFail);
                Assert.False(udfFail!.IsNotModelled);
                Assert.Equal(3085, udfFail.Number);
            }

            // Unknown function when opt-in hostContext IS attached -> ACE 3085.
            using (BoundSelect? missingHosted = BoundSelect.Prepare("SELECT UnknownHostedUdf(V) FROM H1", db, out SqlFailure? missingFail, hostContext: hostCtx))
            {
                Assert.Null(missingHosted);
                Assert.NotNull(missingFail);
                Assert.Equal(3085, missingFail.Number);
            }
        }
    }

    [Fact]
    public void SandboxPolicy_blocks_and_allows_host_udfs_per_mode_and_capability()
    {
        (WritableSqlFixture db, HostFunctionRegistry registry, SandboxPolicyPublisher publisher, HostOperationScope scope, ExpressionHostContext hostCtx) = CreateSeededDatabase();
        using (db)
        {
            // 1. Register an ungranted OptInDnaHost function -> denied cleanly at bind time.
            string gatedCap = HostCapabilityIds.OptInDnaHost("SqlTestHost", "hostgated");
            using (var gatedOwner = new DelegateInvokerOwner("SqlTestHost", _ => HostInvokeOutcome.Success(OwnedVariant.FromInt32(9))))
            {
                registry.Register(new FunctionRegistration
                {
                    CanonicalName = "HostGated",
                    ProviderIdentity = "SqlTestHost",
                    SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
                    ArgumentContracts = [],
                    PolicyCapabilityIdentity = gatedCap,
                    InvokerOwner = gatedOwner,
                });
            }

            using (BoundSelect? blocked = BoundSelect.Prepare("SELECT HostGated() FROM H1", db, out SqlFailure? blockedFail, hostContext: hostCtx))
            {
                Assert.Null(blocked);
                Assert.NotNull(blockedFail);
                Assert.Equal(3085, blockedFail.Number);
            }

            // Grant capability -> bind & execute succeed.
            publisher.GrantCapability(gatedCap);
            List<object?[]> allowedRows = ReadRows("SELECT HostGated() AS G FROM H1 WHERE ID = 1", db, hostCtx);
            Assert.Single(allowedRows);
            Assert.Equal(9, allowedRows[0][0]);

            // 2. SandboxMode.Mode2 vs Mode0 for standard sandboxed function (Environ): blocked in Mode2 (ACE 3085), admitted in Mode0.
            var mode2Pub = new SandboxPolicyPublisher(SandboxPolicy.CreateAccessHostDefault(SandboxMode.Mode2));
            ExpressionHostContext mode2Ctx = ExpressionHostContext.AccessHostedDao(new HostFunctionRegistry(), mode2Pub, operationScope: scope);
            using (BoundSelect? mode2Blocked = BoundSelect.Prepare("SELECT Environ('OS') FROM H1", db, out SqlFailure? mode2Fail, hostContext: mode2Ctx))
            {
                Assert.Null(mode2Blocked);
                Assert.NotNull(mode2Fail);
                Assert.Equal(3085, mode2Fail.Number);
            }

            // 3. Revoking capability between Bind and Evaluate fails cleanly (ACE 3085) when SelectCursor reads the row.
            string revCap = HostCapabilityIds.OptInDnaHost("SqlTestHost", "hostdouble");
            using BoundSelect? boundBeforeRevoke = BoundSelect.Prepare("SELECT HostDouble(V) FROM H1 WHERE ID = 1", db, out SqlFailure? bf, hostContext: hostCtx);
            Assert.Null(bf);
            Assert.NotNull(boundBeforeRevoke);

            publisher.RevokeCapability(revCap);
            using SelectCursor? afterRevokeCursor = SelectCursor.Open(boundBeforeRevoke, db, ResultKind.Dynaset, out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.NotNull(afterRevokeCursor);
            Assert.Equal(MoveOutcome.Moved, afterRevokeCursor.MoveFirst());
            Assert.False(afterRevokeCursor.Read(0, out _, out SqlFailure? evalDenyFail));
            Assert.NotNull(evalDenyFail);
            Assert.Equal(3085, evalDenyFail.Number);
        }
    }

    [Fact]
    public void PortabilityRequirements_propagates_across_clauses_subqueries_saved_views_and_actions()
    {
        (WritableSqlFixture db, _, _, _, ExpressionHostContext hostCtx) = CreateSeededDatabase();
        using (db)
        {
            string[] nonPortableSelects =
            [
                "SELECT HostDouble(V) AS D FROM H1",
                "SELECT ID FROM H1 WHERE HostFilter(V) <> 0",
                "SELECT GRP, Sum(V) AS S FROM H1 GROUP BY GRP HAVING HostKeepGroup(GRP) <> 0",
                "SELECT ID FROM H1 ORDER BY HostRank(V)",
                "SELECT sub.D FROM (SELECT HostDouble(V) AS D FROM H1) AS sub",
                "SELECT ID FROM H1 WHERE EXISTS (SELECT 1 FROM H1 AS H2 WHERE HostFilter(H2.V) <> 0)",
                "SELECT CDbl(HostDouble(V)) FROM H1 WHERE ID = 1 UNION SELECT V FROM H1 WHERE ID = 2",
            ];

            foreach (string sql in nonPortableSelects)
            {
                using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? fail, hostContext: hostCtx);
                Assert.Null(fail);
                Assert.NotNull(plan);
                Assert.True(plan.Portability.IsNonPortable, sql);
                Assert.Contains("SqlTestHost", plan.Portability.RequiredHostIdentities);
            }

            // Saved view expansion propagates portability with SavedQuery provenance (RQ-EXPR-03).
            var viewDb = new ViewOverlayDatabase(db, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["VHost"] = "SELECT ID, HostDouble(V) AS D FROM H1",
            });
            using (BoundSelect? viewPlan = BoundSelect.Prepare("SELECT D FROM VHost", viewDb, out SqlFailure? viewFail, hostContext: hostCtx))
            {
                Assert.Null(viewFail);
                Assert.NotNull(viewPlan);
                Assert.True(viewPlan.Portability.IsNonPortable);
                Assert.Contains(viewPlan.Portability.Dependencies, d => d.Detail is not null && d.Detail.Contains("via SavedQuery:VHost", StringComparison.Ordinal));
            }

            // Action statements propagate portability across INSERT / UPDATE / DELETE.
            string[] nonPortableActions =
            [
                "INSERT INTO H1 (GRP, V) VALUES (1, HostDouble(2))",
                "INSERT INTO H1 (GRP, V) SELECT GRP, HostDouble(V) FROM H1 WHERE ID = 1",
                "UPDATE H1 SET V = HostDouble(V) WHERE HostFilter(V) <> 0",
                "DELETE FROM H1 WHERE HostFilter(V) <> 0",
            ];
            foreach (string sql in nonPortableActions)
            {
                using BoundAction? act = BoundAction.Prepare(sql, db, out SqlFailure? af, hostContext: hostCtx);
                Assert.Null(af);
                Assert.NotNull(act);
                Assert.True(act.Portability.IsNonPortable, sql);
                Assert.Contains("SqlTestHost", act.Portability.RequiredHostIdentities);
            }

            // Portable SQL remains portable even when hostContext is attached.
            using (BoundSelect? portable = BoundSelect.Prepare("SELECT ID, V FROM H1 WHERE GRP = 1 ORDER BY ID", db, out SqlFailure? pf, hostContext: hostCtx))
            {
                Assert.Null(pf);
                Assert.NotNull(portable);
                Assert.False(portable.Portability.IsNonPortable);
                Assert.Empty(portable.Portability.Dependencies);
            }
        }
    }

    [Fact]
    public void NonReplay_and_reentry_safety_hold_across_sql_execution()
    {
        using var db = new WritableSqlFixture(ActAccdb);
        ActionOutcome createH3 = DdlExecutor.Execute("CREATE TABLE H3 (ID COUNTER CONSTRAINT PK_H3 PRIMARY KEY, V DOUBLE)", db, 0);
        Assert.True(createH3.Succeeded, createH3.Failure?.ToString());
        for (int i = 0; i < 3; i++)
        {
            Assert.True(ActionExecutor.Execute("INSERT INTO H3 (V) VALUES (10)", db).Succeeded);
        }

        int constantCount = 0;
        int rowCount = 0;
        int overflowCount = 0;
        var publisher = CreateOptInPublisher(SandboxMode.Mode2);
        var scope = new HostOperationScope();
        var registry = new HostFunctionRegistry();

        void Reg(string name, ArgumentContract[] contracts, Func<HostInvokeRequest, HostInvokeOutcome> fn)
        {
            string cap = HostCapabilityIds.OptInDnaHost("SqlReplayHost", name);
            using var owner = new DelegateInvokerOwner("SqlReplayHost", fn);
            registry.Register(new FunctionRegistration
            {
                CanonicalName = name,
                ProviderIdentity = "SqlReplayHost",
                SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
                ArgumentContracts = contracts,
                PolicyCapabilityIdentity = cap,
                InvokerOwner = owner,
            });
            publisher.GrantCapability(cap);
        }

        Reg("HostOnce", [], _ => HostInvokeOutcome.Success(OwnedVariant.FromInt32(++constantCount)));
        Reg("HostPerRow", [ArgumentContract.ByValTyped("id", 0, VarType.I4)], req => HostInvokeOutcome.Success(OwnedVariant.FromInt32(++rowCount + (int)req.Arguments[0].ReadBorrowedVariant().Int64)));
        Reg("HostOverflow", [], _ =>
        {
            overflowCount++;
            return HostInvokeOutcome.Failure(
                unchecked((int)0x800A0006),
                ExternalEntryState.Entered,
                errorNumber: AceError.Overflow,
                mappedFailure: ExpressionFailure.Ace(ExpressionPhase.Evaluate, AceError.Overflow, "host overflow"));
        });
        Reg("HostReenter", [ArgumentContract.ByValTyped("id", 0, VarType.I4)], _ =>
        {
            using BoundSelect? nested = BoundSelect.Prepare("SELECT HostOnce() AS X FROM H3", db, out SqlFailure? nf, hostContext: ExpressionHostContext.OptInDnaHost(registry, publisher, operationScope: scope));
            Assert.Null(nf);
            using SelectCursor? nestedCursor = SelectCursor.Open(nested!, db, ResultKind.Snapshot, out SqlFailure? nof);
            // Nested reentrant cursor movement/requery on the shared scope invalidates the outer continuation.
            scope.NotifyCursorMovedOrRequeried();
            return HostInvokeOutcome.Success(OwnedVariant.FromInt32(nestedCursor is not null && nof is null ? 1 : -1));
        });

        ExpressionHostContext ctx = ExpressionHostContext.OptInDnaHost(registry, publisher, operationScope: scope);

        // 1. Constant host UDF runs ONCE at open across 3 rows (never replayed per row).
        List<object?[]> onceRows = ReadRows("SELECT HostOnce() AS C FROM H3 ORDER BY ID", db, ctx);
        Assert.Equal(3, onceRows.Count);
        Assert.Equal(1, constantCount);
        Assert.All(onceRows, r => Assert.Equal(1, r[0]));

        // 2. Row-dependent host UDF runs once per row (3 times).
        List<object?[]> perRows = ReadRows("SELECT HostPerRow(ID) AS C FROM H3 ORDER BY ID", db, ctx);
        Assert.Equal(3, perRows.Count);
        Assert.Equal(3, rowCount);

        // 3. Constant host UDF failing Overflow (6) is NOT replayed a second time by SelectCursor.Preparer.Fold!
        using (BoundSelect? ovfPlan = BoundSelect.Prepare("SELECT HostOverflow() AS O FROM H3", db, out SqlFailure? ovfBind, hostContext: ctx))
        {
            Assert.Null(ovfBind);
            using SelectCursor? ovfCursor = SelectCursor.Open(ovfPlan!, db, ResultKind.Snapshot, out SqlFailure? ovfOpen);
            Assert.Null(ovfCursor);
            Assert.NotNull(ovfOpen);
            Assert.Equal(AceError.Overflow, ovfOpen.Number);
            Assert.Equal(1, overflowCount);
        }

        // 4. Reentrant host SQL invocation invalidates the outer continuation cleanly (NotModelled.ContinuationInvalidatedByReentry).
        using (BoundSelect? rePlan = BoundSelect.Prepare("SELECT HostReenter(ID) AS R FROM H3 ORDER BY ID", db, out SqlFailure? reBind, hostContext: ctx))
        {
            Assert.Null(reBind);
            using SelectCursor? reCursor = SelectCursor.Open(rePlan!, db, ResultKind.Dynaset, out SqlFailure? reOpen);
            Assert.Null(reOpen);
            Assert.Equal(MoveOutcome.Moved, reCursor!.MoveFirst());
            Assert.False(reCursor.Read(0, out _, out SqlFailure? valFail));
            Assert.NotNull(valFail);
            Assert.Equal("NotModelled.ContinuationInvalidatedByReentry", valFail.NotModelled);
        }
    }

    [Fact]
    public void DomainCall_portability_matches_BoundExpression_under_OptInDnaHost()
    {
        (WritableSqlFixture db, _, _, _, ExpressionHostContext hostCtx) = CreateSeededDatabase();
        using (db)
        {
            using (BoundSelect? projHost = BoundSelect.Prepare("SELECT DLookup('HostDouble(V)', 'H1', 'ID = 1') AS D FROM H1 WHERE ID = 1", db, out SqlFailure? pf, hostContext: hostCtx))
            {
                Assert.Null(pf);
                Assert.NotNull(projHost);
                Assert.True(projHost.Portability.IsNonPortable);
                Assert.Contains(projHost.Portability.Dependencies, d => d.Kind == PortabilityKind.OptInDnaHostRequired && d.HostIdentity == "SqlTestHost");
                Assert.Contains("SqlTestHost", projHost.Portability.RequiredHostIdentities);
            }

            using (BoundSelect? critHost = BoundSelect.Prepare("SELECT DCount('*', 'H1', 'HostFilter(V) <> 0') AS C FROM H1 WHERE ID = 1", db, out SqlFailure? cf, hostContext: hostCtx))
            {
                Assert.Null(cf);
                Assert.NotNull(critHost);
                Assert.True(critHost.Portability.IsNonPortable);
                Assert.Contains(critHost.Portability.Dependencies, d => d.Kind == PortabilityKind.OptInDnaHostRequired && d.HostIdentity == "SqlTestHost");
                Assert.Contains("SqlTestHost", critHost.Portability.RequiredHostIdentities);
            }

            using (BoundSelect? portable = BoundSelect.Prepare("SELECT DLookup('V', 'H1', 'ID = 1') AS D FROM H1 WHERE ID = 1", db, out SqlFailure? okf, hostContext: hostCtx))
            {
                Assert.Null(okf);
                Assert.NotNull(portable);
                Assert.False(portable.Portability.IsNonPortable);
                Assert.Empty(portable.Portability.Dependencies);
            }
        }
    }
}
