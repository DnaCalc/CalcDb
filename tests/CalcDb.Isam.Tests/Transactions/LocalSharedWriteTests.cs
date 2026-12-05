using System.Buffers.Binary;
using CalcDb.Format;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;

namespace CalcDb.Isam.Tests.Transactions;

/// <summary>
/// W-12/local-shared-write (bknx, II-09 §§23–28): ISAM publication preparation and fresh-base rebase (T-LOCK-42/43),
/// WRITE-ORIGINAL 3197/overwrite/restored, structural index tree closure + 3022/3260 without semantic replay (T-LOCK-44),
/// ReplanPhysicalPreparation without dropping transaction grants or receipts (T-LOCK-45), private vs effectful
/// scoped rollback (T-LOCK-46), CrashCutExporter opener-branch export (T-LOCK-48), and R-LOCK-4 / r-q71-rlock4
/// Cancel/Close release &amp; killed-holder recovery invariants.
/// </summary>
public sealed class LocalSharedWriteTests
{
    private const int PageSize = 4096;
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly LockerId LockerA = new(1);
    private static readonly LockerId LockerB = new(2);

    private sealed class TestFile(int pageSize, ulong incarnation = 1) : IPageSource, IPositionedFile
    {
        private readonly Lock _lock = new();
        private readonly Dictionary<ulong, byte[]> _pages = [];

        public ulong Incarnation { get; } = incarnation;

        public FileIdentity Identity { get; } = new("test", $"file-{incarnation}", "local-shared-write");

        public ulong Extent { get; private set; }

        public int Writes { get; private set; }

        public void SetPage(ulong pageNumber, byte[] bytes)
        {
            lock (_lock)
            {
                byte[] copy = new byte[pageSize];
                bytes.CopyTo(copy, 0);
                _pages[pageNumber] = copy;
                ulong needed = (pageNumber + 1UL) * (ulong)pageSize;
                if (needed > Extent)
                {
                    Extent = needed;
                }
            }
        }

        public byte[] GetPage(ulong pageNumber)
        {
            lock (_lock)
            {
                return _pages.TryGetValue(pageNumber, out byte[]? b) ? b.ToArray() : new byte[pageSize];
            }
        }

        public PageLoad Load(ImageId image, Memory<byte> frame, CancellationToken cancellation)
        {
            lock (_lock)
            {
                if (_pages.TryGetValue(image.Page.PageNumber, out byte[]? b))
                {
                    b.CopyTo(frame.Span);
                }
                else
                {
                    frame.Span.Clear();
                }
                return PageLoad.Complete;
            }
        }

        public TransferReceipt ReadAt(ulong offset, Memory<byte> buffer, CancellationToken cancellation = default)
        {
            lock (_lock)
            {
                ulong page = offset / (ulong)pageSize;
                int inner = (int)(offset % (ulong)pageSize);
                if (_pages.TryGetValue(page, out byte[]? b))
                {
                    b.AsSpan(inner, buffer.Length).CopyTo(buffer.Span);
                }
                else
                {
                    buffer.Span.Clear();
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
        }

        public TransferReceipt WriteAt(ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default)
        {
            lock (_lock)
            {
                Writes++;
                ulong page = offset / (ulong)pageSize;
                int inner = (int)(offset % (ulong)pageSize);
                if (!_pages.TryGetValue(page, out byte[]? b))
                {
                    b = new byte[pageSize];
                    _pages[page] = b;
                }
                buffer.Span.CopyTo(b.AsSpan(inner));
                ulong end = offset + (ulong)buffer.Length;
                if (end > Extent)
                {
                    Extent = end;
                }
                return new TransferReceipt
                {
                    FileIncarnation = Incarnation,
                    RequestId = 1,
                    RequestGeneration = 1,
                    Attempted = new ByteRange(offset, end),
                    Status = TransferStatus.Complete,
                    BackendReportedCount = (ulong)buffer.Length,
                    ProvenPrefixBytes = (ulong)buffer.Length,
                };
            }
        }

        public FileOperationResult Flush() => FileOperationResult.Ok("flush");

        public ulong GetExtent()
        {
            lock (_lock)
            {
                return Extent;
            }
        }

        public FileOperationResult SetExtent(ulong extent)
        {
            lock (_lock)
            {
                Extent = extent;
                return FileOperationResult.Ok("extent");
            }
        }

        public void Dispose() { }
    }

    private sealed class ImmediateScheduler : ILockScheduler
    {
        public static ImmediateScheduler Instance { get; } = new();
        public void Wait(LockerId waiter, LockConflict conflict, TimeSpan delay) { }
    }

    private static byte[] CreateF76DataPage(int row0Value = 7, int row1Value = 100)
    {
        byte[] page = new byte[PageSize];
        DataPages.Initialize(page, owner: 0x20, D);
        byte[] r0 = EncodeF76Row(row0Value);
        byte[] r1 = EncodeF76Row(row1Value);
        Assert.True(DataPages.TryAppendRow(page, r0, D, out _, out string? err0), err0);
        Assert.True(DataPages.TryAppendRow(page, r1, D, out _, out string? err1), err1);
        return page;
    }

    private static byte[] EncodeF76Row(int val)
    {
        byte[] row = new byte[7];
        row[0] = 0x01;
        row[1] = 0x00;
        BinaryPrimitives.WriteInt32LittleEndian(row.AsSpan(2, 4), val);
        row[6] = 0x01;
        return row;
    }

    private static int ReadRowInt32(ReadOnlySpan<byte> page, int slotIndex)
    {
        SlotView slot = DataPages.CheckedSlot(page, slotIndex, D, out string? err)!.Value;
        Assert.Null(err);
        return BinaryPrimitives.ReadInt32LittleEndian(page.Slice(slot.Start + 2, 4));
    }

    private static int RowPayloadOffset(ReadOnlySpan<byte> page, int slotIndex) =>
        DataPages.CheckedSlot(page, slotIndex, D, out _)!.Value.Start + 2;

    private static byte[] EncodeInt32Key(int key)
    {
        byte[] bytes = new byte[5];
        bytes[0] = 0x7F;
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(1, 4), (uint)key ^ 0x80000000U);
        return bytes;
    }

    private static byte[] EncodeIndexLeafEntry(int key, uint dataPage, byte rowSlot) =>
        IndexEntryInsert.EncodeEntry(EncodeInt32Key(key), new RowId(dataPage, rowSlot));

    private static byte[] CreateIndexLeafPage(uint tableDefPage, params byte[][] entries)
    {
        byte[] page = new byte[PageSize];
        page[0] = 0x04;
        page[1] = 0x01; // Index page
        BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(2, 2), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(4, 4), tableDefPage);
        page[27] = 0x01; // Leaf flag (II-05 §2)
        Assert.True(IndexPages.TryWriteEntries(page, entries, prefixLength: 0, D, out string? err), err);
        return page;
    }

