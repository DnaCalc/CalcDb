using CalcDb.Catalog;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Sql;
using static CalcDb.Com.Odbc.OdbcAbiConstants;

namespace CalcDb.Com.Odbc;

/// <summary>
/// Implements all 7 ACE-supported Windows x64 ODBC 3.8 catalog functions directly over shared
/// <see cref="OdbcOpenDatabase"/> and <see cref="SchemaCatalogMetadata"/>
/// (<c>W-L6</c>, <c>P0.1</c>, <c>ODBC-CATALOG</c>; sealed evidence:
/// <c>evidence/r-odbc-1-dm/odbc-catalog-functions-accdb-mdb/r-odbc-1-dm.odbc-catalog-functions-accdb-mdb.af2561ccb8.a1.json</c>):
/// <list type="number">
/// <item><c>SQLTablesW</c></item>
/// <item><c>SQLColumnsW</c></item>
/// <item><c>SQLStatisticsW</c></item>
/// <item><c>SQLGetTypeInfoW</c></item>
/// <item><c>SQLSpecialColumnsW</c></item>
/// <item><c>SQLProceduresW</c></item>
/// <item><c>SQLProcedureColumnsW</c></item>
/// </list>
/// <c>SQLPrimaryKeysW</c> and <c>SQLForeignKeysW</c> stay intentionally unexported (matching <c>ACEODBC.DLL</c> / <c>IM001</c>).
/// </summary>
internal static unsafe class OdbcCatalog
{
    private readonly record struct AceTypeDescriptor(
        short DataType,
        string TypeName,
        int ColumnSize,
        int BufferLength,
        short? DecimalDigits,
        short? NumPrecRadix,
        short SqlDataType,
        short? SqlDateTimeSub,
        int? CharOctetLength,
        bool ForceNotNull);

    // -------------------------------------------------------------------------
    // 1. SQLTablesW
    // -------------------------------------------------------------------------

    private static readonly OdbcColumnMetadata[] TablesColumns =
    [
        CatWVarChar("TABLE_CAT", 255, SQL_NULLABLE),
        CatWVarChar("TABLE_SCHEM", 128, SQL_NULLABLE),
        CatWVarChar("TABLE_NAME", 128, SQL_NULLABLE),
        CatWVarChar("TABLE_TYPE", 128, SQL_NULLABLE),
        CatWVarChar("REMARKS", 254, SQL_NULLABLE),
    ];

    private static readonly OdbcColumnMetadata[] AllTypesEnumColumns =
    [
        CatWVarChar("TABLE_CAT", 128, SQL_NULLABLE),
        CatWVarChar("TABLE_SCHEM", 128, SQL_NULLABLE),
        CatWVarChar("TABLE_NAME", 128, SQL_NULLABLE),
        CatWVarChar("TABLE_TYPE", 128, SQL_NO_NULLS),
        CatWVarChar("REMARKS", 254, SQL_NULLABLE),
    ];

    private static readonly object?[][] AllTableTypeRows =
    [
        [null, null, null, "SYNONYM", null],
        [null, null, null, "SYSTEM TABLE", null],
        [null, null, null, "TABLE", null],
        [null, null, null, "VIEW", null],
    ];

    public static short TablesW(
        OdbcStatementHandle stmt,
        ushort* catalogName,
        short nameLength1,
        ushort* schemaName,
        short nameLength2,
        ushort* tableName,
        short nameLength3,
        ushort* tableType,
        short nameLength4)
    {
        if (!TryBeginCatalogCall(stmt, out OdbcOpenDatabase? db))
        {
            return SQL_ERROR;
        }

        if (!TryReadNullablePattern(catalogName, nameLength1, out string? catPat) ||
            !TryReadNullablePattern(schemaName, nameLength2, out string? schemPat) ||
            !TryReadNullablePattern(tableName, nameLength3, out string? tblPat) ||
            !TryReadNullablePattern(tableType, nameLength4, out string? typeList))
        {
            return stmt.Diagnostics.PostError("HY090", 0, "Invalid string or buffer length in SQLTablesW.");
        }

        // Special ODBC 3.8 enumeration forms:
        // (1) Table types: CatalogName="", SchemaName="", TableName="", TableType="%"
        if (catPat is "" && schemPat is "" && tblPat is "" && typeList is "%")
        {
            return OpenCatalogCursor(stmt, AllTypesEnumColumns, AllTableTypeRows);
        }

        // (2) All catalogs: CatalogName="%", SchemaName="", TableName=""
        if (catPat is "%" && schemPat is "" && tblPat is "")
        {
            return OpenCatalogCursor(stmt, TablesColumns, [[db!.FullPath, null, null, null, null]]);
        }

        // (3) All schemas: CatalogName="", SchemaName="%", TableName="" -> Access has no schemas (0 rows)
        if (catPat is "" && schemPat is "%" && tblPat is "")
        {
            return OpenCatalogCursor(stmt, TablesColumns, []);
        }

        if (!MatchesCatalogFilter(db!.FullPath, catPat, isPattern: true) ||
            !MatchesSchemaFilter(schemPat, isPattern: true))
        {
            return OpenCatalogCursor(stmt, TablesColumns, []);
        }

        HashSet<string>? allowedTypes = ParseTableTypeList(typeList);
        List<(string Name, string TableType)> collected = CollectTablesAndViews(db);

        List<object?[]> rows = new(collected.Count);
        foreach ((string name, string tType) in collected)
        {
            if (allowedTypes is not null && !allowedTypes.Contains(tType))
            {
                continue;
            }
            if (!string.IsNullOrEmpty(tblPat) && !MatchesOdbcPattern(name, tblPat))
            {
                continue;
            }
            rows.Add([db.FullPath, null, name, tType, null]);
        }

        return OpenCatalogCursor(stmt, TablesColumns, [.. rows]);
    }

    // -------------------------------------------------------------------------
    // 2. SQLColumnsW (19 columns matching ACEODBC.DLL)
    // -------------------------------------------------------------------------

    private static readonly OdbcColumnMetadata[] ColumnsMetadata =
    [
        CatWVarChar("TABLE_CAT", 255, SQL_NULLABLE),
        CatWVarChar("TABLE_SCHEM", 128, SQL_NULLABLE),
        CatWVarChar("TABLE_NAME", 128, SQL_NO_NULLS),
        CatWVarChar("COLUMN_NAME", 128, SQL_NO_NULLS),
        CatSmallInt("DATA_TYPE", SQL_NO_NULLS),
        CatWVarChar("TYPE_NAME", 64, SQL_NO_NULLS),
        CatInteger("COLUMN_SIZE", SQL_NULLABLE),
        CatInteger("BUFFER_LENGTH", SQL_NULLABLE),
        CatSmallInt("DECIMAL_DIGITS", SQL_NULLABLE),
        CatSmallInt("NUM_PREC_RADIX", SQL_NULLABLE),
        CatSmallInt("NULLABLE", SQL_NO_NULLS),
        CatWVarChar("REMARKS", 254, SQL_NULLABLE),
        CatWVarChar("COLUMN_DEF", 128, SQL_NULLABLE),
        CatSmallInt("SQL_DATA_TYPE", SQL_NO_NULLS),
        CatSmallInt("SQL_DATETIME_SUB", SQL_NULLABLE),
        CatInteger("CHAR_OCTET_LENGTH", SQL_NULLABLE),
        CatInteger("ORDINAL_POSITION", SQL_NO_NULLS),
        CatWVarChar("IS_NULLABLE", 128, SQL_NULLABLE),
        CatInteger("ORDINAL", SQL_NULLABLE),
    ];

