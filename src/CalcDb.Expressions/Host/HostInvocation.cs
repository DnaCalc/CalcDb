using System.Globalization;
using System.Runtime.InteropServices;

using CalcDb.Foundation;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Expressions.Host;

/// <summary>Semantic classification of a prepared call-frame argument (II-10 §24, Figure F-93, T-EXPR-53/54).</summary>
public enum CallFrameArgumentKind : byte
{
    MissingOptional = 0,
    ExplicitEmpty = 1,
    ExplicitNull = 2,
    ExplicitError = 3,
    Scalar = 4,
    ByRefTemporary = 5,
    ByRefAliasGroup = 6,
}

/// <summary>Shared writable cell for aliased <c>ByRef</c> host variables within a call frame (F-93, T-EXPR-54).</summary>
public sealed class ByRefAliasCell : IDisposable
{
    private OwnedVariant _value;
    private bool _disposed;

    public ByRefAliasCell(long aliasGroupId, string variableIdentity, VarType declaredType, OwnedVariant initialValue)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(variableIdentity);
        ArgumentNullException.ThrowIfNull(initialValue);
        AliasGroupId = aliasGroupId;
        VariableIdentity = variableIdentity;
        DeclaredType = declaredType;
        _value = initialValue;
    }

    public long AliasGroupId { get; }

    public string VariableIdentity { get; }

    public VarType DeclaredType { get; }

    public int WriteCount { get; private set; }

    public OwnedVariant CurrentValue
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _value;
        }
    }

    public OwnedVariant ReadSnapshot()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _value.State == OwnershipState.Empty
            ? OwnedVariant.Empty()
            : _value.CopyPreservingReference();
    }

    public void Write(OwnedVariant nextValue)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(nextValue);
        OwnedVariant old = _value;
        _value = nextValue;
        WriteCount++;
        old.Dispose();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _value.Dispose();
    }
}

/// <summary>
/// One prepared argument cell owned by an <see cref="InvocationAttempt"/> (II-10 §24, F-93, T-EXPR-53..55).
/// Preserves Missing/Empty/Null/Error distinctions, ByRef temporaries vs shared alias groups, and declared interval lifetime.
/// </summary>
public sealed unsafe class CallFrameArgument : IDisposable
{
    private OwnedVariant? _ownedValue;
    private bool _disposed;

    internal CallFrameArgument(
        int logicalIndex,
        int dispparamsIndex,
        int expressionNodeId,
        string parameterName,
        ArgumentContract contract,
        CallFrameArgumentKind kind,
        OwnedVariant? ownedValue,
        ByRefAliasCell? aliasCell,
        CaptureBranch? captureBranch,
        bool wasCoerced,
        bool isNamed = false,
        int? namedDispid = null)
    {
        LogicalIndex = logicalIndex;
        DispparamsIndex = dispparamsIndex;
        ExpressionNodeId = expressionNodeId;
        ParameterName = parameterName;
        Contract = contract;
        Kind = kind;
        _ownedValue = ownedValue;
        AliasCell = aliasCell;
        CaptureBranch = captureBranch;
        WasCoerced = wasCoerced;
        IsNamed = isNamed;
        NamedDispid = namedDispid;
    }

    public static CallFrameArgument Create(
        int logicalIndex,
        int dispparamsIndex,
        int expressionNodeId,
        string parameterName,
        ArgumentContract contract,
        CallFrameArgumentKind kind,
        OwnedVariant? ownedValue,
        ByRefAliasCell? aliasCell,
        CaptureBranch? captureBranch = null,
        bool wasCoerced = false,
        bool isNamed = false,
        int? namedDispid = null) =>
        new(
            logicalIndex,
            dispparamsIndex,
            expressionNodeId,
            parameterName,
            contract,
            kind,
            ownedValue,
            aliasCell,
            captureBranch,
            wasCoerced,
            isNamed,
            namedDispid);

    public int LogicalIndex { get; }

    public int DispparamsIndex { get; }

    public int ExpressionNodeId { get; }

    public string ParameterName { get; }

    public ArgumentContract Contract { get; }

    public CallFrameArgumentKind Kind { get; }

    public ByRefAliasCell? AliasCell { get; }

    public CaptureBranch? CaptureBranch { get; }

    public bool WasCoerced { get; }

    public bool IsNamed { get; }

    public int? NamedDispid { get; }

    public bool IsByRef => Kind is CallFrameArgumentKind.ByRefTemporary or CallFrameArgumentKind.ByRefAliasGroup;

    public bool IsDisposed => _disposed;

    /// <summary>
    /// Borrow the argument's <see cref="NativeVariant"/> for the declared invocation interval only (T-EXPR-55).
    /// Throws <see cref="ObjectDisposedException"/> once the call frame expires.
    /// </summary>
    public NativeVariant ReadBorrowedVariant()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Kind == CallFrameArgumentKind.ByRefAliasGroup
            ? *AliasCell!.CurrentValue.Pointer
            : *_ownedValue!.Pointer;
    }

    /// <summary>
    /// Explicitly clone or retain this argument for a callee that needs it past the invocation interval (T-EXPR-55).
    /// </summary>
    public OwnedVariant CloneOrRetainForCallee()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        OwnedVariant source = Kind == CallFrameArgumentKind.ByRefAliasGroup
            ? AliasCell!.CurrentValue
            : _ownedValue!;
        return source.State == OwnershipState.Empty
            ? OwnedVariant.Empty()
            : source.CopyPreservingReference();
    }

    /// <summary>Apply a callee <c>ByRef</c> mutation to this temporary or shared alias group (T-EXPR-54).</summary>
    public void WriteBack(OwnedVariant value)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(value);
        if (Kind == CallFrameArgumentKind.ByRefAliasGroup)
        {
            AliasCell!.Write(value);
            return;
        }
        if (Kind == CallFrameArgumentKind.ByRefTemporary)
        {
            OwnedVariant? old = _ownedValue;
            _ownedValue = value;
            old?.Dispose();
            return;
        }
        value.Dispose();
        throw new InvalidOperationException($"Parameter '{ParameterName}' at logical index {LogicalIndex} is ByVal and does not accept ByRef writeback.");
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _ownedValue?.Dispose();
        _ownedValue = null;
    }
}

/// <summary>Maps between a <c>DISPPARAMS.rgvarg</c> slot and its logical source argument/node (II-10 §24, T-EXPR-53).</summary>
public readonly record struct DispparamsArgumentMapping(
    int DispparamsIndex,
    int LogicalSourceIndex,
    int ParameterIndex,
    int ExpressionNodeId,
    bool IsNamed,
    int? NamedDispid = null);

/// <summary>
/// Maps reversed <c>DISPPARAMS</c> <c>rgvarg</c> indices (and leading named arguments) back to logical source argument
/// positions and expression node IDs (II-10 §24, T-EXPR-53).
/// </summary>
public sealed class DispparamsMapper
{
    private readonly DispparamsArgumentMapping[] _byDispparamsIndex;
    private readonly DispparamsArgumentMapping[] _byLogicalIndex;

    public DispparamsMapper(IReadOnlyList<DispparamsArgumentMapping> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        _byDispparamsIndex = new DispparamsArgumentMapping[entries.Count];
        _byLogicalIndex = new DispparamsArgumentMapping[entries.Count];
        bool[] seenDispparams = new bool[entries.Count];
        bool[] seenLogical = new bool[entries.Count];
        foreach (DispparamsArgumentMapping entry in entries)
        {
            if ((uint)entry.DispparamsIndex >= (uint)entries.Count)
            {
                throw new ArgumentOutOfRangeException(nameof(entries), $"DispparamsIndex {entry.DispparamsIndex} out of range.");
            }
            if ((uint)entry.LogicalSourceIndex >= (uint)entries.Count)
            {
                throw new ArgumentOutOfRangeException(nameof(entries), $"LogicalSourceIndex {entry.LogicalSourceIndex} out of range.");
            }
            if (seenDispparams[entry.DispparamsIndex])
            {
                throw new ArgumentException($"Duplicate DispparamsIndex {entry.DispparamsIndex}.", nameof(entries));
            }
            if (seenLogical[entry.LogicalSourceIndex])
            {
                throw new ArgumentException($"Duplicate LogicalSourceIndex {entry.LogicalSourceIndex}.", nameof(entries));
            }
            seenDispparams[entry.DispparamsIndex] = true;
            seenLogical[entry.LogicalSourceIndex] = true;
            _byDispparamsIndex[entry.DispparamsIndex] = entry;
            _byLogicalIndex[entry.LogicalSourceIndex] = entry;
        }
    }

    public int Count => _byDispparamsIndex.Length;

    /// <summary>Create the standard layout where named arguments lead <c>rgvarg</c> and positional arguments follow in reverse order.</summary>
    public static DispparamsMapper Create(
        IReadOnlyList<(int LogicalSourceIndex, int ParameterIndex, int ExpressionNodeId, bool IsNamed, int? NamedDispid)> sourceArgs)
    {
        ArgumentNullException.ThrowIfNull(sourceArgs);
        int total = sourceArgs.Count;
        var named = new List<(int LogicalSourceIndex, int ParameterIndex, int ExpressionNodeId, int? NamedDispid)>();
        var positional = new List<(int LogicalSourceIndex, int ParameterIndex, int ExpressionNodeId)>();
        foreach (var item in sourceArgs)
        {
            if (item.IsNamed)
            {
                named.Add((item.LogicalSourceIndex, item.ParameterIndex, item.ExpressionNodeId, item.NamedDispid));
            }
            else
            {
                positional.Add((item.LogicalSourceIndex, item.ParameterIndex, item.ExpressionNodeId));
            }
        }

        var mappings = new List<DispparamsArgumentMapping>(total);
        for (int i = 0; i < named.Count; i++)
        {
            var n = named[i];
            mappings.Add(new DispparamsArgumentMapping(i, n.LogicalSourceIndex, n.ParameterIndex, n.ExpressionNodeId, IsNamed: true, n.NamedDispid));
        }
        int posCount = positional.Count;
        for (int i = 0; i < posCount; i++)
        {
            var p = positional[i];
            int rgvargIdx = named.Count + (posCount - 1 - i);
            mappings.Add(new DispparamsArgumentMapping(rgvargIdx, p.LogicalSourceIndex, p.ParameterIndex, p.ExpressionNodeId, IsNamed: false));
        }
        return new DispparamsMapper(mappings);
    }

