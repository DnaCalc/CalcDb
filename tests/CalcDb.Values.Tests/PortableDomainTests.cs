using CalcDb.Foundation;

namespace CalcDb.Values.Tests;

/// <summary>
/// W-02/portable-domain (9c5z, II-14 §§1–4, F-158, F-160, T-PLAT-01..03, T-INT-42/43/46/56/57):
/// target ABI declaration checks (WindowsX64, Wasm32Ilp32, PortableNativeLp64), cross-domain pointer/vtable slot
/// guards, stepwise bootstrap with shared-cell probing and rollback, execution policy and granular storage profiles.
/// </summary>
public sealed class PortableDomainTests
{
    private static readonly AllocatorDomainDescriptor WasmAllocators = new(
        "wasm-bstr-alloc",
        "wasm-safearray-alloc",
        "wasm-taskmem-alloc",
        "wasm-internal-alloc");

    private static StorageProfileDescriptor CreateBrokerStorageProfile(
        ByteTransferSemantics transfers = ByteTransferSemantics.PositionedReadWriteWithProvedPrefix,
        LockAdmissionSemantics lockAdmission = LockAdmissionSemantics.BrowserExclusiveSyncHandle,
        IncarnationIdentitySemantics incarnation = IncarnationIdentitySemantics.CanonicalEntryKeyAndSessionIncarnation) => new()
    {
        RouteKind = StorageRouteKind.BrokerOwnedHandle,
        ByteTransfers = transfers,
        LockAdmission = lockAdmission,
        IncarnationIdentity = incarnation,
        Enumeration = NamespaceEnumerationSemantics.DynamicNamespaceEnumeration,
        Updates = UpdateMutationSemantics.CreateAndInPlaceWrite,
        TransactionScope = TransactionScopeSemantics.SingleDomainLocalLockersOnly,
        ObservedDurability = ObservedDurabilitySemantics.ExplicitFlushAttemptsDeviceTransfer,
        SupportsTruncate = true,
        EvidenceProvenance = "Synthetic W-02/portable-domain capability fixture (pending R-WASM-1).",
    };

    private static StorageProfileDescriptor CreatePrestagedStorageProfile() => new()
    {
        RouteKind = StorageRouteKind.PrestagedDirectOnly,
        ByteTransfers = ByteTransferSemantics.PositionedReadWriteConservative,
        LockAdmission = LockAdmissionSemantics.BrowserExclusiveSyncHandle,
        IncarnationIdentity = IncarnationIdentitySemantics.CanonicalEntryKeyAndSessionIncarnation,
        Enumeration = NamespaceEnumerationSemantics.FixedPrestagedSetOnly,
        Updates = UpdateMutationSemantics.InPlacePositionedWrite,
        TransactionScope = TransactionScopeSemantics.SingleDomainLocalLockersOnly,
        ObservedDurability = ObservedDurabilitySemantics.ExplicitFlushAttemptsDeviceTransfer,
        SupportsTruncate = true,
        EvidenceProvenance = "Prestaged no-SAB feasibility profile (II-14 §4).",
    };

    private static BrowserExecutionProfile CreateQualifiedBrowserExecutionProfile() => new()
    {
        CallerWorkerId = "caller-worker-1",
        LifecycleSupervisorId = "ui-supervisor-window",
        StorageBrokerId = "vfs-broker-worker-1",
        StorageBrokerCanInvokeRuntime = false,
        SuspensionPolicy = SuspensionPolicy.BlockedCallerLocal,
        IsPrestagedOnly = false,
        DefaultDatabaseRoute = StorageRouteKind.BrokerOwnedHandle,
    };

    private static BrowserDeploymentPlan CreateWasmPlan(
        BrowserExecutionProfile? executionProfile = null,
        StorageProfileDescriptor? storageProfile = null,
        TargetDeclaration? expectedTarget = null,
        TargetDeclaration? actualTarget = null,
        string memoryDomain = "wasm-mem-A",
        string callDomain = "wasm-table-A") => new()
    {
        TargetKind = DeploymentTargetKind.Wasm32Browser,
        ExpectedTarget = expectedTarget ?? TargetDeclarations.Wasm32Ilp32,
        ActualTarget = actualTarget ?? TargetDeclarations.Wasm32Ilp32,
        MemoryDomain = new MemoryDomainId(memoryDomain),
        CallDomain = new CallDomainId(callDomain),
        Allocators = WasmAllocators,
        RuntimeOwner = new RuntimeOwnerId("calcvba-wasm32-runtime"),
        ExecutionProfile = executionProfile ?? CreateQualifiedBrowserExecutionProfile(),
        StorageProfile = storageProfile ?? CreateBrokerStorageProfile(),
        Origin = "https://calcdb.local",
        RequiredHostServices = ["foundation-alloc", "type-info", "vfs-broker"],
    };

    // -------------------------------------------------------------------------
    // Target declarations & TargetDeclarationValidator (T-PLAT-01, T-INT-02/56/57)
    // -------------------------------------------------------------------------

