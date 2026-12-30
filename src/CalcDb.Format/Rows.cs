using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace CalcDb.Format;

/// <summary>The outcome of reading one field's bytes (II-04 §4.1).</summary>
public enum FieldOutcome
{
    /// <summary>The field's bytes are <see cref="FieldRead.Start"/> to <see cref="FieldRead.End"/> of the row body.</summary>
    Bytes,

    /// <summary>The mask says Null (or the column is absent from this older row).</summary>
    Null,

    /// <summary>An ordinary Boolean: its value is the mask bit.</summary>
    Boolean,

    /// <summary>A bounded format failure: <see cref="FieldRead.Failure"/> names the failed predicate.</summary>
    Malformed,
}

/// <summary>One field read: a borrowed range of the row body, a mask value, or a typed failure. No bytes are copied.</summary>
public readonly record struct FieldRead(FieldOutcome Outcome, int Start, int End, bool Value, string? Failure)
{
    public static FieldRead Malformed(string failure) => new(FieldOutcome.Malformed, 0, 0, false, failure);
}

/// <summary>
/// The ordinary row envelope over one checked row body (II-04 §§2, 4.1): C from the row itself, the ceil(C/8)-byte
/// mask at the row end, and the variable trailer loaded on demand. There is no allocation proportional to an
/// untrusted C or V; a field read is O(1) word and bit loads.
/// </summary>
public readonly ref struct RowEnvelope
{
    private readonly ReadOnlySpan<byte> _body;
    private readonly FormatDescriptor _d;

    private RowEnvelope(ReadOnlySpan<byte> body, int columnCount, int maskStart, FormatDescriptor d)
    {
        _body = body;
        ColumnCount = columnCount;
        MaskStart = maskStart;
        _d = d;
    }

    /// <summary>C: the physical columns this row records.</summary>
    public int ColumnCount { get; }

    /// <summary>T: where the mask starts.</summary>
    public int MaskStart { get; }

    public int MaskBytes => _body.Length - MaskStart;

    /// <summary>OpenRowEnvelope: C widened before arithmetic, the mask bounded by the body.</summary>
    public static bool TryOpen(ReadOnlySpan<byte> body, FormatDescriptor d, out RowEnvelope envelope, out string? failure)
    {
        envelope = default;
        failure = null;
        if (body.Length < d.Row.FixedBase)
        {
            failure = $"row of {body.Length} bytes has no column count";
            return false;
        }
        int c = (int)d.Row.ColumnCount.Read(body);
        int m = (c + 7) / 8;
        if (m > body.Length - d.Row.FixedBase)
        {
            failure = $"{d.Row.ColumnCount.Id}: C={c} needs a {m}-byte mask; the {body.Length}-byte row cannot hold it";
            return false;
        }
        envelope = new RowEnvelope(body, c, body.Length - m, d);
        return true;
    }

    /// <summary>
    /// Reconstruct a <see cref="RowEnvelope"/> from already-validated <paramref name="columnCount"/> and
    /// <paramref name="maskStart"/> obtained via <see cref="TryOpen"/> over the same <paramref name="body"/>
    /// (Perf-3 H-1), avoiding repeated envelope validation on every column decode of a bound row.
    /// </summary>
    public static RowEnvelope FromValidated(ReadOnlySpan<byte> body, int columnCount, int maskStart, FormatDescriptor d) =>
        new(body, columnCount, maskStart, d);

    public bool MaskBit(int physical) => physical >= 0 && physical < ColumnCount && (_body[MaskStart + (physical / 8)] & (1 << (physical % 8))) != 0;

    /// <summary>
    /// ReadFieldBytes (II-04 §4.1). <paramref name="knownFixedEnd"/> is the end of the active fixed storage below C, from
    /// the schema (bytes 0–1 count as fixed); variable spans must start at or after it.
    /// </summary>
    public FieldRead ReadField(ColumnDescriptor column, int knownFixedEnd)
    {
        int p = column.PhysicalNumber;
        if (p < 0)
        {
            return FieldRead.Malformed("negative physical column number");
        }
        bool present = MaskBit(p);
        if (column.IsMaskBoolean)
        {
            return new FieldRead(FieldOutcome.Boolean, 0, 0, present, null);
        }
        if (!present)
        {
            return new FieldRead(FieldOutcome.Null, 0, 0, false, null);
        }
        if (column.IsFixed)
        {
            int width = NativeTypes.FixedWidth(column.TypeCode) ?? column.Length;
            long begin = (long)_d.Row.FixedBase + column.FixedOffset;
            long end = begin + width;
            if (!(_d.Row.FixedBase <= begin && begin <= end && end <= MaskStart))
            {
                return FieldRead.Malformed($"fixed field {column.Name} [{begin}, {end}) runs past the mask at {MaskStart}");
            }
            return new FieldRead(FieldOutcome.Bytes, (int)begin, (int)end, false, null);
        }
        int t = MaskStart;
        int word = _d.Row.WordBytes;
        if (t < _d.Row.FixedBase + word)
        {
            return FieldRead.Malformed("no room for a variable trailer");
        }
        int v = Word(t - word);
        int j = column.VariableIndex;
        if (j < 0 || j >= v)
        {
            return FieldRead.Malformed($"variable index {j} is not below V={v}");
        }
        long trailer = 4L + (2L * v);
        if (trailer > t - _d.Row.FixedBase)
        {
            return FieldRead.Malformed($"V={v} needs a {trailer}-byte trailer; only {t - _d.Row.FixedBase} bytes precede the mask");
        }
        int dOffset = t - (int)trailer;
        int eod = Word(dOffset);
        if (!(_d.Row.FixedBase <= eod && eod <= dOffset))
        {
            return FieldRead.Malformed($"EOD {eod} is outside [{_d.Row.FixedBase}, {dOffset}]");
        }
        int a = Word(t - 4 - (2 * j));
        // end[j] is the next field's start; for the last field, T-6-2(V-1) is exactly the EOD word.
        int b = Word(t - 6 - (2 * j));
        if (!(knownFixedEnd <= a && a <= b && b <= eod))
        {
            return FieldRead.Malformed($"variable field {column.Name} [{a}, {b}) is not inside [{knownFixedEnd}, {eod}] or descends");
        }
        return new FieldRead(FieldOutcome.Bytes, a, b, false, null);
    }

    private int Word(int offset) => _body[offset] | (_body[offset + 1] << 8);

    /// <summary>The end of active fixed storage below C for this row: header bytes plus every fixed column present in the row.</summary>
    public static int KnownFixedEnd(IEnumerable<ColumnDescriptor> columns, int rowColumnCount, FormatDescriptor d)
    {
        int end = d.Row.FixedBase;
        foreach (ColumnDescriptor c in columns)
        {
            if (c.IsFixed && !c.IsMaskBoolean && c.PhysicalNumber < rowColumnCount)
            {
                end = Math.Max(end, d.Row.FixedBase + c.FixedOffset + (NativeTypes.FixedWidth(c.TypeCode) ?? c.Length));
            }
        }
        return end;
    }
}

