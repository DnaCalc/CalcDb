using System.Text;

namespace CalcDb.Format;

/// <summary>One segment of a TableDef logical stream: a page and the byte range it contributes.</summary>
public readonly record struct StreamSegment(uint Page, int PageStart, int Length, long LogicalStart);

/// <summary>
/// The TableDef logical stream (II-04 §1.2): the first page whole, then <c>[8, page size)</c> of each continuation. A
/// segment view, not a copied buffer: reads cross segments without reassembling the stream. Continuations are
/// followed with a visited set and a page budget; a cycle, a missing page or a wrong page kind is a typed failure.
/// </summary>
public sealed class TableDefSegmentView
{
    private readonly List<(StreamSegment Segment, ReadOnlyMemory<byte> Page)> _segments;

    private TableDefSegmentView(List<(StreamSegment, ReadOnlyMemory<byte>)> segments) => _segments = segments;

    public IReadOnlyList<StreamSegment> Segments => [.. _segments.Select(s => s.Segment)];

    public long Length => _segments.Count == 0 ? 0 : _segments[^1].Segment.LogicalStart + _segments[^1].Segment.Length;

    /// <param name="page">Returns the full page, or null when it is outside the file.</param>
    public static TableDefSegmentView? Open(uint firstPage, Func<uint, ReadOnlyMemory<byte>?> page, FormatDescriptor d, int maxPages, out string? failure)
    {
        failure = null;
        var segments = new List<(StreamSegment, ReadOnlyMemory<byte>)>();
        var visited = new HashSet<uint>();
        uint current = firstPage;
        long logical = 0;
        while (true)
        {
            if (!visited.Add(current))
            {
                failure = $"{d.TableDef.NextPage.Id}: continuation cycle back to page {current}";
                return null;
            }
            if (visited.Count > maxPages)
            {
                failure = $"TableDef stream longer than the {maxPages}-page budget";
                return null;
            }
            ReadOnlyMemory<byte>? bytes = page(current);
            if (bytes is null || bytes.Value.Length != d.PageSize)
            {
                failure = $"TableDef page {current} is missing or not a full page";
                return null;
            }
            ReadOnlySpan<byte> span = bytes.Value.Span;
            if (span[d.DataPage.Kind.Offset] != 0x02)
            {
                failure = $"page {current} has kind {span[0]:X2}, not a TableDef (02)";
                return null;
            }
            int begin = segments.Count == 0 ? 0 : d.TableDef.ContinuationDataOffset;
            segments.Add((new StreamSegment(current, begin, d.PageSize - begin, logical), bytes.Value));
            logical += d.PageSize - begin;
            uint next = (uint)d.TableDef.NextPage.Read(span);
            if (next == 0)
            {
                return new TableDefSegmentView(segments);
            }
            current = next;
        }
    }

    /// <summary>Copy <paramref name="destination"/>.Length logical bytes starting at <paramref name="offset"/>; false past the end.</summary>
    public bool TryRead(long offset, Span<byte> destination)
    {
        if (offset < 0 || offset + destination.Length > Length)
        {
            return false;
        }
        int written = 0;
        foreach ((StreamSegment s, ReadOnlyMemory<byte> p) in _segments)
        {
            if (written == destination.Length)
            {
                break;
            }
            long position = offset + written;
            if (position >= s.LogicalStart + s.Length)
            {
                continue;
            }
            int inSegment = (int)(position - s.LogicalStart);
            int take = Math.Min(s.Length - inSegment, destination.Length - written);
            p.Span.Slice(s.PageStart + inSegment, take).CopyTo(destination[written..]);
            written += take;
        }
        return written == destination.Length;
    }

    /// <summary>The page and page offset holding logical byte <paramref name="offset"/> (II-04 §1.2: 4100 maps to continuation byte 12).</summary>
    public (uint Page, int PageOffset)? Locate(long offset)
    {
        foreach ((StreamSegment s, _) in _segments)
        {
            if (offset >= s.LogicalStart && offset < s.LogicalStart + s.Length)
            {
                return (s.Page, s.PageStart + (int)(offset - s.LogicalStart));
            }
        }
        return null;
    }

    public ulong Read(FieldRule rule)
    {
        Span<byte> buffer = stackalloc byte[8];
        Span<byte> slice = buffer[..rule.Width];
        if (!TryRead(rule.Offset, slice))
        {
            throw new FormatViolationException(rule, rule.Offset, "beyond the TableDef stream");
        }
        var shifted = new FieldRule(rule.Id, rule.Structure, 0, rule.Width, rule.Order, rule.Meaning, rule.Evidence);
        return shifted.Read(slice);
    }
}

/// <summary>One column of a TableDef: the column block's coordinates and its name (II-04 §1.3).</summary>
public sealed record ColumnDescriptor
{
    public required string Name { get; init; }
    public required byte TypeCode { get; init; }
    public required int PhysicalNumber { get; init; }
    public required int VariableIndex { get; init; }
    public required int ColumnId { get; init; }
    public required uint TypeInfo { get; init; }
    public required byte Flags { get; init; }
    public required byte ExtendedFlags { get; init; }
    public required int FixedOffset { get; init; }
    public required int Length { get; init; }
    public required bool IsFixed { get; init; }

    /// <summary>The raw sort descriptor of a Text or Memo column (II-05 §4), null for other types.</summary>
    public TextSortOrder? TextSort { get; init; }

