using System.Buffers.Binary;
using System.Text;

namespace CalcDb.Format;

/// <summary>Column specification for <see cref="TableDefEncoder.Encode"/>.</summary>
public sealed record ColumnSpec(
    string Name,
    byte TypeCode,
    ushort PhysicalNumber,
    ushort VariableIndex,
    ushort ColumnId,
    uint TypeInfo,
    byte Flags,
    byte ExtendedFlags,
    ushort FixedOffset,
    ushort Length);

/// <summary>Physical index specification for <see cref="TableDefEncoder.Encode"/>.</summary>
public sealed record PhysicalIndexSpec(
    IReadOnlyList<IndexColumn> Columns,
    RowLocator OwnedMap,
    uint RootPage,
    byte Flags,
    uint EntryCount = 0,
    uint UniqueEntryCount = 0,
    byte ExtendedFlags = 0);

/// <summary>Logical index specification for <see cref="TableDefEncoder.Encode"/> (bytes [21..23) default to 0x04/0x04 on non-FK indexes; FK indexes write 0x00/0x00 or 0x00/0x01 for ON DELETE CASCADE; evidence/r-q34-ddl-sweep/fk-*).</summary>
public sealed record LogicalIndexSpec(
    string Name,
    uint LogicalNumber,
    uint PhysicalNumber,
    byte IndexType,
    byte RelatedTableType = 0,
    uint RelatedIndex = 0xFFFFFFFFu,
    uint RelatedTable = 0,
    byte UpdateAction = 0x04,
    byte DeleteAction = 0x04);

/// <summary>Trailing LVAL (Memo/OLE) column usage-map entry in a TableDef stream.</summary>
public sealed record LvalColumnMapSpec(ushort PhysicalNumber, RowLocator OwnedMap, RowLocator FreeMap);

/// <summary>
/// Complete single-page TableDef specification for <see cref="TableDefEncoder.Encode"/>.
/// <paramref name="AutoNumber"/> (<c>[20..24)</c>, int32LE) holds <c>seed - increment</c> (last-issued value before the first insert)
/// and <paramref name="AutoNumberIncrement"/> (<c>[24..28)</c>, int32LE) holds the signed increment (default 1;
/// <c>evidence/r-q21-ddl-types/col-counter*</c>).
/// </summary>
public sealed record TableDefSpec(
    byte TableType,
    uint RowCount,
    uint AutoNumber,
    ushort MaxColumns,
    ushort VariableColumns,
    RowLocator OwnedMap,
    RowLocator FreeMap,
    IReadOnlyList<ColumnSpec> Columns,
    IReadOnlyList<PhysicalIndexSpec> PhysicalIndexes,
    IReadOnlyList<LogicalIndexSpec> LogicalIndexes,
    IReadOnlyList<LvalColumnMapSpec> LvalColumnMaps,
    int AutoNumberIncrement = 1,
    uint ComplexAutoNumber = 0);

/// <summary>
/// Single-page TableDef emitter (II-04 §§1.2–1.3, II-05 §§1.1–1.3, W-07/new-database-image). Writes every defined field
/// through <see cref="FormatDescriptor"/> rules and explicitly names the unconfirmed ACE TableDef markers.
/// </summary>
public static class TableDefEncoder
{
    /// <summary>
    /// Unconfirmed ACE 2007 constant <c>0x00000659</c> observed at TableDef header <c>[12..16)</c>, every 25-byte
    /// column block <c>[1..5)</c>, and every 28-byte logical index block <c>[0..4)</c>.
    /// </summary>
    public const uint UnconfirmedTableDefMarker = 0x00000659u;

    /// <summary>Unconfirmed ACE 2007 constant <c>0x00000783</c> observed at every 52-byte physical index block <c>[0..4)</c>.</summary>
    public const uint UnconfirmedPhysicalIndexMarker = 0x00000783u;

    /// <summary>Two-byte TableDef stream terminator (<c>FF FF</c>) after trailing LVAL column maps.</summary>
    public const ushort StreamTerminator = 0xFFFF;

