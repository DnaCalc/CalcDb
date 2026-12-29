using System.IO.Compression;
using System.Text;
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
/// Acceptance and parity tests for <c>W-08/browser-dynamic-path</c> (<c>pr9k</c>, <c>II-16 §24</c> F-221 line 704,
/// <c>II-14 §§4–9</c>, <c>F-160..F-163</c>, <c>T-PLAT-05..14/19</c>, <c>T-INT-57/59</c>):
/// verifies concrete dynamic browser open &amp; acquisition (<see cref="BrowserDynamicBrokerCohort"/>,
/// <see cref="BrowserDynamicRouteAcquirer"/>, <see cref="BrowserDynamicPathRouteProvider"/>,
/// <see cref="BrowserDynamicRouteMigrator"/>, <see cref="InMemoryBrowserNamespaceBackend"/>) over
/// <see cref="BrowserStorageBroker"/> and the 128-byte LE <see cref="BrowserMailbox"/> (<c>F-161</c>) with:
/// <list type="bullet">
/// <item><c>WASM-OPEN</c> &amp; <c>WASM-MAILBOX</c> (<c>T-PLAT-05..10</c>, <c>T-INT-57/59</c>): synchronous caller wait without JSPI, bounded multi-chunk reads exceeding arena capacity, mixed prepared+dynamic routes, quiescent <c>Direct &lt;-&gt; Broker</c> route migration, and byte-exact parity against native <c>CalcDb.Isam</c> on frozen <c>.accdb</c> and <c>.mdb</c> fixtures.</item>
/// <item><c>WASM-IDENTITY</c> (<c>T-PLAT-19</c>): mount admission, alias resolution, persistent incarnation validation, locator-only refusal, and <c>readwrite-unsafe</c> prohibition.</item>
/// <item><c>WASM-CANCEL</c> (<c>T-PLAT-11</c>): pre-publication, in-flight acquisition (token + UI atomic cancellation), and multi-chunk read cancellation with zero leaks and clean subsequent opens.</item>
/// <item><c>WASM-CALLER-LOSS</c> (<c>T-PLAT-12</c>): caller worker loss while holding open handles or mid-acquisition with residual tracking, broker handle reclamation, late-handle cleanup, and zero sibling wedging.</item>
/// <item><c>WASM-BROKER-LOSS</c> (<c>T-PLAT-13</c>): broker loss (<c>EndSession</c> &amp; gated <c>ReturnError</c>), mid-request kill cuts, watchdog expiry, and clean recovery on a fresh cohort.</item>
/// <item><c>WASM-CLOSE</c> (<c>T-PLAT-14</c>): controlled close drain with <see cref="PageCache.CheckConservation"/>, ancestor self-wait refusal, zero leaked handles/budget/routes/locks, and honest <c>W-08/browser-query-write</c> refusal seams.</item>
/// </list>
/// </summary>
public sealed class BrowserDynamicPathTests
{
    private const int PageSize = 4096;
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    // Retained frozen fixtures in evidence/artifacts (probes/fixtures.json).
    private const string T1Accdb = "486e67a3af61f4fedf267d3345b50d0b3dc6e10db7dea76bc93a2aad8fc57b32";   // R-ORACLE-1
    private const string RichAccdb = "3b512c8f10e3ab22e434d9d6e69435bf231a310044b20cdb1c03069c1be34e95"; // r-dao-1b-rich.accdb
    private const string RichMdb = "c0c012762114c7d6a0ab6369e1ffac46cea8718f22c86152dce1f8ba3c3a7c75";   // r-dao-1b-rich-mdb.mdb
    private const string NavAccdb = "49288e9c099e3b28218a88a1c5a28a0053476f2e6d078898dd091510bc93be7d";  // PK_C / IX_AA Seek
    private const string BigAccdb = "37cb1596da09f7b6ba43f90571a8d381a057852eb7d762c73044c0a839134012";  // 2048 rows, PK + bookmarks
    private const string LvalMdb = "4e2bc707070cff64d5e7fd2a35a90a08be178a398dcaf68bd5089af3e5017bf5";   // r-q43-lval-mdb.mdb

    private static readonly AllocatorDomainDescriptor WasmAllocators = new(
        "wasm-bstr-alloc",
        "wasm-safearray-alloc",
        "wasm-taskmem-alloc",
        "wasm-internal-alloc");

    private static byte[] LoadFrozenFixtureBytes(string sha256)
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            string candidate = Path.Combine(dir, "evidence", "artifacts", sha256 + ".gz");
            if (File.Exists(candidate))
            {
                using FileStream fs = File.OpenRead(candidate);
                using GZipStream gz = new(fs, CompressionMode.Decompress);
                using MemoryStream ms = new();
                gz.CopyTo(ms);
                return ms.ToArray();
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        throw new FileNotFoundException($"Frozen fixture '{sha256}.gz' not found in evidence/artifacts.");
    }

    private static ActiveDeploymentBinding CreateBrowserBinding(
        StorageRouteKind defaultRoute = StorageRouteKind.DirectPreparedHandle,
        ulong generation = 1,
        string memoryDomain = "wasm-mem-dyn",
        string callDomain = "wasm-table-dyn",
        bool prestagedOnly = false,
        SuspensionPolicy suspension = SuspensionPolicy.BlockedCallerLocal)
    {
        StorageRouteKind effectiveRoute = prestagedOnly ? StorageRouteKind.PrestagedDirectOnly : defaultRoute;
        return new ActiveDeploymentBinding
        {
            HostBinding = new HostBindingId(301),
            ProgramGeneration = new ProgramGenerationId(generation),
            TargetKind = DeploymentTargetKind.Wasm32Browser,
            TargetDeclaration = TargetDeclarations.Wasm32Ilp32,
            MemoryDomain = new MemoryDomainId(memoryDomain),
            CallDomain = new CallDomainId(callDomain),
            Allocators = WasmAllocators,
            RuntimeOwner = new RuntimeOwnerId("calcvba-wasm32-dynamic-worker"),
            ExecutionProfile = new BrowserExecutionProfile
            {
                CallerWorkerId = "caller-worker-1",
                LifecycleSupervisorId = "window-supervisor",
                StorageBrokerId = prestagedOnly ? null : "storage-broker-1",
                StorageBrokerCanInvokeRuntime = false,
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
                EvidenceProvenance = "ConstructedModel:W-08/browser-dynamic-path",
            },
            RetainedOwners = ["wasm-linear-mem", "opfs-dynamic-broker"],
        };
    }

    private static BrowserMemoryBudget CreateBudget(long maxLinear = 8L * 1024 * 1024, long maxHost = 4L * 1024 * 1024) =>
        new(new BrowserMemoryLimits
        {
            MaxLinearBytes = maxLinear,
            MaxHostBytes = maxHost,
            MaxJointBytes = maxLinear + maxHost,
            PageSize = PageSize,
        });

    private static (PageCache Cache, ulong PageCount, CatalogSnapshot Catalog) OpenNative(byte[] bytes)
    {
        MemoryDatabaseFile file = new([.. bytes], PageSize);
        FilePageSource source = new(file, PageSize, file.PageCount, (ulong)bytes.Length);
        PageCache cache = new(source, file.Incarnation, PageSize, 64);
        CatalogSnapshot? catalog = CatalogBootstrap.Open(cache, D, file.PageCount, out CatalogFailure? failure);
        Assert.Null(failure);
        Assert.NotNull(catalog);
        return (cache, file.PageCount, catalog!);
    }