/// <summary>
/// One column's encoded value for <see cref="RowEncoder.TryEncode"/>: Null (optionally carrying preserved fixed-slot
/// bytes across a rewrite; R-FMT-2 r-q36), a Yes/No mask bit, or its exact payload bytes.
/// </summary>
public readonly record struct EncodedField(bool IsNull, bool Boolean = false, byte[]? Bytes = null)
{
    public static EncodedField Null { get; } = new(true);

    /// <summary>A Null fixed field whose existing fixed-area bytes stay in place across a rewrite (R-FMT-2 r-q36).</summary>
    public static EncodedField PreservedNull(byte[] fixedBytes) => new(true, Bytes: fixedBytes);

    public static EncodedField OfBoolean(bool value) => new(false, Boolean: value);

    public static EncodedField OfBytes(byte[] bytes) => new(false, Bytes: bytes);
}

/// <summary>
/// Allocation-free row-encoding input for <see cref="RowEncoder.TryEncode(TableDefinition, ReadOnlySpan{EncodedFieldInput}, FormatDescriptor, out byte[]?, out string?, bool)"/>
/// that stores 1..16-byte fixed payloads inline while keeping <see cref="EncodedField"/>'s public record API untouched (Wave 19B).
/// </summary>
public readonly struct EncodedFieldInput
{
    private readonly ulong _inline0;
    private readonly ulong _inline1;
    private readonly byte _inlineLen;

    public bool IsNull { get; }
    public bool Boolean { get; }
    public byte[]? Bytes { get; }

    private EncodedFieldInput(bool isNull, bool boolean, byte[]? bytes, ulong inline0, ulong inline1, byte inlineLen)
    {
        IsNull = isNull;
        Boolean = boolean;
        Bytes = bytes;
        _inline0 = inline0;
        _inline1 = inline1;
        _inlineLen = inlineLen;
    }

    public bool HasInlineBytes => _inlineLen > 0;

    public bool HasBytes => _inlineLen > 0 || Bytes is not null;

    public int ByteLength => _inlineLen > 0 ? _inlineLen : (Bytes?.Length ?? 0);

    public void CopyBytesTo(Span<byte> destination)
    {
        if (_inlineLen > 0)
        {
            Span<byte> tmp = stackalloc byte[16];
            BinaryPrimitives.WriteUInt64LittleEndian(tmp, _inline0);
            BinaryPrimitives.WriteUInt64LittleEndian(tmp[8..], _inline1);
            tmp[.._inlineLen].CopyTo(destination);
            return;
        }
        if (Bytes is { Length: > 0 } bytes)
        {
            bytes.AsSpan().CopyTo(destination);
        }
    }

    public static EncodedFieldInput Null { get; } = new(true, false, null, 0, 0, 0);

    /// <summary>A Null fixed field whose existing fixed-area bytes stay in place across a rewrite (R-FMT-2 r-q36).</summary>
    public static EncodedFieldInput PreservedNull(byte[] fixedBytes) => new(true, false, fixedBytes, 0, 0, 0);

    public static EncodedFieldInput OfBoolean(bool value) => new(false, value, null, 0, 0, 0);

    public static EncodedFieldInput OfBytes(byte[] bytes) => new(false, false, bytes, 0, 0, 0);

    /// <summary>Zero-allocation encoded payload for 1..16-byte fixed fields (Wave 19B).</summary>
    public static EncodedFieldInput OfInlineBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
        {
            return new EncodedFieldInput(false, false, [], 0, 0, 0);
        }
        if (bytes.Length > 16)
        {
            return new EncodedFieldInput(false, false, bytes.ToArray(), 0, 0, 0);
        }
        Span<byte> tmp = stackalloc byte[16];
        tmp.Clear();
        bytes.CopyTo(tmp);
        return new EncodedFieldInput(
            false,
            false,
            null,
            BinaryPrimitives.ReadUInt64LittleEndian(tmp),
            BinaryPrimitives.ReadUInt64LittleEndian(tmp[8..]),
            (byte)bytes.Length);
    }

    public static EncodedFieldInput From(EncodedField field) => new(field.IsNull, field.Boolean, field.Bytes, 0, 0, 0);

    public static implicit operator EncodedFieldInput(EncodedField field) => From(field);
}