    private static NativeSharingProfile QualifiedExternalWriteProfile(bool qualified = true) =>
        new()
        {
            EngineAndFileContext = new NativeEngineAndFileContext("ACE16", "ACCDB", "PageMode"),
            ActiveOpenMode = NativeOpenMode.SharedReadWrite,
            ProfileGeneration = 1,
            RequestedPublicSetting = "LockEdits=True",
            EffectiveObservedSetting = "PageModeFirstOpener",
            InferredRecipe = "Observed shared write protocol grounded in r-q71-rlock4",
            ResourceRecipes =
            [
                new NativeResourceRecipe
                {
                    Role = NativeIntentRole.ReadTopology,
                    CanonicalAliasGroup = "topology",
                    NativeHandleRole = NativeResourceNamespace.LockFile,
                    OrderRank = 1,
                    OffsetAndLengthRuleDescription = "Capture-backed topology gate",
                    OffsetAndLengthRule = t => (0x200000UL + (t.PageNumber * 4UL), 1UL),
                    Mode = NativeLockMode.Shared,
                    SupportingCaptureIds = qualified ? ["r-q70-rlock3"] : [],
                    QualifiedEnvironment = qualified ? "Windows 11 x64 ACE 16.0" : string.Empty,
                },
                new NativeResourceRecipe
                {
                    Role = NativeIntentRole.EditOwner,
                    CanonicalAliasGroup = "edit-owner",
                    NativeHandleRole = NativeResourceNamespace.LockFile,
                    OrderRank = 2,
                    OffsetAndLengthRuleDescription = "Capture-backed edit ownership gate",
                    OffsetAndLengthRule = t => (0x280000UL + (t.PageNumber * 4UL), 1UL),
                    Mode = NativeLockMode.Exclusive,
                    SupportingCaptureIds = qualified ? ["r-q71-rlock4/write-fail-cancel-vs-close-release", "r-q71-rlock4/write-fail-kill-and-fast-reacquire"] : [],
                    QualifiedEnvironment = qualified ? "Windows 11 x64 ACE 16.0" : string.Empty,
                },
                new NativeResourceRecipe
                {
                    Role = NativeIntentRole.PagePublication,
                    CanonicalAliasGroup = "publication",
                    NativeHandleRole = NativeResourceNamespace.LockFile,
                    OrderRank = 3,
                    OffsetAndLengthRuleDescription = "Capture-backed publication gate",
                    OffsetAndLengthRule = t => (0x300000UL + (t.PageNumber * 4UL), 1UL),
                    Mode = NativeLockMode.Exclusive,
                    SupportingCaptureIds = qualified ? ["r-q71-rlock4"] : [],
                    QualifiedEnvironment = qualified ? "Windows 11 x64 ACE 16.0" : string.Empty,
                },
            ],
            ReadWindowRecipe = new("READ-PATH", qualified, qualified ? ["r-q70-rlock3"] : []),
            SourceRefreshRecipe = new("READ-REFRESH", qualified, qualified ? ["r-q2-cat-txn-lock"] : []),
            IdentityRecipe = new("READ-ID", false, ["r-q-cat-txn-lock"], "Same-slot counter unqualified."),
            EditAndUpdateRecipes = new("WRITE-TIMING", qualified, qualified ? ["r-q71-rlock4/write-fail-cancel-vs-close-release"] : []),
            StructuralAndAllocationRecipes = new("WRITE-TREE", qualified, qualified ? ["r-lock-3-4-txn/write-tree-unique-candidate"] : []),
            PublicationAndRollbackRecipes = new("WRITE-FAIL", qualified, qualified ? ["r-q71-rlock4/write-fail-kill-and-fast-reacquire"] : []),
            FailureAndClosePolicy = new("WRITE-FAIL", qualified, qualified ? ["r-q71-rlock4/write-fail-kill-and-fast-reacquire"] : []),
        };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void T_LOCK_42_two_locker_same_page_F76_rebase_succeeds_in_both_commit_orders(bool aCommitsFirst)
    {
        byte[] p0 = CreateF76DataPage(row0Value: 7, row1Value: 100);
        int row0Off = RowPayloadOffset(p0, 0);
        int row1Off = RowPayloadOffset(p0, 1);

        var file = new TestFile(PageSize);
        file.SetPage(17, p0);
        var cache = new PageCache(file, file.Incarnation, PageSize, 16);
        var localLocks = new LocalLockManager();
        var gate = new ExternalPublicationGate();
        var budget = new LockBudgetPolicy();

        using PrivateOverlay overlayA = cache.CreateOverlay(LockerA);
        using PrivateOverlay overlayB = cache.CreateOverlay(LockerB);
        var patchA = new BytePatch(row0Off, BitConverter.GetBytes(9));
        var patchB = new BytePatch(row1Off, BitConverter.GetBytes(101));
        Assert.True(overlayA.Edit(17, patchA).Succeeded);
        Assert.True(overlayB.Edit(17, patchB).Succeeded);

        var receiptsA = new AcceptedSemanticReceipts();
        receiptsA.RecordAutoNumber(0x20, 1);
        var receiptsB = new AcceptedSemanticReceipts();
        receiptsB.RecordAutoNumber(0x20, 2);

        AcceptedMutationDelta deltaA = new()
        {
            RowRoot = new RowId(17, 0),
            DataPage = 17,
            BasePageBytes = p0,
            PageDeltas = [patchA],
        };
        AcceptedMutationDelta deltaB = new()
        {
            RowRoot = new RowId(17, 1),
            DataPage = 17,
            BasePageBytes = p0,
            PageDeltas = [patchB],
        };

        void PublishDelta(LockerId locker, PrivateOverlay overlay, AcceptedMutationDelta delta, AcceptedSemanticReceipts receipts, ulong serial)
        {
            PrepareProgramResult prep = SharedWriteCoordinator.PreparePublicationProgram(new SharedWritePreparationRequest
            {
                AttemptSerial = serial,
                LockerId = locker,
                OwnerIncarnation = 1,
                Cache = cache,
                Overlay = overlay,
                Format = D,
                Mode = SharedWriteMode.Local,
                LocalLocks = localLocks,
                PublicationGate = gate,
                LockBudget = budget,
                Scheduler = ImmediateScheduler.Instance,
                Receipts = receipts,
                AcceptedDeltas = [delta],
            });
            Assert.Equal(PrepareProgramStatus.Prepared, prep.Status);
            using PreparedParticipantProgram prepared = prep.Prepared!;
            // Apply the sealed program's rebased image via NativeProgramExecutor and update cache/file.
            NativeOutcome nat = NativeProgramExecutor.Run(prepared.Program, file);
            Assert.True(nat.Completed);
            Assert.True(cache.Publish(overlay, file).Succeeded);
            localLocks.ReleaseAll(locker, LockLifetime.Transaction);
        }

        if (aCommitsFirst)
        {
            PublishDelta(LockerA, overlayA, deltaA, receiptsA, 1);
            PublishDelta(LockerB, overlayB, deltaB, receiptsB, 2);
        }
        else
        {
            PublishDelta(LockerB, overlayB, deltaB, receiptsB, 1);
            PublishDelta(LockerA, overlayA, deltaA, receiptsA, 2);
        }

        byte[] committed = file.GetPage(17);
        Assert.Equal(9, ReadRowInt32(committed, 0));
        Assert.Equal(101, ReadRowInt32(committed, 1));
        Assert.Equal(1, receiptsA.SemanticEvaluationCount);
        Assert.Equal(1, receiptsB.SemanticEvaluationCount);
        Assert.False(gate.IsHeld);

        // Unqualified External profile refuses honestly with NotModelled.UnqualifiedSharingProfile.
        PrepareProgramResult unqualified = SharedWriteCoordinator.PreparePublicationProgram(new SharedWritePreparationRequest
        {
            AttemptSerial = 3,
            LockerId = LockerA,
            OwnerIncarnation = 1,
            Cache = cache,
            Overlay = overlayA,
            Format = D,
            Mode = SharedWriteMode.External,
            Profile = QualifiedExternalWriteProfile(qualified: false),
            NativeAdapter = new PortableNativeRangeAdapter(),
            LocalLocks = localLocks,
            PublicationGate = gate,
            LockBudget = budget,
            Receipts = receiptsA,
            AcceptedDeltas = [deltaA],
        });
        Assert.Equal(PrepareProgramStatus.Unqualified, unqualified.Status);
        Assert.StartsWith("NotModelled.UnqualifiedSharingProfile", unqualified.FailureDetail, StringComparison.Ordinal);
    }

