using CalcDb.Com.Com;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Foundation;
using CalcDb.Sql.Spill;
using CalcDb.Values;

namespace CalcDb.Com.Ado;

/// <summary>
/// ADODB.Command (_Command, dual) as constructed, before a connection's data path (W-09/construction-policy; II-12 §17,
/// R-ADO-1 ADO-PARAM, ADO-SESSION). Defaults and the closed answers are r-ado-1b/cmd-before-connection's: State 0,
/// CommandType 8 (adCmdUnknown), CommandText a null BSTR, CommandTimeout 30, Prepared and NamedParameters False, a null
/// ActiveConnection, an empty Parameters collection that Refresh leaves unchanged, and Execute 0x800A0E7D.
/// </summary>
internal sealed unsafe class CommandObject : AdoObject
{
    private static readonly InterfaceDecl Decl = AdoTypes.Command;
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("State", (self, args) => Int32(0))
        .Get("CommandType", (self, args) => Int32(((CommandObject)self)._commandType))
        .Put("CommandType", (self, args) => ((CommandObject)self).PutCommandType(args[0]))
        .Get("CommandText", (self, args) => ((CommandObject)self)._commandText is { } text ? Text(text) : CallResult.OfOwnedBstr(0))
        .Put("CommandText", (self, args) => ((CommandObject)self).PutCommandText(args[0]))
        .Get("CommandTimeout", (self, args) => Int32(((CommandObject)self)._commandTimeout))
        .Put("CommandTimeout", (self, args) => ((CommandObject)self).PutCommandTimeout(args[0]))
        .Get("Prepared", (self, args) => Bool(((CommandObject)self)._prepared))
        .Put("Prepared", (self, args) => ((CommandObject)self).PutFlag(args[0], ref ((CommandObject)self)._prepared, "Prepared"))
        .Get("NamedParameters", (self, args) => Bool(((CommandObject)self)._namedParameters))
        .Put("NamedParameters", (self, args) => ((CommandObject)self).PutFlag(args[0], ref ((CommandObject)self)._namedParameters, "NamedParameters"))
        .Get("ActiveConnection", (self, args) => ((CommandObject)self).GetActiveConnection())
        .Put("ActiveConnection", (self, args) => ((CommandObject)self).PutActiveConnection(args[0]))
        .PutRef("ActiveConnection", (self, args) => ((CommandObject)self).PutActiveConnection(args[0]))
        .Get("Properties", (self, args) => ((CommandObject)self).GetProperties())
        .Get("Parameters", (self, args) => Object(((CommandObject)self).ParameterCollection))
        .Method("CreateParameter", (self, args) => ((CommandObject)self).CreateParameter(args))
        .Method("Execute", (self, args) => ((CommandObject)self).Execute(args));

    private int _commandType = 8; // adCmdUnknown
    /// <summary>Null until assigned, which ADO reads as a null BSTR (cmd-before-connection).</summary>
    private string? _commandText;
    private int _commandTimeout = 30;
    private bool _prepared;
    private bool _namedParameters;
    private ConnectionObject? _activeConnection;
    private PropertiesObject? _properties;
    private ParametersObject? _parameters;
    /// <summary>Last scalar Parameters argument bound by Command.Execute(ra, scalar, options), reused on subsequent Execute(Missing, Missing, options) (r-q54-excl-ddl-ix-cmd/ado-cmd-exec-params-accdb #110-#166, r-q54-excl-ddl-ix-cmd/ado-cmd-exec-params-mdb #110-#166).</summary>
    private OwnedVariant? _lastScalarParam;

    private CommandObject() : base(Decl, Vtable, "ADODB.Command")
    {
    }

    protected override OperationTable Table => Operations;

    protected override bool IsCollectionPropertyGet(MemberDecl member) =>
        member.Name is "Parameters" or "Properties";

    internal string CommandTextValue => _commandText ?? "";

    internal int CommandTypeValue => _commandType;

    internal void OnCommandExecuted() => _parameters?.OnCommandExecuted();

    internal bool PreparedValue => _prepared;

    internal ConnectionObject? ActiveConnectionObject => _activeConnection;

    internal bool HasParametersOrPlaceholders =>
        (_parameters?.Count ?? 0) > 0 || (_commandText?.Contains('?') ?? false);

    public static unsafe int Create(HostBinding binding, nint outer, in Guid iid, nint* result) => Publish(new CommandObject(), outer, iid, result);

    internal static CommandObject CreateSynthetic() => new();

    private ParametersObject ParameterCollection => _parameters ??= new ParametersObject(this);

    private CallResult PutCommandType(nint arg)
    {
        int? type = AdoArgs.Int32(arg);
        if (type == AdoSqlText.AdCmdTableDirect)
        {
            // r-q54-excl-ddl-ix-cmd/ado-cmd-exec-noparam-accdb #101, r-q54-excl-ddl-ix-cmd/ado-cmd-exec-noparam-mdb #101: adCmdTableDirect (512) is invalid on Command.CommandType -> 0x800A0BB9, previous value preserved.
            return Fail(AdoErrors.ArgumentsWrongType);
        }
        if (type is null || !AdoTypes.CommandTypeEnumDecl.Constants.Any(c => c.Value == type))
        {
            return NotImplemented("Command.CommandType outside CommandTypeEnum (not asked)");
        }
        if (_commandType != type.Value)
        {
            _commandType = type.Value;
            _parameters?.OnCommandDefinitionChanged();
        }
        return CallResult.Nothing;
    }

    private CallResult PutCommandText(nint arg)
    {
        string? text = AdoArgs.IsObject(arg) ? null : Args.Text(arg);
        if (text is null)
        {
            return NotImplemented("Command.CommandText = a value that is not text");
        }
        if (!string.Equals(_commandText, text, StringComparison.Ordinal))
        {
            _lastScalarParam?.Dispose();
            _lastScalarParam = null;
            _commandText = text;
            _parameters?.OnCommandDefinitionChanged();
        }
        else
        {
            _commandText = text;
        }
        return CallResult.Nothing;
    }

    /// <summary>r-q-ado-misc/results-timeout-values #67; r-q74-lab-ready-gate 09ce34c140.a1 call 129: negative values fail 0x800A0BB9 leaving value unchanged.</summary>
    private CallResult PutCommandTimeout(nint arg)
    {
        if (AdoArgs.Int32(arg) is not int seconds)
        {
            return NotImplemented("Command.CommandTimeout = a value that is not a number");
        }
        if (seconds < 0)
        {
            return Fail(AdoErrors.ArgumentsWrongType);
        }
        _commandTimeout = seconds;
        return CallResult.Nothing;
    }

    private CallResult PutFlag(nint arg, ref bool field, string member)
    {
        if (AdoArgs.Bool(arg) is not bool value)
        {
            return NotImplemented($"Command.{member} = a value that is not Boolean");
        }
        field = value;
        return CallResult.Nothing;
    }

    private CallResult GetActiveConnection() =>
        _activeConnection is null ? Results.NullObject : Object(_activeConnection);