    public static short ColumnsW(
        OdbcStatementHandle stmt,
        ushort* catalogName,
        short nameLength1,
        ushort* schemaName,
        short nameLength2,
        ushort* tableName,
        short nameLength3,
        ushort* columnName,
        short nameLength4)
    {
        if (!TryBeginCatalogCall(stmt, out OdbcOpenDatabase? db))
        {
            return SQL_ERROR;
        }

        if (!TryReadNullablePattern(catalogName, nameLength1, out string? catPat) ||
            !TryReadNullablePattern(schemaName, nameLength2, out string? schemPat) ||
            !TryReadNullablePattern(tableName, nameLength3, out string? tblPat) ||
            !TryReadNullablePattern(columnName, nameLength4, out string? colPat))
        {
            return stmt.Diagnostics.PostError("HY090", 0, "Invalid string or buffer length in SQLColumnsW.");
        }

        if (!MatchesCatalogFilter(db!.FullPath, catPat, isPattern: true) ||
            !MatchesSchemaFilter(schemPat, isPattern: true))
        {
            return OpenCatalogCursor(stmt, ColumnsMetadata, []);
        }

        List<(string TableName, int Ordinal, object?[] Row)> items = [];

        // Local tables (user & system tables, excluding MSysComplexType_* Flag 0x00030000).
        foreach (CatalogEntry entry in db.Catalog.LocalTables(db.Format))
        {
            if ((entry.Flags & 0x00030000) == 0x00030000)
            {
                continue;
            }
            if (!string.IsNullOrEmpty(tblPat) && !MatchesOdbcPattern(entry.Name, tblPat))
            {
                continue;
            }
            TableDefinition? def = db.Definition(entry, out _);
            if (def is null)
            {
                continue;
            }
            PropertyBlob? blob = db.Session.Blob(entry, out _);
            int ordinal = 0;
            for (int i = 0; i < def.Columns.Count; i++)
            {
                ColumnDescriptor col = def.Columns[i];
                if (SchemaCatalogMetadata.IsHiddenVersionHistoryColumn(col))
                {
                    continue;
                }
                ordinal++;
                if (!string.IsNullOrEmpty(colPat) && !MatchesOdbcPattern(col.Name, colPat))
                {
                    continue;
                }

                SchemaColumnProperties props = SchemaCatalogMetadata.ReadColumnProperties(blob, col.Name);
                AceTypeDescriptor desc = DescribeColumnDescriptor(col);
                bool isNullable = !desc.ForceNotNull && !col.IsAutoNumber && !props.Required;
                short nullableCode = isNullable ? SQL_NULLABLE : SQL_NO_NULLS;
                string isNullableText = isNullable ? "YES" : "NO";

                items.Add((entry.Name, ordinal,
                [
                    db.FullPath,
                    null,
                    entry.Name,
                    col.Name,
                    desc.DataType,
                    desc.TypeName,
                    desc.ColumnSize,
                    desc.BufferLength,
                    desc.DecimalDigits,
                    desc.NumPrecRadix,
                    nullableCode,
                    null,
                    props.HasDefault ? props.DefaultText : null,
                    desc.SqlDataType,
                    desc.SqlDateTimeSub,
                    desc.CharOctetLength,
                    ordinal,
                    isNullableText,
                    ordinal,
                ]));
            }
        }

        // Views (saved SELECT queries).
        if (db.Queries is { } queryCat)
        {
            foreach (SavedQuery sq in queryCat.Queries)
            {
                if (sq.Family != QueryFamily.Select)
                {
                    continue;
                }
                if (!string.IsNullOrEmpty(tblPat) && !MatchesOdbcPattern(sq.Name, tblPat))
                {
                    continue;
                }
                RenderedSql rendered = QuerySql.Render(sq);
                if (rendered.Text is not { } sql)
                {
                    continue;
                }
                using BoundSelect? plan = BoundSelect.Prepare(sql, db.SqlDatabase, out _, ansi92Like: true);
                if (plan is null)
                {
                    continue;
                }
                for (int i = 0; i < plan.Columns.Count; i++)
                {
                    ResultColumn rc = plan.Columns[i];
                    int ordinal = i + 1;
                    if (!string.IsNullOrEmpty(colPat) && !MatchesOdbcPattern(rc.Name, colPat))
                    {
                        continue;
                    }
                    AceTypeDescriptor desc = DescribeResultColumn(rc, forceVarchar255: false);
                    bool isNullable = !desc.ForceNotNull && rc.SourceColumn?.Column.IsAutoNumber != true;
                    short nullableCode = isNullable ? SQL_NULLABLE : SQL_NO_NULLS;
                    string isNullableText = isNullable ? "YES" : "NO";

                    items.Add((sq.Name, ordinal,
                    [
                        db.FullPath,
                        null,
                        sq.Name,
                        rc.Name,
                        desc.DataType,
                        desc.TypeName,
                        desc.ColumnSize,
                        desc.BufferLength,
                        desc.DecimalDigits,
                        desc.NumPrecRadix,
                        nullableCode,
                        null,
                        null,
                        desc.SqlDataType,
                        desc.SqlDateTimeSub,
                        desc.CharOctetLength,
                        ordinal,
                        isNullableText,
                        ordinal,
                    ]));
                }
            }
        }

        items.Sort((a, b) =>
        {
            int cmp = StringComparer.OrdinalIgnoreCase.Compare(a.TableName, b.TableName);
            return cmp != 0 ? cmp : a.Ordinal.CompareTo(b.Ordinal);
        });

        object?[][] rows = new object?[items.Count][];
        for (int i = 0; i < items.Count; i++)
        {
            rows[i] = items[i].Row;
        }
        return OpenCatalogCursor(stmt, ColumnsMetadata, rows);
    }

    // -------------------------------------------------------------------------
    // 3. SQLStatisticsW (13 columns matching ACEODBC.DLL)
    // -------------------------------------------------------------------------

    private static readonly OdbcColumnMetadata[] StatisticsColumns =
    [
        CatWVarChar("TABLE_CAT", 255, SQL_NULLABLE),
        CatWVarChar("TABLE_SCHEM", 128, SQL_NULLABLE),
        CatWVarChar("TABLE_NAME", 128, SQL_NO_NULLS),
        CatSmallInt("NON_UNIQUE", SQL_NULLABLE),
        CatWVarChar("INDEX_QUALIFIER", 128, SQL_NULLABLE),
        CatWVarChar("INDEX_NAME", 128, SQL_NULLABLE),
        CatSmallInt("TYPE", SQL_NO_NULLS),
        CatSmallInt("ORDINAL_POSITION", SQL_NULLABLE),
        CatWVarChar("COLUMN_NAME", 128, SQL_NULLABLE),
        CatWChar("ASC_OR_DESC", 1, SQL_NULLABLE),
        CatInteger("CARDINALITY", SQL_NULLABLE),
        CatInteger("PAGES", SQL_NULLABLE),
        CatWVarChar("FILTER_CONDITION", 128, SQL_NULLABLE),
    ];