    [Fact]
    public void T_LOCK_42_R_LOCK_4_write_original_first_3197_keeps_editmode_1_second_overwrites_restored_succeeds()
    {
        byte[] p0 = CreateF76DataPage(row0Value: 10, row1Value: 0);
        int row0Off = RowPayloadOffset(p0, 0);
        int row1Off = RowPayloadOffset(p0, 1);

        var file = new TestFile(PageSize);
        file.SetPage(17, p0);
        var cache = new PageCache(file, file.Incarnation, PageSize, 8);
        var localLocks = new LocalLockManager();
        var gate = new ExternalPublicationGate();
        var budget = new LockBudgetPolicy();

        // Capture optimistic original bytes for row 0 (N=10).
        byte[] origRow0 = BitConverter.GetBytes(10);
        var optState = new OptimisticOriginalState
        {
            RowRoot = new RowId(17, 0),
            RowOffset = row0Off,
            OriginalRowBytes = origRow0,
            IsOptimistic = true,
            EditMode = 1,
        };

        // Another process changes row 0 on disk (10 -> 55).
        byte[] changed = CreateF76DataPage(row0Value: 55, row1Value: 0);
        using (PrivateOverlay peer = cache.CreateOverlay(LockerB))
        {
            Assert.True(peer.Edit(17, new BytePatch(row0Off, BitConverter.GetBytes(55))).Succeeded);
            Assert.True(cache.Publish(peer, file).Succeeded);
        }

        using PrivateOverlay overlayA = cache.CreateOverlay(LockerA);
        var patchA = new BytePatch(row0Off, BitConverter.GetBytes(100));
        Assert.True(overlayA.Edit(17, patchA).Succeeded);
        var receipts = new AcceptedSemanticReceipts();
        receipts.RecordCallback("cb-1");

        var req = new SharedWritePreparationRequest
        {
            AttemptSerial = 10,
            LockerId = LockerA,
            OwnerIncarnation = 1,
            Cache = cache,
            Overlay = overlayA,
            Format = D,
            Mode = SharedWriteMode.Local,
            LocalLocks = localLocks,
            PublicationGate = gate,
            LockBudget = budget,
            Scheduler = ImmediateScheduler.Instance,
            Receipts = receipts,
            AcceptedDeltas =
            [
                new AcceptedMutationDelta
                {
                    RowRoot = new RowId(17, 0),
                    DataPage = 17,
                    PageDeltas = [patchA],
                    OptimisticOriginal = optState,
                },
            ],
        };

        // First Update fails 3197 keeping EditMode = 1 and without replaying callbacks (R-LOCK-4 WRITE-ORIGINAL).
        PrepareProgramResult first = SharedWriteCoordinator.PreparePublicationProgram(req);
        Assert.Equal(PrepareProgramStatus.Failure, first.Status);
        Assert.Equal(3197, first.Error?.Number);
        Assert.Equal(1, optState.EditMode);
        Assert.True(optState.ConflictAlreadyReported);
        Assert.Equal(1, receipts.SemanticEvaluationCount);
        Assert.False(gate.IsHeld);

        // Second explicit Update succeeds and overwrites N = 100 (EditMode becomes 0).
        PrepareProgramResult second = SharedWriteCoordinator.PreparePublicationProgram(req);
        Assert.Equal(PrepareProgramStatus.Prepared, second.Status);
        Assert.Equal(0, optState.EditMode);
        Assert.Equal(100, ReadRowInt32(second.Prepared!.RebasedPageImages[17], 0));
        Assert.Equal(1, receipts.SemanticEvaluationCount);
        second.Prepared.Dispose();

        // Changed-then-restored case (write-original-changed-then-restored): peer changes row 1 (0 -> 77 -> 0), no conflict!
        var restoredOpt = new OptimisticOriginalState
        {
            RowRoot = new RowId(17, 1),
            RowOffset = row1Off,
            OriginalRowBytes = BitConverter.GetBytes(0),
            IsOptimistic = true,
            EditMode = 1,
        };
        using (PrivateOverlay peer2 = cache.CreateOverlay(LockerB))
        {
            Assert.True(peer2.Edit(17, new BytePatch(row1Off, BitConverter.GetBytes(77))).Succeeded);
            Assert.True(cache.Publish(peer2, file).Succeeded);
        }
        using (PrivateOverlay peer3 = cache.CreateOverlay(LockerB))
        {
            Assert.True(peer3.Edit(17, new BytePatch(row1Off, BitConverter.GetBytes(0))).Succeeded);
            Assert.True(cache.Publish(peer3, file).Succeeded);
        }

        var patchRow1 = new BytePatch(row1Off, BitConverter.GetBytes(200));
        PrepareProgramResult restoredResult = SharedWriteCoordinator.PreparePublicationProgram(new SharedWritePreparationRequest
        {
            AttemptSerial = 11,
            LockerId = LockerA,
            OwnerIncarnation = 1,
            Cache = cache,
            Overlay = overlayA,
            Format = D,
            Mode = SharedWriteMode.Local,
            LocalLocks = localLocks,
            PublicationGate = gate,
            LockBudget = budget,
            Scheduler = ImmediateScheduler.Instance,
            Receipts = receipts,
            AcceptedDeltas =
            [
                new AcceptedMutationDelta
                {
                    RowRoot = new RowId(17, 1),
                    DataPage = 17,
                    PageDeltas = [patchRow1],
                    OptimisticOriginal = restoredOpt,
                },
            ],
        });
        Assert.Equal(PrepareProgramStatus.Prepared, restoredResult.Status);
        Assert.Equal(0, restoredOpt.EditMode);
        Assert.Equal(200, ReadRowInt32(restoredResult.Prepared!.RebasedPageImages[17], 1));
        restoredResult.Prepared.Dispose();
    }

