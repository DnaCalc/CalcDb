namespace CalcDb.Storage.Tests;

/// <summary>
/// Wave 124 Track 2 (<c>BUG-CRB-080</c>) storage regression tests:
/// <list type="bullet">
/// <item><see cref="PageCache.CreateTransientOverlay"/> conservation tracking across live edits, nested scopes, and disposal.</item>
/// <item><see cref="LocalLockManager.Convert"/> self-lifetime guard (<c>from == to</c>) preventing permanent <c>[0, 0, 0]</c> ghost locks.</item>
/// <item><see cref="ExternalInputCapture.CaptureNativeInput"/> decoding stored <see cref="PageCache.Codec"/> frames before validation.</item>
/// </list>
/// </summary>
public sealed class Wave124StorageOverlayLockCodecTests
{
    private const int PageSize = 4096;

    private sealed class XorAllNonZeroPagesCodec(byte key) : IPageCodec
    {
        public bool Transforms(ulong pageNumber) => pageNumber != 0;

        public void Decode(ulong pageNumber, ReadOnlySpan<byte> stored, Span<byte> decoded) => Transform(pageNumber, stored, decoded);

        public void Encode(ulong pageNumber, ReadOnlySpan<byte> decoded, Span<byte> stored) => Transform(pageNumber, decoded, stored);

        private void Transform(ulong pageNumber, ReadOnlySpan<byte> src, Span<byte> dst)
        {
            if (src.Overlaps(dst))
            {
                throw new ArgumentException("Codec must not transform in place.");
            }
            if (pageNumber == 0)
            {
                src.CopyTo(dst);
                return;
            }
            for (int i = 0; i < src.Length; i++)
            {
                dst[i] = (byte)(src[i] ^ key);
            }
        }
    }

    private delegate ExternalValidationOutcome ValidateDelegate(
        ExternalResourceTarget target,
        ReadOnlySpan<byte> pageBytes,
        ExternalCaptureContext context);

    private sealed class DelegateValidator(ValidateDelegate handler) : IExternalReferenceValidator
    {
        public ExternalValidationOutcome ValidateAndDiscover(
            in ExternalResourceTarget target,
            ReadOnlySpan<byte> pageBytes,
            in ExternalCaptureContext context) =>
            handler(target, pageBytes, context);
    }

    [Fact]
    public void CreateTransientOverlay_live_edits_and_nested_scopes_pass_CheckConservation_and_clean_up_on_Dispose()
    {
        byte[] backing = new byte[4 * PageSize];
        for (int p = 0; p < 4; p++)
        {
            backing.AsSpan(p * PageSize, PageSize).Fill((byte)(0x10 + p));
        }

        using var file = new MemoryDatabaseFile(backing, PageSize);
        var cache = new PageCache(new FilePageSource(file, PageSize, 4, (ulong)backing.Length), file.Incarnation, PageSize, 16);
        var locker = new LockerId(42);

        using PrivateOverlay primary = cache.CreateOverlay(locker);
        Assert.True(primary.Edit(1, new BytePatch(0, [0xAA, 0xBB])).Succeeded);

        CacheConservation beforeTransient = cache.CheckConservation();
        Assert.Empty(beforeTransient.Violations);
        Assert.Equal(1, beforeTransient.Owners);

        // Live transient overlay for the SAME locker must be tracked in CheckConservation()
        // across direct edits, nested scopes, rollback, and commit without false "Owners=1, expected 0" errors.
        using (PrivateOverlay transient = cache.CreateTransientOverlay(locker))
        {
            Assert.True(transient.Edit(2, new BytePatch(16, [0xCC, 0xDD])).Succeeded);
            CacheConservation withEdit = cache.CheckConservation();
            Assert.Empty(withEdit.Violations);
            Assert.Equal(2, withEdit.Owners);

            Assert.Equal(1, transient.BeginScope());
            Assert.True(transient.Edit(2, new BytePatch(32, [0xEE, 0xFF])).Succeeded);
            Assert.True(transient.Edit(3, new BytePatch(0, [0x77])).Succeeded);
            CacheConservation withScope = cache.CheckConservation();
            Assert.Empty(withScope.Violations);
            Assert.Equal(4, withScope.Owners); // primary(1) + transient current(2) + scope-before(2) + transient current(3)

            transient.RollbackScope();
            CacheConservation afterScopeRollback = cache.CheckConservation();
            Assert.Empty(afterScopeRollback.Violations);
            Assert.Equal(2, afterScopeRollback.Owners);
        }

        // After Dispose(), transient overlay is untracked and all its private owners are released.
        CacheConservation afterDispose = cache.CheckConservation();
        Assert.Empty(afterDispose.Violations);
        Assert.Equal(1, afterDispose.Owners);
    }