    public static short StatisticsW(
        OdbcStatementHandle stmt,
        ushort* catalogName,
        short nameLength1,
        ushort* schemaName,
        short nameLength2,
        ushort* tableName,
        short nameLength3,
        ushort unique,
        ushort reserved)
    {
        if (!TryBeginCatalogCall(stmt, out OdbcOpenDatabase? db))
        {
            return SQL_ERROR;
        }

        if (unique is not (SQL_INDEX_UNIQUE or SQL_INDEX_ALL))
        {
            return stmt.Diagnostics.PostError("HY100", 0, $"Invalid SQLStatisticsW Unique option {unique}.");
        }
        if (reserved is not (SQL_QUICK or SQL_ENSURE))
        {
            return stmt.Diagnostics.PostError("HY101", 0, $"Invalid SQLStatisticsW Reserved option {reserved}.");
        }
        if (tableName is null)
        {
            return stmt.Diagnostics.PostError("HY009", 0, "Invalid use of null TableName in SQLStatisticsW.");
        }
        if (!TryReadNullablePattern(catalogName, nameLength1, out string? catArg) ||
            !TryReadNullablePattern(schemaName, nameLength2, out string? schemArg) ||
            !TryReadNullablePattern(tableName, nameLength3, out string? tblArg))
        {
            return stmt.Diagnostics.PostError("HY090", 0, "Invalid string or buffer length in SQLStatisticsW.");
        }

        if (string.IsNullOrEmpty(tblArg) ||
            !MatchesCatalogFilter(db!.FullPath, catArg, isPattern: false) ||
            !MatchesSchemaFilter(schemArg, isPattern: false))
        {
            return OpenCatalogCursor(stmt, StatisticsColumns, []);
        }

        if (!db.TryResolveTable(tblArg, out CatalogEntry? entry, out TableDefinition? def, out _) || entry is null || def is null)
        {
            return OpenCatalogCursor(stmt, StatisticsColumns, []);
        }

        int tableRowCount = checked((int)Math.Min(def.RowCount, int.MaxValue));
        List<object?[]> rows =
        [
            // Leading SQL_TABLE_STAT row (TYPE = 0) matching r-odbc-1-dm/odbc-catalog-functions-accdb-mdb.
            [
                db.FullPath,
                null,
                entry.Name,
                null,
                entry.Name,
                null,
                SQL_TABLE_STAT,
                null,
                null,
                null,
                tableRowCount,
                1,
                null,
            ],
        ];

        SchemaCatalogSource source = CreateCatalogSource(db);
        SchemaCatalogMetadata.TryBuildIndexes(source, strictAdoRefusals: false, out List<SchemaIndexEntry> indexes, out _, filterTableName: entry.Name);

        // Sort index rows per ODBC 3.8 & ACEODBC: NON_UNIQUE ASC, INDEX_NAME ASC, ORDINAL_POSITION ASC.
        List<SchemaIndexEntry> filtered = unique == SQL_INDEX_UNIQUE
            ? [.. indexes.Where(static ix => ix.IsUnique)]
            : indexes;
        filtered.Sort((a, b) =>
        {
            int cmp = (a.IsUnique ? 0 : 1).CompareTo(b.IsUnique ? 0 : 1);
            if (cmp != 0) return cmp;
            cmp = StringComparer.OrdinalIgnoreCase.Compare(a.IndexName, b.IndexName);
            return cmp != 0 ? cmp : a.OrdinalPosition.CompareTo(b.OrdinalPosition);
        });

        foreach (SchemaIndexEntry ix in filtered)
        {
            short nonUnique = ix.IsUnique ? (short)0 : (short)1;
            string ascOrDesc = ix.Collation == 2 ? "D" : "A";
            // r-odbc-1-dm/odbc-catalog-functions-accdb-mdb: ACEODBC reports CARDINALITY=0 for unique indexes
            // and table row count for non-unique indexes, PAGES=1.
            int card = ix.IsUnique ? 0 : tableRowCount;
            rows.Add(
            [
                db.FullPath,
                null,
                ix.TableName,
                nonUnique,
                ix.TableName,
                ix.IndexName,
                SQL_INDEX_OTHER,
                (short)ix.OrdinalPosition,
                ix.ColumnName,
                ascOrDesc,
                card,
                1,
                null,
            ]);
        }

        return OpenCatalogCursor(stmt, StatisticsColumns, [.. rows]);
    }

    // -------------------------------------------------------------------------
    // 4. SQLGetTypeInfoW (19 columns, 16 ACEODBC.DLL types)
    // -------------------------------------------------------------------------

    private static readonly OdbcColumnMetadata[] TypeInfoColumns =
    [
        CatWVarChar("TYPE_NAME", 128, SQL_NO_NULLS),
        CatSmallInt("DATA_TYPE", SQL_NO_NULLS),
        CatInteger("COLUMN_SIZE", SQL_NULLABLE),
        CatWVarChar("LITERAL_PREFIX", 128, SQL_NULLABLE),
        CatWVarChar("LITERAL_SUFFIX", 128, SQL_NULLABLE),
        CatWVarChar("CREATE_PARAMS", 128, SQL_NULLABLE),
        CatSmallInt("NULLABLE", SQL_NO_NULLS),
        CatSmallInt("CASE_SENSITIVE", SQL_NO_NULLS),
        CatSmallInt("SEARCHABLE", SQL_NO_NULLS),
        CatSmallInt("UNSIGNED_ATTRIBUTE", SQL_NULLABLE),
        CatSmallInt("FIXED_PREC_SCALE", SQL_NO_NULLS),
        CatSmallInt("AUTO_UNIQUE_VALUE", SQL_NULLABLE),
        CatWVarChar("LOCAL_TYPE_NAME", 128, SQL_NULLABLE),
        CatSmallInt("MINIMUM_SCALE", SQL_NULLABLE),
        CatSmallInt("MAXIMUM_SCALE", SQL_NULLABLE),
        CatSmallInt("SQL_DATA_TYPE", SQL_NO_NULLS),
        CatSmallInt("SQL_DATETIME_SUB", SQL_NULLABLE),
        CatInteger("NUM_PREC_RADIX", SQL_NULLABLE),
        CatSmallInt("INTERVAL_PRECISION", SQL_NULLABLE),
    ];

    // Exact 16 ACEODBC.DLL type rows in DATA_TYPE ASC order (r-odbc-1-dm/odbc-catalog-functions-accdb-mdb).
    private static readonly object?[][] AllTypeInfoRows =
    [
        ["GUID",       (short)-11, 36,         "'",  "'",  null,     (short)1, (short)0, (short)0, null,     (short)0, null,     null, null,     null,     (short)-11, null,     null, null],
        ["LONGCHAR",   (short)-10, 1073741823, "'",  "'",  null,     (short)1, (short)0, (short)0, null,     (short)0, null,     null, null,     null,     (short)-10, null,     null, null],
        ["VARCHAR",    (short)-9,  255,        "'",  "'",  "length", (short)1, (short)0, (short)3, null,     (short)0, null,     null, null,     null,     (short)-9,  null,     null, null],
        ["CHAR",       (short)-8,  255,        "'",  "'",  "length", (short)1, (short)0, (short)3, null,     (short)0, null,     null, null,     null,     (short)-8,  null,     null, null],
        ["BIT",        (short)-7,  1,          null, null, null,     (short)0, (short)0, (short)2, null,     (short)0, null,     null, (short)0, (short)0, (short)-7,  null,     null, null],
        ["BYTE",       (short)-6,  3,          null, null, null,     (short)1, (short)0, (short)2, (short)1, (short)0, (short)0, null, (short)0, (short)0, (short)-6,  null,     10,   null],
        ["LONGBINARY", (short)-4,  1073741823, "0x", null, null,     (short)1, (short)0, (short)0, null,     (short)0, null,     null, null,     null,     (short)-4,  null,     null, null],
        ["VARBINARY",  (short)-3,  510,        "0x", null, "length", (short)1, (short)0, (short)0, null,     (short)0, null,     null, null,     null,     (short)-3,  null,     null, null],
        ["BINARY",     (short)-2,  510,        "0x", null, "length", (short)1, (short)0, (short)0, null,     (short)0, null,     null, null,     null,     (short)-2,  null,     null, null],
        ["CURRENCY",   (short)2,   19,         null, null, null,     (short)1, (short)0, (short)2, (short)0, (short)1, (short)0, null, (short)4, (short)4, (short)2,   null,     10,   null],
        ["INTEGER",    (short)4,   10,         null, null, null,     (short)1, (short)0, (short)2, (short)0, (short)0, (short)0, null, (short)0, (short)0, (short)4,   null,     10,   null],
        ["COUNTER",    (short)4,   10,         null, null, null,     (short)0, (short)0, (short)2, (short)0, (short)0, (short)1, null, (short)0, (short)0, (short)4,   null,     10,   null],
        ["SMALLINT",   (short)5,   5,          null, null, null,     (short)1, (short)0, (short)2, (short)0, (short)0, (short)0, null, (short)0, (short)0, (short)5,   null,     10,   null],
        ["REAL",       (short)7,   24,         null, null, null,     (short)1, (short)0, (short)2, (short)0, (short)0, (short)0, null, null,     null,     (short)7,   null,     2,    null],
        ["DOUBLE",     (short)8,   53,         null, null, null,     (short)1, (short)0, (short)2, (short)0, (short)0, (short)0, null, null,     null,     (short)8,   null,     2,    null],
        ["DATETIME",   (short)93,  19,         "#",  "#",  null,     (short)1, (short)0, (short)2, null,     (short)0, null,     null, (short)0, (short)0, (short)9,   (short)3, null, null],
    ];

