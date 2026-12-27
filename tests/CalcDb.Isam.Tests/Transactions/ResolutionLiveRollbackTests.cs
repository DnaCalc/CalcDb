using System.Security.Cryptography;
using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Isam.Tests.Transactions;

/// <summary>
/// Wave 52 Track 2 ISAM coordinator tests covering the owned ResolutionAttempt/ResolutionReceipt state machine,
/// compiled live rollback and NeedsResolution lifting, multi-file FileIdentity-ordered outcome vectors,
/// Close handoff, spill budget isolation, and real ACCDB ISAM crash-cut export
/// (II-08 §§16–20, §23; II-09 §§12, 29; T-TXN-09, 18, 19, 31..37; T-LOCK-33, 56, 58, 65; T-ISAM-41).
/// </summary>
public sealed class ResolutionLiveRollbackTests
{
    private const int PageSize = 4096;
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    private sealed class FaultableMemoryFile : IPageSource, IPositionedFile, IPublicationTarget
    {
        private readonly Lock _lock = new();
        private readonly Dictionary<ulong, byte[]> _pages = [];

        public FaultableMemoryFile(ulong incarnation, FileIdentity identity, int initialPages = 32)
        {
            Incarnation = incarnation;
            Identity = identity;
            Extent = (ulong)PageSize * (ulong)initialPages;
        }

        public ulong Incarnation { get; }

        public FileIdentity Identity { get; }

        public ulong Extent { get; set; }

        public Func<ulong, bool>? FailWrites { get; set; }

        public bool FailFlush { get; set; }

        public Action<ulong>? BeforeWrite { get; set; }

        public static byte Marker(ulong page, ulong seed = 1) => (byte)(((page * 7) + seed) & 0xFF);

        public byte[] ReadPageCopy(ulong page)
        {
            lock (_lock)
            {
                return _pages.TryGetValue(page, out byte[]? existing) ? existing.ToArray() : DefaultBytes(page);
            }
        }

        public void SetPage(ulong page, byte[] bytes)
        {
            lock (_lock)
            {
                _pages[page] = bytes.ToArray();
            }
        }

        private byte[] DefaultBytes(ulong page)
        {
            byte[] buf = new byte[PageSize];
            if (page > 0)
            {
                buf.AsSpan().Fill(Marker(page, Incarnation));
            }
            return buf;
        }

        public PageLoad Load(ImageId image, Memory<byte> frame, CancellationToken cancellation = default)
        {
            byte[] page = ReadPageCopy(image.Page.PageNumber);
            page.CopyTo(frame.Span);
            return PageLoad.Complete;
        }

        public TransferReceipt ReadAt(ulong offset, Memory<byte> buffer, CancellationToken cancellation = default)
        {
            ulong page = offset / PageSize;
            int inPage = (int)(offset % PageSize);
            byte[] data = ReadPageCopy(page);
            data.AsSpan(inPage, buffer.Length).CopyTo(buffer.Span);
            return new TransferReceipt
            {
                FileIncarnation = Incarnation,
                RequestId = 1,
                RequestGeneration = 1,
                Attempted = new ByteRange(offset, offset + (ulong)buffer.Length),
                Status = TransferStatus.Complete,
                BackendReportedCount = (ulong)buffer.Length,
                ProvenPrefixBytes = (ulong)buffer.Length,
            };
        }

        public TransferReceipt WriteAt(ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default)
        {
            ulong page = offset / PageSize;
            int inPage = (int)(offset % PageSize);
            BeforeWrite?.Invoke(page);
            if (FailWrites?.Invoke(page) == true)
            {
                return new TransferReceipt
                {
                    FileIncarnation = Incarnation,
                    RequestId = 1,
                    RequestGeneration = 1,
                    Attempted = new ByteRange(offset, offset + (ulong)buffer.Length),
                    Status = TransferStatus.Failed,
                    ProvenPrefixBytes = 0,
                    NativeError = 1117,
                    PossibleEffect = new ByteRange(offset, offset + (ulong)buffer.Length),
                };
            }
            lock (_lock)
            {
                if (!_pages.TryGetValue(page, out byte[]? dest))
                {
                    dest = DefaultBytes(page);
                    _pages[page] = dest;
                }
                buffer.Span.CopyTo(dest.AsSpan(inPage));
            }
            return new TransferReceipt
            {
                FileIncarnation = Incarnation,
                RequestId = 1,
                RequestGeneration = 1,
                Attempted = new ByteRange(offset, offset + (ulong)buffer.Length),
                Status = TransferStatus.Complete,
                BackendReportedCount = (ulong)buffer.Length,
                ProvenPrefixBytes = (ulong)buffer.Length,
            };
        }

        public FileOperationResult Flush() =>
            FailFlush ? new FileOperationResult(false, 1117, "FlushFileBuffers") : FileOperationResult.Ok("flush");

        public ulong GetExtent() => Extent;

        public FileOperationResult SetExtent(ulong extent)
        {
            Extent = extent;
            return FileOperationResult.Ok("extent");
        }

        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            failure = null;
            return this;
        }

