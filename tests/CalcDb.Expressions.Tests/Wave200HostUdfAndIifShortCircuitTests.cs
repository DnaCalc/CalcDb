using CalcDb.Expressions.Host;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Expressions.Tests;

/// <summary>
/// Wave 200 Track 1 (R-EXPR-1 / R-UDF-1): replays
/// <c>evidence/r-access-host/udf-callbacks-groupby-orderby-and-reentrancy-accdb</c> (<c>833ba76187.a1</c>)
/// verifying <c>IIf(cond, trueExpr, falseExpr)</c> short-circuiting across <c>AccessApplicationEval</c> and
/// <c>AccessHostedDao</c> SQL (never invoking untaken host UDFs or evaluating <c>1/0</c>), and verifying that
/// host UDFs in <c>Field.DefaultValue</c> (<c>call 45</c>) and <c>Field.ValidationRule</c> (<c>call 47</c>) fail
/// ACE <c>3388</c> (<c>Unknown function ...</c>).
/// </summary>
public sealed class Wave200HostUdfAndIifShortCircuitTests
{
    private static readonly TextCollation GeneralCollation = DatabaseCollation.For(new TextSortOrder(0x0409, 0, 0))!;

    private sealed class EmptySchema : ExpressionSchema;

    private sealed class EmptyRow : IExpressionRow
    {
        public static EmptyRow Instance { get; } = new();
        public IRecordCursor? Source(int source) => null;
        public NativeVariant Slot(int slot) => default;
    }

    private sealed class TwoColSchema : ExpressionSchema
    {
        public override SlotBinding? Substitute(SyntaxNode node)
        {
            if (node.Kind == SyntaxKind.Name && node.Text is { } name)
            {
                if (name.Equals("ID", StringComparison.OrdinalIgnoreCase))
                {
                    return new SlotBinding(0, VarType.I4, StaticType.Value);
                }
                if (name.Equals("V", StringComparison.OrdinalIgnoreCase))
                {
                    return new SlotBinding(1, VarType.I4, StaticType.Value);
                }
            }
            return null;
        }
    }

    private sealed class TwoColRow(int id, int v) : IExpressionRow
    {
        public IRecordCursor? Source(int source) => null;

        public NativeVariant Slot(int slot) =>
            new() { Vt = (ushort)VarType.I4, Int64 = slot == 0 ? id : v };
    }

    private sealed class DelegateInvokerOwner(
        string providerIdentity,
        long providerIncarnation,
        Func<HostInvokeRequest, HostInvokeOutcome> invoke) : IHostInvokerOwner
    {
        public string ProviderIdentity { get; } = providerIdentity;
        public long ProviderIncarnation { get; } = providerIncarnation;
        public HostApartmentContext ApartmentContext => HostApartmentContext.Portable;
        public IHostInvokerOwner Retain() => this;
        public HostInvokeOutcome Invoke(HostInvokeRequest request) => invoke(request);
        public void Dispose() { }
    }

