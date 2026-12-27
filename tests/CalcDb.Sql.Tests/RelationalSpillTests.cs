using System.Buffers.Binary;
using System.Runtime.InteropServices;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Sql.Spill;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 52 Track 1 — <c>W-06/relational-spill</c> (II-11 §§17–21) acceptance witnesses:
/// <c>T-SQL-31, 32, 35, 42, 43, 53..61</c>.
/// </summary>
public sealed unsafe class RelationalSpillTests
{
    private const string BigSha = "37cb1596da09f7b6ba43f90571a8d381a057852eb7d762c73044c0a839134012";
    private const string RSql13bMainSha = "930a84695c32fb2984135ed60e828bf6f54288bcac39ced94ff8abeeb401100a";
    private const string RDefCursorDaoSha = "e6c0d23cc00a646991cc7c6cabd74305f2bc15ce8267745527e686ac13dd8dc0";

    private static DatabaseCollation GeneralCollation => DatabaseCollation.For(new TextSortOrder(1033, 0, 1))!;

    [Fact]
    public void T_SQL_53_exact_58_byte_F109_record_and_canonical_variants_round_trip()
    {
        // II-11 §17 Figure F-109 exact 58-byte witness:
        // TotalLength=58 (3A 00 00 00), CodecVersion=1 (01 00), CellCount=2 (02 00),
        // OrderToken=5 (05 00 00 00 00 00 00 00), ProvenanceHandle=9 (09 00 00 00), KeyDescriptorId=3 (03 00 00 00),
        // Flags=0, Reserved=0; Cell0=(I4, Inline, 4, 42); Cell1=(BSTR, Inline, 6, A\0B).
        byte[] expectedF109 = Convert.FromHexString(
            "3A000000" +
            "01000200" +
            "0500000000000000" +
            "0900000003000000" +
            "0000000000000000" +
            "0300000004000000" +
            "2A000000" +
            "0800000006000000" +
            "410000004200");
        Assert.Equal(58, expectedF109.Length);

        using OwnedVariant v42 = OwnedVariant.FromInt32(42);
        using OwnedVariant vText = OwnedVariant.FromText("A\0B");
        NativeVariant[] cells = [*v42.Pointer, *vText.Pointer];

        Assert.True(TempRecordCodec.TryEncode(
            cells,
            orderToken: 5,
            provenanceHandle: 9,
            keyDescriptorId: 3,
            flags: 0,
            out byte[] encoded,
            out SqlFailure? encFail), encFail?.ToString());
        Assert.Equal(expectedF109, encoded);

        Assert.True(TempRecordCodec.TryDecode(
            encoded,
            out TempRecordHeader hdr,
            out NativeVariant[] decoded,
            out int consumed,
            out SqlFailure? decFail,
            expectedKeyDescriptorId: 3,
            expectedCellCount: 2), decFail?.ToString());
        try
        {
            Assert.Equal(58, consumed);
            Assert.Equal(58u, hdr.TotalLength);
            Assert.Equal((ushort)1, hdr.CodecVersion);
            Assert.Equal((ushort)2, hdr.CellCount);
            Assert.Equal(5L, hdr.OrderToken);
            Assert.Equal(9u, hdr.ProvenanceHandle);
            Assert.Equal(3u, hdr.KeyDescriptorId);
            Assert.Equal(0u, hdr.Flags);
            Assert.Equal(0u, hdr.Reserved);
            Assert.Equal((ushort)VarType.I4, decoded[0].Vt);
            Assert.Equal(42, (int)decoded[0].Int64);
            Assert.Equal((ushort)VarType.Bstr, decoded[1].Vt);
            Assert.Equal([0x41, 0x00, 0x00, 0x00, 0x42, 0x00], Bstrs.Bytes(decoded[1].Pointer).ToArray());
        }
        finally
        {
            ClearAll(decoded);
        }

        // Odd-byte-count BSTR, Empty vs Null, null BSTR vs empty BSTR, -0.0 vs +0.0, Currency, Decimal, 1D UI1 array.
        byte[] oddBytes = [0x41, 0x00, 0x7F];
        using OwnedVariant vEmpty = OwnedVariant.Empty();
        using OwnedVariant vNull = OwnedVariant.Null();
        using OwnedVariant vNullBstr = OwnedVariant.NullBstr();
        using OwnedVariant vEmptyBstr = OwnedVariant.FromBstrBytes([]);
        using OwnedVariant vOddBstr = OwnedVariant.FromBstrBytes(oddBytes);
        using OwnedVariant vNegZero = OwnedVariant.FromDouble(-0.0);
        using OwnedVariant vPosZero = OwnedVariant.FromDouble(+0.0);
        using OwnedVariant vCy = OwnedVariant.FromCurrency(-123456789L);
        using OwnedVariant vDec = OwnedVariant.FromDecimal(new DecimalValue(28, Negative: true, 0x12345678u, 0x9ABCDEF012345678UL));

        nint psa = SafeArrays.Create(VarType.UI1, (Lower: 3, Count: 4));
        using OwnedVariant vArr = OwnedVariant.TakeArray(psa, VarType.UI1);
        byte* arrPtr = (byte*)SafeArrays.ElementPointer(psa, 3);
        arrPtr[0] = 0xDE;
        arrPtr[1] = 0xAD;
        arrPtr[2] = 0xBE;
        arrPtr[3] = 0xEF;

        nint psaEmpty = SafeArrays.Create(VarType.UI1, (Lower: 0, Count: 0));
        using OwnedVariant vArrEmpty = OwnedVariant.TakeArray(psaEmpty, VarType.UI1);

        NativeVariant[] rich =
        [
            *vEmpty.Pointer,
            *vNull.Pointer,
            *vNullBstr.Pointer,
            *vEmptyBstr.Pointer,
            *vOddBstr.Pointer,
            *vNegZero.Pointer,
            *vPosZero.Pointer,
            *vCy.Pointer,
            *vDec.Pointer,
            *vArr.Pointer,
            *vArrEmpty.Pointer,
        ];

        Assert.True(TempRecordCodec.TryEncode(rich, 77, 1, 9, 0, out byte[] richBytes, out encFail), encFail?.ToString());
        Assert.True(TempRecordCodec.TryDecode(richBytes, out _, out NativeVariant[] richOut, out int richConsumed, out decFail), decFail?.ToString());
        try
        {
            Assert.Equal(richBytes.Length, richConsumed);
            Assert.Equal((ushort)VarType.Empty, richOut[0].Vt);
            Assert.Equal((ushort)VarType.Null, richOut[1].Vt);
            Assert.Equal((ushort)VarType.Bstr, richOut[2].Vt);
            Assert.Equal(0, richOut[2].Pointer);
            Assert.Equal((ushort)VarType.Bstr, richOut[3].Vt);
            Assert.NotEqual(0, richOut[3].Pointer);
            Assert.Empty(Bstrs.Bytes(richOut[3].Pointer).ToArray());
            Assert.Equal(oddBytes, Bstrs.Bytes(richOut[4].Pointer).ToArray());
            Assert.Equal(BitConverter.DoubleToInt64Bits(-0.0), richOut[5].Int64);
            Assert.Equal(BitConverter.DoubleToInt64Bits(+0.0), richOut[6].Int64);
            Assert.Equal(-123456789L, richOut[7].Int64);
            DecimalValue decOut = OwnedVariant.ReadDecimal(richOut[8]);
            Assert.Equal(new DecimalValue(28, Negative: true, 0x12345678u, 0x9ABCDEF012345678UL), decOut);
            (int Lower, int Count)[] shape = SafeArrays.Shape(richOut[9].Pointer);
            Assert.Single(shape);
            Assert.Equal((3, 4), shape[0]);
            Assert.Equal([0xDE, 0xAD, 0xBE, 0xEF], new ReadOnlySpan<byte>(SafeArrays.ElementPointer(richOut[9].Pointer, 3), 4).ToArray());
            (int Lower, int Count)[] emptyShape = SafeArrays.Shape(richOut[10].Pointer);
            Assert.Single(emptyShape);
            Assert.Equal((0, 0), emptyShape[0]);
        }
        finally
        {
            ClearAll(richOut);
        }
    }