    public static short GetTypeInfoW(OdbcStatementHandle stmt, short dataType)
    {
        if (!TryBeginCatalogCall(stmt, out _))
        {
            return SQL_ERROR;
        }

        if (dataType == SQL_ALL_TYPES)
        {
            return OpenCatalogCursor(stmt, TypeInfoColumns, AllTypeInfoRows);
        }

        if (!OdbcTypeMapping.IsRecognizedSqlType(dataType))
        {
            return stmt.Diagnostics.PostError("HY004", 0, $"Invalid SQL data type {dataType} in SQLGetTypeInfoW.");
        }

        List<object?[]> matched = [];
        for (int i = 0; i < AllTypeInfoRows.Length; i++)
        {
            if ((short)AllTypeInfoRows[i][1]! == dataType)
            {
                matched.Add(AllTypeInfoRows[i]);
            }
        }
        return OpenCatalogCursor(stmt, TypeInfoColumns, [.. matched]);
    }

    // -------------------------------------------------------------------------
    // 5. SQLSpecialColumnsW (8 columns matching ACEODBC.DLL)
    // -------------------------------------------------------------------------

    private static readonly OdbcColumnMetadata[] SpecialColumnsMetadata =
    [
        CatSmallInt("SCOPE", SQL_NULLABLE),
        CatWVarChar("COLUMN_NAME", 128, SQL_NO_NULLS),
        CatSmallInt("DATA_TYPE", SQL_NO_NULLS),
        CatWVarChar("TYPE_NAME", 128, SQL_NO_NULLS),
        CatInteger("COLUMN_SIZE", SQL_NULLABLE),
        CatInteger("BUFFER_LENGTH", SQL_NULLABLE),
        CatSmallInt("DECIMAL_DIGITS", SQL_NULLABLE),
        CatSmallInt("PSEUDO_COLUMN", SQL_NULLABLE),
    ];

    public static short SpecialColumnsW(
        OdbcStatementHandle stmt,
        ushort identifierType,
        ushort* catalogName,
        short nameLength1,
        ushort* schemaName,
        short nameLength2,
        ushort* tableName,
        short nameLength3,
        ushort scope,
        ushort nullable)
    {
        if (!TryBeginCatalogCall(stmt, out OdbcOpenDatabase? db))
        {
            return SQL_ERROR;
        }

        if (identifierType is not (SQL_BEST_ROWID or SQL_ROWVER))
        {
            return stmt.Diagnostics.PostError("HY097", 0, $"Invalid SQLSpecialColumnsW IdentifierType {identifierType}.");
        }
        if (scope is not (SQL_SCOPE_CURROW or SQL_SCOPE_TRANSACTION or SQL_SCOPE_SESSION))
        {
            return stmt.Diagnostics.PostError("HY098", 0, $"Invalid SQLSpecialColumnsW Scope {scope}.");
        }
        if (nullable is not ((ushort)SQL_NO_NULLS or (ushort)SQL_NULLABLE))
        {
            return stmt.Diagnostics.PostError("HY099", 0, $"Invalid SQLSpecialColumnsW Nullable {nullable}.");
        }
        if (tableName is null)
        {
            return stmt.Diagnostics.PostError("HY009", 0, "Invalid use of null TableName in SQLSpecialColumnsW.");
        }
        if (!TryReadNullablePattern(catalogName, nameLength1, out string? catArg) ||
            !TryReadNullablePattern(schemaName, nameLength2, out string? schemArg) ||
            !TryReadNullablePattern(tableName, nameLength3, out string? tblArg))
        {
            return stmt.Diagnostics.PostError("HY090", 0, "Invalid string or buffer length in SQLSpecialColumnsW.");
        }

        // SQL_ROWVER: Access tables have no automatic row-version column -> 0 rows.
        if (identifierType == SQL_ROWVER ||
            string.IsNullOrEmpty(tblArg) ||
            !MatchesCatalogFilter(db!.FullPath, catArg, isPattern: false) ||
            !MatchesSchemaFilter(schemArg, isPattern: false))
        {
            return OpenCatalogCursor(stmt, SpecialColumnsMetadata, []);
        }

        if (!db.TryResolveTable(tblArg, out CatalogEntry? entry, out TableDefinition? def, out _) || entry is null || def is null)
        {
            return OpenCatalogCursor(stmt, SpecialColumnsMetadata, []);
        }

        SchemaCatalogSource source = CreateCatalogSource(db);
        SchemaCatalogMetadata.TryBuildIndexes(source, strictAdoRefusals: false, out List<SchemaIndexEntry> indexes, out _, filterTableName: entry.Name);

        HashSet<string> uniqueColNames = new(StringComparer.OrdinalIgnoreCase);
        foreach (SchemaIndexEntry ix in indexes)
        {
            if (ix.IsUnique && !string.IsNullOrEmpty(ix.ColumnName))
            {
                uniqueColNames.Add(ix.ColumnName);
            }
        }

        PropertyBlob? blob = db.Session.Blob(entry, out _);
        List<(string Name, object?[] Row)> rows = [];
        foreach (ColumnDescriptor col in def.Columns)
        {
            if (!uniqueColNames.Contains(col.Name))
            {
                continue;
            }
            SchemaColumnProperties props = SchemaCatalogMetadata.ReadColumnProperties(blob, col.Name);
            AceTypeDescriptor desc = DescribeColumnDescriptor(col);
            bool colNullable = !desc.ForceNotNull && !col.IsAutoNumber && !props.Required;
            if (nullable == (ushort)SQL_NO_NULLS && colNullable)
            {
                continue;
            }

            rows.Add((col.Name,
            [
                (short)SQL_SCOPE_CURROW,
                col.Name,
                desc.DataType,
                desc.TypeName,
                desc.ColumnSize,
                desc.BufferLength,
                desc.DecimalDigits,
                SQL_PC_NOT_PSEUDO,
            ]));
        }

        rows.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        object?[][] result = new object?[rows.Count][];
        for (int i = 0; i < rows.Count; i++)
        {
            result[i] = rows[i].Row;
        }
        return OpenCatalogCursor(stmt, SpecialColumnsMetadata, result);
    }

    // -------------------------------------------------------------------------
    // 6. SQLProceduresW (8 columns matching ACEODBC.DLL)
    // -------------------------------------------------------------------------

    private static readonly OdbcColumnMetadata[] ProceduresColumns =
    [
        CatWVarChar("PROCEDURE_CAT", 255, SQL_NULLABLE),
        CatWVarChar("PROCEDURE_SCHEM", 128, SQL_NULLABLE),
        CatWVarChar("PROCEDURE_NAME", 128, SQL_NO_NULLS),
        CatInteger("NUM_INPUT_PARAMS", SQL_NULLABLE),
        CatInteger("NUM_OUTPUT_PARAMS", SQL_NULLABLE),
        CatInteger("NUM_RESULT_SETS", SQL_NULLABLE),
        CatWVarChar("REMARKS", 254, SQL_NULLABLE),
        CatSmallInt("PROCEDURE_TYPE", SQL_NULLABLE),
    ];