    public static DispparamsMapper CreatePositional(int count, int baseExpressionNodeId = 0)
    {
        var list = new List<(int, int, int, bool, int?)>(count);
        for (int i = 0; i < count; i++)
        {
            list.Add((i, i, baseExpressionNodeId + i, false, null));
        }
        return Create(list);
    }

    public static int LogicalToDispparamsPositional(int logicalIndex, int argumentCount)
    {
        if ((uint)logicalIndex >= (uint)argumentCount)
        {
            throw new ArgumentOutOfRangeException(nameof(logicalIndex));
        }
        return (argumentCount - 1) - logicalIndex;
    }

    public static int DispparamsPositionalToLogical(int rgvargIndex, int argumentCount)
    {
        if ((uint)rgvargIndex >= (uint)argumentCount)
        {
            throw new ArgumentOutOfRangeException(nameof(rgvargIndex));
        }
        return (argumentCount - 1) - rgvargIndex;
    }

    public DispparamsArgumentMapping FromDispparamsIndex(int rgvargIndex)
    {
        if ((uint)rgvargIndex >= (uint)_byDispparamsIndex.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(rgvargIndex));
        }
        return _byDispparamsIndex[rgvargIndex];
    }

    public DispparamsArgumentMapping FromLogicalIndex(int logicalIndex)
    {
        if ((uint)logicalIndex >= (uint)_byLogicalIndex.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(logicalIndex));
        }
        return _byLogicalIndex[logicalIndex];
    }

    public bool TryFromParameterIndex(int parameterIndex, out DispparamsArgumentMapping mapping)
    {
        for (int i = 0; i < _byDispparamsIndex.Length; i++)
        {
            if (_byDispparamsIndex[i].ParameterIndex == parameterIndex)
            {
                mapping = _byDispparamsIndex[i];
                return true;
            }
        }
        mapping = default;
        return false;
    }
}

/// <summary>Distinct external entry states preserved across provider failures and timeouts (II-10 §25, The Plan §2.3).</summary>
public enum ExternalEntryState : byte
{
    NotEntered = 0,
    Entered = 1,
    Uncertain = 2,
}

/// <summary>Result of revalidating an invocation's continuation after possible callback reentry (II-10 §26, T-EXPR-58).</summary>
public enum ContinuationValidity : byte
{
    Valid = 0,
    PhysicalPreparationStale = 1,
    SemanticOwnerInvalid = 2,
}

/// <summary>Close transition applied when a callback attempts to close its own Database/operation (II-10 §26, T-EXPR-58).</summary>
public enum CloseDisposition : byte
{
    None = 0,
    Immediate = 1,
    Deferred = 2,
    Incompatible = 3,
}

/// <summary>Ordered receipt for each post-call ByRef writeback step (II-10 §§24–25).</summary>
public readonly record struct WritebackReceipt(
    int StepOrdinal,
    int LogicalArgumentIndex,
    long? AliasGroupId,
    bool Completed,
    bool ReenteredAfterWriteback,
    string? FailureDetail = null);

/// <summary>
/// Logical evaluation occurrence identity (II-10 §25, T-EXPR-56): prevents replay of one accepted occurrence on
/// physical replan while never memoizing across distinct expressions, rows, or nested calls.
/// </summary>
public readonly record struct InvocationOccurrenceKey(
    long OperationIncarnation,
    long FunctionIdentity,
    int ExpressionNodeId,
    long InputOccurrence,
    int NestedCallOrdinal);

/// <summary>Snapshot of semantic and physical dependency generations at invocation entry (II-10 §§25–26).</summary>
public readonly record struct InvocationDependencySnapshot(
    long OperationIncarnation,
    long CursorIncarnation,
    long CatalogGeneration,
    long TransactionIncarnation,
    long SemanticGeneration,
    long PhysicalGeneration,
    long RegistryIncarnation,
    long PolicyGeneration);

/// <summary>Input specification supplied to <see cref="HostInvocation.PrepareAndExecute"/>.</summary>
public readonly struct HostCallInput
{
    public bool IsOmitted { get; init; }

    public NativeVariant Variant { get; init; }

    public ByRefAliasCell? AliasCell { get; init; }

    public int ExpressionNodeId { get; init; }

    public bool IsNamed { get; init; }

    public int? NamedDispid { get; init; }

    public static HostCallInput Omitted(int expressionNodeId = 0) =>
        new() { IsOmitted = true, ExpressionNodeId = expressionNodeId };

    public static HostCallInput Value(NativeVariant variant, int expressionNodeId = 0, bool isNamed = false, int? namedDispid = null) =>
        new() { Variant = variant, ExpressionNodeId = expressionNodeId, IsNamed = isNamed, NamedDispid = namedDispid };

    public static HostCallInput Alias(ByRefAliasCell aliasCell, int expressionNodeId = 0) =>
        new() { AliasCell = aliasCell, ExpressionNodeId = expressionNodeId };
}

internal sealed class AcceptedOccurrenceRecord(HostInvocationOutcome prototype)
{
    private int _refCount = 1;

    public HostInvocationOutcome Prototype { get; } = prototype;

    public bool TryAcquire()
    {
        while (true)
        {
            int current = Volatile.Read(ref _refCount);
            if (current <= 0)
            {
                return false;
            }
            if (Interlocked.CompareExchange(ref _refCount, current + 1, current) == current)
            {
                return true;
            }
        }
    }

    public void Release()
    {
        if (Interlocked.Decrement(ref _refCount) == 0)
        {
            Prototype.Dispose();
        }
    }
}

/// <summary>
/// Enclosing operation/cursor/transaction/lock state tracking active <see cref="InvocationAttempt"/> instances,
/// internal latch checks, queue-precedence ancestry, accepted occurrence receipts, and reentrant Close transitions
/// (II-10 §§25–26, T-EXPR-56..59).
/// </summary>
public sealed class HostOperationScope : IDisposable
{
    private readonly Lock _sync = new();
    private readonly List<InvocationAttempt> _activeAttempts = [];
    private readonly Dictionary<InvocationOccurrenceKey, AcceptedOccurrenceRecord> _acceptedOccurrences = [];
    private long _nextInvocationId = 1;
    private long _nextInputOccurrence = 1000;
    private int _internalLatchDepth;
    private bool _disposed;

    public HostOperationScope(long operationIncarnation = 1)
    {
        OperationIncarnation = operationIncarnation;
    }

    public long OperationIncarnation { get; private set; }

    public long CursorIncarnation { get; private set; } = 1;

    public long CatalogGeneration { get; private set; } = 1;

    public long TransactionIncarnation { get; private set; } = 1;

    public long SemanticGeneration { get; private set; } = 1;

    public long PhysicalGeneration { get; private set; } = 1;

    public bool IsClosed { get; private set; }

    public CloseDisposition CloseState { get; private set; }

    public bool CanDeferClose { get; set; } = true;

    public bool HoldsFreshViewAdmission { get; set; }

    public bool HoldsEditGrant { get; set; }

    public bool HoldsProtectedTransactionResolution { get; set; }

    public bool HasWaitingExclusiveLockRequest { get; set; }

    public int InternalLatchDepth => Volatile.Read(ref _internalLatchDepth);

    public int AcceptedOccurrenceCount
    {
        get
        {
            lock (_sync)
            {
                return _acceptedOccurrences.Count;
            }
        }
    }

    public IReadOnlyList<InvocationAttempt> ActiveAttempts
    {
        get
        {
            lock (_sync)
            {
                return [.. _activeAttempts];
            }
        }
    }

    public long AllocateInvocationId() => Interlocked.Increment(ref _nextInvocationId) - 1;

    public long AllocateInputOccurrence() => Interlocked.Increment(ref _nextInputOccurrence);

    public InvocationDependencySnapshot CaptureSnapshot(long registryIncarnation, long policyGeneration)
    {
        lock (_sync)
        {
            return new InvocationDependencySnapshot(
                OperationIncarnation,
                CursorIncarnation,
                CatalogGeneration,
                TransactionIncarnation,
                SemanticGeneration,
                PhysicalGeneration,
                registryIncarnation,
                policyGeneration);
        }
    }

    internal void RegisterAttempt(InvocationAttempt attempt)
    {
        AssertNoInternalLatchHeld("RegisterAttempt");
        lock (_sync)
        {
            _activeAttempts.Add(attempt);
        }
    }

    internal void UnregisterAttempt(InvocationAttempt attempt)
    {
        AcceptedOccurrenceRecord[]? stale = null;
        lock (_sync)
        {
            _activeAttempts.Remove(attempt);
            if (_activeAttempts.Count == 0 && CloseState == CloseDisposition.Deferred && !IsClosed)
            {
                IsClosed = true;
                SemanticGeneration++;
                if (_acceptedOccurrences.Count > 0)
                {
                    stale = [.. _acceptedOccurrences.Values];
                    _acceptedOccurrences.Clear();
                }
            }
        }
        DisposeOccurrenceRecords(stale, suppressExceptions: true);
    }

