using System.Buffers.Binary;
using System.Globalization;

using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Sql.Specialization;
using CalcDb.Sql.Spill;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Planning;

/// <summary>
/// Byte-exact inverse decoder for lossless Jet 4 / ACE B-tree index keys (Book v1.3 II-05 §4, II-11 §§3.1, 33, W-14 Phase 2).
/// Decodes ONLY provably lossless fixed scalar types (<see cref="CatalogStatisticsProvider.IsLosslessCoveringColumn"/>):
/// <c>Boolean</c>, <c>Byte</c>, <c>Integer</c>, <c>Long</c>, <c>BigInt</c>, <c>Currency</c>, <c>Single</c>,
/// <c>Double</c>, <c>DateTime</c>, and <c>Guid</c>. Refuses lossy <c>Text</c>/<c>Memo</c> and variable/calculated columns.
/// </summary>
public static unsafe class CoveringIndexKeyDecoder
{
    public static bool TryDecodeKeyEntry(
        ReadOnlySpan<byte> keyBytes,
        TableDefinition table,
        PhysicalIndex index,
        Span<NativeVariant> decodedColumns)
    {
        if (decodedColumns.Length < index.Columns.Count)
        {
            return false;
        }
        int offset = 0;
        for (int i = 0; i < index.Columns.Count; i++)
        {
            IndexColumn ic = index.Columns[i];
            ColumnDescriptor? col = CatalogStatisticsProvider.FindColumnByPhysicalNumber(table, ic.PhysicalNumber);
            if (col is null || !CatalogStatisticsProvider.IsLosslessCoveringColumn(col))
            {
                ClearDecoded(decodedColumns[..i]);
                return false;
            }
            if (!TryDecodeSingleField(keyBytes[offset..], col.TypeCode, ic.Ascending, out NativeVariant val, out int consumed))
            {
                ClearDecoded(decodedColumns[..i]);
                return false;
            }
            decodedColumns[i] = val;
            offset += consumed;
        }
        return true;
    }

    public static bool TryDecodeSingleField(
        ReadOnlySpan<byte> slice,
        byte nativeType,
        bool ascending,
        out NativeVariant value,
        out int consumed)
    {
        value = default;
        consumed = 0;
        if (slice.Length < 1)
        {
            return false;
        }

        byte marker = slice[0];
        byte nullMarker = ascending ? (byte)0x00 : (byte)0xFF;
        byte nonNullMarker = ascending ? (byte)0x7F : (byte)0x80;

        if (marker == nullMarker)
        {
            value = new NativeVariant { Vt = (ushort)VarType.Null };
            consumed = 1;
            return true;
        }
        if (marker != nonNullMarker)
        {
            return false;
        }

        if (nativeType == NativeTypes.Guid)
        {
            return TryDecodeGuidField(slice, ascending, out value, out consumed);
        }

        int width = nativeType switch
        {
            NativeTypes.Byte or NativeTypes.Boolean => 1,
            NativeTypes.Integer => 2,
            NativeTypes.Long or NativeTypes.Single => 4,
            NativeTypes.BigInt or NativeTypes.Currency or NativeTypes.Double or NativeTypes.DateTime => 8,
            _ => -1,
        };
        if (width < 0 || slice.Length < 1 + width)
        {
            return false;
        }

        Span<byte> payload = stackalloc byte[8];
        for (int i = 0; i < width; i++)
        {
            payload[i] = ascending ? slice[1 + i] : (byte)~slice[1 + i];
        }
        consumed = 1 + width;

        switch (nativeType)
        {
            case NativeTypes.Byte:
                value = new NativeVariant { Vt = (ushort)VarType.UI1, Int64 = payload[0] };
                return true;

            case NativeTypes.Boolean:
                // IndexKeys encodes True = 0x00, False = 0xFF.
                bool b = payload[0] == 0x00;
                value = new NativeVariant { Vt = (ushort)VarType.Bool, Int64 = b ? -1 : 0 };
                return true;

            case NativeTypes.Integer:
            {
                short i2 = (short)(BinaryPrimitives.ReadUInt16BigEndian(payload) ^ 0x8000);
                value = new NativeVariant { Vt = (ushort)VarType.I2, Int64 = i2 };
                return true;
            }

            case NativeTypes.Long:
            {
                int i4 = (int)(BinaryPrimitives.ReadUInt32BigEndian(payload) ^ 0x8000_0000u);
                value = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = i4 };
                return true;
            }

            case NativeTypes.BigInt:
            {
                long i8 = (long)(BinaryPrimitives.ReadUInt64BigEndian(payload) ^ 0x8000_0000_0000_0000ul);
                value = new NativeVariant { Vt = (ushort)VarType.I8, Int64 = i8 };
                return true;
            }

            case NativeTypes.Currency:
            {
                long cy = (long)(BinaryPrimitives.ReadUInt64BigEndian(payload) ^ 0x8000_0000_0000_0000ul);
                value = new NativeVariant { Vt = (ushort)VarType.Currency, Int64 = cy };
                return true;
            }

            case NativeTypes.Single:
            {
                uint enc = BinaryPrimitives.ReadUInt32BigEndian(payload);
                uint raw = (enc & 0x8000_0000u) != 0 ? (enc ^ 0x8000_0000u) : ~enc;
                value = new NativeVariant { Vt = (ushort)VarType.R4, Int64 = raw };
                return true;
            }

            case NativeTypes.Double:
            {
                ulong enc = BinaryPrimitives.ReadUInt64BigEndian(payload);
                ulong raw = (enc & 0x8000_0000_0000_0000ul) != 0 ? (enc ^ 0x8000_0000_0000_0000ul) : ~enc;
                value = new NativeVariant { Vt = (ushort)VarType.R8, Int64 = (long)raw };
                return true;
            }

            case NativeTypes.DateTime:
            {
                ulong enc = BinaryPrimitives.ReadUInt64BigEndian(payload);
                ulong raw = (enc & 0x8000_0000_0000_0000ul) != 0 ? (enc ^ 0x8000_0000_0000_0000ul) : ~enc;
                value = new NativeVariant { Vt = (ushort)VarType.Date, Int64 = (long)raw };
                return true;
            }

            default:
                return false;
        }
    }

    private static bool TryDecodeGuidField(
        ReadOnlySpan<byte> slice,
        bool ascending,
        out NativeVariant value,
        out int consumed)
    {
        value = default;
        consumed = 0;
        // 16-byte GUID chunked framing: marker (1) + 2 chunks of (8 data + 1 count) = 19 bytes.
        const int expectedLen = 1 + 2 * (IndexKeys.ChunkBytes + 1);
        if (slice.Length < expectedLen)
        {
            return false;
        }
        if (slice[1 + IndexKeys.ChunkBytes] != IndexKeys.MoreChunks)
        {
            return false;
        }
        byte expectedFinalCount = ascending ? (byte)8 : unchecked((byte)~8);
        if (slice[expectedLen - 1] != expectedFinalCount)
        {
            return false;
        }

        Span<byte> textOrder = stackalloc byte[16];
        for (int i = 0; i < 8; i++)
        {
            textOrder[i] = ascending ? slice[1 + i] : (byte)~slice[1 + i];
            textOrder[8 + i] = ascending ? slice[10 + i] : (byte)~slice[10 + i];
        }
        Span<byte> rowOrder = stackalloc byte[16];
        ScalarCodecs.GuidTextOrder(textOrder, rowOrder);
        string text = "{guid " + new Guid(rowOrder).ToString("B").ToUpperInvariant() + "}";
        nint bstr = Bstrs.FromBytes(System.Runtime.InteropServices.MemoryMarshal.AsBytes(text.AsSpan()));
        value = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = bstr };
        consumed = expectedLen;
        return true;
    }

    internal static void ClearDecoded(Span<NativeVariant> values)
    {
        for (int i = 0; i < values.Length; i++)
        {
            SelectValues.Clear(ref values[i]);
        }
    }
}

/// <summary>Full base-table scan physical pull operator (II-11 §§4, 33, W-14 Phase 2).</summary>
public sealed class TableScanOp : IPhysicalOperator
{
    private readonly TableDefinition _table;
    private RowReader? _reader;
    private RowId? _current;
    private long _token;
    private bool _started;
    private bool _disposed;

    public TableScanOp(PhysicalPlanNode metadata, TableDefinition table)
    {
        Metadata = metadata;
        _table = table;
    }

    public PhysicalPlanNode Metadata { get; }

    public bool Open(PhysicalExecutionContext context, out SqlFailure? failure)
    {
        failure = null;
        _reader = context.Database.OpenRows(_table, out string? storageFail);
        if (_reader is null)
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", storageFail ?? "table cannot be read");
            return false;
        }
        _current = null;
        _started = false;
        _token = 0;
        context.MarkOperatorExecuted(Metadata.OperatorId);
        return true;
    }

    public PullStatus PullNext(PhysicalExecutionContext context, out PhysicalRow row, out SqlFailure? failure)
    {
        row = default;
        failure = null;
        if (context.CancellationToken.IsCancellationRequested)
        {
            failure = SqlFailure.Open(SqlPhase.Open, "OperationCancelled", "query execution cancelled");
            return PullStatus.Failure;
        }
        if (_reader is null)
        {
            return PullStatus.End;
        }

        _current = _started ? _reader.Scan.Next(_current) : _reader.Scan.Next(null);
        _started = true;
        if (_current is not { } id)
        {
            if (_reader.Scan.LastFailure is { } scanFail)
            {
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", scanFail.Predicate);
                return PullStatus.Failure;
            }
            return PullStatus.End;
        }

        PlanOperatorExecutionCounters? c = context.TryCounters(Metadata.OperatorId);
        c?.AddInputOccurrences(1);
        c?.AddOutputOccurrences(1);
        c?.AddNativePageAcquisitions(1);

        row = PhysicalRow.FromRowId(id, _token++);
        return PullStatus.Row;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _reader?.Dispose();
        _reader = null;
    }
}

