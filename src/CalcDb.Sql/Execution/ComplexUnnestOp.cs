using System.Collections.Immutable;

using CalcDb.Catalog;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Sql.Planning;
using CalcDb.Sql.Specialization;
using CalcDb.Values;

namespace CalcDb.Sql.Execution;

/// <summary>
/// Live physical operator expanding multi-valued field (MVF) and Attachment complex columns from their backing flat
/// tables (<c>f_*_*</c>) in lockstep per complex column and cross-product across distinct complex columns, preserving
/// parent <see cref="RowId"/> provenance and <see cref="ColumnSemanticFlags"/> (Master Plan §5.3, C-8).
/// </summary>
public sealed unsafe class ComplexUnnestOp : IPhysicalOperator
{
    private sealed class ExpansionGroup
    {
        public required ComplexValueExpansion Leader { get; init; }
        public required List<int> Indices { get; init; }
    }

    private sealed class FlatReaderRow(RowReader reader) : IExpressionRow
    {
        public IRecordCursor? Source(int source) => source == 0 ? reader : null;
        public NativeVariant Slot(int slot) => default;
        public bool EvaluateSubquery(int subqueryId, in NativeVariant leftOperand, out NativeVariant result, out ExpressionFailure? failure)
        {
            result = default;
            failure = null;
            return false;
        }
        public bool EvaluateDomain(DomainFunction function, ReadOnlySpan<NativeVariant> args, int site, out NativeVariant result, out ExpressionFailure? failure)
        {
            result = default;
            failure = null;
            return false;
        }
    }

    private readonly IPhysicalOperator _child;
    private readonly TableDefinition _parentTable;
    private readonly ImmutableArray<ComplexValueExpansion> _expansions;
    private readonly List<ExpansionGroup> _groups;
    private readonly RowReader? _externalParentReader;

    private RowReader? _ownedParentReader;
    private RowReader? _activeParentReader;
    private ExpressionEvaluator[]? _valueEvaluators;
    private readonly List<(RowId ParentRowId, NativeVariant[] Values, ColumnSemanticFlags[] Flags)> _pending = [];
    private int _pendingCursor;
    private long _token;
    private bool _disposed;

