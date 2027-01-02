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
    internal enum OperandKind : byte
    {
        Unknown,
        BooleanLiteral,
        YesNo,
        Byte,
        CByte,
        Integer,
        LongLiteral,
        Long,
        BigInt,
        Currency,
        Single,
        Double,
        Date,
        Text,
        Memo,
        DecimalLiteral,
        StoredDecimal,
        Guid,
        Binary,
        LongBinary,
        DateTime2,
        UndeclaredParameter,
    }

    /// <summary>
    /// Static operand classification and DAO Field.Type of a computed expression. <see cref="InnerMatchesDao"/> is false when
    /// the static DAO Field.Type is decided by retained evidence but the scalar evaluator's inner VarType can differ from the
    /// DAO Field.Value VarType (e.g. CSng returns VT_R4 while DAO Field.Type is 7; Byte+Byte returns VT_UI1/VT_I2 while DAO
    /// Field.Type is 4).
    /// </summary>
    internal readonly record struct StaticTypeResult(
        OperandKind Kind,
        int? FieldType,
        bool InnerMatchesDao,
        long? LiteralLong = null,
        byte? DecimalPrecision = null,
        byte? DecimalScale = null)
    {
        public static StaticTypeResult Unknown => default;
    }

    internal static byte EffectiveType(ColumnDescriptor c) => c.CalculatedResultType ?? c.TypeCode;

    internal static VarType DeclaredVarTypeOfColumn(ColumnDescriptor c) => EffectiveType(c) switch
    {
        NativeTypes.Boolean => VarType.Bool,
        NativeTypes.Byte => VarType.UI1,
        NativeTypes.Integer => VarType.I2,
        NativeTypes.Long => VarType.I4,
        NativeTypes.BigInt => VarType.I8,
        NativeTypes.Currency => VarType.Currency,
        NativeTypes.Single => VarType.R4,
        NativeTypes.Double => VarType.R8,
        NativeTypes.DateTime => VarType.Date,
        NativeTypes.Numeric => VarType.Decimal,
        NativeTypes.ExtendedDateTime => VarType.Array | VarType.UI1,
        _ => VarType.Bstr,
    };

    internal static VarType DeclaredVarTypeOfFieldType(int? fieldType) => fieldType switch
    {
        1 => VarType.Bool,
        2 => VarType.UI1,
        3 => VarType.I2,
        4 => VarType.I4,
        5 => VarType.Currency,
        6 => VarType.R4,
        7 => VarType.R8,
        8 => VarType.Date,
        9 or 11 or 26 => VarType.Array | VarType.UI1,
        16 => VarType.I8,
        20 => VarType.Decimal,
        _ => VarType.Bstr,
    };

    private sealed partial class Binder
    {
        private void Stored(ResultColumn column, ColumnBinding field)
        {
            SourceSlot slot = bound.SourceList[field.Source];
            int? type = ColumnFacts.DaoType(field.Column);
            if (field.Column.TypeCode == NativeTypes.Complex)
            {
                IReadOnlyList<ComplexColumnInfo>? complexCols = database.ComplexColumns(slot.TableName, slot.Table, out _);
                ComplexColumnInfo? info = complexCols?.FirstOrDefault(c => string.Equals(c.ColumnName, field.Column.Name, StringComparison.OrdinalIgnoreCase));
                type = info?.DaoComplexType;
            }
            column.Origin = ColumnOrigin.BaseColumn;
            column.SourceColumn = new ColumnSource(field.Source, slot.TableName, slot.Table, field.Column);
            column.TypeRule = type is null ? ColumnTypeRule.NotModelled : ColumnTypeRule.Bound;
            column.FieldType = type;
            column.TypeOpen = type is null ? "NotModelled.FieldType" : null;
            column.Size = ColumnFacts.Size(field.Column);
            column.SourceTable = slot.TableName;
            column.SourceField = field.Column.Name;
        }

        /// <summary>
        /// A computed column (qualified.md "the DAO Field.Type of a projected column"): 9 for the Null literal and an operator
        /// with a Null-literal operand; static types decided by retained evidence records; any other combination stays named.
        /// SourceTable and SourceField follow CUR-PROV and retained metadata records: "" for aggregates, DISTINCT computed
        /// columns, and column-free expressions; the single referenced column's table/name for ungrouped single-column
        /// expressions; null (named) for multi-column, parameter/slot-bearing, or grouped expressions.
        /// </summary>
        private void Computed(ResultColumn column, SyntaxNode root, GroupScope? group = null)
        {
            // r-expr-1b/cmp-between-in, r-expr-1/pat-06-null-and-operand-order: constant Between/Like with a Null literal
            // operand fold to 9 at open; field-bearing Between/Like stay bound Integer (3, Size 2)
            // (r-sql-13b/between-null-mixed-types #167[4].1, r-sql-13b/like-null-pattern-edges #97[3].1);
            // In stays 3 (Null In (1, 2) is 3 with a Null value).
            bool nullOperator = root is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Null }
                || ((root.Kind is SyntaxKind.Unary or SyntaxKind.Binary
                        || (root.Kind is SyntaxKind.Like or SyntaxKind.Between && column.Program.IsConstant))
                    && (IsNullLiteral(root.Left) || IsNullLiteral(root.Right) || root.Items.Any(IsNullLiteral)));
            StaticTypeResult result = StaticTypeOf(root, group);
            int? type = result.FieldType;
            bool undeclaredParamSubtract = !nullOperator
                && type is null
                && root is { Kind: SyntaxKind.Binary, Operation: ScalarOperation.Subtract }
                && OperandOf(root.Left!, group).Kind == OperandKind.UndeclaredParameter
                && OperandOf(root.Right!, group).Kind == OperandKind.UndeclaredParameter;
            column.TypeRule = nullOperator ? ColumnTypeRule.NullAtOpen
                : undeclaredParamSubtract ? ColumnTypeRule.DoubleAtOpen
                : type is not null && result.InnerMatchesDao ? ColumnTypeRule.Bound
                : ColumnTypeRule.NotModelled;
            column.FieldType = nullOperator ? null : type;
            // r-sql-13b/sub-exists-vs-in-null #57[1].2 vs #67[1].2: bare/parenthesized EXISTS(...) reports Field.Type 3,
            // Field.Size 4, while NOT EXISTS(...) reports Field.Type 3, Field.Size 2.
            if (root.Kind == SyntaxKind.Exists && column.TypeRule == ColumnTypeRule.Bound)
            {
                column.Size = 4;
            }
            if (root is { Kind: SyntaxKind.Call, Text: { } domFn } && IsDomainFunctionName(domFn))
            {
                column.IsDomainFunctionCall = true;
            }
            if (root is { Kind: SyntaxKind.Call, Text: { } iifFn, Items.Count: 3 }
                && iifFn.Equals("IIf", StringComparison.OrdinalIgnoreCase))
            {
                if (IsNullLiteral(root.Items[1])
                    && IsNullLiteral(root.Items[2])
                    && ((column.ConditionalPlan is { Condition.IsConstant: true }) || column.Program.IsConstant))
                {
                    column.IsAllNullIIf = true;
                }
                // evidence/r-q104-ready-gate/dao-recordcount-fetchfailure-and-fieldtype-edges-accdb-mdb (db321fee93.a1 calls 201-299, 554-588):
                // IIf GUID projection reports Field.Type 15, Field.Size 16; IIf(cond, D2, Null) reports (26, 42) with truncated subseconds.
                if (type == 15)
                {
                    column.Size = 16;
                }
                else if (type == 26 && result.Kind == OperandKind.DateTime2)
                {
                    column.IsExtendedDateTimeIIf = true;
                }
            }
            // qualified.md: 1 <> Null, False And Null, True Or Null, False Imp Null and Null Imp True are 3 (r-expr-1/d-logical-bitwise),
            // 7 & Null is 10 (the other operators' non-Null case is not recorded).
            column.NonNullType = nullOperator && root is { Kind: SyntaxKind.Binary, Operation: ScalarOperation.NotEqual or ScalarOperation.And or ScalarOperation.Or or ScalarOperation.Imp or ScalarOperation.Concatenate } ? type : null;
            column.TypeOpen = column.TypeRule == ColumnTypeRule.Bound ? null : "NotModelled.ExpressionFieldType";
            bool isAggregate = root.Kind == SyntaxKind.Call && AggregateOf(root) is not null;
            column.Origin = isAggregate ? ColumnOrigin.Aggregate : ColumnOrigin.Expression;
            if (!isAggregate && (type == 20 || root is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number, Value.Vt: (ushort)VarType.Decimal }))
            {
                AssignStaticDecimalMetadata(column, root, result);
            }
            if (isAggregate)
            {
                column.SourceTable = "";
                column.SourceField = "";
            }
            else if (group is null && column.ConditionalPlan is { } cp)
            {
                if (bound.Predicate == SelectPredicate.Distinct)
                {
                    column.SourceTable = "";
                    column.SourceField = "";
                }
                else
                {
                    AssignExpressionSourceOrigin(column, cp);
                }
            }
            else if (group is null)
            {
                if (bound.Predicate == SelectPredicate.Distinct || column.Program.IsConstant || column.Program.UsesSubqueries)
                {
                    // r-sql-1/eq-distinct-text, eq-distinct-error: DISTINCT computed columns have ""/"".
                    // r-fix-cursor-dao/field-metadata-rw, r-def-cursor-dao/query-field-metadata-expressions:
                    // column-free expressions (literals, Now(), Null, etc.) have ""/"".
                    // r-sql-1/sub-in-quantified: expressions containing a subquery (e.g. id IN (SELECT ...)) have ""/"".
                    column.SourceTable = "";
                    column.SourceField = "";
                }
                else if (!column.Program.UsesSlots && !column.Program.UsesDomainFunctions && column.Program.Fields.Count > 0)
                {
                    // r-fix-cursor-dao/field-metadata-rw, r-def-cursor-dao/query-field-metadata-expressions,
                    // r-sql-1/b-output-names, r-q120-dao-field-info-and-querydef-fields/field-info-expr-agg-join-{accdb,mdb},
                    // field-info-base-{accdb,mdb}, qdf-transform-projections-{accdb,mdb}:
                    // single-column expression carries SourceTable and SourceField; multi-column same-table expression
                    // carries SourceTable and SourceField = "" (DataUpdatable stays False via Origin == Expression).
                    AssignFieldsSourceOrigin(column, column.Program.Fields);
                }
            }
        }

        private void AssignFieldsSourceOrigin(ResultColumn column, IReadOnlyList<ColumnBinding> fields)
        {
            if (fields.Count == 0)
            {
                return;
            }
            ColumnBinding first = fields[0];
            if (bound.SourceList[first.Source].Subquery is not null)
            {
                return;
            }
            bool singleColumn = true;
            bool singleTable = true;
            for (int i = 1; i < fields.Count; i++)
            {
                ColumnBinding other = fields[i];
                if (other.Source != first.Source)
                {
                    singleTable = false;
                    singleColumn = false;
                    break;
                }
                if (other.Column.PhysicalNumber != first.Column.PhysicalNumber)
                {
                    singleColumn = false;
                }
            }
            if (singleColumn)
            {
                column.SourceTable = bound.SourceList[first.Source].TableName;
                column.SourceField = first.Column.Name;
            }
            else if (singleTable)
            {
                column.SameTableMultiColumnSourceTable = bound.SourceList[first.Source].TableName;
            }
        }

        private void AssignExpressionSourceOrigin(ResultColumn column, IIfProjectionPlan plan)
        {
            List<ColumnBinding> all = [];
            static bool Collect(ExpressionProgram? expr, List<ColumnBinding> dest)
            {
                if (expr is null)
                {
                    return true;
                }
                if (expr.UsesSlots || expr.UsesDomainFunctions || expr.UsesSubqueries)
                {
                    return false;
                }
                for (int i = 0; i < expr.Fields.Count; i++)
                {
                    dest.Add(expr.Fields[i]);
                }
                return true;
            }
            if (!Collect(plan.Condition, all)
                || !Collect(plan.IsNullTarget, all)
                || !Collect(plan.TrueBranch, all)
                || !Collect(plan.FalseBranch, all))
            {
                return;
            }
            if (all.Count == 0)
            {
                column.SourceTable = "";
                column.SourceField = "";
                return;
            }
            AssignFieldsSourceOrigin(column, all);
        }

        /// <summary>
        /// A bare parameter column (r-sql-13b/params-declared-type-names, params-values-other: <c>SELECT pX AS v</c> has the
        /// declared Field.Type and Field.Size). A Bit parameter stores VT_I2 on Parameter.Value and projects VT_BOOL (or VT_NULL)
        /// on Field.Value with Field.Type = 1 and Field.Size = 1; SourceTable/SourceField stay null (unrecorded).
        /// </summary>
        private static void Parameter(ResultColumn column, QueryParameter p)
        {
            column.Origin = ColumnOrigin.Parameter;
            column.FieldType = p.FieldType;
            column.Size = !p.Declared ? 0 : ParameterSize(p.FieldType);
            column.TypeRule = p.FieldType is null ? ColumnTypeRule.NotModelled : ColumnTypeRule.Bound;
            column.TypeOpen = p.FieldType is null ? "NotModelled.ParameterFieldType" : null;
            if (!p.Declared)
            {
                // r-sql-1/b-name-resolution (#94: SELECT nosuch FROM L with parameter value "2"):
                // an implicit (undeclared) bare parameter column has Size = 0, SourceTable = "", SourceField = ""
                // (its Field.Type is resolved at open from the bound value: 0 on Null, 10 on VT_BSTR, SelectCursor:2046).
                column.SourceTable = "";
                column.SourceField = "";
            }
        }

        /// <summary>
        /// Field.Size of a bare declared parameter column by DAO Field.Type
        /// (r-sql-13b/params-declared-type-names #13..#241, r-sql-13b/params-values-other #20..#260).
        /// </summary>
        private static int? ParameterSize(int? fieldType) => fieldType switch
        {
            0 => 0,   // Value
            1 => 1,   // Bit
            2 => 1,   // Byte
            3 => 2,   // Short
            4 => 4,   // Long
            5 => 8,   // Currency
            6 => 4,   // IEEESingle
            7 => 8,   // IEEEDouble
            8 => 8,   // DateTime
            9 => 0,   // Binary
            10 => 0,  // Text
            11 => 4,  // LongBinary
            12 => 4,  // LongText
            15 => 16, // Guid
            16 => 8,  // BigInt (r-q47-bigint-expr-edges/bi-params-dao-querydef-accdb)
            26 => 42, // DateTime2
            _ => null,
        };

        /// <summary>
        /// The static Field.Type of the computed forms the records decide (qualified.md "the DAO Field.Type of a projected
        /// column"; r-expr-1/a-null-empty-error-literals, d-logical-bitwise, b-plus-versus-concat; r-wire/expr-literal-tags;
        /// r-expr-1b/meta-conversion-field-types, meta-text-function-field-types, meta-memo-functions; r-ado-1b/fields-meta-expressions;
        /// r-q47-bigint-expr-edges/meta-*; r-sql-1/b-output-names; plus arithmetic operators and decided functions).
        /// Forms and operand-type combinations not decided by retained evidence return a null FieldType so they stay named
        /// (<c>NotModelled.ExpressionFieldType</c>).
        /// </summary>
        private StaticTypeResult StaticTypeOf(SyntaxNode root, GroupScope? group) => root switch
        {
            { Kind: SyntaxKind.Literal } => StaticLiteral(root),
            {
                Kind: SyntaxKind.Binary, Operation: ScalarOperation.Equal or ScalarOperation.NotEqual or ScalarOperation.Less or ScalarOperation.LessOrEqual
                or ScalarOperation.Greater or ScalarOperation.GreaterOrEqual or ScalarOperation.And
                or ScalarOperation.Or or ScalarOperation.Xor or ScalarOperation.Eqv or ScalarOperation.Imp
            } => new(OperandKind.Integer, 3, true),
            { Kind: SyntaxKind.Unary, Operation: ScalarOperation.Not } => new(OperandKind.Integer, 3, true),
            {
                Kind: SyntaxKind.Like or SyntaxKind.IsNull or SyntaxKind.In or SyntaxKind.Between
                or SyntaxKind.Exists or SyntaxKind.InSubquery or SyntaxKind.QuantifiedComparison
            } => new(OperandKind.Integer, 3, true),
            { Kind: SyntaxKind.Binary, Operation: ScalarOperation.Concatenate } => new(OperandKind.Text, 10, true),
            { Kind: SyntaxKind.Call } => StaticCall(root, group),
            { Kind: SyntaxKind.Unary, Operation: ScalarOperation.Negate } => StaticNegate(root, group),
            {
                Kind: SyntaxKind.Binary, Operation: ScalarOperation.Add or ScalarOperation.Subtract or ScalarOperation.Multiply
                or ScalarOperation.Divide or ScalarOperation.IntegerDivide or ScalarOperation.Modulo or ScalarOperation.Power
            } => StaticArithmetic(root, group),
            { Kind: SyntaxKind.Subquery } => StaticSubquery(root),
            _ => StaticTypeResult.Unknown,
        };

        /// <summary>
        /// Static Field.Type of a scalar subquery operand (r-sql-13b/sub-correlated-select-list #107[1].1:
        /// <c>(SELECT Count(*) FROM JB) + 1</c> is Long 4, Size 4). Only inner Long (4) is recorded as an
        /// outer-expression operand; other inner types stay <see cref="StaticTypeResult.Unknown"/>.
        /// </summary>
        private StaticTypeResult StaticSubquery(SyntaxNode node)
        {
            BoundSubquery? sub = bound.Subqueries.Find(s => s.Kind == SubqueryKind.Scalar && s.Site == node.Offset);
            if (sub is null || sub.Plan.Columns.Count != 1)
            {
                return StaticTypeResult.Unknown;
            }
            ResultColumn inner = sub.Plan.Columns[0];
            if (inner.TypeRule != ColumnTypeRule.Bound || inner.FieldType != 4)
            {
                return StaticTypeResult.Unknown;
            }
            return new(OperandKind.Long, 4, true);
        }

        /// <summary>
        /// Static Field.Type of bare non-Null literals (r-wire/expr-literal-tags #6..#260, r-expr-1b/meta-conversion-field-types,
        /// r-ado-1b/fields-meta-expressions e13..e17). Null literals stay on the NullAtOpen lane (Field.Type 9).
        /// </summary>
        private static StaticTypeResult StaticLiteral(SyntaxNode node) => node.Literal switch
        {
            // r-wire/expr-literal-tags (#248/#254/#259/#265 True/False) and
            // evidence/r-q82-ready-gate/yes-no-on-off-boolean-literals-accdb (ffb0ab8a4c.a1 calls 29, 31, 35, 37 Yes/No/On/Off/True/False):
            // DAO Field.Type 3 (dbInteger, Size 2), VarType = 2 (VT_I2), Field.Value VT_I2 -1/0.
            LiteralKind.Boolean => new(OperandKind.BooleanLiteral, 3, true),
            LiteralKind.Date => new(OperandKind.Date, 8, true),
            LiteralKind.Text => new(OperandKind.Text, 10, true),
            // evidence/r-q86-ready-gate/multi-dot-numeric-and-float-decimal-compare-accdb (753b8196ea.a1 calls 13..37)
            // and evidence/r-def-expr-sql/expr-literals-numeric-suffix-radix (4cbddc6477.a1 call 140):
            // 3-segment multi-dot numeric literals evaluate as VT_I2 0 with DAO Field.Type 3 (dbInteger),
            // and 1.2.3 + 10 widens Integer + Long to Field.Type 4 (dbLong).
            LiteralKind.Number when node.Value.Vt == (ushort)VarType.I2 => new(OperandKind.Integer, 3, true),
            LiteralKind.Number when node.Value.Vt == (ushort)VarType.I4 => new(OperandKind.LongLiteral, 4, true, node.Value.Int64),
            LiteralKind.Number when node.Value.Vt == (ushort)VarType.R8 => new(OperandKind.Double, 7, true),
            LiteralKind.Number when node.Value.Vt == (ushort)VarType.Decimal => new(OperandKind.DecimalLiteral, 20, true),
            // evidence/r-def-expr-sql/expr-literals-numeric-suffix-radix (4cbddc6477.a1 calls 288[0].1[0].1, 295[0].1[0].1):
            // 0xFF and 0x10 byte literals report DAO Field.Type 9 (dbBinary) with Field.Value VT_ARRAY|VT_UI1.
            // OperandKind stays Unknown so unrecorded compound expressions over byte literals remain NotModelled.ExpressionFieldType.
            LiteralKind.Bytes => new(OperandKind.Unknown, 9, true),
            _ => StaticTypeResult.Unknown,
        };

        private enum ConditionalKind : byte
        {
            IIf,
            Switch,
            Choose,
        }

        /// <summary>
        /// Static Field.Type of decided functions: IsNull, the C* conversion functions, InStr/InStrB/InStrRev, StrComp,
        /// all fixed-return string/date/format/math/financial/info functions whose Field.Type is recorded in evidence/
        /// (including r-q47-bigint-expr-edges/meta-* for $ string, Format/Format$, FormatNumber, Date*, and StrConv),
        /// Int/Fix for recorded operand kinds, and IIf/Switch/Choose for recorded value-arm combinations.
        /// </summary>
        private StaticTypeResult StaticCall(SyntaxNode root, GroupScope? group)
        {
            if (root.Text is not { } name)
            {
                return StaticTypeResult.Unknown;
            }
            int arity = root.Items.Count;
            if (name.Equals("IIf", StringComparison.OrdinalIgnoreCase) && arity is 2 or 3)
            {
                return StaticConditional(root, group, ConditionalKind.IIf);
            }
            if (name.Equals("Switch", StringComparison.OrdinalIgnoreCase) && arity >= 2 && (arity & 1) == 0)
            {
                return StaticConditional(root, group, ConditionalKind.Switch);
            }
            if (name.Equals("Choose", StringComparison.OrdinalIgnoreCase) && arity >= 2)
            {
                return StaticConditional(root, group, ConditionalKind.Choose);
            }
            if (arity == 0)
            {
                if (name.Equals("Date", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Now", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Time", StringComparison.OrdinalIgnoreCase))
                {
                    // r-expr-1b/meta-conversion-field-types (calls 157..162), r-expr-1b/info-result-vartype-text-date (calls 171..182),
                    // r-def-cursor-dao/query-field-metadata-expressions (call 5, 7[7].*), r-fix-cursor-dao/field-metadata-rw (call 22),
                    // r-ado-1b/fields-meta-expressions (calls 15..19, 32..36): Date()/Now()/Time() -> DAO Type 8 (Date), VT_DATE.
                    return new(OperandKind.Date, 8, true);
                }
                if (name.Equals("Rnd", StringComparison.OrdinalIgnoreCase))
                {
                    // r-expr-1b/meta-conversion-field-types (Rnd), r-expr-1/runtime-rnd-now (Rnd): 7 (Double); inner is VT_R4.
                    return new(OperandKind.Single, 7, false);
                }
                if (name.Equals("Timer", StringComparison.OrdinalIgnoreCase))
                {
                    // r-q72-polish-ready-gate/timer-find-ado-dao-defaults-accdb #19/#27/#36, r-wire/expr-clock-random #5/#10,
                    // r-expr-1b/info-result-vartype-text-date #184: DAO Field Type=7 (dbDouble), ADO Type=5 (adDouble); inner is VT_R4.
                    return new(OperandKind.Single, 7, false);
                }
                if (name.Equals("IMEStatus", StringComparison.OrdinalIgnoreCase))
                {
                    // r-expr-1b/sandbox-vba-library (#520/#526/#527): IMEStatus() is DAO Field.Type 4 (Long), VT_I4 0;
                    // inner VarType(IMEStatus()) is not recorded, so InnerMatchesDao stays false.
                    return new(OperandKind.Long, 4, false);
                }
                return StaticTypeResult.Unknown;
            }
            if (arity is >= 1 and <= 4 && (name.Equals("Format", StringComparison.OrdinalIgnoreCase) || name.Equals("Format$", StringComparison.OrdinalIgnoreCase)))
            {
                // r-expr-1b/fmt-*, r-expr-1b/sandbox-vba-library (Format$), r-expr-1b/meta-memo-functions,
                // r-q47-bigint-expr-edges/meta-fmt-date-strconv-dao-ado-accdb, meta-dollar-fmt-date-mdb: 10 (Text, VT_BSTR).
                return new(OperandKind.Text, 10, true);
            }
            if (arity is >= 1 and <= 5 && (name.Equals("FormatNumber", StringComparison.OrdinalIgnoreCase)
                || name.Equals("FormatCurrency", StringComparison.OrdinalIgnoreCase)
                || name.Equals("FormatPercent", StringComparison.OrdinalIgnoreCase)))
            {
                // r-expr-1b/sandbox-vba-library, r-expr-1b/meta-conversion-field-types (FormatNumber),
                // r-q47-bigint-expr-edges/fmt-formatnumber-tristate-edges-accdb, meta-fmt-date-strconv-dao-ado-accdb: 10 (Text, VT_BSTR).
                return new(OperandKind.Text, 10, true);
            }
            if (arity is >= 1 and <= 2 && name.Equals("FormatDateTime", StringComparison.OrdinalIgnoreCase))
            {
                // r-expr-1b/sandbox-vba-library: FormatDateTime(...) is 10 (Text, VT_BSTR).
                return new(OperandKind.Text, 10, true);
            }
            if (arity is >= 1 and <= 2 && name.Equals("Round", StringComparison.OrdinalIgnoreCase))
            {
                // r-expr-1b/conv-round-function-digits, r-expr-1b/meta-conversion-field-types, r-expr-1b/null-propagation-functions:
                // Round(...) is 7 (Double); inner can be VT_DECIMAL/VT_CY/VT_R8.
                return new(OperandKind.Double, 7, false);
            }
            if (arity is >= 1 and <= 2 && name.Equals("Weekday", StringComparison.OrdinalIgnoreCase))
            {
                // r-expr-1b/date-weekday-forms, r-expr-1b/meta-conversion-field-types, r-expr-1b/null-propagation-functions,
                // r-q47-bigint-expr-edges/meta-fmt-date-strconv-dao-ado-accdb: Weekday(...) is 3 (Integer, VT_I2).
                return new(OperandKind.Integer, 3, true);
            }
            if (arity is >= 1 and <= 3 && name.Equals("WeekdayName", StringComparison.OrdinalIgnoreCase))
            {
                // r-expr-1b/date-names, r-expr-1b/meta-text-function-field-types, r-q47-bigint-expr-edges/meta-fmt-date-strconv-dao-ado-accdb: 10 (Text, VT_BSTR).
                return new(OperandKind.Text, 10, true);
            }
            if (arity is >= 1 and <= 2 && name.Equals("MonthName", StringComparison.OrdinalIgnoreCase))
            {
                // r-expr-1b/date-names, r-expr-1b/meta-text-function-field-types: MonthName(...) is 10 (Text, VT_BSTR).
                return new(OperandKind.Text, 10, true);
            }
            if (arity is >= 2 and <= 4)
            {
                if (name.Equals("InStr", StringComparison.OrdinalIgnoreCase))
                {
                    // r-expr-1b/str-instr-compare-modes, r-str-ado-act/str-projection: InStr(...) is 4 (Long, VT_I4).
                    return new(OperandKind.Long, 4, true);
                }
                if (name.Equals("InStrB", StringComparison.OrdinalIgnoreCase))
                {
                    // r-def-expr-sql/expr-bytes-instrb-rightb (#8/#14, #25/#31, #606/#617): InStrB(...) is 4 (Long, VT_I4).
                    return new(OperandKind.Long, 4, true);
                }
                if (name.Equals("InStrRev", StringComparison.OrdinalIgnoreCase))
                {
                    // r-expr-1/inv-string-functions: InStrRev(...) is 4 (Long, VT_I4).
                    return new(OperandKind.Long, 4, true);
                }
                if (name.Equals("DatePart", StringComparison.OrdinalIgnoreCase))
                {
                    // r-expr-1b/date-datepart-parts, r-expr-1b/null-propagation-functions, r-expr-1b/info-result-vartype-numeric (#990/#995),
                    // r-q47-bigint-expr-edges/meta-fmt-date-strconv-dao-ado-accdb: DatePart(...) is 4 (Long, VT_I4), while inner VarType is 2 (VT_I2).
                    return new(OperandKind.Long, 4, false);
                }
            }
            if (arity is >= 3 and <= 5 && name.Equals("DateDiff", StringComparison.OrdinalIgnoreCase))
            {
                // r-expr-1b/date-datediff-boundaries, r-expr-1b/meta-conversion-field-types, r-expr-1b/null-propagation-functions,
                // r-q47-bigint-expr-edges/meta-fmt-date-strconv-dao-ado-accdb: DateDiff(...) is 4 (Long, VT_I4).
                return new(OperandKind.Long, 4, true);
            }
            if (arity is >= 2 and <= 3)
            {
                if (name.Equals("DCount", StringComparison.OrdinalIgnoreCase))
                {
                    // r-q52-ddl-make-domain/domain-all-scalar-dao-*, domain-criteria-perrow-dao-*, domain-ado-*:
                    // DCount(...) is DAO Field.Type 4 (Long, Size 4, Attr 1, VT_I4) / ADO adInteger (3).
                    return new(OperandKind.Long, 4, true);
                }
                if (name.Equals("DSum", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("DAvg", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("DStDev", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("DStDevP", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("DVar", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("DVarP", StringComparison.OrdinalIgnoreCase))
                {
                    // r-q52-ddl-make-domain/domain-all-scalar-dao-*, domain-criteria-perrow-dao-*, domain-ado-*,
                    // r-def-expr-sql/expr-domain-aggregate-values calls 231..301:
                    // DSum/DAvg/DStDev/DStDevP/DVar/DVarP(...) are DAO Field.Type 7 (Double, Size 8, Attr 1, VT_R8) / ADO adDouble (5).
                    return new(OperandKind.Double, 7, true);
                }
                if (name.Equals("DLookup", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("DMin", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("DMax", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("DFirst", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("DLast", StringComparison.OrdinalIgnoreCase))
                {
                    // r-q52-ddl-make-domain/domain-all-scalar-dao-*, domain-criteria-perrow-dao-*, domain-ado-*,
                    // r-def-expr-sql/expr-domain-aggregate-values:
                    // DLookup/DMin/DMax/DFirst/DLast project as DAO Field.Type 10 (Text, Size 0, Attr 2, VT_BSTR) / ADO adLongVarWChar (203),
                    // while inner VarType preserves the underlying expression's VarType (so InnerMatchesDao is false).
                    return new(OperandKind.Text, 10, false);
                }
                if (name.Equals("StrComp", StringComparison.OrdinalIgnoreCase))
                {
                    // r-expr-1b/str-strcomp-and-text-operators, r-sort-3b/lg-compare-ops: StrComp(...) is 3 (Integer, VT_I2).
                    return new(OperandKind.Integer, 3, true);
                }
                if (name.Equals("Mid", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Mid$", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("MidB", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("StrConv", StringComparison.OrdinalIgnoreCase))
                {
                    // r-expr-1/inv-string-functions (Mid/MidB/StrConv), r-expr-1b/meta-text-function-field-types (Mid/StrConv),
                    // r-expr-1b/meta-memo-functions (Mid/StrConv), r-def-expr-sql/expr-bytes-instrb-rightb (MidB),
                    // r-q47-bigint-expr-edges/meta-dollar-str-dao-ado-accdb (Mid$), meta-fmt-date-strconv-dao-ado-accdb (StrConv): 10 (Text, VT_BSTR).
                    return new(OperandKind.Text, 10, true);
                }
            }
            if (arity == 2)
            {
                if (name.Equals("String", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("String$", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Left", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Left$", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Right", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Right$", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("LeftB", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("RightB", StringComparison.OrdinalIgnoreCase))
                {
                    // r-expr-1b/meta-text-function-field-types (Left/Left$/String), r-expr-1b/meta-memo-functions (Left/Right),
                    // r-expr-1/inv-string-functions (Left/Right/Left$/LeftB), r-def-expr-sql/expr-bytes-instrb-rightb (RightB/LeftB),
                    // r-q47-bigint-expr-edges/meta-dollar-str-dao-ado-accdb (String$/Right$): 10 (Text, VT_BSTR).
                    return new(OperandKind.Text, 10, true);
                }
                if (name.Equals("CDec", StringComparison.OrdinalIgnoreCase) && !root.Bracketed)
                {
                    // r-fix-expr-sql/cdec-argument-forms (952cd70a13.a1 call 29) &
                    // r-q78-dao-inproc-ready-gate/bigint-decimal-overflow-and-cdec-2arg (1482e5369b.a1 calls 88..95):
                    // standalone 2-arg CDec(arg1, arg2) returns Long (Type 4, Size 4, VT_I4 0).
                    return new(OperandKind.Long, 4, true);
                }
            }
            if (arity == 3)
            {
                if (name.Equals("DateAdd", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("DateSerial", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("TimeSerial", StringComparison.OrdinalIgnoreCase))
                {
                    // r-expr-1b/date-dateadd-intervals, date-serial-edges, meta-conversion-field-types,
                    // r-q47-bigint-expr-edges/meta-fmt-date-strconv-dao-ado-accdb: 8 (Date, VT_DATE).
                    return new(OperandKind.Date, 8, true);
                }
                if (name.Equals("RGB", StringComparison.OrdinalIgnoreCase))
                {
                    // r-expr-1b/sandbox-vba-library: RGB(...) is 4 (Long, VT_I4).
                    return new(OperandKind.Long, 4, true);
                }
            }
            if (arity == 4 && name.Equals("Partition", StringComparison.OrdinalIgnoreCase))
            {
                // r-expr-1b/meta-conversion-field-types, r-expr-1b/sandbox-vba-library: Partition(...) is 10 (Text, VT_BSTR).
                return new(OperandKind.Text, 10, true);
            }
            if ((arity is >= 4 and <= 6 && (name.Equals("PPmt", StringComparison.OrdinalIgnoreCase) || name.Equals("IPmt", StringComparison.OrdinalIgnoreCase)))
                || (arity is >= 3 and <= 5 && (name.Equals("Pmt", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("FV", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("PV", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("NPer", StringComparison.OrdinalIgnoreCase)))
                || (arity is >= 3 and <= 6 && name.Equals("Rate", StringComparison.OrdinalIgnoreCase))
                || (arity is >= 4 and <= 5 && name.Equals("DDB", StringComparison.OrdinalIgnoreCase))
                || (arity == 3 && name.Equals("SLN", StringComparison.OrdinalIgnoreCase))
                || (arity == 4 && name.Equals("SYD", StringComparison.OrdinalIgnoreCase)))
            {
                // r-def-expr-sql/expr-financial-ppmt-ipmt-pmt, r-expr-1/inv-number-conversion-financial:
                // financial functions return 7 (Double, VT_R8).
                return new(OperandKind.Double, 7, true);
            }
            if (arity is >= 3 and <= 6 && name.Equals("Replace", StringComparison.OrdinalIgnoreCase))
            {
                // r-expr-1b/meta-text-function-field-types (#190/#195, #203/#208),
                // r-def-expr-sql/str-memo-versus-text-expressions (#320/#325): Replace(...) is 10 (Text, VT_BSTR).
                return new(OperandKind.Text, 10, true);
            }
            if (arity != 1)
            {
                return StaticTypeResult.Unknown;
            }
            if (name.Equals("IsNull", StringComparison.OrdinalIgnoreCase)
                || name.Equals("IsEmpty", StringComparison.OrdinalIgnoreCase)
                || name.Equals("IsError", StringComparison.OrdinalIgnoreCase)
                || name.Equals("IsMissing", StringComparison.OrdinalIgnoreCase)
                || name.Equals("IsObject", StringComparison.OrdinalIgnoreCase))
            {
                // r-expr-1/a-null-empty-error-literals (IsNull; IsError calls 30[0].1[0].1, 34[0].1[0].1),
                // r-expr-1b/sandbox-vba-library (IsEmpty/IsMissing/IsObject), r-expr-1/inv-date-and-info (IsObject): 3 (VT_I2 -1/0).
                return new(OperandKind.Integer, 3, true);
            }
            if (name.Equals("CBool", StringComparison.OrdinalIgnoreCase))
            {
                // r-expr-1b/meta-conversion-field-types, r-expr-1/inv-number-conversion-financial, r-expr-1b/conv-cbool-cvar: CBool(...) is 3.
                return new(OperandKind.Integer, 3, true);
            }
            if (name.Equals("CByte", StringComparison.OrdinalIgnoreCase))
            {
                // r-expr-1b/meta-conversion-field-types, r-expr-1/b-integer-conversion, r-expr-1b/conv-text-to-integer: CByte(...) is 3 (kernel emits VT_I2).
                return new(OperandKind.CByte, 3, true);
            }
            if (name.Equals("CInt", StringComparison.OrdinalIgnoreCase))
            {
                // r-expr-1b/meta-conversion-field-types, r-expr-1/b-integer-conversion, r-expr-1b/conv-range-edges, r-expr-1/e-failure-phase: CInt(...) is 3.
                return new(OperandKind.Integer, 3, true);
            }
            if (name.Equals("Asc", StringComparison.OrdinalIgnoreCase)
                || name.Equals("AscW", StringComparison.OrdinalIgnoreCase)
                || name.Equals("AscB", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Sgn", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Year", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Month", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Day", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Hour", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Minute", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Second", StringComparison.OrdinalIgnoreCase)
                || name.Equals("IsNumeric", StringComparison.OrdinalIgnoreCase)
                || name.Equals("IsDate", StringComparison.OrdinalIgnoreCase))
            {
                // r-expr-1b/meta-conversion-field-types (Asc/Sgn/Year/Hour), r-expr-1b/str-chr-asc-range (Asc/AscW/AscB),
                // r-expr-1b/num-abs-sgn-int-fix (Sgn), r-expr-1b/date-component-functions (Year/Month/Day/Hour/Minute/Second),
                // r-q47-bigint-expr-edges/meta-fmt-date-strconv-dao-ado-accdb (Year),
                // r-expr-1b/info-isnumeric-isdate-forms (IsNumeric/IsDate): 3 (Integer, VT_I2).
                return new(OperandKind.Integer, 3, true);
            }
            if (name.Equals("CLng", StringComparison.OrdinalIgnoreCase))
            {
                // r-expr-1b/meta-conversion-field-types, r-expr-1/b-integer-conversion, r-expr-1b/conv-range-edges, r-sql-1/demand-conversion: CLng(...) is 4.
                return new(OperandKind.Long, 4, true);
            }
            if (name.Equals("VarType", StringComparison.OrdinalIgnoreCase)
                || name.Equals("LenB", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Len", StringComparison.OrdinalIgnoreCase)
                || name.Equals("QBColor", StringComparison.OrdinalIgnoreCase))
            {
                // r-expr-1b/conv-cdate-forms (VarType), r-expr-1b/meta-memo-functions (Len/LenB/VarType),
                // r-expr-1b/str-len-lenb-forms (Len), r-expr-1b/sandbox-vba-library (QBColor): 4 (Long, VT_I4).
                return new(OperandKind.Long, 4, true);
            }
            if (name.Equals("CCur", StringComparison.OrdinalIgnoreCase))
            {
                // r-expr-1b/meta-conversion-field-types, r-expr-1/b-fixed-point-fidelity, r-expr-1b/conv-half-rounding-large: CCur(...) is 5.
                return new(OperandKind.Currency, 5, true);
            }
            if (name.Equals("CSng", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Rnd", StringComparison.OrdinalIgnoreCase))
            {
                // r-expr-1b/meta-conversion-field-types, r-expr-1/runtime-rnd-now: CSng/Rnd are 7 (Double), inner is VT_R4.
                return new(OperandKind.Single, 7, false);
            }
            if (name.Equals("CDbl", StringComparison.OrdinalIgnoreCase))
            {
                // r-expr-1b/meta-conversion-field-types, r-expr-1/b-floating-fidelity, r-expr-1/c-date-text-and-literals, r-expr-1/c-date-payloads: CDbl(...) is 7.
                return new(OperandKind.Double, 7, true);
            }
            if (name.Equals("Sqr", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Exp", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Log", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Sin", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Cos", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Tan", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Atn", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Val", StringComparison.OrdinalIgnoreCase))
            {
                // r-expr-1b/num-sqr-exp-log-trig (Sqr/Exp/Log/Sin/Cos/Tan/Atn), r-expr-1b/conv-val-forms,
                // r-expr-1b/meta-conversion-field-types (Sqr/Val): 7 (Double, VT_R8).
                return new(OperandKind.Double, 7, true);
            }
            if (name.Equals("Abs", StringComparison.OrdinalIgnoreCase))
            {
                // r-expr-1b/num-abs-sgn-int-fix, r-expr-1b/meta-conversion-field-types, r-expr-1b/null-propagation-functions:
                // Abs(...) is always 7 (Double), while inner preserves operand VarType.
                return new(OperandKind.Double, 7, false);
            }
            if (name.Equals("Int", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Fix", StringComparison.OrdinalIgnoreCase))
            {
                return StaticIntOrFix(root.Items[0], group);
            }
            if (name.Equals("CDate", StringComparison.OrdinalIgnoreCase)
                || name.Equals("CVDate", StringComparison.OrdinalIgnoreCase)
                || name.Equals("DateValue", StringComparison.OrdinalIgnoreCase)
                || name.Equals("TimeValue", StringComparison.OrdinalIgnoreCase))
            {
                // r-expr-1b/meta-conversion-field-types (CDate/CVDate), r-expr-1b/date-component-functions (DateValue/TimeValue),
                // r-expr-1b/sandbox-vba-library (CVDate): 8 (Date, VT_DATE).
                return new(OperandKind.Date, 8, true);
            }
            if (name.Equals("CVar", StringComparison.OrdinalIgnoreCase))
            {
                // r-expr-1b/conv-cbool-cvar, r-expr-1b/meta-conversion-field-types: CVar(...) is 10 (Text, Field.Value VT_BSTR),
                // while inner VarType preserves the argument's VarType.
                return new(OperandKind.Text, 10, false);
            }
            if (name.Equals("CStr", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Str", StringComparison.OrdinalIgnoreCase)
                || name.Equals("TypeName", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Space", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Space$", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Trim", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Trim$", StringComparison.OrdinalIgnoreCase)
                || name.Equals("LTrim", StringComparison.OrdinalIgnoreCase)
                || name.Equals("LTrim$", StringComparison.OrdinalIgnoreCase)
                || name.Equals("RTrim", StringComparison.OrdinalIgnoreCase)
                || name.Equals("RTrim$", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Chr", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Chr$", StringComparison.OrdinalIgnoreCase)
                || name.Equals("ChrW", StringComparison.OrdinalIgnoreCase)
                || name.Equals("ChrW$", StringComparison.OrdinalIgnoreCase)
                || name.Equals("UCase", StringComparison.OrdinalIgnoreCase)
                || name.Equals("UCase$", StringComparison.OrdinalIgnoreCase)
                || name.Equals("LCase", StringComparison.OrdinalIgnoreCase)
                || name.Equals("LCase$", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Hex", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Hex$", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Oct", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Oct$", StringComparison.OrdinalIgnoreCase)
                || name.Equals("StrReverse", StringComparison.OrdinalIgnoreCase))
            {
                // r-expr-1b/meta-conversion-field-types (CStr), r-def-expr-sql/expr-clnglng-clngptr (Str),
                // r-expr-1b/meta-text-function-field-types, r-expr-1b/meta-memo-functions (UCase/Trim/TypeName/Space/StrReverse),
                // r-expr-1b/str-trim-space-string, r-expr-1b/str-chr-asc-range (Chr/ChrW/Chr$/ChrW$),
                // r-expr-1b/str-case-folding (UCase/LCase/UCase$/LCase$), r-expr-1b/str-hex-oct-forms (Hex/Hex$/Oct/Oct$),
                // r-q47-bigint-expr-edges/meta-dollar-str-dao-ado-accdb (Space$/LTrim$/RTrim$): 10 (Text, VT_BSTR).
                return new(OperandKind.Text, 10, true);
            }
            return StaticTypeResult.Unknown;
        }

        /// <summary>
        /// Static Field.Type of <c>Int(x)</c> and <c>Fix(x)</c> from the operand's kind
        /// (r-expr-1b/num-abs-sgn-int-fix, r-expr-1b/meta-conversion-field-types, r-expr-1b/null-propagation-functions).
        /// </summary>
        private StaticTypeResult StaticIntOrFix(SyntaxNode arg, GroupScope? group)
        {
            if (IsNullLiteral(arg))
            {
                // r-expr-1b/null-propagation-functions: Int(Null) and Fix(Null) are 0.
                return new(OperandKind.Unknown, 0, true);
            }
            StaticTypeResult op = OperandOf(arg, group);
            return op.Kind switch
            {
                // r-expr-1b/num-abs-sgn-int-fix: Int/Fix of True or CByte is 3 (Integer).
                OperandKind.BooleanLiteral or OperandKind.CByte => new(OperandKind.Integer, 3, true),
                // r-expr-1b/num-abs-sgn-int-fix: Int(-0.0) (LongLiteral) is 4 (Long).
                OperandKind.LongLiteral => new(OperandKind.Long, 4, true),
                // r-expr-1b/num-abs-sgn-int-fix: Int/Fix of Currency is 5 (Currency).
                OperandKind.Currency => new(OperandKind.Currency, 5, true),
                // r-expr-1b/num-abs-sgn-int-fix: Int/Fix of Date is 8 (Date).
                OperandKind.Date => new(OperandKind.Date, 8, true),
                // r-expr-1b/num-abs-sgn-int-fix: Int/Fix of DecimalLiteral/Double/Single/Text is 7 (Double); inner can be VT_DECIMAL/VT_R4.
                OperandKind.DecimalLiteral or OperandKind.Double or OperandKind.Single or OperandKind.Text => new(OperandKind.Double, 7, false),
                _ => StaticTypeResult.Unknown,
            };
        }

        /// <summary>
        /// Static Field.Type of <c>IIf</c>, <c>Switch</c>, and <c>Choose</c> from their value arms, for the arm-type
        /// combinations decided by retained evidence (r-expr-1/e-conditional-selection, r-expr-1b/cond-iif-forms,
        /// r-expr-1b/cond-switch-choose-forms, r-expr-1b/meta-conversion-field-types, r-expr-1b/meta-text-function-field-types,
        /// r-expr-1b/meta-memo-functions, r-expr-1b/null-propagation-functions, r-def-expr-sql/str-memo-versus-text-expressions,
        /// r-fix-expr-sql/stored-null-iif, r-q-expr-sql/e-row-arms).
        /// </summary>
        private StaticTypeResult StaticConditional(SyntaxNode root, GroupScope? group, ConditionalKind kind)
        {
            int step = kind == ConditionalKind.Switch ? 2 : 1;
            var armKinds = new List<OperandKind>(4);
            bool hasNullValueArm = false;
            bool innerMatches = true;
            for (int i = 1; i < root.Items.Count; i += step)
            {
                SyntaxNode arm = root.Items[i];
                if (IsNullLiteral(arm))
                {
                    hasNullValueArm = true;
                    continue;
                }
                StaticTypeResult armType = OperandOf(arm, group);
                OperandKind k = armType.Kind == OperandKind.LongLiteral ? OperandKind.Long : armType.Kind;
                if (k == OperandKind.Unknown)
                {
                    return StaticTypeResult.Unknown;
                }
                innerMatches &= armType.InnerMatchesDao;
                if (!armKinds.Contains(k))
                {
                    armKinds.Add(k);
                }
            }
            if (armKinds.Count == 0)
            {
                // r-expr-1b/cond-switch-choose-forms (#109/#115 Switch(True, Null), #292/#298 Choose(1, Null)),
                // r-expr-1b/null-propagation-functions (#595/#601, #609/#615): all-Null Switch/Choose is 0; all-Null IIf is unrecorded.
                return kind is ConditionalKind.Switch or ConditionalKind.Choose
                    ? new(OperandKind.Unknown, 0, true)
                    : StaticTypeResult.Unknown;
            }
            if (kind == ConditionalKind.Switch && hasNullValueArm)
            {
                // evidence/r-q100-ready-gate/sql-mixed-order-subquery-and-distinct-memo-accdb (d1cd977115.a1 calls 80-106)
                // and evidence/r-q126-order-agg-union/mixed-order-group-distinct-{accdb,mdb} (m01, m10, m25):
                // Switch with a Null value arm alongside mixed Text + compatible scalar arms projects Field.Type = 10
                // (dbText, coerced to VT_BSTR); Switch with a Null value arm alongside non-Text arms in
                // {Long, Date, DecimalLiteral, BooleanLiteral} (mo4, mo4b) projects Field.Type = 9 (dbBinary, raw VARIANT payload bytes).
                bool hasText = armKinds.Contains(OperandKind.Text) || armKinds.Contains(OperandKind.Memo);
                if (hasText)
                {
                    if (armKinds.Count == 1 && armKinds[0] == OperandKind.Text)
                    {
                        return new(OperandKind.Text, 10, true);
                    }
                    static bool IsSwitchNullTextCompatible(OperandKind ok) =>
                        ok is OperandKind.Text or OperandKind.Memo
                            or OperandKind.YesNo or OperandKind.BooleanLiteral
                            or OperandKind.Byte or OperandKind.CByte or OperandKind.Integer or OperandKind.Long or OperandKind.BigInt
                            or OperandKind.Single or OperandKind.Double or OperandKind.Currency
                            or OperandKind.StoredDecimal or OperandKind.DecimalLiteral
                            or OperandKind.Date or OperandKind.DateTime2
                            or OperandKind.Binary or OperandKind.LongBinary or OperandKind.Guid;
                    if (armKinds.TrueForAll(IsSwitchNullTextCompatible))
                    {
                        return new(OperandKind.Text, 10, false);
                    }
                    return StaticTypeResult.Unknown;
                }
                static bool IsSwitchNullBinaryCompatible(OperandKind ok) =>
                    ok is OperandKind.Long or OperandKind.Date or OperandKind.DecimalLiteral or OperandKind.BooleanLiteral;
                if (armKinds.TrueForAll(IsSwitchNullBinaryCompatible))
                {
                    return new(OperandKind.Unknown, 9, false);
                }
                return StaticTypeResult.Unknown;
            }
            if (armKinds.Count >= 2)
            {
                // evidence/r-q126-order-agg-union/mixed-order-group-distinct-{accdb,mdb} (m01..m48):
                // fold all distinct non-Null arm kinds pairwise under ACE's conditional unification lattice.
                OperandKind accKind = armKinds[0];
                int accFieldType = 0;
                bool accPreserves = innerMatches;
                for (int i = 1; i < armKinds.Count; i++)
                {
                    if (!TryCombineConditionalKinds(accKind, armKinds[i], kind, out OperandKind nextKind, out int nextFt, out bool preservesInner))
                    {
                        return StaticTypeResult.Unknown;
                    }
                    accKind = nextKind;
                    accFieldType = nextFt;
                    accPreserves &= preservesInner;
                }
                return new(accKind, accFieldType, accPreserves);
            }
            return armKinds[0] switch
            {
                // r-expr-1b/meta-conversion-field-types (#379/#384), cond-iif-forms (#128/#134, #152/#158),
                // cond-switch-choose-forms (#8/#14, #85/#91), r-fix-expr-sql/stored-null-iif (#780/#799): Long arms are 4.
                OperandKind.Long => new(OperandKind.Long, 4, innerMatches),
                // r-expr-1b/meta-text-function-field-types (#255/#260, #275/#280, #288/#293), meta-memo-functions (#451/#456, #464/#469),
                // cond-iif-forms (#176/#182), cond-switch-choose-forms (#316/#322, #624/#630): Text or Memo arms are 10.
                OperandKind.Text or OperandKind.Memo => new(OperandKind.Text, 10, innerMatches),
                // r-expr-1b/cond-switch-choose-forms (#181/#187): Switch(1 = 1, 1.5) is 7 (Double); inner is VT_DECIMAL.
                // Single-kind DecimalLiteral in IIf/Choose has no retained record and stays refused.
                OperandKind.DecimalLiteral when kind == ConditionalKind.Switch => new(OperandKind.Double, 7, false),
                // evidence/r-q120-dao-field-info-and-querydef-fields/field-info-base-{accdb,mdb}:
                // IIf(cond, col, Null) over YesNo (3, Size 2), Byte (4, Size 4), Single (7, Size 8), Currency (5, Size 8).
                OperandKind.YesNo when kind == ConditionalKind.IIf && hasNullValueArm => new(OperandKind.Integer, 3, false),
                OperandKind.Byte when kind == ConditionalKind.IIf && hasNullValueArm => new(OperandKind.Long, 4, false),
                OperandKind.Single when kind == ConditionalKind.IIf && hasNullValueArm => new(OperandKind.Double, 7, false),
                OperandKind.Currency when kind == ConditionalKind.IIf && hasNullValueArm => new(OperandKind.Currency, 5, innerMatches),
                // evidence/r-q104-ready-gate/dao-recordcount-fetchfailure-and-fieldtype-edges-accdb-mdb (db321fee93.a1 calls 201-280, 554-588):
                // IIf(cond, col, Null) over GUID (15, 16), Binary/VarBinary/LongBinary (9, 0), Decimal(18,4) -> Double (7, 8),
                // BigInt (16, 8), DateTime2 (26, 42); and IIf(IsNull(G), {guid}, G) -> GUID (15, 16).
                // evidence/r-q125-sql-clauses/groupby-having-orderby-{accdb,mdb} (o15_bin_iif_pos, o16_gid_iif_pos):
                // IIf(Flag, B1, B2) -> Binary (9, Size 0); IIf(Flag, U1, U2) -> GUID (15, Size 16).
                OperandKind.Guid when kind == ConditionalKind.IIf => new(OperandKind.Guid, 15, innerMatches),
                OperandKind.Binary when kind == ConditionalKind.IIf => new(OperandKind.Binary, 9, innerMatches),
                OperandKind.LongBinary when kind == ConditionalKind.IIf && hasNullValueArm => new(OperandKind.Binary, 9, innerMatches),
                OperandKind.StoredDecimal when kind == ConditionalKind.IIf && hasNullValueArm => new(OperandKind.Double, 7, false),
                OperandKind.BigInt when kind == ConditionalKind.IIf && hasNullValueArm => new(OperandKind.BigInt, 16, innerMatches),
                OperandKind.DateTime2 when kind == ConditionalKind.IIf && hasNullValueArm => new(OperandKind.DateTime2, 26, false),
                _ => StaticTypeResult.Unknown,
            };
        }

        /// <summary>Order-independent value-arm combination for IIf/Switch/Choose across all recorded pairs.</summary>
        private static bool TryCombineConditionalKinds(OperandKind a, OperandKind b, ConditionalKind kind, out OperandKind combined, out int fieldType, out bool preservesInner)
        {
            (OperandKind first, OperandKind second) = a <= b ? (a, b) : (b, a);
            switch ((first, second))
            {
                // evidence/r-q126-order-agg-union/mixed-order-group-distinct-{accdb,mdb} (m28, m29, m31, m33, m45, m48, m07..m10, m16)
                // and r-expr-1/e-conditional-selection, r-expr-1b/cond-*:
                // Text (or Memo) with any scalar, Binary, GUID, Decimal, BigInt, or DateTime2 arm unifies to Text (10);
                // Binary + GUID (m29) also unifies to Text (10).
                case (OperandKind.Text, OperandKind.Memo):
                    combined = OperandKind.Text;
                    fieldType = 10;
                    preservesInner = true;
                    return true;
                case (OperandKind.BooleanLiteral, OperandKind.Text):
                case (OperandKind.YesNo, OperandKind.Text):
                case (OperandKind.Byte, OperandKind.Text):
                case (OperandKind.CByte, OperandKind.Text):
                case (OperandKind.Integer, OperandKind.Text):
                case (OperandKind.Long, OperandKind.Text):
                case (OperandKind.BigInt, OperandKind.Text):
                case (OperandKind.Currency, OperandKind.Text):
                case (OperandKind.Single, OperandKind.Text):
                case (OperandKind.Double, OperandKind.Text):
                case (OperandKind.Date, OperandKind.Text):
                case (OperandKind.Text, OperandKind.DecimalLiteral):
                case (OperandKind.Text, OperandKind.StoredDecimal):
                case (OperandKind.Text, OperandKind.Guid):
                case (OperandKind.Text, OperandKind.Binary):
                case (OperandKind.Text, OperandKind.LongBinary):
                case (OperandKind.Text, OperandKind.DateTime2):
                case (OperandKind.Guid, OperandKind.Binary):
                case (OperandKind.Guid, OperandKind.LongBinary):
                    combined = OperandKind.Text;
                    fieldType = 10;
                    preservesInner = false;
                    return true;
                // evidence/r-q104-ready-gate/dao-recordcount-fetchfailure-and-fieldtype-edges-accdb-mdb (db321fee93.a1)
                // and evidence/r-q126-order-agg-union/mixed-order-group-distinct-accdb (m41..m44, m46):
                // BigInt with any numeric, Boolean, Decimal, or Date arm unifies to BigInt (16).
                case (OperandKind.BooleanLiteral, OperandKind.BigInt):
                case (OperandKind.YesNo, OperandKind.BigInt):
                case (OperandKind.Byte, OperandKind.BigInt):
                case (OperandKind.CByte, OperandKind.BigInt):
                case (OperandKind.Integer, OperandKind.BigInt):
                case (OperandKind.Long, OperandKind.BigInt):
                case (OperandKind.BigInt, OperandKind.Currency):
                case (OperandKind.BigInt, OperandKind.Single):
                case (OperandKind.BigInt, OperandKind.Double):
                case (OperandKind.BigInt, OperandKind.Date):
                case (OperandKind.BigInt, OperandKind.DecimalLiteral):
                case (OperandKind.BigInt, OperandKind.StoredDecimal):
                    combined = OperandKind.BigInt;
                    fieldType = 16;
                    preservesInner = false;
                    return true;
                // evidence/r-q104-ready-gate (IIf(IsNull(Dec18), 0, Dec18) -> Double) and
                // evidence/r-q126-order-agg-union/mixed-order-group-distinct-{accdb,mdb} (m11..m15, m17, m18, m26):
                // StoredDecimal with any non-BigInt numeric, Boolean, or Date arm unifies to Double (7).
                case (OperandKind.BooleanLiteral, OperandKind.StoredDecimal):
                case (OperandKind.YesNo, OperandKind.StoredDecimal):
                case (OperandKind.Byte, OperandKind.StoredDecimal):
                case (OperandKind.CByte, OperandKind.StoredDecimal):
                case (OperandKind.Integer, OperandKind.StoredDecimal):
                case (OperandKind.Long, OperandKind.StoredDecimal):
                case (OperandKind.Currency, OperandKind.StoredDecimal):
                case (OperandKind.Single, OperandKind.StoredDecimal):
                case (OperandKind.Double, OperandKind.StoredDecimal):
                case (OperandKind.Date, OperandKind.StoredDecimal):
                case (OperandKind.DecimalLiteral, OperandKind.StoredDecimal):
                    combined = OperandKind.Double;
                    fieldType = 7;
                    preservesInner = false;
                    return true;
                // r-fix-expr-sql/stored-null-iif (#1836/#1855) and
                // evidence/r-q126-order-agg-union/mixed-order-group-distinct-{accdb,mdb} (m19..m22):
                // Date with any non-Decimal/non-BigInt numeric or Boolean arm unifies to Date (8).
                case (OperandKind.BooleanLiteral, OperandKind.Date):
                case (OperandKind.YesNo, OperandKind.Date):
                case (OperandKind.Byte, OperandKind.Date):
                case (OperandKind.CByte, OperandKind.Date):
                case (OperandKind.Integer, OperandKind.Date):
                case (OperandKind.Long, OperandKind.Date):
                case (OperandKind.Currency, OperandKind.Date):
                case (OperandKind.Single, OperandKind.Date):
                case (OperandKind.Double, OperandKind.Date):
                    combined = OperandKind.Date;
                    fieldType = 8;
                    preservesInner = false;
                    return true;
                // r-expr-1b/cond-iif-forms (#104/#110) and r-q108 (a02, a03):
                // Currency with Boolean/Byte/Int/Long/Single/Double unifies to Currency (5) in IIf (and Double when later combined with Decimal in Switch m26).
                case (OperandKind.BooleanLiteral, OperandKind.Currency):
                case (OperandKind.YesNo, OperandKind.Currency):
                case (OperandKind.Byte, OperandKind.Currency):
                case (OperandKind.CByte, OperandKind.Currency):
                case (OperandKind.Integer, OperandKind.Currency):
                case (OperandKind.Long, OperandKind.Currency):
                case (OperandKind.Currency, OperandKind.Single):
                case (OperandKind.Currency, OperandKind.Double):
                    combined = OperandKind.Currency;
                    fieldType = 5;
                    preservesInner = false;
                    return true;
                // r-expr-1b/cond-iif-forms (#8/#14, #508/#514), meta-conversion-field-types (#392/#397),
                // cond-switch-choose-forms (#489/#495), r-fix-expr-sql/stored-null-iif (#1740/#1759),
                // r-q-expr-sql/e-row-arms, r-q126 (m26, a01):
                // Numeric/Boolean with Single/Double/DecimalLiteral unifies to Double (7).
                case (OperandKind.BooleanLiteral, OperandKind.Single):
                case (OperandKind.YesNo, OperandKind.Single):
                case (OperandKind.Byte, OperandKind.Single):
                case (OperandKind.CByte, OperandKind.Single):
                case (OperandKind.Integer, OperandKind.Single):
                case (OperandKind.Long, OperandKind.Single):
                case (OperandKind.BooleanLiteral, OperandKind.Double):
                case (OperandKind.YesNo, OperandKind.Double):
                case (OperandKind.Byte, OperandKind.Double):
                case (OperandKind.CByte, OperandKind.Double):
                case (OperandKind.Integer, OperandKind.Double):
                case (OperandKind.Long, OperandKind.Double):
                case (OperandKind.Single, OperandKind.Double):
                case (OperandKind.Integer, OperandKind.DecimalLiteral):
                case (OperandKind.Long, OperandKind.DecimalLiteral):
                case (OperandKind.Double, OperandKind.DecimalLiteral):
                    combined = OperandKind.Double;
                    fieldType = 7;
                    preservesInner = false;
                    return true;
                // r-expr-1b/cond-iif-forms (#80/#86), cond-switch-choose-forms (#205/#211),
                // r-fix-expr-sql/stored-null-iif (#1932/#1951), r-q126 (m23, m24, a10):
                // narrow integer/Byte/YesNo/BooleanLiteral with Long unifies to Long (4).
                case (OperandKind.BooleanLiteral, OperandKind.Long):
                case (OperandKind.YesNo, OperandKind.Long):
                case (OperandKind.Byte, OperandKind.Long):
                case (OperandKind.CByte, OperandKind.Long):
                case (OperandKind.Integer, OperandKind.Long):
                    combined = OperandKind.Long;
                    fieldType = 4;
                    preservesInner = false;
                    return true;
                // r-expr-1b/cond-iif-forms (#56/#62), r-q126 (m26 Byte + Int): narrow integers unify to Integer (3).
                case (OperandKind.BooleanLiteral, OperandKind.Integer):
                case (OperandKind.YesNo, OperandKind.Integer):
                case (OperandKind.Byte, OperandKind.Integer):
                case (OperandKind.CByte, OperandKind.Integer):
                    combined = OperandKind.Integer;
                    fieldType = 3;
                    preservesInner = first == OperandKind.CByte;
                    return true;
                default:
                    combined = default;
                    fieldType = 0;
                    preservesInner = false;
                    return false;
            }
        }

        /// <summary>Static Field.Type of unary minus (<c>-x</c>) for operand kinds decided by retained evidence.</summary>
        private StaticTypeResult StaticNegate(SyntaxNode root, GroupScope? group)
        {
            SyntaxNode inner = root.Left!;
            if (inner is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number })
            {
                if (inner.Value.Vt == (ushort)VarType.I4)
                {
                    long neg = -inner.Value.Int64;
                    if (FitsInt32(neg))
                    {
                        // r-expr-1b/meta-conversion-field-types, r-wire/expr-literal-tags (#968 -0.0),
                        // r-def-expr-sql/expr-literals-numeric-suffix-radix: negated Int32 literal (including -0.0) is 4 (Long).
                        return new(OperandKind.LongLiteral, 4, true, neg);
                    }
                    return StaticTypeResult.Unknown;
                }
                if (inner.Value.Vt == (ushort)VarType.Decimal && inner.Text is { } text)
                {
                    if (ScalarLiterals.TryNegateInt32Min(text, out _))
                    {
                        // r-wire/expr-literal-tags (#329/#350), r-def-expr-sql/expr-literals-numeric-suffix-radix (#1385),
                        // r-expr-1b/arith-overflow-promotion (#128/#135): -2147483648 is 4 (Long, VT_I4 int.MinValue).
                        return new(OperandKind.LongLiteral, 4, true, int.MinValue);
                    }
                    if (decimal.TryParse(text, System.Globalization.NumberStyles.AllowDecimalPoint | System.Globalization.NumberStyles.AllowExponent,
                        System.Globalization.CultureInfo.InvariantCulture, out decimal d))
                    {
                        if (text.IndexOfAny('.', 'e', 'E') < 0 && d > 2147483648m)
                        {
                            // r-def-expr-sql/expr-literals-numeric-suffix-radix: -2147483649 and -9223372036854775808 are 20 (Decimal).
                            return new(OperandKind.DecimalLiteral, 20, true);
                        }
                        // Fractional decimal literal negation (e.g. -0.4, -7.5 inside -0.4 \ 1, -7.5 \ 2): standalone Field.Type is not recorded,
                        // but its operand kind remains DecimalLiteral for enclosing operators.
                        return new(OperandKind.DecimalLiteral, null, true);
                    }
                }
                return StaticTypeResult.Unknown;
            }
            StaticTypeResult op = OperandOf(inner, group);
            return op.Kind switch
            {
                // r-expr-1b/arith-overflow-promotion, r-def-expr-sql/expr-operator-spellings: -True / -False is 3 (Integer).
                OperandKind.BooleanLiteral => new(OperandKind.Integer, 3, true),
                // r-expr-1b/arith-overflow-promotion: -CByte(1) is 3 (Integer).
                OperandKind.CByte => new(OperandKind.Integer, 3, op.InnerMatchesDao),
                // r-expr-1b/arith-overflow-promotion (#176/#182): -CInt(-32768) is 3 (Integer).
                OperandKind.Integer => new(OperandKind.Integer, 3, op.InnerMatchesDao),
                // r-def-expr-sql/expr-literals-numeric-suffix-radix (4cbddc6477.a1 calls 336[0].1[0].1, 350[0].1[0].1, 357[0].1[0].1):
                // --5, - -5, -(-5) are 4 (Long) when the negated literal value fits Int32.
                OperandKind.LongLiteral when op.LiteralLong is long litVal && FitsInt32(-litVal) => new(OperandKind.LongLiteral, 4, op.InnerMatchesDao, -litVal),
                // r-expr-1b/op-precedence: -(7 \ 2) is 4 (Long); r-expr-1b/arith-overflow-promotion (#200/#206): -CLng(-2147483648) is 4 (Long).
                OperandKind.Long => new(OperandKind.Long, 4, op.InnerMatchesDao),
                // r-q47-bigint-expr-edges/bi-select-arith-overflow-accdb: -B is 16 (BigInt, Size 8, Attr 2).
                OperandKind.BigInt => new(OperandKind.BigInt, 16, op.InnerMatchesDao),
                // r-sql-13b/agg-expression-composition: -Sum(v) is 7 (Double).
                OperandKind.Double => new(OperandKind.Double, 7, op.InnerMatchesDao),
                // r-expr-1b/arith-overflow-promotion, r-expr-1b/op-plus-amp-precedence-and-types: -'3' is 7 (Double).
                OperandKind.Text => new(OperandKind.Double, 7, op.InnerMatchesDao),
                // r-expr-1/b-fixed-point-fidelity, r-fix-expr-sql/dec-fixed-point-fidelity: -M (stored Decimal) is 20 (Decimal).
                OperandKind.StoredDecimal => new(OperandKind.StoredDecimal, 20, op.InnerMatchesDao, DecimalPrecision: op.DecimalPrecision, DecimalScale: op.DecimalScale),
                _ => StaticTypeResult.Unknown,
            };
        }

        private static bool IsArithmeticBinary(SyntaxNode node) =>
            node.Kind == SyntaxKind.Binary
            && node.Operation is ScalarOperation.Add or ScalarOperation.Subtract or ScalarOperation.Multiply
                or ScalarOperation.Divide or ScalarOperation.IntegerDivide or ScalarOperation.Modulo or ScalarOperation.Power;

        private Dictionary<SyntaxNode, StaticTypeResult>? _plainStaticArithMemo;

        /// <summary>Static Field.Type of binary arithmetic operators (+, -, *, /, \, Mod, ^) for decided operand-type pairs.</summary>
        private StaticTypeResult StaticArithmetic(SyntaxNode root, GroupScope? group)
        {
            if (group is null && _plainStaticArithMemo is not null && _plainStaticArithMemo.TryGetValue(root, out StaticTypeResult memoized))
            {
                return memoized;
            }
            if (root.Left is { } firstLeft
                && IsArithmeticBinary(firstLeft)
                && (group is null || (group.Aggregate(firstLeft) is null && group.KeyColumn(firstLeft) is null && group.KeyStaticType(firstLeft) is not { Kind: not OperandKind.Unknown })))
            {
                var chain = new List<SyntaxNode>();
                SyntaxNode current = root;
                while (current.Left is { } leftNode
                    && IsArithmeticBinary(leftNode)
                    && (group is null || (group.Aggregate(leftNode) is null && group.KeyColumn(leftNode) is null && group.KeyStaticType(leftNode) is not { Kind: not OperandKind.Unknown })))
                {
                    if (group is null && _plainStaticArithMemo is not null && _plainStaticArithMemo.ContainsKey(current))
                    {
                        break;
                    }
                    chain.Add(current);
                    current = leftNode;
                }
                StaticTypeResult acc = group is null && _plainStaticArithMemo is not null && _plainStaticArithMemo.TryGetValue(current, out StaticTypeResult cachedCurrent)
                    ? cachedCurrent
                    : StaticArithmeticStep(OperandOf(current.Left!, group), OperandOf(current.Right!, group), current.Operation);
                if (group is null)
                {
                    (_plainStaticArithMemo ??= new Dictionary<SyntaxNode, StaticTypeResult>(ReferenceEqualityComparer.Instance))[current] = acc;
                }
                for (int i = chain.Count - 1; i >= 0; i--)
                {
                    if (acc.Kind == OperandKind.Unknown)
                    {
                        if (group is null)
                        {
                            (_plainStaticArithMemo ??= new Dictionary<SyntaxNode, StaticTypeResult>(ReferenceEqualityComparer.Instance))[root] = StaticTypeResult.Unknown;
                        }
                        return StaticTypeResult.Unknown;
                    }
                    SyntaxNode step = chain[i];
                    acc = StaticArithmeticStep(acc, OperandOf(step.Right!, group), step.Operation);
                    if (group is null)
                    {
                        (_plainStaticArithMemo ??= new Dictionary<SyntaxNode, StaticTypeResult>(ReferenceEqualityComparer.Instance))[step] = acc;
                    }
                }
                return acc;
            }
            StaticTypeResult computed = StaticArithmeticStep(OperandOf(root.Left!, group), OperandOf(root.Right!, group), root.Operation);
            if (group is null)
            {
                (_plainStaticArithMemo ??= new Dictionary<SyntaxNode, StaticTypeResult>(ReferenceEqualityComparer.Instance))[root] = computed;
            }
            return computed;
        }

        private static StaticTypeResult StaticArithmeticStep(StaticTypeResult left, StaticTypeResult right, ScalarOperation operation)
        {
            if (left.Kind == OperandKind.Unknown || right.Kind == OperandKind.Unknown)
            {
                return StaticTypeResult.Unknown;
            }
            bool bothInner = left.InnerMatchesDao && right.InnerMatchesDao;
            return operation switch
            {
                ScalarOperation.Power => StaticPower(left, right, bothInner),
                ScalarOperation.Divide => StaticDivide(left, right, bothInner),
                ScalarOperation.IntegerDivide => StaticIntegerDivide(left, right, bothInner),
                ScalarOperation.Modulo => StaticModulo(left, right, bothInner),
                ScalarOperation.Add => StaticAdd(left, right, bothInner),
                ScalarOperation.Subtract => StaticSubtract(left, right, bothInner),
                ScalarOperation.Multiply => StaticMultiply(left, right, bothInner),
                _ => StaticTypeResult.Unknown,
            };
        }

        private static bool IsDecimalCompatibleScalar(OperandKind k) => k is
            OperandKind.BooleanLiteral or OperandKind.YesNo
            or OperandKind.Byte or OperandKind.CByte
            or OperandKind.Integer or OperandKind.LongLiteral or OperandKind.Long;

        private static bool IsDecimalWideningScalar(OperandKind k) => k is
            OperandKind.Date or OperandKind.Text;

        private static StaticTypeResult CombineStoredDecimals(StaticTypeResult left, StaticTypeResult right, bool bothInner)
        {
            if (left.DecimalPrecision is byte lp && left.DecimalScale is byte ls
                && right.DecimalPrecision is byte rp && right.DecimalScale is byte rs)
            {
                // evidence/r-q129-expr-funcs/scalar-decimal-and-null-args-{accdb,mdb} (ars_ado_d2_d4: D2(18,2) op D4(18,4) -> Decimal(20,4)),
                // r-q-expr-sql/dec-scale-compare (DECIMAL(28,4) op DECIMAL(28,20) -> combPrec 44 > 28 -> Double Type 7):
                int maxScale = Math.Max(ls, rs);
                int combPrec = Math.Max(lp - ls, rp - rs) + maxScale;
                return combPrec <= 28
                    ? new(OperandKind.StoredDecimal, 20, bothInner, DecimalPrecision: (byte)combPrec, DecimalScale: (byte)maxScale)
                    : new(OperandKind.Double, 7, false);
            }
            return new(OperandKind.StoredDecimal, 20, bothInner);
        }

        private static StaticTypeResult StaticPower(StaticTypeResult left, StaticTypeResult right, bool bothInner) => (left.Kind, right.Kind) switch
        {
            // r-expr-1b/num-power-operator, r-expr-1b/meta-conversion-field-types, r-expr-1b/op-precedence,
            // r-expr-1b/op-plus-amp-precedence-and-types, r-expr-1/inv-number-conversion-financial, r-def-expr-sql/expr-operator-spellings,
            // r-q129-expr-funcs/scalar-decimal-and-null-args-{accdb,mdb} (dec_d2_pow_d4, dec_lit_pow, dec_r_pow_lit):
            // ^ produces 7 (Double, VT_R8 via VarPow) for every decided pair.
            (OperandKind.LongLiteral, OperandKind.LongLiteral)
                or (OperandKind.LongLiteral, OperandKind.DecimalLiteral)
                or (OperandKind.DecimalLiteral, OperandKind.LongLiteral)
                or (OperandKind.LongLiteral, OperandKind.Double)
                or (OperandKind.Double, OperandKind.LongLiteral)
                or (OperandKind.CByte, OperandKind.CByte)
                or (OperandKind.Integer, OperandKind.Integer)
                or (OperandKind.Currency, OperandKind.LongLiteral)
                or (OperandKind.LongLiteral, OperandKind.Currency)
                or (OperandKind.BooleanLiteral, OperandKind.LongLiteral)
                or (OperandKind.Text, OperandKind.LongLiteral)
                or (OperandKind.LongLiteral, OperandKind.Text)
                or (OperandKind.Text, OperandKind.Text)
                or (OperandKind.StoredDecimal, OperandKind.StoredDecimal) => new(OperandKind.Double, 7, bothInner),
            (OperandKind.StoredDecimal, var rk) when IsDecimalCompatibleScalar(rk) || IsDecimalWideningScalar(rk) || rk is OperandKind.Single or OperandKind.Double or OperandKind.Currency => new(OperandKind.Double, 7, bothInner),
            (var lk, OperandKind.StoredDecimal) when IsDecimalCompatibleScalar(lk) || IsDecimalWideningScalar(lk) || lk is OperandKind.Single or OperandKind.Double or OperandKind.Currency => new(OperandKind.Double, 7, bothInner),
            _ => StaticTypeResult.Unknown,
        };

        private static StaticTypeResult StaticDivide(StaticTypeResult left, StaticTypeResult right, bool bothInner) => (left.Kind, right.Kind) switch
        {
            // r-expr-1b/meta-conversion-field-types, r-expr-1/b-intdiv-mod, r-expr-1b/arith-overflow-promotion, r-expr-1b/op-precedence,
            // r-expr-1/e-failure-phase, r-expr-1/e-eager-failures, r-q-expr-sql/e-row-arms, r-sql-13b/agg-expression-composition,
            // r-expr-1/b-fixed-point-fidelity, r-fix-expr-sql/dec-fixed-point-fidelity, r-expr-1b/op-plus-amp-precedence-and-types,
            // r-def-expr-sql/expr-operator-spellings, r-cplx-rebuild/calc-admission (#375-#376 [A]/0): / is 7 (Double).
            (OperandKind.LongLiteral, OperandKind.LongLiteral)
                or (OperandKind.LongLiteral, OperandKind.Long)
                or (OperandKind.Long, OperandKind.LongLiteral)
                or (OperandKind.Double, OperandKind.LongLiteral)
                or (OperandKind.Double, OperandKind.Long)
                or (OperandKind.Double, OperandKind.Double)
                or (OperandKind.CByte, OperandKind.CByte)
                or (OperandKind.Integer, OperandKind.Integer)
                or (OperandKind.Long, OperandKind.Long)
                or (OperandKind.BooleanLiteral, OperandKind.BooleanLiteral)
                or (OperandKind.Currency, OperandKind.Currency)
                or (OperandKind.Currency, OperandKind.LongLiteral)
                or (OperandKind.Date, OperandKind.LongLiteral)
                or (OperandKind.Text, OperandKind.Text) => new(OperandKind.Double, 7, bothInner),
            // r-expr-1b/arith-overflow-promotion: CSng(1) / CSng(3) is 7 (Double), inner is VT_R4.
            (OperandKind.Single, OperandKind.Single) => new(OperandKind.Double, 7, false),
            // r-q47-bigint-expr-edges/bi-select-arith-dao-ado-accdb, r-def-expr-sql/expr-bigint-stored-arith (#364/#369),
            // r-q129-expr-funcs/scalar-decimal-and-null-args-accdb (bg_div: CBig / D2 -> Type 16 BigInt, inner VarType 14):
            (OperandKind.BigInt, OperandKind.LongLiteral)
                or (OperandKind.BigInt, OperandKind.StoredDecimal)
                or (OperandKind.StoredDecimal, OperandKind.BigInt) => new(OperandKind.BigInt, 16, false),
            // r-q129-expr-funcs/scalar-decimal-and-null-args-{accdb,mdb} (dm_sng_div, dm_dbl_div, dm_cur_div):
            // StoredDecimal / (Single | Double | Currency) projects Field.Type 7 (Double), inner VarType 14 (Decimal).
            (OperandKind.StoredDecimal, OperandKind.Single or OperandKind.Double or OperandKind.Currency)
                or (OperandKind.Single or OperandKind.Double or OperandKind.Currency, OperandKind.StoredDecimal) => new(OperandKind.Double, 7, false),
            // r-q129-expr-funcs/scalar-decimal-and-null-args-{accdb,mdb} (dec_d2_div_d4, dec_d4_div_d2, ars_ado_d2_d4):
            (OperandKind.StoredDecimal, OperandKind.StoredDecimal) => CombineStoredDecimals(left, right, bothInner),
            // r-fix-wire-ado/fields-meta-decimal-expressions (x3: N / 2), r-q129 (dm_byte/int/lng/bool/dt/txtnum_div, dp_div/ldiv, dec_lit_div):
            (OperandKind.StoredDecimal, var rk) when IsDecimalCompatibleScalar(rk) =>
                new(OperandKind.StoredDecimal, 20, bothInner, DecimalPrecision: left.DecimalPrecision, DecimalScale: left.DecimalScale),
            (var lk, OperandKind.StoredDecimal) when IsDecimalCompatibleScalar(lk) =>
                new(OperandKind.StoredDecimal, 20, bothInner, DecimalPrecision: right.DecimalPrecision, DecimalScale: right.DecimalScale),
            (OperandKind.StoredDecimal, var rk) when IsDecimalWideningScalar(rk) =>
                new(OperandKind.StoredDecimal, 20, bothInner, DecimalPrecision: 28, DecimalScale: left.DecimalScale),
            (var lk, OperandKind.StoredDecimal) when IsDecimalWideningScalar(lk) =>
                new(OperandKind.StoredDecimal, 20, bothInner, DecimalPrecision: 28, DecimalScale: right.DecimalScale),
            _ => StaticTypeResult.Unknown,
        };

        private static StaticTypeResult StaticIntegerDivide(StaticTypeResult left, StaticTypeResult right, bool bothInner) => (left.Kind, right.Kind) switch
        {
            // r-expr-1b/meta-conversion-field-types, r-expr-1/b-intdiv-mod, r-expr-1b/arith-intdiv-mod-types, r-expr-1b/op-precedence,
            // r-sql-13b/agg-expression-composition, r-expr-1/b-fixed-point-fidelity, r-fix-expr-sql/dec-fixed-point-fidelity,
            // r-expr-1b/op-plus-amp-precedence-and-types, r-def-expr-sql/expr-operator-spellings,
            // r-q129-expr-funcs/scalar-decimal-and-null-args-{accdb,mdb} (dec_d2_idiv_d4, dec_lit_idiv, dec_r_idiv_lit): \ is 4 (Long).
            (OperandKind.LongLiteral, OperandKind.LongLiteral)
                or (OperandKind.LongLiteral, OperandKind.Long)
                or (OperandKind.Long, OperandKind.LongLiteral)
                or (OperandKind.LongLiteral, OperandKind.Double)
                or (OperandKind.Double, OperandKind.Long)
                or (OperandKind.LongLiteral, OperandKind.DecimalLiteral)
                or (OperandKind.DecimalLiteral, OperandKind.LongLiteral)
                or (OperandKind.LongLiteral, OperandKind.CByte)
                or (OperandKind.Integer, OperandKind.LongLiteral)
                or (OperandKind.BooleanLiteral, OperandKind.LongLiteral)
                or (OperandKind.Currency, OperandKind.LongLiteral)
                or (OperandKind.Single, OperandKind.LongLiteral)
                or (OperandKind.StoredDecimal, OperandKind.LongLiteral)
                or (OperandKind.LongLiteral, OperandKind.StoredDecimal)
                or (OperandKind.StoredDecimal, OperandKind.StoredDecimal)
                or (OperandKind.LongLiteral, OperandKind.Text)
                or (OperandKind.Text, OperandKind.Text) => new(OperandKind.Long, 4, bothInner),
            (OperandKind.StoredDecimal, var rk) when IsDecimalCompatibleScalar(rk) || IsDecimalWideningScalar(rk) => new(OperandKind.Long, 4, bothInner),
            (var lk, OperandKind.StoredDecimal) when IsDecimalCompatibleScalar(lk) || IsDecimalWideningScalar(lk) => new(OperandKind.Long, 4, bothInner),
            // r-expr-1b/arith-intdiv-mod-types: CByte(7) \ CByte(2) and CInt(7) \ CInt(2) are 4 (Long); oleaut32 VarIdiv returns VT_I2.
            (OperandKind.CByte, OperandKind.CByte)
                or (OperandKind.Integer, OperandKind.Integer) => new(OperandKind.Long, 4, false),
            // r-q47-bigint-expr-edges/bi-select-arith-dao-ado-accdb, bi-select-arith-overflow-accdb: B \ 2 and B \ -1 are 16 (BigInt).
            (OperandKind.BigInt, OperandKind.LongLiteral) => new(OperandKind.BigInt, 16, bothInner),
            _ => StaticTypeResult.Unknown,
        };

        private static StaticTypeResult StaticModulo(StaticTypeResult left, StaticTypeResult right, bool bothInner) => (left.Kind, right.Kind) switch
        {
            // r-expr-1b/meta-conversion-field-types, r-expr-1/b-intdiv-mod, r-expr-1b/arith-intdiv-mod-types, r-expr-1b/op-precedence,
            // r-sql-13b/agg-expression-composition, r-sql-13b/group-expression-forms, r-expr-1b/op-plus-amp-precedence-and-types,
            // r-def-expr-sql/expr-operator-spellings, r-q129 (dec_d2_mod_d4, dec_lit_mod, dec_r_mod_lit): Mod is 4 (Long).
            (OperandKind.LongLiteral, OperandKind.LongLiteral)
                or (OperandKind.LongLiteral, OperandKind.Long)
                or (OperandKind.Long, OperandKind.LongLiteral)
                or (OperandKind.Long, OperandKind.Long)
                or (OperandKind.LongLiteral, OperandKind.Double)
                or (OperandKind.Double, OperandKind.LongLiteral)
                or (OperandKind.LongLiteral, OperandKind.DecimalLiteral)
                or (OperandKind.DecimalLiteral, OperandKind.LongLiteral)
                or (OperandKind.LongLiteral, OperandKind.CByte)
                or (OperandKind.Integer, OperandKind.LongLiteral)
                or (OperandKind.BooleanLiteral, OperandKind.LongLiteral)
                or (OperandKind.Currency, OperandKind.LongLiteral)
                or (OperandKind.Single, OperandKind.LongLiteral)
                or (OperandKind.StoredDecimal, OperandKind.LongLiteral)
                or (OperandKind.LongLiteral, OperandKind.StoredDecimal)
                or (OperandKind.StoredDecimal, OperandKind.StoredDecimal)
                or (OperandKind.Date, OperandKind.LongLiteral)
                or (OperandKind.Text, OperandKind.Text) => new(OperandKind.Long, 4, bothInner),
            (OperandKind.StoredDecimal, var rk) when IsDecimalCompatibleScalar(rk) || IsDecimalWideningScalar(rk) => new(OperandKind.Long, 4, bothInner),
            (var lk, OperandKind.StoredDecimal) when IsDecimalCompatibleScalar(lk) || IsDecimalWideningScalar(lk) => new(OperandKind.Long, 4, bothInner),
            // r-expr-1b/arith-intdiv-mod-types: CByte(7) Mod CByte(2) and CInt(7) Mod CInt(2) are 4 (Long); oleaut32 VarMod returns VT_I2.
            (OperandKind.CByte, OperandKind.CByte)
                or (OperandKind.Integer, OperandKind.Integer) => new(OperandKind.Long, 4, false),
            // r-q47-bigint-expr-edges/bi-select-arith-dao-ado-accdb, bi-select-arith-overflow-accdb: B Mod 7 and B Mod -1 are 16 (BigInt).
            (OperandKind.BigInt, OperandKind.LongLiteral) => new(OperandKind.BigInt, 16, bothInner),
            _ => StaticTypeResult.Unknown,
        };

        private static StaticTypeResult StaticAdd(StaticTypeResult left, StaticTypeResult right, bool bothInner)
        {
            if (left.Kind == OperandKind.LongLiteral && right.Kind == OperandKind.LongLiteral
                && left.LiteralLong is long a && right.LiteralLong is long b)
            {
                // r-expr-1b/meta-conversion-field-types, r-expr-1/b-integer-widening, r-expr-1b/op-precedence,
                // r-def-expr-sql/expr-operator-spellings: Int32 literal + Int32 literal is 4 when sum fits Int32, else 7 (2147483647 + 1).
                long sum = a + b;
                return FitsInt32(sum)
                    ? new(OperandKind.Long, 4, bothInner)
                    : new(OperandKind.Double, 7, bothInner);
            }
            return (left.Kind, right.Kind) switch
            {
                // r-expr-1b/arith-overflow-promotion, r-expr-1b/op-plus-amp-precedence-and-types, r-def-expr-sql/expr-operator-spellings:
                // True + True is 3 (Integer).
                (OperandKind.BooleanLiteral, OperandKind.BooleanLiteral) => new(OperandKind.Integer, 3, true),
                // r-expr-1b/meta-conversion-field-types, r-expr-1/b-mixed-precedence, r-fix-expr-sql/dec-mixed-precedence:
                // True + 0 and Y + 1 are 4 (Long).
                (OperandKind.BooleanLiteral, OperandKind.LongLiteral)
                    or (OperandKind.YesNo, OperandKind.LongLiteral) => new(OperandKind.Long, 4, true),
                // r-expr-1/b-mixed-precedence, r-fix-expr-sql/dec-mixed-precedence, r-expr-1/b-integer-widening,
                // r-expr-1b/meta-conversion-field-types, r-expr-1b/arith-overflow-promotion: narrow integer sums are 4 (Long);
                // oleaut32 VarAdd returns VT_UI1 or VT_I2 when within narrow range.
                (OperandKind.Byte, OperandKind.Byte)
                    or (OperandKind.Byte, OperandKind.CByte)
                    or (OperandKind.CByte, OperandKind.CByte)
                    or (OperandKind.Byte, OperandKind.Integer)
                    or (OperandKind.Integer, OperandKind.Byte)
                    or (OperandKind.Integer, OperandKind.Integer) => new(OperandKind.Long, 4, false),
                // r-expr-1/b-integer-widening, r-expr-1/a-parameter-inputs, r-expr-1/bind-names-and-literals,
                // r-fix-expr-sql/stored-null-iif, r-sql-13b/order-position-forms, r-sql-13b/group-expression-forms,
                // r-q-expr-sql/bind-param-fresh-open: Long-wide integer additions are 4 (Long).
                (OperandKind.Byte, OperandKind.LongLiteral)
                    or (OperandKind.Integer, OperandKind.LongLiteral)
                    or (OperandKind.Integer, OperandKind.Long)
                    or (OperandKind.Long, OperandKind.LongLiteral)
                    or (OperandKind.LongLiteral, OperandKind.Long)
                    or (OperandKind.Long, OperandKind.Long) => new(OperandKind.Long, 4, bothInner),
                // r-q47-bigint-expr-edges/bi-select-arith-dao-ado-accdb, bi-select-arith-overflow-accdb,
                // r-expr-1/b-integer-widening (#330 LL + CLng(1)): B + 1, B + B, and B + CLng(1) are 16 (BigInt).
                (OperandKind.BigInt, OperandKind.BigInt)
                    or (OperandKind.BigInt, OperandKind.LongLiteral)
                    or (OperandKind.BigInt, OperandKind.Long) => new(OperandKind.BigInt, 16, bothInner),
                // r-expr-1/b-integer-widening (calls 106[0].1[1].1, 106[1].1[1].1: LL + 0.5),
                // r-def-expr-sql/expr-bigint-stored-arith (calls 107[0].1[0].1, 147[0].1[0].1, 227[0].1[0].1: B + 1.5),
                // r-fix-expr-sql/bigint-stored-arith (calls 177, 287, 397, 507): BigInt + DecimalLiteral is 16 (BigInt);
                // inner VarType is 14 (VT_DECIMAL), so InnerMatchesDao stays false.
                (OperandKind.BigInt, OperandKind.DecimalLiteral) => new(OperandKind.BigInt, 16, false),
                // r-expr-1/b-fixed-point-fidelity, r-expr-1b/meta-conversion-field-types, r-expr-1/b-mixed-precedence,
                // r-fix-expr-sql/dec-mixed-precedence: Currency + Currency/Long is 5 (Currency).
                (OperandKind.Currency, OperandKind.Currency)
                    or (OperandKind.Currency, OperandKind.LongLiteral)
                    or (OperandKind.Currency, OperandKind.Long)
                    or (OperandKind.Long, OperandKind.Currency) => new(OperandKind.Currency, 5, bothInner),
                // r-expr-1/b-mixed-precedence, r-fix-expr-sql/dec-mixed-precedence: C + D and D + C are 5 (Currency);
                // oleaut32 VarAdd(VT_CY, VT_R8) returns VT_R8.
                (OperandKind.Currency, OperandKind.Double)
                    or (OperandKind.Double, OperandKind.Currency) => new(OperandKind.Currency, 5, false),
                // r-expr-1/b-fixed-point-fidelity, r-fix-expr-sql/dec-fixed-point-fidelity: CCur(...) + 0.00001 is 20 (Decimal).
                (OperandKind.Currency, OperandKind.DecimalLiteral) => new(OperandKind.DecimalLiteral, 20, bothInner),
                // r-expr-1b/arith-overflow-promotion: CSng(1) + CSng(2) is 7 (Double); oleaut32 VarAdd(VT_R4, VT_R4) returns VT_R4.
                (OperandKind.Single, OperandKind.Single) => new(OperandKind.Double, 7, false),
                // r-expr-1/b-mixed-precedence, r-fix-expr-sql/dec-mixed-precedence, r-expr-1b/arith-overflow-promotion,
                // r-sql-13b/agg-expression-composition, r-expr-1/e-eager-failures, r-q-expr-sql/e-row-arms,
                // r-def-expr-sql/expr-financial-ppmt-ipmt-pmt (PPmt + IPmt): floating additions are 7 (Double).
                (OperandKind.Single, OperandKind.Long)
                    or (OperandKind.Long, OperandKind.Single)
                    or (OperandKind.Single, OperandKind.Double)
                    or (OperandKind.Double, OperandKind.Single)
                    or (OperandKind.Double, OperandKind.Double)
                    or (OperandKind.Double, OperandKind.LongLiteral)
                    or (OperandKind.Double, OperandKind.Long)
                    or (OperandKind.Long, OperandKind.Double)
                    or (OperandKind.Double, OperandKind.Integer)
                    or (OperandKind.Integer, OperandKind.Double) => new(OperandKind.Double, 7, bothInner),
                // r-expr-1b/arith-overflow-promotion: 0.1 + 0.2 and 1 + 0.5 are 20 (Decimal).
                (OperandKind.DecimalLiteral, OperandKind.DecimalLiteral)
                    or (OperandKind.LongLiteral, OperandKind.DecimalLiteral) => new(OperandKind.DecimalLiteral, 20, true),
                // r-q129-expr-funcs/scalar-decimal-and-null-args-accdb (bg_add, bg_radd): BigInt + StoredDecimal -> Type 16 (BigInt), inner VarType 14.
                (OperandKind.BigInt, OperandKind.StoredDecimal)
                    or (OperandKind.StoredDecimal, OperandKind.BigInt) => new(OperandKind.BigInt, 16, false),
                // r-expr-1/b-mixed-precedence, r-fix-expr-sql/dec-mixed-precedence, r-fix-expr-sql/dec-fixed-point-fidelity,
                // r-q129-expr-funcs/scalar-decimal-and-null-args-{accdb,mdb} (dm_sng_add, dm_dbl_add):
                // StoredDecimal + Single/Double is 7 (Double); inner VarAdd with Decimal is VT_DECIMAL.
                (OperandKind.StoredDecimal, OperandKind.Single or OperandKind.Double)
                    or (OperandKind.Single or OperandKind.Double, OperandKind.StoredDecimal) => new(OperandKind.Double, 7, false),
                // r-expr-1/b-mixed-precedence (calls 10[0].1[14].1, 10[0].1[15].1: M Decimal(38,0) + C / C + M -> Type 20;
                // Vals.M is Null in that record, so InnerMatchesDao stays false and static DecimalScale stays unset):
                (OperandKind.StoredDecimal, OperandKind.Currency)
                    when left.DecimalPrecision > 28 =>
                    new(OperandKind.Unknown, 20, false),
                (OperandKind.Currency, OperandKind.StoredDecimal)
                    when right.DecimalPrecision > 28 =>
                    new(OperandKind.Unknown, 20, false),
                // r-fix-expr-sql/dec-mixed-precedence, r-q129 (dm_cur_add, dm_byte/int/lng/bool/dt/txtnum_add):
                (OperandKind.StoredDecimal, OperandKind.Currency) =>
                    new(OperandKind.StoredDecimal, 20, bothInner, DecimalPrecision: 28, DecimalScale: (byte)Math.Max(left.DecimalScale ?? 0, (byte)4)),
                (OperandKind.Currency, OperandKind.StoredDecimal) =>
                    new(OperandKind.StoredDecimal, 20, bothInner, DecimalPrecision: 28, DecimalScale: (byte)Math.Max(right.DecimalScale ?? 0, (byte)4)),
                (OperandKind.StoredDecimal, OperandKind.StoredDecimal) => CombineStoredDecimals(left, right, bothInner),
                (OperandKind.StoredDecimal, var rk) when IsDecimalCompatibleScalar(rk) =>
                    new(OperandKind.StoredDecimal, 20, bothInner, DecimalPrecision: left.DecimalPrecision, DecimalScale: left.DecimalScale),
                (var lk, OperandKind.StoredDecimal) when IsDecimalCompatibleScalar(lk) =>
                    new(OperandKind.StoredDecimal, 20, bothInner, DecimalPrecision: right.DecimalPrecision, DecimalScale: right.DecimalScale),
                (OperandKind.StoredDecimal, var rk) when IsDecimalWideningScalar(rk) =>
                    new(OperandKind.StoredDecimal, 20, bothInner, DecimalPrecision: 28, DecimalScale: left.DecimalScale),
                (var lk, OperandKind.StoredDecimal) when IsDecimalWideningScalar(lk) =>
                    new(OperandKind.StoredDecimal, 20, bothInner, DecimalPrecision: 28, DecimalScale: right.DecimalScale),
                // r-expr-1/b-mixed-precedence, r-fix-expr-sql/dec-mixed-precedence, r-expr-1b/op-plus-amp-precedence-and-types,
                // r-expr-1/c-date-payloads, r-def-expr-sql/expr-literals-date-forms: Date + number/Date/Text is 8 (Date).
                (OperandKind.Date, OperandKind.LongLiteral)
                    or (OperandKind.LongLiteral, OperandKind.Date)
                    or (OperandKind.Date, OperandKind.Currency)
                    or (OperandKind.Date, OperandKind.Date)
                    or (OperandKind.Date, OperandKind.Text) => new(OperandKind.Date, 8, bothInner),
                // r-expr-1b/op-plus-amp-precedence-and-types, r-def-expr-sql/expr-literals-date-forms: #1/1/2000# + 0.5 is 20 (Decimal).
                (OperandKind.Date, OperandKind.DecimalLiteral) => new(OperandKind.DecimalLiteral, 20, bothInner),
                // r-expr-1/b-plus-versus-concat, r-expr-1b/op-plus-amp-precedence-and-types, r-fix-expr-sql/stored-null-iif,
                // r-expr-1b/meta-memo-functions, r-def-expr-sql/expr-operator-spellings: Text + Text and Memo + Text are 10 (Text).
                (OperandKind.Text, OperandKind.Text)
                    or (OperandKind.Memo, OperandKind.Text) => new(OperandKind.Text, 10, bothInner),
                // r-expr-1/b-plus-versus-concat, r-expr-1b/op-plus-amp-precedence-and-types, r-expr-1b/cmp-stored-lanes,
                // r-expr-1b/cond-iif-forms (#407, #455), r-def-expr-sql/expr-operator-spellings: Text + number/Boolean is 7 (Double).
                (OperandKind.Text, OperandKind.LongLiteral)
                    or (OperandKind.LongLiteral, OperandKind.Text)
                    or (OperandKind.Long, OperandKind.Text)
                    or (OperandKind.Text, OperandKind.Double)
                    or (OperandKind.BooleanLiteral, OperandKind.Text) => new(OperandKind.Double, 7, bothInner),
                // r-expr-1/b-plus-versus-concat (calls 102[0].1[0].1, 110[0].1[0].1, 148[0].1[0].1, 156[0].1[0].1):
                // [pe] + 7 and [pe] + [pe] over undeclared parameter [pe] are 7 (Double).
                (OperandKind.UndeclaredParameter, OperandKind.LongLiteral)
                    or (OperandKind.UndeclaredParameter, OperandKind.UndeclaredParameter) => new(OperandKind.Double, 7, false),
                _ => StaticTypeResult.Unknown,
            };
        }

        private static StaticTypeResult StaticSubtract(StaticTypeResult left, StaticTypeResult right, bool bothInner)
        {
            if (left.Kind == OperandKind.LongLiteral && right.Kind == OperandKind.LongLiteral
                && left.LiteralLong is long a && right.LiteralLong is long b)
            {
                // r-expr-1b/op-precedence, r-expr-1b/arith-overflow-promotion: Int32 literal - Int32 literal is 4 when difference fits Int32,
                // else 7 (-2147483648 - 1, VT_R8 Double).
                long diff = a - b;
                return FitsInt32(diff)
                    ? new(OperandKind.Long, 4, bothInner)
                    : new(OperandKind.Double, 7, bothInner);
            }
            return (left.Kind, right.Kind) switch
            {
                // r-expr-1b/arith-overflow-promotion: True - True is 3 (Integer).
                (OperandKind.BooleanLiteral, OperandKind.BooleanLiteral) => new(OperandKind.Integer, 3, true),
                // r-expr-1b/arith-overflow-promotion, r-expr-1/b-integer-widening: narrow integer differences are 4 (Long);
                // oleaut32 VarSub returns VT_UI1 or VT_I2 when within narrow range.
                (OperandKind.CByte, OperandKind.CByte)
                    or (OperandKind.Byte, OperandKind.CByte)
                    or (OperandKind.Integer, OperandKind.Integer) => new(OperandKind.Long, 4, false),
                // r-expr-1/b-integer-widening: (B - CByte(255)) - CByte(1) is 4 (Long); propagates left's InnerMatchesDao.
                (OperandKind.Long, OperandKind.CByte) => new(OperandKind.Long, 4, left.InnerMatchesDao),
                // r-expr-1b/op-precedence: (10 - 3) - 2 is 4 (Long);
                // r-expr-1b/arith-overflow-promotion (call 32[0].1[0].1: CLng(-2147483648) - CLng(1)): Long - Long is 4 (Long);
                // evidence/r-q82-ready-gate/sql-arith-long-double-sub-and-sum-diff-accdb (1361c6c8ec.a1 rsB call 18[7], 20, rsC call 25[1], 27):
                // SShort - 1 (Integer - LongLiteral) is 4 (Long, Size 4, VT_I4) and Sum(SShort - 1) is 7 (Double, Size 8, VT_R8).
                (OperandKind.Integer, OperandKind.LongLiteral)
                    or (OperandKind.Long, OperandKind.LongLiteral)
                    or (OperandKind.Long, OperandKind.Long) => new(OperandKind.Long, 4, bothInner),
                // r-q47-bigint-expr-edges/bi-select-arith-dao-ado-accdb, bi-select-arith-overflow-accdb: B - 1 is 16 (BigInt).
                (OperandKind.BigInt, OperandKind.LongLiteral) => new(OperandKind.BigInt, 16, bothInner),
                // r-expr-1/b-fixed-point-fidelity: Currency - Currency is 5 (Currency).
                (OperandKind.Currency, OperandKind.Currency) => new(OperandKind.Currency, 5, bothInner),
                // r-expr-1/b-floating-fidelity: Double - Double and Single - Double are 7 (Double);
                // evidence/r-q82-ready-gate/sql-arith-long-double-sub-and-sum-diff-accdb (1361c6c8ec.a1 rsA calls 9-13, rsB calls 16-20, rsC calls 23-27):
                // 1 - Discount (LongLiteral - Double), Discount - 1 (Double - LongLiteral), and SSingle - 1 (Single - LongLiteral)
                // are 7 (Double, Size 8, VT_R8), and Sum(...) over them and over Price/Fee * (1 - Discount) are 7 (Double, Size 8, VT_R8).
                (OperandKind.Double, OperandKind.Double)
                    or (OperandKind.Single, OperandKind.Double)
                    or (OperandKind.LongLiteral, OperandKind.Double)
                    or (OperandKind.Double, OperandKind.LongLiteral)
                    or (OperandKind.Single, OperandKind.LongLiteral) => new(OperandKind.Double, 7, bothInner),
                // r-q129-expr-funcs/scalar-decimal-and-null-args-accdb (bg_sub): BigInt - StoredDecimal -> Type 16 (BigInt), inner VarType 14.
                (OperandKind.BigInt, OperandKind.StoredDecimal)
                    or (OperandKind.StoredDecimal, OperandKind.BigInt) => new(OperandKind.BigInt, 16, false),
                // r-q129-expr-funcs/scalar-decimal-and-null-args-{accdb,mdb} (dm_sng_sub, dm_dbl_sub):
                (OperandKind.StoredDecimal, OperandKind.Single or OperandKind.Double)
                    or (OperandKind.Single or OperandKind.Double, OperandKind.StoredDecimal) => new(OperandKind.Double, 7, false),
                // r-q-expr-sql/dec-scale-compare, r-q129 (dec_d2_sub_d4, dec_d4_sub_d2, dm_cur/byte/int/lng/bool/dt/txtnum_sub, dp_sub/lsub, dec_lit_sub):
                (OperandKind.StoredDecimal, OperandKind.StoredDecimal) => CombineStoredDecimals(left, right, bothInner),
                (OperandKind.StoredDecimal, OperandKind.Currency)
                    when left.DecimalPrecision > 28 =>
                    new(OperandKind.Unknown, 20, false),
                (OperandKind.Currency, OperandKind.StoredDecimal)
                    when right.DecimalPrecision > 28 =>
                    new(OperandKind.Unknown, 20, false),
                (OperandKind.StoredDecimal, OperandKind.Currency) =>
                    new(OperandKind.StoredDecimal, 20, bothInner, DecimalPrecision: 28, DecimalScale: (byte)Math.Max(left.DecimalScale ?? 0, (byte)4)),
                (OperandKind.Currency, OperandKind.StoredDecimal) =>
                    new(OperandKind.StoredDecimal, 20, bothInner, DecimalPrecision: 28, DecimalScale: (byte)Math.Max(right.DecimalScale ?? 0, (byte)4)),
                (OperandKind.StoredDecimal, var rk) when IsDecimalCompatibleScalar(rk) =>
                    new(OperandKind.StoredDecimal, 20, bothInner, DecimalPrecision: left.DecimalPrecision, DecimalScale: left.DecimalScale),
                (var lk, OperandKind.StoredDecimal) when IsDecimalCompatibleScalar(lk) =>
                    new(OperandKind.StoredDecimal, 20, bothInner, DecimalPrecision: right.DecimalPrecision, DecimalScale: right.DecimalScale),
                (OperandKind.StoredDecimal, var rk) when IsDecimalWideningScalar(rk) =>
                    new(OperandKind.StoredDecimal, 20, bothInner, DecimalPrecision: 28, DecimalScale: left.DecimalScale),
                (var lk, OperandKind.StoredDecimal) when IsDecimalWideningScalar(lk) =>
                    new(OperandKind.StoredDecimal, 20, bothInner, DecimalPrecision: 28, DecimalScale: right.DecimalScale),
                // r-expr-1/b-mixed-precedence, r-fix-expr-sql/dec-mixed-precedence, r-expr-1b/arith-overflow-promotion,
                // r-expr-1/c-date-payloads, r-def-expr-sql/expr-literals-date-forms: Date - Date is 7 (Double).
                (OperandKind.Date, OperandKind.Date) => new(OperandKind.Double, 7, bothInner),
                // r-expr-1/c-date-payloads, r-expr-1b/op-plus-amp-precedence-and-types: Date - Long/Text is 8 (Date).
                (OperandKind.Date, OperandKind.LongLiteral)
                    or (OperandKind.Date, OperandKind.Text) => new(OperandKind.Date, 8, bothInner),
                // r-expr-1b/op-plus-amp-precedence-and-types: #1/1/2000# - 0.5 is 20 (Decimal).
                (OperandKind.Date, OperandKind.DecimalLiteral) => new(OperandKind.DecimalLiteral, 20, bothInner),
                // r-expr-1/b-plus-versus-concat, r-expr-1b/op-plus-amp-precedence-and-types, r-def-expr-sql/expr-operator-spellings:
                // Text subtraction is 7 (Double).
                (OperandKind.Text, OperandKind.Text)
                    or (OperandKind.Text, OperandKind.LongLiteral)
                    or (OperandKind.LongLiteral, OperandKind.Text) => new(OperandKind.Double, 7, bothInner),
                _ => StaticTypeResult.Unknown,
            };
        }

        private static StaticTypeResult StaticMultiply(StaticTypeResult left, StaticTypeResult right, bool bothInner)
        {
            if (left.Kind == OperandKind.LongLiteral && right.Kind == OperandKind.LongLiteral
                && left.LiteralLong is long a && right.LiteralLong is long b)
            {
                // r-expr-1b/arith-overflow-promotion, r-expr-1b/op-precedence, r-def-expr-sql/expr-operator-spellings:
                // Int32 literal * Int32 literal is 4 when product fits Int32, else 7 (65536 * 65536, 2147483647 * 2).
                long prod = a * b;
                return FitsInt32(prod)
                    ? new(OperandKind.Long, 4, bothInner)
                    : new(OperandKind.Double, 7, bothInner);
            }
            return (left.Kind, right.Kind) switch
            {
                // r-expr-1b/arith-overflow-promotion, r-def-expr-sql/expr-operator-spellings: True * True is 3 (Integer).
                (OperandKind.BooleanLiteral, OperandKind.BooleanLiteral) => new(OperandKind.Integer, 3, true),
                // r-expr-1/b-mixed-precedence, r-fix-expr-sql/dec-mixed-precedence, r-expr-1/b-integer-widening,
                // r-expr-1b/arith-overflow-promotion: narrow integer products are 4 (Long); oleaut32 VarMul returns VT_UI1/VT_I2 when in range.
                (OperandKind.YesNo, OperandKind.YesNo)
                    or (OperandKind.Byte, OperandKind.CByte)
                    or (OperandKind.Integer, OperandKind.Integer) => new(OperandKind.Long, 4, false),
                // r-expr-1b/arith-overflow-promotion, r-fix-expr-sql/parameter-lifecycle-no-requery-argument, r-expr-1b/op-precedence,
                // r-expr-1/b-integer-widening: Long-wide integer products are 4 (Long).
                (OperandKind.CByte, OperandKind.LongLiteral)
                    or (OperandKind.Integer, OperandKind.LongLiteral)
                    or (OperandKind.Long, OperandKind.LongLiteral)
                    or (OperandKind.Long, OperandKind.Long) => new(OperandKind.Long, 4, bothInner),
                // r-q47-bigint-expr-edges/bi-select-arith-dao-ado-accdb, bi-select-arith-overflow-accdb, r-def-expr-sql/expr-bigint-stored-arith:
                // B * 2 and B * B are 16 (BigInt).
                (OperandKind.BigInt, OperandKind.BigInt)
                    or (OperandKind.BigInt, OperandKind.LongLiteral) => new(OperandKind.BigInt, 16, bothInner),
                // r-expr-1/b-fixed-point-fidelity, r-fix-expr-sql/dec-fixed-point-fidelity, r-expr-1b/arith-overflow-promotion:
                // Currency * Currency/LongLiteral is 5 (Currency).
                (OperandKind.Currency, OperandKind.Currency)
                    or (OperandKind.Currency, OperandKind.LongLiteral)
                    or (OperandKind.LongLiteral, OperandKind.Currency)
                    or (OperandKind.Currency, OperandKind.Long)
                    or (OperandKind.Long, OperandKind.Currency) => new(OperandKind.Currency, 5, bothInner),
                // r-expr-1/b-mixed-precedence, r-fix-expr-sql/dec-mixed-precedence: Currency * Double is 7 (Double).
                (OperandKind.Currency, OperandKind.Double)
                    or (OperandKind.Double, OperandKind.Currency) => new(OperandKind.Double, 7, bothInner),
                // r-q129-expr-funcs/scalar-decimal-and-null-args-accdb (bg_mul): BigInt * StoredDecimal -> Type 16 (BigInt), inner VarType 14.
                (OperandKind.BigInt, OperandKind.StoredDecimal)
                    or (OperandKind.StoredDecimal, OperandKind.BigInt) => new(OperandKind.BigInt, 16, false),
                // r-expr-1b/arith-overflow-promotion, r-fix-expr-sql/dec-fixed-point-fidelity,
                // r-q129-expr-funcs/scalar-decimal-and-null-args-{accdb,mdb} (dm_sng_mul, dm_dbl_mul, dm_cur_mul):
                // StoredDecimal * (Single | Double | Currency) projects Field.Type 7 (Double), inner VarType 14 (Decimal).
                (OperandKind.Currency, OperandKind.DecimalLiteral)
                    or (OperandKind.StoredDecimal, OperandKind.Single or OperandKind.Double or OperandKind.Currency)
                    or (OperandKind.Single or OperandKind.Double or OperandKind.Currency, OperandKind.StoredDecimal) => new(OperandKind.Double, 7, false),
                // r-expr-1/b-mixed-precedence, r-fix-expr-sql/dec-mixed-precedence, r-expr-1/b-floating-fidelity,
                // r-expr-1b/arith-overflow-promotion, r-expr-1b/op-precedence, r-expr-1b/rnd-seeded-sequences:
                // floating products are 7 (Double).
                (OperandKind.Single, OperandKind.Long)
                    or (OperandKind.Long, OperandKind.Single)
                    or (OperandKind.Single, OperandKind.LongLiteral)
                    or (OperandKind.LongLiteral, OperandKind.Single)
                    or (OperandKind.Double, OperandKind.Double)
                    or (OperandKind.Double, OperandKind.LongLiteral)
                    or (OperandKind.LongLiteral, OperandKind.Double)
                    or (OperandKind.Double, OperandKind.Long)
                    or (OperandKind.Long, OperandKind.Double) => new(OperandKind.Double, 7, bothInner),
                // r-sql-13b/agg-expression-composition: Sum(v) * 1.5 is 7 (Double); oleaut32 VarMul(VT_R8, VT_DECIMAL) returns VT_DECIMAL.
                (OperandKind.Double, OperandKind.DecimalLiteral) => new(OperandKind.Double, 7, false),
                // r-expr-1b/arith-overflow-promotion (0.1 * 3), r-ado-1b/fields-meta-expressions (e2: L * 1.5): 20 (Decimal).
                (OperandKind.DecimalLiteral, OperandKind.LongLiteral)
                    or (OperandKind.Long, OperandKind.DecimalLiteral) => new(OperandKind.DecimalLiteral, 20, bothInner),
                // r-fix-wire-ado/fields-meta-decimal-expressions (x2: N * 1.5 -> Type 5 ADO / 7 DAO Double):
                (OperandKind.StoredDecimal, OperandKind.DecimalLiteral) when left.DecimalScale == 4 => new(OperandKind.Double, 7, false),
                // r-q-expr-sql/dec-scale-compare (c * 1: DECIMAL(28,28) * 1 -> Double Type 7):
                (OperandKind.StoredDecimal, OperandKind.LongLiteral) when left.DecimalScale == 28 => new(OperandKind.Double, 7, false),
                // r-fix-wire-ado/create-fdec-dao-put, r-fix-expr-sql/dec-mixed-precedence, r-q129 (dec_d2_mul_d4, dm_byte/int/lng/bool/dt/txtnum_mul, dec_lit_mul):
                (OperandKind.StoredDecimal, OperandKind.StoredDecimal) => CombineStoredDecimals(left, right, bothInner),
                (OperandKind.StoredDecimal, var rk) when IsDecimalCompatibleScalar(rk) =>
                    new(OperandKind.StoredDecimal, 20, bothInner, DecimalPrecision: left.DecimalPrecision, DecimalScale: left.DecimalScale),
                (var lk, OperandKind.StoredDecimal) when IsDecimalCompatibleScalar(lk) =>
                    new(OperandKind.StoredDecimal, 20, bothInner, DecimalPrecision: right.DecimalPrecision, DecimalScale: right.DecimalScale),
                (OperandKind.StoredDecimal, var rk) when IsDecimalWideningScalar(rk) =>
                    new(OperandKind.StoredDecimal, 20, bothInner, DecimalPrecision: 28, DecimalScale: left.DecimalScale),
                (var lk, OperandKind.StoredDecimal) when IsDecimalWideningScalar(lk) =>
                    new(OperandKind.StoredDecimal, 20, bothInner, DecimalPrecision: 28, DecimalScale: right.DecimalScale),
                // r-expr-1b/arith-overflow-promotion: #1/1/2000# * 2 is 7 (Double).
                (OperandKind.Date, OperandKind.LongLiteral) => new(OperandKind.Double, 7, bothInner),
                // r-expr-1/b-plus-versus-concat, r-expr-1b/op-plus-amp-precedence-and-types, r-def-expr-sql/expr-operator-spellings:
                // Text multiplication is 7 (Double).
                (OperandKind.Text, OperandKind.Text)
                    or (OperandKind.LongLiteral, OperandKind.Text) => new(OperandKind.Double, 7, bothInner),
                _ => StaticTypeResult.Unknown,
            };
        }

        private StaticTypeResult OperandOf(SyntaxNode node, GroupScope? group)
        {
            if (group is not null)
            {
                if (group.Aggregate(node) is { } agg)
                {
                    return AggregateOperand(agg);
                }
                if (group.KeyColumn(node) is { } keyColumn)
                {
                    return StoredOperand(keyColumn);
                }
                if (group.KeyStaticType(node) is { Kind: not OperandKind.Unknown } keyStatic)
                {
                    return keyStatic;
                }
            }
            switch (node.Kind)
            {
                case SyntaxKind.Literal:
                    return LiteralOperand(node);
                case SyntaxKind.Name when node.Text is { } name:
                    if (bound.ParameterList.Find(p => p.Is(name)) is { } parameter)
                    {
                        return ParameterOperand(parameter);
                    }
                    if (_scope.Resolve(name, out _) is { } binding)
                    {
                        return StoredOperand(binding.Column);
                    }
                    return StaticTypeResult.Unknown;
                default:
                    return StaticTypeOf(node, group);
            }
        }

        private static StaticTypeResult LiteralOperand(SyntaxNode node) => node.Literal switch
        {
            LiteralKind.Boolean => new(OperandKind.BooleanLiteral, null, true),
            LiteralKind.Date => new(OperandKind.Date, null, true),
            LiteralKind.Text => new(OperandKind.Text, null, true),
            LiteralKind.Guid => new(OperandKind.Guid, null, true),
            LiteralKind.Number when node.Value.Vt == (ushort)VarType.I2 => new(OperandKind.Integer, null, true),
            LiteralKind.Number when node.Value.Vt == (ushort)VarType.I4 => new(OperandKind.LongLiteral, null, true, node.Value.Int64),
            LiteralKind.Number when node.Value.Vt == (ushort)VarType.R8 => new(OperandKind.Double, null, true),
            LiteralKind.Number when node.Value.Vt == (ushort)VarType.Decimal => new(OperandKind.DecimalLiteral, null, true),
            _ => StaticTypeResult.Unknown,
        };

        private static StaticTypeResult StoredOperand(ColumnDescriptor column) => EffectiveType(column) switch
        {
            NativeTypes.Boolean => new(OperandKind.YesNo, null, true),
            NativeTypes.Byte => new(OperandKind.Byte, null, true),
            NativeTypes.Integer => new(OperandKind.Integer, null, true),
            NativeTypes.Long => new(OperandKind.Long, null, true),
            NativeTypes.BigInt => new(OperandKind.BigInt, null, true),
            NativeTypes.Currency => new(OperandKind.Currency, null, true),
            NativeTypes.Single => new(OperandKind.Single, null, true),
            NativeTypes.Double => new(OperandKind.Double, null, true),
            NativeTypes.DateTime => new(OperandKind.Date, null, true),
            NativeTypes.Text => new(OperandKind.Text, null, true),
            NativeTypes.Memo => new(OperandKind.Memo, null, true),
            NativeTypes.Guid => new(OperandKind.Guid, null, true),
            NativeTypes.Binary => new(OperandKind.Binary, null, true),
            NativeTypes.Ole => new(OperandKind.LongBinary, null, true),
            NativeTypes.ExtendedDateTime => new(OperandKind.DateTime2, null, true),
            NativeTypes.Numeric when column.CalculatedResultType is null => new(OperandKind.StoredDecimal, null, true, DecimalPrecision: column.NumericPrecision, DecimalScale: column.NumericScale),
            _ => StaticTypeResult.Unknown,
        };

        private static StaticTypeResult ParameterOperand(QueryParameter parameter) => !parameter.Declared
            ? new(OperandKind.UndeclaredParameter, null, false)
            : parameter.DaoType switch
            {
                2 => new(OperandKind.Byte, null, true),
                3 => new(OperandKind.Integer, null, true),
                4 => new(OperandKind.Long, null, true),
                5 => new(OperandKind.Currency, null, true),
                6 => new(OperandKind.Single, null, true),
                7 => new(OperandKind.Double, null, true),
                8 => new(OperandKind.Date, null, true),
                10 => new(OperandKind.Text, null, true),
                12 => new(OperandKind.Memo, null, true),
                19 => new(OperandKind.BigInt, null, true),
                _ => StaticTypeResult.Unknown,
            };

        private static StaticTypeResult AggregateOperand(AggregateSpec aggregate) => aggregate.FieldType switch
        {
            3 => new(OperandKind.Integer, null, true),
            4 => new(OperandKind.Long, null, true),
            5 => new(OperandKind.Currency, null, true),
            6 => new(OperandKind.Single, null, true),
            7 => new(OperandKind.Double, null, true),
            8 => new(OperandKind.Date, null, true),
            10 => new(OperandKind.Text, null, true),
            16 => new(OperandKind.BigInt, null, true),
            _ => StaticTypeResult.Unknown,
        };

        private static bool FitsInt32(long value) => value is >= int.MinValue and <= int.MaxValue;

        private bool IsIncompatibleBinaryGuidConditional(SyntaxNode root)
        {
            if (root is not { Kind: SyntaxKind.Call, Text: { } fn })
            {
                return false;
            }
            bool isIif = fn.Equals("IIf", StringComparison.OrdinalIgnoreCase) && root.Items.Count == 3;
            bool isSwitch = fn.Equals("Switch", StringComparison.OrdinalIgnoreCase) && root.Items.Count >= 2 && (root.Items.Count & 1) == 0;
            if (!isIif && !isSwitch)
            {
                return false;
            }
            bool hasBinOrGuid = false;
            bool hasNumericOrDate = false;
            int step = isSwitch ? 2 : 1;
            for (int i = 1; i < root.Items.Count; i += step)
            {
                SyntaxNode arm = root.Items[i];
                if (IsNullLiteral(arm))
                {
                    continue;
                }
                OperandKind k = OperandOf(arm, null).Kind;
                if (k is OperandKind.Binary or OperandKind.LongBinary or OperandKind.Guid)
                {
                    hasBinOrGuid = true;
                }
                else if (k is OperandKind.BooleanLiteral or OperandKind.YesNo
                    or OperandKind.Byte or OperandKind.CByte or OperandKind.Integer
                    or OperandKind.LongLiteral or OperandKind.Long or OperandKind.BigInt
                    or OperandKind.Currency or OperandKind.Single or OperandKind.Double
                    or OperandKind.Date or OperandKind.DecimalLiteral or OperandKind.StoredDecimal)
                {
                    hasNumericOrDate = true;
                }
            }
            // evidence/r-q126-order-agg-union/mixed-order-group-distinct-{accdb,mdb} (m27, m30, m32) and
            // evidence/r-q126-order-agg-union/agg-mixed-and-edge-types-{accdb,mdb} (a21..a24):
            // mixing Binary or GUID with numeric/Boolean/Date arms in IIf/Switch fails ACE 3464.
            return hasBinOrGuid && hasNumericOrDate;
        }

        private bool IsMixedBigIntStoredDecimalConditional(SyntaxNode root)
        {
            bool hasBigInt = false;
            bool hasStoredDecimal = false;
            WalkArms(root, ref hasBigInt, ref hasStoredDecimal);
            return hasBigInt && hasStoredDecimal;

            void WalkArms(SyntaxNode node, ref bool big, ref bool dec)
            {
                if (node is not { Kind: SyntaxKind.Call, Text: { } fn })
                {
                    return;
                }
                bool isIif = fn.Equals("IIf", StringComparison.OrdinalIgnoreCase) && node.Items.Count == 3;
                bool isSwitch = fn.Equals("Switch", StringComparison.OrdinalIgnoreCase) && node.Items.Count >= 2 && (node.Items.Count & 1) == 0;
                if (!isIif && !isSwitch)
                {
                    return;
                }
                int step = isSwitch ? 2 : 1;
                for (int i = 1; i < node.Items.Count; i += step)
                {
                    SyntaxNode arm = node.Items[i];
                    if (IsNullLiteral(arm))
                    {
                        continue;
                    }
                    if (arm is { Kind: SyntaxKind.Call, Text: { } armFn }
                        && (armFn.Equals("IIf", StringComparison.OrdinalIgnoreCase) || armFn.Equals("Switch", StringComparison.OrdinalIgnoreCase)))
                    {
                        WalkArms(arm, ref big, ref dec);
                        continue;
                    }
                    OperandKind k = OperandOf(arm, null).Kind;
                    if (k == OperandKind.BigInt)
                    {
                        big = true;
                    }
                    else if (k == OperandKind.StoredDecimal)
                    {
                        dec = true;
                    }
                }
            }
        }

        private bool TryBindRecordedIIfProjection(
            SyntaxNode root,
            Fragment fragment,
            out ExpressionProgram? dummyProgram,
            out IIfProjectionPlan? plan,
            out SqlFailure? failure,
            bool allowGroupBy = false)
        {
            dummyProgram = null;
            plan = null;
            failure = null;
            if (syntax.Predicate != SelectPredicate.All
                || (!allowGroupBy && syntax.GroupBy.Count > 0)
                || bound.SourceList.Count != 1
                || bound.SourceList[0].Subquery is not null)
            {
                return false;
            }
            if (root is not { Kind: SyntaxKind.Call, Text: { } fn, Items.Count: 3 }
                || !fn.Equals("IIf", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            // evidence/r-q104-ready-gate/dao-recordcount-fetchfailure-and-fieldtype-edges-accdb-mdb (db321fee93.a1 calls 201-280, 554-588)
            // and evidence/r-q126-order-agg-union/mixed-order-group-distinct-{accdb,mdb} (m28, m29, m31, m33):
            // Admit recorded Binary/GUID IIf shapes: Bin/Ole/Guid + Null, Guid + {guid}, Bin/Guid + Text, and Bin + Guid.
            ColumnDescriptor? trueCol = Field(root.Items[1]);
            ColumnDescriptor? falseCol = Field(root.Items[2]);
            bool trueIsBinOrGuid = trueCol is { TypeCode: NativeTypes.Binary or NativeTypes.Ole or NativeTypes.Guid };
            bool falseIsBinOrGuid = falseCol is { TypeCode: NativeTypes.Binary or NativeTypes.Ole or NativeTypes.Guid };
            bool trueIsGuid = trueCol is { TypeCode: NativeTypes.Guid };
            bool falseIsGuid = falseCol is { TypeCode: NativeTypes.Guid };
            bool trueIsNull = IsNullLiteral(root.Items[1]);
            bool falseIsNull = IsNullLiteral(root.Items[2]);
            bool trueIsGuidLit = root.Items[1] is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Guid };
            bool falseIsGuidLit = root.Items[2] is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Guid };
            bool trueIsText = OperandOf(root.Items[1], null).Kind is OperandKind.Text or OperandKind.Memo;
            bool falseIsText = OperandOf(root.Items[2], null).Kind is OperandKind.Text or OperandKind.Memo;
            bool isRecordedPair = (trueIsBinOrGuid && falseIsNull)
                || (falseIsBinOrGuid && trueIsNull)
                || (trueIsGuid && falseIsGuidLit)
                || (falseIsGuid && trueIsGuidLit)
                || (trueIsBinOrGuid && falseIsText)
                || (falseIsBinOrGuid && trueIsText)
                || (trueIsBinOrGuid && falseIsBinOrGuid);
            if (!isRecordedPair)
            {
                return false;
            }
            ExpressionProgram? condExpr = null;
            ExpressionProgram? isNullTarget = null;
            SyntaxNode condNode = root.Items[0];
            if (condNode is { Kind: SyntaxKind.Call, Text: { } condFn, Items.Count: 1 }
                && condFn.Equals("IsNull", StringComparison.OrdinalIgnoreCase)
                && Field(condNode.Items[0]) is { TypeCode: NativeTypes.Guid })
            {
                if (Program(condNode.Items[0], fragment, _scope, out isNullTarget, allowBareGuid: true) is { } condFail)
                {
                    failure = condFail;
                    return true;
                }
            }
            else
            {
                if (Program(condNode, fragment, _scope, out condExpr) is { } condFail)
                {
                    failure = condFail;
                    return true;
                }
                if (condExpr!.UsesSubqueries || condExpr.UsesDomainFunctions || condExpr.Portability.IsNonPortable)
                {
                    _ = condExpr.ReleaseHostFunctions();
                    return false;
                }
            }
            if (Program(root.Items[1], fragment, _scope, out ExpressionProgram? trueBranch, allowBareBinary: true, allowBareGuid: true) is { } trueFail)
            {
                _ = condExpr?.ReleaseHostFunctions();
                _ = isNullTarget?.ReleaseHostFunctions();
                failure = trueFail;
                return true;
            }
            if (Program(root.Items[2], fragment, _scope, out ExpressionProgram? falseBranch, allowBareBinary: true, allowBareGuid: true) is { } falseFail)
            {
                _ = condExpr?.ReleaseHostFunctions();
                _ = isNullTarget?.ReleaseHostFunctions();
                _ = trueBranch?.ReleaseHostFunctions();
                failure = falseFail;
                return true;
            }
            if (Program(new SyntaxNode { Kind = SyntaxKind.Literal, Literal = LiteralKind.Null, Value = ScalarLiterals.Null }, fragment, _scope, out dummyProgram) is { } dummyFail)
            {
                _ = condExpr?.ReleaseHostFunctions();
                _ = isNullTarget?.ReleaseHostFunctions();
                _ = trueBranch?.ReleaseHostFunctions();
                _ = falseBranch?.ReleaseHostFunctions();
                failure = dummyFail;
                return true;
            }
            plan = new IIfProjectionPlan(condExpr, isNullTarget, trueBranch!, falseBranch!);
            return true;
        }

        private static bool IsNullLiteral(SyntaxNode? node) => node is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Null };

        /// <summary>
        /// Compute static ADO/OLE DB Decimal Precision &amp; NumericScale for expression shapes decided by retained records
        /// (r-fix-wire-ado/fields-meta-decimal-expressions, r-ado-1b/fields-meta-expressions), never inspecting runtime row values.
        /// </summary>
        private static void AssignStaticDecimalMetadata(ResultColumn column, SyntaxNode root, StaticTypeResult result)
        {
            OperandKind resultKind = result.Kind;
            // Bare Decimal literal (e.g. 1.5 -> Precision=28, Scale=1; r-ado-1b/fields-meta-expressions e14).
            if (root is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number, Value.Vt: (ushort)VarType.Decimal }
                && TryDecimalLiteralScale(root.Text, out byte litScale))
            {
                column.DecimalPrecision = 28;
                column.DecimalScale = litScale;
                return;
            }
            // Stored Decimal unary negation (-N) or binary arithmetic over stored Decimal column(s)
            // (r-fix-wire-ado/fields-meta-decimal-expressions x1/x3/x4/x5, r-q129 ars_ado_d2_d4 / ars_ado_d2_mix):
            if (resultKind == OperandKind.StoredDecimal)
            {
                if (result.DecimalPrecision is byte rp && result.DecimalScale is byte rs)
                {
                    column.DecimalPrecision = rp;
                    column.DecimalScale = rs;
                    return;
                }
                if (column.Program.Fields.Count > 0)
                {
                    ColumnDescriptor? stored = null;
                    foreach (ColumnBinding fb in column.Program.Fields)
                    {
                        if (fb.Column.TypeCode != NativeTypes.Numeric || fb.Column.CalculatedResultType is not null)
                        {
                            continue;
                        }
                        if (stored is null)
                        {
                            stored = fb.Column;
                        }
                        else if (stored.NumericPrecision != fb.Column.NumericPrecision || stored.NumericScale != fb.Column.NumericScale)
                        {
                            return;
                        }
                    }
                    if (stored is not null)
                    {
                        column.DecimalPrecision = stored.NumericPrecision;
                        column.DecimalScale = stored.NumericScale;
                    }
                }
                return;
            }
            // Binary arithmetic involving a single DecimalLiteral and integer operands (e.g. L * 1.5, 0.1 * 3; r-ado-1b/fields-meta-expressions e2).
            if (resultKind == OperandKind.DecimalLiteral && root.Kind == SyntaxKind.Binary)
            {
                byte? foundScale = null;
                if (root.Left is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number, Value.Vt: (ushort)VarType.Decimal }
                    && TryDecimalLiteralScale(root.Left.Text, out byte ls))
                {
                    foundScale = ls;
                }
                if (root.Right is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number, Value.Vt: (ushort)VarType.Decimal }
                    && TryDecimalLiteralScale(root.Right.Text, out byte rs))
                {
                    if (foundScale is not null && foundScale != rs)
                    {
                        return;
                    }
                    foundScale = rs;
                }
                if (foundScale is byte s)
                {
                    column.DecimalPrecision = 28;
                    column.DecimalScale = s;
                }
            }
        }

        private static bool TryDecimalLiteralScale(string? text, out byte scale)
        {
            scale = 0;
            if (string.IsNullOrEmpty(text) || text.IndexOfAny(['e', 'E']) >= 0)
            {
                return false;
            }
            int dot = text.IndexOf('.');
            if (dot < 0)
            {
                scale = 0;
                return true;
            }
            int frac = text.Length - dot - 1;
            if (frac < 0 || frac > 28)
            {
                return false;
            }
            scale = (byte)frac;
            return true;
        }

        /// <summary>A column under another name (a bare key column takes the key's name, not ExprNNNN; a qualified one its qualified name).</summary>
        private ResultColumn Renamed(ResultColumn c, string name) => new(name, c.Program, c.Root)
        {
            HasExplicitAlias = c.HasExplicitAlias,
            Origin = c.Origin,
            Aggregate = c.Aggregate,
            AggregateColumn = c.AggregateColumn,
            DecimalPrecision = c.DecimalPrecision,
            DecimalScale = c.DecimalScale,
            IsGroupExpressionKey = c.IsGroupExpressionKey,
            IsScalarSubquery = c.IsScalarSubquery,
            IsCrosstabPivot = c.IsCrosstabPivot,
            IsCollisionDisambiguated = c.IsCollisionDisambiguated,
            ConditionalPlan = c.ConditionalPlan,
            IsExtendedDateTimeIIf = c.IsExtendedDateTimeIIf,
            IsDomainFunctionCall = c.IsDomainFunctionCall,
            SourceColumn = c.SourceColumn,
            TypeRule = c.TypeRule,
            FieldType = c.FieldType,
            NonNullType = c.NonNullType,
            Union = c.Union,
            TypeOpen = c.TypeOpen,
            Size = c.Size,
            SourceTable = c.SourceTable,
            SourceField = c.SourceField,
        };

        /// <summary>
        /// Aggregate Field.Size by DAO Field.Type (r-def-cursor-dao/query-field-metadata-aggregates: Count 4 -> 4,
        /// Sum/Avg 7 -> 8, Min(Text) 10 -> 0, Min(Date) 8 -> 8, Min(Yes/No) 3 -> 2; r-sql-13b/agg-yesno-memo-guid:
        /// First(Memo) 12 -> 0; r-q53-conv-abspos-subq-loc/groupby-expr-decagg-dao-*: Decimal 20 -> 16).
        /// </summary>
        private static int? AggregateSize(int fieldType) => fieldType switch
        {
            3 => 2,
            4 => 4,
            5 => 8,
            6 => 4,
            7 => 8,
            8 => 8,
            9 => 0,
            10 => 0,
            12 => 0,
            15 => 16,
            16 => 8,
            20 => 16,
            26 => 42,
            _ => null,
        };

        private static VarType Declared(ColumnDescriptor c) => DeclaredVarTypeOfColumn(c);
    }
}