/// <summary>
/// Unified B-tree index seek / ordered index scan pull operator (unifying <see cref="CompositeIndexSeek"/>;
/// Book v1.3 II-11 §33, T-SQL-13..16, W-14 Phase 2).
/// </summary>
public sealed class IndexSeekOp : IPhysicalOperator
{
    private readonly TableDefinition _table;
    private readonly PhysicalIndex _index;
    private readonly byte[]? _startKey;
    private readonly bool _startExclusive;
    private readonly byte[]? _stopKey;
    private readonly bool _stopExclusive;
    private readonly bool _reverse;
    private readonly bool _useCompositeSeek;
    private readonly bool _preserveIndexOrderIfPurePk;

    private IndexNavigator? _nav;
    private IndexPosition? _pos;
    private RowId[]? _compositeCandidates;
    private int _compositeIdx;
    private long _token;
    private bool _disposed;

    public IndexSeekOp(
        PhysicalPlanNode metadata,
        TableDefinition table,
        PhysicalIndex index,
        byte[]? startKey = null,
        bool startExclusive = false,
        byte[]? stopKey = null,
        bool stopExclusive = false,
        bool reverse = false,
        bool useCompositeSeek = false,
        bool preserveIndexOrderIfPurePk = false)
    {
        Metadata = metadata;
        _table = table;
        _index = index;
        _startKey = startKey;
        _startExclusive = startExclusive;
        _stopKey = stopKey;
        _stopExclusive = stopExclusive;
        _reverse = reverse;
        _useCompositeSeek = useCompositeSeek;
        _preserveIndexOrderIfPurePk = preserveIndexOrderIfPurePk;
    }

    public PhysicalPlanNode Metadata { get; }

    public bool Open(PhysicalExecutionContext context, out SqlFailure? failure)
    {
        failure = null;
        _token = 0;
        _compositeCandidates = null;
        _compositeIdx = 0;

        if (_useCompositeSeek
            && CompositeIndexSeek.TryCollectCandidates(
                context.BoundSelect,
                context.Database,
                context.Parameters,
                requiredIndex: _index,
                preserveIndexOrderIfPurePk: _preserveIndexOrderIfPurePk,
                out RowId[]? candidates,
                out _,
                out failure))
        {
            if (failure is not null)
            {
                return false;
            }
            _compositeCandidates = candidates ?? [];
            context.MarkOperatorExecuted(Metadata.OperatorId);
            return true;
        }
        if (failure is not null)
        {
            return false;
        }

        _nav = context.Database.OpenIndex(_table, _index, out string? indexFail);
        if (indexFail is not null)
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", indexFail);
            return false;
        }
        if (_nav is null)
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", $"index #{_index.Number} unavailable");
            return false;
        }

        if (_reverse)
        {
            if (_stopKey is not null)
            {
                KeyBound upper = _stopExclusive ? KeyBound.Low(_stopKey) : KeyBound.After(_stopKey);
                _pos = _nav.Before(_nav.LowerBound(upper));
            }
            else
            {
                _pos = _nav.Last();
            }
        }
        else
        {
            if (_startKey is not null)
            {
                KeyBound lower = _startExclusive ? KeyBound.After(_startKey) : KeyBound.Low(_startKey);
                _pos = _nav.LowerBound(lower);
            }
            else
            {
                _pos = _nav.First();
            }
        }

        if (_nav.LastFailure is { } navFail)
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", navFail.Predicate);
            return false;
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
            failure = SqlFailure.Open(SqlPhase.Open, "OperationCancelled", "query execution cancelled");
            return PullStatus.Failure;
        }

        PlanOperatorExecutionCounters? c = context.TryCounters(Metadata.OperatorId);

        if (_compositeCandidates is not null)
        {
            if (_compositeIdx >= _compositeCandidates.Length)
            {
                return PullStatus.End;
            }
            RowId rid = _compositeCandidates[_compositeIdx++];
            c?.AddInputOccurrences(1);
            c?.AddOutputOccurrences(1);
            row = PhysicalRow.FromRowId(rid, _token++);
            return PullStatus.Row;
        }

        if (_nav is null || _pos is not { } at)
        {
            return PullStatus.End;
        }

        if (_reverse)
        {
            if (_startKey is not null)
            {
                KeyBound lower = _startExclusive ? KeyBound.After(_startKey) : KeyBound.Low(_startKey);
                if (!_nav.IsAtOrAfter(at, lower))
                {
                    _pos = null;
                    return PullStatus.End;
                }
            }
        }
        else
        {
            if (_stopKey is not null)
            {
                KeyBound stop = _stopExclusive ? KeyBound.Low(_stopKey) : KeyBound.After(_stopKey);
                if (_nav.IsAtOrAfter(at, stop))
                {
                    _pos = null;
                    return PullStatus.End;
                }
            }
        }

        if (_nav.LastFailure is { } navFail)
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", navFail.Predicate);
            _pos = null;
            return PullStatus.Failure;
        }

        RowId currentRow = at.Row;
        _pos = _reverse ? _nav.Previous(at) : _nav.Next(at);
        if (_nav.LastFailure is { } stepFail)
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", stepFail.Predicate);
            _pos = null;
            return PullStatus.Failure;
        }

        c?.AddInputOccurrences(1);
        c?.AddOutputOccurrences(1);
        c?.AddComparisonHashProbes(1);
        row = PhysicalRow.FromRowId(currentRow, _token++);
        return PullStatus.Row;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _nav = null;
        _pos = null;
        _compositeCandidates = null;
    }
}

/// <summary>
/// Deduplicated multi-range B-tree index seek for <c>col IN (v1, ..., vk)</c> and <c>col = v1 OR col = v2 ...</c>
/// (Book v1.3 II-11 §33, T-SQL-18, W-14 Phase 2). Deduplicates candidate <see cref="RowId"/>s across overlapping
/// seeks while preserving true row multiplicity and deterministic <c>(Page, Row)</c> storage order.
/// </summary>
public sealed unsafe class MultiIndexSeekOp : IPhysicalOperator
{
    private readonly TableDefinition _table;
    private readonly PhysicalIndex _index;
    private readonly IReadOnlyList<byte[]> _encodedSeekKeys;
    private RowId[]? _dedupedCandidates;
    private int _cursor;
    private long _token;
    private bool _disposed;

    public MultiIndexSeekOp(
        PhysicalPlanNode metadata,
        TableDefinition table,
        PhysicalIndex index,
        IReadOnlyList<byte[]> encodedSeekKeys)
    {
        Metadata = metadata;
        _table = table;
        _index = index;
        _encodedSeekKeys = encodedSeekKeys;
    }

    public PhysicalPlanNode Metadata { get; }

