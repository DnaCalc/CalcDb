using System.Runtime.InteropServices;

using CalcDb.Expressions.Host;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;
using CalcDb.Values.Scalar;

using Op = CalcDb.Expressions.ExpressionProgram.Op;
using Instruction = CalcDb.Expressions.ExpressionProgram.Instruction;

namespace CalcDb.Expressions;

/// <summary>
/// Re-entrant, disposable per-execution evaluator bound to an immutable <see cref="ExpressionProgram"/>
/// (Master Plan §5.2, C-8, Perf-8). Owns ALL mutable runtime state (value stack, CSE temps, per-field BSTR scratch,
/// reusable managed byte arena for <c>DATETIME2</c>/Binary filtering, lazily materialized constant BSTRs, dynamic LIKE
/// caches, and failure/host-outcome state). Multiple evaluators created from the same <see cref="ExpressionProgram"/>
/// execute concurrently or re-entrantly with zero shared mutable state.
/// </summary>
public sealed unsafe partial class ExpressionEvaluator : IDisposable
{
    private const int MaxDynamicLikeCacheEntries = 64;

    private readonly Instruction[] _program;
    private readonly ConstantEntry[] _constants;
    private readonly ReadOnlyMemory<byte>[] _byteConstants;
    private readonly LikePattern?[] _patterns;
    private readonly string[] _collationLikePrefixes;
    private readonly ScalarDescriptor[] _descriptors;
    private readonly ColumnBinding[] _fields;
    private readonly BoundFunction[] _hostFunctions;
    private readonly ExpressionHostContext? _hostContext;

    private readonly Slot[] _stack;
    private readonly Slot[] _temps;
    private bool _holdsResult;
    private nint[]? _constantBstrs;
    private readonly nint[] _scratch;
    private readonly int[] _scratchUnits;
    private byte[]? _borrowedBinaryBuf;
    private int _borrowedBinaryPos;
    private Dictionary<string, LikePattern>? _dynamicLikeCache;
    private Dictionary<string, LikePattern>? _dynamicLikeAnsi92Cache;
    private CollationLikePrefix?[]? _compiledCollationLikePrefixes;
    private char[]? _likeSubjectScratch;
    private readonly HostOperationScope? _defaultOperationScope;
    private long _inputOccurrenceCounter;

    /// <summary>The context of the evaluation in progress: <see cref="ExpressionProgram.Context"/>, or its open-time fold.</summary>
    private ExpressionContext _active;

    internal ExpressionEvaluator(ExpressionProgram program)
    {
        ArgumentNullException.ThrowIfNull(program);
        Program = program;
        _program = program.Instructions;
        _constants = program.Constants;
        _byteConstants = program.ByteConstants;
        _patterns = program.Patterns;
        _collationLikePrefixes = program.CollationLikePrefixes;
        _descriptors = program.Descriptors;
        _fields = program.FieldsArray;
        _hostFunctions = program.HostFunctions;
        _hostContext = program.HostContext;

        _stack = new Slot[program.MaxDepth];
        _temps = program.TempCount == 0 ? [] : new Slot[program.TempCount];
        _constantBstrs = program.HasBstrConstants ? new nint[_constants.Length] : null;
        _scratch = _fields.Length == 0 ? [] : new nint[_fields.Length];
        _scratchUnits = _fields.Length == 0 ? [] : new int[_fields.Length];
        _defaultOperationScope = _hostFunctions.Length > 0 && _hostContext?.OperationScope is null
            ? new HostOperationScope()
            : null;
        _active = program.Context;
    }

    ~ExpressionEvaluator() => Dispose(disposing: false);

    /// <summary>The immutable <see cref="ExpressionProgram"/> executed by this evaluator.</summary>
    public ExpressionProgram Program { get; }

    /// <summary>Diagnostic count of unmanaged <c>SAFEARRAY</c> materializations performed by this evaluator (Perf-8).</summary>
    internal long SafeArrayMaterializations { get; private set; }

    /// <summary>Diagnostic count of constant BSTR handles materialized by this evaluator.</summary>
    internal long ConstantBstrMaterializations { get; private set; }

    /// <summary>Diagnostic count of constant BSTR handles freed by this evaluator on disposal.</summary>
    internal long ConstantBstrFrees { get; private set; }

    /// <summary>Detailed host outcome from the most recent host call evaluation, if any.</summary>
    public HostInvocationOutcome? LastHostOutcome { get; private set; }

    /// <summary>Distinct internal admission cause from the most recent host evaluation attempt.</summary>
    public SandboxAdmissionCause LastAdmissionCause { get; private set; }

    /// <summary>
    /// The value of the last successful <see cref="Evaluate(IExpressionRow)"/>, borrowed from the evaluator until its
    /// next evaluation or <see cref="Dispose()"/> (a text read straight from a field lies in the evaluator's scratch).
    /// </summary>
    public NativeVariant Value => _stack[0].Value;

    /// <summary>All five <see cref="ColumnSemanticFlags"/> of the last successful evaluation result (C-8).</summary>
    public ColumnSemanticFlags ValueFlags => _stack[0].SemanticFlags;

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

    [StructLayout(LayoutKind.Auto)]
    private struct Slot
    {
        public NativeVariant Value;
        public bool Owned;

        /// <summary>
        /// True when a VT_I2 value originated from a Boolean-typed expression function (CBool, IsNull, IsEmpty, IsError,
        /// IsNumeric, IsDate) or slot VT_BOOL so inner VarType/TypeName report 11/"Boolean" while DAO projection stays VT_I2.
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

