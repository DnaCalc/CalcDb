using System.Buffers;

using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Sql.Planning;
using CalcDb.Sql.Spill;
using CalcDb.Values;

namespace CalcDb.Sql.Execution;

/// <summary>
/// Streaming Family 3 live Indexed Nested-Loop Join (<c>INLJ</c>) <see cref="IPhysicalOperator"/> supporting BOTH
/// base-table outer AND <b>derived/filtered outer</b> inputs (e.g. 880 rows from <see cref="DerivedScopeOp"/>
/// driving 880 B-tree seeks directly into a 10k–447k-row indexed inner table with <b>ZERO full inner scan</b>;
/// Book v1.3 II-11 §§3, 4, 33, Master Plan §5.3, Wave R7).
/// <para>
/// Supports <c>INNER</c>, <c>LEFT</c>, <c>SEMI</c>, and <c>ANTI</c> (plus <c>RIGHT</c> via swapped outer/inner),
/// single-column and compound-prefix B-tree seeks via <see cref="IndexNavigator"/> + <see cref="IndexKeys"/>,
/// safe cross-numeric coercions without silent truncation, and <c>Text</c> General/Database collation seeks with
/// R-SORT-3 shortened-key fallback and exact predicate re-verification. Zero <c>PairBudget</c> cap.
/// </para>
/// </summary>
public sealed class IndexedNestedLoopJoinOp : IPhysicalOperator
{
    private readonly IPhysicalOperator _outerInput;
    private readonly LogicalJoinKind _joinKind;
    private readonly TableDefinition _innerTable;
    private readonly PhysicalIndex _innerIndex;
    private readonly int _innerSlot;
    private readonly int _totalSources;
    private readonly int _outerSingleSlot;
    private readonly IReadOnlyList<PureEquiJoinKeyPair> _prefixKeyPairs;
    private readonly IReadOnlyList<PureEquiJoinKeyPair> _extraKeyPairs;
    private readonly FieldKeyCodec[] _prefixCodecs;
    private readonly ColumnDescriptor[] _prefixInnerCols;
    private readonly bool[] _prefixAscending;
    private readonly bool _exactFullIndexKey;
    private readonly bool _needsExactKeyRecheck;
    private readonly RowReader?[] _readers;
    private readonly List<NativeVariant[]>?[]? _joinedDerived;
    private readonly SqlKeyComparer _recheckComparer;
    private readonly JoinTuplePredicate? _residualPredicate;
    private readonly ExpressionProgram? _innerPredicateProgram;
    private readonly bool _deferInnerPredicateErrors;

    private IndexNavigator? _nav;
    private ExpressionEvaluator? _innerPredicateEvaluator;
    private OperatorExpressionRow? _innerEvalRow;
    private bool _hasCurrentOuter;
    private readonly RowId?[] _outerTupleScratch;
    private readonly RowId?[] _probeTuple;
    private IndexPosition? _currentIndexPos;
    private byte[]? _keyScratch;
    private int _encodedPrefixLen;
    private NativeVariant[] _outerKeyBuf = [];
    private bool[] _outerKeyOwned = [];
    private NativeVariant[] _innerKeyBuf = [];
    private bool[] _innerKeyOwned = [];
    private uint[] _seenTypeMasks = [];
    private bool _matchedCurrentOuter;
    private bool _activeIndexScan;
    private long _seekCount;
    private long _orderToken;
    private bool _eof;
    private bool _needsFallback;
    private bool _disposed;

    internal IndexedNestedLoopJoinOp(
        PhysicalPlanNode metadata,
        IPhysicalOperator outerInput,
        LogicalJoinKind joinKind,
        TableDefinition innerTable,
        PhysicalIndex innerIndex,
        int innerSlot,
        int totalSources,
        IReadOnlyList<PureEquiJoinKeyPair> prefixKeyPairs,
        IReadOnlyList<PureEquiJoinKeyPair> extraKeyPairs,
        FieldKeyCodec[] prefixCodecs,
        ColumnDescriptor[] prefixInnerCols,
        bool[] prefixAscending,
        SqlKeyComparer recheckComparer,
        RowReader?[] readers,
        List<NativeVariant[]>?[]? joinedDerived = null,
        int outerSingleSlot = -1,
        JoinTuplePredicate? residualPredicate = null,
        ExpressionProgram? innerPredicateProgram = null,
        bool deferInnerPredicateErrors = true)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(outerInput);
        ArgumentNullException.ThrowIfNull(innerTable);
        ArgumentNullException.ThrowIfNull(innerIndex);
        ArgumentNullException.ThrowIfNull(prefixKeyPairs);
        ArgumentNullException.ThrowIfNull(extraKeyPairs);
        ArgumentNullException.ThrowIfNull(prefixCodecs);
        ArgumentNullException.ThrowIfNull(prefixInnerCols);
        ArgumentNullException.ThrowIfNull(prefixAscending);
        ArgumentNullException.ThrowIfNull(recheckComparer);
        ArgumentNullException.ThrowIfNull(readers);

