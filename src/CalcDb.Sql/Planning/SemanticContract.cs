using System.Collections.Immutable;

using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Planning;

/// <summary>
/// Ordering obligation axis of <see cref="SemanticContract"/> (Book v1.3 I-11, II-11 §3.1, RC-66, W-14).
/// Separates SQL-observable ordering obligations from planner freedom.
/// </summary>
public enum OrderRequirementKind : byte
{
    /// <summary>Consumer imposes no order obligation; planner may reorder joins, hash-join, hash-aggregate, or multi-seek freely.</summary>
    AnyOrder = 0,

    /// <summary>Consumer requires deterministic base-table storage <c>(Page, Row)</c> order (e.g. Snapshot/ForwardOnly single-table scan or order-sensitive aggregate input).</summary>
    ExactStorageOrder = 1,

    /// <summary>Consumer requires a specific physical B-tree index traversal order (e.g. Dynaset unfiltered or pure PK prefix/range per r-q105).</summary>
    ExactIndexOrder = 2,

    /// <summary>Consumer requires explicit <c>ORDER BY</c> key ordering with Access/ACE collation and Null placement; tie-breaking within equal keys is planner-chosen.</summary>
    ExplicitOrderBy = 3,
}

/// <summary>One key specification in <see cref="OrderRequirement"/>.</summary>
public sealed record OrderKeyRequirement(
    string ExpressionText,
    bool Descending,
    bool MemoPrefix = false,
    bool IsGuid = false,
    int OutputColumnIndex = -1,
    int SourceSlot = -1,
    int ColumnPhysicalNumber = -1);

/// <summary>
/// Explicit ordering contract attached to every logical and physical plan node (II-11 §3.1, W-14).
/// </summary>
public sealed record OrderRequirement(
    OrderRequirementKind Kind,
    int? RequiredPhysicalIndexNumber = null,
    ImmutableArray<OrderKeyRequirement> OrderKeys = default,
    bool HasOrderSensitiveAggregate = false,
    bool TopWithTies = false)
{
    public static readonly OrderRequirement Any = new(OrderRequirementKind.AnyOrder, OrderKeys: ImmutableArray<OrderKeyRequirement>.Empty);

    public static readonly OrderRequirement Storage = new(OrderRequirementKind.ExactStorageOrder, OrderKeys: ImmutableArray<OrderKeyRequirement>.Empty);

    public static OrderRequirement Index(int physicalIndexNumber) =>
        new(OrderRequirementKind.ExactIndexOrder, RequiredPhysicalIndexNumber: physicalIndexNumber, OrderKeys: ImmutableArray<OrderKeyRequirement>.Empty);

    public static OrderRequirement Explicit(ImmutableArray<OrderKeyRequirement> keys, bool topWithTies = false, bool hasOrderSensitiveAggregate = false) =>
        new(
            OrderRequirementKind.ExplicitOrderBy,
            OrderKeys: keys.IsDefault ? ImmutableArray<OrderKeyRequirement>.Empty : keys,
            HasOrderSensitiveAggregate: hasOrderSensitiveAggregate,
            TopWithTies: topWithTies);

    /// <summary>Whether order-changing rewrites (join reordering, hash join, hash aggregate, multi-seek) are permitted on this node's input.</summary>
    public bool AllowsOrderChangingRewrites =>
        !HasOrderSensitiveAggregate && Kind is OrderRequirementKind.AnyOrder or OrderRequirementKind.ExplicitOrderBy;

    public string Describe() => Kind switch
    {
        OrderRequirementKind.AnyOrder => HasOrderSensitiveAggregate ? "AnyOrder[OrderSensitiveAgg]" : "AnyOrder",
        OrderRequirementKind.ExactStorageOrder => HasOrderSensitiveAggregate ? "ExactStorageOrder[OrderSensitiveAgg]" : "ExactStorageOrder",
        OrderRequirementKind.ExactIndexOrder => $"ExactIndexOrder(idx#{RequiredPhysicalIndexNumber})",
        OrderRequirementKind.ExplicitOrderBy =>
            $"ExplicitOrderBy({string.Join(", ", (OrderKeys.IsDefault ? ImmutableArray<OrderKeyRequirement>.Empty : OrderKeys).Select(static k => k.Descending ? $"{k.ExpressionText} DESC" : k.ExpressionText))})"
            + (HasOrderSensitiveAggregate ? "[OrderSensitiveAgg]" : "")
            + (TopWithTies ? "[WITH TIES]" : ""),
        _ => Kind.ToString(),
    };
}

/// <summary>
/// Expression side-effect and failure-order classification (II-11 §3.1, §34, r-par-1/err-where-evaluation-order, W-14).
/// Ordered by severity so <see cref="SemanticContract.Combine(EffectClass, EffectClass)"/> takes the maximum.
/// </summary>
public enum EffectClass : byte
{
    /// <summary>Total, deterministic, side-effect-free expression; predicates push freely across joins, derived tables, and UNION arms.</summary>
    PureTotal = 0,

    /// <summary>Deterministic expression that can fail at runtime (<c>1/x</c>, <c>CInt(s)</c>, <c>DateValue(s)</c>, arithmetic overflow, type mismatch); must preserve ACE error-evaluation order.</summary>
    PureFallible = 1,

    /// <summary>Non-deterministic built-in expression (<c>Rnd()</c>, <c>Now()</c>, <c>Date()</c>, <c>Time()</c>, <c>Timer()</c>, <c>GenGUID()</c>); pinned at bound scope and multiplicity.</summary>
    Volatile = 2,

    /// <summary>External host/VBA UDF, <c>Eval</c>, or SQL domain function (<c>DLookup</c>, <c>DCount</c>, ...); pinned at bound scope, multiplicity, and blocking caller apartment.</summary>
    HostCallback = 3,
}

/// <summary>
/// Base-table provenance requirement axis of <see cref="SemanticContract"/> (II-11 §3.1, W-14).
/// </summary>
public sealed record ProvenanceRequirement(
    bool RequiresBaseRowIds,
    ImmutableArray<int> RequiredSourceSlots)
{
    public static readonly ProvenanceRequirement None = new(false, ImmutableArray<int>.Empty);

    public static ProvenanceRequirement BaseRowIds(IEnumerable<int> sourceSlots)
    {
        ImmutableArray<int> sorted = [.. sourceSlots.Distinct().Order()];
        return sorted.Length == 0 ? None : new ProvenanceRequirement(true, sorted);
    }

    public bool RequiresSlot(int sourceSlot) =>
        RequiresBaseRowIds && !RequiredSourceSlots.IsDefault && RequiredSourceSlots.Contains(sourceSlot);

    public string Describe() => RequiresBaseRowIds
        ? $"BaseRowIds({string.Join(",", RequiredSourceSlots)})"
        : "None";
}

/// <summary>
/// Abstract 3-valued outcome when every column of a target source slot is <c>NULL</c>, used to prove
/// <see cref="NullSafety.IsNullRejecting"/> soundly under Access SQL 3VL (II-11 §3.1, T-SQL-22, W-14).
/// </summary>
public enum NullEvalOutcome : byte
{
    /// <summary>Value could be True, False, or Null (conservative default).</summary>
    Unknown = 0,

    /// <summary>Expression is provably SQL <c>NULL</c>.</summary>
    AlwaysNull = 1,

    /// <summary>Expression is provably <c>FALSE</c>.</summary>
    AlwaysFalse = 2,

    /// <summary>Expression is provably <c>TRUE</c>.</summary>
    AlwaysTrue = 3,

    /// <summary>Expression is provably either <c>FALSE</c> or <c>NULL</c> (never <c>TRUE</c>).</summary>
    FalseOrNull = 4,
}