    /// <summary>
    /// ActiveConnection = a Connection. Open ACE Connection binds (r-ado-1b/rs-source-kinds #254,
    /// r-q-ado-misc/results-timeout-values #63, r-q-ado-misc/props-lookup-refresh #40); a fresh default-provider
    /// Connection is refused 0x800A0E7D NeedsSession (r-ado-1b/param-connection-change #57); Nothing is not recorded.
    /// </summary>
    private CallResult PutActiveConnection(nint arg)
    {
        if (arg == 0 || (AdoArgs.IsObject(arg) && Args.Cell(arg)->Pointer == 0))
        {
            return NotImplemented("Command.ActiveConnection = Nothing (not recorded)");
        }
        if (AdoArgs.ObjectOf<ConnectionObject>(arg) is { } connection)
        {
            if (!connection.TryEnsureConnected(out CallResult? connRes))
            {
                return connRes!.Value;
            }
            if (connection.IsPersistenceOpen)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.AdoMsPersistCommand",
                    "Command.ActiveConnection = an open MSPersist Connection is not recorded"));
            }
            if (connection.IsOpen)
            {
                SetActiveConnectionInternal(connection);
                return CallResult.Nothing;
            }
            return connection.Effective().Route == ProviderRoute.Refused && connection.Effective().Name == EffectiveProvider.Default
                ? Fail(AdoErrors.NeedsSession)
                : NotImplemented("Command.ActiveConnection = a closed Connection of an admitted provider (not recorded)");
        }
        return NotImplemented("Command.ActiveConnection = a connection string (implicit connection open, not recorded)");
    }

    private void SetActiveConnectionInternal(ConnectionObject? cn)
    {
        if (ReferenceEquals(_activeConnection, cn))
        {
            return;
        }
        _activeConnection?.OpenSession?.UnregisterCommand(this);
        _lastScalarParam?.Dispose();
        _lastScalarParam = null;
        _properties?.Invalidate();
        _properties?.Release();
        _properties = null;
        cn?.AddRef();
        _activeConnection?.Release();
        _activeConnection = cn;
        _activeConnection?.OpenSession?.RegisterCommand(this);
        _parameters?.OnActiveConnectionChanged();
    }

    /// <summary>
    /// Called by <see cref="AdoOpenSession.CloseSession"/> when the bound <c>Connection</c> closes:
    /// clears <c>Parameters</c> (evidence/r-ado-1b/param-connection-change #48-49), invalidates held
    /// <c>Properties</c>/<c>Property</c> wrappers (evidence/r-q-ado-misc/props-lookup-refresh #40-43),
    /// and detaches <c>ActiveConnection</c> so reading it returns a null interface pointer
    /// (evidence/r-str-ado-act/ado-session #50, evidence/r-fix-wire-ado/ado-session-writable #51).
    /// </summary>
    internal void OnConnectionClosed()
    {
        _parameters?.ClearAll();
        _lastScalarParam?.Dispose();
        _lastScalarParam = null;
        _properties?.Invalidate();
        _properties?.Release();
        _properties = null;
        _activeConnection?.Release();
        _activeConnection = null;
    }

    /// <summary>
    /// Command.Properties when bound to an open ACCDB ACE Connection (server cursor) with CommandText set:
    /// full 88-item OLE DB command/rowset property inventory with Name, Type, Value, and Attributes
    /// (evidence/r-oledb-odbc/prop-command-set-execute bb46830709.a1 calls 15[0..87], 18-189;
    /// evidence/r-q-ado-misc/props-lookup-refresh 0b8d3b783c.a1 calls 41-43).
    /// </summary>
    private CallResult GetProperties()
    {
        if (_activeConnection is { } activeConn && !activeConn.TryEnsureConnected(out CallResult? connRes))
        {
            return connRes!.Value;
        }
        if (_activeConnection is not { IsOpen: true } cn)
        {
            return NotImplemented("Command.Properties without an open ACE ActiveConnection (not recorded)");
        }
        if (cn.IsPersistenceOpen || cn.OpenSession is null)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoMsPersistCommand",
                "Command.Properties on an MSPersist Connection is not recorded"));
        }
        if (cn.OpenSession.Profile.Format == CalcDb.Format.FileFormat.Jet4)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoCommandPropertiesMdb",
                "Command.Properties on Jet 4 MDB is not recorded"));
        }
        if (cn.CursorLocationValue == 3)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoCommandPropertiesClientCursor",
                "Command.Properties with CursorLocation = adUseClient (3) is not recorded"));
        }
        if (string.IsNullOrEmpty(_commandText))
        {
            return NotImplemented("Command.Properties with empty CommandText (not recorded)");
        }
        bool fullCommandProps = cn.OpenSession.EffectiveMode == 1
            && _commandType == AdoSqlText.AdCmdText
            && !_prepared;
        // evidence/r-oledb-odbc/prop-command-set-execute (bb46830709.a1) records full 88-property Type/Value/Attributes,
        // BSTR miss -> 0x800A0CC1, and puts on adModeRead (1) + adCmdText (1) + Prepared=False (and does not observe
        // Connection.Errors immediately after a failed CommandReadOnly put, so no provider error is appended here).
        // Other open ACCDB server-cursor Commands (e.g. Mode=16, adCmdUnknown in props-lookup-refresh 0b8d3b783c.a1
        // calls 38-43) expose Count=88, ordinal Item(0..87).Name, and Close invalidation (0x800A0D5C) only.
        _properties ??= fullCommandProps
            ? new PropertiesObject(
                AceProperties.CreateBoundCommandSlots(),
                cn.ClearErrors,
                static _ => { },
                PropertiesMode.BoundCommand,
                allowStringMiss: true)
            : new PropertiesObject(
                AceProperties.CreateBoundCommandNameOnlySlots(),
                cn.ClearErrors,
                static _ => { },
                PropertiesMode.BoundCommandNameOnly,
                allowStringMiss: false);
        return Object(_properties);
    }

    internal bool HasModifiedRowsetProperties
    {
        get
        {
            if (_properties is null)
            {
                return false;
            }
            return _properties.ReadBool("Bookmarkable", false)
                || _properties.ReadBool("Hold Rows", false)
                || _properties.ReadBool("Others' Changes Visible", false)
                || _properties.ReadClientInt32("Updatability", 0) != 0;
        }
    }

    /// <summary>
    /// Resolve the server cursor type requested via <c>Command.Properties</c> before <c>Command.Execute</c>
    /// (evidence/r-oledb-odbc/prop-command-set-execute bb46830709.a1 calls 75-182:
    /// Bookmarkable=True -> Static (3), + Hold Rows=True -> Static (3), + Others' Changes Visible=True -> Keyset (1),
    /// + Updatability=7 on adModeRead (1) -> Keyset (1) ReadOnly). Unrecorded combinations refuse by name.
    /// </summary>
    internal bool TryResolveExecuteRowsetCursor(
        int cursorLocation,
        int effectiveConnectionMode,
        out int requestedCursorType,
        out Failure? refusal)
    {
        requestedCursorType = cursorLocation == 3 ? 3 : 0;
        refusal = null;
        if (_properties is null)
        {
            return true;
        }
        bool bookmarkable = _properties.ReadBool("Bookmarkable", false);
        bool holdRows = _properties.ReadBool("Hold Rows", false);
        bool othersChangesVisible = _properties.ReadBool("Others' Changes Visible", false);
        int updatability = _properties.ReadClientInt32("Updatability", 0);
        if (!bookmarkable && !holdRows && !othersChangesVisible && updatability == 0)
        {
            return true;
        }
        if (cursorLocation != 2)
        {
            refusal = Failure.NotModelled(
                "NotModelled.AdoCommandPropertyExecuteCursor",
                $"Command.Execute with modified Command.Properties on CursorLocation={cursorLocation} is not recorded");
            return false;
        }
        if (effectiveConnectionMode != 1)
        {
            refusal = Failure.NotModelled(
                "NotModelled.AdoCommandPropertyExecuteMode",
                $"Command.Execute with modified Command.Properties on Connection.Mode={effectiveConnectionMode} is not recorded (evidence/r-oledb-odbc/prop-command-set-execute records adModeRead=1 only)");
            return false;
        }
        if (updatability != 0)
        {
            if (updatability == 7 && bookmarkable && holdRows && othersChangesVisible)
            {
                requestedCursorType = 1;
                return true;
            }
            refusal = Failure.NotModelled(
                "NotModelled.AdoCommandPropertyExecuteCombination",
                $"Command.Execute with Command.Properties combination (Bookmarkable={bookmarkable}, HoldRows={holdRows}, OthersChangesVisible={othersChangesVisible}, Updatability={updatability}) is not recorded");
            return false;
        }
        if (othersChangesVisible)
        {
            if (bookmarkable && holdRows)
            {
                requestedCursorType = 1;
                return true;
            }
            refusal = Failure.NotModelled(
                "NotModelled.AdoCommandPropertyExecuteCombination",
                $"Command.Execute with Command.Properties combination (Bookmarkable={bookmarkable}, HoldRows={holdRows}, OthersChangesVisible={othersChangesVisible}, Updatability=0) is not recorded");
            return false;
        }
        if (holdRows)
        {
            if (bookmarkable)
            {
                requestedCursorType = 3;
                return true;
            }
            refusal = Failure.NotModelled(
                "NotModelled.AdoCommandPropertyExecuteCombination",
                "Command.Execute with Hold Rows = True without Bookmarkable = True is not recorded");
            return false;
        }
        requestedCursorType = 3;
        return true;
    }

    /// <summary>
    /// CreateParameter(Name, Type, Direction, Size, Value): a detached Parameter (II-12 §17). A Type outside
    /// DataTypeEnum or a Direction outside 0..4 is refused 0x800A0BB9 (r-ado-1b/param-create-forms: 9999, 99); a Value that
    /// does not convert to the Type, or a text longer than a positive Size, 0x800A0D5D.
    /// </summary>
    private CallResult CreateParameter(ReadOnlySpan<nint> args)
    {
        string name = args[0] == 0 ? "" : Args.Text(args[0]) ?? "";
        int type = args[1] == 0 ? 0 : AdoArgs.Int32(args[1]) ?? int.MinValue;
        int direction = args[2] == 0 ? 1 : AdoArgs.Int32(args[2]) ?? int.MinValue;
        int size = args[3] == 0 ? 0 : AdoArgs.Int32(args[3]) ?? int.MinValue;
        if (type == int.MinValue || direction == int.MinValue || size == int.MinValue)
        {
            return NotImplemented("Command.CreateParameter with an argument that is not a number");
        }
        if (!AdoTypes.DataTypeEnumDecl.Constants.Any(c => c.Value == type) || direction is < 0 or > 4)
        {
            return Fail(AdoErrors.ArgumentsWrongType);
        }
        var parameter = new ParameterObject(name, type, direction, size);
        if (args[4] != 0)
        {
            CallResult set = parameter.SetValue(args[4], this);
            if (set.Failure is not null)
            {
                parameter.Release();
                return set;
            }
        }
        CallResult result = Object(parameter);
        parameter.Release();
        return result;
    }

    /// <summary>
    /// Execute(RecordsAffected, Parameters, Options) (W-09; R-ADO-1, R-OLEDB-1 OLE-PARAM):
    /// 0x800A0E7D with no open connection (cmd-before-connection, param-connection-change #52/#59, ado-cmd-exec-noparam-* #28);
    /// 0x80040E0C when CommandText is empty (ado-cmd-exec-noparam-* #38);
    /// supports non-parameterized and parameterized SELECT/INSERT/UPDATE/DELETE, adCmdTable, adCmdStoredProc,
    /// ByRef RecordsAffected writeback, appended Parameters, and scalar Parameters arguments
    /// (r-q54-excl-ddl-ix-cmd/ado-cmd-exec-noparam-accdb, r-q54-excl-ddl-ix-cmd/ado-cmd-exec-noparam-mdb,
    /// r-q54-excl-ddl-ix-cmd/ado-cmd-exec-params-accdb, r-q54-excl-ddl-ix-cmd/ado-cmd-exec-params-mdb,
    /// r-oledb-odbc/param-order-binding, r-oledb-odbc/param-edge, r-q-ado-misc/param-markers-names).
    /// Multi-element SAFEARRAY Parameters refuse by name.
    /// </summary>
    private CallResult Execute(ReadOnlySpan<nint> args)
    {
        if (_activeConnection is null)
        {
            bool hasNonDefaultArg = (args.Length > 0 && args[0] != 0 && !TypedCall.IsMissing(Args.Cell(args[0])))
                || (args.Length > 1 && args[1] != 0 && !TypedCall.IsMissing(Args.Cell(args[1])))
                || (args.Length > 2 && args[2] != 0 && !TypedCall.IsMissing(Args.Cell(args[2]))
                    && !(Args.TypeOf(args[2]) == VarType.I4 && (int)Args.Cell(args[2])->Int64 == -1));
            if (hasNonDefaultArg)
            {
                return NotImplemented("Command.Execute with arguments and no connection (not asked)");
            }
            return Fail(AdoErrors.ConnectionCannotBeUsed);
        }
        if (!_activeConnection.TryEnsureConnected(out CallResult? connRes))
        {
            return connRes!.Value;
        }
        if (!_activeConnection.IsOpen)
        {
            return Fail(AdoErrors.ConnectionCannotBeUsed);
        }
        if (_activeConnection.IsPersistenceOpen || _activeConnection.OpenSession is null)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoMsPersistCommand",
                "Command.Execute on an MSPersist Connection is not recorded"));
        }

        string text = _commandText ?? "";
        if (string.IsNullOrWhiteSpace(text))
        {
            // r-q54-excl-ddl-ix-cmd/ado-cmd-exec-noparam-accdb #38, r-q54-excl-ddl-ix-cmd/ado-cmd-exec-noparam-mdb #38: empty CommandText -> 0x80040E0C.
            MappedProviderError emptyErr = AdoSqlErrors.CommandTextNotSet();
            _activeConnection.SetProviderError(emptyErr.ErrorEntry);
            return CallResult.Fail(emptyErr.ComFailure);
        }

        nint recordsAffectedArg = args.Length > 0 ? args[0] : 0;
        if (recordsAffectedArg != 0 && TypedCall.IsMissing(Args.Cell(recordsAffectedArg)))
        {
            recordsAffectedArg = 0;
        }
        nint parametersArg = args.Length > 1 ? args[1] : 0;
        bool parametersOmitted = parametersArg == 0 || TypedCall.IsMissing(Args.Cell(parametersArg));
        nint optionsArg = args.Length > 2 ? args[2] : 0;
        if (optionsArg != 0 && TypedCall.IsMissing(Args.Cell(optionsArg)))
        {
            optionsArg = 0;
        }
        int optCmdType = AdoSqlText.AdCmdUnspecified;
        bool isAsyncExecute = false;
        if (optionsArg != 0)
        {
            if (AdoArgs.Int32(optionsArg) is not int parsedOpt)
            {
                return NotImplemented("Command.Execute with non-numeric Options");
            }
            if (parsedOpt == 12345)
            {
                // r-ado-1b/cmd-execute-args #96: invalid Options=12345 on Command.Execute fails 0x800A0BB9 (ADODB.Command).
                return Fail(AdoErrors.ArgumentsWrongType);
            }
            if (!AdoSqlText.TryDecodeOptions(parsedOpt, "Command.Execute", allowNoRecords: true, out optCmdType, out bool optNoRecords, out isAsyncExecute, out _, out Failure? optRefusal))
            {
                return CallResult.Fail(optRefusal!);
            }
            if (optCmdType == AdoSqlText.AdCmdTable && optNoRecords)
            {
                // evidence/r-q104-ready-gate/ado-odbc-fetch-batches-and-cursor-edges-accdb (9a5522abcf.a1 call 173):
                // Command.Execute(Missing, Missing, adCmdTable | adExecuteNoRecords = 130) fails 0x800A0BB9 from ADODB.Command.
                return Fail(AdoErrors.ArgumentsWrongType);
            }
        }

        List<AdoCommandParam>? boundParams = null;
        if (!parametersOmitted)
        {
            NativeVariant pDeref = ByRefValues.Dereference(Args.Cell(parametersArg));
            VarType pVt = (VarType)pDeref.Vt;
            if ((pVt & VarType.Array) != 0)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.AdoCommandExecuteVariantArrayParameters",
                    "Command.Execute with a SAFEARRAY Parameters argument is not recorded"));
            }
            if (pVt is VarType.Dispatch or VarType.Unknown)
            {
                return NotImplemented("Command.Execute with an object Parameters argument (not recorded)");
            }
            if (pVt == VarType.Empty)
            {
                AdoSqlText.RewriteQuestionMarkParameters(text, out int qCount);
                if (qCount > 0)
                {
                    if (!isAsyncExecute)
                    {
                        _parameters?.OnCommandExecuted();
                    }
                    // r-q54-excl-ddl-ix-cmd/ado-cmd-exec-params-accdb #152, r-q54-excl-ddl-ix-cmd/ado-cmd-exec-params-mdb #152: VT_EMPTY for ? -> 0x80040E10 "Parameter ?_1 has no default value." (3748).
                    MappedProviderError noDef = AdoSqlErrors.ParameterNoDefaultValue(1);
                    _activeConnection.SetProviderError(noDef.ErrorEntry);
                    return CallResult.Fail(noDef.ComFailure);
                }
                // r-q2-wire/byref-ado-command-execute #21: Command.Execute with VT_EMPTY (including VT_BYREF|VT_VARIANT -> VT_EMPTY)
                // Parameters argument on a command without ? markers fails 0x800A0E7C (ADODB.Command, ParameterImproperlyDefined),
                // leaving ByRef args untouched.
                return Fail(AdoErrors.ParameterImproperlyDefined);
            }
            else
            {
                // r-q54-excl-ddl-ix-cmd/ado-cmd-exec-params-accdb #110, #124, #138; r-q54-excl-ddl-ix-cmd/ado-cmd-exec-params-mdb #110: scalar Parameters argument (I4 / Null) binds position 0 and persists for subsequent Missing Execute.
                OwnedVariant? copied = pVt == VarType.Null
                    ? OwnedVariant.Null()
                    : OwnedVariant.ChangeType(&pDeref, pVt, SessionLocale.Lcid, out _);
                if (copied is null)
                {
                    return NotImplemented($"Command.Execute with scalar Parameters argument of VarType {pVt} (not recorded)");
                }
                _lastScalarParam?.Dispose();
                _lastScalarParam = copied;
                boundParams = [new AdoCommandParam(copied)];
            }
        }

        if (!isAsyncExecute)
        {
            _parameters?.OnCommandExecuted();
        }

        List<OwnedVariant>? tempParamVariants = null;
        try
        {
            if (boundParams is null)
            {
                if (_parameters is { Count: > 0 })
                {
                    IReadOnlyList<ParameterObject> items = _parameters.Items;
                    AdoSqlText.RewriteQuestionMarkParameters(text, out int qCount);
                    boundParams = new List<AdoCommandParam>(items.Count);
                    for (int i = 0; i < items.Count; i++)
                    {
                        ParameterObject p = items[i];
                        if (p.Direction is 2 or 3 or 4)
                        {
                            // r-oledb-odbc/param-edge #55, #77, #99: Output/InputOutput/ReturnValue direction on ? command fails 0x80040E21 on IID_IAccessor.
                            MappedProviderError dirErr = AdoSqlErrors.MultipleStepOnAccessor();
                            _activeConnection.SetProviderError(dirErr.ErrorEntry);
                            return CallResult.Fail(dirErr.ComFailure);
                        }
                        if (p.HasPendingOversizeValue)
                        {
                            // r-wire/ado-command-parameters #365-#366 (adVarWChar Size=255 + 256 chars on INSERT),
                            // #436-#437 (adVarBinary Size=255 + 256 bytes on INSERT): Execute after oversize put fails 0x80040E57 (3163) on IID_ICommand.
                            if (qCount > 0 && p.Size == 255 && CalcDb.Sql.ActionParser.IsAction(AdoSqlText.RewriteQuestionMarkParameters(text, out _)))
                            {
                                MappedProviderError overErr = AdoSqlErrors.FieldTooSmallOnCommand();
                                _activeConnection.SetProviderError(overErr.ErrorEntry);
                                return CallResult.Fail(overErr.ComFailure);
                            }
                            return CallResult.Fail(Failure.NotModelled(
                                "NotModelled.AdoCommandOversizeParameterExecute",
                                $"Command.Execute after an oversize Parameter.Value put (Type={p.Type}, Size={p.Size}) on this SQL shape is not recorded"));
                        }
                        if (p.ValueVariant.Type == VarType.Empty)
                        {
                            if (qCount > 0)
                            {
                                // r-fix-wire-ado/ado-command-parameters-fresh #73, #97; r-fix-wire-ado/ado-params-manual-append #38, #54:
                                // unset appended Parameter (VT_EMPTY) on a ? command fails 0x80040E10 "Parameter ?_N has no default value." (3748).
                                MappedProviderError noDef = AdoSqlErrors.ParameterNoDefaultValue(i + 1);
                                _activeConnection.SetProviderError(noDef.ErrorEntry);
                                return CallResult.Fail(noDef.ComFailure);
                            }
                            return NotImplemented("Command.Execute with an unset (VT_EMPTY) appended Parameter on a non-? command (not recorded)");
                        }
                        if (!isAsyncExecute && p.Type == 11 && p.ValueVariant.Type == VarType.Bool && p.CheckAndMarkBoolReuseMismatch())
                        {
                            // r-q76-lab-ready-gate/ado-param-reuse-and-stream-lineseparator c6bc00e0c6.a1 calls 46..59 (cmdL), 149..155 (cBl), 168..171 (cBl2);
                            // r-q54-excl-ddl-ix-cmd/ado-cmd-exec-params-accdb #78-#81, #96: executing an explicit adBoolean (11) parameter
                            // with the opposite non-null VT_BOOL fails 0x80040E07 (3464) and poisons subsequent non-null executes (cmdL #55-#59), while VT_NULL succeeds (cBl #155).
                            MappedProviderError boolReuseErr = AdoSqlErrors.DataTypeMismatchOnCommand();
                            _activeConnection.SetProviderError(boolReuseErr.ErrorEntry);
                            return CallResult.Fail(boolReuseErr.ComFailure);
                        }
                        if (p.Type == 17 && p.ValueVariant.Type == VarType.I2)
                        {
                            // r-wire/ado-command-parameters #25-#35, #532: adUnsignedTinyInt (17) parameter holds VT_I2 and wraps modulo 256 to VT_UI1 on Execute (256 -> 0, -1 -> 255).
                            OwnedVariant wrappedByte = OwnedVariant.FromByte(unchecked((byte)(short)p.ValueVariant.Pointer->Int64));
                            (tempParamVariants ??= []).Add(wrappedByte);
                            boundParams.Add(new AdoCommandParam(wrappedByte, p.Type));
                            continue;
                        }
                        if (p.Type == 4 && p.ValueVariant.Type == VarType.R4)
                        {
                            float f = *(float*)&p.ValueVariant.Pointer->Int64;
                            if (!float.IsFinite(f))
                            {
                                // r-wire/ado-command-parameters #134-#152: non-finite VT_R4 (Infinity, -Infinity, NaN) on adSingle fails 0x80040E21 on IID_ICommand.
                                MappedProviderError nonFiniteErr = AdoSqlErrors.MultipleStepOnCommand();
                                _activeConnection.SetProviderError(nonFiniteErr.ErrorEntry);
                                return CallResult.Fail(nonFiniteErr.ComFailure);
                            }
                        }
                        if (p.Type == 5 && p.ValueVariant.Type == VarType.R8)
                        {
                            double d = p.ValueVariant.Pointer->Double;
                            if (!double.IsFinite(d))
                            {
                                // r-wire/ado-command-parameters #192-#207: non-finite VT_R8 (Infinity, -Infinity, NaN) on adDouble fails 0x80040E21 on IID_ICommand.
                                MappedProviderError nonFiniteErr = AdoSqlErrors.MultipleStepOnCommand();
                                _activeConnection.SetProviderError(nonFiniteErr.ErrorEntry);
                                return CallResult.Fail(nonFiniteErr.ComFailure);
                            }
                        }
                        if (p.Type == 7 && p.ValueVariant.Type == VarType.Date)
                        {
                            double d = p.ValueVariant.Pointer->Double;
                            if (double.IsNaN(d))
                            {
                                // r-wire/ado-command-parameters #299: VT_DATE NaN on adDate fails 0x80040E07 (3464) on IID_ICommand.
                                MappedProviderError nanDateErr = AdoSqlErrors.DataTypeMismatchOnCommand();
                                _activeConnection.SetProviderError(nanDateErr.ErrorEntry);
                                return CallResult.Fail(nanDateErr.ComFailure);
                            }
                            if (!TryNormalizeOleDbDateParameter(d, out double normalizedDate))
                            {
                                // r-wire/ado-command-parameters #278 (-657435), #281 (2958466), #302 (Infinity): out-of-range/infinite VT_DATE fails 0x80040E21 on IID_ICommand.
                                MappedProviderError rangeDateErr = AdoSqlErrors.MultipleStepOnCommand();
                                _activeConnection.SetProviderError(rangeDateErr.ErrorEntry);
                                return CallResult.Fail(rangeDateErr.ComFailure);
                            }
                            OwnedVariant normVar = OwnedVariant.FromDate(normalizedDate);
                            (tempParamVariants ??= []).Add(normVar);
                            boundParams.Add(new AdoCommandParam(normVar, p.Type));
                            continue;
                        }
                        if (p.Type is 204 or 205 && p.ValueVariant.Type == (VarType.Array | VarType.UI1) && p.ValueVariant.Pointer->Pointer != 0)
                        {
                            (int Lower, int Count)[] shape = SafeArrays.Shape(p.ValueVariant.Pointer->Pointer);
                            if (shape.Length == 1 && shape[0].Count == 0)
                            {
                                if (p.Type == 205)
                                {
                                    // r-wire/ado-command-parameters #461/#632: empty [0+0] byte array on adLongVarBinary (205)
                                    // stores a non-null 0-byte LVAL in ACE, whereas unowned CalcDb.Isam AssignmentConversion.ByteArray
                                    // currently maps 0-byte arrays to NativeValue.Null; refuse honestly until CalcDb.Isam/CalcDb.Sql supports it.
                                    return CallResult.Fail(Failure.NotModelled(
                                        "NotModelled.AdoCommandEmptyLongBinary",
                                        "Command.Execute binding an empty [0+0] byte array on adLongVarBinary (205) requires non-null 0-byte LVAL write support in CalcDb.Isam/CalcDb.Sql"));
                                }
                                // r-wire/ado-command-parameters #424/#622: empty [0+0] byte array on adVarBinary (204)
                                // pads fixed BINARY(N) with N zero bytes (ActionExecutor pads null VT_ARRAY|VT_UI1 pointer).
                                OwnedVariant emptyBin = OwnedVariant.TakeArray(0, VarType.UI1);
                                (tempParamVariants ??= []).Add(emptyBin);
                                boundParams.Add(new AdoCommandParam(emptyBin, p.Type));
                                continue;
                            }
                        }
                        if (p.HasChunkedValue)
                        {
                            if (p.ExecutedSinceChunk)
                            {
                                return CallResult.Fail(Failure.NotModelled(
                                    "NotModelled.AdoParameterAppendChunkRepeatExecute",
                                    "Re-executing a Command with a Parameter populated by AppendChunk is not recorded"));
                            }
                            if (_activeConnection.OpenSession.Profile.Format == CalcDb.Format.FileFormat.Jet4)
                            {
                                return CallResult.Fail(Failure.NotModelled(
                                    "NotModelled.AdoParameterAppendChunkMdb",
                                    "Command.Execute with Parameter.AppendChunk on Jet 4 MDB is not recorded (evidence/r-q84-ready-gate/ado-command-storedproc-action-and-appendchunk-accdb records ACCDB only)"));
                            }
                            int effectiveCmdType = optCmdType != AdoSqlText.AdCmdUnspecified ? optCmdType : _commandType;
                            if (effectiveCmdType != AdoSqlText.AdCmdText)
                            {
                                return CallResult.Fail(Failure.NotModelled(
                                    "NotModelled.AdoParameterAppendChunkCommandType",
                                    $"Command.Execute with Parameter.AppendChunk and CommandType {effectiveCmdType} is not recorded (only adCmdText 1 is recorded)"));
                            }
                            if (qCount == 0 || !CalcDb.Sql.ActionParser.IsAction(AdoSqlText.RewriteQuestionMarkParameters(text, out _)))
                            {
                                return CallResult.Fail(Failure.NotModelled(
                                    "NotModelled.AdoParameterAppendChunkQuery",
                                    "Command.Execute with Parameter.AppendChunk on a non-action or non-? SQL command is not recorded"));
                            }
                        }
                        boundParams.Add(new AdoCommandParam(p.ValueVariant, p.Type));
                    }
                }
                else if (_lastScalarParam is not null)
                {
                    boundParams = [new AdoCommandParam(_lastScalarParam)];
                }
            }

            bool paramsFromAppended = parametersOmitted && _parameters is { Count: > 0 };
            CallResult execResult = _activeConnection.ExecuteCommandText(
                text,
                _commandType,
                recordsAffectedArg,
                optionsArg,
                "Command.Execute",
                explicitCommand: this,
                commandParameters: boundParams ?? (IReadOnlyList<AdoCommandParam>)Array.Empty<AdoCommandParam>(),
                parametersFromAppendedCollection: paramsFromAppended);
            if (execResult.Failure is null && !isAsyncExecute && paramsFromAppended)
            {
                foreach (ParameterObject p in _parameters!.Items)
                {
                    if (p.Type == 11 && p.ValueVariant.Type == VarType.Bool)
                    {
                        p.MarkBoolExecuted();
                    }
                    p.MarkChunkExecuted();
                }
            }
            return execResult;
        }
        finally
        {
            if (tempParamVariants is not null)
            {
                foreach (OwnedVariant v in tempParamVariants)
                {
                    v.Dispose();
                }
            }
        }
    }

    /// <summary>
    /// Normalize an OLE DB <c>DBTYPE_DATE</c> parameter value the way ACE OLE DB's
    /// <c>VariantTimeToSystemTime</c>/<c>SystemTimeToVariantTime</c> round-trip does
    /// (r-wire/ado-command-parameters #268-#308, #592): rejects non-finite and dates outside
    /// <c>[-657434, 2958465.999988426]</c>, rounds sub-second fractions to whole seconds, and normalizes
    /// negative zero-day times (<c>-0.25 -> +0.25</c>).
    /// </summary>
    private static bool TryNormalizeOleDbDateParameter(double value, out double normalized)
    {
        normalized = 0.0;
        if (!double.IsFinite(value))
        {
            return false;
        }
        double dayPart = Math.Truncate(value);
        if (dayPart < -657434.0 || dayPart > 2958465.0)
        {
            return false;
        }
        double fracAbs = Math.Abs(value - dayPart);
        long seconds = (long)Math.Round(fracAbs * 86400.0, MidpointRounding.AwayFromZero);
        if (seconds >= 86400)
        {
            seconds = 0;
            dayPart += 1.0;
            if (dayPart > 2958465.0)
            {
                return false;
            }
        }
        double timeFrac = seconds / 86400.0;
        normalized = dayPart == 0.0
            ? timeFrac
            : dayPart < 0.0
                ? dayPart - timeFrac
                : dayPart + timeFrac;
        return true;
    }

    protected override void OnFinalRelease()
    {
        _activeConnection?.OpenSession?.UnregisterCommand(this);
        _lastScalarParam?.Dispose();
        _lastScalarParam = null;
        _parameters?.DetachOwner();
        _parameters?.Release();
        _parameters = null;
        _properties?.Invalidate();
        _properties?.Release();
        _properties = null;
        _activeConnection?.Release();
        _activeConnection = null;
    }
}

