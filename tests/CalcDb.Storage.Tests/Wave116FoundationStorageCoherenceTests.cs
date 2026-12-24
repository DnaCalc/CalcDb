using CalcDb.Foundation;
using CalcDb.Storage;

namespace CalcDb.Storage.Tests;

/// <summary>
/// Wave 116 Track 1 regression tests covering:
/// <list type="bullet">
///   <item><c>BUG-CRB-060</c> (<c>II-01 §4 K-ADMISSION</c>, <c>II-02 §§2, 4 FND-ABI</c>, <c>II-14 §§1–4</c>, <c>F-158</c>, <c>F-160</c>, <c>T-INT-02</c>, <c>T-PLAT-01..03</c>):
///     <see cref="PortableDomainBootstrapper"/> post-publish auxiliary cleanup atomicity, rollback cleanup exception safety,
///     inter-step <see cref="IPortableHostAuthority.IsEngineLatchHeld"/> checks, <see cref="BrowserDeploymentPlan.Origin"/>
///     and <see cref="BrowserDeploymentPlan.RequiredHostServices"/> validation;
///     <see cref="StorageProfileDescriptor.EvaluateOperation"/> <see cref="StorageOperationKind.PositionedRead"/> incarnation admission;
///     <see cref="AllocationBudget"/> negative/over-release guards; and
///     <see cref="TargetDeclarationValidator.ValidateCompatibility"/> intra-struct overlap invariants.</item>
///   <item><c>BUG-CRB-068</c> (<c>I-03 / II-03 §§3.1, 4.2</c>, <c>I-09 / II-09 §§10–16, 22</c>, <c>R-LOCK-3</c>, <c>T-PAGER-18</c>):
///     <see cref="PageCache.RefreshFromFile"/> <see cref="ReadView.Pin"/> non-time-travel, prompt history pruning
///     when only lost-range views remain, and <see cref="ExternalInvalidationReceipt.SkippedActiveLoadPages"/> reporting.</item>
/// </list>
/// </summary>
public sealed class Wave116FoundationStorageCoherenceTests
{
    private const int PageSize = 4096;

    private static readonly AllocatorDomainDescriptor WasmAllocators = new(
        "wasm-bstr-alloc",
        "wasm-safearray-alloc",
        "wasm-taskmem-alloc",
        "wasm-internal-alloc");

    private static BrowserDeploymentPlan CreateWasmPlan(
        string origin = "https://calcdb.local",
        IReadOnlyList<string>? requiredHostServices = null,
        bool prestagedOnly = false) => new()
        {
            TargetKind = DeploymentTargetKind.Wasm32Browser,
            ExpectedTarget = TargetDeclarations.Wasm32Ilp32,
            ActualTarget = TargetDeclarations.Wasm32Ilp32,
            MemoryDomain = new MemoryDomainId("wasm-mem-w116"),
            CallDomain = new CallDomainId("wasm-table-w116"),
            Allocators = WasmAllocators,
            RuntimeOwner = new RuntimeOwnerId("calcvba-wasm32-runtime"),
            ExecutionProfile = new BrowserExecutionProfile
            {
                CallerWorkerId = "caller-worker-1",
                LifecycleSupervisorId = "ui-supervisor-window",
                StorageBrokerId = prestagedOnly ? null : "vfs-broker-worker-1",
                StorageBrokerCanInvokeRuntime = false,
                SuspensionPolicy = SuspensionPolicy.BlockedCallerLocal,
                IsPrestagedOnly = prestagedOnly,
                DefaultDatabaseRoute = prestagedOnly ? StorageRouteKind.PrestagedDirectOnly : StorageRouteKind.BrokerOwnedHandle,
            },
            StorageProfile = new StorageProfileDescriptor
            {
                RouteKind = prestagedOnly ? StorageRouteKind.PrestagedDirectOnly : StorageRouteKind.BrokerOwnedHandle,
                ByteTransfers = ByteTransferSemantics.PositionedReadWriteWithProvedPrefix,
                LockAdmission = LockAdmissionSemantics.BrowserExclusiveSyncHandle,
                IncarnationIdentity = IncarnationIdentitySemantics.CanonicalEntryKeyAndSessionIncarnation,
                Enumeration = prestagedOnly
                    ? NamespaceEnumerationSemantics.FixedPrestagedSetOnly
                    : NamespaceEnumerationSemantics.DynamicNamespaceEnumeration,
                Updates = UpdateMutationSemantics.CreateAndInPlaceWrite,
                TransactionScope = TransactionScopeSemantics.SingleDomainLocalLockersOnly,
                ObservedDurability = ObservedDurabilitySemantics.ExplicitFlushAttemptsDeviceTransfer,
                SupportsTruncate = true,
                EvidenceProvenance = "Wave 116 synthetic W-02/portable-domain test fixture (pending R-WASM-1).",
            },
            Origin = origin,
            RequiredHostServices = requiredHostServices ?? ["foundation-alloc", "type-info", "vfs-broker"],
        };