    [Fact]
    public void T_LOCK_43_isam_allocator_rebase_and_private_rollback_preserve_FD_02()
    {
        byte[] globalPage = new byte[PageSize];
        byte[] ownerPage = new byte[PageSize];
        globalPage[0x0FCA] = 0xFD; // B already committed page 81 (FF -> FD)
        ownerPage[0x0FCA] = 0x02;  // B already committed owner bit 02

        var file = new TestFile(PageSize);
        file.SetPage(2, globalPage);
        file.SetPage(3, ownerPage);
        file.SetPage(17, CreateF76DataPage());
        var cache = new PageCache(file, file.Incarnation, PageSize, 8);
        var localLocks = new LocalLockManager();
        var gate = new ExternalPublicationGate();
        var budget = new LockBudgetPolicy();
        var receipts = new AcceptedSemanticReceipts();

        using PrivateOverlay overlayA = cache.CreateOverlay(LockerA);
        AllocationReservation resA80 = SharedAllocatorRebase.CreateReservation(80);
        Assert.True(SharedAllocatorRebase.ApplyToOverlay(overlayA, 2, 3, resA80).Succeeded);

        PrepareProgramResult prep = SharedWriteCoordinator.PreparePublicationProgram(new SharedWritePreparationRequest
        {
            AttemptSerial = 20,
            LockerId = LockerA,
            OwnerIncarnation = 1,
            Cache = cache,
            Overlay = overlayA,
            Format = D,
            Mode = SharedWriteMode.Local,
            LocalLocks = localLocks,
            PublicationGate = gate,
            LockBudget = budget,
            Scheduler = ImmediateScheduler.Instance,
            Receipts = receipts,
            AcceptedDeltas =
            [
                new AcceptedMutationDelta
                {
                    RowRoot = new RowId(17, 0),
                    DataPage = 17,
                    GlobalMapPage = 2,
                    OwnerMapPage = 3,
                    AllocationReservations = [resA80],
                },
            ],
        });

        Assert.Equal(PrepareProgramStatus.Prepared, prep.Status);
        Assert.Equal(0xFC, prep.Prepared!.RebasedPageImages[2][0x0FCA]);
        Assert.Equal(0x03, prep.Prepared.RebasedPageImages[3][0x0FCA]);
        prep.Prepared.Dispose();

        // Private rollback before native write leaves sibling committed FD / 02 intact on disk.
        var reservations = new List<AllocationReservation> { resA80 };
        LocalScopeRollbackResult rb = SharedWriteCoordinator.RollbackLocalScope(new LocalScopeRollbackRequest
        {
            LockerId = LockerA,
            Cache = cache,
            Overlay = overlayA,
            LocalLocks = localLocks,
            HasNativeEffects = false,
            ReleaseTransactionLocks = true,
            PrivateAllocationReservations = reservations,
        });
        Assert.True(rb.Succeeded);
        Assert.False(rb.WroteNativeRestorePages);
        Assert.Empty(reservations);
        Assert.Equal(0xFD, file.GetPage(2)[0x0FCA]);
        Assert.Equal(0x02, file.GetPage(3)[0x0FCA]);
    }

