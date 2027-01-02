using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Expressions;
using CalcDb.Expressions.Host;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Com.Tests;

/// <summary>
/// Managed acceptance tests for <c>W-06/host-extension</c> (<c>I-HOST-1</c>, II-10 §§24–26,
/// <c>T-EXPR-53</c>, <c>T-EXPR-54</c>, <c>T-EXPR-58</c>, <c>T-EXPR-60</c>, <c>T-EXPR-66</c>):
/// builds a real in-process COM <c>IDispatch</c> + <c>ITypeInfo</c> UDF host object via <c>ComObject</c> and
/// <c>CreateTypeLib2</c>/<c>LoadTypeLibEx</c>, imports its signatures with <see cref="ComDispatchTypeInfoImporter"/>,
/// registers them in <see cref="HostFunctionRegistry"/>, and executes expressions and direct <see cref="HostInvocation"/>
/// calls through genuine <c>IDispatch::Invoke</c>.
/// </summary>
public sealed unsafe partial class ComHostExtensionTests
{
    private static readonly ExpressionContext QueryContext = new(
        1033,
        TextCompareMode.Database,
        DatabaseCollation.For(new TextSortOrder(0x0409, 0, 0)),
        ExpressionUse.Query);

    private static readonly EmptySchema Schema = new();

    private sealed class EmptySchema : ExpressionSchema
    {
        public override ColumnBinding? Resolve(string name, out ExpressionFailure? failure)
        {
            failure = null;
            return null;
        }
    }

    private sealed class EmptyRow : IExpressionRow
    {
        public static EmptyRow Instance { get; } = new();
        public IRecordCursor? Source(int source) => null;
        public NativeVariant Slot(int slot) => default;
    }

    private sealed class ThrowingDisposable : IDisposable
    {
        public void Dispose() => throw new InvalidOperationException("Simulated COM host cleanup fault.");
    }

    [Fact]
    public void I_HOST_1_T_EXPR_53_imports_ITypeInfo_and_evaluates_positional_optional_coercion_and_reverse_puArgErr()
    {
        using var tlb = TestUdfTypeLib.Create();
        var hostCom = new TestComUdfHost(tlb.TypeInfo);
        nint dispatch = 0;
        Assert.Equal(HResults.S_OK, hostCom.Publish(ComIids.IDispatch, &dispatch));
        try
        {
            using var registry = new HostFunctionRegistry();
            IReadOnlyList<FunctionDescriptor> registered = ComDispatchTypeInfoImporter.ImportAndRegister(
                registry,
                dispatch,
                new ComDispatchImportOptions
                {
                    ProviderIdentity = "ComUdf.Host",
                    SemanticFamily = FunctionSemanticFamily.AccessHost,
                    ModuleQualifier = "ComUdf",
                    QualificationPolicy = NameQualificationPolicy.UnqualifiedOnly,
                });

            // Verify ITypeInfo import metadata: methods + property getter imported, IDispatch base skipped.
            FunctionDescriptor optDesc = Assert.Single(registered, d => d.CanonicalName == "CalcDbOpt");
            Assert.Equal(2, optDesc.ArgumentContracts.Count);
            Assert.True(optDesc.ArgumentContracts[0].IsOptional);
            Assert.Equal(OptionalDefaultKind.MissingMarker, optDesc.ArgumentContracts[0].DefaultKind);
            Assert.True(optDesc.ArgumentContracts[1].IsOptional);
            Assert.Equal(OptionalDefaultKind.TypedDefault, optDesc.ArgumentContracts[1].DefaultKind);
            Assert.Equal(7, optDesc.ArgumentContracts[1].DefaultValue);
            Assert.Equal(ArgumentDirection.ByVal, optDesc.ArgumentContracts[1].Direction);

            var optMeta = Assert.IsType<ComDispatchMemberMetadata>(optDesc.RetainedTypeMetadata);
            Assert.Equal(2, optMeta.DispId);
            Assert.Equal(InvokeKind.Method, optMeta.InvokeKind);

            FunctionDescriptor pairDesc = Assert.Single(registered, d => d.CanonicalName == "MutatePair");
            Assert.Equal(ArgumentDirection.ByRef, pairDesc.ArgumentContracts[0].Direction);
            Assert.Equal(ArgumentDirection.ByRef, pairDesc.ArgumentContracts[1].Direction);

            FunctionDescriptor propDesc = Assert.Single(registered, d => d.CanonicalName == "HostTag");
            Assert.Equal(HostMemberKind.PropertyGet, propDesc.MemberKind);

            // Evaluate via ExpressionProgram.Compile + ExpressionEvaluator.Evaluate through genuine IDispatch::Invoke.
            var exprHost = ExpressionHostContext.AccessApplicationEval(registry);

            static void EvalWithHost(
                ExpressionProgram? program,
                Action<ExpressionEvaluator> assertBody)
            {
                Assert.NotNull(program);
                try
                {
                    using ExpressionEvaluator eval = program!.CreateEvaluator();
                    assertBody(eval);
                }
                finally
                {
                    _ = program!.ReleaseHostFunctions();
                }
            }

            {
                ExpressionProgram? echo = ExpressionProgram.Compile("CalcDbEcho(42)", Schema, QueryContext, exprHost, out ExpressionFailure? echoFail);
                Assert.Null(echoFail);
                EvalWithHost(echo, eval =>
                {
                    Assert.True(eval.Evaluate(EmptyRow.Instance));
                    Assert.Equal(VarType.I4, (VarType)eval.Value.Vt);
                    Assert.Equal(42, (int)eval.Value.Int64);
                });
            }

            // Optional omission preserves VT_ERROR DISP_E_PARAMNOTFOUND (0x80020004) and typed default 7.
            EvalWithHost(ExpressionProgram.Compile("CalcDbOpt()", Schema, QueryContext, exprHost, out _), opt0 =>
            {
                Assert.True(opt0.Evaluate(EmptyRow.Instance));
                Assert.Equal("True|Error|7", Marshal.PtrToStringBSTR(opt0.Value.Pointer));
            });

            EvalWithHost(ExpressionProgram.Compile("CalcDbOpt(Null)", Schema, QueryContext, exprHost, out _), optNull =>
            {
                Assert.True(optNull.Evaluate(EmptyRow.Instance));
                Assert.Equal("False|Null|7", Marshal.PtrToStringBSTR(optNull.Value.Pointer));
            });

            // Automation coercion ("2" -> 4.0) and failure ("abc" -> 13 in AccessApplicationEval).
            EvalWithHost(ExpressionProgram.Compile("CalcDbDouble('2')", Schema, QueryContext, exprHost, out _), dblOk =>
            {
                Assert.True(dblOk.Evaluate(EmptyRow.Instance));
                Assert.Equal(4.0, dblOk.Value.Double);
            });

            EvalWithHost(ExpressionProgram.Compile("CalcDbDouble('abc')", Schema, QueryContext, exprHost, out _), dblBad =>
            {
                Assert.False(dblBad.Evaluate(EmptyRow.Instance));
                Assert.Equal(13, dblBad.LastFailure!.Number);
            });

            // VT_BOOL True normalizes to VT_I2 -1 in expressions.
            EvalWithHost(ExpressionProgram.Compile("CalcDbEnvOk()", Schema, QueryContext, exprHost, out _), boolExpr =>
            {
                Assert.True(boolExpr.Evaluate(EmptyRow.Instance));
                Assert.Equal(VarType.I2, (VarType)boolExpr.Value.Vt);
                Assert.Equal(-1, unchecked((short)boolExpr.Value.Int64));
            });

            // PropertyGet imported from ITypeInfo resolves and evaluates.
            EvalWithHost(ExpressionProgram.Compile("HostTag", Schema, QueryContext, exprHost, out _), propExpr =>
            {
                Assert.True(propExpr.Evaluate(EmptyRow.Instance));
                Assert.Equal("com-host-v1", Marshal.PtrToStringBSTR(propExpr.Value.Pointer));
            });

            // Reverse DISPPARAMS puArgErr mapping back to logical source argument index (T-EXPR-53).
            // CalcDbCheckArgs(a, b, c) fails on whichever argument is negative, reporting rgvarg index (2 - logicalIdx).
            FunctionDescriptor checkDesc = Assert.Single(registered, d => d.CanonicalName == "CalcDbCheckArgs");
            var scope = new HostOperationScope();
            for (int failingLogical = 0; failingLogical < 3; failingLogical++)
            {
                int v0 = failingLogical == 0 ? -1 : 10;
                int v1 = failingLogical == 1 ? -1 : 20;
                int v2 = failingLogical == 2 ? -1 : 30;
                using HostInvocationOutcome failOutcome = HostInvocation.PrepareAndExecute(
                    checkDesc,
                    registry,
                    exprHost.PolicyPublisher,
                    scope,
                    [
                        HostCallInput.Value(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = v0 }, expressionNodeId: 100),
                        HostCallInput.Value(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = v1 }, expressionNodeId: 101),
                        HostCallInput.Value(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = v2 }, expressionNodeId: 102),
                    ],
                    HostExpressionRoute.AccessApplicationEval,
                    1033);