    private static byte[] Filled(byte value)
    {
        byte[] page = new byte[PageSize];
        page.AsSpan().Fill(value);
        return page;
    }

    // -------------------------------------------------------------------------
    // Bundle 1 (BUG-CRB-060): PortableDomainBootstrapper atomicity & guards
    // -------------------------------------------------------------------------

    [Fact]
    public async Task PortableDomainBootstrapper_PostPublishAuxiliaryCleanupThrow_PreservesActiveBindingAndRetainedOwners()
    {
        PortableDomainBootstrapper bootstrapper = new();
        AllocationBudget budget = new(4096);
        RecordingHostAuthority authority = new()
        {
            ThrowOnRetire = true,
        };

        BootstrapOutcome outcome = await bootstrapper.BootstrapBrowserProgramAsync(
            CreateWasmPlan(),
            authority,
            budget,
            requiredAttemptBytes: 512);

        // Once _activeBinding is published, an auxiliary cleanup throw must NOT roll back the binding or retire RetainedOwners.
        Assert.True(outcome.Succeeded);
        Assert.Null(outcome.Failure);
        Assert.NotNull(outcome.ActiveBinding);
        Assert.Same(outcome.ActiveBinding, bootstrapper.ActiveBinding);
        Assert.Equal(BootstrapStage.Published, outcome.Attempt.Stage);
        Assert.Equal(new ProgramGenerationId(1), outcome.ActiveBinding!.ProgramGeneration);
        Assert.Equal(new HostBindingId(1), outcome.ActiveBinding.HostBinding);

        // RetireOwnersAsync was called once, ONLY for auxiliary owners — never for RetainedOwners.
        Assert.Single(authority.RetireInvocations);
        Assert.Equal(["aux-compiler-scratch"], authority.RetireInvocations[0]);
        Assert.DoesNotContain("foundation-alloc", authority.RetireInvocations[0]);
        Assert.DoesNotContain("runtime-owner-binding", authority.RetireInvocations[0]);
        Assert.DoesNotContain("vfs-broker", authority.RetireInvocations[0]);

        // Unresolved auxiliary owners are recorded on the attempt and budget stays reserved.
        Assert.Empty(outcome.Attempt.RetiredOwners);
        Assert.Equal(["aux-compiler-scratch"], outcome.Attempt.UnresolvedCleanup);
        Assert.Equal(512, budget.Reserved);
    }

    [Fact]
    public async Task PortableDomainBootstrapper_RollbackRetireOwnersThrow_ReturnsFailedRetainedOutcomeWithoutEscaping()
    {
        PortableDomainBootstrapper bootstrapper = new();
        AllocationBudget budget = new(4096);
        RecordingHostAuthority seedAuthority = new();

        // Publish an initial binding first so we verify a subsequent failed reconfiguration preserves it.
        BootstrapOutcome initial = await bootstrapper.BootstrapBrowserProgramAsync(CreateWasmPlan(), seedAuthority, budget, 256);
        Assert.True(initial.Succeeded);
        ActiveDeploymentBinding priorBinding = initial.ActiveBinding!;
        Assert.Equal(0, budget.Reserved);

        RecordingHostAuthority failingAuthority = new()
        {
            FailStoragePrep = true,
            ThrowOnRetire = true,
        };

        // Must NOT throw out of BootstrapBrowserProgramAsync when FailAndRollbackAsync's RetireOwnersAsync throws.
        BootstrapOutcome outcome = await bootstrapper.BootstrapBrowserProgramAsync(CreateWasmPlan(), failingAuthority, budget, 256);

        Assert.False(outcome.Succeeded);
        Assert.Null(outcome.ActiveBinding);
        Assert.Same(priorBinding, bootstrapper.ActiveBinding);
        Assert.NotNull(outcome.Failure);
        Assert.Equal(BootstrapFailureKind.StoragePreparationFailed, outcome.Failure!.Kind);
        Assert.Equal(BootstrapStage.FailedRetained, outcome.Attempt.Stage);
        Assert.Empty(outcome.Attempt.RetiredOwners);
        Assert.Contains("foundation-alloc", outcome.Attempt.UnresolvedCleanup);
        Assert.Contains("runtime-owner-binding", outcome.Attempt.UnresolvedCleanup);
        Assert.Contains("partial-storage-handle", outcome.Attempt.UnresolvedCleanup);
        Assert.Contains("aux-compiler-scratch", outcome.Attempt.UnresolvedCleanup);
        Assert.Equal(256, budget.Reserved);
    }

