using static CalcDb.Com.Odbc.OdbcAbiConstants;

namespace CalcDb.Com.Odbc;

/// <summary>Connection handle state (ODBC 3.8 C2/C4/C6 plus unresolved seam for <c>W-L6/mutation-transaction-cancel</c>).</summary>
internal enum OdbcConnectionState : byte
{
    Allocated = 1,
    Connected = 2,
    InManualTransaction = 3,
    Unresolved = 4,
}

/// <summary>
/// Statement handle state machine (II-14 §§31, 34; A-02 <c>R-ODBC-1</c> <c>ODBC-STATE</c>, <c>T-PLAT-58</c>).
/// Leaves clean extension seams for <c>W-L6/bound-query-streams</c> (<c>nn75</c>) and
/// <c>W-L6/mutation-transaction-cancel</c> (<c>p2bs</c>).
/// </summary>
internal enum OdbcStatementState : byte
{
    Allocated = 1,
    Prepared = 2,
    Executed = 3,
    CursorOpen = 4,
    NeedData = 5,
    SuspendedUnresolved = 6,
}

/// <summary>Base class for every live ODBC 3.8 handle (<c>ENV</c>, <c>DBC</c>, <c>STMT</c>, <c>DESC</c>).</summary>
internal abstract class OdbcHandle
{
    protected OdbcHandle(nint handleValue, short handleType)
    {
        HandleValue = handleValue;
        HandleType = handleType;
    }

    public nint HandleValue { get; }
    public short HandleType { get; }
    public OdbcDiagnosticArea Diagnostics { get; } = new();
    public bool IsFreed { get; internal set; }

    /// <summary>Named refusal reason (<c>NotModelled.*</c>) when the last operation refused an unmodelled branch.</summary>
    public string? LastRefusalReason { get; internal set; }
}

/// <summary>
/// Process-wide, thread-safe non-aliasing handle table (II-14 §§31–32; <c>ODBC-STATE</c>, <c>ODBC-ABI</c>).
/// Assigns monotonically increasing 64-bit handle values with non-zero upper 32 bits so handles never alias
/// after free and any buggy 32-bit truncation is structurally caught on Windows x64.
/// </summary>
internal sealed class OdbcHandleTable
{
    public static OdbcHandleTable Default { get; } = new();

    private readonly Lock _gate = new();
    private readonly Dictionary<nint, OdbcHandle> _live = [];
    private long _nextSequence;

    public int LiveCount
    {
        get
        {
            lock (_gate)
            {
                return _live.Count;
            }
        }
    }

    public nint AllocateValue(short handleType)
    {
        long seq = Interlocked.Increment(ref _nextSequence);
        // High 32 bits carry a non-zero domain marker + handle type tag (always positive 64-bit nint).
        long raw = (0x0000_0100L + handleType) << 32 | (seq & 0xFFFF_FFFFL);
        return (nint)raw;
    }

    public void Register(OdbcHandle handle)
    {
        lock (_gate)
        {
            _live.Add(handle.HandleValue, handle);
        }
    }

    public bool TryGet(short handleType, nint rawHandle, out OdbcHandle? handle)
    {
        if (rawHandle == SQL_NULL_HANDLE)
        {
            handle = null;
            return false;
        }
        lock (_gate)
        {
            if (_live.TryGetValue(rawHandle, out OdbcHandle? found) &&
                !found.IsFreed &&
                found.HandleType == handleType)
            {
                handle = found;
                return true;
            }
        }
        handle = null;
        return false;
    }

    public bool TryGet<T>(short handleType, nint rawHandle, out T? handle)
        where T : OdbcHandle
    {
        if (TryGet(handleType, rawHandle, out OdbcHandle? found) && found is T typed)
        {
            handle = typed;
            return true;
        }
        handle = null;
        return false;
    }

    public void Unregister(OdbcHandle handle)
    {
        lock (_gate)
        {
            handle.IsFreed = true;
            _live.Remove(handle.HandleValue);
        }
    }
}

/// <summary>ODBC 3.8 environment handle (<c>SQL_HANDLE_ENV</c>).</summary>
internal sealed class OdbcEnvironmentHandle : OdbcHandle
{
    private readonly Lock _childrenGate = new();
    private readonly HashSet<OdbcConnectionHandle> _connections = [];
    private readonly List<OdbcConnectionHandle> _connectionOrder = [];

