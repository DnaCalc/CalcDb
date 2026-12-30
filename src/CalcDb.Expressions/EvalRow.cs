using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Expressions;

/// <summary>
/// Semantic tags carried alongside a runtime <see cref="NativeVariant"/> cell across tuple-pipeline operators and
/// expression evaluation (Master Plan §5.2, C-8): preserves all five VM slot tags without losing ACE type/formatting
/// fidelity across <see cref="ITupleExpressionRow"/> boundaries.
/// </summary>
[Flags]
[SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix", Justification = "Matches the explicit ColumnSemanticFlags contract in Master Plan §5.2 (C-8).")]
public enum ColumnSemanticFlags : byte
{
    None = 0,

    /// <summary>Originated directly from a stored table column (<c>StoredFieldTag</c>: stored Byte <c>VarType = 3</c>, stored Yes/No <c>VarType = 2</c>, stored Binary <c>LenB</c>).</summary>
    StoredField = 1 << 0,

    /// <summary>Boolean-typed expression result or slot <c>VT_BOOL</c> (<c>BooleanTag</c>: inner <c>VarType = 11</c> / <c>TypeName = "Boolean"</c>).</summary>
    Boolean = 1 << 1,

    /// <summary>Formatted GUID value from a <c>GUID</c> column or <c>{guid {...}}</c> literal (<c>GuidTag</c>).</summary>
    Guid = 1 << 2,

    /// <summary><c>DATETIME2</c> (<c>0x14</c>) column, parameter, subquery, or domain result (<c>ExtendedDateTimeTag</c>).</summary>
    ExtendedDateTime = 1 << 3,

    /// <summary>SQL <c>0x...</c> hex byte literal (<c>ByteLiteralTag</c>: inner <c>VarType = 8</c> / <c>TypeName = "String"</c>).</summary>
    ByteLiteral = 1 << 4,
}

/// <summary>
/// Explicit slot arena discriminated by expression bytecode opcodes (Master Plan §5.2, C-8), replacing magic integer
/// offset ranges in <c>Op.LoadSlot</c>.
/// </summary>
public enum SlotArenaKind : byte
{
    GroupSlot = 0,
    TupleColumn = 1,
    Param = 2,
    Outer = 3,
    Complex = 4,
    LegacySlot = 5,
}

/// <summary>
/// A runtime value paired with its <see cref="ColumnSemanticFlags"/> (Master Plan §5.2, C-8).
/// Borrowed for the duration of an evaluation unless explicitly copied by the caller.
/// </summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct EvalCell(NativeVariant Value, ColumnSemanticFlags Flags)
{
    public bool IsStoredField => (Flags & ColumnSemanticFlags.StoredField) != 0;

    public bool IsBoolean => (Flags & ColumnSemanticFlags.Boolean) != 0;

    public bool IsGuid => (Flags & ColumnSemanticFlags.Guid) != 0;

    public bool IsExtendedDateTime => (Flags & ColumnSemanticFlags.ExtendedDateTime) != 0;

    public bool IsByteLiteral => (Flags & ColumnSemanticFlags.ByteLiteral) != 0;

    public static EvalCell Of(NativeVariant value, ColumnSemanticFlags flags = ColumnSemanticFlags.None) =>
        new(value, flags);

    public static EvalCell Null(ColumnSemanticFlags flags = ColumnSemanticFlags.None) =>
        new(new NativeVariant { Vt = (ushort)VarType.Null }, flags);
}

/// <summary>
/// Metadata describing one column in a <see cref="TupleSchema"/> (Master Plan §5.2, C-8): column name, declared COM
/// <see cref="VarType"/>, DAO/SQL field type code, fixed compile-time <see cref="ColumnSemanticFlags"/>, whether
/// per-row dynamic flags may refine them, optional source slot, and optional physical column number.
/// </summary>
public readonly record struct TupleColumnDescriptor(
    string Name,
    VarType DeclaredType,
    int FieldType,
    ColumnSemanticFlags FixedFlags = ColumnSemanticFlags.None,
    bool HasDynamicFlags = false,
    int SourceSlot = -1,
    int PhysicalColumnNumber = -1);

/// <summary>
/// Immutable tuple schema shared by a batch or pipeline of <see cref="EvalRow"/>s (Master Plan §5.2, C-8).
/// </summary>
public sealed class TupleSchema
{
    private readonly Dictionary<string, int> _nameToIndex;

    public static TupleSchema Empty { get; } = new(ImmutableArray<TupleColumnDescriptor>.Empty);

    public TupleSchema(ImmutableArray<TupleColumnDescriptor> columns)
    {
        Columns = columns.IsDefault ? ImmutableArray<TupleColumnDescriptor>.Empty : columns;
        _nameToIndex = new Dictionary<string, int>(Columns.Length, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < Columns.Length; i++)
        {
            _nameToIndex.TryAdd(Columns[i].Name, i);
        }
    }

    public ImmutableArray<TupleColumnDescriptor> Columns { get; }

    public int Width => Columns.Length;

    public TupleColumnDescriptor this[int index] => Columns[index];

    public int IndexOf(string name) =>
        name is not null && _nameToIndex.TryGetValue(name, out int idx) ? idx : -1;

    public bool TryGetIndex(string name, out int index)
    {
        if (name is not null && _nameToIndex.TryGetValue(name, out index))
        {
            return true;
        }
        index = -1;
        return false;
    }

    public bool TryGetColumn(string name, out TupleColumnDescriptor column)
    {
        if (TryGetIndex(name, out int index))
        {
            column = Columns[index];
            return true;
        }
        column = default;
        return false;
    }
}

/// <summary>
/// Zero-allocation value-type view over one tuple row backed by pooled <see cref="NativeVariant"/> and optional
/// per-cell <see cref="ColumnSemanticFlags"/> arrays (Master Plan §5.2, C-8).
/// </summary>
public readonly record struct EvalRow(
    TupleSchema Schema,
    ReadOnlyMemory<NativeVariant> Values,
    ReadOnlyMemory<ColumnSemanticFlags> DynamicFlags = default)
{
    public int Width => Values.Length;

    public NativeVariant ValueAt(int index) => Values.Span[index];

    public ColumnSemanticFlags FlagsAt(int index)
    {
        ColumnSemanticFlags flags = Schema is not null && (uint)index < (uint)Schema.Width
            ? Schema.Columns[index].FixedFlags
            : ColumnSemanticFlags.None;
        if ((uint)index < (uint)DynamicFlags.Length)
        {
            flags |= DynamicFlags.Span[index];
        }
        return flags;
    }

    public EvalCell this[int index] => new(Values.Span[index], FlagsAt(index));
}

/// <summary>
/// Tuple-aware extension of <see cref="IExpressionRow"/> providing typed, flag-preserving access to each explicit
/// slot arena (<see cref="SlotArenaKind"/>; Master Plan §5.2, C-8). When an <see cref="ExpressionEvaluator"/> runs
/// against a plain <see cref="IExpressionRow"/> that does not implement this interface, explicit arena opcodes fall
/// back transparently to <see cref="IExpressionRow.Slot(int)"/> using the legacy slot offset.
/// </summary>
public interface ITupleExpressionRow : IExpressionRow
{
    EvalCell TupleColumn(int index) => default;

    EvalCell Param(int index) => default;

    EvalCell Outer(int index) => default;

    EvalCell Complex(int index) => default;

    EvalCell GroupSlot(int index) => default;
}