    public void AssertNoInternalLatchHeld(string boundary)
    {
        if (Volatile.Read(ref _internalLatchDepth) > 0)
        {
            throw new InvalidOperationException($"Internal latch held across foreign boundary '{boundary}' (II-10 §25 violation).");
        }
    }

    /// <summary>Simulate holding an internal latch (used by tests to assert no latch crosses foreign calls).</summary>
    public IDisposable EnterInternalLatchForTest()
    {
        Interlocked.Increment(ref _internalLatchDepth);
        return new LatchScope(this);
    }

    private sealed class LatchScope(HostOperationScope owner) : IDisposable
    {
        public void Dispose() => Interlocked.Decrement(ref owner._internalLatchDepth);
    }

    public void NotifyCursorMovedOrRequeried()
    {
        lock (_sync)
        {
            CursorIncarnation++;
            SemanticGeneration++;
        }
    }

    public void NotifyCatalogChanged()
    {
        lock (_sync)
        {
            CatalogGeneration++;
            SemanticGeneration++;
        }
    }

    public void NotifyTransactionChanged()
    {
        lock (_sync)
        {
            TransactionIncarnation++;
            SemanticGeneration++;
        }
    }

    /// <summary>Advance only effect-free physical page/index preparation without invalidating semantic continuation.</summary>
    public void NotifyPhysicalReplanOnly()
    {
        lock (_sync)
        {
            PhysicalGeneration++;
        }
    }

    public void AdvanceOperationIncarnation()
    {
        AcceptedOccurrenceRecord[]? stale = null;
        lock (_sync)
        {
            OperationIncarnation++;
            SemanticGeneration++;
            if (_acceptedOccurrences.Count > 0)
            {
                stale = [.. _acceptedOccurrences.Values];
                _acceptedOccurrences.Clear();
            }
        }
        DisposeOccurrenceRecords(stale);
    }

    /// <summary>Deterministically release all retained accepted-occurrence <see cref="OwnedVariant"/> receipts outside internal locks.</summary>
    public void ClearAcceptedOccurrences()
    {
        AcceptedOccurrenceRecord[]? stale = null;
        lock (_sync)
        {
            if (_acceptedOccurrences.Count > 0)
            {
                stale = [.. _acceptedOccurrences.Values];
                _acceptedOccurrences.Clear();
            }
        }
        DisposeOccurrenceRecords(stale);
    }

    public void Dispose()
    {
        AcceptedOccurrenceRecord[]? stale = null;
        lock (_sync)
        {
            _disposed = true;
            if (_acceptedOccurrences.Count > 0)
            {
                stale = [.. _acceptedOccurrences.Values];
                _acceptedOccurrences.Clear();
            }
        }
        DisposeOccurrenceRecords(stale);
    }

    private static void DisposeOccurrenceRecords(AcceptedOccurrenceRecord[]? records, bool suppressExceptions = false)
    {
        if (records is null)
        {
            return;
        }
        Exception? firstException = null;
        for (int i = 0; i < records.Length; i++)
        {
            try
            {
                records[i].Release();
            }
            catch (Exception ex)
            {
                firstException ??= ex;
            }
        }
        if (firstException is not null && !suppressExceptions)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(firstException);
        }
    }

    /// <summary>
    /// Handle <c>Close</c> (including reentrant <c>Close</c> inside an active callback, II-10 §26, T-EXPR-58):
    /// never blocks waiting for a suspended <see cref="InvocationAttempt"/> and never triggers a competing rollback.
    /// </summary>
    public CloseDisposition RequestClose()
    {
        CloseDisposition result;
        AcceptedOccurrenceRecord[]? stale = null;
        lock (_sync)
        {
            if (IsClosed)
            {
                return CloseState;
            }
            if (_activeAttempts.Count > 0)
            {
                if (!CanDeferClose)
                {
                    CloseState = CloseDisposition.Incompatible;
                    return CloseState;
                }
                CloseState = CloseDisposition.Deferred;
                SemanticGeneration++;
                return CloseState;
            }
            IsClosed = true;
            CloseState = CloseDisposition.Immediate;
            SemanticGeneration++;
            if (_acceptedOccurrences.Count > 0)
            {
                stale = [.. _acceptedOccurrences.Values];
                _acceptedOccurrences.Clear();
            }
            result = CloseState;
        }
        DisposeOccurrenceRecords(stale);
        return result;
    }

    /// <summary>
    /// Check ancestor and queue-precedence constraints without sleeping on a suspended ancestor (II-10 §26, T-EXPR-59).
    /// </summary>
    public bool TryAcquireOrBorrowNestedGrant(
        bool requiresExclusiveAccess,
        InvocationAttempt? ancestor,
        out string? denialReason)
    {
        lock (_sync)
        {
            if (HasWaitingExclusiveLockRequest)
            {
                denialReason = ancestor is null
                    ? "QueuePrecedenceBlocked: an exclusive X lock waiter is queued ahead of host access."
                    : "QueuePrecedenceBlocked: an exclusive X lock waiter is queued ahead of nested shared access.";
                return false;
            }

            if (ancestor is not null
                && requiresExclusiveAccess
                && (HoldsFreshViewAdmission || HoldsEditGrant || HoldsProtectedTransactionResolution))
            {
                denialReason = "IncompatibleOperation: suspended ancestor holds an active view/edit/transaction grant; refusing without sleeping or opportunistic release.";
                return false;
            }

            denialReason = null;
            return true;
        }
    }

    public ContinuationValidity RevalidateContinuation(in InvocationDependencySnapshot snapshot)
    {
        lock (_sync)
        {
            if (IsClosed
                || CloseState != CloseDisposition.None
                || OperationIncarnation != snapshot.OperationIncarnation
                || CursorIncarnation != snapshot.CursorIncarnation
                || CatalogGeneration != snapshot.CatalogGeneration
                || TransactionIncarnation != snapshot.TransactionIncarnation
                || SemanticGeneration != snapshot.SemanticGeneration)
            {
                return ContinuationValidity.SemanticOwnerInvalid;
            }

            if (PhysicalGeneration != snapshot.PhysicalGeneration)
            {
                return ContinuationValidity.PhysicalPreparationStale;
            }

            return ContinuationValidity.Valid;
        }
    }

    internal bool TryGetAcceptedOccurrence(in InvocationOccurrenceKey key, out HostInvocationOutcome? outcome)
    {
        AcceptedOccurrenceRecord? pinned = null;
        lock (_sync)
        {
            if (!_disposed && !IsClosed && _acceptedOccurrences.TryGetValue(key, out AcceptedOccurrenceRecord? rec) && rec.TryAcquire())
            {
                pinned = rec;
            }
        }
        if (pinned is null)
        {
            outcome = null;
            return false;
        }
        try
        {
            AssertNoInternalLatchHeld("ReplayAcceptedOccurrence");
            outcome = pinned.Prototype.CloneAcceptedResult();
            return true;
        }
        finally
        {
            pinned.Release();
        }
    }

    internal void RecordAcceptedOccurrence(in InvocationOccurrenceKey key, HostInvocationOutcome outcome)
    {
        if (!outcome.Succeeded)
        {
            return;
        }
        AcceptedOccurrenceRecord? previous = null;
        AcceptedOccurrenceRecord? discardedNew = null;
        HostInvocationOutcome cloned = outcome.CloneAcceptedResult();
        var next = new AcceptedOccurrenceRecord(cloned);
        lock (_sync)
        {
            if (_disposed || IsClosed)
            {
                discardedNew = next;
            }
            else
            {
                _acceptedOccurrences.TryGetValue(key, out previous);
                _acceptedOccurrences[key] = next;
            }
        }
        discardedNew?.Release();
        previous?.Release();
    }
}

/// <summary>Complete outcome of executing one <see cref="InvocationAttempt"/>.</summary>
public sealed class HostInvocationOutcome : IDisposable
{
    public bool Succeeded { get; init; }

    public OwnedVariant? Value { get; private set; }

    public ExpressionFailure? Failure { get; init; }

    public SandboxAdmissionCause AdmissionCause { get; init; } = SandboxAdmissionCause.Allowed;

    public ExternalEntryState EntryState { get; init; } = ExternalEntryState.NotEntered;

    public ContinuationValidity ContinuationValidity { get; init; } = ContinuationValidity.Valid;

    public bool ReusedAcceptedOccurrence { get; init; }

    public bool NeedsPhysicalReprepare { get; init; }

    public HostExceptionInfo? ExceptionInfo { get; init; }

    public int? MappedLogicalErrorArgumentIndex { get; init; }

    public DispparamsArgumentMapping? MappedErrorArgument { get; init; }

    public IReadOnlyList<WritebackReceipt> WritebackReceipts { get; init; } = [];

    public IReadOnlyList<string> CleanupFailures { get; init; } = [];

    internal void SetValue(OwnedVariant? value) => Value = value;

    internal OwnedVariant? TakeValue()
    {
        OwnedVariant? val = Value;
        Value = null;
        return val;
    }

    public HostInvocationOutcome CloneAcceptedResult()
    {
        OwnedVariant? cloned = Value is null
            ? null
            : (Value.State == OwnershipState.Empty ? OwnedVariant.Empty() : Value.CopyPreservingReference());
        return new HostInvocationOutcome
        {
            Succeeded = Succeeded,
            Value = cloned,
            Failure = Failure,
            AdmissionCause = AdmissionCause,
            EntryState = EntryState,
            ContinuationValidity = ContinuationValidity,
            ReusedAcceptedOccurrence = true,
            NeedsPhysicalReprepare = NeedsPhysicalReprepare,
            ExceptionInfo = ExceptionInfo,
            MappedLogicalErrorArgumentIndex = MappedLogicalErrorArgumentIndex,
            MappedErrorArgument = MappedErrorArgument,
            WritebackReceipts = WritebackReceipts,
            CleanupFailures = CleanupFailures,
        };
    }

