using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Expressions;

/// <summary>
/// How a Text or Memo column's leading indexes govern SQL query <c>LIKE</c> semantics
/// (qualified.md R-SORT-3 LIKE-RANGE-01/05; evidence/r-q92-ready-gate/sql-like-on-unique-text-index-accdb-mdb).
/// </summary>
public enum IndexedTextLikeKind : byte
{
    /// <summary>No leading index, or only single-column non-unique descending non-IgnoreNulls index(es): unit-by-unit LIKE.</summary>
    None,

    /// <summary>At least one single-column non-unique ascending non-IgnoreNulls Text index, and no unique/compound/IgnoreNulls/Memo leading index: collation-range prefix LIKE.</summary>
    AscendingSingleNonUnique,

    /// <summary>
    /// At least one single-column ascending unique (non-PK plain unique, PK, or non-PK unique IgnoreNulls) Text index,
    /// with exactly one leading index on the column
    /// (evidence/r-q92-ready-gate/sql-like-on-unique-text-index-accdb-mdb,
    /// evidence/r-q107-ready-gate/expr-indexed-like-memo-and-unique-accdb-mdb).
    /// </summary>
    AscendingSingleUnique,

    /// <summary>
    /// Single leading ascending non-unique non-IgnoreNulls non-Required compound Text index (e.g. <c>(T, ID)</c>;
    /// evidence/r-q107-ready-gate/expr-indexed-like-memo-and-unique-accdb-mdb).
    /// </summary>
    AscendingCompoundNonUnique,

    /// <summary>
    /// Single-column ascending non-unique <c>IgnoreNulls</c> non-Required Text index
    /// (evidence/r-q107-ready-gate/expr-indexed-like-memo-and-unique-accdb-mdb).
    /// </summary>
    AscendingNonUniqueIgnoreNulls,

    /// <summary>
    /// Single-column ascending non-unique non-IgnoreNulls non-Required Memo index (possibly aliased by multiple logical indexes;
    /// evidence/r-q93-ready-gate/memo-index-and-order-by-memo-accdb-mdb,
    /// evidence/r-q107-ready-gate/expr-indexed-like-memo-and-unique-accdb-mdb): full-text unit-by-unit LIKE.
    /// </summary>
    AscendingSingleNonUniqueMemo,

    /// <summary>Unrecorded index shape (compound unique/descending/IgnoreNulls/Memo, descending unique/IgnoreNulls, non-PK DisallowNull/0x8B unique, multiple/mixed unique, or other indexed Memo shapes): refuse with <c>NotModelled.IndexedLike</c>.</summary>
    Unrecorded,
}

