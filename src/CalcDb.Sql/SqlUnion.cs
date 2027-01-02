using CalcDb.Expressions;
using CalcDb.Foundation;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql;

/// <summary>
/// How a union column converts each arm's value (II-11 §15: the arm-to-output conversion policy): to the column's
/// VARIANT type, with its DAO type.
/// </summary>
internal readonly record struct UnionConversion(
    VarType Target,
    int DaoType,
    bool NullToFalse = false,
    VarType RawBytesSource = VarType.Empty,
    byte? DecimalPrecision = null,
    byte? DecimalScale = null,
    byte? TopLevelUnionAllDecimalScale = null,
    int? BinaryMaxBytes = null);

/// <summary>
/// The output type of a union column (qualified.md R-SQL-1 SQL-UNION-01..04; r-sql-1/union-types,
/// r-sql-13b/union-all-numeric-ladder, r-q-expr-sql/union-null-first, r-fix-expr-sql/union-types-decimal,
/// r-q104-ready-gate, and r-q126-order-agg-union/union-types-core-accdb + union-types-decimal-accdb).
/// </summary>
internal static class UnionTypes
{
    public static int DaoType(UnionConversion c) => c.DaoType;

    private static SqlFailure Open(string detail) => SqlFailure.Open(SqlPhase.Bind, "NotModelled.UnionType", detail);

    public static SqlFailure? Column(List<BoundSelect> arms, List<bool> armAll, int column, out UnionConversion conversion, out int? size)
    {
        conversion = default;
        size = null;
        var types = new List<int>();
        bool nullFirst = false;
        bool hasNull = false;
        for (int a = 0; a < arms.Count; a++)
        {
            ResultColumn c = arms[a].ColumnList[column];
            if (c.Root is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Null })
            {
                nullFirst |= a == 0;
                hasNull = true;
                continue;
            }
            // r-sql-13b/union-dedup-cross-type #45, #135 & r-q126/union-types-core (u54..u57):
            // CSng(...) has FieldType 7 (Double) with TypeRule NotModelled on standalone SELECT,
            // while UNION treats CSng(...) as a Double (7) arm across all pairings.
            bool csngArm = c.TypeRule == ColumnTypeRule.NotModelled
                && c.Origin == ColumnOrigin.Expression
                && c.FieldType == 7
                && c.Root is { Kind: SyntaxKind.Call, Text: { } fn }
                && fn.Equals("CSng", StringComparison.OrdinalIgnoreCase);
            if ((!csngArm && c.TypeRule != ColumnTypeRule.Bound) || c.FieldType is not int t)
            {
                return Open($"arm {a + 1}'s column {column + 1} has no identified static type ({c.TypeOpen})");
            }
            types.Add(t);
        }
        bool allUnionAll = armAll.All(static all => all);
        bool allDistinct = armAll.All(static all => !all);
        if (types.Count == 0)
        {
            if (!allUnionAll && !allDistinct)
            {
                // evidence/r-q126-order-agg-union/union-types-core-{accdb,mdb} (u53):
                // all-Null mixed UNION + UNION ALL projects Field.Type 10 (Text), Size 255.
                conversion = Of(10);
                size = 255;
                return null;
            }
            // evidence/r-q76-lab-ready-gate/union-null-param-and-insert-note-coercion calls 31-42:
            // all-Null UNION ALL has Type 9 (dbBinary), Size 510, and all-Null distinct UNION deduplicates to 1 Null row.
            conversion = new UnionConversion(VarType.Array | VarType.UI1, 9);
            size = 510;
            return null;
        }

        // DateTime2 (26): r-q104 call 375 & r-q126/union-types-core-accdb (u73..u79):
        // DateTime2 as arm 0 or in distinct UNION fails ACE 3464.
        // Non-DateTime2 arm 0 + later DateTime2 arm in UNION ALL (u80 Null+DT2, d30 Decimal+DT2) opens in ACE with
        // Field.Type = 0 and raises deferred 3071 on the DT2 arm; refuse honestly rather than fabricating 3464.
        if (types.Contains(26))
        {
            if (arms[0].ColumnList[column].FieldType == 26 || !allUnionAll)
            {
                return SqlFailure.Ace(SqlPhase.Bind, 3464, SqlMessages.DataTypeMismatch);
            }
            return Open("DateTime2 in a later UNION ALL arm opens in ACE with Field.Type 0 (r-q126 u80, d30): not modelled");
        }