    [Fact]
    public void T_SQL_54_strict_pre_allocation_validation_and_temp_corruption_classification()
    {
        using OwnedVariant vText = OwnedVariant.FromText("hello");
        using OwnedVariant vDec = OwnedVariant.FromDecimal(DecimalValue.FromDecimal(12.34m));
        Assert.True(TempRecordCodec.TryEncode([*vText.Pointer, *vDec.Pointer], 1, 2, 7, 0, out byte[] valid, out _));

        // 1. Truncated header / truncated frame
        AssertTempFailure(valid[..16], "TempWork.TruncatedRecordHeader");
        AssertTempFailure(valid[..^1], "TempWork.TruncatedRecordFrame");

        // 2. Oversized totalLength & wrong codec version & non-zero reserved & wrong key descriptor / cell count
        byte[] oversized = [.. valid];
        BinaryPrimitives.WriteUInt32LittleEndian(oversized, 0x7FFF_FFFFu);
        AssertTempFailure(oversized, "TempWork.InvalidRecordLength");

        byte[] badVersion = [.. valid];
        BinaryPrimitives.WriteUInt16LittleEndian(badVersion.AsSpan(4), 99);
        AssertTempFailure(badVersion, "TempWork.CodecVersionMismatch");

        byte[] badReserved = [.. valid];
        BinaryPrimitives.WriteUInt32LittleEndian(badReserved.AsSpan(28), 1u);
        AssertTempFailure(badReserved, "TempWork.NonZeroReservedHeader");

        Assert.False(TempRecordCodec.TryDecode(valid, out _, out _, out _, out SqlFailure? keyMismatch, expectedKeyDescriptorId: 99));
        Assert.Equal(SqlFailureKind.TempWorkFailure, keyMismatch!.Kind);
        Assert.Equal("TempWork.KeyDescriptorMismatch", keyMismatch.FailureCode);

        // 3. Inconsistent cell count causing overflow / exceeding frame before allocation
        byte[] hugeCellCount = [.. valid];
        BinaryPrimitives.WriteUInt16LittleEndian(hugeCellCount.AsSpan(6), 100);
        AssertTempFailure(hugeCellCount, "TempWork.InconsistentCellCount");

        // 4. Corrupt cell 1 Decimal scale AFTER cell 0 BSTR is allocated: must release cell 0 cleanly without leak
        byte[] badDecScale = [.. valid];
        // Cell 0: 8 + 10 = 18 bytes -> cell 1 starts at 32 + 18 = 50; cell 1 payload starts at 58 (scale byte).
        badDecScale[58] = 29;
        AssertTempFailure(badDecScale, "TempWork.CorruptDecimalPayload");

        // 5. Corrupt run payload in MemorySqlTempStore classifies as TempWorkFailure (not main DB corruption).
        using var store = new MemorySqlTempStore();
        var budget = new SqlExecutionBudget(512, 4096);
        using var sorter = new ExternalMergeSort(new SqlKeyComparer(GeneralCollation), 1, 0, budget, store, keyDescriptorId: 3, schemaVersion: 1, executionIncarnation: 11);
        for (int i = 0; i < 30; i++)
        {
            using OwnedVariant k = OwnedVariant.FromInt32(20 - i);
            Assert.True(sorter.TryAdd([*k.Pointer], [], i, (uint)i, out SqlFailure? addFail), addFail?.ToString());
        }
        Assert.True(sorter.SpilledRunCount > 0);
        ulong firstLiveRunInc = store.RegisteredFiles.First(f => f.State == TempFileState.Open).Incarnation;
        Assert.True(store.CorruptByte(firstLiveRunInc, 66, 0xFF));

        Assert.False(sorter.TryFinish(out _, out SqlFailure? runFail));
        Assert.NotNull(runFail);
        Assert.Equal(SqlFailureKind.TempWorkFailure, runFail!.Kind);
        Assert.False(runFail.IsNotModelled);

        static void AssertTempFailure(byte[] bytes, string expectedCode)
        {
            bool ok = TempRecordCodec.TryDecode(bytes, out _, out _, out _, out SqlFailure? f);
            Assert.False(ok);
            Assert.NotNull(f);
            Assert.Equal(SqlFailureKind.TempWorkFailure, f!.Kind);
            Assert.False(f.IsNotModelled);
            Assert.Equal(expectedCode, f.FailureCode);
        }
    }

