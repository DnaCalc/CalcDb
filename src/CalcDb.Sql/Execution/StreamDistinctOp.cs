using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Sql.Planning;
using CalcDb.Sql.Spill;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Execution;

/// <summary>
/// <c>O(1)</c>-memory streaming deduplication operator implementing <see cref="IPhysicalOperator"/> when the child's
/// <see cref="PhysicalPlanNode.DeliveredOrder"/> already groups equal <c>DISTINCT</c> keys together
/// (e.g. an index scan / covering index scan / sort ordered on the distinct key columns; Master Plan §§5.3–5.4, Wave R6).
/// <para>
/// Retains only the single most recently emitted distinct key tuple (<c>_prevKeys</c>), performs zero hashing or
/// full-input buffering, and enforces direct Memo <c>&gt; 255</c> ACE <c>3163</c>/<c>3049</c> checks and
/// <see cref="RelationalOrder"/> / GUID / collation equality.
/// </para>
/// </summary>
public sealed class StreamDistinctOp : IPhysicalOperator
{
    private readonly IPhysicalOperator _child;
    private readonly BoundSelect _bound;
    private readonly TableDefinition? _table;
    private readonly RowReader? _externalReader;
    private readonly int?[]? _effectiveFieldTypes;
    private readonly bool _childCarriesComplexSlots;
    private readonly bool _childMaterializesValues;

    private RowReader? _ownedReader;
    private RowReader? _activeReader;
    private OperatorExpressionRow? _evalRow;
    private SqlKeyComparer? _comparer;
    private NativeVariant[]? _prevKeys;
    private NativeVariant[]? _curKeys;
    private bool _hasPrev;
    private bool _opened;
    private bool _disposed;