    public bool Open(PhysicalExecutionContext context, out SqlFailure? failure)
    {
        failure = null;
        _cursor = 0;
        _token = 0;

        IndexNavigator? nav = context.Database.OpenIndex(_table, _index, out string? indexFail);
        if (indexFail is not null)
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", indexFail);
            return false;
        }
        if (nav is null)
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", $"index #{_index.Number} unavailable");
            return false;
        }

        PlanOperatorExecutionCounters? c = context.TryCounters(Metadata.OperatorId);
        var seen = new HashSet<RowId>();
        var list = new List<RowId>();

        for (int k = 0; k < _encodedSeekKeys.Count; k++)
        {
            if (context.CancellationToken.IsCancellationRequested)
            {
                failure = SqlFailure.Canceled(SqlPhase.Open);
                return false;
            }
            byte[] key = _encodedSeekKeys[k];
            KeyBound start = KeyBound.Low(key);
            KeyBound stop = KeyBound.After(key);
            c?.AddComparisonHashProbes(1);

            for (IndexPosition? p = nav.LowerBound(start); p is { } at; p = nav.Next(at))
            {
                if (nav.IsAtOrAfter(at, stop) || nav.LastFailure is not null)
                {
                    break;
                }
                c?.AddInputOccurrences(1);
                if (seen.Add(at.Row))
                {
                    list.Add(at.Row);
                }
            }
            if (nav.LastFailure is { } navFail)
            {
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", navFail.Predicate);
                return false;
            }
        }

        // Deterministic physical (Page, Row) storage order preserves ACE 16 cursor order (r-q105).
        if (list.Count > 1)
        {
            list.Sort(static (a, b) => a.Page != b.Page ? a.Page.CompareTo(b.Page) : a.Row.CompareTo(b.Row));
        }

        _dedupedCandidates = list.Count == 0 ? [] : [.. list];
        context.MarkOperatorExecuted(Metadata.OperatorId);
        return true;
    }

    public PullStatus PullNext(PhysicalExecutionContext context, out PhysicalRow row, out SqlFailure? failure)
    {
        row = default;
        failure = null;
        if (_dedupedCandidates is null || _cursor >= _dedupedCandidates.Length)
        {
            return PullStatus.End;
        }
        PlanOperatorExecutionCounters? c = context.TryCounters(Metadata.OperatorId);
        c?.AddOutputOccurrences(1);
        row = PhysicalRow.FromRowId(_dedupedCandidates[_cursor++], _token++);
        return PullStatus.Row;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _dedupedCandidates = null;
    }

    /// <summary>
    /// Live <c>SelectCursor</c> seam helper: collects deduplicated <see cref="RowId"/> candidates for single-table
    /// <c>WHERE col IN (v1, ..., vk)</c> or <c>WHERE col = v1 OR col = v2 ...</c> using a non-<c>IgnoreNulls</c>
    /// physical B-tree index in <c>O(k log N + M)</c> with storage-order sorting.
    /// </summary>
    internal static bool TryCollectMultiSeekCandidates(
        BoundSelect plan,
        ISqlDatabase database,
        NativeVariant[] parameters,
        out RowId[]? candidates,
        out SqlFailure? failure)
    {
        candidates = null;
        failure = null;

        if (plan.Where is null
            || plan.Tree is not null
            || plan.Sources.Count != 1
            || plan.Sources[0].Subquery is not null
            || plan.ComplexExpansionList.Count > 0
            || plan.Syntax.Where?.Syntax.Root is not { } root)
        {
            return false;
        }

        SourceSlot source = plan.Sources[0];
        TableDefinition table = source.Table;
        if (table.PhysicalIndexes.Count == 0)
        {
            return false;
        }

        // Preserve r-par-1/err-where-evaluation-order: only extract from leading PureTotal conjuncts!
        var conjuncts = new List<SyntaxNode>(4);
        LogicalPlanBuilder.FlattenAnd(root, conjuncts);
        IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;

        ColumnDescriptor? targetCol = null;
        List<SyntaxNode>? valueNodes = null;

        for (int i = 0; i < conjuncts.Count; i++)
        {
            SyntaxNode c = conjuncts[i];
            if (SemanticContractClassifier.ClassifySyntax(c, plan.Sources) != EffectClass.PureTotal)
            {
                break; // Do not push past earlier non-PureTotal conjunct!
            }
            if (TryExtractMultiSeekValues(c, table, plan.Sources, out ColumnDescriptor? col, out List<SyntaxNode>? vals)
                && col is not null && vals is { Count: >= 2 })
            {
                targetCol = col;
                valueNodes = vals;
                break;
            }
        }

        if (targetCol is null || valueNodes is null)
        {
            return false;
        }

        // Select best non-IgnoreNulls index leading on targetCol
        PhysicalIndex? chosen = null;
        for (int i = 0; i < table.PhysicalIndexes.Count; i++)
        {
            PhysicalIndex pi = table.PhysicalIndexes[i];
            if (pi.Columns.Count == 0
                || pi.Columns[0].PhysicalNumber != targetCol.PhysicalNumber
                || pi.IgnoreNulls(idxRules))
            {
                continue;
            }
            if (chosen is null || pi.Unique(idxRules))
            {
                chosen = pi;
            }
        }
        if (chosen is null)
        {
            return false;
        }

        FieldKeyCodec? codec = IndexKeys.CodecFor(targetCol, out KeyCodecRefusal refusal, chosen.Columns[0].Ascending);
        if (codec is null || refusal != KeyCodecRefusal.None)
        {
            return false;
        }

        bool ascending = chosen.Columns[0].Ascending;
        var encodedKeys = new List<byte[]>(valueNodes.Count);
        var dedupKeys = new HashSet<string>(StringComparer.Ordinal);
        Span<byte> buf = stackalloc byte[520];

        for (int i = 0; i < valueNodes.Count; i++)
        {
            if (!TryEncodeLiteralKey(valueNodes[i], targetCol, codec.Value, ascending, buf, out int written))
            {
                return false;
            }
            byte[] keyCopy = buf[..written].ToArray();
            string hex = Convert.ToHexString(keyCopy);
            if (dedupKeys.Add(hex))
            {
                encodedKeys.Add(keyCopy);
            }
        }

        if (encodedKeys.Count == 0)
        {
            candidates = [];
            return true;
        }

        IndexNavigator? nav = database.OpenIndex(table, chosen, out string? indexFail);
        if (indexFail is not null)
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", indexFail);
            return false;
        }
        if (nav is null)
        {
            return false;
        }

        var seen = new HashSet<RowId>();
        var matched = new List<RowId>();
        for (int k = 0; k < encodedKeys.Count; k++)
        {
            byte[] key = encodedKeys[k];
            KeyBound start = KeyBound.Low(key);
            KeyBound stop = KeyBound.After(key);
            for (IndexPosition? p = nav.LowerBound(start); p is { } at; p = nav.Next(at))
            {
                if (nav.IsAtOrAfter(at, stop) || nav.LastFailure is not null)
                {
                    break;
                }
                if (seen.Add(at.Row))
                {
                    matched.Add(at.Row);
                }
            }
            if (nav.LastFailure is { } navFail)
            {
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", navFail.Predicate);
                return false;
            }
        }

        if (matched.Count > 1)
        {
            matched.Sort(static (a, b) => a.Page != b.Page ? a.Page.CompareTo(b.Page) : a.Row.CompareTo(b.Row));
        }
        candidates = matched.Count == 0 ? [] : [.. matched];
        return true;
    }

    private static bool TryExtractMultiSeekValues(
        SyntaxNode node,
        TableDefinition table,
        IReadOnlyList<SourceSlot> sources,
        out ColumnDescriptor? column,
        out List<SyntaxNode>? values)
    {
        column = null;
        values = null;

        if (node.Kind == SyntaxKind.In && !node.Negated && node.Left is { Kind: SyntaxKind.Name, IsParameterMarker: false, Text: { Length: > 0 } inName } && node.Items.Count >= 2)
        {
            if (NullSafety.TryResolveColumn(inName, sources, out int slot, out ColumnDescriptor? col, out _)
                && slot == 0 && col is not null)
            {
                var list = new List<SyntaxNode>(node.Items.Count);
                for (int i = 0; i < node.Items.Count; i++)
                {
                    SyntaxNode item = node.Items[i];
                    if (item.Kind == SyntaxKind.Literal && item.Literal == LiteralKind.Null)
                    {
                        continue; // `col IN (1, Null)` ignores Null match cleanly!
                    }
                    if (!IsSupportedSeekLiteral(item))
                    {
                        return false;
                    }
                    list.Add(item);
                }
                if (list.Count >= 2)
                {
                    column = col;
                    values = list;
                    return true;
                }
            }
            return false;
        }

        if (node.Kind == SyntaxKind.Binary && node.Operation == ScalarOperation.Or)
        {
            var disjuncts = new List<SyntaxNode>(4);
            AccessPathSelector.FlattenOr(node, disjuncts);
            if (disjuncts.Count < 2)
            {
                return false;
            }
            ColumnDescriptor? shared = null;
            var list = new List<SyntaxNode>(disjuncts.Count);
            for (int i = 0; i < disjuncts.Count; i++)
            {
                SyntaxNode d = disjuncts[i];
                if (d.Kind != SyntaxKind.Binary || d.Operation != ScalarOperation.Equal || d.Left is null || d.Right is null)
                {
                    return false;
                }
                ColumnDescriptor? c = null;
                SyntaxNode? lit = null;
                if (d.Left.Kind == SyntaxKind.Name && !d.Left.IsParameterMarker && !string.IsNullOrEmpty(d.Left.Text)
                    && NullSafety.TryResolveColumn(d.Left.Text, sources, out int sl, out ColumnDescriptor? lc, out _) && sl == 0
                    && IsSupportedSeekLiteral(d.Right))
                {
                    c = lc;
                    lit = d.Right;
                }
                else if (d.Right.Kind == SyntaxKind.Name && !d.Right.IsParameterMarker && !string.IsNullOrEmpty(d.Right.Text)
                    && NullSafety.TryResolveColumn(d.Right.Text, sources, out int sr, out ColumnDescriptor? rc, out _) && sr == 0
                    && IsSupportedSeekLiteral(d.Left))
                {
                    c = rc;
                    lit = d.Left;
                }
                else
                {
                    return false;
                }
                if (c is null || lit is null)
                {
                    return false;
                }
                if (shared is null)
                {
                    shared = c;
                }
                else if (shared.PhysicalNumber != c.PhysicalNumber)
                {
                    return false;
                }
                list.Add(lit);
            }
            if (shared is not null && list.Count >= 2)
            {
                column = shared;
                values = list;
                return true;
            }
        }

        return false;
    }

    private static bool IsSupportedSeekLiteral(SyntaxNode node) =>
        (node.Kind == SyntaxKind.Literal && node.Literal is LiteralKind.Number or LiteralKind.Text or LiteralKind.Date or LiteralKind.Boolean)
        || (node.Kind == SyntaxKind.Unary && node.Operation == ScalarOperation.Negate && node.Left is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number });

    internal static bool TryEncodeLiteralKey(
        SyntaxNode litNode,
        ColumnDescriptor col,
        FieldKeyCodec codec,
        bool ascending,
        Span<byte> dest,
        out int written)
    {
        written = 0;
        switch (col.TypeCode)
        {
            case NativeTypes.Byte:
            case NativeTypes.Integer:
            case NativeTypes.Long:
            case NativeTypes.BigInt:
            {
                if (!TryReadInt64Literal(litNode, out long v))
                {
                    return false;
                }
                bool inRange = col.TypeCode switch
                {
                    NativeTypes.Byte => v is >= byte.MinValue and <= byte.MaxValue,
                    NativeTypes.Integer => v is >= short.MinValue and <= short.MaxValue,
                    NativeTypes.Long => v is >= int.MinValue and <= int.MaxValue,
                    NativeTypes.BigInt => true,
                    _ => false,
                };
                if (!inRange) return false;
                return IndexKeys.TryWriteField(dest, codec, ascending, new KeyValue(KeyValueKind.Integer, Integer: v), out written);
            }

            case NativeTypes.Currency:
            {
                if (!TryReadDecimalLiteral(litNode, out decimal dec))
                {
                    return false;
                }
                decimal scaled = dec * 10000m;
                if (scaled != Math.Truncate(scaled) || scaled < long.MinValue || scaled > long.MaxValue)
                {
                    return false;
                }
                return IndexKeys.TryWriteField(dest, codec, ascending, new KeyValue(KeyValueKind.ScaledCurrency, Integer: (long)scaled), out written);
            }

            case NativeTypes.DateTime:
            {
                if (litNode.Kind != SyntaxKind.Literal || litNode.Literal != LiteralKind.Date || litNode.Value.Vt != (ushort)VarType.Date)
                {
                    return false;
                }
                double d = litNode.Value.Double;
                ulong bits = d == 0.0 ? 0UL : (ulong)BitConverter.DoubleToInt64Bits(d);
                return IndexKeys.TryWriteField(dest, codec, ascending, new KeyValue(KeyValueKind.FloatBits, Bits: bits), out written);
            }

            case NativeTypes.Boolean:
            {
                if (litNode.Kind != SyntaxKind.Literal || litNode.Literal != LiteralKind.Boolean)
                {
                    return false;
                }
                return IndexKeys.TryWriteField(dest, codec, ascending, new KeyValue(KeyValueKind.Boolean, Boolean: litNode.Value.Int64 != 0), out written);
            }

            case NativeTypes.Text:
            {
                if (litNode.Kind != SyntaxKind.Literal || litNode.Literal != LiteralKind.Text || litNode.Text is null)
                {
                    return false;
                }
                if (litNode.Text.Length > 255)
                {
                    return false; // Over-length text key requires full scan/exact seek extent handling.
                }
                // Gate 4 B-4: if encoded key exceeds RetainedPrefix (508 bytes), stored entry was CRC16-shortened (FinishComposite); bail to scan!
                return IndexKeys.TryWriteField(dest, codec, ascending, KeyValue.OfText(litNode.Text.AsMemory()), out written, TextKeyExtent.WholeSeekArgument)
                    && written <= IndexKeys.RetainedPrefix;
            }

            default:
                return false;
        }
    }

    internal static bool TryReadInt64Literal(SyntaxNode node, out long value)
    {
        if (node.Kind == SyntaxKind.Literal && node.Literal == LiteralKind.Number)
        {
            if (node.Value.Vt == (ushort)VarType.I4) { value = (int)node.Value.Int64; return true; }
            if (node.Value.Vt == (ushort)VarType.I2) { value = (short)node.Value.Int64; return true; }
            if (node.Value.Vt == (ushort)VarType.UI1) { value = (byte)node.Value.Int64; return true; }
            if (node.Value.Vt == (ushort)VarType.I8) { value = node.Value.Int64; return true; }
            if (node.Text is not null && long.TryParse(node.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
            {
                return true;
            }
        }
        if (node.Kind == SyntaxKind.Unary && node.Operation == ScalarOperation.Negate && node.Left is not null
            && TryReadInt64Literal(node.Left, out long inner) && inner != long.MinValue)
        {
            value = -inner;
            return true;
        }
        value = 0;
        return false;
    }

    private static bool TryReadDecimalLiteral(SyntaxNode node, out decimal value)
    {
        if (node.Kind == SyntaxKind.Literal && node.Literal == LiteralKind.Number && node.Text is not null
            && decimal.TryParse(node.Text, NumberStyles.Number, CultureInfo.InvariantCulture, out value))
        {
            return true;
        }
        if (node.Kind == SyntaxKind.Unary && node.Operation == ScalarOperation.Negate && node.Left is not null
            && TryReadDecimalLiteral(node.Left, out decimal inner))
        {
            value = -inner;
            return true;
        }
        value = 0m;
        return false;
    }
}

/// <summary>
/// Zero-data-page covering index scan/seek operator (Book v1.3 II-11 §§3.1, 33, W-14 Phase 2).
/// Strictly decodes ONLY provably lossless fixed scalar keys via <see cref="CoveringIndexKeyDecoder"/>
/// on non-<c>IgnoreNulls</c> indexes when <see cref="ProvenanceRequirement.RequiresBaseRowIds"/> is false.
/// NEVER opens a <see cref="RowReader"/> or touches base table data pages!
/// </summary>
public sealed class CoveringIndexScanOp : IPhysicalOperator
{
    private readonly TableDefinition _table;
    private readonly PhysicalIndex _index;
    private readonly int[] _projectedIndexPositions;
    private readonly byte[]? _startKey;
    private readonly bool _startExclusive;
    private readonly byte[]? _stopKey;
    private readonly bool _stopExclusive;
    private readonly bool _reverse;

    private IndexNavigator? _nav;
    private IndexPosition? _pos;
    private byte[] _keyBuffer = new byte[520];
    private long _token;
    private bool _disposed;

    public CoveringIndexScanOp(
        PhysicalPlanNode metadata,
        TableDefinition table,
        PhysicalIndex index,
        int[] projectedIndexPositions,
        byte[]? startKey = null,
        bool startExclusive = false,
        byte[]? stopKey = null,
        bool stopExclusive = false,
        bool reverse = false)
    {
        Metadata = metadata;
        _table = table;
        _index = index;
        _projectedIndexPositions = projectedIndexPositions;
        _startKey = startKey;
        _startExclusive = startExclusive;
        _stopKey = stopKey;
        _stopExclusive = stopExclusive;
        _reverse = reverse;
    }

    public PhysicalPlanNode Metadata { get; }

    public bool Open(PhysicalExecutionContext context, out SqlFailure? failure)
    {
        failure = null;
        _token = 0;

        // Enforce non-negotiable covering safety invariants at Open too!
        IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
        if (_index.IgnoreNulls(idxRules) || !CatalogStatisticsProvider.IsLosslessCoveringIndex(_table, _index))
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.CoveringIndexIneligible", $"index #{_index.Number} is not lossless/complete for covering scan");
            return false;
        }

        _nav = context.Database.OpenIndex(_table, _index, out string? indexFail);
        if (indexFail is not null)
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", indexFail);
            return false;
        }
        if (_nav is null)
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", $"index #{_index.Number} unavailable");
            return false;
        }

        if (_reverse)
        {
            _pos = _stopKey is not null
                ? _nav.Before(_nav.LowerBound(_stopExclusive ? KeyBound.Low(_stopKey) : KeyBound.After(_stopKey)))
                : _nav.Last();
        }
        else
        {
            _pos = _startKey is not null
                ? _nav.LowerBound(_startExclusive ? KeyBound.After(_startKey) : KeyBound.Low(_startKey))
                : _nav.First();
        }

        if (_nav.LastFailure is { } navFail)
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", navFail.Predicate);
            return false;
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
            failure = SqlFailure.Canceled(SqlPhase.Open);
            _pos = null;
            return PullStatus.Failure;
        }
        if (_nav is null || _pos is not { } at)
        {
            return PullStatus.End;
        }

        if (_reverse)
        {
            if (_startKey is not null)
            {
                KeyBound lower = _startExclusive ? KeyBound.After(_startKey) : KeyBound.Low(_startKey);
                if (!_nav.IsAtOrAfter(at, lower))
                {
                    _pos = null;
                    return PullStatus.End;
                }
            }
        }
        else
        {
            if (_stopKey is not null)
            {
                KeyBound stop = _stopExclusive ? KeyBound.Low(_stopKey) : KeyBound.After(_stopKey);
                if (_nav.IsAtOrAfter(at, stop))
                {
                    _pos = null;
                    return PullStatus.End;
                }
            }
        }

        if (!_nav.TryCopyKeyBytes(at, ref _keyBuffer, out int keyLen))
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", _nav.LastFailure?.Predicate ?? "failed to read covering index key bytes");
            _pos = null;
            return PullStatus.Failure;
        }

        var allIndexCols = new NativeVariant[_index.Columns.Count];
        if (!CoveringIndexKeyDecoder.TryDecodeKeyEntry(_keyBuffer.AsSpan(0, keyLen), _table, _index, allIndexCols))
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", "failed to decode lossless covering index key");
            _pos = null;
            return PullStatus.Failure;
        }

        var projected = new NativeVariant[_projectedIndexPositions.Length];
        for (int i = 0; i < _projectedIndexPositions.Length; i++)
        {
            int idxPos = _projectedIndexPositions[i];
            projected[i] = SelectValues.Copy(allIndexCols[idxPos]);
        }
        CoveringIndexKeyDecoder.ClearDecoded(allIndexCols);

        RowId rid = at.Row;
        _pos = _reverse ? _nav.Previous(at) : _nav.Next(at);
        if (_nav.LastFailure is { } stepFail)
        {
            CoveringIndexKeyDecoder.ClearDecoded(projected);
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", stepFail.Predicate);
            _pos = null;
            return PullStatus.Failure;
        }

        PlanOperatorExecutionCounters? c = context.TryCounters(Metadata.OperatorId);
        c?.AddInputOccurrences(1);
        c?.AddOutputOccurrences(1);
        c?.AddBytesDecoded(keyLen);

        row = PhysicalRow.FromValues(projected, _token++, rid);
        return PullStatus.Row;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _nav = null;
        _pos = null;
    }
}