    [Fact]
    public void LocalLockManager_Convert_same_lifetime_preserves_counts_without_ghost_lock()
    {
        var locks = new LocalLockManager();
        var lockerA = new LockerId(10);
        var lockerB = new LockerId(20);
        var res = new LockResource(7, LockPurpose.DataPage);
        ILockScheduler scheduler = ThreadLockScheduler.System;

        Assert.True(locks.Acquire(lockerA, [res], LockLifetime.PendingEdit, LockWaitPolicy.NoWait, scheduler).Granted);
        Assert.True(locks.Acquire(lockerA, [res], LockLifetime.Transaction, LockWaitPolicy.NoWait, scheduler).Granted);
        Assert.True(locks.Acquire(lockerA, [res], LockLifetime.Transaction, LockWaitPolicy.NoWait, scheduler).Granted);

        // Self-lifetime Convert(x, x) must be a no-op, never zeroing Counts[x] into a [0, 0, 0] ghost grant.
        locks.Convert(lockerA, LockLifetime.PendingEdit, LockLifetime.PendingEdit);
        locks.Convert(lockerA, LockLifetime.Transaction, LockLifetime.Transaction);
        locks.Convert(lockerA, LockLifetime.UntilPublished, LockLifetime.UntilPublished);

        (LockerId Holder, int PendingEdit, int Transaction, int UntilPublished)? held = locks.Holding(7);
        Assert.NotNull(held);
        Assert.Equal(lockerA, held.Value.Holder);
        Assert.Equal(1, held.Value.PendingEdit);
        Assert.Equal(2, held.Value.Transaction);
        Assert.Equal(0, held.Value.UntilPublished);

        // Releasing all legitimate lifetimes must completely free the page with zero ghost lock remaining.
        locks.ReleaseAll(lockerA, LockLifetime.PendingEdit);
        locks.ReleaseAll(lockerA, LockLifetime.Transaction);
        Assert.Null(locks.Holding(7));

        // Another locker can immediately acquire the freed page.
        Assert.True(locks.Acquire(lockerB, [res], LockLifetime.Transaction, LockWaitPolicy.NoWait, scheduler).Granted);
        locks.ReleaseAll(lockerB, LockLifetime.Transaction);
        Assert.Null(locks.Holding(7));
    }