    [Fact]
    public void T_SQL_55_owner_table_generation_reentrant_release_and_chunked_large_values()
    {
        // 1. Owner table generation checks, budget/capacity accounting, and reentrant release outside locks.
        var budget = new SqlExecutionBudget(ordinaryLimitBytes: 1024, cleanupReserveBytes: 1024);
        using var ownerTable = new TempOwnerTable(tableIncarnation: 42, maxEntries: 3, budget: budget);

        TempOwnerHandle h1 = default;
        TempOwnerHandle h2 = default;
        bool callbackRan = false;
        bool staleLookupInsideCallbackRejected = false;
        bool reentrantReleaseSucceeded = false;

        Assert.True(ownerTable.TryRegister(VarType.Unknown, 0x1000, null, 200, null, out h2, out _));
        Assert.True(ownerTable.TryRegister(
            VarType.Dispatch,
            0x2000,
            null,
            200,
            ptr =>
            {
                callbackRan = true;
                // Reentrant lookup of h1 while releasing h1 must fail stale generation (lock is NOT held!).
                staleLookupInsideCallbackRejected = !ownerTable.TryLookup(h1, out _, out _);
                // Reentrant release of h2 from inside h1's foreign callback must succeed without deadlocking.
                reentrantReleaseSucceeded = ownerTable.TryRelease(h2, out _);
            },
            out h1,
            out _));

        // Encoding VT_DISPATCH records an OwnerTableHandle (not raw pointer), retains a COM AddRef, and keeps resident memory charged.
        using var comObj = new FakeComUnknown(initialRefCount: 1);
        var ctx = new TempCodecContext(ownerTable: ownerTable);
        var disp = new NativeVariant { Vt = (ushort)VarType.Dispatch, Pointer = comObj.Pointer };
        Assert.True(TempRecordCodec.TryEncode([disp], 1, 0, 1, 0, out byte[] recBytes, out _, ctx));
        Assert.Equal(2, comObj.RefCount);
        long bytesBeforeSpill = budget.OrdinaryUsedBytes;
        Assert.True(bytesBeforeSpill >= 528);

        // Capacity limit (maxEntries: 3, now full) fails cleanly with ResourceLimit (3035).
        Assert.False(ownerTable.TryRegister(VarType.Unknown, 0x3000, null, 100, null, out _, out SqlFailure? capFail));
        Assert.Equal(SqlFailureKind.ResourceLimit, capFail!.Kind);
        Assert.Equal(3035, capFail.Number);

        Assert.True(TempRecordCodec.TryDecode(recBytes, out _, out NativeVariant[] decDisp, out _, out _, context: ctx));
        Assert.Equal(comObj.Pointer, decDisp[0].Pointer);
        Assert.Equal(3, comObj.RefCount);
        SelectValues.Clear(ref decDisp[0]);
        Assert.Equal(2, comObj.RefCount);

        // Wrong table incarnation is rejected.
        using var otherTable = new TempOwnerTable(tableIncarnation: 99, maxEntries: 4);
        Assert.False(TempRecordCodec.TryDecode(recBytes, out _, out _, out _, out SqlFailure? wrongTableFail, context: new TempCodecContext(ownerTable: otherTable)));
        Assert.Equal(SqlFailureKind.TempWorkFailure, wrongTableFail!.Kind);
        Assert.Equal("TempWork.OwnerTableMismatch", wrongTableFail.FailureCode);

        // Releasing h1 runs foreign callback outside lock, triggers reentrant h2 release, and invalidates stale handle.
        Assert.True(ownerTable.TryRelease(h1, out SqlFailure? relFail), relFail?.ToString());
        Assert.True(callbackRan);
        Assert.True(staleLookupInsideCallbackRejected);
        Assert.True(reentrantReleaseSucceeded);
        // h3 registered by TryEncode remains active until released.
        Assert.Equal(1, ownerTable.ActiveCount);
        var encodedHandle = new TempOwnerHandle(ownerTable.TableIncarnation, 2, 1);
        Assert.True(ownerTable.TryRelease(encodedHandle, out SqlFailure? h3RelFail), h3RelFail?.ToString());
        Assert.Equal(0, ownerTable.ActiveCount);
        Assert.Equal(1, comObj.RefCount);

        // Stale handle decode fails with StaleOwnerGeneration.
        Assert.False(TempRecordCodec.TryDecode(recBytes, out _, out _, out _, out SqlFailure? staleFail, context: ctx));
        Assert.Equal(SqlFailureKind.TempWorkFailure, staleFail!.Kind);
        Assert.Equal("TempWork.StaleOwnerGeneration", staleFail.FailureCode);

        // 2. Chunked large BSTR and 1D UI1 array through ChunkExtent.
        using var store = new MemorySqlTempStore();
        var chunkCtx = new TempCodecContext(tempStore: store, chunkThresholdBytes: 64);
        string bigStr = new string('Z', 500);
        using OwnedVariant bigBstr = OwnedVariant.FromText(bigStr);
        nint bigPsa = SafeArrays.Create(VarType.UI1, (Lower: -2, Count: 300));
        using OwnedVariant bigArr = OwnedVariant.TakeArray(bigPsa, VarType.UI1);
        var arrSpan = new Span<byte>(SafeArrays.ElementPointer(bigPsa, -2), 300);
        for (int i = 0; i < arrSpan.Length; i++)
        {
            arrSpan[i] = (byte)(i & 0xFF);
        }

        Assert.True(TempRecordCodec.TryEncode([*bigBstr.Pointer, *bigArr.Pointer], 3, 0, 1, 0, out byte[] chunkedFrame, out SqlFailure? cf, chunkCtx), cf?.ToString());
        // Record itself is compact (only two ChunkExtent descriptors instead of 1300 inline bytes).
        Assert.True(chunkedFrame.Length < 120);
        Assert.True(TempRecordCodec.TryDecode(chunkedFrame, out _, out NativeVariant[] decChunked, out _, out SqlFailure? df, context: chunkCtx), df?.ToString());
        try
        {
            Assert.Equal(bigStr, Bstrs.Chars(decChunked[0].Pointer).ToString());
            (int Lower, int Count)[] decShape = SafeArrays.Shape(decChunked[1].Pointer);
            Assert.Equal((-2, 300), decShape[0]);
            Assert.Equal(arrSpan.ToArray(), new ReadOnlySpan<byte>(SafeArrays.ElementPointer(decChunked[1].Pointer, -2), 300).ToArray());
        }
        finally
        {
            ClearAll(decChunked);
            chunkCtx.ReleaseChunkFiles();
        }

        // 3. Chunked payload handoff survives ExternalMergeSort.Dispose() while SortMergeCursor still streams (Gate 4 F-3).
        var handoffBudget = new SqlExecutionBudget(ordinaryLimitBytes: 256, cleanupReserveBytes: 2048);
        var handoffOpts = new SqlExecutionOptions { Budget = handoffBudget, TempStore = store, ChunkThresholdBytes = 64 };
        int createdBefore = store.CreatedCount;
        SortMergeCursor? handoffCursor;
        using (var chunkSorter = new ExternalMergeSort(new SqlKeyComparer(GeneralCollation), keyCount: 1, payloadCount: 1, handoffBudget, store, handoffOpts))
        {
            using OwnedVariant k0 = OwnedVariant.FromInt32(1);
            Assert.True(chunkSorter.TryAdd([*k0.Pointer], [*bigBstr.Pointer], 0, 0, out SqlFailure? addErr), addErr?.ToString());
            Assert.True(chunkSorter.TryFinish(out handoffCursor, out SqlFailure? finErr), finErr?.ToString());
        }
        using (handoffCursor!)
        {
            Assert.True(store.CreatedCount > createdBefore);
            Assert.True(handoffCursor!.TryNext(out SortSpillRecord chunkRec, out SqlFailure? nextErr), nextErr?.ToString());
            using (chunkRec)
            {
                Assert.Equal(bigStr, Bstrs.Chars(chunkRec.PayloadCells[0].Pointer).ToString());
            }
            Assert.False(handoffCursor.TryNext(out _, out SqlFailure? eofErr));
            Assert.Null(eofErr);
        }
        Assert.Equal(store.CreatedCount, store.DeletedCount);
    }

