using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Sql.Planning;
using CalcDb.Sql.Specialization;
using CalcDb.Values;

namespace CalcDb.Sql.Execution;

/// <summary>
/// Zero-per-row-allocation <see cref="IRecordCursor"/> adapter serving <see cref="CoveringIndexScanOp"/> materialized
/// slot values directly into <see cref="ExpressionEvaluator"/> without opening a <see cref="RowReader"/> or reading
/// base table data pages (Master Plan §5.3, Wave R6 Gate 4 B-2).
/// </summary>
internal sealed unsafe class CoveringTupleRecordCursor(
    TableDefinition table,
    IReadOnlyDictionary<int, int> physicalToSlot) : IRecordCursor
{
    private NativeVariant[]? _values;

    public void BindValues(NativeVariant[]? values) => _values = values;

    public TableDefinition Table => table;

    public bool Bof => _values is null;

    public bool Eof => _values is null;

    public bool NoMatch => false;

    public long RecordCount => _values is null ? 0 : 1;

    public MoveOutcome MoveFirst() => MoveOutcome.NotSupported;

    public MoveOutcome MoveLast() => MoveOutcome.NotSupported;

    public MoveOutcome MoveNext() => MoveOutcome.NotSupported;

    public MoveOutcome MovePrevious() => MoveOutcome.NotSupported;

    public MoveOutcome Move(long rows) => MoveOutcome.NotSupported;

    public byte[]? GetBookmark(out CursorFailure? failure)
    {
        failure = CursorFailure.NoCurrentRecord;
        return null;
    }

    public CursorFailure? SetBookmark(ReadOnlySpan<byte> bookmark) => CursorFailure.NoCurrentRecord;

    public FieldResult Read(ColumnDescriptor column)
    {
        if (_values is null
            || !physicalToSlot.TryGetValue(column.PhysicalNumber, out int slot)
            || (uint)slot >= (uint)_values.Length)
        {
            return FieldResult.Of(NativeValue.Fail($"column {column.Name} (physical {column.PhysicalNumber}) is not in covering index slots"));
        }
        return FieldResult.Of(VariantToNativeValue(_values[slot], column));
    }

    public TextFieldRead ReadText(ColumnDescriptor column) => new(Read(column));

    public void Dispose()
    {
    }

    private static NativeValue VariantToNativeValue(in NativeVariant v, ColumnDescriptor column)
    {
        switch ((VarType)v.Vt)
        {
            case VarType.Null:
                return NativeValue.Null;
            case VarType.Bool:
                return new NativeValue(NativeKind.Boolean) { Boolean = (short)v.Int64 != 0 };
            case VarType.UI1:
                return new NativeValue(NativeKind.Byte) { Integer = (byte)v.Int64 };
            case VarType.I2:
                return new NativeValue(NativeKind.Integer) { Integer = (short)v.Int64 };
            case VarType.I4:
                return new NativeValue(NativeKind.Long) { Integer = (int)v.Int64 };
            case VarType.I8:
                return new NativeValue(NativeKind.BigInt) { Integer = v.Int64 };
            case VarType.Currency:
                return new NativeValue(NativeKind.Currency) { Integer = v.Int64 };
            case VarType.R4:
                return new NativeValue(NativeKind.Single) { Bits = (uint)v.Int64 };
            case VarType.R8:
                return new NativeValue(NativeKind.Double) { Bits = (ulong)v.Int64 };
            case VarType.Date:
                return new NativeValue(NativeKind.DateTime) { Bits = (ulong)v.Int64 };
            case VarType.Bstr when column.TypeCode == NativeTypes.Guid:
            {
                ReadOnlySpan<char> chars = v.Pointer == 0 ? ReadOnlySpan<char>.Empty : Bstrs.Chars(v.Pointer);
                if (chars.Length >= 8
                    && chars.StartsWith("{guid ", StringComparison.OrdinalIgnoreCase)
                    && chars[^1] == '}'
                    && Guid.TryParse(chars[6..^1], out Guid g))
                {
                    var bytes = new byte[16];
                    _ = g.TryWriteBytes(bytes);
                    return new NativeValue(NativeKind.Guid) { Bytes = bytes };
                }
                return NativeValue.Fail($"invalid covering GUID value for column {column.Name}");
            }
            case VarType.Bstr:
                return new NativeValue(NativeKind.Text)
                {
                    Text = v.Pointer == 0 ? string.Empty : Bstrs.Chars(v.Pointer).ToString(),
                };
            default:
                return NativeValue.Fail($"unsupported covering variant type {(VarType)v.Vt} for column {column.Name}");
        }
    }
}