        Metadata = metadata;
        _outerInput = outerInput;
        _joinKind = joinKind;
        _innerTable = innerTable;
        _innerIndex = innerIndex;
        _innerSlot = innerSlot;
        _totalSources = Math.Max(1, totalSources);
        _outerSingleSlot = outerSingleSlot;
        _prefixKeyPairs = prefixKeyPairs;
        _extraKeyPairs = extraKeyPairs;
        _prefixCodecs = prefixCodecs;
        _prefixInnerCols = prefixInnerCols;
        _prefixAscending = prefixAscending;
        _exactFullIndexKey = prefixKeyPairs.Count == innerIndex.Columns.Count;
        _recheckComparer = recheckComparer;
        _readers = readers;
        _joinedDerived = joinedDerived;
        _residualPredicate = residualPredicate;
        _innerPredicateProgram = innerPredicateProgram;
        _deferInnerPredicateErrors = deferInnerPredicateErrors;
        _outerTupleScratch = new RowId?[_totalSources];
        _probeTuple = new RowId?[_totalSources];

        bool recheck = extraKeyPairs.Count > 0;
        for (int i = 0; i < prefixInnerCols.Length; i++)
        {
            byte tc = prefixInnerCols[i].TypeCode;
            if (tc is NativeTypes.Text or NativeTypes.Single or NativeTypes.Double or NativeTypes.DateTime or NativeTypes.Numeric)
            {
                recheck = true;
                break;
            }
        }
        _needsExactKeyRecheck = recheck;
    }

    public PhysicalPlanNode Metadata { get; }

    /// <summary>Exact number of B-tree <c>LowerBound</c> seeks issued against the inner index.</summary>
    public long SeekCount => _seekCount;

    /// <summary>Always 0: <see cref="IndexedNestedLoopJoinOp"/> never scans the inner base table.</summary>
    public long InnerScanCount => 0;

    /// <summary>True if an outer row encountered an unsupported runtime key (e.g. &gt;508B shortened text or incompatible type).</summary>
    public bool NeedsScalarFallback => _needsFallback;

    public bool Open(PhysicalExecutionContext context, out SqlFailure? failure)
    {
        ArgumentNullException.ThrowIfNull(context);
        failure = null;
        ResetBuffers();

        if (!_outerInput.Open(context, out failure))
        {
            return false;
        }

        _nav = context.Database.OpenIndex(_innerTable, _innerIndex, out string? indexFailure);
        if (indexFailure is not null)
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", indexFailure);
            return false;
        }
        if (_nav is null)
        {
            _needsFallback = true;
            failure = SqlFailure.Open(SqlPhase.Open, "Inlj.FallbackRequired", $"Index #{_innerIndex.Number} on '{Metadata.SourceName}' could not be opened.");
            return false;
        }

        int totalKeys = _prefixKeyPairs.Count + _extraKeyPairs.Count;
        _outerKeyBuf = new NativeVariant[totalKeys];
        _outerKeyOwned = new bool[totalKeys];
        _innerKeyBuf = new NativeVariant[totalKeys];
        _innerKeyOwned = new bool[totalKeys];
        _seenTypeMasks = new uint[totalKeys];
        _keyScratch ??= ArrayPool<byte>.Shared.Rent(1024);
        _seekCount = 0;
        _orderToken = 0;
        _eof = false;
        _needsFallback = false;

        _innerPredicateEvaluator?.Dispose();
        if (_innerPredicateProgram is not null && _readers[_innerSlot] is { } innerRdr)
        {
            _innerPredicateEvaluator = _innerPredicateProgram.CreateEvaluator();
            _innerEvalRow = new OperatorExpressionRow(context);
            _innerEvalRow.BindReader(innerRdr);
        }
        else
        {
            _innerPredicateEvaluator = null;
            _innerEvalRow = null;
        }

        context.MarkOperatorExecuted(Metadata.OperatorId);
        return true;
    }

    public PullStatus PullNext(PhysicalExecutionContext context, out PhysicalRow row, out SqlFailure? failure)
    {
        failure = null;
        if (_eof)
        {
            row = default;
            return PullStatus.End;
        }

        IndexNavigator nav = _nav!;
        bool isOuterPreserving = _joinKind is LogicalJoinKind.Left or LogicalJoinKind.Right;
        bool isSemi = _joinKind == LogicalJoinKind.Semi;
        bool isAnti = _joinKind == LogicalJoinKind.Anti;
        int loopSteps = 0;

        while (true)
        {
            if ((++loopSteps & 4095) == 0 && context.CancellationToken.IsCancellationRequested)
            {
                failure = SqlFailure.Canceled(SqlPhase.Open);
                row = default;
                return PullStatus.Failure;
            }

            // 1. Continue walking matching index entries for the active outer row.
            if (_activeIndexScan && _hasCurrentOuter)
            {
                ReadOnlySpan<byte> prefixSpan = _keyScratch.AsSpan(0, _encodedPrefixLen);
                KeyBound stopBound = _exactFullIndexKey ? default : KeyBound.After(prefixSpan);
                int dupSteps = 0;

                while (_currentIndexPos is { } at)
                {
                    if ((++dupSteps & 4095) == 0 && context.CancellationToken.IsCancellationRequested)
                    {
                        failure = SqlFailure.Canceled(SqlPhase.Open);
                        row = default;
                        return PullStatus.Failure;
                    }

                    if (_exactFullIndexKey)
                    {
                        int? cmp = nav.CompareKey(at, prefixSpan);
                        if (nav.LastFailure is { } nfCmp)
                        {
                            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", nfCmp.Predicate);
                            row = default;
                            return PullStatus.Failure;
                        }
                        if (cmp != 0)
                        {
                            _currentIndexPos = null;
                            break;
                        }
                    }
                    else
                    {
                        bool pastPrefix = nav.IsAtOrAfter(at, stopBound);
                        if (nav.LastFailure is { } nfStop)
                        {
                            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", nfStop.Predicate);
                            row = default;
                            return PullStatus.Failure;
                        }
                        if (pastPrefix)
                        {
                            _currentIndexPos = null;
                            break;
                        }
                    }

                    RowId candidateRow = at.Row;
                    _currentIndexPos = nav.Next(at);
                    if (nav.LastFailure is { } nfNext)
                    {
                        failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", nfNext.Predicate);
                        row = default;
                        return PullStatus.Failure;
                    }

                    BuildProbeTuple(_outerTupleScratch, candidateRow);

                    if (_needsExactKeyRecheck)
                    {
                        if (!VerifyAllEquiKeysExact(_probeTuple, out bool exactMatch, out failure))
                        {
                            row = default;
                            return PullStatus.Failure;
                        }
                        if (!exactMatch)
                        {
                            continue;
                        }
                    }

                    if (_innerPredicateEvaluator is not null)
                    {
                        RowReader innerRdr = _readers[_innerSlot]!;
                        innerRdr.Position(candidateRow);
                        RowTest innerVerdict = FilterOp.TestPredicateRaw(innerRdr, _innerPredicateEvaluator, _innerEvalRow!, context, out ExpressionFailure? innerExprFail);
                        if (innerVerdict == RowTest.NoMatch)
                        {
                            continue;
                        }
                        if (innerVerdict == RowTest.Failed && !_deferInnerPredicateErrors)
                        {
                            if (context.SkipDeletedRows && innerExprFail is { IsNotModelled: false, Number: 3167 })
                            {
                                continue;
                            }
                            SqlPhase errPhase = context.IsSubquery
                                || context.BoundSelect.IsDomainAggregate
                                || _innerPredicateEvaluator.LastFailureWasSubqueryOrDomain
                                ? SqlPhase.Open
                                : SqlPhase.Fetch;
                            string src = context.BoundSelect.Source;
                            failure = innerExprFail is not null
                                ? SqlFailure.Of(innerExprFail, errPhase, src, 0, src.Length)
                                : SqlFailure.Open(errPhase, "NotModelled.WhereFailure", "INLJ inner predicate evaluation failed");
                            row = default;
                            return PullStatus.Failure;
                        }
                    }

                    if (_residualPredicate is not null)
                    {
                        RowTest t = _residualPredicate(_probeTuple, out failure);
                        if (t == RowTest.Failed || failure is not null)
                        {
                            failure ??= SqlFailure.Open(SqlPhase.Open, "NotModelled.OnFailure", "INLJ residual predicate failed");
                            row = default;
                            return PullStatus.Failure;
                        }
                        if (t != RowTest.Match)
                        {
                            continue;
                        }
                    }

                    _matchedCurrentOuter = true;
                    if (isSemi)
                    {
                        _activeIndexScan = false;
                        _currentIndexPos = null;
                        _hasCurrentOuter = false;
                        row = PhysicalRow.FromTuple((RowId?[])_outerTupleScratch.Clone(), _orderToken++);
                        return PullStatus.Row;
                    }
                    if (isAnti)
                    {
                        _activeIndexScan = false;
                        _currentIndexPos = null;
                        _hasCurrentOuter = false;
                        break;
                    }

                    row = PhysicalRow.FromTuple((RowId?[])_probeTuple.Clone(), _orderToken++);
                    return PullStatus.Row;
                }

                // Exhausted all matching index entries for current outer row.
                _activeIndexScan = false;
                if (_hasCurrentOuter)
                {
                    _hasCurrentOuter = false;
                    if (!_matchedCurrentOuter && (isOuterPreserving || isAnti))
                    {
                        row = PhysicalRow.FromTuple((RowId?[])_outerTupleScratch.Clone(), _orderToken++);
                        return PullStatus.Row;
                    }
                }
            }

            // 2. Pull the next outer row.
            Family3ExecutionHelpers.ClearOwnedKeyBuf(_outerKeyBuf, _outerKeyOwned, _outerKeyBuf.Length);
            PullStatus ost = _outerInput.PullNext(context, out PhysicalRow outerPhys, out failure);
            if (ost == PullStatus.Failure)
            {
                row = default;
                return PullStatus.Failure;
            }
            if (ost == PullStatus.End)
            {
                _eof = true;
                row = default;
                return PullStatus.End;
            }

            Family3ExecutionHelpers.FillTupleScratch(in outerPhys, _outerSingleSlot, _outerTupleScratch);
            _hasCurrentOuter = true;
            _matchedCurrentOuter = false;

            // 3. Read outer key values (for both prefix and extra equi-join keys) and encode index seek prefix.
            bool anyNull = false;
            bool impossibleMatch = false;
            int totalKeys = _prefixKeyPairs.Count + _extraKeyPairs.Count;
            for (int k = 0; k < totalKeys; k++)
            {
                PureEquiJoinKeyPair kp = k < _prefixKeyPairs.Count ? _prefixKeyPairs[k] : _extraKeyPairs[k - _prefixKeyPairs.Count];
                if (!Family3ExecutionHelpers.TryReadJoinEndpointVariant(
                    _readers,
                    _joinedDerived,
                    _outerTupleScratch,
                    kp.Outer,
                    kp.Inner.KnownNativeType,
                    ref _seenTypeMasks[k],
                    out _outerKeyBuf[k],
                    out _outerKeyOwned[k]))
                {
                    Family3ExecutionHelpers.ClearOwnedKeyBuf(_outerKeyBuf, _outerKeyOwned, k);
                    _needsFallback = true;
                    failure = SqlFailure.Open(SqlPhase.Open, "Inlj.FallbackRequired", "runtime outer key type incompatible with INLJ");
                    row = default;
                    return PullStatus.Failure;
                }
                if (_outerKeyBuf[k].Vt is (ushort)VarType.Null or (ushort)VarType.Empty)
                {
                    anyNull = true;
                }
            }

            if (!anyNull)
            {
                int pos = 0;
                for (int c = 0; c < _prefixKeyPairs.Count; c++)
                {
                    Family3ExecutionHelpers.SeekKeyEncodeStatus encStatus = Family3ExecutionHelpers.TryEncodeVariantForIndexSeek(
                        in _outerKeyBuf[c],
                        _prefixInnerCols[c],
                        _prefixCodecs[c],
                        _prefixAscending[c],
                        ref _keyScratch!,
                        pos,
                        out int written);
                    if (encStatus == Family3ExecutionHelpers.SeekKeyEncodeStatus.ImpossibleMatch)
                    {
                        impossibleMatch = true;
                        break;
                    }
                    if (encStatus == Family3ExecutionHelpers.SeekKeyEncodeStatus.FallbackRequired)
                    {
                        _needsFallback = true;
                        failure = SqlFailure.Open(SqlPhase.Open, "Inlj.FallbackRequired", "outer key exceeds R-SORT-3 retained prefix or unsupported seek codec");
                        row = default;
                        return PullStatus.Failure;
                    }
                    pos += written;
                }
                _encodedPrefixLen = pos;
                if (!impossibleMatch && _encodedPrefixLen > IndexKeys.RetainedPrefix)
                {
                    _needsFallback = true;
                    failure = SqlFailure.Open(SqlPhase.Open, "Inlj.FallbackRequired", "compound seek prefix exceeds R-SORT-3 retained prefix");
                    row = default;
                    return PullStatus.Failure;
                }
            }

            if (anyNull || impossibleMatch)
            {
                _hasCurrentOuter = false;
                if (isOuterPreserving || isAnti)
                {
                    row = PhysicalRow.FromTuple((RowId?[])_outerTupleScratch.Clone(), _orderToken++);
                    return PullStatus.Row;
                }
                continue;
            }

            // 4. Execute B-tree LowerBound seek (NEVER scanning inner table!).
            _seekCount++;
            _currentIndexPos = nav.LowerBound(KeyBound.Low(_keyScratch.AsSpan(0, _encodedPrefixLen)));
            if (nav.LastFailure is { } nfSeek)
            {
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", nfSeek.Predicate);
                row = default;
                return PullStatus.Failure;
            }
            _activeIndexScan = true;
        }
    }

    private void BuildProbeTuple(RowId?[] outerTuple, RowId innerRowId)
    {
        for (int s = 0; s < _totalSources; s++)
        {
            _probeTuple[s] = outerTuple[s];
        }
        _probeTuple[_innerSlot] = innerRowId;
    }

    private bool VerifyAllEquiKeysExact(RowId?[] candidateTuple, out bool equal, out SqlFailure? failure)
    {
        equal = false;
        failure = null;
        int totalKeys = _prefixKeyPairs.Count + _extraKeyPairs.Count;
        Family3ExecutionHelpers.ClearOwnedKeyBuf(_innerKeyBuf, _innerKeyOwned, totalKeys);
        try
        {
            for (int k = 0; k < totalKeys; k++)
            {
                PureEquiJoinKeyPair kp = k < _prefixKeyPairs.Count ? _prefixKeyPairs[k] : _extraKeyPairs[k - _prefixKeyPairs.Count];
                if (!Family3ExecutionHelpers.TryReadJoinEndpointVariant(
                    _readers,
                    _joinedDerived,
                    candidateTuple,
                    kp.Inner,
                    kp.Outer.KnownNativeType,
                    ref _seenTypeMasks[k],
                    out _innerKeyBuf[k],
                    out _innerKeyOwned[k]))
                {
                    _needsFallback = true;
                    failure = SqlFailure.Open(SqlPhase.Open, "Inlj.FallbackRequired", "runtime inner key incompatible during INLJ verification");
                    return false;
                }
                if (_innerKeyBuf[k].Vt is (ushort)VarType.Null or (ushort)VarType.Empty)
                {
                    equal = false;
                    return true;
                }
            }
            return _recheckComparer.TryAreSqlKeysEqual(_outerKeyBuf, _innerKeyBuf, out equal, out failure);
        }
        finally
        {
            Family3ExecutionHelpers.ClearOwnedKeyBuf(_innerKeyBuf, _innerKeyOwned, totalKeys);
        }
    }

    private void ResetBuffers()
    {
        Family3ExecutionHelpers.ClearOwnedKeyBuf(_outerKeyBuf, _outerKeyOwned, _outerKeyBuf.Length);
        Family3ExecutionHelpers.ClearOwnedKeyBuf(_innerKeyBuf, _innerKeyOwned, _innerKeyBuf.Length);
        _hasCurrentOuter = false;
        _currentIndexPos = null;
        _activeIndexScan = false;
        _matchedCurrentOuter = false;
        _nav = null;
        _innerPredicateEvaluator?.Dispose();
        _innerPredicateEvaluator = null;
        _innerEvalRow = null;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        ResetBuffers();
        if (_keyScratch is not null)
        {
            ArrayPool<byte>.Shared.Return(_keyScratch);
            _keyScratch = null;
        }
        _outerInput.Dispose();
    }
}