    public static short ProceduresW(
        OdbcStatementHandle stmt,
        ushort* catalogName,
        short nameLength1,
        ushort* schemaName,
        short nameLength2,
        ushort* procName,
        short nameLength3)
    {
        if (!TryBeginCatalogCall(stmt, out OdbcOpenDatabase? db))
        {
            return SQL_ERROR;
        }

        if (!TryReadNullablePattern(catalogName, nameLength1, out string? catPat) ||
            !TryReadNullablePattern(schemaName, nameLength2, out string? schemPat) ||
            !TryReadNullablePattern(procName, nameLength3, out string? procPat))
        {
            return stmt.Diagnostics.PostError("HY090", 0, "Invalid string or buffer length in SQLProceduresW.");
        }

        if (!MatchesCatalogFilter(db!.FullPath, catPat, isPattern: true) ||
            !MatchesSchemaFilter(schemPat, isPattern: true))
        {
            return OpenCatalogCursor(stmt, ProceduresColumns, []);
        }

        List<(SavedQuery Query, int ParamCount)> procs = CollectProcedures(db);
        List<object?[]> rows = new(procs.Count);
        foreach ((SavedQuery sq, int paramCount) in procs)
        {
            if (!string.IsNullOrEmpty(procPat) && !MatchesOdbcPattern(sq.Name, procPat))
            {
                continue;
            }
            rows.Add(
            [
                db.FullPath,
                null,
                sq.Name,
                paramCount,
                null,
                null,
                null,
                SQL_PT_PROCEDURE,
            ]);
        }

        return OpenCatalogCursor(stmt, ProceduresColumns, [.. rows]);
    }

    // -------------------------------------------------------------------------
    // 7. SQLProcedureColumnsW (19 columns matching ACEODBC.DLL)
    // -------------------------------------------------------------------------

    private static readonly OdbcColumnMetadata[] ProcedureColumnsMetadata =
    [
        CatWVarChar("PROCEDURE_CAT", 255, SQL_NULLABLE),
        CatWVarChar("PROCEDURE_SCHEM", 128, SQL_NULLABLE),
        CatWVarChar("PROCEDURE_NAME", 128, SQL_NO_NULLS),
        CatWVarChar("COLUMN_NAME", 128, SQL_NO_NULLS),
        CatSmallInt("COLUMN_TYPE", SQL_NO_NULLS),
        CatSmallInt("DATA_TYPE", SQL_NO_NULLS),
        CatWVarChar("TYPE_NAME", 128, SQL_NO_NULLS),
        CatInteger("COLUMN_SIZE", SQL_NULLABLE),
        CatInteger("BUFFER_LENGTH", SQL_NULLABLE),
        CatSmallInt("DECIMAL_DIGITS", SQL_NULLABLE),
        CatSmallInt("NUM_PREC_RADIX", SQL_NULLABLE),
        CatSmallInt("NULLABLE", SQL_NO_NULLS),
        CatWVarChar("REMARKS", 254, SQL_NULLABLE),
        CatWVarChar("COLUMN_DEF", 254, SQL_NULLABLE),
        CatSmallInt("SQL_DATA_TYPE", SQL_NO_NULLS),
        CatSmallInt("SQL_DATETIME_SUB", SQL_NULLABLE),
        CatInteger("CHAR_OCTET_LENGTH", SQL_NULLABLE),
        CatInteger("ORDINAL_POSITION", SQL_NO_NULLS),
        CatWVarChar("IS_NULLABLE", 128, SQL_NULLABLE),
    ];