    [Theory]
    [InlineData("before-probe")]
    [InlineData("before-bind")]
    [InlineData("before-storage")]
    public async Task PortableDomainBootstrapper_InterStepLatchHeld_RefusesBeforeNextAsyncStepAndRollsBack(string latchPoint)
    {
        PortableDomainBootstrapper bootstrapper = new();
        AllocationBudget budget = new(4096);
        RecordingHostAuthority authority = new();

        switch (latchPoint)
        {
            case "before-probe":
                authority.AfterHostPrep = () => authority.EngineLatchHeld = true;
                break;
            case "before-bind":
                authority.AfterProbe = () => authority.EngineLatchHeld = true;
                break;
            case "before-storage":
                authority.AfterRuntimeBind = () => authority.EngineLatchHeld = true;
                break;
        }

        BootstrapOutcome outcome = await bootstrapper.BootstrapBrowserProgramAsync(CreateWasmPlan(), authority, budget, 256);

        Assert.False(outcome.Succeeded);
        Assert.Null(bootstrapper.ActiveBinding);
        Assert.NotNull(outcome.Failure);
        Assert.Equal(BootstrapFailureKind.EngineLatchHeld, outcome.Failure!.Kind);
        Assert.Equal("Bootstrap.EngineLatchHeld", outcome.Failure.Code);
        Assert.Equal(BootstrapStage.FailedRetained, outcome.Attempt.Stage);
        Assert.Empty(outcome.Attempt.UnresolvedCleanup);
        Assert.Equal(0, budget.Reserved);

        switch (latchPoint)
        {
            case "before-probe":
                Assert.Equal(1, authority.HostPrepCalls);
                Assert.Equal(0, authority.ProbeCalls);
                Assert.Equal(0, authority.BindCalls);
                Assert.Equal(0, authority.StorageCalls);
                break;
            case "before-bind":
                Assert.Equal(1, authority.HostPrepCalls);
                Assert.Equal(1, authority.ProbeCalls);
                Assert.Equal(0, authority.BindCalls);
                Assert.Equal(0, authority.StorageCalls);
                break;
            case "before-storage":
                Assert.Equal(1, authority.HostPrepCalls);
                Assert.Equal(1, authority.ProbeCalls);
                Assert.Equal(1, authority.BindCalls);
                Assert.Equal(0, authority.StorageCalls);
                break;
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("   \t\r\n")]
    public async Task PortableDomainBootstrapper_RejectsEmptyOrWhitespaceOrigin(string badOrigin)
    {
        PortableDomainBootstrapper bootstrapper = new();
        AllocationBudget budget = new(4096);
        RecordingHostAuthority authority = new();

        BootstrapOutcome outcome = await bootstrapper.BootstrapBrowserProgramAsync(
            CreateWasmPlan(origin: badOrigin, prestagedOnly: true),
            authority,
            budget,
            256);

        Assert.False(outcome.Succeeded);
        Assert.Null(bootstrapper.ActiveBinding);
        Assert.NotNull(outcome.Failure);
        Assert.Equal(BootstrapFailureKind.DomainValidationFailed, outcome.Failure!.Kind);
        Assert.Equal("Bootstrap.InvalidOrigin", outcome.Failure.Code);
        Assert.Contains("foundation-alloc", outcome.Attempt.RetiredOwners);
        Assert.Equal(0, budget.Reserved);
    }

    [Fact]
    public async Task PortableDomainBootstrapper_RejectsMissingOrBlankRequiredHostServicesBeforePublishing()
    {
        PortableDomainBootstrapper bootstrapper = new();
        AllocationBudget budget = new(4096);
        RecordingHostAuthority authority = new()
        {
            HostPrepOwners = ["foundation-alloc"], // intentionally omits "type-info"
        };

        BootstrapOutcome missingOutcome = await bootstrapper.BootstrapBrowserProgramAsync(
            CreateWasmPlan(requiredHostServices: ["foundation-alloc", "type-info", "vfs-broker"]),
            authority,
            budget,
            256);

        Assert.False(missingOutcome.Succeeded);
        Assert.Null(bootstrapper.ActiveBinding);
        Assert.NotNull(missingOutcome.Failure);
        Assert.Equal(BootstrapFailureKind.HostPreparationFailed, missingOutcome.Failure!.Kind);
        Assert.Equal("Bootstrap.MissingRequiredHostServices", missingOutcome.Failure.Code);
        Assert.Contains("type-info", missingOutcome.Failure.Detail, StringComparison.Ordinal);
        Assert.Contains("foundation-alloc", missingOutcome.Attempt.RetiredOwners);
        Assert.Contains("vfs-broker", missingOutcome.Attempt.RetiredOwners);
        Assert.Equal(0, budget.Reserved);

        // Blank entry in RequiredHostServices is also refused cleanly.
        RecordingHostAuthority fullAuthority = new();
        BootstrapOutcome blankEntryOutcome = await bootstrapper.BootstrapBrowserProgramAsync(
            CreateWasmPlan(requiredHostServices: ["foundation-alloc", "   "]),
            fullAuthority,
            budget,
            256);

        Assert.False(blankEntryOutcome.Succeeded);
        Assert.Equal("Bootstrap.MissingRequiredHostServices", blankEntryOutcome.Failure!.Code);
        Assert.Null(bootstrapper.ActiveBinding);
        Assert.Equal(0, budget.Reserved);
    }

    // -------------------------------------------------------------------------
    // Bundle 1 (BUG-CRB-060): StorageProfileDescriptor PositionedRead incarnation
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(IncarnationIdentitySemantics.None, false)]
    [InlineData(IncarnationIdentitySemantics.LocatorOnlyUnqualified, false)]
    [InlineData(IncarnationIdentitySemantics.CanonicalEntryKeyAndSessionIncarnation, true)]
    [InlineData(IncarnationIdentitySemantics.NativeFileIdentity, true)]
    public void StorageProfileDescriptor_PositionedRead_RequiresVerifiedIncarnation(
        IncarnationIdentitySemantics incarnation,
        bool expectedAdmitted)
    {
        StorageProfileDescriptor profile = new()
        {
            RouteKind = StorageRouteKind.BrokerOwnedHandle,
            ByteTransfers = ByteTransferSemantics.PositionedReadOnly,
            LockAdmission = LockAdmissionSemantics.BrowserExclusiveSyncHandle,
            IncarnationIdentity = incarnation,
            Enumeration = NamespaceEnumerationSemantics.DynamicNamespaceEnumeration,
            Updates = UpdateMutationSemantics.ReadOnly,
            TransactionScope = TransactionScopeSemantics.SingleDomainLocalLockersOnly,
            ObservedDurability = ObservedDurabilitySemantics.CloseDoesNotFlush,
            SupportsTruncate = false,
            EvidenceProvenance = "Wave 116 incarnation admission test (II-14 §§3-4).",
        };

        StorageOperationAdmission admission = profile.EvaluateOperation(StorageOperationKind.PositionedRead);
        Assert.Equal(expectedAdmitted, admission.IsAdmitted);
        if (!expectedAdmitted)
        {
            Assert.Equal("UnsupportedStorageCapability.PositionedRead", admission.RefusalReason);
        }

        // Unknown / out-of-range ByteTransferSemantics cast must never be admitted even with verified incarnation.
        if (expectedAdmitted)
        {
            StorageProfileDescriptor unknownTransfer = profile with { ByteTransfers = (ByteTransferSemantics)99 };
            StorageOperationAdmission unknownAdmission = unknownTransfer.EvaluateOperation(StorageOperationKind.PositionedRead);
            Assert.False(unknownAdmission.IsAdmitted);
            Assert.Equal("UnsupportedStorageCapability.PositionedRead", unknownAdmission.RefusalReason);
        }
    }

