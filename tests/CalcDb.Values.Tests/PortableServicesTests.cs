using CalcDb.Foundation;
using CalcDb.Values.Portable;

namespace CalcDb.Values.Tests;

/// <summary>
/// W-02/portable-services (xchk; II-13 §§6–14, 26–32; II-14 §§1–2; T-INT-33..46/56/57; T-PLAT-01/02):
/// constructed-model verification of portable Automation metadata/binding, dispatch &amp; ByRef call frames,
/// enumeration, rich error slots, class factories &amp; host-extension registries, and event connection points.
/// Every portable service carries <see cref="PortableServiceProvenance.IsObservedPortableRuntime"/> == <c>false</c>
/// until live <c>wasm32</c> / non-Windows <c>CalcVBA</c> <c>I-FOUNDATION-1</c>/<c>I-HOST-1</c> qualification runs.
/// </summary>
public sealed class PortableServicesTests
{
    private static readonly Guid LibId = new("A1000000-0000-4000-8000-000000000001");
    private static readonly Guid BaseInterfaceId = new("A1000000-0000-4000-8000-000000000010");
    private static readonly Guid FieldInterfaceId = new("A1000000-0000-4000-8000-000000000011");
    private static readonly Guid EventsInterfaceId = new("A1000000-0000-4000-8000-000000000012");
    private static readonly Guid AltEventsInterfaceId = new("A1000000-0000-4000-8000-000000000013");
    private static readonly Guid FieldCoclassId = new("A1000000-0000-4000-8000-000000000020");
    private static readonly Guid SecondaryCoclassId = new("A1000000-0000-4000-8000-000000000021");

    private static readonly AllocatorDomainDescriptor WasmAllocators = new(
        "wasm-bstr-alloc",
        "wasm-safearray-alloc",
        "wasm-taskmem-alloc",
        "wasm-internal-alloc");

    private static DomainParticipantContext CreateWasmDomain(
        ulong generation = 1,
        string memoryDomain = "wasm-mem-A",
        string callDomain = "wasm-table-A",
        AllocatorDomainDescriptor? allocators = null) =>
        new(
            new ProgramGenerationId(generation),
            new MemoryDomainId(memoryDomain),
            new CallDomainId(callDomain),
            allocators ?? WasmAllocators,
            new RuntimeOwnerId("calcvba-wasm32-runtime"));

    private static PortableTypeLibrary BuildSampleTypeLibrary(TargetDeclaration? target = null)
    {
        TargetDeclaration effective = target ?? TargetDeclarations.Wasm32Ilp32;
        PortableTypeDescriptor[] types =
        [
            new PortableTypeDescriptor
            {
                TypeId = BaseInterfaceId,
                Name = "_BaseObject",
                Kind = PortableTypeKind.Interface,
                Members =
                [
                    new PortableMemberDescriptor
                    {
                        DispId = 100,
                        Name = "Name",
                        InvokeKind = PortableInvokeKind.PropertyGet,
                        ReturnType = VarType.Bstr,
                        VtableSlot = 7,
                    },
                ],
            },
            new PortableTypeDescriptor
            {
                TypeId = FieldInterfaceId,
                Name = "_Field",
                Kind = PortableTypeKind.Dispatch,
                BaseTypeId = BaseInterfaceId,
                Members =
                [
                    new PortableMemberDescriptor
                    {
                        DispId = PortableHResults.DISPID_VALUE,
                        Name = "Value",
                        InvokeKind = PortableInvokeKind.PropertyGet,
                        ReturnType = VarType.Variant,
                        VtableSlot = 8,
                    },
                    new PortableMemberDescriptor
                    {
                        DispId = PortableHResults.DISPID_VALUE,
                        Name = "Value",
                        InvokeKind = PortableInvokeKind.PropertyPut,
                        ReturnType = VarType.Empty,
                        VtableSlot = 9,
                        Parameters =
                        [
                            new PortableParameterDescriptor
                            {
                                Name = "rhs",
                                Ordinal = 0,
                                DeclaredType = VarType.Variant,
                            },
                        ],
                    },
                    new PortableMemberDescriptor
                    {
                        DispId = 10,
                        Name = "Item",
                        InvokeKind = PortableInvokeKind.PropertyGet,
                        ReturnType = VarType.Variant,
                        VtableSlot = 10,
                        Parameters =
                        [
                            new PortableParameterDescriptor
                            {
                                Name = "Index",
                                Ordinal = 0,
                                DeclaredType = VarType.I4,
                            },
                        ],
                    },
                    new PortableMemberDescriptor
                    {
                        DispId = 10,
                        Name = "Item",
                        InvokeKind = PortableInvokeKind.PropertyPut,
                        ReturnType = VarType.Empty,
                        VtableSlot = 11,
                        Parameters =
                        [
                            new PortableParameterDescriptor
                            {
                                Name = "Index",
                                Ordinal = 0,
                                DeclaredType = VarType.I4,
                            },
                            new PortableParameterDescriptor
                            {
                                Name = "rhs",
                                Ordinal = 1,
                                DeclaredType = VarType.Variant,
                            },
                        ],
                    },
                    new PortableMemberDescriptor
                    {
                        DispId = 20,
                        Name = "Compute",
                        InvokeKind = PortableInvokeKind.Method,
                        ReturnType = VarType.Variant,
                        VtableSlot = null, // Dispatch-only member: no invented vtable slot (T-INT-03).
                        Parameters =
                        [
                            new PortableParameterDescriptor
                            {
                                Name = "Left",
                                Ordinal = 0,
                                DeclaredType = VarType.I4,
                            },
                            new PortableParameterDescriptor
                            {
                                Name = "Right",
                                Ordinal = 1,
                                DeclaredType = VarType.I4,
                                Flags = PortableParameterAttributes.In | PortableParameterAttributes.Optional | PortableParameterAttributes.HasDefault,
                                DefaultValueFactory = static () => OwnedVariant.FromInt32(10),
                            },
                            new PortableParameterDescriptor
                            {
                                Name = "Label",
                                Ordinal = 2,
                                DeclaredType = VarType.Bstr,
                                Flags = PortableParameterAttributes.In | PortableParameterAttributes.Optional,
                            },
                        ],
                    },
                    new PortableMemberDescriptor
                    {
                        DispId = 21,
                        Name = "SwapByRef",
                        InvokeKind = PortableInvokeKind.Method,
                        ReturnType = VarType.I4,
                        VtableSlot = 12,
                        Parameters =
                        [
                            new PortableParameterDescriptor
                            {
                                Name = "First",
                                Ordinal = 0,
                                DeclaredType = VarType.Variant,
                                Flags = PortableParameterAttributes.In | PortableParameterAttributes.Out,
                                IsByRef = true,
                            },
                            new PortableParameterDescriptor
                            {
                                Name = "Second",
                                Ordinal = 1,
                                DeclaredType = VarType.Variant,
                                Flags = PortableParameterAttributes.In | PortableParameterAttributes.Out,
                                IsByRef = true,
                            },
                        ],
                    },
                    new PortableMemberDescriptor
                    {
                        DispId = 22,
                        Name = "NoNamedArgsMethod",
                        InvokeKind = PortableInvokeKind.Method,
                        ReturnType = VarType.I4,
                        SupportsNamedArguments = false,
                        Parameters =
                        [
                            new PortableParameterDescriptor
                            {
                                Name = "Arg",
                                Ordinal = 0,
                                DeclaredType = VarType.I4,
                            },
                        ],
                    },
                    new PortableMemberDescriptor
                    {
                        DispId = 23,
                        Name = "EchoVariant",
                        InvokeKind = PortableInvokeKind.Method,
                        ReturnType = VarType.Variant,
                        Parameters =
                        [
                            new PortableParameterDescriptor
                            {
                                Name = "Payload",
                                Ordinal = 0,
                                DeclaredType = VarType.Variant,
                            },
                        ],
                    },
                    new PortableMemberDescriptor
                    {
                        DispId = 24,
                        Name = "WriteOnlyProp",
                        InvokeKind = PortableInvokeKind.PropertyPut,
                        ReturnType = VarType.Empty,
                        Parameters =
                        [
                            new PortableParameterDescriptor
                            {
                                Name = "Key",
                                Ordinal = 0,
                                DeclaredType = VarType.Bstr,
                            },
                            new PortableParameterDescriptor
                            {
                                Name = "rhs",
                                Ordinal = 1,
                                DeclaredType = VarType.Variant,
                            },
                        ],
                    },
                ],
            },
            new PortableTypeDescriptor
            {
                TypeId = EventsInterfaceId,
                Name = "RecordsetEvents",
                Kind = PortableTypeKind.Dispatch,
                Members =
                [
                    new PortableMemberDescriptor
                    {
                        DispId = 1,
                        Name = "WillMove",
                        InvokeKind = PortableInvokeKind.Method,
                        ReturnType = VarType.Empty,
                    },
                ],
            },
            new PortableTypeDescriptor
            {
                TypeId = FieldCoclassId,
                Name = "Field",
                Kind = PortableTypeKind.Coclass,
                DefaultInterfaceId = FieldInterfaceId,
                SourceInterfaceId = EventsInterfaceId,
            },
        ];

        PortableServiceResult<PortableTypeLibrary> created = PortableTypeLibrary.Create(
            LibId,
            "CalcDbPortableTestLib",
            effective,
            effective,
            types);
        Assert.True(created.Succeeded, created.Failure?.Message);
        return created.Value!;
    }

