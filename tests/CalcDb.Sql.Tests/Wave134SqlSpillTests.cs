using System.Globalization;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Sql.Spill;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using CalcDb.Expressions;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 134 SQL spill regression tests:
/// <list type="bullet">
///   <item><c>BUG-REV-011</c> (<c>II-03 §5.2</c>, <c>W-06/relational-spill</c>): <see cref="PositionedFileSqlTempStore"/>
///     and <see cref="StreamSqlTempStore"/> retain deferred-delete tracking until deletion succeeds, invoking handle close
///     once and genuinely retrying deletion on subsequent <see cref="ISqlTempStore.TryCloseAndDelete"/> /
///     <see cref="ISqlTempStore.CancelAndSettle"/> / <see cref="IDisposable.Dispose"/> calls.</item>
///   <item><c>BUG-REV-049</c> (<c>I-11</c>, <c>II-11 §§20–21</c>, <c>T-SQL-31</c>, <c>T-SQL-60</c>):
///     <see cref="SpillableHashTable"/> / <see cref="SpillableHashDistinct"/> falls back to bounded in-memory
///     <see cref="ExternalMergeSort"/> on unhashable keys when <c>Budget != null</c> and <c>TempStore == null</c>,
///     succeeding while within budget and failing cleanly with a resource failure when budget is exceeded.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave134SqlSpillTests
{
    private static DatabaseCollation GeneralCollation =>
        DatabaseCollation.For(new TextSortOrder(1033, 0, 1))!;

    private sealed class NonGeneralTestCollation : TextCollation
    {
        public override string Identity => "1031/1";

        public override int Compare(ReadOnlySpan<char> left, ReadOnlySpan<char> right) =>
            CultureInfo.GetCultureInfo("de-DE").CompareInfo.Compare(left, right, CompareOptions.IgnoreCase);
    }

    private sealed class CountingPositionedFile(ulong incarnation, string name) : IPositionedFile
    {
        public int DisposeCount { get; private set; }

        public ulong Incarnation => incarnation;

        public FileIdentity Identity { get; } = new("counting-test", name, "test");

        public TransferReceipt ReadAt(ulong offset, Memory<byte> buffer, CancellationToken cancellation = default) => new()
        {
            FileIncarnation = Incarnation,
            RequestId = 1,
            RequestGeneration = 1,
            Attempted = new ByteRange(offset, checked(offset + (ulong)buffer.Length)),
            Status = TransferStatus.EndOfFile,
            ProvenPrefixBytes = 0,
        };

        public TransferReceipt WriteAt(ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default) => new()
        {
            FileIncarnation = Incarnation,
            RequestId = 1,
            RequestGeneration = 1,
            Attempted = new ByteRange(offset, checked(offset + (ulong)buffer.Length)),
            Status = TransferStatus.Complete,
            BackendReportedCount = (ulong)buffer.Length,
            ProvenPrefixBytes = (ulong)buffer.Length,
        };

        public FileOperationResult Flush() => FileOperationResult.Ok("flush");

        public ulong GetExtent() => 0;

        public FileOperationResult SetExtent(ulong extent) => FileOperationResult.Ok("set-extent");

        public void Dispose() => DisposeCount++;
    }

    [Fact]
    public void BUG_REV_011_StreamSqlTempStore_deferred_delete_retries_until_unblocked_and_leaves_no_file()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"calcdb-rev011-stream-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string? createdPath = null;
        try
        {
            using var store = new StreamSqlTempStore(tempDir);
            TempFileOwner owner = store.RegisterFile("sort-run");
            Assert.True(store.TryCreateFile(owner, out SqlFailure? createFail));
            Assert.Null(createFail);
            Assert.Equal(TempFileState.Open, owner.State);

            byte[] payload = [1, 2, 3, 4];
            Assert.True(TempStoreIo.TryWriteExact(store, owner, 0, payload, CancellationToken.None, out SqlFailure? writeFail));
            Assert.Null(writeFail);

            string[] files = Directory.GetFiles(tempDir, "calcdb-spill-*.tmp");
            createdPath = Assert.Single(files);

            // On Windows, marking the file ReadOnly causes File.Delete to fail with UnauthorizedAccessException.
            File.SetAttributes(createdPath, FileAttributes.ReadOnly);

            // 1. First delete attempt closes the handle, fails File.Delete, stays DeferredCleanup, returns false.
            Assert.False(store.TryCloseAndDelete(owner, out SqlFailure? fail1));
            Assert.NotNull(fail1);
            Assert.Equal("TempWork.DeleteDeferred", fail1!.FailureCode);
            Assert.Equal(TempFileState.DeferredCleanup, owner.State);
            Assert.True(File.Exists(createdPath));

            // 2. Second retry while still blocked must genuinely re-attempt File.Delete and STILL return false.
            Assert.False(store.TryCloseAndDelete(owner, out SqlFailure? fail2));
            Assert.NotNull(fail2);
            Assert.Equal("TempWork.DeleteDeferred", fail2!.FailureCode);
            Assert.Equal(TempFileState.DeferredCleanup, owner.State);
            Assert.True(File.Exists(createdPath));

            // 3. CancelAndSettle while still blocked reports unresolved file and CleanTeardown == false.
            TempSettlementReport blockedReport = store.CancelAndSettle();
            Assert.False(blockedReport.CleanTeardown);
            Assert.Equal(1, blockedReport.UnresolvedFiles);
            Assert.Contains(blockedReport.SecondaryFailures, f => f.FailureCode == "TempWork.DeleteDeferred");
            Assert.Equal(TempFileState.DeferredCleanup, owner.State);
            Assert.True(File.Exists(createdPath));

            // 4. Unblock deletion; retry now deletes the file, transitions to Deleted, and returns true.
            File.SetAttributes(createdPath, FileAttributes.Normal);
            Assert.True(store.TryCloseAndDelete(owner, out SqlFailure? fail3));
            Assert.Null(fail3);
            Assert.Equal(TempFileState.Deleted, owner.State);
            Assert.False(File.Exists(createdPath));
            Assert.Empty(Directory.GetFiles(tempDir));

            // 5. Subsequent CancelAndSettle reports CleanTeardown == true.
            TempSettlementReport cleanReport = store.CancelAndSettle();
            Assert.True(cleanReport.CleanTeardown);
            Assert.Equal(0, cleanReport.UnresolvedFiles);
        }
        finally
        {
            if (createdPath is not null && File.Exists(createdPath))
            {
                File.SetAttributes(createdPath, FileAttributes.Normal);
                File.Delete(createdPath);
            }
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void BUG_REV_011_PositionedFileSqlTempStore_closes_handle_once_and_retries_delete_on_dispose()
    {
        CountingPositionedFile? createdFile = null;
        int deleteAttempts = 0;
        bool blockDelete = true;

        var store = new PositionedFileSqlTempStore(
            fileFactory: (inc, role) =>
            {
                createdFile = new CountingPositionedFile(inc, role);
                return createdFile;
            },
            deleteCallback: _ =>
            {
                deleteAttempts++;
                if (blockDelete)
                {
                    throw new IOException("simulated sharing violation");
                }
            });

        TempFileOwner owner = store.RegisterFile("hash-spill");
        Assert.True(store.TryCreateFile(owner, out SqlFailure? createFail));
        Assert.Null(createFail);
        Assert.NotNull(createdFile);

        // Attempt 1: handle is disposed once, delete callback throws -> DeferredCleanup.
        Assert.False(store.TryCloseAndDelete(owner, out SqlFailure? fail1));
        Assert.Equal("TempWork.DeleteDeferred", fail1?.FailureCode);
        Assert.Equal(TempFileState.DeferredCleanup, owner.State);
        Assert.Equal(1, createdFile!.DisposeCount);
        Assert.Equal(1, deleteAttempts);

        // Attempt 2 while still blocked: handle is NOT disposed again, delete callback IS retried.
        Assert.False(store.TryCloseAndDelete(owner, out SqlFailure? fail2));
        Assert.Equal("TempWork.DeleteDeferred", fail2?.FailureCode);
        Assert.Equal(TempFileState.DeferredCleanup, owner.State);
        Assert.Equal(1, createdFile.DisposeCount);
        Assert.Equal(2, deleteAttempts);

        // Unblock and settle via Dispose(): delete callback succeeds, state reaches Deleted, handle still disposed once.
        blockDelete = false;
        store.Dispose();
        Assert.Equal(TempFileState.Deleted, owner.State);
        Assert.Equal(1, createdFile.DisposeCount);
        Assert.Equal(3, deleteAttempts);
    }

    [Fact]
    public void BUG_REV_011_MemorySqlTempStore_deferred_delete_retries_cleanly_after_FailDelete_clears()
    {
        using var store = new MemorySqlTempStore { FailDelete = true };
        TempFileOwner owner = store.RegisterFile("mem-spill");
        Assert.True(store.TryCreateFile(owner, out SqlFailure? createFail));
        Assert.Null(createFail);
        Assert.True(TempStoreIo.TryWriteExact(store, owner, 0, new byte[] { 9, 8, 7 }, CancellationToken.None, out _));

        // 1. First delete fails -> DeferredCleanup, backing still present.
        Assert.False(store.TryCloseAndDelete(owner, out SqlFailure? fail1));
        Assert.Equal("TempWork.DeleteDeferred", fail1?.FailureCode);
        Assert.Equal(TempFileState.DeferredCleanup, owner.State);
        Assert.Equal(0, store.DeletedCount);
        Assert.NotNull(store.SnapshotBytes(owner.Incarnation));

        // 2. Retry while FailDelete is still true -> still returns false.
        Assert.False(store.TryCloseAndDelete(owner, out SqlFailure? fail2));
        Assert.Equal("TempWork.DeleteDeferred", fail2?.FailureCode);
        Assert.Equal(TempFileState.DeferredCleanup, owner.State);
        Assert.Equal(0, store.DeletedCount);

        // 3. Clear FailDelete -> CancelAndSettle deletes backing cleanly.
        store.FailDelete = false;
        TempSettlementReport report = store.CancelAndSettle();
        Assert.True(report.CleanTeardown);
        Assert.Equal(0, report.UnresolvedFiles);
        Assert.Equal(TempFileState.Deleted, owner.State);
        Assert.Equal(1, store.DeletedCount);
        Assert.Null(store.SnapshotBytes(owner.Incarnation));
    }

    [Fact]
    public void BUG_REV_049_SpillableHashDistinct_unhashable_non_General_text_succeeds_under_budget_without_tempStore()
    {
        // Non-General collation causes RelationalHash.TryHashTuple to return false for VT_BSTR keys.
        var nonGeneral = new NonGeneralTestCollation();
        var comparer = new SqlKeyComparer(nonGeneral);
        var budget = new SqlExecutionBudget(ordinaryLimitBytes: 64 * 1024, cleanupReserveBytes: 4096);
        using var distinct = new SpillableHashDistinct(comparer, keyCount: 1, payloadCount: 1, budget, tempStore: null);

        // Insert a hashable key first (Null) so prior resident hash entries also transfer into the in-memory sorter,
        // followed by unhashable non-General text keys including case-insensitive duplicates.
        var inputs = new (string? Key, int Payload)[]
        {
            (null, 10),
            ("Beta", 20),
            ("alpha", 30),
            ("ALPHA", 40), // duplicate under de-DE ignore-case; first-inserted winner (payload 30) must win
            ("Gamma", 50),
            (null, 60),    // duplicate Null; first-inserted winner (payload 10) must win
        };

        for (int i = 0; i < inputs.Length; i++)
        {
            using OwnedVariant? keyOwned = inputs[i].Key is { } s ? OwnedVariant.FromText(s) : null;
            NativeVariant keyCell = keyOwned is not null ? *keyOwned.Pointer : new NativeVariant { Vt = (ushort)VarType.Null };
            using OwnedVariant pay = OwnedVariant.FromInt32(inputs[i].Payload);
            Assert.True(
                distinct.TryInsert([keyCell], [*pay.Pointer], orderToken: i, provenanceHandle: (uint)i, out _, out SqlFailure? insFail),
                insFail?.Message);
            Assert.Null(insFail);
        }

        Assert.True(distinct.SpilledToContinuation);
        Assert.True(distinct.TryDrainAscending(out HashDrainCursor? cursor, out SqlFailure? drainFail), drainFail?.Message);
        Assert.Null(drainFail);

        var results = new List<(string? Key, int Payload, long OrderToken)>();
        using (cursor!)
        {
            while (cursor.TryNext(out SortSpillRecord rec, out SqlFailure? nextFail))
            {
                Assert.Null(nextFail);
                using (rec)
                {
                    string? k = (VarType)rec.KeyCells[0].Vt == VarType.Null ? null : new string(Bstrs.Chars(rec.KeyCells[0].Pointer));
                    results.Add((k, (int)rec.PayloadCells[0].Int64, rec.OrderToken));
                }
            }
        }

        Assert.Equal(4, results.Count);
        Assert.Equal((null, 10, 0L), results[0]);
        Assert.Equal(("alpha", 30, 2L), results[1]);
        Assert.Equal(("Beta", 20, 1L), results[2]);
        Assert.Equal(("Gamma", 50, 4L), results[3]);
    }

    [Fact]
    public void BUG_REV_049_SpillableHashTable_null_pointer_byte_array_and_bag_mode_succeed_without_tempStore()
    {
        // 1. Null-pointer VT_ARRAY|VT_UI1 causes RelationalHash.TryHashTuple to return false even under General collation.
        //    Transitioning to in-memory ExternalMergeSort with TempStore == null admits the row cleanly without Resource.HashBudgetExceeded.
        var generalComparer = new SqlKeyComparer(GeneralCollation);
        var budget = new SqlExecutionBudget(ordinaryLimitBytes: 64 * 1024, cleanupReserveBytes: 4096);

        NativeVariant nullArrayKey = new() { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = 0 };
        Assert.False(RelationalHash.TryHashTuple([nullArrayKey], GeneralCollation, seed: 1, out _));

        using (var table = new SpillableHashDistinct(generalComparer, keyCount: 1, payloadCount: 1, budget, tempStore: null))
        {
            using OwnedVariant p1 = OwnedVariant.FromInt32(101);
            Assert.True(table.TryInsert([nullArrayKey], [*p1.Pointer], orderToken: 1, provenanceHandle: 1, out bool ins1, out SqlFailure? f1), f1?.Message);
            Assert.True(ins1);
            Assert.True(table.SpilledToContinuation);

            Assert.True(table.TryDrainAscending(out HashDrainCursor? cursor, out SqlFailure? drainFail), drainFail?.Message);
            using (cursor!)
            {
                Assert.True(cursor.TryNext(out SortSpillRecord rec, out SqlFailure? nextFail), nextFail?.Message);
                using (rec)
                {
                    Assert.Equal((ushort)(VarType.Array | VarType.UI1), rec.KeyCells[0].Vt);
                    Assert.Equal((nint)0, rec.KeyCells[0].Pointer);
                    Assert.Equal(101, (int)rec.PayloadCells[0].Int64);
                }
                Assert.False(cursor.TryNext(out _, out SqlFailure? endFail));
                Assert.Null(endFail);
            }
        }

        // 2. Bag mode (allowDuplicates: true) with unhashable non-General text keys preserves all duplicates in (SQL key, OrderToken) order.
        var nonGeneralComparer = new SqlKeyComparer(new NonGeneralTestCollation());
        using (var bag = new SpillableHashTable(nonGeneralComparer, keyCount: 1, payloadCount: 1, budget, tempStore: null, allowDuplicates: true))
        {
            var rows = new (string Key, int Payload, long Token)[]
            {
                ("beta", 1, 10),
                ("ALPHA", 2, 20),
                ("alpha", 3, 5),
                ("Alpha", 4, 15),
            };
            for (int i = 0; i < rows.Length; i++)
            {
                using OwnedVariant k = OwnedVariant.FromText(rows[i].Key);
                using OwnedVariant p = OwnedVariant.FromInt32(rows[i].Payload);
                Assert.True(bag.TryInsert([*k.Pointer], [*p.Pointer], orderToken: rows[i].Token, provenanceHandle: (uint)i, out bool ins, out SqlFailure? fail), fail?.Message);
                Assert.True(ins);
            }
            Assert.True(bag.SpilledToContinuation);

            Assert.True(bag.TryDrainAscending(out HashDrainCursor? cursor, out SqlFailure? drainFail), drainFail?.Message);
            using (cursor!)
            {
                var drained = new List<(int Payload, long Token)>();
                while (cursor.TryNext(out SortSpillRecord rec, out SqlFailure? nextFail))
                {
                    Assert.Null(nextFail);
                    using (rec)
                    {
                        drained.Add(((int)rec.PayloadCells[0].Int64, rec.OrderToken));
                    }
                }
                Assert.Equal([(3, 5L), (4, 15L), (2, 20L), (1, 10L)], drained);
            }
        }
    }

    [Fact]
    public void BUG_REV_049_SpillableHashDistinct_unhashable_keys_still_fail_cleanly_when_budget_exceeded_without_tempStore()
    {
        var nonGeneral = new NonGeneralTestCollation();
        var comparer = new SqlKeyComparer(nonGeneral);
        // Tight ordinary budget (2048B) without a tempStore: enough for initial transition, too small for many large strings.
        var tightBudget = new SqlExecutionBudget(ordinaryLimitBytes: 2048, cleanupReserveBytes: 512);
        using var distinct = new SpillableHashDistinct(comparer, keyCount: 1, payloadCount: 0, tightBudget, tempStore: null);

        SqlFailure? failure = null;
        bool exceeded = false;
        for (int i = 0; i < 64; i++)
        {
            using OwnedVariant key = OwnedVariant.FromText($"row-{i:D4}-" + new string('X', 120));
            if (!distinct.TryInsert([*key.Pointer], [], orderToken: i, provenanceHandle: (uint)i, out _, out failure))
            {
                exceeded = true;
                break;
            }
        }

        Assert.True(exceeded);
        Assert.NotNull(failure);
        Assert.Equal(SqlFailureKind.ResourceLimit, failure!.Kind);
        Assert.Equal("Resource.SortBudgetExceeded", failure.FailureCode);
    }

    [Fact]
    public void BUG_REV_049_SpillableHashDistinct_hashable_keys_still_fail_HashBudgetExceeded_without_tempStore()
    {
        // Regression guard: hashable keys exhausting hash budget without a TempStore still report Resource.HashBudgetExceeded.
        var comparer = new SqlKeyComparer(GeneralCollation);
        var tightBudget = new SqlExecutionBudget(ordinaryLimitBytes: 1536, cleanupReserveBytes: 512);
        using var distinct = new SpillableHashDistinct(comparer, keyCount: 1, payloadCount: 0, tightBudget, tempStore: null);

        SqlFailure? failure = null;
        bool exceeded = false;
        for (int i = 0; i < 64; i++)
        {
            using OwnedVariant key = OwnedVariant.FromInt32(i);
            if (!distinct.TryInsert([*key.Pointer], [], orderToken: i, provenanceHandle: (uint)i, out _, out failure))
            {
                exceeded = true;
                break;
            }
        }

        Assert.True(exceeded);
        Assert.NotNull(failure);
        Assert.Equal(SqlFailureKind.ResourceLimit, failure!.Kind);
        Assert.Equal("Resource.HashBudgetExceeded", failure.FailureCode);
    }
}
