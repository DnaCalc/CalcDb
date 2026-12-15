using CalcDb.Catalog;
using CalcDb.Com.Com;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;

namespace CalcDb.Com.OleDb;

/// <summary>
/// <c>IDBSchemaRowset</c> implementation over shared <c>CalcDb.Catalog</c> metadata
/// (W-L5/commands-updates-consumers <c>wqqp</c>; <c>T-PLAT-51</c> / <c>OLE-MANAGED</c>; II-14 §§27, 30).
/// Supports <c>DBSCHEMA_TABLES</c>, <c>DBSCHEMA_COLUMNS</c>, <c>DBSCHEMA_INDEXES</c>, and
/// <c>DBSCHEMA_PRIMARY_KEYS</c>, and honestly refuses unmodelled schema GUIDs with
/// <see cref="OleDbHResults.DB_E_NOTSUPPORTED"/> (<c>NotModelled.OleDbSchemaGuid</c>).
/// </summary>
internal static unsafe class OleDbSchemaRowsets
{
    private static readonly (Guid SchemaGuid, uint RestrictionSupport)[] SupportedSchemas =
    [
        (OleDbSchemaGuids.Tables, 0x0Fu),       // TABLE_CATALOG, TABLE_SCHEMA, TABLE_NAME, TABLE_TYPE
        (OleDbSchemaGuids.Columns, 0x0Fu),      // TABLE_CATALOG, TABLE_SCHEMA, TABLE_NAME, COLUMN_NAME
        (OleDbSchemaGuids.Indexes, 0x1Fu),      // TABLE_CATALOG, TABLE_SCHEMA, INDEX_NAME, TYPE, TABLE_NAME
        (OleDbSchemaGuids.PrimaryKeys, 0x07u),  // TABLE_CATALOG, TABLE_SCHEMA, TABLE_NAME
    ];

    public static int GetSchemas(uint* pcSchemas, Guid** prgSchemas, uint** prgRestrictionSupport)
    {
        if (pcSchemas is null || prgSchemas is null)
        {
            return HResults.E_INVALIDARG;
        }
        *pcSchemas = 0;
        *prgSchemas = null;
        if (prgRestrictionSupport is not null)
        {
            *prgRestrictionSupport = null;
        }

        int count = SupportedSchemas.Length;
        Guid* guids = OleDbTaskMem.AllocZeroed<Guid>((nuint)count);
        if (guids is null)
        {
            return OleDbHResults.E_OUTOFMEMORY;
        }
        uint* masks = null;
        if (prgRestrictionSupport is not null)
        {
            masks = OleDbTaskMem.AllocZeroed<uint>((nuint)count);
            if (masks is null)
            {
                OleDbTaskMem.CoTaskMemFree(guids);
                return OleDbHResults.E_OUTOFMEMORY;
            }
        }

        for (int i = 0; i < count; i++)
        {
            guids[i] = SupportedSchemas[i].SchemaGuid;
            if (masks is not null)
            {
                masks[i] = SupportedSchemas[i].RestrictionSupport;
            }
        }

        *pcSchemas = (uint)count;
        *prgSchemas = guids;
        if (prgRestrictionSupport is not null)
        {
            *prgRestrictionSupport = masks;
        }
        return HResults.S_OK;
    }