        public void Dispose()
        {
        }
    }

    private sealed class MultiFileTarget : IPublicationTarget
    {
        private readonly Dictionary<PageCache, IPositionedFile> _map = new(ReferenceEqualityComparer.Instance);

        public void Register(PageCache cache, IPositionedFile file) => _map[cache] = file;

        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            if (_map.TryGetValue(cache, out IPositionedFile? file))
            {
                failure = null;
                return file;
            }
            failure = "unregistered participant file";
            return null;
        }
    }

    private static byte[] Filled(byte value)
    {
        byte[] bytes = new byte[PageSize];
        bytes.AsSpan().Fill(value);
        return bytes;
    }

    private static bool All(ReadOnlySpan<byte> bytes, byte expected)
    {
        for (int i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] != expected)
            {
                return false;
            }
        }
        return true;
    }

    private static void StagePageEdit(TransactionCoordinator ws, PageCache cache, ulong page, byte value)
    {
        OperationFrame op = ws.BeginOperation(out MutationError? refused)!;
        Assert.Null(refused);
        Assert.True(op.Enlist(cache).Edit(page, new WholePage(Filled(value))).Succeeded);
        op.Complete(null);
    }

    [Fact]
    public void T_TXN_35_ResolutionAttempt_claims_immediately_and_settles_private_failures_across_callbacks_and_generations()
    {
        using var file = new FaultableMemoryFile(1, new FileIdentity("vol-a", "file-a", "test"));
        var cache = new PageCache(file, 1, PageSize, 16) { Identity = file.Identity };
        cache.NoteExtent(32);

        using var ws = new TransactionCoordinator(new LockerId(1))
        {
            Publisher = file,
            Clock = static () => TimeSpan.Zero,
        };

        // 1. Exception in OnPolicyBinding before any native effect: settles private claim, leaves cache clean, preserves Depth.
        Assert.Null(ws.BeginTrans());
        StagePageEdit(ws, cache, 17, 0xAA);
        ws.OnPolicyBinding = attempt =>
        {
            Assert.True(attempt.Claimed);
            Assert.Same(attempt, ws.ActiveResolutionAttempt);
            throw new InvalidOperationException("injected policy binding failure");
        };

        ResolutionReceipt rPolicyFail = ws.ResolveOutermost();
        Assert.Equal(ResolutionLogicalOutcome.PrivateFailure, rPolicyFail.LogicalScopeOutcome);
        Assert.Contains("policy binding failure", rPolicyFail.PrimaryError);
        Assert.Null(ws.ActiveResolutionAttempt);
        Assert.Empty(ws.UnresolvedAttempts);
        Assert.False(rPolicyFail.NativeSurvivalEvidence.HasNativeEffects);
        ws.OnPolicyBinding = null;

        // 2. Incarnation/generation change after OnAfterPreparation aborts cleanly before native writes!
        ws.OnAfterPreparation = _ => ws.BumpOwnerGeneration();
        ResolutionReceipt rGenChanged = ws.ResolveOutermost();
        Assert.Equal(ResolutionLogicalOutcome.PrivateFailure, rGenChanged.LogicalScopeOutcome);
        Assert.Contains("generation changed", rGenChanged.PrimaryError);
        Assert.Null(ws.ActiveResolutionAttempt);
        Assert.Empty(ws.UnresolvedAttempts);
        Assert.True(All(file.ReadPageCopy(17), FaultableMemoryFile.Marker(17, 1)));
        ws.OnAfterPreparation = null;

        // 3. Re-trying cleanly succeeds now that the prior private claims settled.
        ResolutionReceipt rOk = ws.ResolveOutermost();
        Assert.Equal(ResolutionLogicalOutcome.Committed, rOk.LogicalScopeOutcome);
        Assert.Null(ws.ActiveResolutionAttempt);
        Assert.True(All(file.ReadPageCopy(17), 0xAA));
    }

    [Fact]
    public void T_TXN_36_T_LOCK_65_Success_drains_DeferredReleaseQueue_opening_fresh_ReadView_while_failure_restricts_only_failed_domain()
    {
        using var fileA = new FaultableMemoryFile(1, new FileIdentity("vol-a", "a", "test"));
        using var fileB = new FaultableMemoryFile(2, new FileIdentity("vol-b", "b", "test"));
        var cacheA = new PageCache(fileA, 1, PageSize, 16) { Identity = fileA.Identity };
        var cacheB = new PageCache(fileB, 2, PageSize, 16) { Identity = fileB.Identity };
        cacheA.NoteExtent(32);
        cacheB.NoteExtent(32);

        var target = new MultiFileTarget();
        target.Register(cacheA, fileA);
        target.Register(cacheB, fileB);

        using var ws = new TransactionCoordinator(new LockerId(1))
        {
            Publisher = target,
            Clock = static () => TimeSpan.Zero,
        };

        // 1. Success path: deferred destructor opens a fresh ReadView without hitting ViewAdmissionHold / publication gate.
        Assert.Null(ws.BeginTrans());
        StagePageEdit(ws, cacheA, 17, 0x55);
        bool destructorOpenedFreshView = false;
        ws.QueueDeferredRelease(() =>
        {
            ViewResult view = cacheA.RegisterView();
            Assert.True(view.Succeeded);
            using ReadView rv = view.View!;
            using PagePin p = rv.Pin(17).Pin!;
            destructorOpenedFreshView = All(p.Bytes, 0x55);
        });

        ResolutionReceipt rOk = ws.ResolveOutermost();
        Assert.Equal(ResolutionLogicalOutcome.Committed, rOk.LogicalScopeOutcome);
        Assert.Contains(ResolutionNodeKind.DeferredReleasesDrained, rOk.CompletedLogicalNodes);
        Assert.True(destructorOpenedFreshView);

        // 2. Failure path: fileA completes, fileB fails mid-write -> ONLY fileB's domain is restricted, fileA stays open.
        fileB.FailWrites = page => page == 18;
        Assert.Null(ws.BeginTrans());
        StagePageEdit(ws, cacheA, 17, 0x66);
        StagePageEdit(ws, cacheB, 17, 0x77);
        StagePageEdit(ws, cacheB, 18, 0x88);

        ResolutionReceipt rFail = ws.ResolveOutermost();
        Assert.Equal(ResolutionLogicalOutcome.PartialFailure, rFail.LogicalScopeOutcome);
        Assert.Equal(2, rFail.Participants.Count);
        Assert.False(rFail.Participants[0].DomainRestricted); // cacheA completed cleanly
        Assert.True(rFail.Participants[1].DomainRestricted);  // cacheB restricted

        // File A remains usable for independent readers; File B stays restricted until explicitly resolved.
        using (ReadView okA = cacheA.RegisterView().View!)
        {
            using PagePin pA = okA.Pin(17).Pin!;
            Assert.True(All(pA.Bytes, 0x66));
        }
        Assert.Equal(ViewFailureKind.Restricted, cacheB.RegisterView().Failure);

        fileB.FailWrites = null;
        ResolutionReceipt rbB = ws.ResolveLiveRollback();
        Assert.Equal(ResolutionLogicalOutcome.RolledBack, rbB.LogicalScopeOutcome);
        Assert.True(All(fileB.ReadPageCopy(17), FaultableMemoryFile.Marker(17, 2)));
        Assert.True(All(fileA.ReadPageCopy(17), 0x66)); // File A's committed bytes stay preserved
    }

    [Fact]
    public void T_TXN_37_ReturnEvidence_distinguishes_ReturnPrepared_AdapterHandoff_and_empty_commit_ResolveFrames()
    {
        using var file = new FaultableMemoryFile(1, new FileIdentity("vol-a", "a", "test"));
        var cache = new PageCache(file, 1, PageSize, 16) { Identity = file.Identity };
        cache.NoteExtent(32);

        using var ws = new TransactionCoordinator(new LockerId(1))
        {
            Publisher = file,
            Clock = static () => TimeSpan.Zero,
        };

        // 1. Non-empty commit failing in OnReturnPreparing preserves Committed logical outcome & NativeSurvivalEvidence.
        Assert.Null(ws.BeginTrans());
        StagePageEdit(ws, cache, 17, 0xC1);
        ws.OnReturnPreparing = _ => throw new InvalidOperationException("return buffer alloc failed");

        ResolutionReceipt rPrepFail = ws.ResolveOutermost();
        Assert.Equal(ResolutionLogicalOutcome.Committed, rPrepFail.LogicalScopeOutcome);
        Assert.True(rPrepFail.NativeSurvivalEvidence.HasNativeEffects);
        Assert.False(rPrepFail.Return.ReturnPrepared);
        Assert.False(rPrepFail.Return.AdapterHandoff);
        Assert.False(rPrepFail.Return.CallerObservedReturn);
        Assert.Contains("return buffer alloc failed", rPrepFail.Return.ReturnPreparationError);
        ws.OnReturnPreparing = null;

        // 2. Failing in OnAdapterHandingOff records ReturnPrepared = true, AdapterHandoff = false.
        Assert.Null(ws.BeginTrans());
        StagePageEdit(ws, cache, 18, 0xC2);
        ws.OnAdapterHandingOff = _ => throw new InvalidOperationException("COM variant marshal failed");

        ResolutionReceipt rHandoffFail = ws.ResolveOutermost();
        Assert.Equal(ResolutionLogicalOutcome.Committed, rHandoffFail.LogicalScopeOutcome);
        Assert.True(rHandoffFail.Return.ReturnPrepared);
        Assert.False(rHandoffFail.Return.AdapterHandoff);
        Assert.False(rHandoffFail.Return.CallerObservedReturn);
        Assert.Contains("COM variant marshal failed", rHandoffFail.Return.AdapterHandoffError);
        ResolutionReceipt observed = ws.RecordCallerObservedReturn(rHandoffFail);
        Assert.True(observed.Return.CallerObservedReturn);
        ws.OnAdapterHandingOff = null;

        // 3. Empty outer commit failing in return after ResolveFrames keeps the depth transition (1 -> 0).
        Assert.Null(ws.BeginTrans());
        Assert.Equal(1, ws.Depth);
        ws.OnAdapterHandingOff = _ => throw new InvalidOperationException("empty commit handoff failed");

        ResolutionReceipt rEmpty = ws.ResolveOutermost();
        Assert.True(rEmpty.IsEmptyCommit);
        Assert.Equal(ResolutionLogicalOutcome.Committed, rEmpty.LogicalScopeOutcome);
        Assert.Contains(ResolutionNodeKind.ResolveFrames, rEmpty.CompletedLogicalNodes);
        Assert.True(rEmpty.Return.ReturnPrepared);
        Assert.False(rEmpty.Return.AdapterHandoff);
        Assert.Equal(0, rEmpty.ResultingDepth);
        Assert.Equal(0, ws.Depth);
        ws.OnAdapterHandingOff = null;

        // Subsequent transaction opens and commits cleanly from preserved depth 0.
        Assert.Null(ws.BeginTrans());
        Assert.Equal(1, ws.Depth);
        Assert.True(ws.CommitTrans().Succeeded);
        Assert.Equal(0, ws.Depth);
    }

    [Fact]
    public void T_TXN_09_T_LOCK_33_MultiFile_participants_resolve_in_FileIdentity_order_with_per_participant_outcome_vector()
    {
        using var fileC = new FaultableMemoryFile(3, new FileIdentity("vol-c", "file-c", "test"));
        using var fileA = new FaultableMemoryFile(1, new FileIdentity("vol-a", "file-a", "test"));
        using var fileB = new FaultableMemoryFile(2, new FileIdentity("vol-b", "file-b", "test"));
        var cacheC = new PageCache(fileC, 3, PageSize, 16) { Identity = fileC.Identity };
        var cacheA = new PageCache(fileA, 1, PageSize, 16) { Identity = fileA.Identity };
        var cacheB = new PageCache(fileB, 2, PageSize, 16) { Identity = fileB.Identity };
        cacheC.NoteExtent(32);
        cacheA.NoteExtent(32);
        cacheB.NoteExtent(32);

        var target = new MultiFileTarget();
        target.Register(cacheC, fileC);
        target.Register(cacheA, fileA);
        target.Register(cacheB, fileB);

        using var ws = new TransactionCoordinator(new LockerId(1))
        {
            Publisher = target,
            Clock = static () => TimeSpan.Zero,
        };

        // Enlist out of order: C, then A, then B! Sorted FileIdentity order MUST be A, B, C.
        Assert.Null(ws.BeginTrans());
        StagePageEdit(ws, cacheC, 17, 0x33);
        StagePageEdit(ws, cacheA, 17, 0x11);
        StagePageEdit(ws, cacheB, 17, 0x22);
        StagePageEdit(ws, cacheB, 18, 0x29);

        // Fail file B mid-write on page 18 so A completed, B is Uncertain/FailedAfterEffects, and C stayed Untouched!
        fileB.FailWrites = page => page == 18;
        ResolutionReceipt receipt = ws.ResolveOutermost();

        Assert.Equal(ResolutionLogicalOutcome.PartialFailure, receipt.LogicalScopeOutcome);
        Assert.Equal(3, receipt.Participants.Count);
        Assert.Equal("vol-a", receipt.Participants[0].Identity?.VolumeSerial);
        Assert.Equal("vol-b", receipt.Participants[1].Identity?.VolumeSerial);
        Assert.Equal("vol-c", receipt.Participants[2].Identity?.VolumeSerial);

        Assert.Equal(ParticipantOutcomeKind.Completed, receipt.Participants[0].Outcome);
        Assert.False(receipt.Participants[0].DomainRestricted);
        Assert.True(All(fileA.ReadPageCopy(17), 0x11));

        Assert.True(receipt.Participants[1].Outcome is ParticipantOutcomeKind.Uncertain or ParticipantOutcomeKind.FailedAfterEffects);
        Assert.True(receipt.Participants[1].DomainRestricted);

        Assert.Equal(ParticipantOutcomeKind.Untouched, receipt.Participants[2].Outcome);
        Assert.False(receipt.Participants[2].DomainRestricted);
        Assert.True(All(fileC.ReadPageCopy(17), FaultableMemoryFile.Marker(17, 3)));

        // Resolve only B without erasing A's committed work!
        fileB.FailWrites = null;
        ResolutionReceipt rbReceipt = ws.ResolveLiveRollback();
        Assert.Equal(ResolutionLogicalOutcome.RolledBack, rbReceipt.LogicalScopeOutcome);
        Assert.True(All(fileA.ReadPageCopy(17), 0x11));
        Assert.True(All(fileB.ReadPageCopy(17), FaultableMemoryFile.Marker(17, 2)));
        Assert.True(All(fileB.ReadPageCopy(18), FaultableMemoryFile.Marker(18, 2)));
    }

    [Fact]
    public void T_TXN_31_T_TXN_32_T_TXN_33_ResolveLiveRollback_handles_rollback_failure_then_retry_while_preserving_other_locker()
    {
        using var file = new FaultableMemoryFile(1, new FileIdentity("vol-a", "a", "test"));
        var cache = new PageCache(file, 1, PageSize, 16) { Identity = file.Identity };
        cache.NoteExtent(32);

        // Locker 2 commits page 25 first.
        using (var other = new TransactionCoordinator(new LockerId(2)) { Publisher = file, Clock = static () => TimeSpan.Zero })
        {
            Assert.Null(other.BeginTrans());
            StagePageEdit(other, cache, 25, 0x99);
            Assert.Equal(ResolutionLogicalOutcome.Committed, other.ResolveOutermost().LogicalScopeOutcome);
        }

        // Locker 1 writes pages 17 and 18 with FailFlush -> NeedsResolution.
        using var ws = new TransactionCoordinator(new LockerId(1))
        {
            Publisher = file,
            Clock = static () => TimeSpan.Zero,
        };
        file.FailFlush = true;
        Assert.Null(ws.BeginTrans());
        StagePageEdit(ws, cache, 17, 0xA1);
        StagePageEdit(ws, cache, 18, 0xA2);
        ResolutionReceipt initial = ws.ResolveOutermost(forceFlush: true);

        Assert.NotEqual(ResolutionLogicalOutcome.Committed, initial.LogicalScopeOutcome);
        Assert.Single(ws.UnresolvedAttempts);
        Assert.True(initial.NativeSurvivalEvidence.RequiredFlushFailed);
        Assert.True(All(file.ReadPageCopy(17), 0xA1));

        // Fail rollback itself via FlushFileBuffers -> RollbackFailed, NeedsResolution stays latched.
        file.FailFlush = true;
        ResolutionReceipt failedRb = ws.ResolveLiveRollback(ProgramPolicy.CrashOrderData with { FinalFlush = true });
        Assert.Equal(ResolutionLogicalOutcome.RollbackFailed, failedRb.LogicalScopeOutcome);
        Assert.Equal(ParticipantOutcomeKind.RollbackFailed, failedRb.Participants[0].Outcome);
        Assert.True(failedRb.IsRollback);
        Assert.Single(ws.UnresolvedAttempts);
        Assert.Equal(ViewFailureKind.Restricted, cache.RegisterView().Failure);

        // Clear fault and retry -> lifts NeedsResolution, restores pages 17/18, preserves Locker 2's page 25!
        file.FailFlush = false;
        ResolutionReceipt okRb = ws.ResolveLiveRollback();
        Assert.Equal(ResolutionLogicalOutcome.RolledBack, okRb.LogicalScopeOutcome);
        Assert.Empty(ws.UnresolvedAttempts);
        Assert.True(All(file.ReadPageCopy(17), FaultableMemoryFile.Marker(17, 1)));
        Assert.True(All(file.ReadPageCopy(18), FaultableMemoryFile.Marker(18, 1)));
        Assert.True(All(file.ReadPageCopy(25), 0x99));
    }

    [Fact]
    public async Task T_LOCK_56_T_LOCK_58_Close_racing_active_publication_hands_off_single_owner_without_rival_rollback()
    {
        // Case 1: Reentrant Close inside active ResolveOutermost on the same thread hands off cleanly without self-deadlock.
        using (var file = new FaultableMemoryFile(1, new FileIdentity("vol-a", "a", "test")))
        {
            var cache = new PageCache(file, 1, PageSize, 16) { Identity = file.Identity };
            cache.NoteExtent(32);
            using var ws = new TransactionCoordinator(new LockerId(1))
            {
                Publisher = file,
                Clock = static () => TimeSpan.Zero,
            };
            Assert.Null(ws.BeginTrans());
            StagePageEdit(ws, cache, 17, 0xD1);
            StagePageEdit(ws, cache, 18, 0xD2);

            bool sawCloseHandedOff = false;
            ws.OnAfterPreparation = attempt =>
            {
                ws.Close(); // reentrant Close on active publication thread
                sawCloseHandedOff = attempt.CloseHandedOff;
            };
            ResolutionReceipt receipt = ws.ResolveOutermost();
            Assert.True(sawCloseHandedOff);
            Assert.Equal(ResolutionLogicalOutcome.PrivateFailure, receipt.LogicalScopeOutcome);
            Assert.True(ws.IsOrdinaryAdmissionClosed);
            Assert.Equal(0, ws.Depth);
        }

        // Case 2: Concurrent CloseWithResolution waits for in-flight NeedsResolution and drives one live rollback.
        using (var file = new FaultableMemoryFile(1, new FileIdentity("vol-b", "b", "test")))
        {
            var cache = new PageCache(file, 1, PageSize, 16) { Identity = file.Identity };
            cache.NoteExtent(32);
            using var ws = new TransactionCoordinator(new LockerId(1))
            {
                Publisher = file,
                Clock = static () => TimeSpan.Zero,
            };
            Assert.Null(ws.BeginTrans());
            StagePageEdit(ws, cache, 17, 0xE1);
            StagePageEdit(ws, cache, 18, 0xE2);

            using var writeEntered = new ManualResetEventSlim(false);
            using var allowFinish = new ManualResetEventSlim(false);
            int page18Failures = 0;
            file.FailWrites = page => page == 18 && Interlocked.Increment(ref page18Failures) == 1;
            file.BeforeWrite = page =>
            {
                if (page == 17 && Volatile.Read(ref page18Failures) == 0)
                {
                    writeEntered.Set();
                    allowFinish.Wait(TimeSpan.FromSeconds(20));
                }
            };

            Task<ResolutionReceipt> commitTask = Task.Factory.StartNew(() => ws.ResolveOutermost(), TaskCreationOptions.LongRunning);
            Assert.True(writeEntered.Wait(TimeSpan.FromSeconds(20)));

            Task<ResolutionReceipt?> closeTask = Task.Factory.StartNew(() => ws.CloseWithResolution(ProgramPolicy.CrashOrderIndex), TaskCreationOptions.LongRunning);
            Assert.True(SpinWait.SpinUntil(() => ws.IsOrdinaryAdmissionClosed, TimeSpan.FromSeconds(20)));
            allowFinish.Set();

            ResolutionReceipt commitReceipt = await commitTask.WaitAsync(TimeSpan.FromSeconds(20));
            ResolutionReceipt? closeReceipt = await closeTask.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.NotEqual(ResolutionLogicalOutcome.Committed, commitReceipt.LogicalScopeOutcome);
            Assert.NotNull(closeReceipt);
            Assert.Equal(ResolutionLogicalOutcome.RolledBack, closeReceipt!.LogicalScopeOutcome);
            Assert.Equal(ProgramPolicy.CrashOrderIndex.Name, closeReceipt.Participants[0].Program!.Policy.Name);
            Assert.Empty(ws.UnresolvedAttempts);
            Assert.True(All(file.ReadPageCopy(17), FaultableMemoryFile.Marker(17, 1)));
        }
    }

    [Fact]
    public void T_TXN_09_T_TXN_35_Cancel_between_multi_file_participants_returns_PartialFailure_and_keeps_remaining_private()
    {
        using var fileA = new FaultableMemoryFile(1, new FileIdentity("vol-a", "a", "test"));
        using var fileB = new FaultableMemoryFile(2, new FileIdentity("vol-b", "b", "test"));
        var cacheA = new PageCache(fileA, 1, PageSize, 16) { Identity = fileA.Identity };
        var cacheB = new PageCache(fileB, 2, PageSize, 16) { Identity = fileB.Identity };
        cacheA.NoteExtent(32);
        cacheB.NoteExtent(32);

        var target = new MultiFileTarget();
        target.Register(cacheA, fileA);
        target.Register(cacheB, fileB);

        using var ws = new TransactionCoordinator(new LockerId(1))
        {
            Publisher = target,
            Clock = static () => TimeSpan.Zero,
        };
        Assert.Null(ws.BeginTrans());
        StagePageEdit(ws, cacheA, 17, 0x11);
        StagePageEdit(ws, cacheB, 17, 0x22);

        // Request cancellation while participant A writes (between A's write and B's start).
        using var cts = new CancellationTokenSource();
        fileA.BeforeWrite = _ => cts.Cancel();

        ResolutionReceipt receipt = ws.ResolveOutermost(classify: _ => CancelDecision.Continue, cancellation: cts.Token);
        fileA.BeforeWrite = null;
        Assert.Equal(ResolutionLogicalOutcome.PartialFailure, receipt.LogicalScopeOutcome);
        Assert.Equal(2, receipt.Participants.Count);
        Assert.Equal(ParticipantOutcomeKind.Completed, receipt.Participants[0].Outcome);
        Assert.Equal(ParticipantOutcomeKind.Untouched, receipt.Participants[1].Outcome);
        Assert.True(All(fileA.ReadPageCopy(17), 0x11));
        Assert.True(All(fileB.ReadPageCopy(17), FaultableMemoryFile.Marker(17, 2)));
        Assert.True(ws.HasParticipant(cacheB));

        // Follow-up resolve completes remaining untouched participant B cleanly.
        ResolutionReceipt followUp = ws.ResolveOutermost();
        Assert.Equal(ResolutionLogicalOutcome.Committed, followUp.LogicalScopeOutcome);
        Assert.True(All(fileB.ReadPageCopy(17), 0x22));
    }

    [Fact]
    public void T_TXN_18_T_TXN_19_Spill_and_frame_budgets_stay_isolated_across_private_and_published_resolutions()
    {
        using var file = new FaultableMemoryFile(1, new FileIdentity("vol-a", "a", "test"));
        using var spillBacking = new MemoryDatabaseFile([], PageSize, 99);
        using var spill = new PositionedSpillStore(spillBacking, PageSize);
        // Tight cache capacity (4 frames) with a spill backing store; dirtying 6 pages forces spill usage cleanly.
        var cache = new PageCache(file, 1, PageSize, 4, spill: spill) { Identity = file.Identity };
        cache.NoteExtent(32);

        using var ws = new TransactionCoordinator(new LockerId(1))
        {
            Publisher = file,
            Clock = static () => TimeSpan.Zero,
        };

        // Private rollback over spilled pages releases spill/overlay without touching disk or frame conservation.
        Assert.Null(ws.BeginTrans());
        for (ulong pg = 10; pg < 16; pg++)
        {
            StagePageEdit(ws, cache, pg, (byte)(0x70 + pg));
        }
        Assert.True(ws.Rollback().Succeeded);

        // Subsequent commit of 6 pages with spill succeeds and leaves file/cache healthy.
        Assert.Null(ws.BeginTrans());
        for (ulong pg = 10; pg < 16; pg++)
        {
            StagePageEdit(ws, cache, pg, (byte)(0x80 + pg));
        }
        ResolutionReceipt r = ws.ResolveOutermost();
        Assert.Equal(ResolutionLogicalOutcome.Committed, r.LogicalScopeOutcome);
        for (ulong pg = 10; pg < 16; pg++)
        {
            Assert.True(All(file.ReadPageCopy(pg), (byte)(0x80 + pg)));
        }
    }

    [Fact]
    public void T_ISAM_41_Real_ACCDB_publication_crash_cuts_export_openable_images_with_counter_progression()
    {
        string root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "CalcDb.slnx")))
        {
            root = Path.GetDirectoryName(root)!;
        }
        string relPath = "evidence/r-q68-ready-gate/adox-autogenerate-and-ado-ddl-guid-accdb/r-q68-ready-gate.adox-autogenerate-and-ado-ddl-guid-accdb.4081d67d77.a1.json";
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(Path.Combine(root, relPath));
        HandleEvent ev = record.Capture!.Events.OfType<HandleEvent>()
            .First(e => e.Op == "read" && e.Handle == "pgm0" && e.Bytes is { Length: > 0 });
        byte[] initialBytes = Convert.FromHexString(ev.Bytes!);
        Assert.Equal(ev.BytesSha256, Convert.ToHexStringLower(SHA256.HashData(initialBytes)));

        var memFile = new MemoryDatabaseFile([.. initialBytes], PageSize, 1);
        var cache = new PageCache(memFile, 1, PageSize, 64) { Identity = memFile.Identity };
        cache.NoteExtent(memFile.PageCount);

        DatabaseHeader initialHeader = DatabaseHeader.Decode(initialBytes.AsSpan(0, PageSize), D);
        ulong initialCounter = D.Header.CommitCounterFor(exclusive: false, secondarySlot: false).Read(initialBytes.AsSpan(0, PageSize));

        CatalogSnapshot initialCat = CatalogBootstrap.Open(cache, D, memFile.PageCount, out _, readProperties: true)!;
        CatalogEntry sEntry = initialCat.LocalTables(D).Single(e => e.Name == "S");
        TableDefinition sDef = TableDefDecoder.Decode(
            TableDefSegmentView.Open((uint)sEntry.Id, p => { using PagePin? pin = cache.Pin(p).Pin; return pin?.Bytes.ToArray(); }, D, 16, out _)!,
            (uint)sEntry.Id,
            D,
            out _)!;
        var binder = new ExpressionRuleBinder(new ExpressionContext(7177, TextCompareMode.Database, DatabaseCollation.For(initialHeader.SortOrder), ExpressionUse.Query));
        PropertyBlob? sProps = sEntry.Properties is { Length: > 0 } ? PropertyBlob.Read(sEntry.Properties, out _) : null;
        using MutationSemantics sSem = MutationSemantics.Compile("S", sDef, sProps, binder, D.IndexDescriptor);
        var sCtx = new TableEditContext(
            sSem,
            new StoredUniqueProbe(cache, D, sDef, memFile.PageCount),
            7177,
            hasRelationships: false,
            footprints: new TableFootprints(cache, D, sDef, memFile.PageCount));

        using var ws = new TransactionCoordinator(new LockerId(1))
        {
            Publisher = new MultiFileTargetAdapter(cache, memFile),
            Clock = static () => TimeSpan.Zero,
        };
        Assert.Null(ws.BeginTrans());
        using (var cur = TableCursor.Open(new PageSource(cache, ws), D, sDef, memFile.PageCount, 1, out _)!)
        using (var frame = new EditFrame(sCtx, cur, ws) { ConflictSource = MutationErrorSource.Database })
        {
            cur.MoveFirst();
            Assert.False(cur.Eof);
            Assert.True(frame.Edit().Succeeded);
            frame.AssignNative(sDef.Columns.Single(c => c.Name == "V"), new NativeValue(NativeKind.Text) { Text = "cut" });
            UpdateOutcome u = frame.Update();
            Assert.True(u.Succeeded, u.Error?.Describe() ?? u.Detail ?? "update failed");
        }

        ResolutionReceipt receipt = ws.ResolveOutermost();
        Assert.Equal(ResolutionLogicalOutcome.Committed, receipt.LogicalScopeOutcome);
        NativeProgram program = Assert.Single(ws.Publications).Program;

        CrashCutEnumeration enumeration = CrashCutExporter.Enumerate(
            initialBytes,
            program,
            model: new CrashCutModel { AllowWholePageReordering = false });

        string outDir = Path.Combine(Path.GetTempPath(), "calcdb-isam41-" + Guid.NewGuid().ToString("N"));
        try
        {
            TestCrashCutExportResult manifest = HostEffectTestHelpers.ExportCrashCutsToDirectory(enumeration, outDir);
            Assert.NotEmpty(manifest.ImageFiles);

            bool sawInitialCounter = false;
            bool sawIncrementedCounter = false;
            foreach (string imagePath in manifest.ImageFiles)
            {
                byte[] cutBytes = File.ReadAllBytes(imagePath);
                DatabaseHeader header = DatabaseHeader.Decode(cutBytes.AsSpan(0, PageSize), D);
                Assert.Equal(initialHeader.SortOrder, header.SortOrder);
                ulong c = D.Header.CommitCounterFor(exclusive: false, secondarySlot: false).Read(cutBytes.AsSpan(0, PageSize));
                if (c == initialCounter)
                {
                    sawInitialCounter = true;
                }
                else if (c == unchecked((ushort)(initialCounter + 1)))
                {
                    sawIncrementedCounter = true;
                }

                // Every exported cut opens cleanly through CatalogBootstrap (valid TDef/MSysObjects consistency).
                var cutFile = new MemoryDatabaseFile(cutBytes, PageSize, 99);
                var cutCache = new PageCache(cutFile, 99, PageSize, 64);
                CatalogSnapshot? cat = CatalogBootstrap.Open(cutCache, D, cutFile.PageCount, out CatalogFailure? openErr);
                Assert.True(cat is not null, openErr?.ToString());
            }
            Assert.True(sawInitialCounter);
            Assert.True(sawIncrementedCounter);
        }
        finally
        {
            if (Directory.Exists(outDir))
            {
                Directory.Delete(outDir, recursive: true);
            }
        }
    }

    private sealed class MultiFileTargetAdapter(PageCache expectedCache, IPositionedFile file) : IPublicationTarget
    {
        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            if (ReferenceEquals(cache, expectedCache))
            {
                failure = null;
                return file;
            }
            failure = "unexpected cache";
            return null;
        }
    }
}
