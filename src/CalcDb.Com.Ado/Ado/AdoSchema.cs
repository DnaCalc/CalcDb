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
/// evidence/r-oledb-odbc/schema-others, evidence/r-q-ado-misc/schema-ids-no-restrictions,
/// evidence/r-q107-ready-gate/ddl-fk-multi-unnamed-and-notnull-accdb-mdb,
/// evidence/r-q111-ready-gate/ado-openschema-extended-and-command-refresh-accdb-mdb).
/// </summary>
internal readonly record struct SchemaRestrictionValue(bool IsPresent, string? Text, int? Integer);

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
    /// Parse a <c>VT_ARRAY|VT_VARIANT</c> Restrictions argument for the 5 recorded schemas
    /// (<c>adSchemaTables(20)</c>, <c>adSchemaColumns(4)</c>, <c>adSchemaIndexes(12)</c>,
    /// <c>adSchemaForeignKeys(27)</c>, <c>adSchemaPrimaryKeys(28)</c>;
    /// evidence/r-ado-stream-record-adox/adox-live-append-and-openschema-restrictions-accdb 86a16034a8.a1 seq 244..2443).
    /// Returns <paramref name="unsupportedError"/> = true when ACE fails <c>0x800A0CB3</c> (too many restrictions
    /// or wrong element type); returns <paramref name="refusal"/> for unrecorded schemas.
    /// </summary>
    public static unsafe bool TryParseRestrictions(
        int schemaId,
        nint psa,
        out SchemaRestrictionValue[]? parsed,
        out bool unsupportedError,
        out Failure? refusal)
    {
        parsed = null;
        unsupportedError = false;
        refusal = null;
        int maxSlots = schemaId switch
        {
            AdSchemaTables => 4,
            AdSchemaColumns => 4,
            AdSchemaIndexes => 5,
            AdSchemaForeignKeys => 6,
            AdSchemaPrimaryKeys => 3,
            _ => -1,
        };
        if (maxSlots < 0)
        {
            refusal = Failure.NotModelled(
                "NotModelled.AdoOpenSchemaRestrictions",
                $"Connection.OpenSchema({schemaId}) with a VT_ARRAY|VT_VARIANT Restrictions argument is not recorded");
            return false;
        }
        if (psa == 0)
        {
            return true;
        }
        (int Lower, int Count)[] shape = SafeArrays.Shape(psa);
        if (shape.Length != 1 || shape[0].Count > maxSlots)
        {
            // 86a16034a8.a1 seq 2412: 5 elements for adSchemaTables (max 4) -> 0x800A0CB3.
            unsupportedError = true;
            return false;
        }
        int lower = shape[0].Lower;
        int count = shape[0].Count;
        if (count == 0)
        {
            return true;
        }
        var slots = new SchemaRestrictionValue[maxSlots];
        bool anyPresent = false;
        for (int i = 0; i < count; i++)
        {
            NativeVariant elem = ByRefValues.Dereference((NativeVariant*)SafeArrays.ElementPointer(psa, lower + i));
            if (elem.Type is VarType.Empty or VarType.Null || TypedCall.IsMissing(&elem))
            {
                continue;
            }
            if (schemaId == AdSchemaIndexes && i == 3)
            {
                // evidence/r-ado-stream-record-adox/adox-live-append-and-openschema-restrictions-accdb (86a16034a8.a1
                // seq 1404, 1758) passes VT_EMPTY in adSchemaIndexes slot 3 (TYPE); non-empty TYPE is not recorded.
                refusal = Failure.NotModelled(
                    "NotModelled.AdoOpenSchemaRestrictions",
                    "Connection.OpenSchema(adSchemaIndexes) with a non-empty TYPE restriction (slot 3) is not recorded");
                return false;
            }
            bool isCatalogOrSchemaSlot = i is 0 or 1 || (schemaId == AdSchemaForeignKeys && i is 3 or 4);
            if (isCatalogOrSchemaSlot)
            {
                // 86a16034a8.a1 passes VT_EMPTY in all catalog/schema slots; non-empty values are not recorded.
                refusal = Failure.NotModelled(
                    "NotModelled.AdoOpenSchemaRestrictions",
                    $"Connection.OpenSchema({schemaId}) with a non-empty catalog/schema restriction (slot {i}) is not recorded");
                return false;
            }
            if (elem.Type == VarType.Bstr)
            {
                string text = elem.Pointer == 0 ? "" : Bstrs.Chars(elem.Pointer).ToString();
                slots[i] = new SchemaRestrictionValue(true, text, null);
                anyPresent = true;
                continue;
            }
            // 86a16034a8.a1 seq 2426: integer 999 in TABLE_NAME slot -> 0x800A0CB3.
            unsupportedError = true;
            return false;
        }
        parsed = anyPresent ? slots : null;
        return true;
    }

    private static bool MatchesNullSlot(SchemaRestrictionValue[]? r, int slot) =>
        r is null || slot >= r.Length || !r[slot].IsPresent;

    private static bool MatchesTextSlot(SchemaRestrictionValue[]? r, int slot, string? actual) =>
        r is null || slot >= r.Length || !r[slot].IsPresent
            || (actual is not null && string.Equals(actual, r[slot].Text, StringComparison.OrdinalIgnoreCase));

    private static bool MatchesIntSlot(SchemaRestrictionValue[]? r, int slot, int actual) =>
        r is null || slot >= r.Length || !r[slot].IsPresent || r[slot].Integer == actual;

    /// <summary>
    /// Build a materialized <see cref="MemoryRowSource"/> for one of the implemented schema rowsets,
    /// or return null with a named refusal for unrecorded catalog shapes inside the implemented schemas.
    /// </summary>
    public static MemoryRowSource? TryBuild(AdoOpenSession session, int schemaId, out Failure? refusal, SchemaRestrictionValue[]? restrictions = null)
    {
        refusal = null;
        return schemaId switch
        {
            AdSchemaColumns => BuildColumns(session, restrictions, out refusal),
            AdSchemaCheckConstraints => BuildCheckConstraints(session, out refusal),
            AdSchemaConstraintColumnUsage => BuildConstraintColumnUsage(session, out refusal),
            AdSchemaKeyColumnUsage => BuildKeyColumnUsage(session, out refusal),
            AdSchemaReferentialConstraints => BuildReferentialConstraints(session, out refusal),
            AdSchemaTableConstraints => BuildTableConstraints(session, out refusal),
            AdSchemaIndexes => BuildIndexes(session, restrictions, out refusal),
            AdSchemaProcedures => BuildProcedures(session, out refusal),
            AdSchemaTablesInfo => BuildTablesInfo(session, out refusal),
            AdSchemaTables => BuildTables(session, restrictions, out refusal),
            AdSchemaProviderTypes => BuildProviderTypes(),
            AdSchemaViews => BuildViews(session, out refusal),
            AdSchemaPrimaryKeys => BuildPrimaryKeys(session, restrictions, out refusal),
            AdSchemaForeignKeys => BuildForeignKeys(session, restrictions, out refusal),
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

    private static SchemaCatalogSource CreateCatalogSource(AdoOpenSession session) =>
        new()
        {
            Catalog = session.Catalog,
            Format = session.Format,
            Queries = session.Queries,
            ResolveDefinition = entry => (session.Definition(entry, out string? err), err),
            ResolveBlob = entry => session.Blob(entry, out _),
            FindSavedQuery = session.FindSavedQuery,
            SqlWithViews = session.SqlWithViews,
        };

    internal static string ClassifyLocalTableType(CatalogEntry entry) =>
        SchemaCatalogMetadata.ClassifyLocalTableType(entry);

    private static bool IsComplexBackingIndex(TableDefinition def, PhysicalIndex phys) =>
        SchemaCatalogMetadata.IsComplexBackingIndex(def, phys);

    private static bool IsSelectViewCandidate(SavedQuery query) =>
        SchemaCatalogMetadata.IsSelectViewCandidate(query);

    internal static bool IsZeroParamView(AdoOpenSession session, SavedQuery query) =>
        SchemaCatalogMetadata.IsZeroParamView(CreateCatalogSource(session), query);

    private static string? ReadObjectDescription(AdoOpenSession session, CatalogEntry entry) =>
        SchemaCatalogMetadata.ReadObjectDescription(CreateCatalogSource(session), entry);

    internal static (bool HasDefault, string? DefaultText, bool Required, string? Description) ReadColumnProps(
        PropertyBlob? blob,
        string columnName)
    {
        SchemaColumnProperties props = SchemaCatalogMetadata.ReadColumnProperties(blob, columnName);
        return (props.HasDefault, props.DefaultText, props.Required, props.Description);
    }

    private static List<CatalogEntry> GetUserTables(AdoOpenSession session) =>
        SchemaCatalogMetadata.GetUserTables(CreateCatalogSource(session));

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

    private static MemoryRowSource? BuildTables(AdoOpenSession session, SchemaRestrictionValue[]? restrictions, out Failure? refusal)
    {
        if (!SchemaCatalogMetadata.TryBuildTables(CreateCatalogSource(session), refuseOdbcLinkedTables: true, out List<SchemaTableEntry> entries, out refusal))
        {
            return null;
        }

        var rows = new List<MemoryCell[]>(entries.Count);
        if (MatchesNullSlot(restrictions, 0) && MatchesNullSlot(restrictions, 1))
        {
            foreach (SchemaTableEntry entry in entries)
            {
                if (!MatchesTextSlot(restrictions, 2, entry.Name) || !MatchesTextSlot(restrictions, 3, entry.TableType))
                {
                    continue;
                }
                rows.Add(
                [
                    CellNull(),
                    CellNull(),
                    CellText(entry.Name),
                    CellText(entry.TableType),
                    CellNull(),
                    CellText(entry.Description),
                    CellNull(),
                    CellDateBits(entry.DateCreateBits),
                    CellDateBits(entry.DateUpdateBits),
                ]);
            }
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

    private static MemoryRowSource? BuildColumns(AdoOpenSession session, SchemaRestrictionValue[]? restrictions, out Failure? refusal)
    {
        var options = new SchemaColumnsOptions(
            IncludeSystemTables: false,
            IncludeViews: true,
            StrictAdoRefusals: true);
        if (!SchemaCatalogMetadata.TryBuildColumns(CreateCatalogSource(session), options, out List<SchemaColumnEntry> entries, out refusal))
        {
            return null;
        }

        var rows = new List<MemoryCell[]>(entries.Count);
        if (MatchesNullSlot(restrictions, 0) && MatchesNullSlot(restrictions, 1))
        {
            foreach (SchemaColumnEntry c in entries)
            {
                if (!MatchesTextSlot(restrictions, 2, c.TableName) || !MatchesTextSlot(restrictions, 3, c.ColumnName))
                {
                    continue;
                }
                rows.Add(
                [
                    CellNull(),                                                                      // 0 TABLE_CATALOG
                    CellNull(),                                                                      // 1 TABLE_SCHEMA
                    CellText(c.TableName),                                                           // 2 TABLE_NAME
                    CellText(c.ColumnName),                                                          // 3 COLUMN_NAME
                    CellNull(),                                                                      // 4 COLUMN_GUID
                    CellNull(),                                                                      // 5 COLUMN_PROPID
                    CellDouble(c.OrdinalPosition),                                                   // 6 ORDINAL_POSITION (declared 19, runtime VT_R8)
                    CellBool(c.HasDefault),                                                          // 7 COLUMN_HASDEFAULT
                    CellText(c.DefaultText),                                                         // 8 COLUMN_DEFAULT
                    CellDouble(c.ColumnFlags),                                                       // 9 COLUMN_FLAGS (declared 19, runtime VT_R8)
                    CellBool(c.IsNullable),                                                          // 10 IS_NULLABLE
                    CellInt32(c.DataType),                                                           // 11 DATA_TYPE (declared 18, runtime VT_I4)
                    CellNull(),                                                                      // 12 TYPE_GUID
                    c.CharacterMaximumLength is ulong cm ? CellDouble(cm) : CellNull(),              // 13 CHARACTER_MAXIMUM_LENGTH (declared 19, runtime VT_R8)
                    c.CharacterOctetLength is ulong co ? CellDouble(co) : CellNull(),                // 14 CHARACTER_OCTET_LENGTH (declared 19, runtime VT_R8)
                    c.NumericPrecision is ushort np ? CellInt32(np) : CellNull(),                    // 15 NUMERIC_PRECISION (declared 18, runtime VT_I4)
                    c.NumericScale is short ns ? CellInt16(ns) : CellNull(),                         // 16 NUMERIC_SCALE (declared 2, runtime VT_I2)
                    c.DateTimePrecision is uint dp ? CellDouble(dp) : CellNull(),                    // 17 DATETIME_PRECISION (declared 19, runtime VT_R8)
                    CellNull(),                                                                      // 18 CHARACTER_SET_CATALOG
                    CellNull(),                                                                      // 19 CHARACTER_SET_SCHEMA
                    CellNull(),                                                                      // 20 CHARACTER_SET_NAME
                    CellNull(),                                                                      // 21 COLLATION_CATALOG
                    CellNull(),                                                                      // 22 COLLATION_SCHEMA
                    CellNull(),                                                                      // 23 COLLATION_NAME
                    CellNull(),                                                                      // 24 DOMAIN_CATALOG
                    CellNull(),                                                                      // 25 DOMAIN_SCHEMA
                    CellNull(),                                                                      // 26 DOMAIN_NAME
                    CellText(c.Description),                                                         // 27 DESCRIPTION
                ]);
            }
        }
        return MemoryRowSource.FromRows(ColumnsSchemaColumns, rows);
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

    private static MemoryRowSource? BuildIndexes(AdoOpenSession session, SchemaRestrictionValue[]? restrictions, out Failure? refusal)
    {
        if (!SchemaCatalogMetadata.TryBuildIndexes(CreateCatalogSource(session), strictAdoRefusals: true, out List<SchemaIndexEntry> entries, out refusal))
        {
            return null;
        }

        var rows = new List<MemoryCell[]>(entries.Count);
        if (MatchesNullSlot(restrictions, 0) && MatchesNullSlot(restrictions, 1))
        {
            foreach (SchemaIndexEntry ix in entries)
            {
                if (!MatchesTextSlot(restrictions, 2, ix.IndexName)
                    || !MatchesIntSlot(restrictions, 3, 1)
                    || !MatchesTextSlot(restrictions, 4, ix.TableName))
                {
                    continue;
                }
                rows.Add(
                [
                    CellNull(),                               // 0 TABLE_CATALOG
                    CellNull(),                               // 1 TABLE_SCHEMA
                    CellText(ix.TableName),                   // 2 TABLE_NAME
                    CellNull(),                               // 3 INDEX_CATALOG
                    CellNull(),                               // 4 INDEX_SCHEMA
                    CellText(ix.IndexName),                   // 5 INDEX_NAME
                    CellBool(ix.IsPrimaryKey),                // 6 PRIMARY_KEY
                    CellBool(ix.IsUnique),                    // 7 UNIQUE
                    CellBool(false),                          // 8 CLUSTERED
                    CellInt32(1),                             // 9 TYPE (DBPROPVAL_IT_BTREE, declared 18, runtime VT_I4)
                    CellInt32(100),                           // 10 FILL_FACTOR
                    CellInt32(4096),                          // 11 INITIAL_SIZE
                    CellInt32(ix.IsRequired ? 1 : 0),         // 12 NULLS (1=DISALLOW on PK/Required, 0=ALLOW)
                    CellBool(false),                          // 13 SORT_BOOKMARKS
                    CellBool(true),                           // 14 AUTO_UPDATE
                    CellInt32(4),                             // 15 NULL_COLLATION (DBPROPVAL_NC_LOW)
                    CellDouble(ix.OrdinalPosition),           // 16 ORDINAL_POSITION (declared 19, runtime VT_R8)
                    CellText(ix.ColumnName),                  // 17 COLUMN_NAME
                    CellNull(),                               // 18 COLUMN_GUID
                    CellNull(),                               // 19 COLUMN_PROPID
                    CellInt16(ix.Collation),                  // 20 COLLATION (1=ASC, 2=DESC)
                    CellDecimalUInt(ix.Cardinality),          // 21 CARDINALITY (declared 21, runtime VT_DECIMAL scale 0)
                    CellInt32(1),                             // 22 PAGES
                    CellNull(),                               // 23 FILTER_CONDITION
                    CellBool(true),                           // 24 INTEGRATED
                ]);
            }
        }
        return MemoryRowSource.FromRows(IndexesColumns, rows);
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

    private static MemoryRowSource? BuildPrimaryKeys(AdoOpenSession session, SchemaRestrictionValue[]? restrictions, out Failure? refusal)
    {
        if (!SchemaCatalogMetadata.TryBuildPrimaryKeys(CreateCatalogSource(session), strictAdoRefusals: true, out List<SchemaPrimaryKeyEntry> entries, out refusal))
        {
            return null;
        }

        var rows = new List<MemoryCell[]>(entries.Count);
        if (MatchesNullSlot(restrictions, 0) && MatchesNullSlot(restrictions, 1))
        {
            foreach (SchemaPrimaryKeyEntry pk in entries)
            {
                if (!MatchesTextSlot(restrictions, 2, pk.TableName))
                {
                    continue;
                }
                rows.Add(
                [
                    CellNull(),
                    CellNull(),
                    CellText(pk.TableName),
                    CellText(pk.ColumnName),
                    CellNull(),
                    CellNull(),
                    CellDouble(pk.Ordinal),
                    CellText(pk.PkName),
                ]);
            }
        }
        return MemoryRowSource.FromRows(PrimaryKeysColumns, rows);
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

    private static MemoryRowSource? BuildForeignKeys(AdoOpenSession session, SchemaRestrictionValue[]? restrictions, out Failure? refusal)
    {
        refusal = null;
        using var builder = new SchemaRowsetBuilder();
        var items = new List<(string FkName, int Ordinal, MemoryCell[] Row)>();
        if (session.Relationships(out string? relErr) is not { } rels)
        {
            refusal = Failure.NotModelled(
                "NotModelled.AdoOpenSchemaForeignKeys",
                relErr ?? "adSchemaForeignKeys: MSysRelationships could not be read");
            return null;
        }
        if (rels.Count > 0
            && MatchesNullSlot(restrictions, 0)
            && MatchesNullSlot(restrictions, 1)
            && MatchesNullSlot(restrictions, 3)
            && MatchesNullSlot(restrictions, 4))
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
                if (!IsSupportedSchemaRelationship(rel, "adSchemaForeignKeys", out refusal))
                {
                    return null;
                }
                if (!MatchesTextSlot(restrictions, 2, rel.Table) || !MatchesTextSlot(restrictions, 5, rel.ForeignTable))
                {
                    continue;
                }
                (string updateRule, string deleteRule) = ReferentialActionRules(rel.Attributes);
                string? pkName = parentDefs.TryGetValue(rel.Table, out TableDefinition? parentDef)
                    ? ResolveReferencedUniqueIndexName(parentDef, rel, ixRules)
                    : null;

                for (int k = 0; k < rel.Columns.Count; k++)
                {
                    RelationshipColumn col = rel.Columns[k];
                    int ord = k + 1;
                    items.Add((rel.Name, ord, builder.Track(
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

        // evidence/r-q107-ready-gate/ddl-fk-multi-unnamed-and-notnull-accdb-mdb (193db78bf7.a1 seq 107 ACCDB, seq 532 MDB):
        // ordered by (FK_NAME ASC, ORDINAL ASC) using OrdinalIgnoreCase (FK_CCA on C_Comb_Ado precedes FK_CCBA on
        // C_CasBoth_Ado, and unnamed Rel_* constraints sort by FK_NAME regardless of FK_TABLE_NAME; punctuation-initial
        // database-collation ordering has not been probed on adSchemaForeignKeys).
        items.Sort((a, b) =>
        {
            int cmp = StringComparer.OrdinalIgnoreCase.Compare(a.FkName, b.FkName);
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
        // Exact recorded rel.Attributes across relationship-backed ADO schema rowsets
        // (adSchemaConstraintColumnUsage(6), adSchemaKeyColumnUsage(8), adSchemaReferentialConstraints(9),
        // adSchemaTableConstraints(10), adSchemaForeignKeys(27)):
        // - 0 (plain enforced NO ACTION / NO ACTION; evidence/r-q54-excl-ddl-ix-cmd/ado-openschema-accdb,
        //   evidence/r-q54-excl-ddl-ix-cmd/ado-openschema-mdb, evidence/r-oledb-odbc/schema-keys-indexes,
        //   evidence/r-q62-ready-gate/ado-async-and-open-schema-edges-accdb b4f49df021.a1 calls 79-114,
        //   evidence/r-q107-ready-gate/ddl-fk-multi-unnamed-and-notnull-accdb-mdb 193db78bf7.a1)
        // - 4352 = 0x1100 = 256 | 4096 (dbRelationUpdateCascade | dbRelationDeleteCascade -> CASCADE / CASCADE;
        //   evidence/r-q107-ready-gate/ddl-fk-multi-unnamed-and-notnull-accdb-mdb 193db78bf7.a1 seq 107/532 for 27,
        //   evidence/r-q111-ready-gate/ado-openschema-extended-and-command-refresh-accdb-mdb 46c36f97ba.a1
        //   calls 43-74 ACCDB and calls 211-242 Jet 4 MDB for 9, 10, 8, 6).
        // Unrecorded masks (256 alone, 4096 alone, DontEnforce=2, Unique=1, DeleteSetNull=0x2000, and any other
        // attribute bits) stay refused by name until a retained ACE record probes them.
        if (rel.Attributes is not (0 or (256 | 4096)))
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
            (string updateRule, string deleteRule) = ReferentialActionRules(rel.Attributes);
            items.Add((rel.Name, builder.Track(
            [
                CellNull(),
                CellNull(),
                CellText(rel.Name),
                CellNull(),
                CellNull(),
                CellText(rel.Name),
                CellText("FULL"),
                CellText(updateRule),
                CellText(deleteRule),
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

    private static (string UpdateRule, string DeleteRule) ReferentialActionRules(int attributes) =>
        attributes == (256 | 4096) ? ("CASCADE", "CASCADE") : ("NO ACTION", "NO ACTION");

}