    /// <summary>The declared precision and scale of a NUMERIC column (II-04 §5.3), zero for other types.</summary>
    public byte NumericPrecision { get; init; }

    public byte NumericScale { get; init; }

    /// <summary>A calculated column's result type (ResultType, CAT-P), when bound (<see cref="ScalarCodecs.BindCalculatedResults"/>).</summary>
    public byte? CalculatedResultType { get; init; }

    /// <summary>The column's position in <see cref="TableDefinition.Columns"/>, for per-column state of a consumer.</summary>
    public int Ordinal { get; init; }

    /// <summary>An incrementing AutoNumber column (<see cref="ColumnBlockRules.AutoNumberFlag"/>): the table's counter issues its value.</summary>
    public bool IsAutoNumber { get; init; }

    /// <summary>The ordinary fixed Boolean (type 1, Flags fixed) keeps its value in the row mask (II-04 §2); calculated Boolean is variable.</summary>
    public bool IsMaskBoolean => TypeCode == NativeTypes.Boolean && IsFixed;

    /// <summary>
    /// Whether this column stores its payload through the long-value (LVAL) descriptor/page machinery (II-04 §§5.6, 9):
    /// ordinary Memo (<c>0x0C</c>) and OLE (<c>0x0B</c>) columns, plus calculated Memo columns whose ACE-authored
    /// TableDef stores <see cref="NativeTypes.Text"/> (<c>0x0A</c>) with <see cref="CalculatedResultType"/> ==
    /// <see cref="NativeTypes.Memo"/> (<c>0x0C</c>) (<c>evidence/r-q74-lab-ready-gate/calc-memo-decimal-empty-accdb</c>
    /// <c>60435d744e.a1</c>).
    /// </summary>
    public bool UsesLongValueStorage =>
        TypeCode is NativeTypes.Memo or NativeTypes.Ole
        || CalculatedResultType == NativeTypes.Memo;
}

/// <summary>The native type codes the description names (II-04 §5.1).</summary>
public static class NativeTypes
{
    public const byte Boolean = 1;
    public const byte Byte = 2;
    public const byte Integer = 3;
    public const byte Long = 4;
    public const byte Currency = 5;
    public const byte Single = 6;
    public const byte Double = 7;
    public const byte DateTime = 8;
    public const byte Binary = 9;
    public const byte Text = 10;
    public const byte Ole = 11;
    public const byte Memo = 12;
    public const byte Guid = 15;
    public const byte Numeric = 16;
    public const byte Complex = 18;
    public const byte BigInt = 19;
    public const byte ExtendedDateTime = 20;

    /// <summary>The fixed storage width of a fixed-size scalar, or null for variable/other kinds.</summary>
    public static int? FixedWidth(byte type) => type switch
    {
        Byte => 1,
        Integer => 2,
        Long or Single => 4,
        Currency or Double or DateTime => 8,
        Guid => 16,
        Numeric => 17,
        _ => null,
    };
}

/// <summary>One column of a physical index: its physical column number and direction (II-05 §1.2).</summary>
public sealed record IndexColumn(int PhysicalNumber, bool Ascending, byte Flags);

/// <summary>
/// A physical index (II-05 §1.2): one tree with its ordered columns, owner map, root page and flags. Logical indexes
/// name it by <see cref="Number"/>; two logical indexes can share one tree.
/// </summary>
public sealed record PhysicalIndex(int Number, IReadOnlyList<IndexColumn> Columns, RowLocator OwnedMap, uint RootPage, byte Flags, uint UniqueEntryCount, uint EntryCount = 0, byte ExtendedFlags = 0)
{
    public bool Unique(IndexDescriptorRules r) => (Flags & r.UniqueFlag) != 0;

    public bool IgnoreNulls(IndexDescriptorRules r) => (Flags & r.IgnoreNullsFlag) != 0;

    public bool Required(IndexDescriptorRules r) => (Flags & r.RequiredFlag) != 0;
}

/// <summary>A logical (public) index (II-05 §1.3): its name, numbers, the physical tree it uses, its relationship fields, and referential action bytes [21..23) (0x04/0x04 on non-FK indexes, 0x00/0x00 on plain FK, 0x00/0x01 on ON DELETE CASCADE; evidence/r-q34-ddl-sweep/fk-*).</summary>
public sealed record LogicalIndex(string Name, int Number, int PhysicalNumber, byte IndexType, byte RelatedTableType, uint RelatedIndex, uint RelatedTable, byte UpdateAction = 0x04, byte DeleteAction = 0x04);

/// <summary>A decoded TableDef: header counts, map locators, the columns with names and the indexes.</summary>
public sealed record TableDefinition
{
    public required uint FirstPage { get; init; }
    public required IReadOnlyList<StreamSegment> Segments { get; init; }
    public required uint RowCount { get; init; }

    /// <summary>
    /// The stored AutoNumber counter (signed 32-bit int bits): the last value issued (r-cursor-1-edit: G holds IDs 1 and 2,
    /// the counter reads 2 and the next AddNew shows 3; r-q21-ddl-types/col-counter-100-7: COUNTER(100, 7) stores 93 =
    /// seed - increment).
    /// </summary>
    public uint AutoNumber { get; init; }

    /// <summary>
    /// The signed 32-bit AutoNumber increment at TDEF offset 24 (default 1; evidence/r-q21-ddl-types: col-counter,
    /// col-autoincrement, col-counter-seed-inc, col-counter-seed-inc-ado, col-counter-100-7, col-counter-neg-inc).
    /// </summary>
    public int AutoNumberIncrement { get; init; } = 1;