    public OdbcEnvironmentHandle(nint handleValue)
        : base(handleValue, SQL_HANDLE_ENV)
    {
    }

    /// <summary><c>SQL_ATTR_ODBC_VERSION</c>; must be set (<c>SQL_OV_ODBC3</c> or <c>SQL_OV_ODBC3_80</c>) before allocating a DBC.</summary>
    public uint? OdbcVersion { get; set; }
    public uint ConnectionPooling { get; set; } = SQL_CP_OFF;
    public uint CpMatch { get; set; } = SQL_CP_STRICT_MATCH;
    public int OutputNts { get; set; } = SQL_TRUE;

    /// <summary>Most recent environment-level <c>SQLEndTran</c> per-connection participant receipt (<c>T-PLAT-64</c>).</summary>
    public OdbcEnvironmentEndTranReceipt? LastEndTranReceipt { get; internal set; }

    public int ConnectionCount { get { lock (_childrenGate) { return _connections.Count; } } }
    public bool HasLiveConnections { get { lock (_childrenGate) { return _connections.Count > 0; } } }

    internal void RegisterConnection(OdbcConnectionHandle dbc)
    {
        lock (_childrenGate)
        {
            if (_connections.Add(dbc))
            {
                _connectionOrder.Add(dbc);
            }
        }
    }

    internal void UnregisterConnection(OdbcConnectionHandle dbc)
    {
        lock (_childrenGate)
        {
            if (_connections.Remove(dbc))
            {
                _connectionOrder.Remove(dbc);
            }
        }
    }

    internal OdbcConnectionHandle[] GetConnectionsSnapshot()
    {
        lock (_childrenGate)
        {
            return _connectionOrder.Count > 0 ? [.. _connectionOrder] : [];
        }
    }
}

/// <summary>ODBC 3.8 connection handle (<c>SQL_HANDLE_DBC</c>).</summary>
internal sealed class OdbcConnectionHandle : OdbcHandle
{
    private readonly Lock _childrenGate = new();
    private readonly HashSet<OdbcStatementHandle> _statements = [];
    private readonly HashSet<OdbcDescriptorHandle> _explicitDescriptors = [];
    private int _state = (int)OdbcConnectionState.Allocated;
    private OdbcOperationCancellationOwner? _activeConnectionOperation;
    private OdbcCancelReceipt? _lastCancelReceipt;
    private long _operationIncarnation;

    public OdbcConnectionHandle(nint handleValue, OdbcEnvironmentHandle parentEnvironment)
        : base(handleValue, SQL_HANDLE_DBC)
    {
        ParentEnvironment = parentEnvironment;
        Identity = OdbcDriverIdentity.DefaultDirectModel;
    }

    public OdbcEnvironmentHandle ParentEnvironment { get; }
    public OdbcDriverIdentity Identity { get; }
    public OdbcConnectionState State
    {
        get => (OdbcConnectionState)Volatile.Read(ref _state);
        internal set => Volatile.Write(ref _state, (int)value);
    }
    public OdbcOpenDatabase? Database { get; internal set; }
    public OdbcConnectionString? ActiveConnectionString { get; internal set; }

    /// <summary>Most recent per-connection <c>SQLEndTran</c> outcome receipt (preserved across <see cref="OdbcConnectionState.Unresolved"/>; <c>T-PLAT-64</c>).</summary>
    public OdbcTransactionParticipantReceipt? LastTransactionReceipt { get; internal set; }

    /// <summary>Most recent <c>SQLCancelHandle(SQL_HANDLE_DBC, ...)</c> receipt (<c>T-PLAT-63</c>).</summary>
    public OdbcCancelReceipt? LastCancelReceipt
    {
        get => Volatile.Read(ref _lastCancelReceipt);
        internal set => Volatile.Write(ref _lastCancelReceipt, value);
    }

    /// <summary>Lock-free active connection-level operation cancellation owner (e.g. during <c>SQLEndTran</c>).</summary>
    public OdbcOperationCancellationOwner? ActiveConnectionOperation
    {
        get => Volatile.Read(ref _activeConnectionOperation);
        internal set => Volatile.Write(ref _activeConnectionOperation, value);
    }

    internal long NextOperationIncarnation() => Interlocked.Increment(ref _operationIncarnation);

