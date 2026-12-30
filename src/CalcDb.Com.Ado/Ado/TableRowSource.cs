using CalcDb.Catalog;
using CalcDb.Com.Com;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Sql;
using CalcDb.Values;

namespace CalcDb.Com.Ado;

/// <summary>Server-side row source over a local table's <see cref="TableCursor"/> (<c>adCmdTableDirect</c>).</summary>
internal sealed class TableRowSource : IAdoRowSource
{
    private readonly AdoOpenSession _session;
    private readonly TableDefinition _table;
    private readonly TableCursor _cursor;
    private readonly AdoFieldDescriptor[] _columns;
    private readonly string[] _heldTables;
    private readonly List<RowId> _rowIds = [];
    private bool _fullyScanned;
    private int _currentIndex = -1;

    private TableRowSource(AdoOpenSession session, TableDefinition table, TableCursor cursor, AdoFieldDescriptor[] columns, string tableName, List<RowId> rowIds, bool fullyScanned)
    {
        _session = session;
        _table = table;
        _cursor = cursor;
        _columns = columns;
        _heldTables = [tableName];
        _rowIds = rowIds;
        _fullyScanned = fullyScanned;
        if (rowIds.Count > 0)
        {
            _cursor.MoveFirst();
            _currentIndex = 0;
        }
    }

    public static TableRowSource? Open(AdoOpenSession session, string tableName, out MappedProviderError? providerError, out Failure? refusal)
    {
        providerError = null;
        refusal = null;
        session.Sql.ClearLastLinkedError();
        TableDefinition? table = session.Sql.Table(tableName);
        if (table is null)
        {
            if (session.Sql.LastLinkedError is not null
                && session.TryLinkedTargetRefusal(SqlFailure.Ace(SqlPhase.Bind, 3078, SqlMessages.NoInputTable(tableName)), out refusal))
            {
                return null;
            }
            providerError = AdoSqlErrors.TableOrQueryNotFound(tableName);
            return null;
        }
        TableCursor? cursor = session.Sql.OpenCursor(table, out string? storageFail);
        if (cursor is null)
        {
            refusal = Failure.NotImplemented($"Recordset.Open adCmdTableDirect storage failure: {storageFail}");
            return null;
        }

        IReadOnlyList<ComplexColumnInfo>? complexInfos = session.Sql.ComplexColumns(tableName, table, out _);
        AdoFieldDescriptor[] columns = [.. table.Columns.Select(c =>
        {
            ComplexColumnInfo? info = c.TypeCode == NativeTypes.Complex
                ? complexInfos?.FirstOrDefault(i => string.Equals(i.ColumnName, c.Name, StringComparison.OrdinalIgnoreCase))
                : null;
            return AdoFieldDescriptor.FromTableColumn(c, complexInfo: info, baseTableName: tableName);
        })];
        AdoFieldDescriptor.AssignClientKeyColumns(
            columns,
            tblName => string.Equals(tblName, tableName, StringComparison.OrdinalIgnoreCase) ? table : null,
            session.Format);
        var rowIds = new List<RowId>();
        bool fullyScanned = false;
        if (cursor.Eof)
        {
            fullyScanned = true;
        }
        else if (cursor.CurrentRow is { } first)
        {
            rowIds.Add(first);
        }
        return new TableRowSource(session, table, cursor, columns, tableName, rowIds, fullyScanned);
    }

    public AdoFieldDescriptor[] Columns => _columns;

    public IReadOnlyList<string> HeldTables => _heldTables;

    public int KnownCount => _fullyScanned ? _rowIds.Count : -1;

    public bool IsEmpty => _rowIds.Count == 0;

    public bool TrySeek(int index, out Failure? failure)
    {
        failure = null;
        if (index < 0)
        {
            return false;
        }
        if (index == _currentIndex)
        {
            return true;
        }
        if (_fullyScanned)
        {
            if (index >= _rowIds.Count)
            {
                return false;
            }
            // Reposition TableCursor by stepping from current or start.
            if (_currentIndex < 0 || index < _currentIndex)
            {
                _cursor.MoveFirst();
                _currentIndex = 0;
            }
            while (_currentIndex < index)
            {
                if (_cursor.MoveNext() != MoveOutcome.Moved)
                {
                    _currentIndex = -1;
                    return false;
                }
                _currentIndex++;
            }
            return true;
        }

        // Lazy forward scan.
        if (_currentIndex < 0 || index < _currentIndex)
        {
            if (_cursor.MoveFirst() != MoveOutcome.Moved)
            {
                _currentIndex = -1;
                _fullyScanned = true;
                return false;
            }
            _currentIndex = 0;
        }
        while (_currentIndex < index)
        {
            if (_cursor.MoveNext() != MoveOutcome.Moved)
            {
                _currentIndex = -1;
                _fullyScanned = true;
                return false;
            }
            _currentIndex++;
            if (_currentIndex >= _rowIds.Count && _cursor.CurrentRow is { } rid)
            {
                _rowIds.Add(rid);
            }
        }
        return true;
    }

