namespace CalcDb.Storage.Tests;

/// <summary>
/// W-11/external-coherent-read (q4mx, II-09 §§7, 20–22): portable native range protocol, sharing profiles,
/// read certificates, bounded capture, and certificate-bound cache invalidation (T-LOCK-34..38).
/// </summary>
public sealed class ExternalCoherenceTests
{
    private const int PageSize = 4096;

    private static NativeResourceRecipe QualifiedRecipe(
        NativeIntentRole role,
        int orderRank,
        string aliasGroup,
        NativeLockMode mode = NativeLockMode.Shared,
        NativeResourceNamespace ns = NativeResourceNamespace.LockFile,
        Func<ExternalResourceTarget, (ulong Offset, ulong Length)>? rule = null,
        IReadOnlyList<NativeIntentRole>? constraints = null) =>
        new()
        {
            Role = role,
            CanonicalAliasGroup = aliasGroup,
            NativeHandleRole = ns,
            OrderRank = orderRank,
            OrderConstraints = constraints ?? [],
            OffsetAndLengthRuleDescription = $"Capture-backed range rule for {role}",
            OffsetAndLengthRule = rule ?? (t => (0x100000UL + (t.PageNumber * 4UL), 1UL)),
            Mode = mode,
            SupportingCaptureIds = ["r-q70-rlock3", "r-q2-cat-txn-lock"],
            QualifiedEnvironment = "Windows 11 x64 ACE 16.0 shared",
        };

    private static NativeSharingProfile CreateQualifiedProfile(
        bool isIdentityQualified = false,
        string requestedPublicSetting = "LockEdits=True",
        string effectiveObservedSetting = "PageModeFirstOpener+SharedReaderLease",
        IReadOnlyList<NativeResourceRecipe>? recipes = null,
        IReadOnlyDictionary<string, string>? aliases = null)
    {
        return new NativeSharingProfile
        {
            EngineAndFileContext = new NativeEngineAndFileContext("ACE16", "ACCDB", "PageMode", PageToTablePromotionThreshold: null),
            ActiveOpenMode = NativeOpenMode.SharedReadWrite,
            ProfileGeneration = 1,
            RequestedPublicSetting = requestedPublicSetting,
            EffectiveObservedSetting = effectiveObservedSetting,
            InferredRecipe = "Observed read-window lease discipline without assuming kernel lock internals",
            ResourceRecipes = recipes ?? [
                QualifiedRecipe(NativeIntentRole.ReadTopology, 1, "topology-group"),
                QualifiedRecipe(NativeIntentRole.IndexStructure, 2, "index-group", constraints: [NativeIntentRole.ReadTopology]),
                QualifiedRecipe(NativeIntentRole.Allocator, 3, "alloc-group"),
            ],
            CanonicalAliases = aliases ?? new Dictionary<string, string>(StringComparer.Ordinal),
            ReadWindowRecipe = new("READ-PATH/READ-WINDOW", true, ["r-q70-rlock3/read-path-index-relocate-coherence"]),
            SourceRefreshRecipe = new("READ-REFRESH", true, ["r-q2-cat-txn-lock/read-refresh-fine-grid"]),
            IdentityRecipe = isIdentityQualified
                ? new("READ-ID", true, ["r-q-cat-txn-lock/read-id-delete-reinsert-late"])
                : new("READ-ID", false, ["r-q-cat-txn-lock/read-id-delete-reinsert-late"], "Same-slot external reuse identity counter is unqualified."),
            EditAndUpdateRecipes = new("EDIT-PESSIMISTIC", true, ["r-lock-3-4-txn/read-role-edit-existing-readers"]),
            StructuralAndAllocationRecipes = new("STRUCTURAL", true, ["r-q70-rlock3/read-path-index-relocate-coherence"]),
            PublicationAndRollbackRecipes = new("PUBLICATION", true, ["r-q70-rlock3/read-life-close-clone-rollback"]),
            FailureAndClosePolicy = new("READ-LIFE", true, ["r-q70-rlock3/read-life-close-clone-rollback"]),
        };
    }

    private delegate ExternalValidationOutcome ValidateDelegate(
        ExternalResourceTarget target,
        ReadOnlySpan<byte> pageBytes,
        ExternalCaptureContext context);

