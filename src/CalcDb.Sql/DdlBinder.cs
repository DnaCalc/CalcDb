using System.Text;

using CalcDb.Catalog;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;

namespace CalcDb.Sql;

/// <summary>
/// A database host that supports native SQL DDL execution through <see cref="SchemaWriter"/>
/// (W-07/native-metadata-write stretch 2; II-06, II-11 §28). Extends <see cref="ISqlActionDatabase"/> so
/// <see cref="ActionExecutor.Execute(string, ISqlActionDatabase, int, IReadOnlyList{CalcDb.Values.Scalar.NativeVariant?}?, ActionErrorSource)"/>
/// dispatches DDL statements seamlessly when the host implements this interface.
/// </summary>
public interface ISqlSchemaDatabase : ISqlActionDatabase
{
    /// <summary>Open a <see cref="SchemaWriter"/> over the database's current published catalog, or null with a refusal reason.</summary>
    SchemaWriter? OpenSchemaWriter(out string? failure);

    /// <summary>Notify the host that a schema change was accepted/published with file extent <paramref name="extentPages"/> so cached catalog/TableDef views refresh.</summary>
    void OnSchemaPublished(ulong extentPages);

    /// <summary>Current OLE Automation DATE bits for MSysObjects DateCreate / DateUpdate.</summary>
    ulong NowDateBits();

    /// <summary>Whether <paramref name="name"/> names a linked table in MSysObjects (Type 4 or 6; ACE 3611 for ALTER/INDEX).</summary>
    bool IsLinkedTable(string name);

    /// <summary>Whether <paramref name="tableName"/> participates in any relationship in MSysRelationships (ACE 3281 on DROP TABLE).</summary>
    bool IsTableInRelationship(string tableName);

    /// <summary>Whether <paramref name="columnName"/> on <paramref name="tableName"/> participates in a relationship (ACE 3383 on ALTER TABLE DROP COLUMN).</summary>
    bool IsColumnInRelationship(string tableName, string columnName);

    /// <summary>Whether <paramref name="indexName"/> on <paramref name="tableName"/> backs a relationship (ACE 3281 on DROP INDEX / DROP CONSTRAINT).</summary>
    bool IsIndexInRelationship(string tableName, string indexName);

    /// <summary>Current file extent in pages (used to guard SchemaWriter's inline-map range &lt; 512).</summary>
    ulong PageCount { get; }

    /// <summary>Whether <paramref name="tableName"/> currently has an open Recordset or table lock in this session (ACE 3211).</summary>
    bool IsTableInUse(string tableName);

    /// <summary>Whether <paramref name="constraintName"/> names a relationship involving <paramref name="tableName"/>.</summary>
    bool HasRelationshipNamed(string tableName, string constraintName);

    /// <summary>Database header sort order for DDL field-name collation checks, or null when only <see cref="ISqlDatabase.Context"/> is known.</summary>
    TextSortOrder? SchemaSortOrder => null;

    /// <summary>Database page cache used for live <c>LargeCapable -&gt; LargeActive</c> auto-seal on <c>DAO 3049</c> DDL crossing (<c>A-04 §4.3</c>), or null when unavailable.</summary>
    CalcDb.Storage.PageCache? SchemaCache => null;
}

/// <summary>The typed <see cref="SchemaWriter"/> operations that <see cref="DdlBinder"/> can lower to.</summary>
public enum BoundDdlKind : byte
{
    CreateTable,
    CreateIndex,
    DropTable,
    AddCheckConstraint,
    AddForeignKey,
    AlterAddColumn,
    AlterModifyColumn,
    AlterDropColumn,
    DropIndex,
    DropForeignKey,
    DropCheckConstraint,
    CreateQuery,
    DropQuery,
}

/// <summary>
/// A bound SQL DDL statement lowered to one of <see cref="SchemaWriter"/>'s typed requests.
/// Statements valid in ACE whose physical mutation is not yet modelled in
/// <see cref="SchemaWriter"/> do not produce a <see cref="BoundDdl"/>; <see cref="DdlBinder"/> returns a named
/// <c>NotModelled.*</c> refusal instead of guessing bytes.
/// </summary>
public sealed record BoundDdl(
    DdlStatement Syntax,
    BoundDdlKind Kind,
    CreateTableRequest? CreateTable = null,
    CreateIndexRequest? CreateIndex = null,
    DropTableRequest? DropTable = null,
    AddCheckConstraintRequest? AddCheckConstraint = null,
    AddForeignKeyRequest? AddForeignKey = null,
    AlterAddColumnRequest? AlterAddColumn = null,
    AlterModifyColumnRequest? AlterModifyColumn = null,
    AlterDropColumnRequest? AlterDropColumn = null,
    DropIndexRequest? DropIndex = null,
    DeleteRelationRequest? DropForeignKey = null,
    DropCheckConstraintRequest? DropCheckConstraint = null,
    CreateQueryDefRequest? CreateQuery = null,
    string? DropQueryName = null,
    IReadOnlyList<DropTableRequest>? DropTables = null);