        // Binary (9), OLE/LongBinary (11), and GUID (15):
        // evidence/r-q126-order-agg-union/union-types-core-{accdb,mdb} (u13..u25, u38..u39, u69..u70) & union-types-decimal (d20..d21).
        if (types.Any(static t => t is 9 or 11 or 15))
        {
            bool allGuid = types.All(static t => t == 15);
            if (allGuid)
            {
                if (nullFirst && !allUnionAll)
                {
                    // evidence/r-q126-order-agg-union/union-types-core-{accdb,mdb} (u39):
                    // Null UNION CGuid opens with Type 9/Size 16 and truncates later arm rows to a single [Null] row in ACE;
                    // refuse honestly rather than diverging on row count.
                    return Open("Null-first distinct UNION with GUID truncates later arm rows to [Null] in ACE (r-q126 u39): not modelled");
                }
                // u22 & r-q104: GUID UNION [ALL] GUID / Null -> Type 15, Size 16.
                conversion = Of(15);
                size = 16;
                return null;
            }
            bool allBinary = types.All(static t => t == 9);
            if (allBinary)
            {
                // u15..u17, u38, r-q104: Binary(n1) UNION [ALL] Binary(n2) -> Type 9, Size = max(n1, n2).
                int maxBin = 0;
                bool anySize = false;
                for (int a = 0; a < arms.Count; a++)
                {
                    ResultColumn c = arms[a].ColumnList[column];
                    if (c.Root is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Null })
                    {
                        continue;
                    }
                    if (c.Size is int s && s > 0)
                    {
                        maxBin = Math.Max(maxBin, s);
                        anySize = true;
                    }
                }
                conversion = Of(9);
                size = anySize ? maxBin : null;
                return null;
            }
            if (types.Contains(11) || types.Contains(12))
            {
                // u20 (CBin + CMemo -> T11/S4), u25 (CGuid + CMemo -> T11/S16): Binary/GUID + Memo -> LongBinary (11).
                ResultColumn firstArm = arms[0].ColumnList[column];
                int? firstSize = firstArm.FieldType == 15 ? 16 : firstArm.Size;
                conversion = new UnionConversion(VarType.Array | VarType.UI1, 11);
                size = firstSize;
                return null;
            }
            // Mixed Binary/GUID + any other scalar/Decimal/BigInt/Date/Text -> Binary (9).
            int? maxBinaryArmWidth = null;
            int maxByteSize = 0;
            for (int a = 0; a < arms.Count; a++)
            {
                ResultColumn c = arms[a].ColumnList[column];
                if (c.Root is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Null })
                {
                    continue;
                }
                if (c.FieldType == 9 && c.Size is int bs && bs > 0)
                {
                    maxBinaryArmWidth = maxBinaryArmWidth is int prev ? Math.Max(prev, bs) : bs;
                }
                int armBytes = c.FieldType switch
                {
                    1 or 2 => 1,
                    3 => 2,
                    4 or 6 => 4,
                    5 or 7 or 8 or 16 => 8,
                    15 => 16,
                    10 => (c.Size is int ts and > 0 ? ts : 255) * 2,
                    9 => c.Size is int s9 and > 0 ? s9 : 0,
                    _ => 0,
                };
                maxByteSize = Math.Max(maxByteSize, armBytes);
            }
            ResultColumn arm0 = arms[0].ColumnList[column];
            if (arm0.FieldType == 20)
            {
                // d20, d21: Decimal arm 1 + Binary/GUID leaks packed (Scale << 16) | Precision into DAO Field.Size.
                byte p0 = arm0.DecimalPrecision ?? arm0.SourceColumn?.Column.NumericPrecision ?? 18;
                byte s0 = arm0.DecimalScale ?? arm0.SourceColumn?.Column.NumericScale ?? 0;
                size = (s0 << 16) | p0;
            }
            else
            {
                size = maxByteSize > 0 ? maxByteSize : null;
            }
            conversion = new UnionConversion(VarType.Array | VarType.UI1, 9, BinaryMaxBytes: maxBinaryArmWidth);
            return null;
        }

        // Decimal (20): evidence/r-q126-order-agg-union/union-types-decimal-{accdb,mdb} (d01..d29),
        // r-fix-expr-sql/union-types-decimal, r-q104-ready-gate.
        if (types.Contains(20))
        {
            if (types.Contains(12))
            {
                // d19: Decimal + Memo -> Memo (12).
                conversion = Of(12);
                ResultColumn arm0 = arms[0].ColumnList[column];
                if (allUnionAll && arm0.FieldType == 20)
                {
                    byte p0 = arm0.DecimalPrecision ?? arm0.SourceColumn?.Column.NumericPrecision ?? 18;
                    byte s0 = arm0.DecimalScale ?? arm0.SourceColumn?.Column.NumericScale ?? 0;
                    size = (s0 << 16) | p0;
                }
                else
                {
                    size = allDistinct ? 0 : null;
                }
                return null;
            }
            if (types.Contains(10) || types.Contains(8))
            {
                // d17 (Decimal + Date), d18 (Decimal + Text): Text (10), Size 255.
                conversion = Of(10);
                size = 255;
                return null;
            }
            if (types.Contains(6) || types.Contains(7))
            {
                // d10 (Decimal + Single), d11/d12 (Decimal + Double): Double (7), Size 8.
                conversion = Of(7);
                size = 8;
                return null;
            }
            if (types[0] == 5 && types.All(static t => t is 5 or 20))
            {
                // d14 & r-fix-expr-sql: Currency arm 1 + Decimal -> Currency (5), Size 8.
                conversion = Of(5);
                size = 8;
                return null;
            }
            if (types.All(static t => t is 1 or 2 or 3 or 4 or 5 or 16 or 20))
            {
                if (nullFirst && !allUnionAll)
                {
                    // d24: Null UNION Decimal -> Text (10, Size 255) of raw 16-byte DECIMAL struct.
                    conversion = new UnionConversion(VarType.Decimal, DaoType: 10, RawBytesSource: VarType.Decimal);
                    size = 255;
                    return null;
                }
                int maxScale = 0;
                int maxIntDigits = 0;
                for (int a = 0; a < arms.Count; a++)
                {
                    ResultColumn c = arms[a].ColumnList[column];
                    if (c.FieldType != 20)
                    {
                        continue;
                    }
                    byte p = c.DecimalPrecision ?? c.SourceColumn?.Column.NumericPrecision ?? 18;
                    byte s = c.DecimalScale ?? c.SourceColumn?.Column.NumericScale ?? 0;
                    maxScale = Math.Max(maxScale, s);
                    maxIntDigits = Math.Max(maxIntDigits, Math.Max(0, p - s));
                }
                bool hasNonDecimal = types.Any(static t => t != 20);
                if (hasNonDecimal)
                {
                    // d06..d09, d13, d15, d16, d28, d29: mixing Decimal with Byte/Int/Long/Bool/BigInt/Currency
                    // widens integer digits to max(p - s, 18) and rescales top-level UNION ALL values to scale 10.
                    maxIntDigits = Math.Max(maxIntDigits, 18);
                }
                byte outPrecision = (byte)Math.Min(28, maxIntDigits + maxScale);
                byte outScale = (byte)maxScale;
                byte? topAllScale = (hasNonDecimal || hasNull) ? (byte)10 : null;
                conversion = new UnionConversion(
                    VarType.Decimal,
                    20,
                    DecimalPrecision: outPrecision,
                    DecimalScale: outScale,
                    TopLevelUnionAllDecimalScale: topAllScale);
                size = nullFirst ? 510 : 16;
                return null;
            }
        }

        if (Widen(types) is not int type)
        {
            return Open($"arms of DAO types {string.Join(", ", types.Distinct())}: no record shows their union type");
        }
        if (nullFirst)
        {
            if (allUnionAll)
            {
                if (type == 2)
                {
                    // evidence/r-q126-order-agg-union/union-types-core-{accdb,mdb} (u34):
                    // Null UNION ALL CByte opens with Type 2/Size 510 and truncates later arm rows to a single [Null] row in ACE;
                    // refuse honestly rather than diverging on row count.
                    return Open("Null-first UNION ALL with Byte truncates later arm rows to [Null] in ACE (r-q126 u34): not modelled");
                }
                // r-q-expr-sql/union-null-first, r-q76, r-q104, and r-q126/union-types-core (u35..u37):
                // Null-first UNION ALL takes the later arms' type with Size 255 for Text, 0 for Memo, 510 for fixed/BigInt.
                conversion = Of(type);
                size = type == 10 ? 255 : type == 12 ? 0 : 510;
                return null;
            }
            if (type == 10)
            {
                conversion = Of(10);
                size = 255;
                return null;
            }
            if (type == 12)
            {
                // u43: Null UNION CMemo -> Memo (12), Size 0.
                conversion = Of(12);
                size = 0;
                return null;
            }
            // r-sql-1/union-binding, r-sql-1/union-types, r-q-expr-sql/union-null-first, r-q126/union-types-core (u40..u42, u71):
            // Null-first distinct UNION over non-text scalar/BigInt publishes Field.Type 10, Size 255 with raw little-endian bytes.
            UnionConversion typed = Of(type);
            conversion = new UnionConversion(typed.Target, DaoType: 10, NullToFalse: type == 1, RawBytesSource: typed.Target);
            size = 255;
            return null;
        }
        if (hasNull && type == 1 && armAll.Any(static all => !all))
        {
            // r-q-expr-sql/union-null-first rs17 & r-q126/union-types-core (u49..u52):
            // distinct (or mixed) Yes/No UNION with a later Null arm coerces Null to False (VT_BOOL 0), Field.Type 1, Size 1.
            conversion = new UnionConversion(VarType.Bool, 1, NullToFalse: true);
            size = 1;
            return null;
        }
        conversion = Of(type);
        size = type switch
        {
            1 or 2 => 1,
            3 => 2,
            4 or 6 => 4,
            5 or 7 or 8 or 16 => 8,
            10 when types.Any(t => t != 10) => 255,
            10 when arms.All(a => a.ColumnList[column].Size is 255 or null) && arms.Any(a => a.ColumnList[column].Size is 255) => 255,
            // r-sql-13b/union-dedup-cross-type #75, #85, #95: all-expression Text/Null UNIONs report Field.Size 255.
            10 when arms.All(a => a.ColumnList[column].Size is null && a.ColumnList[column].Origin == ColumnOrigin.Expression) => 255,
            // r-sql-1/union-binding, r-sql-1/union-types, r-q-expr-sql/union-null-first: pure distinct UNION over Text reports 255.
            10 when allDistinct => 255,
            // r-sql-13b/union-all-numeric-ladder, r-sql-1/union-types, r-q126/union-types-core (u26..u33, u68):
            // pure UNION ALL widened to Memo reports the first arm's raw byte width (0 if arm 0 is Memo, chars*2 if Text);
            // any distinct UNION widened to Memo reports 0.
            12 when allUnionAll && arms[0].ColumnList[column].FieldType == 12 => 0,
            12 when allUnionAll && arms[0].ColumnList[column].FieldType is 1 or 2 => 1,
            12 when allUnionAll && arms[0].ColumnList[column].FieldType == 3 => 2,
            12 when allUnionAll && arms[0].ColumnList[column].FieldType is 4 or 6 => 4,
            12 when allUnionAll && arms[0].ColumnList[column].FieldType is 5 or 7 or 8 or 16 => 8,
            12 when allUnionAll && arms[0].ColumnList[column].FieldType == 10 && arms[0].ColumnList[column].Size is int firstTextChars and > 0 => firstTextChars * 2,
            12 when !allUnionAll => 0,
            _ => null,
        };
        return null;
    }

    private static UnionConversion Of(int type) => new(type switch
    {
        1 => VarType.Bool,
        2 => VarType.UI1,
        3 => VarType.I2,
        4 => VarType.I4,
        5 => VarType.Currency,
        6 => VarType.R4,
        7 => VarType.R8,
        8 => VarType.Date,
        9 => VarType.Array | VarType.UI1,
        11 => VarType.Array | VarType.UI1,
        15 => VarType.Bstr,
        16 => VarType.I8,
        20 => VarType.Decimal,
        _ => VarType.Bstr,
    }, type);

    /// <summary>The widened DAO type of the arms' scalar types (excluding Binary/GUID/Decimal/DT2 handled above).</summary>
    private static int? Widen(List<int> types)
    {
        if (types.Distinct().Count() == 1)
        {
            return types[0] is 1 or 2 or 3 or 4 or 5 or 6 or 7 or 8 or 10 or 12 or 16 ? types[0] : null;
        }
        if (types.Any(static t => t == 12))
        {
            return types.All(static t => t is 1 or 2 or 3 or 4 or 5 or 6 or 7 or 8 or 10 or 12 or 16) ? 12 : null;
        }
        if (types.Any(static t => t is 10 or 8))
        {
            // u06, u08..u12, u66, u67: Date or Text with any numeric/YesNo/BigInt widens to Text (10).
            return types.All(static t => t is 1 or 2 or 3 or 4 or 5 or 6 or 7 or 8 or 10 or 16) ? 10 : null;
        }
        if (types.Any(static t => t == 6))
        {
            // u01..u03 (Single + Bool/Byte/Int -> Single 6); u04..u05, u07, u63 (Single + Long/Currency/Double/BigInt -> Double 7).
            if (types.All(static t => t is 1 or 2 or 3 or 6))
            {
                return 6;
            }
            return types.All(static t => t is 1 or 2 or 3 or 4 or 5 or 6 or 7 or 16) ? 7 : null;
        }
        if (types.Any(static t => t == 16))
        {
            // u60..u62, u65 (BigInt + Byte/Int/Long/Bool -> BigInt 16); u63..u64, r-fix-expr-sql (BigInt + Single/Currency/Double -> Double 7).
            if (types.All(static t => t is 1 or 2 or 3 or 4 or 16))
            {
                return 16;
            }
            return types.All(static t => t is 1 or 2 or 3 or 4 or 5 or 6 or 7 or 16) ? 7 : null;
        }
        int rank = -1;
        foreach (int t in types)
        {
            int r = t switch { 2 => 0, 1 or 3 => 1, 4 => 2, 5 => 3, 7 => 4, _ => -2 };
            if (r == -2)
            {
                return null;
            }
            rank = Math.Max(rank, r);
        }
        return rank switch { 0 => 2, 1 => 3, 2 => 4, 3 => 5, _ => 7 };
    }
}