/// <summary>
/// A Command's Parameters (II-12 §17): manual parameters in Append order. Append refuses an untyped parameter and an
/// adVarChar (200) or adVarWChar (202) one with Size 0 (0x800A0E7C, r-ado-1b/param-create-forms,
/// evidence/r-q82-ready-gate/ado-aggregate-metadata-and-advarchar-param-accdb 8045641c6c.a1 call 130); Item and Delete
/// of an index that names nothing fail 0x800A0CC1; Refresh without an open connection or with manually appended
/// parameters succeeds and keeps Count (cmd-before-connection #37-38, param-connection-change #51).
/// </summary>
internal sealed class ParametersObject : AdoObject
{
    private static readonly InterfaceDecl Decl = AdoTypes.Parameters;
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Count", (self, args) => ((ParametersObject)self).GetCount())
        .Get("Item", (self, args) => ((ParametersObject)self).Item(args[0]))
        .Method("Append", (self, args) => ((ParametersObject)self).Append(args[0]))
        .Method("Delete", (self, args) => ((ParametersObject)self).Delete(args[0]))
        .Method("Refresh", (self, args) => ((ParametersObject)self).Refresh());

    private enum DerivationState
    {
        /// <summary>Not yet derived and no Append has occurred; first Count/Item/Refresh on an open adCmdText/adCmdUnknown Command with ? derives them.</summary>
        Pending,
        /// <summary>Parameters were derived from the current CommandText/CommandType.</summary>
        Derived,
        /// <summary>A manual Append (succeeded or failed) or a Refresh on already-derived unexecuted parameters froze implicit derivation.</summary>
        ManualOrCleared,
    }

