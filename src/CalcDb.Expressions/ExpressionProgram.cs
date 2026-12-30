using System.Runtime.InteropServices;

using CalcDb.Expressions.Host;
using CalcDb.Foundation;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Expressions;

/// <summary>
/// An immutable, managed constant entry in an <see cref="ExpressionProgram"/> (Master Plan §5.2, C-8, II-02 §3, T-INT-36).
/// Pure scalar values (<c>Empty</c>, <c>Null</c>, <c>I2</c>, <c>I4</c>, <c>I8</c>, <c>R4</c>, <c>R8</c>, <c>Cy</c>,
/// <c>Date</c>, <c>Bool</c>, <c>UI1</c>, <c>Decimal</c>, <c>Error</c>) live inline in <see cref="Scalar"/> with zero
/// unmanaged handles; <c>VT_BSTR</c> and byte payloads live in immutable <see cref="Bytes"/> preserving exact raw byte
/// length (including odd-byte BSTRs from <c>ChrB</c>/<c>MidB</c>/<c>LeftB</c>/<c>StrConv</c>, embedded NULs, lone
/// surrogates, and empty vs null BSTR distinction).
/// </summary>
[StructLayout(LayoutKind.Auto)]
public readonly struct ConstantEntry
{
    private ConstantEntry(
        VarType varType,
        NativeVariant scalar,
        ReadOnlyMemory<byte> bytes,
        bool isNullBstr,
        ColumnSemanticFlags flags)
    {
        VarType = varType;
        Scalar = scalar;
        Bytes = bytes;
        IsNullBstr = isNullBstr;
        Flags = flags;
    }

    public VarType VarType { get; }

    /// <summary>Inline scalar payload (guaranteed never to carry an unmanaged BSTR or SAFEARRAY pointer).</summary>
    public NativeVariant Scalar { get; }

    /// <summary>Immutable raw byte payload for <see cref="VarType.Bstr"/> (exact byte length, odd lengths preserved) or byte constants.</summary>
    public ReadOnlyMemory<byte> Bytes { get; }

    /// <summary>True when a <see cref="VarType.Bstr"/> constant is a null BSTR pointer, distinct from an allocated 0-byte BSTR.</summary>
    public bool IsNullBstr { get; }

    /// <summary>Compile-time semantic flags attached to this constant (e.g. <see cref="ColumnSemanticFlags.Guid"/>).</summary>
    public ColumnSemanticFlags Flags { get; }

    public static ConstantEntry Empty => new(VarType.Empty, default, default, isNullBstr: false, ColumnSemanticFlags.None);

    public static ConstantEntry Null => new(VarType.Null, ScalarLiterals.Null, default, isNullBstr: false, ColumnSemanticFlags.None);

    public static ConstantEntry NullBstr => new(VarType.Bstr, default, default, isNullBstr: true, ColumnSemanticFlags.None);

    public static ConstantEntry FromScalar(NativeVariant scalar, ColumnSemanticFlags flags = ColumnSemanticFlags.None)
    {
        VarType vt = (VarType)scalar.Vt;
        if (vt == VarType.Bstr || VarTypes.IsArray(vt) || VarTypes.IsObject(vt))
        {
            throw new ArgumentException($"ConstantEntry.FromScalar does not accept pointer-bearing VarType {vt}.", nameof(scalar));
        }
        return new ConstantEntry(vt, scalar, default, isNullBstr: false, flags);
    }

    /// <summary>Creates a <see cref="VarType.Bstr"/> constant from a defensive copy of exact raw bytes (preserving odd byte lengths).</summary>
    public static ConstantEntry FromBstrBytes(ReadOnlyMemory<byte> rawBytes, ColumnSemanticFlags flags = ColumnSemanticFlags.None) =>
        new(VarType.Bstr, default, rawBytes.IsEmpty ? ReadOnlyMemory<byte>.Empty : rawBytes.Span.ToArray(), isNullBstr: false, flags);

    /// <summary>Creates a <see cref="VarType.Bstr"/> constant from a defensive copy of exact raw bytes (preserving odd byte lengths).</summary>
    public static ConstantEntry FromBstrBytes(ReadOnlySpan<byte> rawBytes, ColumnSemanticFlags flags = ColumnSemanticFlags.None) =>
        new(VarType.Bstr, default, rawBytes.IsEmpty ? ReadOnlyMemory<byte>.Empty : rawBytes.ToArray(), isNullBstr: false, flags);

    /// <summary>Creates a <see cref="VarType.Bstr"/> constant from UTF-16 characters stored as immutable raw UTF-16LE bytes.</summary>
    public static ConstantEntry FromText(ReadOnlySpan<char> text, ColumnSemanticFlags flags = ColumnSemanticFlags.None)
    {
        if (text.IsEmpty)
        {
            return new ConstantEntry(VarType.Bstr, default, ReadOnlyMemory<byte>.Empty, isNullBstr: false, flags);
        }
        byte[] copy = MemoryMarshal.AsBytes(text).ToArray();
        return new ConstantEntry(VarType.Bstr, default, copy, isNullBstr: false, flags);
    }

    /// <summary>
    /// Captures a <see cref="NativeVariant"/> into an immutable managed <see cref="ConstantEntry"/> without retaining
    /// any unmanaged BSTR or SAFEARRAY handles.
    /// </summary>
    public static unsafe ConstantEntry FromVariant(NativeVariant value, ColumnSemanticFlags flags = ColumnSemanticFlags.None)
    {
        VarType vt = (VarType)value.Vt;
        if (vt == VarType.Bstr)
        {
            if (value.Pointer == 0)
            {
                return new ConstantEntry(VarType.Bstr, default, default, isNullBstr: true, flags);
            }
            ReadOnlySpan<byte> raw = Bstrs.Bytes(value.Pointer);
            return new ConstantEntry(VarType.Bstr, default, raw.IsEmpty ? ReadOnlyMemory<byte>.Empty : raw.ToArray(), isNullBstr: false, flags);
        }
        if (vt == (VarType.Array | VarType.UI1) && value.Pointer != 0)
        {
            if (SafeArrays.TryGetShape(value.Pointer, out (int Lower, int Count)[] shape, out _, out _) && shape.Length == 1)
            {
                int count = shape[0].Count;
                byte[] copy = count == 0
                    ? []
                    : new ReadOnlySpan<byte>(SafeArrays.ElementPointer(value.Pointer, shape[0].Lower), count).ToArray();
                return new ConstantEntry(vt, default, copy, isNullBstr: false, flags);
            }
            throw new ArgumentException("Only 1D VT_UI1 SAFEARRAY constants are supported.", nameof(value));
        }
        if (VarTypes.IsArray(vt) || VarTypes.IsObject(vt))
        {
            throw new ArgumentException($"Unsupported pointer-bearing constant VarType {vt}.", nameof(value));
        }
        return new ConstantEntry(vt, value, default, isNullBstr: false, flags);
    }
}

