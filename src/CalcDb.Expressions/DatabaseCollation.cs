using System.Buffers;
using System.Buffers.Binary;

using CalcDb.Format;
using CalcDb.Values.Scalar;

namespace CalcDb.Expressions;

/// <summary>
/// The kernel's <see cref="TextCollation"/> seam over the one key codec (W-04/weight-tables-per-sort-order, task 73vf;
/// II-10 §14): Database compare mode orders two texts by their whole sort keys under the database's sort order
/// (<see cref="TextOrder"/>), so <c>'a' = 'A'</c>, <c>'a' = 'a '</c> and <c>'æ' = 'ae'</c> hold and <c>'ä' = 'a'</c> does
/// not, as ACE answers (r-expr-1b/str-strcomp-and-text-operators, cmp-cross-types). Like compares units by the PAT-03 lowercase
/// mapping, not by this order, except for indexed Text prefix LIKE (<see cref="CollationLikePrefix"/>; R-SORT-3 LIKE-RANGE-01/05).
/// </summary>
public sealed class DatabaseCollation : TextCollation
{
    private const int StackKeyBytes = 2048;
    private readonly SortDescriptor? _sort;
    private readonly TextSortOrder _order;

    public DatabaseCollation(SortDescriptor sort, string identity)
    {
        _sort = sort;
        _order = sort.Family == TextSortFamily.GeneralLegacy
            ? new TextSortOrder(1033, 0, 0)
            : new TextSortOrder(1033, 0, 1);
        Identity = identity;
    }

    private DatabaseCollation(SortDescriptor? sort, TextSortOrder order, string identity)
    {
        _sort = sort;
        _order = order;
        Identity = identity;
    }

    /// <summary>
    /// The collation of a database's sort order, or null when its order is outside the General family and recorded
    /// non-General locales (NotModelled.SortOrder; evidence/r-q63-ready-gate/sort-non-general-collation-keys-accdb 0185fad55b.a1).
    /// </summary>
    public static DatabaseCollation? For(TextSortOrder order)
    {
        if (SortDescriptors.For(order, out _) is { } sort)
        {
            return new DatabaseCollation(sort, order, order.ToString());
        }
        if (order is { Reserved: 0, Version: 0, Identifier: LocaleTextKeys.UkEnglishId or LocaleTextKeys.RussianId or LocaleTextKeys.GreekId })
        {
            // evidence/r-sort-3b/lu-like-vs-range (d9ec4eed89.a1), r-q65/61637487c6.a1 calls 10-29,
            // r-q66-ready-gate/schema-accept-fr-and-lu-unique-accdb (216d483f43.a1 calls 88-120):
            // UK English (0x0809), Russian (0x0419), and Greek (0x0408) share GeneralLegacy (1033/0) weights.
            return new DatabaseCollation(SortDescriptors.GeneralLegacy, order, order.ToString());
        }
        if (order.Identifier != LocaleTextKeys.InvalidId
            && !LocaleTextKeys.IsCatalogOnlyUnsupportedSentinel(order)
            && LocaleTextKeys.IsSupported(order))
        {
            // Admit all remaining recorded non-General locales supported by LocaleTextKeys (II-05 §§4–5, R-SORT-3,
            // r-q60, r-q62, r-q63, r-q73, r-q75, r-q77); LocaleTextKeys.TryEncode enforces each locale's exact
            // recorded character/digraph repertoire and fails closed as NotModelled.SortOrder outside it.
            return new DatabaseCollation(null, order, order.ToString());
        }
        return null;
    }

    public SortDescriptor? Sort => _sort;

    public TextSortOrder Order => _order;

    public override string Identity { get; }

    public override bool HasCompleteRepertoire => _sort is not null;

    public override bool UsesAsciiWordOrdinalIgnoreCaseEquality => _sort is not null;

    /// <summary>
    /// Pre-encode a text's whole comparison key into <paramref name="destination"/> for repeated comparisons against
    /// the same right-hand operand via <see cref="TryCompareWithEncodedRight"/> (Wave 22D).
    /// </summary>
    public bool TryEncodeWholeKey(ReadOnlySpan<char> text, Span<byte> destination, out int written)
    {
        if (_sort is { } sort)
        {
            return TextOrder.TryEncodeWholeKey(sort, text, destination, out written);
        }
        written = 0;
        return false;
    }

