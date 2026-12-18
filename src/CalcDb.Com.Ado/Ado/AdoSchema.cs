using CalcDb.Catalog;
using CalcDb.Com.Com;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Sql;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Com.Ado;

/// <summary>
/// <c>Connection.OpenSchema</c> rowset builders for <c>adSchemaCheckConstraints(5)</c>,
/// <c>adSchemaConstraintColumnUsage(6)</c>, <c>adSchemaKeyColumnUsage(8)</c>,
/// <c>adSchemaReferentialConstraints(9)</c>, <c>adSchemaTableConstraints(10)</c>,
/// <c>adSchemaTablesInfo(19)</c>, <c>adSchemaTables(20)</c>, <c>adSchemaColumns(4)</c>,
/// <c>adSchemaIndexes(12)</c>, <c>adSchemaProcedures(16)</c>, <c>adSchemaProviderTypes(22)</c>,
/// <c>adSchemaViews(23)</c>, <c>adSchemaForeignKeys(27)</c>, <c>adSchemaPrimaryKeys(28)</c>,
/// <c>adSchemaDBInfoKeywords(30)</c>, and <c>adSchemaDBInfoLiterals(31)</c>
/// (W-09; R-ADO-1 ADO-SCHEMA, R-OLEDB-1 OLE-BUFFER; evidence/r-q62-ready-gate/ado-async-and-open-schema-edges-accdb,
/// evidence/r-q54-excl-ddl-ix-cmd/ado-openschema-accdb,
/// evidence/r-q54-excl-ddl-ix-cmd/ado-openschema-mdb, evidence/r-str-ado-act/ado-schema,
/// evidence/r-oledb-odbc/schema-tables, evidence/r-oledb-odbc/schema-columns,
/// evidence/r-oledb-odbc/schema-keys-indexes, evidence/r-oledb-odbc/schema-procedures-views,
/// evidence/r-oledb-odbc/schema-others, evidence/r-q-ado-misc/schema-ids-no-restrictions).
/// </summary>
internal static class AdoSchema
{
    public const int AdSchemaColumns = 4;
    public const int AdSchemaCheckConstraints = 5;
    public const int AdSchemaConstraintColumnUsage = 6;
    public const int AdSchemaKeyColumnUsage = 8;
    public const int AdSchemaReferentialConstraints = 9;
    public const int AdSchemaTableConstraints = 10;
    public const int AdSchemaIndexes = 12;
    public const int AdSchemaProcedures = 16;
    public const int AdSchemaTablesInfo = 19;
    public const int AdSchemaTables = 20;
    public const int AdSchemaProviderTypes = 22;
    public const int AdSchemaViews = 23;
    public const int AdSchemaForeignKeys = 27;
    public const int AdSchemaPrimaryKeys = 28;
    public const int AdSchemaDBInfoKeywords = 30;
    public const int AdSchemaDBInfoLiterals = 31;

    /// <summary>
    /// SchemaEnum values ACE refuses with 0x800A0CB3 when called with no restrictions
    /// (evidence/r-q-ado-misc/schema-ids-no-restrictions, r-oledb-odbc/schema-others #196, #203,
    /// r-q54-excl-ddl-ix-cmd/ado-openschema-accdb #136, r-q54-excl-ddl-ix-cmd/ado-openschema-mdb #136).
    /// Note: adSchemaProviderSpecific (-1) with omitted SchemaID fails 0x800A0BB9 (handled in Connection.OpenSchema).
    /// </summary>
    public static bool IsAceUnsupportedSchema(int schemaId) => schemaId is
        0 or 1 or 2 or 3 or 7 or 11 or 13 or 14 or 15 or 17 or 18 or 21 or 24 or 25 or 26 or 29
        or (>= 32 and <= 43);

    /// <summary>
    /// Build a materialized <see cref="MemoryRowSource"/> for one of the implemented schema rowsets,
    /// or return null with a named refusal for unrecorded catalog shapes inside the implemented schemas.
    /// </summary>
    public static MemoryRowSource? TryBuild(AdoOpenSession session, int schemaId, out Failure? refusal)
    {
        refusal = null;
        return schemaId switch
        {
            AdSchemaColumns => BuildColumns(session, out refusal),
            AdSchemaCheckConstraints => BuildCheckConstraints(session, out refusal),
            AdSchemaConstraintColumnUsage => BuildConstraintColumnUsage(session, out refusal),
            AdSchemaKeyColumnUsage => BuildKeyColumnUsage(session, out refusal),
            AdSchemaReferentialConstraints => BuildReferentialConstraints(session, out refusal),
            AdSchemaTableConstraints => BuildTableConstraints(session, out refusal),
            AdSchemaIndexes => BuildIndexes(session, out refusal),
            AdSchemaProcedures => BuildProcedures(session, out refusal),
            AdSchemaTablesInfo => BuildTablesInfo(session, out refusal),
            AdSchemaTables => BuildTables(session, out refusal),
            AdSchemaProviderTypes => BuildProviderTypes(),
            AdSchemaViews => BuildViews(session, out refusal),
            AdSchemaPrimaryKeys => BuildPrimaryKeys(session, out refusal),
            AdSchemaForeignKeys => BuildForeignKeys(session, out refusal),
            AdSchemaDBInfoKeywords => BuildDbInfoKeywords(),
            AdSchemaDBInfoLiterals => BuildDbInfoLiterals(),
            _ => FailUnbuiltSchema(schemaId, out refusal),
        };
    }

    private static MemoryRowSource? FailUnbuiltSchema(int schemaId, out Failure refusal)
    {
        refusal = Failure.NotModelled(
            "NotModelled.AdoOpenSchemaType",
            $"Connection.OpenSchema({schemaId}) is not implemented in this slice");
        return null;
    }

    // -------------------------------------------------------------------------
    // Column descriptor helpers (exact Type/DefinedSize/Precision/Scale/Attributes from ado-openschema-accdb, ado-openschema-mdb)
    // -------------------------------------------------------------------------

    private static AdoFieldDescriptor ColWStr(string name) => new(name, 202, 255, 255, 255, 70, false, null, -1);
    private static AdoFieldDescriptor ColVarChar(string name) => new(name, 200, 255, 255, 255, 70, false, null, -1);
    private static AdoFieldDescriptor ColMemo(string name) => new(name, 203, 536870910, 255, 255, 198, false, null, -1);
    private static AdoFieldDescriptor ColGuid(string name) => new(name, 72, 16, 255, 255, 86, false, null, -1);
    private static AdoFieldDescriptor ColUInt(string name) => new(name, 19, 4, 10, 255, 86, false, null, -1);
    private static AdoFieldDescriptor ColUSmall(string name) => new(name, 18, 2, 5, 255, 86, false, null, -1);
    private static AdoFieldDescriptor ColSmall(string name) => new(name, 2, 2, 5, 255, 86, false, null, -1);
    private static AdoFieldDescriptor ColInt(string name) => new(name, 3, 4, 10, 255, 86, false, null, -1);
    private static AdoFieldDescriptor ColUBig(string name) => new(name, 21, 8, 255, 255, 86, false, null, -1);
    private static AdoFieldDescriptor ColBool(string name) => new(name, 11, 2, 255, 255, 86, false, null, -1);
    private static AdoFieldDescriptor ColDate(string name) => new(name, 7, 8, 255, 255, 86, false, null, -1);

    private static MemoryCell CellNull() => new(OwnedVariant.Null(), null);
    private static MemoryCell CellText(string? s) => s is null ? CellNull() : new(OwnedVariant.FromText(s), null);
    private static MemoryCell CellBool(bool b) => new(OwnedVariant.FromBoolean(b), null);
    private static MemoryCell CellInt32(int v) => new(OwnedVariant.FromInt32(v), null);
    private static MemoryCell CellInt16(short v) => new(OwnedVariant.FromInt16(v), null);
    private static MemoryCell CellDouble(double v) => new(OwnedVariant.FromDouble(v), null);
    private static MemoryCell CellDateBits(ulong? bits) => bits is ulong b
        ? new(OwnedVariant.FromDate(BitConverter.Int64BitsToDouble((long)b)), null)
        : CellNull();
    private static MemoryCell CellDecimalUInt(uint v) =>
        new(OwnedVariant.FromDecimal(new DecimalValue(0, false, 0, v)), null);
    private static unsafe MemoryCell CellUInt32(uint v)
    {
        using var tmp = OwnedVariant.Empty();
        tmp.Pointer->Vt = (ushort)VarType.UI4;
        tmp.Pointer->Int64 = v;
        return new(tmp.CopyPreservingReference(), null);
    }

    // -------------------------------------------------------------------------
    // Catalog classification helpers
    // -------------------------------------------------------------------------

    private sealed class SchemaRowsetBuilder : IDisposable
    {
        private readonly List<MemoryCell[]> _ownedRows = [];
        private bool _committed;

        public MemoryCell[] Track(MemoryCell[] row)
        {
            _ownedRows.Add(row);
            return row;
        }

        public MemoryRowSource Commit(AdoFieldDescriptor[] columns, List<MemoryCell[]> sortedRows)
        {
            _committed = true;
            return MemoryRowSource.FromRows(columns, sortedRows);
        }

        public void Dispose()
        {
            if (!_committed)
            {
                MemoryRowSource.DisposeRows(_ownedRows);
            }
            _ownedRows.Clear();
        }
    }