    [Fact]
    public void ExternalInputCapture_decodes_stored_PageCache_codec_frames_before_ValidateAndDiscover()
    {
        const byte xorKey = 0x5A;
        var codec = new XorAllNonZeroPagesCodec(xorKey);

        byte[] plainPage2 = new byte[PageSize];
        plainPage2[0] = 0x02; // TableDef page kind in decoded plaintext domain
        plainPage2[1] = 0x01;
        "PLAINTEXT_TDEF"u8.CopyTo(plainPage2.AsSpan(64));

        byte[] storedImage = new byte[4 * PageSize];
        codec.Encode(2, plainPage2, storedImage.AsSpan(2 * PageSize, PageSize));
        Assert.NotEqual(plainPage2[0], storedImage[2 * PageSize]);

        using var file = new MemoryDatabaseFile(storedImage, PageSize);
        var cache = new PageCache(
            new FilePageSource(file, PageSize, 4, (ulong)storedImage.Length),
            file.Incarnation,
            PageSize,
            16,
            codec: codec);

        var profile = new NativeSharingProfile
        {
            EngineAndFileContext = new NativeEngineAndFileContext("ACE16", "ACCDB", "PageMode"),
            ActiveOpenMode = NativeOpenMode.SharedReadWrite,
            ProfileGeneration = 1,
            RequestedPublicSetting = "LockEdits=True",
            EffectiveObservedSetting = "PageModeFirstOpener",
            ResourceRecipes =
            [
                new NativeResourceRecipe
                {
                    Role = NativeIntentRole.ReadTopology,
                    CanonicalAliasGroup = "topology-group",
                    NativeHandleRole = NativeResourceNamespace.LockFile,
                    OrderRank = 1,
                    OffsetAndLengthRuleDescription = "Capture-backed topology range",
                    OffsetAndLengthRule = t => (0x100000UL + (t.PageNumber * 4UL), 1UL),
                    Mode = NativeLockMode.Shared,
                    SupportingCaptureIds = ["r-q70-rlock3"],
                    QualifiedEnvironment = "Windows 11 x64 ACE 16.0 shared",
                },
            ],
            ReadWindowRecipe = new("READ-WINDOW", true, ["r-q70-rlock3/read-path-index-relocate-coherence"]),
            SourceRefreshRecipe = new("READ-REFRESH", true, ["r-q2-cat-txn-lock/read-refresh-fine-grid"]),
            IdentityRecipe = new("READ-ID", false, ["r-q-cat-txn-lock/read-id-delete-reinsert-late"], "unqualified"),
            EditAndUpdateRecipes = new("EDIT", true, ["r-lock-3-4-txn/read-role-edit-existing-readers"]),
            StructuralAndAllocationRecipes = new("STRUCT", true, ["r-q70-rlock3/read-path-index-relocate-coherence"]),
            PublicationAndRollbackRecipes = new("PUB", true, ["r-q70-rlock3/read-life-close-clone-rollback"]),
            FailureAndClosePolicy = new("LIFE", true, ["r-q70-rlock3/read-life-close-clone-rollback"]),
        };

        bool validatorSawDecodedPlaintext = false;
        var validator = new DelegateValidator((target, pageBytes, _) =>
        {
            if (target.PageNumber == 2)
            {
                validatorSawDecodedPlaintext = pageBytes[0] == 0x02
                    && pageBytes[1] == 0x01
                    && pageBytes.Slice(64, 14).SequenceEqual("PLAINTEXT_TDEF"u8);
                return validatorSawDecodedPlaintext
                    ? new ExternalValidationOutcome(true)
                    : new ExternalValidationOutcome(false, $"Expected decoded plaintext 0x02, saw 0x{pageBytes[0]:X2}.");
            }
            return new ExternalValidationOutcome(true);
        });

        var request = new ExternalCaptureRequest(
            LogicalOwnerId: new LockerId(1),
            RequestIncarnation: 1,
            TableDefPage: 2,
            OwnedMapPage: 0,
            IndexRootPages: [],
            InitialTargets:
            [
                new ExternalResourceTarget(ExternalReferenceKind.TableDescriptor, 2, null, 2, NativeIntentRole.ReadTopology),
            ],
            MaximumPageNumber: 3,
            FileExtentBytes: (ulong)storedImage.Length);

        ExternalCaptureResult result = ExternalInputCapture.CaptureNativeInput(
            request,
            cache,
            profile,
            new PortableNativeRangeAdapter(),
            validator,
            new ExternalCaptureBudget(MaxPages: 8, MaxOwnedBytes: 8 * PageSize, MaxHops: 8));

        Assert.Equal(ExternalCaptureOutcomeKind.Captured, result.Kind);
        Assert.True(validatorSawDecodedPlaintext);
        Assert.NotNull(result.OwnedInput);
        Assert.True(result.OwnedInput!.GetPageBytes(2).SequenceEqual(plainPage2));
    }
}