    /// <summary>Compare <paramref name="left"/> against a key encoded by <see cref="TryEncodeWholeKey"/> (Wave 22D).</summary>
    public bool TryCompareWithEncodedRight(ReadOnlySpan<char> left, ReadOnlySpan<byte> encodedRight, out int order)
    {
        if (_sort is { } sort)
        {
            order = TextOrder.CompareWithEncodedRight(sort, left, encodedRight);
            return true;
        }
        order = 0;
        return false;
    }

    public override bool TryCompare(ReadOnlySpan<char> left, ReadOnlySpan<char> right, out int order)
    {
        if (_sort is { } sort)
        {
            order = TextOrder.Compare(sort, left, right);
            return true;
        }

        int leftCap = LocaleTextKeys.MaxFieldBytesFor(left.Length);
        int rightCap = LocaleTextKeys.MaxFieldBytesFor(right.Length);
        byte[]? rentedLeft = leftCap > StackKeyBytes ? ArrayPool<byte>.Shared.Rent(leftCap) : null;
        byte[]? rentedRight = rightCap > StackKeyBytes ? ArrayPool<byte>.Shared.Rent(rightCap) : null;
        Span<byte> a = rentedLeft is null ? stackalloc byte[leftCap] : rentedLeft.AsSpan(0, leftCap);
        Span<byte> b = rentedRight is null ? stackalloc byte[rightCap] : rentedRight.AsSpan(0, rightCap);
        try
        {
            if (!LocaleTextKeys.TryEncode(_order, left, ascending: true, a, out int la, TextKeyExtent.WholeSeekArgument)
                || !LocaleTextKeys.TryEncode(_order, right, ascending: true, b, out int lb, TextKeyExtent.WholeSeekArgument))
            {
                order = 0;
                return false;
            }
            order = a[..la].SequenceCompareTo(b[..lb]);
            return true;
        }
        finally
        {
            if (rentedLeft is not null)
            {
                ArrayPool<byte>.Shared.Return(rentedLeft);
            }
            if (rentedRight is not null)
            {
                ArrayPool<byte>.Shared.Return(rentedRight);
            }
        }
    }

    public override int Compare(ReadOnlySpan<char> left, ReadOnlySpan<char> right)
    {
        if (TryCompare(left, right, out int order))
        {
            return order;
        }
        throw new InvalidOperationException($"Unrecorded character in non-General collation {_order} (NotModelled.SortOrder).");
    }
}

/// <summary>
/// Collation-order prefix matcher for <c>K LIKE '&lt;prefix&gt;*'</c> on a Text column that leads a single-column non-unique
/// ascending index (qualified.md R-SORT-3 LIKE-RANGE-01/05; evidence/r-q-fmt-sort/like-index-accdb,
/// evidence/r-sort-3/like-prefix-accdb, evidence/r-sort-3b/lg-like-vs-range, evidence/r-sort-3b/lu-like-vs-range,
/// evidence/r-cursor-1b/filter-expression-forms). Uses the one native key codec (<see cref="IndexKeys.TryWriteField"/>) to
/// extract the prefix's primary and unstripped secondary weight streams and matches every subject whose indexed key starts
/// with those primary and secondary weights (so <c>'a*'</c> admits <c>'æ'</c>/<c>'Ａ'</c>/<c>'\uD840\uDC00a'</c> while
/// excluding <c>'å'</c>/<c>'A\u030A'</c>, and <c>'é*'</c> admits decomposed <c>'e\u0301'</c> while <c>'e*'</c> excludes it).
/// </summary>
internal sealed class CollationLikePrefix
{
    private const byte SecondaryPlaceholder = 0x02;
    private const byte FlagDefault = 3;
    private const int PositionBase = 0x8000 | 7;
    private const int StackKeyBytes = 2048;
    private const char ProlongedMark = '\u30FC';
    private const char HalfwidthProlongedMark = '\uFF70';

    private readonly DatabaseCollation _collation;
    private readonly FieldKeyCodec? _codec;
    private readonly byte[] _primary;
    private readonly byte[] _secondary;
    private readonly byte[] _flags;
    private readonly int _offsetCount;

    private CollationLikePrefix(DatabaseCollation collation, FieldKeyCodec? codec, byte[] primary, byte[] secondary, byte[] flags, int offsetCount)
    {
        _collation = collation;
        _codec = codec;
        _primary = primary;
        _secondary = secondary;
        _flags = flags;
        _offsetCount = offsetCount;
    }

    public SortDescriptor? Sort => _collation.Sort;