/// <summary>
/// Null-safety proof helpers for outer-join reduction (<c>LEFT/RIGHT JOIN -&gt; INNER JOIN</c>) and
/// outer-join filter pushdown (II-11 §3.1, T-SQL-22, W-14).
/// </summary>
public static class NullSafety
{
    // Strictly ONLY functions verified to return SQL NULL (NEVER throw ACE 94 InvalidUseOfNull or 3464 TypeMismatch)
    // when their first argument is NULL. Conversion functions (CInt, CLng, CStr, ...) and math/string functions that
    // throw on Null (Sqr, Log, Exp, Sin, Cos, Tan, Atn, Chr, Asc, StrReverse, Space, String, DateValue, TimeValue, Round)
    // are intentionally EXCLUDED!
    private static readonly HashSet<string> StrictNullPropagatingFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "Len", "LenB", "UCase", "LCase", "Trim", "LTrim", "RTrim",
        "Left", "LeftB", "Right", "RightB", "Mid", "MidB",
        "Abs", "Sgn", "Int", "Fix",
        "Year", "Month", "Day", "Hour", "Minute", "Second", "Weekday",
    };

    /// <summary>
    /// Returns <see langword="true"/> only when <paramref name="node"/> is proved to evaluate to
    /// <c>FALSE</c> or <c>NULL</c> (never <c>TRUE</c>) whenever every column of every slot in
    /// <paramref name="nullableSlots"/> is <c>NULL</c>.
    /// Excludes <c>IS NULL</c>, <c>Nz(...)</c>, <c>IIf(IsNull(...), ...)</c>, <c>&amp;</c> string concatenation,
    /// throw-on-Null conversion/math functions, and any non-provable function call.
    /// </summary>
    public static bool IsNullRejecting(
        SyntaxNode? node,
        IReadOnlySet<int> nullableSlots,
        IReadOnlyList<SourceSlot> sources)
    {
        if (node is null || nullableSlots.Count == 0)
        {
            return false;
        }
        NullEvalOutcome outcome = EvaluateWhenSlotsAreNull(node, nullableSlots, sources);
        return outcome is NullEvalOutcome.AlwaysNull or NullEvalOutcome.AlwaysFalse or NullEvalOutcome.FalseOrNull;
    }

    public static bool IsNullRejecting(
        SyntaxNode? node,
        int nullableSlot,
        IReadOnlyList<SourceSlot> sources) =>
        IsNullRejecting(node, new HashSet<int> { nullableSlot }, sources);

    public static NullEvalOutcome EvaluateWhenSlotsAreNull(
        SyntaxNode node,
        IReadOnlySet<int> nullableSlots,
        IReadOnlyList<SourceSlot> sources)
    {
        switch (node.Kind)
        {
            case SyntaxKind.Literal:
                return node.Literal switch
                {
                    LiteralKind.Null => NullEvalOutcome.AlwaysNull,
                    LiteralKind.Boolean => node.Value.Int64 != 0 ? NullEvalOutcome.AlwaysTrue : NullEvalOutcome.AlwaysFalse,
                    _ => NullEvalOutcome.Unknown,
                };

            case SyntaxKind.Name:
            {
                if (node.IsParameterMarker || string.IsNullOrEmpty(node.Text))
                {
                    return NullEvalOutcome.Unknown;
                }
                if (TryResolveSlotIndex(node.Text, sources, out int slotIndex) && nullableSlots.Contains(slotIndex))
                {
                    return NullEvalOutcome.AlwaysNull;
                }
                return NullEvalOutcome.Unknown;
            }

            case SyntaxKind.IsNull:
            {
                if (node.Left is null)
                {
                    return NullEvalOutcome.Unknown;
                }
                NullEvalOutcome inner = EvaluateWhenSlotsAreNull(node.Left, nullableSlots, sources);
                if (inner == NullEvalOutcome.AlwaysNull)
                {
                    // `col IS NULL` -> TRUE (NOT null-rejecting); `col IS NOT NULL` -> FALSE (null-rejecting!).
                    return node.Negated ? NullEvalOutcome.AlwaysFalse : NullEvalOutcome.AlwaysTrue;
                }
                return NullEvalOutcome.Unknown;
            }

            case SyntaxKind.Unary:
            {
                if (node.Left is null)
                {
                    return NullEvalOutcome.Unknown;
                }
                NullEvalOutcome inner = EvaluateWhenSlotsAreNull(node.Left, nullableSlots, sources);
                if (node.Operation == ScalarOperation.Not)
                {
                    return inner switch
                    {
                        NullEvalOutcome.AlwaysNull => NullEvalOutcome.AlwaysNull,
                        NullEvalOutcome.AlwaysTrue => NullEvalOutcome.AlwaysFalse,
                        NullEvalOutcome.AlwaysFalse => NullEvalOutcome.AlwaysTrue,
                        // NOT(FalseOrNull) could be NOT(False) == True!
                        _ => NullEvalOutcome.Unknown,
                    };
                }
                if (node.Operation == ScalarOperation.Negate)
                {
                    return inner == NullEvalOutcome.AlwaysNull ? NullEvalOutcome.AlwaysNull : NullEvalOutcome.Unknown;
                }
                return NullEvalOutcome.Unknown;
            }

            case SyntaxKind.Binary:
            {
                if (node.Left is null || node.Right is null)
                {
                    return NullEvalOutcome.Unknown;
                }
                NullEvalOutcome left = EvaluateWhenSlotsAreNull(node.Left, nullableSlots, sources);
                NullEvalOutcome right = EvaluateWhenSlotsAreNull(node.Right, nullableSlots, sources);
                switch (node.Operation)
                {
                    case ScalarOperation.And:
                        if (IsRejecting(left) || IsRejecting(right))
                        {
                            return NullEvalOutcome.FalseOrNull;
                        }
                        if (left == NullEvalOutcome.AlwaysTrue && right == NullEvalOutcome.AlwaysTrue)
                        {
                            return NullEvalOutcome.AlwaysTrue;
                        }
                        return NullEvalOutcome.Unknown;

                    case ScalarOperation.Or:
                        if (IsRejecting(left) && IsRejecting(right))
                        {
                            return NullEvalOutcome.FalseOrNull;
                        }
                        if (left == NullEvalOutcome.AlwaysTrue || right == NullEvalOutcome.AlwaysTrue)
                        {
                            return NullEvalOutcome.AlwaysTrue;
                        }
                        return NullEvalOutcome.Unknown;

                    // Strict comparisons and arithmetic propagate NULL in Access SQL.
                    // Note: ScalarOperation.Concatenate (`&`) is intentionally EXCLUDED because `NULL & 'x' == 'x'` in Access!
                    case ScalarOperation.Equal:
                    case ScalarOperation.NotEqual:
                    case ScalarOperation.Less:
                    case ScalarOperation.LessOrEqual:
                    case ScalarOperation.Greater:
                    case ScalarOperation.GreaterOrEqual:
                    case ScalarOperation.Add:
                    case ScalarOperation.Subtract:
                    case ScalarOperation.Multiply:
                    case ScalarOperation.Divide:
                    case ScalarOperation.IntegerDivide:
                    case ScalarOperation.Modulo:
                    case ScalarOperation.Power:
                    case ScalarOperation.Xor:
                    case ScalarOperation.Eqv:
                        if (left == NullEvalOutcome.AlwaysNull || right == NullEvalOutcome.AlwaysNull)
                        {
                            return NullEvalOutcome.AlwaysNull;
                        }
                        return NullEvalOutcome.Unknown;

                    default:
                        return NullEvalOutcome.Unknown;
                }
            }

            case SyntaxKind.Like:
            {
                if (node.Left is null || node.Right is null)
                {
                    return NullEvalOutcome.Unknown;
                }
                NullEvalOutcome left = EvaluateWhenSlotsAreNull(node.Left, nullableSlots, sources);
                NullEvalOutcome right = EvaluateWhenSlotsAreNull(node.Right, nullableSlots, sources);
                // In Access SQL, both `NULL LIKE pat` and `NULL NOT LIKE pat` evaluate to NULL.
                return (left == NullEvalOutcome.AlwaysNull || right == NullEvalOutcome.AlwaysNull)
                    ? NullEvalOutcome.AlwaysNull
                    : NullEvalOutcome.Unknown;
            }

            case SyntaxKind.Between:
            {
                if (node.Left is null || node.Items.Count != 2)
                {
                    return NullEvalOutcome.Unknown;
                }
                NullEvalOutcome target = EvaluateWhenSlotsAreNull(node.Left, nullableSlots, sources);
                if (target == NullEvalOutcome.AlwaysNull)
                {
                    return NullEvalOutcome.AlwaysNull;
                }
                if (!node.Negated)
                {
                    NullEvalOutcome lo = EvaluateWhenSlotsAreNull(node.Items[0], nullableSlots, sources);
                    NullEvalOutcome hi = EvaluateWhenSlotsAreNull(node.Items[1], nullableSlots, sources);
                    if (lo == NullEvalOutcome.AlwaysNull || hi == NullEvalOutcome.AlwaysNull)
                    {
                        return NullEvalOutcome.FalseOrNull;
                    }
                }
                return NullEvalOutcome.Unknown;
            }

            case SyntaxKind.In:
            {
                if (node.Left is null || node.Items.Count == 0)
                {
                    return NullEvalOutcome.Unknown;
                }
                NullEvalOutcome target = EvaluateWhenSlotsAreNull(node.Left, nullableSlots, sources);
                if (target == NullEvalOutcome.AlwaysNull)
                {
                    // `NULL IN (...)` and `NULL NOT IN (...)` both evaluate to NULL for non-empty lists.
                    return NullEvalOutcome.AlwaysNull;
                }
                bool allItemsNull = true;
                for (int i = 0; i < node.Items.Count; i++)
                {
                    if (EvaluateWhenSlotsAreNull(node.Items[i], nullableSlots, sources) != NullEvalOutcome.AlwaysNull)
                    {
                        allItemsNull = false;
                        break;
                    }
                }
                return allItemsNull ? NullEvalOutcome.AlwaysNull : NullEvalOutcome.Unknown;
            }

            case SyntaxKind.Call:
            {
                string fn = UnqualifyFunctionName(node.Text);
                // IsNull(x): when x is AlwaysNull, IsNull(x) is AlwaysTrue (so NOT IsNull(x) -> AlwaysFalse!).
                if (fn.Equals("IsNull", StringComparison.OrdinalIgnoreCase) && node.Items.Count == 1)
                {
                    return EvaluateWhenSlotsAreNull(node.Items[0], nullableSlots, sources) == NullEvalOutcome.AlwaysNull
                        ? NullEvalOutcome.AlwaysTrue
                        : NullEvalOutcome.Unknown;
                }
                // Only verified non-throwing null-propagating functions return AlwaysNull.
                if (StrictNullPropagatingFunctions.Contains(fn) && node.Items.Count >= 1)
                {
                    if (EvaluateWhenSlotsAreNull(node.Items[0], nullableSlots, sources) == NullEvalOutcome.AlwaysNull)
                    {
                        return NullEvalOutcome.AlwaysNull;
                    }
                }
                return NullEvalOutcome.Unknown;
            }

            default:
                return NullEvalOutcome.Unknown;
        }
    }

    private static bool IsRejecting(NullEvalOutcome outcome) =>
        outcome is NullEvalOutcome.AlwaysNull or NullEvalOutcome.AlwaysFalse or NullEvalOutcome.FalseOrNull;

    internal static string UnqualifyFunctionName(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return "";
        }
        int dot = name.LastIndexOf('.');
        string leaf = dot >= 0 ? name[(dot + 1)..] : name;
        if (leaf.Length >= 2 && leaf[0] == '[' && leaf[^1] == ']')
        {
            leaf = leaf[1..^1];
        }
        return leaf;
    }

    internal static bool TryResolveSlotIndex(
        string name,
        IReadOnlyList<SourceSlot> sources,
        out int slotIndex) =>
        TryResolveColumn(name, sources, out slotIndex, out _, out _);

    /// <summary>
    /// Resolves a qualified or unqualified column name against <paramref name="sources"/> matching
    /// <c>SqlBinder</c> rules strictly: qualified names match ONLY <see cref="SourceSlot.ScopeName"/>
    /// (never falling back to <see cref="SourceSlot.TableName"/> on an aliased slot, which would break self-joins!).
    /// </summary>
    internal static bool TryResolveColumn(
        string rawName,
        IReadOnlyList<SourceSlot> sources,
        out int slotIndex,
        out ColumnDescriptor? baseColumn,
        out int derivedColumnIndex)
    {
        slotIndex = -1;
        baseColumn = null;
        derivedColumnIndex = -1;

        if (string.IsNullOrEmpty(rawName) || sources.Count == 0)
        {
            return false;
        }

        int sep = Math.Max(rawName.LastIndexOf('.'), rawName.LastIndexOf('!'));
        if (sep > 0)
        {
            string qual = StripBrackets(rawName[..sep]);
            string col = StripBrackets(rawName[(sep + 1)..]);
            for (int i = 0; i < sources.Count; i++)
            {
                SourceSlot s = sources[i];
                // Strictly match ScopeName (alias when aliased, table name when unaliased) to match SqlBinder.
                if (!string.Equals(qual, s.ScopeName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (s.Subquery is not null)
                {
                    int idx = s.SubqueryColumn(col, out bool ambiguous);
                    if (idx >= 0 && !ambiguous)
                    {
                        slotIndex = i;
                        derivedColumnIndex = idx;
                        return true;
                    }
                }
                else if (s.Column(col) is { } desc)
                {
                    slotIndex = i;
                    baseColumn = desc;
                    return true;
                }
            }
            return false;
        }

        string unqualified = StripBrackets(rawName);
        int matches = 0;
        int foundSlot = -1;
        ColumnDescriptor? foundCol = null;
        int foundDerived = -1;
        for (int i = 0; i < sources.Count; i++)
        {
            SourceSlot s = sources[i];
            if (s.Subquery is not null)
            {
                int idx = s.SubqueryColumn(unqualified, out bool ambiguous);
                if (ambiguous)
                {
                    return false;
                }
                if (idx >= 0)
                {
                    matches++;
                    foundSlot = i;
                    foundDerived = idx;
                }
            }
            else if (s.Column(unqualified) is { } desc)
            {
                matches++;
                foundSlot = i;
                foundCol = desc;
            }
        }
        if (matches == 1)
        {
            slotIndex = foundSlot;
            baseColumn = foundCol;
            derivedColumnIndex = foundDerived;
            return true;
        }
        return false;
    }

    internal static string StripBrackets(string text)
    {
        if (text.Length >= 2 && text[0] == '[' && text[^1] == ']')
        {
            return text[1..^1];
        }
        return text;
    }
}

/// <summary>
/// Policy governing row ordering within equal <c>ORDER BY</c> keys (ties)
/// (Book v1.3 RC-66 <c>RC66-AD-01..06</c>, II-11 §3.1, W-14 C-4).
/// </summary>
public enum TieOrderPolicy : byte
{
    /// <summary>Tie order is unconstrained (e.g. ORDER BY covers a PK/unique key, unordered query, or accepted-drift joined Dynaset per RC66-AD-01).</summary>
    ArbitraryTies = 0,

    /// <summary>Ties break in reverse storage order (e.g. indexed DESC Dynaset without TOP per R-SORT-3 / DynasetTieSign).</summary>
    ReverseStorageTies = 1,

    /// <summary>When resident in memory, match recorded ACE 16 quicksort tie permutation (<c>ApplyAceQuicksort</c> / <c>r-par-1</c>); spilled execution may break ties arbitrarily.</summary>
    ExactAceQuicksortIfResident = 2,

    /// <summary>Preserve input storage <c>(Page, Row)</c> order among tied rows (e.g. storage-ordered scan or indexed ASC Dynaset).</summary>
    PreserveStorageTies = 3,
}

/// <summary>
/// Policy governing which collation-equal text spelling is emitted for a <c>GROUP BY</c>, <c>DISTINCT</c>, or <c>UNION</c> key
/// (Book v1.3 RC-66 <c>RC66-AD-07</c>, II-11 §3.1, W-14 C-4).
/// </summary>
public enum RepresentativeSpellingPolicy : byte
{
    /// <summary>Any collation-equal input spelling from the group/distinct partition is admissible (e.g. joined GROUP BY/DISTINCT per RC66-AD-07, non-General collation, or spilled execution).</summary>
    AnyInputRepresentative = 0,

    /// <summary>When resident on single-table General-collation Snapshot (or General Snapshot UNION), preserve the recorded ACE 16 quicksort representative spelling.</summary>
    RecordedAceQuicksortRepresentative = 1,
}

/// <summary>
/// Multi-dimensional semantic contract attached to every logical and physical plan node (Book v1.3 I-11, II-11 §3.1, RC-66, W-14).
/// </summary>
public sealed record SemanticContract(
    OrderRequirement Order,
    EffectClass Effect,
    ProvenanceRequirement Provenance,
    ImmutableHashSet<int> NullRejectedSlots,
    TieOrderPolicy TieOrder = TieOrderPolicy.ArbitraryTies,
    RepresentativeSpellingPolicy RepresentativeSpelling = RepresentativeSpellingPolicy.AnyInputRepresentative)
{
    public static EffectClass Combine(EffectClass a, EffectClass b) => a >= b ? a : b;

    public bool IsNullRejectingFor(int sourceSlot) =>
        NullRejectedSlots is not null && NullRejectedSlots.Contains(sourceSlot);

    public bool CanPushFilter => Effect == EffectClass.PureTotal;

    public bool CanReorderJoins => Effect == EffectClass.PureTotal && Order.AllowsOrderChangingRewrites;

    public bool AllowsCoveringIndexScan => !Provenance.RequiresBaseRowIds;

    public string FormatCompact() =>
        $"order={Order.Describe()}; effect={Effect}; prov={Provenance.Describe()}"
        + (NullRejectedSlots is { Count: > 0 } ? $"; nullRej=[{string.Join(",", NullRejectedSlots.Order())}]" : "")
        + (TieOrder != TieOrderPolicy.ArbitraryTies ? $"; ties={TieOrder}" : "")
        + (RepresentativeSpelling != RepresentativeSpellingPolicy.AnyInputRepresentative ? $"; spelling={RepresentativeSpelling}" : "");
}

/// <summary>
/// Classifies <see cref="BoundSelect"/>, <see cref="ExpressionProgram"/>, and <see cref="SyntaxNode"/> into
/// explicit <see cref="SemanticContract"/> values (II-11 §§3.1, 34, W-14).
/// </summary>
public static class SemanticContractClassifier
{
    private static readonly HashSet<string> VolatileFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "Rnd", "Now", "Date", "Time", "Timer", "GenGUID",
    };

    private static readonly HashSet<string> DomainAndHostFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "DLookup", "DCount", "DSum", "DMin", "DMax", "DAvg", "DFirst", "DLast",
        "DStDev", "DStDevP", "DVar", "DVarP", "Eval", "Nz",
    };

    // Functions guaranteed total for ALL scalar/Null inputs (never throw type mismatch or InvalidUseOfNull).
    private static readonly HashSet<string> UnconditionallyTotalFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "IsNull", "IsNumeric", "IsDate", "IsEmpty", "VarType", "TypeName",
        "Count", "Min", "Max", "First", "Last",
    };

    // Text functions that are total ONLY when their argument is statically Text or Null (fail on Binary/OLE/Boolean).
    private static readonly HashSet<string> TextTotalFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "Len", "LenB", "UCase", "LCase", "Trim", "LTrim", "RTrim",
    };

    /// <summary>
    /// Classifies an expression's <see cref="EffectClass"/> combining bound flags and syntax inspection.
    /// </summary>
    public static EffectClass ClassifyExpression(
        ExpressionProgram? bound,
        SyntaxNode? syntax,
        IReadOnlyList<SourceSlot>? sources = null,
        IReadOnlyList<SourceSlot>? outerSources = null,
        IReadOnlyList<QueryParameter>? parameters = null)
    {
        EffectClass result = EffectClass.PureTotal;

        if (bound is not null)
        {
            if (bound.Portability.IsNonPortable || bound.BoundHostFunctions.Count > 0 || bound.UsesDomainFunctions)
            {
                return EffectClass.HostCallback;
            }
            if (bound.HasVolatileOrHostCall)
            {
                result = SemanticContract.Combine(result, EffectClass.Volatile);
            }
            if (bound.UsesSubqueries)
            {
                // Subqueries may raise cardinality errors (3354) or contain inner fallible/volatile/host expressions;
                // callers inspect nested BoundSubquery plans separately when attempting decorrelation.
                result = SemanticContract.Combine(result, EffectClass.PureFallible);
            }
        }

        if (syntax is not null)
        {
            result = SemanticContract.Combine(result, ClassifySyntax(syntax, sources, outerSources, parameters));
        }

        return result;
    }

    /// <summary>Classifies a syntax subtree's <see cref="EffectClass"/> conservatively.</summary>
    public static EffectClass ClassifySyntax(
        SyntaxNode node,
        IReadOnlyList<SourceSlot>? sources = null,
        IReadOnlyList<SourceSlot>? outerSources = null,
        IReadOnlyList<QueryParameter>? parameters = null)
    {
        switch (node.Kind)
        {
            case SyntaxKind.Literal:
            case SyntaxKind.Name:
            case SyntaxKind.Star:
                return EffectClass.PureTotal;

            case SyntaxKind.IsNull:
                return node.Left is not null ? ClassifySyntax(node.Left, sources, outerSources, parameters) : EffectClass.PureTotal;

            case SyntaxKind.Unary:
            {
                EffectClass child = node.Left is not null ? ClassifySyntax(node.Left, sources, outerSources, parameters) : EffectClass.PureTotal;
                if (node.Operation == ScalarOperation.Not)
                {
                    return IsSafeLogicalOperand(node.Left, sources, outerSources, parameters)
                        ? child
                        : SemanticContract.Combine(child, EffectClass.PureFallible);
                }
                // Unary negation is total ONLY on numeric literals (e.g. -5); -'abc' throws ACE 3464 and -IntMin overflows!
                if (node.Operation == ScalarOperation.Negate && node.Left is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number })
                {
                    return child;
                }
                return SemanticContract.Combine(child, EffectClass.PureFallible);
            }

            case SyntaxKind.Binary:
            {
                EffectClass l = node.Left is not null ? ClassifySyntax(node.Left, sources, outerSources, parameters) : EffectClass.PureTotal;
                EffectClass r = node.Right is not null ? ClassifySyntax(node.Right, sources, outerSources, parameters) : EffectClass.PureTotal;
                EffectClass combined = SemanticContract.Combine(l, r);

                switch (node.Operation)
                {
                    case ScalarOperation.And:
                    case ScalarOperation.Or:
                    case ScalarOperation.Xor:
                    case ScalarOperation.Eqv:
                    case ScalarOperation.Imp:
                        if (!IsSafeLogicalOperand(node.Left, sources, outerSources, parameters)
                            || !IsSafeLogicalOperand(node.Right, sources, outerSources, parameters))
                        {
                            return SemanticContract.Combine(combined, EffectClass.PureFallible);
                        }
                        return combined;

                    case ScalarOperation.Concatenate:
                        if (!IsSafeConcatOperand(node.Left, sources, outerSources, parameters)
                            || !IsSafeConcatOperand(node.Right, sources, outerSources, parameters))
                        {
                            return SemanticContract.Combine(combined, EffectClass.PureFallible);
                        }
                        return combined;

                    case ScalarOperation.Equal:
                    case ScalarOperation.NotEqual:
                    case ScalarOperation.Less:
                    case ScalarOperation.LessOrEqual:
                    case ScalarOperation.Greater:
                    case ScalarOperation.GreaterOrEqual:
                        // Comparing incompatible static types (e.g., Text column = Number literal) can throw ACE 3464 Type Mismatch.
                        if (!AreComparisonOperandsTypeSafe(node.Left, node.Right, sources, outerSources, parameters))
                        {
                            return SemanticContract.Combine(combined, EffectClass.PureFallible);
                        }
                        return combined;

                    // Arithmetic operators can overflow or divide by zero (ACE 6, 11).
                    case ScalarOperation.Add:
                    case ScalarOperation.Subtract:
                    case ScalarOperation.Multiply:
                    case ScalarOperation.Divide:
                    case ScalarOperation.IntegerDivide:
                    case ScalarOperation.Modulo:
                    case ScalarOperation.Power:
                        return SemanticContract.Combine(combined, EffectClass.PureFallible);

                    default:
                        return SemanticContract.Combine(combined, EffectClass.PureFallible);
                }
            }

            case SyntaxKind.Like:
            {
                EffectClass l = node.Left is not null ? ClassifySyntax(node.Left, sources, outerSources, parameters) : EffectClass.PureTotal;
                EffectClass r = node.Right is not null ? ClassifySyntax(node.Right, sources, outerSources, parameters) : EffectClass.PureTotal;
                EffectClass combined = SemanticContract.Combine(l, r);
                // LIKE is PureTotal only when the pattern is a literal Text/Null (dynamic patterns can throw ACE 93)
                // and LHS is Text/Numeric/Date/Bool/Null (not Binary/OLE/Unknown).
                bool safePattern = node.Right is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Text or LiteralKind.Null };
                bool safeLhs = IsSafeConcatOperand(node.Left, sources, outerSources, parameters);
                return safePattern && safeLhs ? combined : SemanticContract.Combine(combined, EffectClass.PureFallible);
            }

            case SyntaxKind.Between:
            {
                EffectClass acc = node.Left is not null ? ClassifySyntax(node.Left, sources, outerSources, parameters) : EffectClass.PureTotal;
                for (int i = 0; i < node.Items.Count; i++)
                {
                    acc = SemanticContract.Combine(acc, ClassifySyntax(node.Items[i], sources, outerSources, parameters));
                    if (!AreComparisonOperandsTypeSafe(node.Left, node.Items[i], sources, outerSources, parameters))
                    {
                        acc = SemanticContract.Combine(acc, EffectClass.PureFallible);
                    }
                }
                return acc;
            }

            case SyntaxKind.In:
            {
                EffectClass acc = node.Left is not null ? ClassifySyntax(node.Left, sources, outerSources, parameters) : EffectClass.PureTotal;
                for (int i = 0; i < node.Items.Count; i++)
                {
                    acc = SemanticContract.Combine(acc, ClassifySyntax(node.Items[i], sources, outerSources, parameters));
                    if (!AreComparisonOperandsTypeSafe(node.Left, node.Items[i], sources, outerSources, parameters))
                    {
                        acc = SemanticContract.Combine(acc, EffectClass.PureFallible);
                    }
                }
                return acc;
            }

            case SyntaxKind.Call:
            {
                string fn = NullSafety.UnqualifyFunctionName(node.Text);
                EffectClass acc = EffectClass.PureTotal;
                if (DomainAndHostFunctions.Contains(fn))
                {
                    acc = EffectClass.HostCallback;
                }
                else if (VolatileFunctions.Contains(fn))
                {
                    acc = EffectClass.Volatile;
                }
                else if (UnconditionallyTotalFunctions.Contains(fn))
                {
                    acc = EffectClass.PureTotal;
                }
                else if (TextTotalFunctions.Contains(fn))
                {
                    acc = node.Items.Count == 1
                        && InferComparisonDomain(node.Items[0], sources, outerSources, parameters) is ComparisonDomain.Text or ComparisonDomain.Null
                        ? EffectClass.PureTotal
                        : EffectClass.PureFallible;
                }
                else if (fn.Equals("IIf", StringComparison.OrdinalIgnoreCase))
                {
                    acc = node.Items.Count == 3 && IsSafeLogicalOperand(node.Items[0], sources, outerSources, parameters)
                        ? EffectClass.PureTotal
                        : EffectClass.PureFallible;
                }
                else
                {
                    acc = EffectClass.PureFallible;
                }

                for (int i = 0; i < node.Items.Count; i++)
                {
                    acc = SemanticContract.Combine(acc, ClassifySyntax(node.Items[i], sources, outerSources, parameters));
                }
                return acc;
            }

            case SyntaxKind.Subquery:
            case SyntaxKind.Exists:
            case SyntaxKind.InSubquery:
            case SyntaxKind.QuantifiedComparison:
            {
                EffectClass acc = node.Left is not null ? ClassifySyntax(node.Left, sources, outerSources, parameters) : EffectClass.PureTotal;
                return SemanticContract.Combine(acc, EffectClass.PureFallible);
            }

            default:
                return EffectClass.PureFallible;
        }
    }

    /// <summary>
    /// Classifies whether an aggregate specification depends on input row order
    /// (<c>First</c>, <c>Last</c>, or floating-point <c>Sum</c>/<c>Avg</c>/<c>Var</c>/<c>StDev</c> per Figure F-115).
    /// </summary>
    internal static bool IsOrderSensitiveAggregate(AggregateSpec agg) =>
        agg.Kind is AggregateKind.First or AggregateKind.Last
        || (agg.FloatingInput && agg.Kind is AggregateKind.Sum or AggregateKind.Avg or AggregateKind.Var or AggregateKind.VarP or AggregateKind.StDev or AggregateKind.StDevP);

    /// <summary>
    /// Computes the root <see cref="SemanticContract"/> for a bound <see cref="BoundSelect"/> opened with
    /// <paramref name="kind"/>.
    /// </summary>
    public static SemanticContract ClassifySelect(BoundSelect bound, ResultKind kind = ResultKind.Snapshot)
    {
        ArgumentNullException.ThrowIfNull(bound);

        EffectClass effect = ClassifySelectEffect(bound);
        ProvenanceRequirement provenance = ClassifyProvenance(bound, kind);
        OrderRequirement order = ClassifyOrder(bound, kind);
        ImmutableHashSet<int> nullRejected = ClassifyNullRejectedSlots(bound);
        TieOrderPolicy tieOrder = ClassifyTieOrder(bound, kind, order);
        RepresentativeSpellingPolicy repSpelling = ClassifyRepresentativeSpelling(bound, kind);

        return new SemanticContract(order, effect, provenance, nullRejected, tieOrder, repSpelling);
    }

    /// <summary>
    /// Classifies <see cref="TieOrderPolicy"/> deterministically from <c>ORDER BY</c> uniqueness (PK / unique index /
    /// GROUP BY / DISTINCT coverage), cursor kind (<see cref="ResultKind"/>), and Book v1.3 <c>RC-66</c> (<c>RC66-AD-01..06</c>).
    /// </summary>
    internal static TieOrderPolicy ClassifyTieOrder(BoundSelect bound, ResultKind kind, OrderRequirement order)
    {
        if (order.Kind != OrderRequirementKind.ExplicitOrderBy)
        {
            return order.Kind == OrderRequirementKind.ExactStorageOrder
                ? TieOrderPolicy.PreserveStorageTies
                : TieOrderPolicy.ArbitraryTies;
        }

        // If ORDER BY uniquely determines every row (PK/Required-Unique index on single table, all GROUP BY keys,
        // or all DISTINCT output columns), no ties can exist -> ArbitraryTies!
        if (OrderByGuaranteesUniqueness(bound, order))
        {
            return TieOrderPolicy.ArbitraryTies;
        }

        bool isSingleBaseTable = bound.Tree is null
            && !bound.IsUnion
            && !bound.IsCrosstab
            && !bound.Grouped
            && bound.Predicate == SelectPredicate.All
            && bound.Sources.Count == 1
            && bound.Sources[0].Subquery is null;

        // Book v1.3 RC-66 (RC66-AD-01): joined ORDER BY ties on Dynaset / ForwardOnly have arbitrary tie order.
        if (bound.Sources.Count > 1 && kind is ResultKind.Dynaset or ResultKind.ForwardOnly)
        {
            return TieOrderPolicy.ArbitraryTies;
        }

        // Single-table Dynaset without TOP follows DynasetTieSign on indexed ORDER BY keys:
        // ASC leading key preserves storage ties, DESC leading key reverses storage ties (R-SORT-3 / PAR-ORDER).
        if (isSingleBaseTable && kind == ResultKind.Dynaset && bound.Top is null && !order.OrderKeys.IsDefaultOrEmpty)
        {
            OrderKeyRequirement lead = order.OrderKeys[0];
            if (lead.SourceSlot == 0 && lead.ColumnPhysicalNumber >= 0)
            {
                TableDefinition table = bound.Sources[0].Table;
                IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
                bool hasLeadingIndex = false;
                for (int i = 0; i < table.PhysicalIndexes.Count; i++)
                {
                    PhysicalIndex pi = table.PhysicalIndexes[i];
                    if (pi.Columns.Count > 0
                        && !pi.IgnoreNulls(idxRules)
                        && pi.Columns[0].PhysicalNumber == lead.ColumnPhysicalNumber)
                    {
                        hasLeadingIndex = true;
                        break;
                    }
                }
                if (hasLeadingIndex)
                {
                    return lead.Descending ? TieOrderPolicy.ReverseStorageTies : TieOrderPolicy.PreserveStorageTies;
                }
            }
        }

        // Snapshot (including joined Snapshot per RC66-AD-01 q4_snap / r-par-1), ForwardOnly single-table,
        // and TOP+Dynaset use ACE 16's in-memory quicksort permutation when resident!
        if (kind == ResultKind.Snapshot || bound.Top is not null || isSingleBaseTable)
        {
            return TieOrderPolicy.ExactAceQuicksortIfResident;
        }

        return TieOrderPolicy.ArbitraryTies;
    }

    /// <summary>
    /// Classifies <see cref="RepresentativeSpellingPolicy"/> deterministically from query shape, cursor kind,
    /// General collation (<c>1033</c>), and Book v1.3 <c>RC-66</c> (<c>RC66-AD-07</c>).
    /// </summary>
    internal static RepresentativeSpellingPolicy ClassifyRepresentativeSpelling(BoundSelect bound, ResultKind kind)
    {
        bool hasRepresentativeCollapse = bound.Grouped
            || bound.Predicate == SelectPredicate.Distinct
            || (bound.IsUnion && bound.ArmAll.Any(static isAll => !isAll));
        if (!hasRepresentativeCollapse)
        {
            return RepresentativeSpellingPolicy.AnyInputRepresentative;
        }

        bool isGeneral = bound.Context.DatabaseOrder is DatabaseCollation { Order: { Reserved: 0, Identifier: 1033 } };
        if (!isGeneral || kind != ResultKind.Snapshot)
        {
            return RepresentativeSpellingPolicy.AnyInputRepresentative;
        }

        // RC66-AD-07: joined GROUP BY / DISTINCT representative spelling is AnyInputRepresentative;
        // single-table General-collation Snapshot GROUP BY / DISTINCT (and General Snapshot UNION)
        // preserve the recorded ACE 16 quicksort representative spelling when resident!
        bool isSingleBaseTable = bound.Tree is null
            && !bound.IsUnion
            && bound.Sources.Count == 1
            && bound.Sources[0].Subquery is null;

        if (isSingleBaseTable || bound.IsUnion)
        {
            return RepresentativeSpellingPolicy.RecordedAceQuicksortRepresentative;
        }

        return RepresentativeSpellingPolicy.AnyInputRepresentative;
    }

    private static bool OrderByGuaranteesUniqueness(BoundSelect bound, OrderRequirement order)
    {
        if (order.OrderKeys.IsDefaultOrEmpty)
        {
            return false;
        }

        // 1. Single base table (no joins/unions/grouping/MVF expansion): ORDER BY covers all columns of PK or a non-IgnoreNulls Required Unique index.
        if (bound.Tree is null
            && !bound.IsUnion
            && !bound.IsCrosstab
            && !bound.Grouped
            && bound.ComplexExpansionList.Count == 0
            && bound.Sources.Count == 1
            && bound.Sources[0].Subquery is null)
        {
            TableDefinition table = bound.Sources[0].Table;
            var orderedPhysCols = new HashSet<int>();
            for (int i = 0; i < order.OrderKeys.Length; i++)
            {
                OrderKeyRequirement k = order.OrderKeys[i];
                if (k.SourceSlot == 0 && k.ColumnPhysicalNumber >= 0 && !k.MemoPrefix)
                {
                    orderedPhysCols.Add(k.ColumnPhysicalNumber);
                }
            }
            if (orderedPhysCols.Count > 0)
            {
                IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
                var pkPhysNumbers = new HashSet<int>();
                for (int i = 0; i < table.LogicalIndexes.Count; i++)
                {
                    if (table.LogicalIndexes[i].IndexType == idxRules.PrimaryKeyType)
                    {
                        pkPhysNumbers.Add(table.LogicalIndexes[i].PhysicalNumber);
                    }
                }
                for (int i = 0; i < table.PhysicalIndexes.Count; i++)
                {
                    PhysicalIndex pi = table.PhysicalIndexes[i];
                    if (pi.Columns.Count == 0 || pi.IgnoreNulls(idxRules))
                    {
                        continue;
                    }
                    bool isUniqueNonNull = pkPhysNumbers.Contains(pi.Number)
                        || (pi.Unique(idxRules) && pi.Required(idxRules));
                    if (!isUniqueNonNull)
                    {
                        continue;
                    }
                    bool coversAll = true;
                    for (int c = 0; c < pi.Columns.Count; c++)
                    {
                        if (!orderedPhysCols.Contains(pi.Columns[c].PhysicalNumber))
                        {
                            coversAll = false;
                            break;
                        }
                    }
                    if (coversAll)
                    {
                        return true;
                    }
                }
            }
        }

        // 2. GROUP BY: if ORDER BY covers every GROUP BY key, each output group is unique (no ties).
        if (bound.Grouped && bound.Keys.Count > 0)
        {
            bool allKeysCovered = true;
            for (int g = 0; g < bound.Keys.Count; g++)
            {
                ExpressionProgram gk = bound.Keys[g];
                string? gText = g < bound.Syntax.GroupBy.Count
                    ? bound.Syntax.Source[bound.Syntax.GroupBy[g].Start..bound.Syntax.GroupBy[g].End].Trim()
                    : null;
                bool matched = false;
                for (int o = 0; o < order.OrderKeys.Length; o++)
                {
                    OrderKeyRequirement ok = order.OrderKeys[o];
                    if (ok.MemoPrefix)
                    {
                        continue;
                    }
                    if (gk.BareField is { } bf
                        && ok.SourceSlot == bf.Source
                        && ok.ColumnPhysicalNumber == bf.Column.PhysicalNumber)
                    {
                        matched = true;
                        break;
                    }
                    if (gText is not null && string.Equals(ok.ExpressionText, gText, StringComparison.OrdinalIgnoreCase))
                    {
                        matched = true;
                        break;
                    }
                }
                if (!matched)
                {
                    allKeysCovered = false;
                    break;
                }
            }
            if (allKeysCovered)
            {
                return true;
            }
        }

        // 3. SELECT DISTINCT: if ORDER BY covers every projected output column, no ties can exist.
        if (bound.Predicate == SelectPredicate.Distinct && bound.ColumnList.Count > 0)
        {
            var coveredOutputs = new HashSet<int>();
            for (int o = 0; o < order.OrderKeys.Length; o++)
            {
                OrderKeyRequirement ok = order.OrderKeys[o];
                if (!ok.MemoPrefix && ok.OutputColumnIndex >= 0)
                {
                    coveredOutputs.Add(ok.OutputColumnIndex);
                }
            }
            if (coveredOutputs.Count >= bound.ColumnList.Count)
            {
                return true;
            }
        }

        return false;
    }

    internal static EffectClass ClassifySelectEffect(BoundSelect bound, IReadOnlyList<SourceSlot>? outerSources = null)
    {
        IReadOnlyList<QueryParameter> parameters = bound.Parameters;
        EffectClass effect = bound.Portability.IsNonPortable || bound.HostContext is not null
            ? EffectClass.HostCallback
            : EffectClass.PureTotal;

        if (bound.Where is not null)
        {
            effect = SemanticContract.Combine(effect, ClassifyExpression(bound.Where, bound.Syntax.Where?.Syntax.Root, bound.Sources, outerSources, parameters));
        }
        if (bound.Having is not null)
        {
            effect = SemanticContract.Combine(effect, ClassifyExpression(bound.Having, bound.Syntax.Having?.Syntax.Root, bound.Sources, outerSources, parameters));
        }
        for (int i = 0; i < bound.ColumnList.Count; i++)
        {
            ResultColumn rc = bound.ColumnList[i];
            effect = SemanticContract.Combine(effect, ClassifyExpression(rc.Program, rc.Root, bound.Sources, outerSources, parameters));
            if (rc.ConditionalPlan is { } cp)
            {
                effect = SemanticContract.Combine(effect, ClassifyExpression(cp.Condition, null, bound.Sources, outerSources, parameters));
                effect = SemanticContract.Combine(effect, ClassifyExpression(cp.TrueBranch, null, bound.Sources, outerSources, parameters));
                effect = SemanticContract.Combine(effect, ClassifyExpression(cp.FalseBranch, null, bound.Sources, outerSources, parameters));
            }
        }
        for (int i = 0; i < bound.Keys.Count; i++)
        {
            SyntaxNode? keyRoot = i < bound.Syntax.GroupBy.Count ? bound.Syntax.GroupBy[i].Syntax.Root : null;
            effect = SemanticContract.Combine(effect, ClassifyExpression(bound.Keys[i], keyRoot, bound.Sources, outerSources, parameters));
        }
        for (int i = 0; i < bound.Aggregates.Count; i++)
        {
            AggregateSpec agg = bound.Aggregates[i];
            if (agg.Argument is not null)
            {
                effect = SemanticContract.Combine(effect, ClassifyExpression(agg.Argument, agg.Node, bound.Sources, outerSources, parameters));
            }
        }
        for (int i = 0; i < bound.Order.Count; i++)
        {
            SyntaxNode? ordRoot = i < bound.Syntax.OrderBy.Count ? bound.Syntax.OrderBy[i].Expression.Syntax.Root : null;
            effect = SemanticContract.Combine(effect, ClassifyExpression(bound.Order[i].Program, ordRoot, bound.Sources, outerSources, parameters));
        }
        if (bound.Tree is not null)
        {
            effect = SemanticContract.Combine(effect, ClassifySourceTreeEffect(bound.Tree, bound.Sources, outerSources, parameters));
        }
        if (bound.Crosstab is { } xt)
        {
            effect = SemanticContract.Combine(effect, ClassifyExpression(xt.Transform, null, bound.Sources, outerSources, parameters));
            effect = SemanticContract.Combine(effect, ClassifyExpression(xt.Pivot, null, bound.Sources, outerSources, parameters));
        }
        if (bound.Arms is not null)
        {
            for (int i = 0; i < bound.Arms.Count; i++)
            {
                effect = SemanticContract.Combine(effect, ClassifySelectEffect(bound.Arms[i], outerSources));
            }
        }
        for (int i = 0; i < bound.Sources.Count; i++)
        {
            if (bound.Sources[i].Subquery is { } derived)
            {
                effect = SemanticContract.Combine(effect, ClassifySelectEffect(derived, outerSources));
            }
        }
        for (int i = 0; i < bound.Subqueries.Count; i++)
        {
            BoundSubquery sub = bound.Subqueries[i];
            effect = SemanticContract.Combine(effect, ClassifySelectEffect(sub.Plan, bound.Sources));
            for (int o = 0; o < sub.OuterBindings.Count; o++)
            {
                effect = SemanticContract.Combine(effect, ClassifyExpression(sub.OuterBindings[o].Expression, null, bound.Sources, outerSources, parameters));
            }
        }
        return effect;
    }

    private static EffectClass ClassifySourceTreeEffect(
        SourceNode node,
        IReadOnlyList<SourceSlot> sources,
        IReadOnlyList<SourceSlot>? outerSources = null,
        IReadOnlyList<QueryParameter>? parameters = null) => node switch
    {
        JoinNode j => SemanticContract.Combine(
            SemanticContract.Combine(ClassifySourceTreeEffect(j.Left, sources, outerSources, parameters), ClassifySourceTreeEffect(j.Right, sources, outerSources, parameters)),
            ClassifyExpression(j.On, j.OnSyntax.Syntax.Root, sources, outerSources, parameters)),
        CrossNode c => c.Items.Aggregate(EffectClass.PureTotal, (acc, item) => SemanticContract.Combine(acc, ClassifySourceTreeEffect(item, sources, outerSources, parameters))),
        _ => EffectClass.PureTotal,
    };

    internal static ProvenanceRequirement ClassifyProvenance(BoundSelect bound, ResultKind kind)
    {
        if (bound.IsUnion || bound.IsCrosstab || bound.Grouped || bound.Predicate == SelectPredicate.Distinct || bound.Sources.Count == 0)
        {
            return ProvenanceRequirement.None;
        }

        // DISTINCTROW compares full source rows and retains base provenance per II-11 §3.1.
        if (bound.Predicate == SelectPredicate.DistinctRow)
        {
            return ProvenanceRequirement.BaseRowIds(Enumerable.Range(0, bound.Sources.Count).Where(i => bound.Sources[i].Subquery is null));
        }

        // Updatable Dynaset requires base RowIds; read-only Snapshot and ForwardOnly carry None.
        if (kind == ResultKind.Dynaset)
        {
            bool? updatable = bound.TryUpdatable(kind, out _);
            if (updatable != false)
            {
                return ProvenanceRequirement.BaseRowIds(Enumerable.Range(0, bound.Sources.Count).Where(i => bound.Sources[i].Subquery is null));
            }
        }

        return ProvenanceRequirement.None;
    }

    internal static OrderRequirement ClassifyOrder(BoundSelect bound, ResultKind kind)
    {
        bool orderSensitiveAgg = bound.Aggregates.Any(IsOrderSensitiveAggregate);
        bool topWithTies = bound.Top is not null && bound.Order.Count > 0;

        if (bound.Order.Count > 0)
        {
            var keys = ImmutableArray.CreateBuilder<OrderKeyRequirement>(bound.Order.Count);
            for (int i = 0; i < bound.Order.Count; i++)
            {
                OrderKey ok = bound.Order[i];
                string text = i < bound.Syntax.OrderBy.Count
                    ? bound.Syntax.Source[bound.Syntax.OrderBy[i].Expression.Start..bound.Syntax.OrderBy[i].Expression.End].Trim()
                    : $"col#{i}";
                int srcSlot = -1;
                int physCol = -1;
                if (ok.Program.BareField is { } bf)
                {
                    srcSlot = bf.Source;
                    physCol = bf.Column.PhysicalNumber;
                }
                keys.Add(new OrderKeyRequirement(text, ok.Descending, ok.MemoPrefix, ok.IsGuid, ok.OutputColumnIndex, srcSlot, physCol));
            }
            return new OrderRequirement(
                OrderRequirementKind.ExplicitOrderBy,
                OrderKeys: keys.ToImmutable(),
                HasOrderSensitiveAggregate: orderSensitiveAgg,
                TopWithTies: topWithTies);
        }

        // Single-table non-grouped/non-distinct/non-union/non-crosstab queries: preserve observed r-q105 cursor order contracts.
        if (!bound.IsUnion
            && !bound.IsCrosstab
            && !bound.Grouped
            && bound.Predicate == SelectPredicate.All
            && bound.Sources.Count == 1
            && bound.Sources[0].Subquery is null)
        {
            TableDefinition table = bound.Sources[0].Table;
            if (kind == ResultKind.Dynaset)
            {
                IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
                // Unfiltered Dynaset or pure PK prefix/range on non-IgnoreNulls PK follows PK index order (r-q105).
                PhysicalIndex? pk = FindNonIgnoreNullsPrimaryKey(table, idxRules);
                if (pk is not null && (bound.Where is null || IsPurePrimaryKeyRangeWhere(bound, pk)))
                {
                    return new OrderRequirement(
                        OrderRequirementKind.ExactIndexOrder,
                        RequiredPhysicalIndexNumber: pk.Number,
                        OrderKeys: ImmutableArray<OrderKeyRequirement>.Empty,
                        TopWithTies: false);
                }
            }
            return new OrderRequirement(OrderRequirementKind.ExactStorageOrder, OrderKeys: ImmutableArray<OrderKeyRequirement>.Empty, TopWithTies: false);
        }

        if (orderSensitiveAgg)
        {
            return new OrderRequirement(OrderRequirementKind.ExactStorageOrder, OrderKeys: ImmutableArray<OrderKeyRequirement>.Empty, HasOrderSensitiveAggregate: true, TopWithTies: false);
        }

        // Unordered multi-table joins, GROUP BY without order-sensitive aggregates, DISTINCT, UNION: planner-chosen order!
        return new OrderRequirement(OrderRequirementKind.AnyOrder, OrderKeys: ImmutableArray<OrderKeyRequirement>.Empty, HasOrderSensitiveAggregate: false, TopWithTies: false);
    }

    private static bool IsPurePrimaryKeyRangeWhere(BoundSelect bound, PhysicalIndex pk)
    {
        if (pk.Columns.Count == 0 || bound.SingleWhereOrder is not { } swo)
        {
            return false;
        }
        return swo.Kind == SingleTableWhereKind.ColumnRange
            && swo.Column is not null
            && swo.Column.PhysicalNumber == pk.Columns[0].PhysicalNumber;
    }

    internal static ImmutableHashSet<int> ClassifyNullRejectedSlots(BoundSelect bound)
    {
        if (bound.Where is null || bound.Syntax.Where?.Syntax.Root is not { } root || bound.Sources.Count == 0)
        {
            return ImmutableHashSet<int>.Empty;
        }
        var builder = ImmutableHashSet.CreateBuilder<int>();
        for (int i = 0; i < bound.Sources.Count; i++)
        {
            if (NullSafety.IsNullRejecting(root, i, bound.Sources))
            {
                builder.Add(i);
            }
        }
        return builder.ToImmutable();
    }

    internal static PhysicalIndex? FindNonIgnoreNullsPrimaryKey(TableDefinition table, IndexDescriptorRules idxRules)
    {
        foreach (LogicalIndex li in table.LogicalIndexes)
        {
            if (li.IndexType == idxRules.PrimaryKeyType)
            {
                PhysicalIndex? pi = FindPhysicalIndexByNumber(table, li.PhysicalNumber);
                if (pi is not null && !pi.IgnoreNulls(idxRules))
                {
                    return pi;
                }
            }
        }
        return null;
    }

    internal static PhysicalIndex? FindPhysicalIndexByNumber(TableDefinition table, int physicalNumber)
    {
        for (int i = 0; i < table.PhysicalIndexes.Count; i++)
        {
            if (table.PhysicalIndexes[i].Number == physicalNumber)
            {
                return table.PhysicalIndexes[i];
            }
        }
        return null;
    }

    private static bool IsSafeLogicalOperand(
        SyntaxNode? node,
        IReadOnlyList<SourceSlot>? sources,
        IReadOnlyList<SourceSlot>? outerSources,
        IReadOnlyList<QueryParameter>? parameters = null)
    {
        if (node is null)
        {
            return false;
        }
        switch (node.Kind)
        {
            case SyntaxKind.IsNull:
            case SyntaxKind.Between:
            case SyntaxKind.In:
            case SyntaxKind.Like:
                return true;
            case SyntaxKind.Unary when node.Operation == ScalarOperation.Not:
                return true;
            case SyntaxKind.Binary when node.Operation is ScalarOperation.Equal or ScalarOperation.NotEqual
                or ScalarOperation.Less or ScalarOperation.LessOrEqual or ScalarOperation.Greater or ScalarOperation.GreaterOrEqual
                or ScalarOperation.And or ScalarOperation.Or or ScalarOperation.Xor or ScalarOperation.Eqv or ScalarOperation.Imp:
                return true;
            case SyntaxKind.Call:
            {
                string fn = NullSafety.UnqualifyFunctionName(node.Text);
                return fn.Equals("IsNull", StringComparison.OrdinalIgnoreCase)
                    || fn.Equals("IsNumeric", StringComparison.OrdinalIgnoreCase)
                    || fn.Equals("IsDate", StringComparison.OrdinalIgnoreCase)
                    || fn.Equals("IsEmpty", StringComparison.OrdinalIgnoreCase);
            }
            default:
                return InferComparisonDomain(node, sources, outerSources, parameters) is ComparisonDomain.Boolean or ComparisonDomain.Numeric or ComparisonDomain.Null;
        }
    }

    private static bool IsSafeConcatOperand(
        SyntaxNode? node,
        IReadOnlyList<SourceSlot>? sources,
        IReadOnlyList<SourceSlot>? outerSources,
        IReadOnlyList<QueryParameter>? parameters = null)
    {
        if (node is null)
        {
            return false;
        }
        return InferComparisonDomain(node, sources, outerSources, parameters) is ComparisonDomain.Text
            or ComparisonDomain.Numeric
            or ComparisonDomain.DateTime
            or ComparisonDomain.Boolean
            or ComparisonDomain.Null;
    }

    /// <summary>
    /// Checks whether comparing two syntax operands is statically type-domain compatible (no ACE 3464 Type Mismatch).
    /// Returns false conservatively when domains differ or cannot be proved compatible.
    /// </summary>
    internal static bool AreComparisonOperandsTypeSafe(
        SyntaxNode? left,
        SyntaxNode? right,
        IReadOnlyList<SourceSlot>? sources,
        IReadOnlyList<SourceSlot>? outerSources = null,
        IReadOnlyList<QueryParameter>? parameters = null)
    {
        if (left is null || right is null)
        {
            return false;
        }
        ComparisonDomain d1 = InferComparisonDomain(left, sources, outerSources, parameters);
        ComparisonDomain d2 = InferComparisonDomain(right, sources, outerSources, parameters);
        if (d1 == ComparisonDomain.Null || d2 == ComparisonDomain.Null)
        {
            return true; // Comparing anything to Null yields Null (never throws 3464).
        }
        if (d1 == ComparisonDomain.Unknown || d2 == ComparisonDomain.Unknown)
        {
            return false; // Conservative: unknown operand might mismatch at runtime.
        }
        return d1 == d2;
    }

    internal enum ComparisonDomain : byte
    {
        Unknown = 0,
        Null = 1,
        Numeric = 2,
        Text = 3,
        DateTime = 4,
        Boolean = 5,
        Guid = 6,
    }

    internal static ComparisonDomain InferComparisonDomain(
        SyntaxNode node,
        IReadOnlyList<SourceSlot>? sources,
        IReadOnlyList<SourceSlot>? outerSources = null,
        IReadOnlyList<QueryParameter>? parameters = null)
    {
        switch (node.Kind)
        {
            case SyntaxKind.Literal:
                return node.Literal switch
                {
                    LiteralKind.Null => ComparisonDomain.Null,
                    LiteralKind.Number => ComparisonDomain.Numeric,
                    LiteralKind.Text => ComparisonDomain.Text,
                    LiteralKind.Date => ComparisonDomain.DateTime,
                    LiteralKind.Boolean => ComparisonDomain.Boolean,
                    LiteralKind.Guid => ComparisonDomain.Guid,
                    _ => ComparisonDomain.Unknown,
                };

            case SyntaxKind.Unary when node.Operation == ScalarOperation.Negate && node.Left is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number }:
                return ComparisonDomain.Numeric;

            case SyntaxKind.Name when !node.IsParameterMarker && !string.IsNullOrEmpty(node.Text):
                // Declared parameters shadow column names and carry a guaranteed adapted DAO type at Open.
                if (parameters is { Count: > 0 })
                {
                    string stripped = NullSafety.StripBrackets(node.Text);
                    for (int i = 0; i < parameters.Count; i++)
                    {
                        if (parameters[i].Declared && parameters[i].Is(stripped))
                        {
                            return FieldTypeToDomain(parameters[i].DaoType);
                        }
                    }
                }
                if (sources is not null
                    && NullSafety.TryResolveColumn(node.Text, sources, out int slotIndex, out ColumnDescriptor? col, out int derivedIdx))
                {
                    if (col is not null)
                    {
                        return NativeTypeToDomain(col.TypeCode);
                    }
                    if (derivedIdx >= 0 && sources[slotIndex].Subquery is { } sub && derivedIdx < sub.Columns.Count)
                    {
                        return FieldTypeToDomain(sub.Columns[derivedIdx].FieldType);
                    }
                }
                if (outerSources is not null
                    && NullSafety.TryResolveColumn(node.Text, outerSources, out int outerSlot, out ColumnDescriptor? outerCol, out int outerDerived))
                {
                    if (outerCol is not null)
                    {
                        return NativeTypeToDomain(outerCol.TypeCode);
                    }
                    if (outerDerived >= 0 && outerSources[outerSlot].Subquery is { } outerSub && outerDerived < outerSub.Columns.Count)
                    {
                        return FieldTypeToDomain(outerSub.Columns[outerDerived].FieldType);
                    }
                }
                return ComparisonDomain.Unknown;

            default:
                return ComparisonDomain.Unknown;
        }
    }

    internal static ComparisonDomain NativeTypeToDomain(byte nativeType) => nativeType switch
    {
        NativeTypes.Byte or NativeTypes.Integer or NativeTypes.Long or NativeTypes.BigInt
            or NativeTypes.Currency or NativeTypes.Single or NativeTypes.Double or NativeTypes.Numeric => ComparisonDomain.Numeric,
        NativeTypes.Text or NativeTypes.Memo => ComparisonDomain.Text,
        NativeTypes.DateTime or NativeTypes.ExtendedDateTime => ComparisonDomain.DateTime,
        NativeTypes.Boolean => ComparisonDomain.Boolean,
        NativeTypes.Guid => ComparisonDomain.Guid,
        _ => ComparisonDomain.Unknown,
    };

    internal static ComparisonDomain FieldTypeToDomain(int? daoFieldType) => daoFieldType switch
    {
        2 or 3 or 4 or 5 or 6 or 7 or 16 or 19 or 20 or 23 => ComparisonDomain.Numeric, // Byte, Integer, Long, Currency, Single, Double, BigInt (16/19/23), Decimal
        10 or 12 => ComparisonDomain.Text, // Text, Memo
        8 or 26 => ComparisonDomain.DateTime, // Date, DateTime2
        1 => ComparisonDomain.Boolean,
        15 => ComparisonDomain.Guid,
        _ => ComparisonDomain.Unknown,
    };
}
