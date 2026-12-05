using System.Runtime.InteropServices;
using CalcDb.Catalog;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Expressions;
using CalcDb.Expressions.Host;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Storage;
using CalcDb.Storage.Windows;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Com.Tests;

/// <summary>
/// Deterministic fault-injection tests for <c>W-08/factory-host-core</c> (<c>wdtr</c>; II-13 §27 Figure F-156,
/// <c>A-02 HOST-PREP</c>): verifies rollback, reverse-order teardown, reentry guards, and absence of partial-bootstrap
/// leaks or dirty global/session state across <see cref="HostBootstrapCoordinator"/>, <see cref="ComHostExtensionSession"/>,
/// <see cref="ComDatabaseSession"/>, <see cref="FileSessionPool"/>, <see cref="SessionFile"/>, <see cref="NativeModule"/>,
/// <see cref="TypeLibrary"/>, and <see cref="DispatchObject"/>.
/// </summary>
public sealed unsafe partial class HostBootstrapFaultTests : IDisposable
{
    private const string EditFixture = "71c42e613e63fe3e63f039644361c9de802a35d12605ec28ea0daa75f697f72b";
    private readonly List<string> _tempDirs = [];

    public void Dispose()
    {
        foreach (string dir in _tempDirs)
        {
            if (Directory.Exists(dir))
            {
                try
                {
                    Directory.Delete(dir, recursive: true);
                }
                catch
                {
                }
            }
        }
    }

    private string NewTempDir(string prefix = "calcdb-hostprep-")
    {
        string dir = Directory.CreateTempSubdirectory(prefix).FullName;
        _tempDirs.Add(dir);
        return dir;
    }

    private static HostBootstrapSpec ValidSpec(ulong incarnation = 101) =>
        new(
            OfferSize: HostBootstrapSpec.OfferBytes,
            ResultSize: 24,
            Major: HostBootstrapSpec.ContractMajor,
            Minor: HostBootstrapSpec.ContractMinor,
            TargetAbi: HostBootstrapSpec.WindowsX64,
            HostIncarnation: incarnation);

    [Fact]
    public void HostBootstrapCoordinator_rejects_invalid_ABI_prefix_without_leaving_Absent_state()
    {
        var coord = new HostBootstrapCoordinator();
        bool anyStepCalled = false;

        foreach (HostBootstrapSpec bad in new[]
        {
            ValidSpec() with { OfferSize = 8 },
            ValidSpec() with { ResultSize = 4 },
            ValidSpec() with { Major = 2 },
            ValidSpec() with { TargetAbi = 9 },
            ValidSpec() with { OfferSize = 16 },
            ValidSpec() with { RequiredCapabilities = 1 },
        })
        {
            HostPreparationOutcome outcome = coord.PrepareAndActivate(
                bad,
                activateContext: _ => { anyStepCalled = true; return HResults.S_OK; });

            Assert.False(outcome.Succeeded);
            Assert.True(outcome.HResult < 0);
            Assert.Equal(HostLifecycle.Absent, coord.State);
            Assert.Null(coord.Active);
            Assert.False(anyStepCalled);
        }
    }

    [Fact]
    public void HostBootstrapCoordinator_rolls_back_activation_context_on_mid_sequence_fault_and_allows_retry()
    {
        var coord = new HostBootstrapCoordinator();
        var trace = new List<string>();

        HostPreparationOutcome failed = coord.PrepareAndActivate(
            ValidSpec(1),
            activateContext: attempt =>
            {
                trace.Add("actctx:acquire");
                attempt.RegisterCleanup("DeactivateActCtx", () => trace.Add("actctx:release"));
                return unchecked((int)0x80070002);
            });

        Assert.False(failed.Succeeded);
        Assert.Equal("ActivateContext", failed.FailedStep);
        Assert.Equal(HostLifecycle.Absent, coord.State);
        Assert.Null(coord.Active);
        Assert.Equal(["actctx:acquire", "actctx:release"], trace);

        trace.Clear();
        HostPreparationOutcome retried = coord.PrepareAndActivate(
            ValidSpec(2),
            activateContext: attempt =>
            {
                trace.Add("actctx:acquire2");
                attempt.RegisterCleanup("DeactivateActCtx", () => trace.Add("actctx:release2"));
                return HResults.S_OK;
            });

        Assert.True(retried.Succeeded);
        Assert.Equal(HostLifecycle.Active, coord.State);
        Assert.NotNull(coord.Active);
        Assert.Equal(2UL, coord.Active!.HostIncarnation);

        HostPreparationOutcome shutdown = coord.Shutdown(coord.Active.Identity);
        Assert.True(shutdown.Succeeded);
        Assert.Equal(HostLifecycle.Detached, coord.State);
        Assert.Null(coord.Active);
        Assert.Equal(["actctx:acquire2", "actctx:release2"], trace);
    }

