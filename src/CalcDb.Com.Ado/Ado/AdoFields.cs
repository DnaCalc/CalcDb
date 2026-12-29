using System.Runtime.InteropServices;
using CalcDb.Catalog;
using CalcDb.Com.Com;
using CalcDb.Com.Declarations;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Sql;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Com.Ado;

/// <summary>
/// ADO Field metadata for one column of an open (or recently closed) Recordset
/// (r-ado-1b/fields-meta-mdb, fields-meta-expressions, r-fix-wire-ado/fields-meta-decimal-expressions,
/// r-oledb-odbc/buffer-typed-server).
/// </summary>
internal sealed record AdoFieldDescriptor(
    string Name,
    int AdoType,
    int DefinedSize,
    byte Precision,
    byte NumericScale,
    int Attributes,
    bool IsBaseTableColumn,
    ColumnDescriptor? BaseColumn,
    int BaseSourceIndex,
    bool DecimalActualSize19OnServer = false,
    Failure? MetadataRefusal = null,
    ComplexColumnInfo? ComplexInfo = null,
    bool IsComplexChildValue = false,
    string? BaseTableName = null,
    bool IsKeyColumn = false,
    string? ExpressionBaseColumnName = null,
    string? ExpressionBaseTableName = null,
    string? ServerOnlyBaseTableName = null,
    bool? PropertyIsAutoIncrementOverride = null,
    int OriginColumnPhysicalNumber = -1,
    int OriginSourceIndex = -1,
    Failure? PrecisionScaleRefusal = null,
    Failure? AttributesRefusal = null)
{
    internal string? PropertyBaseColumnName => BaseColumn?.Name ?? ExpressionBaseColumnName;

    internal string? PropertyBaseTableName => BaseTableName ?? ExpressionBaseTableName;

    internal string? ServerPropertyBaseTableName => PropertyBaseTableName ?? ServerOnlyBaseTableName;

    internal bool PropertyIsAutoIncrement => PropertyIsAutoIncrementOverride ?? (BaseColumn?.IsAutoNumber ?? false);

    internal static bool IsPrimaryKeyColumn(TableDefinition? table, FormatDescriptor? format, ColumnDescriptor col)
    {
        if (table is null || format is null)
        {
            return false;
        }
        LogicalIndex? pkLogical = table.LogicalIndexes.FirstOrDefault(ix => ix.IndexType == format.IndexDescriptor.PrimaryKeyType);
        if (pkLogical is null)
        {
            return false;
        }
        PhysicalIndex? pkPhys = table.PhysicalIndexes.FirstOrDefault(p => p.Number == pkLogical.PhysicalNumber);
        if (pkPhys is null || pkPhys.Columns.Count == 0)
        {
            return false;
        }
        foreach (IndexColumn ixCol in pkPhys.Columns)
        {
            if (ixCol.PhysicalNumber == col.PhysicalNumber)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Computes client-cursor <c>Field.Properties("KEYCOLUMN")</c> across all projected columns per base table
    /// (evidence/r-q121-ado-field-props-and-binary-getrows/field-props-keys-and-miss-accdb f1639a74eb.a1,
    /// field-props-keys-and-miss-mdb ee8a3c19db.a1, field-props-client-accdb 2c3b6f3497.a1,
    /// field-props-client-mdb 9f017a74b5.a1):
    /// per base table source, the primary key wins iff all PK columns are projected (by base column, alias,
    /// group key, derived saved-query column, or single-column expression); otherwise the first non-PK UNIQUE
    /// index whose columns are all projected wins; repeated projections of winning key columns all mark True;
    /// heap tables and partial key projections mark False.
    /// </summary>
    internal static void AssignClientKeyColumns(
        AdoFieldDescriptor[] columns,
        Func<string, TableDefinition?> resolveTable,
        FormatDescriptor? format)
    {
        if (format is null || columns.Length == 0)
        {
            return;
        }
        var groups = new Dictionary<(string TableKey, int SourceIndex), (string TableName, List<(int ColIdx, int PhysNum)> Entries)>();
        for (int i = 0; i < columns.Length; i++)
        {
            AdoFieldDescriptor col = columns[i];
            if (col.IsKeyColumn)
            {
                columns[i] = col with { IsKeyColumn = false };
            }
            if (string.IsNullOrEmpty(col.PropertyBaseTableName) || col.OriginColumnPhysicalNumber < 0 || col.OriginSourceIndex == AmbiguousSelfJoinSourceIndex)
            {
                continue;
            }
            int srcIdx = col.OriginSourceIndex >= 0 ? col.OriginSourceIndex : 0;
            var key = (col.PropertyBaseTableName.ToUpperInvariant(), srcIdx);
            if (!groups.TryGetValue(key, out (string TableName, List<(int ColIdx, int PhysNum)> Entries) grp))
            {
                grp = (col.PropertyBaseTableName, []);
                groups[key] = grp;
            }
            grp.Entries.Add((i, col.OriginColumnPhysicalNumber));
        }

        foreach ((string tableName, List<(int ColIdx, int PhysNum)> entries) in groups.Values)
        {
            TableDefinition? table = resolveTable(tableName);
            if (table is null)
            {
                continue;
            }
            var projectedPhys = new HashSet<int>();
            foreach ((_, int physNum) in entries)
            {
                projectedPhys.Add(physNum);
            }

            LogicalIndex? pkLogical = table.LogicalIndexes.FirstOrDefault(ix => ix.IndexType == format.IndexDescriptor.PrimaryKeyType);
            PhysicalIndex? pkPhys = pkLogical is null
                ? null
                : table.PhysicalIndexes.FirstOrDefault(p => p.Number == pkLogical.PhysicalNumber);

            PhysicalIndex? winningKey = null;
            if (pkPhys is not null
                && pkPhys.Columns.Count > 0
                && pkPhys.Columns.All(ic => projectedPhys.Contains(ic.PhysicalNumber)))
            {
                winningKey = pkPhys;
            }
            else
            {
                foreach (PhysicalIndex phys in table.PhysicalIndexes)
                {
                    if (phys.Unique(format.IndexDescriptor)
                        && phys.Columns.Count > 0
                        && (pkPhys is null || phys.Number != pkPhys.Number)
                        && phys.Columns.All(ic => projectedPhys.Contains(ic.PhysicalNumber)))
                    {
                        winningKey = phys;
                        break;
                    }
                }
            }

            if (winningKey is null)
            {
                continue;
            }
            var keyPhys = new HashSet<int>();
            foreach (IndexColumn ixCol in winningKey.Columns)
            {
                keyPhys.Add(ixCol.PhysicalNumber);
            }
            foreach ((int colIdx, int physNum) in entries)
            {
                if (keyPhys.Contains(physNum))
                {
                    columns[colIdx] = columns[colIdx] with { IsKeyColumn = true };
                }
            }
        }
    }
    // FieldAttributeEnum bit combinations observed in r-ado-1b/fields-meta-mdb & fields-meta-expressions:
    //   2 (adFldMayDefer) | 8 (adFldUnknownUpdatable) | 16 (adFldFixed) | 32 (adFldIsNullable) | 64 (adFldMayBeNull) | 128 (adFldLong)
    private const int AttrBaseFixedNotNull = 90;  // 2 | 8 | 16 | 64 (AutoNumber, Boolean)
    private const int AttrBaseFixedNullable = 122; // 2 | 8 | 16 | 32 | 64
    private const int AttrBaseVarNullable = 106;   // 2 | 8 | 32 | 64 (Text, Binary)
    private const int AttrBaseLongNullable = 234;  // 2 | 8 | 32 | 64 | 128 (Memo, Ole)

    private const int AttrExprFixed = 114;         // 2 | 16 | 32 | 64 (no adFldUnknownUpdatable)
    private const int AttrExprVar = 98;            // 2 | 32 | 64 (Null literal / binary expr)
    private const int AttrExprLong = 226;          // 2 | 32 | 64 | 128 (string / long expr)

    public AdoFieldDescriptor WithServerKeysetUpdatable(bool updatable)
    {
        if (!updatable
            || !IsBaseTableColumn
            || (Attributes & 8) == 0
            || BaseColumn is not { CalculatedResultType: null, IsAutoNumber: false }
            || AdoType == 11)
        {
            return this;
        }
        // Server Keyset writable nullable columns report adFldUpdatable (4) rather than adFldUnknownUpdatable (8).
        return this with { Attributes = (Attributes & ~8) | 4 };
    }

    /// <summary>Build ADO metadata for a base table column (direct table open or base-column SELECT projection).</summary>
    public static AdoFieldDescriptor FromTableColumn(
        ColumnDescriptor col,
        string? aliasName = null,
        int sourceIndex = 0,
        ComplexColumnInfo? complexInfo = null,
        string? baseTableName = null,
        bool isKeyColumn = false,
        bool allowFixedChar = false)
    {
        string name = aliasName ?? col.Name;
        byte typeCode = col.CalculatedResultType ?? col.TypeCode;
        if (typeCode == NativeTypes.Complex)
        {
            if (complexInfo is { DaoComplexType: 109 or 101 })
            {
                // evidence/r-cplx-rebuild/read-cx-ado (f6ba571307.a1) calls 23-32 (a1/a2) and 50-54 (a5):
                // Through ADO, complex columns (dbComplexText 109, dbAttachment 101) report adLongVarWChar (203),
                // DefinedSize=536870910, Precision=255, NumericScale=255, Attributes=234 (AttrBaseLongNullable).
                return new(name, 203, 536870910, 255, 255, AttrBaseLongNullable, true, col, sourceIndex, ComplexInfo: complexInfo, BaseTableName: baseTableName, IsKeyColumn: isKeyColumn, OriginColumnPhysicalNumber: col.PhysicalNumber, OriginSourceIndex: sourceIndex);
            }
            return Refused(
                name,
                "NotModelled.AdoComplexFieldType",
                $"ADO Field metadata for complex column '{name}' (DAO complex type {complexInfo?.DaoComplexType?.ToString() ?? "unidentified"}) is not recorded");
        }
        AdoFieldDescriptor desc = typeCode switch
        {
            NativeTypes.Boolean => new(name, 11, 2, 255, 255, AttrBaseFixedNotNull, true, col, sourceIndex),
            NativeTypes.Byte => new(name, 17, 1, 3, 255, AttrBaseFixedNullable, true, col, sourceIndex),
            NativeTypes.Integer => new(name, 2, 2, 5, 255, AttrBaseFixedNullable, true, col, sourceIndex),
            NativeTypes.Long => new(name, 3, 4, 10, 255, col.IsAutoNumber ? AttrBaseFixedNotNull : AttrBaseFixedNullable, true, col, sourceIndex),
            NativeTypes.Currency => new(name, 6, 8, 19, 255, AttrBaseFixedNullable, true, col, sourceIndex),
            NativeTypes.Single => new(name, 4, 4, 7, 255, AttrBaseFixedNullable, true, col, sourceIndex),
            NativeTypes.Double => new(name, 5, 8, 15, 255, AttrBaseFixedNullable, true, col, sourceIndex),
            NativeTypes.DateTime => new(name, 7, 8, 255, 255, AttrBaseFixedNullable, true, col, sourceIndex),
            NativeTypes.Binary => new(name, 204, col.Length, 255, 255, AttrBaseVarNullable, true, col, sourceIndex),
            // evidence/r-q77-lab-ready-gate/querydef-action-params-tabledefs-append-and-ansi92-ddl (d131660665.a1 calls 366-371, 405, 414, 423):
            // fixed-layout NCHAR(n) Text column reports adWChar (130), DefinedSize=n, Precision=255, NumericScale=255
            // on ACCDB SQL Recordset.Open Client Static ReadOnly (3, 3, 1); Field.Attributes and other cursors stay refused by name.
            NativeTypes.Text when col.IsFixed => allowFixedChar
                ? new(
                    name,
                    130,
                    col.Length / 2,
                    255,
                    255,
                    0,
                    true,
                    col,
                    sourceIndex,
                    AttributesRefusal: Failure.NotModelled(
                        "NotModelled.AdoFixedCharAttributes",
                        $"ADO Field.Attributes for fixed-length NCHAR column '{name}' (adWChar 130) is not recorded"))
                : Refused(
                    name,
                    "NotModelled.AdoFixedCharCursor",
                    $"ADO Field metadata for fixed-length NCHAR column '{name}' (adWChar 130) is recorded only on ACCDB SQL Recordset.Open Client Static ReadOnly (3, 3, 1) (evidence/r-q77-lab-ready-gate/querydef-action-params-tabledefs-append-and-ansi92-ddl)"),
            NativeTypes.Text => new(name, 202, col.Length / 2, 255, 255, AttrBaseVarNullable, true, col, sourceIndex),
            NativeTypes.Ole => new(name, 205, 1073741823, 255, 255, AttrBaseLongNullable, true, col, sourceIndex),
            NativeTypes.Memo => new(name, 203, 536870910, 255, 255, AttrBaseLongNullable, true, col, sourceIndex),
            NativeTypes.Guid => new(name, 72, 16, 255, 255, AttrBaseFixedNullable, true, col, sourceIndex),
            NativeTypes.Numeric => new(
                name,
                131,
                19,
                col.CalculatedResultType is not null ? (byte)28 : col.NumericPrecision,
                col.CalculatedResultType is not null ? (byte)0 : col.NumericScale,
                AttrBaseFixedNullable,
                true,
                col,
                sourceIndex,
                DecimalActualSize19OnServer: true),
            // r-q47-bigint-expr-edges/bi-params-ado-cmd-accdb #86[1]: BIGINT base column -> adBigInt(20), DefinedSize=8, Prec=255, Scale=255, Attr=106.
            NativeTypes.BigInt => new(name, 20, 8, 255, 255, AttrBaseVarNullable, true, col, sourceIndex),
            // r-q49-dt2-draftprops/dt2-ado-addnew-edit-accdb #38-41/#208[1], dt2-params-ado-cmd-accdb #104[1]: DATETIME2 base column -> adDBTimeStamp(135), DefinedSize=42, Prec=255, Scale=255, Attr=106.
            NativeTypes.ExtendedDateTime => new(name, 135, 42, 255, 255, AttrBaseVarNullable, true, col, sourceIndex),
            _ => Refused(name, "NotModelled.AdoFieldType", $"ADO Field metadata for native column type code {typeCode} ('{name}') is not recorded"),
        };
        if (desc.MetadataRefusal is not null)
        {
            return desc;
        }
        return desc with
        {
            BaseTableName = baseTableName ?? desc.BaseTableName,
            IsKeyColumn = isKeyColumn,
            OriginColumnPhysicalNumber = col.PhysicalNumber,
            OriginSourceIndex = sourceIndex,
        };
    }

    /// <summary>
    /// Build ADO metadata for one projected column of a <see cref="SelectCursor"/> from bound SQL metadata only
    /// (r-ado-1b/fields-meta-expressions, r-fix-wire-ado/fields-meta-decimal-expressions). Unrecorded column types,
    /// aggregate shapes, or Decimal expression metadata carry an explicit <see cref="MetadataRefusal"/> rather than
    /// falling back to a guessed type or inspecting row values.
    /// </summary>
    public static AdoFieldDescriptor FromSelectColumn(
        ResultColumn col,
        int? daoType,
        string? typeOpen,
        IReadOnlyList<SourceSlot>? sources = null,
        Func<string, string, ComplexColumnInfo?>? resolveComplexColumn = null,
        Func<string, TableDefinition?>? resolveTable = null,
        FormatDescriptor? format = null,
        bool allowFixedChar = false,
        bool allowSameTableMultiColServerOrigin = false)
    {
        if (col.Origin == ColumnOrigin.BaseColumn && col.SourceColumn is { } src)
        {
            string? baseTableName = sources is not null && src.SourceIndex >= 0 && src.SourceIndex < sources.Count
                ? sources[src.SourceIndex].TableName
                : null;
            ComplexColumnInfo? info = null;
            if (src.Column.TypeCode == NativeTypes.Complex
                && resolveComplexColumn is not null
                && baseTableName is not null)
            {
                info = resolveComplexColumn(baseTableName, src.Column.Name);
            }
            TableDefinition? tbl = baseTableName is not null && resolveTable is not null ? resolveTable(baseTableName) : null;
            bool isKeyColumn = format is not null && IsPrimaryKeyColumn(tbl, format, src.Column);
            return FromTableColumn(src.Column, col.Name, src.SourceIndex, info, baseTableName, isKeyColumn, allowFixedChar);
        }

        if (col.Origin == ColumnOrigin.BaseColumn && col.SourceColumn is null)
        {
            return FromComplexChildColumn(col, daoType, resolveComplexColumn);
        }

        if (col.Origin == ColumnOrigin.GroupKey && col.SourceColumn is { } groupSrc)
        {
            // r-q53-conv-abspos-subq-loc/subq-grp-decagg-ado-*: bare GROUP BY key preserves base column ADO type/size
            // (e.g. Grp VARCHAR(10) -> adVarWChar(202), DefinedSize=10), reading its value from SelectCursor group slots.
            // evidence/r-q121-ado-field-props-and-binary-getrows/field-props-server-accdb (82ffda6a77.a1),
            // field-props-client-accdb (2c3b6f3497.a1): bare GROUP BY key retains BASECOLUMNNAME, BASETABLENAME,
            // ISAUTOINCREMENT, and client KEYCOLUMN participation.
            string? groupTable = sources is not null && groupSrc.SourceIndex >= 0 && groupSrc.SourceIndex < sources.Count
                ? sources[groupSrc.SourceIndex].TableName
                : groupSrc.TableName;
            return FromTableColumn(groupSrc.Column, col.Name, -1) with
            {
                IsBaseTableColumn = false,
                BaseColumn = null,
                BaseTableName = string.IsNullOrEmpty(groupTable) ? null : groupTable,
                ExpressionBaseColumnName = groupSrc.Column.Name,
                PropertyIsAutoIncrementOverride = groupSrc.Column.IsAutoNumber,
                OriginColumnPhysicalNumber = groupSrc.Column.PhysicalNumber,
                OriginSourceIndex = groupSrc.SourceIndex,
            };
        }

        if (col.Origin == ColumnOrigin.Aggregate)
        {
            return FromAggregateColumn(col, daoType, typeOpen);
        }

        if (daoType is null)
        {
            return Refused(
                col.Name,
                typeOpen ?? "NotModelled.ExpressionFieldType",
                $"ADO Field metadata for column '{col.Name}', whose static type is not identified");
        }

        if (daoType == 20)
        {
            if (col.DecimalPrecision is byte prec && col.DecimalScale is byte scale)
            {
                // r-fix-expr-sql/ado-decimal-union call 35: UNION Decimal column reports adNumeric (131),
                // DefinedSize=19, Precision=22, NumericScale=4, Attr=122 (AttrBaseFixedNullable).
                // r-fix-wire-ado/fields-meta-decimal-expressions (x1/x3/x4/x5), r-ado-1b/fields-meta-expressions (e2/e14):
                // expression Decimal reports adNumeric (131), DefinedSize=19, Attr=114, server ActualSize=16 / client ActualSize=19.
                int decAttr = col.Origin == ColumnOrigin.Union ? AttrBaseFixedNullable : AttrExprFixed;
                AdoFieldDescriptor decDesc = new(col.Name, 131, 19, prec, scale, decAttr, false, null, -1, DecimalActualSize19OnServer: false);
                return WithFieldPropertyOrigin(decDesc, col, sources, resolveTable, allowSameTableMultiColServerOrigin);
            }
            return Refused(
                col.Name,
                "NotModelled.AdoDecimalExpressionMetadata",
                $"ADO Field Precision/NumericScale for Decimal expression '{col.Name}' is not recorded");
        }

        // r-fix-expr-sql/ado-decimal-union call 22: UNION Currency column reports adCurrency (6),
        // DefinedSize=8, Precision=19, NumericScale=255, Attr=122 (AttrBaseFixedNullable).
        if (col.Origin == ColumnOrigin.Union && daoType == 5)
        {
            return new(col.Name, 6, 8, 19, 255, AttrBaseFixedNullable, false, null, -1);
        }

        AdoFieldDescriptor exprDesc = daoType switch
        {
            // r-ado-1b/fields-meta-expressions: boolean expressions report adSmallInt (2), Prec=5, Attr=114, VT_I2
            1 => new(col.Name, 2, 2, 5, 255, AttrExprFixed, false, null, -1),
            2 => new(col.Name, 17, 1, 3, 255, AttrExprFixed, false, null, -1),
            3 => new(col.Name, 2, 2, 5, 255, AttrExprFixed, false, null, -1),
            4 => new(col.Name, 3, 4, 10, 255, AttrExprFixed, false, null, -1),
            5 => new(col.Name, 6, 8, 19, 255, AttrExprFixed, false, null, -1),
            6 => new(col.Name, 4, 4, 7, 255, AttrExprFixed, false, null, -1),
            7 => new(col.Name, 5, 8, 15, 255, AttrExprFixed, false, null, -1),
            8 => new(col.Name, 7, 8, 255, 255, AttrExprFixed, false, null, -1),
            // r-ado-1b/fields-meta-expressions: Null literal / binary expression -> adVarBinary (204), DefinedSize=510, Attr=98
            9 => new(col.Name, 204, 510, 255, 255, AttrExprVar, false, null, -1),
            // r-q53-conv-abspos-subq-loc/subq-grp-decagg-ado-*: GROUP BY text expression (Left(S,1)) -> adVarWChar(202), DefinedSize=255;
            // bare scalar subquery over a Text column ((SELECT Label FROM Cats ...)) -> adVarWChar(202), DefinedSize=col.Size.
            10 when col.IsGroupExpressionKey => new(col.Name, 202, 255, 255, 255, AttrExprVar, false, null, -1),
            10 when col.IsScalarSubquery && col.Size is int subSize and > 0 => new(col.Name, 202, subSize, 255, 255, AttrExprVar, false, null, -1),
            // r-ado-1b/fields-meta-expressions, r-q52-ddl-make-domain/domain-ado-*: text/memo/domain expressions -> adLongVarWChar (203), DefinedSize=536870910, Attr=226
            10 or 12 => new(col.Name, 203, 536870910, 255, 255, AttrExprLong, false, null, -1),
            11 => new(col.Name, 205, 1073741823, 255, 255, AttrExprLong, false, null, -1),
            15 => new(col.Name, 72, 16, 255, 255, AttrExprFixed, false, null, -1),
            // r-q47-bigint-expr-edges/bi-select-arith-dao-ado-accdb #154[1]: BIGINT expression -> adBigInt(20), DefinedSize=8, Prec=255, Scale=255, Attr=98.
            16 => new(col.Name, 20, 8, 255, 255, AttrExprVar, false, null, -1),
            _ => Refused(col.Name, "NotModelled.AdoFieldType", $"ADO Field metadata for DAO Field.Type {daoType} ('{col.Name}') is not recorded"),
        };
        return WithFieldPropertyOrigin(exprDesc, col, sources, resolveTable, allowSameTableMultiColServerOrigin);
    }

    private const int AmbiguousSelfJoinSourceIndex = -2;

    private static int ResolveOriginSourceIndex(IReadOnlyList<SourceSlot>? sources, string tableName)
    {
        if (sources is null || sources.Count == 0)
        {
            return 0;
        }
        int found = -1;
        for (int i = 0; i < sources.Count; i++)
        {
            if (string.Equals(sources[i].TableName, tableName, StringComparison.OrdinalIgnoreCase))
            {
                if (found >= 0)
                {
                    // Duplicate base table in a self-join: do not collapse expression onto source 0.
                    return AmbiguousSelfJoinSourceIndex;
                }
                found = i;
            }
        }
        return found >= 0 ? found : 0;
    }

    /// <summary>
    /// Propagates <c>BASECOLUMNNAME</c>/<c>BASETABLENAME</c>/<c>ISAUTOINCREMENT</c>/<c>KEYCOLUMN</c> origin for:
    /// (1) <see cref="ColumnOrigin.DerivedColumn"/> (e.g. <c>SELECT * FROM QSel</c>): inherits base table/column,
    /// <c>ISAUTOINCREMENT</c>, and key participation from the saved query's base column;
    /// (2) ungrouped single-column <see cref="ColumnOrigin.Expression"/> (e.g. <c>ID + 1</c>, <c>L * 2</c>, <c>Left(Txt, 3)</c>,
    /// <c>L + L</c>, <c>K1 + 1</c>): propagates <c>BASECOLUMNNAME</c>, <c>BASETABLENAME</c>, and key participation while
    /// keeping <c>ISAUTOINCREMENT = False</c>;
    /// (3) ungrouped same-table multi-column <see cref="ColumnOrigin.Expression"/> (e.g. <c>Txt &amp; CStr(L)</c>):
    /// sets <see cref="ServerOnlyBaseTableName"/> (server reports <c>BASETABLENAME</c> with <c>BASECOLUMNNAME = NULL</c>,
    /// while client clears both)
    /// (evidence/r-q121-ado-field-props-and-binary-getrows/field-props-server-accdb 82ffda6a77.a1,
    /// field-props-server-mdb 723240074f.a1, field-props-client-accdb 2c3b6f3497.a1,
    /// field-props-client-mdb 9f017a74b5.a1).
    /// </summary>
    private static AdoFieldDescriptor WithFieldPropertyOrigin(
        AdoFieldDescriptor desc,
        ResultColumn col,
        IReadOnlyList<SourceSlot>? sources,
        Func<string, TableDefinition?>? resolveTable,
        bool allowSameTableMultiColServerOrigin)
    {
        if (desc.MetadataRefusal is not null)
        {
            return desc;
        }
        if (col.Origin == ColumnOrigin.DerivedColumn)
        {
            if (resolveTable is null || string.IsNullOrEmpty(col.SourceTable) || string.IsNullOrEmpty(col.SourceField))
            {
                return desc;
            }
            TableDefinition? tbl = resolveTable(col.SourceTable);
            ColumnDescriptor? srcCol = tbl?.Columns.FirstOrDefault(
                c => string.Equals(c.Name, col.SourceField, StringComparison.OrdinalIgnoreCase));
            if (srcCol is null)
            {
                return desc;
            }
            return desc with
            {
                ExpressionBaseColumnName = srcCol.Name,
                ExpressionBaseTableName = col.SourceTable,
                PropertyIsAutoIncrementOverride = srcCol.IsAutoNumber,
                OriginColumnPhysicalNumber = srcCol.PhysicalNumber,
                OriginSourceIndex = ResolveOriginSourceIndex(sources, col.SourceTable),
            };
        }
        if (col.Origin != ColumnOrigin.Expression)
        {
            return desc;
        }
        if (!string.IsNullOrEmpty(col.SourceTable) && !string.IsNullOrEmpty(col.SourceField))
        {
            if (resolveTable is null)
            {
                return desc;
            }
            TableDefinition? tbl = resolveTable(col.SourceTable);
            ColumnDescriptor? srcCol = tbl?.Columns.FirstOrDefault(
                c => string.Equals(c.Name, col.SourceField, StringComparison.OrdinalIgnoreCase));
            if (srcCol is null)
            {
                return desc;
            }
            return desc with
            {
                ExpressionBaseColumnName = srcCol.Name,
                ExpressionBaseTableName = col.SourceTable,
                OriginColumnPhysicalNumber = srcCol.PhysicalNumber,
                OriginSourceIndex = ResolveOriginSourceIndex(sources, col.SourceTable),
            };
        }
        // Same-table multi-column expression: SqlBinder leaves SourceTable/SourceField null (whereas constants,
        // aggregates, DISTINCT computed columns, and subquery expressions set them to "").
        if (allowSameTableMultiColServerOrigin
            && col.SourceTable is null
            && col.SourceField is null
            && !col.IsScalarSubquery
            && !col.IsGroupExpressionKey
            && sources is { Count: 1 }
            && !string.IsNullOrEmpty(sources[0].TableName))
        {
            return desc with { ServerOnlyBaseTableName = sources[0].TableName };
        }
        return desc;
    }

    /// <summary>
    /// Exact recorded ADO metadata for bare SQL aggregates (r-ado-1b/fields-meta-expressions calls 495-567,
    /// r-fix-wire-ado/fields-meta-decimal-expressions calls 436-670, r-q53-conv-abspos-subq-loc/subq-grp-decagg-ado-accdb,
    /// evidence/r-q82-ready-gate/ado-aggregate-metadata-and-advarchar-param-accdb 8045641c6c.a1 calls 24, 32, 40, 49):
    /// Count/Sum/Min/Max/First carry adFldUnknownUpdatable (122/106/234), Avg/StDev/Var/StDevP/VarP carry 114,
    /// Min(Text) is adVarWChar(255) with Attr=106, First(Memo) is adLongVarWChar with Attr=234, and Decimal aggregates
    /// report adNumeric(131), DefinedSize=19 with Sum (28,s), Avg (28,10) for (18,4), and Min/Max/First/Last (p,s).
    /// </summary>
    private static AdoFieldDescriptor FromAggregateColumn(ResultColumn col, int? daoType, string? typeOpen)
    {
        if (daoType is null)
        {
            return Refused(
                col.Name,
                typeOpen ?? "NotModelled.AdoAggregateFieldMetadata",
                $"ADO Field metadata for aggregate column '{col.Name}', whose type is not identified");
        }
        return (col.Aggregate, daoType.Value) switch
        {
            (ResultAggregateKind.CountRows or ResultAggregateKind.Count, 4) =>
                new(col.Name, 3, 4, 10, 255, AttrBaseFixedNullable, false, null, -1),
            // r-q-wire/thread-ado-data-read-main-sta & -new-mta (#N/#MX) and
            // evidence/r-q82-ready-gate/ado-aggregate-metadata-and-advarchar-param-accdb 8045641c6c.a1 calls 24[7], 32[7]:
            // Max(LngVal) on Long (4) -> adInteger(3), DefinedSize=4, Prec=10, Scale=255, Attr=122.
            (ResultAggregateKind.Min or ResultAggregateKind.Max, 4) =>
                new(col.Name, 3, 4, 10, 255, AttrBaseFixedNullable, false, null, -1),
            // evidence/r-q82-ready-gate/ado-aggregate-metadata-and-advarchar-param-accdb 8045641c6c.a1 calls 24[6], 32[6]:
            // Min(CurVal) on Currency (5) -> adCurrency(6), DefinedSize=8, Prec=19, Scale=255, Attr=122.
            (ResultAggregateKind.Min, 5) =>
                new(col.Name, 6, 8, 19, 255, AttrBaseFixedNullable, false, null, -1),
            // evidence/r-q82-ready-gate/ado-aggregate-metadata-and-advarchar-param-accdb 8045641c6c.a1 calls 24[0], 24[1], 32[0], 32[1], 40[1], 40[2], 49[1], 49[2]:
            // Min/Max(DblVal) on Double (7) -> adDouble(5), DefinedSize=8, Prec=15, Scale=255, Attr=122.
            (ResultAggregateKind.Min or ResultAggregateKind.Max, 7) =>
                new(col.Name, 5, 8, 15, 255, AttrBaseFixedNullable, false, null, -1),
            (ResultAggregateKind.Sum, 7) =>
                new(col.Name, 5, 8, 15, 255, AttrBaseFixedNullable, false, null, -1),
            (ResultAggregateKind.Sum, 5) =>
                new(col.Name, 6, 8, 19, 255, AttrBaseFixedNullable, false, null, -1),
            (ResultAggregateKind.Sum, 20) when col.DecimalPrecision is byte sp && col.DecimalScale is byte ss =>
                new(col.Name, 131, 19, sp, ss, AttrBaseFixedNullable, false, null, -1, DecimalActualSize19OnServer: true),
            (ResultAggregateKind.Avg, 7) =>
                new(col.Name, 5, 8, 15, 255, AttrExprFixed, false, null, -1),
            (ResultAggregateKind.Avg, 20) when col.DecimalPrecision is byte ap && col.DecimalScale is byte aScale =>
                new(col.Name, 131, 19, ap, aScale, AttrExprFixed, false, null, -1, DecimalActualSize19OnServer: false),
            // evidence/r-q82-ready-gate/ado-aggregate-metadata-and-advarchar-param-accdb 8045641c6c.a1 calls 24[2], 24[3], 24[4], 24[5], 32[2], 32[3], 32[4], 32[5], 40[3], 40[4], 49[3], 49[4]:
            // StDev/Var/StDevP/VarP(DblVal) on Double (7) -> adDouble(5), DefinedSize=8, Prec=15, Scale=255, Attr=114.
            (ResultAggregateKind.StDev or ResultAggregateKind.Var or ResultAggregateKind.StDevP or ResultAggregateKind.VarP, 7) =>
                new(col.Name, 5, 8, 15, 255, AttrExprFixed, false, null, -1),
            (ResultAggregateKind.Min or ResultAggregateKind.Max, 10) =>
                new(col.Name, 202, 255, 255, 255, AttrBaseVarNullable, false, null, -1),
            (ResultAggregateKind.Min or ResultAggregateKind.Max, 8) =>
                new(col.Name, 7, 8, 255, 255, AttrBaseFixedNullable, false, null, -1),
            // r-q47-bigint-expr-edges/bi-select-aggregates-dao-ado-accdb #123[0..1], #134[1..2]: MIN/MAX(BIGINT) -> adBigInt(20), DefinedSize=8, Attr=106.
            (ResultAggregateKind.Min or ResultAggregateKind.Max, 16) =>
                new(col.Name, 20, 8, 255, 255, AttrBaseVarNullable, false, null, -1),
            // r-q49-dt2-draftprops/dt2-select-aggregates-dao-ado-accdb #96[1..2], #109[0..1]: MIN/MAX(DATETIME2) -> adDBTimeStamp(135), DefinedSize=42, Attr=106.
            (ResultAggregateKind.Min or ResultAggregateKind.Max, 26) =>
                new(col.Name, 135, 42, 255, 255, AttrBaseVarNullable, false, null, -1),
            (ResultAggregateKind.Min or ResultAggregateKind.Max or ResultAggregateKind.First or ResultAggregateKind.Last, 20)
                when col.DecimalPrecision is byte mp && col.DecimalScale is byte ms =>
                new(col.Name, 131, 19, mp, ms, AttrBaseFixedNullable, false, null, -1, DecimalActualSize19OnServer: true),
            (ResultAggregateKind.First or ResultAggregateKind.Last, 12) =>
                new(col.Name, 203, 536870910, 255, 255, AttrBaseLongNullable, false, null, -1),
            _ => Refused(
                col.Name,
                "NotModelled.AdoAggregateFieldMetadata",
                $"ADO Field metadata for aggregate {col.Aggregate} of DAO type {daoType} ('{col.Name}') is not recorded"),
        };
    }

    private static AdoFieldDescriptor FromComplexChildColumn(
        ResultColumn col,
        int? daoType,
        Func<string, string, ComplexColumnInfo?>? resolveComplexColumn)
    {
        ComplexColumnInfo? cxInfo = null;
        string propName = "";
        if (resolveComplexColumn is not null
            && !string.IsNullOrEmpty(col.SourceTable)
            && !string.IsNullOrEmpty(col.SourceField))
        {
            int dot = col.SourceField.IndexOf('.');
            if (dot > 0)
            {
                cxInfo = resolveComplexColumn(col.SourceTable, col.SourceField[..dot]);
                propName = col.SourceField[(dot + 1)..];
            }
        }

        if (cxInfo?.DaoComplexType == 109
            && string.Equals(propName, "Value", StringComparison.OrdinalIgnoreCase)
            && daoType == 10)
        {
            // evidence/r-cplx-rebuild/read-cx-ado (f6ba571307.a1) calls 42-43 (a3): Tags.Value reports adVarWChar (202).
            return new(col.Name, 202, col.Size is int mvSz and > 0 ? mvSz : 255, 255, 255, AttrBaseVarNullable, false, null, -1, IsComplexChildValue: true);
        }

        if (cxInfo?.DaoComplexType == 101
            && (string.Equals(propName, "FileName", StringComparison.OrdinalIgnoreCase)
                || string.Equals(propName, "FileType", StringComparison.OrdinalIgnoreCase))
            && daoType == 10)
        {
            // evidence/r-cplx-rebuild/read-cx-ado (f6ba571307.a1) calls 46-47 (a4): Att.FileName and Att.FileType report adVarWChar (202).
            return new(col.Name, 202, col.Size is int attSz and > 0 ? attSz : 255, 255, 255, AttrBaseVarNullable, false, null, -1, IsComplexChildValue: true);
        }

        if (cxInfo?.DaoComplexType == 101
            && string.Equals(propName, "FileData", StringComparison.OrdinalIgnoreCase)
            && daoType == 11)
        {
            // evidence/r-cplx-rebuild/read-cx-ado (f6ba571307.a1) calls 46-47 (a4): Att.FileData reports adLongVarBinary (205).
            return new(col.Name, 205, 1073741823, 255, 255, AttrBaseLongNullable, false, null, -1, IsComplexChildValue: true);
        }

        return Refused(
            col.Name,
            "NotModelled.AdoComplexChildField",
            $"ADO Field metadata for complex child column '{col.SourceField ?? col.Name}' (DAO complex type {cxInfo?.DaoComplexType?.ToString() ?? "unidentified"}) is not recorded")
            with
        { IsComplexChildValue = true };
    }

    private static AdoFieldDescriptor Refused(string name, string predicate, string detail) =>
        new(name, 0, 0, 255, 255, 0, false, null, -1, MetadataRefusal: Failure.NotModelled(predicate, detail));

    /// <summary>Descriptor for the single column returned by <c>SELECT @@IDENTITY [AS alias]</c> (r-str-ado-act/ado-execute-action #25-30; evidence/r-q83-ready-gate/select-identity-dao-and-ado-accdb 30b822f478.a1 calls 67, 75, 83, 90, 98, 106).</summary>
    public static AdoFieldDescriptor IdentityColumn(string name = "Expr1000") =>
        new(name, 3, 4, 10, 255, AttrExprFixed, false, null, -1);
}

/// <summary>
/// Converts native ISAM / SQL values to ADO VARIANT cells and computes <c>Field.ActualSize</c>
/// (r-ado-1b/fields-meta-mdb, fields-meta-expressions, r-oledb-odbc/buffer-typed-server, qualified.md).
/// </summary>
internal static unsafe class AdoFieldValues
{
    /// <summary>
    /// Project a borrowed <see cref="TextFieldRead"/> directly into an ADO <see cref="OwnedVariant"/> without an
    /// intermediate managed <see cref="string"/> (D-STRING-1, RQ-PERF-01, The Plan §3.2, perf-text-borrowed-consumers).
    /// Null, calculated text, and non-text fallbacks delegate to <see cref="FromNative"/>.
    /// </summary>
    public static OwnedVariant? FromTextRead(TextFieldRead text, AdoFieldDescriptor desc, bool isClientCursor, out Failure? refusal)
    {
        if (text.HasText)
        {
            refusal = null;
            nint bstr = Bstrs.FromUnits(text.Shape.Units, text, static (dest, t) => t.DecodeInto(dest));
            try
            {
                return OwnedVariant.Adopt(new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = bstr });
            }
            catch
            {
                Bstrs.Free(bstr);
                throw;
            }
        }
        return FromNative(text.Result.Value, desc, isClientCursor, out refusal);
    }

    /// <summary>
    /// Project a borrowed <see cref="TextFieldRead"/> directly into an inline <see cref="CallResult"/> owned BSTR
    /// without allocating a managed <see cref="string"/> or <see cref="OwnedVariant"/> (D-STRING-1, RQ-PERF-01,
    /// The Plan §3.2, perf-text-borrowed-consumers).
    /// </summary>
    public static CallResult CallResultFromTextRead(TextFieldRead text, AdoFieldDescriptor desc, bool isClientCursor, out Failure? refusal)
    {
        if (text.HasText)
        {
            refusal = null;
            return CallResult.OfOwnedBstr(Bstrs.FromUnits(text.Shape.Units, text, static (dest, t) => t.DecodeInto(dest)));
        }
        return CallResultFromNative(text.Result.Value, desc, isClientCursor, out refusal);
    }

    /// <summary>
    /// Project a raw <see cref="NativeValue"/> into an inline <see cref="CallResult"/> for scalars and BSTRs,
    /// avoiding <see cref="OwnedVariant"/> allocations on per-row ADO reads (D-STRING-1, The Plan §3.2).
    /// </summary>
    public static CallResult CallResultFromNative(NativeValue v, AdoFieldDescriptor desc, bool isClientCursor, out Failure? refusal)
    {
        refusal = null;
        switch (v.Kind)
        {
            case NativeKind.Null:
                return CallResult.OfScalar(VarType.Null, 0);
            case NativeKind.Boolean:
                return desc.AdoType == 2
                    ? CallResult.OfScalar(VarType.I2, v.Boolean ? (ushort)0xFFFF : 0)
                    : CallResult.OfScalar(VarType.Bool, v.Boolean ? 0xFFFF : 0);
            case NativeKind.Byte:
                return isClientCursor
                    ? CallResult.OfScalar(VarType.UI1, (byte)v.Integer)
                    : CallResult.OfScalar(VarType.I2, (byte)v.Integer);
            case NativeKind.Integer:
                return CallResult.OfScalar(VarType.I2, (ushort)(short)v.Integer);
            case NativeKind.Long:
                return CallResult.OfScalar(VarType.I4, (uint)(int)v.Integer);
            case NativeKind.Currency:
                return CallResult.OfScalar(VarType.Currency, v.Integer);
            case NativeKind.Single:
                return CallResult.OfScalar(VarType.R4, (uint)v.Bits);
            case NativeKind.Double:
                return CallResult.OfScalar(VarType.R8, (long)v.Bits);
            case NativeKind.DateTime:
                return CallResult.OfScalar(VarType.Date, (long)v.Bits);
            case NativeKind.Text:
                {
                    string s = v.Text ?? "";
                    return CallResult.OfOwnedBstr(Bstrs.FromUnits(s.Length, s, static (dest, str) => str.AsSpan().CopyTo(dest)));
                }
            default:
                {
                    OwnedVariant? ov = FromNative(v, desc, isClientCursor, out refusal);
                    return ov is null ? default : CallResult.Of(ov);
                }
        }
    }

    /// <summary>
    /// Project a <see cref="NativeVariant"/> produced by <see cref="SelectCursor.Read"/> into an inline
    /// <see cref="CallResult"/> for scalars and BSTRs without allocating an <see cref="OwnedVariant"/> per cell
    /// (D-STRING-1, The Plan §3.2, perf-text-borrowed-consumers).
    /// </summary>
    public static CallResult CallResultFromSqlVariant(in NativeVariant v, AdoFieldDescriptor desc, bool isClientCursor, out Failure? refusal)
    {
        refusal = null;
        switch ((VarType)v.Vt)
        {
            case VarType.Empty:
                return CallResult.OfScalar(VarType.Empty, 0);
            case VarType.Null:
                return CallResult.OfScalar(VarType.Null, 0);
            case VarType.Bool:
                {
                    bool b = (short)v.Int64 != 0;
                    return desc.AdoType == 2
                        ? CallResult.OfScalar(VarType.I2, b ? (ushort)0xFFFF : 0)
                        : CallResult.OfScalar(VarType.Bool, b ? 0xFFFF : 0);
                }
            case VarType.UI1:
                {
                    byte val = (byte)v.Int64;
                    return isClientCursor
                        ? CallResult.OfScalar(VarType.UI1, val)
                        : CallResult.OfScalar(VarType.I2, val);
                }
            case VarType.I2:
                return CallResult.OfScalar(VarType.I2, (ushort)(short)v.Int64);
            case VarType.I4:
                return CallResult.OfScalar(VarType.I4, (uint)(int)v.Int64);
            case VarType.Currency:
                return CallResult.OfScalar(VarType.Currency, v.Int64);
            case VarType.R4:
                return CallResult.OfScalar(VarType.R4, (uint)(int)v.Int64);
            case VarType.R8:
                return CallResult.OfScalar(VarType.R8, v.Int64);
            case VarType.Date:
                return CallResult.OfScalar(VarType.Date, v.Int64);
            case VarType.Bstr:
                if (desc.AdoType == 135)
                {
                    // r-q49-dt2-draftprops/dt2-ado-addnew-edit-accdb #210[0].1[1].1, dt2-params-ado-cmd-accdb, dt2-select-aggregates-dao-ado-accdb:
                    // ACE OLE DB fails 0x80040E21 on IID_IRowset when reading any non-Null DATETIME2 value through ADO Field.Value.
                    refusal = AdoSqlErrors.DateTime2ReadFailure().ComFailure;
                    return default;
                }
                return CallResult.OfOwnedBstr(v.Pointer == 0
                    ? Bstrs.FromUnits(0, 0, static (_, _) => { })
                    : Bstrs.FromBytes(Bstrs.Bytes(v.Pointer)));
            default:
                {
                    OwnedVariant? ov = FromSqlVariant(v, desc, isClientCursor, out refusal);
                    return ov is null ? default : CallResult.Of(ov);
                }
        }
    }

    /// <summary>
    /// Project an existing materialized <see cref="OwnedVariant"/> (from <see cref="MemoryRowSource"/> or
    /// <see cref="ClientBatchRowSource"/>) into an inline <see cref="CallResult"/> for scalars and BSTRs without
    /// allocating a cloned <see cref="OwnedVariant"/> per read (D-STRING-1, The Plan §3.2).
    /// </summary>
    public static CallResult CallResultFromOwnedVariant(OwnedVariant source, bool preserveReference)
    {
        NativeVariant* cell = source.Pointer;
        var vt = (VarType)cell->Vt;
        switch (vt)
        {
            case VarType.Empty:
            case VarType.Null:
            case VarType.Bool:
            case VarType.UI1:
            case VarType.I2:
            case VarType.I4:
            case VarType.UI4:
            case VarType.I8:
            case VarType.Currency:
            case VarType.R4:
            case VarType.R8:
            case VarType.Date:
                return CallResult.OfScalar(vt, cell->Int64);
            case VarType.Bstr:
                return cell->Pointer == 0
                    ? CallResult.OfOwnedBstr(0)
                    : CallResult.OfOwnedBstr(Bstrs.FromBytes(Bstrs.Bytes(cell->Pointer)));
            default:
                return CallResult.Of(preserveReference ? source.CopyPreservingReference() : Clone(source));
        }
    }

    /// <summary>
    /// Project a raw <see cref="NativeValue"/> (from <see cref="IRecordCursor"/>) into an ADO <see cref="OwnedVariant"/>.
    /// Applies ACE's recorded ADO rules:
    /// - Byte: <c>VT_I2</c> on server cursor, <c>VT_UI1</c> on client cursor (r-ado-1b/fields-meta-mdb, qualified.md).
    /// - Guid: uppercase braced <c>"{XXXXXXXX-XXXX-XXXX-XXXX-XXXXXXXXXXXX}"</c> (r-oledb-odbc/buffer-typed-server #415-416).
    /// - Binary/OLE: <c>VT_ARRAY|VT_UI1</c>, or <c>Null</c> when empty (r-ado-1b/fields-meta-mdb).
    /// - Decimal Precision 38 Scale 0: ACE's Lo32-&gt;Mid32 shift quirk (r-ado-1b/fields-meta-mdb #202, qualified.md).
    /// </summary>
    public static OwnedVariant? FromNative(NativeValue v, AdoFieldDescriptor desc, bool isClientCursor, out Failure? refusal)
    {
        refusal = null;
        switch (v.Kind)
        {
            case NativeKind.Null:
                return OwnedVariant.Null();
            case NativeKind.Boolean:
                return desc.AdoType == 2
                    ? OwnedVariant.FromInt16(v.Boolean ? (short)-1 : (short)0)
                    : OwnedVariant.FromBoolean(v.Boolean);
            case NativeKind.Byte:
                return isClientCursor
                    ? OwnedVariant.FromByte((byte)v.Integer)
                    : OwnedVariant.FromInt16((short)(byte)v.Integer);
            case NativeKind.Integer:
                return OwnedVariant.FromInt16((short)v.Integer);
            case NativeKind.Long:
                return OwnedVariant.FromInt32((int)v.Integer);
            case NativeKind.Currency:
                return OwnedVariant.FromCurrency(v.Integer);
            case NativeKind.Single:
                return OwnedVariant.FromSingle(BitConverter.Int32BitsToSingle((int)v.Bits));
            case NativeKind.Double:
                return OwnedVariant.FromDouble(BitConverter.Int64BitsToDouble((long)v.Bits));
            case NativeKind.DateTime:
                return OwnedVariant.FromDate(BitConverter.Int64BitsToDouble((long)v.Bits));
            case NativeKind.Text:
                return OwnedVariant.FromText(v.Text ?? "");
            case NativeKind.Binary:
                return v.Bytes is { Length: > 0 } bytes ? ByteArray(bytes) : OwnedVariant.Null();
            case NativeKind.LongBinary:
                // r-wire/ado-command-parameters #461/#632: non-null 0-byte LongBinary reads back as empty [0+0] byte array on client cursor;
                // SQL NULL rows are NativeKind.Null and still return VT_NULL (r-ado-1b/fields-meta-mdb, r-wire/ado-getrows-tags #296).
                return v.Bytes is { Length: > 0 } longBytes
                    ? ByteArray(longBytes)
                    : isClientCursor && v.Bytes is not null
                        ? ByteArray([])
                        : OwnedVariant.Null();
            case NativeKind.Guid:
                return OwnedVariant.FromText(new Guid(v.Bytes!).ToString("B").ToUpperInvariant());
            case NativeKind.Decimal:
                return FromNativeDecimal(v.Decimal, desc, isClientCursor, out refusal);
            case NativeKind.BigInt:
                // r-q47-bigint-expr-edges/bi-params-ado-cmd-accdb, bi-select-aggregates-dao-ado-accdb, bi-select-arith-dao-ado-accdb:
                // ACE OLE DB surfaces adBigInt (20) Field.Value as scale-0 VT_DECIMAL.
                return FromInt64AsDecimal(v.Integer);
            case NativeKind.ExtendedDateTime:
                if (v.Bytes is { Length: ExtendedDateTimeCodec.PayloadBytes } dt2Bytes)
                {
                    if (ExtendedDateTimeCodec.TryDecode(dt2Bytes, out ExtendedDateTimeValue dt2))
                    {
                        if (isClientCursor && dt2.TryToOleDate(out double oaDate))
                        {
                            return OwnedVariant.FromDate(oaDate);
                        }
                    }
                    else
                    {
                        // Non-ASCII 42-byte DATETIME2 readback is recorded only on forward-only server SelectRowSource
                        // (evidence/r-q49-dt2-draftprops/dt2-ado-addnew-edit-accdb 312634245f.a2 #210[2..7].1[1].1);
                        // KeysetRowSource, TableRowSource, and client-cursor readback of non-ASCII DATETIME2 are unrecorded.
                        refusal = Failure.NotModelled(
                            "NotModelled.AdoCorruptDateTime2Read",
                            $"ADO {(isClientCursor ? "client" : "server")} cursor read of non-ASCII DATETIME2 column '{desc.Name}' is not recorded");
                        return null;
                    }
                }
                // r-q49-dt2-draftprops/dt2-ado-addnew-edit-accdb #210[0].1[1].1, dt2-params-ado-cmd-accdb, dt2-select-aggregates-dao-ado-accdb:
                // ACE OLE DB fails 0x80040E21 on IID_IRowset when reading any non-Null DATETIME2 value through ADO Field.Value
                // on server cursors (or when outside OLE Automation DATE range on client cursors).
                refusal = AdoSqlErrors.DateTime2ReadFailure().ComFailure;
                return null;
            default:
                refusal = Failure.NotImplemented($"ADO Field.Value of native kind {v.Kind}");
                return null;
        }
    }

    private static OwnedVariant FromInt64AsDecimal(long value)
    {
        bool negative = value < 0;
        ulong magnitude = negative
            ? unchecked((ulong)(-(value + 1)) + 1UL)
            : (ulong)value;
        return OwnedVariant.FromDecimal(new DecimalValue(0, negative, 0, magnitude));
    }

    private static OwnedVariant? FromNativeDecimal(NativeDecimal d, AdoFieldDescriptor desc, bool isClientCursor, out Failure? refusal)
    {
        refusal = null;
        if (desc.IsBaseTableColumn && desc.BaseColumn is { CalculatedResultType: null, NumericPrecision: 38, NumericScale: 0 })
        {
            // r-ado-1b/fields-meta-mdb #202, 21[2].1[14].0 (server cursor preserves stored -0 sign 0x80) vs
            // r-ado-1b/fields-meta-mdb 32[2].1[14].0, r-str-ado-act/ado-rs-read-close 17[3].1[9].0, and
            // r-wire/ado-getrows-tags #139 (client Cursor Engine normalizes zero Decimal to positive sign 0x00
            // and shifts 96-bit Precision-38 Scale-0 payloads left by 32 bits: Hi32 <- Mid32, Mid32 <- Lo32, Lo32 <- 0).
            if (isClientCursor && (d.Magnitude >> 96) == UInt128.Zero)
            {
                uint outHi32 = (uint)(d.Low64 >> 32);
                ulong outLow64 = (d.Low64 & 0xFFFF_FFFFUL) << 32;
                bool negative = d.Negative && (outHi32 != 0 || outLow64 != 0);
                return OwnedVariant.FromDecimal(new DecimalValue(0, negative, outHi32, outLow64));
            }
            if (!isClientCursor && (d.Magnitude >> 96) == UInt128.Zero)
            {
                // evidence/r-dec-read/{accdb,mdb}-daofield-{dao-put,sql-literal} (calls 204-205, 207 / 115-116, 118):
                // server cursor Precision-38 Scale-0 Decimal preserves High32 and negative sign (including -0), shifts
                // Lo32 into Mid32, and zeroes Lo32 (dropping Mid32).
                return OwnedVariant.FromDecimal(new DecimalValue(0, d.Negative, d.High32, (d.Low64 & 0xFFFF_FFFFUL) << 32));
            }
            refusal = Failure.NotModelled(
                "NotModelled.AdoPrecision38Decimal",
                $"ADO Field.Value of Precision-38 Decimal exceeding 96 bits (Magnitude={d.Magnitude}) is not recorded");
            return null;
        }
        if (desc.IsBaseTableColumn && desc.BaseColumn is { CalculatedResultType: null, NumericPrecision: > 28 })
        {
            refusal = Failure.NotModelled(
                "NotModelled.AdoHighPrecisionDecimal",
                $"ADO Field.Value of Decimal with Precision={desc.BaseColumn.NumericPrecision}, Scale={desc.BaseColumn.NumericScale} (not recorded)");
            return null;
        }
        if (!d.FitsAutomation)
        {
            refusal = Failure.NotImplemented($"ADO Field.Value of a Decimal beyond VT_DECIMAL ({d.Magnitude} at scale {d.Scale})");
            return null;
        }
        return OwnedVariant.FromDecimal(new DecimalValue(d.Scale, d.Negative, d.High32, d.Low64));
    }

    /// <summary>Project a <see cref="NativeVariant"/> produced by <see cref="SelectCursor.Read"/> into an ADO <see cref="OwnedVariant"/>.</summary>
    public static OwnedVariant? FromSqlVariant(in NativeVariant v, AdoFieldDescriptor desc, bool isClientCursor, out Failure? refusal)
    {
        refusal = null;
        switch ((VarType)v.Vt)
        {
            case VarType.Empty:
                return OwnedVariant.Empty();
            case VarType.Null:
                return OwnedVariant.Null();
            case VarType.Bool:
                {
                    bool b = (short)v.Int64 != 0;
                    return desc.AdoType == 2
                        ? OwnedVariant.FromInt16(b ? (short)-1 : (short)0)
                        : OwnedVariant.FromBoolean(b);
                }
            case VarType.UI1:
                {
                    byte val = (byte)v.Int64;
                    return isClientCursor ? OwnedVariant.FromByte(val) : OwnedVariant.FromInt16(val);
                }
            case VarType.I2:
                return OwnedVariant.FromInt16((short)v.Int64);
            case VarType.I4:
                return OwnedVariant.FromInt32((int)v.Int64);
            case VarType.I8:
                // r-q47-bigint-expr-edges/bi-select-aggregates-dao-ado-accdb #125, bi-select-arith-dao-ado-accdb #156, bi-params-ado-cmd-accdb #88:
                // ACE OLE DB surfaces adBigInt (20) Field.Value as scale-0 VT_DECIMAL.
                if (desc.AdoType == 20)
                {
                    return FromInt64AsDecimal(v.Int64);
                }
                refusal = Failure.NotModelled(
                    "NotModelled.AdoSqlInt64FieldType",
                    $"ADO Field.Value of SQL VT_I8 for ADO field type {desc.AdoType} ('{desc.Name}') is not recorded");
                return null;
            case VarType.Currency:
                return OwnedVariant.FromCurrency(v.Int64);
            case VarType.R4:
                return OwnedVariant.FromSingle(BitConverter.Int32BitsToSingle((int)v.Int64));
            case VarType.R8:
                return OwnedVariant.FromDouble(v.Double);
            case VarType.Date:
                return OwnedVariant.FromDate(v.Double);
            case VarType.Bstr:
                if (desc.AdoType == 135)
                {
                    // r-q49-dt2-draftprops/dt2-ado-addnew-edit-accdb #210[0].1[1].1, dt2-params-ado-cmd-accdb, dt2-select-aggregates-dao-ado-accdb:
                    // ACE OLE DB fails 0x80040E21 on IID_IRowset when reading any non-Null DATETIME2 value through ADO Field.Value.
                    refusal = AdoSqlErrors.DateTime2ReadFailure().ComFailure;
                    return null;
                }
                return v.Pointer == 0 ? OwnedVariant.FromText("") : OwnedVariant.FromText(Bstrs.Chars(v.Pointer));
            case VarType.Decimal:
                {
                    OwnedVariant adopted = OwnedVariant.Adopt(v);
                    if (isClientCursor && desc.AdoType == 131 && desc.NumericScale <= 28)
                    {
                        DecimalValue dv = adopted.AsDecimal();
                        if (dv.Scale > desc.NumericScale)
                        {
                            // r-fix-wire-ado/fields-meta-decimal-expressions #282 (x7c Avg(N)): client CursorLocation=3
                            // rounds VT_DECIMAL values whose runtime scale exceeds column NumericScale down to NumericScale.
                            decimal rounded = decimal.Round(dv.ToDecimal(), desc.NumericScale, MidpointRounding.AwayFromZero);
                            adopted.Dispose();
                            return OwnedVariant.FromDecimal(DecimalValue.FromDecimal(rounded));
                        }
                    }
                    return adopted;
                }
            case VarType.Array | VarType.UI1:
                {
                    if (desc.AdoType is not (204 or 205))
                    {
                        refusal = Failure.NotModelled(
                            "NotModelled.AdoSqlBinaryFieldType",
                            $"ADO Field.Value of SQL VT_ARRAY|VT_UI1 for ADO field type {desc.AdoType} ('{desc.Name}') is not recorded");
                        return null;
                    }
                    nint psa = v.Pointer;
                    if (psa == 0)
                    {
                        refusal = Failure.NotModelled(
                            "NotModelled.AdoSqlBinaryNullArray",
                            $"ADO Field.Value of null SQL VT_ARRAY|VT_UI1 SAFEARRAY for '{desc.Name}' is not recorded");
                        return null;
                    }
                    (int Lower, int Count)[] shape = SafeArrays.Shape(psa);
                    if (shape.Length != 1 || shape[0].Lower != 0 || shape[0].Count <= 0)
                    {
                        refusal = Failure.NotModelled(
                            "NotModelled.AdoSqlBinaryArrayShape",
                            $"ADO Field.Value of SQL VT_ARRAY|VT_UI1 with shape dims={shape.Length}, lower={(shape.Length > 0 ? shape[0].Lower : 0)}, count={(shape.Length > 0 ? shape[0].Count : 0)} for '{desc.Name}' is not recorded");
                        return null;
                    }
                    int count = shape[0].Count;
                    nint copy = SafeArrays.Create(VarType.UI1, (0, count));
                    new ReadOnlySpan<byte>(SafeArrays.ElementPointer(psa, 0), count)
                        .CopyTo(new Span<byte>(SafeArrays.ElementPointer(copy, 0), count));
                    return OwnedVariant.TakeArray(copy, VarType.UI1);
                }
            default:
                refusal = Failure.NotImplemented($"ADO Field.Value of SQL variant type {(VarType)v.Vt}");
                return null;
        }
    }

    /// <summary>Deep-copy an <see cref="OwnedVariant"/> so a materialized client snapshot or returned Value owns its own payload.</summary>
    public static OwnedVariant Clone(OwnedVariant source)
    {
        if (!TryClone(source, out OwnedVariant? cloned, out Failure? refusal))
        {
            throw new InvalidOperationException(refusal!.Description);
        }
        return cloned!;
    }

    /// <summary>
    /// Deep-copy an <see cref="OwnedVariant"/>, refusing non-1D <c>VT_ARRAY | VT_UI1</c> payloads with
    /// <c>NotModelled.AdoFieldBinaryRank</c> instead of indexing <c>shape[0]</c> blindly (II-02, II-12 §18).
    /// </summary>
    public static bool TryClone(OwnedVariant source, out OwnedVariant? cloned, out Failure? refusal)
    {
        refusal = null;
        NativeVariant* cell = source.Pointer;
        switch ((VarType)cell->Vt)
        {
            case VarType.Empty:
                cloned = OwnedVariant.Empty();
                return true;
            case VarType.Null:
                cloned = OwnedVariant.Null();
                return true;
            case VarType.Bool:
                cloned = OwnedVariant.FromBoolean((short)cell->Int64 != 0);
                return true;
            case VarType.UI1:
                cloned = OwnedVariant.FromByte((byte)cell->Int64);
                return true;
            case VarType.I2:
                cloned = OwnedVariant.FromInt16((short)cell->Int64);
                return true;
            case VarType.I4:
                cloned = OwnedVariant.FromInt32((int)cell->Int64);
                return true;
            case VarType.UI4:
                cloned = source.CopyPreservingReference();
                return true;
            case VarType.I8:
                cloned = OwnedVariant.FromInt64(cell->Int64);
                return true;
            case VarType.Currency:
                cloned = OwnedVariant.FromCurrency(cell->Int64);
                return true;
            case VarType.R4:
                cloned = OwnedVariant.FromSingle(BitConverter.Int32BitsToSingle((int)cell->Int64));
                return true;
            case VarType.R8:
                cloned = OwnedVariant.FromDouble(cell->Double);
                return true;
            case VarType.Date:
                cloned = OwnedVariant.FromDate(cell->Double);
                return true;
            case VarType.Decimal:
                cloned = OwnedVariant.FromDecimal(source.AsDecimal());
                return true;
            case VarType.Bstr:
                cloned = cell->Pointer == 0 ? OwnedVariant.NullBstr() : OwnedVariant.FromText(Bstrs.Chars(cell->Pointer));
                return true;
            case VarType.Array | VarType.UI1:
                {
                    nint psa = cell->Pointer;
                    if (psa == 0)
                    {
                        cloned = OwnedVariant.Null();
                        return true;
                    }
                    (int Lower, int Count)[] shape = SafeArrays.Shape(psa);
                    if (shape.Length != 1)
                    {
                        cloned = null;
                        refusal = Failure.NotModelled(
                            "NotModelled.AdoFieldBinaryRank",
                            $"ADO binary field clone with {shape.Length}-dimensional byte SAFEARRAY is not recorded");
                        return false;
                    }
                    (int lower, int count) = shape[0];
                    if (count < 0)
                    {
                        cloned = OwnedVariant.Null();
                        return true;
                    }
                    // II-12 / W-09 / R-ADO-1 (BUG-CRB-035): preserve valid 0-element VT_ARRAY|VT_UI1
                    // (including lower bound) instead of collapsing empty binary payloads to VT_NULL.
                    nint copy = SafeArrays.Create(VarType.UI1, (lower, count));
                    if (count > 0)
                    {
                        new ReadOnlySpan<byte>(SafeArrays.ElementPointer(psa, lower), count)
                            .CopyTo(new Span<byte>(SafeArrays.ElementPointer(copy, lower), count));
                    }
                    cloned = OwnedVariant.TakeArray(copy, VarType.UI1);
                    return true;
                }
            default:
                throw new InvalidOperationException($"Unsupported cloned ADO variant type {(VarType)cell->Vt}.");
        }
    }

    /// <summary>
    /// Compute <c>Field.ActualSize</c> for <paramref name="value"/> (r-ado-1b/fields-meta-mdb, fields-meta-expressions,
    /// r-fix-wire-ado/fields-meta-decimal-expressions):
    /// 0 for Null or empty string, character byte length (<c>chars * 2</c>) for text/memo, byte length for binary/OLE,
    /// 19 for client-cursor Decimal and server-cursor base-table / Sum / Min / Max Decimal, 16 for other server-cursor
    /// Decimal expressions, and fixed byte width for fixed types.
    /// </summary>
    public static int ActualSizeOf(OwnedVariant value, AdoFieldDescriptor desc, bool isClientCursor)
    {
        if (!TryActualSizeOf(value, desc, isClientCursor, out int actualSize, out Failure? refusal))
        {
            throw new InvalidOperationException(refusal!.Description);
        }
        return actualSize;
    }

    /// <summary>
    /// Compute <c>Field.ActualSize</c> for <paramref name="value"/>, refusing non-1D <c>VT_ARRAY | VT_UI1</c> payloads
    /// with <c>NotModelled.AdoFieldBinaryRank</c> instead of indexing <c>shape[0]</c> blindly (II-02, II-12 §18).
    /// </summary>
    public static bool TryActualSizeOf(OwnedVariant value, AdoFieldDescriptor desc, bool isClientCursor, out int actualSize, out Failure? refusal)
    {
        refusal = null;
        if (desc.AdoType == 130)
        {
            actualSize = 0;
            refusal = Failure.NotModelled(
                "NotModelled.AdoFixedCharActualSize",
                $"ADO Field.ActualSize for fixed-length NCHAR column '{desc.Name}' (adWChar 130) is not recorded");
            return false;
        }
        VarType vt = value.Type;
        if (vt is VarType.Null or VarType.Empty)
        {
            actualSize = 0;
            return true;
        }
        if (desc.AdoType is 204 or 205)
        {
            if (vt != (VarType.Array | VarType.UI1) || value.Pointer->Pointer == 0)
            {
                actualSize = 0;
                return true;
            }
            (int Lower, int Count)[] shape = SafeArrays.Shape(value.Pointer->Pointer);
            if (shape.Length != 1)
            {
                actualSize = 0;
                refusal = Failure.NotModelled(
                    "NotModelled.AdoFieldBinaryRank",
                    $"ADO Field.ActualSize on '{desc.Name}' with {shape.Length}-dimensional byte SAFEARRAY is not recorded");
                return false;
            }
            actualSize = shape[0].Count < 0 ? 0 : shape[0].Count;
            return true;
        }
        actualSize = desc.AdoType switch
        {
            11 => 2,  // adBoolean
            17 => 1,  // adUnsignedTinyInt
            2 => 2,   // adSmallInt
            3 => 4,   // adInteger
            4 => 4,   // adSingle
            5 => 8,   // adDouble
            6 => 8,   // adCurrency
            7 => 8,   // adDate
            20 => 8,  // adBigInt
            72 => 16, // adGUID
            131 => (isClientCursor || desc.DecimalActualSize19OnServer) ? 19 : 16, // adNumeric (fields-meta-expressions, fields-meta-decimal-expressions)
            135 => isClientCursor ? 16 : 42, // adDBTimeStamp
            202 or 203 => vt == VarType.Bstr && value.Pointer->Pointer != 0 ? checked((int)OleAut.SysStringByteLen(value.Pointer->Pointer)) : 0,
            _ => 0,
        };
        return true;
    }

    private static OwnedVariant ByteArray(byte[] bytes)
    {
        nint array = SafeArrays.Create(VarType.UI1, (0, bytes.Length));
        if (bytes.Length > 0)
        {
            bytes.CopyTo(new Span<byte>(SafeArrays.ElementPointer(array, 0), bytes.Length));
        }
        return OwnedVariant.TakeArray(array, VarType.UI1);
    }
}

/// <summary>
/// ADODB.Fields (<c>Fields</c>, dual): one live collection per <see cref="RecordsetObject"/>.
/// Column descriptors survive <c>Recordset.Close()</c> while the Connection stays open
/// (r-str-ado-act/ado-rs-read-close #283, r-q-wire/retain-ado-field-after-recordset-and-connection-close #29,
/// r-q2-wire/retain-enum-ado-after-close #24-31), and detach (Count -&gt; 0) when <c>Connection.Close()</c> runs.
/// Previously handed-out <see cref="AdoFieldObject"/> wrappers are permanently invalidated on <c>Recordset.Close()</c>
/// (0x800A0D5C, r-str-ado-act/ado-rs-read-close #279-288).
/// </summary>
internal sealed unsafe class AdoFieldsObject : AdoObject
{
    private static readonly InterfaceDecl Decl = AdoTypes.Fields;
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Count", (self, args) => ((AdoFieldsObject)self).Count())
        .Get("Item", (self, args) => ((AdoFieldsObject)self).Item(args[0]))
        .Method("Append", (self, args) => ((AdoFieldsObject)self).Append(args))
        .Method("Refresh", (self, args) => CallResult.Nothing)
        .Method("_NewEnum", (self, args) => ((AdoFieldsObject)self).NewEnum());

    private RecordsetObject? _recordset;
    private readonly List<AdoFieldDescriptor> _fabricatedColumns = [];
    private AdoFieldDescriptor[] _columns = [];
    private AdoFieldObject?[] _wrappers = [];
    private int _fieldGeneration;
    private MappedProviderError? _pendingPrepareError;

    public AdoFieldsObject(RecordsetObject recordset) : base(Decl, Vtable, "ADODB.Fields")
    {
        _recordset = recordset;
    }

    protected override OperationTable Table => Operations;

    public RecordsetObject? Recordset => _recordset;

    public bool HasFabricatedColumns => _fabricatedColumns.Count > 0;

    public AdoFieldDescriptor[] GetFabricatedColumns() => [.. _fabricatedColumns];

    public int ColumnCount
    {
        get
        {
            DetachIfConnectionClosed();
            RefreshClosedFieldsIfNeeded();
            return _columns.Length;
        }
    }

    public int FieldGeneration => _fieldGeneration;

    public AdoFieldDescriptor Descriptor(int ordinal) => _columns[ordinal];

    public void ClearRecordsetConnectionErrors() => _recordset?.ClearConnectionErrors();

    private void DetachIfConnectionClosed()
    {
        if (_recordset is { IsOpen: false, IsActiveConnectionOpen: false } && _columns.Length > 0)
        {
            Detach();
        }
    }

    private void RefreshClosedFieldsIfNeeded()
    {
        if (_recordset is { IsOpen: false } rs && rs.TryRefreshClosedFieldsOnDdl(out AdoFieldDescriptor[] refreshed))
        {
            Bind(refreshed);
        }
    }

    /// <summary>Install new columns on a successful <c>Recordset.Open</c>, invalidating any previous wrappers.</summary>
    public void Bind(AdoFieldDescriptor[] columns)
    {
        InvalidateWrappers();
        _fabricatedColumns.Clear();
        _pendingPrepareError = null;
        _columns = columns;
        _wrappers = columns.Length == 0 ? [] : new AdoFieldObject?[columns.Length];
    }

    /// <summary>Record a prepare/syntax error from a failed <c>Recordset.Open</c> (r-ado-1b/rs-source-kinds #66/#226/#242, r-str-ado-act/ado-rs-read-close #16/#18).</summary>
    public void RecordFailedOpen(MappedProviderError? prepareError)
    {
        InvalidateWrappers();
        _fabricatedColumns.Clear();
        _columns = [];
        _wrappers = [];
        _pendingPrepareError = prepareError;
    }

    /// <summary>
    /// Record a failed <c>Recordset.Open</c> whose statement prepared a valid column schema before execution failed
    /// (r-q53-conv-abspos-subq-loc/subq-grp-decagg-ado-* 3354/overflow, r-q52-ddl-make-domain/domain-ado-* 3078/3061/3075):
    /// ACE retains the prepared <c>Fields</c> descriptors on the closed Recordset without pending prepare errors.
    /// </summary>
    public void RecordFailedOpenWithSchema(AdoFieldDescriptor[] columns)
    {
        InvalidateWrappers();
        _fabricatedColumns.Clear();
        _pendingPrepareError = null;
        _columns = columns;
        _wrappers = columns.Length == 0 ? [] : new AdoFieldObject?[columns.Length];
    }

    /// <summary>
    /// Called on <c>Recordset.Close()</c>: invalidates previously handed-out Field wrappers (0x800A0D5C)
    /// while keeping <see cref="_columns"/> for <c>Fields.Count</c> and enumerators while the Connection stays open.
    /// </summary>
    public void OnRecordsetClosed()
    {
        InvalidateWrappers();
        _fabricatedColumns.Clear();
        _wrappers = _columns.Length == 0 ? [] : new AdoFieldObject?[_columns.Length];
    }

    /// <summary>Called on <c>Connection.Close()</c>: detaches retained columns (Count -&gt; 0) and invalidates wrappers.</summary>
    public void Detach()
    {
        InvalidateWrappers();
        _fabricatedColumns.Clear();
        _pendingPrepareError = null;
        _columns = [];
        _wrappers = [];
    }

    /// <summary>
    /// Called from <see cref="RecordsetObject.OnFinalRelease"/> to break the <c>AdoFieldsObject &lt;-&gt; AdoFieldObject</c>
    /// COM refcount cycle and detach the released owner so held <c>Fields</c>/<c>Field</c>/<c>IEnumVARIANT</c>
    /// references cannot touch a final-released <see cref="RecordsetObject"/> (BUG-REV-073).
    /// </summary>
    public void OnOwnerFinalRelease()
    {
        Detach();
        _recordset = null;
    }

    private void InvalidateWrappers()
    {
        _fieldGeneration++;
        foreach (AdoFieldObject? wrapper in _wrappers)
        {
            if (wrapper is not null)
            {
                wrapper.InvalidateProperties();
                wrapper.Release();
            }
        }
        _wrappers = [];
    }

    public AdoFieldObject GetOrCreateField(int ordinal) =>
        _wrappers[ordinal] ??= new AdoFieldObject(this, ordinal, _fieldGeneration);

    private CallResult Count()
    {
        if (_recordset is not { } rs)
        {
            return Int32(0);
        }
        DetachIfConnectionClosed();
        RefreshClosedFieldsIfNeeded();
        if (!rs.IsOpen && _fabricatedColumns.Count > 0)
        {
            // evidence/r-q85-ready-gate/ado-fabricated-connectionless-recordset-accdb (bc82cbdce7.a1 seq 9):
            // Fields.Count on a closed Recordset after Fields.Append returns the appended column count.
            return Int32(_fabricatedColumns.Count);
        }
        if (_pendingPrepareError is { } err)
        {
            rs.ReportProviderError(err);
            return CallResult.Fail(err.ComFailure);
        }
        return Int32(_columns.Length);
    }

    private CallResult Item(nint index)
    {
        if (_recordset is not { } rs)
        {
            return Fail(AdoErrors.ItemNotFound);
        }
        DetachIfConnectionClosed();
        RefreshClosedFieldsIfNeeded();
        if (!rs.IsOpen && _fabricatedColumns.Count > 0)
        {
            return NotImplemented("Fields.Item on a closed Recordset with appended fabricated fields before Open (not recorded)");
        }
        if (_pendingPrepareError is { } err)
        {
            rs.ReportProviderError(err);
            return CallResult.Fail(err.ComFailure);
        }
        if (index == 0)
        {
            return NotImplemented("Fields.Item with Missing index");
        }
        NativeVariant deref = ByRefValues.Dereference(Args.Cell(index));
        NativeVariant* v = &deref;
        int ordinal = -1;
        switch ((VarType)v->Vt)
        {
            case VarType.I2:
            case VarType.I4:
                {
                    long i = (VarType)v->Vt == VarType.I2 ? (short)v->Int64 : (int)v->Int64;
                    if (i >= 0 && i < _columns.Length)
                    {
                        ordinal = (int)i;
                    }
                    break;
                }
            case VarType.Bstr:
                {
                    string name = v->Pointer != 0 ? Marshal.PtrToStringBSTR(v->Pointer) : "";
                    for (int k = 0; k < _columns.Length; k++)
                    {
                        if (string.Equals(_columns[k].Name, name, StringComparison.OrdinalIgnoreCase))
                        {
                            ordinal = k;
                            break;
                        }
                    }
                    break;
                }
            default:
                return NotImplemented($"Fields.Item with index type {(VarType)v->Vt}");
        }
        if (ordinal < 0)
        {
            rs.ClearConnectionErrors();
            return Fail(AdoErrors.ItemNotFound);
        }
        return Object(GetOrCreateField(ordinal));
    }

    private CallResult Append(ReadOnlySpan<nint> args)
    {
        if (_recordset is not { } rs || rs.IsOpen || rs.HasActiveConnection || rs.ClosedAfterOpen)
        {
            return NotImplemented("Fields.Append on an open, connected, or previously opened Recordset (not recorded)");
        }
        string? name = args.Length > 0 && args[0] != 0 ? Args.Text(args[0]) : null;
        if (string.IsNullOrEmpty(name))
        {
            return NotImplemented("Fields.Append with missing or empty Name (not recorded)");
        }
        foreach (AdoFieldDescriptor existing in _fabricatedColumns)
        {
            if (string.Equals(existing.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return NotImplemented($"Fields.Append with duplicate field name '{name}' (not recorded)");
            }
        }
        if (args.Length < 2 || args[1] == 0 || AdoArgs.Int32(args[1]) is not int adoType)
        {
            return NotImplemented("Fields.Append with missing or non-numeric Type (not recorded)");
        }
        bool sizeProvided = args.Length > 2 && args[2] != 0 && !TypedCall.IsMissing(Args.Cell(args[2]));
        int definedSize = 0;
        if (sizeProvided)
        {
            if (AdoArgs.Int32(args[2]) is not int parsedSize)
            {
                return NotImplemented("Fields.Append with non-numeric DefinedSize (not recorded)");
            }
            definedSize = parsedSize;
        }
        bool attribProvided = args.Length > 3 && args[3] != 0 && !TypedCall.IsMissing(Args.Cell(args[3]));
        int attrib = 0;
        if (attribProvided)
        {
            if (AdoArgs.Int32(args[3]) is not int parsedAttrib)
            {
                return NotImplemented("Fields.Append with non-numeric Attrib argument (not recorded)");
            }
            if (parsedAttrib != 32)
            {
                return NotImplemented($"Fields.Append with Attrib={parsedAttrib} (only omitted Attrib or adFldIsNullable=32 is recorded)");
            }
            attrib = parsedAttrib;
        }
        if (args.Length > 4 && args[4] != 0 && !TypedCall.IsMissing(Args.Cell(args[4])) && Args.TypeOf(args[4]) != VarType.Empty)
        {
            return NotImplemented("Fields.Append with FieldValue argument (not recorded)");
        }

        // r-q-wire/ado-connectionless-recordset #4-#5: Append("A", adInteger=3) and Append("B", adVarWChar=202, 50).
        // evidence/r-q85-ready-gate/ado-fabricated-connectionless-recordset-accdb (bc82cbdce7.a1 seq 6-8, 22-37):
        // Append("ID", 3) -> Type=3, DefinedSize=4, Attributes=20 (adFldFixed|adFldUpdatable);
        // Append("Name", 202, 40, 32) -> Type=202, DefinedSize=40, Attributes=36 (adFldIsNullable|adFldUpdatable);
        // Append("Amt", 6, 0, 32) -> Type=6, DefinedSize=8, Attributes=52 (adFldFixed|adFldIsNullable|adFldUpdatable).
        // Precision and NumericScale on fabricated connectionless fields remain unrecorded and refuse by name.
        Failure precScaleRefusal = Failure.NotModelled(
            "NotModelled.AdoFabricatedFieldPrecisionScale",
            $"Reading Precision/NumericScale on fabricated connectionless field '{name}' is not recorded");
        Failure metaRefusal = Failure.NotModelled(
            "NotModelled.AdoFabricatedFieldMetadata",
            $"Reading Field metadata on fabricated connectionless field '{name}' is not recorded");
        AdoFieldDescriptor descriptor;
        if (adoType == 3) // adInteger
        {
            if (sizeProvided)
            {
                return NotImplemented($"Fields.Append(adInteger) with explicit DefinedSize={definedSize} (only omitted DefinedSize is recorded)");
            }
            if (attribProvided)
            {
                return NotImplemented($"Fields.Append(adInteger) with explicit Attrib={attrib} (only omitted Attrib is recorded)");
            }
            descriptor = new AdoFieldDescriptor(name, 3, 4, 10, 255, 20, false, null, -1, PrecisionScaleRefusal: precScaleRefusal);
        }
        else if (adoType == 202) // adVarWChar
        {
            if (!sizeProvided || definedSize <= 0)
            {
                return NotImplemented($"Fields.Append(adVarWChar) with DefinedSize={definedSize} (positive DefinedSize required)");
            }
            descriptor = attribProvided
                ? new AdoFieldDescriptor(name, 202, definedSize, 255, 255, 36, false, null, -1, PrecisionScaleRefusal: precScaleRefusal)
                : new AdoFieldDescriptor(name, 202, definedSize, 255, 255, 4, false, null, -1, MetadataRefusal: metaRefusal);
        }
        else if (adoType == 6) // adCurrency
        {
            if (!sizeProvided || definedSize != 0)
            {
                return NotImplemented($"Fields.Append(adCurrency) with DefinedSize={definedSize} (only DefinedSize=0 is recorded)");
            }
            if (!attribProvided)
            {
                return NotImplemented("Fields.Append(adCurrency) with omitted Attrib (only Attrib=32 adFldIsNullable is recorded)");
            }
            descriptor = new AdoFieldDescriptor(name, 6, 8, 19, 255, 52, false, null, -1, PrecisionScaleRefusal: precScaleRefusal);
        }
        else
        {
            return NotImplemented($"Fields.Append with Type={adoType} (only adInteger=3, adCurrency=6, and adVarWChar=202 are recorded)");
        }

        _fabricatedColumns.Add(descriptor);
        return CallResult.Nothing;
    }

    private CallResult NewEnum()
    {
        DetachIfConnectionClosed();
        RefreshClosedFieldsIfNeeded();
        if (_recordset is { IsOpen: false } && _fabricatedColumns.Count > 0)
        {
            return NotImplemented("Fields._NewEnum on a closed Recordset with appended fabricated fields before Open (not recorded)");
        }
        if (_pendingPrepareError is { } err && _recordset is { } rs)
        {
            rs.ReportProviderError(err);
            return CallResult.Fail(err.ComFailure);
        }
        var enumerator = new AdoEnumVariant(this);
        nint unknown;
        enumerator.QueryInterface(ComIids.IUnknown, &unknown);
        enumerator.Release();
        return CallResult.Of(OwnedVariant.TakeObject(unknown, VarType.Unknown));
    }

    protected override void OnFinalRelease() => InvalidateWrappers();
}

/// <summary>
/// ADODB.Field (<c>Field</c>, dual): one column wrapper of a <see cref="RecordsetObject"/>.
/// Tracks its owning <see cref="AdoFieldsObject"/> generation and permanently fails 0x800A0D5C
/// (<c>Object is no longer valid.</c>) after <c>Recordset.Close()</c> (r-str-ado-act/ado-rs-read-close #279-288).
/// </summary>
internal sealed unsafe class AdoFieldObject : AdoObject
{
    private static readonly InterfaceDecl Decl = AdoTypes.Field;
    private static delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int> _baseInvoke;
    private static readonly nint Vtable = BuildVtable();

    private static nint BuildVtable()
    {
        nint* table = (nint*)DualEntries.Build(Decl);
        _baseInvoke = (delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)table[6];
        table[6] = (nint)(delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)&InvokeField;
        return (nint)table;
    }

    [UnmanagedCallersOnly]
    private static int InvokeField(
        nint self,
        int dispId,
        Guid* iid,
        uint lcid,
        ushort flags,
        DispParams* parameters,
        NativeVariant* result,
        ExcepInfo* info,
        uint* argError)
    {
        // Named arguments on AppendChunk (1107) and GetChunk (1108) are not recorded; DispatchObject handles ArgCount
        // and ScalarArgumentRefusal handles every non-VT_I4 GetChunk source type before coercion.
        if (dispId is 1107 or 1108 && (flags & 1) != 0)
        {
            AdoFieldObject field = Recover<AdoFieldObject>(self);
            bool hasNamed = parameters is not null && parameters->NamedArgCount != 0;
            if (dispId == 1107 && !hasNamed && field.IsValid && field._fields.Recordset is { IsOpen: true, IsRecordedAppendChunkCursor: true } acRs)
            {
                // evidence/r-q101-ready-gate/ado-appendchunk-and-binary-cursor-accdb (ac0e9be10d.a1 calls 100-103):
                // 0-arg, 2+-arg, and VT_ERROR(DISP_E_PARAMNOTFOUND) (Missing) on ACCDB server keyset Field.AppendChunk
                // return raw DISP_E_BADPARAMCOUNT (0x8002000E) with no EXCEPINFO and no IErrorInfo.
                // evidence/r-q108-ready-gate/ado-appendchunk-and-readonly-actions-accdb-mdb (1f936240d0.a1 calls 113-116,
                // 161-162, 387-390, 435-436): 0-arg and VT_ERROR(DISP_E_PARAMNOTFOUND) (Missing) on ACCDB/MDB server
                // keyset (2,1,3) and client batch (3,3,4) return raw DISP_E_BADPARAMCOUNT (0x8002000E).
                uint argCount = parameters is null ? 0 : parameters->ArgCount;
                bool badCount = !acRs.IsMdb && acRs.IsRecordedAppendChunkKeyset
                    ? argCount != 1
                    : argCount == 0;
                if (badCount || (argCount == 1 && (parameters->Args == 0 || TypedCall.IsMissing((NativeVariant*)parameters->Args))))
                {
                    return HResults.DISP_E_BADPARAMCOUNT;
                }
            }
            if (dispId == 1108)
            {
                field._getChunkNamedArg = hasNamed;
            }
            else
            {
                field._appendChunkNamedArg = hasNamed;
            }
            try
            {
                return _baseInvoke(self, dispId, iid, lcid, flags, parameters, result, info, argError);
            }
            finally
            {
                if (dispId == 1108)
                {
                    field._getChunkNamedArg = false;
                }
                else
                {
                    field._appendChunkNamedArg = false;
                }
            }
        }
        return _baseInvoke(self, dispId, iid, lcid, flags, parameters, result, info, argError);
    }

    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Name", (self, args) => Live(self, f => Text(f.Desc.Name)))
        .Get("Type", (self, args) => Meta(self, d => Int32(d.AdoType)))
        .Get("DefinedSize", (self, args) => Meta(self, d => Int32(d.DefinedSize)))
        .Get("Precision", (self, args) => MetaPrecisionScale(self, d => CallResult.OfScalar(VarType.UI1, d.Precision)))
        .Get("NumericScale", (self, args) => MetaPrecisionScale(self, d => CallResult.OfScalar(VarType.UI1, d.NumericScale)))
        .Get("Attributes", (self, args) => MetaAttributes(self, d => Int32(d.Attributes)))
        .Get("ActualSize", (self, args) => Live(self, f => f.ActualSize()))
        .Get("Value", (self, args) => Live(self, f => f.GetValue()))
        .Put("Value", (self, args) =>
        {
            nint val = args[0];
            return Live(self, f => f.PutValue(val));
        })
        .Method("AppendChunk", (self, args) => ((AdoFieldObject)self).AppendChunk(args[0]))
        .Method("GetChunk", (self, args) => ((AdoFieldObject)self).GetChunk(args[0]))
        .Get("OriginalValue", (self, args) => Live(self, f => f.GetOriginalValue()))
        .Get("UnderlyingValue", (self, args) => Live(self, f => f.GetUnderlyingValue()))
        .Get("Status", (self, args) => Live(self, f => f.GetStatus()))
        .Get("Properties", (self, args) => Live(self, f => f.GetProperties()));

    private readonly AdoFieldsObject _fields;
    private readonly int _ordinal;
    private readonly int _generation;
    private bool _getChunkNamedArg;
    private bool _appendChunkNamedArg;
    private PropertiesObject? _properties;

    public AdoFieldObject(AdoFieldsObject fields, int ordinal, int generation) : base(Decl, Vtable, "ADODB.Field")
    {
        _fields = fields;
        _ordinal = ordinal;
        _generation = generation;
        fields.AddRef();
    }

    protected override OperationTable Table => Operations;

    protected override Failure? ArgumentCountFailure(MemberDecl member) =>
        member.Name == "GetChunk"
            ? Failure.NotModelled("NotModelled.AdoGetChunkArg", "Field.GetChunk requires exactly 1 positional I4 argument (not recorded)")
            : member.Name == "AppendChunk"
                ? Failure.NotModelled("NotModelled.AdoFieldAppendChunkArg", "Field.AppendChunk requires exactly 1 positional Data argument (not recorded)")
                : null;

    /// <summary>
    /// By-reference VT_I4 and VT_BYREF|VT_VARIANT(VT_I4) behave as by-value for ADO Field.GetChunk(Length) on ACCDB
    /// (r-q35-byref-args/ado-field-getchunk: server forward-only and client static). MDB and other cursors stay
    /// refused by name (here for MDB, and in ReadFieldGetChunk for unrecorded cursors/states).
    /// </summary>
    protected override bool AdmitsByRefScalarArgument(MemberDecl member, int parameter, ReadOnlySpan<nint> args) =>
        member.Name == "GetChunk" && parameter == 0 && _fields.Recordset is { IsMdb: false };

    protected override Failure? ScalarArgumentRefusal(MemberDecl member, int parameter, VarType sourceType) =>
        member.Name == "GetChunk" && sourceType != VarType.I4
            ? Failure.NotModelled("NotModelled.AdoGetChunkArg", $"Field.GetChunk with argument vt=0x{(ushort)sourceType:X4} (only VT_I4 and ACCDB ByRef VT_I4 are recorded)")
            : null;

    protected override Failure? ArgumentConversionFailure(MemberDecl member, ArgumentConversion conversion) =>
        member.Name == "GetChunk" && conversion.Missing
            ? Failure.NotModelled("NotModelled.AdoGetChunkArg", "Field.GetChunk with Missing argument is not recorded")
            : member.Name == "AppendChunk" && conversion.Missing
                ? Failure.NotModelled("NotModelled.AdoFieldAppendChunkArg", "Field.AppendChunk with Missing argument is not recorded")
                : null;

    private AdoFieldDescriptor Desc => _fields.Descriptor(_ordinal);

    private bool IsValid => _generation == _fields.FieldGeneration && _ordinal < _fields.ColumnCount;

    private static CallResult Live(ComObject self, Func<AdoFieldObject, CallResult> op)
    {
        var f = (AdoFieldObject)self;
        if (!f.IsValid)
        {
            // evidence/r-oledb-odbc/update-others-visible (dd3de677e8.a1 calls 153, 158, 165):
            // Accessing an invalidated Field wrapper fails 0x800A0D5C (ADODB.Field) without clearing Connection.Errors.
            return f.Fail(AdoErrors.ObjectNoLongerValid);
        }
        return op(f);
    }

    private static CallResult Meta(ComObject self, Func<AdoFieldDescriptor, CallResult> op) =>
        Live(self, f => f.Desc.MetadataRefusal is { } refusal ? CallResult.Fail(refusal) : op(f.Desc));

    private static CallResult MetaPrecisionScale(ComObject self, Func<AdoFieldDescriptor, CallResult> op) =>
        Live(self, f => (f.Desc.MetadataRefusal ?? f.Desc.PrecisionScaleRefusal) is { } refusal ? CallResult.Fail(refusal) : op(f.Desc));

    private static CallResult MetaAttributes(ComObject self, Func<AdoFieldDescriptor, CallResult> op) =>
        Live(self, f => (f.Desc.MetadataRefusal ?? f.Desc.AttributesRefusal) is { } refusal ? CallResult.Fail(refusal) : op(f.Desc));

    private CallResult AppendChunk(nint dataArg)
    {
        if (_appendChunkNamedArg)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoFieldAppendChunkArg", "Field.AppendChunk requires 1 positional Data argument (named arguments are not recorded)"));
        }
        if (!IsValid || _fields.Recordset is not { IsOpen: true } rs)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoFieldAppendChunkClosed",
                "Field.AppendChunk on a closed Recordset or invalidated Field wrapper is not recorded"));
        }
        return rs.WriteFieldAppendChunk(_ordinal, dataArg, this);
    }

    private CallResult GetChunk(nint lengthArg)
    {
        if (_getChunkNamedArg)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoGetChunkArg", "Field.GetChunk requires 1 positional I4 argument (named arguments are not recorded)"));
        }
        if (!IsValid || _fields.Recordset is not { IsOpen: true } rs)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoGetChunkClosed",
                "Field.GetChunk on a closed Recordset or invalidated Field wrapper is not recorded"));
        }
        if (lengthArg == 0 || (VarType)Args.Cell(lengthArg)->Vt != VarType.I4)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoGetChunkArg",
                "Field.GetChunk requires a single by-value VT_I4 Length argument (not recorded)"));
        }
        int length = (int)Args.Cell(lengthArg)->Int64;
        return rs.ReadFieldGetChunk(_ordinal, length, this);
    }

    private CallResult GetValue()
    {
        if (_fields.Recordset is not { IsOpen: true } rs)
        {
            _fields.ClearRecordsetConnectionErrors();
            return Fail(AdoErrors.NoCurrentRecord);
        }
        return rs.ReadFieldValue(_ordinal, this);
    }

    private CallResult GetOriginalValue()
    {
        if (_fields.Recordset is not { IsOpen: true } rs)
        {
            return NotImplemented("Field.OriginalValue on a closed Recordset (not recorded)");
        }
        return rs.ReadFieldOriginalValue(_ordinal, this);
    }

    private CallResult GetUnderlyingValue()
    {
        if (_fields.Recordset is not { IsOpen: true } rs)
        {
            return NotImplemented("Field.UnderlyingValue on a closed Recordset (not recorded)");
        }
        return rs.ReadFieldUnderlyingValue(_ordinal, this);
    }

    private CallResult GetStatus()
    {
        if (_fields.Recordset is not { IsOpen: true } rs)
        {
            return NotImplemented("Field.Status on a closed Recordset (not recorded)");
        }
        return rs.ReadFieldStatus(_ordinal, this);
    }

    private CallResult PutValue(nint arg)
    {
        if (_fields.Recordset is not { IsOpen: true } rs)
        {
            // evidence/r-str-ado-act/ado-rs-read-close #284-285: closed Recordset operations fail 0x800A0E78.
            _fields.ClearRecordsetConnectionErrors();
            return Fail(AdoErrors.ObjectClosed);
        }
        return rs.WriteFieldValue(_ordinal, arg, this);
    }

    private CallResult ActualSize()
    {
        if (_fields.Recordset is not { IsOpen: true } rs)
        {
            _fields.ClearRecordsetConnectionErrors();
            return Fail(AdoErrors.NoCurrentRecord);
        }
        return rs.ReadFieldActualSize(_ordinal, this);
    }

    private CallResult GetProperties()
    {
        if (_fields.Recordset is not { IsOpen: true } rs)
        {
            return NotImplemented("Field.Properties on a closed Recordset (not recorded)");
        }
        if (Desc.AdoType == 130)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoFixedCharProperties",
                $"ADO Field.Properties for fixed-length NCHAR column '{Desc.Name}' (adWChar 130) is not recorded"));
        }
        if (rs.IsClientCursor)
        {
            if (rs.CurrentCursorTypeValue != 3 || rs.CurrentLockTypeValue is not (1 or 3 or 4))
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.AdoClientFieldPropertiesWritable",
                    $"Field.Properties on client cursor ({rs.CurrentCursorTypeValue}, {rs.CurrentLockTypeValue}) (only (3, 1), (3, 3), and (3, 4) are recorded)"));
            }
            if (!rs.IsRecordedFieldPropertiesSource)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.AdoFieldPropertiesSource",
                    "Field.Properties on this Recordset source is not recorded"));
            }
            // evidence/r-q121-ado-field-props-and-binary-getrows/field-props-client-accdb (2c3b6f3497.a1),
            // field-props-client-mdb (9f017a74b5.a1), field-props-keys-and-miss-accdb (f1639a74eb.a1),
            // field-props-keys-and-miss-mdb (ee8a3c19db.a1):
            // Client ReadOnly (3,3,1) exposes 9 slots with NULL base/table and False KEYCOLUMN/ISAUTOINCREMENT;
            // Client Optimistic (3,3,3) and Client Batch (3,3,4) expose 9 slots with populated base/table,
            // per-base-table KEYCOLUMN, and ISAUTOINCREMENT; OPTIMIZE is writable (True/False) on all three;
            // out-of-range ordinals and unknown BSTR names fail 0x800A0CC1 (IErrorInfo absent, Errors.Count=0).
            _properties ??= new PropertiesObject(
                rs.CurrentLockTypeValue == 1
                    ? AceProperties.CreateFieldClientReadOnlySlots(Desc)
                    : AceProperties.CreateFieldClientOptimisticSlots(Desc),
                () => _fields.ClearRecordsetConnectionErrors(),
                static _ => { },
                PropertiesMode.Field,
                allowStringMiss: true);
            return Object(_properties);
        }
        if ((rs.CurrentCursorTypeValue, rs.CurrentLockTypeValue) is not ((0, 1) or (1, 1) or (1, 3) or (3, 1)))
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoServerFieldPropertiesCursor",
                $"Field.Properties on server cursor ({rs.CurrentCursorTypeValue}, {rs.CurrentLockTypeValue}) (only (0, 1), (1, 1), (1, 3), and (3, 1) are recorded)"));
        }
        if (!rs.IsRecordedFieldPropertiesSource)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoFieldPropertiesSource",
                "Field.Properties on this Recordset source is not recorded"));
        }
        if (rs.DatabaseCollatingOrder is int collating && collating != 1033)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoFieldPropertiesCollatingOrder",
                $"Field.Properties on database with collating order {collating} (only General 1033 is recorded)"));
        }
        // evidence/r-q121-ado-field-props-and-binary-getrows/field-props-server-accdb (82ffda6a77.a1),
        // field-props-server-mdb (723240074f.a1), field-props-keys-and-miss-accdb (f1639a74eb.a1),
        // field-props-keys-and-miss-mdb (ee8a3c19db.a1):
        // Server cursors (2,0,1), (2,1,1), (2,1,3), (2,3,1) on ACCDB & Jet 4 MDB expose identical 5-slot
        // Field.Properties with out-of-range ordinals and unknown BSTR names failing 0x800A0CC1 (IErrorInfo absent).
        _properties ??= new PropertiesObject(
            AceProperties.CreateFieldServerSlots(Desc),
            () => _fields.ClearRecordsetConnectionErrors(),
            static _ => { },
            PropertiesMode.Field,
            allowStringMiss: true);
        return Object(_properties);
    }

    internal void InvalidateProperties()
    {
        _properties?.Invalidate();
        _properties?.Release();
        _properties = null;
    }

    protected override void OnFinalRelease()
    {
        InvalidateProperties();
        _fields.Release();
    }
}