    /// <summary>Encode a single-page TableDef into <paramref name="page"/> and return its definition length.</summary>
    public static int Encode(Span<byte> page, TableDefSpec spec, FormatDescriptor d)
    {
        if (page.Length != d.PageSize)
        {
            throw new ArgumentException($"TableDef page must be {d.PageSize} bytes, got {page.Length}.", nameof(page));
        }
        TableDefRules t = d.TableDef;
        int totalLength = EncodedLength(spec, d);
        if (totalLength > d.PageSize - t.ContinuationDataOffset)
        {
            throw new InvalidOperationException($"TableDef stream of {totalLength} bytes does not fit on a single {d.PageSize}-byte page.");
        }

        page.Clear();
        int pos = EncodeStream(page, spec, d);
        t.DefinitionLength.Write(page, (ulong)pos);
        BinaryPrimitives.WriteUInt16LittleEndian(page[2..], (ushort)(d.PageSize - t.ContinuationDataOffset - pos));
        return pos;
    }

    /// <summary>Exact logical stream byte length (header through trailing FF FF) of <paramref name="spec"/>.</summary>
    public static int EncodedLength(TableDefSpec spec, FormatDescriptor d)
    {
        TableDefRules t = d.TableDef;
        int pos = t.RealIndexRecordsOffset
            + (spec.PhysicalIndexes.Count * t.RealIndexRecordBytes)
            + (spec.Columns.Count * d.Column.BlockBytes)
            + (spec.PhysicalIndexes.Count * d.IndexDescriptor.PhysicalBlockBytes)
            + (spec.LogicalIndexes.Count * d.IndexDescriptor.LogicalBlockBytes)
            + (spec.LvalColumnMaps.Count * 10)
            + 2;
        foreach (ColumnSpec col in spec.Columns)
        {
            pos += t.NameLengthBytes + Encoding.Unicode.GetByteCount(col.Name);
        }
        foreach (LogicalIndexSpec log in spec.LogicalIndexes)
        {
            pos += t.NameLengthBytes + Encoding.Unicode.GetByteCount(log.Name);
        }
        return pos;
    }

    /// <summary>
    /// Number of pages required to store a TableDef logical stream of <paramref name="streamLength"/> bytes
    /// (II-04 §1.2; evidence/r-q-fmt-sort/wide-accdb, r-fmt-1-accdb-wide). Returns 1 for single-page definitions
    /// fitting within <c>PageSize - ContinuationDataOffset</c>; otherwise page 0 holds <c>PageSize</c> logical bytes,
    /// each non-final continuation page holds <c>PageSize - ContinuationDataOffset</c> logical bytes, and the final
    /// continuation page holds at most <c>PageSize - 2 * ContinuationDataOffset</c> logical bytes so its free count
    /// stays non-negative (BUG-CRB-081).
    /// </summary>
    public static int RequiredPageCount(int streamLength, FormatDescriptor d)
    {
        TableDefRules t = d.TableDef;
        int chunkCap = d.PageSize - t.ContinuationDataOffset;
        if (streamLength <= chunkCap)
        {
            return 1;
        }
        int remaining = Math.Max(0, streamLength - d.PageSize);
        return 1 + Math.Max(1, (remaining + t.ContinuationDataOffset + chunkCap - 1) / chunkCap);
    }

