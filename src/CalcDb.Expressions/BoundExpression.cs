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
/// its operand origin, and optional explicit <see cref="SlotArenaKind"/> + <paramref name="ArenaIndex"/> (C-8).
/// </summary>
public readonly record struct SlotBinding(
    int Slot,
    VarType Declared,
    StaticType Type,
    OperandOrigin Origin = OperandOrigin.Field,
    bool IsExtendedDateTime = false,
    bool IsGuid = false,
    bool AllowBareBinary = false,
    bool IsDeclaredParameter = false,
    bool AllowBareGuid = false,
    bool IsOuterCorrelated = false,
    SlotArenaKind Arena = SlotArenaKind.LegacySlot,
    int ArenaIndex = -1);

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
/// Legacy forwarding wrapper pairing an immutable <see cref="ExpressionProgram"/> with a dedicated
/// <see cref="ExpressionEvaluator"/> (TEMPORARY_W14B_SHIM; C-8, II-10 §§1–5, D-EXPR-1). New code should compile an
/// <see cref="ExpressionProgram"/> once and create per-execution <see cref="ExpressionEvaluator"/> instances via
/// <see cref="ExpressionProgram.CreateEvaluator"/>.
/// </summary>
public sealed class BoundExpression : IDisposable
{
    private const string LegacyShimMessage = "TEMPORARY_W14B_SHIM: migrate CalcDb.Com.* and delete on Windows integration";

    private readonly ExpressionEvaluator _evaluator;
    private readonly bool _ownsProgramHostFunctions;

    /// <summary>Wraps an immutable <see cref="ExpressionProgram"/> with a fresh <see cref="ExpressionEvaluator"/>.</summary>
    public BoundExpression(ExpressionProgram program)
        : this(program, ownsProgramHostFunctions: false)
    {
    }

    private BoundExpression(ExpressionProgram program, bool ownsProgramHostFunctions)
    {
        ArgumentNullException.ThrowIfNull(program);
        Program = program;
        _evaluator = program.CreateEvaluator();
        _ownsProgramHostFunctions = ownsProgramHostFunctions;
    }

    /// <summary>
    /// The immutable compiled program underlying this wrapper. When this wrapper was created via the legacy
    /// <c>BoundExpression.Bind</c>/<c>Compile</c> shims with bound host functions, <see cref="Dispose"/> releases those
    /// host leases on this program; callers sharing a program across evaluators should compile
    /// <see cref="ExpressionProgram"/> directly and call <see cref="ExpressionProgram.ReleaseHostFunctions"/> at plan teardown.
    /// </summary>
    public ExpressionProgram Program { get; }

    /// <summary>Overrides the local wall clock used by <c>Date()</c>, <c>Now()</c>, <c>Time()</c>, and <c>Timer()</c> on the current async flow.</summary>
    public static IDisposable PushClock(Func<DateTime> localNow) => ExpressionProgram.PushClock(localNow);

    [Obsolete(LegacyShimMessage)]
    public static BoundExpression? Bind(ExpressionSyntax syntax, ExpressionSchema schema, ExpressionContext context, out ExpressionFailure? failure) =>
        WrapOwned(ExpressionProgram.Bind(syntax, schema, context, out failure));

    [Obsolete(LegacyShimMessage)]
    public static BoundExpression? Bind(
        ExpressionSyntax syntax,
        ExpressionSchema schema,
        ExpressionContext context,
        ExpressionHostContext? hostContext,
        out ExpressionFailure? failure) =>
        WrapOwned(ExpressionProgram.Bind(syntax, schema, context, hostContext, out failure));

    [Obsolete(LegacyShimMessage)]
    public static BoundExpression? Bind(
        ExpressionSyntax syntax,
        ExpressionSchema schema,
        ExpressionContext context,
        ExpressionHostContext? hostContext,
        out ExpressionFailure? failure,
        out SandboxAdmissionCause admissionCause) =>
        WrapOwned(ExpressionProgram.Bind(syntax, schema, context, hostContext, out failure, out admissionCause));

    [Obsolete(LegacyShimMessage)]
    public static BoundExpression? Bind(SyntaxNode root, ExpressionSchema schema, ExpressionContext context, out ExpressionFailure? failure) =>
        WrapOwned(ExpressionProgram.Bind(root, schema, context, out failure));

    [Obsolete(LegacyShimMessage)]
    public static BoundExpression? Bind(SyntaxNode root, ExpressionSchema schema, ExpressionContext context, bool allowBareBinary, out ExpressionFailure? failure, bool allowBareGuid = false, bool allowBareComplex = false) =>
        WrapOwned(ExpressionProgram.Bind(root, schema, context, allowBareBinary, out failure, allowBareGuid, allowBareComplex));

    [Obsolete(LegacyShimMessage)]
    public static BoundExpression? Bind(
        SyntaxNode root,
        ExpressionSchema schema,
        ExpressionContext context,
        ExpressionHostContext? hostContext,
        out ExpressionFailure? failure,
        bool allowBareBinary = false,
        bool allowBareGuid = false,
        bool allowBareComplex = false) =>
        WrapOwned(ExpressionProgram.Bind(root, schema, context, hostContext, out failure, allowBareBinary, allowBareGuid, allowBareComplex));

    [Obsolete(LegacyShimMessage)]
    public static BoundExpression? Compile(ReadOnlySpan<char> source, ExpressionSchema schema, ExpressionContext context, out ExpressionFailure? failure) =>
        WrapOwned(ExpressionProgram.Compile(source, schema, context, out failure));