    [Fact]
    public void WindowsX64_declaration_remains_unchanged_and_all_published_targets_self_validate()
    {
        TargetDeclaration x64 = TargetDeclarations.WindowsX64;
        Assert.Equal("windows-x64", x64.Target);
        Assert.Equal(8, x64.PointerSize);
        Assert.Equal(24, x64.Variant.Size);
        Assert.Equal(8, x64.Variant.Alignment);
        Assert.Equal(24, x64.Variant.ArrayStride);
        Assert.Equal(0, x64.Variant.TagOffset);
        Assert.Equal(2, x64.Variant.TagSize);
        Assert.Equal([2, 4, 6], x64.Variant.ReservedWordOffsets);
        Assert.Equal(8, x64.Variant.PayloadOffset);
        Assert.Equal(8, x64.Variant.RecordPointer0Offset);
        Assert.Equal(16, x64.Variant.RecordPointer1Offset);
        Assert.Equal(new DecimalLayout(16, 2, 3, 4, 8, 0x80, 28), x64.Decimal);
        Assert.Equal(new BstrLayout(4, -4, true, 2), x64.Bstr);
        Assert.Equal(new SafeArrayLayout(0, 2, 4, 8, 16, 24, 8, 0, 4, true, 24), x64.SafeArray);
        Assert.Equal(5, x64.Allocators.Count);

        Assert.Equal(3, TargetDeclarations.All.Count);
        foreach (TargetDeclaration declaration in TargetDeclarations.All)
        {
            TargetCompatibilityResult self = TargetDeclarationValidator.ValidateCompatibility(declaration, declaration);
            Assert.True(self.IsCompatible, string.Join("; ", self.Mismatches));
        }
    }