    public void Dispose()
    {
        Value?.Dispose();
        Value = null;
    }
}

/// <summary>
/// Call-owned execution state for one logical evaluation occurrence capable of entering foreign host code
/// (II-10 §§25–26, Figure F-94, T-EXPR-53..60).
/// </summary>
public sealed unsafe class InvocationAttempt : IDisposable
{
    private readonly List<OwnedVariant> _stableInputOwners;
    private readonly List<CallFrameArgument> _argumentCells;
    private readonly List<ByRefAliasCell> _ownedAliasGroups;
    private readonly List<WritebackReceipt> _writebackReceipts;
    private readonly List<IDisposable> _pendingCleanup;
    private readonly List<string> _cleanupFailures;
    private bool _disposed;

    public InvocationAttempt(
        HostOperationScope operationScope,
        int expressionNodeId,
        long inputOccurrence,
        int nestedCallOrdinal,
        FunctionDescriptor boundDescriptor,
        HostExpressionRoute route,
        InvocationAttempt? ancestorInvocation = null,
        int reservedCapacity = 4)
    {
        ArgumentNullException.ThrowIfNull(operationScope);
        ArgumentNullException.ThrowIfNull(boundDescriptor);

        int cap = Math.Max(reservedCapacity, boundDescriptor.ArgumentContracts.Count);
        OperationScope = operationScope;
        InvocationId = operationScope.AllocateInvocationId();
        OperationIncarnation = operationScope.OperationIncarnation;
        ExpressionNodeId = expressionNodeId;
        InputOccurrence = inputOccurrence;
        NestedCallOrdinal = nestedCallOrdinal;
        AncestorInvocation = ancestorInvocation;
        BoundDescriptor = boundDescriptor;
        Route = route;
        EngineEntryApartment = HostApartmentContext.CurrentSta("engine-entry");
        ProviderApartmentContext = boundDescriptor.ProviderApartmentContext;
        OriginThreadIfKnown = Environment.CurrentManagedThreadId;

        // Pre-reserve capacities before first fallible retention (II-10 §25).
        _stableInputOwners = new List<OwnedVariant>(cap);
        _argumentCells = new List<CallFrameArgument>(cap);
        _ownedAliasGroups = new List<ByRefAliasCell>(2);
        _writebackReceipts = new List<WritebackReceipt>(cap);
        _pendingCleanup = new List<IDisposable>(cap + 2);
        _cleanupFailures = new List<string>(2);
    }

    public long InvocationId { get; }

    public HostOperationScope OperationScope { get; }

    public long OperationIncarnation { get; }

    public int ExpressionNodeId { get; }

    public long InputOccurrence { get; }

    public int NestedCallOrdinal { get; }

    public InvocationOccurrenceKey OccurrenceKey =>
        new(OperationIncarnation, BoundDescriptor.FunctionIdentity, ExpressionNodeId, InputOccurrence, NestedCallOrdinal);

    public InvocationAttempt? AncestorInvocation { get; }

    public HostExpressionRoute Route { get; }

    public int? OriginThreadIfKnown { get; }

    public HostApartmentContext EngineEntryApartment { get; }

    public HostApartmentContext ProviderApartmentContext { get; }

    public FunctionDescriptor BoundDescriptor { get; }

    public IHostInvokerOwner? ProviderReferenceOwner { get; internal set; }

    public PolicyEntryPermit? PolicyEntryReceipt { get; internal set; }

    public IReadOnlyList<OwnedVariant> StableInputOwners => _stableInputOwners;

    public IReadOnlyList<CallFrameArgument> ArgumentCells => _argumentCells;

    public IReadOnlyList<ByRefAliasCell> AliasGroups => _ownedAliasGroups;

    public OwnedVariant? ResultOwner { get; internal set; }

    public ExpressionFailure? ImmediateErrorOwner { get; internal set; }

    public IReadOnlyList<WritebackReceipt> WritebackReceipts => _writebackReceipts;

    public InvocationDependencySnapshot SemanticDependencySnapshot { get; internal set; }

    public InvocationDependencySnapshot ContinuationDependencySnapshot { get; internal set; }

    public ExternalEntryState ExternalEntryState { get; internal set; } = ExternalEntryState.NotEntered;

    public int ExternalEntryCount { get; internal set; }

    public bool HasAcceptedEffectReceipt { get; internal set; }

    public IReadOnlyList<IDisposable> PendingCleanup => _pendingCleanup;

    public IReadOnlyList<string> CleanupFailures => _cleanupFailures;

    public HostInvocationOutcome? PrimaryOutcome { get; internal set; }

    internal void AddStableInput(OwnedVariant input)
    {
        _stableInputOwners.Add(input);
        _pendingCleanup.Add(input);
    }

    internal void AddArgumentCell(CallFrameArgument arg)
    {
        _argumentCells.Add(arg);
        _pendingCleanup.Add(arg);
    }

    internal void AddOwnedAliasGroup(ByRefAliasCell cell)
    {
        _ownedAliasGroups.Add(cell);
        _pendingCleanup.Add(cell);
    }

    internal void AddWritebackReceipt(WritebackReceipt receipt) => _writebackReceipts.Add(receipt);

    public void RegisterCleanup(IDisposable cleanupOwner)
    {
        ArgumentNullException.ThrowIfNull(cleanupOwner);
        _pendingCleanup.Add(cleanupOwner);
    }

    /// <summary>Settle deferred foreign/resource cleanup outside internal latches without losing <see cref="PrimaryOutcome"/>.</summary>
    public void SettlePendingCleanupOutsideLatches()
    {
        OperationScope.AssertNoInternalLatchHeld("SettlePendingCleanup");
        for (int i = _pendingCleanup.Count - 1; i >= 0; i--)
        {
            IDisposable item = _pendingCleanup[i];
            try
            {
                item.Dispose();
            }
            catch (Exception ex)
            {
                _cleanupFailures.Add($"{item.GetType().Name}: {ex.Message}");
            }
        }
        _pendingCleanup.Clear();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        try
        {
            SettlePendingCleanupOutsideLatches();
        }
        finally
        {
            ResultOwner?.Dispose();
            ResultOwner = null;
        }
    }
}

/// <summary>
/// Executes host function invocations following II-10 §§24–26 (<c>EvaluateHostCall</c>):
/// pre-reserved registered <see cref="InvocationAttempt"/>, demand-order frame preparation,
/// <c>CaptureValueStructural</c> ownership, atomic entry permit claim, latch-free foreign entry,
/// step-wise continuation revalidation, non-replay of accepted occurrences, and owned cleanup.
/// </summary>
public static unsafe class HostInvocation
{
    public const int DispETypeMismatch = unchecked((int)0x80020005);
    public const int DispEParamNotFound = unchecked((int)0x80020004);
    public const int VbaRuntimeError40040 = 40040;
    public const int AccessNameNotFoundScode = unchecked((int)0x800A0979);
    public const int AccessProcedureNotFound = 2517;
    public const int AccessWrongArgCountScode = unchecked((int)0x800A0987);

    public static HostInvocationOutcome PrepareAndExecute(
        FunctionDescriptor descriptor,
        HostFunctionRegistry? registry,
        SandboxPolicyPublisher policyPublisher,
        HostOperationScope operationScope,
        ReadOnlySpan<HostCallInput> inputs,
        HostExpressionRoute route,
        uint lcid,
        int expressionNodeId = 0,
        long inputOccurrence = 0,
        int nestedCallOrdinal = 0,
        InvocationAttempt? ancestorInvocation = null,
        long? pinnedPolicyGeneration = null,
        long? pinnedRegistryIncarnation = null,
        bool requiresExclusiveNestedGrant = false,
        bool enableOccurrenceReplayProtection = false,
        ExpressionUse use = ExpressionUse.Query,
        Func<InvocationAttempt, bool>? beforeInvokeHook = null,
        Func<InvocationAttempt, OwnedVariant, WritebackReceipt>? writebackHandler = null,
        Func<InvocationAttempt, CallFrameArgument, OwnedVariant, WritebackReceipt>? argumentWritebackHandler = null)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(policyPublisher);
        ArgumentNullException.ThrowIfNull(operationScope);
        if (writebackHandler is not null && argumentWritebackHandler is not null)
        {
            throw new ArgumentException("Specify either writebackHandler or argumentWritebackHandler, not both.", nameof(argumentWritebackHandler));
        }

        var occurrenceKey = new InvocationOccurrenceKey(
            operationScope.OperationIncarnation,
            descriptor.FunctionIdentity,
            expressionNodeId,
            inputOccurrence,
            nestedCallOrdinal);

        if (enableOccurrenceReplayProtection
            && operationScope.TryGetAcceptedOccurrence(occurrenceKey, out HostInvocationOutcome? accepted)
            && accepted is not null)
        {
            return accepted;
        }

        using var attempt = new InvocationAttempt(
            operationScope,
            expressionNodeId,
            inputOccurrence,
            nestedCallOrdinal,
            descriptor,
            route,
            ancestorInvocation,
            Math.Max(inputs.Length, descriptor.ArgumentContracts.Count));