/// <summary>
/// Index-only extrema physical operator resolving <c>MIN(col)</c>, <c>MAX(col)</c>, and <c>COUNT(*)</c>
/// directly from a B-tree index with zero data-page fetches (Book v1.3 II-11 §33, W-14 Phase 2).
/// </summary>
public sealed class IndexOnlyExtremaOp : IPhysicalOperator
{
    private readonly TableDefinition _table;
    private readonly PhysicalIndex _index;
    private readonly IndexExtremaKind _extremaKind;
    private readonly int _targetIndexColumnPosition;
    private readonly byte[]? _prefixKeyBytes;

    private bool _emitted;
    private NativeVariant _result;
    private bool _hasResult;
    private bool _disposed;

    public IndexOnlyExtremaOp(
        PhysicalPlanNode metadata,
        TableDefinition table,
        PhysicalIndex index,
        IndexExtremaKind extremaKind,
        int targetIndexColumnPosition = 0,
        byte[]? prefixKeyBytes = null)
    {
        Metadata = metadata;
        _table = table;
        _index = index;
        _extremaKind = extremaKind;
        _targetIndexColumnPosition = targetIndexColumnPosition;
        _prefixKeyBytes = prefixKeyBytes;
    }

    public PhysicalPlanNode Metadata { get; }

