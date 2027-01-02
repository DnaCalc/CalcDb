using System.Globalization;

using CalcDb.Catalog;
using CalcDb.Expressions;
using CalcDb.Expressions.Host;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql;

public sealed partial class BoundSelect
{
    private sealed partial class Binder
    {
        /// <summary>
        /// DISTINCT's refusals (qualified.md "refusals of a SELECT's output", SQL-EQ): a Memo column is 3163, an OLE
        /// column is 3114 (r-sql-2-3/dr-long-values #17), Binary stays named, an ORDER BY key that is not a select item is 3093.
        /// </summary>
        private SqlFailure? Distinct()
        {
            if (bound.IsCrosstab)
            {
                // evidence/r-def-expr-sql/crosstab-syntax-errors (d13571b02d.a1 call 133):
                // TRANSFORM Count(*) SELECT DISTINCT G FROM Dm GROUP BY G PIVOT S succeeds when every GROUP BY key is
                // directly projected (groups are already pairwise distinct). Crosstab SELECT DISTINCT with an unprojected
                // GROUP BY key has no retained ACE record and is refused by name instead of silently emitting duplicates
                // (II-11, R-SQL-2, BUG-CRB-035).
                for (int k = 0; k < bound.Keys.Count; k++)
                {
                    if (!bound.ColumnList.Any(c => c.Program.BareSlot == k))
                    {
                        return Open("NotModelled.CrosstabDistinct", "TRANSFORM ... SELECT DISTINCT with unprojected GROUP BY keys is not recorded (only projected-key DISTINCT is recorded in r-def-expr-sql/crosstab-syntax-errors #133)");
                    }
                }
            }
            foreach (ResultColumn c in bound.ColumnList)
            {
                if (c.Root is not null && (IsThreeWayMixedIIf(c.Root) || IsIncompatibleBinaryGuidConditional(c.Root)))
                {
                    // evidence/r-q108-ready-gate (3-way nested IIf) & evidence/r-q126-order-agg-union (Binary/GUID + Numeric):
                    // fails ACE 3464 at bind/open.
                    return SqlFailure.Ace(SqlPhase.Bind, 3464, SqlMessages.DataTypeMismatch);
                }
                if (c.Program.BareField is { } g)
                {
                    if (g.Column.TypeCode == NativeTypes.Ole)
                    {
                        // r-sql-2-3/dr-long-values #17: SELECT DISTINCT AM.Bn FROM AM fails ACE 3114.
                        return SqlFailure.Ace(SqlPhase.Bind, 3114, $"Cannot include Memo, OLE, or Hyperlink Object when you select unique values ({c.Root?.Text ?? c.Name}).");
                    }
                    // evidence/r-q100-ready-gate/sql-mixed-order-subquery-and-distinct-memo-accdb (d1cd977115.a1 calls 145-162):
                    // SELECT DISTINCT over bare Binary (VARBINARY(32)) and GUID columns are admitted.
                }
                if (bound.Grouped)
                {
                    if (c.FieldType == 12 || (c.Program.BareSlot is int gs && gs < bound.KeyMemoPrefix.Count && bound.KeyMemoPrefix[gs]))
                    {
                        return Open("NotModelled.GroupedDistinct", "DISTINCT over a grouped Memo column or aggregate");
                    }
                    if (c.FieldType is 9 or 11 || c.SourceColumn?.Column.TypeCode is NativeTypes.Ole or NativeTypes.Binary)
                    {
                        return Open("NotModelled.DistinctLongBinary", "DISTINCT over a grouped OLE or Binary column");
                    }
                    if (c.FieldType == 15 || c.SourceColumn?.Column.TypeCode == NativeTypes.Guid)
                    {
                        return Open("NotModelled.DistinctGuid", "DISTINCT over a grouped GUID column");
                    }
                }
                else
                {
                    if (c.Program.BareField is null
                        && (c.FieldType == 12 || (c.SourceColumn?.Column is { } memoCol && EffectiveType(memoCol) == NativeTypes.Memo)))
                    {
                        if (IsRecordedDerivedMemoDistinctShape(c))
                        {
                            bound.SetRecordedDerivedMemoDistinct();
                            continue;
                        }
                        return Open("NotModelled.DistinctMemo", "SELECT DISTINCT over a Memo column or expression from a derived table, view, or subquery");
                    }
                    bool isRecordedDerivedDistinct = c.Origin == ColumnOrigin.DerivedColumn
                        && bound.SourceList.Count == 1
                        && bound.SourceList[0].Subquery is { } derivedDistSubq
                        && bound.SourceList[0].SavedQueryName is null
                        && !syntax.Items.Any(i => i.Star)
                        && c.Program.BareSlot is int distDerivedSlot
                        && distDerivedSlot >= DerivedSlot0
                        && distDerivedSlot < ComplexSlot0
                        && DecodeDerivedSlot(distDerivedSlot) is (0, int distInnerColIdx)
                        && distInnerColIdx < derivedDistSubq.Columns.Count
                        && derivedDistSubq.Columns[distInnerColIdx].Origin == ColumnOrigin.BaseColumn
                        && derivedDistSubq.Columns[distInnerColIdx].SourceColumn?.Column.CalculatedResultType is null;
                    bool isBareOrDerivedBinary = c.FieldType == 9
                        && (c.Origin == ColumnOrigin.BaseColumn || isRecordedDerivedDistinct);
                    if (!isBareOrDerivedBinary
                        && (c.FieldType is 9 or 11 || c.SourceColumn?.Column.TypeCode is NativeTypes.Ole or NativeTypes.Binary))
                    {
                        return Open("NotModelled.DistinctLongBinary", "DISTINCT over an OLE or Binary column or expression");
                    }
                    bool isBareOrDerivedGuid = c.FieldType == 15
                        && (c.Origin == ColumnOrigin.BaseColumn || isRecordedDerivedDistinct);
                    if (!isBareOrDerivedGuid
                        && (c.FieldType == 15 || c.SourceColumn?.Column.TypeCode == NativeTypes.Guid))
                    {
                        return Open("NotModelled.DistinctGuid", "DISTINCT over a GUID column or expression");
                    }
                }
            }
            bool IsUnaliasedColumn(ResultColumn col) =>
                col.Root is null || !syntax.Items.Any(i => i.Alias is not null && ReferenceEquals(i.Expression?.Syntax.Root, col.Root));
            for (int orderIndex = 0; orderIndex < syntax.OrderBy.Count; orderIndex++)
            {
                OrderItem o = syntax.OrderBy[orderIndex];
                if (TryOrderPosition(o, out int pos, out _) && pos >= 1 && pos <= bound.ColumnList.Count)
                {
                    // r-sql-13b/order-position-forms #115: SELECT DISTINCT g FROM GA ORDER BY 1 DESC.
                    continue;
                }
                if (syntax.Items.Any(i => i.Expression is { } e && SameExpression(e.Syntax.Root!, o.Expression.Syntax.Root!)))
                {
                    continue;
                }
                if (orderIndex < bound.Order.Count)
                {
                    ExpressionProgram ordProg = bound.Order[orderIndex].Program;
                    bool matchesProjected =
                        (ordProg.BareField is ColumnBinding ordField
                            && bound.ColumnList.Any(c => IsUnaliasedColumn(c)
                                && c.Program.BareField is ColumnBinding colField
                                && colField.Source == ordField.Source
                                && colField.Column.Ordinal == ordField.Column.Ordinal))
                        || (ordProg.BareSlot is int ordSlot
                            && ordSlot < ParameterSlot0
                            && bound.ColumnList.Any(c => IsUnaliasedColumn(c) && c.Program.BareSlot == ordSlot));
                    if (matchesProjected)
                    {
                        continue;
                    }
                }
                return SqlFailure.Ace(SqlPhase.Bind, 3093, $"ORDER BY clause ({o.Expression.Text(syntax.Source)}) conflicts with DISTINCT.");
            }
            return null;
        }

        /// <summary>
        /// An ORDER BY key that is a bare integer literal (signed or unsigned) is a 1-based column position
        /// (r-cursor-1b/sort-expression-forms #227, r-sql-13b/order-position-forms #5..#155): in-range 1..Count binds
        /// output column pos - 1; out-of-range (0, -1, &gt; Count) fails 3070; non-integer numbers (1.5) are constants.
        /// </summary>
        private bool TryOrderPosition(OrderItem o, out int position, out SqlFailure? failure)
        {
            position = 0;
            failure = null;
            SyntaxNode root = o.Expression.Syntax.Root!;
            int sign = 1;
            SyntaxNode numNode = root;
            if (root is { Kind: SyntaxKind.Unary, Operation: ScalarOperation.Negate, Left: { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number } neg })
            {
                sign = -1;
                numNode = neg;
            }
            if (numNode is not { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number } || numNode.Value.Vt != (ushort)VarType.I4)
            {
                return false;
            }
            long raw = sign * numNode.Value.Int64;
            if (raw >= 1 && raw <= bound.ColumnList.Count)
            {
                position = (int)raw;
                return true;
            }
            failure = SqlFailure.Ace(SqlPhase.Bind, 3070, $"The Microsoft Access database engine does not recognize '{o.Expression.Text(syntax.Source).Trim()}' as a valid field name or expression.");
            return true;
        }

        /// <summary>
        /// Reuses the already-bound output column program for positional <c>ORDER BY &lt;pos&gt;</c>
        /// (<c>evidence/r-sql-13b/order-position-forms</c> #5..#155) so explicit <c>SelectItem</c>s do not recompile
        /// embedded subqueries, break derived/complex Binary/GUID slots, or double-evaluate volatile expressions.
        /// Bare complex columns (<c>NativeTypes.Complex</c>) remain refused for <c>ORDER BY</c>.
        /// </summary>
        private SqlFailure? BindPlainPositionKey(ResultColumn target, OrderItem o, out ExpressionProgram? key, out SyntaxNode keyRoot)
        {
            key = null;
            if (target.ConditionalPlan is not null)
            {
                keyRoot = target.Root ?? o.Expression.Syntax.Root!;
                if (target.FieldType is 9 or 10 or 15)
                {
                    // evidence/r-q126-order-agg-union/mixed-order-group-distinct-{accdb,mdb} (m28, m29, m31):
                    // positional ORDER BY referencing a mixed Binary/GUID -> Text (Field.Type 10) IIf projection;
                    // evidence/r-q125-sql-clauses/groupby-having-orderby-{accdb,mdb} (o15_bin_iif_pos, o16_gid_iif_pos):
                    // positional ORDER BY referencing a Binary (Field.Type 9) or GUID (Field.Type 15) IIf projection.
                    key = target.Program;
                    return null;
                }
                return Open("NotModelled.OrderByNumber", "ORDER BY position referencing an unrecorded conditional IIf projection");
            }
            if (target.Program.BareField is { } bf)
            {
                if (bf.Column.TypeCode == NativeTypes.Complex)
                {
                    keyRoot = target.Root ?? new SyntaxNode { Kind = SyntaxKind.Name, Text = bf.Column.Name };
                    return Open("NotModelled.FieldType", $"field {bf.Column.Name} of native type {bf.Column.TypeCode} in an expression (W-04/private-codecs)");
                }
                key = target.Program;
                keyRoot = target.Root ?? new SyntaxNode { Kind = SyntaxKind.Name, Text = bf.Column.Name };
                return null;
            }
            if (target.Program.BareSlot is int derivedSlot && derivedSlot >= DerivedSlot0 && derivedSlot < ComplexSlot0)
            {
                key = target.Program;
                keyRoot = target.Root ?? new SyntaxNode { Kind = SyntaxKind.Name, Text = target.Name };
                return null;
            }
            if (target.Program.BareSlot is int complexSlot && complexSlot >= ComplexSlot0 && complexSlot < ParameterSlot0)
            {
                key = target.Program;
                keyRoot = target.Root ?? new SyntaxNode { Kind = SyntaxKind.Name, Text = target.Name };
                return null;
            }
            if (target.Root is not null)
            {
                key = target.Program;
                keyRoot = target.Root;
                return null;
            }
            keyRoot = o.Expression.Syntax.Root!;
            return Open("NotModelled.OrderByNumber", "ORDER BY position referencing an unbindable output column");
        }

