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
    byte? TopLevelUnionAllDecimalScale = null);

/// <summary>
/// The output type of a union column (qualified.md R-SQL-1 SQL-UNION-01..04 and the Null-first follow-up;
/// r-sql-1/union-types, r-sql-13b/union-all-numeric-ladder, r-q-expr-sql/union-null-first). The numeric types widen
/// along Yes/No and Byte, Integer, Long, Currency, Double (Yes/No with Byte is Integer, Long with Currency is Currency,
/// Currency with Double is Double); Single with Long or Double is Double; any number, Yes/No or date with Text is Text
/// (255), with Memo Memo; a date with Double is Text. A Null literal in a later arm leaves the type (in a pure distinct
/// UNION over Yes/No, ACE coerces Null to False: r-q-expr-sql/union-null-first rs17; mixed UNION/UNION ALL stays named);
/// a Null first arm of UNION ALL takes the later arms' type
/// (Field.Size 510), of a distinct UNION over Text arms Text. Named: a Null first arm of a distinct UNION over other types (Text of the values' raw bytes, in an order not identified), pairs no record
/// shows (Single with Byte, Integer, Currency or Yes/No; a date with other numbers; Decimal, GUID, binary and BigInt),
/// and an arm whose column type is not identified.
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
        bool hasCsngArm = false;
        for (int a = 0; a < arms.Count; a++)
        {
            ResultColumn c = arms[a].ColumnList[column];
            if (c.Root is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Null })
            {
                nullFirst |= a == 0;
                hasNull = true;
                continue;
            }
            // r-sql-13b/union-dedup-cross-type #45, #135: CSng(...) has FieldType 7 (Double) with TypeRule NotModelled
            // on standalone SELECT (StaticFieldTypeTests), while UNION widens CSng(...) with CDbl(...) to Double (7, Size 8).
            bool csngArm = c.TypeRule == ColumnTypeRule.NotModelled
                && c.Origin == ColumnOrigin.Expression
                && c.FieldType == 7
                && c.Root is { Kind: SyntaxKind.Call, Text: { } fn }
                && fn.Equals("CSng", StringComparison.OrdinalIgnoreCase);
            if ((!csngArm && c.TypeRule != ColumnTypeRule.Bound) || c.FieldType is not int t)
            {
                return Open($"arm {a + 1}'s column {column + 1} has no identified static type ({c.TypeOpen})");
            }
            hasCsngArm |= csngArm;
            types.Add(t);
        }
        if (hasCsngArm && (hasNull || !types.All(static t => t == 7)))
        {
            return Open("CSng(...) UNION arm paired with a non-Double arm is not recorded");
        }
        if (types.Count == 0)
        {
            if (armAll.Any(all => all) && armAll.Any(all => !all))
            {
                return Open("every arm's column is the Null literal under mixed UNION and UNION ALL");
            }
            // evidence/r-q76-lab-ready-gate/union-null-param-and-insert-note-coercion calls 31-42:
            // all-Null UNION ALL has Type 9 (dbBinary), Size 510, and all-Null distinct UNION deduplicates to 1 Null row.
            conversion = new UnionConversion(VarType.Array | VarType.UI1, 9);
            size = 510;
            return null;
        }
        if (!hasNull && types.All(static t => t is 5 or 20) && types.Contains(5) && types.Contains(20))
        {
            // r-fix-expr-sql/union-types-decimal (#7, #25, #43, #61) and r-fix-expr-sql/eq-decimal-bigint-groups (#76, #94):
            // Currency (5) + DECIMAL(18, 4) (20) takes the first arm's type: Currency first -> Type 5 Size 8;
            // DECIMAL(18, 4) first -> Type 20 Size 16 (Precision 22, Scale 4; distinct UNION & derived GROUP BY keep scale 4,
            // while top-level UNION ALL rescales values to scale 10). Other Decimal precisions/scales stay refused.
            bool allRecorded18Scale4 = true;
            for (int a = 0; a < arms.Count; a++)
            {
                ResultColumn c = arms[a].ColumnList[column];
                if (c.FieldType != 20)
                {
                    continue;
                }
                byte? prec = c.DecimalPrecision ?? c.SourceColumn?.Column.NumericPrecision;
                byte? scale = c.DecimalScale ?? c.SourceColumn?.Column.NumericScale;
                if (prec != 18 || scale != 4)
                {
                    allRecorded18Scale4 = false;
                    break;
                }
            }
            if (!allRecorded18Scale4)
            {
                return Open("Decimal + Currency UNION over a Decimal column other than DECIMAL(18,4): scale rule is not recorded");
            }
            if (types[0] == 5)
            {
                conversion = Of(5);
                size = 8;
                return null;
            }
            conversion = new UnionConversion(VarType.Decimal, 20, DecimalPrecision: 22, DecimalScale: 4, TopLevelUnionAllDecimalScale: 10);
            size = 16;
            return null;
        }
        if (!hasNull && armAll.All(static all => all) && types.All(static t => t is 7 or 16) && types.Contains(7) && types.Contains(16))
        {
            // r-fix-expr-sql/eq-decimal-bigint-groups (#112, #130): BigInt (16) UNION ALL Double (7) in either order widens to Double (7, Size 8).
            conversion = Of(7);
            size = 8;
            return null;
        }
        if (hasNull && !nullFirst && armAll.All(static all => all) && types.All(static t => t == 26))
        {
            // evidence/r-q104-ready-gate/dao-recordcount-fetchfailure-and-fieldtype-edges-accdb-mdb (db321fee93.a1 call 375):
            // SELECT ID, D2 FROM FT WHERE ID = 1 UNION ALL SELECT 99, Null FROM FT WHERE ID = 1 fails ACE 3464.
            return SqlFailure.Ace(SqlPhase.Bind, 3464, SqlMessages.DataTypeMismatch);
        }
        if (hasNull
            && types.Distinct().Count() == 1
            && types[0] is 9 or 15 or 16 or 20
            && (armAll.All(static all => all) || (!nullFirst && armAll.All(static all => !all))))
        {
            // evidence/r-q104-ready-gate/dao-recordcount-fetchfailure-and-fieldtype-edges-accdb-mdb (db321fee93.a1 calls 301-412):
            // Pure UNION [ALL] with Null arm over GUID (15, Size 16), Binary/VarBinary (9, Size column-width),
            // DECIMAL(18,4) (20, Size 16 or 510 when Null-first UNION ALL; top-level UNION ALL scale 10, distinct UNION scale 4),
            // and BigInt (16, Size 8 or 510 when Null-first UNION ALL). Null-first distinct UNION stays refused by name.
            int singleType = types[0];
            if (singleType == 15)
            {
                conversion = Of(15);
                size = 16;
                return null;
            }
            if (singleType == 9)
            {
                int? commonBinSize = null;
                bool binSizesOk = true;
                for (int a = 0; a < arms.Count; a++)
                {
                    ResultColumn c = arms[a].ColumnList[column];
                    if (c.Root is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Null })
                    {
                        continue;
                    }
                    if (c.Size is not int s || s <= 0 || (commonBinSize is not null && commonBinSize != s))
                    {
                        binSizesOk = false;
                        break;
                    }
                    commonBinSize = s;
                }
                if (binSizesOk && commonBinSize is int binSize)
                {
                    conversion = Of(9);
                    size = binSize;
                    return null;
                }
                return Open("Binary/VarBinary UNION with Null arm of unrecorded or differing Field.Size");
            }
            if (singleType == 20)
            {
                bool all18Scale4 = true;
                for (int a = 0; a < arms.Count; a++)
                {
                    ResultColumn c = arms[a].ColumnList[column];
                    if (c.Root is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Null })
                    {
                        continue;
                    }
                    byte? prec = c.DecimalPrecision ?? c.SourceColumn?.Column.NumericPrecision;
                    byte? scale = c.DecimalScale ?? c.SourceColumn?.Column.NumericScale;
                    if (prec != 18 || scale != 4)
                    {
                        all18Scale4 = false;
                        break;
                    }
                }
                if (!all18Scale4)
                {
                    return Open("Decimal UNION with Null arm over a Decimal column other than DECIMAL(18,4): scale rule is not recorded");
                }
                conversion = new UnionConversion(VarType.Decimal, 20, DecimalPrecision: 18, DecimalScale: 4, TopLevelUnionAllDecimalScale: 10);
                size = nullFirst ? 510 : 16;
                return null;
            }
            if (singleType == 16)
            {
                conversion = Of(16);
                size = nullFirst ? 510 : 8;
                return null;
            }
        }
        if (Widen(types) is not int type)
        {
            return Open($"arms of DAO types {string.Join(", ", types.Distinct())}: no record shows their union type");
        }
        if (nullFirst)
        {
            if (armAll.All(all => all))
            {
                // r-q-expr-sql/union-null-first (79a485d401.a1: Yes/No 1, Long 4, Currency 5, Double 7, Date 8 -> 510; Text 10 -> 255)
                // and r-q76-lab-ready-gate/union-null-param-and-insert-note-coercion (b14a7ad016.a1: Text 10 -> 255):
                // other types (Byte, Integer, Single, Memo) are not recorded for Null-first UNION ALL Size.
                if (type is 1 or 4 or 5 or 7 or 8 or 10)
                {
                    conversion = Of(type);
                    size = type == 10 ? 255 : 510;
                    return null;
                }
                return Open($"a Null first arm of UNION ALL over DAO type {type}: Field.Size is not recorded");
            }
            if (armAll.Any(all => all))
            {
                return Open("a Null first arm under mixed UNION and UNION ALL");
            }
            if (type == 10)
            {
                conversion = Of(10);
                size = 255;
                return null;
            }
            if (type is 1 or 4 or 5 or 7 or 8 && types.All(t => t == type))
            {
                // r-sql-1/union-binding (968666d2bf.a1 ub3 #26-30: Long), r-sql-1/union-types & union-types-mdb
                // (319d8d2279.a1 & 63df53cfcd.a1 ut8 #76-80: Currency), and r-q-expr-sql/union-null-first (79a485d401.a1
                // #7-15 Long, #52-60 Double, #97-105 Date, #142-150 Currency, #232-240 Yes/No):
                // a Null-literal first arm of a pure distinct UNION over Yes/No, Long, Currency, Double or Date publishes
                // Field.Type 10 (Text), Field.Size 255, deduplicates/orders on the typed value (with Yes/No Null -> False),
                // and outputs each surviving non-Null value's raw little-endian bytes interpreted as UTF-16 code units.
                UnionConversion typed = Of(type);
                conversion = new UnionConversion(typed.Target, DaoType: 10, NullToFalse: type == 1, RawBytesSource: typed.Target);
                size = 255;
                return null;
            }
            return Open($"a Null first arm of a distinct UNION over DAO type {type}: Text of raw bytes is not recorded");
        }
        if (hasNull && type == 1 && armAll.Any(all => !all))
        {
            if (armAll.Any(all => all))
            {
                return Open("a Null literal in a later arm of a mixed UNION / UNION ALL over Yes/No");
            }
            // r-q-expr-sql/union-null-first rs17 (calls 262-270: SELECT y AS v FROM Ut UNION SELECT Null FROM One):
            // a distinct Yes/No UNION with a later Null literal arm coerces Null to False (VT_BOOL 0), Field.Type 1, Size 1.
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
            5 or 7 or 8 => 8,
            10 when types.Any(t => t != 10) => 255,
            10 when arms.All(a => a.ColumnList[column].Size is 255 or null) && arms.Any(a => a.ColumnList[column].Size is 255) => 255,
            // r-sql-13b/union-dedup-cross-type #75, #85, #95: all-expression Text/Null UNIONs report Field.Size 255.
            10 when arms.All(a => a.ColumnList[column].Size is null && a.ColumnList[column].Origin == ColumnOrigin.Expression) => 255,
            // r-sql-1/union-binding (968666d2bf.a1 #58[1].2, #68[1].2, #78[1].2), r-sql-1/union-types & union-types-mdb
            // (319d8d2279.a1 & 63df53cfcd.a1 #48[0].2), and r-q-expr-sql/union-null-first (79a485d401.a1 #223[0].2):
            // pure distinct UNION over Text arms reports Field.Size 255 (stored Text UNION ALL Text < 255 stays null).
            10 when armAll.All(static all => !all) => 255,
            // r-sql-13b/union-all-numeric-ladder #267 (yn -> 1), #277 (l -> 4) and r-sql-1/union-types, union-types-mdb #499
            // (TEXT(60) t -> 120 UTF-16 bytes): pure UNION ALL widened to Memo reports the first arm's raw byte width.
            // r-sql-1/union-types, union-types-mdb #370 (t UNION m -> 0): pure distinct UNION widened to Memo reports 0.
            12 when armAll.All(static all => all) && arms[0].ColumnList[column].FieldType is 1 or 4 && arms[0].ColumnList[column].Size is int firstFixedSize => firstFixedSize,
            12 when armAll.All(static all => all) && arms[0].ColumnList[column].FieldType == 10 && arms[0].ColumnList[column].Size is int firstTextChars and > 0 => firstTextChars * 2,
            12 when armAll.All(static all => !all) && arms[0].ColumnList[column].FieldType == 10 => 0,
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
        15 => VarType.Bstr,
        16 => VarType.I8,
        20 => VarType.Decimal,
        _ => VarType.Bstr,
    }, type);

    /// <summary>The widened DAO type of the arms' types, or null where no record shows it.</summary>
    private static int? Widen(List<int> types)
    {
        if (types.Distinct().Count() == 1)
        {
            return types[0] is 1 or 2 or 3 or 4 or 5 or 6 or 7 or 8 or 10 or 12 ? types[0] : null;
        }
        if (types.Any(t => t == 12))
        {
            return types.All(t => t is 1 or 2 or 3 or 4 or 5 or 6 or 7 or 8 or 10 or 12) ? 12 : null;
        }
        if (types.Any(t => t == 10))
        {
            return types.All(t => t is 1 or 2 or 3 or 4 or 5 or 6 or 7 or 8 or 10) ? 10 : null;
        }
        if (types.Any(t => t == 8))
        {
            // r-sql-1/union-types (Date + Double -> Text 10), r-sql-13b/union-dedup-cross-type #105 (Date + Long -> Text 10, Size 255),
            // and evidence/r-q100-ready-gate/sql-mixed-order-subquery-and-distinct-memo-accdb (d1cd977115.a1 calls 125-133 mo7:
            // Long + Date + Decimal -> Text 10, Size 255).
            return types.All(t => t is 4 or 7 or 8 or 20) ? 10 : null;
        }
        if (types.Any(t => t == 6))
        {
            return types.All(t => t is 4 or 6 or 7) ? 7 : null;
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