    /// <summary>
    /// The complex/VersionHistory counter at TDEF offset 28 (<c>0</c> on plain tables; advances per complex row
    /// and is preserved when <c>AppendOnly</c> toggles back to <c>False</c>;
    /// <c>evidence/r-q65-ready-gate/complex-fields-bookmark-and-appendonly-edges-accdb</c> <c>18c6720253.a1</c> page 42).
    /// </summary>
    public uint ComplexAutoNumber { get; init; }

    public required byte TableType { get; init; }
    public required int MaxColumns { get; init; }
    public required int VariableColumns { get; init; }
    public required int ColumnCount { get; init; }
    public required int LogicalIndexCount { get; init; }
    public required int RealIndexCount { get; init; }
    public required RowLocator OwnedMap { get; init; }
    public required RowLocator FreeMap { get; init; }
    public required IReadOnlyList<ColumnDescriptor> Columns { get; init; }

    public IReadOnlyList<PhysicalIndex> PhysicalIndexes { get; init; } = [];

    public IReadOnlyList<LogicalIndex> LogicalIndexes { get; init; } = [];

    /// <summary>The owned and free usage maps of each Memo or OLE column that has them (II-04 §9.1), by physical column number.</summary>
    public IReadOnlyList<LvalColumnMapSpec> LongValueMaps { get; init; } = [];

    private int[]? _fixedEnds;

    /// <summary>
    /// The end of active fixed storage for a row that records <paramref name="rowColumnCount"/> physical columns
    /// (RowEnvelope.KnownFixedEnd), computed once per count and kept: a field read allocates nothing for it.
    /// </summary>
    public int KnownFixedEnd(int rowColumnCount, FormatDescriptor d)
    {
        int[] ends = _fixedEnds ??= new int[Math.Max(MaxColumns, ColumnCount) + 2];
        if (rowColumnCount < 0 || rowColumnCount >= ends.Length)
        {
            return RowEnvelope.KnownFixedEnd(Columns, rowColumnCount, d);
        }
        int end = ends[rowColumnCount];
        if (end == 0)
        {
            end = RowEnvelope.KnownFixedEnd(Columns, rowColumnCount, d);
            ends[rowColumnCount] = end; // FixedBase is at least 2, so 0 means not computed yet
        }
        return end;
    }

    /// <summary>The logical index of this name (case-insensitive, as DAO's Index property finds it), or null.</summary>
    public LogicalIndex? FindIndex(string name) => LogicalIndexes.FirstOrDefault(i => string.Equals(i.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Find a column by name using exact match first and ordinal case-insensitive fallback (BUG-CRB-089).</summary>
    public ColumnDescriptor? FindColumn(string name) =>
        Columns.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.Ordinal))
        ?? Columns.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));

    public PhysicalIndex? PhysicalOf(LogicalIndex index) => PhysicalIndexes.FirstOrDefault(p => p.Number == index.PhysicalNumber);
}

/// <summary>Decodes a TableDef stream into its header fields and columns, every count checked against the stream.</summary>
public static class TableDefDecoder
{
    public const int MaxNameBytes = 128;