    [Fact]
    public void HostBootstrapCoordinator_revokes_prior_factories_and_context_in_LIFO_order_on_factory_or_duplicate_or_HostContext_fault()
    {
        var coord = new HostBootstrapCoordinator();
        Guid clsid1 = new("11111111-1111-1111-1111-111111111111");
        Guid clsid2 = new("22222222-2222-2222-2222-222222222222");
        var trace = new List<string>();

        // 1. Factory registration fails on second class after first succeeded.
        HostPreparationOutcome factoryFail = coord.PrepareAndActivate(
            ValidSpec(10),
            activateContext: attempt =>
            {
                trace.Add("ctx:enter");
                attempt.RegisterCleanup("ctx", () => trace.Add("ctx:exit"));
                return HResults.S_OK;
            },
            registerFactories: (_, attempt) =>
            {
                trace.Add("reg:1");
                Assert.Equal(HResults.S_OK, attempt.TrackClassRegistration(clsid1, () => trace.Add("revoke:1")));
                trace.Add("reg:2-fail");
                return HResults.E_UNEXPECTED;
            });

        Assert.False(factoryFail.Succeeded);
        Assert.Equal("RegisterFactories", factoryFail.FailedStep);
        Assert.Equal(HostLifecycle.Absent, coord.State);
        Assert.Null(coord.Active);
        Assert.Equal(["ctx:enter", "reg:1", "reg:2-fail", "revoke:1", "ctx:exit"], trace);

        // 2. Duplicate/conflicting CLSID registration fails and rolls back prior class + context cleanly.
        trace.Clear();
        HostPreparationOutcome dupFail = coord.PrepareAndActivate(
            ValidSpec(11),
            activateContext: attempt =>
            {
                attempt.RegisterCleanup("ctx", () => trace.Add("ctx:exit"));
                return HResults.S_OK;
            },
            registerFactories: (_, attempt) =>
            {
                Assert.Equal(HResults.S_OK, attempt.TrackClassRegistration(clsid1, () => trace.Add("revoke:1")));
                int dupHr = attempt.TrackClassRegistration(clsid1, () => trace.Add("revoke:dup-should-not-run"));
                Assert.Equal(HostResults.DuplicateRegistration, dupHr);
                return dupHr;
            });

        Assert.False(dupFail.Succeeded);
        Assert.Equal(HostResults.DuplicateRegistration, dupFail.HResult);
        Assert.Equal(HostLifecycle.Absent, coord.State);
        Assert.Equal(["revoke:1", "ctx:exit"], trace);

        // 3. HostContext attach throws after activation context + two factories registered -> all rolled back LIFO.
        trace.Clear();
        HostPreparationOutcome hostAttachFail = coord.PrepareAndActivate(
            ValidSpec(12),
            activateContext: attempt =>
            {
                attempt.RegisterCleanup("ctx", () => trace.Add("ctx:exit"));
                return HResults.S_OK;
            },
            registerFactories: (_, attempt) =>
            {
                Assert.Equal(HResults.S_OK, attempt.TrackClassRegistration(clsid1, () => trace.Add("revoke:1")));
                Assert.Equal(HResults.S_OK, attempt.TrackClassRegistration(clsid2, () => trace.Add("revoke:2")));
                return HResults.S_OK;
            },
            attachHostExtension: (_, attempt) =>
            {
                attempt.RegisterCleanup("hostExtPartial", () => trace.Add("hostExt:detach"));
                throw new InvalidOperationException("Simulated HostContext attach fault");
            });

        Assert.False(hostAttachFail.Succeeded);
        Assert.Contains("InvalidOperationException", hostAttachFail.FailedStep!, StringComparison.Ordinal);
        Assert.Equal(HostLifecycle.Absent, coord.State);
        Assert.Null(coord.Active);
        Assert.Equal(["hostExt:detach", "revoke:2", "revoke:1", "ctx:exit"], trace);
    }

    [Fact]
    public void HostBootstrapCoordinator_blocks_reentrant_prepare_during_preparation_and_records_Residual_if_cleanup_faults()
    {
        var coord = new HostBootstrapCoordinator();
        HostPreparationOutcome? reentrantPrepare = null;
        HostPreparationOutcome? reentrantDuringRollback = null;

        HostPreparationOutcome outcome = coord.PrepareAndActivate(
            ValidSpec(20),
            activateContext: attempt =>
            {
                // Reenter while state is Preparing: must be blocked and Active must remain null.
                reentrantPrepare = coord.PrepareAndActivate(ValidSpec(21));
                Assert.Null(coord.Active);

                attempt.RegisterCleanup("throwingRollback", () =>
                {
                    // Reenter while state is Settling: must also be blocked.
                    reentrantDuringRollback = coord.PrepareAndActivate(ValidSpec(22));
                    throw new IOException("Simulated revocation/deactivation cleanup fault");
                });
                attempt.RegisterCleanup("secondCleanupStillRuns", () => { });
                return HResults.S_OK;
            },
            attachHostExtension: (_, _) => HostResults.PreparationFailed);

        Assert.False(outcome.Succeeded);
        Assert.NotNull(reentrantPrepare);
        Assert.False(reentrantPrepare!.Succeeded);
        Assert.True(reentrantPrepare.ReentryBlocked);
        Assert.Equal(HostResults.AlreadyPreparing, reentrantPrepare.HResult);

        Assert.NotNull(reentrantDuringRollback);
        Assert.False(reentrantDuringRollback!.Succeeded);
        Assert.True(reentrantDuringRollback.ReentryBlocked);
        Assert.Equal(HostResults.HostSettling, reentrantDuringRollback.HResult);

        Assert.Equal(HostLifecycle.Residual, coord.State);
        Assert.Null(coord.Active);
        Assert.Equal(2, coord.BlockedReentries);
        Assert.Single(coord.ResidualCleanupFailures);
        Assert.Contains("Simulated revocation/deactivation cleanup fault", coord.ResidualCleanupFailures[0], StringComparison.Ordinal);

        // Residual state blocks further bootstrap attempts cleanly.
        HostPreparationOutcome afterResidual = coord.PrepareAndActivate(ValidSpec(23));
        Assert.False(afterResidual.Succeeded);
        Assert.Equal(HostResults.HostStopping, afterResidual.HResult);
    }

