using System.Buffers;
using System.Globalization;
using System.Runtime.InteropServices;

using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Sql.Planning;
using CalcDb.Sql.Spill;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Perf-5 (<c>H-2</c>): verifies 64 KiB <see cref="ArrayPool{T}"/> buffered spill I/O in
/// <see cref="GraceHashJoinOp"/> and span-based / <see cref="IBufferWriter{T}"/> / destination-span overloads on
/// <see cref="TempRecordCodec"/>.
/// </summary>
public sealed unsafe class GraceHashJoinBufferedSpillTests
{
    private sealed class CountingSqlTempStore(ISqlTempStore inner) : ISqlTempStore
    {
        private long _writeCalls;
        private long _readCalls;
        private long _bytesWritten;
        private long _bytesRead;
        private int _maxWriteChunk;
        private int _maxReadChunk;

        public long WriteCallCount => Volatile.Read(ref _writeCalls);
        public long ReadCallCount => Volatile.Read(ref _readCalls);
        public long TotalBytesWritten => Volatile.Read(ref _bytesWritten);
        public long TotalBytesRead => Volatile.Read(ref _bytesRead);
        public int MaxWriteChunkBytes => Volatile.Read(ref _maxWriteChunk);
        public int MaxReadChunkBytes => Volatile.Read(ref _maxReadChunk);

        public IReadOnlyList<TempFileOwner> RegisteredFiles => inner.RegisteredFiles;

        public TempFileOwner RegisterFile(string role) => inner.RegisterFile(role);

        public bool TryCreateFile(TempFileOwner owner, out SqlFailure? failure) => inner.TryCreateFile(owner, out failure);

        public TransferReceipt WriteAt(TempFileOwner owner, ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default)
        {
            Interlocked.Increment(ref _writeCalls);
            UpdateMax(ref _maxWriteChunk, buffer.Length);
            TransferReceipt receipt = inner.WriteAt(owner, offset, buffer, cancellation);
            Interlocked.Add(ref _bytesWritten, (long)receipt.ProvenPrefixBytes);
            return receipt;
        }

        public TransferReceipt ReadAt(TempFileOwner owner, ulong offset, Memory<byte> buffer, CancellationToken cancellation = default)
        {
            Interlocked.Increment(ref _readCalls);
            UpdateMax(ref _maxReadChunk, buffer.Length);
            TransferReceipt receipt = inner.ReadAt(owner, offset, buffer, cancellation);
            Interlocked.Add(ref _bytesRead, (long)receipt.ProvenPrefixBytes);
            return receipt;
        }

        public FileOperationResult Flush(TempFileOwner owner) => inner.Flush(owner);

        public bool TryCloseAndDelete(TempFileOwner owner, out SqlFailure? failure) => inner.TryCloseAndDelete(owner, out failure);

        public TempSettlementReport CancelAndSettle() => inner.CancelAndSettle();

        public void Dispose() => inner.Dispose();

        private static void UpdateMax(ref int target, int candidate)
        {
            int prev;
            do
            {
                prev = Volatile.Read(ref target);
                if (candidate <= prev) return;
            }
            while (Interlocked.CompareExchange(ref target, candidate, prev) != prev);
        }
    }

    private readonly record struct MixedRow(
        int Key,
        int LongVal,
        double DoubleVal,
        long CurrencyScaled,
        double DateOa,
        string TextVal,
        string? NullableTextVal,
        DecimalValue DecimalVal);

