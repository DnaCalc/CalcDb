using System.Runtime.InteropServices;

using CalcDb.Expressions.Host;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Expressions;

/// <summary>What the binder knows of a node's result before evaluation (II-10 §3 type descriptor), as acceptance needs it.</summary>
public enum StaticType : byte
{
    /// <summary>A comparison, logical operator, Like, Is Null, In, Between, True/False, IsNull(…), a Yes/No field.</summary>
    Boolean,

    /// <summary>The Null literal.</summary>
    Null,

    /// <summary>A number, text or date: a field, literal, arithmetic, concatenation or a function of fixed type.</summary>
    Value,

    /// <summary>A result whose type depends on its operands (CVar).</summary>
    Unknown,
}

/// <summary>A name bound to a field: the row source it is read from (0 for a single table) and its column.</summary>
public readonly record struct ColumnBinding(int Source, ColumnDescriptor Column);

/// <summary>
/// A node the row supplies as a value instead of computing it (a SQL group key, parameter, derived column, or aggregate
/// result, W-06/parser-binder-scan): its slot in <see cref="IExpressionRow.Slot"/>, its declared type, its static type,
/// and its operand origin.
/// </summary>
public readonly record struct SlotBinding(int Slot, VarType Declared, StaticType Type, OperandOrigin Origin = OperandOrigin.Field, bool IsExtendedDateTime = false, bool IsGuid = false, bool AllowBareBinary = false, bool IsDeclaredParameter = false, bool AllowBareGuid = false, bool IsOuterCorrelated = false);

/// <summary>The 12 SQL domain aggregate functions (II-10 §27; qualified.md R-EXPR-1 DomainFunction; r-def-expr-sql/expr-domain-aggregate-values).</summary>
public enum DomainFunction : byte
{
    DLookup,
    DCount,
    DSum,
    DMin,
    DMax,
    DAvg,
    DFirst,
    DLast,
    DStDev,
    DStDevP,
    DVar,
    DVarP,
}

/// <summary>
/// A bound embedded SQL subquery in an expression (R-SQL-1 SQL-SUB-03/04): its index in the enclosing plan's
/// subquery list, its declared VARIANT type, its static type, and whether its runtime value is a Boolean (-1/0/Null).
/// </summary>
public readonly record struct SubqueryBinding(int Id, VarType Declared, StaticType Type, bool IsBooleanResult, bool IsExtendedDateTime = false, bool IsGuid = false);

[System.Runtime.CompilerServices.InlineArray(3)]
file struct DomainArgsBuffer
{
    private NativeVariant _element0;
}

/// <summary>
/// The row an expression is evaluated on (II-10 §4: a native row reaches the evaluator without a second value system):
/// the cursor of each source, positioned on the row's occurrence, and the values a SQL plan supplies directly.
/// </summary>
public interface IExpressionRow
{
    /// <summary>The cursor of <paramref name="source"/>, or null when the source contributes a Null-extended row.</summary>
    IRecordCursor? Source(int source);

    /// <summary>The value of a slot, borrowed for the evaluation (its owner keeps it alive and releases it).</summary>
    NativeVariant Slot(int slot);

    /// <summary>
    /// Evaluate embedded subquery <paramref name="subqueryId"/> against the current row (and <paramref name="leftOperand"/>
    /// for <c>IN</c> / quantified comparisons). Returns an owned <paramref name="result"/> (caller clears BSTR/array).
    /// </summary>
    bool EvaluateSubquery(int subqueryId, in NativeVariant leftOperand, out NativeVariant result, out ExpressionFailure? failure)
    {
        result = default;
        failure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.Subquery", "subquery evaluation is not supported by this row");
        return false;
    }

    /// <summary>
    /// Evaluate a SQL domain aggregate function (<c>DLookup</c>, <c>DCount</c>, …) with <paramref name="args"/>
    /// (borrowed for the call). Returns an owned <paramref name="result"/> (caller clears BSTR/array).
    /// </summary>
    bool EvaluateDomain(DomainFunction function, ReadOnlySpan<NativeVariant> args, int site, out NativeVariant result, out ExpressionFailure? failure)
    {
        result = default;
        failure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.DomainFunction", $"{function}: domain function evaluation is not supported by this row");
        return false;
    }

    /// <summary>
    /// Evaluate a SQL domain aggregate function (<c>DLookup</c>, <c>DCount</c>, …) with <paramref name="args"/>
    /// (borrowed for the call), also reporting whether <paramref name="result"/> carries an
    /// <c>ExtendedDateTimeTag</c> (<c>DATETIME2</c>).
    /// </summary>
    bool EvaluateDomain(DomainFunction function, ReadOnlySpan<NativeVariant> args, int site, out NativeVariant result, out bool isExtendedDateTime, out ExpressionFailure? failure)
    {
        isExtendedDateTime = false;
        return EvaluateDomain(function, args, site, out result, out failure);
    }
}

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

/// <summary>
/// The names an expression may use, with the facts its binding needs (II-10 §2 BoundName.Field). The table form serves a
/// Find criteria; the SQL binder derives its scope of several sources, aliases and group slots from it.
/// </summary>
public class ExpressionSchema
{
    private readonly TableDefinition? _table;
    private readonly Dictionary<string, ColumnDescriptor> _columns;
    private readonly HashSet<int> _indexedFirst;

    /// <summary>The columns of a table and which of them lead an index (CUR-FIND indexed Text).</summary>
    public ExpressionSchema(TableDefinition table)
    {
        _table = table;
        _columns = new Dictionary<string, ColumnDescriptor>(StringComparer.OrdinalIgnoreCase);
        foreach (ColumnDescriptor c in table.Columns)
        {
            _columns.TryAdd(c.Name, c);
        }
        _indexedFirst = IndexLeaders(table);
    }

    /// <summary>A scope that resolves its names itself.</summary>
    protected ExpressionSchema()
    {
        _table = null;
        _columns = [];
        _indexedFirst = [];
    }

    /// <summary>The physical numbers of the columns that lead an index of <paramref name="table"/>.</summary>
    public static HashSet<int> IndexLeaders(TableDefinition table) =>
        [.. table.PhysicalIndexes.Where(p => p.Columns.Count > 0).Select(p => p.Columns[0].PhysicalNumber)];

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

    public ColumnDescriptor? Find(string name) => _columns.GetValueOrDefault(name);

    /// <summary>
    /// Resolve a name to a field. Null with a failure is the name's error; null with no failure means the scope takes the
    /// name as a parameter (SQL: an unresolved name, R-SQL-1 SQL-B), bound as a Null placeholder. The table scope fails a
    /// name that is not one of its fields with 3070, as Find does.
    /// </summary>
    public virtual ColumnBinding? Resolve(string name, out ExpressionFailure? failure)
    {
        if (Find(name) is { } column)
        {
            failure = null;
            return new ColumnBinding(0, column);
        }
        failure = ExpressionFailure.Ace(ExpressionPhase.Bind, 3070, ExpressionMessages.UnknownName(name)) with { Subject = name };
        return null;
    }

    /// <summary>Node-aware overload of <see cref="Resolve(string, out ExpressionFailure?)"/> so scopes can inspect raw bracketing without mutable side-channels.</summary>
    public virtual ColumnBinding? Resolve(SyntaxNode node, out ExpressionFailure? failure) =>
        Resolve(node.Text!, out failure);

    /// <summary>A node the row supplies as a slot value; consulted before the node is bound (none in the table scope).</summary>
    public virtual SlotBinding? Substitute(SyntaxNode node) => null;

    /// <summary>Whether this schema is binding a SQL WHERE clause (allows GUID text equality forms).</summary>
    public virtual bool IsWhereContext => false;

    /// <summary>
    /// Whether this schema is binding a DAO Snapshot (<c>dbOpenSnapshot</c>) <c>Find*</c> criteria
    /// (evidence/r-q119-dao-find-seek-recovery/find-indexed-text-accdb, find-indexed-text-mdb): snapshots do not apply
    /// the dynaset leading-index text quirks and evaluate positive wildcard-free <c>LIKE</c> via ACE's snapshot rule.
    /// </summary>
    public virtual bool IsSnapshotFind => false;

    /// <summary>Whether an index of the field's table has this column first.</summary>
    public virtual bool LeadsIndex(ColumnBinding field) => _indexedFirst.Contains(field.Column.PhysicalNumber);

    /// <summary>How a field's leading indexes govern SQL query <c>LIKE</c> (R-SORT-3 LIKE-RANGE-01/05).</summary>
    public virtual IndexedTextLikeKind QueryIndexedLike(ColumnBinding field) =>
        _table is null ? IndexedTextLikeKind.None : ClassifyIndexedTextLike(_table, field.Column);

    /// <summary>Bind an embedded SQL subquery node in this scope; returns null with <paramref name="failure"/> when unsupported or invalid.</summary>
    public virtual SubqueryBinding? BindSubquery(SyntaxNode node, OperandContract leftContract, out ExpressionFailure? failure)
    {
        failure = ExpressionFailure.Open(ExpressionPhase.Bind, "NotModelled.Subquery", "a subquery is not supported in this scope");
        return null;
    }

    /// <summary>
    /// Context-aware overload of <see cref="BindSubquery(SyntaxNode, OperandContract, out ExpressionFailure?)"/>
    /// carrying left-operand GUID/DATETIME2 and <c>WHERE GUID = scalar</c> admission flags.
    /// </summary>
    public virtual SubqueryBinding? BindSubquery(
        SyntaxNode node,
        OperandContract leftContract,
        bool leftIsGuid,
        bool leftIsExtendedDateTime,
        bool allowGuidScalar,
        out ExpressionFailure? failure) =>
        BindSubquery(node, leftContract, out failure);
}

/// <summary>
/// A bound expression (II-10 §§1–5, D-EXPR-1): a postfix program of compact instructions with their scalar descriptors,
/// constants and compiled patterns, made once per expression text and evaluated per row by a small iterative engine over
/// <see cref="ScalarKernel"/>. Field values are read from the cursor's current row into a value stack: scalars inline,
/// Text and Memo decoded into per-load scratch laid out as a BSTR the program owns (never released by the kernel, which
/// borrows its operands). The steady per-row path allocates no managed memory (The Plan §3.2). Not thread-safe: one
/// evaluation at a time, as one recordset uses it.
/// </summary>
public sealed unsafe partial class BoundExpression : IDisposable
{
    private static readonly AsyncLocal<Func<DateTime>?> s_localClock = new();

    /// <summary>
    /// Overrides the local wall clock used by <c>Date()</c>, <c>Now()</c>, <c>Time()</c>, and <c>Timer()</c> on the
    /// current async flow so evidence replay runs deterministically against historical capture dates/times without
    /// changing production calls (<see cref="PortableClock.LocalNow"/>).
    /// </summary>
    public static IDisposable PushClock(Func<DateTime> localNow)
    {
        ArgumentNullException.ThrowIfNull(localNow);
        Func<DateTime>? prior = s_localClock.Value;
        s_localClock.Value = localNow;
        return new ClockScope(prior);
    }

    private sealed class ClockScope(Func<DateTime>? prior) : IDisposable
    {
        public void Dispose() => s_localClock.Value = prior;
    }

    private readonly Instruction[] _program;
    private readonly NativeVariant[] _constants;
    private readonly byte[][] _byteConstants;
    private readonly LikePattern?[] _patterns;
    private const int MaxDynamicLikeCacheEntries = 64;
    private Dictionary<string, LikePattern>? _dynamicLikeCache;
    private Dictionary<string, LikePattern>? _dynamicLikeAnsi92Cache;
    private readonly string[] _collationLikePrefixes;
    private CollationLikePrefix?[]? _compiledCollationLikePrefixes;
    private char[]? _likeSubjectScratch;
    private readonly ScalarDescriptor[] _descriptors;
    private readonly ColumnBinding[] _fields;
    private readonly bool _usesSlots;
    private readonly bool _usesSubqueries;
    private readonly bool _usesDomainFunctions;
    private readonly bool _hasVolatileOrHostCall;
    private readonly Slot[] _stack;
    private readonly Slot[] _temps;
    private bool _holdsResult;
    private nint[] _ownedTexts;
    private readonly nint[] _scratch;
    private readonly int[] _scratchUnits;
    private readonly ExpressionHostContext? _hostContext;
    private readonly BoundFunction[] _hostFunctions;
    private readonly HostOperationScope? _defaultOperationScope;
    private long _inputOccurrenceCounter;

    /// <summary>The context of the evaluation in progress: <see cref="Context"/>, or its open-time fold.</summary>
    private ExpressionContext _active;

    private BoundExpression(Builder b, ExpressionContext context, StaticType type, nint[] ownedTexts, ExpressionHostContext? hostContext = null)
    {
        _program = [.. b.Program];
        _constants = [.. b.Constants];
        _byteConstants = [.. b.ByteConstants];
        _patterns = [.. b.Patterns];
        _collationLikePrefixes = [.. b.CollationLikePrefixes];
        _descriptors = [.. b.Descriptors];
        _fields = [.. b.Fields];
        _usesSlots = b.UsesSlots;
        _usesSubqueries = b.UsesSubqueries;
        _usesDomainFunctions = b.UsesDomainFunctions;
        bool hasVolatileOrHost = false;
        for (int i = 0; i < _program.Length; i++)
        {
            Instruction ins = _program[i];
            if (ins.Op == Op.HostCall
                || (ins.Op == Op.CallFunction
                    && ins.Function is ExprFunction.Now or ExprFunction.Date or ExprFunction.Time
                        or ExprFunction.Timer or ExprFunction.Rnd or ExprFunction.GenGUID))
            {
                hasVolatileOrHost = true;
                break;
            }
        }
        _hasVolatileOrHostCall = hasVolatileOrHost;
        _stack = new Slot[Math.Max(1, b.MaxDepth)];
        _temps = b.TempCount == 0 ? [] : new Slot[b.TempCount];
        _ownedTexts = b.OwnedTexts.Count == 0 ? ownedTexts : [.. ownedTexts, .. b.OwnedTexts];
        _scratch = new nint[_fields.Length];
        _scratchUnits = new int[_fields.Length];
        _hostContext = hostContext;
        _hostFunctions = [.. b.HostFunctions];
        _defaultOperationScope = _hostFunctions.Length > 0 && hostContext?.OperationScope is null ? new HostOperationScope() : null;
        Portability = PortabilityRequirements.FromDependencies(b.PortabilityDependencies);
        Context = context;
        _active = context;
        Type = type;
    }

    ~BoundExpression() => Dispose(disposing: false);

    public ExpressionContext Context { get; }

    /// <summary>Optional host extension context attached at bind time (null for standalone behavior).</summary>
    public ExpressionHostContext? HostContext => _hostContext;

    /// <summary>Query/expression-level portability summary derived at bind time (RQ-EXPR-03, II-10 §22).</summary>
    public PortabilityRequirements Portability { get; }

    /// <summary>Bound host function descriptors and retained invoker owners held by this expression.</summary>
    public IReadOnlyList<BoundFunction> BoundHostFunctions => _hostFunctions;

    /// <summary>Detailed host outcome from the most recent host call evaluation, if any.</summary>
    public HostInvocationOutcome? LastHostOutcome { get; private set; }

    /// <summary>Distinct internal admission cause from the most recent host bind or evaluation attempt.</summary>
    public SandboxAdmissionCause LastAdmissionCause { get; private set; }

    /// <summary>The static type of the whole expression.</summary>
    public StaticType Type { get; }

    /// <summary>
    /// Whether the expression reads no field, no slot, and no subquery: its value is the same on every row.
    /// Column-free domain calls intentionally remain constant so <c>FoldsAtOpen</c> evaluates them once at
    /// <c>OpenRecordset</c>/<c>Recordset.Open</c> as ACE does (<c>r-q52-ddl-make-domain/domain-null-empty-errors-dao-*</c>,
    /// <c>domain-ado-*</c>, <c>r-q-expr-sql/domain-dsum-null-empty</c>, <c>r-def-expr-sql/expr-domain-criteria-and-failures</c>);
    /// per-row domain calls that reference a field or slot have <c>IsConstant == false</c>.
    /// </summary>
    public bool IsConstant => _fields.Length == 0 && !_usesSlots && !_usesSubqueries;

    /// <summary>Whether the expression reads any slot (parameter, group key, aggregate, union, outer correlation, or derived-table column).</summary>
    public bool UsesSlots => _usesSlots;

    /// <summary>Whether the expression contains any embedded SQL subquery (<c>(SELECT …)</c>, <c>EXISTS</c>, <c>IN (SELECT …)</c>, <c>ANY</c>/<c>ALL</c>).</summary>
    public bool UsesSubqueries => _usesSubqueries;

    /// <summary>Whether the expression contains any SQL domain aggregate call (<c>DLookup</c>, <c>DCount</c>, …).</summary>
    public bool UsesDomainFunctions => _usesDomainFunctions;

    /// <summary>Whether the expression invokes a host function or a volatile built-in function (Now/Date/Time/Timer/Rnd/GenGUID).</summary>
    public bool HasVolatileOrHostCall => _hasVolatileOrHostCall;