    private static HostFunctionRegistry CreateTraceRegistry(List<string> trace)
    {
        var registry = new HostFunctionRegistry();
        int step = 0;

        using var doubleOwner = new DelegateInvokerOwner("Access.Host.CalcDbUdf2", 1, req =>
        {
            NativeVariant arg = req.Arguments[0].ReadBorrowedVariant();
            if (arg.Vt == (ushort)VarType.Null)
            {
                trace.Add($"{++step}:D(Null)");
                return HostInvokeOutcome.Success(OwnedVariant.Null());
            }
            int v = (int)arg.Int64;
            trace.Add($"{++step}:D({v})");
            return HostInvokeOutcome.Success(OwnedVariant.FromInt32(v * 2));
        });
        registry.Register(new FunctionRegistration
        {
            CanonicalName = "CalcDbDouble",
            ProviderIdentity = "Access.Host.CalcDbUdf2",
            SemanticFamily = FunctionSemanticFamily.AccessHost,
            ArgumentContracts = [ArgumentContract.ByValVariant("v", 0)],
            PolicyCapabilityIdentity = HostCapabilityIds.AccessHost("calcdbdouble"),
            InvokerOwner = doubleOwner,
        });

        using var failOwner = new DelegateInvokerOwner("Access.Host.CalcDbUdf2", 1, req =>
        {
            NativeVariant arg = req.Arguments[0].ReadBorrowedVariant();
            int v = arg.Vt == (ushort)VarType.Null ? 0 : (int)arg.Int64;
            trace.Add($"{++step}:FAIL({v})");
            return HostInvokeOutcome.Success(OwnedVariant.FromInt32(-999));
        });
        registry.Register(new FunctionRegistration
        {
            CanonicalName = "CalcDbFail",
            ProviderIdentity = "Access.Host.CalcDbUdf2",
            SemanticFamily = FunctionSemanticFamily.AccessHost,
            ArgumentContracts = [ArgumentContract.ByValVariant("v", 0)],
            PolicyCapabilityIdentity = HostCapabilityIds.AccessHost("calcdbfail"),
            InvokerOwner = failOwner,
        });

        using var defOwner = new DelegateInvokerOwner("Access.Host.CalcDbUdf2", 1, _ =>
        {
            trace.Add($"{++step}:DEF()");
            return HostInvokeOutcome.Success(OwnedVariant.FromInt32(42));
        });
        registry.Register(new FunctionRegistration
        {
            CanonicalName = "CalcDbDefault",
            ProviderIdentity = "Access.Host.CalcDbUdf2",
            SemanticFamily = FunctionSemanticFamily.AccessHost,
            ArgumentContracts = [],
            PolicyCapabilityIdentity = HostCapabilityIds.AccessHost("calcdbdefault"),
            InvokerOwner = defOwner,
        });

        using var chkOwner = new DelegateInvokerOwner("Access.Host.CalcDbUdf2", 1, req =>
        {
            NativeVariant arg = req.Arguments[0].ReadBorrowedVariant();
            trace.Add($"{++step}:CHK({arg.Int64})");
            return HostInvokeOutcome.Success(OwnedVariant.FromBoolean(arg.Int64 > 0));
        });
        registry.Register(new FunctionRegistration
        {
            CanonicalName = "CalcDbCheck",
            ProviderIdentity = "Access.Host.CalcDbUdf2",
            SemanticFamily = FunctionSemanticFamily.AccessHost,
            ArgumentContracts = [ArgumentContract.ByValVariant("v", 0)],
            PolicyCapabilityIdentity = HostCapabilityIds.AccessHost("calcdbcheck"),
            InvokerOwner = chkOwner,
        });

        return registry;
    }