    /// <summary>
    /// Encode a single- or multi-page TableDef across <paramref name="pages"/> with next-page links from
    /// <paramref name="pageNumbers"/> and return the total logical definition length (evidence/r-fmt-1-accdb-wide
    /// pages 42->46->45: non-final pages have free=0; final continuation page has
    /// free = PageSize - 2 * ContinuationDataOffset - payloadSlice).
    /// </summary>
    public static int EncodePages(IReadOnlyList<byte[]> pages, IReadOnlyList<uint> pageNumbers, TableDefSpec spec, FormatDescriptor d)
    {
        if (pages.Count == 0 || pages.Count != pageNumbers.Count)
        {
            throw new ArgumentException("Page buffer and page number counts must match and be non-zero.");
        }
        TableDefRules t = d.TableDef;
        int totalLength = EncodedLength(spec, d);
        if (pages.Count == 1)
        {
            Encode(pages[0], spec, d);
            return totalLength;
        }

        int expectedPages = RequiredPageCount(totalLength, d);
        if (pages.Count != expectedPages)
        {
            throw new ArgumentException($"Expected {expectedPages} pages for {totalLength}-byte TableDef, got {pages.Count}.", nameof(pages));
        }
        foreach (byte[] p in pages)
        {
            if (p.Length != d.PageSize)
            {
                throw new ArgumentException($"TableDef page must be {d.PageSize} bytes, got {p.Length}.", nameof(pages));
            }
        }

        byte[] stream = new byte[Math.Max(d.PageSize, totalLength)];
        int written = EncodeStream(stream, spec, d);
        t.DefinitionLength.Write(stream, (ulong)written);

        // Page 0 carries [0..PageSize) of the logical stream, free=0, NextPage=pageNumbers[1].
        stream.AsSpan(0, d.PageSize).CopyTo(pages[0]);
        BinaryPrimitives.WriteUInt16LittleEndian(pages[0].AsSpan(2), 0);
        t.NextPage.Write(pages[0], pageNumbers[1]);

        int chunkCap = d.PageSize - t.ContinuationDataOffset;
        int offset = d.PageSize;
        for (int i = 1; i < pages.Count; i++)
        {
            byte[] page = pages[i];
            Array.Clear(page);
            d.DataPage.Kind.Write(page, 0x02);
            page[1] = 0x01;
            int sliceLen = Math.Min(chunkCap, Math.Max(0, written - offset));
            if (sliceLen > 0)
            {
                stream.AsSpan(offset, sliceLen).CopyTo(page.AsSpan(t.ContinuationDataOffset, sliceLen));
                offset += sliceLen;
            }
            bool isLast = i == pages.Count - 1;
            t.NextPage.Write(page, isLast ? 0u : pageNumbers[i + 1]);
            int rawFree = chunkCap - t.ContinuationDataOffset - sliceLen;
            if (isLast && rawFree < 0)
            {
                throw new InvalidOperationException($"Final continuation TableDef slice of {sliceLen} bytes exceeds free-count capacity {chunkCap - t.ContinuationDataOffset}.");
            }
            ushort free = isLast ? (ushort)rawFree : (ushort)0;
            BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(2), free);
        }