    // -------------------------------------------------------------------------
    // Bundle 1 (BUG-CRB-060): AllocationBudget & TargetDeclarationValidator
    // -------------------------------------------------------------------------

    [Fact]
    public void AllocationBudget_RejectsNegativeCapacityNegativeReleaseAndOverRelease()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new AllocationBudget(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AllocationBudget(long.MinValue));

        AllocationBudget zeroBudget = new(0);
        Assert.Equal(0, zeroBudget.Capacity);
        Assert.Equal(0, zeroBudget.Remaining);
        Assert.True(zeroBudget.TryReserve(0));
        Assert.False(zeroBudget.TryReserve(1));
        zeroBudget.Release(0);

        AllocationBudget budget = new(100);
        Assert.True(budget.TryReserve(40));
        Assert.Equal(40, budget.Reserved);
        Assert.Equal(60, budget.Remaining);

        // Negative release, long.MinValue (no signed overflow), and over-release all throw without mutating Reserved.
        Assert.Throws<ArgumentOutOfRangeException>(() => budget.Release(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => budget.Release(long.MinValue));
        Assert.Throws<ArgumentOutOfRangeException>(() => budget.Release(41));
        Assert.Equal(40, budget.Reserved);
        Assert.Equal(60, budget.Remaining);

        budget.Release(40);
        Assert.Equal(0, budget.Reserved);
        Assert.Equal(100, budget.Remaining);
    }