    private static bool IsSystemTable(CatalogEntry entry) =>
        (entry.Flags & unchecked((int)0x80000002)) != 0
        || entry.Name.StartsWith("MSys", StringComparison.OrdinalIgnoreCase);

    internal static string ClassifyLocalTableType(CatalogEntry entry)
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

    private static bool IsComplexBackingIndex(TableDefinition def, PhysicalIndex phys)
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

    private static bool IsSelectViewCandidate(SavedQuery query) =>
        query.Family == QueryFamily.Select && query.DeclaredParameters.Count == 0;

    internal static bool IsZeroParamView(AdoOpenSession session, SavedQuery query)
    {
        if (!IsSelectViewCandidate(query))
        {
            return false;
        }
        RenderedSql rendered = QuerySql.Render(query);
        if (rendered.Text is not { } sql)
        {
            return false;
        }
        using BoundSelect? plan = BoundSelect.Prepare(sql, session.SqlWithViews, out _, ansi92Like: true);
        return plan is not null && plan.Parameters.Count == 0;
    }

    private static string? ReadObjectDescription(AdoOpenSession session, CatalogEntry entry)
    {
        PropertyBlob? blob = session.Blob(entry, out _);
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

    internal static (bool HasDefault, string? DefaultText, bool Required, string? Description) ReadColumnProps(
        PropertyBlob? blob,
        string columnName)
    {
        if (blob?.Map(PropertySectionKind.ColumnValues, columnName) is not { } map)
        {
            return (false, null, false, null);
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
        return (hasDefault, defaultText, required, description);
    }

    private static List<CatalogEntry> GetUserTables(AdoOpenSession session) =>
        [.. session.Catalog.LocalTables(session.Format)
            .Where(e => !IsSystemTable(e))
            .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)];

    // -------------------------------------------------------------------------
    // 1. adSchemaTables (20) — 9 columns
    // -------------------------------------------------------------------------

    private static readonly AdoFieldDescriptor[] TablesColumns =
    [
        ColWStr("TABLE_CATALOG"),
        ColWStr("TABLE_SCHEMA"),
        ColWStr("TABLE_NAME"),
        ColWStr("TABLE_TYPE"),
        ColGuid("TABLE_GUID"),
        ColMemo("DESCRIPTION"),
        ColUInt("TABLE_PROPID"),
        ColDate("DATE_CREATED"),
        ColDate("DATE_MODIFIED"),
    ];

    private static MemoryRowSource? BuildTables(AdoOpenSession session, out Failure? refusal)
    {
        refusal = null;
        var entries = new List<(string Name, string TableType, CatalogEntry Entry)>();
        if (session.Catalog.TablesContainer is int container)
        {
            foreach (CatalogEntry entry in session.Catalog.Entries)
            {
                if (entry.ParentId != container)
                {
                    continue;
                }
                if (entry.Type == session.Format.Catalog.LocalTableType)
                {
                    // MSysComplexType_* system tables carry ComplexTypeObjectFlag (0x00030000) and are omitted from
                    // adSchemaTables (r-q54-excl-ddl-ix-cmd/ado-openschema-accdb, r-oledb-odbc/schema-tables).
                    if ((entry.Flags & 0x00030000) == 0x00030000)
                    {
                        continue;
                    }
                    string tableType = ClassifyLocalTableType(entry);
                    entries.Add((entry.Name, tableType, entry));
                }
                else if (entry.Type == 6)
                {
                    // r-enc-link/public-views: native linked table (Type 6) has TABLE_TYPE = "LINK".
                    entries.Add((entry.Name, "LINK", entry));
                }
                else if (entry.Type == 4)
                {
                    refusal = Failure.NotModelled(
                        "NotModelled.AdoOpenSchemaOdbcLinkedTable",
                        $"adSchemaTables on ODBC linked table '{entry.Name}' (MSysObjects Type=4) is not recorded");
                    return null;
                }
                else if (entry.Type == 5)
                {
                    if (session.FindSavedQuery(entry.Name) is { } sq && IsZeroParamView(session, sq))
                    {
                        entries.Add((entry.Name, "VIEW", entry));
                    }
                }
            }
        }

        entries.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));