    [Fact]
    public void T_LOCK_44_structural_index_closure_revalidates_uniqueness_3022_3260_without_semantic_replay()
    {
        byte[] leaf30 = CreateIndexLeafPage(tableDefPage: 0x20, EncodeIndexLeafEntry(10, 17, 0));
        var file = new TestFile(PageSize);
        file.SetPage(17, CreateF76DataPage());
        file.SetPage(30, leaf30);
        var cache = new PageCache(file, file.Incarnation, PageSize, 8);
        var localLocks = new LocalLockManager();
        var gate = new ExternalPublicationGate();
        var budget = new LockBudgetPolicy();
        var receipts = new AcceptedSemanticReceipts();
        receipts.RecordAutoNumber(0x20, 42);
        receipts.RecordCallback("cb-insert");

        var physicalIndex = new PhysicalIndex(
            Number: 0,
            Columns: [new IndexColumn(0, Ascending: true, Flags: 0)],
            OwnedMap: new RowLocator(4, 0),
            RootPage: 30,
            Flags: 0x01,
            UniqueEntryCount: 1);

        using PrivateOverlay overlayA = cache.CreateOverlay(LockerA);

        // Case 1: Traverse from RootPage onto fresh committed leaf and insert non-conflicting key 20, preserving key 10.
        PrepareProgramResult insert20 = SharedWriteCoordinator.PreparePublicationProgram(new SharedWritePreparationRequest
        {
            AttemptSerial = 30,
            LockerId = LockerA,
            OwnerIncarnation = 1,
            Cache = cache,
            Overlay = overlayA,
            Format = D,
            Mode = SharedWriteMode.Local,
            LocalLocks = localLocks,
            PublicationGate = gate,
            LockBudget = budget,
            Receipts = receipts,
            AcceptedDeltas =
            [
                new AcceptedMutationDelta
                {
                    RowRoot = new RowId(17, 1),
                    DataPage = 17,
                    IndexDeltas =
                    [
                        new IndexClosureDelta
                        {
                            PhysicalIndex = physicalIndex,
                            TableDefPage = 0x20,
                            TargetLeafPage = 0, // force root traversal via IndexNavigator
                            TraverseFromRoot = true,
                            IsUnique = true,
                            NewKeyBytes = EncodeInt32Key(20),
                            NewEntry = EncodeIndexLeafEntry(20, 17, 1),
                        },
                    ],
                },
            ],
        });
        Assert.Equal(PrepareProgramStatus.Prepared, insert20.Status);
        Assert.False(insert20.Prepared!.RebasedPageImages.ContainsKey(0)); // Page 0 must never be pinned as a target leaf!
        IndexPage decoded = IndexPages.Decode(insert20.Prepared.RebasedPageImages[30], D, out _)!;
        Assert.Equal(2, decoded.Count);
        Assert.Equal(2, receipts.SemanticEvaluationCount); // Never replayed AutoNumber or callback!
        insert20.Prepared.Dispose();

        // Case 2: Another locker holds an uncommitted Transaction lock on leaf 30 -> 3260 (External) without replaying AutoNumbers.
        Assert.True(localLocks.Acquire(LockerB, [new LockResource(30, LockPurpose.IndexLeaf)], LockLifetime.Transaction, LockWaitPolicy.NoWait, ImmediateScheduler.Instance).Granted);
        PrepareProgramResult locked3260 = SharedWriteCoordinator.PreparePublicationProgram(new SharedWritePreparationRequest
        {
            AttemptSerial = 31,
            LockerId = LockerA,
            OwnerIncarnation = 1,
            Cache = cache,
            Overlay = overlayA,
            Format = D,
            Mode = SharedWriteMode.External,
            Profile = QualifiedExternalWriteProfile(),
            NativeAdapter = new PortableNativeRangeAdapter(),
            LocalLocks = localLocks,
            PublicationGate = gate,
            LockBudget = budget,
            Receipts = receipts,
            AcceptedDeltas =
            [
                new AcceptedMutationDelta
                {
                    RowRoot = new RowId(17, 1),
                    DataPage = 17,
                    IndexDeltas =
                    [
                        new IndexClosureDelta
                        {
                            PhysicalIndex = physicalIndex,
                            TableDefPage = 0x20,
                            TargetLeafPage = 30,
                            IsUnique = true,
                            NewKeyBytes = EncodeInt32Key(20),
                            NewEntry = EncodeIndexLeafEntry(20, 17, 1),
                        },
                    ],
                },
            ],
        });
        Assert.Equal(PrepareProgramStatus.Failure, locked3260.Status);
        Assert.Equal(3260, locked3260.Error?.Number);
        Assert.Equal(2, receipts.SemanticEvaluationCount);

        // Case 3: LockerB commits key 20 and releases leaf 30 -> LockerA's uniqueness check raises 3022 without replay.
        localLocks.ReleaseAll(LockerB, LockLifetime.Transaction);
        byte[] leafWith20 = CreateIndexLeafPage(0x20, EncodeIndexLeafEntry(10, 17, 0), EncodeIndexLeafEntry(20, 18, 0));
        file.SetPage(30, leafWith20);
        cache.InvalidateUnprotectedExternalBindings(activeCertificate: null, [30]);

        PrepareProgramResult dup3022 = SharedWriteCoordinator.PreparePublicationProgram(new SharedWritePreparationRequest
        {
            AttemptSerial = 32,
            LockerId = LockerA,
            OwnerIncarnation = 1,
            Cache = cache,
            Overlay = overlayA,
            Format = D,
            Mode = SharedWriteMode.Local,
            LocalLocks = localLocks,
            PublicationGate = gate,
            LockBudget = budget,
            Receipts = receipts,
            AcceptedDeltas =
            [
                new AcceptedMutationDelta
                {
                    RowRoot = new RowId(17, 1),
                    DataPage = 17,
                    IndexDeltas =
                    [
                        new IndexClosureDelta
                        {
                            PhysicalIndex = physicalIndex,
                            TableDefPage = 0x20,
                            TargetLeafPage = 30,
                            IsUnique = true,
                            NewKeyBytes = EncodeInt32Key(20),
                            NewEntry = EncodeIndexLeafEntry(20, 17, 1),
                        },
                    ],
                },
            ],
        });
        Assert.Equal(PrepareProgramStatus.Failure, dup3022.Status);
        Assert.Equal(MutationError.Duplicate, dup3022.Error?.Number);
        Assert.Equal(2, receipts.SemanticEvaluationCount);
    }

    [Fact]
    public void T_LOCK_45_late_resource_discovery_returns_ReplanPhysicalPreparation_keeping_grants_and_receipts()
    {
        var file = new TestFile(PageSize);
        file.SetPage(17, CreateF76DataPage());
        var cache = new PageCache(file, file.Incarnation, PageSize, 8);
        var localLocks = new LocalLockManager();
        var gate = new ExternalPublicationGate();
        var budget = new LockBudgetPolicy();
        var receipts = new AcceptedSemanticReceipts();
        receipts.RecordAutoNumber(0x20, 77);
        receipts.RecordCallback("cb-late-discovery");

        // LockerA already holds a Transaction lock on data page 17.
        Assert.True(localLocks.Acquire(LockerA, [new LockResource(17, LockPurpose.DataPage)], LockLifetime.Transaction, LockWaitPolicy.NoWait, ImmediateScheduler.Instance).Granted);

        using PrivateOverlay overlayA = cache.CreateOverlay(LockerA);
        PrepareProgramResult replan = SharedWriteCoordinator.PreparePublicationProgram(new SharedWritePreparationRequest
        {
            AttemptSerial = 40,
            LockerId = LockerA,
            OwnerIncarnation = 1,
            Cache = cache,
            Overlay = overlayA,
            Format = D,
            Mode = SharedWriteMode.External,
            Profile = QualifiedExternalWriteProfile(),
            NativeAdapter = new PortableNativeRangeAdapter(),
            LocalLocks = localLocks,
            PublicationGate = gate,
            LockBudget = budget,
            Receipts = receipts,
            PreflightLocalClaims = [new LockResource(17, LockPurpose.DataPage)],
            PreflightNativeTargets = [new ExternalResourceTarget(ExternalReferenceKind.DataRootPage, 17, 0, 0x20, NativeIntentRole.PagePublication)],
            AcceptedDeltas =
            [
                new AcceptedMutationDelta
                {
                    RowRoot = new RowId(17, 0),
                    DataPage = 17,
                },
            ],
            LateClosureDiscovery = _ =>
            [
                new LateDiscoveredResource(
                    new LockResource(31, LockPurpose.IndexLeaf),
                    new ExternalResourceTarget(ExternalReferenceKind.TableDescriptor, 0x20, null, 0x20, NativeIntentRole.ReadTopology),
                    "Split discovered lower-ranked ReadTopology + unacquired leaf 31"),
            ],
        });

        Assert.Equal(PrepareProgramStatus.ReplanPhysicalPreparation, replan.Status);
        Assert.True(replan.GateReleasedForReplan);
        Assert.True(replan.TransactionGrantsRetained);
        Assert.True(replan.SemanticReceiptsPreserved);
        Assert.False(gate.IsHeld);
        Assert.Equal(1UL, gate.ReplanReleases);
        Assert.Equal(LockerA, localLocks.Holding(17)!.Value.Holder); // Transaction grant retained!
        Assert.Equal(2, receipts.SemanticEvaluationCount); // Receipts preserved without replay!
    }

