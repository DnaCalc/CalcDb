using System.Buffers;
using System.Buffers.Binary;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Spill;

/// <summary>Key column attributes used by relational comparers and hashers across spill operators.</summary>
public readonly record struct SqlKeyColumnSpec(bool Descending = false, bool MemoPrefix = false, bool IsGuid = false);

/// <summary>
/// Qualified relational comparator over tuple/key <see cref="NativeVariant"/> spans (II-11 §§10–13, T-SQL-31, T-SQL-35).
/// Always applies <see cref="RelationalOrder"/> and never substitutes raw VARIANT byte equality.
/// </summary>
public sealed class SqlKeyComparer
{
    public SqlKeyComparer(TextCollation? collation, IReadOnlyList<SqlKeyColumnSpec>? columns = null)
    {
        Collation = collation;
        Columns = columns;
    }

    public TextCollation? Collation { get; }

    public IReadOnlyList<SqlKeyColumnSpec>? Columns { get; }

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
                if (chars.Length < 8 || !chars.StartsWith("{guid ", StringComparison.OrdinalIgnoreCase) || !chars.EndsWith("}")
                    || !Guid.TryParse(chars[6..^1], out Guid g))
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
            hash = HashBytes(bytes, seed ^ 0x589965CC75374CC3UL);
            return true;
        }
        if (vt == VarType.Decimal)
        {
            decimal d = OwnedVariant.ReadDecimal(value).ToDecimal();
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
