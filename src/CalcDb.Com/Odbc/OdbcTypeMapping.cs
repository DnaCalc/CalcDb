using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Sql;
using static CalcDb.Com.Odbc.OdbcAbiConstants;

namespace CalcDb.Com.Odbc;

/// <summary>
/// Resolved ODBC 3.8 column metadata derived from <c>CalcDb.Sql</c>'s <see cref="ResultColumn"/> and optional
/// <see cref="ColumnDescriptor"/> (II-14 §§31–32; <c>W-L6/bound-query-streams</c> <c>nn75</c>).
/// Populates <c>IRD</c> records for <c>SQLDescribeColW</c>, <c>SQLColAttributeW</c>, and <c>SQL_C_DEFAULT</c> resolution.
/// </summary>
internal sealed record OdbcColumnMetadata(
    string Name,
    string BaseColumnName,
    string TableName,
    string BaseTableName,
    short VerboseType,
    short ConciseType,
    short DatetimeIntervalCode,
    nuint ColumnSize,
    nint OctetLength,
    short Precision,
    short Scale,
    int NumPrecRadix,
    nint DisplaySize,
    short Nullable,
    short Unsigned,
    short FixedPrecScale,
    short AutoUniqueValue,
    short CaseSensitive,
    short Searchable,
    string TypeName,
    int? DaoFieldType);

/// <summary>
/// Maps Access/Jet/ACE DAO <c>Field.Type</c> and <c>TableDefinition</c> columns to exact ODBC 3.8 SQL types,
/// default C types (<c>SQL_C_DEFAULT</c>), IRD metadata, and x64 column-wise element strides (II-14 §32 F-178/F-179).
/// </summary>
internal static class OdbcTypeMapping
{
    public static OdbcColumnMetadata FromResultColumn(ResultColumn col, int? resolvedDaoType = null)
    {
        int? daoType = resolvedDaoType ?? col.FieldType ?? col.SourceColumn?.Column.TypeCode switch
        {
            NativeTypes.Boolean => 1,
            NativeTypes.Byte => 2,
            NativeTypes.Integer => 3,
            NativeTypes.Long => 4,
            NativeTypes.Currency => 5,
            NativeTypes.Single => 6,
            NativeTypes.Double => 7,
            NativeTypes.DateTime => 8,
            NativeTypes.Binary => 9,
            NativeTypes.Text => 10,
            NativeTypes.Ole => 11,
            NativeTypes.Memo => 12,
            NativeTypes.Guid => 15,
            NativeTypes.BigInt => 16,
            NativeTypes.Numeric => 20,
            _ => (int?)null,
        };

        ColumnDescriptor? srcCol = col.SourceColumn?.Column;
        string baseColName = col.SourceField ?? srcCol?.Name ?? string.Empty;
        string baseTableName = col.SourceTable ?? col.SourceColumn?.TableName ?? string.Empty;
        short autoUnique = srcCol?.IsAutoNumber == true ? SQL_TRUE : SQL_FALSE;
        short nullable = srcCol is null
            ? SQL_NULLABLE_UNKNOWN
            : srcCol.IsAutoNumber || srcCol.IsMaskBoolean
                ? SQL_NO_NULLS
                : SQL_NULLABLE;

        int? fieldSize = col.Size ?? (srcCol is not null ? ColumnFacts.Size(srcCol) : null);

        return BuildColumnMetadata(
            name: col.Name,
            baseColumnName: baseColName,
            tableName: baseTableName,
            baseTableName: baseTableName,
            daoType: daoType,
            fieldSize: fieldSize,
            decimalPrecision: col.DecimalPrecision ?? (srcCol?.TypeCode == NativeTypes.Numeric ? srcCol.NumericPrecision : null),
            decimalScale: col.DecimalScale ?? (srcCol?.TypeCode == NativeTypes.Numeric ? srcCol.NumericScale : null),
            nullable: nullable,
            autoUnique: autoUnique);
    }

