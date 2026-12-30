using System.Collections.Immutable;

using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Sql.Planning;
using CalcDb.Sql.Specialization;
using CalcDb.Values;

namespace CalcDb.Sql.Execution;

/// <summary>
/// Live physical projection operator with bare-column fast paths (<see cref="ExpressionProgram.TryAsDirectColumn"/> and
/// <see cref="ExpressionProgram.TryAsDirectTupleColumn"/>, <c>Perf-9</c>), general <see cref="ExpressionEvaluator"/>
/// evaluation, <see cref="SelectProjectionCoercer"/> ACE coercion, and full 5-flag <see cref="ColumnSemanticFlags"/>
/// propagation (<c>C-8</c>; Master Plan §5.3).
/// </summary>
public sealed class ProjectOp : IPhysicalOperator
{
    private enum ProjectionKind : byte
    {
        GeneralExpression = 0,
        DirectTupleColumn = 1,
        DirectCoveringColumn = 2,
        DirectBaseColumn = 3,
    }

    private readonly struct ColumnPlan
    {
        public required ProjectionKind Kind { get; init; }
        public required int DirectTupleIndex { get; init; }
        public required ColumnBinding DirectColumn { get; init; }
        public required ResultColumn? ResultColumn { get; init; }
        public required int? EffectiveFieldType { get; init; }
        public required ColumnSemanticFlags FixedFlags { get; init; }
    }

    private readonly IPhysicalOperator _child;
    private readonly TupleSchema _outputSchema;
    private readonly ImmutableArray<ExpressionProgram> _projectionPrograms;
    private readonly IReadOnlyList<ResultColumn>? _resultColumns;
    private readonly int?[]? _effectiveFieldTypes;
    private readonly TableDefinition? _table;
    private readonly RowReader? _externalReader;
    private readonly IReadOnlyDictionary<int, int>? _coveringPhysicalToSlot;
    private readonly bool _childCarriesComplexSlots;
    private readonly ColumnPlan[] _columnPlans;

    private ExpressionEvaluator?[]? _evaluators;
    private SelectProjectionCoercer.ConditionalEvaluators?[]? _conditionalEvaluators;
    private RowReader? _ownedReader;
    private RowReader? _activeReader;
    private OperatorExpressionRow? _evalRow;
    private bool _disposed;

