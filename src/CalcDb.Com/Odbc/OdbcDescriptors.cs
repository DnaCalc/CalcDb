using static CalcDb.Com.Odbc.OdbcAbiConstants;

namespace CalcDb.Com.Odbc;

/// <summary>
/// Role of an ODBC 3.8 descriptor (II-14 §31; A-02 <c>R-ODBC-1</c> <c>ODBC-DESC</c>).
/// Each statement owns four automatic descriptors (<see cref="Ard"/>, <see cref="Apd"/>, <see cref="Ird"/>,
/// <see cref="Ipd"/>); explicit connection-owned application descriptors (<see cref="ExplicitApp"/>) can be
/// associated with one or more statements on the same connection.
/// </summary>
internal enum OdbcDescriptorKind : byte
{
    Ard = 1,
    Apd = 2,
    Ird = 3,
    Ipd = 4,
    ExplicitApp = 5,
}

/// <summary>
/// Mutable record slot (1-based; slot 0 is the bookmark record) inside an <see cref="OdbcDescriptorHandle"/>.
/// </summary>
internal sealed class OdbcDescriptorRecord
{
    public short Type { get; set; }
    public short ConciseType { get; set; }
    public short DatetimeIntervalCode { get; set; }
    public int DatetimeIntervalPrecision { get; set; }
    public nuint Length { get; set; }
    public nint OctetLength { get; set; }
    public short Precision { get; set; }
    public short Scale { get; set; }
    public int NumPrecRadix { get; set; }
    public nint DataPtr { get; set; }
    public nint IndicatorPtr { get; set; }
    public nint OctetLengthPtr { get; set; }
    public short Nullable { get; set; } = SQL_NULLABLE_UNKNOWN;
    public string Name { get; set; } = string.Empty;
    public short Unnamed { get; set; } = SQL_UNNAMED;
    public short ParameterType { get; set; } = SQL_PARAM_INPUT;

    // Metadata fields populated for IRD/IPD (extension seam for W-L6/bound-query-streams nn75).
    public string BaseColumnName { get; set; } = string.Empty;
    public string BaseTableName { get; set; } = string.Empty;
    public string TableName { get; set; } = string.Empty;
    public string SchemaName { get; set; } = string.Empty;
    public string CatalogName { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string TypeName { get; set; } = string.Empty;
    public nint DisplaySize { get; set; }
    public short Unsigned { get; set; }
    public short FixedPrecScale { get; set; }
    public short Updatable { get; set; }
    public short AutoUniqueValue { get; set; }
    public short CaseSensitive { get; set; }
    public short Searchable { get; set; }
    public bool HasExplicitPrecisionScale { get; set; }

    public static OdbcDescriptorRecord CreateDefault(bool isAppDescriptor)
    {
        short defaultType = isAppDescriptor ? SQL_C_DEFAULT : SQL_UNKNOWN_TYPE;
        return new OdbcDescriptorRecord
        {
            Type = defaultType,
            ConciseType = defaultType,
            Nullable = SQL_NULLABLE_UNKNOWN,
            Unnamed = SQL_UNNAMED,
            ParameterType = SQL_PARAM_INPUT,
        };
    }

    public OdbcDescriptorRecord Clone() => new()
    {
        Type = Type,
        ConciseType = ConciseType,
        DatetimeIntervalCode = DatetimeIntervalCode,
        DatetimeIntervalPrecision = DatetimeIntervalPrecision,
        Length = Length,
        OctetLength = OctetLength,
        Precision = Precision,
        Scale = Scale,
        NumPrecRadix = NumPrecRadix,
        DataPtr = DataPtr,
        IndicatorPtr = IndicatorPtr,
        OctetLengthPtr = OctetLengthPtr,
        Nullable = Nullable,
        Name = Name,
        Unnamed = Unnamed,
        ParameterType = ParameterType,
        BaseColumnName = BaseColumnName,
        BaseTableName = BaseTableName,
        TableName = TableName,
        SchemaName = SchemaName,
        CatalogName = CatalogName,
        Label = Label,
        TypeName = TypeName,
        DisplaySize = DisplaySize,
        Unsigned = Unsigned,
        FixedPrecScale = FixedPrecScale,
        Updatable = Updatable,
        AutoUniqueValue = AutoUniqueValue,
        CaseSensitive = CaseSensitive,
        Searchable = Searchable,
        HasExplicitPrecisionScale = HasExplicitPrecisionScale,
    };
}

/// <summary>
/// Immutable captured descriptor binding slot (II-14 §31: immutable captured binding plan for active operations,
/// keyed by descriptor generation so subsequent public descriptor edits take effect on later calls without
/// tearing an active operation). Extension seam for <c>W-L6/bound-query-streams</c> (<c>nn75</c>).
/// </summary>
internal readonly record struct OdbcBoundSlot(
    short Ordinal,
    short Type,
    short ConciseType,
    short DatetimeIntervalCode,
    nuint Length,
    nint OctetLength,
    short Precision,
    short Scale,
    nint DataPtr,
    nint IndicatorPtr,
    nint OctetLengthPtr,
    bool HasExplicitPrecisionScale = false,
    short ParameterType = SQL_PARAM_INPUT);

/// <summary>
/// Immutable binding-plan snapshot captured from an application descriptor (<c>ARD</c>/<c>APD</c>/explicit).
/// </summary>
internal sealed record OdbcBindingPlanSnapshot(
    nint DescriptorHandle,
    long Generation,
    nuint ArraySize,
    uint BindType,
    nint BindOffsetPtr,
    nint ArrayStatusPtr,
    OdbcBoundSlot[] Slots);

/// <summary>
/// ODBC 3.8 descriptor handle (<c>SQL_HANDLE_DESC</c>; II-14 §§31–32; A-02 <c>R-ODBC-1</c> <c>ODBC-DESC</c>,
/// <c>T-PLAT-58/59</c>).
/// </summary>
internal sealed class OdbcDescriptorHandle : OdbcHandle
{
    private readonly List<OdbcDescriptorRecord> _records = [];
    private readonly Lock _assocGate = new();
    private readonly HashSet<OdbcStatementHandle> _ardStatements = [];
    private readonly HashSet<OdbcStatementHandle> _apdStatements = [];

