using CalcDb.Catalog;
using CalcDb.Com.Com;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Sql;
using CalcDb.Values.Scalar;

namespace CalcDb.Com;

/// <summary>
/// Read-only catalog input for <see cref="SchemaCatalogMetadata"/>, decoupled from any single COM adapter
/// so peer adapters (<c>CalcDb.Com.Ado</c> and <c>CalcDb.Com</c> OLE DB) share one canonical metadata builder
/// directly over <see cref="ComDatabaseSession"/> / <see cref="CatalogSnapshot"/> / <see cref="TableDefinition"/>
/// without routing ADO through OLE DB COM interfaces (II-12 §16, II-14 §27).
/// </summary>
public sealed class SchemaCatalogSource
{
    public required CatalogSnapshot Catalog { get; init; }

    public required FormatDescriptor Format { get; init; }

    public required QueryCatalog? Queries { get; init; }

    public required Func<CatalogEntry, (TableDefinition? Definition, string? Failure)> ResolveDefinition { get; init; }

    public required Func<CatalogEntry, PropertyBlob?> ResolveBlob { get; init; }

    public Func<string, SavedQuery?>? FindSavedQuery { get; init; }

    public ISqlDatabase? SqlWithViews { get; init; }

    public SavedQuery? LookupSavedQuery(string name) =>
        FindSavedQuery is not null
            ? FindSavedQuery(name)
            : Queries?.Queries.FirstOrDefault(q => string.Equals(q.Name, name, StringComparison.OrdinalIgnoreCase));

    public static SchemaCatalogSource FromSession(ComDatabaseSession session, ISqlDatabase? sqlWithViews = null) =>
        new()
        {
            Catalog = session.Catalog,
            Format = session.Format,
            Queries = session.Queries,
            ResolveDefinition = entry => (session.Definition(entry, out string? err), err),
            ResolveBlob = entry => session.Blob(entry, out _),
            FindSavedQuery = name => session.Queries?.Queries.FirstOrDefault(q => string.Equals(q.Name, name, StringComparison.OrdinalIgnoreCase)),
            SqlWithViews = sqlWithViews,
        };
}

/// <summary>Canonical <c>TABLES</c> schema row (<c>adSchemaTables</c> / <c>DBSCHEMA_TABLES</c>).</summary>
public readonly record struct SchemaTableEntry(
    string Name,
    string TableType,
    string? Description,
    ulong? DateCreateBits,
    ulong? DateUpdateBits);

/// <summary>Decoded column-level properties from <c>MSysObjects.LvProp</c>.</summary>
public readonly record struct SchemaColumnProperties(
    bool HasDefault,
    string? DefaultText,
    bool Required,
    string? Description);

/// <summary>Options controlling <see cref="SchemaCatalogMetadata.TryBuildColumns"/>.</summary>
public readonly record struct SchemaColumnsOptions(
    bool IncludeSystemTables = false,
    bool IncludeViews = true,
    bool StrictAdoRefusals = false,
    string? FilterTableName = null,
    string? FilterColumnName = null);

/// <summary>Canonical <c>COLUMNS</c> schema row (<c>adSchemaColumns</c> / <c>DBSCHEMA_COLUMNS</c>).</summary>
public readonly record struct SchemaColumnEntry(
    string TableName,
    string ColumnName,
    int OrdinalPosition,
    bool HasDefault,
    string? DefaultText,
    int ColumnFlags,
    bool IsNullable,
    ushort DataType,
    ulong? CharacterMaximumLength,
    ulong? CharacterOctetLength,
    ushort? NumericPrecision,
    short? NumericScale,
    uint? DateTimePrecision,
    string? Description);

/// <summary>Canonical <c>INDEXES</c> schema row (<c>adSchemaIndexes</c> / <c>DBSCHEMA_INDEXES</c>).</summary>
public readonly record struct SchemaIndexEntry(
    string TableName,
    string IndexName,
    bool IsPrimaryKey,
    bool IsUnique,
    bool IsRequired,
    bool IgnoreNulls,
    int OrdinalPosition,
    string ColumnName,
    short Collation,
    uint Cardinality);