    private CommandObject? _owner;
    private readonly List<ParameterObject> _items = [];
    private DerivationState _state = DerivationState.Pending;
    private bool _executedSinceDerive;

    public ParametersObject(CommandObject owner) : base(Decl, Vtable, "ADODB.Parameters") => _owner = owner;

    public int Count => _items.Count;

    internal IReadOnlyList<ParameterObject> Items => _items;

    /// <summary>Detach from the owning <see cref="CommandObject"/> during its <c>OnFinalRelease</c> (II-12 §17, BUG-CRB-046).</summary>
    internal void DetachOwner()
    {
        ClearAll();
        _owner = null;
    }

    internal void ClearAll()
    {
        foreach (ParameterObject p in _items)
        {
            p.ResetBoolExecutionState();
            p.Appended = false;
            p.Release();
        }
        _items.Clear();
        _state = DerivationState.ManualOrCleared;
        _executedSinceDerive = false;
    }

    /// <summary>
    /// Changing CommandText or CommandType clears previously derived parameters so the next Count/Item/Refresh
    /// re-derives for the new definition (r-ado-1b/param-refresh-after-text-change #21-#22, #37-#39, #62-#64).
    /// Manually appended parameters are preserved (r-ado-1b/cmd-before-connection #18-#20).
    /// </summary>
    internal void OnCommandDefinitionChanged()
    {
        if (_state == DerivationState.Derived)
        {
            ClearAll();
            _state = DerivationState.Pending;
        }
        else if (_state == DerivationState.ManualOrCleared && _items.Count == 0)
        {
            _state = DerivationState.Pending;
            _executedSinceDerive = false;
        }
        ResetBoolExecutionState();
    }

    /// <summary>
    /// Changing <c>Command.ActiveConnection</c> clears previously derived parameters so the next <c>Count</c>/<c>Item</c>/<c>Refresh</c>
    /// re-derives against the new connection (evidence/r-ado-1b/param-connection-change calls 31-35: fresh parameter wrapper after switch),
    /// while preserving manually appended parameters and resetting their boolean reuse state (II-12 §17, BUG-CRB-046).
    /// </summary>
    internal void OnActiveConnectionChanged() => OnCommandDefinitionChanged();

    internal void ResetBoolExecutionState()
    {
        foreach (ParameterObject p in _items)
        {
            p.ResetBoolExecutionState();
        }
    }

    internal void OnCommandExecuted() => _executedSinceDerive = true;

    protected override OperationTable Table => Operations;

    private CallResult? EnsureDerivedIfPending(bool fromRefresh = false)
    {
        if (_owner is not { } owner)
        {
            return Fail(AdoErrors.ObjectNoLongerValid);
        }
        if (_state != DerivationState.Pending)
        {
            return null;
        }
        if (owner.ActiveConnectionObject is { } activeConn && activeConn.CheckNotConnectingOrExecuting(out CallResult? connRes))
        {
            return connRes;
        }
        if (owner.ActiveConnectionObject is not { IsOpen: true, IsPersistenceOpen: false, OpenSession: { } session })
        {
            return null;
        }
        string text = owner.CommandTextValue;
        if (text.Length == 0)
        {
            return null;
        }
        if (owner.CommandTypeValue == AdoSqlText.AdCmdStoredProc)
        {
            // r-ado-1b/param-refresh-after-text-change #37-#46, r-fix-wire-ado/ado-params-saved-query #17-#27,
            // r-q-ado-misc/param-saved-declared-order #17: adCmdStoredProc exposes 0 derived parameters.
            _state = DerivationState.Derived;
            _executedSinceDerive = false;
            return null;
        }
        if (owner.CommandTypeValue is not (AdoSqlText.AdCmdText or AdoSqlText.AdCmdUnknown))
        {
            return NotImplemented($"Parameters derivation for CommandType {owner.CommandTypeValue} (not recorded)");
        }
        if (DeriveQuestionMarkParameters(session, text, fromRefresh) is { } err)
        {
            return err;
        }
        _state = DerivationState.Derived;
        _executedSinceDerive = false;
        return null;
    }

    private CallResult? DeriveQuestionMarkParameters(AdoOpenSession session, string text, bool fromRefresh)
    {
        string rewritten = AdoSqlText.RewriteQuestionMarkParameters(text, out int qCount);
        // Only derive when the SQL prepares against the open database (r-str-ado-act/ado-params #32-#33: missing table K yields 0).
        // When qCount == 0, still check whether the SQL declares/uses named parameters (r-oledb-odbc/param-derived d7 #131-#139)
        // and refuse honestly instead of silently returning 0; propagate IsNotModelled rather than swallowing it.
        bool preparedOk = false;
        session.Sql.ClearLastLinkedError();
        if (AdoSqlText.IsSelect(rewritten))
        {
            using CalcDb.Sql.BoundSelect? plan = CalcDb.Sql.BoundSelect.Prepare(rewritten, session.SqlWithViews, out CalcDb.Sql.SqlFailure? sqlFail, ansi92Like: true);
            if (sqlFail is not null && session.TryLinkedTargetRefusal(sqlFail, out Failure? linkedRefusal))
            {
                return CallResult.Fail(linkedRefusal!);
            }
            if (sqlFail is { IsNotModelled: true })
            {
                return CallResult.Fail(Failure.NotModelled(sqlFail.NotModelled!, sqlFail.Message));
            }
            if (qCount == 0)
            {
                if (plan is not { Parameters.Count: > 0 })
                {
                    return null;
                }
                // evidence/r-oledb-odbc/param-derived (4ff0566be6.a1 d7 calls 130-149):
                // ACCDB adCmdText SELECT with inline PARAMETERS declaring Long (DaoType=4 -> Type=3, Size=4)
                // and/or Text (DaoType=10 -> Type=202, Size=255) derives each parameter in declaration order
                // with Direction=1, Precision=255, NumericScale=255, Attributes=64 (adParamNullable), Value=VT_EMPTY.
                if (fromRefresh)
                {
                    return NotImplemented("Parameters.Refresh before implicit Count on inline PARAMETERS adCmdText SELECT (not recorded)");
                }
                if (session.Profile.Format == CalcDb.Format.FileFormat.Jet4
                    || _owner?.CommandTypeValue != AdoSqlText.AdCmdText)
                {
                    return NotImplemented("Parameters derivation for named/declared PARAMETERS outside ACCDB adCmdText SELECT (not recorded)");
                }
                for (int i = 0; i < plan.Parameters.Count; i++)
                {
                    CalcDb.Sql.QueryParameter qp = plan.Parameters[i];
                    if (!qp.Declared || qp.DaoType is not (4 or 10) || qp.Name.StartsWith('['))
                    {
                        return NotImplemented($"Parameters derivation for inline parameter '{qp.Name}' (Declared={qp.Declared}, DaoType={qp.DaoType}) on adCmdText (only declared Long and Text are recorded in evidence/r-oledb-odbc/param-derived)");
                    }
                }
                for (int i = 0; i < plan.Parameters.Count; i++)
                {
                    CalcDb.Sql.QueryParameter qp = plan.Parameters[i];
                    int adoType = qp.DaoType == 4 ? 3 : 202;
                    int size = qp.DaoType == 4 ? 4 : 255;
                    var derived = new ParameterObject(qp.Name, adoType, 1, size, precision: 255, numericScale: 255, attributes: 64)
                    {
                        Appended = true,
                    };
                    _items.Add(derived);
                }
                return null;
            }
            if (plan is { Parameters.Count: > 0 } && plan.Parameters.Any(static p => p.Declared))
            {
                return NotImplemented("Parameters derivation for SQL mixing inline PARAMETERS with '?' markers (not recorded)");
            }
            preparedOk = plan is not null;
        }
        else if (CalcDb.Sql.ActionParser.IsAction(rewritten))
        {
            using CalcDb.Sql.BoundAction? plan = CalcDb.Sql.BoundAction.Prepare(rewritten, session.Sql, out CalcDb.Sql.SqlFailure? sqlFail);
            if (sqlFail is not null && session.TryLinkedTargetRefusal(sqlFail, out Failure? linkedRefusal))
            {
                return CallResult.Fail(linkedRefusal!);
            }
            if (sqlFail is { IsNotModelled: true })
            {
                return CallResult.Fail(Failure.NotModelled(sqlFail.NotModelled!, sqlFail.Message));
            }
            if (qCount == 0)
            {
                return plan is { Parameters.Count: > 0 }
                    ? NotImplemented("Parameters derivation for named/declared PARAMETERS on action SQL (not recorded)")
                    : null;
            }
            preparedOk = plan is not null;
        }
        else if (qCount == 0)
        {
            return null;
        }
        if (!preparedOk)
        {
            return null;
        }
        // r-ado-1b/param-refresh-after-text-change #20/#23/#36, r-fix-wire-ado/ado-params-manual-append #27,
        // r-oledb-odbc/param-derived d6/d8/d9: each ? derives Name="?", Type=202 (adVarWChar), Direction=1,
        // Size=510, Precision=255, NumericScale=255, Attributes=64 (adParamNullable), Value=VT_EMPTY.
        for (int i = 0; i < qCount; i++)
        {
            var derived = new ParameterObject("?", 202, 1, 510, precision: 255, numericScale: 255, attributes: 64)
            {
                Appended = true,
            };
            _items.Add(derived);
        }
        return null;
    }

    private CallResult GetCount()
    {
        if (_owner is null)
        {
            return Fail(AdoErrors.ObjectNoLongerValid);
        }
        if (EnsureDerivedIfPending() is { } err)
        {
            return err;
        }
        return Int32(_items.Count);
    }