    [Fact]
    public void T_LOCK_45_multi_file_existing_private_gate_is_released_on_replan()
    {
        var file = new TestFile(PageSize);
        file.SetPage(17, CreateF76DataPage());
        var cache = new PageCache(file, file.Incarnation, PageSize, 8);
        var localLocks = new LocalLockManager();
        var gate1 = new ExternalPublicationGate();
        var gate2 = new ExternalPublicationGate();
        var budget = new LockBudgetPolicy();
        var receipts = new AcceptedSemanticReceipts();
        receipts.RecordAutoNumber(0x20, 99);

        Assert.True(gate1.TryEnter(attemptSerial: 77, LockerA, out ExternalPublicationGateLease? gate1Lease, out _));
        Assert.True(gate1.IsHeld);

        using PrivateOverlay overlayA = cache.CreateOverlay(LockerA);
        PrepareProgramResult replan = SharedWriteCoordinator.PreparePublicationProgram(new SharedWritePreparationRequest
        {
            AttemptSerial = 77,
            LockerId = LockerA,
            OwnerIncarnation = 1,
            Cache = cache,
            Overlay = overlayA,
            Format = D,
            Mode = SharedWriteMode.Local,
            LocalLocks = localLocks,
            PublicationGate = gate2,
            ExistingPrivateGate = gate1Lease,
            LockBudget = budget,
            Receipts = receipts,
            PreflightLocalClaims = [new LockResource(18, LockPurpose.DataPage)],
            AcceptedDeltas = [],
        });

        Assert.Equal(PrepareProgramStatus.ReplanPhysicalPreparation, replan.Status);
        Assert.True(replan.GateReleasedForReplan);
        Assert.True(gate1Lease!.IsReleased);
        Assert.False(gate1.IsHeld);
        Assert.Equal(1UL, gate1.ReplanReleases);
        Assert.False(gate2.IsHeld);
        Assert.Equal(1, receipts.SemanticEvaluationCount);
    }

    [Fact]
    public void T_LOCK_46_private_and_effectful_rollback_preserve_sibling_committed_row_101()
    {
        byte[] p0 = CreateF76DataPage(row0Value: 7, row1Value: 100);
        int row0Off = RowPayloadOffset(p0, 0);
        int row1Off = RowPayloadOffset(p0, 1);

        var file = new TestFile(PageSize);
        file.SetPage(17, p0);
        var cache = new PageCache(file, file.Incarnation, PageSize, 8);
        var localLocks = new LocalLockManager();

        // Locker B commits row 1: 100 -> 101.
        using (PrivateOverlay overlayB = cache.CreateOverlay(LockerB))
        {
            Assert.True(overlayB.Edit(17, new BytePatch(row1Off, BitConverter.GetBytes(101))).Succeeded);
            Assert.True(cache.Publish(overlayB, file).Succeeded);
        }
        int writesAfterB = file.Writes;

        // Locker A holds private row 0 change (7 -> 9) and rolls back purely privately: zero native writes, (7,101) survives!
        using PrivateOverlay overlayA = cache.CreateOverlay(LockerA);
        Assert.True(localLocks.Acquire(LockerA, [new LockResource(17, LockPurpose.DataPage)], LockLifetime.Transaction, LockWaitPolicy.NoWait, ImmediateScheduler.Instance).Granted);
        Assert.True(overlayA.Edit(17, new BytePatch(row0Off, BitConverter.GetBytes(9))).Succeeded);

        LocalScopeRollbackResult privateRb = SharedWriteCoordinator.RollbackLocalScope(new LocalScopeRollbackRequest
        {
            LockerId = LockerA,
            Cache = cache,
            Overlay = overlayA,
            LocalLocks = localLocks,
            HasNativeEffects = false,
            ReleaseTransactionLocks = true,
        });

        Assert.True(privateRb.Succeeded);
        Assert.False(privateRb.WroteNativeRestorePages);
        Assert.False(privateRb.DelegatedToEffectfulCompensation);
        Assert.Equal(writesAfterB, file.Writes); // No before-page write!
        Assert.Equal(7, ReadRowInt32(file.GetPage(17), 0));
        Assert.Equal(101, ReadRowInt32(file.GetPage(17), 1));

        // Effectful rollback delegates to ResolutionAttempt scoped compensation without restoring whole before-pages.
        var compReceipt = new ResolutionReceipt
        {
            WorkspaceIncarnation = 1,
            ResolutionSerial = 5,
            LogicalScopeOutcome = ResolutionLogicalOutcome.RolledBack,
            Participants = [],
            CompletedLogicalNodes = [ResolutionNodeKind.RollbackCompiled, ResolutionNodeKind.RollbackExecuted],
            NativeSurvivalEvidence = NativeSurvivalEvidence.Empty(),
            Return = new ReturnEvidence { ReturnPrepared = true, AdapterHandoff = true },
            IsRollback = true,
        };
        LocalScopeRollbackResult effectfulRb = SharedWriteCoordinator.RollbackLocalScope(new LocalScopeRollbackRequest
        {
            LockerId = LockerA,
            Cache = cache,
            Overlay = overlayA,
            LocalLocks = localLocks,
            HasNativeEffects = true,
            CompensateEffectfulScope = () => compReceipt,
        });
        Assert.True(effectfulRb.Succeeded);
        Assert.True(effectfulRb.DelegatedToEffectfulCompensation);
        Assert.Equal(ResolutionLogicalOutcome.RolledBack, effectfulRb.CompensationReceipt!.LogicalScopeOutcome);
        Assert.Equal(101, ReadRowInt32(file.GetPage(17), 1));
    }