    [Fact]
    public void TargetDeclarationValidator_CheckSelfInvariants_RejectsBadAlignmentAndIntraStructOverlaps()
    {
        // All 3 canonical published targets remain self-compatible.
        foreach (TargetDeclaration canonical in TargetDeclarations.All)
        {
            TargetCompatibilityResult self = TargetDeclarationValidator.ValidateCompatibility(canonical, canonical);
            Assert.True(self.IsCompatible, string.Join("; ", self.Mismatches));
        }

        // Non-positive and non-power-of-two Variant.Alignment rejected even when expected == actual.
        foreach (int badAlignment in new[] { 0, -8, 3, 6, 12 })
        {
            TargetDeclaration bad = TargetDeclarations.WindowsX64 with
            {
                Variant = TargetDeclarations.WindowsX64.Variant with { Alignment = badAlignment },
            };
            TargetCompatibilityResult res = TargetDeclarationValidator.ValidateCompatibility(bad, bad);
            Assert.False(res.IsCompatible);
            Assert.Contains(res.Mismatches, m => m.Field == "Variant.Alignment");
        }

        // PayloadOffset overlapping Variant Tag [0, 2) rejected.
        TargetDeclaration payloadOverlapsTag = TargetDeclarations.WindowsX64 with
        {
            Variant = TargetDeclarations.WindowsX64.Variant with { PayloadOffset = 1 },
        };
        TargetCompatibilityResult payloadRes = TargetDeclarationValidator.ValidateCompatibility(payloadOverlapsTag, payloadOverlapsTag);
        Assert.False(payloadRes.IsCompatible);
        Assert.Contains(payloadRes.Mismatches, m => m.Field == "Variant.PayloadOffset");

        // ReservedWordOffsets overlapping Tag, Payload, out-of-range, or each other rejected.
        foreach (int[] badReserved in new[] { new[] { 1, 4, 6 }, new[] { 2, 4, 7 }, new[] { 2, 3, 6 }, new[] { -2, 4, 6 } })
        {
            TargetDeclaration bad = TargetDeclarations.WindowsX64 with
            {
                Variant = TargetDeclarations.WindowsX64.Variant with { ReservedWordOffsets = badReserved },
            };
            TargetCompatibilityResult res = TargetDeclarationValidator.ValidateCompatibility(bad, bad);
            Assert.False(res.IsCompatible);
            Assert.Contains(res.Mismatches, m => m.Field == "Variant.ReservedWordOffsets");
        }

        // Decimal fields overlapping Variant.Tag [0, 2) rejected.
        TargetDeclaration[] badDecimals =
        [
            TargetDeclarations.WindowsX64 with { Decimal = TargetDeclarations.WindowsX64.Decimal with { ScaleOffset = 0 } },
            TargetDeclarations.WindowsX64 with { Decimal = TargetDeclarations.WindowsX64.Decimal with { SignOffset = 1 } },
            TargetDeclarations.WindowsX64 with { Decimal = TargetDeclarations.WindowsX64.Decimal with { High32Offset = 0 } },
            TargetDeclarations.WindowsX64 with { Decimal = TargetDeclarations.WindowsX64.Decimal with { Low64Offset = 1 } },
        ];
        string[] expectedFields = ["Decimal.ScaleOffset", "Decimal.SignOffset", "Decimal.High32Offset", "Decimal.Low64Offset"];
        for (int i = 0; i < badDecimals.Length; i++)
        {
            TargetCompatibilityResult res = TargetDeclarationValidator.ValidateCompatibility(badDecimals[i], badDecimals[i]);
            Assert.False(res.IsCompatible);
            Assert.Contains(res.Mismatches, m => m.Field == expectedFields[i]);
        }

        // Signed int overflow bypasses and RecordPointer0 overlapping Variant.Tag / ReservedWords rejected (Gate 4 Finding 3).
        TargetDeclaration rp0Overflow = TargetDeclarations.WindowsX64 with
        {
            Variant = TargetDeclarations.WindowsX64.Variant with { RecordPointer0Offset = int.MaxValue, RecordPointer1Offset = 16 },
        };
        Assert.Contains(
            TargetDeclarationValidator.ValidateCompatibility(rp0Overflow, rp0Overflow).Mismatches,
            m => m.Field == "Variant.RecordPointerOffsets");

        TargetDeclaration rp1Overflow = TargetDeclarations.WindowsX64 with
        {
            Variant = TargetDeclarations.WindowsX64.Variant with { RecordPointer0Offset = 8, RecordPointer1Offset = int.MaxValue },
        };
        Assert.Contains(
            TargetDeclarationValidator.ValidateCompatibility(rp1Overflow, rp1Overflow).Mismatches,
            m => m.Field == "Variant.RecordPointerOffsets");

        TargetDeclaration rp0OverlapsTag = TargetDeclarations.WindowsX64 with
        {
            Variant = TargetDeclarations.WindowsX64.Variant with { RecordPointer0Offset = 0, RecordPointer1Offset = 8 },
        };
        Assert.Contains(
            TargetDeclarationValidator.ValidateCompatibility(rp0OverlapsTag, rp0OverlapsTag).Mismatches,
            m => m.Field == "Variant.RecordPointerOffsets");

        TargetDeclaration saDataOverflow = TargetDeclarations.WindowsX64 with
        {
            SafeArray = TargetDeclarations.WindowsX64.SafeArray with { DataOffset = int.MaxValue },
        };
        Assert.Contains(
            TargetDeclarationValidator.ValidateCompatibility(saDataOverflow, saDataOverflow).Mismatches,
            m => m.Field == "SafeArray.BoundsOffset");
    }