/// <summary>Canonical <c>PRIMARY_KEYS</c> schema row (<c>adSchemaPrimaryKeys</c> / <c>DBSCHEMA_PRIMARY_KEYS</c>).</summary>
public readonly record struct SchemaPrimaryKeyEntry(
    string TableName,
    string ColumnName,
    int Ordinal,
    string PkName);

/// <summary>
/// Single shared catalog schema metadata generator for <c>Tables</c>, <c>Columns</c>, <c>Indexes</c>, and
/// <c>PrimaryKeys</c>, consumed directly by both <c>CalcDb.Com.Ado.AdoSchema</c> and
/// <c>CalcDb.Com.OleDb.OleDbSchemaRowsets</c> as peer adapters over the shared engine
/// (W-09, W-L5; R-ADO-1 ADO-SCHEMA, R-OLEDB-1 OLE-BUFFER; evidence/r-q54-excl-ddl-ix-cmd/ado-openschema-accdb,
/// evidence/r-q54-excl-ddl-ix-cmd/ado-openschema-mdb, evidence/r-oledb-odbc/schema-tables,
/// evidence/r-oledb-odbc/schema-columns, evidence/r-oledb-odbc/schema-keys-indexes).
/// </summary>
public static class SchemaCatalogMetadata
{
    private const ushort DbTypeI2 = 2;
    private const ushort DbTypeI4 = 3;
    private const ushort DbTypeR4 = 4;
    private const ushort DbTypeR8 = 5;
    private const ushort DbTypeCy = 6;
    private const ushort DbTypeDate = 7;
    private const ushort DbTypeBool = 11;
    private const ushort DbTypeVariant = 12;
    private const ushort DbTypeUi1 = 17;
    private const ushort DbTypeI8 = 20;
    private const ushort DbTypeGuid = 72;
    private const ushort DbTypeBytes = 128;
    private const ushort DbTypeWStr = 130;
    private const ushort DbTypeNumeric = 131;

    /// <summary>True when a catalog entry is a system or hidden Access object.</summary>
    public static bool IsSystemTable(CatalogEntry entry) =>
        (entry.Flags & unchecked((int)0x80000002)) != 0
        || entry.Name.StartsWith("MSys", StringComparison.OrdinalIgnoreCase);

    /// <summary>Classify a local table's <c>TABLE_TYPE</c> (<c>SYSTEM TABLE</c>, <c>ACCESS TABLE</c>, or <c>TABLE</c>).</summary>
    public static string ClassifyLocalTableType(CatalogEntry entry)
    {
        if ((entry.Flags & unchecked((int)0x80000000)) != 0)
        {
            return "SYSTEM TABLE";
        }
        if ((entry.Flags & 0x02) != 0)
        {
            return "ACCESS TABLE";
        }
        return entry.Name.StartsWith("MSys", StringComparison.OrdinalIgnoreCase)
            ? "SYSTEM TABLE"
            : "TABLE";
    }

