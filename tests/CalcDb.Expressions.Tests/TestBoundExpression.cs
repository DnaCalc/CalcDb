using System.Runtime.ExceptionServices;

using CalcDb.Expressions.Host;
using CalcDb.Isam;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Expressions.Tests;

/// <summary>
/// Test-only convenience wrapper pairing an immutable <see cref="ExpressionProgram"/> with a dedicated
/// <see cref="ExpressionEvaluator"/> so unit tests can bind, evaluate, and release host leases in one <c>using</c> scope.
/// </summary>
internal sealed class BoundExpression : IDisposable
{
    private readonly ExpressionEvaluator _evaluator;
    private readonly bool _ownsProgramHostFunctions;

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

    public ExpressionProgram Program { get; }

    public static IDisposable PushClock(Func<DateTime> localNow) => ExpressionProgram.PushClock(localNow);

    public static BoundExpression? Bind(ExpressionSyntax syntax, ExpressionSchema schema, ExpressionContext context, out ExpressionFailure? failure) =>
        WrapOwned(ExpressionProgram.Bind(syntax, schema, context, out failure));

    public static BoundExpression? Bind(
        ExpressionSyntax syntax,
        ExpressionSchema schema,
        ExpressionContext context,
        ExpressionHostContext? hostContext,
        out ExpressionFailure? failure) =>
        WrapOwned(ExpressionProgram.Bind(syntax, schema, context, hostContext, out failure));

    public static BoundExpression? Bind(
        ExpressionSyntax syntax,
        ExpressionSchema schema,
        ExpressionContext context,
        ExpressionHostContext? hostContext,
        out ExpressionFailure? failure,
        out SandboxAdmissionCause admissionCause) =>
        WrapOwned(ExpressionProgram.Bind(syntax, schema, context, hostContext, out failure, out admissionCause));

    public static BoundExpression? Bind(SyntaxNode root, ExpressionSchema schema, ExpressionContext context, out ExpressionFailure? failure) =>
        WrapOwned(ExpressionProgram.Bind(root, schema, context, out failure));

    public static BoundExpression? Bind(SyntaxNode root, ExpressionSchema schema, ExpressionContext context, bool allowBareBinary, out ExpressionFailure? failure, bool allowBareGuid = false, bool allowBareComplex = false) =>
        WrapOwned(ExpressionProgram.Bind(root, schema, context, allowBareBinary, out failure, allowBareGuid, allowBareComplex));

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

    public static BoundExpression? Compile(ReadOnlySpan<char> source, ExpressionSchema schema, ExpressionContext context, out ExpressionFailure? failure) =>
        WrapOwned(ExpressionProgram.Compile(source, schema, context, out failure));

    public static BoundExpression? Compile(
        ReadOnlySpan<char> source,
        ExpressionSchema schema,
        ExpressionContext context,
        ExpressionHostContext? hostContext,
        out ExpressionFailure? failure) =>
        WrapOwned(ExpressionProgram.Compile(source, schema, context, hostContext, out failure));

    public static BoundExpression? Compile(
        ReadOnlySpan<char> source,
        ExpressionSchema schema,
        ExpressionContext context,
        ExpressionHostContext? hostContext,
        out ExpressionFailure? failure,
        out SandboxAdmissionCause admissionCause) =>
        WrapOwned(ExpressionProgram.Compile(source, schema, context, hostContext, out failure, out admissionCause));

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
            ExceptionDispatchInfo.Throw(firstException);
        }
    }
}