/// <summary>
/// Reusable <see cref="ITupleExpressionRow"/> adapter bridging a single-table <see cref="IRecordCursor"/>
/// (<see cref="RowReader"/> or <see cref="CoveringTupleRecordCursor"/>), materialized tuple values/flags,
/// complex expansion slots, parameters, and outer correlated values into <see cref="ExpressionEvaluator"/>
/// without per-row allocations (Master Plan §5.3, C-8).
/// </summary>
internal sealed class OperatorExpressionRow(PhysicalExecutionContext context) : ITupleExpressionRow
{
    private IRecordCursor? _reader;
    private NativeVariant[]? _tupleValues;
    private ColumnSemanticFlags[]? _tupleFlags;
    private NativeVariant[]? _complexValues;
    private ColumnSemanticFlags[]? _complexFlags;

    public void BindReader(IRecordCursor? reader) => _reader = reader;

    public void BindTuple(NativeVariant[]? values, ColumnSemanticFlags[]? flags)
    {
        _tupleValues = values;
        _tupleFlags = flags;
    }

    public void BindComplex(NativeVariant[]? values, ColumnSemanticFlags[]? flags = null)
    {
        _complexValues = values;
        _complexFlags = flags;
    }

    public IRecordCursor? Source(int source) => source == 0 ? _reader : null;

    public NativeVariant Slot(int slot)
    {
        if (slot >= BoundSelect.ParameterSlot0)
        {
            int idx = slot - BoundSelect.ParameterSlot0;
            return (uint)idx < (uint)context.Parameters.Length ? context.Parameters[idx] : default;
        }
        if (slot >= BoundSelect.ComplexSlot0)
        {
            int idx = slot - BoundSelect.ComplexSlot0;
            return _complexValues is not null && (uint)idx < (uint)_complexValues.Length ? _complexValues[idx] : default;
        }
        if (slot >= BoundSelect.OuterSlot0)
        {
            int idx = slot - BoundSelect.OuterSlot0;
            return (uint)idx < (uint)context.OuterValues.Length ? context.OuterValues[idx] : default;
        }
        return _tupleValues is not null && (uint)slot < (uint)_tupleValues.Length ? _tupleValues[slot] : default;
    }

    public EvalCell TupleColumn(int index)
    {
        if (_tupleValues is null || (uint)index >= (uint)_tupleValues.Length)
        {
            return default;
        }
        ColumnSemanticFlags flags = _tupleFlags is not null && (uint)index < (uint)_tupleFlags.Length
            ? _tupleFlags[index]
            : ColumnSemanticFlags.None;
        return new EvalCell(_tupleValues[index], flags);
    }

    public EvalCell Param(int index)
    {
        if ((uint)index >= (uint)context.Parameters.Length)
        {
            return default;
        }
        NativeVariant v = context.Parameters[index];
        ColumnSemanticFlags flags = ColumnSemanticFlags.None;
        if (v.Vt == (ushort)VarType.Bool)
        {
            flags |= ColumnSemanticFlags.Boolean;
        }
        if (index < context.BoundSelect.Parameters.Count && context.BoundSelect.Parameters[index].DaoType == 20)
        {
            flags |= ColumnSemanticFlags.ExtendedDateTime;
        }
        return new EvalCell(v, flags);
    }

    public EvalCell Outer(int index) =>
        (uint)index < (uint)context.OuterValues.Length
            ? new EvalCell(context.OuterValues[index], ColumnSemanticFlags.None)
            : default;

    public EvalCell Complex(int index)
    {
        if (_complexValues is null || (uint)index >= (uint)_complexValues.Length)
        {
            return default;
        }
        ColumnSemanticFlags flags = _complexFlags is not null && (uint)index < (uint)_complexFlags.Length
            ? _complexFlags[index]
            : ColumnSemanticFlags.None;
        return new EvalCell(_complexValues[index], flags);
    }

    public EvalCell GroupSlot(int index) => TupleColumn(index);