    public static int GetRowset(
        OleDbSessionObject session,
        OleDbOpenDatabase db,
        nint outer,
        in Guid schemaGuid,
        uint restrictionCount,
        NativeVariant* restrictions,
        in Guid iid,
        uint propSetCount,
        DbPropSet* propSets,
        nint* rowsetOut,
        out string? refusalReason)
    {
        refusalReason = null;
        if (rowsetOut is not null)
        {
            *rowsetOut = 0;
        }
        if (restrictionCount > 0 && restrictions is null)
        {
            return HResults.E_INVALIDARG;
        }
        if (outer != 0 && iid != ComIids.IUnknown)
        {
            return OleDbHResults.DB_E_NOAGGREGATION;
        }

        bool isSupportedIid =
            iid == ComIids.IUnknown
            || iid == OleDbIids.IRowset
            || iid == OleDbIids.IRowsetInfo
            || iid == OleDbIids.IAccessor
            || iid == OleDbIids.IColumnsInfo
            || iid == OleDbIids.IRowsetLocate
            || iid == OleDbIids.IConvertType
            || iid == OleDbIids.ISupportErrorInfo;
        if (!isSupportedIid)
        {
            return HResults.E_NOINTERFACE;
        }

        int propHr = OleDbRowsetProperties.Negotiate(iid, propSetCount, propSets, out OleDbRowsetProperties effectiveProps, allowUpdates: false);
        if (propHr < 0)
        {
            return propHr;
        }
        if (iid == OleDbIids.IRowsetLocate && !effectiveProps.IRowsetLocate)
        {
            return HResults.E_NOINTERFACE;
        }

        OleDbColumnSchema[] columns;
        List<NativeValue[]> rows;
        if (schemaGuid == OleDbSchemaGuids.Tables)
        {
            (columns, rows) = BuildTablesSchema(db, restrictionCount, restrictions, effectiveProps.Bookmarks);
        }
        else if (schemaGuid == OleDbSchemaGuids.Columns)
        {
            (columns, rows) = BuildColumnsSchema(db, restrictionCount, restrictions, effectiveProps.Bookmarks);
        }
        else if (schemaGuid == OleDbSchemaGuids.Indexes)
        {
            (columns, rows) = BuildIndexesSchema(db, restrictionCount, restrictions, effectiveProps.Bookmarks);
        }
        else if (schemaGuid == OleDbSchemaGuids.PrimaryKeys)
        {
            (columns, rows) = BuildPrimaryKeysSchema(db, restrictionCount, restrictions, effectiveProps.Bookmarks);
        }
        else
        {
            refusalReason = $"NotModelled.OleDbSchemaGuid({schemaGuid:D})";
            OleDbErrorPublisher.PublishSingle(
                OleDbHResults.DB_E_NOTSUPPORTED,
                OleDbIids.IDBSchemaRowset,
                $"Schema rowset GUID {{{schemaGuid:D}}} is not supported ({refusalReason}).",
                clsid: session.DataSource.IdentityInfo.Clsid);
            return OleDbHResults.DB_E_NOTSUPPORTED;
        }

        if (rowsetOut is null)
        {
            return propHr;
        }

        int createHr = OleDbRowsetObject.CreateInMemory(session, columns, rows, effectiveProps, outer, iid, rowsetOut);
        return createHr < 0 ? createHr : propHr;
    }

    private static bool HasNonNullRestriction(uint count, NativeVariant* restrictions, int index)
    {
        if ((uint)index >= count || restrictions is null)
        {
            return false;
        }
        ushort vt = restrictions[index].Vt;
        return vt is not ((ushort)VarType.Empty or (ushort)VarType.Null);
    }