        private static bool IsNonMemoOrderExpression(SyntaxNode root)
        {
            if (root is not { Kind: SyntaxKind.Call, Text: { } fn })
            {
                return false;
            }
            // r-sql-13b/memo-distinct-scope #35: ORDER BY Len(m) over a bare Memo column.
            if (fn.Equals("Len", StringComparison.OrdinalIgnoreCase)
                && root.Items.Count == 1
                && root.Items[0] is { Kind: SyntaxKind.Name })
            {
                return true;
            }
            // r-sql-13b/memo-order-scope #25: ORDER BY Left(m, 255) over a bare Memo column (255 parses as VT_I2).
            if (fn.Equals("Left", StringComparison.OrdinalIgnoreCase)
                && root.Items.Count == 2
                && root.Items[0] is { Kind: SyntaxKind.Name }
                && root.Items[1] is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number } lenLit
                && lenLit.Value.Vt is (ushort)VarType.I2 or (ushort)VarType.I4
                && (lenLit.Value.Vt == (ushort)VarType.I2 ? (short)lenLit.Value.Int64 : (int)lenLit.Value.Int64) is >= 0 and <= 255)
            {
                return true;
            }
            return false;
        }

        private static bool IsMemoConcatLiteralOrderExpression(SyntaxNode root) =>
            root is { Kind: SyntaxKind.Binary, Operation: ScalarOperation.Concatenate, Left: { Kind: SyntaxKind.Name }, Right: { Kind: SyntaxKind.Literal, Literal: LiteralKind.Text, Text: "" } };

        /// <summary>
        /// <c>IIf</c>/<c>Switch</c> ORDER BY key that coerces mixed runtime values to text for General-collation sorting:
        /// direct mixed Text+Number <c>IIf</c> (r-sql-13b/order-expression-forms #85), nested mixed-Text <c>IIf</c>
        /// (evidence/r-q100-ready-gate/sql-mixed-order-subquery-and-distinct-memo-accdb d1cd977115.a1 calls 67-79 mo2/mo2d),
        /// mixed-Text <c>Switch</c> (calls 80-88 mo3), and non-Text+Null <c>Switch</c> whose Field.Type is 9 (dbBinary) yet
        /// ORDER BY sorts as General-collation text (calls 89-106 mo4/mo4b).
        /// </summary>
        private bool IsMixedTextOrderConditional(SyntaxNode root)
        {
            if (IsMixedTextIIf(root))
            {
                return true;
            }
            if (root is not { Kind: SyntaxKind.Call, Text: { } fn })
            {
                return false;
            }
            if (fn.Equals("IIf", StringComparison.OrdinalIgnoreCase))
            {
                StaticTypeResult st = StaticTypeOf(root, null);
                return st.FieldType == 10 && !st.InnerMatchesDao;
            }
            if (fn.Equals("Switch", StringComparison.OrdinalIgnoreCase))
            {
                StaticTypeResult st = StaticTypeOf(root, null);
                return st.FieldType is 10 or 9 && !st.InnerMatchesDao;
            }
            return false;
        }