    public bool Open(PhysicalExecutionContext context, out SqlFailure? failure)
    {
        failure = null;
        _emitted = false;
        ClearResult();

        IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;
        // Gate 4 m-1: defense-in-depth validation up front before opening index or returning on empty table!
        if ((_extremaKind == IndexExtremaKind.CountStar || _targetIndexColumnPosition > 0) && _index.IgnoreNulls(idxRules))
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.CoveringIndexIneligible", "IndexOnlyExtrema cannot walk an IgnoreNulls index for COUNT(*) or prefix-filtered extrema");
            return false;
        }
        if (_extremaKind is IndexExtremaKind.Min or IndexExtremaKind.Max)
        {
            if (_targetIndexColumnPosition < 0
                || _targetIndexColumnPosition >= _index.Columns.Count
                || !CatalogStatisticsProvider.IsLosslessCoveringIndex(_table, _index))
            {
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.CoveringIndexIneligible", "IndexOnlyExtrema requires a provably lossless index");
                return false;
            }
        }

        IndexNavigator? nav = context.Database.OpenIndex(_table, _index, out string? indexFail);
        if (indexFail is not null)
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", indexFail);
            return false;
        }
        if (nav is null)
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", $"index #{_index.Number} unavailable");
            return false;
        }

        PlanOperatorExecutionCounters? c = context.TryCounters(Metadata.OperatorId);
        context.MarkOperatorExecuted(Metadata.OperatorId);

        if (_extremaKind == IndexExtremaKind.CountStar)
        {
            long count = 0;
            for (IndexPosition? p = nav.First(); p is { } at; p = nav.Next(at))
            {
                if ((count & 4095) == 0 && context.CancellationToken.IsCancellationRequested)
                {
                    failure = SqlFailure.Canceled(SqlPhase.Open);
                    return false;
                }
                count++;
                c?.AddInputOccurrences(1);
            }
            if (nav.LastFailure is { } navFail)
            {
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", navFail.Predicate);
                return false;
            }
            if (count > int.MaxValue)
            {
                failure = SqlFailure.Ace(SqlPhase.Open, 6, "Overflow");
                return false;
            }
            _result = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (uint)(int)count };
            _hasResult = true;
            return true;
        }

        // MIN / MAX via single B-tree boundary descent skipping NULL keys!
        IndexColumn targetIc = _index.Columns[_targetIndexColumnPosition];
        bool colAsc = targetIc.Ascending;
        bool wantLowestKeyBytes = (_extremaKind == IndexExtremaKind.Min) == colAsc;
        byte nonNullMarker = colAsc ? (byte)0x7F : (byte)0x80;

        byte[] seekPrefix;
        if (_prefixKeyBytes is { Length: > 0 })
        {
            seekPrefix = new byte[_prefixKeyBytes.Length + 1];
            _prefixKeyBytes.CopyTo(seekPrefix, 0);
            seekPrefix[_prefixKeyBytes.Length] = nonNullMarker;
        }
        else
        {
            seekPrefix = [nonNullMarker];
        }

        IndexPosition? hit = wantLowestKeyBytes
            ? nav.LowerBound(KeyBound.Low(seekPrefix))
            : nav.Before(nav.LowerBound(KeyBound.After(seekPrefix)));

        c?.AddComparisonHashProbes(1);
        c?.AddNativePageAcquisitions(1);

        if (nav.LastFailure is { } seekFail)
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", seekFail.Predicate);
            return false;
        }

        if (hit is not { } pos)
        {
            _result = new NativeVariant { Vt = (ushort)VarType.Null };
            _hasResult = true;
            return true;
        }

        byte[] keyBuf = new byte[520];
        if (!nav.TryCopyKeyBytes(pos, ref keyBuf, out int keyLen))
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", nav.LastFailure?.Predicate ?? "failed reading extrema key bytes");
            return false;
        }

        // Confirm the landed entry actually starts with seekPrefix (otherwise no non-null matching entries exist!)
        if (keyLen < seekPrefix.Length || !keyBuf.AsSpan(0, seekPrefix.Length).SequenceEqual(seekPrefix))
        {
            _result = new NativeVariant { Vt = (ushort)VarType.Null };
            _hasResult = true;
            return true;
        }

        var decoded = new NativeVariant[_index.Columns.Count];
        if (!CoveringIndexKeyDecoder.TryDecodeKeyEntry(keyBuf.AsSpan(0, keyLen), _table, _index, decoded))
        {
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", "failed decoding lossless extrema key");
            return false;
        }

        NativeVariant rawVal = SelectValues.Copy(decoded[_targetIndexColumnPosition]);
        CoveringIndexKeyDecoder.ClearDecoded(decoded);
        // Gate 4 B-1: normalize MIN/MAX VARIANT types to match SelectCursor.Finish / SqlBinder.cs:9205,9213.
        _result = NormalizeExtremaVariant(rawVal);
        _hasResult = true;
        c?.AddInputOccurrences(1);
        c?.AddBytesDecoded(keyLen);
        return true;
    }

    internal static NativeVariant NormalizeExtremaVariant(in NativeVariant rawVal) => (VarType)rawVal.Vt switch
    {
        VarType.Bool => new NativeVariant { Vt = (ushort)VarType.I2, Int64 = (short)rawVal.Int64 },
        VarType.UI1 => new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (byte)rawVal.Int64 },
        _ => rawVal,
    };

    public PullStatus PullNext(PhysicalExecutionContext context, out PhysicalRow row, out SqlFailure? failure)
    {
        row = default;
        failure = null;
        if (_emitted || !_hasResult)
        {
            return PullStatus.End;
        }
        _emitted = true;
        PlanOperatorExecutionCounters? c = context.TryCounters(Metadata.OperatorId);
        c?.AddOutputOccurrences(1);
        row = PhysicalRow.FromValues([SelectValues.Copy(_result)], 0);
        return PullStatus.Row;
    }

    private void ClearResult()
    {
        if (_hasResult)
        {
            SelectValues.Clear(ref _result);
            _hasResult = false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ClearResult();
    }

    /// <summary>
    /// Live <c>SelectCursor</c> seam helper: executes single-table ungrouped <c>SELECT MIN(col)</c>,
    /// <c>SELECT MAX(col)</c>, or <c>SELECT COUNT(*)</c> directly via <see cref="IndexOnlyExtremaOp"/>
    /// with zero base-table data page fetches.
    /// </summary>
    internal static bool TryExecuteSingleTableExtrema(
        BoundSelect plan,
        ISqlDatabase database,
        NativeVariant[] parameters,
        PlanExecutionTracker? tracker,
        out NativeVariant result,
        out SqlFailure? failure)
    {
        result = default;
        failure = null;

        if (!plan.Grouped
            || plan.HasGroupBy
            || plan.Having is not null
            || plan.Tree is not null
            || plan.IsUnion
            || plan.IsCrosstab
            || plan.Sources.Count != 1
            || plan.Sources[0].Subquery is not null
            || plan.ComplexExpansionList.Count > 0
            || plan.Aggregates.Count != 1
            || plan.Subqueries.Count > 0
            || plan.Parameters.Count > 0)
        {
            return false;
        }

        AggregateSpec agg = plan.Aggregates[0];
        TableDefinition table = plan.Sources[0].Table;
        IndexDescriptorRules idxRules = FormatDescriptor.Jet4Family.IndexDescriptor;

        // 1. Predicate-free COUNT(*) via non-IgnoreNulls index
        if (agg.Kind == AggregateKind.CountRows && plan.Where is null)
        {
            PhysicalIndex? bestIdx = null;
            for (int i = 0; i < table.PhysicalIndexes.Count; i++)
            {
                if (!table.PhysicalIndexes[i].IgnoreNulls(idxRules))
                {
                    bestIdx = table.PhysicalIndexes[i];
                    break;
                }
            }
            if (bestIdx is null)
            {
                return false;
            }
            return RunSingleExtremaOp(plan, database, parameters, tracker, table, bestIdx, IndexExtremaKind.CountStar, 0, null, out result, out failure);
        }

        // 2. MIN(col) / MAX(col) over a bare lossless column (unfiltered or exact prefix equalities!)
        if (agg.Kind is not (AggregateKind.Min or AggregateKind.Max))
        {
            return false;
        }
        if (agg.Argument?.BareField is not { Source: 0 } bf)
        {
            return false;
        }
        ColumnDescriptor targetCol = bf.Column;
        // GUID has special string/byte aggregate collation behavior — let baseline handle GUID safely;
        // Byte (-> VT_I4) and Boolean (-> VT_I2) are normalized identically to SelectCursor.Finish in IndexOnlyExtremaOp.Open!
        if (!CatalogStatisticsProvider.IsLosslessCoveringColumn(targetCol)
            || targetCol.TypeCode == NativeTypes.Guid)
        {
            return false;
        }

        // Extract optional pure prefix equalities from WHERE
        var eqValues = new Dictionary<int, SyntaxNode>();
        int totalWhereConjuncts = 0;
        if (plan.Where is not null)
        {
            if (plan.Syntax.Where?.Syntax.Root is not { } whereRoot)
            {
                return false;
            }
            var conjuncts = new List<SyntaxNode>(4);
            LogicalPlanBuilder.FlattenAnd(whereRoot, conjuncts);
            totalWhereConjuncts = conjuncts.Count;
            for (int i = 0; i < conjuncts.Count; i++)
            {
                SyntaxNode c = conjuncts[i];
                if (SemanticContractClassifier.ClassifySyntax(c, plan.Sources) != EffectClass.PureTotal
                    || c.Kind != SyntaxKind.Binary
                    || c.Operation != ScalarOperation.Equal
                    || c.Left is null || c.Right is null)
                {
                    return false;
                }
                ColumnDescriptor? col = null;
                SyntaxNode? lit = null;
                if (c.Left.Kind == SyntaxKind.Name && !c.Left.IsParameterMarker && !string.IsNullOrEmpty(c.Left.Text)
                    && NullSafety.TryResolveColumn(c.Left.Text, plan.Sources, out int sl, out ColumnDescriptor? lc, out _) && sl == 0
                    && c.Right.Kind is SyntaxKind.Literal or SyntaxKind.Unary)
                {
                    col = lc;
                    lit = c.Right;
                }
                else if (c.Right.Kind == SyntaxKind.Name && !c.Right.IsParameterMarker && !string.IsNullOrEmpty(c.Right.Text)
                    && NullSafety.TryResolveColumn(c.Right.Text, plan.Sources, out int sr, out ColumnDescriptor? rc, out _) && sr == 0
                    && c.Left.Kind is SyntaxKind.Literal or SyntaxKind.Unary)
                {
                    col = rc;
                    lit = c.Left;
                }
                if (col is null || lit is null || (lit.Kind == SyntaxKind.Literal && lit.Literal == LiteralKind.Null))
                {
                    return false;
                }
                if (!eqValues.TryAdd(col.PhysicalNumber, lit))
                {
                    return false;
                }
            }
        }

        // Find matching index (unfiltered on col[0] or exact prefix equality on col[0..k-1] + target at col[k])
        for (int i = 0; i < table.PhysicalIndexes.Count; i++)
        {
            PhysicalIndex pi = table.PhysicalIndexes[i];
            if (pi.Columns.Count == 0)
            {
                continue;
            }
            int targetPos = -1;
            for (int c = 0; c < pi.Columns.Count; c++)
            {
                if (pi.Columns[c].PhysicalNumber == targetCol.PhysicalNumber)
                {
                    targetPos = c;
                    break;
                }
                if (!eqValues.ContainsKey(pi.Columns[c].PhysicalNumber))
                {
                    break;
                }
            }
            if (targetPos < 0 || targetPos != totalWhereConjuncts)
            {
                continue;
            }
            if (targetPos > 0 && pi.IgnoreNulls(idxRules))
            {
                continue;
            }
            if (!CatalogStatisticsProvider.IsLosslessCoveringIndex(table, pi))
            {
                continue;
            }

            byte[]? prefixBytes = null;
            if (targetPos > 0)
            {
                Span<byte> pbuf = stackalloc byte[520];
                int pLen = 0;
                bool encodedAll = true;
                for (int c = 0; c < targetPos; c++)
                {
                    IndexColumn ic = pi.Columns[c];
                    ColumnDescriptor? pc = CatalogStatisticsProvider.FindColumnByPhysicalNumber(table, ic.PhysicalNumber);
                    if (pc is null
                        || IndexKeys.CodecFor(pc, out KeyCodecRefusal refu, ic.Ascending) is not { } codec
                        || refu != KeyCodecRefusal.None
                        || !MultiIndexSeekOp.TryEncodeLiteralKey(eqValues[ic.PhysicalNumber], pc, codec, ic.Ascending, pbuf[pLen..], out int w))
                    {
                        encodedAll = false;
                        break;
                    }
                    pLen += w;
                }
                if (!encodedAll)
                {
                    continue;
                }
                prefixBytes = pbuf[..pLen].ToArray();
            }

            IndexExtremaKind exKind = agg.Kind == AggregateKind.Min ? IndexExtremaKind.Min : IndexExtremaKind.Max;
            return RunSingleExtremaOp(plan, database, parameters, tracker, table, pi, exKind, targetPos, prefixBytes, out result, out failure);
        }

        return false;
    }

    private static bool RunSingleExtremaOp(
        BoundSelect plan,
        ISqlDatabase database,
        NativeVariant[] parameters,
        PlanExecutionTracker? tracker,
        TableDefinition table,
        PhysicalIndex index,
        IndexExtremaKind kind,
        int targetPos,
        byte[]? prefixBytes,
        out NativeVariant result,
        out SqlFailure? failure)
    {
        result = default;
        var meta = new PhysicalPlanNode(
            OperatorId: 1,
            Kind: PhysicalOperatorKind.IndexOnlyExtrema,
            SegmentId: $"idx-extrema:{plan.Sources[0].TableName}#{index.Number}",
            SourceName: plan.Sources[0].TableName,
            Detail: $"{kind}",
            Contract: SemanticContractClassifier.ClassifySelect(plan, ResultKind.Snapshot),
            DeliveredOrder: PhysicalOrderProperty.Unordered,
            EstimatedRows: 1.0,
            EstimatedCounts: new EstimatedOperationCounts(1, 16, 1, 1, 0, 32, 0, 0.1),
            Cost: new SqlCostModel().Estimate(new EstimatedOperationCounts(1, 16, 1, 1, 0, 32, 0, 0.1), WorkloadFamily.BulkSqlResidentOrSpilled),
            Children: [],
            PhysicalIndexNumber: index.Number,
            ExtremaKind: kind);
        using var op = new IndexOnlyExtremaOp(meta, table, index, kind, targetPos, prefixBytes);
        var ctx = new PhysicalExecutionContext(database, plan, ResultKind.Snapshot, parameters, tracker: tracker);
        if (!op.Open(ctx, out failure))
        {
            return false;
        }
        PullStatus st = op.PullNext(ctx, out PhysicalRow row, out failure);
        if (st == PullStatus.Failure)
        {
            return false;
        }
        if (st == PullStatus.Row && row.MaterializedValues is { Length: > 0 })
        {
            result = row.MaterializedValues[0];
            row.MaterializedValues[0] = default;
            return true;
        }
        result = new NativeVariant { Vt = (ushort)VarType.Null };
        return true;
    }
}