    private static NativeVariant[] BuildMixedPayload(in MixedRow row) =>
    [
        new NativeVariant { Vt = (ushort)VarType.I4, Int64 = row.LongVal },
        new NativeVariant { Vt = (ushort)VarType.R8, Double = row.DoubleVal },
        new NativeVariant { Vt = (ushort)VarType.Currency, Int64 = row.CurrencyScaled },
        new NativeVariant { Vt = (ushort)VarType.Date, Double = row.DateOa },
        new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = Bstrs.FromBytes(MemoryMarshal.AsBytes(row.TextVal.AsSpan())) },
        row.NullableTextVal is { } opt
            ? new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = Bstrs.FromBytes(MemoryMarshal.AsBytes(opt.AsSpan())) }
            : new NativeVariant { Vt = (ushort)VarType.Null },
        OwnedVariant.DecimalCell(row.DecimalVal),
    ];

    private static void ClearCells(NativeVariant[] cells)
    {
        for (int i = 0; i < cells.Length; i++)
        {
            SelectValues.Clear(ref cells[i]);
        }
    }

    private static string SnapshotPayload(bool present, NativeVariant[] cells)
    {
        if (!present)
        {
            return "<NONE>";
        }
        Assert.Equal(7, cells.Length);
        int i4 = (int)cells[0].Int64;
        double r8 = cells[1].Double;
        long cy = cells[2].Int64;
        double dt = cells[3].Double;
        string txt = cells[4].Pointer == 0 ? "" : Bstrs.Chars(cells[4].Pointer).ToString();
        string opt = cells[5].Vt == (ushort)VarType.Null
            ? "<NULL>"
            : (cells[5].Pointer == 0 ? "" : Bstrs.Chars(cells[5].Pointer).ToString());
        DecimalValue dec = OwnedVariant.ReadDecimal(cells[6]);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{i4}|{r8:R}|{cy}|{dt:R}|{txt}|{opt}|{(dec.Negative ? "-" : "+")}{dec.High32}:{dec.Low64}s{dec.Scale}");
    }

    [Theory]
    [InlineData(LogicalJoinKind.Inner)]
    [InlineData(LogicalJoinKind.Left)]
    public void GraceHashJoinOp_buffered_64KiB_spill_batches_multiblock_io_across_mixed_types(LogicalJoinKind joinKind)
    {
        var specs = new[] { new SqlKeyColumnSpec(Descending: false, MemoPrefix: false, IsGuid: false, BareNativeType: NativeTypes.Long, UseIndexedPrefix: false) };
        var comparer = new SqlKeyComparer(null, specs, useCompositeIndexKeys: false);

        // 1,200 build rows + 1,200 probe rows with ~320-byte serialized frames each -> > 700 KiB total spilled (> 256 KiB per side)
        const int buildCount = 1200;
        const int probeCount = 1200;
        var buildRows = new MixedRow[buildCount];
        var probeRows = new MixedRow[probeCount];

        for (int i = 0; i < buildCount; i++)
        {
            int key = (i % 900) + 1; // keys 1..900 (300 duplicates for multi-match coverage)
            string padded = $"BUILD-{i:D5}-{new string((char)('A' + (i % 26)), 64)}";
            string? nullable = i % 3 == 0 ? null : $"OPT-B-{i:D4}";
            var dec = new DecimalValue(Scale: 4, Negative: (i & 1) != 0, High32: 0, Low64: (ulong)(100_000 + i * 17));
            buildRows[i] = new MixedRow(
                Key: key,
                LongVal: 10_000 + i,
                DoubleVal: (i * 0.125) - 50.5,
                CurrencyScaled: (i - 600) * 12_345L,
                DateOa: 45_000.0 + (i * 0.25),
                TextVal: padded,
                NullableTextVal: nullable,
                DecimalVal: dec);
        }

        for (int i = 0; i < probeCount; i++)
        {
            // Keys 1..900 match build; 901..1200 are unmatched (preserved on LEFT join!)
            int key = i + 1;
            string padded = $"PROBE-{i:D5}-{new string((char)('a' + (i % 26)), 64)}";
            string? nullable = i % 4 == 0 ? null : $"OPT-P-{i:D4}";
            var dec = new DecimalValue(Scale: 2, Negative: (i % 5) == 0, High32: 1, Low64: (ulong)(500_000 + i * 31));
            probeRows[i] = new MixedRow(
                Key: key,
                LongVal: 20_000 + i,
                DoubleVal: (i * 0.5) + 1.25,
                CurrencyScaled: i * 9_999L,
                DateOa: 46_000.0 + (i * 0.5),
                TextVal: padded,
                NullableTextVal: nullable,
                DecimalVal: dec);
        }

        List<string> Run(SqlExecutionBudget budget, ISqlTempStore? store, out bool didSpill, out long writeBytes, out long readBytes)
        {
            var results = new List<string>(2048);
            using var op = new GraceHashJoinOp(
                joinKind,
                comparer,
                keyCount: 1,
                buildPayloadCount: 7,
                probePayloadCount: 7,
                budget,
                store,
                partitionCount: 4);

            var keyBuf = new NativeVariant[1];
            for (int i = 0; i < buildRows.Length; i++)
            {
                keyBuf[0] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = buildRows[i].Key };
                NativeVariant[] payload = BuildMixedPayload(buildRows[i]);
                try
                {
                    Assert.True(op.TryAddBuildRow(keyBuf, payload, orderToken: i, provenanceHandle: (uint)i, out SqlFailure? bf), bf?.ToString());
                }
                finally
                {
                    ClearCells(payload);
                }
            }
            Assert.True(op.TryFinishBuild(out SqlFailure? fbf), fbf?.ToString());

            SqlFailure? Collect(GraceJoinMatch m)
            {
                results.Add(SnapshotPayload(m.HasLeft, m.LeftPayload) + " => " + SnapshotPayload(m.HasRight, m.RightPayload));
                return null;
            }

            for (int i = 0; i < probeRows.Length; i++)
            {
                keyBuf[0] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = probeRows[i].Key };
                NativeVariant[] payload = BuildMixedPayload(probeRows[i]);
                try
                {
                    Assert.True(op.TryProbeRow(keyBuf, payload, orderToken: i, provenanceHandle: (uint)i, Collect, out SqlFailure? pf), pf?.ToString());
                }
                finally
                {
                    ClearCells(payload);
                }
            }
            Assert.True(op.TryFinishProbe(Collect, out SqlFailure? fpf), fpf?.ToString());

            didSpill = op.DidSpill;
            writeBytes = op.SpillTempWriteBytes;
            readBytes = op.SpillTempReadBytes;
            return results;
        }

        // Resident baseline
        var residentBudget = new SqlExecutionBudget(32 * 1024 * 1024, 16 * 1024);
        List<string> resident = Run(residentBudget, store: null, out bool residentSpilled, out _, out _);
        Assert.False(residentSpilled);
        Assert.Equal(0, residentBudget.OrdinaryUsedBytes);
        Assert.NotEmpty(resident);

        // Spilled run with 64 KiB buffered PartitionStream; 4 partitions * ~92 KiB/partition -> multi-block spill!
        using var innerStore = new MemorySqlTempStore();
        using var countingStore = new CountingSqlTempStore(innerStore);
        var spillBudget = new SqlExecutionBudget(256 * 1024, 16 * 1024);
        List<string> spilled = Run(spillBudget, countingStore, out bool didSpill, out long spillWriteBytes, out long spillReadBytes);

        Assert.True(didSpill, "Expected GraceHashJoinOp to spill to 4 partitions.");
        Assert.True(spillWriteBytes > 256 * 1024, $"Expected > 256 KiB spilled writes, observed {spillWriteBytes} bytes.");
        Assert.True(spillReadBytes > 256 * 1024, $"Expected > 256 KiB spilled reads, observed {spillReadBytes} bytes.");
        Assert.Equal(spillWriteBytes, countingStore.TotalBytesWritten);
        Assert.Equal(spillReadBytes, countingStore.TotalBytesRead);
        Assert.Equal(innerStore.CreatedCount, innerStore.DeletedCount);
        Assert.Equal(0, spillBudget.OrdinaryUsedBytes);

        // Prove 64 KiB block batching: I/O call counts must be dramatically lower than total row count (2,400 rows)!
        int totalRows = buildCount + probeCount;
        Assert.True(
            countingStore.WriteCallCount < totalRows / 20,
            $"Expected buffered 64 KiB write batching (< {totalRows / 20} calls for {totalRows} rows), observed {countingStore.WriteCallCount} WriteAt calls.");
        Assert.True(
            countingStore.ReadCallCount < totalRows / 20,
            $"Expected buffered 64 KiB read batching (< {totalRows / 20} calls for {totalRows} rows), observed {countingStore.ReadCallCount} ReadAt calls.");
        Assert.True(countingStore.MaxWriteChunkBytes <= 64 * 1024);
        Assert.True(countingStore.MaxReadChunkBytes <= 64 * 1024);
        Assert.True(countingStore.MaxWriteChunkBytes >= 32 * 1024, $"Expected multi-row batched writes, max chunk was {countingStore.MaxWriteChunkBytes} bytes.");

        // Exact bag equality of every row and every mixed-type column value
        resident.Sort(StringComparer.Ordinal);
        spilled.Sort(StringComparer.Ordinal);
        Assert.Equal(resident, spilled);
    }

    [Theory]
    [InlineData(LogicalJoinKind.Inner)]
    [InlineData(LogicalJoinKind.Left)]
    public void GraceHashJoinOp_buffered_spill_handles_oversized_rows_over_64KiB_across_block_boundaries(LogicalJoinKind joinKind)
    {
        var specs = new[] { new SqlKeyColumnSpec(Descending: false, MemoPrefix: false, IsGuid: false, BareNativeType: NativeTypes.Long, UseIndexedPrefix: false) };
        var comparer = new SqlKeyComparer(null, specs, useCompositeIndexKeys: false);

        // Construct rows mixing normal rows with oversized > 64 KiB UTF-16 BSTR payloads (96 KiB and 140 KiB)
        // so both write-through flush and read-side partial-prefix-plus-oversized assembly are exercised!
        static string MakeOversizedText(string tag, int charLength)
        {
            char[] buf = new char[charLength];
            for (int i = 0; i < charLength; i++)
            {
                buf[i] = (char)('0' + ((i * 7 + tag.Length) % 62));
            }
            tag.CopyTo(0, buf, 0, Math.Min(tag.Length, charLength));
            tag.CopyTo(0, buf, charLength - tag.Length, tag.Length);
            return new string(buf);
        }

        string bigBuild1 = MakeOversizedText("BIG-B1-", 48_000);  // 96,000 BSTR bytes (> 64 KiB)
        string bigBuild2 = MakeOversizedText("BIG-B2-", 70_000);  // 140,000 BSTR bytes (> 128 KiB)
        string bigProbe1 = MakeOversizedText("BIG-P1-", 50_000);  // 100,000 BSTR bytes (> 64 KiB)
        string bigProbe2 = MakeOversizedText("BIG-P2-", 68_000);  // 136,000 BSTR bytes (> 128 KiB)

        var buildInput = new List<(int Key, string Text)>();
        for (int i = 1; i <= 40; i++)
        {
            string text = i switch
            {
                7 => bigBuild1,
                23 => bigBuild2,
                _ => $"small-build-{i:D3}-{new string('X', 200)}",
            };
            buildInput.Add((i, text));
        }

        var probeInput = new List<(int Key, string Text)>();
        for (int i = 1; i <= 45; i++)
        {
            string text = i switch
            {
                7 => bigProbe1,
                23 => bigProbe2,
                43 => bigProbe1, // unmatched oversized probe row for LEFT join!
                _ => $"small-probe-{i:D3}-{new string('Y', 200)}",
            };
            probeInput.Add((i, text));
        }

        using var innerStore = new MemorySqlTempStore();
        using var countingStore = new CountingSqlTempStore(innerStore);
        var tightBudget = new SqlExecutionBudget(300 * 1024, 16 * 1024);
        var matched = new Dictionary<int, (string LeftText, string? RightText)>();
        string bigBuild3 = MakeOversizedText("BIG-B3-", 80_000); // 160,000 BSTR bytes appended mid-spill!

        using (var op = new GraceHashJoinOp(
            joinKind,
            comparer,
            keyCount: 1,
            buildPayloadCount: 1,
            probePayloadCount: 1,
            tightBudget,
            countingStore,
            partitionCount: 4))
        {
            var keyBuf = new NativeVariant[1];
            var payBuf = new NativeVariant[1];
            for (int i = 0; i < buildInput.Count; i++)
            {
                keyBuf[0] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = buildInput[i].Key };
                payBuf[0] = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = Bstrs.FromBytes(MemoryMarshal.AsBytes(buildInput[i].Text.AsSpan())) };
                try
                {
                    Assert.True(op.TryAddBuildRow(keyBuf, payBuf, i, (uint)i, out SqlFailure? bf), bf?.ToString());
                }
                finally
                {
                    ClearCells(payBuf);
                }
            }
            // Add extra build rows so build size exceeds 300 KiB and spills, plus a post-spill oversized row at key 350!
            for (int i = 100; i < 400; i++)
            {
                string filler = i == 350 ? bigBuild3 : $"filler-build-{i:D4}-{new string('Z', 300)}";
                keyBuf[0] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = i };
                payBuf[0] = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = Bstrs.FromBytes(MemoryMarshal.AsBytes(filler.AsSpan())) };
                try
                {
                    Assert.True(op.TryAddBuildRow(keyBuf, payBuf, i, (uint)i, out SqlFailure? bf), bf?.ToString());
                }
                finally
                {
                    ClearCells(payBuf);
                }
            }
            Assert.True(op.TryFinishBuild(out SqlFailure? fbf), fbf?.ToString());

            SqlFailure? OnMatch(GraceJoinMatch m)
            {
                Assert.True(m.HasLeft);
                string leftText = Bstrs.Chars(m.LeftPayload[0].Pointer).ToString();
                string? rightText = m.HasRight ? Bstrs.Chars(m.RightPayload[0].Pointer).ToString() : null;
                matched[(int)m.LeftOrderToken] = (leftText, rightText);
                return null;
            }

            for (int i = 0; i < probeInput.Count; i++)
            {
                keyBuf[0] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = probeInput[i].Key };
                payBuf[0] = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = Bstrs.FromBytes(MemoryMarshal.AsBytes(probeInput[i].Text.AsSpan())) };
                try
                {
                    Assert.True(op.TryProbeRow(keyBuf, payBuf, orderToken: probeInput[i].Key, provenanceHandle: (uint)i, OnMatch, out SqlFailure? pf), pf?.ToString());
                }
                finally
                {
                    ClearCells(payBuf);
                }
            }
            // Probe key 350 to verify post-spill mid-buffer oversized build row round-trips intact!
            keyBuf[0] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 350 };
            payBuf[0] = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = Bstrs.FromBytes(MemoryMarshal.AsBytes("probe-350".AsSpan())) };
            try
            {
                Assert.True(op.TryProbeRow(keyBuf, payBuf, orderToken: 350, provenanceHandle: 350u, OnMatch, out SqlFailure? pf), pf?.ToString());
            }
            finally
            {
                ClearCells(payBuf);
            }
            Assert.True(op.TryFinishProbe(OnMatch, out SqlFailure? fpf), fpf?.ToString());

            Assert.True(op.DidSpill, "Expected oversized-row join to spill to partitions.");
            Assert.True(countingStore.MaxWriteChunkBytes > 64 * 1024, $"Expected oversized write chunk > 64 KiB, observed {countingStore.MaxWriteChunkBytes}.");
        }

        Assert.Equal(innerStore.CreatedCount, innerStore.DeletedCount);
        Assert.Equal(0, tightBudget.OrdinaryUsedBytes);

        // Verify exact oversized payloads round-tripped byte-for-byte!
        Assert.True(matched.TryGetValue(7, out var row7));
        Assert.Equal(bigProbe1, row7.LeftText);
        Assert.Equal(bigBuild1, row7.RightText);

        Assert.True(matched.TryGetValue(23, out var row23));
        Assert.Equal(bigProbe2, row23.LeftText);
        Assert.Equal(bigBuild2, row23.RightText);

        Assert.True(matched.TryGetValue(350, out var row350));
        Assert.Equal("probe-350", row350.LeftText);
        Assert.Equal(bigBuild3, row350.RightText);

        // Verify surrounding normal rows before & after oversized records
        Assert.True(matched.TryGetValue(6, out var row6));
        Assert.Equal(probeInput[5].Text, row6.LeftText);
        Assert.Equal(buildInput[5].Text, row6.RightText);

        Assert.True(matched.TryGetValue(24, out var row24));
        Assert.Equal(probeInput[23].Text, row24.LeftText);
        Assert.Equal(buildInput[23].Text, row24.RightText);

        if (joinKind == LogicalJoinKind.Inner)
        {
            Assert.Equal(41, matched.Count);
            Assert.False(matched.ContainsKey(43));
        }
        else
        {
            Assert.Equal(46, matched.Count);
            Assert.True(matched.TryGetValue(43, out var row43));
            Assert.Equal(bigProbe1, row43.LeftText);
            Assert.Null(row43.RightText);
        }
    }

    [Fact]
    public void GraceHashJoinOp_buffered_spill_cleans_up_deterministically_on_early_dispose_failure_and_callback_exception()
    {
        var specs = new[] { new SqlKeyColumnSpec(Descending: false, MemoPrefix: false, IsGuid: false, BareNativeType: NativeTypes.Long, UseIndexedPrefix: false) };
        var comparer = new SqlKeyComparer(null, specs, useCompositeIndexKeys: false);

        // 1. Early dispose mid-build while buffered writes are still pending in pooled 64 KiB write buffers!
        {
            using var store = new MemorySqlTempStore();
            var budget = new SqlExecutionBudget(1024, 16 * 1024);
            using (var op = new GraceHashJoinOp(LogicalJoinKind.Inner, comparer, 1, 1, 1, budget, store, partitionCount: 4))
            {
                var k = new NativeVariant[1];
                var p = new NativeVariant[1];
                for (int i = 0; i < 60; i++)
                {
                    k[0] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = i };
                    p[0] = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = Bstrs.FromBytes(MemoryMarshal.AsBytes($"early-{i:D4}".AsSpan())) };
                    try
                    {
                        Assert.True(op.TryAddBuildRow(k, p, i, (uint)i, out SqlFailure? bf), bf?.ToString());
                    }
                    finally
                    {
                        ClearCells(p);
                    }
                }
                Assert.True(op.DidSpill);
                // Dispose without ever calling TryFinishBuild / TryProbeRow / TryFinishProbe!
            }
            Assert.Equal(store.CreatedCount, store.DeletedCount);
            Assert.Equal(0, budget.OrdinaryUsedBytes);
        }

        // 2. Callback throws an exception mid-spilled-partition read with BSTR payloads: buffers, variants, leases, and files all clean up!
        {
            using var store = new MemorySqlTempStore();
            var budget = new SqlExecutionBudget(1024, 16 * 1024);
            using (var op = new GraceHashJoinOp(LogicalJoinKind.Inner, comparer, 1, 1, 1, budget, store, partitionCount: 4))
            {
                var k = new NativeVariant[1];
                var p = new NativeVariant[1];
                for (int i = 0; i < 80; i++)
                {
                    k[0] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = i };
                    p[0] = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = Bstrs.FromBytes(MemoryMarshal.AsBytes($"build-throw-{i:D4}".AsSpan())) };
                    try
                    {
                        Assert.True(op.TryAddBuildRow(k, p, i, (uint)i, out SqlFailure? bf), bf?.ToString());
                    }
                    finally
                    {
                        ClearCells(p);
                    }
                }
                Assert.True(op.TryFinishBuild(out SqlFailure? fbf), fbf?.ToString());

                for (int i = 0; i < 80; i++)
                {
                    k[0] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = i };
                    p[0] = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = Bstrs.FromBytes(MemoryMarshal.AsBytes($"probe-throw-{i:D4}".AsSpan())) };
                    try
                    {
                        Assert.True(op.TryProbeRow(k, p, i, (uint)i, _ => null, out SqlFailure? pf), pf?.ToString());
                    }
                    finally
                    {
                        ClearCells(p);
                    }
                }

                int seen = 0;
                Assert.Throws<InvalidOperationException>(() =>
                {
                    op.TryFinishProbe(m =>
                    {
                        seen++;
                        if (seen == 5)
                        {
                            throw new InvalidOperationException("Simulated mid-spill consumer failure.");
                        }
                        return null;
                    }, out _);
                });
                Assert.Equal(5, seen);
            }
            Assert.Equal(store.CreatedCount, store.DeletedCount);
            Assert.Equal(0, budget.OrdinaryUsedBytes);
        }

        // 3. Callback returns a SqlFailure mid-spilled-partition read: clean false return + full cleanup!
        {
            using var store = new MemorySqlTempStore();
            var budget = new SqlExecutionBudget(1024, 16 * 1024);
            using (var op = new GraceHashJoinOp(LogicalJoinKind.Inner, comparer, 1, 1, 1, budget, store, partitionCount: 4))
            {
                var k = new NativeVariant[1];
                var p = new NativeVariant[1];
                for (int i = 0; i < 60; i++)
                {
                    k[0] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = i };
                    p[0] = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = Bstrs.FromBytes(MemoryMarshal.AsBytes($"fail-b-{i:D4}".AsSpan())) };
                    try
                    {
                        Assert.True(op.TryAddBuildRow(k, p, i, (uint)i, out SqlFailure? bf), bf?.ToString());
                    }
                    finally
                    {
                        ClearCells(p);
                    }
                }
                Assert.True(op.TryFinishBuild(out _));
                for (int i = 0; i < 60; i++)
                {
                    k[0] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = i };
                    p[0] = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = Bstrs.FromBytes(MemoryMarshal.AsBytes($"fail-p-{i:D4}".AsSpan())) };
                    try
                    {
                        Assert.True(op.TryProbeRow(k, p, i, (uint)i, _ => null, out _));
                    }
                    finally
                    {
                        ClearCells(p);
                    }
                }

                SqlFailure expected = SqlFailure.Open(SqlPhase.Open, "Test.ConsumerStop", "stopped after 3 rows");
                int seen = 0;
                bool ok = op.TryFinishProbe(_ => ++seen == 3 ? expected : null, out SqlFailure? actual);
                Assert.False(ok);
                Assert.Equal(expected, actual);
                Assert.Equal(3, seen);
            }
            Assert.Equal(store.CreatedCount, store.DeletedCount);
            Assert.Equal(0, budget.OrdinaryUsedBytes);
        }
    }

    [Fact]
    public void TempRecordCodec_span_and_buffer_writer_overloads_match_legacy_framing_and_handle_buffer_too_small()
    {
        using OwnedVariant k1 = OwnedVariant.FromInt32(42);
        using OwnedVariant k2 = OwnedVariant.FromText("Key\0Text");
        using OwnedVariant p1 = OwnedVariant.FromDouble(-3.141592653589793);
        using OwnedVariant p2 = OwnedVariant.FromCurrency(9876543210L);
        using OwnedVariant p3 = OwnedVariant.FromDate(45678.5);
        using OwnedVariant p4 = OwnedVariant.Null();
        using OwnedVariant p5 = OwnedVariant.FromDecimal(new DecimalValue(6, Negative: true, 0x00000002u, 0x0000000012345678UL));

        NativeVariant[] keys = [*k1.Pointer, *k2.Pointer];
        NativeVariant[] payload = [*p1.Pointer, *p2.Pointer, *p3.Pointer, *p4.Pointer, *p5.Pointer];
        NativeVariant[] combined = [.. keys, .. payload];

        // Legacy List<byte> baseline
        Assert.True(TempRecordCodec.TryEncode(combined, 1234L, 56u, 0x4748_4A31u, 0u, out byte[] legacyBytes, out SqlFailure? legFail), legFail?.ToString());

        // Measure exact length without allocations
        Assert.True(TempRecordCodec.TryMeasureEncodedLength(keys, payload, out int measured, out SqlFailure? measFail), measFail?.ToString());
        Assert.Equal(legacyBytes.Length, measured);

        // Buffer-too-small contract: 1 byte short -> returns false, bufferTooSmall=true, failure=null, bytesWritten=exact length
        byte[] tooSmallBuf = new byte[measured - 1];
        bool okSmall = TempRecordCodec.TryEncode(
            keys, payload, 1234L, 56u, 0x4748_4A31u, 0u,
            tooSmallBuf,
            out int needed,
            out bool bufferTooSmall,
            out SqlFailure? smallFail);
        Assert.False(okSmall);
        Assert.True(bufferTooSmall);
        Assert.Null(smallFail);
        Assert.Equal(measured, needed);

        // Direct two-span encode into exact Span<byte>
        byte[] spanBuf = new byte[measured];
        Assert.True(TempRecordCodec.TryEncode(
            keys, payload, 1234L, 56u, 0x4748_4A31u, 0u,
            spanBuf,
            out int spanWritten,
            out bool spanTooSmall,
            out SqlFailure? spanFail), spanFail?.ToString());
        Assert.False(spanTooSmall);
        Assert.Equal(measured, spanWritten);
        Assert.Equal(legacyBytes, spanBuf);

        // IBufferWriter<byte> overload
        var writer = new ArrayBufferWriter<byte>(measured);
        Assert.True(TempRecordCodec.TryEncode(
            keys, payload, 1234L, 56u, 0x4748_4A31u, 0u,
            writer,
            out int writerWritten,
            out SqlFailure? writerFail), writerFail?.ToString());
        Assert.Equal(measured, writerWritten);
        Assert.Equal(legacyBytes, writer.WrittenSpan.ToArray());

        // Reusable two-span decode (zero per-row NativeVariant[] allocation)
        var decodedKeys = new NativeVariant[keys.Length];
        var decodedPayload = new NativeVariant[payload.Length];
        try
        {
            Assert.True(TempRecordCodec.TryDecode(
                spanBuf,
                decodedKeys,
                decodedPayload,
                out TempRecordHeader hdr,
                out int consumed,
                out SqlFailure? decFail,
                expectedKeyDescriptorId: 0x4748_4A31u), decFail?.ToString());
            Assert.Equal(measured, consumed);
            Assert.Equal(1234L, hdr.OrderToken);
            Assert.Equal(56u, hdr.ProvenanceHandle);
            Assert.Equal(42, (int)decodedKeys[0].Int64);
            Assert.Equal("Key\0Text", Bstrs.Chars(decodedKeys[1].Pointer).ToString());
            Assert.Equal(-3.141592653589793, decodedPayload[0].Double);
            Assert.Equal(9876543210L, decodedPayload[1].Int64);
            Assert.Equal(45678.5, decodedPayload[2].Double);
            Assert.Equal((ushort)VarType.Null, decodedPayload[3].Vt);
            DecimalValue decOut = OwnedVariant.ReadDecimal(decodedPayload[4]);
            Assert.Equal(new DecimalValue(6, Negative: true, 0x00000002u, 0x0000000012345678UL), decOut);
        }
        finally
        {
            ClearCells(decodedKeys);
            ClearCells(decodedPayload);
        }

        // Single-span destination too small fails cleanly before decoding
        var shortDest = new NativeVariant[3];
        Assert.False(TempRecordCodec.TryDecode(
            spanBuf,
            shortDest,
            out _,
            out int shortCells,
            out int shortConsumed,
            out SqlFailure? shortFail));
        Assert.Equal(0, shortCells);
        Assert.Equal(0, shortConsumed);
        Assert.NotNull(shortFail);
        Assert.Equal("TempWork.DecodeDestinationTooSmall", shortFail!.FailureCode);
    }
}