    /// <summary>True when a physical index backs a complex/MVF/Attachment column and is omitted from schema rowsets.</summary>
    public static bool IsComplexBackingIndex(TableDefinition def, PhysicalIndex phys)
    {
        if ((phys.ExtendedFlags & 0x02) != 0)
        {
            return true;
        }
        foreach (IndexColumn ixCol in phys.Columns)
        {
            foreach (ColumnDescriptor col in def.Columns)
            {
                if (col.PhysicalNumber == ixCol.PhysicalNumber && col.TypeCode == NativeTypes.Complex)
                {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>True for hidden internal complex version-history backing columns omitted from visible column lists.</summary>
    public static bool IsHiddenVersionHistoryColumn(ColumnDescriptor col) =>
        col.TypeCode == NativeTypes.Complex && (col.ExtendedFlags & 0x20) != 0;

    /// <summary>True when a saved query is an unparameterized SELECT candidate for <c>VIEW</c> exposure.</summary>
    public static bool IsSelectViewCandidate(SavedQuery query) =>
        query.Family == QueryFamily.Select && query.DeclaredParameters.Count == 0;

    /// <summary>True when a saved query binds as a zero-parameter SELECT view.</summary>
    public static bool IsZeroParamView(SchemaCatalogSource source, SavedQuery query)
    {
        if (!IsSelectViewCandidate(query))
        {
            return false;
        }
        if (source.SqlWithViews is null)
        {
            return !query.Role(QueryAttributes.Parameter).Any();
        }
        RenderedSql rendered = QuerySql.Render(query);
        if (rendered.Text is not { } sql)
        {
            return false;
        }
        using BoundSelect? plan = BoundSelect.Prepare(sql, source.SqlWithViews, out _, ansi92Like: true);
        return plan is not null && plan.Parameters.Count == 0;
    }

    /// <summary>Read an object's <c>Description</c> string property from <c>MSysObjects.LvProp</c>, if present.</summary>
    public static string? ReadObjectDescription(SchemaCatalogSource source, CatalogEntry entry)
    {
        PropertyBlob? blob = source.ResolveBlob(entry);
        if (blob?.ObjectMap is not { } map)
        {
            return null;
        }
        StoredProperty? prop = map.Properties.FirstOrDefault(p => string.Equals(p.Name, "Description", StringComparison.OrdinalIgnoreCase));
        if (prop is null)
        {
            return null;
        }
        PropertyValue val = PropertyBlob.Decode(prop);
        return val.Failure is null ? val.Text : null;
    }

    /// <summary>Decode column-level <c>DefaultValue</c>, <c>Required</c>, and <c>Description</c> from <c>MSysObjects.LvProp</c>.</summary>
    public static SchemaColumnProperties ReadColumnProperties(PropertyBlob? blob, string columnName)
    {
        if (blob?.Map(PropertySectionKind.ColumnValues, columnName) is not { } map)
        {
            return default;
        }
        bool hasDefault = false;
        string? defaultText = null;
        bool required = false;
        string? description = null;
        foreach (StoredProperty prop in map.Properties)
        {
            if (string.Equals(prop.Name, "DefaultValue", StringComparison.OrdinalIgnoreCase))
            {
                PropertyValue v = PropertyBlob.Decode(prop);
                if (v.Failure is null && !string.IsNullOrEmpty(v.Text))
                {
                    hasDefault = true;
                    defaultText = v.Text;
                }
            }
            else if (string.Equals(prop.Name, "Required", StringComparison.OrdinalIgnoreCase))
            {
                PropertyValue v = PropertyBlob.Decode(prop);
                if (v.Failure is null && v.Boolean)
                {
                    required = true;
                }
            }
            else if (string.Equals(prop.Name, "Description", StringComparison.OrdinalIgnoreCase))
            {
                PropertyValue v = PropertyBlob.Decode(prop);
                if (v.Failure is null && v.Text is not null)
                {
                    description = v.Text;
                }
            }
        }
        return new SchemaColumnProperties(hasDefault, defaultText, required, description);
    }

    /// <summary>Enumerate non-system local tables sorted by <c>Name</c> (case-insensitive).</summary>
    public static List<CatalogEntry> GetUserTables(SchemaCatalogSource source) =>
        [.. source.Catalog.LocalTables(source.Format)
            .Where(e => !IsSystemTable(e))
            .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)];

    /// <summary>
    /// Build canonical <c>TABLES</c> entries sorted by <c>TABLE_NAME</c> (case-insensitive).
    /// </summary>
    public static bool TryBuildTables(
        SchemaCatalogSource source,
        bool refuseOdbcLinkedTables,
        out List<SchemaTableEntry> entries,
        out Failure? refusal)
    {
        refusal = null;
        var collected = new List<(string Name, string TableType, CatalogEntry Entry)>();
        if (source.Catalog.TablesContainer is int container)
        {
            foreach (CatalogEntry entry in source.Catalog.Entries)
            {
                if (entry.ParentId != container)
                {
                    continue;
                }
                if (entry.Type == source.Format.Catalog.LocalTableType)
                {
                    // MSysComplexType_* system tables carry ComplexTypeObjectFlag (0x00030000) and are omitted from
                    // TABLES schema rowsets (r-q54-excl-ddl-ix-cmd/ado-openschema-accdb, r-oledb-odbc/schema-tables).
                    if ((entry.Flags & 0x00030000) == 0x00030000)
                    {
                        continue;
                    }
                    collected.Add((entry.Name, ClassifyLocalTableType(entry), entry));
                }
                else if (entry.Type == 6)
                {
                    // r-enc-link/public-views: native linked table (Type 6) has TABLE_TYPE = "LINK".
                    collected.Add((entry.Name, "LINK", entry));
                }
                else if (entry.Type == 4)
                {
                    if (refuseOdbcLinkedTables)
                    {
                        entries = [];
                        refusal = Failure.NotModelled(
                            "NotModelled.AdoOpenSchemaOdbcLinkedTable",
                            $"adSchemaTables on ODBC linked table '{entry.Name}' (MSysObjects Type=4) is not recorded");
                        return false;
                    }
                }
                else if (entry.Type == 5)
                {
                    if (source.LookupSavedQuery(entry.Name) is { } sq && IsZeroParamView(source, sq))
                    {
                        collected.Add((entry.Name, "VIEW", entry));
                    }
                }
            }
        }

        collected.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));

        entries = new List<SchemaTableEntry>(collected.Count);
        foreach ((string name, string tableType, CatalogEntry entry) in collected)
        {
            entries.Add(new SchemaTableEntry(
                Name: name,
                TableType: tableType,
                Description: ReadObjectDescription(source, entry),
                DateCreateBits: entry.DateCreateBits,
                DateUpdateBits: entry.DateUpdateBits));
        }
        return true;
    }

    /// <summary>
    /// Build canonical <c>COLUMNS</c> entries sorted by (<c>TABLE_NAME</c> ASC, <c>COLUMN_NAME</c> ASC).
    /// </summary>
    public static bool TryBuildColumns(
        SchemaCatalogSource source,
        SchemaColumnsOptions options,
        out List<SchemaColumnEntry> entries,
        out Failure? refusal)
    {
        refusal = null;
        var items = new List<SchemaColumnEntry>();

        IEnumerable<CatalogEntry> tableEntries = options.IncludeSystemTables
            ? source.Catalog.LocalTables(source.Format)
                .Where(e => (e.Flags & 0x00030000) != 0x00030000)
                .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            : GetUserTables(source);

        foreach (CatalogEntry entry in tableEntries)
        {
            if (options.FilterTableName is not null && !string.Equals(entry.Name, options.FilterTableName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            (TableDefinition? def, string? defErr) = source.ResolveDefinition(entry);
            if (def is null)
            {
                if (options.StrictAdoRefusals)
                {
                    entries = [];
                    refusal = Failure.NotModelled(
                        "NotModelled.AdoOpenSchemaColumns",
                        defErr ?? $"adSchemaColumns could not read definition for '{entry.Name}'");
                    return false;
                }
                continue;
            }
            PropertyBlob? blob = source.ResolveBlob(entry);
            int ordinalOneBased = 0;
            for (int i = 0; i < def.Columns.Count; i++)
            {
                ColumnDescriptor col = def.Columns[i];
                if (IsHiddenVersionHistoryColumn(col))
                {
                    continue;
                }
                ordinalOneBased++;
                if (options.FilterColumnName is not null && !string.Equals(col.Name, options.FilterColumnName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                SchemaColumnProperties props = ReadColumnProperties(blob, col.Name);
                if (!TryBuildColumnEntry(
                    entry.Name,
                    col.Name,
                    ordinalOneBased,
                    col,
                    isView: false,
                    props,
                    options.StrictAdoRefusals,
                    out SchemaColumnEntry colEntry,
                    out refusal))
                {
                    entries = [];
                    return false;
                }
                items.Add(colEntry);
            }
        }

        // Views (saved zero-parameter SELECT queries; UNION queries excluded per BUG-HRV-011)
        if (options.IncludeViews && source.Queries is not null && source.SqlWithViews is { } sqlWithViews)
        {
            foreach (SavedQuery sq in source.Queries.Queries)
            {
                if (!IsSelectViewCandidate(sq))
                {
                    continue;
                }
                if (options.FilterTableName is not null && !string.Equals(sq.Name, options.FilterTableName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                RenderedSql rendered = QuerySql.Render(sq);
                if (rendered.Text is not { } sql)
                {
                    continue;
                }
                using BoundSelect? plan = BoundSelect.Prepare(sql, sqlWithViews, out _, ansi92Like: true);
                if (plan is null || plan.Parameters.Count > 0)
                {
                    continue;
                }
                for (int i = 0; i < plan.Columns.Count; i++)
                {
                    ResultColumn rc = plan.Columns[i];
                    if (options.FilterColumnName is not null && !string.Equals(rc.Name, options.FilterColumnName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    if (ResolveViewColumnDescriptor(sqlWithViews, rc) is not { } colDesc)
                    {
                        if (options.StrictAdoRefusals)
                        {
                            entries = [];
                            refusal = Failure.NotModelled(
                                "NotModelled.AdoOpenSchemaViewExpressionColumn",
                                $"adSchemaColumns for computed view column '{sq.Name}.{rc.Name}' is not recorded");
                            return false;
                        }
                        continue;
                    }
                    if (!TryBuildColumnEntry(
                        sq.Name,
                        rc.Name,
                        ordinalOneBased: i + 1,
                        colDesc,
                        isView: true,
                        default,
                        options.StrictAdoRefusals,
                        out SchemaColumnEntry colEntry,
                        out refusal))
                    {
                        entries = [];
                        return false;
                    }
                    items.Add(colEntry);
                }
            }
        }

        items.Sort((a, b) =>
        {
            int cmp = StringComparer.OrdinalIgnoreCase.Compare(a.TableName, b.TableName);
            return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.ColumnName, b.ColumnName);
        });

        entries = items;
        return true;
    }

    private static bool TryBuildColumnEntry(
        string tableName,
        string columnName,
        int ordinalOneBased,
        ColumnDescriptor col,
        bool isView,
        SchemaColumnProperties props,
        bool strictAdoRefusals,
        out SchemaColumnEntry entry,
        out Failure? refusal)
    {
        refusal = null;
        entry = default;
        byte typeCode = col.CalculatedResultType ?? col.TypeCode;
        if (typeCode == NativeTypes.Text && col.IsFixed && strictAdoRefusals)
        {
            refusal = Failure.NotModelled(
                "NotModelled.AdoOpenSchemaColumnFixedChar",
                $"OpenSchema(adSchemaColumns) for fixed-length NCHAR column '{col.Name}' is not recorded");
            return false;
        }
        bool isNullable = typeCode != NativeTypes.Boolean && !col.IsAutoNumber && (!props.Required || isView);

        bool isLong = typeCode is NativeTypes.Memo or NativeTypes.Ole;
        bool isVar = typeCode is NativeTypes.Text or NativeTypes.Binary;
        // DBCOLUMNFLAGS (r-oledb-odbc/schema-columns, r-q54-excl-ddl-ix-cmd/ado-openschema-accdb, ado-openschema-mdb):
        // Base table: Fixed nullable=122, Fixed non-null=90, Var nullable=106, Var non-null=74, Long nullable=234, Long non-null=202
        // View: Fixed nullable=118, Fixed non-null Boolean=86 (AutoNumber=90), Var nullable=102, Long nullable=230
        int flags;
        if (isLong)
        {
            flags = isNullable ? (isView ? 230 : 234) : 202;
        }
        else if (isVar)
        {
            flags = isNullable ? (isView ? 102 : 106) : 74;
        }
        else
        {
            flags = isNullable ? (isView ? 118 : 122) : (isView && !col.IsAutoNumber ? 86 : 90);
        }

        ushort dataType;
        ulong? charMax = null;
        ulong? charOctet = null;
        ushort? numPrec = null;
        short? numScale = null;
        uint? dtPrec = null;

        switch (typeCode)
        {
            case NativeTypes.Boolean:
                dataType = DbTypeBool;
                charMax = 2;
                break;
            case NativeTypes.Byte:
                dataType = DbTypeUi1;
                numPrec = 3;
                break;
            case NativeTypes.Integer:
                dataType = DbTypeI2;
                numPrec = 5;
                break;
            case NativeTypes.Long:
                dataType = DbTypeI4;
                numPrec = 10;
                break;
            case NativeTypes.Single:
                dataType = DbTypeR4;
                numPrec = 7;
                break;
            case NativeTypes.Double:
                dataType = DbTypeR8;
                numPrec = 15;
                break;
            case NativeTypes.Currency:
                dataType = DbTypeCy;
                numPrec = 19;
                break;
            case NativeTypes.DateTime:
                dataType = DbTypeDate;
                dtPrec = 0;
                break;
            case NativeTypes.Guid:
                dataType = DbTypeGuid;
                break;
            case NativeTypes.Numeric:
                dataType = DbTypeNumeric;
                numPrec = col.NumericPrecision;
                numScale = col.NumericScale;
                break;
            case NativeTypes.Text:
                dataType = DbTypeWStr;
                charMax = (ulong)(col.Length / 2);
                charOctet = (ulong)col.Length;
                break;
            case NativeTypes.Memo:
                dataType = DbTypeWStr;
                charMax = 0;
                charOctet = 0;
                break;
            case NativeTypes.Binary:
                dataType = DbTypeBytes;
                charMax = (ulong)col.Length;
                charOctet = (ulong)col.Length;
                break;
            case NativeTypes.Ole:
                dataType = DbTypeBytes;
                charMax = 0;
                charOctet = 0;
                break;
            case NativeTypes.BigInt when !strictAdoRefusals:
                dataType = DbTypeI8;
                numPrec = 19;
                break;
            default:
                if (strictAdoRefusals)
                {
                    refusal = Failure.NotModelled(
                        "NotModelled.AdoOpenSchemaColumnType",
                        $"adSchemaColumns for column '{tableName}.{columnName}' with native type code {typeCode} is not recorded");
                    return false;
                }
                dataType = DbTypeVariant;
                break;
        }

        entry = new SchemaColumnEntry(
            TableName: tableName,
            ColumnName: columnName,
            OrdinalPosition: ordinalOneBased,
            HasDefault: props.HasDefault,
            DefaultText: props.DefaultText,
            ColumnFlags: flags,
            IsNullable: isNullable,
            DataType: dataType,
            CharacterMaximumLength: charMax,
            CharacterOctetLength: charOctet,
            NumericPrecision: numPrec,
            NumericScale: numScale,
            DateTimePrecision: dtPrec,
            Description: props.Description);
        return true;
    }

    /// <summary>
    /// Build canonical <c>INDEXES</c> entries sorted by (<c>PRIMARY_KEY</c> DESC, <c>UNIQUE</c> DESC,
    /// <c>INDEX_NAME</c> ASC, <c>TABLE_NAME</c> ASC, <c>ORDINAL_POSITION</c> ASC)
    /// (<c>BUG-SMP-007</c>, <c>r-oledb-odbc/schema-keys-indexes</c>).
    /// </summary>
    public static bool TryBuildIndexes(
        SchemaCatalogSource source,
        bool strictAdoRefusals,
        out List<SchemaIndexEntry> entries,
        out Failure? refusal,
        string? filterTableName = null,
        string? filterIndexName = null)
    {
        refusal = null;
        var items = new List<SchemaIndexEntry>();
        IndexDescriptorRules ixRules = source.Format.IndexDescriptor;

        foreach (CatalogEntry entry in GetUserTables(source))
        {
            if (filterTableName is not null && !string.Equals(entry.Name, filterTableName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            (TableDefinition? def, string? defErr) = source.ResolveDefinition(entry);
            if (def is null)
            {
                if (strictAdoRefusals)
                {
                    entries = [];
                    refusal = Failure.NotModelled(
                        "NotModelled.AdoOpenSchemaIndexes",
                        defErr ?? $"adSchemaIndexes could not read definition for '{entry.Name}'");
                    return false;
                }
                continue;
            }
            var physByNum = def.PhysicalIndexes.ToDictionary(static p => p.Number);
            var colByPhys = def.Columns.ToDictionary(static c => c.PhysicalNumber);

            foreach (LogicalIndex logical in def.LogicalIndexes)
            {
                // Skip internal parent-side FK back-reference indexes (e.g. ".rD"; r-q54-excl-ddl-ix-cmd/ado-openschema-mdb, r-oledb-odbc/schema-keys-indexes).
                if (logical.Name.StartsWith('.'))
                {
                    continue;
                }
                if (filterIndexName is not null && !string.Equals(logical.Name, filterIndexName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (!physByNum.TryGetValue(logical.PhysicalNumber, out PhysicalIndex? phys))
                {
                    continue;
                }
                if (IsComplexBackingIndex(def, phys))
                {
                    continue;
                }
                bool ignoreNulls = phys.IgnoreNulls(ixRules);
                if (strictAdoRefusals && ignoreNulls)
                {
                    entries = [];
                    refusal = Failure.NotModelled(
                        "NotModelled.AdoOpenSchemaIndexIgnoreNulls",
                        $"adSchemaIndexes NULLS flag for IgnoreNulls index '{entry.Name}.{logical.Name}' is not recorded");
                    return false;
                }
                bool isPk = logical.IndexType == ixRules.PrimaryKeyType;
                bool isUnique = isPk || phys.Unique(ixRules);
                bool isRequired = phys.Required(ixRules);

                for (int k = 0; k < phys.Columns.Count; k++)
                {
                    IndexColumn ixCol = phys.Columns[k];
                    string colName = colByPhys.TryGetValue(ixCol.PhysicalNumber, out ColumnDescriptor? cd) ? cd.Name : string.Empty;
                    short collation = ixCol.Ascending ? (short)1 : (short)2;
                    items.Add(new SchemaIndexEntry(
                        TableName: entry.Name,
                        IndexName: logical.Name,
                        IsPrimaryKey: isPk,
                        IsUnique: isUnique,
                        IsRequired: isRequired,
                        IgnoreNulls: ignoreNulls,
                        OrdinalPosition: k + 1,
                        ColumnName: colName,
                        Collation: collation,
                        Cardinality: phys.UniqueEntryCount));
                }
            }
        }

        items.Sort((a, b) =>
        {
            int cmp = b.IsPrimaryKey.CompareTo(a.IsPrimaryKey);
            if (cmp != 0) return cmp;
            cmp = b.IsUnique.CompareTo(a.IsUnique);
            if (cmp != 0) return cmp;
            cmp = StringComparer.OrdinalIgnoreCase.Compare(a.IndexName, b.IndexName);
            if (cmp != 0) return cmp;
            cmp = StringComparer.OrdinalIgnoreCase.Compare(a.TableName, b.TableName);
            if (cmp != 0) return cmp;
            return a.OrdinalPosition.CompareTo(b.OrdinalPosition);
        });

        entries = items;
        return true;
    }

    /// <summary>
    /// Build canonical <c>PRIMARY_KEYS</c> entries sorted by (<c>TABLE_NAME</c> ASC, <c>COLUMN_NAME</c> ASC,
    /// <c>ORDINAL</c> ASC) (<c>BUG-SMP-007</c>, <c>DBSCHEMA_PRIMARY_KEYS</c>).
    /// </summary>
    public static bool TryBuildPrimaryKeys(
        SchemaCatalogSource source,
        bool strictAdoRefusals,
        out List<SchemaPrimaryKeyEntry> entries,
        out Failure? refusal,
        string? filterTableName = null)
    {
        refusal = null;
        var items = new List<SchemaPrimaryKeyEntry>();
        byte pkType = source.Format.IndexDescriptor.PrimaryKeyType;

        foreach (CatalogEntry entry in GetUserTables(source))
        {
            if (filterTableName is not null && !string.Equals(entry.Name, filterTableName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            (TableDefinition? def, string? defErr) = source.ResolveDefinition(entry);
            if (def is null)
            {
                if (strictAdoRefusals)
                {
                    entries = [];
                    refusal = Failure.NotModelled(
                        "NotModelled.AdoOpenSchemaPrimaryKeys",
                        defErr ?? $"adSchemaPrimaryKeys could not read definition for '{entry.Name}'");
                    return false;
                }
                continue;
            }
            LogicalIndex? pk = def.LogicalIndexes.FirstOrDefault(ix => ix.IndexType == pkType);
            if (pk is null)
            {
                continue;
            }
            PhysicalIndex? phys = def.PhysicalIndexes.FirstOrDefault(p => p.Number == pk.PhysicalNumber);
            if (phys is null)
            {
                continue;
            }
            var colByPhys = def.Columns.ToDictionary(static c => c.PhysicalNumber);
            for (int k = 0; k < phys.Columns.Count; k++)
            {
                string colName = colByPhys.TryGetValue(phys.Columns[k].PhysicalNumber, out ColumnDescriptor? cd) ? cd.Name : string.Empty;
                items.Add(new SchemaPrimaryKeyEntry(
                    TableName: entry.Name,
                    ColumnName: colName,
                    Ordinal: k + 1,
                    PkName: pk.Name));
            }
        }

        items.Sort((a, b) =>
        {
            int cmp = StringComparer.OrdinalIgnoreCase.Compare(a.TableName, b.TableName);
            if (cmp != 0) return cmp;
            cmp = StringComparer.OrdinalIgnoreCase.Compare(a.ColumnName, b.ColumnName);
            return cmp != 0 ? cmp : a.Ordinal.CompareTo(b.Ordinal);
        });

        entries = items;
        return true;
    }

    private static ColumnDescriptor? ResolveViewColumnDescriptor(ISqlDatabase sqlWithViews, ResultColumn rc)
    {
        if (rc.SourceColumn is { } src)
        {
            return src.Column;
        }
        // Only direct base-column pass-throughs through nested saved views carry a bound DaoType, non-null stored Size,
        // and base SourceTable/SourceField; single-column computed expressions (e.g. CStr(ID), ID + 1) set Size == null
        // in SqlBinder.Computed and must stay refused as NotModelled.AdoOpenSchemaViewExpressionColumn.
        if (rc.Origin == ColumnOrigin.DerivedColumn
            && rc.TypeRule == ColumnTypeRule.Bound
            && rc.Size is int colSize
            && !string.IsNullOrEmpty(rc.SourceTable)
            && !string.IsNullOrEmpty(rc.SourceField)
            && sqlWithViews.Table(rc.SourceTable) is { } baseTable)
        {
            foreach (ColumnDescriptor col in baseTable.Columns)
            {
                if (string.Equals(col.Name, rc.SourceField, StringComparison.OrdinalIgnoreCase)
                    && ColumnFacts.DaoType(col) == rc.FieldType
                    && ColumnFacts.Size(col) == colSize)
                {
                    return col;
                }
            }
        }
        return null;
    }
}
