using System.Buffers.Binary;
using System.Runtime.InteropServices;
using CalcDb.Catalog.Browser;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Portable;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Storage.Browser;
using CalcDb.Values;
using CalcDb.Values.Portable;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Browser;

/// <summary>
/// Portable <see cref="NativeVariant"/> &lt;-&gt; <see cref="OwnedVariant"/> and error translation helpers for
/// <c>W-08/browser-query-write</c> (<c>stzj</c>, <c>II-14</c>, <c>II-11</c>).
/// Keeps all raw variant conversions <c>IsAotCompatible</c>-clean without reflection or Windows P/Invoke.
/// </summary>
internal static unsafe class BrowserSqlVariantBridge
{
    public static PortableServiceResult<OwnedVariant?> ToOwnedVariant(in NativeVariant value, string columnName, string errorSource = "DAO.Field")
    {
        switch ((VarType)value.Vt)
        {
            case VarType.Empty:
            case VarType.Null:
                return PortableServiceResult.Ok<OwnedVariant?>(OwnedVariant.Null());

            case VarType.Bool:
                return PortableServiceResult.Ok<OwnedVariant?>(OwnedVariant.FromBoolean((short)value.Int64 != 0));

            case VarType.UI1:
                return PortableServiceResult.Ok<OwnedVariant?>(OwnedVariant.FromByte((byte)value.Int64));

            case VarType.I2:
                return PortableServiceResult.Ok<OwnedVariant?>(OwnedVariant.FromInt16((short)value.Int64));

            case VarType.I4:
                return PortableServiceResult.Ok<OwnedVariant?>(OwnedVariant.FromInt32((int)value.Int64));

            case VarType.I8:
                return PortableServiceResult.Ok<OwnedVariant?>(OwnedVariant.FromInt64(value.Int64));

            case VarType.Currency:
                return PortableServiceResult.Ok<OwnedVariant?>(OwnedVariant.FromCurrency(value.Int64));

            case VarType.R4:
                return PortableServiceResult.Ok<OwnedVariant?>(OwnedVariant.FromSingle(BitConverter.Int32BitsToSingle((int)value.Int64)));

            case VarType.R8:
                return PortableServiceResult.Ok<OwnedVariant?>(OwnedVariant.FromDouble(value.Double));

            case VarType.Date:
                return PortableServiceResult.Ok<OwnedVariant?>(OwnedVariant.FromDate(value.Double));

            case VarType.Bstr:
            {
                if (value.Pointer == 0)
                {
                    return PortableServiceResult.Ok<OwnedVariant?>(OwnedVariant.FromText(string.Empty));
                }
                ReadOnlySpan<char> chars = Bstrs.Chars(value.Pointer);
                return PortableServiceResult.Ok<OwnedVariant?>(OwnedVariant.FromText(new string(chars)));
            }

            case VarType.Decimal:
            {
                fixed (NativeVariant* ptr = &value)
                {
                    byte* b = (byte*)ptr;
                    DecimalLayout layout = TargetDeclarations.WindowsX64.Decimal;
                    byte scale = b[layout.ScaleOffset];
                    bool negative = (b[layout.SignOffset] & 0x80) != 0;
                    uint hi32 = BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(b + layout.High32Offset, 4));
                    ulong lo64 = BinaryPrimitives.ReadUInt64LittleEndian(new ReadOnlySpan<byte>(b + layout.Low64Offset, 8));
                    return PortableServiceResult.Ok<OwnedVariant?>(OwnedVariant.FromDecimal(new DecimalValue(scale, negative, hi32, lo64)));
                }
            }

            case VarType.Array | VarType.UI1:
            {
                if (value.Pointer == 0)
                {
                    return PortableServiceResult.Ok<OwnedVariant?>(OwnedVariant.Null());
                }
                (int lower, int count) = SafeArrays.Shape(value.Pointer)[0];
                if (count < 0)
                {
                    return PortableServiceResult.Ok<OwnedVariant?>(OwnedVariant.Null());
                }
                if (count == 0)
                {
                    return PortableServiceResult.Ok<OwnedVariant?>(ByteSafeArrayProjection.FromBytes([], lower).ToOwnedVariant());
                }
                byte[] copy = new byte[count];
                new ReadOnlySpan<byte>(SafeArrays.ElementPointer(value.Pointer, lower), count).CopyTo(copy);
                return PortableServiceResult.Ok<OwnedVariant?>(ByteSafeArrayProjection.FromBytes(copy, lower).ToOwnedVariant());
            }

            default:
                return PortableServiceResult.Fail<OwnedVariant?>(
                    PortableDaoErrorBridge.MakeRefusal(
                        "NotModelled.SqlVariantType",
                        $"Column '{columnName}' returned unmodelled VARIANT type {(VarType)value.Vt} (0x{value.Vt:X4}).",
                        errorSource));
        }
    }

    public static PortableServiceFailure FromSqlFailure(SqlFailure failure, string defaultSource)
    {
        ArgumentNullException.ThrowIfNull(failure);

        if (failure.IsNotModelled)
        {
            return PortableDaoErrorBridge.MakeRefusal(failure.NotModelled!, failure.Message, defaultSource);
        }

        if (failure.Kind == SqlFailureKind.Canceled)
        {
            return new PortableServiceFailure(
                PortableHResults.E_FAIL,
                "BrowserQuery.Cancelled",
                failure.Message,
                Source: defaultSource);
        }

        if (failure.Kind == SqlFailureKind.TempWorkFailure)
        {
            return new PortableServiceFailure(
                PortableHResults.E_FAIL,
                failure.FailureCode ?? "TempWork.Failure",
                failure.Message,
                Source: defaultSource);
        }

        if (failure.Kind == SqlFailureKind.ResourceLimit)
        {
            int num = failure.Number != 0 ? failure.Number : 3035;
            return new PortableServiceFailure(
                PortableDaoErrorBridge.DaoHResult(num),
                failure.FailureCode ?? $"Dao.{num}",
                failure.Message,
                Source: defaultSource,
                HelpFile: PortableDaoErrorBridge.HelpFile,
                HelpContext: (uint)(5000000 + num));
        }

        return PortableDaoErrorBridge.MakeDaoFailure(
            failure.Number != 0 ? failure.Number : 3001,
            defaultSource,
            failure.Message);
    }

    public static PortableServiceFailure FromMutationOutcome(
        MutationError? error,
        MutationOpen open,
        string? detail,
        string defaultSource)
    {
        if (error is { } err)
        {
            string source = err.Source switch
            {
                MutationErrorSource.Field => "DAO.Field",
                MutationErrorSource.Recordset => "DAO.Recordset",
                MutationErrorSource.Database => "DAO.Database",
                MutationErrorSource.Workspace => "DAO.Workspace",
                _ => defaultSource,
            };
            return PortableDaoErrorBridge.MakeDaoFailure(err.Number, source, err.Describe());
        }

        string code = detail is not null && detail.StartsWith("NotModelled.", StringComparison.Ordinal)
            ? detail.Split(':')[0].Trim()
            : $"NotModelled.Mutation.{open}";
        return PortableDaoErrorBridge.MakeRefusal(code, detail ?? $"Mutation open branch: {open}.", defaultSource);
    }

    public static PortableServiceFailure FromCursorFailure(CursorFailure failure, string? detail, string source) =>
        failure switch
        {
            CursorFailure.NoCurrentRecord => PortableDaoErrorBridge.MakeDaoFailure(3021, source, PortableDaoErrorBridge.NoCurrentRecord),
            CursorFailure.InvalidBookmark => PortableDaoErrorBridge.MakeDaoFailure(3159, source, PortableDaoErrorBridge.InvalidBookmark),
            CursorFailure.UnknownField => PortableDaoErrorBridge.MakeDaoFailure(3265, source, PortableDaoErrorBridge.ItemNotFound),
            CursorFailure.OutOfRange => PortableDaoErrorBridge.MakeDaoFailure(3001, source, PortableDaoErrorBridge.InvalidArgument),
            CursorFailure.DeletedRecord => PortableDaoErrorBridge.MakeDaoFailure(3167, source, "Record is deleted."),
            CursorFailure.NotObserved => PortableDaoErrorBridge.MakeRefusal("NotObserved.CursorFailure", detail ?? "Cursor failure is not observed.", source),
            _ => new PortableServiceFailure(PortableHResults.E_FAIL, $"Cursor.{failure}", detail ?? failure.ToString(), Source: source),
        };

    public static PortableServiceFailure? CreateBrokerLossFailure(BrowserLifecycleSupervisor? supervisor, string source)
    {
        if (supervisor?.FailureRecord is not { } record)
        {
            return null;
        }
        string code = record.SelectedExit == BrowserFailureExitKind.ReturnError
            ? "BrowserRead.BrokerLossReturnError"
            : "BrowserRead.BrokerCohortAbandoned";
        return new PortableServiceFailure(PortableHResults.E_FAIL, code, record.Detail, Source: source);
    }
}