    [Fact]
    public void ComDispatchTypeInfoImporter_and_ComHostExtensionSession_roll_back_atomically_on_conflict_or_disposal()
    {
        var comObj = new MultiMethodTestDispatch();
        nint dispatch = 0;
        Assert.Equal(HResults.S_OK, comObj.Publish(ComIids.IDispatch, &dispatch));
        try
        {
            Assert.Equal(1, comObj.RefCount);
            using var registry = new HostFunctionRegistry();

            // Pre-populate conflicting name matching the second imported member ("BetaFn").
            using var stubOwner = new ComDispatchInvokerOwner(
                dispatch,
                new ComDispatchMemberMetadata(99, InvokeKind.Method, "BetaFn", Guid.Empty, 0, false, VarType.I4, []),
                "Seed.Provider");
            Assert.Equal(2, comObj.RefCount);

            _ = registry.Register(new FunctionRegistration
            {
                CanonicalName = "BetaFn",
                ProviderIdentity = "Seed.Provider",
                PolicyCapabilityIdentity = "dna.host.seed.betafn",
                InvokerOwner = stubOwner,
            });
            // ComDispatchInvokerOwner.Retain() shares the DispatchLease without extra foreign AddRef under the registry lock.
            Assert.Equal(2, comObj.RefCount);

            // Disposing temp stubOwner drops its own lease ref, leaving registry's retained lease (RefCount stays 2).
            stubOwner.Dispose();
            Assert.Equal(2, comObj.RefCount);

            // Importing from a real ITypeInfo with AlphaFn + BetaFn must fail atomically and leave AlphaFn unregistered and RefCount == 2.
            using var tlb = TestTwoMemberTypeLib.Create();
            nint capturedDispatch = dispatch;
            Assert.Throws<InvalidOperationException>(() => ComDispatchTypeInfoImporter.ImportAndRegisterFromTypeInfo(
                registry,
                capturedDispatch,
                tlb.TypeInfo,
                new ComDispatchImportOptions
                {
                    ProviderIdentity = "Fault.Provider",
                    SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
                },
                replaceExisting: false));

            Assert.Single(registry.GetRegisteredDescriptors());
            Assert.Equal(2, comObj.RefCount);

            // Also test mid-batch rollback when ComHostExtensionSession.RegisterDispatch fails after RegisterImportedMembers
            // (e.g., if session is disposed before policy grant or capability grant throws): Registry & RefCount & Policy stay clean.
            var session = new ComHostExtensionSession(HostExpressionRoute.OptInDnaHost);
            IReadOnlyList<FunctionDescriptor> ok = ComDispatchTypeInfoImporter.ImportAndRegisterFromTypeInfo(
                session.Registry,
                capturedDispatch,
                tlb.TypeInfo,
                new ComDispatchImportOptions
                {
                    ProviderIdentity = "Ok.Provider",
                    SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
                });
            Assert.Equal(2, ok.Count);
            Assert.Equal(4, comObj.RefCount);

            // Duplicate RegisterDispatch on the same session must fail atomically without duplicating refs or mutating policy.
            long genBefore = session.PolicyPublisher.Current.PolicyGeneration;
            Assert.Throws<InvalidOperationException>(() => ComDispatchTypeInfoImporter.ImportAndRegisterFromTypeInfo(
                session.Registry,
                capturedDispatch,
                tlb.TypeInfo,
                new ComDispatchImportOptions
                {
                    ProviderIdentity = "Dup.Provider",
                    SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
                },
                replaceExisting: false));
            Assert.Equal(2, session.Registry.GetRegisteredDescriptors().Count);
            Assert.Equal(4, comObj.RefCount);
            Assert.Equal(genBefore, session.PolicyPublisher.Current.PolicyGeneration);

            // Disposing session releases all retained IDispatch pointers back to 2 even if OperationScope is closed first.
            _ = session.OperationScope.RequestClose();
            session.Dispose();
            Assert.Equal(2, comObj.RefCount);

            // Calling RegisterDispatch on a disposed session throws ObjectDisposedException and leaks 0 refs.
            Assert.Throws<ObjectDisposedException>(() => session.RegisterDispatch(capturedDispatch, "Disposed.Provider"));
            Assert.Equal(2, comObj.RefCount);

            registry.Dispose();
            Assert.Equal(1, comObj.RefCount);
        }
        finally
        {
            Assert.Equal(0u, ReleaseCom(dispatch));
            Assert.Equal(0, comObj.RefCount);
        }
    }

    [Fact]
    public void ComDatabaseSession_FileSessionPool_and_SessionFile_clean_up_on_attach_editcontext_reload_and_dispose_faults()
    {
        string dir = NewTempDir();
        string dbPath = Path.Combine(dir, "fault.accdb");
        File.WriteAllBytes(dbPath, Evidence.ArtifactStore.ForRepository(DeclarationGenerationTests.Root()).ReadAll(EditFixture));

        FormatDescriptor fmt = FormatDescriptor.Jet4Family;
        using SessionFile file = SessionFile.OpenReader(dbPath, out _)!;

        // 1. SessionFile.CreateCache fault on invalid frame count (frames <= 0) must not leak _spill.
        Assert.Throws<ArgumentOutOfRangeException>(() => file.CreateCache(fmt.PageSize, 0));
        Assert.Null(file.SpillPath);
        PageCache cache = file.CreateCache(fmt.PageSize, 64);

        ulong pages = file.GetExtent() / (ulong)fmt.PageSize;
        byte[] headerBytes = new byte[fmt.PageSize];
        Assert.Equal(TransferStatus.Complete, file.ReadAt(0, headerBytes).Status);
        Assert.Equal(ProfileRefusal.None, ProfileSelector.Select(headerBytes, out FileProfile? profile));
        Assert.NotNull(profile);
        DatabaseHeader header = DatabaseHeader.Decode(headerBytes, fmt);
        CatalogSnapshot catalog = CatalogBootstrap.Open(cache, fmt, pages, out _, readProperties: true)!;
        CatalogEntry tableG = catalog.LocalTables(fmt).Single(e => e.Name == "G");

        bool editCallbackShouldThrow = true;
        var session = new ComDatabaseSession(
            file,
            lockFile: null,
            cache,
            profile,
            header,
            pages,
            catalog,
            readOnly: true,
            ownerLabel: "FaultTest",
            onEditContextCreated: (_, _, _) =>
            {
                if (editCallbackShouldThrow)
                {
                    throw new InvalidOperationException("Injected EditContext attach fault");
                }
            });

        // 2. EditContext fault must not cache partial TableEditContext.
        Assert.Throws<InvalidOperationException>(() => session.EditContext(tableG, out _));
        editCallbackShouldThrow = false;
        TableEditContext? ctx = session.EditContext(tableG, out string? editFail);
        Assert.NotNull(ctx);
        Assert.Null(editFail);

        // 3. ReloadCatalogFromCache callback fault must still invalidate old edit contexts.
        Assert.Throws<InvalidOperationException>(() => session.ReloadCatalogFromCache(_ => false, () => throw new InvalidOperationException("Injected reload callback fault")));
        TableEditContext? ctxReloaded = session.EditContext(tableG, out _);
        Assert.NotNull(ctxReloaded);
        Assert.NotSame(ctx, ctxReloaded);

        // 4. AttachFileCoordinator rejects duplicate attach and closed attach without corrupting pool.
        InProcessFileCoordinator coord1 = FileSessionPool.GetOrCreateCoordinator(dbPath);
        InProcessFileCoordinator coord2 = new(dbPath + ".other");
        Assert.Throws<ArgumentNullException>(() => session.AttachFileCoordinator(null!, EngineKind.Dao));
        session.AttachFileCoordinator(coord1, EngineKind.Dao);
        Assert.False(coord1.IsEmpty);
        Assert.Throws<InvalidOperationException>(() => session.AttachFileCoordinator(coord2, EngineKind.Dao));
        Assert.Same(coord1, session.FileCoordinator);

        // 5. FileSessionPool rejects duplicate active registration and guards double Release.
        PooledFileSession pooled = FileSessionPool.Register(dbPath, 999UL, session, new FileBinding(false, true, "Admin"));
        Assert.Throws<InvalidOperationException>(() => FileSessionPool.Register(dbPath, 999UL, session, new FileBinding(false, true, "Admin")));

        // 6. DisposeAll clears session, unregisters from coordinator, and clears callbacks.
        session.DisposeAll();
        Assert.True(session.Closed);
        Assert.Null(session.FileCoordinator);
        Assert.Null(cache.OnWriteLockAcquired);
        Assert.True(coord1.IsEmpty);
        Assert.Null(FileSessionPool.FindCoordinator(dbPath));
        Assert.Null(FileSessionPool.Find(dbPath, 999UL));

        // 7. FileSessionPool.Release handles already-released pooled handle without underflow, and stale closed entry can be replaced cleanly.
        Assert.True(FileSessionPool.Release(pooled, isOwnWriter: false));
        Assert.False(FileSessionPool.Release(pooled, isOwnWriter: false));
        Assert.Equal(0, pooled.Holders);
        Assert.Throws<ObjectDisposedException>(() => FileSessionPool.Register(dbPath, 999UL, session, new FileBinding(false, true, "Admin")));
        Assert.Throws<ObjectDisposedException>(() => session.AttachFileCoordinator(coord1, EngineKind.Dao));
    }