                Assert.False(failOutcome.Succeeded);
                Assert.Equal(failingLogical, failOutcome.MappedLogicalErrorArgumentIndex);
                Assert.NotNull(failOutcome.MappedErrorArgument);
                Assert.Equal(2 - failingLogical, failOutcome.MappedErrorArgument!.Value.DispparamsIndex);
                Assert.Equal(100 + failingLogical, failOutcome.MappedErrorArgument.Value.ExpressionNodeId);
            }
        }
        finally
        {
            Assert.Equal(0u, ReleaseCom(dispatch));
        }
    }

    [Fact]
    public void I_HOST_1_T_EXPR_54_supports_ByRef_temporaries_shared_aliases_indirect_return_and_PropertyPut()
    {
        using var tlb = TestUdfTypeLib.Create();
        var hostCom = new TestComUdfHost(tlb.TypeInfo);
        nint dispatch = 0;
        Assert.Equal(HResults.S_OK, hostCom.Publish(ComIids.IDispatch, &dispatch));
        try
        {
            using var registry = new HostFunctionRegistry();
            IReadOnlyList<FunctionDescriptor> registered = ComDispatchTypeInfoImporter.ImportAndRegister(
                registry,
                dispatch,
                new ComDispatchImportOptions
                {
                    ProviderIdentity = "ComUdf.Host",
                    SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
                    IncludePropertyPutters = true,
                });

            FunctionDescriptor pairDesc = Assert.Single(registered, d => d.CanonicalName == "MutatePair");
            FunctionDescriptor putDesc = Assert.Single(registered, d => d.CanonicalName == "HostSetting");

            var publisher = new SandboxPolicyPublisher(SandboxPolicy.CreateOptInDnaHost(
                ["dna.host.comudf.host.mutatepair", "dna.host.comudf.host.hostsetting"]));
            var scope = new HostOperationScope();

            // 1. Two references to the SAME shared ByRefAliasCell: COM callee mutates arg0 (+10), arg1 immediately
            // observes 15 inside IDispatch::Invoke, and MutatePair returns VT_BYREF|VT_BSTR snapshotted cleanly!
            using var sharedVar = new ByRefAliasCell(1, "v", VarType.I4, OwnedVariant.FromInt32(5));
            using HostInvocationOutcome aliasOutcome = HostInvocation.PrepareAndExecute(
                pairDesc,
                registry,
                publisher,
                scope,
                [HostCallInput.Alias(sharedVar, 1), HostCallInput.Alias(sharedVar, 2)],
                HostExpressionRoute.OptInDnaHost,
                1033);

            Assert.True(aliasOutcome.Succeeded);
            Assert.Equal(VarType.Bstr, aliasOutcome.Value!.Type);
            string aliasText = Marshal.PtrToStringBSTR(aliasOutcome.Value.Pointer->Pointer);
            Assert.Equal("5->15", aliasText);
            Assert.Equal(15, sharedVar.CurrentValue.AsInt32());
            Assert.Equal(1, sharedVar.WriteCount);

            // Overwrite the host's internal indirect BSTR buffer to prove aliasOutcome snapshotted its own BSTR copy.
            hostCom.OverwriteIndirectReturn("mutated-after-return");
            Assert.Equal("5->15", Marshal.PtrToStringBSTR(aliasOutcome.Value.Pointer->Pointer));

            // 2. Two independent scalar temporaries: arg1 does not see arg0 mutation ("5->5"), caller values stay 5.
            using OwnedVariant temp0 = OwnedVariant.FromInt32(5);
            using OwnedVariant temp1 = OwnedVariant.FromInt32(5);
            using HostInvocationOutcome tempOutcome = HostInvocation.PrepareAndExecute(
                pairDesc,
                registry,
                publisher,
                scope,
                [HostCallInput.Value(*temp0.Pointer, 1), HostCallInput.Value(*temp1.Pointer, 2)],
                HostExpressionRoute.OptInDnaHost,
                1033);

            Assert.True(tempOutcome.Succeeded);
            Assert.Equal("5->5", Marshal.PtrToStringBSTR(tempOutcome.Value!.Pointer->Pointer));
            Assert.Equal(5, temp0.AsInt32());
            Assert.Equal(5, temp1.AsInt32());

            // 3. PropertyPut sends DISPID_PROPERTYPUT (-3) in DISPPARAMS.rgdispidNamedArgs.
            using HostInvocationOutcome putOutcome = HostInvocation.PrepareAndExecute(
                putDesc,
                registry,
                publisher,
                scope,
                [HostCallInput.Value(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 99 })],
                HostExpressionRoute.OptInDnaHost,
                1033);

            Assert.True(putOutcome.Succeeded);
            Assert.Equal(99, hostCom.LastHostSetting);

            // 4. Read/write COM property disambiguation: PropertyGet keeps exact name, PropertyPut gets _Put suffix.
            FunctionDescriptor counterGetDesc = Assert.Single(registered, d => d.CanonicalName == "HostCounter");
            FunctionDescriptor counterPutDesc = Assert.Single(registered, d => d.CanonicalName == "HostCounter_Put");
            Assert.Equal(HostMemberKind.PropertyGet, counterGetDesc.MemberKind);
            Assert.Equal(HostMemberKind.Function, counterPutDesc.MemberKind);
            var counterPutPublisher = new SandboxPolicyPublisher(SandboxPolicy.CreateOptInDnaHost(
                ["dna.host.comudf.host.hostcounter", "dna.host.comudf.host.hostcounter_put"]));

            using (HostInvocationOutcome setCounter = HostInvocation.PrepareAndExecute(
                counterPutDesc,
                registry,
                counterPutPublisher,
                scope,
                [HostCallInput.Value(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 321 })],
                HostExpressionRoute.OptInDnaHost,
                1033))
            {
                Assert.True(setCounter.Succeeded);
            }

            using (HostInvocationOutcome getCounter = HostInvocation.PrepareAndExecute(
                counterGetDesc,
                registry,
                counterPutPublisher,
                scope,
                [],
                HostExpressionRoute.OptInDnaHost,
                1033))
            {
                Assert.True(getCounter.Succeeded);
                Assert.Equal(321, getCounter.Value!.AsInt32());
            }

            // 5. Re-importing without replaceExisting validates conflicts atomically without partial mutation.
            nint capturedDispatch = dispatch;
            using var secondRegistry = new HostFunctionRegistry();
            _ = ComDispatchTypeInfoImporter.ImportAndRegister(
                secondRegistry,
                capturedDispatch,
                new ComDispatchImportOptions
                {
                    ProviderIdentity = "ComUdf.First",
                    IncludeMethods = false,
                    IncludePropertyGetters = true,
                    IncludePropertyPutters = false,
                });
            int beforeCount = secondRegistry.GetRegisteredDescriptors().Count;
            Assert.Throws<InvalidOperationException>(() => ComDispatchTypeInfoImporter.ImportAndRegister(
                secondRegistry,
                capturedDispatch,
                new ComDispatchImportOptions
                {
                    ProviderIdentity = "ComUdf.Duplicate",
                    IncludeMethods = true,
                    IncludePropertyGetters = true,
                    IncludePropertyPutters = false,
                },
                replaceExisting: false));
            Assert.Equal(beforeCount, secondRegistry.GetRegisteredDescriptors().Count);

            // 6. Concurrent Retain() vs Dispose() never calls AddRef/Release after COM release.
            for (int iter = 0; iter < 50; iter++)
            {
                var owner = new ComDispatchInvokerOwner(capturedDispatch, pairDesc.RetainedTypeMetadata as ComDispatchMemberMetadata ?? new ComDispatchMemberMetadata(5, InvokeKind.Method, "MutatePair", Guid.Empty, 0, false, VarType.Variant, ["a", "b"]), "ComUdf.Race");
                using var barrier = new ManualResetEventSlim(false);
                var retainThread = new Thread(() =>
                {
                    barrier.Wait();
                    try
                    {
                        using IHostInvokerOwner child = owner.Retain();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                });
                var disposeThread = new Thread(() =>
                {
                    barrier.Wait();
                    owner.Dispose();
                });
                retainThread.Start();
                disposeThread.Start();
                barrier.Set();
                retainThread.Join();
                disposeThread.Join();
            }
        }
        finally
        {
            Assert.Equal(0u, ReleaseCom(dispatch));
        }
    }

    [Fact]
    public void I_HOST_1_T_EXPR_60_preserves_EXCEPINFO_deferred_fill_and_IErrorInfo_across_cleanup()
    {
        using var tlb = TestUdfTypeLib.Create();
        var hostCom = new TestComUdfHost(tlb.TypeInfo);
        nint dispatch = 0;
        Assert.Equal(HResults.S_OK, hostCom.Publish(ComIids.IDispatch, &dispatch));
        try
        {
            using var registry = new HostFunctionRegistry();
            IReadOnlyList<FunctionDescriptor> registered = ComDispatchTypeInfoImporter.ImportAndRegister(
                registry,
                dispatch,
                new ComDispatchImportOptions
                {
                    ProviderIdentity = "ComUdf.Host",
                    SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
                });

            FunctionDescriptor failDesc = Assert.Single(registered, d => d.CanonicalName == "FailDeferred");
            var publisher = new SandboxPolicyPublisher(SandboxPolicy.CreateOptInDnaHost(["dna.host.comudf.host.faildeferred"]));
            var scope = new HostOperationScope();

            // Mode 1: pfnDeferredFillIn succeeds + IErrorInfo present + throwing cleanup registered on attempt.
            using HostInvocationOutcome outcome = HostInvocation.PrepareAndExecute(
                failDesc,
                registry,
                publisher,
                scope,
                [HostCallInput.Value(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 })],
                HostExpressionRoute.OptInDnaHost,
                1033,
                beforeInvokeHook: attempt =>
                {
                    attempt.RegisterCleanup(new ThrowingDisposable());
                    return true;
                });

            Assert.False(outcome.Succeeded);
            Assert.Equal(ExternalEntryState.Entered, outcome.EntryState);
            Assert.Equal(HostInvocation.VbaRuntimeError40040, outcome.Failure!.Number);
            Assert.NotNull(outcome.ExceptionInfo);
            Assert.True(outcome.ExceptionInfo!.HasDeferredFill);
            Assert.Null(outcome.ExceptionInfo.DeferredFillFailure);
            Assert.Equal(unchecked((int)0x800A9C68), outcome.ExceptionInfo.Scode);
            Assert.Equal("ComUdfHost", outcome.ExceptionInfo.Source);
            Assert.Equal("Deferred COM UDF failure", outcome.ExceptionInfo.Description);
            Assert.Equal("Immediate IErrorInfo detail", outcome.ExceptionInfo.IErrorInfoDescription);
            Assert.Single(outcome.CleanupFailures);
            Assert.Contains("Simulated COM host cleanup fault.", outcome.CleanupFailures[0], StringComparison.Ordinal);

            // Mode 2: pfnDeferredFillIn fails (E_FAIL) -> DeferredFillFailure recorded, IErrorInfo still preserved.
            using HostInvocationOutcome fillFailOutcome = HostInvocation.PrepareAndExecute(
                failDesc,
                registry,
                publisher,
                scope,
                [HostCallInput.Value(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 2 })],
                HostExpressionRoute.OptInDnaHost,
                1033);

            Assert.False(fillFailOutcome.Succeeded);
            Assert.NotNull(fillFailOutcome.ExceptionInfo);
            Assert.True(fillFailOutcome.ExceptionInfo!.HasDeferredFill);
            Assert.Equal("0x80004005", fillFailOutcome.ExceptionInfo.DeferredFillFailure);
            Assert.Equal("Immediate IErrorInfo detail", fillFailOutcome.ExceptionInfo.IErrorInfoDescription);
        }
        finally
        {
            Assert.Equal(0u, ReleaseCom(dispatch));
        }
    }

    [Fact]
    public void I_HOST_1_T_EXPR_58_T_EXPR_66_handles_reentry_latch_guard_and_cross_apartment_COM_delivery()
    {
        using var tlb = TestUdfTypeLib.Create();
        var scope = new HostOperationScope();
        var hostCom = new TestComUdfHost(tlb.TypeInfo, onReentrantCall: () =>
        {
            scope.NotifyCursorMovedOrRequeried();
            CloseDisposition disp = scope.RequestClose();
            Assert.Equal(CloseDisposition.Deferred, disp);
        });

        nint dispatch = 0;
        Assert.Equal(HResults.S_OK, hostCom.Publish(ComIids.IDispatch, &dispatch));
        try
        {
            using var registry = new HostFunctionRegistry();
            IReadOnlyList<FunctionDescriptor> registered = ComDispatchTypeInfoImporter.ImportAndRegister(
                registry,
                dispatch,
                new ComDispatchImportOptions
                {
                    ProviderIdentity = "ComUdf.Host",
                    SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
                });

            FunctionDescriptor reenterDesc = Assert.Single(registered, d => d.CanonicalName == "ReentrantCallback");
            var publisher = new SandboxPolicyPublisher(SandboxPolicy.CreateOptInDnaHost(
                ["dna.host.comudf.host.reentrantcallback", "dna.host.comudf.host.calcdbecho"]));

            // 1. Reentry invalidates semantic continuation & triggers Deferred Close without replaying effect (T-EXPR-58).
            using OwnedVariant payload = OwnedVariant.FromText("owned-input");
            using HostInvocationOutcome reenterOutcome = HostInvocation.PrepareAndExecute(
                reenterDesc,
                registry,
                publisher,
                scope,
                [HostCallInput.Value(*payload.Pointer)],
                HostExpressionRoute.OptInDnaHost,
                1033);

            Assert.False(reenterOutcome.Succeeded);
            Assert.Equal(ExternalEntryState.Entered, reenterOutcome.EntryState);
            Assert.Equal(ContinuationValidity.SemanticOwnerInvalid, reenterOutcome.ContinuationValidity);
            Assert.Equal(1, hostCom.ReentrantCallCount);
            Assert.True(scope.IsClosed);

            // 2. Holding an internal latch refuses foreign entry before AddRef/Invoke (II-10 §25).
            var cleanScope = new HostOperationScope();
            using (cleanScope.EnterInternalLatchForTest())
            {
                Assert.Throws<InvalidOperationException>(() =>
                    HostInvocation.PrepareAndExecute(
                        reenterDesc,
                        registry,
                        publisher,
                        cleanScope,
                        [HostCallInput.Value(*payload.Pointer)],
                        HostExpressionRoute.OptInDnaHost,
                        1033));
            }
        }
        finally
        {
            Assert.Equal(0u, ReleaseCom(dispatch));
        }

        // 3. Cross-apartment STA -> MTA COM delivery (T-EXPR-66): object created on owner STA, marshaled via stream
        // to MTA worker thread, imported & invoked via BoundExpression while owner STA pumps messages.
        nint stream = 0;
        int staThreadId = 0;
        int observedInvokeThreadId = 0;
        var staReady = new ManualResetEventSlim(false);
        var mtaDone = new ManualResetEventSlim(false);
        Exception? staError = null;

        var staThread = new Thread(() =>
        {
            try
            {
                staThreadId = Environment.CurrentManagedThreadId;
                var staHost = new TestComUdfHost(tlb.TypeInfo, onInvokeThread: tid => observedInvokeThreadId = tid);
                nint staDispatch = 0;
                Assert.Equal(HResults.S_OK, staHost.Publish(ComIids.IDispatch, &staDispatch));
                Assert.Equal(HResults.S_OK, CoMarshalInterThreadInterfaceInStream(ComIids.IDispatch, staDispatch, out stream));
                _ = ReleaseCom(staDispatch); // stream holds the reference now
                staReady.Set();

                // Pump messages until MTA finishes and releases the marshaled proxy.
                PumpMessagesUntil(() => mtaDone.IsSet, TimeSpan.FromSeconds(15));
            }
            catch (Exception ex)
            {
                staError = ex;
                staReady.Set();
            }
        });
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();

        staReady.Wait();
        Assert.Null(staError);

        Exception? mtaError = null;
        var mtaThread = new Thread(() =>
        {
            try
            {
                Assert.Equal(HResults.S_OK, CoGetInterfaceAndReleaseStream(stream, ComIids.IDispatch, out nint mtaProxy));
                try
                {
                    using var mtaRegistry = new HostFunctionRegistry();
                    ComDispatchTypeInfoImporter.ImportAndRegister(
                        mtaRegistry,
                        mtaProxy,
                        new ComDispatchImportOptions
                        {
                            ProviderIdentity = "ComUdf.StaHost",
                            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
                        });

                    var pub = new SandboxPolicyPublisher(SandboxPolicy.CreateOptInDnaHost(["dna.host.comudf.stahost.calcdbecho"]));
                    var exprHost = ExpressionHostContext.OptInDnaHost(mtaRegistry, pub);
                    ExpressionProgram prog = ExpressionProgram.Compile("CalcDbEcho(123)", Schema, QueryContext, exprHost, out ExpressionFailure? fail)!;
                    Assert.Null(fail);
                    try
                    {
                        using ExpressionEvaluator expr = prog.CreateEvaluator();
                        Assert.True(expr.Evaluate(EmptyRow.Instance));
                        Assert.Equal(123, (int)expr.Value.Int64);
                    }
                    finally
                    {
                        _ = prog.ReleaseHostFunctions();
                    }
                }
                finally
                {
                    _ = ReleaseCom(mtaProxy);
                }
            }
            catch (Exception ex)
            {
                mtaError = ex;
            }
            finally
            {
                mtaDone.Set();
            }
        });
        mtaThread.SetApartmentState(ApartmentState.MTA);
        mtaThread.Start();
        mtaThread.Join();
        staThread.Join();

        Assert.Null(mtaError);
        Assert.Null(staError);
        Assert.NotEqual(0, staThreadId);
        Assert.Equal(staThreadId, observedInvokeThreadId);
    }

    [Fact]
    public void ComDispatchTypeInfoImporter_imports_CalcDb_DAO_TypeLibrary_ITypeInfo()
    {
        nint dbEngineTi = 0;
        Assert.Equal(HResults.S_OK, TypeLibrary.TypeInfoOf(DaoTypes.DBEngine, &dbEngineTi));
        try
        {
            IReadOnlyList<ImportedComDispatchMember> members = ComDispatchTypeInfoImporter.ImportFromTypeInfo(
                dbEngineTi,
                new ComDispatchImportOptions
                {
                    ProviderIdentity = "CalcDb.DAO",
                    SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
                });

            ImportedComDispatchMember version = Assert.Single(members, m => m.Metadata.MemberName == "Version");
            Assert.Equal(HostMemberKind.PropertyGet, version.MemberKind);
            Assert.Empty(version.ArgumentContracts);

            ImportedComDispatchMember openDb = Assert.Single(members, m => m.Metadata.MemberName == "OpenDatabase");
            Assert.Equal(HostMemberKind.Function, openDb.MemberKind);
            Assert.Equal(4, openDb.ArgumentContracts.Length);
            Assert.False(openDb.ArgumentContracts[0].IsOptional);
            Assert.True(openDb.ArgumentContracts[1].IsOptional);
        }
        finally
        {
            _ = ReleaseCom(dbEngineTi);
        }
    }

    private static void PumpMessagesUntil(Func<bool> done, TimeSpan timeout)
    {
        long deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        byte* msg = stackalloc byte[64];
        while (!done() && Environment.TickCount64 < deadline)
        {
            _ = MsgWaitForMultipleObjectsEx(0, null, 20, 0x04FF, 0x4);
            while (PeekMessageW(msg, 0, 0, 0, 1) != 0)
            {
                _ = TranslateMessage(msg);
                _ = DispatchMessageW(msg);
            }
        }
    }

    [Fact]
    public void I_HOST_1_ComHostExtensionSession_attaches_to_Database_preserves_standalone_3085_evaluates_Select_FindFirst_ByRef_and_releases_on_Close()
    {
        string tempDir = Directory.CreateTempSubdirectory("calcdb-host-ext-").FullName;
        string dbPath = Path.Combine(tempDir, "host-ext.accdb");
        bool finalReleased = false;
        nint dispatch = 0;
        try
        {
            using var tlb = TestUdfTypeLib.Create();
            var hostCom = new TestComUdfHost(tlb.TypeInfo, onFinalRelease: () => finalReleased = true);
            Assert.Equal(HResults.S_OK, hostCom.Publish(ComIids.IDispatch, &dispatch));

            var binding = new HostBinding(0xD15A_7701, Standalone: true, 0, 0, 0, 0, 0);
            nint engPtr = 0;
            Assert.Equal(HResults.S_OK, DBEngineObject.Create(binding, 0, ComIids.IDispatch, &engPtr));
            try
            {
                DBEngineObject eng = ComObject.Recover<DBEngineObject>(engPtr);
                Assert.Null(eng.HostContext);

                // Create and seed a database via COM DBEngine.
                nint vPath = Marshal.StringToBSTR(dbPath);
                nint vLoc = Marshal.StringToBSTR(";LANGID=0x0409;CP=1252;COUNTRY=0");
                NativeVariant pPath = new() { Vt = (ushort)VarType.Bstr, Pointer = vPath };
                NativeVariant pLoc = new() { Vt = (ushort)VarType.Bstr, Pointer = vLoc };
                NativeVariant pOpt = new() { Vt = (ushort)VarType.I4, Int64 = 128 };
                NativeVariant* createArgs = stackalloc NativeVariant[3];
                createArgs[2] = pPath;
                createArgs[1] = pLoc;
                createArgs[0] = pOpt;
                Guid iidNull = Guid.Empty;
                DispParams createDp = new() { Args = (nint)createArgs, ArgCount = 3 };
                NativeVariant dbVar = default;
                ExcepInfo ex = default;
                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)(*(nint**)engPtr)[6])(
                    engPtr, GetDispId(engPtr, "CreateDatabase"), &iidNull, 1033, (ushort)InvokeKind.Method, &createDp, &dbVar, &ex, null));
                SysFreeString(vPath);
                SysFreeString(vLoc);

                nint dbPtr = dbVar.Pointer;
                DatabaseObject db = ComObject.Recover<DatabaseObject>(dbPtr);
                try
                {
                    Assert.Null(db.HostContext);
                    ExecuteSql(dbPtr, "CREATE TABLE T (ID COUNTER CONSTRAINT PK_T PRIMARY KEY, S TEXT(20))");
                    ExecuteSql(dbPtr, "INSERT INTO T (S) VALUES ('alpha')");
                    ExecuteSql(dbPtr, "INSERT INTO T (S) VALUES ('beta')");

                    // Open SELECT dynaset before attaching host extension.
                    nint rsPtr = OpenSelectRecordset(dbPtr, "SELECT ID, S FROM T ORDER BY ID", 2);
                    try
                    {
                        // 1. Standalone default: FindFirst fails ACE 3072 ("Unknown function name", 0x800A0C00;
                        // evidence/r-q129-expr-funcs/func-availability-contexts-accdb, func-availability-contexts-mdb)
                        // and Query expression fails ACE 3085 cleanly.
                        int findFirstId = GetDispId(rsPtr, "FindFirst");
                        NativeVariant critVar = new() { Vt = (ushort)VarType.Bstr, Pointer = SysAllocString("CalcDbEcho(ID) = 2") };
                        DispParams findDp = new() { Args = (nint)(&critVar), ArgCount = 1 };
                        ExcepInfo findEx = default;
                        int hrStandalone = ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)(*(nint**)rsPtr)[6])(
                            rsPtr, findFirstId, &iidNull, 1033, (ushort)InvokeKind.Method, &findDp, null, &findEx, null);
                        Assert.Equal(HResults.DISP_E_EXCEPTION, hrStandalone);
                        Assert.Equal(unchecked((int)0x800A0C00), findEx.Scode);
                        Assert.Equal("Unknown function name", Marshal.PtrToStringBSTR(findEx.Description));
                        FreeExcepInfo(ref findEx);

                        {
                            ExpressionProgram? missingNz = db.CompileExpression("Nz('a', 'b')", Schema, ExpressionUse.Query, out ExpressionFailure? nzFail);
                            Assert.Null(missingNz);
                            Assert.Equal(3085, nzFail!.Number);
                        }
                        {
                            // evidence/r-q129-expr-funcs/func-availability-contexts-accdb, func-availability-contexts-mdb (sel_unknown):
                            // standalone unknown function in Query fails ACE 3085 ("Undefined function 'CalcDbEcho' in expression.").
                            ExpressionProgram? missingHostExpr = db.CompileExpression("CalcDbEcho(42)", Schema, ExpressionUse.Query, out ExpressionFailure? standaloneFail);
                            Assert.Null(missingHostExpr);
                            Assert.NotNull(standaloneFail);
                            Assert.False(standaloneFail!.IsNotModelled);
                            Assert.Equal(3085, standaloneFail.Number);
                        }

                        // 2. Opt-in ComHostExtensionSession attached to Database executes UDF on Select.FindFirst and direct CompileExpression.
                        var session = new ComHostExtensionSession(HostExpressionRoute.OptInDnaHost);
                        IReadOnlyList<FunctionDescriptor> registered = session.RegisterDispatch(dispatch, "ComUdf.Host");
                        Assert.NotEmpty(registered);

                        // Drop caller's COM ref now so only ComHostExtensionSession retains the COM IDispatch pointer.
                        uint afterRegRelease = ReleaseCom(dispatch);
                        Assert.True(afterRegRelease >= 1);
                        dispatch = 0;
                        Assert.False(finalReleased);

                        db.AttachHostExtension(session);
                        Assert.Same(session.Context, db.HostContext);

                        int hrHosted = ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)(*(nint**)rsPtr)[6])(
                            rsPtr, findFirstId, &iidNull, 1033, (ushort)InvokeKind.Method, &findDp, null, &findEx, null);
                        SysFreeString(critVar.Pointer);
                        Assert.Equal(HResults.S_OK, hrHosted);

                        // Confirm cursor moved to row 2 ('beta').
                        nint fldsPtr = GetDispatchProp(rsPtr, "Fields");
                        nint fldSPtr = GetFieldByName(fldsPtr, "S");
                        Assert.Equal("beta", GetBstrProp(fldSPtr, "Value"));
                        _ = ReleaseCom(fldSPtr);
                        _ = ReleaseCom(fldsPtr);

                        // Direct CompileExpression + ByRef mutation through host session.
                        {
                            ExpressionProgram hostedProg = db.CompileExpression("CalcDbEcho(42)", Schema, ExpressionUse.Query, out ExpressionFailure? hostedFail)!;
                            Assert.Null(hostedFail);
                            try
                            {
                                using ExpressionEvaluator hostedExpr = hostedProg.CreateEvaluator();
                                Assert.True(hostedExpr.Evaluate(EmptyRow.Instance));
                                Assert.Equal(42, (int)hostedExpr.Value.Int64);
                            }
                            finally
                            {
                                _ = hostedProg.ReleaseHostFunctions();
                            }
                        }

                        FunctionDescriptor pairDesc = Assert.Single(registered, d => d.CanonicalName == "MutatePair");
                        using var sharedVar = new ByRefAliasCell(1, "v", VarType.I4, OwnedVariant.FromInt32(5));
                        using HostInvocationOutcome pairOut = HostInvocation.PrepareAndExecute(
                            pairDesc,
                            session.Registry,
                            session.PolicyPublisher,
                            session.OperationScope,
                            [HostCallInput.Alias(sharedVar, 1), HostCallInput.Alias(sharedVar, 2)],
                            HostExpressionRoute.OptInDnaHost,
                            1033);
                        Assert.True(pairOut.Succeeded);
                        Assert.Equal("5->15", Marshal.PtrToStringBSTR(pairOut.Value!.Pointer->Pointer));
                        Assert.Equal(15, sharedVar.CurrentValue.AsInt32());
                    }
                    finally
                    {
                        InvokeNoArgs(rsPtr, "Close");
                        _ = ReleaseCom(rsPtr);
                    }

                    // 3. Database.Close disposes attached ComHostExtensionSession and releases all retained COM refs to 0.
                    InvokeNoArgs(dbPtr, "Close");
                    Assert.Null(db.HostContext);
                    Assert.True(finalReleased);
                }
                finally
                {
                    _ = ReleaseCom(dbPtr);
                }
            }
            finally
            {
                _ = ReleaseCom(engPtr);
            }
        }
        finally
        {
            if (dispatch != 0)
            {
                _ = ReleaseCom(dispatch);
            }
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public void I_HOST_1_ComHostExtensionSession_executes_IDispatch_UDFs_in_DAO_Select_and_Update_preserves_standalone_3085_and_releases_on_Close()
    {
        string tempDir = Directory.CreateTempSubdirectory("calcdb-host-sql-").FullName;
        string dbPath = Path.Combine(tempDir, "host-sql.accdb");
        bool finalReleased = false;
        nint dispatch = 0;
        try
        {
            using var tlb = TestUdfTypeLib.Create();
            var hostCom = new TestComUdfHost(tlb.TypeInfo, onFinalRelease: () => finalReleased = true);
            Assert.Equal(HResults.S_OK, hostCom.Publish(ComIids.IDispatch, &dispatch));

            var binding = new HostBinding(0xD15A_7702, Standalone: true, 0, 0, 0, 0, 0);
            nint engPtr = 0;
            Assert.Equal(HResults.S_OK, DBEngineObject.Create(binding, 0, ComIids.IDispatch, &engPtr));
            try
            {
                nint vPath = Marshal.StringToBSTR(dbPath);
                nint vLoc = Marshal.StringToBSTR(";LANGID=0x0409;CP=1252;COUNTRY=0");
                NativeVariant* createArgs = stackalloc NativeVariant[3];
                createArgs[2] = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = vPath };
                createArgs[1] = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = vLoc };
                createArgs[0] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 128 };
                Guid iidNull = Guid.Empty;
                DispParams createDp = new() { Args = (nint)createArgs, ArgCount = 3 };
                NativeVariant dbVar = default;
                ExcepInfo ex = default;
                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)(*(nint**)engPtr)[6])(
                    engPtr, GetDispId(engPtr, "CreateDatabase"), &iidNull, 1033, (ushort)InvokeKind.Method, &createDp, &dbVar, &ex, null));
                SysFreeString(vPath);
                SysFreeString(vLoc);

                nint dbPtr = dbVar.Pointer;
                DatabaseObject db = ComObject.Recover<DatabaseObject>(dbPtr);
                try
                {
                    ExecuteSql(dbPtr, "CREATE TABLE T1 (ID LONG CONSTRAINT PK_T1 PRIMARY KEY, V DOUBLE)");
                    ExecuteSql(dbPtr, "INSERT INTO T1 (ID, V) VALUES (1, 10)");
                    ExecuteSql(dbPtr, "INSERT INTO T1 (ID, V) VALUES (2, 20)");
                    ExecuteSql(dbPtr, "INSERT INTO T1 (ID, V) VALUES (3, 30)");

                    // 1. Standalone (hostContext == null): Nz fails ACE 3085 via OpenRecordset, and unregistered HostDouble refuses cleanly.
                    Assert.Equal(HResults.DISP_E_EXCEPTION, TryOpenSelectRecordset(dbPtr, "SELECT Nz(ID, 0) AS X FROM T1", 4, out _, out ExcepInfo nzEx));
                    Assert.Equal("Undefined function 'Nz' in expression.", Marshal.PtrToStringBSTR(nzEx.Description));
                    FreeExcepInfo(ref nzEx);
                    nint errsPtr = GetDispatchProp(engPtr, "Errors");
                    try
                    {
                        NativeVariant zeroVar = new() { Vt = (ushort)VarType.I4, Int64 = 0 };
                        DispParams errDp = new() { Args = (nint)(&zeroVar), ArgCount = 1 };
                        NativeVariant errObjVar = default;
                        ExcepInfo errEx = default;
                        Guid iidNull2 = Guid.Empty;
                        Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)(*(nint**)errsPtr)[6])(
                            errsPtr, GetDispId(errsPtr, "Item"), &iidNull2, 1033, (ushort)InvokeKind.PropertyGet, &errDp, &errObjVar, &errEx, null));
                        nint err0Ptr = errObjVar.Pointer;
                        try
                        {
                            NativeVariant errNum = GetVariantProp(err0Ptr, "Number");
                            Assert.Equal(3085, (int)errNum.Int64);
                        }
                        finally
                        {
                            _ = ReleaseCom(err0Ptr);
                        }
                    }
                    finally
                    {
                        _ = ReleaseCom(errsPtr);
                    }

                    // evidence/r-q129-expr-funcs/func-availability-contexts-accdb, func-availability-contexts-mdb:
                    // standalone unknown function in SELECT/WHERE fails ACE 3085 (0x800A0C0D; WHERE binds before SELECT list).
                    Assert.Equal(HResults.DISP_E_EXCEPTION, TryOpenSelectRecordset(dbPtr, "SELECT HostDouble(ID) AS D FROM T1 WHERE HostFilter(ID) <> 0 ORDER BY ID", 4, out _, out ExcepInfo detachedEx));
                    Assert.Equal(unchecked((int)0x800A0C0D), detachedEx.Scode);
                    Assert.Equal("Undefined function 'HostFilter' in expression.", Marshal.PtrToStringBSTR(detachedEx.Description));
                    FreeExcepInfo(ref detachedEx);

                    // 2. Attach ComHostExtensionSession registering COM IDispatch UDFs.
                    var session = new ComHostExtensionSession(HostExpressionRoute.OptInDnaHost);
                    _ = session.RegisterDispatch(dispatch, "ComSqlHost");
                    _ = ReleaseCom(dispatch);
                    dispatch = 0;
                    Assert.False(finalReleased);
                    db.AttachHostExtension(session);

                    // 3. SELECT ... WHERE ... ORDER BY executes IDispatch HostDouble & HostFilter through DAO OpenRecordset.
                    nint rsPtr = OpenSelectRecordset(dbPtr, "SELECT HostDouble(ID) AS D FROM T1 WHERE HostFilter(ID) <> 0 ORDER BY ID", 4);
                    try
                    {
                        var values = new List<double>();
                        while (!GetBoolProp(rsPtr, "EOF"))
                        {
                            nint flds = GetDispatchProp(rsPtr, "Fields");
                            nint fldD = GetFieldByName(flds, "D");
                            NativeVariant v = GetVariantProp(fldD, "Value");
                            values.Add(v.Double);
                            _ = VariantClear(&v);
                            _ = ReleaseCom(fldD);
                            _ = ReleaseCom(flds);
                            InvokeNoArgs(rsPtr, "MoveNext");
                        }
                        Assert.Equal([4.0, 6.0], values);
                    }
                    finally
                    {
                        InvokeNoArgs(rsPtr, "Close");
                        _ = ReleaseCom(rsPtr);
                    }

                    // 4. UPDATE ... SET ... WHERE executes IDispatch UDFs through DAO Execute.
                    ExecuteSql(dbPtr, "UPDATE T1 SET V = HostDouble(ID) WHERE HostFilter(ID) <> 0");

                    nint verifyRs = OpenSelectRecordset(dbPtr, "SELECT ID, V FROM T1 ORDER BY ID", 4);
                    try
                    {
                        var updated = new List<(int Id, double V)>();
                        while (!GetBoolProp(verifyRs, "EOF"))
                        {
                            nint flds = GetDispatchProp(verifyRs, "Fields");
                            nint fldId = GetFieldByName(flds, "ID");
                            nint fldV = GetFieldByName(flds, "V");
                            NativeVariant idVal = GetVariantProp(fldId, "Value");
                            NativeVariant vVal = GetVariantProp(fldV, "Value");
                            updated.Add(((int)idVal.Int64, vVal.Double));
                            _ = VariantClear(&idVal);
                            _ = VariantClear(&vVal);
                            _ = ReleaseCom(fldId);
                            _ = ReleaseCom(fldV);
                            _ = ReleaseCom(flds);
                            InvokeNoArgs(verifyRs, "MoveNext");
                        }
                        Assert.Equal([(1, 10.0), (2, 4.0), (3, 6.0)], updated);
                    }
                    finally
                    {
                        InvokeNoArgs(verifyRs, "Close");
                        _ = ReleaseCom(verifyRs);
                    }

                    // 5. Closing Database disposes session and drops COM AddRef/Release == 0.
                    InvokeNoArgs(dbPtr, "Close");
                    Assert.Null(db.HostContext);
                    Assert.True(finalReleased);
                }
                finally
                {
                    _ = ReleaseCom(dbPtr);
                }
            }
            finally
            {
                _ = ReleaseCom(engPtr);
            }
        }
        finally
        {
            if (dispatch != 0)
            {
                _ = ReleaseCom(dispatch);
            }
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public void Criteria_and_QueryDef_plan_caches_invalidate_across_HostContext_attach_and_detach()
    {
        static ExpressionHostContext CreateHostMultiplier(double multiplier)
        {
            var registry = new HostFunctionRegistry();
            var publisher = new SandboxPolicyPublisher(SandboxPolicy.CreateOptInDnaHost(["dna.host.comcache.hostdouble"]));
            var owner = new ComTestInvokerOwner("ComCacheHost", req =>
            {
                double v = req.Arguments[0].ReadBorrowedVariant().Double;
                return HostInvokeOutcome.Success(OwnedVariant.FromDouble(v * multiplier));
            });
            registry.Register(new FunctionRegistration
            {
                CanonicalName = "HostDouble",
                ProviderIdentity = "ComCacheHost",
                SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
                ArgumentContracts = [ArgumentContract.ByValTyped("x", 0, VarType.R8)],
                PolicyCapabilityIdentity = "dna.host.comcache.hostdouble",
                InvokerOwner = owner,
            });
            return ExpressionHostContext.OptInDnaHost(registry, publisher);
        }

        string tempDir = Directory.CreateTempSubdirectory("calcdb-host-cache-").FullName;
        string dbPath = Path.Combine(tempDir, "host-cache.accdb");
        try
        {
            var binding = new HostBinding(0xD15A_7705, Standalone: true, 0, 0, 0, 0, 0);
            nint engPtr = 0;
            Assert.Equal(HResults.S_OK, DBEngineObject.Create(binding, 0, ComIids.IDispatch, &engPtr));
            DBEngineObject eng = ComObject.Recover<DBEngineObject>(engPtr);
            try
            {
                nint vPath = Marshal.StringToBSTR(dbPath);
                nint vLoc = Marshal.StringToBSTR(";LANGID=0x0409;CP=1252;COUNTRY=0");
                NativeVariant* createArgs = stackalloc NativeVariant[3];
                createArgs[2] = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = vPath };
                createArgs[1] = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = vLoc };
                createArgs[0] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 128 };
                Guid iidNull = Guid.Empty;
                DispParams createDp = new() { Args = (nint)createArgs, ArgCount = 3 };
                NativeVariant dbVar = default;
                ExcepInfo createEx = default;
                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)(*(nint**)engPtr)[6])(
                    engPtr, GetDispId(engPtr, "CreateDatabase"), &iidNull, 1033, (ushort)InvokeKind.Method, &createDp, &dbVar, &createEx, null));
                SysFreeString(vPath);
                SysFreeString(vLoc);

                nint dbPtr = dbVar.Pointer;
                DatabaseObject db = ComObject.Recover<DatabaseObject>(dbPtr);
                try
                {
                    ExecuteSql(dbPtr, "CREATE TABLE T1 (ID LONG CONSTRAINT PK_T1 PRIMARY KEY, V DOUBLE)");
                    ExecuteSql(dbPtr, "INSERT INTO T1 (ID, V) VALUES (1, 10)");
                    ExecuteSql(dbPtr, "INSERT INTO T1 (ID, V) VALUES (2, 20)");
                    ExecuteSql(dbPtr, "INSERT INTO T1 (ID, V) VALUES (3, 30)");

                    ExpressionHostContext hostX2 = CreateHostMultiplier(2.0);
                    ExpressionHostContext hostX3 = CreateHostMultiplier(3.0);

                    static int TryInvokeStr1(nint target, string method, string arg, out ExcepInfo ex)
                    {
                        NativeVariant argVar = new() { Vt = (ushort)VarType.Bstr, Pointer = SysAllocString(arg) };
                        DispParams dp = new() { Args = (nint)(&argVar), ArgCount = 1 };
                        ExcepInfo localEx = default;
                        Guid iid = Guid.Empty;
                        int hr = ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)(*(nint**)target)[6])(
                            target, GetDispId(target, method), &iid, 1033, (ushort)InvokeKind.Method, &dp, null, &localEx, null);
                        SysFreeString(argVar.Pointer);
                        ex = localEx;
                        return hr;
                    }

                    static int ReadFieldInt32(nint rsPtr, string fieldName)
                    {
                        nint flds = GetDispatchProp(rsPtr, "Fields");
                        try
                        {
                            nint fld = GetFieldByName(flds, fieldName);
                            try
                            {
                                NativeVariant v = GetVariantProp(fld, "Value");
                                return (int)v.Int64;
                            }
                            finally { _ = ReleaseCom(fld); }
                        }
                        finally { _ = ReleaseCom(flds); }
                    }

                    static double ReadFieldDouble(nint rsPtr, string fieldName)
                    {
                        nint flds = GetDispatchProp(rsPtr, "Fields");
                        try
                        {
                            nint fld = GetFieldByName(flds, fieldName);
                            try
                            {
                                return GetVariantProp(fld, "Value").Double;
                            }
                            finally { _ = ReleaseCom(fld); }
                        }
                        finally { _ = ReleaseCom(flds); }
                    }

                    // 1. Table/Dynaset RecordsetObject.FindFirst + _criteria cache invalidation across Database.HostContext & Engine.HostContext.
                    nint tableRs = OpenSelectRecordset(dbPtr, "T1", 2); // dbOpenDynaset on base table -> RecordsetObject
                    try
                    {
                        // Detached -> FindFirst fails ACE 3072 ("Unknown function name", 0x800A0C00;
                        // evidence/r-q129-expr-funcs/func-availability-contexts-accdb, func-availability-contexts-mdb).
                        Assert.Equal(HResults.DISP_E_EXCEPTION, TryInvokeStr1(tableRs, "FindFirst", "HostDouble(V) = 40", out ExcepInfo detFindEx));
                        Assert.Equal(unchecked((int)0x800A0C00), detFindEx.Scode);
                        Assert.Equal("Unknown function name", Marshal.PtrToStringBSTR(detFindEx.Description));
                        FreeExcepInfo(ref detFindEx);

                        // Attach x2 on Database -> FindFirst binds & positions on ID = 2 (20 * 2 = 40).
                        db.HostContext = hostX2;
                        Assert.Equal(HResults.S_OK, TryInvokeStr1(tableRs, "FindFirst", "HostDouble(V) = 40", out ExcepInfo x2FindEx));
                        FreeExcepInfo(ref x2FindEx);
                        Assert.False(GetBoolProp(tableRs, "NoMatch"));
                        Assert.Equal(2, ReadFieldInt32(tableRs, "ID"));

                        // Detach -> SAME criteria text MUST invalidate _criteria cache and refuse rather than serving stale binding.
                        db.HostContext = null;
                        Assert.Equal(HResults.DISP_E_EXCEPTION, TryInvokeStr1(tableRs, "FindFirst", "HostDouble(V) = 40", out ExcepInfo detAfterEx));
                        Assert.Equal(unchecked((int)0x800A0C00), detAfterEx.Scode);
                        Assert.Equal("Unknown function name", Marshal.PtrToStringBSTR(detAfterEx.Description));
                        FreeExcepInfo(ref detAfterEx);

                        // Attach x3 on Engine (fallback via EffectiveHostContext) -> SAME criteria text "HostDouble(V) = 40" rebinds (10/20/30 * 3 != 40 -> NoMatch),
                        // while "HostDouble(V) = 60" hits ID = 2.
                        eng.HostContext = hostX3;
                        Assert.Equal(HResults.S_OK, TryInvokeStr1(tableRs, "FindFirst", "HostDouble(V) = 40", out ExcepInfo x3MissEx));
                        FreeExcepInfo(ref x3MissEx);
                        Assert.True(GetBoolProp(tableRs, "NoMatch"));

                        Assert.Equal(HResults.S_OK, TryInvokeStr1(tableRs, "FindFirst", "HostDouble(V) = 60", out ExcepInfo x3HitEx));
                        FreeExcepInfo(ref x3HitEx);
                        Assert.False(GetBoolProp(tableRs, "NoMatch"));
                        Assert.Equal(2, ReadFieldInt32(tableRs, "ID"));
                        eng.HostContext = null;
                    }
                    finally
                    {
                        InvokeNoArgs(tableRs, "Close");
                        _ = ReleaseCom(tableRs);
                    }

                    // 2. SelectRecordsetObject.FindFirst + _criteria cache invalidation across HostContext attach/detach/swap.
                    nint selRs = OpenSelectRecordset(dbPtr, "SELECT ID, V FROM T1 ORDER BY ID", 2);
                    try
                    {
                        db.HostContext = null;
                        Assert.Equal(HResults.DISP_E_EXCEPTION, TryInvokeStr1(selRs, "FindFirst", "HostDouble(V) = 40", out ExcepInfo sDetEx));
                        Assert.Equal(unchecked((int)0x800A0C00), sDetEx.Scode);
                        Assert.Equal("Unknown function name", Marshal.PtrToStringBSTR(sDetEx.Description));
                        FreeExcepInfo(ref sDetEx);

                        db.HostContext = hostX2;
                        Assert.Equal(HResults.S_OK, TryInvokeStr1(selRs, "FindFirst", "HostDouble(V) = 40", out ExcepInfo sX2Ex));
                        FreeExcepInfo(ref sX2Ex);
                        Assert.False(GetBoolProp(selRs, "NoMatch"));
                        Assert.Equal(2, ReadFieldInt32(selRs, "ID"));

                        db.HostContext = null;
                        Assert.Equal(HResults.DISP_E_EXCEPTION, TryInvokeStr1(selRs, "FindFirst", "HostDouble(V) = 40", out ExcepInfo sDetAfterEx));
                        Assert.Equal(unchecked((int)0x800A0C00), sDetAfterEx.Scode);
                        Assert.Equal("Unknown function name", Marshal.PtrToStringBSTR(sDetAfterEx.Description));
                        FreeExcepInfo(ref sDetAfterEx);

                        // Swap to x3 -> SAME text "HostDouble(V) = 40" rebinds (10/20/30 * 3 != 40 -> NoMatch=True, row 0).
                        db.HostContext = hostX3;
                        Assert.Equal(HResults.S_OK, TryInvokeStr1(selRs, "FindFirst", "HostDouble(V) = 40", out ExcepInfo sX3MissEx));
                        FreeExcepInfo(ref sX3MissEx);
                        Assert.True(GetBoolProp(selRs, "NoMatch"));
                        Assert.Equal(1, ReadFieldInt32(selRs, "ID"));

                        Assert.Equal(HResults.S_OK, TryInvokeStr1(selRs, "FindFirst", "HostDouble(V) = 90", out ExcepInfo sX3HitEx));
                        FreeExcepInfo(ref sX3HitEx);
                        Assert.False(GetBoolProp(selRs, "NoMatch"));
                        Assert.Equal(3, ReadFieldInt32(selRs, "ID"));
                        db.HostContext = null;
                    }
                    finally
                    {
                        InvokeNoArgs(selRs, "Close");
                        _ = ReleaseCom(selRs);
                    }

                    // 3. QueryDef.Plan() cache invalidation across HostContext attach/detach/swap (SELECT + Parameter preservation + Action).
                    static nint CreateQueryDef(nint dbDispatch, string qName, string qSql)
                    {
                        NativeVariant* qArgs = stackalloc NativeVariant[2];
                        qArgs[1] = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = SysAllocString(qName) };
                        qArgs[0] = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = SysAllocString(qSql) };
                        DispParams qDp = new() { Args = (nint)qArgs, ArgCount = 2 };
                        NativeVariant qRes = default;
                        ExcepInfo qEx = default;
                        Guid iid = Guid.Empty;
                        int hr = ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)(*(nint**)dbDispatch)[6])(
                            dbDispatch, GetDispId(dbDispatch, "CreateQueryDef"), &iid, 1033, (ushort)InvokeKind.Method, &qDp, &qRes, &qEx, null);
                        SysFreeString(qArgs[1].Pointer);
                        SysFreeString(qArgs[0].Pointer);
                        FreeExcepInfo(ref qEx);
                        Assert.Equal(HResults.S_OK, hr);
                        return qRes.Pointer;
                    }

                    nint qdfSel = CreateQueryDef(dbPtr, "", "PARAMETERS p LONG; SELECT ID, HostDouble(V) + p AS R FROM T1 WHERE ID = 1");
                    try
                    {
                        // Detached -> OpenRecordset fails 3085 (caches _planFailure under _planHostContext = null).
                        db.HostContext = null;
                        DispParams openDp = default;
                        NativeVariant rsRes = default;
                        ExcepInfo openEx = default;
                        Assert.Equal(HResults.DISP_E_EXCEPTION, ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)(*(nint**)qdfSel)[6])(
                            qdfSel, GetDispId(qdfSel, "OpenRecordset"), &iidNull, 1033, (ushort)InvokeKind.Method, &openDp, &rsRes, &openEx, null));
                        FreeExcepInfo(ref openEx);

                        // Attach x2 -> OpenRecordset invalidates cached failure; set parameter p = 5, returns 10*2 + 5 = 25.
                        db.HostContext = hostX2;
                        nint prms = GetDispatchProp(qdfSel, "Parameters");
                        try
                        {
                            nint pObj = GetFieldByName(prms, "p");
                            try
                            {
                                NativeVariant pVal = new() { Vt = (ushort)VarType.I4, Int64 = 5 };
                                DispParams putDp = new() { Args = (nint)(&pVal), ArgCount = 1 };
                                int dispIdNamed = -3; // DISPID_PROPERTYPUT
                                putDp.NamedArgs = (nint)(&dispIdNamed);
                                putDp.NamedArgCount = 1;
                                ExcepInfo putEx = default;
                                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)(*(nint**)pObj)[6])(
                                    pObj, GetDispId(pObj, "Value"), &iidNull, 1033, (ushort)InvokeKind.PropertyPut, &putDp, null, &putEx, null));
                            }
                            finally { _ = ReleaseCom(pObj); }
                        }
                        finally { _ = ReleaseCom(prms); }

                        Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)(*(nint**)qdfSel)[6])(
                            qdfSel, GetDispId(qdfSel, "OpenRecordset"), &iidNull, 1033, (ushort)InvokeKind.Method, &openDp, &rsRes, &openEx, null));
                        FreeExcepInfo(ref openEx);
                        try
                        {
                            Assert.Equal(25.0, ReadFieldDouble(rsRes.Pointer, "R"));
                        }
                        finally
                        {
                            InvokeNoArgs(rsRes.Pointer, "Close");
                            _ = ReleaseCom(rsRes.Pointer);
                        }

                        // Direct swap to x3 -> OpenRecordset rebinds cleanly and preserves p=5 -> returns 10*3 + 5 = 35.
                        db.HostContext = hostX3;
                        Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)(*(nint**)qdfSel)[6])(
                            qdfSel, GetDispId(qdfSel, "OpenRecordset"), &iidNull, 1033, (ushort)InvokeKind.Method, &openDp, &rsRes, &openEx, null));
                        FreeExcepInfo(ref openEx);
                        try
                        {
                            Assert.Equal(35.0, ReadFieldDouble(rsRes.Pointer, "R"));
                        }
                        finally
                        {
                            InvokeNoArgs(rsRes.Pointer, "Close");
                            _ = ReleaseCom(rsRes.Pointer);
                        }

                        // Detach -> OpenRecordset MUST fail 3085 instead of reusing cached x3 plan.
                        db.HostContext = null;
                        Assert.Equal(HResults.DISP_E_EXCEPTION, ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)(*(nint**)qdfSel)[6])(
                            qdfSel, GetDispId(qdfSel, "OpenRecordset"), &iidNull, 1033, (ushort)InvokeKind.Method, &openDp, &rsRes, &openEx, null));
                        FreeExcepInfo(ref openEx);

                        // Re-attach x2 after detached failure -> Parameters collection invalidates stale Gap and rebinds cleanly.
                        db.HostContext = hostX2;
                        nint prms2 = GetDispatchProp(qdfSel, "Parameters");
                        try
                        {
                            nint pObj2 = GetFieldByName(prms2, "p");
                            try
                            {
                                NativeVariant pVal2 = new() { Vt = (ushort)VarType.I4, Int64 = 7 };
                                DispParams putDp2 = new() { Args = (nint)(&pVal2), ArgCount = 1 };
                                int dispIdNamed2 = -3;
                                putDp2.NamedArgs = (nint)(&dispIdNamed2);
                                putDp2.NamedArgCount = 1;
                                ExcepInfo putEx2 = default;
                                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)(*(nint**)pObj2)[6])(
                                    pObj2, GetDispId(pObj2, "Value"), &iidNull, 1033, (ushort)InvokeKind.PropertyPut, &putDp2, null, &putEx2, null));
                            }
                            finally { _ = ReleaseCom(pObj2); }
                        }
                        finally { _ = ReleaseCom(prms2); }

                        Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)(*(nint**)qdfSel)[6])(
                            qdfSel, GetDispId(qdfSel, "OpenRecordset"), &iidNull, 1033, (ushort)InvokeKind.Method, &openDp, &rsRes, &openEx, null));
                        FreeExcepInfo(ref openEx);
                        try
                        {
                            Assert.Equal(27.0, ReadFieldDouble(rsRes.Pointer, "R"));
                        }
                        finally
                        {
                            InvokeNoArgs(rsRes.Pointer, "Close");
                            _ = ReleaseCom(rsRes.Pointer);
                        }
                        db.HostContext = null;
                    }
                    finally
                    {
                        InvokeNoArgs(qdfSel, "Close");
                        _ = ReleaseCom(qdfSel);
                    }

                    nint qdfAct = CreateQueryDef(dbPtr, "", "UPDATE T1 SET V = HostDouble(V) WHERE ID = 1");
                    try
                    {
                        DispParams execDp = default;
                        ExcepInfo execEx = default;

                        // Detached -> Execute fails 3085.
                        db.HostContext = null;
                        Assert.Equal(HResults.DISP_E_EXCEPTION, ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)(*(nint**)qdfAct)[6])(
                            qdfAct, GetDispId(qdfAct, "Execute"), &iidNull, 1033, (ushort)InvokeKind.Method, &execDp, null, &execEx, null));
                        FreeExcepInfo(ref execEx);

                        // Attach x2 -> Execute updates ID = 1 from 10 to 20.
                        db.HostContext = hostX2;
                        Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)(*(nint**)qdfAct)[6])(
                            qdfAct, GetDispId(qdfAct, "Execute"), &iidNull, 1033, (ushort)InvokeKind.Method, &execDp, null, &execEx, null));
                        FreeExcepInfo(ref execEx);

                        // Detach -> Execute MUST NOT reuse stale _action plan; fails 3085.
                        db.HostContext = null;
                        Assert.Equal(HResults.DISP_E_EXCEPTION, ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)(*(nint**)qdfAct)[6])(
                            qdfAct, GetDispId(qdfAct, "Execute"), &iidNull, 1033, (ushort)InvokeKind.Method, &execDp, null, &execEx, null));
                        FreeExcepInfo(ref execEx);

                        nint checkRs = OpenSelectRecordset(dbPtr, "SELECT V FROM T1 WHERE ID = 1", 4);
                        try
                        {
                            Assert.Equal(20.0, ReadFieldDouble(checkRs, "V"));
                        }
                        finally
                        {
                            InvokeNoArgs(checkRs, "Close");
                            _ = ReleaseCom(checkRs);
                        }
                    }
                    finally
                    {
                        InvokeNoArgs(qdfAct, "Close");
                        _ = ReleaseCom(qdfAct);
                    }

                    // 4. QueryDef.Fields pre-open cache invalidates across HostContext attach/detach/swap.
                    nint qdfFields = CreateQueryDef(dbPtr, "", "SELECT ID, HostDouble(V) AS D FROM T1 WHERE ID = 1");
                    try
                    {
                        DispParams fGetDp = default;
                        NativeVariant fRes = default;
                        ExcepInfo fEx = default;

                        db.HostContext = hostX2;
                        Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)(*(nint**)qdfFields)[6])(
                            qdfFields, GetDispId(qdfFields, "Fields"), &iidNull, 1033, (ushort)InvokeKind.PropertyGet, &fGetDp, &fRes, &fEx, null));
                        FreeExcepInfo(ref fEx);
                        try
                        {
                            Assert.Equal(2, (short)GetVariantProp(fRes.Pointer, "Count").Int64);
                        }
                        finally { _ = ReleaseCom(fRes.Pointer); }

                        // Detach -> QueryDef.Fields is lazily materialized (qdf-schema-alter-*), so Count MUST invalidate
                        // the cached field snapshot on HostContext detach instead of returning stale Count = 2.
                        db.HostContext = null;
                        fRes = default;
                        Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)(*(nint**)qdfFields)[6])(
                            qdfFields, GetDispId(qdfFields, "Fields"), &iidNull, 1033, (ushort)InvokeKind.PropertyGet, &fGetDp, &fRes, &fEx, null));
                        FreeExcepInfo(ref fEx);
                        try
                        {
                            NativeVariant cntRes = default;
                            ExcepInfo cntEx = default;
                            Assert.NotEqual(HResults.S_OK, ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)(*(nint**)fRes.Pointer)[6])(
                                fRes.Pointer, GetDispId(fRes.Pointer, "Count"), &iidNull, 1033, (ushort)InvokeKind.PropertyGet, &fGetDp, &cntRes, &cntEx, null));
                            FreeExcepInfo(ref cntEx);
                        }
                        finally { _ = ReleaseCom(fRes.Pointer); }

                        // Re-attach x3 -> QueryDef.Fields rebinds cleanly.
                        db.HostContext = hostX3;
                        fRes = default;
                        Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)(*(nint**)qdfFields)[6])(
                            qdfFields, GetDispId(qdfFields, "Fields"), &iidNull, 1033, (ushort)InvokeKind.PropertyGet, &fGetDp, &fRes, &fEx, null));
                        FreeExcepInfo(ref fEx);
                        try
                        {
                            Assert.Equal(2, (short)GetVariantProp(fRes.Pointer, "Count").Int64);
                        }
                        finally { _ = ReleaseCom(fRes.Pointer); }
                        db.HostContext = null;
                    }
                    finally
                    {
                        InvokeNoArgs(qdfFields, "Close");
                        _ = ReleaseCom(qdfFields);
                    }
                }
                finally
                {
                    InvokeNoArgs(dbPtr, "Close");
                    _ = ReleaseCom(dbPtr);
                }
            }
            finally
            {
                _ = ReleaseCom(engPtr);
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }

    private sealed class ComTestInvokerOwner(string provider, Func<HostInvokeRequest, HostInvokeOutcome> invoke) : IHostInvokerOwner
    {
        public string ProviderIdentity => provider;
        public long ProviderIncarnation => 1;
        public HostApartmentContext ApartmentContext => HostApartmentContext.Portable;
        public IHostInvokerOwner Retain() => this;
        public HostInvokeOutcome Invoke(HostInvokeRequest request) => invoke(request);
        public void Dispose() { }
    }

    private static int TryOpenSelectRecordset(nint dbPtr, string sql, int type, out nint rsPtr, out ExcepInfo ex)
    {
        rsPtr = 0;
        NativeVariant* args = stackalloc NativeVariant[2];
        args[1] = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = SysAllocString(sql) };
        args[0] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = type };
        DispParams dp = new() { Args = (nint)args, ArgCount = 2 };
        NativeVariant res = default;
        ExcepInfo localEx = default;
        Guid iidNull = Guid.Empty;
        int hr = ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)(*(nint**)dbPtr)[6])(
            dbPtr, GetDispId(dbPtr, "OpenRecordset"), &iidNull, 1033, (ushort)InvokeKind.Method, &dp, &res, &localEx, null);
        SysFreeString(args[1].Pointer);
        ex = localEx;
        if (hr >= 0)
        {
            rsPtr = res.Pointer;
        }
        return hr;
    }

    private static bool GetBoolProp(nint dispatch, string name)
    {
        NativeVariant res = GetVariantProp(dispatch, name);
        return *(short*)&res.Int64 != 0;
    }

    private static NativeVariant GetVariantProp(nint dispatch, string name)
    {
        DispParams dp = default;
        NativeVariant res = default;
        ExcepInfo ex = default;
        Guid iidNull = Guid.Empty;
        Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)(*(nint**)dispatch)[6])(
            dispatch, GetDispId(dispatch, name), &iidNull, 1033, (ushort)InvokeKind.PropertyGet, &dp, &res, &ex, null));
        return res;
    }

    private static int GetDispId(nint dispatch, string name)
    {
        nint pName = Marshal.StringToHGlobalUni(name);
        try
        {
            char* namePtr = (char*)pName;
            Guid iidNull = Guid.Empty;
            int dispId = -1;
            Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, Guid*, char**, uint, uint, int*, int>)(*(nint**)dispatch)[5])(
                dispatch, &iidNull, &namePtr, 1, 1033, &dispId));
            return dispId;
        }
        finally
        {
            Marshal.FreeHGlobal(pName);
        }
    }

    private static void ExecuteSql(nint dbPtr, string sql)
    {
        NativeVariant sqlVar = new() { Vt = (ushort)VarType.Bstr, Pointer = SysAllocString(sql) };
        DispParams dp = new() { Args = (nint)(&sqlVar), ArgCount = 1 };
        ExcepInfo ex = default;
        Guid iidNull = Guid.Empty;
        int hr = ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)(*(nint**)dbPtr)[6])(
            dbPtr, GetDispId(dbPtr, "Execute"), &iidNull, 1033, (ushort)InvokeKind.Method, &dp, null, &ex, null);
        SysFreeString(sqlVar.Pointer);
        FreeExcepInfo(ref ex);
        Assert.Equal(HResults.S_OK, hr);
    }

    private static nint OpenSelectRecordset(nint dbPtr, string sql, int type)
    {
        NativeVariant* args = stackalloc NativeVariant[2];
        args[1] = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = SysAllocString(sql) };
        args[0] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = type };
        DispParams dp = new() { Args = (nint)args, ArgCount = 2 };
        NativeVariant res = default;
        ExcepInfo ex = default;
        Guid iidNull = Guid.Empty;
        int hr = ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)(*(nint**)dbPtr)[6])(
            dbPtr, GetDispId(dbPtr, "OpenRecordset"), &iidNull, 1033, (ushort)InvokeKind.Method, &dp, &res, &ex, null);
        SysFreeString(args[1].Pointer);
        FreeExcepInfo(ref ex);
        Assert.Equal(HResults.S_OK, hr);
        return res.Pointer;
    }

    private static void InvokeNoArgs(nint dispatch, string name)
    {
        DispParams dp = default;
        ExcepInfo ex = default;
        Guid iidNull = Guid.Empty;
        int hr = ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)(*(nint**)dispatch)[6])(
            dispatch, GetDispId(dispatch, name), &iidNull, 1033, (ushort)InvokeKind.Method, &dp, null, &ex, null);
        FreeExcepInfo(ref ex);
        Assert.Equal(HResults.S_OK, hr);
    }

    private static nint GetDispatchProp(nint dispatch, string name)
    {
        DispParams dp = default;
        NativeVariant res = default;
        ExcepInfo ex = default;
        Guid iidNull = Guid.Empty;
        Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)(*(nint**)dispatch)[6])(
            dispatch, GetDispId(dispatch, name), &iidNull, 1033, (ushort)InvokeKind.PropertyGet, &dp, &res, &ex, null));
        return res.Pointer;
    }

    private static nint GetFieldByName(nint fieldsPtr, string name)
    {
        NativeVariant nameVar = new() { Vt = (ushort)VarType.Bstr, Pointer = SysAllocString(name) };
        DispParams dp = new() { Args = (nint)(&nameVar), ArgCount = 1 };
        NativeVariant res = default;
        ExcepInfo ex = default;
        Guid iidNull = Guid.Empty;
        int hr = ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)(*(nint**)fieldsPtr)[6])(
            fieldsPtr, GetDispId(fieldsPtr, "Item"), &iidNull, 1033, (ushort)InvokeKind.PropertyGet, &dp, &res, &ex, null);
        SysFreeString(nameVar.Pointer);
        Assert.Equal(HResults.S_OK, hr);
        return res.Pointer;
    }

    private static string GetBstrProp(nint dispatch, string name)
    {
        DispParams dp = default;
        NativeVariant res = default;
        ExcepInfo ex = default;
        Guid iidNull = Guid.Empty;
        Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)(*(nint**)dispatch)[6])(
            dispatch, GetDispId(dispatch, name), &iidNull, 1033, (ushort)InvokeKind.PropertyGet, &dp, &res, &ex, null));
        string text = Marshal.PtrToStringBSTR(res.Pointer);
        SysFreeString(res.Pointer);
        return text;
    }

    private static void FreeExcepInfo(ref ExcepInfo ex)
    {
        if (ex.Source != 0) SysFreeString(ex.Source);
        if (ex.Description != 0) SysFreeString(ex.Description);
        if (ex.HelpFile != 0) SysFreeString(ex.HelpFile);
        ex = default;
    }

    private static uint ReleaseCom(nint unknown) =>
        ((delegate* unmanaged<nint, uint>)(*(nint**)unknown)[2])(unknown);

    [LibraryImport("oleaut32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CreateTypeLib2(int sysKind, string szFile, out nint ppCTLib);

    [LibraryImport("oleaut32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int LoadTypeLibEx(string szFile, int regKind, out nint pptlib);

    [LibraryImport("oleaut32.dll")]
    private static partial int CreateErrorInfo(out nint pperrinfo);

    [LibraryImport("oleaut32.dll")]
    private static partial int SetErrorInfo(uint dwReserved, nint perrinfo);

    [LibraryImport("oleaut32.dll")]
    private static partial void VariantInit(NativeVariant* pvarg);

    [LibraryImport("oleaut32.dll")]
    private static partial int VariantClear(NativeVariant* pvarg);

    [LibraryImport("oleaut32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint SysAllocString(string psz);

    [LibraryImport("oleaut32.dll")]
    private static partial void SysFreeString(nint bstr);

    [LibraryImport("ole32.dll")]
    private static partial int CoMarshalInterThreadInterfaceInStream(in Guid iid, nint pUnk, out nint ppStm);

    [LibraryImport("ole32.dll")]
    private static partial int CoGetInterfaceAndReleaseStream(nint pStm, in Guid iid, out nint ppv);

    [LibraryImport("user32.dll")]
    private static partial uint MsgWaitForMultipleObjectsEx(uint count, nint* handles, uint milliseconds, uint wakeMask, uint flags);

    [LibraryImport("user32.dll")]
    private static partial int PeekMessageW(byte* message, nint window, uint first, uint last, uint remove);

    [LibraryImport("user32.dll")]
    private static partial int TranslateMessage(byte* message);

    [LibraryImport("user32.dll")]
    private static partial nint DispatchMessageW(byte* message);

    /// <summary>
    /// Builds and loads a real Windows <c>ITypeLib</c>/<c>ITypeInfo</c> (<c>TKIND_DISPATCH</c>) for
    /// <see cref="TestComUdfHost"/> in a temporary directory cleaned up on dispose.
    /// </summary>
    private sealed class TestUdfTypeLib : IDisposable
    {
        public static readonly Guid LibGuid = new("D31A2D61-82C1-4C48-B4A7-1F63940D2A01");
        public static readonly Guid DispGuid = new("D31A2D62-82C1-4C48-B4A7-1F63940D2A02");

        private readonly string _dir;
        private nint _typeLib;
        private nint _typeInfo;

        private TestUdfTypeLib(string dir, nint typeLib, nint typeInfo)
        {
            _dir = dir;
            _typeLib = typeLib;
            _typeInfo = typeInfo;
        }

        public nint TypeInfo => _typeInfo;

        public static TestUdfTypeLib Create()
        {
            string dir = Directory.CreateTempSubdirectory("calcdb-udf-tlb-").FullName;
            string tlbPath = Path.Combine(dir, "TestUdf.tlb");
            nint createLib = 0;
            nint stdole = 0;
            nint dispatchTi = 0;
            nint cti = 0;
            try
            {
                Assert.Equal(HResults.S_OK, CreateTypeLib2(3 /* SYS_WIN64 */, tlbPath, out createLib));
                Guid libId = LibGuid;
                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, Guid*, int>)(*(nint**)createLib)[6])(createLib, &libId));
                fixed (char* libName = "CalcDbTestUdf")
                {
                    Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, char*, int>)(*(nint**)createLib)[4])(createLib, libName));
                }
                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, ushort, ushort, int>)(*(nint**)createLib)[5])(createLib, 1, 0));
                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, uint, int>)(*(nint**)createLib)[10])(createLib, 1033));

                Assert.Equal(HResults.S_OK, LoadTypeLibEx("stdole2.tlb", 2 /* REGKIND_NONE */, out stdole));
                Guid dispIid = ComIids.IDispatch;
                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, Guid*, nint*, int>)(*(nint**)stdole)[6])(stdole, &dispIid, &dispatchTi));

                fixed (char* typeName = "ICalcDbTestUdf")
                {
                    Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, char*, int, nint*, int>)(*(nint**)createLib)[3])(createLib, typeName, 4 /* TKIND_DISPATCH */, &cti));
                }
                Guid dispId = DispGuid;
                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, Guid*, int>)(*(nint**)cti)[3])(cti, &dispId));

                uint hrefDispatch = 0;
                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, nint, uint*, int>)(*(nint**)cti)[8])(cti, dispatchTi, &hrefDispatch));
                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, uint, uint, int>)(*(nint**)cti)[10])(cti, 0, hrefDispatch));

                int funcIdx = 0;
                AddFunc(cti, funcIdx++, 1, 1 /* FUNC */, "CalcDbEcho", (ushort)VarType.Variant,
                    [("x", (ushort)VarType.Variant, false, 0x01, false, default)]);

                NativeVariant defSeven = new() { Vt = (ushort)VarType.I4, Int64 = 7 };
                AddFunc(cti, funcIdx++, 2, 1, "CalcDbOpt", (ushort)VarType.Bstr,
                    [
                        ("a", (ushort)VarType.Variant, false, 0x11 /* IN|OPT */, false, default),
                        ("b", (ushort)VarType.I4, false, 0x31 /* IN|OPT|HASDEFAULT */, true, defSeven),
                    ], optionalCount: 2);

                AddFunc(cti, funcIdx++, 3, 1, "CalcDbDouble", (ushort)VarType.R8,
                    [("x", (ushort)VarType.R8, false, 0x01, false, default)]);

                AddFunc(cti, funcIdx++, 4, 1, "CalcDbCheckArgs", (ushort)VarType.I4,
                    [
                        ("a", (ushort)VarType.I4, false, 0x01, false, default),
                        ("b", (ushort)VarType.I4, false, 0x01, false, default),
                        ("c", (ushort)VarType.I4, false, 0x01, false, default),
                    ]);

                AddFunc(cti, funcIdx++, 5, 1, "MutatePair", (ushort)VarType.Variant,
                    [
                        ("a", (ushort)VarType.I4, true, 0x03 /* IN|OUT */, false, default),
                        ("b", (ushort)VarType.I4, true, 0x03 /* IN|OUT */, false, default),
                    ]);

                AddFunc(cti, funcIdx++, 6, 1, "FailDeferred", (ushort)VarType.Variant,
                    [("mode", (ushort)VarType.I4, false, 0x01, false, default)]);

                AddFunc(cti, funcIdx++, 7, 1, "ReentrantCallback", (ushort)VarType.Variant,
                    [("x", (ushort)VarType.Variant, false, 0x01, false, default)]);

                AddFunc(cti, funcIdx++, 8, 2 /* PROPERTYGET */, "HostTag", (ushort)VarType.Bstr, []);

                AddFunc(cti, funcIdx++, 9, 4 /* PROPERTYPUT */, "HostSetting", 24 /* VT_VOID */,
                    [("value", (ushort)VarType.I4, false, 0x01, false, default)]);

                AddFunc(cti, funcIdx++, 10, 1, "CalcDbEnvOk", (ushort)VarType.Bool, []);

                // Read/write COM property sharing name & DISPID 11 (propget + propput).
                AddFunc(cti, funcIdx++, 11, 2 /* PROPERTYGET */, "HostCounter", (ushort)VarType.I4, []);
                AddFunc(cti, funcIdx++, 11, 4 /* PROPERTYPUT */, "HostCounter", 24 /* VT_VOID */,
                    [("value", (ushort)VarType.I4, false, 0x01, false, default)]);

                AddFunc(cti, funcIdx++, 12, 1, "HostDouble", (ushort)VarType.R8,
                    [("x", (ushort)VarType.R8, false, 0x01, false, default)]);

                AddFunc(cti, funcIdx++, 13, 1, "HostFilter", (ushort)VarType.I4,
                    [("x", (ushort)VarType.I4, false, 0x01, false, default)]);

                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, int>)(*(nint**)cti)[25])(cti)); // LayOut
                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, int>)(*(nint**)createLib)[12])(createLib)); // SaveAllChanges

                Assert.Equal(HResults.S_OK, LoadTypeLibEx(tlbPath, 2 /* REGKIND_NONE */, out nint loadedLib));
                nint loadedTi = 0;
                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, Guid*, nint*, int>)(*(nint**)loadedLib)[6])(loadedLib, &dispId, &loadedTi));
                return new TestUdfTypeLib(dir, loadedLib, loadedTi);
            }
            finally
            {
                if (cti != 0) _ = ReleaseCom(cti);
                if (dispatchTi != 0) _ = ReleaseCom(dispatchTi);
                if (stdole != 0) _ = ReleaseCom(stdole);
                if (createLib != 0) _ = ReleaseCom(createLib);
            }
        }

        private static void AddFunc(
            nint cti,
            int index,
            int memid,
            int invokeKind,
            string name,
            ushort returnVt,
            (string Name, ushort Vt, bool IsByRef, ushort Flags, bool HasDefault, NativeVariant Default)[] parameters,
            short optionalCount = 0)
        {
            var arena = new List<nint>();
            nint Alloc(int bytes)
            {
                nint p = (nint)NativeMemory.AllocZeroed((nuint)bytes);
                arena.Add(p);
                return p;
            }

            try
            {
                var fd = (FuncDesc*)Alloc(sizeof(FuncDesc));
                var elems = parameters.Length == 0 ? null : (ElemDesc*)Alloc(sizeof(ElemDesc) * parameters.Length);
                for (int i = 0; i < parameters.Length; i++)
                {
                    var p = parameters[i];
                    if (p.IsByRef)
                    {
                        var inner = (TypeDesc*)Alloc(sizeof(TypeDesc));
                        inner->Vt = p.Vt;
                        elems[i].Type = new TypeDesc { Inner = (nint)inner, Vt = 26 /* VT_PTR */ };
                    }
                    else
                    {
                        elems[i].Type = new TypeDesc { Vt = p.Vt };
                    }
                    elems[i].Param.Flags = p.Flags;
                    if (p.HasDefault)
                    {
                        var ex = (ParamDescEx*)Alloc(sizeof(ParamDescEx));
                        ex->Size = (uint)sizeof(ParamDescEx);
                        ex->Default = p.Default;
                        elems[i].Param.Extension = (nint)ex;
                    }
                }

                fd->MemberId = memid;
                fd->Parameters = (nint)elems;
                fd->FuncKind = 4; // FUNC_DISPATCH
                fd->InvokeKind = invokeKind;
                fd->CallConv = 4; // CC_STDCALL
                fd->ParameterCount = (short)parameters.Length;
                fd->OptionalCount = optionalCount;
                fd->Result.Type = new TypeDesc { Vt = returnVt };

                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, uint, FuncDesc*, int>)(*(nint**)cti)[9])(cti, (uint)index, fd));

                bool put = invokeKind == 4;
                var names = new List<string> { name };
                if (!put)
                {
                    names.AddRange(parameters.Select(x => x.Name));
                }
                else if (parameters.Length > 1)
                {
                    names.AddRange(parameters.Take(parameters.Length - 1).Select(x => x.Name));
                }

                var handles = names.Select(n => GCHandle.Alloc(n, GCHandleType.Pinned)).ToArray();
                try
                {
                    nint* ptrs = stackalloc nint[names.Count];
                    for (int i = 0; i < names.Count; i++)
                    {
                        ptrs[i] = handles[i].AddrOfPinnedObject();
                    }
                    Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, uint, nint*, uint, int>)(*(nint**)cti)[15])(cti, (uint)index, ptrs, (uint)names.Count));
                }
                finally
                {
                    foreach (var h in handles) h.Free();
                }
            }
            finally
            {
                foreach (nint p in arena) NativeMemory.Free((void*)p);
            }
        }

        public void Dispose()
        {
            if (_typeInfo != 0)
            {
                _ = ReleaseCom(_typeInfo);
                _typeInfo = 0;
            }
            if (_typeLib != 0)
            {
                _ = ReleaseCom(_typeLib);
                _typeLib = 0;
            }
            try
            {
                Directory.Delete(_dir, recursive: true);
            }
            catch
            {
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TypeDesc
        {
            public nint Inner;
            public ushort Vt;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ParamDesc
        {
            public nint Extension;
            public ushort Flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ElemDesc
        {
            public TypeDesc Type;
            public ParamDesc Param;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ParamDescEx
        {
            public uint Size;
            public NativeVariant Default;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FuncDesc
        {
            public int MemberId;
            public nint Scodes;
            public nint Parameters;
            public int FuncKind;
            public int InvokeKind;
            public int CallConv;
            public short ParameterCount;
            public short OptionalCount;
            public short VtableOffset;
            public short ScodeCount;
            public ElemDesc Result;
            public ushort FuncFlags;
        }
    }

    /// <summary>
    /// Real in-process COM <c>IDispatch</c> + <c>ITypeInfo</c> UDF host backed by <see cref="ComObject"/>.
    /// </summary>
    private sealed class TestComUdfHost : ComObject
    {
        private static readonly nint DispatchVtable = BuildDispatchVtable();

        private readonly nint _typeInfo;
        private readonly Action? _onReentrantCall;
        private readonly Action<int>? _onInvokeThread;
        private readonly Action? _onFinalRelease;
        private readonly nint* _indirectReturnCell;

        public TestComUdfHost(nint typeInfo, Action? onReentrantCall = null, Action<int>? onInvokeThread = null, Action? onFinalRelease = null)
            : base(DispatchVtable)
        {
            _ = ((delegate* unmanaged<nint, uint>)(*(nint**)typeInfo)[1])(typeInfo); // AddRef
            _typeInfo = typeInfo;
            _onReentrantCall = onReentrantCall;
            _onInvokeThread = onInvokeThread;
            _onFinalRelease = onFinalRelease;
            _indirectReturnCell = (nint*)NativeMemory.AllocZeroed(1, (nuint)sizeof(nint));
        }

        public int ReentrantCallCount { get; private set; }

        public int LastHostSetting { get; private set; }

        public int HostCounterValue { get; private set; }

        public void OverwriteIndirectReturn(string text)
        {
            if (*_indirectReturnCell != 0)
            {
                SysFreeString(*_indirectReturnCell);
            }
            *_indirectReturnCell = SysAllocString(text);
        }

        protected override int HeadFor(in Guid iid) => iid == ComIids.IDispatch ? 0 : -1;

        protected override void OnFinalRelease()
        {
            if (*_indirectReturnCell != 0)
            {
                SysFreeString(*_indirectReturnCell);
                *_indirectReturnCell = 0;
            }
            NativeMemory.Free(_indirectReturnCell);
            _ = ReleaseCom(_typeInfo);
            _onFinalRelease?.Invoke();
            base.OnFinalRelease();
        }

        private static nint BuildDispatchVtable()
        {
            nint* table = (nint*)NativeMemory.AllocZeroed(7, (nuint)sizeof(nint));
            table[0] = DualEntries.QueryInterfaceEntry;
            table[1] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.AddRef;
            table[2] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.Release;
            table[3] = (nint)(delegate* unmanaged<nint, uint*, int>)&GetTypeInfoCountEntry;
            table[4] = (nint)(delegate* unmanaged<nint, uint, uint, nint*, int>)&GetTypeInfoEntry;
            table[5] = (nint)(delegate* unmanaged<nint, Guid*, char**, uint, uint, int*, int>)&GetIDsOfNamesEntry;
            table[6] = (nint)(delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)&InvokeEntry;
            return (nint)table;
        }

        [UnmanagedCallersOnly]
        private static int GetTypeInfoCountEntry(nint self, uint* count)
        {
            if (count is null) return HResults.E_POINTER;
            *count = 1;
            return HResults.S_OK;
        }

        [UnmanagedCallersOnly]
        private static int GetTypeInfoEntry(nint self, uint index, uint lcid, nint* typeInfo)
        {
            if (typeInfo is null) return HResults.E_POINTER;
            if (index != 0) return unchecked((int)0x8002000B);
            var host = Recover<TestComUdfHost>(self);
            _ = ((delegate* unmanaged<nint, uint>)(*(nint**)host._typeInfo)[1])(host._typeInfo);
            *typeInfo = host._typeInfo;
            return HResults.S_OK;
        }

        [UnmanagedCallersOnly]
        private static int GetIDsOfNamesEntry(nint self, Guid* iid, char** names, uint count, uint lcid, int* ids)
        {
            if (count == 0) return HResults.S_OK;
            var host = Recover<TestComUdfHost>(self);
            return ((delegate* unmanaged<nint, char**, uint, int*, int>)(*(nint**)host._typeInfo)[10])(host._typeInfo, names, count, ids);
        }

        [UnmanagedCallersOnly]
        private static int InvokeEntry(
            nint self,
            int dispId,
            Guid* iid,
            uint lcid,
            ushort flags,
            DispParams* parameters,
            NativeVariant* result,
            ExcepInfo* excepInfo,
            uint* puArgErr)
        {
            var host = Recover<TestComUdfHost>(self);
            return host.InvokeImpl(dispId, flags, parameters, result, excepInfo, puArgErr);
        }

        [UnmanagedCallersOnly]
        private static int DeferredFillSuccess(ExcepInfo* info)
        {
            info->Source = SysAllocString("ComUdfHost");
            info->Description = SysAllocString("Deferred COM UDF failure");
            info->HelpFile = SysAllocString("udf.chm");
            info->HelpContext = 42;
            info->Scode = unchecked((int)0x800A9C68);
            return HResults.S_OK;
        }

        [UnmanagedCallersOnly]
        private static int DeferredFillFail(ExcepInfo* info)
        {
            info->Scode = unchecked((int)0x800A9C68);
            return unchecked((int)0x80004005); // E_FAIL
        }

        private int InvokeImpl(
            int dispId,
            ushort flags,
            DispParams* parameters,
            NativeVariant* result,
            ExcepInfo* excepInfo,
            uint* puArgErr)
        {
            _onInvokeThread?.Invoke(Environment.CurrentManagedThreadId);
            NativeVariant* rgvarg = parameters is null ? null : (NativeVariant*)parameters->Args;
            uint count = parameters is null ? 0 : parameters->ArgCount;

            switch (dispId)
            {
                case 1: // CalcDbEcho(x)
                    {
                        if (count != 1) return HResults.DISP_E_BADPARAMCOUNT;
                        if (result is not null)
                        {
                            NativeVariant src = rgvarg[0];
                            if (src.Vt == (ushort)VarType.Bstr)
                            {
                                result->Vt = (ushort)VarType.Bstr;
                                result->Pointer = src.Pointer == 0 ? 0 : SysAllocString(Marshal.PtrToStringBSTR(src.Pointer));
                            }
                            else
                            {
                                *result = src;
                            }
                        }
                        return HResults.S_OK;
                    }
                case 2: // CalcDbOpt(Optional a, Optional b = 7)
                    {
                        if (count != 2) return HResults.DISP_E_BADPARAMCOUNT;
                        // Reversed DISPPARAMS: rgvarg[1] is a (logical 0), rgvarg[0] is b (logical 1).
                        NativeVariant a = rgvarg[1];
                        NativeVariant b = rgvarg[0];
                        bool isMissing = a.Vt == (ushort)VarType.Error && unchecked((int)a.Int64) == HostInvocation.DispEParamNotFound;
                        string typeName = (VarType)a.Vt switch
                        {
                            VarType.Error => "Error",
                            VarType.Null => "Null",
                            VarType.Empty => "Empty",
                            VarType.I4 => "Long",
                            VarType.Bstr => "String",
                            _ => ((VarType)a.Vt).ToString(),
                        };
                        int bVal = *(int*)&b.Int64;
                        if (result is not null)
                        {
                            result->Vt = (ushort)VarType.Bstr;
                            result->Pointer = SysAllocString($"{isMissing}|{typeName}|{bVal}");
                        }
                        return HResults.S_OK;
                    }
                case 3: // CalcDbDouble(Double x)
                    {
                        if (count != 1) return HResults.DISP_E_BADPARAMCOUNT;
                        if (rgvarg[0].Vt != (ushort)VarType.R8)
                        {
                            if (puArgErr is not null) *puArgErr = 0;
                            return HResults.DISP_E_TYPEMISMATCH;
                        }
                        if (result is not null)
                        {
                            result->Vt = (ushort)VarType.R8;
                            result->Double = rgvarg[0].Double * 2.0;
                        }
                        return HResults.S_OK;
                    }
                case 4: // CalcDbCheckArgs(a, b, c) — reports failing rgvarg index via *puArgErr!
                    {
                        if (count != 3) return HResults.DISP_E_BADPARAMCOUNT;
                        for (uint rg = 0; rg < count; rg++)
                        {
                            int val = *(int*)&rgvarg[rg].Int64;
                            if (val < 0)
                            {
                                if (puArgErr is not null) *puArgErr = rg;
                                return HResults.DISP_E_TYPEMISMATCH;
                            }
                        }
                        if (result is not null)
                        {
                            result->Vt = (ushort)VarType.I4;
                            *(int*)&result->Int64 = 1;
                        }
                        return HResults.S_OK;
                    }
                case 5: // MutatePair(ByRef a As Long, ByRef b As Long) As Variant (returns VT_BYREF|VT_BSTR)
                    {
                        if (count != 2) return HResults.DISP_E_BADPARAMCOUNT;
                        // Reversed DISPPARAMS: rgvarg[1] is a, rgvarg[0] is b.
                        NativeVariant argA = rgvarg[1];
                        NativeVariant argB = rgvarg[0];
                        if (argA.Vt != (ushort)(VarType.I4 | VarType.ByRef) || argB.Vt != (ushort)(VarType.I4 | VarType.ByRef))
                        {
                            return HResults.DISP_E_TYPEMISMATCH;
                        }
                        int* pA = (int*)argA.Pointer;
                        int* pB = (int*)argB.Pointer;
                        int beforeB = *pB;
                        *pA += 10;
                        int afterB = *pB;

                        OverwriteIndirectReturn($"{beforeB}->{afterB}");
                        if (result is not null)
                        {
                            result->Vt = (ushort)(VarType.Bstr | VarType.ByRef);
                            result->Pointer = (nint)_indirectReturnCell;
                        }
                        return HResults.S_OK;
                    }
                case 6: // FailDeferred(mode)
                    {
                        if (count != 1) return HResults.DISP_E_BADPARAMCOUNT;
                        int mode = *(int*)&rgvarg[0].Int64;
                        PublishErrorInfo("ComUdfHost", "Immediate IErrorInfo detail");
                        if (excepInfo is not null)
                        {
                            *excepInfo = default;
                            excepInfo->Scode = unchecked((int)0x800A9C68);
                            excepInfo->DeferredFillIn = mode == 1
                                ? (nint)(delegate* unmanaged<ExcepInfo*, int>)&DeferredFillSuccess
                                : (nint)(delegate* unmanaged<ExcepInfo*, int>)&DeferredFillFail;
                        }
                        return HResults.DISP_E_EXCEPTION;
                    }
                case 7: // ReentrantCallback(x)
                    {
                        ReentrantCallCount++;
                        _onReentrantCall?.Invoke();
                        if (result is not null)
                        {
                            result->Vt = (ushort)VarType.Bstr;
                            result->Pointer = SysAllocString("reentered");
                        }
                        return HResults.S_OK;
                    }
                case 8: // HostTag (PropertyGet)
                    {
                        if ((flags & 2) == 0) return HResults.DISP_E_MEMBERNOTFOUND;
                        if (result is not null)
                        {
                            result->Vt = (ushort)VarType.Bstr;
                            result->Pointer = SysAllocString("com-host-v1");
                        }
                        return HResults.S_OK;
                    }
                case 9: // HostSetting (PropertyPut with DISPID_PROPERTYPUT = -3)
                    {
                        if ((flags & 4) == 0 || count != 1 || parameters->NamedArgCount != 1)
                        {
                            return HResults.DISP_E_PARAMNOTFOUND;
                        }
                        int* named = (int*)parameters->NamedArgs;
                        if (named[0] != -3)
                        {
                            return HResults.DISP_E_PARAMNOTFOUND;
                        }
                        LastHostSetting = *(int*)&rgvarg[0].Int64;
                        return HResults.S_OK;
                    }
                case 10: // CalcDbEnvOk()
                    {
                        if (result is not null)
                        {
                            result->Vt = (ushort)VarType.Bool;
                            *(short*)&result->Int64 = -1;
                        }
                        return HResults.S_OK;
                    }
                case 11: // HostCounter (PropertyGet + PropertyPut)
                    {
                        if ((flags & 2) != 0)
                        {
                            if (result is not null)
                            {
                                result->Vt = (ushort)VarType.I4;
                                *(int*)&result->Int64 = HostCounterValue;
                            }
                            return HResults.S_OK;
                        }
                        if ((flags & 4) != 0 && count == 1 && parameters->NamedArgCount == 1
                            && ((int*)parameters->NamedArgs)[0] == -3)
                        {
                            HostCounterValue = *(int*)&rgvarg[0].Int64;
                            return HResults.S_OK;
                        }
                        return HResults.DISP_E_MEMBERNOTFOUND;
                    }
                case 12: // HostDouble(Double x)
                    {
                        if (count != 1) return HResults.DISP_E_BADPARAMCOUNT;
                        if (rgvarg[0].Vt != (ushort)VarType.R8)
                        {
                            if (puArgErr is not null) *puArgErr = 0;
                            return HResults.DISP_E_TYPEMISMATCH;
                        }
                        if (result is not null)
                        {
                            result->Vt = (ushort)VarType.R8;
                            result->Double = rgvarg[0].Double * 2.0;
                        }
                        return HResults.S_OK;
                    }
                case 13: // HostFilter(Long x)
                    {
                        if (count != 1) return HResults.DISP_E_BADPARAMCOUNT;
                        if (rgvarg[0].Vt != (ushort)VarType.I4)
                        {
                            if (puArgErr is not null) *puArgErr = 0;
                            return HResults.DISP_E_TYPEMISMATCH;
                        }
                        if (result is not null)
                        {
                            int v = *(int*)&rgvarg[0].Int64;
                            result->Vt = (ushort)VarType.I4;
                            *(int*)&result->Int64 = v > 1 ? 1 : 0;
                        }
                        return HResults.S_OK;
                    }
                default:
                    return HResults.DISP_E_MEMBERNOTFOUND;
            }
        }

        private static void PublishErrorInfo(string source, string description)
        {
            if (CreateErrorInfo(out nint cei) >= 0 && cei != 0)
            {
                try
                {
                    nint* vt = *(nint**)cei;
                    fixed (char* s = source)
                    {
                        ((delegate* unmanaged<nint, char*, int>)vt[4])(cei, s);
                    }
                    fixed (char* d = description)
                    {
                        ((delegate* unmanaged<nint, char*, int>)vt[5])(cei, d);
                    }
                    Guid iidErr = ComIids.IErrorInfo;
                    nint errInfo = 0;
                    if (((delegate* unmanaged<nint, Guid*, nint*, int>)vt[0])(cei, &iidErr, &errInfo) >= 0 && errInfo != 0)
                    {
                        _ = SetErrorInfo(0, errInfo);
                        _ = ReleaseCom(errInfo);
                    }
                }
                finally
                {
                    _ = ReleaseCom(cei);
                }
            }
        }
    }
}
