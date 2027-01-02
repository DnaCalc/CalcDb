using System.Runtime.InteropServices;

using CalcDb.Expressions.Host;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Expressions.Tests;

/// <summary>
/// Acceptance tests for <c>W-06/host-extension</c> (<c>ggw2</c>, II-10 §§22–27, <c>T-EXPR-51..59</c>),
/// grounded in <c>evidence/r-access-host/</c> (<c>eval-context</c>, <c>generated-module</c>, <c>sandbox-control</c>,
/// <c>udf-error</c>, <c>udf-error-eval</c>, <c>udf-error-query</c>).
/// </summary>
public sealed unsafe class HostExtensionTests
{
    private static readonly ExpressionContext QueryContext = new(
        1033,
        TextCompareMode.Database,
        DatabaseCollation.For(new TextSortOrder(0x0409, 0, 0)),
        ExpressionUse.Query);

    private static readonly ExpressionContext FindContext = new(
        1033,
        TextCompareMode.Database,
        DatabaseCollation.For(new TextSortOrder(0x0409, 0, 0)),
        ExpressionUse.Find);

    private static readonly EmptySchema Schema = new();

    private sealed class EmptySchema : ExpressionSchema;

    private sealed class EmptyRow : IExpressionRow
    {
        public static EmptyRow Instance { get; } = new();
        public IRecordCursor? Source(int source) => null;
        public NativeVariant Slot(int slot) => default;
    }

    private sealed class DelegateInvokerOwner : IHostInvokerOwner
    {
        private readonly Func<HostInvokeRequest, HostInvokeOutcome> _invoke;
        private readonly Action? _onRetain;
        private readonly Action? _onDispose;
        private int _disposed;

        public DelegateInvokerOwner(
            string providerIdentity,
            long providerIncarnation,
            Func<HostInvokeRequest, HostInvokeOutcome> invoke,
            Action? onRetain = null,
            Action? onDispose = null,
            HostApartmentContext? apartmentContext = null)
        {
            ProviderIdentity = providerIdentity;
            ProviderIncarnation = providerIncarnation;
            _invoke = invoke;
            _onRetain = onRetain;
            _onDispose = onDispose;
            ApartmentContext = apartmentContext ?? HostApartmentContext.Portable;
        }

        public string ProviderIdentity { get; }
        public long ProviderIncarnation { get; }
        public HostApartmentContext ApartmentContext { get; }
        public int RetainCount { get; private set; }
        public int DisposeCount { get; private set; }

        public IHostInvokerOwner Retain()
        {
            RetainCount++;
            _onRetain?.Invoke();
            return new RetainedChild(this);
        }