        /// <summary>
        /// Whether <paramref name="root"/> is a nested <c>IIf</c> whose flattened non-Null value arms span all three
        /// recorded incompatible families (Long, Text, and Date), which fails ACE 3464 in ORDER BY, GROUP BY, and DISTINCT
        /// (<c>evidence/r-q108-ready-gate/sql-aggregates-mixed-order-and-subquery-types-accdb-mdb</c>
        /// <c>3ea204a5af.a1</c> calls 1259, 1268, 1340, 1349 ACCDB &amp; 2348, 2357, 2429, 2438 MDB).
        /// </summary>
        private bool IsThreeWayMixedIIf(SyntaxNode root)
        {
            if (root is not { Kind: SyntaxKind.Call, Text: { } fn, Items.Count: 3 }
                || !fn.Equals("IIf", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            bool hasLong = false;
            bool hasText = false;
            bool hasDate = false;
            bool hasOther = false;
            CollectIIfArmKinds(root, ref hasLong, ref hasText, ref hasDate, ref hasOther);
            return hasLong && hasText && hasDate && !hasOther;
        }

        private void CollectIIfArmKinds(SyntaxNode node, ref bool hasLong, ref bool hasText, ref bool hasDate, ref bool hasOther)
        {
            if (node is { Kind: SyntaxKind.Call, Text: { } fn, Items.Count: 3 }
                && fn.Equals("IIf", StringComparison.OrdinalIgnoreCase))
            {
                CollectIIfArmKinds(node.Items[1], ref hasLong, ref hasText, ref hasDate, ref hasOther);
                CollectIIfArmKinds(node.Items[2], ref hasLong, ref hasText, ref hasDate, ref hasOther);
                return;
            }
            if (node is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Null })
            {
                return;
            }
            OperandKind kind = OperandOf(node, null).Kind;
            switch (kind)
            {
                case OperandKind.Long or OperandKind.LongLiteral:
                    hasLong = true;
                    break;
                case OperandKind.Text:
                    hasText = true;
                    break;
                case OperandKind.Date:
                    hasDate = true;
                    break;
                default:
                    hasOther = true;
                    break;
            }
        }

        private static bool IsMixedTextIIf(SyntaxNode root)
        {
            if (root is not { Kind: SyntaxKind.Call, Text: { } fn, Items.Count: 3 }
                || !fn.Equals("IIf", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            bool aText = root.Items[1] is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Text };
            bool bText = root.Items[2] is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Text };
            bool aNum = root.Items[1] is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number };
            bool bNum = root.Items[2] is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number };
            return (aText && bNum) || (bText && aNum);
        }

        private SqlFailure? BindGroupKeys(
            List<SyntaxNode> keys,
            List<(VarType, StaticType)> keyTypes,
            List<ColumnBinding?> keyFieldTypes,
            List<StaticTypeResult> keyStaticTypes)
        {
            foreach (Fragment k in syntax.GroupBy)
            {
                if (Walk(k.Syntax.Root!).Any(n => AggregateOf(n) is not null))
                {
                    // r-sql-13b/group-aggregate-placement call 105: SELECT g, Sum(v) AS s FROM GA GROUP BY g, Sum(v) -> 3098.
                    return SqlFailure.Ace(SqlPhase.Bind, 3098, $"Cannot have aggregate function in GROUP BY clause ({CompactExpressionQuote(k.Text(syntax.Source).Trim())}).");
                }
                if (IsIncompatibleBinaryGuidConditional(k.Syntax.Root!))
                {
                    return SqlFailure.Ace(SqlPhase.Bind, 3464, SqlMessages.DataTypeMismatch);
                }
                ExpressionProgram? key = null;
                IIfProjectionPlan? keyConditional = null;
                SqlFailure? kf;
                if (TryBindRecordedIIfProjection(k.Syntax.Root!, k, out key, out keyConditional, out kf, allowGroupBy: true))
                {
                    if (kf is not null)
                    {
                        keyConditional?.Dispose();
                        _ = key?.ReleaseHostFunctions();
                        return kf;
                    }
                }
                else
                {
                    bool allowBareBinaryKey = Field(k.Syntax.Root!) is { TypeCode: NativeTypes.Binary }
                        || IsBareDerivedFieldType(k.Syntax.Root!, 9);
                    bool allowBareGuidKey = Field(k.Syntax.Root!) is { TypeCode: NativeTypes.Guid }
                        || IsBareDerivedFieldType(k.Syntax.Root!, 15);
                    bool prevDerivedBinGuid = _scope.AllowDerivedDistinctBinaryGuid;
                    _scope.TreatAliasesAsParameters = true;
                    _scope.AllowDerivedDistinctBinaryGuid = prevDerivedBinGuid || allowBareBinaryKey || allowBareGuidKey;
                    try
                    {
                        kf = Program(k, _scope, out key, allowBareBinary: allowBareBinaryKey, allowBareGuid: allowBareGuidKey);
                    }
                    finally
                    {
                        _scope.TreatAliasesAsParameters = false;
                        _scope.AllowDerivedDistinctBinaryGuid = prevDerivedBinGuid;
                    }
                    if (kf is not null)
                    {
                        return kf;
                    }
                }
                if (keyConditional is null && key!.BareField is { } field)
                {
                    if (EffectiveType(field.Column) == NativeTypes.Ole)
                    {
                        _ = key.ReleaseHostFunctions();
                        return Open("NotModelled.GroupByLongValue", "GROUP BY an OLE field");
                    }
                    // evidence/r-q100-ready-gate/sql-mixed-order-subquery-and-distinct-memo-accdb (d1cd977115.a1 calls 172-175):
                    // GROUP BY bare Binary (VARBINARY(32)) compares stored bytes unsigned lexicographically.
                    bound.Keys.Add(key);
                    bound.KeyMemoPrefix.Add(EffectiveType(field.Column) == NativeTypes.Memo);
                    bound.KeyCoerceToText.Add(false);
                    bound.KeyConditionalPlans.Add(null);
                    bound.KeyReferenced.Add(false);
                    keys.Add(k.Syntax.Root!);
                    keyTypes.Add((Declared(field.Column), EffectiveType(field.Column) == NativeTypes.Boolean ? StaticType.Boolean : StaticType.Value));
                    keyFieldTypes.Add(field);
                    keyStaticTypes.Add(default);
                }
                else if (keyConditional is not null || !key!.UsesSubqueries)
                {
                    if (IsThreeWayMixedIIf(k.Syntax.Root!))
                    {
                        // evidence/r-q108-ready-gate/sql-aggregates-mixed-order-and-subquery-types-accdb-mdb (3ea204a5af.a1
                        // calls 1340 ACCDB & 2429 MDB): GROUP BY over 3-way nested IIf (Long + Text + Date) fails 3464.
                        keyConditional?.Dispose();
                        _ = key!.ReleaseHostFunctions();
                        return SqlFailure.Ace(SqlPhase.Bind, 3464, SqlMessages.DataTypeMismatch);
                    }
                    // r-q53-conv-abspos-subq-loc/groupby-expr-decagg-dao-*, subq-grp-decagg-ado-*,
                    // r-sql-13b/group-expression-forms, r-q126-order-agg-union/mixed-order-group-distinct-{accdb,mdb} (m04, m17, m24, m33),
                    // r-q125-sql-clauses/groupby-having-orderby-{accdb,mdb} (g01..g04, g07..g11):
                    // admit non-subquery GROUP BY expressions; projected static-type check runs only if the key is projected in SELECT.
                    StaticTypeResult st = StaticTypeOf(k.Syntax.Root!, null);
                    bool isNullKey = k.Syntax.Root is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Null };
                    if (isNullKey)
                    {
                        // evidence/r-q125-sql-clauses/groupby-having-orderby-{accdb,mdb} (g11_null_key):
                        // SELECT Null AS N, Count(*) FROM G GROUP BY Null projects Field.Type = 0, Size = 0, VT_NULL.
                        st = new StaticTypeResult(OperandKind.Unknown, 0, true);
                    }
                    // evidence/r-q108-ready-gate & evidence/r-q126-order-agg-union/mixed-order-group-distinct-{accdb,mdb} (m04, m33):
                    // GROUP BY mixed Text conditional coerces group keys to Text (FieldType 10).
                    bool isMixedTextGroupKey = IsMixedTextOrderConditional(k.Syntax.Root!) && st.FieldType == 10;
                    bool knownProjected = (isNullKey
                            || st.FieldType is int ft and (1 or 2 or 3 or 4 or 5 or 6 or 7 or 8 or 9 or 10 or 15 or 16 or 20))
                        && (keyConditional is not null || !key!.UsesSlots);
                    bool derivedMemoPrefix = false;
                    if (!knownProjected
                        && keyConditional is null
                        && key!.BareSlot is int derivedSlot
                        && derivedSlot >= DerivedSlot0
                        && derivedSlot < ComplexSlot0
                        && DecodeDerivedSlot(derivedSlot) is (int kSrc, int kCol)
                        && kSrc < bound.SourceList.Count
                        && bound.SourceList[kSrc].Subquery is { } derivedSubq)
                    {
                        ResultColumn inner = derivedSubq.Columns[kCol];
                        // r-q2-expr-sql/fold-many-FG, r-sql-13b/memo-distinct-scope,
                        // r-q125-sql-clauses/groupby-having-orderby-{accdb,mdb} (g07_der_bool, g08_der_guid, g09_der_bin):
                        // grouping by a derived column of any recorded scalar type (YesNo, Byte, Int, Long, Currency, Single,
                        // Double, Date, Binary, Text, GUID, BigInt, Decimal) or plain base-column Memo.
                        if (inner.TypeRule == ColumnTypeRule.Bound
                            && inner.FieldType is int dft and (1 or 2 or 3 or 4 or 5 or 6 or 7 or 8 or 9 or 10 or 15 or 16 or 20))
                        {
                            OperandKind dKind = dft switch
                            {
                                1 => OperandKind.YesNo,
                                2 => OperandKind.Byte,
                                3 => OperandKind.Integer,
                                4 => OperandKind.Long,
                                5 => OperandKind.Currency,
                                6 => OperandKind.Single,
                                7 => OperandKind.Double,
                                8 => OperandKind.Date,
                                9 => OperandKind.Binary,
                                10 => OperandKind.Text,
                                15 => OperandKind.Guid,
                                16 => OperandKind.BigInt,
                                20 => OperandKind.StoredDecimal,
                                _ => OperandKind.Unknown,
                            };
                            st = new StaticTypeResult(dKind, dft, true, DecimalPrecision: inner.DecimalPrecision, DecimalScale: inner.DecimalScale);
                            knownProjected = true;
                        }
                        // evidence/r-q100-ready-gate/sql-mixed-order-subquery-and-distinct-memo-accdb (d1cd977115.a1 calls 201-204):
                        // grouping by and projecting a plain stored Memo base column from a derived subquery truncates at 255 chars (Type 12, Size 0).
                        else if (inner.TypeRule == ColumnTypeRule.Bound
                            && inner.FieldType == 12
                            && inner.Origin == ColumnOrigin.BaseColumn
                            && inner.SourceColumn?.Column.CalculatedResultType is null)
                        {
                            st = new StaticTypeResult(OperandKind.Memo, 12, true);
                            knownProjected = true;
                            derivedMemoPrefix = true;
                        }
                    }
                    bound.Keys.Add(key!);
                    bound.KeyMemoPrefix.Add(derivedMemoPrefix);
                    bound.KeyCoerceToText.Add(isMixedTextGroupKey);
                    bound.KeyConditionalPlans.Add(keyConditional);
                    bound.KeyReferenced.Add(false);
                    keys.Add(k.Syntax.Root!);
                    VarType keyVt = !knownProjected ? VarType.Empty
                        : isNullKey ? VarType.Null
                        : DeclaredVarTypeOfFieldType(st.FieldType);
                    keyTypes.Add((keyVt, st.FieldType == 1 ? StaticType.Boolean : StaticType.Value));
                    keyFieldTypes.Add(null);
                    keyStaticTypes.Add(knownProjected ? st : default);
                }
                else
                {
                    _ = key!.ReleaseHostFunctions();
                    // evidence/r-q125-sql-clauses/groupby-having-orderby-{accdb,mdb} (g06_subq_key):
                    // GROUP BY (SELECT ...) fails ACE 3075 ("Syntax error in query expression ...").
                    string rawKey = k.Text(syntax.Source).Trim();
                    string excerpt = rawKey.EndsWith(')') ? rawKey[..^1] : rawKey;
                    return SqlFailure.Ace(SqlPhase.Bind, 3075, $"Syntax error in query expression '{excerpt}'.");
                }
            }
            return null;
        }

        private SqlFailure? BindGroupedColumnMetadata(
            ref ResultColumn column,
            string? explicitAlias,
            SyntaxNode root,
            ExpressionProgram program,
            List<SyntaxNode> keys,
            List<ColumnBinding?> keyFieldTypes,
            List<StaticTypeResult> keyStaticTypes,
            GroupScope output)
        {
            column.TypeRule = ColumnTypeRule.NotModelled;
            column.TypeOpen = "NotModelled.ExpressionFieldType";
            if (program.BareSlot is int slot)
            {
                if (slot < keys.Count)
                {
                    if (keyFieldTypes[slot] is { } field)
                    {
                        SourceSlot source = bound.SourceList[field.Source];
                        column.Origin = ColumnOrigin.GroupKey;
                        column.SourceColumn = new ColumnSource(field.Source, source.TableName, source.Table, field.Column);
                        column.TypeRule = ColumnFacts.DaoType(field.Column) is null ? ColumnTypeRule.NotModelled : ColumnTypeRule.Bound;
                        column.FieldType = ColumnFacts.DaoType(field.Column);
                        column.TypeOpen = column.FieldType is null ? "NotModelled.FieldType" : null;
                        column.Size = ColumnFacts.Size(field.Column);
                        // r-def-cursor-dao/prov-aggregate-groupby, query-field-metadata-aggregates: a bare GROUP BY key column
                        // carries its base table's SourceTable and SourceField. In r-sql-1/eq-numeric-domains, a select-list
                        // alias differing only in case from the table name (`AS n` with `FROM N`) changed ACE's SourceTable
                        // spelling to "n"; leave SourceTable null on that case collision rather than mismatch.
                        bool aliasCaseCollision = syntax.Items.Any(i => i.Alias is { } a
                            && string.Equals(a, source.TableName, StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(a, source.TableName, StringComparison.Ordinal));
                        column.SourceTable = aliasCaseCollision ? null : source.TableName;
                        column.SourceField = field.Column.Name;
                        column.HasExplicitAlias = explicitAlias is not null;
                        if (explicitAlias is null)
                        {
                            column = Renamed(column, field.Column.Name);
                        }
                    }
                    else if (bound.Keys[slot].BareSlot is int keyDerivedSlot
                        && keyDerivedSlot >= DerivedSlot0
                        && keyDerivedSlot < ComplexSlot0
                        && DecodeDerivedSlot(keyDerivedSlot) is (int mSrc, int mCol)
                        && mSrc < bound.SourceList.Count
                        && bound.SourceList[mSrc].Subquery is { } keySubq)
                    {
                        // r-sql-13b/pivot-clause-forms #155, r-sql-13b/memo-distinct-scope #15,
                        // r-fix-expr-sql/eq-decimal-bigint-groups #76..#130,
                        // evidence/r-q100-ready-gate/sql-mixed-order-subquery-and-distinct-memo-accdb (d1cd977115.a1 calls 201-204),
                        // evidence/r-q125-sql-clauses/groupby-having-orderby-{accdb,mdb} (g07_der_bool, g08_der_guid, g09_der_bin):
                        // a GROUP BY key drawn directly from a derived table inherits its derived column's type and size
                        // for recorded scalar types and base-column Memo (OLE stays refused).
                        ResultColumn innerCol = keySubq.Columns[mCol];
                        bool isRecordedDerivedGroupKey = innerCol.TypeRule == ColumnTypeRule.Bound
                            && (innerCol.FieldType is (1 or 2 or 3 or 4 or 5 or 6 or 7 or 8 or 9 or 10 or 15 or 16 or 20)
                                || (innerCol.FieldType == 12
                                    && innerCol.Origin == ColumnOrigin.BaseColumn
                                    && innerCol.SourceColumn?.Column.CalculatedResultType is null));
                        if (!isRecordedDerivedGroupKey)
                        {
                            return Open("NotModelled.GroupByExpression", $"a projected derived-table GROUP BY key of type {innerCol.FieldType?.ToString() ?? "unrecorded"}");
                        }
                        column.Origin = ColumnOrigin.GroupKey;
                        column.IsGroupExpressionKey = false;
                        column.TypeRule = innerCol.TypeRule;
                        column.FieldType = innerCol.FieldType;
                        column.TypeOpen = innerCol.TypeOpen;
                        column.Size = innerCol.Size;
                        column.DecimalPrecision = innerCol.DecimalPrecision;
                        column.DecimalScale = innerCol.DecimalScale;
                        column.SourceTable = "";
                        column.SourceField = "";
                        if (explicitAlias is null)
                        {
                            column = Renamed(column, innerCol.Name);
                        }
                    }
                    else if (bound.Keys[slot].BareSlot is int keyComplexSlot
                        && keyComplexSlot >= ComplexSlot0
                        && keyComplexSlot < ParameterSlot0
                        && keyComplexSlot - ComplexSlot0 < bound.ComplexExpansionList.Count)
                    {
                        // evidence/r-q102-ready-gate/querydef-mvf-join-delimited-and-params-accdb (3ecc609562.a1 calls 99-102):
                        // GROUP BY T1.Tags.Value projects the MVF flat Value column's scalar type and size.
                        ComplexValueExpansion exp = bound.ComplexExpansionList[keyComplexSlot - ComplexSlot0];
                        int? ft = ColumnFacts.DaoType(exp.ValueColumn);
                        if (ft is null)
                        {
                            return Open("NotModelled.GroupByExpression", "a projected MVF GROUP BY key whose value column type is not recorded");
                        }
                        column.Origin = ColumnOrigin.GroupKey;
                        column.IsGroupExpressionKey = false;
                        column.TypeRule = ColumnTypeRule.Bound;
                        column.FieldType = ft;
                        column.TypeOpen = null;
                        column.Size = ColumnFacts.Size(exp.ValueColumn);
                        column.SourceTable = "";
                        column.SourceField = "";
                        if (explicitAlias is null)
                        {
                            column = Renamed(column, exp.ComplexColumn.Name + "." + exp.ValueColumn.Name);
                        }
                    }
                    else
                    {
                        // r-q53-conv-abspos-subq-loc/groupby-expr-decagg-dao-*, subq-grp-decagg-ado-*,
                        // r-sql-13b/group-expression-forms, r-q125-sql-clauses/groupby-having-orderby-{accdb,mdb} (g01..g04, g10, g11):
                        // projected GROUP BY expression key.
                        StaticTypeResult st = keyStaticTypes[slot];
                        if (st.FieldType is not int ft)
                        {
                            return Open("NotModelled.GroupByExpression", "a projected GROUP BY expression key whose static type is not identified");
                        }
                        column.Origin = ColumnOrigin.Expression;
                        column.IsGroupExpressionKey = true;
                        column.TypeRule = ColumnTypeRule.Bound;
                        column.FieldType = ft;
                        column.TypeOpen = null;
                        column.Size = ft switch
                        {
                            0 => 0,
                            1 or 2 => 1,
                            3 => 2,
                            4 or 6 => 4,
                            5 or 7 or 8 or 16 => 8,
                            9 or 10 => 0,
                            15 or 20 => 16,
                            _ => null,
                        };
                        column.DecimalPrecision = st.DecimalPrecision;
                        column.DecimalScale = st.DecimalScale;
                        column.SourceTable = "";
                        column.SourceField = "";
                    }
                }
                else if (slot < OuterSlot0)
                {
                    AggregateSpec agg = bound.Aggregates[slot - keys.Count];
                    int aggType = agg.FieldType;
                    column.Origin = ColumnOrigin.Aggregate;
                    column.Aggregate = ToResultAggregateKind(agg.Kind);
                    column.AggregateColumn = agg.SourceColumn;
                    if (agg.SourceColumn is { TypeCode: NativeTypes.Numeric, CalculatedResultType: null, NumericPrecision: 38, NumericScale: 0 })
                    {
                        // r-dec-read/{accdb,mdb}-daofield-ado-put #181 only reads f.Value (VT_NULL on 0 rows);
                        // Field.Type, Field.Size, Precision, and NumericScale for Precision-38 Scale-0 Decimal aggregates are not recorded.
                        column.TypeRule = ColumnTypeRule.NotModelled;
                        column.FieldType = null;
                        column.Size = null;
                        column.TypeOpen = "NotModelled.AggregateFieldType";
                        column.SourceTable = "";
                        column.SourceField = "";
                    }
                    else
                    {
                        column.TypeRule = ColumnTypeRule.Bound;
                        column.FieldType = aggType;
                        // r-fix-expr-sql/fold-decimal-avg-var-forms (04deca2ebd.a1 calls 304[0].2, 394[0].2, 484[0].2):
                        // Avg(x) over DECIMAL(28, 20) publishes Field.Type = 7 (Double) with Field.Size = 16.
                        column.Size = agg.DecimalSumToDouble && agg.Kind == AggregateKind.Avg ? 16 : AggregateSize(aggType);
                        column.TypeOpen = null;
                        column.SourceTable = "";
                        column.SourceField = "";
                        if (aggType == 20 && agg.SourceColumn is { TypeCode: NativeTypes.Numeric, CalculatedResultType: null, NumericPrecision: <= 28 } decCol)
                        {
                            // ADO Field.Precision/NumericScale metadata (r-q53-conv-abspos-subq-loc/subq-grp-decagg-ado-*,
                            // r-fix-wire-ado/fields-meta-decimal-expressions): SUM(DECIMAL(p,s)) -> (28, s);
                            // AVG(DECIMAL(18,4)) -> (28, 10) (note: DAO Field.Properties("Scale") reports 4 in
                            // groupby-expr-decagg-dao-* call 122[2], and CalcDb.Com.Dao keeps query Decimal Scale NotModelled);
                            // MIN/MAX/FIRST/LAST -> (p, s).
                            (byte? dp, byte? ds) = agg.Kind switch
                            {
                                AggregateKind.Sum => ((byte?)28, (byte?)decCol.NumericScale),
                                AggregateKind.Avg when decCol.NumericPrecision == 18 && decCol.NumericScale == 4 => ((byte?)28, (byte?)10),
                                AggregateKind.Min or AggregateKind.Max or AggregateKind.First or AggregateKind.Last => ((byte?)decCol.NumericPrecision, (byte?)decCol.NumericScale),
                                _ => ((byte?)null, (byte?)null),
                            };
                            column.DecimalPrecision = dp;
                            column.DecimalScale = ds;
                        }
                    }
                }
                else if (slot < DerivedSlot0 && outerChain is not null)
                {
                    OuterBinding ob = outerChain.Binding(slot);
                    column.Origin = ColumnOrigin.Expression;
                    if (ob.Expression.BareField is { } outerField)
                    {
                        int? ft = ColumnFacts.DaoType(outerField.Column);
                        column.TypeRule = ft is null ? ColumnTypeRule.NotModelled : ColumnTypeRule.Bound;
                        column.FieldType = ft;
                        column.TypeOpen = ft is null ? "NotModelled.FieldType" : null;
                        column.Size = ColumnFacts.Size(outerField.Column);
                    }
                    else
                    {
                        column.TypeRule = ColumnTypeRule.NotModelled;
                        column.TypeOpen = "NotModelled.OuterColumnFieldType";
                    }
                    column.SourceTable = "";
                    column.SourceField = "";
                }
                else if (slot >= ParameterSlot0 && slot - ParameterSlot0 < bound.ParameterList.Count)
                {
                    Parameter(column, bound.ParameterList[slot - ParameterSlot0]);
                }
                else
                {
                    column.Origin = ColumnOrigin.Expression;
                    column.TypeRule = ColumnTypeRule.NotModelled;
                    column.TypeOpen = "NotModelled.GroupedSlotMetadata";
                    column.SourceTable = "";
                    column.SourceField = "";
                }
            }
            else if (program.BareSubquery is int subId && bound.Subqueries[subId].Kind == SubqueryKind.Scalar)
            {
                ResultColumn innerCol = bound.Subqueries[subId].Plan.Columns[0];
                column.Origin = ColumnOrigin.Expression;
                column.IsScalarSubquery = true;
                column.TypeRule = innerCol.TypeRule == ColumnTypeRule.Bound ? ColumnTypeRule.Bound : ColumnTypeRule.NotModelled;
                column.FieldType = innerCol.TypeRule == ColumnTypeRule.Bound ? innerCol.FieldType : null;
                column.TypeOpen = innerCol.TypeRule == ColumnTypeRule.Bound ? null : (innerCol.TypeOpen ?? "NotModelled.ScalarSubqueryFieldType");
                column.Size = innerCol.Size;
                column.DecimalPrecision = innerCol.DecimalPrecision;
                column.DecimalScale = innerCol.DecimalScale;
                column.SourceTable = "";
                column.SourceField = "";
            }
            else
            {
                Computed(column, root, output);
            }
            return null;
        }

        private SqlFailure? BindOrderClause(List<SyntaxNode> keys, GroupScope output)
        {
            foreach (OrderItem o in syntax.OrderBy)
            {
                if (TryOrderPosition(o, out _, out SqlFailure? pf) && pf is not null)
                {
                    return pf;
                }
            }
            foreach (OrderItem o in syntax.OrderBy)
            {
                Fragment orderExpr;
                if (TryOrderPosition(o, out int pos, out SqlFailure? pf))
                {
                    if (pf is not null)
                    {
                        return pf;
                    }
                    orderExpr = syntax.Items[pos - 1].Expression!;
                }
                else
                {
                    orderExpr = o.Expression;
                }
                SyntaxNode orderRoot = orderExpr.Syntax.Root!;
                bool isBinaryOrder = output.IsBareBinarySlot(orderRoot);
                bool isGuidOrder = output.IsBareGuidSlot(orderRoot);
                output.Item = orderExpr.Text(syntax.Source);
                _scope.TreatAliasesAsParameters = true;
                bool[] savedKeyRefs = [.. bound.KeyReferenced];
                SqlFailure? of = Program(orderExpr, output, out ExpressionProgram? key, allowBareBinary: isBinaryOrder, allowBareGuid: isGuidOrder);
                _scope.TreatAliasesAsParameters = false;
                if (of is not null)
                {
                    return of;
                }
                bool bareGroupKey = key!.BareSlot is int s && s < keys.Count;
                if (bareGroupKey)
                {
                    // Bare GROUP BY keys in ORDER BY (controls-accdb #152/#160, v128-corpus-accdb #188/#196) sort by
                    // collation key without projecting/observing a representative spelling; non-bare expressions over a
                    // group key (e.g. ORDER BY AscW(K)) still read the slot's representative text and stay marked.
                    for (int ri = 0; ri < savedKeyRefs.Length; ri++)
                    {
                        bound.KeyReferenced[ri] = savedKeyRefs[ri];
                    }
                }
                bool memoPrefix = bareGroupKey && bound.KeyMemoPrefix[key!.BareSlot!.Value];
                if (!memoPrefix && Walk(orderRoot).Any(n => (output.KeyColumn(n) is { } kc && EffectiveType(kc) == NativeTypes.Memo) || output.Aggregate(n)?.FieldType == 12))
                {
                    _ = key.ReleaseHostFunctions();
                    return Open("NotModelled.LongValueOrder", "ORDER BY over a Memo expression or aggregate in a grouped SELECT");
                }
                bound.Order.Add(new OrderKey(key!, o.Descending, memoPrefix, IsMixedTextOrderConditional(orderRoot), isGuidOrder));
            }
            return null;
        }

        private SqlFailure? BindGrouped()
        {
            bound.SetGrouped();
            if (syntax.Items.Any(i => i.Star))
            {
                if (syntax.GroupBy.Count > 0 && syntax.Items.Any(i => i.Star && i.StarSource is null))
                {
                    // r-def-expr-sql/sql-nonstandard-clauses-select call 224: SELECT * FROM Dm GROUP BY ... -> 3121.
                    return SqlFailure.Ace(SqlPhase.Bind, 3121, "Cannot group on fields selected with '*'.");
                }
                return Open("NotModelled.GroupedStar", "* in a grouped SELECT (ACE's answer not recorded)");
            }
            var keys = new List<SyntaxNode>();
            var keyTypes = new List<(VarType, StaticType)>();
            var keyFieldTypes = new List<ColumnBinding?>();
            var keyStaticTypes = new List<StaticTypeResult>();
            if (BindGroupKeys(keys, keyTypes, keyFieldTypes, keyStaticTypes) is { } keyFailure)
            {
                return keyFailure;
            }
            foreach (Fragment f in Expressions())
            {
                foreach (SyntaxNode n in Walk(f.Syntax.Root!))
                {
                    if (AggregateOf(n) is not { } kind)
                    {
                        continue;
                    }
                    if (Aggregate(kind, n, f) is { } af)
                    {
                        return af;
                    }
                }
            }
            var output = new GroupScope(keys, bound.KeyReferenced, bound.Aggregates, keyTypes, keyFieldTypes, keyStaticTypes, _scope, BindEmbeddedSubquery);
            foreach (SelectItem item in syntax.Items)
            {
                // r-def-expr-sql/sql-nonstandard-clauses-select call 196: SELECT G AS k, Count(*) FROM Dm GROUP BY k quotes 'k';
                // r-sql-13b/group-expression-forms call 15: SELECT v Mod 2 AS r, Count(*) FROM GA GROUP BY r quotes 'v Mod 2'.
                output.Item = item.Alias is { } itemAlias && item.Expression!.Syntax.Root is { Kind: SyntaxKind.Name }
                    ? itemAlias
                    : item.Expression!.Text(syntax.Source);
                if (Program(item.Expression, output, out ExpressionProgram? program, allowBareBinary: true, allowBareGuid: true) is { } f)
                {
                    return f;
                }
                ResultColumn column = Column(item, program!);
                if (BindGroupedColumnMetadata(ref column, item.Alias, item.Expression!.Syntax.Root!, program!, keys, keyFieldTypes, keyStaticTypes, output) is { } mf)
                {
                    return mf;
                }
                bound.ColumnList.Add(column);
            }
            output.Item = null;
            if (syntax.Having is { } having)
            {
                if (keys.Count == 0)
                {
                    // r-sql-13b/group-aggregate-placement call 45 (SELECT Count(*) FROM GA HAVING v > 3),
                    // r-q125-sql-clauses/groupby-having-orderby-{accdb,mdb} (h01..h03, h05_whr_havfld, h06_mix_fld_agg):
                    // without GROUP BY, aggregate-free source-field conjuncts in HAVING apply as pre-aggregation row filters
                    // (stored in bound.HavingPreFilter without re-binding syntax.Where), while aggregate/parameter/constant
                    // conjuncts filter the aggregated row.
                    var havConjuncts = new List<SyntaxNode>();
                    Conjuncts(having.Syntax.Root!, havConjuncts);
                    var preAggNodes = new List<SyntaxNode>();
                    var postAggNodes = new List<SyntaxNode>();
                    foreach (SyntaxNode c in havConjuncts)
                    {
                        bool cHasAgg = Walk(c).Any(n => AggregateOf(n) is not null);
                        bool cHasField = HasUngroupedSourceField(c);
                        if (cHasAgg && cHasField)
                        {
                            return Open("NotModelled.HavingField", "HAVING without GROUP BY mixing a source field and an aggregate in one conjunct (ACE's answer not recorded)");
                        }
                        if (!cHasAgg && cHasField)
                        {
                            preAggNodes.Add(c);
                        }
                        else
                        {
                            postAggNodes.Add(c);
                        }
                    }
                    if (preAggNodes.Count > 0)
                    {
                        SyntaxNode preRoot = Conjoin(preAggNodes);
                        _scope.InWhere = true;
                        SqlFailure? hwf = Program(preRoot, having, _scope, out ExpressionProgram? hw);
                        _scope.InWhere = false;
                        if (hwf is not null)
                        {
                            return hwf;
                        }
                        bound.SetHavingPreFilter(hw!, preRoot);
                    }
                    if (postAggNodes.Count > 0)
                    {
                        SyntaxNode postRoot = Conjoin(postAggNodes);
                        output.Item = having.Text(syntax.Source);
                        _scope.TreatAliasesAsParameters = true;
                        SqlFailure? hf = Program(postRoot, having, output, out ExpressionProgram? h);
                        _scope.TreatAliasesAsParameters = false;
                        if (hf is not null)
                        {
                            return hf;
                        }
                        bound.SetHaving(h!);
                    }
                }
                else
                {
                    output.Item = having.Text(syntax.Source);
                    _scope.TreatAliasesAsParameters = true;
                    SqlFailure? hf = Program(having, output, out ExpressionProgram? h);
                    _scope.TreatAliasesAsParameters = false;
                    if (hf is not null)
                    {
                        return hf;
                    }
                    bound.SetHaving(h!);
                }
            }
            return BindOrderClause(keys, output);
        }

        private bool HasUngroupedSourceField(SyntaxNode node)
        {
            if (AggregateOf(node) is not null)
            {
                return false;
            }
            if (!node.IsParameterMarker
                && node.Kind == SyntaxKind.Name
                && node.Text is { } name
                && _scope.Slot(name) is not null
                && !_scope.IsDeclaredParameter(name))
            {
                return true;
            }
            if (node.Left is not null && HasUngroupedSourceField(node.Left))
            {
                return true;
            }
            if (node.Right is not null && HasUngroupedSourceField(node.Right))
            {
                return true;
            }
            foreach (SyntaxNode item in node.Items)
            {
                if (HasUngroupedSourceField(item))
                {
                    return true;
                }
            }
            return false;
        }

        private bool IsBareDerivedFieldType(SyntaxNode node, int daoFieldType)
        {
            if (node.Kind != SyntaxKind.Name || node.Text is not { } name)
            {
                return false;
            }
            if (_scope.Slot(name) is int src && src >= 0 && src < bound.SourceList.Count
                && bound.SourceList[src].Subquery is { } sub)
            {
                string colName = UnbracketIdent(ExtractUnqualifiedIdentPart(name));
                int colIdx = bound.SourceList[src].SubqueryColumn(colName);
                return colIdx >= 0 && sub.Columns[colIdx].FieldType == daoFieldType;
            }
            return false;
        }

        private static string ExtractUnqualifiedIdentPart(string name)
        {
            bool inBracket = false;
            int lastDot = -1;
            for (int i = 0; i < name.Length; i++)
            {
                char ch = name[i];
                if (inBracket)
                {
                    if (ch == ']')
                    {
                        inBracket = false;
                    }
                    continue;
                }
                if (ch == '[')
                {
                    inBracket = true;
                }
                else if (ch == '.')
                {
                    lastDot = i;
                }
            }
            return lastDot >= 0 ? name[(lastDot + 1)..] : name;
        }

        private SqlFailure? BindCrosstab()
        {
            if (syntax.Top is not null)
            {
                // evidence/r-def-expr-sql/crosstab-syntax-errors (d13571b02d.a1 calls 126, 138):
                // TOP inside TRANSFORM fails ACE 3318; parser rejects it and BindCrosstab guards direct AST binding too.
                return SqlFailure.Ace(SqlPhase.Bind, 3318, SqlParser.TopNotAllowedInTransform);
            }
            if (syntax.Having is not null)
            {
                // evidence/r-def-expr-sql/crosstab-syntax-errors (d13571b02d.a1 call 140) and
                // evidence/r-sql-13b/pivot-clause-forms (2c2071ebfb.a1 call 105):
                // HAVING inside TRANSFORM fails ACE 3143; parser rejects it and BindCrosstab guards direct AST binding too.
                return SqlFailure.Ace(SqlPhase.Bind, 3143, SqlParser.TransformSyntaxError);
            }
            CrosstabClause xtab = syntax.Crosstab!;
            bound.SetGrouped();
            if (syntax.Items.Any(i => i.Star))
            {
                return Open("NotModelled.GroupedStar", "* in a TRANSFORM crosstab query (ACE's answer not recorded)");
            }
            var keys = new List<SyntaxNode>();
            var keyTypes = new List<(VarType, StaticType)>();
            var keyFieldTypes = new List<ColumnBinding?>();
            var keyStaticTypes = new List<StaticTypeResult>();
            if (BindGroupKeys(keys, keyTypes, keyFieldTypes, keyStaticTypes) is { } keyFailure)
            {
                return keyFailure;
            }
            foreach (Fragment f in Expressions())
            {
                foreach (SyntaxNode n in Walk(f.Syntax.Root!))
                {
                    if (AggregateOf(n) is not { } kind)
                    {
                        continue;
                    }
                    if (Aggregate(kind, n, f) is { } af)
                    {
                        return af;
                    }
                }
            }
            int rowAggCount = bound.Aggregates.Count;
            var output = new GroupScope(keys, bound.KeyReferenced, bound.Aggregates, keyTypes, keyFieldTypes, keyStaticTypes, _scope, BindEmbeddedSubquery);
            foreach (SelectItem item in syntax.Items)
            {
                output.Item = item.Alias is { } itemAlias && item.Expression!.Syntax.Root is { Kind: SyntaxKind.Name }
                    ? itemAlias
                    : item.Expression!.Text(syntax.Source);
                if (Program(item.Expression, output, out ExpressionProgram? program) is { } f)
                {
                    return f;
                }
                ResultColumn column = Column(item, program!);
                if (BindGroupedColumnMetadata(ref column, item.Alias, item.Expression!.Syntax.Root!, program!, keys, keyFieldTypes, keyStaticTypes, output) is { } mf)
                {
                    return mf;
                }
                bound.ColumnList.Add(column);
            }
            int rowHeadingCount = bound.ColumnList.Count;
            output.Item = null;
            if (BindOrderClause(keys, output) is { } orderFailure)
            {
                return orderFailure;
            }
            foreach (SyntaxNode n in Walk(xtab.Transform.Syntax.Root!))
            {
                if (AggregateOf(n) is not { } kind)
                {
                    continue;
                }
                if (Aggregate(kind, n, xtab.Transform) is { } af)
                {
                    return af;
                }
            }
            string transformName = xtab.TransformAlias ?? xtab.Transform.Text(syntax.Source).Trim();
            output.Item = transformName;
            if (Program(xtab.Transform, output, out ExpressionProgram? transformProgram) is { } tf)
            {
                return tf;
            }
            output.Item = null;
            var transformTemplate = new ResultColumn(transformName, transformProgram!, xtab.Transform.Syntax.Root);
            if (BindGroupedColumnMetadata(ref transformTemplate, xtab.TransformAlias ?? transformName, xtab.Transform.Syntax.Root!, transformProgram!, keys, keyFieldTypes, keyStaticTypes, output) is { } tmf)
            {
                _ = transformProgram!.ReleaseHostFunctions();
                return tmf;
            }
            transformTemplate.SourceTable = "";
            transformTemplate.SourceField = "";
            transformTemplate.IsCrosstabPivot = true;

            _scope.TreatAliasesAsParameters = true;
            SqlFailure? pf = Program(xtab.Pivot, _scope, out ExpressionProgram? pivotProgram);
            _scope.TreatAliasesAsParameters = false;
            if (pf is not null)
            {
                _ = transformProgram!.ReleaseHostFunctions();
                return pf;
            }
            if (pivotProgram!.UsesSubqueries)
            {
                _ = transformProgram!.ReleaseHostFunctions();
                _ = pivotProgram.ReleaseHostFunctions();
                return Open("NotModelled.PivotSubquery", "subquery inside crosstab PIVOT expression");
            }
            int? pivotDaoType = pivotProgram.BareField is { } pField
                ? ColumnFacts.DaoType(pField.Column)
                : pivotProgram.BareSlot is int pds && pds >= DerivedSlot0 && pds < ComplexSlot0
                    && DecodeDerivedSlot(pds) is (int pSrc, int pCol)
                    && pSrc < bound.SourceList.Count
                    && bound.SourceList[pSrc].Subquery is { } pSub
                    && pCol < pSub.Columns.Count
                    ? (pSub.Columns[pCol].FieldType
                        ?? (pSub.Columns[pCol].Union.DaoType > 0 ? (int?)pSub.Columns[pCol].Union.DaoType : null)
                        ?? (pSub.Columns[pCol].SourceColumn?.Column is { } pSrcCol ? ColumnFacts.DaoType(pSrcCol) : null))
                    : StaticTypeOf(xtab.Pivot.Syntax.Root!, null).FieldType;

            // r-sql-13b/pivot-parameter-positions #142/#144/#155, r-q129-expr-funcs/param-markers-contexts-{accdb,mdb} (sq_xtab_at, sq_xtab_q):
            // crosstab queries do not infer undeclared named/@/: parameters (ACE 3070), while positional '?' stays a parameter (ACE 3061 when unbound).
            foreach (QueryParameter p in bound.ParameterList)
            {
                if (!p.Declared && p.Name != "?")
                {
                    _ = transformProgram!.ReleaseHostFunctions();
                    _ = pivotProgram.ReleaseHostFunctions();
                    return SqlFailure.Ace(SqlPhase.Bind, 3070, $"The Microsoft Access database engine does not recognize '{p.Name}' as a valid field name or expression.");
                }
            }

            List<BoundPivotInEntry>? pivotIn = null;
            if (xtab.PivotIn is { } rawIn)
            {
                pivotIn = new List<BoundPivotInEntry>(rawIn.Count);
                var seenHeadings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (PivotInItem item in rawIn)
                {
                    BoundPivotInEntry entry = CrosstabHeading.ParseInEntry(item, pivotDaoType);
                    if (!seenHeadings.TryAdd(entry.Heading, entry.Heading))
                    {
                        _ = transformProgram!.ReleaseHostFunctions();
                        _ = pivotProgram.ReleaseHostFunctions();
                        return SqlFailure.Ace(SqlPhase.Bind, 3104, $"Cannot specify fixed column heading '{seenHeadings[entry.Heading]}' in a crosstab query more than once.");
                    }
                    pivotIn.Add(entry);
                }
                int totalCols = rowHeadingCount + pivotIn.Count;
                if (totalCols > 255)
                {
                    _ = transformProgram!.ReleaseHostFunctions();
                    _ = pivotProgram.ReleaseHostFunctions();
                    return SqlFailure.Ace(SqlPhase.Bind, 3205, $"Too many crosstab column headers ({totalCols}).");
                }
            }
            bound.SetCrosstab(new BoundCrosstab(transformProgram!, transformTemplate, pivotProgram, pivotDaoType, pivotIn, rowHeadingCount, rowAggCount));
            return null;
        }

        private static ResultAggregateKind ToResultAggregateKind(AggregateKind kind) => kind switch
        {
            AggregateKind.CountRows => ResultAggregateKind.CountRows,
            AggregateKind.Count => ResultAggregateKind.Count,
            AggregateKind.Sum => ResultAggregateKind.Sum,
            AggregateKind.Avg => ResultAggregateKind.Avg,
            AggregateKind.Min => ResultAggregateKind.Min,
            AggregateKind.Max => ResultAggregateKind.Max,
            AggregateKind.First => ResultAggregateKind.First,
            AggregateKind.Last => ResultAggregateKind.Last,
            AggregateKind.Var => ResultAggregateKind.Var,
            AggregateKind.VarP => ResultAggregateKind.VarP,
            AggregateKind.StDev => ResultAggregateKind.StDev,
            AggregateKind.StDevP => ResultAggregateKind.StDevP,
            _ => ResultAggregateKind.None,
        };

        /// <summary>
        /// An aggregate occurrence (qualified.md R-SQL-1 SQL-AGG): Count(*) counts rows and Count(x) the non-Null values,
        /// VT_I4 (4); Sum and Avg of Boolean, Byte, Integer, Long, Single, Date and Double are Double (7) and Sum of Currency
        /// is Currency (5); Sum, Avg, Min, Max, First and Last of explicit-precision Decimal (p &lt;= 28) are Decimal (20);
        /// Min and Max keep the argument's type, Byte as Long and Boolean as Integer (3); First and Last
        /// keep it, Boolean as Integer (3) and Memo as Memo (12) (r-sql-13b/agg-yesno-memo-guid,
        /// r-def-cursor-dao/query-field-metadata-aggregates, r-q53-conv-abspos-subq-loc/groupby-expr-decagg-dao-*).
        /// Other argument types and expressions stay named.
        /// </summary>
        private SqlFailure? Aggregate(AggregateKind kind, SyntaxNode node, Fragment fragment)
        {
            if (kind == AggregateKind.CountRows)
            {
                bound.Aggregates.Add(new AggregateSpec(kind, node, null, VarType.I4, 4));
                return null;
            }
            if (node.Items.Count != 1)
            {
                return Open("NotModelled.AggregateArity", $"{node.Text} with {node.Items.Count} arguments");
            }
            if (Walk(node.Items[0]).Any(n => AggregateOf(n) is not null))
            {
                // r-sql-13b/agg-expression-composition calls 115, 125: Sum(Sum(v)) and Max(Count(*)) fail 3095.
                return SqlFailure.Ace(SqlPhase.Bind, 3095, $"Cannot have aggregate function in expression ({CallText(node, fragment)}).");
            }
            if (IsIncompatibleBinaryGuidConditional(node.Items[0]))
            {
                return SqlFailure.Ace(SqlPhase.Bind, 3464, SqlMessages.DataTypeMismatch);
            }
            // evidence/r-q104-ready-gate/dao-recordcount-fetchfailure-and-fieldtype-edges-accdb-mdb (db321fee93.a1 calls 413-462, 591-592):
            // COUNT(col) admits Binary/VarBinary and LongBinary/Ole columns on ACCDB and Jet 4 MDB;
            // Sum/Avg/Min/Max on Ole still fail 3115 and on Binary still fail 3464 below.
            ExpressionProgram? argument;
            IIfProjectionPlan? aggConditional = null;
            if (kind is AggregateKind.Count or AggregateKind.Min or AggregateKind.Max or AggregateKind.First or AggregateKind.Last
                && TryBindRecordedIIfProjection(node.Items[0], fragment, out argument, out aggConditional, out SqlFailure? aggCondFail, allowGroupBy: true))
            {
                if (aggCondFail is not null)
                {
                    return aggCondFail;
                }
            }
            else
            {
                bool allowBareBinaryArg = Field(node.Items[0]) is { TypeCode: NativeTypes.Binary }
                    || (kind == AggregateKind.Count && Field(node.Items[0]) is { TypeCode: NativeTypes.Ole });
                if (Program(node.Items[0], fragment, _scope, out argument, allowBareBinary: allowBareBinaryArg, allowBareGuid: node.Items[0].Kind == SyntaxKind.Name) is { } f)
                {
                    return f;
                }
            }
            if (kind == AggregateKind.Count)
            {
                bound.Aggregates.Add(new AggregateSpec(kind, node, argument, VarType.I4, 4, argument!.BareField?.Column, conditionalPlan: aggConditional));
                return null;
            }
            if (argument!.BareField is not { } field)
            {
                if (ExpressionAggregateRule(kind, node.Items[0], argument, out SqlFailure? exprAggFail) is not { } er)
                {
                    _ = argument.ReleaseHostFunctions();
                    aggConditional?.Dispose();
                    return exprAggFail ?? Open("NotModelled.AggregateArgumentType", $"{node.Text} of an expression: no recorded rule for its kind and static type");
                }
                bound.Aggregates.Add(new AggregateSpec(kind, node, argument, er.Result, er.Type, floatingInput: er.Floating, decimalSumToDouble: er.DecimalSumToDouble, conditionalPlan: aggConditional));
                return null;
            }
            byte t = field.Column.CalculatedResultType ?? field.Column.TypeCode;
            if ((t is NativeTypes.Memo or NativeTypes.Ole && kind is AggregateKind.Sum or AggregateKind.Avg or AggregateKind.Min or AggregateKind.Max)
                || (t == NativeTypes.Memo && kind is AggregateKind.StDev or AggregateKind.StDevP or AggregateKind.Var or AggregateKind.VarP))
            {
                _ = argument.ReleaseHostFunctions();
                // qualified.md SQL-AGG: Min/Max/Sum(Memo) fail 3115 (r-sql-13b/agg-yesno-memo-guid);
                // evidence/r-q100-ready-gate/expr-agg-types-and-indexed-like-accdb (c4f1f292cf.a1 calls 108-113) and
                // evidence/r-q108-ready-gate/sql-aggregates-mixed-order-and-subquery-types-accdb-mdb (3ea204a5af.a1):
                // Sum/Avg/Min/Max/StDev/StDevP/Var/VarP(Memo) fail 3115.
                return SqlFailure.Ace(SqlPhase.Bind, 3115, $"Cannot have Memo, OLE, or Hyperlink Object fields in aggregate argument ({node.Items[0].Text}).");
            }
            if (t == NativeTypes.ExtendedDateTime && kind is AggregateKind.Sum or AggregateKind.Avg or AggregateKind.StDev or AggregateKind.StDevP or AggregateKind.Var or AggregateKind.VarP)
            {
                _ = argument.ReleaseHostFunctions();
                // evidence/r-q49-dt2-draftprops/dt2-select-aggregates-dao-ado-accdb and
                // evidence/r-q108-ready-gate/sql-aggregates-mixed-order-and-subquery-types-accdb-mdb (3ea204a5af.a1):
                // SUM/AVG/STDEV/STDEVP/VAR/VARP(DT2) fail 3464.
                return SqlFailure.Ace(SqlPhase.Bind, 3464, SqlMessages.DataTypeMismatch);
            }
            if (t == NativeTypes.Binary && kind is AggregateKind.Sum or AggregateKind.Avg or AggregateKind.StDev or AggregateKind.StDevP or AggregateKind.Var or AggregateKind.VarP)
            {
                _ = argument.ReleaseHostFunctions();
                // evidence/r-q100-ready-gate/expr-agg-types-and-indexed-like-accdb (c4f1f292cf.a1 calls 130-133) and
                // evidence/r-q108-ready-gate/sql-aggregates-mixed-order-and-subquery-types-accdb-mdb (3ea204a5af.a1):
                // Sum/Avg/StDev/StDevP/Var/VarP(Binary) fail 3464.
                return SqlFailure.Ace(SqlPhase.Bind, 3464, SqlMessages.DataTypeMismatch);
            }
            if (t == NativeTypes.Guid && kind is AggregateKind.Sum or AggregateKind.Avg or AggregateKind.StDev or AggregateKind.StDevP or AggregateKind.Var or AggregateKind.VarP)
            {
                _ = argument.ReleaseHostFunctions();
                // r-sql-13b/agg-yesno-memo-guid #85, evidence/r-q100-ready-gate/expr-agg-types-and-indexed-like-accdb (c4f1f292cf.a1 calls 120-123), and
                // evidence/r-q108-ready-gate/sql-aggregates-mixed-order-and-subquery-types-accdb-mdb (3ea204a5af.a1):
                // Sum/Avg/StDev/StDevP/Var/VarP(GUID) fail ACE 3600 ("Aggregation expressions cannot use GUIDs.").
                return SqlFailure.Ace(SqlPhase.Bind, 3600, "Aggregation expressions cannot use GUIDs.");
            }
            if (t == NativeTypes.Numeric && field.Column.CalculatedResultType is null && field.Column.NumericPrecision <= 28
                && kind is AggregateKind.Var or AggregateKind.VarP or AggregateKind.StDev or AggregateKind.StDevP
                && field.Column.NumericScale is not (<= 4 or 20))
            {
                _ = argument.ReleaseHostFunctions();
                // r-par-1/fold-decimal-avg-var-forms (FD scale 4), r-fix-expr-sql/fold-decimal-avg-var-forms (FD0 scale 0, FD20 scale 20):
                // Decimal variance sum-rounding threshold between scale 4 and scale 20 is unrecorded.
                return Open("NotModelled.DecimalVarianceScale", $"{node.Text} over DECIMAL({field.Column.NumericPrecision},{field.Column.NumericScale}): only scales 0..4 and 20 are recorded");
            }
            (VarType result, int type)? rule = kind switch
            {
                AggregateKind.Sum or AggregateKind.Avg when t is NativeTypes.Boolean or NativeTypes.Byte or NativeTypes.Integer or NativeTypes.Long or NativeTypes.BigInt or NativeTypes.Single or NativeTypes.DateTime or NativeTypes.Double => (VarType.R8, 7),
                AggregateKind.Sum or AggregateKind.Avg when t == NativeTypes.Text && field.Column.CalculatedResultType is null => (VarType.R8, 7),
                // qualified.md R-SQL-1 SQL-AGG, SQL-AGG-NUMERIC, R-PAR-1 PAR-FOLD:
                // Var, VarP, StDev and StDevP return Double (Field.Type 7, Size 8) across Byte, Integer, Long, Single,
                // Currency, Double, DateTime, Yes/No, Text (parsed as Double, 3464 on non-numeric), and Decimal (p <= 28, scale <= 4 or 20)
                // (r-sql-13b/agg-stat-argument-types, r-fix-expr-sql/agg-stat-argument-types-renamed,
                // r-par-1/fold-currency-var-stdev, r-par-1/fold-single-groups, r-par-1/fold-decimal-avg-var-forms,
                // r-fix-expr-sql/fold-decimal-avg-var-forms, r-q-expr-sql/agg-var-recurrence, r-sql-1/agg-single).
                AggregateKind.Var or AggregateKind.VarP or AggregateKind.StDev or AggregateKind.StDevP
                    when t is NativeTypes.Boolean or NativeTypes.Byte or NativeTypes.Integer or NativeTypes.Long
                        or NativeTypes.Single or NativeTypes.Currency or NativeTypes.Double or NativeTypes.DateTime or NativeTypes.Text => (VarType.R8, 7),
                // evidence/r-q100-ready-gate/expr-agg-types-and-indexed-like-accdb (c4f1f292cf.a1 calls 86-88) and
                // evidence/r-q108-ready-gate/sql-aggregates-mixed-order-and-subquery-types-accdb-mdb (3ea204a5af.a1):
                // StDev/StDevP/Var/VarP(BigInt) return Double (Field.Type 7, Size 8).
                AggregateKind.Var or AggregateKind.VarP or AggregateKind.StDev or AggregateKind.StDevP when t == NativeTypes.BigInt => (VarType.R8, 7),
                AggregateKind.Var or AggregateKind.VarP or AggregateKind.StDev or AggregateKind.StDevP
                    when t == NativeTypes.Numeric && field.Column.CalculatedResultType is null && field.Column.NumericPrecision <= 28 => (VarType.R8, 7),
                AggregateKind.Sum when t is NativeTypes.Currency => (VarType.Currency, 5),
                // qualified.md R-PAR-1 PAR-FOLD: Avg of a Currency field is Currency, Field.Type 5 and Size 8
                // (r-par-1/fold-currency-avg-minmax calls 25, 65, 75, 85, 95: Type 5, Size 8, VT_CY values); its total
                // overflows at open as Sum's does (calls 5, 15, 35, 45, 55, 105, 115: error 6; r-fix-expr-sql/
                // agg-sum-boundary-per-group calls 134, 170). The quotient is SelectCursor's (Finish).
                AggregateKind.Avg when t is NativeTypes.Currency => (VarType.Currency, 5),
                // r-fix-expr-sql/fold-decimal-avg-var-forms (04deca2ebd.a1 calls 295, 304, 306, 385, 394, 396, 475, 484, 486):
                // AVG over DECIMAL(28, 20) returns Double (Type 7, Size 16, VT_R8 from exact Decimal quotient).
                AggregateKind.Avg
                    when t == NativeTypes.Numeric && field.Column.CalculatedResultType is null && field.Column.NumericPrecision == 28 && field.Column.NumericScale == 20 => (VarType.R8, 7),
                // r-q53-conv-abspos-subq-loc/groupby-expr-decagg-dao-*, subq-grp-decagg-ado-*, r-fix-expr-sql/fold-decimal-*:
                // SUM, AVG, MIN, MAX, FIRST, LAST over explicit-precision DECIMAL(p <= 28, s) are Decimal (Type 20, Size 16).
                AggregateKind.Sum or AggregateKind.Avg or AggregateKind.Min or AggregateKind.Max or AggregateKind.First or AggregateKind.Last
                    when t == NativeTypes.Numeric && field.Column.CalculatedResultType is null && field.Column.NumericPrecision <= 28 => (VarType.Decimal, 20),
                // r-dec-read/{accdb,mdb}-daofield-{dao-put,sql-literal,ado-put} & r-q126/agg-mixed-and-edge-types (a42..a46):
                // Precision-38 Scale-0 DECIMAL admits SUM/MIN/MAX/FIRST/LAST to execution (Field.Type 20, Size 16).
                AggregateKind.Sum or AggregateKind.Min or AggregateKind.Max or AggregateKind.First or AggregateKind.Last
                    when t == NativeTypes.Numeric && field.Column.CalculatedResultType is null && field.Column.NumericPrecision == 38 && field.Column.NumericScale == 0 => (VarType.Decimal, 20),
                AggregateKind.Min or AggregateKind.Max when t is NativeTypes.Byte => (VarType.I4, 4),
                // evidence/r-q100-ready-gate/expr-agg-types-and-indexed-like-accdb (c4f1f292cf.a1 calls 86-88):
                // Min, Max, First, Last over BigInt return BigInt (Type 16, Size 8).
                AggregateKind.Min or AggregateKind.Max or AggregateKind.First or AggregateKind.Last when t is NativeTypes.BigInt => (VarType.I8, 16),
                // evidence/r-q49-dt2-draftprops/dt2-select-aggregates-dao-ado-accdb and
                // evidence/r-q108-ready-gate/sql-aggregates-mixed-order-and-subquery-types-accdb-mdb (3ea204a5af.a1):
                // Min, Max, First, Last over DateTime2 return DateTime2 (Type 26, Size 42).
                AggregateKind.Min or AggregateKind.Max or AggregateKind.First or AggregateKind.Last when t is NativeTypes.ExtendedDateTime => (VarType.Array | VarType.UI1, 26),
                AggregateKind.Min or AggregateKind.Max or AggregateKind.First or AggregateKind.Last when t is NativeTypes.Boolean => (VarType.I2, 3),
                AggregateKind.First or AggregateKind.Last when t is NativeTypes.Memo => (VarType.Bstr, 12),
                // r-sql-13b/agg-yesno-memo-guid #75..#79 & evidence/r-q100-ready-gate/expr-agg-types-and-indexed-like-accdb (c4f1f292cf.a1 calls 114-116):
                // Min, Max, First, Last over GUID return Type 15, Size 16 ("{guid {...}}").
                AggregateKind.Min or AggregateKind.Max or AggregateKind.First or AggregateKind.Last when t is NativeTypes.Guid => (VarType.Bstr, 15),
                // evidence/r-q100-ready-gate/expr-agg-types-and-indexed-like-accdb (c4f1f292cf.a1 calls 124-126):
                // Min, Max, First, Last over Binary (VARBINARY(32)) return Type 9, Size 0 (VT_ARRAY|VT_UI1).
                AggregateKind.Min or AggregateKind.Max or AggregateKind.First or AggregateKind.Last when t is NativeTypes.Binary => (VarType.Array | VarType.UI1, 9),
                AggregateKind.Min or AggregateKind.Max or AggregateKind.First or AggregateKind.Last when t is NativeTypes.Integer or NativeTypes.Long or NativeTypes.Currency
                    or NativeTypes.Single or NativeTypes.Double or NativeTypes.DateTime or NativeTypes.Text => (Declared(field.Column), t),
                _ => null,
            };
            if (rule is not { } r)
            {
                _ = argument.ReleaseHostFunctions();
                return Open("NotModelled.AggregateArgumentType", $"{node.Text} of a native type {t} field: no recorded rule");
            }
            bool floating = kind is AggregateKind.Sum or AggregateKind.Avg or AggregateKind.Var or AggregateKind.VarP or AggregateKind.StDev or AggregateKind.StDevP
                && t is NativeTypes.Double or NativeTypes.Single;
            bool decimalAvgToDouble = kind == AggregateKind.Avg
                && t == NativeTypes.Numeric
                && field.Column.CalculatedResultType is null
                && field.Column.NumericPrecision == 28
                && field.Column.NumericScale == 20;
            bound.Aggregates.Add(new AggregateSpec(kind, node, argument, r.result, r.type, field.Column, floating, decimalAvgToDouble));
            return null;
        }

        /// <summary>
        /// The result of an aggregate over an expression or a derived-table column, by its kind and the argument's DAO type:
        /// the computed column's static type (<see cref="StaticTypeOf"/>) or the derived column's Field.Type. Only the
        /// pairs a record shows are admitted; the others stay <c>NotModelled.AggregateArgumentType</c>:
        /// <list type="bullet">
        /// <item>Sum of a Long expression is Double, Field.Type 7 (r-cplx-rebuild/compact-bloat-repeated call 7:
        /// <c>SUM(LEN(M))</c> Type 7, VT_R8 80000; r-sql-13b/agg-expression-composition <c>Sum(v + 1)</c> and
        /// <c>Sum(IIf(v &gt; 6, 1, 0))</c> Type 7, Size 8, VT_R8; r-par-1/err-write-statements-bad-row
        /// <c>Sum(IIf(w = 5, 1, 0))</c> Type 7, VT_R8 239; r-fix-expr-sql/agg-occur-convertible <c>Sum(CLng(t))</c> Type 7).</item>
        /// <item>Avg of a Long expression is Double (r-sql-13b/agg-expression-composition <c>Avg(v * 2)</c> Type 7, Size 8,
        /// VT_R8 17.666666666666668).</item>
        /// <item>Sum and Avg of a Double expression are Double (r-par-1/err-aggregate-and-groups calls 75, 85:
        /// <c>Sum(1 / zm)</c> Type 7, Size 8, VT_R8 239 and 99, calls 5, 15: <c>Sum</c> and <c>Avg(1 / zm)</c> error 11 at open;
        /// r-par-1/fold-currency-argument-forms <c>Sum(CDbl(c))</c> Type 7, VT_R8 0.0006000000000000001, a sequential
        /// sum). Avg's value type has only the bare Double field's records (SQL-AGG) beside the error.</item>
        /// <item>Sum of a Currency expression is Currency, Type 5, Size 8, and overflows at open (r-par-1/
        /// fold-currency-argument-forms <c>Sum(CCur(c))</c>, <c>Sum(c * 1)</c>, <c>Sum(c + 0)</c>: VT_CY 0.0006 for g 7,
        /// error 6 for g 1 and 2).</item>
        /// <item>Min and Max of a Long expression are Long, Type 4 (r-fix-expr-sql/record-width-bracket call 14:
        /// <c>Max(Len(c1))</c> Type 4, VT_I4 255; r-lock-1-2/accdb-alias-inproc-dot call 5: <c>MAX(LEN(M))</c> VT_I4 2000;
        /// r-q2-cat-txn-lock/read-path-writer-frozen-mid-insert: <c>MIN(LEN(M))</c>, <c>MAX(LEN(M))</c> VT_I4 2000),
        /// of a Text expression Text, Type 10, Size 0 (r-sql-13b/agg-min-max-text <c>Min(t &amp; '')</c>,
        /// <c>Max(t &amp; '')</c>: Type 10, Size 0, VT_BSTR), of a Double expression Double (r-par-1/err-aggregate-and-groups call 35:
        /// <c>Min(1 / zm)</c>, <c>Max(1 / zm)</c> error 11 at open; the value type is the bare Double field's).</item>
        /// <item>Sum of a Double derived-table column is Double (r-par-1/err-aggregate-and-groups calls 105, 125:
        /// <c>Sum(e)</c> over <c>1 / zm AS e</c>, Type 7, VT_R8 10 and 49); Min and Max of a Long stored or aggregate
        /// column of a derived table are Long (r-sql-13b/agg-expression-composition <c>Max(n)</c> over
        /// <c>Count(*) AS n</c>: Type 4, Size 4, VT_I4 3); First and Last of a Double base column of a derived table are Double
        /// (r-sql-1/agg-first-last call 26: <c>First(d)</c>, <c>Last(d)</c> over <c>SELECT d FROM AG WHERE g = 9 ORDER BY id DESC</c>;
        /// non-elided derived ORDER BY shapes still refuse via SelectCursor.FeedOrderOpen).</item>
        /// </list>
        /// Min and Max need the evaluator's value type to be the DAO type's; an argument over parameters, an expression
        /// whose static type is not identified and every other kind/type pair (First and Last of any expression among
        /// them) stay named.
        /// </summary>
        private (VarType Result, int Type, bool Floating, bool DecimalSumToDouble)? ExpressionAggregateRule(
            AggregateKind kind,
            SyntaxNode root,
            ExpressionProgram argument,
            out SqlFailure? aceFailure)
        {
            aceFailure = null;
            if (argument.BareSlot is int slot && slot >= DerivedSlot0 && slot < ComplexSlot0)
            {
                (int aggSrc, int aggCol) = DecodeDerivedSlot(slot);
                ResultColumn inner = bound.SourceList[aggSrc].Subquery!.Columns[aggCol];
                if (inner.TypeRule != ColumnTypeRule.Bound)
                {
                    return null;
                }
                int? dft = inner.FieldType;
                if (dft is 11 or 12 && kind is AggregateKind.Sum or AggregateKind.Avg or AggregateKind.Min or AggregateKind.Max or AggregateKind.StDev or AggregateKind.StDevP or AggregateKind.Var or AggregateKind.VarP)
                {
                    aceFailure = SqlFailure.Ace(SqlPhase.Bind, 3115, $"Cannot have Memo, OLE, or Hyperlink Object fields in aggregate argument ({root.Text}).");
                    return null;
                }
                if (dft is 9 or 26 && kind is AggregateKind.Sum or AggregateKind.Avg or AggregateKind.StDev or AggregateKind.StDevP or AggregateKind.Var or AggregateKind.VarP)
                {
                    aceFailure = SqlFailure.Ace(SqlPhase.Bind, 3464, SqlMessages.DataTypeMismatch);
                    return null;
                }
                if (dft == 15 && kind is AggregateKind.Sum or AggregateKind.Avg or AggregateKind.StDev or AggregateKind.StDevP or AggregateKind.Var or AggregateKind.VarP)
                {
                    aceFailure = SqlFailure.Ace(SqlPhase.Bind, 3600, "Aggregation expressions cannot use GUIDs.");
                    return null;
                }
                // evidence/r-q126-order-agg-union/agg-mixed-and-edge-types-{accdb,mdb} (a50, a51, a67),
                // evidence/r-q79-ready-gate/derived-table-aggregates-truth-table, r-par-1/fold-double-*:
                // Derived-table columns obey ACE's uniform aggregate output-type table across all scalar/Decimal/BigInt/DT2/Binary/GUID columns.
                return (kind, dft) switch
                {
                    (AggregateKind.Sum or AggregateKind.Avg, 5) => (VarType.Currency, 5, false, false),
                    (AggregateKind.Avg, 20) when inner.DecimalPrecision == 28 && inner.DecimalScale == 20 => (VarType.R8, 7, false, true),
                    (AggregateKind.Sum or AggregateKind.Avg, 20) => (VarType.Decimal, 20, false, false),
                    (AggregateKind.Sum or AggregateKind.Avg, 6 or 7) => (VarType.R8, 7, true, false),
                    (AggregateKind.Sum or AggregateKind.Avg, 1 or 2 or 3 or 4 or 8 or 10 or 16) => (VarType.R8, 7, false, false),
                    (AggregateKind.Var or AggregateKind.VarP or AggregateKind.StDev or AggregateKind.StDevP, 6 or 7) => (VarType.R8, 7, true, false),
                    (AggregateKind.Var or AggregateKind.VarP or AggregateKind.StDev or AggregateKind.StDevP, 1 or 2 or 3 or 4 or 5 or 8 or 10 or 16 or 20) => (VarType.R8, 7, false, false),
                    (AggregateKind.Min or AggregateKind.Max or AggregateKind.First or AggregateKind.Last, 1) => (VarType.I2, 3, false, false),
                    (AggregateKind.Min or AggregateKind.Max or AggregateKind.First or AggregateKind.Last, 2) => (VarType.I4, 4, false, false),
                    (AggregateKind.Min or AggregateKind.Max or AggregateKind.First or AggregateKind.Last, 3) => (VarType.I2, 3, false, false),
                    (AggregateKind.Min or AggregateKind.Max or AggregateKind.First or AggregateKind.Last, 4) => (VarType.I4, 4, false, false),
                    (AggregateKind.Min or AggregateKind.Max or AggregateKind.First or AggregateKind.Last, 5) => (VarType.Currency, 5, false, false),
                    (AggregateKind.Min or AggregateKind.Max or AggregateKind.First or AggregateKind.Last, 6) => (VarType.R4, 6, false, false),
                    (AggregateKind.Min or AggregateKind.Max, 7) => (VarType.R8, 7, false, false),
                    (AggregateKind.First or AggregateKind.Last, 7) => (VarType.R8, 7, true, false),
                    (AggregateKind.Min or AggregateKind.Max or AggregateKind.First or AggregateKind.Last, 8) => (VarType.Date, 8, false, false),
                    (AggregateKind.Min or AggregateKind.Max or AggregateKind.First or AggregateKind.Last, 9) => (VarType.Array | VarType.UI1, 9, false, false),
                    (AggregateKind.Min or AggregateKind.Max or AggregateKind.First or AggregateKind.Last, 10) => (VarType.Bstr, 10, false, false),
                    (AggregateKind.First or AggregateKind.Last, 12) => (VarType.Bstr, 12, false, false),
                    (AggregateKind.Min or AggregateKind.Max or AggregateKind.First or AggregateKind.Last, 15) => (VarType.Bstr, 15, false, false),
                    (AggregateKind.Min or AggregateKind.Max or AggregateKind.First or AggregateKind.Last, 16) => (VarType.I8, 16, false, false),
                    (AggregateKind.Min or AggregateKind.Max or AggregateKind.First or AggregateKind.Last, 20) => (VarType.Decimal, 20, false, false),
                    (AggregateKind.Min or AggregateKind.Max or AggregateKind.First or AggregateKind.Last, 26) => (VarType.Array | VarType.UI1, 26, false, false),
                    _ => null,
                };
            }
            if (argument.BareSlot is int pSlot && pSlot >= ParameterSlot0)
            {
                // r-sql-1/agg-arg-kinds calls 36, 61: Sum of a bare declared Currency (5), Double (7), or Long (4) parameter.
                // r-cat-1/drop-column call 35: Sum of an implicit parameter (dropped column B in QGroup) binds so open fails 3061.
                QueryParameter p = bound.ParameterList[pSlot - ParameterSlot0];
                if (kind == AggregateKind.Sum && p.DaoType == 10 && !p.Declared)
                {
                    bound.HasImplicitAggregateParameter = true;
                    return (VarType.R8, 7, false, false);
                }
                return (kind, p.FieldType) switch
                {
                    (AggregateKind.Sum, 5) => (VarType.Currency, 5, false, false),
                    (AggregateKind.Sum, 7) => (VarType.R8, 7, true, false),
                    (AggregateKind.Sum, 4) => (VarType.R8, 7, false, false),
                    _ => null,
                };
            }
            if (argument.UsesSubqueries)
            {
                return null;
            }
            if (kind == AggregateKind.Sum && TryConditionalNumericFieldSum(root, out (VarType Result, int Type, bool Floating) condSum))
            {
                return (condSum.Result, condSum.Type, condSum.Floating, false);
            }
            if (argument.UsesSlots)
            {
                // r-sql-13b/params-positions (calls 173..195): PARAMETERS p Long; SELECT Sum(x * p) AS s FROM CX;
                // Sum over a Long base column multiplied by a declared Long parameter returns Double (Type 7, Size 8, VT_R8).
                if (kind == AggregateKind.Sum
                    && !argument.UsesSlotInRange(0, BoundSelect.ParameterSlot0)
                    && root is { Kind: SyntaxKind.Binary, Operation: ScalarOperation.Multiply, Left: { } ml, Right: { } mr }
                    && IsLongColumnAndDeclaredLongParameter(ml, mr))
                {
                    return (VarType.R8, 7, false, false);
                }
                return null;
            }
            // evidence/r-q126-order-agg-union/agg-mixed-and-edge-types-{accdb,mdb} (a06..a08):
            // Avg(IIf(cond, Decimal, Long|Double|Currency)) projects Decimal (Field.Type 20, Size 16), while Sum projects Double (7).
            if (kind == AggregateKind.Avg && IsMixedDecimalNumericConditional(root))
            {
                return (VarType.Decimal, 20, false, false);
            }
            // evidence/r-q126-order-agg-union/agg-mixed-and-edge-types-{accdb,mdb} (a19, a20):
            // Sum/Avg/StDev/StDevP/Var/VarP over a Null-bearing Switch mixing numeric/Date/Bool/Text arms returns Double (7).
            if (kind is AggregateKind.Sum or AggregateKind.Avg or AggregateKind.StDev or AggregateKind.StDevP or AggregateKind.Var or AggregateKind.VarP
                && IsNumericOrTextSwitchWithNull(root))
            {
                return (VarType.R8, 7, true, false);
            }
            StaticTypeResult s = StaticTypeOf(root, null);
            return (kind, s.FieldType) switch
            {
                // evidence/r-q108-ready-gate/sql-aggregates-mixed-order-and-subquery-types-accdb-mdb (3ea204a5af.a1
                // calls 1249 ACCDB & 2338 MDB): Sum(Null) returns Double (Type 7, Size 8, VT_NULL).
                (AggregateKind.Sum, null) when root is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Null } => (VarType.R8, 7, false, false),
                // r-fix-expr-sql/fold-decimal-avg-var-forms (FD20 DECIMAL(28,20): calls 331, 421, 511):
                // Sum(x * 1) over DECIMAL(28, 20) accumulates in exact Decimal and publishes as Double (7, VT_R8 0.6 on g=2).
                (AggregateKind.Sum, null) when root is { Kind: SyntaxKind.Binary, Operation: ScalarOperation.Multiply, Left: { } ml, Right: { } mr }
                    && OperandOf(ml, null) is { Kind: OperandKind.StoredDecimal, DecimalPrecision: 28, DecimalScale: 20 }
                    && OperandOf(mr, null) is { Kind: OperandKind.LongLiteral } => (VarType.R8, 7, false, true),
                // evidence/r-q126-order-agg-union/agg-mixed-and-edge-types-{accdb,mdb} (a01..a20, a47..a49):
                // Unified expression aggregate typing by static DAO FieldType.
                (AggregateKind.Sum or AggregateKind.Avg, 5) => (VarType.Currency, 5, false, false),
                (AggregateKind.Sum or AggregateKind.Avg, 20) when s.DecimalPrecision == 28 && s.DecimalScale == 20 => (VarType.R8, 7, false, true),
                (AggregateKind.Sum or AggregateKind.Avg, 20) => (VarType.Decimal, 20, false, false),
                (AggregateKind.Sum or AggregateKind.Avg, 6 or 7) => (VarType.R8, 7, true, false),
                (AggregateKind.Sum or AggregateKind.Avg, 1 or 2 or 3 or 4 or 8 or 10 or 16) => (VarType.R8, 7, false, false),
                (AggregateKind.Var or AggregateKind.VarP or AggregateKind.StDev or AggregateKind.StDevP, 6 or 7) => (VarType.R8, 7, true, false),
                (AggregateKind.Var or AggregateKind.VarP or AggregateKind.StDev or AggregateKind.StDevP, 1 or 2 or 3 or 4 or 5 or 8 or 10 or 16 or 20) => (VarType.R8, 7, false, false),
                (AggregateKind.Min or AggregateKind.Max or AggregateKind.First or AggregateKind.Last, 1 or 3) => (VarType.I2, 3, false, false),
                (AggregateKind.Min or AggregateKind.Max or AggregateKind.First or AggregateKind.Last, 2 or 4) => (VarType.I4, 4, false, false),
                (AggregateKind.Min or AggregateKind.Max or AggregateKind.First or AggregateKind.Last, 5) => (VarType.Currency, 5, false, false),
                (AggregateKind.Min or AggregateKind.Max or AggregateKind.First or AggregateKind.Last, 6) => (VarType.R4, 6, false, false),
                (AggregateKind.Min or AggregateKind.Max or AggregateKind.First or AggregateKind.Last, 7) => (VarType.R8, 7, false, false),
                (AggregateKind.Min or AggregateKind.Max or AggregateKind.First or AggregateKind.Last, 8) => (VarType.Date, 8, false, false),
                (AggregateKind.Min or AggregateKind.Max or AggregateKind.First or AggregateKind.Last, 10) => (VarType.Bstr, 10, false, false),
                (AggregateKind.Min or AggregateKind.Max or AggregateKind.First or AggregateKind.Last, 15) => (VarType.Bstr, 15, false, false),
                (AggregateKind.Min or AggregateKind.Max or AggregateKind.First or AggregateKind.Last, 16) => (VarType.I8, 16, false, false),
                (AggregateKind.Min or AggregateKind.Max or AggregateKind.First or AggregateKind.Last, 20) => (VarType.Decimal, 20, false, false),
                _ => null,
            };
        }

        private bool IsMixedDecimalNumericConditional(SyntaxNode root)
        {
            if (root is not { Kind: SyntaxKind.Call, Text: { } fn, Items.Count: 3 }
                || !fn.Equals("IIf", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            OperandKind k1 = IsNullLiteral(root.Items[1]) ? OperandKind.Unknown : OperandOf(root.Items[1], null).Kind;
            OperandKind k2 = IsNullLiteral(root.Items[2]) ? OperandKind.Unknown : OperandOf(root.Items[2], null).Kind;
            static bool IsNonDecNumeric(OperandKind k) => k is OperandKind.BooleanLiteral or OperandKind.YesNo
                or OperandKind.Byte or OperandKind.CByte or OperandKind.Integer
                or OperandKind.LongLiteral or OperandKind.Long
                or OperandKind.Currency or OperandKind.Single or OperandKind.Double or OperandKind.Date;
            return (k1 == OperandKind.StoredDecimal && IsNonDecNumeric(k2))
                || (k2 == OperandKind.StoredDecimal && IsNonDecNumeric(k1));
        }

        private bool IsNumericOrTextSwitchWithNull(SyntaxNode root)
        {
            if (root is not { Kind: SyntaxKind.Call, Text: { } fn }
                || !fn.Equals("Switch", StringComparison.OrdinalIgnoreCase)
                || root.Items.Count < 2
                || (root.Items.Count & 1) != 0)
            {
                return false;
            }
            bool hasNull = false;
            bool hasCompatible = false;
            for (int i = 1; i < root.Items.Count; i += 2)
            {
                SyntaxNode arm = root.Items[i];
                if (IsNullLiteral(arm))
                {
                    hasNull = true;
                    continue;
                }
                OperandKind k = OperandOf(arm, null).Kind;
                if (k is OperandKind.BooleanLiteral or OperandKind.YesNo
                    or OperandKind.Byte or OperandKind.CByte or OperandKind.Integer
                    or OperandKind.LongLiteral or OperandKind.Long or OperandKind.BigInt
                    or OperandKind.Currency or OperandKind.Single or OperandKind.Double
                    or OperandKind.Date or OperandKind.DecimalLiteral or OperandKind.StoredDecimal
                    or OperandKind.Text)
                {
                    hasCompatible = true;
                }
                else
                {
                    return false;
                }
            }
            return hasNull && hasCompatible;
        }
        private bool IsLongColumnAndDeclaredLongParameter(SyntaxNode left, SyntaxNode right) =>
            (IsLongBaseColumn(left) && IsDeclaredLongParameter(right))
            || (IsLongBaseColumn(right) && IsDeclaredLongParameter(left));

        private bool IsLongBaseColumn(SyntaxNode node) =>
            Field(node) is { CalculatedResultType: null, TypeCode: NativeTypes.Long };

        private bool IsDeclaredLongParameter(SyntaxNode node) =>
            node is { Kind: SyntaxKind.Name, Text: { } name }
            && _scope.Slot(name) is null
            && bound.ParameterList.Find(p => p.Is(name)) is { Declared: true, FieldType: 4 };

        private bool TryConditionalNumericFieldSum(SyntaxNode root, out (VarType Result, int Type, bool Floating) rule)
        {
            rule = default;
            if (root is not { Kind: SyntaxKind.Call, Text: { } fn, Items.Count: 3 }
                || !fn.Equals("IIf", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            static bool IsZeroOrNull(SyntaxNode node) =>
                IsNullLiteral(node)
                || (node is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number }
                    && node.Value.Vt is (ushort)VarType.I4 or (ushort)VarType.I2
                    && node.Value.Int64 == 0);

            SyntaxNode? colNode = null;
            if (IsZeroOrNull(root.Items[2]))
            {
                colNode = root.Items[1];
            }
            else if (IsZeroOrNull(root.Items[1]))
            {
                colNode = root.Items[2];
            }
            if (colNode is null || Field(colNode) is not { } col)
            {
                return false;
            }
            // evidence/r-q77-lab-ready-gate/compactor-complex-self-fk-insert-select-and-group-expr (354891b4ce.a1 calls 180-193):
            // Sum(IIf(cond, col, 0|Null)) returns Currency (Field.Type 5) for Currency, and Double (Field.Type 7) across
            // YesNo, Byte, Short, Long/Counter, Single, Double, and Decimal (p <= 28); BigInt stays unrecorded.
            byte t = col.CalculatedResultType ?? col.TypeCode;
            if (t == NativeTypes.Currency)
            {
                rule = (VarType.Currency, 5, false);
                return true;
            }
            if (t is NativeTypes.Boolean or NativeTypes.Byte or NativeTypes.Integer or NativeTypes.Long or NativeTypes.Single or NativeTypes.Double)
            {
                rule = (VarType.R8, 7, t is NativeTypes.Single or NativeTypes.Double);
                return true;
            }
            if (t == NativeTypes.Numeric && col.CalculatedResultType is null && col.NumericPrecision <= 28)
            {
                rule = (VarType.R8, 7, true);
                return true;
            }
            return false;
        }

        /// <summary>
        /// Checks whether this <c>SELECT DISTINCT</c> matches the sealed derived-table Memo shape
        /// <c>SELECT DISTINCT M FROM (SELECT M FROM T [WHERE ...]) AS sub [ORDER BY M]</c>
        /// (<c>r-q76</c> call 172; <c>r-q94</c> calls 20, 24, 28, 36 ACCDB &amp; 109, 113, 117, 125 Jet 4 MDB).
        /// Saved views, <c>SELECT DISTINCT *</c>, multi-column projections, outer <c>WHERE</c>, <c>TOP</c>,
        /// descending <c>ORDER BY</c>, and inner <c>WHERE</c> + outer <c>ORDER BY</c> remain refused as
        /// <c>NotModelled.DistinctMemo</c>.
        /// </summary>
        private bool IsRecordedDerivedMemoDistinctShape(ResultColumn col)
        {
            if (bound.ColumnList.Count != 1
                || syntax.Items.Count != 1
                || syntax.Items[0].Star
                || bound.SourceList.Count != 1
                || bound.Tree is not null
                || bound.Where is not null
                || bound.Top is not null
                || bound.ComplexExpansionList.Count != 0)
            {
                return false;
            }
            SourceSlot src = bound.SourceList[0];
            if (src.Subquery is not { } inner || src.SavedQueryName is not null)
            {
                return false;
            }
            if (col.Origin != ColumnOrigin.DerivedColumn
                || col.Program.BareSlot is not int derivedSlot
                || derivedSlot < DerivedSlot0
                || derivedSlot >= ComplexSlot0)
            {
                return false;
            }
            (int dSrc, int dCol) = DecodeDerivedSlot(derivedSlot);
            if (dSrc != 0 || dCol != 0)
            {
                return false;
            }
            if (inner.Sources.Count != 1
                || inner.Sources[0].Subquery is not null
                || inner.Tree is not null
                || inner.ComplexExpansionList.Count != 0
                || inner.Grouped
                || inner.Predicate != SelectPredicate.All
                || inner.Top is not null
                || inner.Order.Count != 0
                || inner.IsUnion
                || inner.IsCrosstab
                || inner.Columns.Count != 1
                || inner.Columns[0].Program.BareField is not { Column: { } innerMemoCol }
                || innerMemoCol.TypeCode != NativeTypes.Memo
                || innerMemoCol.CalculatedResultType is not null)
            {
                return false;
            }
            if (syntax.OrderBy.Count == 0)
            {
                return true;
            }
            return syntax.OrderBy.Count == 1
                && inner.Where is null
                && bound.Order.Count == 1
                && !bound.Order[0].Descending
                && bound.Order[0].Program.BareSlot == derivedSlot;
        }

    }
}