/// <summary>
/// Ordinary row encoder (II-04 §2; verified byte-for-byte across live rows in retained ACE fixtures, R-FMT-2 r-q36
/// <c>evidence/r-q36-publication-bytes/zf-*</c>, <c>nullfix-*</c>, and <c>evidence/r-q44-ddl-alter-types</c>
/// <c>dropcol-unindexed-rows-*</c>, <c>alt-long-double-text-rows-*</c>, <c>alt-text-widen-narrow-rows-*</c>,
/// <c>alt-long-text-rows-mdb-dao</c>, <c>evidence/r-q49-dt2-draftprops/ddl-default-alter-ado-*</c>).
/// Writes <c>C = MaxColumns</c>, fixed area (zeros for newly inserted Null fixed fields and dropped fixed slots,
/// preserved old bytes when supplied via <see cref="EncodedField.PreservedNull"/>), when <c>V == 0</c> pads with
/// <c>max(0, 2 - fixedSize)</c> zero bytes so at least 4 bytes precede the null mask (no pad when <c>V &gt; 0</c>),
/// contiguous variable payloads in <see cref="ColumnDescriptor.VariableIndex"/> order (empty slices for abandoned
/// variable indexes after <c>DROP COLUMN</c> or <c>ALTER COLUMN</c>) with immediately adjacent trailer, and the
/// <c>ceil(C/8)</c>-byte mask with zero bits for dropped/abandoned physical numbers and unused high bits.
/// Refuses rows past 4,060 bytes.
/// </summary>
public static class RowEncoder
{
    /// <summary>Maximum ordinary in-page row body length (II-04 §2).</summary>
    public const int MaxOrdinaryRowBytes = 4060;