    [Obsolete(LegacyShimMessage)]
    public static BoundExpression? Compile(
        ReadOnlySpan<char> source,
        ExpressionSchema schema,
        ExpressionContext context,
        ExpressionHostContext? hostContext,
        out ExpressionFailure? failure) =>
        WrapOwned(ExpressionProgram.Compile(source, schema, context, hostContext, out failure));

    [Obsolete(LegacyShimMessage)]
    public static BoundExpression? Compile(
        ReadOnlySpan<char> source,
        ExpressionSchema schema,
        ExpressionContext context,
        ExpressionHostContext? hostContext,
        out ExpressionFailure? failure,
        out SandboxAdmissionCause admissionCause) =>
        WrapOwned(ExpressionProgram.Compile(source, schema, context, hostContext, out failure, out admissionCause));

    [Obsolete(LegacyShimMessage)]
    internal static BoundExpression? CompileCalculated(ReadOnlySpan<char> source, ExpressionSchema schema, ExpressionContext context, out ExpressionFailure? failure) =>
        WrapOwned(ExpressionProgram.CompileCalculated(source, schema, context, out failure));

    private static BoundExpression? WrapOwned(ExpressionProgram? program) =>
        program is null ? null : new BoundExpression(program, ownsProgramHostFunctions: true);

    public ExpressionContext Context => Program.Context;

    public ExpressionHostContext? HostContext => Program.HostContext;

    public PortabilityRequirements Portability => Program.Portability;

    public IReadOnlyList<BoundFunction> BoundHostFunctions => Program.BoundHostFunctions;

    public HostInvocationOutcome? LastHostOutcome => _evaluator.LastHostOutcome;

    public SandboxAdmissionCause LastAdmissionCause => _evaluator.LastAdmissionCause;

    public StaticType Type => Program.Type;

    public bool IsConstant => Program.IsConstant;

    public bool UsesSlots => Program.UsesSlots;

    public bool UsesSubqueries => Program.UsesSubqueries;

    public bool UsesDomainFunctions => Program.UsesDomainFunctions;

    public bool HasVolatileOrHostCall => Program.HasVolatileOrHostCall;

    public bool TryGetSimpleFieldOuterEquality(
        int outerSlotMin,
        int outerSlotMaxExclusive,
        out ColumnBinding field,
        out int outerSlotIndex,
        out bool slotDeclaredIntegral) =>
        Program.TryGetSimpleFieldOuterEquality(outerSlotMin, outerSlotMaxExclusive, out field, out outerSlotIndex, out slotDeclaredIntegral);

    public bool TryGetSimpleFieldConstantOrParamEquality(
        int paramSlotMin,
        int paramSlotMaxExclusive,
        out ColumnBinding field,
        out NativeVariant constantValue,
        out int paramSlotIndex,
        out bool isConstant,
        out bool rhsDeclaredIntegral) =>
        Program.TryGetSimpleFieldConstantOrParamEquality(paramSlotMin, paramSlotMaxExclusive, out field, out constantValue, out paramSlotIndex, out isConstant, out rhsDeclaredIntegral);

    public ColumnBinding? BareField => Program.BareField;

    public int? BareSlot => Program.BareSlot;

    public bool UsesSlotInRange(int minInclusive, int maxExclusive) => Program.UsesSlotInRange(minInclusive, maxExclusive);

    public int? BareSubquery => Program.BareSubquery;

    public IReadOnlyList<ColumnBinding> Fields => Program.Fields;

    public NativeVariant Value => _evaluator.Value;

    public ColumnSemanticFlags ValueFlags => _evaluator.ValueFlags;

    public bool ValueIsGuid => _evaluator.ValueIsGuid;

    public bool ValueIsExtendedDateTime => _evaluator.ValueIsExtendedDateTime;

    public ExpressionFailure? LastFailure => _evaluator.LastFailure;

    public bool LastFailureWasStoredBooleanComparison => _evaluator.LastFailureWasStoredBooleanComparison;

    public bool LastFailureWasStoredTypedComparison => _evaluator.LastFailureWasStoredTypedComparison;

    public bool LastFailureWasBetweenTypeMismatch => _evaluator.LastFailureWasBetweenTypeMismatch;

    public bool LastFailureWasExtendedDateTimeComparison => _evaluator.LastFailureWasExtendedDateTimeComparison;

    public bool LastFailureWasSubqueryOrDomain => _evaluator.LastFailureWasSubqueryOrDomain;

    public RowTest Test(IRecordCursor cursor) => _evaluator.Test(cursor);

    public RowTest Test(IExpressionRow row) => _evaluator.Test(row);

    public bool Evaluate(IExpressionRow row) => _evaluator.Evaluate(row);

    public bool Evaluate(IExpressionRow row, ExpressionContext context) => _evaluator.Evaluate(row, context);

    public bool Evaluate(IExpressionRow row, long explicitInputOccurrence) => _evaluator.Evaluate(row, explicitInputOccurrence);

    public bool EvaluateCell(IExpressionRow row, out EvalCell cell, out ExpressionFailure? failure) =>
        _evaluator.EvaluateCell(row, out cell, out failure);

    public void Dispose()
    {
        Exception? firstException = null;
        try
        {
            _evaluator.Dispose();
        }
        catch (Exception ex)
        {
            firstException = ex;
        }
        if (_ownsProgramHostFunctions)
        {
            Exception? hostEx = Program.ReleaseHostFunctions();
            firstException ??= hostEx;
        }
        if (firstException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(firstException);
        }
    }
}