/// <summary>
/// SQL <c>SELECT</c> / saved <c>QueryDef</c> cursor implementing <see cref="IBrowserQueryWriteCursor"/> over shared
/// <see cref="SelectCursor"/>, bounded <see cref="BrowserSpillTempStore"/> (<c>WASM-SPILL</c>), and
/// <see cref="BrowserMemoryBudget"/> (<c>F-165</c> <c>QueryState</c> accounting; <c>T-PLAT-16/17</c>).
/// </summary>
internal sealed unsafe class BrowserSqlSelectCursor : IBrowserQueryWriteCursor
{
    private const string RecordsetSource = "DAO.Recordset";

    private readonly string _sourceName;
    private readonly short _recordsetType;
    private readonly BoundSelect _plan;
    private readonly SelectCursor _cursor;
    private readonly BrowserSpillTempStore? _spillStore;
    private readonly BrowserMemoryReservation? _queryBudgetReservation;
    private readonly BrowserLifecycleSupervisor? _supervisor;
    private readonly IReadOnlyList<BrowserRecordsetFieldInfo> _fields;
    private readonly CancellationTokenSource _cts;
    private SupervisorFailureRecord? _brokerLossFailure;
    private int _closed;

    public BrowserSqlSelectCursor(
        string sourceName,
        short recordsetType,
        BoundSelect plan,
        SelectCursor cursor,
        BrowserSpillTempStore? spillStore,
        BrowserMemoryReservation? queryBudgetReservation,
        BrowserLifecycleSupervisor? supervisor,
        CancellationTokenSource cts)
    {
        _sourceName = sourceName;
        _recordsetType = recordsetType;
        _plan = plan;
        _cursor = cursor;
        _spillStore = spillStore;
        _queryBudgetReservation = queryBudgetReservation;
        _supervisor = supervisor;
        _cts = cts;
        _fields = BuildFieldInfos(cursor);
    }

    public string SourceName => _sourceName;
    public short RecordsetType => _recordsetType;
    public bool IsSqlCursor => true;
    public bool Updatable => false;
    public short EditMode => 0;
    public bool Bof => _cursor.Bof;
    public bool Eof => _cursor.Eof;
    public bool NoMatch => false;
    public long RecordCount => _recordsetType == PortableDaoTypeCatalog.DbOpenForwardOnly && _cursor.Eof && _cursor.RecordCount > 0
        ? -1
        : _cursor.RecordCount;
    public bool Bookmarkable => _recordsetType != PortableDaoTypeCatalog.DbOpenForwardOnly;
    public int? AbsolutePosition => null;
    public string CurrentIndexName => string.Empty;
    public bool IsClosed => Volatile.Read(ref _closed) != 0;
    public IReadOnlyList<BrowserRecordsetFieldInfo> Fields => _fields;
    public TableDefinition? UnderlyingTable => null;
    public int SpillBackingsUsed => _spillStore?.BackingsAcquiredCount ?? 0;
    public long SpillBytesWritten => _spillStore?.TotalSpillBytesWritten ?? 0;