    public OdbcDescriptorHandle(
        nint handleValue,
        OdbcConnectionHandle parentConnection,
        OdbcStatementHandle? ownerStatement,
        OdbcDescriptorKind kind)
        : base(handleValue, SQL_HANDLE_DESC)
    {
        ParentConnection = parentConnection;
        OwnerStatement = ownerStatement;
        Kind = kind;
        // Record 0 is the bookmark record; Count counts 1..Count records.
        _records.Add(OdbcDescriptorRecord.CreateDefault(IsAppDescriptor));
    }

    public OdbcConnectionHandle ParentConnection { get; }
    public OdbcStatementHandle? OwnerStatement { get; }
    public OdbcDescriptorKind Kind { get; }

    public short AllocType => OwnerStatement is null ? SQL_DESC_ALLOC_USER : SQL_DESC_ALLOC_AUTO;
    public bool IsAutomatic => OwnerStatement is not null;
    public bool IsIrd => Kind == OdbcDescriptorKind.Ird;
    public bool IsIpd => Kind == OdbcDescriptorKind.Ipd;
    public bool IsAppDescriptor => Kind is OdbcDescriptorKind.Ard or OdbcDescriptorKind.Apd or OdbcDescriptorKind.ExplicitApp;

    /// <summary>Monotonically incremented on every header or record edit (II-14 §31).</summary>
    public long Generation { get; private set; } = 1;

    // Header fields
    public short Count => (short)(_records.Count - 1);
    public nuint ArraySize { get; set; } = 1;
    public nint ArrayStatusPtr { get; set; }
    public nint BindOffsetPtr { get; set; }
    public uint BindType { get; set; } = SQL_BIND_BY_COLUMN;
    public nint RowsProcessedPtr { get; set; }

    public int AssociatedArdStatementCount { get { lock (_assocGate) { return _ardStatements.Count; } } }
    public int AssociatedApdStatementCount { get { lock (_assocGate) { return _apdStatements.Count; } } }

    internal void AttachArdStatement(OdbcStatementHandle stmt) { lock (_assocGate) { _ardStatements.Add(stmt); } }
    internal void DetachArdStatement(OdbcStatementHandle stmt) { lock (_assocGate) { _ardStatements.Remove(stmt); } }
    internal void AttachApdStatement(OdbcStatementHandle stmt) { lock (_assocGate) { _apdStatements.Add(stmt); } }
    internal void DetachApdStatement(OdbcStatementHandle stmt) { lock (_assocGate) { _apdStatements.Remove(stmt); } }

    internal void RevertAllAssociatedStatements()
    {
        OdbcStatementHandle[] ards;
        OdbcStatementHandle[] apds;
        lock (_assocGate)
        {
            ards = _ardStatements.Count > 0 ? [.. _ardStatements] : [];
            apds = _apdStatements.Count > 0 ? [.. _apdStatements] : [];
            _ardStatements.Clear();
            _apdStatements.Clear();
        }
        foreach (OdbcStatementHandle stmt in ards)
        {
            stmt.RevertArdToImplicit();
        }
        foreach (OdbcStatementHandle stmt in apds)
        {
            stmt.RevertApdToImplicit();
        }
    }

    internal void SetCountInternal(short newCount)
    {
        int targetLen = newCount + 1;
        while (_records.Count < targetLen)
        {
            _records.Add(OdbcDescriptorRecord.CreateDefault(IsAppDescriptor));
        }
        if (_records.Count > targetLen)
        {
            _records.RemoveRange(targetLen, _records.Count - targetLen);
        }
        BumpGeneration();
    }

    internal OdbcDescriptorRecord EnsureRecordInternal(short recNumber)
    {
        if (recNumber > Count)
        {
            SetCountInternal(recNumber);
        }
        return _records[recNumber];
    }

    internal OdbcDescriptorRecord? TryGetRecord(short recNumber) =>
        recNumber >= 0 && recNumber < _records.Count ? _records[recNumber] : null;

    internal void BumpGeneration() => Generation++;

    /// <summary>Captures an immutable binding plan snapshot for active execution (II-14 §31).</summary>
    public OdbcBindingPlanSnapshot CaptureBindingPlan()
    {
        int count = Count;
        OdbcBoundSlot[] slots = new OdbcBoundSlot[count];
        for (int i = 1; i <= count; i++)
        {
            OdbcDescriptorRecord r = _records[i];
            slots[i - 1] = new OdbcBoundSlot(
                Ordinal: (short)i,
                Type: r.Type,
                ConciseType: r.ConciseType,
                DatetimeIntervalCode: r.DatetimeIntervalCode,
                Length: r.Length,
                OctetLength: r.OctetLength,
                Precision: r.Precision,
                Scale: r.Scale,
                DataPtr: r.DataPtr,
                IndicatorPtr: r.IndicatorPtr,
                OctetLengthPtr: r.OctetLengthPtr,
                HasExplicitPrecisionScale: r.HasExplicitPrecisionScale,
                ParameterType: r.ParameterType);
        }
        return new OdbcBindingPlanSnapshot(
            DescriptorHandle: HandleValue,
            Generation: Generation,
            ArraySize: ArraySize,
            BindType: BindType,
            BindOffsetPtr: BindOffsetPtr,
            ArrayStatusPtr: ArrayStatusPtr,
            Slots: slots);
    }

    /// <summary>
    /// Updates an ARD slot for <c>SQLBindCol</c>, or unbinds it when both <paramref name="dataPtr"/> and
    /// <paramref name="strLenOrIndPtr"/> are null (shrinking <c>SQL_DESC_COUNT</c> to the highest remaining bound slot).
    /// </summary>
    internal void BindColumnInternal(
        short columnNumber,
        short targetType,
        nint dataPtr,
        nint bufferLength,
        nint strLenOrIndPtr)
    {
        if (dataPtr == 0 && strLenOrIndPtr == 0)
        {
            if (columnNumber <= Count)
            {
                _records[columnNumber] = OdbcDescriptorRecord.CreateDefault(IsAppDescriptor);
                // Shrink Count to highest remaining bound slot (preserving bookmark record 0).
                int newCount = Count;
                while (newCount > 0 &&
                       _records[newCount].DataPtr == 0 &&
                       _records[newCount].IndicatorPtr == 0 &&
                       _records[newCount].OctetLengthPtr == 0)
                {
                    newCount--;
                }
                if (newCount < Count)
                {
                    _records.RemoveRange(newCount + 1, Count - newCount);
                }
                BumpGeneration();
            }
            return;
        }

        OdbcDescriptorRecord rec = EnsureRecordInternal(columnNumber);
        ApplyConciseType(rec, targetType);
        rec.HasExplicitPrecisionScale = false;
        if (bufferLength > 0 || OdbcTypeMapping.IsVariableLengthCType(targetType))
        {
            rec.OctetLength = bufferLength;
        }
        rec.DataPtr = dataPtr;
        rec.OctetLengthPtr = strLenOrIndPtr;
        rec.IndicatorPtr = strLenOrIndPtr;
        BumpGeneration();
    }