    public ComplexUnnestOp(
        PhysicalPlanNode metadata,
        IPhysicalOperator child,
        TableDefinition parentTable,
        IReadOnlyList<ComplexValueExpansion> expansions,
        RowReader? sharedParentReader = null)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(child);
        ArgumentNullException.ThrowIfNull(parentTable);
        ArgumentNullException.ThrowIfNull(expansions);
        Metadata = metadata;
        _child = child;
        _parentTable = parentTable;
        _expansions = [.. expansions];
        _externalParentReader = sharedParentReader;
        _groups = GroupExpansions(_expansions);
    }

    public PhysicalPlanNode Metadata { get; }

    private static List<ExpansionGroup> GroupExpansions(ImmutableArray<ComplexValueExpansion> expansions)
    {
        // Group expansions sharing the same (SourceIndex, ComplexColumn.Ordinal) so multiple child projections
        // of one complex column (e.g. Att.FileName, Att.FileType, Att.FileData) iterate its flat table in lockstep
        // per child row rather than forming a cross product.
        var groups = new List<ExpansionGroup>();
        var groupByCol = new Dictionary<(int SourceIndex, int ColumnOrdinal), int>();
        for (int i = 0; i < expansions.Length; i++)
        {
            ComplexValueExpansion exp = expansions[i];
            var key = (exp.SourceIndex, exp.ComplexColumn.Ordinal);
            if (!groupByCol.TryGetValue(key, out int gIdx))
            {
                gIdx = groups.Count;
                groupByCol[key] = gIdx;
                groups.Add(new ExpansionGroup { Leader = exp, Indices = [i] });
            }
            else
            {
                groups[gIdx].Indices.Add(i);
            }
        }
        return groups;
    }

    public bool Open(PhysicalExecutionContext context, out SqlFailure? failure)
    {
        failure = null;
        ClearPending();
        _token = 0;

        if (!_child.Open(context, out failure))
        {
            return false;
        }

        if (_externalParentReader is not null)
        {
            _activeParentReader = _externalParentReader;
        }
        else
        {
            _ownedParentReader?.Dispose();
            _ownedParentReader = context.Database.OpenRows(_parentTable, out string? storageFail);
            if (_ownedParentReader is null)
            {
                failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", storageFail ?? "table cannot be read");
                return false;
            }
            _ownedParentReader.QueryTextRoundTrip = context.QueryTextRoundTrip;
            _activeParentReader = _ownedParentReader;
        }

        DisposeEvaluators();
        _valueEvaluators = new ExpressionEvaluator[_expansions.Length];
        for (int i = 0; i < _expansions.Length; i++)
        {
            _valueEvaluators[i] = _expansions[i].ValueReader.Program.CreateEvaluator();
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
            return PullStatus.Failure;
        }

        PlanOperatorExecutionCounters? counters = context.TryCounters(Metadata.OperatorId);

        while (_pendingCursor >= _pending.Count)
        {
            ClearPending();
            PullStatus childStatus = _child.PullNext(context, out PhysicalRow parent, out failure);
            if (childStatus != PullStatus.Row)
            {
                return childStatus;
            }
            counters?.AddInputOccurrences(1);
            if (!ExpandParentRow(context, parent.PrimaryRowId, out failure))
            {
                return PullStatus.Failure;
            }
        }

        (RowId parentId, NativeVariant[] vals, ColumnSemanticFlags[] flags) = _pending[_pendingCursor];
        _pending[_pendingCursor] = (default, [], []);
        _pendingCursor++;
        counters?.AddOutputOccurrences(1);

        row = PhysicalRow.FromValues(vals, _token++, parentId, flags);
        if (Metadata.Contract.Provenance.RequiresBaseRowIds)
        {
            row.TupleRowIds = [parentId];
        }
        return PullStatus.Row;
    }

    private bool ExpandParentRow(PhysicalExecutionContext context, RowId parentRow, out SqlFailure? failure)
    {
        failure = null;
        RowReader parentReader = _activeParentReader!;
        parentReader.Position(parentRow);

        int width = _expansions.Length;
        var perGroup = new List<(NativeVariant[] Values, ColumnSemanticFlags[] Flags)>[_groups.Count];

        for (int g = 0; g < _groups.Count; g++)
        {
            ExpansionGroup grp = _groups[g];
            ComplexValueExpansion leader = grp.Leader;
            List<int> indices = grp.Indices;
            var tuples = new List<(NativeVariant[] Values, ColumnSemanticFlags[] Flags)>();

            FieldResult fkRead = parentReader.Read(leader.ComplexColumn);
            if (fkRead.Succeeded && fkRead.Value.Kind == NativeKind.Long)
            {
                int fkId = (int)fkRead.Value.Integer;
                RowReader? flatReader = context.Database.OpenRows(leader.FlatTable, out string? flatFail);
                if (flatReader is null)
                {
                    ClearGroups(perGroup, g);
                    failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", flatFail ?? "cannot read complex flat table");
                    return false;
                }
                flatReader.QueryTextRoundTrip = parentReader.QueryTextRoundTrip;
                using (flatReader)
                {
                    var evalRow = new FlatReaderRow(flatReader);
                    for (RowId? cr = flatReader.Scan.Next(null); cr is { } childRow; cr = flatReader.Scan.Next(childRow))
                    {
                        flatReader.Position(childRow);
                        FieldResult childFk = flatReader.Read(leader.FkColumn);
                        if (!childFk.Succeeded || childFk.Value.Kind != NativeKind.Long || (int)childFk.Value.Integer != fkId)
                        {
                            continue;
                        }
                        var vals = new NativeVariant[indices.Count];
                        var flgs = new ColumnSemanticFlags[indices.Count];
                        for (int m = 0; m < indices.Count; m++)
                        {
                            int expIdx = indices[m];
                            if (!TryEvaluateExpansionValue(_expansions[expIdx], _valueEvaluators![expIdx], evalRow, out vals[m], out flgs[m], out failure))
                            {
                                CoveringIndexKeyDecoder.ClearDecoded(vals.AsSpan(0, m));
                                ClearTuples(tuples);
                                ClearGroups(perGroup, g);
                                return false;
                            }
                        }
                        tuples.Add((vals, flgs));
                    }
                    if (flatReader.Scan.LastFailure is { } scanFail)
                    {
                        ClearTuples(tuples);
                        ClearGroups(perGroup, g);
                        failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Storage", scanFail.Predicate);
                        return false;
                    }
                }
            }

            if (tuples.Count == 0)
            {
                var nullVals = new NativeVariant[indices.Count];
                var nullFlags = new ColumnSemanticFlags[indices.Count];
                for (int m = 0; m < indices.Count; m++)
                {
                    nullVals[m] = new NativeVariant { Vt = (ushort)VarType.Null };
                }
                tuples.Add((nullVals, nullFlags));
            }
            perGroup[g] = tuples;
        }

        // Emit cross product across distinct complex column groups into _pending.
        var chosenVals = new NativeVariant[width];
        var chosenFlags = new ColumnSemanticFlags[width];
        EmitCrossProduct(parentRow, 0, perGroup, chosenVals, chosenFlags);
        ClearGroups(perGroup, _groups.Count);
        return true;
    }

    private void EmitCrossProduct(
        RowId parentRow,
        int groupDepth,
        List<(NativeVariant[] Values, ColumnSemanticFlags[] Flags)>[] perGroup,
        NativeVariant[] chosenVals,
        ColumnSemanticFlags[] chosenFlags)
    {
        if (groupDepth < _groups.Count)
        {
            List<int> indices = _groups[groupDepth].Indices;
            foreach ((NativeVariant[] vals, ColumnSemanticFlags[] flgs) in perGroup[groupDepth])
            {
                for (int m = 0; m < indices.Count; m++)
                {
                    chosenVals[indices[m]] = vals[m];
                    chosenFlags[indices[m]] = flgs[m];
                }
                EmitCrossProduct(parentRow, groupDepth + 1, perGroup, chosenVals, chosenFlags);
            }
            return;
        }

        int width = chosenVals.Length;
        var ownedVals = new NativeVariant[width];
        var ownedFlags = new ColumnSemanticFlags[width];
        for (int i = 0; i < width; i++)
        {
            ownedVals[i] = SelectValues.Copy(chosenVals[i]);
            ownedFlags[i] = chosenFlags[i];
        }
        _pending.Add((parentRow, ownedVals, ownedFlags));
    }

    private static bool TryEvaluateExpansionValue(
        ComplexValueExpansion exp,
        ExpressionEvaluator evaluator,
        FlatReaderRow evalRow,
        out NativeVariant value,
        out ColumnSemanticFlags flags,
        out SqlFailure? failure)
    {
        failure = null;
        if (!evaluator.Evaluate(evalRow))
        {
            value = new NativeVariant { Vt = (ushort)VarType.Null };
            flags = ColumnSemanticFlags.None;
            return true;
        }
        NativeVariant evalVal = evaluator.Value;
        flags = evaluator.ValueFlags;
        if (exp.Info.ComplexTypeObjectId == ComplexColumnsCatalog.ComplexTypeAttachmentObjectId
            && exp.ValueColumn.TypeCode == NativeTypes.Ole
            && string.Equals(exp.ValueColumn.Name, "FileData", StringComparison.OrdinalIgnoreCase)
            && evalVal.Vt == (ushort)(VarType.Array | VarType.UI1)
            && evalVal.Pointer != 0)
        {
            // evidence/r-cplx-rebuild/read-cx-ado a4 (f6ba571307.a1), read-cx-sql-surface a2 (ef2074a655.a1):
            // SQL projections of Att.FileData return the decoded 20B wrapper + raw payload (AttachmentBlobCodec.TryDecodeForDaoValue, BUG-CRB-033).
            (int lower, int count) = SafeArrays.Shape(evalVal.Pointer)[0];
            if (count > 0)
            {
                if (!AttachmentBlobCodec.TryDecodeForDaoValue(
                        new ReadOnlySpan<byte>(SafeArrays.ElementPointer(evalVal.Pointer, lower), count),
                        out byte[]? decoded,
                        out string? blobFailure))
                {
                    value = default;
                    string detail = blobFailure ?? "NotModelled.AttachmentBlobCorrupt: attachment payload could not be decoded";
                    string name = detail.StartsWith("NotModelled.", StringComparison.Ordinal)
                        ? detail.Split(':')[0].Trim()
                        : "NotModelled.AttachmentBlobCorrupt";
                    failure = SqlFailure.Open(SqlPhase.Open, name, detail);
                    return false;
                }
                if (decoded is { Length: > 0 })
                {
                    nint arr = SafeArrays.Create(VarType.UI1, (0, decoded.Length));
                    decoded.CopyTo(new Span<byte>(SafeArrays.ElementPointer(arr, 0), decoded.Length));
                    value = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = arr };
                    return true;
                }
            }
            value = new NativeVariant { Vt = (ushort)VarType.Null };
            flags = ColumnSemanticFlags.None;
            return true;
        }
        value = SelectValues.Copy(evalVal);
        return true;
    }

    private static void ClearTuples(List<(NativeVariant[] Values, ColumnSemanticFlags[] Flags)> tuples)
    {
        for (int i = 0; i < tuples.Count; i++)
        {
            CoveringIndexKeyDecoder.ClearDecoded(tuples[i].Values);
        }
        tuples.Clear();
    }

    private static void ClearGroups(List<(NativeVariant[] Values, ColumnSemanticFlags[] Flags)>[] groups, int count)
    {
        for (int i = 0; i < count; i++)
        {
            ClearTuples(groups[i]);
        }
    }

    private void ClearPending()
    {
        for (int i = _pendingCursor; i < _pending.Count; i++)
        {
            CoveringIndexKeyDecoder.ClearDecoded(_pending[i].Values);
        }
        _pending.Clear();
        _pendingCursor = 0;
    }

    private void DisposeEvaluators()
    {
        if (_valueEvaluators is not null)
        {
            for (int i = 0; i < _valueEvaluators.Length; i++)
            {
                _valueEvaluators[i].Dispose();
            }
            _valueEvaluators = null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        ClearPending();
        DisposeEvaluators();
        _ownedParentReader?.Dispose();
        _ownedParentReader = null;
        _activeParentReader = null;
        _child.Dispose();
    }
}