    private static async Task<ActiveDeploymentBinding> BootstrapWasmBindingAsync(
        PortableDomainBootstrapper bootstrapper,
        string memoryDomain = "wasm-mem-A",
        string callDomain = "wasm-table-A")
    {
        BrowserDeploymentPlan plan = new()
        {
            TargetKind = DeploymentTargetKind.Wasm32Browser,
            ExpectedTarget = TargetDeclarations.Wasm32Ilp32,
            ActualTarget = TargetDeclarations.Wasm32Ilp32,
            MemoryDomain = new MemoryDomainId(memoryDomain),
            CallDomain = new CallDomainId(callDomain),
            Allocators = WasmAllocators,
            RuntimeOwner = new RuntimeOwnerId("calcvba-wasm32-runtime"),
            ExecutionProfile = new BrowserExecutionProfile
            {
                CallerWorkerId = "caller-worker-1",
                LifecycleSupervisorId = "ui-supervisor-window",
                StorageBrokerId = "vfs-broker-worker-1",
                StorageBrokerCanInvokeRuntime = false,
                SuspensionPolicy = SuspensionPolicy.BlockedCallerLocal,
                IsPrestagedOnly = false,
                DefaultDatabaseRoute = StorageRouteKind.BrokerOwnedHandle,
            },
            StorageProfile = new StorageProfileDescriptor
            {
                RouteKind = StorageRouteKind.BrokerOwnedHandle,
                ByteTransfers = ByteTransferSemantics.PositionedReadWriteWithProvedPrefix,
                LockAdmission = LockAdmissionSemantics.BrowserExclusiveSyncHandle,
                IncarnationIdentity = IncarnationIdentitySemantics.CanonicalEntryKeyAndSessionIncarnation,
                Enumeration = NamespaceEnumerationSemantics.DynamicNamespaceEnumeration,
                Updates = UpdateMutationSemantics.CreateAndInPlaceWrite,
                TransactionScope = TransactionScopeSemantics.SingleDomainLocalLockersOnly,
                ObservedDurability = ObservedDurabilitySemantics.ExplicitFlushAttemptsDeviceTransfer,
                SupportsTruncate = true,
                EvidenceProvenance = "Constructed W-02/portable-services fixture (pending R-WASM-1).",
            },
            Origin = "https://calcdb.local",
            RequiredHostServices = ["foundation-alloc", "type-info", "vfs-broker", "udf-host"],
        };

        BootstrapOutcome outcome = await bootstrapper.BootstrapBrowserProgramAsync(
            plan,
            new StubPortableHostAuthority(),
            new AllocationBudget(4096),
            256);
        Assert.True(outcome.Succeeded, outcome.Failure?.Detail);
        return outcome.ActiveBinding!;
    }

    // -------------------------------------------------------------------------
    // 1. FND-TYPE: Portable Type Metadata & Binding (T-INT-33/34/42, T-PLAT-01)
    // -------------------------------------------------------------------------

    [Fact]
    public void TypeLibrary_validates_all_canonical_targets_honest_provenance_and_rejects_mismatches()
    {
        foreach (TargetDeclaration target in TargetDeclarations.All)
        {
            PortableTypeLibrary lib = BuildSampleTypeLibrary(target);
            Assert.Equal(target, lib.TargetDeclaration);
            Assert.False(lib.Provenance.IsObservedPortableRuntime);
            Assert.Contains("Constructed-model", lib.Provenance.ScopeDescription, StringComparison.Ordinal);
            Assert.Equal(4, lib.TypeCount);
            Assert.True(lib.TryGetTypeInfo(FieldInterfaceId, out PortableTypeInfo? fieldInfo));
            Assert.NotNull(fieldInfo);
            Assert.Equal(target, fieldInfo!.TargetDeclaration);
            Assert.False(fieldInfo.Provenance.IsObservedPortableRuntime);
            Assert.Equal((lib, 1), fieldInfo.GetContainingTypeLib());
        }

        // Cross-target ABI mismatch is refused before any metadata object is published.
        PortableServiceResult<PortableTypeLibrary> abiMismatch = PortableTypeLibrary.Create(
            LibId,
            "MismatchLib",
            TargetDeclarations.Wasm32Ilp32,
            TargetDeclarations.WindowsX64,
            []);
        Assert.False(abiMismatch.Succeeded);
        Assert.Equal(PortableHResults.E_INVALIDARG, abiMismatch.HResult);
        Assert.Equal("TypeLib.TargetAbiMismatch", abiMismatch.Failure!.Code);

        // Unresolved BaseTypeId is rejected cleanly.
        PortableServiceResult<PortableTypeLibrary> brokenBase = PortableTypeLibrary.Create(
            LibId,
            "BrokenGraphLib",
            TargetDeclarations.PortableNativeLp64,
            TargetDeclarations.PortableNativeLp64,
            [
                new PortableTypeDescriptor
                {
                    TypeId = FieldInterfaceId,
                    Name = "_Field",
                    Kind = PortableTypeKind.Dispatch,
                    BaseTypeId = BaseInterfaceId, // Missing!
                },
            ]);
        Assert.False(brokenBase.Succeeded);
        Assert.Equal(PortableHResults.TYPE_E_ELEMENTNOTFOUND, brokenBase.HResult);
        Assert.Equal("TypeLib.UnresolvedBaseType", brokenBase.Failure!.Code);
    }

    [Fact]
    public void TypeInfo_resolves_names_default_member_indexed_properties_and_tracks_descriptor_leases()
    {
        PortableTypeLibrary lib = BuildSampleTypeLibrary(TargetDeclarations.Wasm32Ilp32);
        Assert.True(lib.TryGetTypeInfo(FieldInterfaceId, out PortableTypeInfo? fieldInfo));
        Assert.True(lib.TryGetTypeInfo(FieldCoclassId, out PortableTypeInfo? coclassInfo));

        // Case-insensitive GetIDsOfNames for member + parameter names, plus inherited base member.
        PortableServiceResult<int[]> computeIds = fieldInfo!.GetIDsOfNames(["cOmPuTe", "label", "LEFT"]);
        Assert.True(computeIds.Succeeded);
        Assert.Equal([20, 2, 0], computeIds.Value!);

        PortableServiceResult<int[]> inheritedNameId = fieldInfo.GetIDsOfNames(["NAME"]);
        Assert.True(inheritedNameId.Succeeded);
        Assert.Equal([100], inheritedNameId.Value!);

        // Coclass resolves through its DefaultInterfaceId.
        PortableServiceResult<int[]> coclassValueId = coclassInfo!.GetIDsOfNames(["value"]);
        Assert.True(coclassValueId.Succeeded);
        Assert.Equal([PortableHResults.DISPID_VALUE], coclassValueId.Value!);

        // Missing member / missing parameter return DISP_E_UNKNOWNNAME with DISPID_UNKNOWN (-1).
        PortableServiceResult<int[]> unknownMember = fieldInfo.GetIDsOfNames(["DoesNotExist"]);
        Assert.False(unknownMember.Succeeded);
        Assert.Equal(PortableHResults.DISP_E_UNKNOWNNAME, unknownMember.HResult);
        Assert.Equal([PortableHResults.DISPID_UNKNOWN], unknownMember.Value!);

        PortableServiceResult<int[]> unknownParam = fieldInfo.GetIDsOfNames(["Compute", "Left", "GhostParam"]);
        Assert.False(unknownParam.Succeeded);
        Assert.Equal(PortableHResults.DISP_E_UNKNOWNNAME, unknownParam.HResult);
        Assert.Equal([20, 0, PortableHResults.DISPID_UNKNOWN], unknownParam.Value!);

        // GetNames omits the rhs value parameter on PropertyPut (II-13 §11 fnd-getnames), verified on write-only PropertyPut.
        PortableServiceResult<IReadOnlyList<string>> itemNames = fieldInfo.GetNames(10);
        Assert.True(itemNames.Succeeded);
        Assert.Equal(["Item", "Index"], itemNames.Value);

        PortableServiceResult<IReadOnlyList<string>> writeOnlyPutNames = fieldInfo.GetNames(24);
        Assert.True(writeOnlyPutNames.Succeeded);
        Assert.Equal(["WriteOnlyProp", "Key"], writeOnlyPutNames.Value);

        // Default member (DISPID_VALUE = 0), indexed property flags, and wrong invoke-kind / arity diagnostics.
        PortableServiceResult<PortableMemberDescriptor> defGet = fieldInfo.ResolveDefaultMember(PortableInvokeKind.PropertyGet, 0);
        Assert.True(defGet.Succeeded);
        Assert.True(defGet.Value!.IsDefaultMember);
        Assert.False(defGet.Value.IsIndexedProperty);

        PortableServiceResult<PortableMemberDescriptor> indexedPut = fieldInfo.ResolveMember(10, PortableInvokeKind.PropertyPut, 2);
        Assert.True(indexedPut.Succeeded);
        Assert.True(indexedPut.Value!.IsIndexedProperty);

        PortableServiceResult<PortableMemberDescriptor> wrongKind = fieldInfo.ResolveMember(100, PortableInvokeKind.PropertyPut, 1);
        Assert.False(wrongKind.Succeeded);
        Assert.Equal(PortableHResults.DISP_E_MEMBERNOTFOUND, wrongKind.HResult);

        PortableServiceResult<PortableMemberDescriptor> wrongArity = fieldInfo.ResolveMember(20, PortableInvokeKind.Method, 0);
        Assert.False(wrongArity.Succeeded);
        Assert.Equal(PortableHResults.DISP_E_BADPARAMCOUNT, wrongArity.HResult);

        // Dispatch-only member retains VtableSlot == null (T-INT-03).
        PortableServiceResult<PortableMemberDescriptor> dispatchOnly = fieldInfo.ResolveMember(20, PortableInvokeKind.Method, 1);
        Assert.True(dispatchOnly.Succeeded);
        Assert.Null(dispatchOnly.Value!.VtableSlot);

        // GetRefTypeInfo traverses graph and descriptor leases track active ownership (double-dispose safe).
        Assert.True(fieldInfo.GetRefTypeInfo(BaseInterfaceId).Succeeded);
        Assert.Equal(PortableHResults.TYPE_E_ELEMENTNOTFOUND, fieldInfo.GetRefTypeInfo(Guid.NewGuid()).HResult);

        PortableDescriptorLease<PortableTypeDescriptor> typeLease = fieldInfo.AcquireTypeAttrLease();
        PortableServiceResult<PortableDescriptorLease<PortableMemberDescriptor>> funcLease = fieldInfo.AcquireFuncDescLease(0);
        Assert.True(funcLease.Succeeded);
        Assert.Equal(2, fieldInfo.ActiveLeaseCount);
        Assert.Equal(2, lib.TotalActiveLeases);

        funcLease.Value!.Dispose();
        funcLease.Value.Dispose(); // Idempotent.
        Assert.Equal(1, fieldInfo.ActiveLeaseCount);
        typeLease.Dispose();
        Assert.Equal(0, fieldInfo.ActiveLeaseCount);
        Assert.Equal(0, lib.TotalActiveLeases);
    }