    // -------------------------------------------------------------------------
    // Bundle 2 (BUG-CRB-068): PageCache.RefreshFromFile time-travel, pruning,
    //                         and SkippedActiveLoadPages receipt
    // -------------------------------------------------------------------------

    [Fact]
    public void PageCache_RefreshFromFile_PreventsReadViewTimeTravelAndPrunesPromptlyWithCleanConservation()
    {
        var file = new ControlledFile(PageSize);
        file.Set(2, Filled(0x11));
        var cache = new PageCache(file, file.Incarnation, PageSize, frameCount: 8);

        // Pin V0 of page 2 and register r0 at serial 0.
        ImageId v0;
        using (PagePin pin0 = cache.Pin(2).Pin!)
        {
            v0 = pin0.Image;
            Assert.Equal((byte)0x11, pin0.Bytes[0]);
        }
        ReadView r0 = cache.RegisterView().View!;
        Assert.Equal(0UL, r0.Serial);

        // First RefreshFromFile advances page 2 to unbacked V1 (serial 1); V0 stays retained for r0.
        file.Set(2, Filled(0x22));
        ExternalInvalidationReceipt firstReceipt = cache.RefreshFromFile([2UL]);
        Assert.Contains(2UL, firstReceipt.InvalidatedPages);
        Assert.Contains(2UL, firstReceipt.RetainedSnapshotPages);
        Assert.Empty(firstReceipt.SkippedActiveLoadPages);

        // Register r1 at serial 1 WITHOUT pinning V1 (V1 stays unbacked).
        ReadView r1 = cache.RegisterView().View!;
        Assert.Equal(1UL, r1.Serial);

        // Second RefreshFromFile retires unbacked V1 (serial 2) while both r0 and r1 are active.
        file.Set(2, Filled(0x33));
        ExternalInvalidationReceipt secondReceipt = cache.RefreshFromFile([2UL]);
        Assert.Contains(2UL, secondReceipt.InvalidatedPages);
        Assert.Empty(secondReceipt.SkippedActiveLoadPages);
        Assert.Empty(cache.CheckConservation().Violations);

        // r1 MUST get null / NoSource — never time-travel backward to V0 (0x11)!
        Assert.Null(r1.Resolve(2));
        Assert.Equal(PinFailureKind.NoSource, r1.Pin(2).Failure);
        using (PinLeaseResult lease1 = r1.PinLease(2))
        {
            Assert.False(lease1.Succeeded);
            Assert.Equal(PinFailureKind.NoSource, lease1.Failure);
        }

        // r0 STILL resolves and pins its preserved V0 (0x11).
        Assert.Equal(v0, r0.Resolve(2));
        using (PagePin snap0 = r0.Pin(2).Pin!)
        {
            Assert.Equal((byte)0x11, snap0.Bytes[0]);
        }

        // Disposing r0 while r1 (in lost range [1, 2)) stays alive must immediately prune V0 history ownership!
        r0.Dispose();
        PageCache.CacheRetentionSnapshot retentionAfterR0 = cache.CaptureRetentionAccounting();
        Assert.Equal(0, retentionAfterR0.RetainedHistoryImages);
        Assert.Equal(0, retentionAfterR0.OwnedDistinctImages);
        Assert.Empty(cache.CheckConservation().Violations);

        // r1 still gets NoSource even after V0 history was pruned.
        Assert.Null(r1.Resolve(2));
        Assert.Equal(PinFailureKind.NoSource, r1.Pin(2).Failure);

        r1.Dispose();

        // Fresh live pin reads the new disk image (0x33) and cache settles cleanly.
        using (PagePin fresh = cache.Pin(2).Pin!)
        {
            Assert.Equal((byte)0x33, fresh.Bytes[0]);
        }
        Conservation.Settled(cache);
    }

