using System.Runtime.InteropServices;

using CalcDb.Com.Com;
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
/// Wave 108 Track 1 COM host-safety regression tests (<c>II-10</c> §§24–26, <c>W-06/host-extension</c>,
/// <c>F-93</c>/<c>F-94</c>, <c>BUG-CRB-017</c>):
/// <list type="bullet">
///   <item>One-shot <see cref="BoundExpression.Evaluate(IExpressionRow)"/> does not leak COM object refs in
///     <see cref="HostOperationScope"/>, and <see cref="ComHostExtensionSession.Dispose"/> releases retained
///     explicit-occurrence COM object receipts deterministically.</item>
///   <item><see cref="ComDispatchInvokerOwner"/> restores <c>VT_DECIMAL</c> before <see cref="ValueCapture"/> when a
///     COM callee writes a standard <c>DECIMAL</c> (<c>wReserved = 0</c>) through <c>VT_DECIMAL | VT_BYREF</c>.</item>
///   <item><see cref="ComDispatchInvokerOwner"/> refuses mixed <c>VT_VARIANT | VT_BYREF</c> and typed
///     <c>VT_T | VT_BYREF</c> aliasing on the same <see cref="ByRefAliasCell"/> before <c>IDispatch::Invoke</c>.</item>
///   <item><see cref="ComDispatchInvokerOwner"/> handles resolved named arguments, populates
///     <c>DISPPARAMS.rgdispidNamedArgs</c> for leading-named layouts, and refuses malformed named layouts cleanly.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave108ComHostSafetyTests
{
    private static readonly ExpressionContext QueryContext = new(
        1033,
        TextCompareMode.Database,
        DatabaseCollation.For(new TextSortOrder(0x0409, 0, 0)),
        ExpressionUse.Query);

    [Fact]
    public void ComHostExtensionSession_releases_retained_COM_objects_and_one_shot_Evaluate_leaves_zero_occurrences()
    {
        int finalReleases = 0;
        var hostCom = new SafetyDispatchHost(() => Interlocked.Increment(ref finalReleases));
        nint dispatch = 0;
        Assert.Equal(HResults.S_OK, hostCom.Publish(ComIids.IDispatch, &dispatch));
        try
        {
            using var session = new ComHostExtensionSession(HostExpressionRoute.OptInDnaHost);
            var meta = new ComDispatchMemberMetadata(
                DispId: SafetyDispatchHost.DispIdReturnTrackedObject,
                InvokeKind: InvokeKind.Method,
                MemberName: "GetTrackedObj",
                TypeInfoGuid: Guid.Empty,
                OptionalCount: 0,
                IsVariadic: false,
                ReturnVarType: VarType.Dispatch,
                ParameterNames: []);
            using var invokerOwner = new ComDispatchInvokerOwner(dispatch, meta, "SafetyHost");
            session.Registry.Register(new FunctionRegistration
            {
                CanonicalName = "GetTrackedObj",
                ProviderIdentity = "SafetyHost",
                SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
                ResultContract = new ResultContract(VarType.Dispatch, ResultAcquisitionMode.SnapshotReferent),
                PolicyCapabilityIdentity = "dna.host.safetyhost.gettrackedobj",
                InvokerOwner = invokerOwner,
            });
            session.PolicyPublisher.GrantCapability("dna.host.safetyhost.gettrackedobj");

            // 1. One-shot Evaluate returns VT_DISPATCH (IsObject = -1), retains 0 occurrences, and frees COM object on Dispose.
            {
                ExpressionProgram prog = ExpressionProgram.Compile("IsObject(GetTrackedObj())", new EmptySchema(), QueryContext, session.Context, out ExpressionFailure? bf)!;
                Assert.Null(bf);
                try
                {
                    using ExpressionEvaluator expr = prog.CreateEvaluator();
                    Assert.True(expr.Evaluate(EmptyRow.Instance), expr.LastFailure?.ToString());
                    Assert.Equal((ushort)VarType.I2, expr.Value.Vt);
                    Assert.Equal(-1, unchecked((short)expr.Value.Int64));
                    Assert.Equal(0, session.OperationScope.AcceptedOccurrenceCount);
                }
                finally
                {
                    _ = prog.ReleaseHostFunctions();
                }
            }
            Assert.Equal(1, Volatile.Read(ref finalReleases));

            // 2. Explicit occurrence retains one COM AddRef in OperationScope; ComHostExtensionSession.Dispose releases it.
            {
                ExpressionProgram prog = ExpressionProgram.Compile("GetTrackedObj()", new EmptySchema(), QueryContext, session.Context, out ExpressionFailure? bf)!;
                Assert.Null(bf);
                try
                {
                    using ExpressionEvaluator expr = prog.CreateEvaluator();
                    Assert.True(expr.Evaluate(EmptyRow.Instance, explicitInputOccurrence: 501), expr.LastFailure?.ToString());
                    Assert.Equal((ushort)VarType.Dispatch, expr.Value.Vt);
                    Assert.Equal(1, session.OperationScope.AcceptedOccurrenceCount);
                }
                finally
                {
                    _ = prog.ReleaseHostFunctions();
                }
            }
            // Still alive because OperationScope holds the accepted-occurrence clone for occurrence 501.
            Assert.Equal(1, Volatile.Read(ref finalReleases));

            session.Dispose();
            Assert.Equal(0, session.OperationScope.AcceptedOccurrenceCount);
            Assert.Equal(2, Volatile.Read(ref finalReleases));
        }
        finally
        {
            _ = Marshal.Release(dispatch);
        }
    }

    [Fact]
    public void ComDispatchInvokerOwner_restores_ByRef_Decimal_vt_after_COM_callee_clears_wReserved()
    {
        var hostCom = new SafetyDispatchHost();
        nint dispatch = 0;
        Assert.Equal(HResults.S_OK, hostCom.Publish(ComIids.IDispatch, &dispatch));
        try
        {
            var meta = new ComDispatchMemberMetadata(
                DispId: SafetyDispatchHost.DispIdMutateDecimal,
                InvokeKind: InvokeKind.Method,
                MemberName: "MutateDecimal",
                TypeInfoGuid: Guid.Empty,
                OptionalCount: 0,
                IsVariadic: false,
                ReturnVarType: VarType.I4,
                ParameterNames: ["amount"]);
            using var invokerOwner = new ComDispatchInvokerOwner(dispatch, meta, "SafetyHost");
            using var registry = new HostFunctionRegistry();
            FunctionDescriptor desc = registry.Register(new FunctionRegistration
            {
                CanonicalName = "MutateDecimal",
                ProviderIdentity = "SafetyHost",
                SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
                ArgumentContracts = [ArgumentContract.ByRefParameter("amount", 0, VarType.Decimal, ArgumentAliasPolicy.PreserveByRefAlias)],
                PolicyCapabilityIdentity = "dna.host.safetyhost.mutatedecimal",
                InvokerOwner = invokerOwner,
            });
            var publisher = new SandboxPolicyPublisher(SandboxPolicy.CreateOptInDnaHost(["dna.host.safetyhost.mutatedecimal"]));
            using var scope = new HostOperationScope();
            using var decCell = new ByRefAliasCell(1, "amt", VarType.Decimal, OwnedVariant.FromDecimal(DecimalValue.FromDecimal(1.5m)));

            using HostInvocationOutcome outcome = HostInvocation.PrepareAndExecute(
                desc,
                registry,
                publisher,
                scope,
                [HostCallInput.Alias(decCell, 1)],
                HostExpressionRoute.OptInDnaHost,
                1033);

            Assert.True(outcome.Succeeded, outcome.Failure?.ToString());
            Assert.Equal(1, hostCom.InvokeCount);
            Assert.Equal(VarType.Decimal, decCell.CurrentValue.Type);
            Assert.Equal(123456789.0125m, OwnedVariant.ReadDecimal(*decCell.CurrentValue.Pointer).ToDecimal());
            Assert.Equal(1, decCell.WriteCount);

            // Gate 4 Major #2 regression: COM callee writes pointer-bearing VARTYPE (VT_BSTR=8) into DECIMAL.wReserved
            // with bogus Lo64 pointer bits and fails Invoke — finally must restore VT_DECIMAL before VariantClear!
            var failMeta = new ComDispatchMemberMetadata(
                DispId: SafetyDispatchHost.DispIdFailCorruptDecimal,
                InvokeKind: InvokeKind.Method,
                MemberName: "FailCorruptDecimal",
                TypeInfoGuid: Guid.Empty,
                OptionalCount: 0,
                IsVariadic: false,
                ReturnVarType: VarType.I4,
                ParameterNames: ["amount"]);
            using var failInvoker = new ComDispatchInvokerOwner(dispatch, failMeta, "SafetyHost");
            FunctionDescriptor failDesc = registry.Register(new FunctionRegistration
            {
                CanonicalName = "FailCorruptDecimal",
                ProviderIdentity = "SafetyHost",
                SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
                ArgumentContracts = [ArgumentContract.ByRefParameter("amount", 0, VarType.Decimal, ArgumentAliasPolicy.PreserveByRefAlias)],
                PolicyCapabilityIdentity = "dna.host.safetyhost.mutatedecimal",
                InvokerOwner = failInvoker,
            });
            using HostInvocationOutcome failOutcome = HostInvocation.PrepareAndExecute(
                failDesc,
                registry,
                publisher,
                scope,
                [HostCallInput.Alias(decCell, 2)],
                HostExpressionRoute.OptInDnaHost,
                1033);
            Assert.False(failOutcome.Succeeded);
            Assert.NotNull(failOutcome.Failure);
            // Original alias cell value stays intact because Invoke failed before writeback.
            Assert.Equal(123456789.0125m, OwnedVariant.ReadDecimal(*decCell.CurrentValue.Pointer).ToDecimal());
        }
        finally
        {
            _ = Marshal.Release(dispatch);
        }
    }

    [Fact]
    public void ComDispatchInvokerOwner_refuses_mixed_ByRefAliasCell_aliasing_before_COM_Invoke()
    {
        var hostCom = new SafetyDispatchHost();
        nint dispatch = 0;
        Assert.Equal(HResults.S_OK, hostCom.Publish(ComIids.IDispatch, &dispatch));
        try
        {
            var meta = new ComDispatchMemberMetadata(
                DispId: SafetyDispatchHost.DispIdEchoSum,
                InvokeKind: InvokeKind.Method,
                MemberName: "MixedAlias",
                TypeInfoGuid: Guid.Empty,
                OptionalCount: 0,
                IsVariadic: false,
                ReturnVarType: VarType.I4,
                ParameterNames: ["v", "n"]);
            using var invokerOwner = new ComDispatchInvokerOwner(dispatch, meta, "SafetyHost");
            using var registry = new HostFunctionRegistry();
            FunctionDescriptor desc = registry.Register(new FunctionRegistration
            {
                CanonicalName = "MixedAlias",
                ProviderIdentity = "SafetyHost",
                SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
                ArgumentContracts =
                [
                    ArgumentContract.ByRefParameter("v", 0, VarType.Variant, ArgumentAliasPolicy.PreserveByRefAlias),
                    ArgumentContract.ByRefParameter("n", 1, VarType.I4, ArgumentAliasPolicy.PreserveByRefAlias),
                ],
                PolicyCapabilityIdentity = "dna.host.safetyhost.mixedalias",
                InvokerOwner = invokerOwner,
            });
            var publisher = new SandboxPolicyPublisher(SandboxPolicy.CreateOptInDnaHost(["dna.host.safetyhost.mixedalias"]));
            using var scope = new HostOperationScope();
            using var sharedCell = new ByRefAliasCell(1, "x", VarType.I4, OwnedVariant.FromInt32(5));

            // 1. Through HostInvocation.PrepareAndExecute: refused before COM Invoke.
            using HostInvocationOutcome outcome = HostInvocation.PrepareAndExecute(
                desc,
                registry,
                publisher,
                scope,
                [HostCallInput.Alias(sharedCell, 1), HostCallInput.Alias(sharedCell, 2)],
                HostExpressionRoute.OptInDnaHost,
                1033);
            Assert.False(outcome.Succeeded);
            Assert.Equal(ExternalEntryState.NotEntered, outcome.EntryState);
            Assert.Equal("NotModelled.IncompatibleByRefAlias", outcome.Failure!.NotModelled);
            Assert.Equal(0, hostCom.InvokeCount);

            // 2. Direct ComDispatchInvokerOwner.Invoke defense-in-depth: also refuses before IDispatch::Invoke.
            using var attempt = new InvocationAttempt(scope, 1, 1, 0, desc, HostExpressionRoute.OptInDnaHost);
            using var arg0 = CallFrameArgument.Create(0, 1, 1, "v", desc.ArgumentContracts[0], CallFrameArgumentKind.ByRefAliasGroup, null, sharedCell, CaptureBranch.NoForeignCode, wasCoerced: false);
            using var arg1 = CallFrameArgument.Create(1, 0, 2, "n", desc.ArgumentContracts[1], CallFrameArgumentKind.ByRefAliasGroup, null, sharedCell, CaptureBranch.NoForeignCode, wasCoerced: false);
            HostInvokeOutcome direct = invokerOwner.Invoke(new HostInvokeRequest
            {
                InvocationId = attempt.InvocationId,
                FunctionIdentity = desc.FunctionIdentity,
                InvokedName = desc.CanonicalName,
                MemberKind = HostMemberKind.Function,
                Route = HostExpressionRoute.OptInDnaHost,
                Lcid = 1033,
                Arguments = [arg0, arg1],
                Attempt = attempt,
            });
            Assert.False(direct.Succeeded);
            Assert.Equal(ExternalEntryState.NotEntered, direct.EntryState);
            Assert.Equal("NotModelled.IncompatibleByRefAlias", direct.MappedFailure!.NotModelled);
            Assert.Equal(0, hostCom.InvokeCount);
        }
        finally
        {
            _ = Marshal.Release(dispatch);
        }
    }

    [Fact]
    public void ComDispatchInvokerOwner_handles_resolved_named_args_populates_rgdispidNamedArgs_and_refuses_malformed_layouts()
    {
        var hostCom = new SafetyDispatchHost();
        nint dispatch = 0;
        Assert.Equal(HResults.S_OK, hostCom.Publish(ComIids.IDispatch, &dispatch));
        try
        {
            var meta = new ComDispatchMemberMetadata(
                DispId: SafetyDispatchHost.DispIdInspectNamed,
                InvokeKind: InvokeKind.Method,
                MemberName: "InspectNamed",
                TypeInfoGuid: Guid.Empty,
                OptionalCount: 2,
                IsVariadic: false,
                ReturnVarType: VarType.Bstr,
                ParameterNames: ["a", "b", "c"]);
            using var invokerOwner = new ComDispatchInvokerOwner(dispatch, meta, "SafetyHost");
            using var registry = new HostFunctionRegistry();
            FunctionDescriptor desc = registry.Register(new FunctionRegistration
            {
                CanonicalName = "InspectNamed",
                ProviderIdentity = "SafetyHost",
                SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
                ArgumentContracts =
                [
                    ArgumentContract.ByValTyped("a", 0, VarType.I4),
                    ArgumentContract.OptionalTyped("b", 1, VarType.I4, 20),
                    ArgumentContract.OptionalTyped("c", 2, VarType.I4, 30),
                ],
                PolicyCapabilityIdentity = "dna.host.safetyhost.inspectnamed",
                InvokerOwner = invokerOwner,
            });
            var publisher = new SandboxPolicyPublisher(SandboxPolicy.CreateOptInDnaHost(["dna.host.safetyhost.inspectnamed"]));
            using var scope = new HostOperationScope();

            // 1. Named args via HostInvocation.PrepareAndExecute (a=1, c:=99) resolve into complete reversed positional rgvarg [99, 20, 1].
            using (HostInvocationOutcome resolved = HostInvocation.PrepareAndExecute(
                desc, registry, publisher, scope,
                [
                    HostCallInput.Value(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 }, 10),
                    HostCallInput.Value(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 99 }, 20, isNamed: true, namedDispid: 2),
                ],
                HostExpressionRoute.OptInDnaHost, 1033))
            {
                Assert.True(resolved.Succeeded, resolved.Failure?.ToString());
                Assert.Equal("cArgs=3;cNamed=0;vals=99,20,1;ids=", Marshal.PtrToStringBSTR(resolved.Value!.Pointer->Pointer));
            }

            // 2. Leading-named DISPPARAMS layout populates rgdispidNamedArgs and cNamedArgs accurately.
            using (var attempt = new InvocationAttempt(scope, 1, 1, 0, desc, HostExpressionRoute.OptInDnaHost))
            using (var named0 = CallFrameArgument.Create(2, 0, 1, "c", desc.ArgumentContracts[2], CallFrameArgumentKind.Scalar, OwnedVariant.FromInt32(99), null, CaptureBranch.NoForeignCode, false, isNamed: true, namedDispid: 102))
            using (var named1 = CallFrameArgument.Create(1, 1, 2, "b", desc.ArgumentContracts[1], CallFrameArgumentKind.Scalar, OwnedVariant.FromInt32(20), null, CaptureBranch.NoForeignCode, false, isNamed: true, namedDispid: 101))
            using (var pos2 = CallFrameArgument.Create(0, 2, 3, "a", desc.ArgumentContracts[0], CallFrameArgumentKind.Scalar, OwnedVariant.FromInt32(1), null, CaptureBranch.NoForeignCode, false, isNamed: false, namedDispid: null))
            {
                HostInvokeOutcome leadNamed = invokerOwner.Invoke(new HostInvokeRequest
                {
                    InvocationId = attempt.InvocationId,
                    FunctionIdentity = desc.FunctionIdentity,
                    InvokedName = desc.CanonicalName,
                    MemberKind = HostMemberKind.Function,
                    Route = HostExpressionRoute.OptInDnaHost,
                    Lcid = 1033,
                    Arguments = [named0, named1, pos2],
                    Attempt = attempt,
                });
                using (leadNamed.ReturnValue)
                {
                    Assert.True(leadNamed.Succeeded, leadNamed.MappedFailure?.ToString());
                    Assert.Equal("cArgs=3;cNamed=2;vals=99,20,1;ids=102,101", Marshal.PtrToStringBSTR(leadNamed.ReturnValue!.Pointer->Pointer));
                }
            }

            // 3. Non-leading named slot (slot 1 when cNamed=1) refuses deterministically as NotModelled.NamedHostArguments.
            int countBeforeBad = hostCom.InvokeCount;
            using (var attempt = new InvocationAttempt(scope, 2, 2, 0, desc, HostExpressionRoute.OptInDnaHost))
            using (var posSlot0 = CallFrameArgument.Create(0, 0, 1, "a", desc.ArgumentContracts[0], CallFrameArgumentKind.Scalar, OwnedVariant.FromInt32(1), null, CaptureBranch.NoForeignCode, false, isNamed: false, namedDispid: null))
            using (var badNamedSlot1 = CallFrameArgument.Create(2, 1, 2, "c", desc.ArgumentContracts[2], CallFrameArgumentKind.Scalar, OwnedVariant.FromInt32(99), null, CaptureBranch.NoForeignCode, false, isNamed: true, namedDispid: 102))
            {
                HostInvokeOutcome bad = invokerOwner.Invoke(new HostInvokeRequest
                {
                    InvocationId = attempt.InvocationId,
                    FunctionIdentity = desc.FunctionIdentity,
                    InvokedName = desc.CanonicalName,
                    MemberKind = HostMemberKind.Function,
                    Route = HostExpressionRoute.OptInDnaHost,
                    Lcid = 1033,
                    Arguments = [posSlot0, badNamedSlot1],
                    Attempt = attempt,
                });
                Assert.False(bad.Succeeded);
                Assert.Equal(ExternalEntryState.NotEntered, bad.EntryState);
                Assert.Equal("NotModelled.NamedHostArguments", bad.MappedFailure!.NotModelled);
            }
            Assert.Equal(countBeforeBad, hostCom.InvokeCount);
        }
        finally
        {
            _ = Marshal.Release(dispatch);
        }
    }

    [Fact]
    public void HostOperationScope_occurrence_replay_runs_COM_AddRef_outside_sync_lock_safely_on_reentrant_clear()
    {
        int finalReleases = 0;
        bool clearOnNextAddRef = false;
        bool reenteredClear = false;
        HostOperationScope? activeScope = null;
        var hostCom = new SafetyDispatchHost(
            onTrackedFinalRelease: () => Interlocked.Increment(ref finalReleases),
            onTrackedAddRef: () =>
            {
                // During TryGetAcceptedOccurrence replay, COM VariantCopy calls IUnknown::AddRef;
                // reenter activeScope.ClearAcceptedOccurrences()! Atomic ref-counting on AcceptedOccurrenceRecord must keep
                // the prototype alive until the replay clone finishes and release it cleanly afterward without deadlock/UAF.
                if (clearOnNextAddRef)
                {
                    clearOnNextAddRef = false;
                    reenteredClear = true;
                    activeScope?.ClearAcceptedOccurrences();
                }
            });
        nint dispatch = 0;
        Assert.Equal(HResults.S_OK, hostCom.Publish(ComIids.IDispatch, &dispatch));
        try
        {
            using var session = new ComHostExtensionSession(HostExpressionRoute.OptInDnaHost);
            activeScope = session.OperationScope;
            var meta = new ComDispatchMemberMetadata(
                DispId: SafetyDispatchHost.DispIdReturnTrackedObject,
                InvokeKind: InvokeKind.Method,
                MemberName: "GetTrackedObj",
                TypeInfoGuid: Guid.Empty,
                OptionalCount: 0,
                IsVariadic: false,
                ReturnVarType: VarType.Dispatch,
                ParameterNames: []);
            using var invokerOwner = new ComDispatchInvokerOwner(dispatch, meta, "SafetyHost");
            session.Registry.Register(new FunctionRegistration
            {
                CanonicalName = "GetTrackedObj",
                ProviderIdentity = "SafetyHost",
                SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
                ResultContract = new ResultContract(VarType.Dispatch, ResultAcquisitionMode.SnapshotReferent),
                PolicyCapabilityIdentity = "dna.host.safetyhost.gettrackedobj",
                InvokerOwner = invokerOwner,
            });
            session.PolicyPublisher.GrantCapability("dna.host.safetyhost.gettrackedobj");

            {
                ExpressionProgram prog = ExpressionProgram.Compile("GetTrackedObj()", new EmptySchema(), QueryContext, session.Context, out ExpressionFailure? bf)!;
                Assert.Null(bf);
                try
                {
                    using ExpressionEvaluator expr = prog.CreateEvaluator();
                    Assert.True(expr.Evaluate(EmptyRow.Instance, explicitInputOccurrence: 801), expr.LastFailure?.ToString());
                    Assert.Equal(1, hostCom.InvokeCount);
                    Assert.Equal(1, session.OperationScope.AcceptedOccurrenceCount);

                    // Replay occurrence 801: triggers reentrant ClearAcceptedOccurrences() inside COM AddRef outside _sync!
                    clearOnNextAddRef = true;
                    Assert.True(expr.Evaluate(EmptyRow.Instance, explicitInputOccurrence: 801), expr.LastFailure?.ToString());
                    Assert.True(reenteredClear);
                    Assert.Equal(1, hostCom.InvokeCount); // Replayed, not re-invoked.
                    Assert.Equal((ushort)VarType.Dispatch, expr.Value.Vt);
                    Assert.Equal(0, session.OperationScope.AcceptedOccurrenceCount);
                    Assert.Equal(0, Volatile.Read(ref finalReleases)); // Replayed result still alive on stack slot 0.
                }
                finally
                {
                    _ = prog.ReleaseHostFunctions();
                }
            }
            // Disposing ExpressionEvaluator releases the replayed result; final COM release reaches 1 cleanly.
            Assert.Equal(1, Volatile.Read(ref finalReleases));
        }
        finally
        {
            _ = Marshal.Release(dispatch);
        }
    }

    // -------------------------------------------------------------------------
    // Test COM doubles
    // -------------------------------------------------------------------------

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

    private sealed class TrackedDispatchObject(Action onFinalRelease, Action? onAddRef = null) : ComObject(DispatchVtable)
    {
        private static readonly nint DispatchVtable = BuildMinimalDispatchVtable();

        protected override int HeadFor(in Guid iid) => iid == ComIids.IDispatch ? 0 : -1;

        protected override void OnFinalRelease()
        {
            onFinalRelease();
            base.OnFinalRelease();
        }

        private static nint BuildMinimalDispatchVtable()
        {
            nint* table = (nint*)NativeMemory.AllocZeroed(7, (nuint)sizeof(nint));
            table[0] = DualEntries.QueryInterfaceEntry;
            table[1] = (nint)(delegate* unmanaged<nint, uint>)&TrackedAddRef;
            table[2] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.Release;
            table[3] = (nint)(delegate* unmanaged<nint, uint*, int>)&NotImplCount;
            table[4] = (nint)(delegate* unmanaged<nint, uint, uint, nint*, int>)&NotImplTypeInfo;
            table[5] = (nint)(delegate* unmanaged<nint, Guid*, char**, uint, uint, int*, int>)&NotImplNames;
            table[6] = (nint)(delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)&NotImplInvoke;
            return (nint)table;
        }

        [UnmanagedCallersOnly]
        private static uint TrackedAddRef(nint self)
        {
            delegate* unmanaged<nint, uint> baseAddRef = &DualEntries.AddRef;
            uint rc = baseAddRef(self);
            Recover<TrackedDispatchObject>(self).InvokeOnAddRef();
            return rc;
        }

        private void InvokeOnAddRef() => onAddRef?.Invoke();

        [UnmanagedCallersOnly]
        private static int NotImplCount(nint self, uint* count) { *count = 0; return HResults.S_OK; }

        [UnmanagedCallersOnly]
        private static int NotImplTypeInfo(nint self, uint i, uint lcid, nint* ti) => HResults.E_NOTIMPL;

        [UnmanagedCallersOnly]
        private static int NotImplNames(nint self, Guid* iid, char** names, uint count, uint lcid, int* ids) => HResults.E_NOTIMPL;

        [UnmanagedCallersOnly]
        private static int NotImplInvoke(nint self, int dispId, Guid* iid, uint lcid, ushort flags, DispParams* p, NativeVariant* r, ExcepInfo* e, uint* a) => HResults.E_NOTIMPL;
    }

    private sealed class SafetyDispatchHost(Action? onTrackedFinalRelease = null, Action? onTrackedAddRef = null) : ComObject(DispatchVtable)
    {
        public const int DispIdReturnTrackedObject = 1;
        public const int DispIdMutateDecimal = 2;
        public const int DispIdEchoSum = 3;
        public const int DispIdInspectNamed = 4;
        public const int DispIdFailCorruptDecimal = 5;

        private static readonly nint DispatchVtable = BuildDispatchVtable();

        public int InvokeCount { get; private set; }

        protected override int HeadFor(in Guid iid) => iid == ComIids.IDispatch ? 0 : -1;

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
        private static int GetTypeInfoCountEntry(nint self, uint* count) { *count = 0; return HResults.S_OK; }

        [UnmanagedCallersOnly]
        private static int GetTypeInfoEntry(nint self, uint i, uint lcid, nint* ti) => HResults.E_NOTIMPL;

        [UnmanagedCallersOnly]
        private static int GetIDsOfNamesEntry(nint self, Guid* iid, char** names, uint count, uint lcid, int* ids) => HResults.E_NOTIMPL;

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
            return Recover<SafetyDispatchHost>(self).InvokeImpl(dispId, parameters, result);
        }

        private int InvokeImpl(int dispId, DispParams* parameters, NativeVariant* result)
        {
            InvokeCount++;
            switch (dispId)
            {
                case DispIdReturnTrackedObject:
                    {
                        var tracked = new TrackedDispatchObject(onTrackedFinalRelease ?? (() => { }), onTrackedAddRef);
                        nint objPtr = 0;
                        int hr = tracked.Publish(ComIids.IDispatch, &objPtr);
                        if (hr < 0)
                        {
                            return hr;
                        }
                        if (result != null)
                        {
                            result->Vt = (ushort)VarType.Dispatch;
                            result->Pointer = objPtr;
                        }
                        else
                        {
                            _ = Marshal.Release(objPtr);
                        }
                        return HResults.S_OK;
                    }
                case DispIdMutateDecimal:
                    {
                        if (parameters is null || parameters->ArgCount != 1)
                        {
                            return HResults.DISP_E_BADPARAMCOUNT;
                        }
                        NativeVariant* arg = (NativeVariant*)parameters->Args;
                        if (arg->Vt != (ushort)(VarType.Decimal | VarType.ByRef) || arg->Pointer == 0)
                        {
                            return HResults.DISP_E_TYPEMISMATCH;
                        }
                        // Simulate a standard COM callee writing a DECIMAL with wReserved = 0 at offset 0.
                        NativeVariant rawDec = default;
                        DecimalValue next = DecimalValue.FromDecimal(123456789.0125m);
                        rawDec.Vt = 0; // wReserved = 0!
                        rawDec.Reserved1 = (ushort)(next.Scale | (next.Negative ? 0x8000 : 0));
                        *(uint*)&rawDec.Reserved2 = next.High32;
                        rawDec.Int64 = unchecked((long)next.Low64);
                        *(NativeVariant*)arg->Pointer = rawDec;

                        if (result != null)
                        {
                            result->Vt = (ushort)VarType.I4;
                            result->Int64 = 1;
                        }
                        return HResults.S_OK;
                    }
                case DispIdFailCorruptDecimal:
                    {
                        if (parameters is null || parameters->ArgCount != 1)
                        {
                            return HResults.DISP_E_BADPARAMCOUNT;
                        }
                        NativeVariant* arg = (NativeVariant*)parameters->Args;
                        if (arg->Vt != (ushort)(VarType.Decimal | VarType.ByRef) || arg->Pointer == 0)
                        {
                            return HResults.DISP_E_TYPEMISMATCH;
                        }
                        // Write a pointer-bearing VARTYPE (VT_BSTR = 8) into DECIMAL.wReserved with bogus Lo64 pointer bits,
                        // then fail Invoke: InvokeCore.finally must restore VT_DECIMAL before VariantClear.
                        NativeVariant poisoned = default;
                        poisoned.Vt = (ushort)VarType.Bstr;
                        poisoned.Int64 = 0x00000000DEADBEEF;
                        *(NativeVariant*)arg->Pointer = poisoned;
                        return HResults.E_UNEXPECTED;
                    }
                case DispIdInspectNamed:
                    {
                        if (parameters is null)
                        {
                            return HResults.E_INVALIDARG;
                        }
                        var vals = new List<int>((int)parameters->ArgCount);
                        NativeVariant* rgvarg = (NativeVariant*)parameters->Args;
                        for (int i = 0; i < (int)parameters->ArgCount; i++)
                        {
                            vals.Add((int)rgvarg[i].Int64);
                        }
                        var ids = new List<int>((int)parameters->NamedArgCount);
                        int* rgdispid = (int*)parameters->NamedArgs;
                        for (int i = 0; i < (int)parameters->NamedArgCount; i++)
                        {
                            ids.Add(rgdispid[i]);
                        }
                        string summary = $"cArgs={parameters->ArgCount};cNamed={parameters->NamedArgCount};vals={string.Join(',', vals)};ids={string.Join(',', ids)}";
                        if (result != null)
                        {
                            result->Vt = (ushort)VarType.Bstr;
                            result->Pointer = Marshal.StringToBSTR(summary);
                        }
                        return HResults.S_OK;
                    }
                default:
                    return HResults.DISP_E_MEMBERNOTFOUND;
            }
        }
    }
}