/// <summary>
/// COM <c>IEnumVARIANT</c> (<c>{00020404-0000-0000-C000-000000000046}</c>) over <see cref="AdoFieldsObject"/>
/// (r-q2-wire/retain-enum-ado-after-close: continues over retained columns after Recordset.Close while Connection stays
/// open, yields S_FALSE once Connection closes and detaches them).
/// </summary>
internal sealed unsafe class AdoEnumVariant : ComObject
{
    public static readonly Guid IidEnumVariant = new("00020404-0000-0000-C000-000000000046");

    private static readonly nint EnumVtable = BuildVtable();

    private readonly AdoFieldsObject _fields;
    private int _index;

    public AdoEnumVariant(AdoFieldsObject fields, int index = 0) : base(EnumVtable)
    {
        _fields = fields;
        _index = index;
        fields.AddRef();
    }

    protected override int HeadFor(in Guid iid) => iid == IidEnumVariant ? 0 : -1;

    private int Next(uint celt, NativeVariant* rgVar, uint* pceltFetched)
    {
        if (rgVar is null)
        {
            return HResults.E_POINTER;
        }
        if (pceltFetched is null && celt > 1)
        {
            return HResults.E_INVALIDARG;
        }
        uint fetched = 0;
        int count = _fields.ColumnCount;
        while (fetched < celt && _index < count)
        {
            AdoFieldObject field = _fields.GetOrCreateField(_index++);
            nint dispatch;
            field.QueryInterface(ComIids.IDispatch, &dispatch);
            OleAut.VariantInit(rgVar + fetched);
            rgVar[fetched].Vt = (ushort)VarType.Dispatch;
            rgVar[fetched].Pointer = dispatch;
            fetched++;
        }
        if (pceltFetched is not null)
        {
            *pceltFetched = fetched;
        }
        return fetched == celt ? HResults.S_OK : HResults.S_FALSE;
    }