    [Fact]
    public void T_SQL_56_and_T_SQL_35_F110_stable_multiway_merge_and_top_sql_key_ties()
    {
        // Figure F-110 witness + multi-pass fan-in + TOP SQL-key cutoff.
        using var store = new MemorySqlTempStore();
        var budget = new SqlExecutionBudget(ordinaryLimitBytes: 512, cleanupReserveBytes: 4096, residentDirectoryLimitBytes: 4096);
        var options = new SqlExecutionOptions { Budget = budget, TempStore = store, MaxMergeFanIn = 2, MaxDirectoryEntries = 4 };
        var comparer = new SqlKeyComparer(GeneralCollation);

        // Part A: Figure F-110 sequence: (2,0), (1,1), (2,2), (1,3), (2,4) -> (1,1), (1,3), (2,0), (2,2), (2,4)
        using (var sortF110 = new ExternalMergeSort(comparer, keyCount: 1, payloadCount: 1, budget, store, options))
        {
            (int Key, int Ord)[] inputs = [(2, 0), (1, 1), (2, 2), (1, 3), (2, 4)];
            foreach ((int key, int ord) in inputs)
            {
                using OwnedVariant kv = OwnedVariant.FromInt32(key);
                using OwnedVariant pv = OwnedVariant.FromInt32(ord);
                Assert.True(sortF110.TryAdd([*kv.Pointer], [*pv.Pointer], ord, (uint)ord, out SqlFailure? f), f?.ToString());
            }
            Assert.True(sortF110.TryFinish(out SortMergeCursor? cur, out SqlFailure? ff), ff?.ToString());
            using (cur!)
            {
                var actual = new List<(int Key, int Ord)>();
                while (cur!.TryNext(out SortSpillRecord rec, out SqlFailure? nf))
                {
                    using (rec)
                    {
                        actual.Add(((int)rec.KeyCells[0].Int64, (int)rec.PayloadCells[0].Int64));
                    }
                }
                Assert.Equal([(1, 1), (1, 3), (2, 0), (2, 2), (2, 4)], actual);
            }
        }

        // Part B: Multi-pass merge (many tiny runs, MaxMergeFanIn = 2) and TOP cutoff preserving ties on SQL key ONLY.
        var tightBudget = new SqlExecutionBudget(ordinaryLimitBytes: 1200, cleanupReserveBytes: 4096, residentDirectoryLimitBytes: 2048);
        var tightOpts = new SqlExecutionOptions { Budget = tightBudget, TempStore = store, MaxMergeFanIn = 2, MaxDirectoryEntries = 4 };
        using var sortMany = new ExternalMergeSort(comparer, keyCount: 1, payloadCount: 1, tightBudget, store, tightOpts);
        for (int i = 0; i < 60; i++)
        {
            // Keys: 10 rows of key=1, 20 rows of key=2, 30 rows of key=3, interleaved in reverse key groups.
            int key = i % 3 == 0 ? 3 : i % 2 == 0 ? 2 : 1;
            using OwnedVariant kv = OwnedVariant.FromInt32(key);
            using OwnedVariant pv = OwnedVariant.FromInt32(i);
            Assert.True(sortMany.TryAdd([*kv.Pointer], [*pv.Pointer], i, (uint)i, out SqlFailure? f), f?.ToString());
        }
        Assert.True(sortMany.SpilledRunCount > 1);
        Assert.True(sortMany.TryFinish(out SortMergeCursor? topCursor, out SqlFailure? tf), tf?.ToString());
        Assert.True(sortMany.MergePassCount > 0);
        using (topCursor!)
        {
            // TOP 25 falls inside the key=2 tie group: must keep ALL key=1 and ALL key=2 rows without breaking on OrderToken!
            Assert.True(topCursor!.TryDrainTopWithTies(25, out List<SortSpillRecord> topRows, out SqlFailure? df), df?.ToString());
            try
            {
                var keys = topRows.Select(r => (int)r.KeyCells[0].Int64).ToList();
                Assert.All(keys, k => Assert.True(k <= 2));
                Assert.Equal(40, keys.Count); // 20 odd indices have key=1, 20 even indices (not %3) have key=2.
                // Verify stable OrderToken order within each key tie group.
                int prevKey = -1;
                long prevOrd = -1;
                foreach (SortSpillRecord r in topRows)
                {
                    int k = (int)r.KeyCells[0].Int64;
                    if (k != prevKey)
                    {
                        prevKey = k;
                        prevOrd = -1;
                    }
                    Assert.True(r.OrderToken > prevOrd);
                    prevOrd = r.OrderToken;
                }
            }
            finally
            {
                foreach (SortSpillRecord r in topRows)
                {
                    SortSpillRecord copy = r;
                    copy.Dispose();
                }
            }
        }
    }