public partial class ExpressionSchema
{
    /// <summary>
    /// Classify how <paramref name="table"/>'s indexes leading with <paramref name="column"/> affect SQL <c>LIKE</c>
    /// (qualified.md R-SORT-3 LIKE-RANGE-01/05; evidence/r-q-fmt-sort/like-index-accdb, r-sort-3/like-prefix-accdb,
    /// r-sort-3b/lg-like-vs-range, r-sort-3b/lu-like-vs-range, r-cursor-1b/filter-expression-forms,
    /// evidence/r-q92-ready-gate/sql-like-on-unique-text-index-accdb-mdb).
    /// </summary>
    public static IndexedTextLikeKind ClassifyIndexedTextLike(TableDefinition table, ColumnDescriptor column)
    {
        if (column.TypeCode is not (NativeTypes.Text or NativeTypes.Memo))
        {
            return IndexedTextLikeKind.None;
        }
        IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
        bool hasAny = false;
        bool hasAscendingNonUnique = false;
        int ascendingUniqueCount = 0;
        int ascendingCompoundNonUniqueCount = 0;
        int ascendingNonUniqueIgnoreNullsCount = 0;
        bool hasDescendingNonUnique = false;
        foreach (PhysicalIndex pi in table.PhysicalIndexes)
        {
            if (pi.Columns.Count == 0 || pi.Columns[0].PhysicalNumber != column.PhysicalNumber)
            {
                continue;
            }
            hasAny = true;
            bool unique = pi.Unique(idxRules);
            bool ignoreNulls = pi.IgnoreNulls(idxRules);
            bool required = pi.Required(idxRules);
            if (pi.Columns.Count > 1)
            {
                // evidence/r-q107-ready-gate/expr-indexed-like-memo-and-unique-accdb-mdb (4d1cb69a5a.a1):
                // TC (`CREATE INDEX IX_TC ON TC (T, ID)`): ascending non-unique non-IgnoreNulls non-Required compound plain Text index.
                if (column.TypeCode == NativeTypes.Text
                    && column.CalculatedResultType is null
                    && pi.Columns[0].Ascending
                    && !unique
                    && !ignoreNulls
                    && !required)
                {
                    ascendingCompoundNonUniqueCount++;
                    continue;
                }
                return IndexedTextLikeKind.Unrecorded;
            }
            if (column.TypeCode == NativeTypes.Memo)
            {
                // evidence/r-q93-ready-gate/memo-index-and-order-by-memo-accdb-mdb (75e53236cb.a1 #75/#79/#83 ACCDB & #170/#174/#178 MDB)
                // and evidence/r-q107-ready-gate/expr-indexed-like-memo-and-unique-accdb-mdb (4d1cb69a5a.a1):
                // single-column ascending non-unique non-IgnoreNulls non-Required plain Memo index evaluates LIKE over full Memo text.
                if (column.CalculatedResultType is not null
                    || !pi.Columns[0].Ascending
                    || unique
                    || ignoreNulls
                    || required)
                {
                    return IndexedTextLikeKind.Unrecorded;
                }
                hasAscendingNonUnique = true;
                continue;
            }
            if (!pi.Columns[0].Ascending)
            {
                if (unique || ignoreNulls)
                {
                    return IndexedTextLikeKind.Unrecorded;
                }
                hasDescendingNonUnique = true;
                continue;
            }
            if (unique)
            {
                // Recorded in evidence/r-q92-ready-gate/sql-like-on-unique-text-index-accdb-mdb (38d083008c.a1 calls 38..57):
                // exactly three single-column ascending UNIQUE shapes:
                // 1. non-PK plain unique (Master: Unique=-1, Primary=0, IgnoreNulls=0, Required=false),
                // 2. primary key (MasterPk: Unique=-1, Primary=-1, IgnoreNulls=0, Required=true),
                // 3. non-PK unique WITH IGNORE NULL (MasterIgn: Unique=-1, Primary=0, IgnoreNulls=-1, Required=false).
                bool isPrimary = false;
                foreach (LogicalIndex li in table.LogicalIndexes)
                {
                    if (li.PhysicalNumber == pi.Number && li.IndexType == idxRules.PrimaryKeyType)
                    {
                        isPrimary = true;
                        break;
                    }
                }
                bool recordedUniqueShape = (!ignoreNulls && !required && !isPrimary)
                    || (!ignoreNulls && required && isPrimary)
                    || (ignoreNulls && !required && !isPrimary);
                if (!recordedUniqueShape)
                {
                    return IndexedTextLikeKind.Unrecorded;
                }
                ascendingUniqueCount++;
            }
            else if (ignoreNulls)
            {
                // evidence/r-q107-ready-gate/expr-indexed-like-memo-and-unique-accdb-mdb (4d1cb69a5a.a1):
                // TI (`CREATE INDEX IX_TI ON TI (T) WITH IGNORE NULL`): single-column ascending non-unique IgnoreNulls non-Required plain Text index.
                if (column.CalculatedResultType is not null || required)
                {
                    return IndexedTextLikeKind.Unrecorded;
                }
                ascendingNonUniqueIgnoreNullsCount++;
            }
            else
            {
                hasAscendingNonUnique = true;
            }
        }
        if (!hasAny)
        {
            return IndexedTextLikeKind.None;
        }
        if (ascendingUniqueCount > 0)
        {
            return (ascendingUniqueCount > 1 || hasAscendingNonUnique || hasDescendingNonUnique || ascendingCompoundNonUniqueCount > 0 || ascendingNonUniqueIgnoreNullsCount > 0)
                ? IndexedTextLikeKind.Unrecorded
                : IndexedTextLikeKind.AscendingSingleUnique;
        }
        if (ascendingCompoundNonUniqueCount > 0)
        {
            return (ascendingCompoundNonUniqueCount > 1 || hasAscendingNonUnique || hasDescendingNonUnique || ascendingNonUniqueIgnoreNullsCount > 0)
                ? IndexedTextLikeKind.Unrecorded
                : IndexedTextLikeKind.AscendingCompoundNonUnique;
        }
        if (ascendingNonUniqueIgnoreNullsCount > 0)
        {
            return (ascendingNonUniqueIgnoreNullsCount > 1 || hasAscendingNonUnique || hasDescendingNonUnique)
                ? IndexedTextLikeKind.Unrecorded
                : IndexedTextLikeKind.AscendingNonUniqueIgnoreNulls;
        }
        return hasAscendingNonUnique
            ? (column.TypeCode == NativeTypes.Memo ? IndexedTextLikeKind.AscendingSingleNonUniqueMemo : IndexedTextLikeKind.AscendingSingleNonUnique)
            : IndexedTextLikeKind.None;
    }
}