/// <summary>
/// Tie-preserving bounded <c>TOP k</c> max-heap operator (<c>O(N log k)</c>, Book v1.3 II-11 §§12, 18, 33,
/// T-SQL-35, W-14 Phase 2).
/// <para>
/// Maintains a max-heap of at most <c>k</c> non-cutoff winners PLUS a full cutoff tie-group list so EVERY row
/// equal to the <c>k</c>-th SQL sort key is preserved (<c>WITH TIES</c>). Hidden physical <c>OrderToken</c>s
/// NEVER break SQL cutoff tie equality. When the resident heap + tie group exceeds <see cref="SqlExecutionBudget"/>,
/// transparently spills all accepted entries + remaining input into <see cref="ExternalMergeSort"/> over
/// <see cref="ISqlTempStore"/> and records <see cref="PlanContinuationEventKind.RunSpilled"/> on
/// <see cref="PlanExecutionTracker"/>.
/// </para>
/// </summary>
public sealed class TopNHeapOp : IDisposable
{
    private const long PerEntryOverheadBytes = 96;

    private readonly SqlKeyComparer _comparer;
    private readonly int _k;
    private readonly int _tieSign;
    private readonly SqlExecutionBudget _budget;
    private readonly ISqlTempStore? _tempStore;
    private readonly SqlExecutionOptions? _options;
    private readonly PlanExecutionTracker? _tracker;
    private readonly int _operatorId;
    private readonly CancellationToken _cancellation;

    private struct HeapEntry
    {
        public NativeVariant[] Keys;
        public NativeVariant[] Payload;
        public long OrderToken;
        public uint ProvenanceHandle;
        public BudgetLease Lease;
    }