    public PortableServiceResult<OwnedVariant?> ReadField(int ordinal)
    {
        if (CheckActive("DAO.Field") is { } fault)
        {
            return PortableServiceResult.Fail<OwnedVariant?>(fault);
        }
        if (ordinal < 0 || ordinal >= _fields.Count)
        {
            return PortableServiceResult.Fail<OwnedVariant?>(
                PortableDaoErrorBridge.MakeDaoFailure(3265, "DAO.Field", PortableDaoErrorBridge.ItemNotFound));
        }

        if (_cursor.Bof || _cursor.Eof)
        {
            return PortableServiceResult.Fail<OwnedVariant?>(
                PortableDaoErrorBridge.MakeDaoFailure(3021, "DAO.Field", PortableDaoErrorBridge.NoCurrentRecord));
        }

        if (!_cursor.Read(ordinal, out NativeVariant v, out SqlFailure? readFail))
        {
            return PortableServiceResult.Fail<OwnedVariant?>(
                readFail is not null
                    ? BrowserSqlVariantBridge.FromSqlFailure(readFail, "DAO.Field")
                    : PortableDaoErrorBridge.MakeDaoFailure(3021, "DAO.Field", PortableDaoErrorBridge.NoCurrentRecord));
        }

        return BrowserSqlVariantBridge.ToOwnedVariant(in v, _fields[ordinal].Name, "DAO.Field");
    }

    public PortableServiceResult<int> GetFieldSize(int ordinal)
    {
        if (CheckActive("DAO.Field") is { } fault)
        {
            return PortableServiceResult.Fail<int>(fault);
        }
        if (ordinal < 0 || ordinal >= _fields.Count)
        {
            return PortableServiceResult.Fail<int>(
                PortableDaoErrorBridge.MakeDaoFailure(3265, "DAO.Field", PortableDaoErrorBridge.ItemNotFound));
        }
        if (_fields[ordinal].DaoType is not (11 or 12))
        {
            return PortableServiceResult.Fail<int>(
                PortableDaoErrorBridge.MakeDaoFailure(3259, "DAO.Field", PortableDaoErrorBridge.InvalidFieldType));
        }
        PortableServiceResult<OwnedVariant?> val = ReadField(ordinal);
        if (!val.Succeeded)
        {
            return PortableServiceResult.Fail<int>(val.Failure!);
        }
        using (OwnedVariant? owned = val.Value)
        {
            if (owned is null || owned.Type == VarType.Null)
            {
                return PortableServiceResult.Ok(0);
            }
            if (owned.Type == VarType.Bstr)
            {
                return PortableServiceResult.Ok(owned.BstrBytes()?.Length ?? 0);
            }
            if (PortableNativeValueCodec.TryReadByteArray(owned, out byte[] bytes))
            {
                return PortableServiceResult.Ok(bytes.Length);
            }
            return PortableServiceResult.Ok(0);
        }
    }

    public PortableServiceFailure? WriteField(int ordinal, OwnedVariant value)
    {
        if (CheckActive("DAO.Field") is { } fault)
        {
            return fault;
        }
        return PortableDaoErrorBridge.MakeDaoFailure(3027, "DAO.Field", PortableDaoErrorBridge.ReadOnlyObject);
    }

    public PortableServiceFailure? MoveFirst() => RunMove(_cursor.MoveFirst);
    public PortableServiceFailure? MoveLast() => RunMove(_cursor.MoveLast);
    public PortableServiceFailure? MoveNext() => RunMove(_cursor.MoveNext);
    public PortableServiceFailure? MovePrevious() => RunMove(_cursor.MovePrevious);

    public PortableServiceFailure? Move(int rows, byte[]? startBookmark = null)
    {
        if (startBookmark is not null)
        {
            return PortableDaoErrorBridge.MakeRefusal("NotModelled.SqlSelectBookmarkMove", "Move with StartBookmark on a SQL SelectCursor is not modelled.", RecordsetSource);
        }
        return RunMove(() => _cursor.Move(rows));
    }

    public PortableServiceResult<byte[]> GetBookmark() =>
        PortableServiceResult.Fail<byte[]>(
            PortableDaoErrorBridge.MakeRefusal("NotModelled.SqlSelectBookmark", "Bookmark on a browser SQL SelectCursor is not modelled.", RecordsetSource));

    public PortableServiceFailure? SetBookmark(byte[] bookmark) =>
        PortableDaoErrorBridge.MakeRefusal("NotModelled.SqlSelectBookmark", "Bookmark assignment on a browser SQL SelectCursor is not modelled.", RecordsetSource);

    public PortableServiceResult<float> GetPercentPosition() =>
        PortableServiceResult.Fail<float>(
            PortableDaoErrorBridge.MakeRefusal("NotModelled.SqlSelectPercentPosition", "PercentPosition on a browser SQL SelectCursor is not modelled.", RecordsetSource));

    public PortableServiceFailure? SetPercentPosition(float percent) =>
        PortableDaoErrorBridge.MakeRefusal("NotModelled.SqlSelectPercentPosition", "PercentPosition assignment on a browser SQL SelectCursor is not modelled.", RecordsetSource);

    public PortableServiceFailure? SetAbsolutePosition(int position) =>
        PortableDaoErrorBridge.MakeRefusal("NotModelled.SqlSelectAbsolutePosition", "AbsolutePosition assignment on a browser SQL SelectCursor is not modelled.", RecordsetSource);

    public PortableServiceFailure? SetIndex(string? indexName) =>
        PortableDaoErrorBridge.MakeDaoFailure(3251, RecordsetSource, PortableDaoErrorBridge.NotSupportedForType);

    public PortableServiceFailure? Seek(SeekOperator op, IReadOnlyList<OwnedVariant> keys, uint lcid) =>
        PortableDaoErrorBridge.MakeDaoFailure(3251, RecordsetSource, PortableDaoErrorBridge.NotSupportedForType);

    public PortableServiceFailure? AddNew() =>
        PortableDaoErrorBridge.MakeDaoFailure(3027, RecordsetSource, PortableDaoErrorBridge.ReadOnlyObject);