        // Register attempt BEFORE any preparation or AddRef capable of reentry (II-10 §25).
        operationScope.RegisterAttempt(attempt);
        try
        {
            // Ancestor + queue-precedence check without sleeping on a suspended ancestor (T-EXPR-59).
            // Runs for both top-level (ancestorInvocation == null) and nested invocations so top-level host calls
            // also yield to queued exclusive X lock waiters.
            if (!operationScope.TryAcquireOrBorrowNestedGrant(requiresExclusiveNestedGrant, ancestorInvocation, out string? grantDenial))
            {
                string notModelled = ancestorInvocation is null
                    ? "NotModelled.QueuePrecedenceBlocked"
                    : "NotModelled.IncompatibleNestedGrant";
                return CompleteFailure(
                    attempt,
                    ExpressionFailure.Open(ExpressionPhase.Evaluate, notModelled, grantDenial!),
                    SandboxAdmissionCause.HostUnavailableOrUnsupportedRoute,
                    ExternalEntryState.NotEntered);
            }

            // Capture initial semantic/continuation dependency snapshot.
            long regInc = registry?.RegistryIncarnation ?? 0;
            long polGen = policyPublisher.Current.PolicyGeneration;
            attempt.SemanticDependencySnapshot = operationScope.CaptureSnapshot(regInc, polGen);
            attempt.ContinuationDependencySnapshot = attempt.SemanticDependencySnapshot;

            // Validate arity and bind positional + NamedDispid arguments onto ArgumentContracts (II-10 §24, F-93).
            int providedCount = inputs.Length;
            int contractCount = descriptor.ArgumentContracts.Count;
            if (!descriptor.IsVariadic && providedCount > descriptor.MaximumArguments)
            {
                ExpressionFailure arityFail = route == HostExpressionRoute.AccessApplicationEval
                    ? ExpressionFailure.Ace(ExpressionPhase.Bind, 2439, "The expression you entered has a function containing the wrong number of arguments.")
                    : ExpressionFailure.Ace(ExpressionPhase.Bind, AceError.WrongArgumentCount, ExpressionMessages.WrongArgumentCount);
                return CompleteFailure(attempt, arityFail, SandboxAdmissionCause.BindingTypeFailure, ExternalEntryState.NotEntered);
            }

            bool hasNamed = false;
            int posCount = 0;
            for (int i = 0; i < providedCount; i++)
            {
                bool isNamed = inputs[i].IsNamed || inputs[i].NamedDispid.HasValue;
                if (isNamed)
                {
                    hasNamed = true;
                }
                else
                {
                    if (hasNamed)
                    {
                        return CompleteFailure(
                            attempt,
                            ExpressionFailure.Open(
                                ExpressionPhase.Bind,
                                "NotModelled.InvalidNamedArgument",
                                $"Positional argument at index {i} cannot follow a named argument for '{descriptor.CanonicalName}'."),
                            SandboxAdmissionCause.BindingTypeFailure,
                            ExternalEntryState.NotEntered);
                    }
                    posCount++;
                }
            }

            if (!hasNamed && providedCount < descriptor.MinimumRequiredArguments)
            {
                ExpressionFailure arityFail = route == HostExpressionRoute.AccessApplicationEval
                    ? ExpressionFailure.Ace(ExpressionPhase.Bind, 2439, "The expression you entered has a function containing the wrong number of arguments.")
                    : ExpressionFailure.Ace(ExpressionPhase.Bind, AceError.WrongArgumentCount, ExpressionMessages.WrongArgumentCount);
                return CompleteFailure(attempt, arityFail, SandboxAdmissionCause.BindingTypeFailure, ExternalEntryState.NotEntered);
            }

            int totalSlots = descriptor.IsVariadic
                ? (hasNamed ? Math.Max(posCount, contractCount) : providedCount)
                : contractCount;
            int[] boundInputByParam = new int[totalSlots];
            Array.Fill(boundInputByParam, -1);

            for (int i = 0; i < posCount; i++)
            {
                boundInputByParam[i] = i;
            }

            if (hasNamed)
            {
                for (int i = posCount; i < providedCount; i++)
                {
                    if (inputs[i].NamedDispid is not { } dispid)
                    {
                        return CompleteFailure(
                            attempt,
                            ExpressionFailure.Open(
                                ExpressionPhase.Bind,
                                "NotModelled.InvalidNamedArgument",
                                $"Named argument at index {i} for '{descriptor.CanonicalName}' is missing NamedDispid."),
                            SandboxAdmissionCause.BindingTypeFailure,
                            ExternalEntryState.NotEntered);
                    }

                    int targetParam = -1;
                    for (int k = 0; k < contractCount; k++)
                    {
                        if (descriptor.ArgumentContracts[k].LogicalIndex == dispid)
                        {
                            targetParam = k;
                            break;
                        }
                    }

                    if (targetParam < 0)
                    {
                        return CompleteFailure(
                            attempt,
                            ExpressionFailure.Open(
                                ExpressionPhase.Bind,
                                "NotModelled.InvalidNamedArgument",
                                $"Named argument DISPID {dispid} does not match any parameter of '{descriptor.CanonicalName}'."),
                            SandboxAdmissionCause.BindingTypeFailure,
                            ExternalEntryState.NotEntered);
                    }

                    if (boundInputByParam[targetParam] >= 0)
                    {
                        return CompleteFailure(
                            attempt,
                            ExpressionFailure.Open(
                                ExpressionPhase.Bind,
                                "NotModelled.InvalidNamedArgument",
                                $"Parameter '{descriptor.ArgumentContracts[targetParam].Name}' (DISPID {dispid}) of '{descriptor.CanonicalName}' is bound more than once."),
                            SandboxAdmissionCause.BindingTypeFailure,
                            ExternalEntryState.NotEntered);
                    }

                    boundInputByParam[targetParam] = i;
                }

                for (int p = 0; p < contractCount; p++)
                {
                    if (boundInputByParam[p] < 0 && !descriptor.ArgumentContracts[p].IsOptional)
                    {
                        ExpressionFailure arityFail = route == HostExpressionRoute.AccessApplicationEval
                            ? ExpressionFailure.Ace(ExpressionPhase.Bind, 2439, "The expression you entered has a function containing the wrong number of arguments.")
                            : ExpressionFailure.Ace(ExpressionPhase.Bind, AceError.WrongArgumentCount, ExpressionMessages.WrongArgumentCount);
                        return CompleteFailure(attempt, arityFail, SandboxAdmissionCause.BindingTypeFailure, ExternalEntryState.NotEntered);
                    }
                }
            }

            // Build DispparamsMapper across total argument slots in parameter order (rgvarg reversed by parameter slot
            // so positional IDispatch invokers receive each resolved parameter in its declared slot while error indices
            // map back to the caller's LogicalSourceIndex and ExpressionNodeId).
            var mappings = new DispparamsArgumentMapping[totalSlots];
            int nextSyntheticLogical = providedCount;
            for (int p = 0; p < totalSlots; p++)
            {
                int rgvargIdx = totalSlots - 1 - p;
                int srcIdx = boundInputByParam[p];
                if (srcIdx >= 0)
                {
                    HostCallInput src = inputs[srcIdx];
                    mappings[p] = new DispparamsArgumentMapping(
                        rgvargIdx,
                        srcIdx,
                        p,
                        src.ExpressionNodeId,
                        src.IsNamed || src.NamedDispid.HasValue,
                        src.NamedDispid);
                }
                else
                {
                    mappings[p] = new DispparamsArgumentMapping(
                        rgvargIdx,
                        nextSyntheticLogical++,
                        p,
                        expressionNodeId,
                        IsNamed: false,
                        NamedDispid: null);
                }
            }
            var mapper = new DispparamsMapper(mappings);

            // Prepare arguments in parameter order (F-93, II-10 §25).
            var budget = AllocationBudget.Unbounded();
            for (int p = 0; p < totalSlots; p++)
            {
                ArgumentContract contract = p < contractCount
                    ? descriptor.ArgumentContracts[p]
                    : ArgumentContract.ByValVariant($"arg{p}", p);
                int srcIdx = boundInputByParam[p];
                HostCallInput input = srcIdx >= 0 ? inputs[srcIdx] : HostCallInput.Omitted(expressionNodeId);
                DispparamsArgumentMapping mapping = mappings[p];

                if (!TryPrepareArgument(
                    attempt,
                    p,
                    mapping,
                    contract,
                    input,
                    lcid,
                    route,
                    budget,
                    out CallFrameArgument? preparedArg,
                    out ExpressionFailure? prepFailure,
                    out SandboxAdmissionCause prepCause))
                {
                    return CompleteFailure(attempt, prepFailure!, prepCause, ExternalEntryState.NotEntered, mapper, mapping.LogicalSourceIndex);
                }

                attempt.AddArgumentCell(preparedArg!);

                // Revalidate after each preparation step capable of reentry (II-10 §25).
                if (operationScope.RevalidateContinuation(attempt.ContinuationDependencySnapshot) == ContinuationValidity.SemanticOwnerInvalid)
                {
                    return CompleteFailure(
                        attempt,
                        ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.ReentryInvalidatedPreparation", "Callback or preparation reentry invalidated the owning cursor/operation."),
                        SandboxAdmissionCause.EntryRevokedOrChanged,
                        ExternalEntryState.NotEntered);
                }
            }

            // Retain provider reference strictly outside all internal engine latches (II-10 §25).
            operationScope.AssertNoInternalLatchHeld("RetainProvider");
            IHostInvokerOwner retainedProvider = descriptor.RetainInvokerOutsideLock();
            attempt.ProviderReferenceOwner = retainedProvider;
            attempt.RegisterCleanup(retainedProvider);

            // Atomic policy/descriptor entry-permit claim (F-92 step 4, T-EXPR-57).
            PolicyEntryClaimResult claim = policyPublisher.TryClaimEntryPermit(
                descriptor,
                route,
                registry,
                pinnedPolicyGeneration,
                pinnedRegistryIncarnation);

            if (!claim.Granted)
            {
                ExpressionFailure denyFail = MapAdmissionDenial(descriptor.CanonicalName, claim.Cause, route, claim.Detail, use);
                return CompleteFailure(attempt, denyFail, claim.Cause, ExternalEntryState.NotEntered);
            }

            attempt.PolicyEntryReceipt = claim.Permit;

            if (beforeInvokeHook is not null && !beforeInvokeHook(attempt))
            {
                return CompleteFailure(
                    attempt,
                    ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.CancelledBeforeEntry", "Invocation cancelled before external provider entry."),
                    SandboxAdmissionCause.EntryRevokedOrChanged,
                    ExternalEntryState.NotEntered);
            }

            // Invoke retained provider strictly outside internal latches (II-10 §25).
            operationScope.AssertNoInternalLatchHeld("ProviderInvoke");
            var request = new HostInvokeRequest
            {
                InvocationId = attempt.InvocationId,
                FunctionIdentity = descriptor.FunctionIdentity,
                InvokedName = descriptor.CanonicalName,
                MemberKind = descriptor.MemberKind,
                Route = route,
                Lcid = lcid,
                Arguments = attempt.ArgumentCells,
                Attempt = attempt,
            };

            HostInvokeOutcome invokeOutcome = retainedProvider.Invoke(request);
            attempt.ExternalEntryState = invokeOutcome.EntryState;
            attempt.ExternalEntryCount = invokeOutcome.EntryState == ExternalEntryState.Entered ? 1 : 0;
            attempt.HasAcceptedEffectReceipt = invokeOutcome.EntryState != ExternalEntryState.NotEntered;

            if (!invokeOutcome.Succeeded)
            {
                DispparamsArgumentMapping? errMapping = null;
                int? mappedLogicalIdx = invokeOutcome.ArgumentErrorIndex;
                if (invokeOutcome.ArgumentErrorIndex is { } errIdx && errIdx >= 0 && errIdx < mapper.Count)
                {
                    errMapping = invokeOutcome.ArgumentIndexIsReversedDispparams
                        ? mapper.FromDispparamsIndex(errIdx)
                        : (mapper.TryFromParameterIndex(errIdx, out DispparamsArgumentMapping byParam)
                            ? byParam
                            : mapper.FromLogicalIndex(errIdx));
                    mappedLogicalIdx = errMapping.Value.LogicalSourceIndex;
                }

                ExpressionFailure fail = invokeOutcome.MappedFailure ?? MapProviderFailure(descriptor.CanonicalName, invokeOutcome, route, mappedLogicalIdx);
                return CompleteFailure(
                    attempt,
                    fail,
                    SandboxAdmissionCause.Allowed,
                    invokeOutcome.EntryState,
                    exceptionInfo: invokeOutcome.ExceptionInfo,
                    mappedLogicalErrorArgIndex: mappedLogicalIdx,
                    mappedErrorArgument: errMapping);
            }

            // Capture returned ownership cleanly before writeback or continuation checks.
            OwnedVariant returnedValue = invokeOutcome.ReturnValue ?? OwnedVariant.Empty();
            if (invokeOutcome.ReturnedByRefReferentRequiresSnapshot || VarTypes.IsByRef(returnedValue.Type))
            {
                try
                {
                    OwnedVariant snapshot = returnedValue.CopyIndirect();
                    returnedValue.Dispose();
                    returnedValue = snapshot;
                }
                catch (Exception ex)
                {
                    returnedValue.Dispose();
                    return CompleteFailure(
                        attempt,
                        ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.ByRefReturnSnapshot", ex.Message),
                        SandboxAdmissionCause.BindingTypeFailure,
                        invokeOutcome.EntryState);
                }
            }

            if (!descriptor.ResultContract.IsTagPermitted(returnedValue.Type))
            {
                returnedValue.Dispose();
                return CompleteFailure(
                    attempt,
                    ExpressionFailure.Ace(ExpressionPhase.Evaluate, AceError.TypeMismatch, ExpressionMessages.Kernel(AceError.TypeMismatch)),
                    SandboxAdmissionCause.BindingTypeFailure,
                    invokeOutcome.EntryState);
            }

            // Normalize VT_BOOL -> VT_I2 -1/0 when expression/SQL contract requests it (r-access-host/generated-module, sandbox-control).
            if (descriptor.ResultContract.NormalizeBoolToInt16InExpression && returnedValue.Type == VarType.Bool)
            {
                short v = *(short*)&returnedValue.Pointer->Int64;
                returnedValue.Dispose();
                returnedValue = OwnedVariant.FromInt16(v != 0 ? (short)-1 : (short)0);
            }

            attempt.ResultOwner = returnedValue;

            // Step-wise writeback / continuation revalidation (II-10 §§24–25).
            if (writebackHandler is not null || argumentWritebackHandler is not null)
            {
                for (int i = 0; i < attempt.ArgumentCells.Count; i++)
                {
                    CallFrameArgument arg = attempt.ArgumentCells[i];
                    if (!arg.IsByRef)
                    {
                        continue;
                    }
                    if (operationScope.RevalidateContinuation(attempt.ContinuationDependencySnapshot) == ContinuationValidity.SemanticOwnerInvalid)
                    {
                        return CompleteFailure(
                            attempt,
                            ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.ContinuationInvalidatedBeforeWriteback", "Callback reentry invalidated semantic continuation before ByRef writeback."),
                            SandboxAdmissionCause.Allowed,
                            invokeOutcome.EntryState,
                            continuationValidity: ContinuationValidity.SemanticOwnerInvalid);
                    }
                    WritebackReceipt wb = argumentWritebackHandler is not null
                        ? argumentWritebackHandler(attempt, arg, returnedValue)
                        : writebackHandler!(attempt, returnedValue);
                    attempt.AddWritebackReceipt(wb);
                    if (!wb.Completed)
                    {
                        return CompleteFailure(
                            attempt,
                            ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.WritebackFailed", wb.FailureDetail ?? "ByRef writeback failed."),
                            SandboxAdmissionCause.Allowed,
                            invokeOutcome.EntryState,
                            continuationValidity: operationScope.RevalidateContinuation(attempt.ContinuationDependencySnapshot));
                    }
                }
            }

            // Final continuation check without repeating accepted external effects (II-10 §26, T-EXPR-58).
            ContinuationValidity validity = operationScope.RevalidateContinuation(attempt.ContinuationDependencySnapshot);
            if (validity == ContinuationValidity.SemanticOwnerInvalid)
            {
                return CompleteFailure(
                    attempt,
                    ExpressionFailure.Open(
                        ExpressionPhase.Evaluate,
                        "NotModelled.ContinuationInvalidatedByReentry",
                        $"Callback reentry invalidated semantic owner (operation={attempt.OperationIncarnation}, cursor={attempt.ContinuationDependencySnapshot.CursorIncarnation}); retained result will not publish to new incarnation and external effect will not replay."),
                    SandboxAdmissionCause.Allowed,
                    invokeOutcome.EntryState,
                    continuationValidity: ContinuationValidity.SemanticOwnerInvalid);
            }

            // Transfer accepted value once to consumer, then settle deferred cleanup outside latches and revalidate before recording/returning (II-10 §25).
            OwnedVariant consumerValue = attempt.ResultOwner;
            attempt.ResultOwner = null;

            attempt.SettlePendingCleanupOutsideLatches();
            ContinuationValidity postCleanupValidity = operationScope.RevalidateContinuation(attempt.ContinuationDependencySnapshot);
            if (postCleanupValidity == ContinuationValidity.SemanticOwnerInvalid)
            {
                consumerValue.Dispose();
                return CompleteFailure(
                    attempt,
                    ExpressionFailure.Open(
                        ExpressionPhase.Evaluate,
                        "NotModelled.ContinuationInvalidatedByCleanupReentry",
                        "Deferred cleanup reentry invalidated the semantic owner before final publication."),
                    SandboxAdmissionCause.Allowed,
                    invokeOutcome.EntryState,
                    continuationValidity: ContinuationValidity.SemanticOwnerInvalid);
            }

            ContinuationValidity finalValidity = postCleanupValidity == ContinuationValidity.PhysicalPreparationStale
                ? ContinuationValidity.PhysicalPreparationStale
                : validity;

            var successOutcome = new HostInvocationOutcome
            {
                Succeeded = true,
                AdmissionCause = SandboxAdmissionCause.Allowed,
                EntryState = invokeOutcome.EntryState,
                ContinuationValidity = finalValidity,
                NeedsPhysicalReprepare = finalValidity == ContinuationValidity.PhysicalPreparationStale,
                WritebackReceipts = [.. attempt.WritebackReceipts],
                CleanupFailures = [.. attempt.CleanupFailures],
            };
            successOutcome.SetValue(consumerValue);
            attempt.PrimaryOutcome = successOutcome;

            // Record accepted occurrence only after cleanup & post-cleanup continuation check succeed (T-EXPR-56).
            if (enableOccurrenceReplayProtection)
            {
                operationScope.RecordAcceptedOccurrence(occurrenceKey, successOutcome);
            }

            return successOutcome;
        }
        finally
        {
            operationScope.UnregisterAttempt(attempt);
        }
    }

    private static bool TryPrepareArgument(
        InvocationAttempt attempt,
        int logicalIndex,
        DispparamsArgumentMapping mapping,
        ArgumentContract contract,
        HostCallInput input,
        uint lcid,
        HostExpressionRoute route,
        AllocationBudget budget,
        out CallFrameArgument? prepared,
        out ExpressionFailure? failure,
        out SandboxAdmissionCause cause)
    {
        prepared = null;
        failure = null;
        cause = SandboxAdmissionCause.Allowed;

        // Omitted optional argument (F-93, r-access-host/generated-module CalcDbOpt).
        if (input.IsOmitted)
        {
            if (!contract.IsOptional)
            {
                failure = ExpressionFailure.Ace(ExpressionPhase.Bind, AceError.WrongArgumentCount, ExpressionMessages.WrongArgumentCount);
                cause = SandboxAdmissionCause.BindingTypeFailure;
                return false;
            }
            if (contract.DefaultKind == OptionalDefaultKind.TypedDefault)
            {
                OwnedVariant defVal = MaterializeDefault(contract.DefaultValue, contract.DeclaredType);
                bool wasCoerced = false;
                if (contract.DeclaredType != VarType.Variant
                    && contract.CoercionRule != ArgumentCoercionRule.Variant
                    && defVal.Type != contract.DeclaredType)
                {
                    if (contract.CoercionRule == ArgumentCoercionRule.Exact || defVal.Type == VarType.Null)
                    {
                        defVal.Dispose();
                        failure = MapCoercionFailure(DispETypeMismatch, route, mapping.ExpressionNodeId);
                        cause = SandboxAdmissionCause.BindingTypeFailure;
                        return false;
                    }
                    OwnedVariant? coercedDef = OwnedVariant.ChangeType(defVal.Pointer, contract.DeclaredType, lcid, out int defHr);
                    defVal.Dispose();
                    if (coercedDef is null)
                    {
                        failure = MapCoercionFailure(defHr, route, mapping.ExpressionNodeId);
                        cause = SandboxAdmissionCause.BindingTypeFailure;
                        return false;
                    }
                    defVal = coercedDef;
                    wasCoerced = true;
                }
                CallFrameArgumentKind kind = contract.Direction == ArgumentDirection.ByRef
                    ? CallFrameArgumentKind.ByRefTemporary
                    : (contract.DeclaredType == VarType.Variant || contract.CoercionRule == ArgumentCoercionRule.Variant)
                        ? defVal.Type switch
                        {
                            VarType.Empty => CallFrameArgumentKind.ExplicitEmpty,
                            VarType.Null => CallFrameArgumentKind.ExplicitNull,
                            VarType.Error => unchecked((int)defVal.Pointer->Int64) == DispEParamNotFound && contract.IsOptional
                                ? CallFrameArgumentKind.MissingOptional
                                : CallFrameArgumentKind.ExplicitError,
                            _ => CallFrameArgumentKind.Scalar,
                        }
                        : CallFrameArgumentKind.Scalar;
                prepared = new CallFrameArgument(
                    logicalIndex, mapping.DispparamsIndex, mapping.ExpressionNodeId, contract.Name,
                    contract, kind, defVal, null, CaptureBranch.NoForeignCode, wasCoerced: wasCoerced);
                return true;
            }
            prepared = new CallFrameArgument(
                logicalIndex, mapping.DispparamsIndex, mapping.ExpressionNodeId, contract.Name,
                contract, CallFrameArgumentKind.MissingOptional, OwnedVariant.Missing(), null, CaptureBranch.NoForeignCode, wasCoerced: false);
            return true;
        }

        // Genuine writable ByRef alias group (F-93, T-EXPR-54).
        OwnedVariant? aliasSnapshot = null;
        if (input.AliasCell is { } aliasCell)
        {
            if (contract.Direction == ArgumentDirection.ByRef && contract.AliasPolicy == ArgumentAliasPolicy.PreserveByRefAlias)
            {
                if (aliasCell.DeclaredType != contract.DeclaredType
                    || (contract.DeclaredType != VarType.Variant && aliasCell.CurrentValue.Type != contract.DeclaredType))
                {
                    failure = ExpressionFailure.Open(
                        ExpressionPhase.Evaluate,
                        "NotModelled.IncompatibleByRefAlias",
                        $"ByRef alias cell '{aliasCell.VariableIdentity}' (declared {aliasCell.DeclaredType}, runtime {aliasCell.CurrentValue.Type}) is incompatible with parameter '{contract.Name}' (declared {contract.DeclaredType}).");
                    cause = SandboxAdmissionCause.BindingTypeFailure;
                    return false;
                }
                prepared = new CallFrameArgument(
                    logicalIndex, mapping.DispparamsIndex, mapping.ExpressionNodeId, contract.Name,
                    contract, CallFrameArgumentKind.ByRefAliasGroup, null, aliasCell, CaptureBranch.NoForeignCode, wasCoerced: false,
                    mapping.IsNamed, mapping.NamedDispid);
                return true;
            }
            // Independent snapshot so callee mutation cannot mutate the caller's alias cell; fall through to the
            // standard Variant / Exact / OleAutomationCoerce pipeline below so typed parameters still enforce
            // Exact tag checks, Automation coercion, and VT_NULL rejection while ByRef contracts under
            // TemporaryCellOnly / IndependentSnapshot emit CallFrameArgumentKind.ByRefTemporary (IsByRef == true).
            aliasSnapshot = aliasCell.ReadSnapshot();
        }

        NativeVariant raw = aliasSnapshot is not null ? *aliasSnapshot.Pointer : input.Variant;
        CaptureResult? byRefUnwrapped = null;
        try
        {
            // Preserve Empty, Null, Error explicitly when target is Variant (F-93, generated-module).
            if (contract.DeclaredType == VarType.Variant || contract.CoercionRule == ArgumentCoercionRule.Variant)
            {
                CaptureResult captured = ValueCapture.Capture(&raw, new CaptureContract { DereferenceByRef = true }, budget);
                if (!captured.Succeeded || captured.Value is null)
                {
                    failure = ExpressionFailure.Open(
                        ExpressionPhase.Evaluate,
                        "NotModelled.ValueCapture",
                        captured.Failure?.Detail ?? "Value capture failed.");
                    cause = SandboxAdmissionCause.BindingTypeFailure;
                    return false;
                }

                VarType capturedVt = captured.Value.Type;
                CallFrameArgumentKind argKind = contract.Direction == ArgumentDirection.ByRef
                    ? CallFrameArgumentKind.ByRefTemporary
                    : capturedVt switch
                    {
                        VarType.Empty => CallFrameArgumentKind.ExplicitEmpty,
                        VarType.Null => CallFrameArgumentKind.ExplicitNull,
                        VarType.Error => unchecked((int)captured.Value.Pointer->Int64) == DispEParamNotFound && contract.IsOptional
                            ? CallFrameArgumentKind.MissingOptional
                            : CallFrameArgumentKind.ExplicitError,
                        _ => CallFrameArgumentKind.Scalar,
                    };

                prepared = new CallFrameArgument(
                    logicalIndex, mapping.DispparamsIndex, mapping.ExpressionNodeId, contract.Name,
                    contract, argKind, captured.Value, null, captured.Branch, wasCoerced: false,
                    mapping.IsNamed, mapping.NamedDispid);
                return true;
            }

            // For typed parameters, unwrap ByRef once so tag and Null checks inspect the dereferenced value.
            if (VarTypes.IsByRef((VarType)raw.Vt))
            {
                byRefUnwrapped = ValueCapture.Capture(&raw, new CaptureContract { DereferenceByRef = true }, budget);
                if (!byRefUnwrapped.Succeeded || byRefUnwrapped.Value is null)
                {
                    failure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.ValueCapture", byRefUnwrapped.Failure?.Detail ?? "Value capture failed.");
                    cause = SandboxAdmissionCause.BindingTypeFailure;
                    return false;
                }
            }

            VarType effectiveVt = byRefUnwrapped is not null ? byRefUnwrapped.Value!.Type : (VarType)raw.Vt;
            NativeVariant* effectivePtr = byRefUnwrapped is not null ? byRefUnwrapped.Value!.Pointer : &raw;

            // Typed parameter: check Exact vs OleAutomationCoerce.
            if (contract.CoercionRule == ArgumentCoercionRule.Exact)
            {
                if (effectiveVt != contract.DeclaredType)
                {
                    byRefUnwrapped?.Value?.Dispose();
                    failure = MapCoercionFailure(DispETypeMismatch, route, mapping.ExpressionNodeId);
                    cause = SandboxAdmissionCause.BindingTypeFailure;
                    return false;
                }
                OwnedVariant ownedExact;
                CaptureBranch? exactBranch;
                if (byRefUnwrapped is not null)
                {
                    ownedExact = byRefUnwrapped.Value!;
                    exactBranch = byRefUnwrapped.Branch;
                }
                else
                {
                    CaptureResult exactCap = ValueCapture.Capture(&raw, new CaptureContract { DereferenceByRef = true }, budget);
                    if (!exactCap.Succeeded || exactCap.Value is null)
                    {
                        failure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.ValueCapture", exactCap.Failure?.Detail ?? "Value capture failed.");
                        cause = SandboxAdmissionCause.BindingTypeFailure;
                        return false;
                    }
                    ownedExact = exactCap.Value;
                    exactBranch = exactCap.Branch;
                }
                CallFrameArgumentKind exactKind = contract.Direction == ArgumentDirection.ByRef
                    ? CallFrameArgumentKind.ByRefTemporary
                    : CallFrameArgumentKind.Scalar;
                prepared = new CallFrameArgument(
                    logicalIndex, mapping.DispparamsIndex, mapping.ExpressionNodeId, contract.Name,
                    contract, exactKind, ownedExact, null, exactBranch, wasCoerced: false,
                    mapping.IsNamed, mapping.NamedDispid);
                return true;
            }

            if (effectiveVt == contract.DeclaredType)
            {
                OwnedVariant ownedSame;
                CaptureBranch? sameBranch;
                if (byRefUnwrapped is not null)
                {
                    ownedSame = byRefUnwrapped.Value!;
                    sameBranch = byRefUnwrapped.Branch;
                }
                else
                {
                    CaptureResult sameCap = ValueCapture.Capture(&raw, new CaptureContract { DereferenceByRef = true }, budget);
                    if (!sameCap.Succeeded || sameCap.Value is null)
                    {
                        failure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.ValueCapture", sameCap.Failure?.Detail ?? "Value capture failed.");
                        cause = SandboxAdmissionCause.BindingTypeFailure;
                        return false;
                    }
                    ownedSame = sameCap.Value;
                    sameBranch = sameCap.Branch;
                }
                CallFrameArgumentKind sameKind = contract.Direction == ArgumentDirection.ByRef
                    ? CallFrameArgumentKind.ByRefTemporary
                    : CallFrameArgumentKind.Scalar;
                prepared = new CallFrameArgument(
                    logicalIndex, mapping.DispparamsIndex, mapping.ExpressionNodeId, contract.Name,
                    contract, sameKind, ownedSame, null, sameBranch, wasCoerced: false,
                    mapping.IsNamed, mapping.NamedDispid);
                return true;
            }

            if (effectiveVt == VarType.Null)
            {
                byRefUnwrapped?.Value?.Dispose();
                // Typed VBA parameter cannot receive Null (Invalid use of Null / Type mismatch).
                failure = MapCoercionFailure(DispETypeMismatch, route, mapping.ExpressionNodeId);
                cause = SandboxAdmissionCause.BindingTypeFailure;
                return false;
            }

            // Coerce to declared type under explicit LCID (r-access-host/generated-module CalcDbDouble("2") -> 4, "abc" -> type mismatch).
            OwnedVariant? coerced = OwnedVariant.ChangeType(effectivePtr, contract.DeclaredType, lcid, out int hr);
            byRefUnwrapped?.Value?.Dispose();
            if (coerced is null)
            {
                failure = MapCoercionFailure(hr, route, mapping.ExpressionNodeId);
                cause = SandboxAdmissionCause.BindingTypeFailure;
                return false;
            }

            CallFrameArgumentKind coercedKind = contract.Direction == ArgumentDirection.ByRef
                ? CallFrameArgumentKind.ByRefTemporary
                : CallFrameArgumentKind.Scalar;
            prepared = new CallFrameArgument(
                logicalIndex, mapping.DispparamsIndex, mapping.ExpressionNodeId, contract.Name,
                contract, coercedKind, coerced, null, CaptureBranch.NoForeignCode, wasCoerced: true,
                mapping.IsNamed, mapping.NamedDispid);
            return true;
        }
        finally
        {
            aliasSnapshot?.Dispose();
        }
    }

    private static OwnedVariant MaterializeDefault(object? value, VarType declaredType)
    {
        if (value is OptionalDefaultValue exact)
        {
            return exact.ToOwnedVariant();
        }
        if (value is null)
        {
            return declaredType == VarType.Variant ? OwnedVariant.Empty() : OwnedVariant.Null();
        }
        if (value is DBNull)
        {
            return OwnedVariant.Null();
        }
        return value switch
        {
            CurrencyProjection cy => cy.ToOwnedVariant(),
            OleDateProjection od => od.ToOwnedVariant(),
            BstrProjection bs => bs.ToOwnedVariant(),
            DecimalValue dv => OwnedVariant.FromDecimal(dv),
            ManagedVariantProjection mvp => mvp.ToOwnedVariant(),
            int i4 => OwnedVariant.FromInt32(i4),
            short i2 => OwnedVariant.FromInt16(i2),
            byte ui1 => OwnedVariant.FromByte(ui1),
            long i8 => OwnedVariant.FromInt64(i8),
            double r8 => OwnedVariant.FromDouble(r8),
            float r4 => OwnedVariant.FromSingle(r4),
            bool b => OwnedVariant.FromBoolean(b),
            decimal dec => OwnedVariant.FromDecimal(DecimalValue.FromDecimal(dec)),
            string s => OwnedVariant.FromText(s),
            DateTime dt => OwnedVariant.FromDate(dt.ToOADate()),
            _ => throw new NotSupportedException($"Unsupported default value type '{value.GetType().Name}'."),
        };
    }

    private static ExpressionFailure MapCoercionFailure(int hr, HostExpressionRoute route, int site)
    {
        // r-access-host/generated-module: CalcDbDouble("abc") gives DISP_E_TYPEMISMATCH on Run, 0x800A000D (13) in Eval, 3464 in SQL.
        int number = hr == unchecked((int)0x8002000A) // DISP_E_OVERFLOW
            ? AceError.Overflow
            : (route == HostExpressionRoute.AccessApplicationEval ? 13 : AceError.TypeMismatch);
        return ExpressionFailure.Ace(ExpressionPhase.Evaluate, number, ExpressionMessages.Kernel(number)) with { Site = site };
    }

    internal static ExpressionFailure MapAdmissionDenial(
        string name,
        SandboxAdmissionCause cause,
        HostExpressionRoute route,
        string? detail = null,
        ExpressionUse use = ExpressionUse.Query)
    {
        return cause switch
        {
            SandboxAdmissionCause.BindingTypeFailure =>
                ExpressionFailure.Ace(ExpressionPhase.Bind, AceError.WrongArgumentCount, detail ?? ExpressionMessages.WrongArgumentCount) with { Subject = name },
            SandboxAdmissionCause.MissingHostContext or SandboxAdmissionCause.PolicyDenied or SandboxAdmissionCause.MissingOrAmbiguousIdentity or SandboxAdmissionCause.EntryRevokedOrChanged or SandboxAdmissionCause.UnknownCapabilityMetadata =>
                route == HostExpressionRoute.AccessApplicationEval
                    ? ExpressionFailure.Ace(ExpressionPhase.Bind, 2425, "The expression you entered has a function name that Microsoft Access can't find.") with { Subject = name }
                    : use is ExpressionUse.DefaultValue or ExpressionUse.ValidationRule && route != HostExpressionRoute.OptInDnaHost
                        ? ExpressionFailure.Ace(ExpressionPhase.Bind, 3388, $"Unknown function '{name}' in validation expression or default value.") with { Subject = name }
                        : use == ExpressionUse.Find
                            ? ExpressionFailure.Ace(ExpressionPhase.Bind, 3072, ExpressionMessages.UnknownFunction) with { Subject = name }
                            : ExpressionFailure.Ace(ExpressionPhase.Bind, 3085, ExpressionMessages.UndefinedFunction(name)) with { Subject = name },
            SandboxAdmissionCause.HostUnavailableOrUnsupportedRoute when use is ExpressionUse.DefaultValue or ExpressionUse.ValidationRule && route != HostExpressionRoute.OptInDnaHost =>
                ExpressionFailure.Ace(ExpressionPhase.Bind, 3388, $"Unknown function '{name}' in validation expression or default value.") with { Subject = name },
            _ => ExpressionFailure.Open(ExpressionPhase.Admit, "NotModelled.HostAdmission", detail ?? $"{name}: host admission failed ({cause})"),
        };
    }

    private static ExpressionFailure MapProviderFailure(
        string name,
        HostInvokeOutcome outcome,
        HostExpressionRoute route,
        int? mappedLogicalArgIndex)
    {
        int number = outcome.ErrorNumber ?? outcome.ExceptionInfo?.Scode switch
        {
            unchecked((int)0x800A9C68) => VbaRuntimeError40040,
            unchecked((int)0x800A000D) => 13,
            unchecked((int)0x800A0979) => 2425,
            unchecked((int)0x800A09D5) => AccessProcedureNotFound,
            _ => route == HostExpressionRoute.AccessHostedDao || route == HostExpressionRoute.StandaloneDao
                ? 3072 // r-access-dialog/runtime-query-end & qualified.md R-UDF-1 UDF-ERROR: query field gets 3072
                : VbaRuntimeError40040,
        };
        string msg = outcome.ExceptionInfo?.Description
            ?? outcome.ExceptionInfo?.IErrorInfoDescription
            ?? (mappedLogicalArgIndex is { } idx
                ? $"{name}: provider failed at logical argument {idx} (hr=0x{outcome.HResult:X8})."
                : $"{name}: provider failed (hr=0x{outcome.HResult:X8}).");
        return ExpressionFailure.Ace(ExpressionPhase.Evaluate, number, msg) with { Subject = name };
    }

    private static HostInvocationOutcome CompleteFailure(
        InvocationAttempt attempt,
        ExpressionFailure failure,
        SandboxAdmissionCause cause,
        ExternalEntryState entryState,
        DispparamsMapper? mapper = null,
        int? logicalArgIndex = null,
        ContinuationValidity continuationValidity = ContinuationValidity.Valid,
        HostExceptionInfo? exceptionInfo = null,
        int? mappedLogicalErrorArgIndex = null,
        DispparamsArgumentMapping? mappedErrorArgument = null)
    {
        attempt.ImmediateErrorOwner = failure;
        attempt.SettlePendingCleanupOutsideLatches();

        DispparamsArgumentMapping? argMap = mappedErrorArgument;
        if (argMap is null && mapper is not null && logicalArgIndex is { } idx)
        {
            argMap = mapper.FromLogicalIndex(idx);
            mappedLogicalErrorArgIndex ??= idx;
        }

        var outcome = new HostInvocationOutcome
        {
            Succeeded = false,
            Failure = failure,
            AdmissionCause = cause,
            EntryState = entryState,
            ContinuationValidity = continuationValidity,
            ExceptionInfo = exceptionInfo,
            MappedLogicalErrorArgumentIndex = mappedLogicalErrorArgIndex,
            MappedErrorArgument = argMap,
            WritebackReceipts = [.. attempt.WritebackReceipts],
            CleanupFailures = [.. attempt.CleanupFailures],
        };
        attempt.PrimaryOutcome = outcome;
        return outcome;
    }
}