    [Fact]
    public async Task PageCache_RefreshFromFile_ReturnsReceiptWithSkippedActiveLoadPages()
    {
        var file = new ControlledFile(PageSize);
        file.Set(2, Filled(0x12));
        file.Set(3, Filled(0x13));
        var source = new GatedPageSource(file) { BlockPage = 3UL };
        var cache = new PageCache(source, file.Incarnation, PageSize, frameCount: 8);

        // Prime page 2 so it is resident and readable.
        using (PagePin p2 = cache.Pin(2).Pin!)
        {
            Assert.Equal((byte)0x12, p2.Bytes[0]);
        }

        // Start a blocked active native load on page 3.
        Task<PinResult> load3Task = Task.Factory.StartNew(
            () => cache.Pin(3),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        Assert.True(source.LoadStarted.Wait(TimeSpan.FromSeconds(30)));

        // Overwrite both pages on disk and call RefreshFromFile([2, 3]).
        file.Set(2, Filled(0x22));
        file.Set(3, Filled(0x23));
        ExternalInvalidationReceipt receipt = cache.RefreshFromFile([2UL, 3UL]);

        Assert.False(receipt.SessionClosed);
        Assert.Contains(2UL, receipt.InvalidatedPages);
        Assert.DoesNotContain(3UL, receipt.InvalidatedPages);
        Assert.Contains(3UL, receipt.SkippedActiveLoadPages);

        // Unblock page 3's load and settle it cleanly.
        source.AllowFinish.Set();
        using (PagePin loaded3 = (await load3Task.WaitAsync(TimeSpan.FromSeconds(30))).Pin!)
        {
            Assert.NotNull(loaded3);
        }

        // Page 2 reloads fresh (0x22); re-running RefreshFromFile on the skipped page 3 now invalidates it too.
        using (PagePin p2Fresh = cache.Pin(2).Pin!)
        {
            Assert.Equal((byte)0x22, p2Fresh.Bytes[0]);
        }

        ExternalInvalidationReceipt retryReceipt = cache.RefreshFromFile(receipt.SkippedActiveLoadPages);
        Assert.Contains(3UL, retryReceipt.InvalidatedPages);
        Assert.Empty(retryReceipt.SkippedActiveLoadPages);

        using (PagePin p3Fresh = cache.Pin(3).Pin!)
        {
            Assert.Equal((byte)0x23, p3Fresh.Bytes[0]);
        }

        Conservation.Settled(cache);
    }

    private sealed class GatedPageSource(ControlledFile backing) : IPageSource
    {
        public ulong? BlockPage { get; set; }
        public ManualResetEventSlim LoadStarted { get; } = new(false);
        public ManualResetEventSlim AllowFinish { get; } = new(false);

        public PageLoad Load(ImageId image, Memory<byte> frame, CancellationToken unwanted)
        {
            if (BlockPage == image.Page.PageNumber)
            {
                LoadStarted.Set();
                AllowFinish.Wait(TimeSpan.FromSeconds(30), CancellationToken.None);
            }
            return backing.Load(image, frame, unwanted);
        }
    }

    private sealed class RecordingHostAuthority : IPortableHostAuthority
    {
        public bool EngineLatchHeld { get; set; }
        public bool FailStoragePrep { get; set; }
        public bool ThrowOnRetire { get; set; }
        public IReadOnlyList<string> HostPrepOwners { get; set; } = ["foundation-alloc", "type-info"];
        public IReadOnlyList<string> StoragePrepOwners { get; set; } = ["vfs-broker"];
        public Action? AfterHostPrep { get; set; }
        public Action? AfterProbe { get; set; }
        public Action? AfterRuntimeBind { get; set; }

        public int HostPrepCalls { get; private set; }
        public int ProbeCalls { get; private set; }
        public int BindCalls { get; private set; }
        public int StorageCalls { get; private set; }
        public List<IReadOnlyList<string>> RetireInvocations { get; } = [];

        public bool IsEngineLatchHeld() => EngineLatchHeld;

        public Task<PreparationStepOutcome> PrepareHostServicesAsync(
            BrowserDeploymentPlan plan,
            BootstrapAttempt attempt,
            CancellationToken cancellationToken)
        {
            HostPrepCalls++;
            AfterHostPrep?.Invoke();
            return Task.FromResult(PreparationStepOutcome.Success(HostPrepOwners, ["aux-compiler-scratch"]));
        }

        public Task<CrossOriginIsolationProbeResult> ProbeSharedMemoryCellAsync(
            BrowserDeploymentPlan plan,
            BootstrapAttempt attempt,
            CancellationToken cancellationToken)
        {
            ProbeCalls++;
            AfterProbe?.Invoke();
            return Task.FromResult(new CrossOriginIsolationProbeResult
            {
                CallerOriginMatchesBroker = true,
                SameAgentCluster = true,
                EffectiveCrossOriginIsolated = true,
                SharedCellWriteObserved = true,
                AtomicsWaitSupported = true,
            });
        }

        public Task<PreparationStepOutcome> BindRuntimeOwnerAsync(
            BrowserDeploymentPlan plan,
            ProgramGenerationId candidateGeneration,
            BootstrapAttempt attempt,
            CancellationToken cancellationToken)
        {
            BindCalls++;
            AfterRuntimeBind?.Invoke();
            return Task.FromResult(PreparationStepOutcome.Success(["runtime-owner-binding"]));
        }

        public Task<PreparationStepOutcome> PrepareStorageRoutesAsync(
            BrowserDeploymentPlan plan,
            BootstrapAttempt attempt,
            CancellationToken cancellationToken)
        {
            StorageCalls++;
            if (FailStoragePrep)
            {
                return Task.FromResult(PreparationStepOutcome.Fail("Injected storage failure.", ["partial-storage-handle"]));
            }
            return Task.FromResult(PreparationStepOutcome.Success(StoragePrepOwners));
        }

        public Task<IReadOnlyList<string>> RetireOwnersAsync(
            IReadOnlyList<string> owners,
            CancellationToken cancellationToken)
        {
            RetireInvocations.Add([.. owners]);
            if (ThrowOnRetire)
            {
                throw new InvalidOperationException("Simulated RetireOwnersAsync host fault.");
            }
            return Task.FromResult<IReadOnlyList<string>>([]);
        }
    }
}