    public bool Matches(DatabaseCollation collation) =>
        ReferenceEquals(_collation.Sort, collation.Sort) && _collation.Order == collation.Order;

    private static bool TryEncodePrefixKey(
        DatabaseCollation collation,
        FieldKeyCodec? codec,
        ReadOnlyMemory<char> text,
        TextKeyExtent extent,
        Span<byte> dest,
        out int written)
    {
        if (codec is { } someCodec)
        {
            return IndexKeys.TryWriteField(dest, someCodec, ascending: true, KeyValue.OfText(text), out written, extent);
        }
        return LocaleTextKeys.TryEncodeForwardSecondary(collation.Order, text.Span, ascending: true, dest, out written, extent);
    }

    /// <summary>Whether <paramref name="prefix"/> under <paramref name="collation"/> is in the recorded collation-prefix domain.</summary>
    public static bool IsSupportedPrefix(DatabaseCollation collation, string prefix)
    {
        if (prefix.Length == 0 || prefix.Length > 255)
        {
            return false;
        }
        SortDescriptor classSource;
        if (collation.Sort is { } sort)
        {
            if (sort.Family is not (TextSortFamily.GeneralLegacy or TextSortFamily.General))
            {
                return false;
            }
            classSource = sort;
        }
        else if (collation.Order is
        {
            Reserved: 0,
            Version: 0,
            Identifier: LocaleTextKeys.LithuanianId
                    or LocaleTextKeys.GermanId
                    or LocaleTextKeys.SpanishId
                    or LocaleTextKeys.FrenchId
                    or LocaleTextKeys.CzechId
                    or LocaleTextKeys.SwedishId
                    or LocaleTextKeys.TurkishId
                    or LocaleTextKeys.JapaneseId,
        })
        {
            // r-q65/61637487c6.a1 call 56 (0x0427 Lithuanian) and
            // evidence/r-q109-ready-gate/sort-memo-indexing-and-collation-corners-accdb-mdb (88d96758fb.a1 calls 314..494:
            // 0x0407 German, 0x040A Spanish, 0x040C French, 0x0405 Czech, 0x041D Swedish, 0x041F Turkish, 0x0411 Japanese):
            // indexed LIKE '<prefix>*' uses collation-key prefix matching over each locale's recorded repertoire.
            classSource = SortDescriptors.GeneralLegacy;
            Span<byte> probe = stackalloc byte[LocaleTextKeys.MaxFieldBytesFor(prefix.Length)];
            if (!LocaleTextKeys.TryEncodeForwardSecondary(collation.Order, prefix, ascending: true, probe, out int probeLen, TextKeyExtent.WholeSeekArgument))
            {
                return false;
            }
            if (collation.Order.Identifier == LocaleTextKeys.FrenchId && probeLen >= 3)
            {
                // evidence/r-q109-ready-gate/sort-memo-indexing-and-collation-corners-accdb-mdb (88d96758fb.a1 call 379):
                // French (0x040C) reverses secondary weights in index keys; only unaccented prefixes ('co*', secLen == 0)
                // are recorded for indexed LIKE. Refuse accented French prefixes until probed.
                int pSep = probe[1..probeLen].IndexOf((byte)0x01);
                if (pSep >= 0 && SecondaryLength(probe[(1 + pSep + 1)..probeLen]) > 0)
                {
                    return false;
                }
            }
        }
        else
        {
            return false;
        }
        int lastSignificant = prefix.Length - 1;
        while (lastSignificant >= 0 && classSource.ClassOf(prefix[lastSignificant]) == TextRecordClass.Ignored)
        {
            lastSignificant--;
        }
        if (lastSignificant >= 0 && prefix[lastSignificant] == ' ')
        {
            return false;
        }
        bool hasModifier = false;
        foreach (char c in prefix)
        {
            TextRecordClass cls = classSource.ClassOf(c);
            if (cls == TextRecordClass.Unprintable || c is ProlongedMark or HalfwidthProlongedMark)
            {
                return false;
            }
            if (cls == TextRecordClass.UnprintableModifier)
            {
                hasModifier = true;
            }
        }
        if (hasModifier && collation.Sort is { } modSort)
        {
            // Refuse a leading 0x01 modifier whose trailing <= 0x02 secondary tail gets trimmed when no > 0x02 weight follows
            // (e.g. "\u3099a*"), since TextKeys strips 0x01 in "\u3099a" while the '\u00E9' probe retains it (unprobed for indexed LIKE).
            var codec = new FieldKeyCodec(NativeTypes.Text, modSort);
            string probe = prefix + "\u00E9";
            int cap = codec.MaxFieldBytesFor(probe.Length);
            byte[]? rented = cap > StackKeyBytes ? ArrayPool<byte>.Shared.Rent(cap) : null;
            Span<byte> buf = rented is null ? stackalloc byte[cap] : rented.AsSpan(0, cap);
            try
            {
                if (!TryEncodePrefixKey(collation, codec, probe.AsMemory(), TextKeyExtent.WholeSeekArgument, buf, out int len)
                    || len < 3
                    || buf[0] != 0x7F)
                {
                    return false;
                }
                int pSep = buf[1..len].IndexOf((byte)0x01);
                if (pSep < 0)
                {
                    return false;
                }
                int secStart = 1 + pSep + 1;
                int secLen = SecondaryLength(buf[secStart..len]);
                if (secLen < 1 || HasTrailingSubPlaceholder(buf.Slice(secStart, secLen - 1)))
                {
                    return false;
                }
            }
            finally
            {
                if (rented is not null)
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }
        return true;
    }

    /// <summary>
    /// Compile <paramref name="prefix"/> under <paramref name="collation"/>, or return null when the sort family or prefix
    /// contains unrecorded characters (General 97, trailing space, unprintable positional characters, or kana prolonged marks).
    /// </summary>
    public static CollationLikePrefix? TryCompile(DatabaseCollation collation, string prefix)
    {
        if (!IsSupportedPrefix(collation, prefix))
        {
            return null;
        }

        // Count character offsets (for level-4 positional boundary) and flagged records (for level-3 small-kana flags),
        // matching TextKeys.EncodeGeneral (II-05 §5.2).
        SortDescriptor classSource = collation.Sort ?? SortDescriptors.GeneralLegacy;
        int offsetCount = 0;
        int flagCount = 0;
        for (int idx = 0; idx < prefix.Length; idx++)
        {
            char c = prefix[idx];
            if (collation.Sort is null && LocaleTextKeys.TryGetOverrideAdvance(collation.Order, prefix, idx, out int advanceChars, out int offsetAdvance))
            {
                offsetCount += offsetAdvance;
                idx += advanceChars - 1;
                continue;
            }
            switch (classSource.ClassOf(c))
            {
                case TextRecordClass.Simple:
                    offsetCount += classSource.SimplePlaceholderCount(c);
                    break;
                case TextRecordClass.International:
                    offsetCount++;
                    break;
                case TextRecordClass.InternationalFlagged:
                    offsetCount++;
                    flagCount++;
                    break;
                case TextRecordClass.UnprintableModifier:
                    // II-05 §5 (BUG-HRV-034, r-q73-q2.a1): a leading modifier starts secondary without advancing offset.
                    break;
            }
        }

        FieldKeyCodec? codec = collation.Sort is { } s ? new FieldKeyCodec(NativeTypes.Text, s) : null;
        int maxBytes1 = codec is { } c1 ? c1.MaxFieldBytesFor(prefix.Length) : LocaleTextKeys.MaxFieldBytesFor(prefix.Length);
        byte[] buf1 = new byte[maxBytes1];
        if (!TryEncodePrefixKey(collation, codec, prefix.AsMemory(), TextKeyExtent.WholeSeekArgument, buf1, out int len1)
            || len1 < 2
            || buf1[0] != 0x7F)
        {
            return null;
        }
        int pSep1 = buf1.AsSpan(1, len1 - 1).IndexOf((byte)0x01);
        if (pSep1 < 0)
        {
            return null;
        }
        byte[] primary = buf1.AsSpan(1, pSep1).ToArray();

        // Extract level-3 later flags for the prefix (trailing FlagDefault = 3 omitted in the encoded stream).
        byte[] flags = [];
        if (flagCount > 0)
        {
            flags = new byte[flagCount];
            Array.Fill(flags, FlagDefault);
            int secStart1 = 1 + pSep1 + 1;
            int secLen1 = SecondaryLength(buf1.AsSpan(secStart1, len1 - secStart1));
            if (secLen1 < 0)
            {
                return null;
            }
            int tail1 = secStart1 + secLen1;
            if (tail1 + 2 < len1 && buf1[tail1] == 0x01 && buf1[tail1 + 1] == 0x01 && buf1[tail1 + 2] != 0x01)
            {
                int flagStart = tail1 + 2;
                int ff = buf1.AsSpan(flagStart, len1 - flagStart).IndexOf((byte)0xFF);
                if (ff > 0)
                {
                    ReadOnlySpan<byte> packed = buf1.AsSpan(flagStart, ff);
                    for (int i = 0; i < flagCount; i++)
                    {
                        flags[i] = ReadPackedFlag(packed, i);
                    }
                }
            }
        }

        byte[] secondary;
        if (collation.Sort is null && collation.Order.Identifier == LocaleTextKeys.TurkishId)
        {
            // Every recorded Turkish 0x041F character (ASCII + ç/ğ/ı/İ/ö/ş/ü) has placeholder secondary 0x02;
            // verify the prefix itself carries no non-placeholder secondary weights.
            int secStartTr = 1 + pSep1 + 1;
            int secLenTr = SecondaryLength(buf1.AsSpan(secStartTr, len1 - secStartTr));
            if (secLenTr != 0)
            {
                return null;
            }
            secondary = [];
        }
        else
        {
            // Append a sentinel with non-placeholder secondary weight ('é' sec 0x0E for General/German/Spanish/French/Czech/Swedish/Japanese,
            // 'ą' sec 0x0F for Lithuanian) so trailing 0x02 placeholders belonging to the prefix are preserved,
            // then strip the sentinel's trailing secondary byte to obtain the exact unstripped secondary prefix.
            string probe = prefix + (collation.Sort is null && collation.Order.Identifier == LocaleTextKeys.LithuanianId ? "\u0105" : "\u00E9");
            int maxBytes2 = codec is { } c2 ? c2.MaxFieldBytesFor(probe.Length) : LocaleTextKeys.MaxFieldBytesFor(probe.Length);
            byte[] buf2 = new byte[maxBytes2];
            if (!TryEncodePrefixKey(collation, codec, probe.AsMemory(), TextKeyExtent.WholeSeekArgument, buf2, out int len2)
                || len2 < 3
                || buf2[0] != 0x7F)
            {
                return null;
            }
            int pSep2 = buf2.AsSpan(1, len2 - 1).IndexOf((byte)0x01);
            if (pSep2 < 0)
            {
                return null;
            }
            int secStart2 = 1 + pSep2 + 1;
            int secLen2 = SecondaryLength(buf2.AsSpan(secStart2, len2 - secStart2));
            if (secLen2 < 1)
            {
                return null;
            }
            secondary = buf2.AsSpan(secStart2, secLen2 - 1).ToArray();
            if (HasTrailingSubPlaceholder(secondary))
            {
                return null;
            }
        }
        return new CollationLikePrefix(collation, codec, primary, secondary, flags, offsetCount);
    }

    /// <summary>
    /// Whether <paramref name="subject"/> (up to 255 indexed UTF-16 units) begins with this prefix's weights across levels 1–4.
    /// Returns <see langword="null"/> when a subject hits an unrecorded non-General character (<paramref name="unrecordedSortOrder"/>)
    /// or has an interior positional entry inside an unrecorded multi-char or expansion prefix boundary.
    /// </summary>
    public bool? TryMatch(ReadOnlyMemory<char> subject, out bool unrecordedSortOrder)
    {
        unrecordedSortOrder = false;
        int unitsLen = Math.Min(subject.Length, 255);
        int maxBytes = _codec is { } c ? c.MaxFieldBytesFor(unitsLen) : LocaleTextKeys.MaxFieldBytesFor(unitsLen);
        byte[]? rented = maxBytes > StackKeyBytes ? ArrayPool<byte>.Shared.Rent(maxBytes) : null;
        Span<byte> buf = rented is null ? stackalloc byte[maxBytes] : rented.AsSpan(0, maxBytes);
        try
        {
            if (!TryEncodePrefixKey(_collation, _codec, subject, TextKeyExtent.IndexedPrefix, buf, out int written))
            {
                if (_collation.Sort is null)
                {
                    unrecordedSortOrder = true;
                    return null;
                }
                return false;
            }
            if (written < 2 || buf[0] != 0x7F)
            {
                return false;
            }
            int pSep = buf.Slice(1, written - 1).IndexOf((byte)0x01);
            if (pSep < 0)
            {
                return false;
            }
            if (!buf.Slice(1, pSep).StartsWith(_primary))
            {
                return false;
            }
            int secStart = 1 + pSep + 1;
            int secLen = SecondaryLength(buf.Slice(secStart, written - secStart));
            if (secLen < 0)
            {
                return false;
            }
            ReadOnlySpan<byte> subSecondary = buf.Slice(secStart, secLen);
            for (int i = 0; i < _secondary.Length; i++)
            {
                byte sb = i < subSecondary.Length ? subSecondary[i] : SecondaryPlaceholder;
                if (sb != _secondary[i])
                {
                    return false;
                }
            }

            // Levels 3 (later flags / small kana) and 4 (positional unprintable entries before prefix end).
            int tail = secStart + secLen;
            if (tail + 2 < written && buf[tail] == 0x01 && buf[tail + 1] == 0x01)
            {
                int pos = tail + 2;
                if (buf[pos] != 0x01)
                {
                    int ff = buf.Slice(pos, written - pos).IndexOf((byte)0xFF);
                    if (ff < 0)
                    {
                        return false;
                    }
                    ReadOnlySpan<byte> packed = buf.Slice(pos, ff);
                    for (int i = 0; i < _flags.Length; i++)
                    {
                        if (ReadPackedFlag(packed, i) != _flags[i])
                        {
                            return false;
                        }
                    }
                    // Advance to positional section (if present): 0x01 never appears in WriteLaterFlags.
                    int posMarker = buf.Slice(pos + ff, written - 1 - (pos + ff)).IndexOf((byte)0x01);
                    if (posMarker >= 0 && _offsetCount > 0)
                    {
                        int uStart = pos + ff + posMarker + 1;
                        if (uStart + 2 <= written)
                        {
                            int firstOffset = (BinaryPrimitives.ReadUInt16BigEndian(buf.Slice(uStart, 2)) - PositionBase) / 4;
                            bool? posDecision = CheckPositionalOffset(firstOffset);
                            if (posDecision is not true)
                            {
                                return posDecision;
                            }
                        }
                    }
                }
                else
                {
                    // No later flags (f == 0): every prefix flag must be FlagDefault.
                    for (int i = 0; i < _flags.Length; i++)
                    {
                        if (_flags[i] != FlagDefault)
                        {
                            return false;
                        }
                    }
                    // Positional section starts right after 0x01.
                    if (_offsetCount > 0 && pos + 3 <= written)
                    {
                        int firstOffset = (BinaryPrimitives.ReadUInt16BigEndian(buf.Slice(pos + 1, 2)) - PositionBase) / 4;
                        bool? posDecision = CheckPositionalOffset(firstOffset);
                        if (posDecision is not true)
                        {
                            return posDecision;
                        }
                    }
                }
            }
            else if (_flags.Length > 0)
            {
                for (int i = 0; i < _flags.Length; i++)
                {
                    if (_flags[i] != FlagDefault)
                    {
                        return false;
                    }
                }
            }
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

    /// <summary>
    /// Check the subject's earliest positional offset against the prefix boundary:
    /// offset 0 before any non-empty prefix is rejected (r-sort-3/like-prefix-accdb ID 189 "\u0001a" excluded from 'a*');
    /// interior positional offsets (firstOffset > 0) inside a multi-char or expansion prefix boundary are unrecorded (null).
    /// </summary>
    private bool? CheckPositionalOffset(int firstOffset)
    {
        if (firstOffset == 0)
        {
            return false;
        }
        if (_offsetCount > 1 && firstOffset < _offsetCount)
        {
            return null;
        }
        return true;
    }

    private static bool HasTrailingSubPlaceholder(ReadOnlySpan<byte> secondary)
    {
        for (int i = secondary.Length - 1; i >= 0 && secondary[i] <= SecondaryPlaceholder; i--)
        {
            if (secondary[i] < SecondaryPlaceholder)
            {
                return true;
            }
        }
        return false;
    }

    private static int SecondaryLength(ReadOnlySpan<byte> tail)
    {
        for (int i = 0; i < tail.Length; i++)
        {
            if (tail[i] == 0x00)
            {
                return i;
            }
            if (tail[i] == 0x01 && i + 1 < tail.Length && tail[i + 1] == 0x01)
            {
                return i;
            }
        }
        return -1;
    }

    private static byte ReadPackedFlag(ReadOnlySpan<byte> packed, int index)
    {
        int byteIndex = index / 3;
        if (byteIndex >= packed.Length)
        {
            return FlagDefault;
        }
        int shift = 2 * (2 - (index % 3));
        byte val = (byte)((packed[byteIndex] >> shift) & 3);
        return val == 0 ? FlagDefault : val;
    }
}