    public static TableDefinition? Decode(TableDefSegmentView stream, uint firstPage, FormatDescriptor d, out string? failure)
    {
        failure = null;
        TableDefRules t = d.TableDef;
        ColumnBlockRules c = d.Column;
        try
        {
            int columns = (int)stream.Read(t.ColumnCount);
            uint realIndexesRaw = (uint)stream.Read(t.RealIndexCount);
            if (realIndexesRaw > 1000)
            {
                failure = $"{columns} columns and {realIndexesRaw} real indexes do not fit the {stream.Length}-byte stream";
                return null;
            }
            int realIndexes = (int)realIndexesRaw;
            long columnsStart = t.RealIndexRecordsOffset + ((long)t.RealIndexRecordBytes * realIndexes);
            long namesStart = columnsStart + ((long)c.BlockBytes * columns);
            if (namesStart > stream.Length)
            {
                failure = $"{columns} columns and {realIndexes} real indexes do not fit the {stream.Length}-byte stream";
                return null;
            }
            byte[] block = new byte[c.BlockBytes];
            var raw = new List<(byte[] Block, int Index)>();
            for (int i = 0; i < columns; i++)
            {
                if (!stream.TryRead(columnsStart + ((long)i * c.BlockBytes), block))
                {
                    failure = $"column block {i} beyond the stream";
                    return null;
                }
                raw.Add(((byte[])block.Clone(), i));
            }
            long position = namesStart;
            List<string>? names = ReadNames(stream, t, columns, "column", ref position, out failure);
            if (names is null)
            {
                return null;
            }
            uint logicalIndexesRaw = (uint)stream.Read(t.LogicalIndexCount);
            if (logicalIndexesRaw > 1000)
            {
                failure = $"{logicalIndexesRaw} logical indexes do not fit the {stream.Length}-byte stream";
                return null;
            }
            int logicalIndexes = (int)logicalIndexesRaw;
            (List<PhysicalIndex> physical, List<LogicalIndex> logical)? indexes = ReadIndexes(stream, d, realIndexes, logicalIndexes, ref position, out failure);
            if (indexes is null)
            {
                return null;
            }
            List<LvalColumnMapSpec> longValueMaps = ReadLongValueMaps(stream, columns, position);
            var descriptors = raw.Select((r, ordinal) =>
            {
                byte typeCode = (byte)c.Type.Read(r.Block);
                byte flags = (byte)c.Flags.Read(r.Block);
                return new ColumnDescriptor
                {
                    Ordinal = ordinal,
                    Name = names[r.Index],
                    TypeCode = typeCode,
                    PhysicalNumber = (int)c.Number.Read(r.Block),
                    VariableIndex = (int)c.VariableIndex.Read(r.Block),
                    ColumnId = (int)c.ColumnId.Read(r.Block),
                    TypeInfo = (uint)c.TypeInfo.Read(r.Block),
                    Flags = flags,
                    ExtendedFlags = (byte)c.ExtendedFlags.Read(r.Block),
                    FixedOffset = (int)c.FixedOffset.Read(r.Block),
                    Length = (int)c.Length.Read(r.Block),
                    IsFixed = (flags & c.FixedFlag) != 0,
                    // Complex FK columns (0x12, e.g. dbComplexText/dbAttachment/VersionHistory) set AutoNumberFlag (0x04) in TDEF
                    // column flags without incrementing the table's AutoNumber counter (complex-fields-and-column-history-accdb page 42).
                    IsAutoNumber = typeCode != NativeTypes.Complex && (flags & c.AutoNumberFlag) != 0,
                    TextSort = typeCode is NativeTypes.Text or NativeTypes.Memo ? TextSortOrder.Read(r.Block, c) : null,
                    NumericPrecision = typeCode == NativeTypes.Numeric ? (byte)c.NumericPrecision.Read(r.Block) : (byte)0,
                    NumericScale = typeCode == NativeTypes.Numeric ? (byte)c.NumericScale.Read(r.Block) : (byte)0,
                };
            }).ToList();
            return new TableDefinition
            {
                FirstPage = firstPage,
                Segments = stream.Segments,
                RowCount = (uint)stream.Read(t.RowCount),
                AutoNumber = (uint)stream.Read(t.AutoNumber),
                AutoNumberIncrement = unchecked((int)(uint)stream.Read(t.AutoNumberIncrement)),
                ComplexAutoNumber = (uint)stream.Read(t.ComplexAutoNumber),
                TableType = (byte)stream.Read(t.TableType),
                MaxColumns = (int)stream.Read(t.MaxColumns),
                VariableColumns = (int)stream.Read(t.VariableColumns),
                ColumnCount = columns,
                LogicalIndexCount = (int)stream.Read(t.LogicalIndexCount),
                RealIndexCount = realIndexes,
                // A locator's four bytes, read as one little-endian word, are row | page << 8.
                OwnedMap = RowLocator.FromWord((uint)stream.Read(t.OwnedMap)),
                FreeMap = RowLocator.FromWord((uint)stream.Read(t.FreeMap)),
                Columns = descriptors,
                PhysicalIndexes = indexes.Value.physical,
                LogicalIndexes = indexes.Value.logical,
                LongValueMaps = longValueMaps,
            };
        }
        catch (FormatViolationException ex)
        {
            failure = ex.Message;
            return null;
        }
    }

    /// <summary>
    /// The trailing long-value column usage maps after the logical index names (II-04 §9.1 "Native column-map metadata";
    /// <see cref="TableDefEncoder"/> step 7): 10-byte records of u16LE physical column, owned-map locator and free-map
    /// locator, up to the <c>FF FF</c> terminator, at most one per column. A stream that ends or holds more records than
    /// columns gives the records read so far: they only add the column maps, and a column without one is refused by the
    /// long-value writer.
    /// </summary>
    private static List<LvalColumnMapSpec> ReadLongValueMaps(TableDefSegmentView stream, int columns, long position)
    {
        List<LvalColumnMapSpec> maps = [];
        Span<byte> record = stackalloc byte[10];
        while (maps.Count < columns && stream.TryRead(position, record[..2]))
        {
            ushort physical = (ushort)(record[0] | (record[1] << 8));
            if (physical == TableDefEncoder.StreamTerminator || !stream.TryRead(position, record))
            {
                break;
            }
            maps.Add(new LvalColumnMapSpec(physical, RowLocator.Decode(record.Slice(2, 4)), RowLocator.Decode(record.Slice(6, 4))));
            position += record.Length;
        }
        return maps;
    }

    /// <summary><paramref name="count"/> names of u16LE byte length then UTF-16LE bytes, from <paramref name="position"/>.</summary>
    private static List<string>? ReadNames(TableDefSegmentView stream, TableDefRules t, int count, string what, ref long position, out string? failure)
    {
        failure = null;
        var names = new List<string>(count);
        byte[] lengthBytes = new byte[t.NameLengthBytes];
        for (int i = 0; i < count; i++)
        {
            if (!stream.TryRead(position, lengthBytes))
            {
                failure = $"{what} name {i} length beyond the stream";
                return null;
            }
            int length = lengthBytes[0] | (lengthBytes[1] << 8);
            if (length > MaxNameBytes || length % 2 != 0)
            {
                failure = $"{what} name {i} has an impossible byte length {length}";
                return null;
            }
            byte[] name = new byte[length];
            if (!stream.TryRead(position + t.NameLengthBytes, name))
            {
                failure = $"{what} name {i} bytes beyond the stream";
                return null;
            }
            names.Add(Encoding.Unicode.GetString(name));
            position += t.NameLengthBytes + length;
        }
        return names;
    }