    [Fact]
    public void T_LOCK_48_export_crash_cuts_produces_distinct_opener_images_without_sidecar()
    {
        byte[] p0 = CreateF76DataPage(row0Value: 7, row1Value: 100);
        int row0Off = RowPayloadOffset(p0, 0);

        var file = new TestFile(PageSize);
        file.SetPage(17, p0);
        byte[] baseImage = new byte[18 * PageSize];
        p0.CopyTo(baseImage.AsSpan(17 * PageSize));

        var cache = new PageCache(file, file.Incarnation, PageSize, 8);
        var localLocks = new LocalLockManager();
        var gate = new ExternalPublicationGate();
        var budget = new LockBudgetPolicy();
        var receipts = new AcceptedSemanticReceipts();

        using PrivateOverlay overlayA = cache.CreateOverlay(LockerA);
        var patchA = new BytePatch(row0Off, BitConverter.GetBytes(9));
        Assert.True(overlayA.Edit(17, patchA).Succeeded);

        PrepareProgramResult prep = SharedWriteCoordinator.PreparePublicationProgram(new SharedWritePreparationRequest
        {
            AttemptSerial = 50,
            LockerId = LockerA,
            OwnerIncarnation = 1,
            Cache = cache,
            Overlay = overlayA,
            Format = D,
            Mode = SharedWriteMode.Local,
            LocalLocks = localLocks,
            PublicationGate = gate,
            LockBudget = budget,
            Receipts = receipts,
            PageRoles = new Dictionary<ulong, PageRole> { [17] = PageRole.Data },
            AcceptedDeltas =
            [
                new AcceptedMutationDelta
                {
                    RowRoot = new RowId(17, 0),
                    DataPage = 17,
                    PageDeltas = [patchA],
                },
            ],
        });
        Assert.Equal(PrepareProgramStatus.Prepared, prep.Status);
        using PreparedParticipantProgram prepared = prep.Prepared!;

        CrashCutEnumeration cuts = SharedWriteCoordinator.ExportCrashCuts(
            baseImage,
            prepared,
            [ProgramPolicy.CrashOrderData, ProgramPolicy.CrashOrderIndex],
            file.Incarnation);
        Assert.NotEmpty(cuts.Cuts);
        Assert.True(cuts.DistinctArtifacts.Count >= 2);
        Assert.All(cuts.Cuts, c => Assert.False(c.IsObservedAceOutcome));
        // Final cut reflects committed row 0 = 9 and preserved row 1 = 100.
        byte[] finalCut = cuts.Cuts[^1].Image;
        Assert.Equal(9, ReadRowInt32(finalCut.AsSpan(17 * PageSize, PageSize), 0));
        Assert.Equal(100, ReadRowInt32(finalCut.AsSpan(17 * PageSize, PageSize), 1));
    }