    /// <summary>Updates an APD slot for <c>SQLBindParameter</c>.</summary>
    internal void BindParameterApdInternal(
        short paramNumber,
        short valueType,
        nint dataPtr,
        nint bufferLength,
        nint strLenOrIndPtr)
    {
        OdbcDescriptorRecord rec = EnsureRecordInternal(paramNumber);
        ApplyConciseType(rec, valueType);
        rec.HasExplicitPrecisionScale = false;
        if (bufferLength > 0 || OdbcTypeMapping.IsVariableLengthCType(valueType))
        {
            rec.OctetLength = bufferLength;
        }
        rec.DataPtr = dataPtr;
        rec.OctetLengthPtr = strLenOrIndPtr;
        rec.IndicatorPtr = strLenOrIndPtr;
        BumpGeneration();
    }

    /// <summary>Updates an IPD slot for <c>SQLBindParameter</c>.</summary>
    internal void BindParameterIpdInternal(
        short paramNumber,
        short inputOutputType,
        short sqlType,
        nuint columnSize,
        short decimalDigits)
    {
        OdbcDescriptorRecord rec = EnsureRecordInternal(paramNumber);
        ApplyConciseType(rec, sqlType);
        rec.ParameterType = inputOutputType;
        rec.Length = columnSize;
        if (sqlType is SQL_DECIMAL or SQL_NUMERIC)
        {
            rec.Precision = (short)Math.Clamp(columnSize, 1, 38);
            rec.Scale = decimalDigits;
            rec.HasExplicitPrecisionScale = true;
        }
        else if (sqlType is SQL_TYPE_TIMESTAMP or SQL_TYPE_TIME)
        {
            rec.Precision = decimalDigits;
        }
        BumpGeneration();
    }

    /// <summary>Populates IRD records <c>1..N</c> from bound <c>CalcDb.Sql</c> result column metadata.</summary>
    internal void PopulateIrd(IReadOnlyList<OdbcColumnMetadata> columns)
    {
        // Preserve record 0 (bookmark) and header pointers (ArrayStatusPtr / RowsProcessedPtr).
        if (_records.Count > 1)
        {
            _records.RemoveRange(1, _records.Count - 1);
        }

        for (int i = 0; i < columns.Count; i++)
        {
            OdbcColumnMetadata col = columns[i];
            _records.Add(new OdbcDescriptorRecord
            {
                Type = col.VerboseType,
                ConciseType = col.ConciseType,
                DatetimeIntervalCode = col.DatetimeIntervalCode,
                Length = col.ColumnSize,
                OctetLength = col.OctetLength,
                Precision = col.Precision,
                Scale = col.Scale,
                NumPrecRadix = col.NumPrecRadix,
                Nullable = col.Nullable,
                Name = col.Name,
                Unnamed = col.Name.Length == 0 ? SQL_UNNAMED : SQL_NAMED,
                Label = col.Name,
                BaseColumnName = col.BaseColumnName,
                TableName = col.TableName,
                BaseTableName = col.BaseTableName,
                TypeName = col.TypeName,
                DisplaySize = col.DisplaySize,
                Unsigned = col.Unsigned,
                FixedPrecScale = col.FixedPrecScale,
                Updatable = SQL_ATTR_READONLY,
                AutoUniqueValue = col.AutoUniqueValue,
                CaseSensitive = col.CaseSensitive,
                Searchable = col.Searchable,
                ParameterType = SQL_RESULT_COL,
            });
        }
        BumpGeneration();
    }

