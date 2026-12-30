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
/// The names an expression may use, with the facts its binding needs (II-10 §2 BoundName.Field). The table form serves a
/// Find criteria; the SQL binder derives its scope of several sources, aliases and group slots from it.
/// </summary>
public partial class ExpressionSchema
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
}