    // Connection attributes (AccessMode keeps the caller's configured pre-connect mode across SQLDisconnect).
    public uint AccessMode { get; set; } = SQL_MODE_READ_WRITE;
    public uint EffectiveAccessMode => Database?.IsReadOnly == true ? SQL_MODE_READ_ONLY : AccessMode;
    public uint Autocommit { get; set; } = SQL_AUTOCOMMIT_ON;
    public uint LoginTimeout { get; set; } = SQL_LOGIN_TIMEOUT_DEFAULT;
    public uint ConnectionTimeout { get; set; }
    public uint TxnIsolation { get; set; } = SQL_TXN_READ_COMMITTED;
    public uint OdbcCursors { get; set; } = SQL_CUR_USE_DRIVER;
    public uint MetadataId { get; set; } = (uint)SQL_FALSE;
    public uint AutoIpd => (uint)SQL_FALSE;
    public uint AsyncDbcEnable { get; set; } = SQL_ASYNC_DBC_ENABLE_OFF;
    public int ConnectionDead =>
        State is OdbcConnectionState.Connected or OdbcConnectionState.InManualTransaction
            ? SQL_CD_FALSE
            : SQL_CD_TRUE;
    public string CurrentCatalog => Database?.FullPath ?? string.Empty;
    public string EffectiveUserName =>
        ActiveConnectionString is { Uid.Length: > 0 } cs ? cs.Uid : "Admin";

    public int StatementCount { get { lock (_childrenGate) { return _statements.Count; } } }
    public int ExplicitDescriptorCount { get { lock (_childrenGate) { return _explicitDescriptors.Count; } } }
    public bool HasLiveChildren { get { lock (_childrenGate) { return _statements.Count > 0 || _explicitDescriptors.Count > 0; } } }

    public bool HasUnresolvedStatements
    {
        get
        {
            if (ActiveConnectionOperation is not null)
            {
                return true;
            }
            lock (_childrenGate)
            {
                foreach (OdbcStatementHandle stmt in _statements)
                {
                    if (stmt.State == OdbcStatementState.SuspendedUnresolved || stmt.HasActiveOperation)
                    {
                        return true;
                    }
                }
                return false;
            }
        }
    }

    public bool HasActiveOrUnresolvedOperations
    {
        get
        {
            if (ActiveConnectionOperation is not null)
            {
                return true;
            }
            lock (_childrenGate)
            {
                foreach (OdbcStatementHandle stmt in _statements)
                {
                    if (stmt.State is OdbcStatementState.NeedData or OdbcStatementState.SuspendedUnresolved ||
                        stmt.HasActiveOperation)
                    {
                        return true;
                    }
                }
                return false;
            }
        }
    }

    internal OdbcStatementHandle[] GetStatementsSnapshot()
    {
        lock (_childrenGate)
        {
            return _statements.Count > 0 ? [.. _statements] : [];
        }
    }

    /// <summary>Closes all open cursors on child statements per advertised <c>SQL_CB_CLOSE</c> while preserving prepared plans.</summary>
    internal void CloseOpenCursorsForTransactionEnd()
    {
        foreach (OdbcStatementHandle stmt in GetStatementsSnapshot())
        {
            stmt.CloseCursorForTransactionEnd();
        }
    }