    public unsafe short GetFieldW(
        short recNumber,
        short fieldIdentifier,
        void* valuePtr,
        int bufferLengthBytes,
        int* stringLengthPtr)
    {
        Diagnostics.Clear();

        // Header fields ignore RecNumber.
        switch (fieldIdentifier)
        {
            case SQL_DESC_ALLOC_TYPE:
                WriteSmallInt(AllocType, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;

            case SQL_DESC_COUNT:
                WriteSmallInt(Count, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;

            case SQL_DESC_ARRAY_SIZE:
                WriteULen(ArraySize, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;

            case SQL_DESC_ARRAY_STATUS_PTR:
                WritePointer(ArrayStatusPtr, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;

            case SQL_DESC_BIND_OFFSET_PTR:
                WritePointer(BindOffsetPtr, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;

            case SQL_DESC_BIND_TYPE:
                WriteUInt(BindType, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;

            case SQL_DESC_ROWS_PROCESSED_PTR:
                WritePointer(RowsProcessedPtr, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
        }

        // Record fields require 0 <= recNumber <= Count (0 is bookmark; > Count returns SQL_NO_DATA).
        if (recNumber < 0)
        {
            return Diagnostics.PostError("07009", 0, $"Invalid descriptor index {recNumber}.");
        }
        if (recNumber > Count)
        {
            Diagnostics.SetReturnCode(SQL_NO_DATA);
            return SQL_NO_DATA;
        }

        OdbcDescriptorRecord rec = _records[recNumber];
        switch (fieldIdentifier)
        {
            case SQL_DESC_TYPE:
                WriteSmallInt(rec.Type, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
            case SQL_DESC_CONCISE_TYPE:
                WriteSmallInt(rec.ConciseType, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
            case SQL_DESC_DATETIME_INTERVAL_CODE:
                WriteSmallInt(rec.DatetimeIntervalCode, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
            case SQL_DESC_DATETIME_INTERVAL_PRECISION:
                WriteInt(rec.DatetimeIntervalPrecision, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
            case SQL_DESC_LENGTH:
                WriteULen(rec.Length, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
            case SQL_DESC_OCTET_LENGTH:
                WriteLen(rec.OctetLength, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
            case SQL_DESC_PRECISION:
                WriteSmallInt(rec.Precision, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
            case SQL_DESC_SCALE:
                WriteSmallInt(rec.Scale, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
            case SQL_DESC_NUM_PREC_RADIX:
                WriteInt(rec.NumPrecRadix, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
            case SQL_DESC_DATA_PTR:
                WritePointer(rec.DataPtr, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
            case SQL_DESC_INDICATOR_PTR:
                WritePointer(rec.IndicatorPtr, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
            case SQL_DESC_OCTET_LENGTH_PTR:
                WritePointer(rec.OctetLengthPtr, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
            case SQL_DESC_NULLABLE:
                WriteSmallInt(rec.Nullable, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
            case SQL_DESC_UNNAMED:
                WriteSmallInt(rec.Unnamed, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
            case SQL_DESC_PARAMETER_TYPE:
                WriteSmallInt(rec.ParameterType, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
            case SQL_DESC_DISPLAY_SIZE:
                WriteLen(rec.DisplaySize, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
            case SQL_DESC_UNSIGNED:
                WriteSmallInt(rec.Unsigned, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
            case SQL_DESC_FIXED_PREC_SCALE:
                WriteSmallInt(rec.FixedPrecScale, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
            case SQL_DESC_UPDATABLE:
                WriteSmallInt(rec.Updatable, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
            case SQL_DESC_AUTO_UNIQUE_VALUE:
                WriteSmallInt(rec.AutoUniqueValue, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
            case SQL_DESC_CASE_SENSITIVE:
                WriteSmallInt(rec.CaseSensitive, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;
            case SQL_DESC_SEARCHABLE:
                WriteSmallInt(rec.Searchable, valuePtr, stringLengthPtr);
                return SQL_SUCCESS;

            case SQL_DESC_NAME:
                return WriteStringField(rec.Name, valuePtr, bufferLengthBytes, stringLengthPtr);
            case SQL_DESC_BASE_COLUMN_NAME:
                return WriteStringField(rec.BaseColumnName, valuePtr, bufferLengthBytes, stringLengthPtr);
            case SQL_DESC_BASE_TABLE_NAME:
                return WriteStringField(rec.BaseTableName, valuePtr, bufferLengthBytes, stringLengthPtr);
            case SQL_DESC_TABLE_NAME:
                return WriteStringField(rec.TableName, valuePtr, bufferLengthBytes, stringLengthPtr);
            case SQL_DESC_SCHEMA_NAME:
                return WriteStringField(rec.SchemaName, valuePtr, bufferLengthBytes, stringLengthPtr);
            case SQL_DESC_CATALOG_NAME:
                return WriteStringField(rec.CatalogName, valuePtr, bufferLengthBytes, stringLengthPtr);
            case SQL_DESC_LABEL:
                return WriteStringField(rec.Label, valuePtr, bufferLengthBytes, stringLengthPtr);
            case SQL_DESC_TYPE_NAME:
                return WriteStringField(rec.TypeName, valuePtr, bufferLengthBytes, stringLengthPtr);

            default:
                return Diagnostics.PostError("HY091", 0, $"Invalid descriptor field identifier {fieldIdentifier}.");
        }
    }

    public unsafe short SetFieldW(
        short recNumber,
        short fieldIdentifier,
        void* valuePtr,
        int bufferLengthBytes)
    {
        Diagnostics.Clear();

        // ODBC 3.8 IRD rule: only SQL_DESC_ARRAY_STATUS_PTR and SQL_DESC_ROWS_PROCESSED_PTR are modifiable
        // header fields on an IRD; every other IRD field fails with HY016.
        if (IsIrd)
        {
            if (fieldIdentifier == SQL_DESC_ARRAY_STATUS_PTR)
            {
                ArrayStatusPtr = (nint)valuePtr;
                BumpGeneration();
                return SQL_SUCCESS;
            }
            if (fieldIdentifier == SQL_DESC_ROWS_PROCESSED_PTR)
            {
                RowsProcessedPtr = (nint)valuePtr;
                BumpGeneration();
                return SQL_SUCCESS;
            }
            return Diagnostics.PostError("HY016", 0, "Cannot modify an implementation row descriptor.");
        }

        // Read-only header field.
        if (fieldIdentifier == SQL_DESC_ALLOC_TYPE)
        {
            return Diagnostics.PostError("HY091", 0, "SQL_DESC_ALLOC_TYPE is read-only.");
        }

        // Header fields ignore RecNumber.
        switch (fieldIdentifier)
        {
            case SQL_DESC_COUNT:
                {
                    long countVal = (nint)valuePtr;
                    if (countVal < 0 || countVal > short.MaxValue)
                    {
                        return Diagnostics.PostError("07009", 0, $"Invalid descriptor count {countVal}.");
                    }
                    SetCountInternal((short)countVal);
                    return SQL_SUCCESS;
                }

            case SQL_DESC_ARRAY_SIZE:
                {
                    nuint arraySize = unchecked((nuint)(nint)valuePtr);
                    if (arraySize == 0)
                    {
                        return Diagnostics.PostError("HY024", 0, "SQL_DESC_ARRAY_SIZE must be >= 1.");
                    }
                    ArraySize = arraySize;
                    BumpGeneration();
                    return SQL_SUCCESS;
                }

            case SQL_DESC_ARRAY_STATUS_PTR:
                ArrayStatusPtr = (nint)valuePtr;
                BumpGeneration();
                return SQL_SUCCESS;

            case SQL_DESC_BIND_OFFSET_PTR:
                BindOffsetPtr = (nint)valuePtr;
                BumpGeneration();
                return SQL_SUCCESS;

            case SQL_DESC_BIND_TYPE:
                {
                    long bindTypeVal = (nint)valuePtr;
                    if (bindTypeVal < 0 || bindTypeVal > uint.MaxValue)
                    {
                        return Diagnostics.PostError("HY024", 0, $"Invalid SQL_DESC_BIND_TYPE value {bindTypeVal}.");
                    }
                    BindType = (uint)bindTypeVal;
                    BumpGeneration();
                    return SQL_SUCCESS;
                }

            case SQL_DESC_ROWS_PROCESSED_PTR:
                RowsProcessedPtr = (nint)valuePtr;
                BumpGeneration();
                return SQL_SUCCESS;
        }

        // Record fields require recNumber >= 0 (0 = bookmark; > Count auto-expands Count).
        if (recNumber < 0)
        {
            return Diagnostics.PostError("07009", 0, $"Invalid descriptor index {recNumber}.");
        }

        // Read-only record fields on application/IPD descriptors.
        if (fieldIdentifier is SQL_DESC_NULLABLE or SQL_DESC_DISPLAY_SIZE or SQL_DESC_UNSIGNED or
            SQL_DESC_FIXED_PREC_SCALE or SQL_DESC_UPDATABLE or SQL_DESC_AUTO_UNIQUE_VALUE or
            SQL_DESC_CASE_SENSITIVE or SQL_DESC_SEARCHABLE or SQL_DESC_BASE_COLUMN_NAME or
            SQL_DESC_BASE_TABLE_NAME or SQL_DESC_TABLE_NAME or SQL_DESC_SCHEMA_NAME or
            SQL_DESC_CATALOG_NAME or SQL_DESC_LABEL or SQL_DESC_TYPE_NAME)
        {
            return Diagnostics.PostError("HY091", 0, $"Descriptor field {fieldIdentifier} is read-only.");
        }

        // Validate fieldIdentifier, valuePtr narrowing, string length, and consistency BEFORE
        // expanding Count / creating records so a failing SQLSetDescFieldW never mutates Count or Generation.
        switch (fieldIdentifier)
        {
            case SQL_DESC_TYPE:
                {
                    if (!TryReadSmallIntValue(valuePtr, out short newType) || !IsRecognizedVerboseType(newType))
                    {
                        return Diagnostics.PostError("HY021", 0, $"Invalid SQL_DESC_TYPE value {(nint)valuePtr}.");
                    }
                    OdbcDescriptorRecord rec = EnsureRecordInternal(recNumber);
                    ApplyVerboseType(rec, newType);
                    BumpGeneration();
                    return SQL_SUCCESS;
                }

            case SQL_DESC_CONCISE_TYPE:
                {
                    if (!TryReadSmallIntValue(valuePtr, out short concise) || !IsRecognizedConciseType(concise))
                    {
                        return Diagnostics.PostError("HY021", 0, $"Invalid SQL_DESC_CONCISE_TYPE value {(nint)valuePtr}.");
                    }
                    OdbcDescriptorRecord rec = EnsureRecordInternal(recNumber);
                    ApplyConciseType(rec, concise);
                    BumpGeneration();
                    return SQL_SUCCESS;
                }

            case SQL_DESC_DATETIME_INTERVAL_CODE:
                {
                    if (!TryReadSmallIntValue(valuePtr, out short subCode))
                    {
                        return Diagnostics.PostError("HY021", 0, $"Invalid SQL_DESC_DATETIME_INTERVAL_CODE value {(nint)valuePtr}.");
                    }
                    short existingType = recNumber <= Count
                        ? _records[recNumber].Type
                        : (IsAppDescriptor ? SQL_C_DEFAULT : SQL_UNKNOWN_TYPE);
                    if (!TryResolveDatetimeIntervalConciseType(existingType, subCode, out short? resolvedConcise))
                    {
                        return Diagnostics.PostError("HY021", 0, $"SQL_DESC_DATETIME_INTERVAL_CODE {subCode} is inconsistent with SQL_DESC_TYPE {existingType}.");
                    }
                    OdbcDescriptorRecord rec = EnsureRecordInternal(recNumber);
                    if (resolvedConcise is short concise)
                    {
                        ApplyConciseType(rec, concise);
                    }
                    else
                    {
                        rec.DatetimeIntervalCode = 0;
                        rec.DataPtr = 0;
                    }
                    BumpGeneration();
                    return SQL_SUCCESS;
                }

            case SQL_DESC_DATETIME_INTERVAL_PRECISION:
                {
                    if (!TryReadIntValue(valuePtr, out int dtPrec) || dtPrec < 0)
                    {
                        return Diagnostics.PostError("HY024", 0, $"Invalid SQL_DESC_DATETIME_INTERVAL_PRECISION value {(nint)valuePtr}.");
                    }
                    OdbcDescriptorRecord rec = EnsureRecordInternal(recNumber);
                    rec.DatetimeIntervalPrecision = dtPrec;
                    rec.DataPtr = 0;
                    BumpGeneration();
                    return SQL_SUCCESS;
                }

            case SQL_DESC_LENGTH:
                {
                    OdbcDescriptorRecord rec = EnsureRecordInternal(recNumber);
                    rec.Length = unchecked((nuint)(nint)valuePtr);
                    rec.DataPtr = 0;
                    BumpGeneration();
                    return SQL_SUCCESS;
                }

            case SQL_DESC_OCTET_LENGTH:
                {
                    nint octLen = (nint)valuePtr;
                    if (octLen < 0)
                    {
                        return Diagnostics.PostError("HY090", 0, $"Invalid SQL_DESC_OCTET_LENGTH {octLen}.");
                    }
                    OdbcDescriptorRecord rec = EnsureRecordInternal(recNumber);
                    rec.OctetLength = octLen;
                    rec.DataPtr = 0;
                    BumpGeneration();
                    return SQL_SUCCESS;
                }

            case SQL_DESC_PRECISION:
                {
                    if (!TryReadSmallIntValue(valuePtr, out short precision) || precision < 0)
                    {
                        return Diagnostics.PostError("HY024", 0, $"Invalid SQL_DESC_PRECISION {(nint)valuePtr}.");
                    }
                    OdbcDescriptorRecord rec = EnsureRecordInternal(recNumber);
                    rec.Precision = precision;
                    rec.HasExplicitPrecisionScale = true;
                    rec.DataPtr = 0;
                    BumpGeneration();
                    return SQL_SUCCESS;
                }

            case SQL_DESC_SCALE:
                {
                    if (!TryReadSmallIntValue(valuePtr, out short scale))
                    {
                        return Diagnostics.PostError("HY024", 0, $"Invalid SQL_DESC_SCALE {(nint)valuePtr}.");
                    }
                    OdbcDescriptorRecord rec = EnsureRecordInternal(recNumber);
                    rec.Scale = scale;
                    rec.HasExplicitPrecisionScale = true;
                    rec.DataPtr = 0;
                    BumpGeneration();
                    return SQL_SUCCESS;
                }

            case SQL_DESC_NUM_PREC_RADIX:
                {
                    if (!TryReadIntValue(valuePtr, out int radix) || radix is not (0 or 2 or 10))
                    {
                        return Diagnostics.PostError("HY024", 0, $"Invalid SQL_DESC_NUM_PREC_RADIX {(nint)valuePtr}.");
                    }
                    OdbcDescriptorRecord rec = EnsureRecordInternal(recNumber);
                    rec.NumPrecRadix = radix;
                    rec.DataPtr = 0;
                    BumpGeneration();
                    return SQL_SUCCESS;
                }

            case SQL_DESC_DATA_PTR:
                {
                    nint ptr = (nint)valuePtr;
                    if (ptr != 0 && recNumber <= Count)
                    {
                        OdbcDescriptorRecord existing = _records[recNumber];
                        if (existing.Type is SQL_DATETIME or SQL_INTERVAL && existing.DatetimeIntervalCode == 0)
                        {
                            return Diagnostics.PostError(
                                "HY021",
                                0,
                                "Inconsistent descriptor information: datetime/interval subcode must be set before binding SQL_DESC_DATA_PTR.");
                        }
                    }
                    OdbcDescriptorRecord rec = EnsureRecordInternal(recNumber);
                    rec.DataPtr = ptr;
                    BumpGeneration();
                    return SQL_SUCCESS;
                }

            case SQL_DESC_INDICATOR_PTR:
                {
                    OdbcDescriptorRecord rec = EnsureRecordInternal(recNumber);
                    rec.IndicatorPtr = (nint)valuePtr;
                    BumpGeneration();
                    return SQL_SUCCESS;
                }

            case SQL_DESC_OCTET_LENGTH_PTR:
                {
                    OdbcDescriptorRecord rec = EnsureRecordInternal(recNumber);
                    rec.OctetLengthPtr = (nint)valuePtr;
                    BumpGeneration();
                    return SQL_SUCCESS;
                }

            case SQL_DESC_NAME:
                {
                    if (!TryReadUnicodeBytes(valuePtr, bufferLengthBytes, out string name))
                    {
                        return Diagnostics.PostError("HY090", 0, $"Invalid string or buffer length {bufferLengthBytes} for SQL_DESC_NAME.");
                    }
                    OdbcDescriptorRecord rec = EnsureRecordInternal(recNumber);
                    rec.Name = name;
                    rec.Unnamed = name.Length == 0 ? SQL_UNNAMED : SQL_NAMED;
                    BumpGeneration();
                    return SQL_SUCCESS;
                }

            case SQL_DESC_UNNAMED:
                {
                    if (!TryReadSmallIntValue(valuePtr, out short unnamed) || unnamed != SQL_UNNAMED)
                    {
                        return Diagnostics.PostError("HY092", 0, "SQL_DESC_UNNAMED can only be set to SQL_UNNAMED; set SQL_DESC_NAME to name a descriptor record.");
                    }
                    OdbcDescriptorRecord rec = EnsureRecordInternal(recNumber);
                    rec.Unnamed = SQL_UNNAMED;
                    rec.Name = string.Empty;
                    BumpGeneration();
                    return SQL_SUCCESS;
                }

            case SQL_DESC_PARAMETER_TYPE:
                {
                    if (!TryReadSmallIntValue(valuePtr, out short paramType) ||
                        paramType is not (SQL_PARAM_INPUT or SQL_PARAM_INPUT_OUTPUT or SQL_PARAM_OUTPUT or SQL_PARAM_TYPE_UNKNOWN))
                    {
                        return Diagnostics.PostError("HY105", 0, $"Invalid SQL_DESC_PARAMETER_TYPE value {(nint)valuePtr}.");
                    }
                    OdbcDescriptorRecord rec = EnsureRecordInternal(recNumber);
                    rec.ParameterType = paramType;
                    BumpGeneration();
                    return SQL_SUCCESS;
                }

            default:
                return Diagnostics.PostError("HY091", 0, $"Invalid descriptor field identifier {fieldIdentifier}.");
        }
    }

    public unsafe short GetRecW(
        short recNumber,
        ushort* name,
        short bufferLengthChars,
        short* stringLengthPtr,
        short* typePtr,
        short* subTypePtr,
        nint* lengthPtr,
        short* precisionPtr,
        short* scalePtr,
        short* nullablePtr)
    {
        Diagnostics.Clear();

        if (recNumber < 1)
        {
            return Diagnostics.PostError("07009", 0, $"Invalid descriptor record number {recNumber}.");
        }
        if (bufferLengthChars < 0)
        {
            return Diagnostics.PostError("HY090", 0, $"Invalid buffer length {bufferLengthChars}.");
        }
        if (recNumber > Count)
        {
            Diagnostics.SetReturnCode(SQL_NO_DATA);
            return SQL_NO_DATA;
        }

        OdbcDescriptorRecord rec = _records[recNumber];
        if (typePtr is not null)
        {
            *typePtr = rec.Type;
        }
        if (subTypePtr is not null)
        {
            *subTypePtr = rec.DatetimeIntervalCode;
        }
        if (lengthPtr is not null)
        {
            *lengthPtr = rec.OctetLength;
        }
        if (precisionPtr is not null)
        {
            *precisionPtr = rec.Precision;
        }
        if (scalePtr is not null)
        {
            *scalePtr = rec.Scale;
        }
        if (nullablePtr is not null)
        {
            *nullablePtr = rec.Nullable;
        }

        bool truncated = WriteUnicodeChars(rec.Name, name, bufferLengthChars, stringLengthPtr);
        if (truncated)
        {
            return Diagnostics.PostWarning("01004", 0, "String data, right truncated.");
        }
        return SQL_SUCCESS;
    }

    public unsafe short SetRec(
        short recNumber,
        short type,
        short subType,
        nint length,
        short precision,
        short scale,
        void* dataPtr,
        nint* stringLengthPtr,
        nint* indicatorPtr)
    {
        Diagnostics.Clear();

        if (IsIrd)
        {
            return Diagnostics.PostError("HY016", 0, "Cannot modify an implementation row descriptor.");
        }
        if (recNumber < 1)
        {
            return Diagnostics.PostError("07009", 0, $"Invalid descriptor record number {recNumber}.");
        }
        if (length < 0)
        {
            return Diagnostics.PostError("HY090", 0, $"Invalid length {length}.");
        }
        if (precision < 0)
        {
            return Diagnostics.PostError("HY024", 0, $"Invalid precision {precision}.");
        }
        if (!IsRecognizedVerboseType(type) && !IsRecognizedConciseType(type))
        {
            return Diagnostics.PostError("HY021", 0, $"Invalid descriptor type {type}.");
        }

        // Validate (type, subType) BEFORE calling EnsureRecordInternal or mutating any record.
        short resolvedConcise;
        if (type is SQL_DATETIME or SQL_INTERVAL)
        {
            if (!TryResolveDatetimeIntervalConciseType(type, subType, out short? concise) || concise is null)
            {
                return Diagnostics.PostError("HY021", 0, $"Invalid datetime/interval subtype {subType} for type {type}.");
            }
            resolvedConcise = concise.Value;
        }
        else
        {
            resolvedConcise = type;
        }

        OdbcDescriptorRecord rec = EnsureRecordInternal(recNumber);
        ApplyConciseType(rec, resolvedConcise);

        rec.OctetLength = length;
        rec.Length = unchecked((nuint)length);
        rec.Precision = precision;
        rec.Scale = scale;
        rec.HasExplicitPrecisionScale = resolvedConcise is SQL_C_NUMERIC or SQL_NUMERIC or SQL_DECIMAL;
        rec.DataPtr = (nint)dataPtr;
        rec.OctetLengthPtr = (nint)stringLengthPtr;
        rec.IndicatorPtr = (nint)indicatorPtr;
        BumpGeneration();
        return SQL_SUCCESS;
    }

    public short CopyFrom(OdbcDescriptorHandle source)
    {
        Diagnostics.Clear();

        if (IsIrd)
        {
            return Diagnostics.PostError("HY016", 0, "Cannot copy into an implementation row descriptor.");
        }
        if (ReferenceEquals(this, source))
        {
            return SQL_SUCCESS;
        }

        // Preserve target's AllocType (never overwritten by SQLCopyDesc); copy all other header fields and records.
        ArraySize = source.ArraySize;
        ArrayStatusPtr = source.ArrayStatusPtr;
        BindOffsetPtr = source.BindOffsetPtr;
        BindType = source.BindType;
        RowsProcessedPtr = source.RowsProcessedPtr;

        _records.Clear();
        foreach (OdbcDescriptorRecord rec in source._records)
        {
            _records.Add(rec.Clone());
        }
        BumpGeneration();
        return SQL_SUCCESS;
    }

    private unsafe short WriteStringField(string value, void* valuePtr, int bufferLengthBytes, int* stringLengthPtr)
    {
        if (bufferLengthBytes < 0)
        {
            return Diagnostics.PostError("HY090", 0, $"Invalid string buffer length {bufferLengthBytes}.");
        }
        bool truncated = WriteUnicodeBytes(value, valuePtr, bufferLengthBytes, stringLengthPtr);
        if (truncated)
        {
            return Diagnostics.PostWarning("01004", 0, "String data, right truncated.");
        }
        return SQL_SUCCESS;
    }

    private static unsafe void WriteSmallInt(short val, void* ptr, int* lenPtr)
    {
        if (ptr is not null)
        {
            *(short*)ptr = val;
        }
        if (lenPtr is not null)
        {
            *lenPtr = sizeof(short);
        }
    }

    private static unsafe void WriteInt(int val, void* ptr, int* lenPtr)
    {
        if (ptr is not null)
        {
            *(int*)ptr = val;
        }
        if (lenPtr is not null)
        {
            *lenPtr = sizeof(int);
        }
    }

    private static unsafe void WriteUInt(uint val, void* ptr, int* lenPtr)
    {
        if (ptr is not null)
        {
            *(uint*)ptr = val;
        }
        if (lenPtr is not null)
        {
            *lenPtr = sizeof(uint);
        }
    }

    private static unsafe void WriteLen(nint val, void* ptr, int* lenPtr)
    {
        if (ptr is not null)
        {
            *(nint*)ptr = val;
        }
        if (lenPtr is not null)
        {
            *lenPtr = sizeof(nint);
        }
    }

    private static unsafe void WriteULen(nuint val, void* ptr, int* lenPtr)
    {
        if (ptr is not null)
        {
            *(nuint*)ptr = val;
        }
        if (lenPtr is not null)
        {
            *lenPtr = sizeof(nuint);
        }
    }

    private static unsafe void WritePointer(nint val, void* ptr, int* lenPtr)
    {
        if (ptr is not null)
        {
            *(nint*)ptr = val;
        }
        if (lenPtr is not null)
        {
            *lenPtr = sizeof(nint);
        }
    }

    private static void ApplyVerboseType(OdbcDescriptorRecord rec, short verboseType)
    {
        rec.Type = verboseType;
        rec.DatetimeIntervalCode = 0;
        rec.DatetimeIntervalPrecision = 0;
        rec.HasExplicitPrecisionScale = false;
        rec.DataPtr = 0; // ODBC 3.8 consistency check: unbinds DataPtr when type changes.

        if (verboseType is SQL_DATETIME or SQL_INTERVAL)
        {
            rec.ConciseType = SQL_UNKNOWN_TYPE;
            rec.Length = 0;
            rec.OctetLength = 0;
            rec.Precision = 0;
            rec.Scale = 0;
            rec.NumPrecRadix = 0;
            return;
        }

        rec.ConciseType = verboseType;
        ResetDependentTypeDefaults(rec, verboseType);
    }

    private static void ApplyConciseType(OdbcDescriptorRecord rec, short conciseType)
    {
        rec.ConciseType = conciseType;
        rec.DatetimeIntervalPrecision = 0;
        rec.HasExplicitPrecisionScale = false;
        rec.DataPtr = 0; // ODBC 3.8 consistency check: unbinds DataPtr when concise type changes.

        switch (conciseType)
        {
            case SQL_TYPE_DATE:
                rec.Type = SQL_DATETIME;
                rec.DatetimeIntervalCode = SQL_CODE_DATE;
                rec.Length = 10;
                rec.OctetLength = 6;
                rec.Precision = 0;
                rec.Scale = 0;
                rec.NumPrecRadix = 0;
                return;

            case SQL_TYPE_TIME:
                rec.Type = SQL_DATETIME;
                rec.DatetimeIntervalCode = SQL_CODE_TIME;
                rec.Length = 8;
                rec.OctetLength = 6;
                rec.Precision = 0;
                rec.Scale = 0;
                rec.NumPrecRadix = 0;
                return;

            case SQL_TYPE_TIMESTAMP:
                rec.Type = SQL_DATETIME;
                rec.DatetimeIntervalCode = SQL_CODE_TIMESTAMP;
                rec.Length = 19;
                rec.OctetLength = 16;
                rec.Precision = 0;
                rec.Scale = 0;
                rec.NumPrecRadix = 0;
                return;
        }

        if (conciseType is >= SQL_INTERVAL_YEAR and <= SQL_INTERVAL_MINUTE_TO_SECOND)
        {
            rec.Type = SQL_INTERVAL;
            rec.DatetimeIntervalCode = (short)(conciseType - 100);
            rec.DatetimeIntervalPrecision = 2;
            rec.Length = 0;
            rec.OctetLength = 0;
            rec.Precision = 0;
            rec.Scale = 0;
            rec.NumPrecRadix = 0;
            return;
        }

        rec.Type = conciseType;
        rec.DatetimeIntervalCode = 0;
        ResetDependentTypeDefaults(rec, conciseType);
    }

    private static bool TryResolveDatetimeIntervalConciseType(short verboseType, short subCode, out short? conciseType)
    {
        if (verboseType == SQL_DATETIME)
        {
            if (subCode is SQL_CODE_DATE or SQL_CODE_TIME or SQL_CODE_TIMESTAMP)
            {
                conciseType = (short)(90 + subCode);
                return true;
            }
            conciseType = null;
            return false;
        }

        if (verboseType == SQL_INTERVAL)
        {
            if (subCode is >= SQL_CODE_YEAR and <= SQL_CODE_MINUTE_TO_SECOND)
            {
                conciseType = (short)(100 + subCode);
                return true;
            }
            conciseType = null;
            return false;
        }

        if (subCode == 0)
        {
            conciseType = null;
            return true;
        }

        conciseType = null;
        return false;
    }

    private static void ResetDependentTypeDefaults(OdbcDescriptorRecord rec, short type)
    {
        switch (type)
        {
            case SQL_INTEGER:
            case SQL_C_SLONG:
            case SQL_C_ULONG:
                rec.Length = 10;
                rec.OctetLength = sizeof(int);
                rec.Precision = 10;
                rec.Scale = 0;
                rec.NumPrecRadix = 10;
                break;

            case SQL_SMALLINT:
            case SQL_C_SSHORT:
            case SQL_C_USHORT:
                rec.Length = 5;
                rec.OctetLength = sizeof(short);
                rec.Precision = 5;
                rec.Scale = 0;
                rec.NumPrecRadix = 10;
                break;

            case SQL_TINYINT:
            case SQL_C_STINYINT:
            case SQL_C_UTINYINT:
            case SQL_BIT:
                rec.Length = 3;
                rec.OctetLength = sizeof(byte);
                rec.Precision = 3;
                rec.Scale = 0;
                rec.NumPrecRadix = 10;
                break;

            case SQL_BIGINT:
            case SQL_C_SBIGINT:
            case SQL_C_UBIGINT:
                rec.Length = 19;
                rec.OctetLength = sizeof(long);
                rec.Precision = 19;
                rec.Scale = 0;
                rec.NumPrecRadix = 10;
                break;

            case SQL_REAL:
                rec.Length = 7;
                rec.OctetLength = sizeof(float);
                rec.Precision = 7;
                rec.Scale = 0;
                rec.NumPrecRadix = 2;
                break;

            case SQL_DOUBLE:
            case SQL_FLOAT:
                rec.Length = 15;
                rec.OctetLength = sizeof(double);
                rec.Precision = 15;
                rec.Scale = 0;
                rec.NumPrecRadix = 2;
                break;

            case SQL_NUMERIC:
            case SQL_DECIMAL:
                rec.Length = 18;
                rec.OctetLength = 19; // sizeof(SQL_NUMERIC_STRUCT)
                rec.Precision = 18;
                rec.Scale = 0;
                rec.NumPrecRadix = 10;
                break;

            case SQL_GUID:
                rec.Length = 36;
                rec.OctetLength = 16;
                rec.Precision = 0;
                rec.Scale = 0;
                rec.NumPrecRadix = 0;
                break;

            default:
                rec.Length = 0;
                rec.OctetLength = 0;
                rec.Precision = 0;
                rec.Scale = 0;
                rec.NumPrecRadix = 0;
                break;
        }
    }

    private static bool IsRecognizedVerboseType(short type) => type is
        SQL_UNKNOWN_TYPE or SQL_CHAR or SQL_NUMERIC or SQL_DECIMAL or SQL_INTEGER or SQL_SMALLINT or
        SQL_FLOAT or SQL_REAL or SQL_DOUBLE or SQL_DATETIME or SQL_INTERVAL or SQL_VARCHAR or
        SQL_DEFAULT or SQL_LONGVARCHAR or SQL_BINARY or SQL_VARBINARY or SQL_LONGVARBINARY or
        SQL_BIGINT or SQL_TINYINT or SQL_BIT or SQL_WCHAR or SQL_WVARCHAR or SQL_WLONGVARCHAR or SQL_GUID or
        SQL_C_SLONG or SQL_C_ULONG or SQL_C_SSHORT or SQL_C_USHORT or SQL_C_SBIGINT or SQL_C_UBIGINT or
        SQL_C_STINYINT or SQL_C_UTINYINT;

    private static bool IsRecognizedConciseType(short type) =>
        (type is not (SQL_DATETIME or SQL_INTERVAL) && IsRecognizedVerboseType(type)) ||
        type is SQL_TYPE_DATE or SQL_TYPE_TIME or SQL_TYPE_TIMESTAMP ||
        (type is >= SQL_INTERVAL_YEAR and <= SQL_INTERVAL_MINUTE_TO_SECOND);
}