        /// <summary>
        /// True when a <c>VT_ARRAY | VT_UI1</c> payload (<c>DATETIME2</c>, Binary, LongBinary, or <c>0x...</c> literal)
        /// lives in <see cref="_borrowedBinaryBuf"/> at [<see cref="BorrowedBytesOffset"/>, <see cref="BorrowedBytesOffset"/> + <see cref="BorrowedBytesLength"/>)
        /// instead of an unmanaged <c>SAFEARRAY</c> (Perf-8). Materialized only if the slot escapes the VM.
        /// </summary>
        public bool HasBorrowedBytes;
        public int BorrowedBytesOffset;
        public int BorrowedBytesLength;

        /// <summary>Owned resource returned by a host invocation when it holds a BSTR, array, or object.</summary>
        public OwnedVariant? OwnedResource;

        public readonly ColumnSemanticFlags SemanticFlags
        {
            get
            {
                ColumnSemanticFlags flags = ColumnSemanticFlags.None;
                if (StoredFieldTag)
                {
                    flags |= ColumnSemanticFlags.StoredField;
                }
                if (BooleanTag)
                {
                    flags |= ColumnSemanticFlags.Boolean;
                }
                if (GuidTag)
                {
                    flags |= ColumnSemanticFlags.Guid;
                }
                if (ExtendedDateTimeTag)
                {
                    flags |= ColumnSemanticFlags.ExtendedDateTime;
                }
                if (ByteLiteralTag)
                {
                    flags |= ColumnSemanticFlags.ByteLiteral;
                }
                return flags;
            }
        }

        public void SetSemanticFlags(ColumnSemanticFlags flags)
        {
            StoredFieldTag = (flags & ColumnSemanticFlags.StoredField) != 0;
            BooleanTag = (flags & ColumnSemanticFlags.Boolean) != 0;
            GuidTag = (flags & ColumnSemanticFlags.Guid) != 0;
            ExtendedDateTimeTag = (flags & ColumnSemanticFlags.ExtendedDateTime) != 0;
            ByteLiteralTag = (flags & ColumnSemanticFlags.ByteLiteral) != 0;
        }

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
            HasBorrowedBytes = false;
            BorrowedBytesOffset = 0;
            BorrowedBytesLength = 0;
            return copy;
        }
    }

    /// <summary>
    /// Evaluate on the cursor's current row as a predicate (II-10 §9: Boolean operators precede predicate acceptance):
    /// True when the value is -1, False for 0 and Null, Failed with <see cref="LastFailure"/> otherwise.
    /// </summary>
    public RowTest Test(IRecordCursor cursor) => Verdict(Run(cursor, null, Program.Context));

    /// <summary>Evaluate on a SQL row as a predicate (WHERE, HAVING), by the same rule as <see cref="Test(IRecordCursor)"/>.</summary>
    public RowTest Test(IExpressionRow row) => Verdict(Run(null, row, Program.Context));

    /// <summary>Evaluate on a row; the result is <see cref="Value"/> (with <see cref="ValueFlags"/>). False with <see cref="LastFailure"/>.</summary>
    public bool Evaluate(IExpressionRow row) => Evaluate(row, Program.Context);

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
        if (_stack[0].HasBorrowedBytes)
        {
            EnsureMaterialized(ref _stack[0]);
        }
        _holdsResult = true;
        return true;
    }

    /// <summary>Evaluate on a row with an explicit occurrence identity (enables physical-replan non-replay under <see cref="HostOperationScope"/>).</summary>
    public bool Evaluate(IExpressionRow row, long explicitInputOccurrence)
    {
        if (!Run(null, row, Program.Context, explicitInputOccurrence))
        {
            return false;
        }
        if (_stack[0].HasBorrowedBytes)
        {
            EnsureMaterialized(ref _stack[0]);
        }
        _holdsResult = true;
        return true;
    }

    /// <summary>
    /// Evaluate on a row and return the result as an <see cref="EvalCell"/> carrying all five
    /// <see cref="ColumnSemanticFlags"/> (Master Plan §5.2, C-8). The returned value is borrowed from this evaluator
    /// until the next evaluation or <see cref="Dispose()"/>.
    /// </summary>
    public bool EvaluateCell(IExpressionRow row, out EvalCell cell, out ExpressionFailure? failure) =>
        EvaluateCell(row, Program.Context, out cell, out failure);

    /// <summary>
    /// Evaluate on a row under <paramref name="context"/> and return the result as an <see cref="EvalCell"/> carrying
    /// all five <see cref="ColumnSemanticFlags"/> (Master Plan §5.2, C-8).
    /// </summary>
    public bool EvaluateCell(IExpressionRow row, ExpressionContext context, out EvalCell cell, out ExpressionFailure? failure)
    {
        if (!Evaluate(row, context))
        {
            cell = default;
            failure = LastFailure;
            return false;
        }
        cell = new EvalCell(_stack[0].Value, _stack[0].SemanticFlags);
        failure = null;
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
                // GC finalizer thread: never touch managed Slot.OwnedResource or _defaultOperationScope;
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
            nint[]? constantBstrs = Interlocked.Exchange(ref _constantBstrs, null);
            if (constantBstrs is not null)
            {
                for (int i = 0; i < constantBstrs.Length; i++)
                {
                    nint b = constantBstrs[i];
                    if (b != 0)
                    {
                        constantBstrs[i] = 0;
                        Bstrs.Free(b);
                        ConstantBstrFrees++;
                    }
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