    // Max-heap on (SQL keys, tieSign * OrderToken): index 0 is the WORST (largest) among strictly top entries.
    private readonly List<HeapEntry> _heap = [];
    // Cutoff tie group: all accepted entries whose SQL keys EQUAL the current cutoff boundary key!
    private readonly List<HeapEntry> _cutoffTies = [];
    private NativeVariant[]? _cutoffKey;
    private bool _spilled;
    private ExternalMergeSort? _spillSorter;
    private int _keyCount = -1;
    private int _payloadCount = -1;
    private long _acceptedCount;
    private bool _finished;
    private bool _disposed;

    public TopNHeapOp(
        SqlKeyComparer comparer,
        int k,
        SqlExecutionBudget budget,
        ISqlTempStore? tempStore = null,
        SqlExecutionOptions? options = null,
        int tieSign = 1,
        PlanExecutionTracker? tracker = null,
        int operatorId = 1,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(comparer);
        ArgumentNullException.ThrowIfNull(budget);
        ArgumentOutOfRangeException.ThrowIfNegative(k);
        if (tieSign is not (1 or -1))
        {
            throw new ArgumentOutOfRangeException(nameof(tieSign));
        }

        _comparer = comparer;
        _k = k;
        _tieSign = tieSign;
        _budget = budget;
        _tempStore = tempStore;
        _options = options;
        _tracker = tracker ?? options?.PlanTracker;
        _operatorId = operatorId;
        _cancellation = cancellation;
    }

    public bool DidSpill => _spilled;
    public long AcceptedCount => _acceptedCount;