    [Fact]
    public void Wasm32Ilp32_and_PortableNativeLp64_declare_expected_layouts_and_honest_verification()
    {
        TargetDeclaration wasm = TargetDeclarations.Wasm32Ilp32;
        Assert.Equal("wasm32-ilp32", wasm.Target);
        Assert.Equal(4, wasm.PointerSize);
        Assert.Equal(16, wasm.Variant.Size);
        Assert.Equal(8, wasm.Variant.Alignment);
        Assert.Equal(16, wasm.Variant.ArrayStride);
        Assert.Equal(8, wasm.Variant.PayloadOffset);
        Assert.Equal(8, wasm.Variant.RecordPointer0Offset);
        Assert.Equal(12, wasm.Variant.RecordPointer1Offset);
        Assert.Equal(0, wasm.Decimal.ScaleOffset - 2);
        Assert.Equal(12, wasm.SafeArray.DataOffset);
        Assert.Equal(16, wasm.SafeArray.BoundsOffset);
        Assert.Equal(16, wasm.SafeArray.VariantElementSize);
        Assert.True(wasm.SafeArray.BoundsInReverseOfApiOrder);
        Assert.Contains("ILP32", wasm.Verification, StringComparison.Ordinal);
        Assert.Contains("pending", wasm.Verification, StringComparison.OrdinalIgnoreCase);

        TargetDeclaration lp64 = TargetDeclarations.PortableNativeLp64;
        Assert.Equal("portable-native-lp64", lp64.Target);
        Assert.Equal(8, lp64.PointerSize);
        Assert.Equal(24, lp64.Variant.Size);
        Assert.Equal(16, lp64.SafeArray.DataOffset);
        Assert.Equal(24, lp64.SafeArray.BoundsOffset);
        Assert.Equal(24, lp64.SafeArray.VariantElementSize);
        Assert.Contains("LP64", lp64.Verification, StringComparison.Ordinal);
        Assert.Contains("pending", lp64.Verification, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TargetDeclarationValidator_rejects_cross_target_and_synthetic_abi_mismatches()
    {
        TargetCompatibilityResult x64VsWasm = TargetDeclarationValidator.ValidateCompatibility(
            TargetDeclarations.WindowsX64,
            TargetDeclarations.Wasm32Ilp32);
        Assert.False(x64VsWasm.IsCompatible);
        Assert.Contains(x64VsWasm.Mismatches, m => m.Field == "PointerSize");
        Assert.Contains(x64VsWasm.Mismatches, m => m.Field == "Variant.Size");
        Assert.Contains(x64VsWasm.Mismatches, m => m.Field == "SafeArray.DataOffset");

        // PortableNativeLp64 shares x64 sizes/offsets, yet calling convention and allocator domains still differ (II-13 §6).
        TargetCompatibilityResult x64VsLp64 = TargetDeclarationValidator.ValidateCompatibility(
            TargetDeclarations.WindowsX64,
            TargetDeclarations.PortableNativeLp64);
        Assert.False(x64VsLp64.IsCompatible);
        Assert.Contains(x64VsLp64.Mismatches, m => m.Field == "CallingConvention");
        Assert.Contains(x64VsLp64.Mismatches, m => m.Field == "Allocators[BSTR]");

        // Synthetic 16-byte stride on Windows x64 + Decimal/BSTR/SafeArray/Allocator damage.
        TargetDeclaration damaged = TargetDeclarations.WindowsX64 with
        {
            Variant = TargetDeclarations.WindowsX64.Variant with { ArrayStride = 16 },
            Decimal = TargetDeclarations.WindowsX64.Decimal with { ScaleOffset = 4 },
            Bstr = TargetDeclarations.WindowsX64.Bstr with { LengthIsBytes = false },
            SafeArray = TargetDeclarations.WindowsX64.SafeArray with { BoundsInReverseOfApiOrder = false, VariantElementSize = 16 },
            Allocators =
            [
                new AllocatorPair("BSTR", "SysAllocString", "CoTaskMemFree"),
                new AllocatorPair("SAFEARRAY", "SafeArrayCreate, SafeArrayCopy", "SafeArrayDestroy"),
            ],
        };

        TargetCompatibilityResult damagedResult = TargetDeclarationValidator.ValidateCompatibility(TargetDeclarations.WindowsX64, damaged);
        Assert.False(damagedResult.IsCompatible);
        Assert.Contains(damagedResult.Mismatches, m => m.Field == "Variant.ArrayStride");
        Assert.Contains(damagedResult.Mismatches, m => m.Field == "Decimal.ScaleOffset");
        Assert.Contains(damagedResult.Mismatches, m => m.Field == "Bstr.LengthIsBytes");
        Assert.Contains(damagedResult.Mismatches, m => m.Field == "SafeArray.BoundsInReverseOfApiOrder");
        Assert.Contains(damagedResult.Mismatches, m => m.Field == "SafeArray.VariantElementSize");
        Assert.Contains(damagedResult.Mismatches, m => m.Field == "Allocators[BSTR]");
        Assert.Contains(damagedResult.Mismatches, m => m.Field == "Allocators[COM task memory]");
    }

    // -------------------------------------------------------------------------
    // DomainPointerGuard: 0x1204 BSTR witness & slot 19 witness (T-PLAT-02)
    // -------------------------------------------------------------------------

    [Fact]
    public void DomainPointerGuard_enforces_0x1204_BSTR_witness_and_vtable_slot_19_witness()
    {
        DomainParticipantContext programA = new(
            new ProgramGenerationId(1),
            new MemoryDomainId("memory-A"),
            new CallDomainId("table-A"),
            WasmAllocators,
            new RuntimeOwnerId("calcvba-A"));

        DomainParticipantContext programASecondModule = programA with { RuntimeOwner = new RuntimeOwnerId("calcdb-A") };

        // Intra-domain BSTR at 0x1204 and indirect call slot 19 succeed.
        DomainTransferResult intraPointer = DomainPointerGuard.ValidateDirectPointerTransfer(
            programA,
            programASecondModule,
            0x1204,
            "BSTR",
            TargetDeclarations.Wasm32Ilp32,
            TargetDeclarations.Wasm32Ilp32);
        Assert.True(intraPointer.IsAdmitted);

        DomainTransferResult intraSlot = DomainPointerGuard.ValidateIndirectCallSlot(
            programA,
            programASecondModule,
            19,
            "HRESULT(IUnknown*, VARIANT*)",
            "HRESULT(IUnknown*, VARIANT*)");
        Assert.True(intraSlot.IsAdmitted);

        // II-14 §1 witness: Program B also has a BSTR at numeric address 0x1204 ("Ho" instead of "Hi").
        DomainParticipantContext programB = programA with { MemoryDomain = new MemoryDomainId("memory-B") };
        DomainTransferResult crossMemory = DomainPointerGuard.ValidateDirectPointerTransfer(
            programA,
            programB,
            0x1204,
            "BSTR");
        Assert.False(crossMemory.IsAdmitted);
        Assert.Equal(DomainTransferRefusalKind.MemoryDomainMismatch, crossMemory.Refusal!.Kind);
        Assert.Contains("0x1204", crossMemory.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal(DomainPointerGuard.OwnedBytesOrOpaqueHandleContract, crossMemory.Refusal.RequiredBoundaryRepresentation);

        // II-14 §1 / T-PLAT-02 witness: vtable slot 19 in a distinct call domain with identical signature is refused.
        DomainParticipantContext distinctCallDomain = programA with { CallDomain = new CallDomainId("table-B") };
        DomainTransferResult crossCall = DomainPointerGuard.ValidateIndirectCallSlot(
            programA,
            distinctCallDomain,
            19,
            "HRESULT(IUnknown*, VARIANT*)",
            "HRESULT(IUnknown*, VARIANT*)");
        Assert.False(crossCall.IsAdmitted);
        Assert.Equal(DomainTransferRefusalKind.CallDomainMismatch, crossCall.Refusal!.Kind);
        Assert.Contains("19", crossCall.Refusal.Message, StringComparison.Ordinal);

        // Generation and allocator mismatches are refused as well.
        DomainParticipantContext nextGeneration = programA with { ProgramGeneration = new ProgramGenerationId(2) };
        Assert.Equal(
            DomainTransferRefusalKind.ProgramGenerationMismatch,
            DomainPointerGuard.ValidateIndirectCallSlot(programA, nextGeneration, 19, "HRESULT()", "HRESULT()").Refusal!.Kind);

        DomainParticipantContext foreignAllocators = programA with
        {
            Allocators = WasmAllocators with { BstrAllocatorId = "other-bstr-heap" },
        };
        Assert.Equal(
            DomainTransferRefusalKind.AllocatorDomainMismatch,
            DomainPointerGuard.ValidateDirectPointerTransfer(programA, foreignAllocators, 0x1204, "BSTR").Refusal!.Kind);

        // Target ABI mismatch and incomplete declaration pair on direct pointer transfer.
        Assert.Equal(
            DomainTransferRefusalKind.TargetAbiMismatch,
            DomainPointerGuard.ValidateDirectPointerTransfer(
                programA,
                programASecondModule,
                0x1204,
                "BSTR",
                TargetDeclarations.Wasm32Ilp32,
                TargetDeclarations.WindowsX64).Refusal!.Kind);
        Assert.Equal(
            DomainTransferRefusalKind.TargetAbiMismatch,
            DomainPointerGuard.ValidateDirectPointerTransfer(
                programA,
                programASecondModule,
                0x1204,
                "BSTR",
                TargetDeclarations.Wasm32Ilp32,
                null).Refusal!.Kind);

        // Slot 19 signature mismatch, memory-domain mismatch, and unassigned identity.
        Assert.Equal(
            DomainTransferRefusalKind.CallSignatureMismatch,
            DomainPointerGuard.ValidateIndirectCallSlot(programA, programASecondModule, 19, "HRESULT()", "HRESULT(int)").Refusal!.Kind);
        Assert.Equal(
            DomainTransferRefusalKind.MemoryDomainMismatch,
            DomainPointerGuard.ValidateIndirectCallSlot(programA, programB, 19, "HRESULT()", "HRESULT()").Refusal!.Kind);
        DomainParticipantContext unassigned = programA with { MemoryDomain = default };
        Assert.Equal(
            DomainTransferRefusalKind.UnassignedDomainIdentity,
            DomainPointerGuard.ValidateIndirectCallSlot(unassigned, programASecondModule, 19, "HRESULT()", "HRESULT()").Refusal!.Kind);

        // Worker/UI boundary accepts owned bytes / opaque host handles and refuses raw pointers or vtable indices.
        Assert.True(DomainPointerGuard.ValidateWorkerUiBoundaryPayload(CrossBoundaryPayloadKind.ExplicitOwnedBytes).IsAdmitted);
        Assert.True(DomainPointerGuard.ValidateWorkerUiBoundaryPayload(CrossBoundaryPayloadKind.OpaqueHostRequestHandle).IsAdmitted);
        Assert.Equal(
            DomainTransferRefusalKind.CrossBoundaryRawPointerProhibited,
            DomainPointerGuard.ValidateWorkerUiBoundaryPayload(CrossBoundaryPayloadKind.RawMemoryPointer).Refusal!.Kind);
        Assert.Equal(
            DomainTransferRefusalKind.CrossBoundaryRawPointerProhibited,
            DomainPointerGuard.ValidateWorkerUiBoundaryPayload(CrossBoundaryPayloadKind.InterfacePointer).Refusal!.Kind);
        Assert.Equal(
            DomainTransferRefusalKind.CrossBoundaryRawPointerProhibited,
            DomainPointerGuard.ValidateWorkerUiBoundaryPayload(CrossBoundaryPayloadKind.IndirectCallTableSlot).Refusal!.Kind);
    }

    // -------------------------------------------------------------------------
    // BootstrapBrowserProgramAsync (II-14 §§1, 4, T-PLAT-03)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task BootstrapBrowserProgram_happy_path_and_reconfiguration_preserve_retained_generation()
    {
        PortableDomainBootstrapper bootstrapper = new();
        AllocationBudget budget = new(4096);
        long? observedReservedDuringHostPrep = null;

        FakePortableHostAuthority authority = new()
        {
            OnHostPrep = (_, attempt) => observedReservedDuringHostPrep = budget.Reserved,
        };

        BrowserDeploymentPlan plan1 = CreateWasmPlan(memoryDomain: "mem-gen1", callDomain: "call-gen1");
        BootstrapOutcome first = await bootstrapper.BootstrapBrowserProgramAsync(plan1, authority, budget, 512);

        Assert.True(first.Succeeded);
        Assert.NotNull(first.ActiveBinding);
        Assert.Equal(512, observedReservedDuringHostPrep);
        Assert.Equal(0, budget.Reserved);
        Assert.Equal(BootstrapStage.Published, first.Attempt.Stage);
        Assert.Equal(new ProgramGenerationId(1), first.ActiveBinding.ProgramGeneration);
        Assert.Equal(new HostBindingId(1), first.ActiveBinding.HostBinding);
        Assert.True(first.ActiveBinding.IsCompleteRuntimeAcquisition);
        Assert.Equal(["aux-compiler-scratch"], first.Attempt.RetiredOwners);

        // Existing object captures binding 1 and retains its original domain/generation/allocators across reconfiguration.
        ActiveDeploymentBinding retainedObjectBinding = first.ActiveBinding;
        DomainParticipantContext retainedContext = DomainParticipantContext.FromBinding(retainedObjectBinding);

        BrowserDeploymentPlan plan2 = CreateWasmPlan(memoryDomain: "mem-gen2", callDomain: "call-gen2");
        BootstrapOutcome second = await bootstrapper.BootstrapBrowserProgramAsync(plan2, authority, budget, 512);

        Assert.True(second.Succeeded);
        Assert.NotNull(second.ActiveBinding);
        Assert.Equal(new ProgramGenerationId(2), second.ActiveBinding.ProgramGeneration);
        Assert.Equal(new HostBindingId(2), second.ActiveBinding.HostBinding);
        Assert.Equal(new ProgramGenerationId(1), retainedObjectBinding.ProgramGeneration);
        Assert.Equal(new MemoryDomainId("mem-gen1"), retainedObjectBinding.MemoryDomain);

        // Old retained object cannot silently invoke into the new generation's table.
        DomainParticipantContext newContext = DomainParticipantContext.FromBinding(second.ActiveBinding);
        DomainTransferResult crossGen = DomainPointerGuard.ValidateIndirectCallSlot(
            retainedContext,
            newContext,
            19,
            "HRESULT()",
            "HRESULT()");
        Assert.False(crossGen.IsAdmitted);
        Assert.Equal(DomainTransferRefusalKind.ProgramGenerationMismatch, crossGen.Refusal!.Kind);
    }

    [Fact]
    public async Task BootstrapBrowserProgram_refuses_held_engine_latch_and_budget_exhaustion_before_host_prep()
    {
        PortableDomainBootstrapper bootstrapper = new();
        BrowserDeploymentPlan plan = CreateWasmPlan();

        FakePortableHostAuthority latchedAuthority = new() { EngineLatchHeld = true };
        AllocationBudget budget = new(4096);
        BootstrapOutcome latchOutcome = await bootstrapper.BootstrapBrowserProgramAsync(plan, latchedAuthority, budget, 256);

        Assert.False(latchOutcome.Succeeded);
        Assert.Equal(BootstrapFailureKind.EngineLatchHeld, latchOutcome.Failure!.Kind);
        Assert.Equal(0, latchedAuthority.HostPrepCalls);
        Assert.Equal(0, budget.Reserved);
        Assert.Null(bootstrapper.ActiveBinding);

        FakePortableHostAuthority cleanAuthority = new();
        AllocationBudget tinyBudget = new(100);
        BootstrapOutcome budgetOutcome = await bootstrapper.BootstrapBrowserProgramAsync(plan, cleanAuthority, tinyBudget, 256);

        Assert.False(budgetOutcome.Succeeded);
        Assert.Equal(BootstrapFailureKind.BudgetExhausted, budgetOutcome.Failure!.Kind);
        Assert.Equal(0, cleanAuthority.HostPrepCalls);
        Assert.Null(bootstrapper.ActiveBinding);
    }

    [Fact]
    public async Task BootstrapBrowserProgram_rejects_failed_shared_cell_probe_even_when_origin_matches()
    {
        PortableDomainBootstrapper bootstrapper = new();
        AllocationBudget budget = new(4096);
        FakePortableHostAuthority authority = new()
        {
            SharedCellProbeResult = new CrossOriginIsolationProbeResult
            {
                CallerOriginMatchesBroker = true,
                SameAgentCluster = true,
                EffectiveCrossOriginIsolated = true,
                SharedCellWriteObserved = false,
                AtomicsWaitSupported = true,
                FailureDetail = "SharedArrayBuffer cell write was not observed by broker.",
            },
        };

        BootstrapOutcome outcome = await bootstrapper.BootstrapBrowserProgramAsync(CreateWasmPlan(), authority, budget, 512);

        Assert.False(outcome.Succeeded);
        Assert.Equal(BootstrapFailureKind.SharedCellProbeFailed, outcome.Failure!.Kind);
        Assert.Null(bootstrapper.ActiveBinding);
        Assert.Contains("host-service-owner", outcome.Attempt.RetiredOwners);
        Assert.Contains("aux-compiler-scratch", outcome.Attempt.RetiredOwners);
        Assert.Empty(outcome.Attempt.UnresolvedCleanup);
        Assert.Equal(0, budget.Reserved);
    }

    [Fact]
    public async Task BootstrapBrowserProgram_refuses_origin_mismatch_abi_policy_target_kind_cancellation_and_host_exceptions()
    {
        PortableDomainBootstrapper bootstrapper = new();
        AllocationBudget budget = new(4096);

        // Origin mismatch also fails shared-cell probe qualification.
        FakePortableHostAuthority originMismatchAuthority = new()
        {
            SharedCellProbeResult = new CrossOriginIsolationProbeResult
            {
                CallerOriginMatchesBroker = false,
                SameAgentCluster = true,
                EffectiveCrossOriginIsolated = true,
                SharedCellWriteObserved = true,
                AtomicsWaitSupported = true,
            },
        };
        BootstrapOutcome originMismatch = await bootstrapper.BootstrapBrowserProgramAsync(CreateWasmPlan(), originMismatchAuthority, budget, 512);
        Assert.False(originMismatch.Succeeded);
        Assert.Equal(BootstrapFailureKind.SharedCellProbeFailed, originMismatch.Failure!.Kind);

        // Target ABI mismatch, JSPI policy refusal, TargetKind/route mismatch, cancellation, and host exceptions roll back cleanly.
        FakePortableHostAuthority cleanAuthority = new();
        BootstrapOutcome abiFail = await bootstrapper.BootstrapBrowserProgramAsync(
            CreateWasmPlan(actualTarget: TargetDeclarations.WindowsX64),
            cleanAuthority,
            budget,
            256);
        Assert.False(abiFail.Succeeded);
        Assert.Equal(BootstrapFailureKind.TargetAbiMismatch, abiFail.Failure!.Kind);
        Assert.Contains("host-service-owner", abiFail.Attempt.RetiredOwners);

        BrowserExecutionProfile jspiExec = CreateQualifiedBrowserExecutionProfile() with
        {
            SuspensionPolicy = SuspensionPolicy.JspiUnqualifiedRefused,
        };
        BootstrapOutcome jspiFail = await bootstrapper.BootstrapBrowserProgramAsync(
            CreateWasmPlan(executionProfile: jspiExec),
            cleanAuthority,
            budget,
            256);
        Assert.False(jspiFail.Succeeded);
        Assert.Equal(BootstrapFailureKind.ExecutionPolicyRefused, jspiFail.Failure!.Kind);
        Assert.Equal("NotModelled.JspiSuspension", jspiFail.Failure.Code);

        BrowserDeploymentPlan wrongTargetKind = CreateWasmPlan(expectedTarget: TargetDeclarations.WindowsX64, actualTarget: TargetDeclarations.WindowsX64);
        BootstrapOutcome targetKindFail = await bootstrapper.BootstrapBrowserProgramAsync(wrongTargetKind, cleanAuthority, budget, 256);
        Assert.False(targetKindFail.Succeeded);
        Assert.Equal(BootstrapFailureKind.DomainValidationFailed, targetKindFail.Failure!.Kind);

        using CancellationTokenSource cts = new();
        FakePortableHostAuthority cancellingAuthority = new()
        {
            AsyncHostPrepGate = ct =>
            {
                cts.Cancel();
                ct.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            },
        };
        BootstrapOutcome cancelled = await bootstrapper.BootstrapBrowserProgramAsync(CreateWasmPlan(), cancellingAuthority, budget, 256, cts.Token);
        Assert.False(cancelled.Succeeded);
        Assert.Equal(BootstrapFailureKind.Cancelled, cancelled.Failure!.Kind);
        Assert.Equal(0, budget.Reserved);

        FakePortableHostAuthority throwingAuthority = new() { ThrowOnStoragePrep = true };
        BootstrapOutcome thrown = await bootstrapper.BootstrapBrowserProgramAsync(CreateWasmPlan(), throwingAuthority, budget, 256);
        Assert.False(thrown.Succeeded);
        Assert.Equal(BootstrapFailureKind.StoragePreparationFailed, thrown.Failure!.Kind);
        Assert.Contains("host-service-owner", thrown.Attempt.RetiredOwners);
        Assert.Contains("runtime-owner-binding", thrown.Attempt.RetiredOwners);
        Assert.Equal(0, budget.Reserved);
        Assert.Null(bootstrapper.ActiveBinding);
    }

    [Fact]
    public async Task BootstrapBrowserProgram_rolls_back_partial_owners_and_preserves_prior_binding_on_failure_and_reentry()
    {
        PortableDomainBootstrapper bootstrapper = new();
        AllocationBudget budget = new(4096);
        FakePortableHostAuthority authority = new();

        BootstrapOutcome initial = await bootstrapper.BootstrapBrowserProgramAsync(CreateWasmPlan(), authority, budget, 256);
        Assert.True(initial.Succeeded);
        ActiveDeploymentBinding originalBinding = initial.ActiveBinding!;

        // 1. Storage preparation fails after acquiring a partial handle: all owners retired, prior binding preserved.
        authority.FailStoragePrep = true;
        BootstrapOutcome failedReconfig = await bootstrapper.BootstrapBrowserProgramAsync(
            CreateWasmPlan(memoryDomain: "mem-broken"),
            authority,
            budget,
            256);

        Assert.False(failedReconfig.Succeeded);
        Assert.Equal(BootstrapFailureKind.StoragePreparationFailed, failedReconfig.Failure!.Kind);
        Assert.Same(originalBinding, bootstrapper.ActiveBinding);
        Assert.Contains("host-service-owner", failedReconfig.Attempt.RetiredOwners);
        Assert.Contains("runtime-owner-binding", failedReconfig.Attempt.RetiredOwners);
        Assert.Contains("partial-storage-handle", failedReconfig.Attempt.RetiredOwners);
        Assert.Empty(failedReconfig.Attempt.UnresolvedCleanup);

        // 2. Reentrant bootstrap while an attempt is suspended in host preparation is refused cleanly.
        authority.FailStoragePrep = false;
        TaskCompletionSource prepEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releasePrep = new(TaskCreationOptions.RunContinuationsAsynchronously);
        FakePortableHostAuthority slowAuthority = new()
        {
            AsyncHostPrepGate = async ct =>
            {
                prepEntered.TrySetResult();
                await releasePrep.Task.WaitAsync(ct);
            },
        };

        Task<BootstrapOutcome> inFlightTask = bootstrapper.BootstrapBrowserProgramAsync(
            CreateWasmPlan(memoryDomain: "mem-gen2"),
            slowAuthority,
            budget,
            256);
        await prepEntered.Task;

        BootstrapOutcome reentrant = await bootstrapper.BootstrapBrowserProgramAsync(
            CreateWasmPlan(memoryDomain: "mem-reentrant"),
            slowAuthority,
            budget,
            256);
        Assert.False(reentrant.Succeeded);
        Assert.Equal(BootstrapFailureKind.ReentrantBootstrapRefused, reentrant.Failure!.Kind);

        releasePrep.TrySetResult();
        BootstrapOutcome completed = await inFlightTask;
        Assert.True(completed.Succeeded);
        Assert.Equal(new ProgramGenerationId(2), completed.ActiveBinding!.ProgramGeneration);
    }

    [Fact]
    public async Task BootstrapBrowserProgram_retains_unresolved_cleanup_and_labels_prestaged_only_honestly()
    {
        PortableDomainBootstrapper bootstrapper = new();
        AllocationBudget budget = new(4096);

        // Unresolved cleanup owner stays recorded in BootstrapAttempt and keeps attempt budget reserved.
        FakePortableHostAuthority stickyAuthority = new()
        {
            FailRuntimeBinding = true,
            UnresolvedOnRetire = ["host-service-owner"],
        };

        BootstrapOutcome stickyFailure = await bootstrapper.BootstrapBrowserProgramAsync(CreateWasmPlan(), stickyAuthority, budget, 256);
        Assert.False(stickyFailure.Succeeded);
        Assert.Equal(BootstrapFailureKind.RuntimeBindingFailed, stickyFailure.Failure!.Kind);
        Assert.Contains("host-service-owner", stickyFailure.Attempt.UnresolvedCleanup);
        Assert.Equal(256, budget.Reserved);

        // Prestaged-only session succeeds without shared-memory probe, but IsCompleteRuntimeAcquisition is false.
        BrowserExecutionProfile prestagedExec = new()
        {
            CallerWorkerId = "caller-worker-1",
            LifecycleSupervisorId = "ui-supervisor-window",
            StorageBrokerId = null,
            StorageBrokerCanInvokeRuntime = false,
            SuspensionPolicy = SuspensionPolicy.BlockedCallerLocal,
            IsPrestagedOnly = true,
            DefaultDatabaseRoute = StorageRouteKind.PrestagedDirectOnly,
        };
        BrowserDeploymentPlan prestagedPlan = CreateWasmPlan(prestagedExec, CreatePrestagedStorageProfile());
        FakePortableHostAuthority prestagedAuthority = new();
        AllocationBudget prestagedBudget = new(4096);

        BootstrapOutcome prestagedOutcome = await bootstrapper.BootstrapBrowserProgramAsync(prestagedPlan, prestagedAuthority, prestagedBudget, 256);
        Assert.True(prestagedOutcome.Succeeded);
        Assert.Equal(0, prestagedAuthority.ProbeCalls);
        Assert.False(prestagedOutcome.ActiveBinding!.IsCompleteRuntimeAcquisition);
        Assert.Equal("IncompleteInitialCoverage.PrestagedOnly", prestagedOutcome.ActiveBinding.ExecutionProfile.CoverageClassification);
    }

    // -------------------------------------------------------------------------
    // ExecutionModelPolicy, BrowserFileRouteRegistry & StorageProfileDescriptor
    // -------------------------------------------------------------------------

    [Fact]
    public void ExecutionModelPolicy_refuses_JSPI_and_topology_violations_and_enforces_single_route_per_file()
    {
        StorageProfileDescriptor brokerStorage = CreateBrokerStorageProfile();

        // JSPI unqualified refusal (II-14 §2).
        BrowserExecutionProfile jspi = CreateQualifiedBrowserExecutionProfile() with
        {
            SuspensionPolicy = SuspensionPolicy.JspiUnqualifiedRefused,
        };
        ExecutionPolicyValidationResult jspiResult = ExecutionModelPolicy.ValidateProfile(jspi, brokerStorage);
        Assert.False(jspiResult.IsAdmitted);
        Assert.Equal("NotModelled.JspiSuspension", jspiResult.RefusalCode);
        Assert.Equal("Refused.JspiUnqualified", jspi.CoverageClassification);

        // Supervisor inside caller worker refused (F-160).
        BrowserExecutionProfile sameSupervisor = CreateQualifiedBrowserExecutionProfile() with
        {
            LifecycleSupervisorId = "caller-worker-1",
        };
        Assert.Equal("ExecutionPolicy.SupervisorMustBeOutsideCaller", ExecutionModelPolicy.ValidateProfile(sameSupervisor, brokerStorage).RefusalCode);

        // Broker allowed to invoke runtime refused (F-158).
        BrowserExecutionProfile brokerCallsVba = CreateQualifiedBrowserExecutionProfile() with
        {
            StorageBrokerCanInvokeRuntime = true,
        };
        Assert.Equal("ExecutionPolicy.BrokerCannotInvokeRuntime", ExecutionModelPolicy.ValidateProfile(brokerCallsVba, brokerStorage).RefusalCode);

        // Single-route-per-file-session exclusivity (II-14 §4).
        BrowserFileRouteRegistry registry = new();
        HostBindingId hostId = new(1);
        ProgramGenerationId gen1 = new(1);

        Assert.True(registry.TryAcquireRoute(new FileSessionRouteBinding("opfs:/sales.accdb", StorageRouteKind.DirectPreparedHandle, hostId, gen1)).IsAdmitted);
        ExecutionPolicyValidationResult speculativeDual = registry.TryAcquireRoute(
            new FileSessionRouteBinding("opfs:/sales.accdb", StorageRouteKind.BrokerOwnedHandle, hostId, gen1));
        Assert.False(speculativeDual.IsAdmitted);
        Assert.Equal("FileRoute.CompetingRouteActive", speculativeDual.RefusalCode);

        // Explicit quiescent release checks HostBinding/ProgramGeneration and allows subsequent broker reacquisition.
        Assert.False(registry.ReleaseRoute("opfs:/sales.accdb", StorageRouteKind.DirectPreparedHandle, hostId, new ProgramGenerationId(99)));
        Assert.True(registry.ReleaseRoute("opfs:/sales.accdb", StorageRouteKind.DirectPreparedHandle, hostId, gen1));
        Assert.True(registry.TryAcquireRoute(new FileSessionRouteBinding("opfs:/sales.accdb", StorageRouteKind.BrokerOwnedHandle, hostId, gen1)).IsAdmitted);
    }

    [Fact]
    public void StorageProfileDescriptor_evaluates_granular_operations_without_silent_fallback()
    {
        StorageProfileDescriptor conservativeDirect = CreateBrokerStorageProfile(
            transfers: ByteTransferSemantics.PositionedReadWriteConservative,
            lockAdmission: LockAdmissionSemantics.BrowserExclusiveSyncHandle,
            incarnation: IncarnationIdentitySemantics.LocatorOnlyUnqualified) with
        {
            RouteKind = StorageRouteKind.DirectPreparedHandle,
            Enumeration = NamespaceEnumerationSemantics.FixedPrestagedSetOnly,
        };

        // Locator-only identity (isSameEntry) is NOT a verified incarnation for PositionedRead (II-14 §§3-4, BUG-CRB-060).
        Assert.Equal("UnsupportedStorageCapability.PositionedRead", conservativeDirect.EvaluateOperation(StorageOperationKind.PositionedRead).RefusalReason);
        Assert.True(conservativeDirect.EvaluateOperation(StorageOperationKind.ExplicitFlush).IsAdmitted);
        // Unqualified short-write prefix cannot authorize exact-suffix retry (T-PLAT-10).
        Assert.Equal("UnsupportedStorageCapability.UnqualifiedShortWritePrefix", conservativeDirect.EvaluateOperation(StorageOperationKind.ExactSuffixShortWriteRetry).RefusalReason);
        // Locator-only identity (isSameEntry) and exclusive sync handle cannot claim shared many-readers (II-14 §4).
        Assert.Equal("UnsupportedStorageCapability.SharedManyReaders", conservativeDirect.EvaluateOperation(StorageOperationKind.SharedManyReaders).RefusalReason);
        // Cross-source distributed commit is never implied by support flags (II-14 §3).
        Assert.Equal("NotModelled.DistributedCrossSourceCommit", conservativeDirect.EvaluateOperation(StorageOperationKind.MultiSourceAtomicCommit).RefusalReason);

        // WritableStream atomic replacement cannot substitute for in-place commit (II-14 §2).
        StorageProfileDescriptor streamOnly = CreateBrokerStorageProfile() with
        {
            Updates = UpdateMutationSemantics.AtomicStreamReplaceOnly,
            ObservedDurability = ObservedDurabilitySemantics.CloseDoesNotFlush,
        };
        Assert.Equal("NotModelled.WritableStreamInPlaceCommit", streamOnly.EvaluateOperation(StorageOperationKind.PositionedWrite).RefusalReason);
        Assert.Equal("NotModelled.WritableStreamInPlaceCommit", streamOnly.EvaluateOperation(StorageOperationKind.ExactSuffixShortWriteRetry).RefusalReason);
        Assert.Equal("UnsupportedStorageCapability.Truncate", streamOnly.EvaluateOperation(StorageOperationKind.Truncate).RefusalReason);
        Assert.Equal("UnsupportedStorageCapability.ExplicitFlush", streamOnly.EvaluateOperation(StorageOperationKind.ExplicitFlush).RefusalReason);

        // Prestaged-only refuses dynamic OpenDatabase/CreateDatabase honestly.
        StorageProfileDescriptor prestaged = CreatePrestagedStorageProfile();
        Assert.Equal("NotImplemented.DynamicAcquisitionPrestagedOnly", prestaged.EvaluateOperation(StorageOperationKind.DynamicOpenOrCreate).RefusalReason);
        Assert.True(prestaged.EvaluateOperation(StorageOperationKind.Truncate).IsAdmitted);

        // Qualified broker with proved contiguous prefix and cooperating WebLock + canonical incarnation.
        StorageProfileDescriptor qualified = CreateBrokerStorageProfile(
            transfers: ByteTransferSemantics.PositionedReadWriteWithProvedPrefix,
            lockAdmission: LockAdmissionSemantics.CooperatingHostWebLockWithNativeReadOnly,
            incarnation: IncarnationIdentitySemantics.CanonicalEntryKeyAndSessionIncarnation);
        Assert.True(qualified.EvaluateOperation(StorageOperationKind.PositionedRead).IsAdmitted);
        Assert.True(qualified.EvaluateOperation(StorageOperationKind.ExactSuffixShortWriteRetry).IsAdmitted);
        Assert.True(qualified.EvaluateOperation(StorageOperationKind.Truncate).IsAdmitted);
        Assert.True(qualified.EvaluateOperation(StorageOperationKind.DynamicOpenOrCreate).IsAdmitted);
        Assert.True(qualified.EvaluateOperation(StorageOperationKind.SharedManyReaders).IsAdmitted);
    }

    private sealed class FakePortableHostAuthority : IPortableHostAuthority
    {
        public bool EngineLatchHeld { get; set; }
        public int HostPrepCalls { get; private set; }
        public int ProbeCalls { get; private set; }
        public bool FailRuntimeBinding { get; set; }
        public bool FailStoragePrep { get; set; }
        public bool ThrowOnStoragePrep { get; set; }
        public IReadOnlyList<string> UnresolvedOnRetire { get; set; } = [];
        public Action<BrowserDeploymentPlan, BootstrapAttempt>? OnHostPrep { get; set; }
        public Func<CancellationToken, Task>? AsyncHostPrepGate { get; set; }
        public CrossOriginIsolationProbeResult SharedCellProbeResult { get; set; } = new()
        {
            CallerOriginMatchesBroker = true,
            SameAgentCluster = true,
            EffectiveCrossOriginIsolated = true,
            SharedCellWriteObserved = true,
            AtomicsWaitSupported = true,
        };

        public bool IsEngineLatchHeld() => EngineLatchHeld;

        public async Task<PreparationStepOutcome> PrepareHostServicesAsync(
            BrowserDeploymentPlan plan,
            BootstrapAttempt attempt,
            CancellationToken cancellationToken)
        {
            HostPrepCalls++;
            OnHostPrep?.Invoke(plan, attempt);
            if (AsyncHostPrepGate is not null)
            {
                await AsyncHostPrepGate(cancellationToken);
            }

            return PreparationStepOutcome.Success(
                ["host-service-owner", "foundation-alloc", "type-info"],
                ["aux-compiler-scratch"]);
        }

        public Task<CrossOriginIsolationProbeResult> ProbeSharedMemoryCellAsync(
            BrowserDeploymentPlan plan,
            BootstrapAttempt attempt,
            CancellationToken cancellationToken)
        {
            ProbeCalls++;
            return Task.FromResult(SharedCellProbeResult);
        }

        public Task<PreparationStepOutcome> BindRuntimeOwnerAsync(
            BrowserDeploymentPlan plan,
            ProgramGenerationId candidateGeneration,
            BootstrapAttempt attempt,
            CancellationToken cancellationToken)
        {
            if (FailRuntimeBinding)
            {
                return Task.FromResult(PreparationStepOutcome.Fail("Injected runtime binding failure.", ["partial-runtime-slot"]));
            }

            return Task.FromResult(PreparationStepOutcome.Success(["runtime-owner-binding"]));
        }

        public Task<PreparationStepOutcome> PrepareStorageRoutesAsync(
            BrowserDeploymentPlan plan,
            BootstrapAttempt attempt,
            CancellationToken cancellationToken)
        {
            if (ThrowOnStoragePrep)
            {
                throw new InvalidOperationException("Simulated storage preparation host exception.");
            }

            if (FailStoragePrep)
            {
                return Task.FromResult(PreparationStepOutcome.Fail("Injected storage preparation failure.", ["partial-storage-handle"]));
            }

            return Task.FromResult(PreparationStepOutcome.Success(["storage-route-owner", "vfs-broker"]));
        }

        public Task<IReadOnlyList<string>> RetireOwnersAsync(
            IReadOnlyList<string> owners,
            CancellationToken cancellationToken)
        {
            HashSet<string> unresolved = new(UnresolvedOnRetire, StringComparer.Ordinal);
            List<string> remaining = [.. owners.Where(unresolved.Contains)];
            return Task.FromResult<IReadOnlyList<string>>(remaining);
        }
    }
}