    [InlineArray(32)]
    private struct InlineEncodedFieldInputs32
    {
        private EncodedFieldInput _element0;
    }

    public static bool TryEncode(TableDefinition table, IReadOnlyList<EncodedField> fields, FormatDescriptor d, out byte[]? body, out string? failure, bool allowDroppedColumns = false)
    {
        int count = fields.Count;
        if (count <= 32)
        {
            InlineEncodedFieldInputs32 inline = default;
            Span<EncodedFieldInput> stack = ((Span<EncodedFieldInput>)inline)[..count];
            for (int i = 0; i < count; i++)
            {
                stack[i] = EncodedFieldInput.From(fields[i]);
            }
            return TryEncode(table, (ReadOnlySpan<EncodedFieldInput>)stack, d, out body, out failure, allowDroppedColumns);
        }
        var copy = new EncodedFieldInput[count];
        for (int i = 0; i < count; i++)
        {
            copy[i] = EncodedFieldInput.From(fields[i]);
        }
        return TryEncode(table, (ReadOnlySpan<EncodedFieldInput>)copy, d, out body, out failure, allowDroppedColumns);
    }

    public static bool TryEncode(TableDefinition table, ReadOnlySpan<EncodedFieldInput> fields, FormatDescriptor d, out byte[]? body, out string? failure, bool allowDroppedColumns = false)
    {
        body = null;
        failure = null;
        IReadOnlyList<ColumnDescriptor> columns = table.Columns;
        if (fields.Length != columns.Count)
        {
            failure = $"expected {columns.Count} fields, got {fields.Length}";
            return false;
        }
        int c = table.MaxColumns;
        if (c <= 0 || columns.Count == 0 || columns.Count > c)
        {
            failure = $"table has ColumnCount={columns.Count} and MaxColumns={c}: invalid column counts for row encoding";
            return false;
        }
        if (!allowDroppedColumns && columns.Count != c)
        {
            failure = $"table has ColumnCount={columns.Count} and MaxColumns={c}: encoding rows on a table with dropped or altered columns is not enabled for this caller";
            return false;
        }
        int fixedEnd = table.KnownFixedEnd(c, d);
        int v = table.VariableColumns;
        Span<int> variableColIndices = v <= 256 ? stackalloc int[v] : new int[v];
        if (v > 0)
        {
            variableColIndices.Fill(-1);
        }
        Span<bool> seenPhysical = c <= 256 ? stackalloc bool[c] : new bool[c];
        seenPhysical.Clear();
        long variableBytes = 0;
        for (int i = 0; i < columns.Count; i++)
        {
            ColumnDescriptor col = columns[i];
            EncodedFieldInput field = fields[i];
            if (col.PhysicalNumber < 0 || col.PhysicalNumber >= c || seenPhysical[col.PhysicalNumber])
            {
                failure = $"column {col.Name} has invalid or duplicate physical number {col.PhysicalNumber}";
                return false;
            }
            seenPhysical[col.PhysicalNumber] = true;
            if (col.IsMaskBoolean)
            {
                if (field.IsNull)
                {
                    failure = $"Yes/No column {col.Name} cannot be Null";
                    return false;
                }
                continue;
            }
            if (col.IsFixed)
            {
                if (field.IsNull && !field.HasBytes)
                {
                    continue;
                }
                int width = NativeTypes.FixedWidth(col.TypeCode) ?? col.Length;
                if (!field.HasBytes || field.ByteLength != width)
                {
                    failure = $"fixed column {col.Name} expects {width} bytes, got {(field.HasBytes ? field.ByteLength : 0)}";
                    return false;
                }
                if (d.Row.FixedBase + col.FixedOffset + width > fixedEnd)
                {
                    failure = $"fixed column {col.Name} extends past fixedEnd {fixedEnd}";
                    return false;
                }
            }
            else
            {
                if (v == 0 || col.VariableIndex < 0 || col.VariableIndex >= v || variableColIndices[col.VariableIndex] >= 0)
                {
                    failure = $"variable column {col.Name} has invalid or duplicate variable index {col.VariableIndex} of {v}";
                    return false;
                }
                variableColIndices[col.VariableIndex] = i;
                if (!field.IsNull)
                {
                    variableBytes += field.ByteLength;
                }
            }
        }
        int maskBytes = (c + 7) / 8;
        if (v == 0 && d.Row.FixedBase != 2)
        {
            failure = "encoding a row with no variable columns in a non-Jet4/ACE12 dialect (Jet 3) is not recorded (R-FMT-2 r-q36)";
            return false;
        }
        // R-FMT-2 r-q36 (evidence/r-q36-publication-bytes/zf-*): when V == 0, at least 4 bytes precede the null mask
        // (max(0, 2 - fixedSize) zero pad bytes); when V > 0, no pad sits before the variable area.
        long eod = v == 0 ? Math.Max(fixedEnd, d.Row.FixedBase + 2) : fixedEnd + variableBytes;
        long trailerBytes = v > 0 ? 4L + (2L * v) : 0L;
        long total = eod + trailerBytes + maskBytes;
        if (total > MaxOrdinaryRowBytes || eod > ushort.MaxValue)
        {
            failure = $"encoded row of {total} bytes exceeds the {MaxOrdinaryRowBytes}-byte ordinary row limit (overflow row)";
            return false;
        }
        byte[] row = new byte[(int)total];
        d.Row.ColumnCount.Write(row, (ulong)c);
        for (int i = 0; i < columns.Count; i++)
        {
            ColumnDescriptor col = columns[i];
            EncodedFieldInput field = fields[i];
            if (col.IsFixed && !col.IsMaskBoolean && field.HasBytes)
            {
                field.CopyBytesTo(row.AsSpan(d.Row.FixedBase + col.FixedOffset, field.ByteLength));
            }
        }
        if (v > 0)
        {
            Span<int> starts = v <= 256 ? stackalloc int[v] : new int[v];
            int pos = fixedEnd;
            for (int j = 0; j < v; j++)
            {
                starts[j] = pos;
                // Abandoned variable indexes (from DROP COLUMN or ALTER COLUMN) write an empty [pos, pos) slice
                // (evidence/r-q44-ddl-alter-types/dropcol-unindexed-rows-*, r-q49-dt2-draftprops/ddl-default-alter-ado-*).
                int colIdx = variableColIndices[j];
                if (colIdx >= 0)
                {
                    EncodedFieldInput field = fields[colIdx];
                    if (!field.IsNull && field.ByteLength > 0)
                    {
                        field.CopyBytesTo(row.AsSpan(pos, field.ByteLength));
                        pos += field.ByteLength;
                    }
                }
            }
            int trailerAt = pos;
            WriteWord(row, trailerAt, pos); // EOD
            trailerAt += 2;
            for (int j = v - 1; j >= 0; j--)
            {
                WriteWord(row, trailerAt, starts[j]);
                trailerAt += 2;
            }
            WriteWord(row, trailerAt, v);
        }
        int maskStart = (int)total - maskBytes;
        for (int i = 0; i < columns.Count; i++)
        {
            ColumnDescriptor col = columns[i];
            EncodedFieldInput field = fields[i];
            bool bit = col.IsMaskBoolean ? field.Boolean : !field.IsNull;
            if (bit)
            {
                row[maskStart + (col.PhysicalNumber / 8)] |= (byte)(1 << (col.PhysicalNumber % 8));
            }
        }
        body = row;
        return true;
    }