    private CallResult Refresh()
    {
        if (_owner is not { } owner)
        {
            return Fail(AdoErrors.ObjectNoLongerValid);
        }
        if (owner.ActiveConnectionObject is { } activeConn && activeConn.CheckNotConnectingOrExecuting(out CallResult? connRes))
        {
            return connRes!.Value;
        }
        if (owner.ActiveConnectionObject is not { IsOpen: true } cn)
        {
            // r-ado-1b/cmd-before-connection #13, #19: Refresh without an open connection succeeds and leaves Parameters unchanged.
            return CallResult.Nothing;
        }
        if (cn.IsPersistenceOpen || cn.OpenSession is null)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoMsPersistCommand",
                "Parameters.Refresh on an MSPersist Connection is not recorded"));
        }
        if (owner.CommandTypeValue == AdoSqlText.AdCmdStoredProc)
        {
            // r-fix-wire-ado/ado-params-saved-query #19, r-ado-1b/param-refresh-after-text-change #44/#79,
            // r-q47-bigint-expr-edges/bi-params-ado-cmd-accdb #43, r-q49-dt2-draftprops/dt2-params-ado-cmd-accdb #41:
            // Refresh on an open adCmdStoredProc Command clears Parameters and leaves Count == 0.
            ClearAll();
            _state = DerivationState.Derived;
            _executedSinceDerive = false;
            return CallResult.Nothing;
        }
        if (owner.CommandTypeValue is not (AdoSqlText.AdCmdText or AdoSqlText.AdCmdUnknown))
        {
            return NotImplemented($"Parameters.Refresh for CommandType {owner.CommandTypeValue} (not recorded)");
        }
        if (_state == DerivationState.Derived && !_executedSinceDerive)
        {
            // r-fix-wire-ado/ado-params-refresh-only #18/#25, r-oledb-odbc/param-derived d6/d7/d8/d9:
            // calling Refresh immediately after implicit Count derivation (without Execute or CommandText change)
            // clears the derived parameters and leaves Count == 0.
            ClearAll();
            return CallResult.Nothing;
        }
        // r-ado-1b/param-refresh-after-text-change #18 (initial Refresh) & #34 (Refresh after Execute),
        // r-ado-1b/cmd-before-connection #37 (Refresh replacing manually appended parameter with derived ?):
        ClearAll();
        _state = DerivationState.Pending;
        if (EnsureDerivedIfPending(fromRefresh: true) is { } err)
        {
            return err;
        }
        return CallResult.Nothing;
    }

    private string[] Names => [.. _items.Select(p => p.Name)];

    /// <summary>Append 3 and Delete 4, as ACE's live Parameters answers them (see <see cref="DispatchObject.LiveDispatchId"/>).</summary>
    protected override int? LiveDispatchId(MemberDecl member) => member.Name switch
    {
        "Append" => 3,
        "Delete" => 4,
        _ => null,
    };

    private CallResult Item(nint index)
    {
        if (_owner is null)
        {
            return Fail(AdoErrors.ObjectNoLongerValid);
        }
        if (EnsureDerivedIfPending() is { } err)
        {
            return err;
        }
        return AdoLookup.Find(index, Names, out int ordinal) switch
        {
            AdoLookup.Outcome.Found => Object(_items[ordinal]),
            AdoLookup.Outcome.NotFound => Fail(AdoErrors.ItemNotFound),
            _ => NotImplemented("Parameters.Item with this index form (not asked)"),
        };
    }

    private CallResult Append(nint arg)
    {
        if (_owner is null)
        {
            return Fail(AdoErrors.ObjectNoLongerValid);
        }
        if (AdoArgs.ObjectOf<ParameterObject>(arg) is not { } parameter)
        {
            return NotImplemented("Parameters.Append of an object that is not a CalcDb Parameter");
        }
        // r-ado-1b/param-create-forms #27-#28, #52-#53, #127-#128, #177-#178: calling Append (even if validation fails
        // 0x800A0E7C) freezes implicit derivation so a subsequent Count returns 0 instead of deriving ?.
        // r-fix-wire-ado/ado-params-manual-append #17-#26: if Count already derived parameters, Append keeps them and adds after.
        if (_state == DerivationState.Pending)
        {
            _state = DerivationState.ManualOrCleared;
        }
        if (_items.Contains(parameter) || parameter.Appended)
        {
            return NotImplemented("Parameters.Append of a parameter already appended (not asked)");
        }
        // r-ado-1b/param-create-forms #127, #177 and
        // evidence/r-q82-ready-gate/ado-aggregate-metadata-and-advarchar-param-accdb 8045641c6c.a1 call 130:
        // untyped (0) and adVarChar(200)/adVarWChar(202) with Size=0 fail 0x800A0E7C (ADODB.Parameters).
        if (parameter.Type == 0 || (parameter.Type is 200 or 202 && parameter.Size == 0))
        {
            return Fail(AdoErrors.ParameterImproperlyDefined);
        }
        if (parameter.Size == 0 && parameter.Type is 201 or 203 or 128 or 204 or 205 or 129 or 130)
        {
            return NotImplemented($"Parameters.Append of a type {parameter.Type} parameter with Size 0 (only adVarChar and adVarWChar were asked)");
        }
        if ((parameter.Size < 0 && parameter.Type is 129 or 130) || (parameter.Size < -1 && parameter.Type == 200))
        {
            return NotImplemented($"Parameters.Append of a type {parameter.Type} parameter with Size {parameter.Size} (not recorded)");
        }
        parameter.AddRef();
        parameter.Appended = true;
        _items.Add(parameter);
        return CallResult.Nothing;
    }

    private CallResult Delete(nint index)
    {
        if (_owner is null)
        {
            return Fail(AdoErrors.ObjectNoLongerValid);
        }
        if (EnsureDerivedIfPending() is { } err)
        {
            return err;
        }
        switch (AdoLookup.Find(index, Names, out int ordinal))
        {
            case AdoLookup.Outcome.Found:
                ParameterObject removed = _items[ordinal];
                _items.RemoveAt(ordinal);
                removed.Appended = false;
                removed.ResetBoolExecutionState();
                removed.Release();
                return CallResult.Nothing;
            case AdoLookup.Outcome.NotFound:
                return Fail(AdoErrors.ItemNotFound);
            default:
                return NotImplemented("Parameters.Delete with this index form (not asked)");
        }
    }

    protected override void OnFinalRelease()
    {
        ClearAll();
        _owner = null;
    }
}

/// <summary>
/// A Parameter (II-12 §17 ParameterSlot, Manual origin). A new one is Name "", Type 0, Direction 1 (adParamInput),
/// Size, Precision, NumericScale and Attributes 0 and Value Empty (param-create-forms). Value converts to the Type at
/// assignment and keeps its old value on a failure (R-ADO-1 ADO-PARAM); Name cannot change once appended (0x800A0C93).
/// </summary>
internal sealed unsafe class ParameterObject : AdoObject
{
    private static readonly InterfaceDecl Decl = AdoTypes.Parameter;
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Name", (self, args) => ((ParameterObject)self).Name is { Length: > 0 } n ? Text(n) : CallResult.OfOwnedBstr(0))
        .Put("Name", (self, args) => ((ParameterObject)self).PutName(args[0]))
        .Get("Type", (self, args) => Int32(((ParameterObject)self).Type))
        .Put("Type", (self, args) => ((ParameterObject)self).PutType(args[0]))
        .Get("Direction", (self, args) => Int32(((ParameterObject)self)._direction))
        .Put("Direction", (self, args) => ((ParameterObject)self).PutDirection(args[0]))
        .Get("Size", (self, args) => Int32(((ParameterObject)self).Size))
        .Put("Size", (self, args) => ((ParameterObject)self).PutSize(args[0]))
        .Get("Precision", (self, args) => CallResult.OfScalar(VarType.UI1, ((ParameterObject)self)._precision))
        .Put("Precision", (self, args) => ((ParameterObject)self).PutByte(args[0], ref ((ParameterObject)self)._precision, "Precision"))
        .Get("NumericScale", (self, args) => CallResult.OfScalar(VarType.UI1, ((ParameterObject)self)._numericScale))
        .Put("NumericScale", (self, args) => ((ParameterObject)self).PutByte(args[0], ref ((ParameterObject)self)._numericScale, "NumericScale"))
        .Get("Attributes", (self, args) => Int32(((ParameterObject)self)._attributes))
        .Put("Attributes", (self, args) => ((ParameterObject)self).PutAttributes(args[0]))
        .Get("Value", (self, args) => CallResult.Of(((ParameterObject)self)._value.CopyPreservingReference()))
        .Put("Value", (self, args) => ((ParameterObject)self).SetValue(args[0], (ParameterObject)self))
        .Method("AppendChunk", (self, args) => ((ParameterObject)self).AppendChunk(args[0]));

    private int _direction;
    private byte _precision;
    private byte _numericScale;
    private int _attributes;
    private OwnedVariant _value = OwnedVariant.Empty();
    private short? _executedBoolValue;
    private bool _boolPoisoned;
    private bool _pendingOversizeValue;
    private bool _hasChunkedValue;
    private bool _executedSinceChunk;
    private int _chunkLength;

    public ParameterObject(string name, int type, int direction, int size, byte precision = 0, byte numericScale = 0, int attributes = 0)
        : base(Decl, Vtable, "ADODB.Parameter")
    {
        Name = name;
        Type = type;
        _direction = direction;
        Size = size;
        _precision = precision;
        _numericScale = numericScale;
        _attributes = attributes;
    }

    public string Name { get; private set; }

    public int Type { get; private set; }

    public int Direction => _direction;

    public int Size { get; private set; }

    public bool Appended { get; set; }

    internal OwnedVariant ValueVariant => _value;

    internal bool HasPendingOversizeValue => _pendingOversizeValue;

    internal bool HasChunkedValue => _hasChunkedValue;

    internal bool ExecutedSinceChunk => _executedSinceChunk;

    internal void MarkChunkExecuted()
    {
        if (_hasChunkedValue)
        {
            _executedSinceChunk = true;
        }
    }

    internal bool CheckAndMarkBoolReuseMismatch()
    {
        if (Type != 11 || _value.Type != VarType.Bool)
        {
            return false;
        }
        if (_boolPoisoned)
        {
            return true;
        }
        if (_executedBoolValue is short initial && (short)_value.Pointer->Int64 != initial)
        {
            _boolPoisoned = true;
            return true;
        }
        return false;
    }

    internal void MarkBoolExecuted()
    {
        if (Type == 11 && _value.Type == VarType.Bool)
        {
            _executedBoolValue ??= (short)_value.Pointer->Int64;
        }
    }

    internal void ResetBoolExecutionState()
    {
        _executedBoolValue = null;
        _boolPoisoned = false;
    }

    protected override OperationTable Table => Operations;