    public bool EvaluateSubquery(int subqueryId, in NativeVariant leftOperand, out NativeVariant result, out ExpressionFailure? failure) =>
        SubqueryApplyOp.EvaluateSubquery(context.BoundSelect.Subqueries[subqueryId], this, context.Parameters, context.Database, leftOperand, out result, out failure);

    public bool EvaluateDomain(DomainFunction function, ReadOnlySpan<NativeVariant> args, int site, out NativeVariant result, out ExpressionFailure? failure) =>
        DomainEvaluator.Evaluate(context.Database, function, args, site, out result, out failure, context.BoundSelect.HostContext, context.BoundSelect.Ansi92Like);

    public bool EvaluateDomain(DomainFunction function, ReadOnlySpan<NativeVariant> args, int site, out NativeVariant result, out bool isExtendedDateTime, out ExpressionFailure? failure) =>
        DomainEvaluator.Evaluate(context.Database, function, args, site, out result, out isExtendedDateTime, out failure, context.BoundSelect.HostContext, context.BoundSelect.Ansi92Like);
}

/// <summary>
/// Live physical filter operator evaluating an immutable <see cref="ExpressionProgram"/> via an owned
/// <see cref="ExpressionEvaluator"/> while preserving exact ACE error phases (<c>SqlPhase.Open</c> vs
/// <c>SqlPhase.Fetch</c>), raw Text comparison (<c>QueryTextRoundTrip = false</c>, <c>r-q2-wire/feff-compare-copy</c>),
/// deleted-row skipping (ACE 3167), and <c>r-par-1</c> evaluation order (Master Plan §5.3, Book II-11 §4).
/// </summary>
public sealed class FilterOp : IPhysicalOperator
{
    private readonly IPhysicalOperator _child;
    private readonly ExpressionProgram _predicateProgram;
    private readonly ExpressionProgram? _secondaryPredicateProgram;
    private readonly TableDefinition? _table;
    private readonly RowReader? _externalReader;
    private readonly bool _childCarriesComplexSlots;

    private ExpressionEvaluator? _evaluator;
    private ExpressionEvaluator? _secondaryEvaluator;
    private RowReader? _ownedReader;
    private RowReader? _activeReader;
    private OperatorExpressionRow? _evalRow;
    private bool _disposed;