    public static (short SqlType, nuint ColumnSize, short DecimalDigits, short Nullable) DescribeQueryParameter(QueryParameter param)
    {
        if (!param.Declared)
        {
            return (SQL_WVARCHAR, 255, 0, SQL_NULLABLE_UNKNOWN);
        }

        OdbcColumnMetadata meta = BuildColumnMetadata(
            name: param.Name,
            baseColumnName: string.Empty,
            tableName: string.Empty,
            baseTableName: string.Empty,
            daoType: param.FieldType ?? param.DaoType,
            fieldSize: null,
            decimalPrecision: null,
            decimalScale: null,
            nullable: SQL_NULLABLE_UNKNOWN,
            autoUnique: SQL_FALSE);
        return (meta.ConciseType, meta.ColumnSize, meta.Scale, meta.Nullable);
    }

    private static OdbcColumnMetadata BuildColumnMetadata(
        string name,
        string baseColumnName,
        string tableName,
        string baseTableName,
        int? daoType,
        int? fieldSize,
        byte? decimalPrecision,
        byte? decimalScale,
        short nullable,
        short autoUnique)
    {
        switch (daoType)
        {
            case 1: // Boolean / YesNo
                return new(name, baseColumnName, tableName, baseTableName,
                    SQL_BIT, SQL_BIT, 0, 1, 1, 1, 0, 2, 1, nullable, SQL_TRUE, SQL_FALSE, SQL_FALSE, SQL_FALSE, SQL_ALL_EXCEPT_LIKE, "BIT", daoType);

            case 2: // Byte
                return new(name, baseColumnName, tableName, baseTableName,
                    SQL_TINYINT, SQL_TINYINT, 0, 3, 1, 3, 0, 10, 3, nullable, SQL_TRUE, SQL_FALSE, SQL_FALSE, SQL_FALSE, SQL_ALL_EXCEPT_LIKE, "BYTE", daoType);

            case 3: // Integer (Int16)
                return new(name, baseColumnName, tableName, baseTableName,
                    SQL_SMALLINT, SQL_SMALLINT, 0, 5, 2, 5, 0, 10, 6, nullable, SQL_FALSE, SQL_FALSE, SQL_FALSE, SQL_FALSE, SQL_ALL_EXCEPT_LIKE, "SMALLINT", daoType);

            case 4: // Long (Int32 / Counter)
                return new(name, baseColumnName, tableName, baseTableName,
                    SQL_INTEGER, SQL_INTEGER, 0, 10, 4, 10, 0, 10, 11, nullable, SQL_FALSE, SQL_FALSE, autoUnique, SQL_FALSE, SQL_ALL_EXCEPT_LIKE,
                    autoUnique == SQL_TRUE ? "COUNTER" : "INTEGER", daoType);

            case 5: // Currency (19, 4)
                return new(name, baseColumnName, tableName, baseTableName,
                    SQL_DECIMAL, SQL_DECIMAL, 0, 19, 21, 19, 4, 10, 21, nullable, SQL_FALSE, SQL_TRUE, SQL_FALSE, SQL_FALSE, SQL_ALL_EXCEPT_LIKE, "CURRENCY", daoType);

            case 6: // Single (float32)
                return new(name, baseColumnName, tableName, baseTableName,
                    SQL_REAL, SQL_REAL, 0, 7, 4, 7, 0, 2, 13, nullable, SQL_FALSE, SQL_FALSE, SQL_FALSE, SQL_FALSE, SQL_ALL_EXCEPT_LIKE, "REAL", daoType);

            case 7: // Double (float64)
                return new(name, baseColumnName, tableName, baseTableName,
                    SQL_DOUBLE, SQL_DOUBLE, 0, 15, 8, 15, 0, 2, 22, nullable, SQL_FALSE, SQL_FALSE, SQL_FALSE, SQL_FALSE, SQL_ALL_EXCEPT_LIKE, "DOUBLE", daoType);

            case 8: // Date/Time -> SQL_TYPE_TIMESTAMP
                return new(name, baseColumnName, tableName, baseTableName,
                    SQL_DATETIME, SQL_TYPE_TIMESTAMP, SQL_CODE_TIMESTAMP, 19, 16, 0, 0, 0, 19, nullable, SQL_FALSE, SQL_FALSE, SQL_FALSE, SQL_FALSE, SQL_ALL_EXCEPT_LIKE, "DATETIME", daoType);

            case 9: // Binary(n) — ColumnFacts.Size is byte length
                {
                    int len = fieldSize is > 0 ? fieldSize.Value : 510;
                    return new(name, baseColumnName, tableName, baseTableName,
                        SQL_VARBINARY, SQL_VARBINARY, 0, (nuint)len, len, 0, 0, 0, len * 2, nullable, SQL_FALSE, SQL_FALSE, SQL_FALSE, SQL_FALSE, SQL_ALL_EXCEPT_LIKE, "VARBINARY", daoType);
                }

            case 10: // Text(n) — ResultColumn.Size / ColumnFacts.Size is already UTF-16 character count
                {
                    int chars = fieldSize is > 0 ? fieldSize.Value : 255;
                    return new(name, baseColumnName, tableName, baseTableName,
                        SQL_WVARCHAR, SQL_WVARCHAR, 0, (nuint)chars, chars * 2, 0, 0, 0, chars, nullable, SQL_FALSE, SQL_FALSE, SQL_FALSE, SQL_FALSE, SQL_SEARCHABLE, "VARCHAR", daoType);
                }

            case 11: // LongBinary / OLE
                return new(name, baseColumnName, tableName, baseTableName,
                    SQL_LONGVARBINARY, SQL_LONGVARBINARY, 0, 1073741824, 1073741824, 0, 0, 0, 1073741824, nullable, SQL_FALSE, SQL_FALSE, SQL_FALSE, SQL_FALSE, SQL_UNSEARCHABLE, "LONGBINARY", daoType);

            case 12: // Memo / LongText (1,073,741,823 UTF-16 chars = 2,147,483,646 bytes)
                return new(name, baseColumnName, tableName, baseTableName,
                    SQL_WLONGVARCHAR, SQL_WLONGVARCHAR, 0, 1073741823, 2147483646, 0, 0, 0, 1073741823, nullable, SQL_FALSE, SQL_FALSE, SQL_FALSE, SQL_FALSE, SQL_LIKE_ONLY, "LONGCHAR", daoType);

            case 15: // GUID
                return new(name, baseColumnName, tableName, baseTableName,
                    SQL_GUID, SQL_GUID, 0, 36, 16, 0, 0, 0, 36, nullable, SQL_FALSE, SQL_FALSE, SQL_FALSE, SQL_FALSE, SQL_ALL_EXCEPT_LIKE, "GUID", daoType);

            case 16: // BigInt (Int64)
            case 19:
                return new(name, baseColumnName, tableName, baseTableName,
                    SQL_BIGINT, SQL_BIGINT, 0, 19, 8, 19, 0, 10, 20, nullable, SQL_FALSE, SQL_FALSE, SQL_FALSE, SQL_FALSE, SQL_ALL_EXCEPT_LIKE, "BIGINT", daoType);

            case 20: // Decimal / Numeric
                {
                    short prec = decimalPrecision is > 0 ? decimalPrecision.Value : (short)18;
                    short scale = decimalScale ?? (short)0;
                    return new(name, baseColumnName, tableName, baseTableName,
                        SQL_DECIMAL, SQL_DECIMAL, 0, (nuint)prec, prec + 2, prec, scale, 10, prec + 2, nullable, SQL_FALSE, SQL_FALSE, SQL_FALSE, SQL_FALSE, SQL_ALL_EXCEPT_LIKE, "DECIMAL", daoType);
                }

            default: // Untyped expression / unknown -> SQL_WVARCHAR(255)
                return new(name, baseColumnName, tableName, baseTableName,
                    SQL_WVARCHAR, SQL_WVARCHAR, 0, 255, 510, 0, 0, 0, 255, SQL_NULLABLE_UNKNOWN, SQL_FALSE, SQL_FALSE, SQL_FALSE, SQL_FALSE, SQL_SEARCHABLE, "VARCHAR", daoType);
        }
    }