    private static (string TableName, List<NativeValue[]> Rows) ReadAllNativeRows(byte[] fixtureBytes, string? explicitTableName = null)
    {
        (PageCache cache, ulong pageCount, CatalogSnapshot catalog) = OpenNative(fixtureBytes);
        CatalogEntry entry = explicitTableName is not null
            ? catalog.LocalTables(D).Single(e => string.Equals(e.Name, explicitTableName, StringComparison.OrdinalIgnoreCase))
            : catalog.LocalTables(D).First(e => !e.Name.StartsWith("MSys", StringComparison.OrdinalIgnoreCase));

        ReadOnlyMemory<byte>? ReadPage(uint p)
        {
            using PagePin? pin = cache.Pin(p).Pin;
            return pin?.Bytes.ToArray();
        }
        TableDefSegmentView? view = TableDefSegmentView.Open((uint)entry.Id, ReadPage, D, 64, out string? vf);
        Assert.NotNull(view);
        Assert.Null(vf);
        TableDefinition? td = TableDefDecoder.Decode(view!, (uint)entry.Id, D, out string? df);
        Assert.NotNull(td);
        Assert.Null(df);

        using TableCursor cur = TableCursor.Open(cache, D, td!, pageCount, 1, out _)!;
        List<NativeValue[]> rows = [];
        while (!cur.Eof)
        {
            NativeValue[] row = new NativeValue[td!.Columns.Count];
            for (int c = 0; c < td.Columns.Count; c++)
            {
                FieldResult val = cur.Read(td.Columns[c]);
                Assert.True(val.Succeeded, val.Detail);
                row[c] = val.Value;
            }
            rows.Add(row);
            cur.MoveNext();
        }
        return (entry.Name, rows);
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

    private static PortableObjectHandle OpenReadOnlyViaDispatch(
        BrowserPortableCallerRuntime runtime,
        PortableObjectHandle engineHandle,
        DomainParticipantContext caller,
        string path,
        bool exclusive = false)
    {
        using OwnedVariant pathVar = OwnedVariant.FromText(path);
        using OwnedVariant exclVar = OwnedVariant.FromBoolean(exclusive);
        using OwnedVariant roVar = OwnedVariant.FromBoolean(true);
        using PortableDispatchInvokeResult res = runtime.InvokeDispatchByName(
            engineHandle,
            caller,
            "OpenDatabase",
            PortableInvokeKind.Method,
            PortableDispParams.FromLogicalOrder([
                PortableDispatchArgument.FromValue(pathVar),
                PortableDispatchArgument.FromValue(exclVar),
                PortableDispatchArgument.FromValue(roVar),
            ]));
        Assert.True(res.Succeeded, res.Failure?.Message);
        return runtime.TryGetHandleFromVariant(res.ReturnValue!, caller).Value;
    }

    private static unsafe void AssertNativeValueMatchesVariant(in NativeValue native, OwnedVariant variant)
    {
        switch (native.Kind)
        {
            case NativeKind.Null:
                Assert.Equal(VarType.Null, variant.Type);
                break;
            case NativeKind.Boolean:
                Assert.Equal(VarType.Bool, variant.Type);
                Assert.Equal(native.Boolean, ReadBool(variant));
                break;
            case NativeKind.Byte:
                Assert.Equal(VarType.UI1, variant.Type);
                Assert.Equal((byte)native.Integer, ReadInt(variant));
                break;
            case NativeKind.Integer:
                Assert.Equal(VarType.I2, variant.Type);
                Assert.Equal((short)native.Integer, ReadInt(variant));
                break;
            case NativeKind.Long:
                Assert.Equal(VarType.I4, variant.Type);
                Assert.Equal((int)native.Integer, variant.AsInt32());
                break;
            case NativeKind.BigInt:
                Assert.Equal(VarType.I8, variant.Type);
                Assert.Equal(native.Integer, variant.Pointer->Int64);
                break;
            case NativeKind.Currency:
                Assert.Equal(VarType.Currency, variant.Type);
                Assert.Equal(native.Integer, variant.Pointer->Int64);
                break;
            case NativeKind.Single:
                Assert.Equal(VarType.R4, variant.Type);
                Assert.Equal((uint)native.Bits, *(uint*)&variant.Pointer->Int64);
                break;
            case NativeKind.Double:
                Assert.Equal(VarType.R8, variant.Type);
                Assert.Equal(native.Bits, (ulong)variant.Pointer->Int64);
                break;
            case NativeKind.DateTime:
                Assert.Equal(VarType.Date, variant.Type);
                Assert.Equal(native.Bits, (ulong)variant.Pointer->Int64);
                break;
            case NativeKind.Text:
                Assert.Equal(VarType.Bstr, variant.Type);
                Assert.Equal(native.Text ?? string.Empty, ReadBstr(variant));
                break;
            case NativeKind.Guid:
                Assert.Equal(VarType.Bstr, variant.Type);
                string expectedGuid = "{guid " + new Guid(native.Bytes!).ToString("B").ToUpperInvariant() + "}";
                Assert.Equal(expectedGuid, ReadBstr(variant));
                break;
            case NativeKind.Binary:
            case NativeKind.LongBinary:
                if (native.Bytes is { Length: > 0 } expectedBytes)
                {
                    Assert.Equal(VarType.Array | VarType.UI1, variant.Type);
                    Assert.True(PortableNativeValueCodec.TryReadByteArray(variant, out byte[] actualBytes));
                    Assert.Equal(expectedBytes, actualBytes);
                }
                else
                {
                    Assert.Equal(VarType.Null, variant.Type);
                }
                break;
            case NativeKind.Decimal:
                Assert.Equal(VarType.Decimal, variant.Type);
                DecimalValue dec = variant.AsDecimal();
                Assert.Equal(native.Scale, dec.Scale);
                Assert.Equal(native.Decimal.Negative, dec.Negative);
                Assert.Equal(native.Decimal.High32, dec.High32);
                Assert.Equal(native.Decimal.Low64, dec.Low64);
                break;
            default:
                throw new InvalidOperationException($"Unexpected NativeKind {native.Kind}.");
        }
    }

    // ---------------------------------------------------------------------------------------------------------
    // 1. WASM-OPEN & WASM-MAILBOX (T-PLAT-05, T-PLAT-07, T-INT-57, T-INT-59):
    //    Dynamic open of unprepared mounted .accdb and .mdb fixtures via F-161 mailbox, async broker acquisition
    //    without JSPI, byte-exact parity against native CalcDb.Isam, and retained Field BSTR immutability.
    // ---------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(RichAccdb, "work/rich.accdb", "Typed", 4096)]
    [InlineData(RichMdb, "work/rich.mdb", "Typed", 4096)]
    [InlineData(LvalMdb, "work/lval.mdb", null, 1024)]
    [InlineData(T1Accdb, "work/t1.accdb", "T1", 512)]
    public async Task WasmOpen_DynamicMailboxAcquisition_ReadsRealFrozenFixturesWithNativeParityAndChunkedArena(
        string fixtureSha,
        string mountedPath,
        string? explicitTableName,
        int arenaCapacity)
    {
        byte[] fixtureBytes = LoadFrozenFixtureBytes(fixtureSha);
        (string tableName, List<NativeValue[]> expectedRows) = ReadAllNativeRows(fixtureBytes, explicitTableName);
        Assert.NotEmpty(expectedRows);

        BrowserMount mount = new("opfs-dyn", "https://app.example", "/opfs", mountIncarnation: 1);
        InMemoryBrowserNamespaceBackend nsBackend = new(mount);
        nsBackend.RegisterFile(mountedPath, fixtureBytes, BrowserAccessRights.ReadOnly);

        // T-PLAT-05: Prove asynchronous broker acquisition completes while caller blocks synchronously without JSPI!
        TaskCompletionSource asyncGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int asyncHookHit = 0;
        nsBackend.OnBeforeAcquireAsync = async (_, _) =>
        {
            Interlocked.Increment(ref asyncHookHit);
            await asyncGate.Task.ConfigureAwait(false);
        };

        BrowserMemoryBudget budget = CreateBudget();
        CooperatingWebLockCoordinator lockCoord = new("opfs:dyn-parity");
        using BrowserDynamicBrokerCohort cohort = new(mount, nsBackend, new BrowserDynamicCohortOptions
        {
            MailboxArenaCapacity = arenaCapacity,
            MemoryBudget = budget,
            LockCoordinator = lockCoord,
            StoragePartitionId = "opfs:dyn-parity",
        });
        using BrowserDynamicRouteAcquirer acquirer = new(cohort);
        using BrowserDynamicPathRouteProvider routeProvider = new(acquirer);

        // Honest constructed-model provenance (never claims live browser execution).
        Assert.False(cohort.IsObservedBrowserRuntime);
        Assert.False(acquirer.IsObservedBrowserRuntime);
        Assert.False(nsBackend.IsObservedBrowserRuntime);

        ActiveDeploymentBinding binding = CreateBrowserBinding(defaultRoute: StorageRouteKind.DirectPreparedHandle);
        using BrowserPortableCallerRuntime runtime = BrowserPortableCallerRuntime.TryCreateForBrowser(binding, routeProvider).Value!;
        Assert.False(runtime.IsObservedBrowserRuntime);

        DomainParticipantContext caller = runtime.RuntimeDomain;
        PortableObjectHandle engineHandle = runtime.ActivateDbEngine(caller).Value;

        // Launch blocking IDispatch OpenDatabase on caller worker thread while broker's async acquisition is paused.
        Task<PortableObjectHandle> openTask = Task.Factory.StartNew(() => OpenReadOnlyViaDispatch(runtime, engineHandle, caller, mountedPath), TaskCreationOptions.LongRunning);

        // Wait until broker's async continuation actually suspended on asyncGate.
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref asyncHookHit) == 1, TimeSpan.FromSeconds(20)));
        Assert.False(openTask.IsCompleted); // Caller is blocked synchronously awaiting F-161 Done without JSPI!

        // Complete async acquisition on broker; blocked caller wakes via F-161 predicate loop!
        asyncGate.SetResult();
        PortableObjectHandle dbHandle = await openTask.WaitAsync(TimeSpan.FromSeconds(20));

        PortableDaoDatabase db = runtime.ResolveHandle<PortableDaoDatabase>(dbHandle, caller).Value!;
        Assert.Equal(BrowserRouteKind.BrokerOwnedHandle, db.Reader.CacheSession.File.Session.Route);
        Assert.Equal(1, cohort.HandleTable.ActiveCount);
        Assert.Equal(1, runtime.FileRoutes.ActiveCount);
        Assert.Equal(1, lockCoord.ActiveSharedCount(db.Reader.CacheSession.File.Session.Binding.CanonicalEntryKey));

        // Open Recordset via IDispatch and verify byte-exact parity against native CalcDb.Isam!
        using OwnedVariant tblVar = OwnedVariant.FromText(tableName);
        using OwnedVariant rsTypeVar = OwnedVariant.FromInt16(PortableDaoTypeCatalog.DbOpenTable);
        PortableObjectHandle rsHandle;
        using (PortableDispatchInvokeResult openRs = runtime.InvokeDispatchByName(
            dbHandle, caller, "OpenRecordset", PortableInvokeKind.Method,
            PortableDispParams.FromLogicalOrder([
                PortableDispatchArgument.FromValue(tblVar),
                PortableDispatchArgument.FromValue(rsTypeVar),
            ])))
        {
            Assert.True(openRs.Succeeded, openRs.Failure?.Message);
            rsHandle = runtime.TryGetHandleFromVariant(openRs.ReturnValue!, caller).Value;
        }

        PortableObjectHandle fieldsHandle;
        using (PortableDispatchInvokeResult fieldsRes = runtime.InvokeDispatchByName(rsHandle, caller, "Fields", PortableInvokeKind.PropertyGet))
        {
            Assert.True(fieldsRes.Succeeded);
            fieldsHandle = runtime.TryGetHandleFromVariant(fieldsRes.ReturnValue!, caller).Value;
        }

        PortableDispatchInvokeResult? retainedFirstTextResult = null;
        string? expectedFirstText = null;

        int rowIdx = 0;
        while (true)
        {
            using PortableDispatchInvokeResult eofRes = runtime.InvokeDispatchByName(rsHandle, caller, "EOF", PortableInvokeKind.PropertyGet);
            Assert.True(eofRes.Succeeded);
            if (ReadBool(eofRes.ReturnValue))
            {
                break;
            }

            NativeValue[] expected = expectedRows[rowIdx];
            for (int c = 0; c < expected.Length; c++)
            {
                using OwnedVariant colIdx = OwnedVariant.FromInt32(c);
                PortableObjectHandle fieldHandle;
                using (PortableDispatchInvokeResult itemRes = runtime.InvokeDispatchByName(
                    fieldsHandle, caller, "Item", PortableInvokeKind.PropertyGet,
                    PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(colIdx)])))
                {
                    Assert.True(itemRes.Succeeded);
                    fieldHandle = runtime.TryGetHandleFromVariant(itemRes.ReturnValue!, caller).Value;
                }

                PortableDispatchInvokeResult valRes = runtime.InvokeDispatchByName(fieldHandle, caller, "Value", PortableInvokeKind.PropertyGet);
                bool retainThisResult = false;
                try
                {
                    Assert.True(valRes.Succeeded, valRes.Failure?.Message);
                    AssertNativeValueMatchesVariant(in expected[c], valRes.ReturnValue!);

                    // T-INT-59: Retain the ACTUAL returned Field.Value BSTR across subsequent MoveNext and Close.
                    if (retainedFirstTextResult is null && expected[c].Kind == NativeKind.Text && expected[c].Text is { Length: > 0 } txt)
                    {
                        retainedFirstTextResult = valRes;
                        expectedFirstText = txt;
                        retainThisResult = true;
                    }
                }
                finally
                {
                    if (!retainThisResult)
                    {
                        valRes.Dispose();
                    }
                }

                Assert.True(runtime.ReleaseHandle(fieldHandle, caller).Succeeded);
            }

            rowIdx++;
            using PortableDispatchInvokeResult moveNext = runtime.InvokeDispatchByName(rsHandle, caller, "MoveNext", PortableInvokeKind.Method);
            Assert.True(moveNext.Succeeded);
        }

        Assert.Equal(expectedRows.Count, rowIdx);

        // Verify bounded chunked mailbox transfers exceeded arena capacity cleanly without overrunning arena bounds!
        BrowserStorageCrossingSnapshot metrics = db.Reader.SnapshotMetrics();
        Assert.True(metrics.PageMisses > 0);
        int chunksPerPage = (PageSize + arenaCapacity - 1) / arenaCapacity;
        Assert.True(metrics.BrokerReadCrossings >= metrics.PageMisses * chunksPerPage,
            $"Expected >= {metrics.PageMisses * chunksPerPage} broker read crossings for {arenaCapacity}-byte arena, got {metrics.BrokerReadCrossings}.");
        Assert.Equal(metrics.PageMisses * PageSize, metrics.ExplicitMailboxBytesCopied);
        Assert.Equal(0, metrics.DirectReadCrossings);

        // Controlled close drain (WASM-CLOSE, T-INT-59): retained BSTR survives cursor & database close!
        Assert.True(runtime.ReleaseHandle(fieldsHandle, caller).Succeeded);
        using (PortableDispatchInvokeResult closeRs = runtime.InvokeDispatchByName(rsHandle, caller, "Close", PortableInvokeKind.Method))
        {
            Assert.True(closeRs.Succeeded);
        }
        Assert.True(runtime.ReleaseHandle(rsHandle, caller).Succeeded);

        BrowserCloseObservation? closeObs = db.Close();
        Assert.NotNull(closeObs);
        Assert.True(closeObs!.Succeeded);
        Assert.True(closeObs.HandleCloseObserved);
        Assert.True(closeObs.LeaseReleaseObserved);
        Assert.Empty(db.Reader.CacheSession.Cache.CheckConservation().Violations);

        Assert.True(runtime.ReleaseHandle(dbHandle, caller).Succeeded);
        Assert.True(runtime.ReleaseHandle(engineHandle, caller).Succeeded);

        // T-INT-59: Previously returned actual Field.Value BSTR remains intact after cursor & database Close!
        if (retainedFirstTextResult is not null)
        {
            Assert.Equal(expectedFirstText, ReadBstr(retainedFirstTextResult.ReturnValue));
            retainedFirstTextResult.Dispose();
        }

        // Zero leaked handles, slots, routes, locks, or memory budget after Close!
        Assert.Equal(0, cohort.HandleTable.ActiveCount);
        Assert.Equal(0, cohort.HandleTable.ReservedCount);
        Assert.Equal(0, nsBackend.OpenBackendsCount);
        Assert.Equal(0, runtime.FileRoutes.ActiveCount);
        Assert.Equal(0, lockCoord.ActiveSharedCount(db.Reader.CacheSession.File.Session.Binding.CanonicalEntryKey));
        Assert.Equal(0, budget.Snapshot().CurrentLinearBytes);
        Assert.Equal(0, budget.Snapshot().CurrentHostBytes);
    }

    // ---------------------------------------------------------------------------------------------------------
    // 2. Mixed Prepared Direct + Dynamic Broker Routes + Prestaged-Only & JSPI Refusals (II-14 §§2, 4; T-PLAT-05)
    // ---------------------------------------------------------------------------------------------------------

    [Fact]
    public void WasmOpen_MixedDirectPreparedAndDynamicBroker_AndPrestagedJspiRefusals()
    {
        byte[] accdbBytes = LoadFrozenFixtureBytes(NavAccdb);
        byte[] mdbBytes = LoadFrozenFixtureBytes(RichMdb);

        BrowserMount mount = new("opfs-mixed", "https://app.example", "/opfs", mountIncarnation: 2);
        InMemoryBrowserNamespaceBackend nsBackend = new(mount);
        nsBackend.RegisterFile("work/prepared.accdb", accdbBytes, BrowserAccessRights.ReadOnly);
        nsBackend.RegisterFile("work/dynamic.mdb", mdbBytes, BrowserAccessRights.ReadOnly);

        using BrowserDynamicBrokerCohort cohort = new(mount, nsBackend);
        using BrowserDynamicRouteAcquirer acquirer = new(cohort);
        using BrowserDynamicPathRouteProvider provider = new(acquirer);

        // Prepare ONLY work/prepared.accdb on DirectPreparedHandle; leave work/dynamic.mdb unprepared!
        Assert.True(nsBackend.TryCreateDirectBackend("work/prepared.accdb", out EntryBinding? directBinding, out InMemoryBrowserBackend? directBackend, out ulong directExtent));
        BrowserFileSession directFileSession = new(directBinding!.EntryIncarnation, directBinding, BrowserFaultProfile.ConservativeConstructedModel(), directExtent);
        using BrowserPositionedFile directPosFile = BrowserPositionedFile.CreateDirect(directFileSession, directBackend!);
        using BrowserReadCacheSession directCache = new(directPosFile, PageSize, 32);
        provider.RegisterPrepared("work/prepared.accdb", directCache);

        ActiveDeploymentBinding binding = CreateBrowserBinding(defaultRoute: StorageRouteKind.DirectPreparedHandle);
        using (BrowserPortableCallerRuntime runtime = BrowserPortableCallerRuntime.TryCreateForBrowser(binding, provider).Value!)
        {
            DomainParticipantContext caller = runtime.RuntimeDomain;
            PortableObjectHandle eng = runtime.ActivateDbEngine(caller).Value;

            PortableObjectHandle directDbHandle = OpenReadOnlyViaDispatch(runtime, eng, caller, "work/prepared.accdb");
            PortableObjectHandle dynDbHandle = OpenReadOnlyViaDispatch(runtime, eng, caller, "work/dynamic.mdb");

            PortableDaoDatabase directDb = runtime.ResolveHandle<PortableDaoDatabase>(directDbHandle, caller).Value!;
            PortableDaoDatabase dynDb = runtime.ResolveHandle<PortableDaoDatabase>(dynDbHandle, caller).Value!;

            Assert.Equal(BrowserRouteKind.DirectPreparedHandle, directDb.Reader.CacheSession.File.Session.Route);
            Assert.Equal(BrowserRouteKind.BrokerOwnedHandle, dynDb.Reader.CacheSession.File.Session.Route);
            Assert.True(directDb.Reader.SnapshotMetrics().DirectReadCrossings > 0);
            Assert.Equal(0, directDb.Reader.SnapshotMetrics().BrokerReadCrossings);
            Assert.True(dynDb.Reader.SnapshotMetrics().BrokerReadCrossings > 0);
            Assert.Equal(0, dynDb.Reader.SnapshotMetrics().DirectReadCrossings);
            Assert.Equal(1, nsBackend.AcquireCallCount); // Only dynamic.mdb used broker AcquireHandle!
            Assert.Equal(1, cohort.HandleTable.ActiveCount);
            Assert.Equal(2, runtime.FileRoutes.ActiveCount);

            // Verify Seek works on prepared DB and TableDefs works on dynamic DB simultaneously.
            Assert.Contains(dynDb.VisibleTableEntries(), e => e.Name.Equals("Typed", StringComparison.OrdinalIgnoreCase));
            Assert.NotEmpty(directDb.VisibleTableEntries());

            dynDb.Close();
            directDb.Close();
            Assert.True(runtime.ReleaseHandle(dynDbHandle, caller).Succeeded);
            Assert.True(runtime.ReleaseHandle(directDbHandle, caller).Succeeded);
            Assert.True(runtime.ReleaseHandle(eng, caller).Succeeded);
            Assert.Equal(0, cohort.HandleTable.ActiveCount);
            Assert.Equal(0, runtime.FileRoutes.ActiveCount);
        }

        // Prestaged-only binding refuses unprepared dynamic name BEFORE invoking broker!
        int callsBeforePrestaged = nsBackend.AcquireCallCount;
        ActiveDeploymentBinding prestagedBinding = CreateBrowserBinding(prestagedOnly: true);
        using (BrowserPortableCallerRuntime prestagedRuntime = BrowserPortableCallerRuntime.TryCreateForBrowser(prestagedBinding, provider).Value!)
        {
            DomainParticipantContext caller = prestagedRuntime.RuntimeDomain;
            PortableObjectHandle engHandle = prestagedRuntime.ActivateDbEngine(caller).Value;
            PortableDaoDbEngine eng = prestagedRuntime.ResolveHandle<PortableDaoDbEngine>(engHandle, caller).Value!;

            PortableServiceResult<PortableDaoDatabase> refused = eng.OpenDatabase("work/dynamic.mdb", exclusive: false, readOnly: true);
            Assert.False(refused.Succeeded);
            Assert.Equal("NotImplemented.DynamicAcquisitionPrestagedOnly", refused.Failure!.Code);
            Assert.Equal(callsBeforePrestaged, nsBackend.AcquireCallCount);

            Assert.True(prestagedRuntime.ReleaseHandle(engHandle, caller).Succeeded);
        }

        // JSPI binding is explicitly refused by BrowserDynamicRouteAcquirer (T-PLAT-05, II-14 §2)!
        ActiveDeploymentBinding jspiBinding = CreateBrowserBinding(suspension: SuspensionPolicy.JspiUnqualifiedRefused);
        BrowserRouteAcquireResult jspiRes = acquirer.TryAcquireDynamic(new BrowserOpenRouteRequest(
            "work/dynamic.mdb", ReadOnly: true, Exclusive: false, Connect: "", jspiBinding, jspiBinding.CallDomain));
        Assert.False(jspiRes.Succeeded);
        Assert.Equal("NotModelled.JspiSuspension", jspiRes.Failure!.Code);
        Assert.Equal(callsBeforePrestaged, nsBackend.AcquireCallCount);
    }

    // ---------------------------------------------------------------------------------------------------------
    // 3. Quiescent Route Migration: DirectPreparedHandle <-> BrokerOwnedHandle (II-14 §5, T-PLAT-05..10, T-PLAT-19)
    // ---------------------------------------------------------------------------------------------------------

    [Fact]
    public void WasmOpen_QuiescentRouteMigration_DirectToBrokerAndBack_ValidatesContinuityAndZeroLeaks()
    {
        byte[] fixtureBytes = LoadFrozenFixtureBytes(RichAccdb);
        (string migTableName, List<NativeValue[]> expectedRows) = ReadAllNativeRows(fixtureBytes, "Typed");

        BrowserMount mount = new("opfs-mig", "https://app.example", "/opfs", mountIncarnation: 3);
        InMemoryBrowserNamespaceBackend nsBackend = new(mount);
        nsBackend.RegisterFile("work/mig.accdb", fixtureBytes, BrowserAccessRights.ReadOnly);

        using BrowserDynamicBrokerCohort cohort = new(mount, nsBackend, new BrowserDynamicCohortOptions
        {
            MailboxArenaCapacity = 1024, // Multi-chunk 4096-byte page reads over broker route after migration!
        });

        // Start on DirectPreparedHandle.
        Assert.True(nsBackend.TryCreateDirectBackend("work/mig.accdb", out EntryBinding? directBinding, out InMemoryBrowserBackend? directBackend, out ulong extent));
        BrowserFileSession fileSession = new(directBinding!.EntryIncarnation, directBinding, BrowserFaultProfile.ConservativeConstructedModel(), extent);
        using BrowserPositionedFile posFile = BrowserPositionedFile.CreateDirect(fileSession, directBackend!);
        using BrowserReadCacheSession cacheSession = new(posFile, PageSize, 4); // Small 4-frame cache so later reads miss and cross active route!

        // Read page 0 on DirectPreparedHandle.
        PinResult p0 = cacheSession.Pin(0);
        Assert.True(p0.Succeeded);
        using (p0.Pin!) { }
        Assert.True(cacheSession.Crossings.DirectReadCrossings >= 1);
        Assert.Equal(0, cacheSession.Crossings.BrokerReadCrossings);

        // Non-quiescent guards: refuse migration while a reload source or transaction relies on the old lease!
        fileSession.RegisterReloadSource(42);
        RouteMigrationResult blockedReload = BrowserDynamicRouteMigrator.MigrateDirectToBroker(cacheSession, cohort, "work/mig.accdb");
        Assert.False(blockedReload.Succeeded);
        Assert.Equal("BrowserMigration.ActiveReloadOrTransactionDependsOnLease", blockedReload.RefusalReason);
        Assert.Equal(BrowserRouteKind.DirectPreparedHandle, fileSession.Route);
        Assert.Equal(0, cohort.HandleTable.ActiveCount);
        fileSession.ReleaseReloadSource(42);

        fileSession.RegisterActiveTransaction(99);
        RouteMigrationResult blockedTxn = BrowserDynamicRouteMigrator.MigrateDirectToBroker(cacheSession, cohort, "work/mig.accdb");
        Assert.False(blockedTxn.Succeeded);
        Assert.Equal("BrowserMigration.ActiveReloadOrTransactionDependsOnLease", blockedTxn.RefusalReason);
        fileSession.ReleaseActiveTransaction(99);

        // Quiescent migration: DirectPreparedHandle -> BrokerOwnedHandle!
        RouteMigrationResult toBroker = BrowserDynamicRouteMigrator.MigrateDirectToBroker(cacheSession, cohort, "work/mig.accdb");
        Assert.True(toBroker.Succeeded, toBroker.Detail);
        Assert.Equal(BrowserRouteKind.BrokerOwnedHandle, fileSession.Route);
        Assert.True(directBackend!.IsClosed);
        Assert.Equal(1, cohort.HandleTable.ActiveCount);

        // Read full database over migrated BrokerOwnedHandle route (evicts small 4-frame cache -> genuine F-161 mailbox transfers!).
        using (BrowserDatabaseReader reader = BrowserDatabaseReader.TryOpen(cacheSession).Reader!)
        {
            using BrowserTableCursor cursor = reader.TryOpenTableCursor(migTableName).Cursor!;
            int count = 0;
            while (!cursor.Eof)
            {
                count++;
                BrowserMoveResult moved = cursor.MoveNext();
                Assert.True(moved.Succeeded, moved.Failure?.Detail);
            }
            Assert.Equal(expectedRows.Count, count);
        }
        Assert.True(cacheSession.Crossings.BrokerReadCrossings >= 4);

        // Quiescent migration back: BrokerOwnedHandle -> DirectPreparedHandle!
        RouteMigrationResult backToDirect = BrowserDynamicRouteMigrator.MigrateBrokerToDirect(
            cacheSession,
            cohort,
            _ =>
            {
                bool ok = nsBackend.TryCreateDirectBackend("work/mig.accdb", out EntryBinding? b2, out InMemoryBrowserBackend? d2, out ulong e2);
                return new BrowserDirectRouteReacquisition(ok, b2, d2, e2, ViewContinuityVerified: true);
            });
        Assert.True(backToDirect.Succeeded, backToDirect.Detail);
        Assert.Equal(BrowserRouteKind.DirectPreparedHandle, fileSession.Route);
        Assert.Equal(0, cohort.HandleTable.ActiveCount); // Old broker handle retired & closed cleanly!

        long directBefore = cacheSession.Crossings.DirectReadCrossings;
        long brokerBefore = cacheSession.Crossings.BrokerReadCrossings;
        // Cycle through 5 distinct pages (> 4-frame cache) to guarantee genuine uncached misses over DirectPreparedHandle!
        ulong totalPages = extent / PageSize;
        for (ulong pg = 0; pg < Math.Min(totalPages, 6UL); pg++)
        {
            PinResult pin = cacheSession.Pin(pg);
            Assert.True(pin.Succeeded);
            using (pin.Pin!) { }
        }
        Assert.True(cacheSession.Crossings.DirectReadCrossings > directBefore);
        Assert.Equal(brokerBefore, cacheSession.Crossings.BrokerReadCrossings);

        // Continuity failure test (T-PLAT-19): remove & recreate file (advancing EntryIncarnation) before migrating ->
        // MigrateDirectToBroker MUST reject with IdentityContinuityLost, revoke session, AND close the newly acquired broker handle (zero leaks)!
        nsBackend.SimulateRemoveAndRecreate("work/mig.accdb", fixtureBytes);
        RouteMigrationResult staleMig = BrowserDynamicRouteMigrator.MigrateDirectToBroker(cacheSession, cohort, "work/mig.accdb");
        Assert.False(staleMig.Succeeded);
        Assert.Equal("BrowserMigration.IdentityContinuityLost", staleMig.RefusalReason);
        Assert.True(fileSession.IsRevoked);
        Assert.Equal(0, cohort.HandleTable.ActiveCount); // Zero leaked handles on rejected migration!
        Assert.Equal(0, cohort.HandleTable.ReservedCount);
    }

    // ---------------------------------------------------------------------------------------------------------
    // 4. WASM-IDENTITY & F-161 Protocol Bounds (T-PLAT-07, T-PLAT-08, T-PLAT-09, T-PLAT-19)
    // ---------------------------------------------------------------------------------------------------------

    [Fact]
    public void WasmIdentityAndMailbox_RejectsUnadmittedPathsAliasesLocatorOnlyReadWriteUnsafeAndOversizedPaths()
    {
        byte[] fixtureBytes = LoadFrozenFixtureBytes(T1Accdb);

        BrowserMount mount = new("opfs-id", "https://app.example", "/opfs", mountIncarnation: 5);
        InMemoryBrowserNamespaceBackend nsBackend = new(mount);
        (string canonicalKey, _) = nsBackend.RegisterFile("work/real.accdb", fixtureBytes, BrowserAccessRights.ReadOnly);
        mount.RegisterAlias("links/alias.accdb", "work/real.accdb", BrowserAccessRights.ReadOnly);

        // Register a locator-only entry (isSameEntry without persistent incarnation proof; T-PLAT-19).
        nsBackend.RegisterFile("work/locator-only.accdb", fixtureBytes, BrowserAccessRights.ReadOnly, isSameEntryLocatorOnly: true);

        // Register an entry whose host reports prohibited readwrite-unsafe mode (II-14 §9).
        nsBackend.RegisterFile("work/unsafe.accdb", fixtureBytes, BrowserAccessRights.ReadWrite, handleModeRequested: "readwrite-unsafe", handleModeEffective: "readwrite-unsafe");

        // Admit a path in BrowserMount that does NOT exist in OPFS -> DAO 3024.
        mount.AdmitEntry("work/missing-in-opfs.accdb", BrowserAccessRights.ReadOnly);

        // Small 64-byte arena for testing oversized path refusal (T-PLAT-07) and omitted notify (T-PLAT-09).
        using BrowserDynamicBrokerCohort cohort = new(mount, nsBackend, new BrowserDynamicCohortOptions
        {
            MailboxArenaCapacity = 64,
            FaultProfile = BrowserFaultProfile.ConservativeConstructedModel("W-08.OmittedNotify") with
            {
                WaitObservationInterval = TimeSpan.FromMilliseconds(1),
            },
        });
        cohort.Mailbox.SuppressNotificationsForTest = true; // T-PLAT-09: omitted Atomics.notify covered by predicate recheck!

        using BrowserDynamicRouteAcquirer acquirer = new(cohort);
        using BrowserDynamicPathRouteProvider provider = new(acquirer);
        ActiveDeploymentBinding binding = CreateBrowserBinding(defaultRoute: StorageRouteKind.BrokerOwnedHandle);
        using BrowserPortableCallerRuntime runtime = BrowserPortableCallerRuntime.TryCreateForBrowser(binding, provider).Value!;
        DomainParticipantContext caller = runtime.RuntimeDomain;
        PortableObjectHandle engHandle = runtime.ActivateDbEngine(caller).Value;
        PortableDaoDbEngine engine = runtime.ResolveHandle<PortableDaoDbEngine>(engHandle, caller).Value!;

        // 1. Arbitrary Windows path, UNC path, and traversal escape refused BEFORE mailbox/backend (AcquireCallCount == 0).
        PortableServiceResult<PortableDaoDatabase> winPath = engine.OpenDatabase(@"C:\Users\alice\real.accdb", readOnly: true);
        Assert.False(winPath.Succeeded);
        Assert.Equal("NotModelled.UnadmittedBrowserPath", winPath.Failure!.Code);

        PortableServiceResult<PortableDaoDatabase> uncPath = engine.OpenDatabase(@"\\fileserver\share\real.accdb", readOnly: true);
        Assert.False(uncPath.Succeeded);
        Assert.Equal("NotModelled.UnadmittedBrowserPath", uncPath.Failure!.Code);

        PortableServiceResult<PortableDaoDatabase> traversal = engine.OpenDatabase("work/../secret.accdb", readOnly: true);
        Assert.False(traversal.Succeeded);
        Assert.Equal("NotModelled.BrowserPathTraversal", traversal.Failure!.Code);
        Assert.Equal(0, nsBackend.AcquireCallCount);

        // 2. Oversized path exceeding 64-byte arena rejected before publication (T-PLAT-07).
        string longPath = "work/" + new string('a', 70) + ".accdb";
        mount.AdmitEntry(longPath, BrowserAccessRights.ReadOnly);
        PortableServiceResult<PortableDaoDatabase> oversized = engine.OpenDatabase(longPath, readOnly: true);
        Assert.False(oversized.Succeeded);
        Assert.Equal("BrowserMailbox.PathExceedsArenaCapacity", oversized.Failure!.Code);
        Assert.Equal(0, nsBackend.AcquireCallCount);

        // 3. Admitted mount path absent in OPFS -> DAO 3024 (r-err-1b/missing-file) recorded in DBEngine.Errors.
        PortableServiceResult<PortableDaoDatabase> missing = engine.OpenDatabase("work/missing-in-opfs.accdb", readOnly: true);
        Assert.False(missing.Succeeded);
        Assert.Equal(PortableDaoErrorBridge.DaoHResult(3024), missing.Failure!.HResult);
        Assert.Equal(1, engine.ErrorBridge.Count);
        Assert.Equal(3024, engine.ErrorBridge.Snapshot()[0].Number);

        // 4. Locator-only entry refused with BrowserIdentity.LocatorOnlyInsufficient AND handle cleaned up (zero leaks!).
        PortableServiceResult<PortableDaoDatabase> locOnly = engine.OpenDatabase("work/locator-only.accdb", readOnly: true);
        Assert.False(locOnly.Succeeded);
        Assert.Equal("BrowserIdentity.LocatorOnlyInsufficient", locOnly.Failure!.Code);
        Assert.Equal(0, cohort.HandleTable.ActiveCount);
        Assert.Equal(0, nsBackend.OpenBackendsCount);

        // 5. Prohibited readwrite-unsafe handle mode refused with named NotModelled.ReadWriteUnsafeSelection (II-14 §9).
        PortableServiceResult<PortableDaoDatabase> unsafeRes = engine.OpenDatabase("work/unsafe.accdb", readOnly: true);
        Assert.False(unsafeRes.Succeeded);
        Assert.Equal("NotModelled.ReadWriteUnsafeSelection", unsafeRes.Failure!.Code);
        Assert.Equal(PortableHResults.E_NOTIMPL, unsafeRes.Failure.HResult);
        Assert.Equal(0, cohort.HandleTable.ActiveCount);

        // 6. Alias path resolves to canonical key and reads cleanly even with omitted Atomics.notify (T-PLAT-09, T-PLAT-19)!
        PortableServiceResult<PortableDaoDatabase> aliasOpen = engine.OpenDatabase("links/alias.accdb", readOnly: true);
        Assert.True(aliasOpen.Succeeded, aliasOpen.Failure?.Message);
        PortableDaoDatabase aliasDb = aliasOpen.Value!;
        Assert.Equal(canonicalKey, aliasDb.Reader.CacheSession.File.Session.Binding.CanonicalEntryKey);
        Assert.Equal("links/alias.accdb", aliasDb.Reader.CacheSession.File.Session.Binding.OriginalRequestedPath);

        // Competing open via canonical path while alias is held is refused by FileRoutes (single route per canonical key!).
        PortableServiceResult<PortableDaoDatabase> competing = engine.OpenDatabase("work/real.accdb", readOnly: true);
        Assert.False(competing.Succeeded);
        Assert.Equal("FileRoute.CompetingRouteActive", competing.Failure!.Code);
        Assert.Equal(1, cohort.HandleTable.ActiveCount); // Competing open released its acquired handle cleanly!

        aliasDb.Close();
        aliasDb.Release();
        Assert.True(runtime.ReleaseHandle(engHandle, caller).Succeeded);
        Assert.Equal(0, cohort.HandleTable.ActiveCount);
        Assert.Equal(0, nsBackend.OpenBackendsCount);
    }

    [Fact]
    public void WasmMailbox_DuplicateWakeIgnoredAndStaleMismatchedDoneTriggersProtocolFailure()
    {
        byte[] fixtureBytes = LoadFrozenFixtureBytes(T1Accdb);
        BrowserMount mount = new("opfs-proto", "https://app.example", "/opfs", mountIncarnation: 6);
        InMemoryBrowserNamespaceBackend nsBackend = new(mount);
        nsBackend.RegisterFile("work/t1.accdb", fixtureBytes, BrowserAccessRights.ReadOnly);

        // 1. Duplicate wake hints for the same request generation execute once (T-PLAT-08).
        using (BrowserDynamicBrokerCohort realDup = new(mount, nsBackend))
        {
            byte[] pathBytes = Encoding.UTF8.GetBytes("work/t1.accdb");
            Assert.True(realDup.Mailbox.TryAllocateNextRequestGeneration(out uint gen1));
            BrowserMailboxRequestFields req = new(gen1, realDup.SessionGeneration, 0, 0, BrowserMailboxOp.AcquireHandle, BrowserMailboxRequestOptions.ReadOnly, 0, 0, (uint)pathBytes.Length, BrowserMailbox.CurrentProtocolVersion, 0);
            Assert.True(realDup.Mailbox.TryPublishRequest(in req, pathBytes));
            Assert.True(realDup.Broker.OnBrokerWake(realDup.Mailbox, realDup.SessionGeneration, gen1));
            Assert.False(realDup.Broker.OnBrokerWake(realDup.Mailbox, realDup.SessionGeneration, gen1)); // Duplicate ignored!
            Assert.Equal(1, realDup.Broker.ClaimedRequestsCount);
            Assert.Equal(1, realDup.Broker.DuplicateWakesIgnored);
            realDup.Broker.DrainAsyncContinuations(TimeSpan.FromSeconds(5));
            Assert.Equal(BrowserMailboxState.Done, realDup.Mailbox.LoadState());
            BrowserMailboxResponseFields resp = realDup.Mailbox.ReadResponseFields();
            // F-161 bytes 72..79 echo absent input handle (0,0); bytes 120..127 hold acquired handle (slot, gen).
            Assert.Equal(0u, resp.EchoedHandleSlot);
            Assert.Equal(0u, resp.EchoedHandleGeneration);
            Assert.True((resp.ResponseFlags & BrowserMailboxResponseIndicators.ResultIsAcquiredHandle) != 0);
            Assert.NotEqual(0u, resp.AcquiredHandleSlot);
            Assert.NotEqual(0u, resp.AcquiredHandleGeneration);
            Assert.True(realDup.Mailbox.TryCallerConsumeDoneToIdle());
            // Cleanly retire the acquired handle so zero leaks remain.
            BrokerHandle acquired = new(realDup.SessionNonce, resp.AcquiredHandleSlot, resp.AcquiredHandleGeneration);
            Assert.True(realDup.HandleTable.TryRetireHandle(acquired, out BrokerHandleEntry? retired));
            retired!.Backend.Close();
        }

        // 1b. Failed wake send records Transport failure request and abandons cohort cleanly (II-14 §6, T-PLAT-08).
        using (BrowserDynamicBrokerCohort failedWakeCohort = new(mount, nsBackend, new BrowserDynamicCohortOptions
        {
            CustomWakeDispatcher = (_, _, _) => false,
        }))
        using (BrowserDynamicRouteAcquirer failedWakeAcq = new(failedWakeCohort))
        {
            ActiveDeploymentBinding wakeBinding = CreateBrowserBinding(defaultRoute: StorageRouteKind.BrokerOwnedHandle);
            Assert.Throws<BrowserCohortAbandonedException>(() =>
                failedWakeAcq.TryAcquireDynamic(new BrowserOpenRouteRequest(
                    "work/t1.accdb", ReadOnly: true, Exclusive: false, Connect: "", wakeBinding, wakeBinding.CallDomain)));
            Assert.Equal(BrowserFailureRequestReason.Transport, failedWakeCohort.Mailbox.LoadFailureRequest());
            Assert.Equal(BrowserSessionFailureState.Failed, failedWakeCohort.Mailbox.LoadSessionFailure());
            Assert.True(failedWakeCohort.Mailbox.IsRetired);
        }

        // 2. Stale/mismatched Done echo triggers Protocol failure, never clears Done to Idle, never publishes frame (T-PLAT-08).
        using BrowserDynamicBrokerCohort badCohort = new(mount, nsBackend, new BrowserDynamicCohortOptions
        {
            CustomWakeDispatcher = (mb, sessGen, reqGen) =>
            {
                // Claim the request legitimately, then publish a stale Done echoing reqGen + 99 instead of reqGen!
                Assert.True(mb.TryBrokerClaimRequested(sessGen, reqGen, out _));
                BrowserMailboxResponseFields staleResp = new(
                    EchoedRequestGeneration: reqGen + 99,
                    EchoedSessionGeneration: sessGen,
                    EchoedHandleSlot: 0,
                    EchoedHandleGeneration: 0,
                    TerminalStatus: BrowserMailboxTerminalStatus.Complete,
                    NativeCauseCode: 0,
                    RawBackendByteCount: 0,
                    ProvedPrefixBytes: 0,
                    ResponseFlags: BrowserMailboxResponseIndicators.ResultIsAcquiredHandle,
                    PossibleEffect: null,
                    OperationResultOrHandlePacked: BrowserMailbox.PackHandlePair(1, 1));
                Assert.True(mb.TryBrokerPublishDone(in staleResp, ReadOnlySpan<byte>.Empty));
                return true;
            },
        });
        using BrowserDynamicRouteAcquirer badAcquirer = new(badCohort);
        ActiveDeploymentBinding binding = CreateBrowserBinding(defaultRoute: StorageRouteKind.BrokerOwnedHandle);

        BrowserCohortAbandonedException ex = Assert.Throws<BrowserCohortAbandonedException>(() =>
            badAcquirer.TryAcquireDynamic(new BrowserOpenRouteRequest(
                "work/t1.accdb", ReadOnly: true, Exclusive: false, Connect: "", binding, binding.CallDomain)));

        Assert.Equal(BrowserFailureRequestReason.Protocol, badCohort.Mailbox.LoadFailureRequest());
        Assert.Equal(BrowserSessionFailureState.Failed, badCohort.Mailbox.LoadSessionFailure());
        Assert.Equal(BrowserMailboxState.Done, badCohort.Mailbox.LoadState()); // NEVER cleared Done to Idle!
        Assert.True(badCohort.Mailbox.IsRetired);
        Assert.NotNull(ex.Attempt);
        Assert.NotEmpty(ex.Attempt!.RejectedReceipts);
    }

    // ---------------------------------------------------------------------------------------------------------
    // 5. WASM-CANCEL (T-PLAT-11): Pre-publication, in-flight acquisition (token + UI atomic), multi-chunk read
    //    cancellation, and budget/table exhaustion — zero leaked handles/slots/routes/budget, clean subsequent open!
    // ---------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(false)] // Cancel via CancellationToken
    [InlineData(true)]  // Cancel via out-of-band UI atomic mailbox.IncrementCancellationGeneration() (II-14 §8)
    public async Task WasmCancel_InFlightDynamicAcquisition_CleansLateHandleWithZeroLeaksAndAllowsSubsequentOpen(bool cancelViaUiAtomicCell)
    {
        byte[] fixtureBytes = LoadFrozenFixtureBytes(RichAccdb);
        BrowserMount mount = new("opfs-cancel", "https://app.example", "/opfs", mountIncarnation: 7);
        InMemoryBrowserNamespaceBackend nsBackend = new(mount);
        nsBackend.RegisterFile("work/cancel.accdb", fixtureBytes, BrowserAccessRights.ReadOnly);

        TaskCompletionSource gate1 = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int callIndex = 0;
        nsBackend.OnBeforeAcquireAsync = async (_, _) =>
        {
            if (Interlocked.Increment(ref callIndex) == 1)
            {
                await gate1.Task.ConfigureAwait(false);
            }
        };

        BrowserMemoryBudget budget = CreateBudget();
        CooperatingWebLockCoordinator lockCoord = new("opfs:cancel");
        using BrowserDynamicBrokerCohort cohort = new(mount, nsBackend, new BrowserDynamicCohortOptions
        {
            MemoryBudget = budget,
            LockCoordinator = lockCoord,
            StoragePartitionId = "opfs:cancel",
        });
        using BrowserDynamicRouteAcquirer acquirer = new(cohort);
        using BrowserDynamicPathRouteProvider provider = new(acquirer);
        ActiveDeploymentBinding binding = CreateBrowserBinding(defaultRoute: StorageRouteKind.BrokerOwnedHandle);
        using BrowserPortableCallerRuntime runtime = BrowserPortableCallerRuntime.TryCreateForBrowser(binding, provider).Value!;
        DomainParticipantContext caller = runtime.RuntimeDomain;
        PortableObjectHandle engHandle = runtime.ActivateDbEngine(caller).Value;
        PortableDaoDbEngine engine = runtime.ResolveHandle<PortableDaoDbEngine>(engHandle, caller).Value!;

        using CancellationTokenSource cts = new();

        // Start in-flight dynamic open on worker thread; blocks synchronously in F-161 wait loop.
        Task<PortableServiceResult<PortableDaoDatabase>> openTask = Task.Run(() =>
            engine.OpenDatabase("work/cancel.accdb", exclusive: false, readOnly: true, cancellation: cts.Token));

        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref callIndex) == 1, TimeSpan.FromSeconds(5)));
        Assert.Equal(1, cohort.HandleTable.ReservedCount); // Slot pre-reserved before backend acquisition (II-14 §5)!

        // Trigger cancellation while acquisition is in flight!
        if (cancelViaUiAtomicCell)
        {
            cohort.Mailbox.IncrementCancellationGeneration();
        }
        else
        {
            cts.Cancel();
        }

        // Wait briefly so caller observes token cancellation if applicable, then let OPFS return a LATE handle.
        if (!cancelViaUiAtomicCell)
        {
            Assert.True(SpinWait.SpinUntil(() => cohort.Mailbox.LoadCancellationGeneration() > 0, TimeSpan.FromSeconds(5)));
        }
        gate1.SetResult();

        PortableServiceResult<PortableDaoDatabase> cancelledResult = await openTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(cancelledResult.Succeeded);
        Assert.Equal("BrowserDynamicOpen.Cancelled", cancelledResult.Failure!.Code);

        // Broker captured the late acquired handle, closed it cleanly, and released the reserved slot (II-14 §5)!
        AcquisitionAttempt attempt = Assert.Single(cohort.Broker.RecordedAcquisitions);
        Assert.True(attempt.CancellationRequested);
        Assert.True(attempt.LateHandleCaptured);
        Assert.True(attempt.CleanupCompleted);
        Assert.Equal(AcquisitionPhase.Settled, attempt.Phase);

        // ZERO leaks across handle table, reserved slots, backend handles, routes, locks, and memory budget!
        Assert.Equal(0, cohort.HandleTable.ActiveCount);
        Assert.Equal(0, cohort.HandleTable.ReservedCount);
        Assert.Equal(0, nsBackend.OpenBackendsCount);
        Assert.Equal(0, runtime.FileRoutes.ActiveCount);
        Assert.Equal(0, budget.Snapshot().CurrentLinearBytes);
        Assert.Equal(0, budget.Snapshot().CurrentHostBytes);
        Assert.Equal(BrowserMailboxState.Idle, cohort.Mailbox.LoadState());

        // Subsequent clean open MUST succeed cleanly without being poisoned by the prior cancellation!
        PortableServiceResult<PortableDaoDatabase> cleanOpen = engine.OpenDatabase("work/cancel.accdb", exclusive: false, readOnly: true);
        Assert.True(cleanOpen.Succeeded, cleanOpen.Failure?.Message);
        PortableDaoDatabase db = cleanOpen.Value!;
        Assert.Equal(1, cohort.HandleTable.ActiveCount);
        Assert.Contains(db.VisibleTableEntries(), e => e.Name.Equals("Typed", StringComparison.OrdinalIgnoreCase));

        db.Close();
        db.Release();
        Assert.True(runtime.ReleaseHandle(engHandle, caller).Succeeded);
        Assert.Equal(0, cohort.HandleTable.ActiveCount);
        Assert.Equal(0, nsBackend.OpenBackendsCount);
        Assert.Equal(0, budget.Snapshot().CurrentLinearBytes);
        Assert.Equal(0, budget.Snapshot().CurrentHostBytes);
    }

    [Fact]
    public void WasmCancel_MultiChunkReadCancellationAndBudgetAndSlotExhaustion_ZeroLeaks()
    {
        byte[] fixtureBytes = LoadFrozenFixtureBytes(BigAccdb);
        BrowserMount mount = new("opfs-cancel-read", "https://app.example", "/opfs", mountIncarnation: 8);
        InMemoryBrowserNamespaceBackend nsBackend = new(mount);
        nsBackend.RegisterFile("work/big.accdb", fixtureBytes, BrowserAccessRights.ReadOnly);

        // 1. Multi-chunk read cancellation over small 512-byte arena publishes NO partial frame and allows subsequent clean read!
        using (BrowserDynamicBrokerCohort cohort = new(mount, nsBackend, new BrowserDynamicCohortOptions
        {
            MailboxArenaCapacity = 512,
            DefaultFrameCount = 8,
        }))
        using (BrowserDynamicRouteAcquirer acquirer = new(cohort))
        {
            ActiveDeploymentBinding binding = CreateBrowserBinding(defaultRoute: StorageRouteKind.BrokerOwnedHandle);
            BrowserRouteAcquireResult acq = acquirer.TryAcquireDynamic(new BrowserOpenRouteRequest(
                "work/big.accdb", ReadOnly: true, Exclusive: false, Connect: "", binding, binding.CallDomain));
            Assert.True(acq.Succeeded);
            using BrowserOpenRouteLease lease = acq.Lease!;

            using CancellationTokenSource readCts = new();
            int chunkReads = 0;
            cohort.Broker.OnAfterClaimForTest = req =>
            {
                if (req.Operation == BrowserMailboxOp.Read && Interlocked.Increment(ref chunkReads) == 2)
                {
                    readCts.Cancel();
                }
            };

            PinResult cancelledPin = lease.CacheSession.Pin(5, cancellation: readCts.Token);
            Assert.False(cancelledPin.Succeeded);
            Assert.Equal(BrowserLoadFailureKind.Cancelled, lease.CacheSession.Source.LastFailureDetail?.FailureKind);
            Assert.Empty(lease.CacheSession.Cache.CheckConservation().Violations);

            // Reset baseline & hook -> subsequent clean read of the exact same page succeeds!
            cohort.Broker.OnAfterClaimForTest = null;
            cohort.Broker.AcknowledgeCancellationBaseline(cohort.Mailbox.LoadCancellationGeneration());
            PinResult cleanPin = lease.CacheSession.Pin(5);
            Assert.True(cleanPin.Succeeded);
            using (cleanPin.Pin!)
            {
                Assert.Equal(PageSize, cleanPin.Pin!.Bytes.Length);
            }
        }

        // 2. MemoryBudget exhaustion during dynamic open closes acquired broker handle cleanly (zero leaks, E_OUTOFMEMORY)!
        BrowserMemoryBudget tinyBudget = CreateBudget(maxLinear: 4096, maxHost: 4096 * 4); // Too small for 64 frames!
        using (BrowserDynamicBrokerCohort budgetCohort = new(mount, nsBackend, new BrowserDynamicCohortOptions
        {
            MemoryBudget = tinyBudget,
            DefaultFrameCount = 64,
        }))
        using (BrowserDynamicRouteAcquirer budgetAcq = new(budgetCohort))
        {
            ActiveDeploymentBinding binding = CreateBrowserBinding(defaultRoute: StorageRouteKind.BrokerOwnedHandle);
            BrowserRouteAcquireResult oom = budgetAcq.TryAcquireDynamic(new BrowserOpenRouteRequest(
                "work/big.accdb", ReadOnly: true, Exclusive: false, Connect: "", binding, binding.CallDomain));
            Assert.False(oom.Succeeded);
            Assert.Equal(PortableHResults.E_OUTOFMEMORY, oom.Failure!.HResult);
            Assert.Equal(0, budgetCohort.HandleTable.ActiveCount);
            Assert.Equal(0, budgetCohort.HandleTable.ReservedCount);
            Assert.Equal(0, tinyBudget.Snapshot().CurrentLinearBytes);
            Assert.Equal(0, tinyBudget.Snapshot().CurrentHostBytes);
        }

        // 3. BrokerHandleTable capacity exhaustion (MaxHandleSlots = 1) returns named refusal without leaking slot 1!
        nsBackend.RegisterFile("work/big2.accdb", fixtureBytes, BrowserAccessRights.ReadOnly);
        using (BrowserDynamicBrokerCohort capCohort = new(mount, nsBackend, new BrowserDynamicCohortOptions { MaxHandleSlots = 1 }))
        using (BrowserDynamicRouteAcquirer capAcq = new(capCohort))
        {
            ActiveDeploymentBinding binding = CreateBrowserBinding(defaultRoute: StorageRouteKind.BrokerOwnedHandle);
            BrowserRouteAcquireResult first = capAcq.TryAcquireDynamic(new BrowserOpenRouteRequest(
                "work/big.accdb", ReadOnly: true, Exclusive: false, Connect: "", binding, binding.CallDomain));
            Assert.True(first.Succeeded);
            using (first.Lease!)
            {
                BrowserRouteAcquireResult second = capAcq.TryAcquireDynamic(new BrowserOpenRouteRequest(
                    "work/big2.accdb", ReadOnly: true, Exclusive: false, Connect: "", binding, binding.CallDomain));
                Assert.False(second.Succeeded);
                Assert.Equal("BrowserHandleTable.CapacityOrQuotaExhausted", second.Failure!.Code);
                Assert.Equal(1, capCohort.HandleTable.ActiveCount);
                Assert.Equal(0, capCohort.HandleTable.ReservedCount);
            }
            Assert.Equal(0, capCohort.HandleTable.ActiveCount);
        }
    }

    // ---------------------------------------------------------------------------------------------------------
    // 6. WASM-CALLER-LOSS (T-PLAT-12):
    //    (a) Caller worker dies while holding open dynamic database/recordset/Web Lock -> broker reclaims handles,
    //        frees routes/locks/budget, quarantines mailbox, sibling cohort stays completely unwedged!
    //    (b) Caller worker dies MID-ACQUISITION -> EndSession throws BrowserCohortAbandonedException, residual
    //        attempt retains uncertainty, late OPFS handle is captured & closed with zero slot/handle leaks!
    // ---------------------------------------------------------------------------------------------------------

    [Fact]
    public void WasmCallerLoss_OpenDatabaseAndSiblingCohort_ReclaimsHandlesAndLeasesWithoutWedgingSibling()
    {
        byte[] fixtureBytes = LoadFrozenFixtureBytes(RichAccdb);
        BrowserMount mount = new("opfs-closs", "https://app.example", "/opfs", mountIncarnation: 9);
        InMemoryBrowserNamespaceBackend nsBackend = new(mount);
        (string canonicalKey, _) = nsBackend.RegisterFile("work/shared.accdb", fixtureBytes, BrowserAccessRights.ReadOnly);

        CooperatingWebLockCoordinator sharedLocks = new("opfs:caller-loss");
        BrowserMemoryBudget budget1 = CreateBudget();
        BrowserMemoryBudget budget2 = CreateBudget();

        using BrowserDynamicBrokerCohort cohort1 = new(mount, nsBackend, new BrowserDynamicCohortOptions
        {
            CallerWorkerId = "caller-worker-1",
            BrokerWorkerId = "storage-broker-1",
            MemoryBudget = budget1,
            LockCoordinator = sharedLocks,
            StoragePartitionId = "opfs:caller-loss",
        });
        using BrowserDynamicBrokerCohort siblingCohort2 = new(mount, nsBackend, new BrowserDynamicCohortOptions
        {
            CallerWorkerId = "caller-worker-2",
            BrokerWorkerId = "storage-broker-2",
            MemoryBudget = budget2,
            LockCoordinator = sharedLocks,
            StoragePartitionId = "opfs:caller-loss",
        });

        using BrowserDynamicRouteAcquirer acq1 = new(cohort1);
        using BrowserDynamicPathRouteProvider prov1 = new(acq1);
        using BrowserDynamicRouteAcquirer acq2 = new(siblingCohort2);
        using BrowserDynamicPathRouteProvider prov2 = new(acq2);

        ActiveDeploymentBinding binding1 = CreateBrowserBinding(defaultRoute: StorageRouteKind.BrokerOwnedHandle, memoryDomain: "wasm-mem-1", callDomain: "wasm-call-1");
        ActiveDeploymentBinding binding2 = CreateBrowserBinding(defaultRoute: StorageRouteKind.BrokerOwnedHandle, memoryDomain: "wasm-mem-2", callDomain: "wasm-call-2");

        using BrowserPortableCallerRuntime runtime1 = BrowserPortableCallerRuntime.TryCreateForBrowser(binding1, prov1).Value!;
        using BrowserPortableCallerRuntime runtime2 = BrowserPortableCallerRuntime.TryCreateForBrowser(binding2, prov2).Value!;

        PortableObjectHandle eng1Handle = runtime1.ActivateDbEngine(runtime1.RuntimeDomain).Value;
        PortableObjectHandle eng2Handle = runtime2.ActivateDbEngine(runtime2.RuntimeDomain).Value;
        PortableDaoDbEngine eng1 = runtime1.ResolveHandle<PortableDaoDbEngine>(eng1Handle, runtime1.RuntimeDomain).Value!;
        PortableDaoDbEngine eng2 = runtime2.ResolveHandle<PortableDaoDbEngine>(eng2Handle, runtime2.RuntimeDomain).Value!;

        // Both caller cohorts open the same mounted database concurrently (shared Web Locks)!
        PortableDaoDatabase db1 = eng1.OpenDatabase("work/shared.accdb", exclusive: false, readOnly: true).Value!;
        PortableDaoRecordset rs1 = db1.OpenRecordset("Typed", PortableDaoTypeCatalog.DbOpenTable).Value!;
        PortableDaoDatabase db2 = eng2.OpenDatabase("work/shared.accdb", exclusive: false, readOnly: true).Value!;
        PortableDaoRecordset rs2 = db2.OpenRecordset("Typed", PortableDaoTypeCatalog.DbOpenTable).Value!;

        Assert.Equal(2, sharedLocks.ActiveSharedCount(canonicalKey));
        Assert.Equal(1, cohort1.HandleTable.ActiveCount);
        Assert.Equal(1, siblingCohort2.HandleTable.ActiveCount);

        // Caller Worker 1 dies while holding db1, rs1, broker handle, FileRoute, and shared Web Lock!
        BrowserCallerLossReport lossReport = cohort1.SimulateCallerWorkerLoss("Caller worker 1 crashed holding open database.");

        Assert.Equal(BrowserFailureExitKind.EndSession, lossReport.SupervisorFailure.SelectedExit);
        Assert.True(lossReport.MailboxQuarantined);
        Assert.Equal(1, lossReport.Reclamation.ReclaimedHandlesCount);
        Assert.Equal(0, lossReport.RemainingActiveHandles);
        Assert.Equal(0, lossReport.RemainingReservedSlots);
        Assert.Empty(lossReport.Reclamation.CleanupErrors);

        // Cohort 1 objects faulted cleanly, route & Web Lock & budget drained!
        Assert.True(db1.IsFaulted);
        Assert.True(db1.IsClosed);
        Assert.True(rs1.IsFaulted);
        Assert.True(rs1.IsClosed);
        Assert.Equal(0, runtime1.FileRoutes.ActiveCount);
        Assert.Equal(0, budget1.Snapshot().CurrentLinearBytes);
        Assert.Equal(0, budget1.Snapshot().CurrentHostBytes);
        Assert.Equal(1, sharedLocks.ActiveSharedCount(canonicalKey)); // Only sibling cohort 2's lock remains!

        // Sibling Cohort 2 is completely unwedged: reads all rows cleanly, closes, and can even take Exclusive lock!
        int siblingRows = 0;
        while (true)
        {
            using PortableDispatchInvokeResult eofRes = runtime2.InvokeDispatchByName(rs2.Handle, runtime2.RuntimeDomain, "EOF", PortableInvokeKind.PropertyGet);
            Assert.True(eofRes.Succeeded);
            if (ReadBool(eofRes.ReturnValue))
            {
                break;
            }
            siblingRows++;
            using PortableDispatchInvokeResult nextRes = runtime2.InvokeDispatchByName(rs2.Handle, runtime2.RuntimeDomain, "MoveNext", PortableInvokeKind.Method);
            Assert.True(nextRes.Succeeded);
        }
        Assert.True(siblingRows > 0);

        rs2.Close();
        rs2.Release();
        db2.Close();
        db2.Release();
        Assert.Equal(0, sharedLocks.ActiveSharedCount(canonicalKey));

        // Prove cohort 1's lock did not wedge an exclusive open by sibling cohort 2!
        PortableDaoDatabase exclDb2 = eng2.OpenDatabase("work/shared.accdb", exclusive: true, readOnly: true).Value!;
        Assert.True(sharedLocks.HasExclusiveHolder(canonicalKey));
        exclDb2.Close();
        exclDb2.Release();

        rs1.Release();
        db1.Release();
        Assert.True(runtime1.ReleaseHandle(eng1Handle, runtime1.RuntimeDomain).Succeeded);
        Assert.True(runtime2.ReleaseHandle(eng2Handle, runtime2.RuntimeDomain).Succeeded);
        Assert.Equal(0, sharedLocks.ActiveSharedCount(canonicalKey));
        Assert.False(sharedLocks.HasExclusiveHolder(canonicalKey));
        Assert.Equal(0, nsBackend.OpenBackendsCount);
    }

    [Fact]
    public async Task WasmCallerLoss_MidAcquisition_RetainsResidualUncertaintySettlesLateHandleAndRecoversOnFreshCohort()
    {
        byte[] fixtureBytes = LoadFrozenFixtureBytes(T1Accdb);
        BrowserMount mount = new("opfs-closs-mid", "https://app.example", "/opfs", mountIncarnation: 10);
        InMemoryBrowserNamespaceBackend nsBackend = new(mount);
        nsBackend.RegisterFile("work/mid.accdb", fixtureBytes, BrowserAccessRights.ReadOnly);

        TaskCompletionSource midGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int hit = 0;
        nsBackend.OnBeforeAcquireAsync = async (_, _) =>
        {
            if (Interlocked.Increment(ref hit) == 1)
            {
                await midGate.Task.ConfigureAwait(false);
            }
        };

        using BrowserDynamicBrokerCohort cohort1 = new(mount, nsBackend);
        using BrowserDynamicRouteAcquirer acquirer = new(cohort1);
        ActiveDeploymentBinding binding = CreateBrowserBinding(defaultRoute: StorageRouteKind.BrokerOwnedHandle);

        Task<BrowserRouteAcquireResult> callerTask = Task.Factory.StartNew(() =>
            acquirer.TryAcquireDynamic(new BrowserOpenRouteRequest(
                "work/mid.accdb", ReadOnly: true, Exclusive: false, Connect: "", binding, binding.CallDomain)),
            TaskCreationOptions.LongRunning);

        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref hit) == 1, TimeSpan.FromSeconds(20)));
        Assert.Equal(1, cohort1.HandleTable.ReservedCount);

        // Caller dies mid-acquisition: release the late OPFS handle deterministically via the supervisor's
        // failure observer only AFTER DeclareFailure has quarantined the mailbox and transitioned the session
        // to Failed, eliminating any Task.Delay race against SimulateCallerWorkerLoss (II-14 §8, T-PLAT-12).
        using IDisposable releaseLateHandleOnFailure = cohort1.Supervisor.RegisterFailureObserver(_ => midGate.TrySetResult());

        BrowserCallerLossReport report = cohort1.SimulateCallerWorkerLoss("Caller worker terminated mid-acquisition.");

        // Caller's blocked acquisition exited via EndSession (BrowserCohortAbandonedException), never returning a handle!
        await Assert.ThrowsAsync<BrowserCohortAbandonedException>(() => callerTask.WaitAsync(TimeSpan.FromSeconds(20)));

        // Residual ownership retained uncertainty, mailbox quarantined, late handle settled & closed cleanly!
        Assert.True(report.MailboxQuarantined);
        Assert.Equal(1, report.Reclamation.LateAcquisitionsSettledCount);
        Assert.Equal(0, report.RemainingActiveHandles);
        Assert.Equal(0, report.RemainingReservedSlots);
        Assert.Equal(0, nsBackend.OpenBackendsCount);
        Assert.NotEmpty(report.Reclamation.RetainedResidualAttempts);
        Assert.Contains(report.Reclamation.RetainedResidualAttempts, a => a.OwnershipState == RequestOwnershipState.AbandonedSession && a.ArenaQuarantined);

        // Fresh replacement cohort recovers cleanly with brand-new session/mailbox incarnation!
        using BrowserDynamicBrokerCohort freshCohort = cohort1.CreateFreshReplacementCohort();
        Assert.NotEqual(cohort1.Mailbox.MailboxIncarnationId, freshCohort.Mailbox.MailboxIncarnationId);
        Assert.NotEqual(cohort1.SessionGeneration, freshCohort.SessionGeneration);
        acquirer.AttachFreshCohort(freshCohort);

        BrowserRouteAcquireResult recovered = acquirer.TryAcquireDynamic(new BrowserOpenRouteRequest(
            "work/mid.accdb", ReadOnly: true, Exclusive: false, Connect: "", binding, binding.CallDomain));
        Assert.True(recovered.Succeeded, recovered.Failure?.Message);
        recovered.Lease!.Dispose();
        Assert.Equal(0, freshCohort.HandleTable.ActiveCount);
        Assert.Equal(0, nsBackend.OpenBackendsCount);
    }

    // ---------------------------------------------------------------------------------------------------------
    // 7. WASM-BROKER-LOSS (T-PLAT-13):
    //    Broker loss on live dynamic DB/Recordset (EndSession & gated ReturnError), kill cuts + no-progress watchdog,
    //    downgrade of unproven ReturnError to EndSession, and clean recovery on a fresh cohort!
    // ---------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(false, "BrowserRead.BrokerCohortAbandoned")]
    [InlineData(true, "BrowserRead.BrokerLossReturnError")]
    public void WasmBrokerLoss_FaultsOpenDynamicDatabasesDeterministicallyAndRecoversOnFreshCohort(
        bool useQualifiedReturnError,
        string expectedFailureCode)
    {
        byte[] fixtureBytes = LoadFrozenFixtureBytes(RichMdb);
        BrowserMount mount = new("opfs-bloss", "https://app.example", "/opfs", mountIncarnation: 11);
        InMemoryBrowserNamespaceBackend nsBackend = new(mount);
        (string canonicalKey, _) = nsBackend.RegisterFile("work/bloss.mdb", fixtureBytes, BrowserAccessRights.ReadOnly);

        BrowserMemoryBudget budget = CreateBudget();
        CooperatingWebLockCoordinator lockCoord = new("opfs:bloss");
        BrowserFaultProfile faultProfile = BrowserFaultProfile.ConservativeConstructedModel("W-08.BrokerLossTest") with
        {
            SupportsReturnErrorExit = useQualifiedReturnError,
        };

        BrowserDynamicCohortOptions opts = new()
        {
            FaultProfile = faultProfile,
            MemoryBudget = budget,
            LockCoordinator = lockCoord,
            StoragePartitionId = "opfs:bloss",
        };

        using BrowserDynamicBrokerCohort cohort1 = new(mount, nsBackend, opts);
        using BrowserDynamicRouteAcquirer acquirer = new(cohort1);
        using BrowserDynamicPathRouteProvider provider = new(acquirer);
        ActiveDeploymentBinding binding = CreateBrowserBinding(defaultRoute: StorageRouteKind.BrokerOwnedHandle);
        using BrowserPortableCallerRuntime runtime = BrowserPortableCallerRuntime.TryCreateForBrowser(binding, provider).Value!;
        DomainParticipantContext caller = runtime.RuntimeDomain;
        PortableObjectHandle engHandle = runtime.ActivateDbEngine(caller).Value;
        PortableDaoDbEngine engine = runtime.ResolveHandle<PortableDaoDbEngine>(engHandle, caller).Value!;

        PortableDaoDatabase db = engine.OpenDatabase("work/bloss.mdb", exclusive: false, readOnly: true).Value!;
        PortableDaoRecordset rs = db.OpenRecordset("Typed", PortableDaoTypeCatalog.DbOpenTable).Value!;
        HostInvocationRecord outer = cohort1.Supervisor.BeginHostInvocation("DynamicBrokerScan");

        ResidualOwnerTransferProof? proof = useQualifiedReturnError
            ? new ResidualOwnerTransferProof(true, true, true, true, true)
            : null;

        SupervisorFailureRecord failure = cohort1.SimulateBrokerLoss(
            FailureObservationKind.TerminateDecision,
            "Simulated storage broker kill mid-session (WASM-BROKER-LOSS, T-PLAT-13).",
            useQualifiedReturnError ? BrowserFailureExitKind.ReturnError : BrowserFailureExitKind.EndSession,
            proof);

        // Honest failure limits: never claims proof of worker death, I/O settlement, or rollback.
        Assert.False(failure.ProvesWorkerDeath);
        Assert.False(failure.ProvesIoSettled);
        Assert.False(failure.ProvesRollback);
        Assert.Equal(HostResultGateState.ClosedByFailure, outer.GateState);

        // Open DB & Recordset faulted cleanly; FileRoutes, Web Lock, and MemoryBudget drained without wedging!
        Assert.True(db.IsFaulted);
        Assert.True(db.IsClosed);
        Assert.True(rs.IsFaulted);
        Assert.True(rs.IsClosed);
        Assert.Equal(0, runtime.FileRoutes.ActiveCount);
        Assert.Equal(0, lockCoord.ActiveSharedCount(canonicalKey));
        Assert.Equal(0, budget.Snapshot().CurrentLinearBytes);
        Assert.Equal(0, budget.Snapshot().CurrentHostBytes);

        // Subsequent operations on faulted DB/Recordset refuse cleanly by name (never guessing a DAO error number!).
        using (PortableDispatchInvokeResult postDb = runtime.InvokeDispatchByName(db.Handle, caller, "Name", PortableInvokeKind.PropertyGet))
        {
            Assert.False(postDb.Succeeded);
            Assert.Equal(expectedFailureCode, postDb.Failure!.Code);
            Assert.Null(PortableDaoErrorBridge.ExtractDaoErrorNumber(postDb.Failure.HResult));
        }
        using (PortableDispatchInvokeResult postRs = runtime.InvokeDispatchByName(rs.Handle, caller, "MoveNext", PortableInvokeKind.Method))
        {
            Assert.False(postRs.Succeeded);
            Assert.Equal(expectedFailureCode, postRs.Failure!.Code);
        }

        // Opening on the dead cohort refuses with BrowserBrokerLoss.CohortFailed (never reuses dead mailbox).
        PortableServiceResult<PortableDaoDatabase> deadOpen = engine.OpenDatabase("work/bloss.mdb", exclusive: false, readOnly: true);
        Assert.False(deadOpen.Succeeded);
        Assert.Equal("BrowserBrokerLoss.CohortFailed", deadOpen.Failure!.Code);

        // Recover cleanly on a fresh replacement cohort!
        using BrowserDynamicBrokerCohort freshCohort = cohort1.CreateFreshReplacementCohort();
        acquirer.AttachFreshCohort(freshCohort);

        PortableServiceResult<PortableDaoDatabase> recoveredOpen = engine.OpenDatabase("work/bloss.mdb", exclusive: false, readOnly: true);
        Assert.True(recoveredOpen.Succeeded, recoveredOpen.Failure?.Message);
        PortableDaoDatabase recoveredDb = recoveredOpen.Value!;
        PortableDaoRecordset recoveredRs = recoveredDb.OpenRecordset("Typed", PortableDaoTypeCatalog.DbOpenTable).Value!;
        using (PortableDispatchInvokeResult recEof = runtime.InvokeDispatchByName(recoveredRs.Handle, caller, "EOF", PortableInvokeKind.PropertyGet))
        {
            Assert.True(recEof.Succeeded);
            Assert.False(ReadBool(recEof.ReturnValue));
        }

        recoveredRs.Close();
        recoveredRs.Release();
        recoveredDb.Close();
        recoveredDb.Release();
        rs.Release();
        db.Release();
        Assert.True(runtime.ReleaseHandle(engHandle, caller).Succeeded);
        Assert.Equal(0, freshCohort.HandleTable.ActiveCount);
        Assert.Equal(0, budget.Snapshot().CurrentLinearBytes);
        Assert.Equal(0, budget.Snapshot().CurrentHostBytes);
    }

    [Fact]
    public async Task WasmBrokerLoss_KillCutMidAcquisitionWithNoProgressWatchdog_AbandonsCohortAndDowngradesUnprovenReturnError()
    {
        byte[] fixtureBytes = LoadFrozenFixtureBytes(T1Accdb);
        BrowserMount mount = new("opfs-killcut", "https://app.example", "/opfs", mountIncarnation: 12);
        InMemoryBrowserNamespaceBackend nsBackend = new(mount);
        nsBackend.RegisterFile("work/t1.accdb", fixtureBytes, BrowserAccessRights.ReadOnly);

        BrowserFaultProfile profile = BrowserFaultProfile.ConservativeConstructedModel("W-08.KillCut") with
        {
            NoProgressAllowance = TimeSpan.FromMilliseconds(30),
            SupportsReturnErrorExit = true, // Even when profile supports ReturnError, incomplete proof MUST downgrade to EndSession!
        };

        using BrowserDynamicBrokerCohort cohort = new(mount, nsBackend, new BrowserDynamicCohortOptions
        {
            FaultProfile = profile,
        });
        cohort.Broker.KillCut = BrokerKillCut.AfterClaimBeforePrimitive;

        using BrowserDynamicRouteAcquirer acquirer = new(cohort);
        ActiveDeploymentBinding binding = CreateBrowserBinding(defaultRoute: StorageRouteKind.BrokerOwnedHandle);

        // Start dynamic open on worker thread; broker dies right after claiming Requested -> Accepted.
        Task<BrowserRouteAcquireResult> openTask = Task.Run(() =>
            acquirer.TryAcquireDynamic(new BrowserOpenRouteRequest(
                "work/t1.accdb", ReadOnly: true, Exclusive: false, Connect: "", binding, binding.CallDomain)));

        Assert.True(SpinWait.SpinUntil(() => cohort.Broker.IsKilled, TimeSpan.FromSeconds(5)));

        // Supervisor evaluates no-progress availability watchdog with INCOMPLETE transfer proof -> downgrades to EndSession!
        ResidualOwnerTransferProof incompleteProof = new(true, false, true, true, true);
        NoProgressEvaluationOutcome eval = cohort.Supervisor.EvaluateNoProgress(
            TimeSpan.FromMilliseconds(50),
            BrowserFailureExitKind.ReturnError,
            incompleteProof);
        Assert.Equal(NoProgressEvaluationOutcome.FailureDeclared, eval);
        Assert.True(cohort.Supervisor.FailureRecord!.RequestedReturnErrorDowngradedToEndSession);
        Assert.Equal(BrowserFailureExitKind.EndSession, cohort.Supervisor.FailureRecord.SelectedExit);

        await Assert.ThrowsAsync<BrowserCohortAbandonedException>(() => openTask.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    // ---------------------------------------------------------------------------------------------------------
    // 8. WASM-CLOSE (T-PLAT-14) & W-08/browser-query-write Seams:
    //    Controlled close drain, ancestor/self-wait refusal, HostInvocationRecord late-reply rejection,
    //    cohort shutdown drain, and honest refusal of writable opens & SQL queries.
    // ---------------------------------------------------------------------------------------------------------

    [Fact]
    public void WasmClose_ControlledDrainAncestorRefusalLateReplyRejection_AndQueryWriteSeams()
    {
        byte[] fixtureBytes = LoadFrozenFixtureBytes(RichAccdb);
        BrowserMount mount = new("opfs-close", "https://app.example", "/opfs", mountIncarnation: 13);
        InMemoryBrowserNamespaceBackend nsBackend = new(mount);
        (string canonicalKey, _) = nsBackend.RegisterFile("work/close.accdb", fixtureBytes, BrowserAccessRights.ReadOnly);

        BrowserMemoryBudget budget = CreateBudget();
        CooperatingWebLockCoordinator lockCoord = new("opfs:close");
        using BrowserDynamicBrokerCohort cohort = new(mount, nsBackend, new BrowserDynamicCohortOptions
        {
            MemoryBudget = budget,
            LockCoordinator = lockCoord,
            StoragePartitionId = "opfs:close",
        });
        using BrowserDynamicRouteAcquirer acquirer = new(cohort);
        using BrowserDynamicPathRouteProvider provider = new(acquirer);
        ActiveDeploymentBinding binding = CreateBrowserBinding(defaultRoute: StorageRouteKind.BrokerOwnedHandle);
        using BrowserPortableCallerRuntime runtime = BrowserPortableCallerRuntime.TryCreateForBrowser(binding, provider).Value!;
        Assert.Null(runtime.QueryWriteSeam);

        DomainParticipantContext caller = runtime.RuntimeDomain;
        PortableObjectHandle engHandle = runtime.ActivateDbEngine(caller).Value;
        PortableDaoDbEngine engine = runtime.ResolveHandle<PortableDaoDbEngine>(engHandle, caller).Value!;

        // W-08/browser-query-write (stzj) honest refusal seams: writable open, CreateDatabase, SQL OpenRecordset, Execute.
        PortableServiceResult<PortableDaoDatabase> writableRefused = engine.OpenDatabase("work/close.accdb", exclusive: false, readOnly: false);
        Assert.False(writableRefused.Succeeded);
        Assert.Equal("NotImplemented.BrowserWritableOpen", writableRefused.Failure!.Code);

        using (OwnedVariant newPath = OwnedVariant.FromText("work/new.accdb"))
        using (OwnedVariant locale = OwnedVariant.FromText(";LANGID=0x0409;CP=1252;COUNTRY=0"))
        using (PortableDispatchInvokeResult createRefused = runtime.InvokeDispatchByName(
            engHandle, caller, "CreateDatabase", PortableInvokeKind.Method,
            PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(newPath), PortableDispatchArgument.FromValue(locale)])))
        {
            Assert.False(createRefused.Succeeded);
            Assert.Equal("NotImplemented.BrowserCreateDatabase", createRefused.Failure!.Code);
        }

        // Open dynamically and open multiple Recordsets (Table, Dynaset, Snapshot, ForwardOnly).
        PortableDaoDatabase db = engine.OpenDatabase("work/close.accdb", exclusive: false, readOnly: true).Value!;

        // SQL query in OpenRecordset refuses honestly as NotModelled.BrowserQueryOrWrite (not false DAO 3078)!
        PortableServiceResult<PortableDaoRecordset> sqlRsRefused = db.OpenRecordset("SELECT * FROM Typed", PortableDaoTypeCatalog.DbOpenSnapshot);
        Assert.False(sqlRsRefused.Succeeded);
        Assert.Equal("NotModelled.BrowserQueryOrWrite", sqlRsRefused.Failure!.Code);
        Assert.Equal(PortableHResults.E_NOTIMPL, sqlRsRefused.Failure.HResult);

        // Missing user tables whose names happen to begin with English words ("Table 1", "Update Log", "Select Info")
        // MUST still return DAO 3011 (explicit dbOpenTable) / DAO 3078 (omitted type), never false SQL refusals!
        PortableServiceResult<PortableDaoRecordset> missingTable1 = db.OpenRecordset("Table 1", PortableDaoTypeCatalog.DbOpenTable, typeOmitted: false);
        Assert.False(missingTable1.Succeeded);
        Assert.Equal(PortableDaoErrorBridge.DaoHResult(3011), missingTable1.Failure!.HResult);

        PortableServiceResult<PortableDaoRecordset> missingUpdateLog = db.OpenRecordset("Update Log", PortableDaoTypeCatalog.DbOpenDynaset, typeOmitted: true);
        Assert.False(missingUpdateLog.Succeeded);
        Assert.Equal(PortableDaoErrorBridge.DaoHResult(3078), missingUpdateLog.Failure!.HResult);

        PortableServiceResult<PortableDaoRecordset> missingSelectInfo = db.OpenRecordset("Select Info", PortableDaoTypeCatalog.DbOpenSnapshot, typeOmitted: false);
        Assert.False(missingSelectInfo.Succeeded);
        Assert.Equal(PortableDaoErrorBridge.DaoHResult(3078), missingSelectInfo.Failure!.HResult);

        using (OwnedVariant dmlSql = OwnedVariant.FromText("DELETE FROM Typed"))
        using (PortableDispatchInvokeResult execRefused = runtime.InvokeDispatchByName(
            db.Handle, caller, "Execute", PortableInvokeKind.Method,
            PortableDispParams.FromLogicalOrder([PortableDispatchArgument.FromValue(dmlSql)])))
        {
            Assert.False(execRefused.Succeeded);
            Assert.Equal("NotImplemented.BrowserSqlExecute", execRefused.Failure!.Code);
        }

        PortableDaoRecordset rsTable = db.OpenRecordset("Typed", PortableDaoTypeCatalog.DbOpenTable).Value!;
        PortableDaoRecordset rsDynaset = db.OpenRecordset("Typed", PortableDaoTypeCatalog.DbOpenDynaset).Value!;
        PortableDaoRecordset rsSnapshot = db.OpenRecordset("Typed", PortableDaoTypeCatalog.DbOpenSnapshot).Value!;
        PortableDaoRecordset rsFwd = db.OpenRecordset("Typed", PortableDaoTypeCatalog.DbOpenForwardOnly).Value!;
        Assert.Equal(4, db.OpenRecordsetCount);

        // II-09 / II-14 §8: Close inside VBA callback that would wait on suspended ancestor owner is REFUSED without closing DB!
        HashSet<string> suspendedAncestors = ["vba-callback-frame-1"];
        BrowserCloseObservation? refusedClose = db.Close(
            currentCallbackOwner: "vba-callback-frame-1",
            suspendedAncestorOwners: suspendedAncestors);
        Assert.NotNull(refusedClose);
        Assert.False(refusedClose!.Succeeded);
        Assert.Equal(BrowserCloseRefusal.AncestorSelfWaitRefused, refusedClose.Refusal);
        Assert.False(db.IsClosed);
        Assert.Equal(4, db.OpenRecordsetCount);

        // II-14 §8 (Gate 4 Finding #2): While a retained reload source still depends on the lease,
        // Close() refuses with ReloadSourcesStillActive and MUST keep FileRoutes, Web Lock, and broker handle alive!
        db.Reader.CacheSession.File.Session.RegisterReloadSource(777);
        BrowserCloseObservation? reloadRefused = db.Close();
        Assert.NotNull(reloadRefused);
        Assert.False(reloadRefused!.Succeeded);
        Assert.Equal(BrowserCloseRefusal.ReloadSourcesStillActive, reloadRefused.Refusal);
        Assert.False(db.IsClosed);
        Assert.Equal(1, runtime.FileRoutes.ActiveCount);
        Assert.Equal(1, lockCoord.ActiveSharedCount(canonicalKey));
        Assert.Equal(1, cohort.HandleTable.ActiveCount);
        db.Reader.CacheSession.File.Session.ReleaseReloadSource(777);

        // Normal controlled Close drains remaining resources, closes F-161 broker handle, releases Web Lock & budget!
        BrowserCloseObservation? closeObs = db.Close(uiReplyDiscarded: true);
        Assert.NotNull(closeObs);
        Assert.True(closeObs!.Succeeded);
        Assert.True(closeObs.NewAdmissionStopped);
        Assert.True(closeObs.AcceptedRequestsDrained);
        Assert.True(closeObs.HandleCloseObserved);
        Assert.True(closeObs.LeaseReleaseObserved);
        Assert.True(closeObs.DiscardedUiReplyObserved);

        Assert.True(rsTable.IsClosed);
        Assert.True(rsDynaset.IsClosed);
        Assert.True(rsSnapshot.IsClosed);
        Assert.True(rsFwd.IsClosed);
        Assert.Empty(db.Reader.CacheSession.Cache.CheckConservation().Violations);

        // T-PLAT-14: HostInvocationRecord rejects late success after failure/timeout and forbids automatic replay!
        HostInvocationRecord inv = cohort.Supervisor.BeginHostInvocation("UiTimedOutOpen");
        Assert.True(inv.CloseByFailure("UI timeout before reply delivery.", hasUncertainEffects: true));
        Assert.False(inv.TryDeliverSuccess("stale-late-result"));
        Assert.Equal(1, inv.RejectedLateSuccessCount);
        Assert.False(inv.AutomaticReplayPermitted);

        rsTable.Release();
        rsDynaset.Release();
        rsSnapshot.Release();
        rsFwd.Release();
        db.Release();
        Assert.True(runtime.ReleaseHandle(engHandle, caller).Succeeded);

        // Controlled cohort shutdown verifies 0 active handles, 0 reserved slots, 0 tracked leases, 0 budget, 0 locks!
        BrowserCohortShutdownReport shutdown = cohort.ExecuteControlledShutdown();
        Assert.True(shutdown.Succeeded);
        Assert.Equal(0, shutdown.RemainingActiveHandles);
        Assert.Equal(0, shutdown.RemainingReservedSlots);
        Assert.Equal(0, shutdown.RemainingTrackedLeases);
        Assert.Equal(0, runtime.FileRoutes.ActiveCount);
        Assert.Equal(0, lockCoord.ActiveSharedCount(canonicalKey));
        Assert.Equal(0, nsBackend.OpenBackendsCount);
        Assert.Equal(0, budget.Snapshot().CurrentLinearBytes);
        Assert.Equal(0, budget.Snapshot().CurrentHostBytes);
    }

    // ---------------------------------------------------------------------------------------------------------
    // 9. T-PLAT-06 / T-PLAT-10 / T-PLAT-11: Bounded dynamic spill-backing growth via F-161 broker mailbox,
    //    conservative vs qualified short-write receipts, and quota-exhaustion possible-effect evidence.
    // ---------------------------------------------------------------------------------------------------------

    [Fact]
    public void WasmOpen_DynamicSpillBackingPoolGrowthAndBoundedPoolLimit_ViaF161BrokerMailbox()
    {
        BrowserMount mount = new("opfs-spill", "https://app.example", "/opfs", mountIncarnation: 14, allowsDynamicAcquisition: true, allowsCreate: true);
        InMemoryBrowserNamespaceBackend nsBackend = new(mount);

        using BrowserDynamicBrokerCohort cohort = new(mount, nsBackend, new BrowserDynamicCohortOptions
        {
            MailboxArenaCapacity = 1024, // Multi-chunk 4096-byte spill writes & reads over F-161 mailbox!
        });

        // 1 pre-prepared direct spill backing, bounded pool limit = 2 (at most 1 dynamic broker growth!).
        InMemoryBrowserBackend preparedRaw = new("spill-direct-0", modeRequested: "readwrite");
        EntryBinding prepBinding = new("opfs-spill:14/spill/prep0.tmp", "spill/prep0.tmp", 1, BrowserRouteKind.DirectPreparedHandle, BrowserAccessRights.ReadWrite, BrowserAdmissionProfile.ExclusiveDirect);
        BrowserFileSession prepSession = new(1, prepBinding, BrowserFaultProfile.ConservativeConstructedModel(), 0);
        using BrowserPositionedFile preparedSpill = BrowserPositionedFile.CreateDirect(prepSession, preparedRaw);

        List<BrowserPositionedFile> grownFiles = [];
        BrowserSpillBackingPool pool = new(
            preparedBacking: [preparedSpill],
            maxTotalBackings: 2,
            brokerGrowthAllocator: slotIdx =>
            {
                string spillPath = $"spill/dynamic-{slotIdx}.tmp";
                byte[] pathBytes = Encoding.UTF8.GetBytes(spillPath);
                return cohort.ExecuteMailboxExclusive(() =>
                {
                    BrowserTransferResult acq = cohort.TransferClient.ExecuteSingleRequest(
                        BrowserMailboxOp.AcquireHandle,
                        BrokerHandle.Absent,
                        cohort.Mount.MountIncarnation,
                        spillPath,
                        0,
                        0,
                        pathBytes,
                        Span<byte>.Empty,
                        BrowserMailboxRequestOptions.CreateIfAbsent | BrowserMailboxRequestOptions.ExclusiveCreate);
                    if (acq.OutcomeKind != BrowserTransferOutcomeKind.Completed || acq.AcquiredHandle is not { IsAbsent: false } handle)
                    {
                        return null;
                    }
                    if (!cohort.HandleTable.TryGetEntryBinding(handle, out EntryBinding? binding) || binding is null)
                    {
                        return null;
                    }
                    BrowserFileSession session = new(binding.EntryIncarnation, binding, cohort.FaultProfile, 0);
                    BrowserPositionedFile file = BrowserPositionedFile.CreateBrokered(session, cohort.TransferClient, handle, cohort.Mailbox.ArenaCapacity);
                    grownFiles.Add(file);
                    return file;
                });
            });

        // 1st acquisition uses pre-prepared direct spill backing.
        BrowserSpillBackingResult first = pool.AcquireBacking();
        Assert.True(first.Succeeded);
        Assert.False(first.GrewDynamicallyViaBroker);
        Assert.Same(preparedSpill, first.BackingFile);

        // 2nd acquisition dynamically grows via F-161 broker mailbox (T-PLAT-06)!
        BrowserSpillBackingResult second = pool.AcquireBacking();
        Assert.True(second.Succeeded, second.Detail);
        Assert.True(second.GrewDynamicallyViaBroker);
        Assert.NotNull(second.BackingFile);
        Assert.Equal(1, cohort.HandleTable.ActiveCount);

        // Write and read back a 4096-byte page across the 1024-byte bounded arena (4 chunks each way!).
        byte[] payload = new byte[PageSize];
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)((i * 31 + 7) & 0xFF);
        }
        TransferReceipt writeReceipt = second.BackingFile!.WriteAt(0, payload);
        Assert.Equal(TransferStatus.Complete, writeReceipt.Status);
        Assert.Equal((ulong)PageSize, writeReceipt.ProvenPrefixBytes);

        byte[] readBack = new byte[PageSize];
        TransferReceipt readReceipt = second.BackingFile.ReadAt(0, readBack);
        Assert.Equal(TransferStatus.Complete, readReceipt.Status);
        Assert.Equal(payload, readBack);

        // 3rd acquisition exceeds maxTotalBackings -> truthful bounded refusal (no unbounded buffer or main-file spill)!
        BrowserSpillBackingResult third = pool.AcquireBacking();
        Assert.False(third.Succeeded);
        Assert.Equal("BrowserSpill.PoolLimitExhausted", third.RefusalReason);

        foreach (BrowserPositionedFile f in grownFiles)
        {
            f.Dispose();
        }
        Assert.Equal(0, cohort.HandleTable.ActiveCount);
        Assert.Equal(0, nsBackend.OpenBackendsCount);
    }

    // ---------------------------------------------------------------------------------------------------------
    // 10. T-PLAT-08: Mailbox request-generation exhaustion retires cohort without wraparound; fresh cohort recovers.
    // ---------------------------------------------------------------------------------------------------------

    [Fact]
    public void WasmMailbox_RequestGenerationExhaustion_RetiresWithoutWraparoundAndFreshCohortRecovers()
    {
        byte[] fixtureBytes = LoadFrozenFixtureBytes(T1Accdb);
        BrowserMount mount = new("opfs-gen", "https://app.example", "/opfs", mountIncarnation: 15);
        InMemoryBrowserNamespaceBackend nsBackend = new(mount);
        nsBackend.RegisterFile("work/gen.accdb", fixtureBytes, BrowserAccessRights.ReadOnly);

        // Tiny MaxRequestGeneration = 2 (enough for 1 AcquireHandle + 1 GetExtent, then exhausted!).
        using BrowserDynamicBrokerCohort cohort1 = new(mount, nsBackend, new BrowserDynamicCohortOptions
        {
            MaxRequestGeneration = 2,
        });
        using BrowserDynamicRouteAcquirer acquirer = new(cohort1);
        ActiveDeploymentBinding binding = CreateBrowserBinding(defaultRoute: StorageRouteKind.BrokerOwnedHandle);

        BrowserRouteAcquireResult first = acquirer.TryAcquireDynamic(new BrowserOpenRouteRequest(
            "work/gen.accdb", ReadOnly: true, Exclusive: false, Connect: "", binding, binding.CallDomain));
        Assert.True(first.Succeeded);
        first.Lease!.Dispose(); // CloseHandle hits exhausted generation -> retires mailbox cleanly!
        Assert.True(cohort1.Mailbox.IsRetired);

        // Second open on retired cohort MUST refuse with BrowserMailbox.RetiredRequiresFreshSession (never wraps to gen 1!).
        BrowserRouteAcquireResult exhausted = acquirer.TryAcquireDynamic(new BrowserOpenRouteRequest(
            "work/gen.accdb", ReadOnly: true, Exclusive: false, Connect: "", binding, binding.CallDomain));
        Assert.False(exhausted.Succeeded);
        Assert.Equal("BrowserMailbox.RetiredRequiresFreshSession", exhausted.Failure!.Code);

        // Reclaim any handle left open because CloseHandle couldn't allocate a generation on the retired mailbox.
        BrowserCallerLossReclamationReport cleanup = cohort1.Broker.ReclaimOrphanedHandlesAfterCallerLoss();
        Assert.Equal(0, cleanup.RemainingActiveHandles);

        // Fresh cohort with normal generation budget succeeds immediately!
        using BrowserDynamicBrokerCohort freshCohort = cohort1.CreateFreshReplacementCohort(new BrowserDynamicCohortOptions
        {
            MaxRequestGeneration = uint.MaxValue - 1,
        });
        acquirer.AttachFreshCohort(freshCohort);
        BrowserRouteAcquireResult recovered = acquirer.TryAcquireDynamic(new BrowserOpenRouteRequest(
            "work/gen.accdb", ReadOnly: true, Exclusive: false, Connect: "", binding, binding.CallDomain));
        Assert.True(recovered.Succeeded, recovered.Failure?.Message);
        recovered.Lease!.Dispose();
        Assert.Equal(0, freshCohort.HandleTable.ActiveCount);
        Assert.Equal(0, nsBackend.OpenBackendsCount);
    }

    // ---------------------------------------------------------------------------------------------------------
    // 11. Composition: CooperatingBrowserRouteProvider + BrowserDynamicRouteAcquirer + CooperatingBrowserReaderAdmissionPolicy
    // ---------------------------------------------------------------------------------------------------------

    [Fact]
    public void WasmOpen_ComposesWithCooperatingBrowserRouteProviderAndReaderAdmissionPolicy()
    {
        byte[] fixtureBytes = LoadFrozenFixtureBytes(RichAccdb);
        BrowserMount mount = new("opfs-coop-dyn", "https://app.example", "/opfs", mountIncarnation: 16);
        InMemoryBrowserNamespaceBackend nsBackend = new(mount);
        (string canonicalKey, _) = nsBackend.RegisterFile(
            "work/coop.accdb",
            fixtureBytes,
            BrowserAccessRights.ReadOnly,
            admissionProfile: BrowserAdmissionProfile.CooperatingReaderFallback);

        CooperatingWebLockCoordinator lockCoord = new("opfs:coop-dyn");
        BrowserMemoryBudget budget = CreateBudget();

        // AcquireCohortWebLock = false because CooperatingBrowserReaderAdmissionPolicy owns Web Locks here.
        using BrowserDynamicBrokerCohort cohort = new(mount, nsBackend, new BrowserDynamicCohortOptions
        {
            MemoryBudget = budget,
            LockCoordinator = lockCoord,
            AcquireCohortWebLock = false,
            StoragePartitionId = "opfs:coop-dyn",
        });
        using BrowserDynamicRouteAcquirer acquirer = new(cohort);
        using CooperatingBrowserRouteProvider routeProvider = new(mount, acquirer);

        using CooperatingBrowserReaderAdmissionPolicy readerPolicy = new(
            lockCoord,
            cohort.FaultProfile,
            new CooperatingBrowserReaderPolicyOptions
            {
                StoragePartitionId = "opfs:coop-dyn",
                LiveIncarnationProvider = key => nsBackend.TryGetLiveIncarnation(key, out ulong inc) ? inc : 0,
                SupervisorProvider = _ => cohort.Supervisor,
            });

        ActiveDeploymentBinding binding = CreateBrowserBinding(defaultRoute: StorageRouteKind.BrokerOwnedHandle);
        using BrowserPortableCallerRuntime runtime = BrowserPortableCallerRuntime.TryCreateForBrowser(
            binding,
            routeProvider,
            readerAdmissionPolicy: readerPolicy).Value!;

        DomainParticipantContext caller = runtime.RuntimeDomain;
        PortableObjectHandle engHandle = runtime.ActivateDbEngine(caller).Value;
        PortableDaoDbEngine engine = runtime.ResolveHandle<PortableDaoDbEngine>(engHandle, caller).Value!;

        // Open unprepared mounted file dynamically THROUGH CooperatingBrowserRouteProvider + CooperatingBrowserReaderAdmissionPolicy!
        PortableServiceResult<PortableDaoDatabase> open1 = engine.OpenDatabase("work/coop.accdb", exclusive: false, readOnly: true);
        Assert.True(open1.Succeeded, open1.Failure?.Message);
        PortableDaoDatabase db1 = open1.Value!;

        Assert.Equal(1, readerPolicy.ActiveReaderCount(canonicalKey));
        Assert.Equal(1, lockCoord.ActiveSharedCount(canonicalKey));
        Assert.Equal(1, cohort.HandleTable.ActiveCount);

        // Concurrent host mutator is excluded while dynamic cooperating reader holds shared lock!
        CooperatingLockGrantResult writerDenied = lockCoord.TryAcquire(
            "opfs:coop-dyn",
            canonicalKey,
            "host-writer-1",
            CooperatingLockMode.Exclusive,
            CooperatingHostOperation.WriterSession);
        Assert.False(writerDenied.Granted);

        db1.Close();
        db1.Release();
        Assert.True(runtime.ReleaseHandle(engHandle, caller).Succeeded);

        // After close, reader policy, Web Lock, broker handle, FileRoutes, and budget are all cleanly released!
        Assert.Equal(0, readerPolicy.ActiveReaderCount(canonicalKey));
        Assert.Equal(0, lockCoord.ActiveSharedCount(canonicalKey));
        Assert.Equal(0, cohort.HandleTable.ActiveCount);
        Assert.Equal(0, runtime.FileRoutes.ActiveCount);
        Assert.Equal(0, nsBackend.OpenBackendsCount);
        Assert.Equal(0, budget.Snapshot().CurrentLinearBytes);
        Assert.Equal(0, budget.Snapshot().CurrentHostBytes);
    }

    // ---------------------------------------------------------------------------------------------------------
    // 12. T-PLAT-10 / T-PLAT-11 & ReadWrite Route Migration over F-161 Dynamic Broker
    // ---------------------------------------------------------------------------------------------------------

    [Fact]
    public void WasmMailbox_ReadWriteMigrationAndShortWriteQuotaEvidence_OverDynamicBroker()
    {
        byte[] seedBytes = new byte[PageSize * 2];
        for (int i = 0; i < seedBytes.Length; i++)
        {
            seedBytes[i] = (byte)(i & 0xFF);
        }

        BrowserMount mount = new("opfs-rw", "https://app.example", "/opfs", mountIncarnation: 17);
        InMemoryBrowserNamespaceBackend nsBackend = new(mount);
        nsBackend.RegisterFile("work/rw.accdb", seedBytes, BrowserAccessRights.ReadWrite);

        // 1. ReadWrite DirectPreparedHandle -> BrokerOwnedHandle migration preserves ReadWrite rights (Gate 4 Finding #4)!
        using BrowserDynamicBrokerCohort rwCohort = new(mount, nsBackend, new BrowserDynamicCohortOptions
        {
            MailboxArenaCapacity = 4096,
        });
        Assert.True(nsBackend.TryCreateDirectBackend("work/rw.accdb", out EntryBinding? rwBinding, out InMemoryBrowserBackend? rwDirect, out ulong rwExtent));
        BrowserFileSession rwSession = new(rwBinding!.EntryIncarnation, rwBinding, rwCohort.FaultProfile, rwExtent);
        using BrowserPositionedFile rwFile = BrowserPositionedFile.CreateDirect(rwSession, rwDirect!);
        using BrowserReadCacheSession rwCache = new(rwFile, PageSize, 4);

        RouteMigrationResult mig = BrowserDynamicRouteMigrator.MigrateDirectToBroker(rwCache, rwCohort, "work/rw.accdb");
        Assert.True(mig.Succeeded, mig.Detail);
        Assert.Equal(BrowserRouteKind.BrokerOwnedHandle, rwSession.Route);
        Assert.Equal(BrowserAccessRights.ReadWrite, rwSession.EffectiveRights);
        Assert.Equal(1, rwCohort.HandleTable.ActiveCount);

        // 2. T-PLAT-10 (conservative short write) & T-PLAT-11 (quota exhaustion possible-effect evidence) over F-161 mailbox!
        BrokerHandle brokerHandle = rwFile.CurrentBrokerHandle;
        Assert.True(rwCohort.HandleTable.TryAcquireReference(brokerHandle, out BrokerHandleEntry? handleEntry));
        try
        {
            InMemoryBrowserBackend brokerBackend = (InMemoryBrowserBackend)handleEntry!.Backend;
            // Conservative profile: 1536-byte short write leaves ProvenPrefixBytes == 0 and PossibleEffect == [0x1000, 0x2000).
            brokerBackend.WriteFaultHook = (_, _) => BrowserPrimitiveResult.OkTransfer(1536, (ulong)seedBytes.Length);
            byte[] pageImage = new byte[PageSize];
            TransferReceipt shortWrite = rwFile.WriteAt(PageSize, pageImage);
            Assert.Equal(TransferStatus.Failed, shortWrite.Status);
            Assert.Equal(1536UL, shortWrite.BackendReportedCount);
            Assert.Equal(0UL, shortWrite.ProvenPrefixBytes);
            Assert.Equal(new ByteRange(PageSize, PageSize * 2), shortWrite.PossibleEffect);

            // QuotaExceededError on write retains cause and PossibleEffect (T-PLAT-11).
            brokerBackend.WriteFaultHook = (_, _) => BrowserPrimitiveResult.Failure(
                BrowserReceiptTranslator.CauseQuotaExceeded,
                "QuotaExceededError",
                "OPFS quota exhausted during dynamic broker write.");
            TransferReceipt quotaWrite = rwFile.WriteAt(PageSize, pageImage);
            Assert.Equal(TransferStatus.Failed, quotaWrite.Status);
            Assert.Equal(BrowserReceiptTranslator.CauseQuotaExceeded, quotaWrite.NativeError);
            Assert.Equal(new ByteRange(PageSize, PageSize * 2), quotaWrite.PossibleEffect);

            brokerBackend.WriteFaultHook = null;
        }
        finally
        {
            rwCohort.HandleTable.ReleaseReference(handleEntry!);
        }

        // Disposing externally migrated BrowserPositionedFile serializes CloseHandle via targetCohort.SharedMailboxGate!
        rwCache.Dispose();
        rwFile.Dispose();
        Assert.Equal(0, rwCohort.HandleTable.ActiveCount);
        Assert.Equal(0, nsBackend.OpenBackendsCount);
    }

    [Fact]
    public async Task WasmCallerLoss_MidAcquisition_TracksPendingContinuationBeforeDispatchAsyncReturns()
    {
        // Regression test for flk-bdp (II-14 §8, T-PLAT-12): BrowserStorageBroker.StartAsyncAcquisition must register
        // its pending continuation BEFORE invoking WorkDispatcher.DispatchAsync so ReclaimOrphanedHandlesAfterCallerLoss
        // cannot snapshot zero pending continuations while InlineBrowserWorkDispatcher is still inside AcquireEntryAsync.
        byte[] fixtureBytes = LoadFrozenFixtureBytes(T1Accdb);
        BrowserMount mount = new("opfs-closs-prereg", "https://app.example", "/opfs", mountIncarnation: 10);
        InMemoryBrowserNamespaceBackend nsBackend = new(mount);
        nsBackend.RegisterFile("work/prereg.accdb", fixtureBytes, BrowserAccessRights.ReadOnly);

        using ManualResetEventSlim enteredBeforeDispatchReturned = new(false);
        using ManualResetEventSlim allowDispatchReturn = new(false);
        TaskCompletionSource midGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        nsBackend.OnBeforeAcquireAsync = (_, _) =>
        {
            enteredBeforeDispatchReturned.Set();
            Assert.True(allowDispatchReturn.Wait(TimeSpan.FromSeconds(20)));
            return midGate.Task;
        };

        using BrowserDynamicBrokerCohort cohort = new(mount, nsBackend);
        using BrowserDynamicRouteAcquirer acquirer = new(cohort);
        ActiveDeploymentBinding binding = CreateBrowserBinding(defaultRoute: StorageRouteKind.BrokerOwnedHandle);

        Task<BrowserRouteAcquireResult> callerTask = Task.Factory.StartNew(() =>
            acquirer.TryAcquireDynamic(new BrowserOpenRouteRequest(
                "work/prereg.accdb", ReadOnly: true, Exclusive: false, Connect: "", binding, binding.CallDomain)),
            TaskCreationOptions.LongRunning);

        try
        {
            // Freeze execution inside OnBeforeAcquireAsync BEFORE WorkDispatcher.DispatchAsync returns.
            Assert.True(enteredBeforeDispatchReturned.Wait(TimeSpan.FromSeconds(20)));
            Assert.Equal(1, cohort.HandleTable.ReservedCount);

            _ = cohort.Supervisor.DeclareFailure(
                FailureObservationKind.WorkerError,
                "Caller worker lost before DispatchAsync returned.",
                BrowserFailureExitKind.EndSession);

            // Even while DispatchAsync has not returned yet, reclamation MUST already see the pending continuation.
            using CancellationTokenSource preCancelled = new();
            preCancelled.Cancel();
            BrowserCallerLossReclamationReport beforeReturn =
                await cohort.Broker.ReclaimOrphanedHandlesAfterCallerLossAsync(preCancelled.Token);
            Assert.False(beforeReturn.DrainCompletedWithinTimeout);
            Assert.True(beforeReturn.MailboxQuarantined);
        }
        finally
        {
            allowDispatchReturn.Set();
            midGate.TrySetResult();
        }

        // Once the late acquisition finishes, reclamation drains and settles the late handle with zero leaks.
        BrowserCallerLossReclamationReport settled = await cohort.Broker.ReclaimOrphanedHandlesAfterCallerLossAsync();
        await Assert.ThrowsAsync<BrowserCohortAbandonedException>(() => callerTask.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.True(settled.DrainCompletedWithinTimeout);
        Assert.Equal(1, settled.LateAcquisitionsSettledCount);
        Assert.Equal(0, settled.RemainingActiveHandles);
        Assert.Equal(0, settled.RemainingReservedSlots);
        Assert.Equal(0, nsBackend.OpenBackendsCount);
    }
}