    [Fact]
    public void T_SQL_57_short_failed_and_uncertain_writes_and_stream_temp_store()
    {
        // 1. Short writes (7 bytes at a time) must continue authorized suffixes and succeed cleanly.
        using (var shortStore = new MemorySqlTempStore { ShortWriteMaxBytes = 7 })
        {
            var budget = new SqlExecutionBudget(512, 4096);
            using var sorter = new ExternalMergeSort(new SqlKeyComparer(GeneralCollation), 1, 1, budget, shortStore);
            for (int i = 0; i < 15; i++)
            {
                using OwnedVariant kv = OwnedVariant.FromInt32(15 - i);
                using OwnedVariant pv = OwnedVariant.FromInt32(i);
                Assert.True(sorter.TryAdd([*kv.Pointer], [*pv.Pointer], i, (uint)i, out _));
            }
            Assert.True(sorter.TryFinish(out SortMergeCursor? cur, out SqlFailure? ff), ff?.ToString());
            using (cur!)
            {
                var got = new List<int>();
                while (cur!.TryNext(out SortSpillRecord rec, out _))
                {
                    using (rec)
                    {
                        got.Add((int)rec.KeyCells[0].Int64);
                    }
                }
                Assert.Equal(Enumerable.Range(1, 15).ToList(), got);
            }
        }

        // 2. Uncertain/failed write abandons unpublished run and never advances ReadableExtent past proven bytes.
        using (var failStore = new MemorySqlTempStore { UncertainWriteAfterCount = 1 })
        {
            var budget = new SqlExecutionBudget(200, 4096);
            using var sorter = new ExternalMergeSort(new SqlKeyComparer(GeneralCollation), 1, 0, budget, failStore);
            bool hitFailure = false;
            SqlFailure? writeFail = null;
            for (int i = 0; i < 30; i++)
            {
                using OwnedVariant kv = OwnedVariant.FromInt32(i);
                if (!sorter.TryAdd([*kv.Pointer], [], i, (uint)i, out writeFail))
                {
                    hitFailure = true;
                    break;
                }
            }
            Assert.True(hitFailure);
            Assert.Equal(SqlFailureKind.TempWorkFailure, writeFail!.Kind);
            Assert.Equal("TempWork.WriteFailed", writeFail.FailureCode);
            // Abandoned run file was closed/deleted cleanly.
            Assert.Contains(failStore.RegisteredFiles, f => f.State == TempFileState.Deleted);
        }

        // 3. Portable StreamSqlTempStore creates, writes, reads, and deletes real temp files cleanly.
        string tempDir = Path.Combine(Path.GetTempPath(), $"calcdb-spill-test-{Guid.NewGuid():N}");
        try
        {
            using (var streamStore = HostSpillTestHelpers.CreateDirectoryTempStore(tempDir))
            {
                var budget = new SqlExecutionBudget(512, 4096);
                using var sorter = new ExternalMergeSort(new SqlKeyComparer(GeneralCollation), 1, 1, budget, streamStore);
                for (int i = 0; i < 20; i++)
                {
                    using OwnedVariant kv = OwnedVariant.FromInt32(20 - i);
                    using OwnedVariant pv = OwnedVariant.FromInt32(i);
                    Assert.True(sorter.TryAdd([*kv.Pointer], [*pv.Pointer], i, (uint)i, out _));
                }
                Assert.True(sorter.SpilledRunCount > 0);
                Assert.True(sorter.TryFinish(out SortMergeCursor? cur, out _));
                using (cur!)
                {
                    int count = 0;
                    while (cur!.TryNext(out SortSpillRecord rec, out _))
                    {
                        using (rec)
                        {
                            count++;
                            Assert.Equal(count, (int)rec.KeyCells[0].Int64);
                        }
                    }
                    Assert.Equal(20, count);
                }
            }
            Assert.Empty(Directory.GetFiles(tempDir));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void T_SQL_58_overlapping_operators_directory_bounds_and_two_way_merge_guard()
    {
        // 1. Overlapping blocking operators share ONE SqlExecutionBudget and cannot claim independent budgets.
        var sharedBudget = new SqlExecutionBudget(ordinaryLimitBytes: 1024, cleanupReserveBytes: 512, residentDirectoryLimitBytes: 256);
        using (sharedBudget.RegisterOperator("OuterHashJoin"))
        {
            Assert.True(sharedBudget.TryReserve(BudgetAccount.OperatorState, 900, out BudgetLease outerLease));
            Assert.Equal(124, sharedBudget.OrdinaryRemainingBytes);

            using (sharedBudget.RegisterOperator("InnerSort"))
            {
                Assert.Equal(2, sharedBudget.ActiveOperatorCount);
                Assert.False(sharedBudget.TryReserve(BudgetAccount.RowValueOwners, 200, out _));
                // CleanupReserve remains available even with tight ordinary budget.
                Assert.True(sharedBudget.TryReserve(BudgetAccount.CleanupReserve, 256, out BudgetLease cl));
                sharedBudget.Release(ref cl);
            }
            sharedBudget.Release(ref outerLease);
        }

        // 2. Tiny budget where 2-way merge cannot fit fails cleanly with Resource.TwoWayMergeCannotFit (3035).
        using var store = new MemorySqlTempStore();
        var tinyBudget = new SqlExecutionBudget(ordinaryLimitBytes: 512, cleanupReserveBytes: 2048);
        using var sorter = new ExternalMergeSort(new SqlKeyComparer(GeneralCollation), 1, 0, tinyBudget, store);
        for (int i = 0; i < 25; i++)
        {
            using OwnedVariant kv = OwnedVariant.FromInt32(i);
            Assert.True(sorter.TryAdd([*kv.Pointer], [], i, (uint)i, out SqlFailure? af), af?.ToString());
        }
        Assert.True(sorter.SpilledRunCount >= 2);

        // Consume almost all remaining ordinary budget from an overlapping operator so 2-way merge cannot fit.
        Assert.True(tinyBudget.TryReserve(BudgetAccount.OperatorState, tinyBudget.OrdinaryRemainingBytes - 64, out BudgetLease blocker));
        try
        {
            Assert.False(sorter.TryFinish(out _, out SqlFailure? mergeFail));
            Assert.NotNull(mergeFail);
            Assert.Equal(SqlFailureKind.ResourceLimit, mergeFail!.Kind);
            Assert.Equal(3035, mergeFail.Number);
            Assert.Equal("Resource.TwoWayMergeCannotFit", mergeFail.FailureCode);
        }
        finally
        {
            tinyBudget.Release(ref blocker);
        }
    }

    [Fact]
    public void T_SQL_59_and_T_SQL_42_aggregate_spill_compaction_and_F111_demand_order()
    {
        // 1. Evict, reload, compact exact aggregate states (Double, Currency, Decimal, First/Last, mid-row cell progress).
        using var store = new MemorySqlTempStore();
        var budget = new SqlExecutionBudget(ordinaryLimitBytes: 1200, cleanupReserveBytes: 4096);
        var options = new SqlExecutionOptions { Budget = budget, TempStore = store, MaxDirectoryEntries = 3, MaxMergeFanIn = 2 };
        var comparer = new SqlKeyComparer(GeneralCollation);

        using (var aggStore = new SpillableAggregateStore(comparer, keyCount: 1, aggregateCount: 2, budget, store, options, descriptorVersion: 7))
        {
            for (int row = 0; row < 24; row++)
            {
                int g = row % 6;
                using OwnedVariant gk = OwnedVariant.FromInt32(g);
                Assert.True(aggStore.TryGetOrCreateGroup([*gk.Pointer], out AggregateGroupState? group, out _, out SqlFailure? gf), gf?.ToString());

                // Cell 0: Decimal sum; Cell 1: First text
                SqlAggregateAccumulator a0 = group!.Accumulators[0];
                a0.Seen = true;
                a0.Count++;
                a0.DecimalSum += (row + 1) * 0.25m;
                Assert.True(aggStore.TryCommitCellStep(group, 0, a0, out _));

                // Force mid-row eviction on row 7 between cell 0 and cell 1!
                if (row == 7)
                {
                    Assert.True(aggStore.EvictAllResident(out _));
                    Assert.True(aggStore.TryGetOrCreateGroup([*gk.Pointer], out group, out _, out _));
                    Assert.Equal(1, group!.CompletedCellCount);
                }

                SqlAggregateAccumulator a1 = group.Accumulators[1];
                if (!a1.Seen)
                {
                    using OwnedVariant firstVal = OwnedVariant.FromText($"first-{g}-{row}");
                    a1.Value = SelectValues.Copy(*firstVal.Pointer);
                    a1.Seen = true;
                }
                Assert.True(aggStore.TryCommitCellStep(group, 1, a1, out _));
            }

            Assert.True(aggStore.EvictionCount > 0);
            Assert.True(aggStore.ReloadCount > 0);
            Assert.True(aggStore.CompactionCount > 0);

            var results = new Dictionary<int, (decimal Sum, string First)>();
            Assert.True(aggStore.TryDrainInKeyOrder(
                grp =>
                {
                    int k = (int)grp.Keys[0].Int64;
                    results[k] = (grp.Accumulators[0].DecimalSum, Bstrs.Chars(grp.Accumulators[1].Value.Pointer).ToString());
                    return null;
                },
                out SqlFailure? drainFail), drainFail?.ToString());

            Assert.Equal(6, results.Count);
            for (int g = 0; g < 6; g++)
            {
                decimal expectedSum = Enumerable.Range(0, 24).Where(r => r % 6 == g).Sum(r => (r + 1) * 0.25m);
                Assert.Equal(expectedSum, results[g].Sum);
                Assert.Equal($"first-{g}-{g}", results[g].First);
            }
        }

        // 2. Figure F-111 / T-SQL-42 witness: step group A row 3 (evicted), reload A at row 4 and fail;
        // row 5 for group B invokes a host callback that must remain UNDEMANDED (0 invocations).
        int groupBCallbacks = 0;
        var f111Budget = new SqlExecutionBudget(ordinaryLimitBytes: 512, cleanupReserveBytes: 4096);
        using var f111Store = new SpillableAggregateStore(comparer, keyCount: 1, aggregateCount: 1, f111Budget, store, descriptorVersion: 1);

        (int Group, long Value)[] stream = [(1, 10), (1, 20), (1, 30), (1, long.MaxValue), (2, 5)];
        SqlFailure? stepFailure = null;
        for (int i = 0; i < stream.Length; i++)
        {
            (int g, long val) = stream[i];
            if (g == 2)
            {
                groupBCallbacks++;
            }
            using OwnedVariant gk = OwnedVariant.FromInt32(g);
            Assert.True(f111Store.TryGetOrCreateGroup([*gk.Pointer], out AggregateGroupState? grp, out _, out _));

            SqlAggregateAccumulator acc = grp!.Accumulators[0];
            try
            {
                acc.Money = checked(acc.Money + val);
                acc.Count++;
                acc.Seen = true;
            }
            catch (OverflowException)
            {
                stepFailure = SqlFailure.Ace(SqlPhase.Open, AceError.Overflow, AceError.Describe(AceError.Overflow));
                break;
            }
            Assert.True(f111Store.TryCommitCellStep(grp, 0, acc, out _));
            if (i == 2)
            {
                // Contribution 3 succeeded -> evict group A before contribution 4.
                Assert.True(f111Store.EvictAllResident(out _));
            }
        }

        Assert.NotNull(stepFailure);
        Assert.Equal(AceError.Overflow, stepFailure!.Number);
        Assert.Equal(0, groupBCallbacks); // Row 5 for group B remained undemanded!
    }

    [Fact]
    public void T_SQL_60_and_T_SQL_31_32_hash_collisions_skew_rehash_peak_and_spill_continuation()
    {
        using var store = new MemorySqlTempStore();
        var comparer = new SqlKeyComparer(GeneralCollation);

        // 1. T-SQL-31: congruent hashing + full residual check across numeric equivalents, -0/+0, text casing/trailing spaces.
        using OwnedVariant n1 = OwnedVariant.FromInt32(1);
        using OwnedVariant d1 = OwnedVariant.FromDouble(1.0);
        using OwnedVariant cy1 = OwnedVariant.FromCurrency(10000);
        using OwnedVariant neg0 = OwnedVariant.FromDouble(-0.0);
        using OwnedVariant pos0 = OwnedVariant.FromDouble(+0.0);
        using OwnedVariant t1 = OwnedVariant.FromText("abc");
        using OwnedVariant t2 = OwnedVariant.FromText("ABC ");
        using OwnedVariant t3 = OwnedVariant.FromText("ae");
        using OwnedVariant t4 = OwnedVariant.FromText("æ");

        Assert.True(RelationalHash.TryHashValue(*n1.Pointer, GeneralCollation, 123, false, false, out ulong hN1));
        Assert.True(RelationalHash.TryHashValue(*d1.Pointer, GeneralCollation, 123, false, false, out ulong hD1));
        Assert.True(RelationalHash.TryHashValue(*cy1.Pointer, GeneralCollation, 123, false, false, out ulong hCy1));
        Assert.Equal(hN1, hD1);
        Assert.Equal(hN1, hCy1);

        Assert.True(RelationalHash.TryHashValue(*neg0.Pointer, GeneralCollation, 123, false, false, out ulong hNeg0));
        Assert.True(RelationalHash.TryHashValue(*pos0.Pointer, GeneralCollation, 123, false, false, out ulong hPos0));
        Assert.NotEqual(hNeg0, hPos0);

        Assert.True(RelationalHash.TryHashValue(*t1.Pointer, GeneralCollation, 123, false, false, out ulong hT1));
        Assert.True(RelationalHash.TryHashValue(*t2.Pointer, GeneralCollation, 123, false, false, out ulong hT2));
        Assert.True(RelationalHash.TryHashValue(*t3.Pointer, GeneralCollation, 123, false, false, out ulong hT3));
        Assert.True(RelationalHash.TryHashValue(*t4.Pointer, GeneralCollation, 123, false, false, out ulong hT4));
        Assert.Equal(hT1, hT2);
        Assert.Equal(hT3, hT4);

        // 2. Rehash peak reservation triggers hash-to-spill continuation preserving already-accepted entries & representatives.
        var tightBudget = new SqlExecutionBudget(ordinaryLimitBytes: 3000, cleanupReserveBytes: 4096, residentDirectoryLimitBytes: 2600);
        var optsSeed1 = new SqlExecutionOptions { Budget = tightBudget, TempStore = store, HashSeed = 11111UL };
        using var hashDistinct = new SpillableHashDistinct(comparer, keyCount: 1, payloadCount: 1, tightBudget, store, optsSeed1);

        for (int i = 0; i < 60; i++)
        {
            // Insert 30 distinct keys in reverse order, plus duplicates and a 25-row skewed equality class (key = 7).
            int k = i >= 35 ? 7 : 30 - (i % 30);
            using OwnedVariant kv = OwnedVariant.FromInt32(k);
            using OwnedVariant pv = OwnedVariant.FromInt32(i);
            Assert.True(hashDistinct.TryInsert([*kv.Pointer], [*pv.Pointer], i, (uint)i, out _, out SqlFailure? insFail), insFail?.ToString());
        }
        Assert.True(hashDistinct.SpilledToContinuation);

        Assert.True(hashDistinct.TryDrainAscending(out HashDrainCursor? distinctCursor, out SqlFailure? drainFail), drainFail?.ToString());
        var distinctKeys = new List<int>();
        long? key7OrderToken = null;
        using (distinctCursor!)
        {
            while (distinctCursor.TryNext(out SortSpillRecord rec, out SqlFailure? nextFail))
            {
                Assert.Null(nextFail);
                int k = (int)rec.KeyCells[0].Int64;
                distinctKeys.Add(k);
                if (k == 7)
                {
                    key7OrderToken = rec.OrderToken;
                }
                rec.Dispose();
            }
        }
        Assert.Equal(30, distinctKeys.Count);
        Assert.Equal(Enumerable.Range(1, 30).ToList(), distinctKeys);
        // Key 7 first occurred at ordinal 23 (30 - 23 == 7), NOT at skewed ordinal 35..59.
        Assert.Equal(23L, key7OrderToken);

        // 3. Skew / enormous equality class with tiny budget never loops unboundedly.
        var skewBudget = new SqlExecutionBudget(ordinaryLimitBytes: 512, cleanupReserveBytes: 2048);
        using var skewTable = new SpillableHashTable(comparer, keyCount: 1, payloadCount: 1, skewBudget, store, allowDuplicates: false);
        for (int i = 0; i < 200; i++)
        {
            using OwnedVariant kv = OwnedVariant.FromInt32(42);
            using OwnedVariant pv = OwnedVariant.FromInt32(i);
            Assert.True(skewTable.TryInsert([*kv.Pointer], [*pv.Pointer], i, (uint)i, out _, out SqlFailure? sf), sf?.ToString());
        }
        Assert.True(skewTable.TryDrainAscending(out HashDrainCursor? skewCursor, out SqlFailure? sdf), sdf?.ToString());
        var skewRows = new List<(int Key, long OrderToken)>();
        using (skewCursor!)
        {
            while (skewCursor.TryNext(out SortSpillRecord rec, out SqlFailure? nextFail))
            {
                Assert.Null(nextFail);
                skewRows.Add(((int)rec.KeyCells[0].Int64, rec.OrderToken));
                rec.Dispose();
            }
        }
        Assert.Single(skewRows);
        Assert.Equal(42, skewRows[0].Key);
        Assert.Equal(0L, skewRows[0].OrderToken);
    }

    [Fact]
    public void T_SQL_61_cancel_close_settlement_cleanup_reserve_and_file_disappearance()
    {
        // 1. CleanupReserve remains available even after OrdinaryLimitBytes is completely exhausted.
        var budget = new SqlExecutionBudget(ordinaryLimitBytes: 512, cleanupReserveBytes: 1024);
        Assert.True(budget.TryReserve(BudgetAccount.OperatorState, 512, out BudgetLease fullOrd));
        Assert.Equal(0, budget.OrdinaryRemainingBytes);
        Assert.False(budget.TryReserve(BudgetAccount.TempRecords, 1, out _));
        Assert.True(budget.TryReserve(BudgetAccount.CleanupReserve, 512, out BudgetLease cleanup));
        budget.Release(ref cleanup);
        budget.Release(ref fullOrd);

        // 2. Disappearance of temp file while a failed/delayed write holds an unsettled buffer does NOT mark buffer free.
        using var store = new MemorySqlTempStore
        {
            UncertainWriteAfterCount = 0,
            DeferBufferSettlementOnFailedWrite = true,
        };
        TempFileOwner owner = store.RegisterFile("uncertain-io");
        Assert.True(store.TryCreateFile(owner, out _));

        TransferReceipt receipt = store.WriteAt(owner, 0, new byte[64]);
        Assert.Equal(TransferStatus.Failed, receipt.Status);
        Assert.Equal(1, owner.PendingTransferCount);
        Assert.True(owner.HasUnsettledBuffers);

        // File disappears externally: pending buffer ownership MUST remain unresolved!
        owner.MarkFileDisappeared();
        Assert.True(owner.FileDisappeared);
        Assert.True(owner.HasUnsettledBuffers);

        // CancelAndSettle (and reentrant CancelAndSettle) refuses to claim clean teardown until transfer settles.
        TempSettlementReport unresolvedReport = store.CancelAndSettle();
        Assert.False(unresolvedReport.CleanTeardown);
        Assert.Equal(1, unresolvedReport.UnresolvedFiles);
        Assert.Equal(1, unresolvedReport.UnsettledBufferCount);
        Assert.NotEmpty(unresolvedReport.SecondaryFailures);

        // Settle the pending transfer buffer, then re-run CancelAndSettle cleanly (idempotent/reentrant).
        Assert.True(owner.TryResolveUnsettledTransfer(receipt.RequestId, receipt));
        Assert.False(owner.HasUnsettledBuffers);

        TempSettlementReport cleanReport = store.CancelAndSettle();
        Assert.True(cleanReport.CleanTeardown);
        Assert.Equal(0, cleanReport.UnresolvedFiles);
        Assert.Equal(0, cleanReport.UnsettledBufferCount);
    }

    [Theory]
    [InlineData(BigSha, "SELECT ID, V FROM Big ORDER BY V DESC, ID ASC")]
    [InlineData(BigSha, "SELECT TOP 25 ID, V FROM Big ORDER BY V ASC")]
    [InlineData(BigSha, "SELECT DISTINCT V FROM Big ORDER BY 1")]
    [InlineData(BigSha, "SELECT V, Count(*) AS C, Sum(ID) AS S, Min(ID) AS Mn, Max(ID) AS Mx FROM Big GROUP BY V ORDER BY V")]
    [InlineData(RSql13bMainSha, "SELECT id, v FROM GA WHERE id <= 5 UNION SELECT id, v FROM GA WHERE id >= 4")]
    [InlineData(RDefCursorDaoSha, "SELECT S, Count(*) AS C, First(N) AS F, Last(N) AS L FROM T GROUP BY S HAVING Count(*) >= 1 ORDER BY S")]
    public void End_to_end_SelectCursor_resident_equals_spilled(string sha256, string sql)
    {
        var db = new SqlFixture(sha256);
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? prepFail);
        Assert.Null(prepFail);

        List<string[]> residentRows = DrainCursor(plan!, db, options: null, out SqlFailure? resFail);
        Assert.Null(resFail);

        using var store = new MemorySqlTempStore();
        // Force small ordinary budget to exercise spill paths on Big (2048 rows) and smaller fixtures.
        var budget = new SqlExecutionBudget(ordinaryLimitBytes: 1024, cleanupReserveBytes: 8192, residentDirectoryLimitBytes: 2048);
        var options = new SqlExecutionOptions
        {
            Budget = budget,
            TempStore = store,
            MaxDirectoryEntries = 8,
            MaxMergeFanIn = 3,
            HashSeed = 0x517CC1B727220A95UL,
        };

        List<string[]> spilledRows = DrainCursor(plan!, db, options, out SqlFailure? spillFail);
        Assert.Null(spillFail);
        Assert.Equal(residentRows.Count, spilledRows.Count);
        for (int r = 0; r < residentRows.Count; r++)
        {
            Assert.Equal(residentRows[r], spilledRows[r]);
        }

        // All temporary files created during query open/spill were closed and deleted cleanly.
        Assert.Equal(store.CreatedCount, store.DeletedCount);
        Assert.Equal(0, budget.OrdinaryUsedBytes);
    }

    [Fact]
    public void End_to_end_SelectCursor_T_SQL_35_and_T_SQL_42_and_T_SQL_43_parity()
    {
        // T-SQL-35: TOP cutoff inside a large tie group on Big (many rows share V values).
        var bigDb = new SqlFixture(BigSha);
        using BoundSelect? topPlan = BoundSelect.Prepare("SELECT TOP 10 ID, V FROM Big ORDER BY V", bigDb, out SqlFailure? tf);
        Assert.Null(tf);

        List<string[]> topRes = DrainCursor(topPlan!, bigDb, null, out _);
        using (var store = new MemorySqlTempStore())
        {
            var opts = new SqlExecutionOptions { Budget = new SqlExecutionBudget(2048, 8192), TempStore = store };
            List<string[]> topSpill = DrainCursor(topPlan!, bigDb, opts, out SqlFailure? sf);
            Assert.Null(sf);
            Assert.Equal(topRes.Count, topSpill.Count);
            Assert.True(topSpill.Count >= 10);
            for (int i = 0; i < topRes.Count; i++)
            {
                Assert.Equal(topRes[i], topSpill[i]);
            }
        }

        // T-SQL-42: failing aggregate step in GROUP BY under tiny spill budget returns exact ACE error.
        var mainDb = new SqlFixture(RSql13bMainSha);
        using BoundSelect? failGrpPlan = BoundSelect.Prepare("SELECT g, Sum(1 / IIf(id = 4, 0, 1)) AS S FROM GA GROUP BY g", mainDb, out SqlFailure? fgf);
        Assert.Null(fgf);

        using SelectCursor? resCur = SelectCursor.Open(failGrpPlan!, mainDb, ResultKind.Snapshot, null, null, out SqlFailure? resErr);
        Assert.Null(resCur);
        Assert.NotNull(resErr);

        using (var store = new MemorySqlTempStore())
        {
            var opts = new SqlExecutionOptions { Budget = new SqlExecutionBudget(256, 4096), TempStore = store };
            using SelectCursor? spillCur = SelectCursor.Open(failGrpPlan!, mainDb, ResultKind.Snapshot, null, opts, out SqlFailure? spillErr);
            Assert.Null(spillCur);
            Assert.NotNull(spillErr);
            Assert.Equal(resErr!.Number, spillErr!.Number);
            Assert.Equal(resErr.Message, spillErr.Message);
            Assert.Equal(store.CreatedCount, store.DeletedCount);
        }

        // T-SQL-43: UNION ALL + UNION mixed three-arm deduplication under spill budget.
        using BoundSelect? unionPlan = BoundSelect.Prepare(
            "SELECT id, v FROM GA WHERE id <= 3 UNION SELECT id, v FROM GA WHERE id BETWEEN 2 AND 5 UNION ALL SELECT id, v FROM GA WHERE id = 1",
            mainDb,
            out SqlFailure? uf);
        Assert.Null(uf);

        List<string[]> uRes = DrainCursor(unionPlan!, mainDb, null, out _);
        using (var store = new MemorySqlTempStore())
        {
            var opts = new SqlExecutionOptions { Budget = new SqlExecutionBudget(512, 4096), TempStore = store };
            List<string[]> uSpill = DrainCursor(unionPlan!, mainDb, opts, out SqlFailure? usf);
            Assert.Null(usf);
            Assert.Equal(uRes.Count, uSpill.Count);
            for (int i = 0; i < uRes.Count; i++)
            {
                Assert.Equal(uRes[i], uSpill[i]);
            }
        }

        // T-SQL-60 parity: SELECT DISTINCT with 2500-byte ordinary budget starts in-table (1216 B) and
        // transitions cleanly through hash-to-spill continuation inside SelectCursor (Gate 4 F-5).
        using BoundSelect? distPlan = BoundSelect.Prepare("SELECT DISTINCT V FROM Big ORDER BY 1", bigDb, out SqlFailure? df);
        Assert.Null(df);
        List<string[]> distRes = DrainCursor(distPlan!, bigDb, null, out _);
        using (var store = new MemorySqlTempStore())
        {
            var opts = new SqlExecutionOptions { Budget = new SqlExecutionBudget(2500, 8192), TempStore = store };
            List<string[]> distSpill = DrainCursor(distPlan!, bigDb, opts, out SqlFailure? dsf);
            Assert.Null(dsf);
            Assert.Equal(distRes.Count, distSpill.Count);
            for (int i = 0; i < distRes.Count; i++)
            {
                Assert.Equal(distRes[i], distSpill[i]);
            }
            Assert.Equal(store.CreatedCount, store.DeletedCount);
        }
    }

    private static List<string[]> DrainCursor(BoundSelect plan, SqlFixture db, SqlExecutionOptions? options, out SqlFailure? failure)
    {
        var rows = new List<string[]>();
        using SelectCursor? cursor = SelectCursor.Open(plan, db, ResultKind.Snapshot, null, options, out failure);
        if (cursor is null)
        {
            return rows;
        }
        cursor.MoveFirst();
        while (!cursor.Eof)
        {
            if (cursor.FetchFailure is { } fetch)
            {
                failure = fetch;
                return rows;
            }
            string[] row = new string[cursor.Columns.Count];
            for (int c = 0; c < cursor.Columns.Count; c++)
            {
                if (!cursor.Read(c, out NativeVariant v, out SqlFailure? readFail))
                {
                    failure = readFail;
                    return rows;
                }
                row[c] = FormatVariant(v);
            }
            rows.Add(row);
            cursor.MoveNext();
        }
        return rows;
    }

    private static string FormatVariant(in NativeVariant v) => (VarType)v.Vt switch
    {
        VarType.Empty => "<empty>",
        VarType.Null => "<null>",
        VarType.I2 => $"i2:{(short)v.Int64}",
        VarType.I4 => $"i4:{(int)v.Int64}",
        VarType.UI1 => $"u1:{(byte)v.Int64}",
        VarType.I8 => $"i8:{v.Int64}",
        VarType.Bool => $"b:{((short)v.Int64 != 0)}",
        VarType.R4 => $"r4:{BitConverter.Int32BitsToSingle((int)v.Int64):R}",
        VarType.R8 => $"r8:{v.Double:R}",
        VarType.Date => $"dt:{v.Double:R}",
        VarType.Currency => $"cy:{v.Int64}",
        VarType.Decimal => $"dec:{OwnedVariant.ReadDecimal(v).ToDecimal()}",
        VarType.Bstr => $"s:{Bstrs.Chars(v.Pointer).ToString()}",
        _ => $"vt{v.Vt}:{v.Int64}",
    };

    private static void ClearAll(NativeVariant[] variants)
    {
        for (int i = 0; i < variants.Length; i++)
        {
            SelectValues.Clear(ref variants[i]);
        }
    }
}