    public StreamDistinctOp(
        PhysicalPlanNode metadata,
        IPhysicalOperator child,
        BoundSelect bound,
        TableDefinition? table = null,
        RowReader? sharedReader = null,
        int?[]? effectiveFieldTypes = null,
        bool childCarriesComplexSlots = false,
        bool childMaterializesValues = false)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(child);
        ArgumentNullException.ThrowIfNull(bound);
        Metadata = metadata;
        _child = child;
        _bound = bound;
        _table = table;
        _externalReader = sharedReader;
        _effectiveFieldTypes = effectiveFieldTypes;
        _childCarriesComplexSlots = childCarriesComplexSlots;
        _childMaterializesValues = childMaterializesValues;
    }

    public PhysicalPlanNode Metadata { get; }

    public long InputRowCount { get; private set; }

    public long DistinctRowCount { get; private set; }

    public bool Open(PhysicalExecutionContext context, out SqlFailure? failure)
    {
        ArgumentNullException.ThrowIfNull(context);
        ObjectDisposedException.ThrowIf(_disposed, this);
        ResetExecutionState();
        failure = null;

        if (!_child.Open(context, out failure))
        {
            return false;
        }

        if (_table is not null && !_childMaterializesValues)
        {
            if (_externalReader is not null)
            {
                _activeReader = _externalReader;
            }
            else
            {
                RowReader? opened = context.Database.OpenRows(_table, out string? storageFail);
                if (opened is null)
                {
                    failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", storageFail ?? "the table cannot be read");
                    return false;
                }
                opened.QueryTextRoundTrip = context.QueryTextRoundTrip;
                _ownedReader = opened;
                _activeReader = opened;
            }
        }

        _evalRow = new OperatorExpressionRow(context);
        _evalRow.BindReader(_activeReader);

        int width = _bound.ColumnList.Count;
        SqlKeyColumnSpec[] keySpecs = Family2ExecutionHelpers.BuildResultColumnKeySpecs(_bound, width);
        _comparer = new SqlKeyComparer(_bound.Context.DatabaseOrder, keySpecs, useCompositeIndexKeys: false);
        _prevKeys = width > 0 ? new NativeVariant[width] : [];
        _curKeys = width > 0 ? new NativeVariant[width] : [];
        _hasPrev = false;
        _opened = true;
        context.MarkOperatorExecuted(Metadata.OperatorId);
        return true;
    }

    public PullStatus PullNext(PhysicalExecutionContext context, out PhysicalRow row, out SqlFailure? failure)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        failure = null;
        if (!_opened)
        {
            row = default;
            failure = SqlFailure.Open(SqlPhase.Fetch, "InvalidState", "StreamDistinctOp has not been opened.");
            return PullStatus.Failure;
        }

        int width = _bound.ColumnList.Count;
        while (true)
        {
            if (context.CancellationToken.IsCancellationRequested)
            {
                row = default;
                failure = SqlFailure.Canceled(SqlPhase.Fetch);
                return PullStatus.Failure;
            }

            PullStatus st = _child.PullNext(context, out PhysicalRow candidate, out failure);
            if (st != PullStatus.Row)
            {
                row = default;
                return st;
            }

            InputRowCount++;
            if (width == 0)
            {
                if (_hasPrev)
                {
                    ReleasePhysicalRowValues(ref candidate);
                    continue;
                }
                _hasPrev = true;
                DistinctRowCount++;
                row = candidate;
                return PullStatus.Row;
            }

            if (!EvaluateDistinctKeys(candidate, width, _curKeys!, context.IsSubquery, out failure))
            {
                ReleasePhysicalRowValues(ref candidate);
                Family2ExecutionHelpers.ClearProbe(_curKeys!, width);
                row = default;
                return PullStatus.Failure;
            }

            if (_hasPrev)
            {
                if (!_comparer!.TryAreSqlKeysEqual(_prevKeys!, _curKeys!, out bool same, out failure))
                {
                    ReleasePhysicalRowValues(ref candidate);
                    Family2ExecutionHelpers.ClearProbe(_curKeys!, width);
                    row = default;
                    return PullStatus.Failure;
                }
                if (same)
                {
                    ReleasePhysicalRowValues(ref candidate);
                    Family2ExecutionHelpers.ClearProbe(_curKeys!, width);
                    continue;
                }
                // Distinct key changed: release previous single key tuple and swap buffers (O(1) memory).
                Family2ExecutionHelpers.ClearProbe(_prevKeys!, width);
            }

            (_prevKeys, _curKeys) = (_curKeys, _prevKeys);
            _hasPrev = true;
            DistinctRowCount++;
            row = candidate;
            return PullStatus.Row;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        ResetExecutionState();
        _child.Dispose();
    }

    private bool EvaluateDistinctKeys(
        in PhysicalRow row,
        int width,
        NativeVariant[] dest,
        bool isDerivedOrSubquery,
        out SqlFailure? failure)
    {
        failure = null;
        if (row.MaterializedValues is { } matVals && !_childCarriesComplexSlots && matVals.Length >= width)
        {
            for (int c = 0; c < width; c++)
            {
                NativeVariant v = SelectValues.Copy(matVals[c]);
                if (HashDistinctOp.CheckDirectMemoOverflow(_bound, c, v, isDerivedOrSubquery, out failure))
                {
                    SelectValues.Clear(ref v);
                    Family2ExecutionHelpers.ClearProbe(dest, c);
                    return false;
                }
                dest[c] = v;
            }
            return true;
        }

        if (_activeReader is not null && row.PrimaryRowId != default)
        {
            _activeReader.Position(row.PrimaryRowId);
        }
        if (_childCarriesComplexSlots)
        {
            _evalRow!.BindComplex(row.MaterializedValues, row.MaterializedFlags);
        }
        else if (row.MaterializedValues is not null)
        {
            _evalRow!.BindTuple(row.MaterializedValues, row.MaterializedFlags);
        }

        _columnEvaluators ??= new SelectProjectionCoercer.ColumnEvaluatorSet(_bound.ColumnList);
        for (int c = 0; c < width; c++)
        {
            if (!Family2ExecutionHelpers.EvaluateStandaloneProjectedColumn(_bound, c, _effectiveFieldTypes, _evalRow!, _columnEvaluators, SqlPhase.Open, out NativeVariant v, out failure))
            {
                Family2ExecutionHelpers.ClearProbe(dest, c);
                return false;
            }
            if (HashDistinctOp.CheckDirectMemoOverflow(_bound, c, v, isDerivedOrSubquery, out failure))
            {
                SelectValues.Clear(ref v);
                Family2ExecutionHelpers.ClearProbe(dest, c);
                return false;
            }
            dest[c] = v;
        }
        return true;
    }

    private static void ReleasePhysicalRowValues(ref PhysicalRow row)
    {
        if (row.MaterializedValues is { } vals)
        {
            for (int i = 0; i < vals.Length; i++)
            {
                SelectValues.Clear(ref vals[i]);
            }
            row.MaterializedValues = null;
        }
    }

    private SelectProjectionCoercer.ColumnEvaluatorSet? _columnEvaluators;

    private void ResetExecutionState()
    {
        _columnEvaluators?.Dispose();
        _columnEvaluators = null;
        if (_prevKeys is not null)
        {
            Family2ExecutionHelpers.ClearProbe(_prevKeys, _prevKeys.Length);
            _prevKeys = null;
        }
        if (_curKeys is not null)
        {
            Family2ExecutionHelpers.ClearProbe(_curKeys, _curKeys.Length);
            _curKeys = null;
        }
        _hasPrev = false;
        _comparer = null;

        _ownedReader?.Dispose();
        _ownedReader = null;
        _activeReader = null;
        _evalRow = null;

        InputRowCount = 0;
        DistinctRowCount = 0;
        _opened = false;
    }
}