    public static short ProcedureColumnsW(
        OdbcStatementHandle stmt,
        ushort* catalogName,
        short nameLength1,
        ushort* schemaName,
        short nameLength2,
        ushort* procName,
        short nameLength3,
        ushort* columnName,
        short nameLength4)
    {
        if (!TryBeginCatalogCall(stmt, out OdbcOpenDatabase? db))
        {
            return SQL_ERROR;
        }

        if (!TryReadNullablePattern(catalogName, nameLength1, out string? catPat) ||
            !TryReadNullablePattern(schemaName, nameLength2, out string? schemPat) ||
            !TryReadNullablePattern(procName, nameLength3, out string? procPat) ||
            !TryReadNullablePattern(columnName, nameLength4, out string? colPat))
        {
            return stmt.Diagnostics.PostError("HY090", 0, "Invalid string or buffer length in SQLProcedureColumnsW.");
        }

        if (!MatchesCatalogFilter(db!.FullPath, catPat, isPattern: true) ||
            !MatchesSchemaFilter(schemPat, isPattern: true))
        {
            return OpenCatalogCursor(stmt, ProcedureColumnsMetadata, []);
        }

        List<(SavedQuery Query, int ParamCount)> procs = CollectProcedures(db);
        List<object?[]> rows = [];

        foreach ((SavedQuery sq, _) in procs)
        {
            if (!string.IsNullOrEmpty(procPat) && !MatchesOdbcPattern(sq.Name, procPat))
            {
                continue;
            }

            // Prepare SELECT procedures to discover result columns; action procedures have 0 result columns.
            BoundSelect? selectPlan = null;
            try
            {
                if (sq.Family == QueryFamily.Select)
                {
                    RenderedSql rendered = QuerySql.Render(sq);
                    if (rendered.Text is { } sql)
                    {
                        selectPlan = BoundSelect.Prepare(sql, db.SqlDatabase, out _, ansi92Like: true);
                    }
                }

                int resultColCount = selectPlan?.Columns.Count ?? 0;

                // r-odbc-1-dm/odbc-catalog-functions-accdb-mdb: ACEODBC emits SQL_PARAM_INPUT (1) rows FIRST
                // with ORDINAL_POSITION = resultColCount + 1..resultColCount + paramCount, followed by
                // SQL_RESULT_COL (3) rows with ORDINAL_POSITION = 1..resultColCount.
                IReadOnlyList<CalcDb.Catalog.QueryParameter> declaredParams = sq.DeclaredParameters;
                if (declaredParams.Count > 0)
                {
                    for (int p = 0; p < declaredParams.Count; p++)
                    {
                        CalcDb.Catalog.QueryParameter qp = declaredParams[p];
                        string pName = qp.Name.Trim('[', ']');
                        if (!string.IsNullOrEmpty(colPat) && !MatchesOdbcPattern(pName, colPat))
                        {
                            continue;
                        }
                        AceTypeDescriptor desc = DescribeNativeType((byte)qp.NativeType, isAutoNumber: false, isFixed: false, lengthBytes: 510, numericPrecision: 18, numericScale: 0, forceVarchar255: true);
                        bool isNullable = !desc.ForceNotNull;
                        short nullableCode = isNullable ? SQL_NULLABLE : SQL_NO_NULLS;
                        string isNullableText = isNullable ? "YES" : "NO";
                        int ordinal = resultColCount + p + 1;

                        rows.Add(
                        [
                            db.FullPath,
                            null,
                            sq.Name,
                            pName,
                            SQL_PARAM_INPUT,
                            desc.DataType,
                            desc.TypeName,
                            desc.ColumnSize,
                            desc.BufferLength,
                            desc.DecimalDigits,
                            desc.NumPrecRadix,
                            nullableCode,
                            null,
                            null,
                            desc.SqlDataType,
                            desc.SqlDateTimeSub,
                            desc.CharOctetLength,
                            ordinal,
                            isNullableText,
                        ]);
                    }
                }
                else if (selectPlan is not null && selectPlan.Parameters.Count > 0)
                {
                    for (int p = 0; p < selectPlan.Parameters.Count; p++)
                    {
                        CalcDb.Sql.QueryParameter bp = selectPlan.Parameters[p];
                        string pName = bp.Name.Trim('[', ']');
                        if (!string.IsNullOrEmpty(colPat) && !MatchesOdbcPattern(pName, colPat))
                        {
                            continue;
                        }
                        AceTypeDescriptor desc = DescribeDaoType(bp.FieldType ?? bp.DaoType, fieldSize: 255, decimalPrecision: null, decimalScale: null, isAutoNumber: false, isFixed: false, forceVarchar255: true);
                        bool isNullable = !desc.ForceNotNull;
                        short nullableCode = isNullable ? SQL_NULLABLE : SQL_NO_NULLS;
                        string isNullableText = isNullable ? "YES" : "NO";
                        int ordinal = resultColCount + p + 1;

                        rows.Add(
                        [
                            db.FullPath,
                            null,
                            sq.Name,
                            pName,
                            SQL_PARAM_INPUT,
                            desc.DataType,
                            desc.TypeName,
                            desc.ColumnSize,
                            desc.BufferLength,
                            desc.DecimalDigits,
                            desc.NumPrecRadix,
                            nullableCode,
                            null,
                            null,
                            desc.SqlDataType,
                            desc.SqlDateTimeSub,
                            desc.CharOctetLength,
                            ordinal,
                            isNullableText,
                        ]);
                    }
                }
                else if (sq.Family != QueryFamily.Select)
                {
                    // Action procedure without PARAMETERS declaration: emit implicit parameters matching CollectProcedures.
                    RenderedSql rendered = QuerySql.Render(sq);
                    if (rendered.Text is { } actionSql)
                    {
                        using BoundAction? act = BoundAction.Prepare(actionSql, db.SqlSchemaDatabase, out _);
                        if (act is not null)
                        {
                            for (int p = 0; p < act.Parameters.Count; p++)
                            {
                                CalcDb.Sql.QueryParameter bp = act.Parameters[p];
                                string pName = bp.Name.Trim('[', ']');
                                if (!string.IsNullOrEmpty(colPat) && !MatchesOdbcPattern(pName, colPat))
                                {
                                    continue;
                                }
                                AceTypeDescriptor desc = DescribeDaoType(bp.FieldType ?? bp.DaoType, fieldSize: 255, decimalPrecision: null, decimalScale: null, isAutoNumber: false, isFixed: false, forceVarchar255: true);
                                bool isNullable = !desc.ForceNotNull;
                                short nullableCode = isNullable ? SQL_NULLABLE : SQL_NO_NULLS;
                                string isNullableText = isNullable ? "YES" : "NO";
                                int ordinal = resultColCount + p + 1;

                                rows.Add(
                                [
                                    db.FullPath,
                                    null,
                                    sq.Name,
                                    pName,
                                    SQL_PARAM_INPUT,
                                    desc.DataType,
                                    desc.TypeName,
                                    desc.ColumnSize,
                                    desc.BufferLength,
                                    desc.DecimalDigits,
                                    desc.NumPrecRadix,
                                    nullableCode,
                                    null,
                                    null,
                                    desc.SqlDataType,
                                    desc.SqlDateTimeSub,
                                    desc.CharOctetLength,
                                    ordinal,
                                    isNullableText,
                                ]);
                            }
                        }
                    }
                }

                if (selectPlan is not null)
                {
                    for (int c = 0; c < selectPlan.Columns.Count; c++)
                    {
                        ResultColumn rc = selectPlan.Columns[c];
                        if (!string.IsNullOrEmpty(colPat) && !MatchesOdbcPattern(rc.Name, colPat))
                        {
                            continue;
                        }
                        // ACEODBC reports VARCHAR result columns in SQLProcedureColumnsW as COLUMN_SIZE=255 / BUFFER_LENGTH=510.
                        AceTypeDescriptor desc = DescribeResultColumn(rc, forceVarchar255: true);
                        bool isNullable = !desc.ForceNotNull && rc.SourceColumn?.Column.IsAutoNumber != true;
                        short nullableCode = isNullable ? SQL_NULLABLE : SQL_NO_NULLS;
                        string isNullableText = isNullable ? "YES" : "NO";
                        int ordinal = c + 1;

                        rows.Add(
                        [
                            db.FullPath,
                            null,
                            sq.Name,
                            rc.Name,
                            SQL_RESULT_COL,
                            desc.DataType,
                            desc.TypeName,
                            desc.ColumnSize,
                            desc.BufferLength,
                            desc.DecimalDigits,
                            desc.NumPrecRadix,
                            nullableCode,
                            null,
                            null,
                            desc.SqlDataType,
                            desc.SqlDateTimeSub,
                            desc.CharOctetLength,
                            ordinal,
                            isNullableText,
                        ]);
                    }
                }
            }
            finally
            {
                selectPlan?.Dispose();
            }
        }

        return OpenCatalogCursor(stmt, ProcedureColumnsMetadata, [.. rows]);
    }

    // -------------------------------------------------------------------------
    // Shared helpers
    // -------------------------------------------------------------------------

    private static bool TryBeginCatalogCall(OdbcStatementHandle stmt, out OdbcOpenDatabase? db)
    {
        db = null;
        if (stmt.HasActiveOperation)
        {
            stmt.Diagnostics.PostError("HY010", 0, "Function sequence error: statement has an active operation.");
            return false;
        }
        stmt.Diagnostics.Clear();
        stmt.LastRefusalReason = null;

        if (stmt.State == OdbcStatementState.CursorOpen)
        {
            stmt.Diagnostics.PostError("24000", 0, "Invalid cursor state: close the open cursor before invoking a catalog function.");
            return false;
        }
        if (stmt.State is OdbcStatementState.NeedData or OdbcStatementState.SuspendedUnresolved)
        {
            stmt.Diagnostics.PostError("HY010", 0, "Function sequence error: statement has an active or unresolved operation.");
            return false;
        }

        OdbcConnectionHandle dbc = stmt.ParentConnection;
        if (dbc.Database is null || dbc.State == OdbcConnectionState.Allocated)
        {
            stmt.Diagnostics.PostError("08003", 0, "Connection not open.");
            return false;
        }
        if (dbc.State == OdbcConnectionState.Unresolved)
        {
            stmt.Diagnostics.PostError("HY010", 0, "Function sequence error: connection has an unresolved transaction outcome.");
            return false;
        }

        dbc.Database.RefreshExternalCommittedWrites();
        db = dbc.Database;
        return true;
    }

    private static short OpenCatalogCursor(
        OdbcStatementHandle stmt,
        OdbcColumnMetadata[] columns,
        object?[][] rows)
    {
        stmt.ResetPreparedPlan();
        bool isScrollable = stmt.CursorScrollable == SQL_SCROLLABLE;
        stmt.ActiveCursor = new OdbcResultCursor(columns, rows, isScrollable, stmt.MaxRows);
        stmt.ExecutionIncarnation++;
        stmt.LastRowCount = -1;
        stmt.ImplicitIrd.PopulateIrd(columns);
        stmt.Diagnostics.SetExecutionHeader(-1, "SELECT CURSOR", SQL_DIAG_SELECT_CURSOR);
        stmt.SetStateCursorOpen();
        return SQL_SUCCESS;
    }

    private static SchemaCatalogSource CreateCatalogSource(OdbcOpenDatabase db) =>
        new()
        {
            Catalog = db.Catalog,
            Format = db.Format,
            Queries = db.Queries,
            ResolveDefinition = entry => (db.Definition(entry, out string? err), err),
            ResolveBlob = entry => db.Session.Blob(entry, out _),
            FindSavedQuery = name => db.Queries?.Queries.FirstOrDefault(q => string.Equals(q.Name, name, StringComparison.OrdinalIgnoreCase)),
            SqlWithViews = db.SqlDatabase,
        };