        public HostInvokeOutcome Invoke(HostInvokeRequest request) => _invoke(request);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                DisposeCount++;
                _onDispose?.Invoke();
            }
        }

        private sealed class RetainedChild(DelegateInvokerOwner parent) : IHostInvokerOwner
        {
            private int _disposed;
            public string ProviderIdentity => parent.ProviderIdentity;
            public long ProviderIncarnation => parent.ProviderIncarnation;
            public HostApartmentContext ApartmentContext => parent.ApartmentContext;
            public IHostInvokerOwner Retain() => parent.Retain();
            public HostInvokeOutcome Invoke(HostInvokeRequest request) => parent.Invoke(request);
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    parent.DisposeCount++;
                    parent._onDispose?.Invoke();
                }
            }
        }
    }

    private sealed class ThrowingDisposable : IDisposable
    {
        public void Dispose() => throw new InvalidOperationException("Simulated deferred foreign cleanup failure.");
    }

    private sealed class StubCatalogSource(Dictionary<string, DomainCatalogResolution> entries) : IDomainCatalogSource
    {
        public DomainCatalogResolution ResolveDomain(string normalizedName) =>
            entries.TryGetValue(normalizedName, out DomainCatalogResolution? res)
                ? res
                : new DomainCatalogResolution(Exists: false, DomainSourceKind.Table, normalizedName);
    }

    private static HostFunctionRegistry CreateAccessSmokeRegistry(List<string> traceLog)
    {
        var registry = new HostFunctionRegistry();

        using var echoOwner = new DelegateInvokerOwner("Access.Host.CalcDbGen", 1, req =>
        {
            NativeVariant x = req.Arguments[0].ReadBorrowedVariant();
            return HostInvokeOutcome.Success(CopyToOwned(x));
        });
        registry.Register(new FunctionRegistration
        {
            CanonicalName = "CalcDbEcho",
            ProviderIdentity = "Access.Host.CalcDbGen",
            SemanticFamily = FunctionSemanticFamily.AccessHost,
            ModuleQualifier = "CalcDbGen",
            QualificationPolicy = NameQualificationPolicy.UnqualifiedOnly,
            ArgumentContracts = [ArgumentContract.ByValVariant("x", 0)],
            PolicyCapabilityIdentity = HostCapabilityIds.AccessHost("calcdbecho"),
            InvokerOwner = echoOwner,
        });

        using var nzOwner = new DelegateInvokerOwner("Access.Host", 1, req =>
        {
            NativeVariant val = req.Arguments[0].ReadBorrowedVariant();
            if (val.Vt == (ushort)VarType.Null)
            {
                NativeVariant fallback = req.Arguments[1].Kind == CallFrameArgumentKind.MissingOptional
                    ? default
                    : req.Arguments[1].ReadBorrowedVariant();
                return HostInvokeOutcome.Success(CopyToOwned(fallback));
            }
            return HostInvokeOutcome.Success(CopyToOwned(val));
        });
        registry.Register(new FunctionRegistration
        {
            CanonicalName = "Nz",
            ProviderIdentity = "Access.Host",
            SemanticFamily = FunctionSemanticFamily.AccessHost,
            ArgumentContracts =
            [
                ArgumentContract.ByValVariant("Value", 0),
                ArgumentContract.OptionalVariant("ValueIfNull", 1),
            ],
            PolicyCapabilityIdentity = HostCapabilityIds.AccessHost("nz"),
            InvokerOwner = nzOwner,
        });

        using var doubleOwner = new DelegateInvokerOwner("Access.Host.CalcDbGen", 1, req =>
        {
            NativeVariant x = req.Arguments[0].ReadBorrowedVariant();
            return HostInvokeOutcome.Success(OwnedVariant.FromDouble(x.Double * 2.0));
        });
        registry.Register(new FunctionRegistration
        {
            CanonicalName = "CalcDbDouble",
            ProviderIdentity = "Access.Host.CalcDbGen",
            SemanticFamily = FunctionSemanticFamily.AccessHost,
            ArgumentContracts = [ArgumentContract.ByValTyped("x", 0, VarType.R8)],
            PolicyCapabilityIdentity = HostCapabilityIds.AccessHost("calcdbdouble"),
            InvokerOwner = doubleOwner,
        });

        using var optOwner = new DelegateInvokerOwner("Access.Host.CalcDbGen", 1, req =>
        {
            CallFrameArgument a = req.Arguments[0];
            CallFrameArgument b = req.Arguments[1];
            bool isMissing = a.Kind == CallFrameArgumentKind.MissingOptional;
            string typeName = a.Kind switch
            {
                CallFrameArgumentKind.MissingOptional => "Error",
                CallFrameArgumentKind.ExplicitNull => "Null",
                CallFrameArgumentKind.ExplicitEmpty => "Empty",
                _ => ((VarType)a.ReadBorrowedVariant().Vt) switch
                {
                    VarType.I4 => "Long",
                    VarType.Bstr => "String",
                    _ => ((VarType)a.ReadBorrowedVariant().Vt).ToString(),
                },
            };
            NativeVariant bVar = b.ReadBorrowedVariant();
            int bVal = *(int*)&bVar.Int64;
            return HostInvokeOutcome.Success(OwnedVariant.FromText($"{isMissing}|{typeName}|{bVal}"));
        });
        registry.Register(new FunctionRegistration
        {
            CanonicalName = "CalcDbOpt",
            ProviderIdentity = "Access.Host.CalcDbGen",
            SemanticFamily = FunctionSemanticFamily.AccessHost,
            ArgumentContracts =
            [
                ArgumentContract.OptionalVariant("a", 0),
                ArgumentContract.OptionalTyped("b", 1, VarType.I4, 7),
            ],
            PolicyCapabilityIdentity = HostCapabilityIds.AccessHost("calcdbopt"),
            InvokerOwner = optOwner,
        });

        using var traceOwner = new DelegateInvokerOwner("Access.Host.CalcDbGen", 1, req =>
        {
            NativeVariant x = req.Arguments[0].ReadBorrowedVariant();
            traceLog.Add($"{traceLog.Count + 1}:{(VarType)x.Vt}={FormatVariant(x)}");
            return HostInvokeOutcome.Success(CopyToOwned(x));
        });
        registry.Register(new FunctionRegistration
        {
            CanonicalName = "CalcDbTrace",
            ProviderIdentity = "Access.Host.CalcDbGen",
            SemanticFamily = FunctionSemanticFamily.AccessHost,
            ArgumentContracts = [ArgumentContract.ByValVariant("x", 0)],
            PolicyCapabilityIdentity = HostCapabilityIds.AccessHost("calcdbtrace"),
            InvokerOwner = traceOwner,
        });

        using var envOkOwner = new DelegateInvokerOwner("Access.Host.CalcDbGen", 1, _ =>
            HostInvokeOutcome.Success(OwnedVariant.FromBoolean(true)));
        registry.Register(new FunctionRegistration
        {
            CanonicalName = "CalcDbEnvOk",
            ProviderIdentity = "Access.Host.CalcDbGen",
            SemanticFamily = FunctionSemanticFamily.AccessHost,
            ArgumentContracts = [],
            ResultContract = new ResultContract(VarType.Bool, NormalizeBoolToInt16InExpression: true),
            PolicyCapabilityIdentity = HostCapabilityIds.AccessHost("calcdbenvok"),
            InvokerOwner = envOkOwner,
        });

        return registry;
    }

    private static OwnedVariant CopyToOwned(in NativeVariant v) => (VarType)v.Vt switch
    {
        VarType.Empty => OwnedVariant.Empty(),
        VarType.Null => OwnedVariant.Null(),
        VarType.I2 => OwnedVariant.FromInt16(unchecked((short)v.Int64)),
        VarType.I4 => OwnedVariant.FromInt32(unchecked((int)v.Int64)),
        VarType.R8 => OwnedVariant.FromDouble(v.Double),
        VarType.Bool => OwnedVariant.FromBoolean(unchecked((short)v.Int64) != 0),
        VarType.Bstr => OwnedVariant.FromText(Bstrs.Chars(v.Pointer)),
        VarType.Error => OwnedVariant.FromError(unchecked((int)v.Int64)),
        _ => throw new NotSupportedException($"Test helper copy does not handle VT {(VarType)v.Vt}."),
    };

    private static string FormatVariant(in NativeVariant v) => (VarType)v.Vt switch
    {
        VarType.Null => "Null",
        VarType.Empty => "Empty",
        VarType.I4 => unchecked((int)v.Int64).ToString(System.Globalization.CultureInfo.InvariantCulture),
        VarType.R8 => v.Double.ToString(System.Globalization.CultureInfo.InvariantCulture),
        VarType.Bstr => Bstrs.Chars(v.Pointer).ToString(),
        _ => v.Int64.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    // ---- T-EXPR-51 & evidence/r-access-host/eval-context, generated-module, sandbox-control ----

    [Fact]
    public void T_EXPR_51_Host_routes_distinguish_access_eval_dao_standalone_ado_and_optin_dna()
    {
        List<string> trace = [];
        using HostFunctionRegistry registry = CreateAccessSmokeRegistry(trace);

        // 1. AccessApplicationEval admits Nz, CalcDbEcho (unqualified), and rejects CalcDbGen.CalcDbEcho (2517, generated-module call 33).
        var evalHost = ExpressionHostContext.AccessApplicationEval(registry);
        using (BoundExpression nzExpr = BoundExpression.Compile("Nz(Null, 5)", Schema, QueryContext, evalHost, out ExpressionFailure? nzFail)!)
        {
            Assert.Null(nzFail);
            Assert.True(nzExpr.Portability.IsNonPortable);
            Assert.True(nzExpr.Evaluate(EmptyRow.Instance));
            Assert.Equal(VarType.I4, (VarType)nzExpr.Value.Vt);
            Assert.Equal(5, (int)nzExpr.Value.Int64);
        }

        Assert.Null(BoundExpression.Compile("CalcDbGen.CalcDbEcho(5)", Schema, QueryContext, evalHost, out ExpressionFailure? qualFail, out SandboxAdmissionCause qualCause));
        Assert.NotNull(qualFail);
        Assert.Equal(2517, qualFail!.Number);
        Assert.Equal(SandboxAdmissionCause.BindingTypeFailure, qualCause);

        // 2. AccessHostedDao admits Nz and CalcDbEcho in queries.
        var accessDaoHost = ExpressionHostContext.AccessHostedDao(registry);
        using (BoundExpression echoExpr = BoundExpression.Compile("CalcDbEcho(42)", Schema, QueryContext, accessDaoHost, out ExpressionFailure? echoFail)!)
        {
            Assert.Null(echoFail);
            Assert.True(echoExpr.Evaluate(EmptyRow.Instance));
            Assert.Equal(42, (int)echoExpr.Value.Int64);
        }

        // 3. StandaloneDao and AdmittedAdo refuse Nz, Eval, CalcDbEcho, Forms!F!C with MissingHostContext (ACE 3085 in Query, 3072 in Find).
        var standaloneHost = new ExpressionHostContext(
            HostExpressionRoute.StandaloneDao,
            new SandboxPolicyPublisher(SandboxPolicy.CreateStandaloneDefault()),
            registry);
        foreach (string missingExpr in new[] { "Nz(Null, 5)", "Eval('2*3')", "CalcDbEcho(1)" })
        {
            Assert.Null(BoundExpression.Compile(missingExpr, Schema, QueryContext, standaloneHost, out ExpressionFailure? qFail, out SandboxAdmissionCause qCause));
            Assert.Equal(3085, qFail!.Number);
            Assert.Equal(SandboxAdmissionCause.MissingHostContext, qCause);

            Assert.Null(BoundExpression.Compile(missingExpr, Schema, FindContext, standaloneHost, out ExpressionFailure? fFail, out SandboxAdmissionCause fCause));
            Assert.Equal(3072, fFail!.Number);
            Assert.Equal(SandboxAdmissionCause.MissingHostContext, fCause);
        }

        // Forms!Form1!Text0 never becomes an implicit SQL parameter in host-bound mode.
        Assert.Null(BoundExpression.Compile("Forms!Form1!Text0", Schema, QueryContext, standaloneHost, out ExpressionFailure? formsFail, out SandboxAdmissionCause formsCause));
        Assert.Equal(3061, formsFail!.Number);
        Assert.Equal(SandboxAdmissionCause.MissingHostContext, formsCause);

        // AdmittedAdo without Access host likewise reports MissingHostContext on Access-only functions.
        var adoHost = new ExpressionHostContext(
            HostExpressionRoute.AdmittedAdo,
            new SandboxPolicyPublisher(SandboxPolicy.CreateStandaloneDefault()));
        Assert.Null(BoundExpression.Compile("Nz(Null, 5)", Schema, QueryContext, adoHost, out ExpressionFailure? adoFail, out SandboxAdmissionCause adoCause));
        Assert.Equal(3085, adoFail!.Number);
        Assert.Equal(SandboxAdmissionCause.MissingHostContext, adoCause);

        // 4. Unknown function missing from registry never silently turns into a SQL parameter (eval-context call 27).
        Assert.Null(BoundExpression.Compile("NoSuchFunction(1)", Schema, QueryContext, evalHost, out ExpressionFailure? missingFail, out SandboxAdmissionCause missingCause));
        Assert.Equal(2425, missingFail!.Number);
        Assert.Equal(SandboxAdmissionCause.MissingOrAmbiguousIdentity, missingCause);

        // 5. Sandbox control (evidence/r-access-host/eval-context calls 28-29/34 & sandbox-control calls 19-24):
        // Environ and CurDir are blocked by expression-service sandbox mode (PolicyDenied), while CalcDbEnvOk succeeds in VBA.
        Assert.Null(BoundExpression.Compile("Environ('TEMP')", Schema, QueryContext, accessDaoHost, out ExpressionFailure? envFail, out SandboxAdmissionCause envCause));
        Assert.Equal(3085, envFail!.Number);
        Assert.Equal(SandboxAdmissionCause.PolicyDenied, envCause);

        Assert.Null(BoundExpression.Compile("CurDir()", Schema, QueryContext, evalHost, out ExpressionFailure? curDirFail, out SandboxAdmissionCause curDirCause));
        Assert.Equal(2425, curDirFail!.Number);
        Assert.Equal(SandboxAdmissionCause.PolicyDenied, curDirCause);

        using (BoundExpression envOkExpr = BoundExpression.Compile("CalcDbEnvOk()", Schema, QueryContext, accessDaoHost, out ExpressionFailure? envOkFail)!)
        {
            Assert.Null(envOkFail);
            Assert.True(envOkExpr.Evaluate(EmptyRow.Instance));
            // r-access-host/sandbox-control call 24: VBA Boolean projects as VT_I2 -1 in SQL/Eval expressions.
            Assert.Equal(VarType.I2, (VarType)envOkExpr.Value.Vt);
            Assert.Equal(-1, (short)envOkExpr.Value.Int64);
        }

        // 6. OptInDnaHost admits explicit opt-in capabilities and marks query non-portable.
        string dnaCap = HostCapabilityIds.OptInDnaHost("CalcVBA.AddIn", "XllScale");
        using var dnaRegistry = new HostFunctionRegistry();
        using var dnaOwner = new DelegateInvokerOwner("CalcVBA.AddIn", 1, req =>
        {
            NativeVariant vVar = req.Arguments[0].ReadBorrowedVariant();
            int v = *(int*)&vVar.Int64;
            return HostInvokeOutcome.Success(OwnedVariant.FromInt32(v * 10));
        });
        dnaRegistry.Register(new FunctionRegistration
        {
            CanonicalName = "XllScale",
            ProviderIdentity = "CalcVBA.AddIn",
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            ArgumentContracts = [ArgumentContract.ByValTyped("x", 0, VarType.I4)],
            PolicyCapabilityIdentity = dnaCap,
            InvokerOwner = dnaOwner,
        });
        var dnaHost = ExpressionHostContext.OptInDnaHost(
            dnaRegistry,
            new SandboxPolicyPublisher(SandboxPolicy.CreateOptInDnaHost([dnaCap])));
        using (BoundExpression dnaExpr = BoundExpression.Compile("XllScale(4)", Schema, QueryContext, dnaHost, out ExpressionFailure? dnaFail)!)
        {
            Assert.Null(dnaFail);
            Assert.True(dnaExpr.Portability.IsNonPortable);
            Assert.Contains("CalcVBA.AddIn", dnaExpr.Portability.RequiredHostIdentities);
            Assert.True(dnaExpr.Evaluate(EmptyRow.Instance));
            Assert.Equal(40, (int)dnaExpr.Value.Int64);
        }
    }

    [Fact]
    public void Default_null_host_context_preserves_standalone_behavior_and_portable_summary()
    {
        using BoundExpression expr = BoundExpression.Compile("1 + 2", Schema, QueryContext, hostContext: null, out ExpressionFailure? failure)!;
        Assert.Null(failure);
        Assert.Null(expr.HostContext);
        Assert.False(expr.Portability.IsNonPortable);
        Assert.Empty(expr.BoundHostFunctions);
        Assert.True(expr.Evaluate(EmptyRow.Instance));
        Assert.Equal(3, (int)expr.Value.Int64);

        Assert.Null(BoundExpression.Compile("Nz(1, 2)", Schema, QueryContext, hostContext: null, out ExpressionFailure? nzFail));
        Assert.Equal(3085, nzFail!.Number);
        Assert.True(FunctionInventory.ResolveMetadata("Environ")!.Value.IsSandboxBlockedInExpressionService);
        Assert.True(FunctionInventory.ResolveMetadata("Nz")!.Value.RequiresHostContext);
    }

    // ---- T-EXPR-52: registry identities, reload/unregister, lock-free Retain/Dispose, portability propagation ----

    [Fact]
    public void T_EXPR_52_Registry_aliases_replace_reload_retain_active_calls_and_never_run_foreign_addref_under_lock()
    {
        using var registry = new HostFunctionRegistry(registryIncarnation: 10);

        // Verify foreign Retain() and Dispose() can reenter registry.Resolve without deadlocking (proving no registry lock is held).
        using var ownerV1 = new DelegateInvokerOwner(
            "ProviderA",
            1,
            _ => HostInvokeOutcome.Success(OwnedVariant.FromInt32(100)),
            onRetain: () => _ = registry.Resolve("DoesNotExist", ExpressionUse.Query, HostExpressionRoute.OptInDnaHost, out _),
            onDispose: () => _ = registry.Resolve("DoesNotExist", ExpressionUse.Query, HostExpressionRoute.OptInDnaHost, out _));

        FunctionDescriptor d1 = registry.Register(new FunctionRegistration
        {
            CanonicalName = "FnPrimary",
            Aliases = ["FnAlias"],
            ProviderIdentity = "ProviderA",
            DefinitionGeneration = 1,
            SignatureGeneration = 1,
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            PolicyCapabilityIdentity = "dna.host.providera.fn",
            InvokerOwner = ownerV1,
        });

        // Same FunctionIdentity across canonical name and alias.
        HostResolutionResult rPrimary = registry.Resolve("FnPrimary", ExpressionUse.Query, HostExpressionRoute.OptInDnaHost, out HostInvokerLease? l1);
        HostResolutionResult rAlias = registry.Resolve("FnAlias", ExpressionUse.Query, HostExpressionRoute.OptInDnaHost, out HostInvokerLease? l2);
        using (l1)
        using (l2)
        {
            Assert.Equal(HostResolutionStatus.Resolved, rPrimary.Status);
            Assert.Equal(HostResolutionStatus.Resolved, rAlias.Status);
            Assert.Equal(d1.FunctionIdentity, rPrimary.Descriptor!.FunctionIdentity);
            Assert.Equal(d1.FunctionIdentity, rAlias.Descriptor!.FunctionIdentity);
            Assert.Equal(HostEffectFlags.OpaqueCallbackDefault, d1.Effects);
        }

        // Bind expression under v1 before replacement/reload.
        var publisher = new SandboxPolicyPublisher(SandboxPolicy.CreateOptInDnaHost(["dna.host.providera.fn"]));
        var host = ExpressionHostContext.OptInDnaHost(registry, publisher);
        using BoundExpression boundV1 = BoundExpression.Compile("FnAlias()", Schema, QueryContext, host, out ExpressionFailure? bindFail)!;
        Assert.Null(bindFail);

        // Replace with v2: new FunctionIdentity (never reused), bumped BindingGeneration.
        long genBeforeReplace = registry.BindingGeneration;
        using var ownerV2 = new DelegateInvokerOwner("ProviderA", 1, _ => HostInvokeOutcome.Success(OwnedVariant.FromInt32(200)));
        FunctionDescriptor d2 = registry.Replace(new FunctionRegistration
        {
            CanonicalName = "FnPrimary",
            Aliases = ["FnAlias"],
            ProviderIdentity = "ProviderA",
            DefinitionGeneration = 2,
            SignatureGeneration = 2,
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            ArgumentContracts = [ArgumentContract.OptionalTyped("p", 0, VarType.I4, 5)],
            PolicyCapabilityIdentity = "dna.host.providera.fn",
            InvokerOwner = ownerV2,
        });

        Assert.NotEqual(d1.FunctionIdentity, d2.FunctionIdentity);
        Assert.True(registry.BindingGeneration > genBeforeReplace);
        Assert.Equal(100, (*(int*)&boundV1.BoundHostFunctions[0].Lease.Owner.Invoke(new HostInvokeRequest
        {
            InvocationId = 1,
            FunctionIdentity = d1.FunctionIdentity,
            InvokedName = "FnAlias",
            MemberKind = HostMemberKind.Function,
            Route = HostExpressionRoute.OptInDnaHost,
            Lcid = 1033,
            Arguments = [],
            Attempt = new InvocationAttempt(new HostOperationScope(), 0, 0, 0, d1, HostExpressionRoute.OptInDnaHost),
        }).ReturnValue!.Pointer->Int64));

        // ReloadProvider bumps ProviderIncarnation and assigns new FunctionIdentity; active boundV1 still retains d1.
        IReadOnlyList<FunctionDescriptor> reloaded = registry.ReloadProvider("ProviderA",
        [
            new FunctionRegistration
            {
                CanonicalName = "FnPrimary",
                ProviderIdentity = "ProviderA",
                DefinitionGeneration = 3,
                SignatureGeneration = 2,
                SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
                PolicyCapabilityIdentity = "dna.host.providera.fn",
                InvokerOwner = ownerV2,
            },
        ]);
        Assert.Single(reloaded);
        Assert.Equal(2, reloaded[0].ProviderIncarnation);
        Assert.NotEqual(d2.FunctionIdentity, reloaded[0].FunctionIdentity);
        Assert.Equal(d1.FunctionIdentity, boundV1.BoundHostFunctions[0].Descriptor.FunctionIdentity);

        // Unregister removes future resolution while retained active leases survive until disposed.
        Assert.True(registry.Unregister("FnPrimary"));
        Assert.Equal(HostResolutionStatus.NotFound, registry.Resolve("FnPrimary", ExpressionUse.Query, HostExpressionRoute.OptInDnaHost, out _).Status);
        Assert.Equal(HostResolutionStatus.NotFound, registry.Resolve("FnAlias", ExpressionUse.Query, HostExpressionRoute.OptInDnaHost, out _).Status);
    }

    [Fact]
    public void T_EXPR_52_RQ_EXPR_03_Portability_unions_direct_nested_query_domain_and_unresolved_dynamic_without_invoking()
    {
        int invocationCount = 0;
        using var registry = new HostFunctionRegistry();
        using var udfOwner = new DelegateInvokerOwner("CalcVBA.Mod", 1, _ =>
        {
            invocationCount++;
            return HostInvokeOutcome.Success(OwnedVariant.FromInt32(1));
        });
        registry.Register(new FunctionRegistration
        {
            CanonicalName = "HostUdf",
            ProviderIdentity = "CalcVBA.Mod",
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            ArgumentContracts = [ArgumentContract.ByValTyped("x", 0, VarType.I4)],
            PolicyCapabilityIdentity = HostCapabilityIds.OptInDnaHost("CalcVBA.Mod", "HostUdf"),
            InvokerOwner = udfOwner,
        });

        // Policy intentionally denies HostUdf execution at runtime; DomainCallPlan metadata propagation neither invokes nor grants permission.
        var deniedPolicy = new SandboxPolicyPublisher(SandboxPolicy.CreateStandaloneDefault());
        var host = new ExpressionHostContext(
            HostExpressionRoute.AccessHostedDao,
            deniedPolicy,
            registry,
            new DomainDatabaseBinding("db://main.accdb", "ws0", 1, HostExpressionRoute.AccessHostedDao));

        PortabilityRequirements nestedSavedQueryPortability = PortabilityRequirements.FromDependency(
            PortabilityDependency.OptInDnaHost(
                "CalcVBA.SavedDep",
                "dna.host.saveddep.fn",
                PortabilityOrigin.SavedQuery("Q_Inner")));

        var catalog = new StubCatalogSource(new Dictionary<string, DomainCatalogResolution>(StringComparer.OrdinalIgnoreCase)
        {
            ["Q_Inner"] = new DomainCatalogResolution(true, DomainSourceKind.SavedQuery, "Q_Inner", 5, nestedSavedQueryPortability, ["Q_Inner"]),
        });

        bool created = DomainCallPlan.TryCreate(
            DomainFunction.DLookup,
            "outer-query",
            host.DatabaseBinding,
            projectionText: "HostUdf(1) + Eval(S)",
            rawDomainName: "Q_Inner",
            criteriaText: "ID = 1",
            ExpressionUse.Query,
            host,
            catalog,
            out DomainCallPlan? plan,
            out ExpressionFailure? planFailure,
            out _);

        using (plan)
        {
            Assert.True(created);
            Assert.Null(planFailure);
            Assert.NotNull(plan);
            Assert.Equal(0, invocationCount); // Never eagerly invoked!
            Assert.True(plan!.Portability.IsNonPortable);
            Assert.True(plan.Portability.HasUnresolvedDynamicDependency);
            Assert.Contains("CalcVBA.Mod", plan.Portability.RequiredHostIdentities);
            Assert.Contains("CalcVBA.SavedDep", plan.Portability.RequiredHostIdentities);
            Assert.Contains("Access.Host", plan.Portability.RequiredHostIdentities);
            Assert.False(plan.VisibilityRecipe.SeesBufferedDaoEdit);
            Assert.Equal("HostUdf(1) + Eval(S)", plan.Projection.SourceText);
            Assert.Equal("ID = 1", plan.Criteria!.SourceText);
        }

        // Missing DatabaseBinding is refused rather than opening a global default DB.
        bool missingDb = DomainCallPlan.TryCreate(
            DomainFunction.DLookup,
            "outer-query",
            databaseBinding: null,
            projectionText: "X",
            rawDomainName: "T",
            criteriaText: null,
            ExpressionUse.Query,
            host,
            catalogSource: null,
            out _,
            out ExpressionFailure? dbFail,
            out SandboxAdmissionCause dbCause);
        Assert.False(missingDb);
        Assert.Equal(SandboxAdmissionCause.MissingHostContext, dbCause);
        Assert.Equal("NotModelled.MissingDomainDatabase", dbFail!.NotModelled);
    }

    // ---- T-EXPR-53: optional/Empty/Null/Error/coercion & reversed DISPPARAMS mapping ----

    [Fact]
    public void T_EXPR_53_Call_frame_preserves_missing_empty_null_error_coercion_and_dispparams_reverse_mapping()
    {
        List<string> trace = [];
        using HostFunctionRegistry registry = CreateAccessSmokeRegistry(trace);
        var host = ExpressionHostContext.AccessApplicationEval(registry);

        // CalcDbOpt() -> "True|Error|7" (evidence/r-access-host/generated-module call 20/30)
        using (BoundExpression opt0 = BoundExpression.Compile("CalcDbOpt()", Schema, QueryContext, host, out _)!)
        {
            Assert.True(opt0.Evaluate(EmptyRow.Instance));
            Assert.Equal("True|Error|7", Bstrs.Chars(opt0.Value.Pointer).ToString());
        }

        // CalcDbOpt(Null) -> "False|Null|7" (call 21/31)
        using (BoundExpression optNull = BoundExpression.Compile("CalcDbOpt(Null)", Schema, QueryContext, host, out _)!)
        {
            Assert.True(optNull.Evaluate(EmptyRow.Instance));
            Assert.Equal("False|Null|7", Bstrs.Chars(optNull.Value.Pointer).ToString());
        }

        // Direct HostInvocation preserves ExplicitEmpty and ExplicitError distinct from MissingOptional.
        FunctionDescriptor optDesc = registry.Resolve("CalcDbOpt", ExpressionUse.Query, HostExpressionRoute.AccessApplicationEval, out HostInvokerLease? optLease).Descriptor!;
        using (optLease)
        {
            using OwnedVariant emptyVar = OwnedVariant.Empty();
            using OwnedVariant errVar = OwnedVariant.FromError(unchecked((int)0x800A000B));
            var scope = new HostOperationScope();
            using HostInvocationOutcome emptyOutcome = HostInvocation.PrepareAndExecute(
                optDesc, registry, host.PolicyPublisher, scope,
                [HostCallInput.Value(*emptyVar.Pointer), HostCallInput.Value(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 3 })],
                HostExpressionRoute.AccessApplicationEval, 1033);
            Assert.True(emptyOutcome.Succeeded);
            Assert.Equal("False|Empty|3", Bstrs.Chars(emptyOutcome.Value!.Pointer->Pointer).ToString());

            using HostInvocationOutcome errOutcome = HostInvocation.PrepareAndExecute(
                optDesc, registry, host.PolicyPublisher, scope,
                [HostCallInput.Value(*errVar.Pointer)],
                HostExpressionRoute.AccessApplicationEval, 1033);
            Assert.True(errOutcome.Succeeded);
            Assert.Equal("False|Error|7", Bstrs.Chars(errOutcome.Value!.Pointer->Pointer).ToString());
        }

        // CalcDbDouble("2") -> 4.0; CalcDbDouble("abc") fails coercion (generated-module calls 34-35).
        using (BoundExpression dblOk = BoundExpression.Compile("CalcDbDouble('2')", Schema, QueryContext, host, out _)!)
        {
            Assert.True(dblOk.Evaluate(EmptyRow.Instance));
            Assert.Equal(4.0, dblOk.Value.Double);
        }

        using (BoundExpression dblBad = BoundExpression.Compile("CalcDbDouble('abc')", Schema, QueryContext, host, out _)!)
        {
            Assert.False(dblBad.Evaluate(EmptyRow.Instance));
            Assert.Equal(13, dblBad.LastFailure!.Number);
        }

        // DispparamsMapper: rgvarg[0] is the last positional argument when no named arguments exist;
        // with named args leading rgvarg, positional args follow in reverse order.
        DispparamsMapper positionalMap = DispparamsMapper.CreatePositional(3, baseExpressionNodeId: 100);
        Assert.Equal(2, positionalMap.FromDispparamsIndex(0).LogicalSourceIndex);
        Assert.Equal(102, positionalMap.FromDispparamsIndex(0).ExpressionNodeId);
        Assert.Equal(0, positionalMap.FromDispparamsIndex(2).LogicalSourceIndex);

        DispparamsMapper mixedMap = DispparamsMapper.Create(
        [
            (LogicalSourceIndex: 0, ParameterIndex: 2, ExpressionNodeId: 10, IsNamed: true, NamedDispid: 2),
            (LogicalSourceIndex: 1, ParameterIndex: 0, ExpressionNodeId: 20, IsNamed: false, NamedDispid: null),
            (LogicalSourceIndex: 2, ParameterIndex: 1, ExpressionNodeId: 30, IsNamed: false, NamedDispid: null),
        ]);
        // rgvarg[0] -> named arg (logical 0); rgvarg[1] -> last positional (logical 2); rgvarg[2] -> first positional (logical 1).
        Assert.Equal(0, mixedMap.FromDispparamsIndex(0).LogicalSourceIndex);
        Assert.Equal(2, mixedMap.FromDispparamsIndex(1).LogicalSourceIndex);
        Assert.Equal(1, mixedMap.FromDispparamsIndex(2).LogicalSourceIndex);
    }

    // ---- T-EXPR-54: ByRef temporary vs shared alias group & indirect return ----

    [Fact]
    public void T_EXPR_54_ByRef_temporary_alias_groups_and_indirect_return_snapshot()
    {
        using var registry = new HostFunctionRegistry();
        using var aliasOwner = new DelegateInvokerOwner("CalcVBA.Mod", 1, req =>
        {
            CallFrameArgument arg0 = req.Arguments[0];
            CallFrameArgument arg1 = req.Arguments[1];
            NativeVariant nv1Before = arg1.ReadBorrowedVariant();
            NativeVariant nv0 = arg0.ReadBorrowedVariant();
            int before1 = *(int*)&nv1Before.Int64;
            int val0 = *(int*)&nv0.Int64;
            // Mutate arg0 in place: if aliased, arg1 immediately observes val0 + 10.
            arg0.WriteBack(OwnedVariant.FromInt32(val0 + 10));
            NativeVariant nv1After = arg1.ReadBorrowedVariant();
            int after1 = *(int*)&nv1After.Int64;
            return HostInvokeOutcome.Success(OwnedVariant.FromText($"{before1}->{after1}"));
        });

        FunctionDescriptor desc = registry.Register(new FunctionRegistration
        {
            CanonicalName = "MutatePair",
            ProviderIdentity = "CalcVBA.Mod",
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            ArgumentContracts =
            [
                ArgumentContract.ByRefParameter("a", 0, VarType.I4, ArgumentAliasPolicy.PreserveByRefAlias),
                ArgumentContract.ByRefParameter("b", 1, VarType.I4, ArgumentAliasPolicy.PreserveByRefAlias),
            ],
            ResultContract = new ResultContract(VarType.Variant, ResultAcquisitionMode.SnapshotReferent, AllowByRefReturn: true),
            PolicyCapabilityIdentity = "dna.host.calcvba.mod.mutatepair",
            InvokerOwner = aliasOwner,
        });

        var publisher = new SandboxPolicyPublisher(SandboxPolicy.CreateOptInDnaHost(["dna.host.calcvba.mod.mutatepair"]));
        var scope = new HostOperationScope();

        // 1. Two references to the SAME writable host variable -> shared ByRefAliasGroup.
        using var sharedVar = new ByRefAliasCell(1, "v", VarType.I4, OwnedVariant.FromInt32(5));
        int wbStep = 0;
        using HostInvocationOutcome aliasOutcome = HostInvocation.PrepareAndExecute(
            desc, registry, publisher, scope,
            [HostCallInput.Alias(sharedVar, 1), HostCallInput.Alias(sharedVar, 2)],
            HostExpressionRoute.OptInDnaHost, 1033,
            writebackHandler: (attempt, _) => new WritebackReceipt(wbStep++, attempt.ArgumentCells[0].LogicalIndex, sharedVar.AliasGroupId, true, false));

        Assert.True(aliasOutcome.Succeeded);
        Assert.Equal("5->15", Bstrs.Chars(aliasOutcome.Value!.Pointer->Pointer).ToString());
        Assert.Equal(15, sharedVar.CurrentValue.AsInt32());
        Assert.Equal(2, aliasOutcome.WritebackReceipts.Count);

        // 2. Query-field/scalar temporaries -> independent ByRefTemporary cells (no aliasing, no disk mutation).
        using OwnedVariant fieldSnap0 = OwnedVariant.FromInt32(5);
        using OwnedVariant fieldSnap1 = OwnedVariant.FromInt32(5);
        using HostInvocationOutcome tempOutcome = HostInvocation.PrepareAndExecute(
            desc, registry, publisher, scope,
            [HostCallInput.Value(*fieldSnap0.Pointer, 1), HostCallInput.Value(*fieldSnap1.Pointer, 2)],
            HostExpressionRoute.OptInDnaHost, 1033);

        Assert.True(tempOutcome.Succeeded);
        Assert.Equal("5->5", Bstrs.Chars(tempOutcome.Value!.Pointer->Pointer).ToString());
        Assert.Equal(5, fieldSnap0.AsInt32());
    }

    // ---- T-EXPR-55: declared argument lifetime & explicit clone/retain across Move/Close ----

    [Fact]
    public void T_EXPR_55_Arguments_survive_cursor_move_and_close_within_interval_but_require_clone_beyond_return()
    {
        OwnedVariant? escapedClone = null;
        CallFrameArgument? leakedArgRef = null;
        var scope = new HostOperationScope();

        using var registry = new HostFunctionRegistry();
        using var owner = new DelegateInvokerOwner("CalcVBA.Mod", 1, req =>
        {
            CallFrameArgument arg0 = req.Arguments[0];
            leakedArgRef = arg0;
            // Reenter: move and close the outer cursor while inside the callback!
            scope.NotifyCursorMovedOrRequeried();
            // Argument snapshot stays valid during the invocation interval despite cursor move.
            string duringCall = Bstrs.Chars(arg0.ReadBorrowedVariant().Pointer).ToString();
            escapedClone = arg0.CloneOrRetainForCallee();
            return HostInvokeOutcome.Success(OwnedVariant.FromText(duringCall));
        });

        FunctionDescriptor desc = registry.Register(new FunctionRegistration
        {
            CanonicalName = "BorrowOrClone",
            ProviderIdentity = "CalcVBA.Mod",
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            ArgumentContracts = [ArgumentContract.ByValVariant("s", 0)],
            PolicyCapabilityIdentity = "dna.host.calcvba.mod.borroworclone",
            InvokerOwner = owner,
        });

        var publisher = new SandboxPolicyPublisher(SandboxPolicy.CreateOptInDnaHost(["dna.host.calcvba.mod.borroworclone"]));
        using OwnedVariant bstr = OwnedVariant.FromText("row-payload");
        // Note: scope cursor moved inside callback, so continuation is invalid, yet argument memory stayed valid for call interval and cloned value survives return!
        using HostInvocationOutcome outcome = HostInvocation.PrepareAndExecute(
            desc, registry, publisher, scope,
            [HostCallInput.Value(*bstr.Pointer)],
            HostExpressionRoute.OptInDnaHost, 1033);

        Assert.False(outcome.Succeeded);
        Assert.Equal(ContinuationValidity.SemanticOwnerInvalid, outcome.ContinuationValidity);
        Assert.NotNull(leakedArgRef);
        Assert.True(leakedArgRef!.IsDisposed);
        Assert.Throws<ObjectDisposedException>(() => leakedArgRef.ReadBorrowedVariant());

        using (escapedClone)
        {
            Assert.NotNull(escapedClone);
            Assert.Equal("row-payload", Bstrs.Chars(escapedClone!.Pointer->Pointer).ToString());
        }
    }

    // ---- T-EXPR-56: non-replay on physical replan & non-memoization of distinct occurrences ----

    [Fact]
    public void T_EXPR_56_Physical_replan_does_not_replay_accepted_occurrence_and_distinct_occurrences_are_not_memoized()
    {
        List<string> trace = [];
        using HostFunctionRegistry registry = CreateAccessSmokeRegistry(trace);
        var scope = new HostOperationScope();
        var host = ExpressionHostContext.AccessHostedDao(registry, operationScope: scope);

        // Two identical syntactic calls in one expression have distinct ExpressionNodeIds & NestedCallOrdinals -> NOT memoized!
        using BoundExpression twoCalls = BoundExpression.Compile("CalcDbTrace(1) + CalcDbTrace(1)", Schema, QueryContext, host, out _)!;
        Assert.True(twoCalls.Evaluate(EmptyRow.Instance, explicitInputOccurrence: 1));
        Assert.Equal(2, (int)twoCalls.Value.Int64);
        Assert.Equal(2, trace.Count);

        // Physical replan on the same occurrence (OperationIncarnation=1, InputOccurrence=1): does NOT replay!
        scope.NotifyPhysicalReplanOnly();
        Assert.True(twoCalls.Evaluate(EmptyRow.Instance, explicitInputOccurrence: 1));
        Assert.True(twoCalls.LastHostOutcome!.ReusedAcceptedOccurrence);
        Assert.Equal(2, trace.Count);

        // Distinct row occurrence (InputOccurrence=2) -> executes fresh, NOT memoized!
        Assert.True(twoCalls.Evaluate(EmptyRow.Instance, explicitInputOccurrence: 2));
        Assert.Equal(4, trace.Count);
    }

    // ---- T-EXPR-57: policy revocation before cached execution, serialized race, and nested revocation ----

    [Fact]
    public void T_EXPR_57_Policy_revocation_denies_cached_entry_and_nested_calls_while_active_call_retains_ownership()
    {
        using var registry = new HostFunctionRegistry();
        var publisher = new SandboxPolicyPublisher(SandboxPolicy.CreateOptInDnaHost(["dna.host.p.outer", "dna.host.p.inner"]));
        var scope = new HostOperationScope();

        FunctionDescriptor? innerDesc = null;
        using var innerOwner = new DelegateInvokerOwner("P", 1, _ => HostInvokeOutcome.Success(OwnedVariant.FromInt32(99)));
        innerDesc = registry.Register(new FunctionRegistration
        {
            CanonicalName = "InnerFn",
            ProviderIdentity = "P",
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            PolicyCapabilityIdentity = "dna.host.p.inner",
            InvokerOwner = innerOwner,
        });

        HostInvocationOutcome? nestedOutcome = null;
        using var outerOwner = new DelegateInvokerOwner("P", 1, req =>
        {
            // Revoke inner capability while outer is already running!
            publisher.RevokeCapability("dna.host.p.inner");
            // Outer retains its own ownership; nested call acquires fresh permission and is denied!
            nestedOutcome = HostInvocation.PrepareAndExecute(
                innerDesc!, registry, publisher, scope, [], HostExpressionRoute.OptInDnaHost, 1033,
                expressionNodeId: 2, inputOccurrence: req.Attempt.InputOccurrence, nestedCallOrdinal: 1,
                ancestorInvocation: req.Attempt);
            return HostInvokeOutcome.Success(OwnedVariant.FromInt32(42));
        });
        registry.Register(new FunctionRegistration
        {
            CanonicalName = "OuterFn",
            ProviderIdentity = "P",
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            PolicyCapabilityIdentity = "dna.host.p.outer",
            InvokerOwner = outerOwner,
        });

        var host = ExpressionHostContext.OptInDnaHost(registry, publisher, operationScope: scope);
        using BoundExpression cachedOuter = BoundExpression.Compile("OuterFn()", Schema, QueryContext, host, out _)!;
        using BoundExpression cachedInner = BoundExpression.Compile("InnerFn()", Schema, QueryContext, host, out _)!;

        // Run outer: succeeds and returns 42, while nested inner call was denied PolicyDenied.
        Assert.True(cachedOuter.Evaluate(EmptyRow.Instance));
        Assert.Equal(42, (int)cachedOuter.Value.Int64);
        using (nestedOutcome)
        {
            Assert.NotNull(nestedOutcome);
            Assert.False(nestedOutcome!.Succeeded);
            Assert.Equal(SandboxAdmissionCause.PolicyDenied, nestedOutcome.AdmissionCause);
            Assert.Equal(ExternalEntryState.NotEntered, nestedOutcome.EntryState);
        }

        // Cached InnerFn bound before revocation now fails atomic entry permit at Evaluate!
        Assert.False(cachedInner.Evaluate(EmptyRow.Instance));
        Assert.Equal(SandboxAdmissionCause.PolicyDenied, cachedInner.LastAdmissionCause);
        Assert.Equal(ExternalEntryState.NotEntered, cachedInner.LastHostOutcome!.EntryState);
    }

    // ---- T-EXPR-58 & evidence/r-access-host/udf-error*: continuation vs memory validity, Close, error preservation ----

    [Fact]
    public void T_EXPR_58_Requery_Close_and_provider_errors_preserve_memory_ownership_single_effect_and_primary_error()
    {
        var scope = new HostOperationScope();
        using var registry = new HostFunctionRegistry();
        int effectCount = 0;

        // 1. Callback requeries outer cursor and requests Close -> memory stays owned, single effect recorded, no publication to new incarnation, deferred close completes cleanly.
        using var requeryCloseOwner = new DelegateInvokerOwner("P", 1, req =>
        {
            effectCount++;
            scope.NotifyCursorMovedOrRequeried();
            CloseDisposition closeDisp = scope.RequestClose();
            Assert.Equal(CloseDisposition.Deferred, closeDisp);
            return HostInvokeOutcome.Success(OwnedVariant.FromInt32(777));
        });
        FunctionDescriptor rcDesc = registry.Register(new FunctionRegistration
        {
            CanonicalName = "AuditAndClose",
            ProviderIdentity = "P",
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            PolicyCapabilityIdentity = "dna.host.p.rc",
            InvokerOwner = requeryCloseOwner,
        });

        var publisher = new SandboxPolicyPublisher(SandboxPolicy.CreateOptInDnaHost(["dna.host.p.rc", "dna.host.p.fail"]));
        using HostInvocationOutcome rcOutcome = HostInvocation.PrepareAndExecute(
            rcDesc, registry, publisher, scope, [], HostExpressionRoute.OptInDnaHost, 1033);

        Assert.False(rcOutcome.Succeeded);
        Assert.Equal(ExternalEntryState.Entered, rcOutcome.EntryState);
        Assert.Equal(ContinuationValidity.SemanticOwnerInvalid, rcOutcome.ContinuationValidity);
        Assert.Equal(1, effectCount);
        // Deferred close finished once the outer InvocationAttempt unregistered!
        Assert.True(scope.IsClosed);

        // 2. Provider failure with Uncertain entry + EXCEPINFO + failing deferred cleanup preserves primary error (udf-error*, T-EXPR-60).
        var freshScope = new HostOperationScope();
        using var failOwner = new DelegateInvokerOwner("P", 1, req =>
        {
            req.Attempt.RegisterCleanup(new ThrowingDisposable());
            return HostInvokeOutcome.Failure(
                hResult: unchecked((int)0x80020009),
                entryState: ExternalEntryState.Uncertain,
                errorNumber: HostInvocation.VbaRuntimeError40040,
                exceptionInfo: new HostExceptionInfo(
                    Scode: unchecked((int)0x800A9C68),
                    Source: "CalcDbGen",
                    Description: "CalcDb fixture error at 2",
                    HasDeferredFill: false));
        });
        FunctionDescriptor failDesc = registry.Register(new FunctionRegistration
        {
            CanonicalName = "FailWithCleanupFault",
            ProviderIdentity = "P",
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            PolicyCapabilityIdentity = "dna.host.p.fail",
            InvokerOwner = failOwner,
        });

        using HostInvocationOutcome failOutcome = HostInvocation.PrepareAndExecute(
            failDesc, registry, publisher, freshScope, [], HostExpressionRoute.OptInDnaHost, 1033);

        Assert.False(failOutcome.Succeeded);
        Assert.Equal(ExternalEntryState.Uncertain, failOutcome.EntryState);
        Assert.Equal(HostInvocation.VbaRuntimeError40040, failOutcome.Failure!.Number);
        Assert.NotNull(failOutcome.ExceptionInfo);
        Assert.Equal("CalcDb fixture error at 2", failOutcome.ExceptionInfo!.Description);
        Assert.Single(failOutcome.CleanupFailures);
    }

    // ---- T-EXPR-59: ancestor & queue-precedence check without sleeping on suspended ancestor ----

    [Fact]
    public void T_EXPR_59_Nested_call_checks_ancestor_and_queue_precedence_without_sleeping_on_suspended_ancestor()
    {
        var scope = new HostOperationScope
        {
            HoldsFreshViewAdmission = true,
            HoldsEditGrant = true,
        };

        using var registry = new HostFunctionRegistry();
        using var innerOwner = new DelegateInvokerOwner("P", 1, _ => HostInvokeOutcome.Success(OwnedVariant.FromInt32(1)));
        FunctionDescriptor innerDesc = registry.Register(new FunctionRegistration
        {
            CanonicalName = "NestedRead",
            ProviderIdentity = "P",
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            PolicyCapabilityIdentity = "dna.host.p.nested",
            InvokerOwner = innerOwner,
        });

        HostInvocationOutcome? nestedOutcome = null;
        using var outerOwner = new DelegateInvokerOwner("P", 1, req =>
        {
            // T-EXPR-59: another owner queues exclusive X while the ancestor holds view/edit grants,
            // before the nested shared request under its holder.
            scope.HasWaitingExclusiveLockRequest = true;
            nestedOutcome = HostInvocation.PrepareAndExecute(
                innerDesc, registry,
                new SandboxPolicyPublisher(SandboxPolicy.CreateOptInDnaHost(["dna.host.p.outer", "dna.host.p.nested"])),
                scope, [], HostExpressionRoute.OptInDnaHost, 1033,
                expressionNodeId: 2, inputOccurrence: req.Attempt.InputOccurrence, nestedCallOrdinal: 1,
                ancestorInvocation: req.Attempt,
                requiresExclusiveNestedGrant: false);
            return HostInvokeOutcome.Success(OwnedVariant.FromInt32(10));
        });
        FunctionDescriptor outerDesc = registry.Register(new FunctionRegistration
        {
            CanonicalName = "OuterOp",
            ProviderIdentity = "P",
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            PolicyCapabilityIdentity = "dna.host.p.outer",
            InvokerOwner = outerOwner,
        });

        var publisher = new SandboxPolicyPublisher(SandboxPolicy.CreateOptInDnaHost(["dna.host.p.outer", "dna.host.p.nested"]));
        using HostInvocationOutcome outerOutcome = HostInvocation.PrepareAndExecute(
            outerDesc, registry, publisher, scope, [], HostExpressionRoute.OptInDnaHost, 1033);

        Assert.True(outerOutcome.Succeeded);
        using (nestedOutcome)
        {
            Assert.NotNull(nestedOutcome);
            Assert.False(nestedOutcome!.Succeeded);
            Assert.Equal("NotModelled.IncompatibleNestedGrant", nestedOutcome.Failure!.NotModelled);
            Assert.Contains("QueuePrecedenceBlocked", nestedOutcome.Failure.Message, StringComparison.Ordinal);
            Assert.Equal(ExternalEntryState.NotEntered, nestedOutcome.EntryState);
        }
        // Suspended ancestor's grants were never opportunistically released.
        Assert.True(scope.HoldsFreshViewAdmission);
        Assert.True(scope.HoldsEditGrant);
    }

    [Theory]
    [InlineData(SandboxMode.Mode0, HostKind.AccessHost, false)]
    [InlineData(SandboxMode.Mode0, HostKind.Standalone, false)]
    [InlineData(SandboxMode.Mode0, HostKind.OptInDnaHost, false)]
    [InlineData(SandboxMode.Mode1, HostKind.AccessHost, true)]
    [InlineData(SandboxMode.Mode1, HostKind.Standalone, false)]
    [InlineData(SandboxMode.Mode1, HostKind.OptInDnaHost, false)]
    [InlineData(SandboxMode.Mode2, HostKind.AccessHost, false)]
    [InlineData(SandboxMode.Mode2, HostKind.Standalone, true)]
    [InlineData(SandboxMode.Mode2, HostKind.OptInDnaHost, true)]
    [InlineData(SandboxMode.Mode3, HostKind.AccessHost, true)]
    [InlineData(SandboxMode.Mode3, HostKind.Standalone, true)]
    [InlineData(SandboxMode.Mode3, HostKind.OptInDnaHost, true)]
    public void Sandbox_modes_0_to_3_apply_per_host_kind(SandboxMode mode, HostKind hostKind, bool expectedActive)
    {
        Assert.Equal(expectedActive, SandboxPolicy.IsSandboxActiveFor(mode, hostKind));
    }

    private sealed class ActionDisposable(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }

    [Fact]
    public void Gate4_regressions_reload_atomic_missing_marker_cleanup_revalidation_and_find_use_mapping()
    {
        // 1. ReloadProvider conflict rolls back cleanly without disposing existing provider's entries.
        using var registry = new HostFunctionRegistry();
        using var ownerA = new DelegateInvokerOwner("ProvA", 1, _ => HostInvokeOutcome.Success(OwnedVariant.FromText("ok-a")));
        using var ownerB = new DelegateInvokerOwner("ProvB", 1, _ => HostInvokeOutcome.Success(OwnedVariant.FromText("ok-b")));
        registry.Register(new FunctionRegistration
        {
            CanonicalName = "FnA",
            ProviderIdentity = "ProvA",
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            PolicyCapabilityIdentity = "dna.host.prova.fna",
            InvokerOwner = ownerA,
        });
        registry.Register(new FunctionRegistration
        {
            CanonicalName = "FnB",
            ProviderIdentity = "ProvB",
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            PolicyCapabilityIdentity = "dna.host.provb.fnb",
            InvokerOwner = ownerB,
        });

        Assert.Throws<InvalidOperationException>(() => registry.ReloadProvider("ProvA",
        [
            new FunctionRegistration
            {
                CanonicalName = "FnANew",
                ProviderIdentity = "ProvA",
                SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
                PolicyCapabilityIdentity = "dna.host.prova.fnanew",
                InvokerOwner = ownerA,
            },
            new FunctionRegistration
            {
                CanonicalName = "FnB", // conflicts with ProvB!
                ProviderIdentity = "ProvA",
                SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
                PolicyCapabilityIdentity = "dna.host.prova.fnb",
                InvokerOwner = ownerA,
            },
        ]));

        HostResolutionResult stillA = registry.Resolve("FnA", ExpressionUse.Query, HostExpressionRoute.OptInDnaHost, out HostInvokerLease? leaseA);
        using (leaseA)
        {
            Assert.Equal(HostResolutionStatus.Resolved, stillA.Status);
            Assert.Equal("ok-a", Bstrs.Chars(stillA.Descriptor!.InvokerOwner.Invoke(new HostInvokeRequest
            {
                InvocationId = 1,
                FunctionIdentity = stillA.Descriptor.FunctionIdentity,
                InvokedName = "FnA",
                MemberKind = HostMemberKind.Function,
                Route = HostExpressionRoute.OptInDnaHost,
                Lcid = 1033,
                Arguments = [],
                Attempt = new InvocationAttempt(new HostOperationScope(), 0, 0, 0, stillA.Descriptor, HostExpressionRoute.OptInDnaHost),
            }).ReturnValue!.Pointer->Pointer).ToString());
        }

        // 2. Explicit OwnedVariant.Missing() (0x80020004) classifies as MissingOptional for Optional Variant,
        //    and ExplicitError for non-optional Variant.
        CallFrameArgumentKind observedOptKind = default;
        CallFrameArgumentKind observedReqKind = default;
        using var argKindOwner = new DelegateInvokerOwner("ProvC", 1, req =>
        {
            observedOptKind = req.Arguments[0].Kind;
            observedReqKind = req.Arguments[1].Kind;
            return HostInvokeOutcome.Success(OwnedVariant.FromInt32(1));
        });
        FunctionDescriptor argKindDesc = registry.Register(new FunctionRegistration
        {
            CanonicalName = "InspectMissingVsError",
            ProviderIdentity = "ProvC",
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            ArgumentContracts =
            [
                ArgumentContract.OptionalVariant("opt", 0),
                ArgumentContract.ByValVariant("req", 1),
            ],
            PolicyCapabilityIdentity = "dna.host.provc.inspect",
            InvokerOwner = argKindOwner,
        });
        var publisher = new SandboxPolicyPublisher(SandboxPolicy.CreateOptInDnaHost(
            ["dna.host.prova.fna", "dna.host.provc.inspect"]));
        using OwnedVariant missingVar = OwnedVariant.Missing();
        using HostInvocationOutcome kindOutcome = HostInvocation.PrepareAndExecute(
            argKindDesc, registry, publisher, new HostOperationScope(),
            [HostCallInput.Value(*missingVar.Pointer), HostCallInput.Value(*missingVar.Pointer)],
            HostExpressionRoute.OptInDnaHost, 1033);
        Assert.True(kindOutcome.Succeeded);
        Assert.Equal(CallFrameArgumentKind.MissingOptional, observedOptKind);
        Assert.Equal(CallFrameArgumentKind.ExplicitError, observedReqKind);

        // 3. OptInDnaHost under Mode2 blocks Environ('TEMP') as PolicyDenied.
        var dnaHost = ExpressionHostContext.OptInDnaHost(registry, publisher);
        Assert.Null(BoundExpression.Compile("Environ('TEMP')", Schema, QueryContext, dnaHost, out ExpressionFailure? envFail, out SandboxAdmissionCause envCause));
        Assert.Equal(3085, envFail!.Number);
        Assert.Equal(SandboxAdmissionCause.PolicyDenied, envCause);

        // 4. DomainCallPlan with non-null Registry still detects unregistered Access-host builtins (Nz) as AccessHostRequired.
        bool domOk = DomainCallPlan.TryCreate(
            DomainFunction.DLookup,
            "q",
            new DomainDatabaseBinding("db://main", "ws0", 1, HostExpressionRoute.AccessHostedDao),
            "Nz(X, 0)",
            "T",
            null,
            ExpressionUse.Query,
            dnaHost,
            catalogSource: null,
            out DomainCallPlan? domPlan,
            out _,
            out _);
        using (domPlan)
        {
            Assert.True(domOk);
            Assert.True(domPlan!.Portability.IsNonPortable);
            Assert.Contains("Access.Host", domPlan.Portability.RequiredHostIdentities);
        }

        // 5. Evaluate(row, explicitInputOccurrence) with BSTR result holds and releases owned result cleanly.
        var evalScope = new HostOperationScope();
        var evalDnaHost = ExpressionHostContext.OptInDnaHost(registry, publisher, operationScope: evalScope);
        using (BoundExpression bstrExpr = BoundExpression.Compile("FnA()", Schema, QueryContext, evalDnaHost, out _)!)
        {
            Assert.True(bstrExpr.Evaluate(EmptyRow.Instance, explicitInputOccurrence: 77));
            Assert.Equal("ok-a", Bstrs.Chars(bstrExpr.Value.Pointer).ToString());
            Assert.True(bstrExpr.Evaluate(EmptyRow.Instance, explicitInputOccurrence: 78));
            Assert.Equal("ok-a", Bstrs.Chars(bstrExpr.Value.Pointer).ToString());
        }

        // 6. Deferred cleanup reentry invalidating semantic owner aborts publication & does not record accepted occurrence.
        var cleanupScope = new HostOperationScope();
        int cleanupCallCount = 0;
        using var cleanupReenterOwner = new DelegateInvokerOwner("ProvD", 1, req =>
        {
            cleanupCallCount++;
            req.Attempt.RegisterCleanup(new ActionDisposable(() => cleanupScope.NotifyCursorMovedOrRequeried()));
            return HostInvokeOutcome.Success(OwnedVariant.FromInt32(9));
        });
        FunctionDescriptor cleanupDesc = registry.Register(new FunctionRegistration
        {
            CanonicalName = "CleanupReenter",
            ProviderIdentity = "ProvD",
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            PolicyCapabilityIdentity = "dna.host.provd.cleanup",
            InvokerOwner = cleanupReenterOwner,
        });
        publisher.GrantCapability("dna.host.provd.cleanup");
        using HostInvocationOutcome cleanupOutcome = HostInvocation.PrepareAndExecute(
            cleanupDesc, registry, publisher, cleanupScope, [], HostExpressionRoute.OptInDnaHost, 1033,
            expressionNodeId: 5, inputOccurrence: 55, nestedCallOrdinal: 0, enableOccurrenceReplayProtection: true);
        Assert.False(cleanupOutcome.Succeeded);
        Assert.Equal(ContinuationValidity.SemanticOwnerInvalid, cleanupOutcome.ContinuationValidity);
        Assert.Equal(1, cleanupCallCount);

        // 7. Find use maps post-bind policy revocation to 3072.
        publisher.RevokeCapability("dna.host.provd.cleanup");
        using HostInvocationOutcome findRevoked = HostInvocation.PrepareAndExecute(
            cleanupDesc, registry, publisher, new HostOperationScope(), [], HostExpressionRoute.OptInDnaHost, 1033,
            use: ExpressionUse.Find);
        Assert.False(findRevoked.Succeeded);
        Assert.Equal(SandboxAdmissionCause.PolicyDenied, findRevoked.AdmissionCause);
        Assert.Equal(3072, findRevoked.Failure!.Number);
    }

    [Fact]
    public void Literal_domain_call_portability_tags_host_udfs_and_FindCriteria_threads_host_context()
    {
        var registry = new HostFunctionRegistry();
        var owner = new DelegateInvokerOwner("DomProv", 1, _ => HostInvokeOutcome.Success(OwnedVariant.FromBoolean(true)));
        registry.Register(new FunctionRegistration
        {
            CanonicalName = "DomUdf",
            ProviderIdentity = "DomProv",
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            PolicyCapabilityIdentity = "dna.host.domprov.domudf",
            InvokerOwner = owner,
        });
        var publisher = new SandboxPolicyPublisher(SandboxPolicy.CreateOptInDnaHost(["dna.host.domprov.domudf"]));
        var dnaHost = ExpressionHostContext.OptInDnaHost(registry, publisher);

        // 1. Literal-arg DomainCalls under OptInDnaHost record OptInDnaHostRequired when projection or criteria uses a host UDF.
        using (BoundExpression projHost = BoundExpression.Compile("DLookup('DomUdf()', 'T', 'ID = 1')", Schema, QueryContext, dnaHost, out ExpressionFailure? pf)!)
        {
            Assert.Null(pf);
            Assert.True(projHost.Portability.IsNonPortable);
            Assert.Contains(projHost.Portability.Dependencies, d => d.Kind == PortabilityKind.OptInDnaHostRequired && d.HostIdentity == "DomProv");
            Assert.Contains("DomProv", projHost.Portability.RequiredHostIdentities);
        }

        using (BoundExpression critHost = BoundExpression.Compile("DLookup('X', 'T', 'DomUdf() = True')", Schema, QueryContext, dnaHost, out ExpressionFailure? cf)!)
        {
            Assert.Null(cf);
            Assert.True(critHost.Portability.IsNonPortable);
            Assert.Contains(critHost.Portability.Dependencies, d => d.Kind == PortabilityKind.OptInDnaHostRequired && d.HostIdentity == "DomProv");
            Assert.Contains("DomProv", critHost.Portability.RequiredHostIdentities);
        }

        using (BoundExpression countStarCrit = BoundExpression.Compile("DCount('*', 'T', 'DomUdf() = True')", Schema, QueryContext, dnaHost, out ExpressionFailure? csf)!)
        {
            Assert.Null(csf);
            Assert.True(countStarCrit.Portability.IsNonPortable);
            Assert.Contains(countStarCrit.Portability.Dependencies, d => d.Kind == PortabilityKind.OptInDnaHostRequired && d.HostIdentity == "DomProv");
            Assert.Contains("DomProv", countStarCrit.Portability.RequiredHostIdentities);
        }

        // 2. Literal-arg DomainCall with Access-host builtin inside OptInDnaHost tags AccessHostRequired.
        using (BoundExpression accessBuiltin = BoundExpression.Compile("DLookup('Nz(X, 0)', 'T', 'ID = 1')", Schema, QueryContext, dnaHost, out ExpressionFailure? af)!)
        {
            Assert.Null(af);
            Assert.True(accessBuiltin.Portability.IsNonPortable);
            Assert.Contains(accessBuiltin.Portability.Dependencies, d => d.Kind == PortabilityKind.AccessHostRequired && d.HostIdentity == "Access.Host");
            Assert.Contains("Access.Host", accessBuiltin.Portability.RequiredHostIdentities);
        }

        // 3. Literal-arg DomainCall with only portable expressions remains Portable under OptInDnaHost.
        using (BoundExpression portableDom = BoundExpression.Compile("DLookup('X', 'T', 'ID = 1')", Schema, QueryContext, dnaHost, out ExpressionFailure? okf)!)
        {
            Assert.Null(okf);
            Assert.False(portableDom.Portability.IsNonPortable);
            Assert.Empty(portableDom.Portability.Dependencies);
        }

        // 4. FindCriteria.Bind without hostContext fails 3072 "Unknown function name" (r-q129 func-availability-contexts),
        // while FindCriteria.Bind with hostContext binds and matches.
        Assert.Null(FindCriteria.Bind("DomUdf() = True", Schema, FindContext, out ExpressionFailure? withoutFail));
        Assert.NotNull(withoutFail);
        Assert.False(withoutFail!.IsNotModelled);
        Assert.Equal(3072, withoutFail.Number);
        Assert.Equal(ExpressionMessages.UnknownFunction, withoutFail.Message);

        using FindCriteria? withHost = FindCriteria.Bind("DomUdf() = True", Schema, FindContext, out ExpressionFailure? withFail, dnaHost);
        Assert.Null(withFail);
        Assert.NotNull(withHost);
        Assert.Equal(RowTest.Match, withHost.Test(new EmptyCursor()));
    }

    private sealed class EmptyCursor : IRecordCursor
    {
        public TableDefinition Table => throw new NotSupportedException();
        public bool Bof => false;
        public bool Eof => false;
        public bool NoMatch => false;
        public long RecordCount => 1;
        public MoveOutcome MoveFirst() => MoveOutcome.Moved;
        public MoveOutcome MoveLast() => MoveOutcome.Moved;
        public MoveOutcome MoveNext() => MoveOutcome.Moved;
        public MoveOutcome MovePrevious() => MoveOutcome.Moved;
        public MoveOutcome Move(long rows) => MoveOutcome.Moved;
        public byte[]? GetBookmark(out CursorFailure? failure) { failure = null; return null; }
        public CursorFailure? SetBookmark(ReadOnlySpan<byte> bookmark) => null;
        public FieldResult Read(ColumnDescriptor column) => default;
        public TextFieldRead ReadText(ColumnDescriptor column) => default;
        public void Dispose() { }
    }

    [Fact]
    public void Switch_and_Choose_preserve_HostCall_OwnedVariant_BSTR_and_SAFEARRAY_without_use_after_free()
    {
        using var registry = new HostFunctionRegistry();
        using var strOwner = new DelegateInvokerOwner("TestHost", 1, _ => HostInvokeOutcome.Success(OwnedVariant.FromText("hello_from_host")));
        using var arrOwner = new DelegateInvokerOwner("TestHost", 1, _ =>
            HostInvokeOutcome.Success(new ByteSafeArrayProjection(false, 0, [11, 22, 33]).ToOwnedVariant()));
        registry.Register(new FunctionRegistration
        {
            CanonicalName = "HostStr",
            ProviderIdentity = "TestHost",
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            PolicyCapabilityIdentity = "dna.host.testhost.hoststr",
            InvokerOwner = strOwner,
        });
        registry.Register(new FunctionRegistration
        {
            CanonicalName = "HostBytes",
            ProviderIdentity = "TestHost",
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            PolicyCapabilityIdentity = "dna.host.testhost.hostbytes",
            InvokerOwner = arrOwner,
        });

        var publisher = new SandboxPolicyPublisher(SandboxPolicy.CreateOptInDnaHost(["dna.host.testhost.*"]));
        var host = ExpressionHostContext.OptInDnaHost(registry, publisher);

        using (BoundExpression chooseBstr = BoundExpression.Compile("Choose(1, HostStr(), 'other') & '!'", Schema, QueryContext, host, out ExpressionFailure? f1)!)
        {
            Assert.Null(f1);
            Assert.True(chooseBstr.Evaluate(EmptyRow.Instance), chooseBstr.LastFailure?.ToString());
            Assert.Equal("hello_from_host!", Bstrs.Chars(chooseBstr.Value.Pointer).ToString());
        }

        using (BoundExpression switchBstr = BoundExpression.Compile("Switch(False, 'a', True, HostStr(), True, 'c') & '!'", Schema, QueryContext, host, out ExpressionFailure? f2)!)
        {
            Assert.Null(f2);
            Assert.True(switchBstr.Evaluate(EmptyRow.Instance), switchBstr.LastFailure?.ToString());
            Assert.Equal("hello_from_host!", Bstrs.Chars(switchBstr.Value.Pointer).ToString());
        }

        using (BoundExpression chooseArr = BoundExpression.Compile("Choose(1, HostBytes(), Null)", Schema, QueryContext, host, out ExpressionFailure? f3)!)
        {
            Assert.Null(f3);
            Assert.True(chooseArr.Evaluate(EmptyRow.Instance), chooseArr.LastFailure?.ToString());
            Assert.Equal((ushort)(VarType.Array | VarType.UI1), chooseArr.Value.Vt);
            Assert.Equal([(0, 3)], SafeArrays.Shape(chooseArr.Value.Pointer));
            Assert.Equal(11, *(byte*)SafeArrays.ElementPointer(chooseArr.Value.Pointer, 0));
            Assert.Equal(22, *(byte*)SafeArrays.ElementPointer(chooseArr.Value.Pointer, 1));
            Assert.Equal(33, *(byte*)SafeArrays.ElementPointer(chooseArr.Value.Pointer, 2));
        }

        using (BoundExpression switchArr = BoundExpression.Compile("Switch(False, Null, True, HostBytes())", Schema, QueryContext, host, out ExpressionFailure? f4)!)
        {
            Assert.Null(f4);
            Assert.True(switchArr.Evaluate(EmptyRow.Instance), switchArr.LastFailure?.ToString());
            Assert.Equal((ushort)(VarType.Array | VarType.UI1), switchArr.Value.Vt);
            Assert.Equal([(0, 3)], SafeArrays.Shape(switchArr.Value.Pointer));
            Assert.Equal(11, *(byte*)SafeArrays.ElementPointer(switchArr.Value.Pointer, 0));
            Assert.Equal(22, *(byte*)SafeArrays.ElementPointer(switchArr.Value.Pointer, 1));
            Assert.Equal(33, *(byte*)SafeArrays.ElementPointer(switchArr.Value.Pointer, 2));
        }
    }

    [Fact]
    public void SandboxPolicy_revocation_is_monotone_and_wildcard_blocks_override_allows()
    {
        // 1. Revoking the last allowed capability must never widen empty-allowlist domain access.
        var pub = new SandboxPolicyPublisher(new SandboxPolicy(
            SandboxMode.Mode2,
            "t",
            1,
            HostKind.Standalone,
            allowedCapabilities: ["domain.dlookup"]));
        Assert.Equal(
            SandboxAdmissionCause.Allowed,
            pub.Current.EvaluateCapability("domain.dlookup", FunctionSemanticFamily.Database, HostExpressionRoute.StandaloneDao));
        Assert.Equal(
            SandboxAdmissionCause.PolicyDenied,
            pub.Current.EvaluateCapability("domain.dsum", FunctionSemanticFamily.Database, HostExpressionRoute.StandaloneDao));

        pub.RevokeCapability("domain.dlookup");
        Assert.Equal(
            SandboxAdmissionCause.PolicyDenied,
            pub.Current.EvaluateCapability("domain.dlookup", FunctionSemanticFamily.Database, HostExpressionRoute.StandaloneDao));
        Assert.Equal(
            SandboxAdmissionCause.PolicyDenied,
            pub.Current.EvaluateCapability("domain.dsum", FunctionSemanticFamily.Database, HostExpressionRoute.StandaloneDao));

        // 2. Null/empty allowlist denies domain functions unless "domain.*" is explicitly granted.
        var emptyAllowed = new SandboxPolicy(SandboxMode.Mode2, "empty", 1, HostKind.Standalone);
        Assert.Equal(
            SandboxAdmissionCause.PolicyDenied,
            emptyAllowed.EvaluateCapability("domain.dlookup", FunctionSemanticFamily.Database, HostExpressionRoute.StandaloneDao));

        // 3. Explicit wildcard blocks take precedence over wildcard/exact allows across all families.
        var blockedDomain = new SandboxPolicy(
            SandboxMode.Mode2,
            "blk-dom",
            1,
            HostKind.Standalone,
            allowedCapabilities: ["domain.*", "domain.dlookup"],
            blockedCapabilities: ["domain.*"]);
        Assert.Equal(
            SandboxAdmissionCause.PolicyDenied,
            blockedDomain.EvaluateCapability("domain.dlookup", FunctionSemanticFamily.Database, HostExpressionRoute.StandaloneDao));

        var blockedAccess = new SandboxPolicy(
            SandboxMode.Mode3,
            "blk-acc",
            1,
            HostKind.AccessHost,
            allowedCapabilities: ["access.host.*"],
            blockedCapabilities: ["access.host.*"],
            allowAccessHostFunctions: true);
        Assert.Equal(
            SandboxAdmissionCause.PolicyDenied,
            blockedAccess.EvaluateCapability("access.host.nz", FunctionSemanticFamily.AccessHost, HostExpressionRoute.AccessApplicationEval));

        var blockedDna = new SandboxPolicy(
            SandboxMode.Mode2,
            "blk-dna",
            1,
            HostKind.OptInDnaHost,
            allowedCapabilities: ["dna.host.*"],
            blockedCapabilities: ["dna.host.prov.*"],
            allowOptInDnaHostFunctions: true);
        Assert.Equal(
            SandboxAdmissionCause.PolicyDenied,
            blockedDna.EvaluateCapability("dna.host.prov.fn", FunctionSemanticFamily.OptInDnaHost, HostExpressionRoute.OptInDnaHost));
        Assert.Equal(
            SandboxAdmissionCause.Allowed,
            blockedDna.EvaluateCapability("dna.host.other.fn", FunctionSemanticFamily.OptInDnaHost, HostExpressionRoute.OptInDnaHost));

        var blockedBuiltin = new SandboxPolicy(
            SandboxMode.Mode2,
            "blk-builtin",
            1,
            HostKind.Standalone,
            allowedCapabilities: ["builtin.scalar"],
            blockedCapabilities: ["builtin.*"]);
        Assert.Equal(
            SandboxAdmissionCause.PolicyDenied,
            blockedBuiltin.EvaluateCapability("builtin.scalar", FunctionSemanticFamily.Builtin, HostExpressionRoute.StandaloneDao));
    }
}
