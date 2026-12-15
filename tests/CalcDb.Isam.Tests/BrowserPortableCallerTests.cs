using System.Runtime.InteropServices;
using CalcDb.Catalog;
using CalcDb.Catalog.Browser;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Browser;
using CalcDb.Isam.Portable;
using CalcDb.Storage;
using CalcDb.Storage.Browser;
using CalcDb.Values;
using CalcDb.Values.Portable;

namespace CalcDb.Isam.Tests;

/// <summary>
/// Acceptance and parity tests for <c>W-08/portable-caller</c> (<c>69q3</c>, <c>II-16 §24</c> p.545 &amp; p.757–758,
/// <c>II-14 §§1–5</c>, <c>II-13 §§6–14, 26–32</c>):
/// verifies browser target instantiation over <c>W-02/portable-domain</c> + <c>W-02/portable-services</c> +
/// <c>W-04/browser-reader-cursor</c> (<c>IsObservedBrowserRuntime = false</c>, <c>IsObservedPortableRuntime = false</c>),
/// explicit refusal of the generic native non-Windows selector (<c>PortableNativeLp64</c>),
/// <c>WASM-ABI</c> handle/pointer/alignment/domain/vtable discipline (<c>0x1204</c>/slot <c>19</c>),
/// <c>FND-TYPE</c>/<c>FND-DISPATCH</c>/<c>FND-ENUM</c>/<c>FND-ERROR</c>/<c>FND-EVENT</c>/<c>HOST-PORT</c>
/// (<c>T-INT-42..46/56/57/59</c>, <c>T-PLAT-01/02/04</c>), real frozen <c>.accdb</c>/<c>.mdb</c> direct-read parity
/// against native <c>CalcDb.Isam</c>/<c>CalcDb.Catalog</c>, and downstream extension seams for
/// <c>W-10/browser-readers-only</c> (<c>mdjx</c>) and <c>W-08/browser-dynamic-path</c> (<c>pr9k</c>).
/// </summary>
public sealed unsafe class BrowserPortableCallerTests
{
    private const int PageSize = 4096;
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    // Retained oracle fixtures from evidence/artifacts (probes/fixtures.json).
    private const string T1Accdb = "486e67a3af61f4fedf267d3345b50d0b3dc6e10db7dea76bc93a2aad8fc57b32";         // R-ORACLE-1
    private const string RichAccdb = "3b512c8f10e3ab22e434d9d6e69435bf231a310044b20cdb1c03069c1be34e95";       // r-dao-1b-rich.accdb
    private const string RichMdb = "c0c012762114c7d6a0ab6369e1ffac46cea8718f22c86152dce1f8ba3c3a7c75";         // r-dao-1b-rich-mdb.mdb
    private const string BigAccdb = "37cb1596da09f7b6ba43f90571a8d381a057852eb7d762c73044c0a839134012";        // 2048 rows, PK + bookmarks
    private const string NavAccdb = "49288e9c099e3b28218a88a1c5a28a0053476f2e6d078898dd091510bc93be7d";        // PK_C / IX_AA Seek
    private const string LvalAccdb = "52e5b58aebdf37d88325330a998618b814cb6faa1b3e7dcc57affca4a07b740c";       // r-q43-lval-accdb.accdb
    private const string LvalMdb = "4e2bc707070cff64d5e7fd2a35a90a08be178a398dcaf68bd5089af3e5017bf5";         // r-q43-lval-mdb.mdb

    private static readonly AllocatorDomainDescriptor WasmAllocators = new(
        "wasm-bstr-alloc",
        "wasm-safearray-alloc",
        "wasm-taskmem-alloc",
        "wasm-internal-alloc");

    private static ActiveDeploymentBinding CreateBrowserBinding(
        StorageRouteKind route = StorageRouteKind.DirectPreparedHandle,
        ulong generation = 1,
        string memoryDomain = "wasm-mem-A",
        string callDomain = "wasm-table-A",
        bool prestagedOnly = false,
        SuspensionPolicy suspension = SuspensionPolicy.BlockedCallerLocal,
        bool brokerCanInvokeRuntime = false,
        DeploymentTargetKind targetKind = DeploymentTargetKind.Wasm32Browser,
        TargetDeclaration? targetDeclaration = null)
    {
        StorageRouteKind effectiveRoute = prestagedOnly ? StorageRouteKind.PrestagedDirectOnly : route;
        return new ActiveDeploymentBinding
        {
            HostBinding = new HostBindingId(101),
            ProgramGeneration = new ProgramGenerationId(generation),
            TargetKind = targetKind,
            TargetDeclaration = targetDeclaration ?? TargetDeclarations.Wasm32Ilp32,
            MemoryDomain = new MemoryDomainId(memoryDomain),
            CallDomain = new CallDomainId(callDomain),
            Allocators = WasmAllocators,
            RuntimeOwner = new RuntimeOwnerId("calcvba-wasm32-worker"),
            ExecutionProfile = new BrowserExecutionProfile
            {
                CallerWorkerId = "caller-worker-1",
                LifecycleSupervisorId = "window-supervisor",
                StorageBrokerId = prestagedOnly ? null : "storage-broker-1",
                StorageBrokerCanInvokeRuntime = brokerCanInvokeRuntime,
                SuspensionPolicy = suspension,
                IsPrestagedOnly = prestagedOnly,
                DefaultDatabaseRoute = effectiveRoute,
            },
            StorageProfile = new StorageProfileDescriptor
            {
                RouteKind = effectiveRoute,
                ByteTransfers = ByteTransferSemantics.PositionedReadOnly,
                LockAdmission = LockAdmissionSemantics.BrowserExclusiveSyncHandle,
                IncarnationIdentity = IncarnationIdentitySemantics.CanonicalEntryKeyAndSessionIncarnation,
                Enumeration = prestagedOnly
                    ? NamespaceEnumerationSemantics.FixedPrestagedSetOnly
                    : NamespaceEnumerationSemantics.DynamicNamespaceEnumeration,
                Updates = UpdateMutationSemantics.ReadOnly,
                TransactionScope = TransactionScopeSemantics.SingleDomainLocalLockersOnly,
                ObservedDurability = ObservedDurabilitySemantics.CloseDoesNotFlush,
                SupportsTruncate = false,
                EvidenceProvenance = "ConstructedModel:W-08/portable-caller",
            },
            RetainedOwners = ["wasm-linear-mem", "opfs-direct-handles", "calcvba-host-udf"],
        };
    }

    private sealed class PreparedFixtureSession : IDisposable
    {
        public required InMemoryBrowserBackend Backend { get; init; }
        public required BrowserFileSession FileSession { get; init; }
        public required BrowserPositionedFile PositionedFile { get; init; }
        public required BrowserReadCacheSession CacheSession { get; init; }
        public BrowserMemoryBudget? MemoryBudget { get; init; }

        public void Dispose()
        {
            CacheSession.Dispose();
            PositionedFile.Dispose();
            Backend.Dispose();
        }
    }

    private static PreparedFixtureSession CreateDirectFixtureSession(
        byte[] imageBytes,
        string canonicalKey = "opfs-main:1/work/db.accdb",
        string requestedPath = "work/db.accdb",
        bool prestaged = false,
        int frameCount = 64,
        BrowserMemoryBudget? memoryBudget = null)
    {
        byte[] copy = [.. imageBytes];
        BrowserRouteKind routeKind = prestaged ? BrowserRouteKind.PrestagedDirectOnly : BrowserRouteKind.DirectPreparedHandle;
        BrowserAdmissionProfile admission = prestaged ? BrowserAdmissionProfile.PrestagedFallbackNoSab : BrowserAdmissionProfile.ExclusiveDirect;
        BrowserFaultProfile fault = BrowserFaultProfile.ConservativeConstructedModel() with
        {
            SupportsSharedArrayBuffer = !prestaged,
        };
        InMemoryBrowserBackend raw = new($"handle-{canonicalKey}", copy, modeRequested: "read-only");
        EntryBinding entry = new(
            canonicalKey,
            requestedPath,
            17,
            routeKind,
            BrowserAccessRights.ReadOnly,
            admission,
            handleModeRequested: "read-only",
            handleModeEffective: "read-only");
        BrowserFileSession fileSession = new(17, entry, fault, (ulong)copy.Length);
        BrowserPositionedFile file = BrowserPositionedFile.CreateDirect(fileSession, raw);
        BrowserReadCacheSession cacheSession = new(
            file,
            PageSize,
            frameCount,
            memoryBudget: memoryBudget);
        return new PreparedFixtureSession
        {
            Backend = raw,
            FileSession = fileSession,
            PositionedFile = file,
            CacheSession = cacheSession,
            MemoryBudget = memoryBudget,
        };
    }

    private static (PageCache Cache, ulong PageCount, CatalogSnapshot Catalog) OpenNative(byte[] bytes)
    {
        MemoryDatabaseFile file = new([.. bytes], PageSize);
        FilePageSource source = new(file, PageSize, file.PageCount, (ulong)bytes.Length);
        PageCache cache = new(source, file.Incarnation, PageSize, 64);
        CatalogSnapshot? snapshot = CatalogBootstrap.Open(cache, D, file.PageCount, out CatalogFailure? failure, readProperties: false);
        Assert.NotNull(snapshot);
        Assert.Null(failure);
        return (cache, file.PageCount, snapshot!);
    }

    private static TableDefinition DecodeNativeTable(PageCache cache, CatalogSnapshot catalog, string tableName)
    {
        CatalogEntry entry = catalog.LocalTables(D).Single(e => string.Equals(e.Name, tableName, StringComparison.OrdinalIgnoreCase));
        ReadOnlyMemory<byte>? ReadPage(uint p)
        {
            using PagePin? pin = cache.Pin(p).Pin;
            return pin?.Bytes.ToArray();
        }
        TableDefSegmentView? view = TableDefSegmentView.Open((uint)entry.Id, ReadPage, D, 64, out string? vf);
        Assert.NotNull(view);
        Assert.Null(vf);
        TableDefinition? def = TableDefDecoder.Decode(view!, (uint)entry.Id, D, out string? df);
        Assert.NotNull(def);
        Assert.Null(df);
        return def!;
    }

    private static string ReadBstr(OwnedVariant? variant)
    {
        Assert.NotNull(variant);
        Assert.Equal(VarType.Bstr, variant!.Type);
        Assert.True(PortableNativeValueCodec.TryReadString(variant, out string text));
        return text;
    }

    private static bool ReadBool(OwnedVariant? variant)
    {
        Assert.NotNull(variant);
        Assert.Equal(VarType.Bool, variant!.Type);
        Assert.True(PortableNativeValueCodec.TryReadBoolean(variant, out bool b));
        return b;
    }

    private static int ReadInt(OwnedVariant? variant)
    {
        Assert.NotNull(variant);
        Assert.True(PortableNativeValueCodec.TryReadInt32(variant!, out int v));
        return v;
    }

    private static PortableObjectHandle OpenReadOnlyDatabase(
        BrowserPortableCallerRuntime runtime,
        PortableObjectHandle engine,
        DomainParticipantContext caller,
        string path)
    {
        using OwnedVariant pathVar = OwnedVariant.FromText(path);
        using OwnedVariant roTrue = OwnedVariant.FromBoolean(true);
        return InvokeAndGetHandle(
            runtime,
            engine,
            caller,
            "OpenDatabase",
            PortableInvokeKind.Method,
            PortableDispParams.FromLogicalOrder(
                positional: [PortableDispatchArgument.FromValue(pathVar)],
                named: [(2, PortableDispatchArgument.FromValue(roTrue))]));
    }

    private static PortableObjectHandle InvokeAndGetHandle(
        BrowserPortableCallerRuntime runtime,
        PortableObjectHandle target,
        DomainParticipantContext caller,
        string memberName,
        PortableInvokeKind kind,
        PortableDispParams? args = null)
    {
        using PortableDispatchInvokeResult res = runtime.InvokeDispatchByName(target, caller, memberName, kind, args);
        Assert.True(res.Succeeded, $"{memberName} failed: {res.Failure?.Code} {res.Failure?.Message}");
        Assert.NotNull(res.ReturnValue);
        PortableServiceResult<PortableObjectHandle> handleRes = runtime.TryGetHandleFromVariant(res.ReturnValue!, caller);
        Assert.True(handleRes.Succeeded, handleRes.Failure?.Message);
        return handleRes.Value;
    }

    private static void AssertVariantMatchesNative(OwnedVariant actual, in NativeValue native, string context)
    {
        switch (native.Kind)
        {
            case NativeKind.Null:
                Assert.Equal(VarType.Null, actual.Type);
                break;

            case NativeKind.Boolean:
                Assert.Equal(VarType.Bool, actual.Type);
                Assert.Equal(native.Boolean, ReadBool(actual));
                break;

            case NativeKind.Byte:
                Assert.Equal(VarType.UI1, actual.Type);
                Assert.Equal((byte)native.Integer, ReadInt(actual));
                break;

            case NativeKind.Integer:
                Assert.Equal(VarType.I2, actual.Type);
                Assert.Equal((short)native.Integer, ReadInt(actual));
                break;

            case NativeKind.Long:
                Assert.Equal(VarType.I4, actual.Type);
                Assert.Equal((int)native.Integer, actual.AsInt32());
                break;

            case NativeKind.BigInt:
                Assert.Equal(VarType.I8, actual.Type);
                Assert.Equal(native.Integer, actual.Pointer->Int64);
                break;

            case NativeKind.Currency:
                Assert.Equal(VarType.Currency, actual.Type);
                Assert.Equal(native.Integer, actual.Pointer->Int64);
                break;

            case NativeKind.Single:
                Assert.Equal(VarType.R4, actual.Type);
                Assert.Equal((uint)native.Bits, *(uint*)&actual.Pointer->Int64);
                break;

            case NativeKind.Double:
                Assert.Equal(VarType.R8, actual.Type);
                Assert.Equal(native.Bits, (ulong)actual.Pointer->Int64);
                break;

            case NativeKind.DateTime:
                Assert.Equal(VarType.Date, actual.Type);
                Assert.Equal(native.Bits, (ulong)actual.Pointer->Int64);
                break;

            case NativeKind.Decimal:
                Assert.Equal(VarType.Decimal, actual.Type);
                DecimalValue d = actual.AsDecimal();
                Assert.Equal(native.Scale, d.Scale);
                Assert.Equal(native.Decimal.Negative, d.Negative);
                Assert.Equal(native.Decimal.High32, d.High32);
                Assert.Equal(native.Decimal.Low64, d.Low64);
                break;

            case NativeKind.Text:
                Assert.Equal(VarType.Bstr, actual.Type);
                Assert.Equal(native.Text ?? string.Empty, ReadBstr(actual));
                break;

            case NativeKind.Guid:
                Assert.Equal(VarType.Bstr, actual.Type);
                string expectedGuid = "{guid " + new Guid(native.Bytes!).ToString("B").ToUpperInvariant() + "}";
                Assert.Equal(expectedGuid, ReadBstr(actual));
                break;

            case NativeKind.Binary:
            case NativeKind.LongBinary:
                if (native.Bytes is { Length: > 0 } expectedBytes)
                {
                    Assert.Equal(VarType.Array | VarType.UI1, actual.Type);
                    Assert.True(PortableNativeValueCodec.TryReadByteArray(actual, out byte[] actualBytes), context);
                    Assert.Equal(expectedBytes, actualBytes);
                }
                else
                {
                    Assert.Equal(VarType.Null, actual.Type);
                }
                break;

            default:
                Assert.Fail($"Unexpected NativeKind {native.Kind} at {context}");
                break;
        }
    }

    // -------------------------------------------------------------------------
    // 1. Target instantiation & honest provenance (II-16 §24 p.545, p.757-758; T-INT-56/57)
    // -------------------------------------------------------------------------