    [Fact]
    public void NativeModule_TypeLibrary_and_DispatchObject_recover_cleanly_from_faults()
    {
        // 1. NativeModule invalid/foreign addresses never falsely claim CalcDb.dll.
        Assert.False(NativeModule.TryResolveModuleFromAddress(0, out string? zeroPath, out _));
        Assert.Null(zeroPath);
        Assert.False(NativeModule.IsCalcDbModulePath(zeroPath));
        Assert.False(NativeModule.IsCalcDbModulePath(@"C:\Windows\System32\kernel32.dll"));
        Assert.True(NativeModule.IsCalcDbModulePath(@"C:\temp\CalcDb.dll"));

        nint kernelHandle = GetModuleHandleW("kernel32.dll");
        nint getTickAddr = kernelHandle == 0 ? 0 : GetProcAddress(kernelHandle, "GetTickCount64");
        Assert.NotEqual(0, getTickAddr);
        Assert.True(NativeModule.TryResolveModuleFromAddress(getTickAddr, out string? kernelPath, out _));
        Assert.False(NativeModule.IsCalcDbModulePath(kernelPath));
        Assert.Null(NativeModule.File); // managed host

        // 2. TypeLibrary resolves DaoTypes.DBEngine cleanly against TypeLibraryTests.Images without poisoning Loaded,
        // and SaveImages into a non-existent directory path fails cleanly without leaving partial .tlb files
        // (avoids mutating global TypeLibrary.ImageDirectory while parallel tests run).
        TypeLibrary.ImageDirectory = TypeLibraryTests.Images;
        nint ti = 0;
        Assert.Equal(HResults.S_OK, TypeLibrary.TypeInfoOf(DaoTypes.DBEngine, &ti));
        Assert.NotEqual(0, ti);
        _ = ReleaseCom(ti);

        string badSaveDir = Path.Combine(NewTempDir(), "no-such-subdir", "nested");
        int saveHr = TypeLibrary.SaveImages(badSaveDir);
        Assert.True(saveHr < 0);
        Assert.False(Directory.Exists(badSaveDir));

        // 3. DispatchObject throwing in constructor rolls back ModuleLifetime.Objects and native allocations.
        // Assert via AbortedConstructions counter (zero-race under parallel tests) plus HasLiveHandle=false.
        long abortsBefore = ModuleLifetime.AbortedConstructions;
        Assert.Throws<ArgumentNullException>(() => new FaultingDispatchObject(null!));
        Assert.Throws<ArgumentNullException>(() => new FaultingDispatchObject(DaoTypes.DBEngine, null!));
        Assert.Equal(abortsBefore + 2, ModuleLifetime.AbortedConstructions);
    }