    private int Skip(uint celt)
    {
        if (celt == 0)
        {
            return HResults.S_OK;
        }
        long next = _index + (long)celt;
        int count = _fields.ColumnCount;
        // r-q2-wire/retain-enum-ado-after-close #29-31: Skip(1) from index 1 of 2 returns S_FALSE.
        if (next >= count)
        {
            _index = count;
            return HResults.S_FALSE;
        }
        _index = (int)next;
        return HResults.S_OK;
    }

    private int Reset()
    {
        _index = 0;
        return HResults.S_OK;
    }

    private int Clone(nint* ppenum)
    {
        if (ppenum is null)
        {
            return HResults.E_POINTER;
        }
        var copy = new AdoEnumVariant(_fields, _index);
        int hr = copy.QueryInterface(IidEnumVariant, ppenum);
        copy.Release();
        return hr;
    }

    protected override void OnFinalRelease() => _fields.Release();

    private static nint BuildVtable()
    {
        nint* table = (nint*)NativeMemory.AllocZeroed(7, (nuint)sizeof(nint));
        table[0] = (nint)(delegate* unmanaged<nint, Guid*, nint*, int>)&QueryInterfaceEntry;
        table[1] = (nint)(delegate* unmanaged<nint, uint>)&AddRefEntry;
        table[2] = (nint)(delegate* unmanaged<nint, uint>)&ReleaseEntry;
        table[3] = (nint)(delegate* unmanaged<nint, uint, NativeVariant*, uint*, int>)&NextEntry;
        table[4] = (nint)(delegate* unmanaged<nint, uint, int>)&SkipEntry;
        table[5] = (nint)(delegate* unmanaged<nint, int>)&ResetEntry;
        table[6] = (nint)(delegate* unmanaged<nint, nint*, int>)&CloneEntry;
        return (nint)table;
    }