    /// <summary>Resolves <c>SQL_C_DEFAULT</c> from an ODBC SQL concise type per ODBC 3.8 Table "Default C Data Types".</summary>
    public static short ResolveDefaultCType(short sqlConciseType) => sqlConciseType switch
    {
        SQL_BIT => SQL_C_BIT,
        SQL_TINYINT => SQL_C_UTINYINT,
        SQL_SMALLINT => SQL_C_SSHORT,
        SQL_INTEGER => SQL_C_SLONG,
        SQL_BIGINT => SQL_C_SBIGINT,
        SQL_REAL => SQL_C_FLOAT,
        SQL_FLOAT or SQL_DOUBLE => SQL_C_DOUBLE,
        SQL_NUMERIC or SQL_DECIMAL => SQL_C_CHAR,
        SQL_TYPE_DATE => SQL_C_TYPE_DATE,
        SQL_TYPE_TIME => SQL_C_TYPE_TIME,
        SQL_TYPE_TIMESTAMP => SQL_C_TYPE_TIMESTAMP,
        SQL_BINARY or SQL_VARBINARY or SQL_LONGVARBINARY => SQL_C_BINARY,
        SQL_WCHAR or SQL_WVARCHAR or SQL_WLONGVARCHAR => SQL_C_WCHAR,
        SQL_CHAR or SQL_VARCHAR or SQL_LONGVARCHAR => SQL_C_CHAR,
        SQL_GUID => SQL_C_GUID,
        _ => SQL_C_WCHAR,
    };

