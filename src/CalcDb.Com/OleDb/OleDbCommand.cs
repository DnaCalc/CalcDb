using System.Runtime.InteropServices;
using System.Text;
using CalcDb.Catalog;
using CalcDb.Com.Com;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Sql;
using CalcDb.Values;
using CalcDb.Sql.Spill;
using CalcDb.Sql.Planning;
using SqlQueryParameter = CalcDb.Sql.QueryParameter;

namespace CalcDb.Com.OleDb;

/// <summary>
/// OLE DB Command object (W-L5/commands-updates-consumers <c>wqqp</c>; II-14 §§27–30; R-OLEDB-1
/// <c>OLE-PARAM</c>, <c>OLE-STREAM</c>, <c>OLE-ERROR</c>, <c>OLE-MANAGED</c>; <c>T-PLAT-51/54/57</c>).
/// Implements <c>ICommand</c>, <c>ICommandText</c>, <c>ICommandProperties</c>, <c>ICommandPrepare</c>,
/// <c>ICommandWithParameters</c>, <c>IAccessor</c>, <c>IColumnsInfo</c>, <c>IConvertType</c>, and
/// <c>ISupportErrorInfo</c> directly over shared <c>CalcDb.Sql</c> (<see cref="BoundSelect"/>,
/// <see cref="SelectCursor"/>, <see cref="BoundAction"/>, <see cref="ActionExecutor"/>, <see cref="DdlExecutor"/>).
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "A COM object: its prepared SQL plans end at Unprepare or final Release (OnFinalRelease).")]
internal sealed unsafe class OleDbCommandObject : ComObject
{
    private static readonly nint CommandTextVtable = BuildCommandTextVtable();
    private static readonly nint CommandPropertiesVtable = BuildCommandPropertiesVtable();
    private static readonly nint CommandPrepareVtable = BuildCommandPrepareVtable();
    private static readonly nint CommandWithParametersVtable = BuildCommandWithParametersVtable();
    private static readonly nint AccessorVtable = BuildAccessorVtable();
    private static readonly nint ColumnsInfoVtable = BuildColumnsInfoVtable();
    private static readonly nint ConvertTypeVtable = BuildConvertTypeVtable();
    private static readonly nint SupportErrorInfoVtable = OleDbErrorPublisher.BuildSupportErrorInfoVtable(&InterfaceSupportsErrorInfoEntry);

    private sealed record ExplicitParamInfo(
        ulong Ordinal,
        string DataSourceType,
        string Name,
        ulong ParamSize,
        uint Flags,
        byte Precision,
        byte Scale,
        ushort DbType);

    private readonly OleDbSessionObject _session;
    private readonly OleDbAccessorManager _accessors = new(columns: null, hasBookmark: false, allowParameterAccessors: true);

    private string? _commandText;
    private Guid _dialect = OleDbDialectGuids.Default;
    private OleDbRowsetProperties _properties = OleDbRowsetProperties.Default;
    private long _propertyGeneration;

    private bool _isPrepared;
    private string? _preparedRewrittenSql;
    private int _preparedQuestionMarkCount;
    private BoundSelect? _preparedSelect;
    private BoundAction? _preparedAction;
    private bool _preparedIsDdl;
    private OleDbColumnSchema[]? _preparedColumns;

    private List<ExplicitParamInfo>? _explicitParams;

    // Lock-free active execution cancellation state (T-PLAT-57).
    private CancellationTokenSource? _activeCts;
    private int _executing;
    private int _cancelPendingBeforeStart;
    private bool _disposed;

    private OleDbCommandObject(OleDbSessionObject session)
        : base(
            CommandTextVtable,
            CommandPropertiesVtable,
            CommandPrepareVtable,
            CommandWithParametersVtable,
            AccessorVtable,
            ColumnsInfoVtable,
            ConvertTypeVtable,
            SupportErrorInfoVtable)
    {
        try
        {
            _session = session;
            _session.AddRef();
        }
        catch
        {
            AbortConstruction();
            throw;
        }
    }

    internal OleDbAccessorManager Accessors => _accessors;
    internal long PropertyGeneration => _propertyGeneration;
    internal SqlExecutionOptions? LastSelectExecutionOptions { get; private set; }

    /// <summary>Optional test hook to arm cancellation right before execution begins (for deterministic cancel tests).</summary>
    internal void ArmCancelBeforeNextExecute() => Volatile.Write(ref _cancelPendingBeforeStart, 1);

    public static int Create(OleDbSessionObject session, nint outer, in Guid iid, nint* result)
    {
        if (result is null)
        {
            return HResults.E_POINTER;
        }
        *result = 0;
        if (outer != 0)
        {
            if (iid != ComIids.IUnknown)
            {
                return OleDbHResults.DB_E_NOAGGREGATION;
            }
            return new OleDbCommandObject(session).Aggregate(outer, iid, result);
        }
        return new OleDbCommandObject(session).Publish(iid, result);
    }

    protected override int HeadFor(in Guid iid)
    {
        if (iid == OleDbIids.ICommand || iid == OleDbIids.ICommandText) return 0;
        if (iid == OleDbIids.ICommandProperties) return 1;
        if (iid == OleDbIids.ICommandPrepare) return 2;
        if (iid == OleDbIids.ICommandWithParameters) return 3;
        if (iid == OleDbIids.IAccessor) return 4;
        if (iid == OleDbIids.IColumnsInfo) return 5;
        if (iid == OleDbIids.IConvertType) return 6;
        if (iid == OleDbIids.ISupportErrorInfo) return 7;
        return -1;
    }