public sealed unsafe partial class ExpressionEvaluator
{
    /// <summary>
    /// Evaluate indexed Text <c>K LIKE '&lt;prefix&gt;*'</c> using the database's General-family collation prefix
    /// (qualified.md R-SORT-3 LIKE-RANGE-01/05).
    /// </summary>
    private bool EvalLikeCollationPrefix(in NativeVariant subject, int prefixIndex, out ScalarOutcome result)
    {
        result = default;
        if (_active.DatabaseOrder is not DatabaseCollation collation)
        {
            LastFailure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.IndexedLike", "indexed Text LIKE prefix without a recorded DatabaseCollation");
            return false;
        }
        _compiledCollationLikePrefixes ??= new CollationLikePrefix?[_collationLikePrefixes.Length];
        CollationLikePrefix? compiled = _compiledCollationLikePrefixes[prefixIndex];
        if (compiled is null || !compiled.Matches(collation))
        {
            compiled = CollationLikePrefix.TryCompile(collation, _collationLikePrefixes[prefixIndex]);
            if (compiled is null)
            {
                LastFailure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.IndexedLike", "indexed Text LIKE prefix with unrecorded sort family or prefix characters");
                return false;
            }
            _compiledCollationLikePrefixes[prefixIndex] = compiled;
        }
        if (subject.Vt == (ushort)VarType.Null)
        {
            result = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.Null });
            return true;
        }
        if (subject.Vt != (ushort)VarType.Bstr)
        {
            LastFailure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.IndexedLike", "indexed Text LIKE prefix over a non-Text runtime value");
            return false;
        }
        ReadOnlySpan<char> chars = Bstrs.Chars(subject.Pointer);
        int len = Math.Min(chars.Length, 255);
        _likeSubjectScratch ??= new char[255];
        chars[..len].CopyTo(_likeSubjectScratch);
        bool? matched = compiled.TryMatch(_likeSubjectScratch.AsMemory(0, len), out bool unrecordedSortOrder);
        if (matched is null)
        {
            LastFailure = unrecordedSortOrder
                ? ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.SortOrder", $"indexed Text LIKE against unrecorded character in {collation.Order}")
                : ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.IndexedLike", "indexed Text LIKE multi-char or expansion prefix against a subject with an interior positional character");
            return false;
        }
        result = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.Bool, Int64 = matched.Value ? -1 : 0 });
        return true;
    }
}