    /// <summary>
    /// Recognizes a pure integral equality <c>field = outerSlot</c> or <c>outerSlot = field</c> with no other operations,
    /// no GUID/DATETIME2/Boolean slot tags, and plain integral operand contracts (for correlated <c>EXISTS</c> index seek).
    /// </summary>
    public bool TryGetSimpleFieldOuterEquality(
        int outerSlotMin,
        int outerSlotMaxExclusive,
        out ColumnBinding field,
        out int outerSlotIndex,
        out bool slotDeclaredIntegral)
    {
        field = default;
        outerSlotIndex = -1;
        slotDeclaredIntegral = false;
        if (_program.Length != 3
            || _program[2].Op != Op.Binary
            || _program[2].Flag)
        {
            return false;
        }
        ScalarDescriptor desc = _descriptors[_program[2].Descriptor];
        if (desc.Operation != ScalarOperation.Equal
            || desc.First.Declared is not (VarType.Empty or VarType.I4 or VarType.I2 or VarType.UI1)
            || desc.Second.Declared is not (VarType.Empty or VarType.I4 or VarType.I2 or VarType.UI1))
        {
            return false;
        }
        Instruction a = _program[0];
        Instruction b = _program[1];
        if (a.Flag || b.Flag || a.ExtendedDateTimeFlag || b.ExtendedDateTimeFlag || a.GuidFlag || b.GuidFlag)
        {
            return false;
        }
        if (a.Op == Op.LoadField && b.Op == Op.LoadSlot
            && b.Operand >= outerSlotMin && b.Operand < outerSlotMaxExclusive)
        {
            field = _fields[a.Operand];
            outerSlotIndex = b.Operand - outerSlotMin;
            slotDeclaredIntegral = desc.Second.Declared is VarType.I4 or VarType.I2 or VarType.UI1;
            return true;
        }
        if (a.Op == Op.LoadSlot && b.Op == Op.LoadField
            && a.Operand >= outerSlotMin && a.Operand < outerSlotMaxExclusive)
        {
            field = _fields[b.Operand];
            outerSlotIndex = a.Operand - outerSlotMin;
            slotDeclaredIntegral = desc.First.Declared is VarType.I4 or VarType.I2 or VarType.UI1;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Recognizes a pure integral equality <c>field = constant</c>, <c>constant = field</c>, <c>field = paramSlot</c>,
    /// or <c>paramSlot = field</c> with no other operations, no GUID/DATETIME2/Boolean flags, and plain integral
    /// operand contracts (for single-table indexed SQL UPDATE/DELETE point seeks; W-01/perf Wave 8).
    /// </summary>
    public bool TryGetSimpleFieldConstantOrParamEquality(
        int paramSlotMin,
        int paramSlotMaxExclusive,
        out ColumnBinding field,
        out NativeVariant constantValue,
        out int paramSlotIndex,
        out bool isConstant,
        out bool rhsDeclaredIntegral)
    {
        field = default;
        constantValue = default;
        paramSlotIndex = -1;
        isConstant = false;
        rhsDeclaredIntegral = false;
        if (_program.Length != 3
            || _program[2].Op != Op.Binary
            || _program[2].Flag
            || _program[2].ExtendedDateTimeFlag
            || _program[2].GuidFlag)
        {
            return false;
        }
        ScalarDescriptor desc = _descriptors[_program[2].Descriptor];
        if (desc.Operation != ScalarOperation.Equal
            || desc.First.Declared is not (VarType.Empty or VarType.I4 or VarType.I2 or VarType.UI1)
            || desc.Second.Declared is not (VarType.Empty or VarType.I4 or VarType.I2 or VarType.UI1))
        {
            return false;
        }
        Instruction a = _program[0];
        Instruction b = _program[1];
        if (a.Flag || b.Flag || a.ExtendedDateTimeFlag || b.ExtendedDateTimeFlag || a.GuidFlag || b.GuidFlag)
        {
            return false;
        }
        if (a.Op == Op.LoadField)
        {
            if (b.Op == Op.LoadConstant)
            {
                NativeVariant c = _constants[b.Operand];
                if (c.Vt is not ((ushort)VarType.I4 or (ushort)VarType.I2 or (ushort)VarType.UI1))
                {
                    return false;
                }
                field = _fields[a.Operand];
                constantValue = c;
                isConstant = true;
                rhsDeclaredIntegral = desc.Second.Declared is VarType.I4 or VarType.I2 or VarType.UI1;
                return true;
            }
            if (b.Op == Op.LoadSlot && b.Operand >= paramSlotMin && b.Operand < paramSlotMaxExclusive)
            {
                field = _fields[a.Operand];
                paramSlotIndex = b.Operand - paramSlotMin;
                rhsDeclaredIntegral = desc.Second.Declared is VarType.I4 or VarType.I2 or VarType.UI1;
                return true;
            }
        }
        else if (b.Op == Op.LoadField)
        {
            if (a.Op == Op.LoadConstant)
            {
                NativeVariant c = _constants[a.Operand];
                if (c.Vt is not ((ushort)VarType.I4 or (ushort)VarType.I2 or (ushort)VarType.UI1))
                {
                    return false;
                }
                field = _fields[b.Operand];
                constantValue = c;
                isConstant = true;
                rhsDeclaredIntegral = desc.First.Declared is VarType.I4 or VarType.I2 or VarType.UI1;
                return true;
            }
            if (a.Op == Op.LoadSlot && a.Operand >= paramSlotMin && a.Operand < paramSlotMaxExclusive)
            {
                field = _fields[b.Operand];
                paramSlotIndex = a.Operand - paramSlotMin;
                rhsDeclaredIntegral = desc.First.Declared is VarType.I4 or VarType.I2 or VarType.UI1;
                return true;
            }
        }
        return false;
    }

    /// <summary>The field when the whole expression is one field reference.</summary>
    public ColumnBinding? BareField => _program.Length == 1 && _program[0].Op == Op.LoadField ? _fields[_program[0].Operand] : null;

    /// <summary>The slot when the whole expression is one slot value.</summary>
    public int? BareSlot => _program.Length == 1 && _program[0].Op == Op.LoadSlot ? _program[0].Operand : null;

    /// <summary>Whether the expression reads any slot in <c>[minInclusive, maxExclusive)</c>.</summary>
    public bool UsesSlotInRange(int minInclusive, int maxExclusive)
    {
        for (int i = 0; i < _program.Length; i++)
        {
            if (_program[i].Op == Op.LoadSlot && _program[i].Operand >= minInclusive && _program[i].Operand < maxExclusive)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>The subquery id when the whole expression is one bare scalar/EXISTS subquery.</summary>
    public int? BareSubquery => _program.Length == 1 && _program[0].Op == Op.Subquery ? _program[0].Operand : null;

    /// <summary>The fields the expression reads, in first-use order.</summary>
    public IReadOnlyList<ColumnBinding> Fields => _fields;

    /// <summary>
    /// The value of the last successful <see cref="Evaluate"/>, borrowed from the program until its next evaluation or
    /// Dispose (a text read straight from a field lies in the program's scratch).
    /// </summary>
    public NativeVariant Value => _stack[0].Value;

    /// <summary>Whether the last successful evaluation produced a GUID value (from a <c>GUID</c> column or <c>{guid {...}}</c> literal).</summary>
    public bool ValueIsGuid => _stack[0].GuidTag;

    /// <summary>Whether the last successful evaluation carries an <c>ExtendedDateTimeTag</c> (<c>DATETIME2</c> column, subquery, or domain result).</summary>
    public bool ValueIsExtendedDateTime => _stack[0].ExtendedDateTimeTag;

    /// <summary>The failure of the last evaluation, set only on its failure path.</summary>
    public ExpressionFailure? LastFailure { get; private set; }

    /// <summary>Whether the last evaluation failure came from a binary comparison involving a stored <c>YESNO</c> field.</summary>
    public bool LastFailureWasStoredBooleanComparison { get; private set; }

    /// <summary>
    /// Whether the last evaluation failure came from a binary comparison involving a stored typed column failing 3464
    /// (r-expr-1b/cmp-stored-lanes calls 131..143; r-def-expr-sql/expr-bigint-stored-compare-convert call 91).
    /// </summary>
    public bool LastFailureWasStoredTypedComparison { get; private set; }

    /// <summary>Whether the last evaluation failure came from a mixed-type <c>BETWEEN</c> comparison failing 3464.</summary>
    public bool LastFailureWasBetweenTypeMismatch { get; private set; }

    /// <summary>Whether the last evaluation failure came from a <c>DATETIME2</c> comparison failing 3464.</summary>
    public bool LastFailureWasExtendedDateTimeComparison { get; private set; }

    /// <summary>Whether the last evaluation failure came from an embedded SQL subquery or domain function.</summary>
    public bool LastFailureWasSubqueryOrDomain { get; private set; }

    private enum Op : byte
    {
        LoadField,
        LoadConstant,
        LoadBytes,

        /// <summary>A value the row supplies (<see cref="IExpressionRow.Slot"/>), borrowed.</summary>
        LoadSlot,
        Unary,
        Binary,
        GuidTextParamEqual,
        GuidScalarSubqueryEqual,
        LongUndeclaredParamEqual,
        NumericLiteralUndeclaredParamEqual,
        Ternary,

        /// <summary>Like with a constant compiled pattern; <see cref="Instruction.Flag"/> marks a subject that leads an index.</summary>
        LikeConstant,
        LikeValue,

        /// <summary>Indexed Text <c>K LIKE '&lt;prefix&gt;*'</c> collation-order prefix match (R-SORT-3 LIKE-RANGE-01/05).</summary>
        LikeCollationPrefix,

        /// <summary>Indexed Memo <c>&lt;= 255</c>-char prefix LIKE guarded against unit-vs-collation divergence (Gate 4 Finding 2).</summary>
        LikeMemoPrefixChecked,

        /// <summary>x In (n values): Equal per value, combined with Or.</summary>
        In,

        /// <summary>x Between low And high: GreaterOrEqual, LessOrEqual, And; the same with the bounds exchanged; Or.</summary>
        Between,

        /// <summary>Pop IIf condition and jump to <see cref="Instruction.Operand"/> if false/Null (lazy IIf).</summary>
        JumpIfFalse,

        /// <summary>Unconditional jump to <see cref="Instruction.Operand"/> (skip false branch of IIf).</summary>
        Jump,

        /// <summary>Reached only when 2-argument IIf takes its omitted false branch: names NotModelled.IIfMissingFalsePart.</summary>
        IIfMissingFalse,

        /// <summary>Expression-layer function call dispatched by <see cref="Instruction.Function"/> with <see cref="Instruction.Operand"/> arguments.</summary>
        CallFunction,

        /// <summary>Evaluate an embedded SQL scalar or EXISTS subquery (<see cref="IExpressionRow.EvaluateSubquery"/>).</summary>
        Subquery,

        /// <summary>Pop left operand and evaluate an embedded SQL IN / ANY / ALL subquery (<see cref="IExpressionRow.EvaluateSubquery"/>).</summary>
        SubqueryWithLeft,

        /// <summary>Evaluate a SQL domain aggregate function (<see cref="IExpressionRow.EvaluateDomain"/>) with <see cref="Instruction.Operand"/> arguments.</summary>
        DomainCall,

        /// <summary>Invoke a bound host function or property via <see cref="HostInvocation"/> (II-10 §§22–26).</summary>
        HostCall,

        /// <summary>Memoize top-of-stack slot into <see cref="_temps"/>[<see cref="Instruction.Operand"/>] without popping (DAG CSE; W-01/perf Wave 10).</summary>
        StoreTemp,

        /// <summary>Push borrowed copy of <see cref="_temps"/>[<see cref="Instruction.Operand"/>] onto the evaluation stack (DAG CSE; W-01/perf Wave 10).</summary>
        LoadTemp,
    }

    [StructLayout(LayoutKind.Auto)]
    private readonly record struct Instruction(Op Op, int Operand, int Descriptor, bool Flag = false, ExprFunction Function = ExprFunction.None, DomainFunction Domain = default, bool ExtendedDateTimeFlag = false, bool GuidFlag = false);

    [StructLayout(LayoutKind.Auto)]
    private struct Slot
    {
        public NativeVariant Value;
        public bool Owned;

        /// <summary>
        /// True when a VT_I2 value originated from a Boolean-typed expression function (CBool, IsNull, IsEmpty, IsError,
        /// IsNumeric, IsDate) or stored Yes/No field so inner VarType/TypeName report 11/"Boolean" while DAO projection stays VT_I2.
        /// </summary>
        public bool BooleanTag;

        /// <summary>
        /// True when a slot originated from a <c>DATETIME2</c> (<c>0x14</c>) column or parameter (including when its
        /// runtime value is <c>VT_NULL</c>), so SQL comparisons, <c>BETWEEN</c>, and date/info functions apply ACE's
        /// <c>DATETIME2</c> rules (<c>r-q49-dt2-draftprops/dt2-select-*</c>).
        /// </summary>
        public bool ExtendedDateTimeTag;

        /// <summary>True when a slot holds a GUID formatted value from a <c>GUID</c> column or <c>{guid {...}}</c> literal.</summary>
        public bool GuidTag;

        /// <summary>
        /// True when a slot holds a <c>0x...</c> SQL hex byte literal (<see cref="Op.LoadBytes"/>), whose inner
        /// <c>VarType</c>/<c>TypeName</c> are <c>8</c>/<c>"String"</c> (<c>evidence/r-def-expr-sql/expr-literals-numeric-suffix-radix</c> calls 287, 294).
        /// </summary>
        public bool ByteLiteralTag;

        /// <summary>
        /// True when a slot originated directly from a stored table column (<see cref="Op.LoadField"/>), distinguishing
        /// stored <c>Byte</c> (<c>VarType = 3</c>; <c>c68b9d07f5.a1</c> calls 378, 518) from slot/parameter <c>VT_UI1</c>.
        /// </summary>
        public bool StoredFieldTag;

        /// <summary>Owned resource returned by a host invocation when it holds a BSTR, array, or object.</summary>
        public OwnedVariant? OwnedResource;

        public Slot Detach()
        {
            Slot copy = this;
            Owned = false;
            OwnedResource = null;
            Value = default;
            BooleanTag = false;
            ExtendedDateTimeTag = false;
            GuidTag = false;
            ByteLiteralTag = false;
            StoredFieldTag = false;
            return copy;
        }
    }

    /// <summary>
    /// Bind a parsed expression to a schema (II-10 §2). Names resolve to fields case-insensitively; a name that is not
    /// one is 3070; functions resolve through <see cref="FunctionInventory"/>; a literal Null right of &lt;&gt; reads
    /// as Is Not Null (qualified.md "W-06 binder"). Failures are ACE's errors or named not-modelled cases.
    /// </summary>
    public static BoundExpression? Bind(ExpressionSyntax syntax, ExpressionSchema schema, ExpressionContext context, out ExpressionFailure? failure) =>
        Bind(syntax, schema, context, hostContext: null, out failure, out _);

    /// <summary>
    /// Bind a parsed expression to a schema with an explicit opt-in <see cref="ExpressionHostContext"/> (II-10 §§22–23, F-92).
    /// When <paramref name="hostContext"/> is null, behavior is identical to standalone binding.
    /// </summary>
    public static BoundExpression? Bind(
        ExpressionSyntax syntax,
        ExpressionSchema schema,
        ExpressionContext context,
        ExpressionHostContext? hostContext,
        out ExpressionFailure? failure) =>
        Bind(syntax, schema, context, hostContext, out failure, out _);

    /// <summary>
    /// Bind a parsed expression with an explicit opt-in <see cref="ExpressionHostContext"/>, exposing the distinct
    /// internal <see cref="SandboxAdmissionCause"/> alongside any public <paramref name="failure"/>.
    /// </summary>
    public static BoundExpression? Bind(
        ExpressionSyntax syntax,
        ExpressionSchema schema,
        ExpressionContext context,
        ExpressionHostContext? hostContext,
        out ExpressionFailure? failure,
        out SandboxAdmissionCause admissionCause)
    {
        failure = syntax.Failure;
        admissionCause = SandboxAdmissionCause.None;
        if (syntax.Root is not { } root)
        {
            return null;
        }
        var b = new Builder(schema, context.Use, context.DatabaseOrder, context.Ansi92Like, calculatedColumn: false, hostContext);
        StaticType type;
        try
        {
            b.PrepareDagMemoization(root);
            type = b.Bind(root, 0).Type;
        }
        catch (BindError e)
        {
            b.DisposePending();
            failure = e.Failure;
            admissionCause = b.AdmissionCause;
            return null;
        }
        failure = null;
        admissionCause = hostContext is not null ? SandboxAdmissionCause.Allowed : SandboxAdmissionCause.None;
        return new BoundExpression(b, context, type, syntax.TakeTexts(), hostContext);
    }

    /// <summary>
    /// Bind one node of a parsed expression (a SQL clause, an aggregate's argument; W-06/parser-binder-scan). The program
    /// borrows the literal texts, so the syntax must outlive it.
    /// </summary>
    public static BoundExpression? Bind(SyntaxNode root, ExpressionSchema schema, ExpressionContext context, out ExpressionFailure? failure) =>
        Bind(root, schema, context, allowBareBinary: false, out failure);

    /// <summary>
    /// Bind one node of a parsed expression, optionally admitting a bare top-level reference to a stored Binary (native
    /// type 9) or OLE / Long Binary (native type 11) column (evidence/r-wire/read-dao, r-wire/read-sql,
    /// r-wire/ado-getrows-tags, r-ado-1b/view-sort-grammar), and/or a bare top-level reference to a stored GUID (native
    /// type 15) column (evidence/r-q54-excl-ddl-ix-cmd/field-meta-and-lockwait-accdb, field-meta-and-lockwait-mdb
    /// calls 135-152) for SELECT projection. Any expression over such a column stays refused as NotModelled.FieldType.
    /// </summary>
    public static BoundExpression? Bind(SyntaxNode root, ExpressionSchema schema, ExpressionContext context, bool allowBareBinary, out ExpressionFailure? failure, bool allowBareGuid = false, bool allowBareComplex = false) =>
        Bind(root, schema, context, hostContext: null, out failure, allowBareBinary, allowBareGuid, allowBareComplex);

    /// <summary>Bind one node of a parsed expression with an optional <see cref="ExpressionHostContext"/>.</summary>
    public static BoundExpression? Bind(
        SyntaxNode root,
        ExpressionSchema schema,
        ExpressionContext context,
        ExpressionHostContext? hostContext,
        out ExpressionFailure? failure,
        bool allowBareBinary = false,
        bool allowBareGuid = false,
        bool allowBareComplex = false)
    {
        var b = new Builder(schema, context.Use, context.DatabaseOrder, context.Ansi92Like, calculatedColumn: false, hostContext);
        StaticType type;
        try
        {
            b.PrepareDagMemoization(root);
            type = b.Bind(root, 0, allowBareBinary, allowBareGuid, allowBareComplex).Type;
        }
        catch (BindError e)
        {
            b.DisposePending();
            failure = e.Failure;
            return null;
        }
        failure = null;
        return new BoundExpression(b, context, type, [], hostContext);
    }

    /// <summary>Parse and bind <paramref name="source"/>.</summary>
    public static BoundExpression? Compile(ReadOnlySpan<char> source, ExpressionSchema schema, ExpressionContext context, out ExpressionFailure? failure)
    {
        using ExpressionSyntax syntax = ExpressionSyntax.Parse(source);
        return Bind(syntax, schema, context, out failure);
    }

    /// <summary>Parse and bind <paramref name="source"/> with an optional <see cref="ExpressionHostContext"/>.</summary>
    public static BoundExpression? Compile(
        ReadOnlySpan<char> source,
        ExpressionSchema schema,
        ExpressionContext context,
        ExpressionHostContext? hostContext,
        out ExpressionFailure? failure) =>
        Compile(source, schema, context, hostContext, out failure, out _);

    /// <summary>Parse and bind <paramref name="source"/> with an optional <see cref="ExpressionHostContext"/>, returning distinct admission cause.</summary>
    public static BoundExpression? Compile(
        ReadOnlySpan<char> source,
        ExpressionSchema schema,
        ExpressionContext context,
        ExpressionHostContext? hostContext,
        out ExpressionFailure? failure,
        out SandboxAdmissionCause admissionCause)
    {
        using ExpressionSyntax syntax = ExpressionSyntax.Parse(source);
        return Bind(syntax, schema, context, hostContext, out failure, out admissionCause);
    }

    /// <summary>Parse and bind <paramref name="source"/> as a calculated-column expression (r-q59, calc-dependency-accdb).</summary>
    internal static BoundExpression? CompileCalculated(ReadOnlySpan<char> source, ExpressionSchema schema, ExpressionContext context, out ExpressionFailure? failure)
    {
        using ExpressionSyntax syntax = ExpressionSyntax.ParseCalculated(source);
        failure = syntax.Failure;
        if (syntax.Root is not { } root)
        {
            return null;
        }
        var b = new Builder(schema, context.Use, context.DatabaseOrder, context.Ansi92Like, calculatedColumn: true);
        StaticType type;
        try
        {
            b.PrepareDagMemoization(root);
            type = b.Bind(root, 0).Type;
        }
        catch (BindError e)
        {
            b.DisposePending();
            failure = e.Failure;
            return null;
        }
        failure = null;
        return new BoundExpression(b, context, type, syntax.TakeTexts());
    }

    /// <summary>
    /// Evaluate on the cursor's current row as a predicate (II-10 §9: Boolean operators precede predicate acceptance):
    /// True when the value is -1, False for 0 and Null, Failed with <see cref="LastFailure"/> otherwise.
    /// </summary>
    public RowTest Test(IRecordCursor cursor) => Verdict(Run(cursor, null, _active));

    /// <summary>Evaluate on a SQL row as a predicate (WHERE, HAVING), by the same rule as <see cref="Test(IRecordCursor)"/>.</summary>
    public RowTest Test(IExpressionRow row) => Verdict(Run(null, row, _active));

    /// <summary>Evaluate on a row; the result is <see cref="Value"/>. False with <see cref="LastFailure"/>.</summary>
    public bool Evaluate(IExpressionRow row) => Evaluate(row, _active);

    /// <summary>
    /// Evaluate under another context of the same plan: the open-time fold of a constant (<see cref="ExpressionContext.Folding"/>,
    /// qualified.md R-EXPR-1 EXPR-STAGE).
    /// </summary>
    public bool Evaluate(IExpressionRow row, ExpressionContext context)
    {
        if (!Run(null, row, context))
        {
            return false;
        }
        _holdsResult = true;
        return true;
    }

    private RowTest Verdict(bool ran)
    {
        if (!ran)
        {
            return RowTest.Failed;
        }
        ref Slot top = ref _stack[0];
        RowTest verdict;
        if (top.ExtendedDateTimeTag)
        {
            verdict = NotTruth();
        }
        else if (TryEvalTruth(top.Value, ScalarDescriptor.Unary(ScalarOperation.CDbl, 0, OperandContract.Expression), "NotModelled.PredicateValue", "WHERE/predicate", predicateOnly: true, out bool truth))
        {
            verdict = truth ? RowTest.Match : RowTest.NoMatch;
        }
        else
        {
            verdict = RowTest.Failed;
        }
        Release(ref top);
        if (_temps.Length > 0)
        {
            ReleaseTemps();
        }
        return verdict;
    }

    private RowTest NotTruth()
    {
        LastFailure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.PredicateValue", "a Boolean expression gave a value that is neither -1, 0 nor Null");
        return RowTest.Failed;
    }

    /// <summary>
    /// Run the program over one cursor or a SQL row; the result is in stack slot 0. False with <see cref="LastFailure"/>
    /// and an empty stack. The result an earlier <see cref="Evaluate"/> left is released first.
    /// </summary>
    /// <summary>Evaluate on a row with an explicit occurrence identity (enables physical-replan non-replay under <see cref="HostOperationScope"/>).</summary>
    public bool Evaluate(IExpressionRow row, long explicitInputOccurrence)
    {
        if (!Run(null, row, _active, explicitInputOccurrence))
        {
            return false;
        }
        _holdsResult = true;
        return true;
    }

    private bool Run(IRecordCursor? cursor, IExpressionRow? row, ExpressionContext context, long? explicitInputOccurrence = null)
    {
        _active = context;
        LastFailureWasStoredBooleanComparison = false;
        LastFailureWasStoredTypedComparison = false;
        LastFailureWasBetweenTypeMismatch = false;
        LastFailureWasExtendedDateTimeComparison = false;
        LastFailureWasSubqueryOrDomain = false;
        LastHostOutcome = null;
        LastAdmissionCause = SandboxAdmissionCause.None;
        if (_holdsResult)
        {
            Release(ref _stack[0]);
            _holdsResult = false;
        }
        if (_temps.Length > 0)
        {
            ReleaseTemps();
        }
        bool enableReplayProtection = explicitInputOccurrence.HasValue;
        long inputOccurrence = explicitInputOccurrence ?? (_hostContext?.OperationScope ?? _defaultOperationScope)?.AllocateInputOccurrence() ?? ++_inputOccurrenceCounter;
        int nestedHostCallOrdinal = 0;
        int sp = 0;
        Slot[] stack = _stack;
        for (int pc = 0; pc < _program.Length; pc++)
        {
            Instruction ins = _program[pc];
            ScalarOutcome r;
            bool booleanTag = false;
            bool extendedDateTimeTag = false;
            bool guidTag = false;
            bool byteLiteralTag = false;
            switch (ins.Op)
            {
                case Op.LoadField:
                    if (!Load(row is null ? cursor : row.Source(_fields[ins.Operand].Source), ins.Operand, ref stack[sp]))
                    {
                        Unwind(sp);
                        return false;
                    }
                    sp++;
                    continue;
                case Op.LoadSlot:
                    stack[sp].Value = row!.Slot(ins.Operand);
                    stack[sp].Owned = false;
                    stack[sp].BooleanTag = stack[sp].Value.Vt == (ushort)VarType.Bool;
                    stack[sp].ExtendedDateTimeTag = ins.Flag;
                    stack[sp].GuidTag = ins.GuidFlag && stack[sp].Value.Vt is not ((ushort)VarType.Null or (ushort)VarType.Empty);
                    stack[sp].ByteLiteralTag = false;
                    stack[sp].StoredFieldTag = false;
                    sp++;
                    continue;
                case Op.StoreTemp:
                    StoreTempSlot(ref stack[sp - 1], ref _temps[ins.Operand]);
                    continue;
                case Op.LoadTemp:
                    stack[sp] = _temps[ins.Operand];
                    stack[sp].Owned = false;
                    stack[sp].OwnedResource = null;
                    sp++;
                    continue;
                case Op.LoadConstant:
                    stack[sp].Value = _constants[ins.Operand];
                    stack[sp].Owned = false;
                    stack[sp].BooleanTag = false;
                    stack[sp].ExtendedDateTimeTag = false;
                    stack[sp].GuidTag = ins.Flag;
                    stack[sp].ByteLiteralTag = false;
                    stack[sp].StoredFieldTag = false;
                    sp++;
                    continue;
                case Op.LoadBytes:
                    {
                        byte[] raw = _byteConstants[ins.Operand];
                        nint array = SafeArrays.Create(VarType.UI1, (0, raw.Length));
                        if (raw.Length > 0)
                        {
                            raw.AsSpan().CopyTo(new Span<byte>((byte*)SafeArrays.ElementPointer(array, 0), raw.Length));
                        }
                        stack[sp].Value = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = array };
                        stack[sp].Owned = true;
                        stack[sp].BooleanTag = false;
                        stack[sp].ExtendedDateTimeTag = false;
                        stack[sp].GuidTag = false;
                        stack[sp].ByteLiteralTag = true;
                        stack[sp].StoredFieldTag = false;
                        sp++;
                        continue;
                    }
                case Op.Unary:
                    {
                        bool prevBool = stack[sp - 1].BooleanTag;
                        bool prevExtDt = stack[sp - 1].ExtendedDateTimeTag;
                        bool prevGuid = stack[sp - 1].GuidTag;
                        bool prevByteLit = stack[sp - 1].ByteLiteralTag;
                        ScalarDescriptor desc = _descriptors[ins.Descriptor];
                        NativeVariant input = stack[sp - 1].Value;
                        if (prevExtDt && input.Vt != (ushort)VarType.Null
                            && (desc.Operation is ScalarOperation.CStr or ScalarOperation.CDate or ScalarOperation.Val
                                || (desc.Operation == ScalarOperation.IsNull && ins.Flag)))
                        {
                            // evidence/r-q49-dt2-draftprops/dt2-select-funcs-convert-dao-ado-accdb &
                            // evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb (fdba6a3bc4.a1 calls 202-203):
                            // CStr(D), CDate(D), Val(D), and IsNull(D) fail 3071 on non-Null DATETIME2; Null keeps standard VBA behavior.
                            // SQL `D IS NULL` uses ins.Flag == false and continues to work on DATETIME2.
                            r = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.ExpressionTooComplex, desc.Site, desc.Operation));
                        }
                        else if (prevExtDt && input.Vt != (ushort)VarType.Null && desc.Operation == ScalarOperation.CVar)
                        {
                            LastFailure = ExpressionFailure.Open(
                                ExpressionPhase.Evaluate,
                                "NotModelled.ExtendedDateTimeConversion",
                                "CVar of non-Null DATETIME2 is not recorded");
                            Unwind(sp);
                            return false;
                        }
                        else if (prevGuid && desc.Operation == ScalarOperation.Val && input.Vt != (ushort)VarType.Null)
                        {
                            // evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb (fdba6a3bc4.a1 calls 198-199):
                            // Val(G) on a non-Null GUID column returns VT_R8 0.0.
                            r = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.R8, Double = 0.0 });
                        }
                        else if (prevGuid && desc.Operation == ScalarOperation.CStr && input.Vt == (ushort)VarType.Bstr)
                        {
                            // evidence/r-q79-ready-gate/guid-wrapper-and-sql-literal (a17424bd21.a1 calls 11[0].1[2], 65[0..4].1[2]):
                            // CStr(U) on a non-Null GUID column strips the "{guid ...}" wrapper and returns bare braced "{XXXXXXXX-XXXX-XXXX-XXXX-XXXXXXXXXXXX}".
                            ReadOnlySpan<char> chars = Bstrs.Chars(input.Pointer);
                            ReadOnlySpan<char> bare = chars.Length >= 8
                                && chars.StartsWith("{guid ", StringComparison.OrdinalIgnoreCase)
                                && chars[^1] == '}'
                                ? chars[6..^1]
                                : chars;
                            nint bstr = Bstrs.FromUnits(bare.Length, bare, static (dest, src) => src.CopyTo(dest));
                            r = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = bstr });
                        }
                        else
                        {
                            r = ScalarKernel.Apply(desc, input, _active);
                        }
                        if (!r.Succeeded
                            && desc.Operation == ScalarOperation.Val
                            && r.Failure.Kind == ScalarFailureKind.NotModelled
                            && r.Failure.Case == NotModelledCase.ValForm)
                        {
                            r = EvaluateValExtended(desc, input, prevExtDt, prevGuid);
                        }
                        if (!r.Succeeded
                            && _active.FoldsAtOpen
                            && desc.Operation == ScalarOperation.Negate
                            && r.Failure.Kind == ScalarFailureKind.Failed
                            && r.Failure.Number == AceError.Overflow)
                        {
                            // r-expr-1b/arith-overflow-promotion (#187/#192, #211/#216): during open-time folding,
                            // VarType(-CInt(-32768)) is 3 ("Long") and VarType(-CLng(-2147483648)) is 5 ("Double");
                            // oleaut32 VarNeg widens Integer -32768 -> Long 32768 and Long -2147483648 -> Double 2147483648.
                            if (input.Vt == (ushort)VarType.I2 && unchecked((short)input.Int64) == short.MinValue)
                            {
                                r = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 32768 });
                            }
                            else if (input.Vt == (ushort)VarType.I4 && unchecked((int)input.Int64) == int.MinValue)
                            {
                                r = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.R8, Double = 2147483648.0 });
                            }
                        }
                        Release(ref stack[sp - 1]);
                        sp--;
                        booleanTag = desc.Operation == ScalarOperation.CVar ? prevBool : ins.Flag;
                        extendedDateTimeTag = desc.Operation == ScalarOperation.CVar && prevExtDt;
                        guidTag = desc.Operation == ScalarOperation.CVar && prevGuid;
                        byteLiteralTag = desc.Operation == ScalarOperation.CVar && prevByteLit;
                        break;
                    }
                case Op.Binary:
                    {
                        ScalarDescriptor desc = _descriptors[ins.Descriptor];
                        NativeVariant left = stack[sp - 2].Value;
                        NativeVariant right = stack[sp - 1].Value;
                        if (desc.Operation is >= ScalarOperation.Equal and <= ScalarOperation.GreaterOrEqual
                            && (stack[sp - 2].ExtendedDateTimeTag || stack[sp - 1].ExtendedDateTimeTag))
                        {
                            r = CompareExtendedDateTime(desc, stack[sp - 2], stack[sp - 1], propagateNull: ins.Flag);
                        }
                        else
                        {
                            r = ScalarKernel.Apply(desc, left, right, _active);
                        }
                        if (r.Succeeded
                            && desc.Operation == ScalarOperation.Add
                            && left.Vt == (ushort)VarType.UI1
                            && right.Vt == (ushort)VarType.UI1
                            && r.Value.Vt == (ushort)VarType.I2)
                        {
                            // r-expr-1/b-mixed-precedence (#135/#136/#275): stored Byte + Byte overflowing 255 widens
                            // to VT_I4 (Long), not oleaut32 VarAdd's VT_I2 (CByte returns VT_I2 so it stays Integer).
                            r = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = unchecked((short)r.Value.Int64) });
                        }
                        Release(ref stack[sp - 1]);
                        Release(ref stack[sp - 2]);
                        sp -= 2;
                        break;
                    }
                case Op.Ternary:
                    {
                        ScalarDescriptor desc = _descriptors[ins.Descriptor];
                        NativeVariant a0 = stack[sp - 3].Value;
                        NativeVariant a1 = stack[sp - 2].Value;
                        NativeVariant a2 = stack[sp - 1].Value;
                        r = ScalarKernel.Apply(desc, a0, a1, a2, _active);
                        if (!r.Succeeded
                            && desc.Operation == ScalarOperation.DateSerial
                            && r.Failure.Kind == ScalarFailureKind.NotModelled
                            && r.Failure.Case is NotModelledCase.TwoDigitYear or NotModelledCase.DateOutOfRange)
                        {
                            r = EvaluateDateSerialExtended(desc, a0, a1, a2);
                        }
                        Release(ref stack[sp - 1]);
                        Release(ref stack[sp - 2]);
                        Release(ref stack[sp - 3]);
                        sp -= 3;
                        break;
                    }
                case Op.LikeConstant:
                    if (stack[sp - 1].ExtendedDateTimeTag)
                    {
                        LastFailure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.ExtendedDateTimeLike", "DATETIME2 value as LIKE operand is not recorded");
                        Unwind(sp);
                        return false;
                    }
                    // evidence/r-q119-dao-find-seek-recovery/find-indexed-text-accdb, find-indexed-text-mdb:
                    // In DAO Find, `S Not Like '*'` evaluates Null to Null (NoMatch), never matching NULL rows.
                    r = ins.Flag && (VarType)stack[sp - 1].Value.Vt == VarType.Null
                        ? ScalarOutcome.Of(ScalarLiterals.Null)
                        : ScalarKernel.Match(_descriptors[ins.Descriptor], stack[sp - 1].Value, _patterns[ins.Operand]!, _active);
                    Release(ref stack[sp - 1]);
                    sp--;
                    // r-def-expr-sql/expr-operator-spellings call 224: VarType('a' Like 'a' Like 'a') = 11, TypeName = "Boolean"
                    // (while 'a' Not Like 'b' and Not 'a' Like 'b' follow Op.Unary(Not) -> Integer/2).
                    booleanTag = r.Succeeded && r.Value.Vt == (ushort)VarType.I2;
                    break;
                case Op.LikeValue:
                    if (stack[sp - 2].ExtendedDateTimeTag || stack[sp - 1].ExtendedDateTimeTag)
                    {
                        LastFailure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.ExtendedDateTimeLike", "DATETIME2 value as LIKE operand is not recorded");
                        Unwind(sp);
                        return false;
                    }
                    // r-expr-1/pat-06-null-and-operand-order call 70 ([ps]=Null LIKE [pp]='*' -> VT_NULL):
                    // runtime LIKE with a non-literal pattern propagates Null whenever either operand is Null.
                    ExpressionContext likeContext = ins.Operand != 0 && !_active.Ansi92Like
                        ? _active.WithAnsi92Like(true)
                        : _active;
                    if ((VarType)stack[sp - 2].Value.Vt == VarType.Null || (VarType)stack[sp - 1].Value.Vt == VarType.Null)
                    {
                        r = ScalarOutcome.Of(ScalarLiterals.Null);
                    }
                    else if (stack[sp - 1].Value.Vt == (ushort)VarType.Bstr)
                    {
                        LikePattern compiledLike = GetOrCompileDynamicLikePattern(Bstrs.Chars(stack[sp - 1].Value.Pointer), likeContext.Ansi92Like);
                        r = ScalarKernel.Match(_descriptors[ins.Descriptor], stack[sp - 2].Value, compiledLike, likeContext);
                    }
                    else
                    {
                        r = ScalarKernel.Match(_descriptors[ins.Descriptor], stack[sp - 2].Value, stack[sp - 1].Value, likeContext);
                    }
                    Release(ref stack[sp - 1]);
                    Release(ref stack[sp - 2]);
                    sp -= 2;
                    booleanTag = r.Succeeded && r.Value.Vt == (ushort)VarType.I2;
                    break;
                case Op.LikeCollationPrefix:
                    if (stack[sp - 1].ExtendedDateTimeTag)
                    {
                        LastFailure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.ExtendedDateTimeLike", "DATETIME2 value as LIKE operand is not recorded");
                        Unwind(sp);
                        return false;
                    }
                    if (!EvalLikeCollationPrefix(stack[sp - 1].Value, ins.Operand, out r))
                    {
                        Unwind(sp);
                        return false;
                    }
                    Release(ref stack[sp - 1]);
                    sp--;
                    // EvalLikeCollationPrefix returns VT_BOOL directly, so VarType/TypeName already report 11/"Boolean".
                    break;
                case Op.LikeMemoPrefixChecked:
                    {
                        if (stack[sp - 1].ExtendedDateTimeTag)
                        {
                            LastFailure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.ExtendedDateTimeLike", "DATETIME2 value as LIKE operand is not recorded");
                            Unwind(sp);
                            return false;
                        }
                        NativeVariant subj = stack[sp - 1].Value;
                        if (subj.Vt == (ushort)VarType.Null)
                        {
                            r = ScalarOutcome.Of(ScalarLiterals.Null);
                            Release(ref stack[sp - 1]);
                            sp--;
                            break;
                        }
                        ScalarOutcome unitOutcome = ScalarKernel.Match(
                            ScalarDescriptor.Binary(ScalarOperation.Like, 0, OperandContract.Expression, OperandContract.Literal),
                            subj,
                            _patterns[ins.Operand]!,
                            _active);
                        if (!unitOutcome.Succeeded)
                        {
                            r = unitOutcome;
                            Release(ref stack[sp - 1]);
                            sp--;
                            break;
                        }
                        if (!EvalLikeCollationPrefix(subj, ins.Descriptor, out ScalarOutcome colOutcome))
                        {
                            Release(ref stack[sp - 1]);
                            Unwind(sp - 1);
                            return false;
                        }
                        Release(ref stack[sp - 1]);
                        sp--;
                        if (unitOutcome.Value.Vt == (ushort)VarType.I2 && colOutcome.Succeeded && colOutcome.Value.Vt == (ushort)VarType.Bool)
                        {
                            bool unitMatch = (short)unitOutcome.Value.Int64 != 0;
                            bool colMatch = (short)colOutcome.Value.Int64 != 0;
                            if (unitMatch != colMatch)
                            {
                                LastFailure = ExpressionFailure.Open(
                                    ExpressionPhase.Evaluate,
                                    "NotModelled.IndexedLike",
                                    "indexed Memo <=255-char LIKE prefix where collation-range and unit-by-unit match diverge is not recorded");
                                Unwind(sp);
                                return false;
                            }
                        }
                        r = unitOutcome;
                        booleanTag = r.Succeeded && r.Value.Vt == (ushort)VarType.I2;
                        break;
                    }
                case Op.In:
                    r = In(ref sp, ins);
                    break;
                case Op.JumpIfFalse:
                    if (!EvalIIfCondition(ref sp, ins.Descriptor, out bool truth))
                    {
                        Unwind(sp);
                        return false;
                    }
                    if (!truth)
                    {
                        pc = ins.Operand - 1;
                    }
                    continue;
                case Op.Jump:
                    pc = ins.Operand - 1;
                    continue;
                case Op.IIfMissingFalse:
                    LastFailure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.IIfMissingFalsePart", "IIf with 2 arguments and a false or Null condition is not recorded");
                    Unwind(sp);
                    return false;
                case Op.CallFunction:
                    if (!CallFunction(ref sp, ins, out r, out booleanTag, out bool pushed))
                    {
                        Unwind(sp);
                        return false;
                    }
                    if (pushed)
                    {
                        continue;
                    }
                    break;
                case Op.Subquery:
                    {
                        NativeVariant subVal = default;
                        ExpressionFailure? subFail = null;
                        if (row is null || !row.EvaluateSubquery(ins.Operand, default, out subVal, out subFail))
                        {
                            LastFailure = subFail ?? ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.Subquery", "subquery evaluation requires a SQL row");
                            LastFailureWasSubqueryOrDomain = true;
                            Unwind(sp);
                            return false;
                        }
                        stack[sp].Value = subVal;
                        stack[sp].Owned = subVal.Vt is (ushort)VarType.Bstr or (ushort)(VarType.Array | VarType.UI1);
                        stack[sp].BooleanTag = (ins.Flag && subVal.Vt == (ushort)VarType.I2) || subVal.Vt == (ushort)VarType.Bool;
                        stack[sp].ExtendedDateTimeTag = !ins.Flag && ins.ExtendedDateTimeFlag;
                        stack[sp].GuidTag = false;
                        stack[sp].ByteLiteralTag = false;
                        sp++;
                        continue;
                    }
                case Op.SubqueryWithLeft:
                    {
                        NativeVariant left = stack[sp - 1].Value;
                        NativeVariant subVal = default;
                        ExpressionFailure? subFail = null;
                        bool ok = row is not null && row.EvaluateSubquery(ins.Operand, left, out subVal, out subFail);
                        subFail ??= ok ? null : ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.Subquery", "subquery evaluation requires a SQL row");
                        Release(ref stack[sp - 1]);
                        sp--;
                        if (!ok)
                        {
                            LastFailure = subFail;
                            LastFailureWasSubqueryOrDomain = true;
                            Unwind(sp);
                            return false;
                        }
                        stack[sp].Value = subVal;
                        stack[sp].Owned = subVal.Vt is (ushort)VarType.Bstr or (ushort)(VarType.Array | VarType.UI1);
                        stack[sp].BooleanTag = (ins.Flag && subVal.Vt == (ushort)VarType.I2) || subVal.Vt == (ushort)VarType.Bool;
                        stack[sp].ExtendedDateTimeTag = !ins.Flag && ins.ExtendedDateTimeFlag;
                        stack[sp].GuidTag = false;
                        stack[sp].ByteLiteralTag = false;
                        sp++;
                        continue;
                    }
                case Op.DomainCall:
                    {
                        int n = ins.Operand;
                        int first = sp - n;
                        DomainArgsBuffer argBuf = default;
                        Span<NativeVariant> args = argBuf[..n];
                        for (int i = 0; i < n; i++)
                        {
                            if (stack[first + i].ExtendedDateTimeTag)
                            {
                                LastFailure = ExpressionFailure.Open(
                                    ExpressionPhase.Evaluate,
                                    "NotModelled.ExtendedDateTimeDomainArg",
                                    $"{ins.Domain}: passing a DATETIME2 column or value as a domain-function argument is not recorded");
                                LastFailureWasSubqueryOrDomain = true;
                                Unwind(sp);
                                return false;
                            }
                            args[i] = stack[first + i].Value;
                        }
                        NativeVariant domVal = default;
                        bool domIsDt2 = false;
                        ExpressionFailure? domFail = null;
                        bool ok = row is not null && row.EvaluateDomain(ins.Domain, args, ins.Descriptor, out domVal, out domIsDt2, out domFail);
                        domFail ??= ok ? null : ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.DomainFunction", $"{ins.Domain}: domain function evaluation requires a SQL row");
                        for (int i = first; i < sp; i++)
                        {
                            Release(ref stack[i]);
                        }
                        sp = first;
                        if (!ok)
                        {
                            LastFailure = domFail;
                            LastFailureWasSubqueryOrDomain = true;
                            Unwind(sp);
                            return false;
                        }
                        stack[sp].Value = domVal;
                        stack[sp].Owned = domVal.Vt is (ushort)VarType.Bstr or (ushort)(VarType.Array | VarType.UI1);
                        stack[sp].BooleanTag = domVal.Vt == (ushort)VarType.Bool;
                        stack[sp].ExtendedDateTimeTag = domIsDt2;
                        stack[sp].GuidTag = false;
                        stack[sp].ByteLiteralTag = false;
                        sp++;
                        continue;
                    }
                case Op.HostCall:
                    {
                        int n = ins.Operand;
                        int first = sp - n;
                        BoundFunction boundFn = _hostFunctions[ins.Descriptor];
                        if (_hostContext is null
                            || _hostContext.Registry is null
                            || !string.Equals(_hostContext.BindingScopeIdentity, boundFn.BindingScopeIdentity, StringComparison.Ordinal)
                            || _hostContext.BindingScopeGeneration != boundFn.BindingScopeGeneration)
                        {
                            for (int i = first; i < sp; i++)
                            {
                                Release(ref stack[i]);
                            }
                            sp = first;
                            LastAdmissionCause = SandboxAdmissionCause.EntryRevokedOrChanged;
                            LastFailure = HostInvocation.MapAdmissionDenial(
                                boundFn.Descriptor.CanonicalName,
                                SandboxAdmissionCause.EntryRevokedOrChanged,
                                _hostContext?.Route ?? HostExpressionRoute.StandaloneDao,
                                $"Bound host function '{boundFn.Descriptor.CanonicalName}' cannot execute across a missing registry or changed binding scope.",
                                _active.Use);
                            Unwind(sp);
                            return false;
                        }
                        HostCallInput[] callInputs = n == 0 ? [] : new HostCallInput[n];
                        for (int i = 0; i < n; i++)
                        {
                            if (stack[first + i].ExtendedDateTimeTag)
                            {
                                LastFailure = ExpressionFailure.Open(
                                    ExpressionPhase.Evaluate,
                                    "NotModelled.ExtendedDateTimeHostCall",
                                    $"{boundFn.Descriptor.CanonicalName}: passing a DATETIME2 column or value to a host function is not recorded");
                                Unwind(sp);
                                return false;
                            }
                            callInputs[i] = HostCallInput.Value(stack[first + i].Value, boundFn.ExpressionNodeId + 1 + i);
                        }
                        HostOperationScope scope = _hostContext.OperationScope ?? _defaultOperationScope!;
                        using HostInvokerLease callLease = boundFn.Lease.CloneLease();
                        HostInvocationOutcome hostOutcome = HostInvocation.PrepareAndExecute(
                            boundFn.Descriptor,
                            _hostContext.Registry,
                            _hostContext.PolicyPublisher,
                            scope,
                            callInputs,
                            _hostContext.Route,
                            _active.Lcid,
                            boundFn.ExpressionNodeId,
                            inputOccurrence,
                            nestedHostCallOrdinal++,
                            pinnedRegistryIncarnation: boundFn.RegistryIncarnation,
                            use: _active.Use,
                            enableOccurrenceReplayProtection: enableReplayProtection);

                        for (int i = first; i < sp; i++)
                        {
                            Release(ref stack[i]);
                        }
                        sp = first;

                        LastHostOutcome = hostOutcome;
                        LastAdmissionCause = hostOutcome.AdmissionCause;
                        if (!hostOutcome.Succeeded)
                        {
                            LastFailure = hostOutcome.Failure ?? ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.HostInvocation", $"{boundFn.Descriptor.CanonicalName}: host invocation failed");
                            hostOutcome.Dispose();
                            Unwind(sp);
                            return false;
                        }

                        OwnedVariant? val = hostOutcome.TakeValue();
                        if (val is null)
                        {
                            stack[sp].Value = default;
                            stack[sp].Owned = false;
                            stack[sp].OwnedResource = null;
                            stack[sp].BooleanTag = false;
                            stack[sp].ExtendedDateTimeTag = false;
                            stack[sp].GuidTag = false;
                            stack[sp].ByteLiteralTag = false;
                        }
                        else
                        {
                            NativeVariant nv = *val.Pointer;
                            if (nv.Vt == (ushort)VarType.Bstr || VarTypes.IsArray((VarType)nv.Vt) || VarTypes.IsObject((VarType)nv.Vt))
                            {
                                stack[sp].Value = nv;
                                stack[sp].Owned = true;
                                stack[sp].OwnedResource = val;
                            }
                            else
                            {
                                stack[sp].Value = nv;
                                stack[sp].Owned = false;
                                stack[sp].OwnedResource = null;
                                val.Dispose();
                            }
                            stack[sp].BooleanTag = nv.Vt == (ushort)VarType.Bool;
                            stack[sp].ExtendedDateTimeTag = false;
                            stack[sp].GuidTag = false;
                            stack[sp].ByteLiteralTag = false;
                        }
                        hostOutcome.Dispose();
                        sp++;
                        continue;
                    }
                case Op.GuidTextParamEqual:
                    {
                        Slot guidSlot = ins.Flag ? stack[sp - 1] : stack[sp - 2];
                        Slot paramSlot = ins.Flag ? stack[sp - 2] : stack[sp - 1];
                        bool guidIsNull = guidSlot.Value.Vt == (ushort)VarType.Null;
                        bool paramIsBstr = paramSlot.Value.Vt == (ushort)VarType.Bstr;
                        bool recordedParamText = paramIsBstr && IsRecordedGuidTextParamEqualityInput(Bstrs.Chars(paramSlot.Value.Pointer));
                        Release(ref stack[sp - 1]);
                        Release(ref stack[sp - 2]);
                        sp -= 2;
                        if (!recordedParamText)
                        {
                            LastFailure = ExpressionFailure.Open(
                                ExpressionPhase.Evaluate,
                                "NotModelled.FieldType",
                                "comparing a GUID column against an unrecorded parameter value form in WHERE");
                            Unwind(sp);
                            return false;
                        }
                        r = guidIsNull
                            ? ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.Null })
                            : ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.I2, Int64 = 0 });
                        break;
                    }
                case Op.GuidScalarSubqueryEqual:
                    {
                        // evidence/r-q108-ready-gate/sql-aggregates-mixed-order-and-subquery-types-accdb-mdb (3ea204a5af.a1
                        // calls 1406, 1410 ACCDB & 2495, 2499 MDB): WHERE G = (SELECT Min(G) ...) and
                        // WHERE G = (SELECT TOP 1 G ...) open cleanly and return 0 rows (both sides already evaluated,
                        // so >1-row 3354 fires during Op.Subquery before reaching here).
                        bool anyNull = stack[sp - 1].Value.Vt == (ushort)VarType.Null
                            || stack[sp - 2].Value.Vt == (ushort)VarType.Null;
                        Release(ref stack[sp - 1]);
                        Release(ref stack[sp - 2]);
                        sp -= 2;
                        r = anyNull
                            ? ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.Null })
                            : ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.I2, Int64 = 0 });
                        break;
                    }
                case Op.LongUndeclaredParamEqual:
                    {
                        Slot fieldSlot = ins.Flag ? stack[sp - 1] : stack[sp - 2];
                        Slot paramSlot = ins.Flag ? stack[sp - 2] : stack[sp - 1];
                        bool fieldNull = fieldSlot.Value.Vt == (ushort)VarType.Null;
                        bool paramNull = paramSlot.Value.Vt == (ushort)VarType.Null;
                        bool fieldI4 = fieldSlot.Value.Vt == (ushort)VarType.I4;
                        int fieldVal = fieldI4 ? (int)fieldSlot.Value.Int64 : 0;
                        int paramVal = 0;
                        bool paramOk = paramSlot.Value.Vt == (ushort)VarType.I4
                            ? (paramVal = (int)paramSlot.Value.Int64) == paramVal
                            : paramSlot.Value.Vt == (ushort)VarType.Bstr
                                && TryParseStrictSignedInt(Bstrs.Chars(paramSlot.Value.Pointer), out paramVal);
                        Release(ref stack[sp - 1]);
                        Release(ref stack[sp - 2]);
                        sp -= 2;
                        if (!fieldNull && !paramNull && (!fieldI4 || !paramOk))
                        {
                            LastFailure = ExpressionFailure.Open(
                                ExpressionPhase.Evaluate,
                                "NotModelled.ParameterComparison",
                                "comparing a Long column against an unrecorded undeclared parameter value form in WHERE");
                            Unwind(sp);
                            return false;
                        }
                        if (fieldNull || paramNull)
                        {
                            r = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.Null });
                        }
                        else
                        {
                            // evidence/r-sql-1/b-parameters (f46d9b1572.a1 calls 44, 47) &
                            // evidence/r-q102-ready-gate/querydef-mvf-join-delimited-and-params-accdb (3ecc609562.a1 calls 222, 246):
                            // ins.Operand encodes the effective ScalarOperation with fieldVal on the left.
                            ScalarOperation cmpOp = (ScalarOperation)ins.Operand;
                            bool matched = cmpOp switch
                            {
                                ScalarOperation.Equal => fieldVal == paramVal,
                                ScalarOperation.NotEqual => fieldVal != paramVal,
                                ScalarOperation.Less => fieldVal < paramVal,
                                ScalarOperation.LessOrEqual => fieldVal <= paramVal,
                                ScalarOperation.Greater => fieldVal > paramVal,
                                ScalarOperation.GreaterOrEqual => fieldVal >= paramVal,
                                _ => false,
                            };
                            r = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.I2, Int64 = matched ? -1 : 0 });
                            booleanTag = true;
                        }
                        break;
                    }
                case Op.NumericLiteralUndeclaredParamEqual:
                    {
                        // evidence/r-expr-1/b-floating-fidelity (b3769829ab.a1 #95..#155):
                        // SELECT [u] AS v, [u] = 0 AS z FROM One where [u] is an undeclared parameter
                        // ("-0" -> -1, "4.94065645841247E-324"/"1.401298E-45" -> 0, "nan"/"inf"/"-inf" -> 3464).
                        Slot literalSlot = ins.Flag ? stack[sp - 2] : stack[sp - 1];
                        Slot paramSlot = ins.Flag ? stack[sp - 1] : stack[sp - 2];
                        bool anyNull = literalSlot.Value.Vt == (ushort)VarType.Null || paramSlot.Value.Vt == (ushort)VarType.Null;
                        ScalarDescriptor eqDesc = _descriptors[ins.Descriptor];
                        if (anyNull)
                        {
                            Release(ref stack[sp - 1]);
                            Release(ref stack[sp - 2]);
                            sp -= 2;
                            r = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.Null });
                            break;
                        }
                        if (paramSlot.Value.Vt == (ushort)VarType.Bstr)
                        {
                            ScalarOutcome numConv = ScalarKernel.Apply(
                                ScalarDescriptor.Unary(ScalarOperation.CDbl, eqDesc.Site, OperandContract.Expression),
                                paramSlot.Value,
                                _active);
                            if (!numConv.Succeeded)
                            {
                                Release(ref stack[sp - 1]);
                                Release(ref stack[sp - 2]);
                                sp -= 2;
                                if (numConv.Failure.Kind == ScalarFailureKind.NotModelled)
                                {
                                    r = numConv;
                                    break;
                                }
                                if (numConv.Failure.Number == AceError.TypeMismatch)
                                {
                                    r = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.TypeMismatch, eqDesc.Site, ScalarOperation.Equal));
                                    break;
                                }
                                LastFailure = ExpressionFailure.Open(
                                    ExpressionPhase.Evaluate,
                                    "NotModelled.ParameterComparison",
                                    $"comparing an undeclared parameter whose CDbl conversion failed with ACE {numConv.Failure.Number} against a numeric literal");
                                Unwind(sp);
                                return false;
                            }
                            NativeVariant leftVal = ins.Flag ? literalSlot.Value : numConv.Value;
                            NativeVariant rightVal = ins.Flag ? numConv.Value : literalSlot.Value;
                            r = ScalarKernel.Apply(eqDesc, leftVal, rightVal, _active);
                            numConv.Clear();
                            Release(ref stack[sp - 1]);
                            Release(ref stack[sp - 2]);
                            sp -= 2;
                            booleanTag = r.Succeeded && r.Value.Vt == (ushort)VarType.I2;
                            break;
                        }
                        if (paramSlot.Value.Vt is (ushort)VarType.UI1 or (ushort)VarType.I2 or (ushort)VarType.I4
                            or (ushort)VarType.R4 or (ushort)VarType.R8 or (ushort)VarType.Currency or (ushort)VarType.Decimal)
                        {
                            NativeVariant leftVal = stack[sp - 2].Value;
                            NativeVariant rightVal = stack[sp - 1].Value;
                            r = ScalarKernel.Apply(eqDesc, leftVal, rightVal, _active);
                            Release(ref stack[sp - 1]);
                            Release(ref stack[sp - 2]);
                            sp -= 2;
                            booleanTag = r.Succeeded && r.Value.Vt == (ushort)VarType.I2;
                            break;
                        }
                        Release(ref stack[sp - 1]);
                        Release(ref stack[sp - 2]);
                        sp -= 2;
                        LastFailure = ExpressionFailure.Open(
                            ExpressionPhase.Evaluate,
                            "NotModelled.ParameterComparison",
                            "comparing an undeclared parameter with a non-text/non-numeric value against a numeric literal");
                        Unwind(sp);
                        return false;
                    }
                default:
                    r = Between(ref sp, ins);
                    break;
            }
            if (!r.Succeeded)
            {
                LastFailure = ExpressionFailure.Of(r.Failure);
                LastFailureWasStoredBooleanComparison = ins.Op == Op.Binary
                    && r.Failure.Operation is >= ScalarOperation.Equal and <= ScalarOperation.GreaterOrEqual
                    && IsStoredBoolean(_descriptors[ins.Descriptor]);
                LastFailureWasStoredTypedComparison = ins.Op == Op.Binary
                    && r.Failure.Kind == ScalarFailureKind.Failed
                    && r.Failure.Number == AceError.TypeMismatch
                    && r.Failure.Operation is >= ScalarOperation.Equal and <= ScalarOperation.GreaterOrEqual
                    && IsStoredTypedComparison(_descriptors[ins.Descriptor]);
                LastFailureWasBetweenTypeMismatch = ins.Op == Op.Between
                    && r.Failure.Kind == ScalarFailureKind.Failed
                    && r.Failure.Number == AceError.TypeMismatch;
                Unwind(sp);
                return false;
            }
            stack[sp].Value = r.Value;
            stack[sp].Owned = r.Type == VarType.Bstr;
            stack[sp].BooleanTag = booleanTag;
            stack[sp].ExtendedDateTimeTag = extendedDateTimeTag;
            stack[sp].GuidTag = guidTag;
            stack[sp].ByteLiteralTag = byteLiteralTag;
            stack[sp].StoredFieldTag = false;
            sp++;
        }
        return true;
    }

    private static bool IsStoredBoolean(in ScalarDescriptor d) =>
        (d.First.Origin == OperandOrigin.Field && d.First.Declared == VarType.Bool)
        || (d.Second.Origin == OperandOrigin.Field && d.Second.Declared == VarType.Bool);

    private static bool IsStoredTypedComparison(in ScalarDescriptor d) =>
        (d.First.Origin == OperandOrigin.Field && d.First.Declared is VarType.Bool or VarType.I4 or VarType.R8 or VarType.I8 or VarType.Bstr)
        || (d.Second.Origin == OperandOrigin.Field && d.Second.Declared is VarType.Bool or VarType.I4 or VarType.R8 or VarType.I8 or VarType.Bstr);

    /// <summary>
    /// x In (v1 … vn) (qualified.md "R-EXPR-1 Branch D (In)", r-q3-sql/in-phase): Null when x is Null; otherwise the
    /// comparisons x = vi in order, the first True giving -1 without comparing the rest (1 In (1, 'x') is -1, 'x' In (1, 2)
    /// fails 3464), a failing comparison failing the In, and a Null comparison counting as False (1 In (Null, 2) is 0;
    /// r-sql-13b/sub-in-list-null-forms: NOT IN (1, Null) keeps the rows that are neither 1 nor Null). The operands are
    /// then released.
    /// </summary>
    private ScalarOutcome In(ref int sp, Instruction ins)
    {
        int n = ins.Operand, x = sp - n - 1;
        ScalarOutcome result;
        bool leftExt = _stack[x].ExtendedDateTimeTag;
        if (leftExt)
        {
            for (int i = 0; i < n; i++)
            {
                if (_stack[x + 1 + i].ExtendedDateTimeTag)
                {
                    LastFailureWasExtendedDateTimeComparison = true;
                    result = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.TypeMismatch, _descriptors[ins.Descriptor + i].Site, _descriptors[ins.Descriptor + i].Operation));
                    goto Release;
                }
            }
        }
        if ((VarType)_stack[x].Value.Vt == VarType.Null)
        {
            result = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.Null });
        }
        else
        {
            result = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.I2, Int64 = 0 });
            for (int i = 0; i < n; i++)
            {
                bool ext = leftExt || _stack[x + 1 + i].ExtendedDateTimeTag;
                ScalarOutcome eq = ext
                    ? CompareExtendedDateTime(_descriptors[ins.Descriptor + i], _stack[x], _stack[x + 1 + i])
                    : ScalarKernel.Apply(_descriptors[ins.Descriptor + i], _stack[x].Value, _stack[x + 1 + i].Value, _active);
                if (!eq.Succeeded || (eq.Type != VarType.Null && eq.Value.Int64 != 0))
                {
                    result = eq;
                    break;
                }
            }
        }
    Release:
        for (int i = x; i < sp; i++)
        {
            Release(ref _stack[i]);
        }
        sp = x;
        return result;
    }

    /// <summary>
    /// x Between a And b, with the bounds in either order (qualified.md "R-EXPR-1 Branch D: Between"): ((x &gt;= a) And
    /// (x &lt;= b)) Or ((x &gt;= b) And (x &lt;= a)) through the kernel's Kleene operators; a failing comparison fails it.
    /// </summary>
    private ScalarOutcome Between(ref int sp, Instruction ins)
    {
        int x = sp - 3;
        ScalarOutcome result = Within(ins.Descriptor, x, x + 1, x + 2);
        if (result.Succeeded)
        {
            ScalarOutcome reversed = Within(ins.Descriptor + 3, x, x + 2, x + 1);
            result = reversed.Succeeded ? ScalarKernel.Apply(_descriptors[ins.Descriptor + 6], result.Value, reversed.Value, _active) : reversed;
        }
        for (int i = x; i < sp; i++)
        {
            Release(ref _stack[i]);
        }
        sp = x;
        return result;
    }

    /// <summary>(x &gt;= low) And (x &lt;= high), with the three descriptors from <paramref name="d"/>.</summary>
    private ScalarOutcome Within(int d, int x, int low, int high)
    {
        bool extGe = _stack[x].ExtendedDateTimeTag || _stack[low].ExtendedDateTimeTag;
        ScalarOutcome ge = extGe
            ? CompareExtendedDateTime(_descriptors[d], _stack[x], _stack[low])
            : ScalarKernel.Apply(_descriptors[d], _stack[x].Value, _stack[low].Value, _active);
        if (!ge.Succeeded)
        {
            return ge;
        }
        bool extLe = _stack[x].ExtendedDateTimeTag || _stack[high].ExtendedDateTimeTag;
        ScalarOutcome le = extLe
            ? CompareExtendedDateTime(_descriptors[d + 1], _stack[x], _stack[high])
            : ScalarKernel.Apply(_descriptors[d + 1], _stack[x].Value, _stack[high].Value, _active);
        return le.Succeeded ? ScalarKernel.Apply(_descriptors[d + 2], ge.Value, le.Value, _active) : le;
    }

    /// <summary>
    /// Chronological comparison involving at least one <c>DATETIME2</c> column or parameter
    /// (<c>evidence/r-q49-dt2-draftprops/dt2-select-compare-accdb</c>, <c>dt2-params-dao-querydef-accdb</c>):
    /// <list type="bullet">
    /// <item>Two <c>DATETIME2</c> operands (<c>D = D2</c>, <c>D &lt; D2</c>, <c>D &gt; D2</c>, or <c>D = p</c> with
    /// <c>PARAMETERS p DateTime2</c>): fail 3464 if either side is <c>Null</c>; otherwise compare chronologically.</item>
    /// <item>One <c>DATETIME2</c> operand against a literal or <c>DateTime</c> parameter: propagate <c>Null</c>; parse
    /// <c>BSTR</c> or <c>VT_DATE</c> chronologically; refuse unparseable values with 3464.</item>
    /// </list>
    /// </summary>
    private ScalarOutcome CompareExtendedDateTime(in ScalarDescriptor desc, in Slot left, in Slot right, bool propagateNull = false)
    {
        bool leftNull = left.Value.Vt == (ushort)VarType.Null;
        bool rightNull = right.Value.Vt == (ushort)VarType.Null;
        if (left.ExtendedDateTimeTag && right.ExtendedDateTimeTag && !propagateNull)
        {
            if (leftNull || rightNull)
            {
                LastFailureWasExtendedDateTimeComparison = true;
                return ScalarOutcome.Fail(ScalarFailure.Ace(AceError.TypeMismatch, desc.Site, desc.Operation));
            }
        }
        else if (leftNull || rightNull)
        {
            return ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.Null });
        }
        if (!TryReadExtendedDateTimeArg(desc, left, out ExtendedDateTimeValue a, out ScalarOutcome fail)
            || !TryReadExtendedDateTimeArg(desc, right, out ExtendedDateTimeValue b, out fail))
        {
            LastFailureWasExtendedDateTimeComparison = true;
            return fail;
        }
        int cmp = a.CompareTo(b);
        bool truth = desc.Operation switch
        {
            ScalarOperation.Equal => cmp == 0,
            ScalarOperation.NotEqual => cmp != 0,
            ScalarOperation.Less => cmp < 0,
            ScalarOperation.LessOrEqual => cmp <= 0,
            ScalarOperation.Greater => cmp > 0,
            ScalarOperation.GreaterOrEqual => cmp >= 0,
            _ => false,
        };
        return ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.I2, Int64 = truth ? 0xFFFF : 0 });
    }

    private static bool TryReadExtendedDateTimeBytes(in NativeVariant v, out ExtendedDateTimeValue dt2)
    {
        dt2 = default;
        if (v.Vt != (ushort)(VarType.Array | VarType.UI1) || v.Pointer == 0)
        {
            return false;
        }
        if (!SafeArrays.TryGetShape(v.Pointer, out (int Lower, int Count)[] shape, out _, out _)
            || shape.Length != 1
            || shape[0].Count != ExtendedDateTimeCodec.PayloadBytes)
        {
            return false;
        }
        ReadOnlySpan<byte> bytes = new(SafeArrays.ElementPointer(v.Pointer, shape[0].Lower), ExtendedDateTimeCodec.PayloadBytes);
        return ExtendedDateTimeCodec.TryDecode(bytes, out dt2);
    }

    private bool TryReadExtendedDateTimeArg(in ScalarDescriptor desc, in Slot slot, out ExtendedDateTimeValue dt2, out ScalarOutcome fail)
    {
        fail = default;
        if (slot.ExtendedDateTimeTag)
        {
            if (TryReadExtendedDateTimeBytes(slot.Value, out dt2))
            {
                return true;
            }
            fail = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.TypeMismatch, desc.Site, desc.Operation));
            return false;
        }
        if (slot.Value.Vt == (ushort)VarType.Bstr)
        {
            if (ExtendedDateTimeCodec.TryParseText(Bstrs.Chars(slot.Value.Pointer), out dt2))
            {
                return true;
            }
            fail = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.TypeMismatch, desc.Site, desc.Operation));
            return false;
        }
        if (slot.Value.Vt == (ushort)VarType.Date)
        {
            if (ExtendedDateTimeCodec.TryFromOleDate(slot.Value.Double, out dt2))
            {
                return true;
            }
            fail = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.TypeMismatch, desc.Site, desc.Operation));
            return false;
        }
        dt2 = default;
        fail = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.TypeMismatch, desc.Site, desc.Operation));
        return false;
    }

    private static bool TryParseStrictSignedInt(ReadOnlySpan<char> text, out int value)
    {
        value = 0;
        if (text.IsEmpty)
        {
            return false;
        }
        int start = text[0] == '-' ? 1 : 0;
        if (start >= text.Length)
        {
            return false;
        }
        for (int i = start; i < text.Length; i++)
        {
            if (!char.IsAsciiDigit(text[i]))
            {
                return false;
            }
        }
        return int.TryParse(text, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out value);
    }

    private static readonly System.Buffers.SearchValues<char> UnprobedGuidDelimiters =
        System.Buffers.SearchValues.Create(['{', '}', '(', ')']);

    private static bool IsRecordedNonMatchingGuidWhereText(ReadOnlySpan<char> text)
    {
        if (text.Length == 0 || Guid.TryParseExact(text, "D", out _))
        {
            return true;
        }
        if (text.Length >= 8
            && text.StartsWith("{guid ", StringComparison.OrdinalIgnoreCase)
            && text[^1] == '}'
            && Guid.TryParseExact(text.Slice(6, text.Length - 7).Trim(), "B", out _))
        {
            return true;
        }
        return !text.ContainsAny(UnprobedGuidDelimiters) && !Guid.TryParse(text, out _);
    }

    private static bool IsRecordedGuidTextParamEqualityInput(ReadOnlySpan<char> text) =>
        Guid.TryParseExact(text, "B", out _) || IsRecordedNonMatchingGuidWhereText(text);

    private static OleUDate ToExtendedUDate(ExtendedDateTimeValue dt2)
    {
        dt2.ToComponents(out int year, out int month, out int day, out int hour, out int minute, out int second, out _);
        DateTime d = new(year, month, day);
        return new OleUDate
        {
            St = new OleSystemTime
            {
                Year = (ushort)year,
                Month = (ushort)month,
                DayOfWeek = (ushort)d.DayOfWeek,
                Day = (ushort)day,
                Hour = (ushort)hour,
                Minute = (ushort)minute,
                Second = (ushort)second,
                Milliseconds = 0,
            },
            DayOfYear = (ushort)d.DayOfYear,
        };
    }

    /// <summary>
    /// InStr([start,] string1, string2[, compare]) (r-expr-1b/str-instr-compare-modes, r-expr-1/a-optional-arguments,
    /// r-expr-1b/null-propagation-functions, r-str-ado-act/str-projection, qualified.md R-EXPR-1 EXPR-INVENTORY):
    /// 2 args use start=1 and text compare; 3 args take (start, s1, s2); 4 args add compare (0 binary, 1 text, 2 or &lt;0
    /// error 5, &gt;2 named). Start &lt;= 0 or 2147483647 fails 5; start in 1073741825..2147483646 is named (qualified.md).
    /// Null s1 or s2 yields Null; empty s1 yields 0; empty s2 on non-empty s1 yields start.
    /// </summary>
    private bool InStr(ref int sp, Instruction ins, out ScalarOutcome result)
    {
        int n = ins.Operand, first = sp - n;
        int d = ins.Descriptor;
        int site = _descriptors[d].Site;
        result = default;
        ScalarOutcome conv1 = default, conv2 = default;
        try
        {
            int start = 1;
            int compare = 1;
            int s1Slot = first, s2Slot = first + 1;
            if (n >= 3)
            {
                ScalarOutcome st = ScalarKernel.Apply(_descriptors[d], _stack[first].Value, _active);
                if (!st.Succeeded)
                {
                    result = st;
                    return true;
                }
                start = (int)st.Value.Int64;
                if (start <= 0 || start == int.MaxValue)
                {
                    result = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.InvalidProcedureCall, site, ScalarOperation.Mid));
                    return true;
                }
                if (start > 1073741824)
                {
                    LastFailure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.InStrStartBound", "InStr start between 1073741825 and 2147483646 (qualified.md R-EXPR-1 EXPR-INVENTORY)");
                    return false;
                }
                s1Slot = first + 1;
                s2Slot = first + 2;
            }
            if (n == 4)
            {
                NativeVariant cmpVal = _stack[first + 3].Value;
                if (cmpVal.Vt == (ushort)VarType.Null)
                {
                    // evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb (fdba6a3bc4.a1 call 37):
                    // InStr(1, 'a', 'a', Null) fails 3464; unprobed Null string1/string2 + Null compare stays NullArgument.
                    result = _stack[s1Slot].Value.Vt == (ushort)VarType.Null || _stack[s2Slot].Value.Vt == (ushort)VarType.Null
                        ? ScalarOutcome.Fail(ScalarFailure.Open(NotModelledCase.NullArgument, site, ScalarOperation.Mid))
                        : ScalarOutcome.Fail(ScalarFailure.Ace(AceError.TypeMismatch, site, ScalarOperation.Mid));
                    return true;
                }
                ScalarOutcome cm = ScalarKernel.Apply(_descriptors[d + 3], cmpVal, _active);
                if (!cm.Succeeded)
                {
                    result = cm;
                    return true;
                }
                compare = (int)cm.Value.Int64;
                if (compare < 0 || compare == 2)
                {
                    result = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.InvalidProcedureCall, site, ScalarOperation.Mid));
                    return true;
                }
                // r-expr-1b/str-instr-compare-modes call 19: InStr(1, 'ABC', 'b', 3) = 2 (text compare).
                if (compare > 3)
                {
                    result = ScalarOutcome.Fail(ScalarFailure.Open(NotModelledCase.TextCompareMode, site, ScalarOperation.Mid));
                    return true;
                }
            }
            NativeVariant v1 = _stack[s1Slot].Value;
            NativeVariant v2 = _stack[s2Slot].Value;
            if (v1.Vt == (ushort)VarType.Null || v2.Vt == (ushort)VarType.Null)
            {
                result = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.Null });
                return true;
            }
            if (v1.Vt != (ushort)VarType.Bstr)
            {
                conv1 = ScalarKernel.Apply(_descriptors[d + 1], v1, _active);
                if (!conv1.Succeeded)
                {
                    result = conv1;
                    return true;
                }
                v1 = conv1.Value;
            }
            if (v2.Vt != (ushort)VarType.Bstr)
            {
                conv2 = ScalarKernel.Apply(_descriptors[d + 2], v2, _active);
                if (!conv2.Succeeded)
                {
                    result = conv2;
                    return true;
                }
                v2 = conv2.Value;
            }
            ReadOnlySpan<char> s1 = Bstrs.Chars(v1.Pointer);
            ReadOnlySpan<char> s2 = Bstrs.Chars(v2.Pointer);
            int pos;
            if (s1.Length == 0)
            {
                pos = 0;
            }
            else if (s2.Length == 0)
            {
                pos = start;
            }
            else if (start > s1.Length)
            {
                pos = 0;
            }
            else if (compare == 0)
            {
                int idx = s1[(start - 1)..].IndexOf(s2, StringComparison.Ordinal);
                pos = idx < 0 ? 0 : start + idx;
            }
            else if (_active.TextOrder is { } textOrder)
            {
                // evidence/r-q103-ready-gate/expr-textcompare-boolcmp-and-functions-accdb (fff30e6a54.a1 calls 53-54 Row 3):
                // omitted compare (n < 4) uses database collation ('ß' matches 'ss' -> 5), whereas explicit compare 1
                // does not match 'ß' against 'ss' (-> 12); compare 3 with 'ß'/'ss' is unrecorded and stays refused.
                SharpSMode sharpS = n < 4
                    ? SharpSMode.Expand
                    : compare == 1 ? SharpSMode.Skip : SharpSMode.Refuse;
                TextSearchStatus searchStatus = TrySearchText(s1[(start - 1)..], s2, textOrder, isInStr: true, sharpS, out int relPos, out _);
                if (searchStatus == TextSearchStatus.UnrecordedSortOrder)
                {
                    LastFailure = ExpressionFailure.Open(
                        ExpressionPhase.Evaluate,
                        "NotModelled.SortOrder",
                        $"InStr text compare outside recorded non-General repertoire ({textOrder.Identity})");
                    return false;
                }
                if (searchStatus == TextSearchStatus.WidthFold)
                {
                    LastFailure = ExpressionFailure.Open(
                        ExpressionPhase.Evaluate,
                        "NotModelled.InStrWidthFold",
                        "InStr text compare with unrecorded halfwidth/fullwidth fold");
                    return false;
                }
                if (searchStatus == TextSearchStatus.VariableLengthCollation)
                {
                    LastFailure = ExpressionFailure.Open(
                        ExpressionPhase.Evaluate,
                        "NotModelled.InStrVariableLengthCollation",
                        "InStr text compare with variable-length collation equivalence is not recorded");
                    return false;
                }
                pos = searchStatus == TextSearchStatus.Found ? start + relPos : 0;
            }
            else
            {
                result = ScalarOutcome.Fail(ScalarFailure.Open(NotModelledCase.TextCompareMode, site, ScalarOperation.Mid));
                return true;
            }
            result = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (uint)pos });
            return true;
        }
        finally
        {
            conv1.Clear();
            conv2.Clear();
            for (int i = first; i < sp; i++)
            {
                Release(ref _stack[i]);
            }
            sp = first;
        }
    }

    /// <summary>
    /// InStrRev(stringcheck, stringmatch[, start[, compare]]) (r-expr-1/inv-string-functions call 65-66,
    /// r-expr-1b/null-propagation-functions calls 95, 99, r-expr-1b/info-result-vartype-numeric calls 179-180,
    /// r-expr-1b/str-instr-compare-modes calls 123-171,
    /// evidence/r-q103-ready-gate/expr-textcompare-boolcmp-and-functions-accdb fff30e6a54.a1 calls 71-84): 2..4 arguments;
    /// Null stringcheck, stringmatch, start, or compare fails 3464 ("Data type mismatch in criteria expression.");
    /// start = 0, start &lt; -1, or compare &lt; 0 fails 5 ("Invalid procedure call"); start = -1 (default) searches from the end;
    /// start &gt; Len(stringcheck) or empty stringcheck returns 0; empty stringmatch returns effective start; compare defaults
    /// to 1 (text compare), 0 is binary, 1/2/3 use host TextOrder, compare &gt; 3 is refused by name. Returns VT_I4 (Long).
    /// </summary>
    private bool InStrRev(ref int sp, Instruction ins, out ScalarOutcome result)
    {
        int n = ins.Operand, first = sp - n;
        int d = ins.Descriptor;
        int site = _descriptors[d].Site;
        result = default;
        ScalarOutcome conv1 = default, conv2 = default;
        try
        {
            NativeVariant v1 = _stack[first].Value;
            NativeVariant v2 = _stack[first + 1].Value;
            if (v1.Vt == (ushort)VarType.Null || v2.Vt == (ushort)VarType.Null)
            {
                result = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.TypeMismatch, site, ScalarOperation.CStr));
                return true;
            }
            if (v1.Vt != (ushort)VarType.Bstr)
            {
                conv1 = ScalarKernel.Apply(_descriptors[d], v1, _active);
                if (!conv1.Succeeded)
                {
                    result = conv1;
                    return true;
                }
                v1 = conv1.Value;
            }
            if (v2.Vt != (ushort)VarType.Bstr)
            {
                conv2 = ScalarKernel.Apply(_descriptors[d + 1], v2, _active);
                if (!conv2.Succeeded)
                {
                    result = conv2;
                    return true;
                }
                v2 = conv2.Value;
            }
            int start = -1;
            if (n >= 3)
            {
                NativeVariant vStart = _stack[first + 2].Value;
                if (vStart.Vt == (ushort)VarType.Null)
                {
                    result = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.TypeMismatch, site, ScalarOperation.CLng));
                    return true;
                }
                ScalarOutcome st = ScalarKernel.Apply(_descriptors[d + 2], vStart, _active);
                if (!st.Succeeded)
                {
                    result = st;
                    return true;
                }
                start = (int)st.Value.Int64;
                if (start == 0 || start < -1)
                {
                    result = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.InvalidProcedureCall, site, ScalarOperation.Mid));
                    return true;
                }
                if (start > 1073741824)
                {
                    LastFailure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.InStrStartBound", "InStrRev start above 1073741824 is not recorded");
                    return false;
                }
            }
            // evidence/r-q103-ready-gate/expr-textcompare-boolcmp-and-functions-accdb (fff30e6a54.a1 calls 71-72, 75, 79-80, 83):
            // omitted compare defaults to case-insensitive text compare (1); compare 0 is binary; 1, 2, and 3 use text compare;
            // compare < 0 fails 5; Null compare fails 3464; compare > 3 stays NotModelledCase.TextCompareMode.
            int compare = 1;
            if (n == 4)
            {
                NativeVariant vCompare = _stack[first + 3].Value;
                if (vCompare.Vt == (ushort)VarType.Null)
                {
                    result = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.TypeMismatch, site, ScalarOperation.Mid));
                    return true;
                }
                ScalarOutcome cm = ScalarKernel.Apply(_descriptors[d + 3], vCompare, _active);
                if (!cm.Succeeded)
                {
                    result = cm;
                    return true;
                }
                compare = (int)cm.Value.Int64;
                if (compare < 0)
                {
                    result = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.InvalidProcedureCall, site, ScalarOperation.Mid));
                    return true;
                }
                if (compare > 3)
                {
                    result = ScalarOutcome.Fail(ScalarFailure.Open(NotModelledCase.TextCompareMode, site, ScalarOperation.Mid));
                    return true;
                }
            }
            ReadOnlySpan<char> s1 = Bstrs.Chars(v1.Pointer);
            ReadOnlySpan<char> s2 = Bstrs.Chars(v2.Pointer);
            int pos = 0;
            if (s1.Length == 0 || start > s1.Length)
            {
                pos = 0;
            }
            else
            {
                int effStart = start == -1 ? s1.Length : start;
                if (s2.Length == 0)
                {
                    pos = effStart;
                }
                else
                {
                    ReadOnlySpan<char> slice = s1[..effStart];
                    if (compare == 0)
                    {
                        if (s2.Length <= effStart)
                        {
                            int idx = slice.LastIndexOf(s2, StringComparison.Ordinal);
                            pos = idx < 0 ? 0 : idx + 1;
                        }
                    }
                    else if (_active.TextOrder is { } textOrder)
                    {
                        bool allowWidthMismatch = n < 4 || compare is 1 or 2;
                        bool checkWidthFold = ContainsHalfwidthOrFullwidth(slice) || ContainsHalfwidthOrFullwidth(s2);
                        int sliceVarChars = CountVariableLengthCollationChars(slice);
                        bool needleHasVarChars = ContainsVariableLengthCollationChar(s2);
                        int maxWindow = Math.Max(s2.Length * 3, s2.Length + sliceVarChars);
                        bool isEnUs1033 = textOrder.UsesAsciiWordOrdinalIgnoreCaseEquality;
                        bool hasCompleteRepertoire = textOrder.HasCompleteRepertoire;
                        bool needleIsAsciiWord = isEnUs1033 && IsAsciiWord(s2);
                        bool needleStartsAsciiWord = isEnUs1033 && s2.Length > 0 && IsAsciiWordChar(s2[0]);
                        char needleFirstChar = needleStartsAsciiWord ? s2[0] : '\0';
                        int nearestVarAtOrAfterI = effStart;
                        for (int i = effStart - 1; i >= 0; i--)
                        {
                            char sliceCh = slice[i];
                            if (sliceVarChars > 0 && IsVariableLengthCollationChar(sliceCh))
                            {
                                nearestVarAtOrAfterI = i;
                            }
                            if (needleStartsAsciiWord && IsAsciiWordChar(sliceCh) && !AsciiCharEqualIgnoreCase(sliceCh, needleFirstChar))
                            {
                                continue;
                            }
                            bool hasFixedWindow = i + s2.Length <= effStart;
                            bool exactOrdinalMatch = hasFixedWindow && slice.Slice(i, s2.Length).Equals(s2, StringComparison.Ordinal);
                            // Check variable-length windows before accepting fixedWindow (mirrors TrySearchText)
                            // so trailing zero-weight format chars (e.g. U+00AD, U+FEFF) or s2.Length > effStart
                            // expansions (e.g. InStrRev("ß", "ss")) stay refused as NotModelled.InStrVariableLengthCollation.
                            if (sliceVarChars > 0 || needleHasVarChars)
                            {
                                int limit = ComputeWindowLimit(slice[..effStart], i, s2.Length, maxWindow, hasCompleteRepertoire);
                                if (needleHasVarChars || nearestVarAtOrAfterI < i + limit)
                                {
                                    int startW = exactOrdinalMatch ? s2.Length + 1 : 1;
                                    if (!needleHasVarChars)
                                    {
                                        int minVarW = nearestVarAtOrAfterI - i + 1;
                                        if (minVarW > startW)
                                        {
                                            startW = minVarW;
                                        }
                                    }
                                    for (int w = startW; w <= limit; w++)
                                    {
                                        if (w == s2.Length)
                                        {
                                            continue;
                                        }
                                        ReadOnlySpan<char> window = slice.Slice(i, w);
                                        if (!textOrder.TryCompare(window, s2, out int varCmp))
                                        {
                                            LastFailure = ExpressionFailure.Open(
                                                ExpressionPhase.Evaluate,
                                                "NotModelled.SortOrder",
                                                $"InStrRev text compare outside recorded non-General repertoire ({textOrder.Identity})");
                                            return false;
                                        }
                                        if (varCmp == 0)
                                        {
                                            LastFailure = ExpressionFailure.Open(
                                                ExpressionPhase.Evaluate,
                                                "NotModelled.InStrVariableLengthCollation",
                                                "InStrRev text compare with variable-length collation equivalence is not recorded");
                                            return false;
                                        }
                                    }
                                }
                            }
                            if (hasFixedWindow)
                            {
                                ReadOnlySpan<char> fixedWindow = slice.Slice(i, s2.Length);
                                int cmp;
                                if (exactOrdinalMatch)
                                {
                                    cmp = 0;
                                }
                                else if (!TryCompareEqualFast(textOrder, fixedWindow, s2, isEnUs1033, needleIsAsciiWord, out bool eq))
                                {
                                    LastFailure = ExpressionFailure.Open(
                                        ExpressionPhase.Evaluate,
                                        "NotModelled.SortOrder",
                                        $"InStrRev text compare outside recorded non-General repertoire ({textOrder.Identity})");
                                    return false;
                                }
                                else
                                {
                                    cmp = eq ? 0 : 1;
                                }
                                if (cmp == 0)
                                {
                                    if (checkWidthFold
                                        && (ContainsHalfwidthOrFullwidth(fixedWindow) || ContainsHalfwidthOrFullwidth(s2))
                                        && !exactOrdinalMatch)
                                    {
                                        // evidence/r-q103-ready-gate/expr-textcompare-boolcmp-and-functions-accdb (fff30e6a54.a1 calls 71-72 Rows 5-6):
                                        // fullwidth/ASCII width mismatch does not match in InStrRev omitted/1/2 text compare (returns 0);
                                        // compare == 3 with fullwidth stays refused as NotModelled.InStrWidthFold.
                                        if (allowWidthMismatch && HasWidthMismatch(fixedWindow, s2))
                                        {
                                            continue;
                                        }
                                        LastFailure = ExpressionFailure.Open(
                                            ExpressionPhase.Evaluate,
                                            "NotModelled.InStrWidthFold",
                                            "InStrRev text compare with halfwidth/fullwidth form is not recorded");
                                        return false;
                                    }
                                    if (i + s2.Length < slice.Length && IsCombiningMark(slice[i + s2.Length]))
                                    {
                                        LastFailure = ExpressionFailure.Open(
                                            ExpressionPhase.Evaluate,
                                            "NotModelled.InStrVariableLengthCollation",
                                            "InStrRev text compare with variable-length collation equivalence is not recorded");
                                        return false;
                                    }
                                    pos = i + 1;
                                    break;
                                }
                            }
                        }
                        if (pos == 0 && needleHasVarChars)
                        {
                            if (!textOrder.TryCompare(s2, ReadOnlySpan<char>.Empty, out int emptyCmp))
                            {
                                LastFailure = ExpressionFailure.Open(
                                    ExpressionPhase.Evaluate,
                                    "NotModelled.SortOrder",
                                    $"InStrRev text compare outside recorded non-General repertoire ({textOrder.Identity})");
                                return false;
                            }
                            if (emptyCmp == 0)
                            {
                                LastFailure = ExpressionFailure.Open(
                                    ExpressionPhase.Evaluate,
                                    "NotModelled.InStrVariableLengthCollation",
                                    "InStrRev text compare with variable-length collation equivalence is not recorded");
                                return false;
                            }
                        }
                    }
                    else
                    {
                        result = ScalarOutcome.Fail(ScalarFailure.Open(NotModelledCase.TextCompareMode, site, ScalarOperation.Mid));
                        return true;
                    }
                }
            }
            result = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (uint)pos });
            return true;
        }
        finally
        {
            conv1.Clear();
            conv2.Clear();
            for (int i = first; i < sp; i++)
            {
                Release(ref _stack[i]);
            }
            sp = first;
        }
    }

    /// <summary>
    /// StrComp(string1, string2[, compare]) (r-expr-1b/str-strcomp-and-text-operators, r-expr-1b/null-propagation-functions,
    /// r-expr-1/pat-15-strcomp-selector, r-sort-3b/lg-compare-ops, r-sort-3b/memo-compare-ops,
    /// r-def-expr-sql/str-stored-instr-strcomp): compare=0 is UTF-16 code-unit order (VT_I2 -1/0/1); compare=1 (or omitted)
    /// delegates to the host-supplied <see cref="ExpressionContext.TextOrder"/> (or names
    /// <see cref="NotModelledCase.TextCompareMode"/> when none is supplied); compare=2 or &lt;0 fails 5; Null string1 or
    /// string2 yields Null; compare&gt;2 is named <see cref="NotModelledCase.TextCompareMode"/>.
    /// </summary>
    private bool StrComp(ref int sp, Instruction ins, out ScalarOutcome result)
    {
        int n = ins.Operand, first = sp - n;
        int d = ins.Descriptor;
        int site = _descriptors[d].Site;
        result = default;
        ScalarOutcome conv1 = default, conv2 = default;
        try
        {
            int compare = 1;
            if (n == 3)
            {
                NativeVariant cmpArg = _stack[first + 2].Value;
                if (cmpArg.Vt == (ushort)VarType.Null)
                {
                    // r-expr-1/pat-15-strcomp-selector, r-expr-1b/str-strcomp-and-text-operators: Null compare fails 3464.
                    result = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.TypeMismatch, site, ScalarOperation.Equal));
                    return true;
                }
                ScalarOutcome cm = ScalarKernel.Apply(_descriptors[d + 2], cmpArg, _active);
                if (!cm.Succeeded)
                {
                    result = cm;
                    return true;
                }
                compare = (int)cm.Value.Int64;
                if (compare < 0 || compare == 2)
                {
                    result = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.InvalidProcedureCall, site, ScalarOperation.Equal));
                    return true;
                }
                // r-expr-1b/str-strcomp-and-text-operators call 71 & r-expr-1/pat-15-strcomp-selector call 29: compare=3 uses text compare.
                if (compare > 3)
                {
                    result = ScalarOutcome.Fail(ScalarFailure.Open(NotModelledCase.TextCompareMode, site, ScalarOperation.Equal));
                    return true;
                }
            }
            NativeVariant v1 = _stack[first].Value;
            NativeVariant v2 = _stack[first + 1].Value;
            if (v1.Vt == (ushort)VarType.Null || v2.Vt == (ushort)VarType.Null)
            {
                result = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.Null });
                return true;
            }
            if (v1.Vt != (ushort)VarType.Bstr)
            {
                conv1 = ScalarKernel.Apply(_descriptors[d], v1, _active);
                if (!conv1.Succeeded)
                {
                    result = conv1;
                    return true;
                }
                v1 = conv1.Value;
            }
            if (v2.Vt != (ushort)VarType.Bstr)
            {
                conv2 = ScalarKernel.Apply(_descriptors[d + 1], v2, _active);
                if (!conv2.Succeeded)
                {
                    result = conv2;
                    return true;
                }
                v2 = conv2.Value;
            }
            ReadOnlySpan<char> s1 = Bstrs.Chars(v1.Pointer);
            ReadOnlySpan<char> s2 = Bstrs.Chars(v2.Pointer);
            int cmp;
            if (compare == 0)
            {
                cmp = s1.SequenceCompareTo(s2);
            }
            else if (_active.TextOrder is { } textOrder)
            {
                // r-expr-1b/str-strcomp-and-text-operators (StrComp(Chr(0), '', 1) = 1),
                // r-def-expr-sql/str-self-join-equality-classes (#21: "" matches only "", never "\0"/"\uFFFE"/"\u00AD"/"\u200B"):
                // empty vs non-empty orders empty first before collation/NUL stripping.
                if (s1.IsEmpty && s2.IsEmpty)
                {
                    cmp = 0;
                }
                else if (s1.IsEmpty)
                {
                    cmp = -1;
                }
                else if (s2.IsEmpty)
                {
                    cmp = 1;
                }
                else if (s1.IndexOf('\0') >= 0 || s2.IndexOf('\0') >= 0)
                {
                    // r-def-expr-sql/str-stored-instr-strcomp (#5805, #5820, #7411, #7426) and
                    // r-def-expr-sql/str-self-join-equality-classes (#21): in non-empty StrComp text compare,
                    // U+0000 is ignored (zero collation weight), so "a\0" == "a", "\0a" == "a", "\0" == "\uFFFE".
                    ReadOnlySpan<char> c1 = StripNuls(s1, stackalloc char[256], out char[]? rented1);
                    ReadOnlySpan<char> c2 = StripNuls(s2, stackalloc char[256], out char[]? rented2);
                    _ = rented1;
                    _ = rented2;
                    if (!textOrder.TryCompare(c1, c2, out cmp))
                    {
                        LastFailure = ExpressionFailure.Open(
                            ExpressionPhase.Evaluate,
                            "NotModelled.SortOrder",
                            $"StrComp database compare outside recorded non-General repertoire ({textOrder.Identity})");
                        return false;
                    }
                }
                else if (!textOrder.TryCompare(s1, s2, out cmp))
                {
                    LastFailure = ExpressionFailure.Open(
                        ExpressionPhase.Evaluate,
                        "NotModelled.SortOrder",
                        $"StrComp database compare outside recorded non-General repertoire ({textOrder.Identity})");
                    return false;
                }
            }
            else
            {
                result = ScalarOutcome.Fail(ScalarFailure.Open(NotModelledCase.TextCompareMode, site, ScalarOperation.Equal));
                return true;
            }
            short answer = cmp < 0 ? (short)-1 : cmp > 0 ? (short)1 : (short)0;
            result = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.I2, Int64 = (ushort)answer });
            return true;
        }
        finally
        {
            conv1.Clear();
            conv2.Clear();
            for (int i = first; i < sp; i++)
            {
                Release(ref _stack[i]);
            }
            sp = first;
        }
    }

    private static ReadOnlySpan<char> StripNuls(ReadOnlySpan<char> input, Span<char> scratch, out char[]? heap)
    {
        heap = null;
        if (input.IndexOf('\0') < 0)
        {
            return input;
        }
        Span<char> dest = input.Length <= scratch.Length
            ? scratch
            : (heap = new char[input.Length]);
        int written = 0;
        for (int i = 0; i < input.Length; i++)
        {
            if (input[i] != '\0')
            {
                dest[written++] = input[i];
            }
        }
        return dest[..written];
    }

    private static bool IsHalfwidthOrFullwidth(char c) => c is >= '\uFF00' and <= '\uFFEF';

    private static bool IsFullwidthAscii(char c) => c is >= '\uFF01' and <= '\uFF5E';

    private static bool IsPrintableAscii(char c) => c is >= '\x21' and <= '\x7E';

    private static bool HasWidthMismatch(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        if (a.Length != b.Length)
        {
            return false;
        }
        for (int i = 0; i < a.Length; i++)
        {
            if ((IsFullwidthAscii(a[i]) && IsPrintableAscii(b[i]))
                || (IsPrintableAscii(a[i]) && IsFullwidthAscii(b[i])))
            {
                return true;
            }
        }
        return false;
    }

    private static bool ContainsHalfwidthOrFullwidth(ReadOnlySpan<char> s)
    {
        foreach (char c in s)
        {
            if (IsHalfwidthOrFullwidth(c))
            {
                return true;
            }
        }
        return false;
    }

    private enum TextSearchStatus : byte
    {
        NotFound = 0,
        Found = 1,
        UnrecordedSortOrder = 2,
        VariableLengthCollation = 3,
        WidthFold = 4,
    }

    private enum SharpSMode : byte
    {
        Refuse = 0,
        Expand = 1,
        Skip = 2,
    }

    private static bool IsCombiningMark(char c) =>
        c >= '\u0300'
        && System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) is
            System.Globalization.UnicodeCategory.NonSpacingMark
            or System.Globalization.UnicodeCategory.SpacingCombiningMark
            or System.Globalization.UnicodeCategory.EnclosingMark;

    private static bool IsExpandingLigatureChar(char c) =>
        c switch
        {
            '\u00DF' // ß (nonzero weight in General/GeneralLegacy; ẞ U+1E9E is Ignored and classified below)
                or '\u00E6' or '\u00C6' // æ / Æ
                or '\u0153' or '\u0152' // œ / Œ
                or '\u0133' or '\u0132' // ĳ / Ĳ
                or '\u00FE' or '\u00DE' // þ / Þ
                or '\u00E5' or '\u00C5' or '\u212B' // å / Å / Å (Danish/Norwegian aa contraction)
                or (>= '\uFB00' and <= '\uFB06') // Latin ligatures ﬀ..ﬆ
                or (>= '\u01C4' and <= '\u01CC') // Ǆ..ǌ
                or (>= '\u01F1' and <= '\u01F3') // Ǳ..ǳ
                => true,
            _ => false,
        };

    private static bool IsIgnorableOrCombiningCollationChar(char c) =>
        c switch
        {
            '\u1E9E' // ẞ (Ignored in General / General Legacy sort tables)
                or '\u00AD' // soft hyphen (ignorable)
                or (>= '\u200B' and <= '\u200F') // zero-width / directional format controls
                or '\u2060' or '\uFEFF' // word joiner / BOM (ignorable)
                or '\x7F' => true,
            > '\0' and < '\x20' when c is not ('\t' or '\n' or '\r') => true,
            _ => IsCombiningMark(c),
        };

    private static bool IsVariableLengthCollationChar(char c) =>
        IsExpandingLigatureChar(c) || IsIgnorableOrCombiningCollationChar(c);

    private static int CountVariableLengthCollationChars(ReadOnlySpan<char> s)
    {
        int count = 0;
        for (int i = 0; i < s.Length; i++)
        {
            if (IsVariableLengthCollationChar(s[i]))
            {
                count++;
            }
        }
        return count;
    }

    private static int NextVariableLengthCollationChar(ReadOnlySpan<char> s, int from)
    {
        for (int i = from; i < s.Length; i++)
        {
            if (IsVariableLengthCollationChar(s[i]))
            {
                return i;
            }
        }
        return s.Length;
    }

    /// <summary>
    /// Upper bound on candidate window length starting at <paramref name="start"/> in <paramref name="slice"/>.
    /// For non-en-US-1033 collations (which may refuse unrecorded characters during <c>TryCompare</c>), preserves the
    /// exact <paramref name="fallbackMaxWindow"/> horizon (B2). For verified en-US 1033 collations, counts up to
    /// <c>3 * needleLength</c> non-ignorable, non-combining units plus any interspersed/trailing ignorable/combining
    /// units (handling both expanding ligatures and zero-weight characters together without O(L^2) scans; B1).
    /// </summary>
    private static int ComputeWindowLimit(ReadOnlySpan<char> slice, int start, int needleLength, int fallbackMaxWindow, bool isEnUs1033)
    {
        int maxPossible = Math.Min(slice.Length - start, fallbackMaxWindow);
        if (!isEnUs1033)
        {
            return maxPossible;
        }
        int maxNonIgnorable = needleLength * 3;
        int nonIgnorable = 0;
        int w = 0;
        while (w < maxPossible)
        {
            char c = slice[start + w];
            if (!IsIgnorableOrCombiningCollationChar(c) && c != '\0')
            {
                if (nonIgnorable >= maxNonIgnorable)
                {
                    break;
                }
                nonIgnorable++;
            }
            w++;
        }
        return w;
    }

    private static bool IsAsciiWordChar(char c) =>
        (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_';

    private static bool AsciiCharEqualIgnoreCase(char a, char b) =>
        a == b || ((a | 0x20) == (b | 0x20) && (uint)((a | 0x20) - 'a') <= ('z' - 'a'));

    private static bool IsAsciiWord(ReadOnlySpan<char> s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            if (!IsAsciiWordChar(s[i]))
            {
                return false;
            }
        }
        return true;
    }

    private static bool TryCompareEqualFast(
        TextCollation textOrder,
        ReadOnlySpan<char> a,
        ReadOnlySpan<char> b,
        bool isEnUs1033,
        bool bIsAsciiWord,
        out bool equal)
    {
        if (isEnUs1033 && bIsAsciiWord && a.Length == b.Length && IsAsciiWord(a))
        {
            equal = a.Equals(b, StringComparison.OrdinalIgnoreCase);
            return true;
        }
        if (!textOrder.TryCompare(a, b, out int cmp))
        {
            equal = false;
            return false;
        }
        equal = cmp == 0;
        return true;
    }

    /// <summary>Pack a 1..4 UTF-16 character window into a single <see cref="ulong"/> key for zero-allocation miss memoization (Wave 22D).</summary>
    private static ulong PackShortWindow(ReadOnlySpan<char> window)
    {
        ulong packed = window[0];
        if (window.Length > 1) packed |= (ulong)window[1] << 16;
        if (window.Length > 2) packed |= (ulong)window[2] << 32;
        if (window.Length > 3) packed |= (ulong)window[3] << 48;
        return packed;
    }

    private static bool ContainsVariableLengthCollationChar(ReadOnlySpan<char> s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            if (IsVariableLengthCollationChar(s[i]))
            {
                return true;
            }
        }
        return false;
    }

    private static TextSearchStatus TrySearchText(
        ReadOnlySpan<char> slice,
        ReadOnlySpan<char> needle,
        TextCollation textOrder,
        bool isInStr,
        SharpSMode sharpS,
        out int matchIndex,
        out int matchLength) =>
        TrySearchText(
            slice,
            needle,
            textOrder,
            isInStr,
            sharpS,
            CountVariableLengthCollationChars(slice),
            ContainsVariableLengthCollationChar(needle),
            ContainsHalfwidthOrFullwidth(slice) || ContainsHalfwidthOrFullwidth(needle),
            out matchIndex,
            out matchLength);

    private static TextSearchStatus TrySearchText(
        ReadOnlySpan<char> slice,
        ReadOnlySpan<char> needle,
        TextCollation textOrder,
        bool isInStr,
        SharpSMode sharpS,
        int sliceVarChars,
        bool needleHasVarChars,
        bool checkWidthFold,
        out int matchIndex,
        out int matchLength,
        int initialNextVarOffset = -1)
    {
        matchIndex = -1;
        matchLength = 0;
        bool isEnUs1033 = textOrder.UsesAsciiWordOrdinalIgnoreCaseEquality;
        bool hasCompleteRepertoire = textOrder.HasCompleteRepertoire;
        bool needleIsAsciiWord = isEnUs1033 && IsAsciiWord(needle);
        bool needleStartsAsciiWord = isEnUs1033 && needle.Length > 0 && IsAsciiWordChar(needle[0]);
        char needleFirstChar = needleStartsAsciiWord ? needle[0] : '\0';
        if (sliceVarChars == 0 && !needleHasVarChars)
        {
            for (int i = 0; i + needle.Length <= slice.Length; i++)
            {
                if (needleStartsAsciiWord && IsAsciiWordChar(slice[i]) && !AsciiCharEqualIgnoreCase(slice[i], needleFirstChar))
                {
                    continue;
                }
                ReadOnlySpan<char> fixedWindow = slice.Slice(i, needle.Length);
                if (!TryCompareEqualFast(textOrder, fixedWindow, needle, isEnUs1033, needleIsAsciiWord, out bool eq))
                {
                    return TextSearchStatus.UnrecordedSortOrder;
                }
                if (eq)
                {
                    if (checkWidthFold
                        && (ContainsHalfwidthOrFullwidth(fixedWindow) || ContainsHalfwidthOrFullwidth(needle))
                        && !fixedWindow.Equals(needle, StringComparison.Ordinal))
                    {
                        // r-def-expr-sql/str-stored-case-trim-reverse call 50[19] (line 3407):
                        // Replace('\uFF21', 'a', 'X') leaves '\uFF21' unchanged (width mismatch is not a match).
                        if (HasWidthMismatch(fixedWindow, needle))
                        {
                            continue;
                        }
                        return TextSearchStatus.WidthFold;
                    }
                    matchIndex = i;
                    matchLength = needle.Length;
                    return TextSearchStatus.Found;
                }
            }
            return TextSearchStatus.NotFound;
        }

        int maxWindow = Math.Max(needle.Length * 3, needle.Length + sliceVarChars);
        int nextVarIdx = sliceVarChars == 0
            ? slice.Length
            : initialNextVarOffset >= 0
                ? Math.Min(initialNextVarOffset, slice.Length)
                : NextVariableLengthCollationChar(slice, 0);

        // Wave 22D: pre-encode needle once per search and memoize up to 4 recently seen short (1..4 char)
        // non-matching windows so runs of expanding ligatures (e.g. repeated 'ß') skip redundant key encodings.
        DatabaseCollation? dbCollation = textOrder as DatabaseCollation;
        Span<byte> needleKeyBuf = stackalloc byte[2048];
        int needleKeyLen = 0;
        bool hasNeedleKey = dbCollation is { Sort: not null }
            && needle.Length > 0
            && needle.Length <= 256
            && dbCollation.TryEncodeWholeKey(needle, needleKeyBuf, out needleKeyLen);
        ReadOnlySpan<byte> needleKey = hasNeedleKey ? needleKeyBuf[..needleKeyLen] : default;
        Span<ulong> missKeys = stackalloc ulong[4];
        Span<byte> missLens = stackalloc byte[4];
        int missCount = 0;
        int missNext = 0;

        for (int i = 0; i < slice.Length; i++)
        {
            if (needleStartsAsciiWord && IsAsciiWordChar(slice[i]) && !AsciiCharEqualIgnoreCase(slice[i], needleFirstChar))
            {
                continue;
            }
            if (nextVarIdx < i)
            {
                nextVarIdx = NextVariableLengthCollationChar(slice, i);
            }
            int limit = ComputeWindowLimit(slice, i, needle.Length, maxWindow, hasCompleteRepertoire);
            bool hasFixedWindow = i + needle.Length <= slice.Length;
            bool exactOrdinalMatch = hasFixedWindow && slice.Slice(i, needle.Length).Equals(needle, StringComparison.Ordinal);

            // Check longer windows first (or all w != needle.Length when not an exact ordinal match at i)
            // so exact identity matches such as InStr("a\u00AD", "a\u00AD") are not spuriously rejected by a shorter prefix window.
            if (needleHasVarChars || nextVarIdx < i + limit)
            {
                int startW = exactOrdinalMatch ? needle.Length + 1 : 1;
                if (!needleHasVarChars)
                {
                    int minVarW = nextVarIdx - i + 1;
                    if (minVarW > startW)
                    {
                        startW = minVarW;
                    }
                }
                for (int w = startW; w <= limit; w++)
                {
                    if (w == needle.Length)
                    {
                        continue;
                    }
                    ReadOnlySpan<char> window = slice.Slice(i, w);
                    bool cacheable = w is >= 1 and <= 4;
                    ulong packed = 0;
                    if (cacheable)
                    {
                        packed = PackShortWindow(window);
                        bool cachedMiss = false;
                        for (int m = 0; m < missCount; m++)
                        {
                            if (missLens[m] == (byte)w && missKeys[m] == packed)
                            {
                                cachedMiss = true;
                                break;
                            }
                        }
                        if (cachedMiss)
                        {
                            continue;
                        }
                    }
                    int varCmp;
                    bool cmpOk = hasNeedleKey
                        ? dbCollation!.TryCompareWithEncodedRight(window, needleKey, out varCmp)
                        : textOrder.TryCompare(window, needle, out varCmp);
                    if (!cmpOk)
                    {
                        return TextSearchStatus.UnrecordedSortOrder;
                    }
                    if (varCmp != 0)
                    {
                        if (cacheable)
                        {
                            missKeys[missNext] = packed;
                            missLens[missNext] = (byte)w;
                            missNext = (missNext + 1) & 3;
                            if (missCount < 4)
                            {
                                missCount++;
                            }
                        }
                        continue;
                    }
                    // varCmp == 0:
                    // r-expr-1b/str-instr-compare-modes call 248: ACE returns 0 for InStr(1, 'aæb', 'ae', 1).
                    if (isInStr && w == 1 && (slice[i] is 'æ' or 'Æ') && needle.Equals("ae", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    // evidence/r-q103-ready-gate/expr-textcompare-boolcmp-and-functions-accdb (fff30e6a54.a1 calls 53-54 Row 3,
                    // 107-108 Row 3): omitted compare on InStr/Replace matches 'ß' (1 char) against 'ss', explicit
                    // compare 1 (InStr) and 1/2 (Replace) skip 'ß' against 'ss', and unrecorded compare 3 refuses.
                    if (w == 1 && slice[i] == '\u00DF' && needle.Equals("ss", StringComparison.OrdinalIgnoreCase))
                    {
                        if (sharpS == SharpSMode.Expand)
                        {
                            matchIndex = i;
                            matchLength = 1;
                            return TextSearchStatus.Found;
                        }
                        if (sharpS == SharpSMode.Skip)
                        {
                            continue;
                        }
                    }
                    // r-def-expr-sql/str-stored-instr-strcomp (#15[6], ID 9: InStr("\uFEFFbom", "b") = 1):
                    // leading U+FEFF (BOM) at index 0 is zero-weight in InStr text compare and matches starting at 0.
                    if (isInStr && i == 0 && w == needle.Length + 1 && slice[0] == '\uFEFF'
                        && !(w < slice.Length && IsCombiningMark(slice[w]))
                        && !checkWidthFold
                        && (hasNeedleKey
                            ? dbCollation!.TryCompareWithEncodedRight(slice.Slice(1, needle.Length), needleKey, out int afterBomCmp)
                            : textOrder.TryCompare(slice.Slice(1, needle.Length), needle, out afterBomCmp))
                        && afterBomCmp == 0)
                    {
                        matchIndex = 0;
                        matchLength = needle.Length + 1;
                        return TextSearchStatus.Found;
                    }
                    return TextSearchStatus.VariableLengthCollation;
                }
            }

            if (hasFixedWindow)
            {
                ReadOnlySpan<char> fixedWindow = slice.Slice(i, needle.Length);
                int cmp;
                if (exactOrdinalMatch)
                {
                    cmp = 0;
                }
                else
                {
                    bool fixedCacheable = fixedWindow.Length is >= 1 and <= 4;
                    ulong fixedPacked = 0;
                    bool cachedMiss = false;
                    if (fixedCacheable)
                    {
                        fixedPacked = PackShortWindow(fixedWindow);
                        for (int m = 0; m < missCount; m++)
                        {
                            if (missLens[m] == (byte)fixedWindow.Length && missKeys[m] == fixedPacked)
                            {
                                cachedMiss = true;
                                break;
                            }
                        }
                    }
                    if (cachedMiss)
                    {
                        cmp = 1;
                    }
                    else if (isEnUs1033 && needleIsAsciiWord && IsAsciiWord(fixedWindow))
                    {
                        cmp = fixedWindow.Equals(needle, StringComparison.OrdinalIgnoreCase) ? 0 : 1;
                    }
                    else
                    {
                        bool ok = hasNeedleKey
                            ? dbCollation!.TryCompareWithEncodedRight(fixedWindow, needleKey, out cmp)
                            : textOrder.TryCompare(fixedWindow, needle, out cmp);
                        if (!ok)
                        {
                            return TextSearchStatus.UnrecordedSortOrder;
                        }
                        if (cmp != 0 && fixedCacheable)
                        {
                            missKeys[missNext] = fixedPacked;
                            missLens[missNext] = (byte)fixedWindow.Length;
                            missNext = (missNext + 1) & 3;
                            if (missCount < 4)
                            {
                                missCount++;
                            }
                        }
                    }
                }
                if (cmp == 0)
                {
                    if (checkWidthFold
                        && (ContainsHalfwidthOrFullwidth(fixedWindow) || ContainsHalfwidthOrFullwidth(needle))
                        && !exactOrdinalMatch)
                    {
                        if (HasWidthMismatch(fixedWindow, needle))
                        {
                            continue;
                        }
                        return TextSearchStatus.WidthFold;
                    }
                    if (i + needle.Length < slice.Length && IsCombiningMark(slice[i + needle.Length]))
                    {
                        return TextSearchStatus.VariableLengthCollation;
                    }
                    matchIndex = i;
                    matchLength = needle.Length;
                    return TextSearchStatus.Found;
                }
            }
        }
        if (needleHasVarChars)
        {
            if (!textOrder.TryCompare(needle, ReadOnlySpan<char>.Empty, out int emptyCmp))
            {
                return TextSearchStatus.UnrecordedSortOrder;
            }
            if (emptyCmp == 0)
            {
                // Purely ignorable needle (e.g. U+00AD, U+FEFF) has zero collation weight against non-matching haystack.
                return TextSearchStatus.VariableLengthCollation;
            }
        }
        return TextSearchStatus.NotFound;
    }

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

    /// <summary>
    /// The current row's value of field <paramref name="index"/>, as the DAO read path projects it (R-ORACLE-1
    /// FMT1-FAMILIES): Null, Yes/No as VT_BOOL, Byte UI1, Integer I2, Long I4, Currency CY, Single R4, Double R8, Date
    /// DATE, Decimal DECIMAL, Text and Memo as text, and bare-projected Binary and OLE as 0-based VT_ARRAY|VT_UI1
    /// (including 0-element arrays for non-Null 0-byte stored values, distinct from VT_NULL;
    /// evidence/r-q74-lab-ready-gate/empty-binary-ado-write-and-orderby-accdb calls 125 &amp; 129, r-wire/read-dao,
    /// r-wire/ado-getrows-tags, r-def-cursor-dao/bulk-getrows-memo-binary).
    /// GUID fields and Binary/OLE inside expressions are refused when bound. A source with no cursor is a Null-extended
    /// row: every field reads Null.
    /// </summary>
    private bool Load(IRecordCursor? cursor, int index, ref Slot slot)
    {
        ColumnDescriptor column = _fields[index].Column;
        slot.Owned = false;
        slot.BooleanTag = false;
        slot.ExtendedDateTimeTag = column.TypeCode == NativeTypes.ExtendedDateTime;
        slot.GuidTag = false;
        slot.ByteLiteralTag = false;
        slot.StoredFieldTag = true;
        if (cursor is null)
        {
            slot.Value = new NativeVariant { Vt = (ushort)VarType.Null };
            return true;
        }
        FieldResult read;
        if (column.TypeCode is NativeTypes.Text or NativeTypes.Memo)
        {
            TextFieldRead text = cursor.ReadText(column);
            if (text.HasText)
            {
                slot.Value = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = Scratch(index, text.Shape.Units) };
                text.DecodeInto(new Span<char>((void*)slot.Value.Pointer, text.Shape.Units));
                return true;
            }
            read = text.Result;
        }
        else
        {
            read = cursor.Read(column);
        }
        if (!read.Succeeded)
        {
            // Reading a field of a deleted row fails 3167 ("Record is deleted."; r-txn-1b/rs-types-after-rollback calls
            // 41[0..2], r-def-cursor-dao/delete-by-other-cursor-current-row calls 56, 63). Other cursor failures stay named.
            LastFailure = read.Failure == CursorFailure.DeletedRecord
                ? ExpressionFailure.Ace(ExpressionPhase.Evaluate, 3167, ExpressionMessages.RecordDeleted)
                : ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.FieldRead", $"field {column.Name} cannot be read: {read.Failure} {read.Detail}");
            return false;
        }
        NativeValue v = read.Value;
        if (v.Kind is NativeKind.Binary or NativeKind.LongBinary or NativeKind.ExtendedDateTime)
        {
            // evidence/r-q74-lab-ready-gate/empty-binary-ado-write-and-orderby-accdb (39636e482a.a1 calls 125 & 129:
            // ADO reads 0-element VT_ARRAY|VT_UI1; call 221 DAO reads non-Null null-SAFEARRAY VT_ARRAY|VT_UI1):
            // Non-Null 0-byte Binary and LongBinary values materialize as 0-element VT_ARRAY|VT_UI1 (distinct from VT_NULL).
            if (v.Bytes is { Length: > 0 } || (v.Kind is NativeKind.Binary or NativeKind.LongBinary && v.Bytes is not null))
            {
                byte[] bytes = v.Bytes!;
                nint array = SafeArrays.Create(VarType.UI1, (0, bytes.Length));
                if (bytes.Length > 0)
                {
                    bytes.CopyTo(new Span<byte>(SafeArrays.ElementPointer(array, 0), bytes.Length));
                }
                slot.Value = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = array };
                slot.Owned = true;
            }
            else
            {
                slot.Value = new NativeVariant { Vt = (ushort)VarType.Null };
            }
            return true;
        }
        if (v.Kind == NativeKind.Text)
        {
            string textValue = v.Text ?? "";
            nint ptr = Scratch(index, textValue.Length);
            textValue.AsSpan().CopyTo(new Span<char>((void*)ptr, textValue.Length));
            slot.Value = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = ptr };
            return true;
        }
        if (v.Kind == NativeKind.Guid && v.Bytes is { Length: 16 } guidBytes)
        {
            // evidence/r-q54-excl-ddl-ix-cmd/field-meta-and-lockwait-accdb, field-meta-and-lockwait-mdb calls 136, 144, 152:
            // GUID projects as VT_BSTR "{guid {XXXXXXXX-XXXX-XXXX-XXXX-XXXXXXXXXXXX}}" (uppercase braced).
            string formatted = "{guid " + new Guid(guidBytes).ToString("B").ToUpperInvariant() + "}";
            nint ptr = Scratch(index, formatted.Length);
            formatted.AsSpan().CopyTo(new Span<char>((void*)ptr, formatted.Length));
            slot.Value = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = ptr };
            slot.GuidTag = true;
            return true;
        }
        if (v.Kind == NativeKind.CalculatedError)
        {
            LastFailure = v.Integer switch
            {
                AceError.Overflow => ExpressionFailure.Ace(ExpressionPhase.Evaluate, AceError.Overflow, "Overflow"),
                AceError.DivisionByZero => ExpressionFailure.Ace(ExpressionPhase.Evaluate, AceError.DivisionByZero, "Division by zero"),
                13 => ExpressionFailure.Ace(ExpressionPhase.Evaluate, 13, "Type mismatch"),
                _ => ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.CalculatedError", $"field {column.Name} stores unrecorded calculated error {v.Integer}"),
            };
            return false;
        }
        slot.Value = v.Kind switch
        {
            NativeKind.Null => new NativeVariant { Vt = (ushort)VarType.Null },
            NativeKind.Boolean => new NativeVariant { Vt = (ushort)VarType.Bool, Int64 = v.Boolean ? 0xFFFF : 0 },
            NativeKind.Byte => new NativeVariant { Vt = (ushort)VarType.UI1, Int64 = (byte)v.Integer },
            NativeKind.Integer => new NativeVariant { Vt = (ushort)VarType.I2, Int64 = (ushort)(short)v.Integer },
            NativeKind.Long => new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (uint)(int)v.Integer },
            NativeKind.BigInt => new NativeVariant { Vt = (ushort)VarType.I8, Int64 = v.Integer },
            NativeKind.Currency => new NativeVariant { Vt = (ushort)VarType.Currency, Int64 = v.Integer },
            NativeKind.Single => new NativeVariant { Vt = (ushort)VarType.R4, Int64 = (uint)v.Bits },
            NativeKind.Double => new NativeVariant { Vt = (ushort)VarType.R8, Int64 = (long)v.Bits },
            NativeKind.DateTime => new NativeVariant { Vt = (ushort)VarType.Date, Int64 = (long)v.Bits },
            NativeKind.Decimal => Decimal(v.Decimal, column),
            _ => default,
        };
        if (slot.Value.Vt == (ushort)VarType.Empty)
        {
            LastFailure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.FieldType", $"field {column.Name} gives a {v.Kind} value");
            return false;
        }
        // evidence/r-q99-ready-gate/expr-clock-default-and-find-accdb (c68b9d07f5.a1 calls 418, 558):
        // VarType(stored YesNo) is 2 (Integer), unlike CBool/IsNull/slot VT_BOOL (BooleanTag=true -> 11).
        slot.BooleanTag = false;
        return true;
    }

    /// <summary>
    /// A Decimal field as VT_DECIMAL (r-ORACLE-1 OR-WIRE; W-04/private-codecs; r-ado-1b/param-decimal-scale #29/#70;
    /// r-dec-read/accdb-daofield-sql-literal #73/#74/#85/#116): precision-38 base columns (DAO CreateField Decimal,
    /// Precision=38, Scale=0) project their stored Lo32 word into Mid32 with Scale=0 in expressions whenever the
    /// stored value fits Automation DECIMAL's 96 bits and scale 28 (SelectCursor.Read keeps bare DAO reads at
    /// NotModelled.FieldType -> 3000; values outside 96-bit/scale-28 give Empty, which the load names).
    /// </summary>
    private static NativeVariant Decimal(NativeDecimal value, ColumnDescriptor column)
    {
        if (!value.FitsAutomation)
        {
            return default;
        }
        if (column is { CalculatedResultType: null, NumericPrecision: 38, NumericScale: 0 })
        {
            // r-dec-read/accdb-daofield-sql-literal #74/#77/#85/#116, r-ado-1b/param-decimal-scale #70:
            // DAO CreateField DECIMAL(38,0) stores 4x32-bit words where w1=High32 and w3=(uint)Low64;
            // ACE expressions evaluate Lo32=0, Mid32=(uint)Low64, High32=value.High32, Scale=0 (sign preserved).
            return OwnedVariant.DecimalCell(new DecimalValue(
                0,
                value.Negative,
                value.High32,
                (value.Low64 & 0xFFFF_FFFFUL) << 32));
        }
        return OwnedVariant.DecimalCell(new DecimalValue(value.Scale, value.Negative, value.High32, value.Low64));
    }

    /// <summary>
    /// The scratch of a field load, laid out as a BSTR (a 4-byte length prefix, the units, a NUL) and sized for
    /// <paramref name="units"/>: allocated once and grown only for a longer value. The program owns it; it never
    /// leaves the evaluation (a kernel result that keeps a text copies it into a BSTR of its own).
    /// </summary>
    private nint Scratch(int index, int units)
    {
        if (_scratchUnits[index] < units || _scratch[index] == 0)
        {
            if (_scratch[index] != 0)
            {
                NativeMemory.Free((void*)(_scratch[index] - 4));
            }
            int capacity = Math.Max(units, 64);
            byte* block = (byte*)NativeMemory.Alloc((nuint)(4 + (2 * capacity) + 2));
            _scratch[index] = (nint)(block + 4);
            _scratchUnits[index] = capacity;
        }
        byte* b = (byte*)_scratch[index];
        *(uint*)(b - 4) = (uint)(2 * units);
        *(char*)(b + (2 * units)) = '\0';
        return _scratch[index];
    }

    private static void Release(ref Slot slot)
    {
        if (slot.OwnedResource is { } ownedResource)
        {
            ownedResource.Dispose();
            slot.OwnedResource = null;
            slot.Owned = false;
        }
        else if (slot.Owned)
        {
            if (slot.Value.Vt == (ushort)(VarType.Array | VarType.UI1) && slot.Value.Pointer != 0)
            {
                using OwnedVariant owned = OwnedVariant.TakeArray(slot.Value.Pointer, VarType.UI1);
            }
            else
            {
                ScalarOutcome.Of(slot.Value).Clear();
            }
            slot.Owned = false;
        }
        slot.Value = default;
        slot.BooleanTag = false;
        slot.ExtendedDateTimeTag = false;
        slot.GuidTag = false;
        slot.ByteLiteralTag = false;
    }

    private LikePattern GetOrCompileDynamicLikePattern(ReadOnlySpan<char> pattern, bool ansi92)
    {
        ref Dictionary<string, LikePattern>? cache = ref ansi92 ? ref _dynamicLikeAnsi92Cache : ref _dynamicLikeCache;
        if (cache is not null && cache.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(pattern, out LikePattern? hit))
        {
            return hit;
        }
        LikePattern compiled = LikePattern.Compile(pattern, ansi92);
        cache ??= new Dictionary<string, LikePattern>(StringComparer.Ordinal);
        if (cache.Count < MaxDynamicLikeCacheEntries)
        {
            cache[pattern.ToString()] = compiled;
        }
        return compiled;
    }

    private static void StoreTempSlot(ref Slot src, ref Slot dst)
    {
        Release(ref dst);
        dst = src;
        if (src.Owned || src.OwnedResource is not null)
        {
            src.Owned = false;
            src.OwnedResource = null;
        }
        else if (src.Value.Vt == (ushort)VarType.Bstr && src.Value.Pointer != 0)
        {
            ReadOnlySpan<char> chars = Bstrs.Chars(src.Value.Pointer);
            nint copy = Bstrs.FromUnits(chars.Length, src.Value.Pointer, static (dest, ptr) => Bstrs.Chars(ptr).CopyTo(dest));
            dst.Value = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = copy };
            dst.Owned = true;
        }
        else if (src.Value.Vt == (ushort)(VarType.Array | VarType.UI1) && src.Value.Pointer != 0)
        {
            (int Lower, int Count)[] shape = SafeArrays.Shape(src.Value.Pointer);
            if (shape.Length == 1)
            {
                (int lower, int count) = shape[0];
                nint copy = SafeArrays.Create(VarType.UI1, (lower, count));
                NativeVariant copyVar = new() { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = copy };
                try
                {
                    if (count > 0)
                    {
                        new ReadOnlySpan<byte>(SafeArrays.ElementPointer(src.Value.Pointer, lower), count)
                            .CopyTo(new Span<byte>(SafeArrays.ElementPointer(copy, lower), count));
                    }
                }
                catch
                {
                    ScalarOutcome.Of(copyVar).Clear();
                    throw;
                }
                dst.Value = copyVar;
                dst.Owned = true;
            }
        }
    }

    private void ReleaseTemps()
    {
        for (int i = 0; i < _temps.Length; i++)
        {
            Release(ref _temps[i]);
        }
    }

    private void Unwind(int sp)
    {
        for (int i = 0; i < sp; i++)
        {
            Release(ref _stack[i]);
        }
        if (_temps.Length > 0)
        {
            ReleaseTemps();
        }
    }

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    private void Dispose(bool disposing)
    {
        Exception? firstManagedDisposeException = null;
        try
        {
            if (disposing)
            {
                if (_holdsResult)
                {
                    _holdsResult = false;
                    try
                    {
                        Release(ref _stack[0]);
                    }
                    catch (Exception ex)
                    {
                        firstManagedDisposeException ??= ex;
                    }
                }
                if (_temps is not null)
                {
                    for (int i = 0; i < _temps.Length; i++)
                    {
                        try
                        {
                            Release(ref _temps[i]);
                        }
                        catch (Exception ex)
                        {
                            firstManagedDisposeException ??= ex;
                        }
                    }
                }
                for (int i = 0; i < _hostFunctions.Length; i++)
                {
                    try
                    {
                        _hostFunctions[i].Dispose();
                    }
                    catch (Exception ex)
                    {
                        firstManagedDisposeException ??= ex;
                    }
                }
                if (_defaultOperationScope is not null)
                {
                    try
                    {
                        _defaultOperationScope.Dispose();
                    }
                    catch (Exception ex)
                    {
                        firstManagedDisposeException ??= ex;
                    }
                }
            }
            else
            {
                // GC finalizer thread: never touch managed Slot.OwnedResource or _hostFunctions COM/STA leases;
                // only release directly owned unmanaged BSTR / VT_ARRAY|VT_UI1 payloads held in _stack[0] and _temps.
                if (_holdsResult)
                {
                    ref Slot top = ref _stack[0];
                    if (top.OwnedResource is null
                        && top.Owned
                        && top.Value.Vt is (ushort)VarType.Bstr or (ushort)(VarType.Array | VarType.UI1))
                    {
                        ScalarOutcome.Of(top.Value).Clear();
                        top.Owned = false;
                        top.Value = default;
                    }
                    _holdsResult = false;
                }
                if (_temps is not null)
                {
                    for (int i = 0; i < _temps.Length; i++)
                    {
                        ref Slot temp = ref _temps[i];
                        if (temp.OwnedResource is null
                            && temp.Owned
                            && temp.Value.Vt is (ushort)VarType.Bstr or (ushort)(VarType.Array | VarType.UI1))
                        {
                            ScalarOutcome.Of(temp.Value).Clear();
                            temp.Owned = false;
                            temp.Value = default;
                        }
                    }
                }
            }
        }
        finally
        {
            nint[]? ownedTexts = Interlocked.Exchange(ref _ownedTexts, []);
            if (ownedTexts is not null)
            {
                foreach (nint b in ownedTexts)
                {
                    Bstrs.Free(b);
                }
            }
            if (_scratch is not null)
            {
                for (int i = 0; i < _scratch.Length; i++)
                {
                    nint ptr = Interlocked.Exchange(ref _scratch[i], 0);
                    if (ptr != 0)
                    {
                        NativeMemory.Free((void*)(ptr - 4));
                    }
                }
            }
        }
        if (firstManagedDisposeException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(firstManagedDisposeException);
        }
    }

    private sealed class BindError(ExpressionFailure failure) : Exception(failure.Message)
    {
        public ExpressionFailure Failure { get; } = failure;
    }

    /// <summary>A bound node's result: its static type, its operand contract and the stack depth it needs.</summary>
    private readonly record struct Bound(StaticType Type, OperandContract Contract, int Depth);

    private sealed class Builder(ExpressionSchema schema, ExpressionUse use, TextCollation? databaseOrder, bool ansi92Like = false, bool calculatedColumn = false, ExpressionHostContext? hostContext = null)
    {
        public List<Instruction> Program { get; } = [];

        public List<NativeVariant> Constants { get; } = [];

        public List<byte[]> ByteConstants { get; } = [];

        public List<LikePattern?> Patterns { get; } = [];

        public List<string> CollationLikePrefixes { get; } = [];

        public List<ScalarDescriptor> Descriptors { get; } = [];

        public List<ColumnBinding> Fields { get; } = [];

        public List<BoundFunction> HostFunctions { get; } = [];

        public List<PortabilityDependency> PortabilityDependencies { get; } = [];

        public SandboxAdmissionCause AdmissionCause { get; private set; } = SandboxAdmissionCause.None;

        public List<nint> OwnedTexts { get; } = [];

        public void DisposePending()
        {
            foreach (BoundFunction bf in HostFunctions)
            {
                bf.Dispose();
            }
            HostFunctions.Clear();
            foreach (nint bstr in OwnedTexts)
            {
                Bstrs.Free(bstr);
            }
            OwnedTexts.Clear();
        }

        public bool UsesSlots { get; private set; }

        public bool UsesSubqueries { get; private set; }

        public bool UsesDomainFunctions { get; private set; }

        public int MaxDepth { get; private set; }

        public int TempCount { get; private set; }

        private HashSet<SyntaxNode>? _sharedNodes;
        private Dictionary<SyntaxNode, bool>? _pureDagMemo;
        private Dictionary<(SyntaxNode Node, bool AllowBinary, bool AllowGuid, bool AllowComplex), (int TempIndex, Bound Bound)>? _memoizedTemps;

        private sealed class DagMemoKeyComparer : IEqualityComparer<(SyntaxNode Node, bool AllowBinary, bool AllowGuid, bool AllowComplex)>
        {
            public static readonly DagMemoKeyComparer Instance = new();

            public bool Equals(
                (SyntaxNode Node, bool AllowBinary, bool AllowGuid, bool AllowComplex) x,
                (SyntaxNode Node, bool AllowBinary, bool AllowGuid, bool AllowComplex) y) =>
                ReferenceEquals(x.Node, y.Node)
                && x.AllowBinary == y.AllowBinary
                && x.AllowGuid == y.AllowGuid
                && x.AllowComplex == y.AllowComplex;

            public int GetHashCode((SyntaxNode Node, bool AllowBinary, bool AllowGuid, bool AllowComplex) obj) =>
                HashCode.Combine(
                    System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj.Node),
                    obj.AllowBinary,
                    obj.AllowGuid,
                    obj.AllowComplex);
        }

        /// <summary>
        /// O(V + E) single-pass DAG scan detecting shared AST subexpressions produced by sibling alias expansion
        /// (<c>SqlBinder.ExpandPriorAliases</c>; EXPR-01 / SQL-15, W-01/perf Wave 10). Does not re-traverse already
        /// visited nodes so even exponentially nested alias DAGs analyze in linear time.
        /// </summary>
        public void PrepareDagMemoization(SyntaxNode root)
        {
            if (root.Left is null && root.Right is null && root.Items.Count == 0)
            {
                return;
            }
            var visited = new HashSet<SyntaxNode>(ReferenceEqualityComparer.Instance);
            HashSet<SyntaxNode>? shared = null;
            var stack = new Stack<SyntaxNode>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                SyntaxNode cur = stack.Pop();
                if (!visited.Add(cur))
                {
                    if (cur.Kind != SyntaxKind.Literal)
                    {
                        (shared ??= new HashSet<SyntaxNode>(ReferenceEqualityComparer.Instance)).Add(cur);
                    }
                    continue;
                }
                if (cur.Right is not null)
                {
                    stack.Push(cur.Right);
                }
                if (cur.Left is not null)
                {
                    stack.Push(cur.Left);
                }
                for (int i = cur.Items.Count - 1; i >= 0; i--)
                {
                    stack.Push(cur.Items[i]);
                }
            }
            if (shared is not null)
            {
                _sharedNodes = shared;
                _pureDagMemo = new Dictionary<SyntaxNode, bool>(ReferenceEqualityComparer.Instance);
                _memoizedTemps = new Dictionary<(SyntaxNode, bool, bool, bool), (int, Bound)>(DagMemoKeyComparer.Instance);
            }
        }

        private bool IsPureForDagMemo(SyntaxNode node)
        {
            if (_pureDagMemo!.TryGetValue(node, out bool cached))
            {
                return cached;
            }
            // Iterative postorder traversal to prevent stack overflow on deeply chained shared binary ASTs (M3).
            var work = new Stack<(SyntaxNode Cur, bool Expanded)>();
            work.Push((node, false));
            while (work.Count > 0)
            {
                (SyntaxNode cur, bool expanded) = work.Pop();
                if (_pureDagMemo.ContainsKey(cur))
                {
                    continue;
                }
                if (!expanded)
                {
                    bool kindPure = cur.Kind switch
                    {
                        SyntaxKind.Literal => true,
                        SyntaxKind.Name => hostContext is null
                            && !(Query && !cur.Bracketed && cur.RawText is null && cur.Text is not null
                                && (cur.Text.Equals("Now", StringComparison.OrdinalIgnoreCase)
                                    || cur.Text.Equals("Rnd", StringComparison.OrdinalIgnoreCase))),
                        SyntaxKind.Unary or SyntaxKind.Binary or SyntaxKind.IsNull or SyntaxKind.Between or SyntaxKind.In or SyntaxKind.Like => true,
                        _ => false,
                    };
                    if (!kindPure)
                    {
                        _pureDagMemo[cur] = false;
                        continue;
                    }
                    work.Push((cur, true));
                    if (cur.Right is not null && !_pureDagMemo.ContainsKey(cur.Right))
                    {
                        work.Push((cur.Right, false));
                    }
                    if (cur.Left is not null && !_pureDagMemo.ContainsKey(cur.Left))
                    {
                        work.Push((cur.Left, false));
                    }
                    for (int i = cur.Items.Count - 1; i >= 0; i--)
                    {
                        SyntaxNode child = cur.Items[i];
                        if (!_pureDagMemo.ContainsKey(child))
                        {
                            work.Push((child, false));
                        }
                    }
                }
                else
                {
                    bool pure = true;
                    if (cur.Left is not null && !_pureDagMemo[cur.Left])
                    {
                        pure = false;
                    }
                    if (pure && cur.Right is not null && !_pureDagMemo[cur.Right])
                    {
                        pure = false;
                    }
                    if (pure && cur.Items.Count > 0)
                    {
                        for (int i = 0; i < cur.Items.Count; i++)
                        {
                            if (!_pureDagMemo[cur.Items[i]])
                            {
                                pure = false;
                                break;
                            }
                        }
                    }
                    _pureDagMemo[cur] = pure;
                }
            }
            return _pureDagMemo[node];
        }

        private bool Query => use == ExpressionUse.Query;

        private bool Find => use == ExpressionUse.Find;

        private static BindError Fail(int number, string message) => new(ExpressionFailure.Ace(ExpressionPhase.Bind, number, message));

        private static BindError Open(string name, string detail) => new(ExpressionFailure.Open(ExpressionPhase.Bind, name, detail));

        /// <summary>Bind <paramref name="node"/>, its value landing at stack position <paramref name="at"/>.</summary>
        public Bound Bind(SyntaxNode node, int at, bool allowBinary = false, bool allowGuid = false, bool allowComplex = false)
        {
            if (schema.Substitute(node) is { } slot)
            {
                if (((!allowBinary || !slot.AllowBareBinary) && slot.Declared == (VarType.Array | VarType.UI1) && !slot.IsExtendedDateTime)
                    || ((!allowGuid || !slot.AllowBareGuid) && slot.IsGuid))
                {
                    throw Open("NotModelled.FieldType", $"derived or slot field {node.Text} of {(slot.IsGuid ? "GUID" : "binary")} type in an expression");
                }
                Program.Add(new Instruction(Op.LoadSlot, slot.Slot, 0, Flag: slot.IsExtendedDateTime, GuidFlag: slot.IsGuid));
                UsesSlots = true;
                MaxDepth = Math.Max(MaxDepth, at + 1);
                return new Bound(slot.Type, new OperandContract(slot.Origin, slot.Declared), 1);
            }
            if (_memoizedTemps is not null)
            {
                var memoKey = (node, allowBinary, allowGuid, allowComplex);
                if (_memoizedTemps.TryGetValue(memoKey, out (int TempIndex, Bound Bound) cached))
                {
                    Program.Add(new Instruction(Op.LoadTemp, cached.TempIndex, 0));
                    MaxDepth = Math.Max(MaxDepth, at + 1);
                    return new Bound(cached.Bound.Type, cached.Bound.Contract, 1);
                }
            }
            int startPc = Program.Count;
            Bound result = node.Kind switch
            {
                SyntaxKind.Literal => Literal(node),
                SyntaxKind.Name => Field(node, allowBinary, allowGuid, allowComplex, at),
                SyntaxKind.Unary => Unary(node, at),
                SyntaxKind.Binary => Binary(node, at),
                SyntaxKind.Call => Call(node, at),
                SyntaxKind.Like => Like(node, at),
                SyntaxKind.IsNull => IsNull(node.Left!, node.Negated, node.Offset, at),
                SyntaxKind.In => In(node, at),
                SyntaxKind.Between => Between(node, at),
                SyntaxKind.Subquery or SyntaxKind.Exists => calculatedColumn
                    ? throw Fail(3859, "Subqueries cannot be used in a calculated column.")
                    : BindSubquery(node, hasLeft: false, at),
                SyntaxKind.InSubquery or SyntaxKind.QuantifiedComparison => calculatedColumn
                    ? throw Fail(3859, "Subqueries cannot be used in a calculated column.")
                    : BindSubquery(node, hasLeft: true, at),
                _ => throw Open("NotModelled.Star", "* outside Count(*)"),
            };
            if (_iifDepth == 0
                && _sharedNodes is not null
                && _sharedNodes.Contains(node)
                && IsPureForDagMemo(node)
                && Program.Count > startPc)
            {
                bool safeToMemo = true;
                for (int pi = startPc; pi < Program.Count; pi++)
                {
                    if (Program[pi].Op is Op.Jump or Op.JumpIfFalse or Op.HostCall or Op.Subquery or Op.SubqueryWithLeft or Op.DomainCall or Op.CallFunction)
                    {
                        safeToMemo = false;
                        break;
                    }
                }
                if (safeToMemo)
                {
                    int tempIdx = TempCount++;
                    Program.Add(new Instruction(Op.StoreTemp, tempIdx, 0));
                    _memoizedTemps![(node, allowBinary, allowGuid, allowComplex)] = (tempIdx, result);
                }
            }
            MaxDepth = Math.Max(MaxDepth, at + Math.Max(result.Depth, 1));
            return result;
        }

        private Bound Literal(SyntaxNode node)
        {
            if (node.Literal == LiteralKind.Bytes && node.Bytes is { } rawBytes)
            {
                Program.Add(new Instruction(Op.LoadBytes, ByteConstants.Count, 0));
                ByteConstants.Add(rawBytes);
                return new Bound(StaticType.Value, OperandContract.Literal, 1);
            }
            Program.Add(new Instruction(Op.LoadConstant, Constants.Count, 0, Flag: node.Literal == LiteralKind.Guid));
            Constants.Add(node.Value);
            return node.Literal switch
            {
                LiteralKind.Boolean => new Bound(StaticType.Boolean, OperandContract.BooleanLiteral, 1),
                LiteralKind.Null => new Bound(StaticType.Null, OperandContract.Literal, 1),
                _ => new Bound(StaticType.Value, OperandContract.Literal, 1),
            };
        }

        /// <summary>
        /// A field by name, as the schema resolves it (the table scope: case-insensitive, a qualified name such as F.N is not
        /// resolved: 3070 with the name as written). A name the scope takes as a parameter binds as a Null placeholder.
        /// </summary>
        private Bound Field(SyntaxNode node, bool allowBinary, bool allowGuid, bool allowComplex, int at)
        {
            if (schema.Resolve(node, out ExpressionFailure? failure) is not { } binding)
            {
                if (failure is not null)
                {
                    if (failure.Number != 3126 && hostContext is not null && DomainCallPlan.IsHostNamespaceReference(node.Text!))
                    {
                        return BindHostNamespaceOrProperty(node);
                    }
                    throw new BindError(failure with { Site = node.Offset });
                }
                if (Query && !node.Bracketed && node.RawText is null
                    && (node.Text!.Equals("Now", StringComparison.OrdinalIgnoreCase)
                        || node.Text.Equals("Rnd", StringComparison.OrdinalIgnoreCase)))
                {
                    // evidence/r-def-expr-sql/params-undeclared-host-names (80b9661c4f.a1 calls 225.count, 227, 249.count, 251):
                    // bare unbracketed Now and Rnd bind as zero-arg Now()/Rnd() in SQL queries when no column or declared
                    // parameter shadows them, while [Now]/[Rnd] and bare Date/CurrentUser stay implicit parameters.
                    return Call(new SyntaxNode { Kind = SyntaxKind.Call, Text = node.Text, Offset = node.Offset, Items = [] }, at);
                }
                if (hostContext is not null)
                {
                    if (DomainCallPlan.IsHostNamespaceReference(node.Text!) || !hostContext.AllowImplicitSqlParameters)
                    {
                        return BindHostNamespaceOrProperty(node);
                    }
                    if (hostContext.Registry is { } reg)
                    {
                        HostResolutionResult propRes = reg.Resolve(node.Text!, use, hostContext.Route, out HostInvokerLease? propLease, HostMemberKind.PropertyGet);
                        if (propRes.Status == HostResolutionStatus.Resolved)
                        {
                            return AdmitAndBindHostFunction(node, propRes, propLease!, at: 0, isPropertyGet: true);
                        }
                        propLease?.Dispose();
                        if (propRes.Status == HostResolutionStatus.WrongMemberKind)
                        {
                            AdmissionCause = SandboxAdmissionCause.BindingTypeFailure;
                            throw new BindError(HostInvocation.MapAdmissionDenial(node.Text!, AdmissionCause, hostContext.Route, propRes.Detail, use) with { Site = node.Offset });
                        }
                    }
                }
                Program.Add(new Instruction(Op.LoadConstant, Constants.Count, 0, Flag: node.Literal == LiteralKind.Guid));
                Constants.Add(ScalarLiterals.Null);
                return new Bound(StaticType.Unknown, OperandContract.Parameter(VarType.Empty), 1);
            }
            ColumnDescriptor column = binding.Column;
            // A calculated column declares its result type (II-04 §5.6, CAT-P ResultType), not its own type code
            // (evidence/r-q74-lab-ready-gate/calc-memo-decimal-empty-accdb 60435d744e.a1: CM stores TypeCode=10 Text, ResultType=12 Memo).
            byte type = column.CalculatedResultType ?? column.TypeCode;
            VarType declared = type switch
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
                NativeTypes.Text or NativeTypes.Memo => VarType.Bstr,
                NativeTypes.Numeric => VarType.Decimal,
                NativeTypes.ExtendedDateTime when column.CalculatedResultType is null => VarType.Array | VarType.UI1,
                NativeTypes.Binary or NativeTypes.Ole when allowBinary && column.CalculatedResultType is null => VarType.Array | VarType.UI1,
                NativeTypes.Guid when allowGuid && column.CalculatedResultType is null => VarType.Bstr,
                NativeTypes.Complex when allowComplex && column.CalculatedResultType is null => VarType.I4,
                _ => throw Open("NotModelled.FieldType", $"field {column.Name} of native type {column.TypeCode} in an expression (W-04/private-codecs)"),
            };
            int index = Fields.IndexOf(binding);
            if (index < 0)
            {
                index = Fields.Count;
                Fields.Add(binding);
            }
            Program.Add(new Instruction(Op.LoadField, index, 0));
            return new Bound(declared == VarType.Bool ? StaticType.Boolean : StaticType.Value, OperandContract.Field(declared), 1);
        }

        private int Descriptor(ScalarOperation op, int site, int arity, OperandContract first, OperandContract second)
        {
            if (!ScalarDescriptor.TryBind(op, site, arity, first, second, out ScalarDescriptor d, out _))
            {
                throw WrongArity(op.ToString(), arity, site);
            }
            Descriptors.Add(d);
            return Descriptors.Count - 1;
        }

        /// <summary>
        /// A call with an argument count its function does not take: in a query 3075 "Wrong number of arguments used with
        /// function in query expression" (r-expr-1b, r-fix-expr-sql cdec-argument-forms: one-argument CDec, IIf(), Choose(1));
        /// in a Find criteria Timer(1) fails 3077 (0x800A0C05, r-q72-polish-ready-gate/timer-find-ado-dao-defaults-accdb #45);
        /// other functions in Find stay NotModelled.FunctionArity.
        /// </summary>
        private BindError WrongArity(string name, int arity, int site) => Query
            ? new BindError(ExpressionFailure.Ace(ExpressionPhase.Bind, 3075, ExpressionMessages.WrongArgumentCount) with { Site = site, Subject = name })
            : use == ExpressionUse.Find
                && (name.Equals("Timer", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("CDec", StringComparison.OrdinalIgnoreCase))
                ? new BindError(ExpressionFailure.Ace(ExpressionPhase.Bind, 3077, ExpressionMessages.WrongArgumentCount) with { Site = site, Subject = name })
                : use == ExpressionUse.ValidationRule && name.Equals("CDec", StringComparison.OrdinalIgnoreCase)
                    ? new BindError(ExpressionFailure.Ace(ExpressionPhase.Bind, 3320, "Wrong number of arguments used with function in table-level validation expression.") with { Site = site, Subject = name })
                    : Open("NotModelled.FunctionArity", $"{name} with {arity} arguments in a criteria (ACE's message there is not recorded)");

        private static readonly OperandContract BooleanExpression = OperandContract.BooleanExpression;

        private Bound Unary(SyntaxNode node, int at)
        {
            if (Query && node.Operation == ScalarOperation.Not)
            {
                SyntaxNode? inner = node.Left;
                if (inner is { Kind: SyntaxKind.Like, Left: { Kind: SyntaxKind.Name } likeName }
                    && Indexed(likeName) is { } indexedCol
                    && schema.QueryIndexedLike(indexedCol) is var queryIndexed
                    && queryIndexed != IndexedTextLikeKind.None)
                {
                    // evidence/r-q107-ready-gate/expr-indexed-like-memo-and-unique-accdb-mdb (4d1cb69a5a.a1 calls 58, 106, 150, 190,
                    // 252, 349, 496, 548, 568): single NOT (<indexed Text/Memo> LIKE '<ascii-prefix>*'/'<ascii-prefix>%')
                    // on TU, TC, TI, TM under GeneralLegacy (1033/0) and General (1033/1).
                    bool recordedNotPrefixLike = !inner.Negated
                        && !inner.Alike
                        && queryIndexed is IndexedTextLikeKind.AscendingSingleUnique
                            or IndexedTextLikeKind.AscendingCompoundNonUnique
                            or IndexedTextLikeKind.AscendingNonUniqueIgnoreNulls
                            or IndexedTextLikeKind.AscendingSingleNonUniqueMemo
                        && databaseOrder is DatabaseCollation { Sort.Family: TextSortFamily.GeneralLegacy or TextSortFamily.General }
                        && inner.Right is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Text, Text: { } innerText }
                        && System.Text.Ascii.IsValid(innerText)
                        && IsCollationPrefixPattern(innerText, ansi92Like, out _);
                    if (!recordedNotPrefixLike)
                    {
                        throw Open("NotModelled.IndexedLike", "NOT (<indexed Text/Memo> LIKE ...) is not recorded, in a query");
                    }
                }
                else
                {
                    while (inner is { Kind: SyntaxKind.Unary, Operation: ScalarOperation.Not })
                    {
                        inner = inner.Left;
                    }
                    if (inner is { Kind: SyntaxKind.Like, Left: { Kind: SyntaxKind.Name } nestedLikeName }
                        && Indexed(nestedLikeName) is { } nestedIndexedCol
                        && schema.QueryIndexedLike(nestedIndexedCol) != IndexedTextLikeKind.None)
                    {
                        throw Open("NotModelled.IndexedLike", "NOT (<indexed Text/Memo> LIKE ...) is not recorded, in a query");
                    }
                }
            }
            if (node.Operation == ScalarOperation.Negate
                && node.Left is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number, Value.Vt: (ushort)VarType.Decimal, Text: { } text }
                && ScalarLiterals.TryNegateInt32Min(text, out NativeVariant minInt32))
            {
                // Folded at bind time via ScalarLiterals.TryNegateInt32Min so Syntax keeps Unary(Negate, Literal(2147483648))
                // and SqlBinder.StaticNegate uses the same rule.
                Program.Add(new Instruction(Op.LoadConstant, Constants.Count, 0, Flag: node.Literal == LiteralKind.Guid));
                Constants.Add(minInt32);
                return new Bound(StaticType.Value, OperandContract.Literal, 1);
            }
            Bound operand = Bind(node.Left!, at);
            Program.Add(new Instruction(Op.Unary, 0, Descriptor(node.Operation, node.Offset, 1, operand.Contract, default)));
            bool isNot = node.Operation == ScalarOperation.Not;
            OperandContract contract = isNot ? BooleanExpression : OperandContract.Expression;
            return new Bound(isNot ? StaticType.Boolean : StaticType.Value, contract, operand.Depth);
        }

        private bool CanFlattenLeftBinary(SyntaxNode cur) =>
            cur.Left is { Kind: SyntaxKind.Binary } left
            && (_sharedNodes is null || (!_sharedNodes.Contains(cur) && !_sharedNodes.Contains(left)))
            && schema.Substitute(left) is null
            && !(cur.Operation == ScalarOperation.NotEqual && cur.Right is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Null })
            && !(cur.Operation is ScalarOperation.Equal or ScalarOperation.NotEqual && IsGuidFieldNode(cur.Right!));

        private Bound Binary(SyntaxNode node, int at)
        {
            if (CanFlattenLeftBinary(node))
            {
                // Flatten deep left-associative binary chains (e.g. 300+ OR/AND/+ /& terms) iteratively so
                // binding stays O(1) in call-stack depth while emitting the exact same instructions and MaxDepth.
                var chain = new List<SyntaxNode>();
                SyntaxNode current = node;
                while (CanFlattenLeftBinary(current))
                {
                    chain.Add(current);
                    current = current.Left!;
                }
                Bound left = BinarySingle(current, at);
                MaxDepth = Math.Max(MaxDepth, at + Math.Max(left.Depth, 1));
                for (int i = chain.Count - 1; i >= 0; i--)
                {
                    SyntaxNode step = chain[i];
                    Bound right = Bind(step.Right!, at + 1);
                    Program.Add(new Instruction(Op.Binary, 0, Descriptor(step.Operation, step.Offset, 2, left.Contract, right.Contract)));
                    bool comparison = step.Operation is >= ScalarOperation.Equal and <= ScalarOperation.GreaterOrEqual;
                    bool logical = step.Operation is >= ScalarOperation.And and <= ScalarOperation.Imp;
                    OperandContract contract = comparison || logical ? BooleanExpression : OperandContract.Expression;
                    left = new Bound(comparison || logical ? StaticType.Boolean : StaticType.Value, contract, Math.Max(left.Depth, right.Depth + 1));
                    MaxDepth = Math.Max(MaxDepth, at + Math.Max(left.Depth, 1));
                }
                return left;
            }
            return BinarySingle(node, at);
        }

        private Bound BinarySingle(SyntaxNode node, int at)
        {
            if (node.Operation == ScalarOperation.NotEqual && node.Right is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Null })
            {
                // qualified.md "W-06 binder": a literal Null right of <> reads as Is Not Null (1 <> Null is -1, Null <> Null
                // 0; Find Q <> Null finds the rows where Q is not Null).
                return IsNull(node.Left!, negated: true, node.Offset, at);
            }
            if (Find && node.Operation == ScalarOperation.Equal && !schema.IsSnapshotFind)
            {
                (SyntaxNode? eqField, SyntaxNode? eqLit) = (node.Left, node.Right) switch
                {
                    ({ Kind: SyntaxKind.Name }, { Kind: SyntaxKind.Literal, Literal: LiteralKind.Text }) => (node.Left, node.Right),
                    ({ Kind: SyntaxKind.Literal, Literal: LiteralKind.Text }, { Kind: SyntaxKind.Name }) => (node.Right, node.Left),
                    _ => ((SyntaxNode?)null, (SyntaxNode?)null),
                };
                if (eqField is not null
                    && eqLit is not null
                    && Indexed(eqField) is { } eqCol
                    && IsIndexedText(eqCol)
                    && (eqLit.DoubledDelimiter || (eqLit.Text is "" && eqCol.Column.TypeCode == NativeTypes.Text)))
                {
                    // r-cursor-1b/find-text-quotes calls 60/69 (`S = 'O''Brien'`), 132/141 (`S = "a""b"`),
                    // evidence/r-q89-ready-gate/timer-and-find-indexed-text-accdb (calls 127..130 `S = ''`), and
                    // evidence/r-q119-dao-find-seek-recovery/find-indexed-text-accdb, find-indexed-text-mdb:
                    // on a dynaset whose Text column leads an index, equality (in either operand order) against '' or a
                    // doubled-delimiter literal returns NoMatch (-1); all non-equality comparisons (<>, <, <=, >, >=),
                    // cross-quoted literals, trailing spaces, case folding, non-ASCII, and snapshots evaluate normally.
                    return FalseBooleanLiteral();
                }
            }
            if (node.Operation is ScalarOperation.Equal or ScalarOperation.NotEqual)
            {
                bool leftGuid = IsGuidFieldNode(node.Left!);
                bool rightGuid = IsGuidFieldNode(node.Right!);
                if (node.Operation == ScalarOperation.Equal && leftGuid && rightGuid && schema.IsWhereContext)
                {
                    // evidence/r-q108-ready-gate/sql-aggregates-mixed-order-and-subquery-types-accdb-mdb (3ea204a5af.a1
                    // calls 1414 ACCDB & 2503 MDB): correlated WHERE TSub2.G = TSub.G inside EXISTS compares a local
                    // GUID field against an outer-correlated GUID slot; same-table R = R stays NotModelled.FieldType.
                    bool localVsOuterGuid =
                        (HasFieldTypeCode(node.Left!, NativeTypes.Guid)
                            && schema.Substitute(node.Right!) is { IsGuid: true, AllowBareGuid: true, IsOuterCorrelated: true })
                        || (HasFieldTypeCode(node.Right!, NativeTypes.Guid)
                            && schema.Substitute(node.Left!) is { IsGuid: true, AllowBareGuid: true, IsOuterCorrelated: true });
                    if (localVsOuterGuid)
                    {
                        Bound leftG = Bind(node.Left!, at, allowGuid: true);
                        Bound rightG = Bind(node.Right!, at + 1, allowGuid: true);
                        Program.Add(new Instruction(Op.Binary, 0, Descriptor(ScalarOperation.Equal, node.Offset, 2, leftG.Contract, rightG.Contract)));
                        return new Bound(StaticType.Boolean, BooleanExpression, Math.Max(leftG.Depth, rightG.Depth + 1));
                    }
                }
                if (leftGuid != rightGuid)
                {
                    SyntaxNode guidNode = leftGuid ? node.Left! : node.Right!;
                    SyntaxNode other = leftGuid ? node.Right! : node.Left!;
                    if (schema.IsWhereContext && node.Operation == ScalarOperation.Equal && other is { Kind: SyntaxKind.Subquery })
                    {
                        // evidence/r-q108-ready-gate/sql-aggregates-mixed-order-and-subquery-types-accdb-mdb (3ea204a5af.a1
                        // calls 1406, 1410 ACCDB & 2495, 2499 MDB): WHERE G = (SELECT Min(G)/TOP 1 G ...) opens cleanly
                        // and returns 0 rows.
                        bool leftSubIsGuid = false;
                        bool rightSubIsGuid = false;
                        Bound leftG = leftGuid
                            ? Bind(node.Left!, at, allowGuid: true)
                            : BindSubquery(node.Left!, hasLeft: false, at, allowGuidScalar: true, out leftSubIsGuid);
                        Bound rightG = rightGuid
                            ? Bind(node.Right!, at + 1, allowGuid: true)
                            : BindSubquery(node.Right!, hasLeft: false, at + 1, allowGuidScalar: true, out rightSubIsGuid);
                        bool subIsGuid = leftGuid ? rightSubIsGuid : leftSubIsGuid;
                        if (!subIsGuid)
                        {
                            throw Open("NotModelled.FieldType", "comparing a GUID column against a non-GUID scalar subquery in WHERE");
                        }
                        Program.Add(new Instruction(Op.GuidScalarSubqueryEqual, 0, -1));
                        return new Bound(StaticType.Boolean, BooleanExpression, Math.Max(leftG.Depth, rightG.Depth + 1));
                    }
                    if (other is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Guid })
                    {
                        Bound leftG = Bind(node.Left!, at, allowGuid: true);
                        Bound rightG = Bind(node.Right!, at + 1, allowGuid: true);
                        Program.Add(new Instruction(Op.Binary, 0, Descriptor(node.Operation, node.Offset, 2, leftG.Contract, rightG.Contract)));
                        return new Bound(StaticType.Boolean, BooleanExpression, Math.Max(leftG.Depth, rightG.Depth + 1));
                    }
                    if (schema.IsWhereContext && other is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Text, Text: { } guidText })
                    {
                        if (Guid.TryParseExact(guidText, "B", out Guid bracedGuid))
                        {
                            // evidence/r-q77-lab-ready-gate/sql-replace-default-dt2-forms-and-guid-where (c92cc58be8.a1 calls 128, 132):
                            // WHERE R = '{xxxxxxxx-...}' returns 0 rows (`"{guid {...}}"` != `"{...}"`), whereas
                            // WHERE R <> '{xxxxxxxx-...}' excludes the matching GUID row (returning all other non-null rows).
                            if (node.Operation == ScalarOperation.Equal)
                            {
                                Bound leftEq = Bind(node.Left!, at, allowGuid: true);
                                Bound rightEq = Bind(node.Right!, at + 1, allowGuid: true);
                                Program.Add(new Instruction(Op.Binary, 0, Descriptor(ScalarOperation.Equal, node.Offset, 2, leftEq.Contract, rightEq.Contract)));
                                return new Bound(StaticType.Boolean, BooleanExpression, Math.Max(leftEq.Depth, rightEq.Depth + 1));
                            }
                            string canonical = "{guid " + bracedGuid.ToString("B").ToUpperInvariant() + "}";
                            nint bstr = Bstrs.FromUnits(canonical.Length, canonical, static (span, s) => s.AsSpan().CopyTo(span));
                            OwnedTexts.Add(bstr);
                            var guidLiteral = new SyntaxNode
                            {
                                Kind = SyntaxKind.Literal,
                                Literal = LiteralKind.Guid,
                                Value = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = bstr },
                                Text = canonical,
                                Offset = other.Offset,
                            };
                            Bound leftNe = Bind(leftGuid ? guidNode : guidLiteral, at, allowGuid: true);
                            Bound rightNe = Bind(leftGuid ? guidLiteral : guidNode, at + 1, allowGuid: true);
                            Program.Add(new Instruction(Op.Binary, 0, Descriptor(ScalarOperation.NotEqual, node.Offset, 2, leftNe.Contract, rightNe.Contract)));
                            return new Bound(StaticType.Boolean, BooleanExpression, Math.Max(leftNe.Depth, rightNe.Depth + 1));
                        }
                        if (IsRecordedNonMatchingGuidWhereText(guidText))
                        {
                            // evidence/r-q73-lab-ready-gate/guid-literal-coercion-and-dt2-put-accdb (r-q73-q5b.a1 call 46) &
                            // evidence/r-q77-lab-ready-gate/sql-replace-default-dt2-forms-and-guid-where (c92cc58be8.a1 calls 112..127, 136..151):
                            // WHERE R = '...' / <> '...' with '{guid {...}}', 'hello', '', or unbraced '1111...' returns
                            // False for = and True for <> on every non-null GUID row (Null stays Null).
                            Bound first = Bind(guidNode, at, allowGuid: true);
                            Bound second = Bind(guidNode, at + 1, allowGuid: true);
                            ScalarOperation cmpOp = node.Operation == ScalarOperation.Equal ? ScalarOperation.NotEqual : ScalarOperation.Equal;
                            Program.Add(new Instruction(Op.Binary, 0, Descriptor(cmpOp, node.Offset, 2, first.Contract, second.Contract)));
                            return new Bound(StaticType.Boolean, BooleanExpression, Math.Max(first.Depth, second.Depth + 1));
                        }
                    }
                    if (schema.IsWhereContext
                        && node.Operation == ScalarOperation.Equal
                        && schema.Substitute(other) is { Origin: OperandOrigin.Parameter, Declared: VarType.Bstr, IsDeclaredParameter: true, IsGuid: false })
                    {
                        // evidence/r-q77-lab-ready-gate/sql-replace-default-dt2-forms-and-guid-where (c92cc58be8.a1 calls 152..165):
                        // PARAMETERS R Text(50); WHERE TG.R = R returns 0 rows (without matching formatted "{guid {...}}" strings).
                        Bound leftParam = Bind(node.Left!, at, allowGuid: true);
                        Bound rightParam = Bind(node.Right!, at + 1, allowGuid: true);
                        Program.Add(new Instruction(Op.GuidTextParamEqual, 0, -1, Flag: !leftGuid));
                        return new Bound(StaticType.Boolean, BooleanExpression, Math.Max(leftParam.Depth, rightParam.Depth + 1));
                    }
                }
            }
            if (schema.IsWhereContext && node.Operation is >= ScalarOperation.Equal and <= ScalarOperation.GreaterOrEqual)
            {
                bool leftLongField = HasFieldTypeCode(node.Left!, NativeTypes.Long);
                bool rightLongField = !leftLongField && HasFieldTypeCode(node.Right!, NativeTypes.Long);
                if (leftLongField || rightLongField)
                {
                    SyntaxNode other = leftLongField ? node.Right! : node.Left!;
                    if (schema.Substitute(other) is { Origin: OperandOrigin.Parameter, IsDeclaredParameter: false })
                    {
                        // evidence/r-sql-1/b-parameters (f46d9b1572.a1 calls 44, 47): WHERE ... OR id = pC with undeclared
                        // parameter pC assigned VT_I4 3 (adapted via CStr to VT_BSTR "3") matches id = 3 cleanly.
                        // evidence/r-q102-ready-gate/querydef-mvf-join-delimited-and-params-accdb (3ecc609562.a1 calls 222, 246):
                        // WHERE Cat = [p1] AND Amt >= [p2] (and ? / [p2]) with undeclared Long-compared parameter [p2]
                        // assigned VT_I4 15 (adapted via CStr to VT_BSTR "15") evaluates ordered comparisons numerically.
                        ScalarOperation effectiveOp = leftLongField
                            ? node.Operation
                            : node.Operation switch
                            {
                                ScalarOperation.Less => ScalarOperation.Greater,
                                ScalarOperation.LessOrEqual => ScalarOperation.GreaterOrEqual,
                                ScalarOperation.Greater => ScalarOperation.Less,
                                ScalarOperation.GreaterOrEqual => ScalarOperation.LessOrEqual,
                                _ => node.Operation,
                            };
                        Bound leftParam = Bind(node.Left!, at);
                        Bound rightParam = Bind(node.Right!, at + 1);
                        Program.Add(new Instruction(Op.LongUndeclaredParamEqual, (int)effectiveOp, -1, Flag: !leftLongField));
                        return new Bound(StaticType.Boolean, BooleanExpression, Math.Max(leftParam.Depth, rightParam.Depth + 1));
                    }
                }
            }
            if (node.Operation == ScalarOperation.Equal)
            {
                bool leftNumLit = node.Left is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number };
                bool rightNumLit = !leftNumLit && node.Right is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number };
                if (leftNumLit || rightNumLit)
                {
                    SyntaxNode other = leftNumLit ? node.Right! : node.Left!;
                    if (schema.Substitute(other) is { Origin: OperandOrigin.Parameter, IsDeclaredParameter: false })
                    {
                        // evidence/r-expr-1/b-floating-fidelity (b3769829ab.a1 #95..#155):
                        // SELECT [u] AS v, [u] = 0 AS z FROM One parses undeclared parameter text via CDbl for numeric comparison.
                        Bound leftParam = Bind(node.Left!, at);
                        Bound rightParam = Bind(node.Right!, at + 1);
                        int desc = Descriptor(ScalarOperation.Equal, node.Offset, 2, OperandContract.Expression, OperandContract.Expression);
                        Program.Add(new Instruction(Op.NumericLiteralUndeclaredParamEqual, 0, desc, Flag: leftNumLit));
                        return new Bound(StaticType.Boolean, BooleanExpression, Math.Max(leftParam.Depth, rightParam.Depth + 1));
                    }
                }
            }
            bool correlatedDt2NullPropagate = schema.IsWhereContext
                && node.Operation == ScalarOperation.Equal
                && ((HasFieldTypeCode(node.Left!, NativeTypes.ExtendedDateTime)
                        && schema.Substitute(node.Right!) is { IsExtendedDateTime: true, IsOuterCorrelated: true })
                    || (HasFieldTypeCode(node.Right!, NativeTypes.ExtendedDateTime)
                        && schema.Substitute(node.Left!) is { IsExtendedDateTime: true, IsOuterCorrelated: true }));
            Bound left = Bind(node.Left!, at);
            Bound right = Bind(node.Right!, at + 1);
            Program.Add(new Instruction(Op.Binary, 0, Descriptor(node.Operation, node.Offset, 2, left.Contract, right.Contract), Flag: correlatedDt2NullPropagate));
            bool comparison = node.Operation is >= ScalarOperation.Equal and <= ScalarOperation.GreaterOrEqual;
            bool logical = node.Operation is >= ScalarOperation.And and <= ScalarOperation.Imp;
            OperandContract contract = comparison || logical ? BooleanExpression : OperandContract.Expression;
            return new Bound(comparison || logical ? StaticType.Boolean : StaticType.Value, contract, Math.Max(left.Depth, right.Depth + 1));
        }

        private bool IsGuidFieldNode(SyntaxNode node) =>
            HasFieldTypeCode(node, NativeTypes.Guid)
            || schema.Substitute(node) is { IsGuid: true, AllowBareGuid: true, Origin: not OperandOrigin.Parameter };

        private bool HasFieldTypeCode(SyntaxNode node, byte typeCode) =>
            schema.Substitute(node) is null
            && node is { Kind: SyntaxKind.Name, Text: { } name }
            && schema.Resolve(name, out _)?.Column.TypeCode == typeCode;

        private Bound IsNull(SyntaxNode operand, bool negated, int site, int at)
        {
            // r-q-fmt-sort/binary-bytes-accdb #100: bare Binary / LongBinary columns admit IS NULL / IS NOT NULL.
            Bound value = Bind(operand, at, allowBinary: true);
            Program.Add(new Instruction(Op.Unary, 0, Descriptor(ScalarOperation.IsNull, site, 1, value.Contract, default)));
            if (negated)
            {
                Program.Add(new Instruction(Op.Unary, 0, Descriptor(ScalarOperation.Not, site, 1, OperandContract.FunctionResult, default)));
            }
            return new Bound(StaticType.Boolean, BooleanExpression, value.Depth);
        }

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

        private Bound In(SyntaxNode node, int at)
        {
            Bound x = Bind(node.Left!, at);
            int depth = x.Depth;
            var contracts = new List<OperandContract>();
            for (int i = 0; i < node.Items.Count; i++)
            {
                Bound v = Bind(node.Items[i], at + 1 + i);
                contracts.Add(v.Contract);
                depth = Math.Max(depth, v.Depth + 1 + i);
            }
            int first = Descriptors.Count;
            foreach (OperandContract c in contracts)
            {
                Descriptor(ScalarOperation.Equal, node.Offset, 2, x.Contract, c);
            }
            Program.Add(new Instruction(Op.In, node.Items.Count, first));
            if (node.Negated)
            {
                Program.Add(new Instruction(Op.Unary, 0, Descriptor(ScalarOperation.Not, node.Offset, 1, OperandContract.Expression, default)));
            }
            return new Bound(StaticType.Boolean, BooleanExpression, depth);
        }

        private Bound Between(SyntaxNode node, int at)
        {
            Bound x = Bind(node.Left!, at);
            Bound low = Bind(node.Items[0], at + 1);
            Bound high = Bind(node.Items[1], at + 2);
            int first = Descriptors.Count;
            Descriptor(ScalarOperation.GreaterOrEqual, node.Offset, 2, x.Contract, low.Contract);
            Descriptor(ScalarOperation.LessOrEqual, node.Offset, 2, x.Contract, high.Contract);
            Descriptor(ScalarOperation.And, node.Offset, 2, OperandContract.Expression, OperandContract.Expression);
            Descriptor(ScalarOperation.GreaterOrEqual, node.Offset, 2, x.Contract, high.Contract);
            Descriptor(ScalarOperation.LessOrEqual, node.Offset, 2, x.Contract, low.Contract);
            Descriptor(ScalarOperation.And, node.Offset, 2, OperandContract.Expression, OperandContract.Expression);
            Descriptor(ScalarOperation.Or, node.Offset, 2, OperandContract.Expression, OperandContract.Expression);
            Program.Add(new Instruction(Op.Between, 0, first));
            if (node.Negated)
            {
                Program.Add(new Instruction(Op.Unary, 0, Descriptor(ScalarOperation.Not, node.Offset, 1, OperandContract.Expression, default)));
            }
            return new Bound(StaticType.Boolean, BooleanExpression, Math.Max(x.Depth, Math.Max(low.Depth + 1, high.Depth + 2)));
        }

        private Bound BindSubquery(SyntaxNode node, bool hasLeft, int at) =>
            BindSubquery(node, hasLeft, at, allowGuidScalar: false, out _);

        private Bound BindSubquery(SyntaxNode node, bool hasLeft, int at, bool allowGuidScalar, out bool isGuidResult)
        {
            OperandContract leftContract = default;
            int depth = 1;
            bool leftIsGuid = false;
            bool leftIsExtendedDateTime = false;
            if (hasLeft)
            {
                bool allowLeftGuid = node.Kind == SyntaxKind.InSubquery && !node.Negated && IsGuidFieldNode(node.Left!);
                leftIsGuid = allowLeftGuid;
                leftIsExtendedDateTime = node.Kind == SyntaxKind.InSubquery
                    && !node.Negated
                    && HasFieldTypeCode(node.Left!, NativeTypes.ExtendedDateTime);
                Bound left = Bind(node.Left!, at, allowGuid: allowLeftGuid);
                leftContract = left.Contract;
                depth = Math.Max(depth, left.Depth);
            }
            if (schema.BindSubquery(node, leftContract, leftIsGuid, leftIsExtendedDateTime, allowGuidScalar, out ExpressionFailure? failure) is not { } binding)
            {
                throw new BindError((failure ?? ExpressionFailure.Open(ExpressionPhase.Bind, "NotModelled.Subquery", "subquery binding failed")) with { Site = node.Offset });
            }
            isGuidResult = binding.IsGuid;
            UsesSubqueries = true;
            Program.Add(new Instruction(
                hasLeft ? Op.SubqueryWithLeft : Op.Subquery,
                binding.Id,
                node.Offset,
                Flag: binding.IsBooleanResult,
                ExtendedDateTimeFlag: binding.IsExtendedDateTime));
            OperandContract contract = binding.IsBooleanResult
                ? BooleanExpression
                : new OperandContract(OperandOrigin.Expression, binding.Declared);
            return new Bound(binding.Type, contract, depth);
        }

        private Bound BindDomainCall(SyntaxNode node, int at)
        {
            int n = node.Items.Count;
            if (n is < 2 or > 3)
            {
                int aritySite = node.CloseOffset > node.Offset ? node.CloseOffset : node.Offset;
                throw WrongArity(node.Text!, n, aritySite);
            }
            DomainFunction fn = node.Text!.ToUpperInvariant() switch
            {
                "DLOOKUP" => DomainFunction.DLookup,
                "DCOUNT" => DomainFunction.DCount,
                "DSUM" => DomainFunction.DSum,
                "DMIN" => DomainFunction.DMin,
                "DMAX" => DomainFunction.DMax,
                "DAVG" => DomainFunction.DAvg,
                "DFIRST" => DomainFunction.DFirst,
                "DLAST" => DomainFunction.DLast,
                "DSTDEV" => DomainFunction.DStDev,
                "DSTDEVP" => DomainFunction.DStDevP,
                "DVAR" => DomainFunction.DVar,
                "DVARP" => DomainFunction.DVarP,
                _ => throw Open("NotModelled.DomainFunction", $"{node.Text}: unsupported domain aggregate function"),
            };
            int depth = 1;
            for (int i = 0; i < n; i++)
            {
                Bound arg = Bind(node.Items[i], at + i);
                depth = Math.Max(depth, arg.Depth + i);
            }
            UsesDomainFunctions = true;
            if (hostContext is not null)
            {
                bool isDynamicArg = false;
                for (int i = 0; i < n; i++)
                {
                    if (node.Items[i].Kind is not (SyntaxKind.Literal))
                    {
                        isDynamicArg = true;
                    }
                }
                if (isDynamicArg)
                {
                    PortabilityDependencies.Add(PortabilityDependency.UnresolvedDynamic(
                        PortabilityOrigin.DomainCall(node.Text!, node.Offset),
                        $"{fn}: dynamic domain expression/target/criteria argument"));
                }
                else
                {
                    if (hostContext.DatabaseBinding?.IsAccessHostSelected == true || hostContext.Route == HostExpressionRoute.AccessApplicationEval)
                    {
                        PortabilityDependencies.Add(PortabilityDependency.AccessHost(
                            "Access.Host",
                            HostCapabilityIds.Domain(fn.ToString()),
                            PortabilityOrigin.DomainCall(node.Text!, node.Offset)));
                    }
                    InspectLiteralDomainFragmentPortability(node, fn);
                }
            }
            Program.Add(new Instruction(Op.DomainCall, n, node.Offset, Domain: fn));
            StaticType staticType = fn is DomainFunction.DCount or DomainFunction.DSum or DomainFunction.DAvg
                ? StaticType.Value
                : StaticType.Unknown;
            return new Bound(staticType, OperandContract.FunctionResult, depth);
        }

        private void InspectLiteralDomainFragmentPortability(SyntaxNode node, DomainFunction fn)
        {
            string domainLabel = node.Items[1] is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Text, Text: { Length: > 0 } domText }
                ? domText
                : fn.ToString();

            if (node.Items[0] is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Text, Text: { Length: > 0 } projText }
                && !(fn == DomainFunction.DCount && projText.AsSpan().Trim().SequenceEqual("*")))
            {
                InspectLiteralFragment(projText, domainLabel);
            }

            if (node.Items.Count == 3
                && node.Items[2] is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Text, Text: { Length: > 0 } critText }
                && !string.IsNullOrWhiteSpace(critText))
            {
                InspectLiteralFragment(critText, domainLabel);
            }
        }

        private void InspectLiteralFragment(string text, string domainLabel)
        {
            using ExpressionSyntax fragSyntax = ExpressionSyntax.Parse(text);
            if (fragSyntax.Failure is not null || fragSyntax.Root is null)
            {
                return;
            }
            List<string> referencedFunctions = [];
            List<FunctionDescriptor> resolvedHostFunctions = [];
            List<string> hostNamespaces = [];
            DomainCallPlan.InspectNode(
                fragSyntax.Root,
                domainLabel,
                use,
                hostContext,
                referencedFunctions,
                resolvedHostFunctions,
                hostNamespaces,
                PortabilityDependencies);
        }

        private int _iifDepth;

        private BindError TooComplex(string name, int site, string openName, string openDetail) => Query
            ? new BindError(ExpressionFailure.Ace(ExpressionPhase.Bind, 3075, ExpressionMessages.ExpressionTooComplex) with { Site = site, Subject = name })
            : Open(openName, openDetail);

        private static bool IsDisallowedCalculatedFunction(string name) => name.ToUpperInvariant() switch
        {
            // Non-deterministic / host-state functions refused 3859 (calc-admission: Now(); calc-text-date: Date()).
            "NOW" or "DATE" or "TIME" or "TIMER" or "RND" or "GENGUID" => true,
            // Locale / formatting / string-conversion / calendar-arithmetic / conditional-branching functions refused 3859
            // (r-q59, calc-dependency-accdb, calc-types-accdb, calc-text-date-accdb: CStr, Format, DateAdd;
            // evidence/r-q76-lab-ready-gate/calc-decimal00-avg-currency-and-joined-delete call 41: CCur;
            // evidence/r-q108-ready-gate/expr-functions-contexts-and-complex-edges-accdb-mdb 1e75b79cd3.a1 calls 355, 371: Switch, Replace).
            "CCUR" or "CSTR" or "FORMAT" or "FORMAT$" or "FORMATNUMBER" or "FORMATCURRENCY" or "FORMATPERCENT"
                or "FORMATDATETIME" or "DATEADD" or "DATEDIFF" or "DATEPART" or "SWITCH" or "REPLACE" => true,
            _ => false,
        };

        private Bound Call(SyntaxNode node, int at)
        {
            if (calculatedColumn && IsDisallowedCalculatedFunction(node.Text!))
            {
                throw Fail(3859, $"Function '{node.Text}' cannot be used in a calculated column.");
            }
            if (node.Bracketed || (Query && hostContext is null && node.Text!.Contains('.')))
            {
                // r-fix-expr-sql/cdec-argument-forms (952cd70a13.a1 calls 128, 139, 150, 271, 282):
                // exactly the 5 recorded raw spellings ([CDec], VBA.CDec, [VBA].[CDec], VBA.CCur, [VBA].[CDbl])
                // fail 3085 with their raw source spelling; unprobed bracketed, backticked, or mixed-qualified
                // spellings stay NotModelled.Function.
                string display = node.RawText ?? node.Text!;
                bool recordedRawUndefined = Query && hostContext is null && (
                    display.Equals("[CDec]", StringComparison.OrdinalIgnoreCase)
                    || display.Equals("VBA.CDec", StringComparison.OrdinalIgnoreCase)
                    || display.Equals("[VBA].[CDec]", StringComparison.OrdinalIgnoreCase)
                    || display.Equals("VBA.CCur", StringComparison.OrdinalIgnoreCase)
                    || display.Equals("[VBA].[CDbl]", StringComparison.OrdinalIgnoreCase));
                if (recordedRawUndefined)
                {
                    throw new BindError(ExpressionFailure.Ace(ExpressionPhase.Bind, 3085, ExpressionMessages.UndefinedFunction(display)) with { Site = node.Offset, Subject = display });
                }
                if (node.Bracketed)
                {
                    if (use == ExpressionUse.Find && hostContext is null && display.Equals("[Abs]", StringComparison.OrdinalIgnoreCase))
                    {
                        // evidence/r-q108-ready-gate/expr-functions-contexts-and-complex-edges-accdb-mdb (1e75b79cd3.a1
                        // calls 85, 145 ACCDB & 655, 691 MDB): bracketed [Abs](-1) in FindFirst fails 3072 "Unknown function name".
                        throw Fail(3072, ExpressionMessages.UnknownFunction);
                    }
                    throw Open("NotModelled.Function", $"bracketed function '{display}' is not recorded");
                }
            }
            if (Query && node.Text!.Equals("ColumnHistory", StringComparison.OrdinalIgnoreCase))
            {
                // evidence/r-q63-ready-gate/complex-fields-and-column-history-accdb/r-q63-ready-gate.complex-fields-and-column-history-accdb.a1.json call 125:
                // Access Application.ColumnHistory is undefined in ACE DAO SQL (3085); non-query contexts without a deciding record stay NotModelled.Function.
                throw new BindError(ExpressionFailure.Ace(ExpressionPhase.Bind, 3085, ExpressionMessages.UndefinedFunction(node.Text!)) with { Site = node.Offset, Subject = node.Text });
            }
            FunctionInventory.Entry? maybeEntry = FunctionInventory.Resolve(node.Text!);
            if (hostContext is not null)
            {
                if (maybeEntry is { Availability: FunctionAvailability.Available } availEntry)
                {
                    FunctionInventory.FunctionMetadata? meta = FunctionInventory.ResolveMetadata(node.Text!);
                    if (meta is { } m)
                    {
                        SandboxAdmissionCause builtinCause = hostContext.PolicyPublisher.Current.EvaluateCapability(
                            m.PolicyCapabilityIdentity, FunctionSemanticFamily.Builtin, hostContext.Route);
                        if (builtinCause != SandboxAdmissionCause.Allowed)
                        {
                            AdmissionCause = builtinCause;
                            throw new BindError(HostInvocation.MapAdmissionDenial(node.Text!, builtinCause, hostContext.Route, use: use) with { Site = node.Offset });
                        }
                    }
                }
                else if (maybeEntry is null || maybeEntry.Value.Availability is FunctionAvailability.Unknown or FunctionAvailability.NotAvailableInQuery
                    || (maybeEntry.Value.Availability == FunctionAvailability.Domain && hostContext.Route == HostExpressionRoute.AccessApplicationEval))
                {
                    return BindHostCall(node, at, maybeEntry);
                }
                else if (maybeEntry.Value.Availability == FunctionAvailability.Domain && Query)
                {
                    FunctionInventory.FunctionMetadata? domMeta = FunctionInventory.ResolveMetadata(node.Text!);
                    if (domMeta is { } dm)
                    {
                        SandboxAdmissionCause domCause = hostContext.PolicyPublisher.Current.EvaluateCapability(
                            dm.PolicyCapabilityIdentity, FunctionSemanticFamily.Database, hostContext.Route);
                        if (domCause != SandboxAdmissionCause.Allowed)
                        {
                            AdmissionCause = domCause;
                            throw new BindError(HostInvocation.MapAdmissionDenial(node.Text!, domCause, hostContext.Route, use: use) with { Site = node.Offset });
                        }
                    }
                    return BindDomainCall(node, at);
                }
            }
            if (maybeEntry is null && Query && FunctionInventory.IsQueryOnlyUnknownFunction(node.Text!))
            {
                // evidence/r-def-expr-sql/expr-nonjet-function-names (44 non-Jet SQL functions):
                // undefined in ACE DAO SQL (3085); non-query contexts without a deciding record stay NotModelled.Function.
                CheckNestedWrongArityInUnknownCall(node);
                throw new BindError(ExpressionFailure.Ace(ExpressionPhase.Bind, 3085, ExpressionMessages.UndefinedFunction(node.Text!)) with { Site = node.Offset, Subject = node.Text });
            }
            if (maybeEntry is null && use == ExpressionUse.Find && !calculatedColumn && FunctionInventory.IsFindRecordedUnknownFunction(node.Text!))
            {
                // evidence/r-q93-ready-gate/expr-financial-math-bitexact-and-notmodelled-accdb (b4ce3ced09.a1 calls 144..149):
                // ColumnHistory, COALESCE, SQRT, IRR, NPV, and MIRR in FindFirst fail 3072 "Unknown function name".
                throw Fail(3072, ExpressionMessages.UnknownFunction);
            }
            FunctionInventory.Entry entry = maybeEntry is { } e ? e : throw Open("NotModelled.Function", $"function {node.Text} is not in CalcDb's inventory yet");
            if (calculatedColumn && entry.Availability != FunctionAvailability.Available)
            {
                throw Fail(3859, $"Function '{node.Text}' cannot be used in a calculated column.");
            }
            switch (entry.Availability)
            {
                case FunctionAvailability.Unknown when Query:
                    // r-def-expr-sql/expr-clnglng-clngptr calls 161, 168: CLngLng(CDec(2.5)) reports inner CDec wrong arity (3075)
                    // before outer undefined function (3085).
                    CheckNestedWrongArityInUnknownCall(node);
                    // qualified.md "function availability": in a query 3085 "Undefined function 'Nz' in expression."
                    throw new BindError(ExpressionFailure.Ace(ExpressionPhase.Bind, 3085, ExpressionMessages.UndefinedFunction(node.Text!)) with { Site = node.Offset, Subject = node.Text });
                case FunctionAvailability.Unknown:
                    throw Fail(3072, ExpressionMessages.UnknownFunction);
                case FunctionAvailability.Domain when Query:
                    return BindDomainCall(node, at);
                case FunctionAvailability.Domain:
                    throw Fail(3072, ExpressionMessages.FunctionNotAvailable);
                case FunctionAvailability.NotAvailableInQuery when Query:
                    throw Fail(3072, ExpressionMessages.FunctionNotAvailable);
                case FunctionAvailability.NotAvailableInQuery:
                    throw Open("NotModelled.Function", $"{node.Text}: availability in Find criteria is not recorded");
            }
            ExprFunction fn = FunctionInventory.ResolveExpressionFunction(node.Text!);
            if (calculatedColumn && fn is ExprFunction.IMEStatus or ExprFunction.IsMissing or ExprFunction.IsObject)
            {
                throw Open("NotModelled.CalculatedColumnFunction", $"function '{node.Text}' in a calculated column");
            }
            if (fn is ExprFunction.Cos or ExprFunction.Tan && (use is not (ExpressionUse.Query or ExpressionUse.Find) || calculatedColumn))
            {
                // evidence/r-expr-1b/num-sqr-exp-log-trig, evidence/r-q84-ready-gate/switch-arity-and-tan-fv-pv-sln-accdb,
                // evidence/r-q85-ready-gate/sin-cos-tan-bit-exact-and-range-accdb,
                // evidence/r-q108-ready-gate/expr-functions-contexts-and-complex-edges-accdb-mdb (1e75b79cd3.a1):
                // Sin is proved across Query, Find, ValidationRule, DefaultValue, and CalculatedColumn;
                // Cos and Tan are proved in Query and Find (ValidationRule, DefaultValue, and CalculatedColumn stay NotModelled.Function).
                throw Open("NotModelled.Function", $"{node.Text}: only Query and Find expressions are recorded");
            }
            if (fn == ExprFunction.GenGUID && use != ExpressionUse.DefaultValue)
            {
                throw Query
                    ? new BindError(ExpressionFailure.Ace(ExpressionPhase.Bind, 3085, ExpressionMessages.UndefinedFunction(node.Text!)) with { Site = node.Offset, Subject = node.Text })
                    : Fail(3072, ExpressionMessages.UnknownFunction);
            }
            if (fn == ExprFunction.IIf)
            {
                return BindIIf(node, at);
            }
            if (fn != ExprFunction.None)
            {
                return BindExpressionFunction(fn, node, entry, at);
            }
            int n = node.Items.Count;
            ScalarOperation op = entry.Operation!.Value;
            if (op == ScalarOperation.CDec)
            {
                if (calculatedColumn)
                {
                    // evidence/r-q76-lab-ready-gate/calc-decimal00-avg-currency-and-joined-delete (6e2891041b.a1 call 26):
                    // CDec(12) in a calculated column fails TableDefs.Append with 3950 ("Syntax error in expression.").
                    throw Fail(3950, "Syntax error in expression.");
                }
                if (n != 2)
                {
                    throw WrongArity(node.Text!, n, node.Offset);
                }
                if (!((Query || use == ExpressionUse.Find) && hostContext is null && !node.Bracketed))
                {
                    throw Open("NotModelled.Function", "2-argument CDec outside standalone Query/Find expressions without a VBA host is not recorded");
                }
                // r-fix-expr-sql/cdec-argument-forms (952cd70a13.a1 call 29),
                // r-q78-dao-inproc-ready-gate/bigint-decimal-overflow-and-cdec-2arg (1482e5369b.a1 calls 88..99), &
                // r-q93-ready-gate/expr-financial-math-bitexact-and-notmodelled-accdb (b4ce3ced09.a1 calls 150..153, 160..170):
                // standalone 2-arg CDec(arg1, arg2) in Query and Find (literal or non-literal arg2) validates arg1 numeric
                // (Null -> 94, non-numeric -> 3464), ignores arg2 of any type, and returns dbLong (Size 4) VT_I4 0.
            }
            var contracts = new OperandContract[Math.Max(n, 2)];
            int depth = 1;
            // evidence/r-q79-ready-gate/guid-wrapper-and-sql-literal (a17424bd21.a1 calls 10, 64) &
            // evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb (fdba6a3bc4.a1 calls 198-199):
            // CStr(U) and Val(G) over a bare GUID column are admitted in SQL queries.
            bool allowGuidArg = Query && !calculatedColumn && op is ScalarOperation.CStr or ScalarOperation.Val && n == 1 && HasFieldTypeCode(node.Items[0], NativeTypes.Guid);
            // evidence/r-q111-ready-gate/allocator-lval-replace-and-txn-rollback-pages-accdb-mdb (f242ae3412.a1 call 93):
            // IsNull(B) over a bare LONGBINARY (NativeTypes.Ole) column is admitted in SQL queries; fixed BINARY(n) stays refused.
            bool allowBinaryArg = Query && !calculatedColumn && op == ScalarOperation.IsNull && n == 1 && HasFieldTypeCode(node.Items[0], NativeTypes.Ole);
            for (int i = 0; i < n; i++)
            {
                Bound arg = Bind(node.Items[i], at + i, allowBinary: allowBinaryArg, allowGuid: allowGuidArg);
                contracts[i] = arg.Contract;
                depth = Math.Max(depth, arg.Depth + i);
            }
            if (n is < 1 or > 3)
            {
                throw WrongArity(node.Text!, n, node.Offset);
            }
            int d = Descriptor(op, node.Offset, n, contracts[0], contracts[1]);
            bool booleanTag = n == 1 && op is ScalarOperation.CBool or ScalarOperation.IsNull or ScalarOperation.IsEmpty or ScalarOperation.IsError;
            Program.Add(new Instruction(n switch { 1 => Op.Unary, 2 => Op.Binary, _ => Op.Ternary }, 0, d, booleanTag));
            OperandContract contract = booleanTag
                ? OperandContract.BooleanFunctionResult
                : op == ScalarOperation.CInt
                    ? OperandContract.CIntFunctionResult
                    : OperandContract.FunctionResult;
            return new Bound(entry.Type, contract, depth);
        }

        private void CheckNestedWrongArityInUnknownCall(SyntaxNode callNode)
        {
            foreach (SyntaxNode arg in callNode.Items)
            {
                CheckNestedWrongArityNode(arg);
            }
        }

        private void CheckNestedWrongArityNode(SyntaxNode node)
        {
            if (node.Kind == SyntaxKind.Call && node.Text is { } name)
            {
                foreach (SyntaxNode arg in node.Items)
                {
                    CheckNestedWrongArityNode(arg);
                }
                FunctionInventory.Entry? maybe = node.Bracketed ? null : FunctionInventory.Resolve(name);
                if (maybe is { Availability: FunctionAvailability.Available, Operation: ScalarOperation.CDec } && node.Items.Count != 2)
                {
                    // r-def-expr-sql/expr-clnglng-clngptr calls 161, 168: 1-arg CDec inside an unknown function fails 3075.
                    throw WrongArity(name, node.Items.Count, node.Offset);
                }
                return;
            }
            if (node.Left is not null)
            {
                CheckNestedWrongArityNode(node.Left);
            }
            if (node.Right is not null)
            {
                CheckNestedWrongArityNode(node.Right);
            }
            foreach (SyntaxNode item in node.Items)
            {
                CheckNestedWrongArityNode(item);
            }
        }

        private Bound BindHostNamespaceOrProperty(SyntaxNode node)
        {
            string name = node.Text!;
            if (hostContext!.Registry is { } reg)
            {
                HostResolutionResult propRes = reg.Resolve(name, use, hostContext.Route, out HostInvokerLease? lease, HostMemberKind.PropertyGet);
                if (propRes.Status == HostResolutionStatus.Resolved)
                {
                    return AdmitAndBindHostFunction(node, propRes, lease!, at: 0, isPropertyGet: true);
                }
                lease?.Dispose();
                if (propRes.Status is HostResolutionStatus.InvalidQualification or HostResolutionStatus.WrongMemberKind)
                {
                    AdmissionCause = SandboxAdmissionCause.BindingTypeFailure;
                    throw new BindError(HostInvocation.MapAdmissionDenial(name, AdmissionCause, hostContext.Route, propRes.Detail, use) with { Site = node.Offset });
                }
                if (propRes.Status is HostResolutionStatus.UnsupportedUse or HostResolutionStatus.UnsupportedRoute)
                {
                    AdmissionCause = propRes.Descriptor?.SemanticFamily == FunctionSemanticFamily.AccessHost
                        && hostContext.Route is HostExpressionRoute.StandaloneDao or HostExpressionRoute.AdmittedAdo
                        ? SandboxAdmissionCause.MissingHostContext
                        : SandboxAdmissionCause.HostUnavailableOrUnsupportedRoute;
                    throw new BindError(HostInvocation.MapAdmissionDenial(name, AdmissionCause, hostContext.Route, propRes.Detail, use) with { Site = node.Offset });
                }
            }

            if (DomainCallPlan.IsHostNamespaceReference(name))
            {
                AdmissionCause = hostContext.Route is HostExpressionRoute.StandaloneDao or HostExpressionRoute.AdmittedAdo
                    ? SandboxAdmissionCause.MissingHostContext
                    : SandboxAdmissionCause.MissingOrAmbiguousIdentity;
                throw new BindError(ExpressionFailure.Ace(
                    ExpressionPhase.Bind,
                    hostContext.Route == HostExpressionRoute.AccessApplicationEval ? 2425 : 3061,
                    ExpressionMessages.UnknownName(name)) with
                { Site = node.Offset, Subject = name });
            }

            AdmissionCause = SandboxAdmissionCause.MissingOrAmbiguousIdentity;
            throw new BindError(HostInvocation.MapAdmissionDenial(name, AdmissionCause, hostContext.Route, use: use) with { Site = node.Offset });
        }

        private Bound BindHostCall(SyntaxNode node, int at, FunctionInventory.Entry? maybeEntry)
        {
            string name = node.Text!;
            if (hostContext!.Registry is { } reg)
            {
                HostResolutionResult res = reg.Resolve(name, use, hostContext.Route, out HostInvokerLease? lease, HostMemberKind.Function);
                if (res.Status == HostResolutionStatus.Resolved)
                {
                    if (use is ExpressionUse.DefaultValue or ExpressionUse.ValidationRule
                        && hostContext.Route != HostExpressionRoute.OptInDnaHost)
                    {
                        // evidence/r-access-host/udf-callbacks-groupby-orderby-and-reentrancy-accdb (833ba76187.a1 calls 45, 47):
                        // Access/DAO host UDFs cannot be used in Field.DefaultValue or Field.ValidationRule; ACE fails 3388
                        // ("Unknown function ..."), while CalcDb's OptInDnaHost route continues to admit DNA extensions.
                        lease?.Dispose();
                        AdmissionCause = SandboxAdmissionCause.HostUnavailableOrUnsupportedRoute;
                        throw new BindError(HostInvocation.MapAdmissionDenial(name, AdmissionCause, hostContext.Route, res.Detail, use) with { Site = node.Offset });
                    }
                    return AdmitAndBindHostFunction(node, res, lease!, at, isPropertyGet: false);
                }
                lease?.Dispose();
                if (res.Status is HostResolutionStatus.WrongMemberKind or HostResolutionStatus.UnsupportedRoute
                    && node.Items.Count > 0)
                {
                    HostResolutionResult propRes = reg.Resolve(name, use, hostContext.Route, out HostInvokerLease? propLease, HostMemberKind.PropertyGet);
                    if (propRes.Status == HostResolutionStatus.Resolved
                        && propRes.Descriptor is { } propDesc
                        && (propDesc.MaximumArguments > 0 || propDesc.IsVariadic))
                    {
                        return AdmitAndBindHostFunction(node, propRes, propLease!, at, isPropertyGet: true);
                    }
                    propLease?.Dispose();
                    if (res.Status == HostResolutionStatus.WrongMemberKind
                        && res.Descriptor is { MemberKind: HostMemberKind.PropertyGet } wrongProp
                        && (wrongProp.MaximumArguments > 0 || wrongProp.IsVariadic))
                    {
                        res = propRes;
                    }
                }
                if (res.Status == HostResolutionStatus.WrongMemberKind)
                {
                    AdmissionCause = SandboxAdmissionCause.BindingTypeFailure;
                    throw new BindError(HostInvocation.MapAdmissionDenial(name, AdmissionCause, hostContext.Route, res.Detail, use) with { Site = node.Offset });
                }
                if (res.Status == HostResolutionStatus.InvalidQualification)
                {
                    AdmissionCause = SandboxAdmissionCause.BindingTypeFailure;
                    int errNum = hostContext.Route == HostExpressionRoute.AccessApplicationEval
                        ? HostInvocation.AccessProcedureNotFound
                        : (Query ? 3085 : 3072);
                    throw new BindError(ExpressionFailure.Ace(ExpressionPhase.Bind, errNum, res.Detail ?? ExpressionMessages.UndefinedFunction(name)) with { Site = node.Offset, Subject = name });
                }
                if (res.Status is HostResolutionStatus.UnsupportedUse or HostResolutionStatus.UnsupportedRoute)
                {
                    AdmissionCause = res.Descriptor?.SemanticFamily == FunctionSemanticFamily.AccessHost
                        && hostContext.Route is HostExpressionRoute.StandaloneDao or HostExpressionRoute.AdmittedAdo
                        ? SandboxAdmissionCause.MissingHostContext
                        : SandboxAdmissionCause.HostUnavailableOrUnsupportedRoute;
                    throw new BindError(HostInvocation.MapAdmissionDenial(name, AdmissionCause, hostContext.Route, res.Detail, use) with { Site = node.Offset });
                }
                if (res.Status == HostResolutionStatus.Ambiguous)
                {
                    AdmissionCause = SandboxAdmissionCause.MissingOrAmbiguousIdentity;
                    throw new BindError(HostInvocation.MapAdmissionDenial(name, AdmissionCause, hostContext.Route, res.Detail, use) with { Site = node.Offset });
                }
            }

            FunctionInventory.FunctionMetadata? meta = FunctionInventory.ResolveMetadata(name);
            if (meta is { IsSandboxBlockedInExpressionService: true } && hostContext.PolicyPublisher.Current.IsSandboxActive)
            {
                AdmissionCause = SandboxAdmissionCause.PolicyDenied;
            }
            else if ((meta is { RequiresHostContext: true } || maybeEntry is { Availability: FunctionAvailability.Domain })
                && hostContext.Route is HostExpressionRoute.StandaloneDao or HostExpressionRoute.AdmittedAdo)
            {
                AdmissionCause = SandboxAdmissionCause.MissingHostContext;
            }
            else if (maybeEntry is { Availability: FunctionAvailability.Domain } && hostContext.Route == HostExpressionRoute.AccessApplicationEval)
            {
                AdmissionCause = SandboxAdmissionCause.MissingHostContext;
            }
            else if (use is ExpressionUse.DefaultValue or ExpressionUse.ValidationRule
                && hostContext.Route != HostExpressionRoute.OptInDnaHost
                && meta is null
                && (maybeEntry is null || maybeEntry.Value.Availability == FunctionAvailability.NotAvailableInQuery))
            {
                // Preserve NotModelled.Function for unregistered uninventored / NotAvailableInQuery names on DefaultValue/ValidationRule
                // (only registered host UDFs and FunctionAvailability.Unknown names map to ACE 3388).
                throw Open("NotModelled.Function", $"function {name} is not in CalcDb's inventory yet");
            }
            else
            {
                AdmissionCause = SandboxAdmissionCause.MissingOrAmbiguousIdentity;
            }

            throw new BindError(HostInvocation.MapAdmissionDenial(name, AdmissionCause, hostContext.Route, use: use) with { Site = node.Offset });
        }

        private Bound AdmitAndBindHostFunction(SyntaxNode node, HostResolutionResult res, HostInvokerLease lease, int at, bool isPropertyGet)
        {
            bool transferred = false;
            try
            {
                FunctionDescriptor desc = res.Descriptor!;
                string name = node.Text!;
                int n = node.Items.Count;

                if (n < desc.MinimumRequiredArguments || (!desc.IsVariadic && n > desc.MaximumArguments))
                {
                    AdmissionCause = SandboxAdmissionCause.BindingTypeFailure;
                    if (hostContext!.Route == HostExpressionRoute.AccessApplicationEval)
                    {
                        throw new BindError(ExpressionFailure.Ace(ExpressionPhase.Bind, 2439, "The expression you entered has a function containing the wrong number of arguments.") with { Site = node.Offset, Subject = name });
                    }
                    throw WrongArity(name, n, node.Offset);
                }

                SandboxAdmissionCause capCause = hostContext!.PolicyPublisher.Current.EvaluateCapability(
                    desc.PolicyCapabilityIdentity,
                    desc.SemanticFamily,
                    hostContext.Route);
                if (capCause != SandboxAdmissionCause.Allowed)
                {
                    AdmissionCause = capCause;
                    throw new BindError(HostInvocation.MapAdmissionDenial(name, capCause, hostContext.Route, use: use) with { Site = node.Offset });
                }

                int depth = 1;
                for (int i = 0; i < n; i++)
                {
                    Bound arg = Bind(node.Items[i], at + i);
                    depth = Math.Max(depth, arg.Depth + i);
                }

                int bfIndex = HostFunctions.Count;
                var bf = new BoundFunction(
                    desc,
                    lease,
                    node.Offset,
                    hostContext.BindingScopeIdentity,
                    hostContext.BindingScopeGeneration,
                    res.RegistryIncarnation,
                    res.BindingGeneration,
                    hostContext.PolicyPublisher.Current.PolicyGeneration);
                HostFunctions.Add(bf);
                transferred = true;

                if (desc.PortabilityRequirement.MakesNonPortable)
                {
                    PortabilityDependencies.Add(desc.PortabilityRequirement with
                    {
                        Origin = PortabilityOrigin.HostCall(name, node.Offset),
                    });
                }

                if (name.Equals("Eval", StringComparison.OrdinalIgnoreCase)
                    && (n != 1 || node.Items[0] is not { Kind: SyntaxKind.Literal, Literal: LiteralKind.Text }))
                {
                    PortabilityDependencies.Add(PortabilityDependency.UnresolvedDynamic(
                        PortabilityOrigin.DynamicEval(name, node.Offset),
                        "Dynamic Eval argument cannot be statically resolved.",
                        desc.ProviderIdentity));
                }

                Program.Add(new Instruction(Op.HostCall, n, bfIndex, Flag: isPropertyGet));
                return new Bound(StaticType.Unknown, OperandContract.FunctionResult, depth);
            }
            finally
            {
                if (!transferred)
                {
                    lease.Dispose();
                }
            }
        }

        private Bound BindIIf(SyntaxNode node, int at)
        {
            int n = node.Items.Count;
            if (n is < 2 or > 3)
            {
                throw WrongArity(node.Text!, n, node.Offset);
            }
            if (_iifDepth == 0)
            {
                int maxNested = MaxIIfDepth(node);
                // evidence/r-q114-engine-edges/expr-nesting-and-getstring-accdb (97bcd163cb.a1 calls 8..45):
                // SQL Query IIf nesting succeeds up to depth 14 and fails ACE 3075 ("Expression too complex") at depth >= 15.
                // Non-Query and CalculatedColumn contexts remain capped at the prior recorded depth 10.
                bool allowQueryIIf14 = Query && !calculatedColumn;
                if (allowQueryIIf14)
                {
                    if (maxNested >= 15)
                    {
                        throw TooComplex(node.Text!, node.Offset, "NotModelled.IIfNestingDepth", $"IIf nested {maxNested} deep in a criteria");
                    }
                }
                else
                {
                    if (maxNested >= 20)
                    {
                        throw TooComplex(node.Text!, node.Offset, "NotModelled.IIfNestingDepth", $"IIf nested {maxNested} deep in a criteria");
                    }
                    if (maxNested > 10)
                    {
                        throw Open("NotModelled.IIfNestingDepth", $"IIf nested {maxNested} deep (10 succeeds in criteria/non-query; 14 succeeds and 15 fails 3075 in SQL Query per r-q114 97bcd163cb.a1)");
                    }
                }
            }
            _iifDepth++;
            try
            {
                Bound cond = Bind(node.Items[0], at);
                int jumpFalseAt = Program.Count;
                Program.Add(default);
                Bound trueBranch = Bind(node.Items[1], at);
                int jumpEndAt = Program.Count;
                Program.Add(default);
                int falseStart = Program.Count;
                Program[jumpFalseAt] = new Instruction(Op.JumpIfFalse, falseStart, Descriptor(ScalarOperation.CDbl, node.Offset, 1, cond.Contract, default));
                int falseDepth;
                if (n == 3)
                {
                    falseDepth = Bind(node.Items[2], at).Depth;
                }
                else if ((Query || use is ExpressionUse.Find or ExpressionUse.DefaultValue or ExpressionUse.ValidationRule) && !calculatedColumn)
                {
                    // evidence/r-q93-ready-gate/expr-financial-math-bitexact-and-notmodelled-accdb (b4ce3ced09.a1 calls 154..157, 173..175) &
                    // evidence/r-q95-ready-gate/calcvba-shared-values-format-coercion-and-errors-accdb (bf094a5daa.a1 calls 122..152):
                    // 2-argument IIf(False, x) and IIf(Null, x) return VT_NULL in SQL Query, Find criteria, DefaultValue, and ValidationRule.
                    Program.Add(new Instruction(Op.LoadConstant, Constants.Count, 0));
                    Constants.Add(ScalarLiterals.Null);
                    falseDepth = 1;
                }
                else
                {
                    Program.Add(new Instruction(Op.IIfMissingFalse, 0, 0));
                    falseDepth = 1;
                }
                Program[jumpEndAt] = new Instruction(Op.Jump, Program.Count, 0);
                return new Bound(StaticType.Unknown, OperandContract.FunctionResult, Math.Max(cond.Depth, Math.Max(trueBranch.Depth, falseDepth)));
            }
            finally
            {
                _iifDepth--;
            }
        }

        private static int MaxIIfDepth(SyntaxNode? node)
        {
            if (node is null)
            {
                return 0;
            }
            int child = Math.Max(MaxIIfDepth(node.Left), MaxIIfDepth(node.Right));
            for (int i = 0; i < node.Items.Count; i++)
            {
                child = Math.Max(child, MaxIIfDepth(node.Items[i]));
            }
            return node.Kind == SyntaxKind.Call && node.Text!.Equals("IIf", StringComparison.OrdinalIgnoreCase)
                ? 1 + child
                : child;
        }

        private Bound BindExpressionFunction(ExprFunction fn, SyntaxNode node, FunctionInventory.Entry entry, int at)
        {
            int n = node.Items.Count;
            switch (fn)
            {
                case ExprFunction.Switch:
                    if (n == 0)
                    {
                        // r-expr-1/e-conditional-selection: Switch() fails 5 (Invalid procedure call) at evaluation.
                        Program.Add(new Instruction(Op.CallFunction, 0, 0, Function: fn));
                        return new Bound(entry.Type, OperandContract.FunctionResult, 1);
                    }
                    if ((n & 1) != 0)
                    {
                        throw WrongArity(node.Text!, n, node.Offset);
                    }
                    // evidence/r-q114-engine-edges/expr-nesting-and-getstring-accdb (97bcd163cb.a1 calls 82..105):
                    // SQL Query Switch admits up to 14 pairs (28 args) and fails ACE 3075 ("Expression too complex")
                    // at >= 15 pairs (>= 30 args); non-Query contexts stay capped at 6 args (3 pairs).
                    bool allowExpandedSwitch = Query && !calculatedColumn;
                    if (allowExpandedSwitch)
                    {
                        if (n >= 30)
                        {
                            throw TooComplex(node.Text!, node.Offset, "NotModelled.SwitchArityLimit", $"Switch with {n} arguments in a criteria");
                        }
                    }
                    else
                    {
                        if (n >= 40)
                        {
                            throw TooComplex(node.Text!, node.Offset, "NotModelled.SwitchArityLimit", $"Switch with {n} arguments in a criteria");
                        }
                        if (n > 6)
                        {
                            throw Open("NotModelled.SwitchArityLimit", $"Switch with {n} arguments in criteria (up to 6 succeeds in r-expr-1b/cond-switch-choose-forms)");
                        }
                    }
                    break;
                case ExprFunction.Choose:
                    if (n < 2)
                    {
                        throw WrongArity(node.Text!, n, node.Offset);
                    }
                    // evidence/r-q114-engine-edges/expr-nesting-and-getstring-accdb (97bcd163cb.a1 calls 68..81, 106..111):
                    // SQL Query Choose admits up to 28 choices (29 args) and fails ACE 3075 ("Expression too complex")
                    // at >= 29 choices (>= 30 args); non-Query contexts stay capped at 21 args.
                    bool allowExpandedChoose = Query && !calculatedColumn;
                    if (allowExpandedChoose)
                    {
                        if (n >= 30)
                        {
                            throw TooComplex(node.Text!, node.Offset, "NotModelled.ChooseArityLimit", $"Choose with {n} arguments in a criteria");
                        }
                    }
                    else
                    {
                        if (n >= 101)
                        {
                            throw TooComplex(node.Text!, node.Offset, "NotModelled.ChooseArityLimit", $"Choose with {n} arguments in a criteria");
                        }
                        if (n > 21)
                        {
                            throw Open("NotModelled.ChooseArityLimit", $"Choose with {n} arguments (up to 21 succeeds in criteria/non-query; 29 succeeds and 30 fails 3075 in SQL Query per r-q114 97bcd163cb.a1)");
                        }
                    }
                    break;
                case ExprFunction.InStr or ExprFunction.InStrB or ExprFunction.InStrRev:
                    if (n is < 2 or > 4)
                    {
                        throw WrongArity(node.Text!, n, node.Offset);
                    }
                    break;
                case ExprFunction.StrComp or ExprFunction.MidDollar or ExprFunction.MidB:
                    if (n is < 2 or > 3)
                    {
                        throw WrongArity(node.Text!, n, node.Offset);
                    }
                    break;
                case ExprFunction.String or ExprFunction.StringDollar or ExprFunction.LeftDollar or ExprFunction.RightDollar or ExprFunction.LeftB or ExprFunction.RightB:
                    if (n != 2)
                    {
                        throw WrongArity(node.Text!, n, node.Offset);
                    }
                    break;
                case ExprFunction.Replace:
                    if (n is < 3 or > 6)
                    {
                        throw WrongArity(node.Text!, n, node.Offset);
                    }
                    break;
                case ExprFunction.Format or ExprFunction.FormatDollar:
                    if (n is < 1 or > 4)
                    {
                        throw WrongArity(node.Text!, n, node.Offset);
                    }
                    break;
                case ExprFunction.FormatNumber or ExprFunction.FormatCurrency or ExprFunction.FormatPercent:
                    if (n is < 1 or > 5)
                    {
                        throw WrongArity(node.Text!, n, node.Offset);
                    }
                    break;
                case ExprFunction.FormatDateTime or ExprFunction.Weekday or ExprFunction.MonthName:
                    if (n is < 1 or > 2)
                    {
                        throw WrongArity(node.Text!, n, node.Offset);
                    }
                    break;
                case ExprFunction.WeekdayName:
                    if (n is < 1 or > 3)
                    {
                        throw WrongArity(node.Text!, n, node.Offset);
                    }
                    break;
                case ExprFunction.DateAdd or ExprFunction.TimeSerial or ExprFunction.RGB:
                    if (n != 3)
                    {
                        throw WrongArity(node.Text!, n, node.Offset);
                    }
                    break;
                case ExprFunction.DateDiff:
                    if (n is < 3 or > 5)
                    {
                        throw WrongArity(node.Text!, n, node.Offset);
                    }
                    break;
                case ExprFunction.DatePart:
                    if (n is < 2 or > 4)
                    {
                        throw WrongArity(node.Text!, n, node.Offset);
                    }
                    break;
                case ExprFunction.StrConv:
                    if (n is < 2 or > 3)
                    {
                        throw WrongArity(node.Text!, n, node.Offset);
                    }
                    break;
                case ExprFunction.IMEStatus or ExprFunction.GenGUID
                    or ExprFunction.Date or ExprFunction.Now or ExprFunction.Time or ExprFunction.Timer:
                    if (n != 0)
                    {
                        throw WrongArity(node.Text!, n, node.Offset);
                    }
                    break;
                case ExprFunction.Rnd:
                    if (n > 1)
                    {
                        throw WrongArity(node.Text!, n, node.Offset);
                    }
                    break;
                case ExprFunction.PPmt or ExprFunction.IPmt or ExprFunction.Rate:
                    // r-def-expr-sql/expr-financial-ppmt-ipmt-pmt, r-expr-1/inv-number-conversion-financial: >6 fails 3075 at bind.
                    if (n > 6)
                    {
                        throw WrongArity(node.Text!, n, node.Offset);
                    }
                    break;
                case ExprFunction.Pmt or ExprFunction.FV or ExprFunction.PV or ExprFunction.NPer or ExprFunction.DDB:
                    if (n > 5)
                    {
                        throw WrongArity(node.Text!, n, node.Offset);
                    }
                    break;
                case ExprFunction.SLN:
                    if (n > 3)
                    {
                        throw WrongArity(node.Text!, n, node.Offset);
                    }
                    break;
                case ExprFunction.SYD:
                    if (n > 4)
                    {
                        throw WrongArity(node.Text!, n, node.Offset);
                    }
                    break;
                case ExprFunction.Partition:
                    if (n != 4)
                    {
                        throw WrongArity(node.Text!, n, node.Offset);
                    }
                    break;
                default:
                    if (n != 1)
                    {
                        throw WrongArity(node.Text!, n, node.Offset);
                    }
                    break;
            }
            var contracts = new OperandContract[Math.Max(n, 2)];
            int depth = 1;
            for (int i = 0; i < n; i++)
            {
                // evidence/r-q111-ready-gate/allocator-lval-replace-and-txn-rollback-pages-accdb-mdb (f242ae3412.a1 calls 11, 38, 66, 122 ACCDB & 204 MDB):
                // LenB(B) over a bare LONGBINARY (NativeTypes.Ole) column is admitted in SQL queries; fixed BINARY(n) stays refused.
                bool allowArgBinary = fn == ExprFunction.LenB && i == 0 && Query && !calculatedColumn && HasFieldTypeCode(node.Items[0], NativeTypes.Ole);
                Bound arg = Bind(node.Items[i], at + i, allowBinary: allowArgBinary);
                contracts[i] = arg.Contract;
                depth = Math.Max(depth, arg.Depth + i);
            }
            int first = Descriptors.Count;
            switch (fn)
            {
                case ExprFunction.InStr or ExprFunction.InStrB:
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, n >= 3 ? contracts[0] : default, default);
                    Descriptor(ScalarOperation.CStr, node.Offset, 1, contracts[n >= 3 ? 1 : 0], default);
                    Descriptor(ScalarOperation.CStr, node.Offset, 1, contracts[n >= 3 ? 2 : 1], default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, n == 4 ? contracts[3] : default, default);
                    break;
                case ExprFunction.InStrRev:
                    Descriptor(ScalarOperation.CStr, node.Offset, 1, contracts[0], default);
                    Descriptor(ScalarOperation.CStr, node.Offset, 1, contracts[1], default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, n >= 3 ? contracts[2] : default, default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, n == 4 ? contracts[3] : default, default);
                    break;
                case ExprFunction.StrComp:
                    Descriptor(ScalarOperation.CStr, node.Offset, 1, contracts[0], default);
                    Descriptor(ScalarOperation.CStr, node.Offset, 1, contracts[1], default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, n == 3 ? contracts[2] : default, default);
                    break;
                case ExprFunction.Switch:
                    for (int i = 0; i < n; i += 2)
                    {
                        Descriptor(ScalarOperation.CBool, node.Offset, 1, contracts[i], default);
                    }
                    break;
                case ExprFunction.Choose:
                    Descriptor(ScalarOperation.CDbl, node.Offset, 1, contracts[0], default);
                    break;
                case ExprFunction.String or ExprFunction.StringDollar:
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, contracts[0], default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, contracts[1], default);
                    break;
                case ExprFunction.VarType or ExprFunction.TypeName:
                    break;
                case ExprFunction.Space or ExprFunction.SpaceDollar or ExprFunction.ChrW or ExprFunction.ChrWDollar or ExprFunction.ChrDollar:
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, contracts[0], default);
                    break;
                case ExprFunction.Trim or ExprFunction.TrimDollar or ExprFunction.LTrim or ExprFunction.LTrimDollar or ExprFunction.RTrim or ExprFunction.RTrimDollar
                    or ExprFunction.Asc or ExprFunction.AscW or ExprFunction.LCase or ExprFunction.LCaseDollar or ExprFunction.LenB or ExprFunction.StrReverse:
                    Descriptor(ScalarOperation.CStr, node.Offset, 1, contracts[0], default);
                    break;
                case ExprFunction.Sqr or ExprFunction.Exp or ExprFunction.Log or ExprFunction.Sin or ExprFunction.Cos or ExprFunction.Tan or ExprFunction.Atn
                    or ExprFunction.Hex or ExprFunction.HexDollar or ExprFunction.Oct or ExprFunction.OctDollar or ExprFunction.IsNumeric:
                    Descriptor(ScalarOperation.CDbl, node.Offset, 1, contracts[0], default);
                    break;
                case ExprFunction.IsDate:
                    Descriptor(ScalarOperation.CDbl, node.Offset, 1, contracts[0], default);
                    Descriptor(ScalarOperation.CDate, node.Offset, 1, contracts[0], default);
                    break;
                case ExprFunction.CVDate:
                    Descriptor(ScalarOperation.CDate, node.Offset, 1, contracts[0], default);
                    break;
                case ExprFunction.LeftDollar:
                    Descriptor(ScalarOperation.Left, node.Offset, 2, contracts[0], contracts[1]);
                    break;
                case ExprFunction.RightDollar:
                    Descriptor(ScalarOperation.Right, node.Offset, 2, contracts[0], contracts[1]);
                    break;
                case ExprFunction.MidDollar:
                    Descriptor(ScalarOperation.Mid, node.Offset, n, contracts[0], contracts[1]);
                    break;
                case ExprFunction.UCaseDollar:
                    Descriptor(ScalarOperation.UCase, node.Offset, 1, contracts[0], default);
                    break;
                case ExprFunction.LeftB or ExprFunction.RightB:
                    Descriptor(ScalarOperation.CStr, node.Offset, 1, contracts[0], default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, contracts[1], default);
                    break;
                case ExprFunction.MidB:
                    Descriptor(ScalarOperation.CStr, node.Offset, 1, contracts[0], default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, contracts[1], default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, n == 3 ? contracts[2] : default, default);
                    break;
                case ExprFunction.Replace:
                    Descriptor(ScalarOperation.CStr, node.Offset, 1, contracts[0], default);
                    Descriptor(ScalarOperation.CStr, node.Offset, 1, contracts[1], default);
                    Descriptor(ScalarOperation.CStr, node.Offset, 1, contracts[2], default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, n >= 4 ? contracts[3] : default, default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, n >= 5 ? contracts[4] : default, default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, n == 6 ? contracts[5] : default, default);
                    break;
                case ExprFunction.Format or ExprFunction.FormatDollar:
                    Descriptor(ScalarOperation.CStr, node.Offset, 1, n >= 2 ? contracts[1] : default, default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, n >= 3 ? contracts[2] : default, default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, n == 4 ? contracts[3] : default, default);
                    break;
                case ExprFunction.FormatNumber or ExprFunction.FormatCurrency or ExprFunction.FormatPercent:
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, n >= 2 ? contracts[1] : default, default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, n >= 3 ? contracts[2] : default, default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, n >= 4 ? contracts[3] : default, default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, n == 5 ? contracts[4] : default, default);
                    break;
                case ExprFunction.FormatDateTime:
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, n == 2 ? contracts[1] : default, default);
                    break;
                case ExprFunction.DateAdd:
                    Descriptor(ScalarOperation.CStr, node.Offset, 1, contracts[0], default);
                    Descriptor(ScalarOperation.CDbl, node.Offset, 1, contracts[1], default);
                    Descriptor(ScalarOperation.CDate, node.Offset, 1, contracts[2], default);
                    break;
                case ExprFunction.DateDiff:
                    Descriptor(ScalarOperation.CStr, node.Offset, 1, contracts[0], default);
                    Descriptor(ScalarOperation.CDate, node.Items[1].Offset, 1, contracts[1], default);
                    Descriptor(ScalarOperation.CDate, node.Items[2].Offset, 1, contracts[2], default);
                    Descriptor(ScalarOperation.CLng, n >= 4 ? node.Items[3].Offset : node.Offset, 1, n >= 4 ? contracts[3] : default, default);
                    Descriptor(ScalarOperation.CLng, n == 5 ? node.Items[4].Offset : node.Offset, 1, n == 5 ? contracts[4] : default, default);
                    break;
                case ExprFunction.DatePart:
                    Descriptor(ScalarOperation.CStr, node.Offset, 1, contracts[0], default);
                    Descriptor(ScalarOperation.CDate, node.Offset, 1, contracts[1], default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, n >= 3 ? contracts[2] : default, default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, n == 4 ? contracts[3] : default, default);
                    break;
                case ExprFunction.Weekday:
                    Descriptor(ScalarOperation.CDate, node.Offset, 1, contracts[0], default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, n == 2 ? contracts[1] : default, default);
                    break;
                case ExprFunction.WeekdayName:
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, contracts[0], default);
                    Descriptor(ScalarOperation.CBool, node.Offset, 1, n >= 2 ? contracts[1] : default, default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, n == 3 ? contracts[2] : default, default);
                    break;
                case ExprFunction.MonthName:
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, contracts[0], default);
                    Descriptor(ScalarOperation.CBool, node.Offset, 1, n == 2 ? contracts[1] : default, default);
                    break;
                case ExprFunction.Year or ExprFunction.Month or ExprFunction.Day or ExprFunction.Hour or ExprFunction.Minute or ExprFunction.Second:
                    Descriptor(ScalarOperation.CDate, node.Offset, 1, contracts[0], default);
                    break;
                case ExprFunction.DateValue or ExprFunction.TimeValue or ExprFunction.AscB:
                    Descriptor(ScalarOperation.CStr, node.Offset, 1, contracts[0], default);
                    break;
                case ExprFunction.TimeSerial:
                    Descriptor(ScalarOperation.CInt, node.Offset, 1, contracts[0], default);
                    Descriptor(ScalarOperation.CInt, node.Offset, 1, contracts[1], default);
                    Descriptor(ScalarOperation.CInt, node.Offset, 1, contracts[2], default);
                    break;
                case ExprFunction.Rnd:
                    Descriptor(ScalarOperation.CSng, node.Offset, 1, n == 1 ? contracts[0] : default, default);
                    break;
                case ExprFunction.StrConv:
                    Descriptor(ScalarOperation.CStr, node.Offset, 1, contracts[0], default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, contracts[1], default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, n == 3 ? contracts[2] : default, default);
                    break;
                case ExprFunction.Str or ExprFunction.StrDollar:
                    Descriptor(ScalarOperation.CDbl, node.Offset, 1, contracts[0], default);
                    break;
                case ExprFunction.PPmt or ExprFunction.IPmt or ExprFunction.Pmt
                    or ExprFunction.FV or ExprFunction.PV or ExprFunction.NPer or ExprFunction.Rate
                    or ExprFunction.DDB or ExprFunction.SLN or ExprFunction.SYD:
                    for (int i = 0; i < n; i++)
                    {
                        Descriptor(ScalarOperation.CDbl, node.Offset, 1, contracts[i], default);
                    }
                    break;
                case ExprFunction.Partition:
                    Descriptor(ScalarOperation.CDbl, node.Offset, 1, contracts[0], default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, contracts[1], default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, contracts[2], default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, contracts[3], default);
                    break;
                case ExprFunction.RGB:
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, contracts[0], default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, contracts[1], default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, contracts[2], default);
                    break;
                case ExprFunction.QBColor:
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, contracts[0], default);
                    break;
                case ExprFunction.IMEStatus
                    or ExprFunction.IsMissing or ExprFunction.IsObject
                    or ExprFunction.Date or ExprFunction.Now or ExprFunction.Time or ExprFunction.Timer:
                    break;
            }
            Program.Add(new Instruction(Op.CallFunction, n, first, Function: fn));
            OperandContract resultContract = fn is ExprFunction.IsNumeric or ExprFunction.IsDate or ExprFunction.IsMissing or ExprFunction.IsObject
                ? OperandContract.BooleanFunctionResult
                : OperandContract.FunctionResult;
            return new Bound(entry.Type, resultContract, depth);
        }

        private bool IsIndexedText(ColumnBinding field) => field.Column.TypeCode is NativeTypes.Text or NativeTypes.Memo && schema.LeadsIndex(field);

        /// <summary>The field a name resolves to, without raising its failure (the indexed-Text checks only look).</summary>
        private bool IsSnapshotTextSubject(SyntaxNode subject)
        {
            if (subject.Kind != SyntaxKind.Name || subject.Text is null)
            {
                return false;
            }
            if (schema.Substitute(subject) is { } slot)
            {
                return slot.Declared == VarType.Bstr && !slot.IsExtendedDateTime;
            }
            return schema.Resolve(subject, out _) is { } col
                && col.Column.TypeCode is NativeTypes.Text or NativeTypes.Memo;
        }

        private ColumnBinding? Indexed(SyntaxNode name) => schema.Substitute(name) is null ? schema.Resolve(name.Text!, out _) : null;

        private Bound FalseBooleanLiteral()
        {
            Program.Add(new Instruction(Op.LoadConstant, Constants.Count, 0));
            Constants.Add(ScalarLiterals.Boolean(false));
            return new Bound(StaticType.Boolean, OperandContract.BooleanLiteral, 1);
        }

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