    private static List<(string Name, string TableType)> CollectTablesAndViews(OdbcOpenDatabase db)
    {
        List<(string Name, string TableType)> collected = [];
        if (db.Catalog.TablesContainer is int container)
        {
            foreach (CatalogEntry entry in db.Catalog.Entries)
            {
                if (entry.ParentId != container)
                {
                    continue;
                }
                if (entry.Type == db.Format.Catalog.LocalTableType)
                {
                    if ((entry.Flags & 0x00030000) == 0x00030000)
                    {
                        continue;
                    }
                    collected.Add((entry.Name, SchemaCatalogMetadata.ClassifyLocalTableType(entry)));
                }
                else if (entry.Type == 6)
                {
                    collected.Add((entry.Name, "SYNONYM"));
                }
                else if (entry.Type == 5)
                {
                    // r-odbc-1-dm/odbc-catalog-functions-accdb-mdb: ACEODBC exposes ALL saved SELECT queries
                    // (both unparameterized QEmpty/QSel AND parameterized QParam/QMulti) as VIEW in SQLTablesW,
                    // excluding action queries (QAction).
                    SavedQuery? sq = db.Queries?.Queries.FirstOrDefault(q => string.Equals(q.Name, entry.Name, StringComparison.OrdinalIgnoreCase));
                    if (sq is not null && sq.Family == QueryFamily.Select)
                    {
                        collected.Add((entry.Name, "VIEW"));
                    }
                }
            }
        }

        // Ordered by TABLE_TYPE ASC, TABLE_NAME ASC matching ODBC 3.8 & ACEODBC.
        collected.Sort((a, b) =>
        {
            int cmp = StringComparer.OrdinalIgnoreCase.Compare(a.TableType, b.TableType);
            return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
        });
        return collected;
    }