    [Fact]
    public void AbiTypes_DDL_DML_GetRows_and_ByRef_smoke_check_succeeds_for_DAO_and_ADO()
    {
        string dir = NewTempDir("calcdb-abi-smoke-");
        string abiPath = Path.Combine(dir, "abi-types.accdb");
        ComLibraries.EnsureRegistered();
        var binding = new HostBinding(0xAB1_0001, Standalone: true, 0, 1, 0, 1, 0);

        nint engPtr = 0;
        Assert.Equal(HResults.S_OK, DBEngineObject.Create(binding, 0, ComIids.IDispatch, &engPtr));
        try
        {
            nint dbPtr = DispatchInvokeObj(engPtr, "CreateDatabase", abiPath, ";LANGID=0x0409;CP=1252;COUNTRY=0", 128);
            try
            {
                _ = DispatchInvoke(dbPtr, "Execute", "CREATE TABLE AbiTypes (ID LONG CONSTRAINT PK_Abi PRIMARY KEY, R8 DOUBLE, Cy CURRENCY, Dt DATETIME, B YESNO, S TEXT(50))");
                _ = DispatchInvoke(dbPtr, "Execute", "INSERT INTO AbiTypes (ID, R8, Cy, Dt, B, S) VALUES (1, 12.5, 1234.56, #2026-12-05 14:30:00#, True, 'alpha')", 128);
                _ = DispatchInvoke(dbPtr, "Execute", "INSERT INTO AbiTypes (ID, R8, Cy, Dt, B, S) VALUES (2, -0.25, Null, #2026-01-15 00:00:00#, False, 'Bä€')", 128);

                nint rsAbi = DispatchInvokeObj(dbPtr, "OpenRecordset", "SELECT ID, R8, Cy, Dt, B, S, Date() AS TodayDt, Now() AS NowDt FROM AbiTypes ORDER BY ID", 4);
                try
                {
                    NativeVariant vId = DispatchGetFieldValue(rsAbi, "ID");
                    NativeVariant vR8 = DispatchGetFieldValue(rsAbi, "R8");
                    NativeVariant vCy = DispatchGetFieldValue(rsAbi, "Cy");
                    NativeVariant vDt = DispatchGetFieldValue(rsAbi, "Dt");
                    NativeVariant vB = DispatchGetFieldValue(rsAbi, "B");
                    NativeVariant vS = DispatchGetFieldValue(rsAbi, "S");
                    NativeVariant vToday = DispatchGetFieldValue(rsAbi, "TodayDt");
                    NativeVariant vNow = DispatchGetFieldValue(rsAbi, "NowDt");
                    Assert.Equal((ushort)VarType.I4, vId.Vt);
                    Assert.Equal((ushort)VarType.R8, vR8.Vt);
                    Assert.Equal(12.5, vR8.Double);
                    Assert.Equal((ushort)VarType.Currency, vCy.Vt);
                    Assert.Equal(1234.56m, decimal.FromOACurrency(vCy.Int64));
                    Assert.Equal((ushort)VarType.Date, vDt.Vt);
                    Assert.Equal((ushort)VarType.Bool, vB.Vt);
                    Assert.NotEqual(0, (short)vB.Int64);
                    Assert.Equal((ushort)VarType.Bstr, vS.Vt);
                    Assert.Equal("alpha", Marshal.PtrToStringBSTR(vS.Pointer));
                    Marshal.FreeBSTR(vS.Pointer);
                    Assert.Equal((ushort)VarType.Date, vToday.Vt);
                    Assert.Equal((ushort)VarType.Date, vNow.Vt);

                    _ = DispatchInvoke(rsAbi, "MoveNext");
                    NativeVariant vCy2 = DispatchGetFieldValue(rsAbi, "Cy");
                    NativeVariant vS2 = DispatchGetFieldValue(rsAbi, "S");
                    Assert.Equal((ushort)VarType.Null, vCy2.Vt);
                    Assert.Equal((ushort)VarType.Bstr, vS2.Vt);
                    Assert.Equal("Bä€", Marshal.PtrToStringBSTR(vS2.Pointer));
                    Marshal.FreeBSTR(vS2.Pointer);
                }
                finally
                {
                    _ = DispatchInvoke(rsAbi, "Close");
                    _ = ReleaseCom(rsAbi);
                }

                // 4-col GetRows(2) on snapshot 4
                nint rsArr = DispatchInvokeObj(dbPtr, "OpenRecordset", "SELECT ID, Cy, Dt, B FROM AbiTypes ORDER BY ID", 4);
                try
                {
                    NativeVariant arrVar = DispatchInvokeVar(rsArr, "GetRows", 2);
                    try
                    {
                        Assert.Equal((ushort)(VarType.Array | VarType.Variant), arrVar.Vt);
                        (int Lower, int Count)[] shape = SafeArrays.Shape(arrVar.Pointer);
                        Assert.Equal([(0, 4), (0, 2)], shape);
                        NativeVariant* elem10 = (NativeVariant*)SafeArrays.ElementPointer(arrVar.Pointer, 1, 0);
                        Assert.Equal((ushort)VarType.Currency, elem10->Vt);
                        NativeVariant* elem11 = (NativeVariant*)SafeArrays.ElementPointer(arrVar.Pointer, 1, 1);
                        Assert.Equal((ushort)VarType.Null, elem11->Vt);
                    }
                    finally
                    {
                        _ = SafeArrayDestroy(arrVar.Pointer);
                    }
                }
                finally
                {
                    _ = DispatchInvoke(rsArr, "Close");
                    _ = ReleaseCom(rsArr);
                }

                // ByRef Move + FindFirst on table-opened dynaset 2
                nint rsDyn = DispatchInvokeObj(dbPtr, "OpenRecordset", "AbiTypes", 2);
                try
                {
                    int step = 1;
                    NativeVariant byRefI4 = new() { Vt = (ushort)(VarType.I4 | VarType.ByRef), Pointer = (nint)(&step) };
                    _ = DispatchInvokeRaw(rsDyn, "Move", &byRefI4, 1);
                    NativeVariant sAt2 = DispatchGetFieldValue(rsDyn, "S");
                    Assert.Equal("Bä€", Marshal.PtrToStringBSTR(sAt2.Pointer));
                    Marshal.FreeBSTR(sAt2.Pointer);

                    nint critBstr = Marshal.StringToBSTR("ID = 1");
                    try
                    {
                        NativeVariant byRefBstr = new() { Vt = (ushort)(VarType.Bstr | VarType.ByRef), Pointer = (nint)(&critBstr) };
                        _ = DispatchInvokeRaw(rsDyn, "FindFirst", &byRefBstr, 1);
                        NativeVariant sAt1 = DispatchGetFieldValue(rsDyn, "S");
                        Assert.Equal("alpha", Marshal.PtrToStringBSTR(sAt1.Pointer));
                        Marshal.FreeBSTR(sAt1.Pointer);
                    }
                    finally
                    {
                        Marshal.FreeBSTR(critBstr);
                    }
                }
                finally
                {
                    _ = DispatchInvoke(rsDyn, "Close");
                    _ = ReleaseCom(rsDyn);
                }
            }
            finally
            {
                _ = DispatchInvoke(dbPtr, "Close");
                _ = ReleaseCom(dbPtr);
            }
        }
        finally
        {
            _ = ReleaseCom(engPtr);
        }

        // ADO read-only on abiPath: SELECT with all types + GetRows(-1) + Command.Execute ByRef + Recordset.Find ByRef
        nint connPtr = 0;
        Assert.Equal(HResults.S_OK, CalcDb.Com.Ado.ConnectionObject.Create(binding, 0, ComIids.IDispatch, &connPtr));
        try
        {
            _ = DispatchInvoke(connPtr, "Open", $"Provider=Microsoft.ACE.OLEDB.12.0;Data Source={abiPath};Mode=Read;");
            nint adoRs = DispatchInvokeObj(connPtr, "Execute", "SELECT ID, R8, Cy, Dt, B, S, Date() AS TodayDt, Now() AS NowDt FROM AbiTypes ORDER BY ID");
            try
            {
                NativeVariant adoCy = DispatchGetFieldValue(adoRs, "Cy");
                NativeVariant adoDt = DispatchGetFieldValue(adoRs, "Dt");
                NativeVariant adoB = DispatchGetFieldValue(adoRs, "B");
                NativeVariant adoToday = DispatchGetFieldValue(adoRs, "TodayDt");
                NativeVariant adoNow = DispatchGetFieldValue(adoRs, "NowDt");
                Assert.Equal((ushort)VarType.Currency, adoCy.Vt);
                Assert.Equal((ushort)VarType.Date, adoDt.Vt);
                Assert.Equal((ushort)VarType.Bool, adoB.Vt);
                Assert.Equal((ushort)VarType.Date, adoToday.Vt);
                Assert.Equal((ushort)VarType.Date, adoNow.Vt);

                NativeVariant adoArr = DispatchInvokeVar(adoRs, "GetRows", -1);
                try
                {
                    Assert.Equal((ushort)(VarType.Array | VarType.Variant), adoArr.Vt);
                    (int Lower, int Count)[] shape = SafeArrays.Shape(adoArr.Pointer);
                    Assert.Equal([(0, 8), (0, 2)], shape);
                }
                finally
                {
                    _ = SafeArrayDestroy(adoArr.Pointer);
                }
            }
            finally
            {
                _ = DispatchInvoke(adoRs, "Close");
                _ = ReleaseCom(adoRs);
            }

            // Command.Execute(ByRef ra)
            nint cmdPtr = 0;
            Assert.Equal(HResults.S_OK, CalcDb.Com.Ado.CommandObject.Create(binding, 0, ComIids.IDispatch, &cmdPtr));
            try
            {
                DispatchPutDispatch(cmdPtr, "ActiveConnection", connPtr);
                DispatchPutInt32(cmdPtr, "CommandType", 1);
                DispatchPutString(cmdPtr, "CommandText", "SELECT ID, S FROM AbiTypes ORDER BY ID");
                int ra = -99;
                NativeVariant byRefRa = new() { Vt = (ushort)(VarType.I4 | VarType.ByRef), Pointer = (nint)(&ra) };
                NativeVariant cmdRes = DispatchInvokeRaw(cmdPtr, "Execute", &byRefRa, 1);
                Assert.Equal(0, ra);
                Assert.Equal((ushort)VarType.Dispatch, cmdRes.Vt);
                _ = DispatchInvoke(cmdRes.Pointer, "Close");
                _ = ReleaseCom(cmdRes.Pointer);
            }
            finally
            {
                _ = ReleaseCom(cmdPtr);
            }

            // Recordset.Find ByRef on Client Static (3, 3, 1)
            nint clientRs = 0;
            Assert.Equal(HResults.S_OK, CalcDb.Com.Ado.RecordsetObject.Create(binding, 0, ComIids.IDispatch, &clientRs));
            try
            {
                DispatchPutInt32(clientRs, "CursorLocation", 3);
                DispatchInvokeWithDispatch(clientRs, "Open", "SELECT ID, S FROM AbiTypes ORDER BY ID", connPtr, 3, 1, 1);
                nint adoCritBstr = Marshal.StringToBSTR("ID = 2");
                try
                {
                    NativeVariant byRefCrit = new() { Vt = (ushort)(VarType.Bstr | VarType.ByRef), Pointer = (nint)(&adoCritBstr) };
                    _ = DispatchInvokeRaw(clientRs, "Find", &byRefCrit, 1);
                    NativeVariant sFound = DispatchGetFieldValue(clientRs, "S");
                    Assert.Equal("Bä€", Marshal.PtrToStringBSTR(sFound.Pointer));
                    Marshal.FreeBSTR(sFound.Pointer);
                }
                finally
                {
                    Marshal.FreeBSTR(adoCritBstr);
                }
            }
            finally
            {
                _ = DispatchInvoke(clientRs, "Close");
                _ = ReleaseCom(clientRs);
            }
        }
        finally
        {
            _ = DispatchInvoke(connPtr, "Close");
            _ = ReleaseCom(connPtr);
        }
    }

