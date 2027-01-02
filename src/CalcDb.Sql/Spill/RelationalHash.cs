using System.Buffers;
using System.Buffers.Binary;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Spill;

/// <summary>Key column attributes used by relational comparers and hashers across spill operators.</summary>
public readonly record struct SqlKeyColumnSpec(
    bool Descending = false,
    bool MemoPrefix = false,
    bool IsGuid = false,
    byte? BareNativeType = null,
    bool UseIndexedPrefix = false);

/// <summary>
/// Shared composite <see cref="IndexKeys"/> codec used by both resident (<see cref="SelectCursor"/>) and spill
/// (<see cref="SqlKeyComparer"/>) sort/group operators so resident and spilled execution observe identical
/// <c>R-SORT-3</c> <see cref="TextKeyExtent.IndexedPrefix"/> and 510-byte <see cref="IndexKeys.FinishComposite"/>
/// digest ordering (II-05 §6, II-11 §§18–19, T-SQL-35, T-SQL-56, T-SQL-59).
/// </summary>
internal static unsafe class CompositeSqlKeys
{
    public static bool TryResolveFieldCodec(
        VarType common,
        bool isGuidCol,
        byte? bareType,
        DatabaseCollation? collation,
        int maxUnits,
        out byte nativeType,
        out int maxFieldBytes)
    {
        nativeType = 0;
        maxFieldBytes = 0;
        switch (common)
        {
            case VarType.Empty:
                nativeType = NativeTypes.Byte;
                maxFieldBytes = 1;
                return true;
            case VarType.Bstr when isGuidCol:
                nativeType = NativeTypes.Guid;
                maxFieldBytes = IndexKeys.ChunkedFieldBytes(16);
                return true;
            case VarType.Bstr:
                if (collation is null)
                {
                    return false;
                }
                nativeType = NativeTypes.Text;
                maxFieldBytes = collation.Sort is { } sortDescriptor
                    ? new FieldKeyCodec(NativeTypes.Text, sortDescriptor).MaxFieldBytesFor(maxUnits)
                    : LocaleTextKeys.MaxFieldBytesFor(maxUnits);
                return true;
            case VarType.Bool:
                nativeType = NativeTypes.Boolean;
                maxFieldBytes = IndexKeys.MaxFieldBytes;
                return true;
            case VarType.UI1:
                nativeType = NativeTypes.Byte;
                maxFieldBytes = IndexKeys.MaxFieldBytes;
                return true;
            case VarType.I2:
                nativeType = NativeTypes.Integer;
                maxFieldBytes = IndexKeys.MaxFieldBytes;
                return true;
            case VarType.I4:
                nativeType = NativeTypes.Long;
                maxFieldBytes = IndexKeys.MaxFieldBytes;
                return true;
            case VarType.I8:
                nativeType = NativeTypes.BigInt;
                maxFieldBytes = IndexKeys.MaxFieldBytes;
                return true;
            case VarType.Currency:
                nativeType = NativeTypes.Currency;
                maxFieldBytes = IndexKeys.MaxFieldBytes;
                return true;
            case VarType.R4:
                nativeType = NativeTypes.Single;
                maxFieldBytes = IndexKeys.MaxFieldBytes;
                return true;
            case VarType.R8:
                nativeType = NativeTypes.Double;
                maxFieldBytes = IndexKeys.MaxFieldBytes;
                return true;
            case VarType.Date:
                nativeType = NativeTypes.DateTime;
                maxFieldBytes = IndexKeys.MaxFieldBytes;
                return true;
            case VarType.Array | VarType.UI1 when bareType is NativeTypes.Binary or NativeTypes.ExtendedDateTime:
                nativeType = bareType.Value;
                maxFieldBytes = IndexKeys.ChunkedFieldBytes(Math.Max(maxUnits, 1));
                return true;
            default:
                return false;
        }
    }