/// <summary>The scope of a union's output (II-11 §15): its columns by the first arm's names, as slots of the union row.</summary>
internal sealed class UnionScope(List<ResultColumn> first, IReadOnlyList<SourceSlot> firstSources, UnionConversion[] conversions) : ExpressionSchema
{
    public override SlotBinding? Substitute(SyntaxNode node)
    {
        if (node.Kind != SyntaxKind.Name || node.Text is not { } text)
        {
            return null;
        }
        int i = first.FindIndex(c => string.Equals(c.Name, text, StringComparison.OrdinalIgnoreCase));
        if (i < 0)
        {
            int dot = text.LastIndexOf('.');
            if (dot > 0)
            {
                // r-def-expr-sql/sql-nonstandard-clauses-select call 336: SELECT ID FROM Dm UNION SELECT ID FROM One ORDER BY Dm.ID succeeds.
                // r-sql-13b/union-order-by-forms call 75: SELECT a AS v FROM JA UNION ... ORDER BY JA.a fails 3351 because 'a' is aliased to 'v'.
                string qual = text[..dot], col = text[(dot + 1)..];
                int srcIdx = -1;
                for (int s = 0; s < firstSources.Count; s++)
                {
                    if (string.Equals(firstSources[s].ScopeName, qual, StringComparison.OrdinalIgnoreCase))
                    {
                        srcIdx = s;
                        break;
                    }
                }
                if (srcIdx >= 0)
                {
                    i = first.FindIndex(c => string.Equals(c.Name, col, StringComparison.OrdinalIgnoreCase) && c.SourceColumn?.SourceIndex == srcIdx);
                }
            }
        }
        if (i < 0)
        {
            return null;
        }
        UnionConversion conv = conversions[i];
        bool isGuid = conv.DaoType == 15;
        return new SlotBinding(
            i,
            conv.Target,
            conv.DaoType == 1 ? StaticType.Boolean : StaticType.Value,
            OperandOrigin.Derived,
            IsExtendedDateTime: conv.DaoType == 26,
            IsGuid: isGuid,
            AllowBareBinary: conv.DaoType is 9 or 11,
            AllowBareGuid: isGuid);
    }

    public override ColumnBinding? Resolve(string name, out ExpressionFailure? failure)
    {
        // r-sql-13b/union-order-by-forms calls 15, 25, 35, 75: ORDER BY naming a field not in the first arm's output fails 3351.
        failure = ExpressionFailure.Ace(ExpressionPhase.Bind, 3351,
            $"The ORDER BY expression ({name}) includes fields that are not selected by the query. Only those fields requested in the first query can be included in an ORDER BY expression.");
        return null;
    }
}
