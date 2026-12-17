using System.Buffers.Binary;
using System.Text;

namespace CalcDb.Format.Tests;

/// <summary>
/// Wave 123 Track 2 regression tests for <c>BUG-CRB-081</c> and <c>BUG-CRB-089</c> format-layer contracts:
/// <list type="bullet">
/// <item><see cref="TableDefEncoder.RequiredPageCount"/> and <see cref="TableDefEncoder.EncodePages"/> agreement
/// across all multi-page continuation boundary crash bands (<c>[8177..8184]</c>, <c>[12265..12272]</c>).</item>
/// <item><see cref="MapDeclaration.ReferenceLocation"/> returning <see langword="null"/> for sparse 0-pointer blocks.</item>
/// <item><see cref="ExtendedDateTimeCodec.TryDecode"/> rejecting <c>24:00:00</c> for days below <see cref="ExtendedDateTimeValue.MaxDays"/>
/// while admitting <c>9999-12-31 24:00:00.0000000</c> (<c>evidence/r-q-fmt-sort/dt2-ticks-accdb</c>).</item>
/// <item><see cref="TableDefinition.FindColumn"/> exact-first, ordinal case-insensitive lookup.</item>
/// </list>
/// </summary>
public sealed class Wave123FormatTableDefMapDt2Tests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    [Fact]
    public void TableDefEncoder_RequiredPageCount_agrees_with_EncodePages_across_all_crash_band_lengths()
    {
        // II-04 §1.2, evidence/r-q-fmt-sort/wide-accdb, BUG-CRB-081:
        // Final continuation page free count = PageSize - 2 * ContinuationDataOffset - finalSliceLen.
        int pageSize = D.PageSize; // 4096
        int contOff = D.TableDef.ContinuationDataOffset; // 8
        int chunkCap = pageSize - contOff; // 4088
        int finalCap = chunkCap - contOff; // 4080

        // Exhaustively verify RequiredPageCount against EncodePages's slicing invariant for every stream length 1..20_000.
        for (int len = 1; len <= 20_000; len++)
        {
            int pages = TableDefEncoder.RequiredPageCount(len, D);
            if (len <= chunkCap)
            {
                Assert.Equal(1, pages);
            }
            else
            {
                Assert.True(pages >= 2);
                int offset = pageSize;
                for (int i = 1; i < pages; i++)
                {
                    int sliceLen = Math.Min(chunkCap, Math.Max(0, len - offset));
                    offset += sliceLen;
                    if (i == pages - 1)
                    {
                        Assert.Equal(len, Math.Min(len, offset));
                        Assert.True(sliceLen <= finalCap, $"len={len} pages={pages} finalSlice={sliceLen} > finalCap={finalCap}");
                    }
                }
            }
        }

        // Exact boundary transitions around 4088/4089, 8176/8177/8184/8185, 12264/12265/12272/12273.
        Assert.Equal(1, TableDefEncoder.RequiredPageCount(4088, D));
        Assert.Equal(2, TableDefEncoder.RequiredPageCount(4089, D));
        Assert.Equal(2, TableDefEncoder.RequiredPageCount(4096, D));
        Assert.Equal(2, TableDefEncoder.RequiredPageCount(8176, D));
        Assert.Equal(3, TableDefEncoder.RequiredPageCount(8177, D));
        Assert.Equal(3, TableDefEncoder.RequiredPageCount(8184, D));
        Assert.Equal(3, TableDefEncoder.RequiredPageCount(8185, D));
        Assert.Equal(3, TableDefEncoder.RequiredPageCount(12264, D));
        Assert.Equal(4, TableDefEncoder.RequiredPageCount(12265, D));
        Assert.Equal(4, TableDefEncoder.RequiredPageCount(12272, D));
        Assert.Equal(4, TableDefEncoder.RequiredPageCount(12273, D));

        // Round-trip real TableDefSpec streams hitting exact byte lengths in and adjacent to both crash bands.
        // Note: every column adds 25 + 2 + 2*nameChars bytes, so choosing column count + name lengths hits any target length.
        int[] targets = [4088, 4089, 4096, 8176, 8177, 8180, 8184, 8185, 12264, 12265, 12268, 12272, 12273];
        foreach (int targetLen in targets)
        {
            TableDefSpec spec = BuildTableDefSpecOfExactLength(targetLen);
            Assert.Equal(targetLen, TableDefEncoder.EncodedLength(spec, D));

            int pageCount = TableDefEncoder.RequiredPageCount(targetLen, D);
            byte[][] bufs = [.. Enumerable.Range(0, pageCount).Select(_ => new byte[pageSize])];
            uint[] pageNums = [.. Enumerable.Range(20, pageCount).Select(p => (uint)p)];

            int written = TableDefEncoder.EncodePages(bufs, pageNums, spec, D);
            Assert.Equal(targetLen, written);

            if (pageCount > 1)
            {
                for (int i = 0; i < pageCount - 1; i++)
                {
                    Assert.Equal(0, BinaryPrimitives.ReadUInt16LittleEndian(bufs[i].AsSpan(2)));
                    Assert.Equal(pageNums[i + 1], BinaryPrimitives.ReadUInt32LittleEndian(bufs[i].AsSpan(4)));
                }
                Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(bufs[^1].AsSpan(4)));
                ushort lastFree = BinaryPrimitives.ReadUInt16LittleEndian(bufs[^1].AsSpan(2));
                Assert.InRange(lastFree, (ushort)0, (ushort)finalCap);
            }

            Dictionary<uint, byte[]> pageMap = pageNums.Zip(bufs).ToDictionary(x => x.First, x => x.Second);
            TableDefSegmentView? view = TableDefSegmentView.Open(
                pageNums[0],
                p => pageMap.TryGetValue(p, out byte[]? b) ? b : null,
                D,
                pageCount,
                out string? viewErr);
            Assert.Null(viewErr);
            Assert.NotNull(view);

            TableDefinition? decoded = TableDefDecoder.Decode(view!, pageNums[0], D, out string? decErr);
            Assert.Null(decErr);
            Assert.NotNull(decoded);
            Assert.Equal(spec.Columns.Count, decoded!.Columns.Count);
            Assert.Equal(spec.Columns[^1].Name, decoded.Columns[^1].Name);
        }
    }

    [Fact]
    public void MapDeclaration_ReferenceLocation_returns_null_for_sparse_zero_bitmap_pointer()
    {
        // II-03 §1.4, BUG-CRB-081: sparse 0-pointer blocks must return null, never a Page-0 byte offset.
        MapRules m = D.Map;
        byte[] raw = new byte[m.ReferencePointersOffset + (4 * m.ReferencePointerBytes)];
        m.Type.Write(raw, 1);
        BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(m.ReferencePointersOffset + 0, 4), 0u);  // block 0 sparse
        BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(m.ReferencePointersOffset + 4, 4), 40u); // block 1 -> page 40
        BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(m.ReferencePointersOffset + 8, 4), 0u);  // block 2 sparse
        BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(m.ReferencePointersOffset + 12, 4), 90u); // block 3 -> page 90

        MapDeclaration? decl = MapDeclaration.Decode(raw, D, out string? fail);
        Assert.Null(fail);
        Assert.NotNull(decl);
        Assert.False(decl!.IsInline);

        uint perBitmap = (uint)((D.PageSize - m.BitmapPageBodyOffset) * 8); // 32736
        Assert.Null(decl.ReferenceLocation(0, D));
        Assert.Null(decl.ReferenceLocation(17, D));
        Assert.Null(decl.ReferenceLocation(perBitmap - 1, D));

        Assert.Equal((40u, (40L * D.PageSize) + m.BitmapPageBodyOffset + (17 / 8), (byte)(1 << (17 % 8))), decl.ReferenceLocation(perBitmap + 17, D));

        Assert.Null(decl.ReferenceLocation(2 * perBitmap, D));
        Assert.Null(decl.ReferenceLocation((2 * perBitmap) + 100, D));

        Assert.Equal((90u, (90L * D.PageSize) + m.BitmapPageBodyOffset + (700 / 8), (byte)(1 << (700 % 8))), decl.ReferenceLocation((3 * perBitmap) + 700, D));
        Assert.Null(decl.ReferenceLocation(4 * perBitmap, D));
    }

    [Theory]
    [InlineData("0000000000000000000:0000000864000000000:7\0")] // 0001-01-01 24:00:00 (scale 7)
    [InlineData("0000000000000739679:0000000864000000000:7\0")] // 2026-03-05 24:00:00 (scale 7)
    [InlineData("0000000000000739679:0000000000000086400:0\0")] // 2026-03-05 24:00:00 (scale 0)
    [InlineData("0000000000000739679:0000000000086400000:3\0")] // 2026-03-05 24:00:00 (scale 3)
    [InlineData("0000000000003652057:0000000864000000000:7\0")] // 9999-12-30 (MaxDays-1) 24:00:00 (scale 7)
    [InlineData("000000003652057:0000000864000000000:7\0\0\0\0\0")] // 9999-12-30 DAO 15-digit 24:00:00
    public void ExtendedDateTimeCodec_TryDecode_rejects_24_00_00_when_days_below_MaxDays(string ascii42)
    {
        // evidence/r-q-fmt-sort/dt2-ticks-accdb, BUG-CRB-081: 24:00:00 is valid only at MaxDays (9999-12-31).
        byte[] payload = Encoding.ASCII.GetBytes(ascii42);
        Assert.Equal(ExtendedDateTimeCodec.PayloadBytes, payload.Length);
        Assert.False(ExtendedDateTimeCodec.TryDecode(payload, out _));
    }

    [Theory]
    [InlineData("0000000000003652058:0000000864000000000:7\0", 3_652_058L, ExtendedDateTimeValue.TicksPerDay, "12/31/9999 24:00:00.0000000")]
    [InlineData("000000003652058:0000000864000000000:7\0\0\0\0\0", 3_652_058L, ExtendedDateTimeValue.TicksPerDay, "12/31/9999 24:00:00.0000000")]
    [InlineData("0000000000003652058:0000000000000086400:0\0", 3_652_058L, ExtendedDateTimeValue.TicksPerDay, "12/31/9999 24:00:00.0000000")]
    [InlineData("0000000000003652057:0000000863999999999:7\0", 3_652_057L, ExtendedDateTimeValue.TicksPerDay - 1, "12/30/9999 23:59:59.9999999")]
    public void ExtendedDateTimeCodec_TryDecode_admits_9999_12_31_24_00_00_and_23_59_59_below_MaxDays(
        string ascii42,
        long expectedDays,
        long expectedTicks,
        string expectedDao)
    {
        // evidence/r-q-fmt-sort/dt2-ticks-accdb: 9999-12-31 24:00:00.0000000 is the unique valid TicksPerDay boundary.
        byte[] payload = Encoding.ASCII.GetBytes(ascii42);
        Assert.Equal(ExtendedDateTimeCodec.PayloadBytes, payload.Length);
        Assert.True(ExtendedDateTimeCodec.TryDecode(payload, out ExtendedDateTimeValue value));
        Assert.Equal(expectedDays, value.Days);
        Assert.Equal(expectedTicks, value.Ticks100ns);
        Assert.Equal(expectedDao, value.FormatDao());
    }

    [Fact]
    public void TableDefinition_FindColumn_prefers_exact_match_and_falls_back_case_insensitively()
    {
        // BUG-CRB-089: case-insensitive lookup while preserving exact match for non-ASCII distinct pairs (b3dde04c73.a1).
        ColumnDescriptor MakeCol(int ord, string name) => new()
        {
            Ordinal = ord,
            Name = name,
            TypeCode = NativeTypes.Long,
            PhysicalNumber = ord,
            VariableIndex = 0,
            ColumnId = ord,
            TypeInfo = 0,
            Flags = 1,
            ExtendedFlags = 0,
            FixedOffset = ord * 4,
            Length = 4,
            IsFixed = true,
        };

        var table = new TableDefinition
        {
            FirstPage = 10,
            Segments = [],
            RowCount = 0,
            AutoNumber = 0,
            TableType = 0x4E,
            MaxColumns = 4,
            VariableColumns = 0,
            ColumnCount = 4,
            LogicalIndexCount = 0,
            RealIndexCount = 0,
            OwnedMap = default,
            FreeMap = default,
            Columns = [MakeCol(0, "ID"), MakeCol(1, "CustomerName"), MakeCol(2, "\u0192"), MakeCol(3, "\u0191")],
        };

        Assert.Equal(0, table.FindColumn("ID")?.Ordinal);
        Assert.Equal(0, table.FindColumn("id")?.Ordinal);
        Assert.Equal(1, table.FindColumn("customername")?.Ordinal);
        Assert.Equal(1, table.FindColumn("CUSTOMERNAME")?.Ordinal);
        Assert.Equal(2, table.FindColumn("\u0192")?.Ordinal);
        Assert.Equal(3, table.FindColumn("\u0191")?.Ordinal);
        Assert.Null(table.FindColumn("Missing"));
    }

    private static TableDefSpec BuildTableDefSpecOfExactLength(int targetLen)
    {
        // Header + terminator = RealIndexRecordsOffset (63) + 2 = 65 bytes.
        // Each column adds BlockBytes (25) + NameLengthBytes (2) + 2 * nameChars = 27 + 2 * nameChars bytes.
        // Because 27 is odd, choosing colCount with (targetLen - 65 - 27*colCount) even and >= 2*colCount*4
        // allows distributing UTF-16 characters across columns to hit ANY exact targetLen.
        int baseLen = D.TableDef.RealIndexRecordsOffset + 2; // 65
        int colCount = -1;
        int totalChars = -1;
        for (int n = 1; n <= 255; n++)
        {
            int rem = targetLen - baseLen - (27 * n);
            if (rem < 0 || (rem & 1) != 0)
            {
                continue;
            }
            int chars = rem / 2;
            // Need at least 5 chars per column for unique names ("C0000") and at most 64 chars (128 UTF-16 bytes).
            if (chars >= n * 5 && chars <= n * 64)
            {
                colCount = n;
                totalChars = chars;
                break;
            }
        }
        Assert.True(colCount > 0, $"Could not solve column count for targetLen={targetLen}");

        int baseChars = totalChars / colCount;
        int extra = totalChars % colCount;
        var columns = new List<ColumnSpec>(colCount);
        for (int i = 0; i < colCount; i++)
        {
            int lenChars = baseChars + (i < extra ? 1 : 0);
            string prefix = $"C{i:D3}_";
            string name = prefix + new string('a', lenChars - prefix.Length);
            columns.Add(new ColumnSpec(name, NativeTypes.Long, (ushort)i, 0, (ushort)i, 0, 1, 0, (ushort)(i * 4), 4));
        }
        return new TableDefSpec(
            0x4E,
            0,
            0,
            (ushort)colCount,
            0,
            RowLocator.Decode(Convert.FromHexString("00010000")),
            RowLocator.Decode(Convert.FromHexString("00020000")),
            columns,
            [],
            [],
            []);
    }
}
