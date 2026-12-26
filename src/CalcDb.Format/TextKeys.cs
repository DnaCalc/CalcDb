// CalcDb's own implementation of the General-family Text key rules of II-05 §5 (§5.1 examples, §5.2 positions, §5.3
// surrogates and General 97) and §6's 255-unit input limit, compiled from the pinned resource data: A-01
// S-JACK-RES-GEN, S-JACK-RES-GEN-EXT, S-JACK-RES-GENLEG, S-JACK-RES-GENLEG-EXT, S-JACK-RES-GEN97 and
// S-JACK-RES-GEN97-MAP (third_party/jackcess). It is not derived from Jackcess source code (II-05 §13.1: selecting the
// resource data does not select Java implementations). The resources are Apache-2.0 data, recorded with their licence
// and notice in docs/work/licence-ledger.md. Rules the book leaves open are settled from native ACE index entries
// (R-SORT-3 fixtures, CalcDb.Isam.Tests NativeTextKeyTests) and named where they are applied.

using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace CalcDb.Format;

/// <summary>
/// Compiles the pinned resource text (II-05 §5 grammar) into a <see cref="SortDescriptor"/>: every one of the 65,536
/// UTF-16 code units gets a record once, records and payload slices are deduplicated, and the encoder only reads them.
/// All parsing and deduplication run directly over <see cref="ReadOnlySpan{T}"/> with pooled scratch tables so cold
/// startup performs zero per-line allocations (The Plan §3.2, RQ-PERF-01/02).
/// </summary>
internal static class SortTableCompiler
{
    /// <summary>Records in a base table: U+0000..U+00FF.</summary>
    private const int BaseRecords = 256;

    /// <summary>Records in an extended table: U+0100..U+FFFF without the 2,048 surrogate units (II-05 §5).</summary>
    private const int ExtendedRecords = 0x10000 - BaseRecords - 0x800;

    /// <summary>
    /// The Z later-flag values (II-05 §5: flags are 2 or 3, trailing 3 removed). The resource's third field is "1" or
    /// empty; the empty field is the common, removable value 3 and "1" (the small kana) is 2, so a small kana orders
    /// before its full-size form at that level.
    /// </summary>
    internal const byte FlagMarked = 2, FlagDefault = 3;

    /// <summary>General or General – Legacy: a 256-record base table and its extended table.</summary>
    public static SortDescriptor CompileGeneralFamily(
        TextSortFamily family,
        ReadOnlySpan<byte> baseCodes,
        ReadOnlySpan<byte> extCodes,
        IReadOnlyList<SortSourceIdentity> inputs)
    {
        if (family == TextSortFamily.General97)
        {
            throw new ArgumentException("General 97 has its own compiler", nameof(family));
        }

        ReadOnlySpan<byte> baseTrimmed = ValidateLines(baseCodes, BaseRecords, inputs[0].SourceId, out bool baseHasCr);
        ReadOnlySpan<byte> extTrimmed = ValidateLines(extCodes, ExtendedRecords, inputs[1].SourceId, out bool extHasCr);

        long totalInput = (long)baseCodes.Length + extCodes.Length;
        int estimatedRecords = (int)Math.Clamp(totalInput / 8, BaseRecords, 0x10000);
        int estimatedPayload = (int)Math.Clamp(totalInput / 2, 512, 262144);
        var builder = new Builder(estimatedRecords, estimatedPayload);
        try
        {
            var directory = new ushort[0x10000];
            Span<byte> scratch0 = stackalloc byte[byte.MaxValue];
            Span<byte> scratch1 = stackalloc byte[byte.MaxValue];
            Span<byte> cleanLine = stackalloc byte[256];

            int pos = 0;
            for (int c = 0; c < BaseRecords; c++)
            {
                ReadOnlySpan<byte> line = NextLine(baseTrimmed, ref pos, baseHasCr, cleanLine);
                ParsedRecord p = Parse(line, inputs[0].SourceId, c, scratch0, scratch1);
                directory[c] = builder.Add(p.Class, p.Inline, p.Extra, p.Unprintable, p.Modifier, p.Flag);
            }

            pos = 0;
            for (int i = 0; i < ExtendedRecords; i++)
            {
                ReadOnlySpan<byte> line = NextLine(extTrimmed, ref pos, extHasCr, cleanLine);
                int c = BaseRecords + i;
                c += c >= 0xD800 ? 0x800 : 0;
                ParsedRecord p = Parse(line, inputs[1].SourceId, i, scratch0, scratch1);
                directory[c] = builder.Add(p.Class, p.Inline, p.Extra, p.Unprintable, p.Modifier, p.Flag);
            }

            for (int c = 0xD800; c <= 0xDFFF; c++)
            {
                directory[c] = family == TextSortFamily.General
                    ? AddGeneralSurrogate(ref builder, (char)c)
                    : builder.Add(TextRecordClass.Ignored, [], [], [], 0, 0);
            }

            return builder.Build(family, inputs, directory);
        }
        finally
        {
            builder.Dispose();
        }
    }

