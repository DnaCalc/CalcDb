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

    public ExpressionProgram? On { get; set; }

    /// <summary>
    /// Preserved-side-only ON conjunct(s) on a parenthesized two-table base <c>LEFT JOIN</c>
    /// (<c>evidence/r-q76-lab-ready-gate/having-without-groupby-and-join-on-conjuncts</c> <c>60c3603df0.a1</c> calls 47-48).
    /// </summary>
    public ExpressionProgram? PreservedOnFilter { get; set; }

    /// <summary>
    /// Cross-side-only ON conjunct(s) paired with <see cref="PreservedOnFilter"/> so preserved-side conjuncts are evaluated
    /// once per outer row without re-evaluating inside the inner loop.
    /// </summary>
    public ExpressionProgram? CrossSideOn { get; set; }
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
    internal ResultColumn(string name, ExpressionProgram program, SyntaxNode? root = null)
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

    internal ExpressionProgram Program { get; }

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
    ExpressionProgram? condition,
    ExpressionProgram? isNullTarget,
    ExpressionProgram trueBranch,
    ExpressionProgram falseBranch) : IDisposable
{
    public ExpressionProgram? Condition { get; } = condition;

    public ExpressionProgram? IsNullTarget { get; } = isNullTarget;

    public ExpressionProgram TrueBranch { get; } = trueBranch;

    public ExpressionProgram FalseBranch { get; } = falseBranch;

    public void Dispose()
    {
        Exception? firstEx = null;
        BoundSelect.ReleaseProgram(Condition, ref firstEx);
        BoundSelect.ReleaseProgram(IsNullTarget, ref firstEx);
        BoundSelect.ReleaseProgram(TrueBranch, ref firstEx);
        BoundSelect.ReleaseProgram(FalseBranch, ref firstEx);
        BoundSelect.ThrowIfAny(firstEx);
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
internal sealed class AggregateSpec(AggregateKind kind, SyntaxNode node, ExpressionProgram? argument, VarType result, int fieldType, ColumnDescriptor? sourceColumn = null, bool floatingInput = false, bool decimalSumToDouble = false, IIfProjectionPlan? conditionalPlan = null)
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

    public ExpressionProgram? Argument { get; } = argument;

    /// <summary>The result's VARIANT type (Count VT_I4; Sum and Avg VT_R8 or VT_CY; Min, Max, First, Last the argument's, Byte as Long).</summary>
    public VarType Result { get; } = result;

    public int FieldType { get; } = fieldType;

    public ColumnDescriptor? SourceColumn { get; } = sourceColumn;

    public IIfProjectionPlan? ConditionalPlan { get; } = conditionalPlan;
}

/// <summary>
/// An ORDER BY key, bound over the input row or, in a grouped SELECT, over the group's slots.
/// When <paramref name="OutputColumnIndex"/> &gt;= 0, <paramref name="Program"/> is borrowed from
/// <see cref="BoundSelect.ColumnList"/>[<paramref name="OutputColumnIndex"/>] so positional <c>ORDER BY</c>
/// does not duplicate embedded subqueries or double-dispose the program.
/// </summary>
internal sealed record OrderKey(ExpressionProgram Program, bool Descending, bool MemoPrefix = false, bool CoerceToText = false, bool IsGuid = false, int OutputColumnIndex = -1, IIfProjectionPlan? ConditionalPlan = null);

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
    ExpressionProgram Expression,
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
        Exception? firstEx = null;
        try { DecorrelatedTop?.Dispose(); } catch (Exception ex) { firstEx ??= ex; }
        try { Plan.Dispose(); } catch (Exception ex) { firstEx ??= ex; }
        foreach (OuterBinding ob in OuterBindings)
        {
            BoundSelect.ReleaseProgram(ob.Expression, ref firstEx);
        }
        OuterBindings.Clear();
        BoundSelect.ThrowIfAny(firstEx);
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
    ExpressionProgram transform,
    ResultColumn transformTemplate,
    ExpressionProgram pivot,
    int? pivotDaoType,
    IReadOnlyList<BoundPivotInEntry>? pivotIn,
    int rowHeadingCount,
    int rowAggregateCount) : IDisposable
{
    public ExpressionProgram Transform { get; } = transform;

    public ResultColumn TransformTemplate { get; } = transformTemplate;

    public ExpressionProgram Pivot { get; } = pivot;

    public int? PivotDaoType { get; } = pivotDaoType;

    public IReadOnlyList<BoundPivotInEntry>? PivotIn { get; } = pivotIn;

    public int RowHeadingCount { get; } = rowHeadingCount;

    public int RowAggregateCount { get; } = rowAggregateCount;

    public void Dispose()
    {
        Exception? firstEx = null;
        BoundSelect.ReleaseProgram(Transform, ref firstEx);
        BoundSelect.ReleaseProgram(Pivot, ref firstEx);
        BoundSelect.ThrowIfAny(firstEx);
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
    ExpressionProgram ValueReader,
    int SlotIndex);

/// <summary>
/// A bound SELECT (II-11 §1 BoundStatement): its sources, result columns with their metadata, predicate, grouping,
/// ordering and TOP, made once per statement text and reused by every execution (The Plan §3.2). It owns the parsed
/// statement, whose literal texts its programs borrow.
/// </summary>
public sealed partial class BoundSelect : IDisposable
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

    internal ExpressionProgram? Where { get; private set; }

    /// <summary>Whether the SELECT groups (GROUP BY or an aggregate): its rows are groups and its columns read slots.</summary>
    internal bool Grouped { get; private set; }

    internal List<ExpressionProgram> Keys { get; } = [];

    /// <summary>For each GROUP BY key, whether it is a Memo column (compared on the first 255 UTF-16 units, R-SORT-3 Length510).</summary>
    internal List<bool> KeyMemoPrefix { get; } = [];

    /// <summary>For each GROUP BY key, whether mixed-type conditional runtime values coerce to text for grouping/projection (r-q108, r-q126).</summary>
    internal List<bool> KeyCoerceToText { get; } = [];

    /// <summary>For each GROUP BY key, optional <see cref="IIfProjectionPlan"/> when a Binary/GUID conditional cannot bind as a single bytecode expression (r-q126 m33).</summary>
    internal List<IIfProjectionPlan?> KeyConditionalPlans { get; } = [];
    /// <summary>
    /// Recorded derived-table <c>SELECT DISTINCT M FROM (SELECT M FROM T [WHERE ...]) AS sub [ORDER BY M]</c> shape
    /// (<c>r-q76</c> call 172; <c>r-q94</c> calls 20, 24, 28, 36 ACCDB &amp; 109, 113, 117, 125 Jet 4 MDB).
    /// </summary>
    internal bool IsRecordedDerivedMemoDistinct { get; private set; }
    internal void SetRecordedDerivedMemoDistinct() => IsRecordedDerivedMemoDistinct = true;

    /// <summary>For each GROUP BY key, whether the select list, HAVING, or ORDER BY reads that key.</summary>
    internal List<bool> KeyReferenced { get; } = [];

    internal List<AggregateSpec> Aggregates { get; } = [];

    internal ExpressionProgram? HavingPreFilter { get; private set; }

    internal SyntaxNode? HavingPreFilterSyntax { get; private set; }

    internal ExpressionProgram? Having { get; private set; }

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
        static bool ExprUses(ExpressionProgram? expr, int slotIndex, ColumnDescriptor col)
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
        foreach (ExpressionProgram key in Keys)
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
        if (HavingPreFilter is not null)
        {
            acc = acc.Union(HavingPreFilter.Portability);
        }
        if (Having is not null)
        {
            acc = acc.Union(Having.Portability);
        }
        foreach (ExpressionProgram k in Keys)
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
            JoinNode j => TreePortability(j.Left).Union(TreePortability(j.Right))
                .Union(j.On?.Portability)
                .Union(j.PreservedOnFilter?.Portability)
                .Union(j.CrossSideOn?.Portability),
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

    internal static void ReleaseProgram(ExpressionProgram? program, ref Exception? firstException)
    {
        if (program is not null)
        {
            Exception? ex = program.ReleaseHostFunctions();
            firstException ??= ex;
        }
    }

    internal static void ThrowIfAny(Exception? firstException)
    {
        if (firstException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(firstException);
        }
    }

    public void Dispose()
    {
        Exception? firstEx = null;
        if (Arms is not null)
        {
            foreach (BoundSelect arm in Arms)
            {
                try { arm.Dispose(); } catch (Exception ex) { firstEx ??= ex; }
            }
            Arms = null;
        }
        foreach (ResultColumn c in ColumnList)
        {
            ReleaseProgram(c.Program, ref firstEx);
            try { c.ConditionalPlan?.Dispose(); } catch (Exception ex) { firstEx ??= ex; }
        }
        if (Tree is not null)
        {
            DisposeTree(Tree, ref firstEx);
            Tree = null;
        }
        ReleaseProgram(Where, ref firstEx);
        ReleaseProgram(HavingPreFilter, ref firstEx);
        ReleaseProgram(Having, ref firstEx);
        foreach (ExpressionProgram k in Keys)
        {
            ReleaseProgram(k, ref firstEx);
        }
        foreach (AggregateSpec a in Aggregates)
        {
            ReleaseProgram(a.Argument, ref firstEx);
            try { a.ConditionalPlan?.Dispose(); } catch (Exception ex) { firstEx ??= ex; }
        }
        foreach (OrderKey o in Order)
        {
            if (o.OutputColumnIndex < 0)
            {
                ReleaseProgram(o.Program, ref firstEx);
                try { o.ConditionalPlan?.Dispose(); } catch (Exception ex) { firstEx ??= ex; }
            }
        }
        try { Crosstab?.Dispose(); } catch (Exception ex) { firstEx ??= ex; }
        Crosstab = null;
        foreach (SourceSlot s in SourceList)
        {
            try { s.Subquery?.Dispose(); } catch (Exception ex) { firstEx ??= ex; }
        }
        foreach (BoundSubquery sub in Subqueries)
        {
            try { sub.Dispose(); } catch (Exception ex) { firstEx ??= ex; }
        }
        foreach (ComplexValueExpansion exp in ComplexExpansionList)
        {
            ReleaseProgram(exp.ValueReader, ref firstEx);
        }
        foreach (IIfProjectionPlan? kp in KeyConditionalPlans)
        {
            kp?.Dispose();
        }
        SourceList.Clear();
        Subqueries.Clear();
        ColumnList.Clear();
        Keys.Clear();
        KeyMemoPrefix.Clear();
        KeyCoerceToText.Clear();
        KeyConditionalPlans.Clear();
        KeyReferenced.Clear();
        Aggregates.Clear();
        Order.Clear();
        if (_ownsSyntax)
        {
            _syntax.Dispose();
        }
        ThrowIfAny(firstEx);
    }

    private static void DisposeTree(SourceNode node, ref Exception? firstEx)
    {
        switch (node)
        {
            case JoinNode j:
                ReleaseProgram(j.On, ref firstEx);
                ReleaseProgram(j.PreservedOnFilter, ref firstEx);
                ReleaseProgram(j.CrossSideOn, ref firstEx);
                DisposeTree(j.Left, ref firstEx);
                DisposeTree(j.Right, ref firstEx);
                break;
            case CrossNode c:
                foreach (SourceNode item in c.Items)
                {
                    DisposeTree(item, ref firstEx);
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

    internal void SetWhere(ExpressionProgram where) => Where = where;

    internal void SetTwoTable(TwoTableJoin two) => TwoTable = two;

    internal void SetSingleWhereOrder(SingleTableWhereOrder order) => SingleWhereOrder = order;

    internal void SetHavingPreFilter(ExpressionProgram filter, SyntaxNode? syntaxRoot = null)
    {
        HavingPreFilter = filter;
        HavingPreFilterSyntax = syntaxRoot;
    }

    internal void SetHaving(ExpressionProgram having) => Having = having;

    internal void SetGrouped() => Grouped = true;

    private sealed record CachedPhysicalPlanEntry(ResultKind Kind, CalcDb.Sql.Specialization.WorkloadFamily WorkloadFamily, long SchemaGen, int CardBucket, Planning.PhysicalPlan Plan);

    private CachedPhysicalPlanEntry? _cachedPhysicalPlan;
    private string? _cachedNormalizedQueryKey;
    private string? _cachedCollationKey;

    internal string GetOrComputeNormalizedQueryKey(Func<string, string> normalize)
    {
        string? existing = Volatile.Read(ref _cachedNormalizedQueryKey);
        if (existing is not null)
        {
            return existing;
        }
        string computed = normalize(Source);
        Volatile.Write(ref _cachedNormalizedQueryKey, computed);
        return computed;
    }

    internal string GetOrComputeCollationKey()
    {
        string? existing = Volatile.Read(ref _cachedCollationKey);
        if (existing is not null)
        {
            return existing;
        }
        string dbOrder = Context.DatabaseOrder?.Identity ?? "None";
        string textOrder = Context.TextOrder?.Identity ?? "None";
        string computed = $"DB:{dbOrder}|Text:{textOrder}|Cmp:{Context.Compare}|Use:{Context.Use}";
        Volatile.Write(ref _cachedCollationKey, computed);
        return computed;
    }

    internal Planning.PhysicalPlan? TryGetCachedPhysicalPlan(ResultKind kind, CalcDb.Sql.Specialization.WorkloadFamily workloadFamily, long schemaGen, int cardBucket)
    {
        CachedPhysicalPlanEntry? cached = Volatile.Read(ref _cachedPhysicalPlan);
        return cached is not null
            && cached.Kind == kind
            && cached.WorkloadFamily == workloadFamily
            && cached.SchemaGen == schemaGen
            && cached.CardBucket == cardBucket
            ? cached.Plan
            : null;
    }

    internal void SetCachedPhysicalPlan(ResultKind kind, CalcDb.Sql.Specialization.WorkloadFamily workloadFamily, long schemaGen, int cardBucket, Planning.PhysicalPlan plan) =>
        Volatile.Write(ref _cachedPhysicalPlan, new CachedPhysicalPlanEntry(kind, workloadFamily, schemaGen, cardBucket, plan));


    internal sealed class DomainPlan(
        ExpressionProgram? exprProgram,
        ExpressionProgram? criteriaProgram,
        List<BoundSubquery> subqueries,
        PortabilityRequirements portability,
        int? exprFieldType = null,
        bool exprCoerceToText = false) : IDisposable
    {
        public ExpressionProgram? ExprProgram { get; } = exprProgram;

        public ExpressionProgram? CriteriaProgram { get; } = criteriaProgram;

        public List<BoundSubquery> Subqueries { get; } = subqueries;

        public PortabilityRequirements Portability { get; } = portability;

        /// <summary>Static DAO <c>Field.Type</c> of the domain expression when statically known (e.g. 10 Text, 12 Memo, 15 GUID).</summary>
        public int? ExprFieldType { get; } = exprFieldType;

        /// <summary>Whether mixed-Text conditional expression arms should coerce to Text for DMin/DMax (r-q126 m39).</summary>
        public bool ExprCoerceToText { get; } = exprCoerceToText;

        public void Dispose()
        {
            Exception? firstEx = null;
            ReleaseProgram(ExprProgram, ref firstEx);
            ReleaseProgram(CriteriaProgram, ref firstEx);
            foreach (BoundSubquery sub in Subqueries)
            {
                try { sub.Dispose(); } catch (Exception ex) { firstEx ??= ex; }
            }
            Subqueries.Clear();
            ThrowIfAny(firstEx);
        }
    }
}
