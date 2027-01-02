using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Expressions;
using CalcDb.Expressions.Host;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Sql.LinkedSource;
using CalcDb.Sql.Spill;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 122 Track 1 regression tests covering:
/// - Bundle 1 (<c>BUG-CRB-084</c>, <c>BUG-CRB-093</c>): <c>SqlBinder.BindPlainPositionKey</c> reuse (no duplicate
///   subquery compilation, single evaluation of <c>Rnd()</c> / stateful host UDFs, derived Binary and complex
///   <c>.Value</c> / <c>.FileData</c>), mixed <c>UNION</c> / <c>UNION ALL</c> failing-arm refusal,
///   <c>PushdownEquivalenceChecker.TryBuildLeftPrefixSupersetCandidate</c> 3VL (<c>F-170(b)/(e)</c>) and schema /
///   <c>SupportedNativeTypes</c> checks, <c>SourceParameterBinding.TryBindValue</c> <c>TimePrecision</c> 0..7 vs
///   <c>DATE</c> + lossless widenings + finite float guards, and <c>MultiParticipantOutcomeLedger</c> disconnect /
///   <c>NotSubmitted</c> settlement preservation.
/// - Bundle 2 (<c>BUG-CRB-107</c>, <c>BUG-CRB-092</c>, <c>BUG-CRB-136</c>): <c>ISqlDatabase.IsSystemTable</c>
///   <c>MSysComplexTypeVH_*</c> ACE 3112 refusal, <c>SelectCursor.OpenSubquery</c> open guards,
///   <c>SelectCursor.Preparer.Ambiguous</c> cached cell reuse, and <c>SqlFixture</c> / <c>WritableSqlFixture</c>
///   odd-byte BSTR, 1-D byte SAFEARRAY capture, and Flags-aware <c>IsSystemTable</c>.
/// </summary>
public sealed unsafe class Wave122SqlPositionKeyLinkedSubqueryTests
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string ActAccdbSha = "a9991effea1dc52b7f857ef9a05a68573df00212d4f79e3ff2c21c01c8f674cd";
    private const string CxAttachAccdbSha = "971cacdd54cbb1bad8f9a18b022f5e0949d442fee63430a3165e9ddef5e61485";

    private sealed class DelegateInvokerOwner(
        string providerIdentity,
        Func<HostInvokeRequest, HostInvokeOutcome> invoke) : IHostInvokerOwner
    {
        public string ProviderIdentity { get; } = providerIdentity;
        public long ProviderIncarnation => 1;
        public HostApartmentContext ApartmentContext => HostApartmentContext.Portable;

        public IHostInvokerOwner Retain() => new Child(this);

        public HostInvokeOutcome Invoke(HostInvokeRequest request) => invoke(request);

        public void Dispose()
        {
        }

        private sealed class Child(DelegateInvokerOwner parent) : IHostInvokerOwner
        {
            public string ProviderIdentity => parent.ProviderIdentity;
            public long ProviderIncarnation => parent.ProviderIncarnation;
            public HostApartmentContext ApartmentContext => parent.ApartmentContext;
            public IHostInvokerOwner Retain() => parent.Retain();
            public HostInvokeOutcome Invoke(HostInvokeRequest request) => parent.Invoke(request);
            public void Dispose()
            {
            }
        }
    }

    private sealed class MinimalDefaultSystemTableDb(ISqlDatabase inner) : ISqlDatabase
    {
        public ExpressionContext Context => inner.Context;
        public TableDefinition? Table(string name) => inner.Table(name);
        public bool IsQuery(string name) => inner.IsQuery(name);
        public RowReader? OpenRows(TableDefinition table, out string? failure) => inner.OpenRows(table, out failure);
        public IndexNavigator? OpenIndex(TableDefinition table, PhysicalIndex index, out string? failure) => inner.OpenIndex(table, index, out failure);
    }

    private static (HostFunctionRegistry Registry, SandboxPolicyPublisher Publisher, HostOperationScope Scope, ExpressionHostContext HostContext)
        CreateStatefulHostContext(string functionName, Func<int, double> callback)
    {
        string cap = HostCapabilityIds.OptInDnaHost("Wave122Host", functionName);
        var publisher = new SandboxPolicyPublisher(SandboxPolicy.CreateOptInDnaHost([cap], SandboxMode.Mode2, allowAccessHostFunctions: true));
        var scope = new HostOperationScope();
        var registry = new HostFunctionRegistry();
        using var owner = new DelegateInvokerOwner("Wave122Host", req =>
        {
            int arg = (int)req.Arguments[0].ReadBorrowedVariant().Int64;
            return HostInvokeOutcome.Success(OwnedVariant.FromDouble(callback(arg)));
        });
        registry.Register(new FunctionRegistration
        {
            CanonicalName = functionName,
            ProviderIdentity = "Wave122Host",
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            ArgumentContracts = [ArgumentContract.ByValTyped("id", 0, VarType.I4)],
            PolicyCapabilityIdentity = cap,
            InvokerOwner = owner,
        });
        publisher.GrantCapability(cap);
        ExpressionHostContext hostCtx = ExpressionHostContext.OptInDnaHost(registry, publisher, operationScope: scope);
        return (registry, publisher, scope, hostCtx);
    }

    // -------------------------------------------------------------------------
    // Bundle 1.1: BindPlainPositionKey reuse (subqueries, Rnd(), host UDF, derived Binary, complex)
    // -------------------------------------------------------------------------

    [Fact]
    public void BindPlainPositionKey_reuses_projected_subquery_and_evaluates_volatile_host_udf_and_Rnd_once_per_row()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE T1 (ID LONG CONSTRAINT PK_T1 PRIMARY KEY, V LONG)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE T2 (K LONG, SCORE LONG)", db, options: 128).Succeeded);
        foreach ((int id, int v) in new[] { (1, 30), (2, 10), (3, 40), (4, 20) })
        {
            Assert.True(ActionExecutor.Execute($"INSERT INTO T1 (ID, V) VALUES ({id}, {v})", db, options: 128).Succeeded);
            Assert.True(ActionExecutor.Execute($"INSERT INTO T2 (K, SCORE) VALUES ({id}, {100 - v})", db, options: 128).Succeeded);
        }

        // 1. Positional ORDER BY 1 on scalar subquery does NOT duplicate BoundSubquery compilation (evidence/r-sql-13b/order-position-forms).
        using (BoundSelect? subPlan = BoundSelect.Prepare(
            "SELECT (SELECT MAX(SCORE) FROM T2 WHERE T2.K = T1.ID) AS M, ID FROM T1 ORDER BY 1",
            db,
            out SqlFailure? subBindFail))
        {
            Assert.Null(subBindFail);
            Assert.NotNull(subPlan);
            Assert.Single(subPlan!.Subqueries);

            using SelectCursor? cur = SelectCursor.Open(subPlan, db, ResultKind.Snapshot, out SqlFailure? openFail);
            Assert.Null(openFail);
            var scores = new List<int>();
            var ids = new List<int>();
            for (MoveOutcome m = cur!.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
            {
                Assert.True(cur.Read(0, out NativeVariant v0, out SqlFailure? rf0), rf0?.ToString());
                Assert.True(cur.Read(1, out NativeVariant v1, out SqlFailure? rf1), rf1?.ToString());
                scores.Add((int)v0.Int64);
                ids.Add((int)v1.Int64);
            }
            Assert.Equal([60, 70, 80, 90], scores);
            Assert.Equal([3, 1, 4, 2], ids);
        }

        // 2. Positional ORDER BY 1 (and repeated ORDER BY 1, 1) on a stateful host UDF calls it ONCE per row
        //    and preserves exact agreement between the sort key and output column 1.
        int callCount = 0;
        double[] sequence = [30.0, 10.0, 40.0, 20.0];
        var (_, _, scope, hostCtx) = CreateStatefulHostContext("NextScore", _ =>
        {
            int idx = callCount++;
            return idx < sequence.Length ? sequence[idx] : 999.0 + idx;
        });
        using (scope)
        {
            using BoundSelect? udfPlan = BoundSelect.Prepare(
                "SELECT NextScore(ID) AS S, ID FROM T1 ORDER BY 1, 1",
                db,
                out SqlFailure? udfBindFail,
                hostContext: hostCtx);
            Assert.Null(udfBindFail);
            Assert.NotNull(udfPlan);

            using SelectCursor? cur = SelectCursor.Open(udfPlan!, db, ResultKind.Snapshot, out SqlFailure? openFail);
            Assert.Null(openFail);
            var outputs = new List<double>();
            var ids = new List<int>();
            for (MoveOutcome m = cur!.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
            {
                Assert.True(cur.Read(0, out NativeVariant v0, out SqlFailure? rf0), rf0?.ToString());
                Assert.True(cur.Read(1, out NativeVariant v1, out SqlFailure? rf1), rf1?.ToString());
                outputs.Add(v0.Double);
                ids.Add((int)v1.Int64);
            }
            Assert.Equal(4, callCount);
            Assert.Equal([10.0, 20.0, 30.0, 40.0], outputs);
            Assert.Equal([2, 4, 1, 3], ids);

            // 2b. Budgeted / spilled execution (SpilledSorted) also evaluates positional ORDER BY 1 host UDF ONCE per row
            //     and preserves sort-key vs output agreement (Gate 4 Finding #3).
            int spillCalls = 0;
            var (_, _, spillScope, spillHostCtx) = CreateStatefulHostContext("NextScoreSpill", _ =>
            {
                int idx = spillCalls++;
                return idx < sequence.Length ? sequence[idx] : 999.0 + idx;
            });
            using (spillScope)
            using (var tempStore = new MemorySqlTempStore())
            {
                var spillOpts = new SqlExecutionOptions { Budget = new SqlExecutionBudget(64 * 1024), TempStore = tempStore };
                using BoundSelect? spillPlan = BoundSelect.Prepare(
                    "SELECT NextScoreSpill(ID) AS S, ID FROM T1 ORDER BY 1",
                    db,
                    out SqlFailure? spillBindFail,
                    hostContext: spillHostCtx);
                Assert.Null(spillBindFail);
                using SelectCursor? spillCur = SelectCursor.Open(spillPlan!, db, ResultKind.Snapshot, null, spillOpts, out SqlFailure? spillOpenFail);
                Assert.Null(spillOpenFail);
                var spillOut = new List<double>();
                var spillIds = new List<int>();
                for (MoveOutcome m = spillCur!.MoveFirst(); m == MoveOutcome.Moved; m = spillCur.MoveNext())
                {
                    Assert.True(spillCur.Read(0, out NativeVariant v0, out SqlFailure? rf0), rf0?.ToString());
                    Assert.True(spillCur.Read(1, out NativeVariant v1, out SqlFailure? rf1), rf1?.ToString());
                    spillOut.Add(v0.Double);
                    spillIds.Add((int)v1.Int64);
                }
                Assert.Equal(4, spillCalls);
                Assert.Equal([10.0, 20.0, 30.0, 40.0], spillOut);
                Assert.Equal([2, 4, 1, 3], spillIds);
            }
        }

        // 3. Positional ORDER BY 1 on Rnd(ID) sorts and returns the exact same per-row value (non-decreasing).
        using (BoundSelect? rndPlan = BoundSelect.Prepare("SELECT Rnd(ID) AS R, ID FROM T1 ORDER BY 1", db, out SqlFailure? rndBindFail))
        {
            Assert.Null(rndBindFail);
            using SelectCursor? cur = SelectCursor.Open(rndPlan!, db, ResultKind.Snapshot, out SqlFailure? openFail);
            Assert.Null(openFail);
            var vals = new List<double>();
            for (MoveOutcome m = cur!.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
            {
                Assert.True(cur.Read(0, out NativeVariant v0, out SqlFailure? rf0), rf0?.ToString());
                double d = (VarType)v0.Vt == VarType.R4 ? BitConverter.Int32BitsToSingle((int)v0.Int64) : v0.Double;
                vals.Add(d);
            }
            Assert.Equal(4, vals.Count);
            for (int i = 1; i < vals.Count; i++)
            {
                Assert.True(vals[i - 1] <= vals[i], $"Expected sorted Rnd() output, got {vals[i - 1]} > {vals[i]}");
            }
        }
    }

    [Fact]
    public void BindPlainPositionKey_handles_derived_binary_and_complex_columns_cleanly()
    {
        // 1. Derived Binary column via admitted Star projection binds and sorts cleanly by ordinal (ORDER BY 2),
        //    while explicit derived Binary projection remains refused (BinaryProjectionTests: NotModelled.FieldType).
        using (var db = new WritableSqlFixture(EmptyAccdbSha))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE TB (ID LONG CONSTRAINT PK_TB PRIMARY KEY, B BINARY(2))", db, options: 128).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO TB (ID, B) VALUES (1, 0x0201)", db, options: 128).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO TB (ID, B) VALUES (2, 0x0102)", db, options: 128).Succeeded);

            using BoundSelect? binPlan = BoundSelect.Prepare("SELECT * FROM (SELECT ID, B FROM TB) AS S ORDER BY 2", db, out SqlFailure? binFail);
            Assert.Null(binFail);
            using SelectCursor? cur = SelectCursor.Open(binPlan!, db, ResultKind.Snapshot, out SqlFailure? openFail);
            Assert.Null(openFail);
            var ids = new List<int>();
            for (MoveOutcome m = cur!.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
            {
                Assert.True(cur.Read(0, out NativeVariant v0, out SqlFailure? rf0), rf0?.ToString());
                ids.Add((int)v0.Int64);
            }
            Assert.Equal([2, 1], ids);
        }

        // 2. Complex .FileName / .Value sorts cleanly by ordinal; OLE .FileData refuses as NotModelled.LongValueOrder;
        //    bare Complex column refuses as NotModelled.FieldType.
        using (var cxDb = new WritableSqlFixture(CxAttachAccdbSha))
        {
            using (BoundSelect? fnPlan = BoundSelect.Prepare("SELECT Att.FileName, Name FROM T WHERE Name IN ('p1', 'p2') ORDER BY 1", cxDb, out SqlFailure? fnFail))
            {
                Assert.Null(fnFail);
                Assert.NotNull(fnPlan);
                using SelectCursor? cur = SelectCursor.Open(fnPlan!, cxDb, ResultKind.Snapshot, out SqlFailure? openFail);
                Assert.Null(openFail);
                Assert.NotNull(cur);
            }

            using (BoundSelect? fdPlan = BoundSelect.Prepare("SELECT Att.FileData, Name FROM T ORDER BY 1", cxDb, out SqlFailure? fdFail))
            {
                Assert.Null(fdPlan);
                Assert.NotNull(fdFail);
                Assert.Equal("NotModelled.LongValueOrder", fdFail!.NotModelled);
            }

            using (BoundSelect? bareCxPlan = BoundSelect.Prepare("SELECT Att FROM T ORDER BY 1", cxDb, out SqlFailure? bareCxFail))
            {
                Assert.Null(bareCxPlan);
                Assert.NotNull(bareCxFail);
                Assert.Equal("NotModelled.FieldType", bareCxFail!.NotModelled);
            }
        }
    }

    // -------------------------------------------------------------------------
    // Bundle 1.2: Mixed UNION / UNION ALL failing arm stays honestly refused
    // -------------------------------------------------------------------------

    [Fact]
    public void SelectCursor_Union_mixed_union_all_and_union_failing_arm_stays_honestly_refused()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE L (ID LONG)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE TX (T TEXT(10))", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO L (ID) VALUES (1)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TX (T) VALUES ('bad')", db, options: 128).Succeeded);

        // evidence/r-q126-order-agg-union/union-all-row-failures-{accdb,mdb} (f23):
        // mixed UNION / UNION ALL where the failing arm is in the distinct UNION prefix fails Open eagerly with ACE 3464.
        string[] mixedSqls =
        [
            "SELECT CLng(T) AS V FROM TX UNION ALL SELECT ID FROM L UNION SELECT ID FROM L",
            "SELECT ID AS V FROM L UNION SELECT CLng(T) FROM TX UNION ALL SELECT ID FROM L",
        ];
        foreach (string sql in mixedSqls)
        {
            using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
            Assert.Null(bindFail);
            using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? openFail);
            Assert.Null(cur);
            Assert.NotNull(openFail);
            Assert.False(openFail!.IsNotModelled);
            Assert.Equal(3464, openFail.Number);
        }
    }

    // -------------------------------------------------------------------------
    // Bundle 1.3: PushdownEquivalenceChecker 3VL (F-170(b)/(e)) & schema/SupportedNativeTypes
    // -------------------------------------------------------------------------

    [Fact]
    public void PushdownEquivalence_left_prefix_superset_enforces_3VL_null_safety_and_schema_type_validation()
    {
        var schema = new SourceSchema(
            schemaGeneration: 1,
            sourceTableName: "SRC",
            columns:
            [
                new SourceColumnSchema(1, "ID", new SourceSqlTypeDescriptor("LONG", 4, Nullable: false), NativeTypes.Long, VarType.I4),
                new SourceColumnSchema(2, "D", new SourceSqlTypeDescriptor("LONG", 4, Nullable: true), NativeTypes.Long, VarType.I4),
                new SourceColumnSchema(3, "V", new SourceSqlTypeDescriptor("VARCHAR", 12, MaxLength: 50, Nullable: true), NativeTypes.Text, VarType.Bstr, CollationIdentity: "1033/1"),
                new SourceColumnSchema(4, "N", new SourceSqlTypeDescriptor("VARCHAR", 12, MaxLength: 50, Nullable: true), NativeTypes.Text, VarType.Bstr, CollationIdentity: "1033/1"),
                new SourceColumnSchema(5, "Amount", new SourceSqlTypeDescriptor("DOUBLE", 8, Nullable: true), NativeTypes.Double, VarType.R8),
            ],
            keys: [new SourceKeyDeclaration("PK_SRC", true, true, true, false, ["ID"])]);

        ExpressionContext ctx = new(1033, TextCompareMode.Database, DatabaseCollation.For(new TextSortOrder(0x0409, 0, 1)), ExpressionUse.Query);

        // ODBC source that claims PreservesShortCircuitAndErrorOrder = true, but lacks locale conversion qualification (CLng stays local).
        using var odbcErrOrdered = new SourceBinding(
            1,
            SourceAdapterFamily.Odbc,
            "odbc-adapter",
            "odbc://srv/db#SRC",
            1,
            1,
            1,
            SourceCapabilities.ConservativeOdbc(preservesShortCircuitAndErrorOrder: true),
            schema);

        // 1. Nullable column D before error-sensitive residual CLng(N) > 0: Null AND CLng(N) would evaluate CLng(N) locally -> MUST stay LocalOnly!
        using (ExpressionSyntax nullableErr = ExpressionSyntax.Parse("D = 5 AND CLng(N) > 0"))
        {
            CandidateProof p = PushdownEquivalenceChecker.Evaluate(new DemandDescriptor("NullablePrefixErr", ctx, FilterSyntax: nullableErr.Root), odbcErrOrdered);
            Assert.Equal(CandidateProofKind.LocalOnly, p.Kind);
            Assert.False(p.IsDelegated);
        }

        // 2. Proven NOT NULL column ID before error-sensitive residual CLng(N) > 0 (with PreservesShortCircuitAndErrorOrder): SupersetCandidate admitted.
        using (ExpressionSyntax notNullErr = ExpressionSyntax.Parse("ID = 5 AND CLng(N) > 0"))
        {
            CandidateProof p = PushdownEquivalenceChecker.Evaluate(new DemandDescriptor("NotNullPrefixErr", ctx, FilterSyntax: notNullErr.Root), odbcErrOrdered);
            Assert.Equal(CandidateProofKind.SupersetCandidate, p.Kind);
            Assert.True(p.IsDelegated);
        }

        // 3. Explicitly null-retaining predicate (D = 5 OR D IS NULL) before error-sensitive residual: SupersetCandidate admitted.
        using (ExpressionSyntax nullRetainingErr = ExpressionSyntax.Parse("(D = 5 OR D IS NULL) AND CLng(N) > 0"))
        {
            CandidateProof p = PushdownEquivalenceChecker.Evaluate(new DemandDescriptor("NullRetainingPrefixErr", ctx, FilterSyntax: nullRetainingErr.Root), odbcErrOrdered);
            Assert.Equal(CandidateProofKind.SupersetCandidate, p.Kind);
            Assert.True(p.IsDelegated);
        }

        // 4. Host UDF residual stays LocalOnly (F-170(e)) even when left conjunct is NOT NULL.
        using (ExpressionSyntax hostTrailing = ExpressionSyntax.Parse("ID = 5 AND CustomRate(V) > 0"))
        {
            CandidateProof p = PushdownEquivalenceChecker.Evaluate(new DemandDescriptor("HostTrailing", ctx, FilterSyntax: hostTrailing.Root), odbcErrOrdered);
            Assert.Equal(CandidateProofKind.LocalOnly, p.Kind);
            Assert.Contains(PushdownDiscriminator.HostFunctionNonDelegable, p.RejectedDiscriminators);
        }

        // 5. Unknown column in left conjunct MUST NOT clear UnsupportedSourceCapability.
        using (ExpressionSyntax unknownCol = ExpressionSyntax.Parse("NoSuchCol = 5 AND V = 'a'"))
        {
            CandidateProof p = PushdownEquivalenceChecker.Evaluate(new DemandDescriptor("UnknownColPrefix", ctx, FilterSyntax: unknownCol.Root), odbcErrOrdered);
            Assert.Equal(CandidateProofKind.LocalOnly, p.Kind);
            Assert.Contains(PushdownDiscriminator.UnsupportedSourceCapability, p.RejectedDiscriminators);
        }

        // 6. Column whose LocalNativeType is outside SupportedNativeTypes MUST NOT clear UnsupportedSourceCapability.
        SourceCapabilities noDoubleCaps = SourceCapabilities.ConservativeOdbc();
        noDoubleCaps = noDoubleCaps with
        {
            Filter = noDoubleCaps.Filter with { SupportedNativeTypes = new HashSet<byte> { NativeTypes.Long, NativeTypes.Text } },
        };
        using var noDoubleBinding = new SourceBinding(1, SourceAdapterFamily.Odbc, "odbc-adapter", "odbc://srv/db#SRC", 1, 1, 1, noDoubleCaps, schema);
        using (ExpressionSyntax unsupportedTypePrefix = ExpressionSyntax.Parse("Amount = 1 AND V = 'a'"))
        {
            CandidateProof p = PushdownEquivalenceChecker.Evaluate(new DemandDescriptor("UnsupportedTypePrefix", ctx, FilterSyntax: unsupportedTypePrefix.Root), noDoubleBinding);
            Assert.Equal(CandidateProofKind.LocalOnly, p.Kind);
            Assert.Contains(PushdownDiscriminator.UnsupportedSourceCapability, p.RejectedDiscriminators);
        }
    }

    // -------------------------------------------------------------------------
    // Bundle 1.4: SourceParameterBinding.TryBindValue TimePrecision 0..7 vs DATE, widenings, finite floats
    // -------------------------------------------------------------------------

    [Fact]
    public void SourceParameterBinding_distinguishes_TimePrecision_from_DATE_and_guards_widenings_and_non_finite_floats()
    {
        ExpressionContext ctx = new(1033, TextCompareMode.Database, null, ExpressionUse.Query);

        // 1. DATETIME2(0) accepts non-midnight whole-second timestamps (#2026-12-07 12:00:00#, #2026-12-07 13:45:01#)
        //    and refuses sub-second timestamps (#2026-12-07 12:00:00.5#); DATETIME2(1) accepts .5 and rejects .25.
        var dt2Prec0 = new SourceParameterBinding(0, "@p0", new SourceSqlTypeDescriptor("DATETIME2", 93, TimePrecision: 0), VarType.Date, NativeTypes.ExtendedDateTime, VarType.Date);
        var dt2Prec1 = new SourceParameterBinding(1, "@p1", new SourceSqlTypeDescriptor("DATETIME2", 93, TimePrecision: 1), VarType.Date, NativeTypes.ExtendedDateTime, VarType.Date);
        var dt2Prec3 = new SourceParameterBinding(2, "@p3", new SourceSqlTypeDescriptor("DATETIME2", 93, TimePrecision: 3), VarType.Date, NativeTypes.ExtendedDateTime, VarType.Date);
        var dateOnly = new SourceParameterBinding(3, "@pd", new SourceSqlTypeDescriptor("DATE", 91, TimePrecision: 0), VarType.Date, NativeTypes.DateTime, VarType.Date);

        double noonOa = new DateTime(2026, 12, 7, 12, 0, 0).ToOADate();
        double wholeSecOa = new DateTime(2026, 12, 7, 13, 45, 1).ToOADate();
        double halfSecOa = new DateTime(2026, 12, 7, 12, 0, 0, 500).ToOADate();
        double quarterSecOa = new DateTime(2026, 12, 7, 12, 0, 0, 250).ToOADate();
        double oneMsOa = new DateTime(2026, 12, 7, 12, 0, 0, 1).ToOADate();
        double midnightOa = new DateTime(2026, 12, 7, 0, 0, 0).ToOADate();

        Assert.True(dt2Prec0.TryBindValue(new NativeVariant { Vt = (ushort)VarType.Date, Double = noonOa }, ctx, out BoundSourceParameter? bNoon, out SqlFailure? fNoon), fNoon?.ToString());
        Assert.Equal(noonOa, bNoon!.DoubleBits);
        Assert.True(dt2Prec0.TryBindValue(new NativeVariant { Vt = (ushort)VarType.Date, Double = wholeSecOa }, ctx, out _, out SqlFailure? fWhole), fWhole?.ToString());

        Assert.False(dt2Prec0.TryBindValue(new NativeVariant { Vt = (ushort)VarType.Date, Double = halfSecOa }, ctx, out _, out SqlFailure? fHalf0));
        Assert.Equal("NotModelled.LinkedSource.TimePrecisionTruncation", fHalf0!.NotModelled);

        Assert.True(dt2Prec1.TryBindValue(new NativeVariant { Vt = (ushort)VarType.Date, Double = halfSecOa }, ctx, out _, out SqlFailure? fHalf1), fHalf1?.ToString());
        Assert.False(dt2Prec1.TryBindValue(new NativeVariant { Vt = (ushort)VarType.Date, Double = quarterSecOa }, ctx, out _, out SqlFailure? fQuarter1));
        Assert.Equal("NotModelled.LinkedSource.TimePrecisionTruncation", fQuarter1!.NotModelled);

        Assert.True(dt2Prec3.TryBindValue(new NativeVariant { Vt = (ushort)VarType.Date, Double = oneMsOa }, ctx, out _, out SqlFailure? fMs3), fMs3?.ToString());

        // Gate 4 Finding #1: sub-millisecond OA dates are caught on TimePrecision 0 and 3, TimePrecision 4..6 are active,
        // and upper OA date boundary near 2958466.0 never throws ArgumentException.
        double subMsOa = noonOa + (0.0004 / 86_400.0); // 0.4 ms
        Assert.False(dt2Prec0.TryBindValue(new NativeVariant { Vt = (ushort)VarType.Date, Double = subMsOa }, ctx, out _, out SqlFailure? fSubMs0));
        Assert.Equal("NotModelled.LinkedSource.TimePrecisionTruncation", fSubMs0!.NotModelled);
        Assert.False(dt2Prec3.TryBindValue(new NativeVariant { Vt = (ushort)VarType.Date, Double = subMsOa }, ctx, out _, out SqlFailure? fSubMs3));
        Assert.Equal("NotModelled.LinkedSource.TimePrecisionTruncation", fSubMs3!.NotModelled);

        var dt2Prec4 = new SourceParameterBinding(4, "@p4", new SourceSqlTypeDescriptor("DATETIME2", 93, TimePrecision: 4), VarType.Date, NativeTypes.ExtendedDateTime, VarType.Date);
        double hundredUsOa = noonOa + (0.0001 / 86_400.0);
        double fiftyUsOa = noonOa + (0.00005 / 86_400.0);
        Assert.True(dt2Prec4.TryBindValue(new NativeVariant { Vt = (ushort)VarType.Date, Double = hundredUsOa }, ctx, out _, out SqlFailure? f100Us), f100Us?.ToString());
        Assert.False(dt2Prec4.TryBindValue(new NativeVariant { Vt = (ushort)VarType.Date, Double = fiftyUsOa }, ctx, out _, out SqlFailure? f50Us));
        Assert.Equal("NotModelled.LinkedSource.TimePrecisionTruncation", f50Us!.NotModelled);

        // Near upper OA boundary (< 2958466.0 within 0.5 ms) must not throw ArgumentException from DateTime.FromOADate.
        Assert.False(dt2Prec0.TryBindValue(new NativeVariant { Vt = (ushort)VarType.Date, Double = 2958465.999999995 }, ctx, out _, out SqlFailure? fUpperBound));
        Assert.Equal("NotModelled.LinkedSource.TimePrecisionTruncation", fUpperBound!.NotModelled);

        // DATE-only target still rejects non-midnight with SubDayTimePrecisionTruncation and accepts midnight.
        Assert.True(dateOnly.TryBindValue(new NativeVariant { Vt = (ushort)VarType.Date, Double = midnightOa }, ctx, out _, out _));
        Assert.False(dateOnly.TryBindValue(new NativeVariant { Vt = (ushort)VarType.Date, Double = noonOa }, ctx, out _, out SqlFailure? fDateNoon));
        Assert.Equal("NotModelled.LinkedSource.SubDayTimePrecisionTruncation", fDateNoon!.NotModelled);

        // 2. Lossless scalar widenings succeed; lossy widenings fail ACE 3464.
        var bigIntTarget = new SourceParameterBinding(0, "@bi", new SourceSqlTypeDescriptor("BIGINT", -5), VarType.I8, NativeTypes.BigInt, VarType.I8);
        var singleTarget = new SourceParameterBinding(1, "@sng", new SourceSqlTypeDescriptor("REAL", 7), VarType.R4, NativeTypes.Single, VarType.R4);
        var doubleTarget = new SourceParameterBinding(2, "@dbl", new SourceSqlTypeDescriptor("DOUBLE", 8), VarType.R8, NativeTypes.Double, VarType.R8);
        var variantTarget = new SourceParameterBinding(3, "@var", new SourceSqlTypeDescriptor("SQL_VARIANT", 0), VarType.Variant, null, VarType.Variant);

        Assert.True(bigIntTarget.TryBindValue(new NativeVariant { Vt = (ushort)VarType.UI1, Int64 = 200 }, ctx, out BoundSourceParameter? bUi1ToI8, out _));
        Assert.Equal(200L, bUi1ToI8!.Int64Bits);
        Assert.True(bigIntTarget.TryBindValue(new NativeVariant { Vt = (ushort)VarType.I2, Int64 = unchecked((ushort)(short)-123) }, ctx, out BoundSourceParameter? bI2ToI8, out _));
        Assert.Equal(-123L, bI2ToI8!.Int64Bits);
        Assert.True(bigIntTarget.TryBindValue(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = int.MaxValue }, ctx, out BoundSourceParameter? bI4ToI8, out _));
        Assert.Equal((long)int.MaxValue, bI4ToI8!.Int64Bits);

        Assert.True(singleTarget.TryBindValue(new NativeVariant { Vt = (ushort)VarType.UI1, Int64 = 255 }, ctx, out BoundSourceParameter? bUi1ToR4, out _));
        Assert.Equal(255.0, bUi1ToR4!.DoubleBits);
        Assert.True(singleTarget.TryBindValue(new NativeVariant { Vt = (ushort)VarType.I2, Int64 = unchecked((ushort)(short)-32768) }, ctx, out BoundSourceParameter? bI2ToR4, out _));
        Assert.Equal(-32768.0, bI2ToR4!.DoubleBits);
        // Lossy I4 -> R4 (2^24 + 1) and lossy I8 -> R8 (2^53 + 1) fail 3464.
        Assert.False(singleTarget.TryBindValue(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 16_777_217 }, ctx, out _, out SqlFailure? fLossyR4));
        Assert.Equal(3464, fLossyR4!.Number);
        Assert.False(doubleTarget.TryBindValue(new NativeVariant { Vt = (ushort)VarType.I8, Int64 = 9_007_199_254_740_993L }, ctx, out _, out SqlFailure? fLossyR8));
        Assert.Equal(3464, fLossyR8!.Number);

        // Lossy 28-digit Decimal -> R8 fails 3464; decimal.MaxValue/MinValue -> R8/R4 fail 3464 cleanly without OverflowException (Gate 4 Finding #2); exact Decimal -> R8 succeeds.
        using OwnedVariant exactDec = OwnedVariant.FromDecimal(DecimalValue.FromDecimal(12.5m));
        using OwnedVariant lossyDec = OwnedVariant.FromDecimal(DecimalValue.FromDecimal(12345678901234567890.12345678m));
        using OwnedVariant maxDec = OwnedVariant.FromDecimal(DecimalValue.FromDecimal(decimal.MaxValue));
        using OwnedVariant minDec = OwnedVariant.FromDecimal(DecimalValue.FromDecimal(decimal.MinValue));
        Assert.True(doubleTarget.TryBindValue(*exactDec.Pointer, ctx, out BoundSourceParameter? bExactDec, out _));
        Assert.Equal(12.5, bExactDec!.DoubleBits);
        Assert.False(doubleTarget.TryBindValue(*lossyDec.Pointer, ctx, out _, out SqlFailure? fLossyDec));
        Assert.Equal(3464, fLossyDec!.Number);
        Assert.False(doubleTarget.TryBindValue(*maxDec.Pointer, ctx, out _, out SqlFailure? fMaxDecR8));
        Assert.Equal(3464, fMaxDecR8!.Number);
        Assert.False(singleTarget.TryBindValue(*maxDec.Pointer, ctx, out _, out SqlFailure? fMaxDecR4));
        Assert.Equal(3464, fMaxDecR4!.Number);
        Assert.False(doubleTarget.TryBindValue(*minDec.Pointer, ctx, out _, out SqlFailure? fMinDecR8));
        Assert.Equal(3464, fMinDecR8!.Number);
        Assert.False(singleTarget.TryBindValue(*minDec.Pointer, ctx, out _, out SqlFailure? fMinDecR4));
        Assert.Equal(3464, fMinDecR4!.Number);

        // 3. Non-finite R4 / R8 (NaN, +/-Infinity) fail ACE 3464 across R4, R8, and Variant targets.
        NativeVariant[] nonFinites =
        [
            new() { Vt = (ushort)VarType.R4, Int64 = BitConverter.SingleToInt32Bits(float.NaN) },
            new() { Vt = (ushort)VarType.R4, Int64 = BitConverter.SingleToInt32Bits(float.PositiveInfinity) },
            new() { Vt = (ushort)VarType.R4, Int64 = BitConverter.SingleToInt32Bits(float.NegativeInfinity) },
            new() { Vt = (ushort)VarType.R8, Double = double.NaN },
            new() { Vt = (ushort)VarType.R8, Double = double.PositiveInfinity },
            new() { Vt = (ushort)VarType.R8, Double = double.NegativeInfinity },
        ];
        foreach (NativeVariant nf in nonFinites)
        {
            Assert.False(doubleTarget.TryBindValue(nf, ctx, out _, out SqlFailure? fD));
            Assert.Equal(3464, fD!.Number);
            Assert.False(singleTarget.TryBindValue(nf, ctx, out _, out SqlFailure? fS));
            Assert.Equal(3464, fS!.Number);
            Assert.False(variantTarget.TryBindValue(nf, ctx, out _, out SqlFailure? fV));
            Assert.Equal(3464, fV!.Number);
        }
    }

    // -------------------------------------------------------------------------
    // Bundle 1.5: MultiParticipantOutcomeLedger disconnect & NotSubmitted handling
    // -------------------------------------------------------------------------

    [Fact]
    public void MultiParticipantOutcomeLedger_preserves_settled_disconnect_outcomes_and_treats_NotSubmitted_as_noop_on_commit()
    {
        var schema = new SourceSchema(
            1,
            "SRC",
            [new SourceColumnSchema(1, "ID", new SourceSqlTypeDescriptor("LONG", 4, Nullable: false), NativeTypes.Long, VarType.I4)]);
        using var binding = new SourceBinding(1, SourceAdapterFamily.Odbc, "odbc", "odbc://srv/db#SRC", 1, 1, 1, SourceCapabilities.ConservativeOdbc(supportsTransactions: true, supportsNesting: true), schema);
        var key = new SourceSessionKey(SourceAdapterFamily.Odbc, "DSN=Orders", true, "ws1", "cred1");

        // 1. Pre-submission disconnect keeps FailedWithKnownEffect (never clobbered to Unresolved) in both RollbackAll and SettleCommit.
        var preDiscRollback = new MultiParticipantOutcomeLedger();
        preDiscRollback.EnlistParticipant("p1", binding, key);
        Assert.True(preDiscRollback.TryBeginTransaction(out _));
        preDiscRollback.RecordDisconnect("p1", "socket dropped before send");
        MultiParticipantLedgerReceipt rbPre = preDiscRollback.RollbackAll(_ => true);
        Assert.Equal(MultiParticipantCommitOutcome.PartialOrMixedOutcome, rbPre.OverallOutcome);
        Assert.Equal(SourceParticipantOutcome.FailedWithKnownEffect, rbPre.LinkedParticipants[0].Outcome);
        Assert.True(rbPre.LinkedParticipants[0].IsDisconnected);

        var preDiscCommit = new MultiParticipantOutcomeLedger();
        preDiscCommit.EnlistParticipant("p1", binding, key);
        Assert.True(preDiscCommit.TryBeginTransaction(out _));
        preDiscCommit.RecordDisconnect("p1", "socket dropped before send");
        MultiParticipantLedgerReceipt cmPre = preDiscCommit.SettleCommit(LocalParticipantDisposition.Committed);
        Assert.Equal(MultiParticipantCommitOutcome.PartialOrMixedOutcome, cmPre.OverallOutcome);
        Assert.Equal(SourceParticipantOutcome.FailedWithKnownEffect, cmPre.LinkedParticipants[0].Outcome);

        // 2. Post-commit disconnect keeps Succeeded in SettleCommit and becomes PartialOrMixedOutcome (not Unresolved) in RollbackAll.
        var postCommitDisc = new MultiParticipantOutcomeLedger();
        postCommitDisc.EnlistParticipant("p1", binding, key);
        Assert.True(postCommitDisc.TryBeginTransaction(out _));
        postCommitDisc.MarkSubmitted("p1", 10, 1);
        postCommitDisc.RecordCommitSuccess("p1", 1);
        postCommitDisc.RecordDisconnect("p1", "idle socket closed after commit");
        MultiParticipantLedgerReceipt cmPost = postCommitDisc.SettleCommit(LocalParticipantDisposition.Committed);
        Assert.Equal(MultiParticipantCommitOutcome.AllCommitted, cmPost.OverallOutcome);
        Assert.Equal(SourceParticipantOutcome.Succeeded, cmPost.LinkedParticipants[0].Outcome);

        MultiParticipantLedgerReceipt rbPost = postCommitDisc.RollbackAll(_ => true);
        Assert.Equal(MultiParticipantCommitOutcome.PartialOrMixedOutcome, rbPost.OverallOutcome);
        Assert.Equal(SourceParticipantOutcome.FailedWithKnownEffect, rbPost.LinkedParticipants[0].Outcome);

        // 3. Untouched NotSubmitted participant is a no-op during SettleCommit (overall outcome stays AllCommitted).
        var untouched = new MultiParticipantOutcomeLedger();
        untouched.EnlistParticipant("active", binding, key);
        untouched.EnlistParticipant("idle", binding, key);
        Assert.True(untouched.TryBeginTransaction(out _));
        untouched.MarkSubmitted("active", 20, 1);
        untouched.RecordCommitSuccess("active", 1);
        MultiParticipantLedgerReceipt cmIdle = untouched.SettleCommit(LocalParticipantDisposition.Committed);
        Assert.Equal(MultiParticipantCommitOutcome.AllCommitted, cmIdle.OverallOutcome);
        Assert.Equal(SourceParticipantOutcome.Succeeded, cmIdle.LinkedParticipants[0].Outcome);
        Assert.Equal(SourceParticipantOutcome.NotSubmitted, cmIdle.LinkedParticipants[1].Outcome);
    }

    // -------------------------------------------------------------------------
    // Bundle 2.1: ISqlDatabase.IsSystemTable & MSysComplexTypeVH_* ACE 3112
    // -------------------------------------------------------------------------

    [Fact]
    public void IsSystemTable_classifies_MSysComplexTypeVH_and_refuses_SQL_select_with_ACE_3112()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, M MEMO)", db, options: 128).Succeeded);
        TableDefinition userTable = db.Table("T")!;
        ISqlDatabase defaultImpl = new MinimalDefaultSystemTableDb(db);

        const string vhName = "MSysComplexTypeVH_0123456789ABCDEF0123456789ABCDEF";
        Assert.True(defaultImpl.IsSystemTable("MSysComplexColumns", userTable));
        Assert.True(defaultImpl.IsSystemTable("MSysComplexType_1", userTable));
        Assert.True(defaultImpl.IsSystemTable(vhName, userTable));
        Assert.False(defaultImpl.IsSystemTable("T", userTable));

        // Create an AppendOnly Memo column via SchemaWriter so a real MSysComplexTypeVH_<guid> table exists in the catalog,
        // then verify SELECT against it fails with ACE 3112 through both WritableSqlFixture and ISqlDatabase default wiring.
        SchemaOutcome addHist = db.OpenSchemaWriter(out _)!.AddField(
            db.Workspace,
            new AddFieldRequest("T", new NewField("Hist", NewFieldType.Memo, AppendOnly: true), SchemaRoute.Dao),
            dateUpdateBits: 0x40E6A2B93C4A6224UL);
        Assert.True(addHist.Succeeded, addHist.Refused?.NotWritten ?? addHist.Accepted.Detail);
        db.OnSchemaPublished(addHist.ExtentPages);

        CatalogSnapshot cat = CatalogBootstrap.Open(db.Cache, FormatDescriptor.Jet4Family, db.PageCount, out _, readProperties: true)!;
        CatalogEntry vhEntry = Assert.Single(cat.LocalTables(FormatDescriptor.Jet4Family), static e => e.Name.StartsWith("MSysComplexTypeVH_", StringComparison.OrdinalIgnoreCase));
        TableDefinition vhDef = db.Table(vhEntry.Name)!;
        Assert.True(db.IsSystemTable(vhEntry.Name, vhDef));
        Assert.True(defaultImpl.IsSystemTable(vhEntry.Name, vhDef));

        using BoundSelect? plan1 = BoundSelect.Prepare($"SELECT * FROM [{vhEntry.Name}]", db, out SqlFailure? f1);
        Assert.Null(plan1);
        Assert.NotNull(f1);
        Assert.Equal(3112, f1!.Number);

        using BoundSelect? plan2 = BoundSelect.Prepare($"SELECT * FROM [{vhEntry.Name}]", defaultImpl, out SqlFailure? f2);
        Assert.Null(plan2);
        Assert.NotNull(f2);
        Assert.Equal(3112, f2!.Number);
    }

    // -------------------------------------------------------------------------
    // Bundle 2.2: SelectCursor.OpenSubquery enforces OpenCore guards
    // -------------------------------------------------------------------------

    [Fact]
    public void SelectCursor_OpenSubquery_enforces_WithOwnerAccess_ParametersFailure_and_BigInt_guards()
    {
        using var db = new WritableSqlFixture(ActAccdbSha);

        // 1. Non-plain WITH OWNERACCESS OPTION refuses NotModelled.WithOwnerAccessOption (matches OpenCore).
        using (BoundSelect? oaPlan = BoundSelect.Prepare("SELECT ID FROM T WHERE ID > 0 WITH OWNERACCESS OPTION", db, out SqlFailure? bindFail))
        {
            Assert.Null(bindFail);
            Assert.NotNull(oaPlan);
            SelectCursor? sub = SelectCursor.OpenSubquery(oaPlan!, db, [], null, out SqlFailure? openFail);
            Assert.Null(sub);
            Assert.NotNull(openFail);
            Assert.Equal("NotModelled.WithOwnerAccessOption", openFail!.NotModelled);
        }

        // 2. Duplicate PARAMETERS declaration (ParametersFailure 3060) fails ACE 3060 (matches OpenCore; r-sql-1/b-parameters #51).
        using (BoundSelect? dupParamPlan = BoundSelect.Prepare("PARAMETERS p LONG, p TEXT(10); SELECT ID FROM T WHERE ID = p", db, out SqlFailure? bindFail))
        {
            Assert.Null(bindFail);
            Assert.NotNull(dupParamPlan);
            Assert.NotNull(dupParamPlan!.ParametersFailure);
            NativeVariant[] paramVals = [new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 }];
            SelectCursor? sub = SelectCursor.OpenSubquery(dupParamPlan, db, paramVals, null, out SqlFailure? openFail);
            Assert.Null(sub);
            Assert.NotNull(openFail);
            Assert.Equal(3060, openFail!.Number);
        }

        // 3. BigInt parameter (DaoType == 19) refuses NotModelled.BigIntParameterExecution (matches OpenCore; r-q47-bigint-expr-edges).
        using (BoundSelect? biPlan = BoundSelect.Prepare("PARAMETERS p BIGINT; SELECT ID FROM T WHERE ID = p", db, out SqlFailure? bindFail))
        {
            Assert.Null(bindFail);
            Assert.NotNull(biPlan);
            NativeVariant[] paramVals = [new NativeVariant { Vt = (ushort)VarType.I8, Int64 = 1L }];
            SelectCursor? sub = SelectCursor.OpenSubquery(biPlan!, db, paramVals, null, out SqlFailure? openFail);
            Assert.Null(sub);
            Assert.NotNull(openFail);
            Assert.Equal("NotModelled.BigIntParameterExecution", openFail!.NotModelled);
        }
    }

    // -------------------------------------------------------------------------
    // Bundle 2.3: SelectCursor.Preparer.Ambiguous reuses _subqueryCells and volatile evaluations
    // -------------------------------------------------------------------------

    [Fact]
    public void SelectCursor_Ambiguous_reuses_subquery_and_volatile_host_udf_cells_without_double_execution()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE A (ID LONG)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE B (ID LONG)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE C (K LONG, V LONG)", db, options: 128).Succeeded);
        foreach (int id in new[] { 1, 2 })
        {
            Assert.True(ActionExecutor.Execute($"INSERT INTO A (ID) VALUES ({id})", db, options: 128).Succeeded);
            Assert.True(ActionExecutor.Execute($"INSERT INTO B (ID) VALUES ({id})", db, options: 128).Succeeded);
            Assert.True(ActionExecutor.Execute($"INSERT INTO C (K, V) VALUES ({id}, {id * 100})", db, options: 128).Succeeded);
        }

        // Cross join A, B without ORDER BY produces 4 rows in an ambiguous run (_runs non-empty -> Ambiguous runs at Open).
        int udfCalls = 0;
        var (_, _, scope, hostCtx) = CreateStatefulHostContext("TrackOnce", id =>
        {
            udfCalls++;
            return (id * 10.0) + udfCalls;
        });
        using (scope)
        {
            using BoundSelect? plan = BoundSelect.Prepare(
                "SELECT (SELECT MAX(V) FROM C WHERE C.K = A.ID) AS SubV, TrackOnce(A.ID) AS UdfV, A.ID FROM A, B",
                db,
                out SqlFailure? bindFail,
                hostContext: hostCtx);
            Assert.Null(bindFail);

            using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? openFail);
            Assert.Null(openFail);

            var subVals = new List<int>();
            var udfVals = new List<double>();
            for (MoveOutcome m = cur!.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
            {
                Assert.True(cur.Read(0, out NativeVariant v0, out SqlFailure? rf0, anyOrder: true, out _), rf0?.ToString());
                Assert.True(cur.Read(1, out NativeVariant v1, out SqlFailure? rf1, anyOrder: true, out _), rf1?.ToString());
                subVals.Add((int)v0.Int64);
                udfVals.Add(v1.Double);
            }

            // 4 rows in the cross join: TrackOnce executes at most once per row (4 total, never 8!).
            Assert.Equal(4, udfCalls);
            Assert.Equal(4, subVals.Count);
            Assert.Equal(4, udfVals.Count);
            Assert.All(subVals, static v => Assert.True(v is 100 or 200));
        }
    }

    // -------------------------------------------------------------------------
    // Bundle 2.4: SqlFixture.Capture odd-byte BSTR & 1-D byte SAFEARRAY
    // -------------------------------------------------------------------------

    [Fact]
    public void SqlFixture_Capture_preserves_odd_byte_BSTR_and_1D_byte_SAFEARRAY()
    {
        // 1. Odd-length 3-byte BSTR payload survives Capture without truncation.
        nint oddBstr = Bstrs.FromBytes([0x41, 0x42, 0x43]);
        try
        {
            var nvOdd = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = oddBstr };
            CapturedValue capOdd = SqlFixture.Capture(nvOdd);
            Assert.Equal((int)VarType.Bstr, capOdd.Vt);
            Assert.Equal(3, capOdd.ByteLength);
            Assert.Equal("414243", capOdd.Bytes);
            Assert.Null(capOdd.Text);
        }
        finally
        {
            Bstrs.Free(oddBstr);
        }

        // 2. 1-D VT_ARRAY|VT_UI1 (non-empty and empty) captures exact ArrayValue bounds and lowercase hex bytes.
        nint psa = SafeArrays.Create(VarType.UI1, (0, 4));
        var nvArr = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = psa };
        try
        {
            byte* elem = (byte*)SafeArrays.ElementPointer(psa, 0);
            elem[0] = 0xDE;
            elem[1] = 0xAD;
            elem[2] = 0xBE;
            elem[3] = 0xEF;
            CapturedValue capArr = SqlFixture.Capture(nvArr);
            Assert.Equal((int)(VarType.Array | VarType.UI1), capArr.Vt);
            Assert.Null(capArr.Unsupported);
            Assert.NotNull(capArr.Array);
            Assert.Equal((int)VarType.UI1, capArr.Array!.ElementVt);
            Assert.Single(capArr.Array.Bounds);
            Assert.Equal(new ArrayBound(0, 4), capArr.Array.Bounds[0]);
            Assert.Equal("deadbeef", capArr.Array.Bytes);
        }
        finally
        {
            SelectValues.Clear(ref nvArr);
        }

        nint emptyPsa = SafeArrays.Create(VarType.UI1, (0, 0));
        var nvEmpty = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = emptyPsa };
        try
        {
            CapturedValue capEmpty = SqlFixture.Capture(nvEmpty);
            Assert.Equal((int)(VarType.Array | VarType.UI1), capEmpty.Vt);
            Assert.Null(capEmpty.Unsupported);
            Assert.NotNull(capEmpty.Array);
            Assert.Equal(new ArrayBound(0, 0), capEmpty.Array!.Bounds[0]);
            Assert.Equal(string.Empty, capEmpty.Array.Bytes);
        }
        finally
        {
            SelectValues.Clear(ref nvEmpty);
        }
    }
}