    private sealed class DelegateValidator(ValidateDelegate handler)
        : IExternalReferenceValidator
    {
        public ExternalValidationOutcome ValidateAndDiscover(
            in ExternalResourceTarget target,
            ReadOnlySpan<byte> pageBytes,
            in ExternalCaptureContext context) =>
            handler(target, pageBytes, context);
    }

    [Fact]
    public void Native_range_requests_preserve_64bit_boundaries_namespaces_and_non_merging_grants()
    {
        Assert.True(NativeRangeAddress.TryComputeEnd(0xFFFFFFF0UL, 0x30UL, out ulong highEnd));
        Assert.Equal(0x100000020UL, highEnd);
        NativeRangeAddress.SplitWords(0x1_0000_0020UL, out uint lo, out uint hi);
        Assert.Equal(0x00000020U, lo);
        Assert.Equal(0x00000001U, hi);
        Assert.False(NativeRangeAddress.TryComputeEnd(ulong.MaxValue - 4, 8, out _));
        Assert.False(NativeRangeAddress.TryComputeEnd(0x100UL, 0UL, out _));

        var adapter = new PortableNativeRangeAdapter();
        var ownerA = new LockerId(1);
        var ownerB = new LockerId(2);

        // Adjacent grants [0x100, 0x120) and [0x120, 0x140) must remain separate grants (II-09 §7 F-70).
        NativeRangeAcquireResult adj1 = adapter.Acquire(new NativeRangeRequest
        {
            RequestId = 1,
            Generation = 1,
            LogicalOwnerId = ownerA,
            FileSessionIncarnation = 1,
            ResourceNamespace = NativeResourceNamespace.DatabaseFile,
            Offset = 0x100UL,
            Length = 0x20UL,
            SharedOrExclusive = NativeLockMode.Exclusive,
        });
        NativeRangeAcquireResult adj2 = adapter.Acquire(new NativeRangeRequest
        {
            RequestId = 2,
            Generation = 1,
            LogicalOwnerId = ownerA,
            FileSessionIncarnation = 1,
            ResourceNamespace = NativeResourceNamespace.DatabaseFile,
            Offset = 0x120UL,
            Length = 0x20UL,
            SharedOrExclusive = NativeLockMode.Exclusive,
        });

        Assert.True(adj1.Granted);
        Assert.True(adj2.Granted);
        Assert.Equal(2, adapter.ActiveGrants.Count);
        Assert.NotEqual(adj1.Grant!.GrantId, adj2.Grant!.GrantId);

        // Same offset/length in LockFile is a separate namespace and never conflicts with DatabaseFile.
        NativeRangeAcquireResult otherNs = adapter.Acquire(new NativeRangeRequest
        {
            RequestId = 3,
            Generation = 1,
            LogicalOwnerId = ownerB,
            FileSessionIncarnation = 1,
            ResourceNamespace = NativeResourceNamespace.LockFile,
            Offset = 0x100UL,
            Length = 0x20UL,
            SharedOrExclusive = NativeLockMode.Exclusive,
        });
        Assert.True(otherNs.Granted);

        // Releasing adj1 must leave adj2 active (never merged on unlock).
        Assert.True(adapter.Release(adj1.Grant).Succeeded);
        Assert.Equal(NativeGrantReleaseState.Released, adj1.Grant.ReleaseState);
        Assert.Equal(NativeGrantReleaseState.Active, adj2.Grant.ReleaseState);

        // Canonical alias borrowing keeps one native grant when the existing grant covers the requested range
        // while tracking distinct logical borrowers (BUG-CRB-102); a disjoint range acquires its own grant.
        NativeRangeAcquireResult alias1 = adapter.Acquire(new NativeRangeRequest
        {
            RequestId = 4,
            Generation = 1,
            LogicalOwnerId = ownerA,
            FileSessionIncarnation = 1,
            ResourceNamespace = NativeResourceNamespace.LockFile,
            Offset = 0x100000010UL,
            Length = 8UL,
            SharedOrExclusive = NativeLockMode.Shared,
        }, canonicalAliasGroup: "read-gate");
        NativeRangeAcquireResult alias2 = adapter.Acquire(new NativeRangeRequest
        {
            RequestId = 5,
            Generation = 1,
            LogicalOwnerId = ownerB,
            FileSessionIncarnation = 1,
            ResourceNamespace = NativeResourceNamespace.LockFile,
            Offset = 0x100000012UL,
            Length = 4UL,
            SharedOrExclusive = NativeLockMode.Shared,
        }, canonicalAliasGroup: "read-gate");
        NativeRangeAcquireResult aliasDisjoint = adapter.Acquire(new NativeRangeRequest
        {
            RequestId = 10,
            Generation = 1,
            LogicalOwnerId = ownerB,
            FileSessionIncarnation = 1,
            ResourceNamespace = NativeResourceNamespace.LockFile,
            Offset = 0x100000020UL,
            Length = 4UL,
            SharedOrExclusive = NativeLockMode.Shared,
        }, canonicalAliasGroup: "read-gate");

        Assert.True(alias1.Granted);
        Assert.True(alias2.Granted);
        Assert.True(alias2.BorrowedExisting);
        Assert.Same(alias1.Grant, alias2.Grant);
        Assert.Equal(2, alias1.Grant!.LogicalBorrowers.Count);
        Assert.True(aliasDisjoint.Granted);
        Assert.False(aliasDisjoint.BorrowedExisting);
        Assert.NotSame(alias1.Grant, aliasDisjoint.Grant);
        Assert.True(adapter.Release(aliasDisjoint.Grant!, ownerB).Succeeded);

        // First borrower release decrements borrowers without dropping the native grant; second release unlocks.
        Assert.True(adapter.Release(alias1.Grant, ownerA).Succeeded);
        Assert.Equal(NativeGrantReleaseState.Active, alias1.Grant.ReleaseState);

        // Release failure retains grant in ReleaseFailedRetained with diagnostic context.
        adapter.FailReleaseWhen = g => g.GrantId == alias1.Grant.GrantId ? "simulated unlock failure" : null;
        NativeRangeReleaseResult failedRelease = adapter.Release(alias1.Grant, ownerB);
        Assert.False(failedRelease.Succeeded);
        Assert.Equal(NativeGrantReleaseState.ReleaseFailedRetained, failedRelease.State);
        Assert.Equal("simulated unlock failure", alias1.Grant.RetainedErrorContext);

        // Cancellation before acquire leaves zero grants and marks request Aborted.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelledReq = new NativeRangeRequest
        {
            RequestId = 6,
            Generation = 1,
            LogicalOwnerId = ownerB,
            FileSessionIncarnation = 1,
            ResourceNamespace = NativeResourceNamespace.DatabaseFile,
            Offset = 0x200UL,
            Length = 0x10UL,
            SharedOrExclusive = NativeLockMode.Shared,
        };
        NativeRangeAcquireResult cancelled = adapter.Acquire(cancelledReq, cancellation: cts.Token);
        Assert.False(cancelled.Granted);
        Assert.Equal(NativeRangeOutcome.Aborted, cancelled.Outcome);

        // Canonical alias MUST NOT allow a second distinct locker to borrow a covered Exclusive grant;
        // the same owner borrows a covered sub-range without duplicating the grant (BUG-CRB-102).
        adapter.FailReleaseWhen = null;
        NativeRangeAcquireResult exclA = adapter.Acquire(new NativeRangeRequest
        {
            RequestId = 7,
            Generation = 1,
            LogicalOwnerId = ownerA,
            FileSessionIncarnation = 1,
            ResourceNamespace = NativeResourceNamespace.LockFile,
            Offset = 0x200000000UL,
            Length = 8UL,
            SharedOrExclusive = NativeLockMode.Exclusive,
        }, canonicalAliasGroup: "exclusive-gate");
        NativeRangeAcquireResult exclB = adapter.Acquire(new NativeRangeRequest
        {
            RequestId = 8,
            Generation = 1,
            LogicalOwnerId = ownerB,
            FileSessionIncarnation = 1,
            ResourceNamespace = NativeResourceNamespace.LockFile,
            Offset = 0x200000002UL,
            Length = 4UL,
            SharedOrExclusive = NativeLockMode.Exclusive,
        }, canonicalAliasGroup: "exclusive-gate");
        NativeRangeAcquireResult exclSelf = adapter.Acquire(new NativeRangeRequest
        {
            RequestId = 9,
            Generation = 1,
            LogicalOwnerId = ownerA,
            FileSessionIncarnation = 1,
            ResourceNamespace = NativeResourceNamespace.LockFile,
            Offset = 0x200000004UL,
            Length = 4UL,
            SharedOrExclusive = NativeLockMode.Exclusive,
        }, canonicalAliasGroup: "exclusive-gate");
        Assert.True(exclA.Granted);
        Assert.False(exclB.Granted);
        Assert.True(exclSelf.Granted && exclSelf.BorrowedExisting);
        Assert.Same(exclA.Grant, exclSelf.Grant);
    }