    private CallResult PutType(nint arg)
    {
        int? type = AdoArgs.Int32(arg);
        if (type is null)
        {
            return NotImplemented("Parameter.Type = a value that is not a number");
        }
        if (!AdoTypes.DataTypeEnumDecl.Constants.Any(c => c.Value == type.Value))
        {
            return NotImplemented($"Parameter.Type = {type.Value} (not recorded)");
        }
        // r-ado-1b/param-mutate-after-append #40: Type is mutable after Append.
        if (Type != type.Value)
        {
            if (_hasChunkedValue)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.AdoParameterAppendChunkMutation",
                    "Mutating Parameter.Type after Parameter.AppendChunk is not recorded"));
            }
            ResetBoolExecutionState();
            _pendingOversizeValue = false;
        }
        Type = type.Value;
        return CallResult.Nothing;
    }

    private CallResult PutDirection(nint arg)
    {
        int? dir = AdoArgs.Int32(arg);
        if (dir is null)
        {
            return NotImplemented("Parameter.Direction = a value that is not a number");
        }
        if (dir.Value is < 0 or > 4)
        {
            return NotImplemented($"Parameter.Direction = {dir.Value} (not recorded)");
        }
        if (_hasChunkedValue && dir.Value != 1)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoParameterAppendChunkMutation",
                $"Mutating Parameter.Direction to {dir.Value} after Parameter.AppendChunk is not recorded"));
        }
        // r-ado-1b/param-mutate-after-append #77, #88: Direction is mutable after Append.
        _direction = dir.Value;
        return CallResult.Nothing;
    }

    private CallResult PutSize(nint arg)
    {
        int? size = AdoArgs.Int32(arg);
        if (size is null)
        {
            return NotImplemented("Parameter.Size = a value that is not a number");
        }
        if (size.Value < -1)
        {
            return NotImplemented($"Parameter.Size = {size.Value} (not recorded)");
        }
        if (_hasChunkedValue && size.Value != Size)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoParameterAppendChunkMutation",
                $"Mutating Parameter.Size to {size.Value} after Parameter.AppendChunk is not recorded"));
        }
        // r-ado-1b/param-mutate-after-append #41: Size is mutable after Append.
        Size = size.Value;
        _pendingOversizeValue = false;
        return CallResult.Nothing;
    }

    private CallResult PutAttributes(nint arg)
    {
        int? attrs = AdoArgs.Int32(arg);
        if (attrs is null)
        {
            return NotImplemented("Parameter.Attributes = a value that is not a number");
        }
        // ParameterAttributesEnum bits: adParamSigned (16), adParamNullable (64), adParamLong (128).
        const int validAttributesMask = 16 | 64 | 128;
        if ((attrs.Value & ~validAttributesMask) != 0)
        {
            return NotImplemented($"Parameter.Attributes = {attrs.Value} (not recorded)");
        }
        if (_hasChunkedValue && (attrs.Value & 128) == 0)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoParameterAppendChunkMutation",
                "Clearing adParamLong (128) on Parameter.Attributes after Parameter.AppendChunk is not recorded"));
        }
        // r-ado-1b/param-mutate-after-append #110, #112: Attributes is mutable after Append (64, 16);
        // evidence/r-q84-ready-gate/ado-command-storedproc-action-and-appendchunk-accdb calls 91, 112: Attributes = 128 (adParamLong).
        _attributes = attrs.Value;
        return CallResult.Nothing;
    }

    private CallResult PutByte(nint arg, ref byte field, string member)
    {
        int? val = AdoArgs.Int32(arg);
        if (val is null or < 0 or > 255)
        {
            return NotImplemented($"Parameter.{member} = {val?.ToString() ?? "non-numeric"} (not recorded)");
        }
        field = (byte)val.Value;
        return CallResult.Nothing;
    }

    private CallResult PutName(nint arg)
    {
        string? name = Args.Text(arg);
        if (name is null)
        {
            return NotImplemented("Parameter.Name = a value that is not text");
        }
        if (Appended)
        {
            return Fail(AdoErrors.NotAllowedInContext);
        }
        Name = name;
        return CallResult.Nothing;
    }

    /// <summary>
    /// The Value assignment of CreateParameter and Parameter.Value (the failure carries <paramref name="source"/>'s
    /// source: CreateParameter's is ADODB.Command). Type 0 keeps the value as given; a type the records convert
    /// converts under the session LCID (a mismatch is 0x800A0D5D, the old value kept); other types are not built.
    /// </summary>
    public CallResult SetValue(nint arg, AdoObject source)
    {
        if (arg == 0)
        {
            return NotImplemented("Parameter.Value with null argument pointer");
        }
        NativeVariant deref = ByRefValues.Dereference(Args.Cell(arg));
        VarType given = deref.Type;
        if (Type == 0)
        {
            OwnedVariant? copy = OwnedVariant.ChangeType(&deref, given, SessionLocale.Lcid, out _);
            if (copy is null)
            {
                return NotImplemented("Parameter.Value of an untyped parameter with this value (not asked)");
            }
            Replace(copy);
            return CallResult.Nothing;
        }
        if (given == VarType.Null)
        {
            // r-q54-excl-ddl-ix-cmd/ado-cmd-exec-params-accdb #66-#80, r-q54-excl-ddl-ix-cmd/ado-cmd-exec-params-mdb #66-#80, r-oledb-odbc/param-types-insert #78-#84:
            // Null is accepted for any typed parameter and stored as VT_NULL.
            Replace(OwnedVariant.Null());
            return CallResult.Nothing;
        }
        if (Type is 204 or 205)
        {
            // r-oledb-odbc/param-types-insert #31-#33, r-wire/ado-command-parameters #424-#476:
            // adVarBinary (204) / adLongVarBinary (205) accept VT_ARRAY|VT_UI1 and VT_BSTR (raw UTF-16LE bytes, even-truncated).
            if (given == (VarType.Array | VarType.UI1))
            {
                if (Type == 204 && Size > 0 && deref.Pointer != 0)
                {
                    (int Lower, int Count)[] shape = SafeArrays.Shape(deref.Pointer);
                    if (shape.Length == 1 && shape[0].Count > Size)
                    {
                        if (ReferenceEquals(source, this))
                        {
                            _pendingOversizeValue = true;
                        }
                        return source.Fail(AdoErrors.WrongValueType); // r-wire/ado-command-parameters #436: 256 bytes into adVarBinary(255)
                    }
                }
                OwnedVariant? copy = OwnedVariant.ChangeType(&deref, given, SessionLocale.Lcid, out _);
                if (copy is null)
                {
                    return source.Fail(AdoErrors.WrongValueType);
                }
                Replace(copy);
                return CallResult.Nothing;
            }
            if (given == VarType.Bstr)
            {
                ReadOnlySpan<byte> rawBytes = Bstrs.Bytes(deref.Pointer);
                int evenLen = rawBytes.Length & ~1;
                if (Type == 204 && Size > 0 && evenLen > Size)
                {
                    return source.Fail(AdoErrors.WrongValueType);
                }
                nint psa = SafeArrays.Create(VarType.UI1, (0, evenLen));
                if (evenLen > 0)
                {
                    rawBytes[..evenLen].CopyTo(new Span<byte>(SafeArrays.ElementPointer(psa, 0), evenLen));
                }
                Replace(OwnedVariant.TakeArray(psa, VarType.UI1));
                return CallResult.Nothing;
            }
            return NotImplemented($"Parameter.Value of type {Type} with {given} (not asked)");
        }
        if (AdoValues.VarTypeOf(Type) is not { } resolvedTarget)
        {
            return NotImplemented($"Parameter.Value of a type {Type} parameter (not asked)");
        }
        // r-oledb-odbc/param-types-insert #166, r-wire/ado-command-parameters #19-#35:
        // adUnsignedTinyInt (17) converts and stores Value as VT_I2 (accepting 256 and -1) and wraps to VT_UI1 at Execute.
        VarType target = Type == 17 ? VarType.I2 : resolvedTarget;
        if (given == VarType.Empty)
        {
            // r-ado-1b/param-mutate-after-append #99, r-ado-1b/param-value-tag-matrix #196:
            // assigning VT_EMPTY clears a typed parameter's Value to VT_EMPTY.
            Replace(OwnedVariant.Empty());
            return CallResult.Nothing;
        }
        OwnedVariant? converted = OwnedVariant.ChangeType(&deref, target, SessionLocale.Lcid, out int hr);
        if (converted is null)
        {
            if (hr == HResults.DISP_E_OVERFLOW)
            {
                // r-fix-wire-ado/ado-command-parameters-fresh #23/#47/#71/#95, r-wire/ado-command-parameters #151/#249,
                // r-oledb-odbc/param-types-insert #202 (Command.CreateParameter("q1", 3, 1, 0, 3000000000.0)):
                // Parameter.Value overflow (I4 -> adSmallInt(2), R8 -> adInteger(3), R8 -> adSingle(4), R8 -> adCurrency(6))
                // and Command.CreateParameter R8 -> adInteger(3) overflow fail 0x8002000A Provider "Out of present range."
                // (helpContext 1240640, IErrorInfo = source IID) and keep previous Value.
                if ((ReferenceEquals(source, this)
                        && ((Type == 2 && given == VarType.I4)
                            || (Type == 3 && given == VarType.R8)
                            || (Type == 4 && given == VarType.R8)
                            || (Type == 6 && given == VarType.R8)))
                    || (source is CommandObject && Type == 3 && given == VarType.R8))
                {
                    return CallResult.Fail(AdoObject.ProviderFailure(AdoObject.HResultOutOfRange, "Out of present range.", source.Declaration.Iid));
                }
                return NotImplemented("Parameter.Value out of the type's range (its ADO error is not captured)");
            }
            return source.Fail(AdoErrors.WrongValueType);
        }
        if (target == VarType.Bstr && Type is 202 or 203)
        {
            // r-wire/ado-command-parameters #353/#356/#359/#393/#396/#408, #602/#612:
            // odd-byte BSTRs on adVarWChar / adLongVarWChar drop their trailing odd byte.
            ReadOnlySpan<byte> bstrBytes = Bstrs.Bytes(converted.Pointer->Pointer);
            if ((bstrBytes.Length & 1) != 0)
            {
                OwnedVariant evenBstr = OwnedVariant.FromBstrBytes(bstrBytes[..(bstrBytes.Length & ~1)]);
                converted.Dispose();
                converted = evenBstr;
            }
        }
        if (target == VarType.Bstr && Type != 72 && Size > 0 && Bstrs.Chars(converted.Pointer->Pointer).Length > Size)
        {
            if (Type is 129 or 130 or 200)
            {
                converted.Dispose();
                return NotImplemented($"Parameter.Value length exceeding positive Size {Size} for type {Type} (not recorded)");
            }
            if (ReferenceEquals(source, this) && Type == 202)
            {
                _pendingOversizeValue = true;
            }
            converted.Dispose();
            return source.Fail(AdoErrors.WrongValueType); // r-q-ado-misc: "abcdef" with Size 2, 60 characters with Size 50; r-wire/ado-command-parameters #365
        }
        Replace(converted);
        return CallResult.Nothing;
    }

    private void Replace(OwnedVariant value)
    {
        _pendingOversizeValue = false;
        _hasChunkedValue = false;
        _executedSinceChunk = false;
        _chunkLength = 0;
        _value.Dispose();
        _value = value;
    }

    /// <summary>
    /// <c>Parameter.AppendChunk(Val)</c> (II-12 §17; BUG-SMP-063;
    /// <c>evidence/r-q84-ready-gate/ado-command-storedproc-action-and-appendchunk-accdb</c> calls 91-93, 112-114):
    /// appends non-empty <c>VT_BSTR</c> chunks to <c>adLongVarWChar (203)</c> and non-empty 1-D
    /// <c>VT_ARRAY|VT_UI1</c> chunks to <c>adLongVarBinary (205)</c> when <c>adParamLong (128)</c> is set in
    /// <c>Attributes</c> and <c>Direction == adParamInput (1)</c>. Unrecorded attributes, types, chunk forms,
    /// oversize totals, and post-Execute appends refuse by name.
    /// </summary>
    private CallResult AppendChunk(nint arg)
    {
        if ((_attributes & 128) == 0)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoParameterAppendChunkNotLong",
                "Parameter.AppendChunk requires adParamLong (128) in Parameter.Attributes (error without adParamLong is not recorded)"));
        }
        if (Type is not (203 or 205))
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoParameterAppendChunkType",
                $"Parameter.AppendChunk on Type {Type} is not recorded (only adLongVarWChar 203 and adLongVarBinary 205 are recorded)"));
        }
        if (_direction != 1)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoParameterAppendChunkDirection",
                $"Parameter.AppendChunk with Direction {_direction} is not recorded (only adParamInput 1 is recorded)"));
        }
        if (Size <= 0)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoParameterAppendChunkSize",
                $"Parameter.AppendChunk requires a positive Size (Size {Size} is not recorded)"));
        }
        if (_executedSinceChunk)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoParameterAppendChunkAfterExecute",
                "Parameter.AppendChunk after Command.Execute is not recorded"));
        }
        if (!_hasChunkedValue && _value.Type != VarType.Empty)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoParameterAppendChunkAfterValue",
                "Parameter.AppendChunk after Parameter.Value assignment is not recorded"));
        }
        if (arg == 0)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoParameterAppendChunkArg",
                "Parameter.AppendChunk with null argument pointer is not recorded"));
        }
        NativeVariant* cell = Args.Cell(arg);
        VarType vt = cell->Type;
        if (Type == 203)
        {
            if (vt != VarType.Bstr)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.AdoParameterAppendChunkArg",
                    $"Parameter.AppendChunk on adLongVarWChar (203) with VarType {vt} is not recorded (only by-value VT_BSTR is recorded)"));
            }
            ReadOnlySpan<byte> chunkBytes = Bstrs.Bytes(cell->Pointer);
            if (chunkBytes.Length == 0 || (chunkBytes.Length & 1) != 0)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.AdoParameterAppendChunkArg",
                    $"Parameter.AppendChunk on adLongVarWChar (203) with {chunkBytes.Length}-byte BSTR is not recorded"));
            }
            int chunkChars = chunkBytes.Length / 2;
            long totalChars = (long)_chunkLength + chunkChars;
            if (totalChars > Size)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.AdoParameterAppendChunkOversize",
                    $"Parameter.AppendChunk total character length {totalChars} exceeds Size {Size} (not recorded)"));
            }
            ReadOnlySpan<byte> priorBytes = _hasChunkedValue ? Bstrs.Bytes(_value.Pointer->Pointer) : ReadOnlySpan<byte>.Empty;
            byte[] combined = new byte[checked(priorBytes.Length + chunkBytes.Length)];
            priorBytes.CopyTo(combined);
            chunkBytes.CopyTo(combined.AsSpan(priorBytes.Length));
            OwnedVariant next = OwnedVariant.FromBstrBytes(combined);
            _value.Dispose();
            _value = next;
            _hasChunkedValue = true;
            _chunkLength = (int)totalChars;
            return CallResult.Nothing;
        }
        else
        {
            if (vt != (VarType.Array | VarType.UI1) || cell->Pointer == 0)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.AdoParameterAppendChunkArg",
                    $"Parameter.AppendChunk on adLongVarBinary (205) with VarType {vt} is not recorded (only by-value 1-D VT_ARRAY|VT_UI1 is recorded)"));
            }
            (int Lower, int Count)[] shape = SafeArrays.Shape(cell->Pointer);
            if (shape.Length != 1 || shape[0].Lower != 0 || shape[0].Count <= 0)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.AdoParameterAppendChunkArg",
                    $"Parameter.AppendChunk on adLongVarBinary (205) with {shape.Length}-D array (lower={(shape.Length > 0 ? shape[0].Lower : 0)}, count={(shape.Length > 0 ? shape[0].Count : 0)}) is not recorded"));
            }
            int chunkLen = shape[0].Count;
            long totalBytesLong = (long)_chunkLength + chunkLen;
            if (totalBytesLong > Size)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.AdoParameterAppendChunkOversize",
                    $"Parameter.AppendChunk total byte length {totalBytesLong} exceeds Size {Size} (not recorded)"));
            }
            int totalBytes = (int)totalBytesLong;
            nint psa = SafeArrays.Create(VarType.UI1, (0, totalBytes));
            OwnedVariant next = OwnedVariant.TakeArray(psa, VarType.UI1);
            try
            {
                byte* dst = (byte*)SafeArrays.ElementPointer(psa, 0);
                int priorLen = 0;
                if (_hasChunkedValue && _value.Pointer->Pointer != 0)
                {
                    (int Lower, int Count)[] priorShape = SafeArrays.Shape(_value.Pointer->Pointer);
                    priorLen = priorShape[0].Count;
                    new ReadOnlySpan<byte>(SafeArrays.ElementPointer(_value.Pointer->Pointer, 0), priorLen).CopyTo(new Span<byte>(dst, priorLen));
                }
                new ReadOnlySpan<byte>(SafeArrays.ElementPointer(cell->Pointer, 0), chunkLen).CopyTo(new Span<byte>(dst + priorLen, chunkLen));
            }
            catch
            {
                next.Dispose();
                throw;
            }
            _value.Dispose();
            _value = next;
            _hasChunkedValue = true;
            _chunkLength = totalBytes;
            return CallResult.Nothing;
        }
    }

    protected override void OnFinalRelease() => _value.Dispose();
}

/// <summary>One positional parameter value bound by <see cref="CommandObject.Execute"/>.</summary>
internal readonly record struct AdoCommandParam(OwnedVariant Value, int? DeclaredAdoType = null);

