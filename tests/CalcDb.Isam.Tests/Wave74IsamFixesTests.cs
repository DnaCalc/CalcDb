using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Tests.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;

namespace CalcDb.Isam.Tests;

/// <summary>
/// Regression tests for BUG-CRB-126 (TableCursor rollback coherence without OnRowUpdated / weak registration /
/// IndexOrder._currentKey refresh / vanished uncommitted insert transition; ExternalCursorLifetime per-cursor
/// PendingEdit release &amp; ExternalWriteLifecycle NoEdit/re-entrant Edit/transactional Update staging + rollback;
/// PreparedParticipantProgram.Dispose grant release &amp; SharedWriteCoordinator Step 8 workingPages-overlay IndexNavigator).
/// </summary>
public sealed unsafe class Wave74IsamFixesTests
{
    private const int PageSize = 4096;
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private const string EditFixture = "71c42e613e63fe3e63f039644361c9de802a35d12605ec28ea0daa75f697f72b";

    private static ColumnDescriptor Col(TableDefinition t, string name) => t.Columns.Single(c => c.Name == name);
    private static SeekKey KeyI4(long v) => new(new KeyValue(KeyValueKind.Integer, Integer: v));
    private static NativeVariant I4(int v) => new() { Vt = (ushort)VarType.I4, Int64 = (uint)v };

    private sealed class ImmediateScheduler : ILockScheduler
    {
        public void Wait(LockerId waiter, LockConflict conflict, TimeSpan delay) { }
    }

    private static NativeSharingProfile QualifiedExternalWriteProfile() =>
        new()
        {
            EngineAndFileContext = new("ACE16", "ACCDB", "PageMode"),
            ActiveOpenMode = NativeOpenMode.SharedReadWrite,
            ProfileGeneration = 1,
            RequestedPublicSetting = "Default",
            EffectiveObservedSetting = "PageMode",
            ResourceRecipes =
            [
                new NativeResourceRecipe
                {
                    Role = NativeIntentRole.ReadTopology,
                    CanonicalAliasGroup = "read-topology",
                    NativeHandleRole = NativeResourceNamespace.LockFile,
                    OrderRank = 1,
                    OffsetAndLengthRuleDescription = "Read topology",
                    OffsetAndLengthRule = _ => (0x100000UL, 1UL),
                    Mode = NativeLockMode.Shared,
                    SupportingCaptureIds = ["r-q70-rlock3/read-path-index-relocate-coherence"],
                    QualifiedEnvironment = "Windows 11 x64 ACE 16.0",
                },
                new NativeResourceRecipe
                {
                    Role = NativeIntentRole.EditOwner,
                    CanonicalAliasGroup = "edit-owner",
                    NativeHandleRole = NativeResourceNamespace.LockFile,
                    OrderRank = 2,
                    OffsetAndLengthRuleDescription = "Page edit owner",
                    OffsetAndLengthRule = t => (0x200000UL + (t.PageNumber * 4UL), 1UL),
                    Mode = NativeLockMode.Exclusive,
                    SupportingCaptureIds = ["r-q71-rlock4/write-fail-cancel-vs-close-release"],
                    QualifiedEnvironment = "Windows 11 x64 ACE 16.0",
                },
                new NativeResourceRecipe
                {
                    Role = NativeIntentRole.PagePublication,
                    CanonicalAliasGroup = "page-publication",
                    NativeHandleRole = NativeResourceNamespace.LockFile,
                    OrderRank = 3,
                    OffsetAndLengthRuleDescription = "Page publication",
                    OffsetAndLengthRule = t => (0x300000UL + (t.PageNumber * 4UL), 1UL),
                    Mode = NativeLockMode.Exclusive,
                    SupportingCaptureIds = ["r-q71-rlock4/write-fail-kill-and-fast-reacquire"],
                    QualifiedEnvironment = "Windows 11 x64 ACE 16.0",
                },
            ],
            ReadWindowRecipe = new("READ-PATH", true, ["r-q70-rlock3/read-path-index-relocate-coherence"]),
            SourceRefreshRecipe = new("READ-REFRESH", true, ["r-q2-cat-txn-lock/read-refresh-fine-grid"]),
            IdentityRecipe = new("READ-ID", true, ["r-q-cat-txn-lock/read-id-delete-reinsert-late"]),
            EditAndUpdateRecipes = new("WRITE-TIMING", true, ["r-q71-rlock4/write-fail-cancel-vs-close-release"]),
            StructuralAndAllocationRecipes = new("WRITE-TREE", true, ["r-lock-3-4-txn/write-tree-unique-candidate"]),
            PublicationAndRollbackRecipes = new("WRITE-FAIL", true, ["r-q71-rlock4/write-fail-kill-and-fast-reacquire"]),
            FailureAndClosePolicy = new("WRITE-FAIL", true, ["r-q71-rlock4/write-fail-kill-and-fast-reacquire"]),
        };