    public FilterOp(
        PhysicalPlanNode metadata,
        IPhysicalOperator child,
        ExpressionProgram predicateProgram,
        TableDefinition? table = null,
        RowReader? sharedReader = null,
        bool childCarriesComplexSlots = false,
        ExpressionProgram? secondaryPredicateProgram = null)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(child);
        ArgumentNullException.ThrowIfNull(predicateProgram);
        Metadata = metadata;
        _child = child;
        _predicateProgram = predicateProgram;
        _secondaryPredicateProgram = secondaryPredicateProgram;
        _table = table;
        _externalReader = sharedReader;
        _childCarriesComplexSlots = childCarriesComplexSlots;
    }

    public PhysicalPlanNode Metadata { get; }

    public bool Open(PhysicalExecutionContext context, out SqlFailure? failure)
    {
        failure = null;
        if (!_child.Open(context, out failure))
        {
            return false;
        }

        _evaluator?.Dispose();
        _evaluator = _predicateProgram.CreateEvaluator();
        _secondaryEvaluator?.Dispose();
        _secondaryEvaluator = _secondaryPredicateProgram?.CreateEvaluator();
        _evalRow = new OperatorExpressionRow(context);

        // Open a base-table RowReader when the predicate reads base fields or evaluates correlated subqueries.
        if (_predicateProgram.Fields.Count > 0
            || _predicateProgram.UsesSubqueries
            || _secondaryPredicateProgram is { Fields.Count: > 0 }
            || _secondaryPredicateProgram is { UsesSubqueries: true })
        {
            if (_externalReader is not null)
            {
                _activeReader = _externalReader;
            }
            else if (_table is not null)
            {
                _ownedReader?.Dispose();
                _ownedReader = context.Database.OpenRows(_table, out string? storageFail);
                if (_ownedReader is null)
                {
                    failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", storageFail ?? "table cannot be read");
                    return false;
                }
                _ownedReader.QueryTextRoundTrip = context.QueryTextRoundTrip;
                _activeReader = _ownedReader;
            }
            _evalRow.BindReader(_activeReader);
        }

        context.MarkOperatorExecuted(Metadata.OperatorId);
        return true;
    }

    public PullStatus PullNext(PhysicalExecutionContext context, out PhysicalRow row, out SqlFailure? failure)
    {
        row = default;
        failure = null;
        if (context.CancellationToken.IsCancellationRequested)
        {
            failure = SqlFailure.Canceled(SqlPhase.Fetch);
            return PullStatus.Failure;
        }
        if (_evaluator is null || _evalRow is null)
        {
            return PullStatus.End;
        }

        PlanOperatorExecutionCounters? counters = context.TryCounters(Metadata.OperatorId);
        while (true)
        {
            PullStatus childStatus = _child.PullNext(context, out PhysicalRow candidate, out failure);
            if (childStatus != PullStatus.Row)
            {
                return childStatus;
            }

            counters?.AddInputOccurrences(1);
            if (_activeReader is not null && candidate.PrimaryRowId != default)
            {
                _activeReader.Position(candidate.PrimaryRowId);
            }
            if (_childCarriesComplexSlots)
            {
                _evalRow.BindComplex(candidate.MaterializedValues, candidate.MaterializedFlags);
            }
            else
            {
                _evalRow.BindTuple(candidate.MaterializedValues, candidate.MaterializedFlags);
            }

            RowTest verdict = TestPredicateRaw(_activeReader, _evaluator, _evalRow, context, out ExpressionFailure? exprFail);
            ExpressionEvaluator activeEval = _evaluator;
            if (verdict == RowTest.Match && _secondaryEvaluator is not null)
            {
                activeEval = _secondaryEvaluator;
                verdict = TestPredicateRaw(_activeReader, _secondaryEvaluator, _evalRow, context, out exprFail);
            }
            switch (verdict)
            {
                case RowTest.Match:
                    counters?.AddOutputOccurrences(1);
                    row = candidate;
                    return PullStatus.Row;

                case RowTest.NoMatch:
                    if (candidate.MaterializedValues is not null)
                    {
                        CoveringIndexKeyDecoder.ClearDecoded(candidate.MaterializedValues);
                    }
                    continue;

                case RowTest.Failed:
                    if (candidate.MaterializedValues is not null)
                    {
                        CoveringIndexKeyDecoder.ClearDecoded(candidate.MaterializedValues);
                    }
                    if (context.SkipDeletedRows && !exprFail!.IsNotModelled && exprFail.Number == 3167)
                    {
                        continue;
                    }
                    SqlPhase errPhase = context.IsSubquery
                        || context.BoundSelect.IsDomainAggregate
                        || activeEval.LastFailureWasSubqueryOrDomain
                        ? SqlPhase.Open
                        : SqlPhase.Fetch;
                    string src = context.BoundSelect.Source;
                    failure = SqlFailure.Of(exprFail!, errPhase, src, 0, src.Length);
                    return PullStatus.Failure;
            }
        }
    }

    internal static RowTest TestPredicateRaw(
        RowReader? reader,
        ExpressionEvaluator evaluator,
        IExpressionRow evalRow,
        PhysicalExecutionContext context,
        out ExpressionFailure? failure)
    {
        bool savedRoundTrip = reader?.QueryTextRoundTrip ?? true;
        if (reader is not null)
        {
            // r-q2-wire/feff-compare-copy #22: WHERE reads raw stored Text without QueryTextRoundTrip.
            reader.QueryTextRoundTrip = false;
        }
        try
        {
            if (context.BoundSelect.IsDomainAggregate)
            {
                if (!evaluator.Evaluate(evalRow))
                {
                    failure = evaluator.LastFailure;
                    return RowTest.Failed;
                }
                if (!DomainEvaluator.TryIsTruthy(evaluator.Value, context.BoundSelect.Context, site: 0, out bool match, out failure))
                {
                    return RowTest.Failed;
                }
                return match ? RowTest.Match : RowTest.NoMatch;
            }
            RowTest verdict = evaluator.Test(evalRow);
            failure = verdict == RowTest.Failed ? evaluator.LastFailure : null;
            return verdict;
        }
        finally
        {
            if (reader is not null)
            {
                reader.QueryTextRoundTrip = savedRoundTrip;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _evaluator?.Dispose();
        _evaluator = null;
        _secondaryEvaluator?.Dispose();
        _secondaryEvaluator = null;
        _ownedReader?.Dispose();
        _ownedReader = null;
        _activeReader = null;
        _child.Dispose();
    }
}