    /// <summary>Returns the exact Windows x64 fixed-type byte size, or <c>0</c> for variable-length C types.</summary>
    public static int GetFixedCTypeByteSize(short cType) => cType switch
    {
        SQL_C_BIT or SQL_C_TINYINT or SQL_C_STINYINT or SQL_C_UTINYINT => 1,
        SQL_C_SHORT or SQL_C_SSHORT or SQL_C_USHORT => 2,
        SQL_C_LONG or SQL_C_SLONG or SQL_C_ULONG or SQL_C_FLOAT => 4,
        SQL_C_SBIGINT or SQL_C_UBIGINT or SQL_C_DOUBLE => 8,
        SQL_C_TYPE_DATE or SQL_C_TYPE_TIME => 6,
        SQL_C_TYPE_TIMESTAMP or SQL_C_GUID => 16,
        SQL_C_NUMERIC => 19,
        _ => 0,
    };

    /// <summary>Computes the column-wise value-array element stride in bytes for <paramref name="cType"/>.</summary>
    public static nuint GetColumnWiseValueStride(short cType, nint bufferLength)
    {
        int fixedSize = GetFixedCTypeByteSize(cType);
        if (fixedSize > 0)
        {
            return (nuint)fixedSize;
        }
        return bufferLength > 0 ? (nuint)bufferLength : 0;
    }

    public static bool IsVariableLengthCType(short cType) =>
        cType is SQL_C_CHAR or SQL_C_WCHAR or SQL_C_BINARY;

    public static bool IsRecognizedCValueType(short cType) => cType is
        SQL_C_DEFAULT or SQL_ARD_TYPE or SQL_APD_TYPE or
        SQL_C_CHAR or SQL_C_WCHAR or SQL_C_BINARY or
        SQL_C_BIT or SQL_C_TINYINT or SQL_C_STINYINT or SQL_C_UTINYINT or
        SQL_C_SHORT or SQL_C_SSHORT or SQL_C_USHORT or
        SQL_C_LONG or SQL_C_SLONG or SQL_C_ULONG or
        SQL_C_SBIGINT or SQL_C_UBIGINT or
        SQL_C_FLOAT or SQL_C_DOUBLE or SQL_C_NUMERIC or
        SQL_C_TYPE_DATE or SQL_C_TYPE_TIME or SQL_C_TYPE_TIMESTAMP or
        SQL_C_GUID;

    public static bool IsRecognizedSqlType(short sqlType) => sqlType is
        SQL_CHAR or SQL_VARCHAR or SQL_LONGVARCHAR or
        SQL_WCHAR or SQL_WVARCHAR or SQL_WLONGVARCHAR or
        SQL_DECIMAL or SQL_NUMERIC or SQL_SMALLINT or SQL_INTEGER or
        SQL_REAL or SQL_FLOAT or SQL_DOUBLE or SQL_BIT or SQL_TINYINT or SQL_BIGINT or
        SQL_BINARY or SQL_VARBINARY or SQL_LONGVARBINARY or
        SQL_TYPE_DATE or SQL_TYPE_TIME or SQL_TYPE_TIMESTAMP or SQL_GUID;
}