    [Fact]
    public void Sharing_profile_refuses_unqualified_recipes_and_separates_requested_from_observed_T_LOCK_34()
    {
        NativeSharingProfile qualified = CreateQualifiedProfile();
        Assert.True(qualified.IsReadFootprintQualified(out _));
        Assert.NotEqual(qualified.RequestedPublicSetting, qualified.EffectiveObservedSetting);
        Assert.NotNull(qualified.InferredRecipe);

        // Canonical alias grouping treats distinct logical aliases mapped to the same canonical group as one lock.
        NativeSharingProfile aliased = CreateQualifiedProfile(
            recipes:
            [
                QualifiedRecipe(NativeIntentRole.ReadTopology, 1, "alias-a"),
                QualifiedRecipe(NativeIntentRole.IndexStructure, 2, "alias-b"),
            ],
            aliases: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["alias-a"] = "shared-commit-gate",
                ["alias-b"] = "shared-commit-gate",
            });
        Assert.True(aliased.AreAliasesOfSameGroup(NativeIntentRole.ReadTopology, NativeIntentRole.IndexStructure));

        // Unqualified recipe (missing SupportingCaptureIds) refuses CaptureNativeInput before touching cache/locks.
        NativeSharingProfile unqualified = CreateQualifiedProfile(
            recipes:
            [
                new NativeResourceRecipe
                {
                    Role = NativeIntentRole.ReadTopology,
                    CanonicalAliasGroup = "unqualified",
                    NativeHandleRole = NativeResourceNamespace.LockFile,
                    OrderRank = 1,
                    OffsetAndLengthRuleDescription = "Guessed offset",
                    OffsetAndLengthRule = _ => (0x100UL, 1UL),
                    Mode = NativeLockMode.Shared,
                    SupportingCaptureIds = [],
                    QualifiedEnvironment = "Windows 11",
                },
            ]);