    [Fact]
    public void TargetSelector_AdmitsBrowserWasm32ConstructedModel_AndRefusesGenericNativeNonWindowsByName()
    {
        // II-16 §24 p.545 & p.757: Browser target is explicitly realized over W-02/portable-domain + W-02/portable-services + W-04/browser-reader-cursor.
        PortableTargetQualificationResult browser = PortableTargetSelector.SelectTarget(PortableCallerTargetKind.BrowserWasm32);
        Assert.True(browser.IsAdmitted);
        Assert.NotNull(browser.Provenance);
        Assert.Equal(PortableCallerTargetKind.BrowserWasm32, browser.Provenance!.TargetKind);
        Assert.Equal(TargetDeclarations.Wasm32Ilp32.Target, browser.Provenance.TargetDeclaration.Target);
        Assert.Equal(BrowserVerificationOrigin.ConstructedModel, browser.Provenance.VerificationOrigin);
        Assert.False(browser.Provenance.IsObservedBrowserRuntime);
        Assert.False(browser.Provenance.IsObservedPortableRuntime);

        // II-16 §24 p.545 & p.758 (T-INT-56): Generic native non-Windows selector MUST be refused by name until expanded into a qualified native realization.
        PortableTargetQualificationResult nativeNonWin = PortableTargetSelector.SelectTarget(
            PortableCallerTargetKind.NativeNonWindowsLp64,
            TargetDeclarations.PortableNativeLp64);
        Assert.False(nativeNonWin.IsAdmitted);
        Assert.Equal(PortableTargetSelector.NativeNonWindowsRefusalCode, nativeNonWin.RefusalCode);
        Assert.Contains("II-16", nativeNonWin.Detail);

        // Windows x64 uses the native CalcDb.Com lane, not W-08/portable-caller.
        PortableTargetQualificationResult winX64 = PortableTargetSelector.SelectTarget(
            DeploymentTargetKind.WindowsX64,
            TargetDeclarations.WindowsX64);
        Assert.False(winX64.IsAdmitted);
        Assert.Equal(PortableTargetSelector.WindowsLaneRefusalCode, winX64.RefusalCode);

        // Browser runtime TryCreateForBrowser also rejects PortableNativeNonWindows, JSPI, and broker-invoking-runtime.
        PrestagedBrowserRouteProvider provider = new();
        ActiveDeploymentBinding lp64Binding = CreateBrowserBinding(
            targetKind: DeploymentTargetKind.PortableNativeNonWindows,
            targetDeclaration: TargetDeclarations.PortableNativeLp64);
        PortableServiceResult<BrowserPortableCallerRuntime> lp64Runtime = BrowserPortableCallerRuntime.TryCreateForBrowser(lp64Binding, provider);
        Assert.False(lp64Runtime.Succeeded);
        Assert.Equal(PortableHResults.E_NOTIMPL, lp64Runtime.HResult);
        Assert.Equal(PortableTargetSelector.NativeNonWindowsRefusalCode, lp64Runtime.Failure!.Code);

        ActiveDeploymentBinding jspiBinding = CreateBrowserBinding(suspension: SuspensionPolicy.JspiUnqualifiedRefused);
        PortableServiceResult<BrowserPortableCallerRuntime> jspiRuntime = BrowserPortableCallerRuntime.TryCreateForBrowser(jspiBinding, provider);
        Assert.False(jspiRuntime.Succeeded);
        Assert.Equal("NotModelled.JspiSuspension", jspiRuntime.Failure!.Code);

        ActiveDeploymentBinding badBrokerBinding = CreateBrowserBinding(brokerCanInvokeRuntime: true);
        PortableServiceResult<BrowserPortableCallerRuntime> badBrokerRuntime = BrowserPortableCallerRuntime.TryCreateForBrowser(badBrokerBinding, provider);
        Assert.False(badBrokerRuntime.Succeeded);
        Assert.Equal("ExecutionPolicy.BrokerCannotInvokeRuntime", badBrokerRuntime.Failure!.Code);
    }

    // -------------------------------------------------------------------------
    // 2. WASM-ABI handle bounds, alignment, DomainPointerGuard (0x1204 / slot 19; T-PLAT-01/02)
    // -------------------------------------------------------------------------