    protected override void OnFinalRelease()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        ClearPreparedState();
        _accessors.InvalidateAll();
        _session.Release();
    }

    private void ClearPreparedState()
    {
        _preparedSelect?.Dispose();
        _preparedSelect = null;
        _preparedAction?.Dispose();
        _preparedAction = null;
        _preparedRewrittenSql = null;
        _preparedQuestionMarkCount = 0;
        _preparedIsDdl = false;
        _preparedColumns = null;
        _isPrepared = false;
    }

    // --- ICommandText ---

    private int SetCommandTextCore(in Guid dialect, char* pwszCommand)
    {
        if (dialect != OleDbDialectGuids.Default && dialect != OleDbDialectGuids.Sql && dialect != Guid.Empty)
        {
            OleDbErrorPublisher.PublishSingle(
                OleDbHResults.DB_E_DIALECTNOTSUPPORTED,
                OleDbIids.ICommandText,
                $"Command dialect {{{dialect:D}}} is not supported (expected DBGUID_DEFAULT or DBGUID_SQL).",
                clsid: _session.DataSource.IdentityInfo.Clsid);
            return OleDbHResults.DB_E_DIALECTNOTSUPPORTED;
        }

        ClearPreparedState();
        _dialect = dialect == Guid.Empty ? OleDbDialectGuids.Default : dialect;
        _commandText = pwszCommand is null ? null : Marshal.PtrToStringUni((nint)pwszCommand);
        if (string.IsNullOrWhiteSpace(_commandText))
        {
            _commandText = null;
        }
        return HResults.S_OK;
    }

    private int GetCommandTextCore(Guid* pguidDialect, char** ppwszCommand)
    {
        if (ppwszCommand is null)
        {
            return HResults.E_INVALIDARG;
        }
        *ppwszCommand = null;
        if (string.IsNullOrEmpty(_commandText))
        {
            if (pguidDialect is not null) *pguidDialect = Guid.Empty;
            return OleDbHResults.DB_E_NOCOMMAND;
        }

        char* buf = OleDbTaskMem.AllocZeroed<char>((nuint)(_commandText.Length + 1));
        if (buf is null)
        {
            return OleDbHResults.E_OUTOFMEMORY;
        }
        _commandText.AsSpan().CopyTo(new Span<char>(buf, _commandText.Length));
        buf[_commandText.Length] = '\0';
        *ppwszCommand = buf;
        if (pguidDialect is not null)
        {
            *pguidDialect = _dialect == OleDbDialectGuids.Default ? OleDbDialectGuids.Sql : _dialect;
        }
        return HResults.S_OK;
    }

    // --- ICommandProperties ---

    private int GetCommandPropertiesCore(uint idSetCount, DbPropIdSet* idSets, uint* outSetCount, DbPropSet** outSets) =>
        _properties.GetProperties(idSetCount, idSets, outSetCount, outSets);

    private int SetCommandPropertiesCore(uint setCount, DbPropSet* sets)
    {
        if (setCount == 0)
        {
            return HResults.S_OK;
        }
        if (sets is null)
        {
            return HResults.E_INVALIDARG;
        }

        long nextGen = Interlocked.Increment(ref _propertyGeneration);
        int hr = OleDbRowsetProperties.Negotiate(
            ComIids.IUnknown,
            setCount,
            sets,
            out OleDbRowsetProperties negotiated,
            allowUpdates: !_session.IsReadOnly,
            generation: nextGen,
            baseline: _properties);

        if (hr >= 0)
        {
            _properties = negotiated;
            // Refresh prepared columns if Bookmarks toggled.
            if (_preparedSelect is not null)
            {
                _preparedColumns = OleDbColumnSchema.BuildFromSelect(_preparedSelect.Columns, includeBookmark: _properties.Bookmarks);
            }
        }
        else
        {
            OleDbErrorPublisher.PublishSingle(
                hr,
                OleDbIids.ICommandProperties,
                "One or more required command rowset properties could not be set.",
                clsid: _session.DataSource.IdentityInfo.Clsid);
        }
        return hr;
    }

    // --- ICommandPrepare ---

    private int PrepareCore(uint expectedRuns)
    {
        _ = expectedRuns;
        if (string.IsNullOrWhiteSpace(_commandText))
        {
            OleDbErrorPublisher.PublishSingle(OleDbHResults.DB_E_NOCOMMAND, OleDbIids.ICommandPrepare, "No command text has been set.", clsid: _session.DataSource.IdentityInfo.Clsid);
            return OleDbHResults.DB_E_NOCOMMAND;
        }

        ClearPreparedState();
        int hr = BindCommandText(_commandText!, out string rewritten, out int qCount, out BoundSelect? select, out BoundAction? action, out bool isDdl, out SqlFailure? failure);
        if (hr < 0)
        {
            PublishSqlFailure(hr, OleDbIids.ICommandPrepare, failure, "Failed to prepare SQL command.");
            return hr;
        }

        _preparedRewrittenSql = rewritten;
        _preparedQuestionMarkCount = qCount;
        _preparedSelect = select;
        _preparedAction = action;
        _preparedIsDdl = isDdl;
        _preparedColumns = select is not null
            ? OleDbColumnSchema.BuildFromSelect(select.Columns, includeBookmark: _properties.Bookmarks)
            : null;
        _isPrepared = true;
        return HResults.S_OK;
    }

    private int UnprepareCore()
    {
        ClearPreparedState();
        return HResults.S_OK;
    }

    // --- ICommandWithParameters ---

    private int SetParameterInfoCore(ulong cParams, ulong* rgParamOrdinals, DbParamBindInfo* rgParamBindInfo)
    {
        if (cParams == 0)
        {
            _explicitParams = null;
            return HResults.S_OK;
        }
        if (rgParamOrdinals is null)
        {
            return HResults.E_INVALIDARG;
        }
        if (rgParamBindInfo is null)
        {
            // Clearing specific ordinals.
            if (_explicitParams is not null)
            {
                for (ulong i = 0; i < cParams; i++)
                {
                    ulong ord = rgParamOrdinals[i];
                    _explicitParams.RemoveAll(p => p.Ordinal == ord);
                }
            }
            return HResults.S_OK;
        }
        if (cParams > int.MaxValue)
        {
            return HResults.E_INVALIDARG;
        }

        var next = new List<ExplicitParamInfo>((int)cParams);
        var seen = new HashSet<ulong>();
        for (ulong i = 0; i < cParams; i++)
        {
            ulong ord = rgParamOrdinals[i];
            if (ord == 0 || !seen.Add(ord))
            {
                return OleDbHResults.DB_E_BADORDINAL;
            }
            ref DbParamBindInfo bi = ref rgParamBindInfo[i];
            string typeName = bi.DataSourceType is null ? "DBTYPE_VARIANT" : (Marshal.PtrToStringUni((nint)bi.DataSourceType) ?? "DBTYPE_VARIANT");
            string name = bi.Name is null ? string.Empty : (Marshal.PtrToStringUni((nint)bi.Name) ?? string.Empty);
            if (!TryMapDataSourceTypeName(typeName, out ushort dbType))
            {
                return OleDbHResults.DB_E_BADTYPENAME;
            }
            uint flags = bi.Flags == 0 ? (OleDbConstants.DBPARAMFLAGS_ISINPUT | OleDbConstants.DBPARAMFLAGS_ISNULLABLE) : bi.Flags;
            next.Add(new ExplicitParamInfo(ord, typeName, name, bi.ParamSize, flags, bi.Precision, bi.Scale, dbType));
        }

        next.Sort(static (a, b) => a.Ordinal.CompareTo(b.Ordinal));
        _explicitParams = next;
        return HResults.S_OK;
    }

    private int GetParameterInfoCore(ulong* pcParams, DbParamInfo** prgParamInfo, char** ppNamesBuffer)
    {
        if (pcParams is null || prgParamInfo is null)
        {
            return HResults.E_INVALIDARG;
        }
        *pcParams = 0;
        *prgParamInfo = null;
        if (ppNamesBuffer is not null) *ppNamesBuffer = null;

        List<(ulong Ordinal, string Name, uint Flags, ulong Size, ushort DbType, byte Prec, byte Scale)> items;
        if (_explicitParams is not null && _explicitParams.Count > 0)
        {
            items = new List<(ulong, string, uint, ulong, ushort, byte, byte)>(_explicitParams.Count);
            foreach (ExplicitParamInfo p in _explicitParams)
            {
                items.Add((p.Ordinal, p.Name, p.Flags, p.ParamSize, p.DbType, p.Precision, p.Scale));
            }
        }
        else if (TryGetBoundParameters(out IReadOnlyList<SqlQueryParameter>? bound) && bound is not null)
        {
            int[] consumerOrds = BuildExpectedToConsumerOrdinalMap(bound);
            items = new List<(ulong, string, uint, ulong, ushort, byte, byte)>(bound.Count);
            for (int i = 0; i < bound.Count; i++)
            {
                SqlQueryParameter qp = bound[i];
                int ord = consumerOrds[i];
                (ushort dbType, ulong size, byte prec, byte scale, _) = OleDbColumnSchema.MapDaoFieldType(qp.DaoType);
                string displayName = TryParseSyntheticParamOrdinal(qp.Name, out _) ? $"Param{ord}" : qp.Name.Trim('[', ']');
                items.Add(((ulong)ord, displayName, OleDbConstants.DBPARAMFLAGS_ISINPUT | OleDbConstants.DBPARAMFLAGS_ISNULLABLE, size, dbType, prec, scale));
            }
            items.Sort(static (a, b) => a.Ordinal.CompareTo(b.Ordinal));
        }
        else
        {
            return string.IsNullOrWhiteSpace(_commandText) ? OleDbHResults.DB_E_NOCOMMAND : OleDbHResults.DB_E_PARAMUNAVAILABLE;
        }

        if (items.Count == 0)
        {
            return HResults.S_OK;
        }

        int totalChars = 0;
        if (ppNamesBuffer is not null)
        {
            for (int i = 0; i < items.Count; i++)
            {
                if (!string.IsNullOrEmpty(items[i].Name))
                {
                    totalChars += items[i].Name.Length + 1;
                }
            }
        }

        DbParamInfo* infos = OleDbTaskMem.AllocZeroed<DbParamInfo>((nuint)items.Count);
        if (infos is null) return OleDbHResults.E_OUTOFMEMORY;

        char* namesBuf = (ppNamesBuffer is not null && totalChars > 0) ? OleDbTaskMem.AllocZeroed<char>((nuint)totalChars) : null;
        if (ppNamesBuffer is not null && totalChars > 0 && namesBuf is null)
        {
            OleDbTaskMem.CoTaskMemFree(infos);
            return OleDbHResults.E_OUTOFMEMORY;
        }

        int charPos = 0;
        for (int i = 0; i < items.Count; i++)
        {
            var it = items[i];
            char* namePtr = null;
            if (namesBuf is not null && !string.IsNullOrEmpty(it.Name))
            {
                namePtr = namesBuf + charPos;
                it.Name.AsSpan().CopyTo(new Span<char>(namePtr, it.Name.Length));
                namePtr[it.Name.Length] = '\0';
                charPos += it.Name.Length + 1;
            }
            infos[i].Flags = it.Flags;
            infos[i].Ordinal = it.Ordinal;
            infos[i].Name = namePtr;
            infos[i].TypeInfo = 0;
            infos[i].ParamSize = it.Size;
            infos[i].Type = it.DbType;
            infos[i].Precision = it.Prec;
            infos[i].Scale = it.Scale;
        }

        *pcParams = (ulong)items.Count;
        *prgParamInfo = infos;
        if (ppNamesBuffer is not null) *ppNamesBuffer = namesBuf;
        return HResults.S_OK;
    }

    private int MapParameterNamesCore(ulong cParamNames, char** rgParamNames, long* rgParamOrdinals)
    {
        if (cParamNames == 0) return HResults.S_OK;
        if (rgParamNames is null || rgParamOrdinals is null) return HResults.E_INVALIDARG;

        IReadOnlyList<SqlQueryParameter>? bound = null;
        _ = TryGetBoundParameters(out bound);

        ulong matched = 0;
        for (ulong i = 0; i < cParamNames; i++)
        {
            string? wanted = rgParamNames[i] is null ? null : Marshal.PtrToStringUni((nint)rgParamNames[i]);
            long ordinal = 0;

            if (!string.IsNullOrWhiteSpace(wanted))
            {
                string trimmed = wanted.TrimStart('@', ':').Trim('[', ']');
                if (_explicitParams is not null)
                {
                    foreach (ExplicitParamInfo ep in _explicitParams)
                    {
                        if (!string.IsNullOrEmpty(ep.Name) && string.Equals(ep.Name.TrimStart('@', ':').Trim('[', ']'), trimmed, StringComparison.OrdinalIgnoreCase))
                        {
                            ordinal = (long)ep.Ordinal;
                            break;
                        }
                    }
                }
                if (ordinal == 0 && bound is not null)
                {
                    int[] consumerOrds = BuildExpectedToConsumerOrdinalMap(bound);
                    for (int b = 0; b < bound.Count; b++)
                    {
                        string key = bound[b].Name.Trim('[', ']');
                        if (string.Equals(key, trimmed, StringComparison.OrdinalIgnoreCase))
                        {
                            ordinal = consumerOrds[b];
                            break;
                        }
                    }
                }
            }

            rgParamOrdinals[i] = ordinal;
            if (ordinal > 0) matched++;
        }

        if (matched == cParamNames) return HResults.S_OK;
        return matched > 0 ? OleDbHResults.DB_S_ERRORSOCCURRED : OleDbHResults.DB_E_ERRORSOCCURRED;
    }

    private bool TryGetBoundParameters(out IReadOnlyList<SqlQueryParameter>? parameters)
    {
        if (_preparedSelect is not null)
        {
            parameters = _preparedSelect.Parameters;
            return true;
        }
        if (_preparedAction is not null)
        {
            parameters = _preparedAction.Parameters;
            return true;
        }
        parameters = null;
        return false;
    }

    // --- IColumnsInfo (works on prepared SELECT commands before Execute!) ---

    private int GetColumnInfoCore(ulong* countOut, DbColumnInfo** infoOut, char** stringsBufferOut)
    {
        if (countOut is null || infoOut is null || stringsBufferOut is null)
        {
            return HResults.E_INVALIDARG;
        }
        *countOut = 0;
        *infoOut = null;
        *stringsBufferOut = null;

        if (!_isPrepared)
        {
            return string.IsNullOrWhiteSpace(_commandText) ? OleDbHResults.DB_E_NOCOMMAND : OleDbHResults.DB_E_NOTPREPARED;
        }
        if (_preparedColumns is null)
        {
            return HResults.S_OK;
        }
        return OleDbRowsetObject.BuildColumnInfo(_preparedColumns, countOut, infoOut, stringsBufferOut);
    }

    private int MapColumnIdsCore(ulong idCount, DbId* columnIds, ulong* ordinalsOut)
    {
        if (!_isPrepared)
        {
            return string.IsNullOrWhiteSpace(_commandText) ? OleDbHResults.DB_E_NOCOMMAND : OleDbHResults.DB_E_NOTPREPARED;
        }
        if (_preparedColumns is null)
        {
            return idCount == 0 ? HResults.S_OK : OleDbHResults.DB_E_ERRORSOCCURRED;
        }
        return OleDbRowsetObject.MapColumnIds(_preparedColumns, idCount, columnIds, ordinalsOut);
    }

    // --- ICommand::Cancel & ICommand::Execute ---

    private int CancelCore()
    {
        CancellationTokenSource? cts = Volatile.Read(ref _activeCts);
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Operation already settled before Cancel raced with cleanup (T-PLAT-57).
            }
        }
        return HResults.S_OK;
    }

    private int ExecuteCore(nint outer, in Guid iid, DbParams* pParams, long* pcRowsAffected, nint* ppRowset)
    {
        if (ppRowset is not null) *ppRowset = 0;
        if (pcRowsAffected is not null) *pcRowsAffected = -1;

        if (outer != 0 && iid != ComIids.IUnknown)
        {
            return OleDbHResults.DB_E_NOAGGREGATION;
        }
        if (string.IsNullOrWhiteSpace(_commandText))
        {
            OleDbErrorPublisher.PublishSingle(OleDbHResults.DB_E_NOCOMMAND, OleDbIids.ICommand, "No command text has been set.", clsid: _session.DataSource.IdentityInfo.Clsid);
            return OleDbHResults.DB_E_NOCOMMAND;
        }

        // Prevent reentrant Execute on the same command instance (T-PLAT-57).
        if (Interlocked.CompareExchange(ref _executing, 1, 0) != 0)
        {
            OleDbErrorPublisher.PublishSingle(OleDbHResults.DB_E_NOTREENTRANT, OleDbIids.ICommand, "Command is already executing.", clsid: _session.DataSource.IdentityInfo.Clsid);
            return OleDbHResults.DB_E_NOTREENTRANT;
        }

        using var cts = new CancellationTokenSource();
        Volatile.Write(ref _activeCts, cts);
        if (Interlocked.Exchange(ref _cancelPendingBeforeStart, 0) != 0)
        {
            cts.Cancel();
        }

        try
        {
            if (cts.IsCancellationRequested)
            {
                OleDbErrorPublisher.PublishSingle(OleDbHResults.DB_E_CANCELED, OleDbIids.ICommand, "Command execution was canceled.", clsid: _session.DataSource.IdentityInfo.Clsid);
                return OleDbHResults.DB_E_CANCELED;
            }

            // Snapshot effective rowset properties at execution time so later SetProperties calls never mutate issued rowsets (II-14 §27).
            OleDbRowsetProperties effectiveProps = _properties.WithGeneration(_propertyGeneration);

            // Validate DBPARAMS & parameter accessor if supplied.
            CompiledAccessor? paramAccessor = null;
            ulong paramSets = 1;
            if (pParams is not null)
            {
                if (pParams->ParamSets == 0)
                {
                    if (pcRowsAffected is not null) *pcRowsAffected = 0;
                    return HResults.S_OK;
                }
                paramSets = pParams->ParamSets;
                if (!_accessors.TryGet(pParams->Accessor, out paramAccessor) || paramAccessor is null || !paramAccessor.IsParameterAccessor)
                {
                    OleDbErrorPublisher.PublishSingle(OleDbHResults.DB_E_BADACCESSORHANDLE, OleDbIids.ICommand, "Invalid parameter HACCESSOR.", clsid: _session.DataSource.IdentityInfo.Clsid);
                    return OleDbHResults.DB_E_BADACCESSORHANDLE;
                }
                if (paramAccessor.Bindings.Length > 0 && pParams->Data is null)
                {
                    return HResults.E_INVALIDARG;
                }
                if (paramSets > 1 && paramAccessor.RowSize == 0)
                {
                    OleDbErrorPublisher.PublishSingle(OleDbHResults.DB_E_BADACCESSORHANDLE, OleDbIids.ICommand, "Multiple parameter sets require a non-zero cbRowSize stride on CreateAccessor.", clsid: _session.DataSource.IdentityInfo.Clsid);
                    return OleDbHResults.DB_E_BADACCESSORHANDLE;
                }
                // r-oledb-odbc/param-edge: Output/InputOutput directions on '?' commands fail DB_E_ERRORSOCCURRED.
                foreach (CompiledBinding pb in paramAccessor.Bindings)
                {
                    if ((pb.RawDeclaration.ParamIO & OleDbConstants.DBPARAMIO_OUTPUT) != 0)
                    {
                        OleDbErrorPublisher.PublishSingle(OleDbHResults.DB_E_ERRORSOCCURRED, OleDbIids.ICommand, "Output/InputOutput parameter directions are not supported on Jet/ACE commands.", clsid: _session.DataSource.IdentityInfo.Clsid);
                        return OleDbHResults.DB_E_ERRORSOCCURRED;
                    }
                }
            }

            // Use prepared plan if present; otherwise parse/bind on demand.
            BoundSelect? ownedSelect = null;
            BoundAction? ownedAction = null;
            BoundSelect? selectPlan = _preparedSelect;
            BoundAction? actionPlan = _preparedAction;
            string rewrittenSql = _preparedRewrittenSql ?? string.Empty;
            bool isDdl = _preparedIsDdl;

            if (!_isPrepared)
            {
                int bindHr = BindCommandText(_commandText!, out rewrittenSql, out _, out ownedSelect, out ownedAction, out isDdl, out SqlFailure? bindFail);
                if (bindHr < 0)
                {
                    PublishSqlFailure(bindHr, OleDbIids.ICommand, bindFail, "Command syntax or binding error.");
                    return bindHr;
                }
                selectPlan = ownedSelect;
                actionPlan = ownedAction;
            }

            try
            {
                if (selectPlan is not null)
                {
                    return ExecuteSelectCommand(selectPlan, effectiveProps, outer, iid, pParams, paramAccessor, paramSets, pcRowsAffected, ppRowset, cts.Token);
                }

                if (isDdl)
                {
                    return ExecuteDdlCommand(rewrittenSql, pcRowsAffected, cts.Token);
                }

                if (actionPlan is not null)
                {
                    return ExecuteActionCommand(actionPlan, pParams, paramAccessor, paramSets, pcRowsAffected, cts.Token);
                }

                // Fallback for SELECT ... INTO or other ActionExecutor-handled forms.
                return ExecuteAdhocActionCommand(rewrittenSql, pParams, paramAccessor, paramSets, pcRowsAffected, cts.Token);
            }
            finally
            {
                ownedSelect?.Dispose();
                ownedAction?.Dispose();
            }
        }
        finally
        {
            Volatile.Write(ref _activeCts, null);
            Volatile.Write(ref _executing, 0);
        }
    }

    private int ExecuteSelectCommand(
        BoundSelect plan,
        OleDbRowsetProperties effectiveProps,
        nint outer,
        in Guid iid,
        DbParams* pParams,
        CompiledAccessor? paramAccessor,
        ulong paramSets,
        long* pcRowsAffected,
        nint* ppRowset,
        CancellationToken ct)
    {
        if (paramSets > 1)
        {
            // r-oledb-1-native/oledb-params-update-and-txn-accdb: multi-set SELECT (cParamSets > 1) returns E_INVALIDARG (0x80070057).
            OleDbErrorPublisher.PublishSingle(HResults.E_INVALIDARG, OleDbIids.ICommand, "The parameter is incorrect.", clsid: _session.DataSource.IdentityInfo.Clsid);
            return HResults.E_INVALIDARG;
        }

        if (iid != Guid.Empty && ppRowset is not null)
        {
            bool supported =
                iid == ComIids.IUnknown
                || iid == OleDbIids.IRowset
                || iid == OleDbIids.IRowsetInfo
                || iid == OleDbIids.IAccessor
                || iid == OleDbIids.IColumnsInfo
                || iid == OleDbIids.IRowsetLocate
                || iid == OleDbIids.IConvertType
                || iid == OleDbIids.ISupportErrorInfo;
            if (!supported)
            {
                return HResults.E_NOINTERFACE;
            }
        }

        // Read single parameter set (if any) strictly outside engine latches (II-14 §28).
        NativeVariant?[]? boundVariants = null;
        if (!TryBuildParameterSet(plan.Parameters, pParams, paramAccessor, setIndex: 0, out boundVariants, out int paramHr, out List<OleDbErrorRecordEntry>? paramErrors))
        {
            if (paramErrors is not null) OleDbErrorPublisher.Publish(CollectionsMarshal.AsSpan(paramErrors));
            return paramHr;
        }

        try
        {
            if (ct.IsCancellationRequested)
            {
                OleDbErrorPublisher.PublishSingle(OleDbHResults.DB_E_CANCELED, OleDbIids.ICommand, "SELECT command canceled.", clsid: _session.DataSource.IdentityInfo.Clsid);
                return OleDbHResults.DB_E_CANCELED;
            }

            ISqlDatabase selectDb = ComHostSqlExecution.ResolveSelectDatabaseAndPlanCache(
                _session.Sql,
                plan,
                _session.ActivePlanCache,
                out PreparedPlanCache? effectivePlanCache);
            SqlExecutionOptions execOptions = ComHostSqlExecution.CreateOnDemandOptions(effectivePlanCache);
            LastSelectExecutionOptions = execOptions;
            using ISqlTempStore? tempStore = execOptions.TempStore;
            using SelectCursor? cursor = SelectCursor.Open(
                plan,
                selectDb,
                ResultKind.Snapshot,
                boundVariants,
                execOptions,
                out SqlFailure? openFailure,
                cancellationToken: ct);
            if (cursor is null)
            {
                if (ct.IsCancellationRequested)
                {
                    OleDbErrorPublisher.PublishSingle(OleDbHResults.DB_E_CANCELED, OleDbIids.ICommand, "SELECT command canceled.", clsid: _session.DataSource.IdentityInfo.Clsid);
                    return OleDbHResults.DB_E_CANCELED;
                }
                int hr = MapSqlFailureToHr(openFailure);
                PublishSqlFailure(hr, OleDbIids.ICommand, openFailure, "SELECT execution failed.");
                return hr;
            }

            // Read-only SQL query rowset snapshot (II-14 §27: effectiveProps & QI agree).
            // Requesting IID_IRowsetLocate implicitly enables IRowsetLocate/Bookmarks unless explicitly disabled via SetProperties.
            OleDbRowsetProperties rowsetProps = effectiveProps.WithReadOnlyOverride(effectiveProps.Generation);
            if (iid == OleDbIids.IRowsetLocate)
            {
                if (rowsetProps.ExplicitLocateDisabled)
                {
                    return HResults.E_NOINTERFACE;
                }
                if (!rowsetProps.IRowsetLocate)
                {
                    rowsetProps = rowsetProps.WithLocateEnabled(effectiveProps.Generation);
                }
            }

            OleDbColumnSchema[] cols = OleDbColumnSchema.BuildFromSelect(plan.Columns, includeBookmark: rowsetProps.Bookmarks);
            var rows = new List<NativeValue[]>();
            int colCount = plan.Columns.Count;
            int maxRows = rowsetProps.MaxRows;

            MoveOutcome mv = cursor.MoveFirst();
            while (mv == MoveOutcome.Moved)
            {
                if (ct.IsCancellationRequested)
                {
                    OleDbErrorPublisher.PublishSingle(OleDbHResults.DB_E_CANCELED, OleDbIids.ICommand, "SELECT command canceled during fetch.", clsid: _session.DataSource.IdentityInfo.Clsid);
                    return OleDbHResults.DB_E_CANCELED;
                }
                if (maxRows > 0 && rows.Count >= maxRows)
                {
                    break;
                }
                var rowVals = new NativeValue[colCount];
                for (int c = 0; c < colCount; c++)
                {
                    if (cursor.Read(c, out NativeVariant v, out _))
                    {
                        bool isGuid = plan.Columns[c].SourceColumn?.Column.TypeCode == NativeTypes.Guid || plan.Columns[c].FieldType == 15;
                        rowVals[c] = OleDbAccessorManager.TryVariantToNativeValue(in v, isGuid, out NativeValue nv) ? nv : NativeValue.Null;
                    }
                    else
                    {
                        rowVals[c] = NativeValue.Null;
                    }
                }
                rows.Add(rowVals);
                mv = cursor.MoveNext();
            }

            if (pcRowsAffected is not null) *pcRowsAffected = -1;
            if (ppRowset is null || iid == Guid.Empty)
            {
                return HResults.S_OK;
            }

            return OleDbRowsetObject.CreateInMemory(_session, cols, rows, rowsetProps, outer, iid, ppRowset, creatingCommand: this);
        }
        finally
        {
            FreeParameterVariants(boundVariants);
        }
    }

    private int ExecuteDdlCommand(string rewrittenSql, long* pcRowsAffected, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
        {
            OleDbErrorPublisher.PublishSingle(OleDbHResults.DB_E_CANCELED, OleDbIids.ICommand, "DDL command canceled.", clsid: _session.DataSource.IdentityInfo.Clsid);
            return OleDbHResults.DB_E_CANCELED;
        }
        OleDbOpenDatabase? openDb = _session.DataSource.Database;
        List<ulong>? ddlLocks = null;
        if (openDb is not null && !openDb.IsReadOnly)
        {
            if (!ExternalSqlLockGuard.TryAcquireForDdl(
                    openDb.Session,
                    rewrittenSql,
                    parsedDdl: null,
                    _session.Transactions.WaitPolicy,
                    out ddlLocks,
                    out SqlFailure? lockFailure,
                    onCatalogReloaded: _session.DataSource.InvalidateAllSessionsSqlCache))
            {
                int lockHr = MapSqlFailureToHr(lockFailure);
                PublishSqlFailure(lockHr, OleDbIids.ICommand, lockFailure, "DDL execution failed: table is locked.");
                return lockHr;
            }
        }
        try
        {
            // OLE DB / ADO actions always fail on constraint/integrity errors (dbFailOnError = 128; r-oledb-odbc/update-errors).
            ActionOutcome outcome = ActionExecutor.Execute(rewrittenSql, _session.Sql, options: 128, parameters: null, source: ActionErrorSource.Ado, cancellationToken: ct);
            if (ct.IsCancellationRequested)
            {
                OleDbErrorPublisher.PublishSingle(OleDbHResults.DB_E_CANCELED, OleDbIids.ICommand, "DDL command canceled.", clsid: _session.DataSource.IdentityInfo.Clsid);
                return OleDbHResults.DB_E_CANCELED;
            }
            if (!outcome.Succeeded)
            {
                int hr = MapSqlFailureToHr(outcome.Failure);
                PublishSqlFailure(hr, OleDbIids.ICommand, outcome.Failure, "DDL execution failed.");
                return hr;
            }
            if (_session.Transactions.Depth > 0 && ddlLocks is not null)
            {
                _session.TrackTxnExternalDdlLocks(ddlLocks);
                ddlLocks = null;
            }
            if (pcRowsAffected is not null) *pcRowsAffected = 0;
            return HResults.S_OK;
        }
        finally
        {
            if (openDb is not null)
            {
                ExternalSqlLockGuard.ReleaseDdlLocks(openDb.Session, ddlLocks);
            }
        }
    }

    private int ExecuteActionCommand(
        BoundAction plan,
        DbParams* pParams,
        CompiledAccessor? paramAccessor,
        ulong paramSets,
        long* pcRowsAffected,
        CancellationToken ct)
    {
        long totalRowsAffected = 0;
        ulong succeededSets = 0;
        ulong failedSets = 0;
        List<OleDbErrorRecordEntry>? errors = null;

        for (ulong s = 0; s < paramSets; s++)
        {
            if (ct.IsCancellationRequested)
            {
                if (pcRowsAffected is not null) *pcRowsAffected = totalRowsAffected;
                OleDbErrorPublisher.PublishSingle(OleDbHResults.DB_E_CANCELED, OleDbIids.ICommand, $"Action command canceled before parameter set {s} ({succeededSets} set(s) already settled).", clsid: _session.DataSource.IdentityInfo.Clsid);
                return OleDbHResults.DB_E_CANCELED;
            }

            if (!TryBuildParameterSet(plan.Parameters, pParams, paramAccessor, s, out NativeVariant?[]? boundVariants, out _, out List<OleDbErrorRecordEntry>? setParamErrors))
            {
                failedSets++;
                if (setParamErrors is not null) (errors ??= []).AddRange(setParamErrors);
                continue;
            }

            try
            {
                OleDbOpenDatabase? openDb = _session.DataSource.Database;
                List<ulong>? pageLocks = null;
                if (openDb is not null && !openDb.IsReadOnly)
                {
                    if (!ExternalSqlLockGuard.TryAcquireForAction(
                            openDb.Session,
                            _session.Sql,
                            plan,
                            boundVariants,
                            _session.Transactions.OverlayOf(openDb.Cache),
                            _session.Transactions.WaitPolicy,
                            out pageLocks,
                            out SqlFailure? lockFailure))
                    {
                        failedSets++;
                        int lockHr = MapSqlFailureToHr(lockFailure);
                        (errors ??= []).Add(new OleDbErrorRecordEntry(
                            hrError: lockHr,
                            minor: (uint)(lockFailure?.Number ?? 0),
                            clsid: _session.DataSource.IdentityInfo.Clsid,
                            iid: OleDbIids.ICommand,
                            source: OleDbDataSourceObject.OwnProgId,
                            description: $"Parameter set {s}: {lockFailure?.Message ?? "Action query blocked by external lock."}"));
                        continue;
                    }
                }
                ActionOutcome outcome;
                try
                {
                    // OLE DB / ADO actions always fail on constraint/integrity errors (dbFailOnError = 128; r-oledb-odbc/update-errors).
                    outcome = ActionExecutor.Execute(plan, _session.Sql, options: 128, parameters: boundVariants, source: ActionErrorSource.Ado, cancellationToken: ct);
                    if (outcome.Succeeded && !ct.IsCancellationRequested && _session.Transactions.Depth > 0 && pageLocks is not null)
                    {
                        _session.TrackTxnExternalPageLocks(pageLocks);
                        pageLocks = null;
                    }
                }
                finally
                {
                    if (openDb is not null)
                    {
                        ExternalSqlLockGuard.ReleasePageLocks(openDb.Session, pageLocks);
                    }
                }
                if (ct.IsCancellationRequested)
                {
                    if (outcome.Succeeded)
                    {
                        totalRowsAffected += outcome.RecordsAffected;
                    }
                    if (pcRowsAffected is not null) *pcRowsAffected = totalRowsAffected;
                    OleDbErrorPublisher.PublishSingle(OleDbHResults.DB_E_CANCELED, OleDbIids.ICommand, "Action command canceled.", clsid: _session.DataSource.IdentityInfo.Clsid);
                    return OleDbHResults.DB_E_CANCELED;
                }

                if (outcome.Succeeded)
                {
                    totalRowsAffected += outcome.RecordsAffected;
                    succeededSets++;
                }
                else
                {
                    failedSets++;
                    int hr = MapSqlFailureToHr(outcome.Failure);
                    (errors ??= []).Add(new OleDbErrorRecordEntry(
                        hrError: hr,
                        minor: (uint)(outcome.Failure?.Number ?? 0),
                        clsid: _session.DataSource.IdentityInfo.Clsid,
                        iid: OleDbIids.ICommand,
                        source: OleDbDataSourceObject.OwnProgId,
                        description: $"Parameter set {s}: {outcome.Failure?.Message ?? "Action query failed."}"));
                }
            }
            finally
            {
                FreeParameterVariants(boundVariants);
            }
        }

        if (pcRowsAffected is not null) *pcRowsAffected = totalRowsAffected;
        if (errors is not null)
        {
            OleDbErrorPublisher.Publish(CollectionsMarshal.AsSpan(errors));
        }

        if (failedSets == 0) return HResults.S_OK;
        return succeededSets > 0 ? OleDbHResults.DB_S_ERRORSOCCURRED : OleDbHResults.DB_E_ERRORSOCCURRED;
    }

    private int ExecuteAdhocActionCommand(
        string rewrittenSql,
        DbParams* pParams,
        CompiledAccessor? paramAccessor,
        ulong paramSets,
        long* pcRowsAffected,
        CancellationToken ct)
    {
        if (paramSets > 1)
        {
            return OleDbHResults.DB_E_NOTSUPPORTED;
        }
        NativeVariant?[]? boundVariants = null;
        if (pParams is not null && paramAccessor is not null && paramAccessor.Bindings.Length > 0)
        {
            var staged = new OleDbStagedInput[paramAccessor.Bindings.Length];
            OleDbAccessorManager.ExecuteReadInput(paramAccessor, pParams->Data, 0, staged, out bool anyErr, treatStreamAsTextByDefault: true);
            OleDbAccessorManager.WriteInputStatuses(paramAccessor, pParams->Data, 0, staged);
            if (anyErr)
            {
                return OleDbHResults.DB_E_ERRORSOCCURRED;
            }
            ulong maxOrd = 0;
            for (int i = 0; i < staged.Length; i++) if (staged[i].Ordinal > maxOrd) maxOrd = staged[i].Ordinal;
            boundVariants = new NativeVariant?[maxOrd];
            for (int i = 0; i < staged.Length; i++)
            {
                boundVariants[staged[i].Ordinal - 1] = staged[i].Intent is OleDbInputIntent.Null or OleDbInputIntent.Default or OleDbInputIntent.Ignore
                    ? OleDbAccessorManager.NativeValueToVariant(NativeValue.Null)
                    : OleDbAccessorManager.NativeValueToVariant(in staged[i].Value);
            }
        }
        try
        {
            OleDbOpenDatabase? openDb = _session.DataSource.Database;
            List<ulong>? ddlLocks = null;
            List<ulong>? pageLocks = null;
            if (openDb is not null && !openDb.IsReadOnly)
            {
                if (!ExternalSqlLockGuard.TryAcquireForAdhocSql(
                        openDb.Session,
                        _session.Sql,
                        rewrittenSql,
                        boundVariants,
                        _session.Transactions.OverlayOf(openDb.Cache),
                        _session.Transactions.WaitPolicy,
                        out ddlLocks,
                        out pageLocks,
                        out SqlFailure? lockFailure,
                        onCatalogReloaded: _session.DataSource.InvalidateAllSessionsSqlCache))
                {
                    int lockHr = MapSqlFailureToHr(lockFailure);
                    PublishSqlFailure(lockHr, OleDbIids.ICommand, lockFailure, "Command execution failed: external lock conflict.");
                    return lockHr;
                }
            }
            try
            {
                ActionOutcome outcome = ActionExecutor.Execute(rewrittenSql, _session.Sql, options: 128, parameters: boundVariants, source: ActionErrorSource.Ado, cancellationToken: ct);
                if (ct.IsCancellationRequested)
                {
                    OleDbErrorPublisher.PublishSingle(OleDbHResults.DB_E_CANCELED, OleDbIids.ICommand, "Command canceled.", clsid: _session.DataSource.IdentityInfo.Clsid);
                    return OleDbHResults.DB_E_CANCELED;
                }
                if (!outcome.Succeeded)
                {
                    int hr = MapSqlFailureToHr(outcome.Failure);
                    PublishSqlFailure(hr, OleDbIids.ICommand, outcome.Failure, "Command execution failed.");
                    return hr;
                }
                if (_session.Transactions.Depth > 0)
                {
                    if (pageLocks is not null)
                    {
                        _session.TrackTxnExternalPageLocks(pageLocks);
                        pageLocks = null;
                    }
                    if (ddlLocks is not null)
                    {
                        _session.TrackTxnExternalDdlLocks(ddlLocks);
                        ddlLocks = null;
                    }
                }
                if (pcRowsAffected is not null) *pcRowsAffected = outcome.RecordsAffected;
                return HResults.S_OK;
            }
            finally
            {
                if (openDb is not null)
                {
                    ExternalSqlLockGuard.ReleasePageLocks(openDb.Session, pageLocks);
                    ExternalSqlLockGuard.ReleaseDdlLocks(openDb.Session, ddlLocks);
                }
            }
        }
        finally
        {
            FreeParameterVariants(boundVariants);
        }
    }

    private bool TryBuildParameterSet(
        IReadOnlyList<SqlQueryParameter> expectedParams,
        DbParams* pParams,
        CompiledAccessor? paramAccessor,
        ulong setIndex,
        out NativeVariant?[]? boundVariants,
        out int failureHr,
        out List<OleDbErrorRecordEntry>? errors)
    {
        boundVariants = null;
        failureHr = HResults.S_OK;
        errors = null;

        int expectedCount = expectedParams.Count;
        if (expectedCount == 0)
        {
            // No parameters expected by SQL: if caller still passed bindings, validate status cells cleanly.
            if (pParams is not null && paramAccessor is not null && paramAccessor.Bindings.Length > 0)
            {
                ulong setOffset = checked(setIndex * paramAccessor.RowSize);
                var dummy = new OleDbStagedInput[paramAccessor.Bindings.Length];
                OleDbAccessorManager.ExecuteReadInput(paramAccessor, pParams->Data, setOffset, dummy, out bool err, treatStreamAsTextByDefault: true);
                OleDbAccessorManager.WriteInputStatuses(paramAccessor, pParams->Data, setOffset, dummy);
                if (err)
                {
                    failureHr = OleDbHResults.DB_E_ERRORSOCCURRED;
                    errors = [new OleDbErrorRecordEntry(failureHr, 0, _session.DataSource.IdentityInfo.Clsid, OleDbIids.ICommand, OleDbDataSourceObject.OwnProgId, $"Parameter conversion error in set {setIndex}.")];
                    return false;
                }
            }
            return true;
        }

        if (pParams is null || paramAccessor is null)
        {
            failureHr = OleDbHResults.DB_E_PARAMNOTOPTIONAL;
            errors = [new OleDbErrorRecordEntry(failureHr, 3061, _session.DataSource.IdentityInfo.Clsid, OleDbIids.ICommand, OleDbDataSourceObject.OwnProgId, $"Too few parameters. Expected {expectedCount}.")];
            return false;
        }

        ulong offset = setIndex == 0 ? 0 : checked(setIndex * paramAccessor.RowSize);
        var staged = new OleDbStagedInput[paramAccessor.Bindings.Length];
        // Map each bound SQL parameter index to its 1-based SQL-text consumer ordinal so out-of-order clause binding
        // (e.g. WHERE bound before SELECT projection in SqlBinder) still binds '?' strictly left-to-right!
        int[] expectedToConsumerOrd = BuildExpectedToConsumerOrdinalMap(expectedParams);

        // Determine whether each parameter ordinal targets a text/memo stream vs binary stream.
        bool IsTextParam(ulong ordinal)
        {
            if (_explicitParams is not null)
            {
                foreach (ExplicitParamInfo ep in _explicitParams)
                {
                    if (ep.Ordinal == ordinal)
                    {
                        return ep.DbType is OleDbConstants.DBTYPE_WSTR or OleDbConstants.DBTYPE_STR or OleDbConstants.DBTYPE_BSTR;
                    }
                }
            }
            for (int e = 0; e < expectedCount; e++)
            {
                if ((ulong)expectedToConsumerOrd[e] == ordinal)
                {
                    int daoType = expectedParams[e].DaoType;
                    return daoType is not (9 or 11); // Binary=9, LongBinary=11
                }
            }
            return true;
        }

        // Phase 1: read ALL input bindings for this set BEFORE writing any output status cells (II-14 §28, T-PLAT-54).
        OleDbAccessorManager.ExecuteReadInput(paramAccessor, pParams->Data, offset, staged, out bool anyError, treatStreamAsTextByDefault: true, isTextTarget: IsTextParam);

        var valuesByBoundSlot = new NativeValue?[expectedCount];
        var provided = new bool[expectedCount];

        for (int i = 0; i < staged.Length; i++)
        {
            ref OleDbStagedInput s = ref staged[i];
            if (s.Intent == OleDbInputIntent.Error)
            {
                (errors ??= []).Add(new OleDbErrorRecordEntry(
                    OleDbHResults.DB_E_ERRORSOCCURRED, 0, _session.DataSource.IdentityInfo.Clsid, OleDbIids.ICommand,
                    OleDbDataSourceObject.OwnProgId, $"Parameter set {setIndex}, ordinal {s.Ordinal}: {s.ErrorDetail ?? "Invalid parameter input."}"));
                continue;
            }
            for (int e = 0; e < expectedCount; e++)
            {
                if ((ulong)expectedToConsumerOrd[e] == s.Ordinal)
                {
                    provided[e] = true;
                    valuesByBoundSlot[e] = s.Intent is OleDbInputIntent.Null or OleDbInputIntent.Default or OleDbInputIntent.Ignore
                        ? NativeValue.Null
                        : s.Value;
                }
            }
        }

        // Phase 2: write output statuses now that all input bytes for this set have been read (II-14 §28).
        OleDbAccessorManager.WriteInputStatuses(paramAccessor, pParams->Data, offset, staged);

        if (anyError)
        {
            failureHr = OleDbHResults.DB_E_ERRORSOCCURRED;
            return false;
        }

        for (int i = 0; i < expectedCount; i++)
        {
            if (!provided[i])
            {
                failureHr = OleDbHResults.DB_E_PARAMNOTOPTIONAL;
                errors = [new OleDbErrorRecordEntry(failureHr, 3061, _session.DataSource.IdentityInfo.Clsid, OleDbIids.ICommand, OleDbDataSourceObject.OwnProgId, $"Too few parameters. Expected {expectedCount}; missing ordinal {expectedToConsumerOrd[i]}.")];
                return false;
            }
        }

        boundVariants = new NativeVariant?[expectedCount];
        try
        {
            for (int i = 0; i < expectedCount; i++)
            {
                NativeValue val = valuesByBoundSlot[i] ?? NativeValue.Null;
                boundVariants[i] = OleDbAccessorManager.NativeValueToVariant(in val);
            }
            return true;
        }
        catch
        {
            FreeParameterVariants(boundVariants);
            boundVariants = null;
            throw;
        }
    }

    private static bool TryParseSyntheticParamOrdinal(string name, out int ordinal1Based)
    {
        ReadOnlySpan<char> span = name.AsSpan().Trim();
        if (span.Length >= 2 && span[0] == '[' && span[^1] == ']')
        {
            span = span[1..^1];
        }
        const string prefix = "__oledb_p";
        if (span.StartsWith(prefix, StringComparison.Ordinal)
            && int.TryParse(span[prefix.Length..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int n)
            && n >= 1)
        {
            ordinal1Based = n;
            return true;
        }
        ordinal1Based = 0;
        return false;
    }

    private static int[] BuildExpectedToConsumerOrdinalMap(IReadOnlyList<SqlQueryParameter> expectedParams)
    {
        var map = new int[expectedParams.Count];
        for (int i = 0; i < expectedParams.Count; i++)
        {
            map[i] = TryParseSyntheticParamOrdinal(expectedParams[i].Name, out int ord) ? ord : (i + 1);
        }
        return map;
    }

    private static void FreeParameterVariants(NativeVariant?[]? variants)
    {
        if (variants is null) return;
        for (int i = 0; i < variants.Length; i++)
        {
            if (variants[i] is { } v)
            {
                NativeVariant copy = v;
                OleDbTaskMem.ClearVariant(&copy);
                variants[i] = null;
            }
        }
    }

    private int BindCommandText(
        string rawSql,
        out string rewrittenSql,
        out int questionMarkCount,
        out BoundSelect? selectPlan,
        out BoundAction? actionPlan,
        out bool isDdl,
        out SqlFailure? failure)
    {
        selectPlan = null;
        actionPlan = null;
        isDdl = false;
        failure = null;

        rewrittenSql = RewriteQuestionMarkParameters(rawSql, out questionMarkCount);
        string normalized = rewrittenSql.Trim();

        if (DdlParser.IsDdlLeadingKeyword(normalized))
        {
            DdlStatement? stmt = DdlParser.Parse(normalized, out failure, allowAdoCheck: true);
            if (stmt is null)
            {
                return MapSqlFailureToHr(failure);
            }
            isDdl = true;
            return HResults.S_OK;
        }

        if (ActionParser.IsAction(normalized))
        {
            actionPlan = BoundAction.Prepare(rewrittenSql, _session.Sql, out failure);
            if (actionPlan is null)
            {
                return MapSqlFailureToHr(failure);
            }
            return HResults.S_OK;
        }

        selectPlan = BoundSelect.Prepare(rewrittenSql, _session.Sql, out failure, ansi92Like: true);
        if (selectPlan is null)
        {
            return MapSqlFailureToHr(failure);
        }
        return HResults.S_OK;
    }

    /// <summary>
    /// Rewrites positional <c>?</c> OLE DB parameter markers outside string/date literals, bracketed identifiers,
    /// and comments into unique left-to-right Access SQL parameter names (<c>[__oledb_p1]</c>, <c>[__oledb_p2]</c>, ...),
    /// ensuring strict positional binding regardless of caller parameter names (II-14 §30 <c>OLE-MANAGED</c>).
    /// </summary>
    internal static string RewriteQuestionMarkParameters(string sql, out int markerCount)
    {
        markerCount = 0;
        if (!sql.Contains('?'))
        {
            return sql;
        }

        var sb = new StringBuilder(sql.Length + 32);
        int i = 0;
        while (i < sql.Length)
        {
            char c = sql[i];
            if (c == '\'')
            {
                sb.Append(c);
                i++;
                while (i < sql.Length)
                {
                    char ch = sql[i++];
                    sb.Append(ch);
                    if (ch == '\'')
                    {
                        if (i < sql.Length && sql[i] == '\'') { sb.Append(sql[i++]); continue; }
                        break;
                    }
                }
            }
            else if (c == '"')
            {
                sb.Append(c);
                i++;
                while (i < sql.Length)
                {
                    char ch = sql[i++];
                    sb.Append(ch);
                    if (ch == '"')
                    {
                        if (i < sql.Length && sql[i] == '"') { sb.Append(sql[i++]); continue; }
                        break;
                    }
                }
            }
            else if (c == '[')
            {
                sb.Append(c);
                i++;
                while (i < sql.Length)
                {
                    char ch = sql[i++];
                    sb.Append(ch);
                    if (ch == ']') break;
                }
            }
            else if (c == '`')
            {
                // II-11 / W-09 / R-ADO-1: backtick-quoted identifiers preserve literal '?' just like [...],
                // matching AdoSqlText.RewriteQuestionMarkParameters.
                sb.Append(c);
                i++;
                while (i < sql.Length)
                {
                    char ch = sql[i++];
                    sb.Append(ch);
                    if (ch == '`') break;
                }
            }
            else if (c == '#')
            {
                sb.Append(c);
                i++;
                while (i < sql.Length)
                {
                    char ch = sql[i++];
                    sb.Append(ch);
                    if (ch == '#') break;
                }
            }
            else if (c == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
            {
                while (i < sql.Length && sql[i] != '\n') sb.Append(sql[i++]);
            }
            else if (c == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
            {
                sb.Append("/*");
                i += 2;
                while (i < sql.Length)
                {
                    if (sql[i] == '*' && i + 1 < sql.Length && sql[i + 1] == '/')
                    {
                        sb.Append("*/");
                        i += 2;
                        break;
                    }
                    sb.Append(sql[i++]);
                }
            }
            else if (c == '?')
            {
                markerCount++;
                sb.Append("[__oledb_p");
                sb.Append(markerCount);
                sb.Append(']');
                i++;
            }
            else
            {
                sb.Append(c);
                i++;
            }
        }
        return sb.ToString();
    }

    private static bool TryMapDataSourceTypeName(string typeName, out ushort dbType)
    {
        string key = typeName.Trim().ToUpperInvariant();
        dbType = key switch
        {
            "DBTYPE_I1" or "TINYINT" => OleDbConstants.DBTYPE_I1,
            "DBTYPE_UI1" or "BYTE" => OleDbConstants.DBTYPE_UI1,
            "DBTYPE_I2" or "SHORT" or "SMALLINT" => OleDbConstants.DBTYPE_I2,
            "DBTYPE_UI2" => OleDbConstants.DBTYPE_UI2,
            "DBTYPE_I4" or "LONG" or "INTEGER" or "INT" => OleDbConstants.DBTYPE_I4,
            "DBTYPE_UI4" => OleDbConstants.DBTYPE_UI4,
            "DBTYPE_I8" or "BIGINT" => OleDbConstants.DBTYPE_I8,
            "DBTYPE_UI8" => OleDbConstants.DBTYPE_UI8,
            "DBTYPE_R4" or "SINGLE" or "REAL" => OleDbConstants.DBTYPE_R4,
            "DBTYPE_R8" or "DOUBLE" or "FLOAT" => OleDbConstants.DBTYPE_R8,
            "DBTYPE_CY" or "CURRENCY" or "MONEY" => OleDbConstants.DBTYPE_CY,
            "DBTYPE_BOOL" or "BIT" or "YESNO" or "BOOLEAN" => OleDbConstants.DBTYPE_BOOL,
            "DBTYPE_DATE" or "DATETIME" => OleDbConstants.DBTYPE_DATE,
            "DBTYPE_DBDATE" => OleDbConstants.DBTYPE_DBDATE,
            "DBTYPE_DBTIME" => OleDbConstants.DBTYPE_DBTIME,
            "DBTYPE_DBTIMESTAMP" => OleDbConstants.DBTYPE_DBTIMESTAMP,
            "DBTYPE_NUMERIC" or "NUMERIC" => OleDbConstants.DBTYPE_NUMERIC,
            "DBTYPE_DECIMAL" or "DECIMAL" => OleDbConstants.DBTYPE_DECIMAL,
            "DBTYPE_GUID" or "GUID" or "UNIQUEIDENTIFIER" => OleDbConstants.DBTYPE_GUID,
            "DBTYPE_WSTR" or "DBTYPE_WVARCHAR" or "TEXT" or "VARCHAR" or "NVARCHAR" or "MEMO" or "LONGTEXT" or "WCHAR" => OleDbConstants.DBTYPE_WSTR,
            "DBTYPE_STR" or "CHAR" => OleDbConstants.DBTYPE_STR,
            "DBTYPE_BSTR" => OleDbConstants.DBTYPE_BSTR,
            "DBTYPE_BYTES" or "BINARY" or "VARBINARY" or "LONGBINARY" or "IMAGE" => OleDbConstants.DBTYPE_BYTES,
            "DBTYPE_IUNKNOWN" => OleDbConstants.DBTYPE_IUNKNOWN,
            "DBTYPE_VARIANT" or "" => OleDbConstants.DBTYPE_VARIANT,
            _ => ushort.MaxValue,
        };
        return dbType != ushort.MaxValue;
    }

    private static int MapSqlFailureToHr(SqlFailure? failure)
    {
        if (failure is null) return OleDbHResults.E_FAIL;
        if (failure.IsNotModelled) return OleDbHResults.DB_E_NOTSUPPORTED;
        return failure.Number switch
        {
            3022 or 3058 or 3200 or 3201 or 3314 or 3315 or 3316 => OleDbHResults.DB_E_INTEGRITYVIOLATION,
            3061 => OleDbHResults.DB_E_PARAMNOTOPTIONAL,
            3078 => OleDbHResults.DB_E_NOTABLE,
            3131 or 3075 or 3141 or 3290 or 3292 => OleDbHResults.DB_E_ERRORSINCOMMAND,
            3027 or 3073 => OleDbHResults.E_FAIL,
            _ => OleDbHResults.E_FAIL,
        };
    }

    private void PublishSqlFailure(int hr, in Guid iid, SqlFailure? failure, string fallback)
    {
        string desc = failure?.Message ?? fallback;
        uint minor = (uint)(failure?.Number ?? 0);
        OleDbErrorPublisher.PublishSingle(hr, iid, desc, minor: minor, clsid: _session.DataSource.IdentityInfo.Clsid);
    }

    // --- Hand-laid-out x64 COM vtables ---

    private static nint BuildCommandTextVtable()
    {
        nint* table = (nint*)NativeMemory.AllocZeroed(8, (nuint)sizeof(nint));
        table[0] = DualEntries.QueryInterfaceEntry;
        table[1] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.AddRef;
        table[2] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.Release;
        table[3] = (nint)(delegate* unmanaged<nint, int>)&CancelEntry;
        table[4] = (nint)(delegate* unmanaged<nint, nint, Guid*, DbParams*, long*, nint*, int>)&ExecuteEntry;
        table[5] = (nint)(delegate* unmanaged<nint, Guid*, nint*, int>)&GetDbSessionEntry;
        table[6] = (nint)(delegate* unmanaged<nint, Guid*, char**, int>)&GetCommandTextEntry;
        table[7] = (nint)(delegate* unmanaged<nint, Guid*, char*, int>)&SetCommandTextEntry;
        return (nint)table;
    }

    private static nint BuildCommandPropertiesVtable()
    {
        nint* table = (nint*)NativeMemory.AllocZeroed(5, (nuint)sizeof(nint));
        table[0] = DualEntries.QueryInterfaceEntry;
        table[1] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.AddRef;
        table[2] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.Release;
        table[3] = (nint)(delegate* unmanaged<nint, uint, DbPropIdSet*, uint*, DbPropSet**, int>)&GetPropertiesEntry;
        table[4] = (nint)(delegate* unmanaged<nint, uint, DbPropSet*, int>)&SetPropertiesEntry;
        return (nint)table;
    }

    private static nint BuildCommandPrepareVtable()
    {
        nint* table = (nint*)NativeMemory.AllocZeroed(5, (nuint)sizeof(nint));
        table[0] = DualEntries.QueryInterfaceEntry;
        table[1] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.AddRef;
        table[2] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.Release;
        table[3] = (nint)(delegate* unmanaged<nint, uint, int>)&PrepareEntry;
        table[4] = (nint)(delegate* unmanaged<nint, int>)&UnprepareEntry;
        return (nint)table;
    }

    private static nint BuildCommandWithParametersVtable()
    {
        nint* table = (nint*)NativeMemory.AllocZeroed(6, (nuint)sizeof(nint));
        table[0] = DualEntries.QueryInterfaceEntry;
        table[1] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.AddRef;
        table[2] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.Release;
        table[3] = (nint)(delegate* unmanaged<nint, ulong*, DbParamInfo**, char**, int>)&GetParameterInfoEntry;
        table[4] = (nint)(delegate* unmanaged<nint, ulong, char**, long*, int>)&MapParameterNamesEntry;
        table[5] = (nint)(delegate* unmanaged<nint, ulong, ulong*, DbParamBindInfo*, int>)&SetParameterInfoEntry;
        return (nint)table;
    }

    private static nint BuildAccessorVtable()
    {
        nint* table = (nint*)NativeMemory.AllocZeroed(7, (nuint)sizeof(nint));
        table[0] = DualEntries.QueryInterfaceEntry;
        table[1] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.AddRef;
        table[2] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.Release;
        table[3] = (nint)(delegate* unmanaged<nint, nuint, uint*, int>)&AddRefAccessorEntry;
        table[4] = (nint)(delegate* unmanaged<nint, uint, ulong, DbBinding*, ulong, nuint*, uint*, int>)&CreateAccessorEntry;
        table[5] = (nint)(delegate* unmanaged<nint, nuint, uint*, ulong*, DbBinding**, int>)&GetBindingsEntry;
        table[6] = (nint)(delegate* unmanaged<nint, nuint, uint*, int>)&ReleaseAccessorEntry;
        return (nint)table;
    }

    private static nint BuildColumnsInfoVtable()
    {
        nint* table = (nint*)NativeMemory.AllocZeroed(5, (nuint)sizeof(nint));
        table[0] = DualEntries.QueryInterfaceEntry;
        table[1] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.AddRef;
        table[2] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.Release;
        table[3] = (nint)(delegate* unmanaged<nint, ulong*, DbColumnInfo**, char**, int>)&GetColumnInfoEntry;
        table[4] = (nint)(delegate* unmanaged<nint, ulong, DbId*, ulong*, int>)&MapColumnIdsEntry;
        return (nint)table;
    }

    private static nint BuildConvertTypeVtable()
    {
        nint* table = (nint*)NativeMemory.AllocZeroed(4, (nuint)sizeof(nint));
        table[0] = DualEntries.QueryInterfaceEntry;
        table[1] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.AddRef;
        table[2] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.Release;
        table[3] = (nint)(delegate* unmanaged<nint, ushort, ushort, uint, int>)&CanConvertEntry;
        return (nint)table;
    }

    [UnmanagedCallersOnly]
    private static int CancelEntry(nint self)
    {
        try { return Recover<OleDbCommandObject>(self).CancelCore(); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int ExecuteEntry(nint self, nint outer, Guid* iid, DbParams* pParams, long* pcRowsAffected, nint* ppRowset)
    {
        try { return Recover<OleDbCommandObject>(self).ExecuteCore(outer, iid is null ? Guid.Empty : *iid, pParams, pcRowsAffected, ppRowset); }
        catch (Exception) { if (ppRowset is not null) *ppRowset = 0; return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int GetDbSessionEntry(nint self, Guid* iid, nint* ppSession)
    {
        if (iid is null || ppSession is null) { if (ppSession is not null) *ppSession = 0; return HResults.E_INVALIDARG; }
        try { return Recover<OleDbCommandObject>(self)._session.QueryInterface(*iid, ppSession); }
        catch (Exception) { *ppSession = 0; return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int GetCommandTextEntry(nint self, Guid* pguidDialect, char** ppwszCommand)
    {
        try { return Recover<OleDbCommandObject>(self).GetCommandTextCore(pguidDialect, ppwszCommand); }
        catch (Exception) { if (ppwszCommand is not null) *ppwszCommand = null; return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int SetCommandTextEntry(nint self, Guid* rguidDialect, char* pwszCommand)
    {
        try { return Recover<OleDbCommandObject>(self).SetCommandTextCore(rguidDialect is null ? OleDbDialectGuids.Default : *rguidDialect, pwszCommand); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int GetPropertiesEntry(nint self, uint idSetCount, DbPropIdSet* idSets, uint* outSetCount, DbPropSet** outSets)
    {
        try { return Recover<OleDbCommandObject>(self).GetCommandPropertiesCore(idSetCount, idSets, outSetCount, outSets); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int SetPropertiesEntry(nint self, uint setCount, DbPropSet* sets)
    {
        try { return Recover<OleDbCommandObject>(self).SetCommandPropertiesCore(setCount, sets); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int PrepareEntry(nint self, uint expectedRuns)
    {
        try { return Recover<OleDbCommandObject>(self).PrepareCore(expectedRuns); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int UnprepareEntry(nint self)
    {
        try { return Recover<OleDbCommandObject>(self).UnprepareCore(); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int GetParameterInfoEntry(nint self, ulong* pcParams, DbParamInfo** prgParamInfo, char** ppNamesBuffer)
    {
        try { return Recover<OleDbCommandObject>(self).GetParameterInfoCore(pcParams, prgParamInfo, ppNamesBuffer); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int MapParameterNamesEntry(nint self, ulong cParamNames, char** rgParamNames, long* rgParamOrdinals)
    {
        try { return Recover<OleDbCommandObject>(self).MapParameterNamesCore(cParamNames, rgParamNames, rgParamOrdinals); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int SetParameterInfoEntry(nint self, ulong cParams, ulong* rgParamOrdinals, DbParamBindInfo* rgParamBindInfo)
    {
        try { return Recover<OleDbCommandObject>(self).SetParameterInfoCore(cParams, rgParamOrdinals, rgParamBindInfo); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int AddRefAccessorEntry(nint self, nuint hAccessor, uint* refCountOut)
    {
        try { return Recover<OleDbCommandObject>(self)._accessors.AddRefAccessor(hAccessor, refCountOut); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int CreateAccessorEntry(nint self, uint flags, ulong count, DbBinding* bindings, ulong cbRowSize, nuint* accessorOut, uint* statusesOut)
    {
        try { return Recover<OleDbCommandObject>(self)._accessors.CreateAccessor(flags, count, bindings, cbRowSize, accessorOut, statusesOut); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int GetBindingsEntry(nint self, nuint hAccessor, uint* flagsOut, ulong* countOut, DbBinding** bindingsOut)
    {
        try { return Recover<OleDbCommandObject>(self)._accessors.GetBindings(hAccessor, flagsOut, countOut, bindingsOut); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int ReleaseAccessorEntry(nint self, nuint hAccessor, uint* refCountOut)
    {
        try { return Recover<OleDbCommandObject>(self)._accessors.ReleaseAccessor(hAccessor, refCountOut); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int GetColumnInfoEntry(nint self, ulong* countOut, DbColumnInfo** infoOut, char** stringsBufferOut)
    {
        try { return Recover<OleDbCommandObject>(self).GetColumnInfoCore(countOut, infoOut, stringsBufferOut); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int MapColumnIdsEntry(nint self, ulong idCount, DbId* columnIds, ulong* ordinalsOut)
    {
        try { return Recover<OleDbCommandObject>(self).MapColumnIdsCore(idCount, columnIds, ordinalsOut); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int CanConvertEntry(nint self, ushort fromType, ushort toType, uint flags)
    {
        try
        {
            _ = Recover<OleDbCommandObject>(self);
            return OleDbAccessorManager.CanConvert(fromType, toType, flags) ? HResults.S_OK : OleDbHResults.S_FALSE;
        }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int InterfaceSupportsErrorInfoEntry(nint self, Guid* riid)
    {
        if (riid is null) return HResults.E_INVALIDARG;
        try
        {
            OleDbCommandObject cmd = Recover<OleDbCommandObject>(self);
            return cmd.HeadFor(*riid) >= 0 && *riid != OleDbIids.ISupportErrorInfo ? HResults.S_OK : OleDbHResults.S_FALSE;
        }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }
}