    private static List<(SavedQuery Query, int ParamCount)> CollectProcedures(OdbcOpenDatabase db)
    {
        List<(SavedQuery Query, int ParamCount)> procs = [];
        if (db.Queries is null)
        {
            return procs;
        }

        foreach (SavedQuery sq in db.Queries.Queries)
        {
            int declaredCount = sq.DeclaredParameters.Count;
            if (sq.Family != QueryFamily.Select)
            {
                // Action queries (UPDATE/INSERT/DELETE/MakeTable) are procedures.
                int count = declaredCount;
                if (count == 0)
                {
                    RenderedSql rendered = QuerySql.Render(sq);
                    if (rendered.Text is { } sql)
                    {
                        using BoundAction? act = BoundAction.Prepare(sql, db.SqlSchemaDatabase, out _);
                        if (act is not null)
                        {
                            count = act.Parameters.Count;
                        }
                    }
                }
                procs.Add((sq, count));
            }
            else if (declaredCount > 0)
            {
                procs.Add((sq, declaredCount));
            }
            else
            {
                // Check for implicit (undeclared) parameters in a saved SELECT query.
                RenderedSql rendered = QuerySql.Render(sq);
                if (rendered.Text is { } sql)
                {
                    using BoundSelect? plan = BoundSelect.Prepare(sql, db.SqlDatabase, out _, ansi92Like: true);
                    if (plan is not null && plan.Parameters.Count > 0)
                    {
                        procs.Add((sq, plan.Parameters.Count));
                    }
                }
            }
        }

        procs.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Query.Name, b.Query.Name));
        return procs;
    }

    private static bool TryReadNullablePattern(ushort* ptr, short lengthChars, out string? value)
    {
        if (ptr is null)
        {
            value = null;
            return lengthChars is 0 or (short)SQL_NTS;
        }
        if (!TryReadUnicodeChars(ptr, lengthChars, out string text))
        {
            value = null;
            return false;
        }
        value = text;
        return true;
    }

    private static bool MatchesCatalogFilter(string fullPath, string? filter, bool isPattern)
    {
        // Per ODBC 3.8, CatalogName is an ordinary argument (not a search pattern) and on Windows contains '\' path separators
        // that must NOT be interpreted as SQL_SEARCH_PATTERN_ESCAPE. Admit null/empty/"%" or exact case-insensitive path match.
        if (string.IsNullOrEmpty(filter) || (isPattern && filter == "%"))
        {
            return true;
        }
        return string.Equals(fullPath, filter, StringComparison.OrdinalIgnoreCase);
    }

    private static bool MatchesSchemaFilter(string? filter, bool isPattern)
    {
        if (string.IsNullOrEmpty(filter))
        {
            return true;
        }
        if (!isPattern)
        {
            return false;
        }
        // Jet/ACE has no schemas: only wildcard patterns that match the empty string (e.g. "%") match.
        return MatchesOdbcPattern(string.Empty, filter);
    }

    private static HashSet<string>? ParseTableTypeList(string? tableType)
    {
        if (string.IsNullOrWhiteSpace(tableType))
        {
            return null;
        }
        HashSet<string> set = new(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in tableType.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            string trimmed = raw.Trim();
            if (trimmed.Length >= 2 && trimmed[0] == '\'' && trimmed[^1] == '\'')
            {
                trimmed = trimmed[1..^1].Trim();
            }
            if (trimmed.Length > 0)
            {
                set.Add(trimmed);
            }
        }
        return set.Count > 0 ? set : null;
    }

    /// <summary>
    /// Case-insensitive ODBC search pattern matcher supporting <c>%</c> (0+ chars), <c>_</c> (1 char),
    /// and backslash <c>\</c> escape (<c>SQL_SEARCH_PATTERN_ESCAPE = "\\"</c>).
    /// </summary>
    internal static bool MatchesOdbcPattern(string value, string pattern)
    {
        // Tokenize pattern into literal chars, SingleWildcard ('_'), and MultiWildcard ('%').
        int pLen = pattern.Length;
        Span<int> tokens = pLen <= 128 ? stackalloc int[pLen] : new int[pLen];
        int tCount = 0;
        for (int i = 0; i < pLen; i++)
        {
            char ch = pattern[i];
            if (ch == '\\' && i + 1 < pLen)
            {
                tokens[tCount++] = char.ToUpperInvariant(pattern[++i]);
            }
            else if (ch == '%')
            {
                if (tCount == 0 || tokens[tCount - 1] != -2)
                {
                    tokens[tCount++] = -2; // %
                }
            }
            else if (ch == '_')
            {
                tokens[tCount++] = -1; // _
            }
            else
            {
                tokens[tCount++] = char.ToUpperInvariant(ch);
            }
        }

        int vi = 0;
        int ti = 0;
        int starTi = -1;
        int starVi = 0;
        while (vi < value.Length)
        {
            if (ti < tCount && (tokens[ti] == -1 || tokens[ti] == char.ToUpperInvariant(value[vi])))
            {
                vi++;
                ti++;
            }
            else if (ti < tCount && tokens[ti] == -2)
            {
                starTi = ti++;
                starVi = vi;
            }
            else if (starTi >= 0)
            {
                ti = starTi + 1;
                vi = ++starVi;
            }
            else
            {
                return false;
            }
        }

        while (ti < tCount && tokens[ti] == -2)
        {
            ti++;
        }
        return ti == tCount;
    }

    private static AceTypeDescriptor DescribeColumnDescriptor(ColumnDescriptor col, bool forceVarchar255 = false)
    {
        byte typeCode = col.CalculatedResultType ?? col.TypeCode;
        return DescribeNativeType(
            typeCode,
            isAutoNumber: col.IsAutoNumber,
            isFixed: col.IsFixed,
            lengthBytes: col.Length,
            numericPrecision: col.NumericPrecision,
            numericScale: col.NumericScale,
            forceVarchar255: forceVarchar255);
    }

    private static AceTypeDescriptor DescribeResultColumn(ResultColumn rc, bool forceVarchar255)
    {
        if (rc.SourceColumn is { } src)
        {
            return DescribeColumnDescriptor(src.Column, forceVarchar255);
        }
        return DescribeDaoType(
            rc.FieldType,
            rc.Size,
            rc.DecimalPrecision,
            rc.DecimalScale,
            isAutoNumber: false,
            isFixed: false,
            forceVarchar255: forceVarchar255);
    }

    private static AceTypeDescriptor DescribeNativeType(
        byte typeCode,
        bool isAutoNumber,
        bool isFixed,
        int lengthBytes,
        byte numericPrecision,
        byte numericScale,
        bool forceVarchar255)
    {
        switch (typeCode)
        {
            case NativeTypes.Boolean:
                return new(SQL_BIT, "BIT", 1, 1, 0, null, SQL_BIT, null, null, ForceNotNull: true);

            case NativeTypes.Byte:
                return new(SQL_TINYINT, "BYTE", 3, 1, 0, 10, SQL_TINYINT, null, null, ForceNotNull: false);

            case NativeTypes.Integer:
                return new(SQL_SMALLINT, "SMALLINT", 5, 2, 0, 10, SQL_SMALLINT, null, null, ForceNotNull: false);

            case NativeTypes.Long:
                return new(SQL_INTEGER, isAutoNumber ? "COUNTER" : "INTEGER", 10, 4, 0, 10, SQL_INTEGER, null, null, ForceNotNull: isAutoNumber);

            case NativeTypes.Currency:
                return new(SQL_NUMERIC, "CURRENCY", 19, 21, 4, 10, SQL_NUMERIC, null, null, ForceNotNull: false);

            case NativeTypes.Single:
                return new(SQL_REAL, "REAL", 24, 4, null, 2, SQL_REAL, null, null, ForceNotNull: false);

            case NativeTypes.Double:
                return new(SQL_DOUBLE, "DOUBLE", 53, 8, null, 2, SQL_DOUBLE, null, null, ForceNotNull: false);

            case NativeTypes.DateTime:
                return new(SQL_TYPE_TIMESTAMP, "DATETIME", 19, 16, 0, null, SQL_DATETIME, SQL_CODE_TIMESTAMP, null, ForceNotNull: false);

            case NativeTypes.Binary:
                {
                    int len = lengthBytes > 0 ? lengthBytes : 510;
                    short dt = isFixed ? SQL_BINARY : SQL_VARBINARY;
                    string tn = isFixed ? "BINARY" : "VARBINARY";
                    return new(dt, tn, len, len, null, null, dt, null, len, ForceNotNull: false);
                }

            case NativeTypes.Text:
                {
                    int chars = forceVarchar255 ? 255 : (lengthBytes > 0 ? lengthBytes / 2 : 255);
                    if (chars <= 0) chars = 255;
                    int octets = chars * 2;
                    short dt = isFixed && !forceVarchar255 ? SQL_WCHAR : SQL_WVARCHAR;
                    string tn = isFixed && !forceVarchar255 ? "CHAR" : "VARCHAR";
                    return new(dt, tn, chars, octets, null, null, dt, null, octets, ForceNotNull: false);
                }

            case NativeTypes.Ole:
                return new(SQL_LONGVARBINARY, "LONGBINARY", 1073741823, 1073741823, null, null, SQL_LONGVARBINARY, null, 1073741823, ForceNotNull: false);

            case NativeTypes.Memo:
                return new(SQL_WLONGVARCHAR, "LONGCHAR", 1073741823, 2147483646, null, null, SQL_WLONGVARCHAR, null, 2147483646, ForceNotNull: false);

            case NativeTypes.Guid:
                return new(SQL_GUID, "GUID", 36, 16, null, null, SQL_GUID, null, null, ForceNotNull: false);

            case NativeTypes.Numeric:
                {
                    int prec = numericPrecision > 0 ? numericPrecision : 18;
                    return new(SQL_NUMERIC, "DECIMAL", prec, prec + 2, numericScale, 10, SQL_NUMERIC, null, null, ForceNotNull: false);
                }

            case NativeTypes.BigInt:
                return new(SQL_BIGINT, "BIGINT", 19, 8, 0, 10, SQL_BIGINT, null, null, ForceNotNull: false);

            default:
                return new(SQL_WVARCHAR, "VARCHAR", 255, 510, null, null, SQL_WVARCHAR, null, 510, ForceNotNull: false);
        }
    }

    private static AceTypeDescriptor DescribeDaoType(
        int? daoType,
        int? fieldSize,
        byte? decimalPrecision,
        byte? decimalScale,
        bool isAutoNumber,
        bool isFixed,
        bool forceVarchar255)
    {
        byte nativeType = daoType switch
        {
            1 => NativeTypes.Boolean,
            2 => NativeTypes.Byte,
            3 => NativeTypes.Integer,
            4 => NativeTypes.Long,
            5 => NativeTypes.Currency,
            6 => NativeTypes.Single,
            7 => NativeTypes.Double,
            8 => NativeTypes.DateTime,
            9 => NativeTypes.Binary,
            10 => NativeTypes.Text,
            11 => NativeTypes.Ole,
            12 => NativeTypes.Memo,
            15 => NativeTypes.Guid,
            16 => NativeTypes.BigInt,
            20 => NativeTypes.Numeric,
            _ => NativeTypes.Text,
        };
        int lengthBytes = nativeType == NativeTypes.Text
            ? (fieldSize is > 0 ? fieldSize.Value * 2 : 510)
            : (fieldSize is > 0 ? fieldSize.Value : 510);
        return DescribeNativeType(
            nativeType,
            isAutoNumber,
            isFixed,
            lengthBytes,
            decimalPrecision ?? 18,
            decimalScale ?? 0,
            forceVarchar255);
    }

    private static OdbcColumnMetadata CatWVarChar(string name, int colSize, short nullable) =>
        new(name, name, string.Empty, string.Empty,
            SQL_WVARCHAR, SQL_WVARCHAR, 0, (nuint)colSize, colSize * 2, 0, 0, 0, colSize,
            nullable, SQL_TRUE, SQL_FALSE, SQL_FALSE, SQL_FALSE, SQL_SEARCHABLE, "VARCHAR", 10);

    private static OdbcColumnMetadata CatWChar(string name, int colSize, short nullable) =>
        new(name, name, string.Empty, string.Empty,
            SQL_WCHAR, SQL_WCHAR, 0, (nuint)colSize, colSize * 2, 0, 0, 0, colSize,
            nullable, SQL_TRUE, SQL_FALSE, SQL_FALSE, SQL_FALSE, SQL_SEARCHABLE, "CHAR", 10);

    private static OdbcColumnMetadata CatSmallInt(string name, short nullable) =>
        new(name, name, string.Empty, string.Empty,
            SQL_SMALLINT, SQL_SMALLINT, 0, 5, 2, 5, 0, 10, 6,
            nullable, SQL_FALSE, SQL_FALSE, SQL_FALSE, SQL_FALSE, SQL_ALL_EXCEPT_LIKE, "SMALLINT", 3);

    private static OdbcColumnMetadata CatInteger(string name, short nullable) =>
        new(name, name, string.Empty, string.Empty,
            SQL_INTEGER, SQL_INTEGER, 0, 10, 4, 10, 0, 10, 11,
            nullable, SQL_FALSE, SQL_FALSE, SQL_FALSE, SQL_FALSE, SQL_ALL_EXCEPT_LIKE, "INTEGER", 4);
}
