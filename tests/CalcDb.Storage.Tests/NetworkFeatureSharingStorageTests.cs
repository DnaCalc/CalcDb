using CalcDb.Storage;
using CalcDb.Storage.Windows;
using System.Runtime.Versioning;

namespace CalcDb.Storage.Tests;

/// <summary>
/// Storage-layer acceptance tests for <c>W-12/network-feature-combinations</c> (<c>w45w</c>):
/// <c>T-LOCK-47</c> (<c>WRITE-LV</c>, <c>WRITE-PROMOTE</c> + borrower-aware <see cref="WindowsNativeRangeAdapter"/>),
/// <c>T-LOCK-59</c> (all 5 rows of II-09 §33 + separate interruption at all 6 native boundaries), and
/// <c>T-LOCK-60</c> (II-09 §34 retention vs leak accounting and concrete shared-page contention attribution).
/// </summary>
public sealed class NetworkFeatureSharingStorageTests
{
    private const int PageSize = 4096;
    private static readonly LockerId LockerA = new(1);
    private static readonly LockerId LockerB = new(2);
    private static readonly FileIdentity SameFileId = new("VOL-SMB-01", "FID-9001", "FileIdInfo");
    private const string SameSharePath = @"\\server-model\share\Orders.accdb";

    private sealed class MemoryPageSource(int pageSize, int pageCount) : IPageSource, IPositionedFile
    {
        private readonly Dictionary<ulong, byte[]> _pages = Enumerable.Range(0, pageCount)
            .ToDictionary(i => (ulong)i, i =>
            {
                byte[] buf = new byte[pageSize];
                buf[0] = (byte)(i & 0xFF);
                return buf;
            });

        public ulong Incarnation => 70;

        public FileIdentity Identity => SameFileId;

        public PageLoad Load(ImageId image, Memory<byte> frame, CancellationToken unwanted)
        {
            if (!_pages.TryGetValue(image.Page.PageNumber, out byte[]? bytes))
            {
                bytes = new byte[pageSize];
            }
            bytes.CopyTo(frame.Span);
            return PageLoad.Complete;
        }

        public TransferReceipt ReadAt(ulong offset, Memory<byte> buffer, CancellationToken cancellation = default)
        {
            ulong page = offset / (ulong)pageSize;
            int inner = (int)(offset % (ulong)pageSize);
            if (_pages.TryGetValue(page, out byte[]? bytes))
            {
                bytes.AsSpan(inner, Math.Min(buffer.Length, pageSize - inner)).CopyTo(buffer.Span);
            }
            return new TransferReceipt
            {
                FileIncarnation = Incarnation,
                RequestId = 1,
                RequestGeneration = 1,
                Attempted = new ByteRange(offset, (ulong)buffer.Length),
                Status = TransferStatus.Complete,
                BackendReportedCount = (ulong)buffer.Length,
                ProvenPrefixBytes = (ulong)buffer.Length,
            };
        }

        public TransferReceipt WriteAt(ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default)
        {
            ulong page = offset / (ulong)pageSize;
            int inner = (int)(offset % (ulong)pageSize);
            if (!_pages.TryGetValue(page, out byte[]? bytes))
            {
                bytes = new byte[pageSize];
                _pages[page] = bytes;
            }
            buffer.Span[..Math.Min(buffer.Length, pageSize - inner)].CopyTo(bytes.AsSpan(inner));
            return new TransferReceipt
            {
                FileIncarnation = Incarnation,
                RequestId = 1,
                RequestGeneration = 1,
                Attempted = new ByteRange(offset, (ulong)buffer.Length),
                Status = TransferStatus.Complete,
                BackendReportedCount = (ulong)buffer.Length,
                ProvenPrefixBytes = (ulong)buffer.Length,
            };
        }

        public FileOperationResult Flush() => FileOperationResult.Ok("Flush");

        public ulong GetExtent() => checked((ulong)_pages.Count * (ulong)pageSize);

        public FileOperationResult SetExtent(ulong extent) => FileOperationResult.Ok("SetExtent");

        public void Dispose() { }
    }

    private sealed class NoWaitScheduler : ILockScheduler
    {
        public static NoWaitScheduler Instance { get; } = new();

        public void Wait(LockerId waiter, LockConflict conflict, TimeSpan delay) { }
    }