    /// <summary>True when any open statement cursor on this connection currently references <paramref name="tableName"/>.</summary>
    internal bool IsTableInUseByCursor(string tableName)
    {
        foreach (OdbcStatementHandle stmt in GetStatementsSnapshot())
        {
            if (stmt.State == OdbcStatementState.CursorOpen && stmt.ActiveCursor is not null)
            {
                foreach (OdbcColumnMetadata col in stmt.ActiveCursor.Columns)
                {
                    if (string.Equals(col.BaseTableName, tableName, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(col.TableName, tableName, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
        }
        return false;
    }

    internal void RegisterStatement(OdbcStatementHandle stmt) { lock (_childrenGate) { _statements.Add(stmt); } }
    internal void UnregisterStatement(OdbcStatementHandle stmt) { lock (_childrenGate) { _statements.Remove(stmt); } }
    internal void RegisterExplicitDescriptor(OdbcDescriptorHandle desc) { lock (_childrenGate) { _explicitDescriptors.Add(desc); } }
    internal void UnregisterExplicitDescriptor(OdbcDescriptorHandle desc) { lock (_childrenGate) { _explicitDescriptors.Remove(desc); } }

    /// <summary>
    /// Releases all open child statements (and their 4 automatic descriptors) and all connection-owned
    /// explicit descriptors during <c>SQLDisconnect</c> per ODBC 3.8.
    /// </summary>
    internal void CloseAllChildrenOnDisconnect(OdbcHandleTable table)
    {
        OdbcStatementHandle[] stmts;
        OdbcDescriptorHandle[] descs;
        lock (_childrenGate)
        {
            stmts = _statements.Count > 0 ? [.. _statements] : [];
            descs = _explicitDescriptors.Count > 0 ? [.. _explicitDescriptors] : [];
            _statements.Clear();
            _explicitDescriptors.Clear();
        }
        foreach (OdbcStatementHandle stmt in stmts)
        {
            stmt.FreeOwnedResources(table);
        }
        foreach (OdbcDescriptorHandle desc in descs)
        {
            desc.RevertAllAssociatedStatements();
            table.Unregister(desc);
        }
    }

    internal void CloseDatabase(bool skipCloseCommit = false)
    {
        Database?.Dispose(skipCloseCommit);
        Database = null;
        ActiveConnectionString = null;
        State = OdbcConnectionState.Allocated;
    }
}

/// <summary>
/// ODBC 3.8 statement handle (<c>SQL_HANDLE_STMT</c>; II-14 §§31–34; A-02 <c>R-ODBC-1</c> <c>ODBC-STATE</c>, <c>ODBC-DESC</c>).
/// Owns four automatic descriptors (<see cref="ImplicitArd"/>, <see cref="ImplicitApd"/>, <see cref="ImplicitIrd"/>,
/// <see cref="ImplicitIpd"/>) and allows explicit connection-owned application descriptors to replace
/// <see cref="ActiveArd"/> / <see cref="ActiveApd"/> with automatic revert-on-null or revert-on-free.
/// </summary>
internal sealed class OdbcStatementHandle : OdbcHandle
{
    public OdbcStatementHandle(
        nint handleValue,
        OdbcConnectionHandle parentConnection,
        OdbcHandleTable table)
        : base(handleValue, SQL_HANDLE_STMT)
    {
        ParentConnection = parentConnection;
        MetadataId = parentConnection.MetadataId;

        ImplicitArd = new OdbcDescriptorHandle(table.AllocateValue(SQL_HANDLE_DESC), parentConnection, this, OdbcDescriptorKind.Ard);
        ImplicitApd = new OdbcDescriptorHandle(table.AllocateValue(SQL_HANDLE_DESC), parentConnection, this, OdbcDescriptorKind.Apd);
        ImplicitIrd = new OdbcDescriptorHandle(table.AllocateValue(SQL_HANDLE_DESC), parentConnection, this, OdbcDescriptorKind.Ird);
        ImplicitIpd = new OdbcDescriptorHandle(table.AllocateValue(SQL_HANDLE_DESC), parentConnection, this, OdbcDescriptorKind.Ipd);

        table.Register(ImplicitArd);
        table.Register(ImplicitApd);
        table.Register(ImplicitIrd);
        table.Register(ImplicitIpd);

        ActiveArd = ImplicitArd;
        ActiveApd = ImplicitApd;
    }

    public OdbcConnectionHandle ParentConnection { get; }
    private int _state = (int)OdbcStatementState.Allocated;
    public OdbcStatementState State
    {
        get => (OdbcStatementState)Volatile.Read(ref _state);
        private set => Volatile.Write(ref _state, (int)value);
    }
    public bool HasPreparedPlan { get; private set; }
    public string? PreparedSql { get; private set; }
    public nuint CurrentRowNumber { get; internal set; }

    // Execution state owned by the statement (W-L6/bound-query-streams nn75 & W-L6/mutation-transaction-cancel p2bs; II-14 §§31–35).
    private OdbcOperationCancellationOwner? _activeOperation;
    private OdbcCancelReceipt? _lastCancelReceipt;
    public OdbcPreparedStatement? PreparedStatement { get; private set; }
    public OdbcPreparedStatement? TransientPlan { get; private set; }
    public OdbcResultCursor? ActiveCursor { get; internal set; }
    public Queue<OdbcResultCursor> QueuedCursors { get; } = new();
    public OdbcGetDataCursor? ActiveGetData { get; internal set; }
    public OdbcDataAtExecOperation? ActiveDae { get; internal set; }
    public long ExecutionIncarnation { get; internal set; }
    public nint LastRowCount { get; internal set; } = -1;
    public IReadOnlyList<OdbcParameterSetReceipt> LastParameterSetReceipts { get; internal set; } = [];
    public OdbcCancelReceipt? LastCancelReceipt
    {
        get => Volatile.Read(ref _lastCancelReceipt);
        internal set => Volatile.Write(ref _lastCancelReceipt, value);
    }

    /// <summary>Lock-free active operation cancellation owner (non-null while execution is in-flight or retiring).</summary>
    public OdbcOperationCancellationOwner? ActiveOperation
    {
        get => Volatile.Read(ref _activeOperation);
        internal set => Volatile.Write(ref _activeOperation, value);
    }

    public bool HasActiveOperation => Volatile.Read(ref _activeOperation) is not null;

    /// <summary>Internal deterministic test hook for F-181 cancellation race checkpoints (<see langword="null"/> in production).</summary>
    internal Action<OdbcExecutionStage, OdbcOperationCancellationOwner>? ExecutionHook { get; set; }

    // Four automatic statement-owned descriptors.
    public OdbcDescriptorHandle ImplicitArd { get; }
    public OdbcDescriptorHandle ImplicitApd { get; }
    public OdbcDescriptorHandle ImplicitIrd { get; }
    public OdbcDescriptorHandle ImplicitIpd { get; }

    // Currently active descriptors.
    public OdbcDescriptorHandle ActiveArd { get; private set; }
    public OdbcDescriptorHandle ActiveApd { get; private set; }
    public OdbcDescriptorHandle Ird => ImplicitIrd;
    public OdbcDescriptorHandle Ipd => ImplicitIpd;

    // Statement attributes (non-descriptor-mirrored).
    public uint CursorType { get; set; } = SQL_CURSOR_FORWARD_ONLY;
    public uint CursorScrollable { get; set; } = SQL_NONSCROLLABLE;
    public uint CursorSensitivity { get; set; } = SQL_UNSPECIFIED;
    public uint Concurrency { get; set; } = SQL_CONCUR_READ_ONLY;
    public nuint MaxRows { get; set; }
    public nuint MaxLength { get; set; }
    public uint Noscan { get; set; } = SQL_NOSCAN_OFF;
    public nuint QueryTimeout { get; set; }
    public uint RetrieveData { get; set; } = SQL_RD_ON;
    public uint UseBookmarks { get; set; } = SQL_UB_OFF;
    public uint EnableAutoIpd { get; set; } = (uint)SQL_FALSE;
    public uint MetadataId { get; set; }
    public uint AsyncEnable { get; set; } = SQL_ASYNC_ENABLE_OFF;
    public nint FetchBookmarkPtr { get; set; }
    public nuint KeysetSize { get; set; }
    public uint SimulateCursor { get; set; }

    /// <summary>Associates an explicit (or own implicit) application descriptor as <see cref="ActiveArd"/>.</summary>
    internal void SetActiveArd(OdbcDescriptorHandle? descriptor)
    {
        OdbcDescriptorHandle target = descriptor ?? ImplicitArd;
        if (ReferenceEquals(ActiveArd, target))
        {
            return;
        }
        if (!ActiveArd.IsAutomatic)
        {
            ActiveArd.DetachArdStatement(this);
        }
        ActiveArd = target;
        if (!target.IsAutomatic)
        {
            target.AttachArdStatement(this);
        }
    }

    /// <summary>Associates an explicit (or own implicit) application descriptor as <see cref="ActiveApd"/>.</summary>
    internal void SetActiveApd(OdbcDescriptorHandle? descriptor)
    {
        OdbcDescriptorHandle target = descriptor ?? ImplicitApd;
        if (ReferenceEquals(ActiveApd, target))
        {
            return;
        }
        if (!ActiveApd.IsAutomatic)
        {
            ActiveApd.DetachApdStatement(this);
        }
        ActiveApd = target;
        if (!target.IsAutomatic)
        {
            target.AttachApdStatement(this);
        }
    }

    internal void RevertArdToImplicit() => ActiveArd = ImplicitArd;
    internal void RevertApdToImplicit() => ActiveApd = ImplicitApd;

    /// <summary>
    /// Enforces the ODBC 3.8 statement state machine (II-14 §§31, 34; <c>ODBC-STATE</c>) and returns the exact
    /// SQLSTATE (<c>24000</c> Invalid cursor state or <c>HY010</c> Function sequence error) on illegal transitions.
    /// </summary>
    internal bool TryTransitionTo(
        OdbcStatementState target,
        out string sqlState,
        out string message,
        string? preparedSql = null)
    {
        sqlState = "00000";
        message = string.Empty;

        if (State == OdbcStatementState.SuspendedUnresolved)
        {
            if (target == OdbcStatementState.Allocated)
            {
                State = OdbcStatementState.Allocated;
                HasPreparedPlan = false;
                PreparedSql = null;
                CurrentRowNumber = 0;
                return true;
            }
            sqlState = "HY010";
            message = "Function sequence error: statement has an unresolved operation and must be retired before reuse.";
            return false;
        }

        if (State == OdbcStatementState.NeedData)
        {
            if (target is OdbcStatementState.Executed or OdbcStatementState.CursorOpen or
                OdbcStatementState.SuspendedUnresolved or OdbcStatementState.Prepared or OdbcStatementState.Allocated)
            {
                State = target;
                if (target == OdbcStatementState.Allocated)
                {
                    HasPreparedPlan = false;
                    PreparedSql = null;
                }
                if (target != OdbcStatementState.CursorOpen)
                {
                    CurrentRowNumber = 0;
                }
                return true;
            }
            sqlState = "HY010";
            message = "Function sequence error: statement is in SQL_NEED_DATA state.";
            return false;
        }

        if (State == OdbcStatementState.CursorOpen)
        {
            // Cannot Prepare, Execute, or enter NeedData while an open cursor has not been closed (SQLSTATE 24000).
            if (target is OdbcStatementState.Prepared or OdbcStatementState.Executed or
                OdbcStatementState.CursorOpen or OdbcStatementState.NeedData)
            {
                sqlState = "24000";
                message = "Invalid cursor state: a cursor is already open on this statement.";
                return false;
            }
            if (target == OdbcStatementState.Allocated)
            {
                State = OdbcStatementState.Allocated;
                HasPreparedPlan = false;
                PreparedSql = null;
                CurrentRowNumber = 0;
                return true;
            }
            if (target == OdbcStatementState.SuspendedUnresolved)
            {
                State = OdbcStatementState.SuspendedUnresolved;
                return true;
            }
        }

        // From Allocated, Prepared, or Executed:
        switch (target)
        {
            case OdbcStatementState.Allocated:
                State = OdbcStatementState.Allocated;
                HasPreparedPlan = false;
                PreparedSql = null;
                CurrentRowNumber = 0;
                return true;

            case OdbcStatementState.Prepared:
                State = OdbcStatementState.Prepared;
                HasPreparedPlan = true;
                PreparedSql = preparedSql ?? PreparedSql;
                CurrentRowNumber = 0;
                return true;

            case OdbcStatementState.Executed:
                State = OdbcStatementState.Executed;
                CurrentRowNumber = 0;
                return true;

            case OdbcStatementState.CursorOpen:
                State = OdbcStatementState.CursorOpen;
                CurrentRowNumber = 0;
                return true;

            case OdbcStatementState.NeedData:
                State = OdbcStatementState.NeedData;
                CurrentRowNumber = 0;
                return true;

            case OdbcStatementState.SuspendedUnresolved:
                State = OdbcStatementState.SuspendedUnresolved;
                return true;

            default:
                sqlState = "HY010";
                message = $"Function sequence error: invalid transition {State} -> {target}.";
                return false;
        }
    }

    /// <summary>Implements <c>SQLCloseCursor</c> (requires <see cref="OdbcStatementState.CursorOpen"/>, else <c>24000</c>).</summary>
    internal short CloseCursor(bool requireOpenCursor)
    {
        if (State == OdbcStatementState.NeedData)
        {
            return Diagnostics.PostError("HY010", 0, "Function sequence error: statement is in SQL_NEED_DATA state.");
        }
        if (State == OdbcStatementState.SuspendedUnresolved || HasActiveOperation)
        {
            return Diagnostics.PostError("HY010", 0, "Function sequence error: statement has an active or unresolved operation.");
        }
        if (State != OdbcStatementState.CursorOpen)
        {
            if (requireOpenCursor)
            {
                return Diagnostics.PostError("24000", 0, "Invalid cursor state: no cursor is open on this statement.");
            }
            ClearActiveCursors();
            if (State == OdbcStatementState.Executed)
            {
                CloseToPostExecutionState();
            }
            return SQL_SUCCESS;
        }

        ClearActiveCursors();
        CloseToPostExecutionState();
        return SQL_SUCCESS;
    }

    internal void SetPreparedPlan(OdbcPreparedStatement plan, string rawSql)
    {
        ClearActiveCursors();
        TransientPlan?.Dispose();
        TransientPlan = null;
        PreparedStatement?.Dispose();
        PreparedStatement = plan;
        HasPreparedPlan = true;
        PreparedSql = rawSql;
        ImplicitIrd.PopulateIrd(plan.Columns);
        State = OdbcStatementState.Prepared;
        CurrentRowNumber = 0;
    }

    internal void ResetPreparedPlan()
    {
        ClearActiveCursors();
        TransientPlan?.Dispose();
        TransientPlan = null;
        PreparedStatement?.Dispose();
        PreparedStatement = null;
        HasPreparedPlan = false;
        PreparedSql = null;
        ImplicitIrd.SetCountInternal(0);
        State = OdbcStatementState.Allocated;
        CurrentRowNumber = 0;
    }

    internal void AttachTransientPlan(OdbcPreparedStatement plan)
    {
        if (ReferenceEquals(TransientPlan, plan))
        {
            return;
        }
        TransientPlan?.Dispose();
        TransientPlan = plan;
    }

    internal void ClearActiveCursors()
    {
        ActiveGetData = null;
        ActiveCursor?.Dispose();
        ActiveCursor = null;
        while (QueuedCursors.Count > 0)
        {
            QueuedCursors.Dequeue().Dispose();
        }
        CurrentRowNumber = 0;
    }

    internal void SetStateCursorOpen()
    {
        State = OdbcStatementState.CursorOpen;
        CurrentRowNumber = 0;
    }

    internal void SetStateExecuted()
    {
        State = OdbcStatementState.Executed;
        CurrentRowNumber = 0;
    }

    internal void SetStatePrepared()
    {
        State = OdbcStatementState.Prepared;
        CurrentRowNumber = 0;
    }

    internal void SetStateAllocated()
    {
        State = OdbcStatementState.Allocated;
        HasPreparedPlan = false;
        PreparedSql = null;
        CurrentRowNumber = 0;
    }

    internal void SetStateSuspendedUnresolved()
    {
        State = OdbcStatementState.SuspendedUnresolved;
    }

    internal void CloseCursorForTransactionEnd()
    {
        if (State == OdbcStatementState.CursorOpen)
        {
            CloseToPostExecutionState();
        }
    }

    internal void CloseToPostExecutionState()
    {
        ClearActiveCursors();
        if (HasPreparedPlan)
        {
            TransientPlan?.Dispose();
            TransientPlan = null;
            State = OdbcStatementState.Prepared;
        }
        else
        {
            TransientPlan?.Dispose();
            TransientPlan = null;
            ImplicitIrd.SetCountInternal(0);
            State = OdbcStatementState.Allocated;
            HasPreparedPlan = false;
            PreparedSql = null;
        }
        CurrentRowNumber = 0;
    }

    internal void FreeOwnedResources(OdbcHandleTable table)
    {
        ActiveDae?.Retire();
        ActiveDae = null;
        ClearActiveCursors();
        TransientPlan?.Dispose();
        TransientPlan = null;
        PreparedStatement?.Dispose();
        PreparedStatement = null;

        if (!ActiveArd.IsAutomatic)
        {
            ActiveArd.DetachArdStatement(this);
            ActiveArd = ImplicitArd;
        }
        if (!ActiveApd.IsAutomatic)
        {
            ActiveApd.DetachApdStatement(this);
            ActiveApd = ImplicitApd;
        }

        table.Unregister(ImplicitArd);
        table.Unregister(ImplicitApd);
        table.Unregister(ImplicitIrd);
        table.Unregister(ImplicitIpd);
        table.Unregister(this);
    }
}