public sealed unsafe partial class ExpressionProgram
{
    private sealed partial class Builder
    {
        private Bound Like(SyntaxNode node, int at)
        {
            if ((!Query || calculatedColumn) && node.Alike)
            {
                throw Open("NotModelled.Alike", "ALIKE outside a SQL query is not recorded");
            }
            bool effectiveAnsi92 = ansi92Like || node.Alike;
            SyntaxNode pattern = node.Right!;
            if (Find && !node.Negated && pattern is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Text, Text: { } likeText } likeLit)
            {
                if (schema.IsSnapshotFind)
                {
                    // evidence/r-q119-dao-find-seek-recovery/find-indexed-text-accdb, find-indexed-text-mdb (TI(4), TU(4), SQL TI/TU(4)):
                    // DAO Snapshot positive LIKE '' on a Text subject returns NoMatch (-1).
                    if (likeText.Length == 0 && IsSnapshotTextSubject(node.Left!))
                    {
                        return FalseBooleanLiteral();
                    }
                }
                else if (node.Left is { Kind: SyntaxKind.Name } likeField
                    && Indexed(likeField) is { } likeCol
                    && IsIndexedText(likeCol)
                    && (likeText == "*"
                        || (likeLit.DoubledDelimiter
                            && IsCollationPrefixPattern(likeText, effectiveAnsi92, out string likePrefix)
                            && likePrefix.Length > 0
                            && likePrefix[^1] is not ('\'' or '"'))))
                {
                    // r-cursor-1b/find-like-patterns calls 276/285/294 (`S Like '*'`) and 411/420 (`S Like 'O''B*'`), and
                    // evidence/r-q119-dao-find-seek-recovery/find-indexed-text-accdb, find-indexed-text-mdb:
                    // on a dynaset whose Text column leads an index, positive LIKE '*' and prefix LIKE with a doubled
                    // delimiter followed by non-delimiter characters before '*' (`O''B*`, `O''Brien*`) return NoMatch (-1);
                    // patterns ending in the doubled delimiter before '*' (`O''*`, `a''*`, `a""*`), non-prefix patterns,
                    // NOT LIKE, and non-ASCII patterns evaluate identically to an unindexed scan.
                    return FalseBooleanLiteral();
                }
            }
            ColumnBinding? likeColumn = node.Left is { Kind: SyntaxKind.Name } name ? Indexed(name) : null;
            IndexedTextLikeKind queryIndexed = Query && likeColumn is { } queryCol
                ? schema.QueryIndexedLike(queryCol)
                : IndexedTextLikeKind.None;