    [Fact]
    public void IIf_short_circuits_untaken_host_udf_and_divide_by_zero_in_eval_and_sql()
    {
        // evidence/r-access-host/udf-callbacks-groupby-orderby-and-reentrancy-accdb (833ba76187.a1 calls 67..78):
        var trace = new List<string>();
        using HostFunctionRegistry registry = CreateTraceRegistry(trace);

        ExpressionHostContext evalHost = ExpressionHostContext.AccessApplicationEval(registry);
        var evalCtx = new ExpressionContext(7177, TextCompareMode.Database, GeneralCollation, ExpressionUse.Query);

        // Call 67-68: IIf(True, CalcDbDouble(5), CalcDbFail(1)) -> 10, trace "1:D(5);"
        using (BoundExpression? b = BoundExpression.Compile("IIf(True, CalcDbDouble(5), CalcDbFail(1))", new EmptySchema(), evalCtx, evalHost, out ExpressionFailure? fail))
        {
            Assert.Null(fail);
            Assert.True(b!.Evaluate(EmptyRow.Instance));
            Assert.Equal((ushort)VarType.I4, b.Value.Vt);
            Assert.Equal(10, b.Value.Int64);
            Assert.Equal(["1:D(5)"], trace);
        }

        // Call 70-71: IIf(False, CalcDbFail(1), CalcDbDouble(6)) -> 12, trace only calls CalcDbDouble(6)
        trace.Clear();
        using (BoundExpression? b = BoundExpression.Compile("IIf(False, CalcDbFail(1), CalcDbDouble(6))", new EmptySchema(), evalCtx, evalHost, out ExpressionFailure? fail))
        {
            Assert.Null(fail);
            Assert.True(b!.Evaluate(EmptyRow.Instance));
            Assert.Equal(12, b.Value.Int64);
            Assert.Single(trace);
            Assert.EndsWith(":D(6)", trace[0], StringComparison.Ordinal);
        }

        // Call 72: IIf(True, CalcDbDouble(5), 1/0) -> 10 (never evaluates 1/0)
        trace.Clear();
        using (BoundExpression? b = BoundExpression.Compile("IIf(True, CalcDbDouble(5), 1/0)", new EmptySchema(), evalCtx, evalHost, out ExpressionFailure? fail))
        {
            Assert.Null(fail);
            Assert.True(b!.Evaluate(EmptyRow.Instance));
            Assert.Equal(10, b.Value.Int64);
            Assert.Single(trace);
            Assert.EndsWith(":D(5)", trace[0], StringComparison.Ordinal);
        }

        // False and Null conditions also skip 1/0 in the true arm
        using (BoundExpression? b = BoundExpression.Compile("IIf(False, 1/0, CalcDbDouble(6))", new EmptySchema(), evalCtx, evalHost, out ExpressionFailure? fail))
        {
            Assert.Null(fail);
            Assert.True(b!.Evaluate(EmptyRow.Instance));
            Assert.Equal(12, b.Value.Int64);
        }
        using (BoundExpression? b = BoundExpression.Compile("IIf(Null, 1/0, CalcDbDouble(7))", new EmptySchema(), evalCtx, evalHost, out ExpressionFailure? fail))
        {
            Assert.Null(fail);
            Assert.True(b!.Evaluate(EmptyRow.Instance));
            Assert.Equal(14, b.Value.Int64);
        }

        // Calls 74..78: SQL SELECT ID, IIf(ID = 1, CalcDbDouble(V), CalcDbFail(V)) AS R FROM T WHERE ID <= 2 ORDER BY ID
        // Row (1, 10) calls only CalcDbDouble(10) -> 20; row (2, 20) calls only CalcDbFail(20) -> -999.
        trace.Clear();
        ExpressionHostContext sqlHost = ExpressionHostContext.AccessHostedDao(registry);
        using (BoundExpression? b = BoundExpression.Compile("IIf(ID = 1, CalcDbDouble(V), CalcDbFail(V))", new TwoColSchema(), evalCtx, sqlHost, out ExpressionFailure? fail))
        {
            Assert.Null(fail);
            Assert.True(b!.Evaluate(new TwoColRow(1, 10)));
            Assert.Equal(20, unchecked((int)b.Value.Int64));
            Assert.True(b.Evaluate(new TwoColRow(2, 20)));
            Assert.Equal(-999, unchecked((int)b.Value.Int64));
            Assert.Equal(2, trace.Count);
            Assert.EndsWith(":D(10)", trace[0], StringComparison.Ordinal);
            Assert.EndsWith(":FAIL(20)", trace[1], StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Host_udfs_in_default_value_and_validation_rule_fail_3388_without_calling_host()
    {
        // evidence/r-access-host/udf-callbacks-groupby-orderby-and-reentrancy-accdb (833ba76187.a1 calls 45, 47):
        var trace = new List<string>();
        using HostFunctionRegistry registry = CreateTraceRegistry(trace);
        ExpressionHostContext hostedDao = ExpressionHostContext.AccessHostedDao(registry);

        var defaultCtx = new ExpressionContext(7177, TextCompareMode.Database, GeneralCollation, ExpressionUse.DefaultValue);
        using (BoundExpression? bDef = BoundExpression.Compile("CalcDbDefault()", new EmptySchema(), defaultCtx, hostedDao, out ExpressionFailure? defFail))
        {
            Assert.Null(bDef);
            Assert.NotNull(defFail);
            Assert.False(defFail!.IsNotModelled);
            Assert.Equal(3388, defFail.Number);
            Assert.Contains("Unknown function 'CalcDbDefault'", defFail.Message, StringComparison.Ordinal);
        }

        var ruleCtx = new ExpressionContext(7177, TextCompareMode.Database, GeneralCollation, ExpressionUse.ValidationRule);
        using (BoundExpression? bRule = BoundExpression.Compile("CalcDbCheck([V])", new TwoColSchema(), ruleCtx, hostedDao, out ExpressionFailure? ruleFail))
        {
            Assert.Null(bRule);
            Assert.NotNull(ruleFail);
            Assert.False(ruleFail!.IsNotModelled);
            Assert.Equal(3388, ruleFail.Number);
            Assert.Contains("Unknown function 'CalcDbCheck'", ruleFail.Message, StringComparison.Ordinal);
        }

        // evidence/r-q129-expr-funcs/func-availability-contexts-{accdb,mdb} (dv_unknown):
        // unregistered uninventored functions on DefaultValue fail ACE 3388 ("Unknown function ...").
        using (BoundExpression? bUnreg = BoundExpression.Compile("TotallyUninventoredFn(1)", new EmptySchema(), defaultCtx, hostedDao, out ExpressionFailure? unregFail))
        {
            Assert.Null(bUnreg);
            Assert.NotNull(unregFail);
            Assert.False(unregFail!.IsNotModelled);
            Assert.Equal(3388, unregFail.Number);
        }

        // Gate 4 Finding 1: OptInDnaHost continues to admit registered DNA UDFs in DefaultValue and ValidationRule.
        string dnaCap = HostCapabilityIds.OptInDnaHost("CalcDb.Dna", "DnaDef");
        using var dnaRegistry = new HostFunctionRegistry();
        using var dnaOwner = new DelegateInvokerOwner("CalcDb.Dna", 1, _ =>
        {
            trace.Add("DNA:DEF()");
            return HostInvokeOutcome.Success(OwnedVariant.FromInt32(42));
        });
        dnaRegistry.Register(new FunctionRegistration
        {
            CanonicalName = "DnaDef",
            ProviderIdentity = "CalcDb.Dna",
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            ArgumentContracts = [],
            PolicyCapabilityIdentity = dnaCap,
            InvokerOwner = dnaOwner,
        });
        ExpressionHostContext dnaHost = ExpressionHostContext.OptInDnaHost(
            dnaRegistry,
            new SandboxPolicyPublisher(SandboxPolicy.CreateOptInDnaHost([dnaCap])));
        using (BoundExpression? bDnaDef = BoundExpression.Compile("DnaDef()", new EmptySchema(), defaultCtx, dnaHost, out ExpressionFailure? dnaDefFail))
        {
            Assert.Null(dnaDefFail);
            Assert.NotNull(bDnaDef);
            Assert.True(bDnaDef!.Evaluate(EmptyRow.Instance));
            Assert.Equal(42, unchecked((int)bDnaDef.Value.Int64));
        }

        // Builtin functions (e.g. Abs([V]) >= 2) still bind cleanly even with a host context attached.
        using (BoundExpression? bBuiltin = BoundExpression.Compile("Abs([V]) >= 2", new TwoColSchema(), ruleCtx, hostedDao, out ExpressionFailure? builtinFail))
        {
            Assert.Null(builtinFail);
            Assert.NotNull(bBuiltin);
            Assert.True(bBuiltin!.Evaluate(new TwoColRow(1, -5)));
            Assert.Equal(-1, (short)bBuiltin.Value.Int64);
        }

        Assert.Equal(["DNA:DEF()"], trace);
    }
}