    public static bool TryWriteField(
        Span<byte> dest,
        NativeVariant kv,
        byte nt,
        TextKeyExtent ext,
        int maxBytes,
        DatabaseCollation? collation,
        bool ascending,
        ref byte[]? guidBuf,
        ref char[]? textScratch,
        out int written)
    {
        written = 0;
        SortDescriptor? sortDescriptor = collation?.Sort;
        FieldKeyCodec codec = nt == NativeTypes.Text
            ? new FieldKeyCodec(nt, sortDescriptor)
            : new FieldKeyCodec(nt, null, maxBytes);
        if (kv.Vt == (ushort)VarType.Null)
        {
            if (nt == NativeTypes.Text && sortDescriptor is null)
            {
                return collation is not null
                    && LocaleTextKeys.TryEncodeField(collation.Order, KeyValue.Null, ascending, dest, out written, ext);
            }
            return IndexKeys.TryWriteField(dest, codec, ascending, KeyValue.Null, out written, ext);
        }
        if (nt == NativeTypes.Text)
        {
            // D-STRING-1 / RQ-PERF-01 (perf-text-borrowed-consumers): avoid Bstrs.Chars(...).ToString() per row.
            ReadOnlySpan<char> chars = Bstrs.Chars(kv.Pointer);
            if (sortDescriptor is null)
            {
                return collation is not null
                    && LocaleTextKeys.TryEncode(collation.Order, chars, ascending, dest, out written, ext);
            }
            if (textScratch is null || textScratch.Length < chars.Length)
            {
                if (textScratch is not null)
                {
                    ArrayPool<char>.Shared.Return(textScratch);
                    textScratch = null;
                }
                textScratch = ArrayPool<char>.Shared.Rent(Math.Max(256, chars.Length));
            }
            chars.CopyTo(textScratch);
            return IndexKeys.TryWriteField(dest, codec, ascending, KeyValue.OfText(textScratch.AsMemory(0, chars.Length)), out written, ext);
        }
        KeyValue val;
        if (nt == NativeTypes.Guid)
        {
            ReadOnlySpan<char> chars = Bstrs.Chars(kv.Pointer);
            if (chars.Length < 8 || !chars.StartsWith("{guid ", StringComparison.OrdinalIgnoreCase) || !chars.EndsWith("}")
                || !Guid.TryParse(chars[6..^1], out Guid g))
            {
                return false;
            }
            guidBuf ??= new byte[16];
            _ = g.TryWriteBytes(guidBuf);
            val = KeyValue.OfBytes(guidBuf.AsMemory(0, 16));
        }
        else if (nt is NativeTypes.Binary or NativeTypes.ExtendedDateTime)
        {
            (int lower, int count) = SafeArrays.Shape(kv.Pointer)[0];
            byte[] bytes = count == 0 ? [] : new ReadOnlySpan<byte>(SafeArrays.ElementPointer(kv.Pointer, lower), count).ToArray();
            val = KeyValue.OfBytes(bytes);
        }
        else
        {
            val = nt switch
            {
                NativeTypes.Boolean => new KeyValue(KeyValueKind.Boolean, Boolean: (short)kv.Int64 != 0),
                NativeTypes.Byte => new KeyValue(KeyValueKind.Integer, Integer: (byte)kv.Int64),
                NativeTypes.Integer => new KeyValue(KeyValueKind.Integer, Integer: (short)kv.Int64),
                NativeTypes.Long => new KeyValue(KeyValueKind.Integer, Integer: (int)kv.Int64),
                NativeTypes.BigInt => new KeyValue(KeyValueKind.Integer, Integer: kv.Int64),
                NativeTypes.Currency => new KeyValue(KeyValueKind.ScaledCurrency, Integer: kv.Int64),
                NativeTypes.Single => new KeyValue(KeyValueKind.FloatBits, Bits: (uint)kv.Int64),
                NativeTypes.Double or NativeTypes.DateTime => new KeyValue(KeyValueKind.FloatBits, Bits: (ulong)kv.Int64),
                _ => KeyValue.Null,
            };
        }
        return IndexKeys.TryWriteField(dest, codec, ascending, val, out written, ext);
    }