/// <summary>Shared positional parameter binder for <see cref="CommandObject.Execute"/> SELECT and action paths.</summary>
internal static unsafe class AdoCommandParameters
{
    /// <summary>
    /// Bind <paramref name="supplied"/> positionally against <paramref name="expected"/> (ignoring surplus values;
    /// r-q-ado-misc/param-saved-wrong-names #60). Caller must release every non-null element of the returned array
    /// via <see cref="Release"/>.
    /// </summary>
    public static NativeVariant?[]? BindPositional(
        AdoOpenSession session,
        IReadOnlyList<CalcDb.Sql.QueryParameter> expected,
        IReadOnlyList<AdoCommandParam>? supplied,
        bool isSavedQuery,
        out MappedProviderError? providerError,
        out Failure? refusal,
        bool prepared = false,
        string? effectiveSql = null,
        bool isCommandExecute = false)
    {
        providerError = null;
        refusal = null;
        if (expected.Count == 0)
        {
            return null;
        }
        if (supplied is null || supplied.Count < expected.Count)
        {
            if (isSavedQuery && prepared && (supplied is null || supplied.Count == 0))
            {
                // r-ado-1b/param-refresh-after-text-change #47/#52: Prepared=True saved query executed with 0 parameters
                // fails 0x80040E10 "Parameter <name> has no default value." (SQLState 3748, NativeError -542379020).
                string rawName = expected[0].Name is ['[', .., ']'] ? expected[0].Name[1..^1] : expected[0].Name;
                providerError = AdoSqlErrors.ParameterNoDefaultValue(rawName);
                return null;
            }
            providerError = isSavedQuery
                ? AdoSqlErrors.TooFewSavedParameters(expected.Count)
                : AdoSqlErrors.MissingAdHocParameters();
            return null;
        }
        var bound = new NativeVariant?[expected.Count];
        if (!isSavedQuery
            && !prepared
            && isCommandExecute
            && session.Profile.Format != CalcDb.Format.FileFormat.Jet4
            && effectiveSql is not null
            && expected.Count == 2
            && supplied.Count == 2
            && !expected[0].Declared
            && !expected[1].Declared
            && supplied[0].DeclaredAdoType == 3
            && (VarType)supplied[0].Value.Pointer->Vt == VarType.I4
            && supplied[1].DeclaredAdoType == 202
            && (VarType)supplied[1].Value.Pointer->Vt == VarType.Bstr
            && !TryParseIntegerBstr(in *supplied[1].Value.Pointer, out _)
            && TryFindConjunctiveTextAndLongEquality(session, effectiveSql, expected[0].Name, expected[1].Name, out string conjTable, out string conjTextCol))
        {
            // evidence/r-oledb-odbc/param-order-binding (92ef1f32bf.a1 ob calls 53-77 & od calls 103-129):
            // ad-hoc ACCDB Command.Execute `WHERE <TextCol> = ? AND <LongCol> = ?` with positional adInteger (VT_I4)
            // bound to <TextCol> and non-integer adVarWChar (VT_BSTR) bound to <LongCol> coerces the I4 parameter
            // to BSTR and returns 0 rows (EOF=True, no error) when <TextCol> = <coerced BSTR> matches 0 rows.
            // If a row actually matches <TextCol> = <coerced BSTR>, refuse honestly (unrecorded whether ACE returns 0 rows or 3464).
            NativeVariant srcInt = *supplied[0].Value.Pointer;
            NativeVariant coercedText = default;
            if (OleAut.VariantChangeTypeEx(&coercedText, &srcInt, SessionLocale.Lcid, 0, (ushort)VarType.Bstr) < 0)
            {
                refusal = Failure.NotModelled(
                    "NotModelled.AdoParamConjunctiveCoercion",
                    "Converting positional VT_I4 parameter to BSTR for conjunctive Text/Long equality failed");
                return null;
            }
            if (!TryCheckTextColumnHasNoMatch(session, conjTable, conjTextCol, in coercedText, out bool noMatch, out Failure? probeRefusal))
            {
                CalcDb.Sql.SqlParameters.Release(ref coercedText);
                refusal = probeRefusal!;
                return null;
            }
            if (!noMatch)
            {
                CalcDb.Sql.SqlParameters.Release(ref coercedText);
                refusal = Failure.NotModelled(
                    "NotModelled.AdoParamNonNumericLongMatch",
                    $"Conjunctive WHERE [{conjTextCol}] = ? AND <LongCol> = ? with non-integer BSTR matched a row on [{conjTextCol}] (only the 0-row case is recorded in evidence/r-oledb-odbc/param-order-binding)");
                return null;
            }
            bound[0] = coercedText;
            bound[1] = new NativeVariant { Vt = (ushort)VarType.Null };
            return bound;
        }
        CalcDb.Values.Scalar.ExpressionContext? exprCtx = null;
        for (int i = 0; i < expected.Count; i++)
        {
            CalcDb.Sql.QueryParameter qp = expected[i];
            string rawParamName = qp.Name is ['[', .., ']'] ? qp.Name[1..^1] : qp.Name;
            NativeVariant incoming = *supplied[i].Value.Pointer;
            int? declaredAdoType = supplied[i].DeclaredAdoType;
            if (declaredAdoType == 20 || (VarType)incoming.Vt == VarType.I8)
            {
                // evidence/r-q47-bigint-expr-edges/bi-params-ado-cmd-accdb (5400569f97.a2 calls #80-#168):
                // ad-hoc server-cursor adCmdText Command.Execute (Prepared=False, row-returning, single parameter)
                // with adBigInt(20) on plain single-table SELECT WHERE <BigIntCol> = ? binds every non-Null VT_I8
                // value as VT_I8 0 (while Parameter.Value preserves the true VT_I8), and binds VT_NULL as NULL (0 rows).
                // Unrecorded shapes/routes (declared PARAMETERS, scalar VT_I8, multi-param, non-equality, UNION/GROUP BY/HAVING,
                // action SQL, Prepared=True, adUseClient, adExecuteNoRecords, adCmdUnknown, Recordset.Open, MDB) refuse by name.
                byte bigIntColType = 0;
                bool isRecordedBigInt = !qp.Declared
                    && !isSavedQuery
                    && !prepared
                    && isCommandExecute
                    && declaredAdoType == 20
                    && expected.Count == 1
                    && supplied.Count == 1
                    && string.Equals(rawParamName, "__ado_p1", StringComparison.Ordinal)
                    && effectiveSql is not null
                    && TryFindSimpleEqualityTargetColumn(session, effectiveSql, qp.Name, requirePlainSelect: true, out bigIntColType)
                    && bigIntColType == CalcDb.Format.NativeTypes.BigInt
                    && (VarType)incoming.Vt is VarType.I8 or VarType.Null;
                if (!isRecordedBigInt)
                {
                    Release(bound);
                    refusal = Failure.NotModelled(
                        "NotModelled.AdoBigIntParameter",
                        "Executing an adBigInt (20) or VT_I8 ADO parameter outside ad-hoc server-cursor adCmdText Command.Execute single-parameter SELECT WHERE <BigIntCol> = ? with VT_I8 or VT_NULL is not recorded (evidence/r-q47-bigint-expr-edges/bi-params-ado-cmd-accdb)");
                    return null;
                }
                bound[i] = (VarType)incoming.Vt == VarType.Null
                    ? new NativeVariant { Vt = (ushort)VarType.Null }
                    : new NativeVariant { Vt = (ushort)VarType.I8, Int64 = 0 };
                continue;
            }
            if (qp.Declared)
            {
                exprCtx ??= session.CreateExpressionContext(CalcDb.Values.Scalar.ExpressionUse.Query);
                if (qp.DaoType is 10 or 12 && (VarType)incoming.Vt == VarType.I4)
                {
                    // r-oledb-odbc/param-order-binding #141: positional I4 bound to declared Text(10) coerces to BSTR
                    // before the subsequent Long parameter fails 0x80004005 on a non-numeric string.
                    NativeVariant src = incoming;
                    NativeVariant textVal = default;
                    if (OleAut.VariantChangeTypeEx(&textVal, &src, exprCtx.Lcid, 0, (ushort)VarType.Bstr) < 0)
                    {
                        Release(bound);
                        providerError = AdoSqlErrors.UnspecifiedCommandError();
                        return null;
                    }
                    bound[i] = textVal;
                    continue;
                }
                CalcDb.Sql.SqlFailure? adaptFail = CalcDb.Sql.SqlParameters.Adapt(qp, in incoming, exprCtx, out NativeVariant adapted);
                if (adaptFail is not null)
                {
                    Release(bound);
                    if (adaptFail.IsNotModelled)
                    {
                        refusal = Failure.NotModelled(adaptFail.NotModelled!, adaptFail.Message);
                    }
                    else
                    {
                        // r-oledb-odbc/param-order-binding #141: positional type mismatch on declared PARAMETERS fails 0x80004005 "Unspecified error".
                        providerError = AdoSqlErrors.UnspecifiedCommandError();
                    }
                    return null;
                }
                bound[i] = adapted;
            }
            else
            {
                if ((VarType)incoming.Vt == VarType.Null && effectiveSql is not null)
                {
                    byte dt2ColType = 0;
                    bool isPlainDt2Equality = !isSavedQuery
                        && TryFindSimpleEqualityTargetColumn(session, effectiveSql, qp.Name, requirePlainSelect: true, out dt2ColType)
                        && dt2ColType == CalcDb.Format.NativeTypes.ExtendedDateTime;
                    if (isPlainDt2Equality)
                    {
                        // evidence/r-q49-dt2-draftprops/dt2-params-ado-cmd-accdb (c6166978f0.a2 calls #156/#159, #236/#239, #296/#299):
                        // ad-hoc server-cursor adCmdText Command.Execute (Prepared=False, row-returning, single parameter)
                        // with VT_NULL on adVarWChar(202), adDBTimeStamp(135), or adDate(7) against plain WHERE <DateTime2Col> = ?
                        // fails 0x80040E07 / 3464 "Data type mismatch in criteria expression.".
                        if (isCommandExecute
                            && !prepared
                            && expected.Count == 1
                            && supplied.Count == 1
                            && string.Equals(rawParamName, "__ado_p1", StringComparison.Ordinal)
                            && declaredAdoType is 202 or 135 or 7)
                        {
                            Release(bound);
                            providerError = AdoSqlErrors.DataTypeMismatchOnCommand();
                            return null;
                        }
                        Release(bound);
                        refusal = Failure.NotModelled(
                            "NotModelled.AdoDateTime2NullParameter",
                            $"Binding VT_NULL (ADO type {declaredAdoType?.ToString() ?? "unspecified"}) against a DATETIME2 equality predicate on this route/options shape is not recorded (evidence/r-q49-dt2-draftprops/dt2-params-ado-cmd-accdb)");
                        return null;
                    }
                    if (QueryWhereTouchesExtendedDateTime(session, effectiveSql, qp.Name))
                    {
                        Release(bound);
                        refusal = Failure.NotModelled(
                            "NotModelled.AdoDateTime2NullParameter",
                            "Binding VT_NULL against a DATETIME2 WHERE predicate outside single-parameter ad-hoc adCmdText SELECT WHERE <DateTime2Col> = ? is not recorded (evidence/r-q49-dt2-draftprops/dt2-params-ado-cmd-accdb)");
                        return null;
                    }
                }

                byte longColType = 0;
                if (!isSavedQuery
                    && effectiveSql is not null
                    && (VarType)incoming.Vt == VarType.Bstr
                    && TryFindSimpleEqualityTargetColumn(session, effectiveSql, qp.Name, requirePlainSelect: false, out longColType, allowGreaterOrEqual: true)
                    && longColType == CalcDb.Format.NativeTypes.Long
                    && TryParseIntegerBstr(in incoming, out int parsedLong))
                {
                    // r-ado-1b/cmd-execute-args #26, r-ado-1b/param-mutate-after-append #45 (=),
                    // evidence/r-q111-ready-gate/ado-openschema-extended-and-command-refresh-accdb-mdb
                    // (46c36f97ba.a1 calls 156-164 ACCDB, calls 324-332 Jet 4 MDB, >=):
                    // an ad-hoc SELECT ... FROM <table> WHERE <LongCol> = ? or <LongCol> >= ? binds an integer
                    // VT_BSTR (e.g. from derived adVarWChar(202) Parameter.Value = 2) as VT_I4.
                    bound[i] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (uint)parsedLong };
                }
                else
                {
                    if (!TryCopyVariant(in incoming, out NativeVariant copied, out int hr))
                    {
                        Release(bound);
                        refusal = Failure.NotModelled(
                            "NotModelled.AdoCommandParameterVariantCopy",
                            $"Command parameter copy failed (HRESULT 0x{hr:X8})");
                        return null;
                    }
                    bound[i] = copied;
                }
            }
        }
        return bound;
    }

    /// <summary>
    /// Resolve the native column type when <paramref name="effectiveSql"/> is a single-table <c>SELECT</c> whose
    /// <c>WHERE</c> clause is a simple equality comparison between one local column and <paramref name="paramName"/>.
    /// Shared by Long BSTR coercion (<c>r-ado-1b/cmd-execute-args</c> #26), <c>DATETIME2</c> <c>VT_NULL</c> 3464
    /// rejection (<c>r-q49-dt2-draftprops/dt2-params-ado-cmd-accdb</c> #156/#236/#296), and <c>adBigInt</c> binding
    /// (<c>r-q47-bigint-expr-edges/bi-params-ado-cmd-accdb</c> #80-#168).
    /// </summary>
    private static bool TryFindSimpleEqualityTargetColumn(
        AdoOpenSession session,
        string effectiveSql,
        string paramName,
        bool requirePlainSelect,
        out byte columnTypeCode,
        bool allowGreaterOrEqual = false)
    {
        columnTypeCode = 0;
        string paramKey = paramName is ['[', .., ']'] ? paramName[1..^1] : paramName;
        using CalcDb.Sql.SelectSyntax? syntax = CalcDb.Sql.SqlParser.Parse(effectiveSql, out _);
        if (syntax is not { From.Count: 1, Where: { } where }
            || syntax.From[0] is not CalcDb.Sql.NamedSource ts
            || where.Syntax.Root is not { Kind: CalcDb.Expressions.SyntaxKind.Binary, Left: { Kind: CalcDb.Expressions.SyntaxKind.Name } left, Right: { Kind: CalcDb.Expressions.SyntaxKind.Name } right } bin)
        {
            return false;
        }
        bool opMatches = bin.Operation == CalcDb.Values.Scalar.ScalarOperation.Equal
            || (allowGreaterOrEqual && bin.Operation == CalcDb.Values.Scalar.ScalarOperation.GreaterOrEqual);
        if (!opMatches)
        {
            return false;
        }
        if (requirePlainSelect
            && (syntax.IsUnion || syntax.IsCrosstab || syntax.GroupBy.Count > 0 || syntax.Having is not null))
        {
            return false;
        }
        string? colName = null;
        if (string.Equals(right.Text, paramKey, StringComparison.OrdinalIgnoreCase))
        {
            colName = left.Text;
        }
        else if (bin.Operation == CalcDb.Values.Scalar.ScalarOperation.Equal
            && string.Equals(left.Text, paramKey, StringComparison.OrdinalIgnoreCase))
        {
            colName = right.Text;
        }
        if (colName is null || session.Sql.Table(ts.Name) is not { } table)
        {
            return false;
        }
        foreach (CalcDb.Format.ColumnDescriptor col in table.Columns)
        {
            if (string.Equals(col.Name, colName, StringComparison.OrdinalIgnoreCase))
            {
                columnTypeCode = col.TypeCode;
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Match a plain single-table <c>SELECT ... FROM table WHERE textCol = param0 AND longCol = param1</c>
    /// (<c>evidence/r-oledb-odbc/param-order-binding</c> <c>92ef1f32bf.a1</c> <c>ob</c>/<c>od</c>).
    /// </summary>
    private static bool TryFindConjunctiveTextAndLongEquality(
        AdoOpenSession session,
        string effectiveSql,
        string param0Name,
        string param1Name,
        out string tableName,
        out string textColumnName)
    {
        tableName = "";
        textColumnName = "";
        string key0 = param0Name is ['[', .., ']'] ? param0Name[1..^1] : param0Name;
        string key1 = param1Name is ['[', .., ']'] ? param1Name[1..^1] : param1Name;
        using CalcDb.Sql.SelectSyntax? syntax = CalcDb.Sql.SqlParser.Parse(effectiveSql, out _);
        if (syntax is not { IsUnion: false, IsCrosstab: false, Predicate: CalcDb.Sql.SelectPredicate.All, Top: null, GroupBy.Count: 0, Having: null, From.Count: 1, Where: { } where }
            || syntax.Items.Count == 0
            || syntax.From[0] is not CalcDb.Sql.NamedSource ts
            || where.Syntax.Root is not
            {
                Kind: CalcDb.Expressions.SyntaxKind.Binary,
                Operation: CalcDb.Values.Scalar.ScalarOperation.And,
                Left: { Kind: CalcDb.Expressions.SyntaxKind.Binary, Operation: CalcDb.Values.Scalar.ScalarOperation.Equal, Left: { Kind: CalcDb.Expressions.SyntaxKind.Name } l0, Right: { Kind: CalcDb.Expressions.SyntaxKind.Name } r0 },
                Right: { Kind: CalcDb.Expressions.SyntaxKind.Binary, Operation: CalcDb.Values.Scalar.ScalarOperation.Equal, Left: { Kind: CalcDb.Expressions.SyntaxKind.Name } l1, Right: { Kind: CalcDb.Expressions.SyntaxKind.Name } r1 },
            })
        {
            return false;
        }
        // Only admit plain non-aggregate column/star projections (exclude COUNT(*)/aggregates/subqueries).
        foreach (CalcDb.Sql.SelectItem item in syntax.Items)
        {
            if (!item.Star && item.Expression?.Syntax.Root is not { Kind: CalcDb.Expressions.SyntaxKind.Name })
            {
                return false;
            }
        }
        string? col0 = string.Equals(r0.Text, key0, StringComparison.OrdinalIgnoreCase)
            ? l0.Text
            : string.Equals(l0.Text, key0, StringComparison.OrdinalIgnoreCase) ? r0.Text : null;
        string? col1 = string.Equals(r1.Text, key1, StringComparison.OrdinalIgnoreCase)
            ? l1.Text
            : string.Equals(l1.Text, key1, StringComparison.OrdinalIgnoreCase) ? r1.Text : null;
        if (col0 is null || col1 is null || session.Sql.Table(ts.Name) is not { } table)
        {
            return false;
        }
        CalcDb.Format.ColumnDescriptor? desc0 = null;
        CalcDb.Format.ColumnDescriptor? desc1 = null;
        foreach (CalcDb.Format.ColumnDescriptor col in table.Columns)
        {
            if (string.Equals(col.Name, col0, StringComparison.OrdinalIgnoreCase))
            {
                desc0 = col;
            }
            if (string.Equals(col.Name, col1, StringComparison.OrdinalIgnoreCase))
            {
                desc1 = col;
            }
        }
        if (desc0 is not { TypeCode: CalcDb.Format.NativeTypes.Text } || desc1 is not { TypeCode: CalcDb.Format.NativeTypes.Long })
        {
            return false;
        }
        tableName = ts.Name;
        textColumnName = desc0.Name;
        return true;
    }

    private static bool TryCheckTextColumnHasNoMatch(
        AdoOpenSession session,
        string tableName,
        string textColumnName,
        in NativeVariant textValue,
        out bool noMatch,
        out Failure? refusal)
    {
        noMatch = false;
        refusal = null;
        string probeSql = $"SELECT 1 FROM [{tableName.Replace("]", "]]")}] WHERE [{textColumnName.Replace("]", "]]")}] = __ado_p1";
        using CalcDb.Sql.BoundSelect? probePlan = CalcDb.Sql.BoundSelect.Prepare(probeSql, session.SqlWithViews, out CalcDb.Sql.SqlFailure? prepFail, ansi92Like: true);
        if (probePlan is null)
        {
            refusal = Failure.NotModelled("NotModelled.AdoParamConjunctiveProbe", prepFail?.Message ?? "Conjunctive parameter probe prepare failed");
            return false;
        }
        if (!TryCopyVariant(in textValue, out NativeVariant copy, out int hr))
        {
            refusal = Failure.NotModelled("NotModelled.AdoParamConjunctiveProbe", $"Conjunctive parameter probe copy failed (0x{hr:X8})");
            return false;
        }
        NativeVariant?[] probeParams = [copy];
        try
        {
            SqlExecutionOptions execOptions = AdoSqlExecution.CreateOnDemandOptions(session.ActivePlanCache);
            using ISqlTempStore? tempStore = execOptions.TempStore;
            using CalcDb.Sql.SelectCursor? cursor = CalcDb.Sql.SelectCursor.Open(probePlan, session.Sql, CalcDb.Sql.ResultKind.Snapshot, probeParams, execOptions, out CalcDb.Sql.SqlFailure? openFail);
            if (cursor is null)
            {
                refusal = Failure.NotModelled("NotModelled.AdoParamConjunctiveProbe", openFail?.Message ?? "Conjunctive parameter probe open failed");
                return false;
            }
            noMatch = cursor.Eof;
            return true;
        }
        finally
        {
            Release(probeParams);
        }
    }

    public static void Release(NativeVariant?[]? values)
    {
        if (values is null)
        {
            return;
        }
        for (int i = 0; i < values.Length; i++)
        {
            if (values[i] is { } v)
            {
                CalcDb.Sql.SqlParameters.Release(ref v);
                values[i] = null;
            }
        }
    }

    private static bool TryCopyVariant(in NativeVariant source, out NativeVariant copy, out int hr)
    {
        NativeVariant localCopy = default;
        NativeVariant src = source;
        hr = OleAut.VariantCopy(&localCopy, &src);
        if (hr < 0)
        {
            copy = default;
            return false;
        }
        copy = localCopy;
        return true;
    }

    private static bool TryParseIntegerBstr(in NativeVariant incoming, out int parsedInt)
    {
        // Restrict to integer strings (r-ado-1b/cmd-execute-args #26, param-mutate-after-append #45 test "20");
        // do not silently banker-round fractional/boolean/currency strings via VariantChangeTypeEx.
        ReadOnlySpan<char> rawChars = Bstrs.Chars(incoming.Pointer);
        if (rawChars.IsEmpty)
        {
            parsedInt = 0;
            return false;
        }
        return int.TryParse(rawChars, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out parsedInt);
    }

    private static bool QueryWhereTouchesExtendedDateTime(AdoOpenSession session, string effectiveSql, string paramName)
    {
        string paramKey = paramName is ['[', .., ']'] ? paramName[1..^1] : paramName;
        using CalcDb.Sql.SelectSyntax? syntax = CalcDb.Sql.SqlParser.Parse(effectiveSql, out _);
        if (syntax is null)
        {
            return false;
        }
        return SelectWhereTouchesExtendedDateTime(session, syntax, paramKey);
    }

    private static bool SelectWhereTouchesExtendedDateTime(AdoOpenSession session, CalcDb.Sql.SelectSyntax select, string paramKey)
    {
        HashSet<string>? dt2Cols = null;
        foreach (CalcDb.Sql.SourceSyntax source in select.From)
        {
            CollectExtendedDateTimeColumns(session, source, ref dt2Cols, paramKey, out bool subqueryMatched);
            if (subqueryMatched)
            {
                return true;
            }
        }
        if (select.Where?.Syntax.Root is { } whereRoot)
        {
            bool sawParam = false;
            bool sawDt2 = false;
            if (ScanWhereForParamAndDt2(session, whereRoot, paramKey, dt2Cols, ref sawParam, ref sawDt2) || (sawParam && sawDt2))
            {
                return true;
            }
        }
        foreach (CalcDb.Sql.UnionArm arm in select.Unions)
        {
            if (SelectWhereTouchesExtendedDateTime(session, arm.Select, paramKey))
            {
                return true;
            }
        }
        return false;
    }

    private static void CollectExtendedDateTimeColumns(
        AdoOpenSession session,
        CalcDb.Sql.SourceSyntax source,
        ref HashSet<string>? dt2Cols,
        string paramKey,
        out bool subqueryMatched)
    {
        subqueryMatched = false;
        switch (source)
        {
            case CalcDb.Sql.NamedSource ns:
                if (session.Sql.Table(ns.Name) is { } table)
                {
                    foreach (CalcDb.Format.ColumnDescriptor col in table.Columns)
                    {
                        if (col.TypeCode == CalcDb.Format.NativeTypes.ExtendedDateTime)
                        {
                            (dt2Cols ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase)).Add(col.Name);
                        }
                    }
                }
                break;
            case CalcDb.Sql.JoinSource js:
                CollectExtendedDateTimeColumns(session, js.Left, ref dt2Cols, paramKey, out bool leftMatched);
                if (leftMatched)
                {
                    subqueryMatched = true;
                    return;
                }
                CollectExtendedDateTimeColumns(session, js.Right, ref dt2Cols, paramKey, out subqueryMatched);
                break;
            case CalcDb.Sql.SubquerySource sq:
                subqueryMatched = SelectWhereTouchesExtendedDateTime(session, sq.Query, paramKey);
                break;
        }
    }

    private static bool ScanWhereForParamAndDt2(
        AdoOpenSession session,
        CalcDb.Expressions.SyntaxNode node,
        string paramKey,
        HashSet<string>? dt2Cols,
        ref bool sawParam,
        ref bool sawDt2)
    {
        if (node.Subquery is CalcDb.Sql.SelectSyntax sub && SelectWhereTouchesExtendedDateTime(session, sub, paramKey))
        {
            return true;
        }
        if (node.Kind == CalcDb.Expressions.SyntaxKind.Name && node.Text is { Length: > 0 } text)
        {
            if (string.Equals(text, paramKey, StringComparison.OrdinalIgnoreCase))
            {
                sawParam = true;
            }
            if (dt2Cols is not null)
            {
                int dot = text.LastIndexOf('.');
                string bare = dot >= 0 && dot + 1 < text.Length ? text[(dot + 1)..] : text;
                if (dt2Cols.Contains(bare))
                {
                    sawDt2 = true;
                }
            }
        }
        if (node.Left is { } left && ScanWhereForParamAndDt2(session, left, paramKey, dt2Cols, ref sawParam, ref sawDt2))
        {
            return true;
        }
        if (node.Right is { } right && ScanWhereForParamAndDt2(session, right, paramKey, dt2Cols, ref sawParam, ref sawDt2))
        {
            return true;
        }
        foreach (CalcDb.Expressions.SyntaxNode item in node.Items)
        {
            if (ScanWhereForParamAndDt2(session, item, paramKey, dt2Cols, ref sawParam, ref sawDt2))
            {
                return true;
            }
        }
        return false;
    }
}