    public PortableServiceFailure? Edit() =>
        PortableDaoErrorBridge.MakeDaoFailure(3027, RecordsetSource, PortableDaoErrorBridge.ReadOnlyObject);

    public PortableServiceFailure? Update(int updateType = 1, bool force = false) =>
        PortableDaoErrorBridge.MakeDaoFailure(3020, RecordsetSource, PortableDaoErrorBridge.UpdateWithoutAddNewOrEdit);

    public PortableServiceFailure? CancelUpdate() =>
        PortableDaoErrorBridge.MakeDaoFailure(3020, RecordsetSource, PortableDaoErrorBridge.UpdateWithoutAddNewOrEdit);

    public PortableServiceFailure? Delete() =>
        PortableDaoErrorBridge.MakeDaoFailure(3027, RecordsetSource, PortableDaoErrorBridge.ReadOnlyObject);

    public PortableServiceResult<IBrowserQueryWriteCursor> Clone() =>
        PortableServiceResult.Fail<IBrowserQueryWriteCursor>(
            PortableDaoErrorBridge.MakeRefusal("NotModelled.SqlSelectClone", "Clone on a browser SQL SelectCursor is not modelled.", RecordsetSource));

    public void FaultFromBrokerLoss(SupervisorFailureRecord failureRecord)
    {
        Interlocked.CompareExchange(ref _brokerLossFailure, failureRecord, null);
        Close();
    }

    public void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0)
        {
            try
            {
                _cts.Cancel();
            }
            catch
            {
            }

            try
            {
                _cursor.Dispose();
            }
            finally
            {
                try
                {
                    _plan.Dispose();
                }
                finally
                {
                    try
                    {
                        _spillStore?.CancelAndSettle();
                        _spillStore?.Dispose();
                    }
                    finally
                    {
                        _queryBudgetReservation?.Dispose();
                        _cts.Dispose();
                    }
                }
            }
        }
    }

    public void Dispose() => Close();

    private PortableServiceFailure? RunMove(Func<MoveOutcome> move)
    {
        if (CheckActive(RecordsetSource) is { } fault)
        {
            return fault;
        }
        MoveOutcome outcome = move();
        if (_cursor.FetchFailure is { } fetchFail)
        {
            return BrowserSqlVariantBridge.FromSqlFailure(fetchFail, RecordsetSource);
        }
        return outcome switch
        {
            MoveOutcome.Moved or MoveOutcome.ReachedBoundary => null,
            MoveOutcome.NoCurrentRecord => PortableDaoErrorBridge.MakeDaoFailure(3021, RecordsetSource, PortableDaoErrorBridge.NoCurrentRecord),
            MoveOutcome.NotSupported => PortableDaoErrorBridge.MakeDaoFailure(3219, RecordsetSource, PortableDaoErrorBridge.InvalidOperation),
            _ => PortableDaoErrorBridge.MakeRefusal("NotModelled.MoveOutcome", $"MoveOutcome '{outcome}' is not modelled.", RecordsetSource),
        };
    }

    private PortableServiceFailure? CheckActive(string source)
    {
        if (Volatile.Read(ref _brokerLossFailure) is { } localLoss)
        {
            string code = localLoss.SelectedExit == BrowserFailureExitKind.ReturnError
                ? "BrowserRead.BrokerLossReturnError"
                : "BrowserRead.BrokerCohortAbandoned";
            return new PortableServiceFailure(PortableHResults.E_FAIL, code, localLoss.Detail, Source: source);
        }
        if (BrowserSqlVariantBridge.CreateBrokerLossFailure(_supervisor, source) is { } supLoss)
        {
            return supLoss;
        }
        if (IsClosed)
        {
            return PortableDaoErrorBridge.MakeDaoFailure(3420, source, PortableDaoErrorBridge.ObjectInvalid);
        }
        return null;
    }

    private static IReadOnlyList<BrowserRecordsetFieldInfo> BuildFieldInfos(SelectCursor cursor)
    {
        var result = new BrowserRecordsetFieldInfo[cursor.Columns.Count];
        for (int i = 0; i < cursor.Columns.Count; i++)
        {
            ResultColumn col = cursor.Columns[i];
            ColumnDescriptor? underlying = col.SourceColumn?.Column;
            short daoType = checked((short)(col.FieldType ?? (underlying is not null ? ColumnFacts.DaoType(underlying) : null) ?? 10));
            int size = col.Size ?? (underlying is not null ? PortableNativeValueCodec.ComputeFieldSize(underlying) : null) ?? 0;
            int attrs = underlying is not null ? (PortableNativeValueCodec.ComputeReadOnlyFieldAttributes(underlying) ?? 2) : 2;
            int coll = underlying is not null ? PortableNativeValueCodec.ComputeFieldCollatingOrder(underlying) : 1024;
            result[i] = new BrowserRecordsetFieldInfo(
                Name: col.Name,
                Ordinal: i,
                DaoType: daoType,
                Size: size,
                Attributes: attrs,
                CollatingOrder: coll,
                SourceField: col.SourceField ?? string.Empty,
                SourceTable: col.SourceTable ?? string.Empty,
                DataUpdatable: false,
                UnderlyingColumn: underlying);
        }
        return result;
    }
}

/// <summary>
/// Writable (or transaction-overlay-aware) table cursor implementing <see cref="IBrowserQueryWriteCursor"/> over
/// shared <see cref="TableCursor"/> / <see cref="PopulationCursor"/>, <see cref="EditFrame"/>, and
/// <see cref="TransactionCoordinator"/> (<c>W-08/browser-query-write</c>, <c>W-05/resolution-live-rollback</c>).
/// </summary>
internal sealed unsafe class BrowserWritableTableCursor : IBrowserQueryWriteCursor
{
    private const string RecordsetSource = "DAO.Recordset";