        var rows = new List<MemoryCell[]>(entries.Count);
        foreach ((string name, string tableType, CatalogEntry entry) in entries)
        {
            string? descr = ReadObjectDescription(session, entry);
            rows.Add(
            [
                CellNull(),
                CellNull(),
                CellText(name),
                CellText(tableType),
                CellNull(),
                CellText(descr),
                CellNull(),
                CellDateBits(entry.DateCreateBits),
                CellDateBits(entry.DateUpdateBits),
            ]);
        }
        return MemoryRowSource.FromRows(TablesColumns, rows);
    }

    // -------------------------------------------------------------------------
    // 2. adSchemaColumns (4) — 28 columns
    // -------------------------------------------------------------------------

    private static readonly AdoFieldDescriptor[] ColumnsSchemaColumns =
    [
        ColWStr("TABLE_CATALOG"),
        ColWStr("TABLE_SCHEMA"),
        ColWStr("TABLE_NAME"),
        ColWStr("COLUMN_NAME"),
        ColGuid("COLUMN_GUID"),
        ColUInt("COLUMN_PROPID"),
        ColUInt("ORDINAL_POSITION"),
        ColBool("COLUMN_HASDEFAULT"),
        ColMemo("COLUMN_DEFAULT"),
        ColUInt("COLUMN_FLAGS"),
        ColBool("IS_NULLABLE"),
        ColUSmall("DATA_TYPE"),
        ColGuid("TYPE_GUID"),
        ColUInt("CHARACTER_MAXIMUM_LENGTH"),
        ColUInt("CHARACTER_OCTET_LENGTH"),
        ColUSmall("NUMERIC_PRECISION"),
        ColSmall("NUMERIC_SCALE"),
        ColUInt("DATETIME_PRECISION"),
        ColWStr("CHARACTER_SET_CATALOG"),
        ColWStr("CHARACTER_SET_SCHEMA"),
        ColWStr("CHARACTER_SET_NAME"),
        ColWStr("COLLATION_CATALOG"),
        ColWStr("COLLATION_SCHEMA"),
        ColWStr("COLLATION_NAME"),
        ColWStr("DOMAIN_CATALOG"),
        ColWStr("DOMAIN_SCHEMA"),
        ColWStr("DOMAIN_NAME"),
        ColMemo("DESCRIPTION"),
    ];

    private static MemoryRowSource? BuildColumns(AdoOpenSession session, out Failure? refusal)
    {
        refusal = null;
        using var builder = new SchemaRowsetBuilder();
        var items = new List<(string TableName, string ColumnName, MemoryCell[] Row)>();

        // Local user tables
        foreach (CatalogEntry entry in GetUserTables(session))
        {
            if (session.Definition(entry, out string? defErr) is not { } def)
            {
                refusal = Failure.NotModelled(
                    "NotModelled.AdoOpenSchemaColumns",
                    defErr ?? $"adSchemaColumns could not read definition for '{entry.Name}'");
                return null;
            }
            PropertyBlob? blob = session.Blob(entry, out _);
            int ordinalOneBased = 0;
            for (int i = 0; i < def.Columns.Count; i++)
            {
                ColumnDescriptor col = def.Columns[i];
                if (col.TypeCode == NativeTypes.Complex && (col.ExtendedFlags & 0x20) != 0)
                {
                    // Skip hidden internal complex version-history backing columns (matching TableDefObject.IsVisibleTableDefColumn / AdoxTablesObject.IsVisibleTableColumn).
                    continue;
                }
                ordinalOneBased++;
                (bool hasDefault, string? defaultText, bool required, string? descr) = ReadColumnProps(blob, col.Name);
                MemoryCell[]? row = BuildColumnRow(
                    entry.Name,
                    col.Name,
                    ordinalOneBased: ordinalOneBased,
                    col,
                    isView: false,
                    hasDefault,
                    defaultText,
                    required,
                    descr,
                    out refusal);
                if (row is null)
                {
                    return null;
                }
                items.Add((entry.Name, col.Name, builder.Track(row)));
            }
        }

        // Views (saved zero-parameter SELECT queries; UNION queries excluded per BUG-HRV-011)
        if (session.Queries is not null)
        {
            foreach (SavedQuery sq in session.Queries.Queries)
            {
                if (!IsSelectViewCandidate(sq))
                {
                    continue;
                }
                RenderedSql rendered = QuerySql.Render(sq);
                if (rendered.Text is not { } sql)
                {
                    continue;
                }
                using BoundSelect? plan = BoundSelect.Prepare(sql, session.SqlWithViews, out _, ansi92Like: true);
                if (plan is null || plan.Parameters.Count > 0)
                {
                    continue;
                }
                for (int i = 0; i < plan.Columns.Count; i++)
                {
                    ResultColumn rc = plan.Columns[i];
                    if (ResolveViewColumnDescriptor(session, rc) is not { } colDesc)
                    {
                        refusal = Failure.NotModelled(
                            "NotModelled.AdoOpenSchemaViewExpressionColumn",
                            $"adSchemaColumns for computed view column '{sq.Name}.{rc.Name}' is not recorded");
                        return null;
                    }
                    MemoryCell[]? row = BuildColumnRow(
                        sq.Name,
                        rc.Name,
                        ordinalOneBased: i + 1,
                        colDesc,
                        isView: true,
                        hasDefault: false,
                        defaultText: null,
                        required: false,
                        description: null,
                        out refusal);
                    if (row is null)
                    {
                        return null;
                    }
                    items.Add((sq.Name, rc.Name, builder.Track(row)));
                }
            }
        }

        items.Sort((a, b) =>
        {
            int cmp = StringComparer.OrdinalIgnoreCase.Compare(a.TableName, b.TableName);
            return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.ColumnName, b.ColumnName);
        });

        var rows = new List<MemoryCell[]>(items.Count);
        foreach (var item in items)
        {
            rows.Add(item.Row);
        }
        return builder.Commit(ColumnsSchemaColumns, rows);
    }

    private static MemoryCell[]? BuildColumnRow(
        string tableName,
        string columnName,
        int ordinalOneBased,
        ColumnDescriptor col,
        bool isView,
        bool hasDefault,
        string? defaultText,
        bool required,
        string? description,
        out Failure? refusal)
    {
        refusal = null;
        byte typeCode = col.CalculatedResultType ?? col.TypeCode;
        if (typeCode == NativeTypes.Text && col.IsFixed)
        {
            refusal = Failure.NotModelled(
                "NotModelled.AdoOpenSchemaColumnFixedChar",
                $"OpenSchema(adSchemaColumns) for fixed-length NCHAR column '{col.Name}' is not recorded");
            return null;
        }
        bool isNullable = typeCode != NativeTypes.Boolean && !col.IsAutoNumber && (!required || isView);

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

        int dataType;
        MemoryCell? charMax = null;
        MemoryCell? charOctet = null;
        MemoryCell? numPrec = null;
        MemoryCell? numScale = null;
        MemoryCell? dtPrec = null;

        switch (typeCode)
        {
            case NativeTypes.Boolean:
                dataType = 11;
                charMax = CellDouble(2);
                break;
            case NativeTypes.Byte:
                dataType = 17;
                numPrec = CellInt32(3);
                break;
            case NativeTypes.Integer:
                dataType = 2;
                numPrec = CellInt32(5);
                break;
            case NativeTypes.Long:
                dataType = 3;
                numPrec = CellInt32(10);
                break;
            case NativeTypes.Single:
                dataType = 4;
                numPrec = CellInt32(7);
                break;
            case NativeTypes.Double:
                dataType = 5;
                numPrec = CellInt32(15);
                break;
            case NativeTypes.Currency:
                dataType = 6;
                numPrec = CellInt32(19);
                break;
            case NativeTypes.DateTime:
                dataType = 7;
                dtPrec = CellDouble(0);
                break;
            case NativeTypes.Guid:
                dataType = 72;
                break;
            case NativeTypes.Numeric:
                dataType = 131;
                numPrec = CellInt32(col.NumericPrecision);
                numScale = CellInt16(col.NumericScale);
                break;
            case NativeTypes.Text:
                dataType = 130; // DBTYPE_WSTR
                charMax = CellDouble(col.Length / 2);
                charOctet = CellDouble(col.Length);
                break;
            case NativeTypes.Memo:
                dataType = 130;
                charMax = CellDouble(0);
                charOctet = CellDouble(0);
                break;
            case NativeTypes.Binary:
                dataType = 128; // DBTYPE_BYTES
                charMax = CellDouble(col.Length);
                charOctet = CellDouble(col.Length);
                break;
            case NativeTypes.Ole:
                dataType = 128;
                charMax = CellDouble(0);
                charOctet = CellDouble(0);
                break;
            default:
                refusal = Failure.NotModelled(
                    "NotModelled.AdoOpenSchemaColumnType",
                    $"adSchemaColumns for column '{tableName}.{columnName}' with native type code {typeCode} is not recorded");
                return null;
        }

        return
        [
            CellNull(),                          // 0 TABLE_CATALOG
            CellNull(),                          // 1 TABLE_SCHEMA
            CellText(tableName),                 // 2 TABLE_NAME
            CellText(columnName),                // 3 COLUMN_NAME
            CellNull(),                          // 4 COLUMN_GUID
            CellNull(),                          // 5 COLUMN_PROPID
            CellDouble(ordinalOneBased),         // 6 ORDINAL_POSITION (declared 19, runtime VT_R8)
            CellBool(hasDefault),                // 7 COLUMN_HASDEFAULT
            CellText(defaultText),               // 8 COLUMN_DEFAULT
            CellDouble(flags),                   // 9 COLUMN_FLAGS (declared 19, runtime VT_R8)
            CellBool(isNullable),                // 10 IS_NULLABLE
            CellInt32(dataType),                 // 11 DATA_TYPE (declared 18, runtime VT_I4)
            CellNull(),                          // 12 TYPE_GUID
            charMax ?? CellNull(),               // 13 CHARACTER_MAXIMUM_LENGTH (declared 19, runtime VT_R8)
            charOctet ?? CellNull(),             // 14 CHARACTER_OCTET_LENGTH (declared 19, runtime VT_R8)
            numPrec ?? CellNull(),               // 15 NUMERIC_PRECISION (declared 18, runtime VT_I4)
            numScale ?? CellNull(),              // 16 NUMERIC_SCALE (declared 2, runtime VT_I2)
            dtPrec ?? CellNull(),                // 17 DATETIME_PRECISION (declared 19, runtime VT_R8)
            CellNull(),                          // 18 CHARACTER_SET_CATALOG
            CellNull(),                          // 19 CHARACTER_SET_SCHEMA
            CellNull(),                          // 20 CHARACTER_SET_NAME
            CellNull(),                          // 21 COLLATION_CATALOG
            CellNull(),                          // 22 COLLATION_SCHEMA
            CellNull(),                          // 23 COLLATION_NAME
            CellNull(),                          // 24 DOMAIN_CATALOG
            CellNull(),                          // 25 DOMAIN_SCHEMA
            CellNull(),                          // 26 DOMAIN_NAME
            CellText(description),               // 27 DESCRIPTION
        ];
    }

    // -------------------------------------------------------------------------
    // 3. adSchemaIndexes (12) — 25 columns
    // -------------------------------------------------------------------------

    private static readonly AdoFieldDescriptor[] IndexesColumns =
    [
        ColWStr("TABLE_CATALOG"),
        ColWStr("TABLE_SCHEMA"),
        ColWStr("TABLE_NAME"),
        ColWStr("INDEX_CATALOG"),
        ColWStr("INDEX_SCHEMA"),
        ColWStr("INDEX_NAME"),
        ColBool("PRIMARY_KEY"),
        ColBool("UNIQUE"),
        ColBool("CLUSTERED"),
        ColUSmall("TYPE"),
        ColInt("FILL_FACTOR"),
        ColInt("INITIAL_SIZE"),
        ColInt("NULLS"),
        ColBool("SORT_BOOKMARKS"),
        ColBool("AUTO_UPDATE"),
        ColInt("NULL_COLLATION"),
        ColUInt("ORDINAL_POSITION"),
        ColWStr("COLUMN_NAME"),
        ColGuid("COLUMN_GUID"),
        ColUInt("COLUMN_PROPID"),
        ColSmall("COLLATION"),
        ColUBig("CARDINALITY"),
        ColInt("PAGES"),
        ColWStr("FILTER_CONDITION"),
        ColBool("INTEGRATED"),
    ];

    private static MemoryRowSource? BuildIndexes(AdoOpenSession session, out Failure? refusal)
    {
        refusal = null;
        using var builder = new SchemaRowsetBuilder();
        var items = new List<(bool IsPk, bool IsUnique, string TableName, string IndexName, int Ordinal, MemoryCell[] Row)>();
        IndexDescriptorRules ixRules = session.Format.IndexDescriptor;

        foreach (CatalogEntry entry in GetUserTables(session))
        {
            if (session.Definition(entry, out string? defErr) is not { } def)
            {
                refusal = Failure.NotModelled(
                    "NotModelled.AdoOpenSchemaIndexes",
                    defErr ?? $"adSchemaIndexes could not read definition for '{entry.Name}'");
                return null;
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
                if (!physByNum.TryGetValue(logical.PhysicalNumber, out PhysicalIndex? phys))
                {
                    continue;
                }
                if (IsComplexBackingIndex(def, phys))
                {
                    continue;
                }
                if (phys.IgnoreNulls(ixRules))
                {
                    refusal = Failure.NotModelled(
                        "NotModelled.AdoOpenSchemaIndexIgnoreNulls",
                        $"adSchemaIndexes NULLS flag for IgnoreNulls index '{entry.Name}.{logical.Name}' is not recorded");
                    return null;
                }
                bool isPk = logical.IndexType == ixRules.PrimaryKeyType;
                bool isUnique = phys.Unique(ixRules);
                int nullsVal = phys.Required(ixRules) ? 1 : 0;

                for (int k = 0; k < phys.Columns.Count; k++)
                {
                    IndexColumn ixCol = phys.Columns[k];
                    string colName = colByPhys.TryGetValue(ixCol.PhysicalNumber, out ColumnDescriptor? cd) ? cd.Name : "";
                    short collation = ixCol.Ascending ? (short)1 : (short)2;
                    int ord = k + 1;

                    MemoryCell[] row = builder.Track(
                    [
                        CellNull(),                          // 0 TABLE_CATALOG
                        CellNull(),                          // 1 TABLE_SCHEMA
                        CellText(entry.Name),                // 2 TABLE_NAME
                        CellNull(),                          // 3 INDEX_CATALOG
                        CellNull(),                          // 4 INDEX_SCHEMA
                        CellText(logical.Name),              // 5 INDEX_NAME
                        CellBool(isPk),                      // 6 PRIMARY_KEY
                        CellBool(isUnique),                  // 7 UNIQUE
                        CellBool(false),                     // 8 CLUSTERED
                        CellInt32(1),                        // 9 TYPE (DBPROPVAL_IT_BTREE, declared 18, runtime VT_I4)
                        CellInt32(100),                      // 10 FILL_FACTOR
                        CellInt32(4096),                     // 11 INITIAL_SIZE
                        CellInt32(nullsVal),                 // 12 NULLS (1=DISALLOW on PK/Required, 0=ALLOW)
                        CellBool(false),                     // 13 SORT_BOOKMARKS
                        CellBool(true),                      // 14 AUTO_UPDATE
                        CellInt32(4),                        // 15 NULL_COLLATION (DBPROPVAL_NC_LOW)
                        CellDouble(ord),                     // 16 ORDINAL_POSITION (declared 19, runtime VT_R8)
                        CellText(colName),                   // 17 COLUMN_NAME
                        CellNull(),                          // 18 COLUMN_GUID
                        CellNull(),                          // 19 COLUMN_PROPID
                        CellInt16(collation),                // 20 COLLATION (1=ASC, 2=DESC)
                        CellDecimalUInt(phys.UniqueEntryCount), // 21 CARDINALITY (declared 21, runtime VT_DECIMAL scale 0)
                        CellInt32(1),                        // 22 PAGES
                        CellNull(),                          // 23 FILTER_CONDITION
                        CellBool(true),                      // 24 INTEGRATED
                    ]);
                    items.Add((isPk, isUnique, entry.Name, logical.Name, ord, row));
                }
            }
        }

        // Ordering (BUG-SMP-007 / lab-smp-b2, r-oledb-odbc/schema-keys-indexes):
        // PRIMARY_KEY desc, UNIQUE desc, INDEX_NAME asc, TABLE_NAME asc, ORDINAL_POSITION asc.
        items.Sort((a, b) =>
        {
            int cmp = b.IsPk.CompareTo(a.IsPk);
            if (cmp != 0) return cmp;
            cmp = b.IsUnique.CompareTo(a.IsUnique);
            if (cmp != 0) return cmp;
            cmp = StringComparer.OrdinalIgnoreCase.Compare(a.IndexName, b.IndexName);
            if (cmp != 0) return cmp;
            cmp = StringComparer.OrdinalIgnoreCase.Compare(a.TableName, b.TableName);
            if (cmp != 0) return cmp;
            return a.Ordinal.CompareTo(b.Ordinal);
        });

        var rows = new List<MemoryCell[]>(items.Count);
        foreach (var item in items)
        {
            rows.Add(item.Row);
        }
        return builder.Commit(IndexesColumns, rows);
    }

    // -------------------------------------------------------------------------
    // 4. adSchemaPrimaryKeys (28) — 8 columns
    // -------------------------------------------------------------------------

    private static readonly AdoFieldDescriptor[] PrimaryKeysColumns =
    [
        ColWStr("TABLE_CATALOG"),
        ColWStr("TABLE_SCHEMA"),
        ColWStr("TABLE_NAME"),
        ColWStr("COLUMN_NAME"),
        ColGuid("COLUMN_GUID"),
        ColUInt("COLUMN_PROPID"),
        ColUInt("ORDINAL"),
        ColWStr("PK_NAME"),
    ];

    private static MemoryRowSource? BuildPrimaryKeys(AdoOpenSession session, out Failure? refusal)
    {
        refusal = null;
        using var builder = new SchemaRowsetBuilder();
        var items = new List<(string TableName, string ColumnName, int Ordinal, MemoryCell[] Row)>();
        byte pkType = session.Format.IndexDescriptor.PrimaryKeyType;

        foreach (CatalogEntry entry in GetUserTables(session))
        {
            if (session.Definition(entry, out string? defErr) is not { } def)
            {
                refusal = Failure.NotModelled(
                    "NotModelled.AdoOpenSchemaPrimaryKeys",
                    defErr ?? $"adSchemaPrimaryKeys could not read definition for '{entry.Name}'");
                return null;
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
                string colName = colByPhys.TryGetValue(phys.Columns[k].PhysicalNumber, out ColumnDescriptor? cd) ? cd.Name : "";
                int ord = k + 1;
                items.Add((entry.Name, colName, ord, builder.Track(
                [
                    CellNull(),
                    CellNull(),
                    CellText(entry.Name),
                    CellText(colName),
                    CellNull(),
                    CellNull(),
                    CellDouble(ord),
                    CellText(pk.Name),
                ])));
            }
        }

        // BUG-SMP-007 (lab-smp-b2 / OLE DB DBSCHEMA_PRIMARY_KEYS): ordered by (TABLE_NAME ASC, COLUMN_NAME ASC).
        items.Sort((a, b) =>
        {
            int cmp = StringComparer.OrdinalIgnoreCase.Compare(a.TableName, b.TableName);
            if (cmp != 0) return cmp;
            cmp = StringComparer.OrdinalIgnoreCase.Compare(a.ColumnName, b.ColumnName);
            return cmp != 0 ? cmp : a.Ordinal.CompareTo(b.Ordinal);
        });

        var rows = new List<MemoryCell[]>(items.Count);
        foreach (var item in items)
        {
            rows.Add(item.Row);
        }
        return builder.Commit(PrimaryKeysColumns, rows);
    }

    // -------------------------------------------------------------------------
    // 5. adSchemaForeignKeys (27) — 18 columns
    // -------------------------------------------------------------------------

    private static readonly AdoFieldDescriptor[] ForeignKeysColumns =
    [
        ColWStr("PK_TABLE_CATALOG"),
        ColWStr("PK_TABLE_SCHEMA"),
        ColWStr("PK_TABLE_NAME"),
        ColWStr("PK_COLUMN_NAME"),
        ColGuid("PK_COLUMN_GUID"),
        ColUInt("PK_COLUMN_PROPID"),
        ColWStr("FK_TABLE_CATALOG"),
        ColWStr("FK_TABLE_SCHEMA"),
        ColWStr("FK_TABLE_NAME"),
        ColWStr("FK_COLUMN_NAME"),
        ColGuid("FK_COLUMN_GUID"),
        ColUInt("FK_COLUMN_PROPID"),
        ColUInt("ORDINAL"),
        ColWStr("UPDATE_RULE"),
        ColWStr("DELETE_RULE"),
        ColWStr("PK_NAME"),
        ColWStr("FK_NAME"),
        ColSmall("DEFERRABILITY"),
    ];

    private static string? ResolveReferencedUniqueIndexName(
        TableDefinition parentDef,
        Relationship rel,
        IndexDescriptorRules ixRules)
    {
        var physByColName = new Dictionary<string, int>(parentDef.Columns.Count, StringComparer.OrdinalIgnoreCase);
        foreach (ColumnDescriptor col in parentDef.Columns)
        {
            physByColName[col.Name] = col.PhysicalNumber;
        }
        var refColNums = new int[rel.Columns.Count];
        for (int i = 0; i < rel.Columns.Count; i++)
        {
            if (!physByColName.TryGetValue(rel.Columns[i].Referenced, out int physNum))
            {
                return null;
            }
            refColNums[i] = physNum;
        }
        var physByNum = parentDef.PhysicalIndexes.ToDictionary(static p => p.Number);
        string? uniqueFallback = null;
        foreach (LogicalIndex ix in parentDef.LogicalIndexes)
        {
            if (ix.Name.StartsWith('.') || ix.IndexType == ixRules.ForeignKeyType)
            {
                continue;
            }
            if (!physByNum.TryGetValue(ix.PhysicalNumber, out PhysicalIndex? phys) || phys.Columns.Count != refColNums.Length)
            {
                continue;
            }
            bool isPk = ix.IndexType == ixRules.PrimaryKeyType;
            if (!isPk && !phys.Unique(ixRules))
            {
                continue;
            }
            bool matchesInOrder = true;
            for (int k = 0; k < refColNums.Length; k++)
            {
                if (phys.Columns[k].PhysicalNumber != refColNums[k])
                {
                    matchesInOrder = false;
                    break;
                }
            }
            if (!matchesInOrder)
            {
                continue;
            }
            if (isPk)
            {
                return ix.Name;
            }
            uniqueFallback ??= ix.Name;
        }
        return uniqueFallback;
    }

    private static MemoryRowSource? BuildForeignKeys(AdoOpenSession session, out Failure? refusal)
    {
        refusal = null;
        using var builder = new SchemaRowsetBuilder();
        var items = new List<(string FkTable, string FkName, int Ordinal, MemoryCell[] Row)>();
        if (session.Relationships(out string? relErr) is not { } rels)
        {
            refusal = Failure.NotModelled(
                "NotModelled.AdoOpenSchemaForeignKeys",
                relErr ?? "adSchemaForeignKeys: MSysRelationships could not be read");
            return null;
        }
        if (rels.Count > 0)
        {
            IndexDescriptorRules ixRules = session.Format.IndexDescriptor;
            var parentDefs = new Dictionary<string, TableDefinition>(StringComparer.OrdinalIgnoreCase);
            foreach (CatalogEntry entry in GetUserTables(session))
            {
                if (session.Definition(entry, out string? defErr) is not { } def)
                {
                    refusal = Failure.NotModelled(
                        "NotModelled.AdoOpenSchemaForeignKeys",
                        defErr ?? $"adSchemaForeignKeys could not read definition for '{entry.Name}'");
                    return null;
                }
                parentDefs[entry.Name] = def;
            }

            foreach (Relationship rel in rels)
            {
                // Only plain enforced NO ACTION relationships are recorded (r-q54-excl-ddl-ix-cmd/ado-openschema-accdb,
                // r-q54-excl-ddl-ix-cmd/ado-openschema-mdb, r-oledb-odbc/schema-keys-indexes); refuse DontEnforce/CASCADE/SET NULL.
                if ((rel.Attributes & (2 | 256 | 4096 | 0x2000)) != 0)
                {
                    refusal = Failure.NotModelled(
                        "NotModelled.AdoOpenSchemaForeignKeyAttributes",
                        $"adSchemaForeignKeys for relationship '{rel.Name}' with attributes 0x{rel.Attributes:X} is not recorded");
                    return null;
                }
                const string updateRule = "NO ACTION";
                const string deleteRule = "NO ACTION";
                string? pkName = parentDefs.TryGetValue(rel.Table, out TableDefinition? parentDef)
                    ? ResolveReferencedUniqueIndexName(parentDef, rel, ixRules)
                    : null;

                for (int k = 0; k < rel.Columns.Count; k++)
                {
                    RelationshipColumn col = rel.Columns[k];
                    int ord = k + 1;
                    items.Add((rel.ForeignTable, rel.Name, ord, builder.Track(
                    [
                        CellNull(),                  // 0 PK_TABLE_CATALOG
                        CellNull(),                  // 1 PK_TABLE_SCHEMA
                        CellText(rel.Table),         // 2 PK_TABLE_NAME
                        CellText(col.Referenced),    // 3 PK_COLUMN_NAME
                        CellNull(),                  // 4 PK_COLUMN_GUID
                        CellNull(),                  // 5 PK_COLUMN_PROPID
                        CellNull(),                  // 6 FK_TABLE_CATALOG
                        CellNull(),                  // 7 FK_TABLE_SCHEMA
                        CellText(rel.ForeignTable),  // 8 FK_TABLE_NAME
                        CellText(col.Foreign),       // 9 FK_COLUMN_NAME
                        CellNull(),                  // 10 FK_COLUMN_GUID
                        CellNull(),                  // 11 FK_COLUMN_PROPID
                        CellDouble(ord),             // 12 ORDINAL (declared 19, runtime VT_R8)
                        CellText(updateRule),        // 13 UPDATE_RULE
                        CellText(deleteRule),        // 14 DELETE_RULE
                        CellText(pkName),            // 15 PK_NAME
                        CellText(rel.Name),          // 16 FK_NAME
                        CellNull(),                  // 17 DEFERRABILITY
                    ])));
                }
            }
        }

        // BUG-SMP-007 (lab-smp-b2): ordered by (FK_TABLE_NAME ASC, FK_NAME ASC, ORDINAL ASC).
        items.Sort((a, b) =>
        {
            int cmp = StringComparer.OrdinalIgnoreCase.Compare(a.FkTable, b.FkTable);
            if (cmp != 0) return cmp;
            cmp = StringComparer.OrdinalIgnoreCase.Compare(a.FkName, b.FkName);
            if (cmp != 0) return cmp;
            return a.Ordinal.CompareTo(b.Ordinal);
        });

        var rows = new List<MemoryCell[]>(items.Count);
        foreach (var item in items)
        {
            rows.Add(item.Row);
        }
        return builder.Commit(ForeignKeysColumns, rows);
    }

    // -------------------------------------------------------------------------
    // 6. adSchemaProcedures (16) — 8 columns (r-str-ado-act/ado-schema, r-oledb-odbc/schema-procedures-views)
    // -------------------------------------------------------------------------

    private static readonly AdoFieldDescriptor[] ProceduresColumns =
    [
        ColWStr("PROCEDURE_CATALOG"),
        ColWStr("PROCEDURE_SCHEMA"),
        ColWStr("PROCEDURE_NAME"),
        ColSmall("PROCEDURE_TYPE"),
        ColMemo("PROCEDURE_DEFINITION"),
        ColMemo("DESCRIPTION"),
        ColDate("DATE_CREATED"),
        ColDate("DATE_MODIFIED"),
    ];

    private static MemoryRowSource? BuildProcedures(AdoOpenSession session, out Failure? refusal)
    {
        refusal = null;
        var items = new List<(string Name, short ProcedureType, string Definition, CatalogEntry Entry)>();
        if (session.Catalog.TablesContainer is int container)
        {
            foreach (CatalogEntry entry in session.Catalog.Entries)
            {
                if (entry.ParentId != container || entry.Type != 5)
                {
                    continue;
                }
                if (session.FindSavedQuery(entry.Name) is not { } sq)
                {
                    continue;
                }
                RenderedSql rendered = QuerySql.Render(sq);
                if (rendered.Text is not { } sql)
                {
                    refusal = Failure.NotModelled(
                        "NotModelled.AdoOpenSchemaProcedureSql",
                        $"adSchemaProcedures for saved query '{entry.Name}' whose SQL did not render: {rendered.NotModelled}");
                    return null;
                }
                short procType;
                if (sq.Family is QueryFamily.Select or QueryFamily.Union)
                {
                    using BoundSelect? plan = BoundSelect.Prepare(sql, session.SqlWithViews, out SqlFailure? prepFailure, ansi92Like: true);
                    if (plan is null)
                    {
                        refusal = Failure.NotModelled(
                            "NotModelled.AdoOpenSchemaProcedureSql",
                            $"adSchemaProcedures for saved query '{entry.Name}' whose SQL did not bind: {prepFailure?.Message ?? "unknown"}");
                        return null;
                    }
                    if (plan.Parameters.Count == 0)
                    {
                        continue;
                    }
                    procType = 3; // DB_PT_FUNCTION (row-returning query: QParam, QMulti)
                }
                else if (sq.Family is QueryFamily.Update or QueryFamily.Delete or QueryFamily.Append or QueryFamily.MakeTable)
                {
                    procType = 2; // DB_PT_PROCEDURE (non-row-returning action query: QAction)
                }
                else
                {
                    refusal = Failure.NotModelled(
                        "NotModelled.AdoOpenSchemaProcedureFamily",
                        $"adSchemaProcedures for saved query '{entry.Name}' ({sq.Family}) is not recorded");
                    return null;
                }
                items.Add((entry.Name, procType, sql, entry));
            }
        }

        items.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));

        var rows = new List<MemoryCell[]>(items.Count);
        foreach ((string name, short procType, string sql, CatalogEntry entry) in items)
        {
            string? descr = ReadObjectDescription(session, entry);
            rows.Add(
            [
                CellNull(),
                CellNull(),
                CellText(name),
                CellInt16(procType),
                CellText(sql),
                CellText(descr),
                CellDateBits(entry.DateCreateBits),
                CellDateBits(entry.DateUpdateBits),
            ]);
        }
        return MemoryRowSource.FromRows(ProceduresColumns, rows);
    }

    // -------------------------------------------------------------------------
    // 7. adSchemaViews (23) — 9 columns (r-oledb-odbc/schema-procedures-views, r-str-ado-act/ado-schema)
    // -------------------------------------------------------------------------

    private static readonly AdoFieldDescriptor[] ViewsColumns =
    [
        ColWStr("TABLE_CATALOG"),
        ColWStr("TABLE_SCHEMA"),
        ColWStr("TABLE_NAME"),
        ColMemo("VIEW_DEFINITION"),
        ColBool("CHECK_OPTION"),
        ColBool("IS_UPDATABLE"),
        ColMemo("DESCRIPTION"),
        ColDate("DATE_CREATED"),
        ColDate("DATE_MODIFIED"),
    ];

    private static MemoryRowSource? BuildViews(AdoOpenSession session, out Failure? refusal)
    {
        refusal = null;
        var items = new List<(string Name, string Definition, bool IsUpdatable, CatalogEntry Entry)>();
        if (session.Catalog.TablesContainer is int container)
        {
            foreach (CatalogEntry entry in session.Catalog.Entries)
            {
                if (entry.ParentId != container || entry.Type != 5)
                {
                    continue;
                }
                if (session.FindSavedQuery(entry.Name) is not { } sq)
                {
                    continue;
                }
                if (!IsSelectViewCandidate(sq))
                {
                    continue;
                }
                RenderedSql rendered = QuerySql.Render(sq);
                if (rendered.Text is not { } sql)
                {
                    refusal = Failure.NotModelled(
                        "NotModelled.AdoOpenSchemaViewSql",
                        $"adSchemaViews for saved query '{entry.Name}' whose SQL did not render: {rendered.NotModelled}");
                    return null;
                }
                using BoundSelect? plan = BoundSelect.Prepare(sql, session.SqlWithViews, out SqlFailure? prepFailure, ansi92Like: true);
                if (plan is null)
                {
                    refusal = Failure.NotModelled(
                        "NotModelled.AdoOpenSchemaViewSql",
                        $"adSchemaViews for saved query '{entry.Name}' whose SQL did not bind: {prepFailure?.Message ?? "unknown"}");
                    return null;
                }
                if (plan.Parameters.Count != 0)
                {
                    continue;
                }
                if (plan.TryUpdatable(ResultKind.Dynaset, out string? open) is not true)
                {
                    refusal = Failure.NotModelled(
                        open ?? "NotModelled.AdoOpenSchemaViewUpdatable",
                        $"adSchemaViews IS_UPDATABLE for non-updatable view '{entry.Name}' is not recorded (evidence/r-oledb-odbc/schema-procedures-views only records updatable views)");
                    return null;
                }
                items.Add((entry.Name, sql, true, entry));
            }
        }

        items.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));

        var rows = new List<MemoryCell[]>(items.Count);
        foreach ((string name, string sql, bool isUpdatable, CatalogEntry entry) in items)
        {
            string? descr = ReadObjectDescription(session, entry);
            rows.Add(
            [
                CellNull(),
                CellNull(),
                CellText(name),
                CellText(sql),
                CellNull(),
                CellBool(isUpdatable),
                CellText(descr),
                CellDateBits(entry.DateCreateBits),
                CellDateBits(entry.DateUpdateBits),
            ]);
        }
        return MemoryRowSource.FromRows(ViewsColumns, rows);
    }

    // -------------------------------------------------------------------------
    // 8. adSchemaProviderTypes (22) — 21 columns, 15 fixed rows (r-str-ado-act/ado-schema #52-57, r-oledb-odbc/schema-others #10-16)
    // -------------------------------------------------------------------------

    private static readonly AdoFieldDescriptor[] ProviderTypesColumns =
    [
        ColWStr("TYPE_NAME"),
        ColUSmall("DATA_TYPE"),
        ColUInt("COLUMN_SIZE"),
        ColWStr("LITERAL_PREFIX"),
        ColWStr("LITERAL_SUFFIX"),
        ColWStr("CREATE_PARAMS"),
        ColBool("IS_NULLABLE"),
        ColBool("CASE_SENSITIVE"),
        ColUInt("SEARCHABLE"),
        ColBool("UNSIGNED_ATTRIBUTE"),
        ColBool("FIXED_PREC_SCALE"),
        ColBool("AUTO_UNIQUE_VALUE"),
        ColWStr("LOCAL_TYPE_NAME"),
        ColSmall("MINIMUM_SCALE"),
        ColSmall("MAXIMUM_SCALE"),
        ColGuid("GUID"),
        ColWStr("TYPELIB"),
        ColWStr("VERSION"),
        ColBool("IS_LONG"),
        ColBool("BEST_MATCH"),
        ColBool("IS_FIXEDLENGTH"),
    ];

    private sealed record ProviderTypeRowSpec(
        string TypeName,
        int DataType,
        double ColumnSize,
        string? LiteralPrefix,
        string? LiteralSuffix,
        string? CreateParams,
        bool IsNullable,
        bool UnsignedAttribute,
        bool FixedPrecScale,
        bool AutoUniqueValue,
        short? MinScale,
        short? MaxScale,
        bool IsLong,
        bool BestMatch,
        bool IsFixedLength);

    private static readonly ProviderTypeRowSpec[] ProviderTypeSpecs =
    [
        new("Short",      2,   5,          null,  null, null,              true,  false, true,  false, null, null, false, true,  true),
        new("Long",       3,   10,         null,  null, null,              true,  false, true,  true,  null, null, false, true,  true),
        new("Single",     4,   7,          null,  null, null,              true,  false, false, false, null, null, false, true,  true),
        new("Double",     5,   15,         null,  null, null,              true,  false, false, false, null, null, false, true,  true),
        new("Currency",   6,   19,         null,  null, null,              true,  false, true,  false, null, null, false, true,  true),
        new("DateTime",   7,   8,          "#",   "#",  null,              true,  true,  true,  false, null, null, false, true,  true),
        new("Bit",        11,  2,          null,  null, null,              false, true,  true,  false, null, null, false, true,  true),
        new("Byte",       17,  3,          null,  null, null,              true,  true,  true,  false, null, null, false, true,  true),
        new("GUID",       72,  16,         null,  null, null,              true,  true,  true,  false, null, null, false, true,  true),
        new("BigBinary",  128, 4000,       "0x",  null, null,              true,  true,  false, false, null, null, false, false, false),
        new("LongBinary", 128, 1073741823, "0x",  null, null,              true,  true,  true,  false, null, null, true,  false, false),
        new("VarBinary",  128, 510,        "0x",  null, "max length",      true,  true,  true,  false, null, null, false, true,  false),
        new("LongText",   130, 536870910,  "'",   "'",  null,              true,  true,  true,  false, null, null, true,  false, false),
        new("VarChar",    130, 255,        "'",   "'",  "max length",      true,  true,  true,  false, null, null, false, true,  false),
        new("Decimal",    131, 28,         null,  null, "precision,scale", true,  false, true,  false, 0,    28,   false, true,  true),
    ];

    private static MemoryRowSource BuildProviderTypes()
    {
        var rows = new List<MemoryCell[]>(ProviderTypeSpecs.Length);
        foreach (ProviderTypeRowSpec s in ProviderTypeSpecs)
        {
            rows.Add(
            [
                CellText(s.TypeName),
                CellInt32(s.DataType),
                CellDouble(s.ColumnSize),
                CellText(s.LiteralPrefix),
                CellText(s.LiteralSuffix),
                CellText(s.CreateParams),
                CellBool(s.IsNullable),
                CellBool(false),
                CellDouble(4),
                CellBool(s.UnsignedAttribute),
                CellBool(s.FixedPrecScale),
                CellBool(s.AutoUniqueValue),
                CellNull(),
                s.MinScale is short minS ? CellInt16(minS) : CellNull(),
                s.MaxScale is short maxS ? CellInt16(maxS) : CellNull(),
                CellNull(),
                CellNull(),
                CellNull(),
                CellBool(s.IsLong),
                CellBool(s.BestMatch),
                CellBool(s.IsFixedLength),
            ]);
        }
        return MemoryRowSource.FromRows(ProviderTypesColumns, rows);
    }

    // -------------------------------------------------------------------------
    // 9. adSchemaDBInfoKeywords (30) — 1 column, 67 rows (r-oledb-odbc/schema-others #26-32)
    // -------------------------------------------------------------------------

    private static readonly AdoFieldDescriptor[] DbInfoKeywordsColumns =
    [
        ColVarChar("Keyword"),
    ];

    private static readonly string[] DbInfoKeywords =
    [
        "AdminDB", "Alphanumeric", "Autoincrement", "BAND", "Binary", "BNOT", "BOR", "BXOR",
        "Byte", "Comp", "Compression", "Container", "Counter", "CreateDB", "Currency", "Database",
        "DateTime", "Disallow", "ExclusiveConnect", "Float4", "Float8", "General", "Guid",
        "IEEEDouble", "IEEESingle", "Ignore", "Image", "Index", "Inheritable", "Integer1",
        "Integer2", "Integer4", "Logical", "Logical1", "Long", "LongBinary", "LongChar",
        "LongText", "Memo", "Money", "Note", "Number", "Object", "OLEObject", "OwnerAccess",
        "Pad", "Parameters", "Password", "Percent", "Pivot", "Proc", "SelectSchema",
        "SelectSecurity", "Short", "Single", "Space", "String", "Tableid", "Text", "Top",
        "Transform", "Uniqueidentifier", "UpdateIdentity", "UpdateOwner", "UpdateSecurity",
        "Varbinary", "YesNo",
    ];

    private static MemoryRowSource BuildDbInfoKeywords()
    {
        var rows = new List<MemoryCell[]>(DbInfoKeywords.Length);
        foreach (string kw in DbInfoKeywords)
        {
            rows.Add([CellText(kw)]);
        }
        return MemoryRowSource.FromRows(DbInfoKeywordsColumns, rows);
    }

    // -------------------------------------------------------------------------
    // 10. adSchemaDBInfoLiterals (31) — 7 columns, 16 rows (r-oledb-odbc/schema-others #18-24)
    // -------------------------------------------------------------------------

    private static readonly AdoFieldDescriptor[] DbInfoLiteralsColumns =
    [
        ColWStr("LiteralName"),
        ColWStr("LiteralValue"),
        ColWStr("InvalidChars"),
        ColWStr("InvalidStartingChars"),
        ColUInt("Literal"),
        ColBool("Supported"),
        ColUInt("Maxlen"),
    ];

    private sealed record DbInfoLiteralSpec(
        string Name,
        string Value,
        string InvalidChars,
        string InvalidStartingChars,
        uint Literal,
        uint Maxlen);

    private static readonly DbInfoLiteralSpec[] DbInfoLiteralSpecs =
    [
        new("BINARY_LITERAL",           "",  "",      " ", 1,  255),
        new("CHAR_LITERAL",             "",  ".!`[]", " ", 4,  255),
        new("COLUMN_ALIAS",             "",  ".!`[]", " ", 5,  64),
        new("COLUMN_NAME",              "",  ".!`[]", " ", 6,  64),
        new("ESCAPE_PERCENT",           "[", "",      "",  9,  3),
        new("ESCAPE_UNDERSCORE",        "[", "",      "",  10, 3),
        new("ESCAPE_PERCENT_SUFFIX",    "]", "",      "",  29, 3),
        new("ESCAPE_UNDERSCORE_SUFFIX", "]", "",      "",  30, 3),
        new("INDEX_NAME",               "",  ".!`[]", " ", 11, 64),
        new("LIKE_PERCENT",             "%", "",      "",  12, 3),
        new("LIKE_UNDERSCORE",          "_", "",      "",  13, 3),
        new("PROCEDURE_NAME",           "",  ".!`[]", " ", 14, 64),
        new("TABLE_NAME",               "",  ".!`[]", " ", 17, 64),
        new("TEXT_COMMAND",             "",  ".!`[]", "",  18, uint.MaxValue),
        new("QUOTE",                    "`", "",      "",  15, 3),
        new("QUOTE_SUFFIX",             "`", "",      "",  28, 3),
    ];

    private static MemoryRowSource BuildDbInfoLiterals()
    {
        var rows = new List<MemoryCell[]>(DbInfoLiteralSpecs.Length);
        foreach (DbInfoLiteralSpec s in DbInfoLiteralSpecs)
        {
            rows.Add(
            [
                CellText(s.Name),
                CellText(s.Value),
                CellText(s.InvalidChars),
                CellText(s.InvalidStartingChars),
                CellUInt32(s.Literal),
                CellBool(true),
                CellUInt32(s.Maxlen),
            ]);
        }
        return MemoryRowSource.FromRows(DbInfoLiteralsColumns, rows);
    }

    // -------------------------------------------------------------------------
    // 11. adSchemaCheckConstraints (5) — 5 columns (evidence/r-q62-ready-gate/ado-async-and-open-schema-edges-accdb #67..78)
    // -------------------------------------------------------------------------

    private static readonly AdoFieldDescriptor[] CheckConstraintsColumns =
    [
        ColWStr("CONSTRAINT_CATALOG"),
        ColWStr("CONSTRAINT_SCHEMA"),
        ColWStr("CONSTRAINT_NAME"),
        ColWStr("CHECK_CLAUSE"),
        ColWStr("DESCRIPTION"),
    ];

    private static bool TryReadAdmittedCheckConstraints(
        AdoOpenSession session,
        out IReadOnlyList<CheckConstraintCatalogEntry>? checks,
        out Failure? refusal)
    {
        refusal = null;
        checks = session.CheckConstraints(out string? checkFailure);
        if (checks is null)
        {
            refusal = Failure.NotModelled(
                "NotModelled.AdoOpenSchemaCheckConstraints",
                checkFailure ?? "MSysObjects CHECK constraints could not be read");
            return false;
        }
        foreach (CheckConstraintCatalogEntry check in checks)
        {
            if (check.NotAdmitted is not null)
            {
                refusal = Failure.NotModelled(
                    "NotModelled.AdoOpenSchemaCheckConstraints",
                    check.NotAdmitted);
                return false;
            }
        }
        return true;
    }

    private static bool IsSupportedSchemaRelationship(Relationship rel, string schemaName, out Failure? refusal)
    {
        if ((rel.Attributes & (2 | 256 | 4096 | 0x2000)) != 0)
        {
            refusal = Failure.NotModelled(
                "NotModelled.AdoOpenSchemaForeignKeyAttributes",
                $"{schemaName} for relationship '{rel.Name}' with attributes 0x{rel.Attributes:X} is not recorded");
            return false;
        }
        refusal = null;
        return true;
    }

    private static MemoryRowSource? BuildCheckConstraints(AdoOpenSession session, out Failure? refusal)
    {
        if (!TryReadAdmittedCheckConstraints(session, out IReadOnlyList<CheckConstraintCatalogEntry>? checks, out refusal))
        {
            return null;
        }
        var sorted = new List<CheckConstraintCatalogEntry>(checks!);
        sorted.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));

        var rows = new List<MemoryCell[]>(sorted.Count);
        foreach (CheckConstraintCatalogEntry c in sorted)
        {
            rows.Add(
            [
                CellNull(),
                CellNull(),
                CellText(c.Name),
                CellText(c.Expression),
                CellNull(),
            ]);
        }
        return MemoryRowSource.FromRows(CheckConstraintsColumns, rows);
    }

    private readonly record struct ConstraintColumnUsageItem(
        string TableName,
        string ColumnName,
        string ConstraintName,
        int Ordinal);

    private static bool TryCollectTableConstraintIndexes(
        AdoOpenSession session,
        string schemaName,
        out List<(string TableName, string ConstraintName, string ConstraintType, TableDefinition Def, PhysicalIndex Phys)> results,
        out Failure? refusal)
    {
        refusal = null;
        results = [];
        IndexDescriptorRules ixRules = session.Format.IndexDescriptor;
        foreach (CatalogEntry entry in GetUserTables(session))
        {
            if (session.Definition(entry, out string? defErr) is not { } def)
            {
                refusal = Failure.NotModelled(
                    "NotModelled.AdoOpenSchemaTableConstraints",
                    defErr ?? $"{schemaName} could not read definition for '{entry.Name}'");
                return false;
            }
            var physByNum = def.PhysicalIndexes.ToDictionary(static p => p.Number);
            foreach (LogicalIndex logical in def.LogicalIndexes)
            {
                if (logical.Name.StartsWith('.'))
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
                if (logical.IndexType == ixRules.PrimaryKeyType)
                {
                    results.Add((entry.Name, logical.Name, "PRIMARY KEY", def, phys));
                }
                else if (logical.IndexType != ixRules.ForeignKeyType && phys.Unique(ixRules))
                {
                    results.Add((entry.Name, logical.Name, "UNIQUE", def, phys));
                }
            }
        }
        return true;
    }

    private static bool TryCollectConstraintColumnUsages(
        AdoOpenSession session,
        string schemaName,
        out List<ConstraintColumnUsageItem> items,
        out Failure? refusal)
    {
        refusal = null;
        items = [];

        if (!TryCollectTableConstraintIndexes(session, schemaName, out var constraintIndexes, out refusal))
        {
            return false;
        }
        foreach ((string tableName, string constraintName, _, TableDefinition def, PhysicalIndex phys) in constraintIndexes)
        {
            var colByPhys = def.Columns.ToDictionary(static c => c.PhysicalNumber);
            for (int k = 0; k < phys.Columns.Count; k++)
            {
                string colName = colByPhys.TryGetValue(phys.Columns[k].PhysicalNumber, out ColumnDescriptor? cd) ? cd.Name : "";
                items.Add(new ConstraintColumnUsageItem(tableName, colName, constraintName, k + 1));
            }
        }

        if (session.Relationships(out string? relErr) is not { } rels)
        {
            refusal = Failure.NotModelled(
                "NotModelled.AdoOpenSchemaRelationships",
                relErr ?? $"{schemaName}: MSysRelationships could not be read");
            return false;
        }
        foreach (Relationship rel in rels)
        {
            if (!IsSupportedSchemaRelationship(rel, schemaName, out refusal))
            {
                return false;
            }
            for (int k = 0; k < rel.Columns.Count; k++)
            {
                items.Add(new ConstraintColumnUsageItem(rel.ForeignTable, rel.Columns[k].Foreign, rel.Name, k + 1));
            }
        }

        return true;
    }

    // -------------------------------------------------------------------------
    // 12. adSchemaConstraintColumnUsage (6) — 9 columns (evidence/r-q62-ready-gate/ado-async-and-open-schema-edges-accdb #79..87)
    // -------------------------------------------------------------------------

    private static readonly AdoFieldDescriptor[] ConstraintColumnUsageColumns =
    [
        ColWStr("TABLE_CATALOG"),
        ColWStr("TABLE_SCHEMA"),
        ColWStr("TABLE_NAME"),
        ColWStr("COLUMN_NAME"),
        ColGuid("COLUMN_GUID"),
        ColUInt("COLUMN_PROPID"),
        ColWStr("CONSTRAINT_CATALOG"),
        ColWStr("CONSTRAINT_SCHEMA"),
        ColWStr("CONSTRAINT_NAME"),
    ];

    private static MemoryRowSource? BuildConstraintColumnUsage(AdoOpenSession session, out Failure? refusal)
    {
        if (!TryCollectConstraintColumnUsages(session, "adSchemaConstraintColumnUsage", out List<ConstraintColumnUsageItem> items, out refusal))
        {
            return null;
        }
        items.Sort((a, b) =>
        {
            int cmp = StringComparer.OrdinalIgnoreCase.Compare(a.TableName, b.TableName);
            if (cmp != 0) return cmp;
            cmp = StringComparer.OrdinalIgnoreCase.Compare(a.ColumnName, b.ColumnName);
            if (cmp != 0) return cmp;
            cmp = StringComparer.OrdinalIgnoreCase.Compare(a.ConstraintName, b.ConstraintName);
            return cmp != 0 ? cmp : a.Ordinal.CompareTo(b.Ordinal);
        });

        var rows = new List<MemoryCell[]>(items.Count);
        foreach (ConstraintColumnUsageItem item in items)
        {
            rows.Add(
            [
                CellNull(),
                CellNull(),
                CellText(item.TableName),
                CellText(item.ColumnName),
                CellNull(),
                CellNull(),
                CellNull(),
                CellNull(),
                CellText(item.ConstraintName),
            ]);
        }
        return MemoryRowSource.FromRows(ConstraintColumnUsageColumns, rows);
    }

    // -------------------------------------------------------------------------
    // 13. adSchemaKeyColumnUsage (8) — 10 columns (evidence/r-q62-ready-gate/ado-async-and-open-schema-edges-accdb #88..96)
    // -------------------------------------------------------------------------

    private static readonly AdoFieldDescriptor[] KeyColumnUsageColumns =
    [
        ColWStr("CONSTRAINT_CATALOG"),
        ColWStr("CONSTRAINT_SCHEMA"),
        ColWStr("CONSTRAINT_NAME"),
        ColWStr("TABLE_CATALOG"),
        ColWStr("TABLE_SCHEMA"),
        ColWStr("TABLE_NAME"),
        ColWStr("COLUMN_NAME"),
        ColGuid("COLUMN_GUID"),
        ColUInt("COLUMN_PROPID"),
        ColUInt("ORDINAL_POSITION"),
    ];

    private static MemoryRowSource? BuildKeyColumnUsage(AdoOpenSession session, out Failure? refusal)
    {
        if (!TryCollectConstraintColumnUsages(session, "adSchemaKeyColumnUsage", out List<ConstraintColumnUsageItem> items, out refusal))
        {
            return null;
        }
        items.Sort((a, b) =>
        {
            int cmp = StringComparer.OrdinalIgnoreCase.Compare(a.ConstraintName, b.ConstraintName);
            if (cmp != 0) return cmp;
            cmp = StringComparer.OrdinalIgnoreCase.Compare(a.TableName, b.TableName);
            if (cmp != 0) return cmp;
            cmp = a.Ordinal.CompareTo(b.Ordinal);
            return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.ColumnName, b.ColumnName);
        });

        var rows = new List<MemoryCell[]>(items.Count);
        foreach (ConstraintColumnUsageItem item in items)
        {
            rows.Add(
            [
                CellNull(),
                CellNull(),
                CellText(item.ConstraintName),
                CellNull(),
                CellNull(),
                CellText(item.TableName),
                CellText(item.ColumnName),
                CellNull(),
                CellNull(),
                CellDouble(item.Ordinal),
            ]);
        }
        return MemoryRowSource.FromRows(KeyColumnUsageColumns, rows);
    }

    // -------------------------------------------------------------------------
    // 14. adSchemaReferentialConstraints (9) — 10 columns (evidence/r-q62-ready-gate/ado-async-and-open-schema-edges-accdb #97..105)
    // -------------------------------------------------------------------------

    private static readonly AdoFieldDescriptor[] ReferentialConstraintsColumns =
    [
        ColWStr("CONSTRAINT_CATALOG"),
        ColWStr("CONSTRAINT_SCHEMA"),
        ColWStr("CONSTRAINT_NAME"),
        ColWStr("UNIQUE_CONSTRAINT_CATALOG"),
        ColWStr("UNIQUE_CONSTRAINT_SCHEMA"),
        ColWStr("UNIQUE_CONSTRAINT_NAME"),
        ColWStr("MATCH_OPTION"),
        ColWStr("UPDATE_RULE"),
        ColWStr("DELETE_RULE"),
        ColWStr("DESCRIPTION"),
    ];

    private static MemoryRowSource? BuildReferentialConstraints(AdoOpenSession session, out Failure? refusal)
    {
        refusal = null;
        using var builder = new SchemaRowsetBuilder();
        var items = new List<(string Name, MemoryCell[] Row)>();
        if (session.Relationships(out string? relErr) is not { } rels)
        {
            refusal = Failure.NotModelled(
                "NotModelled.AdoOpenSchemaReferentialConstraints",
                relErr ?? "adSchemaReferentialConstraints: MSysRelationships could not be read");
            return null;
        }
        foreach (Relationship rel in rels)
        {
            if (!IsSupportedSchemaRelationship(rel, "adSchemaReferentialConstraints", out refusal))
            {
                return null;
            }
            items.Add((rel.Name, builder.Track(
            [
                CellNull(),
                CellNull(),
                CellText(rel.Name),
                CellNull(),
                CellNull(),
                CellText(rel.Name),
                CellText("FULL"),
                CellText("NO ACTION"),
                CellText("NO ACTION"),
                CellNull(),
            ])));
        }
        items.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        var rows = new List<MemoryCell[]>(items.Count);
        foreach (var item in items)
        {
            rows.Add(item.Row);
        }
        return builder.Commit(ReferentialConstraintsColumns, rows);
    }

    // -------------------------------------------------------------------------
    // 15. adSchemaTableConstraints (10) — 10 columns (evidence/r-q62-ready-gate/ado-async-and-open-schema-edges-accdb #106..114)
    // -------------------------------------------------------------------------

    private static readonly AdoFieldDescriptor[] TableConstraintsColumns =
    [
        ColWStr("CONSTRAINT_CATALOG"),
        ColWStr("CONSTRAINT_SCHEMA"),
        ColWStr("CONSTRAINT_NAME"),
        ColWStr("TABLE_CATALOG"),
        ColWStr("TABLE_SCHEMA"),
        ColWStr("TABLE_NAME"),
        ColWStr("CONSTRAINT_TYPE"),
        ColBool("IS_DEFERRABLE"),
        ColBool("INITIALLY_DEFERRED"),
        ColWStr("DESCRIPTION"),
    ];

    private static MemoryRowSource? BuildTableConstraints(AdoOpenSession session, out Failure? refusal)
    {
        if (!TryReadAdmittedCheckConstraints(session, out IReadOnlyList<CheckConstraintCatalogEntry>? checks, out refusal))
        {
            return null;
        }
        var items = new List<(string ConstraintName, string TableName, string ConstraintType)>();
        foreach (CheckConstraintCatalogEntry check in checks!)
        {
            // ACE emits literal trailing NUL on CHECK rows (b4f49df021.a1 call 112[0]: "CHECK\u0000").
            items.Add((check.Name, check.TableName, "CHECK\0"));
        }

        if (session.Relationships(out string? relErr) is not { } rels)
        {
            refusal = Failure.NotModelled(
                "NotModelled.AdoOpenSchemaTableConstraints",
                relErr ?? "adSchemaTableConstraints: MSysRelationships could not be read");
            return null;
        }
        foreach (Relationship rel in rels)
        {
            if (!IsSupportedSchemaRelationship(rel, "adSchemaTableConstraints", out refusal))
            {
                return null;
            }
            items.Add((rel.Name, rel.ForeignTable, "FOREIGN KEY"));
        }

        if (!TryCollectTableConstraintIndexes(session, "adSchemaTableConstraints", out var constraintIndexes, out refusal))
        {
            return null;
        }
        foreach ((string tableName, string constraintName, string constraintType, _, _) in constraintIndexes)
        {
            items.Add((constraintName, tableName, constraintType));
        }

        items.Sort((a, b) =>
        {
            int cmp = StringComparer.OrdinalIgnoreCase.Compare(a.ConstraintName, b.ConstraintName);
            if (cmp != 0) return cmp;
            cmp = StringComparer.OrdinalIgnoreCase.Compare(a.TableName, b.TableName);
            return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.ConstraintType, b.ConstraintType);
        });

        var rows = new List<MemoryCell[]>(items.Count);
        foreach (var item in items)
        {
            rows.Add(
            [
                CellNull(),
                CellNull(),
                CellText(item.ConstraintName),
                CellNull(),
                CellNull(),
                CellText(item.TableName),
                CellText(item.ConstraintType),
                CellBool(false),
                CellBool(false),
                CellNull(),
            ]);
        }
        return MemoryRowSource.FromRows(TableConstraintsColumns, rows);
    }

    // -------------------------------------------------------------------------
    // 16. adSchemaTablesInfo (19) — 4 columns (evidence/r-q62-ready-gate/ado-async-and-open-schema-edges-accdb #115..123)
    // -------------------------------------------------------------------------

    private static readonly AdoFieldDescriptor[] TablesInfoColumns =
    [
        ColWStr("TABLE_CATALOG"),
        ColWStr("TABLE_SCHEMA"),
        ColWStr("TABLE_NAME"),
        ColUBig("CARDINALITY"),
    ];

    private static MemoryRowSource? BuildTablesInfo(AdoOpenSession session, out Failure? refusal)
    {
        refusal = null;
        var entries = new List<(string Name, uint RowCount)>();
        if (session.Catalog.TablesContainer is int container)
        {
            foreach (CatalogEntry entry in session.Catalog.Entries)
            {
                if (entry.ParentId != container)
                {
                    continue;
                }
                if (entry.Type == session.Format.Catalog.LocalTableType)
                {
                    if ((entry.Flags & 0x00030000) == 0x00030000)
                    {
                        continue;
                    }
                    if (session.Definition(entry, out string? defErr) is not { } def)
                    {
                        refusal = Failure.NotModelled(
                            "NotModelled.AdoOpenSchemaTablesInfo",
                            defErr ?? $"adSchemaTablesInfo could not read definition for '{entry.Name}'");
                        return null;
                    }
                    entries.Add((entry.Name, def.RowCount));
                }
                else if (entry.Type is 4 or 6)
                {
                    refusal = Failure.NotModelled(
                        "NotModelled.AdoOpenSchemaLinkedTablesInfo",
                        $"adSchemaTablesInfo for linked table '{entry.Name}' (Type={entry.Type}) is not recorded");
                    return null;
                }
            }
        }

        entries.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        var rows = new List<MemoryCell[]>(entries.Count);
        foreach ((string name, uint rowCount) in entries)
        {
            rows.Add(
            [
                CellNull(),
                CellNull(),
                CellText(name),
                CellDecimalUInt(rowCount),
            ]);
        }
        return MemoryRowSource.FromRows(TablesInfoColumns, rows);
    }

    private static ColumnDescriptor? ResolveViewColumnDescriptor(AdoOpenSession session, ResultColumn rc)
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
            && session.SqlWithViews.Table(rc.SourceTable) is { } baseTable)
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