    private static byte[] EncodeInt32IndexEntry(int value, uint dataPage, byte rowSlot)
    {
        byte[] entry = new byte[9];
        entry[0] = 0x7F;
        uint ordered = unchecked((uint)value) ^ 0x80000000u;
        BinaryPrimitives.WriteUInt32BigEndian(entry.AsSpan(1, 4), ordered);
        entry[5] = (byte)(dataPage >> 16);
        entry[6] = (byte)(dataPage >> 8);
        entry[7] = (byte)dataPage;
        entry[8] = rowSlot;
        return entry;
    }

    private static byte[] EncodeInteriorEntry(int value, uint dataPage, byte rowSlot, uint childPage)
    {
        byte[] entry = new byte[13];
        EncodeInt32IndexEntry(value, dataPage, rowSlot).CopyTo(entry, 0);
        BinaryPrimitives.WriteUInt32BigEndian(entry.AsSpan(9, 4), childPage);
        return entry;
    }

    [Fact]
    public void TableCursor_without_OnRowUpdated_refreshes_key_on_rollback_and_transitions_on_vanished_insert()
    {
        using var file = new ReplayFixture(EditFixture);
        using var ws = new TransactionCoordinator(new LockerId(1)) { Publisher = file, Scheduler = new ImmediateScheduler(), Clock = static () => TimeSpan.Zero };
        (TableDefinition r, TableEditContext rCtx) = file.Table("R")!.Value;
        ulong pages = file.Image.PageCount;
        var dynamicSource = new PageSource(file.Cache, ws);

        // 1. Observer cursor positioned on a row whose key was changed by ANOTHER cursor (never called OnRowUpdated on observer).
        using TableCursor observer = TableCursor.Open(dynamicSource, D, r, pages, 1, out _)!;
        using TableCursor writer = TableCursor.Open(dynamicSource, D, r, pages, 1, out _)!;
        Assert.Equal(IndexRefusal.None, observer.SetIndex("PK_R"));
        Assert.Equal(IndexRefusal.None, writer.SetIndex("PK_R"));
        using var frame = new EditFrame(rCtx, writer, ws);

        Assert.Null(ws.BeginTrans());
        Assert.Equal(IndexRefusal.None, writer.Seek(SeekOperator.Equal, [KeyI4(10)], out bool found10));
        Assert.True(found10);
        Assert.True(frame.Edit().Succeeded);
        Assert.True(frame.Assign(Col(r, "ID"), I4(100)).Succeeded);
        Assert.True(frame.Update().Succeeded);

        // Observer seeks to the modified key 100 (captures _currentKey=100 without calling OnRowUpdated on observer).
        Assert.Equal(IndexRefusal.None, observer.Seek(SeekOperator.Equal, [KeyI4(100)], out bool found100));
        Assert.True(found100);
        Assert.Equal(100, observer.Read(Col(r, "ID")).Value.Integer);

        // Rollback reverts key 100 -> 10: observer must refresh IndexOrder._currentKey to 10 so MoveNext moves to 11 (not EOF!).
        Assert.True(ws.Rollback().Succeeded);
        Assert.Equal(10, observer.Read(Col(r, "ID")).Value.Integer);
        Assert.Equal(MoveOutcome.Moved, observer.MoveNext());
        Assert.Equal(11, observer.Read(Col(r, "ID")).Value.Integer);

        // 2. Indexed AND storage-order cursors standing on an uncommitted inserted row lose current cleanly on Rollback.
        using TableCursor storageObs = TableCursor.Open(dynamicSource, D, r, pages, 1, out _)!;
        Assert.Null(ws.BeginTrans());
        Assert.True(frame.AddNew().Succeeded);
        Assert.True(frame.Assign(Col(r, "ID"), I4(999)).Succeeded);
        Assert.True(frame.Update().Succeeded);

        Assert.Equal(IndexRefusal.None, observer.Seek(SeekOperator.Equal, [KeyI4(999)], out bool found999));
        Assert.True(found999);
        byte[]? bm999 = observer.GetBookmark(out CursorFailure? bmFail);
        Assert.Null(bmFail);
        Assert.Null(storageObs.SetBookmark(bm999!));
        Assert.Equal(999, storageObs.Read(Col(r, "ID")).Value.Integer);

        Assert.True(ws.Rollback().Succeeded);
        Assert.Equal(PositionTag.RolledBackNoCurrent, observer.PositionTag);
        Assert.Null(observer.CurrentRow);
        Assert.Equal(CursorFailure.NoCurrentRecord, observer.Read(Col(r, "ID")).Failure);
        Assert.Equal(PositionTag.RolledBackNoCurrent, storageObs.PositionTag);
        Assert.Null(storageObs.CurrentRow);
        Assert.Equal(CursorFailure.NoCurrentRecord, storageObs.Read(Col(r, "ID")).Failure);
    }