    public static bool TryCheckUniformRowCompatibility(
        ReadOnlySpan<NativeVariant> row,
        IReadOnlyList<SqlKeyColumnSpec> specs,
        DatabaseCollation? collation,
        VarType[] seenTypes)
    {
        for (int j = 0; j < row.Length; j++)
        {
            SqlKeyColumnSpec spec = j < specs.Count ? specs[j] : default;
            NativeVariant kv = row[j];
            var vt = (VarType)kv.Vt;
            VarType effective;
            if (vt == VarType.Null)
            {
                effective = seenTypes[j];
            }
            else if (seenTypes[j] == VarType.Empty)
            {
                seenTypes[j] = vt;
                effective = vt;
            }
            else if (seenTypes[j] != vt)
            {
                return false;
            }
            else
            {
                effective = vt;
            }

            int units = 0;
            if (vt == VarType.Bstr)
            {
                ReadOnlySpan<char> chars = Bstrs.Chars(kv.Pointer);
                if (spec.IsGuid)
                {
                    if (chars.Length < 8 || !chars.StartsWith("{guid ", StringComparison.OrdinalIgnoreCase) || !chars.EndsWith("}")
                        || !Guid.TryParse(chars[6..^1], out _))
                    {
                        return false;
                    }
                }
                else
                {
                    bool useIndexed = spec.MemoPrefix || spec.UseIndexedPrefix;
                    units = useIndexed ? Math.Min(chars.Length, 255) : chars.Length;
                }
            }
            else if (vt == (VarType.Array | VarType.UI1))
            {
                if (kv.Pointer == 0 || spec.BareNativeType is not (NativeTypes.Binary or NativeTypes.ExtendedDateTime))
                {
                    return false;
                }
                (int Lower, int Count)[] shape = SafeArrays.Shape(kv.Pointer);
                if (shape.Length != 1
                    || (spec.BareNativeType == NativeTypes.Binary && shape[0].Count == 0)
                    || (spec.BareNativeType == NativeTypes.ExtendedDateTime && shape[0].Count != 42))
                {
                    return false;
                }
                units = shape[0].Count;
            }

            if (!TryResolveFieldCodec(effective, spec.IsGuid, spec.BareNativeType, collation, units, out _, out _))
            {
                return false;
            }
        }
        Span<byte> probeDest = stackalloc byte[IndexKeys.MaxUnshortenedKey];
        return TryEncodeFinishedKey(row, specs, collation, probeDest, out _, out _);
    }