    /// <summary>
    /// The physical descriptors, logical descriptors and logical names that follow the column names (II-05 §§1.1–1.3),
    /// with the counter block of each physical index. A logical index naming a missing physical tree is a failure.
    /// </summary>
    private static (List<PhysicalIndex>, List<LogicalIndex>)? ReadIndexes(TableDefSegmentView stream, FormatDescriptor d, int realIndexes, int logicalIndexes, ref long position, out string? failure)
    {
        failure = null;
        IndexDescriptorRules r = d.IndexDescriptor;
        TableDefRules t = d.TableDef;
        var physical = new List<PhysicalIndex>(realIndexes);
        byte[] block = new byte[r.PhysicalBlockBytes];
        byte[] counter = new byte[t.RealIndexRecordBytes];
        for (int i = 0; i < realIndexes; i++)
        {
            if (!stream.TryRead(position, block) || !stream.TryRead(t.RealIndexRecordsOffset + ((long)i * t.RealIndexRecordBytes), counter))
            {
                failure = $"physical index descriptor {i} beyond the stream";
                return null;
            }
            var columns = new List<IndexColumn>();
            for (int s = 0; s < r.ColumnSlotCount; s++)
            {
                ReadOnlySpan<byte> slot = block.AsSpan(r.ColumnSlotsOffset + (s * r.ColumnSlotBytes), r.ColumnSlotBytes);
                int number = (int)r.ColumnNumber.Read(slot);
                if (number != r.UnusedColumn)
                {
                    byte flags = (byte)r.ColumnFlags.Read(slot);
                    columns.Add(new IndexColumn(number, (flags & r.AscendingFlag) != 0, flags));
                }
            }
            physical.Add(new PhysicalIndex(i, columns, RowLocator.FromWord((uint)r.OwnedMap.Read(block)), (uint)r.RootPage.Read(block), (byte)r.Flags.Read(block), (uint)r.UniqueEntryCount.Read(counter), (uint)r.EntryCount.Read(counter), (byte)r.ExtendedFlags.Read(block)));
            position += r.PhysicalBlockBytes;
        }
        var raw = new List<byte[]>(logicalIndexes);
        for (int i = 0; i < logicalIndexes; i++)
        {
            byte[] logical = new byte[r.LogicalBlockBytes];
            if (!stream.TryRead(position, logical))
            {
                failure = $"logical index descriptor {i} beyond the stream";
                return null;
            }
            raw.Add(logical);
            position += r.LogicalBlockBytes;
        }
        List<string>? names = ReadNames(stream, t, logicalIndexes, "index", ref position, out failure);
        if (names is null)
        {
            return null;
        }
        var logicals = new List<LogicalIndex>(logicalIndexes);
        for (int i = 0; i < logicalIndexes; i++)
        {
            byte[] b = raw[i];
            var index = new LogicalIndex(names[i], (int)r.LogicalNumber.Read(b), (int)r.PhysicalNumber.Read(b), (byte)r.IndexType.Read(b),
                (byte)r.RelatedTableType.Read(b), (uint)r.RelatedIndex.Read(b), (uint)r.RelatedTable.Read(b), b[21], b[22]);
            if (physical.All(p => p.Number != index.PhysicalNumber))
            {
                failure = $"logical index '{index.Name}' names physical index {index.PhysicalNumber} of {realIndexes}";
                return null;
            }
            logicals.Add(index);
        }
        return (physical, logicals);
    }
}

/// <summary>
/// In-place TableDef counter updates on the TableDef's first page (II-04 §1.2, II-05 §1.1; verified byte-for-byte on
/// <c>4f42d3fa</c> Au1/Au2/Au3, <c>evidence/r-q-fmt-sort/dc-rules-accdb</c>, and <c>evidence/r-q10-statistics-words</c>):
/// <see cref="TableDefRules.RowCount"/> (+1 on insert, -1 on delete), <see cref="TableDefRules.AutoNumber"/> (raised to
/// the new floor on AddNew/insert), and each physical index's counter block <c>(word0, word1, word2)</c>:
/// <list type="bullet">
/// <item>Empty-built (<c>word0 == 0</c>): <c>word1</c> (<see cref="IndexDescriptorRules.UniqueEntryCount"/>, DAO
/// DistinctCount) rises by 1 on insert of a new user key and never falls on delete or key-changing update.</item>
/// <item>Bulk-built (<c>word0 &gt; 0</c>, from CREATE INDEX on a populated table): each entry removal (delete or
/// key-changing update) lowers <c>word0</c> by 1 and clamps <c>word1 &lt;= word0</c>; an insert never raises
/// <c>word0</c>, raises <c>word1</c> by 1 for a new key, and clamps <c>word1 &lt;= word0</c> while <c>word0 &gt; 0</c>.</item>
/// </list>
/// </summary>
public static class TableDefUpdater
{
    public static int EntryCountOffset(int physicalIndexNumber, FormatDescriptor d) =>
        d.TableDef.RealIndexRecordsOffset + (physicalIndexNumber * d.TableDef.RealIndexRecordBytes) + d.IndexDescriptor.EntryCount.Offset;

    public static int UniqueEntryCountOffset(int physicalIndexNumber, FormatDescriptor d) =>
        d.TableDef.RealIndexRecordsOffset + (physicalIndexNumber * d.TableDef.RealIndexRecordBytes) + d.IndexDescriptor.UniqueEntryCount.Offset;