            if (queryIndexed == IndexedTextLikeKind.Unrecorded)
            {
                // qualified.md R-SORT-3 LIKE-RANGE-01/05 Open: compound indexes, non-unique IgnoreNulls, descending unique/IgnoreNulls,
                // non-PK DisallowNull/0x8B unique indexes, multiple/mixed unique leading indexes, and indexed Memo.
                throw Open("NotModelled.IndexedLike", "LIKE on a Text/Memo field that leads an unrecorded index shape, in a query");
            }
            if (queryIndexed == IndexedTextLikeKind.AscendingSingleNonUniqueMemo)
            {
                // evidence/r-q93-ready-gate/memo-index-and-order-by-memo-accdb-mdb (75e53236cb.a1 calls 75, 79, 83 ACCDB & 170, 174, 178 MDB)
                // and evidence/r-q107-ready-gate/expr-indexed-like-memo-and-unique-accdb-mdb (4d1cb69a5a.a1 calls 178..226, 280..292,
                // 393..409, 435, 556..588, 622..630):
                // single-column ascending non-unique Memo index under GeneralLegacy (1033/0) or General (1033/1) evaluates
                // full-value LIKE via Op.LikeConstant/Op.LikeValue (never truncated at 255 chars).
                if (databaseOrder is not DatabaseCollation memoCollation
                    || memoCollation.Sort?.Family is not (TextSortFamily.GeneralLegacy or TextSortFamily.General))
                {
                    throw Open("NotModelled.IndexedLike", "LIKE on an indexed Memo field with unrecorded collation, in a query");
                }
                if (pattern is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Null })
                {
                    if (effectiveAnsi92)
                    {
                        throw Open("NotModelled.IndexedLike", "ANSI-92/ALIKE Null on an indexed Memo field is not recorded, in a query");
                    }
                }
                else if (pattern is { Kind: SyntaxKind.Name, Text: { } memoPatName }
                    && schema.Substitute(pattern) is null
                    && schema.Resolve(memoPatName, out _) is not null)
                {
                    if (node.Negated || effectiveAnsi92)
                    {
                        throw Open("NotModelled.IndexedLike", "NOT LIKE or ANSI-92/ALIKE with a column pattern on an indexed Memo field is not recorded, in a query");
                    }
                }
                else if (pattern is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Text, Text: { } literalText })
                {
                    if (!node.Negated && !effectiveAnsi92 && IsInteriorConsecutiveWildcardLiteral(literalText, ansi92Like: false))
                    {
                        // Recorded: M LIKE 'a**b' (4d1cb69a5a.a1 calls 202, 572).
                    }
                    else if (literalText.Contains(effectiveAnsi92 ? "%%" : "**", StringComparison.Ordinal))
                    {
                        throw Open("NotModelled.IndexedLike", $"LIKE with consecutive '{(effectiveAnsi92 ? '%' : '*')}' wildcards on an indexed Memo field is not recorded, in a query");
                    }
                    else if (IsCollationPrefixPattern(literalText, effectiveAnsi92, out string memoPrefix))
                    {
                        if (HasDisallowedMemoLikePrefixChar(memoCollation.Sort!, memoPrefix))
                        {
                            throw Open("NotModelled.IndexedLike", "LIKE prefix on an indexed Memo field with trailing space or collation-ignored/unprintable characters is not recorded, in a query");
                        }
                        if (node.Negated && (node.Alike || !System.Text.Ascii.IsValid(literalText)))
                        {
                            throw Open("NotModelled.IndexedLike", "NOT LIKE with ALIKE or non-ASCII prefix on an indexed Memo field is not recorded, in a query");
                        }
                        if (node.Alike && !System.Text.Ascii.IsValid(literalText))
                        {
                            throw Open("NotModelled.IndexedLike", "ALIKE with non-ASCII prefix on an indexed Memo field is not recorded, in a query");
                        }
                        if (memoPrefix.Length <= 255 && CollationLikePrefix.IsSupportedPrefix(memoCollation, memoPrefix))
                        {
                            // Gate 4 Finding 2: r-q107 TM has no collation-divergent pairs ('sseta2' vs 'ß*'), so <=255-char
                            // indexed Memo prefixes guard unit-by-unit vs collation-range agreement at runtime.
                            Bound memoSubject = Bind(node.Left!, at);
                            int patIdx = Patterns.Count;
                            Patterns.Add(LikePattern.Compile(literalText, effectiveAnsi92));
                            int colIdx = CollationLikePrefixes.Count;
                            CollationLikePrefixes.Add(memoPrefix);
                            Program.Add(new Instruction(Op.LikeMemoPrefixChecked, patIdx, colIdx));
                            if (node.Negated)
                            {
                                Program.Add(new Instruction(Op.Unary, 0, Descriptor(ScalarOperation.Not, node.Offset, 1, OperandContract.Expression, default)));
                            }
                            return new Bound(StaticType.Boolean, BooleanExpression, memoSubject.Depth);
                        }
                    }
                    else if (!node.Negated && !effectiveAnsi92 && System.Text.Ascii.IsValid(literalText) && IsLeadingStarSuffixLiteral(literalText))
                    {
                        // Recorded: M LIKE '*cd' / '*tail'.
                    }
                    else
                    {
                        throw Open("NotModelled.IndexedLike", "LIKE pattern outside recorded forms on an indexed Memo field, in a query");
                    }
                }
                else
                {
                    throw Open("NotModelled.IndexedLike", "LIKE with a non-literal expression pattern on an indexed Memo field is not recorded, in a query");
                }
            }
            else if (queryIndexed is IndexedTextLikeKind.AscendingSingleUnique
                or IndexedTextLikeKind.AscendingCompoundNonUnique
                or IndexedTextLikeKind.AscendingNonUniqueIgnoreNulls)
            {
                // evidence/r-q92-ready-gate/sql-like-on-unique-text-index-accdb-mdb (38d083008c.a1) and
                // evidence/r-q107-ready-gate/expr-indexed-like-memo-and-unique-accdb-mdb (4d1cb69a5a.a1 calls 42..174, 240..276,
                // 337..389, 423..431, 480..552, 602..618):
                // unique ascending (TU), compound ascending non-unique (TC), and single-column ascending non-unique IgnoreNulls (TI)
                // under GeneralLegacy (1033/0) and General (1033/1).
                if (databaseOrder is not DatabaseCollation textCollation
                    || textCollation.Sort?.Family is not (TextSortFamily.GeneralLegacy or TextSortFamily.General))
                {
                    throw Open("NotModelled.IndexedLike", "LIKE on an indexed Text field with unrecorded collation, in a query");
                }
                if (pattern is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Null })
                {
                    // evidence/r-q107-ready-gate/expr-indexed-like-memo-and-unique-accdb-mdb (4d1cb69a5a.a1):
                    // positive LIKE Null is recorded for DAO Jet (calls 62, 110, 154, 353, 500, 552) and ADO ANSI-92 (call 260);
                    // NOT LIKE Null is recorded for DAO Jet only (calls 66, 114, 158, 504); ALIKE Null stays refused.
                    if (node.Alike || (node.Negated && effectiveAnsi92))
                    {
                        throw Open("NotModelled.IndexedLike", "ALIKE Null or ANSI-92 NOT LIKE Null on an indexed Text field is not recorded, in a query");
                    }
                }
                else if (pattern is { Kind: SyntaxKind.Name, Text: { } textPatName }
                    && schema.Substitute(pattern) is null
                    && schema.Resolve(textPatName, out _) is not null)
                {
                    if (node.Negated || effectiveAnsi92)
                    {
                        throw Open("NotModelled.IndexedLike", "NOT LIKE or ANSI-92/ALIKE with a column pattern on an indexed Text field is not recorded, in a query");
                    }
                }
                else if (pattern is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Text, Text: { } literalText })
                {
                    if (!node.Negated && !node.Alike && IsInteriorConsecutiveWildcardLiteral(literalText, effectiveAnsi92))
                    {
                        // Recorded: T LIKE 'a**b' (DAO) and T LIKE 'a%%b' (ADO ANSI-92).
                    }
                    else if (literalText.Contains(effectiveAnsi92 ? "%%" : "**", StringComparison.Ordinal))
                    {
                        throw Open("NotModelled.IndexedLike", $"LIKE with consecutive '{(effectiveAnsi92 ? '%' : '*')}' wildcards on an indexed Text field, in a query");
                    }
                    else if (node.Negated)
                    {
                        if (node.Alike
                            || !System.Text.Ascii.IsValid(literalText)
                            || !IsLeadingWildcardSuffixLiteral(literalText, effectiveAnsi92))
                        {
                            throw Open("NotModelled.IndexedLike", "NOT LIKE pattern outside recorded ASCII suffix on an indexed Text field, in a query");
                        }
                    }
                    else if (IsCollationPrefixPattern(literalText, effectiveAnsi92, out string prefix))
                    {
                        if (!CollationLikePrefix.IsSupportedPrefix(textCollation, prefix))
                        {
                            throw Open("NotModelled.IndexedLike", "LIKE prefix on an indexed Text field with unrecorded collation or prefix characters, in a query");
                        }
                        Bound indexedSubject = Bind(node.Left!, at);
                        Program.Add(new Instruction(Op.LikeCollationPrefix, CollationLikePrefixes.Count, Descriptor(ScalarOperation.Like, node.Offset, 2, indexedSubject.Contract, OperandContract.Literal)));
                        CollationLikePrefixes.Add(prefix);
                        return new Bound(StaticType.Boolean, BooleanExpression, indexedSubject.Depth);
                    }
                    else if (!effectiveAnsi92
                        && System.Text.Ascii.IsValid(literalText)
                        && (IsLeadingStarSuffixLiteral(literalText)
                            || IsContainsStarLiteral(literalText)))
                    {
                        // Recorded: positive DAO Jet ASCII suffix ('*cd') and positive DAO Jet ASCII contains ('*bc*').
                    }
                    else
                    {
                        throw Open("NotModelled.IndexedLike", "LIKE pattern outside recorded '<prefix>*', '*<literal>', or '*<literal>*' on an indexed Text field, in a query");
                    }
                }
                else
                {
                    throw Open("NotModelled.IndexedLike", "LIKE with a non-literal expression pattern on an indexed Text field, in a query");
                }
            }
            else if (queryIndexed == IndexedTextLikeKind.AscendingSingleNonUnique)
            {
                if (pattern is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Null })
                {
                    // evidence/r-q100-ready-gate/expr-agg-types-and-indexed-like-accdb (c4f1f292cf.a1 calls 170, 202):
                    // LIKE Null and NOT LIKE Null on an ascending single-column non-unique Text index under GeneralLegacy
                    // Jet LIKE evaluate to Null (0 rows); ANSI-92/ALIKE and non-GeneralLegacy collations stay refused.
                    if (effectiveAnsi92
                        || databaseOrder is not DatabaseCollation { Sort.Family: TextSortFamily.GeneralLegacy })
                    {
                        throw Open("NotModelled.IndexedLike", "LIKE/NOT LIKE Null on a Text field that leads an ascending index with ANSI-92 or non-GeneralLegacy collation, in a query");
                    }
                }
                else
                {
                    if (pattern is not { Kind: SyntaxKind.Literal, Literal: LiteralKind.Text, Text: { } literalText })
                    {
                        throw Open("NotModelled.IndexedLike", "LIKE with a non-literal pattern on a Text field that leads an ascending index, in a query");
                    }
                    if (node.Negated)
                    {
                        // evidence/r-q100-ready-gate/expr-agg-types-and-indexed-like-accdb (c4f1f292cf.a1 calls 138, 174..198):
                        // NOT LIKE with pure-ASCII literal Jet patterns ('a*', '[a-c]*', '[!a-c]*', 'a?c', 'a#c', '*b*', '') on an ascending
                        // single-column non-unique Text index (or dual ASC+DESC non-unique) under GeneralLegacy returns the
                        // complement of matching non-Null rows.
                        // evidence/r-q109-ready-gate/sort-memo-indexing-and-collation-corners-accdb-mdb (88d96758fb.a1 call 204):
                        // General (1033/1) admits pure-ASCII Jet prefix NOT LIKE ('ab*'); non-prefix NOT LIKE under General (1033/1),
                        // ANSI-92/ALIKE, other collations, and non-ASCII patterns stay refused.
                        bool allowedGeneralPrefixNotLike = databaseOrder is DatabaseCollation { Sort.Family: TextSortFamily.General }
                            && !effectiveAnsi92
                            && System.Text.Ascii.IsValid(literalText)
                            && IsCollationPrefixPattern(literalText, false, out _);
                        if (!allowedGeneralPrefixNotLike
                            && (effectiveAnsi92
                                || databaseOrder is not DatabaseCollation { Sort.Family: TextSortFamily.GeneralLegacy }
                                || !System.Text.Ascii.IsValid(literalText)))
                        {
                            throw Open("NotModelled.IndexedLike", "NOT LIKE on a Text field that leads an ascending index with ANSI-92, unrecorded collation, or non-ASCII pattern, in a query");
                        }
                    }
                    if (literalText.Contains(effectiveAnsi92 ? "%%" : "**", StringComparison.Ordinal))
                    {
                        throw Open("NotModelled.IndexedLike", $"LIKE with consecutive '{(effectiveAnsi92 ? '%' : '*')}' wildcards on a Text field that leads an ascending index, in a query");
                    }
                    if (IsCollationPrefixPattern(literalText, effectiveAnsi92, out string prefix))
                    {
                        // evidence/r-q109-ready-gate/sort-memo-indexing-and-collation-corners-accdb-mdb (88d96758fb.a1 calls 191..205, 314..494):
                        // admits Jet LIKE prefix ('*') on General (1033/1) and recorded non-General locales via CollationLikePrefix;
                        // ANSI-92 '%' / ALIKE prefix on collations outside GeneralLegacy stays refused until probed.
                        if (databaseOrder is not DatabaseCollation collation
                            || (effectiveAnsi92 && collation.Sort is not { Family: TextSortFamily.GeneralLegacy })
                            || !CollationLikePrefix.IsSupportedPrefix(collation, prefix))
                        {
                            throw Open("NotModelled.IndexedLike", "LIKE prefix on an indexed Text field with unrecorded collation, ANSI-92 mode, or prefix characters, in a query");
                        }
                        Bound indexedSubject = Bind(node.Left!, at);
                        Program.Add(new Instruction(Op.LikeCollationPrefix, CollationLikePrefixes.Count, Descriptor(ScalarOperation.Like, node.Offset, 2, indexedSubject.Contract, OperandContract.Literal)));
                        CollationLikePrefixes.Add(prefix);
                        if (node.Negated)
                        {
                            Program.Add(new Instruction(Op.Unary, 0, Descriptor(ScalarOperation.Not, node.Offset, 1, OperandContract.Expression, default)));
                        }
                        return new Bound(StaticType.Boolean, BooleanExpression, indexedSubject.Depth);
                    }
                    // All other recorded constant literal patterns on an ascending single-column non-unique Text index
                    // ('*', '', no-wildcard literals, 'a?', '?a', 'a?c', 'a#c', '*e*', '*b*', 'a[a-b]*', 'a*b', '[a-c]*', '[!a-c]*')
                    // match unit-by-unit (evidence/r-q-fmt-sort/like-index-accdb, r-sort-3/like-prefix-accdb,
                    // r-sort-3b/lg-like-vs-range, lu-like-vs-range, r-q100-ready-gate/expr-agg-types-and-indexed-like-accdb).
                }
            }

            Bound subject = Bind(node.Left!, at);
            int depth = subject.Depth;
            if (pattern is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Text })
            {
                string patternText = pattern.Text!;
                if (Find && schema.IsSnapshotFind && !node.Negated && IsSnapshotTextSubject(node.Left!) && patternText.Length > 0 && patternText.AsSpan().IndexOfAny("*?#[") < 0)
                {
                    if (patternText.Length == 1)
                    {
                        throw Open("NotModelled.FindSnapshotSingleCharLike", "DAO Snapshot positive LIKE with a 1-character wildcard-free literal is not recorded");
                    }
                    // evidence/r-q119-dao-find-seek-recovery/find-indexed-text-accdb, find-indexed-text-mdb (TI(4), TU(4), SQL TI/TU(4)):
                    // DAO Snapshot positive LIKE with a wildcard-free literal (length >= 2) on a Text subject drops its final
                    // character and matches as '<prefix>*' (e.g. 'AlphX' -> 'Alph*' matches 'Alpha'/'alpha '; 'O''Brien' -> "O'Brie*").
                    patternText = string.Concat(patternText.AsSpan(0, patternText.Length - 1), "*");
                }
                Program.Add(new Instruction(Op.LikeConstant, Patterns.Count, Descriptor(ScalarOperation.Like, node.Offset, 2, subject.Contract, OperandContract.Literal), Flag: Find && node.Negated));
                Patterns.Add(LikePattern.Compile(patternText, effectiveAnsi92));
            }
            else
            {
                Bound p = Bind(pattern, at + 1);
                Program.Add(new Instruction(Op.LikeValue, effectiveAnsi92 ? 1 : 0, Descriptor(ScalarOperation.Like, node.Offset, 2, subject.Contract, p.Contract), Flag: false));
                depth = Math.Max(depth, p.Depth + 1);
            }
            if (node.Negated)
            {
                Program.Add(new Instruction(Op.Unary, 0, Descriptor(ScalarOperation.Not, node.Offset, 1, OperandContract.Expression, default)));
            }
            return new Bound(StaticType.Boolean, BooleanExpression, depth);
        }

        private static bool IsCollationPrefixPattern(string pattern, bool ansi92Like, out string prefix)
        {
            char wildcard = ansi92Like ? '%' : '*';
            string wilds = ansi92Like ? "%_[" : "*?#[";
            if (pattern.Length >= 2
                && pattern[^1] == wildcard
                && pattern.AsSpan(0, pattern.Length - 1).IndexOfAny(wilds) < 0)
            {
                prefix = pattern[..^1];
                return true;
            }
            prefix = "";
            return false;
        }

        private static bool IsLeadingStarSuffixLiteral(string pattern) =>
            IsLeadingWildcardSuffixLiteral(pattern, ansi92Like: false);

        private static bool IsLeadingWildcardSuffixLiteral(string pattern, bool ansi92Like)
        {
            char wildcard = ansi92Like ? '%' : '*';
            string wilds = ansi92Like ? "%_[" : "*?#[";
            return pattern.Length >= 2
                && pattern[0] == wildcard
                && pattern.AsSpan(1).IndexOfAny(wilds) < 0;
        }

        private static bool IsInteriorConsecutiveWildcardLiteral(string pattern, bool ansi92Like)
        {
            char wildcard = ansi92Like ? '%' : '*';
            string otherWilds = ansi92Like ? "_[" : "?#[";
            string pair = ansi92Like ? "%%" : "**";
            return pattern.Length >= 4
                && System.Text.Ascii.IsValid(pattern)
                && pattern[0] != wildcard
                && pattern[^1] != wildcard
                && pattern.Contains(pair, StringComparison.Ordinal)
                && pattern.AsSpan().IndexOfAny(otherWilds) < 0;
        }

        private static bool IsContainsStarLiteral(string pattern) =>
            pattern.Length >= 3
            && pattern[0] == '*'
            && pattern[^1] == '*'
            && pattern.AsSpan(1, pattern.Length - 2).IndexOfAny("*?#[") < 0;

        private static bool HasDisallowedMemoLikePrefixChar(SortDescriptor sort, string text)
        {
            if (text.Length == 0 || text[^1] == ' ')
            {
                return true;
            }
            foreach (char c in text)
            {
                if (sort.ClassOf(c) is TextRecordClass.Ignored or TextRecordClass.Unprintable
                    || c is '\u30FC' or '\uFF70')
                {
                    return true;
                }
            }
            return false;
        }
    }
}