        return written;
    }

    private static int EncodeStream(Span<byte> page, TableDefSpec spec, FormatDescriptor d)
    {
        TableDefRules t = d.TableDef;
        ColumnBlockRules c = d.Column;
        IndexDescriptorRules ix = d.IndexDescriptor;

        d.DataPage.Kind.Write(page, 0x02);
        page[1] = 0x01;
        t.NextPage.Write(page, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(page[12..], UnconfirmedTableDefMarker);
        t.RowCount.Write(page, spec.RowCount);
        t.AutoNumber.Write(page, spec.AutoNumber);
        // Signed int32LE AutoNumber increment at TableDef header [24..28) (evidence/r-q21-ddl-types:
        // col-counter = 1, col-counter-seed-inc = 5, col-counter-100-7 = 7, col-counter-neg-inc = -2).
        t.AutoNumberIncrement.Write(page, unchecked((uint)spec.AutoNumberIncrement));
        t.ComplexAutoNumber.Write(page, spec.ComplexAutoNumber);
        t.TableType.Write(page, spec.TableType);
        t.MaxColumns.Write(page, spec.MaxColumns);
        t.VariableColumns.Write(page, spec.VariableColumns);
        t.ColumnCount.Write(page, (ulong)spec.Columns.Count);
        t.LogicalIndexCount.Write(page, (ulong)spec.LogicalIndexes.Count);
        t.RealIndexCount.Write(page, (ulong)spec.PhysicalIndexes.Count);
        t.OwnedMap.Write(page, spec.OwnedMap.ToWord());
        t.FreeMap.Write(page, spec.FreeMap.ToWord());

        int pos = t.RealIndexRecordsOffset;

        // 1. Physical index counter blocks (12 bytes each).
        foreach (PhysicalIndexSpec phys in spec.PhysicalIndexes)
        {
            Span<byte> counter = page.Slice(pos, t.RealIndexRecordBytes);
            ix.EntryCount.Write(counter, phys.EntryCount);
            ix.UniqueEntryCount.Write(counter, phys.UniqueEntryCount);
            pos += t.RealIndexRecordBytes;
        }

        // 2. Column blocks (25 bytes each).
        foreach (ColumnSpec col in spec.Columns)
        {
            Span<byte> block = page.Slice(pos, c.BlockBytes);
            c.Type.Write(block, col.TypeCode);
            BinaryPrimitives.WriteUInt32LittleEndian(block[1..], UnconfirmedTableDefMarker);
            c.Number.Write(block, col.PhysicalNumber);
            c.VariableIndex.Write(block, col.VariableIndex);
            c.ColumnId.Write(block, col.ColumnId);
            c.TypeInfo.Write(block, col.TypeInfo);
            c.Flags.Write(block, col.Flags);
            c.ExtendedFlags.Write(block, col.ExtendedFlags);
            c.FixedOffset.Write(block, col.FixedOffset);
            c.Length.Write(block, col.Length);
            pos += c.BlockBytes;
        }

        // 3. Column names (u16LE byte length + UTF-16LE).
        foreach (ColumnSpec col in spec.Columns)
        {
            pos = WriteName(page, pos, col.Name, t.NameLengthBytes);
        }

        // 4. Physical index descriptors (52 bytes each).
        foreach (PhysicalIndexSpec phys in spec.PhysicalIndexes)
        {
            Span<byte> block = page.Slice(pos, ix.PhysicalBlockBytes);
            BinaryPrimitives.WriteUInt32LittleEndian(block, UnconfirmedPhysicalIndexMarker);
            for (int s = 0; s < ix.ColumnSlotCount; s++)
            {
                Span<byte> slot = block.Slice(ix.ColumnSlotsOffset + (s * ix.ColumnSlotBytes), ix.ColumnSlotBytes);
                if (s < phys.Columns.Count)
                {
                    IndexColumn col = phys.Columns[s];
                    ix.ColumnNumber.Write(slot, (ulong)col.PhysicalNumber);
                    ix.ColumnFlags.Write(slot, col.Flags);
                }
                else
                {
                    ix.ColumnNumber.Write(slot, ix.UnusedColumn);
                    ix.ColumnFlags.Write(slot, 0);
                }
            }
            ix.OwnedMap.Write(block, phys.OwnedMap.ToWord());
            ix.RootPage.Write(block, phys.RootPage);
            ix.Flags.Write(block, phys.Flags);
            ix.ExtendedFlags.Write(block, phys.ExtendedFlags);
            pos += ix.PhysicalBlockBytes;
        }

        // 5. Logical index descriptors (28 bytes each).
        foreach (LogicalIndexSpec log in spec.LogicalIndexes)
        {
            Span<byte> block = page.Slice(pos, ix.LogicalBlockBytes);
            BinaryPrimitives.WriteUInt32LittleEndian(block, UnconfirmedTableDefMarker);
            ix.LogicalNumber.Write(block, log.LogicalNumber);
            ix.PhysicalNumber.Write(block, log.PhysicalNumber);
            ix.RelatedTableType.Write(block, log.RelatedTableType);
            ix.RelatedIndex.Write(block, log.RelatedIndex);
            ix.RelatedTable.Write(block, log.RelatedTable);
            block[21] = log.UpdateAction;
            block[22] = log.DeleteAction;
            ix.IndexType.Write(block, log.IndexType);
            pos += ix.LogicalBlockBytes;
        }

        // 6. Logical index names (u16LE byte length + UTF-16LE).
        foreach (LogicalIndexSpec log in spec.LogicalIndexes)
        {
            pos = WriteName(page, pos, log.Name, t.NameLengthBytes);
        }

        // 7. Trailing LVAL column usage-map locators (10 bytes each: u16LE physCol, OwnedMap, FreeMap).
        foreach (LvalColumnMapSpec lval in spec.LvalColumnMaps)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(page[pos..], lval.PhysicalNumber);
            lval.OwnedMap.Encode(page.Slice(pos + 2, 4));
            lval.FreeMap.Encode(page.Slice(pos + 6, 4));
            pos += 10;
        }

        // 8. Stream terminator FF FF.
        BinaryPrimitives.WriteUInt16LittleEndian(page[pos..], StreamTerminator);
        pos += 2;
        return pos;
    }

    /// <summary>
    /// The spec of a decoded single-page TableDef, for a writer that changes one part of it (CREATE INDEX: W-07/native-metadata-write);
    /// null with the reason when the definition spans continuation pages. Trailing LVAL column map locators decoded in
    /// <see cref="TableDefinition.LongValueMaps"/> (<c>evidence/r-q21-ddl-types/ix-on-table-with-memo</c>) and the signed
    /// <see cref="TableDefinition.AutoNumberIncrement"/> (<c>evidence/r-q21-ddl-types/col-counter*</c>) are carried forward.
    /// A caller re-encodes the spec and compares it with the stored page before it writes a changed one, so that no byte
    /// it does not model is lost (R-PRESERVE-1).
    /// </summary>
    public static TableDefSpec? SpecOf(TableDefinition t, out string? failure)
    {
        failure = null;
        if (t.Segments.Count != 1)
        {
            failure = $"the TableDef spans {t.Segments.Count} pages";
            return null;
        }
        return new TableDefSpec(
            TableType: t.TableType,
            RowCount: t.RowCount,
            AutoNumber: t.AutoNumber,
            MaxColumns: (ushort)t.MaxColumns,
            VariableColumns: (ushort)t.VariableColumns,
            OwnedMap: t.OwnedMap,
            FreeMap: t.FreeMap,
            Columns: [.. t.Columns.Select(c => new ColumnSpec(c.Name, c.TypeCode, (ushort)c.PhysicalNumber, (ushort)c.VariableIndex, (ushort)c.ColumnId, c.TypeInfo, c.Flags, c.ExtendedFlags, (ushort)c.FixedOffset, (ushort)c.Length))],
            PhysicalIndexes: [.. t.PhysicalIndexes.Select(p => new PhysicalIndexSpec(p.Columns, p.OwnedMap, p.RootPage, p.Flags, p.EntryCount, p.UniqueEntryCount, p.ExtendedFlags))],
            LogicalIndexes: [.. t.LogicalIndexes.Select(l => new LogicalIndexSpec(l.Name, (uint)l.Number, (uint)l.PhysicalNumber, l.IndexType, l.RelatedTableType, l.RelatedIndex, l.RelatedTable, l.UpdateAction, l.DeleteAction))],
            LvalColumnMaps: [.. t.LongValueMaps],
            AutoNumberIncrement: t.AutoNumberIncrement,
            ComplexAutoNumber: t.ComplexAutoNumber);
    }

    private static int WriteName(Span<byte> page, int pos, string name, int lengthBytes)
    {
        int byteCount = Encoding.Unicode.GetByteCount(name);
        if (byteCount > TableDefDecoder.MaxNameBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(name),
                byteCount,
                $"TableDef identifier '{name}' exceeds {TableDefDecoder.MaxNameBytes} UTF-16 bytes ({byteCount} bytes).");
        }
        BinaryPrimitives.WriteUInt16LittleEndian(page[pos..], (ushort)byteCount);
        Encoding.Unicode.GetBytes(name, page.Slice(pos + lengthBytes, byteCount));
        return pos + lengthBytes + byteCount;
    }
}