    private readonly string _tableName;
    private readonly short _recordsetType;
    private readonly TableDefinition _table;
    private readonly TableEditContext _editContext;
    private readonly TransactionCoordinator _coordinator;
    private TableCursor? _tableCursor;
    private readonly PopulationCursor? _populationCursor;
    private EditFrame _editFrame;
    private readonly bool _updatable;
    private readonly bool _isAce;
    private readonly BrowserMemoryReservation? _cursorReservation;
    private readonly BrowserLifecycleSupervisor? _supervisor;
    private readonly Func<BrowserWritableTableCursor, PortableServiceResult<IBrowserQueryWriteCursor>> _cloneFactory;
    private readonly Func<TableDefinition, TableCursor?>? _reopenTableCursor;
    private readonly Action? _onClosed;
    private readonly IReadOnlyList<BrowserRecordsetFieldInfo> _fields;
    private SupervisorFailureRecord? _brokerLossFailure;
    private int _closed;

    public BrowserWritableTableCursor(
        string tableName,
        short recordsetType,
        TableDefinition table,
        PropertyBlob? propertyBlob,
        TableEditContext editContext,
        TransactionCoordinator coordinator,
        TableCursor? tableCursor,
        PopulationCursor? populationCursor,
        bool updatable,
        bool isAce,
        BrowserMemoryReservation? cursorReservation,
        BrowserLifecycleSupervisor? supervisor,
        Func<BrowserWritableTableCursor, PortableServiceResult<IBrowserQueryWriteCursor>> cloneFactory,
        Func<TableDefinition, TableCursor?>? reopenTableCursor = null,
        Action? onClosed = null)
    {
        _tableName = tableName;
        _recordsetType = recordsetType;
        _table = table;
        _editContext = editContext;
        _coordinator = coordinator;
        _tableCursor = tableCursor;
        _populationCursor = populationCursor;
        _updatable = updatable;
        _isAce = isAce;
        IRecordCursor recordCursor = (IRecordCursor?)tableCursor ?? populationCursor!;
        _editFrame = new EditFrame(editContext, recordCursor, coordinator, updatable)
        {
            DeferInsertTableDefCounts = populationCursor is not null,
        };
        _cursorReservation = cursorReservation;
        _supervisor = supervisor;
        _cloneFactory = cloneFactory;
        _reopenTableCursor = reopenTableCursor;
        _onClosed = onClosed;
        _fields = BuildTableFieldInfos(tableName, table, propertyBlob, updatable);
    }

    public string SourceName => _tableName;
    public short RecordsetType => _recordsetType;
    public bool IsSqlCursor => false;
    public bool Updatable => _editFrame.Updatable;
    public short EditMode => (short)_editFrame.Mode;
    public bool Bof => _tableCursor?.Bof ?? _populationCursor!.Bof;
    public bool Eof => _tableCursor?.Eof ?? _populationCursor!.Eof;
    public bool NoMatch => _tableCursor?.NoMatch ?? _populationCursor!.NoMatch;
    public long RecordCount => _populationCursor is { ForwardOnly: true } fwd && fwd.Eof && fwd.RecordCount > 0
        ? -1
        : (_tableCursor?.RecordCount ?? _populationCursor!.RecordCount);
    public bool Bookmarkable => _recordsetType != PortableDaoTypeCatalog.DbOpenForwardOnly;
    public int? AbsolutePosition => _populationCursor?.Ordinal;
    public string CurrentIndexName => _tableCursor?.Index?.Name ?? string.Empty;
    public bool IsClosed => Volatile.Read(ref _closed) != 0;
    public IReadOnlyList<BrowserRecordsetFieldInfo> Fields => _fields;
    public TableDefinition? UnderlyingTable => _table;
    public int SpillBackingsUsed => 0;
    public long SpillBytesWritten => 0;

    internal TableCursor? InnerTableCursor => _tableCursor;
    internal PopulationCursor? InnerPopulationCursor => _populationCursor;

    public PortableServiceResult<OwnedVariant?> ReadField(int ordinal)
    {
        if (CheckActive("DAO.Field") is { } fault)
        {
            return PortableServiceResult.Fail<OwnedVariant?>(fault);
        }
        if (ordinal < 0 || ordinal >= _table.Columns.Count)
        {
            return PortableServiceResult.Fail<OwnedVariant?>(
                PortableDaoErrorBridge.MakeDaoFailure(3265, "DAO.Field", PortableDaoErrorBridge.ItemNotFound));
        }

        ColumnDescriptor col = _table.Columns[ordinal];
        FieldResult read = _editFrame.Read(col);
        if (read.Failure is { } cf)
        {
            return PortableServiceResult.Fail<OwnedVariant?>(
                BrowserSqlVariantBridge.FromCursorFailure(cf, read.Detail, "DAO.Field"));
        }

        PortableServiceResult<OwnedVariant> projected = PortableNativeValueCodec.ProjectToOwnedVariant(read.Value, col.Name);
        return projected.Succeeded
            ? PortableServiceResult.Ok<OwnedVariant?>(projected.Value)
            : PortableServiceResult.Fail<OwnedVariant?>(projected.Failure!);
    }

    public PortableServiceResult<int> GetFieldSize(int ordinal)
    {
        if (CheckActive("DAO.Field") is { } fault)
        {
            return PortableServiceResult.Fail<int>(fault);
        }
        if (ordinal < 0 || ordinal >= _table.Columns.Count)
        {
            return PortableServiceResult.Fail<int>(
                PortableDaoErrorBridge.MakeDaoFailure(3265, "DAO.Field", PortableDaoErrorBridge.ItemNotFound));
        }
        ColumnDescriptor col = _table.Columns[ordinal];
        if (col.TypeCode is not (NativeTypes.Memo or NativeTypes.Ole))
        {
            return PortableServiceResult.Fail<int>(
                PortableDaoErrorBridge.MakeDaoFailure(3259, "DAO.Field", PortableDaoErrorBridge.InvalidFieldType));
        }
        FieldResult read = _editFrame.Read(col);
        if (read.Failure is { } cf)
        {
            return PortableServiceResult.Fail<int>(BrowserSqlVariantBridge.FromCursorFailure(cf, read.Detail, "DAO.Field"));
        }
        NativeValue val = read.Value;
        int byteCount = val.Kind switch
        {
            NativeKind.Null => 0,
            NativeKind.Text => (val.Text?.Length ?? 0) * 2,
            NativeKind.LongBinary => val.Bytes?.Length ?? 0,
            _ => 0,
        };
        return PortableServiceResult.Ok(byteCount);
    }