    [UnmanagedCallersOnly]
    private static int QueryInterfaceEntry(nint self, Guid* iid, nint* result)
    {
        if (result is null || iid is null)
        {
            return HResults.E_POINTER;
        }
        try
        {
            return Recover<AdoEnumVariant>(self).QueryInterface(*iid, result);
        }
        catch (Exception)
        {
            *result = 0;
            return HResults.E_UNEXPECTED;
        }
    }

    [UnmanagedCallersOnly]
    private static uint AddRefEntry(nint self) => Recover<AdoEnumVariant>(self).AddRefNative();

    [UnmanagedCallersOnly]
    private static uint ReleaseEntry(nint self) => Recover<AdoEnumVariant>(self).Release();

    [UnmanagedCallersOnly]
    private static int NextEntry(nint self, uint celt, NativeVariant* rgVar, uint* pceltFetched) =>
        Recover<AdoEnumVariant>(self).Next(celt, rgVar, pceltFetched);

    [UnmanagedCallersOnly]
    private static int SkipEntry(nint self, uint celt) => Recover<AdoEnumVariant>(self).Skip(celt);

    [UnmanagedCallersOnly]
    private static int ResetEntry(nint self) => Recover<AdoEnumVariant>(self).Reset();

    [UnmanagedCallersOnly]
    private static int CloneEntry(nint self, nint* ppenum) => Recover<AdoEnumVariant>(self).Clone(ppenum);
}