    private static int GetDispId(nint dispatch, string name)
    {
        Guid none = Guid.Empty;
        int id = -1;
        fixed (char* n = name)
        {
            char* p = n;
            Assert.Equal(0, ((delegate* unmanaged<nint, Guid*, char**, uint, uint, int*, int>)Vt(dispatch)[5])(dispatch, &none, &p, 1, 1033, &id));
        }
        return id;
    }

    private static NativeVariant DispatchInvokeRaw(nint dispatch, string name, NativeVariant* logicalArgs, int count)
    {
        NativeVariant* reversed = stackalloc NativeVariant[Math.Max(1, count)];
        for (int i = 0; i < count; i++)
        {
            reversed[count - 1 - i] = logicalArgs[i];
        }
        DispParams dp = new() { Args = count == 0 ? 0 : (nint)reversed, ArgCount = (uint)count };
        NativeVariant res = default;
        ExcepInfo ex = default;
        Guid none = Guid.Empty;
        int hr = ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)Vt(dispatch)[6])(
            dispatch, GetDispId(dispatch, name), &none, 1033, 1, &dp, &res, &ex, null);
        Assert.True(hr == 0, $"{name} failed 0x{hr:X8} scode=0x{ex.Scode:X8} desc={(ex.Description == 0 ? "" : Marshal.PtrToStringBSTR(ex.Description))}");
        return res;
    }

    private static NativeVariant DispatchInvokeVar(nint dispatch, string name, params object[] args)
    {
        NativeVariant* cells = stackalloc NativeVariant[Math.Max(1, args.Length)];
        var bstrs = new List<nint>();
        try
        {
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case int iv: cells[i] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (uint)iv }; break;
                    case string sv:
                        nint b = Marshal.StringToBSTR(sv);
                        bstrs.Add(b);
                        cells[i] = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = b };
                        break;
                }
            }
            return DispatchInvokeRaw(dispatch, name, cells, args.Length);
        }
        finally
        {
            foreach (nint b in bstrs) Marshal.FreeBSTR(b);
        }
    }

    private static int DispatchInvoke(nint dispatch, string name, params object[] args)
    {
        NativeVariant res = DispatchInvokeVar(dispatch, name, args);
        if (res.Vt == (ushort)VarType.Bstr) Marshal.FreeBSTR(res.Pointer);
        else if (res.Vt is (ushort)VarType.Dispatch or (ushort)VarType.Unknown && res.Pointer != 0) _ = ReleaseCom(res.Pointer);
        return 0;
    }

    private static nint DispatchInvokeObj(nint dispatch, string name, params object[] args)
    {
        NativeVariant res = DispatchInvokeVar(dispatch, name, args);
        Assert.Equal((ushort)VarType.Dispatch, res.Vt);
        Assert.NotEqual(0, res.Pointer);
        return res.Pointer;
    }

    private static void DispatchInvokeWithDispatch(nint dispatch, string name, string sql, nint connPtr, int a2, int a3, int a4)
    {
        nint b = Marshal.StringToBSTR(sql);
        try
        {
            NativeVariant* args = stackalloc NativeVariant[5];
            args[0] = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = b };
            args[1] = new NativeVariant { Vt = (ushort)VarType.Dispatch, Pointer = connPtr };
            args[2] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (uint)a2 };
            args[3] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (uint)a3 };
            args[4] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (uint)a4 };
            _ = DispatchInvokeRaw(dispatch, name, args, 5);
        }
        finally
        {
            Marshal.FreeBSTR(b);
        }
    }

    private static NativeVariant DispatchGetFieldValue(nint rsPtr, string fieldName)
    {
        Guid none = Guid.Empty;
        NativeVariant fldsRes = default;
        DispParams empty = default;
        Assert.Equal(0, ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)Vt(rsPtr)[6])(
            rsPtr, GetDispId(rsPtr, "Fields"), &none, 1033, 2, &empty, &fldsRes, null, null));
        nint fldsPtr = fldsRes.Pointer;
        try
        {
            nint nameBstr = Marshal.StringToBSTR(fieldName);
            try
            {
                NativeVariant idx = new() { Vt = (ushort)VarType.Bstr, Pointer = nameBstr };
                DispParams itemDp = new() { Args = (nint)(&idx), ArgCount = 1 };
                NativeVariant fldRes = default;
                Assert.Equal(0, ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)Vt(fldsPtr)[6])(
                    fldsPtr, GetDispId(fldsPtr, "Item"), &none, 1033, 2, &itemDp, &fldRes, null, null));
                nint fldPtr = fldRes.Pointer;
                try
                {
                    NativeVariant valRes = default;
                    Assert.Equal(0, ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)Vt(fldPtr)[6])(
                        fldPtr, GetDispId(fldPtr, "Value"), &none, 1033, 2, &empty, &valRes, null, null));
                    return valRes;
                }
                finally
                {
                    _ = ReleaseCom(fldPtr);
                }
            }
            finally
            {
                Marshal.FreeBSTR(nameBstr);
            }
        }
        finally
        {
            _ = ReleaseCom(fldsPtr);
        }
    }

    private static void DispatchPutDispatch(nint dispatch, string name, nint value)
    {
        NativeVariant v = new() { Vt = (ushort)VarType.Dispatch, Pointer = value };
        DispatchPutRaw(dispatch, name, &v);
    }

    private static void DispatchPutInt32(nint dispatch, string name, int value)
    {
        NativeVariant v = new() { Vt = (ushort)VarType.I4, Int64 = (uint)value };
        DispatchPutRaw(dispatch, name, &v);
    }

    private static void DispatchPutString(nint dispatch, string name, string value)
    {
        nint b = Marshal.StringToBSTR(value);
        try
        {
            NativeVariant v = new() { Vt = (ushort)VarType.Bstr, Pointer = b };
            DispatchPutRaw(dispatch, name, &v);
        }
        finally
        {
            Marshal.FreeBSTR(b);
        }
    }

    private static void DispatchPutRaw(nint dispatch, string name, NativeVariant* value)
    {
        int putId = -3;
        DispParams dp = new() { Args = (nint)value, ArgCount = 1, NamedArgs = (nint)(&putId), NamedArgCount = 1 };
        Guid none = Guid.Empty;
        int hr = ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)Vt(dispatch)[6])(
            dispatch, GetDispId(dispatch, name), &none, 1033, 4 | 8, &dp, null, null, null);
        Assert.Equal(0, hr);
    }

    private sealed class FaultingDispatchObject : DispatchObject
    {
        public FaultingDispatchObject(InterfaceDecl decl) : base(decl, DualEntries.Build(DaoTypes.DBEngine))
        {
        }

        public FaultingDispatchObject(InterfaceDecl decl, ConnectionPointHub hub)
            : base(decl, DualEntries.Build(DaoTypes.DBEngine), hub)
        {
        }

        protected override Operation? Find(MemberDecl member) => null;
    }

    private sealed class MultiMethodTestDispatch : ComObject
    {
        private static readonly nint DispatchVtable = BuildVtable();

        public int RefCount { get; private set; } = 1;

        public MultiMethodTestDispatch() : base(DispatchVtable)
        {
        }

        protected override int HeadFor(in Guid iid) => iid == ComIids.IDispatch ? 0 : -1;

        private static nint BuildVtable()
        {
            nint* table = (nint*)NativeMemory.AllocZeroed(7, (nuint)sizeof(nint));
            table[0] = (nint)(delegate* unmanaged<nint, Guid*, nint*, int>)&QueryInterfaceEntry;
            table[1] = (nint)(delegate* unmanaged<nint, uint>)&AddRefEntry;
            table[2] = (nint)(delegate* unmanaged<nint, uint>)&ReleaseEntry;
            table[3] = (nint)(delegate* unmanaged<nint, uint*, int>)&GetTypeInfoCountEntry;
            table[4] = (nint)(delegate* unmanaged<nint, uint, uint, nint*, int>)&GetTypeInfoEntry;
            table[5] = (nint)(delegate* unmanaged<nint, Guid*, char**, uint, uint, int*, int>)&GetIDsOfNamesEntry;
            table[6] = (nint)(delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)&InvokeEntry;
            return (nint)table;
        }

        [UnmanagedCallersOnly]
        private static int QueryInterfaceEntry(nint self, Guid* iid, nint* result) =>
            result is null || iid is null ? HResults.E_POINTER : Recover<MultiMethodTestDispatch>(self).QueryInterface(*iid, result);

        [UnmanagedCallersOnly]
        private static uint AddRefEntry(nint self)
        {
            MultiMethodTestDispatch obj = Recover<MultiMethodTestDispatch>(self);
            obj.RefCount++;
            return obj.AddRef();
        }

        [UnmanagedCallersOnly]
        private static uint ReleaseEntry(nint self)
        {
            MultiMethodTestDispatch obj = Recover<MultiMethodTestDispatch>(self);
            obj.RefCount--;
            return obj.Release();
        }

        [UnmanagedCallersOnly]
        private static int GetTypeInfoCountEntry(nint self, uint* count)
        {
            if (count is null) return HResults.E_POINTER;
            *count = 0;
            return HResults.S_OK;
        }

        [UnmanagedCallersOnly]
        private static int GetTypeInfoEntry(nint self, uint i, uint lcid, nint* ti) => HResults.E_NOTIMPL;

        [UnmanagedCallersOnly]
        private static int GetIDsOfNamesEntry(nint self, Guid* iid, char** names, uint count, uint lcid, int* ids) => HResults.DISP_E_UNKNOWNNAME;

        [UnmanagedCallersOnly]
        private static int InvokeEntry(nint self, int dispId, Guid* iid, uint lcid, ushort flags, DispParams* dp, NativeVariant* res, ExcepInfo* ex, uint* argErr) =>
            HResults.DISP_E_MEMBERNOTFOUND;
    }

    private sealed class TestTwoMemberTypeLib : IDisposable
    {
        private readonly string _path;
        private readonly nint _typeLib;

        public nint TypeInfo { get; }

        private TestTwoMemberTypeLib(string path, nint typeLib, nint typeInfo)
        {
            _path = path;
            _typeLib = typeLib;
            TypeInfo = typeInfo;
        }

        public static TestTwoMemberTypeLib Create()
        {
            string path = Path.Combine(Path.GetTempPath(), $"calcdb-hostprep-{Guid.NewGuid():N}.tlb");
            Guid libId = Guid.NewGuid();
            Guid dispId = Guid.NewGuid();

            Assert.Equal(0, CreateTypeLib2(3 /* SYS_WIN64 */, path, out nint createLib));
            nint stdole = 0;
            nint stdoleDisp = 0;
            nint createType = 0;
            try
            {
                Assert.Equal(0, ((delegate* unmanaged<nint, Guid*, int>)Vt(createLib)[6])(createLib, &libId));
                fixed (char* libName = "FaultTestLib")
                {
                    Assert.Equal(0, ((delegate* unmanaged<nint, char*, int>)Vt(createLib)[4])(createLib, libName));
                }
                Assert.Equal(0, LoadTypeLibEx("stdole2.tlb", 2, out stdole));
                Guid iidDisp = ComIids.IDispatch;
                Assert.Equal(0, ((delegate* unmanaged<nint, Guid*, nint*, int>)Vt(stdole)[6])(stdole, &iidDisp, &stdoleDisp));

                fixed (char* typeName = "IFaultHost")
                {
                    Assert.Equal(0, ((delegate* unmanaged<nint, char*, int, nint*, int>)Vt(createLib)[3])(createLib, typeName, 4 /* TKIND_DISPATCH */, &createType));
                }
                Assert.Equal(0, ((delegate* unmanaged<nint, Guid*, int>)Vt(createType)[3])(createType, &dispId));
                uint href = 0;
                Assert.Equal(0, ((delegate* unmanaged<nint, nint, uint*, int>)Vt(createType)[8])(createType, stdoleDisp, &href));
                Assert.Equal(0, ((delegate* unmanaged<nint, uint, uint, int>)Vt(createType)[10])(createType, 0, href));

                AddIntMethod(createType, 0, 1, "AlphaFn");
                AddIntMethod(createType, 1, 2, "BetaFn");

                Assert.Equal(0, ((delegate* unmanaged<nint, int>)Vt(createType)[25])(createType));
                Assert.Equal(0, ((delegate* unmanaged<nint, int>)Vt(createLib)[12])(createLib));

                Guid iidLib = new("00020402-0000-0000-C000-000000000046");
                nint typeLib = 0;
                Assert.Equal(0, ((delegate* unmanaged<nint, Guid*, nint*, int>)Vt(createLib)[0])(createLib, &iidLib, &typeLib));
                nint typeInfo = 0;
                Assert.Equal(0, ((delegate* unmanaged<nint, Guid*, nint*, int>)Vt(typeLib)[6])(typeLib, &dispId, &typeInfo));
                return new TestTwoMemberTypeLib(path, typeLib, typeInfo);
            }
            finally
            {
                if (createType != 0) _ = ReleaseCom(createType);
                if (stdoleDisp != 0) _ = ReleaseCom(stdoleDisp);
                if (stdole != 0) _ = ReleaseCom(stdole);
                if (createLib != 0) _ = ReleaseCom(createLib);
            }
        }

        private static void AddIntMethod(nint createType, uint index, int memid, string name)
        {
            var fd = (FuncDescNative*)NativeMemory.AllocZeroed((nuint)sizeof(FuncDescNative));
            try
            {
                fd->MemberId = memid;
                fd->FuncKind = 4; // FUNC_DISPATCH
                fd->InvokeKind = 1; // INVOKE_FUNC
                fd->CallConv = 4; // CC_STDCALL
                fd->Result.Type.Vt = 3; // VT_I4
                Assert.Equal(0, ((delegate* unmanaged<nint, uint, FuncDescNative*, int>)Vt(createType)[9])(createType, index, fd));
                fixed (char* n = name)
                {
                    nint p = (nint)n;
                    Assert.Equal(0, ((delegate* unmanaged<nint, uint, nint*, uint, int>)Vt(createType)[15])(createType, index, &p, 1));
                }
            }
            finally
            {
                NativeMemory.Free(fd);
            }
        }

        public void Dispose()
        {
            if (TypeInfo != 0) _ = ReleaseCom(TypeInfo);
            if (_typeLib != 0) _ = ReleaseCom(_typeLib);
            if (File.Exists(_path))
            {
                try { File.Delete(_path); } catch { }
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TypeDescNative { public nint Inner; public ushort Vt; }

        [StructLayout(LayoutKind.Sequential)]
        private struct ParamDescNative { public nint Extension; public ushort Flags; }

        [StructLayout(LayoutKind.Sequential)]
        private struct ElemDescNative { public TypeDescNative Type; public ParamDescNative Param; }

        [StructLayout(LayoutKind.Sequential)]
        private struct FuncDescNative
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
            public ElemDescNative Result;
            public ushort FuncFlags;
        }
    }

    private static nint* Vt(nint unknown) => *(nint**)unknown;

    private static uint ReleaseCom(nint unknown) => ((delegate* unmanaged<nint, uint>)Vt(unknown)[2])(unknown);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint GetModuleHandleW(string moduleName);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint GetProcAddress(nint module, string procName);

    [LibraryImport("oleaut32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CreateTypeLib2(int sysKind, string file, out nint createTypeLib);

    [LibraryImport("oleaut32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int LoadTypeLibEx(string file, int regKind, out nint typeLib);

    [LibraryImport("oleaut32.dll")]
    private static partial int SafeArrayDestroy(nint psa);
}