    [Fact]
    public void TransactionCoordinator_holds_TableCursor_weakly_so_undisposed_cursors_can_be_collected()
    {
        using var file = new ReplayFixture(EditFixture);
        using var ws = new TransactionCoordinator(new LockerId(1)) { Publisher = file, Scheduler = new ImmediateScheduler(), Clock = static () => TimeSpan.Zero };
        (TableDefinition r, _) = file.Table("R")!.Value;
        var dynamicSource = new PageSource(file.Cache, ws);

        WeakReference weak = CreateAndAbandonCursor(dynamicSource, r, file.Image.PageCount);
        for (int i = 0; i < 5 && weak.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.False(weak.IsAlive);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static WeakReference CreateAndAbandonCursor(PageSource src, TableDefinition table, ulong pages)
        {
            TableCursor cursor = TableCursor.Open(src, D, table, pages, 1, out _)!;
            return new WeakReference(cursor);
        }
    }

    [Fact]
    public void ExternalCursorLifetime_releases_only_its_own_PendingEdit_resources_preserving_sibling_and_clone_locks()
    {
        var locks = new LocalLockManager();
        var locker = new LockerId(42);
        var db = new ExternalDatabaseLifetime(1, locks);
        ExternalCursorLifetime parent = db.OpenCursor(locker, ExternalCursorKind.Dynaset);
        ExternalCursorLifetime clone = parent.Clone(locker);

        Assert.True(parent.TryEnterPendingEdit([new LockResource(10, LockPurpose.DataPage)]));
        Assert.True(clone.TryEnterPendingEdit([new LockResource(20, LockPurpose.DataPage)]));

        // Exiting pending edit or closing parent must release ONLY page 10, keeping clone's lock on page 20 intact!
        parent.ExitPendingEdit();
        Assert.Null(locks.Holding(10));
        Assert.NotNull(locks.Holding(20));

        parent.Close();
        Assert.NotNull(locks.Holding(20));

        clone.Close();
        Assert.Null(locks.Holding(20));
    }

    [Fact]
    public void ExternalWriteLifecycle_enforces_NoEdit_CancelUpdate_reentrant_Edit_and_transactional_Update_staging_with_rollback()
    {
        byte[] page1 = new byte[PageSize];
        BinaryPrimitives.WriteInt32LittleEndian(page1.AsSpan(0, 4), 10);
        byte[] page2 = new byte[PageSize];
        BinaryPrimitives.WriteInt32LittleEndian(page2.AsSpan(0, 4), 20);

        var lockerA = new LockerId(1);
        var lockerB = new LockerId(2);
        var lifecycle = new ExternalWriteLifecycle(
            new Dictionary<ulong, byte[]> { [1] = page1, [2] = page2 },
            QualifiedExternalWriteProfile());
        lifecycle.OpenDatabase(lockerA, processId: 100);
        lifecycle.OpenDatabase(lockerB, processId: 200);
        ExternalCursorLifetime rsA = lifecycle.OpenRecordset(lockerA, ExternalCursorKind.Dynaset);

        // 1. No-edit CancelUpdate returns MutationError.NoEdit (3020).
        ExternalOperationOutcome noEditCancel = lifecycle.CancelUpdate(rsA);
        Assert.False(noEditCancel.Succeeded);
        Assert.Equal(MutationError.NoEdit, noEditCancel.DaoError);

        // 2. Re-entrant BeginPessimisticEdit on same page and then different page never leaks native grants or locks.
        Assert.True(lifecycle.BeginPessimisticEdit(rsA, dataPage: 1, valueOffset: 0, newValue: 111).Succeeded);
        Assert.Single(lifecycle.ActiveNativeGrants);
        Assert.True(lifecycle.BeginPessimisticEdit(rsA, dataPage: 1, valueOffset: 0, newValue: 112).Succeeded);
        Assert.Single(lifecycle.ActiveNativeGrants);
        Assert.True(lifecycle.BeginPessimisticEdit(rsA, dataPage: 2, valueOffset: 0, newValue: 222).Succeeded);
        Assert.Single(lifecycle.ActiveNativeGrants); // page 1 grant was released before taking page 2
        Assert.True(lifecycle.ExecuteUpdate(lockerB, dataPage: 1, valueOffset: 0, delta: 1).Succeeded); // page 1 is unlocked
        Assert.Equal(3260, lifecycle.ExecuteUpdate(lockerB, dataPage: 2, valueOffset: 0, delta: 1).DaoError); // page 2 is locked
        Assert.True(lifecycle.CancelUpdate(rsA).Succeeded);
        Assert.Empty(lifecycle.ActiveNativeGrants);

        // 3. Update(cursor) inside BeginTransaction stages into TxWrites/TxNativeGrants (0 B to disk) and rolls back cleanly.
        lifecycle.BeginTransaction(lockerA);
        Assert.True(lifecycle.BeginPessimisticEdit(rsA, dataPage: 2, valueOffset: 0, newValue: 999).Succeeded);
        Assert.True(lifecycle.Update(rsA).Succeeded);
        Assert.Equal(0, lifecycle.GetEditMode(rsA));
        Assert.Equal(20, lifecycle.ReadCommittedInt32(2, 0)); // 0 uncommitted bytes leaked to disk
        Assert.Single(lifecycle.ActiveNativeGrants); // native grant transferred to transaction lifetime
        Assert.Equal(3260, lifecycle.ExecuteUpdate(lockerB, dataPage: 2, valueOffset: 0, delta: 1).DaoError);

        Assert.True(lifecycle.RollbackTransaction(lockerA).Succeeded);
        Assert.Equal(20, lifecycle.ReadCommittedInt32(2, 0));
        Assert.Empty(lifecycle.ActiveNativeGrants);
        Assert.True(lifecycle.ExecuteUpdate(lockerB, dataPage: 2, valueOffset: 0, delta: 5).Succeeded);
        Assert.Equal(25, lifecycle.ReadCommittedInt32(2, 0));

        // 4. Transactional Update(cursor) followed by CommitTransaction persists cleanly and releases grants.
        lifecycle.BeginTransaction(lockerA);
        Assert.True(lifecycle.BeginPessimisticEdit(rsA, dataPage: 2, valueOffset: 0, newValue: 777).Succeeded);
        Assert.True(lifecycle.Update(rsA).Succeeded);
        Assert.Equal(25, lifecycle.ReadCommittedInt32(2, 0));
        Assert.True(lifecycle.CommitTransaction(lockerA).Succeeded);
        Assert.Equal(777, lifecycle.ReadCommittedInt32(2, 0));
        Assert.Empty(lifecycle.ActiveNativeGrants);
        Assert.Equal(MutationError.NoTransaction, lifecycle.RollbackTransaction(lockerA).DaoError);

        // 5. Cloned cursor pending-edit native grants are released on CloseDatabase and KillHolderProcess.
        ExternalCursorLifetime cloneA = rsA.Clone(lockerA);
        Assert.True(lifecycle.BeginPessimisticEdit(cloneA, dataPage: 1, valueOffset: 0, newValue: 555).Succeeded);
        Assert.Single(lifecycle.ActiveNativeGrants);
        lifecycle.CloseDatabase(lockerA);
        Assert.Empty(lifecycle.ActiveNativeGrants);
        Assert.True(lifecycle.ExecuteUpdate(lockerB, dataPage: 1, valueOffset: 0, delta: 1).Succeeded);

        lifecycle.OpenDatabase(lockerA, processId: 100);
        ExternalCursorLifetime rsA2 = lifecycle.OpenRecordset(lockerA, ExternalCursorKind.Dynaset);
        ExternalCursorLifetime cloneA2 = rsA2.Clone(lockerA);
        Assert.True(lifecycle.BeginPessimisticEdit(cloneA2, dataPage: 2, valueOffset: 0, newValue: 888).Succeeded);
        Assert.Single(lifecycle.ActiveNativeGrants);
        lifecycle.KillHolderProcess(lockerA);
        Assert.Empty(lifecycle.ActiveNativeGrants);
        Assert.True(lifecycle.ExecuteUpdate(lockerB, dataPage: 2, valueOffset: 0, delta: 1).Succeeded);
    }

    [Fact]
    public void PreparedParticipantProgram_Dispose_releases_unconsumed_native_grants_and_Step8_traverses_workingPages()
    {
        const uint tdefPage = 1;
        const uint rootPage = 2;
        const uint oldLeafPage = 3;
        const uint newLeafPage = 4;
        const uint dataPage = 5;
        const int pageCount = 6;

        byte[] image = new byte[pageCount * PageSize];

        // Initial tree in cache: root (page 2) is an interior page pointing solely to oldLeafPage (page 3).
        byte[] initialRoot = new byte[PageSize];
        IndexPages.InitializeLeaf(initialRoot, tdefPage, D);
        byte[] initInteriorEntry = EncodeInteriorEntry(50, dataPage, 0, oldLeafPage);
        Assert.True(IndexPages.TryMakeInterior(initialRoot, [initInteriorEntry], oldLeafPage, level: 1, D, out string? e1), e1);
        initialRoot.CopyTo(image, (int)rootPage * PageSize);

        byte[] initialOldLeaf = new byte[PageSize];
        IndexPages.InitializeLeaf(initialOldLeaf, tdefPage, D);
        byte[] e10 = EncodeInt32IndexEntry(10, dataPage, 0);
        Assert.True(IndexPages.TryWriteEntries(initialOldLeaf, [e10], prefixLength: 0, D, out string? e2), e2);
        initialOldLeaf.CopyTo(image, (int)oldLeafPage * PageSize);

        byte[] initialNewLeaf = new byte[PageSize];
        IndexPages.InitializeLeaf(initialNewLeaf, tdefPage, D);
        byte[] e80 = EncodeInt32IndexEntry(80, dataPage, 1);
        Assert.True(IndexPages.TryWriteEntries(initialNewLeaf, [e80], prefixLength: 0, D, out string? e3), e3);
        initialNewLeaf.CopyTo(image, (int)newLeafPage * PageSize);

        // Updated root image applied during Step 6 points TailChild (> 50) to newLeafPage (page 4)!
        byte[] updatedRoot = initialRoot.ToArray();
        D.IndexPage.TailChild.Write(updatedRoot, newLeafPage);

        using var file = new MemoryDatabaseFile(image, PageSize);
        var cache = new PageCache(new FilePageSource(file, (uint)PageSize, pageCount, (ulong)image.Length), file.Incarnation, PageSize, 8);
        var locker = new LockerId(7);
        using PrivateOverlay overlay = cache.CreateOverlay(locker);
        var locks = new LocalLockManager();
        var gate = new ExternalPublicationGate();
        var budget = new LockBudgetPolicy();
        var adapter = new PortableNativeRangeAdapter();
        var receipts = new AcceptedSemanticReceipts();
        var physIndex = new PhysicalIndex(0, [new IndexColumn(0, Ascending: true, Flags: 0)], new RowLocator(0, 0), rootPage, 0, 2);

        byte[] newEntry90 = EncodeInt32IndexEntry(90, dataPage, 2);
        PrepareProgramResult res = SharedWriteCoordinator.PreparePublicationProgram(new SharedWritePreparationRequest
        {
            AttemptSerial = 1,
            LockerId = locker,
            OwnerIncarnation = 1,
            Cache = cache,
            Overlay = overlay,
            Format = D,
            Mode = SharedWriteMode.External,
            Profile = QualifiedExternalWriteProfile(),
            NativeAdapter = adapter,
            LocalLocks = locks,
            PublicationGate = gate,
            LockBudget = budget,
            Receipts = receipts,
            PreflightNativeTargets =
            [
                new ExternalResourceTarget(ExternalReferenceKind.DataRootPage, dataPage, null, tdefPage, NativeIntentRole.PagePublication),
            ],
            AcceptedDeltas =
            [
                new AcceptedMutationDelta
                {
                    RowRoot = new RowId(dataPage, 2),
                    DataPage = rootPage,
                    BasePageBytes = initialRoot,
                    PageDeltas = [new BytePatch(D.IndexPage.TailChild.Offset, updatedRoot.AsSpan(D.IndexPage.TailChild.Offset, 4).ToArray())],
                    IndexDeltas =
                    [
                        new IndexClosureDelta
                        {
                            PhysicalIndex = physIndex,
                            TableDefPage = tdefPage,
                            TargetLeafPage = 0,
                            TraverseFromRoot = true,
                            IsUnique = true,
                            NewEntry = newEntry90,
                            NewKeyBytes = newEntry90[..5],
                        },
                    ],
                },
            ],
        });

        Assert.Equal(PrepareProgramStatus.Prepared, res.Status);
        PreparedParticipantProgram prepared = res.Prepared!;

        // Step 8 must have traversed workingPages' updated root (page 2 -> tail newLeafPage 4) and inserted key 90 into page 4!
        Assert.True(prepared.RebasedPageImages.ContainsKey(newLeafPage));
        IndexPage decodedNewLeaf = IndexPages.Decode(prepared.RebasedPageImages[newLeafPage], D, out _)!;
        Assert.Equal(2, decodedNewLeaf.Count); // e80 + e90
        Assert.False(prepared.RebasedPageImages.ContainsKey(oldLeafPage));

        // Disposing an unconsumed PreparedParticipantProgram releases its NativeGrants automatically.
        Assert.Single(adapter.ActiveGrants);
        prepared.Dispose();
        Assert.Empty(adapter.ActiveGrants);
        Assert.False(gate.IsHeld);
    }
}