    public static bool TryReadEntryCount(ReadOnlySpan<byte> firstPage, int physicalIndexNumber, FormatDescriptor d, out uint value)
    {
        value = 0;
        long offset = d.TableDef.RealIndexRecordsOffset + ((long)physicalIndexNumber * d.TableDef.RealIndexRecordBytes) + d.IndexDescriptor.EntryCount.Offset;
        FieldRule rule = d.IndexDescriptor.EntryCount;
        if (physicalIndexNumber < 0 || firstPage.Length != d.PageSize || offset < 0 || offset + rule.Width > d.PageSize)
        {
            return false;
        }
        value = (uint)new FieldRule(rule.Id, rule.Structure, (int)offset, rule.Width, rule.Order, rule.Meaning, rule.Evidence).Read(firstPage);
        return true;
    }

    public static bool TryReadUniqueEntryCount(ReadOnlySpan<byte> firstPage, int physicalIndexNumber, FormatDescriptor d, out uint value)
    {
        value = 0;
        long offset = d.TableDef.RealIndexRecordsOffset + ((long)physicalIndexNumber * d.TableDef.RealIndexRecordBytes) + d.IndexDescriptor.UniqueEntryCount.Offset;
        FieldRule rule = d.IndexDescriptor.UniqueEntryCount;
        if (physicalIndexNumber < 0 || firstPage.Length != d.PageSize || offset < 0 || offset + rule.Width > d.PageSize)
        {
            return false;
        }
        value = (uint)new FieldRule(rule.Id, rule.Structure, (int)offset, rule.Width, rule.Order, rule.Meaning, rule.Evidence).Read(firstPage);
        return true;
    }

    public static bool TryUpdateCounts(Span<byte> firstPage, int rowCountDelta, uint? autoNumberFloor, IReadOnlyList<int> incrementUniqueEntryCounts, FormatDescriptor d, out string? failure) =>
        TryUpdateCounts(firstPage, rowCountDelta, autoNumberFloor, incrementUniqueEntryCounts, [], d, out failure);