        var mem = new MemoryDatabaseFile(new byte[PageSize * 4], PageSize);
        var cache = new PageCache(new FilePageSource(mem, PageSize, 10, PageSize * 4UL), mem.Incarnation, PageSize, 4);
        var adapter = new PortableNativeRangeAdapter();
        var validator = new DelegateValidator((_, _, _) => new ExternalValidationOutcome(true));

        ExternalCaptureResult refused = ExternalInputCapture.CaptureNativeInput(
            new ExternalCaptureRequest(new LockerId(10), 1, 1, 2, [3], [new ExternalResourceTarget(ExternalReferenceKind.TableDescriptor, 1, null, 1, NativeIntentRole.ReadTopology)], 3, PageSize * 4UL),
            cache,
            unqualified,
            adapter,
            validator,
            new ExternalCaptureBudget(8, PageSize * 8L, 16));

        Assert.Equal(ExternalCaptureOutcomeKind.FailedBeforeEffect, refused.Kind);
        Assert.Contains("NotModelled.UnqualifiedSharingProfile", refused.FailureReason, StringComparison.Ordinal);
        Assert.False(refused.HasExecutedPublicEffect);
        Assert.Empty(adapter.ActiveGrants);
        Assert.Equal(0L, cache.ExternalInvalidationCount);
    }

    [Fact]
    public void External_address_codec_keeps_index_suffix_and_overflow_row_locator_distinct_T_LOCK_35()
    {
        // Same 4 bytes [0x01, 0x02, 0x03, 0x04] mean:
        // - IndexEntrySuffixPageThenSlot: [3B BE page = 0x010203 = 66051, slot = 0x04 = 4]
        // - OverflowOrLvRowLocatorSlotThenPage: [slot = 0x01 = 1, 3B LE page = 0x040302 = 262914]
        ReadOnlySpan<byte> four = [0x01, 0x02, 0x03, 0x04];

        (uint idxPage, byte idxSlot) = ExternalAddressCodec.Decode(four, ExternalAddressEncoding.IndexEntrySuffixPageThenSlot);
        (uint rowPage, byte rowSlot) = ExternalAddressCodec.Decode(four, ExternalAddressEncoding.OverflowOrLvRowLocatorSlotThenPage);

        Assert.Equal((0x010203U, (byte)0x04), (idxPage, idxSlot));
        Assert.Equal((0x040302U, (byte)0x01), (rowPage, rowSlot));
        Assert.NotEqual(idxPage, rowPage);
        Assert.NotEqual(idxSlot, rowSlot);
    }

    [Fact]
    public void Capture_native_input_replans_on_late_order_violation_and_zero_partial_on_exhaustion_T_LOCK_35_36()
    {
        var image = new byte[PageSize * 6];
        var mem = new MemoryDatabaseFile(image, PageSize);
        var cache = new PageCache(new FilePageSource(mem, PageSize, 5, (ulong)image.Length), mem.Incarnation, PageSize, 8);
        var adapter = new PortableNativeRangeAdapter();

        // Profile where Allocator has lower rank (1) than IndexStructure (2) -> discovering Allocator after IndexStructure
        // must return ReplanCapture with zero executed effect and all grants cleanly released.
        NativeSharingProfile profile = CreateQualifiedProfile(
            recipes:
            [
                QualifiedRecipe(NativeIntentRole.ReadTopology, 1, "top-group"),
                QualifiedRecipe(NativeIntentRole.Allocator, 1, "alloc-group"),
                QualifiedRecipe(NativeIntentRole.IndexStructure, 3, "idx-group"),
            ]);

        var lateOrderValidator = new DelegateValidator((target, _, _) =>
        {
            if (target.Kind == ExternalReferenceKind.IndexPage)
            {
                return new ExternalValidationOutcome(
                    true,
                    DiscoveredReferences:
                    [
                        new ExternalResourceTarget(ExternalReferenceKind.AllocationMap, 3, 0, 1, NativeIntentRole.Allocator, SourcePage: target.PageNumber),
                    ]);
            }
            return new ExternalValidationOutcome(true);
        });

        ExternalCaptureResult replan = ExternalInputCapture.CaptureNativeInput(
            new ExternalCaptureRequest(
                new LockerId(11),
                1,
                1,
                3,
                [2],
                [new ExternalResourceTarget(ExternalReferenceKind.IndexPage, 2, null, 1, NativeIntentRole.IndexStructure)],
                5,
                (ulong)image.Length),
            cache,
            profile,
            adapter,
            lateOrderValidator,
            new ExternalCaptureBudget(8, PageSize * 8L, 16));

        Assert.Equal(ExternalCaptureOutcomeKind.ReplanCapture, replan.Kind);
        Assert.Null(replan.OwnedInput);
        Assert.False(replan.HasExecutedPublicEffect);
        Assert.Empty(adapter.ActiveGrants);

        // Budget exhaustion during multi-hop link chain (T-LOCK-36) returns FailedBeforeEffect with zero partial output.
        var chainValidator = new DelegateValidator((target, _, _) =>
        {
            ulong next = target.PageNumber + 1;
            return new ExternalValidationOutcome(
                true,
                DiscoveredReferences:
                [
                    new ExternalResourceTarget(
                        ExternalReferenceKind.LongValueContinuation,
                        next,
                        0,
                        1,
                        NativeIntentRole.ReadTopology,
                        SourcePage: target.PageNumber,
                        SourceSlot: 0,
                        LinkEncoding: ExternalAddressEncoding.OverflowOrLvRowLocatorSlotThenPage),
                ]);
        });

        ExternalCaptureResult exhausted = ExternalInputCapture.CaptureNativeInput(
            new ExternalCaptureRequest(
                new LockerId(12),
                2,
                1,
                2,
                [2],
                [new ExternalResourceTarget(ExternalReferenceKind.BodyToLongValue, 2, 0, 1, NativeIntentRole.ReadTopology)],
                5,
                (ulong)image.Length),
            cache,
            profile,
            adapter,
            chainValidator,
            new ExternalCaptureBudget(MaxPages: 2, MaxOwnedBytes: PageSize * 8L, MaxHops: 10));

        Assert.Equal(ExternalCaptureOutcomeKind.FailedBeforeEffect, exhausted.Kind);
        Assert.Null(exhausted.OwnedInput);
        Assert.False(exhausted.HasExecutedPublicEffect);
        Assert.Contains("budget exceeded", exhausted.FailureReason, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(adapter.ActiveGrants);
    }

    [Fact]
    public void Certificate_invalidation_retires_unprotected_pages_while_preserving_active_read_view_T_LOCK_37_38()
    {
        var initial = new byte[PageSize * 5];
        for (int p = 0; p < 5; p++)
        {
            initial.AsSpan(p * PageSize, PageSize).Fill((byte)(0x10 + p));
        }

        var mem = new MemoryDatabaseFile(initial, PageSize);
        var cache = new PageCache(new FilePageSource(mem, PageSize, 10, (ulong)initial.Length), mem.Incarnation, PageSize, 8);
        var adapter = new PortableNativeRangeAdapter();
        NativeSharingProfile profile = CreateQualifiedProfile();
        var validator = new DelegateValidator((_, _, _) => new ExternalValidationOutcome(true));

        // Read page 1 under a protected read window keeping lease until refresh boundary.
        ExternalCaptureResult captured = ExternalInputCapture.CaptureNativeInput(
            new ExternalCaptureRequest(
                new LockerId(20),
                1,
                1,
                2,
                [],
                [new ExternalResourceTarget(ExternalReferenceKind.TableDescriptor, 1, null, 1, NativeIntentRole.ReadTopology)],
                4,
                (ulong)initial.Length,
                ReleaseRolesOnSeal: false),
            cache,
            profile,
            adapter,
            validator,
            new ExternalCaptureBudget(8, PageSize * 8L, 16));

        Assert.Equal(ExternalCaptureOutcomeKind.Captured, captured.Kind);
        OwnedNativeInput owned = captured.OwnedInput!;
        NativeReadCertificate cert = owned.Certificate;
        Assert.True(cert.IsLive);
        Assert.True(cache.CanReuseExternalCachedImage(1, cert, out ImageId p1Image));
        Assert.True(cert.HasCapturedImage(p1Image));
        Assert.False(cache.CanReuseExternalCachedImage(4, cert, out _)); // page 4 was not captured/protected

        // Open snapshot ReadView reading page 2 (materialized before mutation) while leaving page 3 unread.
        using (PagePin p2Initial = cache.Pin(2).Pin!)
        {
            Assert.Equal((byte)0x12, p2Initial.Bytes[0]);
        }
        using ReadView snapshot = cache.RegisterView().View!;
        ulong genBefore = cache.ExternalBindingGeneration;

        // External process overwrites page 2 and page 3 on disk.
        byte[] replacement2 = new byte[PageSize];
        replacement2.AsSpan().Fill(0x77);
        byte[] replacement3 = new byte[PageSize];
        replacement3.AsSpan().Fill(0x88);
        mem.WriteAt(2UL * PageSize, replacement2);
        mem.WriteAt(3UL * PageSize, replacement3);

        // Revoke / end certificate protection (mtime/size unchanged! T-LOCK-37 refuses reuse without live cert).
        cert.Revoke("Read window transitioned.");
        Assert.False(cert.IsLive);
        Assert.False(cache.CanReuseExternalCachedImage(1, cert, out _));

        // Entering new external read window invalidates unprotected pages (1, 2) while retaining page 2 for active ReadView!
        ExternalInvalidationReceipt receipt = cache.InvalidateUnprotectedExternalBindings(activeCertificate: null);
        Assert.True(receipt.Generation > genBefore);
        Assert.Contains(2UL, receipt.RetainedSnapshotPages);

        // Snapshot ReadView still reads original pre-mutation bytes for page 2 (0x12).
        using (PagePin? p2Snap = cache.PinExternalView(snapshot, 2).Pin)
        {
            Assert.NotNull(p2Snap);
            Assert.Equal((byte)0x12, p2Snap!.Bytes[0]);
        }

        // Unread page 3 was never materialized in the snapshot before external invalidation -> refuses overwritten bytes (T-LOCK-38).
        PinResult p3Snap = cache.PinExternalView(snapshot, 3);
        Assert.False(p3Snap.Succeeded);
        Assert.Equal(PinFailureKind.NoSource, p3Snap.Failure);

        // Unprotected live reader now sees fresh page 2 bytes (0x77) AND loads page 3 (0x88).
        using (PagePin p2Fresh = cache.Pin(2).Pin!)
        {
            Assert.Equal((byte)0x77, p2Fresh.Bytes[0]);
        }
        using (PagePin p3Fresh = cache.Pin(3).Pin!)
        {
            Assert.Equal((byte)0x88, p3Fresh.Bytes[0]);
        }

        // Even after a later Pin(3) + second external invalidation, pre-invalidation snapshot MUST STILL return NoSource for unread page 3!
        cache.InvalidateUnprotectedExternalBindings(activeCertificate: null);
        Assert.Equal(PinFailureKind.NoSource, cache.PinExternalView(snapshot, 3).Failure);

        // Re-verify materialized page 2 STILL resolves in the active snapshot.
        using (PagePin? p2SnapAfter = cache.PinExternalView(snapshot, 2).Pin)
        {
            Assert.NotNull(p2SnapAfter);
            Assert.Equal((byte)0x12, p2SnapAfter!.Bytes[0]);
        }

        Assert.Empty(cache.CheckConservation().Violations);
        snapshot.Dispose();
        Assert.Empty(cache.CheckConservation().Violations);
    }

    [Fact]
    public void Invalidation_skips_active_publication_and_capture_reports_settlement_failures()
    {
        // Racing PublicationAttempt (SelectAndReserve) vs InvalidateUnprotectedExternalBindings must preserve conservation (T-LOCK-37).
        var image = new byte[PageSize * 4];
        var mem = new MemoryDatabaseFile(image, PageSize);
        var cache = new PageCache(new FilePageSource(mem, PageSize, 10, (ulong)image.Length), mem.Incarnation, PageSize, 8);
        using (PagePin _ = cache.Pin(1).Pin!) { }
        using ReadView snap = cache.RegisterView().View!;

        using PrivateOverlay overlay = cache.CreateOverlay(new LockerId(77));
        byte[] edited = new byte[PageSize];
        edited.AsSpan().Fill(0x5A);
        overlay.Edit(1, new WholePage(edited));

        PublicationAttempt attempt = cache.BeginPublication(overlay).Attempt!;
        attempt.ClaimAdmission();
        Assert.True(attempt.SelectAndReserve().Succeeded);

        ExternalInvalidationReceipt receipt = cache.InvalidateUnprotectedExternalBindings(activeCertificate: null);
        Assert.Contains(1UL, receipt.SkippedActiveLoadPages);

        Assert.True(attempt.Run(mem).Succeeded);
        Assert.Empty(cache.CheckConservation().Violations);
        snap.Dispose();
        Assert.Empty(cache.CheckConservation().Violations);

        // Failing native unlock during a Step 3 validation failure promotes outcome to FailedAfterSettlementIssue.
        var adapter = new PortableNativeRangeAdapter
        {
            FailReleaseWhen = _ => "unlock failed",
        };
        NativeSharingProfile profile = CreateQualifiedProfile();
        var failingValidator = new DelegateValidator((_, _, _) => new ExternalValidationOutcome(false, "boom"));
        ExternalCaptureResult settlementFail = ExternalInputCapture.CaptureNativeInput(
            new ExternalCaptureRequest(
                new LockerId(78), 1, 1, 2, [],
                [new ExternalResourceTarget(ExternalReferenceKind.TableDescriptor, 1, null, 1, NativeIntentRole.ReadTopology)],
                3, (ulong)image.Length),
            cache,
            profile,
            adapter,
            failingValidator,
            new ExternalCaptureBudget(8, PageSize * 8L, 16));

        Assert.Equal(ExternalCaptureOutcomeKind.FailedAfterSettlementIssue, settlementFail.Kind);
        Assert.NotEmpty(settlementFail.RetainedObligations);
    }
}