    public PortableServiceFailure? WriteField(int ordinal, OwnedVariant value)
    {
        if (CheckActive("DAO.Field") is { } fault)
        {
            return fault;
        }
        if (ordinal < 0 || ordinal >= _table.Columns.Count)
        {
            return PortableDaoErrorBridge.MakeDaoFailure(3265, "DAO.Field", PortableDaoErrorBridge.ItemNotFound);
        }

        ColumnDescriptor col = _table.Columns[ordinal];
        EditOutcome assign = _editFrame.Assign(
            col,
            in *value.Pointer,
            allowDaoConversions: true);
        return assign.Succeeded
            ? null
            : BrowserSqlVariantBridge.FromMutationOutcome(assign.Error, assign.Open, assign.Detail, "DAO.Field");
    }

    public PortableServiceFailure? MoveFirst() => RunMove(() => MoveTableBoundary(first: true));

    public PortableServiceFailure? MoveLast() => RunMove(() => MoveTableBoundary(first: false));

    /// <summary>
    /// Mirrors <c>CalcDb.Com.Dao.Dao.Recordset.MoveTableBoundary</c> (<c>r-cursor-1b/requery-empty-to-populated</c>
    /// call 26, <c>r-q72-polish-ready-gate/timer-find-ado-dao-defaults-accdb</c> call 91): when a storage-order depth-0
    /// ACCDB table-type cursor was opened on an empty table and rows were subsequently inserted, reopen
    /// <see cref="TableCursor"/> against the current extent so boundary navigation sees the newly populated pages.
    /// </summary>
    private MoveOutcome MoveTableBoundary(bool first)
    {
        _editFrame.Discard();
        MoveOutcome outcome = _tableCursor is not null
            ? (first ? _tableCursor.MoveFirst() : _tableCursor.MoveLast())
            : (first ? _populationCursor!.MoveFirst() : _populationCursor!.MoveLast());

        if (outcome == MoveOutcome.NoCurrentRecord
            && _tableCursor is { } tc
            && _reopenTableCursor is not null
            && CurrentIndexName.Length == 0
            && _coordinator.Depth == 0
            && _isAce
            && tc.Bof
            && tc.Eof
            && tc.RecordCount > 0)
        {
            TableCursor? fresh = _reopenTableCursor(tc.Table);
            if (fresh is not null)
            {
                _editFrame.Dispose();
                tc.Dispose();
                _tableCursor = fresh;
                _editFrame = new EditFrame(_editContext, fresh, _coordinator, _updatable);
                outcome = first ? fresh.MoveFirst() : fresh.MoveLast();
            }
        }
        return outcome;
    }

    public PortableServiceFailure? MoveNext() => RunMove(() =>
    {
        _editFrame.Discard();
        return _tableCursor is not null ? _tableCursor.MoveNext() : _populationCursor!.MoveNext();
    });

    public PortableServiceFailure? MovePrevious() => RunMove(() =>
    {
        _editFrame.Discard();
        return _tableCursor is not null ? _tableCursor.MovePrevious() : _populationCursor!.MovePrevious();
    });

    public PortableServiceFailure? Move(int rows, byte[]? startBookmark = null)
    {
        if (CheckActive(RecordsetSource) is { } fault)
        {
            return fault;
        }
        _editFrame.Discard();
        if (startBookmark is not null)
        {
            PortableServiceFailure? bmFail = SetBookmark(startBookmark);
            if (bmFail is not null)
            {
                return bmFail;
            }
        }
        return RunMove(() => _tableCursor is not null ? _tableCursor.Move(rows) : _populationCursor!.Move(rows));
    }

    public PortableServiceResult<byte[]> GetBookmark()
    {
        if (CheckActive(RecordsetSource) is { } fault)
        {
            return PortableServiceResult.Fail<byte[]>(fault);
        }
        if (!Bookmarkable)
        {
            return PortableServiceResult.Fail<byte[]>(
                PortableDaoErrorBridge.MakeDaoFailure(3219, RecordsetSource, PortableDaoErrorBridge.InvalidOperation));
        }
        byte[]? bm = _tableCursor is not null ? _tableCursor.GetBookmark(out CursorFailure? cf) : _populationCursor!.GetBookmark(out cf);
        if (cf is { } err || bm is null)
        {
            return PortableServiceResult.Fail<byte[]>(
                BrowserSqlVariantBridge.FromCursorFailure(cf ?? CursorFailure.NoCurrentRecord, null, RecordsetSource));
        }
        return PortableServiceResult.Ok(bm);
    }

    public PortableServiceFailure? SetBookmark(byte[] bookmark)
    {
        if (CheckActive(RecordsetSource) is { } fault)
        {
            return fault;
        }
        if (!Bookmarkable)
        {
            return PortableDaoErrorBridge.MakeDaoFailure(3219, RecordsetSource, PortableDaoErrorBridge.InvalidOperation);
        }
        _editFrame.Discard();
        CursorFailure? cf = _tableCursor is not null ? _tableCursor.SetBookmark(bookmark) : _populationCursor!.SetBookmark(bookmark);
        return cf is { } err ? BrowserSqlVariantBridge.FromCursorFailure(err, null, RecordsetSource) : null;
    }

    public PortableServiceResult<float> GetPercentPosition()
    {
        if (CheckActive(RecordsetSource) is { } fault)
        {
            return PortableServiceResult.Fail<float>(fault);
        }
        if (!Bookmarkable)
        {
            return PortableServiceResult.Fail<float>(
                PortableDaoErrorBridge.MakeDaoFailure(3219, RecordsetSource, PortableDaoErrorBridge.InvalidOperation));
        }
        float? pct = _tableCursor is not null ? _tableCursor.PercentPosition(out CursorFailure? cf) : _populationCursor!.PercentPosition(out cf);
        if (cf is { } err || pct is null)
        {
            return PortableServiceResult.Fail<float>(
                BrowserSqlVariantBridge.FromCursorFailure(cf ?? CursorFailure.NoCurrentRecord, null, RecordsetSource));
        }
        return PortableServiceResult.Ok(pct.Value);
    }