/// <summary>
/// Access SQL DDL binder (W-07/native-metadata-write stretch 2; II-11 §28): validates ACE's recorded bind rules and
/// exact error numbers (3001, 3010, 3018, 3090, 3125, 3190, 3259, 3277, 3280, 3281, 3283, 3285, 3368, 3371, 3372,
/// 3375, 3376, 3380, 3381, 3382, 3383, 3409, 3609, 3611, 3626, 3755) before lowering supported forms to
/// <see cref="SchemaWriter"/>'s typed requests or named <c>NotModelled.*</c> refusals.
/// </summary>
public static class DdlBinder
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    /// <summary>
    /// Object-name rule (R-CAT-1 CAT-B; r-def-expr-sql/ddl-name-and-size-limits, r-dao-1-err-1/err-invalid-names):
    /// 1..64 UTF-16 code units, no leading space (trailing space is allowed), no <c>. ! [ ] `</c>, and no ASCII
    /// control character (&lt; 0x20, e.g. tab/CR/LF).
    /// </summary>
    public static bool IsValidObjectName(string name)
    {
        if (name.Length is 0 or > 64 || name[0] == ' ')
        {
            return false;
        }
        foreach (char c in name)
        {
            if (c < 0x20 || c is '.' or '!' or '[' or ']' or '`')
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>NFC + case-insensitive name key (R-CAT-1 CAT-B; r-q15-ddl-open/dup-create-sql); guards lone UTF-16 surrogates.</summary>
    internal static string NameKey(string name) => SchemaWriter.SafeNormalizeFormC(name);

    private static bool NamesEqual(string a, string b) =>
        string.Equals(NameKey(a), NameKey(b), StringComparison.OrdinalIgnoreCase);

    internal static TextSortOrder? ResolveDdlSortOrder(ISqlDatabase database)
    {
        if (database is ISqlSchemaDatabase { SchemaSortOrder: { } headerSort })
        {
            return headerSort;
        }
        return database.Context.SortOrderIdentity switch
        {
            "1033/0" => new TextSortOrder(TextSortOrder.GeneralIdentifier, 0, 0),
            "1033/1" => new TextSortOrder(TextSortOrder.GeneralIdentifier, 0, 1),
            _ => null,
        };
    }

    /// <summary>
    /// Resolve <paramref name="candidate"/> against <paramref name="available"/> using
    /// <see cref="FieldNameComparison.FieldNameLookupClashOf"/>.
    /// </summary>
    private static bool TryResolveFieldName(
        string candidate,
        IReadOnlyList<string> available,
        TextSortOrder? sortOrder,
        out int matchedIndex,
        out SqlFailure? undecided)
    {
        matchedIndex = -1;
        undecided = null;
        for (int i = 0; i < available.Count; i++)
        {
            switch (FieldNameComparison.FieldNameLookupClashOf(available[i], candidate, sortOrder, out string? why))
            {
                case FieldNameClash.Undecided:
                    undecided = BindOpen("NotModelled.DdlFieldNamePair", why!);
                    return false;
                case FieldNameClash.Duplicate:
                    if (matchedIndex >= 0)
                    {
                        undecided = BindOpen("NotModelled.DdlFieldNamePair", $"field name '{candidate}' matches multiple columns ({available[matchedIndex]} and {available[i]})");
                        return false;
                    }
                    matchedIndex = i;
                    break;
            }
        }
        return true;
    }

    /// <summary>Parse and bind a SQL DDL statement against <paramref name="database"/>.</summary>
    public static BoundDdl? Prepare(string sql, ISqlDatabase database, out SqlFailure? failure, SchemaRoute route = SchemaRoute.Sql)
    {
        DdlStatement? stmt = DdlParser.Parse(sql, out failure, allowAdoCheck: route == SchemaRoute.Ado);
        if (stmt is null)
        {
            return null;
        }
        return Bind(stmt, database, out failure, route);
    }

    /// <summary>Bind a parsed <see cref="DdlStatement"/> against <paramref name="database"/>.</summary>
    public static BoundDdl? Bind(DdlStatement statement, ISqlDatabase database, out SqlFailure? failure, SchemaRoute route = SchemaRoute.Sql) =>
        statement switch
        {
            CreateTableStatement ct => BindCreateTable(ct, database, out failure, route),
            CreateIndexStatement ci => BindCreateIndex(ci, database, out failure, route),
            DropTableStatement dt => BindDropTable(dt, database, out failure, route),
            DropIndexStatement di => BindDropIndex(di, database, out failure, route),
            AlterTableStatement at => BindAlterTable(at, database, out failure, route),
            CreateViewStatement cv => BindCreateView(cv, out failure, route),
            DropViewStatement dv => BindDropQuery(dv, dv.ViewName, out failure, route),
            CreateProcedureStatement cp => BindCreateProcedure(cp, out failure, route),
            DropProcedureStatement dp => BindDropQuery(dp, dp.ProcedureName, out failure, route),
            _ => Fail(SqlFailure.Open(SqlPhase.Bind, "NotModelled.DdlKind", statement.Kind.ToString()), out failure),
        };

    private static BoundDdl? Fail(SqlFailure f, out SqlFailure? failure)
    {
        failure = f;
        return null;
    }

    private static SqlFailure BindAce(int number, string message) => SqlFailure.Ace(SqlPhase.Bind, number, message);

    private static SqlFailure BindOpen(string name, string detail) => SqlFailure.Open(SqlPhase.Bind, name, detail);

    internal enum QueryNameLookup : byte
    {
        Absent,
        Present,
        UnreadableCatalog,
    }

    internal static TableDefinition? FindTable(ISqlDatabase database, string name)
    {
        if (database.Table(name) is { } exact)
        {
            return exact;
        }
        string key = NameKey(name);
        if (!string.Equals(key, name, StringComparison.Ordinal) && database.Table(key) is { } nfc)
        {
            return nfc;
        }
        string trimmed = key.TrimEnd(' ');
        if (!string.Equals(trimmed, key, StringComparison.Ordinal) && database.Table(trimmed) is { } trimmedTable)
        {
            return trimmedTable;
        }
        string tcKey = SchemaWriter.TablesContainerNameKey(name);
        return !string.Equals(tcKey, trimmed, StringComparison.Ordinal) && !string.Equals(tcKey, name, StringComparison.Ordinal)
            ? database.Table(tcKey)
            : null;
    }

    internal static bool IsLinked(ISqlDatabase database, string name)
    {
        if (database is not ISqlSchemaDatabase sd)
        {
            return false;
        }
        if (sd.IsLinkedTable(name))
        {
            return true;
        }
        string key = NameKey(name);
        if (!string.Equals(key, name, StringComparison.Ordinal) && sd.IsLinkedTable(key))
        {
            return true;
        }
        string trimmed = key.TrimEnd(' ');
        if (!string.Equals(trimmed, key, StringComparison.Ordinal) && sd.IsLinkedTable(trimmed))
        {
            return true;
        }
        string tcKey = SchemaWriter.TablesContainerNameKey(name);
        return !string.Equals(tcKey, trimmed, StringComparison.Ordinal)
            && !string.Equals(tcKey, name, StringComparison.Ordinal)
            && sd.IsLinkedTable(tcKey);
    }

    internal static QueryNameLookup LookupQuery(ISqlDatabase database, string name)
    {
        string key = NameKey(name);
        string trimmed = key.TrimEnd(' ');
        string tcKey = SchemaWriter.TablesContainerNameKey(name);
        bool matched = database.IsQuery(name)
            || (!string.Equals(key, name, StringComparison.Ordinal) && database.IsQuery(key))
            || (!string.Equals(trimmed, key, StringComparison.Ordinal) && database.IsQuery(trimmed))
            || (!string.Equals(tcKey, trimmed, StringComparison.Ordinal) && !string.Equals(tcKey, name, StringComparison.Ordinal) && database.IsQuery(tcKey));
        if (!matched)
        {
            return QueryNameLookup.Absent;
        }
        // ComSqlDatabase.IsQuery returns true for every name when MSysQueries could not be read (host.Queries is null).
        // Probe an illegal name containing '.' and SOH so an unreadable query catalog surfaces as NotModelled rather than false ACE 3010.
        return database.IsQuery("\u0001.\u0001")
            ? QueryNameLookup.UnreadableCatalog
            : QueryNameLookup.Present;
    }

    // ---- CREATE TABLE ----------------------------------------------------------------------------------------------

    private static BoundDdl? BindCreateTable(CreateTableStatement stmt, ISqlDatabase database, out SqlFailure? failure, SchemaRoute route = SchemaRoute.Sql)
    {
        if (!IsValidObjectName(stmt.TableName))
        {
            return Fail(BindAce(3125, SqlMessages.InvalidObjectName(stmt.TableName)), out failure);
        }
        // r-q15-ddl-open/dup-create-sql, r-def-expr-sql/ddl-name-and-size-limits, r-cat-1/names (BUG-CRB-037):
        // duplicate TablesContainer object name (local table, linked table, or saved QueryDef) is 3010 (not 3264/3380).
        if (FindTable(database, stmt.TableName) is not null
            || IsLinked(database, stmt.TableName)
            || (database is ISqlSchemaDatabase schemaDb
                && schemaDb.OpenSchemaWriter(out _) is { } schemaWriter
                && schemaWriter.HasTablesContainerCollision(stmt.TableName)))
        {
            return Fail(BindAce(3010, SqlMessages.TableAlreadyExists(stmt.TableName)), out failure);
        }
        switch (LookupQuery(database, stmt.TableName))
        {
            case QueryNameLookup.Present:
                return Fail(BindAce(3010, SqlMessages.TableAlreadyExists(stmt.TableName)), out failure);
            case QueryNameLookup.UnreadableCatalog:
                return Fail(BindOpen("NotModelled.UnreadableQueryCatalog", "MSysQueries could not be read to check TablesContainer collision"), out failure);
        }
        // r-def-expr-sql/ddl-name-and-size-limits: > 255 columns fails 3190.
        if (stmt.Columns.Count > 255)
        {
            return Fail(BindAce(3190, SqlMessages.TooManyFields), out failure);
        }

        var columns = new List<DdlColumnDef>(stmt.Columns.Count);
        var colNames = new List<string>(stmt.Columns.Count);
        int counterCount = 0;
        bool hasPrimaryKey = false;
        bool pkIsInline = false;
        int totalIndexes = 0;
        var deferredInlineFks = new List<(DdlColumnDef Col, DdlColumnConstraint Fk)>();
        var primaryKeys = new List<(string? Name, IReadOnlyList<string> Columns)>();
        var uniqueConstraints = new List<(string? Name, IReadOnlyList<string> Columns)>();
        var uniqueIsInline = new List<bool>();
        var foreignKeys = new List<(string? Name, IReadOnlyList<string> Columns, string RefTable, IReadOnlyList<string>? RefColumns, bool OnDeleteCascade, bool OnUpdateCascade)>();
        var checkConstraints = new List<(string? Name, string Expression)>();

        TextSortOrder? sortOrder = ResolveDdlSortOrder(database);
        foreach (DdlColumnDef col in stmt.Columns)
        {
            if (!IsValidObjectName(col.Name))
            {
                return Fail(BindAce(3125, SqlMessages.InvalidObjectName(col.Name)), out failure);
            }
            // The one field-name rule (FieldNameComparison.FieldNameClashOf): r-def-expr-sql/ddl-column-clauses Cc20/Cc21,
            // r-q28-schema-write-open/pair-sql-*, and r-q61-ready-gate/ddl-field-name-pair-and-index-shape-accdb-mdb
            // -> 3380 using the duplicate column's spelling; a pair no record decides is refused by name.
            switch (FieldNameComparison.FieldNameClashOf(colNames, col.Name, sortOrder, out string? undecided))
            {
                case FieldNameClash.Duplicate:
                    return Fail(BindAce(3380, SqlMessages.FieldAlreadyExists(col.Name, stmt.TableName)), out failure);
                case FieldNameClash.Undecided:
                    return Fail(BindOpen("NotModelled.DdlFieldNamePair", undecided!), out failure);
            }
            columns.Add(col);
            colNames.Add(col.Name);
            if (ValidateDataType(col.Name, col.DataType, ref counterCount) is { } typeErr)
            {
                return Fail(typeErr, out failure);
            }
            foreach (DdlColumnConstraint cc in col.Constraints)
            {
                if (cc.Name is not null && !IsValidObjectName(cc.Name))
                {
                    return Fail(BindAce(3125, SqlMessages.InvalidObjectName(cc.Name)), out failure);
                }
                if (cc.Kind == DdlConstraintKind.PrimaryKey)
                {
                    if (hasPrimaryKey)
                    {
                        return Fail(BindAce(3283, SqlMessages.PrimaryKeyAlreadyExists), out failure);
                    }
                    if (col.DataType.Kind == DdlTypeKind.LongBinary)
                    {
                        // evidence/r-def-expr-sql/ddl-index-forms, evidence/r-q-cursor-dao/index-nonindexable-types -> 3409.
                        return Fail(BindAce(3409, SqlMessages.InvalidIndexOrRelationField(col.Name)), out failure);
                    }
                    hasPrimaryKey = true;
                    pkIsInline = true;
                    primaryKeys.Add((cc.Name, [col.Name]));
                    totalIndexes++;
                }
                else if (cc.Kind == DdlConstraintKind.Unique)
                {
                    if (col.DataType.Kind == DdlTypeKind.LongBinary)
                    {
                        // evidence/r-def-expr-sql/ddl-index-forms, evidence/r-q-cursor-dao/index-nonindexable-types -> 3409.
                        return Fail(BindAce(3409, SqlMessages.InvalidIndexOrRelationField(col.Name)), out failure);
                    }
                    uniqueConstraints.Add((cc.Name, [col.Name]));
                    uniqueIsInline.Add(true);
                    totalIndexes++;
                }
                else if (cc.Kind == DdlConstraintKind.ForeignKey)
                {
                    if (col.DataType.Kind == DdlTypeKind.LongBinary)
                    {
                        // evidence/r-def-expr-sql/ddl-index-forms, evidence/r-q-cursor-dao/index-nonindexable-types -> 3409.
                        return Fail(BindAce(3409, SqlMessages.InvalidIndexOrRelationField(col.Name)), out failure);
                    }
                    deferredInlineFks.Add((col, cc));
                    foreignKeys.Add((cc.Name, [col.Name], cc.RefTable!, cc.RefColumns, cc.OnDeleteCascade, cc.OnUpdateCascade));
                    totalIndexes++;
                }
            }
        }

        foreach (DdlTableConstraint tc in stmt.TableConstraints)
        {
            if (tc.Name is not null && !IsValidObjectName(tc.Name))
            {
                return Fail(BindAce(3125, SqlMessages.InvalidObjectName(tc.Name)), out failure);
            }
            if (tc.Kind == DdlConstraintKind.Check)
            {
                checkConstraints.Add((tc.Name, tc.CheckExpression ?? ""));
                continue;
            }
            if (tc.Kind == DdlConstraintKind.PrimaryKey)
            {
                if (hasPrimaryKey)
                {
                    return Fail(BindAce(3283, SqlMessages.PrimaryKeyAlreadyExists), out failure);
                }
                hasPrimaryKey = true;
            }
            if (tc.Columns.Count > 10)
            {
                return Fail(BindAce(3277, SqlMessages.TooManyIndexFields), out failure);
            }
            var seenCols = new List<string>(tc.Columns.Count);
            foreach (string c in tc.Columns)
            {
                if (!TryResolveFieldName(c, seenCols, sortOrder, out int seenIdx, out SqlFailure? dupUndecided))
                {
                    return Fail(dupUndecided!, out failure);
                }
                if (seenIdx >= 0)
                {
                    return Fail(BindAce(3285, SqlMessages.InvalidIndexDefinition), out failure);
                }
                seenCols.Add(c);
                if (!TryResolveFieldName(c, colNames, sortOrder, out int colIdx, out SqlFailure? lookupUndecided))
                {
                    return Fail(lookupUndecided!, out failure);
                }
                if (colIdx < 0 || columns[colIdx].DataType.Kind == DdlTypeKind.LongBinary)
                {
                    return Fail(BindAce(3409, SqlMessages.InvalidIndexOrRelationField(c)), out failure);
                }
            }
            if (tc.Kind == DdlConstraintKind.PrimaryKey)
            {
                primaryKeys.Add((tc.Name, tc.Columns));
            }
            else if (tc.Kind == DdlConstraintKind.Unique)
            {
                uniqueConstraints.Add((tc.Name, tc.Columns));
                uniqueIsInline.Add(false);
            }
            else if (tc.Kind == DdlConstraintKind.ForeignKey)
            {
                foreignKeys.Add((tc.Name, tc.Columns, tc.RefTable!, tc.RefColumns, tc.OnDeleteCascade, tc.OnUpdateCascade));
            }
            totalIndexes++;
        }

        // Validate foreign keys now that all columns and self-table PK/UNIQUE constraints are known (supports self-FK Fx6).
        foreach ((DdlColumnDef col, DdlColumnConstraint fk) in deferredInlineFks)
        {
            if (ValidateForeignKey(database, sortOrder, stmt.TableName, columns, primaryKeys, uniqueConstraints, [col.Name], fk.RefTable!, fk.RefColumns) is { } fkErr)
            {
                return Fail(fkErr, out failure);
            }
        }
        foreach (DdlTableConstraint tc in stmt.TableConstraints)
        {
            if (tc.Kind == DdlConstraintKind.ForeignKey)
            {
                if (ValidateForeignKey(database, sortOrder, stmt.TableName, columns, primaryKeys, uniqueConstraints, tc.Columns, tc.RefTable!, tc.RefColumns) is { } fkErr)
                {
                    return Fail(fkErr, out failure);
                }
            }
        }

        if (totalIndexes > 32)
        {
            return Fail(BindOpen("NotModelled.DdlTooManyTableConstraints", "more than 32 constraints in CREATE TABLE (3626 is recorded only for CREATE INDEX)"), out failure);
        }

        // ---- Lowering to SchemaWriter.CreateTableRequest ----

        if (stmt.Columns.Count == 0)
        {
            // evidence/r-q89-ready-gate/ddl-char-fixed-and-zero-col-fk-ref-accdb-mdb (f7209ae831.a1 accdb-p2, mdb-p2 Cc19),
            // evidence/r-def-expr-sql/ddl-column-clauses (Cc19): shared ACCDB & Jet 4 MDB SQL CREATE TABLE without columns.
            if (route != SchemaRoute.Sql || stmt.TableConstraints.Count > 0)
            {
                return Fail(BindOpen("NotModelled.DdlEmptyTable", $"CREATE TABLE without columns on {route} route is not recorded (evidence/r-q89-ready-gate/ddl-char-fixed-and-zero-col-fk-ref-accdb-mdb records SQL)"), out failure);
            }
            failure = null;
            return new BoundDdl(stmt, BoundDdlKind.CreateTable, CreateTable: new CreateTableRequest(stmt.TableName, [], route));
        }

        // Preserve declaration order (r-q15-ddl-open/columns-z-a proved ACE writes columns in declaration order).
        var fields = new List<NewField>(stmt.Columns.Count);
        int firstLvalIdx = -1;
        for (int i = 0; i < stmt.Columns.Count; i++)
        {
            DdlColumnDef col = stmt.Columns[i];
            bool required = col.Nullability == DdlNullability.NotNull;
            if (required
                && col.DataType.Kind is not (DdlTypeKind.Long or DdlTypeKind.Text or DdlTypeKind.Memo)
                && !(route == SchemaRoute.Sql
                    && col.DataType.Kind is DdlTypeKind.Byte or DdlTypeKind.Short or DdlTypeKind.Single
                        or DdlTypeKind.Double or DdlTypeKind.Currency or DdlTypeKind.DateTime or DdlTypeKind.YesNo))
            {
                // evidence/r-q34-ddl-sweep/nn-* records NOT NULL on LONG, TEXT, MEMO;
                // evidence/r-q73-lab-ready-gate/create-table-notnull-pk-lvprop-spill-accdb-mdb adds SQL DATETIME and YESNO/BIT;
                // evidence/r-q82-ready-gate/ddl-short-pk-3col-pk-and-notnull-double-accdb (1eef0c664e.a1 TNotNullNums) adds ACCDB SQL BYTE, SHORT, SINGLE, DOUBLE, CURRENCY.
                return Fail(BindOpen("NotModelled.DdlColumnNotNull", $"NOT NULL on {col.DataType.Kind} column '{col.Name}' on {route} route is not recorded (evidence/r-q34-ddl-sweep/nn-*, r-q73-lab-ready-gate/create-table-notnull-pk-lvprop-spill-accdb-mdb, r-q82-ready-gate/ddl-short-pk-3col-pk-and-notnull-double-accdb)"), out failure);
            }
            if (col.WithCompression && (route != SchemaRoute.Ado
                || col.DataType.Kind is not (DdlTypeKind.Text or DdlTypeKind.Memo)
                || col.Nullability == DdlNullability.Null
                || (col.Nullability == DdlNullability.NotNull && col.DataType.Kind != DdlTypeKind.Text)
                || col.Constraints.Count > 0))
            {
                return Fail(BindOpen("NotModelled.DdlWithCompression", $"WITH COMPRESSION on {route} {col.DataType.Kind} column '{col.Name}' with modifiers/constraints is recorded only for ADO Text (nullable/NOT NULL/DEFAULT) and nullable ADO Memo (evidence/r-q36-publication-bytes/create-feff-*, evidence/r-q100-ready-gate/ddl-alter-and-multidrop-edges-accdb-mdb)"), out failure);
            }
            if (col.DefaultExpression is not null && route != SchemaRoute.Ado)
            {
                return Fail(BindOpen("NotModelled.DdlDefault", $"DEFAULT on {route} CREATE TABLE column '{col.Name}' is not recorded (DAO rejects DEFAULT with 3290)"), out failure);
            }
            NewField boundField;
            switch (col.DataType.Kind)
            {
                case DdlTypeKind.YesNo:
                    boundField = new NewField(col.Name, NewFieldType.YesNo, Required: required);
                    break;
                case DdlTypeKind.Byte:
                    boundField = new NewField(col.Name, NewFieldType.Byte, Required: required);
                    break;
                case DdlTypeKind.Short:
                    boundField = new NewField(col.Name, NewFieldType.Short, Required: required);
                    break;
                case DdlTypeKind.Long:
                    boundField = new NewField(col.Name, NewFieldType.Long, Required: required);
                    break;
                case DdlTypeKind.Counter:
                    if (col.DataType.Seed is int seed)
                    {
                        if (col.DataType.Increment is null && route != SchemaRoute.Sql)
                        {
                            return Fail(BindOpen("NotModelled.DdlCounterSingleArg", $"single-argument COUNTER({seed}) on {route} route is not recorded (evidence/r-q86-ready-gate/ddl-counter-seed-inc-and-overflow-accdb)"), out failure);
                        }
                        // evidence/r-q86-ready-gate/ddl-counter-seed-inc-and-overflow-accdb (fa4b19c855.a1 p1 C1):
                        // 1-arg COUNTER(seed) on ACCDB SQL defaults increment to 1.
                        int inc = col.DataType.Increment ?? 1;
                        long initial = (long)seed - inc;
                        if (initial is < int.MinValue or > int.MaxValue)
                        {
                            return Fail(BindOpen("NotModelled.DdlCounterOverflow", $"COUNTER({seed}, {inc}) on column '{col.Name}': seed - increment overflows signed 32-bit int"), out failure);
                        }
                        boundField = new NewField(col.Name, NewFieldType.Counter, Seed: seed, Increment: inc);
                    }
                    else
                    {
                        boundField = new NewField(col.Name, NewFieldType.Counter);
                    }
                    break;
                case DdlTypeKind.Currency:
                    boundField = new NewField(col.Name, NewFieldType.Currency, Required: required);
                    break;
                case DdlTypeKind.Single:
                    boundField = new NewField(col.Name, NewFieldType.Single, Required: required);
                    break;
                case DdlTypeKind.Double:
                    boundField = new NewField(col.Name, NewFieldType.Double, Required: required);
                    break;
                case DdlTypeKind.Numeric:
                    // evidence/r-q88-ready-gate/ddl-add-counter-notnull-uq-tilde-numeric-accdb-mdb (6b9988aeca.a1
                    // mdb-p5-dt72 & accdb-p5-dt72 Dt72: CREATE TABLE Dt72 (K LONG, C NUMERIC)),
                    // r-def-expr-sql/ddl-type-names-accdb, and r-def-expr-sql/ddl-type-names-mdb:
                    // bare SQL NUMERIC creates a nullable Double (0x07, len 8).
                    if (route != SchemaRoute.Sql
                        || col.Nullability != DdlNullability.Unspecified
                        || col.WithCompression
                        || col.DefaultExpression is not null
                        || col.DataType.Precision is not null
                        || col.DataType.Scale is not null
                        || col.DataType.Size is not null
                        || col.Constraints.Count > 0)
                    {
                        return Fail(BindOpen("NotModelled.DdlFieldType", $"CREATE TABLE column '{col.Name}' type Numeric with modifiers/constraints or on {route} route is not modelled in SchemaWriter"), out failure);
                    }
                    boundField = new NewField(col.Name, NewFieldType.Double);
                    break;
                case DdlTypeKind.DateTime:
                    boundField = new NewField(col.Name, NewFieldType.DateTime, Required: required);
                    break;
                case DdlTypeKind.Binary:
                    {
                        // r-q21-ddl-types/col-binary-bare: bare BINARY defaults to 510 bytes (fixed).
                        int size = col.DataType.Size ?? 510;
                        if (size is < 1 or > 510)
                        {
                            return Fail(BindOpen("NotModelled.DdlBinarySize", $"BINARY({size}) on column '{col.Name}' is outside 1..510 (bounds not probed in r-q21-ddl-types)"), out failure);
                        }
                        boundField = new NewField(col.Name, NewFieldType.Binary, size);
                        break;
                    }
                case DdlTypeKind.VarBinary:
                    {
                        // r-q21-ddl-types Open: bare VARBINARY default length and upper bounds were not probed.
                        if (col.DataType.Size is not int size)
                        {
                            return Fail(BindOpen("NotModelled.DdlVarBinaryDefaultSize", $"bare VARBINARY on column '{col.Name}': default length is not probed in r-q21-ddl-types"), out failure);
                        }
                        if (size is < 1 or > 510)
                        {
                            return Fail(BindOpen("NotModelled.DdlBinarySize", $"VARBINARY({size}) on column '{col.Name}' is outside 1..510 (bounds not probed in r-q21-ddl-types)"), out failure);
                        }
                        boundField = new NewField(col.Name, NewFieldType.VarBinary, size);
                        break;
                    }
                case DdlTypeKind.Text:
                case DdlTypeKind.FixedText:
                    {
                        int size = col.DataType.Size ?? 255;
                        if (size == 0)
                        {
                            if (col.DataType.Kind != DdlTypeKind.Text || route != SchemaRoute.Sql || required || col.WithCompression)
                            {
                                return Fail(BindOpen("NotModelled.DdlTextZeroSize", $"TEXT(0) on {route} {col.DataType.Kind} column '{col.Name}' (Required={required}, WithCompression={col.WithCompression}) is not modelled in SchemaWriter"), out failure);
                            }
                            // evidence/r-q87-ready-gate/ddl-drop-index-populated-surrogate-and-text0-accdb (9d43a9f66d.a1 p3 Dt31),
                            // evidence/r-q87-ready-gate/ddl-text0-and-2col-desc-index-accdb-mdb (087e46efe3.a1 mdb-p1, accdb-p1 Dt31):
                            // SQL CREATE TABLE TEXT(0) coerces to Size=255 (510 bytes on disk) in both ACCDB and Jet 4 MDB.
                            size = 255;
                        }
                        bool fixedLayout = col.DataType.Kind == DdlTypeKind.FixedText;
                        if (fixedLayout)
                        {
                            bool admittedSqlChar = route == SchemaRoute.Sql
                                && !required
                                && !col.WithCompression
                                && col.DefaultExpression is null
                                && col.Constraints.Count == 0;
                            bool admittedAdoNChar = route == SchemaRoute.Ado
                                && col.DataType.IsAnsiNChar
                                && !required
                                && !col.WithCompression
                                && col.DefaultExpression is null;
                            if (!admittedSqlChar && !admittedAdoNChar)
                            {
                                return Fail(BindOpen("NotModelled.DdlFieldType", $"CREATE TABLE column '{col.Name}' fixed CHAR/NCHAR({size}) with NOT NULL, compression, default, constraint, or on {route} route is not recorded (evidence/r-q77-lab-ready-gate/querydef-action-params-tabledefs-append-and-ansi92-ddl, evidence/r-q89-ready-gate/ddl-char-fixed-and-zero-col-fk-ref-accdb-mdb)"), out failure);
                            }
                        }
                        boundField = new NewField(col.Name, NewFieldType.Text, size, Required: required, UnicodeCompression: col.WithCompression, FixedLayout: fixedLayout);
                        break;
                    }
                case DdlTypeKind.Memo:
                    if (firstLvalIdx < 0)
                    {
                        firstLvalIdx = i;
                    }
                    boundField = new NewField(col.Name, NewFieldType.Memo, Required: required, UnicodeCompression: col.WithCompression);
                    break;
                case DdlTypeKind.LongBinary:
                    if (firstLvalIdx < 0)
                    {
                        firstLvalIdx = i;
                    }
                    boundField = new NewField(col.Name, NewFieldType.Ole);
                    break;
                case DdlTypeKind.Guid:
                    boundField = new NewField(col.Name, NewFieldType.Guid);
                    break;
                case DdlTypeKind.BigInt:
                    boundField = new NewField(col.Name, NewFieldType.BigInt);
                    break;
                case DdlTypeKind.DateTime2:
                    boundField = new NewField(col.Name, NewFieldType.DateTime2);
                    break;
                case DdlTypeKind.Decimal:
                    {
                        if (route != SchemaRoute.Ado)
                        {
                            return Fail(BindOpen("NotModelled.DdlFieldType", $"CREATE TABLE column '{col.Name}' type Decimal is recorded only on the ADO route"), out failure);
                        }
                        int precision;
                        int scale;
                        bool implicitPrecision = false;
                        if (col.DataType.Precision is null)
                        {
                            // r-q21-ddl-types/col-decimal-ado-bare: bare DECIMAL defaults to (18, 0) on ACCDB (MDB unprobed, gated in SchemaWriter).
                            precision = 18;
                            scale = 0;
                            implicitPrecision = true;
                        }
                        else if (col.DataType.Scale is not int s)
                        {
                            return Fail(BindOpen("NotModelled.DdlDecimalSingleArg", $"single-argument DECIMAL({col.DataType.Precision}) on column '{col.Name}' is not probed in r-q21-ddl-types"), out failure);
                        }
                        else
                        {
                            precision = col.DataType.Precision.Value;
                            scale = s;
                        }
                        if (precision is < 1 or > 28)
                        {
                            // evidence/r-q-wire/dec-ddl-precision-limits calls 23, 28, 48: DECIMAL(29,0), DECIMAL(38,0), DECIMAL(0,0) -> ACE 3700.
                            return Fail(BindAce(3700, SqlMessages.InvalidDecimalPrecision), out failure);
                        }
                        if (scale < 0 || scale > precision)
                        {
                            // evidence/r-q-wire/dec-ddl-precision-limits call 33: DECIMAL(28,29) -> ACE 3701.
                            return Fail(BindAce(3701, SqlMessages.InvalidDecimalScale), out failure);
                        }
                        boundField = new NewField(col.Name, NewFieldType.Decimal, Precision: (byte)precision, Scale: (byte)scale, ImplicitDecimalPrecision: implicitPrecision);
                        break;
                    }
                default:
                    return Fail(BindOpen("NotModelled.DdlFieldType", $"CREATE TABLE column '{col.Name}' type {col.DataType.Kind} is not modelled in SchemaWriter"), out failure);
            }
            if (col.DefaultExpression is not null)
            {
                boundField = boundField with { DefaultValue = col.DefaultExpression, DefaultBeforeNotNull = col.DefaultBeforeNotNull };
            }
            fields.Add(boundField);
        }

        List<NewIndex>? indexes = null;
        if (primaryKeys.Count == 1)
        {
            (string? rawPkName, IReadOnlyList<string> pkCols) = primaryKeys[0];
            // evidence/r-q55-cat-pct/ddl-unnamed-pk-accdb: unnamed PRIMARY KEY generates Index_<8HEX>_<4HEX>_<4HEX>.
            bool pkGenerated = rawPkName is null;
            string pkName = rawPkName ?? SchemaWriter.GenerateUnnamedPrimaryKeyIndexName();
            bool isRecorded3ColSqlPk = pkCols.Count == 3 && route == SchemaRoute.Sql && !pkGenerated;
            if (pkCols.Count is < 1 or > 2 && !isRecorded3ColSqlPk)
            {
                return Fail(BindOpen("NotModelled.DdlPrimaryKeyShape", $"PRIMARY KEY with {pkCols.Count} columns is not modelled in SchemaWriter (evidence/r-q34-ddl-sweep/fk-table-2col-accdb-dao records 1-2 columns; evidence/r-q82-ready-gate/ddl-short-pk-3col-pk-and-notnull-double-accdb records named 3-column ACCDB SQL PK)"), out failure);
            }
            if (pkCols.Count > 1 && (uniqueConstraints.Count > 0 || firstLvalIdx >= 0 || foreignKeys.Count > 0 || (route != SchemaRoute.Ado && columns.Any(c => c.Nullability == DdlNullability.NotNull))))
            {
                return Fail(BindOpen("NotModelled.DdlPrimaryKeyShape", "multi-column PRIMARY KEY combined with UNIQUE, FOREIGN KEY, NOT NULL (non-ADO), or Memo/LongBinary columns is not modelled in SchemaWriter"), out failure);
            }
            var pkBoundCols = new List<string>(pkCols.Count);
            var pkBoundTypes = new List<DdlTypeKind>(pkCols.Count);
            int firstPkIdx = -1;
            int lastIndexedIdx = -1;
            foreach (string pkColName in pkCols)
            {
                if (!TryResolveFieldName(pkColName, colNames, sortOrder, out int pkIdx, out SqlFailure? pkUndecided) || pkIdx < 0)
                {
                    return Fail(pkUndecided ?? BindAce(3409, SqlMessages.InvalidIndexOrRelationField(pkColName)), out failure);
                }
                DdlColumnDef pkCol = columns[pkIdx];
                pkBoundTypes.Add(pkCol.DataType.Kind);
                if (pkCol.Nullability == DdlNullability.NotNull
                    && route != SchemaRoute.Ado
                    && !(route == SchemaRoute.Sql && pkCols.Count == 1 && pkCol.DataType.Kind == DdlTypeKind.Long))
                {
                    return Fail(BindOpen("NotModelled.DdlColumnNotNull", $"NOT NULL on PRIMARY KEY column '{pkCol.Name}' on {route} route is not recorded (evidence/r-q50-jk44-ddl-vis/ddl-multi-constraint-table-* records ADO; r-q73-lab-ready-gate/create-table-notnull-pk-lvprop-spill-accdb-mdb records single-column SQL LONG PK)"), out failure);
                }
                pkBoundCols.Add(pkCol.Name);
                if (firstPkIdx < 0)
                {
                    firstPkIdx = pkIdx;
                }
                if (pkIdx > lastIndexedIdx)
                {
                    lastIndexedIdx = pkIdx;
                }
            }
            bool isRecordedSingleTextPk = pkCols.Count == 1
                && route == SchemaRoute.Sql
                && pkBoundTypes[0] == DdlTypeKind.Text;
            // evidence/r-q82-ready-gate/ddl-short-pk-3col-pk-and-notnull-double-accdb (1eef0c664e.a1 TShortPk, TSmallIntPk),
            // evidence/r-q81-ready-gate/alter-table-add-fk-text-column-accdb (032a4b69bb.a1 calls 9 ShortParent, 11 GuidParent):
            bool isRecordedSingleShortPk = pkCols.Count == 1
                && route == SchemaRoute.Sql
                && pkBoundTypes[0] == DdlTypeKind.Short;
            bool isRecordedSingleGuidPk = pkCols.Count == 1
                && route == SchemaRoute.Sql
                && !pkGenerated
                && pkBoundTypes[0] == DdlTypeKind.Guid;
            // evidence/r-q105-ready-gate/ddl-datetime-and-composite-pk-index-accdb-mdb (eec9a5ae3a.a1 calls 11-15, 132-136):
            // SQL CREATE TABLE on ACCDB & Jet 4 MDB records named 1-col DateTime PK (TDatePk), named/unnamed 2-col (Long, DateTime) PK
            // (Observations, ObsAnon), and named 2-col (Text, DateTime) PK (TTextDatePk).
            bool isRecordedSingleDateTimePk = pkCols.Count == 1
                && route == SchemaRoute.Sql
                && !pkGenerated
                && pkBoundTypes[0] == DdlTypeKind.DateTime;
            bool isRecordedLongDateTimePairPk = pkCols.Count == 2
                && route == SchemaRoute.Sql
                && pkBoundTypes[0] == DdlTypeKind.Long
                && pkBoundTypes[1] == DdlTypeKind.DateTime;
            bool isRecordedTextDateTimePairPk = pkCols.Count == 2
                && route == SchemaRoute.Sql
                && !pkGenerated
                && pkBoundTypes[0] == DdlTypeKind.Text
                && pkBoundTypes[1] == DdlTypeKind.DateTime;
            bool isRecordedTextLongPairPk = pkCols.Count == 2
                && route == SchemaRoute.Sql
                && pkBoundTypes[0] == DdlTypeKind.Text
                && pkBoundTypes[1] == DdlTypeKind.Long;
            // evidence/r-sort-3b/memo-index-ddl (0507afe592.a1 calls 72 MI3, 76 MI5; frozen r-sort-3b-memo-index-ddl.accdb p53, p59):
            // SQL CREATE TABLE on ACCDB records single-column Memo tables with a named ascending PRIMARY KEY (inline or table-level).
            bool isRecordedSingleMemoPk = columns.Count == 1
                && pkCols.Count == 1
                && route == SchemaRoute.Sql
                && !pkGenerated
                && pkBoundTypes[0] == DdlTypeKind.Memo
                && uniqueConstraints.Count == 0
                && foreignKeys.Count == 0
                && columns[0].Nullability != DdlNullability.NotNull
                && !columns[0].WithCompression
                && columns[0].DefaultExpression is null
                && checkConstraints.Count == 0;
            bool isRecorded3ColSqlPkTypes = isRecorded3ColSqlPk
                && pkBoundTypes.All(static t => t is DdlTypeKind.Long or DdlTypeKind.Short or DdlTypeKind.Text);
            if (isRecorded3ColSqlPk && !isRecorded3ColSqlPkTypes)
            {
                return Fail(BindOpen("NotModelled.DdlPrimaryKeyShape", "3-column PRIMARY KEY is recorded only for ACCDB SQL (Long, Short, Text) columns (evidence/r-q82-ready-gate/ddl-short-pk-3col-pk-and-notnull-double-accdb)"), out failure);
            }
            if ((isRecordedSingleShortPk || isRecordedSingleGuidPk || isRecordedSingleDateTimePk)
                && (uniqueConstraints.Count > 0 || firstLvalIdx >= 0 || foreignKeys.Count > 0 || columns.Any(c => c.Nullability == DdlNullability.NotNull)))
            {
                return Fail(BindOpen("NotModelled.DdlPrimaryKeyShape", $"PRIMARY KEY on {pkBoundTypes[0]} column '{pkBoundCols[0]}' combined with UNIQUE, FOREIGN KEY, NOT NULL, or Memo/LongBinary columns is not modelled in SchemaWriter"), out failure);
            }
            if (!isRecordedSingleTextPk && !isRecordedSingleShortPk && !isRecordedSingleGuidPk && !isRecordedSingleDateTimePk
                && !isRecordedSingleMemoPk
                && !isRecordedTextLongPairPk && !isRecordedLongDateTimePairPk && !isRecordedTextDateTimePairPk && !isRecorded3ColSqlPkTypes)
            {
                for (int i = 0; i < pkBoundTypes.Count; i++)
                {
                    if (pkBoundTypes[i] is not (DdlTypeKind.Long or DdlTypeKind.Counter))
                    {
                        return Fail(BindOpen("NotModelled.DdlPrimaryKeyShape", $"PRIMARY KEY on {pkBoundTypes[i]} column '{pkBoundCols[i]}' is not modelled in SchemaWriter"), out failure);
                    }
                }
            }
            indexes = [new NewIndex(pkName, pkBoundCols, PrimaryKey: true, IsGeneratedName: pkGenerated)];

            if (uniqueConstraints.Count > 0)
            {
                // evidence/r-q34-ddl-sweep/uq-col-*, uq-table-2col-accdb-dao, lval-pk-uq-alltypes-*,
                // evidence/r-q104-ready-gate/ddl-unique-fk-and-alter-constraints-accdb-mdb (6ff0510799.a1 U1, U2, U2M, PUniq),
                // evidence/r-q128-ddl-targeted/create-ddl-targeted-{accdb,mdb} (DropTarget: 4 UNIQUEs incl. unnamed + 2-col + 3-col),
                // evidence/r-q128-ddl-targeted/unique-create-and-alter-{dao,ado}-{accdb,mdb}:
                // record ascending UNIQUE constraints after an inline single-column PRIMARY KEY:
                //   - with LVAL/FK/NOT NULL: 1 named 1-2 col Long/Text UNIQUE (or 2 named SQL when no LVAL/FK);
                //   - without LVAL/FK/NOT NULL: 1-4 named or unnamed 1-3 col ascending UNIQUE over Long/Text/DateTime/Currency/Double/Guid on SQL & ADO.
                bool plainPkUniqueOnly = firstLvalIdx < 0
                    && foreignKeys.Count == 0
                    && checkConstraints.Count == 0
                    && !columns.Any(c => c.Nullability == DdlNullability.NotNull || c.DefaultExpression is not null);
                if (!pkIsInline
                    || (plainPkUniqueOnly
                        ? (route is not (SchemaRoute.Sql or SchemaRoute.Ado) || uniqueConstraints.Count > 4)
                        : (uniqueConstraints.Count > 2
                            || (uniqueConstraints.Count == 2 && (route != SchemaRoute.Sql || firstLvalIdx >= 0 || foreignKeys.Count > 0)))))
                {
                    return Fail(BindOpen("NotModelled.DdlUniqueConstraint", "UNIQUE constraints other than ascending UNIQUE constraints after an inline PRIMARY KEY are not modelled in SchemaWriter"), out failure);
                }
                for (int uqPos = 0; uqPos < uniqueConstraints.Count; uqPos++)
                {
                    (string? uqName, IReadOnlyList<string> uqCols) = uniqueConstraints[uqPos];
                    bool allowUnnamedUnique = route is SchemaRoute.Sql or SchemaRoute.Ado
                        && plainPkUniqueOnly;
                    if (uqName is null && !allowUnnamedUnique)
                    {
                        return Fail(BindOpen("NotModelled.DdlUniqueConstraint", "unnamed UNIQUE constraints are not modelled in SchemaWriter outside SQL/ADO CREATE TABLE with inline PRIMARY KEY and no LVAL/FK/NOT NULL"), out failure);
                    }
                    int maxUqCols = plainPkUniqueOnly && route is SchemaRoute.Sql or SchemaRoute.Ado ? 3 : 2;
                    if (uqCols.Count < 1 || uqCols.Count > maxUqCols)
                    {
                        return Fail(BindOpen("NotModelled.DdlUniqueConstraint", $"UNIQUE constraint with {uqCols.Count} columns is not modelled in SchemaWriter (evidence/r-q34-ddl-sweep/uq-* and evidence/r-q128-ddl-targeted/unique-create-and-alter-* record 1-{maxUqCols} columns)"), out failure);
                    }
                    var uqBoundCols = new List<string>(uqCols.Count);
                    var uqBoundTypes = new List<DdlTypeKind>(uqCols.Count);
                    foreach (string uqColName in uqCols)
                    {
                        if (!TryResolveFieldName(uqColName, colNames, sortOrder, out int uqIdx, out SqlFailure? uqUndecided) || uqIdx < 0)
                        {
                            return Fail(uqUndecided ?? BindAce(3409, SqlMessages.InvalidIndexOrRelationField(uqColName)), out failure);
                        }
                        DdlColumnDef uqCol = columns[uqIdx];
                        if (uqIdx <= firstPkIdx)
                        {
                            return Fail(BindOpen("NotModelled.DdlUniqueConstraint", $"UNIQUE on {uqCol.DataType.Kind} column '{uqCol.Name}' is not recorded (evidence/r-q34-ddl-sweep/uq-* and lval-pk-uq-alltypes-* record columns after PRIMARY KEY)"), out failure);
                        }
                        if (uqCol.Nullability == DdlNullability.NotNull
                            && route != SchemaRoute.Ado
                            && !(route == SchemaRoute.Sql && foreignKeys.Count > 0))
                        {
                            return Fail(BindOpen("NotModelled.DdlColumnNotNull", $"NOT NULL on UNIQUE column '{uqCol.Name}' on {route} route is not recorded (evidence/r-q50-jk44-ddl-vis/ddl-multi-constraint-table-* records ADO; r-q107-ready-gate/ddl-fk-multi-unnamed-and-notnull-accdb-mdb records SQL alongside FOREIGN KEY)"), out failure);
                        }
                        if (uqCol.WithCompression)
                        {
                            return Fail(BindOpen("NotModelled.DdlWithCompression", $"WITH COMPRESSION on UNIQUE column '{uqCol.Name}' is not recorded (evidence/r-q36-publication-bytes/create-feff-*)"), out failure);
                        }
                        uqBoundCols.Add(uqCol.Name);
                        uqBoundTypes.Add(uqCol.DataType.Kind);
                        if (uqIdx > lastIndexedIdx)
                        {
                            lastIndexedIdx = uqIdx;
                        }
                    }
                    // evidence/r-q105-ready-gate/ddl-datetime-and-composite-pk-index-accdb-mdb (eec9a5ae3a.a1 calls 14, 135 TDateUq),
                    // evidence/r-q128-ddl-targeted/unique-create-and-alter-{dao,ado}-{accdb,mdb}:
                    // SQL & ADO UNIQUE constraints (named or unnamed, 1-3 cols) over Long/Text/DateTime/Currency/Double/Guid after inline PK (no LVAL/FK/NOT NULL).
                    bool isRecordedTargetedUnique = plainPkUniqueOnly
                        && route is SchemaRoute.Sql or SchemaRoute.Ado
                        && uqBoundTypes.All(static t => t is DdlTypeKind.Long or DdlTypeKind.Text or DdlTypeKind.DateTime or DdlTypeKind.Currency or DdlTypeKind.Double or DdlTypeKind.Guid);
                    if (!isRecordedTargetedUnique)
                    {
                        for (int ti = 0; ti < uqBoundTypes.Count; ti++)
                        {
                            if (uqBoundTypes[ti] is not (DdlTypeKind.Long or DdlTypeKind.Text))
                            {
                                return Fail(BindOpen("NotModelled.DdlUniqueConstraint", $"UNIQUE on {uqBoundTypes[ti]} column '{uqBoundCols[ti]}' is not recorded (evidence/r-q34-ddl-sweep/uq-*, lval-pk-uq-alltypes-*, r-q105, and r-q128-ddl-targeted record Long/Text and plain SQL/ADO DateTime/Currency/Double/Guid UNIQUE constraints after PRIMARY KEY)"), out failure);
                            }
                        }
                    }
                    if (firstLvalIdx >= 0 && !uniqueIsInline[uqPos])
                    {
                        return Fail(BindOpen("NotModelled.DdlLvalWithInlineConstraint", "table-level UNIQUE constraint alongside Memo/LongBinary columns is not recorded (evidence/r-q34-ddl-sweep/lval-pk-uq-alltypes-* records inline constraints only)"), out failure);
                    }
                    bool uqGenerated = uqName is null;
                    string resolvedUqName = uqName ?? SchemaWriter.GenerateUnnamedPrimaryKeyIndexName();
                    foreach (NewIndex priorIdx in indexes)
                    {
                        switch (FieldNameComparison.ConstraintNameLookupClashOf(priorIdx.Name, resolvedUqName, sortOrder, out string? clashUndecided))
                        {
                            case FieldNameClash.Duplicate:
                                return Fail(BindOpen("NotModelled.DdlUniqueConstraint", $"UNIQUE constraint '{resolvedUqName}' clashes with '{priorIdx.Name}' (duplicate constraint names in CREATE TABLE are not recorded)"), out failure);
                            case FieldNameClash.Undecided:
                                return Fail(BindOpen("NotModelled.DdlFieldNamePair", clashUndecided!), out failure);
                        }
                    }
                    indexes.Add(new NewIndex(resolvedUqName, uqBoundCols, PrimaryKey: false, Unique: true, IsGeneratedName: uqGenerated));
                }
            }

            if (firstLvalIdx >= 0 && !isRecordedSingleMemoPk)
            {
                if (!pkIsInline)
                {
                    return Fail(BindOpen("NotModelled.DdlLvalWithInlineConstraint", "table-level PRIMARY KEY alongside Memo/LongBinary columns is not recorded (evidence/r-q34-ddl-sweep/lval-pk-memo-accdb-dao records inline constraints only)"), out failure);
                }
                if (firstLvalIdx <= lastIndexedIdx)
                {
                    return Fail(BindOpen("NotModelled.DdlLvalWithInlineConstraint", "Memo/LongBinary column declared before an inline PRIMARY KEY or UNIQUE column is not recorded (evidence/r-q34-ddl-sweep/lval-pk-memo-accdb-dao and lval-pk-uq-alltypes-accdb-dao declare every LVAL column after every indexed column)"), out failure);
                }
            }
        }
        else if (uniqueConstraints.Count > 0)
        {
            // evidence/r-q86-ready-gate/ddl-fk-unique-no-pk-empty-multidrop-accdb (fe54e1aabd.a1 p2 UqAnon, p3 UqNamed),
            // evidence/r-q87-ready-gate/ddl-multi-add-col-and-2col-unique-accdb (ce8b1c4425.a1 p2 Cc9),
            // evidence/r-q88-ready-gate/ddl-add-counter-notnull-uq-tilde-numeric-accdb-mdb (6b9988aeca.a1 p3 Cc11),
            // evidence/r-q122-standalone-unique-ddl/text-unique-ddl-dao-accdb, text-unique-ddl-dao-mdb,
            // text-unique-ddl-ado-accdb, text-unique-ddl-ado-mdb, long-unique-ddl-dao-accdb, long-unique-ddl-dao-mdb,
            // long-unique-ddl-ado-accdb, long-unique-ddl-ado-mdb:
            // shared ACCDB & Jet 4 MDB SQL/ADO CREATE TABLE with one standalone ascending UNIQUE constraint (no PK):
            //   - 1-column Text or Long (inline named/unnamed, table-level named/unnamed when nullable;
            //     inline named/unnamed or table-level named when NOT NULL on the UNIQUE column);
            //   - 2-column composite Long (table-level, named or unnamed, nullable);
            // plus evidence/r-sort-3b/memo-index-ddl (0507afe592.a1 call 74 MI4):
            //   - single-column ACCDB SQL Memo table with table-level named ascending UNIQUE.
            if (route is not (SchemaRoute.Sql or SchemaRoute.Ado) || uniqueConstraints.Count != 1 || foreignKeys.Count > 0)
            {
                return Fail(BindOpen("NotModelled.DdlUniqueConstraint", "UNIQUE constraints without a PRIMARY KEY other than one SQL/ADO Text/Long UNIQUE constraint (1-column Text/Long or 2-column Long) are not modelled in SchemaWriter"), out failure);
            }
            if (columns.Any(static c => c.DefaultExpression is not null))
            {
                return Fail(BindOpen("NotModelled.DdlUniqueConstraint", "CREATE TABLE combining UNIQUE without PRIMARY KEY with column DEFAULT is not recorded (evidence/r-q122-standalone-unique-ddl/long-unique-ddl-ado-accdb)"), out failure);
            }
            if (columns.Any(static c => c.WithCompression))
            {
                return Fail(BindOpen("NotModelled.DdlWithCompression", "CREATE TABLE combining UNIQUE without PRIMARY KEY with WITH COMPRESSION is not recorded"), out failure);
            }
            if (columns.Any(static c => c.DataType.Kind is DdlTypeKind.Counter or DdlTypeKind.Decimal or DdlTypeKind.Binary or DdlTypeKind.VarBinary
                || (c.DataType.Kind == DdlTypeKind.Text && c.DataType.Size == 0)))
            {
                return Fail(BindOpen("NotModelled.DdlUniqueConstraint", "CREATE TABLE combining UNIQUE without PRIMARY KEY with Counter, Decimal, Binary, VarBinary, or TEXT(0) columns is not recorded (evidence/r-q122-standalone-unique-ddl/text-unique-ddl-dao-accdb, evidence/r-q122-standalone-unique-ddl/long-unique-ddl-dao-accdb)"), out failure);
            }
            (string? uqName, IReadOnlyList<string> uqCols) = uniqueConstraints[0];
            if (uqCols.Count is < 1 or > 2)
            {
                return Fail(BindOpen("NotModelled.DdlUniqueConstraint", $"UNIQUE constraint without PRIMARY KEY with {uqCols.Count} column(s) is not modelled in SchemaWriter (evidence/r-q122-standalone-unique-ddl/long-unique-ddl-dao-accdb records 1-2 columns)"), out failure);
            }
            if (uqCols.Count > 1 && columns.Any(static c => c.DataType.Kind == DdlTypeKind.Guid))
            {
                return Fail(BindOpen("NotModelled.DdlUniqueConstraint", "CREATE TABLE combining composite UNIQUE without PRIMARY KEY with Guid columns is not recorded"), out failure);
            }
            // evidence/r-sort-3b/memo-index-ddl (0507afe592.a1 call 74 MI4; frozen r-sort-3b-memo-index-ddl.accdb p56):
            // shared ACCDB SQL CREATE TABLE with a single Memo column and a table-level named ascending UNIQUE constraint (no PK).
            bool isRecordedSingleMemoUnique = route == SchemaRoute.Sql
                && columns.Count == 1
                && uqCols.Count == 1
                && uqName is not null
                && !uniqueIsInline[0]
                && columns[0].DataType.Kind == DdlTypeKind.Memo
                && columns[0].Nullability != DdlNullability.NotNull
                && !columns[0].WithCompression
                && columns[0].DefaultExpression is null
                && checkConstraints.Count == 0;
            var uqBoundCols = new List<string>(uqCols.Count);
            DdlTypeKind singleColKind = default;
            foreach (string uqColName in uqCols)
            {
                if (!TryResolveFieldName(uqColName, colNames, sortOrder, out int uqIdx, out SqlFailure? uqUndecided) || uqIdx < 0)
                {
                    return Fail(uqUndecided ?? BindAce(3409, SqlMessages.InvalidIndexOrRelationField(uqColName)), out failure);
                }
                DdlColumnDef uqCol = columns[uqIdx];
                // evidence/r-q128-ddl-targeted/unique-create-and-alter-{dao,ado}-{accdb,mdb} (TUqSaDate, TUqSaCur, TUqSaDbl, TUqSaGuid):
                // 1-column standalone UNIQUE without PK also admits DateTime, Currency, Double, and Guid (nullable).
                bool colTypeAllowed = uqCols.Count == 1
                    ? uqCol.DataType.Kind is DdlTypeKind.Long or DdlTypeKind.Text or DdlTypeKind.DateTime or DdlTypeKind.Currency or DdlTypeKind.Double or DdlTypeKind.Guid
                        || isRecordedSingleMemoUnique
                    : uqCol.DataType.Kind == DdlTypeKind.Long;
                if (!colTypeAllowed)
                {
                    return Fail(BindOpen("NotModelled.DdlUniqueConstraint", $"UNIQUE without PRIMARY KEY on {uqCol.DataType.Kind} column '{uqCol.Name}' ({uqCols.Count}-column constraint) is not recorded (evidence/r-q122-standalone-unique-ddl and evidence/r-q128-ddl-targeted record 1-column Text/Long/DateTime/Currency/Double/Guid and 2-column Long)"), out failure);
                }
                singleColKind = uqCol.DataType.Kind;
                uqBoundCols.Add(uqCol.Name);
            }
            int notNullCount = 0;
            int notNullIdx = -1;
            for (int cIdx = 0; cIdx < stmt.Columns.Count; cIdx++)
            {
                if (stmt.Columns[cIdx].Nullability == DdlNullability.NotNull)
                {
                    notNullCount++;
                    notNullIdx = cIdx;
                }
            }
            // evidence/r-q88-ready-gate/ddl-add-counter-notnull-uq-tilde-numeric-accdb-mdb (6b9988aeca.a1 p3 Cc11),
            // evidence/r-q122-standalone-unique-ddl/text-unique-ddl-dao-accdb (T6-T8), text-unique-ddl-ado-accdb (T6-T8),
            // long-unique-ddl-dao-accdb (L7-L9), long-unique-ddl-ado-accdb (L7-L9) (plus matching MDB records):
            // single-column Text or Long standalone UNIQUE with NOT NULL on the UNIQUE column itself (inline named/unnamed
            // or table-level named) sets Field.Required=-1 while keeping the UNIQUE index flags=0x81 / ix.Required=False.
            bool isRecordedSingleColNotNullUnique = notNullCount == 1
                && uqCols.Count == 1
                && singleColKind is DdlTypeKind.Long or DdlTypeKind.Text
                && !isRecordedSingleMemoUnique
                && (uniqueIsInline[0] || uqName is not null)
                && NamesEqual(stmt.Columns[notNullIdx].Name, uqBoundCols[0]);
            if (notNullCount > 0 && !isRecordedSingleColNotNullUnique)
            {
                return Fail(BindOpen("NotModelled.DdlColumnNotNull", $"CREATE TABLE combining UNIQUE without PRIMARY KEY with NOT NULL column on {route} route is recorded only for single-column Text/Long inline (named/unnamed) or table-level named UNIQUE with NOT NULL on the UNIQUE column itself"), out failure);
            }
            if (firstLvalIdx >= 0 && !isRecordedSingleMemoUnique)
            {
                return Fail(BindOpen("NotModelled.DdlLvalWithInlineConstraint", "UNIQUE without PRIMARY KEY alongside Memo/LongBinary columns is not recorded"), out failure);
            }
            bool uqGenerated = uqName is null;
            string resolvedUqName = uqName ?? SchemaWriter.GenerateUnnamedPrimaryKeyIndexName();
            indexes = [new NewIndex(resolvedUqName, uqBoundCols, PrimaryKey: false, Unique: true, IsGeneratedName: uqGenerated)];
        }

        List<NewForeignKey> boundForeignKeys = new(foreignKeys.Count);
        if (foreignKeys.Count > 0)
        {
            if (foreignKeys.Count > 2)
            {
                return Fail(BindOpen("NotModelled.DdlForeignKey", $"CREATE TABLE with {foreignKeys.Count} FOREIGN KEY constraints is not modelled in SchemaWriter (evidence/r-q107-ready-gate/ddl-fk-multi-unnamed-and-notnull-accdb-mdb records 1-2)"), out failure);
            }
            if (foreignKeys.Count == 2)
            {
                // evidence/r-q107-ready-gate/ddl-fk-multi-unnamed-and-notnull-accdb-mdb (193db78bf7.a1 calls 17, 18, 42, 146, 147, 171):
                // 2 named single-column Long FKs referencing distinct parent tables alongside a single-column PK on SQL/ADO.
                if (route is not (SchemaRoute.Sql or SchemaRoute.Ado)
                    || primaryKeys.Count != 1
                    || indexes is not { Count: 1 }
                    || indexes[0].IsGeneratedName
                    || indexes[0].Fields.Count != 1
                    || uniqueConstraints.Count > 0
                    || checkConstraints.Count > 0
                    || firstLvalIdx >= 0
                    || stmt.Columns.Any(c => c.Nullability == DdlNullability.NotNull || c.DefaultExpression is not null))
                {
                    return Fail(BindOpen("NotModelled.DdlForeignKey", "multiple FOREIGN KEY constraints in CREATE TABLE are recorded only for 2 named single-column Long FKs alongside one single-column PK without UNIQUE/CHECK/NOT NULL/DEFAULT/LVAL (evidence/r-q107-ready-gate/ddl-fk-multi-unnamed-and-notnull-accdb-mdb)"), out failure);
                }
                for (int fkEntryIdx = 0; fkEntryIdx < foreignKeys.Count; fkEntryIdx++)
                {
                    (string? fkName, IReadOnlyList<string> fkCols, string refTableName, IReadOnlyList<string>? refCols, bool onDeleteCascade, bool onUpdateCascade) = foreignKeys[fkEntryIdx];
                    if (onDeleteCascade || onUpdateCascade)
                    {
                        if (route == SchemaRoute.Sql)
                        {
                            return Fail(BindAce(3289, SqlMessages.ConstraintSyntaxError), out failure);
                        }
                        return Fail(BindOpen("NotModelled.DdlForeignKeyAction", "ON DELETE/UPDATE CASCADE with multiple FOREIGN KEY constraints in one CREATE TABLE is not recorded"), out failure);
                    }
                    if (fkName is null || fkCols.Count != 1 || NamesEqual(stmt.TableName, refTableName))
                    {
                        return Fail(BindOpen("NotModelled.DdlForeignKey", "multiple FOREIGN KEY constraints in CREATE TABLE require named single-column non-self-referencing Long FKs (evidence/r-q107-ready-gate/ddl-fk-multi-unnamed-and-notnull-accdb-mdb)"), out failure);
                    }
                    if (!TryResolveFieldName(fkCols[0], colNames, sortOrder, out int fkColIdx, out SqlFailure? fkUndecided) || fkColIdx < 0)
                    {
                        return Fail(fkUndecided ?? BindAce(3409, SqlMessages.InvalidIndexOrRelationField(fkCols[0])), out failure);
                    }
                    DdlColumnDef fkCol = columns[fkColIdx];
                    if (fkCol.DataType.Kind != DdlTypeKind.Long)
                    {
                        return Fail(BindOpen("NotModelled.DdlForeignKey", $"multiple FOREIGN KEY constraints on {fkCol.DataType.Kind} column '{fkCol.Name}' are not recorded (evidence/r-q107-ready-gate/ddl-fk-multi-unnamed-and-notnull-accdb-mdb records Long columns)"), out failure);
                    }
                    switch (FieldNameComparison.ConstraintNameLookupClashOf(indexes[0].Name, fkName, sortOrder, out string? pkFkClashUndecided))
                    {
                        case FieldNameClash.Duplicate:
                            return Fail(BindOpen("NotModelled.DdlForeignKey", $"FOREIGN KEY '{fkName}' clashes with PRIMARY KEY '{indexes[0].Name}' (duplicate constraint names in CREATE TABLE are not recorded)"), out failure);
                        case FieldNameClash.Undecided:
                            return Fail(BindOpen("NotModelled.DdlFieldNamePair", pkFkClashUndecided!), out failure);
                    }
                    foreach (NewForeignKey prevFk in boundForeignKeys)
                    {
                        switch (FieldNameComparison.ConstraintNameLookupClashOf(prevFk.Name, fkName, sortOrder, out string? fkFkClashUndecided))
                        {
                            case FieldNameClash.Duplicate:
                                return Fail(BindOpen("NotModelled.DdlForeignKey", $"FOREIGN KEY '{fkName}' clashes with FOREIGN KEY '{prevFk.Name}' (duplicate constraint names in CREATE TABLE are not recorded)"), out failure);
                            case FieldNameClash.Undecided:
                                return Fail(BindOpen("NotModelled.DdlFieldNamePair", fkFkClashUndecided!), out failure);
                        }
                        switch (FieldNameComparison.FieldNameLookupClashOf(prevFk.Fields[0], fkCol.Name, sortOrder, out string? fkColOverlapUndecided))
                        {
                            case FieldNameClash.Duplicate:
                                return Fail(BindOpen("NotModelled.DdlForeignKey", $"multiple FOREIGN KEY constraints on the same child column '{fkCol.Name}' are not recorded"), out failure);
                            case FieldNameClash.Undecided:
                                return Fail(BindOpen("NotModelled.DdlFieldNamePair", fkColOverlapUndecided!), out failure);
                        }
                        if (NamesEqual(prevFk.ReferencedTable, refTableName))
                        {
                            return Fail(BindOpen("NotModelled.DdlForeignKey", $"multiple FOREIGN KEY constraints referencing the same parent table '{refTableName}' in one CREATE TABLE are not recorded"), out failure);
                        }
                    }
                    if (!TryResolveReferencedColumns(database, sortOrder, refTableName, refCols, out List<string>? refBoundCols, out SqlFailure? refFailure))
                    {
                        return Fail(refFailure!, out failure);
                    }
                    if (database is ISqlSchemaDatabase sdParentUse && sdParentUse.IsTableInUse(refTableName))
                    {
                        return Fail(BindOpen("NotModelled.DdlTableInUsePrecedence", $"held referenced parent table '{refTableName}' in CREATE TABLE FOREIGN KEY"), out failure);
                    }
                    boundForeignKeys.Add(new NewForeignKey(fkName, [fkCol.Name], refTableName, refBoundCols!, OnDeleteCascade: false, OnUpdateCascade: false, IsGeneratedName: false));
                }
            }
            else
            {
                (string? fkName, IReadOnlyList<string> fkCols, string refTableName, IReadOnlyList<string>? refCols, bool onDeleteCascade, bool onUpdateCascade) = foreignKeys[0];
                bool isSelfRef = NamesEqual(stmt.TableName, refTableName);
                bool isNoPkFk = primaryKeys.Count == 0
                    && indexes is null
                    && route == SchemaRoute.Sql
                    && uniqueConstraints.Count == 0
                    && !onDeleteCascade
                    && !onUpdateCascade
                    && !isSelfRef
                    && fkCols.Count == 1
                    && firstLvalIdx < 0
                    && !stmt.Columns.Any(c => c.Nullability == DdlNullability.NotNull);
                if (!isNoPkFk && (primaryKeys.Count != 1 || indexes is null || indexes[0].Fields.Count != 1))
                {
                    return Fail(BindOpen("NotModelled.DdlForeignKey", "CREATE TABLE with FOREIGN KEY requires one single-column PRIMARY KEY (or single-column SQL Long FK without PK: evidence/r-q34-ddl-sweep/fk-*, evidence/r-q86-ready-gate/ddl-fk-unique-no-pk-empty-multidrop-accdb)"), out failure);
                }
                if (uniqueConstraints.Count > 0 && route is not (SchemaRoute.Sql or SchemaRoute.Ado))
                {
                    return Fail(BindOpen("NotModelled.DdlForeignKey", $"CREATE TABLE combining FOREIGN KEY with UNIQUE on {route} route is not recorded"), out failure);
                }
                if (stmt.Columns.Any(c => c.Nullability == DdlNullability.NotNull) && route is not (SchemaRoute.Sql or SchemaRoute.Ado))
                {
                    return Fail(BindOpen("NotModelled.DdlForeignKey", $"CREATE TABLE combining FOREIGN KEY with NOT NULL columns on {route} route is not recorded"), out failure);
                }
                if ((onDeleteCascade || onUpdateCascade) && route != SchemaRoute.Ado)
                {
                    if (route == SchemaRoute.Sql)
                    {
                        // evidence/r-q107-ready-gate/ddl-fk-multi-unnamed-and-notnull-accdb-mdb (193db78bf7.a1 calls 25-27, 154-156):
                        // DAO ON DELETE/UPDATE CASCADE fails ACE 3289 ("Syntax error in CONSTRAINT clause.").
                        return Fail(BindAce(3289, SqlMessages.ConstraintSyntaxError), out failure);
                    }
                    return Fail(BindOpen("NotModelled.DdlForeignKeyAction", "ON DELETE/UPDATE CASCADE is recorded only on the ADO route (evidence/r-q34-ddl-sweep/fk-cascade-*-ado, r-q50-jk44-ddl-vis/ddl-multi-constraint-table-*, r-q107-ready-gate/ddl-fk-multi-unnamed-and-notnull-accdb-mdb)"), out failure);
                }
                bool allowUnnamedWithPk = fkName is null
                    && !isNoPkFk
                    && !indexes![0].IsGeneratedName
                    && route is SchemaRoute.Sql or SchemaRoute.Ado
                    && fkCols.Count == 1
                    && !isSelfRef
                    && !onDeleteCascade
                    && !onUpdateCascade
                    && uniqueConstraints.Count == 0
                    && checkConstraints.Count == 0
                    && firstLvalIdx < 0
                    && !stmt.Columns.Any(c => c.Nullability == DdlNullability.NotNull || c.DefaultExpression is not null);
                if (fkName is null && !isNoPkFk && !allowUnnamedWithPk)
                {
                    return Fail(BindOpen("NotModelled.DdlForeignKey", "unnamed FOREIGN KEY constraint is only modelled for single-column Long FK without PK (SQL) or alongside one single-column PK (SQL/ADO: evidence/r-q107-ready-gate/ddl-fk-multi-unnamed-and-notnull-accdb-mdb)"), out failure);
                }
                bool fkGenerated = fkName is null;
                string resolvedFkName = fkName ?? SchemaWriter.GenerateUnnamedForeignKeyName();
                if (isSelfRef && route is not (SchemaRoute.Sql or SchemaRoute.Ado))
                {
                    return Fail(BindOpen("NotModelled.DdlForeignKey", $"self-referencing FOREIGN KEY '{resolvedFkName}' on {route} route is not recorded"), out failure);
                }
                if (isSelfRef
                    && route == SchemaRoute.Ado
                    && (fkCols.Count != 1
                        || fkGenerated
                        || onUpdateCascade
                        || uniqueConstraints.Count > 0
                        || checkConstraints.Count > 0
                        || firstLvalIdx >= 0
                        || stmt.Columns.Any(c => c.Nullability == DdlNullability.NotNull || c.DefaultExpression is not null)))
                {
                    return Fail(BindOpen("NotModelled.DdlForeignKey", $"ADO self-referencing FOREIGN KEY '{resolvedFkName}' with extra constraints/clauses is not recorded (evidence/r-q107-ready-gate/ddl-fk-multi-unnamed-and-notnull-accdb-mdb, evidence/r-q128-ddl-targeted/fk-create-and-alter-ado-*)"), out failure);
                }
                if (fkCols.Count is < 1 or > 3
                    || (fkCols.Count == 3 && (fkGenerated || isSelfRef || onDeleteCascade || onUpdateCascade || route is not (SchemaRoute.Sql or SchemaRoute.Ado))))
                {
                    return Fail(BindOpen(
                        fkCols.Count == 3 && (onDeleteCascade || onUpdateCascade) ? "NotModelled.DdlForeignKeyAction" : "NotModelled.DdlForeignKey",
                        $"FOREIGN KEY with {fkCols.Count} columns{(onDeleteCascade || onUpdateCascade ? " and CASCADE" : "")} is not modelled in SchemaWriter (evidence/r-q34-ddl-sweep/fk-* and evidence/r-q128-ddl-targeted/fk-create-and-alter-* record 1-3 non-cascading columns and 1-2 cascading columns)"), out failure);
                }
                var fkBoundCols = new List<string>(fkCols.Count);
                foreach (string fkColName in fkCols)
                {
                    if (!TryResolveFieldName(fkColName, colNames, sortOrder, out int fkIdx, out SqlFailure? fkUndecided) || fkIdx < 0)
                    {
                        return Fail(fkUndecided ?? BindAce(3409, SqlMessages.InvalidIndexOrRelationField(fkColName)), out failure);
                    }
                    DdlColumnDef fkCol = columns[fkIdx];
                    // evidence/r-q104-ready-gate/ddl-unique-fk-and-alter-constraints-accdb-mdb,
                    // evidence/r-q128-ddl-targeted/fk-create-and-alter-{dao,ado}-{accdb,mdb}:
                    // named non-self-ref SQL & ADO CREATE TABLE FOREIGN KEY admits 1-3 non-cascading (or 1-2 cascading) columns
                    // over Long, Text, DateTime, Currency, Double, Guid without CHECK/DEFAULT.
                    bool admittedTargetedFkType = !isSelfRef
                        && !fkGenerated
                        && route is SchemaRoute.Sql or SchemaRoute.Ado
                        && checkConstraints.Count == 0
                        && !columns.Any(static c => c.DefaultExpression is not null)
                        && (fkCols.Count <= 2 || (!onDeleteCascade && !onUpdateCascade))
                        && fkCol.DataType.Kind is DdlTypeKind.Long or DdlTypeKind.Text or DdlTypeKind.DateTime or DdlTypeKind.Currency or DdlTypeKind.Double or DdlTypeKind.Guid;
                    if (fkCol.DataType.Kind != DdlTypeKind.Long && !admittedTargetedFkType)
                    {
                        return Fail(BindOpen("NotModelled.DdlForeignKey", $"FOREIGN KEY on {fkCol.DataType.Kind} column '{fkCol.Name}' is not recorded (evidence/r-q34-ddl-sweep/fk-*, r-q104, and r-q128-ddl-targeted record Long, Text, DateTime, Currency, Double, and Guid)"), out failure);
                    }
                    fkBoundCols.Add(fkCol.Name);
                }
                if (indexes is not null)
                {
                    foreach (NewIndex existingIdx in indexes)
                    {
                        switch (FieldNameComparison.ConstraintNameLookupClashOf(existingIdx.Name, resolvedFkName, sortOrder, out string? fkClashUndecided))
                        {
                            case FieldNameClash.Duplicate:
                                return Fail(BindOpen("NotModelled.DdlForeignKey", $"FOREIGN KEY '{resolvedFkName}' clashes with {(existingIdx.PrimaryKey ? "PRIMARY KEY" : "UNIQUE constraint")} '{existingIdx.Name}' (duplicate constraint names in CREATE TABLE are not recorded)"), out failure);
                            case FieldNameClash.Undecided:
                                return Fail(BindOpen("NotModelled.DdlFieldNamePair", fkClashUndecided!), out failure);
                        }
                        if (!existingIdx.PrimaryKey)
                        {
                            foreach (string fkCol in fkBoundCols)
                            {
                                foreach (string idxCol in existingIdx.Fields)
                                {
                                    switch (FieldNameComparison.FieldNameLookupClashOf(fkCol, idxCol, sortOrder, out string? overlapUndecided))
                                    {
                                        case FieldNameClash.Duplicate:
                                            return Fail(BindOpen("NotModelled.DdlForeignKey", $"CREATE TABLE 1-to-1 FOREIGN KEY '{resolvedFkName}' overlapping UNIQUE constraint '{existingIdx.Name}' on '{fkCol}' is not recorded"), out failure);
                                        case FieldNameClash.Undecided:
                                            return Fail(BindOpen("NotModelled.DdlFieldNamePair", overlapUndecided!), out failure);
                                    }
                                }
                            }
                        }
                    }
                }
                List<string>? refBoundCols;
                if (isSelfRef)
                {
                    if (refCols is null)
                    {
                        refBoundCols = [.. indexes![0].Fields];
                    }
                    else
                    {
                        refBoundCols = new List<string>(refCols.Count);
                        foreach (string rc in refCols)
                        {
                            if (!TryResolveFieldName(rc, colNames, sortOrder, out int rcIdx, out SqlFailure? rcUndecided) || rcIdx < 0)
                            {
                                return Fail(rcUndecided ?? BindAce(3409, SqlMessages.InvalidIndexOrRelationField(rc)), out failure);
                            }
                            refBoundCols.Add(columns[rcIdx].Name);
                        }
                    }
                }
                else
                {
                    if (!TryResolveReferencedColumns(database, sortOrder, refTableName, refCols, out refBoundCols, out SqlFailure? refFailure))
                    {
                        return Fail(refFailure!, out failure);
                    }
                    if (database is ISqlSchemaDatabase sdParentUse && sdParentUse.IsTableInUse(refTableName))
                    {
                        return Fail(BindOpen("NotModelled.DdlTableInUsePrecedence", $"held referenced parent table '{refTableName}' in CREATE TABLE FOREIGN KEY"), out failure);
                    }
                }
                boundForeignKeys.Add(new NewForeignKey(resolvedFkName, fkBoundCols, refTableName, refBoundCols!, onDeleteCascade, onUpdateCascade, IsGeneratedName: fkGenerated));
            }
        }
        NewForeignKey? foreignKey = boundForeignKeys.Count == 1 ? boundForeignKeys[0] : null;
        IReadOnlyList<NewForeignKey>? extraForeignKeys = boundForeignKeys.Count > 1 ? boundForeignKeys : null;

        NewCheckConstraint? checkConstraint = null;
        if (checkConstraints.Count > 0)
        {
            if (route != SchemaRoute.Ado)
            {
                return Fail(BindAce(3289, SqlMessages.ConstraintSyntaxError), out failure);
            }
            if (checkConstraints.Count > 1)
            {
                return Fail(BindOpen("NotModelled.DdlCreateTableCheck", "multiple CHECK constraints in one CREATE TABLE are not recorded (evidence/r-q50-jk44-ddl-vis/ddl-multi-constraint-table-* records one)"), out failure);
            }
            (string? rawChkName, string chkExpr) = checkConstraints[0];
            string chkName = rawChkName ?? SchemaWriter.GenerateUnnamedCheckConstraintName();
            if (!TryBindCreateTableCheckColumn(chkExpr, columns, colNames, sortOrder, out string? chkColName, out string? chkCol2Name, out SqlFailure? chkFail))
            {
                return Fail(chkFail!, out failure);
            }
            if (indexes is not null)
            {
                foreach (NewIndex existingIdx in indexes)
                {
                    switch (FieldNameComparison.ConstraintNameLookupClashOf(existingIdx.Name, chkName, sortOrder, out string? chkClashUndecided))
                    {
                        case FieldNameClash.Duplicate:
                            return Fail(BindOpen("NotModelled.DdlDuplicateConstraintName", $"CHECK constraint '{chkName}' clashes with {(existingIdx.PrimaryKey ? "PRIMARY KEY" : "UNIQUE constraint")} '{existingIdx.Name}' (duplicate constraint names in CREATE TABLE are not recorded)"), out failure);
                        case FieldNameClash.Undecided:
                            return Fail(BindOpen("NotModelled.DdlFieldNamePair", chkClashUndecided!), out failure);
                    }
                }
            }
            if (foreignKey is not null)
            {
                switch (FieldNameComparison.ConstraintNameLookupClashOf(foreignKey.Name, chkName, sortOrder, out string? chkFkClashUndecided))
                {
                    case FieldNameClash.Duplicate:
                        return Fail(BindOpen("NotModelled.DdlDuplicateConstraintName", $"CHECK constraint '{chkName}' clashes with FOREIGN KEY '{foreignKey.Name}' (duplicate constraint names in CREATE TABLE are not recorded)"), out failure);
                    case FieldNameClash.Undecided:
                        return Fail(BindOpen("NotModelled.DdlFieldNamePair", chkFkClashUndecided!), out failure);
                }
            }
            checkConstraint = new NewCheckConstraint(chkName, chkColName!, chkExpr.Trim(), chkCol2Name);
        }

        failure = null;
        return new BoundDdl(stmt, BoundDdlKind.CreateTable, CreateTable: new CreateTableRequest(stmt.TableName, fields, route, indexes, foreignKey, CheckConstraint: checkConstraint, ForeignKeys: extraForeignKeys));
    }

    private static bool TryBindCreateTableCheckColumn(
        string expression,
        IReadOnlyList<DdlColumnDef> columns,
        IReadOnlyList<string> colNames,
        TextSortOrder? sortOrder,
        out string? columnName,
        out string? secondColumnName,
        out SqlFailure? failure)
    {
        columnName = null;
        secondColumnName = null;
        failure = null;
        string trimmed = expression.Trim();
        if (CheckConstraintExpression.TryParse(trimmed, out CheckConstraintExpression? parsed, out _, allowCompoundAnd: true, allowTwoColumn: true))
        {
            if (!TryResolveFieldName(parsed!.ColumnName, colNames, sortOrder, out int idx, out SqlFailure? undecided))
            {
                failure = undecided;
                return false;
            }
            if (idx < 0)
            {
                failure = BindOpen("NotModelled.DdlCheckUnknownColumn", $"CHECK constraint references unknown column '{parsed.ColumnName}'");
                return false;
            }
            DdlColumnDef checkCol = columns[idx];
            if (parsed.LiteralKind == CheckLiteralKind.Column)
            {
                if (!TryResolveFieldName(parsed.RightColumnName!, colNames, sortOrder, out int idx2, out SqlFailure? undecided2))
                {
                    failure = undecided2;
                    return false;
                }
                if (idx2 < 0)
                {
                    failure = BindOpen("NotModelled.DdlCheckUnknownColumn", $"CHECK constraint references unknown column '{parsed.RightColumnName}'");
                    return false;
                }
                DdlColumnDef checkCol2 = columns[idx2];
                if (checkCol.DataType.Kind != DdlTypeKind.Long || checkCol2.DataType.Kind != DdlTypeKind.Long)
                {
                    failure = BindOpen("NotModelled.DdlCheckExpression", $"two-column CHECK constraint in CREATE TABLE compares {checkCol.Name} ({checkCol.DataType.Kind}) and {checkCol2.Name} ({checkCol2.DataType.Kind}); only Long columns are recorded");
                    return false;
                }
                if (idx >= idx2)
                {
                    failure = BindOpen("NotModelled.DdlCheckExpression", $"two-column CHECK constraint in CREATE TABLE referencing columns out of declaration order ('{checkCol.Name}', '{checkCol2.Name}') is not recorded");
                    return false;
                }
                columnName = checkCol.Name;
                secondColumnName = checkCol2.Name;
                return true;
            }
            if ((parsed.LiteralKind == CheckLiteralKind.Long && checkCol.DataType.Kind != DdlTypeKind.Long)
                || (parsed.LiteralKind == CheckLiteralKind.Text && checkCol.DataType.Kind != DdlTypeKind.Text))
            {
                failure = BindOpen("NotModelled.DdlCheckExpression", $"CHECK constraint in CREATE TABLE compares {checkCol.Name} ({checkCol.DataType.Kind}) against {parsed.LiteralKind} literal");
                return false;
            }
            columnName = checkCol.Name;
            return true;
        }
        failure = BindOpen("NotModelled.DdlCheckExpression", $"CHECK expression '{trimmed}' in CREATE TABLE is outside the recorded single-column / Long AND-range / two-column comparison subset");
        return false;
    }

    // ---- CREATE/DROP VIEW & PROCEDURE (ADO) ------------------------------------------------------------------------

    private static BoundDdl? BindCreateView(CreateViewStatement stmt, out SqlFailure? failure, SchemaRoute route)
    {
        if (route != SchemaRoute.Ado)
        {
            return Fail(BindAce(3290, SqlMessages.CreateTableSyntaxError), out failure);
        }
        if (!IsValidObjectName(stmt.ViewName))
        {
            return Fail(BindAce(3125, SqlMessages.InvalidObjectName(stmt.ViewName)), out failure);
        }
        QueryDefinitionCompilation compiled = QueryDefinitionCompiler.Compile(stmt.SelectSql, isAdoDdl: true, allowOwnerAccess: true);
        if (!compiled.Succeeded)
        {
            return Fail(compiled.Failure!, out failure);
        }
        if (compiled.Family != QueryFamily.Select)
        {
            return Fail(BindOpen("NotModelled.DdlCreateViewBody", $"CREATE VIEW '{stmt.ViewName}' with non-SELECT body ({compiled.Family}) is not recorded"), out failure);
        }
        if (compiled.Rows!.Any(r => r.Attribute == QueryAttributes.Parameter))
        {
            return Fail(BindOpen("NotModelled.DdlCreateViewParameters", $"CREATE VIEW '{stmt.ViewName}' with PARAMETERS is not recorded (r-q50-jk44-ddl-vis/ddl-view-create-drop-accdb, ddl-view-create-drop-mdb)"), out failure);
        }
        failure = null;
        return new BoundDdl(stmt, BoundDdlKind.CreateQuery, CreateQuery: new CreateQueryDefRequest(stmt.ViewName, compiled.Family, compiled.Rows!, IsAdoDdl: true));
    }

    private static BoundDdl? BindCreateProcedure(CreateProcedureStatement stmt, out SqlFailure? failure, SchemaRoute route)
    {
        if (route != SchemaRoute.Ado)
        {
            return Fail(BindAce(3290, SqlMessages.CreateTableSyntaxError), out failure);
        }
        if (!IsValidObjectName(stmt.ProcedureName))
        {
            return Fail(BindAce(3125, SqlMessages.InvalidObjectName(stmt.ProcedureName)), out failure);
        }
        string effectiveSql = stmt.BodySql;
        if (stmt.Parameters.Count > 0)
        {
            var sb = new StringBuilder("PARAMETERS ");
            for (int i = 0; i < stmt.Parameters.Count; i++)
            {
                DdlProcedureParameter p = stmt.Parameters[i];
                if (i > 0)
                {
                    sb.Append(", ");
                }
                if (p.WasDelimited || !IsPlainProcedureParameterName(p.Name))
                {
                    if (string.IsNullOrWhiteSpace(p.Name)
                        || p.Name.IndexOfAny(['[', ']']) >= 0
                        || p.Name.Any(char.IsControl))
                    {
                        return Fail(BindOpen("NotModelled.QueryDefDelimitedIdentifier", $"CREATE PROCEDURE parameter name '[{p.Name}]' contains disallowed bracket, whitespace-only, or control characters"), out failure);
                    }
                    sb.Append('[').Append(p.Name).Append("] ");
                }
                else
                {
                    sb.Append(p.Name).Append(' ');
                }
                switch (p.DataType.Kind)
                {
                    case DdlTypeKind.Long:
                        sb.Append("Long");
                        break;
                    case DdlTypeKind.Text when p.DataType.Size is > 0 and int sz:
                        sb.Append("Text(").Append(sz).Append(')');
                        break;
                    default:
                        return Fail(BindOpen("NotModelled.DdlProcedureParameterType", $"CREATE PROCEDURE parameter '{p.Name}' of type {p.DataType.Kind} (size {p.DataType.Size?.ToString() ?? "none"}) is not recorded (r-q50-jk44-ddl-vis/ddl-proc-create-exec-drop-* records LONG and TEXT(n))"), out failure);
                }
            }
            sb.Append("; ").Append(stmt.BodySql);
            effectiveSql = sb.ToString();
        }
        QueryDefinitionCompilation compiled = QueryDefinitionCompiler.Compile(effectiveSql, isAdoDdl: true);
        if (!compiled.Succeeded)
        {
            return Fail(compiled.Failure!, out failure);
        }
        if (stmt.Parameters.Count == 0 && compiled.Rows!.Any(static r => r.Attribute == QueryAttributes.Parameter))
        {
            return Fail(BindOpen("NotModelled.DdlCreateProcedureInlineParameters", $"CREATE PROCEDURE '{stmt.ProcedureName}' with an inline PARAMETERS clause inside the body is not recorded (r-q50-jk44-ddl-vis/ddl-proc-create-exec-drop-* declares parameters in the procedure header)"), out failure);
        }
        if (compiled.Family is not (QueryFamily.Select or QueryFamily.Update))
        {
            return Fail(BindOpen("NotModelled.DdlCreateProcedureBody", $"CREATE PROCEDURE '{stmt.ProcedureName}' with body family {compiled.Family} is not recorded (r-q50-jk44-ddl-vis/ddl-proc-create-exec-drop-* records SELECT and UPDATE)"), out failure);
        }
        failure = null;
        return new BoundDdl(stmt, BoundDdlKind.CreateQuery, CreateQuery: new CreateQueryDefRequest(stmt.ProcedureName, compiled.Family, compiled.Rows!, IsAdoDdl: true));
    }

    private static bool IsPlainProcedureParameterName(string name)
    {
        if (name.Length == 0 || !(char.IsLetter(name[0]) || name[0] == '_'))
        {
            return false;
        }
        foreach (char c in name)
        {
            bool valid = char.IsLetterOrDigit(c)
                || c == '_'
                || (c > 0x7F && !char.IsWhiteSpace(c) && !char.IsControl(c));
            if (!valid)
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsCalculatedColumn(ColumnDescriptor col) =>
        col.CalculatedResultType is not null || ScalarCodecs.IsCalculated(col, D.Payload);

    private static BoundDdl? BindDropQuery(DdlStatement stmt, string name, out SqlFailure? failure, SchemaRoute route)
    {
        if (route != SchemaRoute.Ado)
        {
            return Fail(BindAce(3295, SqlMessages.DropSyntaxError), out failure);
        }
        failure = null;
        return new BoundDdl(stmt, BoundDdlKind.DropQuery, DropQueryName: name);
    }

    private static bool TryResolveReferencedColumns(
        ISqlDatabase database,
        TextSortOrder? sortOrder,
        string refTableName,
        IReadOnlyList<string>? refColumns,
        out List<string>? resolvedColumns,
        out SqlFailure? failure)
    {
        resolvedColumns = null;
        failure = null;
        TableDefinition? refTable = FindTable(database, refTableName);
        if (refTable is null)
        {
            failure = BindAce(3371, SqlMessages.CannotFindTableOrConstraint);
            return false;
        }
        if (refColumns is null)
        {
            LogicalIndex? pkLogical = refTable.LogicalIndexes.FirstOrDefault(li => li.IndexType == D.IndexDescriptor.PrimaryKeyType);
            PhysicalIndex? pkPhys = pkLogical is null ? null : refTable.PhysicalIndexes.FirstOrDefault(pi => pi.Number == pkLogical.PhysicalNumber);
            if (pkPhys is null)
            {
                failure = BindAce(3609, SqlMessages.NoUniqueReferencedIndex);
                return false;
            }
            var cols = new List<string>(pkPhys.Columns.Count);
            foreach (IndexColumn ic in pkPhys.Columns)
            {
                ColumnDescriptor? c = refTable.Columns.FirstOrDefault(col => col.PhysicalNumber == ic.PhysicalNumber);
                if (c is null)
                {
                    failure = BindAce(3609, SqlMessages.NoUniqueReferencedIndex);
                    return false;
                }
                cols.Add(c.Name);
            }
            resolvedColumns = cols;
            return true;
        }
        IReadOnlyList<string> refColNames = [.. refTable.Columns.Select(col => col.Name)];
        var explicitCols = new List<string>(refColumns.Count);
        foreach (string rc in refColumns)
        {
            if (!TryResolveFieldName(rc, refColNames, sortOrder, out int rcIdx, out SqlFailure? rcUndecided))
            {
                failure = rcUndecided;
                return false;
            }
            if (rcIdx < 0)
            {
                failure = BindAce(3409, SqlMessages.InvalidIndexOrRelationField(rc));
                return false;
            }
            explicitCols.Add(refTable.Columns[rcIdx].Name);
        }
        resolvedColumns = explicitCols;
        return true;
    }

    private static SqlFailure? ValidateDataType(string colName, DdlDataType dataType, ref int counterCount)
    {
        if (dataType.Kind == DdlTypeKind.Counter)
        {
            if (dataType.Increment == 0)
            {
                // r-def-expr-sql/ddl-counter-seed-increment: Cs4 COUNTER(1, 0) -> 3001.
                return BindAce(3001, SqlMessages.InvalidArgument);
            }
            counterCount++;
            if (counterCount > 1)
            {
                // r-def-expr-sql/ddl-counter-seed-increment: Cs11 -> 3090.
                return BindAce(3090, SqlMessages.MultipleAutoNumber);
            }
        }
        if (dataType.Kind is DdlTypeKind.Text or DdlTypeKind.FixedText && dataType.Size > 255)
        {
            // r-def-expr-sql/ddl-type-names-accdb: TEXT(256) / VARCHAR(256) -> 3382.
            return BindAce(3382, SqlMessages.FieldSizeTooLong(colName));
        }
        return null;
    }

    private static SqlFailure? ValidateForeignKey(
        ISqlDatabase database,
        TextSortOrder? sortOrder,
        string? creatingTable,
        IReadOnlyList<DdlColumnDef>? creatingCols,
        List<(string? Name, IReadOnlyList<string> Columns)>? creatingPks,
        List<(string? Name, IReadOnlyList<string> Columns)>? creatingUqs,
        IReadOnlyList<string> fkColumns,
        string refTableName,
        IReadOnlyList<string>? refColumns,
        TableDefinition? alterSourceTable = null)
    {
        IReadOnlyList<string>? creatingColNames = creatingCols is null ? null : [.. creatingCols.Select(c => c.Name)];
        bool selfRef = creatingTable is not null && NamesEqual(creatingTable, refTableName);
        if (selfRef)
        {
            IReadOnlyList<string> targetCols;
            if (refColumns is null)
            {
                if (creatingPks is null || creatingPks.Count == 0)
                {
                    return BindAce(3609, SqlMessages.NoUniqueReferencedIndex);
                }
                targetCols = creatingPks[0].Columns;
            }
            else
            {
                targetCols = refColumns;
                foreach (string rc in targetCols)
                {
                    if (!TryResolveFieldName(rc, creatingColNames!, sortOrder, out int rcIdx, out SqlFailure? rcUndecided))
                    {
                        return rcUndecided;
                    }
                    if (rcIdx < 0)
                    {
                        return BindAce(3409, SqlMessages.InvalidIndexOrRelationField(rc));
                    }
                }
            }
            if (fkColumns.Count != targetCols.Count)
            {
                return BindAce(3368, SqlMessages.RelationshipColumnMismatch);
            }
            for (int i = 0; i < fkColumns.Count; i++)
            {
                if (!TryResolveFieldName(fkColumns[i], creatingColNames!, sortOrder, out int fkIdx, out SqlFailure? fkUndecided))
                {
                    return fkUndecided;
                }
                if (fkIdx < 0)
                {
                    return BindAce(3409, SqlMessages.InvalidIndexOrRelationField(fkColumns[i]));
                }
                if (!TryResolveFieldName(targetCols[i], creatingColNames!, sortOrder, out int pkIdx, out SqlFailure? pkUndecided))
                {
                    return pkUndecided;
                }
                if (pkIdx < 0)
                {
                    return BindAce(3409, SqlMessages.InvalidIndexOrRelationField(targetCols[i]));
                }
                byte fkType = DdlTypeToNativeType(creatingCols![fkIdx].DataType.Kind);
                byte pkType = DdlTypeToNativeType(creatingCols![pkIdx].DataType.Kind);
                if (fkType != pkType)
                {
                    return BindOpen("NotModelled.DdlForeignKeyTypeMismatch", "foreign key column type mismatch in SQL DDL (3368 is recorded only for DAO CreateRelation and SQL column-count mismatch)");
                }
            }
            if (!TryMatchesConstraint(creatingPks, targetCols, sortOrder, out bool matchesPk, out SqlFailure? pkMatchUndecided))
            {
                return pkMatchUndecided;
            }
            if (!TryMatchesConstraint(creatingUqs, targetCols, sortOrder, out bool matchesUq, out SqlFailure? uqMatchUndecided))
            {
                return uqMatchUndecided;
            }
            if (!matchesPk && !matchesUq)
            {
                return BindAce(3609, SqlMessages.NoUniqueReferencedIndex);
            }
            return null;
        }

        TableDefinition? refTable = FindTable(database, refTableName);
        if (refTable is null)
        {
            // r-def-expr-sql/ddl-fk-actions: Fx3 REFERENCES Nope (ID) -> 3371.
            return BindAce(3371, SqlMessages.CannotFindTableOrConstraint);
        }

        List<ColumnDescriptor> targetDescriptors;
        if (refColumns is null)
        {
            LogicalIndex? pkLogical = refTable.LogicalIndexes.FirstOrDefault(li => li.IndexType == D.IndexDescriptor.PrimaryKeyType);
            PhysicalIndex? pkPhys = pkLogical is null ? null : refTable.PhysicalIndexes.FirstOrDefault(pi => pi.Number == pkLogical.PhysicalNumber);
            if (pkPhys is null)
            {
                return BindAce(3609, SqlMessages.NoUniqueReferencedIndex);
            }
            targetDescriptors = [];
            foreach (IndexColumn ic in pkPhys.Columns)
            {
                ColumnDescriptor? c = refTable.Columns.FirstOrDefault(col => col.PhysicalNumber == ic.PhysicalNumber);
                if (c is null)
                {
                    return BindAce(3609, SqlMessages.NoUniqueReferencedIndex);
                }
                targetDescriptors.Add(c);
            }
        }
        else
        {
            IReadOnlyList<string> refColNames = [.. refTable.Columns.Select(col => col.Name)];
            targetDescriptors = new List<ColumnDescriptor>(refColumns.Count);
            foreach (string rc in refColumns)
            {
                if (!TryResolveFieldName(rc, refColNames, sortOrder, out int rcIdx, out SqlFailure? rcUndecided))
                {
                    return rcUndecided;
                }
                if (rcIdx < 0)
                {
                    // r-def-expr-sql/ddl-fk-actions: Fx4 REFERENCES Fp1 (Nope) -> 3409.
                    return BindAce(3409, SqlMessages.InvalidIndexOrRelationField(rc));
                }
                targetDescriptors.Add(refTable.Columns[rcIdx]);
            }
        }

        if (fkColumns.Count != targetDescriptors.Count)
        {
            // r-def-expr-sql/ddl-fk-actions: Fx2, Fx8 -> 3368.
            return BindAce(3368, SqlMessages.RelationshipColumnMismatch);
        }
        IReadOnlyList<string>? alterColNames = alterSourceTable is null ? null : [.. alterSourceTable.Columns.Select(c => c.Name)];
        for (int i = 0; i < fkColumns.Count; i++)
        {
            byte fkType;
            int foundCreating = -1;
            if (creatingColNames is not null)
            {
                if (!TryResolveFieldName(fkColumns[i], creatingColNames, sortOrder, out foundCreating, out SqlFailure? fkUndecided))
                {
                    return fkUndecided;
                }
            }
            if (foundCreating >= 0)
            {
                fkType = DdlTypeToNativeType(creatingCols![foundCreating].DataType.Kind);
            }
            else if (alterColNames is not null)
            {
                if (!TryResolveFieldName(fkColumns[i], alterColNames, sortOrder, out int foundExisting, out SqlFailure? fkUndecided))
                {
                    return fkUndecided;
                }
                if (foundExisting < 0)
                {
                    return BindAce(3409, SqlMessages.InvalidIndexOrRelationField(fkColumns[i]));
                }
                fkType = alterSourceTable!.Columns[foundExisting].TypeCode;
            }
            else
            {
                return BindAce(3409, SqlMessages.InvalidIndexOrRelationField(fkColumns[i]));
            }
            if (fkType != targetDescriptors[i].TypeCode)
            {
                return BindOpen("NotModelled.DdlForeignKeyTypeMismatch", "foreign key column type mismatch in SQL DDL (3368 is recorded only for DAO CreateRelation and SQL column-count mismatch)");
            }
        }

        bool targetHasUnique = refTable.PhysicalIndexes.Any(pi =>
            pi.Unique(D.IndexDescriptor)
            && pi.Columns.Count == targetDescriptors.Count
            && Enumerable.Range(0, targetDescriptors.Count).All(i => pi.Columns[i].PhysicalNumber == targetDescriptors[i].PhysicalNumber));
        if (!targetHasUnique)
        {
            // r-def-expr-sql/ddl-fk-actions: Fx5 REFERENCES Fc1 (PID) -> 3609.
            return BindAce(3609, SqlMessages.NoUniqueReferencedIndex);
        }
        return null;
    }

    private static bool TryMatchesConstraint(
        List<(string? Name, IReadOnlyList<string> Columns)>? list,
        IReadOnlyList<string> cols,
        TextSortOrder? sortOrder,
        out bool matched,
        out SqlFailure? undecided)
    {
        matched = false;
        undecided = null;
        if (list is null)
        {
            return true;
        }
        foreach ((_, IReadOnlyList<string> c) in list)
        {
            if (c.Count != cols.Count)
            {
                continue;
            }
            bool allMatch = true;
            for (int i = 0; i < cols.Count; i++)
            {
                switch (FieldNameComparison.FieldNameLookupClashOf(c[i], cols[i], sortOrder, out string? why))
                {
                    case FieldNameClash.Undecided:
                        undecided = BindOpen("NotModelled.DdlFieldNamePair", why!);
                        return false;
                    case FieldNameClash.None:
                        allMatch = false;
                        break;
                }
                if (!allMatch)
                {
                    break;
                }
            }
            if (allMatch)
            {
                matched = true;
                return true;
            }
        }
        return true;
    }

    private static byte DdlTypeToNativeType(DdlTypeKind kind) => kind switch
    {
        DdlTypeKind.YesNo => NativeTypes.Boolean,
        DdlTypeKind.Byte => NativeTypes.Byte,
        DdlTypeKind.Short => NativeTypes.Integer,
        DdlTypeKind.Long or DdlTypeKind.Counter => NativeTypes.Long,
        DdlTypeKind.Currency => NativeTypes.Currency,
        DdlTypeKind.Single => NativeTypes.Single,
        DdlTypeKind.Double => NativeTypes.Double,
        DdlTypeKind.DateTime => NativeTypes.DateTime,
        DdlTypeKind.Binary or DdlTypeKind.VarBinary => NativeTypes.Binary,
        DdlTypeKind.Text or DdlTypeKind.FixedText => NativeTypes.Text,
        DdlTypeKind.LongBinary => NativeTypes.Ole,
        DdlTypeKind.Memo => NativeTypes.Memo,
        DdlTypeKind.Guid => NativeTypes.Guid,
        DdlTypeKind.Numeric or DdlTypeKind.Decimal => NativeTypes.Numeric,
        DdlTypeKind.BigInt => NativeTypes.BigInt,
        DdlTypeKind.DateTime2 => NativeTypes.ExtendedDateTime,
        _ => 0,
    };

    // ---- CREATE [UNIQUE] INDEX -------------------------------------------------------------------------------------

    private static BoundDdl? BindCreateIndex(CreateIndexStatement stmt, ISqlDatabase database, out SqlFailure? failure, SchemaRoute route = SchemaRoute.Sql)
    {
        bool linked = IsLinked(database, stmt.TableName);
        TableDefinition? table = linked ? null : FindTable(database, stmt.TableName);
        bool inUse = table is not null && database is ISqlSchemaDatabase sdUse && sdUse.IsTableInUse(stmt.TableName);

        if (!IsValidObjectName(stmt.IndexName))
        {
            if (linked || table is null || inUse)
            {
                return Fail(BindOpen("NotModelled.DdlErrorPrecedence", $"invalid index name '{stmt.IndexName}' against linked, missing, or in-use table '{stmt.TableName}'"), out failure);
            }
            return Fail(BindAce(3125, SqlMessages.InvalidObjectName(stmt.IndexName)), out failure);
        }
        if (linked)
        {
            return Fail(BindAce(3611, SqlMessages.CannotDdlLinkedTable), out failure);
        }
        if (table is null)
        {
            // r-def-expr-sql/ddl-index-forms: ix9 ON Nope -> 3371.
            return Fail(BindAce(3371, SqlMessages.CannotFindTableOrConstraint), out failure);
        }

        TextSortOrder? sortOrder = ResolveDdlSortOrder(database);
        SqlFailure? indexErr = ValidateCreateIndexBody(stmt, table, sortOrder, out List<ColumnDescriptor>? boundCols);
        if (inUse)
        {
            if (indexErr is not null)
            {
                return Fail(indexErr.IsNotModelled
                    ? indexErr
                    : BindOpen("NotModelled.DdlTableInUsePrecedence", $"held table '{stmt.TableName}' meets another CREATE INDEX error ({indexErr.Number})"), out failure);
            }
            // Recorded: CREATE UNIQUE INDEX on a held table fails 3211 before runtime duplicate-row 3022.
            return Fail(BindAce(3211, SqlMessages.TableInUse(stmt.TableName)), out failure);
        }
        if (indexErr is not null)
        {
            return Fail(indexErr, out failure);
        }

        // ---- Lowering to SchemaWriter.CreateIndexRequest ----

        bool primary = (stmt.Options & DdlIndexOptions.Primary) != 0;
        bool disallowNull = (stmt.Options & DdlIndexOptions.DisallowNull) != 0;
        bool ignoreNull = (stmt.Options & DdlIndexOptions.IgnoreNull) != 0;
        if (!primary && !stmt.Unique && stmt.Columns.Count == 1 && disallowNull && ignoreNull)
        {
            // r-def-expr-sql/ddl-index-forms calls 32, 37: single-column non-unique CREATE INDEX ... WITH IGNORE NULL DISALLOW NULL
            // (or DISALLOW NULL IGNORE NULL) on a table containing a Null value in the indexed column fails 3058.
            // When no Null value is present (or for UNIQUE/multi-column shapes), stays NotModelled.DdlIndexOptions.
            if (TableHasNullInColumns(database, table, boundCols!))
            {
                return Fail(BindAce(3058, SqlMessages.NullInIndex), out failure);
            }
        }
        if ((primary && (disallowNull || ignoreNull)) || (disallowNull && ignoreNull))
        {
            return Fail(BindOpen("NotModelled.DdlIndexOptions", "combining WITH PRIMARY with DISALLOW/IGNORE NULL, or DISALLOW NULL with IGNORE NULL, is not recorded in r-q21-ddl-types"), out failure);
        }
        // b3dde04c73.a1 & sort3-fr-accdb / sort3-fr-mdb & 7569501987.a1:
        // allow recorded 3-column non-unique (Text, Long, Double) shape IX_FKN3, 3-column Long shapes (UNIQUE or non-unique SQL:
        // IX_ABC, IX_MixDesc in 7569501987.a1 calls 111, 112, 130), and 2-column non-unique (Double, Text) shape IX_FDK.
        bool allowedThreeColMixedFr = stmt.Columns.Count == 3
            && route == SchemaRoute.Sql
            && !stmt.Unique && !primary && !disallowNull && !ignoreNull
            && !stmt.Columns.Any(c => c.Descending)
            && boundCols![0].TypeCode == NativeTypes.Text
            && boundCols[1].TypeCode == NativeTypes.Long
            && boundCols[2].TypeCode == NativeTypes.Double;
        bool allowedThreeColLong = stmt.Columns.Count == 3
            && (stmt.Unique || route == SchemaRoute.Sql)
            && !primary && !disallowNull && !ignoreNull
            && boundCols!.All(c => c.TypeCode == NativeTypes.Long);
        // evidence/r-q128-ddl-targeted/unique-create-and-alter-{dao,ado}-{accdb,mdb}:
        // ascending SQL & ADO CREATE UNIQUE INDEX on 1-3 columns over Long, Text, DateTime, Currency, Double, Guid.
        bool allowedTargetedUniqueIndex = stmt.Unique
            && route is SchemaRoute.Sql or SchemaRoute.Ado
            && !primary && !disallowNull && !ignoreNull
            && stmt.Columns.Count is >= 1 and <= 3
            && !stmt.Columns.Any(c => c.Descending)
            && boundCols!.All(static c => c.TypeCode is NativeTypes.Long or NativeTypes.Text or NativeTypes.DateTime or NativeTypes.Currency or NativeTypes.Double or NativeTypes.Guid);
        // evidence/r-q86-ready-gate/ddl-10col-index-and-32index-multipage-accdb (7eededa746.a1 p0 -> p1: IX_W10 on W10(C1..C10)),
        // evidence/r-def-expr-sql/ddl-name-and-size-limits (24eb350589.a1 call 102: IX_W10 on Wi(c1..c10)):
        // shared ACCDB SQL non-unique ascending 4..10-column Long CREATE INDEX on an empty table
        // (Jet 4 MDB, exclusive session, populated table, and BeginTrans are gated in SchemaWriter).
        bool allowedWideLong = stmt.Columns.Count is >= 4 and <= 10
            && route == SchemaRoute.Sql
            && !stmt.Unique && !primary && !disallowNull && !ignoreNull
            && !stmt.Columns.Any(c => c.Descending)
            && boundCols!.All(c => c.TypeCode == NativeTypes.Long);
        if (stmt.Columns.Count is < 1 or > 10
            || (stmt.Columns.Count == 3 && !allowedThreeColMixedFr && !allowedThreeColLong && !allowedTargetedUniqueIndex)
            || (stmt.Columns.Count >= 4 && !allowedWideLong))
        {
            return Fail(BindOpen("NotModelled.DdlIndexShape", $"CREATE INDEX with {stmt.Columns.Count} columns is not modelled in SchemaWriter (r-q11/r-q21 record 1–2 columns; r-q58/r-q64/r-q128 record 3-column Long, IX_FKN3, and 3-column UNIQUE; r-q86 records 4–10-column ascending non-unique Long SQL CREATE INDEX)"), out failure);
        }
        // r-cplx-rebuild/create-rb-rich2-accdb, r-cplx-rebuild/create-rb-rich2-mdb (#10 IX_Parent_Name_Born: Text ASC, DateTime DESC),
        // r-sql-1/create-accdb-main, r-sql-1/create-mdb-main (#462 IX_AGI_gd: Long ASC, Double DESC),
        // b3dde04c73.a1 / sort3-fr-*: (Long DESC, Double ASC) & (Double ASC, Text ASC).
        bool hasExtendedTwoColMix = stmt.Columns.Count == 2
            && !stmt.Unique
            && !primary
            && !disallowNull
            && !ignoreNull
            && ((boundCols![0].TypeCode == NativeTypes.Long && stmt.Columns[0].Descending
                && boundCols[1].TypeCode == NativeTypes.Double && !stmt.Columns[1].Descending)
                || (route == SchemaRoute.Sql
                    && ((boundCols[0].TypeCode == NativeTypes.Double && !stmt.Columns[0].Descending
                            && boundCols[1].TypeCode == NativeTypes.Text && !stmt.Columns[1].Descending)
                        || (boundCols[0].TypeCode == NativeTypes.Long && !stmt.Columns[0].Descending
                            && boundCols[1].TypeCode == NativeTypes.Double && stmt.Columns[1].Descending)
                        || (boundCols[0].TypeCode == NativeTypes.Text && !stmt.Columns[0].Descending
                            && boundCols[1].TypeCode == NativeTypes.DateTime && stmt.Columns[1].Descending)
                        // evidence/r-q105-ready-gate/ddl-datetime-and-composite-pk-index-accdb-mdb (eec9a5ae3a.a1 calls 21, 142 IX_Ser_Day_Desc):
                        || (boundCols[0].TypeCode == NativeTypes.Long && !stmt.Columns[0].Descending
                            && boundCols[1].TypeCode == NativeTypes.DateTime && stmt.Columns[1].Descending)
                        // evidence/r-sort-3b/memo-index-ddl (0507afe592.a1 calls 66 IX_TKMK, 68 IX_MKTK; frozen r-sort-3b-memo-index-ddl.accdb p50, p51):
                        || (boundCols[0].TypeCode == NativeTypes.Text && !stmt.Columns[0].Descending
                            && boundCols[1].TypeCode == NativeTypes.Memo && !stmt.Columns[1].Descending)
                        || (boundCols[0].TypeCode == NativeTypes.Memo && !stmt.Columns[0].Descending
                            && boundCols[1].TypeCode == NativeTypes.Text && !stmt.Columns[1].Descending)
                        // evidence/r-q111-ready-gate/sort-multipage-len-series-and-memo-alter-keep-pages-accdb-mdb (63802b5fea.a1
                        // calls 321-325, 332-336, 378-382, 389-393; hxa, hxm):
                        // ACCDB & Jet 4 MDB SQL non-unique ascending 2-column CREATE INDEX on (Text, Double|Currency|DateTime|Guid|YesNo).
                        || (boundCols[0].TypeCode == NativeTypes.Text && !stmt.Columns[0].Descending
                            && !stmt.Columns[1].Descending
                            && boundCols[1].TypeCode is NativeTypes.Double or NativeTypes.Currency or NativeTypes.DateTime or NativeTypes.Guid or NativeTypes.Boolean))));
        for (int i = 0; i < boundCols!.Count; i++)
        {
            ColumnDescriptor col = boundCols[i];
            if (col.TypeCode is NativeTypes.Long or NativeTypes.Text)
            {
                continue;
            }
            if (allowedTargetedUniqueIndex)
            {
                continue;
            }
            if (col.TypeCode is NativeTypes.Double or NativeTypes.DateTime or NativeTypes.Guid or NativeTypes.Memo
                or NativeTypes.Numeric or NativeTypes.Binary or NativeTypes.BigInt or NativeTypes.ExtendedDateTime
                or NativeTypes.Currency or NativeTypes.Boolean)
            {
                bool allowedDoubleIgnoreNull = col.TypeCode == NativeTypes.Double && ignoreNull && !primary && !stmt.Unique && !disallowNull && stmt.Columns.Count == 1;
                bool allowedMixedDouble = col.TypeCode == NativeTypes.Double && (hasExtendedTwoColMix || allowedThreeColMixedFr);
                bool allowedMixedDateTime = col.TypeCode == NativeTypes.DateTime && hasExtendedTwoColMix;
                bool allowedMixedMemo = col.TypeCode == NativeTypes.Memo && hasExtendedTwoColMix;
                bool allowedMixedCurrencyGuidYesNo = col.TypeCode is NativeTypes.Currency or NativeTypes.Guid or NativeTypes.Boolean && hasExtendedTwoColMix;
                bool allowedCurrency = col.TypeCode == NativeTypes.Currency && !primary && !stmt.Unique && !disallowNull && !ignoreNull && stmt.Columns.Count == 1;
                // evidence/r-q111-ready-gate/sort-multipage-len-series-and-memo-alter-keep-pages-accdb-mdb (63802b5fea.a1
                // calls 231, 300 IX_MK2_A): ADO non-unique single-column ascending CREATE INDEX on Memo (ACCDB & Jet 4 MDB).
                bool allowedAdoSingleAscMemo = route == SchemaRoute.Ado
                    && col.TypeCode == NativeTypes.Memo
                    && !stmt.Unique && !primary && !disallowNull && !ignoreNull
                    && stmt.Columns.Count == 1
                    && !stmt.Columns[0].Descending;
                if ((route != SchemaRoute.Sql && !allowedAdoSingleAscMemo)
                    || (!allowedMixedDouble && !allowedMixedDateTime && !allowedMixedMemo && !allowedMixedCurrencyGuidYesNo && !allowedCurrency
                        && (col.TypeCode == NativeTypes.Boolean || stmt.Columns.Count != 1 || primary || disallowNull || (ignoreNull && !allowedDoubleIgnoreNull))))
                {
                    return Fail(BindOpen("NotModelled.DdlIndexKeyType", $"CREATE INDEX on native type 0x{col.TypeCode:X2} via {route} with {stmt.Columns.Count} column(s) or PRIMARY/DISALLOW NULL/IGNORE NULL options is not recorded (r-q44/r-q47/r-q49/r-q51/r-q59 record supported options only)"), out failure);
                }
                // evidence/r-sort-3b/memo-index-ddl (0507afe592.a1 call 64 IX_MKD; frozen r-sort-3b-memo-index-ddl.accdb p49):
                // non-unique ACCDB SQL descending CREATE INDEX on Memo (0x0C) is recorded (Jet 4 MDB gated in SchemaWriter);
                // UNIQUE descending Memo stays refused.
                if (col.TypeCode == NativeTypes.Memo && stmt.Columns[i].Descending && (stmt.Unique || stmt.Columns.Count != 1))
                {
                    return Fail(BindOpen("NotModelled.DdlIndexKeyType", "descending UNIQUE or multi-column CREATE INDEX on Memo (0x0C) is not recorded (evidence/r-sort-3b/memo-index-ddl records single-column non-unique DESC only)"), out failure);
                }
                if (stmt.Unique && col.TypeCode is NativeTypes.Numeric or NativeTypes.Binary or NativeTypes.BigInt)
                {
                    return Fail(BindOpen("NotModelled.DdlIndexKeyType", $"CREATE UNIQUE INDEX on native type 0x{col.TypeCode:X2} is not recorded (r-q47/r-q51 record non-unique single-column CREATE INDEX only)"), out failure);
                }
                if (stmt.Unique && col.TypeCode == NativeTypes.ExtendedDateTime && stmt.Columns[i].Descending)
                {
                    return Fail(BindOpen("NotModelled.DdlIndexKeyType", "descending CREATE UNIQUE INDEX on ExtendedDateTime (0x14) is not recorded (r-q49 records ascending UNIQUE only)"), out failure);
                }
                continue;
            }
            return Fail(BindOpen("NotModelled.DdlIndexKeyType", $"CREATE INDEX on native type 0x{col.TypeCode:X2} is not modelled in SchemaWriter (r-q11/r-q21/r-q44/r-q47/r-q49/r-q51 record Long, Text, Double, DateTime, GUID, Memo, Numeric, Binary, BigInt, and ExtendedDateTime)"), out failure);
        }

        var newIndex = new NewIndex(
            stmt.IndexName,
            [.. boundCols.Select(c => c.Name)],
            PrimaryKey: primary,
            Unique: stmt.Unique,
            DisallowNull: disallowNull,
            IgnoreNull: ignoreNull,
            Descending: stmt.Columns.Any(c => c.Descending) ? [.. stmt.Columns.Select(c => c.Descending)] : null);

        failure = null;
        return new BoundDdl(
            stmt,
            BoundDdlKind.CreateIndex,
            CreateIndex: new CreateIndexRequest(stmt.TableName, newIndex, route));
    }

    private static bool TableHasNullInColumns(ISqlDatabase database, TableDefinition table, IReadOnlyList<ColumnDescriptor> columns)
    {
        RowReader? reader = database.OpenRows(table, out _);
        if (reader is null)
        {
            return false;
        }
        using (reader)
        {
            for (RowId? rid = reader.Scan.Next(null); rid is { } r; rid = reader.Scan.Next(r))
            {
                reader.Position(r);
                for (int i = 0; i < columns.Count; i++)
                {
                    FieldResult read = reader.Read(columns[i]);
                    if (read.Succeeded && read.Value.Kind == NativeKind.Null)
                    {
                        return true;
                    }
                }
            }
        }
        return false;
    }

    private static SqlFailure? ValidateCreateIndexBody(
        CreateIndexStatement stmt,
        TableDefinition table,
        TextSortOrder? sortOrder,
        out List<ColumnDescriptor>? boundCols)
    {
        boundCols = null;
        if (stmt.Columns.Count > 10)
        {
            // r-def-expr-sql/ddl-name-and-size-limits: IX_W11 -> 3277.
            return BindAce(3277, SqlMessages.TooManyIndexFields);
        }
        if (table.LogicalIndexes.Any(li => NamesEqual(li.Name, stmt.IndexName)))
        {
            // r-cat-1/names: duplicate index name -> 3375.
            return BindAce(3375, SqlMessages.IndexAlreadyExists(stmt.TableName, stmt.IndexName));
        }
        if ((stmt.Options & DdlIndexOptions.Primary) != 0
            && table.LogicalIndexes.Any(li => li.IndexType == D.IndexDescriptor.PrimaryKeyType))
        {
            // r-def-expr-sql/ddl-index-forms: ix4/ix5 WITH PRIMARY when PK exists -> 3283.
            return BindAce(3283, SqlMessages.PrimaryKeyAlreadyExists);
        }

        IReadOnlyList<string> tableColNames = [.. table.Columns.Select(c => c.Name)];
        var seenCols = new List<string>(stmt.Columns.Count);
        var cols = new List<ColumnDescriptor>(stmt.Columns.Count);
        foreach (DdlIndexColumn ic in stmt.Columns)
        {
            if (!TryResolveFieldName(ic.Name, seenCols, sortOrder, out int seenIdx, out SqlFailure? dupUndecided))
            {
                return dupUndecided;
            }
            if (seenIdx >= 0)
            {
                // r-def-expr-sql/ddl-index-forms: ixg ON Dm (N, N) -> 3285.
                return BindAce(3285, SqlMessages.InvalidIndexDefinition);
            }
            seenCols.Add(ic.Name);
            if (!TryResolveFieldName(ic.Name, tableColNames, sortOrder, out int colIdx, out SqlFailure? lookupUndecided))
            {
                return lookupUndecided;
            }
            if (colIdx < 0 || table.Columns[colIdx].TypeCode == NativeTypes.Ole)
            {
                // r-def-expr-sql/ddl-index-forms (ix8), r-q-cursor-dao/index-nonindexable-types -> 3409.
                return BindAce(3409, SqlMessages.InvalidIndexOrRelationField(ic.Name));
            }
            cols.Add(table.Columns[colIdx]);
        }

        if (table.LogicalIndexes.Count >= 32)
        {
            // r-def-expr-sql/ddl-name-and-size-limits: IX_X33 -> 3626.
            return BindAce(3626, SqlMessages.TooManyIndexes(stmt.TableName));
        }
        boundCols = cols;
        return null;
    }

    // ---- DROP TABLE ------------------------------------------------------------------------------------------------

    private static BoundDdl? BindDropTable(DropTableStatement stmt, ISqlDatabase database, out SqlFailure? failure, SchemaRoute route = SchemaRoute.Sql)
    {
        if (stmt.TableNames.Count > 1)
        {
            // evidence/r-q86-ready-gate/ddl-fk-unique-no-pk-empty-multidrop-accdb (fe54e1aabd.a1 p6: DROP TABLE UqAnon, UqNamed),
            // evidence/r-def-expr-sql/ddl-drop-and-missing-objects (523ec80d33.a1 call 87: DROP TABLE U, One),
            // evidence/r-q100-ready-gate/ddl-alter-and-multidrop-edges-accdb-mdb (d63ac5c958.a1 calls 199, 212, 354, 367:
            // DROP TABLE D1, D2 via DAO and DROP TABLE D3, D4 via ADO on ACCDB & Jet 4 MDB):
            // multi-table DROP TABLE is recorded for 2 distinct existing local tables outside relationships and not in use.
            if (route is not (SchemaRoute.Sql or SchemaRoute.Ado) || stmt.TableNames.Count != 2)
            {
                return Fail(BindOpen("NotModelled.DdlMultiDropTable", $"multi-table DROP TABLE ({stmt.TableNames.Count} tables on {route} route) is not modelled"), out failure);
            }
            var requests = new List<DropTableRequest>(stmt.TableNames.Count);
            var seenNames = new List<string>(stmt.TableNames.Count);
            foreach (string tableName in stmt.TableNames)
            {
                if (IsLinked(database, tableName))
                {
                    return Fail(BindOpen("NotModelled.DdlMultiDropTable", $"multi-table DROP TABLE containing linked table '{tableName}' is not modelled"), out failure);
                }
                if (FindTable(database, tableName) is null)
                {
                    return Fail(BindOpen("NotModelled.DdlMultiDropTable", $"multi-table DROP TABLE with missing table '{tableName}' (partial rollback/error precedence) is not modelled"), out failure);
                }
                if (seenNames.Any(s => NamesEqual(s, tableName)))
                {
                    return Fail(BindOpen("NotModelled.DdlMultiDropTable", $"multi-table DROP TABLE repeating table '{tableName}' is not modelled"), out failure);
                }
                if (database is ISqlSchemaDatabase sdMulti && (sdMulti.IsTableInUse(tableName) || sdMulti.IsTableInRelationship(tableName)))
                {
                    return Fail(BindOpen("NotModelled.DdlMultiDropTable", $"multi-table DROP TABLE containing held or related table '{tableName}' is not modelled"), out failure);
                }
                seenNames.Add(tableName);
                requests.Add(new DropTableRequest(tableName, route));
            }
            failure = null;
            return new BoundDdl(stmt, BoundDdlKind.DropTable, DropTable: requests[0], DropTables: requests);
        }

        string name = stmt.TableNames[0];
        if (IsLinked(database, name))
        {
            failure = null;
            return new BoundDdl(stmt, BoundDdlKind.DropTable, DropTable: new DropTableRequest(name, SchemaRoute.Sql));
        }
        if (FindTable(database, name) is null)
        {
            // r-def-expr-sql/ddl-drop-and-missing-objects, r-sql-2-3/act-ddl-objects: missing table -> 3376.
            return Fail(BindAce(3376, SqlMessages.TableDoesNotExist(name)), out failure);
        }
        bool inUse = database is ISqlSchemaDatabase sdUse && sdUse.IsTableInUse(name);
        bool inRel = false;
        if (database is ISqlSchemaDatabase sd && sd.IsTableInRelationship(name))
        {
            // r-def-cat-txn/cat-drop-table-in-relation (calls 13, 26, 39), r-fix-cat-txn/cat-drop-table-in-relation
            // (calls 20, 40, 60, 82-93), r-def-expr-sql/ddl-drop-and-missing-objects (calls 62, 67, 72, 77):
            // ACE refuses DROP TABLE with 3281 only on the primary/parent side of a relationship; the foreign/child
            // side succeeds and deletes its relationship(s).
            inRel = sd.OpenSchemaWriter(out _) is { } writer
                ? writer.IsTablePrimaryInRelationship(name)
                : true;
        }
        if (inUse && inRel)
        {
            return Fail(BindOpen("NotModelled.DdlTableInUsePrecedence", $"held table '{name}' meets relationship error 3281 in DROP TABLE"), out failure);
        }
        if (inUse)
        {
            return Fail(BindAce(3211, SqlMessages.TableInUse(name)), out failure);
        }
        if (inRel)
        {
            // r-def-expr-sql/ddl-drop-and-missing-objects, r-def-cat-txn/cat-drop-table-in-relation -> 3281.
            return Fail(BindAce(3281, SqlMessages.CannotDeleteRelatedObject), out failure);
        }

        failure = null;
        return new BoundDdl(stmt, BoundDdlKind.DropTable, DropTable: new DropTableRequest(name, SchemaRoute.Sql));
    }

    // ---- DROP INDEX ------------------------------------------------------------------------------------------------

    private static BoundDdl? BindDropIndex(DropIndexStatement stmt, ISqlDatabase database, out SqlFailure? failure, SchemaRoute route = SchemaRoute.Sql)
    {
        if (IsLinked(database, stmt.TableName))
        {
            return Fail(BindAce(3611, SqlMessages.CannotDdlLinkedTable), out failure);
        }
        TableDefinition? table = FindTable(database, stmt.TableName);
        if (table is null)
        {
            // r-def-expr-sql/ddl-index-forms: DROP INDEX ix2 ON Nope -> 3371.
            return Fail(BindAce(3371, SqlMessages.CannotFindTableOrConstraint), out failure);
        }
        bool inUse = database is ISqlSchemaDatabase sdUse && sdUse.IsTableInUse(stmt.TableName);
        LogicalIndex? index = table.LogicalIndexes.FirstOrDefault(li => NamesEqual(li.Name, stmt.IndexName));
        bool inRel = index is not null && database is ISqlSchemaDatabase sd && sd.IsIndexInRelationship(stmt.TableName, index.Name);
        if (inUse)
        {
            if (inRel)
            {
                return Fail(BindOpen("NotModelled.DdlTableInUsePrecedence", $"held table '{stmt.TableName}' meets relationship error 3281 in DROP INDEX"), out failure);
            }
            // r-def-cursor-dao/err-drop-missing-index-column: open recordset on T yields 3211 for plain DROP INDEX and before 3372.
            return Fail(BindAce(3211, SqlMessages.TableInUse(stmt.TableName)), out failure);
        }
        if (index is null)
        {
            // r-def-expr-sql/ddl-index-forms, r-def-cursor-dao/err-drop-missing-index-column -> 3372.
            return Fail(BindAce(3372, SqlMessages.NoSuchIndex(stmt.IndexName, stmt.TableName)), out failure);
        }
        if (inRel)
        {
            // r-def-expr-sql/ddl-drop-and-missing-objects -> 3281.
            return Fail(BindAce(3281, SqlMessages.CannotDeleteRelatedObject), out failure);
        }
        if (route != SchemaRoute.Sql)
        {
            return Fail(BindOpen("NotModelled.DdlDropIndex", $"DROP INDEX on {route} route is not recorded (evidence/r-q44-ddl-alter-types/dropcon-drop-index-* records DAO/SQL only)"), out failure);
        }
        failure = null;
        return new BoundDdl(stmt, BoundDdlKind.DropIndex, DropIndex: new DropIndexRequest(stmt.TableName, index.Name, route));
    }

    // ---- ALTER TABLE -----------------------------------------------------------------------------------------------

    private static BoundDdl? BindAlterTable(AlterTableStatement stmt, ISqlDatabase database, out SqlFailure? failure, SchemaRoute route = SchemaRoute.Sql)
    {
        if (IsLinked(database, stmt.TableName))
        {
            // r-def-cat-txn/link-drop-delete-and-alter-link -> 3611.
            return Fail(BindAce(3611, SqlMessages.CannotDdlLinkedTable), out failure);
        }
        TableDefinition? table = FindTable(database, stmt.TableName);
        if (table is null)
        {
            // r-def-expr-sql/ddl-alter-column-forms: ALTER TABLE Nope ADD COLUMN Z LONG -> 3371.
            return Fail(BindAce(3371, SqlMessages.CannotFindTableOrConstraint), out failure);
        }
        bool inUse = database is ISqlSchemaDatabase sdUse && sdUse.IsTableInUse(stmt.TableName);
        string? fkParentName = stmt.Action switch
        {
            AddConstraintAlterAction { Constraint: { Kind: DdlConstraintKind.ForeignKey, RefTable: { } refTable } } => refTable,
            AddColumnsAlterAction { Columns: [{ Constraints: [{ Kind: DdlConstraintKind.ForeignKey, RefTable: { } colRefTable }] }] } => colRefTable,
            _ => null,
        };
        SqlFailure? dropFkParentErr = null;
        if (fkParentName is null && stmt.Action is DropConstraintAlterAction dropConAction)
        {
            LogicalIndex? dropFkIdx = table.LogicalIndexes.FirstOrDefault(li =>
                li.IndexType == 2 && li.RelatedTableType == 0x02 && NamesEqual(li.Name, dropConAction.ConstraintName));
            if (dropFkIdx is not null && database is ISqlSchemaDatabase sdRel)
            {
                SchemaWriter? relWriter = sdRel.OpenSchemaWriter(out string? relWriterFail);
                if (relWriter is null)
                {
                    dropFkParentErr = BindOpen("NotModelled.DdlAlterTable", $"cannot resolve parent table for FK constraint '{dropFkIdx.Name}': {relWriterFail}");
                }
                else if (!relWriter.TryGetRelationParentTable(dropFkIdx.Name, out fkParentName, out string? relLookupFail))
                {
                    dropFkParentErr = BindOpen("NotModelled.DdlAlterTable", $"cannot resolve parent table for FK constraint '{dropFkIdx.Name}': {relLookupFail}");
                }
            }
        }
        bool parentInUse = fkParentName is not null && database is ISqlSchemaDatabase sdParentUse && sdParentUse.IsTableInUse(fkParentName);
        SqlFailure? actionErr = ValidateAlterAction(stmt, table, database, route, out BoundDdl? boundPlan);
        if (inUse)
        {
            // r-def-cursor-dao/err-drop-missing-index-column: 3211 is recorded for plain ALTER TABLE DROP COLUMN and before 3381.
            // r-q54-excl-ddl-ix-cmd/excl-alter-add-drop-accdb (ALTER TABLE DROP COLUMN): ACE checks exclusive table access (3211).
            // r-fix-wire-ado/str-schema-change-isolated #8 (ALTER TABLE S ADD COLUMN X TEXT(10) on held table):
            // 3211 applies to valid modelled ADD COLUMN; unrecorded held-table ADD COLUMN types (TEXT(0), DOUBLE) stay NotModelled.DdlTableInUsePrecedence.
            if ((stmt.Action is DropColumnsAlterAction && actionErr is null or { IsNotModelled: true } or { Number: 3381 })
                || (stmt.Action is AddColumnsAlterAction addInUse && addInUse.Columns.All(static c => c.Constraints.Count == 0) && actionErr is null))
            {
                return Fail(BindAce(3211, SqlMessages.TableInUse(stmt.TableName)), out failure);
            }
            string detail = actionErr is null || actionErr.IsNotModelled
                ? $"held table '{stmt.TableName}' in ALTER TABLE ({stmt.Action.GetType().Name})"
                : $"held table '{stmt.TableName}' meets ALTER TABLE error ({actionErr.Number})";
            return Fail(BindOpen("NotModelled.DdlTableInUsePrecedence", detail), out failure);
        }
        if (parentInUse)
        {
            string fkKind = stmt.Action is DropConstraintAlterAction ? "DROP CONSTRAINT FOREIGN KEY" : "ADD CONSTRAINT FOREIGN KEY";
            string detail = actionErr is null || actionErr.IsNotModelled
                ? $"held referenced parent table '{fkParentName}' in ALTER TABLE {fkKind}"
                : $"held referenced parent table '{fkParentName}' meets ALTER TABLE error ({actionErr.Number})";
            return Fail(BindOpen("NotModelled.DdlTableInUsePrecedence", detail), out failure);
        }
        if (actionErr is not null)
        {
            return Fail(actionErr, out failure);
        }
        if (dropFkParentErr is not null)
        {
            return Fail(dropFkParentErr, out failure);
        }
        failure = null;
        return boundPlan;
    }

    private static SqlFailure? ValidateAlterAction(
        AlterTableStatement stmt,
        TableDefinition table,
        ISqlDatabase database,
        SchemaRoute route,
        out BoundDdl? boundPlan)
    {
        boundPlan = null;
        TextSortOrder? sortOrder = ResolveDdlSortOrder(database);
        IReadOnlyList<string> tableColNames = [.. table.Columns.Select(c => c.Name)];
        switch (stmt.Action)
        {
            case AddColumnsAlterAction addCols:
                {
                    int counterCount = table.Columns.Count(c => c.IsAutoNumber);
                    var addedCols = new List<DdlColumnDef>(addCols.Columns.Count);
                    var addedColNames = new List<string>(addCols.Columns.Count);
                    bool hasPk = table.LogicalIndexes.Any(li => li.IndexType == D.IndexDescriptor.PrimaryKeyType);
                    foreach (DdlColumnDef col in addCols.Columns)
                    {
                        if (!IsValidObjectName(col.Name))
                        {
                            return BindAce(3125, SqlMessages.InvalidObjectName(col.Name));
                        }
                        if (!TryResolveFieldName(col.Name, tableColNames, sortOrder, out int existingIdx, out SqlFailure? existingUndecided))
                        {
                            return existingUndecided!;
                        }
                        if (!TryResolveFieldName(col.Name, addedColNames, sortOrder, out int addedIdx, out SqlFailure? addedUndecided))
                        {
                            return addedUndecided!;
                        }
                        if (existingIdx >= 0 || addedIdx >= 0)
                        {
                            // r-def-expr-sql/ddl-alter-column-forms: ADD COLUMN ID LONG -> 3380.
                            return BindAce(3380, SqlMessages.FieldAlreadyExists(col.Name, stmt.TableName));
                        }
                        addedCols.Add(col);
                        addedColNames.Add(col.Name);
                        if (ValidateDataType(col.Name, col.DataType, ref counterCount) is { } typeErr)
                        {
                            return typeErr;
                        }
                        foreach (DdlColumnConstraint cc in col.Constraints)
                        {
                            if (cc.Name is not null && !IsValidObjectName(cc.Name))
                            {
                                return BindAce(3125, SqlMessages.InvalidObjectName(cc.Name));
                            }
                            if (cc.Kind == DdlConstraintKind.PrimaryKey)
                            {
                                if (hasPk)
                                {
                                    return BindAce(3283, SqlMessages.PrimaryKeyAlreadyExists);
                                }
                                if (col.DataType.Kind == DdlTypeKind.LongBinary)
                                {
                                    // evidence/r-def-expr-sql/ddl-index-forms, evidence/r-q-cursor-dao/index-nonindexable-types -> 3409.
                                    return BindAce(3409, SqlMessages.InvalidIndexOrRelationField(col.Name));
                                }
                                hasPk = true;
                            }
                            else if (cc.Kind == DdlConstraintKind.Unique)
                            {
                                if (col.DataType.Kind == DdlTypeKind.LongBinary)
                                {
                                    // evidence/r-def-expr-sql/ddl-index-forms, evidence/r-q-cursor-dao/index-nonindexable-types -> 3409.
                                    return BindAce(3409, SqlMessages.InvalidIndexOrRelationField(col.Name));
                                }
                            }
                            else if (cc.Kind == DdlConstraintKind.ForeignKey)
                            {
                                if (col.DataType.Kind == DdlTypeKind.LongBinary)
                                {
                                    // evidence/r-def-expr-sql/ddl-index-forms, evidence/r-q-cursor-dao/index-nonindexable-types -> 3409.
                                    return BindAce(3409, SqlMessages.InvalidIndexOrRelationField(col.Name));
                                }
                                if (ValidateForeignKey(database, sortOrder, null, addedCols, null, null, [col.Name], cc.RefTable!, cc.RefColumns, table) is { } fkErr)
                                {
                                    return fkErr;
                                }
                            }
                        }
                    }
                    if (table.Columns.Count + addCols.Columns.Count > 255)
                    {
                        return BindAce(3190, SqlMessages.TooManyFields);
                    }
                    if (addCols.Columns.Count > 1)
                    {
                        // evidence/r-q87-ready-gate/ddl-multi-add-col-and-2col-unique-accdb (ce8b1c4425.a1 p0 -> p1:
                        // ALTER TABLE At ADD COLUMN X4 LONG, X5 LONG) and evidence/r-def-expr-sql/ddl-alter-column-forms (calls 42, 51):
                        // shared ACCDB SQL 2-column nullable unconstrained LONG ADD.
                        if (route != SchemaRoute.Sql
                            || addCols.Columns.Count != 2
                            || addCols.Columns.Any(c =>
                                c.DataType.Kind != DdlTypeKind.Long
                                || c.Constraints.Count > 0
                                || c.WithCompression
                                || c.Nullability != DdlNullability.Unspecified
                                || c.DefaultExpression is not null))
                        {
                            return BindOpen("NotModelled.DdlAlterTable", "ALTER TABLE ADD COLUMN with multiple columns other than 2 SQL nullable unconstrained LONG columns is not modelled in SchemaWriter (evidence/r-q87-ready-gate/ddl-multi-add-col-and-2col-unique-accdb)");
                        }
                        NewField[] multiAddFields = [.. addCols.Columns.Select(c => new NewField(c.Name, NewFieldType.Long))];
                        boundPlan = new BoundDdl(
                            stmt,
                            BoundDdlKind.AlterAddColumn,
                            AlterAddColumn: new AlterAddColumnRequest(stmt.TableName, multiAddFields[0], route, AdditionalFields: multiAddFields[1..]));
                        return null;
                    }
                    DdlColumnDef addCol = addCols.Columns[0];
                    if (addCol.WithCompression)
                    {
                        return BindOpen("NotModelled.DdlAlterTable", $"ALTER TABLE ADD COLUMN '{addCol.Name}' WITH COMPRESSION is not modelled in SchemaWriter");
                    }
                    if (addCol.Nullability == DdlNullability.Null)
                    {
                        // evidence/r-q107-ready-gate/ddl-alter-column-and-constraint-edges-accdb-mdb (12d4695c51.a1 calls 56, 284):
                        // DAO SQL ALTER TABLE ... ADD COLUMN C6 LONG NULL admits explicit NULL as a plain nullable LONG column.
                        if (route != SchemaRoute.Sql
                            || addCol.DataType.Kind != DdlTypeKind.Long
                            || addCol.Constraints.Count > 0
                            || addCol.DefaultExpression is not null)
                        {
                            return BindOpen("NotModelled.DdlAlterTable", $"ALTER TABLE ADD COLUMN '{addCol.Name}' with explicit NULL clause is not modelled in SchemaWriter (evidence/r-q107-ready-gate/ddl-alter-column-and-constraint-edges-accdb-mdb records SQL LONG NULL)");
                        }
                    }
                    bool addRequired = addCol.Nullability == DdlNullability.NotNull;
                    NewIndex? inlineUniqueIndex = null;
                    NewForeignKey? inlineForeignKey = null;
                    if (addCol.Constraints.Count > 0)
                    {
                        // evidence/r-q89-ready-gate/ddl-alter-col-datetime-drop-constraint-and-fk-accdb (5fb76f825f.a1 p1-xa-unique, p4-uq-fk),
                        // evidence/r-def-expr-sql/ddl-alter-column-forms (calls 78, 330):
                        // shared ACCDB SQL ALTER TABLE ADD COLUMN admits:
                        //  - TEXT(1..255) UNIQUE (unnamed, nullable, uncompressed) -> Index_<8HEX>_<4HEX>_<4HEX> (0x81);
                        //  - LONG REFERENCES Parent (Col) (unnamed, nullable, non-self-ref, explicit single ref column) -> Rel_<8HEX>_<4HEX>_<4HEX>.
                        if (route != SchemaRoute.Sql || addCol.Constraints.Count != 1 || addRequired || addCol.DefaultExpression is not null)
                        {
                            return BindOpen("NotModelled.DdlAlterTable", $"ALTER TABLE ADD COLUMN '{addCol.Name}' with inline constraints on {route} route (count={addCol.Constraints.Count}, required={addRequired}, default={addCol.DefaultExpression is not null}) is not modelled in SchemaWriter");
                        }
                        DdlColumnConstraint inlineCon = addCol.Constraints[0];
                        if (inlineCon.Kind == DdlConstraintKind.Unique
                            && inlineCon.Name is null
                            && addCol.DataType.Kind == DdlTypeKind.Text)
                        {
                            int uqSize = addCol.DataType.Size ?? 255;
                            if (uqSize == 0)
                            {
                                return BindOpen("NotModelled.DdlTextZeroSize", $"TEXT(0) on ALTER TABLE ADD COLUMN '{addCol.Name}' is not modelled in SchemaWriter");
                            }
                            if (table.LogicalIndexes.Count >= 32)
                            {
                                return BindAce(3626, SqlMessages.TooManyIndexes(stmt.TableName));
                            }
                            string uqName = SchemaWriter.GenerateUnnamedPrimaryKeyIndexName();
                            inlineUniqueIndex = new NewIndex(uqName, [addCol.Name], PrimaryKey: false, Unique: true, IsGeneratedName: true);
                        }
                        else if (inlineCon.Kind == DdlConstraintKind.ForeignKey
                            && inlineCon.Name is null
                            && addCol.DataType.Kind == DdlTypeKind.Long
                            && !inlineCon.OnDeleteCascade
                            && !inlineCon.OnUpdateCascade
                            && inlineCon.RefTable is { } inlineRefTable
                            && inlineCon.RefColumns is { Count: 1 }
                            && !NamesEqual(stmt.TableName, inlineRefTable))
                        {
                            if (table.LogicalIndexes.Count >= 32)
                            {
                                return BindAce(3626, SqlMessages.TooManyIndexes(stmt.TableName));
                            }
                            if (!TryResolveReferencedColumns(database, sortOrder, inlineRefTable, inlineCon.RefColumns, out List<string>? inlineRefBoundCols, out SqlFailure? inlineRefFail))
                            {
                                return inlineRefFail!;
                            }
                            string fkName = SchemaWriter.GenerateUnnamedForeignKeyName();
                            inlineForeignKey = new NewForeignKey(fkName, [addCol.Name], inlineRefTable, inlineRefBoundCols!, OnDeleteCascade: false, OnUpdateCascade: false, IsGeneratedName: true);
                        }
                        else
                        {
                            return BindOpen("NotModelled.DdlAlterTable", $"ALTER TABLE ADD COLUMN '{addCol.Name}' with inline {inlineCon.Kind} constraint (named={inlineCon.Name is not null}, type={addCol.DataType.Kind}) is not modelled in SchemaWriter (evidence/r-q89-ready-gate/ddl-alter-col-datetime-drop-constraint-and-fk-accdb records unnamed TEXT UNIQUE and unnamed LONG REFERENCES Parent(Col))");
                        }
                    }
                    bool allowDoubleNotNull = addRequired
                        && addCol.DataType.Kind == DdlTypeKind.Double
                        && route == SchemaRoute.Sql
                        && addCol.DefaultExpression is null
                        && addCol.Constraints.Count == 0;
                    if (addRequired && addCol.DataType.Kind is not (DdlTypeKind.Long or DdlTypeKind.Text) && !allowDoubleNotNull)
                    {
                        return BindOpen("NotModelled.DdlAlterTable", $"ALTER TABLE ADD COLUMN '{addCol.Name}' {addCol.DataType.Kind} NOT NULL is not recorded (evidence/r-q44/add-notnull-*, add-text-notnull-empty-*, r-q49/ddl-default-alter-ado-*, and r-q107-ready-gate/ddl-alter-column-and-constraint-edges-accdb-mdb record LONG, TEXT, and SQL DOUBLE NOT NULL only)");
                    }
                    if (addCol.DefaultExpression is not null && route != SchemaRoute.Ado)
                    {
                        return BindOpen("NotModelled.DdlDefault", $"ALTER TABLE ADD COLUMN '{addCol.Name}' DEFAULT on {route} route is not recorded");
                    }
                    NewField addField;
                    switch (addCol.DataType.Kind)
                    {
                        case DdlTypeKind.Long:
                            addField = new NewField(addCol.Name, NewFieldType.Long, Required: addRequired, DefaultValue: addCol.DefaultExpression, DefaultBeforeNotNull: addCol.DefaultBeforeNotNull);
                            break;
                        case DdlTypeKind.Counter when route == SchemaRoute.Sql && !addRequired && addCol.DefaultExpression is null && addCol.DataType.Seed is null && addCol.DataType.Increment is null:
                            // evidence/r-q88-ready-gate/ddl-add-counter-notnull-uq-tilde-numeric-accdb-mdb (6b9988aeca.a1
                            // mdb-p2-counter & accdb-p2-counter: ALTER TABLE At ADD COLUMN X8 COUNTER) and
                            // r-def-expr-sql/ddl-alter-column-forms: bare SQL COUNTER column on populated table.
                            addField = new NewField(addCol.Name, NewFieldType.Counter);
                            break;
                        case DdlTypeKind.Short when route == SchemaRoute.Sql && !addRequired && addCol.DefaultExpression is null:
                            // evidence/r-q75-lab-ready-gate/excl-ddl-alter-column-and-drop-counter-accdb (3b32fa1655.a1 calls 64, 118):
                            // ALTER TABLE ADD COLUMN SHORT (nullable, SQL).
                            addField = new NewField(addCol.Name, NewFieldType.Short);
                            break;
                        case DdlTypeKind.Double when route == SchemaRoute.Sql && addCol.DefaultExpression is null:
                            // evidence/r-q64-ready-gate/ddl-fieldnamepair-and-indexshape-remaining-accdb-mdb (7569501987.a1 call 120):
                            // ALTER TABLE CH ADD COLUMN D DOUBLE (nullable, SQL/DAO);
                            // evidence/r-q107-ready-gate/ddl-alter-column-and-constraint-edges-accdb-mdb (12d4695c51.a1 calls 54, 282):
                            // ALTER TABLE TAddEmp_Dao ADD COLUMN C4 DOUBLE NOT NULL (empty, SQL/DAO).
                            addField = new NewField(addCol.Name, NewFieldType.Double, Required: addRequired);
                            break;
                        case DdlTypeKind.Text:
                            {
                                int size = addCol.DataType.Size ?? 255;
                                if (size == 0)
                                {
                                    return BindOpen("NotModelled.DdlTextZeroSize", $"TEXT(0) on ALTER TABLE ADD COLUMN '{addCol.Name}' is not modelled in SchemaWriter");
                                }
                                addField = new NewField(addCol.Name, NewFieldType.Text, Size: size, Required: addRequired, DefaultValue: addCol.DefaultExpression, DefaultBeforeNotNull: addCol.DefaultBeforeNotNull);
                                break;
                            }
                        case DdlTypeKind.DateTime:
                            addField = new NewField(addCol.Name, NewFieldType.DateTime, Required: addRequired, DefaultValue: addCol.DefaultExpression);
                            break;
                        case DdlTypeKind.Memo:
                            addField = new NewField(addCol.Name, NewFieldType.Memo, Required: addRequired, DefaultValue: addCol.DefaultExpression);
                            break;
                        case DdlTypeKind.BigInt:
                            addField = new NewField(addCol.Name, NewFieldType.BigInt, Required: addRequired, DefaultValue: addCol.DefaultExpression);
                            break;
                        case DdlTypeKind.DateTime2:
                            addField = new NewField(addCol.Name, NewFieldType.DateTime2, Required: addRequired, DefaultValue: addCol.DefaultExpression);
                            break;
                        case DdlTypeKind.Guid:
                            addField = new NewField(addCol.Name, NewFieldType.Guid, Required: addRequired, DefaultValue: addCol.DefaultExpression);
                            break;
                        case DdlTypeKind.YesNo:
                            addField = new NewField(addCol.Name, NewFieldType.YesNo, Required: addRequired, DefaultValue: addCol.DefaultExpression);
                            break;
                        case DdlTypeKind.Decimal:
                            {
                                if (route != SchemaRoute.Ado)
                                {
                                    return BindOpen("NotModelled.DdlAlterTable", $"ALTER TABLE ADD COLUMN '{addCol.Name}' DECIMAL is recorded only on the ADO route");
                                }
                                if (addCol.DataType.Precision is not int decPrec || addCol.DataType.Scale is not int decScale)
                                {
                                    return BindOpen("NotModelled.DdlAlterTable", $"ALTER TABLE ADD COLUMN '{addCol.Name}' DECIMAL without explicit (precision, scale) is not recorded");
                                }
                                if (decPrec is < 1 or > 28 || decScale < 0 || decScale > decPrec)
                                {
                                    return BindOpen("NotModelled.DdlDecimalPrecision", $"DECIMAL({decPrec}, {decScale}) on ALTER TABLE ADD COLUMN '{addCol.Name}' is outside 1..28 / 0..precision");
                                }
                                addField = new NewField(addCol.Name, NewFieldType.Decimal, Precision: (byte)decPrec, Scale: (byte)decScale, Required: addRequired, DefaultValue: addCol.DefaultExpression);
                                break;
                            }
                        default:
                            return BindOpen("NotModelled.DdlAlterTable", $"ALTER TABLE ADD COLUMN '{addCol.Name}' of type {addCol.DataType.Kind} is not recorded (evidence/r-q44 and r-q49 record Long, Text, DateTime, Memo, BigInt, and DateTime2)");
                    }
                    boundPlan = new BoundDdl(
                        stmt,
                        BoundDdlKind.AlterAddColumn,
                        AlterAddColumn: new AlterAddColumnRequest(
                            stmt.TableName,
                            addField,
                            route,
                            InlineUniqueIndex: inlineUniqueIndex,
                            InlineForeignKey: inlineForeignKey));
                    return null;
                }

            case AddConstraintAlterAction addCon:
                {
                    DdlTableConstraint tc = addCon.Constraint;
                    if (tc.Kind == DdlConstraintKind.Check)
                    {
                        if (route != SchemaRoute.Ado)
                        {
                            // DAO ANSI-89 mode: evidence/r-q34-ddl-sweep/alt-check-empty-accdb-dao -> 3289.
                            return BindAce(3289, SqlMessages.ConstraintSyntaxError);
                        }
                        if (tc.Name is null)
                        {
                            return BindOpen("NotModelled.DdlUnnamedCheckConstraint", "unnamed CHECK constraint in ALTER TABLE is not recorded");
                        }
                        if (!IsValidObjectName(tc.Name))
                        {
                            return BindAce(3125, SqlMessages.InvalidObjectName(tc.Name));
                        }
                        string? checkFailure = null;
                        if (string.IsNullOrWhiteSpace(tc.CheckExpression)
                            || !CheckConstraintExpression.TryParse(tc.CheckExpression, out CheckConstraintExpression? parsedCheck, out checkFailure))
                        {
                            return BindOpen("NotModelled.DdlCheckExpression", checkFailure ?? "CHECK expression is outside the recorded single-column comparison subset");
                        }
                        if (!TryResolveFieldName(parsedCheck!.ColumnName, tableColNames, sortOrder, out int checkColIdx, out SqlFailure? checkColUndecided))
                        {
                            return checkColUndecided!;
                        }
                        if (checkColIdx < 0)
                        {
                            return BindOpen("NotModelled.DdlCheckUnknownColumn", $"CHECK constraint '{tc.Name}' references unknown column '{parsedCheck.ColumnName}' on table '{stmt.TableName}'");
                        }
                        ColumnDescriptor checkCol = table.Columns[checkColIdx];
                        if ((parsedCheck.LiteralKind == CheckLiteralKind.Long && checkCol.TypeCode != NativeTypes.Long)
                            || (parsedCheck.LiteralKind == CheckLiteralKind.Text && checkCol.TypeCode != NativeTypes.Text))
                        {
                            return BindOpen("NotModelled.DdlCheckExpression", $"CHECK constraint '{tc.Name}' compares {checkCol.Name} (type 0x{checkCol.TypeCode:X2}) against {parsedCheck.LiteralKind} literal");
                        }
                        if (CheckExistingConstraintNameClash(database, table, stmt.TableName, tc.Name, sortOrder) is { } chkDupErr)
                        {
                            return chkDupErr;
                        }
                        boundPlan = new BoundDdl(
                            stmt,
                            BoundDdlKind.AddCheckConstraint,
                            AddCheckConstraint: new AddCheckConstraintRequest(stmt.TableName, tc.Name, checkCol.Name, parsedCheck.Expression, route));
                        return null;
                    }

                    if (tc.Name is not null && !IsValidObjectName(tc.Name))
                    {
                        return BindAce(3125, SqlMessages.InvalidObjectName(tc.Name));
                    }
                    if (tc.Kind == DdlConstraintKind.PrimaryKey
                        && table.LogicalIndexes.Any(li => li.IndexType == D.IndexDescriptor.PrimaryKeyType))
                    {
                        // r-def-expr-sql/ddl-alter-column-forms: ADD [CONSTRAINT ...] PRIMARY KEY when PK exists -> 3283.
                        return BindAce(3283, SqlMessages.PrimaryKeyAlreadyExists);
                    }
                    if (tc.Columns.Count > 10)
                    {
                        return BindAce(3277, SqlMessages.TooManyIndexFields);
                    }
                    var seen = new List<string>(tc.Columns.Count);
                    var boundCols = new List<ColumnDescriptor>(tc.Columns.Count);
                    foreach (string c in tc.Columns)
                    {
                        if (!TryResolveFieldName(c, seen, sortOrder, out int seenIdx, out SqlFailure? dupUndecided))
                        {
                            return dupUndecided!;
                        }
                        if (seenIdx >= 0)
                        {
                            return BindAce(3285, SqlMessages.InvalidIndexDefinition);
                        }
                        seen.Add(c);
                        if (!TryResolveFieldName(c, tableColNames, sortOrder, out int colIdx, out SqlFailure? lookupUndecided))
                        {
                            return lookupUndecided!;
                        }
                        if (colIdx < 0 || table.Columns[colIdx].TypeCode == NativeTypes.Ole)
                        {
                            return BindAce(3409, SqlMessages.InvalidIndexOrRelationField(c));
                        }
                        boundCols.Add(table.Columns[colIdx]);
                    }
                    if (tc.Kind == DdlConstraintKind.ForeignKey)
                    {
                        if ((tc.OnDeleteCascade || tc.OnUpdateCascade) && route != SchemaRoute.Ado)
                        {
                            // evidence/r-q81-ready-gate/alter-table-add-fk-text-column-accdb (032a4b69bb.a1 call 33):
                            // DAO ANSI-89 ALTER TABLE ADD CONSTRAINT FOREIGN KEY ... ON UPDATE/DELETE CASCADE fails 3289.
                            return BindAce(3289, SqlMessages.ConstraintSyntaxError);
                        }
                        if (ValidateForeignKey(database, sortOrder, null, null, null, null, tc.Columns, tc.RefTable!, tc.RefColumns, table) is { } fkErr)
                        {
                            return fkErr;
                        }
                        if (table.LogicalIndexes.Count >= 32)
                        {
                            return BindAce(3626, SqlMessages.TooManyIndexes(stmt.TableName));
                        }
                        if (tc.OnDeleteCascade || tc.OnUpdateCascade)
                        {
                            // evidence/r-q81-ready-gate/alter-table-add-fk-text-column-accdb,
                            // evidence/r-q100-ready-gate/ddl-alter-and-multidrop-edges-accdb-mdb,
                            // evidence/r-q104-ready-gate/ddl-unique-fk-and-alter-constraints-accdb-mdb,
                            // evidence/r-q128-ddl-targeted/fk-create-and-alter-ado-{accdb,mdb}:
                            // ADO ALTER TABLE ADD CONSTRAINT FOREIGN KEY admits ON UPDATE CASCADE, ON DELETE CASCADE,
                            // or both over 1-2 columns of Long/Text/DateTime/Currency/Double/Guid (and 1-col self-ref Long ON DELETE CASCADE).
                            bool isSelfRefAlter = NamesEqual(stmt.TableName, tc.RefTable!);
                            bool admittedCascadeCol = isSelfRefAlter
                                ? (boundCols.Count == 1 && boundCols[0].TypeCode == NativeTypes.Long && tc.OnDeleteCascade && !tc.OnUpdateCascade)
                                : (boundCols.Count is >= 1 and <= 2
                                    && boundCols.All(static c => !c.IsAutoNumber
                                        && c.TypeCode is NativeTypes.Long or NativeTypes.Text or NativeTypes.DateTime or NativeTypes.Currency or NativeTypes.Double or NativeTypes.Guid));
                            if (!admittedCascadeCol)
                            {
                                return BindOpen("NotModelled.DdlForeignKeyAction", "ALTER TABLE ADD CONSTRAINT FOREIGN KEY ... ON DELETE/UPDATE CASCADE is recorded only for 1-2 columns of Long/Text/DateTime/Currency/Double/Guid (or 1-col self-ref Long ON DELETE CASCADE) via ADO (evidence/r-q81, r-q100, r-q104, r-q128-ddl-targeted)");
                            }
                        }
                        if (tc.Name is null)
                        {
                            return BindOpen("NotModelled.DdlUnnamedConstraint", "unnamed FOREIGN KEY constraint in ALTER TABLE is not modelled in SchemaWriter");
                        }
                        if (CheckExistingConstraintNameClash(database, table, stmt.TableName, tc.Name, sortOrder) is { } fkDupErr)
                        {
                            return fkDupErr;
                        }
                        if (route is not (SchemaRoute.Sql or SchemaRoute.Ado))
                        {
                            return BindOpen("NotModelled.DdlForeignKey", $"ALTER TABLE ADD CONSTRAINT FOREIGN KEY on {route} route is not recorded (SQL and ADO are recorded in evidence/r-q34-ddl-sweep/alt-fk-*, r-q81, r-q100, r-q104, and r-q128-ddl-targeted)");
                        }
                        if (boundCols.Count is < 1 or > 3)
                        {
                            return BindOpen("NotModelled.DdlForeignKey", $"ALTER TABLE ADD CONSTRAINT FOREIGN KEY with {boundCols.Count} columns is not modelled in SchemaWriter (r-q34/r-q59/r-q81/r-q128 record 1-3 columns)");
                        }
                        foreach (ColumnDescriptor col in boundCols)
                        {
                            // evidence/r-q81-ready-gate/alter-table-add-fk-text-column-accdb (032a4b69bb.a1 calls 25, 44, 45, 68, 69, 70),
                            // evidence/r-q128-ddl-targeted/fk-create-and-alter-{dao,ado}-{accdb,mdb}:
                            // ALTER TABLE ADD CONSTRAINT FOREIGN KEY admits 1-3 columns of Long, Text, DateTime, Currency, Double, Guid (plus 1-col SQL Short).
                            bool admittedColType = col.TypeCode is NativeTypes.Long or NativeTypes.Text or NativeTypes.DateTime or NativeTypes.Currency or NativeTypes.Double or NativeTypes.Guid
                                || (boundCols.Count == 1 && col.TypeCode == NativeTypes.Integer);
                            if (col.IsAutoNumber || !admittedColType)
                            {
                                return BindOpen("NotModelled.DdlForeignKey", $"ALTER TABLE ADD CONSTRAINT FOREIGN KEY on {(col.IsAutoNumber ? "Counter" : $"native type 0x{col.TypeCode:X2}")} column '{col.Name}' is not modelled in SchemaWriter (evidence/r-q34-ddl-sweep/alt-fk-*, r-q81, and r-q128-ddl-targeted)");
                            }
                        }
                        if (!TryResolveReferencedColumns(database, sortOrder, tc.RefTable!, tc.RefColumns, out List<string>? refBoundCols, out SqlFailure? refFailure))
                        {
                            return refFailure!;
                        }
                        boundPlan = new BoundDdl(
                            stmt,
                            BoundDdlKind.AddForeignKey,
                            AddForeignKey: new AddForeignKeyRequest(
                                stmt.TableName,
                                new NewForeignKey(
                                    tc.Name,
                                    [.. boundCols.Select(c => c.Name)],
                                    tc.RefTable!,
                                    refBoundCols!,
                                    OnDeleteCascade: tc.OnDeleteCascade,
                                    OnUpdateCascade: tc.OnUpdateCascade),
                                route));
                        return null;
                    }
                    if (table.LogicalIndexes.Count >= 32)
                    {
                        return BindAce(3626, SqlMessages.TooManyIndexes(stmt.TableName));
                    }

                    // ALTER TABLE ADD CONSTRAINT UNIQUE / PRIMARY KEY lowers to SchemaWriter.CreateIndex
                    // (evidence/r-q34-ddl-sweep/alt-uq-*, alt-pk-*, evidence/r-q55-cat-pct/ddl-unnamed-pk-accdb,
                    // evidence/r-q91-ready-gate/ddl-alter-3464-drop-notnull-and-add-unique-3022-accdb,
                    // evidence/r-q128-ddl-targeted/unique-create-and-alter-{dao,ado}-{accdb,mdb}).
                    bool isRecordedUnnamedUnique = tc.Name is null
                        && tc.Kind == DdlConstraintKind.Unique
                        && route is SchemaRoute.Sql or SchemaRoute.Ado
                        && boundCols.Count == 1
                        && !boundCols[0].IsAutoNumber
                        && boundCols[0].TypeCode is NativeTypes.Long or NativeTypes.Text or NativeTypes.DateTime or NativeTypes.Currency or NativeTypes.Double or NativeTypes.Guid;
                    if (tc.Name is null && tc.Kind != DdlConstraintKind.PrimaryKey && !isRecordedUnnamedUnique)
                    {
                        return BindOpen("NotModelled.DdlUnnamedConstraint", $"unnamed {tc.Kind} constraint in ALTER TABLE is not modelled in SchemaWriter");
                    }
                    string constraintName = tc.Name ?? SchemaWriter.GenerateUnnamedPrimaryKeyIndexName();
                    if (CheckExistingConstraintNameClash(database, table, stmt.TableName, constraintName, sortOrder) is { } conDupErr)
                    {
                        return conDupErr;
                    }
                    bool admittedTargetedUnique = tc.Kind == DdlConstraintKind.Unique
                        && route is SchemaRoute.Sql or SchemaRoute.Ado
                        && boundCols.Count is >= 1 and <= 3
                        && (tc.Name is not null || boundCols.Count == 1)
                        && boundCols.All(static c => !c.IsAutoNumber
                            && c.TypeCode is NativeTypes.Long or NativeTypes.Text or NativeTypes.DateTime or NativeTypes.Currency or NativeTypes.Double or NativeTypes.Guid);
                    if (boundCols.Count is < 1 or > 2 && !admittedTargetedUnique)
                    {
                        return BindOpen("NotModelled.DdlIndexShape", $"ALTER TABLE ADD CONSTRAINT with {boundCols.Count} columns is not modelled in SchemaWriter (r-q11/r-q21/r-q34 record 1–2 columns; r-q104/r-q128 record 3-column named SQL/ADO UNIQUE)");
                    }
                    // evidence/r-q105-ready-gate/ddl-datetime-and-composite-pk-index-accdb-mdb (eec9a5ae3a.a1 calls 23, 25, 144, 146):
                    // named SQL ALTER TABLE ADD CONSTRAINT PRIMARY KEY / UNIQUE (SeriesId LONG, ObsDay DATETIME) on ACCDB & Jet 4 MDB.
                    bool isRecordedAlterLongDateTimeConstraint = tc.Name is not null
                        && tc.Kind is DdlConstraintKind.PrimaryKey or DdlConstraintKind.Unique
                        && route == SchemaRoute.Sql
                        && boundCols.Count == 2
                        && !boundCols[0].IsAutoNumber
                        && boundCols[0].TypeCode == NativeTypes.Long
                        && boundCols[1].TypeCode == NativeTypes.DateTime;
                    // evidence/r-sort-3b/memo-index-ddl (0507afe592.a1 call 70 UQ_MK):
                    // named ACCDB SQL ALTER TABLE ADD CONSTRAINT UNIQUE (Memo) enforces 255-char Memo prefix uniqueness (3022 on collision).
                    bool isRecordedAlterMemoUniqueConstraint = tc.Name is not null
                        && tc.Kind == DdlConstraintKind.Unique
                        && route == SchemaRoute.Sql
                        && boundCols.Count == 1
                        && boundCols[0].TypeCode == NativeTypes.Memo
                        && database is ISqlSchemaDatabase alterMemoSchemaDb
                        && alterMemoSchemaDb.OpenSchemaWriter(out _) is { IsVerifiedAccdb: true };
                    foreach (ColumnDescriptor col in boundCols)
                    {
                        if (col.TypeCode is not (NativeTypes.Long or NativeTypes.Text)
                            && !admittedTargetedUnique
                            && !isRecordedAlterLongDateTimeConstraint
                            && !isRecordedAlterMemoUniqueConstraint)
                        {
                            return BindOpen("NotModelled.DdlIndexKeyType", $"ALTER TABLE ADD CONSTRAINT on native type 0x{col.TypeCode:X2} is not modelled in SchemaWriter (r-q11/r-q21/r-q34 record Long and Text; r-q105 records named SQL (Long, DateTime) PK/UNIQUE; r-q128 records SQL/ADO UNIQUE over Long/Text/DateTime/Currency/Double/Guid; r-sort-3b records named ACCDB SQL UNIQUE (Memo))");
                        }
                    }
                    var newIndex = new NewIndex(
                        constraintName,
                        [.. boundCols.Select(c => c.Name)],
                        PrimaryKey: tc.Kind == DdlConstraintKind.PrimaryKey,
                        Unique: tc.Kind == DdlConstraintKind.Unique,
                        IsGeneratedName: tc.Name is null);
                    boundPlan = new BoundDdl(
                        stmt,
                        BoundDdlKind.CreateIndex,
                        CreateIndex: new CreateIndexRequest(stmt.TableName, newIndex, route, FromAlterTableConstraint: true));
                    return null;
                }

            case AlterColumnAlterAction alterCol:
                {
                    if (!TryResolveFieldName(alterCol.ColumnName, tableColNames, sortOrder, out int existingIdx, out SqlFailure? lookupUndecided))
                    {
                        return lookupUndecided!;
                    }
                    if (existingIdx < 0)
                    {
                        // r-def-expr-sql/ddl-alter-column-forms: ALTER COLUMN Nope LONG -> 3018.
                        return BindAce(3018, SqlMessages.CouldNotFindField);
                    }
                    ColumnDescriptor existing = table.Columns[existingIdx];
                    if (IsCalculatedColumn(existing))
                    {
                        return BindOpen("NotModelled.DdlCalculatedColumn", $"ALTER TABLE ALTER COLUMN on calculated column '{existing.Name}' is not recorded");
                    }
                    if (alterCol.DataType.Kind == DdlTypeKind.Counter && !existing.IsAutoNumber)
                    {
                        // r-def-expr-sql/ddl-alter-column-forms: changing a non-AutoNumber column to COUNTER fails 3259;
                        // r-fix-fmt-sort/fmt2b-au-reseed-ladder: ALTER COLUMN ID COUNTER(seed, inc) on an existing AutoNumber succeeds.
                        return BindAce(3259, SqlMessages.InvalidFieldDataType);
                    }
                    int dummyCounter = 0;
                    if (ValidateDataType(alterCol.ColumnName, alterCol.DataType, ref dummyCounter) is { } typeErr)
                    {
                        return typeErr;
                    }
                    NewFieldType targetType = default;
                    int targetSize = 0;
                    switch (alterCol.DataType.Kind)
                    {
                        case DdlTypeKind.Counter:
                            {
                                if (alterCol.Nullability != DdlNullability.Unspecified || alterCol.DefaultExpression is not null)
                                {
                                    return BindOpen("NotModelled.DdlAlterTable", $"ALTER TABLE ALTER COLUMN '{existing.Name}' COUNTER with NULL/NOT NULL or DEFAULT is not recorded");
                                }
                                int seed = 1;
                                int inc = 1;
                                if (alterCol.DataType.Seed is int explicitSeed)
                                {
                                    if (alterCol.DataType.Increment is not int explicitInc)
                                    {
                                        return BindOpen("NotModelled.DdlCounterSingleArg", $"single-argument COUNTER({explicitSeed}) in ALTER COLUMN '{existing.Name}' is not recorded");
                                    }
                                    long initial = (long)explicitSeed - explicitInc;
                                    if (initial is < int.MinValue or > int.MaxValue)
                                    {
                                        return BindOpen("NotModelled.DdlCounterOverflow", $"COUNTER({explicitSeed}, {explicitInc}) on ALTER COLUMN '{existing.Name}': seed - increment overflows signed 32-bit int");
                                    }
                                    seed = explicitSeed;
                                    inc = explicitInc;
                                }
                                boundPlan = new BoundDdl(
                                    stmt,
                                    BoundDdlKind.AlterModifyColumn,
                                    AlterModifyColumn: new AlterModifyColumnRequest(
                                        stmt.TableName,
                                        existing.Name,
                                        AlterColumnKind.ReseedCounter,
                                        Route: route,
                                        CounterSeed: seed,
                                        CounterIncrement: inc));
                                return null;
                            }
                        case DdlTypeKind.Byte:
                            targetType = NewFieldType.Byte;
                            break;
                        case DdlTypeKind.Short:
                            targetType = NewFieldType.Short;
                            break;
                        case DdlTypeKind.Long:
                            targetType = NewFieldType.Long;
                            break;
                        case DdlTypeKind.Double:
                            targetType = NewFieldType.Double;
                            break;
                        case DdlTypeKind.Text:
                            {
                                int sz = alterCol.DataType.Size ?? 255;
                                if (sz == 0)
                                {
                                    return BindOpen("NotModelled.DdlTextZeroSize", $"TEXT(0) in ALTER TABLE ALTER COLUMN '{existing.Name}' is not modelled in SchemaWriter");
                                }
                                targetType = NewFieldType.Text;
                                targetSize = sz;
                                break;
                            }
                        case DdlTypeKind.DateTime:
                            targetType = NewFieldType.DateTime;
                            break;
                        case DdlTypeKind.Memo:
                            targetType = NewFieldType.Memo;
                            break;
                        case DdlTypeKind.YesNo:
                            targetType = NewFieldType.YesNo;
                            break;
                        default:
                            return BindOpen("NotModelled.DdlAlterTable", $"ALTER TABLE ALTER COLUMN '{existing.Name}' to type {alterCol.DataType.Kind} is not recorded (evidence/r-q44, r-q49, r-q85, r-q89, and r-q90 record Long, Double, DateTime, Text, Memo, and YesNo)");
                    }
                    bool sameTypeAndSize =
                        (existing.TypeCode == NativeTypes.Byte && targetType == NewFieldType.Byte)
                        || (existing.TypeCode == NativeTypes.Integer && targetType == NewFieldType.Short)
                        || (existing.TypeCode == NativeTypes.Long && !existing.IsAutoNumber && targetType == NewFieldType.Long)
                        || (existing.TypeCode == NativeTypes.Double && targetType == NewFieldType.Double)
                        || (existing.TypeCode == NativeTypes.DateTime && targetType == NewFieldType.DateTime)
                        || (existing.TypeCode == NativeTypes.Text && targetType == NewFieldType.Text && existing.Length == targetSize * 2)
                        || (existing.TypeCode == NativeTypes.Memo && targetType == NewFieldType.Memo)
                        || (existing.TypeCode == NativeTypes.Boolean && targetType == NewFieldType.YesNo);
                    if (sameTypeAndSize)
                    {
                        if (alterCol.DefaultExpression is not null)
                        {
                            return BindOpen("NotModelled.DdlAlterTable", $"ALTER TABLE ALTER COLUMN '{existing.Name}' keeping type/size while setting DEFAULT is not recorded (use SET DEFAULT or change Text width as in r-q49/ddl-default-alter-ado-*)");
                        }
                        if (alterCol.Nullability == DdlNullability.NotNull)
                        {
                            boundPlan = new BoundDdl(
                                stmt,
                                BoundDdlKind.AlterModifyColumn,
                                AlterModifyColumn: new AlterModifyColumnRequest(stmt.TableName, existing.Name, AlterColumnKind.SetRequired, Route: route));
                            return null;
                        }
                        bool allowSameSizeTextNoOp = alterCol.Nullability == DdlNullability.Unspecified
                            && route == SchemaRoute.Sql
                            && existing.TypeCode == NativeTypes.Text
                            && !existing.IsFixed;
                        bool allowSameTypeDoubleAdoNoOp = alterCol.Nullability == DdlNullability.Unspecified
                            && route == SchemaRoute.Ado
                            && existing.TypeCode == NativeTypes.Double;
                        if (alterCol.Nullability == DdlNullability.Null
                            || (alterCol.Nullability == DdlNullability.Unspecified
                                && route == SchemaRoute.Sql
                                && existing.TypeCode == NativeTypes.Long
                                && !existing.IsAutoNumber)
                            || allowSameSizeTextNoOp
                            || allowSameTypeDoubleAdoNoOp)
                        {
                            // evidence/r-q100-ready-gate/ddl-alter-and-multidrop-edges-accdb-mdb (d63ac5c958.a1 calls 97, 106, 285, 286):
                            // ALTER COLUMN V LONG NULL and ALTER COLUMN V LONG (omitting NOT NULL) both leave Required unchanged (0-byte no-op);
                            // evidence/r-q107-ready-gate/ddl-alter-column-and-constraint-edges-accdb-mdb (12d4695c51.a1 calls 106, 176, 322, 366):
                            // SQL same-size TEXT(n) (empty nullable) and ADO same-type DOUBLE (nullable plain index) are 0-byte no-ops.
                            boundPlan = new BoundDdl(
                                stmt,
                                BoundDdlKind.AlterModifyColumn,
                                AlterModifyColumn: new AlterModifyColumnRequest(
                                    stmt.TableName,
                                    existing.Name,
                                    AlterColumnKind.ClearRequiredNoOp,
                                    Route: route,
                                    RequireExistingNotNull: alterCol.Nullability == DdlNullability.Unspecified
                                        && !allowSameSizeTextNoOp
                                        && !allowSameTypeDoubleAdoNoOp,
                                    ExplicitNull: alterCol.Nullability == DdlNullability.Null));
                            return null;
                        }
                        return BindOpen("NotModelled.DdlAlterTable", $"no-op ALTER TABLE ALTER COLUMN '{existing.Name}' with unchanged type/size and no NULL/NOT NULL clause is not recorded");
                    }
                    bool allowCombinedNotNull =
                        alterCol.Nullability == DdlNullability.NotNull
                        && alterCol.DefaultExpression is null
                        && existing.TypeCode == NativeTypes.Text
                        && !existing.IsFixed
                        && targetType == NewFieldType.Text;
                    bool allowNarrowingExplicitNull =
                        alterCol.Nullability == DdlNullability.Null
                        && alterCol.DefaultExpression is null
                        && existing.TypeCode == NativeTypes.Text
                        && !existing.IsFixed
                        && targetType == NewFieldType.Text
                        && targetSize * 2 < existing.Length;
                    if (alterCol.Nullability != DdlNullability.Unspecified && !allowCombinedNotNull && !allowNarrowingExplicitNull)
                    {
                        return BindOpen("NotModelled.DdlAlterTable", $"ALTER TABLE ALTER COLUMN '{existing.Name}' combining a type/size change with {alterCol.Nullability} is not recorded");
                    }
                    boundPlan = new BoundDdl(
                        stmt,
                        BoundDdlKind.AlterModifyColumn,
                        AlterModifyColumn: new AlterModifyColumnRequest(
                            stmt.TableName,
                            existing.Name,
                            AlterColumnKind.ModifyTypeOrSize,
                            TargetType: targetType,
                            TargetSize: targetSize,
                            Route: route,
                            DefaultValue: alterCol.DefaultExpression,
                            SetRequired: allowCombinedNotNull));
                    return null;
                }

            case SetDefaultAlterAction setDef:
                {
                    if (!TryResolveFieldName(setDef.ColumnName, tableColNames, sortOrder, out int existingIdx, out SqlFailure? lookupUndecided))
                    {
                        return lookupUndecided!;
                    }
                    if (existingIdx < 0)
                    {
                        return BindOpen("NotModelled.DdlAlterTable", $"ALTER TABLE ALTER COLUMN '{setDef.ColumnName}' SET DEFAULT on nonexistent column is not recorded");
                    }
                    ColumnDescriptor setDefCol = table.Columns[existingIdx];
                    if (IsCalculatedColumn(setDefCol))
                    {
                        return BindOpen("NotModelled.DdlCalculatedColumn", $"ALTER TABLE ALTER COLUMN '{setDefCol.Name}' SET DEFAULT on calculated column is not recorded");
                    }
                    boundPlan = new BoundDdl(
                        stmt,
                        BoundDdlKind.AlterModifyColumn,
                        AlterModifyColumn: new AlterModifyColumnRequest(
                            stmt.TableName,
                            setDefCol.Name,
                            AlterColumnKind.SetDefault,
                            Route: route,
                            DefaultValue: setDef.DefaultExpression));
                    return null;
                }

            case DropDefaultAlterAction dropDef:
                {
                    if (!TryResolveFieldName(dropDef.ColumnName, tableColNames, sortOrder, out int existingIdx, out SqlFailure? lookupUndecided))
                    {
                        return lookupUndecided!;
                    }
                    if (existingIdx < 0)
                    {
                        return BindOpen("NotModelled.DdlAlterTable", $"ALTER TABLE ALTER COLUMN '{dropDef.ColumnName}' DROP DEFAULT on nonexistent column is not recorded");
                    }
                    ColumnDescriptor dropDefCol = table.Columns[existingIdx];
                    if (IsCalculatedColumn(dropDefCol))
                    {
                        return BindOpen("NotModelled.DdlCalculatedColumn", $"ALTER TABLE ALTER COLUMN '{dropDefCol.Name}' DROP DEFAULT on calculated column is not recorded");
                    }
                    boundPlan = new BoundDdl(
                        stmt,
                        BoundDdlKind.AlterModifyColumn,
                        AlterModifyColumn: new AlterModifyColumnRequest(
                            stmt.TableName,
                            dropDefCol.Name,
                            AlterColumnKind.DropDefault,
                            Route: route));
                    return null;
                }

            case DropColumnsAlterAction dropCols:
                {
                    List<string> canonicalDrops = new(dropCols.ColumnNames.Count);
                    HashSet<int> dropIndices = [];
                    bool allLongScalar = true;
                    bool hasDuplicateTarget = false;
                    foreach (string name in dropCols.ColumnNames)
                    {
                        if (!TryResolveFieldName(name, tableColNames, sortOrder, out int existingIdx, out SqlFailure? lookupUndecided))
                        {
                            return lookupUndecided!;
                        }
                        if (existingIdx < 0)
                        {
                            // r-def-expr-sql/ddl-alter-column-forms, r-def-cursor-dao/err-drop-missing-index-column -> 3381.
                            return BindAce(3381, SqlMessages.NoFieldNamed(name, stmt.TableName));
                        }
                        ColumnDescriptor existing = table.Columns[existingIdx];
                        if (database is ISqlSchemaDatabase sd && sd.IsColumnInRelationship(stmt.TableName, existing.Name))
                        {
                            // r-def-cat-txn/cat-drop-column-in-relation -> 3383.
                            return BindAce(3383, SqlMessages.CannotDeleteRelatedField(name));
                        }
                        if (existing.TypeCode == NativeTypes.Complex)
                        {
                            // evidence/r-q88-ready-gate/ddl-drop-complex-empty-and-populated-accdb (a2871bf4f5.a1),
                            // evidence/r-cplx-rebuild/desc-rename-drop (3644cd1ae0.a1 calls 99, 111), and
                            // evidence/r-fix-cat-txn/cx-drop-complex-column-refreshed (fbd01cceae.a1): single-column SQL
                            // ALTER TABLE DROP COLUMN on Complex (0x12) skips the 3280 internal-index check and delegates
                            // to SchemaWriter.AlterDropComplexColumn; non-SQL/multi-column routes stay refused honestly.
                            if (route != SchemaRoute.Sql || dropCols.ColumnNames.Count != 1)
                            {
                                return BindOpen("NotModelled.DdlDropComplexColumn", $"ALTER TABLE DROP COLUMN on Complex (0x12) column '{existing.Name}' on {route} route (columns={dropCols.ColumnNames.Count}) is not recorded (BUG-CRB-061)");
                            }
                            if (!dropIndices.Add(existingIdx))
                            {
                                hasDuplicateTarget = true;
                            }
                            allLongScalar = false;
                            canonicalDrops.Add(existing.Name);
                            continue;
                        }
                        bool inIndex = table.PhysicalIndexes.Any(pi => pi.Columns.Any(ic => ic.PhysicalNumber == existing.PhysicalNumber));
                        if (inIndex)
                        {
                            // r-def-expr-sql/ddl-alter-column-forms, r-sql-2-3/act-ddl-columns-indexes, r-q44/dropcol-indexed-* -> 3280.
                            return BindAce(3280, SqlMessages.CannotDeleteIndexedField);
                        }
                        if (!dropIndices.Add(existingIdx))
                        {
                            hasDuplicateTarget = true;
                        }
                        if (existing.TypeCode != NativeTypes.Long || existing.IsAutoNumber || IsCalculatedColumn(existing))
                        {
                            allLongScalar = false;
                        }
                        canonicalDrops.Add(existing.Name);
                    }
                    if (canonicalDrops.Count == 0)
                    {
                        return BindOpen("NotModelled.DdlAlterTable", "ALTER TABLE DROP COLUMN with no columns is not modelled in SchemaWriter");
                    }
                    if (canonicalDrops.Count > 1)
                    {
                        // evidence/r-q87-ready-gate/ddl-multi-add-col-and-2col-unique-accdb (ce8b1c4425.a1 p2b -> p3:
                        // ALTER TABLE At DROP COLUMN X4, X5): shared ACCDB SQL 2-column non-indexed non-AutoNumber LONG DROP.
                        if (route != SchemaRoute.Sql || canonicalDrops.Count != 2 || hasDuplicateTarget || !allLongScalar)
                        {
                            return BindOpen("NotModelled.DdlAlterTable", "ALTER TABLE DROP COLUMN with multiple columns other than 2 distinct SQL non-indexed non-AutoNumber LONG columns is not modelled in SchemaWriter (evidence/r-q87-ready-gate/ddl-multi-add-col-and-2col-unique-accdb)");
                        }
                        boundPlan = new BoundDdl(
                            stmt,
                            BoundDdlKind.AlterDropColumn,
                            AlterDropColumn: new AlterDropColumnRequest(stmt.TableName, canonicalDrops[0], route, AdditionalColumnNames: canonicalDrops[1..]));
                        return null;
                    }
                    boundPlan = new BoundDdl(
                        stmt,
                        BoundDdlKind.AlterDropColumn,
                        AlterDropColumn: new AlterDropColumnRequest(stmt.TableName, canonicalDrops[0], route));
                    return null;
                }

            case DropConstraintAlterAction dropCon:
                {
                    // Skip hidden parent-side relationship link indexes (IndexType == 2, RelatedTableType == 0x01, e.g. ".rB");
                    // only user indexes and child-side FK indexes (IndexType == 2, RelatedTableType == 0x02) are constraints on this table.
                    LogicalIndex? idx = table.LogicalIndexes.FirstOrDefault(li =>
                        !(li.IndexType == 2 && li.RelatedTableType == 0x01)
                        && NamesEqual(li.Name, dropCon.ConstraintName));
                    if (idx is not null)
                    {
                        // r-txn-1/ddl-relation-querydef-property-rollback, r-q44/dropcon-fk-*: dropping a child foreign-key constraint
                        // (IndexType == 2, RelatedTableType == 0x02) removes the relationship itself; dropping a primary/unique index
                        // referenced by a relationship fails 3281.
                        if (idx.IndexType == 2)
                        {
                            if (idx.RelatedTableType != 0x02)
                            {
                                return BindOpen("NotModelled.DdlAlterTable", $"ALTER TABLE DROP CONSTRAINT on FK index '{idx.Name}' with RelatedTableType=0x{idx.RelatedTableType:X2} is not recorded");
                            }
                            if (route is not (SchemaRoute.Sql or SchemaRoute.Ado))
                            {
                                return BindOpen("NotModelled.DdlAlterTable", $"ALTER TABLE DROP CONSTRAINT (foreign key) on {route} route is not recorded");
                            }
                            boundPlan = new BoundDdl(
                                stmt,
                                BoundDdlKind.DropForeignKey,
                                DropForeignKey: new DeleteRelationRequest(idx.Name, route));
                            return null;
                        }
                        if (database is ISqlSchemaDatabase sd && sd.IsIndexInRelationship(stmt.TableName, idx.Name))
                        {
                            // r-def-expr-sql/ddl-drop-and-missing-objects -> 3281.
                            return BindAce(3281, SqlMessages.CannotDeleteRelatedObject);
                        }
                        if (route is not (SchemaRoute.Sql or SchemaRoute.Ado))
                        {
                            return BindOpen("NotModelled.DdlAlterTable", $"ALTER TABLE DROP CONSTRAINT (index/PK/UNIQUE) on {route} route is not recorded");
                        }
                        boundPlan = new BoundDdl(
                            stmt,
                            BoundDdlKind.DropIndex,
                            DropIndex: new DropIndexRequest(stmt.TableName, idx.Name, route));
                        return null;
                    }
                    if (database is ISqlSchemaDatabase sd2 && sd2.HasRelationshipNamed(stmt.TableName, dropCon.ConstraintName))
                    {
                        return BindOpen("NotModelled.DdlAlterTable", "ALTER TABLE DROP CONSTRAINT (foreign key without matching child FK index) is not modelled in SchemaWriter");
                    }
                    if (database is ISqlSchemaDatabase sdCheck)
                    {
                        SchemaWriter? checkWriter = sdCheck.OpenSchemaWriter(out string? checkWriterFail);
                        if (checkWriter is null)
                        {
                            return BindOpen("NotModelled.DdlAlterTable", $"cannot inspect CHECK constraints on '{stmt.TableName}': {checkWriterFail}");
                        }
                        if (!checkWriter.TryHasCheckConstraint(stmt.TableName, dropCon.ConstraintName, out bool hasCheck, out string? checkFail))
                        {
                            return BindOpen("NotModelled.DdlAlterTable", $"cannot inspect CHECK constraints on '{stmt.TableName}': {checkFail}");
                        }
                        if (hasCheck)
                        {
                            // evidence/r-q44-ddl-alter-types/dropcon-check-*-ado,
                            // evidence/r-q106-ready-gate/ddl-check-constraints-and-syntax-accdb-mdb (09167f3967.a1 calls 137, 239 DAO SQL):
                            // both ADO and DAO SQL routes admit ALTER TABLE ... DROP CONSTRAINT <checkName>.
                            if (route is not (SchemaRoute.Ado or SchemaRoute.Sql))
                            {
                                return BindOpen("NotModelled.DdlAlterTable", $"ALTER TABLE DROP CONSTRAINT on CHECK constraint '{dropCon.ConstraintName}' via {route} is not recorded");
                            }
                            boundPlan = new BoundDdl(
                                stmt,
                                BoundDdlKind.DropCheckConstraint,
                                DropCheckConstraint: new DropCheckConstraintRequest(stmt.TableName, dropCon.ConstraintName, route));
                            return null;
                        }
                    }
                    // r-def-expr-sql/ddl-drop-and-missing-objects: ALTER TABLE Dp2 DROP CONSTRAINT Nope -> 3755.
                    return BindAce(3755, SqlMessages.CheckConstraintDoesNotExist(dropCon.ConstraintName));
                }

            default:
                return BindOpen("NotModelled.DdlAlterTable", stmt.Action.GetType().Name);
        }
    }

    private static SqlFailure? CheckExistingConstraintNameClash(
        ISqlDatabase database,
        TableDefinition table,
        string tableName,
        string constraintName,
        TextSortOrder? sortOrder)
    {
        foreach (LogicalIndex existingIdx in table.LogicalIndexes)
        {
            switch (FieldNameComparison.ConstraintNameLookupClashOf(existingIdx.Name, constraintName, sortOrder, out string? clashUndecided))
            {
                case FieldNameClash.Duplicate:
                    return BindOpen("NotModelled.DdlDuplicateConstraintName", $"constraint '{constraintName}' clashes with existing index '{existingIdx.Name}' on table '{tableName}'");
                case FieldNameClash.Undecided:
                    return BindOpen("NotModelled.DdlFieldNamePair", clashUndecided!);
            }
        }
        if (database is ISqlSchemaDatabase sdCheck)
        {
            SchemaWriter? checkWriter = sdCheck.OpenSchemaWriter(out string? checkWriterFail);
            if (checkWriter is null)
            {
                return BindOpen("NotModelled.DdlAlterTable", $"cannot inspect CHECK constraints on '{tableName}': {checkWriterFail}");
            }
            if (!checkWriter.TryHasCheckConstraint(tableName, constraintName, out bool hasCheck, out string? checkFail))
            {
                return BindOpen("NotModelled.DdlAlterTable", $"cannot inspect CHECK constraints on '{tableName}': {checkFail}");
            }
            if (hasCheck)
            {
                return BindOpen("NotModelled.DdlDuplicateConstraintName", $"constraint '{constraintName}' clashes with existing CHECK constraint on table '{tableName}'");
            }
        }
        return null;
    }
}

/// <summary>
/// SQL DDL execution service (W-07/native-metadata-write stretch 2; II-11 §28): parses, binds and lowers DDL
/// statements to <see cref="SchemaWriter"/> on <see cref="ISqlSchemaDatabase"/>, returning
/// <see cref="ActionOutcome.OkDdl"/> on success (preserving the caller's last successful DML <c>RecordsAffected</c>,
/// <c>r-def-expr-sql/ddl-counter-seed-increment</c> and <c>r-sql-2-3/act-ddl-columns-indexes</c>) or an exact ACE
/// error / named <c>NotModelled.*</c> refusal.
/// </summary>
public static class DdlExecutor
{
    private const int DbInconsistent = 16;
    private const int DbConsistent = 32;
    private const int DbFailOnError = 128;
    private const int AdmittedOptionsMask = DbInconsistent | DbConsistent | DbFailOnError;

    /// <summary>Parse, bind and execute a SQL DDL statement.</summary>
    public static ActionOutcome Execute(
        string sql,
        ISqlActionDatabase database,
        int options = 0,
        ActionErrorSource source = ActionErrorSource.Database,
        Func<SqlFailure, bool>? acceptsFailure = null) =>
        ExecuteCore(sql, preParsed: null, database, options, source, acceptsFailure);

    /// <summary>Bind and execute a parser-owned <see cref="DdlParseResult"/> without re-parsing (Wave 23A).</summary>
    public static ActionOutcome Execute(
        DdlParseResult parsed,
        ISqlActionDatabase database,
        int options = 0,
        ActionErrorSource source = ActionErrorSource.Database,
        Func<SqlFailure, bool>? acceptsFailure = null)
    {
        ArgumentNullException.ThrowIfNull(parsed);
        bool expectedAdoCheck = source == ActionErrorSource.Ado;
        if (parsed.AllowAdoCheck != expectedAdoCheck)
        {
            throw new ArgumentException(
                $"DdlParseResult dialect mismatch: parsed with allowAdoCheck={parsed.AllowAdoCheck}, executed on route {source}.",
                nameof(parsed));
        }
        if (parsed.NormalizationFailed)
        {
            return ActionOutcome.Fail(parsed.Failure!);
        }
        return ExecuteCore(parsed.NormalizedSql, parsed, database, options, source, acceptsFailure);
    }

    private static ActionOutcome ExecuteCore(
        string sql,
        DdlParseResult? preParsed,
        ISqlActionDatabase database,
        int options,
        ActionErrorSource source,
        Func<SqlFailure, bool>? acceptsFailure)
    {
        if ((options & ~AdmittedOptionsMask) != 0)
        {
            return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.ExecuteOptions", $"Execute options 0x{options:X} outside dbFailOnError/dbConsistent/dbInconsistent"));
        }
        if (database.ReadOnly)
        {
            return ExecuteOnReadOnly(sql, database, source);
        }
        if (source == ActionErrorSource.AdoCommand)
        {
            return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.AdoCommandDdl", "DDL via ADODB.Command.Execute is not recorded"));
        }
        SchemaRoute route = source == ActionErrorSource.Ado ? SchemaRoute.Ado : SchemaRoute.Sql;
        SqlFailure? failure;
        DdlStatement? stmt;
        if (preParsed is not null)
        {
            stmt = preParsed.Statement;
            failure = preParsed.Failure;
        }
        else
        {
            stmt = DdlParser.Parse(sql, out failure, allowAdoCheck: route == SchemaRoute.Ado);
        }
        if (stmt is null)
        {
            if (failure is { IsNotModelled: false, Number: 3292 }
                && database is ISqlSchemaDatabase decSchemaDb
                && decSchemaDb.OpenSchemaWriter(out _) is { } decWriter
                && decWriter.HasPendingRolledBackPages(database.Workspace))
            {
                if (acceptsFailure is null || acceptsFailure(failure))
                {
                    SchemaOutcome flushOutcome = decWriter.FlushPendingRolledBackPages(database.Workspace);
                    if (flushOutcome.PublishedAny)
                    {
                        NotifySchemaPublished(decSchemaDb, flushOutcome.ExtentPages);
                    }
                    if (!flushOutcome.Succeeded && flushOutcome.Accepted.Open != MutationOpen.None)
                    {
                        return ActionOutcome.Fail(SqlFailure.Open(
                            SqlPhase.Execute,
                            $"NotModelled.SchemaAccept.{flushOutcome.Accepted.Open}",
                            flushOutcome.Accepted.Detail ?? flushOutcome.Accepted.Open.ToString()));
                    }
                }
            }
            return ActionOutcome.Fail(failure!);
        }
        BoundDdl? plan = DdlBinder.Bind(stmt, database, out failure, route);
        if (plan is null)
        {
            // Colliding SQL/ADO CREATE TABLE (3380) writes two page-0 commits and increments MSysObjects/MSysACEs
            // UniqueEntryCount (r-q28-schema-write-open/pair-sql-*, pair-ado-*).
            // Non-read-only depth-0 SQL CREATE TABLE 3010 writes page-0 commit counters and page-1 extent reservation
            // / loop-rollback side effects (evidence/r-q66-ready-gate/value-diff-defaults-and-dup-create-sql-accdb
            // 69b549cbae.a1 calls 125-144, 159-179; evidence/r-q67-ready-gate/coll-append-and-enum-mutation-accdb
            // 9757512bd7.a1 calls 63[1..11]; BUG-CRB-042).
            // Skip side effects if the caller will refuse the error so nothing is written.
            if (stmt is CreateTableStatement ct
                && failure is { IsNotModelled: false }
                && (failure.Number == 3380 || (failure.Number == 3010 && route == SchemaRoute.Sql && database.Workspace.Depth == 0)))
            {
                if (acceptsFailure is not null && !acceptsFailure(failure))
                {
                    return ActionOutcome.Fail(failure);
                }
                return ExecuteDuplicateCreateTable(ct, failure, database, route);
            }
            return ActionOutcome.Fail(failure!);
        }
        return Execute(plan, database, options, source, acceptsFailure);
    }

    /// <summary>
    /// Publishes a schema mutation to <paramref name="schemaDb"/> and guarantees its <see cref="ISqlDatabase.PlanCache"/>
    /// is invalidated exactly once even if <see cref="ISqlSchemaDatabase.OnSchemaPublished"/> does not invalidate it.
    /// </summary>
    internal static void NotifySchemaPublished(ISqlSchemaDatabase schemaDb, ulong extentPages)
    {
        Planning.PreparedPlanCache? cache = schemaDb.PlanCache;
        long beforeGen = cache?.CurrentSchemaGeneration ?? 0;
        schemaDb.OnSchemaPublished(extentPages);
        if (cache is not null && cache.CurrentSchemaGeneration == beforeGen)
        {
            cache.InvalidateSchema();
        }
    }

    private static ActionOutcome ExecuteDuplicateCreateTable(
        CreateTableStatement ct,
        SqlFailure bindFailure,
        ISqlActionDatabase database,
        SchemaRoute route)
    {
        if (database is not ISqlSchemaDatabase schemaDb)
        {
            return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.SchemaHost", "database host does not implement ISqlSchemaDatabase"));
        }
        if (database.Workspace.Depth > 0)
        {
            return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.TransactionalDdlOverlay", "DDL inside an active Workspace transaction is not yet visible to subsequent catalog reads"));
        }
        SchemaWriter? writer = schemaDb.OpenSchemaWriter(out string? writerFailure);
        if (writer is null)
        {
            return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.SchemaWriter", writerFailure ?? "SchemaWriter unavailable"));
        }
        var request = new CreateTableRequest(
            ct.TableName,
            [.. ct.Columns.Select(c => new NewField(c.Name, NewFieldType.Long))],
            route);
        if (bindFailure.Number == 3010 && writer.Check(request)?.Error != 3010)
        {
            return ActionOutcome.Fail(bindFailure);
        }
        SchemaOutcome outcome = writer.CreateTable(database.Workspace, request, schemaDb.NowDateBits(), schemaDb.NowDateBits());
        if (outcome.PublishedAny || outcome.Succeeded)
        {
            NotifySchemaPublished(schemaDb, outcome.ExtentPages);
        }
        if (outcome.Refused is { } refused)
        {
            if (refused.Error == bindFailure.Number)
            {
                return ActionOutcome.Fail(bindFailure);
            }
            if (refused.Error is int errNum)
            {
                return ActionOutcome.Fail(SqlFailure.Ace(SqlPhase.Execute, errNum, $"ACE schema error {errNum}"));
            }
            return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.SchemaWriter", refused.NotWritten ?? "SchemaWriter refused request"));
        }
        if (outcome.Accepted.Error is { } mutErr)
        {
            return ActionOutcome.Fail(SqlFailure.Ace(SqlPhase.Execute, mutErr.Number, mutErr.Describe()));
        }
        return ActionOutcome.Fail(SqlFailure.Open(
            SqlPhase.Execute,
            $"NotModelled.SchemaAccept.{outcome.Accepted.Open}",
            outcome.Accepted.Detail ?? outcome.Accepted.Open.ToString()));
    }

    public static bool IsSchemaDatabaseSizeLimit(SchemaOutcome outcome) =>
        outcome.Accepted.Error is { Number: MutationError.DatabaseSizeLimit }
        || outcome.Refused is { Error: MutationError.DatabaseSizeLimit }
        || (outcome.Refused is { Error: null, NotWritten: { } notWritten }
            && notWritten.Contains("(DAO 3049;", StringComparison.Ordinal))
        || (outcome.Accepted.Detail is { } acceptDetail
            && acceptDetail.Contains("(DAO 3049;", StringComparison.Ordinal));

    /// <summary>Execute a bound SQL DDL plan through <see cref="SchemaWriter"/>.</summary>
    public static ActionOutcome Execute(
        BoundDdl plan,
        ISqlActionDatabase database,
        int options = 0,
        ActionErrorSource source = ActionErrorSource.Database,
        Func<SqlFailure, bool>? acceptsFailure = null)
    {
        if ((options & ~AdmittedOptionsMask) != 0)
        {
            return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.ExecuteOptions", $"Execute options 0x{options:X} outside dbFailOnError/dbConsistent/dbInconsistent"));
        }
        if (database.ReadOnly)
        {
            return ReadOnlyBoundRefusal(plan, source);
        }
        if (source == ActionErrorSource.AdoCommand)
        {
            return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.AdoCommandDdl", "DDL via ADODB.Command.Execute is not recorded"));
        }
        if (database is not ISqlSchemaDatabase schemaDb)
        {
            return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.SchemaHost", "database host does not implement ISqlSchemaDatabase"));
        }
        bool allowedDepth1Ddl = plan.Kind is BoundDdlKind.CreateTable or BoundDdlKind.DropTable
            || (plan.Kind == BoundDdlKind.AlterAddColumn && source is ActionErrorSource.Database or ActionErrorSource.Ado)
            || (source == ActionErrorSource.Database
                && (plan.Kind == BoundDdlKind.CreateIndex
                    || (plan.Kind == BoundDdlKind.DropIndex && plan.Syntax is not AlterTableStatement)));
        bool allowedDepth2Ddl = source == ActionErrorSource.Database
            && plan.Kind is BoundDdlKind.CreateTable or BoundDdlKind.DropTable or BoundDdlKind.AlterAddColumn or BoundDdlKind.CreateIndex;
        if (database.Workspace.Depth > 2
            || (database.Workspace.Depth == 2 && !allowedDepth2Ddl)
            || (database.Workspace.Depth == 1 && !allowedDepth1Ddl))
        {
            // 4nfc (evidence/r-q53-conv-abspos-subq-loc/txnddl-commit-rollback-accdb, txnddl-commit-rollback-mdb,
            // evidence/r-q28-schema-write-open/txn-sql-create-commit, txn-sql-create-rollback,
            // evidence/r-q94-ready-gate/txn-ddl-begintrans-commit-rollback-accdb-mdb 12304ba162.a1,
            // evidence/r-q63-ready-gate/ado-batch-and-cursor-visibility-accdb d02599cf7d.a1 call 84,
            // evidence/r-oledb-odbc/txn-ddl-rollback a6ef84f627.a1 & b6e0df0330.a1 calls 13, 61):
            // depth-1 SQL CREATE TABLE, ALTER TABLE ADD COLUMN (DAO SQL and ACCDB ADO), CREATE INDEX, DROP INDEX,
            // and DROP TABLE are recorded inside BeginTrans.
            return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.TransactionalDdlOverlay", $"DDL {plan.Kind} inside Workspace transaction depth {database.Workspace.Depth} is not recorded (qualified.md R-TXN-1 4nfc Open)"));
        }
        if (schemaDb.PageCount >= 510)
        {
            // Plain depth-0 ACCDB CreateTable (evidence/r-par-1/create-fold, evidence/r-par-1/create-fold2,
            // evidence/r-q-expr-sql/create-fold) already uses SchemaWriter.TryInitializeMapPage (rebased inline maps)
            // and PageAllocator's 0x01+0x05 global map past 512 pages. Keep non-CreateTable DDL and unrecorded
            // CreateTable sub-shapes (BeginTrans, FK, CHECK, DEFAULT, NOT NULL, BigInt/DateTime2, Jet 4 MDB) refused
            // past page 510 until recorded.
            bool plainCreateTableShape = plan.Kind == BoundDdlKind.CreateTable
                && database.Workspace.Depth == 0
                && plan.CreateTable is { HasForeignKeys: false, CheckConstraint: null } createReq
                && !createReq.Fields.Any(static f =>
                    f.DefaultValue is not null
                    || f.Required
                    || f.Type is NewFieldType.BigInt or NewFieldType.DateTime2);
            if (!plainCreateTableShape
                && plan.Kind is BoundDdlKind.CreateTable
                    or BoundDdlKind.CreateIndex
                    or BoundDdlKind.AddCheckConstraint
                    or BoundDdlKind.AddForeignKey
                    or BoundDdlKind.AlterAddColumn
                    or BoundDdlKind.AlterModifyColumn)
            {
                return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.SchemaWriterInlineMapRange", $"file has {schemaDb.PageCount} pages; SchemaWriter's inline map encoder only handles pages < 512"));
            }
        }
        SchemaWriter? writer = schemaDb.OpenSchemaWriter(out string? writerFailure);
        if (writer is null)
        {
            return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.SchemaWriter", writerFailure ?? "SchemaWriter unavailable"));
        }
        if (plan.Kind == BoundDdlKind.CreateTable && schemaDb.PageCount >= 510 && !writer.IsVerifiedAccdb)
        {
            return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.SchemaWriterInlineMapRange", $"file has {schemaDb.PageCount} pages; CREATE TABLE past page 510 is only recorded on ACCDB"));
        }

        Func<int, bool>? acceptsError = acceptsFailure is null
            ? null
            : errNum => acceptsFailure(SqlFailure.Ace(SqlPhase.Execute, errNum, FormatSchemaErrorMessage(errNum, plan)));

        if (plan.Kind == BoundDdlKind.DropTable && plan.DropTables is { Count: > 1 } multiDrops)
        {
            if (database.Workspace.Depth > 0)
            {
                return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.DdlMultiDropTable", "multi-table DROP TABLE inside BeginTrans is not modelled"));
            }
            SchemaOutcome multiOutcome = writer.DropTables(database.Workspace, multiDrops);
            if (multiOutcome.PublishedAny || multiOutcome.Succeeded)
            {
                NotifySchemaPublished(schemaDb, multiOutcome.ExtentPages);
            }
            if (multiOutcome.Succeeded)
            {
                return ActionOutcome.OkDdl();
            }
            if (multiOutcome.Refused is { } multiRefused)
            {
                if (multiRefused.Error is int multiErr)
                {
                    return ActionOutcome.Fail(SqlFailure.Ace(SqlPhase.Execute, multiErr, FormatSchemaErrorMessage(multiErr, plan)));
                }
                return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.DdlMultiDropTable", multiRefused.NotWritten ?? "multi-table DROP TABLE is not modelled"));
            }
            if (multiOutcome.Accepted.Error is { } multiMutErr)
            {
                return ActionOutcome.Fail(SqlFailure.Ace(SqlPhase.Execute, multiMutErr.Number, multiMutErr.Describe()));
            }
            return ActionOutcome.Fail(SqlFailure.Open(
                SqlPhase.Execute,
                $"NotModelled.SchemaAccept.{multiOutcome.Accepted.Open}",
                multiOutcome.Accepted.Detail ?? multiOutcome.Accepted.Open.ToString()));
        }

        SchemaOutcome RunDdl(SchemaWriter activeWriter) => plan.Kind switch
        {
            BoundDdlKind.CreateTable => activeWriter.CreateTable(database.Workspace, plan.CreateTable!, schemaDb.NowDateBits(), schemaDb.NowDateBits(), acceptsError),
            BoundDdlKind.CreateIndex => activeWriter.CreateIndex(database.Workspace, plan.CreateIndex!, schemaDb.NowDateBits(), acceptsError),
            BoundDdlKind.DropTable => activeWriter.DropTable(database.Workspace, plan.DropTable!),
            BoundDdlKind.AddCheckConstraint => activeWriter.AddCheckConstraint(database.Workspace, plan.AddCheckConstraint!, schemaDb.NowDateBits(), schemaDb.NowDateBits()),
            BoundDdlKind.AddForeignKey => activeWriter.AddForeignKey(database.Workspace, plan.AddForeignKey!, schemaDb.NowDateBits(), schemaDb.NowDateBits()),
            BoundDdlKind.AlterAddColumn => activeWriter.AlterAddColumn(database.Workspace, plan.AlterAddColumn!, schemaDb.NowDateBits(), acceptsError),
            BoundDdlKind.AlterModifyColumn => activeWriter.AlterModifyColumn(
                database.Workspace,
                plan.AlterModifyColumn! with { RuleBinder = new ExpressionRuleBinder(database.Context) },
                schemaDb.NowDateBits()),
            BoundDdlKind.AlterDropColumn => activeWriter.AlterDropColumn(database.Workspace, plan.AlterDropColumn!, schemaDb.NowDateBits()),
            BoundDdlKind.DropIndex => activeWriter.DropIndex(database.Workspace, plan.DropIndex!, schemaDb.NowDateBits()),
            BoundDdlKind.DropForeignKey => activeWriter.DeleteRelation(database.Workspace, plan.DropForeignKey!, schemaDb.NowDateBits()),
            BoundDdlKind.DropCheckConstraint => activeWriter.DropCheckConstraint(database.Workspace, plan.DropCheckConstraint!, schemaDb.NowDateBits()),
            BoundDdlKind.CreateQuery => activeWriter.CreateQueryDef(database.Workspace, plan.CreateQuery!, schemaDb.NowDateBits(), schemaDb.NowDateBits(), out _),
            BoundDdlKind.DropQuery => activeWriter.DeleteQueryDef(database.Workspace, plan.DropQueryName!, out _, isAdoDdl: true),
            _ => new SchemaOutcome(new SchemaRefusal(null, plan.Kind.ToString()), default, 0),
        };

        SchemaOutcome outcome = RunDdl(writer);
        if (!outcome.Succeeded
            && !outcome.PublishedAny
            && IsSchemaDatabaseSizeLimit(outcome))
        {
            var sizeErr = new MutationError(MutationError.DatabaseSizeLimit, MutationErrorSource.Database);
            if (database.Workspace.TryAutoSealOnSizeLimit(schemaDb.SchemaCache, sizeErr, out MutationError? sealErr, out MutationOpen sealOpen, out string? sealDetail))
            {
                if (schemaDb.OpenSchemaWriter(out string? retryWriterFailure) is { } retryWriter)
                {
                    outcome = RunDdl(retryWriter);
                }
                else
                {
                    return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.SchemaWriter", retryWriterFailure ?? "SchemaWriter unavailable after Large-File Mode auto-seal"));
                }
            }
            else if (sealErr is { } deniedSeal)
            {
                return ActionOutcome.Fail(SqlFailure.Ace(SqlPhase.Execute, deniedSeal.Number, deniedSeal.Describe()));
            }
            else if (sealOpen != MutationOpen.None)
            {
                return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, $"NotModelled.Edit.{sealOpen}", sealDetail ?? sealOpen.ToString()));
            }
            else
            {
                return ActionOutcome.Fail(SqlFailure.Ace(SqlPhase.Execute, sizeErr.Number, sizeErr.Describe()));
            }
            if (!outcome.Succeeded && IsSchemaDatabaseSizeLimit(outcome))
            {
                if (outcome.PublishedAny)
                {
                    NotifySchemaPublished(schemaDb, outcome.ExtentPages);
                }
                return ActionOutcome.Fail(SqlFailure.Ace(SqlPhase.Execute, sizeErr.Number, sizeErr.Describe()));
            }
        }

        if (outcome.PublishedAny || outcome.Succeeded)
        {
            NotifySchemaPublished(schemaDb, outcome.ExtentPages);
        }
        if (outcome.Succeeded)
        {
            if (outcome.RowsAffected > 0)
            {
                // evidence/r-def-expr-sql/ddl-alter-column-forms (calls 159..196) and
                // evidence/r-q89-ready-gate/ddl-alter-col-datetime-drop-constraint-and-fk-accdb (5fb76f825f.a1 call 42):
                // ALTER TABLE ALTER COLUMN rewriting existing rows updates RecordsAffected to the rewritten row count.
                return ActionOutcome.Ok(outcome.RowsAffected);
            }
            // r-def-expr-sql/ddl-counter-seed-increment, r-sql-2-3/act-ddl-columns-indexes:
            // successful DDL preserves the database's last successful DML RecordsAffected (0 before any DML).
            return ActionOutcome.OkDdl();
        }

        if (outcome.Refused is { } refused)
        {
            if (refused.Error is int errNum)
            {
                return ActionOutcome.Fail(SqlFailure.Ace(SqlPhase.Execute, errNum, refused.Message ?? FormatSchemaErrorMessage(errNum, plan)));
            }
            string notWritten = refused.NotWritten ?? "SchemaWriter refused request";
            string notModelledCode = "NotModelled.SchemaWriter";
            if (notWritten.StartsWith("NotModelled.", StringComparison.Ordinal))
            {
                int colonIdx = notWritten.IndexOf(':');
                if (colonIdx > "NotModelled.".Length)
                {
                    notModelledCode = notWritten[..colonIdx];
                }
            }
            return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, notModelledCode, notWritten));
        }

        if (outcome.Accepted.Error is { } mutErr)
        {
            return ActionOutcome.Fail(SqlFailure.Ace(SqlPhase.Execute, mutErr.Number, mutErr.Describe()));
        }
        return ActionOutcome.Fail(SqlFailure.Open(
            SqlPhase.Execute,
            $"NotModelled.SchemaAccept.{outcome.Accepted.Open}",
            outcome.Accepted.Detail ?? outcome.Accepted.Open.ToString()));
    }

    private static string FormatSchemaErrorMessage(int errNum, BoundDdl plan) => errNum switch
    {
        3000 => SqlMessages.TypeMismatch,
        3001 => SqlMessages.InvalidArgument,
        3010 => SqlMessages.TableAlreadyExists(plan.CreateTable?.Name ?? ""),
        3022 => SqlMessages.DuplicateIndexValue,
        3058 => SqlMessages.NullInIndex,
        3125 => SqlMessages.InvalidObjectName(plan.CreateTable?.Name ?? plan.CreateIndex?.Index.Name ?? plan.AddCheckConstraint?.ConstraintName ?? plan.AddForeignKey?.ForeignKey.Name ?? ""),
        3163 => "The field is too small to accept the amount of data you attempted to add. Try inserting or pasting less data.",
        3259 => SqlMessages.InvalidFieldDataType,
        3280 => SqlMessages.CannotDeleteIndexedField,
        3281 => "Cannot delete this index or table. It is either the current index or is used in a relationship.",
        3355 => FormatUnrecognizedDefaultMessage(plan),
        3372 => SqlMessages.NoSuchIndex(plan.DropIndex?.IndexName ?? "", plan.DropIndex?.Table ?? ""),
        3379 => $"Cannot create relationships to enforce referential integrity. Existing data in table '{plan.AddForeignKey?.Table ?? ""}' violates referential integrity rules in table '{plan.AddForeignKey?.ForeignKey.ReferencedTable ?? ""}'.",
        3464 => SqlMessages.DataTypeMismatch,
        3755 => SqlMessages.CheckConstraintDoesNotExist(plan.DropCheckConstraint?.ConstraintName ?? ""),
        _ => $"ACE schema error {errNum}",
    };

    private static string FormatUnrecognizedDefaultMessage(BoundDdl plan)
    {
        if (plan.CreateTable is { } ct)
        {
            foreach (NewField f in ct.Fields)
            {
                if (f.DefaultValue is not null
                    && SchemaWriter.ClassifyDefaultValue(f.Type, f.DefaultValue, out string? fieldName, out _) == DefaultValueCheckKind.UnrecognizedField
                    && fieldName is not null)
                {
                    return SqlMessages.UnrecognizedFieldInDefault(fieldName, ct.Name);
                }
            }
        }
        return "ACE schema error 3355";
    }

    /// <summary>
    /// DDL on a read-only Database handle (R-SQL-2 / R-LOCK-1; qualified.md, <c>r-q43-schema-lval-index/ro-ddl-disc-accdb</c>):
    /// <list type="bullet">
    /// <item>DAO <c>DROP TABLE &lt;missing&gt;</c> raises 3376 before checking read-only (both alone and beside a peer
    /// writable handle: calls 10, 22).</item>
    /// <item>Recorded DAO DDL targets (<c>DROP TABLE &lt;existing&gt;</c>, <c>CREATE TABLE &lt;new&gt;</c>,
    /// <c>CREATE INDEX ... ON &lt;existing&gt;</c>, <c>ALTER TABLE &lt;existing&gt; ADD COLUMN ...</c>: calls 11–14)
    /// keep <c>NotModelled.ReadOnlyAction</c> until the host layer checks peer writable handles, carrying structured
    /// <see cref="ReadOnlyActionInfo"/> for 3370 (<c>Cannot modify the design of table '&lt;T&gt;'. It is in a read-only database.</c>).</item>
    /// <item>ADO <c>Mode=Read</c> DDL and other unrecorded DDL forms stay plain <c>NotModelled.ReadOnlyAction</c> (<see cref="SqlFailure.ReadOnlyInfo"/> null).</item>
    /// </list>
    /// </summary>
    private static ActionOutcome ExecuteOnReadOnly(string sql, ISqlActionDatabase database, ActionErrorSource source)
    {
        if (ActionExecutor.IsAdo(source))
        {
            return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.ReadOnlyAction", "DDL Execute on a read-only Database handle"));
        }
        DdlStatement? stmt = DdlParser.Parse(sql, out _, allowAdoCheck: false);
        switch (stmt)
        {
            case DropTableStatement { TableNames.Count: 1 } drop:
                {
                    string name = drop.TableNames[0];
                    if (!DdlBinder.IsLinked(database, name))
                    {
                        if (DdlBinder.FindTable(database, name) is null)
                        {
                            // r-q43-schema-lval-index/ro-ddl-disc-accdb calls 10 & 22: missing-table 3376 precedes read-only check.
                            return ActionOutcome.Fail(SqlFailure.Ace(SqlPhase.Bind, 3376, SqlMessages.TableDoesNotExist(name)));
                        }
                        // Call 11: valid DROP TABLE <existing> -> 3370 when alone.
                        if (DdlBinder.Bind(drop, database, out _, SchemaRoute.Sql) is not null)
                        {
                            return ReadOnlyDdlRefusal(name);
                        }
                    }
                    break;
                }
            case CreateTableStatement ct:
                {
                    // Call 12: valid CREATE TABLE <new> -> 3370 when alone; invalid forms (e.g. duplicate column 3380,
                    // invalid type 3292, existing table 3010) and BIGINT/DATETIME2 (3370 vs MDB 3001 precedence unrecorded)
                    // keep ReadOnlyInfo null.
                    if (!ct.Columns.Any(c => c.DataType.Kind is DdlTypeKind.BigInt or DdlTypeKind.DateTime2)
                        && DdlBinder.Bind(ct, database, out _, SchemaRoute.Sql) is not null)
                    {
                        return ReadOnlyDdlRefusal(ct.TableName);
                    }
                    break;
                }
            case CreateIndexStatement ci:
                {
                    // Call 13: valid CREATE INDEX IX_V ON T (V) -> 3370 when alone.
                    if (DdlBinder.Bind(ci, database, out _, SchemaRoute.Sql) is not null)
                    {
                        return ReadOnlyDdlRefusal(ci.TableName);
                    }
                    break;
                }
            case AlterTableStatement { Action: AddColumnsAlterAction addCols } at:
                {
                    // Call 14: valid ALTER TABLE T ADD COLUMN W LONG -> 3370 when alone. DdlBinder.Bind validates the
                    // table, column names, types and constraints without writing and succeeds (or returns NotModelled.DdlAlterTable
                    // for valid-but-unmodelled ADD shapes) only when no bind error (3371, 3380, 3292, 3211, ...) precedes it.
                    if (!addCols.Columns.Any(c => c.DataType.Kind is DdlTypeKind.BigInt or DdlTypeKind.DateTime2))
                    {
                        BoundDdl? bound = DdlBinder.Bind(at, database, out SqlFailure? bindFailure, SchemaRoute.Sql);
                        if (bound is not null || bindFailure is { NotModelled: "NotModelled.DdlAlterTable" })
                        {
                            return ReadOnlyDdlRefusal(at.TableName);
                        }
                    }
                    break;
                }
        }
        return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.ReadOnlyAction", "DDL Execute on a read-only Database handle"));
    }

    private static ActionOutcome ReadOnlyBoundRefusal(BoundDdl plan, ActionErrorSource source)
    {
        if (ActionExecutor.IsAdo(source))
        {
            return ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.ReadOnlyAction", "DDL Execute on a read-only Database handle"));
        }
        return plan.Kind switch
        {
            BoundDdlKind.DropTable when plan.Syntax is DropTableStatement { TableNames.Count: 1 } drop => ReadOnlyDdlRefusal(drop.TableNames[0]),
            BoundDdlKind.CreateTable when plan.Syntax is CreateTableStatement create
                && !create.Columns.Any(c => c.DataType.Kind is DdlTypeKind.BigInt or DdlTypeKind.DateTime2) => ReadOnlyDdlRefusal(create.TableName),
            BoundDdlKind.CreateIndex when plan.Syntax is CreateIndexStatement index => ReadOnlyDdlRefusal(index.TableName),
            BoundDdlKind.AlterAddColumn when plan.Syntax is AlterTableStatement { Action: AddColumnsAlterAction addCols } at
                && !addCols.Columns.Any(c => c.DataType.Kind is DdlTypeKind.BigInt or DdlTypeKind.DateTime2) => ReadOnlyDdlRefusal(at.TableName),
            _ => ActionOutcome.Fail(SqlFailure.Open(SqlPhase.Execute, "NotModelled.ReadOnlyAction", "DDL Execute on a read-only Database handle")),
        };
    }

    private static ActionOutcome ReadOnlyDdlRefusal(string tableName) => ActionOutcome.Fail(
        SqlFailure.Open(SqlPhase.Execute, "NotModelled.ReadOnlyAction", "DDL Execute on a read-only Database handle") with
        {
            ReadOnlyInfo = new ReadOnlyActionInfo(3370, SqlMessages.CannotModifyTableDesign(tableName), tableName),
        });
}