    [Fact]
    public void T_PLAT_01_02_WasmAbi_Enforces32BitBounds_Alignment_0x1204CrossMemory_AndSlot19CrossCallDomain()
    {
        // Raw 32-bit pointer bounds, guard-page, max-handle, and alignment checks (F8).
        Assert.Equal("WasmAbi.NullHandlePointer", PortableObjectHandle.ValidateRawWasm32Address(0).Failure!.Code);
        Assert.Equal("WasmAbi.AddressExceeds32BitBounds", PortableObjectHandle.ValidateRawWasm32Address(0x1_0000_0000UL).Failure!.Code);
        Assert.Equal("WasmAbi.MisalignedPointer", PortableObjectHandle.ValidateRawWasm32Address(0x1204).Failure!.Code);
        Assert.Equal("WasmAbi.AddressInGuardPage", PortableObjectHandle.ValidateRawWasm32Address(0x0000_0008).Failure!.Code);
        Assert.Equal("WasmAbi.AddressAboveMaxHandle", PortableObjectHandle.ValidateRawWasm32Address(0xFFFF_FFFFUL, requiredAlignment: 1).Failure!.Code);
        Assert.True(PortableObjectHandle.ValidateRawWasm32Address(0x0001_0000).Succeeded);

        // Cross-worker/UI raw pointer/interface/slot payloads are prohibited (II-14 §§1, 4).
        Assert.False(DomainPointerGuard.ValidateWorkerUiBoundaryPayload(CrossBoundaryPayloadKind.RawMemoryPointer).IsAdmitted);
        Assert.False(DomainPointerGuard.ValidateWorkerUiBoundaryPayload(CrossBoundaryPayloadKind.InterfacePointer).IsAdmitted);
        Assert.False(DomainPointerGuard.ValidateWorkerUiBoundaryPayload(CrossBoundaryPayloadKind.IndirectCallTableSlot).IsAdmitted);
        Assert.True(DomainPointerGuard.ValidateWorkerUiBoundaryPayload(CrossBoundaryPayloadKind.ExplicitOwnedBytes).IsAdmitted);
        Assert.True(DomainPointerGuard.ValidateWorkerUiBoundaryPayload(CrossBoundaryPayloadKind.OpaqueHostRequestHandle).IsAdmitted);

        using PreparedFixtureSession fixture = CreateDirectFixtureSession(NativeFixtures.Read(T1Accdb));
        PrestagedBrowserRouteProvider provider = new();
        provider.RegisterPrepared("work/t1.accdb", fixture.CacheSession);

        ActiveDeploymentBinding binding = CreateBrowserBinding();
        using BrowserPortableCallerRuntime runtime = BrowserPortableCallerRuntime.TryCreateForBrowser(binding, provider).Value!;
        Assert.False(runtime.IsObservedBrowserRuntime);
        Assert.False(runtime.IsObservedPortableRuntime);

        DomainParticipantContext validCaller = runtime.RuntimeDomain;
        DomainParticipantContext otherMemory = validCaller with { MemoryDomain = new MemoryDomainId("wasm-mem-B") };
        DomainParticipantContext otherCallDomain = validCaller with { CallDomain = new CallDomainId("wasm-table-B") };
        DomainParticipantContext otherGeneration = validCaller with { ProgramGeneration = new ProgramGenerationId(2) };
        DomainParticipantContext otherAllocator = validCaller with
        {
            Allocators = new AllocatorDomainDescriptor("other-bstr", "other-sa", "other-task", "other-int"),
        };

        // Cross-memory activation refused before public object issuance.
        PortableServiceResult<PortableObjectHandle> crossMemAct = runtime.ActivateDbEngine(otherMemory);
        Assert.False(crossMemAct.Succeeded);
        Assert.Equal("DomainTransfer.MemoryDomainMismatch", crossMemAct.Failure!.Code);

        // Valid activation through DAO.DBEngine.120 + open T1 + retain Field handle.
        PortableObjectHandle engineHandle = runtime.ActivateDbEngine(validCaller, PortableDaoTypeCatalog.DaoCompatProgId).Value;
        Assert.True(engineHandle.IsAddressWellFormed);

        using OwnedVariant dbNameArg = OwnedVariant.FromText("work/t1.accdb");
        using OwnedVariant roArg = OwnedVariant.FromBoolean(true);
        PortableObjectHandle dbHandle = InvokeAndGetHandle(
            runtime,
            engineHandle,
            validCaller,
            "OpenDatabase",
            PortableInvokeKind.Method,
            PortableDispParams.FromLogicalOrder(
                positional: [PortableDispatchArgument.FromValue(dbNameArg)],
                named: [(2, PortableDispatchArgument.FromValue(roArg))]));

        using OwnedVariant tblArg = OwnedVariant.FromText("T1");
        PortableObjectHandle rsHandle = InvokeAndGetHandle(
            runtime,
            dbHandle,
            validCaller,
            "OpenRecordset",
            PortableInvokeKind.Method,
            PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(tblArg)]));

        PortableObjectHandle fieldsHandle = InvokeAndGetHandle(runtime, rsHandle, validCaller, "Fields", PortableInvokeKind.PropertyGet);
        using OwnedVariant fNameS = OwnedVariant.FromText("S");
        PortableObjectHandle fieldHandle = InvokeAndGetHandle(
            runtime,
            fieldsHandle,
            validCaller,
            "Item",
            PortableInvokeKind.PropertyGet,
            PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(fNameS)]));

        // II-14 §1 constructed witness 1: same numeric pointer 0x1204 across distinct MemoryDomainId refused by DomainPointerGuard.
        DomainTransferResult ptr0x1204 = DomainPointerGuard.ValidateDirectPointerTransfer(
            otherMemory,
            validCaller,
            rawPointerAddress: 0x1204,
            resourceKind: "BSTR",
            TargetDeclarations.Wasm32Ilp32,
            TargetDeclarations.Wasm32Ilp32);
        Assert.False(ptr0x1204.IsAdmitted);
        Assert.Equal("DomainTransfer.MemoryDomainMismatch", ptr0x1204.Refusal!.Code);

        // Cross-memory, cross-generation, and cross-allocator dereferences on the live Field handle are all refused.
        Assert.Equal("DomainTransfer.MemoryDomainMismatch", runtime.ResolveHandle<PortableDaoField>(fieldHandle, otherMemory).Failure!.Code);
        Assert.Equal("DomainTransfer.ProgramGenerationMismatch", runtime.ResolveHandle<PortableDaoField>(fieldHandle, otherGeneration).Failure!.Code);
        Assert.Equal("DomainTransfer.AllocatorDomainMismatch", runtime.ResolveHandle<PortableDaoField>(fieldHandle, otherAllocator).Failure!.Code);

        // II-14 §1 constructed witness 2 (T-PLAT-02): real DAO _Field vtable slot 19 (_Field::get_Attributes) refused
        // across distinct CallDomainId by DomainPointerGuard.ValidateIndirectCallSlot BEFORE handle dereference!
        const string expectedFieldAttributesSig = "_Field.Attributes:PropertyGet:I4";
        using (PortableDispatchInvokeResult crossCallRes = runtime.InvokeTypedVtableSlot(
            fieldHandle,
            otherCallDomain,
            PortableDaoTypeCatalog.VtableSlotFieldAttributesGet,
            expectedFieldAttributesSig))
        {
            Assert.False(crossCallRes.Succeeded);
            Assert.Equal("DomainTransfer.CallDomainMismatch", crossCallRes.Failure!.Code);
            Assert.NotNull(crossCallRes.Failure.DomainRefusal);
            Assert.Equal(DomainPointerGuard.SameCallDomainAndGenerationContract, crossCallRes.Failure.DomainRefusal!.RequiredBoundaryRepresentation);
        }

        // Same-domain slot 19 with wrong signature is also refused.
        using (PortableDispatchInvokeResult wrongSigRes = runtime.InvokeTypedVtableSlot(
            fieldHandle,
            validCaller,
            PortableDaoTypeCatalog.VtableSlotFieldAttributesGet,
            "_Field.Wrong:PropertyGet:I4"))
        {
            Assert.False(wrongSigRes.Succeeded);
            Assert.Equal("DomainTransfer.CallSignatureMismatch", wrongSigRes.Failure!.Code);
        }

        // Same-domain slot 19 (_Field::get_Attributes) succeeds and returns the field's DAO attribute bitmask.
        using (PortableDispatchInvokeResult okSlot19 = runtime.InvokeTypedVtableSlot(
            fieldHandle,
            validCaller,
            PortableDaoTypeCatalog.VtableSlotFieldAttributesGet,
            expectedFieldAttributesSig))
        {
            Assert.True(okSlot19.Succeeded, okSlot19.Failure?.Message);
            Assert.NotNull(okSlot19.ReturnValue);
            Assert.Equal(VarType.I4, okSlot19.ReturnValue!.Type);
        }

        // Same-domain real DAO _Field vtable slot 17 (_Field::get_Value) reads the real T1.S string value!
        const string expectedFieldValueSig = "_Field.Value:PropertyGet:Variant";
        using (PortableDispatchInvokeResult okSlot17 = runtime.InvokeTypedVtableSlot(
            fieldHandle,
            validCaller,
            PortableDaoTypeCatalog.VtableSlotFieldValueGet,
            expectedFieldValueSig))
        {
            Assert.True(okSlot17.Succeeded, okSlot17.Failure?.Message);
            Assert.NotNull(okSlot17.ReturnValue);
            Assert.False(string.IsNullOrEmpty(ReadBstr(okSlot17.ReturnValue)));
        }

        // Cleanup handles cleanly.
        Assert.True(runtime.ReleaseHandle(fieldHandle, validCaller).Succeeded);
        Assert.True(runtime.ReleaseHandle(fieldsHandle, validCaller).Succeeded);
        Assert.True(runtime.ReleaseHandle(rsHandle, validCaller).Succeeded);
        Assert.True(runtime.ReleaseHandle(dbHandle, validCaller).Succeeded);
        Assert.True(runtime.ReleaseHandle(engineHandle, validCaller).Succeeded);
        Assert.Equal(0, runtime.Handles.LiveHandleCount);
    }

    // -------------------------------------------------------------------------
    // 3. FND-TYPE (T-INT-42) & FND-DISPATCH (T-INT-43): Metadata, leases, named/reversed/ByRef args
    // -------------------------------------------------------------------------

    [Fact]
    public void T_INT_42_43_TypeLibrary_Leases_InheritedResolution_And_DispatchArgumentForms()
    {
        using PreparedFixtureSession fixture = CreateDirectFixtureSession(NativeFixtures.Read(NavAccdb));
        PrestagedBrowserRouteProvider provider = new();
        provider.RegisterPrepared("work/nav.accdb", fixture.CacheSession);

        ActiveDeploymentBinding binding = CreateBrowserBinding();
        using BrowserPortableCallerRuntime runtime = BrowserPortableCallerRuntime.TryCreateForBrowser(binding, provider).Value!;
        DomainParticipantContext caller = runtime.RuntimeDomain;

        // T-INT-42: Real DAO library GUID, coclass default interface, inherited _Collection members, and descriptor lease unload gating.
        Assert.Equal(PortableDaoTypeCatalog.LibraryId, runtime.TypeLibrary.LibraryId);
        Assert.True(runtime.TypeLibrary.TryGetTypeInfo(PortableDaoTypeCatalog.ClsidDbEngine, out PortableTypeInfo? coclassInfo));
        Assert.True(coclassInfo!.GetIDsOfNames(["opendatabase", "readonly", "name"]).Succeeded);

        Assert.True(runtime.TypeLibrary.TryGetTypeInfo(PortableDaoTypeCatalog.IidTableDefs, out PortableTypeInfo? tableDefsInfo));
        PortableServiceResult<int[]> inheritedCountIds = tableDefsInfo!.GetIDsOfNames(["cOuNt"]);
        Assert.True(inheritedCountIds.Succeeded);
        Assert.Equal(PortableDaoTypeCatalog.DispIdCollectionCount, inheritedCountIds.Value![0]);
        Assert.True(tableDefsInfo.ResolveDefaultMember(PortableInvokeKind.PropertyGet, 1).Succeeded);

        // Descriptor lease blocks CanUnloadNow until disposed.
        using (PortableDescriptorLease<PortableTypeDescriptor> attrLease = tableDefsInfo.AcquireTypeAttrLease())
        {
            Assert.False(runtime.CanUnloadNow());
            Assert.Equal("TableDefs", attrLease.Descriptor.Name);
        }
        Assert.True(runtime.CanUnloadNow());

        // T-INT-43: Named arguments, COM reversed positional arguments, ByRef slot capture, PropertyPut (-3), and error HRESULTs.
        PortableObjectHandle engine = runtime.ActivateDbEngine(caller, PortableDaoTypeCatalog.CalcDbOwnProgId).Value;

        // F5.1: OpenDatabase defaults ReadOnly to False (matching ACE) -> refused with NotImplemented.BrowserWritableOpen,
        // and non-empty Connect is refused with NotModelled.BrowserOpenConnectOption.
        using (OwnedVariant navPathOnly = OwnedVariant.FromText("work/nav.accdb"))
        using (PortableDispatchInvokeResult omittedRo = runtime.InvokeDispatchByName(
            engine,
            caller,
            "OpenDatabase",
            PortableInvokeKind.Method,
            PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(navPathOnly)])))
        {
            Assert.False(omittedRo.Succeeded);
            Assert.Equal(PortableHResults.E_NOTIMPL, omittedRo.HResult);
            Assert.Equal("NotImplemented.BrowserWritableOpen", omittedRo.Failure!.Code);
        }

        using (OwnedVariant navPathArg = OwnedVariant.FromText("work/nav.accdb"))
        using (OwnedVariant exclArg = OwnedVariant.FromBoolean(false))
        using (OwnedVariant roFalse = OwnedVariant.FromBoolean(false))
        using (PortableDispatchInvokeResult explicitWritable = runtime.InvokeDispatchByName(
            engine,
            caller,
            "OpenDatabase",
            PortableInvokeKind.Method,
            PortableDispParams.FromLogicalOrder([
                PortableDispatchArgument.FromValue(navPathArg),
                PortableDispatchArgument.FromValue(exclArg),
                PortableDispatchArgument.FromValue(roFalse),
            ])))
        {
            Assert.False(explicitWritable.Succeeded);
            Assert.Equal(PortableHResults.E_NOTIMPL, explicitWritable.HResult);
            Assert.Equal("NotImplemented.BrowserWritableOpen", explicitWritable.Failure!.Code);
        }

        using (OwnedVariant navPathArg2 = OwnedVariant.FromText("work/nav.accdb"))
        using (OwnedVariant roTrueConnect = OwnedVariant.FromBoolean(true))
        using (OwnedVariant connectArg = OwnedVariant.FromText(";PWD=secret"))
        using (PortableDispatchInvokeResult connectRefusal = runtime.InvokeDispatchByName(
            engine,
            caller,
            "OpenDatabase",
            PortableInvokeKind.Method,
            PortableDispParams.FromLogicalOrder(
                positional: [PortableDispatchArgument.FromValue(navPathArg2)],
                named: [
                    (2, PortableDispatchArgument.FromValue(roTrueConnect)),
                    (3, PortableDispatchArgument.FromValue(connectArg)),
                ])))
        {
            Assert.False(connectRefusal.Succeeded);
            Assert.Equal(PortableHResults.E_NOTIMPL, connectRefusal.HResult);
            Assert.Equal("NotModelled.BrowserOpenConnectOption", connectRefusal.Failure!.Code);
        }

        // Reversed COM order for OpenDatabase(Name="work/nav.accdb", Options=false, ReadOnly=true).
        using OwnedVariant byRefPathTarget = OwnedVariant.FromText("work/nav.accdb");
        using PortableByRefSlot byRefPath = PortableByRefSlot.FromVariant(byRefPathTarget, caller, TargetDeclarations.Wasm32Ilp32);
        using OwnedVariant exclFalse = OwnedVariant.FromBoolean(false);
        using OwnedVariant roTrue = OwnedVariant.FromBoolean(true);

        // COM reversed order: args[0] = ReadOnly, args[1] = Options, args[2] = Name (ByRef VT_VARIANT).
        PortableDispParams reversedOpen = PortableDispParams.FromComOrder([
            PortableDispatchArgument.FromValue(roTrue),
            PortableDispatchArgument.FromValue(exclFalse),
            PortableDispatchArgument.FromByRef(byRefPath),
        ]);
        PortableObjectHandle db = InvokeAndGetHandle(runtime, engine, caller, "OpenDatabase", PortableInvokeKind.Method, reversedOpen);

        // Cross-domain ByRef slot (0x1204) refused before handler runs!
        DomainParticipantContext foreignDomain = caller with { MemoryDomain = new MemoryDomainId("wasm-mem-foreign") };
        using PortableByRefSlot foreignSlot = PortableByRefSlot.FromPointer(VarType.Bstr, 0x1204, foreignDomain, TargetDeclarations.Wasm32Ilp32);
        using (PortableDispatchInvokeResult badByRef = runtime.InvokeDispatchByName(
            engine,
            caller,
            "OpenDatabase",
            PortableInvokeKind.Method,
            PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromByRef(foreignSlot)])))
        {
            Assert.False(badByRef.Succeeded);
            Assert.Equal("DomainTransfer.MemoryDomainMismatch", badByRef.Failure!.Code);
        }

        // F5.2: OpenRecordset Type coercion edge cases — out-of-short (3001, no OverflowException), explicit VT_EMPTY (3001),
        // non-numeric Type (3421), and non-zero Options / LockEdit refusals.
        using (OwnedVariant tblCForErr = OwnedVariant.FromText("C"))
        using (OwnedVariant hugeType = OwnedVariant.FromInt32(100_000))
        using (PortableDispatchInvokeResult hugeRes = runtime.InvokeDispatchByName(
            db, caller, "OpenRecordset", PortableInvokeKind.Method,
            PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(tblCForErr), PortableDispatchArgument.FromValue(hugeType)])))
        {
            Assert.False(hugeRes.Succeeded);
            Assert.Equal(PortableDaoErrorBridge.DaoHResult(3001), hugeRes.HResult);
        }
        using (OwnedVariant tblCForEmpty = OwnedVariant.FromText("C"))
        using (OwnedVariant emptyType = OwnedVariant.Empty())
        using (PortableDispatchInvokeResult emptyRes = runtime.InvokeDispatchByName(
            db, caller, "OpenRecordset", PortableInvokeKind.Method,
            PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(tblCForEmpty), PortableDispatchArgument.FromValue(emptyType)])))
        {
            Assert.False(emptyRes.Succeeded);
            Assert.Equal(PortableDaoErrorBridge.DaoHResult(3001), emptyRes.HResult);
        }
        using (OwnedVariant tblCForStr = OwnedVariant.FromText("C"))
        using (OwnedVariant strType = OwnedVariant.FromText("not-a-number"))
        using (PortableDispatchInvokeResult strRes = runtime.InvokeDispatchByName(
            db, caller, "OpenRecordset", PortableInvokeKind.Method,
            PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(tblCForStr), PortableDispatchArgument.FromValue(strType)])))
        {
            Assert.False(strRes.Succeeded);
            Assert.Equal(PortableDaoErrorBridge.DaoHResult(3421), strRes.HResult);
        }
        using (OwnedVariant tblCForOpt = OwnedVariant.FromText("C"))
        using (OwnedVariant tblTypeOpt = OwnedVariant.FromInt16(PortableDaoTypeCatalog.DbOpenTable))
        using (OwnedVariant badOpt = OwnedVariant.FromInt32(8))
        using (PortableDispatchInvokeResult optRes = runtime.InvokeDispatchByName(
            db, caller, "OpenRecordset", PortableInvokeKind.Method,
            PortableDispParams.FromLogicalOrder([
                PortableDispatchArgument.FromValue(tblCForOpt),
                PortableDispatchArgument.FromValue(tblTypeOpt),
                PortableDispatchArgument.FromValue(badOpt),
            ])))
        {
            Assert.False(optRes.Succeeded);
            Assert.Equal("NotModelled.BrowserOpenRecordsetOption", optRes.Failure!.Code);
        }
        using (OwnedVariant tblCForLock = OwnedVariant.FromText("C"))
        using (OwnedVariant tblTypeLock = OwnedVariant.FromInt16(PortableDaoTypeCatalog.DbOpenTable))
        using (OwnedVariant okOpt = OwnedVariant.FromInt32(0))
        using (OwnedVariant badLock = OwnedVariant.FromInt32(3))
        using (PortableDispatchInvokeResult lockRes = runtime.InvokeDispatchByName(
            db, caller, "OpenRecordset", PortableInvokeKind.Method,
            PortableDispParams.FromLogicalOrder([
                PortableDispatchArgument.FromValue(tblCForLock),
                PortableDispatchArgument.FromValue(tblTypeLock),
                PortableDispatchArgument.FromValue(okOpt),
                PortableDispatchArgument.FromValue(badLock),
            ])))
        {
            Assert.False(lockRes.Succeeded);
            Assert.Equal("NotModelled.BrowserOpenRecordsetOption", lockRes.Failure!.Code);
        }

        // OpenRecordset with named parameter Type=dbOpenTable and positional Name="C".
        using OwnedVariant tblC = OwnedVariant.FromText("C");
        using OwnedVariant typeTable = OwnedVariant.FromInt16(PortableDaoTypeCatalog.DbOpenTable);
        PortableObjectHandle rs = InvokeAndGetHandle(
            runtime,
            db,
            caller,
            "OpenRecordset",
            PortableInvokeKind.Method,
            PortableDispParams.FromLogicalOrder(
                positional: [PortableDispatchArgument.FromValue(tblC)],
                named: [(1, PortableDispatchArgument.FromValue(typeTable))]));

        // PropertyPut without DISPID_PROPERTYPUT (-3) fails DISP_E_PARAMNOTFOUND.
        using OwnedVariant pkName = OwnedVariant.FromText("PK_C");
        using (PortableDispatchInvokeResult missingPutId = runtime.InvokeDispatchByName(
            rs,
            caller,
            "Index",
            PortableInvokeKind.PropertyPut,
            PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(pkName)])))
        {
            Assert.False(missingPutId.Succeeded);
            Assert.Equal(PortableHResults.DISP_E_PARAMNOTFOUND, missingPutId.HResult);
        }

        // PropertyPut WITH DISPID_PROPERTYPUT (-3) sets Index="PK_C".
        using (PortableDispatchInvokeResult setIdx = runtime.InvokeDispatchByName(
            rs,
            caller,
            "Index",
            PortableInvokeKind.PropertyPut,
            PortableDispParams.FromComOrder([PortableDispatchArgument.FromValue(pkName)], [PortableHResults.DISPID_PROPERTYPUT])))
        {
            Assert.True(setIdx.Succeeded, setIdx.Failure?.Message);
        }

        // Unknown member returns DISP_E_UNKNOWNNAME; bad param count returns DISP_E_BADPARAMCOUNT.
        using (PortableDispatchInvokeResult unknown = runtime.InvokeDispatchByName(rs, caller, "NoSuchMember", PortableInvokeKind.Method))
        {
            Assert.False(unknown.Succeeded);
            Assert.Equal(PortableHResults.DISP_E_UNKNOWNNAME, unknown.HResult);
        }
        using (PortableDispatchInvokeResult badCount = runtime.InvokeDispatchByName(rs, caller, "MoveNext", PortableInvokeKind.Method, PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(typeTable)])))
        {
            Assert.False(badCount.Succeeded);
            Assert.Equal(PortableHResults.DISP_E_BADPARAMCOUNT, badCount.HResult);
        }

        Assert.True(runtime.ReleaseHandle(rs, caller).Succeeded);
        Assert.True(runtime.ReleaseHandle(db, caller).Succeeded);
        Assert.True(runtime.ReleaseHandle(engine, caller).Succeeded);
    }

    // -------------------------------------------------------------------------
    // 4. WASM-DIRECT real ACCDB & Jet 4 MDB parity (T-PLAT-04, T-INT-59)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(RichAccdb, "12.0", "work/rich.accdb", false)]
    [InlineData(RichAccdb, "12.0", "work/rich-prestaged.accdb", true)]
    [InlineData(RichMdb, "4.0", "work/rich.mdb", false)]
    public void T_PLAT_04_WasmDirect_RichAccdbAndMdb_LazyOpen_And_ByteExactValueParityAgainstNative(
        string fixtureSha,
        string expectedVersion,
        string dbPath,
        bool prestaged)
    {
        byte[] bytes = NativeFixtures.Read(fixtureSha);
        int totalPages = bytes.Length / PageSize;

        BrowserMemoryBudget budget = new(new BrowserMemoryLimits { MaxLinearBytes = 8 * 1024 * 1024, MaxHostBytes = 1024 * 1024, PageSize = PageSize });
        using PreparedFixtureSession fixture = CreateDirectFixtureSession(bytes, canonicalKey: $"opfs:1/{dbPath}", requestedPath: dbPath, prestaged: prestaged, memoryBudget: budget);
        PrestagedBrowserRouteProvider provider = new();
        provider.RegisterPrepared(dbPath, fixture.CacheSession);

        ActiveDeploymentBinding binding = CreateBrowserBinding(prestagedOnly: prestaged);
        using BrowserPortableCallerRuntime runtime = BrowserPortableCallerRuntime.TryCreateForBrowser(binding, provider).Value!;
        DomainParticipantContext caller = runtime.RuntimeDomain;

        PortableObjectHandle engine = runtime.ActivateDbEngine(caller).Value;
        PortableObjectHandle dbHandle = OpenReadOnlyDatabase(runtime, engine, caller, dbPath);

        // T-PLAT-04: Cold open reads only header + MSysObjects pages, NOT the full database image upfront!
        Assert.True(fixture.Backend.ReadCalls > 0);
        Assert.True(fixture.Backend.ReadCalls < totalPages, $"Expected lazy page reads (< {totalPages}), got {fixture.Backend.ReadCalls}.");

        using (PortableDispatchInvokeResult verRes = runtime.InvokeDispatchByName(dbHandle, caller, "Version", PortableInvokeKind.PropertyGet))
        {
            Assert.True(verRes.Succeeded);
            Assert.Equal(expectedVersion, ReadBstr(verRes.ReturnValue));
        }

        // F6: Database.Transactions is true (matching ACE on Jet 4 / ACCDB), and Database.CollatingOrder returns db sort order.
        using (PortableDispatchInvokeResult txRes = runtime.InvokeDispatchByName(dbHandle, caller, "Transactions", PortableInvokeKind.PropertyGet))
        {
            Assert.True(txRes.Succeeded);
            Assert.True(ReadBool(txRes.ReturnValue));
        }
        int dbCollatingOrder;
        using (PortableDispatchInvokeResult dbCollRes = runtime.InvokeDispatchByName(dbHandle, caller, "CollatingOrder", PortableInvokeKind.PropertyGet))
        {
            Assert.True(dbCollRes.Succeeded);
            dbCollatingOrder = ReadInt(dbCollRes.ReturnValue);
            Assert.True(dbCollatingOrder > 0);
        }

        // Compare every row and column of table "Typed" against native CalcDb.Isam TableCursor!
        (PageCache nativeCache, ulong nativePages, CatalogSnapshot nativeCatalog) = OpenNative(bytes);
        CatalogEntry nativeTypedEntry = nativeCatalog.LocalTables(D).Single(e => string.Equals(e.Name, "Typed", StringComparison.OrdinalIgnoreCase));
        TableDefinition nativeDef = DecodeNativeTable(nativeCache, nativeCatalog, "Typed");
        using TableCursor nativeCursor = TableCursor.Open(nativeCache, D, nativeDef, nativePages, 1, out _)!;

        // Verify TableDef metadata parity (RecordCount & masked Attributes, F6).
        PortableObjectHandle tableDefsHandle = InvokeAndGetHandle(runtime, dbHandle, caller, "TableDefs", PortableInvokeKind.PropertyGet);
        using OwnedVariant tblNameVar = OwnedVariant.FromText("Typed");
        PortableObjectHandle tdHandle = InvokeAndGetHandle(
            runtime,
            tableDefsHandle,
            caller,
            "Item",
            PortableInvokeKind.PropertyGet,
            PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(tblNameVar)]));

        using (PortableDispatchInvokeResult rcRes = runtime.InvokeDispatchByName(tdHandle, caller, "RecordCount", PortableInvokeKind.PropertyGet))
        {
            Assert.True(rcRes.Succeeded);
            Assert.Equal((int)nativeDef.RowCount, ReadInt(rcRes.ReturnValue));
        }
        using (PortableDispatchInvokeResult attrRes = runtime.InvokeDispatchByName(tdHandle, caller, "Attributes", PortableInvokeKind.PropertyGet))
        {
            Assert.True(attrRes.Succeeded);
            int expectedTdAttrs = nativeTypedEntry.Flags & ~(0x00040000 | 0x00000008);
            Assert.Equal(expectedTdAttrs, ReadInt(attrRes.ReturnValue));
        }

        PortableObjectHandle rsHandle = InvokeAndGetHandle(
            runtime,
            tdHandle,
            caller,
            "OpenRecordset",
            PortableInvokeKind.Method);
        PortableObjectHandle fieldsHandle = InvokeAndGetHandle(runtime, rsHandle, caller, "Fields", PortableInvokeKind.PropertyGet);

        int fieldCount;
        using (PortableDispatchInvokeResult cntRes = runtime.InvokeDispatchByName(fieldsHandle, caller, "Count", PortableInvokeKind.PropertyGet))
        {
            Assert.True(cntRes.Succeeded);
            fieldCount = ReadInt(cntRes.ReturnValue);
        }
        Assert.Equal(nativeDef.Columns.Count, fieldCount);

        // Retain every Field handle once before the row loop (T-INT-59) and verify full Field metadata parity (F1, F5.3, F5.4).
        bool sawAutoNumberColumn = false;
        PortableObjectHandle[] fieldHandles = new PortableObjectHandle[fieldCount];
        for (int c = 0; c < fieldCount; c++)
        {
            ColumnDescriptor col = nativeDef.Columns[c];
            using OwnedVariant idxVar = OwnedVariant.FromInt32(c);
            fieldHandles[c] = InvokeAndGetHandle(
                runtime,
                fieldsHandle,
                caller,
                "Item",
                PortableInvokeKind.PropertyGet,
                PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(idxVar)]));

            using PortableDispatchInvokeResult nameRes = runtime.InvokeDispatchByName(fieldHandles[c], caller, "Name", PortableInvokeKind.PropertyGet);
            Assert.Equal(col.Name, ReadBstr(nameRes.ReturnValue));

            using PortableDispatchInvokeResult typeRes = runtime.InvokeDispatchByName(fieldHandles[c], caller, "Type", PortableInvokeKind.PropertyGet);
            Assert.Equal(ColumnFacts.DaoType(col), ReadInt(typeRes.ReturnValue));

            using PortableDispatchInvokeResult sizeRes = runtime.InvokeDispatchByName(fieldHandles[c], caller, "Size", PortableInvokeKind.PropertyGet);
            Assert.True(sizeRes.Succeeded, $"Field.Size failed on {col.Name} (0x{col.TypeCode:X2}): {sizeRes.Failure?.Message}");
            Assert.Equal(PortableNativeValueCodec.ComputeFieldSize(col), ReadInt(sizeRes.ReturnValue));

            using PortableDispatchInvokeResult attrsRes = runtime.InvokeDispatchByName(fieldHandles[c], caller, "Attributes", PortableInvokeKind.PropertyGet);
            Assert.True(attrsRes.Succeeded);
            Assert.Equal(PortableNativeValueCodec.ComputeReadOnlyFieldAttributes(col), ReadInt(attrsRes.ReturnValue));

            using PortableDispatchInvokeResult collRes = runtime.InvokeDispatchByName(fieldHandles[c], caller, "CollatingOrder", PortableInvokeKind.PropertyGet);
            Assert.True(collRes.Succeeded);
            Assert.Equal(PortableNativeValueCodec.ComputeFieldCollatingOrder(col), ReadInt(collRes.ReturnValue));

            using PortableDispatchInvokeResult ordRes = runtime.InvokeDispatchByName(fieldHandles[c], caller, "OrdinalPosition", PortableInvokeKind.PropertyGet);
            Assert.True(ordRes.Succeeded);
            Assert.Equal(col.Ordinal, ReadInt(ordRes.ReturnValue));

            using PortableDispatchInvokeResult collIdxRes = runtime.InvokeDispatchByName(fieldHandles[c], caller, "CollectionIndex", PortableInvokeKind.PropertyGet);
            Assert.True(collIdxRes.Succeeded);
            Assert.Equal(c, ReadInt(collIdxRes.ReturnValue));

            using PortableDispatchInvokeResult reqRes = runtime.InvokeDispatchByName(fieldHandles[c], caller, "Required", PortableInvokeKind.PropertyGet);
            Assert.True(reqRes.Succeeded);
            Assert.Equal(VarType.Bool, reqRes.ReturnValue!.Type);

            using PortableDispatchInvokeResult azlRes = runtime.InvokeDispatchByName(fieldHandles[c], caller, "AllowZeroLength", PortableInvokeKind.PropertyGet);
            Assert.True(azlRes.Succeeded);
            Assert.Equal(VarType.Bool, azlRes.ReturnValue!.Type);

            // F1 regression check: AutoNumber bit (0x04) must NEVER be decoded as AllowZeroLength=true!
            if ((col.Flags & 0x04) != 0)
            {
                sawAutoNumberColumn = true;
                Assert.False(ReadBool(azlRes.ReturnValue), $"AutoNumber column {col.Name} must report AllowZeroLength=false.");
                Assert.True((ReadInt(attrsRes.ReturnValue) & 16) != 0, $"AutoNumber column {col.Name} must set dbAutoIncrField (16).");
            }
        }
        Assert.True(sawAutoNumberColumn, "Expected an AutoNumber column in Typed table for F1 regression check.");

        int rowsCompared = 0;
        while (!nativeCursor.Eof)
        {
            using (PortableDispatchInvokeResult eofRes = runtime.InvokeDispatchByName(rsHandle, caller, "EOF", PortableInvokeKind.PropertyGet))
            {
                Assert.False(ReadBool(eofRes.ReturnValue));
            }

            for (int c = 0; c < fieldCount; c++)
            {
                FieldResult nativeField = nativeCursor.Read(nativeDef.Columns[c]);
                Assert.True(nativeField.Succeeded, nativeField.Detail);

                using PortableDispatchInvokeResult valRes = runtime.InvokeDispatchByName(fieldHandles[c], caller, "Value", PortableInvokeKind.PropertyGet);
                Assert.True(valRes.Succeeded, $"Row {rowsCompared} col {nativeDef.Columns[c].Name}: {valRes.Failure?.Message}");
                AssertVariantMatchesNative(valRes.ReturnValue!, nativeField.Value, $"Row {rowsCompared} col {nativeDef.Columns[c].Name}");
            }

            rowsCompared++;
            nativeCursor.MoveNext();
            using PortableDispatchInvokeResult nextRes = runtime.InvokeDispatchByName(rsHandle, caller, "MoveNext", PortableInvokeKind.Method);
            Assert.True(nextRes.Succeeded);
        }

        Assert.True(rowsCompared > 0);
        using (PortableDispatchInvokeResult finalEof = runtime.InvokeDispatchByName(rsHandle, caller, "EOF", PortableInvokeKind.PropertyGet))
        {
            Assert.True(ReadBool(finalEof.ReturnValue));
        }

        // Deterministic close releases budget reservations and invalidates retained Field handles (3420).
        using (PortableDispatchInvokeResult closeDb = runtime.InvokeDispatchByName(dbHandle, caller, "Close", PortableInvokeKind.Method))
        {
            Assert.True(closeDb.Succeeded);
        }
        BrowserMemorySnapshot finalSnap = budget.Snapshot();
        Assert.Equal(0, finalSnap.QueryStateBytes);
        Assert.Equal(0, finalSnap.OwnedValuesBytes);

        for (int c = 0; c < fieldHandles.Length; c++)
        {
            Assert.True(runtime.ReleaseHandle(fieldHandles[c], caller).Succeeded);
        }
        Assert.True(runtime.ReleaseHandle(fieldsHandle, caller).Succeeded);
        Assert.True(runtime.ReleaseHandle(rsHandle, caller).Succeeded);
        Assert.True(runtime.ReleaseHandle(tdHandle, caller).Succeeded);
        Assert.True(runtime.ReleaseHandle(tableDefsHandle, caller).Succeeded);
        Assert.True(runtime.ReleaseHandle(dbHandle, caller).Succeeded);
        Assert.True(runtime.ReleaseHandle(engine, caller).Succeeded);
        Assert.Equal(0, runtime.Handles.LiveHandleCount);
    }

    [Fact]
    public void T_INT_59_RetainedField_SurvivesMoveNext_ReturnedBstrSurvivesAdvanceAndClose_PostCloseFails3420()
    {
        byte[] bytes = NativeFixtures.Read(T1Accdb);
        using PreparedFixtureSession fixture = CreateDirectFixtureSession(bytes);
        PrestagedBrowserRouteProvider provider = new();
        provider.RegisterPrepared("work/t1.accdb", fixture.CacheSession);

        ActiveDeploymentBinding binding = CreateBrowserBinding();
        using BrowserPortableCallerRuntime runtime = BrowserPortableCallerRuntime.TryCreateForBrowser(binding, provider).Value!;
        DomainParticipantContext caller = runtime.RuntimeDomain;

        PortableObjectHandle engine = runtime.ActivateDbEngine(caller).Value;
        PortableObjectHandle db = OpenReadOnlyDatabase(runtime, engine, caller, "work/t1.accdb");
        using OwnedVariant tblVar = OwnedVariant.FromText("T1");
        PortableObjectHandle rs = InvokeAndGetHandle(runtime, db, caller, "OpenRecordset", PortableInvokeKind.Method, PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(tblVar)]));
        PortableObjectHandle fields = InvokeAndGetHandle(runtime, rs, caller, "Fields", PortableInvokeKind.PropertyGet);
        using OwnedVariant colName = OwnedVariant.FromText("S");
        PortableObjectHandle retainedField = InvokeAndGetHandle(runtime, fields, caller, "Item", PortableInvokeKind.PropertyGet, PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(colName)]));

        // Requesting Fields("S") again returns the exact same cached retained Field handle identity.
        PortableObjectHandle sameField = InvokeAndGetHandle(runtime, fields, caller, "Item", PortableInvokeKind.PropertyGet, PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(colName)]));
        Assert.Equal(retainedField.Address, sameField.Address);
        Assert.True(runtime.ReleaseHandle(sameField, caller).Succeeded);

        // Read first row's BSTR value and keep it alive across MoveNext and Close!
        using PortableDispatchInvokeResult row1Res = runtime.InvokeDispatchByName(retainedField, caller, "Value", PortableInvokeKind.PropertyGet);
        Assert.True(row1Res.Succeeded);
        string row1TextBefore = ReadBstr(row1Res.ReturnValue);
        Assert.False(string.IsNullOrEmpty(row1TextBefore));

        using (PortableDispatchInvokeResult mv = runtime.InvokeDispatchByName(rs, caller, "MoveNext", PortableInvokeKind.Method))
        {
            Assert.True(mv.Succeeded);
        }

        using (PortableDispatchInvokeResult row2Res = runtime.InvokeDispatchByName(retainedField, caller, "Value", PortableInvokeKind.PropertyGet))
        {
            Assert.True(row2Res.Succeeded);
            string row2Text = ReadBstr(row2Res.ReturnValue);
            Assert.NotEqual(row1TextBefore, row2Text);
        }

        // Advance past end -> EOF -> Field.Value fails DAO 3021 (No current record.).
        while (true)
        {
            using PortableDispatchInvokeResult eofCheck = runtime.InvokeDispatchByName(rs, caller, "EOF", PortableInvokeKind.PropertyGet);
            if (ReadBool(eofCheck.ReturnValue))
            {
                break;
            }
            using PortableDispatchInvokeResult step = runtime.InvokeDispatchByName(rs, caller, "MoveNext", PortableInvokeKind.Method);
            Assert.True(step.Succeeded);
        }
        using (PortableDispatchInvokeResult eofVal = runtime.InvokeDispatchByName(retainedField, caller, "Value", PortableInvokeKind.PropertyGet))
        {
            Assert.False(eofVal.Succeeded);
            Assert.Equal(PortableDaoErrorBridge.DaoHResult(3021), eofVal.HResult);
        }

        // Close Recordset -> retained Field.Value fails DAO 3420, while previously returned row1 BSTR is untouched!
        using (PortableDispatchInvokeResult closeRs = runtime.InvokeDispatchByName(rs, caller, "Close", PortableInvokeKind.Method))
        {
            Assert.True(closeRs.Succeeded);
        }
        Assert.Equal(row1TextBefore, ReadBstr(row1Res.ReturnValue));

        using (PortableDispatchInvokeResult closedVal = runtime.InvokeDispatchByName(retainedField, caller, "Value", PortableInvokeKind.PropertyGet))
        {
            Assert.False(closedVal.Succeeded);
            Assert.Equal(PortableDaoErrorBridge.DaoHResult(3420), closedVal.HResult);
        }

        // F5.4: Closed TableType Field.FieldSize fails DAO 3420; closed Dynaset Field.FieldSize fails DAO 3267!
        using (PortableDispatchInvokeResult closedTableFs = runtime.InvokeDispatchByName(retainedField, caller, "FieldSize", PortableInvokeKind.PropertyGet))
        {
            Assert.False(closedTableFs.Succeeded);
            Assert.Equal(PortableDaoErrorBridge.DaoHResult(3420), closedTableFs.HResult);
        }

        using OwnedVariant dynType = OwnedVariant.FromInt16(PortableDaoTypeCatalog.DbOpenDynaset);
        PortableObjectHandle dynRs = InvokeAndGetHandle(
            runtime, db, caller, "OpenRecordset", PortableInvokeKind.Method,
            PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(tblVar), PortableDispatchArgument.FromValue(dynType)]));
        PortableObjectHandle dynFields = InvokeAndGetHandle(runtime, dynRs, caller, "Fields", PortableInvokeKind.PropertyGet);
        PortableObjectHandle dynField = InvokeAndGetHandle(runtime, dynFields, caller, "Item", PortableInvokeKind.PropertyGet, PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(colName)]));
        using (PortableDispatchInvokeResult closeDyn = runtime.InvokeDispatchByName(dynRs, caller, "Close", PortableInvokeKind.Method))
        {
            Assert.True(closeDyn.Succeeded);
        }
        using (PortableDispatchInvokeResult closedDynFs = runtime.InvokeDispatchByName(dynField, caller, "FieldSize", PortableInvokeKind.PropertyGet))
        {
            Assert.False(closedDynFs.Succeeded);
            Assert.Equal(PortableDaoErrorBridge.DaoHResult(3267), closedDynFs.HResult);
        }

        Assert.True(runtime.ReleaseHandle(dynField, caller).Succeeded);
        Assert.True(runtime.ReleaseHandle(dynFields, caller).Succeeded);
        Assert.True(runtime.ReleaseHandle(dynRs, caller).Succeeded);
        Assert.True(runtime.ReleaseHandle(retainedField, caller).Succeeded);
        Assert.True(runtime.ReleaseHandle(fields, caller).Succeeded);
        Assert.True(runtime.ReleaseHandle(rs, caller).Succeeded);
        Assert.True(runtime.ReleaseHandle(db, caller).Succeeded);
        Assert.True(runtime.ReleaseHandle(engine, caller).Succeeded);
    }

    [Fact]
    public void WasmDirect_Seek_Indexes_Bookmarks_PopulationCursors_Clone_And_LvalFieldSize_Parity()
    {
        // Part A: NavAccdb — Indexes metadata + composite Seek + Seek error codes (3019, 3800, 3250, 3251, 3421).
        byte[] navBytes = NativeFixtures.Read(NavAccdb);
        (PageCache nNavCache, ulong nNavPages, CatalogSnapshot nNavCat) = OpenNative(navBytes);
        TableDefinition nNavDef = DecodeNativeTable(nNavCache, nNavCat, "C");
        using TableCursor nNav = TableCursor.Open(nNavCache, D, nNavDef, nNavPages, 1, out _)!;
        Assert.Equal(IndexRefusal.None, nNav.SetIndex("PK_C"));

        using PreparedFixtureSession navFixture = CreateDirectFixtureSession(navBytes, canonicalKey: "opfs:1/nav.accdb", requestedPath: "work/nav.accdb");
        using PreparedFixtureSession bigFixture = CreateDirectFixtureSession(NativeFixtures.Read(BigAccdb), canonicalKey: "opfs:1/big.accdb", requestedPath: "work/big.accdb");
        using PreparedFixtureSession lvalAccdbFixture = CreateDirectFixtureSession(NativeFixtures.Read(LvalAccdb), canonicalKey: "opfs:1/lval.accdb", requestedPath: "work/lval.accdb");
        using PreparedFixtureSession lvalMdbFixture = CreateDirectFixtureSession(NativeFixtures.Read(LvalMdb), canonicalKey: "opfs:1/lval.mdb", requestedPath: "work/lval.mdb");

        PrestagedBrowserRouteProvider provider = new();
        provider.RegisterPrepared("work/nav.accdb", navFixture.CacheSession);
        provider.RegisterPrepared("work/big.accdb", bigFixture.CacheSession);
        provider.RegisterPrepared("work/lval.accdb", lvalAccdbFixture.CacheSession);
        provider.RegisterPrepared("work/lval.mdb", lvalMdbFixture.CacheSession);

        using BrowserPortableCallerRuntime runtime = BrowserPortableCallerRuntime.TryCreateForBrowser(CreateBrowserBinding(), provider).Value!;
        DomainParticipantContext caller = runtime.RuntimeDomain;
        PortableObjectHandle engine = runtime.ActivateDbEngine(caller).Value;

        // Open nav.accdb and verify Indexes + Seek + system-table guards (F5.4, F5.6, F6).
        PortableObjectHandle navDb = OpenReadOnlyDatabase(runtime, engine, caller, "work/nav.accdb");
        using OwnedVariant cName = OwnedVariant.FromText("C");
        PortableObjectHandle navRs = InvokeAndGetHandle(runtime, navDb, caller, "OpenRecordset", PortableInvokeKind.Method, PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(cName)]));

        // F6: System table MSysObjects guards (Fields.Count == 0, Indexes -> 3110, OpenRecordset -> 3112).
        PortableObjectHandle navTds = InvokeAndGetHandle(runtime, navDb, caller, "TableDefs", PortableInvokeKind.PropertyGet);
        using OwnedVariant msysName = OwnedVariant.FromText("MSysObjects");
        PortableObjectHandle msysTd = InvokeAndGetHandle(runtime, navTds, caller, "Item", PortableInvokeKind.PropertyGet, PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(msysName)]));
        PortableObjectHandle msysFields = InvokeAndGetHandle(runtime, msysTd, caller, "Fields", PortableInvokeKind.PropertyGet);
        using (PortableDispatchInvokeResult msysFieldCount = runtime.InvokeDispatchByName(msysFields, caller, "Count", PortableInvokeKind.PropertyGet))
        {
            Assert.True(msysFieldCount.Succeeded);
            Assert.Equal(0, ReadInt(msysFieldCount.ReturnValue));
        }
        using (PortableDispatchInvokeResult msysIdxsErr = runtime.InvokeDispatchByName(msysTd, caller, "Indexes", PortableInvokeKind.PropertyGet))
        {
            Assert.False(msysIdxsErr.Succeeded);
            Assert.Equal(PortableDaoErrorBridge.DaoHResult(3110), msysIdxsErr.HResult);
        }
        using (PortableDispatchInvokeResult msysOpenErr = runtime.InvokeDispatchByName(navDb, caller, "OpenRecordset", PortableInvokeKind.Method, PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(msysName)])))
        {
            Assert.False(msysOpenErr.Succeeded);
            Assert.Equal(PortableDaoErrorBridge.DaoHResult(3112), msysOpenErr.HResult);
        }
        Assert.True(runtime.ReleaseHandle(msysFields, caller).Succeeded);
        Assert.True(runtime.ReleaseHandle(msysTd, caller).Succeeded);
        Assert.True(runtime.ReleaseHandle(navTds, caller).Succeeded);

        // F5.6: Invalid Seek operator checked BEFORE NoCurrentIndex (3001 before 3019)!
        using OwnedVariant badOp = OwnedVariant.FromText("~");
        using OwnedVariant eqOp = OwnedVariant.FromText("=");
        using OwnedVariant k1 = OwnedVariant.FromInt32(2);
        using OwnedVariant k2 = OwnedVariant.FromInt32(20);
        using (PortableDispatchInvokeResult badOpSeek = runtime.InvokeDispatchByName(
            navRs, caller, "Seek", PortableInvokeKind.Method,
            PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(badOp), PortableDispatchArgument.FromValue(k1)])))
        {
            Assert.False(badOpSeek.Succeeded);
            Assert.Equal(PortableDaoErrorBridge.DaoHResult(3001), badOpSeek.HResult);
        }

        // Seek without current index -> DAO 3019.
        using (PortableDispatchInvokeResult noIdxSeek = runtime.InvokeDispatchByName(
            navRs, caller, "Seek", PortableInvokeKind.Method,
            PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(eqOp), PortableDispatchArgument.FromValue(k1)])))
        {
            Assert.False(noIdxSeek.Succeeded);
            Assert.Equal(PortableDaoErrorBridge.DaoHResult(3019), noIdxSeek.HResult);
        }

        // Unknown index -> DAO 3800.
        using OwnedVariant badIdx = OwnedVariant.FromText("NoSuchIndex");
        using (PortableDispatchInvokeResult badIdxRes = runtime.InvokeDispatchByName(
            navRs, caller, "Index", PortableInvokeKind.PropertyPut,
            PortableDispParams.FromComOrder([PortableDispatchArgument.FromValue(badIdx)], [PortableHResults.DISPID_PROPERTYPUT])))
        {
            Assert.False(badIdxRes.Succeeded);
            Assert.Equal(PortableDaoErrorBridge.DaoHResult(3800), badIdxRes.HResult);
        }

        // Inspect Indexes collection & Primary/Unique flags.
        PortableObjectHandle idxs = InvokeAndGetHandle(runtime, navRs, caller, "Indexes", PortableInvokeKind.PropertyGet);
        using OwnedVariant pkCName = OwnedVariant.FromText("PK_C");
        PortableObjectHandle pkIdx = InvokeAndGetHandle(runtime, idxs, caller, "Item", PortableInvokeKind.PropertyGet, PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(pkCName)]));
        using (PortableDispatchInvokeResult isPrim = runtime.InvokeDispatchByName(pkIdx, caller, "Primary", PortableInvokeKind.PropertyGet))
        {
            Assert.True(ReadBool(isPrim.ReturnValue));
        }
        using (PortableDispatchInvokeResult isUniq = runtime.InvokeDispatchByName(pkIdx, caller, "Unique", PortableInvokeKind.PropertyGet))
        {
            Assert.True(ReadBool(isUniq.ReturnValue));
        }
        PortableObjectHandle pkFields = InvokeAndGetHandle(runtime, pkIdx, caller, "Fields", PortableInvokeKind.PropertyGet);
        using (PortableDispatchInvokeResult pkFieldCount = runtime.InvokeDispatchByName(pkFields, caller, "Count", PortableInvokeKind.PropertyGet))
        {
            Assert.Equal(2, ReadInt(pkFieldCount.ReturnValue));
        }

        // F5.4: Index.Fields(0) is in IndexField mode (Attributes = 0/1, CollectionIndex = 0, Type -> 3219, FieldSize -> 3267).
        using (OwnedVariant idxZero = OwnedVariant.FromInt32(0))
        {
            PortableObjectHandle idxField0 = InvokeAndGetHandle(runtime, pkFields, caller, "Item", PortableInvokeKind.PropertyGet, PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(idxZero)]));
            using (PortableDispatchInvokeResult idxFAttr = runtime.InvokeDispatchByName(idxField0, caller, "Attributes", PortableInvokeKind.PropertyGet))
            {
                Assert.True(idxFAttr.Succeeded);
                int attr = ReadInt(idxFAttr.ReturnValue);
                Assert.True(attr == 0 || attr == 1, $"Expected IndexField Attributes 0 or 1, got {attr}.");
            }
            using (PortableDispatchInvokeResult idxFColl = runtime.InvokeDispatchByName(idxField0, caller, "CollectionIndex", PortableInvokeKind.PropertyGet))
            {
                Assert.Equal(0, ReadInt(idxFColl.ReturnValue));
            }
            using (PortableDispatchInvokeResult idxFType = runtime.InvokeDispatchByName(idxField0, caller, "Type", PortableInvokeKind.PropertyGet))
            {
                Assert.False(idxFType.Succeeded);
                Assert.Equal(PortableDaoErrorBridge.DaoHResult(3219), idxFType.HResult);
            }
            using (PortableDispatchInvokeResult idxFFs = runtime.InvokeDispatchByName(idxField0, caller, "FieldSize", PortableInvokeKind.PropertyGet))
            {
                Assert.False(idxFFs.Succeeded);
                Assert.Equal(PortableDaoErrorBridge.DaoHResult(3267), idxFFs.HResult);
            }
            Assert.True(runtime.ReleaseHandle(idxField0, caller).Succeeded);
        }

        // Set Index = "PK_C" and Seek("=" 2, 20) — compare with native TableCursor.Seek!
        using (PortableDispatchInvokeResult setPk = runtime.InvokeDispatchByName(
            navRs, caller, "Index", PortableInvokeKind.PropertyPut,
            PortableDispParams.FromComOrder([PortableDispatchArgument.FromValue(pkCName)], [PortableHResults.DISPID_PROPERTYPUT])))
        {
            Assert.True(setPk.Succeeded);
        }

        Assert.Equal(IndexRefusal.None, nNav.Seek(SeekOperator.Equal, [new SeekKey(new KeyValue(KeyValueKind.Integer, 2)), new SeekKey(new KeyValue(KeyValueKind.Integer, 20))], out bool nativeFound));
        using (PortableDispatchInvokeResult seekRes = runtime.InvokeDispatchByName(
            navRs, caller, "Seek", PortableInvokeKind.Method,
            PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(eqOp), PortableDispatchArgument.FromValue(k1), PortableDispatchArgument.FromValue(k2)])))
        {
            Assert.True(seekRes.Succeeded);
        }
        using (PortableDispatchInvokeResult nmRes = runtime.InvokeDispatchByName(navRs, caller, "NoMatch", PortableInvokeKind.PropertyGet))
        {
            Assert.Equal(!nativeFound, ReadBool(nmRes.ReturnValue));
        }

        // F5.6: Explicit VT_EMPTY key is treated as Null (not terminator), producing NoMatch=true without 3001!
        using (OwnedVariant emptyKey = OwnedVariant.Empty())
        using (PortableDispatchInvokeResult emptySeek = runtime.InvokeDispatchByName(
            navRs, caller, "Seek", PortableInvokeKind.Method,
            PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(eqOp), PortableDispatchArgument.FromValue(emptyKey)])))
        {
            Assert.True(emptySeek.Succeeded, emptySeek.Failure?.Message);
        }
        using (PortableDispatchInvokeResult nmEmpty = runtime.InvokeDispatchByName(navRs, caller, "NoMatch", PortableInvokeKind.PropertyGet))
        {
            Assert.True(ReadBool(nmEmpty.ReturnValue));
        }

        // F5.6: Non-numeric key coercion runs on 0..Min(given,cols)-1 BEFORE excess-key 3250!
        using (OwnedVariant badKey = OwnedVariant.FromText("not-an-int"))
        using (OwnedVariant k3ForOrder = OwnedVariant.FromInt32(99))
        using (PortableDispatchInvokeResult coerceBeforeTooMany = runtime.InvokeDispatchByName(
            navRs, caller, "Seek", PortableInvokeKind.Method,
            PortableDispParams.FromLogicalOrder([
                PortableDispatchArgument.FromValue(eqOp),
                PortableDispatchArgument.FromValue(badKey),
                PortableDispatchArgument.FromValue(k2),
                PortableDispatchArgument.FromValue(k3ForOrder),
            ])))
        {
            Assert.False(coerceBeforeTooMany.Succeeded);
            Assert.Equal(PortableDaoErrorBridge.DaoHResult(3421), coerceBeforeTooMany.HResult);
        }

        // Too many keys (3 valid keys for 2-column index) -> DAO 3250.
        using OwnedVariant k3 = OwnedVariant.FromInt32(99);
        using (PortableDispatchInvokeResult tooMany = runtime.InvokeDispatchByName(
            navRs, caller, "Seek", PortableInvokeKind.Method,
            PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(eqOp), PortableDispatchArgument.FromValue(k1), PortableDispatchArgument.FromValue(k2), PortableDispatchArgument.FromValue(k3)])))
        {
            Assert.False(tooMany.Succeeded);
            Assert.Equal(PortableDaoErrorBridge.DaoHResult(3250), tooMany.HResult);
        }

        // F5.7: ForwardOnly EOF reports RecordCount == -1 on small table C.
        using (OwnedVariant fwdTypeSmall = OwnedVariant.FromInt16(PortableDaoTypeCatalog.DbOpenForwardOnly))
        {
            PortableObjectHandle smallFwd = InvokeAndGetHandle(
                runtime, navDb, caller, "OpenRecordset", PortableInvokeKind.Method,
                PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(cName), PortableDispatchArgument.FromValue(fwdTypeSmall)]));
            while (true)
            {
                using PortableDispatchInvokeResult eofCheck = runtime.InvokeDispatchByName(smallFwd, caller, "EOF", PortableInvokeKind.PropertyGet);
                if (ReadBool(eofCheck.ReturnValue))
                {
                    break;
                }
                using PortableDispatchInvokeResult step = runtime.InvokeDispatchByName(smallFwd, caller, "MoveNext", PortableInvokeKind.Method);
                Assert.True(step.Succeeded);
            }
            using (PortableDispatchInvokeResult fwdEofRc = runtime.InvokeDispatchByName(smallFwd, caller, "RecordCount", PortableInvokeKind.PropertyGet))
            {
                Assert.True(fwdEofRc.Succeeded);
                Assert.Equal(-1, ReadInt(fwdEofRc.ReturnValue));
            }
            Assert.True(runtime.ReleaseHandle(smallFwd, caller).Succeeded);
        }

        // Part B: BigAccdb — Dynaset AbsolutePosition, Bookmark, Collect, Clone, Update (3020), Move StartBookmark, ForwardOnly (3219).
        PortableObjectHandle bigDb = OpenReadOnlyDatabase(runtime, engine, caller, "work/big.accdb");
        using OwnedVariant bigTbl = OwnedVariant.FromText("Big");
        using OwnedVariant dynType = OwnedVariant.FromInt16(PortableDaoTypeCatalog.DbOpenDynaset);
        PortableObjectHandle dynRs = InvokeAndGetHandle(
            runtime, bigDb, caller, "OpenRecordset", PortableInvokeKind.Method,
            PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(bigTbl), PortableDispatchArgument.FromValue(dynType)]));

        // Seek on Dynaset -> DAO 3251.
        using (PortableDispatchInvokeResult dynSeek = runtime.InvokeDispatchByName(
            dynRs, caller, "Seek", PortableInvokeKind.Method,
            PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(eqOp), PortableDispatchArgument.FromValue(k1)])))
        {
            Assert.False(dynSeek.Succeeded);
            Assert.Equal(PortableDaoErrorBridge.DaoHResult(3251), dynSeek.HResult);
        }

        // MoveLast populates 2048 rows; bookmark + AbsolutePosition + Clone + Collect match.
        using (PortableDispatchInvokeResult ml = runtime.InvokeDispatchByName(dynRs, caller, "MoveLast", PortableInvokeKind.Method))
        {
            Assert.True(ml.Succeeded);
        }
        using (PortableDispatchInvokeResult absPos = runtime.InvokeDispatchByName(dynRs, caller, "AbsolutePosition", PortableInvokeKind.PropertyGet))
        {
            Assert.Equal(2047, ReadInt(absPos.ReturnValue));
        }

        byte[] lastBookmark;
        using (PortableDispatchInvokeResult bmGet = runtime.InvokeDispatchByName(dynRs, caller, "Bookmark", PortableInvokeKind.PropertyGet))
        {
            Assert.True(bmGet.Succeeded);
            Assert.True(PortableNativeValueCodec.TryReadByteArray(bmGet.ReturnValue!, out lastBookmark));
        }
        int lastId;
        using OwnedVariant idKey = OwnedVariant.FromText("ID");
        using (PortableDispatchInvokeResult collectLast = runtime.InvokeDispatchByName(dynRs, caller, "Collect", PortableInvokeKind.PropertyGet, PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(idKey)])))
        {
            Assert.True(collectLast.Succeeded);
            lastId = ReadInt(collectLast.ReturnValue);
        }

        // F5.5: Collect with out-of-range integer index fails DAO 3265 (not 3001)!
        using (OwnedVariant negIdx = OwnedVariant.FromInt32(-1))
        using (PortableDispatchInvokeResult collectNeg = runtime.InvokeDispatchByName(dynRs, caller, "Collect", PortableInvokeKind.PropertyGet, PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(negIdx)])))
        {
            Assert.False(collectNeg.Succeeded);
            Assert.Equal(PortableDaoErrorBridge.DaoHResult(3265), collectNeg.HResult);
        }
        using (OwnedVariant highIdx = OwnedVariant.FromInt32(999))
        using (PortableDispatchInvokeResult collectHigh = runtime.InvokeDispatchByName(dynRs, caller, "Collect", PortableInvokeKind.PropertyGet, PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(highIdx)])))
        {
            Assert.False(collectHigh.Succeeded);
            Assert.Equal(PortableDaoErrorBridge.DaoHResult(3265), collectHigh.HResult);
        }

        // F5.7: Update without Edit/AddNew fails DAO 3020; Bookmark="" is a no-op; Bookmark=123 fails DAO 3421; Move(0, Null) treats StartBookmark as omitted.
        using (PortableDispatchInvokeResult updErr = runtime.InvokeDispatchByName(dynRs, caller, "Update", PortableInvokeKind.Method))
        {
            Assert.False(updErr.Succeeded);
            Assert.Equal(PortableDaoErrorBridge.DaoHResult(3020), updErr.HResult);
        }
        using (OwnedVariant emptyStrBm = OwnedVariant.FromText(string.Empty))
        using (PortableDispatchInvokeResult bmEmptyNoop = runtime.InvokeDispatchByName(
            dynRs, caller, "Bookmark", PortableInvokeKind.PropertyPut,
            PortableDispParams.FromComOrder([PortableDispatchArgument.FromValue(emptyStrBm)], [PortableHResults.DISPID_PROPERTYPUT])))
        {
            Assert.True(bmEmptyNoop.Succeeded);
        }
        using (OwnedVariant intBm = OwnedVariant.FromInt32(123))
        using (PortableDispatchInvokeResult bmBadType = runtime.InvokeDispatchByName(
            dynRs, caller, "Bookmark", PortableInvokeKind.PropertyPut,
            PortableDispParams.FromComOrder([PortableDispatchArgument.FromValue(intBm)], [PortableHResults.DISPID_PROPERTYPUT])))
        {
            Assert.False(bmBadType.Succeeded);
            Assert.Equal(PortableDaoErrorBridge.DaoHResult(3421), bmBadType.HResult);
        }
        using (OwnedVariant moveZero = OwnedVariant.FromInt32(0))
        using (OwnedVariant nullStart = OwnedVariant.Null())
        using (PortableDispatchInvokeResult moveNullStart = runtime.InvokeDispatchByName(
            dynRs, caller, "Move", PortableInvokeKind.Method,
            PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(moveZero), PortableDispatchArgument.FromValue(nullStart)])))
        {
            Assert.True(moveNullStart.Succeeded);
        }

        // Clone starts independently at row 0; jumping via Bookmark lands on lastId!
        PortableObjectHandle cloneRs = InvokeAndGetHandle(runtime, dynRs, caller, "Clone", PortableInvokeKind.Method);
        using OwnedVariant bmVar = ByteSafeArrayProjection.FromBytes(lastBookmark).ToOwnedVariant();
        using (PortableDispatchInvokeResult setBm = runtime.InvokeDispatchByName(
            cloneRs, caller, "Bookmark", PortableInvokeKind.PropertyPut,
            PortableDispParams.FromComOrder([PortableDispatchArgument.FromValue(bmVar)], [PortableHResults.DISPID_PROPERTYPUT])))
        {
            Assert.True(setBm.Succeeded);
        }
        using (PortableDispatchInvokeResult collectClone = runtime.InvokeDispatchByName(cloneRs, caller, "Collect", PortableInvokeKind.PropertyGet, PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(idKey)])))
        {
            Assert.Equal(lastId, ReadInt(collectClone.ReturnValue));
        }

        // ForwardOnly refuses MovePrevious with DAO 3219.
        using OwnedVariant fwdType = OwnedVariant.FromInt16(PortableDaoTypeCatalog.DbOpenForwardOnly);
        PortableObjectHandle fwdRs = InvokeAndGetHandle(
            runtime, bigDb, caller, "OpenRecordset", PortableInvokeKind.Method,
            PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(bigTbl), PortableDispatchArgument.FromValue(fwdType)]));
        using (PortableDispatchInvokeResult mvPrev = runtime.InvokeDispatchByName(fwdRs, caller, "MovePrevious", PortableInvokeKind.Method))
        {
            Assert.False(mvPrev.Succeeded);
            Assert.Equal(PortableDaoErrorBridge.DaoHResult(3219), mvPrev.HResult);
        }

        // Part C: BOTH LvalAccdb AND LvalMdb — real Memo/OLE FieldSize parity vs non-Memo 3259 (F11).
        foreach (string lvalDbPath in new[] { "work/lval.accdb", "work/lval.mdb" })
        {
            PortableObjectHandle lvalDb = OpenReadOnlyDatabase(runtime, engine, caller, lvalDbPath);
            PortableObjectHandle lvalTds = InvokeAndGetHandle(runtime, lvalDb, caller, "TableDefs", PortableInvokeKind.PropertyGet);
            string? userTableName = null;
            int tdCount;
            using (PortableDispatchInvokeResult cnt = runtime.InvokeDispatchByName(lvalTds, caller, "Count", PortableInvokeKind.PropertyGet))
            {
                tdCount = ReadInt(cnt.ReturnValue);
            }
            for (int i = 0; i < tdCount; i++)
            {
                using OwnedVariant idx = OwnedVariant.FromInt32(i);
                PortableObjectHandle td = InvokeAndGetHandle(runtime, lvalTds, caller, "Item", PortableInvokeKind.PropertyGet, PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(idx)]));
                using PortableDispatchInvokeResult nm = runtime.InvokeDispatchByName(td, caller, "Name", PortableInvokeKind.PropertyGet);
                string n = ReadBstr(nm.ReturnValue);
                Assert.True(runtime.ReleaseHandle(td, caller).Succeeded);
                if (!n.StartsWith("MSys", StringComparison.OrdinalIgnoreCase))
                {
                    userTableName = n;
                    break;
                }
            }
            Assert.NotNull(userTableName);
            using OwnedVariant lvalTblVar = OwnedVariant.FromText(userTableName!);
            PortableObjectHandle lvalRs = InvokeAndGetHandle(runtime, lvalDb, caller, "OpenRecordset", PortableInvokeKind.Method, PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(lvalTblVar)]));
            PortableObjectHandle lvalFields = InvokeAndGetHandle(runtime, lvalRs, caller, "Fields", PortableInvokeKind.PropertyGet);
            int lvalFieldCount;
            using (PortableDispatchInvokeResult fc = runtime.InvokeDispatchByName(lvalFields, caller, "Count", PortableInvokeKind.PropertyGet))
            {
                lvalFieldCount = ReadInt(fc.ReturnValue);
            }

            bool checkedNonMemo3259 = false;
            bool checkedRealLvalFieldSize = false;
            for (int c = 0; c < lvalFieldCount; c++)
            {
                using OwnedVariant colIdx = OwnedVariant.FromInt32(c);
                PortableObjectHandle f = InvokeAndGetHandle(runtime, lvalFields, caller, "Item", PortableInvokeKind.PropertyGet, PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(colIdx)]));
                int daoType;
                using (PortableDispatchInvokeResult ft = runtime.InvokeDispatchByName(f, caller, "Type", PortableInvokeKind.PropertyGet))
                {
                    daoType = ReadInt(ft.ReturnValue);
                }

                if (daoType != 11 && daoType != 12)
                {
                    using PortableDispatchInvokeResult fErr = runtime.InvokeDispatchByName(f, caller, "FieldSize", PortableInvokeKind.PropertyGet);
                    Assert.False(fErr.Succeeded);
                    Assert.Equal(PortableDaoErrorBridge.DaoHResult(3259), fErr.HResult);
                    checkedNonMemo3259 = true;
                }
                else
                {
                    using PortableDispatchInvokeResult fsRes = runtime.InvokeDispatchByName(f, caller, "FieldSize", PortableInvokeKind.PropertyGet);
                    Assert.True(fsRes.Succeeded, $"{lvalDbPath} col {c} FieldSize failed: {fsRes.Failure?.Message}");
                    int reportedSize = ReadInt(fsRes.ReturnValue);
                    using PortableDispatchInvokeResult fvRes = runtime.InvokeDispatchByName(f, caller, "Value", PortableInvokeKind.PropertyGet);
                    Assert.True(fvRes.Succeeded);
                    if (fvRes.ReturnValue!.Type == VarType.Null)
                    {
                        Assert.Equal(0, reportedSize);
                    }
                    else if (daoType == 12)
                    {
                        // R-STRING-1 STR-LV (r-dao-1b/recordset-fields-members-each): Memo FieldSize is bytes (UTF-16 units * 2).
                        Assert.Equal(ReadBstr(fvRes.ReturnValue).Length * 2, reportedSize);
                        if (reportedSize > 0)
                        {
                            checkedRealLvalFieldSize = true;
                        }
                    }
                    else
                    {
                        Assert.True(PortableNativeValueCodec.TryReadByteArray(fvRes.ReturnValue, out byte[] payload));
                        Assert.Equal(payload.Length, reportedSize);
                        if (reportedSize > 0)
                        {
                            checkedRealLvalFieldSize = true;
                        }
                    }
                }

                Assert.True(runtime.ReleaseHandle(f, caller).Succeeded);
            }

            Assert.True(checkedNonMemo3259, $"Expected non-Memo 3259 check on {lvalDbPath}.");
            Assert.True(checkedRealLvalFieldSize, $"Expected non-empty Memo/OLE FieldSize check on {lvalDbPath}.");

            Assert.True(runtime.ReleaseHandle(lvalFields, caller).Succeeded);
            Assert.True(runtime.ReleaseHandle(lvalRs, caller).Succeeded);
            Assert.True(runtime.ReleaseHandle(lvalTds, caller).Succeeded);
            Assert.True(runtime.ReleaseHandle(lvalDb, caller).Succeeded);
        }

        // Release remaining handles cleanly.
        foreach (PortableObjectHandle h in new[] { fwdRs, cloneRs, dynRs, bigDb, pkFields, pkIdx, idxs, navRs, navDb, engine })
        {
            Assert.True(runtime.ReleaseHandle(h, caller).Succeeded);
        }
        Assert.Equal(0, runtime.Handles.LiveHandleCount);
    }

    // -------------------------------------------------------------------------
    // 5. FND-ENUM (T-INT-44): _NewEnum batches, Skip, Reset, Clone, LiveVersioned invalidation
    // -------------------------------------------------------------------------

    [Fact]
    public void T_INT_44_CollectionEnumeration_SupportsBatches_Skip_Reset_Clone_And_LiveInvalidation()
    {
        using PreparedFixtureSession fixture = CreateDirectFixtureSession(NativeFixtures.Read(RichAccdb));
        PrestagedBrowserRouteProvider provider = new();
        provider.RegisterPrepared("work/rich.accdb", fixture.CacheSession);

        using BrowserPortableCallerRuntime runtime = BrowserPortableCallerRuntime.TryCreateForBrowser(CreateBrowserBinding(), provider).Value!;
        DomainParticipantContext caller = runtime.RuntimeDomain;
        PortableObjectHandle engine = runtime.ActivateDbEngine(caller).Value;
        PortableObjectHandle db = OpenReadOnlyDatabase(runtime, engine, caller, "work/rich.accdb");
        PortableObjectHandle tableDefs = InvokeAndGetHandle(runtime, db, caller, "TableDefs", PortableInvokeKind.PropertyGet);

        int totalTables;
        using (PortableDispatchInvokeResult cntRes = runtime.InvokeDispatchByName(tableDefs, caller, "Count", PortableInvokeKind.PropertyGet))
        {
            totalTables = ReadInt(cntRes.ReturnValue);
        }
        Assert.True(totalTables >= 3);

        // Obtain _NewEnum handle via DISPID_NEWENUM (-4).
        using PortableDispatchInvokeResult enumInvoke = runtime.InvokeDispatch(
            tableDefs,
            caller,
            PortableHResults.DISPID_NEWENUM,
            PortableInvokeKind.Method);
        Assert.True(enumInvoke.Succeeded);
        PortableDaoEnumeratorObject enumObj = runtime.ResolveHandleFromVariant<PortableDaoEnumeratorObject>(enumInvoke.ReturnValue!, caller).Value!;

        // Zero-count fetch returns S_OK with 0 items.
        using (PortableEnumNextResult zero = enumObj.Next(0))
        {
            Assert.Equal(PortableHResults.S_OK, zero.HResult);
            Assert.Equal(0, zero.FetchedCount);
        }

        // Partial batch of 2 returns S_OK and 2 valid TableDef handles.
        List<string> enumeratedNames = [];
        using (PortableEnumNextResult batch = enumObj.Next(2))
        {
            Assert.Equal(PortableHResults.S_OK, batch.HResult);
            Assert.Equal(2, batch.FetchedCount);
            foreach (OwnedVariant item in batch.Items)
            {
                PortableObjectHandle tdH = runtime.TryGetHandleFromVariant(item, caller).Value;
                using PortableDispatchInvokeResult nm = runtime.InvokeDispatchByName(tdH, caller, "Name", PortableInvokeKind.PropertyGet);
                enumeratedNames.Add(ReadBstr(nm.ReturnValue));
                Assert.True(runtime.ReleaseHandle(tdH, caller).Succeeded);
            }
        }

        // Clone preserves exact current position (2) independently of original Reset!
        PortableDaoEnumeratorObject cloneEnum = enumObj.Clone().Value!;
        Assert.Equal(2, cloneEnum.Enumerator.Position);
        Assert.Equal(PortableHResults.S_OK, enumObj.Reset());
        Assert.Equal(0, enumObj.Enumerator.Position);
        Assert.Equal(2, cloneEnum.Enumerator.Position);

        // Drain clone past end -> S_FALSE short fetch.
        using (PortableEnumNextResult rest = cloneEnum.Next(100))
        {
            Assert.Equal(PortableHResults.S_FALSE, rest.HResult);
            Assert.Equal(totalTables - 2, rest.FetchedCount);
            foreach (OwnedVariant item in rest.Items)
            {
                PortableObjectHandle tdH = runtime.TryGetHandleFromVariant(item, caller).Value;
                Assert.True(runtime.ReleaseHandle(tdH, caller).Succeeded);
            }
        }

        // Refresh invalidates LiveVersioned enumerators deterministically (T-INT-44).
        using (PortableDispatchInvokeResult refreshRes = runtime.InvokeDispatchByName(tableDefs, caller, "Refresh", PortableInvokeKind.Method))
        {
            Assert.True(refreshRes.Succeeded);
        }
        using (PortableEnumNextResult invalidated = enumObj.Next(1))
        {
            Assert.False(invalidated.Succeeded);
            Assert.Equal("Enum.CollectionMutated", invalidated.Failure!.Code);
        }

        cloneEnum.Release();
        enumObj.Release();
        Assert.True(runtime.ReleaseHandle(tableDefs, caller).Succeeded);
        Assert.True(runtime.ReleaseHandle(db, caller).Succeeded);
        Assert.True(runtime.ReleaseHandle(engine, caller).Succeeded);
        Assert.Equal(0, runtime.Handles.LiveHandleCount);
    }

    // -------------------------------------------------------------------------
    // 6. FND-ERROR (T-INT-46), FND-EVENT (T-INT-45), and HOST-PORT (I-HOST-1)
    // -------------------------------------------------------------------------

    [Fact]
    public void T_INT_45_46_ErrorSlotIsolation_DaoErrorsCollection_Events_And_HostPortExtensions()
    {
        using PreparedFixtureSession fixture = CreateDirectFixtureSession(NativeFixtures.Read(T1Accdb));
        PrestagedBrowserRouteProvider provider = new();
        provider.RegisterPrepared("work/t1.accdb", fixture.CacheSession);

        using BrowserPortableCallerRuntime runtime = BrowserPortableCallerRuntime.TryCreateForBrowser(
            CreateBrowserBinding(),
            provider,
            admittedHostCapabilities: ["calcvba-host-udf", "scalar-eval"]).Value!;
        DomainParticipantContext caller = runtime.RuntimeDomain;
        PortableObjectHandle engine = runtime.ActivateDbEngine(caller).Value;
        // F6: DBEngine.Version reports "16.0" matching ACE 16.0 oracle.
        using (PortableDispatchInvokeResult engVer = runtime.InvokeDispatchByName(engine, caller, "Version", PortableInvokeKind.PropertyGet))
        {
            Assert.True(engVer.Succeeded);
            Assert.Equal("16.0", ReadBstr(engVer.ReturnValue));
        }
        PortableObjectHandle db = OpenReadOnlyDatabase(runtime, engine, caller, "work/t1.accdb");

        // T-INT-46: Two isolated CallDomainIds have completely independent PortableErrorSlots (no ambient Win32 TLS!).
        CallDomainId domainA = new("caller-domain-A");
        CallDomainId domainB = new("caller-domain-B");
        PortableErrorSlot slotA = runtime.GetOrCreateErrorSlot(domainA).Value!;
        PortableErrorSlot slotB = runtime.GetOrCreateErrorSlot(domainB).Value!;

        // Explicit dbOpenTable on missing table -> DAO 3011 (r-oracle-1/failed-call-t1), published to domainA only!
        using OwnedVariant missingTbl = OwnedVariant.FromText("NoSuchTable");
        using OwnedVariant tblType = OwnedVariant.FromInt16(PortableDaoTypeCatalog.DbOpenTable);
        using (PortableDispatchInvokeResult err3011 = runtime.InvokeDispatchByName(
            db,
            caller,
            "OpenRecordset",
            PortableInvokeKind.Method,
            PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(missingTbl), PortableDispatchArgument.FromValue(tblType)]),
            errorCallDomain: domainA))
        {
            Assert.False(err3011.Succeeded);
            Assert.Equal(PortableDaoErrorBridge.DaoHResult(3011), err3011.HResult);
            Assert.NotNull(err3011.ExcepInfo);
            Assert.Equal("DAO.Database", err3011.ExcepInfo!.Source);
            Assert.Equal("jeterr40.chm", err3011.ExcepInfo.HelpFile);
            Assert.Equal(5003011u, err3011.ExcepInfo.HelpContext);
        }

        Assert.True(slotA.HasError);
        Assert.False(slotB.HasError);

        // Consuming IErrorInfo (GetErrorInfo) empties slotA while live DBEngine.Errors still retains error 3011!
        PortableErrorInfo? takenA = slotA.GetErrorInfo();
        Assert.NotNull(takenA);
        Assert.Equal(PortableDaoErrorBridge.DaoHResult(3011), takenA!.HResult);
        Assert.Null(slotA.GetErrorInfo());

        PortableObjectHandle errorsHandle = InvokeAndGetHandle(runtime, engine, caller, "Errors", PortableInvokeKind.PropertyGet);
        using (PortableDispatchInvokeResult errCnt = runtime.InvokeDispatchByName(errorsHandle, caller, "Count", PortableInvokeKind.PropertyGet))
        {
            Assert.Equal(1, ReadInt(errCnt.ReturnValue));
        }
        using OwnedVariant idx0 = OwnedVariant.FromInt32(0);
        PortableObjectHandle err0 = InvokeAndGetHandle(runtime, errorsHandle, caller, "Item", PortableInvokeKind.PropertyGet, PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(idx0)]));
        using (PortableDispatchInvokeResult errNum = runtime.InvokeDispatchByName(err0, caller, "Number", PortableInvokeKind.PropertyGet))
        {
            Assert.Equal(3011, ReadInt(errNum.ReturnValue));
        }

        // Omitted Type on missing table -> DAO 3078 (r-dao-1-err-1/err-bind-types call 35) into domainB!
        using (PortableDispatchInvokeResult err3078 = runtime.InvokeDispatchByName(
            db,
            caller,
            "OpenRecordset",
            PortableInvokeKind.Method,
            PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(missingTbl)]),
            errorCallDomain: domainB))
        {
            Assert.False(err3078.Succeeded);
            Assert.Equal(PortableDaoErrorBridge.DaoHResult(3078), err3078.HResult);
        }
        Assert.True(slotB.HasError);
        Assert.False(slotA.HasError);

        // F3 (R-ORACLE-1 OR-OBS): A succeeding DAO call NEVER clears DBEngine.Errors, and an E_NOTIMPL refusal
        // (e.g., db.Execute) MUST NOT fabricate or overwrite DBEngine.Errors!
        using (PortableDispatchInvokeResult okName = runtime.InvokeDispatchByName(db, caller, "Name", PortableInvokeKind.PropertyGet))
        {
            Assert.True(okName.Succeeded);
        }
        using (PortableDispatchInvokeResult errCntAfterSuccess = runtime.InvokeDispatchByName(errorsHandle, caller, "Count", PortableInvokeKind.PropertyGet))
        {
            Assert.Equal(1, ReadInt(errCntAfterSuccess.ReturnValue));
        }
        using (OwnedVariant sqlArg = OwnedVariant.FromText("SELECT 1"))
        using (PortableDispatchInvokeResult execRefusal = runtime.InvokeDispatchByName(
            db, caller, "Execute", PortableInvokeKind.Method,
            PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(sqlArg)])))
        {
            Assert.False(execRefusal.Succeeded);
            Assert.Equal(PortableHResults.E_NOTIMPL, execRefusal.HResult);
        }
        using (PortableDispatchInvokeResult errCntAfterRefusal = runtime.InvokeDispatchByName(errorsHandle, caller, "Count", PortableInvokeKind.PropertyGet))
        {
            Assert.Equal(1, ReadInt(errCntAfterRefusal.ReturnValue));
        }
        PortableObjectHandle errStill3078 = InvokeAndGetHandle(runtime, errorsHandle, caller, "Item", PortableInvokeKind.PropertyGet, PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(idx0)]));
        using (PortableDispatchInvokeResult errNumStill3078 = runtime.InvokeDispatchByName(errStill3078, caller, "Number", PortableInvokeKind.PropertyGet))
        {
            Assert.Equal(3078, ReadInt(errNumStill3078.ReturnValue));
        }
        Assert.True(runtime.ReleaseHandle(errStill3078, caller).Succeeded);

        // Unconsumed slotB is still intact until consumed.
        Assert.True(slotB.HasError);
        Assert.NotNull(slotB.GetErrorInfo());

        // TableDef.Fields(0).Value fails DAO 3219; Recordset.Edit fails DAO 3027 (updating DBEngine.Errors).
        PortableObjectHandle tds = InvokeAndGetHandle(runtime, db, caller, "TableDefs", PortableInvokeKind.PropertyGet);
        using OwnedVariant t1Name = OwnedVariant.FromText("T1");
        PortableObjectHandle td1 = InvokeAndGetHandle(runtime, tds, caller, "Item", PortableInvokeKind.PropertyGet, PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(t1Name)]));
        PortableObjectHandle tdFields = InvokeAndGetHandle(runtime, td1, caller, "Fields", PortableInvokeKind.PropertyGet);
        PortableObjectHandle tdField0 = InvokeAndGetHandle(runtime, tdFields, caller, "Item", PortableInvokeKind.PropertyGet, PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(idx0)]));
        using (PortableDispatchInvokeResult tdValErr = runtime.InvokeDispatchByName(tdField0, caller, "Value", PortableInvokeKind.PropertyGet))
        {
            Assert.False(tdValErr.Succeeded);
            Assert.Equal(PortableDaoErrorBridge.DaoHResult(3219), tdValErr.HResult);
        }
        PortableObjectHandle rsEdit = InvokeAndGetHandle(runtime, td1, caller, "OpenRecordset", PortableInvokeKind.Method);
        using (PortableDispatchInvokeResult editErr = runtime.InvokeDispatchByName(rsEdit, caller, "Edit", PortableInvokeKind.Method))
        {
            Assert.False(editErr.Succeeded);
            Assert.Equal(PortableDaoErrorBridge.DaoHResult(3027), editErr.HResult);
            Assert.Equal("DAO.Recordset", editErr.ExcepInfo!.Source);
        }
        Assert.True(runtime.ReleaseHandle(rsEdit, caller).Succeeded);

        // Bounded OOM error-slot fallback never leaks or throws (T-INT-46).
        AllocationBudget tinyBudget = new(8);
        using (PortableDispatchInvokeResult oomErr = runtime.InvokeDispatchByName(
            tdField0,
            caller,
            "Value",
            PortableInvokeKind.PropertyGet,
            budget: tinyBudget,
            errorCallDomain: domainA))
        {
            Assert.False(oomErr.Succeeded);
            PortableErrorInfo? fallback = slotA.GetErrorInfo();
            Assert.NotNull(fallback);
            Assert.True(fallback!.IsOomFallback);
            Assert.Equal(PortableHResults.E_OUTOFMEMORY, fallback.HResult);
        }

        // T-INT-45: PortableConnectionPointContainer Advise duplicate sinks + reentrant Unadvise during delivery.
        PortableConnectionPoint cp = runtime.ConnectionPoints.FindConnectionPoint(PortableDaoTypeCatalog.IidPortableRuntimeEvents).Value!;
        TestEventSink sink = new(PortableDaoTypeCatalog.IidPortableRuntimeEvents);
        uint c1 = cp.Advise(sink).Value;
        uint c2 = cp.Advise(sink).Value;
        Assert.NotEqual(c1, c2);
        sink.UnadviseCookieOnFirstEvent = c2;
        using OwnedVariant evtArg = OwnedVariant.FromInt32(42);
        PortableEventDeliveryReport report = runtime.DeliverLifecycleEvent(1, [evtArg]);
        Assert.Equal(1, report.DeliveredCount);
        Assert.Equal(1, report.SkippedCount);
        Assert.Equal(PortableHResults.S_OK, cp.Unadvise(c1));
        Assert.Equal(0, cp.ActiveSubscriptionCount);

        // HOST-PORT: Register portable host function, reject desktop-only provider, invoke atomically, and revoke!
        PortableServiceResult<ulong> desktopRefusal = runtime.HostExtensions.RegisterFunction(
            new PortableHostFunctionDescriptor
            {
                Name = "Win32DesktopOnlyUdf",
                IsPortable = false,
                TargetDeclaration = TargetDeclarations.Wasm32Ilp32,
            },
            static (_, _) => PortableServiceResult.Ok<OwnedVariant>(OwnedVariant.FromInt32(1)));
        Assert.False(desktopRefusal.Succeeded);
        Assert.Equal("HostExtension.NotPortableToTarget", desktopRefusal.Failure!.Code);

        PortableServiceResult<ulong> missingCapRefusal = runtime.HostExtensions.RegisterFunction(
            new PortableHostFunctionDescriptor
            {
                Name = "NeedsUnadmittedCap",
                IsPortable = true,
                TargetDeclaration = TargetDeclarations.Wasm32Ilp32,
                RequiredCapabilities = ["not-admitted"],
            },
            static (_, _) => PortableServiceResult.Ok<OwnedVariant>(OwnedVariant.FromInt32(1)));
        Assert.False(missingCapRefusal.Succeeded);
        Assert.Equal("HostExtension.MissingCapability", missingCapRefusal.Failure!.Code);

        PortableServiceResult<ulong> udfToken = runtime.HostExtensions.RegisterFunction(
            new PortableHostFunctionDescriptor
            {
                Name = "DoubleScalar",
                IsPortable = true,
                TargetDeclaration = TargetDeclarations.Wasm32Ilp32,
                RequiredCapabilities = ["calcvba-host-udf"],
                Parameters = [new PortableParameterDescriptor { Name = "x", Ordinal = 0, DeclaredType = VarType.I4 }],
            },
            static (args, _) => PortableServiceResult.Ok<OwnedVariant>(OwnedVariant.FromInt32(args[0].AsInt32() * 2)));
        Assert.True(udfToken.Succeeded);

        using OwnedVariant inArg = OwnedVariant.FromInt32(21);
        PortableServiceResult<OwnedVariant> udfResult = runtime.HostExtensions.InvokeFunction(
            "DoubleScalar",
            [inArg],
            AllocationBudget.Unbounded(),
            runtime.ActivationRegistry);
        Assert.True(udfResult.Succeeded);
        using (udfResult.Value)
        {
            Assert.Equal(42, udfResult.Value!.AsInt32());
        }

        Assert.True(runtime.HostExtensions.RevokeFunction(udfToken.Value));
        PortableServiceResult<OwnedVariant> afterRevoke = runtime.HostExtensions.InvokeFunction(
            "DoubleScalar",
            [inArg],
            AllocationBudget.Unbounded(),
            runtime.ActivationRegistry);
        Assert.False(afterRevoke.Succeeded);
        Assert.Equal("HostExtension.FunctionNotRegisteredOrRevoked", afterRevoke.Failure!.Code);

        // Cleanup.
        runtime.ErrorSlots.RetireDomain(domainA);
        runtime.ErrorSlots.RetireDomain(domainB);
        foreach (PortableObjectHandle h in new[] { tdField0, tdFields, td1, tds, err0, errorsHandle, db, engine })
        {
            Assert.True(runtime.ReleaseHandle(h, caller).Succeeded);
        }
    }

    // -------------------------------------------------------------------------
    // 7. Route exclusivity, Detach/Unload lifecycle, & downstream seams (mdjx & pr9k)
    // -------------------------------------------------------------------------

    [Fact]
    public void RouteExclusivity_DetachLifecycle_And_DownstreamSeams_For_DynamicPath_And_ReadersOnly()
    {
        byte[] bytes = NativeFixtures.Read(T1Accdb);

        // A. Prestaged-only session refuses unprepared name with NotImplemented.DynamicAcquisitionPrestagedOnly (II-14 §4),
        // even when a dynamic acquirer is attached (F7: prestaged-only gate MUST run before dynamic acquirer!).
        using (PreparedFixtureSession prestagedFix = CreateDirectFixtureSession(bytes, canonicalKey: "opfs:1/pre.accdb", requestedPath: "work/pre.accdb", prestaged: true))
        {
            int prestagedDynamicCalls = 0;
            StubDynamicAcquirer neverCalledAcquirer = new(_ =>
            {
                prestagedDynamicCalls++;
                return new BrowserRouteAcquireResult(false, null, PortableDaoErrorBridge.MakeRefusal("Test.ShouldNotBeCalled", "Should not be called in prestaged-only mode."));
            });
            PrestagedBrowserRouteProvider preProvider = new(dynamicAcquirer: neverCalledAcquirer);
            preProvider.RegisterPrepared("work/pre.accdb", prestagedFix.CacheSession);
            using BrowserPortableCallerRuntime preRuntime = BrowserPortableCallerRuntime.TryCreateForBrowser(
                CreateBrowserBinding(prestagedOnly: true),
                preProvider).Value!;
            DomainParticipantContext caller = preRuntime.RuntimeDomain;
            PortableObjectHandle eng = preRuntime.ActivateDbEngine(caller).Value;

            using OwnedVariant missingPath = OwnedVariant.FromText("work/unprepared.accdb");
            using OwnedVariant roTrue = OwnedVariant.FromBoolean(true);
            using (PortableDispatchInvokeResult res = preRuntime.InvokeDispatchByName(
                eng, caller, "OpenDatabase", PortableInvokeKind.Method,
                PortableDispParams.FromLogicalOrder(
                    positional: [PortableDispatchArgument.FromValue(missingPath)],
                    named: [(2, PortableDispatchArgument.FromValue(roTrue))])))
            {
                Assert.False(res.Succeeded);
                Assert.Equal("NotImplemented.DynamicAcquisitionPrestagedOnly", res.Failure!.Code);
                Assert.Equal(0, prestagedDynamicCalls);
            }

            // Single-route-per-file-session exclusivity blocks a competing second open until Close releases the route!
            using OwnedVariant prePath = OwnedVariant.FromText("work/pre.accdb");
            PortableObjectHandle db1 = OpenReadOnlyDatabase(preRuntime, eng, caller, "work/pre.accdb");
            Assert.Equal(1, preRuntime.FileRoutes.ActiveCount);

            using (PortableDispatchInvokeResult competing = preRuntime.InvokeDispatchByName(
                eng, caller, "OpenDatabase", PortableInvokeKind.Method,
                PortableDispParams.FromLogicalOrder(
                    positional: [PortableDispatchArgument.FromValue(prePath)],
                    named: [(2, PortableDispatchArgument.FromValue(roTrue))])))
            {
                Assert.False(competing.Succeeded);
                Assert.Equal("FileRoute.CompetingRouteActive", competing.Failure!.Code);
            }

            // F2: Release DBEngine FIRST while Database, Recordset, Field, and _NewEnum are still live!
            // Acyclic child->parent AddRef keeps DBEngine alive and Database open; CanUnloadNow stays false until last child is released!
            using OwnedVariant t1NameVar = OwnedVariant.FromText("T1");
            PortableObjectHandle liveRs = InvokeAndGetHandle(preRuntime, db1, caller, "OpenRecordset", PortableInvokeKind.Method, PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(t1NameVar)]));
            PortableObjectHandle liveFields = InvokeAndGetHandle(preRuntime, liveRs, caller, "Fields", PortableInvokeKind.PropertyGet);
            using OwnedVariant colS = OwnedVariant.FromText("S");
            PortableObjectHandle liveField = InvokeAndGetHandle(preRuntime, liveFields, caller, "Item", PortableInvokeKind.PropertyGet, PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(colS)]));
            using PortableDispatchInvokeResult liveEnumRes = preRuntime.InvokeDispatch(liveFields, caller, PortableHResults.DISPID_NEWENUM, PortableInvokeKind.Method);
            Assert.True(liveEnumRes.Succeeded);
            PortableDaoEnumeratorObject liveEnum = preRuntime.ResolveHandleFromVariant<PortableDaoEnumeratorObject>(liveEnumRes.ReturnValue!, caller).Value!;

            // Releasing caller's DBEngine handle must NOT close db1 or allow unload!
            Assert.True(preRuntime.ReleaseHandle(eng, caller).Succeeded);
            Assert.False(preRuntime.CanUnloadNow());
            Assert.Equal(PortableHostBindingState.Residual, preRuntime.BeginDetach());
            Assert.Equal(PortableHResults.CLASS_E_CLASSNOTAVAILABLE, preRuntime.ActivateDbEngine(caller).HResult);

            // Live Database, Field, and Enumerator remain completely usable after DBEngine handle release!
            using (PortableDispatchInvokeResult verStillAlive = preRuntime.InvokeDispatchByName(db1, caller, "Version", PortableInvokeKind.PropertyGet))
            {
                Assert.True(verStillAlive.Succeeded);
                Assert.Equal("12.0", ReadBstr(verStillAlive.ReturnValue));
            }
            using (PortableDispatchInvokeResult valStillAlive = preRuntime.InvokeDispatchByName(liveField, caller, "Value", PortableInvokeKind.PropertyGet))
            {
                Assert.True(valStillAlive.Succeeded);
                Assert.False(string.IsNullOrEmpty(ReadBstr(valStillAlive.ReturnValue)));
            }
            using (PortableEnumNextResult enumStep = liveEnum.Next(1))
            {
                Assert.Equal(PortableHResults.S_OK, enumStep.HResult);
                Assert.Equal(1, enumStep.FetchedCount);
                PortableObjectHandle tmpFieldH = preRuntime.TryGetHandleFromVariant(enumStep.Items[0], caller).Value;
                Assert.True(preRuntime.ReleaseHandle(tmpFieldH, caller).Succeeded);
            }

            // Releasing child handles one by one keeps Residual & CanUnloadNow()==false until the final live handle drops!
            Assert.True(preRuntime.ReleaseHandle(liveField, caller).Succeeded);
            Assert.True(preRuntime.ReleaseHandle(liveFields, caller).Succeeded);
            Assert.True(preRuntime.ReleaseHandle(liveRs, caller).Succeeded);
            Assert.True(preRuntime.ReleaseHandle(db1, caller).Succeeded);
            Assert.False(preRuntime.CanUnloadNow()); // liveEnum still holds Fields -> RS -> DB -> DBEngine!
            Assert.Equal(PortableHostBindingState.Residual, preRuntime.RefreshDetachState());

            // Final release of liveEnum drops the entire chain and closes db1's route cleanly!
            liveEnum.Release();
            Assert.Equal(0, preRuntime.Handles.LiveHandleCount);
            Assert.Equal(0, preRuntime.FileRoutes.ActiveCount);
            Assert.Equal(PortableHostBindingState.Detached, preRuntime.RefreshDetachState());
            Assert.True(preRuntime.CanUnloadNow());
        }

        // B. Downstream W-08/browser-dynamic-path (pr9k) seam + secondary error-domain cleanup on Dispose (F2).
        using (PreparedFixtureSession dynFixture = CreateDirectFixtureSession(bytes, canonicalKey: "opfs:1/dyn.accdb", requestedPath: "work/dyn.accdb"))
        {
            int dynamicAcquires = 0;
            StubDynamicAcquirer dynAcquirer = new(req =>
            {
                dynamicAcquires++;
                return new BrowserRouteAcquireResult(
                    true,
                    new BrowserOpenRouteLease(
                        dynFixture.FileSession.Binding.CanonicalEntryKey,
                        StorageRouteKind.DirectPreparedHandle,
                        dynFixture.CacheSession),
                    null);
            });
            PrestagedBrowserRouteProvider provider = new(dynamicAcquirer: dynAcquirer);
            BrowserPortableCallerRuntime runtime = BrowserPortableCallerRuntime.TryCreateForBrowser(CreateBrowserBinding(), provider).Value!;
            using (runtime)
            {
                DomainParticipantContext caller = runtime.RuntimeDomain;
                // Allocate both primary and a secondary error domain without manually retiring them; Dispose() must clean up all allocated domains (F2)!
                Assert.True(runtime.GetOrCreateErrorSlot(caller.CallDomain).Succeeded);
                Assert.True(runtime.GetOrCreateErrorSlot(new CallDomainId("secondary-unretired")).Succeeded);
                Assert.Equal(2, runtime.ErrorSlots.ActiveDomainCount);

                PortableObjectHandle eng = runtime.ActivateDbEngine(caller).Value;
                PortableObjectHandle db = OpenReadOnlyDatabase(runtime, eng, caller, "work/dyn.accdb");
                Assert.Equal(1, dynamicAcquires);

                using (PortableDispatchInvokeResult ver = runtime.InvokeDispatchByName(db, caller, "Version", PortableInvokeKind.PropertyGet))
                {
                    Assert.Equal("12.0", ReadBstr(ver.ReturnValue));
                }
                Assert.True(runtime.ReleaseHandle(db, caller).Succeeded);
                Assert.True(runtime.ReleaseHandle(eng, caller).Succeeded);
            }
            Assert.Equal(0, runtime.ErrorSlots.ActiveDomainCount);
        }

        // C. Downstream W-10/browser-readers-only (mdjx) seam: admits 2 concurrent same-route readers, denies 3rd,
        // rejects mixed StorageRouteKind on the same canonical file (F7 / II-14 §4), and releases on Close.
        using PreparedFixtureSession r1Fix = CreateDirectFixtureSession(bytes, canonicalKey: "opfs:1/shared.accdb", requestedPath: "work/shared.accdb");
        using PreparedFixtureSession r2Fix = CreateDirectFixtureSession(bytes, canonicalKey: "opfs:1/shared.accdb", requestedPath: "work/shared.accdb");
        using PreparedFixtureSession r3Fix = CreateDirectFixtureSession(bytes, canonicalKey: "opfs:1/shared.accdb", requestedPath: "work/shared.accdb");
        using PreparedFixtureSession r4Fix = CreateDirectFixtureSession(bytes, canonicalKey: "opfs:1/shared.accdb", requestedPath: "work/shared.accdb");
        Queue<BrowserReadCacheSession> sessionQueue = new([r1Fix.CacheSession, r2Fix.CacheSession, r3Fix.CacheSession, r4Fix.CacheSession]);

        PrestagedBrowserRouteProvider sharedProvider = new();
        sharedProvider.RegisterPreparedFactory("work/shared.accdb", sessionQueue.Dequeue, ownsCacheSession: false);
        StubMultiReaderAdmissionPolicy readerPolicy = new(maxConcurrentReaders: 2);

        using (BrowserPortableCallerRuntime sharedRuntime = BrowserPortableCallerRuntime.TryCreateForBrowser(
            CreateBrowserBinding(),
            sharedProvider,
            readerAdmissionPolicy: readerPolicy).Value!)
        {
            DomainParticipantContext caller = sharedRuntime.RuntimeDomain;
            PortableObjectHandle eng = sharedRuntime.ActivateDbEngine(caller).Value;
            using OwnedVariant sharedPath = OwnedVariant.FromText("work/shared.accdb");
            using OwnedVariant roTrue = OwnedVariant.FromBoolean(true);

            PortableObjectHandle reader1 = OpenReadOnlyDatabase(sharedRuntime, eng, caller, "work/shared.accdb");
            PortableObjectHandle reader2 = OpenReadOnlyDatabase(sharedRuntime, eng, caller, "work/shared.accdb");
            Assert.Equal(2, readerPolicy.ActiveReaderCount);
            Assert.Equal(1, sharedRuntime.FileRoutes.ActiveCount);

            // P2-F1: Exclusive open while cooperating readers are active MUST be refused via unified FileRoutes!
            using (OwnedVariant exclTrue = OwnedVariant.FromBoolean(true))
            using (PortableDispatchInvokeResult exclBlocked = sharedRuntime.InvokeDispatchByName(
                eng, caller, "OpenDatabase", PortableInvokeKind.Method,
                PortableDispParams.FromLogicalOrder([
                    PortableDispatchArgument.FromValue(sharedPath),
                    PortableDispatchArgument.FromValue(exclTrue),
                    PortableDispatchArgument.FromValue(roTrue),
                ])))
            {
                Assert.False(exclBlocked.Succeeded);
                Assert.Equal("FileRoute.CompetingRouteActive", exclBlocked.Failure!.Code);
            }

            // 3rd open denied by policy.
            using (PortableDispatchInvokeResult third = sharedRuntime.InvokeDispatchByName(
                eng, caller, "OpenDatabase", PortableInvokeKind.Method,
                PortableDispParams.FromLogicalOrder(
                    positional: [PortableDispatchArgument.FromValue(sharedPath)],
                    named: [(2, PortableDispatchArgument.FromValue(roTrue))])))
            {
                Assert.False(third.Succeeded);
                Assert.Equal("BrowserReaderAdmission.MaxReadersReached", third.Failure!.Code);
            }

            // Closing reader1 drops active reader count to 1; closing reader2 drops it to 0.
            using (PortableDispatchInvokeResult c1 = sharedRuntime.InvokeDispatchByName(reader1, caller, "Close", PortableInvokeKind.Method))
            {
                Assert.True(c1.Succeeded);
            }
            Assert.Equal(1, readerPolicy.ActiveReaderCount);

            using (PortableDispatchInvokeResult c2 = sharedRuntime.InvokeDispatchByName(reader2, caller, "Close", PortableInvokeKind.Method))
            {
                Assert.True(c2.Succeeded);
            }
            Assert.Equal(0, readerPolicy.ActiveReaderCount);
            Assert.Equal(0, sharedRuntime.FileRoutes.ActiveCount);

            Assert.True(sharedRuntime.ReleaseHandle(reader1, caller).Succeeded);
            Assert.True(sharedRuntime.ReleaseHandle(reader2, caller).Succeeded);
            Assert.True(sharedRuntime.ReleaseHandle(eng, caller).Succeeded);
        }

        // F7: Cooperating multi-reader policy still enforces II-14 §4 same-StorageRouteKind agreement per canonical file!
        using PreparedFixtureSession mixFix1 = CreateDirectFixtureSession(bytes, canonicalKey: "opfs:1/mixed.accdb", requestedPath: "work/mixed.accdb");
        using PreparedFixtureSession mixFix2 = CreateDirectFixtureSession(bytes, canonicalKey: "opfs:1/mixed.accdb", requestedPath: "work/mixed.accdb");
        int mixCall = 0;
        StubDynamicAcquirer mixedRouteAcquirer = new(_ =>
        {
            mixCall++;
            return mixCall == 1
                ? new BrowserRouteAcquireResult(true, new BrowserOpenRouteLease("opfs:1/mixed.accdb", StorageRouteKind.DirectPreparedHandle, mixFix1.CacheSession), null)
                : new BrowserRouteAcquireResult(true, new BrowserOpenRouteLease("opfs:1/mixed.accdb", StorageRouteKind.BrokerOwnedHandle, mixFix2.CacheSession), null);
        });
        PrestagedBrowserRouteProvider mixedProvider = new(dynamicAcquirer: mixedRouteAcquirer);
        StubMultiReaderAdmissionPolicy mixedPolicy = new(maxConcurrentReaders: 4);
        using (BrowserPortableCallerRuntime mixedRuntime = BrowserPortableCallerRuntime.TryCreateForBrowser(
            CreateBrowserBinding(),
            mixedProvider,
            readerAdmissionPolicy: mixedPolicy).Value!)
        {
            DomainParticipantContext caller = mixedRuntime.RuntimeDomain;
            PortableObjectHandle eng = mixedRuntime.ActivateDbEngine(caller).Value;
            PortableObjectHandle firstReader = OpenReadOnlyDatabase(mixedRuntime, eng, caller, "work/mixed.accdb");
            Assert.Equal(1, mixedPolicy.ActiveReaderCount);

            using OwnedVariant mixedPath = OwnedVariant.FromText("work/mixed.accdb");
            using OwnedVariant roTrue = OwnedVariant.FromBoolean(true);
            using (PortableDispatchInvokeResult mismatchedRoute = mixedRuntime.InvokeDispatchByName(
                eng, caller, "OpenDatabase", PortableInvokeKind.Method,
                PortableDispParams.FromLogicalOrder(
                    positional: [PortableDispatchArgument.FromValue(mixedPath)],
                    named: [(2, PortableDispatchArgument.FromValue(roTrue))])))
            {
                Assert.False(mismatchedRoute.Succeeded);
                Assert.Equal("FileRoute.CompetingRouteKindMismatch", mismatchedRoute.Failure!.Code);
            }
            // Reader policy lease from failed 2nd open must have been released cleanly!
            Assert.Equal(1, mixedPolicy.ActiveReaderCount);

            Assert.True(mixedRuntime.ReleaseHandle(firstReader, caller).Succeeded);
            Assert.True(mixedRuntime.ReleaseHandle(eng, caller).Succeeded);
            Assert.Equal(0, mixedPolicy.ActiveReaderCount);
        }
    }

    private sealed class TestEventSink(Guid supportedOutgoingIid) : IPortableEventSink
    {
        private int _refCount = 1;

        public Guid SinkIdentity { get; } = Guid.NewGuid();
        public int RefCount => Volatile.Read(ref _refCount);
        public uint? UnadviseCookieOnFirstEvent { get; set; }

        public bool SupportsOutgoingInterface(Guid outgoingInterfaceId) => outgoingInterfaceId == supportedOutgoingIid;
        public int AddRef() => Interlocked.Increment(ref _refCount);
        public int Release() => Interlocked.Decrement(ref _refCount);

        public int OnEvent(PortableConnectionPoint source, uint cookie, int dispId, IReadOnlyList<OwnedVariant> arguments)
        {
            if (UnadviseCookieOnFirstEvent is { } target)
            {
                UnadviseCookieOnFirstEvent = null;
                source.Unadvise(target);
            }
            return PortableHResults.S_OK;
        }
    }

    private sealed class StubDynamicAcquirer(Func<BrowserOpenRouteRequest, BrowserRouteAcquireResult> acquire) : IBrowserDynamicRouteAcquirer
    {
        public BrowserRouteAcquireResult TryAcquireDynamic(BrowserOpenRouteRequest request) => acquire(request);
    }

    private sealed class StubMultiReaderAdmissionPolicy(int maxConcurrentReaders) : IBrowserReaderAdmissionPolicy
    {
        private int _active;
        public int ActiveReaderCount => Volatile.Read(ref _active);

        public BrowserReaderAdmissionResult TryAcquireReader(
            string canonicalFileKey,
            BrowserOpenRouteRequest request,
            BrowserReadCacheSession cacheSession)
        {
            if (Interlocked.Increment(ref _active) > maxConcurrentReaders)
            {
                Interlocked.Decrement(ref _active);
                return new BrowserReaderAdmissionResult(
                    false,
                    null,
                    PortableDaoErrorBridge.MakeRefusal(
                        "BrowserReaderAdmission.MaxReadersReached",
                        $"Simulated W-10/browser-readers-only limit ({maxConcurrentReaders}) reached for '{canonicalFileKey}'."));
            }

            return new BrowserReaderAdmissionResult(
                true,
                new StubLease(canonicalFileKey, () => Interlocked.Decrement(ref _active)),
                null);
        }

        private sealed class StubLease(string canonicalFileKey, Action onRelease) : IBrowserReaderAdmissionLease
        {
            private int _released;
            public string CanonicalFileKey { get; } = canonicalFileKey;
            public BrowserAdmissionProfile EffectiveAdmissionProfile => BrowserAdmissionProfile.CooperatingReaderFallback;
            public bool IsHeld => Volatile.Read(ref _released) == 0;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _released, 1) == 0)
                {
                    onRelease();
                }
            }
        }
    }
}