    public PortableServiceFailure? SetPercentPosition(float percent)
    {
        if (CheckActive(RecordsetSource) is { } fault)
        {
            return fault;
        }
        if (!Bookmarkable)
        {
            return PortableDaoErrorBridge.MakeDaoFailure(3219, RecordsetSource, PortableDaoErrorBridge.InvalidOperation);
        }
        _editFrame.Discard();
        CursorFailure? cf = _tableCursor is not null ? _tableCursor.SetPercentPosition(percent) : _populationCursor!.SetPercentPosition(percent);
        return cf is { } err ? BrowserSqlVariantBridge.FromCursorFailure(err, null, RecordsetSource) : null;
    }

    public PortableServiceFailure? SetAbsolutePosition(int position)
    {
        if (CheckActive(RecordsetSource) is { } fault)
        {
            return fault;
        }
        if (_populationCursor is null)
        {
            return PortableDaoErrorBridge.MakeDaoFailure(3251, RecordsetSource, PortableDaoErrorBridge.NotSupportedForType);
        }
        _editFrame.Discard();
        CursorFailure? cf = _populationCursor.SetAbsolutePosition(position);
        return cf is { } err ? BrowserSqlVariantBridge.FromCursorFailure(err, null, RecordsetSource) : null;
    }

    public PortableServiceFailure? SetIndex(string? indexName)
    {
        if (CheckActive(RecordsetSource) is { } fault)
        {
            return fault;
        }
        if (_tableCursor is null)
        {
            return PortableDaoErrorBridge.MakeDaoFailure(3251, RecordsetSource, PortableDaoErrorBridge.NotSupportedForType);
        }
        _editFrame.Discard();
        IndexRefusal refusal = _tableCursor.SetIndex(indexName);
        if (refusal != IndexRefusal.None)
        {
            return refusal == IndexRefusal.UnknownIndex
                ? PortableDaoErrorBridge.MakeDaoFailure(3800, RecordsetSource, PortableDaoErrorBridge.NotAnIndex(indexName ?? string.Empty))
                : PortableDaoErrorBridge.MakeRefusal($"NotModelled.Index.{refusal}", refusal.ToString(), RecordsetSource);
        }
        return null;
    }

    public PortableServiceFailure? Seek(SeekOperator op, IReadOnlyList<OwnedVariant> keys, uint lcid)
    {
        if (CheckActive(RecordsetSource) is { } fault)
        {
            return fault;
        }
        if (_tableCursor is null)
        {
            return PortableDaoErrorBridge.MakeDaoFailure(3251, RecordsetSource, PortableDaoErrorBridge.NotSupportedForType);
        }
        if (_tableCursor.Index is not { } currentIndex || _table.PhysicalOf(currentIndex) is not { } phys)
        {
            return PortableDaoErrorBridge.MakeDaoFailure(3019, RecordsetSource, PortableDaoErrorBridge.NoCurrentIndex);
        }

        _editFrame.Discard();

        int convertCount = Math.Min(keys.Count, phys.Columns.Count);
        SeekKey[] seekKeys = new SeekKey[convertCount];
        for (int k = 0; k < convertCount; k++)
        {
            int colNum = phys.Columns[k].PhysicalNumber;
            ColumnDescriptor? col = _table.Columns.FirstOrDefault(c => c.PhysicalNumber == colNum);
            if (col is null)
            {
                return PortableDaoErrorBridge.MakeDaoFailure(3250, RecordsetSource, PortableDaoErrorBridge.CouldNotBuildKey);
            }
            PortableServiceResult<SeekKey> converted = PortableNativeValueCodec.TryConvertSeekKey(keys[k], col, lcid);
            if (!converted.Succeeded)
            {
                return converted.Failure!;
            }
            seekKeys[k] = converted.Value;
        }

        if (keys.Count > phys.Columns.Count)
        {
            return PortableDaoErrorBridge.MakeDaoFailure(3250, RecordsetSource, PortableDaoErrorBridge.CouldNotBuildKey);
        }

        IndexRefusal seekRefusal = _tableCursor.Seek(op, seekKeys, out _);
        if (seekRefusal != IndexRefusal.None)
        {
            return seekRefusal switch
            {
                IndexRefusal.NoCurrentIndex => PortableDaoErrorBridge.MakeDaoFailure(3019, RecordsetSource, PortableDaoErrorBridge.NoCurrentIndex),
                IndexRefusal.TooManyKeys => PortableDaoErrorBridge.MakeDaoFailure(3250, RecordsetSource, PortableDaoErrorBridge.CouldNotBuildKey),
                _ => PortableDaoErrorBridge.MakeRefusal($"NotModelled.Seek.{seekRefusal}", seekRefusal.ToString(), RecordsetSource),
            };
        }
        return null;
    }

    public PortableServiceFailure? AddNew()
    {
        if (CheckActive(RecordsetSource) is { } fault)
        {
            return fault;
        }
        EditOutcome outcome = _editFrame.AddNew();
        return outcome.Succeeded
            ? null
            : BrowserSqlVariantBridge.FromMutationOutcome(outcome.Error, outcome.Open, outcome.Detail, RecordsetSource);
    }

    public PortableServiceFailure? Edit()
    {
        if (CheckActive(RecordsetSource) is { } fault)
        {
            return fault;
        }
        EditOutcome outcome = _editFrame.Edit();
        return outcome.Succeeded
            ? null
            : BrowserSqlVariantBridge.FromMutationOutcome(outcome.Error, outcome.Open, outcome.Detail, RecordsetSource);
    }

    public PortableServiceFailure? Update(int updateType = 1, bool force = false)
    {
        if (CheckActive(RecordsetSource) is { } fault)
        {
            return fault;
        }
        UpdateOutcome outcome = _editFrame.Update(updateType, force);
        return outcome.Succeeded
            ? null
            : BrowserSqlVariantBridge.FromMutationOutcome(outcome.Error, outcome.Open, outcome.Detail, RecordsetSource);
    }