    /// <summary>
    /// Adds one accepted row (keys + payload + monotonic <paramref name="orderToken"/>).
    /// Takes ownership of copies of <paramref name="keys"/> and <paramref name="payload"/>.
    /// </summary>
    public bool TryAdd(
        ReadOnlySpan<NativeVariant> keys,
        ReadOnlySpan<NativeVariant> payload,
        long orderToken,
        uint provenanceHandle,
        out SqlFailure? failure)
    {
        failure = null;
        if (_finished)
        {
            failure = SqlFailure.Open(SqlPhase.Open, "InvalidState", "TopNHeapOp already finished.");
            return false;
        }
        if (_cancellation.IsCancellationRequested)
        {
            failure = SqlFailure.Open(SqlPhase.Open, "OperationCancelled", "TopNHeapOp cancelled.");
            return false;
        }
        if (_keyCount < 0)
        {
            _keyCount = keys.Length;
            _payloadCount = payload.Length;
        }
        if (_k == 0)
        {
            return true;
        }

        _acceptedCount++;

        // Once spilled to ExternalMergeSort, forward directly to spill sorter (retaining exact SQL keys + ties!).
        if (_spilled)
        {
            return _spillSorter!.TryAdd(keys, payload, orderToken, provenanceHandle, out failure);
        }

        // Fast reject if we already have >= k items and incoming SQL key is strictly WORSE than current cutoff key!
        if (_cutoffKey is not null)
        {
            int cmpCut = CompareSqlKeys(keys, _cutoffKey, out failure);
            if (failure is not null) return false;
            if (cmpCut > 0)
            {
                return true; // Strictly worse than cutoff -> discard in O(1)!
            }
            if (cmpCut == 0)
            {
                // Exact SQL key tie with cutoff boundary -> MUST retain (T-SQL-35 WITH TIES)!
                return TryAppendToCutoffTiesOrSpill(keys, payload, orderToken, provenanceHandle, out failure);
            }
            // Strictly better than cutoff!
            return TryInsertBetterThanCutoffOrSpill(keys, payload, orderToken, provenanceHandle, out failure);
        }

        // Still filling initial k entries (resident count < k)
        if (!TryMakeOwnedEntry(keys, payload, orderToken, provenanceHandle, out HeapEntry entry))
        {
            return TransitionToSpillAndAdd(keys, payload, orderToken, provenanceHandle, out failure);
        }

        if (!TryHeapPush(entry, out failure))
        {
            return false;
        }
        if (_heap.Count == _k)
        {
            if (!TryEstablishCutoffFromHeapMax(out failure))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Drains the winning <c>TOP k WITH TIES</c> rows in exact <c>(SQL key, tieSign * OrderToken)</c> order.
    /// </summary>
    public bool TryDrain(Func<SortSpillRecord, SqlFailure?> onRow, out SqlFailure? failure)
    {
        ArgumentNullException.ThrowIfNull(onRow);
        failure = null;
        _finished = true;

        if (_k == 0)
        {
            return true;
        }

        if (_spilled && _spillSorter is not null)
        {
            if (!_spillSorter.TryFinish(out SortMergeCursor? cursor, out failure) || cursor is null)
            {
                return false;
            }
            using (cursor)
            {
                long emitted = 0;
                NativeVariant[]? lastCutoffKeys = null;
                try
                {
                    while (cursor.TryNext(out SortSpillRecord rec, out failure))
                    {
                        using (rec)
                        {
                            if (emitted < _k)
                            {
                                emitted++;
                                if (emitted == _k)
                                {
                                    lastCutoffKeys = CopyArray(rec.KeyCells);
                                }
                                failure = onRow(rec);
                                if (failure is not null) return false;
                            }
                            else
                            {
                                // Access WITH TIES: keep emitting while SQL keys equal the k-th row's SQL keys!
                                int cmp = CompareSqlKeys(rec.KeyCells, lastCutoffKeys!, out failure);
                                if (failure is not null) return false;
                                if (cmp != 0)
                                {
                                    break;
                                }
                                failure = onRow(rec);
                                if (failure is not null) return false;
                            }
                        }
                    }
                    return failure is null;
                }
                finally
                {
                    if (lastCutoffKeys is not null)
                    {
                        CoveringIndexKeyDecoder.ClearDecoded(lastCutoffKeys);
                    }
                }
            }
        }

        // Resident drain: combine _heap + _cutoffTies and sort via fallible merge sort (Gate 4 M-5: never throws ArgumentException on comparison failure!).
        var all = new HeapEntry[_heap.Count + _cutoffTies.Count];
        _heap.CopyTo(all, 0);
        _cutoffTies.CopyTo(all, _heap.Count);
        if (!TryMergeSortEntries(all, out failure))
        {
            return false;
        }

        for (int i = 0; i < all.Length; i++)
        {
            HeapEntry e = all[i];
            var rec = new SortSpillRecord
            {
                KeyCells = CopyArray(e.Keys),
                PayloadCells = CopyArray(e.Payload),
                OrderToken = e.OrderToken,
                ProvenanceHandle = e.ProvenanceHandle,
            };
            using (rec)
            {
                failure = onRow(rec);
                if (failure is not null) return false;
            }
        }
        return true;
    }

    private bool TryMergeSortEntries(HeapEntry[] items, out SqlFailure? failure)
    {
        failure = null;
        int n = items.Length;
        if (n <= 1)
        {
            return true;
        }
        var scratch = new HeapEntry[n];
        for (int width = 1; width < n; width <<= 1)
        {
            for (int left = 0; left < n; left += width << 1)
            {
                int mid = Math.Min(left + width, n);
                int right = Math.Min(left + (width << 1), n);
                int i = left;
                int j = mid;
                int k = left;
                while (i < mid && j < right)
                {
                    int cmp = CompareEntries(items[i], items[j], out failure);
                    if (failure is not null)
                    {
                        return false;
                    }
                    scratch[k++] = cmp <= 0 ? items[i++] : items[j++];
                }
                while (i < mid) scratch[k++] = items[i++];
                while (j < right) scratch[k++] = items[j++];
            }
            Array.Copy(scratch, items, n);
        }
        return true;
    }

    private bool TryAppendToCutoffTiesOrSpill(
        ReadOnlySpan<NativeVariant> keys,
        ReadOnlySpan<NativeVariant> payload,
        long orderToken,
        uint provenanceHandle,
        out SqlFailure? failure)
    {
        failure = null;
        if (!TryMakeOwnedEntry(keys, payload, orderToken, provenanceHandle, out HeapEntry entry))
        {
            return TransitionToSpillAndAdd(keys, payload, orderToken, provenanceHandle, out failure);
        }
        _cutoffTies.Add(entry);
        return true;
    }

    private bool TryInsertBetterThanCutoffOrSpill(
        ReadOnlySpan<NativeVariant> keys,
        ReadOnlySpan<NativeVariant> payload,
        long orderToken,
        uint provenanceHandle,
        out SqlFailure? failure)
    {
        failure = null;
        if (!TryMakeOwnedEntry(keys, payload, orderToken, provenanceHandle, out HeapEntry entry))
        {
            return TransitionToSpillAndAdd(keys, payload, orderToken, provenanceHandle, out failure);
        }

        if (!TryHeapPush(entry, out failure))
        {
            return false;
        }

        // If strictly-better heap now has >= k items, the entire previous cutoff tie group is evicted!
        if (_heap.Count >= _k)
        {
            ClearCutoffTies();
            // Evict any excess above k (there is at most 1 excess), and re-establish cutoff from the new max!
            while (_heap.Count > _k)
            {
                if (!TryHeapPopMax(out HeapEntry evicted, out failure))
                {
                    return false;
                }
                FreeEntry(ref evicted);
            }
            if (!TryEstablishCutoffFromHeapMax(out failure))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Moves the max SQL-key group out of <see cref="_heap"/> into <see cref="_cutoffTies"/> when
    /// <c>_heap.Count + _cutoffTies.Count == _k</c>, establishing the exact cutoff boundary key!
    /// </summary>
    private bool TryEstablishCutoffFromHeapMax(out SqlFailure? failure)
    {
        failure = null;
        if (_heap.Count == 0)
        {
            return true;
        }
        if (!TryHeapPopMax(out HeapEntry maxEntry, out failure))
        {
            return false;
        }
        SetCutoffKey(maxEntry.Keys);
        _cutoffTies.Add(maxEntry);

        // Also move any other heap entries whose SQL keys equal the new cutoff key into _cutoffTies so
        // _heap holds ONLY entries strictly better than _cutoffKey!
        while (_heap.Count > 0)
        {
            int cmp = CompareSqlKeys(_heap[0].Keys, _cutoffKey!, out failure);
            if (failure is not null)
            {
                return false;
            }
            if (cmp != 0)
            {
                break;
            }
            if (!TryHeapPopMax(out HeapEntry tiedEntry, out failure))
            {
                return false;
            }
            _cutoffTies.Add(tiedEntry);
        }
        return true;
    }

    private bool TransitionToSpillAndAdd(
        ReadOnlySpan<NativeVariant> keys,
        ReadOnlySpan<NativeVariant> payload,
        long orderToken,
        uint provenanceHandle,
        out SqlFailure? failure)
    {
        failure = null;
        if (_tempStore is null)
        {
            failure = SqlFailure.ResourceExceeded(SqlPhase.Open, "TopNHeapMemoryLimit", "TopNHeapOp exceeded budget without an ISqlTempStore");
            return false;
        }

        _spilled = true;
        _spillSorter = new ExternalMergeSort(
            _comparer,
            _keyCount,
            _payloadCount,
            _budget,
            _tempStore,
            _options,
            _tieSign,
            cancellation: _cancellation);

        // Move all already-accepted resident entries into _spillSorter while releasing their heap leases first!
        var drained = new List<HeapEntry>(_heap.Count + _cutoffTies.Count);
        drained.AddRange(_heap);
        drained.AddRange(_cutoffTies);
        _heap.Clear();
        _cutoffTies.Clear();
        ClearCutoffKey();

        // Release resident budget leases BEFORE adding into ExternalMergeSort so the budget transfers cleanly!
        for (int i = 0; i < drained.Count; i++)
        {
            HeapEntry e = drained[i];
            _budget.Release(ref e.Lease);
            drained[i] = e;
        }

        try
        {
            for (int i = 0; i < drained.Count; i++)
            {
                if (!_spillSorter.TryAdd(drained[i].Keys, drained[i].Payload, drained[i].OrderToken, drained[i].ProvenanceHandle, out failure))
                {
                    return false;
                }
            }
            if (!_spillSorter.TryAdd(keys, payload, orderToken, provenanceHandle, out failure))
            {
                return false;
            }
        }
        finally
        {
            for (int i = 0; i < drained.Count; i++)
            {
                HeapEntry e = drained[i];
                FreeEntry(ref e);
            }
        }

        _tracker?.RecordContinuation(
            PlanContinuationEventKind.RunSpilled,
            _operatorId,
            oldSegmentId: $"topn-heap:{_operatorId}",
            newSegmentId: $"external-merge-sort:{_operatorId}",
            cause: $"TopNHeapOp tie-group exceeded resident budget ({_budget.OrdinaryLimitBytes} bytes); spilled to ExternalMergeSort",
            acceptedSemanticFrontier: _acceptedCount,
            retainedInputReceipt: $"k={_k},accepted={_acceptedCount}");
        return true;
    }

    private bool TryMakeOwnedEntry(
        ReadOnlySpan<NativeVariant> keys,
        ReadOnlySpan<NativeVariant> payload,
        long orderToken,
        uint provenanceHandle,
        out HeapEntry entry)
    {
        entry = default;
        long bytes = EstimateEntryBytes(keys, payload);
        if (!_budget.TryReserve(BudgetAccount.RowValueOwners, bytes, out BudgetLease lease))
        {
            return false;
        }
        entry = new HeapEntry
        {
            Keys = CopyArray(keys),
            Payload = CopyArray(payload),
            OrderToken = orderToken,
            ProvenanceHandle = provenanceHandle,
            Lease = lease,
        };
        return true;
    }

    private static long EstimateEntryBytes(ReadOnlySpan<NativeVariant> keys, ReadOnlySpan<NativeVariant> payload)
    {
        long bytes = PerEntryOverheadBytes + (keys.Length + payload.Length) * 24L;
        for (int i = 0; i < keys.Length; i++)
        {
            bytes += EstimateVariantExternalBytes(keys[i]);
        }
        for (int i = 0; i < payload.Length; i++)
        {
            bytes += EstimateVariantExternalBytes(payload[i]);
        }
        return bytes;
    }

    private static long EstimateVariantExternalBytes(in NativeVariant v)
    {
        if (v.Vt == (ushort)VarType.Bstr && v.Pointer != 0)
        {
            return Bstrs.Bytes(v.Pointer).Length;
        }
        if (v.Vt == ((ushort)VarType.Array | (ushort)VarType.UI1) && v.Pointer != 0
            && SafeArrays.TryGetShape(v.Pointer, out (int Lower, int Count)[] shape, out _, out _))
        {
            return SafeArrays.ElementCount(shape);
        }
        return 0;
    }

    private bool TryHeapPush(HeapEntry item, out SqlFailure? failure)
    {
        failure = null;
        _heap.Add(item);
        int idx = _heap.Count - 1;
        while (idx > 0)
        {
            int parent = (idx - 1) >> 1;
            int cmp = CompareEntries(_heap[idx], _heap[parent], out failure);
            if (failure is not null)
            {
                return false;
            }
            if (cmp <= 0)
            {
                break;
            }
            (_heap[idx], _heap[parent]) = (_heap[parent], _heap[idx]);
            idx = parent;
        }
        return true;
    }

    private bool TryHeapPopMax(out HeapEntry top, out SqlFailure? failure)
    {
        failure = null;
        top = _heap[0];
        int last = _heap.Count - 1;
        _heap[0] = _heap[last];
        _heap.RemoveAt(last);
        int idx = 0;
        int count = _heap.Count;
        while (true)
        {
            int left = (idx << 1) + 1;
            if (left >= count) break;
            int right = left + 1;
            int largest = left;
            if (right < count)
            {
                int cmpRL = CompareEntries(_heap[right], _heap[left], out failure);
                if (failure is not null)
                {
                    FreeEntry(ref top);
                    return false;
                }
                if (cmpRL > 0)
                {
                    largest = right;
                }
            }
            int cmpLI = CompareEntries(_heap[largest], _heap[idx], out failure);
            if (failure is not null)
            {
                FreeEntry(ref top);
                return false;
            }
            if (cmpLI <= 0) break;
            (_heap[idx], _heap[largest]) = (_heap[largest], _heap[idx]);
            idx = largest;
        }
        return true;
    }

    private int CompareSqlKeys(ReadOnlySpan<NativeVariant> a, ReadOnlySpan<NativeVariant> b, out SqlFailure? failure)
    {
        failure = null;
        if (!_comparer.TryCompare(a, b, out int cmp, out failure))
        {
            return 0;
        }
        return cmp;
    }

    private int CompareEntries(in HeapEntry a, in HeapEntry b, out SqlFailure? failure)
    {
        int cmp = CompareSqlKeys(a.Keys, b.Keys, out failure);
        if (cmp != 0 || failure is not null)
        {
            return cmp;
        }
        return _tieSign > 0 ? a.OrderToken.CompareTo(b.OrderToken) : b.OrderToken.CompareTo(a.OrderToken);
    }

    private void SetCutoffKey(NativeVariant[] keys)
    {
        ClearCutoffKey();
        _cutoffKey = CopyArray(keys);
    }

    private void ClearCutoffKey()
    {
        if (_cutoffKey is not null)
        {
            CoveringIndexKeyDecoder.ClearDecoded(_cutoffKey);
            _cutoffKey = null;
        }
    }

    private void ClearCutoffTies()
    {
        for (int i = 0; i < _cutoffTies.Count; i++)
        {
            HeapEntry e = _cutoffTies[i];
            FreeEntry(ref e);
        }
        _cutoffTies.Clear();
    }

    private void FreeEntry(ref HeapEntry entry)
    {
        _budget.Release(ref entry.Lease);
        if (entry.Keys is not null)
        {
            CoveringIndexKeyDecoder.ClearDecoded(entry.Keys);
            entry.Keys = [];
        }
        if (entry.Payload is not null)
        {
            CoveringIndexKeyDecoder.ClearDecoded(entry.Payload);
            entry.Payload = [];
        }
    }

    private static NativeVariant[] CopyArray(ReadOnlySpan<NativeVariant> src)
    {
        var arr = new NativeVariant[src.Length];
        for (int i = 0; i < src.Length; i++)
        {
            arr[i] = SelectValues.Copy(src[i]);
        }
        return arr;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        for (int i = 0; i < _heap.Count; i++)
        {
            HeapEntry e = _heap[i];
            FreeEntry(ref e);
        }
        _heap.Clear();
        ClearCutoffTies();
        ClearCutoffKey();
        _spillSorter?.Dispose();
        _spillSorter = null;
    }
}