    // -------------------------------------------------------------------------
    // 2. FND-DISPATCH: Dispatch, Scalars/DECIMAL/BSTR, ByRef, Capture (T-INT-33..38/42/43, T-PLAT-01/02)
    // -------------------------------------------------------------------------

    [Fact]
    public unsafe void Dispatch_preserves_scalars_decimal_overlay_and_exact_bstrs_without_json_substitution()
    {
        PortableTypeLibrary lib = BuildSampleTypeLibrary(TargetDeclarations.Wasm32Ilp32);
        Assert.True(lib.TryGetTypeInfo(FieldInterfaceId, out PortableTypeInfo? fieldInfo));
        DomainParticipantContext domain = CreateWasmDomain();
        PortableDispatchCoordinator dispatch = new(fieldInfo!, domain, TargetDeclarations.Wasm32Ilp32);
        AllocationBudget budget = new(64 * 1024);

        // T-INT-34: negative DECIMAL with nonzero Hi32=1, Mid32=0x23456789, Lo32=0xABCDEF01, scale=4 (II-13 §7 F-143).
        DecimalValue f143Decimal = new(Scale: 4, Negative: true, High32: 1, Low64: 0x23456789ABCDEF01UL);
        using OwnedVariant decIn = OwnedVariant.FromDecimal(f143Decimal);
        using PortableDispatchInvokeResult decOut = dispatch.Invoke(
            23,
            PortableInvokeKind.Method,
            PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(decIn)]),
            0x0409,
            budget,
            static frame => PortableServiceResult.Ok<OwnedVariant?>(frame.Arguments[0].Value.CopyPreservingReference()));
        Assert.True(decOut.Succeeded);
        Assert.Equal(CaptureBranch.NoForeignCode, decOut.CaptureBranches[0]);
        Assert.Equal(VarType.Decimal, decOut.ReturnValue!.Type);
        Assert.Equal(f143Decimal, decOut.ReturnValue.AsDecimal());

        // T-INT-35/36: embedded null + unpaired surrogate, odd-byte binary BSTR {0x41, 0x00, 0xFF}, null vs empty BSTR.
        char[] trickyChars = ['A', '\0', '\uD800', '\u03A9'];
        using OwnedVariant textIn = OwnedVariant.FromText(trickyChars);
        using OwnedVariant oddBinIn = OwnedVariant.FromBstrBytes([0x41, 0x00, 0xFF]);
        using OwnedVariant nullBstrIn = OwnedVariant.NullBstr();
        using OwnedVariant emptyBstrIn = OwnedVariant.FromBstrBytes([]);

        foreach ((OwnedVariant input, byte[]? expectedBytes) in new (OwnedVariant, byte[]?)[]
                 {
                     (textIn, System.Runtime.InteropServices.MemoryMarshal.AsBytes<char>(trickyChars).ToArray()),
                     (oddBinIn, [0x41, 0x00, 0xFF]),
                     (nullBstrIn, null),
                     (emptyBstrIn, []),
                 })
        {
            using PortableDispatchInvokeResult res = dispatch.Invoke(
                23,
                PortableInvokeKind.Method,
                PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(input)]),
                0x0409,
                budget,
                frame =>
                {
                    Assert.Equal(expectedBytes, frame.Arguments[0].Value.BstrBytes());
                    CaptureResult outCap = ValueCapture.Capture(frame.Arguments[0].Value.Pointer, CaptureContract.ByValue, AllocationBudget.Unbounded());
                    Assert.True(outCap.Succeeded);
                    return PortableServiceResult.Ok<OwnedVariant?>(outCap.Value);
                });
            Assert.True(res.Succeeded);
            Assert.Equal(CaptureBranch.NoForeignCode, res.CaptureBranches[0]);
            Assert.Equal(VarType.Bstr, res.ReturnValue!.Type);
            Assert.Equal(expectedBytes, res.ReturnValue.BstrBytes());
        }

        // T-INT-33: round-trip every supported scalar tag (I2, I4, UI1, R4, R8, Bool, Currency, Date, Null, Empty, Error).
        OwnedVariant[] scalars =
        [
            OwnedVariant.Empty(),
            OwnedVariant.Null(),
            OwnedVariant.FromByte(250),
            OwnedVariant.FromInt16(-32000),
            OwnedVariant.FromInt32(123456789),
            OwnedVariant.FromSingle(3.25f),
            OwnedVariant.FromDouble(-9876.54321),
            OwnedVariant.FromBoolean(true),
            OwnedVariant.FromCurrency(1234567890L),
            OwnedVariant.FromDate(45678.5),
            OwnedVariant.FromError(PortableHResults.DISP_E_PARAMNOTFOUND),
        ];
        try
        {
            foreach (OwnedVariant scalar in scalars)
            {
                using PortableDispatchInvokeResult res = dispatch.Invoke(
                    23,
                    PortableInvokeKind.Method,
                    PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(scalar)]),
                    0x0409,
                    budget,
                    static frame => PortableServiceResult.Ok<OwnedVariant?>(frame.Arguments[0].Value.CopyPreservingReference()));
                Assert.True(res.Succeeded);
                Assert.Equal(scalar.Type, res.ReturnValue!.Type);
            }
        }
        finally
        {
            foreach (OwnedVariant s in scalars)
            {
                s.Dispose();
            }
        }

        Assert.Equal(0, budget.Reserved);
    }

    [Fact]
    public unsafe void Dispatch_binds_positional_named_property_put_defaults_and_reports_arg_errors_with_clean_cleanup()
    {
        PortableTypeLibrary lib = BuildSampleTypeLibrary(TargetDeclarations.PortableNativeLp64);
        Assert.True(lib.TryGetTypeInfo(FieldInterfaceId, out PortableTypeInfo? fieldInfo));
        DomainParticipantContext domain = CreateWasmDomain();
        PortableDispatchCoordinator dispatch = new(fieldInfo!, domain, TargetDeclarations.PortableNativeLp64);
        AllocationBudget budget = new(64 * 1024);

        // Positional + named + optional default: Compute(Left=5, Label="ok") -> Right uses default 10.
        using OwnedVariant leftArg = OwnedVariant.FromInt32(5);
        using OwnedVariant labelArg = OwnedVariant.FromText("ok");
        using PortableDispatchInvokeResult namedRes = dispatch.Invoke(
            20,
            PortableInvokeKind.Method,
            PortableDispParams.FromLogicalOrder(
                positional: [PortableDispatchArgument.FromValue(leftArg)],
                named: [(2, PortableDispatchArgument.FromValue(labelArg))]),
            0x0409,
            budget,
            static frame =>
            {
                int l = frame.Arguments[0].Value.AsInt32();
                int r = frame.Arguments[1].Value.AsInt32();
                Assert.True(frame.Arguments[1].WasOmitted);
                Assert.Equal("ok", Bstrs.Chars(frame.Arguments[2].Value.Pointer->Pointer).ToString());
                return PortableServiceResult.Ok<OwnedVariant?>(OwnedVariant.FromInt32(l + r));
            });
        Assert.True(namedRes.Succeeded);
        Assert.Equal(15, namedRes.ReturnValue!.AsInt32());

        // COM reversed order DISPPARAMS: PropertyPut on indexed Item(Index=3) = "hello" requires DISPID_PROPERTYPUT (-3).
        using OwnedVariant idxArg = OwnedVariant.FromInt32(3);
        using OwnedVariant valArg = OwnedVariant.FromText("hello");

        // Missing DISPID_PROPERTYPUT fails DISP_E_PARAMNOTFOUND.
        using PortableDispatchInvokeResult missingPutId = dispatch.Invoke(
            10,
            PortableInvokeKind.PropertyPut,
            PortableDispParams.FromComOrder([PortableDispatchArgument.FromValue(valArg), PortableDispatchArgument.FromValue(idxArg)]),
            0x0409,
            budget,
            static _ => PortableServiceResult.Ok<OwnedVariant?>(null));
        Assert.False(missingPutId.Succeeded);
        Assert.Equal(PortableHResults.DISP_E_PARAMNOTFOUND, missingPutId.HResult);

        // Valid COM order PropertyPut: rgvarg = [rhs, index], rgdispidNamedArgs = [DISPID_PROPERTYPUT].
        int capturedIndex = -1;
        string? capturedText = null;
        using PortableDispatchInvokeResult validPut = dispatch.Invoke(
            10,
            PortableInvokeKind.PropertyPut,
            PortableDispParams.FromComOrder(
                [PortableDispatchArgument.FromValue(valArg), PortableDispatchArgument.FromValue(idxArg)],
                [PortableHResults.DISPID_PROPERTYPUT]),
            0x0409,
            budget,
            frame =>
            {
                capturedIndex = frame.Arguments[0].Value.AsInt32();
                capturedText = Bstrs.Chars(frame.Arguments[1].Value.Pointer->Pointer).ToString();
                return PortableServiceResult.Ok<OwnedVariant?>(null);
            });
        Assert.True(validPut.Succeeded);
        Assert.Equal(3, capturedIndex);
        Assert.Equal("hello", capturedText);

        // Named arguments on SupportsNamedArguments == false fail DISP_E_NONAMEDARGS.
        using PortableDispatchInvokeResult noNamed = dispatch.Invoke(
            22,
            PortableInvokeKind.Method,
            PortableDispParams.FromLogicalOrder(named: [(0, PortableDispatchArgument.FromValue(leftArg))]),
            0x0409,
            budget,
            static _ => PortableServiceResult.Ok<OwnedVariant?>(null));
        Assert.False(noNamed.Succeeded);
        Assert.Equal(PortableHResults.DISP_E_NONAMEDARGS, noNamed.HResult);

        // Missing required parameter fails DISP_E_PARAMNOTOPTIONAL.
        using PortableDispatchInvokeResult missingReq = dispatch.Invoke(
            20,
            PortableInvokeKind.Method,
            PortableDispParams.FromLogicalOrder([PortableDispatchArgument.Missing()]),
            0x0409,
            budget,
            static _ => PortableServiceResult.Ok<OwnedVariant?>(null));
        Assert.False(missingReq.Succeeded);
        Assert.Equal(PortableHResults.DISP_E_PARAMNOTOPTIONAL, missingReq.HResult);

        // Mixed PropertyGet | PropertyPut InvokeKind is rejected cleanly (Gate 4 Finding 7).
        using PortableDispatchInvokeResult mixedKind = dispatch.Invoke(
            10,
            PortableInvokeKind.PropertyGet | PortableInvokeKind.PropertyPut,
            PortableDispParams.FromComOrder(
                [PortableDispatchArgument.FromValue(valArg), PortableDispatchArgument.FromValue(idxArg)],
                [PortableHResults.DISPID_PROPERTYPUT]),
            0x0409,
            budget,
            static _ => PortableServiceResult.Ok<OwnedVariant?>(null));
        Assert.False(mixedKind.Succeeded);
        Assert.Equal(PortableHResults.E_INVALIDARG, mixedKind.HResult);
        Assert.Equal("Dispatch.InvalidInvokeKindCombination", mixedKind.Failure!.Code);

        // Argument coercion failure (VT_NULL -> VT_I4 works identically on oleaut32 and Temporary.StandIns)
        // at logical index 0 of 3 reports exact COM reversed ArgErr == 2 and releases budget cleanly.
        using OwnedVariant badInt = OwnedVariant.Null();
        using OwnedVariant rightInt = OwnedVariant.FromInt32(7);
        using PortableDispatchInvokeResult typeMismatch = dispatch.Invoke(
            20,
            PortableInvokeKind.Method,
            PortableDispParams.FromLogicalOrder(
                [PortableDispatchArgument.FromValue(badInt), PortableDispatchArgument.FromValue(rightInt), PortableDispatchArgument.FromValue(labelArg)]),
            0x0409,
            budget,
            static _ => PortableServiceResult.Ok<OwnedVariant?>(null));
        Assert.False(typeMismatch.Succeeded);
        Assert.Equal(PortableHResults.DISP_E_TYPEMISMATCH, typeMismatch.HResult);
        Assert.Equal(2, typeMismatch.Failure!.ArgErr); // Logical arg 0 sits at COM reversed index 2 of 3.
        Assert.Equal(0, budget.Reserved);
    }

    [Fact]
    public unsafe void Dispatch_enforces_ByRef_domain_guards_stale_handles_aliasing_locked_arrays_and_structural_capture()
    {
        PortableTypeLibrary lib = BuildSampleTypeLibrary(TargetDeclarations.Wasm32Ilp32);
        Assert.True(lib.TryGetTypeInfo(FieldInterfaceId, out PortableTypeInfo? fieldInfo));
        DomainParticipantContext domainA = CreateWasmDomain(generation: 1, memoryDomain: "mem-A", callDomain: "table-A");
        DomainParticipantContext domainB = domainA with { MemoryDomain = new MemoryDomainId("mem-B") };
        PortableDispatchCoordinator dispatch = new(fieldInfo!, domainA, TargetDeclarations.Wasm32Ilp32);
        AllocationBudget budget = new(64 * 1024);

        // 1. Cross-domain ByRef pointer (0x1204 witness from mem-B) is rejected BEFORE dereferencing (T-PLAT-02).
        using PortableByRefSlot foreignSlot = PortableByRefSlot.FromPointer(
            VarType.Bstr,
            0x1204,
            domainB,
            TargetDeclarations.Wasm32Ilp32);
        using OwnedVariant validCell = OwnedVariant.FromInt32(42);
        using PortableByRefSlot localSlot = PortableByRefSlot.FromVariant(validCell, domainA, TargetDeclarations.Wasm32Ilp32);

        using PortableDispatchInvokeResult crossDomain = dispatch.Invoke(
            21,
            PortableInvokeKind.Method,
            PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromByRef(foreignSlot), PortableDispatchArgument.FromByRef(localSlot)]),
            0x0409,
            budget,
            static _ => throw new InvalidOperationException("Handler must not execute for cross-domain pointer."));
        Assert.False(crossDomain.Succeeded);
        Assert.Equal(PortableHResults.E_INVALIDARG, crossDomain.HResult);
        Assert.Equal(DomainTransferRefusalKind.MemoryDomainMismatch, crossDomain.Failure!.DomainRefusal!.Kind);

        // 1b. Unguarded VT_BYREF OwnedVariant is refused at FromValue and TryWriteBack (T-PLAT-02, Gate 4 Finding 1).
        using OwnedVariant rawByRefVar = ByRefVariants.CreateReference(VarType.I4, 0x1204);
        Assert.Throws<ArgumentException>(() => PortableDispatchArgument.FromValue(rawByRefVar));

        // 1c. Target-declared Wasm32Ilp32 16-byte VARIANT stride: adjacent 16-byte slots 0x1000 and 0x1010 do NOT alias!
        using PortableByRefSlot wasmVar0 = PortableByRefSlot.FromPointer(VarType.Variant, 0x1000, domainA, TargetDeclarations.Wasm32Ilp32);
        using PortableByRefSlot wasmVar1 = PortableByRefSlot.FromPointer(VarType.Variant, 0x1010, domainA, TargetDeclarations.Wasm32Ilp32);
        using PortableDispatchInvokeResult adjWasm = dispatch.Invoke(
            21,
            PortableInvokeKind.Method,
            PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromByRef(wasmVar0), PortableDispatchArgument.FromByRef(wasmVar1)]),
            0x0409,
            budget,
            frame =>
            {
                Assert.False(frame.AreAliased(0, 1));
                PortableServiceResult<bool> badWb = frame.TryWriteBack(0, rawByRefVar);
                Assert.False(badWb.Succeeded);
                Assert.Equal("Dispatch.UnguardedByRefReplacement", badWb.Failure!.Code);
                return PortableServiceResult.Ok<OwnedVariant?>(OwnedVariant.FromInt32(0));
            });
        Assert.True(adjWasm.Succeeded);

        // 2. Stale/disposed ByRef slot is rejected BEFORE dereferencing.
        PortableByRefSlot disposedSlot = PortableByRefSlot.FromVariant(validCell, domainA, TargetDeclarations.Wasm32Ilp32);
        disposedSlot.Dispose();
        using PortableDispatchInvokeResult staleRes = dispatch.Invoke(
            21,
            PortableInvokeKind.Method,
            PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromByRef(disposedSlot), PortableDispatchArgument.FromByRef(localSlot)]),
            0x0409,
            budget,
            static _ => throw new InvalidOperationException("Handler must not execute for stale handle."));
        Assert.False(staleRes.Succeeded);
        Assert.Equal("Dispatch.StaleByRefHandle", staleRes.Failure!.Code);

        // 3. Aliased ByRef lvalues (T-INT-37) are detected and writeback updates the shared lvalue cleanly.
        using OwnedVariant sharedCell = OwnedVariant.FromText("before");
        using PortableByRefSlot alias1 = PortableByRefSlot.FromVariant(sharedCell, domainA, TargetDeclarations.Wasm32Ilp32);
        using PortableByRefSlot alias2 = PortableByRefSlot.FromVariant(sharedCell, domainA, TargetDeclarations.Wasm32Ilp32);
        bool observedAlias = false;
        AllocationBudget snapshotBudget = new(1024);
        using PortableDispatchInvokeResult aliasRes = dispatch.Invoke(
            21,
            PortableInvokeKind.Method,
            PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromByRef(alias1), PortableDispatchArgument.FromByRef(alias2)]),
            0x0409,
            budget,
            frame =>
            {
                observedAlias = frame.AreAliased(0, 1);
                using OwnedVariant replacement = OwnedVariant.FromText("after-writeback");
                PortableServiceResult<bool> wb = frame.TryWriteBack(0, replacement);
                Assert.True(wb.Succeeded);
                PortableServiceResult<CaptureResult> reread = frame.ReadByRefSnapshot(1, snapshotBudget: snapshotBudget);
                Assert.True(reread.Succeeded);
                using OwnedVariant snap = reread.Value!.Value!;
                Assert.Equal("after-writeback", Bstrs.Chars(snap.Pointer->Pointer).ToString());
                return PortableServiceResult.Ok<OwnedVariant?>(OwnedVariant.FromInt32(1));
            });
        Assert.True(aliasRes.Succeeded);
        Assert.True(observedAlias);
        Assert.Equal("after-writeback", Bstrs.Chars(sharedCell.Pointer->Pointer).ToString());
        Assert.Equal(36, snapshotBudget.Reserved); // Caller-owned snapshot accounted in snapshotBudget, not leaked into frame budget.

        // 4. Writeback to a locked SAFEARRAY fails DISP_E_ARRAYISLOCKED without double-freeing or losing replacement (T-INT-39).
        nint lockedPsa = SafeArrays.Create(VarType.I4, (0, 2));
        using OwnedVariant lockedVar = OwnedVariant.TakeArray(lockedPsa, VarType.I4);
        using PortableByRefSlot lockedSlot = PortableByRefSlot.FromVariant(lockedVar, domainA, TargetDeclarations.Wasm32Ilp32);
        Assert.Equal(OleAut.S_OK, OleAut.SafeArrayLock(lockedPsa));
        try
        {
            using PortableDispatchInvokeResult lockedRes = dispatch.Invoke(
                21,
                PortableInvokeKind.Method,
                PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromByRef(lockedSlot), PortableDispatchArgument.FromByRef(localSlot)]),
                0x0409,
                budget,
                frame =>
                {
                    using OwnedVariant replacement = OwnedVariant.FromInt32(99);
                    PortableServiceResult<bool> wb = frame.TryWriteBack(0, replacement);
                    Assert.False(wb.Succeeded);
                    Assert.Equal(PortableHResults.DISP_E_ARRAYISLOCKED, wb.HResult);
                    Assert.Equal(OwnershipState.Owned, replacement.State); // Still owned cleanly by caller.
                    return PortableServiceResult.Fail<OwnedVariant?>(wb.Failure!);
                });
            Assert.False(lockedRes.Succeeded);
            Assert.Equal(PortableHResults.DISP_E_ARRAYISLOCKED, lockedRes.HResult);
        }
        finally
        {
            Assert.Equal(OleAut.S_OK, OleAut.SafeArrayUnlock(lockedPsa));
        }

        // 5. Structural capture modes (T-INT-38): SingleObjectAddRef & ElementwiseCallout balance AddRef/Release even on handler exception.
        using TestObject obj1 = new();
        using TestObject obj2 = new();
        using OwnedVariant singleObjArg = OwnedVariant.TakeObject(obj1.Pointer, VarType.Unknown);
        _ = OleAut.AddRef(obj1.Pointer); // TakeObject adopts one ref (TestObject still holds initial ref = 1).

        using PortableDispatchInvokeResult singleObjRes = dispatch.Invoke(
            23,
            PortableInvokeKind.Method,
            PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(singleObjArg)]),
            0x0409,
            budget,
            frame =>
            {
                Assert.Equal(3, obj1.RefCount); // TestObject(1) + singleObjArg(1) + frame capture(1)
                return PortableServiceResult.Ok<OwnedVariant?>(OwnedVariant.FromInt32(obj1.RefCount));
            });
        Assert.True(singleObjRes.Succeeded);
        Assert.Equal(CaptureBranch.SingleObjectAddRef, singleObjRes.CaptureBranches[0]);
        Assert.Equal(2, obj1.RefCount); // Frame capture released cleanly!

        nint objArrayPsa = SafeArrays.Create(VarType.Unknown, (0, 2));
        ((nint*)SafeArrays.ElementPointer(objArrayPsa, 0))[0] = obj1.Pointer;
        _ = OleAut.AddRef(obj1.Pointer);
        ((nint*)SafeArrays.ElementPointer(objArrayPsa, 1))[0] = obj2.Pointer;
        _ = OleAut.AddRef(obj2.Pointer);
        using OwnedVariant objArrayArg = OwnedVariant.TakeArray(objArrayPsa, VarType.Unknown);
        int obj1Before = obj1.RefCount;
        int obj2Before = obj2.RefCount;

        PortableErrorSlot errorSlot = new(domainA.CallDomain, lib.Provenance);
        using PortableDispatchInvokeResult calloutThrow = dispatch.Invoke(
            23,
            PortableInvokeKind.Method,
            PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(objArrayArg)]),
            0x0409,
            budget,
            static _ => throw new InvalidOperationException("Boom inside callout"),
            errorSlot: errorSlot);
        Assert.False(calloutThrow.Succeeded);
        Assert.Equal(CaptureBranch.ElementwiseCallout, calloutThrow.CaptureBranches[0]);
        Assert.Equal(PortableHResults.DISP_E_EXCEPTION, calloutThrow.HResult);
        Assert.Equal(obj1Before, obj1.RefCount);
        Assert.Equal(obj2Before, obj2.RefCount);
        Assert.True(errorSlot.HasError);
        PortableErrorInfo? recordedErr = errorSlot.GetErrorInfo();
        Assert.NotNull(recordedErr);
        Assert.Contains("Boom inside callout", recordedErr!.Description, StringComparison.Ordinal);
        Assert.Equal(0, budget.Reserved);
    }

    // -------------------------------------------------------------------------
    // 3. FND-ENUM: Portable Enumeration (T-INT-39/40/44, II-13 §12 F-147)
    // -------------------------------------------------------------------------

    [Fact]
    public unsafe void EnumVariant_supports_Next_Skip_Reset_Clone_independent_ownership_live_invalidation_and_partial_failure_cleanup()
    {
        PortableServiceProvenance provenance = PortableServiceProvenance.ConstructedModel(TargetDeclarations.Wasm32Ilp32);

        // Nonzero lower bound 2D SAFEARRAY (T-INT-40: [-1..0] x [4..6]) + BSTR + IUnknown in snapshot enumerator.
        nint psa = SafeArrays.Create(VarType.I4, (-1, 2), (4, 3));
        *(int*)SafeArrays.ElementPointer(psa, -1, 4) = 101;
        *(int*)SafeArrays.ElementPointer(psa, 0, 6) = 206;

        using TestObject childObj = new();
        _ = OleAut.AddRef(childObj.Pointer); // For srcItems[2]

        OwnedVariant[] srcItems =
        [
            OwnedVariant.FromText("child-A"),
            OwnedVariant.TakeArray(psa, VarType.I4),
            OwnedVariant.TakeObject(childObj.Pointer, VarType.Unknown),
        ];

        PortableEnumVariant enumerator;
        try
        {
            PortableServiceResult<PortableEnumVariant> created = PortableEnumVariant.CreateSnapshot(srcItems, provenance);
            Assert.True(created.Succeeded);
            enumerator = created.Value!;
        }
        finally
        {
            foreach (OwnedVariant v in srcItems)
            {
                v.Dispose();
            }
        }

        // Snapshot retained childObj independently (TestObject initial 1 + snapshot 1 = 2).
        Assert.Equal(2, childObj.RefCount);

        // II-13 §12 F-147 witness: Next(2) -> Clone -> Original Next(2) short fetch -> Clone Next(1) -> Reset.
        using PortableEnumNextResult batch1 = enumerator.Next(2);
        Assert.Equal(PortableHResults.S_OK, batch1.HResult);
        Assert.Equal(2, batch1.FetchedCount);
        Assert.Equal(2, enumerator.Position);
        Assert.Equal("child-A", Bstrs.Chars(batch1.Items[0].Pointer->Pointer).ToString());
        nint returnedPsa = batch1.Items[1].Pointer->Pointer;
        Assert.Equal([(Lower: -1, Count: 2), (Lower: 4, Count: 3)], SafeArrays.Shape(returnedPsa));
        Assert.Equal(101, *(int*)SafeArrays.ElementPointer(returnedPsa, -1, 4));
        Assert.Equal(206, *(int*)SafeArrays.ElementPointer(returnedPsa, 0, 6));

        PortableServiceResult<PortableEnumVariant> cloneRes = enumerator.Clone();
        Assert.True(cloneRes.Succeeded);
        using PortableEnumVariant clone = cloneRes.Value!;
        Assert.Equal(2, clone.Position);

        using PortableEnumNextResult tailOrig = enumerator.Next(2);
        Assert.Equal(PortableHResults.S_FALSE, tailOrig.HResult);
        Assert.Equal(1, tailOrig.FetchedCount);
        Assert.Equal(3, enumerator.Position);
        Assert.Equal(3, childObj.RefCount); // TestObject(1) + snapshot(1) + tailOrig(1)

        // Disposing original enumerator does NOT reclaim clone backing or returned items.
        enumerator.Dispose();
        Assert.Equal(3, childObj.RefCount);

        using PortableEnumNextResult tailClone = clone.Next(1);
        Assert.Equal(PortableHResults.S_OK, tailClone.HResult);
        Assert.Equal(1, tailClone.FetchedCount);
        Assert.Equal(4, childObj.RefCount);

        Assert.Equal(PortableHResults.S_OK, clone.Reset());
        Assert.Equal(0, clone.Position);
        Assert.Equal(PortableHResults.S_OK, clone.Skip(2));
        Assert.Equal(2, clone.Position);
        Assert.Equal(PortableHResults.S_FALSE, clone.Skip(5));
        Assert.Equal(3, clone.Position);

        // Partial fetch failure injection at element 2 of 3 (T-INT-44): releases prefix [0, 1], preserves position, never returns S_FALSE!
        using TestObject faultObj = new();
        long liveVersion = 1;
        AllocationBudget enumBudget = new(4096);
        using PortableEnumVariant faultyEnum = PortableEnumVariant.CreateFromProducer(
            count: 3,
            elementProducer: (idx, b) =>
            {
                if (idx == 2)
                {
                    return PortableServiceResult.Fail<OwnedVariant>(
                        PortableHResults.E_OUTOFMEMORY,
                        "Test.InjectedElementOom",
                        "Injected OOM on element 2.");
                }
                Assert.True(b.TryReserve(32));
                _ = OleAut.AddRef(faultObj.Pointer);
                return PortableServiceResult.Ok<OwnedVariant>(OwnedVariant.TakeObject(faultObj.Pointer, VarType.Unknown));
            },
            provenance,
            PortableEnumerationPolicy.LiveVersioned,
            liveVersionProvider: () => liveVersion);

        using PortableEnumNextResult partialFail = faultyEnum.Next(3, enumBudget);
        Assert.False(partialFail.Succeeded);
        Assert.Equal(PortableHResults.E_OUTOFMEMORY, partialFail.HResult);
        Assert.Equal(2, partialFail.CompletedPrefixBeforeFailure);
        Assert.Equal(0, partialFail.FetchedCount);
        Assert.Equal(0, faultyEnum.Position); // Position not silently advanced!
        Assert.Equal(1, faultObj.RefCount); // Prefix items 0 and 1 cleanly released!
        Assert.Equal(0, enumBudget.Reserved);

        // Live-versioned invalidation on underlying collection mutation, including mutation during final element materialization (Gate 4 Finding 5).
        long postMutVersion = 1;
        AllocationBudget postMutBudget = new(1024);
        using PortableEnumVariant postMutEnum = PortableEnumVariant.CreateFromProducer(
            count: 2,
            elementProducer: (idx, b) =>
            {
                Assert.True(b.TryReserve(16));
                if (idx == 1)
                {
                    postMutVersion = 2; // Mutates during last element!
                }
                return PortableServiceResult.Ok<OwnedVariant>(OwnedVariant.FromInt32(idx));
            },
            provenance,
            PortableEnumerationPolicy.LiveVersioned,
            liveVersionProvider: () => postMutVersion);
        using PortableEnumNextResult postMutFail = postMutEnum.Next(2, postMutBudget);
        Assert.False(postMutFail.Succeeded);
        Assert.Equal("Enum.CollectionMutated", postMutFail.Failure!.Code);
        Assert.Equal(0, postMutEnum.Position);
        Assert.Equal(0, postMutBudget.Reserved);

        // Snapshot budget accounting: CreateSnapshot + Next release budget completely upon disposal (Gate 4 Finding 5).
        AllocationBudget snapBudget = new(4096);
        using OwnedVariant snapText = OwnedVariant.FromText("budgeted-enum-item");
        PortableServiceResult<PortableEnumVariant> budgetedEnumRes = PortableEnumVariant.CreateSnapshot([snapText], provenance, snapBudget);
        Assert.True(budgetedEnumRes.Succeeded);
        Assert.True(snapBudget.Reserved > 0);
        using (PortableEnumVariant budgetedEnum = budgetedEnumRes.Value!)
        {
            using (PortableEnumNextResult bBatch = budgetedEnum.Next(1, snapBudget))
            {
                Assert.True(bBatch.Succeeded);
            }
        }
        Assert.Equal(0, snapBudget.Reserved);

        // Live-versioned invalidation on underlying collection mutation.
        liveVersion = 2;
        using PortableEnumNextResult mutatedFail = faultyEnum.Next(1, enumBudget);
        Assert.False(mutatedFail.Succeeded);
        Assert.Equal("Enum.CollectionMutated", mutatedFail.Failure!.Code);
        Assert.Equal(PortableHResults.E_UNEXPECTED, faultyEnum.Skip(1));
        Assert.Equal(PortableHResults.E_UNEXPECTED, faultyEnum.Reset());
        Assert.False(faultyEnum.Clone().Succeeded);
    }

    // -------------------------------------------------------------------------
    // 4. FND-ERROR: Rich Error Slot, Reentry & OOM Fallback (T-INT-41/46, II-13 §13)
    // -------------------------------------------------------------------------

    [Fact]
    public void ErrorSlot_isolates_call_domains_supports_reentrant_displaced_release_and_bounded_oom_fallback()
    {
        PortableServiceProvenance provenance = PortableServiceProvenance.ConstructedModel(TargetDeclarations.Wasm32Ilp32);
        PortableErrorSlotRegistry registry = new(provenance, maxActiveDomains: 2);

        CallDomainId domainA = new("call-domain-A");
        CallDomainId domainB = new("call-domain-B");
        CallDomainId domainC = new("call-domain-C");

        PortableErrorSlot slotA = registry.GetOrCreateSlot(domainA).Value!;
        PortableErrorSlot slotB = registry.GetOrCreateSlot(domainB).Value!;
        Assert.Equal(PortableHResults.E_OUTOFMEMORY, registry.GetOrCreateSlot(domainC).HResult); // Bounded domain limit.

        PortableErrorInfo err1 = new()
        {
            InterfaceId = FieldInterfaceId,
            Source = "DAO.Field",
            Description = "First error",
            HelpFile = "dao.chm",
            HelpContext = 3021,
            HResult = unchecked((int)0x800A0BCD),
        };
        PortableErrorInfo err2 = new()
        {
            InterfaceId = FieldInterfaceId,
            Source = "DAO.Field",
            Description = "Second error",
            HResult = unchecked((int)0x800A0C93),
        };

        AllocationBudget errBudget = new(512);
        Assert.Equal(PortableHResults.S_OK, slotA.SetErrorInfo(err1, errBudget));
        Assert.True(slotA.HasError);
        Assert.False(slotB.HasError); // Strict CallDomainId isolation.
        Assert.True(errBudget.Reserved > 0);

        // Displaced release callback runs strictly OUTSIDE the slot lock and sees the already-installed err2.
        string? observedDuringDisplacedRelease = null;
        Assert.Equal(
            PortableHResults.S_OK,
            slotA.SetErrorInfo(
                err2,
                errBudget,
                onDisplacedRelease: displaced =>
                {
                    Assert.Equal("First error", displaced.Description);
                    Assert.True(slotA.HasError);
                    // Reentrant GetErrorInfo succeeds without deadlock!
                    observedDuringDisplacedRelease = slotA.GetErrorInfo()?.Description;
                }));
        Assert.Equal("Second error", observedDuringDisplacedRelease);
        Assert.Null(slotA.GetErrorInfo()); // Transfer-and-clear: second GetErrorInfo returns null.
        Assert.Equal(0, errBudget.Reserved);

        // Bounded OOM fallback when budget cannot reserve error strings: installs static fallback with zero leaks.
        AllocationBudget tinyBudget = new(16);
        int oomHr = slotA.SetErrorInfo(err1, tinyBudget);
        Assert.Equal(PortableHResults.E_OUTOFMEMORY, oomHr);
        PortableErrorInfo? fallback = slotA.GetErrorInfo();
        Assert.NotNull(fallback);
        Assert.True(fallback!.IsOomFallback);
        Assert.Equal(PortableHResults.E_OUTOFMEMORY, fallback.HResult);
        Assert.Equal(0, tinyBudget.Reserved);

        // Deferred EXCEPINFO fill-in obeys ProgramGenerationId liveness and invokes at most once.
        int fillCalls = 0;
        using PortableExcepInfo exLive = PortableExcepInfo.WithDeferredFillIn(
            new ProgramGenerationId(1),
            info =>
            {
                fillCalls++;
                info.Scode = PortableHResults.DISP_E_EXCEPTION;
                info.Source = "ADODB.Recordset";
                info.Description = "Deferred detail";
                return PortableHResults.S_OK;
            });
        Assert.Equal(PortableHResults.E_UNEXPECTED, exLive.EnsureFilled(static g => g.Value == 2));
        Assert.Equal(0, fillCalls);
        Assert.Equal(PortableHResults.S_OK, exLive.EnsureFilled(static g => g.Value == 1));
        Assert.Equal(PortableHResults.S_OK, exLive.EnsureFilled(static g => g.Value == 1)); // Single-shot.
        Assert.Equal(1, fillCalls);
        Assert.Equal("Deferred detail", exLive.Description);

        // Throwing deferred fill-in caches E_FAIL and never lets exceptions escape or silently revert to S_OK (Gate 4 Finding 10).
        using PortableExcepInfo exThrow = PortableExcepInfo.WithDeferredFillIn(
            new ProgramGenerationId(1),
            static info =>
            {
                info.Source = "PartialSource";
                throw new InvalidOperationException("fill failed");
            });
        Assert.Equal(PortableHResults.E_FAIL, exThrow.EnsureFilled(static g => g.Value == 1));
        Assert.Equal(PortableHResults.E_FAIL, exThrow.EnsureFilled(static g => g.Value == 1));
        Assert.Equal("PartialSource", exThrow.Source);

        // Bounded retirement drains domain cleanly and rejects further SetErrorInfo.
        Assert.Equal(PortableHResults.S_OK, slotA.SetErrorInfo(err2, errBudget));
        Assert.True(registry.RetireDomain(domainA));
        Assert.True(slotA.IsRetired);
        Assert.Equal(0, errBudget.Reserved);
        Assert.Equal(PortableHResults.E_UNEXPECTED, slotA.SetErrorInfo(err2));
    }

    // -------------------------------------------------------------------------
    // 5. FND-FACTORY & HOST-PORT: Class Factories, Detach Lifecycle & Host Extensions (T-INT-17/18/31/48..53/56/57)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task ClassFactory_and_HostExtensionRegistry_enforce_active_binding_detach_residual_and_revocation()
    {
        // Before bootstrap (Preparing): no standalone fallback!
        PortableActivationRegistry unbound = PortableActivationRegistry.CreateUnbound(TargetDeclarations.Wasm32Ilp32);
        Assert.Equal(PortableHostBindingState.Preparing, unbound.State);
        Assert.True(unbound.RegisterClass(
            FieldCoclassId,
            "CalcDb.Field",
            static (binding, onRelease) => new TestPortableObject(FieldCoclassId, binding.HostBinding, binding.ProgramGeneration, [FieldInterfaceId], onRelease)).Succeeded);

        PortableServiceResult<PortableClassFactory> preBootFactory = unbound.GetClassObject(FieldCoclassId);
        Assert.False(preBootFactory.Succeeded);
        Assert.Equal(PortableHResults.CLASS_E_CLASSNOTAVAILABLE, preBootFactory.HResult);
        Assert.Equal("Activation.HostBindingNotActive", preBootFactory.Failure!.Code);
        Assert.Equal(PortableHResults.CLASS_E_CLASSNOTAVAILABLE, unbound.ResolveProgId("CalcDb.Field").HResult);

        // Complete W-02/portable-domain bootstrap and publish binding into activation registry.
        PortableDomainBootstrapper bootstrapper = new();
        ActiveDeploymentBinding binding = await BootstrapWasmBindingAsync(bootstrapper);
        Assert.True(unbound.PublishBinding(binding).Succeeded);
        Assert.Equal(PortableHostBindingState.Active, unbound.State);
        Assert.False(unbound.Provenance.IsObservedPortableRuntime);

        PortableTypeLibrary lib = BuildSampleTypeLibrary(TargetDeclarations.Wasm32Ilp32);
        Assert.True(unbound.AttachTypeLibrary(lib).Succeeded);
        PortableTypeLibrary x64Lib = BuildSampleTypeLibrary(TargetDeclarations.WindowsX64);
        Assert.Equal("Activation.TypeLibraryTargetMismatch", unbound.AttachTypeLibrary(x64Lib).Failure!.Code);

        // Aggregatable class forwards outerUnknown explicitly on IID_IUnknown and refuses non-IUnknown (Gate 4 Finding 2).
        IPortableObject? observedOuter = null;
        Assert.True(unbound.RegisterClass(
            SecondaryCoclassId,
            "CalcDb.Aggregatable",
            (b, outerUnk, onRelease) =>
            {
                observedOuter = outerUnk;
                return new TestPortableObject(SecondaryCoclassId, b.HostBinding, b.ProgramGeneration, [FieldInterfaceId], onRelease);
            },
            supportsAggregation: true).Succeeded);
        PortableClassFactory aggFactory = unbound.GetClassObject(SecondaryCoclassId).Value!;
        TestPortableObject aggOuter = new(FieldCoclassId, binding.HostBinding, binding.ProgramGeneration, []);
        Assert.Equal(PortableHResults.E_NOINTERFACE, aggFactory.CreateInstance(aggOuter, FieldInterfaceId).HResult);
        PortableServiceResult<IPortableObject> aggOk = aggFactory.CreateInstance(aggOuter, PortableHResults.IidIUnknown);
        Assert.True(aggOk.Succeeded);
        Assert.Same(aggOuter, observedOuter);
        aggOk.Value!.Release();
        aggOuter.Release();
        // Idempotent Dispose even when RefCount > 1, and AddRef refuses resurrection after release (Gate 4 Finding 6).
        Assert.Equal(2, aggFactory.AddRef());
        aggFactory.Dispose();
        aggFactory.Dispose();
        Assert.Equal(1, aggFactory.RefCount);
        Assert.Equal(0, aggFactory.Release());
        Assert.Throws<ObjectDisposedException>(() => aggFactory.AddRef());

        // ProgID + CLSID activation succeeds while Active.
        Assert.Equal(FieldCoclassId, unbound.ResolveProgId("calcdb.field").Value);
        PortableClassFactory factory = unbound.GetClassObject(FieldCoclassId).Value!;
        Assert.Equal(binding.HostBinding, factory.HostBinding);
        Assert.Equal(binding.ProgramGeneration, factory.ProgramGeneration);

        // Aggregation refusal (T-INT-18) and unsupported IID refusal (releasing created object cleanly).
        TestPortableObject outer = new(SecondaryCoclassId, binding.HostBinding, binding.ProgramGeneration, []);
        PortableServiceResult<IPortableObject> aggFail = factory.CreateInstance(outer, PortableHResults.IidIUnknown);
        Assert.False(aggFail.Succeeded);
        Assert.Equal(PortableHResults.CLASS_E_NOAGGREGATION, aggFail.HResult);
        outer.Release();

        PortableServiceResult<IPortableObject> badIid = factory.CreateInstance(null, EventsInterfaceId);
        Assert.False(badIid.Succeeded);
        Assert.Equal(PortableHResults.E_NOINTERFACE, badIid.HResult);
        Assert.Equal(0, unbound.LiveObjectCount);

        // Create live object + acquire LockServer + hold TypeInfo lease: CanUnloadNow() stays false until ALL settle (T-INT-17/31).
        IPortableObject liveObj = factory.CreateInstance(null, FieldInterfaceId).Value!;
        Assert.Equal(1, unbound.LiveObjectCount);
        Assert.Equal(PortableHResults.S_OK, factory.LockServer(true));
        Assert.Equal(1, factory.ServerLockCount);
        PortableDescriptorLease<PortableTypeDescriptor> typeLease = lib.GetTypeInfo(1).Value!.AcquireTypeAttrLease();
        Assert.False(unbound.CanUnloadNow());

        // Host detach (II-13 §27 F-156): stops new activation immediately and enters Residual while owners survive.
        Assert.Equal(PortableHostBindingState.Residual, unbound.BeginDetach());
        Assert.Equal(PortableHResults.CLASS_E_CLASSNOTAVAILABLE, unbound.GetClassObject(FieldCoclassId).HResult);
        Assert.Equal(PortableHResults.CLASS_E_CLASSNOTAVAILABLE, factory.CreateInstance(null, FieldInterfaceId).HResult);

        // Releasing each retained owner step by step keeps Residual until the final lease settles -> Detached.
        liveObj.Release();
        Assert.Equal(PortableHostBindingState.Residual, unbound.State);
        Assert.Equal(PortableHResults.S_OK, factory.LockServer(false));
        Assert.Equal(PortableHResults.E_UNEXPECTED, factory.LockServer(false)); // Cannot unlock below 0.
        factory.Release();
        Assert.Equal(PortableHostBindingState.Residual, unbound.State); // TypeInfo lease still held!
        typeLease.Dispose();
        Assert.Equal(PortableHostBindingState.Detached, unbound.RefreshDetachState());
        Assert.True(unbound.CanUnloadNow());

        // HOST-PORT: PortableHostExtensionRegistry enforces target portability, capabilities, owned lifecycle, and mid-call revocation (T-INT-50).
        PortableHostExtensionRegistry hostExt = new(binding, ["foundation-alloc", "udf-host"]);
        Assert.False(hostExt.Provenance.IsObservedPortableRuntime);

        // Non-portable desktop function refused on Wasm32Browser (II-13 §28).
        PortableServiceResult<ulong> desktopRefused = hostExt.RegisterFunction(
            new PortableHostFunctionDescriptor
            {
                Name = "Win32OnlyUdf",
                IsPortable = false,
                TargetDeclaration = TargetDeclarations.Wasm32Ilp32,
            },
            static (_, _) => PortableServiceResult.Ok<OwnedVariant>(OwnedVariant.FromInt32(0)));
        Assert.False(desktopRefused.Succeeded);
        Assert.Equal("HostExtension.NotPortableToTarget", desktopRefused.Failure!.Code);

        // Missing capability refused.
        PortableServiceResult<ulong> missingCap = hostExt.RegisterFunction(
            new PortableHostFunctionDescriptor
            {
                Name = "NeedsMissingCap",
                IsPortable = true,
                TargetDeclaration = TargetDeclarations.Wasm32Ilp32,
                RequiredCapabilities = ["excel-xll-private"],
            },
            static (_, _) => PortableServiceResult.Ok<OwnedVariant>(OwnedVariant.FromInt32(0)));
        Assert.False(missingCap.Succeeded);
        Assert.Equal("HostExtension.MissingCapability", missingCap.Failure!.Code);

        // Valid portable UDF: mid-call self-revocation lets in-flight call finish once and blocks subsequent calls.
        ulong token = 0;
        int invocationCount = 0;
        PortableServiceResult<ulong> reg = hostExt.RegisterFunction(
            new PortableHostFunctionDescriptor
            {
                Name = "DoubleIt",
                IsPortable = true,
                TargetDeclaration = TargetDeclarations.Wasm32Ilp32,
                RequiredCapabilities = ["udf-host"],
                Parameters =
                [
                    new PortableParameterDescriptor { Name = "x", Ordinal = 0, DeclaredType = VarType.I4 },
                ],
                ReturnType = VarType.I4,
            },
            (args, _) =>
            {
                invocationCount++;
                Assert.True(hostExt.RevokeFunction(token)); // Revoke while in flight (T-INT-50).
                return PortableServiceResult.Ok<OwnedVariant>(OwnedVariant.FromInt32(args[0].AsInt32() * 2));
            });
        Assert.True(reg.Succeeded);
        token = reg.Value;

        AllocationBudget udfBudget = new(4096);
        using OwnedVariant xArg = OwnedVariant.FromInt32(21);
        PortableServiceResult<OwnedVariant> firstCall = hostExt.InvokeFunction("DoubleIt", [xArg], udfBudget);
        Assert.True(firstCall.Succeeded);
        using OwnedVariant resultVal = firstCall.Value!;
        Assert.Equal(42, resultVal.AsInt32());
        Assert.Equal(1, invocationCount);
        Assert.Equal(0, udfBudget.Reserved);

        // Subsequent invocation after revocation is refused cleanly, and detached activation registry refuses host calls (Gate 4 Finding 3).
        PortableServiceResult<OwnedVariant> afterRevoke = hostExt.InvokeFunction("DoubleIt", [xArg], udfBudget);
        Assert.False(afterRevoke.Succeeded);
        Assert.Equal(PortableHResults.DISP_E_UNKNOWNNAME, afterRevoke.HResult);
        Assert.Equal("HostExtension.FunctionNotRegisteredOrRevoked", afterRevoke.Failure!.Code);
        Assert.Equal(1, invocationCount);

        PortableServiceResult<OwnedVariant> detachedCall = hostExt.InvokeFunction("DoubleIt", [xArg], udfBudget, unbound);
        Assert.False(detachedCall.Succeeded);
        Assert.Equal("HostExtension.HostBindingNotActive", detachedCall.Failure!.Code);
    }

    // -------------------------------------------------------------------------
    // 6. FND-EVENT: Connection Points, Reentrant Unadvise & Shutdown Drain (T-INT-44/45, T-PLAT-01)
    // -------------------------------------------------------------------------

    [Fact]
    public void ConnectionPoints_enforce_iid_cookies_duplicate_advise_reentrant_unadvise_enumeration_and_shutdown_drain()
    {
        PortableServiceProvenance provenance = PortableServiceProvenance.ConstructedModel(TargetDeclarations.Wasm32Ilp32);
        PortableConnectionPointContainer container = new([EventsInterfaceId, AltEventsInterfaceId], provenance, maxCookiePerPoint: 5);

        Assert.Equal(2, container.ConnectionPointCount);
        Assert.Equal(PortableHResults.CONNECT_E_NOCONNECTION, container.FindConnectionPoint(Guid.NewGuid()).HResult);
        PortableConnectionPoint cp = container.FindConnectionPoint(EventsInterfaceId).Value!;

        // EnumConnectionPoints supports Next/Skip/Reset/Clone.
        using PortableEnumConnectionPoints cpEnum = container.EnumConnectionPoints();
        PortableServiceResult<PortableConnectionPoint[]> firstCp = cpEnum.Next(1);
        Assert.Equal(PortableHResults.S_OK, firstCp.HResult);
        Assert.Same(cp, firstCp.Value![0]);
        using PortableEnumConnectionPoints cpClone = cpEnum.Clone().Value!;
        Assert.Equal(1, cpClone.Position);
        Assert.Equal(PortableHResults.S_OK, cpClone.Next(1).HResult);
        Assert.Equal(PortableHResults.S_FALSE, cpClone.Next(1).HResult);

        // Wrong outgoing IID sink refused without retaining reference.
        TestEventSink wrongSink = new(AltEventsInterfaceId);
        Assert.Equal(PortableHResults.CONNECT_E_CANNOTCONNECT, cp.Advise(wrongSink).HResult);
        Assert.Equal(1, wrongSink.RefCount);

        // Duplicate Advise of the same sink gets distinct nonzero monotonic cookies; unadvising one preserves the other.
        List<string> log = [];
        TestEventSink sinkA = new(EventsInterfaceId);
        TestEventSink sinkB = new(EventsInterfaceId);
        TestEventSink sinkC = new(EventsInterfaceId);

        uint cookieA1 = cp.Advise(sinkA).Value;
        uint cookieA2 = cp.Advise(sinkA).Value;
        uint cookieB = cp.Advise(sinkB).Value;
        uint cookieC = cp.Advise(sinkC).Value;
        Assert.Equal([1u, 2u, 3u, 4u], [cookieA1, cookieA2, cookieB, cookieC]);
        Assert.Equal(3, sinkA.RefCount); // caller(1) + 2 distinct subscriptions

        // Reentrant self-Unadvise (cookieA1) AND sibling-Unadvise (cookieB) during delivery (II-13 §14 F-148, T-INT-45).
        int? sinkARefCountInsideSelfUnadvise = null;
        sinkA.Handler = (source, cookie, dispId, args) =>
        {
            log.Add($"A:{cookie}:{args[0].AsInt32()}");
            if (cookie == cookieA1)
            {
                Assert.Equal(PortableHResults.S_OK, source.Unadvise(cookieA1));
                Assert.Equal(PortableHResults.S_OK, source.Unadvise(cookieB));
                // In-flight delivery hold keeps sinkA alive through its own callback!
                sinkARefCountInsideSelfUnadvise = sinkA.RefCount;
            }
            return PortableHResults.S_OK;
        };
        sinkB.Handler = (_, cookie, _, _) =>
        {
            log.Add($"B:{cookie}");
            return PortableHResults.S_OK;
        };
        sinkC.Handler = (_, cookie, _, args) =>
        {
            log.Add($"C:{cookie}:{args[0].AsInt32()}");
            return PortableHResults.S_OK;
        };

        using OwnedVariant evArg = OwnedVariant.FromInt32(77);
        PortableEventDeliveryReport report = cp.DeliverEvent(dispId: 1, [evArg]);
        Assert.True(report.AllSucceeded);
        Assert.Equal(3, report.DeliveredCount); // A:1, A:2, C:4
        Assert.Equal(1, report.SkippedCount); // B:3 skipped due to retirement during wave!
        Assert.Equal(["A:1:77", "A:2:77", "C:4:77"], log);
        Assert.Equal(3, sinkARefCountInsideSelfUnadvise); // Still retained by in-flight delivery + cookieA2 + caller!
        Assert.Equal(2, sinkA.RefCount); // After delivery: caller(1) + cookieA2(1)
        Assert.Equal(1, sinkB.RefCount); // After delivery: caller(1) only!
        Assert.Equal(2, cp.ActiveSubscriptionCount); // cookieA2 + cookieC

        // EnumConnections captures independent sink references and releases them on Dispose.
        using (PortableEnumConnections connEnum = cp.EnumConnections())
        {
            Assert.Equal(2, connEnum.Count);
            Assert.Equal(3, sinkA.RefCount);
            PortableServiceResult<PortableConnectionData[]> fetched = connEnum.Next(2);
            Assert.Equal(PortableHResults.S_OK, fetched.HResult);
            Assert.Equal(4, sinkA.RefCount);
            foreach (PortableConnectionData d in fetched.Value!)
            {
                d.Dispose();
            }
        }
        Assert.Equal(2, sinkA.RefCount); // Back to caller(1) + cookieA2(1).

        // Cookie exhaustion refuses CONNECT_E_ADVISELIMIT instead of wrapping onto active/stale cookies.
        uint cookie5 = cp.Advise(sinkB).Value;
        Assert.Equal(5u, cookie5);
        PortableServiceResult<uint> exhausted = cp.Advise(sinkB);
        Assert.False(exhausted.Succeeded);
        Assert.Equal(PortableHResults.CONNECT_E_ADVISELIMIT, exhausted.HResult);
        Assert.Equal(2, sinkB.RefCount); // Failed Advise balanced its AddRef cleanly!

        // Residual shutdown drain retires all active subscriptions and releases remaining sinks even if one Release throws (Gate 4 Finding 4).
        sinkA.ThrowOnRelease = true;
        int drained = container.DrainAllForShutdown();
        Assert.Equal(3, drained); // cookieA2, cookieC, cookie5
        Assert.Equal(0, cp.ActiveSubscriptionCount);
        Assert.Equal(1, sinkA.RefCount);
        Assert.Equal(1, sinkB.RefCount);
        Assert.Equal(1, sinkC.RefCount);
        Assert.Equal(PortableHResults.CONNECT_E_CANNOTCONNECT, cp.Advise(sinkA).HResult);
    }

    // -------------------------------------------------------------------------
    // Local constructed test doubles (never claim ACE or live CalcVBA qualification)
    // -------------------------------------------------------------------------

    private sealed class TestPortableObject(
        Guid id,
        HostBindingId hostBinding,
        ProgramGenerationId generation,
        IEnumerable<Guid> interfaces,
        Action? onFinalRelease = null)
        : PortableObjectBase(id, hostBinding, generation, interfaces, onFinalRelease);

    private sealed class TestEventSink(Guid supportedOutgoingIid) : IPortableEventSink
    {
        private int _refCount = 1;

        public Guid SinkIdentity { get; } = Guid.NewGuid();
        public int RefCount => Volatile.Read(ref _refCount);
        public bool ThrowOnRelease { get; set; }
        public Func<PortableConnectionPoint, uint, int, IReadOnlyList<OwnedVariant>, int>? Handler { get; set; }

        public bool SupportsOutgoingInterface(Guid outgoingInterfaceId) => outgoingInterfaceId == supportedOutgoingIid;
        public int AddRef() => Interlocked.Increment(ref _refCount);

        public int Release()
        {
            int next = Interlocked.Decrement(ref _refCount);
            if (ThrowOnRelease)
            {
                throw new InvalidOperationException("Simulated sink Release fault.");
            }
            return next;
        }

        public int OnEvent(PortableConnectionPoint source, uint cookie, int dispId, IReadOnlyList<OwnedVariant> arguments) =>
            Handler is not null ? Handler(source, cookie, dispId, arguments) : PortableHResults.S_OK;
    }

    private sealed class StubPortableHostAuthority : IPortableHostAuthority
    {
        public bool IsEngineLatchHeld() => false;

        public Task<PreparationStepOutcome> PrepareHostServicesAsync(
            BrowserDeploymentPlan plan,
            BootstrapAttempt attempt,
            CancellationToken cancellationToken) =>
            Task.FromResult(PreparationStepOutcome.Success(["foundation-alloc", "type-info", "udf-host"], ["aux-scratch"]));

        public Task<CrossOriginIsolationProbeResult> ProbeSharedMemoryCellAsync(
            BrowserDeploymentPlan plan,
            BootstrapAttempt attempt,
            CancellationToken cancellationToken) =>
            Task.FromResult(new CrossOriginIsolationProbeResult
            {
                CallerOriginMatchesBroker = true,
                SameAgentCluster = true,
                EffectiveCrossOriginIsolated = true,
                SharedCellWriteObserved = true,
                AtomicsWaitSupported = true,
            });

        public Task<PreparationStepOutcome> BindRuntimeOwnerAsync(
            BrowserDeploymentPlan plan,
            ProgramGenerationId candidateGeneration,
            BootstrapAttempt attempt,
            CancellationToken cancellationToken) =>
            Task.FromResult(PreparationStepOutcome.Success(["calcvba-runtime"]));

        public Task<PreparationStepOutcome> PrepareStorageRoutesAsync(
            BrowserDeploymentPlan plan,
            BootstrapAttempt attempt,
            CancellationToken cancellationToken) =>
            Task.FromResult(PreparationStepOutcome.Success(["vfs-broker"]));

        public Task<IReadOnlyList<string>> RetireOwnersAsync(
            IReadOnlyList<string> owners,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<string>>([]);
    }
}