    public PortableServiceFailure? CancelUpdate()
    {
        if (CheckActive(RecordsetSource) is { } fault)
        {
            return fault;
        }
        EditOutcome outcome = _editFrame.CancelUpdate();
        return outcome.Succeeded
            ? null
            : BrowserSqlVariantBridge.FromMutationOutcome(outcome.Error, outcome.Open, outcome.Detail, RecordsetSource);
    }

    public PortableServiceFailure? Delete()
    {
        if (CheckActive(RecordsetSource) is { } fault)
        {
            return fault;
        }
        UpdateOutcome outcome = _editFrame.Delete();
        return outcome.Succeeded
            ? null
            : BrowserSqlVariantBridge.FromMutationOutcome(outcome.Error, outcome.Open, outcome.Detail, RecordsetSource);
    }

    public PortableServiceResult<IBrowserQueryWriteCursor> Clone()
    {
        if (CheckActive(RecordsetSource) is { } fault)
        {
            return PortableServiceResult.Fail<IBrowserQueryWriteCursor>(fault);
        }
        if (!Bookmarkable)
        {
            return PortableServiceResult.Fail<IBrowserQueryWriteCursor>(
                PortableDaoErrorBridge.MakeDaoFailure(3219, RecordsetSource, PortableDaoErrorBridge.InvalidOperation));
        }
        return _cloneFactory(this);
    }

    public void FaultFromBrokerLoss(SupervisorFailureRecord failureRecord)
    {
        Interlocked.CompareExchange(ref _brokerLossFailure, failureRecord, null);
        CloseInternal(skipDeferredPublish: true);
    }

    public void Close() => CloseInternal(skipDeferredPublish: false);

    private void CloseInternal(bool skipDeferredPublish)
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0)
        {
            try
            {
                if (skipDeferredPublish)
                {
                    _editFrame.Discard();
                }
                else
                {
                    _editFrame.Dispose();
                }
            }
            catch
            {
                // Best-effort cleanup when broker/session has already failed.
            }
            finally
            {
                _tableCursor?.Dispose();
                _populationCursor?.Dispose();
                _cursorReservation?.Dispose();
                _onClosed?.Invoke();
            }
        }
    }

    public void Dispose() => Close();

    private PortableServiceFailure? RunMove(Func<MoveOutcome> move)
    {
        if (CheckActive(RecordsetSource) is { } fault)
        {
            return fault;
        }
        MoveOutcome outcome = move();
        return outcome switch
        {
            MoveOutcome.Moved or MoveOutcome.ReachedBoundary => null,
            MoveOutcome.NoCurrentRecord => PortableDaoErrorBridge.MakeDaoFailure(3021, RecordsetSource, PortableDaoErrorBridge.NoCurrentRecord),
            MoveOutcome.NotSupported => PortableDaoErrorBridge.MakeDaoFailure(3219, RecordsetSource, PortableDaoErrorBridge.InvalidOperation),
            _ => PortableDaoErrorBridge.MakeRefusal("NotModelled.MoveOutcome", $"MoveOutcome '{outcome}' is not modelled.", RecordsetSource),
        };
    }

    private PortableServiceFailure? CheckActive(string source)
    {
        if (Volatile.Read(ref _brokerLossFailure) is { } localLoss)
        {
            string code = localLoss.SelectedExit == BrowserFailureExitKind.ReturnError
                ? "BrowserRead.BrokerLossReturnError"
                : "BrowserRead.BrokerCohortAbandoned";
            return new PortableServiceFailure(PortableHResults.E_FAIL, code, localLoss.Detail, Source: source);
        }
        if (BrowserSqlVariantBridge.CreateBrokerLossFailure(_supervisor, source) is { } supLoss)
        {
            return supLoss;
        }
        if (IsClosed)
        {
            return PortableDaoErrorBridge.MakeDaoFailure(3420, source, PortableDaoErrorBridge.ObjectInvalid);
        }
        return null;
    }

    private static IReadOnlyList<BrowserRecordsetFieldInfo> BuildTableFieldInfos(
        string tableName,
        TableDefinition table,
        PropertyBlob? blob,
        bool updatable)
    {
        var result = new BrowserRecordsetFieldInfo[table.Columns.Count];
        for (int i = 0; i < table.Columns.Count; i++)
        {
            ColumnDescriptor col = table.Columns[i];
            short daoType = checked((short)(ColumnFacts.DaoType(col) ?? 10));
            int size = PortableNativeValueCodec.ComputeFieldSize(col) ?? 0;
            int attrs = PortableNativeValueCodec.ComputeReadOnlyFieldAttributes(col) ?? 2;
            int coll = PortableNativeValueCodec.ComputeFieldCollatingOrder(col);
            bool req = ReadStoredBool(blob, col.Name, "Required");
            bool azl = ReadStoredBool(blob, col.Name, "AllowZeroLength");
            bool colUpdatable = updatable && col.CalculatedResultType is null && (col.ExtendedFlags & 0xC0) == 0 && col.TypeCode != NativeTypes.Complex;
            result[i] = new BrowserRecordsetFieldInfo(
                Name: col.Name,
                Ordinal: col.Ordinal,
                DaoType: daoType,
                Size: size,
                Attributes: attrs,
                CollatingOrder: coll,
                SourceField: col.Name,
                SourceTable: tableName,
                DataUpdatable: colUpdatable,
                Required: req,
                AllowZeroLength: azl,
                UnderlyingColumn: col);
        }
        return result;
    }

    private static bool ReadStoredBool(PropertyBlob? blob, string colName, string propName)
    {
        StoredProperty? prop = blob?.Map(PropertySectionKind.ColumnValues, colName)?.Properties
            .FirstOrDefault(p => string.Equals(p.Name, propName, StringComparison.OrdinalIgnoreCase));
        return prop is not null && prop.Payload.Length > 0 && prop.Payload[0] != 0;
    }
}