    public static bool TryEncodeFinishedKey(
        ReadOnlySpan<NativeVariant> row,
        IReadOnlyList<SqlKeyColumnSpec>? specs,
        DatabaseCollation? collation,
        Span<byte> destination,
        out int finalLength,
        out bool exceededUnshortened)
    {
        finalLength = 0;
        exceededUnshortened = false;
        int k = row.Length;
        Span<(byte NativeType, TextKeyExtent Extent, int MaxBytes, bool Ascending)> codecs = k <= 16
            ? stackalloc (byte, TextKeyExtent, int, bool)[k]
            : new (byte, TextKeyExtent, int, bool)[k];
        int totalMaxBytes = 0;
        for (int j = 0; j < k; j++)
        {
            SqlKeyColumnSpec spec = specs is not null && j < specs.Count ? specs[j] : default;
            NativeVariant kv = row[j];
            var vt = (VarType)kv.Vt;
            TextKeyExtent extent = (spec.MemoPrefix || spec.UseIndexedPrefix)
                ? TextKeyExtent.IndexedPrefix
                : TextKeyExtent.WholeSeekArgument;
            int units = 0;
            VarType effective = vt == VarType.Null ? VarType.Empty : vt;
            if (vt == VarType.Bstr)
            {
                ReadOnlySpan<char> chars = Bstrs.Chars(kv.Pointer);
                if (spec.IsGuid)
                {
                    if (chars.Length < 8 || !chars.StartsWith("{guid ", StringComparison.OrdinalIgnoreCase) || !chars.EndsWith("}")
                        || !Guid.TryParse(chars[6..^1], out _))
                    {
                        return false;
                    }
                }
                else
                {
                    units = extent == TextKeyExtent.IndexedPrefix ? Math.Min(chars.Length, 255) : chars.Length;
                }
            }
            else if (vt == (VarType.Array | VarType.UI1))
            {
                if (kv.Pointer == 0 || spec.BareNativeType is not (NativeTypes.Binary or NativeTypes.ExtendedDateTime))
                {
                    return false;
                }
                (int Lower, int Count)[] shape = SafeArrays.Shape(kv.Pointer);
                if (shape.Length != 1
                    || (spec.BareNativeType == NativeTypes.Binary && shape[0].Count == 0)
                    || (spec.BareNativeType == NativeTypes.ExtendedDateTime && shape[0].Count != 42))
                {
                    return false;
                }
                units = shape[0].Count;
            }

            if (!TryResolveFieldCodec(effective, spec.IsGuid, spec.BareNativeType, collation, units, out byte nt, out int mb))
            {
                return false;
            }
            codecs[j] = (nt, extent, mb, !spec.Descending);
            totalMaxBytes += mb;
        }

        int needed = Math.Max(IndexKeys.MaxUnshortenedKey, totalMaxBytes);
        byte[]? rented = needed > 1024 ? ArrayPool<byte>.Shared.Rent(needed) : null;
        Span<byte> scratch = rented is null ? stackalloc byte[1024] : rented.AsSpan(0, needed);
        byte[]? guidBuf = null;
        char[]? textScratch = null;
        try
        {
            int pos = 0;
            for (int j = 0; j < k; j++)
            {
                (byte nt, TextKeyExtent ext, int mb, bool asc) = codecs[j];
                if (!TryWriteField(scratch[pos..], row[j], nt, ext, mb, collation, asc, ref guidBuf, ref textScratch, out int written))
                {
                    return false;
                }
                pos += written;
            }
            exceededUnshortened = pos > IndexKeys.MaxUnshortenedKey;
            finalLength = IndexKeys.FinishComposite(scratch, pos);
            if (finalLength > destination.Length)
            {
                return false;
            }
            scratch[..finalLength].CopyTo(destination);
            return true;
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
            if (textScratch is not null)
            {
                ArrayPool<char>.Shared.Return(textScratch);
            }
        }
    }
}

/// <summary>
/// Qualified relational comparator over tuple/key <see cref="NativeVariant"/> spans (II-11 §§10–13, T-SQL-31, T-SQL-35).
/// Always applies <see cref="RelationalOrder"/> (or <see cref="CompositeSqlKeys"/> when uniform <see cref="IndexKeys"/>
/// composite key ordering applies) and never substitutes raw VARIANT byte equality.
/// </summary>
public sealed class SqlKeyComparer
{
    public SqlKeyComparer(TextCollation? collation, IReadOnlyList<SqlKeyColumnSpec>? columns = null, bool useCompositeIndexKeys = false)
    {
        Collation = collation;
        Columns = columns;
        UseCompositeIndexKeys = useCompositeIndexKeys && collation is DatabaseCollation;
    }

    public TextCollation? Collation { get; }

    public IReadOnlyList<SqlKeyColumnSpec>? Columns { get; }

    internal bool UseCompositeIndexKeys { get; set; }

    internal bool SawCompositeOverflow { get; private set; }