    private static NativeSharingProfile CreateQualifiedPromotionProfile(int? promotionThreshold = 2)
    {
        var qualified = new NativeRecipePolicyStatus("Qualified", true, ["evidence/r-lock-3-4-txn/write-promote-bulk-update"]);
        return new NativeSharingProfile
        {
            EngineAndFileContext = new NativeEngineAndFileContext("ACE16", "ACCDB", "PageMode", PageToTablePromotionThreshold: promotionThreshold),
            ActiveOpenMode = NativeOpenMode.SharedReadWrite,
            ProfileGeneration = 1,
            RequestedPublicSetting = "dbPessimistic",
            EffectiveObservedSetting = "PageMode",
            ResourceRecipes =
            [
                new NativeResourceRecipe
                {
                    Role = NativeIntentRole.ReadTopology,
                    CanonicalAliasGroup = "read-topology",
                    NativeHandleRole = NativeResourceNamespace.DatabaseFile,
                    OrderRank = 1,
                    OffsetAndLengthRuleDescription = "page-slot",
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

    private static NativeReadCertificate CreateLiveCertificate(FileIdentity identity, ulong sessionIncarnation, NativeGrant grant) =>
        new(
            identity,
            sessionIncarnation,
            profileGeneration: 1,
            nativeLeaseReceipts: [grant],
            schemaAndTopologyEvidence: new SchemaAndTopologyEvidence(17, null, 1, 1, []),
            admittedReadBoundary: new AdmittedReadBoundary(1, 32, 32 * PageSize, true, 100),
            capturedPageImages: new Dictionary<ulong, ImageId> { [17] = new ImageId(new PageObject(sessionIncarnation, 17, 0), 0) },
            protectedReferenceSet: [],
            retainedIdentityEvidence: new RetainedIdentityEvidence(true, "qualified", ["evidence/r-lock-3-4-txn/read-id-delete-reinsert"]),
            validUntilTransition: CertificateValidityBoundary.UntilWindowRelease);

    [Fact]
    public void SmbEnvironmentProfile_constructed_model_always_exposes_honest_provenance()
    {
        SmbEnvironmentProfile profile = SmbEnvironmentProfile.CreateConstructedModel(
            faultBoundary: NetworkFaultBoundary.Publication,
            leasesEnabled: true,
            durableHandlesEnabled: true);

        Assert.False(profile.IsObservedSmbNetwork);
        Assert.False(profile.MachinePolicyModified);
        Assert.Equal(VerificationOrigin.ConstructedModel, profile.Origin);
        Assert.True(profile.SupportsTransparentHandlePreservation);
        Assert.Equal(NetworkFaultBoundary.Publication, profile.FaultInjectionBoundary);
        Assert.False(string.IsNullOrWhiteSpace(profile.ClientOsBuild));
        Assert.False(string.IsNullOrWhiteSpace(profile.ServerOsBuild));
        Assert.False(string.IsNullOrWhiteSpace(profile.NegotiatedDialect));
        Assert.False(string.IsNullOrWhiteSpace(profile.Filesystem));
        Assert.False(string.IsNullOrWhiteSpace(profile.ShareConfiguration));
    }

    [Fact]
    public void T_LOCK_59_row1_single_channel_failure_preserves_usable_session_and_surviving_grants()
    {
        var adapter = new PortableNativeRangeAdapter();
        var supervisor = new NetworkSessionSupervisor(SameFileId, SameSharePath, sessionIncarnation: 10);

        var survivingReq = new NativeRangeRequest
        {
            RequestId = 1,
            Generation = 1,
            LogicalOwnerId = LockerA,
            FileSessionIncarnation = 10,
            ResourceNamespace = NativeResourceNamespace.DatabaseFile,
            Offset = 0x1000,
            Length = 1,
            SharedOrExclusive = NativeLockMode.Exclusive,
        };
        NativeRangeAcquireResult acquired = adapter.Acquire(survivingReq);
        Assert.True(acquired.Granted);
        Assert.True(supervisor.TryRegisterGrant(acquired.Grant!, survivingReq, out _));

        NativeReadCertificate cert = CreateLiveCertificate(SameFileId, 10, acquired.Grant!);
        Assert.True(supervisor.TryRegisterCertificate(cert, out _));

        // Register a second request that hits a single-channel transport failure while session stays usable.
        var failedReq = new NativeRangeRequest
        {
            RequestId = 2,
            Generation = 1,
            LogicalOwnerId = LockerA,
            FileSessionIncarnation = 10,
            ResourceNamespace = NativeResourceNamespace.DatabaseFile,
            Offset = 0x2000,
            Length = 1,
            SharedOrExclusive = NativeLockMode.Shared,
        };
        Assert.True(supervisor.TryRegisterPendingRequest(failedReq, out _));

        SingleChannelFailureOutcome outcome = supervisor.ReportSingleChannelFailure(
            requestId: 2,
            requestSucceeded: false,
            nativeError: 64, // ERROR_NETNAME_DELETED on one multichannel path
            detail: "Single multichannel TCP path dropped; session survives on secondary channel.");

        Assert.True(outcome.SessionRemainsUsable);
        Assert.Equal(1, outcome.ConfirmedSurvivingGrants);
        Assert.Equal(NetworkHandleEvidenceState.Established, supervisor.State);
        Assert.Equal(NativeRangeOutcome.Failed, failedReq.Outcome);
        Assert.Equal(64, failedReq.FailureError);

        // Surviving grant and certificate remain valid; session was NOT falsely killed!
        Assert.True(cert.IsLive);
        Assert.True(supervisor.ValidateGrantForCurrentIncarnation(acquired.Grant!).ValidForCurrentHandle);
        Assert.True(supervisor.CanAdmitFreshOperation(isMutation: true, out _));
    }

    [Fact]
    public void T_LOCK_59_row2_durable_open_suspends_evidence_and_resolves_to_continuation_or_closed()
    {
        var adapter = new PortableNativeRangeAdapter();
        var supervisor = new NetworkSessionSupervisor(SameFileId, SameSharePath, sessionIncarnation: 20);
        HandleIncarnationId originalInc = supervisor.CurrentHandleIncarnation;

        var req = new NativeRangeRequest
        {
            RequestId = 10,
            Generation = 1,
            LogicalOwnerId = LockerA,
            FileSessionIncarnation = 20,
            ResourceNamespace = NativeResourceNamespace.DatabaseFile,
            Offset = 0x3000,
            Length = 1,
            SharedOrExclusive = NativeLockMode.Exclusive,
        };
        NativeGrant grant = adapter.Acquire(req).Grant!;
        Assert.True(supervisor.TryRegisterGrant(grant, req, out _));
        NativeReadCertificate cert = CreateLiveCertificate(SameFileId, 20, grant);
        Assert.True(supervisor.TryRegisterCertificate(cert, out _));

        // Transport drops while server retains durable open -> EvidenceSuspended (UnresolvedOldOpen).
        NetworkHandleEvidence suspended = supervisor.ReportTransportInterruptionDurableOpen("SMB2 transport interrupted; durable open pending reconnect.");
        Assert.Equal(NetworkHandleEvidenceState.EvidenceSuspended, suspended.State);
        Assert.True(suspended.FreshOperationsFrozen);
        Assert.Contains(grant.GrantId, suspended.RetainedGrantIds);
        Assert.Contains(req.RequestId, suspended.RetainedRequestIds);
        Assert.False(supervisor.CanAdmitFreshOperation(isMutation: false, out _));
        Assert.False(supervisor.ValidateGrantForCurrentIncarnation(grant).ValidForCurrentHandle);

        // Path A: Backend confirms continuation -> same HandleIncarnationId resumes with surviving grant!
        NetworkHandleEvidence continued = supervisor.ConfirmDurableOpenContinuation("SMB2 durable handle v2 reconnect confirmed.");
        Assert.Equal(NetworkHandleEvidenceState.ConfirmedContinuation, continued.State);
        Assert.Equal(originalInc, continued.HandleIncarnation);
        Assert.False(continued.FreshOperationsFrozen);
        Assert.True(supervisor.ValidateGrantForCurrentIncarnation(grant).ValidForCurrentHandle);
        Assert.True(cert.IsLive);

        // Path B: Subsequent interruption ends in ConfirmedClosed -> revokes cert and invalidates grants!
        supervisor.ReportTransportInterruptionDurableOpen("Second transport interruption exceeds durable timeout.");
        // H1: CompleteRevalidation MUST NOT bypass EvidenceSuspended!
        Assert.False(supervisor.CompleteRevalidation(new FileCatalogRowAllocationRevalidation(
            originalInc, 1, 1, 1, 8, true, true, true, true, "Illegal bypass while suspended"), out _));
        NetworkHandleEvidence closed = supervisor.ConfirmHandleClosed("Server expired durable handle.");
        Assert.Equal(NetworkHandleEvidenceState.ConfirmedClosed, closed.State);
        // H1: CompleteRevalidation MUST NOT resurrect a ConfirmedClosed handle without ReopenHandle!
        Assert.False(supervisor.CompleteRevalidation(new FileCatalogRowAllocationRevalidation(
            originalInc, 1, 1, 1, 8, true, true, true, true, "Illegal resurrection of closed handle"), out _));
        Assert.False(cert.IsLive);
        Assert.False(supervisor.ValidateGrantForCurrentIncarnation(grant).ValidForCurrentHandle);
        Assert.False(supervisor.CanAdmitFreshOperation(isMutation: false, out _));
    }

    [Fact]
    public void T_LOCK_59_row3_handle_reopen_assigns_new_incarnation_and_never_inherits_grants_by_path_or_fileid()
    {
        var adapter = new PortableNativeRangeAdapter();
        var supervisor = new NetworkSessionSupervisor(SameFileId, SameSharePath, sessionIncarnation: 30);
        HandleIncarnationId inc1 = supervisor.CurrentHandleIncarnation;

        var req = new NativeRangeRequest
        {
            RequestId = 11,
            Generation = 1,
            LogicalOwnerId = LockerA,
            FileSessionIncarnation = 30,
            ResourceNamespace = NativeResourceNamespace.DatabaseFile,
            Offset = 0x4000,
            Length = 1,
            SharedOrExclusive = NativeLockMode.Exclusive,
        };
        NativeGrant oldGrant = adapter.Acquire(req).Grant!;
        Assert.True(supervisor.TryRegisterGrant(oldGrant, req, out _));
        NativeReadCertificate oldCert = CreateLiveCertificate(SameFileId, 30, oldGrant);
        Assert.True(supervisor.TryRegisterCertificate(oldCert, out _));

        // Application-level reopen to the EXACT SAME FileIdentity AND EXACT SAME pathname!
        NetworkHandleEvidence reopened = supervisor.ReopenHandle(SameFileId, SameSharePath, "Application reopened after disconnect.");
        Assert.True(reopened.HandleIncarnation.Value > inc1.Value);
        Assert.Equal(NetworkHandleEvidenceState.ReacquiredAwaitingRevalidation, reopened.State);
        Assert.False(oldCert.IsLive);

        // Even after revalidation passes on the new incarnation, the old grant NEVER transfers by pathname or FileIdentity!
        var reval = new FileCatalogRowAllocationRevalidation(
            reopened.HandleIncarnation,
            HeaderEpoch: 5,
            CatalogGeneration: 3,
            RowLayoutGeneration: 2,
            AllocationExtentPages: 42,
            HeaderValidated: true,
            CatalogValidated: true,
            RowValidated: true,
            AllocationValidated: true,
            Detail: "Header/catalog/row/allocation epochs verified.");
        Assert.True(supervisor.CompleteRevalidation(reval, out _));

        GrantOwnershipCheck oldCheck = supervisor.ValidateGrantForCurrentIncarnation(oldGrant);
        Assert.False(oldCheck.ValidForCurrentHandle);
        Assert.Equal(inc1, oldCheck.BoundIncarnation);
        Assert.Equal(reopened.HandleIncarnation, oldCheck.CurrentIncarnation);
        Assert.Contains("never inherit by pathname", oldCheck.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void T_LOCK_59_row4_uncertain_write_or_flush_forbids_replay_even_after_reopen_and_revalidation()
    {
        var supervisor = new NetworkSessionSupervisor(SameFileId, SameSharePath, sessionIncarnation: 40);
        const ulong opId = 4001;

        UncertainWriteOutcome uncertain = supervisor.ReportUncertainWriteOrFlush(
            operationId: opId,
            attemptSerial: 77,
            lockerId: LockerA,
            boundary: NetworkFaultBoundary.Flush,
            lastSubmittedEffectIndex: 2,
            detail: "Transport dropped during FlushFileBuffers after data+index transfers.");

        Assert.False(uncertain.ReplayPermitted);
        Assert.Equal(NetworkHandleEvidenceState.WriteUncertainRestricted, supervisor.State);
        Assert.False(supervisor.CanReplayOperation(opId, out string? replayRefusal));
        Assert.Contains("NEVER permission to replay", replayRefusal, StringComparison.OrdinalIgnoreCase);

        // Reopen handle and pass revalidation — reconnect MUST STILL NEVER permit replaying the uncertain mutation!
        NetworkHandleEvidence reopened = supervisor.ReopenHandle(SameFileId, SameSharePath, "Reconnected after Flush loss.");
        Assert.True(supervisor.CompleteRevalidation(new FileCatalogRowAllocationRevalidation(
            reopened.HandleIncarnation, 1, 1, 1, 42, true, true, true, true, "Revalidated post-gap"), out _));

        Assert.False(supervisor.CanReplayOperation(opId, out _));
        Assert.False(supervisor.CanAdmitFreshOperation(isMutation: true, out _));
        Assert.Equal(NetworkHandleEvidenceState.WriteUncertainRestricted, supervisor.State);
    }

    [Fact]
    public void T_LOCK_59_row5_reacquisition_requires_full_revalidation_while_retained_readview_remains_readable()
    {
        var source = new MemoryPageSource(PageSize, 8);
        var cache = new PageCache(source, fileIncarnation: 50, pageSize: PageSize, frameCount: 8);

        // Pin page 3 so its immutable image is materialized, then open a registered ReadView before gap.
        using (PagePin initialPin = cache.Pin(3).Pin!)
        {
            Assert.Equal((byte)3, initialPin.Bytes[0]);
        }
        using ReadView historicalView = cache.RegisterView().View!;

        var supervisor = new NetworkSessionSupervisor(SameFileId, SameSharePath, sessionIncarnation: 50);
        NetworkHandleEvidence reopened = supervisor.ReopenHandle(SameFileId, SameSharePath, "Reacquired after genuine gap.");

        // Fresh work blocked while awaiting revalidation.
        Assert.False(supervisor.CanAdmitFreshOperation(isMutation: false, out _));

        // Partial revalidation (missing allocation check) MUST be rejected.
        Assert.False(supervisor.CompleteRevalidation(new FileCatalogRowAllocationRevalidation(
            reopened.HandleIncarnation, 1, 1, 1, 8,
            HeaderValidated: true, CatalogValidated: true, RowValidated: true, AllocationValidated: false,
            Detail: "Allocation check skipped"), out string? partialRefusal));
        Assert.Contains("Allocation", partialRefusal, StringComparison.OrdinalIgnoreCase);
        Assert.False(supervisor.CanAdmitFreshOperation(isMutation: false, out _));

        // Meanwhile, retained local historical ReadView remains usable under its separate read-view policy!
        cache.InvalidateUnprotectedExternalBindings(activeCertificate: null);
        Assert.True(supervisor.CanReadRetainedHistoricalView(historicalView, cache, pageNumber: 3, out _));
        using (PagePin retainedPin = cache.PinExternalView(historicalView, 3).Pin!)
        {
            Assert.Equal((byte)3, retainedPin.Bytes[0]);
        }
        // Unmaterialized page 6 is refused under external snapshot policy (T-LOCK-38).
        Assert.False(supervisor.CanReadRetainedHistoricalView(historicalView, cache, pageNumber: 6, out _));

        // Complete full header/catalog/row/allocation revalidation -> fresh work now admitted.
        Assert.True(supervisor.CompleteRevalidation(new FileCatalogRowAllocationRevalidation(
            reopened.HandleIncarnation, 2, 2, 2, 8,
            HeaderValidated: true, CatalogValidated: true, RowValidated: true, AllocationValidated: true,
            Detail: "All 4 epochs validated."), out _));
        Assert.True(supervisor.CanAdmitFreshOperation(isMutation: true, out _));
    }

    [Fact]
    public void T_LOCK_59_separate_fault_injection_at_all_six_native_boundaries()
    {
        NetworkFaultBoundary[] allBoundaries =
        [
            NetworkFaultBoundary.Acquisition,
            NetworkFaultBoundary.GrantNotification,
            NetworkFaultBoundary.Publication,
            NetworkFaultBoundary.Flush,
            NetworkFaultBoundary.Unlock,
            NetworkFaultBoundary.Close,
        ];

        foreach (NetworkFaultBoundary targetBoundary in allBoundaries)
        {
            NetworkChannelDisposition disposition = targetBoundary switch
            {
                NetworkFaultBoundary.Acquisition => NetworkChannelDisposition.SingleChannelFailureSessionUsable,
                NetworkFaultBoundary.GrantNotification => NetworkChannelDisposition.DurableOpenPreservedEvidenceSuspended,
                NetworkFaultBoundary.Publication => NetworkChannelDisposition.WriteOrFlushOutcomeUncertain,
                NetworkFaultBoundary.Flush => NetworkChannelDisposition.WriteOrFlushOutcomeUncertain,
                NetworkFaultBoundary.Unlock => NetworkChannelDisposition.DurableOpenPreservedEvidenceSuspended,
                NetworkFaultBoundary.Close => NetworkChannelDisposition.DurableOpenPreservedEvidenceSuspended,
                _ => NetworkChannelDisposition.Healthy,
            };

            var injector = new DelegateNetworkSessionFaultInjector((b, _, _, _) =>
                b == targetBoundary
                    ? new NetworkFaultInjectionDecision(true, b, disposition, NativeError: 59, Detail: $"Injected at {b}")
                    : NetworkFaultInjectionDecision.Pass(b));

            var env = SmbEnvironmentProfile.CreateConstructedModel(faultBoundary: targetBoundary);
            var supervisor = new NetworkSessionSupervisor(SameFileId, SameSharePath, sessionIncarnation: 60, env, injector);
            var coordinator = new SharedLockRequestCoordinator();
            var localLocks = new LocalLockManager();
            var adapter = new PortableNativeRangeAdapter();

            if (targetBoundary is NetworkFaultBoundary.Acquisition or NetworkFaultBoundary.GrantNotification)
            {
                var req = coordinator.ReserveRequest(
                    LockerA, "owner-A", 1, 60, "SMB-Model", [], [],
                    [
                        new NativeRangeRequest
                        {
                            RequestId = 100,
                            Generation = 1,
                            LogicalOwnerId = LockerA,
                            FileSessionIncarnation = 60,
                            ResourceNamespace = NativeResourceNamespace.DatabaseFile,
                            Offset = 0x5000,
                            Length = 1,
                            SharedOrExclusive = NativeLockMode.Exclusive,
                        },
                    ],
                    planGeneration: 1,
                    LockWaitPolicy.NoWait);

                LockRequestResult res = coordinator.AcquireResources(
                    req, localLocks, LockLifetime.Transaction, NoWaitScheduler.Instance,
                    adapter, networkSupervisor: supervisor);

                Assert.False(res.Succeeded);
                Assert.Contains(targetBoundary, supervisor.ObservedFaultBoundaries);
                if (targetBoundary == NetworkFaultBoundary.GrantNotification)
                {
                    // Suspended durable-open retains the grant identity rather than erasing it.
                    Assert.Equal(LockRequestPrimaryOutcome.PlanUnresolved, res.Request.PrimaryOutcome);
                    Assert.NotNull(res.Grants);
                    Assert.Single(res.Grants!.RemainingReleaseObligations);
                    Assert.Single(supervisor.SnapshotEvidence().RetainedGrantIds);
                }
            }
            else if (targetBoundary == NetworkFaultBoundary.Unlock)
            {
                // First step succeeds, second fails -> cleanup Unlock hits injected network fault and retains release obligation!
                adapter.FailAcquireWhen = r => r.RequestId == 102 ? (true, 33, "Contended second range") : (false, null, null);
                var req = coordinator.ReserveRequest(
                    LockerA, "owner-A", 1, 60, "SMB-Model", [], [],
                    [
                        new NativeRangeRequest { RequestId = 101, Generation = 1, LogicalOwnerId = LockerA, FileSessionIncarnation = 60, ResourceNamespace = NativeResourceNamespace.DatabaseFile, Offset = 0x6000, Length = 1, SharedOrExclusive = NativeLockMode.Exclusive },
                        new NativeRangeRequest { RequestId = 102, Generation = 1, LogicalOwnerId = LockerA, FileSessionIncarnation = 60, ResourceNamespace = NativeResourceNamespace.DatabaseFile, Offset = 0x6001, Length = 1, SharedOrExclusive = NativeLockMode.Exclusive },
                    ],
                    planGeneration: 1,
                    LockWaitPolicy.NoWait);

                LockRequestResult res = coordinator.AcquireResources(
                    req, localLocks, LockLifetime.Transaction, NoWaitScheduler.Instance,
                    adapter, networkSupervisor: supervisor);

                Assert.False(res.Succeeded);
                Assert.Equal(SecondaryReleaseOutcome.ReleaseFailedRetained, res.Request.SecondaryReleaseOutcome);
                Assert.NotNull(res.Grants);
                Assert.Single(res.Grants!.RemainingReleaseObligations);
                Assert.Contains(NetworkFaultBoundary.Unlock, supervisor.ObservedFaultBoundaries);
            }
            else if (targetBoundary == NetworkFaultBoundary.Close)
            {
                NetworkHandleEvidence closeState = supervisor.CloseHandle(operationId: 900, "Closing database handle");
                Assert.Equal(NetworkHandleEvidenceState.EvidenceSuspended, closeState.State);
                Assert.Contains(NetworkFaultBoundary.Close, supervisor.ObservedFaultBoundaries);
            }
            else
            {
                NetworkFaultInjectionDecision dec = supervisor.CheckFaultBoundary(targetBoundary, operationId: 901, attemptSerial: 901, lockerId: LockerA, lastSubmittedEffectIndex: 1);
                Assert.True(dec.InjectFault);
                Assert.Equal(NetworkHandleEvidenceState.WriteUncertainRestricted, supervisor.State);
                Assert.False(supervisor.CanReplayOperation(901, out _));
                Assert.Contains(targetBoundary, supervisor.ObservedFaultBoundaries);
            }
        }
    }

    [Fact]
    public void T_LOCK_47_write_lv_quarantine_blocks_early_map_free_and_reuse_under_local_and_external_captures()
    {
        var quarantine = new RetiredPageQuarantine(
            RetiredPageReusePolicy.DelayUntilLastUserCloses,
            ["evidence/r-lock-3-4-txn/write-lv-replace-reuse"]);

        quarantine.RegisterParticipant(LockerA);
        quarantine.RegisterParticipant(LockerB);

        // Local reader registers LV-definition->chunk capture on page 90; external reader registers ReadView 7 on page 90.
        ActiveLvCaptureHold localCapture = quarantine.RegisterLvCaptureHold(LockerA, lvPage: 90, registeredViewSerial: null, isExternalReader: false);
        ActiveLvCaptureHold externalViewHold = quarantine.RegisterLvCaptureHold(LockerB, lvPage: 90, registeredViewSerial: 7, isExternalReader: true);

        RetiredPageRecord retired = quarantine.RetirePage(90, LockerA);
        Assert.Equal(RetiredPageState.Quarantined, retired.State);
        Assert.False(retired.IsNativeMapFree);

        // Native map bit CANNOT be marked free while captures/views/participants remain (no private-only quarantine!).
        Assert.False(quarantine.TryReleaseNativeMapBit(90, LockerA, out string? mapRefusal));
        Assert.Contains("capture", mapRefusal, StringComparison.OrdinalIgnoreCase);
        Assert.False(quarantine.TryAllocateRetiredPage(90, LockerA, isLaterLvAddition: true, out _));

        // Release local capture and unregister LockerA -> external ReadView serial 7 STILL blocks reuse and map free!
        Assert.True(quarantine.ReleaseLvCaptureHold(localCapture.CaptureId));
        quarantine.UnregisterParticipant(LockerA);
        Assert.False(quarantine.TryReleaseNativeMapBit(90, LockerB, out string? extRefusal));
        Assert.Contains("ReadView serial 7", extRefusal, StringComparison.OrdinalIgnoreCase);

        // Release external ReadView 7 and close last participant -> eligible, native map may now be freed and page reused.
        Assert.Equal(1, quarantine.ReleaseReadViewHolds(7));
        quarantine.UnregisterParticipant(LockerB);
        Assert.Equal(RetiredPageState.EligibleForReuse, quarantine.GetRecord(90)!.State);
        Assert.True(quarantine.TryReleaseNativeMapBit(90, LockerA, out _));
        Assert.True(quarantine.GetRecord(90)!.IsNativeMapFree);
        Assert.True(quarantine.TryAllocateRetiredPage(90, LockerA, isLaterLvAddition: true, out _));

        // M7: RequireSingleUserAndLaterLvAdd refuses an unregistered allocator while another single participant is active.
        var singleUserQuarantine = new RetiredPageQuarantine(
            RetiredPageReusePolicy.RequireSingleUserAndLaterLvAdd,
            ["evidence/r-lock-3-4-txn/write-lv-replace-reuse"]);
        singleUserQuarantine.RegisterParticipant(LockerB);
        singleUserQuarantine.RetirePage(91, LockerB);
        Assert.False(singleUserQuarantine.TryAllocateRetiredPage(91, LockerA, isLaterLvAddition: true, out _));
        Assert.True(singleUserQuarantine.TryAllocateRetiredPage(91, LockerB, isLaterLvAddition: true, out _));
    }

    [Fact]
    public void Gate4_regressions_M1_M5_multi_grant_suspension_and_released_grant_filtering()
    {
        // M1: Durable-open GrantNotification fault on step 2 MUST retain BOTH step 1 AND step 2 grants in RemainingReleaseObligations.
        int notifyCount = 0;
        var injector = new DelegateNetworkSessionFaultInjector((b, _, _, _) =>
        {
            if (b == NetworkFaultBoundary.GrantNotification && ++notifyCount == 2)
            {
                return new NetworkFaultInjectionDecision(true, b, NetworkChannelDisposition.DurableOpenPreservedEvidenceSuspended, Detail: "Durable suspend on step 2");
            }
            return NetworkFaultInjectionDecision.Pass(b);
        });
        var supervisor = new NetworkSessionSupervisor(SameFileId, SameSharePath, 88, faultInjector: injector);
        var coordinator = new SharedLockRequestCoordinator();
        var adapter = new PortableNativeRangeAdapter();
        var req = coordinator.ReserveRequest(
            LockerA, "owner-A", 1, 88, "SMB", [], [],
            [
                new NativeRangeRequest { RequestId = 801, Generation = 1, LogicalOwnerId = LockerA, FileSessionIncarnation = 88, ResourceNamespace = NativeResourceNamespace.DatabaseFile, Offset = 0x7000, Length = 1, SharedOrExclusive = NativeLockMode.Exclusive },
                new NativeRangeRequest { RequestId = 802, Generation = 1, LogicalOwnerId = LockerA, FileSessionIncarnation = 88, ResourceNamespace = NativeResourceNamespace.DatabaseFile, Offset = 0x7001, Length = 1, SharedOrExclusive = NativeLockMode.Exclusive },
            ],
            1, LockWaitPolicy.NoWait);

        LockRequestResult res = coordinator.AcquireResources(req, new LocalLockManager(), LockLifetime.Transaction, NoWaitScheduler.Instance, adapter, networkSupervisor: supervisor);
        Assert.False(res.Succeeded);
        Assert.Equal(LockRequestPrimaryOutcome.PlanUnresolved, res.Request.PrimaryOutcome);
        Assert.Equal(2, res.Grants!.RemainingReleaseObligations.Count);
        Assert.Equal(2, supervisor.SnapshotEvidence().RetainedGrantIds.Count);

        // M5: Cleanly releasing one grant drops it immediately from RetainedGrantIds and ConfirmedSurvivingGrants.
        Assert.True(coordinator.RetryRetainedReleases(req, res.Grants, adapter));
        Assert.Empty(supervisor.SnapshotEvidence().RetainedGrantIds);
    }

    [Fact]
    public void T_LOCK_47_lock_promotion_attempt_atomic_success_and_contention_retains_page_grants_without_early_commit()
    {
        NativeSharingProfile profile = CreateQualifiedPromotionProfile(promotionThreshold: 2);
        var adapter = new PortableNativeRangeAdapter();
        var localLocks = new LocalLockManager();
        var budget = new LockBudgetPolicy(maxLocksPerFile: 2);
        var tracker = new CoordinationMeasurementTracker();

        NativeGrant p1 = adapter.Acquire(new NativeRangeRequest
        {
            RequestId = 1,
            Generation = 1,
            LogicalOwnerId = LockerA,
            FileSessionIncarnation = 1,
            ResourceNamespace = NativeResourceNamespace.DatabaseFile,
            Offset = 0x100,
            Length = 1,
            SharedOrExclusive = NativeLockMode.Exclusive,
        }).Grant!;
        NativeGrant p2 = adapter.Acquire(new NativeRangeRequest
        {
            RequestId = 2,
            Generation = 1,
            LogicalOwnerId = LockerA,
            FileSessionIncarnation = 1,
            ResourceNamespace = NativeResourceNamespace.DatabaseFile,
            Offset = 0x101,
            Length = 1,
            SharedOrExclusive = NativeLockMode.Exclusive,
        }).Grant!;

        // Contention case: LockerB holds conflicting exclusive table range -> promotion fails with ACE 3260,
        // retains BOTH original page grants actively held, and NEVER commits early!
        NativeGrant blocker = adapter.Acquire(new NativeRangeRequest
        {
            RequestId = 3,
            Generation = 1,
            LogicalOwnerId = LockerB,
            FileSessionIncarnation = 1,
            ResourceNamespace = NativeResourceNamespace.DatabaseFile,
            Offset = 0x9000,
            Length = 1,
            SharedOrExclusive = NativeLockMode.Exclusive,
        }).Grant!;

        var tableReq = new NativeRangeRequest
        {
            RequestId = 4,
            Generation = 1,
            LogicalOwnerId = LockerA,
            FileSessionIncarnation = 1,
            ResourceNamespace = NativeResourceNamespace.DatabaseFile,
            Offset = 0x9000,
            Length = 1,
            SharedOrExclusive = NativeLockMode.Exclusive,
        };
        var contendedAttempt = new LockPromotionAttempt(LockerA, tableDefPage: 16, LockPromotionTrigger.LockBudgetThresholdExceeded, [p1, p2], tableReq);
        LockPromotionAttemptResult contended = contendedAttempt.Execute(profile, adapter, budget, localLocks, tracker: tracker);

        Assert.False(contended.Promoted);
        Assert.Equal(LockPromotionState.ContentionRolledBack, contended.State);
        Assert.True(contended.OriginalPageGrantsRetained);
        Assert.False(contended.CommittedEarly);
        Assert.Equal(3260, contended.DaoError);
        Assert.Equal(2, contended.RetainedPageGrants.Count);
        Assert.Equal(NativeGrantReleaseState.Active, p1.ReleaseState);
        Assert.Equal(NativeGrantReleaseState.Active, p2.ReleaseState);
        Assert.True(tracker.CaptureSnapshot().ContendedPageHits.GetValueOrDefault(16UL) >= 1);

        // Row-mode contention surfaces ACE 3218; same-process conflict surfaces ACE 3188!
        var rowModeAttempt = new LockPromotionAttempt(LockerA, 16, LockPromotionTrigger.SchemaOrBulkPromotionRequested, [p1, p2], tableReq, isRowLockGranularity: true);
        Assert.Equal(3218, rowModeAttempt.Execute(profile, adapter, budget).DaoError);
        var sameProcAttempt = new LockPromotionAttempt(LockerA, 16, LockPromotionTrigger.SchemaOrBulkPromotionRequested, [p1, p2], tableReq, isSameProcessConflictMode: true);
        Assert.Equal(3188, sameProcAttempt.Execute(profile, adapter, budget).DaoError);

        // Once LockerB releases table range, promotion succeeds atomically and releases p1 & p2 only AFTER table grant confirms.
        Assert.True(adapter.Release(blocker, LockerB).Succeeded);
        var successAttempt = new LockPromotionAttempt(LockerA, 16, LockPromotionTrigger.LockBudgetThresholdExceeded, [p1, p2], tableReq);
        LockPromotionAttemptResult promoted = successAttempt.Execute(profile, adapter, budget, localLocks, tracker: tracker);

        Assert.True(promoted.Promoted);
        Assert.Equal(LockPromotionState.Promoted, promoted.State);
        Assert.False(promoted.CommittedEarly);
        Assert.NotNull(promoted.TableGrant);
        Assert.Equal(NativeGrantReleaseState.Active, promoted.TableGrant!.ReleaseState);
        Assert.Equal(NativeGrantReleaseState.Released, p1.ReleaseState);
        Assert.Equal(NativeGrantReleaseState.Released, p2.ReleaseState);
    }

    [WindowsOnlyFact]
    [SupportedOSPlatform("windows")]
    public void SharedWriteProtocol_borrower_overload_wires_cleanly_with_WindowsNativeRangeAdapter()
    {
        string tempPath = Path.Combine(Path.GetTempPath(), $"calcdb-w93-borrow-{Guid.NewGuid():N}.bin");
        try
        {
            File.WriteAllBytes(tempPath, new byte[PageSize]);
            using WindowsFile dbFile = WindowsFile.Open(tempPath, Admission.SharedReadWrite).File!;
            using var adapter = new WindowsNativeRangeAdapter(dbFile, targetHandleOwner: "win-session");

            // Acquire one canonical shared range borrowed by BOTH LockerA and LockerB on the same WindowsFile handle.
            var reqA = new NativeRangeRequest
            {
                RequestId = 1,
                Generation = 1,
                LogicalOwnerId = LockerA,
                FileSessionIncarnation = 1,
                TargetHandleOwner = "win-session",
                ResourceNamespace = NativeResourceNamespace.DatabaseFile,
                Offset = 0x10000010,
                Length = 1,
                SharedOrExclusive = NativeLockMode.Shared,
            };
            var reqB = new NativeRangeRequest
            {
                RequestId = 2,
                Generation = 1,
                LogicalOwnerId = LockerB,
                FileSessionIncarnation = 1,
                TargetHandleOwner = "win-session",
                ResourceNamespace = NativeResourceNamespace.DatabaseFile,
                Offset = 0x10000010,
                Length = 1,
                SharedOrExclusive = NativeLockMode.Shared,
            };

            NativeRangeAcquireResult resA = adapter.Acquire(reqA, canonicalAliasGroup: "shared-slot");
            NativeRangeAcquireResult resB = adapter.Acquire(reqB, canonicalAliasGroup: "shared-slot");
            Assert.True(resA.Granted);
            Assert.True(resB.Granted);
            Assert.True(resB.BorrowedExisting);
            Assert.Same(resA.Grant, resB.Grant);

            // Promote via LockBudgetPolicy.TryPromotePageLocksToTable for LockerA ONLY: because SharedWriteProtocol
            // now invokes adapter.Release(grant, locker), LockerB's borrow keeps the underlying kernel grant ACTIVE!
            NativeSharingProfile profile = CreateQualifiedPromotionProfile(promotionThreshold: 1);
            var tableReq = new NativeRangeRequest
            {
                RequestId = 3,
                Generation = 1,
                LogicalOwnerId = LockerA,
                FileSessionIncarnation = 1,
                TargetHandleOwner = "win-session",
                ResourceNamespace = NativeResourceNamespace.DatabaseFile,
                Offset = 0x20000000,
                Length = 1,
                SharedOrExclusive = NativeLockMode.Exclusive,
            };
            LockPromotionOutcome outcome = LockBudgetPolicy.TryPromotePageLocksToTable(LockerA, [resA.Grant!], profile, adapter, tableReq);
            Assert.True(outcome.Promoted);
            Assert.Equal(NativeGrantReleaseState.Active, resA.Grant!.ReleaseState);
            Assert.True(resA.Grant!.HasBorrower(LockerB));
            Assert.False(resA.Grant!.HasBorrower(LockerA));

            // Releasing LockerB now unlocks the exact kernel range cleanly.
            Assert.True(adapter.Release(resA.Grant!, LockerB).Succeeded);
            Assert.Equal(NativeGrantReleaseState.Released, resA.Grant!.ReleaseState);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    [Fact]
    public void T_LOCK_60_long_reader_retention_charged_separately_and_reclaimed_without_leak_across_empty_generations()
    {
        var source = new MemoryPageSource(PageSize, 16);
        var cache = new PageCache(source, fileIncarnation: 70, pageSize: PageSize, frameCount: 32);
        var tracker = new CoordinationMeasurementTracker();

        // Prime page 5 into cache.
        using (PagePin p = cache.Pin(5).Pin!)
        {
            Assert.Equal((byte)5, p.Bytes[0]);
        }

        // Open a long-lived reader view, then overwrite page 5 through a publication so its old image is retained!
        ReadView longReader = cache.RegisterView().View!;
        tracker.RecordHistoricalViewRegistration();

        using (PrivateOverlay overlay = cache.CreateOverlay(LockerA))
        {
            Assert.True(overlay.Edit(5, new BytePatch(0, [0xAA])).Succeeded);
            Assert.True(cache.Publish(overlay, source).Succeeded);
        }

        CoordinationMeasurementCounters whileHeld = tracker.CaptureSnapshot(cache);
        Assert.True(whileHeld.RetainedImageBytes >= PageSize, $"Expected retained old image bytes >= {PageSize}, got {whileHeld.RetainedImageBytes}.");
        Assert.True(whileHeld.CacheResidentBytes >= whileHeld.RetainedImageBytes);
        Assert.Equal(1, whileHeld.RetentionAttribution["RegisteredViews"]);

        // Dispose the long reader and run 3 additional publication generations with NO active reader -> 0 retained leak!
        longReader.Dispose();
        for (int gen = 1; gen <= 3; gen++)
        {
            using PrivateOverlay ov = cache.CreateOverlay(LockerA);
            Assert.True(ov.Edit(5, new BytePatch(0, [(byte)(0xB0 + gen)])).Succeeded);
            Assert.True(cache.Publish(ov, source).Succeeded);
        }

        CoordinationMeasurementCounters afterNoReader = tracker.CaptureSnapshot(cache);
        Assert.Equal(0, afterNoReader.RetentionAttribution["RegisteredViews"]);
        Assert.Equal(0, afterNoReader.RetainedImageBytes);
    }
}