    public static bool TryUpdateCounts(Span<byte> firstPage, int rowCountDelta, uint? autoNumberFloor, IReadOnlyList<int> incrementUniqueEntryCounts, IReadOnlyList<int> decrementEntryCounts, FormatDescriptor d, out string? failure, uint? complexAutoNumberFloor = null)
    {
        failure = null;
        if (firstPage.Length != d.PageSize || firstPage[d.DataPage.Kind.Offset] != 0x02)
        {
            failure = "page is not a TableDef page";
            return false;
        }
        TableDefRules t = d.TableDef;
        IndexDescriptorRules ix = d.IndexDescriptor;
        long nextRows = (long)t.RowCount.Read(firstPage) + rowCountDelta;
        if (nextRows < 0 || nextRows > LargeFileMode.MaxRowsPerTable)
        {
            failure = $"TableDef RowCount delta {rowCountDelta} moves count out of range ({nextRows}; max {LargeFileMode.MaxRowsPerTable}, A-04 D-LARGE-6)";
            return false;
        }
        uint realIndexCount = (uint)t.RealIndexCount.Read(firstPage);
        for (int i = 0; i < incrementUniqueEntryCounts.Count; i++)
        {
            int idx = incrementUniqueEntryCounts[i];
            if (idx < 0 || (uint)idx >= realIndexCount)
            {
                failure = $"physical index {idx} is outside TableDef RealIndexCount ({realIndexCount})";
                return false;
            }
            long w0Off = t.RealIndexRecordsOffset + ((long)idx * t.RealIndexRecordBytes) + ix.EntryCount.Offset;
            long w1Off = t.RealIndexRecordsOffset + ((long)idx * t.RealIndexRecordBytes) + ix.UniqueEntryCount.Offset;
            if (w0Off < 0 || w1Off < 0 || w0Off + ix.EntryCount.Width > d.PageSize || w1Off + ix.UniqueEntryCount.Width > d.PageSize)
            {
                failure = $"physical index {idx} counter at logical offset {w1Off} does not lie on the TableDef's first page";
                return false;
            }
        }
        for (int i = 0; i < decrementEntryCounts.Count; i++)
        {
            int idx = decrementEntryCounts[i];
            if (idx < 0 || (uint)idx >= realIndexCount)
            {
                failure = $"physical index {idx} is outside TableDef RealIndexCount ({realIndexCount})";
                return false;
            }
            long w0Off = t.RealIndexRecordsOffset + ((long)idx * t.RealIndexRecordBytes) + ix.EntryCount.Offset;
            long w1Off = t.RealIndexRecordsOffset + ((long)idx * t.RealIndexRecordBytes) + ix.UniqueEntryCount.Offset;
            if (w0Off < 0 || w1Off < 0 || w0Off + ix.EntryCount.Width > d.PageSize || w1Off + ix.UniqueEntryCount.Width > d.PageSize)
            {
                failure = $"physical index {idx} counter at logical offset {w0Off} does not lie on the TableDef's first page";
                return false;
            }
        }
        t.RowCount.Write(firstPage, (ulong)nextRows);
        if (autoNumberFloor is uint floor)
        {
            // R-CAT-1 CAT-X, R-FMT-2, II-04 (evidence/r-q23-counter-step/): TDEF 0x14..0x17 (last-issued value) and
            // 0x18..0x1B (signed increment) are signed 32-bit little-endian integers. Positive increments (and
            // synthetic test pages leaving +0x18 zero) advance 0x14 upward; negative increments step 0x14 downward
            // (sql-10-neg2-ins1: 12 -> 10; sql-10-neg2-ins2: 10 -> 8).
            int stored = unchecked((int)(uint)t.AutoNumber.Read(firstPage));
            int candidate = unchecked((int)floor);
            int increment = unchecked((int)(uint)t.AutoNumberIncrement.Read(firstPage));
            if (increment < 0 ? candidate < stored : candidate > stored)
            {
                t.AutoNumber.Write(firstPage, floor);
            }
        }
        if (complexAutoNumberFloor is uint complexFloor)
        {
            // W-07/R-COMPLEX-1 (evidence/r-cplx-rebuild/create-cx-types MByte TDEF+28=2, create-cx-attach T TDEF+28=6,
            // create-cx-mv-text T TDEF+28=99, r-fix-cat-txn/create-cx-history-accdb T TDEF+28=3): TDEF+28 advances
            // monotonically with each allocated complex/VersionHistory row ID and does not decrement on delete.
            uint storedComplex = (uint)t.ComplexAutoNumber.Read(firstPage);
            if (complexFloor > storedComplex)
            {
                t.ComplexAutoNumber.Write(firstPage, complexFloor);
            }
        }
        for (int i = 0; i < decrementEntryCounts.Count; i++)
        {
            int idx = decrementEntryCounts[i];
            var w0Field = new FieldRule(ix.EntryCount.Id, ix.EntryCount.Structure, EntryCountOffset(idx, d), ix.EntryCount.Width, ix.EntryCount.Order, ix.EntryCount.Meaning, ix.EntryCount.Evidence);
            var w1Field = new FieldRule(ix.UniqueEntryCount.Id, ix.UniqueEntryCount.Structure, UniqueEntryCountOffset(idx, d), ix.UniqueEntryCount.Width, ix.UniqueEntryCount.Order, ix.UniqueEntryCount.Meaning, ix.UniqueEntryCount.Evidence);
            ulong w0 = w0Field.Read(firstPage);
            if (w0 > 0)
            {
                w0--;
                w0Field.Write(firstPage, w0);
                ulong w1 = w1Field.Read(firstPage);
                if (w1 > w0)
                {
                    w1Field.Write(firstPage, w0);
                }
            }
        }
        for (int i = 0; i < incrementUniqueEntryCounts.Count; i++)
        {
            int idx = incrementUniqueEntryCounts[i];
            var w1Field = new FieldRule(ix.UniqueEntryCount.Id, ix.UniqueEntryCount.Structure, UniqueEntryCountOffset(idx, d), ix.UniqueEntryCount.Width, ix.UniqueEntryCount.Order, ix.UniqueEntryCount.Meaning, ix.UniqueEntryCount.Evidence);
            // R-FMT-2 II-05 (evidence/r-q10-statistics-words/insert-new: (8,7)->(8,8);
            // evidence/r-q51-codecs-props-compact/dec-desc-keys-accdb page 42 0x4F/0x5B: (10,10)->(10,11)):
            // inserting a new key raises word1 by 1 without clamping to word0 (word0 is clamped only on delete).
            // A-04 §1.2 / §6.1 (D-LARGE-6): clamp UniqueEntryCount at signed 32-bit max so DistinctCount never wraps negative.
            ulong currentW1 = w1Field.Read(firstPage);
            ulong nextW1 = currentW1 >= LargeFileMode.MaxRowsPerTable ? LargeFileMode.MaxRowsPerTable : currentW1 + 1;
            w1Field.Write(firstPage, nextW1);
        }
        return true;
    }
}