    private static bool TryReadRestrictionInt(uint count, NativeVariant* restrictions, int index, out int value)
    {
        value = 0;
        if ((uint)index >= count || restrictions is null)
        {
            return false;
        }
        ref NativeVariant v = ref restrictions[index];
        if (v.Vt is (ushort)VarType.Empty or (ushort)VarType.Null)
        {
            return false;
        }
        if (OleDbVariantHelper.TryGetI4(in v, out value))
        {
            return true;
        }
        if (OleDbVariantHelper.TryGetI2(in v, out short s))
        {
            value = s;
            return true;
        }
        if (v.Vt == (ushort)VarType.UI2)
        {
            value = unchecked((ushort)v.Int64);
            return true;
        }
        if (OleDbVariantHelper.TryGetBstr(in v, out string text) && int.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out value))
        {
            return true;
        }
        return false;
    }

    private static string? TryReadRestrictionString(uint count, NativeVariant* restrictions, int index)
    {
        if ((uint)index >= count || restrictions is null)
        {
            return null;
        }
        ref NativeVariant v = ref restrictions[index];
        if (v.Vt is (ushort)VarType.Empty or (ushort)VarType.Null)
        {
            return null;
        }
        if (OleDbVariantHelper.TryGetBstr(in v, out string s))
        {
            return s;
        }
        return null;
    }

    private static OleDbColumnSchema Col(ulong ordinal, string name, ushort dbType, ulong size, uint extraFlags = 0) =>
        new(
            Ordinal: ordinal,
            Name: name,
            DbType: dbType,
            ColumnSize: size,
            Precision: 0,
            Scale: 0,
            Flags: OleDbConstants.DBCOLUMNFLAGS_ISNULLABLE | OleDbConstants.DBCOLUMNFLAGS_MAYBENULL | extraFlags,
            SourceColumn: null);

    private static OleDbColumnSchema[] PrependBookmarkIfNeeded(bool includeBookmark, OleDbColumnSchema[] cols)
    {
        if (!includeBookmark)
        {
            return cols;
        }
        var withBm = new OleDbColumnSchema[cols.Length + 1];
        withBm[0] = new OleDbColumnSchema(
            Ordinal: 0,
            Name: string.Empty,
            DbType: OleDbConstants.DBTYPE_BYTES,
            ColumnSize: 8,
            Precision: 0,
            Scale: 0,
            Flags: OleDbConstants.DBCOLUMNFLAGS_ISBOOKMARK | OleDbConstants.DBCOLUMNFLAGS_ISFIXEDLENGTH,
            SourceColumn: null);
        cols.CopyTo(withBm, 1);
        return withBm;
    }

    private static NativeValue TextOrNull(string? s) =>
        s is null ? NativeValue.Null : new NativeValue(NativeKind.Text) { Text = s };

    private static NativeValue BoolVal(bool b) => new(NativeKind.Boolean) { Boolean = b };
    private static NativeValue I2Val(short n) => new(NativeKind.Integer) { Integer = n };
    private static NativeValue I4Val(int n) => new(NativeKind.Long) { Integer = n };
    private static NativeValue I8Val(long n) => new(NativeKind.BigInt) { Integer = n };
    private static NativeValue DateVal(ulong bits) => bits == 0 ? NativeValue.Null : new NativeValue(NativeKind.DateTime) { Bits = bits };

    private static (OleDbColumnSchema[], List<NativeValue[]>) BuildTablesSchema(
        OleDbOpenDatabase db,
        uint restrictionCount,
        NativeVariant* restrictions,
        bool includeBookmark)
    {
        OleDbColumnSchema[] schema = PrependBookmarkIfNeeded(includeBookmark,
        [
            Col(1, "TABLE_CATALOG", OleDbConstants.DBTYPE_WSTR, 255),
            Col(2, "TABLE_SCHEMA", OleDbConstants.DBTYPE_WSTR, 255),
            Col(3, "TABLE_NAME", OleDbConstants.DBTYPE_WSTR, 255),
            Col(4, "TABLE_TYPE", OleDbConstants.DBTYPE_WSTR, 64),
            Col(5, "TABLE_GUID", OleDbConstants.DBTYPE_GUID, 16, OleDbConstants.DBCOLUMNFLAGS_ISFIXEDLENGTH),
            Col(6, "DESCRIPTION", OleDbConstants.DBTYPE_WSTR, 255),
            Col(7, "TABLE_PROPID", OleDbConstants.DBTYPE_UI4, 4, OleDbConstants.DBCOLUMNFLAGS_ISFIXEDLENGTH),
            Col(8, "DATE_CREATED", OleDbConstants.DBTYPE_DATE, 8, OleDbConstants.DBCOLUMNFLAGS_ISFIXEDLENGTH),
            Col(9, "DATE_MODIFIED", OleDbConstants.DBTYPE_DATE, 8, OleDbConstants.DBCOLUMNFLAGS_ISFIXEDLENGTH),
        ]);

        // Jet/ACE TABLE_CATALOG and TABLE_SCHEMA are always NULL: any non-null restriction yields 0 rows.
        if (HasNonNullRestriction(restrictionCount, restrictions, 0) || HasNonNullRestriction(restrictionCount, restrictions, 1))
        {
            return (schema, []);
        }

        string? filterName = TryReadRestrictionString(restrictionCount, restrictions, 2);
        string? filterType = TryReadRestrictionString(restrictionCount, restrictions, 3);
        HashSet<string>? allowedTypes = null;
        if (!string.IsNullOrWhiteSpace(filterType))
        {
            allowedTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string part in filterType.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                allowedTypes.Add(part);
            }
        }

        var rows = new List<NativeValue[]>();
        foreach (CatalogEntry entry in db.Session.Catalog.LocalTables(db.Format).OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
        {
            bool isSys = (entry.Flags & unchecked((int)0x80000002)) != 0 || entry.Name.StartsWith("MSys", StringComparison.OrdinalIgnoreCase);
            string tableType = isSys ? "SYSTEM TABLE" : "TABLE";
            if (filterName is not null && !string.Equals(entry.Name, filterName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (allowedTypes is not null && !allowedTypes.Contains(tableType))
            {
                continue;
            }

            rows.Add(
            [
                NativeValue.Null,
                NativeValue.Null,
                TextOrNull(entry.Name),
                TextOrNull(tableType),
                NativeValue.Null,
                NativeValue.Null,
                NativeValue.Null,
                DateVal(entry.DateCreateBits ?? 0),
                DateVal(entry.DateUpdateBits ?? 0),
            ]);
        }

        // Also expose zero-parameter SELECT queries as VIEW rows (matching r-oledb-odbc/schema-tables).
        if (db.Session.Queries is { } queries)
        {
            foreach (SavedQuery q in queries.Queries.OrderBy(q => q.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (q.Family != QueryFamily.Select || q.Role(QueryAttributes.Parameter).Any())
                {
                    continue;
                }
                if (filterName is not null && !string.Equals(q.Name, filterName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (allowedTypes is not null && !allowedTypes.Contains("VIEW"))
                {
                    continue;
                }
                rows.Add(
                [
                    NativeValue.Null,
                    NativeValue.Null,
                    TextOrNull(q.Name),
                    TextOrNull("VIEW"),
                    NativeValue.Null,
                    NativeValue.Null,
                    NativeValue.Null,
                    NativeValue.Null,
                    NativeValue.Null,
                ]);
            }
        }

        return (schema, rows);
    }

    private static (OleDbColumnSchema[], List<NativeValue[]>) BuildColumnsSchema(
        OleDbOpenDatabase db,
        uint restrictionCount,
        NativeVariant* restrictions,
        bool includeBookmark)
    {
        OleDbColumnSchema[] schema = PrependBookmarkIfNeeded(includeBookmark,
        [
            Col(1, "TABLE_CATALOG", OleDbConstants.DBTYPE_WSTR, 255),
            Col(2, "TABLE_SCHEMA", OleDbConstants.DBTYPE_WSTR, 255),
            Col(3, "TABLE_NAME", OleDbConstants.DBTYPE_WSTR, 255),
            Col(4, "COLUMN_NAME", OleDbConstants.DBTYPE_WSTR, 255),
            Col(5, "COLUMN_GUID", OleDbConstants.DBTYPE_GUID, 16, OleDbConstants.DBCOLUMNFLAGS_ISFIXEDLENGTH),
            Col(6, "COLUMN_PROPID", OleDbConstants.DBTYPE_UI4, 4, OleDbConstants.DBCOLUMNFLAGS_ISFIXEDLENGTH),
            Col(7, "ORDINAL_POSITION", OleDbConstants.DBTYPE_UI4, 4, OleDbConstants.DBCOLUMNFLAGS_ISFIXEDLENGTH),
            Col(8, "COLUMN_HASDEFAULT", OleDbConstants.DBTYPE_BOOL, 2, OleDbConstants.DBCOLUMNFLAGS_ISFIXEDLENGTH),
            Col(9, "COLUMN_DEFAULT", OleDbConstants.DBTYPE_WSTR, 255),
            Col(10, "COLUMN_FLAGS", OleDbConstants.DBTYPE_UI4, 4, OleDbConstants.DBCOLUMNFLAGS_ISFIXEDLENGTH),
            Col(11, "IS_NULLABLE", OleDbConstants.DBTYPE_BOOL, 2, OleDbConstants.DBCOLUMNFLAGS_ISFIXEDLENGTH),
            Col(12, "DATA_TYPE", OleDbConstants.DBTYPE_UI2, 2, OleDbConstants.DBCOLUMNFLAGS_ISFIXEDLENGTH),
            Col(13, "TYPE_GUID", OleDbConstants.DBTYPE_GUID, 16, OleDbConstants.DBCOLUMNFLAGS_ISFIXEDLENGTH),
            Col(14, "CHARACTER_MAXIMUM_LENGTH", OleDbConstants.DBTYPE_UI4, 4, OleDbConstants.DBCOLUMNFLAGS_ISFIXEDLENGTH),
            Col(15, "CHARACTER_OCTET_LENGTH", OleDbConstants.DBTYPE_UI4, 4, OleDbConstants.DBCOLUMNFLAGS_ISFIXEDLENGTH),
            Col(16, "NUMERIC_PRECISION", OleDbConstants.DBTYPE_UI2, 2, OleDbConstants.DBCOLUMNFLAGS_ISFIXEDLENGTH),
            Col(17, "NUMERIC_SCALE", OleDbConstants.DBTYPE_I2, 2, OleDbConstants.DBCOLUMNFLAGS_ISFIXEDLENGTH),
            Col(18, "DATETIME_PRECISION", OleDbConstants.DBTYPE_UI4, 4, OleDbConstants.DBCOLUMNFLAGS_ISFIXEDLENGTH),
            Col(19, "DESCRIPTION", OleDbConstants.DBTYPE_WSTR, 255),
        ]);

        if (HasNonNullRestriction(restrictionCount, restrictions, 0) || HasNonNullRestriction(restrictionCount, restrictions, 1))
        {
            return (schema, []);
        }

        string? filterTable = TryReadRestrictionString(restrictionCount, restrictions, 2);
        string? filterCol = TryReadRestrictionString(restrictionCount, restrictions, 3);

        var rows = new List<NativeValue[]>();
        foreach (CatalogEntry entry in db.Session.Catalog.LocalTables(db.Format).OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (filterTable is not null && !string.Equals(entry.Name, filterTable, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (db.Session.Definition(entry, out _) is not { } table)
            {
                continue;
            }
            OleDbColumnSchema[] cols = OleDbColumnSchema.Build(table, includeBookmark: false, writable: !db.IsReadOnly);
            for (int i = 0; i < cols.Length; i++)
            {
                OleDbColumnSchema c = cols[i];
                if (filterCol is not null && !string.Equals(c.Name, filterCol, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                bool isCharOrBin = c.DbType is OleDbConstants.DBTYPE_WSTR or OleDbConstants.DBTYPE_STR or OleDbConstants.DBTYPE_BYTES;
                bool isNum = c.Precision > 0;
                bool isNullable = (c.Flags & OleDbConstants.DBCOLUMNFLAGS_ISNULLABLE) != 0;
                rows.Add(
                [
                    NativeValue.Null,
                    NativeValue.Null,
                    TextOrNull(entry.Name),
                    TextOrNull(c.Name),
                    NativeValue.Null,
                    NativeValue.Null,
                    I4Val((int)c.Ordinal),
                    BoolVal(false),
                    NativeValue.Null,
                    I4Val(unchecked((int)c.Flags)),
                    BoolVal(isNullable),
                    I2Val(unchecked((short)c.DbType)),
                    NativeValue.Null,
                    isCharOrBin ? I4Val((int)Math.Min(c.ColumnSize, int.MaxValue)) : NativeValue.Null,
                    isCharOrBin ? I4Val((int)Math.Min(c.DbType == OleDbConstants.DBTYPE_WSTR ? c.ColumnSize * 2 : c.ColumnSize, int.MaxValue)) : NativeValue.Null,
                    isNum ? I2Val(c.Precision) : NativeValue.Null,
                    isNum ? I2Val(c.Scale) : NativeValue.Null,
                    c.DbType == OleDbConstants.DBTYPE_DATE ? I4Val(0) : NativeValue.Null,
                    NativeValue.Null,
                ]);
            }
        }

        return (schema, rows);
    }

    private static (OleDbColumnSchema[], List<NativeValue[]>) BuildIndexesSchema(
        OleDbOpenDatabase db,
        uint restrictionCount,
        NativeVariant* restrictions,
        bool includeBookmark)
    {
        OleDbColumnSchema[] schema = PrependBookmarkIfNeeded(includeBookmark,
        [
            Col(1, "TABLE_CATALOG", OleDbConstants.DBTYPE_WSTR, 255),
            Col(2, "TABLE_SCHEMA", OleDbConstants.DBTYPE_WSTR, 255),
            Col(3, "TABLE_NAME", OleDbConstants.DBTYPE_WSTR, 255),
            Col(4, "INDEX_CATALOG", OleDbConstants.DBTYPE_WSTR, 255),
            Col(5, "INDEX_SCHEMA", OleDbConstants.DBTYPE_WSTR, 255),
            Col(6, "INDEX_NAME", OleDbConstants.DBTYPE_WSTR, 255),
            Col(7, "PRIMARY_KEY", OleDbConstants.DBTYPE_BOOL, 2, OleDbConstants.DBCOLUMNFLAGS_ISFIXEDLENGTH),
            Col(8, "UNIQUE", OleDbConstants.DBTYPE_BOOL, 2, OleDbConstants.DBCOLUMNFLAGS_ISFIXEDLENGTH),
            Col(9, "CLUSTERED", OleDbConstants.DBTYPE_BOOL, 2, OleDbConstants.DBCOLUMNFLAGS_ISFIXEDLENGTH),
            Col(10, "TYPE", OleDbConstants.DBTYPE_UI2, 2, OleDbConstants.DBCOLUMNFLAGS_ISFIXEDLENGTH),
            Col(11, "ORDINAL_POSITION", OleDbConstants.DBTYPE_UI4, 4, OleDbConstants.DBCOLUMNFLAGS_ISFIXEDLENGTH),
            Col(12, "COLUMN_NAME", OleDbConstants.DBTYPE_WSTR, 255),
            Col(13, "COLLATION", OleDbConstants.DBTYPE_I2, 2, OleDbConstants.DBCOLUMNFLAGS_ISFIXEDLENGTH),
            Col(14, "CARDINALITY", OleDbConstants.DBTYPE_UI8, 8, OleDbConstants.DBCOLUMNFLAGS_ISFIXEDLENGTH),
        ]);

        if (HasNonNullRestriction(restrictionCount, restrictions, 0) || HasNonNullRestriction(restrictionCount, restrictions, 1))
        {
            return (schema, []);
        }
        if (HasNonNullRestriction(restrictionCount, restrictions, 3))
        {
            // All Jet/ACE indexes are B-Tree (TYPE = 1 = DBPROPVAL_IT_BTREE).
            if (!TryReadRestrictionInt(restrictionCount, restrictions, 3, out int idxType) || idxType != 1)
            {
                return (schema, []);
            }
        }

        string? filterIndex = TryReadRestrictionString(restrictionCount, restrictions, 2);
        string? filterTable = TryReadRestrictionString(restrictionCount, restrictions, 4);

        var rows = new List<NativeValue[]>();
        foreach (CatalogEntry entry in db.Session.Catalog.LocalTables(db.Format).OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (filterTable is not null && !string.Equals(entry.Name, filterTable, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (db.Session.Definition(entry, out _) is not { } table)
            {
                continue;
            }
            foreach (LogicalIndex logical in table.LogicalIndexes)
            {
                if (filterIndex is not null && !string.Equals(logical.Name, filterIndex, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                PhysicalIndex? physical = table.PhysicalIndexes.FirstOrDefault(p => p.Number == logical.PhysicalNumber);
                if (physical is null)
                {
                    continue;
                }
                bool isPk = logical.IndexType == db.Format.IndexDescriptor.PrimaryKeyType;
                bool isUnique = isPk || physical.Unique(db.Format.IndexDescriptor);
                for (int c = 0; c < physical.Columns.Count; c++)
                {
                    IndexColumn ic = physical.Columns[c];
                    string colName = table.Columns.FirstOrDefault(col => col.PhysicalNumber == ic.PhysicalNumber)?.Name ?? string.Empty;
                    rows.Add(
                    [
                        NativeValue.Null,
                        NativeValue.Null,
                        TextOrNull(entry.Name),
                        NativeValue.Null,
                        NativeValue.Null,
                        TextOrNull(logical.Name),
                        BoolVal(isPk),
                        BoolVal(isUnique),
                        BoolVal(false),
                        I2Val(1), // DBPROPVAL_IT_BTREE
                        I4Val(c + 1),
                        TextOrNull(colName),
                        I2Val(ic.Ascending ? (short)1 : (short)2), // DB_COLLATION_ASC / DESC
                        I8Val(physical.UniqueEntryCount),
                    ]);
                }
            }
        }

        return (schema, rows);
    }

    private static (OleDbColumnSchema[], List<NativeValue[]>) BuildPrimaryKeysSchema(
        OleDbOpenDatabase db,
        uint restrictionCount,
        NativeVariant* restrictions,
        bool includeBookmark)
    {
        OleDbColumnSchema[] schema = PrependBookmarkIfNeeded(includeBookmark,
        [
            Col(1, "TABLE_CATALOG", OleDbConstants.DBTYPE_WSTR, 255),
            Col(2, "TABLE_SCHEMA", OleDbConstants.DBTYPE_WSTR, 255),
            Col(3, "TABLE_NAME", OleDbConstants.DBTYPE_WSTR, 255),
            Col(4, "COLUMN_NAME", OleDbConstants.DBTYPE_WSTR, 255),
            Col(5, "COLUMN_GUID", OleDbConstants.DBTYPE_GUID, 16, OleDbConstants.DBCOLUMNFLAGS_ISFIXEDLENGTH),
            Col(6, "COLUMN_PROPID", OleDbConstants.DBTYPE_UI4, 4, OleDbConstants.DBCOLUMNFLAGS_ISFIXEDLENGTH),
            Col(7, "ORDINAL", OleDbConstants.DBTYPE_UI4, 4, OleDbConstants.DBCOLUMNFLAGS_ISFIXEDLENGTH),
            Col(8, "PK_NAME", OleDbConstants.DBTYPE_WSTR, 255),
        ]);

        if (HasNonNullRestriction(restrictionCount, restrictions, 0) || HasNonNullRestriction(restrictionCount, restrictions, 1))
        {
            return (schema, []);
        }

        string? filterTable = TryReadRestrictionString(restrictionCount, restrictions, 2);

        var rows = new List<NativeValue[]>();
        foreach (CatalogEntry entry in db.Session.Catalog.LocalTables(db.Format).OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (filterTable is not null && !string.Equals(entry.Name, filterTable, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (db.Session.Definition(entry, out _) is not { } table)
            {
                continue;
            }
            foreach (LogicalIndex logical in table.LogicalIndexes)
            {
                if (logical.IndexType != db.Format.IndexDescriptor.PrimaryKeyType)
                {
                    continue;
                }
                PhysicalIndex? physical = table.PhysicalIndexes.FirstOrDefault(p => p.Number == logical.PhysicalNumber);
                if (physical is null)
                {
                    continue;
                }
                for (int c = 0; c < physical.Columns.Count; c++)
                {
                    IndexColumn ic = physical.Columns[c];
                    string colName = table.Columns.FirstOrDefault(col => col.PhysicalNumber == ic.PhysicalNumber)?.Name ?? string.Empty;
                    rows.Add(
                    [
                        NativeValue.Null,
                        NativeValue.Null,
                        TextOrNull(entry.Name),
                        TextOrNull(colName),
                        NativeValue.Null,
                        NativeValue.Null,
                        I4Val(c + 1),
                        TextOrNull(logical.Name),
                    ]);
                }
            }
        }

        return (schema, rows);
    }
}