    public OwnedVariant? ReadValue(int ordinal, bool isClientCursor, out Failure? failure)
    {
        failure = null;
        AdoFieldDescriptor desc = _columns[ordinal];
        if (desc.MetadataRefusal is { } metaRefusal)
        {
            failure = metaRefusal;
            return null;
        }
        ColumnDescriptor col = _table.Columns[ordinal];
        if (col.TypeCode is NativeTypes.Text or NativeTypes.Memo)
        {
            // D-STRING-1 / RQ-PERF-01 (perf-text-borrowed-consumers): decode borrowed Text/Memo bytes directly into BSTR.
            TextFieldRead text = _cursor.ReadText(col);
            if (text.HasText)
            {
                return AdoFieldValues.FromTextRead(text, desc, isClientCursor, out failure);
            }
            if (!text.Result.Succeeded)
            {
                failure = text.Result.Failure == CursorFailure.DeletedRecord
                    ? AdoSqlErrors.RecordIsDeleted().ComFailure
                    : Failure.NotImplemented($"ADO Field.Value table read failed: {text.Result.Failure} {text.Result.Detail}");
                return null;
            }
            return AdoFieldValues.FromNative(text.Result.Value, desc, isClientCursor, out failure);
        }
        FieldResult raw = _cursor.Read(col);
        if (!raw.Succeeded)
        {
            failure = raw.Failure == CursorFailure.DeletedRecord
                ? AdoSqlErrors.RecordIsDeleted().ComFailure
                : Failure.NotImplemented($"ADO Field.Value table read failed: {raw.Failure} {raw.Detail}");
            return null;
        }
        if (col.TypeCode == NativeTypes.Complex)
        {
            return SelectRowSource.ReadComplexFieldValue(_session, desc, raw.Value, out failure);
        }
        return AdoFieldValues.FromNative(raw.Value, desc, isClientCursor, out failure);
    }

    public CallResult ReadCallResult(int ordinal, bool isClientCursor, out Failure? failure)
    {
        failure = null;
        AdoFieldDescriptor desc = _columns[ordinal];
        if (desc.MetadataRefusal is { } metaRefusal)
        {
            failure = metaRefusal;
            return default;
        }
        ColumnDescriptor col = _table.Columns[ordinal];
        if (col.TypeCode is NativeTypes.Text or NativeTypes.Memo)
        {
            // D-STRING-1 / RQ-PERF-01 (perf-text-borrowed-consumers): decode borrowed Text/Memo bytes directly into inline owned BSTR.
            TextFieldRead text = _cursor.ReadText(col);
            if (text.HasText)
            {
                return AdoFieldValues.CallResultFromTextRead(text, desc, isClientCursor, out failure);
            }
            if (!text.Result.Succeeded)
            {
                failure = text.Result.Failure == CursorFailure.DeletedRecord
                    ? AdoSqlErrors.RecordIsDeleted().ComFailure
                    : Failure.NotImplemented($"ADO Field.Value table read failed: {text.Result.Failure} {text.Result.Detail}");
                return default;
            }
            return AdoFieldValues.CallResultFromNative(text.Result.Value, desc, isClientCursor, out failure);
        }
        FieldResult raw = _cursor.Read(col);
        if (!raw.Succeeded)
        {
            failure = raw.Failure == CursorFailure.DeletedRecord
                ? AdoSqlErrors.RecordIsDeleted().ComFailure
                : Failure.NotImplemented($"ADO Field.Value table read failed: {raw.Failure} {raw.Detail}");
            return default;
        }
        if (col.TypeCode == NativeTypes.Complex)
        {
            OwnedVariant? cx = SelectRowSource.ReadComplexFieldValue(_session, desc, raw.Value, out failure);
            return cx is null ? default : CallResult.Of(cx);
        }
        return AdoFieldValues.CallResultFromNative(raw.Value, desc, isClientCursor, out failure);
    }

    public void Dispose() => _cursor.Dispose();
}