/// <summary>
/// Locates usage-map <see cref="RowLocator"/> fields inside a single- or multi-page TableDef logical stream and
/// builds 1- or 2-page byte patches for <c>D-LARGE-5</c> usage-map relocation (A-04 §4.2,
/// <c>evidence/r-large-1/lfm-map-accdb</c> <c>b6060e83d5.a1</c>).
/// </summary>
public static class TableDefUsageMapLocator
{
    /// <summary>
    /// Find the unique logical byte offset in <paramref name="stream"/> whose 4-byte usage-map locator equals
    /// <paramref name="targetMap"/> across <c>TableDef.OwnedMap</c>, <c>TableDef.FreeMap</c>,
    /// <c>PhysicalIndex[k].OwnedMap</c>, and trailing <c>LvalColumnMap[c].OwnedMap</c>/<c>FreeMap</c>.
    /// </summary>
    public static bool TryFindLocatorOffset(
        TableDefSegmentView stream,
        RowLocator targetMap,
        FormatDescriptor d,
        out long logicalOffset,
        out string? failure)
    {
        logicalOffset = -1;
        failure = null;
        TableDefRules t = d.TableDef;
        ColumnBlockRules c = d.Column;
        IndexDescriptorRules r = d.IndexDescriptor;

        List<long> matches = [];
        try
        {
            if (RowLocator.FromWord((uint)stream.Read(t.OwnedMap)) == targetMap)
            {
                matches.Add(t.OwnedMap.Offset);
            }
            if (RowLocator.FromWord((uint)stream.Read(t.FreeMap)) == targetMap)
            {
                matches.Add(t.FreeMap.Offset);
            }

            int columns = (int)stream.Read(t.ColumnCount);
            uint realIndexesRaw = (uint)stream.Read(t.RealIndexCount);
            uint logicalIndexesRaw = (uint)stream.Read(t.LogicalIndexCount);
            if (realIndexesRaw > 1000 || logicalIndexesRaw > 1000)
            {
                failure = $"TableDef index counts ({realIndexesRaw}/{logicalIndexesRaw}) exceed bounds";
                return false;
            }
            int realIndexes = (int)realIndexesRaw;
            int logicalIndexes = (int)logicalIndexesRaw;

            long position = t.RealIndexRecordsOffset
                + ((long)t.RealIndexRecordBytes * realIndexes)
                + ((long)c.BlockBytes * columns);
            if (position > stream.Length)
            {
                failure = "TableDef column blocks run past stream end";
                return false;
            }
            if (!TrySkipNames(stream, t, columns, ref position, out failure))
            {
                return false;
            }

            Span<byte> locatorBytes = stackalloc byte[4];
            for (int i = 0; i < realIndexes; i++)
            {
                long mapOff = position + r.OwnedMap.Offset;
                if (!stream.TryRead(mapOff, locatorBytes))
                {
                    failure = $"physical index {i} map locator runs past TableDef stream";
                    return false;
                }
                if (RowLocator.Decode(locatorBytes) == targetMap)
                {
                    matches.Add(mapOff);
                }
                position += r.PhysicalBlockBytes;
            }

            position += (long)logicalIndexes * r.LogicalBlockBytes;
            if (position > stream.Length)
            {
                failure = "TableDef logical index blocks run past stream end";
                return false;
            }
            if (!TrySkipNames(stream, t, logicalIndexes, ref position, out failure))
            {
                return false;
            }

            Span<byte> lvalRec = stackalloc byte[10];
            for (int i = 0; i < columns && stream.TryRead(position, lvalRec[..2]); i++)
            {
                ushort phys = (ushort)(lvalRec[0] | (lvalRec[1] << 8));
                if (phys == TableDefEncoder.StreamTerminator || !stream.TryRead(position, lvalRec))
                {
                    break;
                }
                if (RowLocator.Decode(lvalRec.Slice(2, 4)) == targetMap)
                {
                    matches.Add(position + 2);
                }
                if (RowLocator.Decode(lvalRec.Slice(6, 4)) == targetMap)
                {
                    matches.Add(position + 6);
                }
                position += lvalRec.Length;
            }
        }
        catch (FormatViolationException ex)
        {
            failure = ex.Message;
            return false;
        }

        if (matches.Count == 0)
        {
            failure = $"usage map locator {targetMap} was not found in TableDef";
            return false;
        }
        if (matches.Count > 1)
        {
            failure = $"usage map locator {targetMap} appears {matches.Count} times in TableDef (ambiguous relocation target)";
            return false;
        }
        logicalOffset = matches[0];
        return true;
    }

    /// <summary>
    /// Build 1 (contiguous) or 2 (continuation-straddling) physical page byte patches writing
    /// <paramref name="newLocator"/> at <paramref name="logicalOffset"/> in <paramref name="stream"/>.
    /// </summary>
    public static bool TryBuildLocatorPatches(
        TableDefSegmentView stream,
        long logicalOffset,
        RowLocator newLocator,
        out IReadOnlyList<(uint Page, int PageOffset, byte[] Bytes)> patches,
        out string? failure)
    {
        patches = [];
        failure = null;
        if (newLocator.Page > LargeFileMode.LargeFileMaxPageNumber)
        {
            failure = $"relocated usage map page {newLocator.Page} exceeds 24-bit RowLocator ceiling {LargeFileMode.LargeFileMaxPageNumber}";
            return false;
        }
        Span<byte> encoded = stackalloc byte[4];
        newLocator.Encode(encoded);

        var result = new List<(uint Page, int PageOffset, List<byte> Bytes)>(2);
        for (int b = 0; b < 4; b++)
        {
            if (stream.Locate(logicalOffset + b) is not { } loc)
            {
                failure = $"TableDef logical offset {logicalOffset + b} lies outside stream segments";
                return false;
            }
            if (result.Count > 0 && result[^1].Page == loc.Page && result[^1].PageOffset + result[^1].Bytes.Count == loc.PageOffset)
            {
                result[^1].Bytes.Add(encoded[b]);
            }
            else
            {
                result.Add((loc.Page, loc.PageOffset, [encoded[b]]));
            }
        }
        patches = [.. result.Select(static p => (p.Page, p.PageOffset, p.Bytes.ToArray()))];
        return true;
    }

    private static bool TrySkipNames(TableDefSegmentView stream, TableDefRules t, int count, ref long position, out string? failure)
    {
        failure = null;
        Span<byte> lenBytes = stackalloc byte[2];
        for (int i = 0; i < count; i++)
        {
            if (!stream.TryRead(position, lenBytes))
            {
                failure = $"TableDef name {i} length beyond stream";
                return false;
            }
            int length = lenBytes[0] | (lenBytes[1] << 8);
            if (length > TableDefDecoder.MaxNameBytes || length % 2 != 0 || position + t.NameLengthBytes + length > stream.Length)
            {
                failure = $"TableDef name {i} has invalid length {length}";
                return false;
            }
            position += t.NameLengthBytes + length;
        }
        return true;
    }
}