    /// <summary>
    /// General 97: the 256-record base table, and the sparse mapping of extended units onto base records (II-05 §5.3);
    /// an unmapped extended unit, surrogates included, is ignored.
    /// </summary>
    public static SortDescriptor CompileGeneral97(
        ReadOnlySpan<byte> baseCodes,
        ReadOnlySpan<byte> mappings,
        IReadOnlyList<SortSourceIdentity> inputs)
    {
        ReadOnlySpan<byte> baseTrimmed = ValidateLines(baseCodes, BaseRecords, inputs[0].SourceId, out bool baseHasCr);
        var builder = new Builder(BaseRecords, 512);
        try
        {
            Span<ushort> baseRecords = stackalloc ushort[BaseRecords];
            Span<byte> scratch0 = stackalloc byte[byte.MaxValue];
            Span<byte> scratch1 = stackalloc byte[byte.MaxValue];
            Span<byte> cleanLine = stackalloc byte[256];

            int pos = 0;
            for (int c = 0; c < BaseRecords; c++)
            {
                ReadOnlySpan<byte> line = NextLine(baseTrimmed, ref pos, baseHasCr, cleanLine);
                ParsedRecord p = Parse(line, inputs[0].SourceId, c, scratch0, scratch1);
                if (p.Class is not (TextRecordClass.Ignored or TextRecordClass.Simple or TextRecordClass.International or TextRecordClass.Significant))
                {
                    throw new InvalidDataException($"{inputs[0].SourceId} record {c}: class {p.Class} is not in the General 97 grammar");
                }
                if (p.Class == TextRecordClass.International && (p.Extra.Length != 1 || p.Extra[0] > 0x0F))
                {
                    throw new InvalidDataException($"{inputs[0].SourceId} record {c}: a General 97 secondary is one nibble");
                }
                baseRecords[c] = builder.Add(p.Class, p.Inline, p.Extra, p.Unprintable, p.Modifier, p.Flag);
            }

            var directory = new ushort[0x10000];
            ushort ignored = builder.Add(TextRecordClass.Ignored, [], [], [], 0, 0);
            directory.AsSpan(BaseRecords).Fill(ignored);
            baseRecords.CopyTo(directory);

            ReadOnlySpan<byte> mapTrimmed = ValidateLines(mappings, -1, inputs[1].SourceId, out bool mapHasCr);
            pos = 0;
            while (true)
            {
                bool hasMore = TryNextLine(mapTrimmed, ref pos, mapHasCr, cleanLine, out ReadOnlySpan<byte> line);
                int comma = line.IndexOf((byte)',');
                if (comma < 0
                    || !int.TryParse(line[..comma], NumberStyles.Integer, CultureInfo.InvariantCulture, out int unit)
                    || !int.TryParse(line[(comma + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int target)
                    || unit < BaseRecords || unit > 0xFFFF || target is < 0 or >= BaseRecords)
                {
                    throw new InvalidDataException($"{inputs[1].SourceId}: mapping '{Encoding.ASCII.GetString(line)}' is not unit,base-record");
                }
                directory[unit] = baseRecords[target];
                if (!hasMore)
                {
                    break;
                }
            }

            return builder.Build(TextSortFamily.General97, inputs, directory);
        }
        finally
        {
            builder.Dispose();
        }
    }

    /// <summary>
    /// General's computed weight of a surrogate unit (II-05 §5.3 table): a big-endian 16-bit primary and secondary 3F,
    /// from the unit alone, never from the pair's scalar; high units U+D880..U+DB7F are ignored.
    /// </summary>
    private static ushort AddGeneralSurrogate(ref Builder builder, char c)
    {
        int weight;
        byte secondary;
        if (c <= 0xDBFF)
        {
            (weight, secondary) = c switch
            {
                <= '\uD83F' => (c - 10238, (byte)0x3F),
                <= '\uD87F' => (c + 9666, (byte)0x3E),
                <= '\uDB7F' => (-1, (byte)0),
                _ => (c + 9090, (byte)0x3E),
            };
        }
        else
        {
            int offset = c - 0xDC00;
            int subtract = offset switch
            {
                <= 7 => 9992,
                <= 261 => 9990,
                <= 515 => 9988,
                <= 769 => 9986,
                _ => 9984,
            };
            (weight, secondary) = (c - subtract, (byte)0x3F);
        }
        if (weight < 0)
        {
            return builder.Add(TextRecordClass.Ignored, [], [], [], 0, 0);
        }
        Span<byte> inline = [(byte)(weight >> 8), (byte)weight];
        Span<byte> extra = [secondary];
        return builder.Add(TextRecordClass.International, inline, extra, [], 0, 0);
    }

    /// <summary>One parsed resource record referencing stack scratch spans before deduplication.</summary>
    private readonly ref struct ParsedRecord(
        TextRecordClass recordClass,
        ReadOnlySpan<byte> inline,
        ReadOnlySpan<byte> extra,
        ReadOnlySpan<byte> unprintable,
        byte modifier,
        byte flag)
    {
        public TextRecordClass Class { get; } = recordClass;
        public ReadOnlySpan<byte> Inline { get; } = inline;
        public ReadOnlySpan<byte> Extra { get; } = extra;
        public ReadOnlySpan<byte> Unprintable { get; } = unprintable;
        public byte Modifier { get; } = modifier;
        public byte Flag { get; } = flag;

        public static ParsedRecord Ignored => new(TextRecordClass.Ignored, [], [], [], 0, 0);
    }

    /// <summary>
    /// One record of the II-05 §5 grammar: a class letter, then comma-separated hex fields (an odd-length field has an
    /// implicit leading zero nibble). S primary; I primary,secondary; U unprintable code; P modifier; Z
    /// primary,secondary,flag ("1" or empty); G a General 97 significant primary; X nothing.
    /// </summary>
    private static ParsedRecord Parse(
        ReadOnlySpan<byte> line,
        string source,
        int index,
        Span<byte> scratch0,
        Span<byte> scratch1)
    {
        if (line.Length == 0)
        {
            throw new InvalidDataException($"{source} record {index} is empty");
        }

        ReadOnlySpan<byte> rest = line[1..];
        switch (line[0])
        {
            case (byte)'X' when line.Length == 1:
                return ParsedRecord.Ignored;

            case (byte)'S':
                return new ParsedRecord(TextRecordClass.Simple, DecodeHex(FirstField(rest), scratch0, line, source, index), [], [], 0, 0);

            case (byte)'G':
                return new ParsedRecord(TextRecordClass.Significant, DecodeHex(FirstField(rest), scratch0, line, source, index), [], [], 0, 0);

            case (byte)'I':
                {
                    int c1 = rest.IndexOf((byte)',');
                    if (c1 < 0)
                    {
                        throw InvalidRecord(source, index, line, "unknown record shape");
                    }
                    ReadOnlySpan<byte> f1 = rest[(c1 + 1)..];
                    if (f1.Contains((byte)','))
                    {
                        throw InvalidRecord(source, index, line, "unknown record shape");
                    }
                    return new ParsedRecord(
                        TextRecordClass.International,
                        DecodeHex(rest[..c1], scratch0, line, source, index),
                        DecodeHex(f1, scratch1, line, source, index),
                        [],
                        0,
                        0);
                }

            case (byte)'U':
                return new ParsedRecord(TextRecordClass.Unprintable, [], [], DecodeHex(FirstField(rest), scratch0, line, source, index), 0, 0);

            case (byte)'P':
                {
                    ReadOnlySpan<byte> f0 = FirstField(rest);
                    if (f0.Length is 0 or > 2)
                    {
                        throw InvalidRecord(source, index, line, "modifier must be a single byte");
                    }
                    ReadOnlySpan<byte> mod = DecodeHex(f0, scratch0, line, source, index);
                    return new ParsedRecord(TextRecordClass.UnprintableModifier, [], [], [], mod[0], 0);
                }

            case (byte)'Z':
                {
                    int c1 = rest.IndexOf((byte)',');
                    if (c1 < 0)
                    {
                        throw InvalidRecord(source, index, line, "unknown record shape");
                    }
                    ReadOnlySpan<byte> after1 = rest[(c1 + 1)..];
                    int c2 = after1.IndexOf((byte)',');
                    if (c2 < 0)
                    {
                        throw InvalidRecord(source, index, line, "unknown record shape");
                    }
                    ReadOnlySpan<byte> f2 = after1[(c2 + 1)..];
                    byte flag;
                    if (f2.Length == 0)
                    {
                        flag = FlagDefault;
                    }
                    else if (f2.Length == 1 && f2[0] == (byte)'1')
                    {
                        flag = FlagMarked;
                    }
                    else
                    {
                        throw InvalidRecord(source, index, line, "unknown record shape");
                    }
                    return new ParsedRecord(
                        TextRecordClass.InternationalFlagged,
                        DecodeHex(rest[..c1], scratch0, line, source, index),
                        DecodeHex(after1[..c2], scratch1, line, source, index),
                        [],
                        0,
                        flag);
                }

            default:
                throw InvalidRecord(source, index, line, "unknown record shape");
        }
    }

    private static ReadOnlySpan<byte> FirstField(ReadOnlySpan<byte> rest)
    {
        int comma = rest.IndexOf((byte)',');
        return comma < 0 ? rest : rest[..comma];
    }

    private static ReadOnlySpan<byte> DecodeHex(
        ReadOnlySpan<byte> field,
        Span<byte> dest,
        ReadOnlySpan<byte> line,
        string source,
        int index)
    {
        if (field.Length == 0)
        {
            return [];
        }

        int byteCount = (int)(((uint)field.Length + 1u) >> 1);
        if (byteCount > dest.Length)
        {
            for (int i = 0; i < field.Length; i++)
            {
                if (HexNibble(field[i]) < 0)
                {
                    throw InvalidRecord(source, index, line, "invalid hex field");
                }
            }
            throw new OverflowException($"Hex field decoded length {byteCount} exceeds {dest.Length} bytes");
        }

        int src = 0;
        int dst = 0;
        if ((field.Length & 1) != 0)
        {
            int lo = HexNibble(field[src++]);
            if (lo < 0)
            {
                throw InvalidRecord(source, index, line, "invalid hex field");
            }
            dest[dst++] = (byte)lo;
        }

        while (src < field.Length)
        {
            int hi = HexNibble(field[src++]);
            int lo = HexNibble(field[src++]);
            if ((hi | lo) < 0)
            {
                throw InvalidRecord(source, index, line, "invalid hex field");
            }
            dest[dst++] = (byte)((hi << 4) | lo);
        }

        return dest[..dst];
    }

    private static int HexNibble(byte b)
    {
        uint d = (uint)(b - (byte)'0');
        if (d <= 9)
        {
            return (int)d;
        }
        uint a = (uint)((b | 0x20) - (byte)'a');
        if (a <= 5)
        {
            return (int)(a + 10);
        }
        return -1;
    }

    private static InvalidDataException InvalidRecord(string source, int index, ReadOnlySpan<byte> line, string reason) =>
        new($"{source} record {index} '{Encoding.ASCII.GetString(line)}': {reason}");

    /// <summary>
    /// Trims trailing LF/CR terminators (matching <c>.Replace("\r", "").TrimEnd('\n').Split('\n')</c>) and validates
    /// the line count when <paramref name="expected"/> is non-negative.
    /// </summary>
    private static ReadOnlySpan<byte> ValidateLines(ReadOnlySpan<byte> text, int expected, string source, out bool hasCarriageReturn)
    {
        int end = text.Length;
        while (end > 0 && text[end - 1] is (byte)'\n' or (byte)'\r')
        {
            end--;
        }
        ReadOnlySpan<byte> trimmed = text[..end];
        if (expected >= 0)
        {
            int count = trimmed.Count((byte)'\n') + 1;
            if (count != expected)
            {
                throw new InvalidDataException($"{source}: {count} records, not {expected}");
            }
        }
        hasCarriageReturn = trimmed.Contains((byte)'\r');
        return trimmed;
    }

    private static ReadOnlySpan<byte> NextLine(ReadOnlySpan<byte> trimmed, ref int pos, bool hasCarriageReturn, Span<byte> cleanBuf)
    {
        _ = TryNextLine(trimmed, ref pos, hasCarriageReturn, cleanBuf, out ReadOnlySpan<byte> line);
        return line;
    }

    private static bool TryNextLine(
        ReadOnlySpan<byte> trimmed,
        ref int pos,
        bool hasCarriageReturn,
        Span<byte> cleanBuf,
        out ReadOnlySpan<byte> line)
    {
        int nl = trimmed[pos..].IndexOf((byte)'\n');
        bool hasMore;
        if (nl < 0)
        {
            line = trimmed[pos..];
            pos = trimmed.Length;
            hasMore = false;
        }
        else
        {
            line = trimmed.Slice(pos, nl);
            pos += nl + 1;
            hasMore = true;
        }

        if (hasCarriageReturn)
        {
            line = StripCarriageReturns(line, cleanBuf);
        }
        return hasMore;
    }

    private static ReadOnlySpan<byte> StripCarriageReturns(ReadOnlySpan<byte> line, Span<byte> cleanBuf)
    {
        line = line.TrimEnd((byte)'\r');
        if (!line.Contains((byte)'\r'))
        {
            return line;
        }
        Span<byte> dst = line.Length <= cleanBuf.Length ? cleanBuf : new byte[line.Length];
        int written = 0;
        for (int i = 0; i < line.Length; i++)
        {
            byte b = line[i];
            if (b != (byte)'\r')
            {
                dst[written++] = b;
            }
        }
        return dst[..written];
    }

    /// <summary>
    /// Deduplicates records and payload slices into one pool using open-addressed tables over pooled scratch arrays,
    /// preserving the exact first-seen insertion order of records and payload slices.
    /// </summary>
    private struct Builder
    {
        private TextRecord[] _records;
        private int _recordCount;
        private int[] _recordBuckets;
        private int _recordMask;
        private int _recordGrowAt;

        private byte[] _payload;
        private int _payloadLength;
        private ulong[] _sliceTable;
        private int _sliceMask;
        private int _sliceCount;
        private int _sliceGrowAt;

        public Builder(int initialRecords, int initialPayload)
        {
            int recordCapacity = Math.Max(initialRecords, 16);
            int bucketCapacity = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(16L, ((long)recordCapacity * 10 / 7) + 1));

            _records = null!;
            _recordBuckets = null!;
            _payload = null!;
            _sliceTable = null!;
            _recordCount = 0;
            _payloadLength = 0;
            _sliceCount = 0;
            _recordMask = bucketCapacity - 1;
            _recordGrowAt = (int)((long)bucketCapacity * 7 / 10);
            _sliceMask = bucketCapacity - 1;
            _sliceGrowAt = (int)((long)bucketCapacity * 7 / 10);

            try
            {
                _records = ArrayPool<TextRecord>.Shared.Rent(recordCapacity);
                _recordBuckets = ArrayPool<int>.Shared.Rent(bucketCapacity);
                Array.Clear(_recordBuckets, 0, bucketCapacity);
                _payload = ArrayPool<byte>.Shared.Rent(Math.Max(initialPayload, 256));
                _sliceTable = ArrayPool<ulong>.Shared.Rent(bucketCapacity);
                Array.Clear(_sliceTable, 0, bucketCapacity);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public ushort Add(
            TextRecordClass recordClass,
            ReadOnlySpan<byte> inline,
            ReadOnlySpan<byte> extra,
            ReadOnlySpan<byte> unprintable,
            byte modifier,
            byte flag)
        {
            var record = new TextRecord(
                recordClass,
                Slice(inline), checked((byte)inline.Length),
                Slice(extra), checked((byte)extra.Length),
                Slice(unprintable), checked((byte)unprintable.Length),
                modifier, flag);

            int mask = _recordMask;
            int slot = (int)HashRecord(in record) & mask;
            int[] buckets = _recordBuckets;
            TextRecord[] records = _records;

            while (true)
            {
                int stored = buckets[slot];
                if (stored == 0)
                {
                    break;
                }
                int existingIndex = stored - 1;
                if (records[existingIndex] == record)
                {
                    return (ushort)existingIndex;
                }
                slot = (slot + 1) & mask;
            }

            int index = _recordCount;
            if (index >= ushort.MaxValue)
            {
                throw new InvalidDataException($"Sort table exceeds compact directory capacity of {ushort.MaxValue} distinct records.");
            }
            if (index == records.Length)
            {
                GrowRecords();
                records = _records;
            }
            records[index] = record;
            _recordCount = index + 1;
            buckets[slot] = index + 1;

            if (_recordCount >= _recordGrowAt)
            {
                GrowRecordBuckets();
            }
            return (ushort)index;
        }

        private int Slice(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length == 0)
            {
                return 0;
            }

            int mask = _sliceMask;
            int slot = (int)HashBytes(bytes) & mask;
            ulong[] table = _sliceTable;
            byte[] payload = _payload;

            while (true)
            {
                ulong entry = table[slot];
                if (entry == 0)
                {
                    break;
                }
                int existingLen = (int)(uint)entry;
                if (existingLen == bytes.Length)
                {
                    int existingStart = (int)(entry >> 32);
                    if (payload.AsSpan(existingStart, existingLen).SequenceEqual(bytes))
                    {
                        return existingStart;
                    }
                }
                slot = (slot + 1) & mask;
            }

            int start = _payloadLength;
            int nextLength = checked(start + bytes.Length);
            EnsurePayloadCapacity(nextLength);
            bytes.CopyTo(_payload.AsSpan(start));
            _payloadLength = nextLength;

            table[slot] = ((ulong)(uint)start << 32) | (uint)bytes.Length;
            _sliceCount++;
            if (_sliceCount >= _sliceGrowAt)
            {
                GrowSliceTable();
            }
            return start;
        }

        private void EnsurePayloadCapacity(int required)
        {
            if (required <= _payload.Length)
            {
                return;
            }
            int newCapacity = Math.Max(checked(_payload.Length * 2), required);
            byte[] next = ArrayPool<byte>.Shared.Rent(newCapacity);
            _payload.AsSpan(0, _payloadLength).CopyTo(next);
            ArrayPool<byte>.Shared.Return(_payload);
            _payload = next;
        }

        private void GrowRecords()
        {
            int newCapacity = checked(_records.Length * 2);
            TextRecord[] next = ArrayPool<TextRecord>.Shared.Rent(newCapacity);
            _records.AsSpan(0, _recordCount).CopyTo(next);
            ArrayPool<TextRecord>.Shared.Return(_records);
            _records = next;
        }

        private void GrowRecordBuckets()
        {
            int oldCapacity = _recordMask + 1;
            int newCapacity = checked(oldCapacity * 2);
            int newMask = newCapacity - 1;
            int[] newBuckets = ArrayPool<int>.Shared.Rent(newCapacity);
            Array.Clear(newBuckets, 0, newCapacity);

            int[] oldBuckets = _recordBuckets;
            TextRecord[] records = _records;
            for (int i = 0; i < oldCapacity; i++)
            {
                int stored = oldBuckets[i];
                if (stored == 0)
                {
                    continue;
                }
                int index = stored - 1;
                int slot = (int)HashRecord(in records[index]) & newMask;
                while (newBuckets[slot] != 0)
                {
                    slot = (slot + 1) & newMask;
                }
                newBuckets[slot] = stored;
            }

            ArrayPool<int>.Shared.Return(oldBuckets);
            _recordBuckets = newBuckets;
            _recordMask = newMask;
            _recordGrowAt = (int)((long)newCapacity * 7 / 10);
        }

        private void GrowSliceTable()
        {
            int oldCapacity = _sliceMask + 1;
            int newCapacity = checked(oldCapacity * 2);
            int newMask = newCapacity - 1;
            ulong[] newTable = ArrayPool<ulong>.Shared.Rent(newCapacity);
            Array.Clear(newTable, 0, newCapacity);

            ulong[] oldTable = _sliceTable;
            byte[] payload = _payload;
            for (int i = 0; i < oldCapacity; i++)
            {
                ulong entry = oldTable[i];
                if (entry == 0)
                {
                    continue;
                }
                int start = (int)(entry >> 32);
                int len = (int)(uint)entry;
                int slot = (int)HashBytes(payload.AsSpan(start, len)) & newMask;
                while (newTable[slot] != 0)
                {
                    slot = (slot + 1) & newMask;
                }
                newTable[slot] = entry;
            }

            ArrayPool<ulong>.Shared.Return(oldTable);
            _sliceTable = newTable;
            _sliceMask = newMask;
            _sliceGrowAt = (int)((long)newCapacity * 7 / 10);
        }

        public readonly SortDescriptor Build(TextSortFamily family, IReadOnlyList<SortSourceIdentity> inputs, ushort[] directory) =>
            new(
                family,
                inputs,
                directory,
                _records.AsSpan(0, _recordCount).ToArray(),
                _payload.AsSpan(0, _payloadLength).ToArray());

        public void Dispose()
        {
            if (_records is not null)
            {
                ArrayPool<TextRecord>.Shared.Return(_records);
                _records = null!;
            }
            if (_recordBuckets is not null)
            {
                ArrayPool<int>.Shared.Return(_recordBuckets);
                _recordBuckets = null!;
            }
            if (_sliceTable is not null)
            {
                ArrayPool<ulong>.Shared.Return(_sliceTable);
                _sliceTable = null!;
            }
            if (_payload is not null)
            {
                ArrayPool<byte>.Shared.Return(_payload);
                _payload = null!;
            }
        }

        private static uint HashBytes(ReadOnlySpan<byte> bytes)
        {
            uint h = 2166136261u;
            for (int i = 0; i < bytes.Length; i++)
            {
                h = (h ^ bytes[i]) * 16777619u;
            }
            h ^= h >> 16;
            h *= 0x7FEB352Du;
            h ^= h >> 15;
            h *= 0x846CA68Bu;
            h ^= h >> 16;
            return h;
        }

        private static uint HashRecord(in TextRecord r)
        {
            uint h = (uint)r.Class
                ^ ((uint)r.InlineLength << 8)
                ^ ((uint)r.ExtraLength << 16)
                ^ ((uint)r.UnprintableLength << 24);
            h = (h * 0x9E3779B1u) ^ (uint)r.InlineStart;
            h = (h * 0x9E3779B1u) ^ (uint)r.ExtraStart;
            h = (h * 0x9E3779B1u) ^ (uint)r.UnprintableStart;
            h = (h * 0x9E3779B1u) ^ ((uint)r.Modifier | ((uint)r.Flag << 8));
            h ^= h >> 16;
            h *= 0x7FEB352Du;
            h ^= h >> 15;
            return h;
        }
    }
}

/// <summary>
/// The Text and Memo field payload of an index key under a General-family <see cref="SortDescriptor"/> (II-05 §5;
/// W-04/weight-tables-per-sort-order). The payload follows the 7F/80 field marker the caller writes. It is built in the
/// caller's span with stack scratch for the secondary, later-flag and positional streams up to a few thousand units; a
/// longer Seek argument (<see cref="TextKeyExtent.WholeSeekArgument"/>) takes its scratch from the shared array pool.
/// Nothing is allocated per call in the steady state.
/// </summary>
internal static class TextKeys
{
    /// <summary>The reference retains at most this many UTF-16 units before trailing-space removal (II-05 §5).</summary>
    public const int MaxIndexedUnits = 255;

    /// <summary>The secondary placeholder of a primary character without its own secondary (II-05 §5).</summary>
    private const byte Placeholder = 0x02;

    /// <summary>The end-of-level byte between the General-family sections (II-05 §5).</summary>
    private const byte Level = 0x01;

    /// <summary>The fixed byte between a positional entry's position and its code (II-05 §5.2 witness 80 0B 06 03).</summary>
    private const byte PositionalScript = 0x06;

    /// <summary>The bit set on every position (II-05 §5.2: 0x8000 | (7 + 4 × offset)).</summary>
    private const int PositionBase = 0x8000 | 7;

    /// <summary>
    /// Largest positional offset encoded in the native 2-byte form (0x8007 + 4 * 8189 = 0xFFFB &lt; 0xFFFF).
    /// Stored index keys (IndexedPrefix, at most 255 units) always stay well below this bound; whole-string
    /// comparisons beyond 8,189 primary positions use the 0xFFFF sentinel plus a 4-byte big-endian offset so
    /// positional weights never wrap modulo 65,536 while preserving exact lexicographical order (II-05 §5.2, R-SORT-3).
    /// </summary>
    private const int MaxInlinePositionOffset = ((0xFFFF - PositionBase) / 4) - 1;

    private const ushort WidePositionSentinel = 0xFFFF;
    private const int InlinePositionalHeaderBytes = 3;
    private const int WidePositionalHeaderBytes = 7;

    /// <summary>Two-bit later flags per packed byte, and the high bits 10 every packed byte carries (II-05 §5).</summary>
    private const int FlagsPerByte = 3;

    private const byte PackedFlagBits = 0x80;

    /// <summary>The suffix repeat count r = ceil(n / 7) for n flagged characters (II-05 §5).</summary>
    private const int FlagsPerSuffixUnit = 7;

    /// <summary>
    /// The retained prefix of a value: at most <see cref="MaxIndexedUnits"/> units, then trailing U+0020 removed (and only
    /// U+0020: other whitespace and NUL are kept; a surrogate pair at the cut can be split). General 97 takes the same
    /// prefix (the book states the rule for General and General – Legacy only; see the W-04 report).
    /// </summary>
    public static ReadOnlySpan<char> Indexed(ReadOnlySpan<char> text) =>
        text[..Math.Min(text.Length, MaxIndexedUnits)].TrimEnd(' ');

    /// <summary>The units a key takes from <paramref name="text"/>: the indexed prefix, or the whole value less its trailing U+0020.</summary>
    public static ReadOnlySpan<char> KeyUnits(ReadOnlySpan<char> text, TextKeyExtent extent) =>
        extent == TextKeyExtent.WholeSeekArgument ? text.TrimEnd(' ') : Indexed(text);

    /// <summary>
    /// The most bytes <see cref="Encode"/> writes for a value of <paramref name="units"/> key units under this table:
    /// every unit at the table's widest primary, secondary and positional record, the later-flag stream and suffix, the
    /// level bytes, the final 00 and the descending terminator.
    /// </summary>
    public static int MaxPayloadBytes(SortDescriptor sort, int units = MaxIndexedUnits)
    {
        if (sort.Family == TextSortFamily.General97)
        {
            return (units * sort.MaxInlineBytes) + ((units + 2 + 1) / 2);
        }
        int flagged = (units + FlagsPerByte - 1) / FlagsPerByte;
        int suffix = 3 + (2 * ((units + FlagsPerSuffixUnit - 1) / FlagsPerSuffixUnit));
        return (units * (sort.MaxInlineBytes + SecondaryPerUnit(sort) + PositionalEntryBytes(sort, units))) + flagged + suffix + 8;
    }

    /// <summary>The most secondary bytes one unit writes: its own secondary, or one placeholder per primary weight.</summary>
    private static int SecondaryPerUnit(SortDescriptor sort) => Math.Max(Math.Max(sort.MaxExtraBytes, sort.MaxInlineBytes), 1);

    /// <summary>The most positional bytes one unprintable unit can write for a string of <paramref name="units"/> UTF-16 code units.</summary>
    private static int PositionalEntryBytes(SortDescriptor sort, int units) =>
        (((long)units * Math.Max(sort.MaxInlineBytes, 1)) > MaxInlinePositionOffset
            ? WidePositionalHeaderBytes
            : InlinePositionalHeaderBytes) + sort.MaxUnprintableBytes;

    /// <summary>
    /// Write the payload of <paramref name="text"/> (after the field marker) at the start of <paramref name="dest"/>, at
    /// least <see cref="MaxPayloadBytes"/> long for the units <see cref="KeyUnits"/> takes, and return its length.
    /// </summary>
    public static int Encode(SortDescriptor sort, ReadOnlySpan<char> text, bool ascending, Span<byte> dest, TextKeyExtent extent = TextKeyExtent.IndexedPrefix)
    {
        ReadOnlySpan<char> units = KeyUnits(text, extent);
        return sort.Family == TextSortFamily.General97
            ? EncodeGeneral97(sort, units, ascending, dest)
            : EncodeGeneral(sort, units, ascending, dest);
    }

    internal static int EncodeLocale(TextSortOrder localeOrder, ReadOnlySpan<char> units, bool ascending, Span<byte> dest, bool reverseFrenchSecondary = true) =>
        EncodeGeneral(SortDescriptors.GeneralLegacy, units, ascending, dest, localeOrder, reverseFrenchSecondary);

    /// <summary>Stack scratch up to this many bytes; a longer Seek argument rents it, so no BSTR length overflows the stack.</summary>
    private const int StackScratchBytes = 8192;

    /// <summary>
    /// General and General – Legacy (II-05 §5): primary bytes, 01, the secondary stream with trailing 00..02 removed;
    /// then, only when there are later flags or positional entries, 01 01, the packed flags and their suffix (FF before
    /// a positional section), 01 and the positional entries; then 00. Descending complements that whole payload and
    /// appends an uncomplemented 00.
    /// </summary>
    private static int EncodeGeneral(SortDescriptor sort, ReadOnlySpan<char> units, bool ascending, Span<byte> dest, TextSortOrder? localeOrder = null, bool reverseFrenchSecondary = true)
    {
        int secondaryBytes = units.Length * SecondaryPerUnit(sort), positionalBytes = units.Length * PositionalEntryBytes(sort, units.Length);
        int scratchBytes = secondaryBytes + units.Length + positionalBytes;
        byte[]? rented = scratchBytes > StackScratchBytes ? ArrayPool<byte>.Shared.Rent(scratchBytes) : null;
        Span<byte> scratch = rented is null ? stackalloc byte[scratchBytes] : rented.AsSpan(0, scratchBytes);
        try
        {
            return EncodeGeneral(sort, units, ascending, dest, scratch[..secondaryBytes], scratch.Slice(secondaryBytes, units.Length), scratch[(secondaryBytes + units.Length)..], localeOrder, reverseFrenchSecondary);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    private static int EncodeGeneral(SortDescriptor sort, ReadOnlySpan<char> units, bool ascending, Span<byte> dest, Span<byte> secondary, Span<byte> flags, Span<byte> positional, TextSortOrder? localeOrder = null, bool reverseFrenchSecondary = true)
    {
        int p = 0, s = 0, f = 0, u = 0;

        // II-05 §5.2: a position counts the character records that emitted primary bytes before it (one per record,
        // however many weights its expansion has), plus any secondary prefix a leading modifier created.
        int offset = 0;
        // The last primary written (its start and length in dest) and, when it was a kana, its first-level flag, for the
        // prolonged sound mark (SORT-DERIVE, b999).
        int lastPrimary = -1, lastPrimaryLength = 0;
        bool lastKana = false;
        byte lastKanaFlag = 0;
        bool kanaLevel = false;
        for (int idx = 0; idx < units.Length; idx++)
        {
            char c = units[idx];
            if (localeOrder is { } loc && LocaleTextKeys.TryGetOverride(loc, units, idx, out LocaleTextKeys.OverrideWeight ov))
            {
                lastPrimary = p;
                lastPrimaryLength = ov.PrimaryLength;
                lastKana = false;
                dest[p++] = ov.Primary0;
                if (ov.PrimaryLength > 1)
                {
                    dest[p++] = ov.Primary1;
                }
                if (ov.PrimaryLength > 2)
                {
                    dest[p++] = ov.Primary2;
                }
                for (int si = 0; si < ov.SecondaryCount; si++)
                {
                    secondary[s++] = ov.Secondary;
                }
                offset += ov.SecondaryCount;
                idx += ov.AdvanceChars - 1;
                continue;
            }
            if (sort.Family is TextSortFamily.GeneralLegacy or TextSortFamily.General && c is ProlongedMark or HalfwidthProlongedMark)
            {
                // R-SORT-3 SORT-DERIVE (b999; qualified.md "SORT-CHECK key bytes (b999)"; r-sort-3c, r-sort-3d): the mark
                // has no weight of its own. At the start it is FF FF; after a kana it takes the primary of that kana's
                // vowel (kana primaries run in rows of eight from 02: 7F 0B キ gives 7F 03 イ; ン 7F 80 gives itself),
                // copies the kana's later flag and marks the kana level 3; after anything else it repeats the last
                // primary. Its secondary is a placeholder.
                int at = p;
                if (lastPrimary < 0)
                {
                    dest[p++] = 0xFF;
                    dest[p++] = 0xFF;
                }
                else if (lastKana)
                {
                    byte row = dest[lastPrimary + 1];
                    dest[p++] = dest[lastPrimary];
                    dest[p++] = row is >= 0x02 and < 0x80 ? (byte)(0x02 + ((row - 0x02) & 7)) : row;
                    flags[f++] = (byte)(lastKanaFlag | (KanaLevelMark << KanaLevelShift));
                    kanaLevel = true;
                }
                else
                {
                    dest.Slice(lastPrimary, lastPrimaryLength).CopyTo(dest[p..]);
                    p += lastPrimaryLength;
                }
                lastPrimary = at;
                lastPrimaryLength = p - at;
                secondary[s++] = Placeholder;
                offset++;
                continue;
            }
            ref readonly TextRecord r = ref sort.RecordOf(c);
            if (r.Class is TextRecordClass.Simple or TextRecordClass.International or TextRecordClass.InternationalFlagged)
            {
                lastPrimary = p;
                lastPrimaryLength = r.InlineLength;
                lastKana = r.Class == TextRecordClass.InternationalFlagged && r.InlineLength == 2 && sort.Payload(r.InlineStart, 1)[0] == KanaScript;
                lastKanaFlag = r.Flag;
            }
            switch (r.Class)
            {
                case TextRecordClass.Simple:
                    sort.Payload(r.InlineStart, r.InlineLength).CopyTo(dest[p..]);
                    p += r.InlineLength;
                    // General – Legacy writes one placeholder per primary letter in an expansion (Æé, æé, Œé, ße, ĳé keep two
                    // before é's 0E, r-sort-3c/create-accdb), whereas 2-byte single punctuation/symbol weights such as '_' (2B 03,
                    // first byte < 0x4A) write one placeholder (r-q63-ready-gate 0185fad55b.a1 TBig P53/P54).
                    // General (1033/1) writes one placeholder per 2-byte primary weight in a multi-weight expansion (Æé, Œé keep
                    // two 02 placeholders before é's 0E: evidence/r-q90-ready-gate/sort-kana-and-general97-write-keys-accdb-mdb
                    // 72f3b3a08e.a1 p1-256).
                    int placeholders = sort.SimplePlaceholderCount(in r);
                    secondary.Slice(s, placeholders).Fill(Placeholder);
                    s += placeholders;
                    offset += placeholders;
                    break;
                case TextRecordClass.International:
                case TextRecordClass.InternationalFlagged:
                    sort.Payload(r.InlineStart, r.InlineLength).CopyTo(dest[p..]);
                    p += r.InlineLength;
                    if (r.ExtraLength == 0)
                    {
                        secondary[s++] = Placeholder;
                    }
                    else
                    {
                        sort.Payload(r.ExtraStart, r.ExtraLength).CopyTo(secondary[s..]);
                        s += r.ExtraLength;
                    }
                    if (r.Class == TextRecordClass.InternationalFlagged)
                    {
                        flags[f++] = (byte)(r.Flag | (KanaLevelDefault << KanaLevelShift));
                    }
                    offset++;
                    break;
                case TextRecordClass.UnprintableModifier:
                    // II-05 §5: the modifier adds to the preceding secondary; with none, it starts a tracked prefix
                    // holding the modifier itself (ACE: U+0301 alone is 7F 01 0C 00 under General – Legacy,
                    // r-sort-3/create-corpus-accdb), which a later position counts.
                    byte modifier = localeOrder is { } modLoc && LocaleTextKeys.TryGetModifierOverride(modLoc, c, out byte modOverride)
                        ? modOverride
                        : r.Modifier;
                    if (s > 0)
                    {
                        // ACE 16 wraps stacked combining-mark secondary weights modulo 256 (unsigned byte wrap, NOT
                        // saturating): e.g. 'e' + 22x U+0301 gives 0x02 + 22*0x0C = 0x10A -> 0x0A, sorting before
                        // 1x U+0301 = 0x0E (R-SORT-3, II-05, BUG-REV-092;
                        // evidence/r-q80-ready-gate/stacked-combining-marks-index-accdb d744886997.a1 IX_S leaf p45).
                        secondary[s - 1] = unchecked((byte)(secondary[s - 1] + modifier));
                    }
                    else
                    {
                        secondary[s++] = modifier;
                    }
                    break;
                case TextRecordClass.Unprintable:
                    if (offset <= MaxInlinePositionOffset)
                    {
                        BinaryPrimitives.WriteUInt16BigEndian(positional[u..], (ushort)(PositionBase + (4 * offset)));
                        positional[u + 2] = PositionalScript;
                        sort.Payload(r.UnprintableStart, r.UnprintableLength).CopyTo(positional[(u + 3)..]);
                        u += InlinePositionalHeaderBytes + r.UnprintableLength;
                    }
                    else
                    {
                        BinaryPrimitives.WriteUInt16BigEndian(positional[u..], WidePositionSentinel);
                        BinaryPrimitives.WriteUInt32BigEndian(positional[(u + 2)..], (uint)offset);
                        positional[u + 6] = PositionalScript;
                        sort.Payload(r.UnprintableStart, r.UnprintableLength).CopyTo(positional[(u + 7)..]);
                        u += WidePositionalHeaderBytes + r.UnprintableLength;
                    }
                    break;
            }
        }

        dest[p++] = Level;
        if (reverseFrenchSecondary && localeOrder is { Identifier: LocaleTextKeys.FrenchId } && s > 1)
        {
            // r-q63-ready-gate/sort-non-general-collation-keys-accdb (0185fad55b.a1 fr-040C P53/P54): French reverses
            // the secondary stream before trimming trailing 0x02 placeholders.
            secondary[..s].Reverse();
        }
        while (s > 0 && secondary[s - 1] <= Placeholder)
        {
            s--;
        }
        secondary[..s].CopyTo(dest[p..]);
        p += s;
        if (f > 0 || u > 0)
        {
            dest[p++] = Level;
            dest[p++] = Level;
            if (f > 0)
            {
                p += WriteLaterFlags(flags[..f], kanaLevel, dest[p..]);
                if (u > 0)
                {
                    dest[p++] = 0xFF;
                }
            }
            if (u > 0)
            {
                dest[p++] = Level;
                positional[..u].CopyTo(dest[p..]);
                p += u;
            }
        }
        dest[p++] = 0x00;
        if (!ascending)
        {
            Complement(dest[..p]);
            dest[p++] = 0x00;
        }
        return p;
    }

    /// <summary>
    /// The Z later material (II-05 §5): the flags without their trailing 3s, three to a byte under the high bits 10,
    /// first flag highest, a partial byte padded with zero bits; then FF, the kana level when a prolonged sound mark
    /// follows a kana (the same packing of each flagged character's level, 1 for a character and 3 for the mark, trailing
    /// 1s removed: r-sort-3d キー 9C, キイー 97, キーー 9F), then 02, r × 80, FF, r × 80 with r = ceil(n/7) over all n
    /// flagged characters. Each flags entry holds the later flag in its low two bits and the kana level above
    /// <see cref="KanaLevelShift"/>.
    /// </summary>
    private static int WriteLaterFlags(ReadOnlySpan<byte> flags, bool kanaLevel, Span<byte> dest)
    {
        int n = flags.Length;
        int p = Pack(flags, 0, SortTableCompiler.FlagDefault, dest);
        int r = (n + FlagsPerSuffixUnit - 1) / FlagsPerSuffixUnit;
        dest[p++] = 0xFF;
        if (kanaLevel)
        {
            p += Pack(flags, KanaLevelShift, KanaLevelDefault, dest[p..]);
        }
        dest[p++] = 0x02;
        dest.Slice(p, r).Fill(0x80);
        p += r;
        dest[p++] = 0xFF;
        dest.Slice(p, r).Fill(0x80);
        return p + r;
    }

    /// <summary>Two-bit values (at <paramref name="shift"/> in each entry) without their trailing defaults, three to a byte under the high bits 10.</summary>
    private static int Pack(ReadOnlySpan<byte> entries, int shift, int fallback, Span<byte> dest)
    {
        int kept = entries.Length;
        while (kept > 0 && ((entries[kept - 1] >> shift) & 3) == fallback)
        {
            kept--;
        }
        int p = 0;
        for (int i = 0; i < kept; i += FlagsPerByte)
        {
            int packed = PackedFlagBits;
            for (int j = 0; j < FlagsPerByte; j++)
            {
                int value = i + j < kept ? (entries[i + j] >> shift) & 3 : 0;
                packed |= value << (2 * (FlagsPerByte - 1 - j));
            }
            dest[p++] = (byte)packed;
        }
        return p;
    }

    /// <summary>U+30FC KATAKANA-HIRAGANA PROLONGED SOUND MARK and its halfwidth form U+FF70.</summary>
    private const char ProlongedMark = '\u30FC', HalfwidthProlongedMark = '\uFF70';

    /// <summary>The first primary byte of a kana record (r-sort-3d: ア 7F 02, カ 7F 0A, ン 7F 80).</summary>
    private const byte KanaScript = 0x7F;

    /// <summary>Where a flags entry keeps the kana level, the level of a character (1) and of a prolonged mark after a kana (3).</summary>
    private const int KanaLevelShift = 4, KanaLevelDefault = 1, KanaLevelMark = 3;

    /// <summary>
    /// General 97 (II-05 §5.3): primary bytes with no end-primary marker, then the secondary nibbles (2 for a
    /// significant character, an international record's nibble, none for a simple one), trailing 2s removed, between
    /// a leading and a trailing zero nibble and padded to whole bytes with zero. Descending complements the payload and
    /// adds no terminator.
    /// </summary>
    private static int EncodeGeneral97(SortDescriptor sort, ReadOnlySpan<char> units, bool ascending, Span<byte> dest)
    {
        byte[]? rented = units.Length > StackScratchBytes ? ArrayPool<byte>.Shared.Rent(units.Length) : null;
        Span<byte> nibbles = rented is null ? stackalloc byte[units.Length] : rented.AsSpan(0, units.Length);
        try
        {
            return EncodeGeneral97(sort, units, ascending, dest, nibbles);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    private static int EncodeGeneral97(SortDescriptor sort, ReadOnlySpan<char> units, bool ascending, Span<byte> dest, Span<byte> nibbles)
    {
        int p = 0, n = 0;
        foreach (char c in units)
        {
            ref readonly TextRecord r = ref sort.RecordOf(c);
            if (r.Class == TextRecordClass.Ignored)
            {
                continue;
            }
            sort.Payload(r.InlineStart, r.InlineLength).CopyTo(dest[p..]);
            p += r.InlineLength;
            if (r.Class == TextRecordClass.Significant)
            {
                nibbles[n++] = Placeholder;
            }
            else if (r.Class == TextRecordClass.International)
            {
                nibbles[n++] = sort.Payload(r.ExtraStart, 1)[0];
            }
        }
        while (n > 0 && nibbles[n - 1] == Placeholder)
        {
            n--;
        }
        // Nibble 0 is the leading zero; nibbles 1..n the values; the rest of the last byte is zero.
        int bytes = (n + 2 + 1) / 2;
        dest.Slice(p, bytes).Clear();
        for (int i = 0; i < n; i++)
        {
            int at = i + 1;
            dest[p + (at / 2)] |= (byte)(at % 2 == 0 ? nibbles[i] << 4 : nibbles[i]);
        }
        p += bytes;
        if (!ascending)
        {
            Complement(dest[..p]);
        }
        return p;
    }

    private static void Complement(Span<byte> bytes)
    {
        for (int i = 0; i < bytes.Length; i++)
        {
            bytes[i] = (byte)~bytes[i];
        }
    }
}
