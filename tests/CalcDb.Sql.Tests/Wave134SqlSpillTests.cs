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

    private sealed class CountingPositionedFile(ulong incarnation, string name, Func<int, bool>? failDisposeOnCall = null) : IPositionedFile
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

        public void Dispose()
        {
            int call = ++DisposeCount;
            if (failDisposeOnCall is not null && failDisposeOnCall(call))
            {
                throw new IOException($"simulated close failure on call {call}");
            }
        }
    }

    [Fact]
    public void BUG_REV_011_StreamSqlTempStore_deferred_delete_retries_until_unblocked_and_leaves_no_file()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"calcdb-rev011-stream-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string? createdPath = null;
        try
        {
            using var store = HostSpillTestHelpers.CreateDirectoryTempStore(tempDir);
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
            // On POSIX, unlink(2) is governed by parent directory write permission (skip when running as root,
            // where DAC_OVERRIDE ignores directory mode bits).
            bool blockedByDirMode = false;
            if (OperatingSystem.IsWindows())
            {
                File.SetAttributes(createdPath, FileAttributes.ReadOnly);
            }
            else
            {
                if (string.Equals(Environment.UserName, "root", StringComparison.Ordinal))
                {
                    return;
                }
                File.SetUnixFileMode(tempDir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                blockedByDirMode = true;
            }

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
            if (OperatingSystem.IsWindows())
            {
                File.SetAttributes(createdPath, FileAttributes.Normal);
            }
            else if (blockedByDirMode)
            {
                File.SetUnixFileMode(tempDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                blockedByDirMode = false;
            }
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
            if (!OperatingSystem.IsWindows() && Directory.Exists(tempDir))
            {
                File.SetUnixFileMode(tempDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            if (createdPath is not null && File.Exists(createdPath))
            {
                if (OperatingSystem.IsWindows())
                {
                    File.SetAttributes(createdPath, FileAttributes.Normal);
                }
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

    [Fact]
    public void BUG_REV_011_PositionedFileSqlTempStore_retries_after_close_failure_and_handles_create_cancel_race_deferred_delete()
    {
        // 1. Close failure on attempt 1 -> TempWork.CloseFailed + DeferredCleanup; retry succeeds -> Dispose called twice, Delete called once.
        CountingPositionedFile? closeFailFile = null;
        int closeFailDeletes = 0;
        using (var store = new PositionedFileSqlTempStore(
            fileFactory: (inc, role) =>
            {
                closeFailFile = new CountingPositionedFile(inc, role, failDisposeOnCall: call => call == 1);
                return closeFailFile;
            },
            deleteCallback: _ => closeFailDeletes++))
        {
            TempFileOwner owner = store.RegisterFile("close-fail");
            Assert.True(store.TryCreateFile(owner, out SqlFailure? cf));
            Assert.Null(cf);

            Assert.False(store.TryCloseAndDelete(owner, out SqlFailure? fail1));
            Assert.Equal("TempWork.CloseFailed", fail1?.FailureCode);
            Assert.Equal(TempFileState.DeferredCleanup, owner.State);
            Assert.Equal(1, closeFailFile!.DisposeCount);
            Assert.Equal(0, closeFailDeletes);

            Assert.True(store.TryCloseAndDelete(owner, out SqlFailure? fail2));
            Assert.Null(fail2);
            Assert.Equal(TempFileState.Deleted, owner.State);
            Assert.Equal(2, closeFailFile.DisposeCount);
            Assert.Equal(1, closeFailDeletes);
        }

        // 2. TryCreateFile cancel-race: CancelAndSettle runs during file creation while delete initially fails,
        //    leaves owner in DeferredCleanup without holding _lock during callback, then retry deletes cleanly.
        CountingPositionedFile? racedFile = null;
        int raceDeletes = 0;
        bool blockRaceDelete = true;
        PositionedFileSqlTempStore? raceStore = null;
        raceStore = new PositionedFileSqlTempStore(
            fileFactory: (inc, role) =>
            {
                racedFile = new CountingPositionedFile(inc, role);
                // Cancel during creation (exercises TryCreateFile cancel-race cleanup path).
                _ = raceStore!.CancelAndSettle();
                return racedFile;
            },
            deleteCallback: inc =>
            {
                // Touch store.RegisteredFiles from inside deleteCallback to verify _lock is NOT held during callbacks.
                Assert.NotEmpty(raceStore!.RegisteredFiles);
                raceDeletes++;
                if (blockRaceDelete)
                {
                    throw new IOException($"blocked during cancel-race for {inc}");
                }
            });

        using (raceStore)
        {
            TempFileOwner owner = raceStore.RegisterFile("cancel-race");
            Assert.False(raceStore.TryCreateFile(owner, out SqlFailure? createCancel));
            Assert.Equal(SqlFailureKind.Canceled, createCancel?.Kind);
            Assert.Equal(TempFileState.DeferredCleanup, owner.State);
            Assert.Equal(1, racedFile!.DisposeCount);
            Assert.Equal(1, raceDeletes);

            blockRaceDelete = false;
            Assert.True(raceStore.TryCloseAndDelete(owner, out SqlFailure? retryFail));
            Assert.Null(retryFail);
            Assert.Equal(TempFileState.Deleted, owner.State);
            Assert.Equal(1, racedFile.DisposeCount);
            Assert.Equal(2, raceDeletes);
        }
    }

    [Fact]
    public void BUG_REV_049_constructor_directory_budget_below_initial_cap_allows_unhashable_fallback_and_refuses_hashable_keys()
    {
        // Ordinary budget 1024B is below initial 16*(4+72)=1216B hash directory reservation, so constructor starts with
        // _spilledToContinuation = true and _spillSorter = null. Unhashable keys must still succeed via bounded in-memory
        // ExternalMergeSort while hashable keys still fail Resource.HashBudgetExceeded, releasing all budget on Dispose.
        var nonGeneral = new NonGeneralTestCollation();
        var nonGeneralComparer = new SqlKeyComparer(nonGeneral);
        var unhashableBudget = new SqlExecutionBudget(ordinaryLimitBytes: 1024, cleanupReserveBytes: 512);
        using (var distinct = new SpillableHashDistinct(nonGeneralComparer, keyCount: 1, payloadCount: 0, unhashableBudget, tempStore: null))
        {
            Assert.True(distinct.SpilledToContinuation);
            using OwnedVariant k1 = OwnedVariant.FromText("b");
            using OwnedVariant k2 = OwnedVariant.FromText("a");
            using OwnedVariant k3 = OwnedVariant.FromText("A");
            Assert.True(distinct.TryInsert([*k1.Pointer], [], 0, 0, out _, out SqlFailure? f1), f1?.Message);
            Assert.True(distinct.TryInsert([*k2.Pointer], [], 1, 1, out _, out SqlFailure? f2), f2?.Message);
            Assert.True(distinct.TryInsert([*k3.Pointer], [], 2, 2, out _, out SqlFailure? f3), f3?.Message);
            Assert.True(distinct.TryDrainAscending(out HashDrainCursor? cursor, out SqlFailure? df), df?.Message);
            var drained = new List<string>();
            using (cursor!)
            {
                while (cursor.TryNext(out SortSpillRecord rec, out SqlFailure? nf))
                {
                    Assert.Null(nf);
                    using (rec)
                    {
                        drained.Add(new string(Bstrs.Chars(rec.KeyCells[0].Pointer)));
                    }
                }
            }
            Assert.Equal(["a", "b"], drained);
        }
        Assert.Equal(0, unhashableBudget.OrdinaryUsedBytes);

        var generalComparer = new SqlKeyComparer(GeneralCollation);
        var hashableBudget = new SqlExecutionBudget(ordinaryLimitBytes: 1024, cleanupReserveBytes: 512);
        using (var distinct = new SpillableHashDistinct(generalComparer, keyCount: 1, payloadCount: 0, hashableBudget, tempStore: null))
        {
            Assert.True(distinct.SpilledToContinuation);
            using OwnedVariant k1 = OwnedVariant.FromInt32(42);
            Assert.False(distinct.TryInsert([*k1.Pointer], [], 0, 0, out _, out SqlFailure? fail));
            Assert.Equal(SqlFailureKind.ResourceLimit, fail?.Kind);
            Assert.Equal("Resource.HashBudgetExceeded", fail?.FailureCode);
        }
        Assert.Equal(0, hashableBudget.OrdinaryUsedBytes);
    }
}