    public bool TryCompare(
        ReadOnlySpan<NativeVariant> left,
        ReadOnlySpan<NativeVariant> right,
        out int order,
        out SqlFailure? failure)
    {
        order = 0;
        failure = null;
        if (left.Length != right.Length)
        {
            failure = SqlFailure.TempWork(
                SqlPhase.Open,
                "TempWork.KeyArityMismatch",
                $"key cell count mismatch ({left.Length} vs {right.Length})");
            return false;
        }
        if (UseCompositeIndexKeys && Collation is DatabaseCollation dbCol && left.Length > 0)
        {
            bool pairUniform = true;
            for (int i = 0; i < left.Length; i++)
            {
                if (left[i].Vt != (ushort)VarType.Null && right[i].Vt != (ushort)VarType.Null && left[i].Vt != right[i].Vt)
                {
                    pairUniform = false;
                    break;
                }
            }
            if (pairUniform)
            {
                Span<byte> keyL = stackalloc byte[IndexKeys.MaxUnshortenedKey];
                Span<byte> keyR = stackalloc byte[IndexKeys.MaxUnshortenedKey];
                if (CompositeSqlKeys.TryEncodeFinishedKey(left, Columns, dbCol, keyL, out int lenL, out bool overL)
                    && CompositeSqlKeys.TryEncodeFinishedKey(right, Columns, dbCol, keyR, out int lenR, out bool overR))
                {
                    if (overL || overR)
                    {
                        SawCompositeOverflow = true;
                    }
                    order = IndexKeys.Compare(keyL[..lenL], keyR[..lenR]);
                    return true;
                }
            }
        }
        for (int i = 0; i < left.Length; i++)
        {
            SqlKeyColumnSpec spec = Columns is not null && i < Columns.Count ? Columns[i] : default;
            bool ok = spec.IsGuid
                ? RelationalOrder.TryCompareGuid(left[i], right[i], out int c)
                : spec.MemoPrefix
                    ? RelationalOrder.TryComparePrefix(left[i], right[i], Collation, 255, out c)
                    : RelationalOrder.TryCompare(left[i], right[i], Collation, out c);
            if (!ok)
            {
                failure = SqlFailure.Open(
                    SqlPhase.Open,
                    "NotModelled.MixedOrderTypes",
                    "comparison over values the relational order does not rank against each other");
                return false;
            }
            if (c != 0)
            {
                order = spec.Descending ? -c : c;
                return true;
            }
        }
        return true;
    }

    public bool TryAreSqlKeysEqual(
        ReadOnlySpan<NativeVariant> left,
        ReadOnlySpan<NativeVariant> right,
        out bool equal,
        out SqlFailure? failure)
    {
        if (!TryCompare(left, right, out int cmp, out failure))
        {
            equal = false;
            return false;
        }
        equal = cmp == 0;
        return true;
    }
}

/// <summary>
/// Deterministic, seed-parameterized relational hash congruent with <see cref="RelationalOrder"/> (II-11 §20, T-SQL-31, T-SQL-60).
/// Any two values considered equal by <see cref="RelationalOrder"/> produce the same hash under a given seed;
/// hash equality is never treated as SQL equality without a residual qualified comparison.
/// </summary>
public static unsafe class RelationalHash
{
    private const int ThreadTextScratchLength = 512;

    [ThreadStatic]
    private static char[]? t_hashTextScratch;

    public static bool TryHashTuple(
        ReadOnlySpan<NativeVariant> cells,
        TextCollation? collation,
        ulong seed,
        out ulong hash,
        IReadOnlyList<SqlKeyColumnSpec>? specs = null)
    {
        ulong acc = Mix64(seed ^ (ulong)cells.Length);
        for (int i = 0; i < cells.Length; i++)
        {
            SqlKeyColumnSpec spec = specs is not null && i < specs.Count ? specs[i] : default;
            if (!TryHashValue(cells[i], collation, seed ^ (ulong)(i + 1) * 0x9E3779B97F4A7C15UL, spec.MemoPrefix, spec.IsGuid, out ulong cellHash))
            {
                hash = 0;
                return false;
            }
            acc = Mix64(acc ^ cellHash);
        }
        hash = acc;
        return true;
    }