/// <summary>
/// An immutable, thread-safe compiled expression program (Master Plan §5.2, C-8, II-10 §§1–5, D-EXPR-1): holds
/// postfix bytecode, scalar descriptors, pure managed <see cref="ConstantEntry"/> values (storing BSTR/byte literals
/// as immutable <see cref="ReadOnlyMemory{T}"/> with zero unmanaged handles), compiled LIKE patterns, and field/host
/// metadata. Not <see cref="IDisposable"/>: create an independent <see cref="ExpressionEvaluator"/> via
/// <see cref="CreateEvaluator"/> to execute concurrently or re-entrantly with zero shared mutable state.
/// </summary>
public sealed unsafe partial class ExpressionProgram
{
    internal static readonly AsyncLocal<Func<DateTime>?> LocalClock = new();

    /// <summary>
    /// Overrides the local wall clock used by <c>Date()</c>, <c>Now()</c>, <c>Time()</c>, and <c>Timer()</c> on the
    /// current async flow so evidence replay runs deterministically against historical capture dates/times without
    /// changing production calls (<see cref="PortableClock.LocalNow"/>).
    /// </summary>
    public static IDisposable PushClock(Func<DateTime> localNow)
    {
        ArgumentNullException.ThrowIfNull(localNow);
        Func<DateTime>? prior = LocalClock.Value;
        LocalClock.Value = localNow;
        return new ClockScope(prior);
    }

    private sealed class ClockScope(Func<DateTime>? prior) : IDisposable
    {
        public void Dispose() => LocalClock.Value = prior;
    }