    /// <summary>
    /// Rewrite one existing ordinary row in place for <c>ALTER TABLE ... ALTER COLUMN</c> type or width change
    /// (<c>evidence/r-q44-ddl-alter-types/alt-long-double-text-rows-accdb-dao</c>,
    /// <c>alt-long-text-rows-mdb-dao</c>, <c>alt-text-widen-narrow-rows-accdb-dao</c>,
    /// <c>evidence/r-q49-dt2-draftprops/ddl-default-alter-ado-*</c>): copies <paramref name="oldBody"/> into the
    /// scan's reused zero-initialized <paramref name="workBuffer"/> without clearing bytes past
    /// <paramref name="oldBody"/> (reproducing ACE's reused row-rewrite scratch buffer on Null fixed slots and old
    /// mask bytes in newly extended fixed gaps), raises <c>C</c> to <see cref="TableDefinition.MaxColumns"/>, keeps
    /// abandoned fixed/variable slots and old null-mask bits intact, writes <paramref name="newValue"/> at
    /// <paramref name="newColumn"/>'s new physical/variable slot, and writes the updated variable trailer and mask.
    /// </summary>
    public static bool TryRewriteAlteredColumn(
        ReadOnlySpan<byte> oldBody,
        TableDefinition oldTable,
        TableDefinition newTable,
        ColumnDescriptor newColumn,
        EncodedField newValue,
        FormatDescriptor d,
        Span<byte> workBuffer,
        out int writtenLength,
        out string? failure)
    {
        writtenLength = 0;
        failure = null;
        if (d.Row.FixedBase != 2)
        {
            failure = "ALTER COLUMN row rewrite in a non-Jet4/ACE12 dialect is not recorded";
            return false;
        }
        if (newColumn.IsMaskBoolean && newValue.IsNull)
        {
            failure = $"ALTER COLUMN to Yes/No ({newColumn.Name}) with Null value is not recorded";
            return false;
        }
        if (workBuffer.Length < MaxOrdinaryRowBytes)
        {
            failure = $"work buffer of {workBuffer.Length} bytes is smaller than {MaxOrdinaryRowBytes}";
            return false;
        }
        if (oldBody.Length > workBuffer.Length)
        {
            failure = $"existing row body ({oldBody.Length} bytes) exceeds work buffer ({workBuffer.Length} bytes)";
            return false;
        }
        if (!RowEnvelope.TryOpen(oldBody, d, out RowEnvelope oldEnvelope, out failure))
        {
            return false;
        }
        int newC = newTable.MaxColumns;
        int newV = newTable.VariableColumns;
        if (newC <= 0 || newC > ushort.MaxValue || oldEnvelope.ColumnCount > newC || newColumn.PhysicalNumber < 0 || newColumn.PhysicalNumber >= newC)
        {
            failure = $"invalid ALTER COLUMN physical layout (oldC={oldEnvelope.ColumnCount}, newC={newC}, newPhys={newColumn.PhysicalNumber})";
            return false;
        }
        if (newV < 0 || newV > newC)
        {
            failure = $"invalid ALTER COLUMN variable column count (newV={newV}, newC={newC})";
            return false;
        }
        int oldColCount = oldEnvelope.ColumnCount;
        int oldKnownFixedEnd = oldTable.KnownFixedEnd(oldColCount, d);
        if (oldTable.VariableColumns > 0
            && oldTable.Columns.Count(c => !c.IsFixed) < oldTable.VariableColumns
            && oldColCount < oldTable.MaxColumns)
        {
            failure = $"existing row has ColumnCount={oldColCount} < MaxColumns={oldTable.MaxColumns} on a table with dropped/altered variable column(s): abandoned fixed vs variable trailer boundary is not recorded";
            return false;
        }
        int oldV = 0;
        int oldFixedAreaEnd = oldEnvelope.MaskStart;
        int oldVarEnd = oldEnvelope.MaskStart;
        bool mayHaveVarTrailer = oldTable.VariableColumns > 0
            && (oldTable.Columns.Count(c => !c.IsFixed) < oldTable.VariableColumns
                || oldTable.Columns.Any(c => !c.IsFixed && c.PhysicalNumber < oldColCount));
        if (mayHaveVarTrailer && oldEnvelope.MaskStart >= oldKnownFixedEnd + 4)
        {
            int candV = oldBody[oldEnvelope.MaskStart - 2] | (oldBody[oldEnvelope.MaskStart - 1] << 8);
            long trailerBytes = 4L + (2L * candV);
            if (candV > 0 && candV <= oldTable.VariableColumns && oldEnvelope.MaskStart - trailerBytes >= oldKnownFixedEnd)
            {
                int dOffset = oldEnvelope.MaskStart - (int)trailerBytes;
                int eod = oldBody[dOffset] | (oldBody[dOffset + 1] << 8);
                int start0 = oldBody[oldEnvelope.MaskStart - 4] | (oldBody[oldEnvelope.MaskStart - 3] << 8);
                if (start0 >= oldKnownFixedEnd && start0 <= eod && eod <= dOffset)
                {
                    oldV = candV;
                    oldFixedAreaEnd = start0;
                    oldVarEnd = eod;
                }
            }
        }
        if (oldV > newV)
        {
            failure = $"existing row has {oldV} variable columns, exceeding new table VariableColumns={newV}";
            return false;
        }
        int newFixedEnd = Math.Max(oldFixedAreaEnd, newTable.KnownFixedEnd(newC, d));
        int varShift = oldV > 0 && newFixedEnd > oldFixedAreaEnd ? newFixedEnd - oldFixedAreaEnd : 0;

        int fixedWidth = 0;
        int fixedDestOffset = 0;
        byte[]? fixedBytesToWrite = null;
        if (newColumn.IsMaskBoolean)
        {
            // evidence/r-q90-ready-gate/ddl-alter-long-null-and-surrogate-tilde-accdb (f9cdda17fc.a1 p5-b-yesno):
            // ALTER COLUMN to Yes/No writes its truth bit in the row null bitmap without altering fixed data bytes.
        }
        else if (newColumn.IsFixed)
        {
            fixedWidth = NativeTypes.FixedWidth(newColumn.TypeCode) ?? newColumn.Length;
            fixedDestOffset = d.Row.FixedBase + newColumn.FixedOffset;
            if (fixedWidth < 0 || fixedDestOffset < d.Row.FixedBase || (long)fixedDestOffset + fixedWidth > newFixedEnd)
            {
                failure = $"altered fixed column {newColumn.Name} [{fixedDestOffset}, {(long)fixedDestOffset + fixedWidth}) runs past fixedEnd {newFixedEnd}";
                return false;
            }
            if (!newValue.IsNull)
            {
                if (newValue.Bytes is not { } fixedBytes || fixedBytes.Length != fixedWidth)
                {
                    failure = $"altered fixed column {newColumn.Name} expects {fixedWidth} bytes, got {newValue.Bytes?.Length ?? 0}";
                    return false;
                }
                fixedBytesToWrite = fixedBytes;
            }
        }
        else if (newColumn.VariableIndex < oldV || newColumn.VariableIndex >= newV)
        {
            failure = $"altered variable column {newColumn.Name} has VariableIndex={newColumn.VariableIndex}, outside [{oldV}, {newV})";
            return false;
        }

        int maskBytes = (newC + 7) / 8;
        long initialVarPos = oldV > 0 ? (long)oldVarEnd + varShift : newFixedEnd;
        int newVarBytes = !newColumn.IsFixed && !newValue.IsNull ? (newValue.Bytes?.Length ?? 0) : 0;
        long expectedEod = newV == 0
            ? Math.Max((long)newFixedEnd, d.Row.FixedBase + 2)
            : initialVarPos + newVarBytes;
        long expectedTrailerLen = newV == 0 ? 0L : 4L + (2L * newV);
        long total = expectedEod + expectedTrailerLen + maskBytes;
        if (expectedEod < d.Row.FixedBase || total > MaxOrdinaryRowBytes || expectedEod > ushort.MaxValue || total > workBuffer.Length)
        {
            failure = $"altered row of {total} bytes exceeds the {MaxOrdinaryRowBytes}-byte ordinary row limit";
            return false;
        }

        // Preserve ACE's reused scratch buffer: overwrite only [0..oldBody.Length), leaving bytes past oldBody.Length
        // from earlier rows in the same scan intact (alt-long-double-text-rows-accdb-dao after-ddl-1 slot 1).
        oldBody.CopyTo(workBuffer);
        d.Row.ColumnCount.Write(workBuffer, (ulong)newC);

        if (fixedBytesToWrite is not null)
        {
            fixedBytesToWrite.CopyTo(workBuffer.Slice(fixedDestOffset, fixedWidth));
        }

        int maskStart;
        if (newV == 0)
        {
            maskStart = (int)expectedEod;
        }
        else
        {
            Span<int> starts = stackalloc int[newV];
            for (int j = 0; j < oldV; j++)
            {
                int off = oldEnvelope.MaskStart - 4 - (2 * j);
                starts[j] = (oldBody[off] | (oldBody[off + 1] << 8)) + varShift;
            }
            if (varShift > 0)
            {
                oldBody.Slice(oldFixedAreaEnd, oldVarEnd - oldFixedAreaEnd).CopyTo(workBuffer.Slice(newFixedEnd));
            }
            int pos = (int)initialVarPos;
            for (int j = oldV; j < newV; j++)
            {
                starts[j] = pos;
                if (!newColumn.IsFixed && j == newColumn.VariableIndex && !newValue.IsNull && newValue.Bytes is { Length: > 0 } varBytes)
                {
                    varBytes.CopyTo(workBuffer.Slice(pos, varBytes.Length));
                    pos += varBytes.Length;
                }
            }
            int trailerAt = pos;
            WriteWord(workBuffer, trailerAt, pos); // EOD
            trailerAt += 2;
            for (int j = newV - 1; j >= 0; j--)
            {
                WriteWord(workBuffer, trailerAt, starts[j]);
                trailerAt += 2;
            }
            WriteWord(workBuffer, trailerAt, newV);
            maskStart = trailerAt + 2;
        }

        workBuffer.Slice(maskStart, maskBytes).Clear();
        for (int bit = 0; bit < oldEnvelope.ColumnCount; bit++)
        {
            if (oldEnvelope.MaskBit(bit))
            {
                workBuffer[maskStart + (bit / 8)] |= (byte)(1 << (bit % 8));
            }
        }
        bool setNewMaskBit = newColumn.IsMaskBoolean ? newValue.Boolean : !newValue.IsNull;
        if (setNewMaskBit)
        {
            workBuffer[maskStart + (newColumn.PhysicalNumber / 8)] |= (byte)(1 << (newColumn.PhysicalNumber % 8));
        }
        writtenLength = maskStart + maskBytes;
        return true;
    }

    private static void WriteWord(Span<byte> buffer, int offset, int value)
    {
        buffer[offset] = (byte)value;
        buffer[offset + 1] = (byte)(value >> 8);
    }
}