    public static bool TryHashValue(
        in NativeVariant value,
        TextCollation? collation,
        ulong seed,
        bool memoPrefix,
        bool isGuid,
        out ulong hash)
    {
        hash = 0;
        VarType vt = (VarType)value.Vt;
        if (vt == VarType.Null)
        {
            hash = Mix64(seed ^ 0xA0761D6478BD642FUL);
            return true;
        }
        if (vt == VarType.Bstr)
        {
            ReadOnlySpan<char> chars = Bstrs.Chars(value.Pointer);
            if (isGuid)
            {
                if (!RelationalOrder.TryParseGuidBstr(chars, out Guid g))
                {
                    return false;
                }
                Span<byte> raw = stackalloc byte[16];
                Span<byte> ordered = stackalloc byte[16];
                _ = g.TryWriteBytes(raw);
                ScalarCodecs.GuidTextOrder(raw, ordered);
                hash = HashBytes(ordered, seed ^ 0xE7037ED1A0B428DBUL);
                return true;
            }
            if (collation is not DatabaseCollation dbCol)
            {
                return false;
            }
            TextKeyExtent extent = memoPrefix ? TextKeyExtent.IndexedPrefix : TextKeyExtent.WholeSeekArgument;
            if (memoPrefix && chars.Length > 255)
            {
                chars = chars[..255];
            }
            int maxBytes = dbCol.Sort is { } sort
                ? new FieldKeyCodec(NativeTypes.Text, sort).MaxFieldBytesFor(chars.Length)
                : LocaleTextKeys.MaxFieldBytesFor(chars.Length);
            byte[]? rented = maxBytes > 2048 ? ArrayPool<byte>.Shared.Rent(maxBytes) : null;
            Span<byte> keyBuf = rented is null ? stackalloc byte[maxBytes] : rented.AsSpan(0, maxBytes);
            try
            {
                int len;
                if (dbCol.Sort is { } s)
                {
                    // D-STRING-1 / RQ-PERF-01 (perf-text-borrowed-consumers): borrow thread-local or pooled char buffer
                    // instead of allocating chars.ToArray() per hashed Text value.
                    char[]? rentedChars = null;
                    char[] textBuf;
                    if (chars.Length <= ThreadTextScratchLength)
                    {
                        textBuf = t_hashTextScratch ??= new char[ThreadTextScratchLength];
                    }
                    else
                    {
                        rentedChars = ArrayPool<char>.Shared.Rent(chars.Length);
                        textBuf = rentedChars;
                    }
                    try
                    {
                        chars.CopyTo(textBuf);
                        if (!IndexKeys.TryWriteField(keyBuf, new FieldKeyCodec(NativeTypes.Text, s), ascending: true, KeyValue.OfText(textBuf.AsMemory(0, chars.Length)), out len, extent))
                        {
                            return false;
                        }
                    }
                    finally
                    {
                        if (rentedChars is not null)
                        {
                            ArrayPool<char>.Shared.Return(rentedChars);
                        }
                    }
                }
                else
                {
                    if (!LocaleTextKeys.TryEncode(dbCol.Order, chars, ascending: true, keyBuf, out len, extent))
                    {
                        return false;
                    }
                }
                hash = HashBytes(keyBuf[..len], seed ^ 0x8EBC6AF09C88C6E3UL);
                return true;
            }
            finally
            {
                if (rented is not null)
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }
        if (vt == (VarType.Array | VarType.UI1))
        {
            if (value.Pointer == 0)
            {
                return false;
            }
            (int lower, int count)[] shape = SafeArrays.Shape(value.Pointer);
            if (shape.Length != 1)
            {
                return false;
            }
            ReadOnlySpan<byte> bytes = shape[0].count == 0
                ? default
                : new ReadOnlySpan<byte>(SafeArrays.ElementPointer(value.Pointer, shape[0].lower), shape[0].count);
            if (isGuid)
            {
                if (bytes.Length != 16)
                {
                    return false;
                }
                Span<byte> ordered = stackalloc byte[16];
                ScalarCodecs.GuidTextOrder(bytes, ordered);
                hash = HashBytes(ordered, seed ^ 0xE7037ED1A0B428DBUL);
                return true;
            }
            hash = HashBytes(bytes, seed ^ 0x589965CC75374CC3UL);
            return true;
        }
        if (vt == VarType.Decimal)
        {
            decimal d = OwnedVariant.ReadDecimal(value).ToDecimal();
            double asDouble = (double)d;
            if (RelationalOrder.CompareDecimalToDouble(d, asDouble) == 0)
            {
                // Exact IEEE-754 double (includes 0m -> +0.0 and all integers <= 2^53): hash in double domain.
                ulong bits = unchecked((ulong)BitConverter.DoubleToInt64Bits(asDouble));
                hash = Mix64(seed ^ bits ^ 0x2D358DCCAA6C78A5UL);
                return true;
            }
            if (d >= long.MinValue && d <= long.MaxValue && decimal.Truncate(d) == d)
            {
                // Exact Int64 outside double precision: hash in Int64 domain.
                long intFromDec = (long)d;
                hash = Mix64(seed ^ unchecked((ulong)intFromDec) ^ 0x4B8F9A21C3E7D605UL);
                return true;
            }
            const decimal MinCurrency = -922337203685477.5808m;
            const decimal MaxCurrency = 922337203685477.5807m;
            if (d >= MinCurrency && d <= MaxCurrency)
            {
                decimal scaled = d * 10_000m;
                if (decimal.Truncate(scaled) == scaled)
                {
                    // Exact Currency outside double precision: hash in Currency domain.
                    long cyFromDec = decimal.ToOACurrency(d);
                    hash = Mix64(seed ^ unchecked((ulong)cyFromDec) ^ 0x7F3A1C9E5B2D8411UL);
                    return true;
                }
            }
            decimal norm = d == 0m ? 0m : d / 1.0000000000000000000000000000m;
            DecimalValue dv = DecimalValue.FromDecimal(norm);
            Span<byte> buf = stackalloc byte[14];
            buf[0] = dv.Scale;
            buf[1] = dv.Negative ? (byte)1 : (byte)0;
            BinaryPrimitives.WriteUInt32LittleEndian(buf[2..], dv.High32);
            BinaryPrimitives.WriteUInt64LittleEndian(buf[6..], dv.Low64);
            hash = HashBytes(buf, seed ^ 0x1D8E4E27C47D124FUL);
            return true;
        }
        if (RelationalOrder.Integral(value, out long intVal))
        {
            // II-11 §20 / T-SQL-31 (BUG-CRB-015): any Integral exactly representable as IEEE-754 double (which includes
            // every integer representable in Currency, since |Currency| < 2^50 < 2^53) hashes in the exact double
            // domain; higher-precision VT_I8 values cannot equal any double or Currency and hash in their own domain.
            double asDouble = intVal;
            if (RelationalOrder.CompareInt64ToDouble(intVal, asDouble) == 0)
            {
                ulong bits = unchecked((ulong)BitConverter.DoubleToInt64Bits(asDouble));
                hash = Mix64(seed ^ bits ^ 0x2D358DCCAA6C78A5UL);
            }
            else
            {
                hash = Mix64(seed ^ unchecked((ulong)intVal) ^ 0x4B8F9A21C3E7D605UL);
            }
            return true;
        }
        if (vt == VarType.Currency)
        {
            // II-11 §20 / T-SQL-31 (BUG-CRB-015): Currency (cyScaled / 10,000) is an exact dyadic rational iff
            // cyScaled % 625 == 0; when exact as double (which covers every integer Currency and exact binary fractions),
            // hash in the exact double domain so equal Integral/Currency/Double values share one hash.
            long cyScaled = value.Int64;
            if (cyScaled % 625 == 0)
            {
                double asDouble = (cyScaled / 625) / 16.0;
                if (RelationalOrder.CompareCurrencyToDouble(cyScaled, asDouble) == 0)
                {
                    ulong bits = unchecked((ulong)BitConverter.DoubleToInt64Bits(asDouble));
                    hash = Mix64(seed ^ bits ^ 0x2D358DCCAA6C78A5UL);
                    return true;
                }
            }
            hash = Mix64(seed ^ unchecked((ulong)cyScaled) ^ 0x7F3A1C9E5B2D8411UL);
            return true;
        }
        if (RelationalOrder.FloatDouble(value, out double num))
        {
            // BitConverter.DoubleToInt64Bits preserves -0.0 distinct from +0.0 and maps all exact-double equal
            // numeric values (e.g. I4/I8 1, R8 1.0, Currency 1.0000) to the exact same 64-bit IEEE representation.
            ulong bits = unchecked((ulong)BitConverter.DoubleToInt64Bits(num));
            hash = Mix64(seed ^ bits ^ 0x2D358DCCAA6C78A5UL);
            return true;
        }
        return false;
    }

    public static ulong HashBytes(ReadOnlySpan<byte> bytes, ulong seed)
    {
        ulong h = 0xCBF29CE484222325UL ^ seed;
        foreach (byte b in bytes)
        {
            h ^= b;
            h *= 0x100000001B3UL;
        }
        return Mix64(h);
    }

    public static ulong Mix64(ulong z)
    {
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }
}