    internal readonly Instruction[] Instructions;
    internal readonly ConstantEntry[] Constants;
    internal readonly bool HasBstrConstants;
    internal readonly ReadOnlyMemory<byte>[] ByteConstants;
    internal readonly LikePattern?[] Patterns;
    internal readonly string[] CollationLikePrefixes;
    internal readonly ScalarDescriptor[] Descriptors;
    internal readonly ColumnBinding[] FieldsArray;
    internal readonly BoundFunction[] HostFunctions;
    internal readonly int MaxDepth;
    internal readonly int TempCount;
    private readonly bool _usesSlots;
    private readonly bool _usesSubqueries;
    private readonly bool _usesDomainFunctions;
    private readonly bool _hasVolatileOrHostCall;
    private int _hostFunctionsReleased;

    private ExpressionProgram(Builder b, ExpressionContext context, StaticType type, ExpressionHostContext? hostContext = null)
    {
        Instructions = [.. b.Program];
        Constants = [.. b.Constants];
        bool hasBstr = false;
        for (int i = 0; i < Constants.Length; i++)
        {
            if (Constants[i].VarType == VarType.Bstr && !Constants[i].IsNullBstr)
            {
                hasBstr = true;
                break;
            }
        }
        HasBstrConstants = hasBstr;
        ByteConstants = [.. b.ByteConstants];
        Patterns = [.. b.Patterns];
        CollationLikePrefixes = [.. b.CollationLikePrefixes];
        Descriptors = [.. b.Descriptors];
        FieldsArray = [.. b.Fields];
        HostFunctions = [.. b.HostFunctions];
        MaxDepth = Math.Max(1, b.MaxDepth);
        TempCount = b.TempCount;
        _usesSlots = b.UsesSlots;
        _usesSubqueries = b.UsesSubqueries;
        _usesDomainFunctions = b.UsesDomainFunctions;
        bool hasVolatileOrHost = false;
        for (int i = 0; i < Instructions.Length; i++)
        {
            Instruction ins = Instructions[i];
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
        HostContext = hostContext;
        Portability = PortabilityRequirements.FromDependencies(b.PortabilityDependencies);
        Context = context;
        Type = type;
    }

    private ExpressionProgram(ConstantEntry constant, ExpressionContext context, StaticType type)
    {
        Instructions = [new Instruction(Op.LoadConstant, 0, 0, Flag: (constant.Flags & ColumnSemanticFlags.Guid) != 0)];
        Constants = [constant];
        HasBstrConstants = constant.VarType == VarType.Bstr && !constant.IsNullBstr;
        ByteConstants = [];
        Patterns = [];
        CollationLikePrefixes = [];
        Descriptors = [];
        FieldsArray = [];
        HostFunctions = [];
        MaxDepth = 1;
        TempCount = 0;
        _usesSlots = false;
        _usesSubqueries = false;
        _usesDomainFunctions = false;
        _hasVolatileOrHostCall = false;
        HostContext = null;
        Portability = PortabilityRequirements.Portable;
        Context = context;
        Type = type;
    }

    /// <summary>Creates an immutable single-constant <see cref="ExpressionProgram"/> directly from a <see cref="ConstantEntry"/> (including odd-byte BSTRs).</summary>
    public static ExpressionProgram FromConstant(ConstantEntry constant, ExpressionContext context, StaticType? type = null)
    {
        StaticType resolvedType = type ?? constant.VarType switch
        {
            VarType.Bool => StaticType.Boolean,
            VarType.Null => StaticType.Null,
            _ => StaticType.Value,
        };
        return new ExpressionProgram(constant, context, resolvedType);
    }

    /// <summary>Creates an independent, disposable <see cref="ExpressionEvaluator"/> owning all mutable execution state for this program.</summary>
    public ExpressionEvaluator CreateEvaluator() => new(this);

    public ExpressionContext Context { get; }

    /// <summary>Optional host extension context attached at bind time (null for standalone behavior).</summary>
    public ExpressionHostContext? HostContext { get; }

    /// <summary>Query/expression-level portability summary derived at bind time (RQ-EXPR-03, II-10 §22).</summary>
    public PortabilityRequirements Portability { get; }

    /// <summary>Bound host function descriptors and retained invoker owners held by this expression program.</summary>
    public IReadOnlyList<BoundFunction> BoundHostFunctions => HostFunctions;

    /// <summary>The static type of the whole expression.</summary>
    public StaticType Type { get; }

    /// <summary>
    /// Whether the expression reads no field, no slot, and no subquery: its value is the same on every row.
    /// Column-free domain calls intentionally remain constant so <c>FoldsAtOpen</c> evaluates them once at
    /// <c>OpenRecordset</c>/<c>Recordset.Open</c> as ACE does (<c>r-q52-ddl-make-domain/domain-null-empty-errors-dao-*</c>,
    /// <c>domain-ado-*</c>, <c>r-q-expr-sql/domain-dsum-null-empty</c>, <c>r-def-expr-sql/expr-domain-criteria-and-failures</c>);
    /// per-row domain calls that reference a field or slot have <c>IsConstant == false</c>.
    /// </summary>
    public bool IsConstant => FieldsArray.Length == 0 && !_usesSlots && !_usesSubqueries;

    /// <summary>Whether the expression reads any slot (parameter, group key, aggregate, union, outer correlation, or derived-table column).</summary>
    public bool UsesSlots => _usesSlots;

    /// <summary>Whether the expression contains any embedded SQL subquery (<c>(SELECT …)</c>, <c>EXISTS</c>, <c>IN (SELECT …)</c>, <c>ANY</c>/<c>ALL</c>).</summary>
    public bool UsesSubqueries => _usesSubqueries;

    /// <summary>Whether the expression contains any SQL domain aggregate call (<c>DLookup</c>, <c>DCount</c>, …).</summary>
    public bool UsesDomainFunctions => _usesDomainFunctions;

    /// <summary>Whether the expression invokes a host function or a volatile built-in function (Now/Date/Time/Timer/Rnd/GenGUID).</summary>
    public bool HasVolatileOrHostCall => _hasVolatileOrHostCall;

    /// <summary>The fields the expression reads, in first-use order.</summary>
    public IReadOnlyList<ColumnBinding> Fields => FieldsArray;

    /// <summary>The immutable managed constant pool referenced by this program's bytecode.</summary>
    public IReadOnlyList<ConstantEntry> ConstantPool => Constants;

    /// <summary>The field when the whole expression is one bare field reference.</summary>
    public ColumnBinding? BareField => Instructions.Length == 1 && Instructions[0].Op == Op.LoadField ? FieldsArray[Instructions[0].Operand] : null;

    /// <summary>True when the whole program is a single bare <see cref="Op.LoadField"/> with no wrapper transforms.</summary>
    public bool TryAsDirectColumn(out ColumnBinding column)
    {
        if (Instructions.Length == 1 && Instructions[0].Op == Op.LoadField)
        {
            column = FieldsArray[Instructions[0].Operand];
            return true;
        }
        column = default;
        return false;
    }

    /// <summary>True when the whole program is a single bare <see cref="Op.LoadTupleColumn"/> with no wrapper transforms.</summary>
    public bool TryAsDirectTupleColumn(out int tupleColumnIndex)
    {
        if (Instructions.Length == 1 && Instructions[0].Op == Op.LoadTupleColumn)
        {
            tupleColumnIndex = Instructions[0].Descriptor;
            return true;
        }
        tupleColumnIndex = -1;
        return false;
    }

    /// <summary>True when the whole program is a single bare slot load, exposing its arena, arena index, and legacy slot offset.</summary>
    public bool TryGetDirectSlot(out SlotArenaKind arena, out int arenaIndex, out int legacySlot)
    {
        if (Instructions.Length == 1 && TryMapSlotArena(Instructions[0].Op, out arena))
        {
            arenaIndex = Instructions[0].Descriptor;
            legacySlot = Instructions[0].Operand;
            return true;
        }
        arena = default;
        arenaIndex = -1;
        legacySlot = -1;
        return false;
    }

    /// <summary>The legacy slot offset when the whole expression is one slot value.</summary>
    public int? BareSlot => Instructions.Length == 1 && IsSlotLoad(Instructions[0].Op) ? Instructions[0].Operand : null;

    /// <summary>Whether the expression reads any slot whose legacy slot offset falls in <c>[minInclusive, maxExclusive)</c>.</summary>
    public bool UsesSlotInRange(int minInclusive, int maxExclusive)
    {
        for (int i = 0; i < Instructions.Length; i++)
        {
            Instruction ins = Instructions[i];
            if (IsSlotLoad(ins.Op) && ins.Operand >= minInclusive && ins.Operand < maxExclusive)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>The subquery id when the whole expression is one bare scalar/EXISTS subquery.</summary>
    public int? BareSubquery => Instructions.Length == 1 && Instructions[0].Op == Op.Subquery ? Instructions[0].Operand : null;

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
        if (Instructions.Length != 3
            || Instructions[2].Op != Op.Binary
            || Instructions[2].Flag)
        {
            return false;
        }
        ScalarDescriptor desc = Descriptors[Instructions[2].Descriptor];
        if (desc.Operation != ScalarOperation.Equal
            || desc.First.Declared is not (VarType.Empty or VarType.I4 or VarType.I2 or VarType.UI1)
            || desc.Second.Declared is not (VarType.Empty or VarType.I4 or VarType.I2 or VarType.UI1))
        {
            return false;
        }
        Instruction a = Instructions[0];
        Instruction b = Instructions[1];
        if (a.Flag || b.Flag || a.ExtendedDateTimeFlag || b.ExtendedDateTimeFlag || a.GuidFlag || b.GuidFlag)
        {
            return false;
        }
        if (a.Op == Op.LoadField && TryMatchOuterSlot(b, outerSlotMin, outerSlotMaxExclusive, out outerSlotIndex))
        {
            field = FieldsArray[a.Operand];
            slotDeclaredIntegral = desc.Second.Declared is VarType.I4 or VarType.I2 or VarType.UI1;
            return true;
        }
        if (b.Op == Op.LoadField && TryMatchOuterSlot(a, outerSlotMin, outerSlotMaxExclusive, out outerSlotIndex))
        {
            field = FieldsArray[b.Operand];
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
        if (Instructions.Length != 3
            || Instructions[2].Op != Op.Binary
            || Instructions[2].Flag
            || Instructions[2].ExtendedDateTimeFlag
            || Instructions[2].GuidFlag)
        {
            return false;
        }
        ScalarDescriptor desc = Descriptors[Instructions[2].Descriptor];
        if (desc.Operation != ScalarOperation.Equal
            || desc.First.Declared is not (VarType.Empty or VarType.I4 or VarType.I2 or VarType.UI1)
            || desc.Second.Declared is not (VarType.Empty or VarType.I4 or VarType.I2 or VarType.UI1))
        {
            return false;
        }
        Instruction a = Instructions[0];
        Instruction b = Instructions[1];
        if (a.Flag || b.Flag || a.ExtendedDateTimeFlag || b.ExtendedDateTimeFlag || a.GuidFlag || b.GuidFlag)
        {
            return false;
        }
        if (a.Op == Op.LoadField)
        {
            if (b.Op == Op.LoadConstant)
            {
                ConstantEntry entry = Constants[b.Operand];
                if (entry.VarType is not (VarType.I4 or VarType.I2 or VarType.UI1))
                {
                    return false;
                }
                field = FieldsArray[a.Operand];
                constantValue = entry.Scalar;
                isConstant = true;
                rhsDeclaredIntegral = desc.Second.Declared is VarType.I4 or VarType.I2 or VarType.UI1;
                return true;
            }
            if (TryMatchParamSlot(b, paramSlotMin, paramSlotMaxExclusive, out paramSlotIndex))
            {
                field = FieldsArray[a.Operand];
                rhsDeclaredIntegral = desc.Second.Declared is VarType.I4 or VarType.I2 or VarType.UI1;
                return true;
            }
        }
        else if (b.Op == Op.LoadField)
        {
            if (a.Op == Op.LoadConstant)
            {
                ConstantEntry entry = Constants[a.Operand];
                if (entry.VarType is not (VarType.I4 or VarType.I2 or VarType.UI1))
                {
                    return false;
                }
                field = FieldsArray[b.Operand];
                constantValue = entry.Scalar;
                isConstant = true;
                rhsDeclaredIntegral = desc.First.Declared is VarType.I4 or VarType.I2 or VarType.UI1;
                return true;
            }
            if (TryMatchParamSlot(a, paramSlotMin, paramSlotMaxExclusive, out paramSlotIndex))
            {
                field = FieldsArray[b.Operand];
                rhsDeclaredIntegral = desc.First.Declared is VarType.I4 or VarType.I2 or VarType.UI1;
                return true;
            }
        }
        return false;
    }

    internal static bool IsSlotLoad(Op op) =>
        op is Op.LoadTupleColumn or Op.LoadParam or Op.LoadOuter or Op.LoadComplex or Op.LoadGroupSlot or Op.LoadLegacySlot;

    internal static bool TryMapSlotArena(Op op, out SlotArenaKind arena)
    {
        switch (op)
        {
            case Op.LoadGroupSlot:
                arena = SlotArenaKind.GroupSlot;
                return true;
            case Op.LoadTupleColumn:
                arena = SlotArenaKind.TupleColumn;
                return true;
            case Op.LoadParam:
                arena = SlotArenaKind.Param;
                return true;
            case Op.LoadOuter:
                arena = SlotArenaKind.Outer;
                return true;
            case Op.LoadComplex:
                arena = SlotArenaKind.Complex;
                return true;
            case Op.LoadLegacySlot:
                arena = SlotArenaKind.LegacySlot;
                return true;
            default:
                arena = default;
                return false;
        }
    }

    private static bool TryMatchOuterSlot(in Instruction ins, int outerSlotMin, int outerSlotMaxExclusive, out int outerSlotIndex)
    {
        if (ins.Op == Op.LoadOuter)
        {
            outerSlotIndex = ins.Descriptor;
            return true;
        }
        if (ins.Op == Op.LoadLegacySlot && ins.Operand >= outerSlotMin && ins.Operand < outerSlotMaxExclusive)
        {
            outerSlotIndex = ins.Operand - outerSlotMin;
            return true;
        }
        outerSlotIndex = -1;
        return false;
    }

    private static bool TryMatchParamSlot(in Instruction ins, int paramSlotMin, int paramSlotMaxExclusive, out int paramSlotIndex)
    {
        if (ins.Op == Op.LoadParam)
        {
            paramSlotIndex = ins.Descriptor;
            return true;
        }
        if (ins.Op == Op.LoadLegacySlot && ins.Operand >= paramSlotMin && ins.Operand < paramSlotMaxExclusive)
        {
            paramSlotIndex = ins.Operand - paramSlotMin;
            return true;
        }
        paramSlotIndex = -1;
        return false;
    }

    /// <summary>
    /// Idempotently releases retained host-function invoker leases held by this program when its enclosing plan or
    /// owner tears down (II-10 §22). Thread-safe and safe to call more than once (subsequent calls are a no-op).
    /// Individual <see cref="ExpressionEvaluator"/> instances never call this method so concurrent evaluators sharing
    /// one <see cref="ExpressionProgram"/> never invalidate each other's leases.
    /// </summary>
    public Exception? ReleaseHostFunctions()
    {
        if (HostFunctions.Length == 0 || Interlocked.Exchange(ref _hostFunctionsReleased, 1) != 0)
        {
            return null;
        }
        Exception? firstException = null;
        for (int i = 0; i < HostFunctions.Length; i++)
        {
            try
            {
                HostFunctions[i].Dispose();
            }
            catch (Exception ex)
            {
                firstException ??= ex;
            }
        }
        return firstException;
    }

    internal enum Op : byte
    {
        LoadField,
        LoadConstant,
        LoadBytes,

        /// <summary>Explicit tuple-column slot (<see cref="ITupleExpressionRow.TupleColumn"/>; fallback <see cref="IExpressionRow.Slot"/>).</summary>
        LoadTupleColumn,

        /// <summary>Explicit SQL parameter slot (<see cref="ITupleExpressionRow.Param"/>; fallback <see cref="IExpressionRow.Slot"/>).</summary>
        LoadParam,

        /// <summary>Explicit correlated outer-scope slot (<see cref="ITupleExpressionRow.Outer"/>; fallback <see cref="IExpressionRow.Slot"/>).</summary>
        LoadOuter,

        /// <summary>Explicit complex/MVF property slot (<see cref="ITupleExpressionRow.Complex"/>; fallback <see cref="IExpressionRow.Slot"/>).</summary>
        LoadComplex,

        /// <summary>Explicit group-key/aggregate slot (<see cref="ITupleExpressionRow.GroupSlot"/>; fallback <see cref="IExpressionRow.Slot"/>).</summary>
        LoadGroupSlot,

        /// <summary>Legacy numeric-offset slot (<see cref="IExpressionRow.Slot"/>) preserved until Wave R5 completes arena migration.</summary>
        LoadLegacySlot,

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

        /// <summary>Memoize top-of-stack slot into <c>_temps[Operand]</c> without popping (DAG CSE; W-01/perf Wave 10).</summary>
        StoreTemp,

        /// <summary>Push borrowed copy of <c>_temps[Operand]</c> onto the evaluation stack (DAG CSE; W-01/perf Wave 10).</summary>
        LoadTemp,
    }

    [StructLayout(LayoutKind.Auto)]
    internal readonly record struct Instruction(
        Op Op,
        int Operand,
        int Descriptor,
        bool Flag = false,
        ExprFunction Function = ExprFunction.None,
        DomainFunction Domain = default,
        bool ExtendedDateTimeFlag = false,
        bool GuidFlag = false);
}
