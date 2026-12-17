using System.Buffers.Binary;
using CalcDb.Catalog;
using CalcDb.Format;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;

namespace CalcDb.Isam.Tests;

/// <summary>
/// Wave 131 Track 2 ISAM and Catalog safety regression tests:
/// <list type="bullet">
///   <item><c>BUG-REV-002</c> (<c>II-09 §28</c>, <c>F-78</c>, <c>R-LOCK-4</c>):
///   <see cref="SharedWriteCoordinator.PreparePublicationProgram"/> (<c>AcquireExternalRoles</c>) maps external native
///   contention to DAO <c>3260</c> (<see cref="ExternalLockGranularity.PageMode"/>) or <c>3218</c>
///   (<see cref="ExternalLockGranularity.RowMode"/>), maps <see cref="NativeRangeOutcome.Aborted"/> to a cancellation
///   failure without fabricating a DAO error code, maps non-contention Win32/OS/network failures (such as
///   <c>ERROR_INVALID_HANDLE = 6</c> or SMB error <c>59</c>) to typed <c>NotModelled.NativeLockFailure:&lt;win32&gt;</c>
///   refusals instead of leaking raw Win32 numbers as DAO errors, and preserves DAO <c>3035</c> on lock budget exhaustion.</item>
///   <item><c>BUG-REV-027</c> (<c>II-06</c>, <c>R-CAT-1</c>, <c>R-FMT-2</c>):
///   <see cref="SchemaWriter"/> propagates <see cref="PhysicalChange"/> metadata (<c>ReleasedAtClose</c>,
///   <c>AllocatedGlobalMapPages</c>, <c>BaseExtentPages</c>, reserved-extent fields) through <c>Work.Take</c>, returns
///   updated file extent from growing <see cref="SchemaWriter.RenameTable"/> and
///   <see cref="SchemaWriter.RenameQueryDef"/>, and retains emptied <c>MSysACEs</c> data pages in
///   <c>ReleasedAtClose</c> on <see cref="SchemaWriter.DropTable"/>.</item>
/// </list>
/// </summary>
public sealed class Wave131IsamCatalogSafetyTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly LockerId LockerA = new(201);
    private static readonly LockerId LockerB = new(202);
    private static readonly DateTime FixedTimestamp = new(2026, 12, 17, 12, 0, 0, DateTimeKind.Unspecified);
    private static readonly ulong FixedTimestampBits = (ulong)BitConverter.DoubleToInt64Bits(FixedTimestamp.ToOADate());

    private sealed class ImmediateScheduler : ILockScheduler
    {
        public void Wait(LockerId waiter, LockConflict conflict, TimeSpan delay) { }
    }

    private sealed class MemorySession : IPublicationTarget, IDisposable
    {
        public MemoryDatabaseFile File { get; }
        public PageCache Cache { get; }
        public TransactionCoordinator Workspace { get; }
        public ulong Pages { get; set; }

        public MemorySession(byte[] startBytes)
        {
            File = new MemoryDatabaseFile([.. startBytes], D.PageSize);
            Cache = new PageCache(File, File.Incarnation, D.PageSize, 512);
            Pages = File.PageCount;
            Workspace = new TransactionCoordinator(new LockerId(1))
            {
                Publisher = this,
                Clock = static () => TimeSpan.Zero,
            };
        }

        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            failure = null;
            return File;
        }

        public SchemaWriter Writer()
        {
            Pages = Math.Max(Pages, Math.Max(File.PageCount, Cache.KnownExtentPages));
            CatalogSnapshot cat = CatalogBootstrap.Open(Cache, D, Pages, out _, readProperties: false)!;
            return new SchemaWriter(Cache, D, cat, Pages, NewDatabaseRequest.GeneralLegacySort);
        }

        public CatalogSnapshot OpenCatalog(bool readProperties = false)
        {
            Pages = Math.Max(Pages, Math.Max(File.PageCount, Cache.KnownExtentPages));
            return CatalogBootstrap.Open(Cache, D, Pages, out _, readProperties: readProperties)!;
        }

        public void Dispose() => File.Dispose();
    }

    private sealed class OutcomeScriptingNativeAdapter(Func<NativeRangeRequest, NativeRangeAcquireResult> acquire) : INativeRangeAdapter
    {
        public NativeRangeAcquireResult Acquire(NativeRangeRequest request, string? canonicalAliasGroup = null, CancellationToken cancellation = default)
        {
            NativeRangeAcquireResult res = acquire(request);
            request.Outcome = res.Outcome;
            request.FailureError = res.NativeError;
            request.FailureDetail = res.FailureDetail;
            return res;
        }

        public NativeRangeReleaseResult Release(NativeGrant grant) => new(true, NativeGrantReleaseState.Released);
    }

    private static NativeSharingProfile CreateQualifiedProfile(string effectiveObservedSetting = "PageMode")
    {
        var qualified = new NativeRecipePolicyStatus("Qualified", true, ["evidence/r-q71-rlock4/write-fail-cancel-vs-close-release"]);
        return new NativeSharingProfile
        {
            EngineAndFileContext = new NativeEngineAndFileContext("ACE16", "ACCDB", effectiveObservedSetting),
            ActiveOpenMode = NativeOpenMode.SharedReadWrite,
            ProfileGeneration = 1,
            RequestedPublicSetting = "dbPessimistic",
            EffectiveObservedSetting = effectiveObservedSetting,
            ResourceRecipes =
            [
                new NativeResourceRecipe
                {
                    Role = NativeIntentRole.ReadTopology,
                    CanonicalAliasGroup = "read-topology",
                    NativeHandleRole = NativeResourceNamespace.DatabaseFile,
                    OrderRank = 1,
                    OffsetAndLengthRuleDescription = "read-slot",
                    OffsetAndLengthRule = t => (0x10000000UL + t.PageNumber, 1UL),
                    Mode = NativeLockMode.Shared,
                    SupportingCaptureIds = ["evidence/r-lock-3-4-txn/read-refresh-ladder"],
                    QualifiedEnvironment = "ACE16-Constructed",
                },
                new NativeResourceRecipe
                {
                    Role = NativeIntentRole.EditOwner,
                    CanonicalAliasGroup = "edit-owner",
                    NativeHandleRole = NativeResourceNamespace.DatabaseFile,
                    OrderRank = 2,
                    OffsetAndLengthRuleDescription = "page-edit",
                    OffsetAndLengthRule = t => (0x20000000UL + t.PageNumber, 1UL),
                    Mode = NativeLockMode.Exclusive,
                    SupportingCaptureIds = ["evidence/r-q71-rlock4/write-fail-cancel-vs-close-release"],
                    QualifiedEnvironment = "ACE16-Constructed",
                },
                new NativeResourceRecipe
                {
                    Role = NativeIntentRole.PagePublication,
                    CanonicalAliasGroup = "page-publish",
                    NativeHandleRole = NativeResourceNamespace.DatabaseFile,
                    OrderRank = 3,
                    OffsetAndLengthRuleDescription = "page-pub",
                    OffsetAndLengthRule = t => (0x30000000UL + t.PageNumber, 1UL),
                    Mode = NativeLockMode.Exclusive,
                    SupportingCaptureIds = ["evidence/r-lock-3-4-txn/write-promote-bulk-update"],
                    QualifiedEnvironment = "ACE16-Constructed",
                },
            ],
            ReadWindowRecipe = qualified,
            SourceRefreshRecipe = qualified,
            IdentityRecipe = qualified,
            EditAndUpdateRecipes = qualified,
            StructuralAndAllocationRecipes = qualified,
            PublicationAndRollbackRecipes = qualified,
            FailureAndClosePolicy = qualified,
        };
    }

    private static byte[] CreateEmptyAccdb() =>
        NewDatabaseSynthesizer.SynthesizeImage(
            new NewDatabaseRequest(FileFormat.Ace2007, NewDatabaseRequest.GeneralLegacySort, 1252, FixedTimestampBits),
            D);

    private static byte[] BuildSimpleDataPage(uint ownerTdefPage)
    {
        byte[] page = new byte[D.PageSize];
        page[0] = 0x01;
        page[1] = 0x01;
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(4, 4), ownerTdefPage);
        BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(2, 2), (ushort)(D.PageSize - 16));
        return page;
    }

    // -------------------------------------------------------------------------
    // BUG-REV-002: SharedWriteCoordinator.AcquireExternalRoles outcome mapping
    // -------------------------------------------------------------------------

    [Fact]
    public void BUG_REV_002_AcquireExternalRoles_maps_contention_cancellation_noncontention_Win32_and_budget_cleanly()
    {
        byte[] rawDb = new byte[D.PageSize * 20];
        BuildSimpleDataPage(2).CopyTo(rawDb, 17 * D.PageSize);
        using var file = new MemoryDatabaseFile(rawDb, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 32);
        var localLocks = new LocalLockManager();
        var gate = new ExternalPublicationGate();
        var budget = new LockBudgetPolicy();
        var receipts = new AcceptedSemanticReceipts();
        using PrivateOverlay overlay = cache.CreateOverlay(LockerA);
        var patch = new BytePatch(64, [0x11, 0x22]);
        Assert.True(overlay.Edit(17, patch).Succeeded);

        SharedWritePreparationRequest MakeRequest(
            ulong serial,
            INativeRangeAdapter adapter,
            NativeSharingProfile? profile = null,
            ExternalLockGranularity granularity = ExternalLockGranularity.PageMode,
            LockBudgetPolicy? budgetPolicy = null,
            CancellationToken cancellation = default) => new()
            {
                AttemptSerial = serial,
                LockerId = LockerA,
                OwnerIncarnation = 1,
                Cache = cache,
                Overlay = overlay,
                Format = D,
                Mode = SharedWriteMode.External,
                LocalLocks = localLocks,
                PublicationGate = gate,
                LockBudget = budgetPolicy ?? budget,
                Scheduler = new ImmediateScheduler(),
                Receipts = receipts,
                Profile = profile ?? CreateQualifiedProfile(),
                NativeAdapter = adapter,
                LockGranularity = granularity,
                Cancellation = cancellation,
                PreflightNativeTargets = [new ExternalResourceTarget(ExternalReferenceKind.DataRootPage, 17, null, null, NativeIntentRole.EditOwner)],
                AcceptedDeltas = [new AcceptedMutationDelta { RowRoot = new RowId(17, 0), DataPage = 17, PageDeltas = [patch] }],
            };

        // 1. Win32 ERROR_LOCK_VIOLATION (33) -> DAO 3260 in PageMode, DAO 3218 in RowMode.
        var adapter = new PortableNativeRangeAdapter
        {
            FailAcquireWhen = _ => (true, 33, "Windows LockFileEx denied (ERROR_LOCK_VIOLATION=33)"),
        };
        PrepareProgramResult pageModeContended = SharedWriteCoordinator.PreparePublicationProgram(MakeRequest(1, adapter));
        Assert.Equal(PrepareProgramStatus.Failure, pageModeContended.Status);
        Assert.Equal(3260, pageModeContended.Error?.Number);
        Assert.Equal(MutationOpen.None, pageModeContended.OpenReason);

        PrepareProgramResult rowModeContended = SharedWriteCoordinator.PreparePublicationProgram(
            MakeRequest(2, adapter, granularity: ExternalLockGranularity.RowMode));
        Assert.Equal(PrepareProgramStatus.Failure, rowModeContended.Status);
        Assert.Equal(3218, rowModeContended.Error?.Number);
        Assert.Equal(MutationOpen.None, rowModeContended.OpenReason);

        // 2. PortableNativeRangeAdapter in-memory range conflict (NativeError=null) -> DAO 3260.
        adapter.FailAcquireWhen = null;
        NativeGrant blocker = adapter.Acquire(new NativeRangeRequest
        {
            RequestId = 999,
            Generation = 1,
            LogicalOwnerId = LockerB,
            FileSessionIncarnation = file.Incarnation,
            ResourceNamespace = NativeResourceNamespace.DatabaseFile,
            Offset = 0x20000000UL + 17UL,
            Length = 1UL,
            SharedOrExclusive = NativeLockMode.Exclusive,
        }).Grant!;
        PrepareProgramResult portableContended = SharedWriteCoordinator.PreparePublicationProgram(MakeRequest(3, adapter));
        Assert.Equal(PrepareProgramStatus.Failure, portableContended.Status);
        Assert.Equal(3260, portableContended.Error?.Number);
        Assert.True(adapter.Release(blocker, LockerB).Succeeded);

        // 3. Aborted (Win32 ERROR_OPERATION_ABORTED = 995) -> cancellation failure with NO DAO error code.
        var abortedAdapter = new OutcomeScriptingNativeAdapter(_ =>
            new NativeRangeAcquireResult(false, null, NativeRangeOutcome.Aborted, FailureDetail: "Cancelled in LockFileEx", NativeError: 995));
        PrepareProgramResult aborted = SharedWriteCoordinator.PreparePublicationProgram(MakeRequest(4, abortedAdapter));
        Assert.Equal(PrepareProgramStatus.Failure, aborted.Status);
        Assert.Null(aborted.Error);
        Assert.Equal(MutationOpen.Publication, aborted.OpenReason);

        // Caller CancellationToken also produces cancellation failure with NO DAO error code.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        PrepareProgramResult tokenCancelled = SharedWriteCoordinator.PreparePublicationProgram(MakeRequest(5, adapter, cancellation: cts.Token));
        Assert.Equal(PrepareProgramStatus.Failure, tokenCancelled.Status);
        Assert.Null(tokenCancelled.Error);
        Assert.Equal(MutationOpen.Publication, tokenCancelled.OpenReason);

        // 4. Non-contention Win32 failures (ERROR_INVALID_HANDLE = 6, ERROR_UNEXP_NET_ERR = 59) NEVER leak as DAO errors!
        adapter.FailAcquireWhen = _ => (true, 6, "Invalid OS handle (ERROR_INVALID_HANDLE=6)");
        PrepareProgramResult invalidHandle = SharedWriteCoordinator.PreparePublicationProgram(MakeRequest(6, adapter));
        Assert.Equal(PrepareProgramStatus.Failure, invalidHandle.Status);
        Assert.Null(invalidHandle.Error);
        Assert.Equal(MutationOpen.Publication, invalidHandle.OpenReason);
        Assert.StartsWith("NotModelled.NativeLockFailure:6", invalidHandle.FailureDetail, StringComparison.Ordinal);

        adapter.FailAcquireWhen = _ => (true, 59, "SMB network drop (ERROR_UNEXP_NET_ERR=59)");
        PrepareProgramResult netErr = SharedWriteCoordinator.PreparePublicationProgram(MakeRequest(7, adapter));
        Assert.Equal(PrepareProgramStatus.Failure, netErr.Status);
        Assert.Null(netErr.Error);
        Assert.Equal(MutationOpen.Publication, netErr.OpenReason);
        Assert.StartsWith("NotModelled.NativeLockFailure:59", netErr.FailureDetail, StringComparison.Ordinal);

        // 5. LockBudgetPolicy exhaustion still surfaces DAO 3035 (MaxLocksPerFileDaoError).
        adapter.FailAcquireWhen = null;
        var tightBudget = new LockBudgetPolicy(maxLocksPerFile: 1);
        SharedWritePreparationRequest budgetReq = new()
        {
            AttemptSerial = 8,
            LockerId = LockerA,
            OwnerIncarnation = 1,
            Cache = cache,
            Overlay = overlay,
            Format = D,
            Mode = SharedWriteMode.External,
            LocalLocks = localLocks,
            PublicationGate = gate,
            LockBudget = tightBudget,
            Scheduler = new ImmediateScheduler(),
            Receipts = receipts,
            Profile = CreateQualifiedProfile(),
            NativeAdapter = adapter,
            PreflightNativeTargets =
            [
                new ExternalResourceTarget(ExternalReferenceKind.DataRootPage, 17, null, null, NativeIntentRole.EditOwner),
                new ExternalResourceTarget(ExternalReferenceKind.DataRootPage, 17, null, null, NativeIntentRole.PagePublication),
            ],
            AcceptedDeltas = [new AcceptedMutationDelta { RowRoot = new RowId(17, 0), DataPage = 17, PageDeltas = [patch] }],
        };
        PrepareProgramResult budgetExceeded = SharedWriteCoordinator.PreparePublicationProgram(budgetReq);
        Assert.Equal(PrepareProgramStatus.Failure, budgetExceeded.Status);
        Assert.Equal(LockBudgetPolicy.MaxLocksPerFileDaoError, budgetExceeded.Error?.Number);

        // 6. Gate 4 regression: NetworkSessionSupervisor GrantNotification durable-open fault (PlanUnresolved)
        // MUST NOT be misclassified as lock contention even if NativeError==33 or Detail mentions "conflicts with".
        var netAdapter = new PortableNativeRangeAdapter();
        var netFileId = new FileIdentity("VOL-W131", "FILE-W131", "Test");
        var netInjector = new DelegateNetworkSessionFaultInjector((b, _, _, _) =>
            b == NetworkFaultBoundary.GrantNotification
                ? new NetworkFaultInjectionDecision(true, b, NetworkChannelDisposition.DurableOpenPreservedEvidenceSuspended, NativeError: 33, Detail: "Durable open suspended; conflicts with server state")
                : NetworkFaultInjectionDecision.Pass(b));
        var netSupervisor = new NetworkSessionSupervisor(netFileId, @"\\srv\share\w131.accdb", file.Incarnation, faultInjector: netInjector);
        SharedWritePreparationRequest netFaultReq = new()
        {
            AttemptSerial = 9,
            LockerId = LockerA,
            OwnerIncarnation = 1,
            Cache = cache,
            Overlay = overlay,
            Format = D,
            Mode = SharedWriteMode.External,
            LocalLocks = localLocks,
            PublicationGate = gate,
            LockBudget = budget,
            Scheduler = new ImmediateScheduler(),
            Receipts = receipts,
            Profile = CreateQualifiedProfile(),
            NativeAdapter = netAdapter,
            NetworkSupervisor = netSupervisor,
            PreflightNativeTargets = [new ExternalResourceTarget(ExternalReferenceKind.DataRootPage, 17, null, null, NativeIntentRole.EditOwner)],
            AcceptedDeltas = [new AcceptedMutationDelta { RowRoot = new RowId(17, 0), DataPage = 17, PageDeltas = [patch] }],
        };
        PrepareProgramResult durableSuspended = SharedWriteCoordinator.PreparePublicationProgram(netFaultReq);
        Assert.Equal(PrepareProgramStatus.Failure, durableSuspended.Status);
        Assert.Null(durableSuspended.Error);
        Assert.Equal(MutationOpen.Publication, durableSuspended.OpenReason);
        Assert.StartsWith("NotModelled.NativeLockFailure:33", durableSuspended.FailureDetail, StringComparison.Ordinal);
        Assert.NotNull(durableSuspended.RetainedReleaseObligations);
        Assert.Single(durableSuspended.RetainedReleaseObligations!);
    }

    // -------------------------------------------------------------------------
    // BUG-REV-027: RenameTable / RenameQueryDef growing extent & Work.Take metadata
    // -------------------------------------------------------------------------

    [Fact]
    public void BUG_REV_027_RenameTable_and_RenameQueryDef_return_grown_extent_when_MSysObjects_allocates()
    {
        using var session = new MemorySession(CreateEmptyAccdb());
        ulong ts = FixedTimestampBits;

        // Create a base table T0 and a saved query Q0, plus filler tables until MSysObjects's last data page is nearly full.
        SchemaOutcome baseTbl = session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest("T0", [new NewField("Id", NewFieldType.Long)], SchemaRoute.Sql),
            ts, ts);
        Assert.True(baseTbl.Succeeded, baseTbl.Refused?.NotWritten ?? baseTbl.Accepted.Detail);
        session.Pages = baseTbl.ExtentPages;

        SchemaOutcome baseQry = session.Writer().CreateQueryDef(
            session.Workspace,
            new CreateQueryDefRequest(
                "Q0",
                QueryFamily.Select,
                [
                    new QueryRow(default, 0, 0, null, 0, null, null, null, null),
                    new QueryRow(default, 0, 5, null, 0, null, "T0", null, null),
                    new QueryRow(default, 0, 6, "T0.Id", 0, null, null, null, null),
                    new QueryRow(default, 0, 255, null, 0, null, null, null, null),
                ]),
            ts, ts, out _);
        Assert.True(baseQry.Succeeded, baseQry.Refused?.NotWritten ?? baseQry.Accepted.Detail);
        session.Pages = baseQry.ExtentPages;

        // Fill the current MSysObjects page until free bytes < 110 so growing a 2-char name to a 64-char name
        // (+124 UTF-16 bytes) forces SameWidthWriter to allocate a fresh page!
        int fillerIndex = 0;
        uint targetObjectsPage = session.OpenCatalog().Entries.Single(e => e.Name == "T0").Root.Page;
        while (true)
        {
            using PagePin pin = session.Cache.Pin(targetObjectsPage).Pin!;
            int freeBytes = (int)D.DataPage.FreeCount.Read(pin.Bytes);
            if (freeBytes < 110)
            {
                break;
            }
            fillerIndex++;
            string fillerName = $"FillerTable_{fillerIndex:D3}_PaddingName";
            SchemaOutcome created = session.Writer().CreateTable(
                session.Workspace,
                new CreateTableRequest(fillerName, [new NewField("Id", NewFieldType.Long)], SchemaRoute.Sql),
                ts, ts);
            Assert.True(created.Succeeded, created.Refused?.NotWritten ?? created.Accepted.Detail);
            session.Pages = created.ExtentPages;
            if (fillerIndex > 80)
            {
                break;
            }
        }

        // Flush any close-queued reservation from creation so RenameTable runs cleanly from a fresh session state.
        (MutationOpen closeOpen, string? closeDetail) = session.Workspace.PublishCloseCommit(session.Cache);
        Assert.Equal(MutationOpen.None, closeOpen);
        Assert.Null(closeDetail);

        // 1. RenameTable growing T0 -> 64-char name on the full MSysObjects page must report the grown ExtentPages.
        ulong extentBeforeTableRename = Math.Max(session.File.PageCount, session.Cache.KnownExtentPages);
        session.Pages = extentBeforeTableRename;
        string longTableName = new string('T', 64);
        SchemaOutcome renamedTable = session.Writer().RenameTable(
            session.Workspace,
            new RenameTableRequest("T0", longTableName, SchemaRoute.Dao),
            ts);
        Assert.True(renamedTable.Succeeded, renamedTable.Refused?.NotWritten ?? renamedTable.Accepted.Detail);
        ulong actualExtentAfterTableRename = Math.Max(session.File.PageCount, session.Cache.KnownExtentPages);
        Assert.True(actualExtentAfterTableRename > extentBeforeTableRename,
            $"Expected growing RenameTable to extend file beyond {extentBeforeTableRename} pages, actual={actualExtentAfterTableRename}.");
        Assert.Equal(actualExtentAfterTableRename, renamedTable.ExtentPages);
        session.Pages = renamedTable.ExtentPages;

        // 2. RenameQueryDef growing Q0 -> 64-char name on the same full MSysObjects page must also report the grown ExtentPages.
        uint q0Page = session.OpenCatalog().Entries.Single(e => e.Name == "Q0").Root.Page;
        Assert.Equal(targetObjectsPage, q0Page);
        ulong extentBeforeQryRename = Math.Max(session.File.PageCount, session.Cache.KnownExtentPages);
        session.Pages = extentBeforeQryRename;
        string longQueryName = new string('Q', 64);
        SchemaOutcome renamedQry = session.Writer().RenameQueryDef(
            session.Workspace,
            new RenameQueryDefRequest("Q0", longQueryName, SchemaRoute.Dao),
            ts);
        Assert.True(renamedQry.Succeeded, renamedQry.Refused?.NotWritten ?? renamedQry.Accepted.Detail);
        ulong actualExtentAfterQryRename = Math.Max(session.File.PageCount, session.Cache.KnownExtentPages);
        Assert.Equal(actualExtentAfterQryRename, renamedQry.ExtentPages);
        session.Pages = renamedQry.ExtentPages;

        // Verify catalog bootstrap sees both renamed objects cleanly and Inspector finds zero structural problems.
        CatalogSnapshot finalCatalog = session.OpenCatalog();
        Assert.Contains(finalCatalog.Entries, e => e.Name == longTableName);
        Assert.Contains(finalCatalog.Entries, e => e.Name == longQueryName);

        InspectionReport report = Inspector.Inspect(session.File.Snapshot(), D);
        Assert.Equal(ProfileRefusal.None, report.Refusal);
        Assert.Empty(report.Problems);
    }

    // -------------------------------------------------------------------------
    // BUG-REV-027: CompileDropTable MSysACEs emptied page released at Close
    // -------------------------------------------------------------------------

    [Fact]
    public void BUG_REV_027_DropTable_queues_emptied_MSysACEs_page_in_ReleasedAtClose_and_frees_at_Close()
    {
        using var session = new MemorySession(CreateEmptyAccdb());
        ulong ts = FixedTimestampBits;
        (string Name, byte Type)[] aceObjectIdCol = [("ObjectId", NativeTypes.Long)];

        // Create tables until MSysACEs spills onto a second data page (P > Q) so we can drop every table whose
        // MSysACEs rows landed on page P and empty page P cleanly.
        List<(string Name, int Id)> createdTables = [];
        uint firstAcesPage = 0;
        uint secondAcesPage = 0;
        for (int i = 1; i <= 150; i++)
        {
            string name = $"AceFill_{i:D3}";
            SchemaOutcome created = session.Writer().CreateTable(
                session.Workspace,
                new CreateTableRequest(name, [new NewField("Id", NewFieldType.Long)], SchemaRoute.Sql),
                ts, ts);
            Assert.True(created.Succeeded, created.Refused?.NotWritten ?? created.Accepted.Detail);
            session.Pages = created.ExtentPages;

            CatalogSnapshot cat = session.OpenCatalog();
            int objId = cat.Entries.Single(e => e.Name == name).Id;
            createdTables.Add((name, objId));

            IReadOnlyList<SystemRow>? acesRows = SystemTables.Read(session.Cache, D, cat, session.Pages, "MSysACEs", aceObjectIdCol, out string? aceFail);
            Assert.Null(aceFail);
            uint[] distinctAcePages = [.. acesRows!.Select(r => r.Root.Page).Distinct().Order()];
            if (distinctAcePages.Length >= 2)
            {
                firstAcesPage = distinctAcePages[0];
                secondAcesPage = distinctAcePages[^1];
                break;
            }
        }

        Assert.True(secondAcesPage > firstAcesPage && firstAcesPage > 0, "Expected MSysACEs to span at least two data pages.");

        // Flush any pending close releases from table creation before testing DropTable's MSysACEs release.
        (MutationOpen preCloseOpen, string? preCloseDetail) = session.Workspace.PublishCloseCommit(session.Cache);
        Assert.Equal(MutationOpen.None, preCloseOpen);
        Assert.Null(preCloseDetail);

        // Drop one table whose MSysACEs rows sit on firstAcesPage first so firstAcesPage (< secondAcesPage)
        // re-enters MSysACEs's FreeMap, triggering close-time retirement (0x09 + ReleasedAtClose) when secondAcesPage empties
        // (R-FMT-2, evidence/r-q20-delete-pages/where-empty-last-after-partial-first).
        CatalogSnapshot preDropCat = session.OpenCatalog();
        IReadOnlyList<SystemRow> preDropAces = SystemTables.Read(session.Cache, D, preDropCat, session.Pages, "MSysACEs", aceObjectIdCol, out string? readFail)!;
        Assert.Null(readFail);
        HashSet<int> objectIdsOnSecondPage = [.. preDropAces.Where(r => r.Root.Page == secondAcesPage).Select(r => (int)r[0].Integer)];
        HashSet<int> objectIdsOnFirstPageOnly = [.. preDropAces.Where(r => r.Root.Page == firstAcesPage).Select(r => (int)r[0].Integer)];
        objectIdsOnFirstPageOnly.ExceptWith(objectIdsOnSecondPage);
        string firstPageTable = createdTables.First(t => objectIdsOnFirstPageOnly.Contains(t.Id)).Name;
        SchemaOutcome freedFirstRoom = session.Writer().DropTable(
            session.Workspace,
            new DropTableRequest(firstPageTable, SchemaRoute.Sql));
        Assert.True(freedFirstRoom.Succeeded, freedFirstRoom.Refused?.NotWritten ?? freedFirstRoom.Accepted.Detail);
        session.Pages = freedFirstRoom.ExtentPages;

        // Identify all user tables that own any MSysACEs row on secondAcesPage.
        List<string> tablesToDrop = [.. createdTables.Where(t => objectIdsOnSecondPage.Contains(t.Id)).Select(t => t.Name)];
        Assert.NotEmpty(tablesToDrop);

        // Drop each table whose ACE rows sit on secondAcesPage; the final drop empties secondAcesPage.
        foreach (string tableName in tablesToDrop)
        {
            SchemaOutcome dropped = session.Writer().DropTable(
                session.Workspace,
                new DropTableRequest(tableName, SchemaRoute.Sql));
            Assert.True(dropped.Succeeded, dropped.Refused?.NotWritten ?? dropped.Accepted.Detail);
            session.Pages = dropped.ExtentPages;
        }

        // Before Close: secondAcesPage is marked retired (0x09) and is still allocated (NOT free) in page 1's global map.
        using (PagePin retiredPin = session.Cache.Pin(secondAcesPage).Pin!)
        {
            Assert.Equal((byte)0x09, retiredPin.Bytes[0]);
        }
        IReadOnlyList<uint>? freeBeforeClose = UsageMaps.Pages(
            new PageSource(session.Cache, (PrivateOverlay?)null),
            D,
            new RowLocator(D.Map.GlobalMapPage, 0),
            session.Pages,
            out TraversalFailure? mapBeforeFail);
        Assert.Null(mapBeforeFail);
        Assert.DoesNotContain(secondAcesPage, freeBeforeClose!);

        // At Close: PublishCloseCommit must free secondAcesPage in page 1's global map (proving it was NOT dropped!).
        (MutationOpen closeOpen, string? closeDetail) = session.Workspace.PublishCloseCommit(session.Cache);
        Assert.Equal(MutationOpen.None, closeOpen);
        Assert.Null(closeDetail);

        IReadOnlyList<uint>? freeAfterClose = UsageMaps.Pages(
            new PageSource(session.Cache, (PrivateOverlay?)null),
            D,
            new RowLocator(D.Map.GlobalMapPage, 0),
            session.Pages,
            out TraversalFailure? mapAfterFail);
        Assert.Null(mapAfterFail);
        Assert.Contains(secondAcesPage, freeAfterClose!);

        InspectionReport report = Inspector.Inspect(session.File.Snapshot(), D);
        Assert.Equal(ProfileRefusal.None, report.Refusal);
        Assert.Empty(report.Problems);
    }
}