    public ProjectOp(
        PhysicalPlanNode metadata,
        IPhysicalOperator child,
        TupleSchema outputSchema,
        ImmutableArray<ExpressionProgram> projectionPrograms,
        IReadOnlyList<ResultColumn>? resultColumns = null,
        int?[]? effectiveFieldTypes = null,
        TableDefinition? table = null,
        RowReader? sharedReader = null,
        IReadOnlyDictionary<int, int>? coveringPhysicalToSlot = null,
        bool childCarriesComplexSlots = false)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(child);
        ArgumentNullException.ThrowIfNull(outputSchema);
        Metadata = metadata;
        _child = child;
        _outputSchema = outputSchema;
        _projectionPrograms = projectionPrograms.IsDefault ? ImmutableArray<ExpressionProgram>.Empty : projectionPrograms;
        _resultColumns = resultColumns;
        _effectiveFieldTypes = effectiveFieldTypes;
        _table = table;
        _externalReader = sharedReader;
        _coveringPhysicalToSlot = coveringPhysicalToSlot;
        _childCarriesComplexSlots = childCarriesComplexSlots;
        _columnPlans = BuildColumnPlans();
    }

    public PhysicalPlanNode Metadata { get; }

    public TupleSchema OutputSchema => _outputSchema;

    /// <summary>Count of columns using the zero-VM bare-column fast path (<c>Perf-9</c>).</summary>
    public int DirectFastPathColumnCount
    {
        get
        {
            int count = 0;
            for (int i = 0; i < _columnPlans.Length; i++)
            {
                if (_columnPlans[i].Kind != ProjectionKind.GeneralExpression)
                {
                    count++;
                }
            }
            return count;
        }
    }

    private ColumnPlan[] BuildColumnPlans()
    {
        int width = _projectionPrograms.Length;
        var plans = new ColumnPlan[width];
        for (int i = 0; i < width; i++)
        {
            ExpressionProgram prog = _projectionPrograms[i];
            ResultColumn? rc = _resultColumns is not null && i < _resultColumns.Count ? _resultColumns[i] : null;
            int? ft = _effectiveFieldTypes is not null && i < _effectiveFieldTypes.Length
                ? _effectiveFieldTypes[i]
                : rc?.FieldType;
            ColumnSemanticFlags fixedFlags = i < _outputSchema.Width
                ? _outputSchema.Columns[i].FixedFlags
                : ColumnSemanticFlags.None;

            if (rc?.ConditionalPlan is null && prog.TryAsDirectTupleColumn(out int tupleIdx))
            {
                plans[i] = new ColumnPlan
                {
                    Kind = ProjectionKind.DirectTupleColumn,
                    DirectTupleIndex = tupleIdx,
                    DirectColumn = default,
                    ResultColumn = rc,
                    EffectiveFieldType = ft,
                    FixedFlags = fixedFlags,
                };
            }
            else if (rc?.ConditionalPlan is null
                && prog.TryAsDirectColumn(out ColumnBinding col)
                && col.Source == 0
                && _coveringPhysicalToSlot is not null
                && _coveringPhysicalToSlot.TryGetValue(col.Column.PhysicalNumber, out int covSlot))
            {
                plans[i] = new ColumnPlan
                {
                    Kind = ProjectionKind.DirectCoveringColumn,
                    DirectTupleIndex = covSlot,
                    DirectColumn = col,
                    ResultColumn = rc,
                    EffectiveFieldType = ft,
                    FixedFlags = fixedFlags | ColumnSemanticFlags.StoredField | FlagsForColumn(col.Column),
                };
            }
            else if (rc?.ConditionalPlan is null
                && prog.TryAsDirectColumn(out ColumnBinding baseCol)
                && baseCol.Source == 0
                && baseCol.Column.CalculatedResultType is null
                && baseCol.Column.TypeCode is NativeTypes.Boolean or NativeTypes.Byte or NativeTypes.Integer
                    or NativeTypes.Long or NativeTypes.BigInt or NativeTypes.Currency or NativeTypes.Single
                    or NativeTypes.Double or NativeTypes.DateTime)
            {
                plans[i] = new ColumnPlan
                {
                    Kind = ProjectionKind.DirectBaseColumn,
                    DirectTupleIndex = -1,
                    DirectColumn = baseCol,
                    ResultColumn = rc,
                    EffectiveFieldType = ft,
                    FixedFlags = fixedFlags | ColumnSemanticFlags.StoredField | FlagsForColumn(baseCol.Column),
                };
            }
            else
            {
                plans[i] = new ColumnPlan
                {
                    Kind = ProjectionKind.GeneralExpression,
                    DirectTupleIndex = -1,
                    DirectColumn = default,
                    ResultColumn = rc,
                    EffectiveFieldType = ft,
                    FixedFlags = fixedFlags,
                };
            }
        }
        return plans;
    }

    internal static ColumnSemanticFlags FlagsForColumn(ColumnDescriptor col) => col.TypeCode switch
    {
        NativeTypes.Boolean => ColumnSemanticFlags.Boolean,
        NativeTypes.Guid => ColumnSemanticFlags.Guid,
        NativeTypes.ExtendedDateTime => ColumnSemanticFlags.ExtendedDateTime,
        _ => ColumnSemanticFlags.None,
    };

    public bool Open(PhysicalExecutionContext context, out SqlFailure? failure)
    {
        failure = null;
        if (!_child.Open(context, out failure))
        {
            return false;
        }

        DisposeEvaluators();
        int width = _columnPlans.Length;
        _evaluators = new ExpressionEvaluator?[width];
        _conditionalEvaluators = new SelectProjectionCoercer.ConditionalEvaluators?[width];
        bool needsBaseReader = false;

        for (int i = 0; i < width; i++)
        {
            ColumnPlan cp = _columnPlans[i];
            if (cp.Kind == ProjectionKind.DirectBaseColumn)
            {
                needsBaseReader = true;
            }
            else if (cp.Kind == ProjectionKind.GeneralExpression)
            {
                _evaluators[i] = _projectionPrograms[i].CreateEvaluator();
                if (cp.ResultColumn?.ConditionalPlan is { } condPlan)
                {
                    _conditionalEvaluators[i] = new SelectProjectionCoercer.ConditionalEvaluators(condPlan);
                    needsBaseReader = true;
                }
                else if (_projectionPrograms[i].Fields.Count > 0)
                {
                    needsBaseReader = true;
                }
            }
        }

        _evalRow = new OperatorExpressionRow(context);
        if (needsBaseReader)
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
            failure = SqlFailure.Canceled(SqlPhase.Read);
            return PullStatus.Failure;
        }
        if (_evaluators is null || _evalRow is null)
        {
            return PullStatus.End;
        }

        PullStatus childStatus = _child.PullNext(context, out PhysicalRow input, out failure);
        if (childStatus != PullStatus.Row)
        {
            return childStatus;
        }

        PlanOperatorExecutionCounters? counters = context.TryCounters(Metadata.OperatorId);
        counters?.AddInputOccurrences(1);

        int width = _columnPlans.Length;
        var values = new NativeVariant[width];
        var flags = new ColumnSemanticFlags[width];

        if (!ProjectRowInto(context, in input, values, flags, out failure))
        {
            CoveringIndexKeyDecoder.ClearDecoded(values);
            if (input.MaterializedValues is not null)
            {
                CoveringIndexKeyDecoder.ClearDecoded(input.MaterializedValues);
            }
            return PullStatus.Failure;
        }

        if (input.MaterializedValues is not null)
        {
            CoveringIndexKeyDecoder.ClearDecoded(input.MaterializedValues);
        }

        counters?.AddOutputOccurrences(1);
        RowId outRowId = Metadata.Contract.Provenance.RequiresBaseRowIds ? input.PrimaryRowId : default;
        row = PhysicalRow.FromValues(values, input.OrderToken, outRowId, flags);
        if (Metadata.Contract.Provenance.RequiresBaseRowIds && input.TupleRowIds is not null)
        {
            row.TupleRowIds = input.TupleRowIds;
        }
        return PullStatus.Row;
    }

    public PullStatus PullBatch(PhysicalExecutionContext context, ref RowBatch batch, out SqlFailure? failure)
    {
        if (batch.ColumnWidth < _columnPlans.Length)
        {
            throw new ArgumentException(
                $"RowBatch.ColumnWidth ({batch.ColumnWidth}) must be >= projection column count ({_columnPlans.Length}).",
                nameof(batch));
        }
        batch.Clear();
        failure = null;
        if (context.CancellationToken.IsCancellationRequested)
        {
            failure = SqlFailure.Canceled(SqlPhase.Read);
            return PullStatus.Failure;
        }
        if (_evaluators is null || _evalRow is null)
        {
            return PullStatus.End;
        }

        int cap = batch.Capacity;
        int width = _columnPlans.Length;
        PlanOperatorExecutionCounters? counters = context.TryCounters(Metadata.OperatorId);

        for (int i = 0; i < cap; i++)
        {
            PullStatus childStatus = _child.PullNext(context, out PhysicalRow input, out failure);
            if (childStatus == PullStatus.Failure)
            {
                batch.Clear();
                return PullStatus.Failure;
            }
            if (childStatus == PullStatus.End)
            {
                return batch.Count > 0 ? PullStatus.Row : PullStatus.End;
            }

            counters?.AddInputOccurrences(1);
            RowId outRowId = Metadata.Contract.Provenance.RequiresBaseRowIds ? input.PrimaryRowId : default;
            int slot = batch.AllocateSlot(outRowId, input.OrderToken);
            Span<NativeVariant> dstVals = batch.MutableRowValues(slot);
            Span<ColumnSemanticFlags> dstFlags = batch.HasFlags ? batch.MutableRowFlags(slot) : Span<ColumnSemanticFlags>.Empty;

            bool ok = ProjectRowInto(context, in input, dstVals, dstFlags, out failure);
            if (input.MaterializedValues is not null)
            {
                CoveringIndexKeyDecoder.ClearDecoded(input.MaterializedValues);
            }
            if (!ok)
            {
                batch.Clear();
                return PullStatus.Failure;
            }
            counters?.AddOutputOccurrences(1);
        }

        return PullStatus.Row;
    }

    private bool ProjectRowInto(
        PhysicalExecutionContext context,
        in PhysicalRow input,
        Span<NativeVariant> dstValues,
        Span<ColumnSemanticFlags> dstFlags,
        out SqlFailure? failure)
    {
        failure = null;
        if (_activeReader is not null && input.PrimaryRowId != default)
        {
            _activeReader.Position(input.PrimaryRowId);
        }
        if (_childCarriesComplexSlots)
        {
            _evalRow!.BindComplex(input.MaterializedValues, input.MaterializedFlags);
        }
        else
        {
            _evalRow!.BindTuple(input.MaterializedValues, input.MaterializedFlags);
        }

        BoundSelect bound = context.BoundSelect;
        int width = _columnPlans.Length;
        for (int c = 0; c < width; c++)
        {
            ColumnPlan cp = _columnPlans[c];
            NativeVariant rawValue;
            ColumnSemanticFlags rawFlags;

            switch (cp.Kind)
            {
                case ProjectionKind.DirectTupleColumn:
                case ProjectionKind.DirectCoveringColumn:
                {
                    int srcIdx = cp.DirectTupleIndex;
                    if (input.MaterializedValues is null || (uint)srcIdx >= (uint)input.MaterializedValues.Length)
                    {
                        rawValue = new NativeVariant { Vt = (ushort)VarType.Null };
                        rawFlags = cp.FixedFlags;
                    }
                    else
                    {
                        rawValue = input.MaterializedValues[srcIdx];
                        rawFlags = input.MaterializedFlags is not null && (uint)srcIdx < (uint)input.MaterializedFlags.Length
                            ? input.MaterializedFlags[srcIdx] | cp.FixedFlags
                            : cp.FixedFlags;
                        if (rawValue.Vt is (ushort)VarType.Null or (ushort)VarType.Empty)
                        {
                            rawFlags &= ~ColumnSemanticFlags.Guid;
                        }
                    }
                    if (cp.ResultColumn is { } rc)
                    {
                        if (!SelectProjectionCoercer.TryCoerceProjectedColumn(
                            rc,
                            cp.EffectiveFieldType,
                            rawValue,
                            rawFlags,
                            bound,
                            SqlPhase.Read,
                            allowDomainExtendedDateTimeText: rc.IsDomainFunctionCall,
                            out dstValues[c],
                            out ColumnSemanticFlags coercedFlags,
                            out failure))
                        {
                            return false;
                        }
                        if (!dstFlags.IsEmpty)
                        {
                            dstFlags[c] = coercedFlags;
                        }
                    }
                    else
                    {
                        dstValues[c] = SelectValues.Copy(rawValue);
                        if (!dstFlags.IsEmpty)
                        {
                            dstFlags[c] = rawFlags;
                        }
                    }
                    break;
                }

                case ProjectionKind.DirectBaseColumn:
                {
                    if (!TryReadDirectBaseScalar(_activeReader!, cp.DirectColumn.Column, out rawValue, out failure))
                    {
                        return false;
                    }
                    rawFlags = cp.FixedFlags;
                    if (rawValue.Vt is (ushort)VarType.Null or (ushort)VarType.Empty)
                    {
                        rawFlags &= ~ColumnSemanticFlags.Guid;
                    }
                    dstValues[c] = rawValue; // Direct scalar value types have no unmanaged pointers to copy.
                    if (!dstFlags.IsEmpty)
                    {
                        dstFlags[c] = rawFlags;
                    }
                    break;
                }

                default:
                {
                    ExpressionEvaluator eval = _evaluators![c]!;
                    SelectProjectionCoercer.ConditionalEvaluators? ce = _conditionalEvaluators![c];
                    if (!SelectProjectionCoercer.TryEvaluateWithEvaluator(
                        eval,
                        ce,
                        _evalRow!,
                        bound.Context,
                        SqlPhase.Read,
                        bound.Source,
                        out rawValue,
                        out rawFlags,
                        out failure))
                    {
                        return false;
                    }
                    if (cp.ResultColumn is { } rc)
                    {
                        if (!SelectProjectionCoercer.TryCoerceProjectedColumn(
                            rc,
                            cp.EffectiveFieldType,
                            rawValue,
                            rawFlags,
                            bound,
                            SqlPhase.Read,
                            allowDomainExtendedDateTimeText: rc.IsDomainFunctionCall,
                            out dstValues[c],
                            out ColumnSemanticFlags coercedFlags,
                            out failure))
                        {
                            return false;
                        }
                        if (!dstFlags.IsEmpty)
                        {
                            dstFlags[c] = coercedFlags;
                        }
                    }
                    else
                    {
                        dstValues[c] = SelectValues.Copy(rawValue);
                        if (!dstFlags.IsEmpty)
                        {
                            dstFlags[c] = rawFlags | cp.FixedFlags;
                        }
                    }
                    break;
                }
            }
        }
        return true;
    }

    private static bool TryReadDirectBaseScalar(
        RowReader reader,
        ColumnDescriptor column,
        out NativeVariant value,
        out SqlFailure? failure)
    {
        failure = null;
        FieldResult read = reader.Read(column);
        if (!read.Succeeded)
        {
            if (read.Failure is { } rf)
            {
                failure = SqlFailure.Open(SqlPhase.Read, "NotModelled.Storage", rf.ToString());
            }
            else
            {
                failure = SqlFailure.Ace(SqlPhase.Read, 3167, "Record is deleted.");
            }
            value = default;
            return false;
        }
        NativeValue nv = read.Value;
        if (nv.Kind == NativeKind.Null)
        {
            value = new NativeVariant { Vt = (ushort)VarType.Null };
            return true;
        }
        value = column.TypeCode switch
        {
            NativeTypes.Boolean => new NativeVariant { Vt = (ushort)VarType.Bool, Int64 = nv.Boolean ? -1 : 0 },
            NativeTypes.Byte => new NativeVariant { Vt = (ushort)VarType.UI1, Int64 = (byte)nv.Integer },
            NativeTypes.Integer => new NativeVariant { Vt = (ushort)VarType.I2, Int64 = (short)nv.Integer },
            NativeTypes.Long => new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (int)nv.Integer },
            NativeTypes.BigInt => new NativeVariant { Vt = (ushort)VarType.I8, Int64 = nv.Integer },
            NativeTypes.Currency => new NativeVariant { Vt = (ushort)VarType.Currency, Int64 = nv.Integer },
            NativeTypes.Single => new NativeVariant { Vt = (ushort)VarType.R4, Int64 = (uint)nv.Bits },
            NativeTypes.Double => new NativeVariant { Vt = (ushort)VarType.R8, Int64 = (long)nv.Bits },
            NativeTypes.DateTime => new NativeVariant { Vt = (ushort)VarType.Date, Int64 = (long)nv.Bits },
            _ => new NativeVariant { Vt = (ushort)VarType.Null },
        };
        return true;
    }

    private void DisposeEvaluators()
    {
        if (_evaluators is not null)
        {
            for (int i = 0; i < _evaluators.Length; i++)
            {
                _evaluators[i]?.Dispose();
            }
            _evaluators = null;
        }
        if (_conditionalEvaluators is not null)
        {
            for (int i = 0; i < _conditionalEvaluators.Length; i++)
            {
                _conditionalEvaluators[i]?.Dispose();
            }
            _conditionalEvaluators = null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        DisposeEvaluators();
        _ownedReader?.Dispose();
        _ownedReader = null;
        _activeReader = null;
        _child.Dispose();
    }
}
