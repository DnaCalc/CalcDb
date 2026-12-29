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

/// <summary>
/// The database a statement binds and runs against (II-11 §1: SQL is a client of native storage): its tables by name, the
/// rows of a table through the ISAM, and the expression context (locale, Database compare with the file's sort order).
/// The DAO and ADO layers implement it over their open database; the tests over a fixture image.
/// </summary>
public interface ISqlDatabase
{
    /// <summary>The local table of that name (case-insensitive), or null.</summary>
    TableDefinition? Table(string name);

    /// <summary>Whether a saved query has that name (a query source is not bound yet: NotModelled.QuerySource).</summary>
    bool IsQuery(string name);

    /// <summary>
    /// Rendered SQL of a saved SELECT query/view named <paramref name="name"/>, or null when unavailable or non-SELECT
    /// (r-q50-jk44-ddl-vis/ddl-view-create-drop-*: <c>SELECT ID, A FROM V1 ORDER BY ID</c>).
    /// </summary>
    string? SavedSelectSql(string name) => null;

    /// <summary>A reader over the table's rows, or null with the storage failure.</summary>
    RowReader? OpenRows(TableDefinition table, out string? failure);

    /// <summary>
    /// A navigator over one physical index of <paramref name="table"/>, or null with <paramref name="failure"/> set when
    /// opening it fails.
    /// </summary>
    IndexNavigator? OpenIndex(TableDefinition table, PhysicalIndex index, out string? failure);

    ExpressionContext Context { get; }

    /// <summary>Optional opt-in host extension context for non-portable UDF execution (null for standalone behavior).</summary>
    ExpressionHostContext? HostContext => null;

    /// <summary>
    /// Whether the local table <paramref name="name"/> is a system table whose rows SQL <c>SELECT</c> cannot read
    /// under default Admin (ACE 3112; <c>evidence/r-cat-1/catalog-accdb</c>, <c>evidence/r-cat-1/catalog-mdb</c>,
    /// <c>evidence/r-cat-1b/rel-msys-rows</c>,
    /// <c>evidence/r-q73-lab-ready-gate/drop-table-after-drop-index-and-complex-drop-accdb</c>). Defaults to checking
    /// <see cref="TableDefinition.TableType"/> == <c>0x53</c> (<c>MSysObjects</c>, <c>MSysACEs</c>, <c>MSysQueries</c>,
    /// <c>MSysRelationships</c>) plus the ACCDB complex system tables (<c>MSysComplexColumns</c>,
    /// <c>MSysComplexType_*</c>, <c>MSysComplexTypeVH_*</c>), which carry <c>TableType == 0x4E</c> with
    /// <c>MSysObjects.Flags &amp; 0x80000000</c>. Catalog-backed implementations may override from <c>CatalogEntry.Flags</c>.
    /// </summary>
    bool IsSystemTable(string name, TableDefinition table) =>
        table.TableType == 0x53
        || CatalogObjectClassifier.IsRestrictedComplexSystemTableName(name);

    /// <summary>Complex column metadata (MSysComplexColumns) for <paramref name="table"/>, or empty when none/unsupported.</summary>
    IReadOnlyList<ComplexColumnInfo>? ComplexColumns(string tableName, TableDefinition table, out string? failure)
    {
        failure = null;
        return [];
    }

    /// <summary>Opens a complex column's backing flat table definition (<c>f_*_*</c>), or null when unsupported.</summary>
    TableDefinition? OpenComplexFlatTable(int flatTableId, out string? failure)
    {
        failure = null;
        return null;
    }

    /// <summary>
    /// Resolves an ACE error (for example 3024, 3343, 3045, or 3031) or named <c>NotModelled.LinkedTable*</c> failure
    /// when <paramref name="name"/> is a linked table whose backing table could not be opened locally, or null when
    /// <paramref name="name"/> is not a linked table (II-14 §18, R-LINK-1, BUG-CRB-042).
    /// </summary>
    SqlFailure? TryResolveLinkedTableFailure(string name) => null;

    /// <summary>
    /// Optional monotonic catalog schema generation incremented after DDL changes so <see cref="Planning.PreparedPlanCache"/>
    /// invalidates stale cached plans cleanly (W-14 Phase 4, II-11 §32).
    /// </summary>
    long SchemaGeneration => PlanCache?.CurrentSchemaGeneration ?? 0;

    /// <summary>Optional session-scoped bounded LRU <see cref="Planning.PreparedPlanCache"/> for this database host.</summary>
    Planning.PreparedPlanCache? PlanCache => null;
}

/// <summary>One FROM source occurrence (II-11 §2: each occurrence is its own slot, even for one table twice).</summary>
public sealed class SourceSlot
{
    private readonly Dictionary<string, ColumnDescriptor> _columns;

    internal SourceSlot(int index, string scopeName, string tableName, TableDefinition table)
    {
        Index = index;
        ScopeName = scopeName;
        TableName = tableName;
        Table = table;
        _columns = new Dictionary<string, ColumnDescriptor>(StringComparer.OrdinalIgnoreCase);
        foreach (ColumnDescriptor c in table.Columns)
        {
            _columns.TryAdd(c.Name, c);
        }
        IndexLeaders = ExpressionSchema.IndexLeaders(table);
    }

    internal SourceSlot(int index, string scopeName, BoundSelect subquery)
    {
        Index = index;
        ScopeName = scopeName;
        TableName = "";
        Table = null!;
        Subquery = subquery;
        ReferencedColumns = new bool[subquery.Columns.Count];
        _columns = [];
        IndexLeaders = [];
    }

    public int Index { get; }

    /// <summary>The name the statement knows the source by: its alias, else its table name (or "" for an unnamed derived table).</summary>
    public string ScopeName { get; }

    /// <summary>The table's own name, as the catalog spells it, or "" for a derived table.</summary>
    public string TableName { get; }

    /// <summary>Whether the FROM source declared an explicit alias (<c>AS d</c>).</summary>
    internal bool HasAlias { get; init; }

    public TableDefinition Table { get; }

    /// <summary>The bound derived table when this slot is <c>(SELECT …)</c>; null for a base table.</summary>
    internal BoundSelect? Subquery { get; }

    /// <summary>Saved query name when this derived slot was expanded from a saved SELECT view.</summary>
    internal string? SavedQueryName { get; init; }

    /// <summary>For a derived-table slot, which output columns of <see cref="Subquery"/> are referenced by the outer query.</summary>
    internal bool[]? ReferencedColumns { get; }

    internal HashSet<int> IndexLeaders { get; }

    internal IndexedTextLikeKind QueryIndexedLike(ColumnDescriptor column) =>
        Table is null ? IndexedTextLikeKind.None : ExpressionSchema.ClassifyIndexedTextLike(Table, column);

    public ColumnDescriptor? Column(string name) => _columns.GetValueOrDefault(name);

    internal int SubqueryColumn(string name) => SubqueryColumn(name, out _);

    internal int SubqueryColumn(string name, out bool ambiguous)
    {
        ambiguous = false;
        if (Subquery is null)
        {
            return -1;
        }
        for (int i = 0; i < Subquery.Columns.Count; i++)
        {
            if (string.Equals(Subquery.Columns[i].Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }
        // evidence/r-q77-lab-ready-gate/sql-replace-default-dt2-forms-and-guid-where (c92cc58be8.a1 calls 181, 182):
        // When a derived table selects duplicate-named base columns from distinct tables (e.g. SELECT T1.Id, T2.Id ...),
        // Collisions() disambiguates their output names to "T1.Id" and "T2.Id". Referencing the shared leaf name ("Id"
        // or "sub.Id") from the outer query fails 3079 (ambiguous field reference), not 3061 (unbound parameter).
        if (!name.Contains('.'))
        {
            int suffixMatches = 0;
            for (int i = 0; i < Subquery.Columns.Count; i++)
            {
                ResultColumn c = Subquery.Columns[i];
                if (!c.IsCollisionDisambiguated)
                {
                    continue;
                }
                int dot = c.Name.LastIndexOf('.');
                if (dot > 0
                    && string.Equals(c.Name[(dot + 1)..], name, StringComparison.OrdinalIgnoreCase)
                    && ++suffixMatches >= 2)
                {
                    ambiguous = true;
                    return -1;
                }
            }
        }
        return -1;
    }
}

/// <summary>
/// A node of the bound FROM tree (II-11 §2 SourceSyntax bound to slots; §8 nested loops): a table occurrence, a join of
/// two subtrees with its ON program, or a comma list (a cross product the WHERE filters).
/// </summary>
internal abstract class SourceNode
{
    /// <summary>The source slots of the subtree, in textual order.</summary>
    public List<int> Slots { get; } = [];
}

internal sealed class TableNode : SourceNode
{
    public TableNode(int slot) => Slots.Add(slot);
}

internal sealed class JoinNode : SourceNode
{
    public JoinNode(JoinKind kind, SourceNode left, SourceNode right, Fragment on)
    {
        Kind = kind;
        Left = left;
        Right = right;
        OnSyntax = on;
        Slots.AddRange(left.Slots);
        Slots.AddRange(right.Slots);
    }

    public JoinKind Kind { get; }

    public SourceNode Left { get; }

    public SourceNode Right { get; }

    public Fragment OnSyntax { get; }

    public BoundExpression? On { get; set; }

    /// <summary>
    /// Preserved-side-only ON conjunct(s) on a parenthesized two-table base <c>LEFT JOIN</c>
    /// (<c>evidence/r-q76-lab-ready-gate/having-without-groupby-and-join-on-conjuncts</c> <c>60c3603df0.a1</c> calls 47-48).
    /// </summary>
    public BoundExpression? PreservedOnFilter { get; set; }

    /// <summary>
    /// Cross-side-only ON conjunct(s) paired with <see cref="PreservedOnFilter"/> so preserved-side conjuncts are evaluated
    /// once per outer row without re-evaluating inside the inner loop.
    /// </summary>
    public BoundExpression? CrossSideOn { get; set; }
}

internal sealed class CrossNode : SourceNode
{
    public CrossNode(List<SourceNode> items)
    {
        Items = items;
        foreach (SourceNode item in items)
        {
            Slots.AddRange(item.Slots);
        }
    }

    public List<SourceNode> Items { get; }
}

/// <summary>
/// The form of a two-table join covered by qualified.md R-SQL-1 SQL-J, PAR-ORDER ("the row order of a two-table join
/// without ORDER BY"): a comma cross join, an equality join (INNER JOIN ... ON a = b or comma list with WHERE a = b),
/// or an outer equality join (LEFT / RIGHT JOIN ... ON a = b).
/// </summary>
internal enum TwoTableJoinForm : byte
{
    Cross,
    InnerEquality,
    LeftEquality,
    RightEquality,
}

/// <summary>
/// Bound classification of a two-table join: its form, the join key column and leading physical index on each side
/// (for equality and outer joins), whether an extra WHERE clause touches both tables or any indexed column, whether
/// there is any extra WHERE beyond the join condition, and whether the join was written as a comma list.
/// </summary>
internal sealed record TwoTableJoin(
    TwoTableJoinForm Form,
    ColumnDescriptor? LeftKey,
    ColumnDescriptor? RightKey,
    PhysicalIndex? LeftIndex,
    PhysicalIndex? RightIndex,
    bool AmbiguousLeftIndex,
    bool AmbiguousRightIndex,
    bool WhereTouchesBothOrIndexed,
    bool HasExtraWhere,
    bool IsCommaJoin);

/// <summary>
/// Classification of a single-table SELECT's WHERE clause for ACE's unordered dynaset row order
/// (qualified.md R-CURSOR-1 CUR-POP, R-SQL-1 SQL-J, PAR-ORDER; evidence/r-q14-dynaset-order/*).
/// </summary>
internal enum SingleTableWhereKind : byte
{
    /// <summary>No WHERE clause: ACE chooses an index (PK, then unique, then most distinct keys, ties by last name), else storage order.</summary>
    None,

    /// <summary>
    /// A recorded single-column range shape: bare column on the left with a literal bound (&lt;, &lt;=, &gt;, &gt;=),
    /// BETWEEN with ascending literal bounds, <c>col &gt;= a AND col &lt;= b</c> in that order, <c>NOT (col &lt; a)</c>,
    /// or Text <c>LIKE</c> with a non-wildcard literal prefix.
    /// </summary>
    ColumnRange,

    /// <summary>A range on one bare column where a bound reads a parameter (Open: whether a parameter keeps the range is not recorded).</summary>
    ParameterRange,

    /// <summary>
    /// An unrecorded range-like shape on one bare column (literal-on-left, multiple NOTs, NOT around &lt;=/&gt;/&gt;=,
    /// reversed two-bound AND order, reversed BETWEEN, or column-free non-literal expression bounds).
    /// </summary>
    UnrecordedRangeShape,

    /// <summary>Leading-wildcard LIKE on a Text column (Open when the column has an index).</summary>
    LeadingWildcardLike,

    /// <summary>LIKE on a non-Text column (Open when the column has an index; LIKE index walk is recorded only on Text).</summary>
    NonTextLike,

    /// <summary>OR of equalities on one bare column (Open: text-forms asked only where storage and index order agree).</summary>
    OrEqualities,

    /// <summary>Any other WHERE predicate: storage order, even with a primary key.</summary>
    Other,
}

internal sealed record SingleTableWhereOrder(SingleTableWhereKind Kind, ColumnDescriptor? Column);

/// <summary>
/// A parameter of a statement (II-11 §2: declaration origin and inferred uses kept apart): a PARAMETERS declaration or a
/// name the sources do not resolve, which is an implicit Text parameter (qualified.md R-SQL-1 SQL-B). Its value comes
/// with each open, adapted to its type when assigned (<see cref="SqlParameters.Adapt"/>).
/// </summary>
public sealed record QueryParameter(string Name, int DaoType, bool Declared, int? FieldType = null)
{
    /// <summary>Whether this parameter is referenced by at least one expression in the statement.</summary>
    internal bool Used { get; set; }

    /// <summary>The name a reference spells: <see cref="Name"/> without the brackets it was written with.</summary>
    internal string Key => NormalizeParameterKey(Name);

    /// <summary>
    /// Strip enclosing brackets around each '.' / '!' segment so declared form-path parameters such as
    /// <c>Forms![Sales Dialog]!StartDate</c> and <c>[__Subform1].Form!OrderID</c> match expression Name nodes
    /// (evidence/r-q82-ready-gate/querydef-bracketed-params-form-path-and-pivot-in-accdb 8117ccb851.a1 calls 18, 20, 33[1], 33[2]).
    /// </summary>
    internal static string NormalizeParameterKey(string name)
    {
        if (!name.Contains('['))
        {
            return name;
        }
        if (name is ['[', .., ']'] && name.IndexOf(']', 1) == name.Length - 1)
        {
            return name[1..^1];
        }
        var sb = new System.Text.StringBuilder(name.Length);
        int i = 0;
        while (i < name.Length)
        {
            if (name[i] == '[')
            {
                int close = name.IndexOf(']', i + 1);
                if (close > i)
                {
                    sb.Append(name, i + 1, close - i - 1);
                    i = close + 1;
                    continue;
                }
            }
            sb.Append(name[i]);
            i++;
        }
        return sb.ToString();
    }

    /// <summary>Whether a name node's text refers to this parameter.</summary>
    internal bool Is(string name) => string.Equals(Key, name, StringComparison.OrdinalIgnoreCase);

    /// <summary>The VARIANT type a value of the parameter has after assignment.</summary>
    internal VarType Declaring => DaoType switch
    {
        1 => VarType.Bool,
        2 => VarType.UI1,
        3 => VarType.I2,
        4 => VarType.I4,
        5 => VarType.Currency,
        6 => VarType.R4,
        7 => VarType.R8,
        8 => VarType.Date,
        9 or 11 => VarType.Array | VarType.UI1,
        19 => VarType.I8,
        _ => VarType.Bstr,
    };
}

/// <summary>How a result column's DAO Field.Type is known (qualified.md "the DAO Field.Type of a projected column").</summary>
public enum ColumnTypeRule : byte
{
    /// <summary>Fixed at binding: a stored column's type, an aggregate's, or 9 for a Null-literal operator.</summary>
    Bound,

    /// <summary>
    /// The Null literal or an operator with a Null-literal operand: 9 when its value at open is Null; otherwise its static
    /// type is not identified (<c>7 &amp; Null</c> is 10, <c>False And Null</c> 3).
    /// </summary>
    NullAtOpen,

    /// <summary>
    /// A computed column whose static type is not identified (<see cref="ResultColumn.TypeOpen"/> names it); its values are
    /// the evaluator's inner values, which DAO converts to that type.
    /// </summary>
    NotModelled,

    /// <summary>
    /// Two undeclared parameters subtracted (<c>[ua] - [ub]</c>; r-expr-1/c-date-payloads bd3dea3b00.a1 #180[0].1[2].1):
    /// 7 (Double) when the parameter-only expression evaluates to <c>VT_R8</c> at open; pre-open and Null stay named.
    /// </summary>
    DoubleAtOpen,
}

/// <summary>
/// The base-table column a <see cref="ResultColumn"/> directly projects (possibly aliased, in a plain, DISTINCT,
/// DISTINCTROW, joined, or GROUP BY key position). Null on <see cref="ResultColumn.SourceColumn"/> for expressions,
/// aggregates, unions, parameters, and derived-table columns.
/// </summary>
public sealed record ColumnSource(int SourceIndex, string TableName, TableDefinition Table, ColumnDescriptor Column);

/// <summary>
/// How a <see cref="ResultColumn"/> derives from its query's sources (qualified.md R-CURSOR-1 CUR-PROV;
/// r-fix-cursor-dao/field-metadata-rw, r-def-cursor-dao/query-field-metadata-aggregates, prov-aggregate-groupby,
/// prov-union-crosstab).
/// </summary>
public enum ColumnOrigin : byte
{
    /// <summary>A direct base-table column (bare, qualified, aliased, or expanded from <c>*</c>).</summary>
    BaseColumn,

    /// <summary>A bare base-table column projected as a GROUP BY key.</summary>
    GroupKey,

    /// <summary>A computed expression (not a bare base-table column or bare aggregate).</summary>
    Expression,

    /// <summary>A bare aggregate call (<c>Count</c>, <c>Sum</c>, <c>Avg</c>, <c>Min</c>, <c>Max</c>, <c>First</c>, <c>Last</c>).</summary>
    Aggregate,

    /// <summary>A union output column.</summary>
    Union,

    /// <summary>A bare query parameter.</summary>
    Parameter,

    /// <summary>A bare column passed through from a derived table.</summary>
    DerivedColumn,
}

/// <summary>Which SQL aggregate function a <see cref="ColumnOrigin.Aggregate"/> <see cref="ResultColumn"/> computes.</summary>
public enum ResultAggregateKind : byte
{
    None,
    CountRows,
    Count,
    Sum,
    Avg,
    Min,
    Max,
    First,
    Last,
    Var,
    VarP,
    StDev,
    StDevP,
}

/// <summary>A result column (II-11 §3 result schema): its name, its DAO metadata and the program that computes it.</summary>
public sealed class ResultColumn
{
    internal ResultColumn(string name, BoundExpression program, SyntaxNode? root = null)
    {
        Name = name;
        Program = program;
        Root = root;
    }

    public string Name { get; }

    public ColumnTypeRule TypeRule { get; internal set; }

    /// <summary>The Field.Type when <see cref="TypeRule"/> is Bound.</summary>
    public int? FieldType { get; internal set; }

    /// <summary>Why the type is not known, when it is not.</summary>
    public string? TypeOpen { get; internal set; }

    /// <summary>For <see cref="ColumnTypeRule.NullAtOpen"/>: the Field.Type when the value at open is not Null, where recorded.</summary>
    internal int? NonNullType { get; set; }

    /// <summary>Field.Size of a stored column, or null.</summary>
    public int? Size { get; internal set; }

    /// <summary>How this column derives from its sources (base column, GROUP BY key, expression, aggregate, union, parameter, derived).</summary>
    public ColumnOrigin Origin { get; internal set; }

    /// <summary>When <see cref="Origin"/> is <see cref="ColumnOrigin.Aggregate"/>, the aggregate function computed.</summary>
    public ResultAggregateKind Aggregate { get; internal set; }

    /// <summary>When <see cref="Origin"/> is <see cref="ColumnOrigin.Aggregate"/> over a bare base column, that column's descriptor.</summary>
    public ColumnDescriptor? AggregateColumn { get; internal set; }

    /// <summary>Static ADO/OLE DB Decimal precision when bound from a recorded Decimal expression or aggregate shape, else null.</summary>
    public byte? DecimalPrecision { get; internal set; }

    /// <summary>Static ADO/OLE DB Decimal scale when bound from a recorded Decimal expression or aggregate shape, else null.</summary>
    public byte? DecimalScale { get; internal set; }

    /// <summary>True when this column projects a <c>GROUP BY</c> expression key (e.g. <c>Left(S, 1)</c>, <c>Year(D)</c>, <c>N \ 10</c>).</summary>
    public bool IsGroupExpressionKey { get; internal set; }

    /// <summary>True when this column projects a bare scalar subquery <c>(SELECT …)</c>.</summary>
    public bool IsScalarSubquery { get; internal set; }

    /// <summary>True when this column is a dynamic or fixed pivot value column of a <c>TRANSFORM</c> crosstab.</summary>
    public bool IsCrosstabPivot { get; internal set; }

    /// <summary>
    /// True when <c>Collisions()</c> renamed this unaliased base column to a table-qualified name (<c>T1.Id</c>, <c>T2.Id</c>)
    /// because multiple FROM sources projected the same column leaf name
    /// (<c>evidence/r-q77-lab-ready-gate/sql-replace-default-dt2-forms-and-guid-where</c> <c>c92cc58be8.a1</c> calls 181-182).
    /// </summary>
    internal bool IsCollisionDisambiguated { get; set; }

    /// <summary>
    /// The resolved base-table column when <see cref="Origin"/> is <see cref="ColumnOrigin.BaseColumn"/> or
    /// <see cref="ColumnOrigin.GroupKey"/>; null for expressions, aggregates, unions, parameters, and derived-table columns.
    /// </summary>
    public ColumnSource? SourceColumn { get; internal set; }

    /// <summary>Field.SourceTable and SourceField: the table and column of a stored column or single-column expression, "" for column-free expressions/aggregates/unions/DISTINCT expressions, null when not identified.</summary>
    public string? SourceTable { get; internal set; }

    public string? SourceField { get; internal set; }

    internal BoundExpression Program { get; }

    /// <summary>The select item's expression (borrowed from the bound statement's syntax); null for a <c>*</c> column.</summary>
    internal SyntaxNode? Root { get; }

    /// <summary>A union column's conversion of its arms' values (qualified.md R-SQL-1 SQL-UNION-01..04).</summary>
    internal UnionConversion Union { get; set; }

    /// <summary>
    /// Separate condition/branch plan for SELECT-list <c>IIf(cond, trueExpr, falseExpr)</c> expressions involving bare
    /// <c>GUID</c>/<c>BINARY</c>/<c>VARBINARY</c>/<c>LONGBINARY</c> columns or <c>IsNull(col)</c> over them
    /// (<c>evidence/r-q104-ready-gate/dao-recordcount-fetchfailure-and-fieldtype-edges-accdb-mdb</c> <c>db321fee93.a1</c> calls 201-280, 554-588).
    /// </summary>
    internal IIfProjectionPlan? ConditionalPlan { get; set; }

    /// <summary>True when this column projects <c>IIf(..., D2, Null)</c> returning DAO Type 26 Size 42 with truncated subseconds (<c>db321fee93.a1</c> call 253).</summary>
    internal bool IsExtendedDateTimeIIf { get; set; }

    /// <summary>True when this column's root expression is a direct SQL domain function call (<c>DLookup</c>, <c>DMin</c>, <c>DMax</c>, etc.).</summary>
    internal bool IsDomainFunctionCall { get; set; }

    /// <summary>
    /// Base table name for a same-table multi-column expression (e.g. <c>ID + N</c>, <c>IIf(ID &gt; 0, S, Null)</c>).
    /// Kept separate from <see cref="SourceTable"/> (which stays <see langword="null"/> alongside <see cref="SourceField"/>)
    /// so ADO client vs server origin rules remain distinct while DAO <see cref="DaoSourceTable"/> / <see cref="DaoSourceField"/>
    /// expose <c>(&lt;Table&gt;, "")</c> (<c>evidence/r-q120-dao-field-info-and-querydef-fields/field-info-expr-agg-join-{accdb,mdb}</c>).
    /// </summary>
    public string? SameTableMultiColumnSourceTable { get; internal set; }

    /// <summary>DAO <c>Field.SourceTable</c>, including same-table multi-column expressions.</summary>
    public string? DaoSourceTable => SourceTable ?? SameTableMultiColumnSourceTable;

    /// <summary>DAO <c>Field.SourceField</c>, reporting <c>""</c> for same-table multi-column expressions.</summary>
    public string? DaoSourceField => SourceField ?? (SameTableMultiColumnSourceTable is not null ? "" : null);

    /// <summary>
    /// True when this column projects an all-Null <c>IIf(cond, Null, Null)</c> expression
    /// (<c>evidence/r-q120-dao-field-info-and-querydef-fields/field-info-expr-agg-join-{accdb,mdb}</c>,
    /// <c>qdf-transform-projections-{accdb,mdb}</c>).
    /// </summary>
    public bool IsAllNullIIf { get; internal set; }

    /// <summary>
    /// When <see cref="Origin"/> is <see cref="ColumnOrigin.DerivedColumn"/>, the inner derived-table column it projects,
    /// allowing COM metadata to trace underlying base-column attributes and stored properties without exposing a direct
    /// outer <see cref="SourceColumn"/> edit binding.
    /// </summary>
    public ResultColumn? DerivedInnerColumn { get; internal set; }

    internal int DerivedSourceIndex { get; set; } = -1;

    internal int DerivedColumnIndex { get; set; } = -1;

    /// <summary>Walks through any <see cref="DerivedInnerColumn"/> chain to the underlying base-table <see cref="ColumnSource"/>, if any.</summary>
    public ColumnSource? UnderlyingSourceColumn()
    {
        ResultColumn? current = this;
        while (current is not null)
        {
            if (current.SourceColumn is { } sc)
            {
                return sc;
            }
            current = current.DerivedInnerColumn;
        }
        return null;
    }

    /// <summary>
    /// Whether the column is a constant that contains a function call: it is evaluated once at OpenRecordset (qualified.md
    /// R-EXPR-1 EXPR-STAGE, r-q3-sql/constant-phase); a constant of operators over literals alone is evaluated at the read.
    /// An In list counts with the calls: <c>5 In ('5')</c>, <c>5 In (1, '5')</c> and <c>'5' In (5)</c> fail 3464 at open
    /// where <c>5 Between '1' And '9'</c> fails at the read (r-expr-1b/cmp-between-in).
    /// </summary>
    internal bool FoldsAtOpen => ConditionalPlan is null && Program.IsConstant && Root is { } root && BoundSelect.Walk(root).Any(n => n.Kind is SyntaxKind.Call or SyntaxKind.In);

    /// <summary>True when this column was given an explicit <c>AS alias</c> in the SELECT list.</summary>
    internal bool HasExplicitAlias { get; set; }

    /// <summary>Return a copy of this column metadata under <paramref name="name"/>, borrowing <see cref="Program"/>.</summary>
    internal ResultColumn WithName(string name) => new(name, Program, Root)
    {
        HasExplicitAlias = HasExplicitAlias,
        Origin = Origin,
        Aggregate = Aggregate,
        AggregateColumn = AggregateColumn,
        DecimalPrecision = DecimalPrecision,
        DecimalScale = DecimalScale,
        IsGroupExpressionKey = IsGroupExpressionKey,
        IsScalarSubquery = IsScalarSubquery,
        IsCrosstabPivot = IsCrosstabPivot,
        ConditionalPlan = ConditionalPlan,
        IsExtendedDateTimeIIf = IsExtendedDateTimeIIf,
        IsDomainFunctionCall = IsDomainFunctionCall,
        IsAllNullIIf = IsAllNullIIf,
        DerivedInnerColumn = DerivedInnerColumn,
        DerivedSourceIndex = DerivedSourceIndex,
        DerivedColumnIndex = DerivedColumnIndex,
        SourceColumn = SourceColumn,
        TypeRule = TypeRule,
        FieldType = FieldType,
        NonNullType = NonNullType,
        Union = Union,
        TypeOpen = TypeOpen,
        Size = Size,
        SourceTable = SourceTable,
        SourceField = SourceField,
        SameTableMultiColumnSourceTable = SameTableMultiColumnSourceTable,
    };
}

internal sealed class IIfProjectionPlan(
    BoundExpression? condition,
    BoundExpression? isNullTarget,
    BoundExpression trueBranch,
    BoundExpression falseBranch) : IDisposable
{
    public BoundExpression? Condition { get; } = condition;

    public BoundExpression? IsNullTarget { get; } = isNullTarget;

    public BoundExpression TrueBranch { get; } = trueBranch;

    public BoundExpression FalseBranch { get; } = falseBranch;

    public void Dispose()
    {
        Condition?.Dispose();
        IsNullTarget?.Dispose();
        TrueBranch.Dispose();
        FalseBranch.Dispose();
    }
}

/// <summary>The aggregates of a grouped SELECT (II-11 §14: an aggregate descriptor per occurrence).</summary>
internal enum AggregateKind : byte
{
    CountRows,
    Count,
    Sum,
    Avg,
    Min,
    Max,
    First,
    Last,
    Var,
    VarP,
    StDev,
    StDevP,
}

/// <summary>An aggregate occurrence: its function, its argument over the input row, and its result type.</summary>
internal sealed class AggregateSpec(AggregateKind kind, SyntaxNode node, BoundExpression? argument, VarType result, int fieldType, ColumnDescriptor? sourceColumn = null, bool floatingInput = false, bool decimalSumToDouble = false)
{
    /// <summary>
    /// Whether a Sum, Avg, Var, VarP, StDev or StDevP adds floating values (a Double or Single field, a Double expression
    /// or derived column), so its result depends on the feed order (PAR-FOLD).
    /// </summary>
    public bool FloatingInput { get; } = floatingInput;

    /// <summary>
    /// Whether a Sum over <c>DECIMAL(28, 20) * literal</c> accumulates in exact 96-bit Decimal and publishes as Double
    /// (<c>r-fix-expr-sql/fold-decimal-avg-var-forms</c> #331/#421/#511: <c>Sum(x * 1)</c> on <c>FD20 g=2</c> is exact <c>VT_R8 0.6</c>).
    /// </summary>
    public bool DecimalSumToDouble { get; } = decimalSumToDouble;

    public AggregateKind Kind { get; } = kind;

    public SyntaxNode Node { get; } = node;

    public BoundExpression? Argument { get; } = argument;

    /// <summary>The result's VARIANT type (Count VT_I4; Sum and Avg VT_R8 or VT_CY; Min, Max, First, Last the argument's, Byte as Long).</summary>
    public VarType Result { get; } = result;

    public int FieldType { get; } = fieldType;

    public ColumnDescriptor? SourceColumn { get; } = sourceColumn;
}

/// <summary>
/// An ORDER BY key, bound over the input row or, in a grouped SELECT, over the group's slots.
/// When <paramref name="OutputColumnIndex"/> &gt;= 0, <paramref name="Program"/> is borrowed from
/// <see cref="BoundSelect.ColumnList"/>[<paramref name="OutputColumnIndex"/>] so positional <c>ORDER BY</c>
/// does not duplicate embedded subqueries or double-dispose the program.
/// </summary>
internal sealed record OrderKey(BoundExpression Program, bool Descending, bool MemoPrefix = false, bool CoerceToText = false, bool IsGuid = false, int OutputColumnIndex = -1);

/// <summary>The role of an embedded SQL subquery inside an expression (R-SQL-1 SQL-SUB-03/04).</summary>
internal enum SubqueryKind : byte
{
    Scalar,
    Exists,
    In,
    NotIn,
    Any,
    All,
}

/// <summary>One outer correlated value evaluated in the immediate enclosing query and supplied to a subquery via <see cref="BoundSelect.OuterSlot0"/>.</summary>
internal sealed record OuterBinding(
    BoundExpression Expression,
    VarType Declared,
    StaticType Type,
    bool IsExtendedDateTime,
    bool IsGuid = false,
    bool AllowBareBinary = false,
    bool AllowBareGuid = false);

/// <summary>Placement and polarity of a correlated <c>EXISTS (SELECT TOP …)</c> subquery in its enclosing query.</summary>
internal enum CorrelatedExistsTopPlacement : byte
{
    None,
    TopLevelWherePositive,
    TopLevelWhereNegated,
}

/// <summary>
/// Pre-bound decorrelated <c>SELECT TOP k [PERCENT]</c> semi-join plan for positive top-level
/// <c>WHERE EXISTS (SELECT TOP k [PERCENT] … FROM inner WHERE inner.col = outer.col [AND local_pred] [ORDER BY …])</c>
/// (<c>evidence/r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb</c> <c>6aafb0903c.a1</c> calls 22..90,
/// <c>evidence/r-q-expr-sql/sub-corr-shapes</c> <c>e9e8b6b82d.a1</c> call 51): ACE 16 evaluates
/// <c>TOP k [PERCENT]</c> over the inner query (after local predicates and inner <c>ORDER BY</c>) BEFORE the
/// correlation equality semi-join.
/// </summary>
internal sealed class DecorrelatedExistsTop(
    BoundSelect topPlan,
    int outerBindingIndex,
    OperandContract outerContract,
    OperandContract innerContract,
    bool outerOnLeft) : IDisposable
{
    public BoundSelect TopPlan { get; } = topPlan;

    public int OuterBindingIndex { get; } = outerBindingIndex;

    public OperandContract OuterContract { get; } = outerContract;

    public OperandContract InnerContract { get; } = innerContract;

    public bool OuterOnLeft { get; } = outerOnLeft;

    public void Dispose() => TopPlan.Dispose();
}

/// <summary>A bound embedded SQL subquery owned by its enclosing <see cref="BoundSelect"/>.</summary>
internal sealed class BoundSubquery(
    SubqueryKind kind,
    BoundSelect plan,
    ScalarOperation comparison,
    OperandContract leftContract,
    OperandContract rightContract,
    int site,
    List<OuterBinding> outerBindings,
    DecorrelatedExistsTop? decorrelatedTop = null)
{
    public SubqueryKind Kind { get; } = kind;

    public BoundSelect Plan { get; } = plan;

    public ScalarOperation Comparison { get; } = comparison;

    public OperandContract LeftContract { get; } = leftContract;

    public OperandContract RightContract { get; } = rightContract;

    public int Site { get; } = site;

    public List<OuterBinding> OuterBindings { get; } = outerBindings;

    public DecorrelatedExistsTop? DecorrelatedTop { get; } = decorrelatedTop;

    public void Dispose()
    {
        DecorrelatedTop?.Dispose();
        Plan.Dispose();
        foreach (OuterBinding ob in OuterBindings)
        {
            ob.Expression.Dispose();
        }
        OuterBindings.Clear();
    }
}

internal enum PivotInMatchKind : byte
{
    Null,
    Text,
    Boolean,
    Number,
    NumberOrText,
    Date,
}

internal sealed record BoundPivotInEntry(
    string Heading,
    PivotInMatchKind Kind,
    string? TextValue,
    bool BoolValue,
    double NumValue,
    double DateOaValue,
    decimal? DecimalValue = null);

internal sealed class BoundCrosstab(
    BoundExpression transform,
    ResultColumn transformTemplate,
    BoundExpression pivot,
    int? pivotDaoType,
    IReadOnlyList<BoundPivotInEntry>? pivotIn,
    int rowHeadingCount,
    int rowAggregateCount) : IDisposable
{
    public BoundExpression Transform { get; } = transform;

    public ResultColumn TransformTemplate { get; } = transformTemplate;

    public BoundExpression Pivot { get; } = pivot;

    public int? PivotDaoType { get; } = pivotDaoType;

    public IReadOnlyList<BoundPivotInEntry>? PivotIn { get; } = pivotIn;

    public int RowHeadingCount { get; } = rowHeadingCount;

    public int RowAggregateCount { get; } = rowAggregateCount;

    public void Dispose()
    {
        Transform.Dispose();
        Pivot.Dispose();
    }
}

internal static class CrosstabHeading
{
    public static string Sanitize(string? raw, bool trimTrailing = true)
    {
        if (raw is null)
        {
            return "<>";
        }
        // r-def-expr-sql/crosstab-syntax-errors call 8[0].1[2].0: runtime PIVOT headings trim leading and trailing spaces (" pad " -> "pad").
        string trimmed = trimTrailing ? raw.Trim(' ') : raw.TrimStart(' ');
        if (trimmed.Length == 0)
        {
            return "<>";
        }
        string sanitized = trimmed;
        if (sanitized.IndexOfAny(['.', '!', '[', ']']) >= 0)
        {
            sanitized = sanitized.Replace('.', '_').Replace('!', '_').Replace('[', '_').Replace(']', '_');
        }
        if (sanitized.Length > 64)
        {
            sanitized = sanitized[..64];
        }
        return sanitized;
    }

    public static string FormatRuntimeValue(in NativeVariant value, ExpressionContext context, out bool isNull)
    {
        switch ((VarType)value.Vt)
        {
            case VarType.Empty:
            case VarType.Null:
                isNull = true;
                return "<>";
            case VarType.Bstr:
                isNull = false;
                return Sanitize(Bstrs.Chars(value.Pointer).ToString());
            case VarType.Bool:
                isNull = false;
                return (short)value.Int64 != 0 ? "-1" : "0";
            case VarType.Date:
                isNull = false;
                try
                {
                    return DateTime.FromOADate(value.Double).ToString("yyyy/MM/dd", CultureInfo.InvariantCulture);
                }
                catch (ArgumentException)
                {
                    break;
                }
        }
        isNull = false;
        ScalarOutcome r = ScalarKernel.Apply(ScalarDescriptor.Unary(ScalarOperation.CStr, 0, OperandContract.Expression), value, context);
        if (!r.Succeeded)
        {
            return Sanitize(value.Vt.ToString(CultureInfo.InvariantCulture));
        }
        NativeVariant tmp = r.Value;
        try
        {
            return Sanitize(tmp.Vt == (ushort)VarType.Bstr ? Bstrs.Chars(tmp.Pointer).ToString() : "");
        }
        finally
        {
            SelectValues.Clear(ref tmp);
        }
    }

    public static BoundPivotInEntry ParseInEntry(PivotInItem item, int? pivotDaoType)
    {
        string raw = item.RawText;
        if (item.Kind == PivotInItemKind.TextLiteral)
        {
            string inner = item.UnescapedText ?? "";
            if (inner.Length == 0)
            {
                // r-sql-13b/pivot-in-list-forms call 95 (qs10): PIVOT p IN ('') produces heading "<>" and matches Null rows like IN (Null).
                return new BoundPivotInEntry("<>", PivotInMatchKind.Null, null, false, 0, 0);
            }
            // evidence/r-sql-2-3/pivot-headings (68d1c68c44.a1 calls 53..58):
            // PIVOT PN IN (1, '2', 3.0) over a Long (4) pivot column coerces a canonical unsigned integer text literal ('2')
            // to Long (2) while publishing its sanitized text heading ("2"). Non-Long pivot types and signed/zero-padded/non-integer
            // text literals stay Text.
            if (pivotDaoType == 4
                && (inner.Length == 1 || inner[0] != '0')
                && int.TryParse(inner, NumberStyles.None, CultureInfo.InvariantCulture, out int parsedLong))
            {
                return new BoundPivotInEntry(Sanitize(inner, trimTrailing: false), PivotInMatchKind.Number, inner, parsedLong != 0, parsedLong, 0, parsedLong);
            }
            return new BoundPivotInEntry(Sanitize(inner, trimTrailing: false), PivotInMatchKind.Text, inner, false, 0, 0);
        }
        if (item.Kind == PivotInItemKind.DateLiteral && item.DateValue is double parsedOaDate)
        {
            return new BoundPivotInEntry(DateTime.FromOADate(parsedOaDate).ToString("yyyy/MM/dd", CultureInfo.InvariantCulture), PivotInMatchKind.Date, raw, false, 0, parsedOaDate);
        }
        if (item.IsQuoted)
        {
            string inner = raw[1..^1];
            if (inner.Length == 0)
            {
                // r-sql-13b/pivot-in-list-forms call 95 (qs10): PIVOT p IN ('') produces heading "<>" and matches Null rows like IN (Null).
                return new BoundPivotInEntry("<>", PivotInMatchKind.Null, null, false, 0, 0);
            }
            return new BoundPivotInEntry(Sanitize(inner, trimTrailing: false), PivotInMatchKind.Text, inner, false, 0, 0);
        }
        if (raw.Equals("Null", StringComparison.OrdinalIgnoreCase))
        {
            return new BoundPivotInEntry("<>", PivotInMatchKind.Null, null, false, 0, 0);
        }
        if (raw.Equals("True", StringComparison.OrdinalIgnoreCase) || raw.Equals("False", StringComparison.OrdinalIgnoreCase))
        {
            bool b = raw.Equals("True", StringComparison.OrdinalIgnoreCase);
            return new BoundPivotInEntry(raw, PivotInMatchKind.Boolean, raw, b, b ? -1 : 0, 0);
        }
        if (raw.Length >= 2 && raw[0] == '#' && raw[^1] == '#')
        {
            ReadOnlySpan<char> dateText = raw.AsSpan(1, raw.Length - 2).Trim();
            if (ScalarLiterals.TryDate(dateText, out NativeVariant dateVar))
            {
                return new BoundPivotInEntry(DateTime.FromOADate(dateVar.Double).ToString("yyyy/MM/dd", CultureInfo.InvariantCulture), PivotInMatchKind.Date, raw, false, 0, dateVar.Double);
            }
        }
        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double num))
        {
            string heading = Sanitize(raw);
            decimal? decVal = decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal parsedDec)
                && (parsedDec != 0m || num == 0.0)
                ? parsedDec
                : null;
            if (pivotDaoType == 1)
            {
                return new BoundPivotInEntry(heading, PivotInMatchKind.Boolean, raw, num != 0, num, 0, decVal);
            }
            if (pivotDaoType is 2 or 3 or 4)
            {
                double coerced = Math.Round(num, MidpointRounding.ToEven);
                decimal? coercedDec = decVal is decimal dv ? Math.Round(dv, MidpointRounding.ToEven) : null;
                return new BoundPivotInEntry(heading, PivotInMatchKind.Number, raw, coerced != 0, coerced, 0, coercedDec);
            }
            if (pivotDaoType is 5 or 6 or 7 or 19 or 20)
            {
                return new BoundPivotInEntry(heading, PivotInMatchKind.Number, raw, num != 0, num, 0, decVal);
            }
            return new BoundPivotInEntry(heading, PivotInMatchKind.NumberOrText, raw, num != 0, num, 0, decVal);
        }
        return new BoundPivotInEntry(Sanitize(raw), PivotInMatchKind.Text, raw, false, 0, 0);
    }
}

/// <summary>One expanded complex value column (<c>Tags.Value</c> or <c>T.Tags.Value</c>) bound to a ComplexSlot0 slot.</summary>
public sealed record ComplexValueExpansion(
    int SourceIndex,
    ColumnDescriptor ComplexColumn,
    ComplexColumnInfo Info,
    TableDefinition FlatTable,
    ColumnDescriptor FkColumn,
    ColumnDescriptor ValueColumn,
    BoundExpression ValueReader,
    int SlotIndex);

/// <summary>
/// A bound SELECT (II-11 §1 BoundStatement): its sources, result columns with their metadata, predicate, grouping,
/// ordering and TOP, made once per statement text and reused by every execution (The Plan §3.2). It owns the parsed
/// statement, whose literal texts its programs borrow.
/// </summary>
public sealed class BoundSelect : IDisposable
{
    /// <summary>The first slot number of outer correlated values supplied to a subquery (above group/union slots, below derived/parameter slots).</summary>
    internal const int OuterSlot0 = 1 << 18;

    /// <summary>The first slot number of a derived table's columns (above outer slots, below complex/parameter slots).</summary>
    internal const int DerivedSlot0 = 1 << 19;

    /// <summary>Stride between per-source blocks inside the derived-slot range.</summary>
    internal const int DerivedSlotStride = 512;

    /// <summary>Decode a derived slot index into its source index in <see cref="Sources"/> and column index in the subquery.</summary>
    internal static (int SourceIndex, int ColumnIndex) DecodeDerivedSlot(int slot)
    {
        int rel = slot - DerivedSlot0;
        return (rel / DerivedSlotStride, rel % DerivedSlotStride);
    }

    /// <summary>Encode a derived column slot for source <paramref name="sourceIndex"/> and column <paramref name="columnIndex"/>.</summary>
    internal static int EncodeDerivedSlot(int sourceIndex, int columnIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sourceIndex);
        ArgumentOutOfRangeException.ThrowIfNegative(columnIndex);
        if (columnIndex >= DerivedSlotStride)
        {
            throw new ArgumentOutOfRangeException(nameof(columnIndex), columnIndex, $"Derived source column index must be less than {DerivedSlotStride}.");
        }
        return DerivedSlot0 + (sourceIndex * DerivedSlotStride) + columnIndex;
    }

    /// <summary>The first slot number of a multi-valued complex property expansion (<c>Tags.Value</c>).</summary>
    internal const int ComplexSlot0 = DerivedSlot0 + (1 << 18);

    /// <summary>The first slot number of the parameter values (below it, the slots of a group, union, outer, derived, or complex row).</summary>
    internal const int ParameterSlot0 = 1 << 20;

    private readonly SelectSyntax _syntax;
    private readonly bool _ownsSyntax;

    private BoundSelect(SelectSyntax syntax, ExpressionContext context, List<QueryParameter> parameters, bool ownsSyntax, ExpressionHostContext? hostContext = null)
    {
        _syntax = syntax;
        Context = context;
        ParameterList = parameters;
        _ownsSyntax = ownsSyntax;
        HostContext = hostContext;
    }

    public string Source => _syntax.Source;

    internal SelectSyntax Syntax => _syntax;

    public ExpressionContext Context { get; }

    /// <summary>Optional host extension context attached when binding this query (null for standalone behavior).</summary>
    public ExpressionHostContext? HostContext { get; }

    /// <summary>Catalog schema generation observed when this query was bound (used by <c>PreparedPlanCache</c> to reject stale pre-DDL plans).</summary>
    public long BoundSchemaGeneration { get; private set; }

    /// <summary>Query-level portability summary aggregated across all bound clauses, subqueries, and derived views (II-10 §22, RQ-EXPR-03).</summary>
    public PortabilityRequirements Portability { get; private set; } = PortabilityRequirements.Portable;

    public IReadOnlyList<SourceSlot> Sources => SourceList;

    public IReadOnlyList<ResultColumn> Columns => ColumnList;

    /// <summary>
    /// The statement's parameters (qualified.md R-SQL-3 SQL-META parameters): the declared ones in declaration order, two
    /// declarations of one name and type counted once, then the implicit ones in order of first use.
    /// </summary>
    public IReadOnlyList<QueryParameter> Parameters => ParameterList;

    /// <summary>
    /// 3060 "Wrong data type for parameter 'a'." when one name is declared with two types: ACE answers it at
    /// <c>Parameters.Count</c> (r-sql-1/b-parameters); null otherwise.
    /// </summary>
    public SqlFailure? ParametersFailure { get; private set; }

    /// <summary>True when this plan contains a non-question foreign parameter marker (<c>@id</c> or <c>:id</c>; r-def-expr-sql/sql-foreign-identifier-quoting).</summary>
    internal bool HasForeignParameterMarker { get; set; }

    /// <summary>True when this plan contains one or more positional <c>?</c> parameter markers (evidence/r-q102-ready-gate/querydef-mvf-join-delimited-and-params-accdb).</summary>
    internal bool HasQuestionParameterMarker { get; set; }

    /// <summary>
    /// Whether any positional <c>?</c> marker bound outside <c>WHERE</c> (e.g. in <c>SELECT</c> projection).
    /// Supplying values to non-<c>WHERE</c> <c>?</c> markers stays refused as <c>NotModelled.ParameterMarker</c>
    /// (only <c>WHERE</c> <c>?</c> execution is recorded in
    /// <c>evidence/r-q102-ready-gate/querydef-mvf-join-delimited-and-params-accdb</c>).
    /// </summary>
    internal bool HasNonWhereQuestionParameterMarker { get; set; }

    internal List<QueryParameter> ParameterList { get; }

    internal List<SourceSlot> SourceList { get; } = [];

    internal List<ResultColumn> ColumnList { get; } = [];

    /// <summary>The FROM tree when the statement has more than one source; null for one table (the streamed scan).</summary>
    internal SourceNode? Tree { get; private set; }

    /// <summary>The two-table join classification when the statement is a two-table join covered by PAR-ORDER; null otherwise.</summary>
    internal TwoTableJoin? TwoTable { get; private set; }

    /// <summary>Single-table WHERE classification for unordered dynaset row order; null for multi-source or derived-table SELECTs.</summary>
    internal SingleTableWhereOrder? SingleWhereOrder { get; private set; }

    /// <summary>The arms of a union (II-11 §15), in order; null for a plain SELECT.</summary>
    internal List<BoundSelect>? Arms { get; private set; }

    /// <summary>For each arm after the first, whether the operator before it is UNION ALL.</summary>
    internal List<bool> ArmAll { get; } = [];

    public bool IsUnion => Arms is not null;

    internal BoundCrosstab? Crosstab { get; private set; }

    public bool IsCrosstab => Crosstab is not null;

    internal void SetCrosstab(BoundCrosstab crosstab) => Crosstab = crosstab;

    /// <summary>
    /// True when this plan evaluates an aggregate expression inside a SQL domain function
    /// (e.g. <c>DLookup('Count(*)', domain, criteria)</c>), so WHERE criteria use domain truthiness
    /// (<see cref="DomainEvaluator.TryIsTruthy"/>) rather than restricted SQL WHERE predicate truthiness.
    /// </summary>
    internal bool IsDomainAggregate { get; private set; }

    /// <summary>
    /// True when this plan evaluates a domain function's expression over a saved query source
    /// (<see cref="BindDomainQuerySource"/>), so unbound mixed expressions return raw runtime variants to
    /// <see cref="DomainEvaluator"/> without static DAO <c>Field.Type</c> projection.
    /// </summary>
    internal bool SuppressUnboundExpressionProjection { get; private set; }

    /// <summary>
    /// True when this SELECT includes an <c>INNER JOIN</c> whose <c>ON</c> clause joins on an MVF <c>.Value</c>
    /// column, causing ACE 16's internal <c>QESubquery</c> rewrite (<c>Attr = 0x0E</c>) to return table-qualified
    /// output field names (<c>Book.Title</c>, <c>Borrow.BRW_ID</c>;
    /// evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb <c>be9be34e8c.a1</c> calls 131, 135, 143).
    /// </summary>
    internal bool HasMvfInnerJoin { get; set; }

    internal BoundExpression? Where { get; private set; }

    /// <summary>Whether the SELECT groups (GROUP BY or an aggregate): its rows are groups and its columns read slots.</summary>
    internal bool Grouped { get; private set; }

    internal List<BoundExpression> Keys { get; } = [];

    /// <summary>For each GROUP BY key, whether it is a Memo column (compared on the first 255 UTF-16 units, R-SORT-3 Length510).</summary>
    internal List<bool> KeyMemoPrefix { get; } = [];

    /// <summary>For each GROUP BY key, whether mixed-type conditional runtime values coerce to text for grouping/projection (r-q108).</summary>
    internal List<bool> KeyCoerceToText { get; } = [];
    /// <summary>
    /// Recorded derived-table <c>SELECT DISTINCT M FROM (SELECT M FROM T [WHERE ...]) AS sub [ORDER BY M]</c> shape
    /// (<c>r-q76</c> call 172; <c>r-q94</c> calls 20, 24, 28, 36 ACCDB &amp; 109, 113, 117, 125 Jet 4 MDB).
    /// </summary>
    internal bool IsRecordedDerivedMemoDistinct { get; private set; }
    internal void SetRecordedDerivedMemoDistinct() => IsRecordedDerivedMemoDistinct = true;

    /// <summary>For each GROUP BY key, whether the select list, HAVING, or ORDER BY reads that key.</summary>
    internal List<bool> KeyReferenced { get; } = [];

    internal List<AggregateSpec> Aggregates { get; } = [];

    internal BoundExpression? Having { get; private set; }

    internal List<OrderKey> Order { get; } = [];

    internal List<ComplexValueExpansion> ComplexExpansionList { get; } = [];

    internal IReadOnlyList<ComplexValueExpansion> ComplexExpansions => ComplexExpansionList;

    /// <summary>Embedded subqueries (<c>(SELECT …)</c>, <c>EXISTS</c>, <c>IN (SELECT …)</c>, <c>ANY</c>/<c>ALL</c>) owned by this SELECT.</summary>
    internal List<BoundSubquery> Subqueries { get; } = [];

    /// <summary>
    /// First SELECT alias that shadows a source column referenced elsewhere in the statement: deferred past expression
    /// binding and open-time constant folding so bind errors (e.g. 3085 <c>Nz</c> in <c>r-expr-1b/info-stored-null-handling</c> #11)
    /// and open-time constant errors (e.g. 5 <c>Sqr(-1)</c> in <c>r-q-wire/obs-engine-versus-expression-errors</c> #24)
    /// report first before refusing <c>NotModelled.AliasShadowsColumn</c>.
    /// </summary>
    internal string? ShadowedAlias { get; private set; }

    /// <summary>
    /// True when an aggregate (<c>Sum</c>) bound an undeclared implicit parameter (e.g. a dropped column in a saved
    /// QueryDef: <c>r-cat-1/drop-column</c> #35): open fails <c>3061</c> when missing parameters &gt; 0, while bound
    /// execution with supplied parameters remains refused (<c>NotModelled.AggregateArgumentType</c>).
    /// </summary>
    internal bool HasImplicitAggregateParameter { get; private set; }

    /// <summary>
    /// Deferred <c>NotModelled.UnionType</c> when a UNION arm column is an untyped implicit parameter: allows
    /// <see cref="SelectCursor.Open"/> to report <c>3061</c> when parameters are unbound before refusing execution if bound.
    /// </summary>
    internal SqlFailure? UnionTypeFailure { get; private set; }

    public SelectPredicate Predicate => _syntax.Predicate;

    public TopClause? Top => _syntax.Top;

    /// <summary>Whether the SELECT includes a <c>FROM</c> clause (single-source metadata for ADO shape classification, hq95).</summary>
    public bool HasFrom => _syntax.From.Count > 0;

    /// <summary>Whether any <c>FROM</c> source in the parsed AST is a derived-table subquery (hq95).</summary>
    public bool HasSubqueryFromSource => HasSubquerySource(_syntax.From);

    /// <summary>Whether the <c>FROM</c> clause has multiple comma sources or a <c>JOIN</c> tree (hq95).</summary>
    public bool HasMultiOrJoinFromSource => _syntax.From.Count > 1 || (_syntax.From.Count == 1 && _syntax.From[0] is JoinSource);

    /// <summary>Whether the SELECT includes a <c>GROUP BY</c> clause (hq95).</summary>
    public bool HasGroupBy => _syntax.GroupBy.Count > 0;

    /// <summary>Whether the SELECT includes a <c>HAVING</c> clause (hq95).</summary>
    public bool HasHaving => _syntax.Having is not null;

    /// <summary>Whether the SELECT includes an <c>ORDER BY</c> clause (hq95).</summary>
    public bool HasOrderBy => _syntax.OrderBy.Count > 0;

    /// <summary>Whether the SELECT groups (explicit <c>GROUP BY</c> or any aggregate function in SELECT/HAVING/ORDER BY; hq95).</summary>
    public bool IsGrouped => Grouped;

    private static bool HasSubquerySource(IReadOnlyList<SourceSyntax> sources)
    {
        for (int i = 0; i < sources.Count; i++)
        {
            if (IsOrContainsSubquery(sources[i]))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsOrContainsSubquery(SourceSyntax source) => source switch
    {
        SubquerySource => true,
        JoinSource join => IsOrContainsSubquery(join.Left) || IsOrContainsSubquery(join.Right),
        _ => false,
    };

    /// <summary>
    /// Child <see cref="BoundSelect"/> plans owned by this statement (UNION arms, FROM derived tables, and embedded
    /// subqueries), used when checking table-level rules across nested query scopes.
    /// </summary>
    public IEnumerable<BoundSelect> ChildSelects()
    {
        if (Arms is not null)
        {
            foreach (BoundSelect arm in Arms)
            {
                yield return arm;
            }
        }
        foreach (SourceSlot slot in SourceList)
        {
            if (slot.Subquery is not null)
            {
                yield return slot.Subquery;
            }
        }
        foreach (BoundSubquery sub in Subqueries)
        {
            yield return sub.Plan;
        }
    }

    /// <summary>
    /// Whether <paramref name="column"/> from source slot <paramref name="sourceIndex"/> is referenced anywhere in this
    /// query's SELECT list, WHERE, GROUP BY, HAVING, aggregates, ORDER BY, JOIN ON, crosstab expressions, or outer
    /// subquery bindings (<c>r-q61-ready-gate/calc-excl-and-eval-errors-accdb</c> call 157 vs 147/152).
    /// </summary>
    public bool ReferencesSourceColumn(int sourceIndex, ColumnDescriptor column)
    {
        static bool ExprUses(BoundExpression? expr, int slotIndex, ColumnDescriptor col)
        {
            if (expr is null)
            {
                return false;
            }
            foreach (ColumnBinding binding in expr.Fields)
            {
                if (binding.Source == slotIndex && binding.Column.Ordinal == col.Ordinal)
                {
                    return true;
                }
            }
            return false;
        }
        static bool TreeUses(SourceNode? node, int slotIndex, ColumnDescriptor col) => node switch
        {
            JoinNode j => TreeUses(j.Left, slotIndex, col) || TreeUses(j.Right, slotIndex, col) || ExprUses(j.On, slotIndex, col),
            CrossNode c => c.Items.Exists(item => TreeUses(item, slotIndex, col)),
            _ => false,
        };
        foreach (ResultColumn rc in ColumnList)
        {
            if ((rc.SourceColumn is { } sc && sc.SourceIndex == sourceIndex && sc.Column.Ordinal == column.Ordinal)
                || ExprUses(rc.Program, sourceIndex, column)
                || (rc.ConditionalPlan is { } cp
                    && (ExprUses(cp.Condition, sourceIndex, column)
                        || ExprUses(cp.IsNullTarget, sourceIndex, column)
                        || ExprUses(cp.TrueBranch, sourceIndex, column)
                        || ExprUses(cp.FalseBranch, sourceIndex, column))))
            {
                return true;
            }
        }
        if (ExprUses(Where, sourceIndex, column) || ExprUses(Having, sourceIndex, column))
        {
            return true;
        }
        foreach (BoundExpression key in Keys)
        {
            if (ExprUses(key, sourceIndex, column))
            {
                return true;
            }
        }
        foreach (AggregateSpec agg in Aggregates)
        {
            if (ExprUses(agg.Argument, sourceIndex, column))
            {
                return true;
            }
        }
        foreach (OrderKey ok in Order)
        {
            if (ExprUses(ok.Program, sourceIndex, column))
            {
                return true;
            }
        }
        if (TreeUses(Tree, sourceIndex, column))
        {
            return true;
        }
        if (Crosstab is { } xt && (ExprUses(xt.Transform, sourceIndex, column) || ExprUses(xt.Pivot, sourceIndex, column)))
        {
            return true;
        }
        foreach (BoundSubquery sub in Subqueries)
        {
            foreach (OuterBinding ob in sub.OuterBindings)
            {
                if (ExprUses(ob.Expression, sourceIndex, column))
                {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>
    /// Whether a <paramref name="kind"/> cursor over this SELECT is updatable by query shape alone (assuming a writable
    /// database and no read-only open option such as <c>dbReadOnly</c> or <c>dbForwardOnly</c>), per qualified.md
    /// R-CURSOR-1 CUR-PROV and R-SQL-3 SQL-DR-01..05; returns <c>null</c> with a <c>NotModelled.*</c> name in
    /// <paramref name="open"/> when no retained record decides this query shape.
    /// </summary>
    public bool? TryUpdatable(ResultKind kind, out string? open)
    {
        open = null;
        if (kind is ResultKind.Snapshot or ResultKind.ForwardOnly)
        {
            // r-fix-cursor-dao/pos-query-sources-rw, updatable-members-rw; r-cursor-1b/open-argument-shapes, option-join-updatability:
            // snapshots and forward-only cursors are never updatable.
            return false;
        }
        if (kind != ResultKind.Dynaset)
        {
            open = "NotModelled.QueryUpdatable.ResultKind";
            return null;
        }
        if (IsUnion || IsCrosstab)
        {
            // r-fix-cursor-dao/pos-query-sources-rw, prov-sources-errors-per-call; r-def-cursor-dao/prov-union-crosstab; r-cat-1b/qd-updatable-by-shape.
            return false;
        }
        if (Grouped)
        {
            if (Keys.Count > 0)
            {
                // r-fix-cursor-dao/pos-query-sources-rw, prov-sources-errors-per-call; r-def-cursor-dao/prov-aggregate-groupby; r-cat-1b/qd-updatable-by-shape.
                return false;
            }
            open = "NotModelled.QueryUpdatable.UngroupedAggregate";
            return null;
        }
        if (Predicate == SelectPredicate.Distinct)
        {
            // r-fix-cursor-dao/pos-query-sources-rw, prov-sources-errors-per-call; r-def-cursor-dao/prov-distinct-distinctrow-plain; r-cat-1b/qd-updatable-by-shape; r-sql-2-3/dr-updatable.
            return false;
        }
        if (SourceList.Count == 1)
        {
            if (SourceList[0].Subquery is not null)
            {
                open = "NotModelled.QueryUpdatable.DerivedTable";
                return null;
            }
            if (ComplexExpansionList.Count > 0)
            {
                open = "NotModelled.QueryUpdatable.ComplexValueExpansion";
                return null;
            }
            if (!ColumnList.Any(c => c.Origin == ColumnOrigin.BaseColumn))
            {
                open = "NotModelled.QueryUpdatable.NoBaseColumn";
                return null;
            }
            // r-fix-cursor-dao/pos-query-sources-rw (TOP), field-metadata-rw (mixed base + aliases + expressions),
            // prov-sources-errors-per-call (plain, DISTINCTROW); r-def-cursor-dao/prov-distinct-distinctrow-plain,
            // prov-missing-projected-key; r-q-cursor-dao/prov-heap-second-row-edit; r-cat-1b/qd-updatable-by-shape.
            return true;
        }
        if (SourceList.Count == 2 && TwoTable is { } two && !two.IsCommaJoin && SourceList[0].Subquery is null && SourceList[1].Subquery is null && Top is null)
        {
            if (two.Form == TwoTableJoinForm.InnerEquality && two.LeftKey is not null && two.RightKey is not null)
            {
                bool leftUnique = HasSingleColumnUniqueIndex(SourceList[0].Table, two.LeftKey);
                bool rightUnique = HasSingleColumnUniqueIndex(SourceList[1].Table, two.RightKey);
                if (Predicate == SelectPredicate.All)
                {
                    if (leftUnique || rightUnique)
                    {
                        // r-cursor-1b/option-join-updatability (P2 INNER JOIN C2 ON P2.ID = C2.PID);
                        // r-cat-1b/qd-updatable-by-shape (T INNER JOIN U ON T.ID = U.TID).
                        return true;
                    }
                    // r-sql-2-3/dr-updatable (SELECT A.Label, A.Hidden FROM A INNER JOIN B ON A.Label = B.Label -> Updatable 0).
                    return false;
                }
                if (Predicate == SelectPredicate.DistinctRow)
                {
                    int? singleSource = null;
                    bool multipleSources = false;
                    foreach (ResultColumn col in ColumnList)
                    {
                        if (col.SourceColumn is { } sc)
                        {
                            if (singleSource is null)
                            {
                                singleSource = sc.SourceIndex;
                            }
                            else if (singleSource.Value != sc.SourceIndex)
                            {
                                multipleSources = true;
                                break;
                            }
                        }
                    }
                    if (singleSource is not null && !multipleSources)
                    {
                        // r-sql-2-3/dr-updatable (SELECT DISTINCTROW A.Label, A.Hidden FROM A INNER JOIN B ON A.Label = B.Label -> Updatable -1).
                        return true;
                    }
                    open = "NotModelled.QueryUpdatable.DistinctRowJoin";
                    return null;
                }
            }
            if (two.Form == TwoTableJoinForm.LeftEquality && two.LeftKey is not null && Predicate == SelectPredicate.All)
            {
                if (HasSingleColumnUniqueIndex(SourceList[0].Table, two.LeftKey))
                {
                    // r-fix-cursor-dao/pos-query-sources-rw, prov-outer-join-cancel-after-failed-update;
                    // r-def-cursor-dao/prov-outer-join-absent-side (PA LEFT JOIN CH ON PA.ID = CH.PID).
                    return true;
                }
                open = "NotModelled.QueryUpdatable.JoinWithoutKey";
                return null;
            }
            open = "NotModelled.QueryUpdatable.JoinShape";
            return null;
        }
        open = "NotModelled.QueryUpdatable.Shape";
        return null;
    }

    /// <summary>True when this crosstab query specifies a fixed <c>PIVOT ... IN (...)</c> heading list.</summary>
    public bool HasFixedCrosstabPivotIn => Crosstab?.PivotIn is not null;

    /// <summary>
    /// True when this SELECT is an ungrouped, unfiltered, single-base-table query whose sole projected column is
    /// <c>Count(*)</c> or <c>Count(col)</c> (<c>evidence/r-q120-dao-field-info-and-querydef-fields/field-properties-{accdb,mdb}</c>:
    /// ACE reports <c>Precision = 1033</c>, <c>Scale = 0</c> rather than <c>3021</c>).
    /// </summary>
    public bool IsSoleUnfilteredSingleTableCount =>
        !IsUnion
        && !IsCrosstab
        && Keys.Count == 0
        && Where is null
        && Having is null
        && Top is null
        && Predicate == SelectPredicate.All
        && SourceList.Count == 1
        && SourceList[0].Subquery is null
        && ColumnList.Count == 1
        && ColumnList[0].Origin == ColumnOrigin.Aggregate
        && Aggregates.Count == 1
        && (Aggregates[0].Kind == AggregateKind.CountRows
            || (Aggregates[0].Kind == AggregateKind.Count && Aggregates[0].SourceColumn is not null));

    /// <summary>
    /// Static output columns of a fixed-<c>IN</c> <c>TRANSFORM</c> crosstab (row headings + row aggregates + fixed
    /// <c>PIVOT ... IN (...)</c> headings in list order), readable without executing the query
    /// (<c>evidence/r-q120-dao-field-info-and-querydef-fields/qdf-transform-projections-{accdb,mdb}</c>).
    /// </summary>
    public IReadOnlyList<ResultColumn> FixedCrosstabColumns()
    {
        if (Crosstab is not { PivotIn: { } pivotIn } xtab)
        {
            return [];
        }
        var cols = new List<ResultColumn>(ColumnList.Count + pivotIn.Count);
        cols.AddRange(ColumnList);
        foreach (BoundPivotInEntry entry in pivotIn)
        {
            ResultColumn pivotCol = xtab.TransformTemplate.WithName(entry.Heading);
            pivotCol.IsCrosstabPivot = true;
            cols.Add(pivotCol);
        }
        return cols;
    }

    /// <summary>
    /// Whether column <paramref name="columnIndex"/> has DAO <c>Field.DataUpdatable</c> true for <paramref name="kind"/>
    /// (assuming a writable database and no <c>dbReadOnly</c> option), per qualified.md R-CURSOR-1 CUR-PROV
    /// (r-fix-cursor-dao/field-metadata-rw, r-def-cursor-dao/prov-*, r-cursor-1b/option-join-updatability,
    /// r-q120-dao-field-info-and-querydef-fields/*).
    /// Note that under <c>dbOpenDynaset</c> with <c>dbForwardOnly</c> (option 256), ACE reports <c>Recordset.Updatable = 0</c>
    /// while base fields still report <c>DataUpdatable = -1</c> (r-cursor-1b/option-join-updatability), so the COM layer
    /// passes <see cref="ResultKind.Dynaset"/> here for <c>dbOpenDynaset | dbForwardOnly</c>.
    /// </summary>
    public bool? TryColumnDataUpdatable(int columnIndex, ResultKind kind, out string? open)
    {
        open = null;
        if (kind is ResultKind.Snapshot or ResultKind.ForwardOnly)
        {
            // evidence/r-q120-dao-field-info-and-querydef-fields/field-info-base-{accdb,mdb},
            // field-info-expr-agg-join-{accdb,mdb}, field-info-calculated-accdb:
            // Snapshot (4) and ForwardOnly (8) cursors always report Field.DataUpdatable = False.
            return false;
        }
        if (IsCrosstab)
        {
            // r-def-cursor-dao/prov-union-crosstab calls 33[0..2].4: crosstab row-heading and pivot columns all have DataUpdatable = 0.
            return false;
        }
        ResultColumn col = ColumnList[columnIndex];
        if (col.Origin is ColumnOrigin.Expression or ColumnOrigin.Aggregate or ColumnOrigin.GroupKey or ColumnOrigin.Union)
        {
            // r-fix-cursor-dao/field-metadata-rw, r-def-cursor-dao/query-field-metadata-aggregates,
            // prov-aggregate-groupby, prov-union-crosstab.
            return false;
        }
        if (col.Origin == ColumnOrigin.DerivedColumn
            && col.DerivedSourceIndex >= 0
            && col.DerivedColumnIndex >= 0
            && SourceList[col.DerivedSourceIndex].Subquery is { } innerSub)
        {
            // evidence/r-q120-dao-field-info-and-querydef-fields/field-info-base-{accdb,mdb},
            // qdf-transform-projections-{accdb,mdb}:
            // single-source derived-table columns inherit updatability from the inner query when the outer query
            // is a plain non-grouped, non-DISTINCT, non-UNION single-source SELECT.
            if (Grouped || Predicate == SelectPredicate.Distinct || IsUnion)
            {
                return false;
            }
            if (SourceList.Count == 1 && kind == ResultKind.Dynaset && Top is null && Predicate == SelectPredicate.All)
            {
                return innerSub.TryColumnDataUpdatable(col.DerivedColumnIndex, ResultKind.Dynaset, out open);
            }
            open = "NotModelled.FieldDataUpdatable.ColumnOrigin";
            return null;
        }
        if (col.Origin != ColumnOrigin.BaseColumn)
        {
            open = "NotModelled.FieldDataUpdatable.ColumnOrigin";
            return null;
        }
        if (kind == ResultKind.Dynaset)
        {
            if (TryUpdatable(ResultKind.Dynaset, out open) is bool updatable)
            {
                return updatable;
            }
            // evidence/r-q120-dao-field-info-and-querydef-fields/field-info-base-{accdb,mdb}:
            // two-table inner-equality comma join (FROM Typed, Parent WHERE Typed.K = Parent.ID) and single-equality
            // non-bare-column LEFT JOIN (FROM Grand LEFT JOIN Parent ON Grand.GID = Parent.ID + 10) report DataUpdatable = False.
            if (SourceList.Count == 2
                && SourceList[0].Subquery is null
                && SourceList[1].Subquery is null
                && Predicate == SelectPredicate.All
                && Top is null
                && ((TwoTable is { IsCommaJoin: true, Form: TwoTableJoinForm.InnerEquality, HasExtraWhere: false })
                    || (TwoTable is null
                        && Tree is JoinNode { Kind: JoinKind.Left, Left: TableNode { Slots: [0] }, Right: TableNode { Slots: [1] } } leftJoin
                        && IsSingleNonBareEquality(leftJoin.OnSyntax.Syntax.Root))))
            {
                open = null;
                return false;
            }
            return null;
        }
        open = "NotModelled.FieldDataUpdatable.ReadOnlyCursor";
        return null;
    }

    private static bool IsSingleNonBareEquality(SyntaxNode? root) =>
        root is { Kind: SyntaxKind.Binary, Operation: ScalarOperation.Equal, Left: { } left, Right: { } right }
        && !(left.Kind == SyntaxKind.Name && right.Kind == SyntaxKind.Name);

    private static bool HasSingleColumnUniqueIndex(TableDefinition table, ColumnDescriptor column)
    {
        // FormatDescriptor: physical index Flags bit 0x01 = Unique, bit 0x02 = IgnoreNulls (Jet4 and ACE).
        const byte UniqueFlag = 0x01;
        const byte IgnoreNullsFlag = 0x02;
        foreach (PhysicalIndex pi in table.PhysicalIndexes)
        {
            if (pi.Columns.Count == 1
                && pi.Columns[0].PhysicalNumber == column.PhysicalNumber
                && (pi.Flags & UniqueFlag) != 0
                && (pi.Flags & IgnoreNullsFlag) == 0)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Whether <c>LIKE</c> inside this bound statement uses ANSI-92 wildcards (<c>%</c>, <c>_</c>).</summary>
    public bool Ansi92Like => Context.Ansi92Like;

    /// <summary>Whether the statement carried trailing <c>WITH OWNERACCESS OPTION</c>.</summary>
    internal bool WithOwnerAccess => _syntax.WithOwnerAccess;

    /// <summary>
    /// Whether this 2-table self-comma-join has a recorded Memo cross-alias WHERE predicate
    /// (<c>a.m = b.m</c> or <c>a.m &lt; b.m</c> optionally conjoined with <c>a.col &lt; b.col</c>,
    /// <c>r-sql-13b/memo-compare-scope</c> #15/#25).
    /// </summary>
    internal bool IsMemoSelfJoinWhere { get; private set; }

    internal void SetMemoSelfJoinWhere() => IsMemoSelfJoinWhere = true;

    internal bool IsTwoWaySelfCrossWhere { get; private set; }

    internal void SetTwoWaySelfCrossWhere() => IsTwoWaySelfCrossWhere = true;

    internal bool IsTwoWaySelfCrossSlot0PkRangeWhere { get; private set; }

    internal void SetTwoWaySelfCrossSlot0PkRangeWhere() => IsTwoWaySelfCrossSlot0PkRangeWhere = true;

    internal bool IsSelfJoinPkPlusOneWhere { get; private set; }

    internal void SetSelfJoinPkPlusOneWhere() => IsSelfJoinPkPlusOneWhere = true;

    internal bool IsThreeWaySelfCrossWhere { get; private set; }

    internal void SetThreeWaySelfCrossWhere() => IsThreeWaySelfCrossWhere = true;

    /// <summary>Parse and bind a statement.</summary>
    public static BoundSelect? Prepare(string sql, ISqlDatabase database, out SqlFailure? failure, bool ansi92Like = false, ExpressionHostContext? hostContext = null) =>
        Prepare(sql, database, out failure, ansi92Like, hostContext, bindContext: null);

    internal static BoundSelect? Prepare(string sql, ISqlDatabase database, out SqlFailure? failure, bool ansi92Like, ExpressionHostContext? hostContext, SqlBindContext? bindContext)
    {
        SelectSyntax? syntax = SqlParser.Parse(sql, out failure);
        return syntax is null ? null : Bind(syntax, database, ownsSyntax: true, parameters: [], out failure, ansi92Like: ansi92Like, hostContext: hostContext, bindContext: bindContext, allowCorrelatedExistsTop: bindContext is null || bindContext.RecursionDepth == 0);
    }

    /// <summary>
    /// Bind a parsed statement; it takes the syntax over (disposed with the binding, or at once on failure). The
    /// declarations bind first (II-11 §2), then the arms, each in its own scope, then a union's output shape (§15).
    /// </summary>
    public static BoundSelect? Bind(SelectSyntax syntax, ISqlDatabase database, out SqlFailure? failure, bool ansi92Like = false, ExpressionHostContext? hostContext = null) =>
        Bind(syntax, database, ownsSyntax: true, parameters: [], out failure, ansi92Like: ansi92Like, hostContext: hostContext, allowCorrelatedExistsTop: true);

    internal static BoundSelect? BindWithParameters(
        SelectSyntax syntax,
        ISqlDatabase database,
        List<QueryParameter> parameters,
        out SqlFailure? failure,
        bool allowRepeatedSingleSourceColumn = false,
        bool allowDuplicateOutputNames = false,
        bool ansi92Like = false,
        ExpressionHostContext? hostContext = null) =>
        Bind(syntax, database, ownsSyntax: false, parameters, out failure, allowRepeatedSingleSourceColumn, allowDuplicateOutputNames: allowDuplicateOutputNames, ansi92Like: ansi92Like, hostContext: hostContext, isActionSelect: true);

    internal static BoundSelect? BindSubquery(
        SelectSyntax syntax,
        ISqlDatabase database,
        List<QueryParameter> parameters,
        OuterScopeChain outerChain,
        out SqlFailure? failure,
        bool ansi92Like = false,
        ExpressionHostContext? hostContext = null,
        SqlBindContext? bindContext = null) =>
        Bind(syntax, database, ownsSyntax: false, parameters, out failure, allowRepeatedSingleSourceColumn: false, outerChain: outerChain, ansi92Like: ansi92Like, hostContext: hostContext, bindContext: bindContext);

    internal static BoundSelect? BindDomainAggregate(
        string domainName,
        string exprText,
        ExpressionSyntax exprSyntax,
        string criteriaText,
        ExpressionSyntax? criteriaSyntax,
        ISqlDatabase database,
        out SqlFailure? failure,
        bool ansi92Like = false,
        ExpressionHostContext? hostContext = null,
        SqlBindContext? bindContext = null)
    {
        string source = criteriaText.Length > 0
            ? $"SELECT {exprText} FROM [{domainName}] WHERE {criteriaText}"
            : $"SELECT {exprText} FROM [{domainName}]";
        var syntax = new SelectSyntax(source);
        const int exprStart = 7;
        int exprEnd = exprStart + exprText.Length;
        int fromStart = exprEnd + 6;
        syntax.Items.Add(new SelectItem(new Fragment(exprSyntax, exprStart, exprEnd), Star: false, StarSource: null, Alias: null, Offset: exprStart));
        syntax.From.Add(new NamedSource(domainName, Alias: null, Offset: fromStart));
        if (criteriaSyntax is not null && criteriaText.Length > 0)
        {
            int critStart = source.Length - criteriaText.Length;
            syntax.Where = new Fragment(criteriaSyntax, critStart, source.Length);
        }
        BoundSelect? plan = Bind(
            syntax,
            database,
            ownsSyntax: false,
            parameters: [],
            out failure,
            ansi92Like: ansi92Like || database.Context.Ansi92Like,
            hostContext: hostContext,
            bindContext: bindContext);
        if (plan is not null)
        {
            plan.IsDomainAggregate = true;
        }
        return plan;
    }

    internal static BoundSelect? BindDomainQuerySource(
        string domainName,
        bool isCountStar,
        string exprText,
        ExpressionSyntax? exprSyntax,
        string criteriaText,
        ExpressionSyntax? criteriaSyntax,
        ISqlDatabase database,
        out SqlFailure? failure,
        bool ansi92Like = false,
        ExpressionHostContext? hostContext = null,
        SqlBindContext? bindContext = null)
    {
        ExpressionSyntax? countOneSyntax = null;
        try
        {
            string itemText = isCountStar ? "1" : exprText;
            ExpressionSyntax itemSyntax = isCountStar
                ? (countOneSyntax = ExpressionSyntax.Parse("1"))
                : exprSyntax!;
            string source = criteriaText.Length > 0
                ? $"SELECT {itemText} FROM [{domainName}] WHERE {criteriaText}"
                : $"SELECT {itemText} FROM [{domainName}]";
            var syntax = new SelectSyntax(source);
            const int exprStart = 7;
            int exprEnd = exprStart + itemText.Length;
            int fromStart = exprEnd + 6;
            syntax.Items.Add(new SelectItem(new Fragment(itemSyntax, exprStart, exprEnd), Star: false, StarSource: null, Alias: null, Offset: exprStart));
            syntax.From.Add(new NamedSource(domainName, Alias: null, Offset: fromStart));
            if (criteriaSyntax is not null && criteriaText.Length > 0)
            {
                int critStart = source.Length - criteriaText.Length;
                syntax.Where = new Fragment(criteriaSyntax, critStart, source.Length);
            }
            BoundSelect? plan = Bind(
                syntax,
                database,
                ownsSyntax: false,
                parameters: [],
                out failure,
                ansi92Like: ansi92Like || database.Context.Ansi92Like,
                hostContext: hostContext,
                bindContext: bindContext);
            if (plan is not null)
            {
                plan.IsDomainAggregate = true;
                plan.SuppressUnboundExpressionProjection = true;
            }
            return plan;
        }
        finally
        {
            countOneSyntax?.Dispose();
        }
    }

    internal static BoundSelect? BindUpdateSources(
        SelectSyntax syntax,
        ISqlDatabase database,
        List<QueryParameter> parameters,
        out SqlFailure? failure,
        ExpressionHostContext? hostContext = null)
    {
        ExpressionHostContext? effectiveHostContext = hostContext ?? database.HostContext;
        var bound = new BoundSelect(syntax, database.Context, parameters, ownsSyntax: false, effectiveHostContext);
        bound.BoundSchemaGeneration = database.SchemaGeneration;
        failure = new Binder(bound, syntax, database, allowRepeatedSingleSourceColumn: false).RunFromOnly();
        if (failure is not null)
        {
            bound.Dispose();
            return null;
        }
        bound.Portability = bound.ComputePortability();
        return bound;
    }

    private static BoundSelect? Bind(
        SelectSyntax syntax,
        ISqlDatabase database,
        bool ownsSyntax,
        List<QueryParameter> parameters,
        out SqlFailure? failure,
        bool allowRepeatedSingleSourceColumn = false,
        OuterScopeChain? outerChain = null,
        bool allowDuplicateOutputNames = false,
        bool allowViewExpansion = true,
        HashSet<string>? expandingViews = null,
        bool ansi92Like = false,
        ExpressionHostContext? hostContext = null,
        SqlBindContext? bindContext = null,
        bool allowCorrelatedExistsTop = false,
        bool isActionSelect = false)
    {
        SqlBindContext effectiveBindContext = bindContext ?? new SqlBindContext(allowViewExpansion, expandingViews, recursionDepth: 0);
        ExpressionContext context = ansi92Like ? database.Context.WithAnsi92Like(true) : database.Context;
        ExpressionHostContext? effectiveHostContext = hostContext ?? database.HostContext;
        var bound = new BoundSelect(syntax, context, parameters, ownsSyntax, effectiveHostContext);
        bound.BoundSchemaGeneration = database.SchemaGeneration;
        if (effectiveBindContext.RecursionDepth > SqlBindContext.MaxRecursionDepth)
        {
            failure = SqlFailure.Ace(SqlPhase.Bind, 3360, "Query is too complex.");
            bound.Dispose();
            return null;
        }
        failure = bound.Declare(syntax.Parameters);
        if (failure is null && ownsSyntax && CountSelects(syntax) > 50)
        {
            // qualified.md R-SQL-1 SQL-B: 50 SELECT keywords open, 51 fail 3360 (r-sql-13b/union-arm-count: 50 top-level
            // arms open, 51 fail; 50 arms inside a derived table = 51 SELECT keywords and fail 3360).
            failure = SqlFailure.Ace(SqlPhase.Bind, 3360, "Query is too complex.");
        }
        if (failure is null && syntax.IsUnion)
        {
            failure = bound.BindUnion(database, outerChain, effectiveBindContext, isActionSelect);
        }
        else if (failure is null)
        {
            failure = new Binder(bound, syntax, database, allowRepeatedSingleSourceColumn, outerChain, allowDuplicateOutputNames, effectiveBindContext, allowCorrelatedExistsTop: allowCorrelatedExistsTop, isActionSelect: isActionSelect).Run();
        }
        if (failure is not null)
        {
            bound.Dispose();
            return null;
        }
        bound.CheckParameterCount();
        bound.Portability = bound.ComputePortability();
        return bound;
    }

    internal sealed class SqlBindContext
    {
        public const int MaxRecursionDepth = 50;

        public bool AllowViewExpansion { get; }
        public HashSet<string>? ExpandingViews { get; }
        public int RecursionDepth { get; }

        public SqlBindContext(bool allowViewExpansion = true, HashSet<string>? expandingViews = null, int recursionDepth = 0)
        {
            AllowViewExpansion = allowViewExpansion;
            ExpandingViews = expandingViews;
            RecursionDepth = recursionDepth;
        }

        public SqlBindContext Nested(bool? allowViewExpansion = null, HashSet<string>? expandingViews = null) =>
            new(
                allowViewExpansion ?? AllowViewExpansion,
                expandingViews ?? ExpandingViews,
                RecursionDepth + 1);
    }

    private PortabilityRequirements ComputePortability()
    {
        PortabilityRequirements acc = PortabilityRequirements.Portable;
        if (Arms is not null)
        {
            foreach (BoundSelect arm in Arms)
            {
                acc = acc.Union(arm.Portability);
            }
        }
        foreach (ResultColumn c in ColumnList)
        {
            acc = acc.Union(c.Program.Portability);
        }
        if (Tree is not null)
        {
            acc = acc.Union(TreePortability(Tree));
        }
        if (Where is not null)
        {
            acc = acc.Union(Where.Portability);
        }
        if (Having is not null)
        {
            acc = acc.Union(Having.Portability);
        }
        foreach (BoundExpression k in Keys)
        {
            acc = acc.Union(k.Portability);
        }
        foreach (AggregateSpec a in Aggregates)
        {
            if (a.Argument is not null)
            {
                acc = acc.Union(a.Argument.Portability);
            }
        }
        foreach (OrderKey o in Order)
        {
            acc = acc.Union(o.Program.Portability);
        }
        if (Crosstab is not null)
        {
            acc = acc.Union(Crosstab.Transform.Portability).Union(Crosstab.Pivot.Portability);
        }
        foreach (SourceSlot s in SourceList)
        {
            if (s.Subquery is not null)
            {
                PortabilityRequirements subPort = s.SavedQueryName is not null
                    ? s.Subquery.Portability.WithParentProvenance(PortabilityOrigin.SavedQuery(s.SavedQueryName))
                    : s.Subquery.Portability;
                acc = acc.Union(subPort);
            }
        }
        foreach (BoundSubquery sub in Subqueries)
        {
            acc = acc.Union(sub.Plan.Portability);
            foreach (OuterBinding ob in sub.OuterBindings)
            {
                acc = acc.Union(ob.Expression.Portability);
            }
        }
        foreach (ComplexValueExpansion exp in ComplexExpansionList)
        {
            acc = acc.Union(exp.ValueReader.Portability);
        }
        return acc;

        static PortabilityRequirements TreePortability(SourceNode node) => node switch
        {
            JoinNode j => TreePortability(j.Left).Union(TreePortability(j.Right)).Union(j.On?.Portability),
            CrossNode c => PortabilityRequirements.UnionAll(c.Items.Select(TreePortability)),
            _ => PortabilityRequirements.Portable,
        };
    }

    private static int CountSelects(SelectSyntax syntax)
    {
        int count = 1;
        foreach (SourceSyntax node in syntax.From)
        {
            count += CountSelects(node);
        }
        foreach (Fragment frag in syntax.Fragments)
        {
            if (frag.Syntax.Root is { } root)
            {
                foreach (SyntaxNode n in Walk(root))
                {
                    if (n.Subquery is SelectSyntax sub)
                    {
                        count += CountSelects(sub);
                    }
                }
            }
        }
        foreach (UnionArm arm in syntax.Unions)
        {
            count += CountSelects(arm.Select);
        }
        return count;
    }

    private static int CountSelects(SourceSyntax node) => node switch
    {
        SubquerySource sub => CountSelects(sub.Query),
        JoinSource join => CountSelects(join.Left) + CountSelects(join.Right),
        _ => 0,
    };

    /// <summary>The PARAMETERS declarations: one name declared twice with one type is one parameter, with two types 3060 at Parameters.</summary>
    internal static void DeclareParameters(List<ParameterDeclaration> declarations, List<QueryParameter> parameterList, ref SqlFailure? parametersFailure)
    {
        foreach (ParameterDeclaration d in declarations)
        {
            QueryParameter? same = parameterList.Find(p => p.Is(new QueryParameter(d.Name, 0, true).Key));
            if (same is null)
            {
                parameterList.Add(new QueryParameter(d.Name, d.DaoType, Declared: true, d.FieldType));
            }
            else if (same.DaoType != d.DaoType)
            {
                parametersFailure ??= SqlFailure.Ace(SqlPhase.Bind, 3060, $"Wrong data type for parameter '{d.Name}'.");
            }
        }
    }

    private SqlFailure? Declare(List<ParameterDeclaration> declarations)
    {
        SqlFailure? f = ParametersFailure;
        DeclareParameters(declarations, ParameterList, ref f);
        ParametersFailure = f;
        return null;
    }

    /// <summary>
    /// qualified.md SQL-META parameters (r-sql-13b/params-count-limit #42..#98): declared-only parameters succeed past
    /// 255 (up to 300 recorded), while 255 or more used parameters fail ACE 3360 ("Query is too complex.") at Parameters.Count.
    /// </summary>
    internal void CheckParameterCount()
    {
        if (ParametersFailure is null && ParameterList.Count(static p => p.Used) >= 255)
        {
            ParametersFailure = SqlFailure.Ace(SqlPhase.Bind, 3360, "Query is too complex.");
        }
    }

    /// <summary>
    /// A union (II-11 §15; qualified.md R-SQL-1 SQL-UNION-01..04): each arm bound in its own scope with the statement's
    /// parameters, the output columns named by the first arm and typed by <see cref="UnionTypes"/>, and the final ORDER
    /// BY over those columns. Arms of different arity fail 3307.
    /// </summary>
    private SqlFailure? BindUnion(ISqlDatabase database, OuterScopeChain? outerChain = null, SqlBindContext? bindContext = null, bool isActionSelect = false)
    {
        Arms = [];
        var syntaxes = new List<SelectSyntax> { _syntax };
        foreach (UnionArm arm in _syntax.Unions)
        {
            syntaxes.Add(arm.Select);
            ArmAll.Add(arm.All);
        }
        foreach (SelectSyntax s in syntaxes)
        {
            var arm = new BoundSelect(s, Context, ParameterList, ownsSyntax: false, HostContext);
            Arms.Add(arm);
            if (new Binder(arm, s, database, allowRepeatedSingleSourceColumn: false, outerChain: outerChain, bindContext: bindContext, isUnionArm: true, isActionSelect: isActionSelect).Run() is { } armFailure)
            {
                return armFailure;
            }
            arm.Portability = arm.ComputePortability();
        }
        if (Arms.Any(a => a.HasForeignParameterMarker || a.HasQuestionParameterMarker))
        {
            return SqlFailure.Open(SqlPhase.Bind, "NotModelled.ParameterMarker", "foreign parameter marker (@/:/?) in a UNION query is not recorded");
        }
        int width = Arms[0].ColumnList.Count;
        if (Arms.Any(a => a.ColumnList.Count != width))
        {
            return SqlFailure.Ace(SqlPhase.Bind, 3307, "The number of columns in the two selected tables or queries of a union query do not match.");
        }
        var conversions = new UnionConversion[width];
        var sizes = new int?[width];
        var columnOpen = new string?[width];
        for (int i = 0; i < width; i++)
        {
            if (UnionTypes.Column(Arms, ArmAll, i, out conversions[i], out sizes[i]) is { } typeFailure)
            {
                if (ParameterList.Count > 0 && Arms.Any(a => a.ColumnList[i].TypeOpen == "NotModelled.ParameterFieldType"))
                {
                    UnionTypeFailure ??= typeFailure;
                    columnOpen[i] = typeFailure.NotModelled;
                    continue;
                }
                return typeFailure;
            }
        }
        var output = new UnionScope(Arms[0].ColumnList, Arms[0].SourceList, conversions);
        for (int i = 0; i < width; i++)
        {
            if (columnOpen[i] is { } openName)
            {
                BoundExpression fallback = BoundExpression.Bind(
                    new SyntaxNode { Kind = SyntaxKind.Literal, Literal = LiteralKind.Null, Value = ScalarLiterals.Null },
                    output,
                    Context,
                    HostContext,
                    out _)!;
                ColumnList.Add(new ResultColumn(Arms[0].ColumnList[i].Name, fallback)
                {
                    TypeRule = ColumnTypeRule.NotModelled,
                    TypeOpen = openName,
                    Origin = ColumnOrigin.Union,
                    SourceTable = "",
                    SourceField = "",
                });
                continue;
            }
            UnionConversion conversion = conversions[i];
            int? size = sizes[i];
            bool isExtDt = conversion.DaoType == 26;
            bool isGuid = conversion.DaoType == 15;
            bool allowBinarySlot = conversion.Target == (VarType.Array | VarType.UI1) && !isExtDt;
            var slotSchema = new FixedDerivedSlot(new SlotBinding(i, conversion.Target, conversion.DaoType == 1 ? StaticType.Boolean : StaticType.Value, OperandOrigin.Derived, IsExtendedDateTime: isExtDt, IsGuid: isGuid, AllowBareBinary: allowBinarySlot, AllowBareGuid: isGuid));
            BoundExpression program = BoundExpression.Bind(new SyntaxNode { Kind = SyntaxKind.Name, Text = Arms[0].ColumnList[i].Name }, slotSchema, Context, HostContext, out ExpressionFailure? f, allowBareBinary: allowBinarySlot, allowBareGuid: isGuid)!;
            if (f is not null)
            {
                return SqlFailure.Of(f, SqlPhase.Bind, Source, 0, Source.Length);
            }
            ColumnList.Add(new ResultColumn(Arms[0].ColumnList[i].Name, program)
            {
                TypeRule = ColumnTypeRule.Bound,
                FieldType = UnionTypes.DaoType(conversion),
                Size = size,
                DecimalPrecision = conversion.DecimalPrecision,
                DecimalScale = conversion.DecimalScale,
                Origin = ColumnOrigin.Union,
                SourceTable = "",
                SourceField = "",
                Union = conversion,
            });
        }
        foreach (OrderItem o in _syntax.UnionOrderBy)
        {
            SyntaxNode root = o.Expression.Syntax.Root!;
            int sign = 1;
            SyntaxNode numNode = root;
            if (root is { Kind: SyntaxKind.Unary, Operation: ScalarOperation.Negate, Left: { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number } neg })
            {
                sign = -1;
                numNode = neg;
            }
            if (numNode is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number } && numNode.Value.Vt == (ushort)VarType.I4)
            {
                long raw = sign * numNode.Value.Int64;
                if (raw < 1 || raw > width)
                {
                    // r-sql-13b/union-order-by-forms call 55 & r-cat-1/order-variants (#64-#66, #94-#97): 3070 precedes 3351.
                    return SqlFailure.Ace(SqlPhase.Bind, 3070, $"The Microsoft Access database engine does not recognize '{o.Expression.Text(Source).Trim()}' as a valid field name or expression.");
                }
            }
        }
        foreach (OrderItem o in _syntax.UnionOrderBy)
        {
            if (o.Expression.Syntax.Root is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number } numNode)
            {
                if (numNode.Value.Vt == (ushort)VarType.I4)
                {
                    int pos = (int)numNode.Value.Int64;
                    if (pos >= 1 && pos <= width)
                    {
                        // r-sql-13b/union-order-by-forms calls 45 (ORDER BY 1 DESC) and 105 (ORDER BY 2, 1):
                        // 1-based ordinal selects slot (pos - 1) directly (safe even with duplicate output column names).
                        UnionConversion conv = conversions[pos - 1];
                        bool posGuid = conv.DaoType == 15;
                        var posSchema = new FixedDerivedSlot(new SlotBinding(
                            pos - 1,
                            conv.Target,
                            conv.DaoType == 1 ? StaticType.Boolean : StaticType.Value,
                            OperandOrigin.Derived,
                            IsExtendedDateTime: conv.DaoType == 26,
                            IsGuid: posGuid,
                            AllowBareBinary: conv.DaoType is 9 or 11,
                            AllowBareGuid: posGuid));
                        BoundExpression? posKey = BoundExpression.Bind(
                            new SyntaxNode { Kind = SyntaxKind.Name, Text = Arms[0].ColumnList[pos - 1].Name },
                            posSchema,
                            Context,
                            HostContext,
                            out ExpressionFailure? pf,
                            allowBareBinary: conv.DaoType == 9,
                            allowBareGuid: posGuid);
                        if (pf is not null)
                        {
                            return SqlFailure.Of(pf, SqlPhase.Bind, Source, o.Expression.Start, o.Expression.End);
                        }
                        Order.Add(new OrderKey(posKey!, o.Descending, MemoPrefix: conv.DaoType == 12, IsGuid: posGuid));
                        continue;
                    }
                    return SqlFailure.Ace(SqlPhase.Bind, 3070, $"The Microsoft Access database engine does not recognize '{o.Expression.Text(Source).Trim()}' as a valid field name or expression.");
                }
                return SqlFailure.Open(SqlPhase.Bind, "NotModelled.OrderByNumber", "ORDER BY a non-integer number over a union");
            }
            if (o.Expression.Syntax.Root is not { Kind: SyntaxKind.Name })
            {
                // r-sql-13b/union-order-by-forms calls 65 (v + 1 -> v+1) and 145 (IIf(v Is Null, 0, 1) -> IIf(v Is Null,0,1)):
                // non-column ORDER BY expression over a union fails 3351 with operator/comma spaces compacted.
                string compacted = CompactExpressionQuote(o.Expression.Text(Source).Trim());
                return SqlFailure.Ace(SqlPhase.Bind, 3351, $"The ORDER BY expression ({compacted}) includes fields that are not selected by the query. Only those fields requested in the first query can be included in an ORDER BY expression.");
            }
            UnionConversion? namedConv = output.Substitute(o.Expression.Syntax.Root!) is { } namedSlot
                && namedSlot.Slot >= 0
                && namedSlot.Slot < conversions.Length
                ? conversions[namedSlot.Slot]
                : null;
            bool namedGuid = namedConv?.DaoType == 15;
            BoundExpression? key = BoundExpression.Bind(
                o.Expression.Syntax.Root!,
                output,
                Context,
                HostContext,
                out ExpressionFailure? f,
                allowBareBinary: namedConv?.DaoType == 9,
                allowBareGuid: namedGuid);
            if (f is not null)
            {
                return SqlFailure.Of(f, SqlPhase.Bind, Source, o.Expression.Start, o.Expression.End);
            }
            Order.Add(new OrderKey(key!, o.Descending, MemoPrefix: namedConv?.DaoType == 12, IsGuid: namedGuid));
        }
        return null;
    }

    public void Dispose()
    {
        if (Arms is not null)
        {
            foreach (BoundSelect arm in Arms)
            {
                arm.Dispose();
            }
            Arms = null;
        }
        foreach (ResultColumn c in ColumnList)
        {
            c.Program.Dispose();
            c.ConditionalPlan?.Dispose();
        }
        if (Tree is not null)
        {
            DisposeTree(Tree);
            Tree = null;
        }
        Where?.Dispose();
        Having?.Dispose();
        foreach (BoundExpression k in Keys)
        {
            k.Dispose();
        }
        foreach (AggregateSpec a in Aggregates)
        {
            a.Argument?.Dispose();
        }
        foreach (OrderKey o in Order)
        {
            if (o.OutputColumnIndex < 0)
            {
                o.Program.Dispose();
            }
        }
        Crosstab?.Dispose();
        Crosstab = null;
        foreach (SourceSlot s in SourceList)
        {
            s.Subquery?.Dispose();
        }
        foreach (BoundSubquery sub in Subqueries)
        {
            sub.Dispose();
        }
        foreach (ComplexValueExpansion exp in ComplexExpansionList)
        {
            exp.ValueReader.Dispose();
        }
        SourceList.Clear();
        Subqueries.Clear();
        ColumnList.Clear();
        Keys.Clear();
        KeyMemoPrefix.Clear();
        KeyCoerceToText.Clear();
        KeyReferenced.Clear();
        Aggregates.Clear();
        Order.Clear();
        if (_ownsSyntax)
        {
            _syntax.Dispose();
        }
    }

    private static void DisposeTree(SourceNode node)
    {
        switch (node)
        {
            case JoinNode j:
                j.On?.Dispose();
                j.PreservedOnFilter?.Dispose();
                j.CrossSideOn?.Dispose();
                DisposeTree(j.Left);
                DisposeTree(j.Right);
                break;
            case CrossNode c:
                foreach (SourceNode item in c.Items)
                {
                    DisposeTree(item);
                }
                break;
        }
    }

    internal void SetTree(SourceNode tree) => Tree = tree;

    /// <summary>The names of the aggregate functions (qualified.md R-SQL-1 SQL-AGG, SQL-AGG-NUMERIC).</summary>
    internal static AggregateKind? AggregateOf(SyntaxNode node) => node is { Kind: SyntaxKind.Call } && node.Text is { } name
        ? name.ToUpperInvariant() switch
        {
            "COUNT" => node.Items is [{ Kind: SyntaxKind.Star }] ? AggregateKind.CountRows : AggregateKind.Count,
            "SUM" => AggregateKind.Sum,
            "AVG" => AggregateKind.Avg,
            "MIN" => AggregateKind.Min,
            "MAX" => AggregateKind.Max,
            "FIRST" => AggregateKind.First,
            "LAST" => AggregateKind.Last,
            "VAR" => AggregateKind.Var,
            "VARP" => AggregateKind.VarP,
            "STDEV" => AggregateKind.StDev,
            "STDEVP" => AggregateKind.StDevP,
            _ => null,
        }
        : null;

    /// <summary>Whether two expressions are the same (a GROUP BY key and its use in the select list): same shape, names compared case-insensitively.</summary>
    internal static bool SameExpression(SyntaxNode a, SyntaxNode b)
    {
        if (a.Kind != b.Kind || a.Operation != b.Operation || a.Negated != b.Negated || a.Literal != b.Literal || a.QuantifierAll != b.QuantifierAll || a.Items.Count != b.Items.Count)
        {
            return false;
        }
        if (!ReferenceEquals(a.Subquery, b.Subquery))
        {
            return false;
        }
        if (!string.Equals(a.Text, b.Text, a.Kind == SyntaxKind.Literal ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if ((a.Left is null) != (b.Left is null) || (a.Right is null) != (b.Right is null))
        {
            return false;
        }
        if (a.Left is not null && !SameExpression(a.Left, b.Left!))
        {
            return false;
        }
        if (a.Right is not null && !SameExpression(a.Right, b.Right!))
        {
            return false;
        }
        for (int i = 0; i < a.Items.Count; i++)
        {
            if (!SameExpression(a.Items[i], b.Items[i]))
            {
                return false;
            }
        }
        return true;
    }

    internal static IEnumerable<SyntaxNode> Walk(SyntaxNode node)
    {
        yield return node;
        if (node.Left is not null)
        {
            foreach (SyntaxNode n in Walk(node.Left))
            {
                yield return n;
            }
        }
        if (node.Right is not null)
        {
            foreach (SyntaxNode n in Walk(node.Right))
            {
                yield return n;
            }
        }
        foreach (SyntaxNode item in node.Items)
        {
            foreach (SyntaxNode n in Walk(item))
            {
                yield return n;
            }
        }
    }

    internal void SetWhere(BoundExpression where) => Where = where;

    internal void SetTwoTable(TwoTableJoin two) => TwoTable = two;

    internal void SetSingleWhereOrder(SingleTableWhereOrder order) => SingleWhereOrder = order;

    internal void SetHaving(BoundExpression having) => Having = having;

    internal void SetGrouped() => Grouped = true;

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

    /// <summary>
    /// Captures outer correlated column/slot references from an enclosing query scope into <see cref="OuterSlot0"/>
    /// slots for an embedded subquery (supports arbitrary nesting depth and shadowing; R-SQL-1 SQL-SUB-03/04).
    /// </summary>
    internal sealed class OuterScopeChain(ExpressionSchema outerScope, ExpressionContext context, List<OuterBinding> bindings, ExpressionHostContext? hostContext = null)
    {
        private readonly Dictionary<string, (int Slot, VarType Declared, StaticType Type, bool IsExtendedDateTime, bool IsGuid, bool AllowBareBinary, bool AllowBareGuid)> _cache =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, ExpressionFailure> _failures =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<SyntaxNode, int> _resolvedNodes =
            new(ReferenceEqualityComparer.Instance);

        internal IReadOnlyDictionary<SyntaxNode, int> ResolvedNodes => _resolvedNodes;

        public bool CanResolve(string name) => outerScope switch
        {
            SourceScope ss => ss.CanResolve(name),
            GroupScope gs => gs.CanResolve(name),
            _ => false,
        };

        public bool IsAmbiguous(string name) => outerScope switch
        {
            SourceScope ss => ss.IsAmbiguous(name),
            GroupScope gs => gs.IsAmbiguous(name),
            _ => false,
        };

        public (VarType Declared, bool IsExtendedDateTime, bool IsGuid, bool AllowBareBinary, bool AllowBareGuid) SlotMetadata(int slot)
        {
            OuterBinding b = bindings[slot - OuterSlot0];
            return (b.Declared, b.IsExtendedDateTime, b.IsGuid, b.AllowBareBinary, b.AllowBareGuid);
        }

        internal OuterBinding Binding(int slot) => bindings[slot - OuterSlot0];

        internal bool TryGetFailure(string name, out ExpressionFailure? failure) =>
            _failures.TryGetValue(name, out failure);

        public SlotBinding? TryResolve(SyntaxNode node, out bool ambiguous, out ExpressionFailure? failure)
        {
            ambiguous = false;
            failure = null;
            if (node.Kind != SyntaxKind.Name || node.Text is not { } name)
            {
                return null;
            }
            if (_cache.TryGetValue(name, out var cached))
            {
                _resolvedNodes[node] = cached.Slot - OuterSlot0;
                return new SlotBinding(
                    cached.Slot,
                    cached.Declared,
                    cached.Type,
                    OperandOrigin.Field,
                    cached.IsExtendedDateTime,
                    IsGuid: cached.IsGuid,
                    AllowBareBinary: cached.AllowBareBinary,
                    AllowBareGuid: cached.AllowBareGuid,
                    IsOuterCorrelated: true);
            }
            if (_failures.TryGetValue(name, out ExpressionFailure? cachedFailure))
            {
                failure = cachedFailure;
                return null;
            }
            if (IsAmbiguous(name))
            {
                ambiguous = true;
                return null;
            }
            if (!CanResolve(name))
            {
                return null;
            }
            BoundExpression? expr = BoundExpression.Bind(
                new SyntaxNode { Kind = SyntaxKind.Name, Text = name, Offset = node.Offset },
                outerScope,
                context,
                hostContext,
                out ExpressionFailure? err,
                allowBareBinary: true,
                allowBareGuid: true);
            if (expr is null || err is not null)
            {
                expr?.Dispose();
                ExpressionFailure resolvedFailure = err
                    ?? ExpressionFailure.Open(ExpressionPhase.Bind, "NotModelled.OuterColumn", $"outer correlated reference '{name}' could not be bound");
                _failures[name] = resolvedFailure;
                failure = resolvedFailure;
                return null;
            }
            VarType declared = VarType.Variant;
            bool isExtDt = false;
            bool isGuid = false;
            bool allowBareBinary = false;
            bool allowBareGuid = false;
            if (expr.BareField is { } bf)
            {
                byte eff = EffectiveType(bf.Column);
                bool isBinary = eff is NativeTypes.Binary or NativeTypes.Ole && bf.Column.CalculatedResultType is null;
                declared = isBinary ? (VarType.Array | VarType.UI1) : DeclaredVarTypeOfColumn(bf.Column);
                isExtDt = bf.Column.TypeCode == NativeTypes.ExtendedDateTime;
                isGuid = bf.Column.TypeCode == NativeTypes.Guid && bf.Column.CalculatedResultType is null;
                allowBareBinary = isBinary;
                allowBareGuid = isGuid;
            }
            else if (expr.BareSlot is int outerSlot)
            {
                (declared, isExtDt, isGuid, allowBareBinary, allowBareGuid) = outerScope switch
                {
                    SourceScope ss => ss.SlotMetadata(outerSlot),
                    GroupScope gs => gs.SlotMetadata(outerSlot),
                    _ => (VarType.Variant, false, false, false, false),
                };
            }
            int slot = OuterSlot0 + bindings.Count;
            _resolvedNodes[node] = bindings.Count;
            bindings.Add(new OuterBinding(expr, declared, expr.Type, isExtDt, isGuid, allowBareBinary, allowBareGuid));
            _cache[name] = (slot, declared, expr.Type, isExtDt, isGuid, allowBareBinary, allowBareGuid);
            return new SlotBinding(
                slot,
                declared,
                expr.Type,
                OperandOrigin.Field,
                isExtDt,
                IsGuid: isGuid,
                AllowBareBinary: allowBareBinary,
                AllowBareGuid: allowBareGuid,
                IsOuterCorrelated: true);
        }
    }

    /// <summary>
    /// The scope of the input row: the FROM sources; a declared parameter, outer correlated column, or a name the
    /// sources do not resolve is a slot (R-SQL-1 SQL-B: unresolved names are implicit Text parameters).
    /// </summary>
    internal sealed class SourceScope(
        IReadOnlyList<SourceSlot> sources,
        HashSet<string> aliases,
        List<QueryParameter> parameters,
        string source,
        OuterScopeChain? outerChain = null,
        Func<SyntaxNode, ExpressionSchema, OperandContract, (SubqueryBinding? Binding, ExpressionFailure? Failure)>? bindSubquery = null,
        Func<SyntaxNode, SlotBinding?>? bindComplexProperty = null,
        IReadOnlyList<ComplexValueExpansion>? complexExpansions = null,
        Func<SyntaxNode, ExpressionSchema, OperandContract, bool, bool, bool, (SubqueryBinding? Binding, ExpressionFailure? Failure)>? bindSubqueryWithOptions = null) : ExpressionSchema
    {
        /// <summary>
        /// Whether the WHERE is being bound: only there can a source's index decide the rows (R-SORT-3 LIKE-RANGE-01/05), so
        /// only there do the index-dependent predicate cases apply; a projection reads the row's own value.
        /// </summary>
        public bool InWhere { get; set; }

        public override bool IsWhereContext => InWhere;

        public bool TreatAliasesAsParameters { get; set; }

        public bool AllowBangTableQualifier { get; set; }

        public bool AllowDerivedDistinctBinaryGuid { get; set; }

        private HashSet<int>? _foreignParameterMarkerOffsets;

        private Dictionary<int, int>? _questionParameterMarkerParams;

        public bool HasNonWhereQuestionParameterMarker { get; private set; }

        public int ForeignParameterMarkerCount => _foreignParameterMarkerOffsets?.Count ?? 0;

        public int QuestionParameterMarkerCount => _questionParameterMarkerParams?.Count ?? 0;

        internal OuterScopeChain? OuterChain => outerChain;

        internal bool CanResolve(string name) =>
            Column(name, out _) is not null
            || TryDerivedColumn(name, out _, out _, out _, out _)
            || (outerChain is not null && outerChain.CanResolve(name));

        internal bool IsAmbiguous(string name)
        {
            ColumnBinding? col = Column(name, out bool localAmbiguous);
            bool hasDerived = TryDerivedColumn(name, out _, out _, out _, out bool derivedAmbiguous);
            if (localAmbiguous || derivedAmbiguous || (col is not null && hasDerived))
            {
                return true;
            }
            if (col is not null || hasDerived)
            {
                return false;
            }
            return outerChain is not null && outerChain.IsAmbiguous(name);
        }

        internal (VarType Declared, bool IsExtendedDateTime, bool IsGuid, bool AllowBareBinary, bool AllowBareGuid) SlotMetadata(int slot)
        {
            if (slot >= ParameterSlot0)
            {
                QueryParameter p = parameters[slot - ParameterSlot0];
                bool isGuidParam = p.DaoType == 15;
                return (p.Declaring, p.DaoType is 20 or 26, isGuidParam, p.DaoType is 9 or 11, isGuidParam);
            }
            if (slot >= DerivedSlot0 && slot < ComplexSlot0)
            {
                (int srcIdx, int colIdx) = DecodeDerivedSlot(slot);
                ResultColumn col = sources[srcIdx].Subquery!.Columns[colIdx];
                bool isBool = col.FieldType == 1 || col.Program.Type == StaticType.Boolean;
                return (isBool ? VarType.Bool : DeclaredVarTypeOfFieldType(col.FieldType), col.FieldType == 26, col.FieldType == 15, false, false);
            }
            if (slot >= ComplexSlot0 && slot < ParameterSlot0 && complexExpansions is not null)
            {
                ColumnDescriptor vc = complexExpansions[slot - ComplexSlot0].ValueColumn;
                int? ft = ColumnFacts.DaoType(vc);
                bool isBool = ft == 1;
                return (isBool ? VarType.Bool : DeclaredVarTypeOfFieldType(ft), ft == 26, ft == 15, false, false);
            }
            if (slot >= OuterSlot0 && outerChain is not null)
            {
                return outerChain.SlotMetadata(slot);
            }
            return (VarType.Variant, false, false, false, false);
        }

        public override SubqueryBinding? BindSubquery(SyntaxNode node, OperandContract leftContract, out ExpressionFailure? failure)
        {
            if (bindSubquery is null)
            {
                return base.BindSubquery(node, leftContract, out failure);
            }
            (SubqueryBinding? binding, ExpressionFailure? err) = bindSubquery(node, this, leftContract);
            failure = err;
            return binding;
        }

        public override SubqueryBinding? BindSubquery(
            SyntaxNode node,
            OperandContract leftContract,
            bool leftIsGuid,
            bool leftIsExtendedDateTime,
            bool allowGuidScalar,
            out ExpressionFailure? failure)
        {
            if (bindSubqueryWithOptions is not null)
            {
                (SubqueryBinding? binding, ExpressionFailure? err) = bindSubqueryWithOptions(
                    node, this, leftContract, leftIsGuid, leftIsExtendedDateTime, allowGuidScalar);
                failure = err;
                return binding;
            }
            return BindSubquery(node, leftContract, out failure);
        }

        public bool IsDeclaredParameter(string name) => parameters.Any(p => p.Declared && p.Is(name));

        public override SlotBinding? Substitute(SyntaxNode node)
        {
            if (node.Kind != SyntaxKind.Name || node.Text is not { } name)
            {
                return null;
            }
            if (node.IsParameterMarker)
            {
                if (name == "?")
                {
                    // evidence/r-q102-ready-gate/querydef-mvf-join-delimited-and-params-accdb (3ecc609562.a1
                    // calls 197..274 & 316..375): each '?' at a distinct syntax offset binds as a distinct
                    // positional undeclared parameter (even alongside other '?' markers, named params, or PARAMETERS).
                    if (!InWhere)
                    {
                        HasNonWhereQuestionParameterMarker = true;
                    }
                    _questionParameterMarkerParams ??= [];
                    if (!_questionParameterMarkerParams.TryGetValue(node.Offset, out int qIdx))
                    {
                        parameters.Add(new QueryParameter("?", 10, Declared: false));
                        qIdx = parameters.Count - 1;
                        _questionParameterMarkerParams[node.Offset] = qIdx;
                    }
                    QueryParameter qp = parameters[qIdx];
                    qp.Used = true;
                    return new SlotBinding(ParameterSlot0 + qIdx, qp.Declaring, StaticType.Value, OperandOrigin.Parameter, false);
                }
                // r-def-expr-sql/sql-foreign-identifier-quoting calls 42, 49, 63, 70, 77, 84:
                // @ID, :ID, @p, :p bind as implicit unresolved parameters (never as table columns) so OpenRecordset fails 3061.
                // Track distinct syntax offsets because WHERE binding can visit the same node more than once.
                (_foreignParameterMarkerOffsets ??= []).Add(node.Offset);
                int markerIndex = parameters.FindIndex(p => !p.Declared && p.Is(name));
                if (markerIndex < 0)
                {
                    parameters.Add(new QueryParameter(name, 10, Declared: false));
                    markerIndex = parameters.Count - 1;
                }
                QueryParameter mp = parameters[markerIndex];
                mp.Used = true;
                return new SlotBinding(ParameterSlot0 + markerIndex, mp.Declaring, StaticType.Value, OperandOrigin.Parameter, false);
            }
            int declaredIdx = parameters.FindIndex(p => p.Declared && p.Is(name));
            if (declaredIdx >= 0)
            {
                QueryParameter dp = parameters[declaredIdx];
                dp.Used = true;
                bool isGuidParam = dp.DaoType == 15;
                return new SlotBinding(
                    ParameterSlot0 + declaredIdx,
                    dp.Declaring,
                    dp.DaoType == 1 ? StaticType.Boolean : StaticType.Value,
                    OperandOrigin.Parameter,
                    IsExtendedDateTime: dp.DaoType is 20 or 26,
                    IsGuid: isGuidParam,
                    AllowBareBinary: dp.DaoType is 9 or 11,
                    IsDeclaredParameter: true,
                    AllowBareGuid: isGuidParam);
            }
            if (Column(name, out _) is not null || (!TreatAliasesAsParameters && aliases.Contains(name)))
            {
                return null;
            }
            bool hasDerived = TryDerivedColumn(name, out int sourceIndex, out int colIndex, out ResultColumn? col, out bool derivedAmbiguous);
            if (derivedAmbiguous)
            {
                return null;
            }
            if (hasDerived)
            {
                sources[sourceIndex].ReferencedColumns![colIndex] = true;
                bool isBool = col!.FieldType == 1 || col.Program.Type == StaticType.Boolean;
                bool isDerivedBaseColumn = col.Origin == ColumnOrigin.BaseColumn && col.SourceColumn?.Column.CalculatedResultType is null;
                return new SlotBinding(
                    EncodeDerivedSlot(sourceIndex, colIndex),
                    isBool ? VarType.Bool : DeclaredVarTypeOfFieldType(col.FieldType),
                    isBool ? StaticType.Boolean : StaticType.Value,
                    OperandOrigin.Derived,
                    col.FieldType == 26,
                    IsGuid: col.FieldType == 15,
                    AllowBareBinary: AllowDerivedDistinctBinaryGuid && isDerivedBaseColumn && col.FieldType == 9,
                    AllowBareGuid: AllowDerivedDistinctBinaryGuid && isDerivedBaseColumn && col.FieldType == 15);
            }
            if (bindComplexProperty?.Invoke(node) is { } complexSlot)
            {
                return complexSlot;
            }
            if (outerChain is not null)
            {
                if (outerChain.TryResolve(node, out bool outerAmbiguous, out ExpressionFailure? outerFailure) is { } outerSlot)
                {
                    return outerSlot;
                }
                if (outerAmbiguous || outerFailure is not null)
                {
                    return null;
                }
            }
            if (!node.Bracketed && node.RawText is null
                && (name.Equals("Now", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Rnd", StringComparison.OrdinalIgnoreCase)))
            {
                // evidence/r-def-expr-sql/params-undeclared-host-names (80b9661c4f.a1 calls 225.count, 227, 249.count, 251):
                // unresolved bare unbracketed Now and Rnd bind as zero-arg functions rather than implicit parameters.
                return null;
            }
            if (IsInvalidBracketedDottedName(node))
            {
                // evidence/r-def-expr-sql/params-undeclared-host-names (80b9661c4f.a1 calls 33.count, 35: WHERE ID = [x.y]):
                // keep Substitute side-effect-free (do not create an implicit parameter); Resolve(SyntaxNode, ...) reports DAO 3126
                // directly from node.RawText at the node's own offset, while a valid qualified column like [Dm.ID] resolves above.
                return null;
            }
            int index = parameters.FindIndex(p => !p.Declared && p.Is(name));
            if (index < 0)
            {
                // evidence/r-def-expr-sql/params-undeclared-host-names (80b9661c4f.a1 calls 57, 81, 105, 129, 189, 369, 381):
                // preserve the written per-segment bracket spelling (e.g. [Forms]![F]![C], [Forms]![F]!C, Reports![R]![C],
                // [Me].x, [NoSuch].[ID], [Dm]![NoSuch]) on implicit parameters.
                string paramName = node.RawText is { } raw && raw.Contains('[') && !raw.Contains('`')
                    ? raw
                    : (node.Offset >= 0 && node.Offset < source.Length && source[node.Offset] == '[' ? $"[{name}]" : name);
                parameters.Add(new QueryParameter(paramName, 10, Declared: false));
                index = parameters.Count - 1;
            }
            QueryParameter p = parameters[index];
            p.Used = true;
            return new SlotBinding(ParameterSlot0 + index, p.Declaring, p.DaoType == 1 ? StaticType.Boolean : StaticType.Value, OperandOrigin.Parameter, p.DaoType == 20);
        }

        /// <summary>The slot of a field reference, or null; an ambiguous name sets <paramref name="ambiguous"/>.</summary>
        public int? Slot(string name)
        {
            ColumnBinding? c = Column(name, out bool ambiguous);
            bool hasDerived = TryDerivedColumn(name, out int derivedSource, out _, out _, out bool derivedAmbiguous);
            if (ambiguous || derivedAmbiguous || (c is not null && hasDerived))
            {
                return -1;
            }
            if (c is not null)
            {
                return c.Value.Source;
            }
            return hasDerived ? derivedSource : null;
        }

        internal bool TryDerivedColumn(string name, out int sourceIndex, out int colIndex, out ResultColumn? col, out bool ambiguous)
        {
            sourceIndex = -1;
            colIndex = -1;
            col = null;
            ambiguous = false;
            int dot = name.LastIndexOf('.');
            if (dot > 0)
            {
                string qualifier = name[..dot], field = name[(dot + 1)..];
                foreach (SourceSlot s in sources)
                {
                    if (s.Subquery is not { } sub || s.ScopeName.Length == 0 || !string.Equals(s.ScopeName, qualifier, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    int idx = s.SubqueryColumn(field, out bool slotAmbiguous);
                    if (slotAmbiguous)
                    {
                        ambiguous = true;
                        return false;
                    }
                    if (idx >= 0)
                    {
                        sourceIndex = s.Index;
                        colIndex = idx;
                        col = sub.Columns[idx];
                        return true;
                    }
                }
                return false;
            }
            bool found = false;
            foreach (SourceSlot s in sources)
            {
                if (s.Subquery is not { } sub)
                {
                    continue;
                }
                int idx = s.SubqueryColumn(name, out bool slotAmbiguous);
                if (slotAmbiguous)
                {
                    ambiguous = true;
                    continue;
                }
                if (idx >= 0)
                {
                    if (found)
                    {
                        ambiguous = true;
                        continue;
                    }
                    found = true;
                    sourceIndex = s.Index;
                    colIndex = idx;
                    col = sub.Columns[idx];
                }
            }
            return found;
        }

        internal ColumnBinding? ResolveLocalColumn(string name, out bool ambiguous) => Column(name, out ambiguous);

        private ColumnBinding? Column(string name, out bool ambiguous)
        {
            ambiguous = false;
            int sep = name.LastIndexOf('.');
            if (sep < 0 && AllowBangTableQualifier)
            {
                int bang = name.IndexOf('!');
                if (bang > 0 && name.IndexOf('!', bang + 1) < 0)
                {
                    // r-def-expr-sql/sql-foreign-identifier-quoting calls 126, 133: [Dm]![ID] and Dm!ID resolve in single-table SELECT list.
                    sep = bang;
                }
            }
            if (sep > 0)
            {
                string qualifier = name[..sep], field = name[(sep + 1)..];
                foreach (SourceSlot s in sources)
                {
                    if (string.Equals(s.ScopeName, qualifier, StringComparison.OrdinalIgnoreCase) && s.Column(field) is { } column)
                    {
                        return new ColumnBinding(s.Index, column);
                    }
                }
                return null;
            }
            ColumnBinding? found = null;
            foreach (SourceSlot s in sources)
            {
                if (s.Column(name) is { } column)
                {
                    ambiguous |= found is not null;
                    found ??= new ColumnBinding(s.Index, column);
                }
            }
            return found;
        }

        internal static bool IsInvalidBracketedDottedName(SyntaxNode node) =>
            node.RawText is { } raw
            && raw.Length >= 3
            && raw[0] == '['
            && raw[^1] == ']'
            && raw.IndexOf(']', 1) == raw.Length - 1
            && raw.IndexOf('.', 1) > 0;

        public override ColumnBinding? Resolve(SyntaxNode node, out ExpressionFailure? failure)
        {
            ColumnBinding? resolved = Resolve(node.Text!, out failure);
            if (resolved is null && failure is null && IsInvalidBracketedDottedName(node))
            {
                failure = ExpressionFailure.Ace(ExpressionPhase.Bind, 3126, $"Invalid bracketing of name '{node.RawText!}'.");
            }
            return resolved;
        }

        public override ColumnBinding? Resolve(string name, out ExpressionFailure? failure)
        {
            failure = null;
            int sep = name.LastIndexOf('.');
            if (sep < 0 && AllowBangTableQualifier)
            {
                int bang = name.IndexOf('!');
                if (bang > 0 && name.IndexOf('!', bang + 1) < 0)
                {
                    sep = bang;
                }
            }
            if (sep > 0)
            {
                string qualifier = name[..sep], field = name[(sep + 1)..];
                foreach (SourceSlot s in sources)
                {
                    if (string.Equals(s.ScopeName, qualifier, StringComparison.OrdinalIgnoreCase) && s.Column(field) is { } column)
                    {
                        return new ColumnBinding(s.Index, column);
                    }
                }
                TryDerivedColumn(name, out _, out _, out _, out bool qualifiedDerivedAmbiguous);
                if (qualifiedDerivedAmbiguous)
                {
                    // evidence/r-q77-lab-ready-gate/sql-replace-default-dt2-forms-and-guid-where (c92cc58be8.a1 call 182):
                    // qualified reference to an ambiguous column of a derived table (SELECT sub.Id FROM (SELECT T1.Id, T2.Id ...) AS sub) fails 3079.
                    failure = ExpressionFailure.Ace(ExpressionPhase.Bind, 3079, $"The specified field '{name}' could refer to more than one table listed in the FROM clause of your SQL statement.") with { Subject = name };
                    return null;
                }
            }
            else
            {
                ColumnBinding? found = null;
                foreach (SourceSlot s in sources)
                {
                    if (s.Column(name) is { } column)
                    {
                        if (found is not null)
                        {
                            // qualified.md R-SQL-1 SQL-B: an ambiguous name fails 3079.
                            failure = ExpressionFailure.Ace(ExpressionPhase.Bind, 3079, $"The specified field '{name}' could refer to more than one table listed in the FROM clause of your SQL statement.") with { Subject = name };
                            return null;
                        }
                        found = new ColumnBinding(s.Index, column);
                    }
                }
                bool hasDerived = TryDerivedColumn(name, out _, out _, out _, out bool derivedAmbiguous);
                if (derivedAmbiguous || (found is not null && hasDerived))
                {
                    failure = ExpressionFailure.Ace(ExpressionPhase.Bind, 3079, $"The specified field '{name}' could refer to more than one table listed in the FROM clause of your SQL statement.") with { Subject = name };
                    return null;
                }
                if (found is not null)
                {
                    return found;
                }
            }
            if (!TreatAliasesAsParameters && aliases.Contains(name))
            {
                failure = ExpressionFailure.Open(ExpressionPhase.Bind, "NotModelled.AliasReference", $"'{name}' names a result alias: alias precedence is R-SQL-1/3's question (II-11 §2)");
                return null;
            }
            if (outerChain is not null)
            {
                if (outerChain.IsAmbiguous(name))
                {
                    failure = ExpressionFailure.Ace(ExpressionPhase.Bind, 3079, $"The specified field '{name}' could refer to more than one table listed in the FROM clause of your SQL statement.") with { Subject = name };
                    return null;
                }
                if (outerChain.TryGetFailure(name, out ExpressionFailure? outerFailure))
                {
                    failure = outerFailure;
                    return null;
                }
            }
            // A name no source resolves is substituted as a parameter before it is resolved.
            return null;
        }

        public override bool LeadsIndex(ColumnBinding field) => InWhere && sources[field.Source].IndexLeaders.Contains(field.Column.PhysicalNumber);

        public override IndexedTextLikeKind QueryIndexedLike(ColumnBinding field) =>
            InWhere ? sources[field.Source].QueryIndexedLike(field.Column) : IndexedTextLikeKind.None;
    }

    /// <summary>
    /// The scope of a grouped SELECT's output (II-11 §13): a GROUP BY key or an aggregate is a slot of the group row; a
    /// field outside both is 3122 (r-sql-1: "Your query does not include the specified expression 'g' as part of an
    /// aggregate function.").
    /// </summary>
    internal sealed class GroupScope(
        List<SyntaxNode> keys,
        List<bool> keyReferenced,
        List<AggregateSpec> aggregates,
        List<(VarType Declared, StaticType Type)> keyTypes,
        List<ColumnBinding?> keyFields,
        List<StaticTypeResult> keyStaticTypes,
        SourceScope input,
        Func<SyntaxNode, ExpressionSchema, OperandContract, (SubqueryBinding? Binding, ExpressionFailure? Failure)>? bindSubquery = null) : ExpressionSchema
    {
        private HashSet<string>? _complexNames;
        public string? Item { get; set; }

        private int FindKeySlot(string name)
        {
            for (int i = 0; i < keys.Count; i++)
            {
                if (keys[i] is { Kind: SyntaxKind.Name, Text: { } kt } && string.Equals(kt, name, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
            if (input.Resolve(name, out _) is { } resolved)
            {
                for (int i = 0; i < keyFields.Count; i++)
                {
                    if (keyFields[i] is { } kf && kf.Source == resolved.Source && kf.Column.PhysicalNumber == resolved.Column.PhysicalNumber)
                    {
                        return i;
                    }
                }
            }
            return -1;
        }

        internal bool CanResolve(string name) =>
            FindKeySlot(name) >= 0 || (input.OuterChain is not null && input.OuterChain.CanResolve(name));

        internal bool IsAmbiguous(string name) =>
            FindKeySlot(name) < 0
            && input.OuterChain is not null
            && input.OuterChain.IsAmbiguous(name);

        internal (VarType Declared, bool IsExtendedDateTime, bool IsGuid, bool AllowBareBinary, bool AllowBareGuid) SlotMetadata(int slot)
        {
            if (slot < keys.Count)
            {
                bool isGuid = IsGuidKey(slot);
                bool isBinary = IsBinaryKey(slot);
                return (keyTypes[slot].Declared, IsExtendedDateTimeKey(slot), isGuid, isBinary, isGuid);
            }
            if (slot < OuterSlot0)
            {
                AggregateSpec agg = aggregates[slot - keys.Count];
                bool isGuidAgg = agg.FieldType == 15;
                bool isBinaryAgg = agg.FieldType == 9;
                return (agg.Result, agg.FieldType == 26, isGuidAgg, isBinaryAgg, isGuidAgg);
            }
            return input.SlotMetadata(slot);
        }

        public override SubqueryBinding? BindSubquery(SyntaxNode node, OperandContract leftContract, out ExpressionFailure? failure)
        {
            if (bindSubquery is null)
            {
                return base.BindSubquery(node, leftContract, out failure);
            }
            (SubqueryBinding? binding, ExpressionFailure? err) = bindSubquery(node, this, leftContract);
            failure = err;
            return binding;
        }

        public ColumnDescriptor? KeyColumn(SyntaxNode node)
        {
            for (int i = 0; i < keys.Count; i++)
            {
                if (SameExpression(node, keys[i]))
                {
                    return keyFields[i]?.Column;
                }
            }
            return null;
        }

        public StaticTypeResult? KeyStaticType(SyntaxNode node)
        {
            for (int i = 0; i < keys.Count; i++)
            {
                if (SameExpression(node, keys[i]))
                {
                    return keyStaticTypes[i];
                }
            }
            return null;
        }

        public AggregateSpec? Aggregate(SyntaxNode node)
        {
            for (int i = 0; i < aggregates.Count; i++)
            {
                if (ReferenceEquals(aggregates[i].Node, node))
                {
                    return aggregates[i];
                }
            }
            return null;
        }

        private bool IsExtendedDateTimeKey(int slot) =>
            keyFields[slot]?.Column.TypeCode == NativeTypes.ExtendedDateTime
            || keyStaticTypes[slot].FieldType == 26;

        private bool IsBinaryKey(int slot) =>
            keyFields[slot]?.Column.TypeCode == NativeTypes.Binary
            || keyStaticTypes[slot].FieldType == 9;

        private bool IsGuidKey(int slot) =>
            keyFields[slot]?.Column.TypeCode == NativeTypes.Guid
            || keyStaticTypes[slot].FieldType == 15;

        private SlotBinding GroupKeySlot(int slot)
        {
            bool isGuid = IsGuidKey(slot);
            bool isBinary = IsBinaryKey(slot);
            return new SlotBinding(
                slot,
                keyTypes[slot].Declared,
                keyTypes[slot].Type,
                OperandOrigin.Field,
                IsExtendedDateTime: IsExtendedDateTimeKey(slot),
                IsGuid: isGuid,
                AllowBareBinary: isBinary,
                AllowBareGuid: isGuid);
        }

        public bool IsBareBinarySlot(SyntaxNode node)
        {
            for (int i = 0; i < keys.Count; i++)
            {
                if (SameExpression(node, keys[i]))
                {
                    return IsBinaryKey(i);
                }
            }
            if (node is { Kind: SyntaxKind.Name, Text: { } keyName } && FindKeySlot(keyName) is int keySlot and >= 0)
            {
                return IsBinaryKey(keySlot);
            }
            for (int i = 0; i < aggregates.Count; i++)
            {
                if (ReferenceEquals(aggregates[i].Node, node))
                {
                    return aggregates[i].FieldType == 9;
                }
            }
            return false;
        }

        public bool IsBareGuidSlot(SyntaxNode node)
        {
            for (int i = 0; i < keys.Count; i++)
            {
                if (SameExpression(node, keys[i]))
                {
                    return IsGuidKey(i);
                }
            }
            if (node is { Kind: SyntaxKind.Name, Text: { } keyName } && FindKeySlot(keyName) is int keySlot and >= 0)
            {
                return IsGuidKey(keySlot);
            }
            for (int i = 0; i < aggregates.Count; i++)
            {
                if (ReferenceEquals(aggregates[i].Node, node))
                {
                    return aggregates[i].FieldType == 15;
                }
            }
            return false;
        }

        public override SlotBinding? Substitute(SyntaxNode node)
        {
            for (int i = 0; i < keys.Count; i++)
            {
                if (SameExpression(node, keys[i]))
                {
                    keyReferenced[i] = true;
                    return GroupKeySlot(i);
                }
            }
            if (node is { Kind: SyntaxKind.Name, Text: { } keyName } && FindKeySlot(keyName) is int keySlot and >= 0)
            {
                // r-sql-13b/sub-correlated-select-list #740: qualified outer reference (JA.g) to an unqualified GROUP BY key (g).
                keyReferenced[keySlot] = true;
                return GroupKeySlot(keySlot);
            }
            for (int i = 0; i < aggregates.Count; i++)
            {
                if (ReferenceEquals(aggregates[i].Node, node))
                {
                    bool isGuidAgg = aggregates[i].FieldType == 15;
                    bool isBinaryAgg = aggregates[i].FieldType == 9;
                    return new SlotBinding(keys.Count + i, aggregates[i].Result, StaticType.Value, OperandOrigin.Field, aggregates[i].FieldType == 26, IsGuid: isGuidAgg, AllowBareBinary: isBinaryAgg, AllowBareGuid: isGuidAgg);
                }
            }
            if (node is { Kind: SyntaxKind.Name, Text: { } name } && input.TryDerivedColumn(name, out _, out _, out _, out _))
            {
                return null;
            }
            if (input.Substitute(node) is { } innerBinding)
            {
                if (innerBinding.Slot >= ComplexSlot0 && innerBinding.Slot < ParameterSlot0)
                {
                    if (node.Text is { } complexName)
                    {
                        (_complexNames ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase)).Add(complexName);
                    }
                    return null;
                }
                return innerBinding;
            }
            return null;
        }

        /// <summary>
        /// A field outside the keys and aggregates is 3122; any other name is resolved by the input scope, so an unresolved
        /// one is a parameter (r-sql-13b: <c>GROUP BY g ORDER BY n</c> with <c>n</c> an alias fails 3061).
        /// </summary>
        public override ColumnBinding? Resolve(SyntaxNode node, out ExpressionFailure? failure)
        {
            string name = node.Text!;
            failure = null;
            if (_complexNames?.Contains(name) != true)
            {
                ColumnBinding? resolved = input.Resolve(node, out failure);
                if (failure is not null)
                {
                    return null;
                }
                if (resolved is null && !input.TryDerivedColumn(name, out _, out _, out _, out _))
                {
                    return null;
                }
            }
            string quoted = CompactExpressionQuote(Item ?? name);
            failure = ExpressionFailure.Ace(ExpressionPhase.Bind, 3122, $"Your query does not include the specified expression '{quoted}' as part of an aggregate function.") with { Subject = name };
            return null;
        }

        public override ColumnBinding? Resolve(string name, out ExpressionFailure? failure)
        {
            failure = null;
            if (_complexNames?.Contains(name) != true)
            {
                ColumnBinding? resolved = input.Resolve(name, out failure);
                if (failure is not null)
                {
                    return null;
                }
                if (resolved is null && !input.TryDerivedColumn(name, out _, out _, out _, out _))
                {
                    return null;
                }
            }
            string quoted = CompactExpressionQuote(Item ?? name);
            failure = ExpressionFailure.Ace(ExpressionPhase.Bind, 3122, $"Your query does not include the specified expression '{quoted}' as part of an aggregate function.") with { Subject = name };
            return null;
        }
    }

    /// <summary>
    /// Compacts spaces around operator and delimiter punctuation outside quotes/brackets to match ACE's re-rendered
    /// expression excerpts in 3122, 3096, 3098, and 3351 messages (r-q53-conv-abspos-subq-loc/groupby-expr-decagg-dao-*,
    /// r-sql-13b/group-aggregate-placement, r-sql-13b/union-order-by-forms).
    /// </summary>
    internal static string CompactExpressionQuote(string text)
    {
        var sb = new System.Text.StringBuilder(text.Length);
        char quote = '\0';
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (quote != '\0')
            {
                sb.Append(c);
                if ((quote == '[' && c == ']') || (quote != '[' && c == quote))
                {
                    quote = '\0';
                }
                continue;
            }
            if (c is '\'' or '"' or '[')
            {
                quote = c;
                sb.Append(c);
                continue;
            }
            if (c == ' ')
            {
                char prev = sb.Length > 0 ? sb[^1] : '\0';
                int nextIdx = i + 1;
                while (nextIdx < text.Length && text[nextIdx] == ' ')
                {
                    nextIdx++;
                }
                char next = nextIdx < text.Length ? text[nextIdx] : '\0';
                if (prev is ',' or '=' or '<' or '>' or '+' or '-' or '*' or '/' or '('
                    || next is ',' or '=' or '<' or '>' or '+' or '-' or '*' or '/' or ')')
                {
                    i = nextIdx - 1;
                    continue;
                }
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    private sealed class Binder(BoundSelect bound, SelectSyntax syntax, ISqlDatabase database, bool allowRepeatedSingleSourceColumn = false, OuterScopeChain? outerChain = null, bool allowDuplicateOutputNames = false, SqlBindContext? bindContext = null, bool isUnionArm = false, bool allowCorrelatedExistsTop = false, bool isActionSelect = false)
    {
        private readonly ExpressionContext _context = bound.Context;
        private readonly ExpressionHostContext? _hostContext = bound.HostContext;
        private readonly SqlBindContext _bindContext = bindContext ?? new SqlBindContext();
        private SourceScope _scope = null!;
        private SqlFailure? _deferredSystemTableFailure;
        private bool _bindingJoinOn;
        private SqlFailure? _mvfJoinBindRefusal;
        private (SyntaxNode Node, CorrelatedExistsTopPlacement Placement)? _topLevelWhereExists;

        private static SqlFailure Open(string name, string detail) => SqlFailure.Open(SqlPhase.Bind, name, detail);

        private SqlFailure Of(ExpressionFailure f, Fragment where) => SqlFailure.Of(f, SqlPhase.Bind, syntax.Source, where.Start, where.End);

        internal static int? InferDomainExpressionFieldType(
            SyntaxNode exprRoot,
            SourceScope scope,
            List<SourceSlot> sources,
            List<BoundSubquery> subqueries,
            ISqlDatabase database,
            ExpressionHostContext? hostContext)
        {
            var dummySyntax = new SelectSyntax("");
            using var dummyBound = new BoundSelect(dummySyntax, database.Context, [], ownsSyntax: false, hostContext);
            dummyBound.SourceList.AddRange(sources);
            dummyBound.Subqueries.AddRange(subqueries);
            try
            {
                var binder = new Binder(dummyBound, dummySyntax, database) { _scope = scope };
                StaticTypeResult st = binder.StaticTypeOf(exprRoot, null);
                // Only commit a static DAO Field.Type when InnerMatchesDao is true so mixed-arm IIf/Switch/Choose,
                // CVar, and nested DLookup expressions evaluate per row without false-positive static rejections.
                return st.InnerMatchesDao ? st.FieldType : null;
            }
            finally
            {
                dummyBound.Subqueries.Clear();
            }
        }

        public SqlFailure? Run()
        {
            if (Sources(allowMixedFrom: true) is { } sourceFailure)
            {
                return sourceFailure;
            }
            var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (SelectItem item in syntax.Items)
            {
                if (item.Alias is { } a)
                {
                    aliases.Add(a);
                }
            }
            _scope = new SourceScope(bound.SourceList, aliases, bound.ParameterList, syntax.Source, outerChain, BindEmbeddedSubquery, TryBindComplexProperty, bound.ComplexExpansionList, BindEmbeddedSubquery);
            // Unqualified uses bind to a declared parameter before same-named source columns (SourceScope.Substitute),
            // while qualified names (e.g. TG.R) still bind to the table column (SourceScope.Resolve):
            // evidence/r-q77-lab-ready-gate/sql-replace-default-dt2-forms-and-guid-where (c92cc58be8.a1 calls 173-180).
            if (bound.Tree is { } tree)
            {
                if (JoinChecks(tree) is { } joinFailure)
                {
                    return joinFailure;
                }
                if (ValidateMvfJoinTree(tree) is { } mvfTreeFailure)
                {
                    return mvfTreeFailure;
                }
            }
            bool grouped = syntax.IsCrosstab || syntax.GroupBy.Count > 0 || Expressions().Any(f => Walk(f.Syntax.Root!).Any(n => AggregateOf(n) is not null));
            if (syntax.Where is { } where)
            {
                if (Walk(where.Syntax.Root!).Any(n => AggregateOf(n) is not null))
                {
                    // r-sql-13b/group-aggregate-placement call 5: SELECT g FROM GA WHERE Sum(v) > 5 GROUP BY g -> 3096.
                    return SqlFailure.Ace(SqlPhase.Bind, 3096, $"Cannot have aggregate function in WHERE clause ({CompactExpressionQuote(where.Text(syntax.Source).Trim())}).");
                }
                _scope.InWhere = true;
                // evidence/r-q77-lab-ready-gate/compactor-complex-self-fk-insert-select-and-group-expr (354891b4ce.a1 call 216):
                // WHERE cannot reference a SELECT-list alias; ACE treats it as an unbound parameter (3061).
                _scope.TreatAliasesAsParameters = true;
                if (allowCorrelatedExistsTop
                    && _bindContext.RecursionDepth == 0
                    && outerChain is null
                    && !isUnionArm
                    && syntax.IntoTarget is null
                    && !syntax.IsCrosstab
                    && !grouped
                    && syntax.Top is null
                    && syntax.Predicate == SelectPredicate.All
                    && bound.Tree is null
                    && bound.SourceList.Count == 1
                    && bound.SourceList[0].Subquery is null)
                {
                    SyntaxNode whereRoot = where.Syntax.Root!;
                    if (whereRoot.Kind == SyntaxKind.Exists)
                    {
                        _topLevelWhereExists = (whereRoot, CorrelatedExistsTopPlacement.TopLevelWherePositive);
                    }
                    else if (whereRoot is { Kind: SyntaxKind.Unary, Operation: ScalarOperation.Not, Left: { Kind: SyntaxKind.Exists } negatedExists })
                    {
                        _topLevelWhereExists = (negatedExists, CorrelatedExistsTopPlacement.TopLevelWhereNegated);
                    }
                }
                SqlFailure? wf;
                try
                {
                    wf = Program(where, _scope, out BoundExpression? w);
                    if (wf is null)
                    {
                        bound.SetWhere(w!);
                    }
                }
                finally
                {
                    _topLevelWhereExists = null;
                    _scope.TreatAliasesAsParameters = false;
                    _scope.InWhere = false;
                }
                if (wf is not null)
                {
                    return _deferredSystemTableFailure is not null && wf.Number != 3112
                        ? _deferredSystemTableFailure
                        : wf;
                }
            }
            if (_deferredSystemTableFailure is not null)
            {
                return _deferredSystemTableFailure;
            }
            ClassifyTwoTable();
            ClassifySingleTableWhere();
            if (Aliases(grouped) is { } aliasFailure)
            {
                return aliasFailure;
            }
            SqlFailure? failure = syntax.IsCrosstab
                ? BindCrosstab()
                : grouped ? BindGrouped() : BindPlain();
            if (failure is not null)
            {
                return failure;
            }
            if (bound.ComplexExpansionList.Count > 0
                && bound.Subqueries.Any(static s => s.Kind == SubqueryKind.Exists && s.OuterBindings.Count > 0 && s.Plan.Top is not null))
            {
                return Open("NotModelled.CorrelatedExistsTop", "correlated EXISTS with TOP in a SELECT projecting complex/MVF properties (not recorded in r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb)");
            }
            if (bound.HasMvfInnerJoin)
            {
                foreach (SelectItem item in syntax.Items)
                {
                    if (!item.Star
                        && item.Alias is null
                        && item.Expression?.Syntax.Root is { Kind: SyntaxKind.Name, Text: { } itemName }
                        && !itemName.Contains('.'))
                    {
                        return Open("NotModelled.MvfInnerJoinUnqualifiedOutput", $"unqualified output column '{itemName}' in an MVF .Value INNER JOIN is not recorded in evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb");
                    }
                }
            }
            if (bound.ColumnList.Count > 255)
            {
                // qualified.md R-SQL-1 SQL-B: 255 output columns open, 256 fail 3190.
                return SqlFailure.Ace(SqlPhase.Bind, 3190, "Too many fields defined.");
            }
            if (bound.ShadowedAlias is { } shadowed && !bound.ColumnList.Any(static c => c.FoldsAtOpen))
            {
                return Open("NotModelled.AliasShadowsColumn", $"alias '{shadowed}' is also a field name and is referenced in the statement");
            }
            if (Collisions() is { } collision)
            {
                return collision;
            }
            if (syntax.Predicate == SelectPredicate.Distinct && Distinct() is { } distinctFailure)
            {
                return distinctFailure;
            }
            if (bound.SourceList.Any(s => s.Subquery?.HasForeignParameterMarker == true || s.Subquery?.HasQuestionParameterMarker == true)
                || bound.Subqueries.Any(q => q.Plan.HasForeignParameterMarker || q.Plan.HasQuestionParameterMarker))
            {
                return Open("NotModelled.ParameterMarker", "foreign parameter marker (@/:/?) inside a derived table or subquery is not recorded");
            }
            if (_scope.ForeignParameterMarkerCount > 1)
            {
                return Open("NotModelled.ParameterMarker", "multiple foreign parameter markers (@/:) in one SELECT (not recorded)");
            }
            if (_scope.ForeignParameterMarkerCount == 1)
            {
                if (bound.ParameterList.Count > 1 || syntax.Parameters.Count > 0 || outerChain is not null || bound.IsCrosstab)
                {
                    return Open("NotModelled.ParameterMarker", "foreign parameter marker (@/:) combined with other parameters, subqueries, or crosstab is not recorded");
                }
                bound.HasForeignParameterMarker = true;
            }
            if (_scope.QuestionParameterMarkerCount > 0)
            {
                if (outerChain is not null || bound.IsCrosstab)
                {
                    return Open("NotModelled.ParameterMarker", "positional parameter marker (?) inside a subquery or crosstab is not recorded");
                }
                bound.HasQuestionParameterMarker = true;
                if (_scope.HasNonWhereQuestionParameterMarker)
                {
                    bound.HasNonWhereQuestionParameterMarker = true;
                }
            }
            return null;
        }

        public SqlFailure? RunFromOnly()
        {
            if (Sources(allowMixedFrom: false) is { } sourceFailure)
            {
                return sourceFailure;
            }
            _scope = new SourceScope(bound.SourceList, [], bound.ParameterList, syntax.Source, outerChain, BindEmbeddedSubquery, TryBindComplexProperty, bound.ComplexExpansionList, BindEmbeddedSubquery);
            if (bound.Tree is { } tree)
            {
                if (JoinChecks(tree) is { } joinFailure)
                {
                    return joinFailure;
                }
                if (ValidateMvfJoinTree(tree) is { } mvfTreeFailure)
                {
                    return mvfTreeFailure;
                }
            }
            if (_deferredSystemTableFailure is not null)
            {
                return _deferredSystemTableFailure;
            }
            // Joined UPDATE/DELETE carries its WHERE on ActionSyntax.Where (so syntax.Where is null here) and runs
            // on ResultKind.Snapshot; ClassifyTwoTable enables ProduceTwoTable order and R-SORT-3 collision checks.
            ClassifyTwoTable();
            return null;
        }

        /// <summary>
        /// The aliases (qualified.md "refusals of a SELECT's output"): a repeated alias is 3062, an alias with '!' 3125, in
        /// list order; other punctuation in an alias is not decided.
        /// </summary>
        private SqlFailure? Aliases(bool grouped)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var shadowedAliasesSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int itemIdx = 0; itemIdx < syntax.Items.Count; itemIdx++)
            {
                SelectItem item = syntax.Items[itemIdx];
                if (item.Alias is not { } alias)
                {
                    continue;
                }
                if (alias.Contains('!'))
                {
                    return SqlFailure.Ace(SqlPhase.Bind, 3125, $"'{alias}' is not a valid name. Make sure that it does not include invalid characters or punctuation and that it is not too long.");
                }
                if (alias.IndexOfAny(['.', '`', '[', ']']) >= 0 || alias.StartsWith(' ') || alias.Any(char.IsControl))
                {
                    return Open("NotModelled.AliasName", $"alias '{alias}': whether ACE takes this punctuation is not recorded");
                }
                if (!seen.Add(alias))
                {
                    return SqlFailure.Ace(SqlPhase.Bind, 3062, $"Duplicate output alias '{alias}'.");
                }
                // r-sql-1/order-nulls-text (#66: SELECT id AS t, t AS x FROM S ORDER BY t): in a plain single-table
                // non-DISTINCT (non-grouped, non-MakeTable, non-INSERT-SELECT) query, a later bare aliased SELECT item
                // referencing an earlier bare-column (non-parameter, non-chained) shadowing alias resolves to that
                // earlier column (x binds to S.id while ORDER BY t still binds to S.t); undeclared-parameter targets,
                // multi-hop chains, compound expressions, unaliased items, forward refs, WHERE/GROUP BY/HAVING stay refused.
                bool plainBareAlias = !grouped && !allowDuplicateOutputNames && !allowRepeatedSingleSourceColumn
                    && syntax.Predicate != SelectPredicate.Distinct
                    && bound.SourceList.Count == 1
                    && item.Expression?.Syntax.Root is { Kind: SyntaxKind.Name, Text: { } srcName }
                    && _scope.Slot(srcName) is not null
                    && !_scope.IsDeclaredParameter(srcName)
                    && !shadowedAliasesSeen.Contains(srcName);
                if (_scope.Slot(alias) is not null)
                {
                    shadowedAliasesSeen.Add(alias);
                }
                if (_scope.Slot(alias) is not null && AllExpressions().Any(f => !ReferenceEquals(f, item.Expression)
                    && !syntax.OrderBy.Any(o => ReferenceEquals(o.Expression, f))
                    && !(!grouped && !syntax.IsCrosstab && !isActionSelect && !allowDuplicateOutputNames && !allowRepeatedSingleSourceColumn && syntax.Predicate == SelectPredicate.All && syntax.Top is null && syntax.IntoTarget is null && outerChain is null && _bindContext.RecursionDepth == 0 && bound.SourceList.Count == 1 && bound.SourceList[0].Subquery is null && ReferenceEquals(syntax.Where, f))
                    && !(allowDuplicateOutputNames && syntax.Items.Any(other => ReferenceEquals(other.Expression, f) && other.Alias is null && other.Expression?.Syntax.Root is { Kind: SyntaxKind.Name, Text: { } bare } && string.Equals(bare, alias, StringComparison.OrdinalIgnoreCase)))
                    && !(plainBareAlias && IsLaterBareAliasedSelectItem(f, itemIdx, alias))
                    && Walk(f.Syntax.Root!).Any(n => n.Kind == SyntaxKind.Name && string.Equals(n.Text, alias, StringComparison.OrdinalIgnoreCase))))
                {
                    // r-sql-1/order-nulls-text: in SELECT id AS t, t AS x FROM S the second t is the alias (x is id), where
                    // a field t exists; which non-ORDER-BY/WHERE clauses take the alias over the field is not recorded.
                    // In ORDER BY, r-sql-13b/order-expression-forms #125/#135 (SELECT id AS g FROM GA ORDER BY g, id / GA.g, id)
                    // proves a name matching a base column resolves to the table column, not the shadowing alias.
                    // In WHERE on a plain single-table SELECT / UNION arm, evidence/r-q76-lab-ready-gate/union-null-param-and-insert-note-coercion
                    // (b14a7ad016.a1 calls 24-28: SELECT 1 AS Id, Null AS Tag FROM T WHERE ID = 1 UNION ALL ...) and
                    // evidence/r-q77-lab-ready-gate/compactor-complex-self-fk-insert-select-and-group-expr (354891b4ce.a1 call 216)
                    // prove WHERE binds strictly to the base table column rather than the shadowing SELECT alias.
                    // Defer the NotModelled.AliasShadowsColumn refusal until after expression binding and open-time constant
                    // folding (r-expr-1b/info-stored-null-handling #11, r-q-wire/obs-engine-versus-expression-errors #24).
                    bound.ShadowedAlias ??= alias;
                }
                if (item.Expression is { } e && Walk(e.Syntax.Root!).Any(n => n.Kind == SyntaxKind.Name && string.Equals(n.Text, alias, StringComparison.OrdinalIgnoreCase)))
                {
                    // r-expr-1/b-integer-conversion: CByte(D) AS d is 3103.
                    return SqlFailure.Ace(SqlPhase.Bind, 3103, $"Circular reference caused by alias '{alias}' in query definition's SELECT list.");
                }
            }
            // r-sql-13b/order-position-forms #105: SELECT id AS v, v AS id FROM GA ORDER BY 1 -> 3103 for alias 'v'.
            // Detect multi-step alias reference cycles in SELECT list order.
            var aliasMap = new Dictionary<string, SyntaxNode>(StringComparer.OrdinalIgnoreCase);
            foreach (SelectItem item in syntax.Items)
            {
                if (item.Alias is { } a && item.Expression?.Syntax.Root is { } r)
                {
                    aliasMap[a] = r;
                }
            }
            if (aliasMap.Count >= 2)
            {
                foreach (SelectItem item in syntax.Items)
                {
                    if (item.Alias is not { } startAlias)
                    {
                        continue;
                    }
                    var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var stack = new Stack<string>();
                    stack.Push(startAlias);
                    while (stack.Count > 0)
                    {
                        string cur = stack.Pop();
                        if (!aliasMap.TryGetValue(cur, out SyntaxNode? exprRoot))
                        {
                            continue;
                        }
                        foreach (SyntaxNode n in Walk(exprRoot))
                        {
                            if (n.Kind == SyntaxKind.Name && n.Text is { } dep && aliasMap.ContainsKey(dep))
                            {
                                if (string.Equals(dep, startAlias, StringComparison.OrdinalIgnoreCase))
                                {
                                    return SqlFailure.Ace(SqlPhase.Bind, 3103, $"Circular reference caused by alias '{startAlias}' in query definition's SELECT list.");
                                }
                                if (visited.Add(dep))
                                {
                                    stack.Push(dep);
                                }
                            }
                        }
                    }
                }
            }
            return null;
        }

        /// <summary>
        /// Output names that collide. Two or more unaliased field columns of one name from different sources — whether
        /// written qualified (<c>SELECT a.id, b.id</c>, r-sql-1/b-output-names) or expanded by <c>*</c> / <c>s.*</c>
        /// (<c>SELECT * FROM PA INNER JOIN CH …</c>, r-def-cursor-dao/join-field-names-and-lookup) — are named <c>q.f</c>;
        /// inside <c>INSERT INTO T (c1, c2, ...) SELECT ...</c>, repeating an unqualified unaliased base column of a single
        /// non-subquery source table is allowed (evidence/r-q27-autonumber-txn/ins-clean-two-pages, ins-dup-fail-two-pages:
        /// <c>SELECT K, P, P, P, P</c>); other collisions rename by a rule not identified (<c>R.lid, R.lid</c> gives
        /// "Expr1001", "lid"; an alias equal to another column's name renames that column, r-expr-1/b-floating-fidelity).
        /// </summary>
        private static int? BareSourceOf(ResultColumn c)
        {
            if (c.Program.BareField is { } bf)
            {
                return bf.Source;
            }
            if (c.Program.BareSlot is int ds && ds >= DerivedSlot0 && ds < ComplexSlot0)
            {
                return DecodeDerivedSlot(ds).SourceIndex;
            }
            return null;
        }

        private SqlFailure? Collisions()
        {
            if (allowDuplicateOutputNames && bound.SourceList.Count == 1)
            {
                return null;
            }
            foreach (IGrouping<string, ResultColumn> same in bound.ColumnList.GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            {
                List<ResultColumn> group = [.. same];
                if (allowRepeatedSingleSourceColumn
                    && bound.SourceList.Count == 1
                    && bound.SourceList[0].Subquery is null
                    && group.All(c => c.Program.BareField is { Source: 0 }
                        && c.Root is { Kind: SyntaxKind.Name, Text: { } nameText }
                        && !nameText.Contains('.')
                        && !syntax.Items.Any(i => i.Alias is not null && ReferenceEquals(i.Expression?.Syntax.Root, c.Root))))
                {
                    continue;
                }
                bool unaliasedQualifiedOrStar = group.All(c => BareSourceOf(c) is int srcIdx
                    && (c.Root is null
                        ? bound.SourceList[srcIdx].ScopeName.Length > 0
                        : (c.Root is { Kind: SyntaxKind.Name, Text: { } t } && t.Contains('.')
                            && !syntax.Items.Any(i => i.Alias is { } a && ReferenceEquals(i.Expression?.Syntax.Root, c.Root)))));
                if (unaliasedQualifiedOrStar && group.Select(BareSourceOf).Distinct().Count() == group.Count)
                {
                    foreach (ResultColumn c in group)
                    {
                        int at = bound.ColumnList.IndexOf(c);
                        string qualifiedName = c.Root is null
                            ? $"{bound.SourceList[BareSourceOf(c)!.Value].ScopeName}.{c.Name}"
                            : c.Root.Text!;
                        ResultColumn qualified = Renamed(c, qualifiedName);
                        qualified.IsCollisionDisambiguated = true;
                        bound.ColumnList[at] = qualified;
                    }
                    continue;
                }
                if (!allowRepeatedSingleSourceColumn
                    && group.Count == 2
                    && BareSourceOf(group[0]) is int s0
                    && BareSourceOf(group[1]) is int s1
                    && s0 == s1
                    && group[0].Root is { Kind: SyntaxKind.Name }
                    && group[1].Root is { Kind: SyntaxKind.Name }
                    && !syntax.Items.Any(i => i.Alias is not null && (ReferenceEquals(i.Expression?.Syntax.Root, group[0].Root) || ReferenceEquals(i.Expression?.Syntax.Root, group[1].Root))))
                {
                    // r-sql-1/b-output-names #26 (SELECT L.*, R.lid, R.lid -> "Expr1001", "lid") and
                    // r-sql-13b/sub-derived-table-forms #85 (SELECT a, a FROM JA -> "Expr1000", "a"):
                    // an unaliased same-source duplicate pair renames the first to Expr{1000 + itemIndex} and keeps the second.
                    int itemIndex = syntax.Items.FindIndex(i => i.Alias is null && ReferenceEquals(i.Expression?.Syntax.Root, group[0].Root));
                    if (itemIndex >= 0)
                    {
                        string renamed = $"Expr{1000 + itemIndex}";
                        if (!bound.ColumnList.Any(c => string.Equals(c.Name, renamed, StringComparison.OrdinalIgnoreCase)))
                        {
                            int at = bound.ColumnList.IndexOf(group[0]);
                            bound.ColumnList[at] = Renamed(group[0], renamed);
                            continue;
                        }
                    }
                }
                return Open("NotModelled.DuplicateOutputName", $"two output columns named '{same.Key}' (ACE renames one by a rule not identified)");
            }
            return null;
        }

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
                if (c.Root is not null && IsThreeWayMixedIIf(c.Root))
                {
                    // evidence/r-q108-ready-gate/sql-aggregates-mixed-order-and-subquery-types-accdb-mdb (3ea204a5af.a1
                    // calls 1349 ACCDB & 2438 MDB): SELECT DISTINCT over 3-way nested IIf (Long + Text + Date) fails 3464.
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
                    BoundExpression ordProg = bound.Order[orderIndex].Program;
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

        /// <summary>Every expression of the arm: the select items, WHERE, GROUP BY, HAVING and ORDER BY.</summary>
        private IEnumerable<Fragment> AllExpressions()
        {
            foreach (Fragment f in Expressions())
            {
                yield return f;
            }
            if (syntax.Where is { } w)
            {
                yield return w;
            }
            foreach (Fragment g in syntax.GroupBy)
            {
                yield return g;
            }
        }

        private IEnumerable<Fragment> Expressions()
        {
            foreach (SelectItem item in syntax.Items)
            {
                if (item.Expression is { } e)
                {
                    yield return e;
                }
            }
            if (syntax.Having is { } h)
            {
                yield return h;
            }
            foreach (OrderItem o in syntax.OrderBy)
            {
                yield return o.Expression;
            }
        }

        /// <summary>
        /// The FROM list (II-11 §2: each occurrence its own slot, in textual order): one table, a join tree, or a comma
        /// list of tables. A comma list with a JOIN in it and more than 32 sources (r-fix-expr-sql/join-limit-comma-tables:
        /// 33 fail 3360) are named.
        /// </summary>
        private SqlFailure? Sources(bool allowMixedFrom)
        {
            if (syntax.From.Count > 1 && syntax.From.Any(static s => s is JoinSource))
            {
                // evidence/r-q81-ready-gate/mixed-from-join-and-comma-accdb (356242f726.a1):
                // SELECT only, with a single flat 2-table JoinSource plus comma-separated NamedSource(s):
                // calls 26, 30, 37 admit INNER JOIN; calls 34, 35, 36 refuse LEFT JOIN with DAO 3296 ("JOIN expression not supported.").
                if (!allowMixedFrom)
                {
                    return Open("NotModelled.MixedFrom", "a comma list with a JOIN in UPDATE/DELETE (only SELECT is recorded in evidence/r-q81-ready-gate/mixed-from-join-and-comma-accdb)");
                }
                JoinSource? singleFlatJoin = null;
                foreach (SourceSyntax item in syntax.From)
                {
                    if (item is JoinSource j)
                    {
                        if (singleFlatJoin is not null || j.Left is not NamedSource || j.Right is not NamedSource)
                        {
                            return Open("NotModelled.MixedFrom", "nested or multiple JOINs in a comma list (only a single flat 2-table JOIN mixed with comma tables is recorded in evidence/r-q81-ready-gate/mixed-from-join-and-comma-accdb)");
                        }
                        singleFlatJoin = j;
                    }
                    else if (item is not NamedSource)
                    {
                        return Open("NotModelled.MixedFrom", "a comma list combining a JOIN with a non-table source (only named tables are recorded in evidence/r-q81-ready-gate/mixed-from-join-and-comma-accdb)");
                    }
                }
                if (singleFlatJoin!.Kind == JoinKind.Left)
                {
                    return SqlFailure.Ace(SqlPhase.Bind, 3296, "JOIN expression not supported.");
                }
                if (singleFlatJoin.Kind == JoinKind.Right)
                {
                    return Open("NotModelled.MixedFrom", "a comma list with a RIGHT JOIN in it (only INNER JOIN and LEFT JOIN mixed with comma cross-join are recorded in evidence/r-q81-ready-gate/mixed-from-join-and-comma-accdb)");
                }
            }
            var items = new List<SourceNode>();
            foreach (SourceSyntax s in syntax.From)
            {
                if (Tree(s, out SourceNode? node) is { } f)
                {
                    return f;
                }
                items.Add(node!);
            }
            // evidence/r-q75-lab-ready-gate/maketable-computed-join-aggs-and-derived-join-accdb (f3a72f48de.a1 calls 61-66),
            // evidence/r-q106-ready-gate/sql-derived-tables-and-action-subqueries-accdb-mdb (a3cf534d2f.a1 calls 28-68, 133-152):
            // admit explicit JOIN trees and aliased comma-FROM lists containing derived subqueries; unaliased derived
            // tables in multi-source comma FROM stay refused by name.
            if (bound.SourceList.Count > 1
                && syntax.From.Count > 1
                && bound.SourceList.Any(static s => s.Subquery is not null && s.ScopeName.Length == 0))
            {
                return Open("NotModelled.Subquery", "an unaliased derived table combined with another FROM source");
            }
            if (bound.SourceList.Count > 32)
            {
                // r-fix-expr-sql/join-limit-comma-tables calls 18 (33), 29 (34), 40 (50): > 32 comma-joined tables fail 3360.
                if (items.Count > 1 && items.All(static i => i is TableNode))
                {
                    return SqlFailure.Ace(SqlPhase.Bind, 3360, "Query is too complex.");
                }
                return Open("NotModelled.SourceCount", $"{bound.SourceList.Count} sources (32 comma-joined tables open, >32 comma-joined fail 3360)");
            }
            if (items is [JoinNode rootJoin]
                && bound.SourceList.Count == 32
                && bound.SourceList.All(static s => s.Subquery is null)
                && IsLeftDeepInnerJoinChain(rootJoin))
            {
                // r-fix-expr-sql/join-limit-nest-32 call 7: 32 left-nested base-table INNER JOINs (31 joins, 30 parens) fail 3072 "Invalid argument to function."
                return SqlFailure.Ace(SqlPhase.Bind, 3072, "Invalid argument to function.");
            }
            foreach (IGrouping<string, SourceSlot> same in bound.SourceList.Where(s => s.ScopeName.Length > 0).GroupBy(s => s.ScopeName, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            {
                // r-sql-13b/join-cross-forms: FROM CX, CX is 3074;
                // r-def-expr-sql/sql-join-syntax-forms (0de19f645c.a1 call 210): duplicate alias in a JOIN fails 3135;
                // unaliased repeated tables in a JOIN stay NotModelled.RepeatedSource.
                return items.Count > 1 && items.All(i => i is TableNode)
                    ? SqlFailure.Ace(SqlPhase.Bind, 3074, $"Cannot repeat table name '{same.First().ScopeName}' in FROM clause.")
                    : items is [JoinNode] && same.Any(static s => s.HasAlias)
                        ? SqlFailure.Ace(SqlPhase.Bind, 3135, "Syntax error in JOIN operation.")
                        : Open("NotModelled.RepeatedSource", $"'{same.Key}' twice in a join");
            }
            if (bound.SourceList.Count > 1)
            {
                bound.SetTree(items is [SourceNode only] ? only : new CrossNode(items));
            }
            return null;
        }

        private static bool IsLeftDeepInnerJoinChain(SourceNode node) => node switch
        {
            JoinNode j => j.Kind == JoinKind.Inner
                && j.Right is TableNode
                && (j.Left is TableNode || (j.Left is JoinNode leftJoin && IsLeftDeepInnerJoinChain(leftJoin))),
            _ => false,
        };

        private SqlFailure? Tree(SourceSyntax source, out SourceNode? node)
        {
            node = null;
            switch (source)
            {
                case NamedSource named:
                    if (named.ExternalConnect is { } externalConnect)
                    {
                        if (externalConnect.StartsWith("ODBC;", StringComparison.OrdinalIgnoreCase))
                        {
                            // r-dao-1-err-1/err-dao-order, r-q66-ready-gate/create-props-rich-and-parameter-values-accdb call 124:
                            // SELECT * FROM [ODBC;DSN=...;].T fails 3146 ("ODBC--call failed.").
                            return SqlFailure.Ace(SqlPhase.Bind, 3146, "ODBC--call failed.");
                        }
                        return Open("NotModelled.ExternalSource", $"FROM [{externalConnect}].{named.Name}");
                    }
                    if (database.Table(named.Name) is not { } table)
                    {
                        if (database.IsQuery(named.Name))
                        {
                            if (_bindContext.AllowViewExpansion && database.SavedSelectSql(named.Name) is { } viewSql)
                            {
                                // r-cat-1/nested-querydef, r-cat-1b/rename-query-dependent-query: allow multi-hop saved query
                                // expansion with cycle protection and propagate parse/bind errors (e.g. 3078 / 3061) instead of
                                // collapsing them into NotModelled.QuerySource.
                                HashSet<string> activeViews = _bindContext.ExpandingViews ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                if (!activeViews.Add(named.Name))
                                {
                                    return Open("NotModelled.QuerySource", $"recursive saved query cycle through '{named.Name}'");
                                }
                                try
                                {
                                    SelectSyntax? viewSyntax = SqlParser.Parse(viewSql, out SqlFailure? viewParseFailure);
                                    if (viewSyntax is null)
                                    {
                                        return viewParseFailure!;
                                    }
                                    if (!viewSyntax.WithOwnerAccess)
                                    {
                                        BoundSelect? viewInner = Bind(viewSyntax, database, ownsSyntax: true, parameters: [], out SqlFailure? viewBindFail, ansi92Like: _context.Ansi92Like, hostContext: _hostContext, bindContext: _bindContext.Nested(allowViewExpansion: true, expandingViews: activeViews));
                                        if (viewBindFail is null && viewInner is not null && viewInner.ParameterList.Count == 0)
                                        {
                                            int viewIndex = bound.SourceList.Count;
                                            bound.SourceList.Add(new SourceSlot(viewIndex, named.ScopeName, viewInner) { SavedQueryName = named.Name, HasAlias = named.Alias is not null });
                                            node = new TableNode(viewIndex);
                                            return null;
                                        }
                                        viewInner?.Dispose();
                                        if (viewInner is null)
                                        {
                                            viewSyntax.Dispose();
                                        }
                                        if (viewBindFail is not null)
                                        {
                                            return viewBindFail;
                                        }
                                    }
                                    else
                                    {
                                        viewSyntax.Dispose();
                                    }
                                }
                                finally
                                {
                                    activeViews.Remove(named.Name);
                                }
                            }
                            return Open("NotModelled.QuerySource", $"saved query {named.Name} as a source (W-07/saved-definition reads it)");
                        }
                        if (database.TryResolveLinkedTableFailure(named.Name) is { } linkedFailure)
                        {
                            return linkedFailure;
                        }
                        return SqlFailure.Ace(SqlPhase.Bind, 3078, SqlMessages.NoInputTable(named.Name));
                    }
                    if (database.IsSystemTable(named.Name, table))
                    {
                        // qualified.md R-CAT-1, r-cat-1/catalog-accdb, r-cat-1/catalog-mdb, r-cat-1b/rel-msys-rows, r-cat-1/order-variants #60-#63:
                        // SELECT on a system table fails 3112 under default Admin, deferred until WHERE subqueries bind so subquery 3112 wins.
                        _deferredSystemTableFailure ??= SqlFailure.Ace(SqlPhase.Bind, 3112, SqlMessages.NoReadPermission(named.Name));
                    }
                    int index = bound.SourceList.Count;
                    bound.SourceList.Add(new SourceSlot(index, named.ScopeName, named.Name, table) { HasAlias = named.Alias is not null });
                    node = new TableNode(index);
                    return null;
                case SubquerySource sub:
                    // r-sql-13b/params-positions (calls 245..265): propagate the outer query's parameter list into
                    // derived tables so declared (and implicit) outer parameters resolve inside FROM (...).
                    BoundSelect? inner = Bind(sub.Query, database, ownsSyntax: false, parameters: bound.ParameterList, out SqlFailure? subFailure, ansi92Like: _context.Ansi92Like, hostContext: _hostContext, bindContext: _bindContext.Nested());
                    if (subFailure is not null)
                    {
                        return subFailure;
                    }
                    if (inner!.ParametersFailure is { } subParamFailure)
                    {
                        bound.ParametersFailure ??= subParamFailure;
                    }
                    int subIndex = bound.SourceList.Count;
                    bound.SourceList.Add(new SourceSlot(subIndex, sub.ScopeName, inner));
                    node = new TableNode(subIndex);
                    return null;
                case JoinSource join:
                    if (Tree(join.Left, out SourceNode? left) is { } lf)
                    {
                        return lf;
                    }
                    if (Tree(join.Right, out SourceNode? right) is { } rf)
                    {
                        return rf;
                    }
                    node = new JoinNode(join.Kind, left!, right!, join.On);
                    return null;
                default:
                    return Open("NotModelled.Source", source.GetType().Name);
            }
        }

        /// <summary>
        /// The joins' admission (qualified.md R-SQL-1 SQL-J and SQL-B, rules with their records at each check), then their
        /// ON programs. Left and right joins in one tree, an inner join deeper than a direct operand of an outer join, and
        /// an inner join over a nested outer join that is not its direct operand are not recorded and named.
        /// </summary>
        private SqlFailure? JoinChecks(SourceNode node)
        {
            switch (node)
            {
                case CrossNode cross:
                    foreach (SourceNode item in cross.Items)
                    {
                        if (JoinChecks(item) is { } f)
                        {
                            return f;
                        }
                    }
                    return null;
                case JoinNode join:
                    if (JoinChecks(join.Left) is { } lf)
                    {
                        return lf;
                    }
                    if (JoinChecks(join.Right) is { } rf)
                    {
                        return rf;
                    }
                    return Join(join);
                default:
                    return null;
            }
        }

        /// <summary>
        /// Classify a two-table join for ACE's row-order rules (qualified.md R-SQL-1 SQL-J, PAR-ORDER): a comma cross join
        /// with no join predicate in WHERE, an equality join (INNER JOIN ... ON a = b or comma list with WHERE a = b), or an
        /// outer equality join (LEFT / RIGHT JOIN ... ON a = b). Three or more tables, non-equality ON, and other forms stay
        /// unclassified (null).
        /// </summary>
        private void ClassifyTwoTable()
        {
            if (bound.SourceList.Count == 3
                && bound.ComplexExpansionList.Count == 0
                && bound.Tree is CrossNode { Items: [TableNode { Slots: [0] }, TableNode { Slots: [1] }, TableNode { Slots: [2] }] }
                && bound.SourceList[0].Subquery is null
                && bound.SourceList[1].Subquery is null
                && bound.SourceList[2].Subquery is null
                && bound.SourceList[0].Table.FirstPage == bound.SourceList[1].Table.FirstPage
                && bound.SourceList[0].Table.FirstPage == bound.SourceList[2].Table.FirstPage
                && string.Equals(bound.SourceList[0].TableName, bound.SourceList[1].TableName, StringComparison.OrdinalIgnoreCase)
                && string.Equals(bound.SourceList[0].TableName, bound.SourceList[2].TableName, StringComparison.OrdinalIgnoreCase))
            {
                // evidence/r-txn-1/create-a-accdb (5e9fb1e569.a1 call 44; frozen r-txn-1-a-accdb.accdb) and
                // evidence/r-txn-1/create-a-mdb (3cf7c395f4.a1 call 44; frozen r-txn-1-a-mdb.mdb):
                // WHERE-less 3-way self-comma-join INSERT ... SELECT over a single-page (<= 10 rows) base table with a
                // single ascending non-IgnoreNulls Long PK iterates right-to-left (slot 2 outer, slot 1 middle, slot 0 inner).
                if ((syntax.Where is null && IsRecordedThreeWaySelfCrossPkTable(bound.SourceList[0].Table))
                    || (syntax.Where is { Syntax.Root: { } threeWayWhere } && IsRecordedThreeWaySelfCrossWhere(threeWayWhere)))
                {
                    bound.SetThreeWaySelfCrossWhere();
                    return;
                }
            }
            if (bound.SourceList.Count != 2
                || bound.Tree is null
                || bound.ComplexExpansionList.Count > 0
                || bound.SourceList[0].Subquery is not null
                || bound.SourceList[1].Subquery is not null)
            {
                return;
            }
            if (bound.Tree is JoinNode { Left: TableNode { Slots: [0] }, Right: TableNode { Slots: [1] } } join)
            {
                if (!TryTwoTableEquality(join.OnSyntax.Syntax.Root!, out ColumnDescriptor? leftKey, out ColumnDescriptor? rightKey))
                {
                    if (join.Kind == JoinKind.Inner
                        && syntax.Where is { Syntax.Root: { } selfWhere }
                        && bound.SourceList[0].Table.FirstPage == bound.SourceList[1].Table.FirstPage
                        && string.Equals(bound.SourceList[0].TableName, bound.SourceList[1].TableName, StringComparison.OrdinalIgnoreCase)
                        && IsRecordedSelfJoinPkPlusOneWhere(selfWhere, bound.SourceList[0].Table))
                    {
                        bound.SetSelfJoinPkPlusOneWhere();
                    }
                    return;
                }
                TwoTableJoinForm form = join.Kind switch
                {
                    JoinKind.Left => TwoTableJoinForm.LeftEquality,
                    JoinKind.Right => TwoTableJoinForm.RightEquality,
                    _ => TwoTableJoinForm.InnerEquality,
                };
                FindLeadingIndex(bound.SourceList[0].Table, leftKey!, out PhysicalIndex? leftIndex, out bool ambiguousLeft);
                FindLeadingIndex(bound.SourceList[1].Table, rightKey!, out PhysicalIndex? rightIndex, out bool ambiguousRight);
                AnalyzeWhere(syntax.Where, out bool touchesBoth, out bool touchesIndexed);
                bound.SetTwoTable(new TwoTableJoin(form, leftKey, rightKey, leftIndex, rightIndex, ambiguousLeft, ambiguousRight, touchesBoth || touchesIndexed, HasExtraWhere: syntax.Where is not null, IsCommaJoin: false));
                return;
            }
            if (bound.Tree is CrossNode { Items: [TableNode { Slots: [0] }, TableNode { Slots: [1] }] })
            {
                if (syntax.Where is { } where && TryTwoTableEquality(where.Syntax.Root!, out ColumnDescriptor? leftKey, out ColumnDescriptor? rightKey))
                {
                    FindLeadingIndex(bound.SourceList[0].Table, leftKey!, out PhysicalIndex? leftIndex, out bool ambiguousLeft);
                    FindLeadingIndex(bound.SourceList[1].Table, rightKey!, out PhysicalIndex? rightIndex, out bool ambiguousRight);
                    bound.SetTwoTable(new TwoTableJoin(TwoTableJoinForm.InnerEquality, leftKey, rightKey, leftIndex, rightIndex, ambiguousLeft, ambiguousRight, WhereTouchesBothOrIndexed: false, HasExtraWhere: false, IsCommaJoin: true));
                    return;
                }
                AnalyzeWhere(syntax.Where, out bool touchesBoth, out bool touchesIndexed);
                if (touchesBoth)
                {
                    if (syntax.Where is { } twoWayWhere
                        && bound.SourceList[0].Subquery is null
                        && bound.SourceList[1].Subquery is null
                        && string.Equals(bound.SourceList[0].TableName, bound.SourceList[1].TableName, StringComparison.OrdinalIgnoreCase))
                    {
                        if (IsRecordedMemoSelfJoinWhere(twoWayWhere.Syntax.Root!))
                        {
                            bound.SetMemoSelfJoinWhere();
                        }
                        else if (bound.SourceList[0].Table.FirstPage == bound.SourceList[1].Table.FirstPage
                            && IsRecordedTwoWaySelfCrossWhere(twoWayWhere.Syntax.Root!))
                        {
                            bound.SetTwoWaySelfCrossWhere();
                        }
                    }
                    return;
                }
                if (syntax.Where is { Syntax.Root: { } slot0RangeWhere }
                    && bound.SourceList[0].Subquery is null
                    && bound.SourceList[1].Subquery is null
                    && bound.SourceList[0].Table.FirstPage == bound.SourceList[1].Table.FirstPage
                    && string.Equals(bound.SourceList[0].TableName, bound.SourceList[1].TableName, StringComparison.OrdinalIgnoreCase)
                    && IsRecordedTwoWaySelfCrossSlot0PkRangeWhere(slot0RangeWhere))
                {
                    bound.SetTwoWaySelfCrossSlot0PkRangeWhere();
                }
                bound.SetTwoTable(new TwoTableJoin(TwoTableJoinForm.Cross, null, null, null, null, false, false, touchesIndexed, HasExtraWhere: syntax.Where is not null, IsCommaJoin: true));
            }
        }

        /// <summary>
        /// Recognizes <c>WHERE A.&lt;pk&gt; + 1 = B.&lt;pk&gt;</c> over a self-joined table with a single ascending
        /// non-IgnoreNulls Long PRIMARY KEY (<c>evidence/r-q2-fmt-sort/collide-expansion-ae-ligature</c>,
        /// <c>collide-expansion-decomposed-e</c>, <c>collide-expansion-ffi-ligature</c>,
        /// <c>collide-expansion-sharp-s</c>, <c>collide-expansion-sharp-s-mdb</c>).
        /// </summary>
        private bool IsRecordedSelfJoinPkPlusOneWhere(SyntaxNode root, TableDefinition table)
        {
            IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
            LogicalIndex? pkLogical = null;
            foreach (LogicalIndex li in table.LogicalIndexes)
            {
                if (li.IndexType == idxRules.PrimaryKeyType)
                {
                    pkLogical = li;
                    break;
                }
            }
            if (pkLogical is null
                || table.PhysicalOf(pkLogical) is not { Columns: [{ Ascending: true } pkCol] } pkPhys
                || pkPhys.IgnoreNulls(idxRules)
                || table.Columns.FirstOrDefault(c => c.PhysicalNumber == pkCol.PhysicalNumber) is not { TypeCode: NativeTypes.Long, CalculatedResultType: null } pkDesc)
            {
                return false;
            }
            if (root is not
                {
                    Kind: SyntaxKind.Binary,
                    Operation: ScalarOperation.Equal,
                    Left:
                    {
                        Kind: SyntaxKind.Binary,
                        Operation: ScalarOperation.Add,
                        Left: { Kind: SyntaxKind.Name, Text: { } leftName },
                        Right: { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number, Text: "1" },
                    },
                    Right: { Kind: SyntaxKind.Name, Text: { } rightName },
                })
            {
                return false;
            }
            return _scope.Resolve(leftName, out _) is { Source: 0 } lb
                && _scope.Resolve(rightName, out _) is { Source: 1 } rb
                && lb.Column.PhysicalNumber == pkDesc.PhysicalNumber
                && rb.Column.PhysicalNumber == pkDesc.PhysicalNumber;
        }

        private bool IsRecordedMemoSelfJoinWhere(SyntaxNode root)
        {
            var conjuncts = new List<SyntaxNode>();
            CollectAndConjuncts(root, conjuncts);
            bool hasCrossMemo = false;
            foreach (SyntaxNode c in conjuncts)
            {
                if (c is not { Kind: SyntaxKind.Binary, Left: { Kind: SyntaxKind.Name, Text: { } lt }, Right: { Kind: SyntaxKind.Name, Text: { } rt } })
                {
                    return false;
                }
                if (_scope.Resolve(lt, out _) is not { } lb || _scope.Resolve(rt, out _) is not { } rb || lb.Source == rb.Source)
                {
                    return false;
                }
                bool bothMemo = EffectiveType(lb.Column) == NativeTypes.Memo && EffectiveType(rb.Column) == NativeTypes.Memo;
                if (bothMemo && c.Operation is ScalarOperation.Equal or ScalarOperation.Less)
                {
                    hasCrossMemo = true;
                }
                else if (!bothMemo && c.Operation == ScalarOperation.Less)
                {
                    // Matches a.id < b.id in r-sql-13b/memo-compare-scope (#15/#25); no cross-alias equality on indexed columns.
                }
                else
                {
                    return false;
                }
            }
            return hasCrossMemo;
        }

        private bool IsRecordedTwoWaySelfCrossWhere(SyntaxNode root)
        {
            // evidence/r-q95-ready-gate/btree-split-inner-and-interior-free-allocator-accdb (9e5d6c7653.a1 calls 108, 111;
            // p1b-after-insert-allocnew pages 49, 53..57): admits a single `<` comparison against a numeric literal where the
            // left side is a +, * arithmetic expression over the single ascending non-IgnoreNulls Long PK column referencing
            // both slots 0 and 1 (`(a.N * 10 + b.N) < 20` / `< 30`). Other shapes stay refused as NotModelled.RowOrder.
            if (root is not { Kind: SyntaxKind.Binary, Operation: ScalarOperation.Less, Left: { } left, Right: { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number } })
            {
                return false;
            }
            TableDefinition selfTable = bound.SourceList[0].Table;
            IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
            if (selfTable.PhysicalIndexes.Count != 1
                || selfTable.LogicalIndexes.Count != 1
                || selfTable.LogicalIndexes[0].IndexType != idxRules.PrimaryKeyType
                || selfTable.PhysicalOf(selfTable.LogicalIndexes[0]) is not { Columns: [{ Ascending: true } pkCol] } pkPhys
                || pkPhys.IgnoreNulls(idxRules))
            {
                return false;
            }
            int slotMask = 0;
            bool WalkArith(SyntaxNode node)
            {
                switch (node.Kind)
                {
                    case SyntaxKind.Literal:
                        return node.Literal == LiteralKind.Number;
                    case SyntaxKind.Name when node.Text is { } name:
                        if (_scope.Resolve(name, out _) is not { Column: { } col } binding
                            || binding.Source is < 0 or > 1
                            || col.PhysicalNumber != pkCol.PhysicalNumber
                            || EffectiveType(col) != NativeTypes.Long)
                        {
                            return false;
                        }
                        slotMask |= 1 << binding.Source;
                        return true;
                    case SyntaxKind.Binary when node.Operation is ScalarOperation.Add or ScalarOperation.Multiply
                        && node.Left is { } l
                        && node.Right is { } r:
                        return WalkArith(l) && WalkArith(r);
                    default:
                        return false;
                }
            }
            return WalkArith(left) && slotMask == 0b11;
        }

        private bool IsRecordedTwoWaySelfCrossSlot0PkRangeWhere(SyntaxNode root)
        {
            // evidence/r-q102-ready-gate/pwd-newpassword-and-compact-fragmented-accdb-mdb (7874121c9e.a1 calls 179-182 ACCDB,
            // 240-243 MDB; accdb-frag-before-compact pages 56/77/98/119/140 & mdb-frag-before-compact pages 33/54):
            // admits a single `<` or `>=` comparison of slot 0's single ascending non-IgnoreNulls Long PK column against
            // a numeric literal (`WHERE s1.N < 5` / `WHERE s1.N >= 5`). Other shapes stay refused as NotModelled.RowOrder.
            if (root is not { Kind: SyntaxKind.Binary, Operation: ScalarOperation.Less or ScalarOperation.GreaterOrEqual, Left: { Kind: SyntaxKind.Name, Text: { } colName }, Right: { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number } })
            {
                return false;
            }
            TableDefinition selfTable = bound.SourceList[0].Table;
            IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
            if (selfTable.TableType != 0x4E
                || selfTable.PhysicalIndexes.Count != 1
                || selfTable.LogicalIndexes.Count != 1
                || selfTable.LogicalIndexes[0].IndexType != idxRules.PrimaryKeyType
                || selfTable.PhysicalOf(selfTable.LogicalIndexes[0]) is not { Columns: [{ Ascending: true } pkCol] } pkPhys
                || pkPhys.IgnoreNulls(idxRules))
            {
                return false;
            }
            return _scope.Resolve(colName, out _) is { Source: 0, Column: { CalculatedResultType: null } col }
                && col.PhysicalNumber == pkCol.PhysicalNumber
                && EffectiveType(col) == NativeTypes.Long;
        }

        private bool IsRecordedThreeWaySelfCrossWhere(SyntaxNode root)
        {
            // evidence/r-q96-ready-gate/r-sort-3-bulk-insert-packing-and-mdb-sort-orders-kept-pages (c313cd5030.a1 calls 17, 41, 66, 90),
            // evidence/r-q95-ready-gate/btree-split-inner-and-interior-free-allocator-accdb (9e5d6c7653.a1 calls 18, 27, 36, 45),
            // evidence/r-q94-ready-gate/maxlocksperfile-and-copyfromrecordset-shape-accdb (53113f13f1.a1 calls 18, 20):
            // admits a single `<` comparison against a numeric literal where the left side is either a bare Long column on
            // slot 0 (`a.N < 3`) or a +, * arithmetic expression over Long columns referencing all three slots 0, 1, 2
            // (`(a.N * 100 + b.N * 10 + c.N) < 300`). Cross-alias equalities and other shapes stay refused as NotModelled.RowOrder.
            if (root is not { Kind: SyntaxKind.Binary, Operation: ScalarOperation.Less, Left: { } left, Right: { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number } })
            {
                return false;
            }
            if (!TryRecordedThreeWaySelfCrossPkColumn(bound.SourceList[0].Table, out ColumnDescriptor? pkColumn))
            {
                return false;
            }
            if (left is { Kind: SyntaxKind.Name, Text: { } singleName })
            {
                return _scope.Resolve(singleName, out _) is { Source: 0, Column: { } singleCol }
                    && singleCol.PhysicalNumber == pkColumn!.PhysicalNumber;
            }
            int slotMask = 0;
            bool WalkArith(SyntaxNode node)
            {
                switch (node.Kind)
                {
                    case SyntaxKind.Literal:
                        return node.Literal == LiteralKind.Number;
                    case SyntaxKind.Name when node.Text is { } name:
                        if (_scope.Resolve(name, out _) is not { Column: { } col } binding
                            || binding.Source is < 0 or > 2
                            || col.PhysicalNumber != pkColumn!.PhysicalNumber)
                        {
                            return false;
                        }
                        slotMask |= 1 << binding.Source;
                        return true;
                    case SyntaxKind.Binary when node.Operation is ScalarOperation.Add or ScalarOperation.Multiply
                        && node.Left is { } l
                        && node.Right is { } r:
                        return WalkArith(l) && WalkArith(r);
                    default:
                        return false;
                }
            }
            return WalkArith(left) && slotMask == 0b111;
        }

        private bool IsRecordedThreeWaySelfCrossPkTable(TableDefinition selfTable) =>
            TryRecordedThreeWaySelfCrossPkColumn(selfTable, out _);

        private bool TryRecordedThreeWaySelfCrossPkColumn(TableDefinition selfTable, out ColumnDescriptor? pkColumn)
        {
            pkColumn = null;
            IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
            if (selfTable.TableType != 0x4E
                || selfTable.PhysicalIndexes.Count != 1
                || selfTable.LogicalIndexes.Count != 1
                || selfTable.LogicalIndexes[0].IndexType != idxRules.PrimaryKeyType
                || selfTable.PhysicalOf(selfTable.LogicalIndexes[0]) is not { Columns: [{ Ascending: true } pkCol] } pkPhys
                || pkPhys.IgnoreNulls(idxRules))
            {
                return false;
            }
            ColumnDescriptor? col = selfTable.Columns.FirstOrDefault(c => c.PhysicalNumber == pkCol.PhysicalNumber);
            if (col is null || EffectiveType(col) != NativeTypes.Long)
            {
                return false;
            }
            pkColumn = col;
            return true;
        }

        private static void CollectAndConjuncts(SyntaxNode node, List<SyntaxNode> conjuncts)
        {
            if (node is { Kind: SyntaxKind.Binary, Operation: ScalarOperation.And, Left: { } l, Right: { } r })
            {
                CollectAndConjuncts(l, conjuncts);
                CollectAndConjuncts(r, conjuncts);
                return;
            }
            conjuncts.Add(node);
        }

        /// <summary>
        /// Classify a single base table's WHERE predicate for ACE's unordered dynaset row order
        /// (qualified.md R-CURSOR-1 CUR-POP, R-SQL-1 SQL-J, PAR-ORDER; evidence/r-q14-dynaset-order/*):
        /// no WHERE -> index selection; recorded single-column range shapes (bare column on left with a literal bound
        /// &lt;/&lt;=/&gt;/&gt;=, BETWEEN with ascending literal bounds, col &gt;= a AND col &lt;= b in that order,
        /// NOT (col &lt; a), or Text LIKE with a non-wildcard literal prefix) -> ascending index on that column;
        /// parameter range, unrecorded range shapes, leading-wildcard LIKE, non-Text LIKE, and OR-of-equalities stay
        /// named as Open when the column has an index; everything else -> storage order.
        /// </summary>
        private void ClassifySingleTableWhere()
        {
            if (bound.SourceList.Count != 1 || bound.SourceList[0].Subquery is not null)
            {
                return;
            }
            if (syntax.Where is null)
            {
                bound.SetSingleWhereOrder(new SingleTableWhereOrder(SingleTableWhereKind.None, null));
                return;
            }
            SyntaxNode root = syntax.Where.Syntax.Root!;
            if (TryRangeBound(root, out ColumnDescriptor? col, out ScalarOperation op, out int notCount, out bool colOnLeft, out bool isLit, out bool hasParam))
            {
                SingleTableWhereKind kind = hasParam
                    ? SingleTableWhereKind.ParameterRange
                    : colOnLeft && isLit && (notCount == 0 || (notCount == 1 && op == ScalarOperation.Less))
                        ? SingleTableWhereKind.ColumnRange
                        : SingleTableWhereKind.UnrecordedRangeShape;
                bound.SetSingleWhereOrder(new SingleTableWhereOrder(kind, col));
                return;
            }
            if (root is { Kind: SyntaxKind.Binary, Operation: ScalarOperation.And }
                && TryRangeBound(root.Left!, out ColumnDescriptor? c1, out ScalarOperation op1, out int n1, out bool l1, out bool lit1, out bool p1)
                && TryRangeBound(root.Right!, out ColumnDescriptor? c2, out ScalarOperation op2, out int n2, out bool l2, out bool lit2, out bool p2)
                && c1!.PhysicalNumber == c2!.PhysicalNumber
                && EffectiveIsLower(op1, n1, l1) != EffectiveIsLower(op2, n2, l2))
            {
                SingleTableWhereKind kind = p1 || p2
                    ? SingleTableWhereKind.ParameterRange
                    : n1 == 0 && l1 && lit1 && op1 == ScalarOperation.GreaterOrEqual
                        && n2 == 0 && l2 && lit2 && op2 == ScalarOperation.LessOrEqual
                        ? SingleTableWhereKind.ColumnRange
                        : SingleTableWhereKind.UnrecordedRangeShape;
                bound.SetSingleWhereOrder(new SingleTableWhereOrder(kind, c1));
                return;
            }
            if (root is { Kind: SyntaxKind.Between, Negated: false, Items.Count: 2 }
                && Field(root.Left!) is { } betweenCol
                && ContainsNoColumn(root.Items[0], out bool bp0)
                && ContainsNoColumn(root.Items[1], out bool bp1))
            {
                SingleTableWhereKind kind = bp0 || bp1
                    ? SingleTableWhereKind.ParameterRange
                    : IsLiteralBound(root.Items[0]) && IsLiteralBound(root.Items[1]) && AreAscendingLiterals(root.Items[0], root.Items[1])
                        ? SingleTableWhereKind.ColumnRange
                        : SingleTableWhereKind.UnrecordedRangeShape;
                bound.SetSingleWhereOrder(new SingleTableWhereOrder(kind, betweenCol));
                return;
            }
            if (root is { Kind: SyntaxKind.Like, Negated: false }
                && Field(root.Left!) is { } likeCol
                && ContainsNoColumn(root.Right!, out bool lp))
            {
                if (EffectiveType(likeCol) != NativeTypes.Text)
                {
                    bound.SetSingleWhereOrder(new SingleTableWhereOrder(SingleTableWhereKind.NonTextLike, likeCol));
                    return;
                }
                if (root.Right is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Text, Text: { Length: > 0 } pat })
                {
                    char c0 = pat[0];
                    bool leadingWildcard = (_context.Ansi92Like || root.Alike)
                        ? c0 is '%' or '_' or '[' or '!'
                        : c0 is '*' or '?' or '#' or '[' or '!';
                    SingleTableWhereKind kind = !leadingWildcard
                        ? SingleTableWhereKind.ColumnRange
                        : SingleTableWhereKind.LeadingWildcardLike;
                    bound.SetSingleWhereOrder(new SingleTableWhereOrder(kind, likeCol));
                    return;
                }
                if (lp)
                {
                    bound.SetSingleWhereOrder(new SingleTableWhereOrder(SingleTableWhereKind.ParameterRange, likeCol));
                    return;
                }
                bound.SetSingleWhereOrder(new SingleTableWhereOrder(SingleTableWhereKind.UnrecordedRangeShape, likeCol));
                return;
            }
            if (TryOrEqualitiesOnOneColumn(root, out ColumnDescriptor? orCol))
            {
                bound.SetSingleWhereOrder(new SingleTableWhereOrder(SingleTableWhereKind.OrEqualities, orCol));
                return;
            }
            bound.SetSingleWhereOrder(new SingleTableWhereOrder(SingleTableWhereKind.Other, null));
        }

        private bool TryRangeBound(
            SyntaxNode node,
            out ColumnDescriptor? col,
            out ScalarOperation op,
            out int notCount,
            out bool colOnLeft,
            out bool isLiteral,
            out bool hasParam)
        {
            col = null;
            op = default;
            notCount = 0;
            colOnLeft = false;
            isLiteral = false;
            hasParam = false;
            while (node is { Kind: SyntaxKind.Unary, Operation: ScalarOperation.Not })
            {
                notCount++;
                node = node.Left!;
            }
            if (node.Kind != SyntaxKind.Binary)
            {
                return false;
            }
            op = node.Operation;
            if (op is not (ScalarOperation.Less or ScalarOperation.LessOrEqual or ScalarOperation.Greater or ScalarOperation.GreaterOrEqual))
            {
                return false;
            }
            if (Field(node.Left!) is { } leftCol && ContainsNoColumn(node.Right!, out bool rp))
            {
                col = leftCol;
                colOnLeft = true;
                isLiteral = IsLiteralBound(node.Right!);
                hasParam = rp;
                return true;
            }
            if (Field(node.Right!) is { } rightCol && ContainsNoColumn(node.Left!, out bool lp))
            {
                col = rightCol;
                colOnLeft = false;
                isLiteral = IsLiteralBound(node.Left!);
                hasParam = lp;
                return true;
            }
            return false;
        }

        private static bool EffectiveIsLower(ScalarOperation op, int notCount, bool colOnLeft)
        {
            if (!colOnLeft)
            {
                op = op switch
                {
                    ScalarOperation.Less => ScalarOperation.Greater,
                    ScalarOperation.LessOrEqual => ScalarOperation.GreaterOrEqual,
                    ScalarOperation.Greater => ScalarOperation.Less,
                    _ => ScalarOperation.LessOrEqual,
                };
            }
            if ((notCount & 1) != 0)
            {
                op = op switch
                {
                    ScalarOperation.Less => ScalarOperation.GreaterOrEqual,
                    ScalarOperation.LessOrEqual => ScalarOperation.Greater,
                    ScalarOperation.Greater => ScalarOperation.LessOrEqual,
                    _ => ScalarOperation.Less,
                };
            }
            return op is ScalarOperation.Greater or ScalarOperation.GreaterOrEqual;
        }

        private static bool IsLiteralBound(SyntaxNode node) =>
            node is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number or LiteralKind.Text or LiteralKind.Date or LiteralKind.Boolean }
            || node is { Kind: SyntaxKind.Unary, Operation: ScalarOperation.Negate, Left: { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number } };

        private static bool TryGetNumericLiteral(SyntaxNode node, out double value)
        {
            bool neg = false;
            if (node is { Kind: SyntaxKind.Unary, Operation: ScalarOperation.Negate, Left: { } inner })
            {
                neg = true;
                node = inner;
            }
            if (node is not { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number })
            {
                value = 0;
                return false;
            }
            var v = node.Value;
            value = (VarType)v.Vt switch
            {
                VarType.UI1 or VarType.I2 or VarType.I4 or VarType.I8 => v.Int64,
                VarType.R4 or VarType.R8 => v.Double,
                VarType.Currency => v.Int64 / 10000.0,
                VarType.Decimal when node.Text is { } text
                    && double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double parsed) => parsed,
                _ => double.NaN,
            };
            if (double.IsNaN(value))
            {
                return false;
            }
            if (neg)
            {
                value = -value;
            }
            return true;
        }

        private bool AreAscendingLiterals(SyntaxNode low, SyntaxNode high)
        {
            if (TryGetNumericLiteral(low, out double lo) && TryGetNumericLiteral(high, out double hi))
            {
                return lo <= hi;
            }
            if (low is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Date }
                && high is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Date })
            {
                return low.Value.Double <= high.Value.Double;
            }
            if (low is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Text, Text: { } lt }
                && high is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Text, Text: { } ht })
            {
                return _context.DatabaseOrder is { } order
                    ? order.TryCompare(lt, ht, out int cmp) && cmp <= 0
                    : string.Compare(lt, ht, StringComparison.OrdinalIgnoreCase) <= 0;
            }
            if (low is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Boolean }
                && high is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Boolean })
            {
                return (short)low.Value.Int64 <= (short)high.Value.Int64;
            }
            return false;
        }

        private bool TryOrEqualitiesOnOneColumn(SyntaxNode root, out ColumnDescriptor? col)
        {
            col = null;
            if (root is not { Kind: SyntaxKind.Binary, Operation: ScalarOperation.Or })
            {
                return false;
            }
            var branches = new List<SyntaxNode>();
            CollectOr(root, branches);
            if (branches.Count < 2)
            {
                return false;
            }
            foreach (SyntaxNode b in branches)
            {
                if (b is not { Kind: SyntaxKind.Binary, Operation: ScalarOperation.Equal })
                {
                    return false;
                }
                ColumnDescriptor? c = Field(b.Left!) is { } lc && ContainsNoColumn(b.Right!, out _) ? lc
                    : Field(b.Right!) is { } rc && ContainsNoColumn(b.Left!, out _) ? rc
                    : null;
                if (c is null)
                {
                    return false;
                }
                if (col is null)
                {
                    col = c;
                }
                else if (col.PhysicalNumber != c.PhysicalNumber)
                {
                    return false;
                }
            }
            return col is not null;
        }

        private static void CollectOr(SyntaxNode node, List<SyntaxNode> into)
        {
            if (node is { Kind: SyntaxKind.Binary, Operation: ScalarOperation.Or })
            {
                CollectOr(node.Left!, into);
                CollectOr(node.Right!, into);
                return;
            }
            into.Add(node);
        }

        private bool ContainsNoColumn(SyntaxNode node, out bool hasParam)
        {
            hasParam = false;
            foreach (SyntaxNode n in Walk(node))
            {
                if (n.Kind is SyntaxKind.Subquery or SyntaxKind.Exists or SyntaxKind.InSubquery or SyntaxKind.QuantifiedComparison)
                {
                    return false;
                }
                if (n.Kind == SyntaxKind.Call && n.Text is { } fn && IsDomainFunctionName(fn))
                {
                    return false;
                }
                if (n.Kind == SyntaxKind.Name && n.Text is { } name)
                {
                    if (_scope.Slot(name) is not null)
                    {
                        return false;
                    }
                    if (bound.ParameterList.Any(p => p.Is(name)))
                    {
                        hasParam = true;
                    }
                }
            }
            return true;
        }

        private bool TryTwoTableEquality(SyntaxNode root, out ColumnDescriptor? leftKey, out ColumnDescriptor? rightKey)
        {
            leftKey = null;
            rightKey = null;
            if (root is not { Kind: SyntaxKind.Binary, Operation: ScalarOperation.Equal, Left: { Kind: SyntaxKind.Name, Text: { } lt }, Right: { Kind: SyntaxKind.Name, Text: { } rt } })
            {
                return false;
            }
            if (_scope.Resolve(lt, out _) is not { } lb || _scope.Resolve(rt, out _) is not { } rb || lb.Source == rb.Source)
            {
                return false;
            }
            leftKey = lb.Source == 0 ? lb.Column : rb.Column;
            rightKey = lb.Source == 0 ? rb.Column : lb.Column;
            return true;
        }

        private void AnalyzeWhere(Fragment? where, out bool touchesBoth, out bool touchesIndexed)
        {
            touchesBoth = false;
            touchesIndexed = false;
            if (where is null)
            {
                return;
            }
            int mask = 0;
            foreach (SyntaxNode node in Walk(where.Syntax.Root!))
            {
                if (node.Kind == SyntaxKind.Name && node.Text is { } name && _scope.Resolve(name, out _) is { } binding)
                {
                    mask |= 1 << binding.Source;
                    if (bound.SourceList[binding.Source].IndexLeaders.Contains(binding.Column.PhysicalNumber))
                    {
                        touchesIndexed = true;
                    }
                }
            }
            touchesBoth = mask == 3;
        }

        private static void FindLeadingIndex(TableDefinition table, ColumnDescriptor column, out PhysicalIndex? index, out bool ambiguous)
        {
            index = null;
            ambiguous = false;
            int matches = 0;
            foreach (PhysicalIndex pi in table.PhysicalIndexes)
            {
                if (pi.Columns.Count > 0 && pi.Columns[0].PhysicalNumber == column.PhysicalNumber)
                {
                    index ??= pi;
                    matches++;
                }
            }
            ambiguous = matches > 1;
        }

        private static bool Has(SourceNode node, Func<JoinNode, bool> test) =>
            node is JoinNode j && (test(j) || Has(j.Left, test) || Has(j.Right, test));

        /// <summary>The slots an outer join of <paramref name="node"/> (a direct join operand) can Null-extend.</summary>
        private static List<int> NullSide(SourceNode node) => node switch
        {
            JoinNode { Kind: JoinKind.Left } j => j.Right.Slots,
            JoinNode { Kind: JoinKind.Right } j => j.Left.Slots,
            _ => [],
        };

        private bool IsLaterBareAliasedSelectItem(Fragment f, int aliasItemIndex, string alias)
        {
            for (int j = aliasItemIndex + 1; j < syntax.Items.Count; j++)
            {
                SelectItem other = syntax.Items[j];
                if (ReferenceEquals(other.Expression, f))
                {
                    return other.Alias is not null
                        && other.Expression?.Syntax.Root is { Kind: SyntaxKind.Name, Text: { } bare }
                        && string.Equals(bare, alias, StringComparison.OrdinalIgnoreCase);
                }
            }
            return false;
        }

        private SqlFailure? Join(JoinNode join)
        {
            SqlFailure unsupported = SqlFailure.Ace(SqlPhase.Bind, 3296, "JOIN expression not supported.");
            if (Walk(join.OnSyntax.Syntax.Root!).Any(n => n.Kind == SyntaxKind.Between))
            {
                // r-sql-13b/join-on-predicate-forms (#125: JA.a BETWEEN JB.b AND 4 -> 'JA.a BETWEEN JB.'),
                // r-def-expr-sql/sql-join-syntax-forms (#147: Dm.ID BETWEEN One.ID AND 3 -> 'Dm.ID BETWEEN One.I'):
                // an ON splits at AND, producing "Between operator without And" (3075) quoting the left conjunct minus 1 char.
                if (join.OnSyntax.Syntax.Root is { Kind: SyntaxKind.Between, Negated: false, Items.Count: 2 } between
                    && TryFormatOnBetweenExcerpt(join.OnSyntax, between, out string exactExcerpt))
                {
                    return new SqlFailure(SqlPhase.Bind, 3075, $"Between operator without And{SqlFailure.QueryExpression}{exactExcerpt}'.") { ExcerptExact = true };
                }
                return new SqlFailure(SqlPhase.Bind, 3075, $"Between operator without And{SqlFailure.QueryExpression}{join.OnSyntax.Text(syntax.Source)}'.") { ExcerptExact = false };
            }
            BoundExpression? program;
            SqlFailure? bindFailure;
            _bindingJoinOn = true;
            _mvfJoinBindRefusal = null;
            try
            {
                bindFailure = Program(join.OnSyntax, _scope, out program);
            }
            finally
            {
                _bindingJoinOn = false;
            }
            if (_mvfJoinBindRefusal is { } mvfRefusal)
            {
                program?.Dispose();
                return mvfRefusal;
            }
            if (bindFailure is not null)
            {
                return bindFailure;
            }
            join.On = program;
            bool left = Has(join, j => j.Kind == JoinKind.Left), right = Has(join, j => j.Kind == JoinKind.Right);
            if (left && right)
            {
                return Open("NotModelled.JoinNesting", "left and right joins in one tree (ACE's answer not recorded)");
            }
            SourceNode outerSide = join.Kind switch { JoinKind.Left => join.Right, JoinKind.Right => join.Left, _ => join.Left };
            if (join.Kind != JoinKind.Inner)
            {
                // r-sql-1/b-join-nesting, r-sql-13b/join-nesting-four-tables: an inner join as the Null-extended operand of a
                // left join is 3296; as its preserved operand it opens (r-def-expr-sql/sql-join-syntax-forms).
                if (outerSide is JoinNode { Kind: JoinKind.Inner })
                {
                    return join.Kind == JoinKind.Left ? unsupported : Open("NotModelled.JoinNesting", "an inner join as the Null-extended operand of a right join");
                }
                if (Has(outerSide, j => j.Kind == JoinKind.Inner))
                {
                    return Open("NotModelled.JoinNesting", "an inner join nested deeper in the Null-extended side of an outer join");
                }
            }
            if (join.Kind == JoinKind.Inner && (Has(join.Left, j => j.Kind != JoinKind.Inner && !ReferenceEquals(j, join.Left))
                || Has(join.Right, j => j.Kind != JoinKind.Inner && !ReferenceEquals(j, join.Right))))
            {
                return Open("NotModelled.JoinNesting", "an inner join over an outer join that is not its direct operand");
            }
            SyntaxNode on = join.OnSyntax.Syntax.Root!;
            List<ComplexValueExpansion> mvfRefs = [];
            foreach (SyntaxNode n in Walk(on))
            {
                if (n.Kind == SyntaxKind.Name && n.Text is { } name && TryFindBoundComplexExpansion(name) is { } exp)
                {
                    mvfRefs.Add(exp);
                }
            }
            if (mvfRefs.Count > 0)
            {
                if (join.Kind == JoinKind.Right)
                {
                    return Open("NotModelled.MvfRightJoin", "RIGHT JOIN on an MVF .Value column is not recorded in evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb");
                }
                if (mvfRefs.Count > 1)
                {
                    return Open("NotModelled.MvfToMvfJoin", "JOIN comparing multiple MVF .Value columns in one ON clause is not recorded in evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb");
                }
                if (on is not { Kind: SyntaxKind.Binary, Operation: ScalarOperation.Equal })
                {
                    return Open("NotModelled.MvfJoinPredicate", "non-equality or compound JOIN ON predicate on an MVF .Value column is not recorded in evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb");
                }
                if (join.Kind == JoinKind.Left && !join.Left.Slots.Contains(mvfRefs[0].SourceIndex))
                {
                    return Open("NotModelled.MvfLeftJoinRightSide", "LEFT JOIN with an MVF .Value column on the Null-extended right side is not recorded in evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb");
                }
                if (join.Kind == JoinKind.Inner)
                {
                    bound.HasMvfInnerJoin = true;
                }
            }
            bool outerParenthesized = IsOuterParenthesized(join.OnSyntax.Text(syntax.Source).Trim());
            var conjuncts = new List<SyntaxNode>();
            Conjuncts(on, conjuncts);
            if (!outerParenthesized)
            {
                foreach (SyntaxNode c in conjuncts)
                {
                    if (Sides(c, join, out bool inLeft, out bool inRight, out int fields, out bool nullSide) is { } sideFailure)
                    {
                        return sideFailure;
                    }
                    if (join.Kind == JoinKind.Inner && nullSide)
                    {
                        // r-sql-1/b-join-nesting: (L LEFT JOIN R) INNER JOIN RX ON R.lid = RX.lid is 3296; on the preserved
                        // side it opens (r-def-expr-sql/sql-join-syntax-forms, r-sql-13b/join-nesting-four-tables).
                        return unsupported;
                    }
                    if (!(inLeft && inRight))
                    {
                        // r-sql-1/j-on-variants, r-sql-13b/join-on-predicate-forms, r-def-expr-sql/sql-join-syntax-forms: a
                        // conjunct without a field of each side is 3296 (ON a = 1, ON 1 = 1, ON a In (1, 2), … AND R.qty < 0).
                        if (fields > 1)
                        {
                            return Open("NotModelled.OnOneSide", "an ON conjunct comparing fields of one side only (ACE's answer not recorded)");
                        }
                        return unsupported;
                    }
                }
                if (conjuncts.Count > 1 && join.Kind != JoinKind.Inner)
                {
                    return Open("NotModelled.OnConjuncts", "an unparenthesized outer join ON of several conjuncts, each over both sides (ACE's answer not recorded)");
                }
            }
            else
            {
                if (Sides(on, join, out bool wholeLeft, out bool wholeRight, out int wholeFields, out bool wholeNullSide) is { } wholeFailure)
                {
                    return wholeFailure;
                }
                if (join.Kind == JoinKind.Inner && wholeNullSide)
                {
                    return unsupported;
                }
                if (!(wholeLeft && wholeRight))
                {
                    if (wholeFields > 1)
                    {
                        return Open("NotModelled.OnOneSide", "a parenthesized ON expression comparing fields of one side only (ACE's answer not recorded)");
                    }
                    return unsupported;
                }
                if (join.Kind != JoinKind.Inner)
                {
                    var preservedOnlyNodes = new List<SyntaxNode>();
                    var crossSideNodes = new List<SyntaxNode>();
                    bool hasNonPreservedOnly = false;
                    foreach (SyntaxNode c in conjuncts)
                    {
                        if (Sides(c, join, out bool cLeft, out bool cRight, out _, out _) is { } cFailure)
                        {
                            return cFailure;
                        }
                        if (!cLeft && !cRight)
                        {
                            return Open("NotModelled.OnConjuncts", "an outer join ON conjunct referencing neither side (ACE's answer not recorded)");
                        }
                        if (cLeft && cRight)
                        {
                            crossSideNodes.Add(c);
                            continue;
                        }
                        bool preservedOnly = join.Kind == JoinKind.Left ? (cLeft && !cRight) : (cRight && !cLeft);
                        if (preservedOnly)
                        {
                            preservedOnlyNodes.Add(c);
                        }
                        else
                        {
                            hasNonPreservedOnly = true;
                        }
                    }
                    if (preservedOnlyNodes.Count > 0)
                    {
                        // evidence/r-q76-lab-ready-gate/having-without-groupby-and-join-on-conjuncts (60c3603df0.a1 calls 47-48):
                        // parenthesized two-table base-table LEFT JOIN ... ON (c.CustomerID = o.CustomerID AND c.City = 'Paris') ORDER BY ...
                        // drops preserved-side rows failing the preserved-side conjunct (Bob, City='Lyon') and emits matched rows for rows passing it;
                        // SelectCursor refuses at runtime if a row passing PreservedOnFilter has zero inner matches (pre-filter vs inner-join demotion undecided).
                        bool canBindPreservedFilter = join.Kind == JoinKind.Left
                            && ReferenceEquals(join, bound.Tree)
                            && join.Left is TableNode { Slots: [int leftSlot] }
                            && join.Right is TableNode { Slots: [int rightSlot] }
                            && bound.SourceList[leftSlot].Subquery is null
                            && bound.SourceList[rightSlot].Subquery is null
                            && crossSideNodes.Count > 0
                            && !hasNonPreservedOnly
                            && bound.ComplexExpansionList.Count == 0
                            && syntax.Items.Count > 0
                            && !isActionSelect
                            && !allowDuplicateOutputNames
                            && !allowRepeatedSingleSourceColumn
                            && syntax.Predicate == SelectPredicate.All
                            && syntax.Top is null
                            && syntax.Where is null
                            && !syntax.IsCrosstab
                            && syntax.GroupBy.Count == 0
                            && syntax.Having is null
                            && syntax.IntoTarget is null
                            && syntax.OrderBy.Count > 0
                            && !isUnionArm
                            && outerChain is null
                            && _bindContext.RecursionDepth == 0
                            && !join.On!.UsesSubqueries
                            && !Expressions().Any(f => Walk(f.Syntax.Root!).Any(n => AggregateOf(n) is not null))
                            && !conjuncts.Any(p => Walk(p).Any(n => n.Kind is SyntaxKind.Subquery or SyntaxKind.Exists or SyntaxKind.InSubquery or SyntaxKind.QuantifiedComparison));
                        if (!canBindPreservedFilter)
                        {
                            return Open("NotModelled.OuterJoinPreservedSideOnPredicate", "an outer join ON predicate restricted to the preserved side outside the recorded ordered two-table base LEFT JOIN shape (ACE's answer not recorded)");
                        }
                        SyntaxNode preservedRoot = Conjoin(preservedOnlyNodes);
                        BoundExpression? preservedProgram = BoundExpression.Bind(preservedRoot, _scope, bound.Context, bound.HostContext, out ExpressionFailure? pf);
                        if (preservedProgram is null)
                        {
                            return SqlFailure.Of(pf!, SqlPhase.Bind, syntax.Source, join.OnSyntax.Start, join.OnSyntax.End);
                        }
                        SyntaxNode crossSideRoot = Conjoin(crossSideNodes);
                        BoundExpression? crossSideProgram = BoundExpression.Bind(crossSideRoot, _scope, bound.Context, bound.HostContext, out ExpressionFailure? cf);
                        if (crossSideProgram is null)
                        {
                            preservedProgram.Dispose();
                            return SqlFailure.Of(cf!, SqlPhase.Bind, syntax.Source, join.OnSyntax.Start, join.OnSyntax.End);
                        }
                        join.PreservedOnFilter = preservedProgram;
                        join.CrossSideOn = crossSideProgram;
                    }
                }
            }
            return OnTypes(on);
        }

        private static bool IsOuterParenthesized(string trimmed)
        {
            if (trimmed.Length < 2 || trimmed[0] != '(' || trimmed[^1] != ')')
            {
                return false;
            }
            int depth = 0;
            char quote = '\0';
            for (int i = 0; i < trimmed.Length; i++)
            {
                char ch = trimmed[i];
                if (quote != '\0')
                {
                    if (ch == quote)
                    {
                        if (quote is '\'' or '"' && i + 1 < trimmed.Length && trimmed[i + 1] == quote)
                        {
                            i++;
                        }
                        else
                        {
                            quote = '\0';
                        }
                    }
                    continue;
                }
                if (ch is '\'' or '"' or '#' or '`')
                {
                    quote = ch;
                    continue;
                }
                if (ch == '[')
                {
                    quote = ']';
                    continue;
                }
                if (ch == '(')
                {
                    depth++;
                }
                else if (ch == ')')
                {
                    depth--;
                    if (depth == 0)
                    {
                        return i == trimmed.Length - 1;
                    }
                }
            }
            return false;
        }

        private static SyntaxNode Conjoin(List<SyntaxNode> nodes)
        {
            SyntaxNode root = nodes[0];
            for (int i = 1; i < nodes.Count; i++)
            {
                root = new SyntaxNode
                {
                    Kind = SyntaxKind.Binary,
                    Operation = ScalarOperation.And,
                    Left = root,
                    Right = nodes[i],
                };
            }
            return root;
        }

        private static void Conjuncts(SyntaxNode node, List<SyntaxNode> into)
        {
            if (node is { Kind: SyntaxKind.Binary, Operation: ScalarOperation.And })
            {
                Conjuncts(node.Left!, into);
                Conjuncts(node.Right!, into);
                return;
            }
            into.Add(node);
        }

        /// <summary>Which sides of <paramref name="join"/> a conjunct reads, and whether it reads a slot a nested outer join Null-extends.</summary>
        private SqlFailure? Sides(SyntaxNode conjunct, JoinNode join, out bool inLeft, out bool inRight, out int fields, out bool nullSide)
        {
            inLeft = inRight = nullSide = false;
            fields = 0;
            List<int> nullable = [.. NullSide(join.Left), .. NullSide(join.Right)];
            foreach (SyntaxNode n in Walk(conjunct))
            {
                if (n.Kind != SyntaxKind.Name || n.Text is not { } name)
                {
                    continue;
                }
                if (bound.ParameterList.Any(p => p.Declared && p.Is(name)))
                {
                    // qualified.md SQL-META parameters: a parameter in an ON clause is 3296 (r-sql-13b/params-positions).
                    return SqlFailure.Ace(SqlPhase.Bind, 3296, "JOIN expression not supported.");
                }
                int? slot = _scope.Slot(name);
                if (slot is null && TryFindBoundComplexExpansion(name) is { } complexExp)
                {
                    slot = complexExp.SourceIndex;
                }
                if (slot is null)
                {
                    return Open("NotModelled.OnName", $"'{name}' in an ON clause is no field of the sources (ACE's answer not recorded)");
                }
                fields++;
                inLeft |= join.Left.Slots.Contains(slot.Value);
                inRight |= join.Right.Slots.Contains(slot.Value);
                nullSide |= nullable.Contains(slot.Value);
                if (!join.Slots.Contains(slot.Value))
                {
                    return Open("NotModelled.OnScope", $"'{name}' in an ON clause is outside the join's operands");
                }
            }
            return null;
        }

        /// <summary>
        /// The ON comparison's operand types (qualified.md R-SQL-1 SQL-B; r-sql-1/b-join-bound-types): two Memo fields
        /// compared fail 3118, a Long field equal to a Text field 3615; numeric fields join each other (Single = Double,
        /// Currency = Double open). Other pairs of fields of different families are not recorded and named.
        /// </summary>
        private bool TryFormatOnBetweenExcerpt(Fragment onSyntax, SyntaxNode between, out string excerpt)
        {
            excerpt = "";
            // r-sql-13b/join-on-predicate-forms (#125: JA.a BETWEEN JB.b AND 4 -> 'JA.a BETWEEN JB.'),
            // r-def-expr-sql/sql-join-syntax-forms (#147: Dm.ID BETWEEN One.ID AND 3 -> 'Dm.ID BETWEEN One.I'):
            // only mark ExcerptExact=true for unparenthesized ON with a qualified Table.Col lower bound.
            string rawOn = onSyntax.Text(syntax.Source).TrimStart();
            if (rawOn.StartsWith('(')
                || between.Items[0] is not { Kind: SyntaxKind.Name, Text: { Length: >= 3 } lowText }
                || !lowText.Contains('.'))
            {
                return false;
            }
            string src = syntax.Source;
            int lowPos = between.Offset;
            int highPos = between.Items[1].Offset;
            if (lowPos < onSyntax.Start || highPos <= lowPos || highPos > onSyntax.End)
            {
                return false;
            }
            string mid = src[lowPos..highPos];
            int andRel = mid.LastIndexOf("AND", StringComparison.OrdinalIgnoreCase);
            if (andRel < 0)
            {
                return false;
            }
            string leftConjunct = src[onSyntax.Start..(lowPos + andRel)].Trim();
            if (leftConjunct.Length <= 1)
            {
                return false;
            }
            excerpt = leftConjunct[..^1];
            return true;
        }

        private SqlFailure? OnTypes(SyntaxNode on)
        {
            foreach (SyntaxNode n in Walk(on))
            {
                if (n.Kind != SyntaxKind.Binary || n.Operation is not (ScalarOperation.Equal or ScalarOperation.NotEqual or ScalarOperation.Less
                    or ScalarOperation.LessOrEqual or ScalarOperation.Greater or ScalarOperation.GreaterOrEqual))
                {
                    continue;
                }
                ColumnDescriptor? a = Field(n.Left!), b = Field(n.Right!);
                bool longA = a is not null && EffectiveType(a) is NativeTypes.Memo or NativeTypes.Ole or NativeTypes.Binary;
                bool longB = b is not null && EffectiveType(b) is NativeTypes.Memo or NativeTypes.Ole or NativeTypes.Binary;
                if (longA || longB)
                {
                    if (n.Operation == ScalarOperation.Equal && a is not null && EffectiveType(a) == NativeTypes.Memo && b is not null && EffectiveType(b) == NativeTypes.Memo)
                    {
                        // r-sql-13b/memo-compare-scope (#5/#6), r-sql-1/b-join-bound-types (#6/#7):
                        // "Cannot join on Memo, OLE, or Hyperlink Object (a.m=b.m)." for top-level unbracketed ON a.m = b.m.
                        string quote = $"{n.Left!.Text}={n.Right!.Text}";
                        bool exact = ReferenceEquals(n, on)
                            && n.Left is { Kind: SyntaxKind.Name, Offset: >= 0 } ln
                            && n.Right is { Kind: SyntaxKind.Name, Offset: >= 0 } rn
                            && ln.Offset < syntax.Source.Length && syntax.Source[ln.Offset] != '['
                            && rn.Offset < syntax.Source.Length && syntax.Source[rn.Offset] != '['
                            && !syntax.Source[ln.Offset..Math.Min(syntax.Source.Length, rn.Offset + (rn.Text?.Length ?? 0))].Contains('[');
                        return new SqlFailure(SqlPhase.Bind, 3118, $"Cannot join on Memo, OLE, or Hyperlink Object ({quote}).") { ExcerptExact = exact, Quote = "Hyperlink Object (" };
                    }
                    return Open("NotModelled.LongValueJoin", "an ON comparison over a Memo, OLE or Binary field other than Memo = Memo");
                }
                if (a is null || b is null || Family(a) == Family(b))
                {
                    continue;
                }
                if (n.Operation == ScalarOperation.Equal
                    && a.CalculatedResultType is null
                    && b.CalculatedResultType is null
                    && ((EffectiveType(a) == NativeTypes.Currency && EffectiveType(b) == NativeTypes.Numeric && b.NumericPrecision <= 28)
                        || (EffectiveType(a) == NativeTypes.Numeric && a.NumericPrecision <= 28 && EffectiveType(b) == NativeTypes.Currency)))
                {
                    // r-fix-expr-sql/eq-decimal-bigint-groups call 29: INNER JOIN ON Currency = DECIMAL(p<=28,s) opens.
                    continue;
                }
                if (n.Operation == ScalarOperation.Equal && Family(a) + Family(b) == 1)
                {
                    return SqlFailure.Ace(SqlPhase.Bind, 3615, "Type mismatch in expression.");
                }
                return Open("NotModelled.JoinTypes", $"an ON comparison of a native type {EffectiveType(a)} and a type {EffectiveType(b)} field (ACE's answer not recorded)");
            }
            return null;
        }

        private ColumnDescriptor? Field(SyntaxNode node)
        {
            if (node.Kind != SyntaxKind.Name || node.Text is not { } name)
            {
                return null;
            }
            if (_scope.Slot(name) is int slot && slot >= 0)
            {
                return bound.SourceList[slot].Column(name[(name.LastIndexOf('.') + 1)..]);
            }
            if (TryFindBoundComplexExpansion(name) is { } exp)
            {
                return exp.ValueColumn;
            }
            return null;
        }

        private ComplexValueExpansion? TryFindBoundComplexExpansion(string name)
        {
            if (bound.ComplexExpansionList.Count == 0 || !TrySplitThreePartName(name, out string qualifier, out string colName, out string propName))
            {
                return null;
            }
            foreach (ComplexValueExpansion exp in bound.ComplexExpansionList)
            {
                if (string.Equals(bound.SourceList[exp.SourceIndex].ScopeName, qualifier, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(exp.ComplexColumn.Name, colName, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(exp.ValueColumn.Name, propName, StringComparison.OrdinalIgnoreCase))
                {
                    return exp;
                }
            }
            return null;
        }

        private static bool TrySplitThreePartName(string name, out string part1, out string part2, out string part3)
        {
            part1 = part2 = part3 = "";
            int firstDot = -1;
            int secondDot = -1;
            bool inBracket = false;
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                if (c == '[' && !inBracket)
                {
                    inBracket = true;
                }
                else if (c == ']' && inBracket)
                {
                    inBracket = false;
                }
                else if (c == '.' && !inBracket)
                {
                    if (firstDot < 0)
                    {
                        firstDot = i;
                    }
                    else if (secondDot < 0)
                    {
                        secondDot = i;
                    }
                    else
                    {
                        return false;
                    }
                }
            }
            if (inBracket || firstDot <= 0 || secondDot <= firstDot + 1 || secondDot >= name.Length - 1)
            {
                return false;
            }
            part1 = UnbracketIdent(name[..firstDot]);
            part2 = UnbracketIdent(name[(firstDot + 1)..secondDot]);
            part3 = UnbracketIdent(name[(secondDot + 1)..]);
            return part1.Length > 0 && part2.Length > 0 && part3.Length > 0;
        }

        private static string UnbracketIdent(string text)
        {
            string trimmed = text.Trim();
            return trimmed.Length >= 2 && trimmed[0] == '[' && trimmed[^1] == ']' ? trimmed[1..^1] : trimmed;
        }

        /// <summary>0 numeric, 1 text, other families by type code.</summary>
        private static int Family(ColumnDescriptor c) => EffectiveType(c) switch
        {
            NativeTypes.Byte or NativeTypes.Integer or NativeTypes.Long or NativeTypes.Currency or NativeTypes.Single or NativeTypes.Double => 0,
            NativeTypes.Text => 1,
            var t => 100 + t,
        };

        private SqlFailure? Program(Fragment fragment, ExpressionSchema scope, out BoundExpression? program, bool allowBareBinary = false, bool allowBareGuid = false, bool allowBareComplex = false) =>
            Program(fragment.Syntax.Root!, fragment, scope, out program, allowBareBinary, allowBareGuid, allowBareComplex);

        private SqlFailure? ValidateMvfJoinTree(SourceNode tree)
        {
            if (bound.ComplexExpansionList.Count == 0)
            {
                return null;
            }
            if (Has(tree, static j => j.Kind == JoinKind.Right))
            {
                return Open("NotModelled.MvfRightJoin", "RIGHT JOIN combined with an MVF .Value JOIN is not recorded in evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb");
            }
            if (bound.HasMvfInnerJoin && Has(tree, static j => j.Kind == JoinKind.Left))
            {
                return Open("NotModelled.MvfMixedJoinKind", "mixing LEFT JOIN with an MVF .Value INNER JOIN is not recorded in evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb");
            }
            return null;
        }

        private SqlFailure? Program(SyntaxNode node, Fragment fragment, ExpressionSchema scope, out BoundExpression? program, bool allowBareBinary = false, bool allowBareGuid = false, bool allowBareComplex = false)
        {
            _mvfJoinBindRefusal = null;
            program = BoundExpression.Bind(node, scope, _context, _hostContext, out ExpressionFailure? failure, allowBareBinary, allowBareGuid, allowBareComplex);
            if (_mvfJoinBindRefusal is { } mvfRefusal)
            {
                _mvfJoinBindRefusal = null;
                program?.Dispose();
                program = null;
                return mvfRefusal;
            }
            if (failure is null)
            {
                return null;
            }
            SqlFailure f = Of(failure, fragment);
            // r-sql-13b/group-aggregate-placement, group-expression-forms, r-q53-conv-abspos-subq-loc/groupby-expr-decagg-dao-*:
            // CompactExpressionQuote produces ACE's exact 3122 excerpt ('h='x'', 'v Mod 2', 'g', 'Left(S,2)').
            return f.Number == 3122 ? f with { ExcerptExact = true, Quote = SqlFailure.AggregateExpression } : f;
        }

        private SyntaxNode ExpandPriorAliases(SyntaxNode node, Dictionary<string, SyntaxNode> priorAliases)
        {
            if (node.Kind == SyntaxKind.Name && node.Text is { } name
                && priorAliases.TryGetValue(name, out SyntaxNode? target)
                && _scope.Slot(name) is null
                && !_scope.IsDeclaredParameter(name))
            {
                return target;
            }
            SyntaxNode? newLeft = node.Left is { } left ? ExpandPriorAliases(left, priorAliases) : null;
            SyntaxNode? newRight = node.Right is { } right ? ExpandPriorAliases(right, priorAliases) : null;
            SyntaxNode[]? newItems = null;
            if (node.Items.Count > 0)
            {
                for (int i = 0; i < node.Items.Count; i++)
                {
                    SyntaxNode child = node.Items[i];
                    SyntaxNode expanded = ExpandPriorAliases(child, priorAliases);
                    if (newItems is null && !ReferenceEquals(expanded, child))
                    {
                        newItems = [.. node.Items];
                    }
                    if (newItems is not null)
                    {
                        newItems[i] = expanded;
                    }
                }
            }
            if (ReferenceEquals(newLeft, node.Left) && ReferenceEquals(newRight, node.Right) && newItems is null)
            {
                return node;
            }
            return new SyntaxNode
            {
                Kind = node.Kind,
                Operation = node.Operation,
                Literal = node.Literal,
                Value = node.Value,
                Text = node.Text,
                RawText = node.RawText,
                Bracketed = node.Bracketed,
                IsParameterMarker = node.IsParameterMarker,
                Alike = node.Alike,
                Bytes = node.Bytes,
                Negated = node.Negated,
                DoubledDelimiter = node.DoubledDelimiter,
                Left = newLeft,
                Right = newRight,
                Items = newItems ?? node.Items,
                Subquery = node.Subquery,
                QuantifierAll = node.QuantifierAll,
                Offset = node.Offset,
                CloseOffset = node.CloseOffset,
            };
        }

        private SqlFailure? BindPlain()
        {
            if (syntax.Having is { } having)
            {
                // evidence/r-q76-lab-ready-gate/having-without-groupby-and-join-on-conjuncts calls 29-37:
                // HAVING without GROUP BY or aggregates fails 3091 before column/expression validation.
                return SqlFailure.Ace(SqlPhase.Bind, 3091, $"HAVING clause ({CompactExpressionQuote(having.Text(syntax.Source).Trim())}) without grouping or aggregation.");
            }
            // evidence/r-q77-lab-ready-gate/compactor-complex-self-fk-insert-select-and-group-expr (354891b4ce.a1 calls 208-215):
            // a SELECT expression may reference an earlier sibling SELECT alias when unshadowed by source columns.
            var priorAliases = new Dictionary<string, SyntaxNode>(StringComparer.OrdinalIgnoreCase);
            var shadowedExpandedAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // evidence/r-q84-ready-gate/createquerydef-multi-groupby-update-distinctrow-and-diamond-join-accdb
            // (b7e897c326.a1 calls 74-78 qTableStarPlusStar): plain unaliased single-table SELECT T.*, * FROM T [ORDER BY ...]
            // deduplicates the trailing bare * ("Output All Fields") so T's columns appear once (Fields.Count = T.Columns.Count)
            // while still binding ORDER BY below.
            bool deduplicateTableStarPlusStar =
                syntax.Items is [{ Star: true, StarSource: { } tableStarQual }, { Star: true, StarSource: null }]
                && bound.SourceList.Count == 1
                && bound.SourceList[0].Subquery is null
                && syntax.From is [NamedSource { Alias: null }]
                && syntax.Predicate == SelectPredicate.All
                && syntax.Top is null
                && syntax.Where is null
                && syntax.Parameters.Count == 0
                && !syntax.WithOwnerAccess
                && syntax.IntoTarget is null
                && string.Equals(tableStarQual, bound.SourceList[0].ScopeName, StringComparison.OrdinalIgnoreCase);
            // evidence/r-def-expr-sql/sql-nonstandard-clauses-select calls 238, 245:
            // plain single-unaliased-table "SELECT *, ID FROM Dm" and "SELECT ID, * FROM Dm WHERE ID = 1"
            // deduplicate the bare unqualified column so each table column appears once (Fields.Count = T.Columns.Count).
            string? deduplicatedStarColumn = null;
            bool skipBareColAfterStar = false;
            if (!deduplicateTableStarPlusStar
                && bound.SourceList.Count == 1
                && bound.SourceList[0].Subquery is null
                && syntax.From is [NamedSource { Alias: null }]
                && syntax.Predicate == SelectPredicate.All
                && syntax.Top is null
                && syntax.Parameters.Count == 0
                && !syntax.WithOwnerAccess
                && syntax.IntoTarget is null
                && syntax.Items.Count == 2)
            {
                if (syntax.Items[0] is { Star: true, StarSource: null }
                    && syntax.Items[1] is { Star: false, Alias: null, Expression.Syntax.Root: { Kind: SyntaxKind.Name, Text: { } trailingCol, IsParameterMarker: false } }
                    && !trailingCol.Contains('.') && !trailingCol.Contains('!')
                    && _scope.Slot(trailingCol) is not null)
                {
                    deduplicatedStarColumn = trailingCol;
                    skipBareColAfterStar = true;
                }
                else if (syntax.Items[1] is { Star: true, StarSource: null }
                    && syntax.Items[0] is { Star: false, Alias: null, Expression.Syntax.Root: { Kind: SyntaxKind.Name, Text: { } leadingCol, IsParameterMarker: false } }
                    && !leadingCol.Contains('.') && !leadingCol.Contains('!')
                    && bound.SourceList[0].Table.Columns.Count > 0
                    && string.Equals(leadingCol, bound.SourceList[0].Table.Columns[0].Name, StringComparison.OrdinalIgnoreCase)
                    && _scope.Slot(leadingCol) is not null)
                {
                    deduplicatedStarColumn = leadingCol;
                }
            }
            foreach (SelectItem item in syntax.Items)
            {
                if (item.Star)
                {
                    if (deduplicateTableStarPlusStar && item.StarSource is null)
                    {
                        continue;
                    }
                    if (Star(item, skipColumn: !skipBareColAfterStar ? deduplicatedStarColumn : null) is { } sf)
                    {
                        return sf;
                    }
                    continue;
                }
                if (skipBareColAfterStar && ReferenceEquals(item, syntax.Items[1]))
                {
                    continue;
                }
                SyntaxNode rawRoot = item.Expression!.Syntax.Root!;
                SyntaxNode effectiveRoot;
                bool expandedFromShadowedAlias = false;
                if (!allowDuplicateOutputNames
                    && !allowRepeatedSingleSourceColumn
                    && syntax.Predicate != SelectPredicate.Distinct
                    && bound.SourceList.Count == 1
                    && item.Alias is not null
                    && rawRoot is { Kind: SyntaxKind.Name, Text: { } bareAliasRef }
                    && !shadowedExpandedAliases.Contains(bareAliasRef)
                    && priorAliases.TryGetValue(bareAliasRef, out SyntaxNode? shadowedTarget)
                    && shadowedTarget is { Kind: SyntaxKind.Name, Text: { } targetColName }
                    && _scope.Slot(targetColName) is not null
                    && !_scope.IsDeclaredParameter(bareAliasRef)
                    && !_scope.IsDeclaredParameter(targetColName))
                {
                    // r-sql-1/order-nulls-text (#66): SELECT id AS t, t AS x FROM S ORDER BY t binds x to S.id.
                    effectiveRoot = shadowedTarget;
                    expandedFromShadowedAlias = _scope.Slot(bareAliasRef) is not null;
                }
                else
                {
                    effectiveRoot = priorAliases.Count > 0
                        ? ExpandPriorAliases(rawRoot, priorAliases)
                        : rawRoot;
                }
                _scope.AllowBangTableQualifier = bound.SourceList.Count == 1
                    && bound.SourceList[0].Subquery is null
                    && item.Alias is null
                    && effectiveRoot is { Kind: SyntaxKind.Name, Text: { } bangCandidate }
                    && bangCandidate.Contains('!');
                _scope.AllowDerivedDistinctBinaryGuid = syntax.Predicate == SelectPredicate.Distinct
                    && syntax.GroupBy.Count == 0
                    && bound.SourceList.Count == 1
                    && bound.SourceList[0].Subquery is not null
                    && bound.SourceList[0].SavedQueryName is null
                    && effectiveRoot is { Kind: SyntaxKind.Name };
                BoundExpression? program = null;
                IIfProjectionPlan? conditionalPlan = null;
                SqlFailure? programFailure;
                if (TryBindRecordedIIfProjection(effectiveRoot, item.Expression!, out program, out conditionalPlan, out programFailure))
                {
                    _scope.AllowBangTableQualifier = false;
                    _scope.AllowDerivedDistinctBinaryGuid = false;
                }
                else
                {
                    programFailure = Program(effectiveRoot, item.Expression!, _scope, out program, allowBareBinary: true, allowBareGuid: true, allowBareComplex: true);
                    _scope.AllowBangTableQualifier = false;
                    _scope.AllowDerivedDistinctBinaryGuid = false;
                }
                if (programFailure is not null)
                {
                    conditionalPlan?.Dispose();
                    program?.Dispose();
                    return programFailure;
                }
                if (item.Alias is null && program!.BareField is not null)
                {
                    string rawBangCheck = item.Expression!.Text(syntax.Source);
                    if (rawBangCheck.Contains('!') && (rawBangCheck[0] == '[') != (rawBangCheck[^1] == ']'))
                    {
                        conditionalPlan?.Dispose();
                        program.Dispose();
                        return Open("NotModelled.BangColumnName", $"mixed-bracket bang column reference '{rawBangCheck}' is not recorded");
                    }
                }
                ResultColumn column = Column(item, program!, effectiveRoot);
                if (conditionalPlan is not null)
                {
                    column.ConditionalPlan = conditionalPlan;
                    Computed(column, effectiveRoot);
                }
                else if (program!.BareField is { } field)
                {
                    Stored(column, field);
                }
                else if (program.BareSlot is int slot && slot >= ParameterSlot0)
                {
                    Parameter(column, bound.ParameterList[slot - ParameterSlot0]);
                }
                else if (program.BareSubquery is int subId && bound.Subqueries[subId].Kind == SubqueryKind.Scalar)
                {
                    // r-q53-conv-abspos-subq-loc/subq-scalar-corr-dao-*, subq-grp-decagg-ado-*, r-sql-1/sub-scalar:
                    // a bare scalar subquery column inherits its inner single column's FieldType, Size, and Decimal precision/scale.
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
                else if (program.BareSlot is int outerSlot && outerSlot >= OuterSlot0 && outerSlot < DerivedSlot0 && outerChain is not null)
                {
                    OuterBinding ob = outerChain.Binding(outerSlot);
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
                else if (program.BareSlot is int derivedSlot && derivedSlot >= DerivedSlot0 && derivedSlot < ComplexSlot0)
                {
                    (int dSrc, int dCol) = DecodeDerivedSlot(derivedSlot);
                    ResultColumn innerCol = bound.SourceList[dSrc].Subquery!.Columns[dCol];
                    column.Origin = ColumnOrigin.DerivedColumn;
                    column.DerivedInnerColumn = innerCol;
                    column.DerivedSourceIndex = dSrc;
                    column.DerivedColumnIndex = dCol;
                    column.TypeRule = innerCol.TypeRule;
                    column.FieldType = innerCol.FieldType;
                    column.TypeOpen = innerCol.TypeOpen;
                    column.Size = innerCol.Size;
                    column.DecimalPrecision = innerCol.DecimalPrecision;
                    column.DecimalScale = innerCol.DecimalScale;
                    if (innerCol.Origin == ColumnOrigin.Union)
                    {
                        // r-sql-1/eq-cross-type, r-sql-1/union-error-order: a column from a derived UNION table has SourceTable = "" and SourceField = "".
                        column.SourceTable = "";
                        column.SourceField = "";
                    }
                    else
                    {
                        // r-cat-1/querydefs (7[13].10[0].3 QNested): non-union derived/saved-query columns propagate inner SourceTable/SourceField like Star.
                        column.SourceTable = innerCol.SourceTable;
                        column.SourceField = innerCol.SourceField;
                        column.SameTableMultiColumnSourceTable = innerCol.SameTableMultiColumnSourceTable;
                    }
                }
                else if (program.BareSlot is int complexSlot && complexSlot >= ComplexSlot0 && complexSlot < ParameterSlot0)
                {
                    ComplexValueExpansion exp = bound.ComplexExpansionList[complexSlot - ComplexSlot0];
                    int? ft = ColumnFacts.DaoType(exp.ValueColumn);
                    column.Origin = ColumnOrigin.BaseColumn;
                    column.TypeRule = ft is null ? ColumnTypeRule.NotModelled : ColumnTypeRule.Bound;
                    column.FieldType = ft;
                    column.TypeOpen = ft is null ? "NotModelled.FieldType" : null;
                    column.Size = ColumnFacts.Size(exp.ValueColumn);
                    column.SourceTable = bound.SourceList[exp.SourceIndex].TableName;
                    column.SourceField = exp.ComplexColumn.Name + "." + exp.ValueColumn.Name;
                }
                else
                {
                    Computed(column, effectiveRoot);
                }
                bound.ColumnList.Add(column);
                if (item.Alias is { } itemAlias)
                {
                    priorAliases[itemAlias] = effectiveRoot;
                    if (expandedFromShadowedAlias)
                    {
                        shadowedExpandedAliases.Add(itemAlias);
                    }
                }
            }
            foreach (OrderItem o in syntax.OrderBy)
            {
                if (TryOrderPosition(o, out _, out SqlFailure? pf) && pf is not null)
                {
                    return pf;
                }
            }
            foreach (OrderItem o in syntax.OrderBy)
            {
                BoundExpression? key;
                SyntaxNode keyRoot;
                int outputColumnIndex = -1;
                if (TryOrderPosition(o, out int pos, out SqlFailure? pf))
                {
                    if (pf is not null)
                    {
                        return pf;
                    }
                    ResultColumn target = bound.ColumnList[pos - 1];
                    if (BindPlainPositionKey(target, o, out key, out keyRoot) is { } posBindFail)
                    {
                        return posBindFail;
                    }
                    outputColumnIndex = pos - 1;
                }
                else
                {
                    keyRoot = o.Expression.Syntax.Root!;
                    bool allowBareBinary = Field(keyRoot) is { TypeCode: NativeTypes.Binary };
                    bool allowBareGuid = Field(keyRoot) is { TypeCode: NativeTypes.Guid };
                    _scope.TreatAliasesAsParameters = true;
                    SqlFailure? f;
                    try
                    {
                        f = Program(o.Expression, _scope, out key, allowBareBinary, allowBareGuid);
                    }
                    finally
                    {
                        _scope.TreatAliasesAsParameters = false;
                    }
                    if (f is not null)
                    {
                        return f;
                    }
                }
                int? derivedFieldType = key!.BareSlot is int ds
                    && ds >= DerivedSlot0
                    && ds < ComplexSlot0
                    && DecodeDerivedSlot(ds) is (int ordSrc, int ordCol)
                    && ordSrc < bound.SourceList.Count
                    && bound.SourceList[ordSrc].Subquery is { } sub
                    ? sub.Columns[ordCol].FieldType
                    : null;
                int? complexFieldType = key.BareSlot is int cs
                    && cs >= ComplexSlot0
                    && cs < ParameterSlot0
                    && cs - ComplexSlot0 < bound.ComplexExpansionList.Count
                    ? ColumnFacts.DaoType(bound.ComplexExpansionList[cs - ComplexSlot0].ValueColumn)
                    : null;
                if (derivedFieldType == 11 || complexFieldType == 11)
                {
                    if (outputColumnIndex < 0)
                    {
                        key.Dispose();
                    }
                    return Open("NotModelled.LongValueOrder", "ORDER BY over a derived or complex OLE / LongBinary column (r-sql-13b/memo-order-scope; R-SORT-3 Length510)");
                }
                bool memoPrefix = derivedFieldType == 12 || complexFieldType == 12;
                if (key!.Fields.Any(b => EffectiveType(b.Column) is NativeTypes.Memo or NativeTypes.Ole or NativeTypes.Binary))
                {
                    if (key.BareField is { Column: { } bfMemo } && EffectiveType(bfMemo) == NativeTypes.Memo)
                    {
                        // qualified.md R-SORT-3 Length510, r-sql-13b/memo-order-scope: ORDER BY Memo compares the first 255 UTF-16 units.
                        memoPrefix = true;
                    }
                    else if (key.BareField is { Column: { } bfBin } && EffectiveType(bfBin) == NativeTypes.Binary)
                    {
                        // evidence/r-q51-codecs-props-compact/bin-desc-keys-accdb, bin-desc-keys-mdb: ORDER BY BINARY/VARBINARY compares stored bytes.
                    }
                    else if (!key.Fields.Any(b => EffectiveType(b.Column) is NativeTypes.Ole or NativeTypes.Binary)
                        && IsNonMemoOrderExpression(keyRoot))
                    {
                        // r-sql-13b/memo-order-scope #25 (Left(m, 255)), r-sql-13b/memo-distinct-scope #35 (Len(m)):
                        // expressions over Memo fields whose result is bounded Text (<= 255) or numeric/boolean are not Memo-typed.
                    }
                    else if (!key.Fields.Any(b => EffectiveType(b.Column) is NativeTypes.Ole or NativeTypes.Binary || b.Column.CalculatedResultType is not null)
                        && IsMemoConcatLiteralOrderExpression(keyRoot))
                    {
                        // r-sql-13b/memo-order-scope #35 (ORDER BY m & '', id): stored Memo concatenated with a string literal
                        // sorts on the first 255 UTF-16 code units (p = 256..1000 tie and fall through to id ASC).
                        // Calculated Memo expressions stay NotModelled.LongValueOrder (Wave67ParityItem4Tests).
                        memoPrefix = true;
                    }
                    else
                    {
                        if (outputColumnIndex < 0)
                        {
                            key.Dispose();
                        }
                        return Open("NotModelled.LongValueOrder", "ORDER BY over a Memo expression, OLE or Binary expression (r-sql-13b/memo-order-scope; R-SORT-3 Length510)");
                    }
                }
                if (IsThreeWayMixedIIf(keyRoot))
                {
                    // evidence/r-q108-ready-gate/sql-aggregates-mixed-order-and-subquery-types-accdb-mdb (3ea204a5af.a1
                    // calls 1259, 1268 ACCDB & 2348, 2357 MDB): ORDER BY over 3-way nested IIf (Long + Text + Date) fails 3464.
                    if (outputColumnIndex < 0)
                    {
                        key.Dispose();
                    }
                    return SqlFailure.Ace(SqlPhase.Bind, 3464, SqlMessages.DataTypeMismatch);
                }
                bool coerceToText = IsMixedTextOrderConditional(keyRoot);
                bool isGuid = key.BareField?.Column.TypeCode == NativeTypes.Guid || derivedFieldType == 15 || complexFieldType == 15;
                bound.Order.Add(new OrderKey(key!, o.Descending, memoPrefix, coerceToText, isGuid, outputColumnIndex));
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

        private SlotBinding? TryBindComplexProperty(SyntaxNode node)
        {
            if (node.Kind != SyntaxKind.Name || node.Text is not { } name || !name.Contains('.'))
            {
                return null;
            }
            SourceSlot? s = null;
            string? colName = null;
            string? propName = null;
            bool isJoinedMvfOn = false;
            if (bound.SourceList.Count == 1 && bound.SourceList[0].Subquery is null && bound.Tree is null)
            {
                s = bound.SourceList[0];
                int firstDot = name.IndexOf('.');
                int lastDot = name.LastIndexOf('.');
                if (firstDot == lastDot && firstDot > 0)
                {
                    colName = UnbracketIdent(name[..firstDot]);
                    propName = UnbracketIdent(name[(firstDot + 1)..]);
                }
                else if (TrySplitThreePartName(name, out string qualifier, out string midCol, out string leafProp))
                {
                    if (!string.Equals(qualifier, s.ScopeName, StringComparison.OrdinalIgnoreCase))
                    {
                        return null;
                    }
                    colName = midCol;
                    propName = leafProp;
                }
            }
            else if (bound.Tree is not null && TrySplitThreePartName(name, out string joinQual, out string joinCol, out string joinProp))
            {
                s = bound.SourceList.FirstOrDefault(slot => slot.Subquery is null && string.Equals(joinQual, slot.ScopeName, StringComparison.OrdinalIgnoreCase));
                colName = joinCol;
                propName = joinProp;
                if (!_bindingJoinOn)
                {
                    if (s is not null && TryFindBoundComplexExpansion(name) is { } existing)
                    {
                        // evidence/r-q102-ready-gate/querydef-mvf-join-delimited-and-params-accdb (3ecc609562.a1 calls 88, 95, 102):
                        // SELECT / WHERE / GROUP BY / ORDER BY referencing the same MVF .Value already bound in JOIN ON
                        // reuses its existing ComplexValueExpansion slot.
                        int? existingDaoType = ColumnFacts.DaoType(existing.ValueColumn);
                        bool existingIsBool = existingDaoType == 1;
                        bool existingIsGuid = existingDaoType == 15;
                        return new SlotBinding(
                            ComplexSlot0 + existing.SlotIndex,
                            existingIsBool ? VarType.Bool : DeclaredVarTypeOfFieldType(existingDaoType),
                            existingIsBool ? StaticType.Boolean : StaticType.Value,
                            OperandOrigin.Derived,
                            existingDaoType == 26,
                            IsGuid: existingIsGuid,
                            AllowBareBinary: existingDaoType is 9 or 11,
                            AllowBareGuid: existingIsGuid);
                    }
                    if (s?.Column(colName) is { TypeCode: NativeTypes.Complex } cc && (cc.ExtendedFlags & 0x20) == 0)
                    {
                        _mvfJoinBindRefusal = Open("NotModelled.MvfJoinClause", $"3-part complex reference '{name}' outside JOIN ON in a joined query is not recorded in evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb");
                    }
                    return null;
                }
                isJoinedMvfOn = true;
            }
            else
            {
                return null;
            }
            if (s is null || string.IsNullOrEmpty(colName) || string.IsNullOrEmpty(propName))
            {
                return null;
            }
            if (s.Column(colName) is not { TypeCode: NativeTypes.Complex } complexCol || (complexCol.ExtendedFlags & 0x20) != 0)
            {
                return null;
            }
            IReadOnlyList<ComplexColumnInfo>? complexCols = database.ComplexColumns(s.TableName, s.Table, out _);
            ComplexColumnInfo? info = complexCols?.FirstOrDefault(c => string.Equals(c.ColumnName, complexCol.Name, StringComparison.OrdinalIgnoreCase));
            if (info is null)
            {
                return null;
            }
            if (isJoinedMvfOn)
            {
                if (info.ComplexTypeObjectId == ComplexColumnsCatalog.ComplexTypeAttachmentObjectId)
                {
                    _mvfJoinBindRefusal = Open("NotModelled.MvfJoinAttachment", $"JOIN ON '{name}' references an Attachment complex column (only MVF .Value joins are recorded in evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb)");
                    return null;
                }
                if (info.DaoComplexType is not (>= 102 and <= 109))
                {
                    _mvfJoinBindRefusal = Open("NotModelled.MvfJoinType", $"JOIN ON '{name}' references complex column type {info.ComplexTypeObjectId} (only MVF .Value joins are recorded in evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb)");
                    return null;
                }
                if (!string.Equals(propName, "Value", StringComparison.OrdinalIgnoreCase))
                {
                    _mvfJoinBindRefusal = Open("NotModelled.MvfJoinMember", $"JOIN ON '{name}' references complex member '.{propName}' (only '.Value' is recorded in evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb)");
                    return null;
                }
            }
            if (database.OpenComplexFlatTable(info.FlatTableId, out _) is not { } flatTable)
            {
                return null;
            }
            ColumnDescriptor? fkCol = flatTable.Columns.FirstOrDefault(c => (c.ExtendedFlags & 0x08) != 0);
            ColumnDescriptor? valCol = flatTable.Columns.FirstOrDefault(c => ComplexColumnsCatalog.IsValueColumn(c) && string.Equals(c.Name, propName, StringComparison.OrdinalIgnoreCase));
            if (fkCol is null || valCol is null)
            {
                return null;
            }
            int existingIdx = bound.ComplexExpansionList.FindIndex(e =>
                e.SourceIndex == s.Index
                && e.ComplexColumn.Ordinal == complexCol.Ordinal
                && e.ValueColumn.Ordinal == valCol.Ordinal);
            if (existingIdx < 0)
            {
                var readerSchema = new FixedField(new ColumnBinding(0, valCol));
                BoundExpression? valReader = BoundExpression.Bind(
                    new SyntaxNode { Kind = SyntaxKind.Name, Text = valCol.Name },
                    readerSchema,
                    _context,
                    _hostContext,
                    out ExpressionFailure? bindFail,
                    allowBareBinary: true,
                    allowBareGuid: true);
                if (valReader is null || bindFail is not null)
                {
                    valReader?.Dispose();
                    return null;
                }
                existingIdx = bound.ComplexExpansionList.Count;
                bound.ComplexExpansionList.Add(new ComplexValueExpansion(s.Index, complexCol, info, flatTable, fkCol, valCol, valReader, existingIdx));
            }
            int? daoType = ColumnFacts.DaoType(valCol);
            bool isBool = daoType == 1;
            bool isGuid = daoType == 15;
            return new SlotBinding(
                ComplexSlot0 + existingIdx,
                isBool ? VarType.Bool : DeclaredVarTypeOfFieldType(daoType),
                isBool ? StaticType.Boolean : StaticType.Value,
                OperandOrigin.Derived,
                daoType == 26,
                IsGuid: isGuid,
                AllowBareBinary: daoType is 9 or 11,
                AllowBareGuid: isGuid);
        }

        /// <summary>
        /// Reuses the already-bound output column program for positional <c>ORDER BY &lt;pos&gt;</c>
        /// (<c>evidence/r-sql-13b/order-position-forms</c> #5..#155) so explicit <c>SelectItem</c>s do not recompile
        /// embedded subqueries, break derived/complex Binary/GUID slots, or double-evaluate volatile expressions.
        /// Bare complex columns (<c>NativeTypes.Complex</c>) remain refused for <c>ORDER BY</c>.
        /// </summary>
        private SqlFailure? BindPlainPositionKey(ResultColumn target, OrderItem o, out BoundExpression? key, out SyntaxNode keyRoot)
        {
            key = null;
            if (target.ConditionalPlan is not null)
            {
                keyRoot = target.Root ?? o.Expression.Syntax.Root!;
                return Open("NotModelled.OrderByNumber", "ORDER BY position referencing a Binary/LongBinary/GUID IIf projection is not recorded");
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

        private ResultColumn Column(SelectItem item, BoundExpression program, SyntaxNode? rootOverride = null)
        {
            string name;
            if (item.Alias is { } alias)
            {
                name = alias;
            }
            else if (program.BareField is { } field)
            {
                string rawExpr = item.Expression!.Text(syntax.Source);
                if (rawExpr.Contains('!'))
                {
                    // r-def-expr-sql/sql-foreign-identifier-quoting calls 126, 133:
                    // SELECT [Dm]![ID] -> "Dm]![ID", SELECT Dm!ID -> "Dm!ID".
                    name = rawExpr.Length >= 2 && rawExpr[0] == '[' && rawExpr[^1] == ']'
                        ? rawExpr[1..^1]
                        : rawExpr;
                }
                else if (rawExpr.Length >= 2 && rawExpr[0] == '[' && rawExpr[^1] == ']'
                    && rawExpr.IndexOf(']', 1) == rawExpr.Length - 1 && rawExpr.Contains('.'))
                {
                    // r-def-expr-sql/sql-foreign-identifier-quoting call 140:
                    // SELECT [Dm.ID] -> "Dm.ID" (single bracketed token, distinct from [Dm].[ID] -> "ID").
                    name = rawExpr[1..^1];
                }
                else
                {
                    // evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb (be9be34e8c.a1 calls 131, 135, 139, 143):
                    // INNER JOIN on MVF .Value returns table-qualified field names (Book.Title, Member.MName, Borrow.BRW_ID);
                    // LEFT JOIN on MVF .Value returns unqualified field names (BRW_ID, Title).
                    name = bound.HasMvfInnerJoin
                        ? bound.SourceList[field.Source].ScopeName + "." + field.Column.Name
                        : field.Column.Name;
                }
            }
            else if (program.BareSlot is int derivedSlot && derivedSlot >= DerivedSlot0 && derivedSlot < ComplexSlot0)
            {
                (int colSrc, int colIdx) = DecodeDerivedSlot(derivedSlot);
                name = bound.SourceList[colSrc].Subquery!.Columns[colIdx].Name;
            }
            else if (program.BareSlot is int complexSlot && complexSlot >= ComplexSlot0 && complexSlot < ParameterSlot0)
            {
                ComplexValueExpansion exp = bound.ComplexExpansionList[complexSlot - ComplexSlot0];
                name = exp.ComplexColumn.Name + "." + exp.ValueColumn.Name;
            }
            else if (program.BareSlot is int slot && slot >= ParameterSlot0)
            {
                // r-expr-1/b-floating-fidelity, r-sql-1/b-name-resolution: a bare parameter is named as written ("pa",
                // "[pe]", "nosuch"), not ExprNNNN.
                name = item.Expression!.Text(syntax.Source);
            }
            else
            {
                // qualified.md R-SQL-1 SQL-B, r-sql-1/b-output-names #36, r-sql-13b/order-position-forms #95:
                // an unnamed expression is Expr1000 + 0-based output column index (SELECT id, v + 1 -> Expr1001).
                name = "Expr" + (1000 + bound.ColumnList.Count).ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            return new ResultColumn(name, program, rootOverride ?? item.Expression!.Syntax.Root);
        }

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
                AssignStaticDecimalMetadata(column, root, result.Kind);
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
            static bool Collect(BoundExpression? expr, List<ColumnBinding> dest)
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
            OperandKind? firstKind = null;
            OperandKind? secondKind = null;
            List<OperandKind>? extraKinds = null;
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
                if (firstKind is null || firstKind == k)
                {
                    firstKind = k;
                }
                else if (secondKind is null || secondKind == k)
                {
                    secondKind = k;
                }
                else
                {
                    extraKinds ??= [];
                    if (!extraKinds.Contains(k))
                    {
                        extraKinds.Add(k);
                    }
                }
            }
            if (firstKind is null)
            {
                // r-expr-1b/cond-switch-choose-forms (#109/#115 Switch(True, Null), #292/#298 Choose(1, Null)),
                // r-expr-1b/null-propagation-functions (#595/#601, #609/#615): all-Null Switch/Choose is 0; all-Null IIf is unrecorded.
                return kind is ConditionalKind.Switch or ConditionalKind.Choose
                    ? new(OperandKind.Unknown, 0, true)
                    : StaticTypeResult.Unknown;
            }
            if (kind == ConditionalKind.Switch && hasNullValueArm)
            {
                // evidence/r-q100-ready-gate/sql-mixed-order-subquery-and-distinct-memo-accdb (d1cd977115.a1 calls 80-106):
                // Switch with a Null value arm alongside mixed Text + Long/Date arms (mo3) projects Field.Type = 10
                // (dbText, coerced to VT_BSTR); Switch with a Null value arm alongside non-Text arms in
                // {Long, Date, DecimalLiteral, BooleanLiteral} (mo4, mo4b) projects Field.Type = 9 (dbBinary, raw VARIANT payload bytes).
                bool hasText = firstKind == OperandKind.Text
                    || secondKind == OperandKind.Text
                    || (extraKinds is not null && extraKinds.Contains(OperandKind.Text));
                if (hasText)
                {
                    if (secondKind is null && extraKinds is null)
                    {
                        return new(OperandKind.Text, 10, true);
                    }
                    static bool IsSwitchNullTextCompatible(OperandKind ok) =>
                        ok is OperandKind.Text or OperandKind.Long or OperandKind.Date;
                    if (IsSwitchNullTextCompatible(firstKind.Value)
                        && (secondKind is null || IsSwitchNullTextCompatible(secondKind.Value))
                        && (extraKinds is null || extraKinds.All(IsSwitchNullTextCompatible)))
                    {
                        return new(OperandKind.Text, 10, false);
                    }
                    return StaticTypeResult.Unknown;
                }
                static bool IsSwitchNullBinaryCompatible(OperandKind ok) =>
                    ok is OperandKind.Long or OperandKind.Date or OperandKind.DecimalLiteral or OperandKind.BooleanLiteral;
                if (IsSwitchNullBinaryCompatible(firstKind.Value)
                    && (secondKind is null || IsSwitchNullBinaryCompatible(secondKind.Value))
                    && (extraKinds is null || extraKinds.All(IsSwitchNullBinaryCompatible)))
                {
                    return new(OperandKind.Unknown, 9, false);
                }
                return StaticTypeResult.Unknown;
            }
            if (extraKinds is not null)
            {
                // No retained record decides >2 distinct non-Null arm kinds outside Null-bearing Switch above.
                return StaticTypeResult.Unknown;
            }
            if (secondKind is { } second)
            {
                return TryCombineConditionalKinds(firstKind.Value, second, kind, out OperandKind combined, out int ft, out bool preservesInner)
                    ? new(combined, ft, innerMatches && preservesInner)
                    : StaticTypeResult.Unknown;
            }
            return firstKind.Value switch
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
                OperandKind.Guid when kind == ConditionalKind.IIf => new(OperandKind.Guid, 15, hasNullValueArm && innerMatches),
                OperandKind.Binary or OperandKind.LongBinary when kind == ConditionalKind.IIf && hasNullValueArm => new(OperandKind.Binary, 9, innerMatches),
                OperandKind.StoredDecimal when kind == ConditionalKind.IIf && hasNullValueArm => new(OperandKind.Double, 7, false),
                OperandKind.BigInt when kind == ConditionalKind.IIf && hasNullValueArm => new(OperandKind.BigInt, 16, innerMatches),
                OperandKind.DateTime2 when kind == ConditionalKind.IIf && hasNullValueArm => new(OperandKind.DateTime2, 26, false),
                _ => StaticTypeResult.Unknown,
            };
        }

        /// <summary>Order-independent value-arm combination for IIf/Switch/Choose, restricted to recorded pairs.</summary>
        private static bool TryCombineConditionalKinds(OperandKind a, OperandKind b, ConditionalKind kind, out OperandKind combined, out int fieldType, out bool preservesInner)
        {
            (OperandKind first, OperandKind second) = a <= b ? (a, b) : (b, a);
            switch ((first, second))
            {
                // evidence/r-q104-ready-gate/dao-recordcount-fetchfailure-and-fieldtype-edges-accdb-mdb (db321fee93.a1 calls 256-297):
                // IIf(IsNull(Dec18), 0, Dec18) -> Double (7, 8); IIf(IsNull(B), 0, B) -> BigInt (16, 8);
                // IIf(IsNull(D2), '2000-01-01 00:00:00.0000000', D2) -> Text (10, 0).
                case (OperandKind.Long, OperandKind.StoredDecimal) when kind == ConditionalKind.IIf:
                    combined = OperandKind.Double;
                    fieldType = 7;
                    preservesInner = false;
                    return true;
                case (OperandKind.Long, OperandKind.BigInt) when kind == ConditionalKind.IIf:
                    combined = OperandKind.BigInt;
                    fieldType = 16;
                    preservesInner = false;
                    return true;
                case (OperandKind.Text, OperandKind.DateTime2) when kind == ConditionalKind.IIf:
                    combined = OperandKind.Text;
                    fieldType = 10;
                    preservesInner = false;
                    return true;
                // r-expr-1b/cond-iif-forms (#56/#62): IIf(True, CByte(1), CInt(1)) is 3 (Integer); both arms emit VT_I2.
                case (OperandKind.CByte, OperandKind.Integer):
                    combined = OperandKind.Integer;
                    fieldType = 3;
                    preservesInner = true;
                    return true;
                // r-expr-1b/cond-iif-forms (#80/#86 IIf(True, CInt(1), CLng(1))),
                // r-expr-1b/cond-switch-choose-forms (#205/#211 Switch(True, CByte(1), False, 2)),
                // r-fix-expr-sql/stored-null-iif (#1932/#1951 IIf(IsNull(Y), 0, Y)): narrow integer/YesNo with Long is 4 (Long).
                case (OperandKind.YesNo, OperandKind.Long):
                case (OperandKind.CByte, OperandKind.Long):
                case (OperandKind.Integer, OperandKind.Long):
                    combined = OperandKind.Long;
                    fieldType = 4;
                    preservesInner = false;
                    return true;
                // r-expr-1b/cond-iif-forms (#104/#110): IIf(True, 1, CCur(1)) is 5 (Currency).
                case (OperandKind.Long, OperandKind.Currency):
                    combined = OperandKind.Currency;
                    fieldType = 5;
                    preservesInner = false;
                    return true;
                // evidence/r-q108-ready-gate/sql-aggregates-mixed-order-and-subquery-types-accdb-mdb (3ea204a5af.a1
                // calls 1319..1331 ACCDB & 2408..2420 MDB): IIf(ID<=2, C, D) is 5 (Currency, VT_CY).
                case (OperandKind.Currency, OperandKind.Double) when kind == ConditionalKind.IIf:
                    combined = OperandKind.Currency;
                    fieldType = 5;
                    preservesInner = false;
                    return true;
                // r-expr-1b/cond-iif-forms (#8/#14, #508/#514), meta-conversion-field-types (#392/#397),
                // cond-switch-choose-forms (#489/#495), r-fix-expr-sql/stored-null-iif (#1740/#1759),
                // r-q-expr-sql/e-row-arms (#8/#27, #74/#93, #338/#357, #404/#423, #470/#489, #602/#621):
                // Integer/Long with Double/DecimalLiteral is 7 (Double).
                case (OperandKind.Integer, OperandKind.Double):
                case (OperandKind.Long, OperandKind.Double):
                case (OperandKind.Long, OperandKind.DecimalLiteral):
                    combined = OperandKind.Double;
                    fieldType = 7;
                    preservesInner = false;
                    return true;
                // r-fix-expr-sql/stored-null-iif (#1836/#1855): IIf(IsNull(DT), 0, DT) is 8 (Date).
                case (OperandKind.Long, OperandKind.Date):
                    combined = OperandKind.Date;
                    fieldType = 8;
                    preservesInner = false;
                    return true;
                // r-expr-1b/meta-memo-functions (#229/#234, #242/#247),
                // r-def-expr-sql/str-memo-versus-text-expressions (#424/#429): Text with Memo is 10 (Text, VT_BSTR).
                case (OperandKind.Text, OperandKind.Memo):
                    combined = OperandKind.Text;
                    fieldType = 10;
                    preservesInner = true;
                    return true;
                // r-expr-1/e-conditional-selection (#10/#16, #24/#30, #80/#86, #254/#265),
                // r-expr-1b/cond-iif-forms (#215/#221 Date+Text, #407/#413, #455/#461),
                // r-expr-1b/cond-switch-choose-forms (#133/#139, #441/#447, #513/#519 Decimal+Text),
                // r-fix-expr-sql/stored-null-iif (#2028/#2047 Double+Text),
                // r-q-expr-sql/e-row-arms (#206/#225, #272/#291 Double+Text): Text with Long/Double/Date/DecimalLiteral is 10 (Text).
                case (OperandKind.Long, OperandKind.Text):
                case (OperandKind.Double, OperandKind.Text):
                case (OperandKind.Date, OperandKind.Text):
                case (OperandKind.Text, OperandKind.DecimalLiteral):
                    combined = OperandKind.Text;
                    fieldType = 10;
                    preservesInner = false;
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

        private static StaticTypeResult StaticPower(StaticTypeResult left, StaticTypeResult right, bool bothInner) => (left.Kind, right.Kind) switch
        {
            // r-expr-1b/num-power-operator, r-expr-1b/meta-conversion-field-types, r-expr-1b/op-precedence,
            // r-expr-1b/op-plus-amp-precedence-and-types, r-expr-1/inv-number-conversion-financial, r-def-expr-sql/expr-operator-spellings:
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
                or (OperandKind.Text, OperandKind.Text) => new(OperandKind.Double, 7, bothInner),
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
            // r-q47-bigint-expr-edges/bi-select-arith-dao-ado-accdb, r-def-expr-sql/expr-bigint-stored-arith (#364/#369):
            // B / 2 is DAO Field.Type 16 (BigInt), while inner oleaut32 VarDiv returns VT_R8 (VarType 5).
            (OperandKind.BigInt, OperandKind.LongLiteral) => new(OperandKind.BigInt, 16, false),
            // r-fix-wire-ado/fields-meta-decimal-expressions (x3: N / 2 -> Type 131, (18,4)),
            // r-fix-wire-ado/create-fdec-dao-put & create-fdec-sql-literal (FDecS / 3, FDecI / 7 -> Type 20, VT_DECIMAL):
            (OperandKind.StoredDecimal, OperandKind.LongLiteral) when left.DecimalScale is 0 or 4 => new(OperandKind.StoredDecimal, 20, bothInner, DecimalPrecision: left.DecimalPrecision, DecimalScale: left.DecimalScale),
            _ => StaticTypeResult.Unknown,
        };

        private static StaticTypeResult StaticIntegerDivide(StaticTypeResult left, StaticTypeResult right, bool bothInner) => (left.Kind, right.Kind) switch
        {
            // r-expr-1b/meta-conversion-field-types, r-expr-1/b-intdiv-mod, r-expr-1b/arith-intdiv-mod-types, r-expr-1b/op-precedence,
            // r-sql-13b/agg-expression-composition, r-expr-1/b-fixed-point-fidelity, r-fix-expr-sql/dec-fixed-point-fidelity,
            // r-expr-1b/op-plus-amp-precedence-and-types, r-def-expr-sql/expr-operator-spellings: \ is 4 (Long).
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
                or (OperandKind.LongLiteral, OperandKind.Text)
                or (OperandKind.Text, OperandKind.Text) => new(OperandKind.Long, 4, bothInner),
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
            // r-def-expr-sql/expr-operator-spellings: Mod is 4 (Long).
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
                or (OperandKind.Date, OperandKind.LongLiteral)
                or (OperandKind.Text, OperandKind.Text) => new(OperandKind.Long, 4, bothInner),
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
                // r-expr-1/b-mixed-precedence, r-fix-expr-sql/dec-mixed-precedence, r-fix-expr-sql/dec-fixed-point-fidelity:
                // M + D and D + M are 7 (Double); inner VarAdd with Decimal can be VT_DECIMAL.
                (OperandKind.StoredDecimal, OperandKind.Double)
                    or (OperandKind.Double, OperandKind.StoredDecimal) => new(OperandKind.Double, 7, false),
                // r-fix-wire-ado/fields-meta-decimal-expressions (x1: N + 1, x5: N + N -> Type 131, (18,4)),
                // r-fix-wire-ado/create-fdec-dao-put & create-fdec-sql-literal (FDecS + 1, FDecS + FDecS, FDecI + 1 -> Type 20, VT_DECIMAL),
                // r-fix-expr-sql/dec-mixed-precedence (M + L, M + C, C + M -> Type 20, VT_DECIMAL),
                // r-fix-expr-sql/dec-fixed-point-fidelity (M + 0, M + C -> Type 20, VT_DECIMAL):
                (OperandKind.StoredDecimal, OperandKind.LongLiteral)
                    or (OperandKind.StoredDecimal, OperandKind.Long)
                    when left.DecimalScale is 0 or 4 =>
                    new(OperandKind.StoredDecimal, 20, bothInner, DecimalPrecision: left.DecimalPrecision, DecimalScale: left.DecimalScale),
                // r-fix-expr-sql/dec-mixed-precedence (M Decimal(28,4) + C / C + M -> Type 20, VT_DECIMAL):
                (OperandKind.StoredDecimal, OperandKind.Currency)
                    when left.DecimalScale == 4 =>
                    new(OperandKind.StoredDecimal, 20, bothInner, DecimalPrecision: left.DecimalPrecision, DecimalScale: left.DecimalScale),
                (OperandKind.Currency, OperandKind.StoredDecimal)
                    when right.DecimalScale == 4 =>
                    new(OperandKind.StoredDecimal, 20, bothInner, DecimalPrecision: right.DecimalPrecision, DecimalScale: right.DecimalScale),
                // r-expr-1/b-mixed-precedence (calls 10[0].1[14].1, 10[0].1[15].1: M Decimal(38,0) + C / C + M -> Type 20;
                // Vals.M is Null in that record, so InnerMatchesDao stays false and static DecimalScale stays unset):
                (OperandKind.StoredDecimal, OperandKind.Currency)
                    when left.DecimalScale == 0 =>
                    new(OperandKind.Unknown, 20, false),
                (OperandKind.Currency, OperandKind.StoredDecimal)
                    when right.DecimalScale == 0 =>
                    new(OperandKind.Unknown, 20, false),
                (OperandKind.StoredDecimal, OperandKind.StoredDecimal)
                    when (left.DecimalPrecision, left.DecimalScale) is (18, 4) or (28, 28)
                    && left.DecimalPrecision == right.DecimalPrecision
                    && left.DecimalScale == right.DecimalScale
                    => new(OperandKind.StoredDecimal, 20, bothInner, DecimalPrecision: left.DecimalPrecision, DecimalScale: left.DecimalScale),
                // r-q-expr-sql/dec-scale-compare (a + b: DECIMAL(28,4) + DECIMAL(28,20) -> Double Type 7):
                (OperandKind.StoredDecimal, OperandKind.StoredDecimal)
                    when left.DecimalPrecision == 28 && right.DecimalPrecision == 28
                    && ((left.DecimalScale == 4 && right.DecimalScale == 20) || (left.DecimalScale == 20 && right.DecimalScale == 4))
                    => new(OperandKind.Double, 7, false),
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
                // r-q-expr-sql/dec-scale-compare (a - b: DECIMAL(28,4) - DECIMAL(28,20) -> Double Type 7):
                (OperandKind.StoredDecimal, OperandKind.StoredDecimal)
                    when left.DecimalPrecision == 28 && right.DecimalPrecision == 28
                    && ((left.DecimalScale == 4 && right.DecimalScale == 20) || (left.DecimalScale == 20 && right.DecimalScale == 4))
                    => new(OperandKind.Double, 7, false),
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
                // r-expr-1b/arith-overflow-promotion, r-fix-expr-sql/dec-fixed-point-fidelity: Currency * Decimal is 7 (Double);
                // oleaut32 VarMul with Decimal returns VT_DECIMAL.
                (OperandKind.Currency, OperandKind.DecimalLiteral)
                    or (OperandKind.StoredDecimal, OperandKind.Currency) => new(OperandKind.Double, 7, false),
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
                // r-fix-wire-ado/create-fdec-dao-put & create-fdec-sql-literal (FDecS * 3, FDecI * 2 -> Type 20, VT_DECIMAL),
                // r-fix-expr-sql/dec-mixed-precedence (M * L -> Type 20, VT_DECIMAL),
                // r-fix-expr-sql/dec-fixed-point-fidelity (M * 1 -> Type 20, VT_DECIMAL):
                (OperandKind.StoredDecimal, OperandKind.LongLiteral)
                    or (OperandKind.StoredDecimal, OperandKind.Long)
                    when left.DecimalScale is 0 or 4
                    => new(OperandKind.StoredDecimal, 20, bothInner, DecimalPrecision: left.DecimalPrecision, DecimalScale: left.DecimalScale),
                // r-q-expr-sql/dec-scale-compare (a * b: DECIMAL(28,4) * DECIMAL(28,20) -> Double Type 7):
                (OperandKind.StoredDecimal, OperandKind.StoredDecimal)
                    when left.DecimalPrecision == 28 && right.DecimalPrecision == 28
                    && ((left.DecimalScale == 4 && right.DecimalScale == 20) || (left.DecimalScale == 20 && right.DecimalScale == 4))
                    => new(OperandKind.Double, 7, false),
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

        private bool TryBindRecordedIIfProjection(
            SyntaxNode root,
            Fragment fragment,
            out BoundExpression? dummyProgram,
            out IIfProjectionPlan? plan,
            out SqlFailure? failure)
        {
            dummyProgram = null;
            plan = null;
            failure = null;
            if (syntax.Predicate != SelectPredicate.All
                || syntax.GroupBy.Count > 0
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
            // evidence/r-q104-ready-gate/dao-recordcount-fetchfailure-and-fieldtype-edges-accdb-mdb (db321fee93.a1 calls 201-280, 554-588):
            // Only admit recorded shapes: IIf(cond, Bin/Ole/Guid col, Null) (either branch order) or IIf(IsNull(G)/cond, {guid}, G) (either branch order).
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
            bool isRecordedPair = (trueIsBinOrGuid && falseIsNull)
                || (falseIsBinOrGuid && trueIsNull)
                || (trueIsGuid && falseIsGuidLit)
                || (falseIsGuid && trueIsGuidLit);
            if (!isRecordedPair)
            {
                return false;
            }
            BoundExpression? condExpr = null;
            BoundExpression? isNullTarget = null;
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
                    condExpr.Dispose();
                    return false;
                }
            }
            if (Program(root.Items[1], fragment, _scope, out BoundExpression? trueBranch, allowBareBinary: true, allowBareGuid: true) is { } trueFail)
            {
                condExpr?.Dispose();
                isNullTarget?.Dispose();
                failure = trueFail;
                return true;
            }
            if (Program(root.Items[2], fragment, _scope, out BoundExpression? falseBranch, allowBareBinary: true, allowBareGuid: true) is { } falseFail)
            {
                condExpr?.Dispose();
                isNullTarget?.Dispose();
                trueBranch?.Dispose();
                failure = falseFail;
                return true;
            }
            if (Program(new SyntaxNode { Kind = SyntaxKind.Literal, Literal = LiteralKind.Null, Value = ScalarLiterals.Null }, fragment, _scope, out dummyProgram) is { } dummyFail)
            {
                condExpr?.Dispose();
                isNullTarget?.Dispose();
                trueBranch?.Dispose();
                falseBranch?.Dispose();
                failure = dummyFail;
                return true;
            }
            plan = new IIfProjectionPlan(condExpr, isNullTarget, trueBranch!, falseBranch!);
            return true;
        }

        private static bool IsNullLiteral(SyntaxNode? node) => node is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Null };

        /// <summary><c>*</c> and <c>s.*</c>: every column of the sources in field order (II-11 §2), bound once.</summary>
        private SqlFailure? Star(SelectItem item, string? skipColumn = null)
        {
            if (bound.HasMvfInnerJoin)
            {
                return Open("NotModelled.MvfInnerJoinStar", "SELECT * / table.* with an MVF .Value INNER JOIN is not recorded in evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb");
            }
            foreach (SourceSlot s in bound.SourceList)
            {
                if (item.StarSource is { } q && !string.Equals(q, s.ScopeName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (s.Subquery is { } sub)
                {
                    // r-sql-13b/union-syntax-forms call 125: SELECT * FROM (SELECT a FROM JA UNION SELECT b FROM JB) AS u WHERE u.a > 1;
                    // evidence/r-q106-ready-gate/sql-derived-tables-and-action-subqueries-accdb-mdb (a3cf534d2f.a1 calls 50-68, 141-152):
                    // SELECT d.*, T2.* and SELECT * over a derived table joined or comma-listed with another FROM source.
                    for (int i = 0; i < sub.Columns.Count; i++)
                    {
                        ResultColumn innerCol = sub.Columns[i];
                        s.ReferencedColumns![i] = true;
                        bool isBool = innerCol.FieldType == 1 || innerCol.Program.Type == StaticType.Boolean;
                        var slotBinding = new SlotBinding(EncodeDerivedSlot(s.Index, i), isBool ? VarType.Bool : DeclaredVarTypeOfFieldType(innerCol.FieldType), isBool ? StaticType.Boolean : StaticType.Value, OperandOrigin.Derived, innerCol.FieldType == 26, IsGuid: innerCol.FieldType == 15, AllowBareBinary: innerCol.FieldType is 9 or 11);
                        var schema = new FixedDerivedSlot(slotBinding);
                        BoundExpression program = BoundExpression.Bind(new SyntaxNode { Kind = SyntaxKind.Name, Text = innerCol.Name }, schema, _context, _hostContext, out ExpressionFailure? failure, allowBareBinary: true, allowBareGuid: true)!;
                        if (failure is not null)
                        {
                            return SqlFailure.Of(failure, SqlPhase.Bind, syntax.Source, item.Offset, item.Offset + 1);
                        }
                        var column = new ResultColumn(innerCol.Name, program)
                        {
                            Origin = ColumnOrigin.DerivedColumn,
                            DerivedInnerColumn = innerCol,
                            DerivedSourceIndex = s.Index,
                            DerivedColumnIndex = i,
                            TypeRule = innerCol.TypeRule,
                            FieldType = innerCol.FieldType,
                            TypeOpen = innerCol.TypeOpen,
                            Size = innerCol.Size,
                            DecimalPrecision = innerCol.DecimalPrecision,
                            DecimalScale = innerCol.DecimalScale,
                            SourceTable = innerCol.Origin == ColumnOrigin.Union ? "" : innerCol.SourceTable,
                            SourceField = innerCol.Origin == ColumnOrigin.Union ? "" : innerCol.SourceField,
                            SameTableMultiColumnSourceTable = innerCol.Origin == ColumnOrigin.Union ? null : innerCol.SameTableMultiColumnSourceTable,
                        };
                        bound.ColumnList.Add(column);
                    }
                    continue;
                }
                foreach (ColumnDescriptor c in s.Table.Columns)
                {
                    if (skipColumn is not null && string.Equals(c.Name, skipColumn, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    if (c.TypeCode == NativeTypes.Complex && (c.ExtendedFlags & 0x20) != 0)
                    {
                        continue;
                    }
                    var schema = new FixedField(new ColumnBinding(s.Index, c));
                    BoundExpression program = BoundExpression.Bind(new SyntaxNode { Kind = SyntaxKind.Name, Text = c.Name }, schema, _context, _hostContext, out ExpressionFailure? failure, allowBareBinary: true, allowBareGuid: true, allowBareComplex: true)!;
                    if (failure is not null)
                    {
                        return SqlFailure.Of(failure, SqlPhase.Bind, syntax.Source, item.Offset, item.Offset + 1);
                    }
                    var column = new ResultColumn(c.Name, program);
                    Stored(column, program.BareField!.Value);
                    bound.ColumnList.Add(column);
                }
            }
            return null;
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
                bool allowBareBinaryKey = Field(k.Syntax.Root!) is { TypeCode: NativeTypes.Binary };
                bool allowBareGuidKey = Field(k.Syntax.Root!) is { TypeCode: NativeTypes.Guid };
                _scope.TreatAliasesAsParameters = true;
                SqlFailure? kf = Program(k, _scope, out BoundExpression? key, allowBareBinary: allowBareBinaryKey, allowBareGuid: allowBareGuidKey);
                _scope.TreatAliasesAsParameters = false;
                if (kf is not null)
                {
                    return kf;
                }
                if (key!.BareField is { } field)
                {
                    if (EffectiveType(field.Column) == NativeTypes.Ole)
                    {
                        key.Dispose();
                        return Open("NotModelled.GroupByLongValue", "GROUP BY an OLE field");
                    }
                    // evidence/r-q100-ready-gate/sql-mixed-order-subquery-and-distinct-memo-accdb (d1cd977115.a1 calls 172-175):
                    // GROUP BY bare Binary (VARBINARY(32)) compares stored bytes unsigned lexicographically.
                    bound.Keys.Add(key);
                    bound.KeyMemoPrefix.Add(EffectiveType(field.Column) == NativeTypes.Memo);
                    bound.KeyCoerceToText.Add(false);
                    bound.KeyReferenced.Add(false);
                    keys.Add(k.Syntax.Root!);
                    keyTypes.Add((Declared(field.Column), EffectiveType(field.Column) == NativeTypes.Boolean ? StaticType.Boolean : StaticType.Value));
                    keyFieldTypes.Add(field);
                    keyStaticTypes.Add(default);
                }
                else if (!key.UsesSubqueries)
                {
                    if (IsThreeWayMixedIIf(k.Syntax.Root!))
                    {
                        // evidence/r-q108-ready-gate/sql-aggregates-mixed-order-and-subquery-types-accdb-mdb (3ea204a5af.a1
                        // calls 1340 ACCDB & 2429 MDB): GROUP BY over 3-way nested IIf (Long + Text + Date) fails 3464.
                        key.Dispose();
                        return SqlFailure.Ace(SqlPhase.Bind, 3464, SqlMessages.DataTypeMismatch);
                    }
                    // r-q53-conv-abspos-subq-loc/groupby-expr-decagg-dao-*, subq-grp-decagg-ado-*,
                    // r-sql-13b/group-expression-forms (v Mod 2, UCase(h), g & '', IIf(...), v > 5, 'k', 1 + 1, Null, r, 1, g + 0):
                    // admit non-subquery GROUP BY expressions; projected static-type check runs only if the key is projected in SELECT.
                    StaticTypeResult st = StaticTypeOf(k.Syntax.Root!, null);
                    // evidence/r-q77-lab-ready-gate/compactor-complex-self-fk-insert-select-and-group-expr (354891b4ce.a1 calls 199-205):
                    // admit projected GROUP BY DatePart(...) (DAO Field.Type = 4 Long; SelectCursor projects VT_I2 -> VT_I4).
                    bool isDatePart = k.Syntax.Root is { Kind: SyntaxKind.Call, Text: { } fn }
                        && fn.Equals("DatePart", StringComparison.OrdinalIgnoreCase)
                        && st.FieldType == 4;
                    // evidence/r-q108-ready-gate/sql-aggregates-mixed-order-and-subquery-types-accdb-mdb (3ea204a5af.a1
                    // calls 1358 ACCDB & 2447 MDB): GROUP BY IIf(ID<=2, 10, 'abc') coerces group keys to Text (FieldType 10).
                    bool isMixedTextGroupKey = IsMixedTextIIf(k.Syntax.Root!) && st.FieldType == 10;
                    bool knownProjected = st.FieldType is int ft and (3 or 4 or 10)
                        && (st.InnerMatchesDao || isDatePart || isMixedTextGroupKey)
                        && !key.UsesSlots;
                    bool derivedMemoPrefix = false;
                    if (!knownProjected
                        && key.BareSlot is int derivedSlot
                        && derivedSlot >= DerivedSlot0
                        && derivedSlot < ComplexSlot0
                        && DecodeDerivedSlot(derivedSlot) is (int kSrc, int kCol)
                        && kSrc < bound.SourceList.Count
                        && bound.SourceList[kSrc].Subquery is { } derivedSubq)
                    {
                        ResultColumn inner = derivedSubq.Columns[kCol];
                        // r-q2-expr-sql/fold-many-FG calls 19, 23[0].1[0]: grouping by and projecting a Double aggregate from a derived subquery (Type 7, Size 8).
                        if (inner.TypeRule == ColumnTypeRule.Bound && inner.FieldType == 7 && inner.Origin == ColumnOrigin.Aggregate)
                        {
                            st = new StaticTypeResult(OperandKind.Double, 7, true);
                            knownProjected = true;
                        }
                        // r-sql-13b/memo-distinct-scope call 15: grouping by and projecting a Long base column from a derived subquery
                        // (`SELECT p, Count(*) AS n FROM (SELECT DISTINCT p, m FROM MMP) GROUP BY p ORDER BY p`, Type 4, Size 4).
                        else if (inner.TypeRule == ColumnTypeRule.Bound && inner.FieldType == 4 && inner.Origin == ColumnOrigin.BaseColumn)
                        {
                            st = new StaticTypeResult(OperandKind.Long, 4, true);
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
                    bound.Keys.Add(key);
                    bound.KeyMemoPrefix.Add(derivedMemoPrefix);
                    bound.KeyCoerceToText.Add(isMixedTextGroupKey);
                    bound.KeyReferenced.Add(false);
                    keys.Add(k.Syntax.Root!);
                    keyTypes.Add((knownProjected ? (st.FieldType switch { 3 => VarType.I2, 4 => VarType.I4, 7 => VarType.R8, _ => VarType.Bstr }) : VarType.Empty, StaticType.Value));
                    keyFieldTypes.Add(null);
                    keyStaticTypes.Add(knownProjected ? st : default);
                }
                else
                {
                    key.Dispose();
                    return Open("NotModelled.GroupByExpression", "a GROUP BY key containing a subquery");
                }
            }
            return null;
        }

        private SqlFailure? BindGroupedColumnMetadata(
            ref ResultColumn column,
            string? explicitAlias,
            SyntaxNode root,
            BoundExpression program,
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
                        // evidence/r-q100-ready-gate/sql-mixed-order-subquery-and-distinct-memo-accdb (d1cd977115.a1 calls 201-204):
                        // a GROUP BY key drawn directly from a derived table inherits its derived column's type and size
                        // for recorded scalar types and base-column Memo (OLE/Binary/unprobed types stay refused).
                        ResultColumn innerCol = keySubq.Columns[mCol];
                        bool isRecordedDerivedGroupKey = innerCol.TypeRule == ColumnTypeRule.Bound
                            && (innerCol.FieldType is (3 or 4 or 5 or 7 or 10 or 20)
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
                        // r-sql-13b/group-expression-forms: projected GROUP BY expression key.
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
                        column.Size = ft switch { 3 => 2, 4 => 4, 7 => 8, 10 => 0, _ => null };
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
                SqlFailure? of = Program(orderExpr, output, out BoundExpression? key, allowBareBinary: isBinaryOrder, allowBareGuid: isGuidOrder);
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
                    key.Dispose();
                    return Open("NotModelled.LongValueOrder", "ORDER BY over a Memo expression or aggregate in a grouped SELECT");
                }
                bound.Order.Add(new OrderKey(key!, o.Descending, memoPrefix, IsMixedTextIIf(orderRoot), isGuidOrder));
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
                if (Program(item.Expression, output, out BoundExpression? program, allowBareBinary: true, allowBareGuid: true) is { } f)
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
                bool hasAggregate = Walk(having.Syntax.Root!).Any(n => AggregateOf(n) is not null);
                if (keys.Count == 0 && !hasAggregate && Walk(having.Syntax.Root!).Any(n => n.Kind == SyntaxKind.Name))
                {
                    if (syntax.Where is not null)
                    {
                        return Open("NotModelled.HavingField", "HAVING over a field without GROUP BY alongside a WHERE clause");
                    }
                    // r-sql-13b/group-aggregate-placement call 45: SELECT Count(*) AS n FROM GA HAVING v > 3
                    // applies the aggregate-free HAVING predicate as a pre-aggregation row filter (returns n = 6).
                    _scope.InWhere = true;
                    SqlFailure? hwf = Program(having, _scope, out BoundExpression? hw);
                    _scope.InWhere = false;
                    if (hwf is not null)
                    {
                        return hwf;
                    }
                    bound.SetWhere(hw!);
                }
                else
                {
                    if (keys.Count == 0 && Walk(having.Syntax.Root!).Any(n => n.Kind == SyntaxKind.Name && !Walk(having.Syntax.Root!).Any(a => AggregateOf(a) is not null && Walk(a).Contains(n))))
                    {
                        return Open("NotModelled.HavingField", "HAVING mixing an ungrouped field and an aggregate without GROUP BY");
                    }
                    output.Item = having.Text(syntax.Source);
                    _scope.TreatAliasesAsParameters = true;
                    SqlFailure? hf = Program(having, output, out BoundExpression? h);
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
                if (Program(item.Expression, output, out BoundExpression? program) is { } f)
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
            if (Program(xtab.Transform, output, out BoundExpression? transformProgram) is { } tf)
            {
                return tf;
            }
            output.Item = null;
            var transformTemplate = new ResultColumn(transformName, transformProgram!, xtab.Transform.Syntax.Root);
            if (BindGroupedColumnMetadata(ref transformTemplate, xtab.TransformAlias ?? transformName, xtab.Transform.Syntax.Root!, transformProgram!, keys, keyFieldTypes, keyStaticTypes, output) is { } tmf)
            {
                transformProgram!.Dispose();
                return tmf;
            }
            transformTemplate.SourceTable = "";
            transformTemplate.SourceField = "";
            transformTemplate.IsCrosstabPivot = true;

            _scope.TreatAliasesAsParameters = true;
            SqlFailure? pf = Program(xtab.Pivot, _scope, out BoundExpression? pivotProgram);
            _scope.TreatAliasesAsParameters = false;
            if (pf is not null)
            {
                transformProgram!.Dispose();
                return pf;
            }
            if (pivotProgram!.UsesSubqueries)
            {
                transformProgram!.Dispose();
                pivotProgram.Dispose();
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

            // r-sql-13b/pivot-parameter-positions #142/#144/#155: crosstab queries do not infer undeclared parameters;
            // unresolved names fail 3070 ("does not recognize '<name>' as a valid field name or expression.").
            foreach (QueryParameter p in bound.ParameterList)
            {
                if (!p.Declared)
                {
                    transformProgram!.Dispose();
                    pivotProgram.Dispose();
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
                        transformProgram!.Dispose();
                        pivotProgram.Dispose();
                        return SqlFailure.Ace(SqlPhase.Bind, 3104, $"Cannot specify fixed column heading '{seenHeadings[entry.Heading]}' in a crosstab query more than once.");
                    }
                    pivotIn.Add(entry);
                }
                int totalCols = rowHeadingCount + pivotIn.Count;
                if (totalCols > 255)
                {
                    transformProgram!.Dispose();
                    pivotProgram.Dispose();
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
        /// Compute static ADO/OLE DB Decimal Precision &amp; NumericScale for expression shapes decided by retained records
        /// (r-fix-wire-ado/fields-meta-decimal-expressions, r-ado-1b/fields-meta-expressions), never inspecting runtime row values.
        /// </summary>
        private static void AssignStaticDecimalMetadata(ResultColumn column, SyntaxNode root, OperandKind resultKind)
        {
            // Bare Decimal literal (e.g. 1.5 -> Precision=28, Scale=1; r-ado-1b/fields-meta-expressions e14).
            if (root is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number, Value.Vt: (ushort)VarType.Decimal }
                && TryDecimalLiteralScale(root.Text, out byte litScale))
            {
                column.DecimalPrecision = 28;
                column.DecimalScale = litScale;
                return;
            }
            // Stored Decimal unary negation (-N) or binary arithmetic over stored Decimal column(s) with identical (P, S)
            // (r-fix-wire-ado/fields-meta-decimal-expressions x1/x3/x4/x5: Precision=18, Scale=4).
            if (resultKind == OperandKind.StoredDecimal && column.Program.Fields.Count > 0)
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
                        return; // mixed precision/scale not recorded
                    }
                }
                if (stored is not null)
                {
                    column.DecimalPrecision = stored.NumericPrecision;
                    column.DecimalScale = stored.NumericScale;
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
            // evidence/r-q104-ready-gate/dao-recordcount-fetchfailure-and-fieldtype-edges-accdb-mdb (db321fee93.a1 calls 413-462, 591-592):
            // COUNT(col) admits Binary/VarBinary and LongBinary/Ole columns on ACCDB and Jet 4 MDB;
            // Sum/Avg/Min/Max on Ole still fail 3115 and on Binary still fail 3464 below.
            bool allowBareBinaryArg = Field(node.Items[0]) is { TypeCode: NativeTypes.Binary }
                || (kind == AggregateKind.Count && Field(node.Items[0]) is { TypeCode: NativeTypes.Ole });
            if (Program(node.Items[0], fragment, _scope, out BoundExpression? argument, allowBareBinary: allowBareBinaryArg, allowBareGuid: node.Items[0].Kind == SyntaxKind.Name) is { } f)
            {
                return f;
            }
            if (kind == AggregateKind.Count)
            {
                bound.Aggregates.Add(new AggregateSpec(kind, node, argument, VarType.I4, 4, argument!.BareField?.Column));
                return null;
            }
            if (argument!.BareField is not { } field)
            {
                if (ExpressionAggregateRule(kind, node.Items[0], argument) is not { } er)
                {
                    argument.Dispose();
                    return Open("NotModelled.AggregateArgumentType", $"{node.Text} of an expression: no recorded rule for its kind and static type");
                }
                bound.Aggregates.Add(new AggregateSpec(kind, node, argument, er.Result, er.Type, floatingInput: er.Floating, decimalSumToDouble: er.DecimalSumToDouble));
                return null;
            }
            byte t = field.Column.CalculatedResultType ?? field.Column.TypeCode;
            if ((t is NativeTypes.Memo or NativeTypes.Ole && kind is AggregateKind.Sum or AggregateKind.Avg or AggregateKind.Min or AggregateKind.Max)
                || (t == NativeTypes.Memo && kind is AggregateKind.StDev or AggregateKind.StDevP or AggregateKind.Var or AggregateKind.VarP))
            {
                argument.Dispose();
                // qualified.md SQL-AGG: Min/Max/Sum(Memo) fail 3115 (r-sql-13b/agg-yesno-memo-guid);
                // evidence/r-q100-ready-gate/expr-agg-types-and-indexed-like-accdb (c4f1f292cf.a1 calls 108-113) and
                // evidence/r-q108-ready-gate/sql-aggregates-mixed-order-and-subquery-types-accdb-mdb (3ea204a5af.a1):
                // Sum/Avg/Min/Max/StDev/StDevP/Var/VarP(Memo) fail 3115.
                return SqlFailure.Ace(SqlPhase.Bind, 3115, $"Cannot have Memo, OLE, or Hyperlink Object fields in aggregate argument ({node.Items[0].Text}).");
            }
            if (t == NativeTypes.ExtendedDateTime && kind is AggregateKind.Sum or AggregateKind.Avg or AggregateKind.StDev or AggregateKind.StDevP or AggregateKind.Var or AggregateKind.VarP)
            {
                argument.Dispose();
                // evidence/r-q49-dt2-draftprops/dt2-select-aggregates-dao-ado-accdb and
                // evidence/r-q108-ready-gate/sql-aggregates-mixed-order-and-subquery-types-accdb-mdb (3ea204a5af.a1):
                // SUM/AVG/STDEV/STDEVP/VAR/VARP(DT2) fail 3464.
                return SqlFailure.Ace(SqlPhase.Bind, 3464, SqlMessages.DataTypeMismatch);
            }
            if (t == NativeTypes.Binary && kind is AggregateKind.Sum or AggregateKind.Avg or AggregateKind.StDev or AggregateKind.StDevP or AggregateKind.Var or AggregateKind.VarP)
            {
                argument.Dispose();
                // evidence/r-q100-ready-gate/expr-agg-types-and-indexed-like-accdb (c4f1f292cf.a1 calls 130-133) and
                // evidence/r-q108-ready-gate/sql-aggregates-mixed-order-and-subquery-types-accdb-mdb (3ea204a5af.a1):
                // Sum/Avg/StDev/StDevP/Var/VarP(Binary) fail 3464.
                return SqlFailure.Ace(SqlPhase.Bind, 3464, SqlMessages.DataTypeMismatch);
            }
            if (t == NativeTypes.Guid && kind is AggregateKind.Sum or AggregateKind.Avg or AggregateKind.StDev or AggregateKind.StDevP or AggregateKind.Var or AggregateKind.VarP)
            {
                argument.Dispose();
                // r-sql-13b/agg-yesno-memo-guid #85, evidence/r-q100-ready-gate/expr-agg-types-and-indexed-like-accdb (c4f1f292cf.a1 calls 120-123), and
                // evidence/r-q108-ready-gate/sql-aggregates-mixed-order-and-subquery-types-accdb-mdb (3ea204a5af.a1):
                // Sum/Avg/StDev/StDevP/Var/VarP(GUID) fail ACE 3600 ("Aggregation expressions cannot use GUIDs.").
                return SqlFailure.Ace(SqlPhase.Bind, 3600, "Aggregation expressions cannot use GUIDs.");
            }
            if (t == NativeTypes.Numeric && field.Column.CalculatedResultType is null && field.Column.NumericPrecision <= 28
                && kind is AggregateKind.Var or AggregateKind.VarP or AggregateKind.StDev or AggregateKind.StDevP
                && field.Column.NumericScale is not (<= 4 or 20))
            {
                argument.Dispose();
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
                // r-dec-read/{accdb,mdb}-daofield-{dao-put,sql-literal} (calls 186/97: non-empty table fails 3464 at open) and
                // r-dec-read/{accdb,mdb}-daofield-ado-put (call 181: empty table returns Null): DAO CreateField(20) Precision-38 Scale-0
                // DECIMAL admits SUM/MIN/MAX to execution where SelectCursor.Step applies the exact empty-vs-non-null rule.
                AggregateKind.Sum or AggregateKind.Min or AggregateKind.Max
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
                argument.Dispose();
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

        private string CallText(SyntaxNode node, Fragment fragment)
        {
            if (node.Offset >= 0 && node.CloseOffset >= node.Offset && node.CloseOffset < syntax.Source.Length)
            {
                return syntax.Source[node.Offset..(node.CloseOffset + 1)].Trim();
            }
            return fragment.Text(syntax.Source).Trim();
        }

        private (SubqueryBinding? Binding, ExpressionFailure? Failure) BindEmbeddedSubquery(SyntaxNode node, ExpressionSchema enclosingScope, OperandContract leftContract) =>
            BindEmbeddedSubquery(node, enclosingScope, leftContract, leftIsGuid: false, leftIsExtendedDateTime: false, allowGuidScalar: false);

        private (SubqueryBinding? Binding, ExpressionFailure? Failure) BindEmbeddedSubquery(
            SyntaxNode node,
            ExpressionSchema enclosingScope,
            OperandContract leftContract,
            bool leftIsGuid,
            bool leftIsExtendedDateTime,
            bool allowGuidScalar)
        {
            CorrelatedExistsTopPlacement existsTopPlacement =
                _topLevelWhereExists is { } target && ReferenceEquals(target.Node, node)
                    ? target.Placement
                    : CorrelatedExistsTopPlacement.None;
            return BindEmbeddedSubqueryCore(
                node,
                enclosingScope,
                leftContract,
                bound.ParameterList,
                bound.Subqueries,
                database,
                _context.Ansi92Like,
                _hostContext,
                _bindContext,
                existsTopPlacement,
                leftIsGuid,
                leftIsExtendedDateTime,
                allowGuidScalar);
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
        private (VarType Result, int Type, bool Floating, bool DecimalSumToDouble)? ExpressionAggregateRule(AggregateKind kind, SyntaxNode root, BoundExpression argument)
        {
            if (argument.BareSlot is int slot && slot >= DerivedSlot0 && slot < ComplexSlot0)
            {
                (int aggSrc, int aggCol) = DecodeDerivedSlot(slot);
                ResultColumn inner = bound.SourceList[aggSrc].Subquery!.Columns[aggCol];
                if (inner.TypeRule != ColumnTypeRule.Bound)
                {
                    return null;
                }
                return (kind, inner.FieldType) switch
                {
                    // r-par-1/err-aggregate-and-groups, r-fix-expr-sql/fold-double-routes-materialized call 331 (QFoDesc):
                    // Sum and Avg over a Double derived-table column return Double (Type 7, Size 8).
                    (AggregateKind.Sum or AggregateKind.Avg, 7) => (VarType.R8, 7, true, false),
                    // evidence/r-q79-ready-gate/derived-table-aggregates-truth-table (64115f5026.a1 calls 13, 17, 25, 29):
                    // Sum, Avg, Min, Max over a Currency base column from a derived subquery or saved query return Currency (Type 5, Size 8).
                    (AggregateKind.Sum or AggregateKind.Avg or AggregateKind.Min or AggregateKind.Max, 5) when inner.Origin == ColumnOrigin.BaseColumn => (VarType.Currency, 5, false, false),
                    // r-sql-13b/pivot-clause-forms call 155; evidence/r-q79-ready-gate/derived-table-aggregates-truth-table (64115f5026.a1 calls 13, 17):
                    // Sum over Long/Short/Byte and Avg over Long base columns from a derived subquery or saved query return Double (Type 7, Size 8).
                    (AggregateKind.Sum, 2 or 3 or 4) when inner.Origin == ColumnOrigin.BaseColumn => (VarType.R8, 7, false, false),
                    (AggregateKind.Avg, 4) when inner.Origin == ColumnOrigin.BaseColumn => (VarType.R8, 7, false, false),
                    // evidence/r-q79-ready-gate/derived-table-aggregates-truth-table (64115f5026.a1 calls 13, 17):
                    // Sum over a Single base column from a derived subquery or saved query returns Double (Type 7, Size 8, floating input).
                    (AggregateKind.Sum, 6) when inner.Origin == ColumnOrigin.BaseColumn => (VarType.R8, 7, true, false),
                    // r-par-1/fold-double-large-var, fold-double-routes-var-minmax: Var/VarP/StDev/StDevP over a Double derived column
                    // (floatingInput: true so FeedOrderOpen refuses derived ORDER BY whose ACE feed order is unrecorded).
                    (AggregateKind.Var or AggregateKind.VarP or AggregateKind.StDev or AggregateKind.StDevP, 7) => (VarType.R8, 7, true, false),
                    // r-q2-expr-sql/fold-many-FG calls 19, 23[0].1[2..3]; evidence/r-q79-ready-gate/derived-table-aggregates-truth-table (64115f5026.a1 calls 13, 17):
                    // Min/Max over a Long base, aggregate, or GroupKey column from a derived subquery returns Long (Type 4, Size 4).
                    (AggregateKind.Min or AggregateKind.Max, 4) when inner.Origin is ColumnOrigin.BaseColumn or ColumnOrigin.Aggregate or ColumnOrigin.GroupKey => (VarType.I4, 4, false, false),
                    // r-par-1/fold-double-routes-var-minmax (928e360f9b.a1 calls 35..85):
                    // Min/Max over a Double base column from a derived subquery return Double (Type 7, Size 8).
                    (AggregateKind.Min or AggregateKind.Max, 7) when inner.Origin == ColumnOrigin.BaseColumn => (VarType.R8, 7, false, false),
                    // evidence/r-q79-ready-gate/derived-table-aggregates-truth-table (64115f5026.a1 calls 13, 17):
                    // Min/Max over DateTime (Type 8, Size 8) and Text (Type 10, Size 0) base columns from a derived subquery or saved query.
                    (AggregateKind.Min or AggregateKind.Max, 8) when inner.Origin == ColumnOrigin.BaseColumn => (VarType.Date, 8, false, false),
                    (AggregateKind.Min or AggregateKind.Max, 10) when inner.Origin == ColumnOrigin.BaseColumn => (VarType.Bstr, 10, false, false),
                    // r-sql-1/agg-first-last call 26: First/Last over a Double base column from a derived subquery returns Double (Type 7, Size 8;
                    // floatingInput: true so FeedOrderOpen refuses non-elided derived ORDER BY shapes).
                    (AggregateKind.First or AggregateKind.Last, 7) when inner.Origin == ColumnOrigin.BaseColumn => (VarType.R8, 7, true, false),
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
            StaticTypeResult s = StaticTypeOf(root, null);
            return (kind, s.FieldType) switch
            {
                // evidence/r-q108-ready-gate/sql-aggregates-mixed-order-and-subquery-types-accdb-mdb (3ea204a5af.a1
                // calls 1249 ACCDB & 2338 MDB): Sum(Null) returns Double (Type 7, Size 8, VT_NULL).
                (AggregateKind.Sum, null) when root is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Null } => (VarType.R8, 7, false, false),
                // r-sql-1/agg-arg-kinds call 6: Sum(True) -> Double (7), Sum(2.5) -> Decimal (20), Sum('3') -> Double (7).
                (AggregateKind.Sum, 3) when s.InnerMatchesDao && s.Kind == OperandKind.BooleanLiteral => (VarType.R8, 7, false, false),
                // r-sql-1/agg-arg-kinds call 6 (Sum(2.5) -> Decimal 20):
                (AggregateKind.Sum, 20) when s.InnerMatchesDao && s.Kind == OperandKind.DecimalLiteral => (VarType.Decimal, 20, false, false),
                // r-par-1/fold-decimal-avg-var-forms (FD scale 4: Sum(x * 1) -> Decimal 20),
                // r-fix-expr-sql/fold-decimal-avg-var-forms (FD0 scale 0: Sum(x * 1) -> Decimal 20, 3761 on >28 digits):
                (AggregateKind.Sum, 20) when s.InnerMatchesDao
                    && s.Kind == OperandKind.StoredDecimal
                    && s.DecimalPrecision <= 28
                    && s.DecimalScale is 0 or 4
                    && root is { Kind: SyntaxKind.Binary, Operation: ScalarOperation.Multiply, Left: { } ml0, Right: { } mr0 }
                    && OperandOf(ml0, null) is { Kind: OperandKind.StoredDecimal, DecimalPrecision: <= 28, DecimalScale: 0 or 4 }
                    && OperandOf(mr0, null) is { Kind: OperandKind.LongLiteral } => (VarType.Decimal, 20, false, false),
                (AggregateKind.Sum, 10) when root is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Text } => (VarType.R8, 7, false, false),
                (AggregateKind.Sum or AggregateKind.Avg, 4) when s.InnerMatchesDao => (VarType.R8, 7, false, false),
                // r-fix-expr-sql/fold-decimal-avg-var-forms (FD20 DECIMAL(28,20): calls 331, 421, 511):
                // Sum(x * 1) over DECIMAL(28, 20) accumulates in exact Decimal and publishes as Double (7, VT_R8 0.6 on g=2),
                // leaving bare projection M28_20 * 1 unrecorded.
                (AggregateKind.Sum, null) when root is { Kind: SyntaxKind.Binary, Operation: ScalarOperation.Multiply, Left: { } ml, Right: { } mr }
                    && OperandOf(ml, null) is { Kind: OperandKind.StoredDecimal, DecimalPrecision: 28, DecimalScale: 20 }
                    && OperandOf(mr, null) is { Kind: OperandKind.LongLiteral } => (VarType.R8, 7, false, true),
                // evidence/r-q75-lab-ready-gate/maketable-computed-join-aggs-and-derived-join-accdb (f3a72f48de.a1 call 53):
                // SUM(C.Val * 1.5) over a join (Double * DecimalLiteral, InnerMatchesDao == false) binds as Double (7) with Floating = true.
                (AggregateKind.Sum, 7) when s.InnerMatchesDao || (s.Kind == OperandKind.Double && root is { Kind: SyntaxKind.Binary, Operation: ScalarOperation.Multiply } && argument.Fields.Count > 0) => (VarType.R8, 7, true, false),
                (AggregateKind.Sum or AggregateKind.Avg, 7) when s.InnerMatchesDao => (VarType.R8, 7, true, false),
                (AggregateKind.Sum or AggregateKind.Avg or AggregateKind.Min or AggregateKind.Max, 5) when s.InnerMatchesDao => (VarType.Currency, 5, false, false),
                (AggregateKind.Min or AggregateKind.Max, 4) when s.InnerMatchesDao => (VarType.I4, 4, false, false),
                (AggregateKind.Min or AggregateKind.Max, 7) when s.InnerMatchesDao => (VarType.R8, 7, false, false),
                (AggregateKind.Min or AggregateKind.Max, 10) when s.InnerMatchesDao => (VarType.Bstr, 10, false, false),
                _ => null,
            };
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

    internal static bool IsDomainFunctionName(string name) =>
        name.Equals("DLookup", StringComparison.OrdinalIgnoreCase)
        || name.Equals("DCount", StringComparison.OrdinalIgnoreCase)
        || name.Equals("DSum", StringComparison.OrdinalIgnoreCase)
        || name.Equals("DMin", StringComparison.OrdinalIgnoreCase)
        || name.Equals("DMax", StringComparison.OrdinalIgnoreCase)
        || name.Equals("DAvg", StringComparison.OrdinalIgnoreCase)
        || name.Equals("DFirst", StringComparison.OrdinalIgnoreCase)
        || name.Equals("DLast", StringComparison.OrdinalIgnoreCase)
        || name.Equals("DStDev", StringComparison.OrdinalIgnoreCase)
        || name.Equals("DStDevP", StringComparison.OrdinalIgnoreCase)
        || name.Equals("DVar", StringComparison.OrdinalIgnoreCase)
        || name.Equals("DVarP", StringComparison.OrdinalIgnoreCase);

    internal static (SubqueryBinding? Binding, ExpressionFailure? Failure) BindEmbeddedSubqueryCore(
        SyntaxNode node,
        ExpressionSchema enclosingScope,
        OperandContract leftContract,
        List<QueryParameter> parameters,
        List<BoundSubquery> subqueries,
        ISqlDatabase database,
        bool ansi92Like = false,
        ExpressionHostContext? hostContext = null,
        SqlBindContext? bindContext = null,
        CorrelatedExistsTopPlacement existsTopPlacement = CorrelatedExistsTopPlacement.None,
        bool leftIsGuid = false,
        bool leftIsExtendedDateTime = false,
        bool allowGuidScalar = false)
    {
        if (node.Subquery is not SelectSyntax subSyntax)
        {
            return (null, ExpressionFailure.Open(ExpressionPhase.Bind, "NotModelled.Subquery", "missing parsed subquery syntax"));
        }
        if (subSyntax.IsUnion)
        {
            // r-sql-13b/sub-in-list-null-forms #487, union-syntax-forms #503, #520: UNION inside an embedded subquery fails 3787.
            return (null, ExpressionFailure.Ace(ExpressionPhase.Bind, 3787, "This operation is not allowed in subqueries.") with { Site = node.Offset });
        }
        SubqueryKind kind = node.Kind switch
        {
            SyntaxKind.Subquery => SubqueryKind.Scalar,
            SyntaxKind.Exists => SubqueryKind.Exists,
            SyntaxKind.InSubquery => node.Negated ? SubqueryKind.NotIn : SubqueryKind.In,
            SyntaxKind.QuantifiedComparison => node.QuantifierAll ? SubqueryKind.All : SubqueryKind.Any,
            _ => SubqueryKind.Scalar,
        };
        var outerBindings = new List<OuterBinding>();
        ExpressionContext chainCtx = ansi92Like ? database.Context.WithAnsi92Like(true) : database.Context;
        ExpressionHostContext? effectiveHostContext = hostContext ?? database.HostContext;
        var chain = new OuterScopeChain(enclosingScope, chainCtx, outerBindings, effectiveHostContext);
        BoundSelect? subPlan = BindSubquery(subSyntax, database, parameters, chain, out SqlFailure? subFailure, ansi92Like: ansi92Like, hostContext: effectiveHostContext, bindContext: bindContext?.Nested());
        if (subPlan is null)
        {
            foreach (OuterBinding ob in outerBindings)
            {
                ob.Expression.Dispose();
            }
            ExpressionFailure ef = subFailure!.IsNotModelled
                ? ExpressionFailure.Open(ExpressionPhase.Bind, subFailure.NotModelled!, subFailure.Message) with { Site = node.Offset }
                : ExpressionFailure.Ace(ExpressionPhase.Bind, subFailure.Number, subFailure.Message) with { Site = node.Offset };
            return (null, ef);
        }
        if (kind != SubqueryKind.Exists && subPlan.Columns.Count != 1)
        {
            subPlan.Dispose();
            foreach (OuterBinding ob in outerBindings)
            {
                ob.Expression.Dispose();
            }
            // r-q53-conv-abspos-subq-loc/subq-in-exists-dao-*, r-sql-1/sub-scalar: non-EXISTS subquery with >1 column fails 3306.
            return (null, ExpressionFailure.Ace(ExpressionPhase.Bind, 3306, SqlMessages.SubqueryMultipleColumns) with { Site = node.Offset });
        }
        if (kind != SubqueryKind.Exists
            && (subPlan.Columns[0].FieldType is 11 or 12
                || (subPlan.Columns[0].SourceColumn?.Column is { } subCol && EffectiveType(subCol) is NativeTypes.Memo or NativeTypes.Ole)))
        {
            string colName = subPlan.Columns[0].Name;
            subPlan.Dispose();
            foreach (OuterBinding ob in outerBindings)
            {
                ob.Expression.Dispose();
            }
            // r-sql-13b/memo-compare-scope #612, #629: Memo/OLE column in non-EXISTS subquery fails 3342.
            return (null, ExpressionFailure.Ace(ExpressionPhase.Bind, 3342, $"Invalid Memo, OLE, or Hyperlink Object in subquery '{colName}'.") with { Site = node.Offset });
        }
        bool subIsGuid = kind != SubqueryKind.Exists
            && (subPlan.Columns[0].FieldType == 15
                || subPlan.Columns[0].SourceColumn?.Column.TypeCode == NativeTypes.Guid);
        if (subIsGuid)
        {
            // evidence/r-q108-ready-gate/sql-aggregates-mixed-order-and-subquery-types-accdb-mdb (3ea204a5af.a1
            // calls 1398..1414 ACCDB & 2487..2503 MDB): admit GUID IN (SELECT G ...) when left is a GUID field,
            // and GUID scalar subquery strictly inside WHERE <guid> = (<scalar>); NOT IN, ANY, ALL, and non-WHERE
            // GUID scalar subqueries stay NotModelled.FieldType.
            bool admittedGuidSubquery = (kind == SubqueryKind.In && leftIsGuid)
                || (kind == SubqueryKind.Scalar && allowGuidScalar);
            if (!admittedGuidSubquery)
            {
                string colName = subPlan.Columns[0].Name;
                subPlan.Dispose();
                foreach (OuterBinding ob in outerBindings)
                {
                    ob.Expression.Dispose();
                }
                return (null, ExpressionFailure.Open(ExpressionPhase.Bind, "NotModelled.FieldType", $"GUID field '{colName}' in a subquery") with { Site = node.Offset });
            }
        }
        else if (leftIsGuid && kind != SubqueryKind.Exists)
        {
            string colName = subPlan.Columns[0].Name;
            subPlan.Dispose();
            foreach (OuterBinding ob in outerBindings)
            {
                ob.Expression.Dispose();
            }
            return (null, ExpressionFailure.Open(ExpressionPhase.Bind, "NotModelled.FieldType", $"GUID left operand against non-GUID column '{colName}' in a {kind} subquery") with { Site = node.Offset });
        }
        bool subIsDt2 = kind != SubqueryKind.Exists && subPlan.Columns[0].FieldType == 26;
        if (kind is SubqueryKind.In or SubqueryKind.NotIn or SubqueryKind.Any or SubqueryKind.All
            && (subIsDt2 || leftContract.Declared == (VarType.Array | VarType.UI1)))
        {
            // evidence/r-q108-ready-gate/sql-aggregates-mixed-order-and-subquery-types-accdb-mdb (3ea204a5af.a1 call 1416 ACCDB):
            // admit DATETIME2 IN (SELECT DT2 ...) when both sides are DATETIME2; NOT IN, ANY, ALL, and mixed types stay refused.
            bool admittedDt2In = kind == SubqueryKind.In && subIsDt2 && leftIsExtendedDateTime;
            if (!admittedDt2In)
            {
                string colName = subPlan.Columns[0].Name;
                subPlan.Dispose();
                foreach (OuterBinding ob in outerBindings)
                {
                    ob.Expression.Dispose();
                }
                return (null, ExpressionFailure.Open(ExpressionPhase.Bind, "NotModelled.FieldType", $"DATETIME2 operand or column '{colName}' in a {kind} subquery") with { Site = node.Offset });
            }
        }
        DecorrelatedExistsTop? decorrelatedTop = null;
        if (kind == SubqueryKind.Exists && outerBindings.Count > 0 && subPlan.Top is not null)
        {
            ExpressionFailure? existsTopFailure = TryBindCorrelatedExistsTop(
                subSyntax,
                subPlan,
                outerBindings,
                chain,
                parameters,
                effectiveHostContext,
                existsTopPlacement,
                node.Offset,
                out decorrelatedTop);
            if (existsTopFailure is not null)
            {
                subPlan.Dispose();
                foreach (OuterBinding ob in outerBindings)
                {
                    ob.Expression.Dispose();
                }
                return (null, existsTopFailure);
            }
        }
        ScalarOperation comparison = kind switch
        {
            SubqueryKind.In or SubqueryKind.NotIn => ScalarOperation.Equal,
            SubqueryKind.Any or SubqueryKind.All => node.Operation,
            _ => default,
        };
        OperandContract rightContract = OperandContract.Expression;
        if (kind is SubqueryKind.In or SubqueryKind.NotIn or SubqueryKind.Any or SubqueryKind.All)
        {
            ResultColumn c0 = subPlan.Columns[0];
            if (c0.Origin == ColumnOrigin.BaseColumn && c0.SourceColumn is { Column: { } col })
            {
                rightContract = new OperandContract(OperandOrigin.Field, DeclaredVarTypeOfColumn(col));
            }
            else if (c0.FieldType is int ft)
            {
                rightContract = new OperandContract(OperandOrigin.Expression, DeclaredVarTypeOfFieldType(ft));
            }
        }
        int id = subqueries.Count;
        subqueries.Add(new BoundSubquery(kind, subPlan, comparison, leftContract, rightContract, node.Offset, outerBindings, decorrelatedTop));
        bool isScalarBool = kind == SubqueryKind.Scalar && subPlan.Columns[0].FieldType == 1;
        bool isBooleanResult = kind != SubqueryKind.Scalar || isScalarBool;
        VarType resultDeclared = kind == SubqueryKind.Scalar
            ? DeclaredVarTypeOfFieldType(subPlan.Columns[0].FieldType)
            : VarType.I2;
        StaticType staticType = kind == SubqueryKind.Scalar
            ? (isScalarBool ? StaticType.Boolean : StaticType.Value)
            : StaticType.Value;
        bool isScalarDt2 = kind == SubqueryKind.Scalar && subPlan.Columns[0].FieldType == 26;
        bool isScalarGuid = kind == SubqueryKind.Scalar && subIsGuid;
        return (new SubqueryBinding(id, resultDeclared, staticType, isBooleanResult, IsExtendedDateTime: isScalarDt2, IsGuid: isScalarGuid), null);
    }

    /// <summary>
    /// Classifies and binds a correlated <c>EXISTS (SELECT TOP …)</c> subquery against the ACE 16 discriminator matrix
    /// (<c>evidence/r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb</c> <c>6aafb0903c.a1</c> calls 22..90,
    /// <c>evidence/r-q-expr-sql/sub-corr-shapes</c> <c>e9e8b6b82d.a1</c> call 51):
    /// <list type="bullet">
    /// <item>Positive top-level <c>WHERE EXISTS (SELECT TOP k [PERCENT] … FROM t WHERE inner.col = outer.col [AND local] [ORDER BY …])</c>
    /// decorrelates into a semi-join against <c>SELECT TOP k [PERCENT] inner.col FROM t [WHERE local] [ORDER BY …]</c>
    /// so <c>TOP</c> runs BEFORE the equality semi-join (calls 22, 26, 30, 34, 62, 66, 70, 78, 90; call 51).</item>
    /// <item>Positive top-level <c>WHERE EXISTS</c> with non-equality bare-column correlation (<c>&gt;</c>, <c>&lt;</c>;
    /// calls 38, 42, 46) or equality against an outer expression (<c>x.Grp = Ev.Id * 10</c>; call 74) stays correlated per outer row.</item>
    /// <item>Top-level <c>WHERE NOT EXISTS (SELECT TOP k … WHERE inner.col = outer.col [ORDER BY …])</c> (calls 50, 54, 58)
    /// stays correlated per outer row.</item>
    /// <item>Unrecorded neighbours (non-top-level outer placement, derived tables, saved views, action/domain queries,
    /// <c>OR</c>-combined correlation, multi-column correlation, <c>&gt;=</c>/<c>&lt;=</c>/<c>&lt;&gt;</c>,
    /// <c>GROUP BY</c>/<c>DISTINCT</c>/<c>JOIN</c>, inner-side expressions, positional <c>ORDER BY</c>, outer references
    /// outside inner <c>WHERE</c>, unrecorded <c>PERCENT</c>/local-<c>AND</c>/<c>NOT EXISTS</c> combinations,
    /// exotic equality types) stay refused as <c>NotModelled.CorrelatedExistsTop</c>.</item>
    /// </list>
    /// </summary>
    private static ExpressionFailure? TryBindCorrelatedExistsTop(
        SelectSyntax subSyntax,
        BoundSelect subPlan,
        List<OuterBinding> outerBindings,
        OuterScopeChain chain,
        List<QueryParameter> parameters,
        ExpressionHostContext? effectiveHostContext,
        CorrelatedExistsTopPlacement placement,
        int site,
        out DecorrelatedExistsTop? decorrelatedTop)
    {
        decorrelatedTop = null;
        ExpressionFailure Refuse(string detail) =>
            ExpressionFailure.Open(ExpressionPhase.Bind, "NotModelled.CorrelatedExistsTop", detail) with { Site = site };

        if (placement == CorrelatedExistsTopPlacement.None)
        {
            return Refuse("correlated EXISTS with TOP outside top-level single-table SELECT WHERE [NOT] EXISTS (not recorded in r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb)");
        }
        if (subPlan.IsUnion
            || subPlan.Grouped
            || subPlan.Predicate != SelectPredicate.All
            || subPlan.Tree is not null
            || subPlan.Sources.Count != 1
            || subPlan.Sources[0].Subquery is not null
            || subPlan.ComplexExpansionList.Count != 0
            || subPlan.Subqueries.Count != 0
            || subSyntax.Where?.Syntax.Root is not { } whereRoot
            || subPlan.Order.Any(static o => o.OutputColumnIndex >= 0)
            || chain.ResolvedNodes.Count == 0)
        {
            return Refuse("correlated EXISTS with TOP over grouped, DISTINCT, joined, nested, positional-ORDER-BY, or WHERE-less subquery (not recorded in r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb)");
        }

        var whereNodes = new HashSet<SyntaxNode>(Walk(whereRoot), ReferenceEqualityComparer.Instance);
        if (!whereNodes.IsSupersetOf(chain.ResolvedNodes.Keys))
        {
            return Refuse("correlated EXISTS with TOP referencing an outer column outside the inner WHERE clause (not recorded in r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb)");
        }

        var conjuncts = new List<SyntaxNode>();
        CollectAndConjuncts(whereRoot, conjuncts);
        var localConjuncts = new List<SyntaxNode>();
        SyntaxNode? corrConjunct = null;
        foreach (SyntaxNode c in conjuncts)
        {
            bool hasOuter = Walk(c).Any(n => chain.ResolvedNodes.ContainsKey(n));
            if (!hasOuter)
            {
                localConjuncts.Add(c);
            }
            else if (corrConjunct is null)
            {
                corrConjunct = c;
            }
            else
            {
                return Refuse("correlated EXISTS with TOP and multiple correlated predicates (not recorded in r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb)");
            }
        }
        if (corrConjunct is not { Kind: SyntaxKind.Binary, Left: { } leftNode, Right: { } rightNode }
            || corrConjunct.Operation is not (ScalarOperation.Equal
                or ScalarOperation.Greater
                or ScalarOperation.Less))
        {
            return Refuse("correlated EXISTS with TOP and unrecorded correlation operator or non-conjunctive predicate (not recorded in r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb)");
        }

        bool leftHasOuter = Walk(leftNode).Any(n => chain.ResolvedNodes.ContainsKey(n));
        bool rightHasOuter = Walk(rightNode).Any(n => chain.ResolvedNodes.ContainsKey(n));
        if (leftHasOuter == rightHasOuter)
        {
            return Refuse("correlated EXISTS with TOP and outer references on both sides of comparison (not recorded in r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb)");
        }

        bool outerOnLeft = leftHasOuter;
        SyntaxNode outerSide = outerOnLeft ? leftNode : rightNode;
        SyntaxNode innerSide = outerOnLeft ? rightNode : leftNode;

        foreach (SyntaxNode n in Walk(outerSide))
        {
            if (n.Kind == SyntaxKind.Name && !chain.ResolvedNodes.ContainsKey(n))
            {
                return Refuse("correlated EXISTS with TOP and mixed inner/outer expression on the outer comparison side (not recorded in r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb)");
            }
        }

        SourceSlot innerSlot = subPlan.SourceList[0];
        var innerScope = new SourceScope([innerSlot], [], parameters, subSyntax.Source);
        if (innerSide is not { Kind: SyntaxKind.Name, Text: { } innerName, IsParameterMarker: false }
            || parameters.Any(p => p.Declared && p.Is(innerName))
            || innerScope.ResolveLocalColumn(innerName, out bool innerAmbiguous) is not { Source: 0, Column: { } innerCol }
            || innerAmbiguous)
        {
            return Refuse("correlated EXISTS with TOP and non-bare-column inner comparison operand (not recorded in r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb)");
        }

        bool isPercent = subPlan.Top!.Value.Percent;

        // Top-level WHERE NOT EXISTS (SELECT TOP k ... WHERE inner.col = outer.col [ORDER BY ...]):
        // ACE evaluates correlated per outer row (r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb calls 50, 54, 58).
        if (placement == CorrelatedExistsTopPlacement.TopLevelWhereNegated)
        {
            if (corrConjunct.Operation != ScalarOperation.Equal
                || outerSide.Kind != SyntaxKind.Name
                || !chain.ResolvedNodes.ContainsKey(outerSide)
                || localConjuncts.Count != 0
                || isPercent)
            {
                return Refuse("correlated NOT EXISTS with TOP outside recorded bare-column equality without PERCENT or local AND (r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb calls 50, 54, 58)");
            }
            return null;
        }

        // Positive WHERE EXISTS with non-equality bare-column comparison (x.Id > Ev.Id, x.Id < Ev.Id):
        // ACE evaluates correlated per outer row (r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb calls 38, 42, 46).
        if (corrConjunct.Operation != ScalarOperation.Equal)
        {
            if (outerOnLeft
                || outerSide.Kind != SyntaxKind.Name
                || !chain.ResolvedNodes.ContainsKey(outerSide)
                || localConjuncts.Count != 0
                || isPercent)
            {
                return Refuse("correlated EXISTS with TOP non-equality outside recorded inner.col >|< outer.col without PERCENT or local AND (r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb calls 38, 42, 46)");
            }
            return null;
        }

        // Positive WHERE EXISTS with equality against a non-bare outer expression (e.g. x.Grp = Ev.Id * 10):
        // ACE evaluates correlated per outer row (r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb call 74).
        if (outerSide.Kind != SyntaxKind.Name || !chain.ResolvedNodes.TryGetValue(outerSide, out int outerBindingIndex))
        {
            if (outerOnLeft || localConjuncts.Count != 0 || isPercent || subPlan.Order.Count != 0)
            {
                return Refuse("correlated EXISTS with TOP outer-expression equality combined with PERCENT, ORDER BY, local AND, or reversed operands (not recorded in r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb call 74)");
            }
            return null;
        }

        // Positive decorrelated equality boundaries: q11 records TOP p PERCENT alone (no local AND / ORDER BY);
        // q12 records one local AND conjunct without PERCENT or ORDER BY.
        if (localConjuncts.Count > 1
            || (isPercent && (localConjuncts.Count > 0 || subPlan.Order.Count > 0))
            || (localConjuncts.Count > 0 && subPlan.Order.Count > 0))
        {
            return Refuse("correlated EXISTS with TOP combining multiple local AND predicates, PERCENT with local AND/ORDER BY, or local AND with ORDER BY (not recorded in r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb)");
        }

        byte innerEff = EffectiveType(innerCol);
        if (innerEff is NativeTypes.Memo or NativeTypes.Ole or NativeTypes.Binary or NativeTypes.Guid or NativeTypes.ExtendedDateTime)
        {
            return Refuse($"correlated EXISTS with TOP decorrelated equality on inner native type {innerEff} (not recorded in r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb)");
        }
        OuterBinding outerBinding = outerBindings[outerBindingIndex];
        if (outerBinding.IsExtendedDateTime
            || outerBinding.IsGuid
            || outerBinding.AllowBareBinary
            || outerBinding.AllowBareGuid
            || (outerBinding.Expression.BareField is { Column: { } outerCol }
                && EffectiveType(outerCol) is NativeTypes.Memo or NativeTypes.Ole or NativeTypes.Binary or NativeTypes.Guid or NativeTypes.ExtendedDateTime))
        {
            return Refuse("correlated EXISTS with TOP decorrelated equality on exotic outer column type (not recorded in r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb)");
        }

        // Positive WHERE EXISTS (SELECT TOP k [PERCENT] ... FROM t WHERE inner.col = outer.col [AND local] [ORDER BY ...]):
        // ACE decorrelates into a semi-join against SELECT TOP k [PERCENT] inner.col FROM t [WHERE local] [ORDER BY ...]
        // evaluating TOP BEFORE the equality semi-join (calls 22, 26, 30, 34, 62, 66, 70, 78, 90; sub-corr-shapes call 51).
        var decorrelatedPlan = new BoundSelect(subSyntax, subPlan.Context, parameters, ownsSyntax: false, effectiveHostContext);
        decorrelatedPlan.SourceList.Add(innerSlot);
        try
        {
            BoundExpression? keyExpr = BoundExpression.Bind(
                innerSide,
                innerScope,
                subPlan.Context,
                effectiveHostContext,
                out ExpressionFailure? keyErr,
                allowBareBinary: false,
                allowBareGuid: false);
            if (keyExpr is null || keyErr is not null)
            {
                keyExpr?.Dispose();
                decorrelatedPlan.Dispose();
                return keyErr ?? Refuse("failed to bind decorrelated EXISTS TOP inner key column");
            }
            int? keyFieldType = ColumnFacts.DaoType(innerCol);
            var keyColumn = new ResultColumn(innerCol.Name, keyExpr, innerSide)
            {
                Origin = ColumnOrigin.BaseColumn,
                SourceColumn = new ColumnSource(0, innerSlot.TableName, innerSlot.Table, innerCol),
                TypeRule = keyFieldType is null ? ColumnTypeRule.NotModelled : ColumnTypeRule.Bound,
                FieldType = keyFieldType,
                TypeOpen = keyFieldType is null ? "NotModelled.FieldType" : null,
                Size = ColumnFacts.Size(innerCol),
                SourceTable = innerSlot.TableName,
                SourceField = innerCol.Name,
            };
            decorrelatedPlan.ColumnList.Add(keyColumn);

            if (localConjuncts.Count > 0)
            {
                SyntaxNode localWhereRoot = localConjuncts[0];
                for (int i = 1; i < localConjuncts.Count; i++)
                {
                    localWhereRoot = new SyntaxNode
                    {
                        Kind = SyntaxKind.Binary,
                        Operation = ScalarOperation.And,
                        Left = localWhereRoot,
                        Right = localConjuncts[i],
                        Offset = localConjuncts[i].Offset,
                    };
                }
                innerScope.InWhere = true;
                innerScope.TreatAliasesAsParameters = true;
                BoundExpression? localWhereExpr;
                ExpressionFailure? whereErr;
                try
                {
                    localWhereExpr = BoundExpression.Bind(
                        localWhereRoot,
                        innerScope,
                        subPlan.Context,
                        effectiveHostContext,
                        out whereErr,
                        allowBareBinary: false,
                        allowBareGuid: false);
                }
                finally
                {
                    innerScope.TreatAliasesAsParameters = false;
                    innerScope.InWhere = false;
                }
                if (localWhereExpr is null || whereErr is not null)
                {
                    localWhereExpr?.Dispose();
                    decorrelatedPlan.Dispose();
                    return whereErr ?? Refuse("failed to bind decorrelated EXISTS TOP local WHERE predicate");
                }
                decorrelatedPlan.SetWhere(localWhereExpr);
            }

            if (subSyntax.OrderBy.Count != subPlan.Order.Count)
            {
                decorrelatedPlan.Dispose();
                return Refuse("decorrelated EXISTS TOP ORDER BY count mismatch");
            }
            for (int i = 0; i < subSyntax.OrderBy.Count; i++)
            {
                OrderItem orderItem = subSyntax.OrderBy[i];
                OrderKey boundOrder = subPlan.Order[i];
                SyntaxNode orderRoot = orderItem.Expression.Syntax.Root!;
                bool allowOrderBinary = boundOrder.Program.BareField?.Column.TypeCode == NativeTypes.Binary;
                bool allowOrderGuid = boundOrder.IsGuid || boundOrder.Program.BareField?.Column.TypeCode == NativeTypes.Guid;
                innerScope.TreatAliasesAsParameters = true;
                BoundExpression? orderExpr;
                ExpressionFailure? orderErr;
                try
                {
                    orderExpr = BoundExpression.Bind(
                        orderRoot,
                        innerScope,
                        subPlan.Context,
                        effectiveHostContext,
                        out orderErr,
                        allowBareBinary: allowOrderBinary,
                        allowBareGuid: allowOrderGuid);
                }
                finally
                {
                    innerScope.TreatAliasesAsParameters = false;
                }
                if (orderExpr is null || orderErr is not null)
                {
                    orderExpr?.Dispose();
                    decorrelatedPlan.Dispose();
                    return orderErr ?? Refuse("failed to bind decorrelated EXISTS TOP ORDER BY key");
                }
                decorrelatedPlan.Order.Add(new OrderKey(orderExpr, boundOrder.Descending, boundOrder.MemoPrefix, boundOrder.CoerceToText, boundOrder.IsGuid, OutputColumnIndex: -1));
            }

            decorrelatedPlan.Portability = decorrelatedPlan.ComputePortability();
            var innerContract = new OperandContract(OperandOrigin.Field, DeclaredVarTypeOfColumn(innerCol));
            var outerContract = new OperandContract(OperandOrigin.Field, outerBinding.Declared);
            decorrelatedTop = new DecorrelatedExistsTop(decorrelatedPlan, outerBindingIndex, outerContract, innerContract, outerOnLeft);
            return null;
        }
        catch
        {
            decorrelatedPlan.Dispose();
            throw;
        }

        static void CollectAndConjuncts(SyntaxNode root, List<SyntaxNode> output)
        {
            if (root is { Kind: SyntaxKind.Binary, Operation: ScalarOperation.And, Left: { } l, Right: { } r })
            {
                CollectAndConjuncts(l, output);
                CollectAndConjuncts(r, output);
            }
            else
            {
                output.Add(root);
            }
        }
    }

    internal sealed class DomainPlan(
        BoundExpression? exprProgram,
        BoundExpression? criteriaProgram,
        List<BoundSubquery> subqueries,
        PortabilityRequirements portability,
        int? exprFieldType = null) : IDisposable
    {
        public BoundExpression? ExprProgram { get; } = exprProgram;

        public BoundExpression? CriteriaProgram { get; } = criteriaProgram;

        public List<BoundSubquery> Subqueries { get; } = subqueries;

        public PortabilityRequirements Portability { get; } = portability;

        /// <summary>Static DAO <c>Field.Type</c> of the domain expression when statically known (e.g. 10 Text, 12 Memo, 15 GUID).</summary>
        public int? ExprFieldType { get; } = exprFieldType;

        public void Dispose()
        {
            ExprProgram?.Dispose();
            CriteriaProgram?.Dispose();
            foreach (BoundSubquery sub in Subqueries)
            {
                sub.Dispose();
            }
            Subqueries.Clear();
        }
    }

    internal static bool BindDomainExpressions(
        TableDefinition table,
        string tableName,
        string exprText,
        SyntaxNode? exprRoot,
        string criteriaText,
        SyntaxNode? criteriaRoot,
        ISqlDatabase database,
        out DomainPlan? plan,
        out SqlFailure? failure,
        ExpressionHostContext? hostContext = null,
        SqlBindContext? bindContext = null,
        bool ansi92Like = false)
    {
        plan = null;
        failure = null;
        ExpressionHostContext? effectiveHostContext = hostContext ?? database.HostContext;
        bool effectiveAnsi92Like = ansi92Like || database.Context.Ansi92Like;
        ExpressionContext effectiveContext = effectiveAnsi92Like ? database.Context.WithAnsi92Like(true) : database.Context;
        var sources = new List<SourceSlot>(1) { new(0, tableName, tableName, table) };
        var parameters = new List<QueryParameter>();
        var subqueries = new List<BoundSubquery>();
        var scope = new SourceScope(
            sources,
            [],
            parameters,
            "",
            outerChain: null,
            (node, enclosing, left) => BindEmbeddedSubqueryCore(node, enclosing, left, parameters, subqueries, database, effectiveAnsi92Like, effectiveHostContext, bindContext));

        BoundExpression? exprProgram = null;
        BoundExpression? criteriaProgram = null;
        try
        {
            int? exprFieldType = null;
            if (exprRoot is not null)
            {
                scope.InWhere = false;
                exprProgram = BoundExpression.Bind(exprRoot, scope, effectiveContext, effectiveHostContext, out ExpressionFailure? exprErr, allowBareBinary: true, allowBareGuid: true);
                if (exprErr is not null)
                {
                    failure = SqlFailure.Of(exprErr, SqlPhase.Bind, exprText, 0, exprText.Length) with { FromDomainFunction = true };
                    return false;
                }
                if (exprProgram!.BareField is null)
                {
                    exprFieldType = Binder.InferDomainExpressionFieldType(exprRoot, scope, sources, subqueries, database, effectiveHostContext);
                }
            }
            if (criteriaRoot is not null)
            {
                scope.InWhere = true;
                criteriaProgram = BoundExpression.Bind(criteriaRoot, scope, effectiveContext, effectiveHostContext, out ExpressionFailure? critErr, allowBareBinary: false);
                if (critErr is not null)
                {
                    failure = SqlFailure.Of(critErr, SqlPhase.Bind, criteriaText, 0, criteriaText.Length) with { FromDomainFunction = true };
                    return false;
                }
            }
            if (parameters.Count > 0)
            {
                // r-q52-ddl-make-domain/domain-null-empty-errors-dao-*, domain-ado-*:
                // an unresolved field in expr or criteria fails 3061 ("Too few parameters. Expected N.").
                failure = SqlFailure.Ace(SqlPhase.Bind, 3061, SqlMessages.TooFewParameters(parameters.Count)) with { FromDomainFunction = true };
                return false;
            }
            PortabilityRequirements portability = PortabilityRequirements.UnionAll([
                exprProgram?.Portability,
                criteriaProgram?.Portability,
                ..subqueries.Select(s => s.Plan.Portability),
            ]);
            plan = new DomainPlan(exprProgram, criteriaProgram, subqueries, portability, exprFieldType);
            exprProgram = null;
            criteriaProgram = null;
            subqueries = [];
            return true;
        }
        finally
        {
            exprProgram?.Dispose();
            criteriaProgram?.Dispose();
            foreach (BoundSubquery sub in subqueries)
            {
                sub.Dispose();
            }
        }
    }

    /// <summary>The scope of one star column: the name is the field.</summary>
    private sealed class FixedField(ColumnBinding field) : ExpressionSchema
    {
        public override ColumnBinding? Resolve(string name, out ExpressionFailure? failure)
        {
            failure = null;
            return field;
        }
    }

    private sealed class FixedDerivedSlot(SlotBinding slot) : ExpressionSchema
    {
        public override SlotBinding? Substitute(SyntaxNode node) => node.Kind == SyntaxKind.Name ? slot : null;

        public override ColumnBinding? Resolve(string name, out ExpressionFailure? failure)
        {
            failure = null;
            return null;
        }
    }
}