    [Fact]
    public void R_LOCK_4_r_q71_rlock4_cancel_update_close_release_and_killed_holder_recovery()
    {
        // Grounded in:
        // - evidence/r-q71-rlock4/write-fail-cancel-vs-close-release/r-q71-rlock4.write-fail-cancel-vs-close-release.cff011f414.a1.json
        // - evidence/r-q71-rlock4/write-fail-kill-and-fast-reacquire/r-q71-rlock4.write-fail-kill-and-fast-reacquire.b916bf6122.a1.json
        byte[] page1 = new byte[PageSize];
        BinaryPrimitives.WriteInt32LittleEndian(page1.AsSpan(0, 4), 10);   // ID=1 N=10
        BinaryPrimitives.WriteInt32LittleEndian(page1.AsSpan(4, 4), 0);    // ID=1 V=0
        BinaryPrimitives.WriteInt32LittleEndian(page1.AsSpan(8, 4), 100);  // ID=10 N=100
        BinaryPrimitives.WriteInt32LittleEndian(page1.AsSpan(12, 4), 0);   // ID=10 V=0
        byte[] page2 = new byte[PageSize];
        BinaryPrimitives.WriteInt32LittleEndian(page2.AsSpan(0, 4), 400);  // ID=40 N=400
        BinaryPrimitives.WriteInt32LittleEndian(page2.AsSpan(4, 4), 0);    // ID=40 V=0

        // Part 1: write-fail-cancel-vs-close-release (CancelUpdate, Update, Recordset.Close, Database.Close)
        var lifecycle1 = new ExternalWriteLifecycle(new Dictionary<ulong, byte[]> { [1] = page1, [2] = page2 }, QualifiedExternalWriteProfile());
        lifecycle1.OpenDatabase(LockerA, processId: 101);
        Assert.Equal(64, lifecycle1.LockFileSizeBytes);
        lifecycle1.OpenDatabase(LockerB, processId: 202);
        Assert.True(lifecycle1.LockFileExists);
        Assert.Equal(128, lifecycle1.LockFileSizeBytes);

        // Phase 1: CancelUpdate discards 9001 and immediately releases lock.
        ExternalCursorLifetime ra = lifecycle1.OpenRecordset(LockerA, ExternalCursorKind.Dynaset);
        Assert.True(lifecycle1.BeginPessimisticEdit(ra, dataPage: 1, valueOffset: 0, newValue: 9001).Succeeded);
        Assert.Equal(1, lifecycle1.GetEditMode(ra));
        ExternalOperationOutcome blocked1 = lifecycle1.ExecuteUpdate(LockerB, dataPage: 1, valueOffset: 4, delta: 1);
        Assert.False(blocked1.Succeeded);
        Assert.Equal(3260, blocked1.DaoError);
        Assert.Equal(0, blocked1.RecordsAffected);

        Assert.True(lifecycle1.CancelUpdate(ra).Succeeded);
        Assert.Equal(0, lifecycle1.GetEditMode(ra));
        ExternalOperationOutcome afterCancel = lifecycle1.ExecuteUpdate(LockerB, dataPage: 1, valueOffset: 4, delta: 1);
        Assert.True(afterCancel.Succeeded);
        Assert.Equal(1, afterCancel.RecordsAffected);
        Assert.Equal(10, lifecycle1.ReadCommittedInt32(1, 0));
        Assert.Equal(1, lifecycle1.ReadCommittedInt32(1, 4));

        // Phase 2: Update persists 9002 and immediately releases lock.
        Assert.True(lifecycle1.BeginPessimisticEdit(ra, dataPage: 1, valueOffset: 0, newValue: 9002).Succeeded);
        Assert.Equal(3260, lifecycle1.ExecuteUpdate(LockerB, dataPage: 1, valueOffset: 4, delta: 1).DaoError);
        Assert.True(lifecycle1.Update(ra).Succeeded);
        Assert.Equal(0, lifecycle1.GetEditMode(ra));
        Assert.True(lifecycle1.ExecuteUpdate(LockerB, dataPage: 1, valueOffset: 4, delta: 1).Succeeded);
        Assert.Equal(9002, lifecycle1.ReadCommittedInt32(1, 0));
        Assert.Equal(2, lifecycle1.ReadCommittedInt32(1, 4));

        // Phase 3: Recordset.Close discards 9003 and immediately releases lock.
        Assert.True(lifecycle1.BeginPessimisticEdit(ra, dataPage: 1, valueOffset: 0, newValue: 9003).Succeeded);
        Assert.Equal(3260, lifecycle1.ExecuteUpdate(LockerB, dataPage: 1, valueOffset: 4, delta: 1).DaoError);
        lifecycle1.CloseRecordset(ra);
        Assert.True(lifecycle1.ExecuteUpdate(LockerB, dataPage: 1, valueOffset: 4, delta: 1).Succeeded);
        Assert.Equal(9002, lifecycle1.ReadCommittedInt32(1, 0));
        Assert.Equal(3, lifecycle1.ReadCommittedInt32(1, 4));

        // Phase 4: Database.Close (with edited Recordset rc still open) discards 9004 and releases lock.
        ExternalCursorLifetime rc = lifecycle1.OpenRecordset(LockerA, ExternalCursorKind.Dynaset);
        Assert.True(lifecycle1.BeginPessimisticEdit(rc, dataPage: 1, valueOffset: 0, newValue: 9004).Succeeded);
        Assert.Equal(3260, lifecycle1.ExecuteUpdate(LockerB, dataPage: 1, valueOffset: 4, delta: 1).DaoError);
        lifecycle1.CloseDatabase(LockerA);
        Assert.True(rc.IsClosed);
        Assert.True(lifecycle1.ExecuteUpdate(LockerB, dataPage: 1, valueOffset: 4, delta: 1).Succeeded);
        Assert.Equal(9002, lifecycle1.ReadCommittedInt32(1, 0));
        Assert.Equal(4, lifecycle1.ReadCommittedInt32(1, 4));
        lifecycle1.CloseDatabase(LockerB);
        Assert.False(lifecycle1.LockFileExists);

        // Part 2: write-fail-kill-and-fast-reacquire (0xDEAD TerminateProcess -> 0 B leaked, OS lock release, .laccdb 128 B)
        var lifecycle2 = new ExternalWriteLifecycle(new Dictionary<ulong, byte[]> { [1] = page1, [2] = page2 }, QualifiedExternalWriteProfile());
        lifecycle2.OpenDatabase(LockerA, processId: 47520);
        lifecycle2.OpenDatabase(LockerB, processId: 47521);

        lifecycle2.BeginTransaction(LockerA);
        Assert.True(lifecycle2.ExecuteUpdate(LockerA, dataPage: 1, valueOffset: 0, delta: 9000).Succeeded); // ID=1 N uncommitted
        Assert.True(lifecycle2.ExecuteUpdate(LockerA, dataPage: 1, valueOffset: 8, delta: 9000).Succeeded); // ID=10 N uncommitted
        ExternalCursorLifetime rs40 = lifecycle2.OpenRecordset(LockerA, ExternalCursorKind.Dynaset);
        Assert.True(lifecycle2.BeginPessimisticEdit(rs40, dataPage: 2, valueOffset: 0, newValue: 9999).Succeeded); // ID=40 EditMode=1

        // Before kill: competing writes fail 3260 and 0 bytes of A's uncommitted changes reached disk!
        Assert.Equal(3260, lifecycle2.ExecuteUpdate(LockerB, dataPage: 1, valueOffset: 4, delta: 1).DaoError);
        Assert.Equal(3260, lifecycle2.ExecuteUpdate(LockerB, dataPage: 1, valueOffset: 12, delta: 1).DaoError);
        Assert.Equal(3260, lifecycle2.ExecuteUpdate(LockerB, dataPage: 2, valueOffset: 4, delta: 1).DaoError);
        Assert.Equal(10, lifecycle2.ReadCommittedInt32(1, 0));
        Assert.Equal(100, lifecycle2.ReadCommittedInt32(1, 8));
        Assert.Equal(400, lifecycle2.ReadCommittedInt32(2, 0));

        // Kill holder process (0xDEAD): OS releases locks immediately, 0 B uncommitted leakage, .laccdb stays 128 B.
        lifecycle2.KillHolderProcess(LockerA);
        Assert.True(lifecycle2.LockFileExists);
        Assert.Equal(128, lifecycle2.LockFileSizeBytes);
        Assert.Empty(lifecycle2.ActiveNativeGrants);

        // Survivor immediately updates ID=1, ID=40, and transactional ID=10 on first probe!
        Assert.True(lifecycle2.ExecuteUpdate(LockerB, dataPage: 1, valueOffset: 4, delta: 1).Succeeded);
        Assert.True(lifecycle2.ExecuteUpdate(LockerB, dataPage: 2, valueOffset: 4, delta: 1).Succeeded);
        lifecycle2.BeginTransaction(LockerB);
        Assert.True(lifecycle2.ExecuteUpdate(LockerB, dataPage: 1, valueOffset: 12, delta: 1).Succeeded);
        Assert.True(lifecycle2.CommitTransaction(LockerB).Succeeded);

        // Close survivor -> .laccdb disappears; independent read shows uncommitted A values gone, B writes intact.
        lifecycle2.CloseDatabase(LockerB);
        Assert.False(lifecycle2.LockFileExists);
        Assert.Equal(10, lifecycle2.ReadCommittedInt32(1, 0));
        Assert.Equal(1, lifecycle2.ReadCommittedInt32(1, 4));
        Assert.Equal(100, lifecycle2.ReadCommittedInt32(1, 8));
        Assert.Equal(1, lifecycle2.ReadCommittedInt32(1, 12));
        Assert.Equal(400, lifecycle2.ReadCommittedInt32(2, 0));
        Assert.Equal(1, lifecycle2.ReadCommittedInt32(2, 4));

        // Same-process conflict maps to 3188; unqualified sharing profile refuses honestly.
        var sameProc = new ExternalWriteLifecycle(new Dictionary<ulong, byte[]> { [1] = page1 }, QualifiedExternalWriteProfile());
        sameProc.OpenDatabase(LockerA, processId: 500);
        sameProc.OpenDatabase(LockerB, processId: 500);
        ExternalCursorLifetime rsSame = sameProc.OpenRecordset(LockerA, ExternalCursorKind.Dynaset);
        Assert.True(sameProc.BeginPessimisticEdit(rsSame, dataPage: 1, valueOffset: 0, newValue: 123).Succeeded);
        ExternalOperationOutcome sameProcBlocked = sameProc.ExecuteUpdate(LockerB, dataPage: 1, valueOffset: 4, delta: 1);
        Assert.False(sameProcBlocked.Succeeded);
        Assert.Equal(MutationError.LockedBySession, sameProcBlocked.DaoError);
        sameProc.CloseDatabase(LockerA);
        sameProc.CloseDatabase(LockerB);

        var unqualLifecycle = new ExternalWriteLifecycle(new Dictionary<ulong, byte[]> { [1] = page1 }, QualifiedExternalWriteProfile(qualified: false));
        unqualLifecycle.OpenDatabase(LockerA, processId: 600);
        ExternalOperationOutcome unqualOutcome = unqualLifecycle.ExecuteUpdate(LockerA, dataPage: 1, valueOffset: 4, delta: 1);
        Assert.False(unqualOutcome.Succeeded);
        Assert.StartsWith("NotModelled.UnqualifiedSharingProfile", unqualOutcome.ErrorMessage, StringComparison.Ordinal);
        unqualLifecycle.CloseDatabase(LockerA);
    }
}
