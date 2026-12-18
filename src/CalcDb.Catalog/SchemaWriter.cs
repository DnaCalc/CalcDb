using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;

namespace CalcDb.Catalog;

/// <summary>
/// The route a catalog change came by. ACE writes SQL and DAO differently for the same table (evidence/r-q11-ddl-closure:
/// create-one-long by <c>Execute</c>, append-dao by <c>TableDefs.Append</c>; evidence/r-q15-ddl-open/lv-dao-fields-*;
/// evidence/r-q26-column-order/dao-*): the DAO route stores a property blob on the MSysObjects row in definition order,
/// a later DateUpdate, and no collation on a Long column, with N+1 commits during Append for N fields (the intermediate
/// row states are not recorded).
/// The ADO route (<c>Microsoft.ACE.OLEDB.12.0</c>, evidence/r-q21-ddl-types: col-long-ado, col-counter-seed-inc-ado,
/// col-decimal-ado*) writes the same bytes as SQL and additionally admits <see cref="NewFieldType.Decimal"/>.
/// </summary>
public enum SchemaRoute : byte
{
    Sql,
    Dao,
    Ado,
}

/// <summary>The field types a new table takes (evidence/r-q11-ddl-closure, evidence/r-q21-ddl-types); unrecorded types stay refused by name.</summary>
public enum NewFieldType : byte
{
    Long,
    Text,
    YesNo,
    Byte,
    Short,
    Counter,
    Currency,
    Single,
    Double,
    DateTime,
    Binary,
    VarBinary,
    Ole,
    Memo,
    Guid,
    Decimal,
    BigInt,
    DateTime2,
    ComplexByte,
    ComplexShort,
    ComplexLong,
    ComplexSingle,
    ComplexDouble,
    ComplexGuid,
    ComplexDecimal,
    ComplexText,
    Attachment,
}

/// <summary>
/// A field of a new table (II-11 §28 field descriptor; DAO CreateField): its name, type, optional size
/// (characters for Text; bytes for Binary/VarBinary), optional Counter <c>(Seed, Increment)</c>, Decimal
/// <c>(Precision, Scale)</c> (with <c>ImplicitDecimalPrecision</c> marking bare <c>DECIMAL</c> recorded only on
/// ACCDB), <c>Required</c> (<c>NOT NULL</c> on SQL/ADO: evidence/r-q15-ddl-open/lv-sql-notnull-*,
/// evidence/r-q34-ddl-sweep/nn-*), <c>UnicodeCompression</c> (ADO <c>WITH COMPRESSION</c> on nullable unindexed
/// Text/Memo: evidence/r-q36-publication-bytes/create-feff-*), and <c>DefaultValue</c> (ADO SQL DDL <c>DEFAULT</c>:
/// evidence/r-q49-dt2-draftprops/ddl-default-*).
/// </summary>
public sealed record NewField(
    string Name,
    NewFieldType Type,
    int Size = 0,
    int? Seed = null,
    int? Increment = null,
    byte Precision = 0,
    byte Scale = 0,
    bool Required = false,
    bool UnicodeCompression = false,
    bool ImplicitDecimalPrecision = false,
    bool AllowZeroLength = false,
    string? DefaultValue = null,
    bool VariableLayout = false,
    string? ValidationRule = null,
    string? ValidationText = null,
    bool AutoIncr = false,
    string? Expression = null,
    bool AppendOnly = false,
    bool AutoGenerateGuid = false,
    bool FixedLayout = false,
    short? OrdinalPosition = null);

/// <summary>
/// An index of a table (II-11 §28 constraint or CREATE INDEX): its name, its fields in key order, its option flags
/// (<c>PrimaryKey</c>, <c>Unique</c>, <c>DisallowNull</c>, <c>IgnoreNull</c>), and optional per-column descending flags
/// (<c>null</c> means all ascending; evidence/r-q11-ddl-closure, evidence/r-q21-ddl-types).
/// </summary>
public sealed record NewIndex(
    string Name,
    IReadOnlyList<string> Fields,
    bool PrimaryKey,
    bool Unique = false,
    bool DisallowNull = false,
    bool IgnoreNull = false,
    IReadOnlyList<bool>? Descending = null,
    bool IsGeneratedName = false);

/// <summary>
/// A named FOREIGN KEY / DAO Relation descriptor (II-11 §28; evidence/r-q34-ddl-sweep/fk-*, alt-fk-*;
/// evidence/r-q46-dao-ddl-multi/rel-*; evidence/r-q47-bigint-expr-edges/rel-*): its name, child column name(s),
/// referenced parent table and parent column name(s), and attributes (<see cref="OnDeleteCascade"/>,
/// <see cref="OnUpdateCascade"/>, <see cref="Unique"/>, <see cref="DontEnforce"/>).
/// </summary>
public sealed record NewForeignKey(
    string Name,
    IReadOnlyList<string> Fields,
    string ReferencedTable,
    IReadOnlyList<string> ReferencedFields,
    bool OnDeleteCascade = false,
    bool OnUpdateCascade = false,
    bool Unique = false,
    bool DontEnforce = false);

/// <summary>A named SQL CHECK constraint attached during ADO <c>CREATE TABLE</c> (r-q50-jk44-ddl-vis/ddl-multi-constraint-table-*).</summary>
public sealed record NewCheckConstraint(string Name, string ColumnName, string Expression);

/// <summary>A typed CREATE TABLE request over the catalog mutation service (II-11 §28, F-114; II-06 catalog mutation).</summary>
public sealed record CreateTableRequest(
    string Name,
    IReadOnlyList<NewField> Fields,
    SchemaRoute Route,
    IReadOnlyList<NewIndex>? Indexes = null,
    NewForeignKey? ForeignKey = null,
    bool IsMakeTable = false,
    NewCheckConstraint? CheckConstraint = null,
    IMutationRuleBinder? RuleBinder = null,
    bool IsAdox = false,
    string? ValidationRule = null,
    string? ValidationText = null)
{
    public IReadOnlyList<NewIndex> AllIndexes => Indexes ?? [];
}

/// <summary>A typed CREATE INDEX request on an existing table (II-11 §28).</summary>
public sealed record CreateIndexRequest(string Table, NewIndex Index, SchemaRoute Route);

/// <summary>A typed DROP TABLE request (II-11 §28).</summary>
public sealed record DropTableRequest(string Table, SchemaRoute Route);

/// <summary>
/// A typed DAO attached/linked table (<c>dbAttachedTable = 6</c>) append request
/// (evidence/r-q63-ready-gate/linked-tabledef-metadata-and-delete-accdb).
/// </summary>
public sealed record CreateLinkedTableRequest(
    string Name,
    string ForeignName,
    string DatabasePath,
    string? Connect = null,
    SchemaRoute Route = SchemaRoute.Dao,
    bool SavePassword = false);

/// <summary>
/// A typed DAO <c>TableDef.RefreshLink</c> request on an attached/linked table
/// (evidence/r-q63-ready-gate/linked-tabledef-metadata-and-delete-accdb).
/// </summary>
public sealed record RefreshLinkedTableRequest(
    string Table,
    string DatabasePath,
    string? Connect = null,
    SchemaRoute Route = SchemaRoute.Dao,
    bool SavePassword = false);

/// <summary>
/// A typed attached <c>TableDef.CreateField</c> + <c>Fields.Append</c> request
/// (W-07 / R-CAT-1, R-DAO-1; evidence/r-q46-dao-ddl-multi/cf-attached-scalar-*, cf-attached-decimal-*).
/// </summary>
public sealed record AddFieldRequest(
    string Table,
    NewField Field,
    SchemaRoute Route,
    Guid? ComplexFlatGuid = null,
    Guid? VhGuid = null,
    Guid? VhTypeGuid = null,
    Guid? VhModifiedGuid = null,
    IMutationRuleBinder? RuleBinder = null);

/// <summary>
/// A typed <c>ALTER TABLE ... ADD CONSTRAINT ... CHECK (...)</c> request (II-11 §28;
/// evidence/r-q34-ddl-sweep/alt-check-*, r-q30-sql-check, r-q31-sql-check-2).
/// </summary>
public sealed record AddCheckConstraintRequest(
    string Table,
    string ConstraintName,
    string ColumnName,
    string Expression,
    SchemaRoute Route);

/// <summary>
/// A typed <c>ALTER TABLE ... ADD CONSTRAINT ... FOREIGN KEY (...) REFERENCES ... (...)</c> or DAO
/// <c>Relations.Append</c> request (II-11 §28; evidence/r-q34-ddl-sweep/alt-fk-*; evidence/r-q46-dao-ddl-multi/rel-*;
/// evidence/r-q47-bigint-expr-edges/rel-*).
/// </summary>
public sealed record AddForeignKeyRequest(
    string Table,
    NewForeignKey ForeignKey,
    SchemaRoute Route);

/// <summary>
/// A typed DAO <c>Relations.Delete(Name)</c> or SQL <c>ALTER TABLE ... DROP CONSTRAINT fk</c> request
/// (W-07 / R-CAT-1, R-DAO-1; evidence/r-q47-bigint-expr-edges/reldel-*, rel-multi-parent-*,
/// evidence/r-q44-ddl-alter-types/dropcon-fk-*).
/// </summary>
public sealed record DeleteRelationRequest(string Name, SchemaRoute Route);

/// <summary>Classification of an ADO SQL DDL column <c>DEFAULT</c> expression (W-07 / R-CAT-1; evidence/r-q49-dt2-draftprops/ddl-default-*).</summary>
public enum DefaultValueCheckKind : byte
{
    Valid,
    /// <summary>Type mismatch (ACE 3000; <c>TE_BadType</c>: <c>A LONG DEFAULT 'abc'</c>).</summary>
    TypeMismatch,
    /// <summary>Unrecognized field reference in default expression (ACE 3355; <c>TE_BadCol</c>: <c>A LONG DEFAULT [ID]</c>).</summary>
    UnrecognizedField,
    /// <summary>Expression or target-type combination not decided by any retained record.</summary>
    Undecided,
}

/// <summary>
/// A typed SQL/ADO <c>ALTER TABLE ... ADD COLUMN ...</c> request (W-07 / R-CAT-1;
/// evidence/r-q44-ddl-alter-types/add-*, ext-*-alter-*, evidence/r-q49-dt2-draftprops/ddl-default-alter-*).
/// </summary>
public sealed record AlterAddColumnRequest(string Table, NewField Field, SchemaRoute Route);

/// <summary>The kind of <c>ALTER TABLE ... ALTER COLUMN ...</c> change (W-07 / R-CAT-1; evidence/r-q44-ddl-alter-types/alt-*, evidence/r-q49-dt2-draftprops/ddl-default-alter-*).</summary>
public enum AlterColumnKind : byte
{
    /// <summary>Change column type and/or Text size, optionally updating <c>DefaultValue</c> on ADO.</summary>
    ModifyTypeOrSize,
    /// <summary>Same type and size with <c>NOT NULL</c>: writes <c>Required = 0x01</c> to <c>MSysObjects.LvProp</c> without editing the TableDef.</summary>
    SetRequired,
    /// <summary>Same type and size with <c>NULL</c>: ACE 0-byte no-op (<c>alt-notnull-toggle-accdb-dao</c>).</summary>
    ClearRequiredNoOp,
    /// <summary>ADO <c>ALTER COLUMN col SET DEFAULT expr</c>: sets or replaces <c>DefaultValue</c> in <c>MSysObjects.LvProp</c>.</summary>
    SetDefault,
    /// <summary>ADO <c>ALTER COLUMN col DROP DEFAULT</c>: removes <c>DefaultValue</c> from <c>MSysObjects.LvProp</c>, preserving <c>Names</c>.</summary>
    DropDefault,
    /// <summary>ACCDB SQL <c>ALTER COLUMN col COUNTER[(seed, step)]</c>: updates TDEF <c>AutoNumberLast</c>/<c>AutoNumberIncrement</c> without touching <c>MSysObjects.DateUpdate</c> (<c>evidence/r-q55-cat-pct/ddl-alter-col-counter-accdb</c>).</summary>
    ReseedCounter,
}

/// <summary>
/// A typed SQL/ADO <c>ALTER TABLE ... ALTER COLUMN ...</c> request (W-07 / R-CAT-1;
/// evidence/r-q44-ddl-alter-types/alt-*, evidence/r-q49-dt2-draftprops/ddl-default-alter-*).
/// </summary>
public sealed record AlterModifyColumnRequest(
    string Table,
    string ColumnName,
    AlterColumnKind Kind,
    SchemaRoute Route,
    NewFieldType? TargetType = null,
    int TargetSize = 0,
    string? DefaultValue = null,
    int? CounterSeed = null,
    int? CounterIncrement = null);

/// <summary>
/// A typed SQL/ADO <c>ALTER TABLE ... DROP COLUMN ...</c> request (W-07 / R-CAT-1;
/// evidence/r-q44-ddl-alter-types/dropcol-*).
/// </summary>
public sealed record AlterDropColumnRequest(string Table, string ColumnName, SchemaRoute Route);

/// <summary>
/// A typed DAO <c>TableDef.Fields(col).Name = newName</c> request (W-07 / R-CAT-1, R-PRESERVE-1;
/// <c>evidence/r-q55-cat-pct/rename-col-idx-rel-bytes</c>, <c>rename-col-val-bytes</c>).
/// </summary>
public sealed record RenameColumnRequest(string Table, string ColumnName, string NewName, SchemaRoute Route);

/// <summary>
/// A typed DAO <c>TableDefs(table).Name = newName</c> request (W-07 / R-CAT-1, R-PRESERVE-1;
/// <c>evidence/r-q55-cat-pct/rename-table-qd-rel-bytes</c>, <c>r-q49/held-tabledefs-dao-mutations-*</c>).
/// </summary>
public sealed record RenameTableRequest(string Table, string NewName, SchemaRoute Route);

/// <summary>
/// A typed DAO <c>QueryDef.Name</c> rename request on an ACCDB database
/// (R-CAT-1 / W-07; <c>evidence/r-q56-dao-ddl-props/rename-qd-bytes-accdb</c>).
/// </summary>
public sealed record RenameQueryDefRequest(string Query, string NewName, SchemaRoute Route);

/// <summary>
/// A typed attached DAO <c>_Index.Name = newName</c> request on an ACCDB database (W-07 / R-CAT-1, R-PRESERVE-1;
/// <c>evidence/r-q57-ready-gate/rename-index-and-tdef-attrs-accdb</c>).
/// </summary>
public sealed record RenameIndexRequest(string Table, string IndexName, string NewName, SchemaRoute Route);

/// <summary>
/// A typed attached DAO <c>_TableDef.Attributes = value</c> request on an ACCDB database (W-07 / R-CAT-1;
/// <c>evidence/r-q57-ready-gate/rename-index-and-tdef-attrs-accdb</c>).
/// </summary>
public sealed record SetTableAttributesRequest(string Table, int Attributes, SchemaRoute Route);

/// <summary>
/// A typed SQL <c>DROP INDEX ix ON table</c> or <c>ALTER TABLE table DROP CONSTRAINT pk_or_uq</c> request
/// (W-07 / R-CAT-1; evidence/r-q44-ddl-alter-types/dropcon-drop-index-*, dropcon-pk-*, dropcon-uq-*).
/// </summary>
public sealed record DropIndexRequest(string Table, string IndexName, SchemaRoute Route);

/// <summary>
/// A typed ADO <c>ALTER TABLE table DROP CONSTRAINT ck</c> request for a CHECK constraint
/// (W-07 / R-CAT-1; evidence/r-q44-ddl-alter-types/dropcon-check-*).
/// </summary>
public sealed record DropCheckConstraintRequest(string Table, string ConstraintName, SchemaRoute Route);

/// <summary>A field-level validation property written by DAO <c>Field.ValidationRule</c>, <c>Field.ValidationText</c>, or <c>Field.AllowZeroLength</c> puts (W-08; evidence/r-q37-valrule-put, evidence/r-q42-field-rule-and).</summary>
public enum FieldValidationProperty : byte
{
    ValidationRule,
    ValidationText,
    AllowZeroLength,
}

/// <summary>A field-level metadata property written by attached DAO <c>Field3.Required</c> or <c>Field3.DefaultValue</c> puts (W-07, W-08 / R-CAT-1; <c>evidence/r-q56-dao-ddl-props/field-default-required-put-accdb</c>).</summary>
public enum FieldMetadataProperty : byte
{
    Required,
    DefaultValue,
    AppendOnly,
    Expression,
}

/// <summary>A refusal of a schema request: the DAO error ACE gives (a number), or a change this slice does not write (<see cref="NotWritten"/>).</summary>
public readonly record struct SchemaRefusal(int? Error, string? NotWritten, string? Message = null);

/// <summary>
/// A schema request's outcome: refused before any change (or after a recorded rollback commit), or accepted by the
/// Workspace (and published, outside a level, or named why not), with the file's extent in pages its allocations reach
/// and whether any commit was published (<see cref="PublishedAny"/>).
/// </summary>
public readonly record struct SchemaOutcome(SchemaRefusal? Refused, AcceptOutcome Accepted, ulong ExtentPages, bool PublishedAny = false)
{
    public bool Succeeded => Refused is null && Accepted.Accepted && Accepted.Error is null && Accepted.Open == MutationOpen.None;
}

/// <summary>
/// The physical side of the catalog mutation service (W-07/native-metadata-write; II-06, II-11 §28; II-16 §§14–23):
/// it lowers a typed schema request to page edits on one file participant of the Workspace's coordinator, so the change
/// is transactional and published like any other (R-TXN-1 TXN-DDL; <see cref="TransactionCoordinator.AcceptSchemaChange"/>).
/// New pages come from the one <see cref="PageAllocator"/>, the catalog rows go in and out through the one row compiler
/// (<see cref="SameWidthWriter"/>), and the TableDef through the one <see cref="TableDefEncoder"/>. Every byte rule cites
/// the record it was read from (evidence/r-q11-ddl-closure, evidence/r-q21-ddl-types, evidence/r-q26-column-order,
/// evidence/r-q28-schema-write-open); what no record decides is refused by name.
/// </summary>
public sealed partial class SchemaWriter
{
    /// <summary>A user table's TableDef type byte (evidence/r-q11-ddl-closure: <c>4E</c> at page 42 offset 40).</summary>
    public const byte UserTableType = 0x4E;

    /// <summary>
    /// The first byte ACE leaves on the TableDef page of a dropped table, in place of the kind 02; nothing else of the
    /// page changes (evidence/r-q11-ddl-closure/create-then-drop, page 42 offset 0). Its meaning is not established.
    /// </summary>
    public const byte DroppedTableDefKind = 0x08;

    /// <summary>A table's MSysObjects Type (1) and its Flags on both routes (0; r-q11 create-one-long and append-dao).</summary>
    private const short TableObjectType = 1;
    private const short OdbcTableObjectType = 4;
    private const int NewTableFlags = 0;

    /// <summary>
    /// Relationship object metadata (evidence/r-q34-ddl-sweep/fk-*, alt-fk-*): MSysObjects Type 8 under the
    /// Relationships container (0x0F000003) with Flags 0; MSysRelationships.grbit 0 (plain) or 0x00001000
    /// (ON DELETE CASCADE on ADO); parent logical index ".rB" (RelatedTableType 0x01) and child FK logical index
    /// (RelatedTableType 0x02), logical index bytes [21..23) = 0x00/0x00 (plain) or 0x00/0x01 (ON DELETE CASCADE).
    /// </summary>
    private const short RelationshipObjectType = 8;
    private const int RelationshipsContainerId = 0x0F000003;
    private const int UniqueRelationGrbit = 0x00000001;
    private const int DontEnforceRelationGrbit = 0x00000002;
    private const int UpdateCascadeGrbit = 0x00000100;
    private const int DeleteCascadeGrbit = 0x00001000;
    private const byte ParentRelatedTableType = 0x01;
    private const byte ChildRelatedTableType = 0x02;
    private const byte ForeignKeyUpdateActionNone = 0x00;
    private const byte ForeignKeyUpdateActionCascade = 0x01;
    private const byte ForeignKeyDeleteActionNone = 0x00;
    private const byte ForeignKeyDeleteActionCascade = 0x01;
    private static string ParentRelationshipIndexName(uint logicalId) => $".r{(char)('A' + logicalId)}";

    /// <summary>
    /// The flags of the column blocks ACE writes: fixed 03, variable 02, AutoNumber (COUNTER/AUTOINCREMENT) 07
    /// (0x03 | 0x04; r-q11 create-two-columns, r-q21-ddl-types col-counter*).
    /// </summary>
    private const byte FixedColumnFlags = 0x03;
    private const byte VariableColumnFlags = 0x02;
    private const byte AutoNumberColumnFlags = 0x07;

    /// <summary>
    /// The physical index flags ACE writes on an empty table (r-q11 create-primary-key and create-then-index;
    /// r-q21-ddl-types ix-unique, ix-with-primary, ix-unique-with-primary, ix-disallow-null, ix-ignore-null,
    /// ix-unique-disallow-null, ix-unique-ignore-null): base 0x80 with bit 0x01 UNIQUE, bit 0x02 IGNORE NULL,
    /// bit 0x08 DISALLOW NULL; WITH PRIMARY writes 0x89 (with or without UNIQUE) and logical IndexType 1.
    /// </summary>
    private const byte PlainIndexFlags = 0x80;
    private const byte UniqueIndexFlag = 0x01;
    private const byte IgnoreNullIndexFlag = 0x02;
    private const byte DisallowNullIndexFlag = 0x08;
    private const byte PrimaryKeyIndexFlags = PlainIndexFlags | UniqueIndexFlag | DisallowNullIndexFlag; // 0x89

    /// <summary>Index column slot flags: 0x01 ascending, 0x00 descending (r-q11 create-primary-key, r-q21 ix-desc, ix-two-col-mixed-desc).</summary>
    private const byte AscendingColumnFlags = 0x01;
    private const byte DescendingColumnFlags = 0x00;

    /// <summary>Maximum 69-byte inline usage maps that fit on one 4096-byte map page (57 * 71 = 4047 &lt;= 4082).</summary>
    private const int MaxSinglePageMaps = 57;

    /// <summary>
    /// Remaining-free-space band matching <see cref="SameWidthWriter"/> / <c>RowWriter</c> (R-FMT-2 "LV form selection
    /// and Map ownership" Open): &lt;= 178 leaves the LV free map, &gt;= 264 stays, and 179..263 is undecided and refused.
    /// </summary>
    private const int LvalFreeMapLeavesAtOrBelow = 178;
    private const int LvalFreeMapStaysAtOrAbove = 264;

    /// <summary>Exclusive upper page bound for inline usage maps anchored at page 0 (64 bitmap bytes * 8 bits = 512 pages).</summary>
    private const uint InlineMapPageLimit = 512;

    /// <summary>
    /// DAO field properties written to <c>MSysObjects.LvProp</c> on <c>TableDefs.Append</c> and attached
    /// <c>Fields.Append</c> (evidence/r-q11-ddl-closure/append-dao, evidence/r-q46-dao-ddl-multi/cf-*):
    /// <c>AllowZeroLength</c> (Text and Memo only, written FIRST) and <c>Required</c> (all non-Counter fields, written
    /// SECOND for Text/Memo). DAO encodes Boolean True as <c>0xFF</c> and False as <c>0x00</c>
    /// (evidence/r-q46-dao-ddl-multi/cf-attached-scalar-* page 46).
    /// </summary>
    private static readonly StoredProperty DaoFieldRequired = new("Required", 0x01, NativeTypes.Boolean, [0x00]);
    private static readonly StoredProperty DaoFieldRequiredTrue = new("Required", 0x01, NativeTypes.Boolean, [0xFF]);
    private static readonly StoredProperty DaoFieldAllowZeroLengthFalse = new("AllowZeroLength", 0x01, NativeTypes.Boolean, [0x00]);
    private static readonly StoredProperty DaoFieldAllowZeroLengthTrue = new("AllowZeroLength", 0x01, NativeTypes.Boolean, [0xFF]);

    /// <summary>
    /// The one property a SQL/ADO <c>NOT NULL</c> column stores: <c>Required</c> True, with the DDL flag 01, in the
    /// column's map (evidence/r-q15-ddl-open/lv-sql-notnull-*, evidence/r-q34-ddl-sweep/nn-*).
    /// </summary>
    private static readonly StoredProperty SqlFieldRequired = new("Required", 0x01, NativeTypes.Boolean, [0x01]);

    /// <summary>
    /// Encode a column's <c>DefaultValue</c> property for <c>MSysObjects.LvProp</c>
    /// (evidence/r-q49-dt2-draftprops/ddl-default-*): Flags <c>0x01</c>, native type Memo (<c>0x0C</c>), verbatim
    /// UTF-16LE expression text with no trailing NUL and no <c>FF FE</c> prefix.
    /// </summary>
    private static StoredProperty DefaultValueProperty(string defaultText) =>
        new("DefaultValue", 0x01, NativeTypes.Memo, System.Text.Encoding.Unicode.GetBytes(defaultText));

    /// <summary>
    /// Generate ACE's unnamed <c>PRIMARY KEY</c> logical index name (<c>Index_&lt;8HEX&gt;_&lt;4HEX&gt;_&lt;4HEX&gt;</c>;
    /// <c>evidence/r-q55-cat-pct/ddl-unnamed-pk-accdb</c>).
    /// </summary>
    public static string GenerateUnnamedPrimaryKeyIndexName()
    {
        string hex = Guid.NewGuid().ToString("N").ToUpperInvariant();
        return $"Index_{hex[..8]}_{hex[8..12]}_{hex[12..16]}";
    }

    /// <summary>
    /// Classify an ADO SQL DDL column <c>DEFAULT</c> expression against its target column type
    /// (W-07 / R-CAT-1; <c>evidence/r-q49-dt2-draftprops/ddl-default-create-ado-*</c>,
    /// <c>ddl-default-alter-ado-*</c>, <c>ddl-default-eval-edge-ado-*</c>).
    /// </summary>
    public static DefaultValueCheckKind ClassifyDefaultValue(
        NewFieldType type,
        string defaultText,
        out string? unrecognizedFieldName,
        out string? undecidedReason,
        bool isJet4Mdb = false)
    {
        unrecognizedFieldName = null;
        undecidedReason = null;
        if (string.IsNullOrWhiteSpace(defaultText) || defaultText.Contains('\0'))
        {
            undecidedReason = $"DEFAULT expression '{defaultText}' is empty or contains NUL";
            return DefaultValueCheckKind.Undecided;
        }
        string trimmed = defaultText.Trim();
        if (string.Equals(trimmed, "Null", StringComparison.OrdinalIgnoreCase))
        {
            if (type == NewFieldType.Long)
            {
                return DefaultValueCheckKind.Valid;
            }
            undecidedReason = $"DEFAULT Null on {type} column is not recorded (only Long is recorded: evidence/r-q49-dt2-draftprops/ddl-default-eval-edge-ado-* TE_Null)";
            return DefaultValueCheckKind.Undecided;
        }
        if (string.Equals(trimmed, "Date()", StringComparison.OrdinalIgnoreCase))
        {
            if (type == NewFieldType.DateTime)
            {
                return DefaultValueCheckKind.Valid;
            }
            undecidedReason = $"DEFAULT Date() on {type} column is not recorded (only DateTime is recorded: evidence/r-q49-dt2-draftprops/ddl-default-create-ado-* T4)";
            return DefaultValueCheckKind.Undecided;
        }
        if (string.Equals(trimmed, "GenGUID()", StringComparison.OrdinalIgnoreCase))
        {
            if (type == NewFieldType.Guid && !isJet4Mdb)
            {
                return DefaultValueCheckKind.Valid;
            }
            undecidedReason = $"DEFAULT GenGUID() on {(isJet4Mdb ? "Jet 4 MDB " : "")}{type} column is not recorded (only ACCDB Guid is recorded: evidence/r-q58-ready-gate/ddl-ado-guid-default-genguid-accdb)";
            return DefaultValueCheckKind.Undecided;
        }
        if (string.Equals(trimmed, "True", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "False", StringComparison.OrdinalIgnoreCase))
        {
            if (type == NewFieldType.YesNo)
            {
                return DefaultValueCheckKind.Valid;
            }
            undecidedReason = $"boolean DEFAULT {trimmed} on {type} column is not recorded (only YesNo is recorded: evidence/r-q49-dt2-draftprops/ddl-default-create-ado-* T4)";
            return DefaultValueCheckKind.Undecided;
        }
        bool isSingleQuoted = trimmed.Length >= 2 && trimmed[0] == '\'' && trimmed[^1] == '\'';
        bool isDoubleQuoted = trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"';
        if (isSingleQuoted || isDoubleQuoted)
        {
            // evidence/r-q65-ready-gate/schemawriter-mdb-props-and-validation-accdb-mdb (4b4dd3ec69.a1 call 147 BadDef3):
            // quoted string DEFAULT is valid on both Text and Memo columns.
            if (type is NewFieldType.Text or NewFieldType.Memo)
            {
                return DefaultValueCheckKind.Valid;
            }
            if (type == NewFieldType.Long)
            {
                // evidence/r-q49-dt2-draftprops/ddl-default-eval-edge-ado-accdb, ddl-default-eval-edge-ado-mdb TE_BadType:
                // A LONG DEFAULT 'abc' fails ACE 3000 ("Type mismatch") when the string is not numeric.
                string inner = trimmed[1..^1];
                if (!int.TryParse(inner, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out _))
                {
                    return DefaultValueCheckKind.TypeMismatch;
                }
            }
            undecidedReason = $"string DEFAULT {trimmed} on {type} column is not recorded";
            return DefaultValueCheckKind.Undecided;
        }
        if (trimmed.Length >= 3 && trimmed[0] == '#' && trimmed[^1] == '#')
        {
            if (type == NewFieldType.DateTime)
            {
                string inner = trimmed[1..^1];
                if (DateTime.TryParseExact(inner, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _))
                {
                    return DefaultValueCheckKind.Valid;
                }
            }
            undecidedReason = $"date literal DEFAULT {trimmed} on {type} column is not recorded";
            return DefaultValueCheckKind.Undecided;
        }
        if (int.TryParse(trimmed, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out _))
        {
            if (type == NewFieldType.Long)
            {
                return DefaultValueCheckKind.Valid;
            }
            undecidedReason = $"integer DEFAULT {trimmed} on {type} column is not recorded (only Long is recorded: evidence/r-q49-dt2-draftprops/ddl-default-*)";
            return DefaultValueCheckKind.Undecided;
        }
        if (double.TryParse(trimmed, System.Globalization.NumberStyles.AllowLeadingSign | System.Globalization.NumberStyles.AllowDecimalPoint, System.Globalization.CultureInfo.InvariantCulture, out double dval)
            && double.IsFinite(dval) && trimmed.Contains('.'))
        {
            if (type == NewFieldType.Double)
            {
                return DefaultValueCheckKind.Valid;
            }
            undecidedReason = $"floating-point DEFAULT {trimmed} on {type} column is not recorded (only Double is recorded: evidence/r-q49-dt2-draftprops/ddl-default-create-ado-* T4)";
            return DefaultValueCheckKind.Undecided;
        }
        if (trimmed.Length >= 3 && trimmed[0] == '[' && trimmed[^1] == ']' && !trimmed[1..^1].Contains('['))
        {
            string innerName = trimmed[1..^1];
            if (type == NewFieldType.Long && innerName.Length > 0)
            {
                // evidence/r-q49-dt2-draftprops/ddl-default-eval-edge-ado-accdb, ddl-default-eval-edge-ado-mdb TE_BadCol:
                // A LONG DEFAULT [ID] fails ACE 3355.
                unrecognizedFieldName = innerName;
                return DefaultValueCheckKind.UnrecognizedField;
            }
        }
        undecidedReason = $"DEFAULT expression '{trimmed}' on {type} column is not recorded (evidence/r-q49-dt2-draftprops/ddl-default-*)";
        return DefaultValueCheckKind.Undecided;
    }

    /// <summary>
    /// ACCDB extended-type feature version metadata written to page 0 offset 20 and <c>MSysObjects.LvProp</c>
    /// (<c>FCMinReadVer</c>, <c>FCMinWriteVer</c>, <c>FCMinDesignVer</c> with flag <c>0x00</c>, type Text <c>0x0A</c>;
    /// evidence/r-q44-ddl-alter-types/ext-*, evidence/r-q36-publication-bytes/create-nullfix-ext-accdb).
    /// </summary>
    private const byte Ace2010VersionCode = 3;
    private const byte Ace2016VersionCode = 5;
    private const byte Ace2019VersionCode = 6;
    private const byte CalculatedColumnExtendedFlags = 0xC0;
    private const uint DateTime2TypeInfo = 0x00000009u;
    private const string CalculatedMinVersion = "14.0.0000.0000";
    private const string BigIntMinVersion = "16.0.7124.1000";
    private const string DateTime2MinVersion = "16.0.12600.10000";
    private static readonly string[] FeatureMinVersionNames = ["FCMinReadVer", "FCMinWriteVer", "FCMinDesignVer"];

    private static StoredProperty FeatureVersionProperty(string name, string version) =>
        new(name, 0x00, NativeTypes.Text, System.Text.Encoding.Unicode.GetBytes(version));

    /// <summary>A saved query's MSysObjects Type (5) and its two-step default LvProp blobs (evidence/r-q39-querydef-bytes).</summary>
    private const short QueryObjectType = 5;
    private static readonly StoredProperty QueryOdbcTimeout = new("ODBCTimeout", 0x01, NativeTypes.Integer, [0x3C, 0x00]);
    private static readonly StoredProperty QueryMaxRecords = new("MaxRecords", 0x01, NativeTypes.Long, [0x00, 0x00, 0x00, 0x00]);
    private static readonly byte[] InitialQueryLvProp = PropertyBlob.Encode([new PropertyMap(PropertySectionKind.ObjectValues, "", [QueryOdbcTimeout])]);
    private static readonly PropertyMap[] FinalQueryLvPropMaps = [new PropertyMap(PropertySectionKind.ObjectValues, "", [QueryOdbcTimeout, QueryMaxRecords])];

    private readonly PageCache _cache;
    private readonly FormatDescriptor _d;
    private readonly CatalogSnapshot _catalog;
    private readonly ulong _pageCount;
    private readonly TextSortOrder _sortOrder;
    private readonly PrivateOverlay? _overlay;
    private MutationSemantics? _objectSemantics;

    public SchemaWriter(PageCache cache, FormatDescriptor d, CatalogSnapshot catalog, ulong pageCount, TextSortOrder sortOrder, PrivateOverlay? overlay = null)
    {
        _cache = cache;
        _d = d;
        _catalog = catalog;
        _pageCount = pageCount;
        _sortOrder = sortOrder;
        _overlay = overlay;
    }

    private PageSource Source => new(_cache, _overlay);

    private PrivateOverlay? EffectiveOverlay(TransactionCoordinator workspace) => _overlay ?? workspace.OverlayOf(_cache);

    private ulong EffectiveExtent(PrivateOverlay? overlay) => PageAllocator.ExtentOf(_cache, _pageCount, overlay);

    /// <summary>
    /// The object-name rule of R-CAT-1 CAT-B as recorded for tables (evidence/r-cat-1/names, r-dao-1-err-1/err-invalid-names
    /// and draft-tabledef-field): an empty name, a leading space, and <c>. ! [ ]</c> or a backquote anywhere are 3125; a
    /// trailing space is kept. Table names compare after composition (FormC) and without case: precomposed and
    /// decomposed <c>Té</c>, and <c>Té</c>/<c>TÉ</c>, are one name; <c>Tä</c> and <c>Té</c> are two (r-cat-1/names).
    /// Field names follow <see cref="FieldNameClashOf"/>.
    /// </summary>
    public static bool IsValidName(string name)
    {
        if (name.Length == 0 || name[0] == ' ')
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

    /// <summary>
    /// NFC-normalizes <paramref name="value"/> safely without throwing <see cref="ArgumentException"/> on unpaired
    /// UTF-16 surrogates (returns the raw string unchanged when unpaired surrogates are present).
    /// </summary>
    public static string SafeNormalizeFormC(string value)
    {
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                {
                    i++;
                    continue;
                }
                return value;
            }
            if (char.IsLowSurrogate(c))
            {
                return value;
            }
        }
        return value.Normalize(System.Text.NormalizationForm.FormC);
    }

    /// <summary>
    /// True when two TablesContainer object names collide under ACE's naming rule: trailing ASCII spaces stripped,
    /// Unicode FormC composed (safely guarding lone surrogates), case-insensitive
    /// (r-cat-1/names, r-fix-expr-sql/querydef-name-space-then-plain).
    /// </summary>
    public static bool TablesContainerNamesEqual(string left, string right) =>
        string.Equals(
            SafeNormalizeFormC(left.TrimEnd(' ')),
            SafeNormalizeFormC(right.TrimEnd(' ')),
            StringComparison.OrdinalIgnoreCase);

    /// <summary>OLE Automation DATE bits of a local clock reading, as MSysObjects stores DateCreate and DateUpdate.</summary>
    public static ulong DateBits(DateTime local) => BitConverter.DoubleToUInt64Bits(local.ToOADate());

    /// <summary>
    /// Check a CREATE TABLE request against what ACE refuses (3125, 3010, 3380, 3191: R-CAT-1 CAT-B) and what this slice
    /// writes; null when it can be compiled.
    /// </summary>
    public SchemaRefusal? Check(CreateTableRequest request, bool exclusiveSession = false) => CheckCore(request, out _, exclusiveSession);

    private enum DaoDraftFailStage : byte
    {
        None,
        BeforeFieldAdded,
        DuringFieldProperty,
        DuringTableProperty,
    }

    private readonly record struct DaoDraftErrorInfo(
        int Error,
        string? Message,
        int FailingFieldIndex,
        DaoDraftFailStage Stage);

    private SchemaRefusal? CheckCore(
        CreateTableRequest request,
        out PreparedForeignKey? preparedFk,
        bool exclusiveSession = false,
        IReadOnlyList<uint>? sessionReserved = null,
        bool allowExclusiveMultiFieldRollbackPrefix = false) =>
        CheckCore(request, out preparedFk, out _, exclusiveSession, sessionReserved, allowExclusiveMultiFieldRollbackPrefix);

    private SchemaRefusal? CheckCore(
        CreateTableRequest request,
        out PreparedForeignKey? preparedFk,
        out DaoDraftErrorInfo draftError,
        bool exclusiveSession = false,
        IReadOnlyList<uint>? sessionReserved = null,
        bool allowExclusiveMultiFieldRollbackPrefix = false)
    {
        preparedFk = null;
        draftError = default;
        if (FileRefusal(allowJet4Mdb: true, out bool isJet4Mdb) is { } file)
        {
            return file;
        }
        if (!IsValidName(request.Name))
        {
            return new SchemaRefusal(3125, null);
        }
        if (FindTablesContainerEntry(request.Name) is not null)
        {
            return new SchemaRefusal(3010, null);
        }
        if (request.Fields.Count == 0)
        {
            return new SchemaRefusal(null, "a table without fields (ACE's refusal through SQL is not recorded)");
        }
        bool isExcl1Long = request.Fields.Count == 1 && request.Fields[0].Type == NewFieldType.Long;
        bool isExclCounterText = !isJet4Mdb
            && request.Fields.Count == 2
            && request.Fields[0].Type == NewFieldType.Counter
            && request.Fields[1].Type == NewFieldType.Text;
        // evidence/r-q64-ready-gate/schema-accept-publication-and-legacy-pages-accdb-mdb (897d2eb44b.a1 calls 63-86 TP)
        // and r-q65-ready-gate/percent-position-small-and-outer-rollback-accdb (6f38ad30ea.a1 calls 308-332 MDef):
        // exclusive ACCDB TableDefs.Append starting with Counter or Long plus non-indexed Text/Long/Memo/DateTime columns
        // and draft field properties.
        bool isExclCounterScalarProps = !isJet4Mdb
            && request.Fields.Count >= 2
            && request.Fields[0].Type is NewFieldType.Counter or NewFieldType.Long
            && request.AllIndexes.Count == 0
            && request.ForeignKey is null
            && request.CheckConstraint is null
            && request.Fields.Skip(1).All(f =>
                f.Expression is null
                && !f.AutoIncr
                && (request.Fields[0].Type == NewFieldType.Counter
                    ? f.Type is NewFieldType.Text or NewFieldType.Long or NewFieldType.Memo or NewFieldType.DateTime
                        or NewFieldType.Byte or NewFieldType.Short or NewFieldType.Single or NewFieldType.Double
                        or NewFieldType.Currency or NewFieldType.YesNo or NewFieldType.Decimal
                    : f.Type is NewFieldType.Memo or NewFieldType.DateTime or NewFieldType.Text));
        bool isExclGuidAutoIncr = !isJet4Mdb
            && request.Fields.Count == 2
            && request.Fields[0].Type == NewFieldType.Long
            && request.Fields[1] is { Type: NewFieldType.Guid, AutoIncr: true };
        bool isExclCalculated = !isJet4Mdb
            && request.Fields.Any(f => f.Expression is not null);
        // evidence/r-q75-lab-ready-gate/excl-ddl-alter-column-and-drop-counter-accdb (3b32fa1655.a1 calls 5-55):
        // exclusive ACCDB TableDefs.Append with Long + Long/Text scalar columns and a draft PrimaryKey index.
        bool isExclLongWithDraftPk = !isJet4Mdb
            && request.Fields.Count >= 2
            && request.Fields[0].Type == NewFieldType.Long
            && request.ForeignKey is null
            && request.CheckConstraint is null
            && request.AllIndexes.Count == 1
            && request.AllIndexes[0] is { PrimaryKey: true, Unique: true }
            && request.Fields.Skip(1).All(f =>
                f.Expression is null
                && !f.AutoIncr
                && f.Type is NewFieldType.Text or NewFieldType.Long or NewFieldType.Memo or NewFieldType.DateTime);
        if (exclusiveSession && request.Route == SchemaRoute.Dao && !isExcl1Long && !isExclCounterText && !isExclCounterScalarProps && !isExclGuidAutoIncr && !isExclCalculated && !isExclLongWithDraftPk && !allowExclusiveMultiFieldRollbackPrefix)
        {
            return new SchemaRefusal(null, $"DAO TableDefs.Append with {request.Fields.Count} field(s) (first {request.Fields[0].Type}) in an exclusive session is not recorded (evidence/r-q41-create-session-counter/ddl-tabledefs-append-* records 1 Long field; r-q57-ready-gate/tdef-append-excl-counter-accdb records ACCDB Counter + Text; r-q61 records ACCDB calculated and GUID AutoIncr 3001)");
        }
        for (int i = 1; i < request.Fields.Count; i++)
        {
            string name = request.Fields[i].Name;
            switch (FieldNameClashOf(request.Fields.Take(i).Select(f => f.Name), name, _sortOrder, out string? undecided))
            {
                case FieldNameClash.Duplicate when request.IsMakeTable && request.Route == SchemaRoute.Sql:
                    // r-q52-ddl-make-domain/maketable-errors-dao-accdb, maketable-errors-dao-mdb call 22 (SELECT ID, Qty AS ID INTO MT_DupCol):
                    // fails 3191 after incrementing MSysObjects/MSysACEs UniqueEntryCount and writing 2 commits on page 0.
                    return new SchemaRefusal(3191, null);
                case FieldNameClash.Duplicate when request.Route is SchemaRoute.Sql or SchemaRoute.Ado:
                    // SQL CREATE TABLE (r-def-expr-sql/ddl-column-clauses Cc20/Cc21; r-q28-schema-write-open/pair-sql-*)
                    // and ADO CREATE TABLE (r-q28-schema-write-open/pair-ado-*) fail 3380 after incrementing
                    // MSysObjects/MSysACEs UniqueEntryCount and writing 2 commits on page 0.
                    return new SchemaRefusal(3380, null);
                case FieldNameClash.Duplicate:
                    // Draft TableDefs.Append (r-q28-schema-write-open/pair-dao-a-a, pair-dao-Aa-aA, pair-dao-fe-FE,
                    // pair-dao-nfc-nfd, pair-dao-ae-lig, pair-dao-sz-ss): fails 3191 from DAO.TableDef after writing
                    // and dropping the first field (only 2-Long-field duplicates whose first field's LvProp stays
                    // inline <= 64 bytes are recorded).
                    return DaoDuplicateRefusal(request, i);
                case FieldNameClash.Undecided:
                    return new SchemaRefusal(null, undecided);
            }
        }
        if (request.IsAdox && (isJet4Mdb || request.Route != SchemaRoute.Ado || request.IsMakeTable || request.AllIndexes.Count > 0 || request.ForeignKey is not null || request.CheckConstraint is not null || exclusiveSession))
        {
            return new SchemaRefusal(null, $"ADOX CreateTable {request.Name} (mdb={isJet4Mdb}, route={request.Route}, makeTable={request.IsMakeTable}, idx={request.AllIndexes.Count}, fk={request.ForeignKey is not null}, chk={request.CheckConstraint is not null}, excl={exclusiveSession}) is recorded only for plain shared ACCDB tables without draft constraints (r-q68-ready-gate/adox-autogenerate-and-ado-ddl-guid-accdb)");
        }
        if (request.ValidationRule is not null || request.ValidationText is not null)
        {
            if (request.Route != SchemaRoute.Dao || exclusiveSession || request.AllIndexes.Count > 0 || request.ForeignKey is not null
                || request.Fields.Any(static f => f.Expression is not null)
                || request.ValidationRule is null || request.ValidationRule.Length == 0 || request.ValidationRule.Contains('\0')
                || (request.ValidationText is not null && (request.ValidationText.Length == 0 || request.ValidationText.Contains('\0'))))
            {
                return new SchemaRefusal(null, $"CREATE TABLE / draft TableDefs.Append table-level ValidationRule/ValidationText is recorded only for shared ACCDB/MDB DAO non-indexed non-calculated tables with non-empty ValidationRule (r-q49-dt2-draftprops/draft-field-valrule-*, draft-props-full-*, draft-props-errors-*)");
            }
        }
        bool anyOrdPos = request.Fields.Any(static f => f.OrdinalPosition is not null);
        if (anyOrdPos)
        {
            if (request.Route != SchemaRoute.Dao || exclusiveSession || request.IsMakeTable || request.AllIndexes.Count > 0 || request.ForeignKey is not null
                || request.Fields.Any(static f => f.Expression is not null))
            {
                return new SchemaRefusal(null, "explicit Field.OrdinalPosition on CREATE TABLE is recorded only for shared ACCDB/MDB DAO non-indexed non-calculated TableDefs.Append (r-q49-dt2-draftprops/draft-field-attrs-ordpos-*)");
            }
            int unsetCount = 0;
            bool seenUnset = false;
            short maxExplicit = -1;
            foreach (NewField fOrd in request.Fields)
            {
                if (fOrd.OrdinalPosition is { } pos)
                {
                    if (pos < 0)
                    {
                        return new SchemaRefusal(null, $"explicit Field.OrdinalPosition={pos} on '{fOrd.Name}' must be non-negative");
                    }
                    if (seenUnset)
                    {
                        return new SchemaRefusal(null, $"explicit Field.OrdinalPosition on '{fOrd.Name}' after an unset field is not recorded (r-q49-dt2-draftprops/draft-field-attrs-ordpos-* records all-explicit or trailing single unset)");
                    }
                    if (pos > maxExplicit)
                    {
                        maxExplicit = pos;
                    }
                }
                else
                {
                    seenUnset = true;
                    unsetCount++;
                }
            }
            if (unsetCount > 1 || (unsetCount == 1 && maxExplicit >= short.MaxValue))
            {
                return new SchemaRefusal(null, $"partial Field.OrdinalPosition with {unsetCount} unset field(s) (maxExplicit={maxExplicit}) is not recorded (r-q49-dt2-draftprops/draft-field-attrs-ordpos-* records TOrdSame: explicit prefix + 1 trailing unset -> max+1)");
            }
        }
        bool canRecordDaoDraftErrorRollback = request.Route == SchemaRoute.Dao
            && !exclusiveSession
            && request.AllIndexes.Count == 0
            && request.ForeignKey is null
            && !anyOrdPos
            && request.Fields.All(static x => x.Expression is null);
        int counterCount = 0;
        int lvalCount = 0;
        int firstLvalIdx = -1;
        int fixedBytes = 0;
        int bigIntCount = 0;
        int dateTime2Count = 0;
        bool sawDateTime2BeforeBigInt = false;
        bool hasDefault = false;
        bool hasCalculated = false;
        List<NewField> requiredFields = [];
        for (int i = 0; i < request.Fields.Count; i++)
        {
            NewField f = request.Fields[i];
            if (f.Expression is not null)
            {
                if (isJet4Mdb)
                {
                    return new SchemaRefusal(null, $"calculated column {f.Name} in a Jet 4 MDB is not supported");
                }
                if (request.Route != SchemaRoute.Dao)
                {
                    return new SchemaRefusal(null, $"calculated column {f.Name} on {request.Route} route is not recorded (recorded for ACCDB DAO TableDefs.Append in r-q59 and exclusive r-q61)");
                }
                if (f.Type is not (NewFieldType.YesNo or NewFieldType.Byte or NewFieldType.Short or NewFieldType.Long
                    or NewFieldType.Currency or NewFieldType.Single or NewFieldType.Double or NewFieldType.DateTime
                    or NewFieldType.Text or NewFieldType.Memo or NewFieldType.Decimal))
                {
                    return new SchemaRefusal(null, $"calculated column {f.Name} of type {f.Type} is not recorded");
                }
                if (f.Required || f.AllowZeroLength || f.DefaultValue is not null || f.ValidationRule is not null
                    || f.ValidationText is not null || f.UnicodeCompression || f.AutoIncr || f.VariableLayout)
                {
                    return new SchemaRefusal(null, $"calculated column {f.Name} combining Expression with Required/AllowZeroLength/DefaultValue/ValidationRule/UnicodeCompression/AutoIncr/VariableLayout is not recorded");
                }
                hasCalculated = true;
            }
            if (request.Route == SchemaRoute.Dao)
            {
                if (f.Type == NewFieldType.Binary
                    || (f.Type == NewFieldType.Decimal && f.Expression is null && (f.Precision != 38 || f.Scale != 0)))
                {
                    return new SchemaRefusal(null, $"DAO-appended draft {f.Type} field {f.Name}: not recorded on draft TableDefs.Append (evidence/r-q46-dao-ddl-multi/cf-* records the 13 non-Decimal types, r-q47/bi-dao-createfield-addnew-accdb records draft BigInt, r-q49/dt2-dao-createfield-addnew-accdb records draft DateTime2, r-q53-conv-abspos-subq-loc/dao-draft-decimal-* records draft Decimal(38,0))");
                }
                if (f.Type == NewFieldType.Counter && (f.Seed is not null || f.Increment is not null))
                {
                    return new SchemaRefusal(null, $"DAO-appended Counter field {f.Name} with explicit Seed/Increment is not recorded (evidence/r-q46-dao-ddl-multi/cf-autoincr-* records default AutoNumber=0, Increment=1)");
                }
            }
            if (f.AutoIncr && f.Type != NewFieldType.Guid)
            {
                if (canRecordDaoDraftErrorRollback && f.Type == NewFieldType.Text && request.Fields.Take(i).All(static p => p.Type == NewFieldType.Counter))
                {
                    // evidence/r-q49-dt2-draftprops/draft-props-errors-accdb (p44-45) & -mdb (p21-22) call 144 (E_AutoText):
                    // AutoIncr (Attributes=16) on a Text field fails DAO 3001 ("Invalid argument.", DAO.TableDef) after
                    // allocating and freeing a 0-column TableDef (DefinitionLength=0x0FF8) and map page.
                    draftError = new DaoDraftErrorInfo(3001, null, i, DaoDraftFailStage.BeforeFieldAdded);
                    return new SchemaRefusal(3001, null);
                }
                return new SchemaRefusal(null, $"AutoIncr flag on {f.Type} field {f.Name}: use NewFieldType.Counter for Long AutoNumber");
            }
            bool bypassExclPropCheck = allowExclusiveMultiFieldRollbackPrefix || isExclCalculated || isExclCounterScalarProps;
            if (f.AllowZeroLength)
            {
                if (request.Route != SchemaRoute.Dao || (exclusiveSession && !bypassExclPropCheck) || f.Type is not (NewFieldType.Text or NewFieldType.Memo))
                {
                    return new SchemaRefusal(null, $"CREATE TABLE / draft TableDefs.Append field {f.Name} with AllowZeroLength=True is not recorded (recorded for shared ACCDB/MDB DAO Text/Memo in r-q57-ready-gate/tdef-append-defaultvalue-accdb, r-q60-ready-gate/dao-props-and-rich-tables-accdb-mdb, and attached Fields.Append in cf-attached-scalar-*)");
                }
            }
            if (f.DefaultValue is not null)
            {
                if (request.Route == SchemaRoute.Dao)
                {
                    if ((exclusiveSession && !bypassExclPropCheck) || f.Type == NewFieldType.Counter || f.DefaultValue.Length == 0 || f.DefaultValue.Contains('\0'))
                    {
                        return new SchemaRefusal(null, $"DAO draft TableDefs.Append field {f.Name} DefaultValue is recorded only for shared ACCDB/MDB non-Counter non-empty strings (r-q57-ready-gate/tdef-append-defaultvalue-accdb, r-q60-ready-gate/dao-props-and-rich-tables-accdb-mdb)");
                    }
                }
                else
                {
                    if (request.Route != SchemaRoute.Ado)
                    {
                        return new SchemaRefusal(null, $"CREATE TABLE column {f.Name} DEFAULT on {request.Route} route is not recorded (ADO only: evidence/r-q49-dt2-draftprops/ddl-default-create-ado-*; DAO fails 3290 at SQL parse)");
                    }
                    switch (ClassifyDefaultValue(f.Type, f.DefaultValue, out _, out string? defUndecided, isJet4Mdb))
                    {
                        case DefaultValueCheckKind.Valid:
                            hasDefault = true;
                            break;
                        case DefaultValueCheckKind.TypeMismatch:
                            return new SchemaRefusal(3000, null);
                        case DefaultValueCheckKind.UnrecognizedField:
                            return new SchemaRefusal(3355, null);
                        default:
                            return new SchemaRefusal(null, defUndecided);
                    }
                }
            }
            if (f.ValidationRule is not null || f.ValidationText is not null)
            {
                if (request.Route != SchemaRoute.Dao || (exclusiveSession && !bypassExclPropCheck) || f.Type == NewFieldType.Counter
                    || (f.ValidationRule is not null && (f.ValidationRule.Length == 0 || f.ValidationRule.Contains('\0')))
                    || (f.ValidationText is not null && (f.ValidationText.Length == 0 || f.ValidationText.Contains('\0'))))
                {
                    return new SchemaRefusal(null, $"CREATE TABLE / draft TableDefs.Append field {f.Name} ValidationRule/ValidationText is recorded only for shared ACCDB/MDB DAO non-Counter non-empty strings (r-q57-ready-gate/tdef-append-defaultvalue-accdb, r-q60-ready-gate/dao-props-and-rich-tables-accdb-mdb)");
                }
            }
            if (f.AutoGenerateGuid && (!request.IsAdox || f.Type != NewFieldType.Guid || f.Required || f.DefaultValue is not null || f.AutoIncr))
            {
                return new SchemaRefusal(null, $"AutoGenerateGuid on field {f.Name} is recorded only on ACCDB ADOX non-Required Guid fields without explicit DefaultValue (r-q68-ready-gate/adox-autogenerate-and-ado-ddl-guid-accdb)");
            }
            if (f.Required)
            {
                if (request.Route == SchemaRoute.Dao)
                {
                    if (f.Type != NewFieldType.Decimal && ((exclusiveSession && !bypassExclPropCheck) || f.Type != NewFieldType.Text))
                    {
                        return new SchemaRefusal(null, $"DAO-appended field {f.Name} ({f.Type}) with Required=True is recorded only for shared ACCDB/MDB Text or Decimal(38,0) (r-q57-ready-gate/tdef-append-defaultvalue-accdb, r-q60-ready-gate/dao-props-and-rich-tables-accdb-mdb; r-q53)");
                    }
                }
                else if (request.IsAdox)
                {
                    if (f.Type is not (NewFieldType.Long or NewFieldType.Text or NewFieldType.Memo or NewFieldType.Guid))
                    {
                        return new SchemaRefusal(null, $"ADOX Required on {f.Type} field {f.Name} is not recorded");
                    }
                    requiredFields.Add(f);
                }
                else
                {
                    if (f.Type is not (NewFieldType.Long or NewFieldType.Text or NewFieldType.Memo)
                        && !(request.Route == SchemaRoute.Sql && f.Type is NewFieldType.DateTime or NewFieldType.YesNo))
                    {
                        return new SchemaRefusal(null, $"NOT NULL on {f.Type} field {f.Name} on {request.Route} route is not recorded (evidence/r-q34-ddl-sweep/nn-*, r-q73-lab-ready-gate/create-table-notnull-pk-lvprop-spill-accdb-mdb)");
                    }
                    requiredFields.Add(f);
                }
            }
            if (f.UnicodeCompression && (request.Route != SchemaRoute.Ado || f.Type is not (NewFieldType.Text or NewFieldType.Memo) || (f.Required && !request.IsAdox)))
            {
                return new SchemaRefusal(null, $"WITH COMPRESSION on {request.Route} {f.Type} field {f.Name}{(f.Required ? " (Required)" : "")}: recorded only for nullable ADO Text and Memo (evidence/r-q36-publication-bytes/create-feff-*)");
            }
            switch (f.Type)
            {
                case NewFieldType.Text:
                    if (f.Size is < 1 or > 255)
                    {
                        if (canRecordDaoDraftErrorRollback && f.Size > 255 && request.Fields.Take(i).All(static p => p.Type == NewFieldType.Counter))
                        {
                            // evidence/r-q49-dt2-draftprops/draft-props-errors-accdb (p60-61) & -mdb (p37-38) call 252 (E_Text256):
                            // Text(256) fails DAO 3017 ("The size of a field is too long.", DAO.TableDef) after allocating
                            // and freeing a 0-column TableDef (DefinitionLength=0x0FF8) and map page.
                            draftError = new DaoDraftErrorInfo(3017, null, i, DaoDraftFailStage.BeforeFieldAdded);
                            return new SchemaRefusal(3017, null);
                        }
                        return new SchemaRefusal(null, $"Text field {f.Name} of size {f.Size}");
                    }
                    if (f.FixedLayout)
                    {
                        if (request.Route != SchemaRoute.Ado || f.Required || f.UnicodeCompression || f.Expression is not null)
                        {
                            return new SchemaRefusal(null, $"fixed-layout Text field {f.Name} requires nullable uncompressed non-calculated ADO column (d131660665.a1 AnsiT1)");
                        }
                        fixedBytes += f.Size * 2;
                    }
                    break;
                case NewFieldType.Binary:
                case NewFieldType.VarBinary:
                    if (isJet4Mdb && f.Type == NewFieldType.VarBinary && request.Route == SchemaRoute.Ado)
                    {
                        return new SchemaRefusal(null, $"VarBinary field {f.Name} in a Jet 4 MDB on {request.Route} route is not recorded (evidence/r-q51-codecs-props-compact/bin-desc-keys-mdb records VarBinary on SQL; evidence/r-q46-dao-ddl-multi/cf-binary16-mdb records variable Binary on DAO)");
                    }
                    if (f.Size is < 1 or > 510)
                    {
                        return new SchemaRefusal(null, $"{f.Type} field {f.Name} of size {f.Size} (bounds outside 1..510 are not probed in r-q21-ddl-types)");
                    }
                    if (f.Type == NewFieldType.Binary)
                    {
                        fixedBytes += f.Size;
                    }
                    break;
                case NewFieldType.Counter:
                    counterCount++;
                    if (counterCount > 1)
                    {
                        if (canRecordDaoDraftErrorRollback && request.Fields.Take(i).All(static p => p.Type == NewFieldType.Counter))
                        {
                            // evidence/r-q49-dt2-draftprops/draft-props-errors-accdb (p46-47) & -mdb (p23-24) call 160 (E_TwoAuto):
                            // a second AutoNumber field fails DAO 3090 ("Resultant table not allowed to have more than one AutoNumber field.",
                            // DAO.TableDef) after allocating and freeing a 1-AutoNumber-column TableDef and map page.
                            draftError = new DaoDraftErrorInfo(3090, null, i, DaoDraftFailStage.BeforeFieldAdded);
                            return new SchemaRefusal(3090, null);
                        }
                        return new SchemaRefusal(null, "multiple Counter fields in one table");
                    }
                    if (isJet4Mdb && (f.Seed is not null || f.Increment is not null))
                    {
                        return new SchemaRefusal(null, $"COUNTER({f.Seed}, {f.Increment}) on field {f.Name} in a Jet 4 MDB is not recorded (evidence/r-q34-ddl-sweep/pk-counter-mdb-dao records default COUNTER only)");
                    }
                    if ((f.Seed is null) != (f.Increment is null))
                    {
                        return new SchemaRefusal(null, $"single-argument COUNTER({f.Seed}) on field {f.Name}: only default COUNTER and COUNTER(seed, inc) are recorded in r-q21-ddl-types");
                    }
                    if (f.Increment == 0)
                    {
                        return new SchemaRefusal(null, $"COUNTER field {f.Name} with increment 0 (page changes on refusal are not recorded in r-q21-ddl-types)");
                    }
                    if (f.Seed is int seed && f.Increment is int inc)
                    {
                        long initial = (long)seed - inc;
                        if (initial is < int.MinValue or > int.MaxValue)
                        {
                            return new SchemaRefusal(null, $"COUNTER({seed}, {inc}) on field {f.Name}: seed - increment overflows signed 32-bit int");
                        }
                    }
                    fixedBytes += 4;
                    break;
                case NewFieldType.Decimal:
                    if (request.Route == SchemaRoute.Dao)
                    {
                        if (f.Expression is null && (f.Precision != 38 || f.Scale != 0 || f.VariableLayout))
                        {
                            return new SchemaRefusal(null, $"DAO draft Decimal field {f.Name}({f.Precision}, {f.Scale}): only fixed Decimal(38, 0) from CreateField(..., 20) is recorded (evidence/r-q53-conv-abspos-subq-loc/dao-draft-decimal-*)");
                        }
                        if (f.Expression is null)
                        {
                            fixedBytes += 17;
                        }
                        break;
                    }
                    if (request.Route != SchemaRoute.Ado && !(request.IsMakeTable && f.VariableLayout && request.Route == SchemaRoute.Sql))
                    {
                        return new SchemaRefusal(null, $"Decimal field {f.Name} on {request.Route} route: DECIMAL is recorded only on the ADO route (r-q21-ddl-types col-decimal-ado*, col-decimal-dao, r-q36-publication-bytes/create-nullfix-mdb), DAO draft CreateField(..., 20) (r-q53-conv-abspos-subq-loc/dao-draft-decimal-*), and variable MakeTable expressions (r-q52-ddl-make-domain/maketable-expr-agg-dao-*)");
                    }
                    if (isJet4Mdb && f.ImplicitDecimalPrecision && !(request.IsMakeTable && f.VariableLayout))
                    {
                        return new SchemaRefusal(null, $"bare DECIMAL on field {f.Name} in a Jet 4 MDB is not recorded (r-q21-ddl-types/col-decimal-ado-bare records ACCDB only; r-q36-publication-bytes/create-nullfix-mdb records explicit DECIMAL(18, 2))");
                    }
                    if (f.Precision is < 1 or > 28 || f.Scale > f.Precision)
                    {
                        return new SchemaRefusal(null, $"Decimal field {f.Name}({f.Precision}, {f.Scale}): precision/scale outside 1..28 / 0..precision (ACE 3700/3701 in evidence/r-q-wire/dec-ddl-precision-limits) is not lowered");
                    }
                    if (!f.VariableLayout)
                    {
                        fixedBytes += 17;
                    }
                    break;
                case NewFieldType.Memo:
                case NewFieldType.Ole:
                    if (firstLvalIdx < 0)
                    {
                        firstLvalIdx = i;
                    }
                    lvalCount++;
                    break;
                case NewFieldType.YesNo:
                    break;
                case NewFieldType.Guid:
                    if (f.AutoIncr)
                    {
                        if (request.Route == SchemaRoute.Dao && !isJet4Mdb
                            && request.Fields.Count == 2 && i == 1
                            && request.Fields[0].Type == NewFieldType.Long && !request.Fields[0].AutoIncr
                            && !request.Fields[0].Required && !request.Fields[0].AllowZeroLength
                            && request.Fields[0].DefaultValue is null && request.Fields[0].ValidationRule is null && request.Fields[0].ValidationText is null
                            && !f.Required && !f.AllowZeroLength
                            && f.DefaultValue is null && f.ValidationRule is null && f.ValidationText is null
                            && request.AllIndexes.Count == 0 && request.ForeignKey is null)
                        {
                            // r-q57-ready-gate/tdef-append-guid-autoincr-accdb (shared), r-q61-ready-gate/excl-guid-autoincr-3001-and-ddl-null-indexes-accdb (exclusive):
                            // fails 3001 after writing and dropping Fields[0].
                            return new SchemaRefusal(3001, null);
                        }
                        return new SchemaRefusal(null, $"GUID AutoIncr field {f.Name} on {request.Route} is recorded only as second field after Long in ACCDB DAO TableDefs.Append (r-q57, r-q61)");
                    }
                    if (request.Route == SchemaRoute.Dao || request.IsAdox)
                    {
                        // evidence/r-q46-dao-ddl-multi/cf-guid-accdb, cf-guid-mdb, cf-multi-mixed-*: DAO/ADOX Guid is fixed 16B.
                        fixedBytes += 16;
                    }
                    break;
                case NewFieldType.Byte:
                    if (f.Expression is null)
                    {
                        fixedBytes += 1;
                    }
                    break;
                case NewFieldType.Short:
                    if (f.Expression is null)
                    {
                        fixedBytes += 2;
                    }
                    break;
                case NewFieldType.Long:
                case NewFieldType.Single:
                    if (f.Expression is null && !f.VariableLayout)
                    {
                        fixedBytes += 4;
                    }
                    break;
                case NewFieldType.Currency:
                case NewFieldType.Double:
                case NewFieldType.DateTime:
                    if (f.Expression is null && !f.VariableLayout)
                    {
                        fixedBytes += 8;
                    }
                    break;
                case NewFieldType.BigInt:
                    bigIntCount++;
                    if (request.Route == SchemaRoute.Dao)
                    {
                        fixedBytes += 8;
                    }
                    if (dateTime2Count > 0)
                    {
                        sawDateTime2BeforeBigInt = true;
                    }
                    break;
                case NewFieldType.DateTime2:
                    dateTime2Count++;
                    fixedBytes += 42;
                    break;
                default:
                    return new SchemaRefusal(null, $"field {f.Name} of unrecorded type {f.Type}");
            }
        }
        if (bigIntCount > 0 || dateTime2Count > 0)
        {
            if (request.Route == SchemaRoute.Dao)
            {
                if (bigIntCount + dateTime2Count > 1)
                {
                    return new SchemaRefusal(null, $"DAO TableDefs.Append with {bigIntCount} BIGINT and {dateTime2Count} DATETIME2 column(s) is not recorded (recorded: single BIGINT in bi-dao-createfield-addnew-accdb or single DATETIME2 in dt2-dao-createfield-addnew-accdb)");
                }
                if (request.Fields[0].Type is NewFieldType.BigInt or NewFieldType.DateTime2)
                {
                    return new SchemaRefusal(null, "DAO TableDefs.Append with BIGINT/DATETIME2 as the first field is not recorded (recorded: following a non-extended field in bi-dao-createfield-addnew-accdb and dt2-dao-createfield-addnew-accdb)");
                }
                if (exclusiveSession)
                {
                    return new SchemaRefusal(null, "DAO TableDefs.Append with BIGINT/DATETIME2 in an exclusive session is not recorded");
                }
            }
            else if (request.Route is not (SchemaRoute.Sql or SchemaRoute.Ado))
            {
                return new SchemaRefusal(null, $"BIGINT/DATETIME2 on {request.Route} route is not recorded");
            }
            else if (request.IsMakeTable)
            {
                // r-q47-bigint-expr-edges/bi-select-into-accdb (4 BIGINT columns), r-q49-dt2-draftprops/dt2-select-into-accdb (1 DATETIME2 column).
                if ((bigIntCount > 0 && dateTime2Count > 0) || dateTime2Count > 1)
                {
                    return new SchemaRefusal(null, $"SELECT ... INTO with {bigIntCount} BIGINT and {dateTime2Count} DATETIME2 column(s) is not recorded");
                }
            }
            else if (bigIntCount > 1 || (dateTime2Count > 2) || (dateTime2Count == 2 && bigIntCount > 0) || sawDateTime2BeforeBigInt)
            {
                return new SchemaRefusal(null, $"CREATE TABLE with {bigIntCount} BIGINT and {dateTime2Count} DATETIME2 column(s){(sawDateTime2BeforeBigInt ? " (DATETIME2 before BIGINT)" : "")} is not recorded (recorded: single BIGINT, up to two DATETIME2 columns in r-q44/ext-* and r-q49/dt2-select-compare-accdb, or BIGINT then DATETIME2 in r-q36/create-nullfix-ext-accdb)");
            }
            if (requiredFields.Count > 0)
            {
                return new SchemaRefusal(null, "CREATE TABLE combining BIGINT/DATETIME2 (FCMin*Ver LvProp) with NOT NULL column LvProp is not recorded");
            }
            if (request.AllIndexes.Count > 1 || request.ForeignKey is not null)
            {
                return new SchemaRefusal(null, "CREATE TABLE combining BIGINT/DATETIME2 with UNIQUE or FOREIGN KEY constraints is not recorded (r-q44-ddl-alter-types/ext-* and r-q36-publication-bytes/create-nullfix-ext-accdb record optional PRIMARY KEY only)");
            }
            if (lvalCount > 0)
            {
                return new SchemaRefusal(null, "CREATE TABLE combining BIGINT/DATETIME2 with Memo/OLE columns is not recorded");
            }
        }
        if (fixedBytes > ushort.MaxValue)
        {
            return new SchemaRefusal(null, $"fixed column bytes ({fixedBytes}) exceed 16-bit FixedOffset range");
        }
        int totalMapRows = 2 + request.AllIndexes.Count + (request.ForeignKey is not null ? 1 : 0) + (lvalCount * 2);
        if (totalMapRows > MaxSinglePageMaps)
        {
            return new SchemaRefusal(null, $"{totalMapRows} usage-map rows ({request.AllIndexes.Count + (request.ForeignKey is not null ? 1 : 0)} index(es) and {lvalCount} LVAL column(s)) exceed single-page map capacity ({MaxSinglePageMaps})");
        }
        (string Name, byte TypeCode, bool IsCalculated, bool IsFixedText)[] fieldTypes = [.. request.Fields.Select(f => (f.Name, NativeTypeOf(f.Type), f.Expression is not null, f.FixedLayout))];
        string[] fieldNames = [.. request.Fields.Select(f => f.Name)];
        if (request.AllIndexes.Count > 0)
        {
            if (request.Route == SchemaRoute.Dao)
            {
                if (request.AllIndexes.Count != 1)
                {
                    return new SchemaRefusal(null, $"DAO draft TableDef with {request.AllIndexes.Count} indexes is not recorded (evidence/r-q52-ddl-make-domain/dao-idx-empty-* records 1 PRIMARY KEY index on draft TableDef)");
                }
            }
            else if (request.Route is not (SchemaRoute.Sql or SchemaRoute.Ado) || request.AllIndexes.Count > 2)
            {
                return new SchemaRefusal(null, "CREATE TABLE with indexes other than one SQL/ADO PRIMARY KEY (optionally followed by one named UNIQUE constraint) is not recorded (r-q11 create-primary-key, r-q34-ddl-sweep)");
            }
            NewIndex pk = request.AllIndexes[0];
            if (!pk.PrimaryKey || (pk.Unique && request.Route != SchemaRoute.Dao) || pk.DisallowNull || pk.IgnoreNull
                || pk.Fields.Count is < 1 or > 2 || (pk.Descending is not null && pk.Descending.Any(d => d)))
            {
                return new SchemaRefusal(null, "CREATE TABLE with first index other than one SQL/ADO PRIMARY KEY constraint on 1-2 ascending Long, Counter, or (Text, Long) columns (r-q11, r-q34, r-q61 NP3)");
            }
            if (pk.Fields.Count > 1 && (request.AllIndexes.Count > 1 || firstLvalIdx >= 0 || request.ForeignKey is not null || (requiredFields.Count > 0 && request.Route != SchemaRoute.Ado)))
            {
                return new SchemaRefusal(null, "CREATE TABLE combining a 2-column PRIMARY KEY with UNIQUE, FOREIGN KEY, NOT NULL (non-ADO), or Memo/Ole columns is not recorded (evidence/r-q34-ddl-sweep/fk-table-2col-accdb-dao records a standalone 2-column PRIMARY KEY)");
            }
            if (IndexRefusal(pk, fieldTypes, allowText: pk.Fields.Count == 2 || (pk.Fields.Count == 1 && request.Route == SchemaRoute.Sql), route: request.Route) is { } pkRefused)
            {
                return pkRefused;
            }
            int lastIndexedIdx = -1;
            int firstPkIdx = -1;
            foreach (string pkField in pk.Fields)
            {
                if (!TryMatchFieldName(pkField, fieldNames, out int pkIdx, out string? pkUndecided) || pkIdx < 0)
                {
                    return new SchemaRefusal(null, pkUndecided ?? $"index {pk.Name} names field {pkField}, which the table does not have once");
                }
                if (request.Fields[pkIdx].Expression is not null)
                {
                    return new SchemaRefusal(null, $"PRIMARY KEY index {pk.Name} on calculated column '{request.Fields[pkIdx].Name}' is not recorded");
                }
                if (request.Fields[pkIdx].Required
                    && request.Route != SchemaRoute.Ado
                    && !(request.Route == SchemaRoute.Sql && pk.Fields.Count == 1 && request.Fields[pkIdx].Type == NewFieldType.Long))
                {
                    return new SchemaRefusal(null, $"NOT NULL on primary key column {request.Fields[pkIdx].Name} on {request.Route} route is not recorded (evidence/r-q50-jk44-ddl-vis/ddl-multi-constraint-table-* records ADO; r-q73-lab-ready-gate/create-table-notnull-pk-lvprop-spill-accdb-mdb records single-column SQL LONG PK)");
                }
                if (request.Fields[pkIdx].UnicodeCompression)
                {
                    return new SchemaRefusal(null, $"WITH COMPRESSION on PRIMARY KEY column {request.Fields[pkIdx].Name} is not recorded");
                }
                if (firstPkIdx < 0)
                {
                    firstPkIdx = pkIdx;
                }
                if (pkIdx > lastIndexedIdx)
                {
                    lastIndexedIdx = pkIdx;
                }
            }
            if (request.AllIndexes.Count == 2)
            {
                NewIndex uq = request.AllIndexes[1];
                if (uq.PrimaryKey || !uq.Unique || uq.DisallowNull || uq.IgnoreNull
                    || uq.Fields.Count is < 1 or > 2
                    || (uq.Descending is not null && uq.Descending.Any(d => d)))
                {
                    return new SchemaRefusal(null, "CREATE TABLE with a second index other than one named ascending UNIQUE constraint on 1-2 Long/Text columns after PRIMARY KEY is not recorded (evidence/r-q34-ddl-sweep/uq-*, lval-pk-uq-alltypes-*)");
                }
                if (IndexRefusal(uq, fieldTypes, allowText: true) is { } uqRefused)
                {
                    return uqRefused;
                }
                foreach (string uqField in uq.Fields)
                {
                    if (!TryMatchFieldName(uqField, fieldNames, out int uqIdx, out string? uqUndecided) || uqIdx < 0)
                    {
                        return new SchemaRefusal(null, uqUndecided ?? $"index {uq.Name} names field {uqField}, which the table does not have once");
                    }
                    if (uqIdx <= firstPkIdx)
                    {
                        return new SchemaRefusal(null, $"CREATE TABLE UNIQUE index {uq.Name} on column '{request.Fields[uqIdx].Name}' declared at or before PRIMARY KEY '{request.Fields[firstPkIdx].Name}' is not recorded (evidence/r-q34-ddl-sweep/uq-*, lval-pk-uq-alltypes-*)");
                    }
                    if (request.Fields[uqIdx].Expression is not null)
                    {
                        return new SchemaRefusal(null, $"UNIQUE index {uq.Name} on calculated column '{request.Fields[uqIdx].Name}' is not recorded");
                    }
                    if (request.Fields[uqIdx].Required && request.Route != SchemaRoute.Ado)
                    {
                        return new SchemaRefusal(null, $"NOT NULL on UNIQUE column {request.Fields[uqIdx].Name} on {request.Route} route is not recorded (evidence/r-q50-jk44-ddl-vis/ddl-multi-constraint-table-* records ADO only)");
                    }
                    if (request.Fields[uqIdx].UnicodeCompression)
                    {
                        return new SchemaRefusal(null, $"WITH COMPRESSION on UNIQUE column {request.Fields[uqIdx].Name} is not recorded (evidence/r-q36-publication-bytes/create-feff-*)");
                    }
                    if (uqIdx > lastIndexedIdx)
                    {
                        lastIndexedIdx = uqIdx;
                    }
                }
                if (firstLvalIdx >= 0 && uq.Fields.Count > 1)
                {
                    return new SchemaRefusal(null, "CREATE TABLE with a multi-column UNIQUE constraint alongside Memo/Ole columns is not recorded (evidence/r-q34-ddl-sweep/lval-pk-uq-alltypes-* records a single-column inline UNIQUE)");
                }
                if (!SupportsLogicalIndexNameSortOrder())
                {
                    return new SchemaRefusal(null, $"CREATE TABLE with multiple indexes under sort order {_sortOrder}: logical index name sort order is recorded only for General (1033/0, 1033/1) and supported LocaleTextKeys sort orders (FMT1-INDEX-ENUM)");
                }
                switch (FieldNameComparison.ConstraintNameLookupClashOf(pk.Name, uq.Name, _sortOrder, out string? idxNameUndecided))
                {
                    case FieldNameClash.Duplicate:
                        return new SchemaRefusal(null, $"CREATE TABLE index {uq.Name} clashes with index {pk.Name}: duplicate constraint names in CREATE TABLE are not recorded");
                    case FieldNameClash.Undecided:
                        return new SchemaRefusal(null, idxNameUndecided);
                }
                if (!CanCompareLogicalIndexName(pk.Name) || !CanCompareLogicalIndexName(uq.Name))
                {
                    return new SchemaRefusal(null, $"CREATE TABLE indexes '{pk.Name}', '{uq.Name}': logical index name sort order is recorded only for ASCII [A-Za-z0-9_] names under supported sort orders (FMT1-INDEX-ENUM Open)");
                }
            }
            if (firstLvalIdx >= 0 && firstLvalIdx <= lastIndexedIdx)
            {
                return new SchemaRefusal(null, "CREATE TABLE with a Memo/Ole column declared before an indexed column is not recorded (evidence/r-q34-ddl-sweep/lval-pk-memo-accdb-dao and lval-pk-uq-alltypes-accdb-dao declare every LVAL column after every indexed column)");
            }
        }
        if (request.ForeignKey is { } fk)
        {
            if (firstLvalIdx >= 0)
            {
                foreach (string fkCol in fk.Fields)
                {
                    int fkColIdx = -1;
                    for (int i = 0; i < request.Fields.Count; i++)
                    {
                        if (FieldNameLookupClashOf(request.Fields[i].Name, fkCol, _sortOrder, out _) == FieldNameClash.Duplicate)
                        {
                            fkColIdx = i;
                            break;
                        }
                    }
                    if (fkColIdx >= firstLvalIdx)
                    {
                        return new SchemaRefusal(null, "CREATE TABLE with a Memo/Ole column declared before a FOREIGN KEY column is not recorded (evidence/r-q54-excl-ddl-ix-cmd/second-fk-negid-and-lvalchild-accdb and second-fk-negid-and-lvalchild-mdb declare LVAL columns after FK columns)");
                    }
                }
            }
            if (request.Route is not (SchemaRoute.Sql or SchemaRoute.Ado))
            {
                return new SchemaRefusal(null, $"CREATE TABLE with FOREIGN KEY on {request.Route} route is not recorded (evidence/r-q34-ddl-sweep/fk-*)");
            }
            if (request.AllIndexes.Count != 1 && !(request.Route == SchemaRoute.Ado && request.AllIndexes.Count == 2))
            {
                return new SchemaRefusal(null, "CREATE TABLE with FOREIGN KEY requires one single-column PRIMARY KEY (or PRIMARY KEY + UNIQUE on ADO: evidence/r-q50-jk44-ddl-vis/ddl-multi-constraint-table-*)");
            }
            if (lvalCount > 0 && request.AllIndexes.Count > 1)
            {
                return new SchemaRefusal(null, "CREATE TABLE combining FOREIGN KEY, UNIQUE, and Memo/Ole columns is not recorded (evidence/r-q54-excl-ddl-ix-cmd/second-fk-negid-and-lvalchild-accdb and r-q54-excl-ddl-ix-cmd/second-fk-negid-and-lvalchild-mdb record PK + FK + Memo/LongBinary)");
            }
            if (requiredFields.Count > 0 && request.Route != SchemaRoute.Ado)
            {
                return new SchemaRefusal(null, "CREATE TABLE combining FOREIGN KEY with NOT NULL columns on non-ADO route is not recorded (evidence/r-q50-jk44-ddl-vis/ddl-multi-constraint-table-* records ADO)");
            }
            foreach (string fkField in fk.Fields)
            {
                if (TryMatchFieldName(fkField, fieldNames, out int fkIdx, out _) && fkIdx >= 0)
                {
                    if (request.Fields[fkIdx].Expression is not null)
                    {
                        return new SchemaRefusal(null, $"FOREIGN KEY '{fk.Name}' on calculated column '{request.Fields[fkIdx].Name}' is not recorded");
                    }
                    if (request.Fields[fkIdx].Type != NewFieldType.Long)
                    {
                        return new SchemaRefusal(null, $"FOREIGN KEY '{fk.Name}' on {request.Fields[fkIdx].Type} column '{request.Fields[fkIdx].Name}' is not recorded (evidence/r-q34-ddl-sweep/fk-* records Long columns only)");
                    }
                }
            }
            if (request.AllIndexes.Count >= 1)
            {
                foreach (NewIndex existingIdx in request.AllIndexes)
                {
                    switch (FieldNameComparison.ConstraintNameLookupClashOf(existingIdx.Name, fk.Name, _sortOrder, out string? fkIdxUndecided))
                    {
                        case FieldNameClash.Duplicate:
                            return new SchemaRefusal(null, $"CREATE TABLE FOREIGN KEY '{fk.Name}' clashes with index '{existingIdx.Name}': duplicate constraint names in CREATE TABLE are not recorded");
                        case FieldNameClash.Undecided:
                            return new SchemaRefusal(null, fkIdxUndecided);
                    }
                    if (!CanCompareLogicalIndexName(existingIdx.Name))
                    {
                        return new SchemaRefusal(null, $"CREATE TABLE index '{existingIdx.Name}': logical index name sort order is recorded only for ASCII [A-Za-z0-9_] names under supported sort orders (FMT1-INDEX-ENUM Open)");
                    }
                    foreach (string fkField in fk.Fields)
                    {
                        foreach (string idxField in existingIdx.Fields)
                        {
                            switch (FieldNameLookupClashOf(fkField, idxField, _sortOrder, out string? overlapUndecided))
                            {
                                case FieldNameClash.Duplicate:
                                    return new SchemaRefusal(null, $"CREATE TABLE 1-to-1 FOREIGN KEY '{fk.Name}' overlapping constraint '{existingIdx.Name}' on '{fkField}' is not recorded (evidence/r-q77-lab-ready-gate/compactor-complex-self-fk-insert-select-and-group-expr 354891b4ce.a1 records ALTER TABLE PK-overlapping 1-to-1 FK only)");
                                case FieldNameClash.Undecided:
                                    return new SchemaRefusal(null, overlapUndecided);
                            }
                        }
                    }
                }
            }
            (string Name, byte TypeCode, bool IsAutoNumber)[] fkFieldInfos =
                [.. request.Fields.Select(f => (f.Name, NativeTypeOf(f.Type), f.Type == NewFieldType.Counter))];
            if (PrepareForeignKeyState(request.Name, childTable: null, fkFieldInfos, fk, isAlterTable: false, request.Route, out preparedFk, request.AllIndexes) is { } fkRefusal)
            {
                return fkRefusal;
            }
        }
        if (request.CheckConstraint is { } chk)
        {
            if (request.Route != SchemaRoute.Ado)
            {
                return new SchemaRefusal(null, $"CREATE TABLE with CHECK constraint '{chk.Name}' on {request.Route} route is not recorded (evidence/r-q50-jk44-ddl-vis/ddl-multi-constraint-table-accdb, ddl-multi-constraint-table-mdb record ADO only)");
            }
            if (exclusiveSession)
            {
                return new SchemaRefusal(null, "ADO CREATE TABLE with CHECK in an exclusive session is not recorded (evidence/r-q50-jk44-ddl-vis/ddl-multi-constraint-table-accdb, ddl-multi-constraint-table-mdb record shared sessions only)");
            }
            if (bigIntCount > 0 || dateTime2Count > 0 || lvalCount > 0 || request.Fields.Any(f => f.UnicodeCompression))
            {
                return new SchemaRefusal(null, "ADO CREATE TABLE combining CHECK with BIGINT/DATETIME2, Memo/OLE, or WITH COMPRESSION is not recorded (evidence/r-q50-jk44-ddl-vis/ddl-multi-constraint-table-accdb, ddl-multi-constraint-table-mdb)");
            }
            bool isRecordedMultiShape = hasDefault && request.ForeignKey is not null && request.AllIndexes.Count == 2;
            bool isRecordedPkCheckShape = !isJet4Mdb
                && !hasDefault
                && request.ForeignKey is null
                && requiredFields.Count == 0
                && request.AllIndexes.Count == 1
                && request.AllIndexes[0].PrimaryKey;
            if (!isRecordedMultiShape && !isRecordedPkCheckShape)
            {
                return new SchemaRefusal(null, $"ADO CREATE TABLE with CHECK constraint '{chk.Name}' outside the recorded 6-constraint or ACCDB PK+CHECK shape is not recorded (evidence/r-q50-jk44-ddl-vis/ddl-multi-constraint-table-accdb, ddl-multi-constraint-table-mdb; evidence/r-q68-ready-gate/adox-autogenerate-and-ado-ddl-guid-accdb)");
            }
            if (!IsValidName(chk.Name))
            {
                return new SchemaRefusal(null, $"CHECK constraint name '{chk.Name}' is invalid");
            }
            if (!TryMatchFieldName(chk.ColumnName, fieldNames, out int chkColIdx, out string? chkColUndecided) || chkColIdx < 0)
            {
                return new SchemaRefusal(null, chkColUndecided ?? $"CHECK constraint '{chk.Name}' names column '{chk.ColumnName}', which table '{request.Name}' does not have");
            }
            // II-11 §28 (BUG-REV-035): parse the CHECK expression and verify its column and literal kind match
            // the target column's native type (mirroring AddCheckConstraint and MutationSemantics) before persisting
            // any MSysObjects Type 9 CHECK row.
            if (!CheckConstraintExpression.TryParse(chk.Expression, out CheckConstraintExpression? parsedChk, out string? chkExprFailure, allowCompoundAnd: true))
            {
                return new SchemaRefusal(null, $"CHECK constraint '{chk.Name}': {chkExprFailure}");
            }
            if (!TryMatchFieldName(parsedChk!.ColumnName, fieldNames, out int chkExprColIdx, out string? chkExprColUndecided) || chkExprColIdx != chkColIdx)
            {
                return new SchemaRefusal(null, chkExprColUndecided ?? $"CHECK constraint '{chk.Name}' expression column '{parsedChk.ColumnName}' does not match '{chk.ColumnName}'");
            }
            byte chkColType = NativeTypeOf(request.Fields[chkColIdx].Type);
            if ((parsedChk.LiteralKind == CheckLiteralKind.Long && chkColType != NativeTypes.Long)
                || (parsedChk.LiteralKind == CheckLiteralKind.Text && chkColType != NativeTypes.Text))
            {
                return new SchemaRefusal(null, $"CHECK constraint '{chk.Name}' on {request.Fields[chkColIdx].Name} (type 0x{chkColType:X2}) does not match {parsedChk.LiteralKind} literal");
            }
            string chkDbText = $"\u0001{(char)request.Name.Length}{request.Name}\u0001{(char)request.Fields[chkColIdx].Name.Length}{request.Fields[chkColIdx].Name}";
            if (!TryEncodeCompressedLatin1Text(chkDbText, out byte[]? chkDbPayload, out string? chkDbFail)
                || chkDbPayload!.Length > LongValuePlan.InlinePayloadMax)
            {
                return new SchemaRefusal(null, $"CHECK constraint '{chk.Name}' Database field: {chkDbFail ?? "exceeds inline LVAL limit"}");
            }
            if (!TryEncodeCompressedLatin1Text(parsedChk.Expression, out byte[]? chkConnPayload, out string? chkConnFail)
                || chkConnPayload!.Length > LongValuePlan.InlinePayloadMax)
            {
                return new SchemaRefusal(null, $"CHECK constraint '{chk.Name}' Connect field: {chkConnFail ?? "exceeds inline LVAL limit"}");
            }
        }
        if (request.Route == SchemaRoute.Ado && request.ForeignKey is { } adoFk && request.AllIndexes.Count == 2)
        {
            NewIndex idx0 = request.AllIndexes[0];
            NewIndex idx1 = request.AllIndexes[1];
            bool fkOrdOk = adoFk.Fields.Count == 1
                && idx0.PrimaryKey && !idx1.PrimaryKey && idx1.Unique && idx1.Fields.Count == 1
                && TryMatchFieldName(adoFk.Fields[0], fieldNames, out int fkColOrd, out _)
                && TryMatchFieldName(idx1.Fields[0], fieldNames, out int uqColOrd, out _)
                && fkColOrd >= 0 && uqColOrd >= 0 && fkColOrd < uqColOrd;
            if (!fkOrdOk)
            {
                return new SchemaRefusal(null, "ADO CREATE TABLE combining FOREIGN KEY and UNIQUE outside single-column PK + FK-before-UNIQUE declaration order is not recorded (evidence/r-q50-jk44-ddl-vis/ddl-multi-constraint-table-accdb, ddl-multi-constraint-table-mdb)");
            }
        }
        if (hasDefault)
        {
            if (exclusiveSession)
            {
                return new SchemaRefusal(null, "ADO CREATE TABLE with DEFAULT in an exclusive session is not recorded (evidence/r-q49-dt2-draftprops/ddl-default-* records shared sessions only)");
            }
            if (bigIntCount > 0 || dateTime2Count > 0 || lvalCount > 0 || request.Fields.Any(f => f.UnicodeCompression))
            {
                return new SchemaRefusal(null, "ADO CREATE TABLE combining DEFAULT with BIGINT/DATETIME2, Memo/OLE, or WITH COMPRESSION is not recorded (evidence/r-q49-dt2-draftprops/ddl-default-*)");
            }
            if (request.AllIndexes.Count > 2)
            {
                return new SchemaRefusal(null, "ADO CREATE TABLE combining DEFAULT with more than 2 indexes is not recorded (evidence/r-q49-dt2-draftprops/ddl-default-*, r-q50-jk44-ddl-vis/ddl-multi-constraint-table-*)");
            }
            foreach (NewIndex idx in request.AllIndexes)
            {
                if (idx.PrimaryKey)
                {
                    foreach (string idxField in idx.Fields)
                    {
                        if (TryMatchFieldName(idxField, fieldNames, out int idxCol, out _) && idxCol >= 0 && request.Fields[idxCol].DefaultValue is not null)
                        {
                            return new SchemaRefusal(null, $"ADO CREATE TABLE DEFAULT on PRIMARY KEY column '{request.Fields[idxCol].Name}' is not recorded (evidence/r-q49-dt2-draftprops/ddl-default-*)");
                        }
                    }
                }
            }
        }
        TableDefSpec probeSpec = Spec(request, 0);
        if (hasCalculated)
        {
            if (request.RuleBinder is not { } binder)
            {
                return new SchemaRefusal(null, "CREATE TABLE with calculated columns requires RuleBinder to validate expressions");
            }
            if (ValidateCalculatedFields(request, probeSpec, binder, out _) is { } calcRefusal)
            {
                return calcRefusal;
            }
            if (exclusiveSession && !allowExclusiveMultiFieldRollbackPrefix
                && request.Fields.Any(f => f.AllowZeroLength || f.DefaultValue is not null || f.ValidationRule is not null || f.ValidationText is not null || (f.Required && f.Type != NewFieldType.Decimal)))
            {
                return new SchemaRefusal(null, $"DAO TableDefs.Append calculated table '{request.Name}' with prefix field properties in an exclusive session is not recorded beyond 3859 rollback");
            }
        }
        if (request.Route == SchemaRoute.Dao)
        {
            if (request.RuleBinder is { } daoBinder
                && (request.ValidationRule is not null || request.Fields.Any(static f => f.DefaultValue is not null || f.ValidationRule is not null))
                && ValidateDaoDraftExpressions(request, probeSpec, daoBinder, canRecordDaoDraftErrorRollback, out draftError) is { } exprRefusal)
            {
                return exprRefusal;
            }
            List<DaoPropertyStep> daoSteps = BuildDaoPropertySteps(request.Fields, tableValidationRule: request.ValidationRule, tableValidationText: request.ValidationText);
            if (daoSteps.Count > 0 && CheckLvPropSteps(request, daoSteps, allowMultiLvalWrite: true, allowWithIndexesAndSharedLval: exclusiveSession || request.AllIndexes.Count > 0, sessionReserved: sessionReserved, allowSharedLval: true) is { } daoLvRefusal)
            {
                return daoLvRefusal;
            }
        }
        if (exclusiveSession && request.Route == SchemaRoute.Dao && !isExclCounterText
            && request.Fields[0].Type != NewFieldType.Counter && request.Fields[0].Expression is null)
        {
            byte[] firstBlob = PropertyBlob.Encode([new PropertyMap(PropertySectionKind.ColumnValues, request.Fields[0].Name, [DaoFieldRequired])]);
            if (firstBlob.Length > LongValuePlan.InlinePayloadMax)
            {
                return new SchemaRefusal(null, $"DAO TableDefs.Append in an exclusive session whose LvProp ({firstBlob.Length} bytes) exceeds the {LongValuePlan.InlinePayloadMax}-byte inline limit is not recorded (evidence/r-q41-create-session-counter/ddl-tabledefs-append-* keeps LvProp inline)");
            }
        }
        if (request.Route is SchemaRoute.Sql or SchemaRoute.Ado && (requiredFields.Count > 0 || hasDefault || request.CheckConstraint is not null || request.IsAdox))
        {
            bool useMultiSteps = hasDefault || request.CheckConstraint is not null || request.IsAdox;
            bool allowSingleSqlPkLvProp = request.Route == SchemaRoute.Sql
                && request.ForeignKey is null
                && (request.AllIndexes.Count == 0 || (request.AllIndexes.Count == 1 && request.AllIndexes[0].PrimaryKey && request.AllIndexes[0].Fields.Count == 1));
            List<DaoPropertyStep> sqlSteps = request.IsAdox
                ? BuildAdoxPropertySteps(request.Fields)
                : useMultiSteps
                    ? BuildSqlAdoPropertySteps(request.Fields, checkConstraint: request.CheckConstraint)
                    : BuildSinglePropertySteps(requiredFields, SqlFieldRequired);
            if (CheckLvPropSteps(request, sqlSteps, allowMultiLvalWrite: useMultiSteps || sqlSteps.Count > 1, allowWithIndexesAndSharedLval: useMultiSteps || allowSingleSqlPkLvProp, sessionReserved: sessionReserved) is { } sqlLvRefusal)
            {
                return sqlLvRefusal;
            }
        }
        if (isJet4Mdb && (bigIntCount > 0 || dateTime2Count > 0))
        {
            // evidence/r-q44-ddl-alter-types/ext-bigint-mdb-dao, ext-bigint-mdb-ado, ext-datetime2-mdb-dao, ext-datetime2-mdb-ado:
            // Jet 4 MDB refuses BIGINT and DATETIME2 with 3001 after stepping MSysObjects/MSysACEs UniqueEntryCount +1 and 0xE02 +2.
            return new SchemaRefusal(3001, null);
        }
        for (int i = 0; i < request.AllIndexes.Count; i++)
        {
            probeSpec = WithIndex(probeSpec, request.AllIndexes[i], new RowLocator(0, (byte)(2 + i)), 0);
        }
        int probeLength = TableDefEncoder.EncodedLength(probeSpec, _d);
        int singlePageMax = _d.PageSize - _d.TableDef.ContinuationDataOffset;
        if (probeLength > singlePageMax && probeLength <= _d.PageSize)
        {
            return new SchemaRefusal(null, $"TableDef stream of {probeLength} bytes falls between single-page ({singlePageMax}) and multi-page ({_d.PageSize + 1}+) boundaries");
        }
        if (probeLength > _d.PageSize)
        {
            int rem = (probeLength - _d.PageSize) % singlePageMax;
            int finalSlice = rem == 0 ? singlePageMax : rem;
            if (finalSlice > singlePageMax - _d.TableDef.ContinuationDataOffset)
            {
                return new SchemaRefusal(null, $"Multi-page TableDef final continuation slice of {finalSlice} bytes (stream {probeLength}) exceeds recorded free-space boundary ({singlePageMax - _d.TableDef.ContinuationDataOffset})");
            }
        }
        return null;
    }

    private static byte CalculatedStorageTypeCode(NewFieldType type) => type switch
    {
        NewFieldType.YesNo => NativeTypes.Integer,
        NewFieldType.Decimal => NativeTypes.Double,
        _ => NativeTypeOf(type),
    };

    private static SchemaRefusal? ValidateAddedCalculatedField(
        TableDefinition table,
        NewField f,
        string expr,
        IMutationRuleBinder binder)
    {
        byte resultType = NativeTypeOf(f.Type);
        byte storageType = CalculatedStorageTypeCode(f.Type);
        ushort calcLength = f.Type switch
        {
            NewFieldType.Text => 509,
            NewFieldType.Memo => 0,
            _ => 39,
        };
        var newCol = new ColumnDescriptor
        {
            Ordinal = table.Columns.Count,
            Name = f.Name,
            TypeCode = storageType,
            PhysicalNumber = (ushort)table.Columns.Count,
            VariableIndex = (ushort)table.VariableColumns,
            ColumnId = (ushort)table.Columns.Count,
            TypeInfo = 0u,
            Flags = VariableColumnFlags,
            ExtendedFlags = CalculatedColumnExtendedFlags,
            FixedOffset = 0,
            Length = calcLength,
            IsFixed = false,
            CalculatedResultType = resultType,
        };
        var probeTable = new TableDefinition
        {
            FirstPage = table.FirstPage,
            Segments = table.Segments,
            RowCount = table.RowCount,
            TableType = table.TableType,
            MaxColumns = table.MaxColumns + 1,
            VariableColumns = table.VariableColumns + 1,
            ColumnCount = table.ColumnCount + 1,
            LogicalIndexCount = table.LogicalIndexCount,
            RealIndexCount = table.RealIndexCount,
            OwnedMap = table.OwnedMap,
            FreeMap = table.FreeMap,
            Columns = [.. table.Columns, newCol],
        };
        using ICalculatedExpression? bound = binder.BindCalculated(
            probeTable,
            newCol,
            expr,
            admissionOnly: true,
            out CalculatedBindStatus status,
            out string? detail);
        if (status == CalculatedBindStatus.Admitted)
        {
            return null;
        }
        if (status == CalculatedBindStatus.Disallowed)
        {
            // r-fix-cat-txn/calc-admission-refreshed seq 678 ([T].[A] -> 3867) & seq 837 ([X]+1 -> 3866):
            // ExpressionRuleBinder's CalculatedColumnSchema reports qualified refs as "Column 'T.A' cannot be referenced..."
            // and self/calculated refs as "Calculated column 'X' cannot be referenced...".
            if (detail is not null && TryExtractQuotedRef(detail, "Column '", out string? colRef) && colRef!.Contains('.', StringComparison.Ordinal))
            {
                return new SchemaRefusal(3867, null, "The expression cannot be saved because it refers to another table.");
            }
            if (detail is not null && TryExtractQuotedRef(detail, "Calculated column '", out string? calcRef)
                && string.Equals(calcRef, f.Name, StringComparison.OrdinalIgnoreCase))
            {
                return new SchemaRefusal(3866, null, "The expression cannot be saved because it refers to itself.");
            }
            // r-cplx-rebuild/calc-admission call 11, r-fix-cat-txn/calc-admission-refreshed call 17, r-cplx-rebuild/create-cx-calc calls 52, 72.
            return new SchemaRefusal(3859, null, $"The expression {expr} cannot be used in a calculated column.");
        }
        if (status == CalculatedBindStatus.SyntaxError)
        {
            return new SchemaRefusal(3950, null, detail ?? "Syntax error in expression.");
        }
        return new SchemaRefusal(null, detail ?? $"calculated column '{f.Name}' expression '{expr}' is not recorded");
    }

    private static bool TryExtractQuotedRef(string detail, string prefix, out string? name)
    {
        name = null;
        if (!detail.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }
        int end = detail.IndexOf('\'', prefix.Length);
        if (end <= prefix.Length)
        {
            return false;
        }
        name = detail[prefix.Length..end];
        return true;
    }

    private SchemaRefusal? ValidateCalculatedFields(
        CreateTableRequest request,
        TableDefSpec probeSpec,
        IMutationRuleBinder binder,
        out int badIndex)
    {
        badIndex = -1;
        var cols = new ColumnDescriptor[probeSpec.Columns.Count];
        for (int i = 0; i < cols.Length; i++)
        {
            ColumnSpec cs = probeSpec.Columns[i];
            cols[i] = new ColumnDescriptor
            {
                Ordinal = i,
                Name = cs.Name,
                TypeCode = cs.TypeCode,
                PhysicalNumber = cs.PhysicalNumber,
                VariableIndex = cs.VariableIndex,
                ColumnId = cs.ColumnId,
                TypeInfo = cs.TypeInfo,
                Flags = cs.Flags,
                ExtendedFlags = cs.ExtendedFlags,
                FixedOffset = cs.FixedOffset,
                Length = cs.Length,
                IsFixed = (cs.Flags & 0x01) != 0,
                CalculatedResultType = request.Fields[i].Expression is not null ? cs.TypeCode : null,
            };
        }
        var table = new TableDefinition
        {
            FirstPage = 0,
            Segments = [],
            RowCount = 0,
            TableType = UserTableType,
            MaxColumns = cols.Length,
            VariableColumns = probeSpec.VariableColumns,
            ColumnCount = cols.Length,
            LogicalIndexCount = 0,
            RealIndexCount = 0,
            OwnedMap = default,
            FreeMap = default,
            Columns = cols,
        };
        for (int i = 0; i < request.Fields.Count; i++)
        {
            if (request.Fields[i].Expression is not { } expr)
            {
                continue;
            }
            using ICalculatedExpression? bound = binder.BindCalculated(
                table,
                cols[i],
                expr,
                admissionOnly: true,
                out CalculatedBindStatus status,
                out string? detail);
            if (status == CalculatedBindStatus.Admitted)
            {
                continue;
            }
            badIndex = i;
            if (status == CalculatedBindStatus.Disallowed)
            {
                return new SchemaRefusal(3859, null, $"The expression {expr} cannot be used in a calculated column.");
            }
            if (status == CalculatedBindStatus.SyntaxError)
            {
                return new SchemaRefusal(3950, null, detail ?? "Syntax error in expression.");
            }
            return new SchemaRefusal(null, detail ?? $"calculated column '{cols[i].Name}' expression '{expr}' is not recorded");
        }
        return null;
    }

    private static SchemaRefusal? ValidateDaoDraftExpressions(
        CreateTableRequest request,
        TableDefSpec probeSpec,
        IMutationRuleBinder binder,
        bool canRecordRollback,
        out DaoDraftErrorInfo draftError)
    {
        draftError = default;
        var cols = new ColumnDescriptor[probeSpec.Columns.Count];
        for (int i = 0; i < cols.Length; i++)
        {
            ColumnSpec cs = probeSpec.Columns[i];
            cols[i] = new ColumnDescriptor
            {
                Ordinal = i,
                Name = cs.Name,
                TypeCode = cs.TypeCode,
                PhysicalNumber = cs.PhysicalNumber,
                VariableIndex = cs.VariableIndex,
                ColumnId = cs.ColumnId,
                TypeInfo = cs.TypeInfo,
                Flags = cs.Flags,
                ExtendedFlags = cs.ExtendedFlags,
                FixedOffset = cs.FixedOffset,
                Length = cs.Length,
                IsFixed = (cs.Flags & 0x01) != 0,
            };
        }
        var table = new TableDefinition
        {
            FirstPage = 0,
            Segments = [],
            RowCount = 0,
            TableType = UserTableType,
            MaxColumns = cols.Length,
            VariableColumns = probeSpec.VariableColumns,
            ColumnCount = cols.Length,
            LogicalIndexCount = 0,
            RealIndexCount = 0,
            OwnedMap = default,
            FreeMap = default,
            Columns = cols,
        };
        for (int i = 0; i < request.Fields.Count; i++)
        {
            NewField f = request.Fields[i];
            ColumnDescriptor col = cols.First(c => c.PhysicalNumber == i);
            if (f.DefaultValue is { } defText)
            {
                string defSource = defText.Trim();
                if (defSource.StartsWith('='))
                {
                    defSource = defSource[1..].TrimStart();
                }
                using IFieldDefault? boundDef = binder.BindDefault(table, col, defSource, out string? defNotAdmitted);
                if (boundDef is null)
                {
                    if (canRecordRollback
                        && defNotAdmitted is not null
                        && defNotAdmitted.Contains("Syntax error (missing operator)", StringComparison.Ordinal))
                    {
                        // evidence/r-q49-dt2-draftprops/draft-props-errors-accdb (p56-57) & -mdb (p33-34) call 223 (E_BadDefSyn):
                        // syntax error in draft Field.DefaultValue fails DAO 3320 from DAO.Field after committing field A
                        // and then deleting column A from TDEF and dropping.
                        const string msg = "Syntax error (missing operator) in table-level validation expression.";
                        draftError = new DaoDraftErrorInfo(3320, msg, i, DaoDraftFailStage.DuringFieldProperty);
                        return new SchemaRefusal(3320, null, msg);
                    }
                    return new SchemaRefusal(null, $"DAO TableDefs.Append field '{f.Name}' DefaultValue '{defText}' failed binding ({defNotAdmitted}): only missing-operator 3320 rollback is recorded (r-q49-dt2-draftprops/draft-props-errors-*)");
                }
            }
            if (f.ValidationRule is { } ruleText)
            {
                using IMutationRule? boundRule = binder.BindFieldRule(table, col, ruleText, out string? ruleNotAdmitted);
                if (boundRule is null)
                {
                    if (canRecordRollback
                        && ruleNotAdmitted is not null
                        && ruleNotAdmitted.Contains("Syntax error (missing operator)", StringComparison.Ordinal))
                    {
                        // evidence/r-q49-dt2-draftprops/draft-props-errors-accdb (p48-49) & -mdb (p25-26) call 175 (E_FValSyn):
                        // syntax error in draft Field.ValidationRule fails DAO 3320 from DAO.Field after committing field A
                        // and then deleting column A from TDEF and dropping.
                        const string msg = "Syntax error (missing operator) in table-level validation expression.";
                        draftError = new DaoDraftErrorInfo(3320, msg, i, DaoDraftFailStage.DuringFieldProperty);
                        return new SchemaRefusal(3320, null, msg);
                    }
                    if (canRecordRollback
                        && ruleNotAdmitted is not null
                        && ruleNotAdmitted.StartsWith("NotModelled.FieldRuleForm:", StringComparison.Ordinal))
                    {
                        // evidence/r-q49-dt2-draftprops/draft-props-errors-accdb (p50-52) & -mdb (p27-29) call 193 (E_FValCross):
                        // cross-column draft Field.ValidationRule fails DAO 3783 from DAO.Field after committing fields A+B
                        // (spilling LvProp LVAL), then deleting column B from TDEF, dropping, and releasing the LVAL page (0x09).
                        const string msg = "Invalid SQL syntax - cannot use multiple columns in a column-level CHECK constraint.";
                        draftError = new DaoDraftErrorInfo(3783, msg, i, DaoDraftFailStage.DuringFieldProperty);
                        return new SchemaRefusal(3783, null, msg);
                    }
                    return new SchemaRefusal(null, $"DAO TableDefs.Append field '{f.Name}' ValidationRule '{ruleText}' failed binding ({ruleNotAdmitted}): only missing-operator 3320 and cross-column 3783 rollbacks are recorded (r-q49-dt2-draftprops/draft-props-errors-*)");
                }
            }
        }
        if (request.ValidationRule is { } tdRule)
        {
            using IMutationRule? boundTdRule = binder.BindTableRule(table, tdRule, out string? tdNotAdmitted, out string? missingField);
            if (boundTdRule is null)
            {
                if (canRecordRollback && missingField is not null)
                {
                    // evidence/r-q49-dt2-draftprops/draft-props-errors-accdb (p58-59) & -mdb (p35-36) call 238 (E_TdValMiss):
                    // unknown field in draft TableDef.ValidationRule fails DAO 3799 from DAO.TableDef after committing all
                    // fields and then dropping the table.
                    string msg = $"Could not find field '{missingField}'.";
                    draftError = new DaoDraftErrorInfo(3799, msg, request.Fields.Count, DaoDraftFailStage.DuringTableProperty);
                    return new SchemaRefusal(3799, null, msg);
                }
                return new SchemaRefusal(null, $"DAO TableDefs.Append TableDef.ValidationRule '{tdRule}' failed binding ({tdNotAdmitted}): only missing-field 3799 rollback is recorded (r-q49-dt2-draftprops/draft-props-errors-*)");
            }
        }
        return null;
    }

    private readonly record struct DaoPropertyStep(string[] Names, PropertyMap[] Maps, string FieldName);

    private static StoredProperty[] DaoPropertiesFor(NewField f)
    {
        if (f.Type == NewFieldType.Counter)
        {
            // evidence/r-q46-dao-ddl-multi/cf-autoincr-accdb, cf-autoincr-mdb, cf-multi-mixed-*: AutoNumber writes 0 properties.
            return [];
        }
        List<StoredProperty> props = [];
        if (f.Expression is { } calcExpr)
        {
            // r-q59-ready-gate/calc-field-expression-accdb (pg1 page 44): Expression (0x01, Memo), ResultType (0x01, Byte),
            // optional AllowZeroLength (0x01, Boolean False for Text/Memo), and Required (0x01, Boolean False).
            props.Add(new StoredProperty("Expression", 0x01, NativeTypes.Memo, System.Text.Encoding.Unicode.GetBytes(calcExpr)));
            props.Add(new StoredProperty("ResultType", 0x01, NativeTypes.Byte, [NativeTypeOf(f.Type)]));
            if (f.Type is NewFieldType.Text or NewFieldType.Memo)
            {
                props.Add(DaoFieldAllowZeroLengthFalse);
            }
            props.Add(DaoFieldRequired);
            return [.. props];
        }
        if (f.Type is NewFieldType.Text or NewFieldType.Memo)
        {
            // evidence/r-q46-dao-ddl-multi/cf-text20-*, cf-text-default-accdb, cf-memo-*, cf-multi-mixed-*, cf-attached-scalar-*:
            // Text and Memo write AllowZeroLength FIRST, then Required SECOND, each in its own commit.
            props.Add(f.AllowZeroLength ? DaoFieldAllowZeroLengthTrue : DaoFieldAllowZeroLengthFalse);
        }
        props.Add(f.Required ? DaoFieldRequiredTrue : DaoFieldRequired);
        if (f.DefaultValue is { } defText)
        {
            props.Add(DefaultValueProperty(defText));
        }
        if (f.ValidationRule is { } ruleText)
        {
            // r-q57-ready-gate/tdef-append-defaultvalue-accdb (page 44 slot 9): draft Field.ValidationRule writes verbatim
            // UTF-16LE without trailing NUL (NativeTypes.Memo, Flags 0x01).
            props.Add(new StoredProperty("ValidationRule", 0x01, NativeTypes.Memo, System.Text.Encoding.Unicode.GetBytes(ruleText)));
        }
        if (f.ValidationText is { } valText)
        {
            props.Add(new StoredProperty("ValidationText", 0x01, NativeTypes.Text, System.Text.Encoding.Unicode.GetBytes(valText)));
        }
        return [.. props];
    }

    private static List<DaoPropertyStep> BuildDaoPropertySteps(
        IReadOnlyList<NewField> fields,
        IReadOnlyList<string>? baseNames = null,
        IReadOnlyList<PropertyMap>? baseMaps = null,
        string? tableValidationRule = null,
        string? tableValidationText = null)
    {
        List<string> names = baseNames is null ? [] : [.. baseNames];
        List<PropertyMap> maps = baseMaps is null ? [] : [.. baseMaps];
        List<DaoPropertyStep> steps = [];
        bool wroteCalcMinVersion = baseMaps?.Any(m =>
            m.Kind == PropertySectionKind.ObjectValues
            && m.MapName.Length == 0
            && m.Properties.Any(p => string.Equals(p.Name, "FCMinReadVer", StringComparison.Ordinal))) ?? false;
        foreach (NewField f in fields)
        {
            if (f.Type is NewFieldType.BigInt or NewFieldType.DateTime2)
            {
                wroteCalcMinVersion = true;
                // evidence/r-q47-bigint-expr-edges/bi-dao-createfield-addnew-accdb,
                // evidence/r-q49-dt2-draftprops/dt2-dao-createfield-addnew-accdb:
                // Before the extended field's own Required=False commit, ACE writes FCMinReadVer, FCMinWriteVer,
                // and FCMinDesignVer incrementally as ObjectValues("") on MSysObjects.LvProp (3 separate commits).
                string minVersion = f.Type == NewFieldType.DateTime2 ? DateTime2MinVersion : BigIntMinVersion;
                int objIdx = maps.FindIndex(m => m.Kind == PropertySectionKind.ObjectValues && m.MapName.Length == 0);
                List<StoredProperty> objProps = objIdx >= 0 ? [.. maps[objIdx].Properties] : [];
                if (objIdx < 0)
                {
                    objIdx = maps.Count;
                    maps.Add(new PropertyMap(PropertySectionKind.ObjectValues, "", []));
                }
                foreach (string propName in FeatureMinVersionNames)
                {
                    if (!names.Contains(propName, StringComparer.Ordinal))
                    {
                        names.Add(propName);
                    }
                    StoredProperty prop = FeatureVersionProperty(propName, minVersion);
                    int existing = objProps.FindIndex(p => string.Equals(p.Name, propName, StringComparison.Ordinal));
                    if (existing >= 0)
                    {
                        objProps[existing] = prop;
                    }
                    else
                    {
                        objProps.Add(prop);
                    }
                    maps[objIdx] = new PropertyMap(PropertySectionKind.ObjectValues, "", [.. objProps]);
                    steps.Add(new DaoPropertyStep([.. names], [.. maps], f.Name));
                }
            }
            StoredProperty[] props = DaoPropertiesFor(f);
            if (props.Length == 0)
            {
                continue;
            }
            int mapIdx = maps.Count;
            List<StoredProperty> colProps = [];
            maps.Add(new PropertyMap(PropertySectionKind.ColumnValues, f.Name, []));
            foreach (StoredProperty prop in props)
            {
                if (!names.Contains(prop.Name, StringComparer.Ordinal))
                {
                    names.Add(prop.Name);
                }
                colProps.Add(prop);
                maps[mapIdx] = new PropertyMap(PropertySectionKind.ColumnValues, f.Name, [.. colProps]);
                steps.Add(new DaoPropertyStep([.. names], [.. maps], f.Name));
            }
            if (f.Expression is not null && !wroteCalcMinVersion)
            {
                // r-q59-ready-gate/calc-field-expression-accdb (pg1 page 44): FCMinReadVer, FCMinWriteVer, and
                // FCMinDesignVer = "14.0.0000.0000" are written to ObjectValues("") immediately after the first
                // calculated column's own properties.
                wroteCalcMinVersion = true;
                int objIdx = maps.FindIndex(m => m.Kind == PropertySectionKind.ObjectValues && m.MapName.Length == 0);
                List<StoredProperty> objProps = objIdx >= 0 ? [.. maps[objIdx].Properties] : [];
                if (objIdx < 0)
                {
                    objIdx = maps.Count;
                    maps.Add(new PropertyMap(PropertySectionKind.ObjectValues, "", []));
                }
                foreach (string propName in FeatureMinVersionNames)
                {
                    if (!names.Contains(propName, StringComparer.Ordinal))
                    {
                        names.Add(propName);
                    }
                    StoredProperty prop = FeatureVersionProperty(propName, CalculatedMinVersion);
                    int existing = objProps.FindIndex(p => string.Equals(p.Name, propName, StringComparison.Ordinal));
                    if (existing >= 0)
                    {
                        objProps[existing] = prop;
                    }
                    else
                    {
                        objProps.Add(prop);
                    }
                    maps[objIdx] = new PropertyMap(PropertySectionKind.ObjectValues, "", [.. objProps]);
                    steps.Add(new DaoPropertyStep([.. names], [.. maps], f.Name));
                }
            }
        }
        if (tableValidationRule is not null || tableValidationText is not null)
        {
            // evidence/r-q49-dt2-draftprops/draft-field-valrule-accdb (p44 0x0e58..0x0f35),
            // draft-props-full-accdb (p44 0x0fb0..0x0fff), and -mdb counterparts (p21):
            // during DAO TableDefs.Append, table-level ValidationRule and ValidationText are written in two
            // separate commits to ObjectValues("") AFTER all ColumnValues, both using NativeTypes.Text (0x0A).
            int objIdx = maps.FindIndex(m => m.Kind == PropertySectionKind.ObjectValues && m.MapName.Length == 0);
            List<StoredProperty> objProps = objIdx >= 0 ? [.. maps[objIdx].Properties] : [];
            if (objIdx < 0)
            {
                objIdx = maps.Count;
                maps.Add(new PropertyMap(PropertySectionKind.ObjectValues, "", []));
            }
            if (tableValidationRule is not null)
            {
                if (!names.Contains("ValidationRule", StringComparer.Ordinal))
                {
                    names.Add("ValidationRule");
                }
                objProps.Add(new StoredProperty("ValidationRule", 0x01, NativeTypes.Text, System.Text.Encoding.Unicode.GetBytes(tableValidationRule)));
                maps[objIdx] = new PropertyMap(PropertySectionKind.ObjectValues, "", [.. objProps]);
                steps.Add(new DaoPropertyStep([.. names], [.. maps], ""));
            }
            if (tableValidationText is not null)
            {
                if (!names.Contains("ValidationText", StringComparer.Ordinal))
                {
                    names.Add("ValidationText");
                }
                objProps.Add(new StoredProperty("ValidationText", 0x01, NativeTypes.Text, System.Text.Encoding.Unicode.GetBytes(tableValidationText)));
                maps[objIdx] = new PropertyMap(PropertySectionKind.ObjectValues, "", [.. objProps]);
                steps.Add(new DaoPropertyStep([.. names], [.. maps], ""));
            }
        }
        return steps;
    }

    private static List<DaoPropertyStep> BuildAdoxPropertySteps(IReadOnlyList<NewField> fields)
    {
        // evidence/r-q68-ready-gate/adox-autogenerate-and-ado-ddl-guid-accdb (pga1 page 44 slots 0..6):
        // ADOX initializes Names=["DefaultValue", "Required"] and emits per-column LvProp commits onto the shared LVAL page.
        List<string> names = ["DefaultValue", "Required"];
        List<PropertyMap> maps = [];
        List<DaoPropertyStep> steps = [];
        foreach (NewField f in fields)
        {
            if (f.Type == NewFieldType.Counter)
            {
                continue;
            }
            if (f.AutoGenerateGuid)
            {
                if (!names.Contains("ColIsGuid", StringComparer.Ordinal))
                {
                    names.Add("ColIsGuid");
                }
                int objIdx = maps.FindIndex(m => m.Kind == PropertySectionKind.ObjectValues && m.MapName.Length == 0);
                List<StoredProperty> objProps = objIdx >= 0 ? [.. maps[objIdx].Properties] : [];
                var colIsGuid = new StoredProperty("ColIsGuid", 0x81, NativeTypes.Text, System.Text.Encoding.Unicode.GetBytes(f.Name));
                if (objIdx >= 0)
                {
                    objProps.Add(colIsGuid);
                    maps[objIdx] = new PropertyMap(PropertySectionKind.ObjectValues, "", [.. objProps]);
                }
                else
                {
                    maps.Add(new PropertyMap(PropertySectionKind.ObjectValues, "", [colIsGuid]));
                }
                steps.Add(new DaoPropertyStep([.. names], [.. maps], f.Name));

                var defProp = new StoredProperty("DefaultValue", 0x01, NativeTypes.Text, System.Text.Encoding.Unicode.GetBytes("GenGUID()"));
                maps.Add(new PropertyMap(PropertySectionKind.ColumnValues, f.Name, [defProp]));
                steps.Add(new DaoPropertyStep([.. names], [.. maps], f.Name));
            }
            else if (f.Required)
            {
                if (f.Type == NewFieldType.Guid && steps.Count > 0)
                {
                    // pga1 AX3 page 44 slots 4..6: non-AutoGenerate Guid writes an intermediate LvProp step before Required.
                    steps.Add(steps[^1]);
                }
                maps.Add(new PropertyMap(PropertySectionKind.ColumnValues, f.Name, [SqlFieldRequired]));
                steps.Add(new DaoPropertyStep([.. names], [.. maps], f.Name));
            }
        }
        return steps;
    }

    private static List<DaoPropertyStep> BuildSinglePropertySteps(IReadOnlyList<NewField> propFields, StoredProperty property)
    {
        List<DaoPropertyStep> steps = new(propFields.Count);
        string[] names = [property.Name];
        List<PropertyMap> maps = new(propFields.Count);
        foreach (NewField f in propFields)
        {
            maps.Add(new PropertyMap(PropertySectionKind.ColumnValues, f.Name, [property]));
            steps.Add(new DaoPropertyStep(names, [.. maps], f.Name));
        }
        return steps;
    }

    /// <summary>
    /// Build incremental <c>MSysObjects.LvProp</c> steps for SQL/ADO <c>CREATE TABLE</c> columns carrying
    /// <c>NOT NULL</c> and/or <c>DEFAULT</c> (evidence/r-q49-dt2-draftprops/ddl-default-create-ado-* T1..T4,
    /// ddl-default-eval-edge-ado-*): in declaration order, each column writes <c>Required</c> first (if set),
    /// then <c>DefaultValue</c> (if set), accumulating <c>Names</c> in first-appearance order.
    /// </summary>
    private static List<DaoPropertyStep> BuildSqlAdoPropertySteps(
        IReadOnlyList<NewField> fields,
        IReadOnlyList<string>? baseNames = null,
        IReadOnlyList<PropertyMap>? baseMaps = null,
        NewCheckConstraint? checkConstraint = null)
    {
        List<string> names = baseNames is null ? [] : [.. baseNames];
        List<PropertyMap> maps = baseMaps is null ? [] : [.. baseMaps];
        List<DaoPropertyStep> steps = [];
        foreach (NewField f in fields)
        {
            if (!f.Required && f.DefaultValue is null)
            {
                continue;
            }
            int mapIdx = maps.FindIndex(m => m.Kind == PropertySectionKind.ColumnValues && string.Equals(m.MapName, f.Name, StringComparison.OrdinalIgnoreCase));
            List<StoredProperty> colProps;
            if (mapIdx >= 0)
            {
                colProps = [.. maps[mapIdx].Properties];
            }
            else
            {
                mapIdx = maps.Count;
                colProps = [];
                maps.Add(new PropertyMap(PropertySectionKind.ColumnValues, f.Name, []));
            }
            if (f.Required)
            {
                if (!names.Contains(SqlFieldRequired.Name, StringComparer.Ordinal))
                {
                    names.Add(SqlFieldRequired.Name);
                }
                int reqIdx = colProps.FindIndex(p => string.Equals(p.Name, SqlFieldRequired.Name, StringComparison.Ordinal));
                if (reqIdx >= 0)
                {
                    colProps[reqIdx] = SqlFieldRequired;
                }
                else
                {
                    colProps.Add(SqlFieldRequired);
                }
                maps[mapIdx] = new PropertyMap(PropertySectionKind.ColumnValues, f.Name, [.. colProps]);
                steps.Add(new DaoPropertyStep([.. names], [.. maps], f.Name));
            }
            if (f.DefaultValue is { } defText)
            {
                StoredProperty defProp = DefaultValueProperty(defText);
                if (!names.Contains(defProp.Name, StringComparer.Ordinal))
                {
                    names.Add(defProp.Name);
                }
                int defIdx = colProps.FindIndex(p => string.Equals(p.Name, defProp.Name, StringComparison.Ordinal));
                if (defIdx >= 0)
                {
                    colProps[defIdx] = defProp;
                }
                else
                {
                    colProps.Add(defProp);
                }
                maps[mapIdx] = new PropertyMap(PropertySectionKind.ColumnValues, f.Name, [.. colProps]);
                steps.Add(new DaoPropertyStep([.. names], [.. maps], f.Name));
            }
        }
        if (checkConstraint is not null)
        {
            const string CheckPropName = "CheckConstraints";
            if (!names.Contains(CheckPropName, StringComparer.Ordinal))
            {
                names.Add(CheckPropName);
            }
            byte[] chkBytes = System.Text.Encoding.Unicode.GetBytes(checkConstraint.Name + "\0" + checkConstraint.Expression.Trim() + "\0\0");
            var chkProp = new StoredProperty(CheckPropName, 1, NativeTypes.Memo, chkBytes);
            int objIdx = maps.FindIndex(m => m.Kind == PropertySectionKind.ObjectValues && m.MapName.Length == 0);
            if (objIdx >= 0)
            {
                List<StoredProperty> objProps = [.. maps[objIdx].Properties, chkProp];
                maps[objIdx] = new PropertyMap(PropertySectionKind.ObjectValues, "", [.. objProps]);
            }
            else
            {
                maps.Add(new PropertyMap(PropertySectionKind.ObjectValues, "", [chkProp]));
            }
            steps.Add(new DaoPropertyStep([.. names], [.. maps], checkConstraint.Name));
        }
        return steps;
    }

    /// <summary>
    /// Pre-commit validation for per-property <c>LvProp</c> updates (DAO <c>TableDefs.Append</c> commits <c>1..P</c>, and
    /// SQL/ADO <c>CREATE TABLE ... NOT NULL / DEFAULT</c> steps <c>1..M</c> inside its single commit) so no write is ever
    /// published and then refused: simulates every step <c>1..M</c> before writing and refuses by name:
    /// <list type="bullet">
    /// <item>a blob exceeding <see cref="LongValuePlan.SingleRowPayloadMax"/> (3,816 bytes; chained LvProp),</item>
    /// <item>multiple LVAL pages or a second LVAL slot compaction when <paramref name="allowMultiLvalWrite"/> is false
    /// (only a single external <c>LvProp</c> LVAL write inside one SQL/ADO NOT NULL-only commit is recorded),</item>
    /// <item>spilling <c>MSysObjects.LvProp</c> to an LVAL page alongside CREATE TABLE indexes when
    /// <paramref name="allowWithIndexesAndSharedLval"/> is false,</item>
    /// <item>a non-empty <c>MSysObjects.LvProp</c> free map when <paramref name="allowWithIndexesAndSharedLval"/> is false
    /// (or &gt; 1 free page / insufficient room on the sole shared page when true),</item>
    /// <item>an LVAL page whose remaining free space after a step falls in <c>179..263</c> (the band <c>RowWriter</c>
    /// refuses) or <c>&lt;= 178</c> (leaving <c>MSysObjects.LvProp</c>'s free map is not recorded), and</item>
    /// <item>a worst-case allocation reaching page <see cref="InlineMapPageLimit"/> (512, inline usage-map limit).</item>
    /// </list>
    /// </summary>
    private SchemaRefusal? CheckLvPropSteps(
        CreateTableRequest request,
        IReadOnlyList<DaoPropertyStep> steps,
        bool allowMultiLvalWrite,
        bool allowWithIndexesAndSharedLval = false,
        IReadOnlyList<uint>? sessionReserved = null,
        bool allowSharedLval = false)
    {
        int pageDataCapacity = _d.PageSize - _d.DataPage.SlotBase;
        bool hasLval = false;
        int lvalFree = 0;
        int lvalSlots = 0;
        int lvalPagesNeeded = 0;
        bool isMultiStep = request.IsAdox || request.CheckConstraint is not null || request.Fields.Any(f => f.DefaultValue is not null);
        string routeLabel = request.Route == SchemaRoute.Dao ? "DAO TableDefs.Append" : $"{request.Route} CREATE TABLE {(isMultiStep ? "DEFAULT" : "NOT NULL")}";

        bool anySpills = false;
        for (int k = 0; k < steps.Count; k++)
        {
            int blobBytes = PropertyBlob.Encode(steps[k].Names, steps[k].Maps).Length;
            if (blobBytes > LongValuePlan.SingleRowPayloadMax)
            {
                return new SchemaRefusal(null, $"{routeLabel} property blob ({blobBytes} bytes) exceeds single-row LVAL limit ({LongValuePlan.SingleRowPayloadMax}): chained MSysObjects.LvProp is not recorded");
            }
            if (blobBytes > LongValuePlan.InlinePayloadMax)
            {
                anySpills = true;
            }
        }
        if (!anySpills)
        {
            return null;
        }
        if (!allowWithIndexesAndSharedLval && request.AllIndexes.Count > 0)
        {
            return new SchemaRefusal(null, $"{routeLabel} spilling MSysObjects.LvProp to an LVAL page alongside {request.AllIndexes.Count} index(es) is not recorded (page-allocation order between index leaf pages and the LvProp LVAL page is undecided)");
        }

        TableDefinition objects = _catalog.ObjectTable;
        int lvPropOrdinal = Ordinal(objects, "LvProp");
        ColumnDescriptor lvPropCol = objects.Columns[lvPropOrdinal];
        if (objects.LongValueMaps.FirstOrDefault(m => m.PhysicalNumber == lvPropCol.PhysicalNumber) is not { } lvMaps)
        {
            return new SchemaRefusal(null, "MSysObjects TableDef names no long-value maps for LvProp");
        }
        IReadOnlyList<uint>? freePages = UsageMaps.Pages(Source, _d, lvMaps.FreeMap, _pageCount, out TraversalFailure? freeMapFailure);
        if (freePages is null)
        {
            return new SchemaRefusal(null, $"MSysObjects.LvProp free map cannot be read: {freeMapFailure?.Predicate}");
        }
        bool reusingSharedLval = false;
        int sharedOtherLiveBytes = 0;
        if (freePages.Count > 0)
        {
            if (!allowWithIndexesAndSharedLval && !allowSharedLval)
            {
                return new SchemaRefusal(null, $"MSysObjects.LvProp free map already holds {freePages.Count} page(s) ({string.Join(", ", freePages)}): sharing an MSysObjects.LvProp LVAL page with another table is not recorded");
            }
            if (freePages.Count > 1)
            {
                return new SchemaRefusal(null, $"MSysObjects.LvProp free map holds {freePages.Count} pages ({string.Join(", ", freePages)}): choosing among multiple free MSysObjects.LvProp LVAL pages is not recorded");
            }
            byte[]? sharedBytes = PinCopy(freePages[0]);
            if (sharedBytes is null || !DataPages.IsLvalPage(sharedBytes, _d))
            {
                return new SchemaRefusal(null, $"MSysObjects.LvProp shared LVAL page {freePages[0]} could not be read");
            }
            reusingSharedLval = true;
            lvalSlots = (int)_d.DataPage.RowCount.Read(sharedBytes);
            lvalFree = (int)_d.DataPage.FreeCount.Read(sharedBytes);
            sharedOtherLiveBytes = pageDataCapacity - (lvalSlots * _d.DataPage.SlotEntryBytes) - lvalFree;
        }

        for (int k = 0; k < steps.Count; k++)
        {
            DaoPropertyStep step = steps[k];
            int blobBytes = PropertyBlob.Encode(step.Names, step.Maps).Length;
            if (blobBytes <= LongValuePlan.InlinePayloadMax)
            {
                if (hasLval)
                {
                    return new SchemaRefusal(null, "MSysObjects.LvProp shrinking from SingleRow to inline is not recorded");
                }
                continue;
            }
            int needed = blobBytes + _d.DataPage.SlotEntryBytes;
            if (!hasLval)
            {
                if (reusingSharedLval)
                {
                    if (lvalFree < needed || lvalSlots >= _d.DataPage.WriterSlotLimit)
                    {
                        return new SchemaRefusal(null, $"MSysObjects.LvProp shared LVAL page {freePages[0]} lacks room for {routeLabel} step {k + 1} ({step.FieldName}, {blobBytes} bytes)");
                    }
                    hasLval = true;
                    lvalSlots++;
                    lvalFree -= needed;
                }
                else
                {
                    lvalPagesNeeded++;
                    hasLval = true;
                    lvalSlots = 1;
                    lvalFree = pageDataCapacity - needed;
                }
            }
            else if (lvalFree < needed || lvalSlots >= _d.DataPage.WriterSlotLimit)
            {
                if (reusingSharedLval)
                {
                    return new SchemaRefusal(null, $"MSysObjects.LvProp shared LVAL page {freePages[0]} lacks room for {routeLabel} step {k + 1} ({step.FieldName}): spilling from a shared MSysObjects LVAL page is not recorded");
                }
                lvalPagesNeeded++;
                if (!allowMultiLvalWrite && lvalPagesNeeded > 1)
                {
                    return new SchemaRefusal(null, $"{routeLabel} would require more than one MSysObjects.LvProp LVAL page (retiring a newly allocated LVAL page inside one SQL/ADO commit is not recorded)");
                }
                if (allowWithIndexesAndSharedLval && lvalPagesNeeded > 1)
                {
                    return new SchemaRefusal(null, $"{routeLabel} would require more than one MSysObjects.LvProp LVAL page inside one CREATE TABLE commit (not recorded)");
                }
                lvalSlots = 1;
                lvalFree = pageDataCapacity - needed;
            }
            else
            {
                lvalSlots++;
                if (!allowMultiLvalWrite && lvalSlots > 1)
                {
                    return new SchemaRefusal(null, $"{routeLabel} after step {k + 1} ({step.FieldName}) would write a second MSysObjects.LvProp LVAL slot inside one commit (in-page LVAL compaction inside one SQL/ADO commit is not recorded)");
                }
                lvalFree = pageDataCapacity - (lvalSlots * _d.DataPage.SlotEntryBytes) - sharedOtherLiveBytes - blobBytes;
            }
            if (lvalFree <= LvalFreeMapLeavesAtOrBelow)
            {
                return new SchemaRefusal(null, $"MSysObjects.LvProp LVAL page after step {k + 1} ({step.FieldName}) would keep {lvalFree} free bytes (<= {LvalFreeMapLeavesAtOrBelow}): leaving MSysObjects.LvProp's free map is not recorded");
            }
            if (lvalFree < LvalFreeMapStaysAtOrAbove)
            {
                return new SchemaRefusal(null, $"MSysObjects.LvProp LVAL page after step {k + 1} ({step.FieldName}) would keep {lvalFree} free bytes (between {LvalFreeMapLeavesAtOrBelow + 1} and {LvalFreeMapStaysAtOrAbove - 1}): whether it leaves the long-value free map is not recorded (R-FMT-2 LV form selection Open)");
            }
        }

        if (lvalPagesNeeded == 0)
        {
            return null;
        }

        // Worst-case allocation check before writing: TableDef + map page + index leaves (2 + AllIndexes.Count pages)
        // plus lvalPagesNeeded LVAL pages (retired pages stay unreleased in page 1 until Close). Refuse if any
        // allocated page would reach InlineMapPageLimit (512) or fall outside MSysObjects.LvProp's inline maps.
        int totalPagesNeeded = 2 + request.AllIndexes.Count + lvalPagesNeeded;
        uint maxPage;
        if (sessionReserved is { Count: > 0 })
        {
            if (sessionReserved.Count < totalPagesNeeded)
            {
                return new SchemaRefusal(null, $"the session's reserved page-1 extent has fewer than {totalPagesNeeded} pages left for {routeLabel}");
            }
            maxPage = sessionReserved[totalPagesNeeded - 1];
        }
        else
        {
            byte[]? page1 = PinCopy(_d.Map.GlobalMapPage);
            if (page1 is null)
            {
                return new SchemaRefusal(null, $"the global map page {_d.Map.GlobalMapPage} could not be pinned");
            }
            if (MapPages.InlinePages(page1, _d.Map.GlobalFreeSlot, _d, out string? globalFailure) is not { } globalFree)
            {
                return new SchemaRefusal(null, "the global map: " + globalFailure);
            }
            if (globalFree.Count < totalPagesNeeded)
            {
                return new SchemaRefusal(null, $"the global map's inline window has fewer than {totalPagesNeeded} free pages left for {routeLabel}");
            }
            maxPage = globalFree[totalPagesNeeded - 1];
        }
        if (maxPage >= InlineMapPageLimit)
        {
            return new SchemaRefusal(null, $"{routeLabel} worst-case allocation reaches page {maxPage} (>= {InlineMapPageLimit}): MSysObjects.LvProp inline map only covers pages < {InlineMapPageLimit}");
        }
        byte[]? ownedMapPage = PinCopy(lvMaps.OwnedMap.Page);
        byte[]? freeMapPage = lvMaps.FreeMap.Page == lvMaps.OwnedMap.Page ? ownedMapPage : PinCopy(lvMaps.FreeMap.Page);
        if (ownedMapPage is null || freeMapPage is null)
        {
            return new SchemaRefusal(null, $"MSysObjects.LvProp map page {lvMaps.OwnedMap.Page}/{lvMaps.FreeMap.Page} could not be pinned");
        }
        if (!MapPages.TryInlineBit(ownedMapPage, lvMaps.OwnedMap.Row, maxPage, _d, out _, out _, out string? ownedFailure))
        {
            return new SchemaRefusal(null, $"MSysObjects.LvProp owned inline map cannot address page {maxPage}: {ownedFailure}");
        }
        if (!MapPages.TryInlineBit(freeMapPage, lvMaps.FreeMap.Row, maxPage, _d, out _, out _, out string? freeFailure))
        {
            return new SchemaRefusal(null, $"MSysObjects.LvProp free inline map cannot address page {maxPage}: {freeFailure}");
        }
        return null;
    }

    private static SchemaRefusal DaoDuplicateRefusal(CreateTableRequest request, int duplicateIndex)
    {
        // Only 2-Long-field drafts whose first field's LvProp stays inline (<= 64 B) are recorded
        // (evidence/r-q28-schema-write-open/pair-dao-a-a, pair-dao-Aa-aA, pair-dao-fe-FE, pair-dao-nfc-nfd,
        // pair-dao-ae-lig, pair-dao-sz-ss): ACE writes and drops the 1-field table with inline LvProp, then fails 3191.
        if (request.Fields.Count == 2
            && duplicateIndex == 1
            && request.AllIndexes.Count == 0
            && request.Fields[0].Type == NewFieldType.Long
            && request.Fields[1].Type == NewFieldType.Long)
        {
            byte[] firstBlob = PropertyBlob.Encode([new PropertyMap(PropertySectionKind.ColumnValues, request.Fields[0].Name, [DaoFieldRequired])]);
            if (firstBlob.Length <= LongValuePlan.InlinePayloadMax)
            {
                return new SchemaRefusal(3191, null);
            }
        }
        return new SchemaRefusal(
            null,
            $"duplicate field {request.Fields[duplicateIndex].Name} on DAO TableDefs.Append ({request.Fields.Count} fields, duplicate at index {duplicateIndex}): only 2-Long-field duplicates whose first field's LvProp stays inline (<= {LongValuePlan.InlinePayloadMax} bytes) are recorded (evidence/r-q28-schema-write-open/pair-dao-*)");
    }

    /// <summary>
    /// CREATE TABLE through <paramref name="workspace"/>'s coordinator: checked (<see cref="Check"/>), compiled on the
    /// file's participant and accepted as a catalog change (published at once outside a level). On the DAO route ACE
    /// commits the table row together with field 1's <c>LvProp</c> (<c>Required = False</c>) in Commit 1, then commits
    /// once per remaining field <c>2..N</c> in definition order (<c>N</c> synchronous commits at return:
    /// <c>evidence/r-q15-ddl-open/counter-dao-append-pages</c>, <c>evidence/r-q28-schema-write-open/dao-fields-4-timing</c>,
    /// <c>evidence/r-q41-create-session-counter/ddl-tabledefs-append-*</c>), and queues a deferred TableDef page rewrite
    /// (+1 about 0.5 s later, absorbed into the next exclusive <c>TableDefs.Append</c> when sooner, or flushed first at
    /// <c>Database.Close</c> before the Close commit for <c>N+2</c> total). A DAO Append inside BeginTrans is refused by
    /// name: its frames joining the level are not recorded (task 4nfc).
    /// </summary>
    public SchemaOutcome CreateTable(TransactionCoordinator workspace, CreateTableRequest request, ulong dateCreateBits, ulong dateUpdateBits, Func<int, bool>? acceptsError = null) =>
        CreateTableCore(workspace, request, dateCreateBits, dateUpdateBits, acceptsError, allowExclusiveMultiFieldRollbackPrefix: false, suppressDeferredTableDefAppend: false);

    private SchemaOutcome CreateTableCore(
        TransactionCoordinator workspace,
        CreateTableRequest request,
        ulong dateCreateBits,
        ulong dateUpdateBits,
        Func<int, bool>? acceptsError,
        bool allowExclusiveMultiFieldRollbackPrefix,
        bool suppressDeferredTableDefAppend)
    {
        bool exclusiveSession = workspace.IsExclusiveSession(_cache);
        IReadOnlyList<uint> sessionReserved = workspace.SessionReservedPages(_cache);
        if (CheckCore(request, out PreparedForeignKey? preparedFk, out DaoDraftErrorInfo draftError, exclusiveSession, sessionReserved, allowExclusiveMultiFieldRollbackPrefix) is { } refused)
        {
            if (draftError.Stage != DaoDraftFailStage.None && request.Route == SchemaRoute.Dao)
            {
                if (acceptsError is not null && !acceptsError(draftError.Error))
                {
                    return new SchemaOutcome(refused, default, _pageCount, PublishedAny: false);
                }
                return CreateTableDaoDraftErrorRollback(workspace, request, draftError, dateCreateBits, dateUpdateBits, sessionReserved, refused);
            }
            if (refused.Error == 3191 && request.Route == SchemaRoute.Dao)
            {
                return CreateTableDaoDuplicateRollback(workspace, request, dateCreateBits, dateUpdateBits, refused);
            }
            if (refused.Error == 3001 && request.Route == SchemaRoute.Dao)
            {
                if (acceptsError is not null && !acceptsError(3001))
                {
                    return new SchemaOutcome(refused, default, _pageCount, PublishedAny: false);
                }
                return CreateTableDaoGuidAutoIncrRollback(workspace, request, dateCreateBits, dateUpdateBits, sessionReserved, refused);
            }
            if (refused.Error is 3859 or 3950 && request.Route == SchemaRoute.Dao)
            {
                if (acceptsError is not null && !acceptsError(refused.Error.Value))
                {
                    return new SchemaOutcome(refused, default, _pageCount, PublishedAny: false);
                }
                return CreateTableDaoCalculatedRollback(workspace, request, dateCreateBits, dateUpdateBits, sessionReserved, refused);
            }
            if ((refused.Error == 3380 && request.Route is SchemaRoute.Sql or SchemaRoute.Ado)
                || (refused.Error == 3191 && request.IsMakeTable && request.Route == SchemaRoute.Sql))
            {
                if (acceptsError is not null && !acceptsError(refused.Error.Value))
                {
                    return new SchemaOutcome(refused, default, _pageCount, PublishedAny: false);
                }
                return CreateTableSqlAdoDuplicateRollback(workspace, refused, allowJet4Mdb: request.IsMakeTable);
            }
            if (refused.Error == 3001 && request.Route is SchemaRoute.Sql or SchemaRoute.Ado)
            {
                if (acceptsError is not null && !acceptsError(3001))
                {
                    return new SchemaOutcome(refused, default, _pageCount, PublishedAny: false);
                }
                return CreateTableSqlAdoDuplicateRollback(workspace, refused, allowJet4Mdb: true);
            }
            if (refused.Error is 3000 or 3355 && request.Route == SchemaRoute.Ado)
            {
                if (acceptsError is not null && !acceptsError(refused.Error.Value))
                {
                    return new SchemaOutcome(refused, default, _pageCount, PublishedAny: false);
                }
                return CreateTableAdoDefaultErrorRollback(workspace, request, exclusiveSession, sessionReserved, refused);
            }
            if (refused.Error == 3010 && request.Route == SchemaRoute.Dao
                && workspace.Depth == 0
                && !exclusiveSession
                && !IsJet4Mdb(PinCopy(0) ?? [])
                && !workspace.TryPeekDeferredCatalogCommit(_cache, out _)
                && (acceptsError is null || acceptsError(3010)))
            {
                // evidence/r-q15-ddl-open/dup-append-dao (3010, ef2a588a15.a1.json):
                // shared ACCDB TableDefs.Append for an already-existing table writes +2 on 0xE02 without touching catalog or TDEF pages.
                (MutationOpen c1Open, string? c1Detail) = workspace.PublishCounterCommit(_cache);
                if (c1Open != MutationOpen.None)
                {
                    return new SchemaOutcome(null, new AcceptOutcome(false, null, c1Open, c1Detail), _pageCount, PublishedAny: false);
                }
                (MutationOpen c2Open, string? c2Detail) = workspace.PublishCounterCommit(_cache);
                if (c2Open != MutationOpen.None)
                {
                    return new SchemaOutcome(null, new AcceptOutcome(false, null, c2Open, c2Detail), _pageCount, PublishedAny: true);
                }
                return new SchemaOutcome(refused, default, _pageCount, PublishedAny: true);
            }
            if (refused.Error == 3010 && request.Route == SchemaRoute.Sql
                && workspace.Depth == 0
                && !workspace.TryPeekDeferredCatalogCommit(_cache, out _)
                && (acceptsError is null || acceptsError(3010)))
            {
                if (!workspace.HasGlobalMapAllocationOrReservation(_cache) && sessionReserved.Count == 0)
                {
                    // evidence/r-q66-ready-gate/value-diff-defaults-and-dup-create-sql-accdb (69b549cbae.a1.json calls 125-144, 159-179):
                    // shared ACCDB/MDB SQL CREATE TABLE 3010 reserves the 32-page GlobalMap extent (+1 on 0xE02) and frees it at Close (+1 on 0xE02);
                    // exclusive ACCDB/MDB SQL CREATE TABLE 3010 writes +1 counter commit and +1 at Close (+2 total on 0xE00).
                    if (exclusiveSession)
                    {
                        (MutationOpen c1Open, string? c1Detail) = workspace.PublishCounterCommit(_cache);
                        if (c1Open != MutationOpen.None)
                        {
                            return new SchemaOutcome(null, new AcceptOutcome(false, null, c1Open, c1Detail), _pageCount, PublishedAny: false);
                        }
                        workspace.MarkCloseCommitRequired(_cache);
                        return new SchemaOutcome(refused, default, _pageCount, PublishedAny: true);
                    }
                    AcceptOutcome reserveStep = workspace.AcceptSchemaChange(
                        _cache,
                        ObjectSemantics,
                        p => CompileRelationMismatch3368Rollback(p, [], sessionReserved, reserveExtent: true, pagesToRollBack: 0, []));
                    if (!Published(reserveStep))
                    {
                        return new SchemaOutcome(null, reserveStep, _pageCount);
                    }
                    return new SchemaOutcome(refused, reserveStep, _pageCount, PublishedAny: true);
                }
                IReadOnlyList<uint> priorSqlRolledBack = workspace.PendingRolledBackPages(_cache);
                if (!exclusiveSession && !IsJet4Mdb(PinCopy(0) ?? []) && (sessionReserved.Count > 0 || priorSqlRolledBack.Count > 0))
                {
                    // evidence/r-q67-ready-gate/coll-append-and-enum-mutation-accdb (9757512bd7.a1.json calls 63[1..11]):
                    // repeated SQL CREATE TABLE 3010 after an active extent reservation frees prior PendingRolledBackPages,
                    // consumes 2 pages per failure (spilling interior tail -> next 32-page extent), and queues those 2
                    // pages in PendingRolledBackPages for the next failure or Close.
                    List<uint> newlyRolledBack = [];
                    AcceptOutcome sqlDupStep = workspace.AcceptSchemaChange(
                        _cache,
                        ObjectSemantics,
                        p => CompileSql3010LoopRollback(p, priorSqlRolledBack, sessionReserved, newlyRolledBack));
                    if (!Published(sqlDupStep))
                    {
                        return new SchemaOutcome(null, sqlDupStep, _pageCount);
                    }
                    if (priorSqlRolledBack.Count > 0)
                    {
                        workspace.RemoveReleasedAtClose(_cache, priorSqlRolledBack);
                    }
                    workspace.SetPendingRolledBackPages(_cache, newlyRolledBack);
                    return new SchemaOutcome(refused, sqlDupStep, _pageCount, PublishedAny: true);
                }
            }
            return new SchemaOutcome(refused, default, _pageCount);
        }
        if (workspace.Depth > 1)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "CREATE TABLE inside nested BeginTrans (depth > 1) is not recorded (qualified.md R-TXN-1 4nfc Open)"), default, _pageCount);
        }
        if (workspace.Depth > 0 && exclusiveSession)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "CREATE TABLE inside BeginTrans on an exclusive session is not recorded (4nfc)"), default, _pageCount);
        }
        if (workspace.Depth > 0 && workspace.TryPeekDeferredCatalogCommit(_cache, out _))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "CREATE TABLE inside BeginTrans while a deferred catalog commit is pending is not recorded (4nfc)"), default, _pageCount);
        }
        if (HasPendingCatalogCloseEdits(workspace))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "CreateTable while deferred RenameIndex/SetTableAttributes Close edits are pending is not recorded"), _pageCount);
        }
        bool hasExtendedType = request.Fields.Any(f => f.Type is NewFieldType.BigInt or NewFieldType.DateTime2);
        bool hasDefault = request.Route == SchemaRoute.Ado && request.Fields.Any(f => f.DefaultValue is not null);
        if (workspace.Depth > 0 && workspace.HasPublishedGlobalMapActivity(_cache))
        {
            IReadOnlyList<uint> txnReserved = workspace.SessionReservedPages(_cache);
            bool allowReservedInTxn = !exclusiveSession
                && request.Route is SchemaRoute.Sql or SchemaRoute.Dao or SchemaRoute.Ado
                && !request.IsMakeTable
                && preparedFk is null
                && request.CheckConstraint is null
                && !hasExtendedType
                && !hasDefault
                && !request.Fields.Any(f => f.Required)
                && txnReserved.Count >= 2 + request.AllIndexes.Count;
            if (!allowReservedInTxn)
            {
                return new SchemaOutcome(new SchemaRefusal(null, "CREATE TABLE inside BeginTrans after prior published global-map activity is not recorded (4nfc)"), default, _pageCount);
            }
        }
        if (hasDefault && workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "ADO CREATE TABLE with DEFAULT inside BeginTrans is not recorded (evidence/r-q49-dt2-draftprops/ddl-default-* run outside BeginTrans)"), default, _pageCount);
        }
        if (hasExtendedType && workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "CREATE TABLE with BIGINT/DATETIME2 inside BeginTrans is not recorded (evidence/r-q44-ddl-alter-types/ext-* run outside BeginTrans)"), default, _pageCount);
        }
        if (request.IsMakeTable && workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "SELECT ... INTO inside BeginTrans is not recorded (4nfc)"), default, _pageCount);
        }
        if (preparedFk is not null && workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "CREATE TABLE with FOREIGN KEY inside BeginTrans is not recorded (evidence/r-q34-ddl-sweep/fk-* run outside BeginTrans)"), default, _pageCount);
        }
        if (request.CheckConstraint is not null && workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "CREATE TABLE with CHECK constraint inside BeginTrans is not recorded (evidence/r-q34-ddl-sweep/alt-check-empty-accdb-ado, evidence/r-q50-jk44-ddl-vis/ddl-multi-constraint-table-accdb)"), default, _pageCount);
        }
        if (request.Route == SchemaRoute.Dao && request.AllIndexes.Count > 0 && workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "DAO TableDefs.Append with draft indexes inside BeginTrans is not recorded (4nfc)"), default, _pageCount);
        }
        if (request.Route == SchemaRoute.Dao && workspace.HasDeferredDeleteCounts(_cache))
        {
            return new SchemaOutcome(
                null,
                new AcceptOutcome(
                    false,
                    null,
                    MutationOpen.Publication,
                    "DAO TableDefs.Append while an open Recordset holds deferred Delete TableDef counts awaiting rs.Close is not recorded (qualified.md R-FMT-2, R-CRASH-1 r-q41; evidence/r-q17-growth/retire-rs-delete-au1)"),
                _pageCount);
        }

        DeferredCatalogCommit? absorbedDeferred = null;
        bool flushedPriorDeferred = false;
        bool isAdox = request.IsAdox;
        if (isAdox && workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "ADOX CreateTable inside BeginTrans is not recorded"), default, _pageCount);
        }
        List<DaoPropertyStep> daoSteps = request.Route == SchemaRoute.Dao
            ? BuildDaoPropertySteps(request.Fields, tableValidationRule: request.ValidationRule, tableValidationText: request.ValidationText)
            : isAdox
                ? BuildAdoxPropertySteps(request.Fields)
                : [];
        if (request.Route == SchemaRoute.Sql
            && !exclusiveSession
            && !request.IsMakeTable
            && preparedFk is null
            && !hasExtendedType
            && workspace.TryPeekDeferredCatalogCommit(_cache, out DeferredCatalogCommit? sqlPriorDeferred)
            && sqlPriorDeferred!.Kind is DeferredCatalogCommitKind.QueryDef or DeferredCatalogCommitKind.TableDefAppend)
        {
            // evidence/r-q54-excl-ddl-ix-cmd/qd-deferred-then-ddl-accdb, qd-deferred-then-ddl-mdb (after-qd1-then-sql-ddl):
            // SQL CREATE TABLE immediately after CreateQueryDef flushes the deferred QueryDef commit (+1, MSysQueries
            // TableDef counts) before publishing CREATE TABLE (+1, +2 total on 0xE02).
            (MutationOpen flushOpen, string? flushDetail) = workspace.FlushDeferredCatalogCommit(_cache);
            if (flushOpen != MutationOpen.None)
            {
                return new SchemaOutcome(null, new AcceptOutcome(false, null, flushOpen, flushDetail), _pageCount);
            }
            flushedPriorDeferred = true;
        }
        if (request.Route == SchemaRoute.Dao
            && workspace.TryPeekDeferredCatalogCommit(_cache, out DeferredCatalogCommit? priorDeferred))
        {
            if (priorDeferred!.Kind == DeferredCatalogCommitKind.QueryDef)
            {
                // evidence/r-q54-excl-ddl-ix-cmd/qd-deferred-then-ddl-accdb, qd-deferred-then-ddl-mdb (after-qd2-then-dao-tdf, after-s2-close):
                // DAO TableDefs.Append immediately after CreateQueryDef absorbs the deferred QueryDef commit into
                // Commit 1 (+1 on 0xE02, writing MSysQueries TableDef counts) and defers MSysObjects/MSysACEs TableDef
                // counts to the trailing TableDefAppend deferred commit (+2 at Close: deferred counts + extent return).
                byte[] qdFirstBlob = request.Fields.Count == 1
                    ? PropertyBlob.Encode([new PropertyMap(PropertySectionKind.ColumnValues, request.Fields[0].Name, [DaoFieldRequired])])
                    : [];
                if (exclusiveSession
                    || request.Fields.Count != 1
                    || request.AllIndexes.Count > 0
                    || request.ForeignKey is not null
                    || hasExtendedType
                    || daoSteps.Count != 1
                    || qdFirstBlob.Length > LongValuePlan.InlinePayloadMax)
                {
                    return new SchemaOutcome(
                        null,
                        new AcceptOutcome(
                            false,
                            null,
                            MutationOpen.Publication,
                            "a DAO TableDefs.Append (exclusive, multi-field, indexed, FK, extended-type, AutoNumber/Text/Memo, or LVAL-spilling) while a QueryDef deferred catalog commit is pending is not recorded (evidence/r-q54-excl-ddl-ix-cmd/qd-deferred-then-ddl-accdb records a 1-Long-field inline-LvProp shared TableDefs.Append)"),
                        _pageCount);
                }
                absorbedDeferred = priorDeferred;
            }
            else if (priorDeferred.Kind != DeferredCatalogCommitKind.TableDefAppend)
            {
                return new SchemaOutcome(
                    null,
                    new AcceptOutcome(
                        false,
                        null,
                        MutationOpen.Publication,
                        "a DAO TableDefs.Append while an unknown deferred catalog commit is pending is not recorded"),
                    _pageCount);
            }
            else
            {
                if (!exclusiveSession
                    && !request.Fields.Any(f => f.Expression is not null)
                    && request.AllIndexes.Count == 0
                    && request.ForeignKey is null
                    && !request.Fields.Any(static f => f.Type is NewFieldType.BigInt or NewFieldType.DateTime2))
                {
                    // evidence/r-q49-dt2-draftprops/draft-field-defaults-*, draft-field-attrs-ordpos-*, draft-field-valrule-*:
                    // consecutive shared-session DAO TableDefs.Append calls absorb a still-pending TableDefAppend deferred
                    // commit into Commit 1 (+0 extra commits) within ObservedSameBurstMax, flush after ObservedNewBurstMin,
                    // and refuse the unobserved [ObservedSameBurstMax, ObservedNewBurstMin) gap.
                    if (priorDeferred.QueuedAt is { } queuedAt)
                    {
                        TimeSpan elapsed = workspace.Clock() - queuedAt;
                        if (elapsed < TransactionCoordinator.ObservedSameBurstMax)
                        {
                            absorbedDeferred = priorDeferred;
                        }
                        else if (elapsed >= TransactionCoordinator.ObservedNewBurstMin)
                        {
                            (MutationOpen flushOpen, string? flushDetail) = workspace.FlushDeferredCatalogCommit(_cache);
                            if (flushOpen != MutationOpen.None)
                            {
                                return new SchemaOutcome(null, new AcceptOutcome(false, null, flushOpen, flushDetail), _pageCount);
                            }
                            flushedPriorDeferred = true;
                        }
                        else
                        {
                            return new SchemaOutcome(
                                null,
                                new AcceptOutcome(
                                    false,
                                    null,
                                    MutationOpen.CommitBurstGap,
                                    $"elapsed {elapsed.TotalSeconds:F3} s since the previous DAO TableDefs.Append falls in the unobserved [{TransactionCoordinator.ObservedSameBurstMax.TotalSeconds:F2} s, {TransactionCoordinator.ObservedNewBurstMin.TotalSeconds:F1} s) deferred-TableDef window (evidence/r-q41-create-session-counter/ddl-tabledefs-append-*, r-q49-dt2-draftprops/draft-field-*)"),
                                _pageCount);
                        }
                    }
                    else
                    {
                        absorbedDeferred = priorDeferred;
                    }
                }
                else if (request.Fields.Any(f => f.Expression is not null))
                {
                    // Calculated-column follow-up appends flush pending TableDefAppend before committing.
                    (MutationOpen flushOpen, string? flushDetail) = workspace.FlushDeferredCatalogCommit(_cache);
                    if (flushOpen != MutationOpen.None)
                    {
                        return new SchemaOutcome(null, new AcceptOutcome(false, null, flushOpen, flushDetail), _pageCount);
                    }
                    flushedPriorDeferred = true;
                }
                else if (!exclusiveSession)
                {
                    return new SchemaOutcome(
                        null,
                        new AcceptOutcome(
                            false,
                            null,
                            MutationOpen.Publication,
                            $"a shared DAO TableDefs.Append with draft indexes, ForeignKey, or BigInt/DateTime2 while a prior deferred TableDef write (page {priorDeferred.PendingTableDefPage}) is pending is not recorded"),
                        _pageCount);
                }
                else
                {
                    byte[] firstBlob = PropertyBlob.Encode([new PropertyMap(PropertySectionKind.ColumnValues, request.Fields[0].Name, [DaoFieldRequired])]);
                    if (request.Fields.Count != 1
                        || request.AllIndexes.Count > 0
                        || request.ForeignKey is not null
                        || firstBlob.Length > LongValuePlan.InlinePayloadMax)
                    {
                        return new SchemaOutcome(
                            null,
                            new AcceptOutcome(
                                false,
                                null,
                                MutationOpen.Publication,
                                $"a multi-field, indexed, or LVAL-spilling DAO TableDefs.Append while a prior deferred TableDef write (page {priorDeferred.PendingTableDefPage}) is pending is not recorded (evidence/r-q41-create-session-counter/ddl-tabledefs-append-* records 1-Long-field inline-LvProp tables)"),
                            _pageCount);
                    }
                    TimeSpan elapsed = workspace.Clock() - priorDeferred.QueuedAt!.Value;
                    if (elapsed < TransactionCoordinator.ObservedSameBurstMax)
                    {
                        absorbedDeferred = priorDeferred;
                    }
                    else if (elapsed >= TransactionCoordinator.ObservedNewBurstMin)
                    {
                        (MutationOpen flushOpen, string? flushDetail) = workspace.FlushDeferredCatalogCommit(_cache);
                        if (flushOpen != MutationOpen.None)
                        {
                            return new SchemaOutcome(null, new AcceptOutcome(false, null, flushOpen, flushDetail), _pageCount);
                        }
                        flushedPriorDeferred = true;
                    }
                    else
                    {
                        return new SchemaOutcome(
                            null,
                            new AcceptOutcome(
                                false,
                                null,
                                MutationOpen.CommitBurstGap,
                                $"elapsed {elapsed.TotalSeconds:F3} s since the previous DAO TableDefs.Append falls in the unobserved [{TransactionCoordinator.ObservedSameBurstMax.TotalSeconds:F2} s, {TransactionCoordinator.ObservedNewBurstMin.TotalSeconds:F1} s) deferred-TableDef window (evidence/r-q41-create-session-counter/ddl-tabledefs-append-*)"),
                            _pageCount);
                    }
                }
            }
        }

        if (workspace.Depth == 0 && workspace.PendingRolledBackPages(_cache).Count > 0)
        {
            SchemaOutcome flushRb = FlushPendingRolledBackPages(workspace);
            if (!flushRb.Succeeded)
            {
                return flushRb;
            }
            flushedPriorDeferred |= flushRb.PublishedAny;
        }

        bool deferCatalogCountsAfterQueryDef = absorbedDeferred is { Kind: DeferredCatalogCommitKind.QueryDef };
        bool daoWithDraftIndexes = request.Route == SchemaRoute.Dao && request.AllIndexes.Count > 0;
        // evidence/r-q49-dt2-draftprops/draft-field-defaults-*, draft-field-attrs-ordpos-*, draft-field-valrule-*,
        // draft-props-full-*, draft-props-errors-*, dt2-dao-createfield-addnew-accdb, r-q47/bi-dao-createfield-addnew-accdb:
        // on shared-session DAO TableDefs.Append, MSysObjects (page 2) counts update live only when the table has
        // DefaultValue, field/table ValidationRule, calculated Expression, BigInt, or DateTime2; plain/Required/AZL/OrdPos
        // tables defer both page 2 (MSysObjects) and page 3 (MSysACEs) counts to Close.
        bool daoUpdatesObjectsCountsLive = request.ValidationRule is not null
            || request.Fields.Any(static f =>
                f.DefaultValue is not null
                || f.ValidationRule is not null
                || f.Expression is not null
                || f.Type is NewFieldType.BigInt or NewFieldType.DateTime2);
        bool deferDaoObjectsCountsToClose = request.Route == SchemaRoute.Dao
            && !exclusiveSession
            && workspace.Depth == 0
            && !suppressDeferredTableDefAppend
            && !deferCatalogCountsAfterQueryDef
            && !daoWithDraftIndexes
            && !daoUpdatesObjectsCountsLive;
        bool deferDaoAcesCountsToClose = request.Route == SchemaRoute.Dao
            && !exclusiveSession
            && workspace.Depth == 0
            && !suppressDeferredTableDefAppend
            && !deferCatalogCountsAfterQueryDef
            && !daoWithDraftIndexes;
        bool deferCatalogCounts = !suppressDeferredTableDefAppend && (deferCatalogCountsAfterQueryDef || deferDaoObjectsCountsToClose);
        bool deferAcesCounts = !suppressDeferredTableDefAppend && (deferCatalogCountsAfterQueryDef || deferDaoAcesCountsToClose);
        bool allowedWithReserved =
            (request.Route is SchemaRoute.Sql or SchemaRoute.Ado && !request.IsMakeTable)
            || (hasDefault && preparedFk is null && !hasExtendedType)
            || (request.IsMakeTable && preparedFk is null && !request.Fields.Any(f => f.Required))
            || (request.Route == SchemaRoute.Dao && !hasExtendedType && preparedFk is null && request.AllIndexes.Count == 0)
            || deferCatalogCountsAfterQueryDef;
        if (sessionReserved.Count > 0 && !allowedWithReserved)
        {
            return new SchemaOutcome(
                new SchemaRefusal(null, $"CREATE TABLE {request.Name} (route={request.Route}, fk={preparedFk is not null}, ext={hasExtendedType}, required={request.Fields.Any(f => f.Required)}, default={hasDefault}) while a session page-1 extent reservation is pending is not recorded"),
                default,
                _pageCount,
                PublishedAny: flushedPriorDeferred);
        }
        if (hasDefault && sessionReserved.Count == 0 && workspace.HasGlobalMapActivity(_cache))
        {
            return new SchemaOutcome(
                new SchemaRefusal(null, $"ADO CREATE TABLE {request.Name} with DEFAULT after prior global-map activity with no pending session extent reservation is not recorded (evidence/r-q49-dt2-draftprops/ddl-default-create-ado-accdb, ddl-default-create-ado-mdb)"),
                default,
                _pageCount,
                PublishedAny: flushedPriorDeferred);
        }
        bool allowSharedRollbackExtent =
            !isAdox
            && workspace.Depth == 0
            && request.Route == SchemaRoute.Sql
            && !request.IsMakeTable
            && preparedFk is null
            && request.CheckConstraint is null
            && !hasExtendedType
            && !request.Fields.Any(f => f.Required);
        if (allowSharedRollbackExtent && sessionReserved.Count == 0)
        {
            sessionReserved = workspace.SessionReservedPages(_cache, includeSharedRollbackExtent: true);
        }
        bool useSessionExtentReservation =
            !isAdox
            && workspace.Depth == 0
            && !workspace.HasGlobalMapAllocationOrReservation(_cache)
            && sessionReserved.Count == 0
            && (((request.Route is SchemaRoute.Sql or SchemaRoute.Ado)
                    && (hasDefault
                        || preparedFk is not null
                        || request.CheckConstraint is not null
                        || (!exclusiveSession
                            && (request.AllIndexes.Count == 0
                                || (request.AllIndexes.All(i => i.PrimaryKey)
                                    && _catalog.LocalTables(_d).All(e => (e.Flags & unchecked((int)0x80000002)) != 0 || e.Name.StartsWith("MSys", StringComparison.OrdinalIgnoreCase)))
                                || request.Fields.Any(f => f.Required || f.Type == NewFieldType.Guid)
                                || (request.Route == SchemaRoute.Sql && IsJet4Mdb(PinCopy(0) ?? []))
                                || workspace.ReleasesAtClose(_cache)))))
                || (request.Route == SchemaRoute.Dao && !exclusiveSession && !daoWithDraftIndexes)
                || deferCatalogCountsAfterQueryDef);
        if (daoWithDraftIndexes && workspace.IsExclusiveSession(_cache) && IsJet4Mdb(PinCopy(0) ?? []))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "DAO TableDefs.Append with draft indexes in an exclusive session is not recorded (evidence/r-q52-ddl-make-domain/dao-idx-empty-accdb, dao-idx-empty-mdb record shared sessions)"), default, _pageCount, PublishedAny: flushedPriorDeferred);
        }
        CreateTableRequest compileRequest = daoWithDraftIndexes ? request with { Indexes = null } : request;
        ulong extent = _pageCount;
        uint tdefPage = 0;
        RowId objectRow = default;
        bool allowSqlSinglePkSharedLval = request.Route == SchemaRoute.Sql
            && request.ForeignKey is null
            && !hasDefault
            && request.CheckConstraint is null
            && (request.AllIndexes.Count == 0 || (request.AllIndexes.Count == 1 && request.AllIndexes[0].PrimaryKey && request.AllIndexes[0].Fields.Count == 1));
        AcceptOutcome accepted = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileCreateTable(p, compileRequest, preparedFk, dateCreateBits, dateUpdateBits, initialLvProp: null, firstDaoStep: request.Route == SchemaRoute.Dao && daoSteps.Count > 0 ? daoSteps[0] : null, out tdefPage, out _, out objectRow, out _, out extent, absorbedDeferred, sessionReserved, useSessionExtentReservation, deferCatalogCounts: deferCatalogCounts, allowNonContiguousReserved: !isAdox && workspace.AllowNonContiguousReserved(_cache) && (allowSharedRollbackExtent || (!request.IsMakeTable && !exclusiveSession && (workspace.Depth == 0 ? request.Route is SchemaRoute.Sql or SchemaRoute.Ado : request.Route == SchemaRoute.Dao))), allowSharedLvalPage: request.Route == SchemaRoute.Dao || exclusiveSession || isAdox || allowSqlSinglePkSharedLval, deferAcesCounts: deferAcesCounts, reusableExtentSession: !isAdox && workspace.Depth == 0 && !exclusiveSession && workspace.HasReusableExtentSession(_cache), allowPastExtentGap: !exclusiveSession),
            allowPendingDeferredKind: absorbedDeferred?.Kind,
            baseExtentPages: _pageCount);
        if (!accepted.Accepted)
        {
            return new SchemaOutcome(null, accepted, _pageCount, PublishedAny: flushedPriorDeferred);
        }
        if (workspace.Depth > 0)
        {
            workspace.RecordTxnCreatedTable(_cache, request.Name, isDao: request.Route == SchemaRoute.Dao);
        }
        bool publishedFirst = Published(accepted);
        if ((request.Route != SchemaRoute.Dao && !isAdox) || (!publishedFirst && workspace.Depth == 0))
        {
            return new SchemaOutcome(null, accepted, extent, PublishedAny: publishedFirst || flushedPriorDeferred);
        }
        if (absorbedDeferred is not null)
        {
            workspace.ClearDeferredCatalogCommit(_cache);
        }
        if (daoSteps.Count == 0 && !daoWithDraftIndexes)
        {
            if (deferDaoObjectsCountsToClose)
            {
                TableDefinition objectsDefZero = _catalog.ObjectTable;
                int[] objIdxIncrementsZero = [.. objectsDefZero.PhysicalIndexes.Select(i => i.Number)];
                workspace.AppendDeferredCloseEdits(_cache, [new PageEdit(objectsDefZero.FirstPage, new TableDefUniqueCountsDelta(objIdxIncrementsZero, _d, rowCountDelta: 1), PageRole.Catalog)]);
            }
            if (deferDaoAcesCountsToClose && SystemTable("MSysACEs", out _) is { } acesDefZero)
            {
                int[] aceIdxIncrementsZero = acesDefZero.PhysicalIndexes.Count > 0 ? [acesDefZero.PhysicalIndexes[0].Number] : [];
                workspace.AppendDeferredCloseEdits(_cache, [new PageEdit(acesDefZero.FirstPage, new TableDefUniqueCountsDelta(aceIdxIncrementsZero, _d, rowCountDelta: DefaultAdminSecurity.NewTableAces.Count), PageRole.Catalog)]);
            }
            // evidence/r-q46-dao-ddl-multi/cf-autoincr-accdb, cf-autoincr-mdb: AutoNumber-only table writes 0 LvProp
            // properties (no Commit 2 to force Commit 1 synchronously, so ACE's write-behind writes Commit 1 at ~500ms:
            // 0 B at after-append-return, +1 at after-append-1500ms, +1 at after-close = +2 total). Per
            // TransactionCoordinator's write-behind choice (W-05/resolution-live-rollback), CalcDb publishes Commit 1
            // synchronously at return (+1) and queues no trailing deferred TableDef commit, then writes +1 at Close,
            // matching ACE's after-append-1500ms and after-close images byte-for-byte.
            return new SchemaOutcome(null, accepted, extent, PublishedAny: publishedFirst);
        }
        for (int s = isAdox ? 0 : 1; s < daoSteps.Count; s++)
        {
            DaoPropertyStep propStep = daoSteps[s];
            ulong published = extent;
            IReadOnlyList<uint> stepReserved = workspace.SessionReservedPages(_cache);
            AcceptOutcome step = workspace.AcceptSchemaChange(
                _cache,
                ObjectSemantics,
                p => CompileDaoPropertyStep(p, objectRow, propStep, dateUpdateBits, published, sessionReserved: stepReserved, useSessionExtentReservation: false, allowSharedLvalPage: request.Route == SchemaRoute.Dao || exclusiveSession || daoWithDraftIndexes || isAdox, out extent));
            bool stepOk = workspace.Depth > 0 ? step.Accepted : Published(step);
            if (!stepOk)
            {
                // The table row and the commits before this one are published: the table exists, and the outcome names
                // the step that failed with the extent the file has now.
                string why = step.Detail ?? step.Error?.Describe() ?? step.Open.ToString();
                return new SchemaOutcome(
                    null,
                    accepted with
                    {
                        Error = step.Error,
                        Open = step.Open == MutationOpen.None && step.Error is null ? MutationOpen.Publication : step.Open,
                        Detail = $"DAO TableDefs.Append of {request.Name}: commit {s + 1} of {daoSteps.Count} (LvProp step for field {propStep.FieldName}) failed after the table row was published: {why}",
                    },
                    Math.Max(published, _cache.KnownExtentPages),
                    PublishedAny: publishedFirst);
            }
        }
        if (workspace.Depth > 0)
        {
            // 4nfc (evidence/r-q28-schema-write-open/txn-dao-append-1-commit, txn-dao-append-3-commit,
            // evidence/r-q53-conv-abspos-subq-loc/dao-ddl-begintrans-accdb, dao-ddl-begintrans-mdb):
            // inside depth-1 BeginTrans, all LvProp steps join the overlay and CommitTrans publishes them in one commit
            // with no trailing deferred TableDef commit.
            return new SchemaOutcome(null, accepted, extent, PublishedAny: false);
        }
        if (daoWithDraftIndexes)
        {
            // evidence/r-q52-ddl-make-domain/dao-idx-empty-accdb, dao-idx-empty-mdb (after-draft-tdf):
            // ACE commits the table and its LvProp steps (including any LVAL spill on page 50), then appends the draft
            // index (page 51, rewriting the TableDef synchronously so no trailing deferred TableDef commit remains).
            CatalogSnapshot? reloadedCatalog = CatalogBootstrap.Open(_cache, _d, extent, out CatalogFailure? reloadFail);
            if (reloadedCatalog is null)
            {
                return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, $"DAO TableDefs.Append of {request.Name}: catalog reload before draft index failed: {reloadFail}"), extent, PublishedAny: true);
            }
            var idxWriter = new SchemaWriter(_cache, _d, reloadedCatalog, extent, _sortOrder, _overlay);
            foreach (NewIndex draftIdx in request.AllIndexes)
            {
                SchemaOutcome idxOutcome = idxWriter.CreateIndex(workspace, new CreateIndexRequest(request.Name, draftIdx, SchemaRoute.Dao), dateUpdateBits, acceptsError, fromDraftTableCreate: true);
                extent = Math.Max(extent, idxOutcome.ExtentPages);
                if (!idxOutcome.Succeeded)
                {
                    return new SchemaOutcome(idxOutcome.Refused, idxOutcome.Accepted, extent, PublishedAny: true);
                }
            }
            return new SchemaOutcome(null, accepted, extent, PublishedAny: true);
        }
        if (suppressDeferredTableDefAppend || isAdox)
        {
            if (isAdox)
            {
                workspace.MarkCloseCommitRequired(_cache);
            }
            return new SchemaOutcome(null, accepted, extent, PublishedAny: true);
        }
        List<PageEdit> deferredTdefEdits = [new PageEdit(tdefPage, NoOpPageDelta.Instance, PageRole.Catalog)];
        List<LockResource> deferredTdefFootprint = [new LockResource(tdefPage, LockPurpose.TableDef)];
        if (deferCatalogCounts)
        {
            TableDefinition objectsDef = _catalog.ObjectTable;
            int[] objIdxIncrements = [.. objectsDef.PhysicalIndexes.Select(i => i.Number)];
            var objCountEdit = new PageEdit(objectsDef.FirstPage, new TableDefUniqueCountsDelta(objIdxIncrements, _d, rowCountDelta: 1), PageRole.Catalog);
            if (deferCatalogCountsAfterQueryDef)
            {
                deferredTdefEdits.Add(objCountEdit);
                deferredTdefFootprint.Add(new LockResource(objectsDef.FirstPage, LockPurpose.TableDef));
            }
            else
            {
                // evidence/r-q49-dt2-draftprops/draft-field-defaults-*, draft-field-attrs-ordpos-*, draft-props-errors-*:
                // MSysObjects TableDef counts for tables without DefaultValue/ValidationRule/Expression/BigInt/DateTime2
                // defer until Database.Close (not flushed by the 1500 ms deferred-TableDef pause).
                workspace.AppendDeferredCloseEdits(_cache, [objCountEdit]);
            }
        }
        if (deferAcesCounts && SystemTable("MSysACEs", out _) is { } acesDef)
        {
            int[] aceIdxIncrements = acesDef.PhysicalIndexes.Count > 0 ? [acesDef.PhysicalIndexes[0].Number] : [];
            var aceCountEdit = new PageEdit(acesDef.FirstPage, new TableDefUniqueCountsDelta(aceIdxIncrements, _d, rowCountDelta: DefaultAdminSecurity.NewTableAces.Count), PageRole.Catalog);
            if (deferCatalogCountsAfterQueryDef)
            {
                deferredTdefEdits.Add(aceCountEdit);
                deferredTdefFootprint.Add(new LockResource(acesDef.FirstPage, LockPurpose.TableDef));
            }
            else
            {
                // evidence/r-q60-ready-gate/dao-props-and-rich-tables-accdb-mdb: MSysACEs TableDef counts defer until
                // Database.Close and fold into the extent-return Close commit (+1 total on 0xE02 at Close).
                workspace.AppendDeferredCloseEdits(_cache, [aceCountEdit]);
            }
        }
        workspace.SetDeferredCatalogCommit(
            _cache,
            new DeferredCatalogCommit(
                deferredTdefEdits,
                deferredTdefFootprint,
                Kind: DeferredCatalogCommitKind.TableDefAppend,
                QueuedAt: workspace.Clock(),
                PendingTableDefPage: tdefPage));
        return new SchemaOutcome(null, accepted, extent, PublishedAny: true);
    }

    /// <summary>
    /// Failed shared-session DAO <c>TableDefs.Append</c> rollback matching all 7 error cases of
    /// <c>evidence/r-q49-dt2-draftprops/draft-props-errors-accdb</c> (pages 44–61) and
    /// <c>draft-props-errors-mdb</c> (pages 21–38):
    /// <list type="bullet">
    /// <item><see cref="DaoDraftFailStage.BeforeFieldAdded"/> (<c>E_AutoText</c> 3001, <c>E_TwoAuto</c> 3090,
    /// <c>E_Text256</c> 3017) with 0 prefix LvProp steps: single commit creating + dropping TDEF
    /// (<c>DefinitionLength = 0x0FF8</c> when 0 columns) and map page (2 deleted rows), inserting + deleting
    /// <c>MSysObjects</c> and <c>MSysACEs</c>, draining prior deferred close counts, and queueing pages in
    /// <see cref="PhysicalChange.ReleasedAtClose"/>.</item>
    /// <item><see cref="DaoDraftFailStage.DuringFieldProperty"/> (<c>E_FValSyn</c> 3320, <c>E_FValCross</c> 3783,
    /// <c>E_BadDefSyn</c> 3320): commits prefix fields + failing field's <c>Required=False</c> (spilling LvProp LVAL on
    /// <c>E_FValCross</c>), then shrinks TDEF in-place (preserving leftover column tail with <c>00 00</c> after
    /// <c>FF FF</c>), drops TDEF (<c>0x08</c>), deletes <c>MSysObjects</c> (releasing emptied LVAL page <c>0x09</c>),
    /// deletes <c>MSysACEs</c> and map rows, and drains prior deferred close counts.</item>
    /// <item><see cref="DaoDraftFailStage.DuringTableProperty"/> (<c>E_TdValMiss</c> 3799): commits all fields, then
    /// drops TDEF intact (<c>0x08</c>) with the same catalog cleanup.</item>
    /// </list>
    /// </summary>
    private SchemaOutcome CreateTableDaoDraftErrorRollback(
        TransactionCoordinator workspace,
        CreateTableRequest request,
        DaoDraftErrorInfo draftError,
        ulong dateCreateBits,
        ulong dateUpdateBits,
        IReadOnlyList<uint> sessionReserved,
        SchemaRefusal refused)
    {
        if (workspace.Depth > 0 || workspace.IsExclusiveSession(_cache) || request.AllIndexes.Count > 0 || request.ForeignKey is not null)
        {
            return new SchemaOutcome(
                new SchemaRefusal(null, $"DAO TableDefs.Append error {draftError.Error} rollback outside shared depth-0 non-indexed session is not recorded (r-q49-dt2-draftprops/draft-props-errors-*)"),
                default,
                _pageCount);
        }
        if (HasPendingCatalogCloseEdits(workspace) || workspace.HasDeferredDeleteCounts(_cache) || workspace.PendingRolledBackPages(_cache).Count > 0)
        {
            return new SchemaOutcome(
                new SchemaRefusal(null, $"DAO TableDefs.Append error {draftError.Error} rollback while pending catalog close edits, deferred delete counts, or rolled-back pages exist is not recorded"),
                default,
                _pageCount);
        }
        if (sessionReserved.Count < 2)
        {
            return new SchemaOutcome(
                new SchemaRefusal(null, $"DAO TableDefs.Append error {draftError.Error} rollback without an active 32-page session extent reservation ({sessionReserved.Count} reserved pages) is not recorded (r-q49-dt2-draftprops/draft-props-errors-*)"),
                default,
                _pageCount);
        }
        DeferredCatalogCommit? absorbedDeferred = null;
        bool flushedPriorDeferred = false;
        if (workspace.TryPeekDeferredCatalogCommit(_cache, out DeferredCatalogCommit? priorDeferred))
        {
            if (priorDeferred!.Kind != DeferredCatalogCommitKind.TableDefAppend)
            {
                return new SchemaOutcome(
                    new SchemaRefusal(null, $"DAO TableDefs.Append error {draftError.Error} rollback while a non-TableDefAppend deferred catalog commit is pending is not recorded"),
                    default,
                    _pageCount);
            }
            if (priorDeferred.QueuedAt is { } queuedAt)
            {
                TimeSpan elapsed = workspace.Clock() - queuedAt;
                if (elapsed < TransactionCoordinator.ObservedSameBurstMax)
                {
                    absorbedDeferred = priorDeferred;
                }
                else if (elapsed >= TransactionCoordinator.ObservedNewBurstMin)
                {
                    (MutationOpen flushOpen, string? flushDetail) = workspace.FlushDeferredCatalogCommit(_cache);
                    if (flushOpen != MutationOpen.None)
                    {
                        return new SchemaOutcome(null, new AcceptOutcome(false, null, flushOpen, flushDetail), _pageCount);
                    }
                    flushedPriorDeferred = true;
                }
                else
                {
                    return new SchemaOutcome(
                        null,
                        new AcceptOutcome(
                            false,
                            null,
                            MutationOpen.CommitBurstGap,
                            $"elapsed {elapsed.TotalSeconds:F3} s since the previous DAO TableDefs.Append falls in the unobserved [{TransactionCoordinator.ObservedSameBurstMax.TotalSeconds:F2} s, {TransactionCoordinator.ObservedNewBurstMin.TotalSeconds:F1} s) deferred-TableDef window"),
                        _pageCount);
                }
            }
            else
            {
                absorbedDeferred = priorDeferred;
            }
        }
        IReadOnlyList<PageEdit> drainedCloseEdits = workspace.PeekDeferredCloseEdits(_cache);
        const bool reserveExtent = false;

        if (draftError.Stage == DaoDraftFailStage.BeforeFieldAdded)
        {
            NewField[] prefix = [.. request.Fields.Take(draftError.FailingFieldIndex)];
            if (prefix.Any(static f => f.Expression is not null || f.Type is NewFieldType.Memo or NewFieldType.Ole or NewFieldType.BigInt or NewFieldType.DateTime2 || f.OrdinalPosition is not null))
            {
                return new SchemaOutcome(
                    new SchemaRefusal(null, $"DAO TableDefs.Append error {draftError.Error} rollback with Memo/OLE/Calculated/Extended/OrdinalPosition prefix is not recorded"),
                    default,
                    _pageCount,
                    PublishedAny: flushedPriorDeferred);
            }
            List<DaoPropertyStep> prefixSteps = BuildDaoPropertySteps(prefix);
            if (prefixSteps.Count > 0)
            {
                return new SchemaOutcome(
                    new SchemaRefusal(null, $"DAO TableDefs.Append error {draftError.Error} rollback after {prefixSteps.Count} committed LvProp prefix step(s) is not recorded (r-q49-dt2-draftprops/draft-props-errors-* records 0-step prefixes)"),
                    default,
                    _pageCount,
                    PublishedAny: flushedPriorDeferred);
            }
            CreateTableRequest prefixReq = request with { Fields = prefix, ValidationRule = null, ValidationText = null, RuleBinder = null };
            ulong extent = _pageCount;
            AcceptOutcome combined = workspace.AcceptSchemaChange(
                _cache,
                ObjectSemantics,
                p => CompileCreateAndDropDaoTable(
                    p,
                    prefixReq,
                    dateCreateBits,
                    dateUpdateBits,
                    absorbedDeferred,
                    drainedCloseEdits,
                    sessionReserved,
                    reserveExtent,
                    out extent),
                allowPendingDeferredKind: absorbedDeferred?.Kind,
                baseExtentPages: _pageCount);
            if (!Published(combined))
            {
                return new SchemaOutcome(null, combined, _pageCount, PublishedAny: flushedPriorDeferred);
            }
            if (absorbedDeferred is not null)
            {
                workspace.ClearDeferredCatalogCommit(_cache);
            }
            if (drainedCloseEdits.Count > 0)
            {
                workspace.ClearDeferredCloseEdits(_cache);
            }
            return new SchemaOutcome(refused, combined, extent, PublishedAny: true);
        }

        if (draftError.Stage is DaoDraftFailStage.DuringFieldProperty or DaoDraftFailStage.DuringTableProperty)
        {
            bool shrinkLastColumn = draftError.Stage == DaoDraftFailStage.DuringFieldProperty;
            int addedCount = shrinkLastColumn ? draftError.FailingFieldIndex + 1 : request.Fields.Count;
            NewField[] addedFields = new NewField[addedCount];
            for (int i = 0; i < addedCount; i++)
            {
                NewField src = request.Fields[i];
                if (src.Expression is not null || src.Type is NewFieldType.Memo or NewFieldType.Ole or NewFieldType.BigInt or NewFieldType.DateTime2 || src.OrdinalPosition is not null)
                {
                    return new SchemaOutcome(
                        new SchemaRefusal(null, $"DAO TableDefs.Append error {draftError.Error} rollback with Memo/OLE/Calculated/Extended/OrdinalPosition column '{src.Name}' is not recorded"),
                        default,
                        _pageCount,
                        PublishedAny: flushedPriorDeferred);
                }
                if (shrinkLastColumn && i == addedCount - 1)
                {
                    int propCount = (src.DefaultValue is not null ? 1 : 0) + (src.ValidationRule is not null ? 1 : 0) + (src.ValidationText is not null ? 1 : 0);
                    if (src.Type != NewFieldType.Long || src.Required || src.AllowZeroLength || propCount != 1 || src.ValidationText is not null)
                    {
                        return new SchemaOutcome(
                            new SchemaRefusal(null, $"DAO TableDefs.Append error {draftError.Error} rollback on non-Long, Required/AZL, or multi-property failing field '{src.Name}' is not recorded (r-q49-dt2-draftprops/draft-props-errors-* records single DefaultValue or ValidationRule on Long)"),
                            default,
                            _pageCount,
                            PublishedAny: flushedPriorDeferred);
                    }
                    addedFields[i] = src with { DefaultValue = null, ValidationRule = null, ValidationText = null };
                }
                else
                {
                    if (src.Type != NewFieldType.Long || src.Required || src.AllowZeroLength || src.DefaultValue is not null || src.ValidationRule is not null || src.ValidationText is not null)
                    {
                        return new SchemaOutcome(
                            new SchemaRefusal(null, $"DAO TableDefs.Append error {draftError.Error} rollback with decorated or non-Long prefix column '{src.Name}' is not recorded (r-q49-dt2-draftprops/draft-props-errors-* records plain Long prefix columns)"),
                            default,
                            _pageCount,
                            PublishedAny: flushedPriorDeferred);
                    }
                    addedFields[i] = src;
                }
            }
            CreateTableRequest addedReq = request with { Fields = addedFields, ValidationRule = null, ValidationText = null, RuleBinder = null };
            List<DaoPropertyStep> steps = BuildDaoPropertySteps(addedReq.Fields);
            if (steps.Count == 0)
            {
                return new SchemaOutcome(
                    new SchemaRefusal(null, $"DAO TableDefs.Append error {draftError.Error} rollback with 0 LvProp steps is not recorded"),
                    default,
                    _pageCount,
                    PublishedAny: flushedPriorDeferred);
            }
            if (CheckLvPropSteps(addedReq, steps, allowMultiLvalWrite: true, allowWithIndexesAndSharedLval: false, sessionReserved: sessionReserved, allowSharedLval: true) is { } lvRefusal)
            {
                return new SchemaOutcome(lvRefusal, default, _pageCount, PublishedAny: flushedPriorDeferred);
            }
            ulong extent = _pageCount;
            uint tdefPage = 0;
            uint mapPage = 0;
            RowId objectRow = default;
            List<RowId> aceRows = [];
            AcceptOutcome createStep = workspace.AcceptSchemaChange(
                _cache,
                ObjectSemantics,
                p => CompileCreateTable(
                    p,
                    addedReq,
                    preparedFk: null,
                    dateCreateBits,
                    dateUpdateBits,
                    initialLvProp: null,
                    firstDaoStep: steps[0],
                    out tdefPage,
                    out mapPage,
                    out objectRow,
                    out aceRows,
                    out extent,
                    absorbedDeferred: absorbedDeferred,
                    sessionReserved: sessionReserved,
                    useSessionExtentReservation: reserveExtent,
                    deferCatalogCounts: false,
                    allowSharedLvalPage: true,
                    deferAcesCounts: false,
                    unfinalizedLastColumnId: shrinkLastColumn),
                allowPendingDeferredKind: absorbedDeferred?.Kind,
                baseExtentPages: _pageCount);
            if (!Published(createStep))
            {
                return new SchemaOutcome(null, createStep, _pageCount);
            }
            if (absorbedDeferred is not null)
            {
                workspace.ClearDeferredCatalogCommit(_cache);
            }
            for (int s = 1; s < steps.Count; s++)
            {
                DaoPropertyStep propStep = steps[s];
                ulong published = extent;
                IReadOnlyList<uint> stepReserved = workspace.SessionReservedPages(_cache);
                AcceptOutcome step = workspace.AcceptSchemaChange(
                    _cache,
                    ObjectSemantics,
                    p => CompileDaoPropertyStep(p, objectRow, propStep, dateUpdateBits, published, sessionReserved: stepReserved, useSessionExtentReservation: false, allowSharedLvalPage: true, out extent));
                if (!Published(step))
                {
                    return new SchemaOutcome(null, step, Math.Max(published, _cache.KnownExtentPages), PublishedAny: true);
                }
            }
            TableDefSpec? shrunkSpec = null;
            if (shrinkLastColumn)
            {
                TableDefSpec addedSpec = Spec(addedReq, mapPage);
                List<ColumnSpec> keptCols = [.. addedSpec.Columns.Take(addedSpec.Columns.Count - 1)];
                ushort keptVars = (ushort)keptCols.Count(static c => (c.Flags & 0x01) == 0);
                shrunkSpec = addedSpec with
                {
                    MaxColumns = (ushort)addedSpec.Columns.Count,
                    VariableColumns = keptVars,
                    Columns = keptCols,
                };
            }
            ulong publishedBeforeDrop = extent;
            AcceptOutcome dropStep = workspace.AcceptSchemaChange(
                _cache,
                ObjectSemantics,
                p => CompileDropCreatedTable(
                    p,
                    tdefPage,
                    mapPage,
                    objectRow,
                    aceRows,
                    publishedBeforeDrop,
                    queueReleasedAtClose: true,
                    shrunkTableDefSpec: shrunkSpec,
                    extraCloseEdits: drainedCloseEdits,
                    catalogDelete: true));
            if (!Published(dropStep))
            {
                return new SchemaOutcome(null, dropStep, Math.Max(publishedBeforeDrop, _cache.KnownExtentPages), PublishedAny: true);
            }
            if (drainedCloseEdits.Count > 0)
            {
                workspace.ClearDeferredCloseEdits(_cache);
            }
            return new SchemaOutcome(refused, dropStep, extent, PublishedAny: true);
        }

        return new SchemaOutcome(new SchemaRefusal(null, $"unhandled DAO draft error stage {draftError.Stage}"), default, _pageCount);
    }

    /// <summary>
    /// Colliding SQL or ADO <c>CREATE TABLE</c> (evidence/r-q28-schema-write-open/pair-sql-Aa-aA, pair-sql-fe-FE,
    /// pair-sql-nfc-nfd, pair-sql-ae-lig, pair-sql-sz-ss, pair-ado-Aa-aA, pair-ado-fe-FE, pair-ado-nfc-nfd,
    /// pair-ado-ae-lig, pair-ado-sz-ss): every colliding record has the exact same <c>after-close</c> file
    /// (SHA-256 <c>ba316904...</c>): page 0 offset 3586 <c>00 -&gt; 02</c> (two commits), page 2 (<c>MSysObjects</c>
    /// TableDef) offsets 67 and 79 (<c>UniqueEntryCount</c> of physical indexes 0 and 1) <c>12 -&gt; 13</c> with
    /// <c>RowCount</c> unchanged, page 3 (<c>MSysACEs</c> TableDef) offset 67 (<c>UniqueEntryCount</c> of physical
    /// index 0) <c>12 -&gt; 13</c> with <c>RowCount</c> unchanged, and every other page untouched. Page 2 and 3 hashes
    /// equal <c>pair-dao-Aa-aA</c> (whose pages are kept). Writes Commit 1 (catalog <c>UniqueEntryCount</c> increments,
    /// page 0 +1) and Commit 2 (<see cref="TransactionCoordinator.PublishCounterCommit"/>, page 0 +1) without editing
    /// page 1 or setting <see cref="PhysicalChange.ReleasedAtClose"/>, so <c>Database.Close</c> writes no third commit.
    /// Note: the records capture <c>before-open</c> and <c>after-close</c> only, not an intermediate snapshot between
    /// <c>Execute</c> and <c>Close</c> (mid-session commit timing stays Open).
    /// </summary>
    private SchemaOutcome CreateTableSqlAdoDuplicateRollback(TransactionCoordinator workspace, SchemaRefusal refused, bool allowJet4Mdb)
    {
        bool isJet4Mdb = IsJet4Mdb(PinCopy(0) ?? []);
        if (!allowJet4Mdb && isJet4Mdb)
        {
            return new SchemaOutcome(
                new SchemaRefusal(null, "SQL/ADO CREATE TABLE with duplicate field in a Jet 4 MDB: page-0 and catalog-count writes are not recorded (evidence/r-q28-schema-write-open/pair-sql-*, pair-ado-* are ACCDB only)"),
                default,
                _pageCount);
        }
        if (workspace.Depth > 0)
        {
            return new SchemaOutcome(
                new SchemaRefusal(null, $"SQL/ADO CREATE TABLE {refused.Error} rollback inside BeginTrans: page-0 and catalog-count writes are not recorded"),
                default,
                _pageCount);
        }
        IReadOnlyList<uint> sessionReserved = workspace.SessionReservedPages(_cache);
        if (!isJet4Mdb && !workspace.IsExclusiveSession(_cache) && sessionReserved.Count >= 2)
        {
            if (SystemTable("MSysACEs", out string? acesFailure) is not { } aces)
            {
                return new SchemaOutcome(new SchemaRefusal(null, acesFailure), default, _pageCount);
            }
            int[] objectIndexes = [.. _catalog.ObjectTable.PhysicalIndexes.Select(i => i.Number)];
            int[] aceIndexes = [.. aces.PhysicalIndexes.Select(i => i.Number)];
            workspace.RecordReservedPageRollback(
                _cache,
                [sessionReserved[0], sessionReserved[1]],
                [(_catalog.ObjectTable.FirstPage, objectIndexes), (aces.FirstPage, aceIndexes)]);
            return new SchemaOutcome(refused, default, _pageCount, PublishedAny: false);
        }
        AcceptOutcome countsStep = workspace.AcceptSchemaChange(_cache, ObjectSemantics, CompileDuplicateCatalogCounts);
        if (!Published(countsStep))
        {
            return new SchemaOutcome(null, countsStep, _pageCount);
        }
        (MutationOpen counterOpen, string? counterDetail) = workspace.PublishCounterCommit(_cache);
        if (counterOpen != MutationOpen.None)
        {
            return new SchemaOutcome(
                null,
                countsStep with
                {
                    Open = counterOpen,
                    Detail = $"SQL/ADO CREATE TABLE duplicate-field rollback: second page-0 commit failed after catalog counts were published: {counterDetail ?? counterOpen.ToString()}",
                },
                _pageCount,
                PublishedAny: true);
        }
        return new SchemaOutcome(refused, countsStep, _pageCount, PublishedAny: true);
    }

    /// <summary>
    /// Failing ADO <c>CREATE TABLE ... DEFAULT</c> (ACE 3000 type mismatch or 3355 unrecognized field reference;
    /// <c>evidence/r-q49-dt2-draftprops/ddl-default-eval-edge-ado-accdb</c>, <c>ddl-default-eval-edge-ado-mdb</c>,
    /// <c>TE_BadType</c> and <c>TE_BadCol</c>): when a session page-1 extent reservation holds at least 2 pages and the
    /// table has no indexes/FK, ACE consumes 2 reserved pages (TableDef + map page), immediately sets their free bits in
    /// page 1, increments <c>MSysObjects</c> and <c>MSysACEs</c> <c>UniqueEntryCount</c> (+1) with <c>RowCount</c>
    /// unchanged, and publishes 1 commit (+1 at page 0 offset <c>0xE02</c>) before returning 3000 or 3355. Without a
    /// prior session extent reservation (or with indexes/FK or inside <c>BeginTrans</c>), the post-failure page bytes
    /// are not recorded and are refused honestly by name.
    /// </summary>
    private SchemaOutcome CreateTableAdoDefaultErrorRollback(
        TransactionCoordinator workspace,
        CreateTableRequest request,
        bool exclusiveSession,
        IReadOnlyList<uint> sessionReserved,
        SchemaRefusal refused)
    {
        if (exclusiveSession)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ADO CREATE TABLE {refused.Error} DEFAULT rollback in an exclusive session is not recorded (evidence/r-q49-dt2-draftprops/ddl-default-eval-edge-ado-accdb, ddl-default-eval-edge-ado-mdb)"), default, _pageCount);
        }
        if (workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ADO CREATE TABLE {refused.Error} DEFAULT rollback inside BeginTrans is not recorded (evidence/r-q49-dt2-draftprops/ddl-default-eval-edge-ado-accdb, ddl-default-eval-edge-ado-mdb)"), default, _pageCount);
        }
        if (request.AllIndexes.Count > 0 || request.ForeignKey is not null)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ADO CREATE TABLE {refused.Error} DEFAULT rollback on a table with indexes or FOREIGN KEY is not recorded (evidence/r-q49-dt2-draftprops/ddl-default-eval-edge-ado-accdb, ddl-default-eval-edge-ado-mdb records plain unindexed TE_BadType/TE_BadCol)"), default, _pageCount);
        }
        if (sessionReserved.Count < 2)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ADO CREATE TABLE {refused.Error} DEFAULT rollback without at least 2 pending session-reserved pages ({sessionReserved.Count} available) is not recorded (evidence/r-q49-dt2-draftprops/ddl-default-eval-edge-ado-accdb, ddl-default-eval-edge-ado-mdb)"), default, _pageCount);
        }
        int defaultFieldCount = 0;
        for (int i = 0; i < request.Fields.Count; i++)
        {
            NewField field = request.Fields[i];
            if (field.DefaultValue is not null)
            {
                defaultFieldCount++;
            }
            if (!IsValidName(field.Name)
                || field.Required
                || field.UnicodeCompression
                || field.AllowZeroLength
                || field.Seed is not null
                || field.Increment is not null
                || field.Type is NewFieldType.Memo or NewFieldType.Ole or NewFieldType.BigInt or NewFieldType.DateTime2
                || (field.Type == NewFieldType.Text && field.Size is < 1 or > 255))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ADO CREATE TABLE {refused.Error} DEFAULT rollback on table '{request.Name}' with field '{field.Name}' ({field.Type}, required={field.Required}, comp={field.UnicodeCompression}) is not recorded (evidence/r-q49-dt2-draftprops/ddl-default-eval-edge-ado-accdb, ddl-default-eval-edge-ado-mdb records plain Long tables)"), default, _pageCount);
            }
            for (int j = 0; j < i; j++)
            {
                if (FieldNameLookupClashOf(request.Fields[j].Name, field.Name, _sortOrder, out _) != FieldNameClash.None)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"ADO CREATE TABLE {refused.Error} DEFAULT rollback combined with duplicate or undecided field name '{field.Name}' is not recorded"), default, _pageCount);
                }
            }
        }
        if (defaultFieldCount != 1)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ADO CREATE TABLE {refused.Error} DEFAULT rollback with {defaultFieldCount} DEFAULT columns (e.g. an earlier valid DEFAULT) is not recorded (evidence/r-q49-dt2-draftprops/ddl-default-eval-edge-ado-accdb, ddl-default-eval-edge-ado-mdb)"), default, _pageCount);
        }
        AcceptOutcome step = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileCreateTableDefaultErrorRollback(p, sessionReserved[0], sessionReserved[1]));
        if (!Published(step))
        {
            return new SchemaOutcome(null, step, _pageCount);
        }
        return new SchemaOutcome(refused, step, _pageCount, PublishedAny: true);
    }

    private CompiledChange CompileCreateTableDefaultErrorRollback(FileParticipant p, uint reservedPage0, uint reservedPage1)
    {
        var work = new Work(p);
        var allocator = new PageAllocator(_cache, _d, _pageCount);
        if (allocator.Free(p.Overlay, reservedPage0, out string? freeFail0) is not { } freeEdit0)
        {
            return NotWritten(freeFail0);
        }
        if (!work.Apply(freeEdit0))
        {
            return work.NotWritten();
        }
        if (allocator.Free(p.Overlay, reservedPage1, out string? freeFail1) is not { } freeEdit1)
        {
            return NotWritten(freeFail1);
        }
        if (!work.Apply(freeEdit1))
        {
            return work.NotWritten();
        }
        TableDefinition objects = _catalog.ObjectTable;
        if (SystemTable("MSysACEs", out string? acesFailure) is not { } aces)
        {
            return NotWritten(acesFailure);
        }
        int[] objectIndexes = [.. objects.PhysicalIndexes.Select(i => i.Number)];
        int[] aceIndexes = [.. aces.PhysicalIndexes.Select(i => i.Number)];
        if (!work.Apply(new PageEdit(objects.FirstPage, new TableDefUniqueCountsDelta(objectIndexes, _d), PageRole.Catalog))
            || !work.Apply(new PageEdit(aces.FirstPage, new TableDefUniqueCountsDelta(aceIndexes, _d), PageRole.Catalog)))
        {
            return work.NotWritten();
        }
        return work.Change(_cache, consumedReservedPages: [reservedPage0, reservedPage1]);
    }

    /// <summary>
    /// Draft DAO TableDefs.Append with a duplicate second field (evidence/r-q28-schema-write-open/pair-dao-a-a,
    /// pair-dao-Aa-aA, pair-dao-fe-FE, pair-dao-nfc-nfd, pair-dao-ae-lig, pair-dao-sz-ss): ACE commits the 1-field
    /// table (TableDef page, map page, MSysObjects row with field 0's inline LvProp, and 2 MSysACEs rows), then
    /// immediately drops it in a second commit (marking TableDef kind 0x08, deleting the map rows, MSysObjects row
    /// and MSysACEs rows, queueing TableDef and map pages in ReleasedAtClose so Close frees them in page 1 as commit 3),
    /// and returns 3191 from DAO.TableDef.
    /// </summary>
    private SchemaOutcome CreateTableDaoDuplicateRollback(TransactionCoordinator workspace, CreateTableRequest request, ulong dateCreateBits, ulong dateUpdateBits, SchemaRefusal refused)
    {
        if (workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "DAO TableDefs.Append with duplicate field inside BeginTrans: not recorded (task 4nfc)"), default, _pageCount);
        }
        CreateTableRequest firstOnly = request with { Fields = [request.Fields[0]] };
        byte[] firstLvProp = PropertyBlob.Encode([new PropertyMap(PropertySectionKind.ColumnValues, request.Fields[0].Name, [DaoFieldRequired])]);
        if (firstLvProp.Length > LongValuePlan.InlinePayloadMax)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"DAO TableDefs.Append with duplicate field '{request.Fields[0].Name}' LvProp ({firstLvProp.Length} bytes) exceeds inline payload limit"), default, _pageCount);
        }
        ulong extent = _pageCount;
        uint tdefPage = 0;
        uint mapPage = 0;
        RowId objectRow = default;
        List<RowId> aceRows = [];
        AcceptOutcome createStep = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileCreateTable(p, firstOnly, preparedFk: null, dateCreateBits, dateUpdateBits, firstLvProp, firstDaoStep: null, out tdefPage, out mapPage, out objectRow, out aceRows, out extent));
        if (!Published(createStep))
        {
            return new SchemaOutcome(null, createStep, _pageCount);
        }
        ulong published = extent;
        AcceptOutcome dropStep = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileDropCreatedTable(p, tdefPage, mapPage, objectRow, aceRows, published));
        if (!Published(dropStep))
        {
            string why = dropStep.Detail ?? dropStep.Error?.Describe() ?? dropStep.Open.ToString();
            return new SchemaOutcome(
                null,
                createStep with
                {
                    Error = dropStep.Error,
                    Open = dropStep.Open == MutationOpen.None && dropStep.Error is null ? MutationOpen.Publication : dropStep.Open,
                    Detail = $"DAO TableDefs.Append of {request.Name} (duplicate field 3191 rollback): drop commit failed after the 1-field table was published: {why}",
                },
                Math.Max(published, _cache.KnownExtentPages),
                PublishedAny: true);
        }
        return new SchemaOutcome(refused, dropStep, extent, PublishedAny: true);
    }

    private SchemaOutcome CreateTableDaoGuidAutoIncrRollback(
        TransactionCoordinator workspace,
        CreateTableRequest request,
        ulong dateCreateBits,
        ulong dateUpdateBits,
        IReadOnlyList<uint> sessionReserved,
        SchemaRefusal refused)
    {
        if (workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "DAO TableDefs.Append with GUID AutoIncr inside BeginTrans is not recorded"), default, _pageCount);
        }
        CreateTableRequest firstOnly = request with { Fields = [request.Fields[0]] };
        byte[] firstLvProp = PropertyBlob.Encode([new PropertyMap(PropertySectionKind.ColumnValues, request.Fields[0].Name, [DaoFieldRequired])]);
        if (firstLvProp.Length > LongValuePlan.InlinePayloadMax)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"DAO TableDefs.Append with GUID AutoIncr field '{request.Fields[0].Name}' LvProp ({firstLvProp.Length} bytes) exceeds inline payload limit"), default, _pageCount);
        }
        bool reserveExtent = !workspace.IsExclusiveSession(_cache)
            && !workspace.HasGlobalMapAllocationOrReservation(_cache)
            && sessionReserved.Count == 0;
        ulong extent = _pageCount;
        uint tdefPage = 0;
        uint mapPage = 0;
        RowId objectRow = default;
        List<RowId> aceRows = [];
        AcceptOutcome createStep = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileCreateTable(
                p,
                firstOnly,
                preparedFk: null,
                dateCreateBits,
                dateUpdateBits,
                firstLvProp,
                firstDaoStep: null,
                out tdefPage,
                out mapPage,
                out objectRow,
                out aceRows,
                out extent,
                sessionReserved: sessionReserved,
                useSessionExtentReservation: reserveExtent));
        if (!Published(createStep))
        {
            return new SchemaOutcome(null, createStep, _pageCount);
        }
        ulong published = extent;
        AcceptOutcome dropStep = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileDropCreatedTable(p, tdefPage, mapPage, objectRow, aceRows, published));
        if (!Published(dropStep))
        {
            string why = dropStep.Detail ?? dropStep.Error?.Describe() ?? dropStep.Open.ToString();
            return new SchemaOutcome(
                null,
                createStep with
                {
                    Error = dropStep.Error,
                    Open = dropStep.Open == MutationOpen.None && dropStep.Error is null ? MutationOpen.Publication : dropStep.Open,
                    Detail = $"DAO TableDefs.Append of {request.Name} (GUID AutoIncr 3001 rollback): drop commit failed after the 1-field table was published: {why}",
                },
                Math.Max(published, _cache.KnownExtentPages),
                PublishedAny: true);
        }
        return new SchemaOutcome(refused, dropStep, extent, PublishedAny: true);
    }

    private SchemaOutcome CreateTableDaoCalculatedRollback(
        TransactionCoordinator workspace,
        CreateTableRequest request,
        ulong dateCreateBits,
        ulong dateUpdateBits,
        IReadOnlyList<uint> sessionReserved,
        SchemaRefusal refused)
    {
        if (workspace.Depth > 0 || request.RuleBinder is null)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "DAO TableDefs.Append failing 3859 outside depth 0 is not recorded"), default, _pageCount);
        }
        if (workspace.TryPeekDeferredCatalogCommit(_cache, out _))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "DAO TableDefs.Append failing 3859 while a deferred catalog commit is pending is not recorded (2cc45b2b5b.a1)"), default, _pageCount);
        }
        ValidateCalculatedFields(request, Spec(request, 0), request.RuleBinder, out int badIdx);
        if (badIdx < 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "DAO TableDefs.Append failing 3859 has no failing calculated field index"), default, _pageCount);
        }
        if (badIdx == 0)
        {
            if (!workspace.IsExclusiveSession(_cache) || request.AllIndexes.Count > 0 || request.ForeignKey is not null)
            {
                return new SchemaOutcome(new SchemaRefusal(null, "DAO TableDefs.Append failing 3859 on field 0 in a shared/indexed/FK session has no kept-page rollback record"), default, _pageCount);
            }
            // evidence/r-q61-ready-gate/calc-excl-and-eval-errors-accdb (2cc45b2b5b.a1, calc-excl-bad0.accdb and CDbad0b):
            // exclusive field-0 3859 writes a 0-field TableDef + Map with LvProp=null (+1) and immediately drops it
            // without queueing ReleasedAtClose (+1 drop -> +2 total commits on 0xE00, 0 at Close).
            bool hadPriorGlobalMap = workspace.HasGlobalMapAllocationOrReservation(_cache);
            CreateTableRequest zeroField = request with { Fields = [], RuleBinder = null };
            uint zTdef = 0;
            uint zMap = 0;
            RowId zObj = default;
            List<RowId> zAces = [];
            ulong zExtent = _pageCount;
            AcceptOutcome zCreate = workspace.AcceptSchemaChange(
                _cache,
                ObjectSemantics,
                p => CompileCreateTable(
                    p,
                    zeroField,
                    preparedFk: null,
                    dateCreateBits,
                    dateUpdateBits,
                    initialLvProp: null,
                    firstDaoStep: null,
                    out zTdef,
                    out zMap,
                    out zObj,
                    out zAces,
                    out zExtent,
                    sessionReserved: sessionReserved,
                    useSessionExtentReservation: false));
            if (!Published(zCreate))
            {
                return new SchemaOutcome(null, zCreate, _pageCount);
            }
            ulong zPublished = zExtent;
            AcceptOutcome zDrop = workspace.AcceptSchemaChange(
                _cache,
                ObjectSemantics,
                p => CompileDropCreatedTable(p, zTdef, zMap, zObj, zAces, zPublished, queueReleasedAtClose: false));
            if (Published(zDrop) && !hadPriorGlobalMap)
            {
                workspace.ClearAllocatedGlobalMapForImmediateDrop(_cache);
            }
            return Published(zDrop)
                ? new SchemaOutcome(refused, zDrop, zExtent, PublishedAny: true)
                : new SchemaOutcome(null, zDrop, Math.Max(zPublished, _cache.KnownExtentPages), PublishedAny: true);
        }
        if (badIdx == 1
            && request.Fields[0].Expression is null
            && request.Fields[0].Type == NewFieldType.Long
            && !request.Fields[0].Required
            && !request.Fields[0].AllowZeroLength
            && request.Fields[0].DefaultValue is null
            && request.Fields[0].ValidationRule is null
            && request.AllIndexes.Count == 0)
        {
            return CreateTableDaoGuidAutoIncrRollback(workspace, request, dateCreateBits, dateUpdateBits, sessionReserved, refused);
        }
        NewField[] prefix = [.. request.Fields.Take(badIdx)];
        if (prefix.Any(f => f.Expression is not null || f.Type is NewFieldType.Memo or NewFieldType.Ole) || request.AllIndexes.Count > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"DAO TableDefs.Append failing 3859 at field index {badIdx} with calculated/LVAL/indexed prefix is not recorded"), default, _pageCount);
        }
        CreateTableRequest prefixRequest = request with { Fields = prefix, RuleBinder = null };
        List<DaoPropertyStep> prefixSteps = BuildDaoPropertySteps(prefixRequest.Fields);
        byte[]? prefixLvProp = prefixSteps.Count > 0 ? PropertyBlob.Encode(prefixSteps[^1].Names, prefixSteps[^1].Maps) : null;
        if (prefixLvProp is { Length: > LongValuePlan.InlinePayloadMax })
        {
            // Run multi-step prefix creation followed by drop when prefix LvProp spills to LVAL (r-q64 calc-excl-multiprefix-rollback-accdb / calc-dependency-accdb).
            SchemaOutcome created = CreateTableCore(workspace, prefixRequest, dateCreateBits, dateUpdateBits, acceptsError: null, allowExclusiveMultiFieldRollbackPrefix: true, suppressDeferredTableDefAppend: true);
            if (!created.Succeeded)
            {
                return created;
            }
            ulong extentAfterCreate = Math.Max(created.ExtentPages, _cache.KnownExtentPages);
            CatalogSnapshot? freshCatalog = CatalogBootstrap.Open(_cache, _d, extentAfterCreate, out CatalogFailure? catFail, readProperties: false);
            if (freshCatalog is null)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"DAO TableDefs.Append failing 3859 rollback could not reopen catalog: {catFail?.Detail}"), created.Accepted, extentAfterCreate, PublishedAny: true);
            }
            SchemaOutcome dropped = new SchemaWriter(_cache, _d, freshCatalog, extentAfterCreate, _sortOrder, _overlay)
                .DropTable(workspace, new DropTableRequest(request.Name, SchemaRoute.Dao));
            return dropped.Succeeded
                ? new SchemaOutcome(refused, dropped.Accepted, dropped.ExtentPages, PublishedAny: true)
                : dropped;
        }
        bool reserveExtent = !workspace.IsExclusiveSession(_cache)
            && !workspace.HasGlobalMapAllocationOrReservation(_cache)
            && sessionReserved.Count == 0;
        uint tdefPage = 0;
        uint mapPage = 0;
        RowId objectRow = default;
        List<RowId> aceRows = [];
        ulong extent = _pageCount;
        AcceptOutcome createStep = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileCreateTable(
                p,
                prefixRequest,
                preparedFk: null,
                dateCreateBits,
                dateUpdateBits,
                prefixLvProp,
                firstDaoStep: null,
                out tdefPage,
                out mapPage,
                out objectRow,
                out aceRows,
                out extent,
                sessionReserved: sessionReserved,
                useSessionExtentReservation: reserveExtent));
        if (!Published(createStep))
        {
            return new SchemaOutcome(null, createStep, _pageCount);
        }
        ulong published = extent;
        AcceptOutcome dropStep = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileDropCreatedTable(p, tdefPage, mapPage, objectRow, aceRows, published));
        return Published(dropStep)
            ? new SchemaOutcome(refused, dropStep, extent, PublishedAny: true)
            : new SchemaOutcome(null, dropStep, Math.Max(published, _cache.KnownExtentPages), PublishedAny: true);
    }

    /// <summary>
    /// CREATE [UNIQUE] INDEX on an existing table, empty or populated, with or without existing indexes or LVAL columns
    /// (evidence/r-q11-ddl-closure/create-then-index, evidence/r-q21-ddl-types/ix-*,
    /// evidence/r-q34-ddl-sweep/ix-cat1b-*, ix-nonuq-rows-*, uqix-*, evidence/r-q43-schema-lval-index/ix-lval-*):
    /// allocate the index leaf, add the index's map to
    /// the table's map page (its next row, after the table's owned/free maps, any existing index maps, and any LVAL
    /// column maps), populate the single uncompressed leaf over existing rows through the one ISAM index writer
    /// (<see cref="IndexEntryInsert"/>), rewrite the TableDef keeping physical indexes and 12-byte stats blocks in
    /// creation order (with stats <c>(entries, distinct, 0)</c> for a bulk-built index) and inserting the logical index
    /// in General Legacy (<c>1033/0</c>) name order while keeping its creation-order <c>LogicalNumber</c>, and set the
    /// table's MSysObjects <c>DateUpdate</c> to <paramref name="dateUpdateBits"/>.
    /// </summary>
    public SchemaOutcome CreateIndex(TransactionCoordinator workspace, CreateIndexRequest request, ulong dateUpdateBits, Func<int, bool>? acceptsError = null, bool fromDraftTableCreate = false)
    {
        if (FileRefusal(allowJet4Mdb: true, out bool isJet4Mdb) is { } file)
        {
            return new SchemaOutcome(file, default, _pageCount);
        }
        if (workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "CREATE INDEX inside BeginTrans is not recorded (evidence/r-q11-ddl-closure, r-q21-ddl-types, r-q34-ddl-sweep)"), default, _pageCount);
        }
        if (HasPendingCatalogCloseEdits(workspace))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "CreateIndex while deferred RenameIndex/SetTableAttributes Close edits are pending is not recorded"), _pageCount);
        }
        if (request.Route is not (SchemaRoute.Sql or SchemaRoute.Ado or SchemaRoute.Dao))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"CREATE INDEX on {request.Route} route (only SQL, ADO, and DAO Indexes.Append are recorded: r-q11, r-q21-ddl-types, r-q34-ddl-sweep, r-q52-ddl-make-domain)"), default, _pageCount);
        }
        if (isJet4Mdb && request.Route == SchemaRoute.Ado)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "CREATE INDEX on a Jet 4 MDB via ADO is not recorded (only DAO/SQL is recorded: evidence/r-q34-ddl-sweep/*-mdb-dao)"), default, _pageCount);
        }
        if (FindTable(request.Table) is not { } entry)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"CREATE INDEX on {request.Table}, which the catalog does not list (ACE's refusal is not recorded)"), default, _pageCount);
        }
        if (CatalogObjectClassifier.IsHiddenComplexTableEntry(entry))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"CREATE INDEX on hidden complex backing table '{entry.Name}' is not recorded (BUG-CRB-061)"), default, _pageCount);
        }
        if (Table(entry, out string? failure) is not { } table)
        {
            return new SchemaOutcome(new SchemaRefusal(null, failure), default, _pageCount);
        }
        NewIndex index = request.Index;
        if (request.Route == SchemaRoute.Dao)
        {
            if (index.Fields.Count == 0)
            {
                return new SchemaOutcome(new SchemaRefusal(3264, null), default, _pageCount);
            }
            if (!IsValidName(index.Name))
            {
                return new SchemaOutcome(new SchemaRefusal(3125, null), default, _pageCount);
            }
            if (index.PrimaryKey && index.IgnoreNull)
            {
                // evidence/r-q60-ready-gate/dao-indexes-flags-and-nonindexable-accdb (TE3 IX_PrimIgn: Primary=-1, IgnoreNulls=-1):
                // ACE coerces Primary + IgnoreNulls to Primary=0, Unique=-1, Required=-1, IgnoreNulls=-1 (flags=0x8B, IndexType=0x00).
                index = index with { PrimaryKey = false, Unique = true, DisallowNull = true };
            }
        }
        if (index.IsGeneratedName && isJet4Mdb)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "ALTER TABLE ADD PRIMARY KEY unnamed constraint in a Jet 4 MDB is not recorded (161c1bec14.a1 records CREATE TABLE only)"), default, _pageCount);
        }
        if (ExistingIndexesRefusal(table, index, request.Route) is { } existingRefusal)
        {
            return new SchemaOutcome(existingRefusal, default, _pageCount);
        }
        if (IndexRefusal(index, [.. table.Columns.Select(c => (c.Name, c.TypeCode, c.CalculatedResultType is not null || ScalarCodecs.IsCalculated(c, _d.Payload), c.TypeCode == NativeTypes.Text && c.IsFixed))], allowText: true, allowExtendedCreateIndexTypes: true, route: request.Route) is { } invalid)
        {
            return new SchemaOutcome(invalid, default, _pageCount);
        }
        if (isJet4Mdb && index.Fields.Count == 3 && index.Unique)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "3-column SQL UNIQUE Long CREATE INDEX on Jet 4 MDB is not recorded (evidence/r-q58-ready-gate/ddl-create-table-multi-notnull-lvprop-accdb records ACCDB only)"), default, _pageCount);
        }
        bool isExtendedKeyType = false;
        bool isAccdbOnlyExtendedKeyType = false;
        bool hasNonMemoExtendedKeyType = false;
        bool hasNonDateTimeExtendedKeyType = false;
        bool hasNonDoubleExtendedKeyType = false;
        bool hasNonCurrencyExtendedKeyType = false;
        string[] tableColNames = [.. table.Columns.Select(c => c.Name)];
        foreach (string fieldName in index.Fields)
        {
            if (TryMatchFieldName(fieldName, tableColNames, out int colIdx, out _) && colIdx >= 0)
            {
                byte tc = table.Columns[colIdx].TypeCode;
                if (tc is NativeTypes.Double or NativeTypes.DateTime or NativeTypes.Guid or NativeTypes.Memo
                    or NativeTypes.Numeric or NativeTypes.Binary or NativeTypes.BigInt or NativeTypes.ExtendedDateTime
                    or NativeTypes.Currency)
                {
                    isExtendedKeyType = true;
                    if (tc != NativeTypes.Memo)
                    {
                        hasNonMemoExtendedKeyType = true;
                    }
                    if (tc != NativeTypes.DateTime)
                    {
                        hasNonDateTimeExtendedKeyType = true;
                    }
                    if (tc != NativeTypes.Double)
                    {
                        hasNonDoubleExtendedKeyType = true;
                    }
                    if (tc != NativeTypes.Currency)
                    {
                        hasNonCurrencyExtendedKeyType = true;
                    }
                    if (tc is NativeTypes.BigInt or NativeTypes.ExtendedDateTime)
                    {
                        isAccdbOnlyExtendedKeyType = true;
                    }
                }
            }
        }
        if (!hasNonCurrencyExtendedKeyType && isExtendedKeyType && (isJet4Mdb || request.Route != SchemaRoute.Sql || index.Unique || index.PrimaryKey || index.DisallowNull || index.IgnoreNull))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"CREATE INDEX on Currency with {(isJet4Mdb ? "Jet 4 MDB" : $"{request.Route}/Unique/Primary/DisallowNull/IgnoreNull")} is not recorded (3b32fa1655.a1 records shared ACCDB SQL non-unique DESC only)"), default, _pageCount);
        }
        bool isSingleAscDaoAccdb = request.Route == SchemaRoute.Dao
            && !isJet4Mdb
            && index.Fields.Count == 1
            && !(index.Descending is { Count: > 0 } && index.Descending[0])
            && !index.PrimaryKey
            && !index.DisallowNull;
        // evidence/r-q75-lab-ready-gate/createquerydef-params-joins-groupby-accdb (0d71580177.a1):
        // DAO Indexes.Append admits non-unique ASC DateTime (IX_A_Dt, Flags=0x80) and Unique+IgnoreNulls ASC Double (UX_A_Weight, Flags=0x83) on ACCDB.
        bool allowedDaoExtendedAccdb = isSingleAscDaoAccdb
            && ((!hasNonMemoExtendedKeyType && !index.Unique)
                || (!hasNonDateTimeExtendedKeyType && !index.Unique && !index.IgnoreNull)
                || (!hasNonDoubleExtendedKeyType && index.Unique && index.IgnoreNull));
        if (isExtendedKeyType && request.Route != SchemaRoute.Sql && !allowedDaoExtendedAccdb)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"CREATE INDEX via {request.Route} on extended key type is not recorded (evidence/r-q44, r-q47, r-q49, r-q51 record DAO/SQL only)"), default, _pageCount);
        }
        if (isAccdbOnlyExtendedKeyType && isJet4Mdb)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "CREATE INDEX on BigInt or DateTime2 on Jet 4 MDB is not valid (ACCDB-only types)"), default, _pageCount);
        }
        if (table.LongValueMaps.Count > 0 && request.Route == SchemaRoute.Ado)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "CREATE INDEX via ADO on a table with LVAL column(s) is not recorded (only DAO/SQL is recorded: evidence/r-q21-ddl-types/ix-on-table-with-memo, evidence/r-q43-schema-lval-index/ix-lval-*)"), default, _pageCount);
        }
        if (index.Fields.Count == 2
            && !hasNonDateTimeExtendedKeyType
            && isExtendedKeyType
            && table.RowCount > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"CREATE INDEX '{index.Name}' on populated 2-column (Text, DateTime DESC) table '{entry.Name}' is not recorded (r-cplx-rebuild/create-rb-rich2-* creates IX_Parent_Name_Born on an empty table)"), default, _pageCount);
        }
        if (isJet4Mdb && table.RowCount > 0 && request.Route != SchemaRoute.Dao && !isExtendedKeyType
            && index.Descending is not null && index.Descending.Any(d => d)
            && (request.Route != SchemaRoute.Sql || index.Unique || index.PrimaryKey || index.DisallowNull || index.IgnoreNull))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "CREATE INDEX with Long/Text DESC on a populated Jet 4 MDB table (ADO or SQL UNIQUE/PRIMARY/DISALLOW NULL/IGNORE NULL) is not recorded (evidence/r-q52-ddl-make-domain/dao-idx-populated-mdb; evidence/r-q56-dao-ddl-props/ddl-create-idx-desc-rows-mdb)"), default, _pageCount);
        }
        // evidence/r-q52-ddl-make-domain/dao-idx-delete-accdb, dao-idx-delete-mdb (IX_Alias sharing IX_K);
        // evidence/r-q56-dao-ddl-props/dao-idx-append-exclusive-accdb:
        // when DAO Indexes.Append adds a non-PK index with identical columns, sort directions, and physical flags to an
        // existing physical index, ACE aliases that physical index (adds only a LogicalIndex entry, 0 pages allocated).
        // Attached DAO Indexes.Append commits with ACE's lazy burst window (R-TXN-1 TXN-FLUSH-BEHIND: +1 when no active
        // burst or >= 1.0 s after an earlier SQL DML/burst commit, +0 within < 0.5 s of the preceding write).
        DeferredCatalogCommitKind? allowedNoOpTableDef = AllowedNoOpTableDef(workspace, !fromDraftTableCreate && request.Route == SchemaRoute.Dao);
        if (request.Route == SchemaRoute.Dao && !index.PrimaryKey
            && TryFindMatchingPhysicalIndex(table, index, out int aliasedPhysicalNumber))
        {
            bool aliasBurstCommit = !fromDraftTableCreate;
            AcceptOutcome aliasAccepted = workspace.AcceptSchemaChange(
                _cache,
                ObjectSemantics,
                p => CompileCreateAliasedIndex(p, entry, table, index, (uint)aliasedPhysicalNumber, dateUpdateBits),
                allowPendingDeferredKind: allowedNoOpTableDef,
                commitMode: aliasBurstCommit ? CommitMode.LazyBurst : CommitMode.Immediate);
            if (Published(aliasAccepted) && allowedNoOpTableDef is not null)
            {
                workspace.ClearDeferredCatalogCommit(_cache);
            }
            return new SchemaOutcome(null, aliasAccepted, _pageCount, PublishedAny: Published(aliasAccepted));
        }
        if (!BuildIndexLeaf(table, index, out byte[] leafBytes, out List<byte[]>? sortedEntries, out uint entryCount, out uint uniqueEntryCount, out bool duplicateUnique, out bool duplicateMemoUnique, out bool nullInDisallowOrPrimary, out string? buildFailure))
        {
            if (duplicateMemoUnique)
            {
                // evidence/r-q44-ddl-alter-types/ixtype-memo-rows-accdb-dao (a1 & a2) and ixtype-memo-rows-mdb-dao:
                // CREATE UNIQUE INDEX on a Memo column with colliding 255-char prefixes fails 3022 after two page-0
                // counter commits (0xE02 +2), leaving every other page untouched.
                if (acceptsError is not null && !acceptsError(3022))
                {
                    return new SchemaOutcome(new SchemaRefusal(3022, null), default, _pageCount, PublishedAny: false);
                }
                for (int step = 0; step < 2; step++)
                {
                    (MutationOpen counterOpen, string? counterDetail) = workspace.PublishCounterCommit(_cache);
                    if (counterOpen != MutationOpen.None)
                    {
                        return new SchemaOutcome(
                            null,
                            new AcceptOutcome(
                                false,
                                null,
                                counterOpen,
                                $"CREATE UNIQUE INDEX Memo duplicate 3022 rollback: page-0 counter commit {step + 1} of 2 failed: {counterDetail ?? counterOpen.ToString()}"),
                            _pageCount,
                            PublishedAny: step > 0);
                    }
                }
                return new SchemaOutcome(new SchemaRefusal(3022, null), default, _pageCount, PublishedAny: true);
            }
            if ((duplicateUnique || nullInDisallowOrPrimary)
                && request.Route is SchemaRoute.Sql or SchemaRoute.Dao
                && !workspace.IsExclusiveSession(_cache))
            {
                int errNum = nullInDisallowOrPrimary ? 3058 : 3022;
                IReadOnlyList<uint> priorRolledBack = workspace.PendingRolledBackPages(_cache);
                IReadOnlyList<uint> failReserved = workspace.SessionReservedPages(_cache);
                bool reserveExtent = !workspace.HasGlobalMapAllocationOrReservation(_cache) && failReserved.Count == 0;
                if (request.Route == SchemaRoute.Dao)
                {
                    if (reserveExtent)
                    {
                        // evidence/r-q52-ddl-make-domain/dao-idx-errors-accdb, dao-idx-errors-mdb (UX_U_Dup 3022):
                        // first global-map activity in the session reserves a 32-page page-1 extent (+1 on 0xE02)
                        // and consumes 1 rolled-back page (released at Close, +1 on 0xE02 -> +2 total).
                        if (acceptsError is not null && !acceptsError(errNum))
                        {
                            return new SchemaOutcome(new SchemaRefusal(errNum, null), default, _pageCount, PublishedAny: false);
                        }
                        List<uint> newlyRolledBack = [];
                        AcceptOutcome rollbackStep = workspace.AcceptSchemaChange(
                            _cache,
                            ObjectSemantics,
                            p => CompileRelationMismatch3368Rollback(p, priorRolledBack, failReserved, reserveExtent: true, pagesToRollBack: 1, newlyRolledBack));
                        if (!Published(rollbackStep))
                        {
                            return new SchemaOutcome(null, rollbackStep, _pageCount);
                        }
                        workspace.SetPendingRolledBackPages(_cache, newlyRolledBack);
                        return new SchemaOutcome(new SchemaRefusal(errNum, null), rollbackStep, _pageCount, PublishedAny: true);
                    }
                    if (failReserved.Count > 0)
                    {
                        // evidence/r-q54-excl-ddl-ix-cmd/ix-unique-dup-3022-bytes-accdb, ix-unique-dup-3022-bytes-mdb
                        // (after-dao-3022 -> after-disallow-null-fail), and dao-idx-errors-* (IX_U_Req 3058 after UX_U_Dup):
                        // when a 32-page session extent is already reserved, DAO Indexes.Append 3022/3058 writes 0 bytes
                        // immediately (+0 on 0xE02) and queues 1 more reserved page in PendingRolledBackPages to be
                        // flushed on the next SQL failure or Close.
                        if (acceptsError is not null && !acceptsError(errNum))
                        {
                            return new SchemaOutcome(new SchemaRefusal(errNum, null), default, _pageCount, PublishedAny: false);
                        }
                        uint? nextReserved = null;
                        foreach (uint pg in failReserved)
                        {
                            if (!priorRolledBack.Contains(pg))
                            {
                                nextReserved = pg;
                                break;
                            }
                        }
                        if (nextReserved is not uint consumed)
                        {
                            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, $"DAO Indexes.Append {errNum} rollback exhausted the 32-page session extent reservation (not recorded)"), _pageCount);
                        }
                        workspace.SetPendingRolledBackPages(_cache, [.. priorRolledBack, consumed]);
                        return new SchemaOutcome(new SchemaRefusal(errNum, null), default, _pageCount, PublishedAny: false);
                    }
                }
                if (reserveExtent || priorRolledBack.Count > 0)
                {
                    // r-q57-ready-gate/idx-disallow-null-3058-accdb (df99dec5f1): fresh ACCDB DISALLOW NULL runs
                    // CompileRelationMismatch3368Rollback (32-page extent reservation + 1 rolled-back page + 0xE02 +1).
                    // Fresh PRIMARY (ACCDB/MDB) and fresh Jet 4 MDB DISALLOW NULL remain refused.
                    if (nullInDisallowOrPrimary && (index.PrimaryKey || (isJet4Mdb && reserveExtent)))
                    {
                        string detail = index.PrimaryKey
                            ? $"{index.Name}: existing Null row in PRIMARY index in this session state is not recorded (r-q50-jk44-ddl-vis/ddl-index-disallow-primary-rows-accdb and ddl-index-disallow-primary-rows-mdb record 0-byte 3058 after prior global-map activity)"
                            : $"{index.Name}: fresh-session Jet 4 MDB DISALLOW NULL 3058 rollback is not recorded (r-q57-ready-gate/idx-disallow-null-3058-accdb records ACCDB; r-q54-excl-ddl-ix-cmd/ix-unique-dup-3022-bytes-mdb records post-reservation MDB DISALLOW NULL 3058)";
                        return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, detail), _pageCount);
                    }
                    if (acceptsError is not null && !acceptsError(errNum))
                    {
                        return new SchemaOutcome(new SchemaRefusal(errNum, null), default, _pageCount, PublishedAny: false);
                    }
                    if (!reserveExtent
                        && failReserved.Count == 0
                        && priorRolledBack.Count > 0
                        && nullInDisallowOrPrimary
                        && !index.Unique
                        && !isJet4Mdb
                        && !workspace.IsExclusiveSession(_cache)
                        && workspace.Depth == 0
                        && request.Route == SchemaRoute.Sql
                        && !index.PrimaryKey
                        && priorRolledBack.All(pg => pg < _pageCount))
                    {
                        // R-CURSOR-1 / R-FMT-2 (evidence/r-q78-dao-inproc-ready-gate/index-null-sorts-after-dup-uxd-pages
                        // a1f032bc49.a1; evidence/r-q2-cursor-dao/index-null-sorts-after-duplicate call 44):
                        // When all pages of the interior block have been consumed (e.g. UxA -> UxB -> UxC -> UxD),
                        // UxD frees the final rolled-back page (+1 on 0xE02, restoring the block) and then re-reserves
                        // the same interior block (+1 on 0xE02, consuming 1 rolled-back page) and marks an extra Close
                        // commit (+2 total on Close when returning all block pages).
                        AcceptOutcome freeStep = workspace.AcceptSchemaChange(
                            _cache,
                            ObjectSemantics,
                            p => CompileRelationMismatch3368Rollback(p, priorRolledBack, [], reserveExtent: false, pagesToRollBack: 0, []));
                        if (!Published(freeStep))
                        {
                            return new SchemaOutcome(null, freeStep, _pageCount);
                        }
                        workspace.RemoveReleasedAtClose(_cache, priorRolledBack);
                        workspace.SetPendingRolledBackPages(_cache, []);
                        workspace.ClearExhaustedExtentReservation(_cache);

                        List<uint> reReservedRolledBack = [];
                        AcceptOutcome reReserveStep = workspace.AcceptSchemaChange(
                            _cache,
                            ObjectSemantics,
                            p => CompileRelationMismatch3368Rollback(p, [], [], reserveExtent: true, pagesToRollBack: 1, reReservedRolledBack));
                        if (!Published(reReserveStep))
                        {
                            return new SchemaOutcome(null, reReserveStep, _pageCount, PublishedAny: true);
                        }
                        workspace.SetPendingRolledBackPages(_cache, reReservedRolledBack);
                        workspace.MarkCloseCommitRequired(_cache);
                        return new SchemaOutcome(new SchemaRefusal(errNum, null), reReserveStep, _pageCount, PublishedAny: true);
                    }
                    // evidence/r-q54-excl-ddl-ix-cmd/ix-unique-dup-3022-bytes-accdb, r-q54-excl-ddl-ix-cmd/ix-unique-dup-3022-bytes-mdb:
                    // SQL CREATE UNIQUE INDEX (3022, with or without dbFailOnError) and post-reservation WITH DISALLOW NULL (3058)
                    // reserve a 32-page page-1 extent on first activity, consume 1 rolled-back page (flushed on the next
                    // failing statement or Close), and step 0xE02 +1.
                    List<uint> newlyRolledBack = [];
                    AcceptOutcome rollbackStep = workspace.AcceptSchemaChange(
                        _cache,
                        ObjectSemantics,
                        p => CompileRelationMismatch3368Rollback(p, priorRolledBack, failReserved, reserveExtent, pagesToRollBack: 1, newlyRolledBack));
                    if (!Published(rollbackStep))
                    {
                        return new SchemaOutcome(null, rollbackStep, _pageCount);
                    }
                    if (priorRolledBack.Count > 0)
                    {
                        workspace.RemoveReleasedAtClose(_cache, priorRolledBack);
                    }
                    workspace.SetPendingRolledBackPages(_cache, newlyRolledBack);
                    return new SchemaOutcome(new SchemaRefusal(errNum, null), rollbackStep, _pageCount, PublishedAny: true);
                }
                // evidence/r-q50-jk44-ddl-vis/ddl-index-ignore-null-rows-accdb, ddl-index-ignore-null-rows-mdb,
                // ddl-index-disallow-primary-rows-accdb, ddl-index-disallow-primary-rows-mdb:
                // when the session already has an active reservation with 0 pending rolled-back pages, 0-byte 3058 is
                // recorded only for single-column ascending Long PRIMARY / DISALLOW NULL (0-byte 3022 is not recorded).
                if (nullInDisallowOrPrimary
                    && index.Fields.Count == 1
                    && (index.Descending is null || !index.Descending[0])
                    && table.Columns.FirstOrDefault(c => FieldNameLookupClashOf(c.Name, index.Fields[0], _sortOrder, out _) == FieldNameClash.Duplicate)?.TypeCode == NativeTypes.Long)
                {
                    if (acceptsError is not null && !acceptsError(errNum))
                    {
                        return new SchemaOutcome(new SchemaRefusal(errNum, null), default, _pageCount, PublishedAny: false);
                    }
                    return new SchemaOutcome(new SchemaRefusal(errNum, null), default, _pageCount, PublishedAny: false);
                }
            }
            else if ((duplicateUnique || nullInDisallowOrPrimary)
                && request.Route is SchemaRoute.Sql or SchemaRoute.Dao
                && workspace.IsExclusiveSession(_cache)
                && !isJet4Mdb)
            {
                // evidence/r-q61-ready-gate/excl-guid-autoincr-3001-and-ddl-null-indexes-accdb (d4ec3b6579.a1):
                // In an exclusive ACCDB session, 3022 / 3058 after prior global-map activity (UX1) leaves 0 bytes
                // changed (UX_Dup, IX_X2); without prior global-map activity, 3058 writes two page-0 counter commits (+2).
                int errNum = nullInDisallowOrPrimary ? 3058 : 3022;
                if (acceptsError is not null && !acceptsError(errNum))
                {
                    return new SchemaOutcome(new SchemaRefusal(errNum, null), default, _pageCount, PublishedAny: false);
                }
                if (workspace.HasGlobalMapAllocationOrReservation(_cache))
                {
                    return new SchemaOutcome(new SchemaRefusal(errNum, null), default, _pageCount, PublishedAny: false);
                }
                if (nullInDisallowOrPrimary)
                {
                    for (int step = 0; step < 2; step++)
                    {
                        (MutationOpen counterOpen, string? counterDetail) = workspace.PublishCounterCommit(_cache);
                        if (counterOpen != MutationOpen.None)
                        {
                            return new SchemaOutcome(
                                null,
                                new AcceptOutcome(
                                    false,
                                    null,
                                    counterOpen,
                                    $"exclusive CREATE INDEX 3058 rollback: page-0 counter commit {step + 1} of 2 failed: {counterDetail ?? counterOpen.ToString()}"),
                                _pageCount,
                                PublishedAny: step > 0);
                        }
                    }
                    return new SchemaOutcome(new SchemaRefusal(errNum, null), default, _pageCount, PublishedAny: true);
                }
                return new SchemaOutcome(
                    null,
                    new AcceptOutcome(
                        false,
                        null,
                        MutationOpen.Publication,
                        $"{index.Name}: exclusive CREATE UNIQUE INDEX 3022 without prior global-map activity is not recorded (d4ec3b6579.a1 records UX_Dup after UX1)"),
                    _pageCount);
            }
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, buildFailure), _pageCount);
        }
        IReadOnlyList<uint> sessionReserved = workspace.SessionReservedPages(_cache);
        IReadOnlyList<uint> rawPendingRolledBack = (!fromDraftTableCreate
            && request.Route == SchemaRoute.Dao
            && workspace.Depth == 0
            && !workspace.IsExclusiveSession(_cache))
            ? workspace.PendingRolledBackPages(_cache)
            : [];
        IReadOnlyList<uint> absorbRolledBack = rawPendingRolledBack.Count > 0
            && sessionReserved.Count > rawPendingRolledBack.Count
            && rawPendingRolledBack.SequenceEqual(sessionReserved.Take(rawPendingRolledBack.Count))
            ? rawPendingRolledBack
            : [];
        // evidence/r-q50-jk44-ddl-vis/ddl-index-opts-empty-mdb, r-q54-excl-ddl-ix-cmd/ix-existing-nulls-uniq-multi-accdb,
        // r-q54-excl-ddl-ix-cmd/ix-existing-nulls-uniq-multi-mdb, r-q52-ddl-make-domain/dao-idx-empty-accdb,
        // r-q52-ddl-make-domain/dao-idx-populated-accdb, r-q56-dao-ddl-props/ddl-create-idx-desc-rows-mdb,
        // r-q57-ready-gate/idx-bulk-null-unique-counts-accdb:
        // CREATE [UNIQUE / WITH IGNORE NULL / DISALLOW NULL / PRIMARY / DESC / non-unique ACCDB] INDEX and DAO Indexes.Append
        // reserve the 32-page session extent on page 1 on first global-map activity (non-unique SQL MDB DESC proven in r-q56;
        // non-unique SQL ACCDB ASC proven in r-q57 IX_N).
        bool allowFreeInsideExtentForSingleLeafPk =
            !isJet4Mdb
            && !workspace.IsExclusiveSession(_cache)
            && workspace.Depth == 0
            && request.Route == SchemaRoute.Sql
            && index.PrimaryKey;
        bool useSessionExtentReservation =
            workspace.Depth == 0
            && !workspace.IsExclusiveSession(_cache)
            && (request.Route == SchemaRoute.Dao
                || index.IgnoreNull
                || index.DisallowNull
                || index.PrimaryKey
                || ((!isExtendedKeyType || (!isJet4Mdb && request.Route == SchemaRoute.Sql && !index.Unique && (!hasNonDoubleExtendedKeyType || !hasNonCurrencyExtendedKeyType)))
                    && (index.Unique
                        || (request.Route == SchemaRoute.Sql
                            && (!isJet4Mdb || (index.Descending is not null && index.Descending.Any(d => d)))))))
            && !workspace.HasGlobalMapAllocationOrReservation(_cache)
            && sessionReserved.Count == 0;
        bool daoBurstCommit = !fromDraftTableCreate && request.Route == SchemaRoute.Dao;
        ulong extent = _pageCount;
        AcceptOutcome accepted = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileCreateIndex(p, entry, table, index, leafBytes, sortedEntries, entryCount, uniqueEntryCount, dateUpdateBits, sessionReserved, useSessionExtentReservation, out extent, absorbRolledBack, reusableExtentSession: workspace.Depth == 0 && !workspace.IsExclusiveSession(_cache) && workspace.HasReusableExtentSession(_cache), allowFreeInsideExtentForSingleLeafPk: allowFreeInsideExtentForSingleLeafPk),
            allowPendingDeferredKind: allowedNoOpTableDef,
            commitMode: daoBurstCommit ? CommitMode.LazyBurst : CommitMode.Immediate);
        if (Published(accepted) && allowedNoOpTableDef is not null)
        {
            workspace.ClearDeferredCatalogCommit(_cache);
        }
        if (Published(accepted) && absorbRolledBack.Count > 0)
        {
            workspace.RemoveReleasedAtClose(_cache, absorbRolledBack);
            workspace.SetPendingRolledBackPages(_cache, []);
        }
        return new SchemaOutcome(null, accepted, accepted.Accepted ? extent : _pageCount, PublishedAny: Published(accepted));
    }

    /// <summary>
    /// ADO <c>ALTER TABLE ... ADD CONSTRAINT ... CHECK (...)</c> on an empty or populated ACCDB or Jet 4 MDB table
    /// (evidence/r-q34-ddl-sweep/alt-check-empty-accdb-ado, alt-check-empty-mdb-ado, alt-check-rows-accdb-ado,
    /// alt-check-rows-mdb-ado, alt-check-two-accdb-ado; r-q30-sql-check; r-q31-sql-check-2;
    /// evidence/r-q43-schema-lval-index/chk-lvprop-*): in a single commit, update
    /// the table's <c>MSysObjects</c> row (<c>DateUpdate</c> and <c>LvProp</c> holding the object-level
    /// <c>CheckConstraints</c> property merged with any existing <c>ColumnValues</c> / <c>ObjectValues</c> sections,
    /// type <c>0x0C</c>, double-NUL-terminated UTF-16LE pairs through the one shared
    /// <see cref="ApplyObjectProperties"/> writer), then insert a <c>Type = 9</c> <c>MSysObjects</c> row
    /// (<c>Id = 0x80000000</c> then <c>max(negative Id) + 1</c>, <c>ParentId = 0x0F000003</c>,
    /// <c>Flags = 0x10000000</c>, <c>Owner = NULL</c>, inline compressed UTF-16LE <c>Database</c> and <c>Connect</c>,
    /// uncompressed NUL-terminated <c>ForeignName</c>), leaving the table's TableDef and <c>MSysACEs</c> untouched.
    /// </summary>
    public SchemaOutcome AddCheckConstraint(TransactionCoordinator workspace, AddCheckConstraintRequest request, ulong dateCreateBits, ulong dateUpdateBits)
    {
        if (FileRefusal(allowJet4Mdb: true, out bool isJet4Mdb) is { } file)
        {
            return new SchemaOutcome(file, default, _pageCount);
        }
        if (workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "ALTER TABLE ADD CONSTRAINT CHECK inside BeginTrans is not recorded (evidence/r-q34-ddl-sweep/alt-check-*)"), default, _pageCount);
        }
        if (HasPendingCatalogCloseEdits(workspace))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "AddCheckConstraint while deferred RenameIndex/SetTableAttributes/SetFieldOrdinalPosition Close edits are pending is not recorded"), _pageCount);
        }
        if (request.Route != SchemaRoute.Ado)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD CONSTRAINT CHECK on {request.Route} route is not written (DAO fails 3289 without writing: evidence/r-q34-ddl-sweep/alt-check-empty-accdb-dao)"), default, _pageCount);
        }
        if (!IsValidName(request.ConstraintName))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"CHECK constraint name {request.ConstraintName} is invalid"), default, _pageCount);
        }
        if (FindTable(request.Table) is not { } entry)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD CONSTRAINT CHECK on {request.Table}, which the catalog does not list"), default, _pageCount);
        }
        if (CatalogObjectClassifier.IsHiddenComplexTableEntry(entry))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD CONSTRAINT CHECK on hidden complex backing table '{entry.Name}' is not recorded (BUG-CRB-061)"), default, _pageCount);
        }
        if (Table(entry, out string? tableFailure) is not { } table)
        {
            return new SchemaOutcome(new SchemaRefusal(null, tableFailure), default, _pageCount);
        }
        if (!CheckConstraintExpression.TryParse(request.Expression, out CheckConstraintExpression? parsedExpr, out string? exprFailure))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"CHECK constraint '{request.ConstraintName}': {exprFailure}"), default, _pageCount);
        }
        string[] colNames = [.. table.Columns.Select(c => c.Name)];
        if (!TryMatchFieldName(request.ColumnName, colNames, out int colIdx, out string? colUndecided) || colIdx < 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, colUndecided ?? $"CHECK constraint '{request.ConstraintName}' names column '{request.ColumnName}', which table '{entry.Name}' does not have"), default, _pageCount);
        }
        if (!TryMatchFieldName(parsedExpr!.ColumnName, colNames, out int exprColIdx, out string? exprColUndecided) || exprColIdx != colIdx)
        {
            return new SchemaOutcome(new SchemaRefusal(null, exprColUndecided ?? $"CHECK constraint '{request.ConstraintName}' expression column '{parsedExpr.ColumnName}' does not match '{request.ColumnName}'"), default, _pageCount);
        }
        ColumnDescriptor checkedCol = table.Columns[colIdx];
        if ((parsedExpr.LiteralKind == CheckLiteralKind.Long && checkedCol.TypeCode != NativeTypes.Long)
            || (parsedExpr.LiteralKind == CheckLiteralKind.Text && checkedCol.TypeCode != NativeTypes.Text))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"CHECK constraint '{request.ConstraintName}' on {checkedCol.Name} (type 0x{checkedCol.TypeCode:X2}) does not match {parsedExpr.LiteralKind} literal"), default, _pageCount);
        }

        string dbText = $"\u0001{(char)entry.Name.Length}{entry.Name}\u0001{(char)checkedCol.Name.Length}{checkedCol.Name}";
        if (!TryEncodeCompressedLatin1Text(dbText, out byte[]? databasePayload, out string? dbEncodeFail))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"CHECK constraint '{request.ConstraintName}' Database field: {dbEncodeFail}"), default, _pageCount);
        }
        if (databasePayload!.Length > LongValuePlan.InlinePayloadMax)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"CHECK constraint '{request.ConstraintName}' Database field ({databasePayload.Length} bytes) exceeds inline LVAL limit ({LongValuePlan.InlinePayloadMax}): external MSysObjects.Database is not recorded"), default, _pageCount);
        }
        if (!TryEncodeCompressedLatin1Text(parsedExpr.Expression, out byte[]? connectPayload, out string? connectEncodeFail))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"CHECK constraint '{request.ConstraintName}' Connect field: {connectEncodeFail}"), default, _pageCount);
        }
        if (connectPayload!.Length > LongValuePlan.InlinePayloadMax)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"CHECK constraint '{request.ConstraintName}' Connect field ({connectPayload.Length} bytes) exceeds inline LVAL limit ({LongValuePlan.InlinePayloadMax}): external MSysObjects.Connect is not recorded"), default, _pageCount);
        }

        PrivateOverlay? checkOverlay = EffectiveOverlay(workspace);
        ulong checkExtent = EffectiveExtent(checkOverlay);
        if (PrepareCheckConstraintState(
            entry,
            request.ConstraintName,
            parsedExpr,
            isJet4Mdb,
            checkOverlay,
            checkExtent,
            out int nextId,
            out IReadOnlyList<string> explicitNames,
            out PropertyMap[] newPropMaps,
            out bool updatesExistingLvProp,
            out bool hadExistingCheckConstraints) is { } checkRefusal)
        {
            return new SchemaOutcome(checkRefusal, default, _pageCount);
        }

        int publicationsBefore = workspace.Publications.Count;
        if (updatesExistingLvProp && !workspace.NeedsCloseCommit(_cache))
        {
            if (isJet4Mdb && hadExistingCheckConstraints)
            {
                return new SchemaOutcome(
                    new SchemaRefusal(null, $"ALTER TABLE ADD CONSTRAINT CHECK on Jet 4 MDB table '{entry.Name}' adding a subsequent CHECK in a fresh session (updating an existing LVAL page without allocating a new page) is not recorded (only ACCDB is recorded, r-q34-ddl-sweep/alt-check-two-accdb-ado; same-session Jet 4 MDB two-CHECK after CREATE/first CHECK is recorded, r-q31-sql-check-2/mdb-two-checks-za)"),
                    default,
                    _pageCount);
            }
            if (publicationsBefore > 0)
            {
                return new SchemaOutcome(
                    new SchemaRefusal(null, $"ALTER TABLE ADD CONSTRAINT CHECK on table '{entry.Name}' adding a subsequent CHECK in a session that already published a non-allocating write (without a pending Close commit) is not recorded (r-q34-ddl-sweep/alt-check-two-accdb-ado records a fresh session only)"),
                    default,
                    _pageCount);
            }
        }

        IReadOnlyList<uint> sessionReserved = workspace.SessionReservedPages(_cache);
        ulong extent = _pageCount;
        AcceptOutcome accepted = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileAddCheckConstraint(
                p,
                entry,
                request.ConstraintName,
                nextId,
                databasePayload,
                connectPayload,
                explicitNames,
                newPropMaps,
                dateCreateBits,
                dateUpdateBits,
                sessionReserved,
                out extent));
        if (updatesExistingLvProp
            && (!isJet4Mdb || !hadExistingCheckConstraints)
            && workspace.Publisher is not null
            && Published(accepted)
            && !workspace.NeedsCloseCommit(_cache)
            && publicationsBefore == 0)
        {
            // evidence/r-q34-ddl-sweep/alt-check-two-accdb-ado, evidence/r-q43-schema-lval-index/chk-lvprop-azl-*,
            // chk-lvprop-valrule-*, chk-lvprop-table-valrule-accdb, chk-lvprop-notnull-two-accdb: a fresh ACCDB or
            // Jet 4 MDB session that updates an existing MSysObjects.LvProp SingleRow LVAL page (without touching
            // page 1 or queueing ReleasedAtClose) still advances page 0 +3586 by +2 across Execute + Close
            // (03 -> 05, 04 -> 06), whereas a same-session second CHECK after CREATE TABLE / first CHECK
            // (r-q30-sql-check/ord-two-checks-*) advances by +1 because the session already holds a Close commit
            // (NeedsCloseCommit == true -> 00 -> 04 across CREATE + CK_A + CK_B + Close).
            // Like CreateTableSqlAdoDuplicateRollback, PublishCounterCommit emits that second counter commit here;
            // mid-session commit timing between Execute and Close on a non-allocating ADD CONSTRAINT CHECK stays Open.
            (MutationOpen counterOpen, string? counterDetail) = workspace.PublishCounterCommit(_cache);
            if (counterOpen != MutationOpen.None)
            {
                return new SchemaOutcome(
                    null,
                    accepted with
                    {
                        Open = counterOpen,
                        Detail = $"ALTER TABLE ADD CONSTRAINT CHECK on {entry.Name}: second page-0 commit failed after CHECK constraint was published: {counterDetail ?? counterOpen.ToString()}",
                    },
                    extent,
                    PublishedAny: true);
            }
        }
        return new SchemaOutcome(null, accepted, accepted.Accepted ? extent : _pageCount, PublishedAny: Published(accepted));
    }

    /// <summary>
    /// <c>ALTER TABLE ... ADD CONSTRAINT ... FOREIGN KEY (...) REFERENCES ... (...)</c> (SQL route;
    /// evidence/r-q34-ddl-sweep/alt-fk-*) or DAO <c>Relations.Append</c> (DAO route;
    /// evidence/r-q46-dao-ddl-multi/rel-*, evidence/r-q47-bigint-expr-edges/rel-*): inserts the Type 8
    /// <c>MSysObjects</c> relationship row (under container <c>0x0F000003</c>), its two <c>MSysACEs</c> rows
    /// (<see cref="DefaultAdminSecurity.NewRelationshipAces"/>), and <c>MSysRelationships</c> row(s), and for enforced
    /// relationships attaches the parent <c>.r*</c> and child FK indexes (sharing an existing <c>0x81</c> unique index
    /// when <see cref="NewForeignKey.Unique"/> matches it, supporting self-referencing tables, and using session extent
    /// reservation on the DAO route). Refuses DAO errors 3366, 3012, 3011, 3368, and 3201 with ACE's exact side effects.
    /// </summary>
    public SchemaOutcome AddForeignKey(TransactionCoordinator workspace, AddForeignKeyRequest request, ulong dateCreateBits, ulong dateUpdateBits) =>
        AddForeignKey(workspace, request, dateCreateBits, dateUpdateBits, out _);

    public SchemaOutcome AddForeignKey(
        TransactionCoordinator workspace,
        AddForeignKeyRequest request,
        ulong dateCreateBits,
        ulong dateUpdateBits,
        out string? missingTableName)
    {
        missingTableName = null;
        if (FileRefusal(allowJet4Mdb: true, out bool isJet4Mdb) is { } file)
        {
            return new SchemaOutcome(file, default, _pageCount);
        }
        if (workspace.Depth > 1 || (workspace.Depth == 1 && request.Route != SchemaRoute.Dao))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "adding a FOREIGN KEY / Relation inside BeginTrans is not recorded for SQL or nested depth > 1 (evidence/r-q34-ddl-sweep/alt-fk-*, evidence/r-q53-conv-abspos-subq-loc/dao-ddl-begintrans-*)"), default, _pageCount);
        }
        if (HasPendingCatalogCloseEdits(workspace))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "AddForeignKey while deferred RenameIndex/SetTableAttributes/SetFieldOrdinalPosition Close edits are pending is not recorded"), _pageCount);
        }
        if (request.Route is not (SchemaRoute.Sql or SchemaRoute.Dao or SchemaRoute.Ado))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"AddForeignKey on {request.Route} route is not recorded (only DAO/SQL/ADO routes are recorded)"), default, _pageCount);
        }
        if (request.Route == SchemaRoute.Ado && isJet4Mdb)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "ALTER TABLE ADD CONSTRAINT FOREIGN KEY on ADO route is recorded for ACCDB only (evidence/r-q81-ready-gate/alter-table-add-fk-text-column-accdb)"), default, _pageCount);
        }
        NewForeignKey fk = request.ForeignKey;
        bool isDao = request.Route == SchemaRoute.Dao;
        if (isDao && fk.Fields.Count == 0)
        {
            // evidence/r-q46-dao-ddl-multi/rel-errors-accdb, rel-errors-mdb (after-err-nofields),
            // evidence/r-dao-1-err-1/draft-index-relation: 3366 with 0 bytes written.
            return new SchemaOutcome(new SchemaRefusal(3366, null), default, _pageCount);
        }
        if (isDao)
        {
            // Check duplicate relation name (3012, 0 bytes written) and valid name before table existence (3011)
            // (evidence/r-q46-dao-ddl-multi/rel-errors-accdb, rel-errors-mdb: after-err-dup -> 0 bytes).
            if (CheckDuplicateRelationName(fk.Name, out bool isDuplicate, out string? dupFailure) && isDuplicate)
            {
                return new SchemaOutcome(new SchemaRefusal(3012, null), default, _pageCount);
            }
            if (dupFailure is not null)
            {
                return new SchemaOutcome(new SchemaRefusal(null, dupFailure), default, _pageCount);
            }
            if (!IsValidName(fk.Name))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"DAO Relation name '{fk.Name}' is not a valid identifier"), default, _pageCount);
            }
            if (FindTable(fk.ReferencedTable) is null)
            {
                if (workspace.Depth > 0 || (workspace.IsExclusiveSession(_cache) && isJet4Mdb))
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"DAO Relations.Append missing-table 3011 rollback for '{fk.ReferencedTable}' inside BeginTrans or exclusive Jet 4 MDB is not recorded"), default, _pageCount);
                }
                missingTableName = fk.ReferencedTable;
                BufferRelationRollbackCounts(workspace);
                return new SchemaOutcome(new SchemaRefusal(3011, null), default, _pageCount);
            }
            if (FindTable(request.Table) is null)
            {
                if (workspace.Depth > 0 || (workspace.IsExclusiveSession(_cache) && isJet4Mdb))
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"DAO Relations.Append missing-table 3011 rollback for '{request.Table}' inside BeginTrans or exclusive Jet 4 MDB is not recorded"), default, _pageCount);
                }
                missingTableName = request.Table;
                BufferRelationRollbackCounts(workspace);
                return new SchemaOutcome(new SchemaRefusal(3011, null), default, _pageCount);
            }
            if (workspace.Depth > 0 && workspace.IsExclusiveSession(_cache))
            {
                return new SchemaOutcome(new SchemaRefusal(null, "DAO Relations.Append inside BeginTrans on an exclusive session is not recorded (4nfc)"), default, _pageCount);
            }
            if (workspace.Depth > 0 && workspace.TryPeekDeferredCatalogCommit(_cache, out _))
            {
                return new SchemaOutcome(new SchemaRefusal(null, "DAO Relations.Append inside BeginTrans while a deferred catalog commit is pending is not recorded (4nfc)"), default, _pageCount);
            }
            if (workspace.Depth > 0 && workspace.HasPublishedGlobalMapActivity(_cache))
            {
                return new SchemaOutcome(new SchemaRefusal(null, "DAO Relations.Append inside BeginTrans after prior published global-map activity is not recorded (4nfc)"), default, _pageCount);
            }
        }

        if (FindTable(request.Table) is not { } childEntry)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD CONSTRAINT FOREIGN KEY on {request.Table}, which the catalog does not list"), default, _pageCount);
        }
        if (Table(childEntry, out string? childFailure) is not { } childTable)
        {
            return new SchemaOutcome(new SchemaRefusal(null, childFailure), default, _pageCount);
        }
        if (isDao && childTable.LongValueMaps.Count > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"adding a DAO Relation on child table '{childEntry.Name}' with Memo/Ole columns is not recorded (evidence/r-q46-dao-ddl-multi/rel-*)"), default, _pageCount);
        }
        (string Name, byte TypeCode, bool IsAutoNumber)[] childCols = [.. childTable.Columns.Select(c => (c.Name, c.TypeCode, c.IsAutoNumber))];
        if (PrepareForeignKeyState(childEntry.Name, childTable, childCols, fk, isAlterTable: true, request.Route, out PreparedForeignKey? prepared) is { } fkRefusal)
        {
            if (isDao && fkRefusal.Error == 3368)
            {
                if (workspace.Depth > 0 || (workspace.IsExclusiveSession(_cache) && isJet4Mdb))
                {
                    return new SchemaOutcome(new SchemaRefusal(null, "DAO Relations.Append type-mismatch 3368 rollback inside BeginTrans or exclusive Jet 4 MDB is not recorded"), default, _pageCount);
                }
                return EmitRelation3368Rollback(workspace, fkRefusal);
            }
            if (isDao && fkRefusal.Error == 3201)
            {
                if (workspace.Depth > 0 || (workspace.IsExclusiveSession(_cache) && isJet4Mdb))
                {
                    return new SchemaOutcome(new SchemaRefusal(null, "DAO Relations.Append orphan-row 3201 rollback inside BeginTrans or exclusive Jet 4 MDB is not recorded"), default, _pageCount);
                }
                return EmitRelation3201Rollback(workspace, fkRefusal);
            }
            return new SchemaOutcome(fkRefusal, default, _pageCount);
        }

        bool publishedAny = false;
        if (TryFlushPendingQueryDef(workspace, out bool flushedQueryDef, out SchemaOutcome? qdFlushFail))
        {
            return qdFlushFail!.Value;
        }
        publishedAny |= flushedQueryDef;
        if (isDao)
        {
            // evidence/r-q47-bigint-expr-edges/rel-mismatch-3368-accdb, rel-mismatch-3368-mdb (after-l2t-ne-live):
            // a succeeding Relations.Append after earlier 3368 failure(s) first frees the prior 2 rolled-back pages in
            // page 1 (+1 commit) before publishing the new relation (+1 commit, +2 total).
            IReadOnlyList<uint> pendingRolledBack = workspace.PendingRolledBackPages(_cache);
            if (pendingRolledBack.Count > 0)
            {
                if (workspace.Depth > 0)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, "DAO Relations.Append inside BeginTrans with pending rolled-back pages from an earlier 3368 failure is not recorded (4nfc)"), default, _pageCount, PublishedAny: publishedAny);
                }
                AcceptOutcome freeOutcome = workspace.AcceptSchemaChange(
                    _cache,
                    ObjectSemantics,
                    p => CompileFreePagesOnGlobalMap(p, pendingRolledBack));
                if (!Published(freeOutcome))
                {
                    return new SchemaOutcome(null, freeOutcome, _pageCount, PublishedAny: publishedAny);
                }
                workspace.RemoveReleasedAtClose(_cache, pendingRolledBack);
                workspace.SetPendingRolledBackPages(_cache, []);
                publishedAny = true;
            }
        }

        IReadOnlyList<uint> sessionReserved = workspace.SessionReservedPages(_cache);
        bool useExtentReservation = workspace.Depth == 0 && !workspace.IsExclusiveSession(_cache) && !workspace.HasGlobalMapActivity(_cache);
        IReadOnlyList<PageEdit> deferredCloseEdits = isDao ? workspace.PeekDeferredCloseEdits(_cache) : [];
        DeferredCatalogCommitKind? allowedNoOpTableDef = AllowedNoOpTableDef(workspace, isDao);
        ulong extent = _pageCount;
        AcceptOutcome accepted = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileAddForeignKey(
                p,
                childEntry,
                childTable,
                fk,
                prepared!,
                dateCreateBits,
                dateUpdateBits,
                sessionReserved,
                useExtentReservation,
                deferredCloseEdits,
                out extent),
            allowPendingDeferredKind: allowedNoOpTableDef,
            baseExtentPages: _pageCount);
        bool publishedMain = workspace.Depth == 0 && Published(accepted);
        if (publishedMain && allowedNoOpTableDef is not null)
        {
            workspace.ClearDeferredCatalogCommit(_cache);
        }
        if (publishedMain && isDao && deferredCloseEdits.Count > 0)
        {
            workspace.ClearDeferredCloseEdits(_cache);
        }
        return new SchemaOutcome(null, accepted, accepted.Accepted ? extent : _pageCount, PublishedAny: publishedMain || publishedAny);
    }

    private DeferredCatalogCommitKind? AllowedNoOpTableDef(TransactionCoordinator workspace, bool isDao) =>
        isDao
        && workspace.Depth == 0
        && workspace.TryPeekDeferredCatalogCommit(_cache, out DeferredCatalogCommit? priorTableDef)
        && priorTableDef!.Kind == DeferredCatalogCommitKind.TableDefAppend
        && priorTableDef.Edits.All(e => e.Delta is NoOpPageDelta)
            ? DeferredCatalogCommitKind.TableDefAppend
            : null;

    /// <summary>
    /// DAO <c>Relations.Delete(Name)</c> on an ACCDB or Jet 4 MDB database (W-07 / R-CAT-1, R-DAO-1;
    /// <c>evidence/r-q47-bigint-expr-edges/reldel-plain-*</c>, <c>reldel-cascades-*</c>, <c>reldel-noenforce-*</c>,
    /// <c>rel-multi-parent-*</c>): deletes the Type 8 <c>MSysObjects</c> row, its two <c>MSysACEs</c> rows, and all
    /// <c>MSysRelationships</c> rows (decrementing <c>RowCount</c>, leaving <c>UniqueEntryCount</c> untouched). For
    /// enforced relationships, removes the parent <c>.r*</c> logical index without renumbering sibling logical IDs,
    /// removes the child FK logical index (and, when unshared, its physical index, map row, and queues its root page in
    /// <see cref="PhysicalChange.ReleasedAtClose"/>), and updates parent/child <c>DateUpdate</c>. For
    /// <c>dbRelationDontEnforce</c>, leaves TDEFs untouched and marks a closing counter commit (+1 at Close).
    /// </summary>
    public SchemaOutcome DeleteRelation(TransactionCoordinator workspace, DeleteRelationRequest request, ulong dateUpdateBits)
    {
        if (FileRefusal(allowJet4Mdb: true) is { } file)
        {
            return new SchemaOutcome(file, default, _pageCount);
        }
        if (workspace.Depth > 1 || (workspace.Depth == 1 && request.Route != SchemaRoute.Dao))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "DeleteRelation inside BeginTrans is not recorded for SQL or nested depth > 1 (evidence/r-q47-bigint-expr-edges/reldel-*, evidence/r-q53-conv-abspos-subq-loc/dao-ddl-begintrans-*)"), default, _pageCount);
        }
        if (workspace.IsExclusiveSession(_cache) && (request.Route != SchemaRoute.Sql || IsJet4Mdb(PinCopy(0) ?? [])))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "DAO Relations.Delete in an exclusive session is not recorded (evidence/r-q47-bigint-expr-edges/reldel-* and evidence/r-cat-1b/rel-delete-relation record shared sessions only)"), default, _pageCount);
        }
        if (workspace.Depth > 0 && workspace.TryPeekDeferredCatalogCommit(_cache, out _))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "DAO Relations.Delete inside BeginTrans while a deferred catalog commit is pending is not recorded (4nfc)"), default, _pageCount);
        }
        if (HasPendingCatalogCloseEdits(workspace))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "DeleteRelation while deferred RenameIndex/SetTableAttributes/SetFieldOrdinalPosition Close edits are pending is not recorded"), _pageCount);
        }
        if (request.Route is not (SchemaRoute.Dao or SchemaRoute.Sql))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"DeleteRelation on {request.Route} route is not recorded (only DAO Relations.Delete and SQL ALTER TABLE DROP CONSTRAINT FK are recorded)"), default, _pageCount);
        }
        if (RelationshipCatalog.Read(_cache, _d, _catalog, _pageCount, out string? relReadFailure, _overlay) is not { } existingRelationships)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"MSysRelationships could not be read: {relReadFailure}"), default, _pageCount);
        }
        Relationship? targetRel = null;
        foreach (Relationship rel in existingRelationships)
        {
            switch (FieldNameComparison.ConstraintNameLookupClashOf(rel.Name, request.Name, _sortOrder, out string? nameUndecided))
            {
                case FieldNameClash.Duplicate:
                    targetRel = rel;
                    break;
                case FieldNameClash.Undecided:
                    return new SchemaOutcome(new SchemaRefusal(null, nameUndecided), default, _pageCount);
            }
            if (targetRel is not null)
            {
                break;
            }
        }
        if (targetRel is null)
        {
            return new SchemaOutcome(new SchemaRefusal(3265, null), default, _pageCount);
        }

        if (SystemTable("MSysRelationships", out string? relTableFailure) is not { } relationshipsTable
            || SystemTable("MSysACEs", out string? acesFailure) is not { } acesTable)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "system tables MSysRelationships/MSysACEs could not be read"), default, _pageCount);
        }

        // Locate Type 8 MSysObjects row, MSysACEs rows, and MSysRelationships rows.
        TableDefinition objects = _catalog.ObjectTable;
        IReadOnlyList<SystemRow>? objRows = SystemTables.Read(_cache, _d, _catalog, _pageCount, "MSysObjects",
            [("Id", NativeTypes.Long), ("ParentId", NativeTypes.Long), ("Name", NativeTypes.Text), ("Type", NativeTypes.Integer)], out string? objReadFail, _overlay);
        if (objRows is null)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "MSysObjects: " + objReadFail), default, _pageCount);
        }
        SystemRow? relObjRow = objRows.FirstOrDefault(r =>
            r[1].Kind == NativeKind.Long && (int)r[1].Integer == RelationshipsContainerId
            && r[3].Kind == NativeKind.Integer && r[3].Integer == RelationshipObjectType
            && r[2].Kind == NativeKind.Text && r[2].Text is { } n
            && FieldNameLookupClashOf(n, targetRel.Name, _sortOrder, out _) == FieldNameClash.Duplicate);
        if (relObjRow is null || relObjRow[0].Kind != NativeKind.Long)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"MSysObjects Type 8 row for relationship '{targetRel.Name}' was not found"), default, _pageCount);
        }
        int relObjId = (int)relObjRow[0].Integer;

        IReadOnlyList<SystemRow>? aceRows = SystemTables.Read(_cache, _d, _catalog, _pageCount, "MSysACEs",
            [("ObjectId", NativeTypes.Long)], out string? aceReadFail, _overlay);
        if (aceRows is null)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "MSysACEs: " + aceReadFail), default, _pageCount);
        }
        List<RowId> aceRowIds = [.. aceRows.Where(r => r[0].Kind == NativeKind.Long && (int)r[0].Integer == relObjId).Select(r => r.Root)];

        IReadOnlyList<SystemRow>? relRows = SystemTables.Read(_cache, _d, _catalog, _pageCount, "MSysRelationships",
            [("szRelationship", NativeTypes.Text)], out string? relRowsFail, _overlay);
        if (relRows is null)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "MSysRelationships: " + relRowsFail), default, _pageCount);
        }
        List<RowId> relRowIds = [.. relRows.Where(r =>
            r[0].Kind == NativeKind.Text && r[0].Text is { } rn
            && FieldNameLookupClashOf(rn, targetRel.Name, _sortOrder, out _) == FieldNameClash.Duplicate).Select(r => r.Root)];
        if (relRowIds.Count == 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"MSysRelationships rows for '{targetRel.Name}' were not found"), default, _pageCount);
        }

        bool isDontEnforce = (targetRel.Attributes & DontEnforceRelationGrbit) != 0;
        bool isJet4Mdb = IsJet4Mdb(PinCopy(0) ?? []);
        if (targetRel.Columns.Count > 2 || (targetRel.Columns.Count > 1 && (isJet4Mdb || isDontEnforce)))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"DAO Relations.Delete of {targetRel.Columns.Count}-column{(isDontEnforce ? " DontEnforce" : "")} relation '{targetRel.Name}' on {(isJet4Mdb ? "Jet 4 MDB" : "ACCDB")} is not recorded (evidence/r-q47-bigint-expr-edges/reldel-* records 1-col ACCDB/MDB; evidence/r-cat-1b/rel-delete-relation records 2-col enforced ACCDB)"), default, _pageCount);
        }
        if (workspace.Depth == 1 && (isDontEnforce || targetRel.Columns.Count != 1))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"DAO Relations.Delete of {targetRel.Columns.Count}-column{(isDontEnforce ? " DontEnforce" : "")} relation '{targetRel.Name}' inside BeginTrans is not recorded (evidence/r-q53-conv-abspos-subq-loc/dao-ddl-begintrans-* records 1-col enforced only)"), default, _pageCount);
        }
        CatalogEntry? parentEntry = null;
        CatalogEntry? childEntry = null;
        byte[]? updatedParentTdef = null;
        byte[]? updatedChildTdef = null;
        RowLocator? mapRowToDelete = null;
        uint? freedLeafPage = null;

        if (!isDontEnforce)
        {
            if (FindTable(targetRel.Table) is not { } pEntry || Table(pEntry, out string? pFail) is not { } parentTable)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"parent table '{targetRel.Table}' for relation '{targetRel.Name}' could not be read"), default, _pageCount);
            }
            if (FindTable(targetRel.ForeignTable) is not { } cEntry || Table(cEntry, out string? cFail) is not { } childTable)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"child table '{targetRel.ForeignTable}' for relation '{targetRel.Name}' could not be read"), default, _pageCount);
            }
            parentEntry = pEntry;
            childEntry = cEntry;
            bool isSelfRef = parentTable.FirstPage == childTable.FirstPage;
            if (isSelfRef)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"DAO Relations.Delete of self-referencing relation '{targetRel.Name}' is not recorded (evidence/r-q47-bigint-expr-edges/reldel-*)"), default, _pageCount);
            }
            // evidence/r-q58-ready-gate/dao-delete-rel-and-tdef-in-txn-accdb records ACCDB DAO Relations.Delete on a populated child table (Child, 4 rows) outside BeginTrans.
            // evidence/r-q53-conv-abspos-subq-loc/dao-ddl-begintrans-mdb records depth-1 BeginTrans Jet 4 MDB DAO Relations.Delete on a populated child table.
            // evidence/r-q76-lab-ready-gate/jet4-mdb-ddl-fields-delete-rename-relations-and-union (589e0df79e.a1 call 88) records Jet 4 MDB DAO Relations.Delete on a populated child table outside BeginTrans.

            if (TableDefEncoder.SpecOf(parentTable, out string? pSpecFail) is not { } parentSpec)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"parent table '{parentEntry.Name}' TableDef: {pSpecFail}"), default, _pageCount);
            }
            if (PinCopy(parentTable.FirstPage) is not { } pStored || !LiveTableDefMatchesStored(pStored, parentSpec))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"parent table '{parentEntry.Name}' TableDef page {parentTable.FirstPage} holds bytes its re-encoding does not reproduce (R-PRESERVE-1)"), default, _pageCount);
            }

            TableDefSpec childSpec;
            byte[] cStored;
            if (isSelfRef)
            {
                childSpec = parentSpec;
                cStored = pStored;
            }
            else
            {
                if (TableDefEncoder.SpecOf(childTable, out string? cSpecFail) is not { } decodedChildSpec)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"child table '{childEntry.Name}' TableDef: {cSpecFail}"), default, _pageCount);
                }
                if (PinCopy(childTable.FirstPage) is not { } readChildStored || !LiveTableDefMatchesStored(readChildStored, decodedChildSpec))
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"child table '{childEntry.Name}' TableDef page {childTable.FirstPage} holds bytes its re-encoding does not reproduce (R-PRESERVE-1)"), default, _pageCount);
                }
                childSpec = decodedChildSpec;
                cStored = readChildStored;
            }

            int childFkIdx = -1;
            for (int i = 0; i < childSpec.LogicalIndexes.Count; i++)
            {
                LogicalIndexSpec li = childSpec.LogicalIndexes[i];
                if (li.IndexType == _d.IndexDescriptor.ForeignKeyType
                    && li.RelatedTableType == ChildRelatedTableType
                    && FieldNameComparison.ConstraintNameLookupClashOf(li.Name, targetRel.Name, _sortOrder, out _) == FieldNameClash.Duplicate)
                {
                    childFkIdx = i;
                    break;
                }
            }
            if (childFkIdx < 0)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"child table '{childEntry.Name}' has no FK logical index matching '{targetRel.Name}'"), default, _pageCount);
            }
            LogicalIndexSpec childFkLogical = childSpec.LogicalIndexes[childFkIdx];

            int parentRelIdx = -1;
            for (int i = 0; i < parentSpec.LogicalIndexes.Count; i++)
            {
                LogicalIndexSpec li = parentSpec.LogicalIndexes[i];
                if (li.IndexType == _d.IndexDescriptor.ForeignKeyType
                    && li.RelatedTableType == ParentRelatedTableType
                    && li.RelatedTable == childTable.FirstPage
                    && li.RelatedIndex == childFkLogical.LogicalNumber)
                {
                    parentRelIdx = i;
                    break;
                }
            }
            if (parentRelIdx < 0)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"parent table '{parentEntry.Name}' has no hidden relationship logical index referencing '{childEntry.Name}' logical index {childFkLogical.LogicalNumber}"), default, _pageCount);
            }

            List<LogicalIndexSpec> remainingChildLogicals = [.. childSpec.LogicalIndexes];
            remainingChildLogicals.RemoveAt(childFkIdx);
            if (isSelfRef)
            {
                // Remove parent hidden logical index from the same list (re-find by RelatedIndex after removal).
                int selfParentIdx = remainingChildLogicals.FindIndex(li =>
                    li.IndexType == _d.IndexDescriptor.ForeignKeyType
                    && li.RelatedTableType == ParentRelatedTableType
                    && li.RelatedTable == childTable.FirstPage
                    && li.RelatedIndex == childFkLogical.LogicalNumber);
                if (selfParentIdx >= 0)
                {
                    remainingChildLogicals.RemoveAt(selfParentIdx);
                }
            }

            uint removedPhysNum = childFkLogical.PhysicalNumber;
            bool physStillShared = remainingChildLogicals.Any(li => li.PhysicalNumber == removedPhysNum);
            if (physStillShared)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"DAO Relations.Delete of shared-physical relation '{targetRel.Name}' (physical index {removedPhysNum} shared with another index) is not recorded (evidence/r-q47-bigint-expr-edges/reldel-*)"), default, _pageCount);
            }
            List<PhysicalIndexSpec> remainingChildPhysicals = [.. childSpec.PhysicalIndexes];
            if (removedPhysNum != remainingChildPhysicals.Count - 1)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"DAO Relations.Delete of relation '{targetRel.Name}' whose physical index {removedPhysNum} is not the last physical index on '{childEntry.Name}' (count {remainingChildPhysicals.Count}) is not recorded (evidence/r-q47-bigint-expr-edges/reldel-*)"), default, _pageCount);
            }
            PhysicalIndexSpec removedPhys = remainingChildPhysicals[(int)removedPhysNum];
            if (PinCopy(removedPhys.OwnedMap.Page) is not { } idxMapPage
                || MapPages.InlinePages(idxMapPage, removedPhys.OwnedMap.Row, _d, out string? idxOwnedFail) is not { } idxOwnedPages)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"DAO Relations.Delete of '{targetRel.Name}': FK index OwnedMap could not be read"), default, _pageCount);
            }
            if (idxOwnedPages.Count != 1 || idxOwnedPages[0] != removedPhys.RootPage)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"DAO Relations.Delete of multi-page FK index on '{targetRel.Name}' ({idxOwnedPages.Count} owned pages) is not recorded (only single-page empty FK index leaf release is recorded)"), default, _pageCount);
            }
            mapRowToDelete = removedPhys.OwnedMap;
            freedLeafPage = removedPhys.RootPage;
            remainingChildPhysicals.RemoveAt((int)removedPhysNum);

            TableDefSpec newChildSpec = childSpec with
            {
                PhysicalIndexes = remainingChildPhysicals,
                LogicalIndexes = remainingChildLogicals,
            };
            updatedChildTdef = EncodeTableDefPreservingTail(newChildSpec, cStored);

            if (!isSelfRef)
            {
                List<LogicalIndexSpec> remainingParentLogicals = [.. parentSpec.LogicalIndexes];
                remainingParentLogicals.RemoveAt(parentRelIdx);
                TableDefSpec newParentSpec = parentSpec with { LogicalIndexes = remainingParentLogicals };
                updatedParentTdef = EncodeTableDefPreservingTail(newParentSpec, pStored);
            }
        }

        AcceptOutcome accepted = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileDeleteRelation(
                p,
                relObjRow.Root,
                acesTable,
                aceRowIds,
                relationshipsTable,
                relRowIds,
                parentEntry,
                childEntry,
                updatedParentTdef,
                updatedChildTdef,
                mapRowToDelete,
                freedLeafPage,
                dateUpdateBits));
        bool published = workspace.Depth == 0 && Published(accepted);
        if (published && freedLeafPage is null)
        {
            // evidence/r-q47-bigint-expr-edges/reldel-noenforce-accdb, reldel-noenforce-mdb:
            // deleting a DontEnforce (or shared-physical) relation touches no page 1 bits, yet ACE still writes +1 on
            // page 0 at Database.Close (+1 at return, 0 at 1500ms, +1 at Close).
            workspace.MarkCloseCommitRequired(_cache);
        }
        return new SchemaOutcome(null, accepted, _pageCount, PublishedAny: published);
    }

    /// <summary>
    /// SQL/ADO <c>ALTER TABLE ... ADD COLUMN ...</c> (W-07 / R-CAT-1; <c>evidence/r-q44-ddl-alter-types/add-*</c>,
    /// <c>ext-bigint-alter-accdb-dao</c>, <c>ext-datetime2-alter-accdb-dao</c>,
    /// <c>evidence/r-q49-dt2-draftprops/ddl-default-alter-ado-*</c>):
    /// appends one column block at <c>PhysicalNumber = ColumnId = MaxColumns</c> (updating <c>MaxColumns</c>,
    /// <c>ColumnCount</c>, and <c>VariableColumns</c>), appends two empty inline map rows for <c>Memo</c>, upgrades
    /// page 0 offset 20 and writes <c>FCMin*Ver</c> <c>LvProp</c> for ACCDB <c>BIGINT</c>/<c>DATETIME2</c>, writes
    /// <c>Required</c> and/or ADO <c>DefaultValue</c> incrementally to <c>MSysObjects.LvProp</c> (without backfilling
    /// existing data pages), and updates <c>MSysObjects.DateUpdate</c>.
    /// </summary>
    public SchemaOutcome AlterAddColumn(TransactionCoordinator workspace, AlterAddColumnRequest request, ulong dateUpdateBits, Func<int, bool>? acceptsError = null)
    {
        if (FileRefusal(allowJet4Mdb: true, out bool isJet4Mdb) is { } file)
        {
            return new SchemaOutcome(file, default, _pageCount);
        }
        if (workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "ALTER TABLE ADD COLUMN inside BeginTrans is not recorded (evidence/r-q44-ddl-alter-types/add-*, evidence/r-q49-dt2-draftprops/ddl-default-alter-*)"), default, _pageCount);
        }
        if (HasPendingCatalogCloseEdits(workspace))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "AlterAddColumn while deferred RenameIndex/SetTableAttributes Close edits are pending is not recorded"), _pageCount);
        }
        if (request.Route is not (SchemaRoute.Sql or SchemaRoute.Ado))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"AlterAddColumn on {request.Route} route is not recorded"), default, _pageCount);
        }
        if (FlushPendingDaoDropColumn(workspace, out bool flushedAddDaoDrop, out CatalogSnapshot activeAddCatalog) is { } addFlushFail)
        {
            return addFlushFail;
        }
        return WithFlushedDaoDrop(
            AlterAddColumnCore(workspace, request, dateUpdateBits, acceptsError, isJet4Mdb, activeAddCatalog),
            flushedAddDaoDrop);
    }

    private SchemaOutcome AlterAddColumnCore(
        TransactionCoordinator workspace,
        AlterAddColumnRequest request,
        ulong dateUpdateBits,
        Func<int, bool>? acceptsError,
        bool isJet4Mdb,
        CatalogSnapshot activeAddCatalog)
    {
        if (FindTableIn(activeAddCatalog, request.Table) is not { } entry)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN on '{request.Table}', which the catalog does not list"), default, _pageCount);
        }
        if (CatalogObjectClassifier.IsHiddenComplexTableEntry(entry))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN on hidden complex backing table '{entry.Name}' is not recorded (BUG-CRB-061)"), default, _pageCount);
        }
        if (Table(entry, out string? tableFail) is not { } table)
        {
            return new SchemaOutcome(new SchemaRefusal(null, tableFail), default, _pageCount);
        }
        NewField f = request.Field;
        if (!IsValidName(f.Name))
        {
            return new SchemaOutcome(new SchemaRefusal(3125, null), default, _pageCount);
        }
        if (f.Name.Length > 64)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN field name '{f.Name}' longer than 64 characters is not recorded"), default, _pageCount);
        }
        foreach (ColumnDescriptor existing in table.Columns)
        {
            switch (FieldNameLookupClashOf(existing.Name, f.Name, _sortOrder, out string? clashUndecided))
            {
                case FieldNameClash.Duplicate:
                    return new SchemaOutcome(new SchemaRefusal(3380, null), default, _pageCount);
                case FieldNameClash.Undecided:
                    return new SchemaOutcome(new SchemaRefusal(null, clashUndecided), default, _pageCount);
            }
        }
        if (f.AllowZeroLength || f.UnicodeCompression || f.Seed is not null || f.Increment is not null)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN '{f.Name}' with AllowZeroLength/UnicodeCompression/Seed/Increment is not recorded"), default, _pageCount);
        }
        bool isExt = f.Type is NewFieldType.BigInt or NewFieldType.DateTime2;
        bool isMemo = f.Type == NewFieldType.Memo;
        if (isExt)
        {
            if (isJet4Mdb
                && workspace.Depth == 0
                && !f.Required
                && f.DefaultValue is null
                && request.Route is SchemaRoute.Sql or SchemaRoute.Ado)
            {
                if (workspace.IsExclusiveSession(_cache) && (request.Route != SchemaRoute.Sql || isJet4Mdb))
                {
                    // evidence/r-q58-ready-gate/ddl-alter-mdb-excl-bigint-dt2:
                    // Exclusive Jet 4 MDB refuses ALTER TABLE ADD COLUMN BIGINT/DATETIME2 with 3001, writes only a lazy-burst
                    // page-0 0xE00 counter commit (+1 on first, +0 on immediate second), and requires Close (+1 at Close).
                    if (acceptsError is not null && !acceptsError(3001))
                    {
                        return new SchemaOutcome(new SchemaRefusal(3001, null), default, _pageCount, PublishedAny: false);
                    }
                    (MutationOpen open, string? detail) = workspace.PublishCounterCommit(_cache, CommitMode.LazyBurst);
                    if (open != MutationOpen.None)
                    {
                        return new SchemaOutcome(null, new AcceptOutcome(false, null, open, detail), _pageCount);
                    }
                    workspace.MarkCloseCommitRequired(_cache);
                    return new SchemaOutcome(new SchemaRefusal(3001, null), new AcceptOutcome(true), _pageCount, PublishedAny: true);
                }

                // evidence/r-q57-ready-gate/ddl-alter-add-dec28-sql-mdb (751e6d834e):
                // Shared Jet 4 MDB refuses ALTER TABLE ADD COLUMN BIGINT/DATETIME2 with 3001, reserves the 32-page
                // page-1 extent / consumes 1 rolled-back page (flushing any prior rolled-back page), and steps 0xE02 +1.
                IReadOnlyList<uint> priorRolledBack = workspace.PendingRolledBackPages(_cache);
                IReadOnlyList<uint> failReserved = workspace.SessionReservedPages(_cache);
                bool reserveExtent = !workspace.HasGlobalMapAllocationOrReservation(_cache) && failReserved.Count == 0;
                if (reserveExtent || priorRolledBack.Count > 0 || failReserved.Count > 0)
                {
                    if (acceptsError is not null && !acceptsError(3001))
                    {
                        return new SchemaOutcome(new SchemaRefusal(3001, null), default, _pageCount, PublishedAny: false);
                    }
                    List<uint> newlyRolledBack = [];
                    AcceptOutcome rollbackStep = workspace.AcceptSchemaChange(
                        _cache,
                        ObjectSemantics,
                        p => CompileRelationMismatch3368Rollback(p, priorRolledBack, failReserved, reserveExtent, pagesToRollBack: 1, newlyRolledBack));
                    if (!Published(rollbackStep))
                    {
                        return new SchemaOutcome(null, rollbackStep, _pageCount);
                    }
                    if (priorRolledBack.Count > 0)
                    {
                        workspace.RemoveReleasedAtClose(_cache, priorRolledBack);
                    }
                    workspace.SetPendingRolledBackPages(_cache, newlyRolledBack);
                    return new SchemaOutcome(new SchemaRefusal(3001, null), rollbackStep, _pageCount, PublishedAny: true);
                }
            }
            if (isJet4Mdb || request.Route != SchemaRoute.Sql || (f.Type != NewFieldType.BigInt && table.RowCount > 0) || f.Required || f.DefaultValue is not null)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN {f.Type} on {(isJet4Mdb ? "Jet 4 MDB" : "ACCDB")} {request.Route} (rows={table.RowCount}, required={f.Required}, default={f.DefaultValue is not null}) is not recorded (evidence/r-q44-ddl-alter-types/ext-*-alter-accdb-dao, r-q65-ready-gate/schemawriter-mdb-props-and-validation-accdb-mdb)"), default, _pageCount);
            }
        }
        else if (isMemo)
        {
            if (f.Required || f.DefaultValue is not null)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN MEMO on {(isJet4Mdb ? "Jet 4 MDB" : "ACCDB")} {request.Route} (rows={table.RowCount}, required={f.Required}, default={f.DefaultValue is not null}) is not recorded (evidence/r-q44-ddl-alter-types/add-memo-empty-accdb-dao, r-q54-excl-ddl-ix-cmd/excl-alter-add-drop-*, r-q65-ready-gate/schemawriter-mdb-props-and-validation-accdb-mdb)"), default, _pageCount);
            }
        }
        else if (f.Type == NewFieldType.DateTime)
        {
            bool admittedDateTime =
                (request.Route == SchemaRoute.Ado && !f.Required && f.DefaultValue is not null)
                || (request.Route == SchemaRoute.Sql && !f.Required && f.DefaultValue is null);
            if (!admittedDateTime)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN DATETIME on {(isJet4Mdb ? "Jet 4 MDB" : "ACCDB")} {request.Route} (required={f.Required}, default={f.DefaultValue is not null}) is not recorded (evidence/r-q49-dt2-draftprops/ddl-default-alter-ado-*, r-q65-ready-gate/schemawriter-mdb-props-and-validation-accdb-mdb)"), default, _pageCount);
            }
        }
        else if (f.Type == NewFieldType.Decimal)
        {
            if (request.Route != SchemaRoute.Ado || (isJet4Mdb && table.RowCount > 0) || f.Required || f.DefaultValue is not null || f.ImplicitDecimalPrecision || f.Precision is < 1 or > 28 || f.Scale > f.Precision)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN DECIMAL({f.Precision},{f.Scale}) on {(isJet4Mdb ? "Jet 4 MDB" : "ACCDB")} {request.Route} (rows={table.RowCount}, required={f.Required}, default={f.DefaultValue is not null}) is not recorded (evidence/r-q51-codecs-props-compact/dec-desc-keys-*, r-q56-dao-ddl-props/ddl-alter-add-dec28-ado-accdb)"), default, _pageCount);
            }
        }
        else if (f.Type == NewFieldType.YesNo)
        {
            if (request.Route != SchemaRoute.Sql || f.Required || f.DefaultValue is not null)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN YESNO on {(isJet4Mdb ? "Jet 4 MDB" : "ACCDB")} {request.Route} (required={f.Required}, default={f.DefaultValue is not null}) is not recorded (evidence/r-q55-cat-pct/ddl-alter-add-yesno-accdb, r-q56-dao-ddl-props/ddl-alter-add-yesno-mdb, r-q67-ready-gate/calc-recompute-and-text-date-accdb)"), default, _pageCount);
            }
        }
        else if (f.Type == NewFieldType.Guid)
        {
            if (isJet4Mdb || request.Route != SchemaRoute.Ado || table.RowCount > 0 || f.Required || f.DefaultValue is null)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN GUID on {(isJet4Mdb ? "Jet 4 MDB" : "ACCDB")} {request.Route} (rows={table.RowCount}, required={f.Required}, default={f.DefaultValue is not null}) is not recorded (evidence/r-q58-ready-gate/ddl-ado-guid-default-genguid-accdb records empty ACCDB ADO GUID DEFAULT only)"), default, _pageCount);
            }
        }
        else if (f.Type == NewFieldType.Double)
        {
            if (isJet4Mdb || request.Route != SchemaRoute.Sql || table.RowCount > 0 || f.Required || f.DefaultValue is not null)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN DOUBLE on {(isJet4Mdb ? "Jet 4 MDB" : "ACCDB")} {request.Route} (rows={table.RowCount}, required={f.Required}, default={f.DefaultValue is not null}) is not recorded (evidence/r-q64-ready-gate/ddl-fieldnamepair-and-indexshape-remaining-accdb-mdb 7569501987.a1 records empty ACCDB SQL DOUBLE)"), default, _pageCount);
            }
        }
        else if (f.Type == NewFieldType.Short)
        {
            if (isJet4Mdb || request.Route != SchemaRoute.Sql || f.Required || f.DefaultValue is not null)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN SHORT on {(isJet4Mdb ? "Jet 4 MDB" : "ACCDB")} {request.Route} (required={f.Required}, default={f.DefaultValue is not null}) is not recorded (evidence/r-q75-lab-ready-gate/excl-ddl-alter-column-and-drop-counter-accdb 3b32fa1655.a1 records ACCDB SQL SHORT)"), default, _pageCount);
            }
        }
        else if (f.Type is not (NewFieldType.Long or NewFieldType.Text))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN of type {f.Type} is not recorded (recorded: Long, Text, Memo, DateTime, Decimal, BigInt, DateTime2 in r-q44, r-q49, r-q51)"), default, _pageCount);
        }
        if (f.Type == NewFieldType.Text && f.Size is < 1 or > 255)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN Text field '{f.Name}' of size {f.Size}"), default, _pageCount);
        }
        if (f.Required)
        {
            bool admittedRequired =
                (f.Type == NewFieldType.Long && request.Route == SchemaRoute.Sql && f.DefaultValue is null && (!isJet4Mdb || table.RowCount == 0))
                || (f.Type == NewFieldType.Long && request.Route == SchemaRoute.Ado && f.DefaultValue is not null)
                || (f.Type == NewFieldType.Text && f.DefaultValue is null && ((!isJet4Mdb && request.Route == SchemaRoute.Sql) || table.RowCount == 0));
            if (!admittedRequired)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN '{f.Name}' {f.Type} NOT NULL on {(isJet4Mdb ? "Jet 4 MDB" : "ACCDB")} {request.Route} (rows={table.RowCount}, default={f.DefaultValue is not null}) is not recorded (recorded: SQL Long NOT NULL, empty SQL/ADO Text NOT NULL, ADO Long NOT NULL DEFAULT)"), default, _pageCount);
            }
        }
        if (f.DefaultValue is not null)
        {
            if (request.Route != SchemaRoute.Ado)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN DEFAULT on {request.Route} route is not recorded (ADO only; DAO fails 3293 at SQL parse)"), default, _pageCount);
            }
            DefaultValueCheckKind defCheck = ClassifyDefaultValue(f.Type, f.DefaultValue, out _, out string? defUndecided, isJet4Mdb);
            if (defCheck != DefaultValueCheckKind.Valid)
            {
                return new SchemaOutcome(new SchemaRefusal(null, defUndecided ?? $"failing ALTER TABLE ADD COLUMN DEFAULT ({defCheck}) post-failure bytes are not recorded"), default, _pageCount);
            }
        }

        if (TableDefEncoder.SpecOf(table, out string? specFailure) is not { } spec)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s TableDef: {specFailure}"), default, _pageCount);
        }
        if (PinCopy(table.FirstPage) is not { } storedTdef || !LiveTableDefMatchesStored(storedTdef, spec))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s TableDef page {table.FirstPage} holds bytes its re-encoding does not reproduce (R-PRESERVE-1)"), default, _pageCount);
        }
        if (table.MaxColumns < table.Columns.Count)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN on '{entry.Name}' with MaxColumns ({table.MaxColumns}) < Columns.Count ({table.Columns.Count}) is not valid"), default, _pageCount);
        }
        for (int i = 0; i < table.Columns.Count; i++)
        {
            if (table.Columns[i].PhysicalNumber >= table.MaxColumns
                || (i > 0 && table.Columns[i].PhysicalNumber <= table.Columns[i - 1].PhysicalNumber))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN on '{entry.Name}' with out-of-order physical column numbering is not recorded"), default, _pageCount);
            }
        }

        int fixedEnd = 0;
        foreach (ColumnDescriptor existingCol in table.Columns)
        {
            if (existingCol.IsFixed && existingCol.TypeCode != NativeTypes.Boolean)
            {
                fixedEnd = Math.Max(fixedEnd, existingCol.FixedOffset + existingCol.Length);
            }
        }
        // evidence/r-q54-excl-ddl-ix-cmd/excl-alter-add-drop-accdb, r-q54-excl-ddl-ix-cmd/excl-alter-add-drop-mdb (after-s6-ado-excl-add-def):
        // after DROP COLUMN leaves a gap (MaxColumns > Columns.Count), ADD COLUMN assigns PhysicalNumber = MaxColumns,
        // re-sequences ColumnId on existing columns to 0..Columns.Count-1, and assigns the new column ColumnId = Columns.Count.
        ushort nextPhysNum = (ushort)table.MaxColumns;
        ushort nextColId = (ushort)table.Columns.Count;
        ushort variables = spec.VariableColumns;
        uint sortInfo = (uint)_sortOrder.Identifier | ((uint)_sortOrder.Reserved << 16) | ((uint)(byte)_sortOrder.Version << 24);
        ColumnSpec newCol;
        int addedFixedBytes = 0;
        switch (f.Type)
        {
            case NewFieldType.Long:
                addedFixedBytes = 4;
                newCol = new ColumnSpec(f.Name, NativeTypes.Long, nextPhysNum, variables, nextColId, sortInfo, FixedColumnFlags, 0x00, (ushort)fixedEnd, 4);
                break;
            case NewFieldType.Short:
                addedFixedBytes = 2;
                newCol = new ColumnSpec(f.Name, NativeTypes.Integer, nextPhysNum, variables, nextColId, sortInfo, FixedColumnFlags, 0x00, (ushort)fixedEnd, 2);
                break;
            case NewFieldType.Double:
                addedFixedBytes = 8;
                newCol = new ColumnSpec(f.Name, NativeTypes.Double, nextPhysNum, variables, nextColId, sortInfo, FixedColumnFlags, 0x00, (ushort)fixedEnd, 8);
                break;
            case NewFieldType.DateTime:
                addedFixedBytes = 8;
                newCol = new ColumnSpec(f.Name, NativeTypes.DateTime, nextPhysNum, variables, nextColId, sortInfo, FixedColumnFlags, 0x00, (ushort)fixedEnd, 8);
                break;
            case NewFieldType.DateTime2:
                addedFixedBytes = 42;
                newCol = new ColumnSpec(f.Name, NativeTypes.ExtendedDateTime, nextPhysNum, variables, nextColId, DateTime2TypeInfo, FixedColumnFlags, 0x00, (ushort)fixedEnd, 42);
                break;
            case NewFieldType.Text:
                newCol = new ColumnSpec(f.Name, NativeTypes.Text, nextPhysNum, variables, nextColId, sortInfo, VariableColumnFlags, 0x00, 0, (ushort)(f.Size * 2));
                variables++;
                break;
            case NewFieldType.Memo:
                newCol = new ColumnSpec(f.Name, NativeTypes.Memo, nextPhysNum, variables, nextColId, sortInfo, VariableColumnFlags, 0x00, 0, 0);
                variables++;
                break;
            case NewFieldType.BigInt:
                newCol = new ColumnSpec(f.Name, NativeTypes.BigInt, nextPhysNum, variables, nextColId, sortInfo, VariableColumnFlags, 0x00, 0, 8);
                variables++;
                break;
            case NewFieldType.Decimal:
                // evidence/r-q51-codecs-props-compact/dec-desc-keys-accdb, dec-desc-keys-mdb, seek-args-decimal-accdb, seek-args-decimal-mdb:
                // fixed 17-byte Numeric column with TypeInfo = precision | (scale << 8).
                addedFixedBytes = 17;
                newCol = new ColumnSpec(f.Name, NativeTypes.Numeric, nextPhysNum, variables, nextColId, f.Precision | ((uint)f.Scale << 8), FixedColumnFlags, 0x00, (ushort)fixedEnd, 17);
                break;
            case NewFieldType.YesNo:
                // evidence/r-q55-cat-pct/ddl-alter-add-yesno-accdb: Boolean lives in row null bitmap (FixedOffset=0, Length=1);
                // existing data pages are untouched and missing/zero bits read back as False.
                newCol = new ColumnSpec(f.Name, NativeTypes.Boolean, nextPhysNum, variables, nextColId, sortInfo, FixedColumnFlags, 0x00, 0, 1);
                break;
            case NewFieldType.Guid:
                newCol = new ColumnSpec(f.Name, NativeTypes.Guid, nextPhysNum, variables, nextColId, sortInfo, VariableColumnFlags, 0x00, 0, 16);
                variables++;
                break;
            default:
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN of unrecorded type {f.Type}"), default, _pageCount);
        }
        if (addedFixedBytes > 0 && table.MaxColumns > table.Columns.Count)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN fixed-width column '{f.Name}' after DROP COLUMN (MaxColumns={table.MaxColumns} > Columns.Count={table.Columns.Count}) is not recorded (evidence/r-q54-excl-ddl-ix-cmd/excl-alter-add-drop-accdb and excl-alter-add-drop-mdb record variable-width TEXT after DROP COLUMN)"), default, _pageCount);
        }
        if (fixedEnd + addedFixedBytes > ushort.MaxValue)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"fixed column bytes ({fixedEnd + addedFixedBytes}) exceed 16-bit FixedOffset range"), default, _pageCount);
        }

        byte lvalOwnedSlot = 0;
        byte lvalFreeSlot = 0;
        List<LvalColumnMapSpec> newLvalMaps = [.. spec.LvalColumnMaps];
        if (isMemo)
        {
            if (table.FreeMap.Page != table.OwnedMap.Page || PinCopy(table.OwnedMap.Page) is not { } mapPage)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s maps are not on one readable map page"), default, _pageCount);
            }
            if (_d.DataPage.Owner.Read(mapPage) != 0)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s map page {table.OwnedMap.Page} has owner {_d.DataPage.Owner.Read(mapPage)}, expected 0"), default, _pageCount);
            }
            ulong mapRowCount = _d.DataPage.RowCount.Read(mapPage);
            if (mapRowCount + 2 > MaxSinglePageMaps)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s map page holds {mapRowCount} maps: appending 2 LVAL maps exceeds single-page capacity ({MaxSinglePageMaps})"), default, _pageCount);
            }
            byte[] mapDryRun = mapPage.ToArray();
            byte[] emptyInlineMap = MapDeclaration.EncodeInline(0, [], _d);
            string? mapFail2 = null;
            if (!DataPages.TryAppendRow(mapDryRun, emptyInlineMap, _d, out lvalOwnedSlot, out string? mapFail1)
                || !DataPages.TryAppendRow(mapDryRun, emptyInlineMap, _d, out lvalFreeSlot, out mapFail2)
                || lvalOwnedSlot != (byte)mapRowCount
                || lvalFreeSlot != (byte)(mapRowCount + 1))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s map page {table.OwnedMap.Page} cannot append 2 LVAL maps: {mapFail1 ?? mapFail2 ?? "unexpected slot"}"), default, _pageCount);
            }
            newLvalMaps.Add(new LvalColumnMapSpec(nextPhysNum, new RowLocator(table.OwnedMap.Page, lvalOwnedSlot), new RowLocator(table.OwnedMap.Page, lvalFreeSlot)));
        }

        List<ColumnSpec> updatedExistingCols = new(spec.Columns.Count + 1);
        for (int i = 0; i < spec.Columns.Count; i++)
        {
            ColumnSpec c = spec.Columns[i];
            updatedExistingCols.Add(c.ColumnId == (ushort)i ? c : c with { ColumnId = (ushort)i });
        }
        updatedExistingCols.Add(newCol);
        TableDefSpec newSpec = spec with
        {
            MaxColumns = (ushort)(table.MaxColumns + 1),
            VariableColumns = variables,
            Columns = updatedExistingCols,
            LvalColumnMaps = newLvalMaps,
        };
        int maxSinglePage = _d.PageSize - _d.TableDef.ContinuationDataOffset;
        int encodedLen = EncodedTableDefLength(newSpec);
        if (encodedLen > maxSinglePage)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s TableDef with column '{f.Name}' needs {encodedLen} bytes, exceeding one single-page TableDef ({maxSinglePage} bytes)"), default, _pageCount);
        }
        byte[] newTdefBytes = EncodeTableDefPreservingTail(newSpec, storedTdef);

        List<DaoPropertyStep> propSteps = [];
        IReadOnlyList<string>? extBaseNames = null;
        IReadOnlyList<PropertyMap>? extBaseMaps = null;
        bool setDateUpdateBeforeSpill = false;
        if (isExt || f.Required || f.DefaultValue is not null)
        {
            if (!TryReadTableLvProp(entry, out LongValuePlan? oldPlan, out List<string> baseNames, out List<PropertyMap> baseMaps, out SchemaRefusal? lvRefusal))
            {
                return new SchemaOutcome(lvRefusal, default, _pageCount);
            }
            if (isExt && oldPlan is not null)
            {
                if (oldPlan is { Form: LongValueForm.Chain }
                    || baseMaps.Any(m => m.Kind != PropertySectionKind.ColumnValues))
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN {f.Type} on '{entry.Name}' that already holds {(oldPlan is { Form: LongValueForm.Chain } ? "chained" : "non-ColumnValues")} MSysObjects.LvProp is not recorded (evidence/r-q44-ddl-alter-types/ext-*-alter-accdb-dao, r-q58-ready-gate/ddl-alter-add-dt2-existing-lvprop-accdb)"), default, _pageCount);
                }
                if (oldPlan is { Form: LongValueForm.Inline })
                {
                    string ver = f.Type == NewFieldType.BigInt ? BigIntMinVersion : DateTime2MinVersion;
                    List<string> step0Names = [.. baseNames];
                    if (!step0Names.Contains(FeatureMinVersionNames[0], StringComparer.Ordinal))
                    {
                        step0Names.Add(FeatureMinVersionNames[0]);
                    }
                    PropertyMap[] step0Maps = [.. baseMaps, new PropertyMap(PropertySectionKind.ObjectValues, "", [FeatureVersionProperty(FeatureMinVersionNames[0], ver)])];
                    setDateUpdateBeforeSpill = PropertyBlob.Encode(step0Names, step0Maps).Length > LongValuePlan.InlinePayloadMax;
                }
                extBaseNames = [.. baseNames];
                extBaseMaps = [.. baseMaps];
            }
            if (f.Required || f.DefaultValue is not null)
            {
                if (baseMaps.Any(m => m.Kind != PropertySectionKind.ColumnValues))
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN '{f.Name}' with NOT NULL/DEFAULT on '{entry.Name}' whose MSysObjects.LvProp holds non-ColumnValues sections (e.g. CheckConstraints) is not recorded"), default, _pageCount);
                }
                if (baseMaps.Any(m => m.Kind == PropertySectionKind.ColumnValues && string.Equals(m.MapName, f.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"table '{entry.Name}' MSysObjects.LvProp already holds a ColumnValues section for '{f.Name}'"), default, _pageCount);
                }
                propSteps = BuildSqlAdoPropertySteps([f], baseNames, baseMaps);
                if (propSteps.Count > 1 && !(oldPlan is { Form: LongValueForm.SingleRow } || (oldPlan is null && table.RowCount == 0)))
                {
                    return new SchemaOutcome(
                        new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN '{f.Name}' combining NOT NULL and DEFAULT on '{entry.Name}' when MSysObjects.LvProp is not already SingleRow LVAL (or empty table null LvProp) is not recorded (evidence/r-q49-dt2-draftprops/ddl-default-alter-ado-accdb, ddl-default-alter-ado-mdb, r-q65-ready-gate/schemawriter-mdb-props-and-validation-accdb-mdb)"),
                        default,
                        _pageCount);
                }
                foreach (DaoPropertyStep step in propSteps)
                {
                    int blobLen = PropertyBlob.Encode(step.Names, step.Maps).Length;
                    if (blobLen > LongValuePlan.SingleRowPayloadMax)
                    {
                        return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN property blob ({blobLen} bytes) exceeds single-row LVAL limit ({LongValuePlan.SingleRowPayloadMax})"), default, _pageCount);
                    }
                }
                if (oldPlan is { Form: LongValueForm.Inline } && propSteps.Count > 0)
                {
                    int step0Len = PropertyBlob.Encode(propSteps[0].Names, propSteps[0].Maps).Length;
                    setDateUpdateBeforeSpill = step0Len > LongValuePlan.InlinePayloadMax;
                }
            }
        }

        bool publishedAny = false;
        if (workspace.Depth == 0 && workspace.PendingRolledBackPages(_cache).Count > 0)
        {
            // evidence/r-q57-ready-gate/ddl-alter-add-dec28-sql-mdb (751e6d834e, after-ado-dec28):
            // a succeeding ALTER TABLE ADD COLUMN flushes pending rolled-back pages (+1 commit) before adding the column.
            SchemaOutcome flushOutcome = FlushPendingRolledBackPages(workspace);
            if (!flushOutcome.Succeeded)
            {
                return flushOutcome;
            }
            publishedAny |= flushOutcome.PublishedAny;
        }
        if (TryFlushPendingQueryDef(workspace, out bool flushedQueryDef, out SchemaOutcome? qdFlushFail))
        {
            return qdFlushFail!.Value with { PublishedAny = qdFlushFail.Value.PublishedAny || publishedAny };
        }
        publishedAny |= flushedQueryDef;

        IReadOnlyList<uint> sessionReserved = workspace.SessionReservedPages(_cache);
        bool useSessionExtentReservation = !workspace.IsExclusiveSession(_cache) && !workspace.HasGlobalMapActivity(_cache);
        ulong extent = _pageCount;
        AcceptOutcome accepted = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileAlterAddColumn(
                p,
                entry,
                table,
                newTdefBytes,
                isMemo,
                lvalOwnedSlot,
                lvalFreeSlot,
                f.Type == NewFieldType.BigInt,
                f.Type == NewFieldType.DateTime2,
                extBaseNames,
                extBaseMaps,
                propSteps,
                setDateUpdateBeforeSpill,
                dateUpdateBits,
                sessionReserved,
                useSessionExtentReservation,
                out extent));
        return new SchemaOutcome(null, accepted, accepted.Accepted ? extent : _pageCount, PublishedAny: (workspace.Depth == 0 && Published(accepted)) || publishedAny);
    }

    private CompiledChange CompileAlterAddColumn(
        FileParticipant p,
        CatalogEntry entry,
        TableDefinition table,
        byte[] newTdefBytes,
        bool addLvalMaps,
        byte lvalOwnedSlot,
        byte lvalFreeSlot,
        bool hasBigInt,
        bool hasDateTime2,
        IReadOnlyList<string>? extBaseNames,
        IReadOnlyList<PropertyMap>? extBaseMaps,
        IReadOnlyList<DaoPropertyStep> propSteps,
        bool setDateUpdateBeforeSpill,
        ulong dateUpdateBits,
        IReadOnlyList<uint> sessionReserved,
        bool useSessionExtentReservation,
        out ulong extent)
    {
        extent = _pageCount;
        var work = new Work(p);
        var allocator = new PageAllocator(_cache, _d, _pageCount, sessionReserved);
        List<uint> releasedAtClose = [];
        List<uint> reservedExtentPages = [];
        if (addLvalMaps)
        {
            byte[] emptyInlineMap = MapDeclaration.EncodeInline(0, [], _d);
            if (!work.Apply(new PageEdit(table.OwnedMap.Page, new DataPageAppendDelta(emptyInlineMap, lvalOwnedSlot, _d), PageRole.Map))
                || !work.Apply(new PageEdit(table.OwnedMap.Page, new DataPageAppendDelta(emptyInlineMap, lvalFreeSlot, _d), PageRole.Map)))
            {
                return work.NotWritten();
            }
        }
        if (!work.Apply(new PageEdit(table.FirstPage, new WholePage(newTdefBytes), PageRole.Catalog)))
        {
            return work.NotWritten();
        }
        if (hasBigInt || hasDateTime2)
        {
            if (PinCopy(0) is not { } page0)
            {
                return NotWritten("page 0 could not be read for version upgrade");
            }
            byte requiredVersion = hasDateTime2 ? Ace2019VersionCode : Ace2016VersionCode;
            byte currentVersion = (byte)_d.Header.Version.Read(page0);
            if (currentVersion < requiredVersion)
            {
                if (!work.Apply(new PageEdit(0, new BytePatch(_d.Header.Version.Offset, [requiredVersion]), PageRole.NativeState)))
                {
                    return work.NotWritten();
                }
            }
            if (setDateUpdateBeforeSpill && !work.SetDateUpdate(this, entry, dateUpdateBits))
            {
                return work.NotWritten();
            }
            if (!ApplyFeatureVersionProperties(
                work,
                p.Overlay,
                allocator,
                entry.Root,
                hasBigInt,
                hasDateTime2,
                dateUpdateBits,
                releasedAtClose,
                useSessionExtentReservation: useSessionExtentReservation,
                reservedExtentPages: reservedExtentPages,
                baseNames: extBaseNames,
                baseMaps: extBaseMaps))
            {
                return work.NotWritten();
            }
        }
        else if (propSteps.Count > 0)
        {
            // When MSysObjects.LvProp shrinks from an inline blob to a 12-byte LVAL reference during ADD COLUMN
            // (evidence/r-q49-dt2-draftprops/ddl-default-alter-ado-accdb, ddl-default-alter-ado-mdb after-add-s-live), ACE first updates
            // DateUpdate in place on the inline row (visible in the vacated bytes) before rewriting LvProp to LVAL.
            if (setDateUpdateBeforeSpill && !work.SetDateUpdate(this, entry, dateUpdateBits))
            {
                return work.NotWritten();
            }
            for (int s = 0; s < propSteps.Count; s++)
            {
                DaoPropertyStep step = propSteps[s];
                if (!ApplyObjectProperties(
                    work,
                    p.Overlay,
                    allocator,
                    entry.Root,
                    step.Maps,
                    dateUpdateBits,
                    releasedAtClose,
                    explicitNames: step.Names,
                    useSessionExtentReservation: s == 0 && useSessionExtentReservation,
                    reservedExtentPages: s == 0 ? reservedExtentPages : null,
                    allowSharedLvalPage: true))
                {
                    return work.NotWritten();
                }
            }
        }
        else
        {
            if (!work.SetDateUpdate(this, entry, dateUpdateBits))
            {
                return work.NotWritten();
            }
        }
        return BuildCompiledChange(work, p, allocator, releasedAtClose, reservedExtentPages, out extent);
    }

    /// <summary>
    /// SQL/ADO <c>ALTER TABLE ... ALTER COLUMN ...</c> (W-07 / R-CAT-1; <c>evidence/r-q44-ddl-alter-types/alt-*</c>,
    /// <c>evidence/r-q49-dt2-draftprops/ddl-default-alter-ado-*</c>):
    /// handles <see cref="AlterColumnKind.SetRequired"/> (LvProp only), <see cref="AlterColumnKind.ClearRequiredNoOp"/>
    /// (ACE 0-byte no-op), <see cref="AlterColumnKind.SetDefault"/> (ADO LvProp), <see cref="AlterColumnKind.DropDefault"/>
    /// (ADO LvProp preserving <c>Names</c>), and <see cref="AlterColumnKind.ModifyTypeOrSize"/> (<c>Long-&gt;Double</c>,
    /// <c>Double-&gt;Text</c>, <c>Long-&gt;Text</c>, <c>Text-&gt;Text</c> with optional ADO <c>DEFAULT</c>: allocates a new
    /// physical/variable slot preserving ordinal and <c>ColumnId</c>, and rewrites existing rows in place using ACE's
    /// reused 4,096-byte scratch buffer via <see cref="RowEncoder.TryRewriteAlteredColumn"/>).
    /// </summary>
    public SchemaOutcome AlterModifyColumn(TransactionCoordinator workspace, AlterModifyColumnRequest request, ulong dateUpdateBits)
    {
        if (FileRefusal(allowJet4Mdb: true, out bool isJet4Mdb) is { } file)
        {
            return new SchemaOutcome(file, default, _pageCount);
        }
        if (workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "ALTER TABLE ALTER COLUMN inside BeginTrans is not recorded"), default, _pageCount);
        }
        if (workspace.IsExclusiveSession(_cache) && (request.Route != SchemaRoute.Sql || isJet4Mdb))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "ALTER TABLE ALTER COLUMN in an exclusive session is not recorded"), default, _pageCount);
        }
        if (HasPendingCatalogCloseEdits(workspace))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "AlterModifyColumn while deferred RenameIndex/SetTableAttributes Close edits are pending is not recorded"), _pageCount);
        }
        if (request.Route is not (SchemaRoute.Sql or SchemaRoute.Ado))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"AlterModifyColumn on {request.Route} route is not recorded"), default, _pageCount);
        }
        if (FindTable(request.Table) is not { } entry)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN on '{request.Table}', which the catalog does not list"), default, _pageCount);
        }
        if (CatalogObjectClassifier.IsHiddenComplexTableEntry(entry))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN on hidden complex backing table '{entry.Name}' is not recorded (BUG-CRB-061)"), default, _pageCount);
        }
        if (Table(entry, out string? tableFail) is not { } table)
        {
            return new SchemaOutcome(new SchemaRefusal(null, tableFail), default, _pageCount);
        }
        string[] colNames = [.. table.Columns.Select(c => c.Name)];
        if (!TryMatchFieldName(request.ColumnName, colNames, out int colIdx, out string? colUndecided))
        {
            return new SchemaOutcome(new SchemaRefusal(null, colUndecided), default, _pageCount);
        }
        if (colIdx < 0)
        {
            return new SchemaOutcome(new SchemaRefusal(3381, null), default, _pageCount);
        }
        ColumnDescriptor col = table.Columns[colIdx];
        if (col.TypeCode == NativeTypes.Complex)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN on Complex (0x12) column '{col.Name}' is not recorded (BUG-CRB-061)"), default, _pageCount);
        }
        if (ScalarCodecs.IsCalculated(col, _d.Payload) || col.CalculatedResultType is not null)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"NotModelled.DdlCalculatedColumn: ALTER TABLE ALTER COLUMN on calculated column '{col.Name}' is not recorded"), default, _pageCount);
        }
        if (request.Kind == AlterColumnKind.ReseedCounter)
        {
            if (!col.IsAutoNumber)
            {
                // evidence/r-q55-cat-pct/ddl-alter-col-counter-accdb (after-alter-t3-3259): non-AutoNumber -> COUNTER fails 3259, 0 bytes changed.
                return new SchemaOutcome(new SchemaRefusal(3259, null), default, _pageCount);
            }
            if (isJet4Mdb || request.Route != SchemaRoute.Sql || col.TypeCode != NativeTypes.Long)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN '{col.Name}' COUNTER on {(isJet4Mdb ? "Jet 4 MDB" : "ACCDB")} {request.Route} (type=0x{col.TypeCode:X2}) is not recorded (evidence/r-q55-cat-pct/ddl-alter-col-counter-accdb records ACCDB SQL Long AutoNumber)"), default, _pageCount);
            }
            if (request.CounterSeed is not int seed || request.CounterIncrement is not int inc)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ReseedCounter on '{col.Name}' requires CounterSeed and CounterIncrement"), default, _pageCount);
            }
            if (inc == 0)
            {
                return new SchemaOutcome(new SchemaRefusal(3001, null), default, _pageCount);
            }
            long initial = (long)seed - inc;
            if (initial is < int.MinValue or > int.MaxValue)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"COUNTER({seed}, {inc}) on '{col.Name}': seed - increment overflows signed 32-bit int"), default, _pageCount);
            }
            uint newLast = unchecked((uint)(int)initial);
            if (TryFlushPendingQueryDef(workspace, out bool reseedFlushedQd, out SchemaOutcome? reseedQdFail))
            {
                return reseedQdFail!.Value;
            }
            AcceptOutcome reseedAccepted = workspace.AcceptSchemaChange(
                _cache,
                ObjectSemantics,
                p => CompileReseedCounter(p, table, newLast, inc));
            return new SchemaOutcome(null, reseedAccepted, _pageCount, PublishedAny: Published(reseedAccepted) || reseedFlushedQd);
        }
        if (col.IsAutoNumber)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN on AutoNumber/COUNTER column '{col.Name}' is not recorded (evidence/r-q44-ddl-alter-types and r-q49-dt2-draftprops record non-AutoNumber columns only)"), default, _pageCount);
        }

        if (request.Kind == AlterColumnKind.ClearRequiredNoOp)
        {
            if (isJet4Mdb || request.Route != SchemaRoute.Sql || table.RowCount > 0 || ColumnIsIndexed(table, col) || col.TypeCode != NativeTypes.Long)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN '{col.Name}' NULL on {(isJet4Mdb ? "Jet 4 MDB" : "ACCDB")} {request.Route} (rows={table.RowCount}, type=0x{col.TypeCode:X2}) is not recorded (evidence/r-q44-ddl-alter-types/alt-notnull-toggle-accdb-dao records empty ACCDB Long)"), default, _pageCount);
            }
            // evidence/r-q44-ddl-alter-types/alt-notnull-toggle-accdb-dao (after-ddl-2): ALTER COLUMN V LONG NULL writes 0 bytes.
            return new SchemaOutcome(null, new AcceptOutcome(true, null, MutationOpen.None, null), _pageCount, PublishedAny: false);
        }

        if (request.Kind == AlterColumnKind.SetRequired)
        {
            if (request.Route != SchemaRoute.Sql || ColumnIsIndexed(table, col) || col.TypeCode != NativeTypes.Long)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN '{col.Name}' NOT NULL on {(isJet4Mdb ? "Jet 4 MDB" : "ACCDB")} {request.Route} (rows={table.RowCount}, type=0x{col.TypeCode:X2}) is not recorded (evidence/r-q44-ddl-alter-types/alt-notnull-toggle-accdb-dao, r-q65-ready-gate/schemawriter-mdb-props-and-validation-accdb-mdb)"), default, _pageCount);
            }
            if (!TryReadTableLvProp(entry, out LongValuePlan? reqOldPlan, out List<string> reqNames, out List<PropertyMap> reqMaps, out SchemaRefusal? reqLvRefusal))
            {
                return new SchemaOutcome(reqLvRefusal, default, _pageCount);
            }
            if (reqOldPlan is { Form: LongValueForm.Chain } || (isJet4Mdb && reqOldPlan is not null))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN '{col.Name}' NOT NULL on '{entry.Name}' with {(isJet4Mdb ? "existing Jet 4 MDB" : "chained")} MSysObjects.LvProp is not recorded"), default, _pageCount);
            }
            UpsertColumnProperty(reqNames, reqMaps, col.Name, SqlFieldRequired);
            if (TryFlushPendingQueryDef(workspace, out bool reqFlushedQd, out SchemaOutcome? reqQdFail))
            {
                return reqQdFail!.Value;
            }
            ulong reqExtent = _pageCount;
            AcceptOutcome reqAccepted = workspace.AcceptSchemaChange(
                _cache,
                ObjectSemantics,
                p => CompileAlterColumnLvPropOnly(p, entry.Root, reqNames, [.. reqMaps], dateUpdateBits, workspace.SessionReservedPages(_cache), !workspace.HasGlobalMapActivity(_cache), out reqExtent));
            return new SchemaOutcome(null, reqAccepted, reqAccepted.Accepted ? reqExtent : _pageCount, PublishedAny: Published(reqAccepted) || reqFlushedQd);
        }

        if (request.Kind is AlterColumnKind.SetDefault or AlterColumnKind.DropDefault)
        {
            if (request.Route != SchemaRoute.Ado)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN {request.Kind} on {request.Route} route is not recorded (ADO only; DAO fails 3293 at SQL parse)"), default, _pageCount);
            }
            if (ColumnIsIndexed(table, col))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN {request.Kind} on indexed/PRIMARY KEY column '{col.Name}' is not recorded (evidence/r-q49-dt2-draftprops/ddl-default-alter-ado-accdb, ddl-default-alter-ado-mdb record unindexed columns only)"), default, _pageCount);
            }
            if (!TryReadTableLvProp(entry, out LongValuePlan? defOldPlan, out List<string> defNames, out List<PropertyMap> defMaps, out SchemaRefusal? defLvRefusal))
            {
                return new SchemaOutcome(defLvRefusal, default, _pageCount);
            }
            if (defOldPlan is not { Form: LongValueForm.SingleRow } || defMaps.Any(m => m.Kind != PropertySectionKind.ColumnValues))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN '{col.Name}' {request.Kind} when MSysObjects.LvProp is not already ColumnValues-only SingleRow LVAL is not recorded (evidence/r-q49-dt2-draftprops/ddl-default-alter-ado-accdb, ddl-default-alter-ado-mdb)"), default, _pageCount);
            }
            if (request.Kind == AlterColumnKind.SetDefault)
            {
                if (request.DefaultValue is null)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, "ALTER COLUMN SET DEFAULT requires a default expression"), default, _pageCount);
                }
                NewFieldType? fieldType = NewFieldTypeOf(col);
                if (fieldType is null)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"ALTER COLUMN SET DEFAULT on column '{col.Name}' of type 0x{col.TypeCode:X2} is not recorded"), default, _pageCount);
                }
                if (ClassifyDefaultValue(fieldType.Value, request.DefaultValue, out _, out string? defUndecided, isJet4Mdb) != DefaultValueCheckKind.Valid)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, defUndecided ?? $"failing ALTER COLUMN SET DEFAULT post-failure bytes are not recorded"), default, _pageCount);
                }
                UpsertColumnProperty(defNames, defMaps, col.Name, DefaultValueProperty(request.DefaultValue));
            }
            else
            {
                int mapIdx = defMaps.FindIndex(m => m.Kind == PropertySectionKind.ColumnValues && string.Equals(m.MapName, col.Name, StringComparison.OrdinalIgnoreCase));
                if (mapIdx < 0)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"ALTER COLUMN '{col.Name}' DROP DEFAULT when the column has no DefaultValue property is not recorded"), default, _pageCount);
                }
                List<StoredProperty> kept = [.. defMaps[mapIdx].Properties.Where(p => !string.Equals(p.Name, "DefaultValue", StringComparison.Ordinal))];
                if (kept.Count == defMaps[mapIdx].Properties.Count)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"ALTER COLUMN '{col.Name}' DROP DEFAULT when the column has no DefaultValue property is not recorded"), default, _pageCount);
                }
                if (kept.Count == 0)
                {
                    defMaps.RemoveAt(mapIdx);
                }
                else
                {
                    defMaps[mapIdx] = new PropertyMap(defMaps[mapIdx].Kind, defMaps[mapIdx].MapName, kept);
                }
                if (defMaps.Count == 0)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"ALTER COLUMN '{col.Name}' DROP DEFAULT leaving zero property maps in MSysObjects.LvProp is not recorded (evidence/r-q49-dt2-draftprops/ddl-default-alter-ado-accdb, ddl-default-alter-ado-mdb retain sibling column maps)"), default, _pageCount);
                }
            }
            int defBlobLen = PropertyBlob.Encode(defNames, defMaps).Length;
            if (defBlobLen <= LongValuePlan.InlinePayloadMax || defBlobLen > LongValuePlan.SingleRowPayloadMax)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER COLUMN {request.Kind} property blob ({defBlobLen} bytes) outside SingleRow LVAL range ({LongValuePlan.InlinePayloadMax + 1}..{LongValuePlan.SingleRowPayloadMax}) is not recorded (evidence/r-q49-dt2-draftprops/ddl-default-alter-ado-accdb, ddl-default-alter-ado-mdb)"), default, _pageCount);
            }
            if (TryFlushPendingQueryDef(workspace, out bool defFlushedQd, out SchemaOutcome? defQdFail))
            {
                return defQdFail!.Value;
            }
            ulong defExtent = _pageCount;
            AcceptOutcome defAccepted = workspace.AcceptSchemaChange(
                _cache,
                ObjectSemantics,
                p => CompileAlterColumnLvPropOnly(p, entry.Root, defNames, [.. defMaps], dateUpdateBits, workspace.SessionReservedPages(_cache), !workspace.HasGlobalMapActivity(_cache), out defExtent));
            return new SchemaOutcome(null, defAccepted, defAccepted.Accepted ? defExtent : _pageCount, PublishedAny: Published(defAccepted) || defFlushedQd);
        }

        // AlterColumnKind.ModifyTypeOrSize
        if (ColumnIsIndexed(table, col))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN on indexed column '{col.Name}' is not recorded"), default, _pageCount);
        }
        if ((col.ExtendedFlags & 0x01) != 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN on compressed Text column '{col.Name}' is not recorded"), default, _pageCount);
        }
        if (request.TargetType is not { } targetType)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "ALTER TABLE ALTER COLUMN ModifyTypeOrSize requires a TargetType"), default, _pageCount);
        }
        bool admittedTransition =
            (col.TypeCode == NativeTypes.Long && targetType == NewFieldType.Double && !isJet4Mdb && request.Route == SchemaRoute.Sql && request.DefaultValue is null)
            || (col.TypeCode == NativeTypes.Integer && targetType == NewFieldType.Long && !isJet4Mdb && request.Route == SchemaRoute.Sql && request.DefaultValue is null)
            || (col.TypeCode == NativeTypes.Double && targetType == NewFieldType.Text && request.Route == SchemaRoute.Sql && request.DefaultValue is null)
            || (col.TypeCode == NativeTypes.Text && targetType == NewFieldType.Long && !isJet4Mdb && request.Route == SchemaRoute.Sql && request.DefaultValue is null)
            || (col.TypeCode == NativeTypes.Long && targetType == NewFieldType.Text && request.DefaultValue is null
                && ((!isJet4Mdb && (request.Route == SchemaRoute.Sql || (request.Route == SchemaRoute.Ado && table.RowCount == 0))) || (isJet4Mdb && request.Route == SchemaRoute.Sql)))
            || (col.TypeCode == NativeTypes.Text && targetType == NewFieldType.Text && request.DefaultValue is null
                && !isJet4Mdb && request.Route == SchemaRoute.Sql && request.TargetSize * 2 != col.Length)
            || (col.TypeCode == NativeTypes.Text && targetType == NewFieldType.Text && request.DefaultValue is not null
                && request.Route == SchemaRoute.Ado && request.TargetSize * 2 > col.Length);
        if (!admittedTransition)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN '{col.Name}' from type 0x{col.TypeCode:X2} (len {col.Length}) to {targetType}({request.TargetSize}) on {(isJet4Mdb ? "Jet 4 MDB" : "ACCDB")} {request.Route} (rows={table.RowCount}, default={request.DefaultValue is not null}) is not recorded (recorded: ACCDB SQL Long->Double/Double->Text/Text widen+narrow, empty ACCDB ADO Long->Text, MDB SQL Long->Text, ADO Text widen+DEFAULT)"), default, _pageCount);
        }
        if (targetType == NewFieldType.Text && request.TargetSize is < 1 or > 255)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN '{col.Name}' to Text({request.TargetSize}) outside 1..255"), default, _pageCount);
        }

        List<string>? modNames = null;
        PropertyMap[]? modMaps = null;
        bool modSetDateUpdateBeforeSpill = false;
        if (!TryReadTableLvProp(entry, out LongValuePlan? modOldPlan, out List<string> existingModNames, out List<PropertyMap> existingModMaps, out SchemaRefusal? modLvRefusal))
        {
            return new SchemaOutcome(modLvRefusal, default, _pageCount);
        }
        if (request.DefaultValue is not null)
        {
            if (request.Route != SchemaRoute.Ado)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN ... DEFAULT on {request.Route} route is not recorded (ADO only)"), default, _pageCount);
            }
            if (modOldPlan is not { Form: LongValueForm.SingleRow } || existingModMaps.Any(m => m.Kind != PropertySectionKind.ColumnValues))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN '{col.Name}' ... DEFAULT when MSysObjects.LvProp is not already ColumnValues-only SingleRow LVAL is not recorded (evidence/r-q49-dt2-draftprops/ddl-default-alter-ado-accdb, ddl-default-alter-ado-mdb)"), default, _pageCount);
            }
            if (ClassifyDefaultValue(targetType, request.DefaultValue, out _, out string? modDefUndecided, isJet4Mdb) != DefaultValueCheckKind.Valid)
            {
                return new SchemaOutcome(new SchemaRefusal(null, modDefUndecided ?? "failing ALTER TABLE ALTER COLUMN DEFAULT post-failure bytes are not recorded"), default, _pageCount);
            }
            UpsertColumnProperty(existingModNames, existingModMaps, col.Name, DefaultValueProperty(request.DefaultValue));
            int modBlobLen = PropertyBlob.Encode(existingModNames, existingModMaps).Length;
            if (modBlobLen <= LongValuePlan.InlinePayloadMax || modBlobLen > LongValuePlan.SingleRowPayloadMax)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER COLUMN DEFAULT property blob ({modBlobLen} bytes) outside SingleRow LVAL range ({LongValuePlan.InlinePayloadMax + 1}..{LongValuePlan.SingleRowPayloadMax}) is not recorded"), default, _pageCount);
            }
            modNames = existingModNames;
            modMaps = [.. existingModMaps];
        }
        else if (modOldPlan is not null)
        {
            bool preserveExistingTableLvProp =
                request.Route == SchemaRoute.Sql
                && ((col.TypeCode == NativeTypes.Long && targetType == NewFieldType.Text)
                    || (col.TypeCode == NativeTypes.Double && targetType == NewFieldType.Text)
                    || (!isJet4Mdb && col.TypeCode == NativeTypes.Integer && targetType == NewFieldType.Long)
                    || (!isJet4Mdb && col.TypeCode == NativeTypes.Text && targetType is NewFieldType.Long or NewFieldType.Text));
            if (!preserveExistingTableLvProp)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN '{col.Name}' type/size change without DEFAULT on '{entry.Name}' with existing MSysObjects.LvProp is not recorded"), default, _pageCount);
            }
        }

        if (TableDefEncoder.SpecOf(table, out string? specFailure) is not { } spec)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s TableDef: {specFailure}"), default, _pageCount);
        }
        if (PinCopy(table.FirstPage) is not { } storedTdef || !LiveTableDefMatchesStored(storedTdef, spec))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s TableDef page {table.FirstPage} holds bytes its re-encoding does not reproduce (R-PRESERVE-1)"), default, _pageCount);
        }

        ushort newPhys = spec.MaxColumns;
        ushort newMaxCols = (ushort)(spec.MaxColumns + 1);
        ushort newVarCols = spec.VariableColumns;
        uint sortInfo = (uint)_sortOrder.Identifier | ((uint)_sortOrder.Reserved << 16) | ((uint)(byte)_sortOrder.Version << 24);
        ColumnSpec oldColSpec = spec.Columns[colIdx];
        ColumnSpec newColSpec;
        if (targetType is NewFieldType.Double or NewFieldType.Long)
        {
            int droppedCols = spec.MaxColumns - spec.Columns.Count;
            int droppedVarCols = spec.VariableColumns - table.Columns.Count(c => !c.IsFixed);
            if (droppedCols != droppedVarCols)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN '{col.Name}' to fixed {targetType} after an earlier dropped/altered fixed column (MaxColumns={spec.MaxColumns}, Columns={spec.Columns.Count}, DroppedVar={droppedVarCols}) is not recorded"), default, _pageCount);
            }
            int fixedEnd = 0;
            foreach (ColumnDescriptor existingCol in table.Columns)
            {
                if (existingCol.IsFixed && existingCol.TypeCode != NativeTypes.Boolean)
                {
                    fixedEnd = Math.Max(fixedEnd, existingCol.FixedOffset + existingCol.Length);
                }
            }
            ushort targetLength = targetType == NewFieldType.Double ? (ushort)8 : (ushort)4;
            if (fixedEnd + targetLength > ushort.MaxValue)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"fixed column bytes ({fixedEnd + targetLength}) exceed 16-bit FixedOffset range"), default, _pageCount);
            }
            newColSpec = oldColSpec with
            {
                TypeCode = targetType == NewFieldType.Double ? NativeTypes.Double : NativeTypes.Long,
                PhysicalNumber = newPhys,
                VariableIndex = spec.VariableColumns,
                TypeInfo = sortInfo,
                Flags = FixedColumnFlags,
                ExtendedFlags = 0x00,
                FixedOffset = (ushort)fixedEnd,
                Length = targetLength,
            };
        }
        else
        {
            ushort newVarIdx = spec.VariableColumns;
            newVarCols = (ushort)(spec.VariableColumns + 1);
            newColSpec = oldColSpec with
            {
                TypeCode = NativeTypes.Text,
                PhysicalNumber = newPhys,
                VariableIndex = newVarIdx,
                TypeInfo = sortInfo,
                Flags = VariableColumnFlags,
                ExtendedFlags = 0x00,
                FixedOffset = 0,
                Length = (ushort)(request.TargetSize * 2),
            };
        }

        List<ColumnSpec> newCols = [.. spec.Columns];
        newCols[colIdx] = newColSpec;
        TableDefSpec newSpec = spec with
        {
            MaxColumns = newMaxCols,
            VariableColumns = newVarCols,
            Columns = newCols,
        };
        int maxSinglePage = _d.PageSize - _d.TableDef.ContinuationDataOffset;
        int encodedLen = EncodedTableDefLength(newSpec);
        if (encodedLen > maxSinglePage)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s altered TableDef needs {encodedLen} bytes, exceeding one single-page TableDef ({maxSinglePage} bytes)"), default, _pageCount);
        }
        byte[] newTdefBytes = EncodeTableDefPreservingTail(newSpec, storedTdef);

        List<(uint Page, byte Slot, byte[] Body)> rowRewrites = [];
        if (table.RowCount > 0)
        {
            TableDefSegmentView? newStream = TableDefSegmentView.Open(table.FirstPage, pg => pg == table.FirstPage ? newTdefBytes : null, _d, 1, out string? newStreamFail);
            TableDefinition? newTable = newStream is null ? null : TableDefDecoder.Decode(newStream, table.FirstPage, _d, out newStreamFail);
            if (newTable is null)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"altered TableDef for '{entry.Name}' could not be decoded: {newStreamFail}"), default, _pageCount);
            }
            ColumnDescriptor newColDesc = newTable.Columns[colIdx];
            IReadOnlyList<uint>? ownedPages = UsageMaps.Pages(Source, _d, table.OwnedMap, _pageCount, out TraversalFailure? ownedFail);
            if (ownedPages is null)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s OwnedMap could not be read: {ownedFail?.Predicate}"), default, _pageCount);
            }
            byte[] workBuffer = new byte[RowEncoder.MaxOrdinaryRowBytes];
            uint rewrittenCount = 0;
            foreach (uint pageNum in ownedPages)
            {
                byte[]? pageCopy = PinCopy(pageNum);
                if (pageCopy is null)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name} data page {pageNum} could not be pinned"), default, _pageCount);
                }
                if (_d.DataPage.Kind.Read(pageCopy) != 0x01 || DataPages.IsLvalPage(pageCopy, _d))
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name} owned page {pageNum} is not an ordinary data page"), default, _pageCount);
                }
                int slotCount = (int)_d.DataPage.RowCount.Read(pageCopy);
                for (int slot = 0; slot < slotCount; slot++)
                {
                    SlotView? sv = DataPages.CheckedSlot(pageCopy, slot, _d, out string? slotFail);
                    if (sv is not { } view)
                    {
                        return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name} page {pageNum} slot {slot}: {slotFail}"), default, _pageCount);
                    }
                    if (view.Deleted)
                    {
                        continue;
                    }
                    if (view.Overflow)
                    {
                        return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN over overflow row ({pageNum}, {slot}) on '{entry.Name}' is not recorded"), default, _pageCount);
                    }
                    using RowView? resolved = RowResolver.Resolve(Source, _d, new RowId(pageNum, (byte)slot), out TraversalFailure? rowFail);
                    if (resolved is not { } rowView || rowView.Data != rowView.Root)
                    {
                        return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name} row ({pageNum}, {slot}) could not be resolved as an in-page row: {rowFail?.Predicate}"), default, _pageCount);
                    }
                    NativeValue oldVal = FieldDecoder.Read(rowView, table, col, Source, _d);
                    if (oldVal.Kind == NativeKind.Failed)
                    {
                        return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name} row ({pageNum}, {slot}) column '{col.Name}': {oldVal.Failure}"), default, _pageCount);
                    }
                    if (!TryConvertAlteredColumnValue(oldVal, targetType, request.TargetSize, out EncodedField newEncoded, out string? convFail))
                    {
                        return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN '{col.Name}' row ({pageNum}, {slot}): {convFail}"), default, _pageCount);
                    }
                    if (!RowEncoder.TryRewriteAlteredColumn(rowView.Body, table, newTable, newColDesc, newEncoded, _d, workBuffer, out int writtenLen, out string? rewriteFail))
                    {
                        return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN '{col.Name}' row ({pageNum}, {slot}): {rewriteFail}"), default, _pageCount);
                    }
                    byte[] newRowBytes = workBuffer.AsSpan(0, writtenLen).ToArray();
                    if (!DataPages.TryReplaceRow(pageCopy, slot, newRowBytes, _d, out string? repFail))
                    {
                        return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN '{col.Name}' row ({pageNum}, {slot}) does not fit in page {pageNum} (overflow/page split on ALTER COLUMN is not recorded): {repFail}"), default, _pageCount);
                    }
                    rowRewrites.Add((pageNum, (byte)slot, newRowBytes));
                    rewrittenCount++;
                }
            }
            if (rewrittenCount != table.RowCount)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name} scan rewrote {rewrittenCount} live rows, but TableDef.RowCount is {table.RowCount}"), default, _pageCount);
            }
        }

        if (TryFlushPendingQueryDef(workspace, out bool flushedQueryDef, out SchemaOutcome? qdFlushFail))
        {
            return qdFlushFail!.Value;
        }
        IReadOnlyList<uint> sessionReserved = workspace.SessionReservedPages(_cache);
        bool useSessionExtentReservation = !workspace.IsExclusiveSession(_cache) && !workspace.HasGlobalMapActivity(_cache);
        ulong extent = _pageCount;
        AcceptOutcome accepted = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileAlterModifyColumn(
                p,
                entry,
                table,
                newTdefBytes,
                rowRewrites,
                modNames,
                modMaps,
                modSetDateUpdateBeforeSpill,
                dateUpdateBits,
                sessionReserved,
                useSessionExtentReservation,
                out extent));
        return new SchemaOutcome(null, accepted, accepted.Accepted ? extent : _pageCount, PublishedAny: Published(accepted) || flushedQueryDef);
    }

    private CompiledChange CompileReseedCounter(
        FileParticipant p,
        TableDefinition table,
        uint newAutoNumberLast,
        int newIncrement)
    {
        var work = new Work(p);
        byte[] lastBytes = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(lastBytes, newAutoNumberLast);
        if (!work.Apply(new PageEdit(table.FirstPage, new BytePatch(_d.TableDef.AutoNumber.Offset, lastBytes), PageRole.Catalog)))
        {
            return work.NotWritten();
        }
        if (newIncrement != table.AutoNumberIncrement)
        {
            byte[] incBytes = new byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(incBytes, newIncrement);
            if (!work.Apply(new PageEdit(table.FirstPage, new BytePatch(_d.TableDef.AutoNumberIncrement.Offset, incBytes), PageRole.Catalog)))
            {
                return work.NotWritten();
            }
        }
        return work.Change(_cache);
    }

    private CompiledChange CompileAlterColumnLvPropOnly(
        FileParticipant p,
        RowId objectRow,
        IReadOnlyList<string> explicitNames,
        PropertyMap[] propMaps,
        ulong dateUpdateBits,
        IReadOnlyList<uint> sessionReserved,
        bool useSessionExtentReservation,
        out ulong extent)
    {
        extent = _pageCount;
        var work = new Work(p);
        var allocator = new PageAllocator(_cache, _d, _pageCount, sessionReserved);
        List<uint> releasedAtClose = [];
        List<uint> reservedExtentPages = [];
        if (!ApplyObjectProperties(
            work,
            p.Overlay,
            allocator,
            objectRow,
            propMaps,
            dateUpdateBits,
            releasedAtClose,
            explicitNames: explicitNames,
            useSessionExtentReservation: useSessionExtentReservation,
            reservedExtentPages: reservedExtentPages,
            allowSharedLvalPage: true))
        {
            return work.NotWritten();
        }
        if (allocator.NewlyReservedExtentPages.Count > 0)
        {
            reservedExtentPages.AddRange(allocator.NewlyReservedExtentPages);
            releasedAtClose.AddRange(allocator.NewlyReservedExtentPages);
        }
        extent = PageAllocator.ExtentOf(_cache, Math.Max(_pageCount, allocator.ExtentPages), p.Overlay);
        bool unreservedAlloc = allocator.AllocatedCount > allocator.ConsumedReservedPages.Count;
        return work.Change(
            _cache,
            releasedAtClose,
            hasReservedExtent: reservedExtentPages.Count > 0,
            reservedExtentPages: reservedExtentPages,
            consumedReservedPages: allocator.ConsumedReservedPages,
            allocatedGlobalMapPages: unreservedAlloc ? [.. allocator.AllocatedPages] : null,
            baseExtentPages: unreservedAlloc ? Math.Max(_pageCount, allocator.ExtentPages) : 0);
    }

    private CompiledChange CompileAlterModifyColumn(
        FileParticipant p,
        CatalogEntry entry,
        TableDefinition table,
        byte[] newTdefBytes,
        IReadOnlyList<(uint Page, byte Slot, byte[] Body)> rowRewrites,
        IReadOnlyList<string>? explicitNames,
        PropertyMap[]? propMaps,
        bool setDateUpdateBeforeSpill,
        ulong dateUpdateBits,
        IReadOnlyList<uint> sessionReserved,
        bool useSessionExtentReservation,
        out ulong extent)
    {
        extent = _pageCount;
        var work = new Work(p);
        var allocator = new PageAllocator(_cache, _d, _pageCount, sessionReserved);
        List<uint> releasedAtClose = [];
        List<uint> reservedExtentPages = [];
        if (!work.Apply(new PageEdit(table.FirstPage, new WholePage(newTdefBytes), PageRole.Catalog)))
        {
            return work.NotWritten();
        }
        foreach ((uint pageNum, byte slot, byte[] body) in rowRewrites)
        {
            if (!work.Apply(new PageEdit(pageNum, new DataPageReplaceRowDelta(slot, body, _d), PageRole.Data)))
            {
                return work.NotWritten();
            }
        }
        if (propMaps is not null)
        {
            if (setDateUpdateBeforeSpill && !work.SetDateUpdate(this, entry, dateUpdateBits))
            {
                return work.NotWritten();
            }
            if (!ApplyObjectProperties(
                work,
                p.Overlay,
                allocator,
                entry.Root,
                propMaps,
                dateUpdateBits,
                releasedAtClose,
                explicitNames: explicitNames,
                useSessionExtentReservation: useSessionExtentReservation,
                reservedExtentPages: reservedExtentPages,
                allowSharedLvalPage: true))
            {
                return work.NotWritten();
            }
        }
        else if (!work.SetDateUpdate(this, entry, dateUpdateBits))
        {
            return work.NotWritten();
        }
        if (allocator.NewlyReservedExtentPages.Count > 0)
        {
            reservedExtentPages.AddRange(allocator.NewlyReservedExtentPages);
            releasedAtClose.AddRange(allocator.NewlyReservedExtentPages);
        }
        extent = PageAllocator.ExtentOf(_cache, Math.Max(_pageCount, allocator.ExtentPages), p.Overlay);
        bool unreservedAlloc = allocator.AllocatedCount > allocator.ConsumedReservedPages.Count;
        return work.Change(
            _cache,
            releasedAtClose,
            hasReservedExtent: reservedExtentPages.Count > 0,
            reservedExtentPages: reservedExtentPages,
            consumedReservedPages: allocator.ConsumedReservedPages,
            allocatedGlobalMapPages: unreservedAlloc ? [.. allocator.AllocatedPages] : null,
            baseExtentPages: unreservedAlloc ? Math.Max(_pageCount, allocator.ExtentPages) : 0);
    }

    /// <summary>
    /// SQL/ADO <c>ALTER TABLE ... DROP COLUMN ...</c> (W-07 / R-CAT-1; <c>evidence/r-q44-ddl-alter-types/dropcol-*</c>):
    /// refuses any indexed/PK/FK column with ACE 3280 (0 bytes written); for an unindexed column, removes its column
    /// descriptor from the TableDef without changing <c>MaxColumns</c>, <c>VariableColumns</c>, or any surviving
    /// column's numbering/offset (re-encoding via <see cref="EncodeTableDefPreservingTail"/>), deletes an empty Memo
    /// column's two map slots from the table's map page, leaves existing data pages untouched, and updates
    /// <c>MSysObjects.DateUpdate</c>.
    /// </summary>
    public SchemaOutcome AlterDropColumn(TransactionCoordinator workspace, AlterDropColumnRequest request, ulong dateUpdateBits)
    {
        if (FileRefusal(allowJet4Mdb: true, out bool isJet4Mdb) is { } file)
        {
            return new SchemaOutcome(file, default, _pageCount);
        }
        if (workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "ALTER TABLE DROP COLUMN inside BeginTrans is not recorded"), default, _pageCount);
        }
        if (request.Route is not (SchemaRoute.Sql or SchemaRoute.Ado or SchemaRoute.Dao))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"AlterDropColumn on {request.Route} route is not recorded"), default, _pageCount);
        }
        bool isDao = request.Route == SchemaRoute.Dao;
        if (isDao && workspace.IsExclusiveSession(_cache))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "DAO TableDef.Fields.Delete in an exclusive session is not recorded (evidence/r-q57-ready-gate/dao-fields-delete-unindexed-accdb)"), default, _pageCount);
        }
        if (HasPendingCatalogCloseEdits(workspace))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "AlterDropColumn while deferred RenameIndex/SetTableAttributes Close edits are pending is not recorded"), _pageCount);
        }
        bool flushedPriorDeferred = false;
        if (workspace.TryPeekDeferredCatalogCommit(_cache, out DeferredCatalogCommit? pendingDeferred)
            && (isDao || pendingDeferred!.Kind == DeferredCatalogCommitKind.QueryDef || IsPendingDaoDropColumnCommit(pendingDeferred)))
        {
            // r-q57-ready-gate/dao-fields-delete-unindexed-accdb: a queued DAO Fields.Delete flushes (+1 on 0xE02)
            // at the start of the next Fields.Delete (even before a failing 3280 lookup on an indexed column).
            (MutationOpen flushOpen, string? flushDetail) = workspace.FlushDeferredCatalogCommit(_cache);
            if (flushOpen != MutationOpen.None)
            {
                return new SchemaOutcome(null, new AcceptOutcome(false, null, flushOpen, flushDetail), _pageCount);
            }
            flushedPriorDeferred = true;
        }
        CatalogSnapshot activeCatalog = flushedPriorDeferred
            ? (CatalogBootstrap.Open(_cache, _d, Math.Max(_pageCount, _cache.KnownExtentPages), out _, readProperties: false) ?? _catalog)
            : _catalog;
        CatalogEntry? foundEntry = null;
        if (activeCatalog.TablesContainer is { } containerId)
        {
            foreach (CatalogEntry candidate in activeCatalog.Entries)
            {
                if (candidate.Type == TableObjectType
                    && candidate.ParentId == containerId
                    && TablesContainerNamesEqual(candidate.Name, request.Table))
                {
                    foundEntry = candidate;
                    break;
                }
            }
        }
        if (foundEntry is not { } entry)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE DROP COLUMN on '{request.Table}', which the catalog does not list"), default, _pageCount, PublishedAny: flushedPriorDeferred);
        }
        if (CatalogObjectClassifier.IsHiddenComplexTableEntry(entry))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE DROP COLUMN on hidden complex backing table '{entry.Name}' is not recorded (BUG-CRB-061)"), default, _pageCount, PublishedAny: flushedPriorDeferred);
        }
        if (Table(entry, out string? tableFail) is not { } table)
        {
            return new SchemaOutcome(new SchemaRefusal(null, tableFail), default, _pageCount, PublishedAny: flushedPriorDeferred);
        }
        string[] colNames = [.. table.Columns.Select(c => c.Name)];
        if (!TryMatchFieldName(request.ColumnName, colNames, out int colIdx, out string? colUndecided))
        {
            return new SchemaOutcome(new SchemaRefusal(null, colUndecided), default, _pageCount, PublishedAny: flushedPriorDeferred);
        }
        if (colIdx < 0)
        {
            return new SchemaOutcome(new SchemaRefusal(isDao ? 3265 : 3381, null), default, _pageCount, PublishedAny: flushedPriorDeferred);
        }
        ColumnDescriptor col = table.Columns[colIdx];
        if (ColumnIsIndexed(table, col))
        {
            // evidence/r-q44-ddl-alter-types/dropcol-indexed-err-accdb-dao, r-q57-ready-gate/dao-fields-delete-unindexed-accdb:
            // ACE 3280, 0 extra bytes written after any prior deferred delete flush.
            return new SchemaOutcome(new SchemaRefusal(3280, null), default, _pageCount, PublishedAny: flushedPriorDeferred);
        }
        if (col.TypeCode == NativeTypes.Complex)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE DROP COLUMN on Complex (0x12) column '{col.Name}' is not recorded (BUG-CRB-061)"), default, _pageCount, PublishedAny: flushedPriorDeferred);
        }
        if (col.IsAutoNumber)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE DROP COLUMN on AutoNumber/COUNTER column '{col.Name}' is not recorded (evidence/r-q44-ddl-alter-types/dropcol-* records non-AutoNumber columns only)"), default, _pageCount, PublishedAny: flushedPriorDeferred);
        }
        if (table.Columns.Count <= 1)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE DROP COLUMN of the last remaining column '{col.Name}' on '{entry.Name}' is not recorded"), default, _pageCount, PublishedAny: flushedPriorDeferred);
        }
        if (!TryReadTableLvProp(entry, out LongValuePlan? oldPlan, out List<string> lvNames, out List<PropertyMap> baseMaps, out SchemaRefusal? lvRefusal))
        {
            return new SchemaOutcome(lvRefusal, default, _pageCount, PublishedAny: flushedPriorDeferred);
        }
        bool hasColumnValuesForDropped = oldPlan is not null
            && baseMaps.Any(m => m.Kind == PropertySectionKind.ColumnValues && string.Equals(m.MapName, col.Name, StringComparison.OrdinalIgnoreCase));
        bool hasOnlyAllowedObjectValues = oldPlan is null || baseMaps
            .Where(m => m.Kind != PropertySectionKind.ColumnValues)
            .All(m => m.Kind == PropertySectionKind.ObjectValues
                && m.MapName.Length == 0
                && m.Properties.All(p => FeatureMinVersionNames.Contains(p.Name, StringComparer.Ordinal)));
        bool tableHasCalculated = table.Columns.Any(c => ScalarCodecs.IsCalculated(c, _d.Payload));
        // evidence/r-q67-ready-gate/calc-recompute-and-text-date-accdb (69ae3fe147.a1 call 430): ALTER TABLE CD2 DROP COLUMN C drops calculated C when remaining SingleRow LvProp stays > InlinePayloadMax.
        bool allowSqlCalculatedLvPropUpdate = !isDao && hasColumnValuesForDropped && hasOnlyAllowedObjectValues && tableHasCalculated;
        if (oldPlan is not null
            && (!hasOnlyAllowedObjectValues
                || (!isDao && hasColumnValuesForDropped && !allowSqlCalculatedLvPropUpdate)))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE DROP COLUMN '{col.Name}' on '{entry.Name}' when MSysObjects.LvProp holds non-ColumnValues sections or a ColumnValues section for '{col.Name}' is not recorded"), default, _pageCount, PublishedAny: flushedPriorDeferred);
        }
        if (TableDefEncoder.SpecOf(table, out string? specFailure) is not { } spec)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s TableDef: {specFailure}"), default, _pageCount, PublishedAny: flushedPriorDeferred);
        }
        if (PinCopy(table.FirstPage) is not { } storedTdef || !LiveTableDefMatchesStored(storedTdef, spec))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s TableDef page {table.FirstPage} holds bytes its re-encoding does not reproduce (R-PRESERVE-1)"), default, _pageCount, PublishedAny: flushedPriorDeferred);
        }

        List<LvalColumnMapSpec> newLvalMaps = [.. spec.LvalColumnMaps];
        (uint MapPage, byte OwnedSlot, byte FreeSlot)? lvalMapsToDelete = null;
        bool colHasLvalMap = newLvalMaps.Any(m => m.PhysicalNumber == col.PhysicalNumber);
        if (col.UsesLongValueStorage || colHasLvalMap)
        {
            if (ScalarCodecs.IsCalculated(col, _d.Payload) && (col.CalculatedResultType == NativeTypes.Memo || col.TypeCode == NativeTypes.Memo || colHasLvalMap))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"NotModelled.DropCalculatedMemoColumn: ALTER TABLE DROP COLUMN / Fields.Delete of Calculated Memo column '{col.Name}' on '{entry.Name}' is not recorded"), default, _pageCount, PublishedAny: flushedPriorDeferred);
            }
            if (col.TypeCode == NativeTypes.Memo && (isJet4Mdb || isDao || table.RowCount > 0))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE DROP COLUMN MEMO '{col.Name}' on {(isJet4Mdb ? "Jet 4 MDB" : "ACCDB")} {request.Route} with {table.RowCount} rows is not recorded (evidence/r-q44-ddl-alter-types/dropcol-memo-empty-accdb-dao records empty ACCDB SQL)"), default, _pageCount, PublishedAny: flushedPriorDeferred);
            }
            if (col.TypeCode == NativeTypes.Ole && (isJet4Mdb || !isDao))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE DROP COLUMN OLE '{col.Name}' on {(isJet4Mdb ? "Jet 4 MDB" : "ACCDB")} {request.Route} is not recorded (evidence/r-q57-ready-gate/dao-fields-delete-unindexed-accdb records ACCDB DAO)"), default, _pageCount, PublishedAny: flushedPriorDeferred);
            }
            int lvIdx = newLvalMaps.FindIndex(m => m.PhysicalNumber == col.PhysicalNumber);
            if (lvIdx < 0)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"LVAL column '{col.Name}' has no LVAL map entry in '{entry.Name}' TableDef"), default, _pageCount, PublishedAny: flushedPriorDeferred);
            }
            LvalColumnMapSpec lvMap = newLvalMaps[lvIdx];
            if (lvMap.OwnedMap.Page != table.OwnedMap.Page || lvMap.FreeMap.Page != table.OwnedMap.Page)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"LVAL column '{col.Name}' maps are not on table map page {table.OwnedMap.Page}"), default, _pageCount, PublishedAny: flushedPriorDeferred);
            }
            IReadOnlyList<uint>? lvOwned = UsageMaps.Pages(Source, _d, lvMap.OwnedMap, _pageCount, out TraversalFailure? lvOwnedFail);
            IReadOnlyList<uint>? lvFree = UsageMaps.Pages(Source, _d, lvMap.FreeMap, _pageCount, out TraversalFailure? lvFreeFail);
            if (lvOwned is null || lvFree is null || lvOwned.Count > 0 || lvFree.Count > 0)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE DROP COLUMN '{col.Name}' with non-empty LVAL maps is not recorded ({lvOwnedFail?.Predicate ?? lvFreeFail?.Predicate ?? $"{lvOwned?.Count} owned"})"), default, _pageCount, PublishedAny: flushedPriorDeferred);
            }
            newLvalMaps.RemoveAt(lvIdx);
            lvalMapsToDelete = (table.OwnedMap.Page, lvMap.OwnedMap.Row, lvMap.FreeMap.Row);
        }

        List<ColumnSpec> remainingCols = [.. spec.Columns];
        remainingCols.RemoveAt(colIdx);
        TableDefSpec newSpec = spec with
        {
            Columns = remainingCols,
            LvalColumnMaps = newLvalMaps,
        };
        byte[] newTdefBytes = EncodeTableDefPreservingTail(newSpec, storedTdef);

        if (isDao)
        {
            if (TryBuildDeferredDaoDropColumn(
                entry,
                table,
                col,
                newTdefBytes,
                lvalMapsToDelete,
                hasColumnValuesForDropped ? (oldPlan!, lvNames, baseMaps) : null,
                dateUpdateBits,
                out DeferredCatalogCommit? deferredDrop,
                out string? dropFail) is not true)
            {
                return new SchemaOutcome(new SchemaRefusal(null, dropFail), default, _pageCount, PublishedAny: flushedPriorDeferred);
            }
            workspace.SetDeferredCatalogCommit(_cache, deferredDrop!);
            return new SchemaOutcome(null, new AcceptOutcome(true, null, MutationOpen.None, null), _pageCount, PublishedAny: flushedPriorDeferred);
        }

        (uint OldPage, byte OldSlot, byte NewSlot, byte[] FilteredBlob, byte[] NewLvPropField)? sqlLvPropUpdate = null;
        if (allowSqlCalculatedLvPropUpdate)
        {
            PropertyMap[] filteredMaps = [.. baseMaps.Where(m => !(m.Kind == PropertySectionKind.ColumnValues && string.Equals(m.MapName, col.Name, StringComparison.OrdinalIgnoreCase)))];
            if (filteredMaps.Length == 0 || oldPlan!.Form != LongValueForm.SingleRow)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE DROP COLUMN '{col.Name}' whose MSysObjects.LvProp leaves {filteredMaps.Length} section(s) from {oldPlan?.Form} is not recorded"), default, _pageCount, PublishedAny: flushedPriorDeferred);
            }
            byte[] filteredBlob = PropertyBlob.Encode(lvNames, filteredMaps);
            if (filteredBlob.Length <= LongValuePlan.InlinePayloadMax || filteredBlob.Length > LongValuePlan.SingleRowPayloadMax)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE DROP COLUMN '{col.Name}' whose MSysObjects.LvProp blob becomes {filteredBlob.Length} bytes is not recorded"), default, _pageCount, PublishedAny: flushedPriorDeferred);
            }
            uint oldPage = oldPlan.First.Page;
            byte oldSlot = oldPlan.First.Row;
            byte[]? oldLvalPage = PinCopy(oldPage);
            if (oldLvalPage is null)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"MSysObjects.LvProp LVAL page {oldPage} could not be pinned"), default, _pageCount, PublishedAny: flushedPriorDeferred);
            }
            int freeBytes = (int)_d.DataPage.FreeCount.Read(oldLvalPage);
            int rowCount = (int)_d.DataPage.RowCount.Read(oldLvalPage);
            int needed = filteredBlob.Length + _d.DataPage.SlotEntryBytes;
            if (freeBytes < needed || rowCount >= _d.DataPage.WriterSlotLimit)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"MSysObjects.LvProp LVAL page {oldPage} lacks room ({freeBytes} B free, {needed} B needed) for ALTER TABLE DROP COLUMN"), default, _pageCount, PublishedAny: flushedPriorDeferred);
            }
            byte newSlot = (byte)rowCount;
            byte[] newLvPropField = LongValuePlan.EncodeReference(LongValueForm.SingleRow, (uint)filteredBlob.Length, new RowLocator(oldPage, newSlot), 0);
            sqlLvPropUpdate = (oldPage, oldSlot, newSlot, filteredBlob, newLvPropField);
        }

        AcceptOutcome accepted = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileAlterDropColumn(p, entry, table, newTdefBytes, lvalMapsToDelete, dateUpdateBits, sqlLvPropUpdate));
        return new SchemaOutcome(null, accepted, _pageCount, PublishedAny: Published(accepted) || flushedPriorDeferred);
    }

    private bool TryBuildDeferredDaoDropColumn(
        CatalogEntry entry,
        TableDefinition table,
        ColumnDescriptor col,
        byte[] newTdefBytes,
        (uint MapPage, byte OwnedSlot, byte FreeSlot)? lvalMapsToDelete,
        (LongValuePlan OldPlan, List<string> Names, List<PropertyMap> BaseMaps)? lvPropUpdate,
        ulong dateUpdateBits,
        out DeferredCatalogCommit? deferredCommit,
        out string? failure)
    {
        deferredCommit = null;
        failure = null;
        List<PageEdit> edits = [];
        List<LockResource> footprint = [];
        static void AddLock(List<LockResource> list, LockResource r)
        {
            if (!list.Contains(r))
            {
                list.Add(r);
            }
        }

        if (lvalMapsToDelete is { } mm)
        {
            edits.Add(new PageEdit(mm.MapPage, new DataPageDeleteDelta(mm.OwnedSlot, _d), PageRole.Map));
            edits.Add(new PageEdit(mm.MapPage, new DataPageDeleteDelta(mm.FreeSlot, _d), PageRole.Map));
            AddLock(footprint, new LockResource(mm.MapPage, LockPurpose.Map));
        }
        edits.Add(new PageEdit(table.FirstPage, new WholePage(newTdefBytes), PageRole.Catalog));
        AddLock(footprint, new LockResource(table.FirstPage, LockPurpose.TableDef));

        byte[]? newLvPropField = null;
        if (lvPropUpdate is { } lv)
        {
            PropertyMap[] filteredMaps = [.. lv.BaseMaps.Where(m => !(m.Kind == PropertySectionKind.ColumnValues && string.Equals(m.MapName, col.Name, StringComparison.OrdinalIgnoreCase)))];
            if (filteredMaps.Length == 0 || lv.OldPlan.Form != LongValueForm.SingleRow)
            {
                failure = $"DAO TableDef.Fields.Delete '{col.Name}' whose MSysObjects.LvProp leaves {filteredMaps.Length} section(s) from {lv.OldPlan.Form} is not recorded";
                return false;
            }
            byte[] filteredBlob = PropertyBlob.Encode(lv.Names, filteredMaps);
            if (filteredBlob.Length <= LongValuePlan.InlinePayloadMax || filteredBlob.Length > LongValuePlan.SingleRowPayloadMax)
            {
                failure = $"DAO TableDef.Fields.Delete '{col.Name}' whose MSysObjects.LvProp blob becomes {filteredBlob.Length} bytes (outside SingleRow LVAL) is not recorded";
                return false;
            }
            uint oldPage = lv.OldPlan.First.Page;
            byte oldSlot = lv.OldPlan.First.Row;
            byte[]? oldLvalPage = PinCopy(oldPage);
            if (oldLvalPage is null)
            {
                failure = $"MSysObjects.LvProp LVAL page {oldPage} could not be pinned";
                return false;
            }
            int freeBytes = (int)_d.DataPage.FreeCount.Read(oldLvalPage);
            int rowCount = (int)_d.DataPage.RowCount.Read(oldLvalPage);
            int needed = filteredBlob.Length + _d.DataPage.SlotEntryBytes;
            if (freeBytes < needed || rowCount >= _d.DataPage.WriterSlotLimit)
            {
                failure = $"MSysObjects.LvProp LVAL page {oldPage} lacks room ({freeBytes} B free, {needed} B needed) for DAO TableDef.Fields.Delete";
                return false;
            }
            byte newSlot = (byte)rowCount;
            edits.Add(new PageEdit(oldPage, new LvalAppendDelta(filteredBlob, newSlot, _d), PageRole.Data));
            edits.Add(new PageEdit(oldPage, new LvalDeleteDelta(oldSlot, _d), PageRole.Data));
            AddLock(footprint, new LockResource(oldPage, LockPurpose.DataPage));
            newLvPropField = LongValuePlan.EncodeReference(LongValueForm.SingleRow, (uint)filteredBlob.Length, new RowLocator(oldPage, newSlot), 0);
        }

        if (!TryBuildObjectRowUpdateEdit(entry, newLvPropField, newFlags: null, dateUpdateBits, pageBytesOverride: default, out PageEdit objEdit, out failure))
        {
            return false;
        }
        edits.Add(objEdit);
        AddLock(footprint, new LockResource(entry.Root.Page, LockPurpose.DataPage));

        deferredCommit = new DeferredCatalogCommit(edits, footprint, Kind: DeferredCatalogCommitKind.TableDefAppend);
        return true;
    }

    private CompiledChange CompileAlterDropColumn(
        FileParticipant p,
        CatalogEntry entry,
        TableDefinition table,
        byte[] newTdefBytes,
        (uint MapPage, byte OwnedSlot, byte FreeSlot)? memoMapsToDelete,
        ulong dateUpdateBits,
        (uint OldPage, byte OldSlot, byte NewSlot, byte[] FilteredBlob, byte[] NewLvPropField)? lvPropUpdate = null)
    {
        var work = new Work(p);
        if (memoMapsToDelete is { } mm)
        {
            if (!work.Apply(new PageEdit(mm.MapPage, new DataPageDeleteDelta(mm.OwnedSlot, _d), PageRole.Map))
                || !work.Apply(new PageEdit(mm.MapPage, new DataPageDeleteDelta(mm.FreeSlot, _d), PageRole.Map)))
            {
                return work.NotWritten();
            }
        }
        if (!work.Apply(new PageEdit(table.FirstPage, new WholePage(newTdefBytes), PageRole.Catalog)))
        {
            return work.NotWritten();
        }
        if (lvPropUpdate is { } lv)
        {
            if (!work.Apply(new PageEdit(lv.OldPage, new LvalAppendDelta(lv.FilteredBlob, lv.NewSlot, _d), PageRole.Data))
                || !work.Apply(new PageEdit(lv.OldPage, new LvalDeleteDelta(lv.OldSlot, _d), PageRole.Data)))
            {
                return work.NotWritten();
            }
            if (!TryBuildObjectRowUpdateEdit(entry, lv.NewLvPropField, newFlags: null, dateUpdateBits, pageBytesOverride: default, out PageEdit objEdit, out string? objFailure))
            {
                work.Fail(objFailure!);
                return work.NotWritten();
            }
            if (!work.Apply(objEdit))
            {
                return work.NotWritten();
            }
            return work.Change(_cache);
        }
        if (!work.SetDateUpdate(this, entry, dateUpdateBits))
        {
            return work.NotWritten();
        }
        return work.Change(_cache);
    }

    /// <summary>
    /// DAO <c>TableDef.Fields(col).Name = newName</c> (W-07 / R-CAT-1, R-PRESERVE-1;
    /// <c>evidence/r-q55-cat-pct/rename-col-idx-rel-bytes</c>, <c>rename-col-val-bytes</c>,
    /// <c>r-cat-1/rename-column</c>, <c>r-cat-1b/rename-field-in-*</c>):
    /// rewrites the TableDef column name (indexes reference columns by <c>PhysicalNumber</c>, so index keys and blocks stay
    /// untouched), updates any matching <c>ColumnValues</c> map key in <c>MSysObjects.LvProp</c> without rewriting
    /// <c>TableDef.ValidationRule</c> or saved <c>QueryDef</c> SQL, updates <c>MSysObjects.DateUpdate</c>, and propagates
    /// the column name into matching <c>MSysRelationships</c> rows (<c>szColumn</c> / <c>szReferencedColumn</c>).
    /// </summary>
    public SchemaOutcome RenameColumn(TransactionCoordinator workspace, RenameColumnRequest request, ulong dateUpdateBits)
    {
        if (FileRefusal(allowJet4Mdb: false) is { } file)
        {
            return new SchemaOutcome(file, default, _pageCount);
        }
        if (workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "RenameColumn inside BeginTrans is not recorded"), default, _pageCount);
        }
        // Exclusive-session RenameColumn is recorded by evidence/r-q2-fmt-sort/calc-recompute-accdb call 207 (CD2.Fields("A").Name = "A2").
        if (request.Route != SchemaRoute.Dao)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"RenameColumn on {request.Route} route is not recorded (only DAO Field.Name put is recorded)"), default, _pageCount);
        }
        if (FlushPendingDaoDropColumn(workspace, out bool flushedDaoDrop, out CatalogSnapshot activeRenameCatalog) is { } renameFlushFail)
        {
            return renameFlushFail;
        }
        return WithFlushedDaoDrop(
            RenameColumnCore(workspace, request, dateUpdateBits, activeRenameCatalog),
            flushedDaoDrop);
    }

    private SchemaOutcome RenameColumnCore(
        TransactionCoordinator workspace,
        RenameColumnRequest request,
        ulong dateUpdateBits,
        CatalogSnapshot activeRenameCatalog)
    {
        DeferredCatalogCommit? priorDeferred = null;
        if (workspace.HasDeferredDeleteCounts(_cache)
            || (workspace.TryPeekDeferredCatalogCommit(_cache, out priorDeferred) && priorDeferred!.Kind != DeferredCatalogCommitKind.TableDefAppend)
            || HasPendingCatalogCloseEdits(workspace))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "RenameColumn while deferred catalog/delete counts are pending is not recorded"), _pageCount);
        }
        if (FindTableIn(activeRenameCatalog, request.Table) is not { } entry || entry.Type != TableObjectType || (entry.Flags & unchecked((int)0x80000002)) != 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"RenameColumn on '{request.Table}' (missing, system, or linked table) is not recorded"), default, _pageCount);
        }
        if (Table(entry, out string? tableFail) is not { } table)
        {
            return new SchemaOutcome(new SchemaRefusal(null, tableFail), default, _pageCount);
        }
        string[] colNames = [.. table.Columns.Select(c => c.Name)];
        if (!TryMatchFieldName(request.ColumnName, colNames, out int colIdx, out string? colUndecided))
        {
            return new SchemaOutcome(new SchemaRefusal(null, colUndecided), default, _pageCount);
        }
        if (colIdx < 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"column '{request.ColumnName}' was not found on table '{entry.Name}'"), default, _pageCount);
        }
        ColumnDescriptor col = table.Columns[colIdx];
        if (!IsValidName(request.NewName) || request.NewName.Length > 64)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"RenameColumn to invalid or >64-char name '{request.NewName}' is not recorded (error number not probed in r-q55)"), default, _pageCount);
        }
        for (int i = 0; i < colNames.Length; i++)
        {
            FieldNameClash clash = FieldNameLookupClashOf(colNames[i], request.NewName, _sortOrder, out string? clashUndecided);
            if (clash == FieldNameClash.Undecided)
            {
                return new SchemaOutcome(new SchemaRefusal(null, clashUndecided), default, _pageCount);
            }
            if (clash == FieldNameClash.Duplicate)
            {
                string why = i == colIdx
                    ? $"no-op or case-only RenameColumn '{col.Name}' -> '{request.NewName}' is not recorded"
                    : $"RenameColumn '{col.Name}' -> '{request.NewName}' duplicates existing column '{colNames[i]}' (error number not probed in r-q55)";
                return new SchemaOutcome(new SchemaRefusal(null, why), default, _pageCount);
            }
        }
        // r-q2-fmt-sort/calc-recompute-accdb call 207: renaming a base column on a table with calculated columns succeeds
        // while leaving dependent calculated expressions stale;
        // r-q78-dao-inproc-ready-gate/cplx-calc-rename-pages (6ab1f9442f.a1 calls 59..66) & r-cplx-rebuild/desc-rename-drop:
        // renaming a complex column (0x12) updates TDEF column name, MSysObjects.DateUpdate, and MSysComplexColumns.ColumnName;
        // renaming a calculated column itself or a non-complex column on a table owning complex columns stays refused.
        bool isComplexColumn = col.TypeCode == 0x12;
        bool tableHasComplex = table.Columns.Any(c => c.TypeCode == 0x12);
        if (ScalarCodecs.IsCalculated(col, _d.Payload) || (tableHasComplex && !isComplexColumn))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"RenameColumn on table '{entry.Name}' with complex or calculated column '{col.Name}' is not recorded"), default, _pageCount);
        }
        TableDefinition? complexColsTable = null;
        RowId? complexColRoot = null;
        if (isComplexColumn)
        {
            if (workspace.IsExclusiveSession(_cache) || priorDeferred is not null)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"RenameColumn on complex column '{entry.Name}.{col.Name}' in exclusive mode or with pending deferred catalog commit is not recorded (r-q78-dao-inproc-ready-gate/cplx-calc-rename-pages)"), default, _pageCount);
            }
            if (SystemTable("MSysComplexColumns", out string? ccTableFail) is not { } ccTable)
            {
                return new SchemaOutcome(new SchemaRefusal(null, ccTableFail), default, _pageCount);
            }
            IReadOnlyList<SystemRow>? ccRows = SystemTables.Read(
                _cache,
                _d,
                _catalog,
                _pageCount,
                "MSysComplexColumns",
                [("ConceptualTableID", NativeTypes.Long), ("ColumnName", NativeTypes.Text)],
                out string? ccReadFail,
                _overlay);
            if (ccRows is null)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"MSysComplexColumns could not be read: {ccReadFail}"), default, _pageCount);
            }
            foreach (SystemRow ccRow in ccRows)
            {
                if ((int)ccRow[0].Integer != entry.Id)
                {
                    continue;
                }
                FieldNameClash ccClash = FieldNameLookupClashOf(ccRow[1].Text ?? "", col.Name, _sortOrder, out string? ccUndecided);
                if (ccClash == FieldNameClash.Undecided)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, ccUndecided), default, _pageCount);
                }
                if (ccClash == FieldNameClash.Duplicate)
                {
                    if (complexColRoot is not null)
                    {
                        return new SchemaOutcome(new SchemaRefusal(null, $"multiple MSysComplexColumns rows match '{entry.Name}.{col.Name}'"), default, _pageCount);
                    }
                    complexColRoot = ccRow.Root;
                }
            }
            if (complexColRoot is null)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"no MSysComplexColumns row matches complex column '{entry.Name}.{col.Name}'"), default, _pageCount);
            }
            complexColsTable = ccTable;
        }
        if (TableDefEncoder.SpecOf(table, out string? specFailure) is not { } spec)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s TableDef: {specFailure}"), default, _pageCount);
        }
        if (PinCopy(table.FirstPage) is not { } storedTdef || !LiveTableDefMatchesStored(storedTdef, spec))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s TableDef page {table.FirstPage} holds bytes its re-encoding does not reproduce (R-PRESERVE-1)"), default, _pageCount);
        }
        if (!TryReadTableLvProp(entry, out _, out List<string> lvNames, out List<PropertyMap> lvMaps, out SchemaRefusal? lvRefusal))
        {
            return new SchemaOutcome(lvRefusal, default, _pageCount);
        }
        if (lvMaps.Any(m => m.Kind == PropertySectionKind.ObjectValues && m.Properties.Any(p => string.Equals(p.Name, "CheckConstraints", StringComparison.Ordinal))))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"RenameColumn on '{entry.Name}' with CheckConstraints is not recorded"), default, _pageCount);
        }
        PropertyMap[]? updatedLvMaps = null;
        for (int i = 0; i < lvMaps.Count; i++)
        {
            PropertyMap map = lvMaps[i];
            if (map.Kind != PropertySectionKind.ColumnValues || map.MapName is null)
            {
                continue;
            }
            FieldNameClash mapClash = FieldNameLookupClashOf(map.MapName, col.Name, _sortOrder, out string? mapUndecided);
            if (mapClash == FieldNameClash.Undecided)
            {
                return new SchemaOutcome(new SchemaRefusal(null, mapUndecided), default, _pageCount);
            }
            if (mapClash == FieldNameClash.Duplicate)
            {
                updatedLvMaps ??= [.. lvMaps];
                updatedLvMaps[i] = new PropertyMap(map.Kind, request.NewName, map.Properties);
            }
        }
        if (SystemTable(_d.Catalog.RelationshipTableName, out string? relTableFail) is not { } relTable)
        {
            return new SchemaOutcome(new SchemaRefusal(null, relTableFail), default, _pageCount);
        }
        IReadOnlyList<SystemRow>? relRows = SystemTables.Read(_cache, _d, _catalog, _pageCount, _d.Catalog.RelationshipTableName, _d.Catalog.RelationshipFields, out string? relReadFail, _overlay);
        if (relRows is null)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"MSysRelationships could not be read: {relReadFail}"), default, _pageCount);
        }
        List<(RowId Root, bool RenameFkCol, bool RenamePkCol)> relUpdates = [];
        foreach (SystemRow r in relRows)
        {
            string obj = r[1].Text ?? "";
            string fkCol = r[2].Text ?? "";
            string refObj = r[3].Text ?? "";
            string pkCol = r[4].Text ?? "";
            bool renameFk = false;
            if (TablesContainerNamesEqual(obj, entry.Name))
            {
                FieldNameClash c = FieldNameLookupClashOf(fkCol, col.Name, _sortOrder, out string? cu);
                if (c == FieldNameClash.Undecided)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, cu), default, _pageCount);
                }
                renameFk = c == FieldNameClash.Duplicate;
            }
            bool renamePk = false;
            if (TablesContainerNamesEqual(refObj, entry.Name))
            {
                FieldNameClash c = FieldNameLookupClashOf(pkCol, col.Name, _sortOrder, out string? cu);
                if (c == FieldNameClash.Undecided)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, cu), default, _pageCount);
                }
                renamePk = c == FieldNameClash.Duplicate;
            }
            if (renameFk || renamePk)
            {
                relUpdates.Add((r.Root, renameFk, renamePk));
            }
        }
        if (isComplexColumn && (updatedLvMaps is not null || relUpdates.Count > 0))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"RenameColumn on complex column '{entry.Name}.{col.Name}' with LvProp ColumnValues or MSysRelationships updates is not recorded (r-q78-dao-inproc-ready-gate/cplx-calc-rename-pages)"), default, _pageCount);
        }

        List<ColumnSpec> newCols = [.. spec.Columns];
        newCols[colIdx] = newCols[colIdx] with { Name = request.NewName };
        TableDefSpec newSpec = spec with { Columns = newCols };
        int maxSinglePage = _d.PageSize - _d.TableDef.ContinuationDataOffset;
        int encodedLen = EncodedTableDefLength(newSpec);
        if (encodedLen > maxSinglePage)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s altered TableDef needs {encodedLen} bytes, exceeding one single-page TableDef ({maxSinglePage} bytes)"), default, _pageCount);
        }
        byte[] newTdefBytes = EncodeTableDefPreservingTail(newSpec, storedTdef);

        IReadOnlyList<uint> sessionReserved = workspace.SessionReservedPages(_cache);
        bool useSessionExtentReservation = !workspace.IsExclusiveSession(_cache) && !workspace.HasGlobalMapActivity(_cache);
        ulong extent = _pageCount;
        AcceptOutcome accepted = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileRenameColumn(
                p,
                entry,
                table,
                newTdefBytes,
                updatedLvMaps is null ? null : lvNames,
                updatedLvMaps,
                relTable,
                relUpdates,
                complexColsTable,
                complexColRoot,
                request.NewName,
                dateUpdateBits,
                sessionReserved,
                useSessionExtentReservation,
                priorDeferred,
                out extent),
            allowPendingDeferredKind: priorDeferred?.Kind);
        if (priorDeferred is not null && Published(accepted))
        {
            workspace.ClearDeferredCatalogCommit(_cache);
        }
        if (complexColRoot is not null && Published(accepted))
        {
            // r-q78-dao-inproc-ready-gate/cplx-calc-rename-pages (6ab1f9442f.a1 before-rename-close -> after-field-rename-close):
            // complex column rename advances page 0 offset 3586 by +2 (TDEF/MSysObjects commit + MSysComplexColumns commit).
            (MutationOpen counterOpen, string? counterDetail) = workspace.PublishCounterCommit(_cache);
            if (counterOpen != MutationOpen.None)
            {
                return new SchemaOutcome(null, new AcceptOutcome(false, null, counterOpen, counterDetail), extent, PublishedAny: true);
            }
        }
        return new SchemaOutcome(null, accepted, accepted.Accepted ? extent : _pageCount, PublishedAny: Published(accepted));
    }

    private CompiledChange CompileRenameColumn(
        FileParticipant p,
        CatalogEntry entry,
        TableDefinition table,
        byte[] newTdefBytes,
        IReadOnlyList<string>? lvNames,
        PropertyMap[]? updatedLvMaps,
        TableDefinition relTable,
        IReadOnlyList<(RowId Root, bool RenameFkCol, bool RenamePkCol)> relUpdates,
        TableDefinition? complexColsTable,
        RowId? complexColRoot,
        string newColName,
        ulong dateUpdateBits,
        IReadOnlyList<uint> sessionReserved,
        bool useSessionExtentReservation,
        DeferredCatalogCommit? absorbedDeferred,
        out ulong extent)
    {
        extent = _pageCount;
        var work = new Work(p);
        if (absorbedDeferred is not null)
        {
            foreach (PageEdit edit in absorbedDeferred.Edits)
            {
                if (!work.Apply(edit))
                {
                    return work.NotWritten();
                }
            }
        }
        var allocator = new PageAllocator(_cache, _d, _pageCount, sessionReserved);
        List<uint> releasedAtClose = [];
        List<uint> reservedExtentPages = [];
        if (!work.Apply(new PageEdit(table.FirstPage, new WholePage(newTdefBytes), PageRole.Catalog)))
        {
            return work.NotWritten();
        }
        if (updatedLvMaps is not null)
        {
            if (!ApplyObjectProperties(
                work,
                p.Overlay,
                allocator,
                entry.Root,
                updatedLvMaps,
                dateUpdateBits,
                releasedAtClose,
                explicitNames: lvNames,
                useSessionExtentReservation: useSessionExtentReservation,
                allowShrinkToInline: true,
                allowTwoPageChain: true,
                refuse65ByteBlob: false,
                reservedExtentPages: reservedExtentPages,
                allowSharedLvalPage: true))
            {
                return work.NotWritten();
            }
        }
        else if (!work.SetDateUpdate(this, entry, dateUpdateBits))
        {
            return work.NotWritten();
        }
        if (relUpdates.Count > 0)
        {
            int szColOrd = Ordinal(relTable, "szColumn");
            int szRefColOrd = Ordinal(relTable, "szReferencedColumn");
            foreach ((RowId relRoot, bool renameFk, bool renamePk) in relUpdates)
            {
                if (!work.UpdateRow(this, relTable, _d.Catalog.RelationshipTableName, relRoot, values =>
                {
                    if (renameFk)
                    {
                        values[szColOrd] = new NativeValue(NativeKind.Text) { Text = newColName };
                    }
                    if (renamePk)
                    {
                        values[szRefColOrd] = new NativeValue(NativeKind.Text) { Text = newColName };
                    }
                }))
                {
                    return work.NotWritten();
                }
            }
        }
        if (complexColsTable is not null && complexColRoot is { } ccRoot)
        {
            int colNameOrd = Ordinal(complexColsTable, "ColumnName");
            if (!work.UpdateRow(this, complexColsTable, "MSysComplexColumns", ccRoot, values =>
            {
                values[colNameOrd] = new NativeValue(NativeKind.Text) { Text = newColName };
            }))
            {
                return work.NotWritten();
            }
        }
        if (allocator.NewlyReservedExtentPages.Count > 0)
        {
            reservedExtentPages.AddRange(allocator.NewlyReservedExtentPages);
            releasedAtClose.AddRange(allocator.NewlyReservedExtentPages);
        }
        extent = PageAllocator.ExtentOf(_cache, Math.Max(_pageCount, allocator.ExtentPages), p.Overlay);
        bool unreservedAlloc = allocator.AllocatedCount > allocator.ConsumedReservedPages.Count;
        return work.Change(
            _cache,
            releasedAtClose,
            hasReservedExtent: reservedExtentPages.Count > 0,
            reservedExtentPages: reservedExtentPages,
            consumedReservedPages: allocator.ConsumedReservedPages,
            allocatedGlobalMapPages: unreservedAlloc ? [.. allocator.AllocatedPages] : null,
            baseExtentPages: unreservedAlloc ? Math.Max(_pageCount, allocator.ExtentPages) : 0);
    }

    /// <summary>
    /// DAO <c>TableDefs(table).Name = newName</c> (W-07 / R-CAT-1, R-PRESERVE-1;
    /// <c>evidence/r-q55-cat-pct/rename-table-qd-rel-bytes</c>, <c>r-q-fmt-sort/rename-variants-accdb</c>,
    /// <c>r-cat-1b/rename-table-in-relation</c>, <c>r-cat-1b/rename-table-dependent-query</c>,
    /// <c>r-q49/held-tabledefs-dao-mutations-*</c>):
    /// updates the table's <c>MSysObjects.Name</c> (updating the <c>ParentIdName</c> index and leaving the <c>Id</c>
    /// index and TDEF page untouched) and <c>MSysObjects.DateUpdate</c>, propagates the new table name into matching
    /// <c>MSysRelationships</c> rows (<c>szObject</c> / <c>szReferencedObject</c> and their indexes), and leaves saved
    /// <c>QueryDef</c> SQL untouched.
    /// </summary>
    public SchemaOutcome RenameTable(TransactionCoordinator workspace, RenameTableRequest request, ulong dateUpdateBits)
    {
        if (FileRefusal(allowJet4Mdb: true, out bool isJet4Mdb) is { } file)
        {
            return new SchemaOutcome(file, default, _pageCount);
        }
        if (workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "RenameTable inside BeginTrans is not recorded"), default, _pageCount);
        }
        if (isJet4Mdb && workspace.IsExclusiveSession(_cache))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "RenameTable in an exclusive Jet 4 MDB session is not recorded (evidence/r-q76-lab-ready-gate/jet4-mdb-ddl-fields-delete-rename-relations-and-union records shared MDB)"), default, _pageCount);
        }
        if (request.Route != SchemaRoute.Dao)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"RenameTable on {request.Route} route is not recorded (only DAO TableDef.Name put is recorded)"), default, _pageCount);
        }
        DeferredCatalogCommit? priorDeferred = null;
        bool exclusiveAccdb = !isJet4Mdb && workspace.IsExclusiveSession(_cache);
        IReadOnlyList<PageEdit> allCloseEdits = workspace.PeekDeferredCloseEdits(_cache);
        List<PageEdit> absorbedCloseEdits = [];
        List<PageEdit> remainingCloseEdits = [];
        if (exclusiveAccdb && !HasNonObjectRowCatalogCloseEdits(workspace))
        {
            absorbedCloseEdits.AddRange(allCloseEdits);
        }
        else if (!exclusiveAccdb && !HasPendingCatalogCloseEdits(workspace))
        {
            // evidence/r-q61-ready-gate/dao-draft-setters-after-attach-txn-accdb (0ce50534c5): pre-Close DAO TableDef.Name
            // rename absorbs pending MSysObjects count edits (page 2) while leaving MSysACEs counts (page 3) deferred
            // until Database.Close.
            uint objectsPage = _catalog.ObjectTable.FirstPage;
            foreach (PageEdit edit in allCloseEdits)
            {
                if (edit.Page == objectsPage && edit.Delta is TableDefUniqueCountsDelta)
                {
                    absorbedCloseEdits.Add(edit);
                }
                else
                {
                    remainingCloseEdits.Add(edit);
                }
            }
        }
        if (workspace.HasDeferredDeleteCounts(_cache)
            || (workspace.TryPeekDeferredCatalogCommit(_cache, out priorDeferred) && priorDeferred!.Kind != DeferredCatalogCommitKind.TableDefAppend)
            || (exclusiveAccdb ? HasNonObjectRowCatalogCloseEdits(workspace) : HasPendingCatalogCloseEdits(workspace)))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "RenameTable while deferred catalog/delete counts are pending is not recorded"), _pageCount);
        }
        CatalogEntry? entry = FindTable(request.Table);
        bool isLinkedTable = entry?.Type == (short)6;
        if (entry is null || (!isLinkedTable && entry.Type != TableObjectType) || (entry.Flags & unchecked((int)0x80000002)) != 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"RenameTable on '{request.Table}' (missing, system, or linked table) is not recorded"), default, _pageCount);
        }
        if (isJet4Mdb && isLinkedTable)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"RenameTable on linked table '{entry.Name}' in a Jet 4 MDB file is not recorded"), default, _pageCount);
        }
        if (!IsValidName(request.NewName) || request.NewName.Length > 64)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"RenameTable to invalid or >64-char name '{request.NewName}' is not recorded (error number not probed in r-q55)"), default, _pageCount);
        }
        if (TablesContainerNamesEqual(entry.Name, request.NewName) || FindTablesContainerEntry(request.NewName) is not null)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"RenameTable '{entry.Name}' -> '{request.NewName}' to an existing/same table name is not recorded (error number not probed in r-q55)"), default, _pageCount);
        }
        bool hasComplexOrCalculatedColumns = false;
        if (!isLinkedTable)
        {
            if (!TryReadTableLvProp(entry, out _, out _, out List<PropertyMap> lvMaps, out SchemaRefusal? lvRefusal))
            {
                return new SchemaOutcome(lvRefusal, default, _pageCount);
            }
            if (lvMaps.Any(m => m.Kind == PropertySectionKind.ObjectValues && m.Properties.Any(p => string.Equals(p.Name, "CheckConstraints", StringComparison.Ordinal))))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"RenameTable on '{entry.Name}' with CheckConstraints is not recorded"), default, _pageCount);
            }
            if (Table(entry, out string? tableFail) is not { } table)
            {
                return new SchemaOutcome(new SchemaRefusal(null, tableFail), default, _pageCount);
            }
            // r-q78-dao-inproc-ready-gate/cplx-calc-rename-pages (6ab1f9442f.a1 calls 73..85) & r-cplx-rebuild/desc-rename-drop:
            // renaming a shared ACCDB TableDef owning complex (0x12) and/or calculated columns updates only page 0, MSysObjects
            // (Name/DateUpdate), and ParentIdName index, leaving TDEF, CalcCol.Expression, MSysComplexColumns, and f_* untouched.
            if (table.Columns.Any(c => c.TypeCode == 0x12 || ScalarCodecs.IsCalculated(c, _d.Payload)))
            {
                if (isJet4Mdb || exclusiveAccdb || priorDeferred is not null || absorbedCloseEdits.Count > 0)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"RenameTable on '{entry.Name}' with complex/calculated columns in MDB, exclusive mode, or with pending deferred edits is not recorded (r-q78-dao-inproc-ready-gate/cplx-calc-rename-pages)"), default, _pageCount);
                }
                hasComplexOrCalculatedColumns = true;
            }
        }
        if (SystemTable(_d.Catalog.RelationshipTableName, out string? relTableFail) is not { } relTable)
        {
            return new SchemaOutcome(new SchemaRefusal(null, relTableFail), default, _pageCount);
        }
        IReadOnlyList<SystemRow>? relRows = SystemTables.Read(_cache, _d, _catalog, _pageCount, _d.Catalog.RelationshipTableName, _d.Catalog.RelationshipFields, out string? relReadFail, _overlay);
        if (relRows is null)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"MSysRelationships could not be read: {relReadFail}"), default, _pageCount);
        }
        List<(RowId Root, bool RenameObj, bool RenameRefObj)> relUpdates = [];
        foreach (SystemRow r in relRows)
        {
            bool renameObj = TablesContainerNamesEqual(r[1].Text ?? "", entry.Name);
            bool renameRefObj = TablesContainerNamesEqual(r[3].Text ?? "", entry.Name);
            if (renameObj || renameRefObj)
            {
                relUpdates.Add((r.Root, renameObj, renameRefObj));
            }
        }
        if ((isJet4Mdb || hasComplexOrCalculatedColumns) && relUpdates.Count > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"RenameTable on {(isJet4Mdb ? "Jet 4 MDB" : "complex/calculated")} table '{entry.Name}' with MSysRelationships rows is not recorded"), default, _pageCount);
        }

        ulong extent = _pageCount;
        AcceptOutcome accepted = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileRenameObjectRow(p, entry, request.NewName, relTable, relUpdates, dateUpdateBits, out extent, priorDeferred, absorbedCloseEdits),
            allowPendingDeferredKind: priorDeferred?.Kind);
        if (Published(accepted))
        {
            if (priorDeferred is not null)
            {
                workspace.ClearDeferredCatalogCommit(_cache);
            }
            if (absorbedCloseEdits.Count > 0)
            {
                workspace.ClearDeferredCloseEdits(_cache);
                if (remainingCloseEdits.Count > 0)
                {
                    workspace.AppendDeferredCloseEdits(_cache, remainingCloseEdits);
                }
            }
        }
        return new SchemaOutcome(null, accepted, Published(accepted) ? extent : _pageCount, PublishedAny: Published(accepted));
    }

    /// <summary>
    /// Attached DAO <c>QueryDef.Name = newName</c> put on an ACCDB database (W-07 / R-CAT-1;
    /// <c>evidence/r-q56-dao-ddl-props/rename-qd-bytes-accdb</c>; exclusive session
    /// <c>evidence/r-def-cat-txn/rb-compact-hidden-attributes</c> call 21): updates the query's <c>MSysObjects</c>
    /// <c>Name</c> and <c>DateUpdate</c> (which updates page 7 <c>MSysObjects</c> indexes) while leaving dependent
    /// <c>QueryDef</c> SQL (<c>MSysQueries</c>) untouched. Jet 4 MDB, inside <c>BeginTrans</c>, pending deferred
    /// catalog/close edits, duplicate/same/invalid names, and non-DAO routes stay refused cleanly with 0 bytes written.
    /// </summary>
    public SchemaOutcome RenameQueryDef(TransactionCoordinator workspace, RenameQueryDefRequest request, ulong dateUpdateBits)
    {
        if (FileRefusal(allowJet4Mdb: false) is { } file)
        {
            return new SchemaOutcome(file, default, _pageCount);
        }
        if (workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "RenameQueryDef inside BeginTrans is not recorded"), default, _pageCount);
        }
        if (request.Route != SchemaRoute.Dao)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"RenameQueryDef on {request.Route} route is not recorded (only DAO QueryDef.Name put is recorded)"), default, _pageCount);
        }
        if (workspace.HasDeferredDeleteCounts(_cache)
            || workspace.TryPeekDeferredCatalogCommit(_cache, out _)
            || HasPendingCatalogCloseEdits(workspace))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "RenameQueryDef while deferred catalog/delete counts are pending is not recorded"), _pageCount);
        }
        if (FindQuery(request.Query) is not { } entry || (entry.Flags & unchecked((int)0x80000002)) != 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"RenameQueryDef on '{request.Query}' (missing or system query) is not recorded"), default, _pageCount);
        }
        if (SystemTable(_d.Catalog.QueryTableName, out _) is { } renameQueries
            && ReadQueryRowsInIndexOrder(Source, renameQueries, entry.Id, out List<ExistingQueryRow> renameRows, out _)
            && renameRows.Any(static r => r.Attribute == QueryAttributes.MvfHelperLink))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"RenameQueryDef on '{entry.Name}' with an internal MVF helper query (Attribute 0x0C) is not recorded"), default, _pageCount);
        }
        if (!IsValidName(request.NewName) || request.NewName.Length > 64)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"RenameQueryDef to invalid or >64-char name '{request.NewName}' is not recorded"), default, _pageCount);
        }
        if (TablesContainerNamesEqual(entry.Name, request.NewName) || FindTablesContainerEntry(request.NewName) is not null)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"RenameQueryDef '{entry.Name}' -> '{request.NewName}' to an existing/same catalog name is not recorded"), default, _pageCount);
        }

        ulong extent = _pageCount;
        AcceptOutcome accepted = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileRenameObjectRow(p, entry, request.NewName, relTable: null, relUpdates: [], dateUpdateBits, out extent));
        return new SchemaOutcome(null, accepted, Published(accepted) ? extent : _pageCount, PublishedAny: Published(accepted));
    }

    private CompiledChange CompileRenameObjectRow(
        FileParticipant p,
        CatalogEntry entry,
        string newName,
        TableDefinition? relTable,
        IReadOnlyList<(RowId Root, bool RenameObj, bool RenameRefObj)> relUpdates,
        ulong dateUpdateBits,
        out ulong extent,
        DeferredCatalogCommit? absorbedDeferred = null,
        IReadOnlyList<PageEdit>? absorbedCloseEdits = null)
    {
        extent = _pageCount;
        var work = new Work(p);
        if (absorbedDeferred is not null)
        {
            foreach (PageEdit edit in absorbedDeferred.Edits)
            {
                if (!work.Apply(edit))
                {
                    return work.NotWritten();
                }
            }
        }
        if (absorbedCloseEdits is { Count: > 0 })
        {
            foreach (PageEdit edit in absorbedCloseEdits)
            {
                if (!work.Apply(edit))
                {
                    return work.NotWritten();
                }
            }
        }
        TableDefinition objects = _catalog.ObjectTable;
        int objNameOrd = Ordinal(objects, "Name");
        int objDateOrd = Ordinal(objects, "DateUpdate");
        if (!work.UpdateRow(this, objects, "MSysObjects", entry.Root, values =>
        {
            values[objNameOrd] = new NativeValue(NativeKind.Text) { Text = newName };
            values[objDateOrd] = new NativeValue(NativeKind.DateTime) { Bits = dateUpdateBits };
        }))
        {
            return work.NotWritten();
        }
        if (relTable is not null && relUpdates.Count > 0)
        {
            int szObjOrd = Ordinal(relTable, "szObject");
            int szRefObjOrd = Ordinal(relTable, "szReferencedObject");
            foreach ((RowId relRoot, bool renameObj, bool renameRefObj) in relUpdates)
            {
                if (!work.UpdateRow(this, relTable, _d.Catalog.RelationshipTableName, relRoot, values =>
                {
                    if (renameObj)
                    {
                        values[szObjOrd] = new NativeValue(NativeKind.Text) { Text = newName };
                    }
                    if (renameRefObj)
                    {
                        values[szRefObjOrd] = new NativeValue(NativeKind.Text) { Text = newName };
                    }
                }, extent: PageAllocator.ExtentOf(_cache, _pageCount, p.Overlay)))
                {
                    return work.NotWritten();
                }
            }
        }
        extent = PageAllocator.ExtentOf(_cache, _pageCount, p.Overlay);
        return work.Change(_cache);
    }

    /// <summary>
    /// Attached DAO <c>_Index.Name = newName</c> put on an ACCDB database (W-07 / R-CAT-1, R-PRESERVE-1;
    /// <c>evidence/r-q57-ready-gate/rename-index-and-tdef-attrs-accdb</c>): validates the new name (<c>3125</c> invalid,
    /// <c>3284</c> duplicate) and queues the re-sorted TableDef rewrite (via <see cref="EncodeTableDefPreservingTail"/>
    /// preserving tail bytes across sequential renames) plus <c>MSysObjects.DateUpdate</c> in
    /// <see cref="TransactionCoordinator.AppendDeferredCloseEdits"/> so 0 bytes reach disk until <c>Database.Close</c>
    /// (+1 total commit on <c>0xE02</c>).
    /// </summary>
    public SchemaOutcome RenameIndex(TransactionCoordinator workspace, RenameIndexRequest request, ulong dateUpdateBits)
    {
        if (FileRefusal(allowJet4Mdb: false) is { } file)
        {
            return new SchemaOutcome(file, default, _pageCount);
        }
        if (workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "RenameIndex inside BeginTrans is not recorded"), default, _pageCount);
        }
        if (workspace.IsExclusiveSession(_cache))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "RenameIndex in an exclusive session is not recorded"), default, _pageCount);
        }
        if (request.Route != SchemaRoute.Dao)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"RenameIndex on {request.Route} route is not recorded (only DAO Index.Name put is recorded)"), default, _pageCount);
        }
        if (workspace.HasDeferredDeleteCounts(_cache) || workspace.TryPeekDeferredCatalogCommit(_cache, out _))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "RenameIndex while deferred catalog/delete counts are pending is not recorded"), _pageCount);
        }
        if (!IsValidName(request.NewName))
        {
            return new SchemaOutcome(new SchemaRefusal(3125, null), default, _pageCount);
        }
        if (request.NewName.Length > 64)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"RenameIndex to >64-char name '{request.NewName}' is not recorded"), default, _pageCount);
        }
        if (!SupportsLogicalIndexNameSortOrder())
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"RenameIndex under sort order {_sortOrder}: logical index name sort order is recorded only for General (1033/0, 1033/1) and supported LocaleTextKeys sort orders"), default, _pageCount);
        }
        if (!CanCompareLogicalIndexName(request.NewName))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"RenameIndex '{request.NewName}': logical index name sort order is recorded only for ASCII [A-Za-z0-9_] names under supported sort orders (FMT1-INDEX-ENUM Open)"), default, _pageCount);
        }
        if (FindTable(request.Table) is not { } entry || entry.Type != TableObjectType || (entry.Flags & unchecked((int)0x80000002)) != 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"RenameIndex on '{request.Table}' (missing, system, or linked table) is not recorded"), default, _pageCount);
        }
        TableDefSegmentView? stream = TableDefSegmentView.Open((uint)entry.Id, page => EffectivePageCopy(workspace, page), _d, 16, out string? tableFail);
        TableDefinition? table = stream is null ? null : TableDefDecoder.Decode(stream, (uint)entry.Id, _d, out tableFail);
        if (table is null)
        {
            return new SchemaOutcome(new SchemaRefusal(null, tableFail), default, _pageCount);
        }
        if (table.TableType != UserTableType)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name} is not a user table (type {table.TableType:X2})"), default, _pageCount);
        }
        if (TableDefEncoder.SpecOf(table, out string? specFailure) is not { } spec)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s TableDef: {specFailure}"), default, _pageCount);
        }
        if (EffectivePageCopy(workspace, table.FirstPage) is not { } effectiveTdef || !LiveTableDefMatchesStored(effectiveTdef, spec))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s TableDef page {table.FirstPage} holds bytes its re-encoding does not reproduce (R-PRESERVE-1)"), default, _pageCount);
        }

        int targetIdx = -1;
        for (int i = 0; i < spec.LogicalIndexes.Count; i++)
        {
            LogicalIndexSpec li = spec.LogicalIndexes[i];
            if (li.IndexType == _d.IndexDescriptor.ForeignKeyType)
            {
                continue;
            }
            switch (FieldNameComparison.ConstraintNameLookupClashOf(li.Name, request.IndexName, _sortOrder, out string? idxUndecided))
            {
                case FieldNameClash.Duplicate:
                    targetIdx = i;
                    break;
                case FieldNameClash.Undecided:
                    return new SchemaOutcome(new SchemaRefusal(null, idxUndecided), default, _pageCount);
            }
            if (targetIdx >= 0)
            {
                break;
            }
        }
        if (targetIdx < 0)
        {
            return new SchemaOutcome(new SchemaRefusal(3265, null), default, _pageCount);
        }
        for (int i = 0; i < spec.LogicalIndexes.Count; i++)
        {
            LogicalIndexSpec li = spec.LogicalIndexes[i];
            switch (FieldNameComparison.ConstraintNameLookupClashOf(li.Name, request.NewName, _sortOrder, out string? dupUndecided))
            {
                case FieldNameClash.Duplicate when i != targetIdx:
                    // evidence/r-q57-ready-gate/rename-index-and-tdef-attrs-accdb: renaming ixDesc -> ixMulti fails 3284 with 0 bytes written.
                    return new SchemaOutcome(new SchemaRefusal(3284, null), default, _pageCount);
                case FieldNameClash.Duplicate:
                    return new SchemaOutcome(new SchemaRefusal(null, $"RenameIndex '{request.IndexName}' -> '{request.NewName}' onto same index is not recorded"), default, _pageCount);
                case FieldNameClash.Undecided:
                    return new SchemaOutcome(new SchemaRefusal(null, dupUndecided), default, _pageCount);
            }
            if (!CanCompareLogicalIndexName(li.Name))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"logical index name '{li.Name}': logical index name sort order is recorded only for ASCII [A-Za-z0-9_] names under supported sort orders (FMT1-INDEX-ENUM Open)"), default, _pageCount);
            }
        }

        List<LogicalIndexSpec> renamedLogicals = [.. spec.LogicalIndexes];
        renamedLogicals[targetIdx] = renamedLogicals[targetIdx] with { Name = request.NewName };
        renamedLogicals.Sort((a, b) => CompareLogicalIndexNames(a.Name, b.Name));
        TableDefSpec newSpec = spec with { LogicalIndexes = renamedLogicals };
        int maxSinglePage = _d.PageSize - _d.TableDef.ContinuationDataOffset;
        int encodedLen = EncodedTableDefLength(newSpec);
        if (encodedLen > maxSinglePage)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s renamed index TableDef needs {encodedLen} bytes, exceeding one single-page TableDef ({maxSinglePage} bytes)"), default, _pageCount);
        }
        byte[] newTdefBytes = EncodeTableDefPreservingTail(newSpec, effectiveTdef);

        string? objFail = null;
        byte[]? effectiveObjPage = EffectivePageCopy(workspace, entry.Root.Page);
        if (effectiveObjPage is null
            || !TryBuildObjectRowUpdateEdit(entry, newLvPropField: null, newFlags: null, dateUpdateBits, effectiveObjPage, out PageEdit objEdit, out objFail))
        {
            return new SchemaOutcome(new SchemaRefusal(null, objFail ?? $"MSysObjects page {entry.Root.Page} could not be pinned"), default, _pageCount);
        }

        UpsertDeferredCloseEdits(workspace, [new PageEdit(table.FirstPage, new WholePage(newTdefBytes), PageRole.Catalog), objEdit]);
        return new SchemaOutcome(null, new AcceptOutcome(true, null, MutationOpen.None, null), _pageCount, PublishedAny: false);
    }

    /// <summary>
    /// Attached DAO <c>_TableDef.Attributes = value</c> put on an ACCDB database (W-07 / R-CAT-1;
    /// <c>evidence/r-q57-ready-gate/rename-index-and-tdef-attrs-accdb</c>): maps <c>dbHiddenObject (1)</c> onto
    /// <c>Flags |= 1</c> and <c>dbSystemObject (0x80000000)</c> onto <c>Flags |= 0x80000002</c> together with
    /// <c>MSysObjects.DateUpdate</c>, queued in <see cref="TransactionCoordinator.AppendDeferredCloseEdits"/> so 0 bytes
    /// reach disk until <c>Database.Close</c>.
    /// </summary>
    public SchemaOutcome SetTableAttributes(TransactionCoordinator workspace, SetTableAttributesRequest request, ulong dateUpdateBits)
    {
        if (FileRefusal(allowJet4Mdb: false) is { } file)
        {
            return new SchemaOutcome(file, default, _pageCount);
        }
        if (workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "SetTableAttributes inside BeginTrans is not recorded"), default, _pageCount);
        }
        bool exclusiveSession = workspace.IsExclusiveSession(_cache);
        // r-def-cat-txn/rb-compact-hidden-attributes (2b2fad159c.a1 call 11): dbHiddenObject (1) is recorded in an exclusive ACCDB session.
        if (exclusiveSession && request.Attributes != 1)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"SetTableAttributes 0x{request.Attributes:X8} in an exclusive session is not recorded (only dbHiddenObject=1 is recorded: r-def-cat-txn/rb-compact-hidden-attributes)"), default, _pageCount);
        }
        if (request.Route != SchemaRoute.Dao)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"SetTableAttributes on {request.Route} route is not recorded (only DAO TableDef.Attributes put is recorded)"), default, _pageCount);
        }
        if (workspace.HasDeferredDeleteCounts(_cache)
            || (workspace.TryPeekDeferredCatalogCommit(_cache, out DeferredCatalogCommit? pendingDeferred)
                && !(exclusiveSession && pendingDeferred!.Kind == DeferredCatalogCommitKind.QueryDef)))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "SetTableAttributes while deferred catalog/delete counts are pending is not recorded"), _pageCount);
        }
        CatalogEntry? entry = FindTable(request.Table);
        bool isLinkedClearSavePwd = entry is not null
            && !exclusiveSession
            && request.Attributes == 0
            && entry.Type == AttachedTableObjectType
            && !string.IsNullOrEmpty(entry.Connect)
            && entry.Flags == LinkedClearSavePwdFlag
            && workspace.PeekDeferredCloseEdits(_cache).Count == 0;
        if (!isLinkedClearSavePwd && request.Attributes is not (1 or unchecked((int)0x80000000)))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"SetTableAttributes 0x{request.Attributes:X8} on '{request.Table}' is not recorded (only dbHiddenObject=1, dbSystemObject=0x80000000, and linked-table 0 clearing MSysObjects.Flags=0x00200000 are recorded: r-q57-ready-gate/rename-index-and-tdef-attrs-accdb, r-q78-dao-inproc-ready-gate/link-clear-savepwd-pages)"), default, _pageCount);
        }
        if (entry is null || (!isLinkedClearSavePwd && entry.Type != TableObjectType) || (entry.Flags & unchecked((int)0x80000002)) != 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"SetTableAttributes on '{request.Table}' (missing, system, or linked table) is not recorded"), default, _pageCount);
        }
        if (pendingDeferred is not null && pendingDeferred.Edits.Any(e => e.Page == entry.Root.Page))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "SetTableAttributes while a deferred QueryDef commit touches the same MSysObjects page is not recorded"), _pageCount);
        }
        byte[]? effectiveObjPage = EffectivePageCopy(workspace, entry.Root.Page);
        if (effectiveObjPage is null)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"MSysObjects page {entry.Root.Page} could not be pinned"), default, _pageCount);
        }
        // r-q78-dao-inproc-ready-gate/link-clear-savepwd-pages (0509ce8de5.a1 after-attr0-open -> after-attr0-close):
        // setting Attributes = 0 on an attached linked table with MSysObjects.Flags == 0x00200000 clears Flags to 0
        // and updates DateUpdate on Close, leaving MSysObjects.Connect untouched.
        int? newFlags = isLinkedClearSavePwd ? 0 : null;
        int? setFlagsMask = isLinkedClearSavePwd ? null : (request.Attributes == 1 ? 1 : unchecked((int)0x80000002));
        if (!TryBuildObjectRowUpdateEdit(entry, newLvPropField: null, newFlags: newFlags, dateUpdateBits, effectiveObjPage, out PageEdit objEdit, out string? objFail, flagsOrMask: setFlagsMask))
        {
            return new SchemaOutcome(new SchemaRefusal(null, objFail), default, _pageCount);
        }

        UpsertDeferredCloseEdits(workspace, [objEdit]);
        return new SchemaOutcome(null, new AcceptOutcome(true, null, MutationOpen.None, null), _pageCount, PublishedAny: false);
    }

    /// <summary>
    /// Attached DAO <c>Field.OrdinalPosition = value</c> put on a single-page ACCDB user table
    /// (W-07 / R-CAT-1; <c>evidence/r-q58-ready-gate/coll-fields-ordinalposition-accdb</c>): refuses negative
    /// <paramref name="ordinalPosition"/> with DAO 3219 (<c>Invalid operation</c>) and 0 bytes written; otherwise
    /// updates the target column's stored <c>ColumnId</c>, sorts columns by <c>OrdinalPosition</c> (and agrees on
    /// duplicate ties where name order and fixed-before-variable/physical order coincide, refusing unrecorded tie
    /// disagreements), updates <c>MSysObjects.DateUpdate</c>, and queues the TableDef + MSysObjects rewrite via
    /// <see cref="UpsertDeferredCloseEdits"/> so 0 bytes reach disk until <c>Database.Close</c>.
    /// </summary>
    public SchemaOutcome SetFieldOrdinalPosition(
        TransactionCoordinator workspace,
        string tableName,
        string columnName,
        int ordinalPosition,
        ulong dateUpdateBits)
    {
        if (FileRefusal(allowJet4Mdb: true, out bool isJet4Mdb) is { } file)
        {
            return new SchemaOutcome(file, default, _pageCount);
        }
        if (workspace.Depth > 1)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "SetFieldOrdinalPosition inside nested BeginTrans (Depth > 1) is not recorded"), default, _pageCount);
        }
        if (isJet4Mdb && (workspace.Depth > 0 || workspace.IsExclusiveSession(_cache)))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "SetFieldOrdinalPosition in Jet 4 MDB inside BeginTrans or in an exclusive session is not recorded (r-q59-ready-gate/ordinalposition-neighbors-accdb-mdb)"), default, _pageCount);
        }
        if (workspace.HasDeferredDeleteCounts(_cache) || workspace.TryPeekDeferredCatalogCommit(_cache, out _))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "SetFieldOrdinalPosition while deferred catalog/delete counts are pending is not recorded"), _pageCount);
        }
        if (ordinalPosition < 0)
        {
            return new SchemaOutcome(new SchemaRefusal(3219, null), default, _pageCount);
        }
        if (ordinalPosition > short.MaxValue)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"SetFieldOrdinalPosition {ordinalPosition} on '{tableName}.{columnName}' exceeds Int16 max ({short.MaxValue}) and is not recorded"), default, _pageCount);
        }
        if (FindTable(tableName) is not { } entry || entry.Type != TableObjectType || (entry.Flags & unchecked((int)0x80000002)) != 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"SetFieldOrdinalPosition on '{tableName}' (missing, system, or linked table) is not recorded"), default, _pageCount);
        }
        if (Table(entry, out string? tableFail) is not { } baseTable)
        {
            return new SchemaOutcome(new SchemaRefusal(null, tableFail), default, _pageCount);
        }
        if (baseTable.TableType != UserTableType)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name} is not a user table (type {baseTable.TableType:X2})"), default, _pageCount);
        }
        if (workspace.Depth == 1)
        {
            string[] diskColNames = [.. baseTable.Columns.Select(c => c.Name)];
            if (!TryMatchFieldName(columnName, diskColNames, out int diskColIdx, out string? diskColUndecided) || diskColIdx < 0)
            {
                return new SchemaOutcome(new SchemaRefusal(null, diskColUndecided ?? $"SetFieldOrdinalPosition on '{entry.Name}.{columnName}', which the table does not have"), default, _pageCount);
            }
            AcceptOutcome txnAccepted = workspace.AcceptSchemaChange(
                _cache,
                ObjectSemantics,
                p => CompileSetFieldOrdinalPosition(p, entry, baseTable.FirstPage, columnName, (ushort)ordinalPosition, dateUpdateBits));
            return new SchemaOutcome(null, txnAccepted, _pageCount, PublishedAny: Published(txnAccepted));
        }

        byte[]? effectiveTdef = EffectivePageCopy(workspace, baseTable.FirstPage);
        if (effectiveTdef is null)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name} TableDef page {baseTable.FirstPage} could not be pinned"), default, _pageCount);
        }
        if (!TryBuildOrdinalPositionTableDef(entry, baseTable.FirstPage, effectiveTdef, columnName, (ushort)ordinalPosition, out byte[]? newTdefBytes, out string? tdefFail, out bool colNotFoundOrUndecided))
        {
            return new SchemaOutcome(new SchemaRefusal(null, tdefFail), default, _pageCount);
        }

        string? objFail = null;
        byte[]? effectiveObjPage = EffectivePageCopy(workspace, entry.Root.Page);
        if (effectiveObjPage is null
            || !TryBuildObjectRowUpdateEdit(entry, newLvPropField: null, newFlags: null, dateUpdateBits, effectiveObjPage, out PageEdit objEdit, out objFail))
        {
            return new SchemaOutcome(new SchemaRefusal(null, objFail ?? $"MSysObjects page {entry.Root.Page} could not be pinned"), default, _pageCount);
        }

        UpsertDeferredCloseEdits(workspace, [new PageEdit(baseTable.FirstPage, new WholePage(newTdefBytes!), PageRole.Catalog), objEdit]);
        return new SchemaOutcome(null, new AcceptOutcome(true, null, MutationOpen.None, null), _pageCount, PublishedAny: false);
    }

    private CompiledChange CompileSetFieldOrdinalPosition(
        FileParticipant p,
        CatalogEntry entry,
        uint tdefFirstPage,
        string columnName,
        ushort ordinalPosition,
        ulong dateUpdateBits)
    {
        var work = new Work(p);
        var source = new PageSource(_cache, p.Overlay);
        using PagePin? tdefPin = source.Pin(tdefFirstPage).Pin;
        if (tdefPin is null)
        {
            return NotWritten($"{entry.Name} TableDef page {tdefFirstPage} could not be pinned");
        }
        byte[] effectiveTdef = tdefPin.Bytes.ToArray();
        if (!TryBuildOrdinalPositionTableDef(entry, tdefFirstPage, effectiveTdef, columnName, ordinalPosition, out byte[]? newTdefBytes, out string? tdefFail, out _))
        {
            return NotWritten(tdefFail!);
        }
        using PagePin? objPin = source.Pin(entry.Root.Page).Pin;
        if (objPin is null)
        {
            return NotWritten($"MSysObjects page {entry.Root.Page} could not be pinned");
        }
        if (!TryBuildObjectRowUpdateEdit(entry, newLvPropField: null, newFlags: null, dateUpdateBits, objPin.Bytes, out PageEdit objEdit, out string? objFail))
        {
            return NotWritten(objFail!);
        }
        if (!work.Apply(new PageEdit(tdefFirstPage, new WholePage(newTdefBytes!), PageRole.Catalog))
            || !work.Apply(objEdit))
        {
            return work.NotWritten();
        }
        return work.Change(_cache);
    }

    private bool TryBuildOrdinalPositionTableDef(
        CatalogEntry entry,
        uint firstPage,
        byte[] effectiveTdef,
        string columnName,
        ushort ordinalPosition,
        out byte[]? newTdefBytes,
        out string? failure,
        out bool colNotFoundOrUndecided)
    {
        newTdefBytes = null;
        failure = null;
        colNotFoundOrUndecided = false;
        if (_d.TableDef.NextPage.Read(effectiveTdef) != 0)
        {
            failure = $"{entry.Name} has a multi-page TableDef: Field.OrdinalPosition rewrite on multi-page TableDef is not recorded";
            return false;
        }
        TableDefSegmentView? effStream = TableDefSegmentView.Open(
            firstPage,
            pg => pg == firstPage ? effectiveTdef : PinCopy(pg) ?? [],
            _d,
            16,
            out string? streamFail);
        if (effStream is null || TableDefDecoder.Decode(effStream, firstPage, _d, out streamFail) is not { } effectiveTable)
        {
            failure = $"{entry.Name}'s effective TableDef could not be decoded: {streamFail}";
            return false;
        }
        if (TableDefEncoder.SpecOf(effectiveTable, out string? specFailure) is not { } spec)
        {
            failure = $"{entry.Name}'s TableDef: {specFailure}";
            return false;
        }
        if (!LiveTableDefMatchesStored(effectiveTdef, spec))
        {
            failure = $"{entry.Name}'s TableDef page {firstPage} holds bytes its re-encoding does not reproduce (R-PRESERVE-1)";
            return false;
        }

        string[] colNames = [.. spec.Columns.Select(c => c.Name)];
        if (!TryMatchFieldName(columnName, colNames, out int colIdx, out string? colUndecided) || colIdx < 0)
        {
            colNotFoundOrUndecided = true;
            failure = colUndecided ?? $"SetFieldOrdinalPosition on '{entry.Name}.{columnName}', which the table does not have";
            return false;
        }

        List<ColumnSpec> reordered = [.. spec.Columns];
        reordered[colIdx] = reordered[colIdx] with { ColumnId = ordinalPosition };

        // r-q59-ready-gate/ordinalposition-neighbors-accdb-mdb: duplicate OrdinalPosition values break ties alphabetically by column name.
        reordered.Sort((a, b) =>
        {
            int cmpId = a.ColumnId.CompareTo(b.ColumnId);
            if (cmpId != 0)
            {
                return cmpId;
            }
            int cmpName = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            return cmpName != 0 ? cmpName : a.PhysicalNumber.CompareTo(b.PhysicalNumber);
        });

        TableDefSpec newSpec = spec with { Columns = reordered };
        int maxSinglePage = _d.PageSize - _d.TableDef.ContinuationDataOffset;
        int encodedLen = EncodedTableDefLength(newSpec);
        if (encodedLen > maxSinglePage)
        {
            failure = $"{entry.Name}'s reordered TableDef needs {encodedLen} bytes, exceeding one single-page TableDef ({maxSinglePage} bytes)";
            return false;
        }
        newTdefBytes = EncodeTableDefPreservingTail(newSpec, effectiveTdef);
        return true;
    }

    private byte[]? EffectivePageCopy(TransactionCoordinator workspace, ulong page)
    {
        byte[]? copy = PinCopy(page);
        if (copy is null)
        {
            return null;
        }
        foreach (PageEdit edit in workspace.PeekDeferredCloseEdits(_cache))
        {
            if (edit.Page == page)
            {
                edit.Delta.Apply(copy);
            }
        }
        return copy;
    }

    private void UpsertDeferredCloseEdits(TransactionCoordinator workspace, IReadOnlyList<PageEdit> replacements)
    {
        List<PageEdit> merged = [.. workspace.PeekDeferredCloseEdits(_cache)];
        foreach (PageEdit next in replacements)
        {
            if (next.Delta is WholePage)
            {
                merged.RemoveAll(e => e.Page == next.Page);
            }
            else if (next.Delta is DataPageReplaceRowDelta rep)
            {
                merged.RemoveAll(e => e.Page == next.Page && e.Delta is DataPageReplaceRowDelta prev && prev.Slot == rep.Slot);
            }
            merged.Add(next);
        }
        workspace.ClearDeferredCloseEdits(_cache);
        workspace.AppendDeferredCloseEdits(_cache, merged);
    }

    private bool HasPendingCatalogCloseEdits(TransactionCoordinator workspace) =>
        workspace.PeekDeferredCloseEdits(_cache).Any(e => e.Delta is WholePage or DataPageReplaceRowDelta);

    private bool HasNonObjectRowCatalogCloseEdits(TransactionCoordinator workspace) =>
        workspace.PeekDeferredCloseEdits(_cache).Any(e => e.Delta is not DataPageReplaceRowDelta || e.Role != PageRole.Data);

    private bool TryBuildObjectRowUpdateEdit(
        CatalogEntry entry,
        byte[]? newLvPropField,
        int? newFlags,
        ulong? dateUpdateBits,
        ReadOnlySpan<byte> pageBytesOverride,
        out PageEdit edit,
        out string? failure,
        int? flagsOrMask = null)
    {
        edit = default;
        failure = null;
        TableDefinition objects = _catalog.ObjectTable;
        ReadOnlySpan<byte> body;
        byte[]? pageCopy = null;
        using RowView? resolved = pageBytesOverride.IsEmpty
            ? RowResolver.Resolve(new PageSource(_cache, _overlay), _d, entry.Root, out TraversalFailure? resolveFail)
            : null;
        if (pageBytesOverride.IsEmpty)
        {
            if (resolved is not { } row)
            {
                failure = $"MSysObjects row {entry.Root} cannot be read";
                return false;
            }
            if (row.Data != row.Root)
            {
                failure = $"MSysObjects row {entry.Root} is an overflow row: rewriting it is not recorded";
                return false;
            }
            body = row.Body;
            pageCopy = PinCopy(entry.Root.Page);
            if (pageCopy is null)
            {
                failure = $"MSysObjects data page {entry.Root.Page} could not be pinned";
                return false;
            }
        }
        else
        {
            SlotView? slot = DataPages.CheckedSlot(pageBytesOverride, entry.Root.Row, _d, out string? slotFail);
            if (slot is not { } sv || sv.Deleted || sv.Overflow)
            {
                failure = $"MSysObjects row {entry.Root}: {slotFail ?? "deleted or overflow row"}";
                return false;
            }
            body = pageBytesOverride[sv.Start..sv.End];
            pageCopy = pageBytesOverride.ToArray();
        }
        if (!RowEnvelope.TryOpen(body, _d, out RowEnvelope envelope, out string? envFail))
        {
            failure = $"MSysObjects row {entry.Root}: {envFail}";
            return false;
        }
        if (envelope.ColumnCount != objects.MaxColumns)
        {
            failure = $"MSysObjects row {entry.Root} records {envelope.ColumnCount} of {objects.MaxColumns} columns";
            return false;
        }
        int flagsOrd = Ordinal(objects, "Flags");
        int dateUpdateOrd = Ordinal(objects, "DateUpdate");
        int lvPropOrd = Ordinal(objects, "LvProp");
        int knownFixedEnd = objects.KnownFixedEnd(envelope.ColumnCount, _d);
        var encodedFields = new EncodedField[objects.Columns.Count];
        for (int i = 0; i < objects.Columns.Count; i++)
        {
            if (newFlags is { } flagsVal && i == flagsOrd)
            {
                byte[] flagBytes = new byte[4];
                BitConverter.TryWriteBytes(flagBytes, flagsVal);
                encodedFields[i] = EncodedField.OfBytes(flagBytes);
            }
            else if (flagsOrMask is { } maskVal && i == flagsOrd)
            {
                FieldRead currentFlagsRead = envelope.ReadField(objects.Columns[i], knownFixedEnd);
                if (currentFlagsRead.Outcome != FieldOutcome.Bytes || currentFlagsRead.End - currentFlagsRead.Start != 4)
                {
                    failure = $"MSysObjects.Flags of row {entry.Root}: {currentFlagsRead.Failure ?? "missing or invalid Flags"}";
                    return false;
                }
                int currentFlags = BitConverter.ToInt32(body[currentFlagsRead.Start..currentFlagsRead.End]);
                byte[] flagBytes = new byte[4];
                BitConverter.TryWriteBytes(flagBytes, currentFlags | maskVal);
                encodedFields[i] = EncodedField.OfBytes(flagBytes);
            }
            else if (dateUpdateBits is { } dtBits && i == dateUpdateOrd)
            {
                byte[] dateBytes = new byte[8];
                BitConverter.TryWriteBytes(dateBytes, dtBits);
                encodedFields[i] = EncodedField.OfBytes(dateBytes);
            }
            else if (newLvPropField is not null && i == lvPropOrd)
            {
                encodedFields[i] = EncodedField.OfBytes(newLvPropField);
            }
            else
            {
                FieldRead read = envelope.ReadField(objects.Columns[i], knownFixedEnd);
                if (read.Outcome == FieldOutcome.Malformed)
                {
                    failure = $"MSysObjects.{objects.Columns[i].Name} of row {entry.Root}: {read.Failure}";
                    return false;
                }
                encodedFields[i] = read.Outcome switch
                {
                    FieldOutcome.Null => EncodedField.Null,
                    FieldOutcome.Boolean => EncodedField.OfBoolean(read.Value),
                    FieldOutcome.Bytes => EncodedField.OfBytes(body[read.Start..read.End].ToArray()),
                    _ => default,
                };
            }
        }
        if (!RowEncoder.TryEncode(objects, encodedFields, _d, out byte[]? newRowBytes, out string? encodeFailure))
        {
            failure = $"MSysObjects row {entry.Root}: {encodeFailure}";
            return false;
        }
        if (!DataPages.TryReplaceRow(pageCopy, entry.Root.Row, newRowBytes!, _d, out string? replaceFailure))
        {
            failure = $"MSysObjects data page {entry.Root.Page} has no room for the updated row ({newRowBytes!.Length} bytes): {replaceFailure}";
            return false;
        }
        edit = new PageEdit(entry.Root.Page, new DataPageReplaceRowDelta(entry.Root.Row, newRowBytes!, _d), PageRole.Data);
        return true;
    }

    /// <summary>
    /// SQL <c>DROP INDEX ix ON table</c> and <c>ALTER TABLE table DROP CONSTRAINT pk_or_uq</c>
    /// (W-07 / R-CAT-1; <c>evidence/r-q44-ddl-alter-types/dropcon-drop-index-accdb-dao</c>,
    /// <c>dropcon-pk-empty-accdb-dao</c>, <c>dropcon-uq-rows-accdb-dao</c>, <c>dropcon-uq-rows-mdb-dao</c>):
    /// removes the last unshared physical index and its logical index from the TableDef via
    /// <see cref="EncodeTableDefPreservingTail"/>, clears the root-page bit in the index's usage-map row BEFORE
    /// deleting that map row slot, queues the single index root page in <see cref="PhysicalChange.ReleasedAtClose"/>
    /// (leaving the root page bytes untouched until Close frees it in page 1), and updates <c>MSysObjects.DateUpdate</c>.
    /// </summary>
    public SchemaOutcome DropIndex(TransactionCoordinator workspace, DropIndexRequest request, ulong dateUpdateBits)
    {
        if (FileRefusal(allowJet4Mdb: true) is { } file)
        {
            return new SchemaOutcome(file, default, _pageCount);
        }
        if (workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "DROP INDEX / DROP CONSTRAINT inside BeginTrans is not recorded"), default, _pageCount);
        }
        if (HasPendingCatalogCloseEdits(workspace))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "DropIndex while deferred RenameIndex/SetTableAttributes/SetFieldOrdinalPosition Close edits are pending is not recorded"), _pageCount);
        }
        if (request.Route is not (SchemaRoute.Sql or SchemaRoute.Dao))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"DropIndex on {request.Route} route is not recorded (only SQL DROP INDEX and DAO Indexes.Delete are recorded: r-q44-ddl-alter-types/dropcon-*, r-q52-ddl-make-domain/dao-idx-delete-*)"), default, _pageCount);
        }
        if (request.Route == SchemaRoute.Dao && workspace.IsExclusiveSession(_cache))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "DAO Indexes.Delete in an exclusive session is not recorded (evidence/r-q52-ddl-make-domain/dao-idx-delete-accdb, dao-idx-delete-mdb record shared sessions)"), default, _pageCount);
        }
        if (FindTable(request.Table) is not { } entry)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"DROP INDEX on '{request.Table}', which the catalog does not list"), default, _pageCount);
        }
        if (CatalogObjectClassifier.IsHiddenComplexTableEntry(entry))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"DROP INDEX on hidden complex backing table '{entry.Name}' is not recorded (BUG-CRB-061)"), default, _pageCount);
        }
        if (Table(entry, out string? tableFail) is not { } table)
        {
            return new SchemaOutcome(new SchemaRefusal(null, tableFail), default, _pageCount);
        }
        if (TableDefEncoder.SpecOf(table, out string? specFailure) is not { } spec)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s TableDef: {specFailure}"), default, _pageCount);
        }
        if (PinCopy(table.FirstPage) is not { } storedTdef || !LiveTableDefMatchesStored(storedTdef, spec))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s TableDef page {table.FirstPage} holds bytes its re-encoding does not reproduce (R-PRESERVE-1)"), default, _pageCount);
        }
        int logicalIdx = -1;
        for (int i = 0; i < spec.LogicalIndexes.Count; i++)
        {
            LogicalIndexSpec li = spec.LogicalIndexes[i];
            if (request.Route != SchemaRoute.Dao && li.IndexType == _d.IndexDescriptor.ForeignKeyType)
            {
                continue;
            }
            if (request.Route == SchemaRoute.Dao && li.IndexType == _d.IndexDescriptor.ForeignKeyType && li.RelatedTableType == ParentRelatedTableType)
            {
                continue;
            }
            switch (FieldNameComparison.ConstraintNameLookupClashOf(li.Name, request.IndexName, _sortOrder, out string? idxUndecided))
            {
                case FieldNameClash.Duplicate:
                    logicalIdx = i;
                    break;
                case FieldNameClash.Undecided:
                    return new SchemaOutcome(new SchemaRefusal(null, idxUndecided), default, _pageCount);
            }
            if (logicalIdx >= 0)
            {
                break;
            }
        }
        if (logicalIdx < 0)
        {
            return new SchemaOutcome(new SchemaRefusal(request.Route == SchemaRoute.Dao ? 3265 : 3372, null), default, _pageCount);
        }
        LogicalIndexSpec targetLogical = spec.LogicalIndexes[logicalIdx];
        uint removedPhysNum = targetLogical.PhysicalNumber;
        if (removedPhysNum < spec.PhysicalIndexes.Count
            && CatalogObjectClassifier.IsInternalComplexIndex(table, spec.PhysicalIndexes[(int)removedPhysNum]))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"DROP INDEX on internal complex (0x12) index '{targetLogical.Name}' is not recorded (BUG-CRB-061)"), default, _pageCount);
        }
        List<LogicalIndexSpec> remainingLogicals = [.. spec.LogicalIndexes];
        remainingLogicals.RemoveAt(logicalIdx);
        if (request.Route == SchemaRoute.Dao
            && (targetLogical.IndexType == _d.IndexDescriptor.ForeignKeyType
                || remainingLogicals.Any(li => li.PhysicalNumber == removedPhysNum && li.IndexType == _d.IndexDescriptor.ForeignKeyType)))
        {
            // evidence/r-q52-ddl-make-domain/dao-idx-errors-accdb, dao-idx-errors-mdb (PK_P and FK_C_P):
            // deleting a PK or FK index used in a relationship fails 3281 with 0 bytes written.
            return new SchemaOutcome(new SchemaRefusal(3281, null), default, _pageCount);
        }
        if (remainingLogicals.Any(li => li.PhysicalNumber == removedPhysNum))
        {
            if (request.Route != SchemaRoute.Dao)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"DROP INDEX '{targetLogical.Name}' whose physical index {removedPhysNum} is shared with another logical index (e.g. a relationship) is not recorded"), default, _pageCount);
            }
            // evidence/r-q52-ddl-make-domain/dao-idx-delete-accdb, dao-idx-delete-mdb (after-del-alias):
            // deleting an aliased DAO index removes only its LogicalIndex entry (no map row deleted, no root page freed, +1 on 0xE02).
            TableDefSpec aliasDropSpec = spec with { LogicalIndexes = remainingLogicals };
            byte[] aliasDropTdef = EncodeTableDefPreservingTail(aliasDropSpec, storedTdef);
            AcceptOutcome aliasDropAccepted = workspace.AcceptSchemaChange(
                _cache,
                ObjectSemantics,
                p => CompileDropAliasedIndex(p, entry, table, aliasDropTdef, dateUpdateBits));
            return new SchemaOutcome(null, aliasDropAccepted, _pageCount, PublishedAny: Published(aliasDropAccepted));
        }
        List<PhysicalIndexSpec> remainingPhysicals = [.. spec.PhysicalIndexes];
        if (removedPhysNum >= remainingPhysicals.Count)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"DROP INDEX '{targetLogical.Name}': physical index {removedPhysNum} is out of range ({remainingPhysicals.Count})"), default, _pageCount);
        }
        if (removedPhysNum != remainingPhysicals.Count - 1 && !workspace.IsExclusiveSession(_cache) && request.Route != SchemaRoute.Dao)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"DROP INDEX '{targetLogical.Name}' of non-last physical index {removedPhysNum} of {remainingPhysicals.Count} in a shared session is not recorded (evidence/r-q54-excl-ddl-ix-cmd/excl-alter-add-drop-accdb and excl-alter-add-drop-mdb record exclusive sessions)"), default, _pageCount);
        }
        PhysicalIndexSpec removedPhys = remainingPhysicals[(int)removedPhysNum];
        if (PinCopy(removedPhys.OwnedMap.Page) is not { } idxMapPage
            || MapPages.InlinePages(idxMapPage, removedPhys.OwnedMap.Row, _d, out string? idxOwnedFail) is not { } idxOwnedPages)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"DROP INDEX '{targetLogical.Name}': index OwnedMap could not be read"), default, _pageCount);
        }
        if (idxOwnedPages.Count != 1 || idxOwnedPages[0] != removedPhys.RootPage)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"DROP INDEX '{targetLogical.Name}' of multi-page index ({idxOwnedPages.Count} owned pages) is not recorded (only single-page index release is recorded)"), default, _pageCount);
        }
        remainingPhysicals.RemoveAt((int)removedPhysNum);
        // evidence/r-q54-excl-ddl-ix-cmd/excl-alter-add-drop-accdb, r-q54-excl-ddl-ix-cmd/excl-alter-add-drop-mdb (after-s4-drop-ix):
        // removing a non-last physical index shifts higher PhysicalNumbers down by 1 while preserving each LogicalNumber.
        for (int i = 0; i < remainingLogicals.Count; i++)
        {
            if (remainingLogicals[i].PhysicalNumber > removedPhysNum)
            {
                remainingLogicals[i] = remainingLogicals[i] with { PhysicalNumber = remainingLogicals[i].PhysicalNumber - 1 };
            }
        }
        TableDefSpec newSpec = spec with
        {
            PhysicalIndexes = remainingPhysicals,
            LogicalIndexes = remainingLogicals,
        };
        byte[] newTdefBytes = EncodeTableDefPreservingTail(newSpec, storedTdef);

        AcceptOutcome accepted = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileDropIndex(p, entry, table, newTdefBytes, removedPhys.OwnedMap, removedPhys.RootPage, dateUpdateBits));
        return new SchemaOutcome(null, accepted, _pageCount, PublishedAny: Published(accepted));
    }

    private CompiledChange CompileDropIndex(
        FileParticipant p,
        CatalogEntry entry,
        TableDefinition table,
        byte[] newTdefBytes,
        RowLocator mapLoc,
        uint rootPage,
        ulong dateUpdateBits)
    {
        var work = new Work(p);
        var allocator = new PageAllocator(_cache, _d, _pageCount);
        if (!allocator.CanFree(p.Overlay, rootPage, out string? freeFail))
        {
            return NotWritten(freeFail);
        }
        // Clear root-page bit in the index's usage-map row BEFORE deleting the map row slot so vacated map bytes
        // match ACE byte-for-byte (evidence/r-q44-ddl-alter-types/dropcon-drop-index-*, dropcon-pk-*, dropcon-uq-*).
        if (!ApplyMapBit(work, p.Overlay, mapLoc, rootPage, member: false, out _)
            || !work.Apply(new PageEdit(mapLoc.Page, new DataPageDeleteDelta(mapLoc.Row, _d), PageRole.Map))
            || !work.Apply(new PageEdit(table.FirstPage, new WholePage(newTdefBytes), PageRole.Catalog)))
        {
            return work.NotWritten();
        }
        if (!work.SetDateUpdate(this, entry, dateUpdateBits))
        {
            return work.NotWritten();
        }
        return work.Change(_cache, releasedAtClose: [rootPage]);
    }

    /// <summary>
    /// Inspect whether <paramref name="tableName"/> has an <c>MSysObjects</c> <c>Type = 9</c> CHECK constraint named
    /// <paramref name="constraintName"/> using ACE's sort-order clash rules. Returns <c>false</c> with
    /// <paramref name="failure"/> when the catalog cannot be read or name comparison is undecided (never conflated
    /// with absence).
    /// </summary>
    public bool TryHasCheckConstraint(string tableName, string constraintName, out bool exists, out string? failure, PrivateOverlay? overlay = null)
    {
        exists = false;
        failure = null;
        if (FindTable(tableName) is not { } entry)
        {
            failure = $"table '{tableName}' was not found in the catalog";
            return false;
        }
        PrivateOverlay? activeOverlay = overlay ?? _overlay;
        IReadOnlyList<CheckConstraintCatalogEntry>? constraints = CheckConstraintCatalog.Read(_cache, _d, _catalog, EffectiveExtent(activeOverlay), out string? readFail, activeOverlay);
        if (constraints is null)
        {
            failure = readFail ?? "CheckConstraintCatalog could not be read";
            return false;
        }
        foreach (CheckConstraintCatalogEntry c in constraints)
        {
            FieldNameClash tableClash = FieldNameLookupClashOf(c.TableName, entry.Name, _sortOrder, out string? tableUndecided);
            if (tableClash == FieldNameClash.Undecided)
            {
                failure = tableUndecided ?? $"undecided table name comparison for '{c.TableName}'";
                return false;
            }
            if (tableClash != FieldNameClash.Duplicate)
            {
                continue;
            }
            FieldNameClash conClash = FieldNameComparison.ConstraintNameLookupClashOf(c.Name, constraintName, _sortOrder, out string? conUndecided);
            if (conClash == FieldNameClash.Undecided)
            {
                failure = conUndecided ?? $"undecided constraint name comparison for '{c.Name}'";
                return false;
            }
            if (conClash == FieldNameClash.Duplicate)
            {
                exists = true;
                return true;
            }
        }
        return true;
    }

    /// <summary>
    /// Look up the parent (referenced) table name of relationship <paramref name="relationName"/> in
    /// <c>MSysRelationships</c> so SQL <c>ALTER TABLE ... DROP CONSTRAINT</c> can check parent-table lock status
    /// before rewriting the parent TableDef.
    /// </summary>
    public bool TryGetRelationParentTable(string relationName, out string? parentTableName, out string? failure)
    {
        parentTableName = null;
        failure = null;
        if (RelationshipCatalog.Read(_cache, _d, _catalog, _pageCount, out string? readFail, _overlay) is not { } relationships)
        {
            failure = readFail ?? "MSysRelationships could not be read";
            return false;
        }
        foreach (Relationship rel in relationships)
        {
            FieldNameClash clash = FieldNameComparison.ConstraintNameLookupClashOf(rel.Name, relationName, _sortOrder, out string? undecided);
            if (clash == FieldNameClash.Undecided)
            {
                failure = undecided ?? $"undecided relationship name comparison for '{rel.Name}'";
                return false;
            }
            if (clash == FieldNameClash.Duplicate)
            {
                parentTableName = rel.Table;
                return true;
            }
        }
        return true;
    }

    /// <summary>
    /// ADO <c>ALTER TABLE ... DROP CONSTRAINT ck</c> for a CHECK constraint
    /// (W-07 / R-CAT-1; <c>evidence/r-q44-ddl-alter-types/dropcon-check-accdb-ado</c>, <c>dropcon-check-mdb-ado</c>):
    /// deletes the Type 9 <c>MSysObjects</c> row FIRST (so vacated bytes on page 17 match ACE), then rewrites the
    /// table's <c>MSysObjects.LvProp</c> to the 40-byte Names-only inline blob (<c>["CheckConstraints"]</c>), releasing
    /// the emptied LVAL page (<c>0x09</c>, clearing page 6 Owned/Free bits, and queueing the page in
    /// <see cref="PhysicalChange.ReleasedAtClose"/> for Close).
    /// </summary>
    public SchemaOutcome DropCheckConstraint(TransactionCoordinator workspace, DropCheckConstraintRequest request, ulong dateUpdateBits)
    {
        if (FileRefusal(allowJet4Mdb: true) is { } file)
        {
            return new SchemaOutcome(file, default, _pageCount);
        }
        if (workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "ALTER TABLE DROP CONSTRAINT CHECK inside BeginTrans is not recorded"), default, _pageCount);
        }
        if (workspace.IsExclusiveSession(_cache))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "ALTER TABLE DROP CONSTRAINT CHECK in an exclusive session is not recorded"), default, _pageCount);
        }
        if (HasPendingCatalogCloseEdits(workspace))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "DropCheckConstraint while deferred RenameIndex/SetTableAttributes/SetFieldOrdinalPosition Close edits are pending is not recorded"), _pageCount);
        }
        if (request.Route != SchemaRoute.Ado)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"DropCheckConstraint on {request.Route} route is not recorded (ADO only: evidence/r-q44-ddl-alter-types/dropcon-check-*-ado)"), default, _pageCount);
        }
        if (FindTable(request.Table) is not { } entry)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE DROP CONSTRAINT CHECK on '{request.Table}', which the catalog does not list"), default, _pageCount);
        }
        PrivateOverlay? dropCheckOverlay = EffectiveOverlay(workspace);
        ulong dropCheckExtent = EffectiveExtent(dropCheckOverlay);
        if (!TryReadTableLvProp(entry, out LongValuePlan? oldPlan, out List<string> names, out List<PropertyMap> maps, out SchemaRefusal? lvRefusal, dropCheckOverlay))
        {
            return new SchemaOutcome(lvRefusal, default, _pageCount);
        }
        if (oldPlan is not { Form: LongValueForm.SingleRow }
            || names.Count != 1
            || !string.Equals(names[0], "CheckConstraints", StringComparison.Ordinal)
            || maps.Count != 1
            || maps[0].Kind != PropertySectionKind.ObjectValues
            || maps[0].Properties.Count != 1
            || !string.Equals(maps[0].Properties[0].Name, "CheckConstraints", StringComparison.Ordinal))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE DROP CONSTRAINT '{request.ConstraintName}' on '{entry.Name}' whose MSysObjects.LvProp holds properties beyond a sole SingleRow CheckConstraints entry is not recorded (evidence/r-q44-ddl-alter-types/dropcon-check-*-ado)"), default, _pageCount);
        }
        if (!CheckConstraintsPayload.TryDecode(maps[0].Properties[0].Payload, out List<(string Name, string Expression)> pairs, out string? pairsFail))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"table '{entry.Name}' CheckConstraints payload: {pairsFail}"), default, _pageCount);
        }
        if (pairs.Count != 1)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE DROP CONSTRAINT '{request.ConstraintName}' on '{entry.Name}' with {pairs.Count} CHECK constraints is not recorded (only dropping a sole CHECK constraint is recorded: evidence/r-q44-ddl-alter-types/dropcon-check-*-ado)"), default, _pageCount);
        }
        switch (FieldNameComparison.ConstraintNameLookupClashOf(pairs[0].Name, request.ConstraintName, _sortOrder, out string? nameUndecided))
        {
            case FieldNameClash.Duplicate:
                break;
            case FieldNameClash.Undecided:
                return new SchemaOutcome(new SchemaRefusal(null, nameUndecided), default, _pageCount);
            default:
                return new SchemaOutcome(new SchemaRefusal(3755, null), default, _pageCount);
        }

        IReadOnlyList<SystemRow>? objRows = SystemTables.Read(_cache, _d, _catalog, dropCheckExtent, "MSysObjects",
            [("ParentId", NativeTypes.Long), ("Name", NativeTypes.Text), ("Type", NativeTypes.Integer), ("ForeignName", NativeTypes.Text)], out string? objReadFail, dropCheckOverlay);
        if (objRows is null)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "MSysObjects: " + objReadFail), default, _pageCount);
        }
        SystemRow? checkRow = objRows.FirstOrDefault(r =>
            r[0].Kind == NativeKind.Long && (int)r[0].Integer == CheckConstraintCatalog.RecordedParentId
            && r[2].Kind == NativeKind.Integer && r[2].Integer == CheckConstraintCatalog.ObjectType
            && r[1].Kind == NativeKind.Text && r[1].Text is { } n
            && FieldNameComparison.ConstraintNameLookupClashOf(n, pairs[0].Name, _sortOrder, out _) == FieldNameClash.Duplicate
            && r[3].Kind == NativeKind.Text && r[3].Text is { } fn
            && FieldNameLookupClashOf(fn.TrimEnd('\0'), entry.Name, _sortOrder, out _) == FieldNameClash.Duplicate);
        if (checkRow is null)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"MSysObjects Type 9 row for CHECK constraint '{request.ConstraintName}' on '{entry.Name}' was not found"), default, _pageCount);
        }

        AcceptOutcome accepted = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileDropCheckConstraint(p, entry.Root, checkRow.Root, dateUpdateBits));
        return new SchemaOutcome(null, accepted, _pageCount, PublishedAny: Published(accepted));
    }

    private CompiledChange CompileDropCheckConstraint(
        FileParticipant p,
        RowId tableObjectRow,
        RowId checkObjectRow,
        ulong dateUpdateBits)
    {
        var work = new Work(p);
        var allocator = new PageAllocator(_cache, _d, _pageCount);
        List<uint> releasedAtClose = [];
        // evidence/r-q44-ddl-alter-types/dropcon-check-accdb-ado & dropcon-check-mdb-ado (page 17):
        // delete the Type 9 MSysObjects row FIRST, then shrink the table's MSysObjects.LvProp to the 40-byte
        // Names-only inline blob so vacated bytes on page 17 match ACE byte-for-byte.
        if (!work.Delete(this, _catalog.ObjectTable, checkObjectRow, catalogDelete: true, releasedAtClose: releasedAtClose))
        {
            return work.NotWritten();
        }
        if (!ApplyObjectProperties(
            work,
            p.Overlay,
            allocator,
            tableObjectRow,
            [],
            dateUpdateBits,
            releasedAtClose,
            explicitNames: ["CheckConstraints"],
            allowShrinkToInline: true))
        {
            return work.NotWritten();
        }
        return work.Change(_cache, releasedAtClose);
    }

    private bool TryReadEditableObjectLvProp(
        RowId objectRow,
        string objectLabel,
        PrivateOverlay? overlay,
        bool allowChain,
        string? chainRefusalDetail,
        out LongValuePlan? oldPlan,
        out PropertyBlob? decodedBlob,
        out int? objectId,
        out SchemaRefusal? refusal)
    {
        oldPlan = null;
        decodedBlob = null;
        objectId = null;
        refusal = null;
        TableDefinition objects = _catalog.ObjectTable;
        ColumnDescriptor idCol = objects.Columns[Ordinal(objects, "Id")];
        ColumnDescriptor lvPropCol = objects.Columns[Ordinal(objects, "LvProp")];
        var source = new PageSource(_cache, overlay ?? _overlay);
        using RowView? objResolved = RowResolver.Resolve(source, _d, objectRow, out TraversalFailure? objFailure);
        if (objResolved is not { } objRow)
        {
            refusal = new SchemaRefusal(null, $"{objectLabel} MSysObjects row {objectRow} cannot be read: {objFailure?.Predicate ?? "deleted"}");
            return false;
        }
        if (objRow.Data != objRow.Root)
        {
            refusal = new SchemaRefusal(null, $"{objectLabel} MSysObjects row {objectRow} is an overflow row: rewriting it is not recorded");
            return false;
        }
        if (!RowEnvelope.TryOpen(objRow.Body, _d, out RowEnvelope env, out string? envFail))
        {
            refusal = new SchemaRefusal(null, $"{objectLabel} MSysObjects row {objectRow}: {envFail}");
            return false;
        }
        if (env.ColumnCount != objects.MaxColumns)
        {
            refusal = new SchemaRefusal(null, $"{objectLabel} MSysObjects row {objectRow} records {env.ColumnCount} of {objects.MaxColumns} columns");
            return false;
        }
        int knownFixedEnd = objects.KnownFixedEnd(env.ColumnCount, _d);
        FieldRead idRead = env.ReadField(idCol, knownFixedEnd);
        objectId = idRead.Outcome == FieldOutcome.Bytes && idRead.End - idRead.Start >= 4
            ? System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(objRow.Body.Slice(idRead.Start, 4))
            : null;
        FieldRead lvRead = env.ReadField(lvPropCol, knownFixedEnd);
        if (lvRead.Outcome == FieldOutcome.Malformed)
        {
            refusal = new SchemaRefusal(null, $"{objectLabel} MSysObjects.LvProp: {lvRead.Failure}");
            return false;
        }
        if (lvRead.Outcome != FieldOutcome.Bytes)
        {
            return true;
        }
        if (LongValuePlan.Inspect(objRow.Body[lvRead.Start..lvRead.End], out string? planFail) is not { } inspected)
        {
            refusal = new SchemaRefusal(null, $"{objectLabel} MSysObjects.LvProp: {planFail}");
            return false;
        }
        oldPlan = inspected;
        if (inspected.Form is not (LongValueForm.Inline or LongValueForm.SingleRow)
            && !(allowChain && inspected.Form == LongValueForm.Chain))
        {
            refusal = new SchemaRefusal(null, chainRefusalDetail ?? $"{objectLabel} MSysObjects.LvProp has form {inspected.Form}, which is not recorded");
            return false;
        }
        NativeValue lvVal = FieldDecoder.Read(objRow, objects, lvPropCol, source, _d);
        if (lvVal.Kind != NativeKind.LongBinary || lvVal.Bytes is not { } rawBlob)
        {
            refusal = new SchemaRefusal(null, $"{objectLabel} MSysObjects.LvProp could not be decoded ({lvVal.Kind}: {lvVal.Failure})");
            return false;
        }
        if (PropertyBlob.Read(rawBlob, out string? blobFail) is not { } existingBlob)
        {
            refusal = new SchemaRefusal(null, $"{objectLabel} MSysObjects.LvProp: {blobFail}");
            return false;
        }
        if (existingBlob.OpaqueSections != 0)
        {
            refusal = new SchemaRefusal(null, $"{objectLabel} MSysObjects.LvProp holds {existingBlob.OpaqueSections} opaque section(s): rewriting opaque MR2 sections is not recorded");
            return false;
        }
        if (existingBlob.NamesSections != 1)
        {
            refusal = new SchemaRefusal(null, $"{objectLabel} MSysObjects.LvProp holds {existingBlob.NamesSections} Names section(s): only a single Names section is recorded");
            return false;
        }
        decodedBlob = existingBlob;
        return true;
    }

    private bool TryReadTableLvProp(
        CatalogEntry entry,
        out LongValuePlan? oldPlan,
        out List<string> names,
        out List<PropertyMap> maps,
        out SchemaRefusal? refusal,
        PrivateOverlay? overlay = null)
    {
        names = [];
        maps = [];
        if (!TryReadEditableObjectLvProp(
            entry.Root,
            $"table '{entry.Name}'",
            overlay,
            allowChain: false,
            chainRefusalDetail: null,
            out oldPlan,
            out PropertyBlob? existingBlob,
            out _,
            out refusal))
        {
            return false;
        }
        if (existingBlob is not null)
        {
            names.AddRange(existingBlob.Names);
            maps.AddRange(existingBlob.Maps);
        }
        return true;
    }

    private static void UpsertColumnProperty(List<string> names, List<PropertyMap> maps, string columnName, StoredProperty prop)
    {
        if (!names.Contains(prop.Name, StringComparer.Ordinal))
        {
            names.Add(prop.Name);
        }
        int mapIdx = maps.FindIndex(m => m.Kind == PropertySectionKind.ColumnValues && string.Equals(m.MapName, columnName, StringComparison.OrdinalIgnoreCase));
        if (mapIdx >= 0)
        {
            PropertyMap existing = maps[mapIdx];
            List<StoredProperty> props = [.. existing.Properties];
            int propIdx = props.FindIndex(p => string.Equals(p.Name, prop.Name, StringComparison.Ordinal));
            if (propIdx >= 0)
            {
                props[propIdx] = prop;
            }
            else
            {
                props.Add(prop);
            }
            maps[mapIdx] = new PropertyMap(existing.Kind, existing.MapName, props);
        }
        else
        {
            maps.Add(new PropertyMap(PropertySectionKind.ColumnValues, columnName, [prop]));
        }
    }

    private static bool ColumnIsIndexed(TableDefinition table, ColumnDescriptor col)
    {
        foreach (PhysicalIndex pi in table.PhysicalIndexes)
        {
            foreach (IndexColumn ic in pi.Columns)
            {
                if (ic.PhysicalNumber == col.PhysicalNumber)
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static NewFieldType? NewFieldTypeOf(ColumnDescriptor col) => col.TypeCode switch
    {
        NativeTypes.Boolean => NewFieldType.YesNo,
        NativeTypes.Byte => NewFieldType.Byte,
        NativeTypes.Integer => NewFieldType.Short,
        NativeTypes.Long => col.IsAutoNumber ? NewFieldType.Counter : NewFieldType.Long,
        NativeTypes.Currency => NewFieldType.Currency,
        NativeTypes.Single => NewFieldType.Single,
        NativeTypes.Double => NewFieldType.Double,
        NativeTypes.DateTime => NewFieldType.DateTime,
        NativeTypes.Text => NewFieldType.Text,
        NativeTypes.Memo => NewFieldType.Memo,
        NativeTypes.Ole => NewFieldType.Ole,
        NativeTypes.Guid => NewFieldType.Guid,
        NativeTypes.Numeric => NewFieldType.Decimal,
        NativeTypes.BigInt => NewFieldType.BigInt,
        NativeTypes.ExtendedDateTime => NewFieldType.DateTime2,
        _ => null,
    };

    private static bool TryConvertAlteredColumnValue(
        NativeValue oldVal,
        NewFieldType targetType,
        int targetSize,
        out EncodedField encoded,
        out string? failure)
    {
        encoded = default;
        failure = null;
        if (oldVal.Kind == NativeKind.Null)
        {
            encoded = EncodedField.Null;
            return true;
        }
        if (targetType == NewFieldType.Double && oldVal.Kind == NativeKind.Long)
        {
            byte[] bytes = new byte[8];
            BitConverter.TryWriteBytes(bytes, (double)oldVal.Integer);
            encoded = EncodedField.OfBytes(bytes);
            return true;
        }
        if (targetType == NewFieldType.Long && oldVal.Kind is NativeKind.Integer or NativeKind.Text)
        {
            int intVal;
            if (oldVal.Kind == NativeKind.Integer)
            {
                intVal = checked((int)oldVal.Integer);
            }
            else
            {
                string text = oldVal.Text ?? "";
                if (!int.TryParse(text, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out intVal))
                {
                    failure = $"converting Text value '{text}' to Long is not recorded";
                    return false;
                }
            }
            byte[] bytes = new byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes, intVal);
            encoded = EncodedField.OfBytes(bytes);
            return true;
        }
        if (targetType == NewFieldType.Text)
        {
            string? text = null;
            if (oldVal.Kind == NativeKind.Long)
            {
                text = oldVal.Integer.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (text.Length > targetSize)
                {
                    failure = $"converted Long value '{text}' exceeds target Text({targetSize}) length (truncation on Long->Text is not recorded)";
                    return false;
                }
            }
            else if (oldVal.Kind == NativeKind.Double)
            {
                double d = BitConverter.UInt64BitsToDouble(oldVal.Bits);
                if (!double.IsFinite(d) || (double.IsNegative(d) && d == 0.0))
                {
                    failure = $"converting Double value {d:R} to Text is not recorded (evidence/r-q44-ddl-alter-types/alt-long-double-text-rows-accdb-dao, r-q65-ready-gate/schemawriter-mdb-props-and-validation-accdb-mdb)";
                    return false;
                }
                text = d.ToString("G15", System.Globalization.CultureInfo.InvariantCulture);
                if (text.Length > targetSize)
                {
                    failure = $"converted Double value '{text}' exceeds target Text({targetSize}) length (truncation on Double->Text is not recorded)";
                    return false;
                }
            }
            else if (oldVal.Kind == NativeKind.Text)
            {
                text = oldVal.Text ?? "";
                if (text.Length > targetSize)
                {
                    // evidence/r-q44-ddl-alter-types/alt-text-widen-narrow-rows-accdb-dao: narrowing truncates to targetSize chars.
                    text = text[..targetSize];
                }
            }
            if (text is not null)
            {
                // ACE writes converted/widened/narrowed Text values as uncompressed UTF-16LE (no FF FE prefix;
                // evidence/r-q44-ddl-alter-types/alt-long-double-text-rows-*, alt-long-text-rows-mdb-dao, alt-text-widen-narrow-rows-*).
                encoded = EncodedField.OfBytes(System.Text.Encoding.Unicode.GetBytes(text));
                return true;
            }
        }
        failure = $"converting existing value of kind {oldVal.Kind} to {targetType} is not recorded";
        return false;
    }

    private bool CheckDuplicateRelationName(string name, out bool isDuplicate, out string? failure)
    {
        isDuplicate = false;
        failure = null;
        if (RelationshipCatalog.Read(_cache, _d, _catalog, _pageCount, out string? relReadFailure, _overlay) is not { } existingRelationships)
        {
            failure = $"MSysRelationships could not be read: {relReadFailure}";
            return false;
        }
        foreach (Relationship rel in existingRelationships)
        {
            switch (FieldNameComparison.ConstraintNameLookupClashOf(rel.Name, name, _sortOrder, out string? undecided))
            {
                case FieldNameClash.Duplicate:
                    isDuplicate = true;
                    return true;
                case FieldNameClash.Undecided:
                    failure = undecided;
                    return false;
            }
        }
        return true;
    }

    private List<PageEdit>? RelationRollbackCountEdits(out string? failure)
    {
        failure = null;
        TableDefinition objects = _catalog.ObjectTable;
        if (SystemTable("MSysACEs", out failure) is not { } aces)
        {
            return null;
        }
        int[] objectIndexes = [.. objects.PhysicalIndexes.Select(i => i.Number)];
        int[] aceIndexes = [.. aces.PhysicalIndexes.Select(i => i.Number)];
        // evidence/r-q46-dao-ddl-multi/rel-errors-*, evidence/r-q47-bigint-expr-edges/rel-mismatch-3368-*:
        // each failed Relations.Append (3011, 3201, 3368) buffers MSysObjects (+1 RowCount, +1 UEC on both indexes)
        // and MSysACEs (+2 RowCount, +1 UEC on index 0), flushed on the next catalog commit or at Database.Close.
        return
        [
            new PageEdit(objects.FirstPage, new TableDefUniqueCountsDelta(objectIndexes, _d, rowCountDelta: 1), PageRole.Catalog),
            new PageEdit(aces.FirstPage, new TableDefUniqueCountsDelta(aceIndexes, _d, rowCountDelta: 2), PageRole.Catalog),
        ];
    }

    private void BufferRelationRollbackCounts(TransactionCoordinator workspace)
    {
        if (RelationRollbackCountEdits(out _) is { } edits)
        {
            workspace.AppendDeferredCloseEdits(_cache, edits);
        }
    }

    private SchemaOutcome EmitRelation3201Rollback(TransactionCoordinator workspace, SchemaRefusal refused)
    {
        if (RelationRollbackCountEdits(out string? countFail) is not { } countEdits)
        {
            return new SchemaOutcome(new SchemaRefusal(null, countFail), default, _pageCount);
        }
        IReadOnlyList<uint> sessionReserved = workspace.SessionReservedPages(_cache);
        bool reserveExtent = !workspace.HasGlobalMapActivity(_cache) && sessionReserved.Count == 0;
        AcceptOutcome step = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileRelationOrphan3201Rollback(p, reserveExtent));
        if (!Published(step))
        {
            return new SchemaOutcome(null, step, _pageCount);
        }
        workspace.AppendDeferredCloseEdits(_cache, countEdits);
        return new SchemaOutcome(refused, step, _pageCount, PublishedAny: true);
    }

    private SchemaOutcome EmitRelation3368Rollback(TransactionCoordinator workspace, SchemaRefusal refused)
    {
        if (RelationRollbackCountEdits(out string? countFail) is not { } countEdits)
        {
            return new SchemaOutcome(new SchemaRefusal(null, countFail), default, _pageCount);
        }
        if (SystemTable("MSysRelationships", out string? relFail) is not { } relTable)
        {
            return new SchemaOutcome(new SchemaRefusal(null, relFail), default, _pageCount);
        }
        int pagesRolledBack = relTable.RowCount == 0 ? 2 : 1;
        IReadOnlyList<uint> priorRolledBack = workspace.PendingRolledBackPages(_cache);
        IReadOnlyList<uint> sessionReserved = workspace.SessionReservedPages(_cache);
        bool reserveExtent = !workspace.HasGlobalMapActivity(_cache) && sessionReserved.Count == 0;
        List<uint> newlyRolledBack = [];
        AcceptOutcome step = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileRelationMismatch3368Rollback(p, priorRolledBack, sessionReserved, reserveExtent, pagesRolledBack, newlyRolledBack));
        if (!Published(step))
        {
            return new SchemaOutcome(null, step, _pageCount);
        }
        if (priorRolledBack.Count > 0)
        {
            workspace.RemoveReleasedAtClose(_cache, priorRolledBack);
        }
        workspace.SetPendingRolledBackPages(_cache, newlyRolledBack);
        workspace.AppendDeferredCloseEdits(_cache, countEdits);
        return new SchemaOutcome(refused, step, _pageCount, PublishedAny: true);
    }

    private CompiledChange CompileRelationOrphan3201Rollback(FileParticipant p, bool reserveExtent)
    {
        var work = new Work(p);
        List<uint> releasedAtClose = [];
        List<uint> reservedExtentPages = [];
        if (reserveExtent)
        {
            var allocator = new PageAllocator(_cache, _d, _pageCount);
            if (!allocator.TryCaptureGlobalFreeMap(p.Overlay, out uint firstFreeBefore, out byte[] globalMapBefore, out string? captureFailure))
            {
                return NotWritten(captureFailure);
            }
            // Reserve the 32-page block starting at firstFreeBefore (clears all free pages in [firstFreeBefore..blockEnd))
            // so page 1 matches rel-errors-accdb/mdb after-err-orphan (00 00 00 00) and Close returns them all.
            uint blockEnd = ((firstFreeBefore / 8) * 8) + 32;
            SortedDictionary<int, byte> clearByOffset = [];
            for (uint page = firstFreeBefore; page < blockEnd; page++)
            {
                if (!MapPages.TryInlineBit(globalMapBefore, _d.Map.GlobalFreeSlot, page, _d, out int offset, out byte mask, out string? bitFail))
                {
                    return NotWritten("the global map reservation: " + bitFail);
                }
                if ((globalMapBefore[offset] & mask) != 0)
                {
                    reservedExtentPages.Add(page);
                    releasedAtClose.Add(page);
                    clearByOffset[offset] = (byte)(clearByOffset.GetValueOrDefault(offset) | mask);
                }
            }
            foreach ((int offset, byte clearMask) in clearByOffset)
            {
                if (!work.Apply(new PageEdit(_d.Map.GlobalMapPage, new BitDelta(offset, 0, clearMask), PageRole.Map)))
                {
                    return work.NotWritten();
                }
            }
        }
        return work.Change(
            _cache,
            releasedAtClose,
            hasReservedExtent: reservedExtentPages.Count > 0,
            reservedExtentPages: reservedExtentPages);
    }

    private CompiledChange CompileRelationMismatch3368Rollback(
        FileParticipant p,
        IReadOnlyList<uint> priorRolledBack,
        IReadOnlyList<uint> sessionReserved,
        bool reserveExtent,
        int pagesToRollBack,
        List<uint> newlyRolledBack)
    {
        var work = new Work(p);
        var allocator = new PageAllocator(_cache, _d, _pageCount, sessionReserved);
        List<uint> releasedAtClose = [];
        List<uint> reservedExtentPages = [];
        List<uint> consumedReserved = [];

        foreach (uint freed in priorRolledBack)
        {
            if (allocator.Free(p.Overlay, freed, out string? freeFail) is not { } freeEdit)
            {
                return NotWritten(freeFail);
            }
            if (!work.Apply(freeEdit))
            {
                return work.NotWritten();
            }
        }

        if (reserveExtent)
        {
            if (!allocator.TryCaptureGlobalFreeMap(p.Overlay, out uint firstFreeBefore, out byte[] globalMapBefore, out string? captureFailure, allowFreeInsideExtent: true))
            {
                return NotWritten(captureFailure);
            }
            uint blockEnd = ((firstFreeBefore / 8) * 8) + 32;
            SortedDictionary<int, byte> clearByOffset = [];
            List<uint> allBlockPages = [];
            for (uint page = firstFreeBefore; page < blockEnd; page++)
            {
                if (!MapPages.TryInlineBit(globalMapBefore, _d.Map.GlobalFreeSlot, page, _d, out int offset, out byte mask, out string? bitFail))
                {
                    return NotWritten("the global map reservation: " + bitFail);
                }
                if ((globalMapBefore[offset] & mask) != 0)
                {
                    allBlockPages.Add(page);
                    clearByOffset[offset] = (byte)(clearByOffset.GetValueOrDefault(offset) | mask);
                }
            }
            if (allBlockPages.Count < pagesToRollBack)
            {
                return NotWritten($"fewer than {pagesToRollBack} free pages in page-1 reservation block for 3368 rollback");
            }
            foreach ((int offset, byte clearMask) in clearByOffset)
            {
                if (!work.Apply(new PageEdit(_d.Map.GlobalMapPage, new BitDelta(offset, 0, clearMask), PageRole.Map)))
                {
                    return work.NotWritten();
                }
            }
            for (int i = 0; i < allBlockPages.Count; i++)
            {
                releasedAtClose.Add(allBlockPages[i]);
                if (i < pagesToRollBack)
                {
                    newlyRolledBack.Add(allBlockPages[i]);
                }
                else
                {
                    reservedExtentPages.Add(allBlockPages[i]);
                }
            }
        }
        else
        {
            foreach (uint pg in sessionReserved)
            {
                if (priorRolledBack.Contains(pg))
                {
                    consumedReserved.Add(pg);
                    continue;
                }
                if (newlyRolledBack.Count < pagesToRollBack)
                {
                    consumedReserved.Add(pg);
                    newlyRolledBack.Add(pg);
                    releasedAtClose.Add(pg);
                }
                if (newlyRolledBack.Count >= pagesToRollBack)
                {
                    break;
                }
            }
            if (newlyRolledBack.Count < pagesToRollBack)
            {
                return NotWritten($"active session extent has fewer than {pagesToRollBack} remaining pages for 3368 rollback");
            }
        }

        return work.Change(
            _cache,
            releasedAtClose,
            hasReservedExtent: reservedExtentPages.Count > 0,
            reservedExtentPages: reservedExtentPages,
            consumedReservedPages: consumedReserved);
    }

    private CompiledChange CompileSql3010LoopRollback(
        FileParticipant p,
        IReadOnlyList<uint> priorRolledBack,
        IReadOnlyList<uint> sessionReserved,
        List<uint> newlyRolledBack)
    {
        var work = new Work(p);
        var allocator = new PageAllocator(_cache, _d, _pageCount, sessionReserved, allowNonContiguousReserved: true, reusableExtentSession: true, allowInteriorReserved: true, allowPastExtentGap: true);
        foreach (uint freed in priorRolledBack)
        {
            if (allocator.Free(p.Overlay, freed, out string? freeFail) is not { } freeEdit)
            {
                return NotWritten(freeFail);
            }
            if (!work.Apply(freeEdit))
            {
                return work.NotWritten();
            }
        }
        if (work.Allocate(allocator, allowInteriorReserved: true, allowFreeInsideExtent: true) is not { } pg0
            || work.Allocate(allocator, allowInteriorReserved: true, allowFreeInsideExtent: true) is not { } pg1)
        {
            return work.NotWritten();
        }
        newlyRolledBack.Add(pg0);
        newlyRolledBack.Add(pg1);
        List<uint> reservedExtentPages = [.. allocator.NewlyReservedExtentPages];
        List<uint> releasedAtClose = [.. allocator.NewlyReservedExtentPages];
        return work.Change(
            _cache,
            releasedAtClose,
            hasReservedExtent: reservedExtentPages.Count > 0,
            reservedExtentPages: reservedExtentPages,
            consumedReservedPages: allocator.ConsumedReservedPages);
    }

    /// <summary>
    /// Flush any pending <see cref="DeferredCatalogCommitKind.QueryDef"/> commit in a shared session before publishing
    /// a non-absorbing catalog write (e.g. <c>ALTER TABLE DROP COLUMN</c>, <c>ALTER COLUMN</c>, <c>DROP TABLE</c>,
    /// <c>Relations.Append</c>; <c>evidence/r-q57-ready-gate/cat-write-pending-deferred-qd-accdb</c>,
    /// <c>r-q54-excl-ddl-ix-cmd/qd-deferred-then-ddl-*</c>).
    /// </summary>
    private bool TryFlushPendingQueryDef(TransactionCoordinator workspace, out bool flushed, out SchemaOutcome? failureOutcome)
    {
        flushed = false;
        failureOutcome = null;
        if (workspace.Depth == 0
            && workspace.TryPeekDeferredCatalogCommit(_cache, out DeferredCatalogCommit? priorDeferred)
            && priorDeferred!.Kind == DeferredCatalogCommitKind.QueryDef)
        {
            (MutationOpen flushOpen, string? flushDetail) = workspace.FlushDeferredCatalogCommit(_cache);
            if (flushOpen != MutationOpen.None)
            {
                failureOutcome = new SchemaOutcome(null, new AcceptOutcome(false, null, flushOpen, flushDetail), _pageCount);
                return true;
            }
            flushed = true;
        }
        return false;
    }

    /// <summary>
    /// Whether this file has pending rolled-back pages in <paramref name="workspace"/> eligible for a global-map free flush.
    /// </summary>
    public bool HasPendingRolledBackPages(TransactionCoordinator workspace) =>
        workspace.Depth == 0
        && !workspace.IsExclusiveSession(_cache)
        && workspace.PendingRolledBackPages(_cache).Count > 0;

    /// <summary>
    /// Free any pending rolled-back pages in page 1 (+1 commit) before executing or rejecting a subsequent DDL statement
    /// (<c>evidence/r-q57-ready-gate/ddl-alter-add-dec28-sql-mdb</c>).
    /// </summary>
    public SchemaOutcome FlushPendingRolledBackPages(TransactionCoordinator workspace)
    {
        if (workspace.Depth > 0 || workspace.IsExclusiveSession(_cache))
        {
            return new SchemaOutcome(null, new AcceptOutcome(true, null, MutationOpen.None, null), _pageCount, PublishedAny: false);
        }
        IReadOnlyList<uint> pendingRolledBack = workspace.PendingRolledBackPages(_cache);
        if (pendingRolledBack.Count == 0)
        {
            return new SchemaOutcome(null, new AcceptOutcome(true, null, MutationOpen.None, null), _pageCount, PublishedAny: false);
        }
        AcceptOutcome freeOutcome = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileFreePagesOnGlobalMap(p, pendingRolledBack));
        if (!Published(freeOutcome))
        {
            return new SchemaOutcome(null, freeOutcome, _pageCount, PublishedAny: false);
        }
        workspace.RemoveReleasedAtClose(_cache, pendingRolledBack);
        workspace.SetPendingRolledBackPages(_cache, []);
        return new SchemaOutcome(null, freeOutcome, _pageCount, PublishedAny: true);
    }

    private CompiledChange CompileFreePagesOnGlobalMap(FileParticipant p, IReadOnlyList<uint> pages)
    {
        var work = new Work(p);
        var allocator = new PageAllocator(_cache, _d, _pageCount);
        foreach (uint page in pages)
        {
            if (allocator.Free(p.Overlay, page, out string? freeFail) is not { } freeEdit)
            {
                return NotWritten(freeFail);
            }
            if (!work.Apply(freeEdit))
            {
                return work.NotWritten();
            }
        }
        return work.Change(_cache);
    }

    private CompiledChange CompileDeleteRelation(
        FileParticipant p,
        RowId relObjRow,
        TableDefinition acesTable,
        IReadOnlyList<RowId> aceRowIds,
        TableDefinition relationshipsTable,
        IReadOnlyList<RowId> relRowIds,
        CatalogEntry? parentEntry,
        CatalogEntry? childEntry,
        byte[]? updatedParentTdef,
        byte[]? updatedChildTdef,
        RowLocator? mapRowToDelete,
        uint? freedLeafPage,
        ulong dateUpdateBits)
    {
        var work = new Work(p);
        List<uint> releasedAtClose = [];
        if (!work.Delete(this, _catalog.ObjectTable, relObjRow, catalogDelete: true, releasedAtClose: releasedAtClose))
        {
            return work.NotWritten();
        }
        foreach (RowId aceRow in aceRowIds)
        {
            if (!work.Delete(this, acesTable, aceRow, catalogDelete: true, releasedAtClose: releasedAtClose))
            {
                return work.NotWritten();
            }
        }
        foreach (RowId relRow in relRowIds)
        {
            if (!work.Delete(this, relationshipsTable, relRow, catalogDelete: true, releasedAtClose: releasedAtClose))
            {
                return work.NotWritten();
            }
        }
        if (mapRowToDelete is { } mapLoc && freedLeafPage is uint leaf)
        {
            var allocator = new PageAllocator(_cache, _d, _pageCount);
            if (!allocator.CanFree(p.Overlay, leaf, out string? freeFail))
            {
                return NotWritten(freeFail);
            }
            // evidence/r-q47-bigint-expr-edges/reldel-plain-accdb (page 46): clear the freed leaf bit in the map row
            // BEFORE deleting the map row slot so vacated bytes match ACE byte-for-byte.
            if (!ApplyMapBit(work, p.Overlay, mapLoc, leaf, member: false, out _)
                || !work.Apply(new PageEdit(mapLoc.Page, new DataPageDeleteDelta(mapLoc.Row, _d), PageRole.Map)))
            {
                return work.NotWritten();
            }
            releasedAtClose.Add(leaf);
        }
        if (updatedParentTdef is not null && parentEntry is not null)
        {
            if (!work.Apply(new PageEdit((uint)parentEntry.Id, new WholePage(updatedParentTdef), PageRole.Catalog)))
            {
                return work.NotWritten();
            }
        }
        if (updatedChildTdef is not null && childEntry is not null)
        {
            if (!work.Apply(new PageEdit((uint)childEntry.Id, new WholePage(updatedChildTdef), PageRole.Catalog)))
            {
                return work.NotWritten();
            }
        }
        if (parentEntry is not null && !work.SetDateUpdate(this, parentEntry, dateUpdateBits))
        {
            return work.NotWritten();
        }
        if (childEntry is not null && (parentEntry is null || childEntry.Id != parentEntry.Id)
            && !work.SetDateUpdate(this, childEntry, dateUpdateBits))
        {
            return work.NotWritten();
        }
        return work.Change(_cache, releasedAtClose);
    }

    /// <summary>
    /// Whether <paramref name="tableName"/> is the primary/parent table of any relationship in <c>MSysRelationships</c>
    /// (ACE refuses <c>DROP TABLE</c> with 3281 on the primary side while allowing foreign/child-side <c>DROP TABLE</c>:
    /// <c>r-def-cat-txn/cat-drop-table-in-relation</c>, <c>r-fix-cat-txn/cat-drop-table-in-relation</c>,
    /// <c>r-def-expr-sql/ddl-drop-and-missing-objects</c>).
    /// </summary>
    public bool IsTablePrimaryInRelationship(string tableName)
    {
        if (RelationshipCatalog.Read(_cache, _d, _catalog, _pageCount, out _, _overlay) is not { } existingRels)
        {
            return true;
        }
        foreach (Relationship rel in existingRels)
        {
            if (CatalogRelationshipContext.NamesEqual(rel.Table, tableName))
            {
                return true;
            }
        }
        if (FindTable(tableName) is { } entry && Table(entry, out _) is { } table
            && table.LogicalIndexes.Any(li => li.IndexType == _d.IndexDescriptor.ForeignKeyType && li.RelatedTableType == ParentRelatedTableType))
        {
            return true;
        }
        return false;
    }

    /// <summary>
    /// DROP TABLE of a table without rows or indexes (evidence/r-q11-ddl-closure/create-then-drop,
    /// evidence/r-q15-ddl-open/counter-drop-pages, drop-then-create): delete its MSysObjects row and its MSysACEs rows,
    /// delete its maps' rows from its map page, mark the TableDef page's first byte <see cref="DroppedTableDefKind"/>,
    /// and queue the TableDef page and map page in <see cref="PhysicalChange.ReleasedAtClose"/> so page 1 stays untouched
    /// until <see cref="TransactionCoordinator.PublishCloseCommit"/> frees them at Database.Close (a same-session
    /// CREATE TABLE therefore takes fresh pages rather than reusing the dropped ones, and a DROP TABLE-only session still
    /// writes its closing commit). The catalog tables' row counts go down and their DistinctCount words stay (pages 2 and
    /// 3). The extent does not shrink.
    /// </summary>
    public SchemaOutcome DropTable(TransactionCoordinator workspace, DropTableRequest request)
    {
        if (FileRefusal(allowJet4Mdb: true, out bool isJet4Mdb) is { } file)
        {
            return new SchemaOutcome(file, default, _pageCount);
        }
        if (workspace.Depth > 1)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "DROP TABLE inside nested BeginTrans (depth > 1) is not recorded (qualified.md R-TXN-1 4nfc Open)"), default, _pageCount);
        }
        if (HasPendingCatalogCloseEdits(workspace))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "DropTable while deferred RenameIndex/SetTableAttributes/SetFieldOrdinalPosition Close edits are pending is not recorded"), _pageCount);
        }
        if (FindTable(request.Table) is not { } entry)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"DROP TABLE of {request.Table}, which the catalog does not list (ACE's refusal is not recorded)"), default, _pageCount);
        }
        if (CatalogObjectClassifier.IsHiddenComplexTableEntry(entry))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"DROP TABLE on hidden complex backing table '{entry.Name}' is not recorded (BUG-CRB-061)"), default, _pageCount);
        }
        if (entry.Type == AttachedTableObjectType)
        {
            return DropLinkedTable(workspace, entry, request, isJet4Mdb);
        }
        bool isSameTxnCreated = workspace.Depth == 1 && workspace.IsTxnCreatedTable(_cache, entry.Name);
        if (workspace.Depth == 1 && !isSameTxnCreated && (request.Route != SchemaRoute.Dao || isJet4Mdb))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"DROP TABLE of existing persisted table '{entry.Name}' inside BeginTrans is not recorded for {request.Route} or Jet 4 MDB (evidence/r-q58-ready-gate/dao-delete-rel-and-tdef-in-txn-accdb records DAO ACCDB)"), default, _pageCount);
        }
        if (workspace.Depth > 0 && workspace.IsExclusiveSession(_cache))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "DROP TABLE inside BeginTrans on an exclusive session is not recorded (4nfc)"), default, _pageCount);
        }
        if (workspace.Depth > 0 && workspace.TryPeekDeferredCatalogCommit(_cache, out _))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "DROP TABLE inside BeginTrans while a deferred catalog commit is pending is not recorded (4nfc)"), default, _pageCount);
        }
        if (Table(entry, out string? failure) is not { } table)
        {
            return new SchemaOutcome(new SchemaRefusal(null, failure), default, _pageCount);
        }
        PrivateOverlay? dropOverlay = EffectiveOverlay(workspace);
        ulong dropExtent = EffectiveExtent(dropOverlay);
        List<SystemRow> complexRowsToDelete = [];
        List<(CatalogEntry FlatEntry, TableDefinition FlatTable)> complexBackingTables = [];
        TableDefinition? complexColsTable = null;
        if (SystemTables.Read(_cache, _d, _catalog, dropExtent, "MSysComplexColumns", [("ConceptualTableID", NativeTypes.Long), ("FlatTableID", NativeTypes.Long)], out string? ccDropFail, dropOverlay) is { } ccDropRows)
        {
            foreach (SystemRow ccRow in ccDropRows)
            {
                if (ccRow[1].Kind == NativeKind.Long && ccRow[1].Integer == entry.Id)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"DROP TABLE of '{entry.Name}', which is referenced as FlatTableID in MSysComplexColumns, is not recorded (BUG-CRB-061)"), default, _pageCount);
                }
                if (ccRow[0].Kind == NativeKind.Long && ccRow[0].Integer == entry.Id)
                {
                    complexRowsToDelete.Add(ccRow);
                }
            }
        }
        else if (ccDropFail is not null)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"DROP TABLE of '{entry.Name}': MSysComplexColumns could not be read: {ccDropFail}"), default, _pageCount);
        }
        bool hasComplexColumns = table.Columns.Any(c => c.TypeCode == NativeTypes.Complex) || complexRowsToDelete.Count > 0;
        if (hasComplexColumns)
        {
            if (workspace.Depth > 0)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"DROP TABLE of complex table '{entry.Name}' inside BeginTrans is not recorded (BUG-CRB-061 / 4nfc)"), default, _pageCount);
            }
            if (complexRowsToDelete.Count == 0 || SystemTable("MSysComplexColumns", out string? ccTblFail) is not { } resolvedCcTable)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"DROP TABLE of complex table '{entry.Name}' without readable MSysComplexColumns rows is not recorded"), default, _pageCount);
            }
            complexColsTable = resolvedCcTable;
            HashSet<int> seenFlatIds = [];
            foreach (SystemRow ccRow in complexRowsToDelete)
            {
                if (ccRow[1].Kind != NativeKind.Long)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"DROP TABLE of complex table '{entry.Name}': MSysComplexColumns row has non-Long FlatTableID"), default, _pageCount);
                }
                int flatId = (int)ccRow[1].Integer;
                if (!seenFlatIds.Add(flatId))
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"DROP TABLE of complex table '{entry.Name}': duplicate FlatTableID {flatId} in MSysComplexColumns is not recorded"), default, _pageCount);
                }
                CatalogEntry? flatEntry = _catalog.Entries.FirstOrDefault(e => e.Id == flatId);
                if (flatEntry is null || Table(flatEntry, out string? flatFail) is not { } flatTable)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"DROP TABLE of complex table '{entry.Name}': backing table {flatId} could not be opened"), default, _pageCount);
                }
                complexBackingTables.Add((flatEntry, flatTable));
            }
        }
        if (workspace.Depth == 1 && (table.LongValueMaps.Count > 0 || (!isSameTxnCreated && (table.RowCount > 0 || table.Columns.Any(c => c.IsAutoNumber)))))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"DROP TABLE of table '{entry.Name}' (rows={table.RowCount}, lval={table.LongValueMaps.Count}) inside BeginTrans is not recorded (4nfc / r-q58-ready-gate/dao-delete-rel-and-tdef-in-txn-accdb)"), default, _pageCount);
        }
        List<Relationship> childRelationships = [];
        if (RelationshipCatalog.Read(_cache, _d, _catalog, dropExtent, out string? relReadFailure, dropOverlay) is { } existingRels)
        {
            foreach (Relationship rel in existingRels)
            {
                if (CatalogRelationshipContext.NamesEqual(rel.Table, entry.Name))
                {
                    // r-def-cat-txn/cat-drop-table-in-relation (calls 13, 39), r-fix-cat-txn/cat-drop-table-in-relation
                    // (calls 20, 60), r-def-expr-sql/ddl-drop-and-missing-objects (calls 62, 67),
                    // r-q74-lab-ready-gate/com-stream-dao-readonly-find-olechunk-accdb (call 206):
                    // dropping the primary/parent table of a relationship (including self-ref) fails 3281.
                    return new SchemaOutcome(new SchemaRefusal(3281, null, $"DROP TABLE of '{entry.Name}', which is the primary table in relationship '{rel.Name}' in MSysRelationships"), default, _pageCount);
                }
                if (CatalogRelationshipContext.NamesEqual(rel.ForeignTable, entry.Name))
                {
                    childRelationships.Add(rel);
                }
            }
        }
        else
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"DROP TABLE of '{entry.Name}': MSysRelationships could not be read: {relReadFailure}"), default, _pageCount);
        }
        ChildRelationDropPlan? childRelPlan = null;
        if (childRelationships.Count == 0)
        {
            if (table.LogicalIndexes.Any(li => li.IndexType == _d.IndexDescriptor.ForeignKeyType || li.RelatedTable != 0))
            {
                return new SchemaOutcome(new SchemaRefusal(3281, null, $"DROP TABLE of '{entry.Name}', which participates in a relationship"), default, _pageCount);
            }
        }
        else
        {
            if (table.LogicalIndexes.Any(li => li.IndexType == _d.IndexDescriptor.ForeignKeyType && li.RelatedTableType == ParentRelatedTableType))
            {
                return new SchemaOutcome(new SchemaRefusal(3281, null, $"DROP TABLE of '{entry.Name}', which has a parent relationship index in its TableDef"), default, _pageCount);
            }
            if (request.Route != SchemaRoute.Sql)
            {
                return new SchemaOutcome(new SchemaRefusal(3281, null, $"DAO TableDefs.Delete of foreign/child table '{entry.Name}' participating in a relationship refuses 3281 (only SQL DROP TABLE removes child-side relationships: r-fix-cat-txn/cat-drop-table-in-relation)"), default, _pageCount);
            }
            if (isJet4Mdb)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"DROP TABLE of foreign/child table '{entry.Name}' participating in a relationship on Jet 4 MDB is not recorded (r-fix-cat-txn/cat-drop-table-in-relation and r-def-expr-sql/ddl-drop-and-missing-objects record ACCDB only)"), default, _pageCount);
            }
            if (workspace.IsExclusiveSession(_cache))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"DROP TABLE of foreign/child table '{entry.Name}' participating in a relationship in an exclusive session is not recorded (r-fix-cat-txn/cat-drop-table-in-relation records shared sessions only)"), default, _pageCount);
            }
            if (workspace.Depth > 0)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"DROP TABLE of foreign/child table '{entry.Name}' participating in a relationship inside BeginTrans is not recorded"), default, _pageCount);
            }
            if (childRelationships.Count > 1)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"DROP TABLE of foreign/child table '{entry.Name}' participating in {childRelationships.Count} relationships is not recorded (r-fix-cat-txn/cat-drop-table-in-relation records a single child relationship)"), default, _pageCount);
            }
            Relationship singleChildRel = childRelationships[0];
            if ((singleChildRel.Attributes & DontEnforceRelationGrbit) != 0 || singleChildRel.Columns.Count != 1)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"DROP TABLE of foreign/child table '{entry.Name}' in {singleChildRel.Columns.Count}-column{((singleChildRel.Attributes & DontEnforceRelationGrbit) != 0 ? " DontEnforce" : "")} relationship '{singleChildRel.Name}' is not recorded (r-fix-cat-txn/cat-drop-table-in-relation records 1-column enforced relationships)"), default, _pageCount);
            }
            if (!TryPrepareChildRelationDropPlan(entry, table, childRelationships, out childRelPlan, out SchemaRefusal? childRelRefusal))
            {
                return new SchemaOutcome(childRelRefusal, default, _pageCount);
            }
        }
        if (!hasComplexColumns && isJet4Mdb && table.RowCount > 0 && table.Columns.Any(c => c.IsAutoNumber))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"DROP TABLE of populated table '{entry.Name}' with AutoNumber/COUNTER column is not recorded (evidence/r-q15-ddl-open/counter-drop-pages records empty Counter table; evidence/r-q54-excl-ddl-ix-cmd/drop-populated-indexed-lval-accdb and drop-populated-indexed-lval-mdb record non-Counter Long PK)"), default, _pageCount);
        }
        if (!TryReadTableLvProp(entry, out LongValuePlan? lvPlan, out _, out List<PropertyMap> dropLvMaps, out SchemaRefusal? lvRefusal, dropOverlay))
        {
            return new SchemaOutcome(lvRefusal, default, _pageCount);
        }
        bool externalLvalBlocked = lvPlan switch
        {
            { Form: LongValueForm.Inline } or null => false,
            { Form: LongValueForm.SingleRow } => workspace.Depth > 0,
            _ => true,
        };
        bool unrecordedLvSection = dropLvMaps.Any(m =>
            m.Kind != PropertySectionKind.ColumnValues
            && !(hasComplexColumns
                && m.Kind == PropertySectionKind.ObjectValues
                && m.MapName.Length == 0
                && m.Properties.All(p => string.Equals(p.Name, "AppendOnly", StringComparison.Ordinal))));
        if (externalLvalBlocked || unrecordedLvSection)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"DROP TABLE of '{entry.Name}' with external MSysObjects.LvProp LVAL pages or non-ColumnValues LvProp sections (e.g. CheckConstraints) is not recorded"), default, _pageCount);
        }
        foreach ((CatalogEntry flatEntry, _) in complexBackingTables)
        {
            if (!TryReadTableLvProp(flatEntry, out LongValuePlan? flatLvPlan, out _, out List<PropertyMap> flatLvMaps, out SchemaRefusal? flatLvRefusal, dropOverlay))
            {
                string detail = flatLvRefusal?.NotWritten ?? $"backing table '{flatEntry.Name}' MSysObjects.LvProp could not be read";
                return new SchemaOutcome(new SchemaRefusal(flatLvRefusal?.Error, $"NotModelled.DropComplexBackingLvProp: DROP TABLE of '{entry.Name}': {detail}"), default, _pageCount);
            }
            bool flatExternalLvalBlocked = flatLvPlan is not (null or { Form: LongValueForm.Inline or LongValueForm.SingleRow });
            bool flatUnrecordedLvSection = flatLvMaps.Any(m => m.Kind != PropertySectionKind.ColumnValues);
            if (flatExternalLvalBlocked || flatUnrecordedLvSection)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"NotModelled.DropComplexBackingLvProp: DROP TABLE of '{entry.Name}': backing table '{flatEntry.Name}' has external MSysObjects.LvProp LVAL pages or non-ColumnValues LvProp sections"), default, _pageCount);
            }
        }
        if (CheckConstraintCatalog.Read(_cache, _d, _catalog, dropExtent, out string? checkReadFail, dropOverlay) is not { } checkEntries)
        {
            return new SchemaOutcome(new SchemaRefusal(null, checkReadFail ?? "MSysObjects CHECK constraint catalog could not be read"), default, _pageCount);
        }
        foreach (CheckConstraintCatalogEntry checkEntry in checkEntries)
        {
            if (string.IsNullOrEmpty(checkEntry.TableName))
            {
                if (checkEntry.NotAdmitted is not null)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"DROP TABLE of '{entry.Name}' with unattributed MSysObjects Type = 9 CHECK constraint row '{checkEntry.Name}' is not recorded"), default, _pageCount);
                }
                continue;
            }
            FieldNameClash checkTableClash = FieldNameLookupClashOf(checkEntry.TableName, entry.Name, _sortOrder, out string? checkUndecided);
            if (checkTableClash == FieldNameClash.Undecided)
            {
                return new SchemaOutcome(new SchemaRefusal(null, checkUndecided ?? $"undecided CHECK constraint table comparison for '{checkEntry.TableName}'"), default, _pageCount);
            }
            if (checkTableClash == FieldNameClash.Duplicate)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"DROP TABLE of '{entry.Name}' with MSysObjects Type = 9 CHECK constraint '{checkEntry.Name}' is not recorded"), default, _pageCount);
            }
        }
        if (TryFlushPendingQueryDef(workspace, out bool flushedPriorDeferred, out SchemaOutcome? qdFlushFail))
        {
            return qdFlushFail!.Value;
        }
        bool inSameTxn = isSameTxnCreated;
        bool clearIndexMapBits = workspace.Depth > 0;
        AcceptOutcome accepted = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileDropTable(p, entry, table, inSameTxn, clearIndexMapBits, complexColsTable, complexRowsToDelete, complexBackingTables, childRelPlan));
        if (accepted.Accepted && isSameTxnCreated)
        {
            workspace.RemoveTxnCreatedTable(_cache, entry.Name);
        }
        return new SchemaOutcome(null, accepted, _pageCount, PublishedAny: (workspace.Depth == 0 && Published(accepted)) || flushedPriorDeferred);
    }

    /// <summary>
    /// Attached DAO <c>TableDef.CreateField</c> + <c>Fields.Append</c> on an empty or populated ACCDB or Jet 4 MDB
    /// table (W-07 / R-CAT-1, R-DAO-1; <c>evidence/r-q46-dao-ddl-multi/cf-attached-scalar-accdb</c>,
    /// <c>cf-attached-scalar-mdb</c>, <c>cf-attached-decimal-accdb</c>, <c>cf-attached-decimal-mdb</c>):
    /// <list type="bullet">
    /// <item>Validates ACCDB or Jet 4 MDB, depth 0, valid field name (3125), and case-insensitive uniqueness against
    /// existing columns (3191 from <c>DAO.TableDef</c>, 0 bytes written).</item>
    /// <item>Admits the 12 non-Counter scalar/Text/Memo/OLE/GUID DAO types plus attached <c>Decimal(38, 0)</c>
    /// (<c>TypeCode 0x10, TypeInfo 0x00000026, Flags 0x03, Length 17</c>); refuses Counter, fixed Binary, BigInt,
    /// DateTime2, and non-(38,0) Decimal by name.</item>
    /// <item>Commit 1 rewrites the TableDef page (appending two empty inline map rows to the table's map page for
    /// Memo/OLE) and writes Step 1 of the field's DAO <c>LvProp</c> (<c>AllowZeroLength</c> for Text/Memo,
    /// <c>Required</c> for all others; Boolean True = <c>0xFF</c>), absorbing a pending
    /// <see cref="DeferredCatalogCommitKind.TableDefAppend"/> on the same TableDef within 0.50 s or flushing it after
    /// 1.0 s. For Text/Memo, Commit 2 writes <c>Required</c>. Queues a deferred TableDef commit on
    /// <c>table.FirstPage</c> (+1 about 0.5 s later or at Close).</item>
    /// </list>
    /// </summary>
    public SchemaOutcome AddField(TransactionCoordinator workspace, AddFieldRequest request, ulong dateUpdateBits)
    {
        if (FileRefusal(allowJet4Mdb: true) is { } file)
        {
            return new SchemaOutcome(file, default, _pageCount);
        }
        if (workspace.Depth > 1)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "attached DAO TableDef.Fields.Append inside nested BeginTrans (depth > 1) is not recorded (qualified.md R-TXN-1 4nfc Open)"), default, _pageCount);
        }
        if (HasPendingCatalogCloseEdits(workspace))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "AddField while deferred RenameIndex/SetTableAttributes/SetFieldOrdinalPosition Close edits are pending is not recorded"), _pageCount);
        }
        if (workspace.Depth > 0 && workspace.IsExclusiveSession(_cache))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "attached DAO TableDef.Fields.Append inside BeginTrans on an exclusive session is not recorded (4nfc)"), default, _pageCount);
        }
        if (workspace.Depth > 0
            && workspace.TryPeekDeferredCatalogCommit(_cache, out DeferredCatalogCommit? pendingInTxn)
            && pendingInTxn!.Kind != DeferredCatalogCommitKind.TableDefAppend)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"attached DAO TableDef.Fields.Append inside BeginTrans while a deferred catalog commit ({pendingInTxn.Kind}) is pending is not recorded (4nfc)"), default, _pageCount);
        }
        if (request.Route != SchemaRoute.Dao)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"AddField on {request.Route} route is not recorded (only DAO attached TableDef.Fields.Append is recorded in cf-attached-*)"), default, _pageCount);
        }
        if (workspace.Depth == 1 && (request.Field.Type != NewFieldType.Long || request.Field.Required || request.Field.AllowZeroLength))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"attached DAO TableDef.Fields.Append of {request.Field.Type} (Required={request.Field.Required}, AllowZeroLength={request.Field.AllowZeroLength}) inside BeginTrans is not recorded (evidence/r-q53-conv-abspos-subq-loc/dao-ddl-begintrans-* records non-required Long only)"), default, _pageCount);
        }
        if (FlushPendingDaoDropColumn(workspace, out bool flushedDaoDropInAdd, out CatalogSnapshot activeAddFieldCatalog) is { } addFieldFlushFail)
        {
            return addFieldFlushFail;
        }
        return WithFlushedDaoDrop(
            AddFieldCore(workspace, request, dateUpdateBits, activeAddFieldCatalog),
            flushedDaoDropInAdd);
    }

    private static bool IsComplexFieldType(NewFieldType type) => type is
        NewFieldType.ComplexByte or NewFieldType.ComplexShort or NewFieldType.ComplexLong
        or NewFieldType.ComplexSingle or NewFieldType.ComplexDouble or NewFieldType.ComplexGuid
        or NewFieldType.ComplexDecimal or NewFieldType.ComplexText or NewFieldType.Attachment;

    private SchemaOutcome AddFieldCore(
        TransactionCoordinator workspace,
        AddFieldRequest request,
        ulong dateUpdateBits,
        CatalogSnapshot activeAddFieldCatalog)
    {
        if (FindTableIn(activeAddFieldCatalog, request.Table) is not { } entry)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"attached TableDef.Fields.Append on '{request.Table}', which the catalog does not list"), default, _pageCount);
        }
        if (CatalogObjectClassifier.IsHiddenComplexTableEntry(entry))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"attached TableDef.Fields.Append on hidden complex backing table '{entry.Name}' is not recorded (BUG-CRB-061)"), default, _pageCount);
        }
        if (Table(entry, out string? tableFailure) is not { } table)
        {
            return new SchemaOutcome(new SchemaRefusal(null, tableFailure), default, _pageCount);
        }
        NewField f = request.Field;
        if (!IsValidName(f.Name))
        {
            return new SchemaOutcome(new SchemaRefusal(3125, null), default, _pageCount);
        }
        switch (FieldNameClashOf(table.Columns.Select(c => c.Name), f.Name, _sortOrder, out string? dupUndecided))
        {
            case FieldNameClash.Duplicate:
                // evidence/r-q46-dao-ddl-multi/cf-attached-scalar-accdb, cf-attached-scalar-mdb (after-dup-err):
                // case-insensitive duplicate field fails 3191 from DAO.TableDef with 0 bytes written.
                return new SchemaOutcome(new SchemaRefusal(3191, null), default, _pageCount);
            case FieldNameClash.Undecided:
                return new SchemaOutcome(new SchemaRefusal(null, dupUndecided), default, _pageCount);
        }
        if (workspace.HasDeferredDeleteCounts(_cache))
        {
            return new SchemaOutcome(
                null,
                new AcceptOutcome(
                    false,
                    null,
                    MutationOpen.Publication,
                    "attached DAO TableDef.Fields.Append while an open Recordset holds deferred Delete TableDef counts awaiting rs.Close is not recorded"),
                _pageCount);
        }
        if (f.UnicodeCompression)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"attached DAO Fields.Append with UnicodeCompression on '{f.Name}' is not recorded"), default, _pageCount);
        }
        if (IsComplexFieldType(f.Type) || f.AppendOnly)
        {
            return AddComplexOrAppendOnlyField(
                workspace,
                entry,
                table,
                f,
                request.Route,
                dateUpdateBits,
                request.ComplexFlatGuid,
                request.VhGuid,
                request.VhTypeGuid,
                request.VhModifiedGuid);
        }
        if (f.Expression is { } calcExpr)
        {
            if (FileRefusal(allowJet4Mdb: false) is { } calcFileRefusal)
            {
                return new SchemaOutcome(calcFileRefusal, default, _pageCount);
            }
            if (workspace.Depth > 0)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"attached DAO Fields.Append of calculated column '{f.Name}' inside BeginTrans is not recorded"), default, _pageCount);
            }
            if (request.RuleBinder is not { } calcBinder)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"attached DAO Fields.Append of calculated column '{f.Name}' requires a rule binder"), default, _pageCount);
            }
            if (ValidateAddedCalculatedField(table, f, calcExpr, calcBinder) is { } calcRefusal)
            {
                return new SchemaOutcome(calcRefusal, default, _pageCount);
            }
            if (table.RowCount != 0)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"attached DAO Fields.Append of calculated column '{f.Name}' on non-empty table '{entry.Name}' ({table.RowCount} rows) is not recorded"), default, _pageCount);
            }
            if (f.Required || f.AllowZeroLength)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"attached DAO Fields.Append of calculated column '{f.Name}' with Required={f.Required}, AllowZeroLength={f.AllowZeroLength} is not recorded"), default, _pageCount);
            }
            if (f.Type is not (NewFieldType.YesNo or NewFieldType.Byte or NewFieldType.Short or NewFieldType.Long
                or NewFieldType.Currency or NewFieldType.Single or NewFieldType.Double or NewFieldType.DateTime
                or NewFieldType.Text or NewFieldType.Memo or NewFieldType.Decimal))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"attached DAO Fields.Append of calculated column '{f.Name}' of type {f.Type} is not recorded"), default, _pageCount);
            }
        }
        else if (f.Type is not (NewFieldType.Long or NewFieldType.Text or NewFieldType.Memo or NewFieldType.Decimal))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"attached DAO Fields.Append of {f.Type} field '{f.Name}' is not recorded (only Long, Text, Memo, Decimal(38,0), ComplexText(109), ComplexLong(104), and Attachment(101) are recorded in evidence/r-q46-dao-ddl-multi/cf-attached-*, r-dao-1b/coll-append-field-existing-rows, r-q63-ready-gate/complex-fields-and-column-history-accdb, and r-q68-ready-gate/edit-pub-and-cx-history-persist-accdb)"), default, _pageCount);
        }
        if (f.Required && f.Type != NewFieldType.Long)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"attached DAO Fields.Append with Required=True on {f.Type} field '{f.Name}' is not recorded (only Long Required=True is recorded in evidence/r-q46-dao-ddl-multi/cf-attached-scalar-*)"), default, _pageCount);
        }
        if (f.AllowZeroLength && f.Type != NewFieldType.Text)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"attached DAO Fields.Append with AllowZeroLength=True on {f.Type} field '{f.Name}' is not recorded (only Text AllowZeroLength=True is recorded in evidence/r-q46-dao-ddl-multi/cf-attached-scalar-*)"), default, _pageCount);
        }
        if (f.Type == NewFieldType.Decimal && (f.Precision != 38 || f.Scale != 0))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"attached DAO Fields.Append of Decimal({f.Precision}, {f.Scale}) field '{f.Name}': only Decimal(38, 0) from CreateField(..., 20) is recorded (evidence/r-q46-dao-ddl-multi/cf-attached-decimal-*)"), default, _pageCount);
        }
        if (f.Type == NewFieldType.Text && f.Size is < 1 or > 255)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"attached DAO Text field '{f.Name}' of size {f.Size}"), default, _pageCount);
        }

        if (TableDefEncoder.SpecOf(table, out string? specFailure) is not { } spec)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s TableDef: {specFailure}"), default, _pageCount);
        }
        if (PinCopy(table.FirstPage) is not { } storedTdef || !LiveTableDefMatchesStored(storedTdef, spec))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s TableDef page {table.FirstPage} holds bytes its re-encoding does not reproduce: rewriting it would lose them (R-PRESERVE-1)"), default, _pageCount);
        }
        if (table.MaxColumns != table.Columns.Count)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"attached DAO Fields.Append on '{entry.Name}' with MaxColumns ({table.MaxColumns}) != Columns.Count ({table.Columns.Count}) (e.g. after DROP COLUMN) is not recorded"), default, _pageCount);
        }
        for (int i = 0; i < table.Columns.Count; i++)
        {
            ColumnDescriptor existing = table.Columns[i];
            if (existing.TypeCode == NativeTypes.Complex && (existing.ExtendedFlags & 0x20) != 0)
            {
                continue;
            }
            if (existing.PhysicalNumber >= table.Columns.Count)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"attached DAO Fields.Append on '{entry.Name}' with non-contiguous column numbering (column {i}: col={existing.ColumnId}, phys={existing.PhysicalNumber}) is not recorded"), default, _pageCount);
            }
        }

        int fixedEnd = 0;
        int maxUserColId = -1;
        foreach (ColumnDescriptor existingCol in table.Columns)
        {
            if (existingCol.TypeCode != NativeTypes.Complex || (existingCol.ExtendedFlags & 0x20) == 0)
            {
                maxUserColId = Math.Max(maxUserColId, existingCol.ColumnId);
            }
            if (existingCol.IsFixed && existingCol.TypeCode != NativeTypes.Boolean)
            {
                fixedEnd = Math.Max(fixedEnd, existingCol.FixedOffset + existingCol.Length);
            }
        }
        ushort nextColNum = (ushort)table.Columns.Count;
        ushort nextColId = (ushort)(maxUserColId + 1);
        ushort variables = spec.VariableColumns;
        uint sortInfo = (uint)_sortOrder.Identifier | ((uint)_sortOrder.Reserved << 16) | ((uint)(byte)_sortOrder.Version << 24);
        uint typeInfo = f.Type switch
        {
            NewFieldType.Text => sortInfo,
            NewFieldType.Decimal => f.Precision | ((uint)f.Scale << 8),
            _ => 0u,
        };
        ColumnSpec newCol;
        int addedFixedBytes = 0;
        bool isLval = f.Type is NewFieldType.Memo or NewFieldType.Ole;
        if (f.Expression is not null)
        {
            // r-q59-ready-gate/calc-field-expression-accdb & r-cplx-rebuild/create-cx-calc (da6db6ad8b79):
            // calculated columns always use Flags=0x02 (variable), ExtendedFlags=0xC0, TypeInfo=0,
            // Length=509 (Text), 0 (Memo), or 39 (fixed/Decimal), with TypeCode 0x03 for YesNo and 0x07 for Decimal.
            byte calcTypeCode = CalculatedStorageTypeCode(f.Type);
            ushort calcLength = f.Type switch
            {
                NewFieldType.Text => 509,
                NewFieldType.Memo => 0,
                _ => 39,
            };
            newCol = new ColumnSpec(f.Name, calcTypeCode, nextColNum, variables, nextColId, 0u, VariableColumnFlags, CalculatedColumnExtendedFlags, 0, calcLength);
            variables++;
        }
        else switch (f.Type)
            {
                case NewFieldType.YesNo:
                    newCol = new ColumnSpec(f.Name, NativeTypes.Boolean, nextColNum, variables, nextColId, typeInfo, FixedColumnFlags, 0x00, 0, 1);
                    break;
                case NewFieldType.Byte:
                    addedFixedBytes = 1;
                    newCol = new ColumnSpec(f.Name, NativeTypes.Byte, nextColNum, variables, nextColId, typeInfo, FixedColumnFlags, 0x00, (ushort)fixedEnd, 1);
                    break;
                case NewFieldType.Short:
                    addedFixedBytes = 2;
                    newCol = new ColumnSpec(f.Name, NativeTypes.Integer, nextColNum, variables, nextColId, typeInfo, FixedColumnFlags, 0x00, (ushort)fixedEnd, 2);
                    break;
                case NewFieldType.Long:
                    addedFixedBytes = 4;
                    newCol = new ColumnSpec(f.Name, NativeTypes.Long, nextColNum, variables, nextColId, typeInfo, FixedColumnFlags, 0x00, (ushort)fixedEnd, 4);
                    break;
                case NewFieldType.Currency:
                    addedFixedBytes = 8;
                    newCol = new ColumnSpec(f.Name, NativeTypes.Currency, nextColNum, variables, nextColId, typeInfo, FixedColumnFlags, 0x00, (ushort)fixedEnd, 8);
                    break;
                case NewFieldType.Single:
                    addedFixedBytes = 4;
                    newCol = new ColumnSpec(f.Name, NativeTypes.Single, nextColNum, variables, nextColId, typeInfo, FixedColumnFlags, 0x00, (ushort)fixedEnd, 4);
                    break;
                case NewFieldType.Double:
                    addedFixedBytes = 8;
                    newCol = new ColumnSpec(f.Name, NativeTypes.Double, nextColNum, variables, nextColId, typeInfo, FixedColumnFlags, 0x00, (ushort)fixedEnd, 8);
                    break;
                case NewFieldType.DateTime:
                    addedFixedBytes = 8;
                    newCol = new ColumnSpec(f.Name, NativeTypes.DateTime, nextColNum, variables, nextColId, typeInfo, FixedColumnFlags, 0x00, (ushort)fixedEnd, 8);
                    break;
                case NewFieldType.Guid:
                    addedFixedBytes = 16;
                    newCol = new ColumnSpec(f.Name, NativeTypes.Guid, nextColNum, variables, nextColId, typeInfo, FixedColumnFlags, 0x00, (ushort)fixedEnd, 16);
                    break;
                case NewFieldType.Decimal:
                    addedFixedBytes = 17;
                    newCol = new ColumnSpec(f.Name, NativeTypes.Numeric, nextColNum, variables, nextColId, typeInfo, FixedColumnFlags, 0x00, (ushort)fixedEnd, 17);
                    break;
                case NewFieldType.VarBinary:
                    newCol = new ColumnSpec(f.Name, NativeTypes.Binary, nextColNum, variables, nextColId, typeInfo, VariableColumnFlags, 0x00, 0, (ushort)f.Size);
                    variables++;
                    break;
                case NewFieldType.Text:
                    newCol = new ColumnSpec(f.Name, NativeTypes.Text, nextColNum, variables, nextColId, typeInfo, VariableColumnFlags, 0x00, 0, (ushort)(f.Size * 2));
                    variables++;
                    break;
                case NewFieldType.Ole:
                case NewFieldType.Memo:
                    newCol = new ColumnSpec(f.Name, f.Type == NewFieldType.Memo ? NativeTypes.Memo : NativeTypes.Ole, nextColNum, variables, nextColId, typeInfo, VariableColumnFlags, 0x00, 0, 0);
                    variables++;
                    break;
                default:
                    return new SchemaOutcome(new SchemaRefusal(null, $"attached DAO Fields.Append of unrecorded field type {f.Type}"), default, _pageCount);
            }
        if (addedFixedBytes > 0 && table.MaxColumns > table.Columns.Count)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN fixed-width column '{f.Name}' after DROP COLUMN (MaxColumns={table.MaxColumns} > Columns.Count={table.Columns.Count}) is not recorded (evidence/r-q54-excl-ddl-ix-cmd/excl-alter-add-drop-accdb and excl-alter-add-drop-mdb record variable-width TEXT after DROP COLUMN)"), default, _pageCount);
        }
        if (fixedEnd + addedFixedBytes > ushort.MaxValue)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"fixed column bytes ({fixedEnd + addedFixedBytes}) exceed 16-bit FixedOffset range"), default, _pageCount);
        }

        byte lvalOwnedSlot = 0;
        byte lvalFreeSlot = 0;
        List<LvalColumnMapSpec> newLvalMaps = [.. spec.LvalColumnMaps];
        if (isLval)
        {
            if (table.FreeMap.Page != table.OwnedMap.Page || PinCopy(table.OwnedMap.Page) is not { } mapPage)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s maps are not on one readable map page"), default, _pageCount);
            }
            if (_d.DataPage.Owner.Read(mapPage) != 0)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s map page {table.OwnedMap.Page} has owner {_d.DataPage.Owner.Read(mapPage)}, expected 0"), default, _pageCount);
            }
            ulong mapRowCount = _d.DataPage.RowCount.Read(mapPage);
            if (mapRowCount + 2 > MaxSinglePageMaps)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s map page holds {mapRowCount} maps: appending 2 LVAL maps exceeds single-page capacity ({MaxSinglePageMaps})"), default, _pageCount);
            }
            byte[] mapDryRun = mapPage.ToArray();
            byte[] emptyInlineMap = MapDeclaration.EncodeInline(0, [], _d);
            string? mapFail2 = null;
            if (!DataPages.TryAppendRow(mapDryRun, emptyInlineMap, _d, out lvalOwnedSlot, out string? mapFail1)
                || !DataPages.TryAppendRow(mapDryRun, emptyInlineMap, _d, out lvalFreeSlot, out mapFail2)
                || lvalOwnedSlot != (byte)mapRowCount
                || lvalFreeSlot != (byte)(mapRowCount + 1))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s map page {table.OwnedMap.Page} cannot append 2 LVAL maps: {mapFail1 ?? mapFail2 ?? "unexpected slot"}"), default, _pageCount);
            }
            newLvalMaps.Add(new LvalColumnMapSpec(nextColNum, new RowLocator(table.OwnedMap.Page, lvalOwnedSlot), new RowLocator(table.OwnedMap.Page, lvalFreeSlot)));
        }

        TableDefSpec newSpec = spec with
        {
            MaxColumns = (ushort)(spec.Columns.Count + 1),
            VariableColumns = variables,
            Columns = [.. spec.Columns, newCol],
            LvalColumnMaps = newLvalMaps,
        };
        int maxSinglePage = _d.PageSize - _d.TableDef.ContinuationDataOffset;
        int encodedLen = EncodedTableDefLength(newSpec);
        if (encodedLen > maxSinglePage)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s TableDef with field '{f.Name}' needs {encodedLen} bytes, exceeding one single-page TableDef ({maxSinglePage} bytes; multi-page TableDef is not recorded)"), default, _pageCount);
        }
        byte[] newTdefBytes = EncodeTableDefPreservingTail(newSpec, storedTdef);

        // Read and decode existing MSysObjects.LvProp so we append this field's ColumnValues map preserving existing Names & Maps.
        if (!TryReadTableLvProp(entry, out _, out List<string> baseNames, out List<PropertyMap> baseMaps, out SchemaRefusal? lvRefusal, EffectiveOverlay(workspace)))
        {
            return new SchemaOutcome(lvRefusal, default, _pageCount);
        }
        foreach (PropertyMap m in baseMaps)
        {
            if (m.Kind == PropertySectionKind.ColumnValues && string.Equals(m.MapName, f.Name, StringComparison.OrdinalIgnoreCase))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"table '{entry.Name}' MSysObjects.LvProp already holds a ColumnValues section for '{m.MapName}'"), default, _pageCount);
            }
        }

        List<DaoPropertyStep> steps = BuildDaoPropertySteps([f], baseNames, baseMaps);
        foreach (DaoPropertyStep step in steps)
        {
            int blobLen = PropertyBlob.Encode(step.Names, step.Maps).Length;
            if (blobLen > LongValuePlan.SingleRowPayloadMax)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"attached DAO Fields.Append property blob ({blobLen} bytes) exceeds single-row LVAL limit ({LongValuePlan.SingleRowPayloadMax}): chained MSysObjects.LvProp is not recorded"), default, _pageCount);
            }
        }

        DeferredCatalogCommit? absorbedDeferred = null;
        DeferredCatalogCommitKind? allowedPendingKind = null;
        bool flushedPriorDeferred = false;
        if (workspace.TryPeekDeferredCatalogCommit(_cache, out DeferredCatalogCommit? priorDeferred))
        {
            if (priorDeferred!.Kind != DeferredCatalogCommitKind.TableDefAppend || priorDeferred.PendingTableDefPage != table.FirstPage)
            {
                return new SchemaOutcome(
                    null,
                    new AcceptOutcome(
                        false,
                        null,
                        MutationOpen.Publication,
                        $"attached DAO Fields.Append on '{entry.Name}' (page {table.FirstPage}) while a deferred catalog commit of kind {priorDeferred.Kind} on page {priorDeferred.PendingTableDefPage} is pending is not recorded"),
                    _pageCount);
            }
            if (workspace.Depth > 0)
            {
                // Preserve deferred MSysACEs / TableDefAppend across BeginTrans .. Rollback/CommitTrans until Close
                // (evidence/r-q60-ready-gate/dao-props-and-rich-tables-accdb-mdb: page 3 updates only at Close).
                allowedPendingKind = DeferredCatalogCommitKind.TableDefAppend;
            }
            else if (priorDeferred.Edits.Any(e => e.Page != table.FirstPage))
            {
                (MutationOpen flushOpen, string? flushDetail) = workspace.FlushDeferredCatalogCommit(_cache);
                if (flushOpen != MutationOpen.None)
                {
                    return new SchemaOutcome(null, new AcceptOutcome(false, null, flushOpen, flushDetail), _pageCount);
                }
                flushedPriorDeferred = true;
            }
            else
            {
                TimeSpan elapsed = workspace.Clock() - priorDeferred.QueuedAt!.Value;
                if (elapsed < TransactionCoordinator.ObservedSameBurstMax)
                {
                    absorbedDeferred = priorDeferred;
                    allowedPendingKind = DeferredCatalogCommitKind.TableDefAppend;
                }
                else if (elapsed >= TransactionCoordinator.ObservedNewBurstMin)
                {
                    (MutationOpen flushOpen, string? flushDetail) = workspace.FlushDeferredCatalogCommit(_cache);
                    if (flushOpen != MutationOpen.None)
                    {
                        return new SchemaOutcome(null, new AcceptOutcome(false, null, flushOpen, flushDetail), _pageCount);
                    }
                    flushedPriorDeferred = true;
                }
                else
                {
                    return new SchemaOutcome(
                        null,
                        new AcceptOutcome(
                            false,
                            null,
                            MutationOpen.CommitBurstGap,
                            $"elapsed {elapsed.TotalSeconds:F3} s since the previous DAO TableDef write falls in the unobserved [{TransactionCoordinator.ObservedSameBurstMax.TotalSeconds:F2} s, {TransactionCoordinator.ObservedNewBurstMin.TotalSeconds:F1} s) deferred-TableDef window"),
                        _pageCount);
                }
            }
        }

        IReadOnlyList<uint> sessionReserved1 = workspace.SessionReservedPages(_cache);
        bool useExtent1 = workspace.Depth == 0 && !workspace.HasGlobalMapActivity(_cache);
        ulong extent = _pageCount;
        AcceptOutcome commit1 = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileAddFieldCommit1(
                p,
                entry,
                table,
                newTdefBytes,
                isLval,
                lvalOwnedSlot,
                lvalFreeSlot,
                steps[0],
                dateUpdateBits,
                sessionReserved1,
                useExtent1,
                out extent),
            allowPendingDeferredKind: allowedPendingKind,
            baseExtentPages: _pageCount);
        bool commit1Ok = workspace.Depth > 0 ? commit1.Accepted : Published(commit1);
        if (!commit1Ok)
        {
            return new SchemaOutcome(null, commit1, _pageCount, PublishedAny: flushedPriorDeferred);
        }
        if (absorbedDeferred is not null)
        {
            workspace.ClearDeferredCatalogCommit(_cache);
        }

        for (int s = 1; s < steps.Count; s++)
        {
            DaoPropertyStep propStep = steps[s];
            ulong published = extent;
            IReadOnlyList<uint> sessionReservedNext = workspace.SessionReservedPages(_cache);
            bool useExtentNext = workspace.Depth == 0 && !workspace.HasGlobalMapActivity(_cache);
            AcceptOutcome stepOutcome = workspace.AcceptSchemaChange(
                _cache,
                ObjectSemantics,
                p => CompileDaoPropertyStep(p, entry.Root, propStep, dateUpdateBits, published, sessionReservedNext, useExtentNext, allowSharedLvalPage: true, out extent),
                allowPendingDeferredKind: workspace.Depth > 0 ? allowedPendingKind : null);
            bool stepOk = workspace.Depth > 0 ? stepOutcome.Accepted : Published(stepOutcome);
            if (!stepOk)
            {
                string why = stepOutcome.Detail ?? stepOutcome.Error?.Describe() ?? stepOutcome.Open.ToString();
                return new SchemaOutcome(
                    null,
                    commit1 with
                    {
                        Error = stepOutcome.Error,
                        Open = stepOutcome.Open == MutationOpen.None && stepOutcome.Error is null ? MutationOpen.Publication : stepOutcome.Open,
                        Detail = $"attached DAO Fields.Append of {entry.Name}.{f.Name}: commit {s + 1} of {steps.Count} failed after TableDef was updated: {why}",
                    },
                    Math.Max(published, _cache.KnownExtentPages),
                    PublishedAny: workspace.Depth == 0);
            }
        }

        if (workspace.Depth > 0)
        {
            return new SchemaOutcome(null, commit1, extent, PublishedAny: false);
        }

        workspace.SetDeferredCatalogCommit(
            _cache,
            new DeferredCatalogCommit(
                [new PageEdit(table.FirstPage, NoOpPageDelta.Instance, PageRole.Catalog)],
                [new LockResource(table.FirstPage, LockPurpose.TableDef)],
                Kind: DeferredCatalogCommitKind.TableDefAppend,
                QueuedAt: workspace.Clock(),
                PendingTableDefPage: table.FirstPage));
        return new SchemaOutcome(null, commit1, extent, PublishedAny: true);
    }

    private CompiledChange CompileAddFieldCommit1(
        FileParticipant p,
        CatalogEntry entry,
        TableDefinition table,
        byte[] newTdefBytes,
        bool addLvalMaps,
        byte lvalOwnedSlot,
        byte lvalFreeSlot,
        DaoPropertyStep firstStep,
        ulong dateUpdateBits,
        IReadOnlyList<uint> sessionReserved,
        bool useSessionExtentReservation,
        out ulong extent)
    {
        extent = _pageCount;
        var work = new Work(p);
        var allocator = new PageAllocator(_cache, _d, _pageCount, sessionReserved);
        List<uint> releasedAtClose = [];
        List<uint> reservedExtentPages = [];
        if (addLvalMaps)
        {
            byte[] emptyInlineMap = MapDeclaration.EncodeInline(0, [], _d);
            if (!work.Apply(new PageEdit(table.OwnedMap.Page, new DataPageAppendDelta(emptyInlineMap, lvalOwnedSlot, _d), PageRole.Map))
                || !work.Apply(new PageEdit(table.OwnedMap.Page, new DataPageAppendDelta(emptyInlineMap, lvalFreeSlot, _d), PageRole.Map)))
            {
                return work.NotWritten();
            }
        }
        if (!work.Apply(new PageEdit(table.FirstPage, new WholePage(newTdefBytes), PageRole.Catalog)))
        {
            return work.NotWritten();
        }
        if (!ApplyObjectProperties(
            work,
            p.Overlay,
            allocator,
            entry.Root,
            firstStep.Maps,
            dateUpdateBits,
            releasedAtClose,
            explicitNames: firstStep.Names,
            useSessionExtentReservation: useSessionExtentReservation,
            reservedExtentPages: reservedExtentPages,
            allowSharedLvalPage: true))
        {
            return work.NotWritten();
        }
        if (allocator.NewlyReservedExtentPages.Count > 0)
        {
            reservedExtentPages.AddRange(allocator.NewlyReservedExtentPages);
            releasedAtClose.AddRange(allocator.NewlyReservedExtentPages);
        }
        extent = PageAllocator.ExtentOf(_cache, Math.Max(_pageCount, allocator.ExtentPages), p.Overlay);
        bool unreservedAlloc = allocator.AllocatedCount > allocator.ConsumedReservedPages.Count;
        return work.Change(
            _cache,
            releasedAtClose,
            hasReservedExtent: reservedExtentPages.Count > 0,
            reservedExtentPages: reservedExtentPages,
            consumedReservedPages: allocator.ConsumedReservedPages,
            allocatedGlobalMapPages: unreservedAlloc ? [.. allocator.AllocatedPages] : null,
            baseExtentPages: unreservedAlloc ? Math.Max(_pageCount, allocator.ExtentPages) : 0);
    }

    /// <summary>
    /// DAO <c>Field.ValidationRule</c> and <c>Field.ValidationText</c> puts on a stored ACCDB or Jet 4 MDB table's Long
    /// or Text field (W-08, tasks 9dvt and nk97; qualified.md <c>r-q37</c>, <c>evidence/r-q37-valrule-put/</c>,
    /// <c>evidence/r-q42-field-rule-and/</c>): updates only the table's <c>MSysObjects</c> row (<c>DateUpdate</c> and
    /// <c>LvProp</c>, through the one shared <see cref="ApplyObjectProperties"/> writer), page 0's commit counter, and
    /// the LVAL / map pages that hold the MR2 property blob. Leaving <paramref name="value"/> empty removes the property
    /// (and its column section when empty) while keeping its name in the MR2 Names section (writing the 40-byte
    /// Names-only inline blob when <c>LvProp</c> was Null). <c>ValidationText</c> is recorded on both empty and populated
    /// tables (<c>evidence/r-q42-field-rule-and/rule-and2-ne-accdb</c>, <c>evidence/r-q42-field-rule-and/rule-and2-ne-mdb</c>);
    /// <c>ValidationRule</c> on a populated
    /// table remains refused by name. Unrecorded shapes (replacing an existing chained <c>LvProp</c>, chained
    /// <c>LvProp</c> on Jet 4 MDB or spanning three or more pages, non-Long/Text or AutoNumber column, MSysObjects page
    /// split, or inside <c>BeginTrans</c>) stay refused by name.
    /// </summary>
    public SchemaOutcome SetFieldValidationProperty(
        TransactionCoordinator workspace,
        string tableName,
        string columnName,
        FieldValidationProperty property,
        string value,
        ulong dateUpdateBits,
        uint? longValueTicks = null)
    {
        if (property == FieldValidationProperty.AllowZeroLength)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "Field.AllowZeroLength is a Boolean property; use SetFieldAllowZeroLength"), default, _pageCount);
        }
        return SetFieldPropertyCore(workspace, tableName, columnName, property, value, allowZeroLength: null, dateUpdateBits, longValueTicks);
    }

    /// <summary>
    /// DAO <c>TableDef.ValidationRule</c> and <c>TableDef.ValidationText</c> puts on a stored empty or populated
    /// ACCDB table (W-08 / R-CAT-1; <c>evidence/r-q58-ready-gate/field-rules-and-tdef-valrule-accdb</c>): merges the
    /// property into <c>ObjectValues("")</c> of the table's <c>MSysObjects.LvProp</c> (<c>ValidationRule</c> flags
    /// <c>0x01</c>, Memo <c>0x0C</c> without trailing NUL; <c>ValidationText</c> flags <c>0x01</c>, Text <c>0x0A</c>),
    /// preserving existing <c>ColumnValues</c> sections and updating <c>DateUpdate</c>. Clearing, MDB, and
    /// <c>BeginTrans</c> remain refused by name.
    /// </summary>
    public SchemaOutcome SetTableValidationProperty(
        TransactionCoordinator workspace,
        string tableName,
        FieldValidationProperty property,
        string value,
        ulong dateUpdateBits,
        uint? longValueTicks = null)
    {
        if (FileRefusal(allowJet4Mdb: true, out bool isJet4Mdb) is { } file)
        {
            return new SchemaOutcome(file, default, _pageCount);
        }
        if (property is not (FieldValidationProperty.ValidationRule or FieldValidationProperty.ValidationText))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"TableDef.{property} is not a TableDef validation property"), default, _pageCount);
        }
        if (workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"setting TableDef.{property} inside BeginTrans is not recorded (evidence/r-q58-ready-gate/field-rules-and-tdef-valrule-accdb)"), default, _pageCount);
        }
        if (HasPendingCatalogCloseEdits(workspace))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, $"SetTableValidationProperty({property}) while deferred RenameIndex/SetTableAttributes/SetFieldOrdinalPosition Close edits are pending is not recorded"), _pageCount);
        }
        if (value.Contains('\0'))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"setting TableDef.{property} to a string containing an embedded NUL is not recorded"), default, _pageCount);
        }
        if (FindTable(tableName) is not { } entry || entry.Type != TableObjectType || (entry.Flags & unchecked((int)0x80000002)) != 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"setting TableDef.{property} on table '{tableName}', which the catalog does not list as a user table"), default, _pageCount);
        }
        if (TryLoadEditableTableLvProp(entry, out List<string> names, out List<PropertyMap> updatedMaps, EffectiveOverlay(workspace)) is { } loadFailure)
        {
            return loadFailure;
        }

        string propName = property == FieldValidationProperty.ValidationRule ? "ValidationRule" : "ValidationText";
        int targetMapIndex = updatedMaps.FindIndex(m => m.Kind == PropertySectionKind.ObjectValues && m.MapName.Length == 0);
        if (value.Length == 0)
        {
            if (Table(entry, out string? tableFailure) is not { } table)
            {
                return new SchemaOutcome(new SchemaRefusal(null, tableFailure), default, _pageCount);
            }
            if (table.RowCount > 0 && (isJet4Mdb || property != FieldValidationProperty.ValidationRule))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"clearing TableDef.{property} on non-empty table '{entry.Name}' ({table.RowCount} row(s)){(isJet4Mdb ? " in Jet 4 MDB" : "")} is not recorded (evidence/r-q59-ready-gate/valrule-clear-and-field-edges-accdb records ACCDB TableDef.ValidationRule only)"), default, _pageCount);
            }
            if (names.Count == 0 && updatedMaps.Count == 0)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"clearing TableDef.{property} on '{entry.Name}': table has no MSysObjects.LvProp blob"), default, _pageCount);
            }
            bool propertyWasPresent = false;
            if (targetMapIndex >= 0)
            {
                PropertyMap existing = updatedMaps[targetMapIndex];
                List<StoredProperty> kept = [.. existing.Properties.Where(p => !string.Equals(p.Name, propName, StringComparison.Ordinal))];
                if (kept.Count != existing.Properties.Count)
                {
                    propertyWasPresent = true;
                }
                if (kept.Count == 0)
                {
                    updatedMaps.RemoveAt(targetMapIndex);
                }
                else if (kept.Count != existing.Properties.Count)
                {
                    updatedMaps[targetMapIndex] = new PropertyMap(existing.Kind, existing.MapName, kept);
                }
            }
            if (!propertyWasPresent && !names.Contains(propName, StringComparer.Ordinal))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"clearing TableDef.{property} on '{entry.Name}': property is absent from MSysObjects.LvProp"), default, _pageCount);
            }
        }
        else
        {
            StoredProperty newProp = property == FieldValidationProperty.ValidationRule
                ? new StoredProperty("ValidationRule", 0x01, NativeTypes.Memo, System.Text.Encoding.Unicode.GetBytes(value))
                : new StoredProperty("ValidationText", 0x01, NativeTypes.Text, System.Text.Encoding.Unicode.GetBytes(value));

            if (!names.Contains(propName, StringComparer.Ordinal))
            {
                names.Add(propName);
            }
            if (targetMapIndex >= 0)
            {
                PropertyMap existing = updatedMaps[targetMapIndex];
                List<StoredProperty> props = [.. existing.Properties];
                int existingPropIndex = props.FindIndex(p => string.Equals(p.Name, propName, StringComparison.Ordinal));
                if (existingPropIndex >= 0)
                {
                    props[existingPropIndex] = newProp;
                }
                else
                {
                    props.Add(newProp);
                }
                updatedMaps[targetMapIndex] = new PropertyMap(existing.Kind, existing.MapName, props);
            }
            else
            {
                updatedMaps.Add(new PropertyMap(PropertySectionKind.ObjectValues, string.Empty, [newProp]));
            }
        }

        return PublishLvPropUpdate(workspace, entry, names, [.. updatedMaps], isJet4Mdb, dateUpdateBits, longValueTicks);
    }

    /// <summary>
    /// DAO <c>Field.AllowZeroLength</c> put on a stored empty ACCDB or Jet 4 MDB table's Text field (W-08, task nk97;
    /// <c>evidence/r-q42-field-rule-and/rule-and2-ne-accdb</c>, <c>evidence/r-q42-field-rule-and/rule-and2-ne-mdb</c>,
    /// <c>evidence/r-q42-field-rule-and/azl-explicit-false-accdb</c>, <c>evidence/r-q42-field-rule-and/azl-explicit-false-mdb</c>,
    /// <c>evidence/r-q42-field-rule-and/disc-text-forms-accdb</c>, <c>evidence/r-q42-field-rule-and/disc-text-forms-mdb</c>):
    /// writes the <c>AllowZeroLength</c> Boolean property (<c>0xFF</c> for true,
    /// <c>0x00</c> for false; flags <c>0x01</c>, native type <c>0x01</c>) into the table's <c>MSysObjects.LvProp</c>
    /// through the one shared <see cref="ApplyObjectProperties"/> writer (a 65-byte MR2 blob goes to an external
    /// SingleRow LVAL page, and distinct tables share the free-map <c>MSysObjects.LvProp</c> LVAL page). Non-empty
    /// tables, non-Text columns, and <c>BeginTrans</c> remain refused by name.
    /// </summary>
    public SchemaOutcome SetFieldAllowZeroLength(
        TransactionCoordinator workspace,
        string tableName,
        string columnName,
        bool allowZeroLength,
        ulong dateUpdateBits,
        uint? longValueTicks = null) =>
        SetFieldPropertyCore(workspace, tableName, columnName, FieldValidationProperty.AllowZeroLength, value: null, allowZeroLength, dateUpdateBits, longValueTicks);

    /// <summary>
    /// Attached DAO <c>Field3.Required</c> and <c>Field3.DefaultValue</c> puts on a stored empty or populated ACCDB
    /// table's non-AutoNumber Long or Text field (W-07, W-08 / R-CAT-1;
    /// <c>evidence/r-q56-dao-ddl-props/field-default-required-put-accdb</c>): merges the property into the table's
    /// <c>MSysObjects.LvProp</c> (<c>Required</c> as Boolean <c>0xFF</c>/<c>0x00</c>; <c>DefaultValue</c> via
    /// <see cref="DefaultValueProperty"/> or deleted when empty string while keeping the name in <c>Names</c>) through
    /// <see cref="ApplyObjectProperties"/>, updating <c>DateUpdate</c> and sharing/promoting to an LVAL page without
    /// modifying existing table data pages. Jet 4 MDB, exclusive sessions, and <c>BeginTrans</c> remain refused by name.
    /// </summary>
    public SchemaOutcome SetFieldMetadata(
        TransactionCoordinator workspace,
        string tableName,
        string columnName,
        FieldMetadataProperty property,
        bool? required = null,
        string? defaultValue = null,
        ulong dateUpdateBits = 0,
        uint? longValueTicks = null)
    {
        if (FileRefusal(allowJet4Mdb: true, out bool isJet4Mdb) is { } file)
        {
            return new SchemaOutcome(file, default, _pageCount);
        }
        if (property == FieldMetadataProperty.Expression)
        {
            if (FindTable(tableName) is { } calcEntry && Table(calcEntry, out _) is { } calcTable)
            {
                string[] colNames = [.. calcTable.Columns.Select(c => c.Name)];
                if (TryMatchFieldName(columnName, colNames, out int colIdx, out _) && colIdx >= 0
                    && (calcTable.Columns[colIdx].CalculatedResultType is not null
                        || ScalarCodecs.IsCalculated(calcTable.Columns[colIdx], _d.Payload)))
                {
                    // r-q67-ready-gate/calc-recompute-and-text-date-accdb (69ae3fe147.a1.json):
                    // Field.Expression on a persisted calculated column is immutable; putting it fails 3191.
                    return new SchemaOutcome(new SchemaRefusal(3191, null, "Cannot define field more than once."), default, _pageCount);
                }
            }
            return new SchemaOutcome(new SchemaRefusal(null, $"setting Field.{property} on '{tableName}.{columnName}' is not recorded (69ae3fe147.a1 records persisted calculated Expression -> 3191)"), default, _pageCount);
        }
        if (workspace.IsExclusiveSession(_cache)
            && property is not (FieldMetadataProperty.DefaultValue or FieldMetadataProperty.Required or FieldMetadataProperty.AppendOnly))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"setting Field.{property} in an exclusive session is not recorded (evidence/r-q56-dao-ddl-props/field-default-required-put-accdb)"), default, _pageCount);
        }
        if (property == FieldMetadataProperty.Required && !required.HasValue)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "SetFieldMetadata(Required) requires a boolean value"), default, _pageCount);
        }
        if (property == FieldMetadataProperty.AppendOnly)
        {
            if (!required.HasValue)
            {
                return new SchemaOutcome(new SchemaRefusal(null, "SetFieldMetadata(AppendOnly) requires a boolean value"), default, _pageCount);
            }
            return SetFieldAppendOnly(workspace, tableName, columnName, required.Value, dateUpdateBits, longValueTicks);
        }
        if (property == FieldMetadataProperty.DefaultValue && defaultValue is null)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "SetFieldMetadata(DefaultValue) requires a non-null string value (pass empty string to clear)"), default, _pageCount);
        }
        string propName = property == FieldMetadataProperty.Required ? "Required" : "DefaultValue";
        bool deleteProperty = property == FieldMetadataProperty.DefaultValue && defaultValue!.Length == 0;
        StoredProperty? newProp = property == FieldMetadataProperty.Required
            ? new StoredProperty("Required", 0x01, NativeTypes.Boolean, [required!.Value ? (byte)0xFF : (byte)0x00])
            : deleteProperty
                ? null
                : DefaultValueProperty(defaultValue!);
        return SetFieldColumnPropertyCore(
            workspace,
            tableName,
            columnName,
            propName,
            propertyLabel: property.ToString(),
            newProp,
            deleteProperty,
            textForNullCheck: defaultValue,
            allowNonEmptyTable: true,
            allowTextOnly: false,
            allowJet4Mdb: true,
            dateUpdateBits,
            longValueTicks,
            allowExclusiveExtentReservation: property is FieldMetadataProperty.DefaultValue or FieldMetadataProperty.Required,
            allowDeleteOnNonEmptyTable: property == FieldMetadataProperty.DefaultValue);
    }

    private SchemaOutcome SetFieldPropertyCore(
        TransactionCoordinator workspace,
        string tableName,
        string columnName,
        FieldValidationProperty property,
        string? value,
        bool? allowZeroLength,
        ulong dateUpdateBits,
        uint? longValueTicks)
    {
        string propName = property switch
        {
            FieldValidationProperty.ValidationRule => "ValidationRule",
            FieldValidationProperty.ValidationText => "ValidationText",
            _ => "AllowZeroLength",
        };
        bool deleteProperty = property != FieldValidationProperty.AllowZeroLength && value!.Length == 0;
        StoredProperty? newProp = deleteProperty
            ? null
            : property switch
            {
                FieldValidationProperty.ValidationRule => new StoredProperty("ValidationRule", 0x01, NativeTypes.Memo, System.Text.Encoding.Unicode.GetBytes(value + "\0")),
                FieldValidationProperty.ValidationText => new StoredProperty("ValidationText", 0x01, NativeTypes.Text, System.Text.Encoding.Unicode.GetBytes(value!)),
                _ => new StoredProperty("AllowZeroLength", 0x01, NativeTypes.Boolean, [allowZeroLength!.Value ? (byte)0xFF : (byte)0x00]),
            };
        // evidence/r-err-1b/create-accdb-base (f5515d5482.a1 call 34): preq.AllowZeroLength(False) on populated table P
        // with non-empty values succeeds; existing rows holding "" are checked and refused by name in SetFieldColumnPropertyCore.
        bool allowNonEmpty = property is FieldValidationProperty.ValidationRule or FieldValidationProperty.ValidationText or FieldValidationProperty.AllowZeroLength;
        return SetFieldColumnPropertyCore(
            workspace,
            tableName,
            columnName,
            propName,
            propertyLabel: property.ToString(),
            newProp,
            deleteProperty,
            textForNullCheck: value ?? allowZeroLength?.ToString(),
            allowNonEmptyTable: allowNonEmpty,
            allowTextOnly: property == FieldValidationProperty.AllowZeroLength,
            allowJet4Mdb: true,
            dateUpdateBits,
            longValueTicks,
            allowExclusiveExtentReservation: property == FieldValidationProperty.AllowZeroLength,
            allowDeleteOnNonEmptyTable: property == FieldValidationProperty.ValidationRule,
            requireNoEmptyStringsWhenPopulated: property == FieldValidationProperty.AllowZeroLength && allowZeroLength == false);
    }

    private SchemaOutcome SetFieldColumnPropertyCore(
        TransactionCoordinator workspace,
        string tableName,
        string columnName,
        string propName,
        string propertyLabel,
        StoredProperty? newProp,
        bool deleteProperty,
        string? textForNullCheck,
        bool allowNonEmptyTable,
        bool allowTextOnly,
        bool allowJet4Mdb,
        ulong dateUpdateBits,
        uint? longValueTicks,
        bool allowExclusiveExtentReservation = false,
        bool allowDeleteOnNonEmptyTable = false,
        bool requireNoEmptyStringsWhenPopulated = false)
    {
        if (FileRefusal(allowJet4Mdb, out bool isJet4Mdb) is { } file)
        {
            return new SchemaOutcome(file, default, _pageCount);
        }
        if (workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"setting Field.{propertyLabel} inside BeginTrans is not recorded (evidence/r-q37-valrule-put)"), default, _pageCount);
        }
        if (HasPendingCatalogCloseEdits(workspace))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, $"setting Field.{propertyLabel} while deferred RenameIndex/SetTableAttributes/SetFieldOrdinalPosition Close edits are pending is not recorded"), _pageCount);
        }
        if (textForNullCheck is not null && textForNullCheck.Contains('\0'))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"setting Field.{propertyLabel} to a string containing an embedded NUL is not recorded (evidence/r-q37-valrule-put)"), default, _pageCount);
        }
        if (FindTable(tableName) is not { } entry)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"setting Field.{propertyLabel} on table '{tableName}', which the catalog does not list"), default, _pageCount);
        }
        if (Table(entry, out string? tableFailure) is not { } table)
        {
            return new SchemaOutcome(new SchemaRefusal(null, tableFailure), default, _pageCount);
        }
        if ((!allowNonEmptyTable || (deleteProperty && (isJet4Mdb || !allowDeleteOnNonEmptyTable))) && table.RowCount > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"setting Field.{propertyLabel} to '{textForNullCheck}' on non-empty table '{entry.Name}' ({table.RowCount} row(s)) is not recorded (only non-empty ValidationText and ACCDB Field.ValidationRule clear on populated tables are recorded)"), default, _pageCount);
        }
        string[] colNames = [.. table.Columns.Select(c => c.Name)];
        if (!TryMatchFieldName(columnName, colNames, out int colIdx, out string? colUndecided) || colIdx < 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, colUndecided ?? $"setting Field.{propertyLabel} on column '{columnName}', which table '{entry.Name}' does not have"), default, _pageCount);
        }
        ColumnDescriptor column = table.Columns[colIdx];
        if (allowTextOnly)
        {
            if (column.CalculatedResultType is not null || column.IsAutoNumber || column.TypeCode != NativeTypes.Text)
            {
                return new SchemaOutcome(
                    new SchemaRefusal(null, $"setting Field.{propertyLabel} on column '{column.Name}' (native type 0x{column.TypeCode:X2}{(column.IsAutoNumber ? ", AutoNumber" : "")}{(column.CalculatedResultType is not null ? ", calculated" : "")}) is not recorded: evidence/r-q42-field-rule-and records non-AutoNumber Text columns"),
                    default,
                    _pageCount);
            }
            if (requireNoEmptyStringsWhenPopulated && table.RowCount > 0)
            {
                if (isJet4Mdb)
                {
                    return new SchemaOutcome(
                        new SchemaRefusal(null, $"setting Field.AllowZeroLength to False on non-empty Jet 4 MDB table '{entry.Name}' ({table.RowCount} row(s)) is not recorded (r-err-1b/create-accdb-base records ACCDB only)"),
                        default,
                        _pageCount);
                }
                // evidence/r-err-1b/create-accdb-base (f5515d5482.a1 call 34): P.Req has 3 non-null non-empty rows ('r1', 'r2', 'r3')
                // when AllowZeroLength = False is set; existing Null or empty-string rows are unrecorded and refused by name.
                var scanSource = new PageSource(_cache, _overlay);
                List<TraversalFailure> scanFailures = [];
                foreach (RowView row in RowResolver.Scan(scanSource, _d, table, _pageCount, scanFailures))
                {
                    using (row)
                    {
                        NativeValue existingVal = FieldDecoder.Read(row, table, column, scanSource, _d);
                        if (existingVal.Kind == NativeKind.Null || (existingVal.Kind == NativeKind.Text && existingVal.Text is { Length: 0 }))
                        {
                            return new SchemaOutcome(
                                new SchemaRefusal(null, $"setting Field.AllowZeroLength to False on non-empty table '{entry.Name}' when an existing row holds Null or an empty string in '{column.Name}' is not recorded (r-err-1b/create-accdb-base has non-null non-empty rows only)"),
                                default,
                                _pageCount);
                        }
                    }
                }
                if (scanFailures.Count > 0)
                {
                    return new SchemaOutcome(
                        new SchemaRefusal(null, $"scanning non-empty table '{entry.Name}' for empty strings before AllowZeroLength=False failed: {scanFailures[0].Predicate}"),
                        default,
                        _pageCount);
                }
            }
        }
        else if (column.CalculatedResultType is not null
            || column.IsAutoNumber
            || (column.TypeCode is not (NativeTypes.Long or NativeTypes.Text or NativeTypes.Integer or NativeTypes.Double)
                && !(propertyLabel == nameof(FieldMetadataProperty.DefaultValue)
                    && column.TypeCode is NativeTypes.DateTime or NativeTypes.Byte or NativeTypes.Single or NativeTypes.Currency or NativeTypes.Boolean or NativeTypes.Memo or NativeTypes.Numeric)))
        {
            return new SchemaOutcome(
                new SchemaRefusal(null, $"setting Field.{propertyLabel} on column '{column.Name}' (native type 0x{column.TypeCode:X2}{(column.IsAutoNumber ? ", AutoNumber" : "")}{(column.CalculatedResultType is not null ? ", calculated" : "")}) is not recorded: evidence/r-q37-valrule-put, r-q62-ready-gate/dao-rich-tables-and-mdb-props-gaps, r-q63-ready-gate/edit-publication-remaining-accdb-mdb, & r-q66-ready-gate/value-diff-defaults-and-dup-create-sql-accdb record Long, Integer, Double, Text, and DefaultValue on DateTime/Byte/Single/Currency/YesNo/Memo/Decimal columns"),
                default,
                _pageCount);
        }

        // Inspect the existing MSysObjects.LvProp blob and build the updated Names + Maps preserving existing order.
        if (TryLoadEditableTableLvProp(entry, out List<string> names, out List<PropertyMap> updatedMaps, EffectiveOverlay(workspace)) is { } loadFailure)
        {
            return loadFailure;
        }

        int targetMapIndex = -1;
        for (int i = 0; i < updatedMaps.Count; i++)
        {
            PropertyMap m = updatedMaps[i];
            if (m.Kind == PropertySectionKind.ColumnValues)
            {
                if (string.Equals(m.MapName, column.Name, StringComparison.Ordinal))
                {
                    targetMapIndex = i;
                }
                else if (string.Equals(m.MapName, column.Name, StringComparison.OrdinalIgnoreCase))
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"table '{entry.Name}' MSysObjects.LvProp holds column section '{m.MapName}' differing only in case from column '{column.Name}': case-differing MR2 column sections are not recorded"), default, _pageCount);
                }
            }
        }

        if (deleteProperty)
        {
            if (names!.Count == 0 && updatedMaps.Count == 0)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"clearing {propertyLabel} on '{entry.Name}.{column.Name}': table has no MSysObjects.LvProp blob"), default, _pageCount);
            }
            bool propertyWasPresent = false;
            if (targetMapIndex >= 0)
            {
                PropertyMap existing = updatedMaps[targetMapIndex];
                List<StoredProperty> kept = [.. existing.Properties.Where(p => !string.Equals(p.Name, propName, StringComparison.Ordinal))];
                if (kept.Count != existing.Properties.Count)
                {
                    propertyWasPresent = true;
                }
                if (kept.Count == 0)
                {
                    updatedMaps.RemoveAt(targetMapIndex);
                }
                else if (kept.Count != existing.Properties.Count)
                {
                    updatedMaps[targetMapIndex] = new PropertyMap(existing.Kind, existing.MapName, kept);
                }
            }
            if (!propertyWasPresent && !names!.Contains(propName, StringComparer.Ordinal))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"clearing {propertyLabel} on '{entry.Name}.{column.Name}': property is absent from MSysObjects.LvProp"), default, _pageCount);
            }
        }
        else
        {
            if (!names!.Contains(propName, StringComparer.Ordinal))
            {
                names.Add(propName);
            }
            if (targetMapIndex >= 0)
            {
                PropertyMap existing = updatedMaps[targetMapIndex];
                List<StoredProperty> props = [.. existing.Properties];
                int existingPropIndex = props.FindIndex(p => string.Equals(p.Name, propName, StringComparison.Ordinal));
                if (existingPropIndex >= 0)
                {
                    props[existingPropIndex] = newProp!;
                }
                else
                {
                    props.Add(newProp!);
                }
                updatedMaps[targetMapIndex] = new PropertyMap(existing.Kind, existing.MapName, props);
            }
            else
            {
                updatedMaps.Add(new PropertyMap(PropertySectionKind.ColumnValues, column.Name, [newProp!]));
            }
        }

        return PublishLvPropUpdate(workspace, entry, names!, [.. updatedMaps], isJet4Mdb, dateUpdateBits, longValueTicks, allowExclusiveExtentReservation);
    }

    private SchemaOutcome? TryLoadEditableTableLvProp(
        CatalogEntry entry,
        out List<string> names,
        out List<PropertyMap> maps,
        PrivateOverlay? overlay = null)
    {
        names = [];
        maps = [];
        if (!TryReadEditableObjectLvProp(
            entry.Root,
            $"table '{entry.Name}'",
            overlay,
            allowChain: false,
            chainRefusalDetail: $"replacing an existing chained MSysObjects.LvProp on table '{entry.Name}' is not recorded (qualified.md r-q37 Open: long-rule-replace-chained-accdb page 48 vs 47)",
            out _,
            out PropertyBlob? existingBlob,
            out _,
            out SchemaRefusal? refusal))
        {
            return new SchemaOutcome(refusal, default, _pageCount);
        }
        if (existingBlob is not null)
        {
            names.AddRange(existingBlob.Names);
            maps.AddRange(existingBlob.Maps);
        }
        return null;
    }

    private SchemaOutcome PublishLvPropUpdate(
        TransactionCoordinator workspace,
        CatalogEntry entry,
        IReadOnlyList<string> names,
        PropertyMap[] finalMaps,
        bool isJet4Mdb,
        ulong dateUpdateBits,
        uint? longValueTicks,
        bool allowExclusiveExtentReservation = false)
    {
        if (FlushPendingDaoDropColumn(workspace, out bool flushedDaoDrop, out CatalogSnapshot activeLvCatalog) is { } lvFlushFail)
        {
            return lvFlushFail;
        }
        if (flushedDaoDrop)
        {
            entry = activeLvCatalog.Entries.FirstOrDefault(e => e.Id == entry.Id) ?? entry;
        }
        IReadOnlyList<uint> sessionReserved = workspace.SessionReservedPages(_cache);
        bool useSessionExtentReservation = (!workspace.IsExclusiveSession(_cache) || allowExclusiveExtentReservation)
            && !workspace.HasGlobalMapActivity(_cache);
        bool allowTwoPageChain = !isJet4Mdb;
        DeferredCatalogCommitKind? allowedPendingKind =
            workspace.TryPeekDeferredCatalogCommit(_cache, out DeferredCatalogCommit? priorDeferred)
            && priorDeferred!.Kind == DeferredCatalogCommitKind.TableDefAppend
                ? DeferredCatalogCommitKind.TableDefAppend
                : null;
        ulong extent = _pageCount;
        AcceptOutcome accepted = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileSetFieldValidationProperty(
                p,
                entry.Root,
                names,
                finalMaps,
                dateUpdateBits,
                sessionReserved,
                useSessionExtentReservation,
                allowTwoPageChain,
                longValueTicks,
                out extent),
            allowPendingDeferredKind: allowedPendingKind);
        return new SchemaOutcome(null, accepted, accepted.Accepted ? extent : _pageCount, PublishedAny: Published(accepted));
    }

    private CompiledChange CompileSetFieldValidationProperty(
        FileParticipant p,
        RowId objectRow,
        IReadOnlyList<string> explicitNames,
        PropertyMap[] propMaps,
        ulong dateUpdateBits,
        IReadOnlyList<uint> sessionReserved,
        bool useSessionExtentReservation,
        bool allowTwoPageChain,
        uint? longValueTicks,
        out ulong extent)
    {
        extent = _pageCount;
        var work = new Work(p);
        var allocator = new PageAllocator(_cache, _d, _pageCount, sessionReserved);
        List<uint> releasedAtClose = [];
        List<uint> reservedExtentPages = [];
        // 65-byte MR2 blobs go to an external SingleRow LVAL page (evidence/r-q42-field-rule-and/rule-and2-ne-accdb,
        // rule-and2-ne-mdb, azl-explicit-false-accdb, azl-explicit-false-mdb); distinct catalog objects share the
        // single free-map MSysObjects.LvProp LVAL page (kept-page proof in evidence/r-q39-querydef-bytes; confirmed for
        // tables by final page counts and byte-identical non-clock pages in evidence/r-q42-field-rule-and/disc-num-forms-accdb,
        // disc-num-forms-mdb, disc-text-forms-accdb, disc-text-forms-mdb, edge-forms-accdb, edge-forms-mdb).
        if (!ApplyObjectProperties(
            work,
            p.Overlay,
            allocator,
            objectRow,
            propMaps,
            dateUpdateBits,
            releasedAtClose,
            explicitNames: explicitNames,
            useSessionExtentReservation: useSessionExtentReservation,
            allowShrinkToInline: true,
            allowTwoPageChain: allowTwoPageChain,
            refuse65ByteBlob: false,
            reservedExtentPages: reservedExtentPages,
            allowSharedLvalPage: true,
            longValueTicks: longValueTicks))
        {
            return work.NotWritten();
        }
        if (allocator.NewlyReservedExtentPages.Count > 0)
        {
            reservedExtentPages.AddRange(allocator.NewlyReservedExtentPages);
            releasedAtClose.AddRange(allocator.NewlyReservedExtentPages);
        }
        extent = PageAllocator.ExtentOf(_cache, Math.Max(_pageCount, allocator.ExtentPages), p.Overlay);
        bool unreservedAlloc = allocator.AllocatedCount > allocator.ConsumedReservedPages.Count;
        return work.Change(
            _cache,
            releasedAtClose,
            hasReservedExtent: reservedExtentPages.Count > 0,
            reservedExtentPages: reservedExtentPages,
            consumedReservedPages: allocator.ConsumedReservedPages,
            allocatedGlobalMapPages: unreservedAlloc ? [.. allocator.AllocatedPages] : null,
            baseExtentPages: unreservedAlloc ? Math.Max(_pageCount, allocator.ExtentPages) : 0);
    }

    /// <summary>
    /// Append, update, or delete a user-defined DAO <c>Property</c> in an <c>MSysObjects.LvProp</c> MR2 blob
    /// (W-05, W-07, W-08 / R-CAT-1, R-DAO-1; <c>evidence/r-q51-codecs-props-compact/prop-db-lifecycle-accdb</c>,
    /// <c>prop-tdf-lifecycle-accdb</c>, <c>prop-fld-lifecycle-accdb</c>, <c>prop-errors-accdb</c>, and Jet 4 MDB twins).
    /// Preserves <c>MSysObjects.DateUpdate</c> unchanged, keeps deleted property names in the MR2 <c>Names</c> dictionary,
    /// removes empty value sections (yielding a Names-only MR2 blob when all properties are deleted), and shares the
    /// <c>MSysObjects.LvProp</c> LVAL page across updates and objects.
    /// </summary>
    public SchemaOutcome MutateUserProperty(
        TransactionCoordinator workspace,
        RowId objectRow,
        string objectLabel,
        PropertySectionKind sectionKind,
        string mapName,
        string propertyName,
        StoredProperty? propertyValue,
        bool isAppend,
        uint? longValueTicks = null)
    {
        if (FileRefusal(allowJet4Mdb: true, out bool isJet4Mdb) is { } file)
        {
            return new SchemaOutcome(file, default, _pageCount);
        }
        bool isExclusiveSession = workspace.IsExclusiveSession(_cache);
        if (workspace.Depth > 1 || (workspace.Depth > 0 && (isJet4Mdb || isExclusiveSession)))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"mutating user property '{propertyName}' on {objectLabel} inside BeginTrans is not recorded (evidence/r-q51-codecs-props-compact/prop-db-lifecycle-accdb, r-q72-q2)"), default, _pageCount);
        }
        if (HasPendingCatalogCloseEdits(workspace))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, $"MutateUserProperty('{propertyName}') while deferred RenameIndex/SetTableAttributes/SetFieldOrdinalPosition Close edits are pending is not recorded"), _pageCount);
        }
        bool flushedDaoDrop = false;
        if (workspace.Depth == 0)
        {
            if (FlushPendingDaoDropColumn(workspace, out flushedDaoDrop, out _) is { } propFlushFail)
            {
                return propFlushFail;
            }
        }
        return WithFlushedDaoDrop(
            MutateUserPropertyCore(workspace, objectRow, objectLabel, sectionKind, mapName, propertyName, propertyValue, isAppend, longValueTicks, isJet4Mdb),
            flushedDaoDrop);
    }

    private SchemaOutcome MutateUserPropertyCore(
        TransactionCoordinator workspace,
        RowId objectRow,
        string objectLabel,
        PropertySectionKind sectionKind,
        string mapName,
        string propertyName,
        StoredProperty? propertyValue,
        bool isAppend,
        uint? longValueTicks,
        bool isJet4Mdb)
    {

        if (!TryReadEditableObjectLvProp(
            objectRow,
            objectLabel,
            EffectiveOverlay(workspace),
            allowChain: !isJet4Mdb,
            chainRefusalDetail: $"mutating user property '{propertyName}' on {objectLabel} with a chained MSysObjects.LvProp in Jet 4 MDB is not recorded (evidence/r-q56-dao-ddl-props/prop-db-chained-lvprop-accdb)",
            out LongValuePlan? oldPlan,
            out PropertyBlob? existingBlob,
            out int? targetObjectId,
            out SchemaRefusal? lvRefusal))
        {
            return new SchemaOutcome(lvRefusal, default, _pageCount);
        }
        LongValueForm? existingForm = oldPlan?.Form;

        List<string> names = existingBlob is null ? [] : [.. existingBlob.Names];
        List<PropertyMap> updatedMaps = existingBlob is null ? [] : [.. existingBlob.Maps];
        int targetMapIndex = -1;
        for (int i = 0; i < updatedMaps.Count; i++)
        {
            PropertyMap m = updatedMaps[i];
            if (m.Kind == sectionKind && string.Equals(m.MapName, mapName, StringComparison.OrdinalIgnoreCase))
            {
                targetMapIndex = i;
                break;
            }
        }

        if (propertyValue is null)
        {
            if (targetMapIndex < 0)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"deleting user property '{propertyName}' on {objectLabel}: target map '{mapName}' is missing from MSysObjects.LvProp"), default, _pageCount);
            }
            PropertyMap existing = updatedMaps[targetMapIndex];
            List<StoredProperty> kept = [.. existing.Properties.Where(p => !string.Equals(p.Name, propertyName, StringComparison.OrdinalIgnoreCase))];
            if (kept.Count == existing.Properties.Count)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"deleting user property '{propertyName}' on {objectLabel}: property is missing from MSysObjects.LvProp"), default, _pageCount);
            }
            if (kept.Count == 0)
            {
                updatedMaps.RemoveAt(targetMapIndex);
            }
            else
            {
                updatedMaps[targetMapIndex] = new PropertyMap(existing.Kind, existing.MapName, kept);
            }
        }
        else if (isAppend)
        {
            if (targetMapIndex >= 0)
            {
                PropertyMap existing = updatedMaps[targetMapIndex];
                if (existing.Properties.Any(p => string.Equals(p.Name, propertyValue.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    return new SchemaOutcome(
                        new SchemaRefusal(3367, null, "Cannot append. An object with that name already exists in the collection."),
                        default,
                        _pageCount);
                }
                if (!names.Contains(propertyValue.Name, StringComparer.Ordinal))
                {
                    names.Add(propertyValue.Name);
                }
                List<StoredProperty> props = [.. existing.Properties, propertyValue];
                updatedMaps[targetMapIndex] = new PropertyMap(existing.Kind, existing.MapName, props);
            }
            else
            {
                if (!names.Contains(propertyValue.Name, StringComparer.Ordinal))
                {
                    names.Add(propertyValue.Name);
                }
                updatedMaps.Add(new PropertyMap(sectionKind, mapName, [propertyValue]));
            }
        }
        else
        {
            if (targetMapIndex < 0)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"updating user property '{propertyName}' on {objectLabel}: target map '{mapName}' is missing from MSysObjects.LvProp"), default, _pageCount);
            }
            PropertyMap existing = updatedMaps[targetMapIndex];
            List<StoredProperty> props = [.. existing.Properties];
            int propIndex = props.FindIndex(p => string.Equals(p.Name, propertyName, StringComparison.OrdinalIgnoreCase));
            if (propIndex < 0)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"updating user property '{propertyName}' on {objectLabel}: property is missing from MSysObjects.LvProp"), default, _pageCount);
            }
            string canonicalName = props[propIndex].Name;
            if (!names.Contains(canonicalName, StringComparer.Ordinal))
            {
                names.Add(canonicalName);
            }
            props[propIndex] = propertyValue with { Name = canonicalName };
            updatedMaps[targetMapIndex] = new PropertyMap(existing.Kind, existing.MapName, props);
        }

        bool hasOldChain = existingForm == LongValueForm.Chain;
        DeferredCatalogCommit? absorbedQueryDeferred = null;
        DeferredCatalogCommitKind? allowedPendingKind = null;
        bool flushedPriorDeferred = false;
        if (workspace.Depth == 0 && workspace.TryPeekDeferredCatalogCommit(_cache, out DeferredCatalogCommit? priorDeferred))
        {
            bool preserveDeferredTableDef = priorDeferred!.Kind == DeferredCatalogCommitKind.TableDefAppend
                && !workspace.IsExclusiveSession(_cache)
                && sectionKind is PropertySectionKind.ColumnValues or PropertySectionKind.ObjectValues
                && isAppend
                && priorDeferred.Edits.Any(e => e.Delta is not NoOpPageDelta);
            bool canAbsorbTableDef = priorDeferred.Kind == DeferredCatalogCommitKind.TableDefAppend
                && !preserveDeferredTableDef
                && sectionKind is PropertySectionKind.ColumnValues or PropertySectionKind.ObjectValues
                && isAppend
                && ((targetObjectId is { } tid
                        && priorDeferred.PendingTableDefPage is { } pendingPage
                        && tid == (int)pendingPage)
                    || ((isJet4Mdb || workspace.IsExclusiveSession(_cache)) && priorDeferred.Edits.All(e => e.Delta is NoOpPageDelta)));
            bool canAbsorbQueryDef = priorDeferred.Kind == DeferredCatalogCommitKind.QueryDef
                && sectionKind == PropertySectionKind.ObjectValues
                && isAppend
                && (!workspace.IsExclusiveSession(_cache) || string.Equals(objectLabel, "Database", StringComparison.Ordinal));
            if (preserveDeferredTableDef)
            {
                // Keep deferred MSysACEs TableDef counts pending across user property writes until Close
                // (evidence/r-q60-ready-gate/dao-props-and-rich-tables-accdb-mdb: page 3 updates at Close).
                allowedPendingKind = DeferredCatalogCommitKind.TableDefAppend;
            }
            else if (canAbsorbTableDef || canAbsorbQueryDef)
            {
                // evidence/r-q57-ready-gate/cat-write-pending-deferred-qd-accdb (e22bb8ff55):
                // Database.Properties.Append after CreateQueryDef composes pending QueryDef deferred commit (+0 extra commits).
                // evidence/r-cat-1/create-accdb-properties runs the same sequence on Database in the exclusive CreateDatabase session.
                // evidence/r-q15-ddl-open/lv-rewrite-byte-n (0x0E02 = 0x03):
                // Field.Properties.Append on the newly appended table's ColumnValues absorbs pending TableDefAppend (+1 total on 0x0E02, +1 at Close = +3).
                // evidence/r-q60-ready-gate/dao-props-and-rich-tables-accdb-mdb:
                // ACCDB TableDef.Properties.Append("Description") and MDB Database.Properties.Append immediately after TableDefs.Append
                // likewise absorb the pending no-op TableDefAppend marker (+1 on 0xE02, +1 extent return at Close).
                absorbedQueryDeferred = priorDeferred;
                allowedPendingKind = priorDeferred.Kind;
            }
            else if (priorDeferred.Kind == DeferredCatalogCommitKind.QueryDef)
            {
                (MutationOpen flushOpen, string? flushDetail) = workspace.FlushDeferredCatalogCommit(_cache);
                if (flushOpen != MutationOpen.None)
                {
                    return new SchemaOutcome(null, new AcceptOutcome(false, null, flushOpen, flushDetail), _pageCount);
                }
                flushedPriorDeferred = true;
            }
        }
        bool isExclusive = workspace.IsExclusiveSession(_cache);
        bool inTxn = workspace.Depth > 0;
        IReadOnlyList<uint> sessionReserved = inTxn ? [] : workspace.SessionReservedPages(_cache);
        IReadOnlyList<uint> priorRetiredChainPages = (hasOldChain && !isExclusive && !workspace.HasPropertyTxnFreedRetiredChain(_cache))
            ? workspace.PendingRetiredChainPages(_cache)
            : [];
        // evidence/r-q56-dao-ddl-props/prop-db-chained-lvprop-accdb (step 5 pg4 -> pg5): when a chained LvProp mutation
        // runs after prior reusable-extent allocations exhaust sessionReserved, ACE reserves the next 32-page block.
        // r-q58-ready-gate/prop-db-excl-singlerow-to-chain-accdb: exclusive ACCDB defers all retired SingleRow/Chain
        // pages until Database.Close() rather than freeing priorRetiredChainPages mid-session.
        bool useSessionExtentReservation = !isExclusive
            && !inTxn
            && (!workspace.HasGlobalMapActivity(_cache)
                || (hasOldChain && workspace.HasReusableExtentSession(_cache) && sessionReserved.Count == 0));
        IReadOnlyCollection<uint>? inTxnFreedPages = inTxn ? workspace.PropertyTxnFreedPages(_cache) : null;
        uint? inTxnAnchorBlockEnd = inTxn ? workspace.PropertyTxnAnchorBlockEnd(_cache) : null;
        ulong extent = _pageCount;
        PropertyMap[] finalMaps = [.. updatedMaps];
        AcceptOutcome accepted = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileMutateUserProperty(
                p,
                objectRow,
                names,
                finalMaps,
                sessionReserved,
                useSessionExtentReservation,
                allowChainedReplacement: !isJet4Mdb,
                allowSingleRowToChain: !isJet4Mdb,
                isExclusiveSession: isExclusive,
                inTxn: inTxn,
                inTxnFreedPages: inTxnFreedPages,
                inTxnAnchorBlockEnd: inTxnAnchorBlockEnd,
                priorRetiredChainPages,
                longValueTicks,
                absorbedQueryDeferred,
                out extent),
            allowPendingDeferredKind: allowedPendingKind,
            allowDepth1ExtentInRollback: inTxn);
        bool published = Published(accepted);
        if (published && !inTxn && absorbedQueryDeferred is not null)
        {
            workspace.ClearDeferredCatalogCommit(_cache);
        }
        return new SchemaOutcome(null, accepted, accepted.Accepted ? extent : _pageCount, PublishedAny: published || flushedPriorDeferred);
    }

    private CompiledChange CompileMutateUserProperty(
        FileParticipant p,
        RowId objectRow,
        IReadOnlyList<string> explicitNames,
        PropertyMap[] propMaps,
        IReadOnlyList<uint> sessionReserved,
        bool useSessionExtentReservation,
        bool allowChainedReplacement,
        bool allowSingleRowToChain,
        bool isExclusiveSession,
        bool inTxn,
        IReadOnlyCollection<uint>? inTxnFreedPages,
        uint? inTxnAnchorBlockEnd,
        IReadOnlyList<uint> priorRetiredChainPages,
        uint? longValueTicks,
        DeferredCatalogCommit? priorQueryDeferred,
        out ulong extent)
    {
        extent = _pageCount;
        var work = new Work(p);
        if (priorQueryDeferred is not null)
        {
            foreach (PageEdit edit in priorQueryDeferred.Edits)
            {
                if (!work.Apply(edit))
                {
                    return work.NotWritten();
                }
            }
        }
        var allocator = new PageAllocator(_cache, _d, _pageCount, sessionReserved, allowInteriorReserved: !isExclusiveSession, skipFreePages: inTxnFreedPages);
        if (inTxn && (!allocator.TryCheckGlobalFreeInline(p.Overlay, out bool isInlineGlobalMap, out string? gmFail) || !isInlineGlobalMap))
        {
            return NotWritten(gmFail ?? "MutateUserProperty inside BeginTrans on non-inline GlobalMap (0x05) is not recorded (r-q72-q2)");
        }
        List<uint> releasedAtClose = [];
        List<uint> reservedExtentPages = [];
        List<uint>? retiredChainPages = (isExclusiveSession || inTxn) ? null : [];
        uint txnFreeBefore = 0;
        byte[] txnMapBefore = [];
        bool captureForTxnSpill = inTxn && inTxnAnchorBlockEnd is not null && sessionReserved.Count == 0;
        if (captureForTxnSpill && !allocator.TryCaptureGlobalFreeMap(p.Overlay, out txnFreeBefore, out txnMapBefore, out string? txnCapFail, allowFreeInsideExtent: !isExclusiveSession))
        {
            return NotWritten(txnCapFail);
        }
        if (!ApplyObjectProperties(
            work,
            p.Overlay,
            allocator,
            objectRow,
            propMaps,
            dateUpdateBits: 0,
            releasedAtClose,
            explicitNames: explicitNames,
            useSessionExtentReservation: useSessionExtentReservation,
            allowShrinkToInline: true,
            allowTwoPageChain: false,
            refuse65ByteBlob: false,
            reservedExtentPages: reservedExtentPages,
            longValueTicks: longValueTicks,
            allowSharedLvalPage: true,
            deferExtentReservation: false,
            updateDateUpdate: false,
            allowMultiPageChain: allowChainedReplacement,
            allowSingleRowToChain: allowSingleRowToChain,
            allowInteriorReservedPages: !isExclusiveSession,
            retiredChainPages: retiredChainPages,
            isExclusiveSession: isExclusiveSession,
            allowFreeInsideExtent: !isExclusiveSession))
        {
            return work.NotWritten();
        }
        if (inTxn && sessionReserved.Count == 0 && inTxnAnchorBlockEnd is null && allocator.AllocatedPages.Any(ap => ap >= _pageCount))
        {
            work.Fail("MutateUserProperty inside BeginTrans spilling past file extent without an interior anchor block is not recorded (r-q72-q2)");
            return work.NotWritten();
        }
        if (captureForTxnSpill && allocator.AllocatedPages.Any(ap => ap >= _pageCount))
        {
            List<PageEdit> txnReserveEdits = [];
            List<uint> txnReserved = [];
            if (!allocator.TryReserveExtent(
                txnFreeBefore,
                txnMapBefore,
                txnReserveEdits,
                txnReserved,
                out string? txnResFail,
                allowCrossByteWithinBlock: true,
                maxBlockEnd: inTxnAnchorBlockEnd))
            {
                work.Fail(txnResFail!);
                return work.NotWritten();
            }
            foreach (PageEdit edit in txnReserveEdits)
            {
                if (!work.Apply(edit))
                {
                    return work.NotWritten();
                }
            }
            reservedExtentPages.AddRange(txnReserved);
            releasedAtClose.AddRange(txnReserved);
        }
        if (priorRetiredChainPages.Count > 0)
        {
            for (int ri = 0; ri < priorRetiredChainPages.Count; ri++)
            {
                if (allocator.Free(p.Overlay, priorRetiredChainPages[ri], out string? freeFailure) is not { } freeEdit)
                {
                    work.Fail(freeFailure!);
                    return work.NotWritten();
                }
                if (!work.Apply(freeEdit))
                {
                    return work.NotWritten();
                }
            }
        }
        if (allocator.NewlyReservedExtentPages.Count > 0)
        {
            foreach (uint pRes in allocator.NewlyReservedExtentPages)
            {
                if (!reservedExtentPages.Contains(pRes))
                {
                    reservedExtentPages.Add(pRes);
                }
                if (!releasedAtClose.Contains(pRes))
                {
                    releasedAtClose.Add(pRes);
                }
            }
        }
        extent = PageAllocator.ExtentOf(_cache, Math.Max(_pageCount, allocator.ExtentPages), p.Overlay);
        bool unreservedAlloc = allocator.AllocatedCount > allocator.ConsumedReservedPages.Count;
        return work.Change(
            _cache,
            releasedAtClose,
            hasReservedExtent: reservedExtentPages.Count > 0,
            reservedExtentPages: reservedExtentPages,
            consumedReservedPages: allocator.ConsumedReservedPages,
            allocatedGlobalMapPages: inTxn && unreservedAlloc ? [.. allocator.AllocatedPages] : null,
            baseExtentPages: inTxn && unreservedAlloc ? Math.Max(_pageCount, allocator.ExtentPages) : 0,
            releasedFromPendingClose: priorRetiredChainPages,
            replacesPendingRetiredChain: (retiredChainPages is { Count: > 0 }) || priorRetiredChainPages.Count > 0,
            nextPendingRetiredChainPages: retiredChainPages);
    }

    /// <summary>
    /// Create a saved QueryDef through <paramref name="workspace"/>'s coordinator (W-07/saved-definition;
    /// qualified.md R-CAT-1 CAT-Q r-q39; evidence/r-q39-querydef-bytes):
    /// <list type="bullet">
    /// <item>Validates ACCDB or Jet 4 MDB, depth 0 (outside BeginTrans), object name (3125), and uniqueness across
    /// TablesContainer (3012).</item>
    /// <item>Assigns the lowest free negative Int32 Id starting at <see cref="int.MinValue"/> (<c>0x80000000</c>).</item>
    /// <item>Inserts the <c>MSysObjects</c> row (Type 5, Flags 0, 56-byte inline <c>LvProp</c> with <c>ODBCTimeout=60</c>),
    /// its two <c>MSysACEs</c> rows, and all <c>MSysQueries</c> rows in encounter order, then spills <c>LvProp</c> to
    /// the 90-byte LVAL (<c>ODBCTimeout=60, MaxRecords=0</c>, shrinking the <c>MSysObjects</c> row in place and leaving
    /// the 56-byte vacated copy).</item>
    /// <item>Union queries flush <c>MSysQueries</c> TableDef counts and <c>MSysObjects.Flags = 0x80</c> immediately
    /// (+5 commits on page 0; +1 at Close). All other families emit +4 commits immediately and queue the 5th commit
    /// (<c>MSysQueries</c> TableDef counts and non-select <c>MSysObjects.Flags</c>) via
    /// <see cref="TransactionCoordinator.SetDeferredCatalogCommit"/> to flush at the next <c>CreateQueryDef</c> or
    /// <c>Database.Close</c> (+2 at Close).</item>
    /// </list>
    /// </summary>
    public SchemaOutcome CreateQueryDef(
        TransactionCoordinator workspace,
        CreateQueryDefRequest request,
        ulong dateCreateBits,
        ulong dateUpdateBits,
        out int createdObjectId,
        ulong? initialDateUpdateBits = null)
    {
        createdObjectId = 0;
        if (FileRefusal(allowJet4Mdb: true, out bool isJet4Mdb) is { } fileRefusal)
        {
            return new SchemaOutcome(fileRefusal, default, _pageCount);
        }
        if (workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "DAO CreateQueryDef inside BeginTrans is not recorded (qualified.md R-CAT-1 CAT-Q r-q39)"), default, _pageCount);
        }
        if (HasPendingCatalogCloseEdits(workspace))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "CreateQueryDef while deferred RenameIndex/SetTableAttributes/SetFieldOrdinalPosition Close edits are pending is not recorded"), _pageCount);
        }
        if (!IsValidName(request.Name))
        {
            return new SchemaOutcome(new SchemaRefusal(3125, null), default, _pageCount);
        }
        if (request.Name.Length > 64)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "DAO CreateQueryDef with a name longer than 64 characters is not recorded (r-dao-1-err-1/err-invalid-names only records TableDef)"), default, _pageCount);
        }
        if (_catalog.Entries.Any(e => e.ParentId == _catalog.TablesContainer && TablesContainerNamesEqual(e.Name, request.Name)))
        {
            return new SchemaOutcome(
                request.IsAdoDdl
                    ? new SchemaRefusal(null, $"ADO CREATE VIEW/PROCEDURE duplicate object '{request.Name}' error code is not recorded (evidence/r-q50-jk44-ddl-vis/ddl-view-create-drop-accdb, ddl-proc-create-exec-drop-accdb)")
                    : new SchemaRefusal(3012, null),
                default,
                _pageCount);
        }
        if (request.Rows.Count == 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "CreateQueryDef with zero MSysQueries rows is not recorded"), default, _pageCount);
        }
        if (SystemTable("MSysACEs", out string? acesFailure) is not { } aces)
        {
            return new SchemaOutcome(new SchemaRefusal(null, acesFailure), default, _pageCount);
        }
        if (SystemTable(_d.Catalog.QueryTableName, out string? queriesFailure) is not { } queries)
        {
            return new SchemaOutcome(new SchemaRefusal(null, queriesFailure), default, _pageCount);
        }

        TryBuildMvfHelperQuery(request, out MvfHelperQueryPlan? mvfHelper, out SchemaRefusal? mvfRefusal);
        if (mvfRefusal is not null)
        {
            return new SchemaOutcome(mvfRefusal, default, _pageCount);
        }

        HashSet<int> usedIds = [.. _catalog.Entries.Select(e => e.Id)];
        int queryId = int.MinValue;
        while (usedIds.Contains(queryId))
        {
            if (queryId == -1)
            {
                return new SchemaOutcome(new SchemaRefusal(null, "no negative Int32 MSysObjects.Id remains available for a new query"), default, _pageCount);
            }
            queryId++;
        }
        int helperId = 0;
        if (mvfHelper is not null)
        {
            if (queryId == -1)
            {
                return new SchemaOutcome(new SchemaRefusal(null, "no negative Int32 MSysObjects.Id remains available for an MVF helper query"), default, _pageCount);
            }
            usedIds.Add(queryId);
            helperId = queryId + 1;
            while (usedIds.Contains(helperId))
            {
                if (helperId == -1)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, "no negative Int32 MSysObjects.Id remains available for an MVF helper query"), default, _pageCount);
                }
                helperId++;
            }
        }

        bool isAdoDdl = request.IsAdoDdl;
        bool isUnion = request.Family == QueryFamily.Union;
        if (!isUnion && !isAdoDdl && workspace.HasDeferredDeleteCounts(_cache))
        {
            return new SchemaOutcome(
                null,
                new AcceptOutcome(
                    false,
                    null,
                    MutationOpen.Publication,
                    "DAO CreateQueryDef while an open Recordset holds deferred Delete TableDef counts awaiting rs.Close is not recorded (qualified.md R-CAT-1 CAT-Q r-q39; evidence/r-q17-growth/retire-rs-delete-au1)"),
                _pageCount);
        }
        IReadOnlyList<uint> sessionReserved = workspace.SessionReservedPages(_cache);
        bool useSessionExtentReservation = !workspace.HasGlobalMapAllocationOrReservation(_cache);
        DeferredCatalogCommit? priorQueryDeferred = null;
        if (!isAdoDdl
            && workspace.TryPeekDeferredCatalogCommit(_cache, out DeferredCatalogCommit? priorDeferred)
            && (priorDeferred!.Kind == DeferredCatalogCommitKind.QueryDef
                || (priorDeferred.Kind == DeferredCatalogCommitKind.TableDefAppend
                    && !isUnion
                    && !isJet4Mdb
                    && !workspace.IsExclusiveSession(_cache))))
        {
            // evidence/r-q57-ready-gate/cat-write-pending-deferred-qd-accdb (e22bb8ff55, after-create-qd3):
            // CreateQueryDef absorbs prior QueryDef (ACCDB/MDB) or pending shared ACCDB TableDefAppend in Commit 1.
            priorQueryDeferred = priorDeferred;
        }

        TableDefinition objects = _catalog.ObjectTable;
        int flagsFixedOffset = objects.Columns[Ordinal(objects, "Flags")].FixedOffset;
        ulong extent = _pageCount;
        RowId objectRow = default;
        AcceptOutcome accepted = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileCreateQueryDef(
                p,
                request,
                queryId,
                mvfHelper,
                helperId,
                aces,
                queries,
                flagsFixedOffset,
                dateCreateBits,
                initialDateUpdateBits ?? dateCreateBits,
                dateUpdateBits,
                isUnion,
                sessionReserved,
                useSessionExtentReservation,
                priorQueryDeferred,
                out objectRow,
                out extent),
            allowPendingDeferredKind: priorQueryDeferred?.Kind);
        if (!accepted.Accepted)
        {
            return new SchemaOutcome(null, accepted, _pageCount);
        }
        if (!Published(accepted))
        {
            return new SchemaOutcome(null, accepted, extent, PublishedAny: false);
        }

        createdObjectId = queryId;
        if (priorQueryDeferred is not null)
        {
            workspace.ClearDeferredCatalogCommit(_cache);
        }

        if (isAdoDdl)
        {
            // r-q50-jk44-ddl-vis/ddl-view-create-drop-*, ddl-proc-create-exec-drop-*:
            // ADO CREATE VIEW / CREATE PROCEDURE publishes in a single commit (+1 on 0xE02, no LvProp, no deferred commit).
            return new SchemaOutcome(null, accepted, extent, PublishedAny: true);
        }

        int extraCommits = isUnion ? 4 : 3;
        for (int c = 0; c < extraCommits; c++)
        {
            (MutationOpen counterOpen, string? counterDetail) = workspace.PublishCounterCommit(_cache);
            if (counterOpen != MutationOpen.None)
            {
                return new SchemaOutcome(
                    null,
                    accepted with
                    {
                        Open = counterOpen,
                        Detail = $"DAO CreateQueryDef of {request.Name}: commit {c + 2} of {extraCommits + 1} failed after query rows were published: {counterDetail}",
                    },
                    Math.Max(extent, _cache.KnownExtentPages),
                    PublishedAny: true);
            }
        }

        if (!isUnion)
        {
            int totalQueryRows = (mvfHelper?.ParentRowsWithLink.Count ?? request.Rows.Count) + (mvfHelper?.HelperRows.Count ?? 0);
            int[] queryIndexIncrements = queries.PhysicalIndexes.Count > 0
                ? [.. Enumerable.Repeat(queries.PhysicalIndexes[0].Number, totalQueryRows)]
                : [];
            List<PageEdit> deferredEdits =
            [
                new PageEdit(queries.FirstPage, new TableDefUniqueCountsDelta(queryIndexIncrements, _d, rowCountDelta: totalQueryRows), PageRole.Catalog),
            ];
            List<LockResource> deferredFootprint =
            [
                new LockResource(queries.FirstPage, LockPurpose.TableDef),
            ];
            if (request.Family != QueryFamily.Select)
            {
                deferredEdits.Add(new PageEdit(objectRow.Page, new ObjectFlagsDelta(objectRow.Row, flagsFixedOffset, (int)request.Family, _d), PageRole.Data));
                deferredFootprint.Add(new LockResource(objectRow.Page, LockPurpose.DataPage));
            }
            workspace.SetDeferredCatalogCommit(
                _cache,
                new DeferredCatalogCommit(deferredEdits, deferredFootprint, queryId, (int)request.Family));
        }

        return new SchemaOutcome(null, accepted, extent, PublishedAny: true);
    }

    /// <summary>
    /// DAO <c>QueryDef.SQL</c> put on a saved query (W-07/saved-definition, stretch 2; qualified.md
    /// <c>R-CAT-1 CAT-Q r-q39</c>; <c>evidence/r-q39-querydef-bytes/sql-put-accdb</c>, <c>sql-put-mdb</c>,
    /// <c>sql-put-type-change-accdb</c>): keeps the query's <c>Attribute 0x00</c> and <c>0xFF</c> rows in place,
    /// deletes its old clause rows in <c>ObjectIdAttribute</c> index order, appends the new clause rows, updates
    /// <c>MSysObjects.DateUpdate</c> immediately (+1 on page 0), and queues the deferred Close commit (+1 on page 0)
    /// updating <c>MSysQueries</c> TableDef <c>RowCount</c>/<c>UniqueEntryCount</c> and (on a family change)
    /// <c>MSysObjects.Flags</c>.
    /// </summary>
    public SchemaOutcome UpdateQueryDefSql(
        TransactionCoordinator workspace,
        UpdateQueryDefSqlRequest request,
        ulong dateUpdateBits)
    {
        if (FileRefusal(allowJet4Mdb: true) is { } fileRefusal)
        {
            return new SchemaOutcome(fileRefusal, default, _pageCount);
        }
        if (workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "DAO QueryDef.SQL put inside BeginTrans is not recorded (qualified.md R-CAT-1 CAT-Q r-q39)"), default, _pageCount);
        }
        if (HasPendingCatalogCloseEdits(workspace))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "UpdateQueryDefSql while deferred RenameIndex/SetTableAttributes/SetFieldOrdinalPosition Close edits are pending is not recorded"), _pageCount);
        }
        if (FindQuery(request.Name) is not { } entry)
        {
            return new SchemaOutcome(new SchemaRefusal(3265, null), default, _pageCount);
        }
        workspace.TryPeekDeferredCatalogCommit(_cache, out DeferredCatalogCommit? priorDeferred);
        DeferredCatalogCommit? priorQueryDeferred = priorDeferred is { Kind: DeferredCatalogCommitKind.QueryDef } ? priorDeferred : null;
        int currentFlags = priorQueryDeferred is { PendingQueryObjectId: int pid, PendingQueryFlags: int pf } && pid == entry.Id
            ? pf
            : entry.Flags;
        int existingFamilyFlags = currentFlags & 0xF0;
        if (existingFamilyFlags == (int)QueryFamily.PassThrough || request.Family == QueryFamily.PassThrough)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "DAO QueryDef.SQL put to or from a pass-through query is not recorded (qualified.md R-CAT-1 CAT-Q r-q39)"), default, _pageCount);
        }
        bool toUnion = request.Family == QueryFamily.Union;
        if (request.Rows.Count < 3
            || request.Rows[0].Attribute != QueryAttributes.Start
            || request.Rows[1].Attribute != QueryAttributes.End)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "DAO QueryDef.SQL put expects Start (0x00), End (0xFF), and at least one clause row"), default, _pageCount);
        }
        if (HasComplexJoinInRows(request.Rows))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "NotModelled.QueryDefMvfJoin: DAO QueryDef.SQL put to an MVF JOIN is not recorded in evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb"), default, _pageCount);
        }
        for (int i = 2; i < request.Rows.Count; i++)
        {
            if (request.Rows[i].Expression is { } expr && expr.Length * 2 > LongValuePlan.InlinePayloadMax)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"DAO QueryDef.SQL put with an external LVAL Expression ({expr.Length} UTF-16 units) is not recorded (qualified.md R-CAT-1 CAT-Q r-q39 Open: a SQL put between inline and LVAL Expression)"), default, _pageCount);
            }
        }
        if (SystemTable(_d.Catalog.QueryTableName, out string? queriesFailure) is not { } queries)
        {
            return new SchemaOutcome(new SchemaRefusal(null, queriesFailure), default, _pageCount);
        }
        if (!toUnion && workspace.HasDeferredDeleteCounts(_cache))
        {
            return new SchemaOutcome(
                null,
                new AcceptOutcome(
                    false,
                    null,
                    MutationOpen.Publication,
                    "DAO QueryDef.SQL put while an open Recordset holds deferred Delete TableDef counts awaiting rs.Close is not recorded (qualified.md R-CAT-1 CAT-Q r-q39; evidence/r-q17-growth/retire-rs-delete-au1)"),
                _pageCount);
        }

        TableDefinition objects = _catalog.ObjectTable;
        int flagsFixedOffset = objects.Columns[Ordinal(objects, "Flags")].FixedOffset;
        int newFlags = (currentFlags & ~0xF0) | ((int)request.Family & 0xF0);
        int deletedClauseCount = 0;
        int insertedClauseCount = request.Rows.Count - 2;
        ulong extent = _pageCount;
        AcceptOutcome accepted = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileUpdateQueryDefSql(p, entry, request, queries, dateUpdateBits, priorQueryDeferred, flagsFixedOffset, currentFlags, newFlags, toUnion, out deletedClauseCount, out extent),
            allowPendingDeferredKind: DeferredCatalogCommitKind.QueryDef);
        if (!accepted.Accepted)
        {
            return new SchemaOutcome(null, accepted, _pageCount);
        }
        if (!Published(accepted))
        {
            return new SchemaOutcome(null, accepted, extent, PublishedAny: false);
        }

        if (priorQueryDeferred is not null)
        {
            workspace.ClearDeferredCatalogCommit(_cache);
        }

        if (toUnion)
        {
            // r-q62-ready-gate/querydef-union-sql-rewrite-and-orderby-accdb (083e1da065.a1):
            // rewriting to UNION commits MSysQueries TDEF counts + MSysObjects.Flags=0x80 immediately in Commit 1
            // and steps page-0 0xE02 +2 total via PublishCounterCommit (leaving no DeferredCatalogCommit).
            (MutationOpen counterOpen, string? counterDetail) = workspace.PublishCounterCommit(_cache);
            if (counterOpen != MutationOpen.None)
            {
                return new SchemaOutcome(
                    null,
                    accepted with
                    {
                        Open = counterOpen,
                        Detail = $"DAO QueryDef.SQL put to UNION on '{request.Name}': Commit 2 failed after Commit 1 was published: {counterDetail}",
                    },
                    Math.Max(extent, _cache.KnownExtentPages),
                    PublishedAny: true);
            }
            return new SchemaOutcome(null, accepted, extent, PublishedAny: true);
        }

        int netRowDelta = insertedClauseCount - deletedClauseCount;
        int[] queryIndexIncrements = queries.PhysicalIndexes.Count > 0
            ? [.. Enumerable.Repeat(queries.PhysicalIndexes[0].Number, insertedClauseCount)]
            : [];
        List<PageEdit> deferredEdits =
        [
            new PageEdit(queries.FirstPage, new TableDefUniqueCountsDelta(queryIndexIncrements, _d, rowCountDelta: netRowDelta), PageRole.Catalog),
        ];
        List<LockResource> deferredFootprint =
        [
            new LockResource(queries.FirstPage, LockPurpose.TableDef),
        ];
        if (newFlags != currentFlags)
        {
            deferredEdits.Add(new PageEdit(entry.Root.Page, new ObjectFlagsDelta(entry.Root.Row, flagsFixedOffset, newFlags, _d), PageRole.Data));
            deferredFootprint.Add(new LockResource(entry.Root.Page, LockPurpose.DataPage));
        }
        workspace.SetDeferredCatalogCommit(
            _cache,
            new DeferredCatalogCommit(deferredEdits, deferredFootprint, entry.Id, newFlags));

        return new SchemaOutcome(null, accepted, extent, PublishedAny: true);
    }

    /// <summary>
    /// DAO <c>QueryDefs.Delete(name)</c> on a saved query (W-07/saved-definition, stretch 2; qualified.md
    /// <c>R-CAT-1 CAT-Q r-q39</c>; <c>evidence/r-q39-querydef-bytes/delete-querydef-accdb</c>, <c>delete-querydef-mdb</c>,
    /// <c>delete-then-create-accdb</c>): deletes the query's <c>MSysObjects</c> row (releasing its emptied single-page
    /// <c>LvProp</c> LVAL page as kind <c>0x09</c>, clearing its page-6 owned/free bits immediately, and queueing its
    /// page-1 bit for Close), its <c>MSysACEs</c> rows, and all of its <c>MSysQueries</c> rows in
    /// <c>ObjectIdAttribute</c> index order (keeping the emptied <c>MSysQueries</c> data page owned as kind <c>0x01</c>).
    /// </summary>
    public SchemaOutcome DeleteQueryDef(TransactionCoordinator workspace, string name, out int deletedObjectId, bool isAdoDdl = false)
    {
        deletedObjectId = 0;
        if (FileRefusal(allowJet4Mdb: true) is { } fileRefusal)
        {
            return new SchemaOutcome(fileRefusal, default, _pageCount);
        }
        if (workspace.Depth > 1 || (isAdoDdl && workspace.Depth > 0))
        {
            return new SchemaOutcome(
                new SchemaRefusal(
                    null,
                    isAdoDdl
                        ? "ADO DROP VIEW/PROCEDURE inside BeginTrans is not recorded"
                        : "DAO QueryDefs.Delete inside nested BeginTrans (Depth > 1) is not recorded (r-q60-ready-gate/querydef-delete-shared-lvprop-accdb)"),
                default,
                _pageCount);
        }
        if (HasPendingCatalogCloseEdits(workspace))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "DeleteQueryDef while deferred RenameIndex/SetTableAttributes/SetFieldOrdinalPosition Close edits are pending is not recorded"), _pageCount);
        }
        if (FindQuery(name) is not { } entry)
        {
            return new SchemaOutcome(
                isAdoDdl
                    ? new SchemaRefusal(null, $"ADO DROP VIEW/PROCEDURE missing object '{name}' error code is not recorded (evidence/r-q50-jk44-ddl-vis/ddl-view-create-drop-accdb, ddl-proc-create-exec-drop-accdb)")
                    : new SchemaRefusal(3265, null),
                default,
                _pageCount);
        }
        if (SystemTable("MSysACEs", out string? acesFailure) is not { } aces)
        {
            return new SchemaOutcome(new SchemaRefusal(null, acesFailure), default, _pageCount);
        }
        if (SystemTable(_d.Catalog.QueryTableName, out string? queriesFailure) is not { } queries)
        {
            return new SchemaOutcome(new SchemaRefusal(null, queriesFailure), default, _pageCount);
        }

        workspace.TryPeekDeferredCatalogCommit(_cache, out DeferredCatalogCommit? priorDeferred);
        DeferredCatalogCommit? priorQueryDeferred = workspace.Depth == 0 && priorDeferred is { Kind: DeferredCatalogCommitKind.QueryDef } ? priorDeferred : null;
        bool freedChainExpression = false;
        AcceptOutcome accepted = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileDeleteQueryDef(p, entry, aces, queries, priorQueryDeferred, out freedChainExpression, isAdoDdl),
            allowPendingDeferredKind: workspace.Depth == 0 ? DeferredCatalogCommitKind.QueryDef : null);
        if (!accepted.Accepted)
        {
            return new SchemaOutcome(null, accepted, _pageCount);
        }
        bool published = Published(accepted);
        if (accepted.Accepted)
        {
            deletedObjectId = entry.Id;
        }
        if (published && workspace.Depth == 0)
        {
            if (priorQueryDeferred is not null)
            {
                workspace.ClearDeferredCatalogCommit(_cache);
            }
            if (freedChainExpression && !isAdoDdl && workspace.Depth == 0)
            {
                // evidence/r-q60-ready-gate/querydef-delete-shared-lvprop-accdb (after-del-qexpr-open, pg8):
                // deleting a QueryDef whose MSysQueries.Expression is a chained LVAL frees its chain pages
                // immediately on page 1 and steps page-0 0xE02 +2 total.
                (MutationOpen ccOpen, string? ccDetail) = workspace.PublishCounterCommit(_cache);
                if (ccOpen != MutationOpen.None)
                {
                    return new SchemaOutcome(null, accepted with { Open = ccOpen, Detail = ccDetail }, _pageCount, PublishedAny: true);
                }
            }
            if (isAdoDdl)
            {
                // evidence/r-q50-jk44-ddl-vis/ddl-view-create-drop-accdb, ddl-view-create-drop-mdb (step 110 after-drop-close):
                // ADO DROP VIEW / DROP PROCEDURE steps page-0 0xE02 +1 at Connection.Close even when page 1 does not change.
                workspace.MarkCloseCommitRequired(_cache);
            }
        }
        return new SchemaOutcome(null, accepted, _pageCount, PublishedAny: published);
    }

    private CatalogEntry? FindQuery(string name) =>
        _catalog.Entries.FirstOrDefault(e => e.Type == QueryObjectType && !QueryCatalog.IsInternalMvfHelper(e) && e.ParentId == _catalog.TablesContainer && TablesContainerNamesEqual(e.Name, name));

    private CompiledChange CompileUpdateQueryDefSql(
        FileParticipant p,
        CatalogEntry entry,
        UpdateQueryDefSqlRequest request,
        TableDefinition queries,
        ulong dateUpdateBits,
        DeferredCatalogCommit? priorDeferred,
        int flagsFixedOffset,
        int currentFlags,
        int newFlags,
        bool toUnion,
        out int deletedClauseCount,
        out ulong extent)
    {
        deletedClauseCount = 0;
        extent = _pageCount;
        var work = new Work(p);
        var source = new PageSource(_cache, p.Overlay);

        if (priorDeferred is not null)
        {
            foreach (PageEdit edit in priorDeferred.Edits)
            {
                if (!work.Apply(edit))
                {
                    return work.NotWritten();
                }
            }
        }

        using (RowView? objResolved = RowResolver.Resolve(source, _d, entry.Root, out TraversalFailure? objFailure))
        {
            if (objResolved is not { } objRow)
            {
                return NotWritten($"query '{entry.Name}' MSysObjects row {entry.Root} cannot be read: {objFailure?.Predicate ?? "deleted"}");
            }
            if (objRow.Data != objRow.Root)
            {
                return NotWritten($"query '{entry.Name}' MSysObjects row {entry.Root} is an overflow row: updating it is not recorded");
            }
        }

        if (!ReadQueryRowsInIndexOrder(source, queries, entry.Id, out List<ExistingQueryRow> existingRows, out string? readFailure))
        {
            return NotWritten(readFailure!);
        }
        int startCount = 0;
        int endCount = 0;
        List<ExistingQueryRow> clauseRows = [];
        foreach (ExistingQueryRow qr in existingRows)
        {
            if (qr.IsOverflow)
            {
                return NotWritten($"query '{entry.Name}' MSysQueries row {qr.Root} is an overflow row: updating it is not recorded");
            }
            if (qr.Attribute == QueryAttributes.Start)
            {
                startCount++;
                continue;
            }
            if (qr.Attribute == QueryAttributes.End)
            {
                endCount++;
                continue;
            }
            if (qr.Attribute == QueryAttributes.MvfHelperLink)
            {
                return NotWritten($"query '{entry.Name}' has an internal MVF helper query (Attribute 0x0C): updating its SQL is not recorded");
            }
            if (qr.HasExternalExpression)
            {
                return NotWritten($"query '{entry.Name}' holds an external LVAL Expression on row {qr.Root}: replacing it is not recorded (qualified.md R-CAT-1 CAT-Q r-q39 Open: a SQL put between inline and LVAL Expression)");
            }
            clauseRows.Add(qr);
        }
        if (startCount != 1 || endCount != 1)
        {
            return NotWritten($"query '{entry.Name}' has {startCount} Start (0x00) and {endCount} End (0xFF) rows in MSysQueries: expected exactly 1 of each (r-q39)");
        }

        if (!work.SetDateUpdate(this, entry, dateUpdateBits, extent: _pageCount))
        {
            return work.NotWritten();
        }
        if (toUnion && newFlags != currentFlags)
        {
            if (!work.Apply(new PageEdit(entry.Root.Page, new ObjectFlagsDelta(entry.Root.Row, flagsFixedOffset, newFlags, _d), PageRole.Data)))
            {
                return work.NotWritten();
            }
        }

        List<uint> releasedAtClose = [];
        foreach (ExistingQueryRow oldClause in clauseRows)
        {
            if (!work.Delete(this, queries, oldClause.Root, extent: _pageCount, deferTableDefCounts: !toUnion, catalogDelete: true, releasedAtClose: releasedAtClose))
            {
                return work.NotWritten();
            }
        }
        if (releasedAtClose.Count > 0)
        {
            return NotWritten($"DAO QueryDef.SQL put on '{entry.Name}' retired {releasedAtClose.Count} MSysQueries page(s): retiring an emptied MSysQueries page on SQL put is not recorded (qualified.md R-CAT-1 CAT-Q r-q39 Open)");
        }
        deletedClauseCount = clauseRows.Count;

        var allocator = new PageAllocator(_cache, _d, _pageCount);
        for (int i = 2; i < request.Rows.Count; i++)
        {
            NativeValue[] qRow = BuildQueryRowValues(queries, entry.Id, request.Rows[i]);
            if (!work.Insert(this, queries, qRow, out _, extent: allocator.ExtentPages, externalAllocator: allocator, deferTableDefCountUpdate: !toUnion))
            {
                return work.NotWritten();
            }
        }
        if (allocator.AllocatedCount > 0)
        {
            return NotWritten($"DAO QueryDef.SQL put on '{entry.Name}' required allocating {allocator.AllocatedCount} page(s): page splits and LVAL Expression allocation on SQL put are not recorded (qualified.md R-CAT-1 CAT-Q r-q39 Open)");
        }

        extent = PageAllocator.ExtentOf(_cache, Math.Max(_pageCount, allocator.ExtentPages), p.Overlay);
        return work.Change(_cache);
    }

    private CompiledChange CompileDeleteQueryDef(
        FileParticipant p,
        CatalogEntry entry,
        TableDefinition aces,
        TableDefinition queries,
        DeferredCatalogCommit? priorDeferred,
        out bool freedChainExpression,
        bool isAdoDdl = false)
    {
        freedChainExpression = false;
        var work = new Work(p);
        var source = new PageSource(_cache, p.Overlay);
        TableDefinition objects = _catalog.ObjectTable;
        ColumnDescriptor lvPropCol = objects.Columns[Ordinal(objects, "LvProp")];

        using (RowView? objResolved = RowResolver.Resolve(source, _d, entry.Root, out TraversalFailure? objFailure))
        {
            if (objResolved is not { } objRow)
            {
                return NotWritten($"query '{entry.Name}' MSysObjects row {entry.Root} cannot be read: {objFailure?.Predicate ?? "deleted"}");
            }
            if (objRow.Data != objRow.Root)
            {
                return NotWritten($"query '{entry.Name}' MSysObjects row {entry.Root} is an overflow row: deleting it is not recorded");
            }
            if (!RowEnvelope.TryOpen(objRow.Body, _d, out RowEnvelope env, out string? envFail))
            {
                return NotWritten($"query '{entry.Name}' MSysObjects row {entry.Root}: {envFail}");
            }
            int knownFixedEnd = objects.KnownFixedEnd(env.ColumnCount, _d);
            if (isAdoDdl)
            {
                ColumnDescriptor lvExtraCol = objects.Columns[Ordinal(objects, "LvExtra")];
                FieldRead lvExtraRead = env.ReadField(lvExtraCol, knownFixedEnd);
                if (lvExtraRead.Outcome != FieldOutcome.Null)
                {
                    return NotWritten($"query '{entry.Name}' has non-Null MSysObjects.LvExtra ({lvExtraRead.Outcome}): deleting an ADO view/procedure with compiled LvExtra LVAL bytes is not recorded");
                }
            }
            FieldRead lvRead = env.ReadField(lvPropCol, knownFixedEnd);
            if (!(isAdoDdl && lvRead.Outcome == FieldOutcome.Null))
            {
                string? lvPlanFail = null;
                if (lvRead.Outcome != FieldOutcome.Bytes
                    || LongValuePlan.Inspect(objRow.Body[lvRead.Start..lvRead.End], out lvPlanFail) is not { } lvPlan
                    || lvPlan.Form != LongValueForm.SingleRow)
                {
                    return NotWritten($"query '{entry.Name}' MSysObjects.LvProp is not a single-page LVAL ({(lvRead.Outcome == FieldOutcome.Bytes ? lvPlanFail ?? "non-SingleRow" : lvRead.Outcome.ToString())}): only single-page LVAL LvProp deletion is recorded (qualified.md R-CAT-1 CAT-Q r-q39)");
                }
            }
        }

        if (!ReadQueryRowsInIndexOrder(source, queries, entry.Id, out List<ExistingQueryRow> queryRows, out string? readFailure))
        {
            return NotWritten(readFailure!);
        }
        foreach (ExistingQueryRow qr in queryRows)
        {
            if (qr.IsOverflow)
            {
                return NotWritten($"query '{entry.Name}' MSysQueries row {qr.Root} is an overflow row: deleting it is not recorded");
            }
            if (qr.Attribute == QueryAttributes.MvfHelperLink)
            {
                return NotWritten($"query '{entry.Name}' has an internal MVF helper query (Attribute 0x0C): deleting it is not recorded");
            }
        }

        IReadOnlyList<SystemRow>? aceRows = SystemTables.Read(_cache, _d, _catalog, _pageCount, "MSysACEs", [("ObjectId", NativeTypes.Long)], out string? aceReadFailure, p.Overlay);
        if (aceRows is null)
        {
            return NotWritten("MSysACEs: " + aceReadFailure);
        }

        if (priorDeferred is not null)
        {
            foreach (PageEdit edit in priorDeferred.Edits)
            {
                if (!work.Apply(edit))
                {
                    return work.NotWritten();
                }
            }
        }

        List<uint> releasedAtClose = [];
        if (!work.Delete(this, objects, entry.Root, extent: _pageCount, catalogDelete: true, releasedAtClose: releasedAtClose))
        {
            return work.NotWritten();
        }
        foreach (SystemRow ace in aceRows.Where(r => r[0].Kind == NativeKind.Long && r[0].Integer == entry.Id))
        {
            if (!work.Delete(this, aces, ace.Root, extent: _pageCount, catalogDelete: true, releasedAtClose: releasedAtClose))
            {
                return work.NotWritten();
            }
        }
        foreach (ExistingQueryRow qr in queryRows)
        {
            if (!work.Delete(this, queries, qr.Root, extent: _pageCount, catalogDelete: true, releasedAtClose: releasedAtClose))
            {
                return work.NotWritten();
            }
            freedChainExpression |= qr.HasChainExpression;
        }
        return work.Change(_cache, releasedAtClose);
    }

    private readonly record struct ExistingQueryRow(RowId Root, byte Attribute, bool IsOverflow, bool HasExternalExpression, bool HasChainExpression = false);

    /// <summary>
    /// Walk <c>MSysQueries</c>'s <c>ObjectIdAttribute</c> index for <paramref name="objectId"/> in exact B-tree order
    /// (<c>(ObjectId, Attribute, Order)</c>), matching ACE's deletion order in
    /// <c>evidence/r-q39-querydef-bytes/delete-querydef-*</c> and <c>sql-put-*</c>.
    /// </summary>
    private bool ReadQueryRowsInIndexOrder(
        PageSource source,
        TableDefinition queries,
        int objectId,
        out List<ExistingQueryRow> rows,
        out string? failure)
    {
        rows = [];
        failure = null;
        if (queries.PhysicalIndexes.Count == 0)
        {
            failure = "MSysQueries TableDef defines no physical index";
            return false;
        }
        PhysicalIndex phys = queries.PhysicalIndexes[0];
        ColumnDescriptor objectIdCol = queries.Columns[Ordinal(queries, "ObjectId")];
        ColumnDescriptor attributeCol = queries.Columns[Ordinal(queries, "Attribute")];
        ColumnDescriptor expressionCol = queries.Columns[Ordinal(queries, "Expression")];
        if (phys.Columns.Count == 0 || phys.Columns[0].PhysicalNumber != objectIdCol.PhysicalNumber)
        {
            failure = "MSysQueries physical index 0 does not lead with ObjectId";
            return false;
        }
        byte[]? prefix = IndexEntryInsert.EncodeKey([objectIdCol], [phys.Columns[0]], [Long(objectId)], out string? keyFailure);
        if (prefix is null)
        {
            failure = $"MSysQueries ObjectId key: {keyFailure}";
            return false;
        }
        var navigator = new IndexNavigator(source, _d, phys, queries.FirstPage);
        for (IndexPosition? pos = navigator.LowerBound(KeyBound.Low(prefix));
             pos is { } at && navigator.KeyMatches(at, KeyBound.Low(prefix));
             pos = navigator.Next(at))
        {
            using RowView? resolved = RowResolver.Resolve(source, _d, at.Row, out TraversalFailure? resolveFailure);
            if (resolved is not { } row)
            {
                failure = $"MSysQueries row {at.Row} cannot be read: {resolveFailure?.Predicate ?? "deleted"}";
                return false;
            }
            bool isOverflow = row.Data != row.Root;
            NativeValue attrVal = FieldDecoder.Read(row, queries, attributeCol, source, _d);
            if (attrVal.Kind != NativeKind.Byte)
            {
                failure = $"MSysQueries row {at.Row} Attribute has unexpected kind {attrVal.Kind}";
                return false;
            }
            bool hasExternalExpression = false;
            bool hasChainExpression = false;
            if (!isOverflow && RowEnvelope.TryOpen(row.Body, _d, out RowEnvelope env, out string? envFailure))
            {
                int knownFixedEnd = queries.KnownFixedEnd(env.ColumnCount, _d);
                FieldRead exprRead = env.ReadField(expressionCol, knownFixedEnd);
                if (exprRead.Outcome == FieldOutcome.Malformed)
                {
                    failure = $"MSysQueries row {at.Row} Expression: {exprRead.Failure}";
                    return false;
                }
                if (exprRead.Outcome == FieldOutcome.Bytes)
                {
                    if (LongValuePlan.Inspect(row.Body[exprRead.Start..exprRead.End], out string? planFailure) is not { } plan)
                    {
                        failure = $"MSysQueries row {at.Row} Expression: {planFailure}";
                        return false;
                    }
                    hasExternalExpression = plan.Form != LongValueForm.Inline;
                    hasChainExpression = plan.Form == LongValueForm.Chain;
                }
            }
            else if (!isOverflow)
            {
                failure = $"MSysQueries row {at.Row} envelope could not be opened";
                return false;
            }
            rows.Add(new ExistingQueryRow(at.Row, (byte)attrVal.Integer, isOverflow, hasExternalExpression, hasChainExpression));
        }
        if (navigator.LastFailure is { } navFailure)
        {
            failure = $"MSysQueries index traversal: {navFailure.Predicate}";
            return false;
        }
        return true;
    }

    private static NativeValue[] BuildQueryRowValues(TableDefinition queries, int queryId, QueryRow qr)
    {
        NativeValue[] qRow = new NativeValue[queries.Columns.Count];
        Array.Fill(qRow, NativeValue.Null);
        Set(queries, qRow, "ObjectId", Long(queryId));
        Set(queries, qRow, "Attribute", new NativeValue(NativeKind.Byte) { Integer = qr.Attribute });
        if (qr.Expression is not null)
        {
            Set(queries, qRow, "Expression", new NativeValue(NativeKind.Text) { Text = qr.Expression });
        }
        if (qr.Flag is { } flag)
        {
            Set(queries, qRow, "Flag", new NativeValue(NativeKind.Integer) { Integer = flag });
        }
        if (qr.LvExtra is { } lvExtra)
        {
            Set(queries, qRow, "LvExtra", Long(lvExtra));
        }
        if (qr.Name1 is not null)
        {
            Set(queries, qRow, "Name1", new NativeValue(NativeKind.Text) { Text = qr.Name1 });
        }
        if (qr.Name2 is not null)
        {
            Set(queries, qRow, "Name2", new NativeValue(NativeKind.Text) { Text = qr.Name2 });
        }
        if (qr.Order is not null)
        {
            Set(queries, qRow, "Order", new NativeValue(NativeKind.Binary) { Bytes = qr.Order });
        }
        return qRow;
    }

    private CompiledChange CompileCreateQueryDef(
        FileParticipant p,
        CreateQueryDefRequest request,
        int queryId,
        MvfHelperQueryPlan? mvfHelper,
        int helperId,
        TableDefinition aces,
        TableDefinition queries,
        int flagsFixedOffset,
        ulong dateCreateBits,
        ulong initialDateUpdateBits,
        ulong finalDateUpdateBits,
        bool isUnion,
        IReadOnlyList<uint> sessionReserved,
        bool useSessionExtentReservation,
        DeferredCatalogCommit? priorDeferred,
        out RowId objectRow,
        out ulong extent)
    {
        objectRow = default;
        extent = _pageCount;
        var work = new Work(p);

        if (priorDeferred is not null)
        {
            foreach (PageEdit edit in priorDeferred.Edits)
            {
                if (!work.Apply(edit))
                {
                    return work.NotWritten();
                }
            }
        }

        if (PinCopy(0) is not { } page0)
        {
            return NotWritten("page 0 could not be read for the SID keystream");
        }
        byte[] keystream = DefaultAdminSecurity.Keystream(page0, _d);

        var allocator = new PageAllocator(_cache, _d, _pageCount, sessionReserved);
        uint firstFreeBefore = 0;
        byte[] globalMapBefore = [];
        bool captureForExtent = useSessionExtentReservation && !allocator.HasSessionReservedPages;
        if (captureForExtent && !allocator.TryCaptureGlobalFreeMap(p.Overlay, out firstFreeBefore, out globalMapBefore, out string? captureFailure))
        {
            return NotWritten(captureFailure);
        }

        bool isAdoDdl = request.IsAdoDdl;
        TableDefinition objects = _catalog.ObjectTable;
        NativeValue[] objRow = new NativeValue[objects.Columns.Count];
        Array.Fill(objRow, NativeValue.Null);
        Set(objects, objRow, "Id", Long(queryId));
        Set(objects, objRow, "ParentId", Long(_catalog.TablesContainer!.Value));
        Set(objects, objRow, "Name", new NativeValue(NativeKind.Text) { Text = request.Name });
        Set(objects, objRow, "Type", new NativeValue(NativeKind.Integer) { Integer = QueryObjectType });
        Set(objects, objRow, "Flags", Long(isAdoDdl ? (0x10000000 | (int)request.Family) : 0));
        Set(objects, objRow, "DateCreate", new NativeValue(NativeKind.DateTime) { Bits = dateCreateBits });
        Set(objects, objRow, "DateUpdate", new NativeValue(NativeKind.DateTime) { Bits = isAdoDdl ? finalDateUpdateBits : initialDateUpdateBits });
        Set(objects, objRow, "Owner", new NativeValue(NativeKind.Binary) { Bytes = DefaultAdminSecurity.Mask(DefaultAdminSecurity.Admin, keystream) });
        if (!isAdoDdl)
        {
            Set(objects, objRow, "LvProp", new NativeValue(NativeKind.LongBinary) { Bytes = InitialQueryLvProp });
        }
        if (!work.Insert(this, objects, objRow, out objectRow, extent: allocator.ExtentPages, externalAllocator: allocator))
        {
            return work.NotWritten();
        }

        foreach ((byte[] sid, int acm) in DefaultAdminSecurity.NewTableAces)
        {
            NativeValue[] ace = new NativeValue[aces.Columns.Count];
            Array.Fill(ace, NativeValue.Null);
            Set(aces, ace, "ObjectId", Long(queryId));
            Set(aces, ace, "SID", new NativeValue(NativeKind.Binary) { Bytes = DefaultAdminSecurity.Mask(sid, keystream) });
            Set(aces, ace, "ACM", Long(acm));
            Set(aces, ace, "FInheritable", new NativeValue(NativeKind.Boolean) { Boolean = false });
            if (!work.Insert(this, aces, ace, out _, extent: allocator.ExtentPages, externalAllocator: allocator))
            {
                return work.NotWritten();
            }
        }

        IReadOnlyList<QueryRow> parentRows = mvfHelper?.ParentRowsWithLink ?? request.Rows;
        foreach (QueryRow qr in parentRows)
        {
            NativeValue[] qRow = BuildQueryRowValues(queries, queryId, qr);
            if (!work.Insert(this, queries, qRow, out _, extent: allocator.ExtentPages, externalAllocator: allocator, deferTableDefCountUpdate: !isUnion && !isAdoDdl))
            {
                return work.NotWritten();
            }
        }

        List<uint> releasedAtClose = [];
        List<uint> reservedExtentPages = [];
        if (!isAdoDdl)
        {
            if (!ApplyObjectProperties(
                work,
                p.Overlay,
                allocator,
                objectRow,
                FinalQueryLvPropMaps,
                finalDateUpdateBits,
                releasedAtClose,
                useSessionExtentReservation: useSessionExtentReservation,
                reservedExtentPages: reservedExtentPages,
                allowSharedLvalPage: true,
                deferExtentReservation: true))
            {
                return work.NotWritten();
            }

            if (isUnion)
            {
                if (!work.Apply(new PageEdit(objectRow.Page, new ObjectFlagsDelta(objectRow.Row, flagsFixedOffset, (int)QueryFamily.Union, _d), PageRole.Data)))
                {
                    return work.NotWritten();
                }
            }
        }

        if (mvfHelper is not null)
        {
            NativeValue[] helperObjRow = new NativeValue[objects.Columns.Count];
            Array.Fill(helperObjRow, NativeValue.Null);
            Set(objects, helperObjRow, "Id", Long(helperId));
            Set(objects, helperObjRow, "ParentId", Long(_catalog.TablesContainer!.Value));
            Set(objects, helperObjRow, "Name", new NativeValue(NativeKind.Text) { Text = mvfHelper.HelperName });
            Set(objects, helperObjRow, "Type", new NativeValue(NativeKind.Integer) { Integer = QueryObjectType });
            Set(objects, helperObjRow, "Flags", Long(QueryCatalog.InternalMvfHelperFlags));
            Set(objects, helperObjRow, "DateCreate", new NativeValue(NativeKind.DateTime) { Bits = dateCreateBits });
            Set(objects, helperObjRow, "DateUpdate", new NativeValue(NativeKind.DateTime) { Bits = initialDateUpdateBits });
            Set(objects, helperObjRow, "Owner", new NativeValue(NativeKind.Binary) { Bytes = DefaultAdminSecurity.Mask(DefaultAdminSecurity.Admin, keystream) });
            Set(objects, helperObjRow, "LvProp", new NativeValue(NativeKind.LongBinary) { Bytes = InitialQueryLvProp });
            if (!work.Insert(this, objects, helperObjRow, out RowId helperObjectRow, extent: allocator.ExtentPages, externalAllocator: allocator))
            {
                return work.NotWritten();
            }

            foreach ((byte[] sid, int acm) in DefaultAdminSecurity.NewTableAces)
            {
                NativeValue[] ace = new NativeValue[aces.Columns.Count];
                Array.Fill(ace, NativeValue.Null);
                Set(aces, ace, "ObjectId", Long(helperId));
                Set(aces, ace, "SID", new NativeValue(NativeKind.Binary) { Bytes = DefaultAdminSecurity.Mask(sid, keystream) });
                Set(aces, ace, "ACM", Long(acm));
                Set(aces, ace, "FInheritable", new NativeValue(NativeKind.Boolean) { Boolean = false });
                if (!work.Insert(this, aces, ace, out _, extent: allocator.ExtentPages, externalAllocator: allocator))
                {
                    return work.NotWritten();
                }
            }

            foreach (QueryRow qr in mvfHelper.HelperRows)
            {
                NativeValue[] qRow = BuildQueryRowValues(queries, helperId, qr);
                if (!work.Insert(this, queries, qRow, out _, extent: allocator.ExtentPages, externalAllocator: allocator, deferTableDefCountUpdate: true))
                {
                    return work.NotWritten();
                }
            }

            if (!ApplyObjectProperties(
                work,
                p.Overlay,
                allocator,
                helperObjectRow,
                FinalQueryLvPropMaps,
                finalDateUpdateBits,
                releasedAtClose,
                useSessionExtentReservation: useSessionExtentReservation,
                reservedExtentPages: reservedExtentPages,
                allowSharedLvalPage: true,
                deferExtentReservation: true))
            {
                return work.NotWritten();
            }
        }

        if (captureForExtent && allocator.AllocatedCount > 0 && CanReserveWithinBlock(allocator, firstFreeBefore, globalMapBefore))
        {
            List<PageEdit> reserveEdits = [];
            List<uint> reserved = [];
            if (!allocator.TryReserveExtent(firstFreeBefore, globalMapBefore, reserveEdits, reserved, out string? reserveFailure, allowCrossByteWithinBlock: true))
            {
                work.Fail(reserveFailure!);
                return work.NotWritten();
            }
            foreach (PageEdit edit in reserveEdits)
            {
                if (!work.Apply(edit))
                {
                    return work.NotWritten();
                }
            }
            reservedExtentPages.AddRange(reserved);
            releasedAtClose.AddRange(reserved);
        }

        return BuildCompiledChange(work, p, allocator, releasedAtClose, reservedExtentPages, out extent);
    }

    private static SchemaOutcome WithFlushedDaoDrop(SchemaOutcome outcome, bool flushed) =>
        flushed && !outcome.PublishedAny ? outcome with { PublishedAny = true } : outcome;

    private static bool IsPendingDaoDropColumnCommit(DeferredCatalogCommit? pending) =>
        pending is { Kind: DeferredCatalogCommitKind.DaoDropColumn }
        || pending is { Kind: DeferredCatalogCommitKind.TableDefAppend, PendingTableDefPage: null };

    private SchemaOutcome? FlushPendingDaoDropColumn(
        TransactionCoordinator workspace,
        out bool flushed,
        out CatalogSnapshot activeCatalog)
    {
        flushed = false;
        activeCatalog = _catalog;
        if (workspace.Depth == 0
            && workspace.TryPeekDeferredCatalogCommit(_cache, out DeferredCatalogCommit? pending)
            && IsPendingDaoDropColumnCommit(pending))
        {
            (MutationOpen flushOpen, string? flushDetail) = workspace.FlushDeferredCatalogCommit(_cache);
            if (flushOpen != MutationOpen.None)
            {
                return new SchemaOutcome(null, new AcceptOutcome(false, null, flushOpen, flushDetail), _pageCount);
            }
            flushed = true;
            activeCatalog = CatalogBootstrap.Open(_cache, _d, Math.Max(_pageCount, _cache.KnownExtentPages), out _, readProperties: false) ?? _catalog;
        }
        return null;
    }

    private CompiledChange BuildCompiledChange(
        Work work,
        FileParticipant p,
        PageAllocator allocator,
        List<uint>? releasedAtClose,
        List<uint>? reservedExtentPages,
        out ulong extent,
        bool usePageCountFloorForBaseExtent = true)
    {
        if (allocator.NewlyReservedExtentPages.Count > 0)
        {
            reservedExtentPages ??= [];
            releasedAtClose ??= [];
            reservedExtentPages.AddRange(allocator.NewlyReservedExtentPages);
            releasedAtClose.AddRange(allocator.NewlyReservedExtentPages);
        }
        ulong maxExtent = Math.Max(_pageCount, allocator.ExtentPages);
        extent = PageAllocator.ExtentOf(_cache, maxExtent, p.Overlay);
        bool unreservedAlloc = allocator.AllocatedCount > allocator.ConsumedReservedPages.Count;
        return work.Change(
            _cache,
            releasedAtClose,
            hasReservedExtent: reservedExtentPages is { Count: > 0 },
            reservedExtentPages: reservedExtentPages,
            consumedReservedPages: allocator.ConsumedReservedPages,
            allocatedGlobalMapPages: unreservedAlloc ? [.. allocator.AllocatedPages] : null,
            baseExtentPages: unreservedAlloc ? (usePageCountFloorForBaseExtent ? maxExtent : extent) : 0);
    }

    /// <summary>MSysObjects as the change set names the table a catalog change writes (no rules: it has no property blob).</summary>
    private MutationSemantics ObjectSemantics => _objectSemantics ??= MutationSemantics.Compile("MSysObjects", _catalog.ObjectTable, null, NoRules.Instance, _d.IndexDescriptor);

    private static bool Published(AcceptOutcome accepted) => accepted.Accepted && accepted.Error is null && accepted.Open == MutationOpen.None;

    /// <summary>
    /// Compile CREATE TABLE on <paramref name="p"/> (evidence/r-q11-ddl-closure, create-one-long and its variants):
    /// allocate the TableDef page, its map page and each index's leaf, in that order (create-primary-key: 42, 43, 44);
    /// write the TableDef, the map page (owned and free maps, empty, then one map per index holding its leaf) and the
    /// empty leaves; insert the table's MSysObjects row (Id the TableDef page, ParentId the Tables container, Type 1,
    /// Flags 0, the two dates, Owner the masked Admin SID, and optional inline LvProp) and its two MSysACEs rows. The
    /// dates are the OLE DATE bits of the clock readings (per run in ACE too: create-one-long a1 against a2 differ only there).
    /// When <paramref name="preparedFk"/> is present (evidence/r-q34-ddl-sweep/fk-*), attaches the relationship after
    /// creating the table so <c>MSysRelationships</c>'s first data page (if empty) allocates before the child FK leaf.
    /// </summary>
    private CompiledChange CompileCreateTable(
        FileParticipant p,
        CreateTableRequest request,
        PreparedForeignKey? preparedFk,
        ulong dateCreateBits,
        ulong dateUpdateBits,
        byte[]? initialLvProp,
        DaoPropertyStep? firstDaoStep,
        out uint tdefPage,
        out uint mapPage,
        out RowId objectRow,
        out List<RowId> aceRows,
        out ulong extent,
        DeferredCatalogCommit? absorbedDeferred = null,
        IReadOnlyList<uint>? sessionReserved = null,
        bool useSessionExtentReservation = false,
        bool deferCatalogCounts = false,
        bool allowNonContiguousReserved = false,
        bool allowSharedLvalPage = false,
        bool? deferAcesCounts = null,
        bool reusableExtentSession = false,
        bool allowPastExtentGap = false,
        bool unfinalizedLastColumnId = false)
    {
        tdefPage = 0;
        mapPage = 0;
        objectRow = default;
        aceRows = [];
        extent = _pageCount;
        var work = new Work(p);
        if (absorbedDeferred is not null)
        {
            foreach (PageEdit edit in absorbedDeferred.Edits)
            {
                if (!work.Apply(edit))
                {
                    return work.NotWritten();
                }
            }
        }
        bool hasDefault = request.Route == SchemaRoute.Ado && request.Fields.Any(f => f.DefaultValue is not null);
        // r-q62-ready-gate/cross-session-refresh-cache-idle8-accdb (dcc762e017.a1 call 136 M_Dao2): on Jet 4 MDB, an
        // in-process peer session (M_Ado2) can extend the file past this session's still-reserved page-1 extent block;
        // reuse of those already-zeroed interior reserved pages remains valid inside the extended file.
        bool allowInteriorReserved = reusableExtentSession;
        var allocator = new PageAllocator(
            _cache,
            _d,
            _pageCount,
            sessionReserved,
            allowNonContiguousReserved: hasDefault || preparedFk is not null || allowNonContiguousReserved,
            reusableExtentSession: reusableExtentSession,
            allowInteriorReserved: allowInteriorReserved,
            allowPastExtentGap: allowPastExtentGap);
        uint firstFreeBefore = 0;
        byte[] globalMapBefore = [];
        bool captureForExtent = useSessionExtentReservation && !allocator.HasSessionReservedPages;
        if (captureForExtent && !allocator.TryCaptureGlobalFreeMap(p.Overlay, out firstFreeBefore, out globalMapBefore, out string? captureFailure, allowFreeInsideExtent: true))
        {
            return NotWritten(captureFailure);
        }
        if (work.Allocate(allocator, allowInteriorReserved: allowInteriorReserved, allowFreeInsideExtent: allowInteriorReserved) is not { } allocatedTdef
            || work.Allocate(allocator, allowInteriorReserved: allowInteriorReserved, allowFreeInsideExtent: allowInteriorReserved) is not { } allocatedMap)
        {
            return work.NotWritten();
        }
        tdefPage = allocatedTdef;
        mapPage = allocatedMap;
        // When ADO CREATE TABLE declares a FOREIGN KEY on an earlier column than a UNIQUE index
        // (r-q50-jk44-ddl-vis/ddl-multi-constraint-table-*: PK_Child on col 0, FK_Child_P on col 1, UQ_Child_Code on col 2),
        // ACE allocates PK leaf, then attaches FK (allocating MSysRelationships data page + FK leaf, logical 1), then
        // allocates and appends the trailing UNIQUE index (logical 2, map slot 4).
        bool fkBeforeTrailingUnique = preparedFk is not null && request.Route == SchemaRoute.Ado && request.AllIndexes.Count == 2;
        int initialIndexCount = fkBeforeTrailingUnique ? 1 : request.AllIndexes.Count;
        List<uint> leaves = [];
        for (int i = 0; i < initialIndexCount; i++)
        {
            if (work.Allocate(allocator, allowInteriorReserved: allowInteriorReserved, allowFreeInsideExtent: allowInteriorReserved) is not { } leaf)
            {
                return work.NotWritten();
            }
            leaves.Add(leaf);
        }
        TableDefSpec spec = Spec(request, mapPage);
        if (unfinalizedLastColumnId && spec.Columns.Count > 0)
        {
            // evidence/r-q49-dt2-draftprops/draft-props-errors-accdb (p50 0x61) & -mdb (p27 0x61):
            // when a field fails validation before OrdinalPosition finalization, its in-progress descriptor's ColumnId is 0.
            List<ColumnSpec> adjustedCols = [.. spec.Columns];
            adjustedCols[^1] = adjustedCols[^1] with { ColumnId = 0 };
            spec = spec with { Columns = adjustedCols };
        }
        for (int i = 0; i < initialIndexCount; i++)
        {
            spec = WithIndex(spec, request.AllIndexes[i], new RowLocator(mapPage, (byte)(2 + i)), leaves[i]);
        }
        int tdefLen = TableDefEncoder.EncodedLength(spec, _d);
        int tdefPageCount = TableDefEncoder.RequiredPageCount(tdefLen, _d);
        List<uint> tdefPageNumbers = [tdefPage];
        for (int i = 1; i < tdefPageCount; i++)
        {
            if (work.Allocate(allocator, allowInteriorReserved: allowInteriorReserved, allowFreeInsideExtent: allowInteriorReserved) is not { } contPage)
            {
                return work.NotWritten();
            }
            tdefPageNumbers.Add(contPage);
        }
        extent = allocator.ExtentPages;

        byte[][] tdefPages = [.. Enumerable.Range(0, tdefPageCount).Select(_ => new byte[_d.PageSize])];
        TableDefEncoder.EncodePages(tdefPages, tdefPageNumbers, spec, _d);
        byte[] map = new byte[_d.PageSize];
        // Map page rows: 0 = table owned, 1 = table free, then 1 map per inline index (r-q11 create-primary-key,
        // r-q34-ddl-sweep/lval-pk-*), then 2 empty maps per LVAL column (r-q21 col-memo/ole, r-q34-ddl-sweep/lval-pk-*).
        uint[][] mapRows =
        [
            [],
            [],
            .. leaves.Select(l => new[] { l }),
            .. Enumerable.Repeat<uint[]>([], spec.LvalColumnMaps.Count * 2),
        ];
        if (!TryInitializeMapPage(map, mapRows, out string? mapInitFail))
        {
            return NotWritten($"{request.Name} map page initialization failed: {mapInitFail}");
        }
        for (int i = 0; i < tdefPageCount; i++)
        {
            if (!work.Apply(new PageEdit(tdefPageNumbers[i], new WholePage(tdefPages[i]), PageRole.Catalog)))
            {
                return work.NotWritten();
            }
        }
        if (!work.Apply(new PageEdit(mapPage, new WholePage(map), PageRole.Map))
            || !leaves.All(leaf => work.Apply(new PageEdit(leaf, new WholePage(EmptyLeaf(allocatedTdef)), PageRole.Index))))
        {
            return work.NotWritten();
        }

        if (PinCopy(0) is not { } page0)
        {
            return NotWritten("page 0 could not be read for the SID keystream");
        }
        byte[] keystream = DefaultAdminSecurity.Keystream(page0, _d);
        TableDefinition objects = _catalog.ObjectTable;
        NativeValue[] row = new NativeValue[objects.Columns.Count];
        Array.Fill(row, NativeValue.Null);
        Set(objects, row, "Id", Long((int)tdefPage));
        Set(objects, row, "ParentId", Long(_catalog.TablesContainer!.Value));
        Set(objects, row, "Name", new NativeValue(NativeKind.Text) { Text = request.Name });
        Set(objects, row, "Type", new NativeValue(NativeKind.Integer) { Integer = TableObjectType });
        Set(objects, row, "Flags", Long(NewTableFlags));
        Set(objects, row, "DateCreate", new NativeValue(NativeKind.DateTime) { Bits = dateCreateBits });
        Set(objects, row, "DateUpdate", new NativeValue(NativeKind.DateTime) { Bits = dateUpdateBits });
        Set(objects, row, "Owner", new NativeValue(NativeKind.Binary) { Bytes = DefaultAdminSecurity.Mask(DefaultAdminSecurity.Admin, keystream) });
        if (initialLvProp is not null)
        {
            Set(objects, row, "LvProp", new NativeValue(NativeKind.LongBinary) { Bytes = initialLvProp });
        }
        if (!work.Insert(this, objects, row, out objectRow, extent: allocator.ExtentPages, externalAllocator: allocator, deferTableDefCountUpdate: deferCatalogCounts))
        {
            return work.NotWritten();
        }

        if (SystemTable("MSysACEs", out string? acesFailure) is not { } aces)
        {
            return NotWritten(acesFailure);
        }
        foreach ((byte[] sid, int acm) in DefaultAdminSecurity.NewTableAces)
        {
            NativeValue[] ace = new NativeValue[aces.Columns.Count];
            Array.Fill(ace, NativeValue.Null);
            Set(aces, ace, "ObjectId", Long((int)tdefPage));
            Set(aces, ace, "SID", new NativeValue(NativeKind.Binary) { Bytes = DefaultAdminSecurity.Mask(sid, keystream) });
            Set(aces, ace, "ACM", Long(acm));
            Set(aces, ace, "FInheritable", new NativeValue(NativeKind.Boolean) { Boolean = false });
            if (!work.Insert(this, aces, ace, out RowId aceRow, extent: allocator.ExtentPages, externalAllocator: allocator, deferTableDefCountUpdate: deferAcesCounts ?? deferCatalogCounts))
            {
                return work.NotWritten();
            }
            aceRows.Add(aceRow);
        }
        List<uint> releasedAtClose = [];
        if (request.Route == SchemaRoute.Dao && initialLvProp is null && firstDaoStep is { } daoStep)
        {
            if (!ApplyObjectProperties(work, p.Overlay, allocator, objectRow, daoStep.Maps, dateUpdateBits, releasedAtClose, explicitNames: daoStep.Names, allowSharedLvalPage: allowSharedLvalPage))
            {
                return work.NotWritten();
            }
            bool daoHasBigInt = request.Fields.Any(f => f.Type == NewFieldType.BigInt);
            bool daoHasDateTime2 = request.Fields.Any(f => f.Type == NewFieldType.DateTime2);
            bool daoHasCalculated = request.Fields.Any(f => f.Expression is not null);
            if (daoHasBigInt || daoHasDateTime2 || daoHasCalculated)
            {
                // evidence/r-q59-ready-gate/calc-field-expression-accdb (pg1 p0+20 -> 0x03),
                // evidence/r-q47-bigint-expr-edges/bi-dao-createfield-addnew-accdb (p0+20 -> 0x05),
                // evidence/r-q49-dt2-draftprops/dt2-dao-createfield-addnew-accdb (p0+20 -> 0x06):
                // upgrade page 0 offset 20 in Commit 1 alongside TDEF + MSysObjects + MSysACEs.
                byte requiredVersion = daoHasDateTime2 ? Ace2019VersionCode
                    : daoHasBigInt ? Ace2016VersionCode
                    : Ace2010VersionCode;
                byte currentVersion = (byte)_d.Header.Version.Read(page0);
                if (currentVersion < requiredVersion)
                {
                    if (!work.Apply(new PageEdit(0, new BytePatch(_d.Header.Version.Offset, [requiredVersion]), PageRole.NativeState)))
                    {
                        return work.NotWritten();
                    }
                }
            }
        }
        if (request.Route is SchemaRoute.Sql or SchemaRoute.Ado && !request.IsAdox)
        {
            bool useMultiSteps = hasDefault || request.CheckConstraint is not null;
            if (useMultiSteps)
            {
                List<DaoPropertyStep> defaultSteps = BuildSqlAdoPropertySteps(request.Fields, checkConstraint: request.CheckConstraint);
                for (int s = 0; s < defaultSteps.Count; s++)
                {
                    DaoPropertyStep step = defaultSteps[s];
                    ulong stepDate = s == defaultSteps.Count - 1 ? dateUpdateBits : dateCreateBits;
                    if (!ApplyObjectProperties(
                        work,
                        p.Overlay,
                        allocator,
                        objectRow,
                        step.Maps,
                        stepDate,
                        releasedAtClose,
                        explicitNames: step.Names,
                        useSessionExtentReservation: false,
                        deferExtentReservation: true,
                        allowSharedLvalPage: true))
                    {
                        return work.NotWritten();
                    }
                }
            }
            else
            {
                List<NewField> requiredFields = [.. request.Fields.Where(f => f.Required)];
                for (int k = 1; k <= requiredFields.Count; k++)
                {
                    if (!ApplyFieldProperties(work, p.Overlay, allocator, objectRow, requiredFields, k, SqlFieldRequired, dateUpdateBits, releasedAtClose, allowSharedLvalPage: allowSharedLvalPage, deferExtentReservation: captureForExtent))
                    {
                        return work.NotWritten();
                    }
                }
            }
            bool hasBigInt = request.Fields.Any(f => f.Type == NewFieldType.BigInt);
            bool hasDateTime2 = request.Fields.Any(f => f.Type == NewFieldType.DateTime2);
            if (hasBigInt || hasDateTime2)
            {
                // evidence/r-q44-ddl-alter-types/ext-bigint-create-accdb-*, ext-datetime2-create-accdb-*,
                // ext-both-accdb-dao, evidence/r-q36-publication-bytes/create-nullfix-ext-accdb:
                // upgrade page 0 offset 20 (0x02 -> 0x05 for BIGINT, -> 0x06 for DATETIME2) and write
                // FCMinReadVer, FCMinWriteVer, FCMinDesignVer incrementally to MSysObjects.LvProp (3 slots per type).
                byte requiredVersion = hasDateTime2 ? Ace2019VersionCode : Ace2016VersionCode;
                byte currentVersion = (byte)_d.Header.Version.Read(page0);
                if (currentVersion < requiredVersion)
                {
                    if (!work.Apply(new PageEdit(0, new BytePatch(_d.Header.Version.Offset, [requiredVersion]), PageRole.NativeState)))
                    {
                        return work.NotWritten();
                    }
                }
                if (!ApplyFeatureVersionProperties(work, p.Overlay, allocator, objectRow, hasBigInt, hasDateTime2, dateUpdateBits, releasedAtClose))
                {
                    return work.NotWritten();
                }
            }
        }
        if (preparedFk is not null)
        {
            // evidence/r-q54-excl-ddl-ix-cmd/second-fk-negid-and-lvalchild-accdb, r-q54-excl-ddl-ix-cmd/second-fk-negid-and-lvalchild-mdb (C3 page 58 slot 7, C4 page 63 slot 5):
            // inline FK index map row is appended AFTER any trailing LVAL column (owned, free) map pairs.
            byte fkMapSlot = (byte)(2 + initialIndexCount + (spec.LvalColumnMaps.Count * 2));
            if (!CompileAttachForeignKey(
                work,
                p.Overlay,
                allocator,
                request.Name,
                tdefPage,
                mapPage,
                fkMapSlot,
                spec,
                request.ForeignKey!,
                preparedFk,
                aces,
                keystream,
                dateCreateBits,
                dateUpdateBits,
                existingChildEntryForDateUpdate: null,
                trailingIndex: fkBeforeTrailingUnique ? request.AllIndexes[1] : null))
            {
                return work.NotWritten();
            }
        }
        if (request.CheckConstraint is { } chk)
        {
            HashSet<int> usedNegIds = [.. _catalog.Entries.Where(e => e.Id < 0).Select(e => e.Id)];
            if (preparedFk is not null)
            {
                usedNegIds.Add(preparedFk.NextRelationshipObjectId);
            }
            int nextNegId = preparedFk is not null
                ? preparedFk.NextRelationshipObjectId + 1
                : (usedNegIds.Count > 0 ? usedNegIds.Max() + 1 : int.MinValue);
            while (usedNegIds.Contains(nextNegId))
            {
                nextNegId++;
            }
            string[] fieldNames = [.. request.Fields.Select(f => f.Name)];
            if (!TryMatchFieldName(chk.ColumnName, fieldNames, out int chkColIdx, out string? chkColUndecided) || chkColIdx < 0)
            {
                work.Fail(chkColUndecided ?? $"CHECK constraint '{chk.Name}' names column '{chk.ColumnName}', which table '{request.Name}' does not have");
                return work.NotWritten();
            }
            string canonicalChkCol = request.Fields[chkColIdx].Name;
            string dbText = $"\u0001{(char)request.Name.Length}{request.Name}\u0001{(char)canonicalChkCol.Length}{canonicalChkCol}";
            string? connFail = null;
            if (!TryEncodeCompressedLatin1Text(dbText, out byte[]? dbPayload, out string? dbFail)
                || !TryEncodeCompressedLatin1Text(chk.Expression.Trim(), out byte[]? connPayload, out connFail))
            {
                work.Fail($"CHECK constraint '{chk.Name}': {dbFail ?? connFail}");
                return work.NotWritten();
            }
            if (!InsertCheckConstraintObjectRow(work, p.Overlay, nextNegId, request.Name, chk.Name, dbPayload!, connPayload!, dateCreateBits, dateUpdateBits))
            {
                return work.NotWritten();
            }
        }
        foreach (uint gapPage in allocator.ZeroGapPages)
        {
            if (!work.Apply(new PageEdit(gapPage, new WholePage(new byte[_d.PageSize]), PageRole.Data)))
            {
                return work.NotWritten();
            }
        }
        List<uint> reservedExtentPages = [];
        if (captureForExtent && allocator.AllocatedCount > 0)
        {
            if (firstFreeBefore < _pageCount && !request.IsMakeTable
                && (!CanReserveWithinBlock(allocator, firstFreeBefore, globalMapBefore)
                    || allocator.AllocatedPages.Count(pg => pg < _pageCount) > 2))
            {
                work.Fail($"CREATE TABLE starting at interior free page {firstFreeBefore} (< {_pageCount}) with unrecorded spill or >2 interior pages is not recorded (r-q67/EnumWide, r-q72-q1, r-q72-q6)");
                return work.NotWritten();
            }
            uint reserveAnchor = (request.IsMakeTable && firstFreeBefore < _pageCount && allocator.AllocatedPages.Any(pg => pg >= _pageCount))
                ? (uint)_pageCount
                : firstFreeBefore;
            if (CanReserveWithinBlock(allocator, reserveAnchor, globalMapBefore))
            {
                List<PageEdit> reserveEdits = [];
                List<uint> reserved = [];
                if (!allocator.TryReserveExtent(reserveAnchor, globalMapBefore, reserveEdits, reserved, out string? reserveFailure, allowCrossByteWithinBlock: true))
                {
                    work.Fail(reserveFailure!);
                    return work.NotWritten();
                }
                foreach (PageEdit edit in reserveEdits)
                {
                    if (!work.Apply(edit))
                    {
                        return work.NotWritten();
                    }
                }
                reservedExtentPages.AddRange(reserved);
                releasedAtClose.AddRange(reserved);
            }
        }
        if (allocator.NewlyReservedExtentPages.Count > 0)
        {
            reservedExtentPages.AddRange(allocator.NewlyReservedExtentPages);
            releasedAtClose.AddRange(allocator.NewlyReservedExtentPages);
        }
        extent = PageAllocator.ExtentOf(_cache, Math.Max(extent, allocator.ExtentPages), p.Overlay);
        return work.Change(
            _cache,
            releasedAtClose,
            hasReservedExtent: reservedExtentPages.Count > 0,
            reservedExtentPages: reservedExtentPages,
            consumedReservedPages: allocator.ConsumedReservedPages);
    }

    /// <summary>
    /// Compile Commit 1 of a colliding SQL or ADO <c>CREATE TABLE</c> (evidence/r-q28-schema-write-open/pair-sql-*,
    /// pair-ado-*): increments <c>UniqueEntryCount</c> (<c>word1</c>) by 1 on <c>MSysObjects</c> (page 2, physical
    /// indexes 0 and 1, offsets 67 and 79) and <c>MSysACEs</c> (page 3, physical index 0, offset 67) while leaving
    /// <c>RowCount</c> and every other page untouched.
    /// </summary>
    private CompiledChange CompileDuplicateCatalogCounts(FileParticipant p)
    {
        var work = new Work(p);
        TableDefinition objects = _catalog.ObjectTable;
        if (SystemTable("MSysACEs", out string? acesFailure) is not { } aces)
        {
            return NotWritten(acesFailure);
        }
        int[] objectIndexes = [.. objects.PhysicalIndexes.Select(i => i.Number)];
        int[] aceIndexes = [.. aces.PhysicalIndexes.Select(i => i.Number)];
        if (!work.Apply(new PageEdit(objects.FirstPage, new TableDefUniqueCountsDelta(objectIndexes, _d), PageRole.Catalog))
            || !work.Apply(new PageEdit(aces.FirstPage, new TableDefUniqueCountsDelta(aceIndexes, _d), PageRole.Catalog)))
        {
            return work.NotWritten();
        }
        return work.Change(_cache);
    }

    /// <summary>
    /// Compile a single-commit create-and-drop for a failed DAO <c>TableDefs.Append</c> with 0 prefix LvProp steps
    /// (<c>evidence/r-q49-dt2-draftprops/draft-props-errors-accdb</c> pages 44–47 &amp; 60–61, <c>-mdb</c> pages 21–24
    /// &amp; 37–38: <c>E_AutoText</c> 3001, <c>E_TwoAuto</c> 3090, <c>E_Text256</c> 3017).
    /// </summary>
    private CompiledChange CompileCreateAndDropDaoTable(
        FileParticipant p,
        CreateTableRequest prefixRequest,
        ulong dateCreateBits,
        ulong dateUpdateBits,
        DeferredCatalogCommit? absorbedDeferred,
        IReadOnlyList<PageEdit> extraCloseEdits,
        IReadOnlyList<uint> sessionReserved,
        bool useSessionExtentReservation,
        out ulong extent)
    {
        extent = _pageCount;
        var work = new Work(p);
        if (absorbedDeferred is not null)
        {
            foreach (PageEdit edit in absorbedDeferred.Edits)
            {
                if (!work.Apply(edit))
                {
                    return work.NotWritten();
                }
            }
        }
        var allocator = new PageAllocator(_cache, _d, _pageCount, sessionReserved);
        uint firstFreeBefore = 0;
        byte[] globalMapBefore = [];
        bool captureForExtent = useSessionExtentReservation && !allocator.HasSessionReservedPages;
        if (captureForExtent && !allocator.TryCaptureGlobalFreeMap(p.Overlay, out firstFreeBefore, out globalMapBefore, out string? captureFailure, allowFreeInsideExtent: true))
        {
            return NotWritten(captureFailure);
        }
        if (work.Allocate(allocator) is not { } tdefPage
            || work.Allocate(allocator) is not { } mapPage)
        {
            return work.NotWritten();
        }
        extent = allocator.ExtentPages;
        TableDefSpec spec = Spec(prefixRequest, mapPage);
        byte[] tdefBytes = new byte[_d.PageSize];
        TableDefEncoder.Encode(tdefBytes, spec, _d);
        if (spec.Columns.Count == 0)
        {
            // evidence/r-q49-dt2-draftprops/draft-props-errors-accdb (p44, p60 offset 0x08) & -mdb (p21, p37):
            // a freshly initialized 0-column TableDef page carries DefinitionLength = 0x0FF8 (PageSize - 8) until a column is added.
            _d.TableDef.DefinitionLength.Write(tdefBytes, (ulong)(_d.PageSize - _d.TableDef.ContinuationDataOffset));
        }
        tdefBytes[_d.DataPage.Kind.Offset] = DroppedTableDefKind;
        byte[] mapBytes = new byte[_d.PageSize];
        MapPages.Initialize(mapBytes, [[], []], _d);
        if (!work.Apply(new PageEdit(tdefPage, new WholePage(tdefBytes), PageRole.Catalog))
            || !work.Apply(new PageEdit(mapPage, new WholePage(mapBytes), PageRole.Map))
            || !work.Apply(new PageEdit(mapPage, new DataPageDeleteDelta(0, _d), PageRole.Map))
            || !work.Apply(new PageEdit(mapPage, new DataPageDeleteDelta(1, _d), PageRole.Map)))
        {
            return work.NotWritten();
        }
        if (PinCopy(0) is not { } page0)
        {
            return NotWritten("page 0 could not be read for the SID keystream");
        }
        byte[] keystream = DefaultAdminSecurity.Keystream(page0, _d);
        TableDefinition objects = _catalog.ObjectTable;
        NativeValue[] row = new NativeValue[objects.Columns.Count];
        Array.Fill(row, NativeValue.Null);
        Set(objects, row, "Id", Long((int)tdefPage));
        Set(objects, row, "ParentId", Long(_catalog.TablesContainer!.Value));
        Set(objects, row, "Name", new NativeValue(NativeKind.Text) { Text = prefixRequest.Name });
        Set(objects, row, "Type", new NativeValue(NativeKind.Integer) { Integer = TableObjectType });
        Set(objects, row, "Flags", Long(NewTableFlags));
        Set(objects, row, "DateCreate", new NativeValue(NativeKind.DateTime) { Bits = dateCreateBits });
        Set(objects, row, "DateUpdate", new NativeValue(NativeKind.DateTime) { Bits = dateUpdateBits });
        Set(objects, row, "Owner", new NativeValue(NativeKind.Binary) { Bytes = DefaultAdminSecurity.Mask(DefaultAdminSecurity.Admin, keystream) });
        if (!work.Insert(this, objects, row, out RowId objectRow, extent: allocator.ExtentPages, externalAllocator: allocator))
        {
            return work.NotWritten();
        }
        if (SystemTable("MSysACEs", out string? acesFailure) is not { } aces)
        {
            return NotWritten(acesFailure);
        }
        List<RowId> aceRows = [];
        foreach ((byte[] sid, int acm) in DefaultAdminSecurity.NewTableAces)
        {
            NativeValue[] ace = new NativeValue[aces.Columns.Count];
            Array.Fill(ace, NativeValue.Null);
            Set(aces, ace, "ObjectId", Long((int)tdefPage));
            Set(aces, ace, "SID", new NativeValue(NativeKind.Binary) { Bytes = DefaultAdminSecurity.Mask(sid, keystream) });
            Set(aces, ace, "ACM", Long(acm));
            Set(aces, ace, "FInheritable", new NativeValue(NativeKind.Boolean) { Boolean = false });
            if (!work.Insert(this, aces, ace, out RowId aceRow, extent: allocator.ExtentPages, externalAllocator: allocator))
            {
                return work.NotWritten();
            }
            aceRows.Add(aceRow);
        }
        if (!work.Delete(this, objects, objectRow, allocator.ExtentPages, catalogDelete: true))
        {
            return work.NotWritten();
        }
        foreach (RowId aceRow in aceRows)
        {
            if (!work.Delete(this, aces, aceRow, allocator.ExtentPages, catalogDelete: true))
            {
                return work.NotWritten();
            }
        }
        foreach (PageEdit closeEdit in extraCloseEdits)
        {
            if (!work.Apply(closeEdit))
            {
                return work.NotWritten();
            }
        }
        List<uint> releasedAtClose = [tdefPage, mapPage];
        List<uint> reservedExtentPages = [];
        if (captureForExtent && allocator.AllocatedCount > 0 && CanReserveWithinBlock(allocator, firstFreeBefore, globalMapBefore))
        {
            List<PageEdit> reserveEdits = [];
            List<uint> reserved = [];
            if (!allocator.TryReserveExtent(firstFreeBefore, globalMapBefore, reserveEdits, reserved, out string? reserveFailure, allowCrossByteWithinBlock: true))
            {
                work.Fail(reserveFailure!);
                return work.NotWritten();
            }
            foreach (PageEdit edit in reserveEdits)
            {
                if (!work.Apply(edit))
                {
                    return work.NotWritten();
                }
            }
            reservedExtentPages.AddRange(reserved);
            releasedAtClose.AddRange(reserved);
        }
        extent = PageAllocator.ExtentOf(_cache, Math.Max(extent, allocator.ExtentPages), p.Overlay);
        return work.Change(
            _cache,
            releasedAtClose,
            hasReservedExtent: reservedExtentPages.Count > 0,
            reservedExtentPages: reservedExtentPages,
            consumedReservedPages: allocator.ConsumedReservedPages);
    }

    /// <summary>
    /// Compile the rollback drop of a table just inserted in Commit 1 of a failing draft DAO TableDefs.Append
    /// (evidence/r-q28-schema-write-open/pair-dao-*, evidence/r-q49-dt2-draftprops/draft-props-errors-*): deletes the
    /// MSysObjects row (and releases any emptied LvProp LVAL page as 0x09 when <paramref name="catalogDelete"/> is true)
    /// and its two MSysACEs rows, deletes both map rows on <paramref name="mapPage"/>, optionally shrinks
    /// <paramref name="tdefPage"/> in-place, marks <paramref name="tdefPage"/> kind <see cref="DroppedTableDefKind"/>
    /// (0x08), and queues freed pages in <see cref="PhysicalChange.ReleasedAtClose"/> so page 1 frees them at Close.
    /// </summary>
    private CompiledChange CompileDropCreatedTable(
        FileParticipant p,
        uint tdefPage,
        uint mapPage,
        RowId objectRow,
        IReadOnlyList<RowId> aceRows,
        ulong currentExtent,
        bool queueReleasedAtClose = true,
        TableDefSpec? shrunkTableDefSpec = null,
        IReadOnlyList<PageEdit>? extraCloseEdits = null,
        bool catalogDelete = false)
    {
        var work = new Work(p);
        if (SystemTable("MSysACEs", out string? acesFailure) is not { } aces)
        {
            return NotWritten(acesFailure);
        }
        List<uint> freedPages = [tdefPage, mapPage];
        List<uint> deleteReleased = [];
        if (!work.Delete(this, _catalog.ObjectTable, objectRow, currentExtent, catalogDelete: catalogDelete, releasedAtClose: deleteReleased))
        {
            return work.NotWritten();
        }
        foreach (RowId aceRow in aceRows)
        {
            if (!work.Delete(this, aces, aceRow, currentExtent, catalogDelete: catalogDelete, releasedAtClose: deleteReleased))
            {
                return work.NotWritten();
            }
        }
        foreach (uint pg in deleteReleased)
        {
            if (!freedPages.Contains(pg))
            {
                freedPages.Add(pg);
            }
        }
        var allocator = new PageAllocator(_cache, _d, currentExtent);
        foreach (uint freed in new[] { tdefPage, mapPage })
        {
            if (queueReleasedAtClose)
            {
                if (!allocator.CanFree(p.Overlay, freed, out string? freeFailure))
                {
                    return NotWritten(freeFailure);
                }
            }
            else
            {
                if (allocator.Free(p.Overlay, freed, out string? freeFailure) is not { } freeEdit)
                {
                    return NotWritten(freeFailure);
                }
                if (!work.Apply(freeEdit))
                {
                    return work.NotWritten();
                }
            }
        }
        IPageDelta tdefDropDelta = shrunkTableDefSpec is not null
            ? new ShrinkAndDropTableDefDelta(shrunkTableDefSpec, _d)
            : new BytePatch(_d.DataPage.Kind.Offset, [DroppedTableDefKind]);
        if (!work.Apply(new PageEdit(mapPage, new DataPageDeleteDelta(0, _d), PageRole.Map))
            || !work.Apply(new PageEdit(mapPage, new DataPageDeleteDelta(1, _d), PageRole.Map))
            || !work.Apply(new PageEdit(tdefPage, tdefDropDelta, PageRole.Catalog)))
        {
            return work.NotWritten();
        }
        if (extraCloseEdits is not null)
        {
            foreach (PageEdit closeEdit in extraCloseEdits)
            {
                if (!work.Apply(closeEdit))
                {
                    return work.NotWritten();
                }
            }
        }
        return work.Change(_cache, queueReleasedAtClose ? freedPages : null);
    }

    /// <summary>
    /// Compile one DAO field-property commit on the newly created table's MSysObjects row
    /// (evidence/r-q11-ddl-closure/append-dao, evidence/r-q15-ddl-open/lv-dao-name-8,
    /// evidence/r-q15-ddl-open/lv-dao-fields-*, evidence/r-q15-ddl-open/columns-z-a-dao,
    /// evidence/r-q26-column-order/dao-*, evidence/r-q28-schema-write-open/dao-*): writes <c>LvProp</c> for the first
    /// <paramref name="fieldCount"/> fields in definition order (<c>Required = False</c> each) and sets <c>DateUpdate</c>.
    /// <list type="bullet">
    /// <item>Blobs &lt;= 64 bytes (<see cref="LongValuePlan.InlinePayloadMax"/>) stay inline on the MSysObjects data page
    /// without touching page 6 (<c>dao-fields-1-p6</c>, <c>dao-first7-2fields</c>).</item>
    /// <item>Blobs &gt; 64 bytes spill to an LVAL page, setting the page's bit in MSysObjects.LvProp's owned and free maps
    /// on page 6 (<c>dao-fields-2-p6</c>, <c>dao-name-8-p6</c>).</item>
    /// <item>Subsequent commits append the larger blob on the same LVAL page and delete the prior slot (compacting the live
    /// slot upward, leaving an unzeroed copy below it: <c>dao-fields-5..20</c>, <c>dao-first8-*</c>, <c>dao-long30-24..25</c>)
    /// while <c>free &gt;= blob.Length + 2</c>.</item>
    /// <item>When the LVAL page lacks room (<c>free &lt; blob.Length + 2</c>: <c>dao-long30-26</c>, <c>dao-long30-27</c>),
    /// the new blob goes to slot 0 of a fresh LVAL page, the emptied old page is deleted and marked released
    /// (<c>0x09</c>), page 6's owned and free map bits move from the old page to the new page, and the old page is queued
    /// in <see cref="PhysicalChange.ReleasedAtClose"/> so page 1 frees it at Close without reusing it earlier in the session.</item>
    /// </list>
    /// </summary>
    private CompiledChange CompileDaoPropertyStep(
        FileParticipant p,
        RowId objectRow,
        DaoPropertyStep propStep,
        ulong dateUpdateBits,
        ulong currentExtent,
        IReadOnlyList<uint> sessionReserved,
        bool useSessionExtentReservation,
        bool allowSharedLvalPage,
        out ulong extent)
    {
        extent = currentExtent;
        var work = new Work(p);
        var allocator = new PageAllocator(_cache, _d, currentExtent, sessionReserved);
        List<uint> releasedAtClose = [];
        List<uint> reservedExtentPages = [];
        if (!ApplyObjectProperties(
            work,
            p.Overlay,
            allocator,
            objectRow,
            propStep.Maps,
            dateUpdateBits,
            releasedAtClose,
            explicitNames: propStep.Names,
            useSessionExtentReservation: useSessionExtentReservation,
            reservedExtentPages: reservedExtentPages,
            allowSharedLvalPage: allowSharedLvalPage))
        {
            return work.NotWritten();
        }
        extent = PageAllocator.ExtentOf(_cache, Math.Max(currentExtent, allocator.ExtentPages), p.Overlay);
        return work.Change(
            _cache,
            releasedAtClose,
            hasReservedExtent: reservedExtentPages.Count > 0,
            reservedExtentPages: reservedExtentPages,
            consumedReservedPages: allocator.ConsumedReservedPages);
    }

    /// <summary>
    /// Shared <c>MSysObjects.LvProp</c> writer for per-field column properties used by DAO <c>TableDefs.Append</c>
    /// (separate per-field commits with <see cref="DaoFieldRequired"/>) and SQL/ADO <c>CREATE TABLE ... NOT NULL</c>
    /// (per-required-column steps inside the single create commit with <see cref="SqlFieldRequired"/>;
    /// evidence/r-q15-ddl-open/lv-sql-notnull-*, evidence/r-q34-ddl-sweep/nn-*). Delegates to the one
    /// <see cref="ApplyObjectProperties"/> writer.
    /// </summary>
    private bool ApplyFieldProperties(
        Work work,
        PrivateOverlay overlay,
        PageAllocator allocator,
        RowId objectRow,
        IReadOnlyList<NewField> fields,
        int fieldCount,
        StoredProperty property,
        ulong dateUpdateBits,
        List<uint> releasedAtClose,
        bool allowSharedLvalPage = false,
        bool deferExtentReservation = false)
    {
        PropertyMap[] propMaps = new PropertyMap[fieldCount];
        for (int i = 0; i < fieldCount; i++)
        {
            propMaps[i] = new PropertyMap(PropertySectionKind.ColumnValues, fields[i].Name, [property]);
        }
        return ApplyObjectProperties(
            work,
            overlay,
            allocator,
            objectRow,
            propMaps,
            dateUpdateBits,
            releasedAtClose,
            allowSharedLvalPage: allowSharedLvalPage,
            deferExtentReservation: deferExtentReservation);
    }

    /// <summary>
    /// Write <c>FCMinReadVer</c>, <c>FCMinWriteVer</c>, and <c>FCMinDesignVer</c> incrementally onto the new table's
    /// <c>MSysObjects.LvProp</c> (<c>evidence/r-q44-ddl-alter-types/ext-bigint-create-accdb-*</c>,
    /// <c>ext-datetime2-create-accdb-*</c>, <c>ext-both-accdb-dao</c>,
    /// <c>evidence/r-q36-publication-bytes/create-nullfix-ext-accdb</c>): 3 incremental slots for a single extended
    /// type, or 3 for <c>BIGINT</c> followed by 3 updates to <c>DATETIME2</c> (6 slots total) when a table declares
    /// <c>BIGINT</c> then <c>DATETIME2</c>, reusing a sole free <c>MSysObjects.LvProp</c> LVAL page when present.
    /// </summary>
    private bool ApplyFeatureVersionProperties(
        Work work,
        PrivateOverlay overlay,
        PageAllocator allocator,
        RowId objectRow,
        bool hasBigInt,
        bool hasDateTime2,
        ulong dateUpdateBits,
        List<uint> releasedAtClose,
        bool useSessionExtentReservation = false,
        List<uint>? reservedExtentPages = null,
        IReadOnlyList<string>? baseNames = null,
        IReadOnlyList<PropertyMap>? baseMaps = null)
    {
        string firstVersion = hasBigInt ? BigIntMinVersion : DateTime2MinVersion;
        List<StoredProperty> props = [];
        List<string>? stepNames = baseNames is { Count: > 0 } ? [.. baseNames] : null;
        for (int i = 0; i < FeatureMinVersionNames.Length; i++)
        {
            props.Add(FeatureVersionProperty(FeatureMinVersionNames[i], firstVersion));
            if (stepNames is not null && !stepNames.Contains(FeatureMinVersionNames[i], StringComparer.Ordinal))
            {
                stepNames.Add(FeatureMinVersionNames[i]);
            }
            PropertyMap[] maps = [.. (baseMaps ?? []), new PropertyMap(PropertySectionKind.ObjectValues, "", [.. props])];
            if (!ApplyObjectProperties(
                work,
                overlay,
                allocator,
                objectRow,
                maps,
                dateUpdateBits,
                releasedAtClose,
                explicitNames: stepNames,
                useSessionExtentReservation: i == 0 && useSessionExtentReservation,
                reservedExtentPages: i == 0 ? reservedExtentPages : null,
                allowSharedLvalPage: true))
            {
                return false;
            }
        }
        if (hasBigInt && hasDateTime2)
        {
            for (int i = 0; i < FeatureMinVersionNames.Length; i++)
            {
                props[i] = FeatureVersionProperty(FeatureMinVersionNames[i], DateTime2MinVersion);
                PropertyMap[] maps = [.. (baseMaps ?? []), new PropertyMap(PropertySectionKind.ObjectValues, "", [.. props])];
                if (!ApplyObjectProperties(work, overlay, allocator, objectRow, maps, dateUpdateBits, releasedAtClose, explicitNames: stepNames, allowSharedLvalPage: true))
                {
                    return false;
                }
            }
        }
        return true;
    }

    /// <summary>
    /// The one shared <c>MSysObjects.LvProp</c> writer and LVAL spill path used by DAO <c>TableDefs.Append</c>,
    /// SQL/ADO <c>CREATE TABLE ... NOT NULL</c>, ADO <c>ALTER TABLE ... ADD CONSTRAINT ... CHECK</c>, and DAO
    /// <c>Field.ValidationRule</c> / <c>Field.ValidationText</c> puts
    /// (evidence/r-q15-ddl-open/lv-*, evidence/r-q28-schema-write-open/dao-*, evidence/r-q34-ddl-sweep/nn-*, alt-check-*,
    /// evidence/r-q37-valrule-put/*).
    /// </summary>
    private bool ApplyObjectProperties(
        Work work,
        PrivateOverlay overlay,
        PageAllocator allocator,
        RowId objectRow,
        PropertyMap[] propMaps,
        ulong dateUpdateBits,
        List<uint> releasedAtClose,
        IReadOnlyList<string>? explicitNames = null,
        bool useSessionExtentReservation = false,
        bool allowShrinkToInline = false,
        bool allowTwoPageChain = false,
        bool refuse65ByteBlob = false,
        List<uint>? reservedExtentPages = null,
        uint? longValueTicks = null,
        bool allowSharedLvalPage = false,
        bool deferExtentReservation = false,
        bool updateDateUpdate = true,
        bool allowMultiPageChain = false,
        bool allowSingleRowToChain = false,
        bool allowInteriorReservedPages = false,
        List<uint>? retiredChainPages = null,
        bool isExclusiveSession = false,
        bool allowFreeInsideExtent = false,
        int? updatedFlags = null)
    {
        TableDefinition objects = _catalog.ObjectTable;
        var source = new PageSource(_cache, overlay);
        using RowView? resolved = RowResolver.Resolve(source, _d, objectRow, out TraversalFailure? failure);
        if (resolved is not { } row)
        {
            work.Fail($"MSysObjects row {objectRow} cannot be read: {failure?.Predicate ?? "deleted"}");
            return false;
        }
        if (row.Data != row.Root)
        {
            work.Fail($"MSysObjects row {objectRow} is an overflow row: rewriting it is not recorded");
            return false;
        }
        ReadOnlySpan<byte> body = row.Body;
        if (!RowEnvelope.TryOpen(body, _d, out RowEnvelope envelope, out string? envFailure))
        {
            work.Fail($"MSysObjects row {objectRow}: {envFailure}");
            return false;
        }
        if (envelope.ColumnCount != objects.MaxColumns)
        {
            work.Fail($"MSysObjects row {objectRow} records {envelope.ColumnCount} of {objects.MaxColumns} columns");
            return false;
        }

        byte[] blob = explicitNames is null
            ? PropertyBlob.Encode(propMaps)
            : PropertyBlob.Encode(explicitNames, propMaps);
        if (refuse65ByteBlob && blob.Length == LongValuePlan.InlinePayloadMax + 1)
        {
            work.Fail("table property blob is 65 bytes (64 is inline and 66 is a single-row LVAL page; 65 bytes is not recorded: qualified.md r-q37 Open)");
            return false;
        }
        if (blob.Length > LongValuePlan.SingleRowPayloadMax)
        {
            if (!allowTwoPageChain && !allowMultiPageChain && !allowSingleRowToChain)
            {
                work.Fail($"table property blob ({blob.Length} bytes) exceeds single-row LVAL limit ({LongValuePlan.SingleRowPayloadMax}): chained MSysObjects.LvProp is not recorded");
                return false;
            }
            if (blob.Length <= LongValuePlan.ChainChunkPayloadMax)
            {
                work.Fail($"table property blob ({blob.Length} bytes) falls in the unrecorded single-page chain band ({LongValuePlan.SingleRowPayloadMax + 1}..{LongValuePlan.ChainChunkPayloadMax} bytes: evidence/r-q37-valrule-put)");
                return false;
            }
            if (!allowMultiPageChain && blob.Length > LongValuePlan.ChainChunkPayloadMax * 2)
            {
                work.Fail($"table property blob ({blob.Length} bytes) requires three or more chained LVAL pages (> {LongValuePlan.ChainChunkPayloadMax * 2} bytes): three-or-more-page chained MSysObjects.LvProp is not recorded (qualified.md r-q37 Open)");
                return false;
            }
        }

        int dateUpdateOrdinal = Ordinal(objects, "DateUpdate");
        int lvPropOrdinal = Ordinal(objects, "LvProp");
        ColumnDescriptor lvPropCol = objects.Columns[lvPropOrdinal];
        int knownFixedEnd = objects.KnownFixedEnd(envelope.ColumnCount, _d);

        LongValuePlan? oldPlan = null;
        FieldRead oldLvRead = envelope.ReadField(lvPropCol, knownFixedEnd);
        if (oldLvRead.Outcome == FieldOutcome.Malformed)
        {
            work.Fail($"MSysObjects.LvProp of row {objectRow}: {oldLvRead.Failure}");
            return false;
        }
        if (oldLvRead.Outcome == FieldOutcome.Bytes)
        {
            if (LongValuePlan.Inspect(body[oldLvRead.Start..oldLvRead.End], out string? planFailure) is not { } inspected)
            {
                work.Fail($"MSysObjects.LvProp of row {objectRow}: {planFailure}");
                return false;
            }
            oldPlan = inspected;
        }

        byte[] newLvPropField;
        if (blob.Length <= LongValuePlan.InlinePayloadMax)
        {
            if (oldPlan is { Form: LongValueForm.Chain })
            {
                work.Fail("replacing an existing chained MSysObjects.LvProp is not recorded (qualified.md r-q37 Open: long-rule-replace-chained-accdb page 48 vs 47)");
                return false;
            }
            if (oldPlan is { Form: LongValueForm.SingleRow } shrinkSingle)
            {
                if (!allowShrinkToInline)
                {
                    work.Fail($"MSysObjects.LvProp shrinking from {oldPlan.Form} to inline is not recorded");
                    return false;
                }
                if (objects.LongValueMaps.FirstOrDefault(m => m.PhysicalNumber == lvPropCol.PhysicalNumber) is not { } lvMaps)
                {
                    work.Fail("MSysObjects TableDef names no long-value maps for LvProp");
                    return false;
                }
                uint oldPage = shrinkSingle.First.Page;
                byte oldSlot = shrinkSingle.First.Row;
                using PagePin? oldPin = source.Pin(oldPage).Pin;
                if (oldPin is null)
                {
                    work.Fail($"MSysObjects.LvProp LVAL page {oldPage} could not be pinned");
                    return false;
                }
                byte[] oldCopy = oldPin.Bytes.ToArray();
                if (!DataPages.TryDeleteSlot(oldCopy, oldSlot, _d, out string? delFailure, lval: true))
                {
                    work.Fail($"MSysObjects.LvProp LVAL page {oldPage} slot {oldSlot}: {delFailure}");
                    return false;
                }
                if (DataPages.IsEmpty(oldCopy, _d, lval: true))
                {
                    if (!allocator.CanFree(overlay, oldPage, out string? freeFailure))
                    {
                        work.Fail(freeFailure!);
                        return false;
                    }
                    if (!work.Apply(new PageEdit(oldPage, new LvalDeleteAndReleaseDelta(oldSlot, _d), PageRole.Data))
                        || !ApplyMapBit(work, overlay, lvMaps.OwnedMap, oldPage, member: false, out _)
                        || !ApplyMapBit(work, overlay, lvMaps.FreeMap, oldPage, member: false, out _))
                    {
                        return false;
                    }
                    releasedAtClose.Add(oldPage);
                }
                else if (!work.Apply(new PageEdit(oldPage, new LvalDeleteDelta(oldSlot, _d), PageRole.Data)))
                {
                    return false;
                }
            }
            else if (oldPlan is { Form: not LongValueForm.Inline })
            {
                work.Fail($"MSysObjects.LvProp shrinking from {oldPlan.Form} to inline is not recorded");
                return false;
            }
            newLvPropField = LongValuePlan.EncodeInline(blob);
        }
        else if (blob.Length <= LongValuePlan.SingleRowPayloadMax)
        {
            if (objects.LongValueMaps.FirstOrDefault(m => m.PhysicalNumber == lvPropCol.PhysicalNumber) is not { } lvMaps)
            {
                work.Fail("MSysObjects TableDef names no long-value maps for LvProp");
                return false;
            }
            int needed = blob.Length + _d.DataPage.SlotEntryBytes;
            int freshFree = (_d.PageSize - _d.DataPage.SlotBase) - needed;
            if ((allowShrinkToInline || allowSharedLvalPage) && freshFree < LvalFreeMapStaysAtOrAbove)
            {
                work.Fail($"MSysObjects.LvProp LVAL page would keep {freshFree} free bytes (< {LvalFreeMapStaysAtOrAbove}): leaving or uncertain MSysObjects.LvProp free map is not recorded");
                return false;
            }
            if (oldPlan is { Form: LongValueForm.SingleRow } single)
            {
                uint oldPage = single.First.Page;
                byte oldSlot = single.First.Row;
                uint? movedSharedPage = null;
                byte movedSharedSlot = 0;
                if (allowSharedLvalPage
                    && !TryFindSharedFreeLvalPage(work, source, overlay, lvMaps, blob, needed, oldPage, out movedSharedPage, out movedSharedSlot))
                {
                    return false;
                }
                using PagePin? oldPin = source.Pin(oldPage).Pin;
                if (oldPin is null)
                {
                    work.Fail($"MSysObjects.LvProp LVAL page {oldPage} could not be pinned");
                    return false;
                }
                if (movedSharedPage is { } lowerSharedPage)
                {
                    byte[] oldCopy = oldPin.Bytes.ToArray();
                    if (!DataPages.TryDeleteSlot(oldCopy, oldSlot, _d, out string? delFailure, lval: true))
                    {
                        work.Fail($"MSysObjects.LvProp LVAL page {oldPage} slot {oldSlot}: {delFailure}");
                        return false;
                    }
                    if (DataPages.IsEmpty(oldCopy, _d, lval: true))
                    {
                        if (!allocator.CanFree(overlay, oldPage, out string? freeFailure))
                        {
                            work.Fail(freeFailure!);
                            return false;
                        }
                        if (!work.Apply(new PageEdit(oldPage, new LvalDeleteAndReleaseDelta(oldSlot, _d), PageRole.Data))
                            || !ApplyMapBit(work, overlay, lvMaps.OwnedMap, oldPage, member: false, out _)
                            || !ApplyMapBit(work, overlay, lvMaps.FreeMap, oldPage, member: false, out _))
                        {
                            return false;
                        }
                        releasedAtClose.Add(oldPage);
                    }
                    else if (!work.Apply(new PageEdit(oldPage, new LvalDeleteDelta(oldSlot, _d), PageRole.Data)))
                    {
                        return false;
                    }
                    newLvPropField = LongValuePlan.EncodeReference(LongValueForm.SingleRow, (uint)blob.Length, new RowLocator(lowerSharedPage, movedSharedSlot), 0);
                }
                else
                {
                    int freeBytes = (int)_d.DataPage.FreeCount.Read(oldPin.Bytes);
                    int rowCount = (int)_d.DataPage.RowCount.Read(oldPin.Bytes);
                    if (freeBytes >= needed && rowCount < _d.DataPage.WriterSlotLimit)
                    {
                        if (allowShrinkToInline || allowSharedLvalPage)
                        {
                            byte[] dryCopy = oldPin.Bytes.ToArray();
                            if (!DataPages.TryAppendRow(dryCopy, blob, _d, out _, out string? dryFail, lval: true)
                                || !DataPages.TryDeleteSlot(dryCopy, oldSlot, _d, out dryFail, lval: true))
                            {
                                work.Fail($"MSysObjects.LvProp LVAL page {oldPage} dry-run update: {dryFail}");
                                return false;
                            }
                            int compactedFree = (int)_d.DataPage.FreeCount.Read(dryCopy);
                            if (compactedFree < LvalFreeMapStaysAtOrAbove)
                            {
                                work.Fail($"MSysObjects.LvProp LVAL page {oldPage} would keep {compactedFree} free bytes (< {LvalFreeMapStaysAtOrAbove}): leaving or uncertain MSysObjects.LvProp free map is not recorded");
                                return false;
                            }
                        }
                        // Fits beside oldSlot on oldPage: append at slot rowCount, then delete oldSlot (compacts live slot
                        // to the top of the page, leaving an unzeroed copy below it: dao-fields-5..20, dao-long30-24..25,
                        // r-q37-valrule-put).
                        byte newSlot = (byte)rowCount;
                        if (!work.Apply(new PageEdit(oldPage, new LvalAppendDelta(blob, newSlot, _d), PageRole.Data))
                            || !work.Apply(new PageEdit(oldPage, new LvalDeleteDelta(oldSlot, _d), PageRole.Data)))
                        {
                            return false;
                        }
                        newLvPropField = LongValuePlan.EncodeReference(LongValueForm.SingleRow, (uint)blob.Length, new RowLocator(oldPage, newSlot), 0);
                    }
                    else
                    {
                        // Spill to a new LVAL page (evidence/r-q28-schema-write-open/dao-long30-26, dao-long30-27;
                        // evidence/r-q37-valrule-put/long-rule-spill-lval-*):
                        // verify deleting oldSlot empties oldPage (a shared page with other live rows is not recorded).
                        byte[] oldCopy = oldPin.Bytes.ToArray();
                        if (!DataPages.TryDeleteSlot(oldCopy, oldSlot, _d, out string? delFailure, lval: true))
                        {
                            work.Fail($"MSysObjects.LvProp LVAL page {oldPage} slot {oldSlot}: {delFailure}");
                            return false;
                        }
                        if (!DataPages.IsEmpty(oldCopy, _d, lval: true))
                        {
                            work.Fail($"MSysObjects.LvProp LVAL page {oldPage} still holds other live slots after deleting slot {oldSlot}: spilling from a shared MSysObjects LVAL page is not recorded");
                            return false;
                        }
                        if (!allocator.CanFree(overlay, oldPage, out string? freeFailure))
                        {
                            work.Fail(freeFailure!);
                            return false;
                        }
                        if (!AllocateLvalPages(work, overlay, allocator, 1, useSessionExtentReservation, releasedAtClose, reservedExtentPages, out uint[] allocated))
                        {
                            return false;
                        }
                        uint newPage = allocated[0];
                        byte[] newLvalBytes = new byte[_d.PageSize];
                        DataPages.InitializeLval(newLvalBytes, stamp: 0, _d);
                        if (!DataPages.TryAppendRow(newLvalBytes, blob, _d, out byte newSlot, out string? appendFailure, lval: true))
                        {
                            work.Fail($"new MSysObjects.LvProp LVAL page {newPage}: {appendFailure}");
                            return false;
                        }
                        if (!work.Apply(new PageEdit(newPage, new WholePage(newLvalBytes), PageRole.Data))
                            || !work.Apply(new PageEdit(oldPage, new LvalDeleteAndReleaseDelta(oldSlot, _d), PageRole.Data))
                            || !ApplyMapBit(work, overlay, lvMaps.OwnedMap, oldPage, member: false, out _)
                            || !ApplyMapBit(work, overlay, lvMaps.FreeMap, oldPage, member: false, out _)
                            || !ApplyMapBit(work, overlay, lvMaps.OwnedMap, newPage, member: true, out _)
                            || !ApplyMapBit(work, overlay, lvMaps.FreeMap, newPage, member: true, out _))
                        {
                            return false;
                        }
                        releasedAtClose.Add(oldPage);
                        newLvPropField = LongValuePlan.EncodeReference(LongValueForm.SingleRow, (uint)blob.Length, new RowLocator(newPage, newSlot), 0);
                    }
                }
            }
            else if (oldPlan is null or { Form: LongValueForm.Inline })
            {
                uint? reusedLvalPage = null;
                byte reusedSlot = 0;
                if (allowSharedLvalPage)
                {
                    if (!TryFindSharedFreeLvalPage(work, source, overlay, lvMaps, blob, needed, maxPageExclusive: null, out reusedLvalPage, out reusedSlot))
                    {
                        return false;
                    }
                }
                else if (allowShrinkToInline)
                {
                    IReadOnlyList<uint>? freePages = UsageMaps.Pages(source, _d, lvMaps.FreeMap, _pageCount, out TraversalFailure? freeMapFailure);
                    if (freePages is null)
                    {
                        work.Fail($"MSysObjects.LvProp free map cannot be read: {freeMapFailure?.Predicate}");
                        return false;
                    }
                    if (freePages.Count > 0)
                    {
                        work.Fail($"MSysObjects.LvProp free map already holds {freePages.Count} page(s) ({string.Join(", ", freePages)}): sharing an MSysObjects.LvProp LVAL page with another table is not recorded (qualified.md r-q37 Open)");
                        return false;
                    }
                }

                if (reusedLvalPage is { } sharedPage)
                {
                    newLvPropField = LongValuePlan.EncodeReference(LongValueForm.SingleRow, (uint)blob.Length, new RowLocator(sharedPage, reusedSlot), 0);
                }
                else
                {
                    // First external LvProp write for this table or query (dao-fields-2-p6, dao-name-8-p6, dao-first8-2fields,
                    // lv-sql-notnull-8..64, r-q34-ddl-sweep/nn-two-cols-*, r-q37-valrule-put, r-q39-querydef-bytes).
                    if (!AllocateLvalPages(work, overlay, allocator, 1, useSessionExtentReservation && !deferExtentReservation, releasedAtClose, reservedExtentPages, out uint[] allocated))
                    {
                        return false;
                    }
                    uint newPage = allocated[0];
                    byte[] newLvalBytes = new byte[_d.PageSize];
                    DataPages.InitializeLval(newLvalBytes, stamp: 0, _d);
                    if (!DataPages.TryAppendRow(newLvalBytes, blob, _d, out byte newSlot, out string? appendFailure, lval: true))
                    {
                        work.Fail($"new MSysObjects.LvProp LVAL page {newPage}: {appendFailure}");
                        return false;
                    }
                    if (!work.Apply(new PageEdit(newPage, new WholePage(newLvalBytes), PageRole.Data))
                        || !ApplyMapBit(work, overlay, lvMaps.OwnedMap, newPage, member: true, out _)
                        || !ApplyMapBit(work, overlay, lvMaps.FreeMap, newPage, member: true, out _))
                    {
                        return false;
                    }
                    newLvPropField = LongValuePlan.EncodeReference(LongValueForm.SingleRow, (uint)blob.Length, new RowLocator(newPage, newSlot), 0);
                }
            }
            else if (oldPlan is { Form: LongValueForm.Chain } oldChain && allowMultiPageChain)
            {
                if (!WalkLvalChainPages(source, oldChain.First, _d, out List<uint> oldPages, out string? chainFail))
                {
                    work.Fail(chainFail!);
                    return false;
                }
                foreach (uint oldPage in oldPages)
                {
                    if (!ApplyMapBit(work, overlay, lvMaps.OwnedMap, oldPage, member: false, out _))
                    {
                        return false;
                    }
                    releasedAtClose.Add(oldPage);
                    retiredChainPages?.Add(oldPage);
                }
                if (!isExclusiveSession)
                {
                    // Shared Chain -> SingleRow (evidence/r-q59-ready-gate/create-accdb-properties-lvprop Session 5):
                    // lands on an existing FreeMap LVAL page and frees the leading reserved page bit on page 1.
                    if (!allowSharedLvalPage || !allocator.HasSessionReservedPages)
                    {
                        work.Fail("replacing a chained MSysObjects.LvProp by a single-row LVAL in a shared session without an active session extent reservation is not recorded (evidence/r-q59-ready-gate/create-accdb-properties-lvprop)");
                        return false;
                    }
                    if (!TryFindSharedFreeLvalPage(work, source, overlay, lvMaps, blob, needed, maxPageExclusive: null, out uint? sharedPage, out byte sharedSlot))
                    {
                        return false;
                    }
                    if (sharedPage is not { } targetPage)
                    {
                        work.Fail("replacing a chained MSysObjects.LvProp by a single-row LVAL that allocates a new page in a shared session is not recorded");
                        return false;
                    }
                    uint? releasedReserved = allocator.ReleaseFirstReservedPage();
                    if (releasedReserved is null)
                    {
                        work.Fail("shared Chain -> SingleRow MSysObjects.LvProp requires an active session reserved page");
                        return false;
                    }
                    if (allocator.Free(overlay, releasedReserved.Value, out string? freeReservedFail) is not { } freeReservedEdit)
                    {
                        work.Fail(freeReservedFail!);
                        return false;
                    }
                    if (!work.Apply(freeReservedEdit))
                    {
                        return false;
                    }
                    newLvPropField = LongValuePlan.EncodeReference(LongValueForm.SingleRow, (uint)blob.Length, new RowLocator(targetPage, sharedSlot), 0);
                }
                else
                {
                    // Exclusive Chain -> SingleRow (evidence/r-q59-ready-gate/create-accdb-properties-lvprop Sessions 2 & 4):
                    // bypasses existing FreeMap pages, skips firstFree, and writes a fresh SingleRow LVAL page.
                    if (!AllocateLvalPages(work, overlay, allocator, 1, useSessionExtentReservation: false, releasedAtClose, reservedExtentPages, out uint[] allocated, skipFirstFree: true))
                    {
                        return false;
                    }
                    uint newPage = allocated[0];
                    byte[] newLvalBytes = new byte[_d.PageSize];
                    DataPages.InitializeLval(newLvalBytes, stamp: 0, _d);
                    if (!DataPages.TryAppendRow(newLvalBytes, blob, _d, out byte newSlot, out string? appendFailure, lval: true))
                    {
                        work.Fail($"new MSysObjects.LvProp LVAL page {newPage}: {appendFailure}");
                        return false;
                    }
                    if (!work.Apply(new PageEdit(newPage, new WholePage(newLvalBytes), PageRole.Data))
                        || !ApplyMapBit(work, overlay, lvMaps.OwnedMap, newPage, member: true, out _)
                        || !ApplyMapBit(work, overlay, lvMaps.FreeMap, newPage, member: true, out _))
                    {
                        return false;
                    }
                    newLvPropField = LongValuePlan.EncodeReference(LongValueForm.SingleRow, (uint)blob.Length, new RowLocator(newPage, newSlot), 0);
                }
            }
            else
            {
                work.Fail($"replacing an existing {oldPlan.Form} MSysObjects.LvProp is not recorded (qualified.md r-q37 Open)");
                return false;
            }
        }
        else
        {
            if (objects.LongValueMaps.FirstOrDefault(m => m.PhysicalNumber == lvPropCol.PhysicalNumber) is not { } lvMaps)
            {
                work.Fail("MSysObjects TableDef names no long-value maps for LvProp");
                return false;
            }
            if (oldPlan is { Form: LongValueForm.Chain } oldChain)
            {
                if (!allowMultiPageChain)
                {
                    work.Fail("replacing an existing chained MSysObjects.LvProp is not recorded (qualified.md r-q37 Open: long-rule-replace-chained-accdb page 48 vs 47)");
                    return false;
                }
                if (!WalkLvalChainPages(source, oldChain.First, _d, out List<uint> oldPages, out string? chainFail))
                {
                    work.Fail(chainFail!);
                    return false;
                }
                foreach (uint oldPage in oldPages)
                {
                    if (!ApplyMapBit(work, overlay, lvMaps.OwnedMap, oldPage, member: false, out _))
                    {
                        return false;
                    }
                    releasedAtClose.Add(oldPage);
                    retiredChainPages?.Add(oldPage);
                }
            }
            else if (oldPlan is { Form: LongValueForm.SingleRow } oldSingle)
            {
                if (!allowSingleRowToChain)
                {
                    work.Fail("growing an existing single-row LVAL MSysObjects.LvProp into a chained blob is not recorded (evidence/r-q37-valrule-put)");
                    return false;
                }
                uint oldPage = oldSingle.First.Page;
                byte oldSlot = oldSingle.First.Row;
                using PagePin? oldPin = source.Pin(oldPage).Pin;
                if (oldPin is null)
                {
                    work.Fail($"MSysObjects.LvProp LVAL page {oldPage} could not be pinned");
                    return false;
                }
                byte[] oldCopy = oldPin.Bytes.ToArray();
                if (!DataPages.TryDeleteSlot(oldCopy, oldSlot, _d, out string? delFailure, lval: true))
                {
                    work.Fail($"MSysObjects.LvProp LVAL page {oldPage} slot {oldSlot}: {delFailure}");
                    return false;
                }
                if (!DataPages.IsEmpty(oldCopy, _d, lval: true))
                {
                    using PagePin? freeMapPin = source.Pin(lvMaps.FreeMap.Page).Pin;
                    if (freeMapPin is null)
                    {
                        work.Fail($"MSysObjects.LvProp FreeMap page {lvMaps.FreeMap.Page} could not be pinned");
                        return false;
                    }
                    if (!MapPages.TryInlineBit(freeMapPin.Bytes, lvMaps.FreeMap.Row, oldPage, _d, out int freeOff, out byte freeMask, out string? freeBitFailure))
                    {
                        work.Fail(freeBitFailure!);
                        return false;
                    }
                    if ((freeMapPin.Bytes[freeOff] & freeMask) == 0)
                    {
                        work.Fail($"MSysObjects.LvProp LVAL page {oldPage} still holds other live slots after deleting slot {oldSlot} and is not marked free in FreeMap: growing a non-free shared single-row MSysObjects LVAL page into a chain is not recorded");
                        return false;
                    }
                    if (!work.Apply(new PageEdit(oldPage, new LvalDeleteDelta(oldSlot, _d), PageRole.Data)))
                    {
                        return false;
                    }
                }
                else
                {
                    if (!allocator.CanFree(overlay, oldPage, out string? freeFailure))
                    {
                        work.Fail(freeFailure!);
                        return false;
                    }
                    if (!work.Apply(new PageEdit(oldPage, new LvalDeleteAndReleaseDelta(oldSlot, _d), PageRole.Data))
                        || !ApplyMapBit(work, overlay, lvMaps.OwnedMap, oldPage, member: false, out _)
                        || !ApplyMapBit(work, overlay, lvMaps.FreeMap, oldPage, member: false, out _))
                    {
                        return false;
                    }
                    releasedAtClose.Add(oldPage);
                }
            }
            int chunkMax = LongValuePlan.ChainChunkPayloadMax;
            int chainPagesCount = (blob.Length + chunkMax - 1) / chunkMax;
            if (!AllocateLvalPages(
                work,
                overlay,
                allocator,
                chainPagesCount,
                useSessionExtentReservation,
                releasedAtClose,
                reservedExtentPages,
                out uint[] pages,
                allowInteriorReserved: allowInteriorReservedPages,
                allowFreeInsideExtent: allowFreeInsideExtent || allowInteriorReservedPages || (allowSingleRowToChain && !isExclusiveSession),
                allowCrossByteWithinBlock: allowMultiPageChain || allowSingleRowToChain || allowInteriorReservedPages))
            {
                return false;
            }
            uint stamp = longValueTicks ?? unchecked((uint)Environment.TickCount);
            for (int i = 0; i < chainPagesCount; i++)
            {
                int start = i * chunkMax;
                int length = Math.Min(chunkMax, blob.Length - start);
                byte[] chunkRow = new byte[4 + length];
                if (i + 1 < chainPagesCount)
                {
                    new RowLocator(pages[i + 1], 0).Encode(chunkRow.AsSpan(0, 4));
                }
                blob.AsSpan(start, length).CopyTo(chunkRow.AsSpan(4));
                byte[] pageBytes = new byte[_d.PageSize];
                DataPages.InitializeLval(pageBytes, i == 0 ? stamp : 0, _d);
                if (!DataPages.TryAppendRow(pageBytes, chunkRow, _d, out _, out string? chunkFail, lval: true))
                {
                    work.Fail($"chained MSysObjects.LvProp LVAL page {pages[i]}: {chunkFail}");
                    return false;
                }
                if (!work.Apply(new PageEdit(pages[i], new WholePage(pageBytes), PageRole.Data))
                    || !ApplyMapBit(work, overlay, lvMaps.OwnedMap, pages[i], member: true, out _))
                {
                    return false;
                }
            }
            newLvPropField = LongValuePlan.EncodeReference(LongValueForm.Chain, (uint)blob.Length, new RowLocator(pages[0], 0), stamp);
        }

        // Re-encode the MSysObjects row preserving every column other than DateUpdate (when requested), Flags (when requested), and LvProp byte-for-byte.
        int flagsOrdinal = updatedFlags.HasValue ? Ordinal(objects, "Flags") : -1;
        var encodedFields = new EncodedField[objects.Columns.Count];
        for (int i = 0; i < objects.Columns.Count; i++)
        {
            if (updateDateUpdate && i == dateUpdateOrdinal)
            {
                byte[] dateBytes = new byte[8];
                BitConverter.TryWriteBytes(dateBytes, dateUpdateBits);
                encodedFields[i] = EncodedField.OfBytes(dateBytes);
            }
            else if (updatedFlags is int nextFlags && i == flagsOrdinal)
            {
                byte[] flagBytes = new byte[4];
                System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(flagBytes, nextFlags);
                encodedFields[i] = EncodedField.OfBytes(flagBytes);
            }
            else if (i == lvPropOrdinal)
            {
                encodedFields[i] = EncodedField.OfBytes(newLvPropField);
            }
            else
            {
                FieldRead read = envelope.ReadField(objects.Columns[i], knownFixedEnd);
                if (read.Outcome == FieldOutcome.Malformed)
                {
                    work.Fail($"MSysObjects.{objects.Columns[i].Name} of row {objectRow}: {read.Failure}");
                    return false;
                }
                encodedFields[i] = read.Outcome switch
                {
                    FieldOutcome.Null => EncodedField.Null,
                    FieldOutcome.Boolean => EncodedField.OfBoolean(read.Value),
                    FieldOutcome.Bytes => EncodedField.OfBytes(body[read.Start..read.End].ToArray()),
                    _ => default,
                };
            }
        }
        if (!RowEncoder.TryEncode(objects, encodedFields, _d, out byte[]? newRowBytes, out string? encodeFailure))
        {
            work.Fail($"MSysObjects row {objectRow}: {encodeFailure}");
            return false;
        }
        using (PagePin? objPagePin = source.Pin(objectRow.Page).Pin)
        {
            if (objPagePin is null)
            {
                work.Fail($"MSysObjects data page {objectRow.Page} could not be pinned");
                return false;
            }
            byte[] objPageCopy = objPagePin.Bytes.ToArray();
            if (!DataPages.TryReplaceRow(objPageCopy, objectRow.Row, newRowBytes!, _d, out string? replaceFailure))
            {
                work.Fail($"MSysObjects data page {objectRow.Page} has no room for the updated LvProp row ({newRowBytes!.Length} bytes): splitting an MSysObjects data page is not recorded (qualified.md r-q37 Open; {replaceFailure})");
                return false;
            }
        }
        return work.Apply(new PageEdit(objectRow.Page, new DataPageReplaceRowDelta(objectRow.Row, newRowBytes!, _d), PageRole.Data));
    }

    private bool TryFindSharedFreeLvalPage(
        Work work,
        PageSource source,
        PrivateOverlay overlay,
        LvalColumnMapSpec lvMaps,
        byte[] blob,
        int needed,
        uint? maxPageExclusive,
        out uint? reusedLvalPage,
        out byte reusedSlot)
    {
        reusedLvalPage = null;
        reusedSlot = 0;
        ulong currentExtent = PageAllocator.ExtentOf(_cache, _pageCount, overlay);
        IReadOnlyList<uint>? freePages = UsageMaps.Pages(source, _d, lvMaps.FreeMap, currentExtent, out TraversalFailure? freeMapFailure);
        if (freePages is null)
        {
            work.Fail($"MSysObjects.LvProp free map cannot be read: {freeMapFailure?.Predicate}");
            return false;
        }
        List<uint> lvalFree = [];
        List<(uint Page, int FreeBytes)> withRoom = [];
        foreach (uint candidate in freePages)
        {
            using PagePin? pin = source.Pin(candidate).Pin;
            if (pin is not null && DataPages.IsLvalPage(pin.Bytes, _d))
            {
                lvalFree.Add(candidate);
                int freeBytes = (int)_d.DataPage.FreeCount.Read(pin.Bytes);
                int rowCount = (int)_d.DataPage.RowCount.Read(pin.Bytes);
                if (freeBytes >= needed && rowCount < _d.DataPage.WriterSlotLimit)
                {
                    withRoom.Add((candidate, freeBytes));
                }
            }
        }
        if (withRoom.Count >= 2)
        {
            // evidence/r-q22-lv-open/lv-two-free-lower-looser-100, lv-two-free-lower-looser-250 & r-q59-ready-gate/create-accdb-properties-lvprop (99B):
            // payloads <= 250B select the lowest, loosest free-map page (withRoom[0]); > 250B remains unrecorded.
            bool lowerIsLooser = withRoom[0].Page == lvalFree[0];
            for (int i = 1; i < withRoom.Count && lowerIsLooser; i++)
            {
                if (withRoom[0].FreeBytes < withRoom[i].FreeBytes)
                {
                    lowerIsLooser = false;
                }
            }
            if (blob.Length > 250 || !lowerIsLooser)
            {
                work.Fail($"{withRoom.Count} MSysObjects.LvProp LVAL free-map pages have room ({string.Join(", ", withRoom.Select(p => $"page {p.Page}: {p.FreeBytes}B"))}): choosing among multiple free MSysObjects.LvProp LVAL pages is not recorded");
                return false;
            }
        }
        if (withRoom.Count >= 1)
        {
            uint candidate = withRoom[0].Page;
            if (candidate != lvalFree[0])
            {
                work.Fail($"MSysObjects.LvProp LVAL page {lvalFree[0]} lacks room and page {candidate} follows: walking past a full MSysObjects.LvProp LVAL page is not recorded");
                return false;
            }
            if (maxPageExclusive is { } limit && candidate >= limit)
            {
                return true;
            }
            using PagePin? pin = source.Pin(candidate).Pin;
            if (pin is null)
            {
                work.Fail($"MSysObjects.LvProp LVAL page {candidate} could not be pinned");
                return false;
            }
            byte[] copy = pin.Bytes.ToArray();
            if (!DataPages.TryAppendRow(copy, blob, _d, out byte appendedSlot, out string? appendFailure, lval: true))
            {
                work.Fail($"MSysObjects.LvProp LVAL page {candidate}: {appendFailure}");
                return false;
            }
            int remainingFree = (int)_d.DataPage.FreeCount.Read(copy);
            if (remainingFree < LvalFreeMapStaysAtOrAbove)
            {
                work.Fail($"MSysObjects.LvProp LVAL page {candidate} would keep {remainingFree} free bytes (< {LvalFreeMapStaysAtOrAbove}): leaving or uncertain MSysObjects.LvProp free map on a shared LVAL page is not recorded");
                return false;
            }
            if (!work.Apply(new PageEdit(candidate, new LvalAppendDelta(blob, appendedSlot, _d), PageRole.Data)))
            {
                return false;
            }
            reusedLvalPage = candidate;
            reusedSlot = appendedSlot;
            return true;
        }
        if (lvalFree.Count > 0 && maxPageExclusive is null)
        {
            work.Fail($"MSysObjects.LvProp LVAL free map holds {lvalFree.Count} full page(s): walking past a full MSysObjects.LvProp LVAL page is not recorded");
            return false;
        }
        return true;
    }

    private static bool WalkLvalChainPages(
        PageSource source,
        RowLocator first,
        FormatDescriptor d,
        out List<uint> pages,
        out string? failure)
    {
        pages = [];
        HashSet<uint> seen = [];
        RowLocator cur = first;
        while (cur.Page != 0)
        {
            if (!seen.Add(cur.Page))
            {
                failure = $"MSysObjects.LvProp LVAL chain loops back to page {cur.Page}";
                return false;
            }
            using PagePin? pin = source.Pin(cur.Page).Pin;
            if (pin is null || !DataPages.IsLvalPage(pin.Bytes, d))
            {
                failure = $"MSysObjects.LvProp LVAL chain page {cur.Page} is missing or not an LVAL page";
                return false;
            }
            if (DataPages.CheckedSlot(pin.Bytes, cur.Row, d, out string? rowFailure) is not { } slotView)
            {
                failure = $"MSysObjects.LvProp LVAL chain page {cur.Page} slot {cur.Row}: {rowFailure}";
                return false;
            }
            if (slotView.Deleted || slotView.Overflow)
            {
                failure = $"MSysObjects.LvProp LVAL chain page {cur.Page} slot {cur.Row} is deleted or overflow";
                return false;
            }
            if (slotView.End - slotView.Start < 4)
            {
                failure = $"MSysObjects.LvProp LVAL chain page {cur.Page} slot {cur.Row} holds {slotView.End - slotView.Start} bytes (< 4-byte link header)";
                return false;
            }
            pages.Add(cur.Page);
            cur = RowLocator.Decode(pin.Bytes.Slice(slotView.Start, 4));
        }
        failure = null;
        return true;
    }

    private static bool AllocateLvalPages(
        Work work,
        PrivateOverlay overlay,
        PageAllocator allocator,
        int count,
        bool useSessionExtentReservation,
        List<uint> releasedAtClose,
        List<uint>? reservedExtentPages,
        out uint[] pages,
        bool allowInteriorReserved = false,
        bool allowFreeInsideExtent = false,
        bool allowCrossByteWithinBlock = false,
        bool skipFirstFree = false)
    {
        pages = new uint[count];
        if (allocator.HasSessionReservedPages)
        {
            for (int i = 0; i < count; i++)
            {
                if (work.Allocate(allocator, skipFirstFree && i == 0, allowInteriorReserved, allowFreeInsideExtent) is not { } reservedOrSpilled)
                {
                    return false;
                }
                pages[i] = reservedOrSpilled;
            }
            return true;
        }
        uint firstFreeBefore = 0;
        byte[] globalMapBefore = [];
        if (useSessionExtentReservation)
        {
            if (!allocator.TryCaptureGlobalFreeMap(overlay, out firstFreeBefore, out globalMapBefore, out string? captureFailure, allowFreeInsideExtent))
            {
                work.Fail(captureFailure!);
                return false;
            }
        }
        for (int i = 0; i < count; i++)
        {
            if (work.Allocate(allocator, skipFirstFree && i == 0, allowInteriorReserved, allowFreeInsideExtent) is not { } allocated)
            {
                return false;
            }
            pages[i] = allocated;
        }
        if (useSessionExtentReservation)
        {
            List<PageEdit> reserveEdits = [];
            List<uint> reserved = [];
            if (!allocator.TryReserveExtent(firstFreeBefore, globalMapBefore, reserveEdits, reserved, out string? reserveFailure, allowCrossByteWithinBlock))
            {
                work.Fail(reserveFailure!);
                return false;
            }
            foreach (PageEdit edit in reserveEdits)
            {
                if (!work.Apply(edit))
                {
                    return false;
                }
            }
            reservedExtentPages?.AddRange(reserved);
            releasedAtClose.AddRange(reserved);
        }
        return true;
    }

    private bool ApplyMapBit(Work work, PrivateOverlay overlay, RowLocator map, uint page, bool member, out string? failure)
    {
        using PagePin? pin = new PageSource(_cache, overlay).Pin(map.Page).Pin;
        if (pin is null)
        {
            failure = $"map page {map.Page} could not be pinned";
            work.Fail(failure);
            return false;
        }
        if (!MapPages.TryInlineBit(pin.Bytes, map.Row, page, _d, out int offset, out byte mask, out failure))
        {
            work.Fail(failure!);
            return false;
        }
        if (((pin.Bytes[offset] & mask) != 0) == member)
        {
            failure = $"page {page} is {(member ? "already" : "not")} a member of the map at {map}";
            work.Fail(failure);
            return false;
        }
        return work.Apply(new PageEdit(map.Page, member ? new BitDelta(offset, mask, 0) : new BitDelta(offset, 0, mask), PageRole.Map));
    }

    private SchemaRefusal? PrepareCheckConstraintState(
        CatalogEntry entry,
        string constraintName,
        CheckConstraintExpression parsedExpr,
        bool isJet4Mdb,
        PrivateOverlay? overlay,
        ulong extent,
        out int nextId,
        out IReadOnlyList<string> explicitNames,
        out PropertyMap[] newPropMaps,
        out bool updatesExistingLvProp,
        out bool hadExistingCheckConstraints)
    {
        nextId = int.MinValue;
        explicitNames = [];
        newPropMaps = [];
        updatesExistingLvProp = false;
        hadExistingCheckConstraints = false;

        PrivateOverlay? effectiveOverlay = overlay ?? _overlay;
        var source = new PageSource(_cache, effectiveOverlay);
        if (CheckConstraintCatalog.Read(_cache, _d, _catalog, extent, out string? ccFailure, effectiveOverlay) is not { } existingChecks)
        {
            return new SchemaRefusal(null, ccFailure ?? "MSysObjects CHECK constraint catalog could not be read");
        }
        foreach (CheckConstraintCatalogEntry existing in existingChecks)
        {
            if (existing.NotAdmitted is not null)
            {
                return new SchemaRefusal(null, existing.NotAdmitted);
            }
        }

        TableDefinition objects = _catalog.ObjectTable;
        ColumnDescriptor idCol = objects.Columns[Ordinal(objects, "Id")];
        ColumnDescriptor parentCol = objects.Columns[Ordinal(objects, "ParentId")];
        ColumnDescriptor nameCol = objects.Columns[Ordinal(objects, "Name")];
        ColumnDescriptor lvPropCol = objects.Columns[Ordinal(objects, "LvProp")];

        int? maxNegativeId = null;
        List<TraversalFailure> objScanFailures = [];
        foreach (RowView row in RowResolver.Scan(source, _d, objects, extent, objScanFailures))
        {
            using (row)
            {
                NativeValue idVal = FieldDecoder.Read(row, objects, idCol, source, _d);
                if (idVal.Kind == NativeKind.Failed)
                {
                    return new SchemaRefusal(null, $"MSysObjects row {row.Root} Id: {idVal.Failure}");
                }
                if (idVal.Kind == NativeKind.Long)
                {
                    int id = (int)idVal.Integer;
                    if (id < 0 && (maxNegativeId is null || id > maxNegativeId.Value))
                    {
                        maxNegativeId = id;
                    }
                }
                NativeValue parentVal = FieldDecoder.Read(row, objects, parentCol, source, _d);
                if (parentVal.Kind == NativeKind.Failed)
                {
                    return new SchemaRefusal(null, $"MSysObjects row {row.Root} ParentId: {parentVal.Failure}");
                }
                if (parentVal.Kind == NativeKind.Long && (int)parentVal.Integer == CheckConstraintCatalog.RecordedParentId)
                {
                    NativeValue existingNameVal = FieldDecoder.Read(row, objects, nameCol, source, _d);
                    if (existingNameVal.Kind == NativeKind.Failed)
                    {
                        return new SchemaRefusal(null, $"MSysObjects row {row.Root} Name: {existingNameVal.Failure}");
                    }
                    if (existingNameVal.Kind == NativeKind.Text && existingNameVal.Text is { } existingName)
                    {
                        switch (FieldNameComparison.ConstraintNameLookupClashOf(existingName, constraintName, _sortOrder, out string? nameUndecided))
                        {
                            case FieldNameClash.Duplicate:
                                return new SchemaRefusal(null, $"CHECK constraint '{constraintName}' clashes with existing constraint '{existingName}' in MSysObjects (duplicate CHECK constraint refusal bytes are not recorded)");
                            case FieldNameClash.Undecided:
                                return new SchemaRefusal(null, nameUndecided);
                        }
                    }
                }
            }
        }
        if (objScanFailures.Count > 0)
        {
            return new SchemaRefusal(null, "MSysObjects scan: " + string.Join("; ", objScanFailures.Select(f => $"{f.At}: {f.Predicate}")));
        }
        if (maxNegativeId == -1)
        {
            return new SchemaRefusal(null, "MSysObjects negative Id range exhausted (0xFFFFFFFF)");
        }
        nextId = maxNegativeId is int maxNeg ? maxNeg + 1 : int.MinValue;

        // Inspect table's existing MSysObjects.LvProp (merge recorded ColumnValues/ObjectValues; refuse unrecorded shapes by name).
        if (!TryReadEditableObjectLvProp(
            entry.Root,
            $"table '{entry.Name}'",
            effectiveOverlay,
            allowChain: false,
            chainRefusalDetail: $"ALTER TABLE ADD CONSTRAINT CHECK on table '{entry.Name}' whose MSysObjects.LvProp has form Chain is not recorded (only Inline and SingleRow are recorded: evidence/r-q43-schema-lval-index/chk-lvprop-*)",
            out LongValuePlan? oldPlan,
            out PropertyBlob? decodedBlob,
            out _,
            out SchemaRefusal? lvRefusal))
        {
            return lvRefusal;
        }

        List<(string Name, string Expression)> pairs = [];
        List<string> names = [];
        List<PropertyMap> mergedMaps = [];
        int objectMapIndex = -1;
        int existingCheckPropIndex = -1;
        if (decodedBlob is not null)
        {
            HashSet<string> referencedNames = new(StringComparer.Ordinal);
            // Merge existing ColumnValues (Required, AllowZeroLength, ValidationRule/ValidationText) and ObjectValues
            // (ValidationRule, CheckConstraints) sections in stored order (evidence/r-q43-schema-lval-index/chk-lvprop-*).
            for (int i = 0; i < decodedBlob.Maps.Count; i++)
            {
                PropertyMap map = decodedBlob.Maps[i];
                if (map.Kind == PropertySectionKind.ColumnValues)
                {
                    if (objectMapIndex >= 0)
                    {
                        return new SchemaRefusal(null, $"ALTER TABLE ADD CONSTRAINT CHECK on table '{entry.Name}' whose MSysObjects.LvProp places ColumnValues after ObjectValues is not recorded (evidence/r-q43-schema-lval-index/chk-lvprop-*)");
                    }
                    foreach (StoredProperty prop in map.Properties)
                    {
                        referencedNames.Add(prop.Name);
                    }
                    mergedMaps.Add(map);
                }
                else if (map.Kind == PropertySectionKind.ObjectValues)
                {
                    if (map.MapName.Length != 0 || objectMapIndex >= 0)
                    {
                        return new SchemaRefusal(null, $"ALTER TABLE ADD CONSTRAINT CHECK on table '{entry.Name}' whose MSysObjects.LvProp holds multiple or named ObjectValues sections is not recorded");
                    }
                    objectMapIndex = mergedMaps.Count;
                    mergedMaps.Add(map);
                    for (int pi = 0; pi < map.Properties.Count; pi++)
                    {
                        StoredProperty prop = map.Properties[pi];
                        referencedNames.Add(prop.Name);
                        if (!string.Equals(prop.Name, "CheckConstraints", StringComparison.Ordinal))
                        {
                            if (isJet4Mdb)
                            {
                                return new SchemaRefusal(null, $"ALTER TABLE ADD CONSTRAINT CHECK on Jet 4 MDB table '{entry.Name}' whose MSysObjects.LvProp already holds ObjectValues property '{prop.Name}' is not recorded (only ACCDB is recorded: evidence/r-q43-schema-lval-index/chk-lvprop-table-valrule-accdb)");
                            }
                            continue;
                        }
                        if (existingCheckPropIndex >= 0 || prop.Flags != 0x01 || prop.NativeType != NativeTypes.Memo)
                        {
                            return new SchemaRefusal(null, $"ALTER TABLE ADD CONSTRAINT CHECK on table '{entry.Name}': existing CheckConstraints property shape (flags 0x{prop.Flags:X2}, type 0x{prop.NativeType:X2}) is not recorded");
                        }
                        if (!CheckConstraintsPayload.TryDecode(prop.Payload, out List<(string Name, string Expression)> existingPairs, out string? pairsFail))
                        {
                            return new SchemaRefusal(null, $"table '{entry.Name}' existing CheckConstraints property: {pairsFail}");
                        }
                        foreach ((string existingPairName, _) in existingPairs)
                        {
                            switch (FieldNameComparison.ConstraintNameLookupClashOf(existingPairName, constraintName, _sortOrder, out string? pairUndecided))
                            {
                                case FieldNameClash.Duplicate:
                                    return new SchemaRefusal(null, $"CHECK constraint '{constraintName}' clashes with existing CheckConstraints entry '{existingPairName}'");
                                case FieldNameClash.Undecided:
                                    return new SchemaRefusal(null, pairUndecided);
                            }
                        }
                        pairs.AddRange(existingPairs);
                        existingCheckPropIndex = pi;
                        hadExistingCheckConstraints = true;
                    }
                }
                else
                {
                    return new SchemaRefusal(null, $"ALTER TABLE ADD CONSTRAINT CHECK on table '{entry.Name}' whose MSysObjects.LvProp holds section kind {map.Kind} is not recorded");
                }
            }
            foreach (string dictName in decodedBlob.Names)
            {
                if (!referencedNames.Contains(dictName))
                {
                    return new SchemaRefusal(null, $"ALTER TABLE ADD CONSTRAINT CHECK on table '{entry.Name}' whose MSysObjects.LvProp dictionary holds unreferenced name '{dictName}' is not recorded (evidence/r-q43-schema-lval-index/chk-lvprop-*)");
                }
            }
            names.AddRange(decodedBlob.Names);
        }

        if (!names.Contains("CheckConstraints", StringComparer.Ordinal))
        {
            names.Add("CheckConstraints");
        }
        pairs.Add((constraintName, parsedExpr.Expression));
        byte[] payloadBytes = CheckConstraintsPayload.Encode(pairs);
        var checkProp = new StoredProperty("CheckConstraints", 0x01, NativeTypes.Memo, payloadBytes);
        if (objectMapIndex >= 0)
        {
            List<StoredProperty> objProps = [.. mergedMaps[objectMapIndex].Properties];
            if (existingCheckPropIndex >= 0)
            {
                objProps[existingCheckPropIndex] = checkProp;
            }
            else
            {
                objProps.Add(checkProp);
            }
            mergedMaps[objectMapIndex] = new PropertyMap(PropertySectionKind.ObjectValues, "", objProps);
        }
        else
        {
            mergedMaps.Add(new PropertyMap(PropertySectionKind.ObjectValues, "", [checkProp]));
        }
        explicitNames = names;
        newPropMaps = [.. mergedMaps];
        byte[] newBlob = PropertyBlob.Encode(explicitNames, newPropMaps);
        if (newBlob.Length <= LongValuePlan.InlinePayloadMax)
        {
            return new SchemaRefusal(null, $"CheckConstraints property blob ({newBlob.Length} bytes) fits inline (<= {LongValuePlan.InlinePayloadMax}): inline CheckConstraints LvProp is not recorded");
        }
        if (newBlob.Length > LongValuePlan.SingleRowPayloadMax)
        {
            return new SchemaRefusal(null, $"CheckConstraints property blob ({newBlob.Length} bytes) exceeds single-row LVAL limit ({LongValuePlan.SingleRowPayloadMax}): chained MSysObjects.LvProp is not recorded");
        }

        if (objects.LongValueMaps.FirstOrDefault(m => m.PhysicalNumber == lvPropCol.PhysicalNumber) is not { } lvMaps)
        {
            return new SchemaRefusal(null, "MSysObjects TableDef names no long-value maps for LvProp");
        }
        if (oldPlan is null or { Form: LongValueForm.Inline })
        {
            IReadOnlyList<uint>? freePages = UsageMaps.Pages(source, _d, lvMaps.FreeMap, extent, out TraversalFailure? freeMapFailure);
            if (freePages is null)
            {
                return new SchemaRefusal(null, $"MSysObjects.LvProp free map cannot be read: {freeMapFailure?.Predicate}");
            }
            if (freePages.Count > 0)
            {
                return new SchemaRefusal(null, $"MSysObjects.LvProp free map already holds {freePages.Count} page(s) ({string.Join(", ", freePages)}): sharing an MSysObjects.LvProp LVAL page with another table is not recorded");
            }
            int freeAfter = (_d.PageSize - _d.DataPage.SlotBase) - (newBlob.Length + _d.DataPage.SlotEntryBytes);
            if (freeAfter < LvalFreeMapStaysAtOrAbove)
            {
                return new SchemaRefusal(null, $"MSysObjects.LvProp LVAL page for CheckConstraints would keep {freeAfter} free bytes (< {LvalFreeMapStaysAtOrAbove}): leaving or uncertain MSysObjects.LvProp free map is not recorded");
            }
            byte[]? page1 = PinCopy(source, _d.Map.GlobalMapPage);
            if (page1 is null)
            {
                return new SchemaRefusal(null, $"the global map page {_d.Map.GlobalMapPage} could not be pinned");
            }
            if (MapPages.InlinePages(page1, _d.Map.GlobalFreeSlot, _d, out string? globalFailure) is not { } globalFree || globalFree.Count < 1)
            {
                return new SchemaRefusal(null, "the global map: " + (globalFailure ?? "no free page available for MSysObjects.LvProp"));
            }
            uint allocatedPage = globalFree[0];
            if (allocatedPage >= InlineMapPageLimit)
            {
                return new SchemaRefusal(null, $"MSysObjects.LvProp allocation reaches page {allocatedPage} (>= {InlineMapPageLimit}): MSysObjects.LvProp inline map only covers pages < {InlineMapPageLimit}");
            }
            byte[]? ownedMapPage = PinCopy(source, lvMaps.OwnedMap.Page);
            byte[]? freeMapPage = lvMaps.FreeMap.Page == lvMaps.OwnedMap.Page ? ownedMapPage : PinCopy(source, lvMaps.FreeMap.Page);
            if (ownedMapPage is null || freeMapPage is null)
            {
                return new SchemaRefusal(null, $"MSysObjects.LvProp map page {lvMaps.OwnedMap.Page}/{lvMaps.FreeMap.Page} could not be pinned");
            }
            if (!MapPages.TryInlineBit(ownedMapPage, lvMaps.OwnedMap.Row, allocatedPage, _d, out _, out _, out string? ownedFail))
            {
                return new SchemaRefusal(null, $"MSysObjects.LvProp owned inline map cannot address page {allocatedPage}: {ownedFail}");
            }
            if (!MapPages.TryInlineBit(freeMapPage, lvMaps.FreeMap.Row, allocatedPage, _d, out _, out _, out string? freeFail))
            {
                return new SchemaRefusal(null, $"MSysObjects.LvProp free inline map cannot address page {allocatedPage}: {freeFail}");
            }
        }
        else
        {
            updatesExistingLvProp = true;
            uint oldPage = oldPlan.First.Page;
            byte oldSlot = oldPlan.First.Row;
            byte[]? oldPageCopy = PinCopy(source, oldPage);
            if (oldPageCopy is null)
            {
                return new SchemaRefusal(null, $"MSysObjects.LvProp LVAL page {oldPage} could not be pinned");
            }
            int freeBytes = (int)_d.DataPage.FreeCount.Read(oldPageCopy);
            int rowCount = (int)_d.DataPage.RowCount.Read(oldPageCopy);
            if (freeBytes < newBlob.Length + _d.DataPage.SlotEntryBytes || rowCount >= _d.DataPage.WriterSlotLimit)
            {
                return new SchemaRefusal(null, $"CheckConstraints property blob ({newBlob.Length} bytes) does not fit on existing MSysObjects.LvProp LVAL page {oldPage} ({freeBytes} free bytes, {rowCount} slots): spilling CheckConstraints LvProp to a second LVAL page is not recorded");
            }
            if (!DataPages.TryAppendRow(oldPageCopy, newBlob, _d, out _, out string? dryAppendFail, lval: true)
                || !DataPages.TryDeleteSlot(oldPageCopy, oldSlot, _d, out dryAppendFail, lval: true))
            {
                return new SchemaRefusal(null, $"MSysObjects.LvProp LVAL page {oldPage} dry-run update: {dryAppendFail}");
            }
            int compactedFree = (int)_d.DataPage.FreeCount.Read(oldPageCopy);
            if (compactedFree < LvalFreeMapStaysAtOrAbove)
            {
                return new SchemaRefusal(null, $"MSysObjects.LvProp LVAL page {oldPage} would keep {compactedFree} free bytes (< {LvalFreeMapStaysAtOrAbove}): leaving or uncertain MSysObjects.LvProp free map is not recorded");
            }
        }

        // ACE does not validate existing rows on ALTER TABLE ADD CONSTRAINT CHECK (r-q-cat-txn-lock/ii11-ado-check-constraint:
        // CK_V2 CHECK (V < 20) succeeds over existing V = 25, leaving the existing row stored and enforcing on later writes;
        // r-q34-ddl-sweep/alt-check-rows-accdb-ado and alt-check-rows-mdb-ado write the same catalog changes as empty tables).
        return null;
    }

    /// <summary>
    /// Encode a Latin-1 (<c>U+0001..U+00FF</c>) string as Jet 4 / ACE compressed UTF-16LE (<c>FF FE</c> followed by
    /// one byte per code unit) for Type 9 <c>MSysObjects.Database</c> and <c>Connect</c> inline Memo fields
    /// (evidence/r-q34-ddl-sweep/alt-check-empty-accdb-ado, alt-check-empty-mdb-ado, alt-check-rows-*, alt-check-two-*).
    /// Non-Latin-1 (&gt; U+00FF) or embedded NUL characters are refused by name.
    /// </summary>
    private static bool TryEncodeCompressedLatin1Text(string text, out byte[]? encoded, out string? failure)
    {
        encoded = null;
        failure = null;
        if (text.Length == 0)
        {
            failure = "empty compressed Memo text is not recorded";
            return false;
        }
        byte[] bytes = new byte[2 + text.Length];
        bytes[0] = 0xFF;
        bytes[1] = 0xFE;
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (ch == '\0' || ch > 0xFF)
            {
                failure = $"character U+{(int)ch:X4} at index {i} is outside the recorded compressed Latin-1 range (U+0001..U+00FF)";
                return false;
            }
            bytes[2 + i] = (byte)ch;
        }
        encoded = bytes;
        return true;
    }

    private CompiledChange CompileAddCheckConstraint(
        FileParticipant p,
        CatalogEntry entry,
        string constraintName,
        int nextId,
        byte[] databasePayload,
        byte[] connectPayload,
        IReadOnlyList<string> explicitNames,
        PropertyMap[] newPropMaps,
        ulong dateCreateBits,
        ulong dateUpdateBits,
        IReadOnlyList<uint> sessionReserved,
        out ulong extent)
    {
        extent = _pageCount;
        var work = new Work(p);
        var allocator = new PageAllocator(_cache, _d, _pageCount, sessionReserved);
        List<uint> releasedAtClose = [];
        // Update the table's MSysObjects row first (resizes/rewrites LvProp and DateUpdate) so the new Type 9 row
        // lands right below it on page 17, matching alt-check-empty-*, alt-check-two-accdb-ado, and chk-lvprop-* byte-for-byte.
        if (!ApplyObjectProperties(work, p.Overlay, allocator, entry.Root, newPropMaps, dateUpdateBits, releasedAtClose, explicitNames: explicitNames))
        {
            return work.NotWritten();
        }
        if (!InsertCheckConstraintObjectRow(work, p.Overlay, nextId, entry.Name, constraintName, databasePayload, connectPayload, dateCreateBits, dateUpdateBits))
        {
            return work.NotWritten();
        }
        extent = PageAllocator.ExtentOf(_cache, Math.Max(_pageCount, allocator.ExtentPages), p.Overlay);
        return work.Change(_cache, releasedAtClose, consumedReservedPages: allocator.ConsumedReservedPages);
    }

    private bool InsertCheckConstraintObjectRow(
        Work work,
        PrivateOverlay overlay,
        int id,
        string tableName,
        string constraintName,
        byte[] databasePayload,
        byte[] connectPayload,
        ulong dateCreateBits,
        ulong dateUpdateBits)
    {
        TableDefinition objects = _catalog.ObjectTable;
        var encoded = new EncodedField[objects.Columns.Count];
        Array.Fill(encoded, EncodedField.Null);

        static byte[] U16(short v) { byte[] b = new byte[2]; BitConverter.TryWriteBytes(b, v); return b; }
        static byte[] U32(int v) { byte[] b = new byte[4]; BitConverter.TryWriteBytes(b, v); return b; }
        static byte[] U64(ulong v) { byte[] b = new byte[8]; BitConverter.TryWriteBytes(b, v); return b; }

        encoded[Ordinal(objects, "Id")] = EncodedField.OfBytes(U32(id));
        encoded[Ordinal(objects, "ParentId")] = EncodedField.OfBytes(U32(CheckConstraintCatalog.RecordedParentId));
        encoded[Ordinal(objects, "Name")] = EncodedField.OfBytes(System.Text.Encoding.Unicode.GetBytes(constraintName));
        encoded[Ordinal(objects, "Type")] = EncodedField.OfBytes(U16(CheckConstraintCatalog.ObjectType));
        encoded[Ordinal(objects, "DateCreate")] = EncodedField.OfBytes(U64(dateCreateBits));
        encoded[Ordinal(objects, "DateUpdate")] = EncodedField.OfBytes(U64(dateUpdateBits));
        encoded[Ordinal(objects, "Flags")] = EncodedField.OfBytes(U32(CheckConstraintCatalog.RecordedFlags));
        encoded[Ordinal(objects, "Database")] = EncodedField.OfBytes(LongValuePlan.EncodeInline(databasePayload));
        encoded[Ordinal(objects, "Connect")] = EncodedField.OfBytes(LongValuePlan.EncodeInline(connectPayload));
        encoded[Ordinal(objects, "ForeignName")] = EncodedField.OfBytes(System.Text.Encoding.Unicode.GetBytes(tableName + "\0"));

        if (!RowEncoder.TryEncode(objects, encoded, _d, out byte[]? rowBytes, out string? encodeFailure))
        {
            work.Fail($"MSysObjects Type 9 row '{constraintName}': {encodeFailure}");
            return false;
        }

        var source = new PageSource(_cache, overlay);
        IReadOnlyList<uint>? freePages = UsageMaps.Pages(source, _d, objects.FreeMap, _pageCount, out TraversalFailure? freeFailure);
        if (freePages is null || freePages.Count != 1)
        {
            work.Fail($"MSysObjects free map has {(freePages is null ? freeFailure?.Predicate ?? "error" : $"{freePages.Count} pages")}: inserting Type 9 row into multi-page MSysObjects is not recorded");
            return false;
        }
        uint dataPage = freePages[0];
        using PagePin? dataPin = source.Pin(dataPage).Pin;
        if (dataPin is null)
        {
            work.Fail($"MSysObjects data page {dataPage} could not be pinned");
            return false;
        }
        byte[] dataCopy = dataPin.Bytes.ToArray();
        if (!DataPages.TryAppendRow(dataCopy, rowBytes!, _d, out byte expectedSlot, out string? appendFailure))
        {
            work.Fail($"MSysObjects data page {dataPage} cannot fit Type 9 row '{constraintName}': {appendFailure}");
            return false;
        }
        int remainingFree = (int)_d.DataPage.FreeCount.Read(dataCopy);
        if (remainingFree < LvalFreeMapStaysAtOrAbove)
        {
            work.Fail($"MSysObjects data page {dataPage} would keep {remainingFree} free bytes (< {LvalFreeMapStaysAtOrAbove}): MSysObjects FreeMap removal on CHECK insert is not recorded");
            return false;
        }
        if (!work.Apply(new PageEdit(dataPage, new DataPageAppendDelta(rowBytes!, expectedSlot, _d), PageRole.Data)))
        {
            return false;
        }
        RowId newRowId = new(dataPage, expectedSlot);

        int[] allPhys = [.. Enumerable.Range(0, objects.PhysicalIndexes.Count)];
        if (!work.Apply(new PageEdit(objects.FirstPage, new TableDefCountsDelta(1, autoNumberFloor: null, allPhys, _d), PageRole.Catalog)))
        {
            return false;
        }

        NativeValue[] indexedValues = new NativeValue[objects.Columns.Count];
        Array.Fill(indexedValues, NativeValue.Null);
        Set(objects, indexedValues, "Id", Long(id));
        Set(objects, indexedValues, "ParentId", Long(CheckConstraintCatalog.RecordedParentId));
        Set(objects, indexedValues, "Name", new NativeValue(NativeKind.Text) { Text = constraintName });

        foreach (PhysicalIndex pi in objects.PhysicalIndexes)
        {
            using PagePin? idxPin = source.Pin(pi.RootPage).Pin;
            if (idxPin is null)
            {
                work.Fail($"MSysObjects index page {pi.RootPage} could not be pinned");
                return false;
            }
            if (_d.DataPage.Kind.Read(idxPin.Bytes) != _d.IndexPage.LeafKind)
            {
                work.Fail($"MSysObjects index {pi.Number} root page {pi.RootPage} is not a leaf: multi-level MSysObjects index insert on CHECK is not recorded");
                return false;
            }
            var keyCols = new ColumnDescriptor[pi.Columns.Count];
            var keyVals = new NativeValue[pi.Columns.Count];
            for (int i = 0; i < pi.Columns.Count; i++)
            {
                int colIndex = -1;
                for (int c = 0; c < objects.Columns.Count; c++)
                {
                    if (objects.Columns[c].PhysicalNumber == pi.Columns[i].PhysicalNumber)
                    {
                        colIndex = c;
                        break;
                    }
                }
                if (colIndex < 0)
                {
                    work.Fail($"MSysObjects index {pi.Number} column physical number {pi.Columns[i].PhysicalNumber} not found");
                    return false;
                }
                keyCols[i] = objects.Columns[colIndex];
                keyVals[i] = indexedValues[colIndex];
            }
            byte[]? key = IndexEntryInsert.EncodeKey(keyCols, pi.Columns, keyVals, out string? keyFailure);
            if (key is null)
            {
                work.Fail($"MSysObjects index {pi.Number} key for '{constraintName}': {keyFailure}");
                return false;
            }
            byte[] entryBytes = IndexEntryInsert.EncodeEntry(key, newRowId);
            byte[] leafCopy = idxPin.Bytes.ToArray();
            if (!IndexEntryInsert.TryApply(leafCopy, entryBytes, _d, out string? leafFailure))
            {
                work.Fail($"MSysObjects index {pi.Number} page {pi.RootPage} cannot fit entry for '{constraintName}': {leafFailure}");
                return false;
            }
            if (!work.Apply(new PageEdit(pi.RootPage, new IndexEntryInsert(entryBytes, _d), PageRole.Index)))
            {
                return false;
            }
        }
        return true;
    }

    private sealed record PreparedForeignKey(
        CatalogEntry? ParentEntry,
        TableDefinition? ParentTable,
        TableDefSpec? ParentSpec,
        LogicalIndex? ParentTargetLogical,
        IReadOnlyList<string> ChildFieldNames,
        IReadOnlyList<string> ParentFieldNames,
        int NextRelationshipObjectId,
        TableDefinition RelationshipsTable,
        TableDefSpec? ChildSpec,
        byte ChildMapSlot,
        byte[]? PopulatedChildLeafBytes,
        uint EntryCount,
        uint UniqueEntryCount,
        uint? SharedChildPhysicalNumber = null,
        bool IsSelfRef = false);

    /// <summary>
    /// Re-encode a single-page TableDef and preserve any trailing bytes beyond the new stream terminator
    /// (<c>FF FF</c>) from <paramref name="priorPage"/>, matching ACE's in-place overwrite when a TableDef
    /// shrinks or rewrites over previously vacated tail bytes
    /// (<c>evidence/r-q47-bigint-expr-edges/reldel-plain-*</c>, <c>reldel-cascades-*</c>, <c>rel-multi-parent-*</c>).
    /// </summary>
    private byte[] EncodeTableDefPreservingTail(TableDefSpec spec, ReadOnlySpan<byte> priorPage)
    {
        byte[] page = new byte[_d.PageSize];
        int end = TableDefEncoder.Encode(page, spec, _d);
        // ACE writes a 10-byte LVAL-map terminator (FF FF + 8 zero bytes) at the end of the TableDef stream
        // and leaves prior bytes from (end + 8) onward untouched when a TableDef shrinks in place
        // (evidence/r-q47-bigint-expr-edges/reldel-plain-*, reldel-cascades-*, rel-multi-parent-*).
        int tailStart = end + 8;
        if (tailStart < priorPage.Length)
        {
            priorPage[tailStart..].CopyTo(page.AsSpan(tailStart));
        }
        return page;
    }

    private bool LiveTableDefMatchesStored(ReadOnlySpan<byte> stored, TableDefSpec spec)
    {
        byte[] reenc = new byte[_d.PageSize];
        int end = TableDefEncoder.Encode(reenc, spec, _d);
        return stored.Length == _d.PageSize && stored[..end].SequenceEqual(reenc.AsSpan(0, end));
    }

    private static uint LowestUnusedLogicalIndexId(IReadOnlyList<LogicalIndexSpec> logicals, uint? alsoUsed = null)
    {
        for (uint candidate = 0; candidate < 32; candidate++)
        {
            if (candidate == alsoUsed)
            {
                continue;
            }
            bool taken = false;
            for (int i = 0; i < logicals.Count; i++)
            {
                if (logicals[i].LogicalNumber == candidate)
                {
                    taken = true;
                    break;
                }
            }
            if (!taken)
            {
                return candidate;
            }
        }
        throw new InvalidOperationException("Logical index count exceeds ACE limit 32.");
    }

    /// <summary>
    /// Pre-commit validation for attaching a FOREIGN KEY / DAO Relation (shared by <see cref="CreateTable"/> and
    /// <see cref="AddForeignKey"/>; evidence/r-q34-ddl-sweep/fk-*, alt-fk-*; evidence/r-q46-dao-ddl-multi/rel-*;
    /// evidence/r-q47-bigint-expr-edges/rel-*).
    /// </summary>
    private SchemaRefusal? PrepareForeignKeyState(
        string childTableName,
        TableDefinition? childTable,
        IReadOnlyList<(string Name, byte TypeCode, bool IsAutoNumber)> childColumns,
        NewForeignKey fk,
        bool isAlterTable,
        SchemaRoute route,
        out PreparedForeignKey? prepared,
        IReadOnlyList<NewIndex>? createTableIndexes = null)
    {
        prepared = null;
        bool isDao = route == SchemaRoute.Dao;
        bool isJet4Mdb = IsJet4Mdb(PinCopy(0) ?? []);
        if (!isDao && (fk.Unique || fk.DontEnforce || (fk.OnUpdateCascade && route != SchemaRoute.Ado)))
        {
            return new SchemaRefusal(null, $"FOREIGN KEY '{fk.Name}' with UpdateCascade/Unique/DontEnforce on {route} route is not recorded (UpdateCascade is recorded on DAO and ADO; Unique/DontEnforce on DAO only)");
        }
        if (fk.DontEnforce && (fk.Unique || fk.OnUpdateCascade || fk.OnDeleteCascade))
        {
            return new SchemaRefusal(null, $"DAO Relation '{fk.Name}' combining dbRelationDontEnforce with Unique or Cascade attributes is not recorded");
        }
        if (fk.Unique && (fk.OnUpdateCascade || fk.OnDeleteCascade))
        {
            return new SchemaRefusal(null, $"DAO Relation '{fk.Name}' combining dbRelationUnique with Cascade attributes is not recorded");
        }
        if (fk.OnDeleteCascade && !isDao)
        {
            if (route != SchemaRoute.Ado)
            {
                return new SchemaRefusal(null, $"FOREIGN KEY '{fk.Name}' with ON DELETE CASCADE on {route} route is not written (DAO fails 3289 without writing; ADO is recorded in evidence/r-q34-ddl-sweep/fk-cascade-*-ado and evidence/r-q81-ready-gate/alter-table-add-fk-text-column-accdb)");
            }
        }
        if (isAlterTable && route == SchemaRoute.Ado && (!fk.OnDeleteCascade || isJet4Mdb))
        {
            return new SchemaRefusal(null, $"ALTER TABLE ADD CONSTRAINT FOREIGN KEY '{fk.Name}' on ADO route without ON DELETE CASCADE or on Jet 4 MDB is not recorded (evidence/r-q81-ready-gate/alter-table-add-fk-text-column-accdb)");
        }
        if (!IsValidName(fk.Name))
        {
            return new SchemaRefusal(null, $"FOREIGN KEY constraint name '{fk.Name}' is invalid");
        }
        if (!SupportsLogicalIndexNameSortOrder())
        {
            return new SchemaRefusal(null, $"FOREIGN KEY '{fk.Name}' under sort order {_sortOrder}: logical index name sort order is recorded only for General (1033/0, 1033/1) and supported LocaleTextKeys sort orders (FMT1-INDEX-ENUM)");
        }
        if (isAlterTable && !isDao && (fk.Fields.Count is < 1 or > 2 || (fk.Fields.Count == 2 && route != SchemaRoute.Sql)))
        {
            return new SchemaRefusal(null, $"ALTER TABLE ADD CONSTRAINT FOREIGN KEY '{fk.Name}' with {fk.Fields.Count} column(s) is not recorded on {route} route (r-q34 records 1-col ACCDB/MDB; r-q59/r-q60 record 2-col SQL ACCDB/MDB)");
        }
        if (fk.Fields.Count is < 1 or > 2)
        {
            return new SchemaRefusal(null, $"FOREIGN KEY '{fk.Name}' with {fk.Fields.Count} column(s) is not recorded (1-2 columns are recorded)");
        }
        if (fk.ReferencedFields.Count != fk.Fields.Count)
        {
            return new SchemaRefusal(null, $"FOREIGN KEY '{fk.Name}' column count ({fk.Fields.Count}) does not match referenced column count ({fk.ReferencedFields.Count})");
        }
        bool isSelfRef = CatalogRelationshipContext.NamesEqual(childTableName, fk.ReferencedTable);
        if (!fk.DontEnforce
            && !CanCompareLogicalIndexName(fk.Name)
            && !(isDao && !isSelfRef && CanCompareHyphenatedDaoFkNameAgainstExisting(fk.Name, childTable)))
        {
            return new SchemaRefusal(null, $"FOREIGN KEY name '{fk.Name}': logical index name sort order is recorded only for ASCII [A-Za-z0-9_] names under supported sort orders (FMT1-INDEX-ENUM Open)");
        }
        if (isSelfRef && !isDao && route != SchemaRoute.Sql)
        {
            return new SchemaRefusal(null, $"self-referencing FOREIGN KEY '{fk.Name}' on table '{childTableName}' is not recorded on {route} route (evidence/r-q47-bigint-expr-edges/rel-selfref-unique-* records DAO route; evidence/r-q77-lab-ready-gate/compactor-complex-self-fk-insert-select-and-group-expr 354891b4ce.a1 records SQL route)");
        }

        string[] childColNames = [.. childColumns.Select(c => c.Name)];
        List<string> canonicalChildCols = new(fk.Fields.Count);
        List<(string Name, byte TypeCode, bool IsAutoNumber)> matchedChildCols = new(fk.Fields.Count);
        foreach (string childCol in fk.Fields)
        {
            if (!TryMatchFieldName(childCol, canonicalChildCols, out int seenIdx, out string? dupUndecided))
            {
                return new SchemaRefusal(null, dupUndecided);
            }
            if (seenIdx >= 0)
            {
                return new SchemaRefusal(null, $"FOREIGN KEY '{fk.Name}' repeats child column '{childCol}'");
            }
            if (!TryMatchFieldName(childCol, childColNames, out int matchedIdx, out string? lookupUndecided) || matchedIdx < 0)
            {
                return new SchemaRefusal(null, lookupUndecided ?? $"FOREIGN KEY '{fk.Name}' names child column '{childCol}', which table '{childTableName}' does not have");
            }
            if (!isDao)
            {
                byte tc = childColumns[matchedIdx].TypeCode;
                bool isRecordedAlterType = isAlterTable
                    && !isSelfRef
                    && fk.Fields.Count == 1
                    && !isJet4Mdb
                    && (route == SchemaRoute.Ado
                        ? tc == NativeTypes.Text
                        : tc is NativeTypes.Text or NativeTypes.Integer or NativeTypes.Guid);
                if (childColumns[matchedIdx].IsAutoNumber
                    || (tc != NativeTypes.Long && !isRecordedAlterType)
                    || (isAlterTable && route == SchemaRoute.Ado && (tc != NativeTypes.Text || isSelfRef)))
                {
                    return new SchemaRefusal(null, $"FOREIGN KEY '{fk.Name}' on {(childColumns[matchedIdx].IsAutoNumber ? "Counter" : $"native type 0x{tc:X2}")} column '{childColumns[matchedIdx].Name}' on {route} route is not recorded (evidence/r-q34-ddl-sweep/fk-*, alt-fk-* and evidence/r-q81-ready-gate/alter-table-add-fk-text-column-accdb)");
                }
            }
            canonicalChildCols.Add(childColumns[matchedIdx].Name);
            matchedChildCols.Add(childColumns[matchedIdx]);
        }

        CatalogEntry? parentEntry = null;
        TableDefinition? parentTable = null;
        if (!(isSelfRef && childTable is null))
        {
            if (FindTable(fk.ReferencedTable) is not { } foundParentEntry)
            {
                return new SchemaRefusal(null, $"FOREIGN KEY '{fk.Name}' references table '{fk.ReferencedTable}', which the catalog does not list");
            }
            if (Table(foundParentEntry, out string? parentFailure) is not { } foundParentTable)
            {
                return new SchemaRefusal(null, parentFailure);
            }
            parentEntry = foundParentEntry;
            parentTable = foundParentTable;
        }

        if (SystemTable("MSysRelationships", out string? relTableFailure) is not { } relationshipsTable)
        {
            return new SchemaRefusal(null, relTableFailure);
        }
        if (SystemTable("MSysACEs", out string? acesFailure) is null)
        {
            return new SchemaRefusal(null, acesFailure);
        }
        if (RelationshipCatalog.Read(_cache, _d, _catalog, _pageCount, out string? relReadFailure, _overlay) is not { } existingRelationships)
        {
            return new SchemaRefusal(null, $"MSysRelationships could not be read: {relReadFailure}");
        }
        foreach (Relationship rel in existingRelationships)
        {
            switch (FieldNameComparison.ConstraintNameLookupClashOf(rel.Name, fk.Name, _sortOrder, out string? relNameUndecided))
            {
                case FieldNameClash.Duplicate:
                    return isDao
                        ? new SchemaRefusal(3012, null)
                        : new SchemaRefusal(null, $"FOREIGN KEY '{fk.Name}' clashes with existing relationship '{rel.Name}' in MSysRelationships");
                case FieldNameClash.Undecided:
                    return new SchemaRefusal(null, relNameUndecided);
            }
        }

        TableDefinition objects = _catalog.ObjectTable;
        ColumnDescriptor idCol = objects.Columns[Ordinal(objects, "Id")];
        ColumnDescriptor parentCol = objects.Columns[Ordinal(objects, "ParentId")];
        ColumnDescriptor nameCol = objects.Columns[Ordinal(objects, "Name")];
        ColumnDescriptor typeCol = objects.Columns[Ordinal(objects, "Type")];
        bool foundRelationshipsContainer = false;
        int? maxNegativeId = null;
        List<TraversalFailure> objScanFailures = [];
        var objSource = new PageSource(_cache, _overlay);
        foreach (RowView row in RowResolver.Scan(objSource, _d, objects, _pageCount, objScanFailures))
        {
            using (row)
            {
                NativeValue idVal = FieldDecoder.Read(row, objects, idCol, objSource, _d);
                if (idVal.Kind == NativeKind.Failed)
                {
                    return new SchemaRefusal(null, $"MSysObjects row {row.Root} Id: {idVal.Failure}");
                }
                if (idVal.Kind == NativeKind.Long)
                {
                    int id = (int)idVal.Integer;
                    if (id == RelationshipsContainerId)
                    {
                        NativeValue typeVal = FieldDecoder.Read(row, objects, typeCol, objSource, _d);
                        if (typeVal.Kind == NativeKind.Integer && typeVal.Integer == 3)
                        {
                            foundRelationshipsContainer = true;
                        }
                    }
                    if (id < 0 && (maxNegativeId is null || id > maxNegativeId.Value))
                    {
                        maxNegativeId = id;
                    }
                }
                NativeValue parentVal = FieldDecoder.Read(row, objects, parentCol, objSource, _d);
                if (parentVal.Kind == NativeKind.Failed)
                {
                    return new SchemaRefusal(null, $"MSysObjects row {row.Root} ParentId: {parentVal.Failure}");
                }
                if (parentVal.Kind == NativeKind.Long && (int)parentVal.Integer == RelationshipsContainerId)
                {
                    NativeValue existingNameVal = FieldDecoder.Read(row, objects, nameCol, objSource, _d);
                    if (existingNameVal.Kind == NativeKind.Failed)
                    {
                        return new SchemaRefusal(null, $"MSysObjects row {row.Root} Name: {existingNameVal.Failure}");
                    }
                    if (existingNameVal.Kind == NativeKind.Text && existingNameVal.Text is { } existingName)
                    {
                        switch (FieldNameComparison.ConstraintNameLookupClashOf(existingName, fk.Name, _sortOrder, out string? nameUndecided))
                        {
                            case FieldNameClash.Duplicate:
                                return isDao
                                    ? new SchemaRefusal(3012, null)
                                    : new SchemaRefusal(null, $"FOREIGN KEY '{fk.Name}' clashes with existing object '{existingName}' in MSysObjects under Relationships container");
                            case FieldNameClash.Undecided:
                                return new SchemaRefusal(null, nameUndecided);
                        }
                    }
                }
            }
        }
        if (objScanFailures.Count > 0)
        {
            return new SchemaRefusal(null, "MSysObjects scan: " + string.Join("; ", objScanFailures.Select(f => $"{f.At}: {f.Predicate}")));
        }
        if (!foundRelationshipsContainer)
        {
            return new SchemaRefusal(null, "MSysObjects has no Relationships container (Id 0x0F000003, Type 3)");
        }
        if (maxNegativeId == -1)
        {
            return new SchemaRefusal(null, "MSysObjects negative Id range exhausted (0xFFFFFFFF)");
        }
        // evidence/r-q47-bigint-expr-edges/rel-multi-parent-accdb, rel-multi-parent-mdb,
        // evidence/r-q54-excl-ddl-ix-cmd/second-fk-negid-and-lvalchild-accdb, r-q54-excl-ddl-ix-cmd/second-fk-negid-and-lvalchild-mdb:
        // MSysObjects Type 8 negative IDs step from 0x80000000 by maxNegativeId + 1 without reusing deleted IDs.
        // If no live negative-Id row exists but MSysRelationships already owns a data page (meaning a sole/highest
        // relation was previously deleted), refuse because reuse of 0x80000000 is not recorded.
        if (maxNegativeId is null
            && PinCopy(relationshipsTable.OwnedMap.Page) is { } relOwnedMapPage
            && MapPages.InlinePages(relOwnedMapPage, relationshipsTable.OwnedMap.Row, _d, out _) is { Count: > 0 })
        {
            return new SchemaRefusal(null, "adding a FOREIGN KEY / Relation after deleting the sole/highest Relation (negative MSysObjects.Id reuse after deletion is not recorded; evidence/r-q47-bigint-expr-edges/rel-multi-parent-* deletes a middle relation only)");
        }
        int nextId = maxNegativeId is int maxNeg ? maxNeg + 1 : int.MinValue;

        if (isSelfRef && childTable is null)
        {
            NewIndex? createPk = createTableIndexes?.FirstOrDefault(static ix => ix.PrimaryKey);
            if (createPk is null || createPk.Fields.Count != fk.ReferencedFields.Count)
            {
                return new SchemaRefusal(null, $"self-referencing CREATE TABLE FOREIGN KEY '{fk.Name}' on '{childTableName}' requires a matching PRIMARY KEY");
            }
            int initialIndexCount = createTableIndexes!.Count;
            if (initialIndexCount + 2 > 32)
            {
                return new SchemaRefusal(null, $"table '{childTableName}' logical index count exceeds ACE limit 32");
            }
            List<string> selfParentCols = new(createPk.Fields.Count);
            for (int i = 0; i < fk.ReferencedFields.Count; i++)
            {
                FieldNameClash clash = FieldNameLookupClashOf(createPk.Fields[i], fk.ReferencedFields[i], _sortOrder, out string? refUndecided);
                if (clash == FieldNameClash.Undecided)
                {
                    return new SchemaRefusal(null, refUndecided);
                }
                if (clash != FieldNameClash.Duplicate)
                {
                    return new SchemaRefusal(null, $"self-referencing FOREIGN KEY '{fk.Name}' references ({string.Join(", ", fk.ReferencedFields)}), which does not match PRIMARY KEY '{createPk.Name}'");
                }
                if (!TryMatchFieldName(createPk.Fields[i], childColNames, out int pColIdx, out string? pLookupUndecided) || pColIdx < 0)
                {
                    return new SchemaRefusal(null, pLookupUndecided ?? $"PRIMARY KEY column '{createPk.Fields[i]}' not found on '{childTableName}'");
                }
                if (childColumns[pColIdx].TypeCode != NativeTypes.Long)
                {
                    return new SchemaRefusal(null, $"self-referencing FOREIGN KEY '{fk.Name}' on column '{childColumns[pColIdx].Name}' of native type 0x{childColumns[pColIdx].TypeCode:X2} is not recorded");
                }
                selfParentCols.Add(childColumns[pColIdx].Name);
            }
            foreach (string childCol in canonicalChildCols)
            {
                foreach (string pkField in createPk.Fields)
                {
                    if (FieldNameLookupClashOf(childCol, pkField, _sortOrder, out string? pkOverlapUndecided) == FieldNameClash.Undecided)
                    {
                        return new SchemaRefusal(null, pkOverlapUndecided);
                    }
                    if (FieldNameLookupClashOf(childCol, pkField, _sortOrder, out _) == FieldNameClash.Duplicate)
                    {
                        return new SchemaRefusal(null, $"self-referencing 1-to-1 FOREIGN KEY '{fk.Name}' overlapping PRIMARY KEY '{createPk.Name}' in CREATE TABLE is not recorded");
                    }
                }
            }
            prepared = new PreparedForeignKey(
                ParentEntry: null,
                ParentTable: null,
                ParentSpec: null,
                ParentTargetLogical: null,
                canonicalChildCols,
                selfParentCols,
                nextId,
                relationshipsTable,
                ChildSpec: null,
                ChildMapSlot: 0,
                PopulatedChildLeafBytes: null,
                EntryCount: 0,
                UniqueEntryCount: 0,
                SharedChildPhysicalNumber: null,
                IsSelfRef: true);
            return null;
        }

        CatalogEntry resolvedParentEntry = parentEntry!;
        TableDefinition resolvedParentTable = parentTable!;

        // dbRelationDontEnforce (2): writes only MSysObjects Type 8 + 2 MSysACEs + MSysRelationships (grbit=2),
        // leaving parent & child TDEFs and DateUpdate 0 bytes changed and bypassing 3368/3201 (rel-noenforce-*, rel-mismatch-3368-*).
        if (fk.DontEnforce)
        {
            if (fk.Fields.Count > 1)
            {
                return new SchemaRefusal(null, $"compound ({fk.Fields.Count}-column) DAO Relation '{fk.Name}' with dbRelationDontEnforce is not recorded");
            }
            if (IsJet4Mdb(PinCopy(0) ?? []) && relationshipsTable.RowCount > 0)
            {
                return new SchemaRefusal(null, $"Jet 4 MDB DAO Relation '{fk.Name}' with dbRelationDontEnforce when MSysRelationships is already non-empty is not recorded (evidence/r-q47-bigint-expr-edges/rel-mismatch-3368-mdb records empty MSysRelationships; non-empty ACCDB is recorded in r-cat-1b/create-rel)");
            }
            string[] parentColNames = [.. resolvedParentTable.Columns.Select(c => c.Name)];
            List<string> canonicalDontEnforceParentCols = new(fk.ReferencedFields.Count);
            foreach (string refField in fk.ReferencedFields)
            {
                if (!TryMatchFieldName(refField, parentColNames, out int pIdx, out string? pUndecided) || pIdx < 0)
                {
                    return new SchemaRefusal(null, pUndecided ?? $"DAO Relation '{fk.Name}' names parent column '{refField}', which table '{resolvedParentEntry.Name}' does not have");
                }
                canonicalDontEnforceParentCols.Add(resolvedParentTable.Columns[pIdx].Name);
            }
            prepared = new PreparedForeignKey(
                resolvedParentEntry,
                resolvedParentTable,
                ParentSpec: null,
                ParentTargetLogical: null,
                canonicalChildCols,
                canonicalDontEnforceParentCols,
                nextId,
                relationshipsTable,
                ChildSpec: null,
                ChildMapSlot: 0,
                PopulatedChildLeafBytes: null,
                EntryCount: 0,
                UniqueEntryCount: 0,
                SharedChildPhysicalNumber: null,
                IsSelfRef: isSelfRef);
            return null;
        }

        if (TableDefEncoder.SpecOf(resolvedParentTable, out string? parentSpecFailure) is not { } parentSpec)
        {
            return new SchemaRefusal(null, $"parent table '{resolvedParentEntry.Name}' TableDef: {parentSpecFailure}");
        }
        if (PinCopy(resolvedParentTable.FirstPage) is not { } parentStored || !LiveTableDefMatchesStored(parentStored, parentSpec))
        {
            return new SchemaRefusal(null, $"parent table '{resolvedParentEntry.Name}' TableDef page {resolvedParentTable.FirstPage} holds bytes its re-encoding does not reproduce: rewriting it would lose them (R-PRESERVE-1)");
        }
        int parentExtraLogicals = isSelfRef ? 2 : 1;
        if (resolvedParentTable.LogicalIndexes.Count + parentExtraLogicals > 32)
        {
            return new SchemaRefusal(null, $"parent table '{resolvedParentEntry.Name}' already has {resolvedParentTable.LogicalIndexes.Count} logical indexes (ACE limit 32)");
        }
        int parentIdxCount = resolvedParentTable.LogicalIndexes.Count;
        for (int i = 0; i < parentIdxCount; i++)
        {
            LogicalIndex li = resolvedParentTable.LogicalIndexes[i];
            if (!CanCompareLogicalIndexName(li.Name) && !li.Name.StartsWith(".r", StringComparison.Ordinal))
            {
                return new SchemaRefusal(null, $"parent table '{resolvedParentEntry.Name}' logical index '{li.Name}': logical index name sort order is recorded only for ASCII [A-Za-z0-9_] names under supported sort orders");
            }
            if (i > 0 && CompareLogicalIndexNames(resolvedParentTable.LogicalIndexes[i - 1].Name, li.Name) >= 0)
            {
                return new SchemaRefusal(null, $"parent table '{resolvedParentEntry.Name}' logical indexes '{resolvedParentTable.LogicalIndexes[i - 1].Name}' and '{li.Name}' are not in expected logical index name order");
            }
        }

        // Match parent target index: PRIMARY KEY on SQL/ADO, or PRIMARY KEY / UNIQUE index on DAO
        // (evidence/r-q47-bigint-expr-edges/rel-mismatch-3368-*: UX_P_S on P.S TEXT(10)).
        LogicalIndex? parentTargetLogical = null;
        PhysicalIndex? parentTargetPhys = null;
        List<ColumnDescriptor> matchedParentCols = [];
        foreach (LogicalIndex li in resolvedParentTable.LogicalIndexes)
        {
            bool isPk = li.IndexType == _d.IndexDescriptor.PrimaryKeyType;
            if (!isPk && (!isDao || li.IndexType != 0))
            {
                continue;
            }
            if (resolvedParentTable.PhysicalOf(li) is not { } phys)
            {
                continue;
            }
            if (!isPk && (phys.Flags & UniqueIndexFlag) == 0)
            {
                continue;
            }
            if (phys.Columns.Count != fk.ReferencedFields.Count)
            {
                continue;
            }
            bool allMatch = true;
            List<ColumnDescriptor> cols = new(fk.ReferencedFields.Count);
            for (int i = 0; i < fk.ReferencedFields.Count; i++)
            {
                IndexColumn ic = phys.Columns[i];
                if (!ic.Ascending)
                {
                    allMatch = false;
                    break;
                }
                ColumnDescriptor? pc = resolvedParentTable.Columns.FirstOrDefault(c => c.PhysicalNumber == ic.PhysicalNumber);
                if (pc is null)
                {
                    allMatch = false;
                    break;
                }
                FieldNameClash clash = FieldNameLookupClashOf(pc.Name, fk.ReferencedFields[i], _sortOrder, out string? refUndecided);
                if (clash == FieldNameClash.Undecided)
                {
                    return new SchemaRefusal(null, refUndecided);
                }
                if (clash != FieldNameClash.Duplicate)
                {
                    allMatch = false;
                    break;
                }
                cols.Add(pc);
            }
            if (allMatch)
            {
                parentTargetLogical = li;
                parentTargetPhys = phys;
                matchedParentCols = cols;
                if (isPk)
                {
                    break;
                }
            }
        }
        if (parentTargetLogical is null || parentTargetPhys is null)
        {
            return new SchemaRefusal(null, $"FOREIGN KEY '{fk.Name}' references parent table '{resolvedParentEntry.Name}' ({string.Join(", ", fk.ReferencedFields)}), which has no matching {(isDao ? "PRIMARY KEY or UNIQUE" : "PRIMARY KEY")} index");
        }

        List<string> canonicalParentCols = new(matchedParentCols.Count);
        for (int i = 0; i < matchedParentCols.Count; i++)
        {
            ColumnDescriptor pCol = matchedParentCols[i];
            (string Name, byte TypeCode, bool IsAutoNumber) cCol = matchedChildCols[i];
            if (pCol.TypeCode != cCol.TypeCode)
            {
                if (isDao)
                {
                    // evidence/r-q47-bigint-expr-edges/rel-mismatch-3368-accdb, rel-mismatch-3368-mdb:
                    // enforced cross-type mismatch (Long->Text/Short/Double/GUID) fails 3368.
                    return new SchemaRefusal(3368, null);
                }
                return new SchemaRefusal(null, $"FOREIGN KEY '{fk.Name}' parent column '{pCol.Name}' (0x{pCol.TypeCode:X2}) does not match child column '{cCol.Name}' (0x{cCol.TypeCode:X2})");
            }
            bool isRecordedNonDaoAlterType = !isDao
                && isAlterTable
                && fk.Fields.Count == 1
                && !isJet4Mdb
                && (route == SchemaRoute.Ado
                    ? pCol.TypeCode == NativeTypes.Text
                    : pCol.TypeCode is NativeTypes.Text or NativeTypes.Integer or NativeTypes.Guid);
            if (pCol.TypeCode != NativeTypes.Long && !isRecordedNonDaoAlterType && (!isDao || pCol.TypeCode != NativeTypes.Text))
            {
                return new SchemaRefusal(null, $"FOREIGN KEY '{fk.Name}' on column '{pCol.Name}' of native type 0x{pCol.TypeCode:X2} is not recorded (Long{(isDao ? " and Text" : ", or single-column ACCDB ALTER TABLE Text/Short/Guid")} columns are recorded)");
            }
            if (cCol.IsAutoNumber)
            {
                return new SchemaRefusal(null, $"FOREIGN KEY '{fk.Name}' on Counter child column '{cCol.Name}' is not recorded");
            }
            if (isDao && fk.Fields.Count > 1)
            {
                if (fk.Fields.Count != 2 || IsJet4Mdb(PinCopy(0) ?? []) || fk.Unique || fk.OnUpdateCascade || fk.OnDeleteCascade || isSelfRef || pCol.TypeCode != NativeTypes.Long)
                {
                    return new SchemaRefusal(null, $"compound ({fk.Fields.Count}-column) DAO Relation '{fk.Name}' with non-plain options, non-Long column, self-ref, or on Jet 4 MDB is not recorded (only plain 2-column Long ACCDB is recorded in evidence/r-q46-dao-ddl-multi/rel-compound-accdb and r-cat-1b/create-rel)");
                }
            }
            if (isDao && pCol.TypeCode == NativeTypes.Text)
            {
                if (fk.Fields.Count != 1 || fk.Unique || fk.OnUpdateCascade || fk.OnDeleteCascade || isSelfRef || (childTable is not null && childTable.RowCount > 0))
                {
                    return new SchemaRefusal(null, $"DAO Text Relation '{fk.Name}' on a populated child table or with cascades/Unique/self-ref/compound columns is not recorded (evidence/r-q47-bigint-expr-edges/rel-mismatch-3368-* records empty plain 1-col Text only)");
                }
            }
            canonicalParentCols.Add(pCol.Name);
        }

        int maxSinglePage = _d.PageSize - _d.TableDef.ContinuationDataOffset;
        byte updateAction = fk.OnUpdateCascade ? ForeignKeyUpdateActionCascade : ForeignKeyUpdateActionNone;
        byte deleteAction = fk.OnDeleteCascade ? ForeignKeyDeleteActionCascade : ForeignKeyDeleteActionNone;
        if (!isSelfRef)
        {
            uint previewParentLogicalId = LowestUnusedLogicalIndexId(parentSpec.LogicalIndexes);
            if (previewParentLogicalId >= 26)
            {
                return new SchemaRefusal(null, $"parent table '{resolvedParentEntry.Name}' logical index id {previewParentLogicalId} exceeds recorded '.rA'..'.rZ' parent relationship naming (evidence/r-q47-bigint-expr-edges/rel-multi-parent-*)");
            }
            TableDefSpec sizedParentSpec = WithParentRelationshipIndex(
                parentSpec,
                ParentRelationshipIndexName(previewParentLogicalId),
                previewParentLogicalId,
                (uint)parentTargetLogical.PhysicalNumber,
                childFkLogicalNumber: 0,
                childTdefPage: 0,
                updateAction,
                deleteAction);
            int parentEncodedLen = EncodedTableDefLength(sizedParentSpec);
            if (parentEncodedLen > maxSinglePage)
            {
                return new SchemaRefusal(null, $"parent table '{resolvedParentEntry.Name}' TableDef with '{ParentRelationshipIndexName(previewParentLogicalId)}' needs {parentEncodedLen} bytes, exceeding one single-page TableDef ({maxSinglePage} bytes)");
            }
        }

        TableDefSpec? childSpec = null;
        byte childMapSlot = 0;
        byte[]? populatedLeafBytes = null;
        uint entryCount = 0;
        uint uniqueEntryCount = 0;
        uint? sharedChildPhysicalNumber = null;
        if (childTable is not null)
        {
            if (fk.Unique && childTable.RowCount > 0)
            {
                return new SchemaRefusal(null, $"DAO Relation '{fk.Name}' with dbRelationUnique on populated child table '{childTableName}' is not recorded (qualified.md r-q47 Open)");
            }
            if (isSelfRef && childTable.RowCount > 0
                && (!isDao || fk.Unique || fk.OnUpdateCascade || fk.Fields.Count != 1 || matchedChildCols[0].TypeCode != NativeTypes.Long))
            {
                return new SchemaRefusal(null, $"self-referencing DAO Relation '{fk.Name}' on populated table '{childTableName}' is not recorded (evidence/r-q47-bigint-expr-edges/rel-selfref-unique-* records empty Node; r-def-cat-txn/cat-rel-self-reference-* records populated 1-col Long plain/delete-cascade)");
            }

            if (!isDao)
            {
                // evidence/r-q81-ready-gate/alter-table-add-fk-text-column-accdb (032a4b69bb.a1 calls 25, 44, 45, 68, 69, 70):
                // non-Long (Text/Short/Guid) and ADO ALTER TABLE ADD CONSTRAINT FOREIGN KEY are recorded only on empty, non-self-ref
                // child tables whose FK column does not overlap the child PRIMARY KEY.
                bool isR81AlterShape = isAlterTable && (route == SchemaRoute.Ado || matchedChildCols[0].TypeCode != NativeTypes.Long);
                if (isR81AlterShape && childTable.RowCount > 0)
                {
                    return new SchemaRefusal(null, $"ALTER TABLE ADD CONSTRAINT FOREIGN KEY '{fk.Name}' on populated child table '{childTableName}' ({route} route / native type 0x{matchedChildCols[0].TypeCode:X2}) is not recorded (evidence/r-q81-ready-gate/alter-table-add-fk-text-column-accdb records empty child tables)");
                }
                // evidence/r-q54-excl-ddl-ix-cmd/second-fk-negid-and-lvalchild-accdb, r-q54-excl-ddl-ix-cmd/second-fk-negid-and-lvalchild-mdb (after-fk4-alter-lval-dao),
                // evidence/r-q77-lab-ready-gate/compactor-complex-self-fk-insert-select-and-group-expr (354891b4ce.a1 calls 121-137):
                // child table must hold exactly one single-column PRIMARY KEY plus any FK indexes (PK-overlapping 1-to-1 FK creates a separate 0x80 physical FK index).
                int pkCount = 0;
                ColumnDescriptor? pkCol = null;
                foreach (LogicalIndex li in childTable.LogicalIndexes)
                {
                    if (li.IndexType == _d.IndexDescriptor.PrimaryKeyType
                        && childTable.PhysicalOf(li) is { } pkPhys
                        && pkPhys.Columns.Count == 1)
                    {
                        pkCount++;
                        pkCol = childTable.Columns.FirstOrDefault(col => col.PhysicalNumber == pkPhys.Columns[0].PhysicalNumber);
                    }
                    else if (li.IndexType != _d.IndexDescriptor.ForeignKeyType)
                    {
                        return new SchemaRefusal(null, $"ALTER TABLE ADD CONSTRAINT FOREIGN KEY '{fk.Name}' on child table '{childTableName}' with non-FK secondary index '{li.Name}' is not recorded");
                    }
                }
                if (pkCount != 1)
                {
                    return new SchemaRefusal(null, $"ALTER TABLE ADD CONSTRAINT FOREIGN KEY '{fk.Name}' on child table '{childTableName}' without a single-column PRIMARY KEY is not recorded");
                }
                if ((isSelfRef || isR81AlterShape) && pkCol is not null && canonicalChildCols.Any(c => FieldNameLookupClashOf(c, pkCol.Name, _sortOrder, out _) == FieldNameClash.Duplicate))
                {
                    return new SchemaRefusal(null, $"{(isSelfRef ? "self-referencing " : "")}1-to-1 FOREIGN KEY '{fk.Name}' overlapping PRIMARY KEY on '{childTableName}' is not recorded");
                }
                if (childTable.LogicalIndexes.Count + 1 > 32)
                {
                    return new SchemaRefusal(null, $"child table '{childTableName}' already has {childTable.LogicalIndexes.Count} logical indexes (ACE limit 32)");
                }
                for (int i = 0; i < childTable.LogicalIndexes.Count; i++)
                {
                    LogicalIndex li = childTable.LogicalIndexes[i];
                    if (!CanCompareLogicalIndexName(li.Name) && !li.Name.StartsWith(".r", StringComparison.Ordinal))
                    {
                        return new SchemaRefusal(null, $"child table '{childTableName}' logical index '{li.Name}': logical index name sort order is recorded only for ASCII [A-Za-z0-9_] names under supported sort orders");
                    }
                    if (i > 0 && CompareLogicalIndexNames(childTable.LogicalIndexes[i - 1].Name, li.Name) >= 0)
                    {
                        return new SchemaRefusal(null, $"child table '{childTableName}' logical indexes '{childTable.LogicalIndexes[i - 1].Name}' and '{li.Name}' are not in expected logical index name order");
                    }
                    switch (FieldNameComparison.ConstraintNameLookupClashOf(li.Name, fk.Name, _sortOrder, out string? clashUndecided))
                    {
                        case FieldNameClash.Duplicate:
                            return new SchemaRefusal(null, $"FOREIGN KEY '{fk.Name}' clashes with existing logical index '{li.Name}' on '{childTableName}'");
                        case FieldNameClash.Undecided:
                            return new SchemaRefusal(null, clashUndecided);
                    }
                }
            }
            else
            {
                // DAO child table may already hold PK, UNIQUE, non-unique, or prior FK/relationship logical indexes
                // (evidence/r-q47-bigint-expr-edges/rel-selfref-unique-*: Node, C1, C2).
                int childExtraLogicals = isSelfRef ? 2 : 1;
                if (childTable.LogicalIndexes.Count + childExtraLogicals > 32)
                {
                    return new SchemaRefusal(null, $"child table '{childTableName}' already has {childTable.LogicalIndexes.Count} logical indexes (ACE limit 32)");
                }
                for (int i = 0; i < childTable.LogicalIndexes.Count; i++)
                {
                    LogicalIndex li = childTable.LogicalIndexes[i];
                    if (!CanCompareLogicalIndexName(li.Name) && !li.Name.StartsWith(".r", StringComparison.Ordinal))
                    {
                        return new SchemaRefusal(null, $"child table '{childTableName}' logical index '{li.Name}': logical index name sort order is recorded only for ASCII [A-Za-z0-9_] names under supported sort orders");
                    }
                    if (i > 0 && CompareLogicalIndexNames(childTable.LogicalIndexes[i - 1].Name, li.Name) >= 0)
                    {
                        return new SchemaRefusal(null, $"child table '{childTableName}' logical indexes '{childTable.LogicalIndexes[i - 1].Name}' and '{li.Name}' are not in expected logical index name order");
                    }
                    switch (FieldNameComparison.ConstraintNameLookupClashOf(li.Name, fk.Name, _sortOrder, out string? clashUndecided))
                    {
                        case FieldNameClash.Duplicate:
                            return new SchemaRefusal(null, $"DAO Relation '{fk.Name}' clashes with existing logical index '{li.Name}' on '{childTableName}'");
                        case FieldNameClash.Undecided:
                            return new SchemaRefusal(null, clashUndecided);
                    }
                }
                if (fk.Unique)
                {
                    // evidence/r-q47-bigint-expr-edges/rel-selfref-unique-accdb, rel-selfref-unique-mdb:
                    // dbRelationUnique shares an existing physical index ONLY if its flags == 0x81 (UNIQUE, non-PK,
                    // non-DisallowNull, non-IgnoreNull) and its columns match canonicalChildCols ascending (C2 UX_C2_PID).
                    // PK (0x89 on C1) and non-unique (0x80 on Node) allocate a NEW 0x81 physical index.
                    byte exactUniqueFlags = (byte)(PlainIndexFlags | UniqueIndexFlag);
                    foreach (PhysicalIndex pi in childTable.PhysicalIndexes)
                    {
                        if (pi.Flags != exactUniqueFlags || pi.Columns.Count != canonicalChildCols.Count)
                        {
                            continue;
                        }
                        bool matches = true;
                        for (int ci = 0; ci < pi.Columns.Count; ci++)
                        {
                            if (!pi.Columns[ci].Ascending)
                            {
                                matches = false;
                                break;
                            }
                            ColumnDescriptor? col = childTable.Columns.FirstOrDefault(c => c.PhysicalNumber == pi.Columns[ci].PhysicalNumber);
                            if (col is null || !string.Equals(col.Name, canonicalChildCols[ci], StringComparison.Ordinal))
                            {
                                matches = false;
                                break;
                            }
                        }
                        if (matches)
                        {
                            sharedChildPhysicalNumber = (uint)pi.Number;
                            break;
                        }
                    }
                }
            }

            TableDefSpec decodedChildSpec;
            if (isSelfRef)
            {
                decodedChildSpec = parentSpec;
            }
            else
            {
                if (TableDefEncoder.SpecOf(childTable, out string? childSpecFailure) is not { } decoded)
                {
                    return new SchemaRefusal(null, $"{childTableName}'s TableDef: {childSpecFailure}");
                }
                if (PinCopy(childTable.FirstPage) is not { } childStored || !LiveTableDefMatchesStored(childStored, decoded))
                {
                    return new SchemaRefusal(null, $"{childTableName}'s TableDef page {childTable.FirstPage} holds bytes its re-encoding does not reproduce: rewriting it would lose them (R-PRESERVE-1)");
                }
                decodedChildSpec = decoded;
            }

            if (sharedChildPhysicalNumber is null)
            {
                if (childTable.FreeMap.Page != childTable.OwnedMap.Page || PinCopy(childTable.OwnedMap.Page) is not { } mapPage)
                {
                    return new SchemaRefusal(null, $"{childTableName}'s maps are not on one readable map page");
                }
                ulong mapRowCount = _d.DataPage.RowCount.Read(mapPage);
                if (childTable.OwnedMap.Row != 0 || childTable.FreeMap.Row != 1 || mapRowCount >= MaxSinglePageMaps)
                {
                    return new SchemaRefusal(null, $"{childTableName}'s map page holds {mapRowCount} maps (must be below {MaxSinglePageMaps})");
                }
                if (_d.DataPage.Owner.Read(mapPage) != 0)
                {
                    return new SchemaRefusal(null, $"{childTableName}'s map page {childTable.OwnedMap.Page} has owner {_d.DataPage.Owner.Read(mapPage)}, expected 0");
                }
                byte[] mapDryRun = mapPage.ToArray();
                if (!DataPages.TryAppendRow(mapDryRun, MapDeclaration.EncodeInline(0, [0], _d), _d, out byte drySlot, out string? mapAppendFailure))
                {
                    return new SchemaRefusal(null, $"{childTableName}'s map page {childTable.OwnedMap.Page} cannot append FK map slot: {mapAppendFailure}");
                }
                childMapSlot = drySlot;

                var fkIndexShape = new NewIndex(fk.Name, canonicalChildCols, PrimaryKey: false, Unique: fk.Unique);
                if (childTable.RowCount > 0
                    && VerifyChildRowsExistInParent(childTable, canonicalChildCols, resolvedParentEntry.Name, resolvedParentTable, parentTargetLogical, fk.Name, route) is { } orphanRefusal)
                {
                    return orphanRefusal;
                }
                if (!BuildIndexLeaf(childTable, fkIndexShape, out populatedLeafBytes, out entryCount, out uniqueEntryCount, out _, out _, out _, out string? buildFailure))
                {
                    return new SchemaRefusal(null, buildFailure);
                }
            }

            uint previewChildLogicalId = LowestUnusedLogicalIndexId(decodedChildSpec.LogicalIndexes);
            uint previewParentLogicalIdForChild = isSelfRef
                ? LowestUnusedLogicalIndexId(decodedChildSpec.LogicalIndexes, alsoUsed: previewChildLogicalId)
                : LowestUnusedLogicalIndexId(parentSpec.LogicalIndexes);
            if (previewParentLogicalIdForChild >= 26)
            {
                return new SchemaRefusal(null, $"parent table '{resolvedParentEntry.Name}' logical index id {previewParentLogicalIdForChild} exceeds recorded '.rA'..'.rZ' parent relationship naming (evidence/r-q47-bigint-expr-edges/rel-multi-parent-*)");
            }
            TableDefSpec sizedChildSpec = WithForeignKeyIndex(
                decodedChildSpec,
                fk.Name,
                previewChildLogicalId,
                canonicalChildCols,
                sharedChildPhysicalNumber,
                fk.Unique ? (byte)(PlainIndexFlags | UniqueIndexFlag) : PlainIndexFlags,
                sharedChildPhysicalNumber is null ? new RowLocator(childTable.OwnedMap.Page, childMapSlot) : null,
                leaf: 0,
                parentLogicalNumber: previewParentLogicalIdForChild,
                parentTdefPage: resolvedParentTable.FirstPage,
                updateAction,
                deleteAction,
                entryCount,
                uniqueEntryCount);
            if (isSelfRef)
            {
                sizedChildSpec = WithParentRelationshipIndex(
                    sizedChildSpec,
                    ParentRelationshipIndexName(previewParentLogicalIdForChild),
                    previewParentLogicalIdForChild,
                    (uint)parentTargetLogical.PhysicalNumber,
                    childFkLogicalNumber: previewChildLogicalId,
                    childTdefPage: childTable.FirstPage,
                    updateAction,
                    deleteAction);
            }
            int childEncodedLen = EncodedTableDefLength(sizedChildSpec);
            if (childEncodedLen > maxSinglePage)
            {
                return new SchemaRefusal(null, $"{childTableName}'s TableDef with FOREIGN KEY '{fk.Name}' needs {childEncodedLen} bytes, exceeding one single-page TableDef ({maxSinglePage} bytes)");
            }
            childSpec = decodedChildSpec;
        }

        prepared = new PreparedForeignKey(
            resolvedParentEntry,
            resolvedParentTable,
            parentSpec,
            parentTargetLogical,
            canonicalChildCols,
            canonicalParentCols,
            nextId,
            relationshipsTable,
            childSpec,
            childMapSlot,
            populatedLeafBytes,
            entryCount,
            uniqueEntryCount,
            sharedChildPhysicalNumber,
            isSelfRef);
        return null;
    }

    private SchemaRefusal? VerifyChildRowsExistInParent(
        TableDefinition childTable,
        IReadOnlyList<string> childFieldNames,
        string parentTableName,
        TableDefinition parentTable,
        LogicalIndex parentTargetLogical,
        string fkName,
        SchemaRoute route)
    {
        var childCols = new ColumnDescriptor[childFieldNames.Count];
        for (int i = 0; i < childFieldNames.Count; i++)
        {
            ColumnDescriptor? col = childTable.Columns.FirstOrDefault(c => c.Name == childFieldNames[i]);
            if (col is null)
            {
                return new SchemaRefusal(null, $"FOREIGN KEY '{fkName}' child column '{childFieldNames[i]}' not found");
            }
            childCols[i] = col;
        }

        var source = new PageSource(_cache, _overlay);
        using TableCursor? parentCursor = TableCursor.Open(source, _d, parentTable, _pageCount, 0, out TraversalFailure? openFailure);
        if (parentCursor is null)
        {
            return new SchemaRefusal(null, $"parent table '{parentTableName}' cursor could not be opened: {openFailure?.Predicate}");
        }
        CalcDb.Isam.IndexRefusal setIdx = parentCursor.SetIndex(parentTargetLogical.Name);
        if (setIdx != CalcDb.Isam.IndexRefusal.None)
        {
            return new SchemaRefusal(null, $"parent table '{parentTableName}' index '{parentTargetLogical.Name}' could not be selected ({setIdx})");
        }

        List<TraversalFailure> scanFailures = [];
        var keys = new SeekKey[childCols.Length];
        foreach (RowView row in RowResolver.Scan(source, _d, childTable, _pageCount, scanFailures))
        {
            using (row)
            {
                bool anyNull = false;
                for (int i = 0; i < childCols.Length; i++)
                {
                    NativeValue v = FieldDecoder.Read(row, childTable, childCols[i], source, _d);
                    if (v.Kind == NativeKind.Null)
                    {
                        anyNull = true;
                        break;
                    }
                    if (v.Kind is not (NativeKind.Long or NativeKind.Text) || EntryKeys.ValueOf(v) is not { } kv)
                    {
                        return new SchemaRefusal(null, $"FOREIGN KEY '{fkName}' child row {row.Root} column '{childCols[i].Name}' has unexpected value kind {v.Kind}");
                    }
                    keys[i] = new SeekKey(kv);
                }
                if (anyNull)
                {
                    // evidence/r-def-cat-txn/cat-rel-self-reference-plain (306145f8bc.a1 #15),
                    // evidence/r-def-cat-txn/cat-rel-self-reference-cascade (304e55f8dd.a1 #15):
                    // enforced 1-column DAO Relation admits NULL foreign-key values on existing rows (e.g. (1, Null, 'root')).
                    if (route == SchemaRoute.Dao && childCols.Length != 1)
                    {
                        return new SchemaRefusal(null, $"enforced compound DAO Relation '{fkName}' over a child table with NULL foreign-key values is not recorded");
                    }
                    continue;
                }
                CalcDb.Isam.IndexRefusal seek = parentCursor.Seek(SeekOperator.Equal, keys, out bool found);
                if (seek != CalcDb.Isam.IndexRefusal.None)
                {
                    return new SchemaRefusal(null, $"parent table '{parentTableName}' index seek refused ({seek})");
                }
                if (!found)
                {
                    if (route == SchemaRoute.Dao)
                    {
                        // evidence/r-q46-dao-ddl-multi/rel-errors-accdb, rel-errors-mdb (after-err-orphan),
                        // evidence/r-cat-1b/rel-append-over-existing-orphans: orphan child row fails 3201.
                        return new SchemaRefusal(3201, null);
                    }
                    return new SchemaRefusal(null, $"ALTER TABLE ADD CONSTRAINT FOREIGN KEY '{fkName}': child row {row.Root} has no matching row in parent table '{parentTableName}' (orphan-row refusal bytes are not recorded)");
                }
            }
        }
        if (scanFailures.Count > 0)
        {
            return new SchemaRefusal(null, $"child table scan: {string.Join("; ", scanFailures.Select(f => $"{f.At}: {f.Predicate}"))}");
        }
        return null;
    }

    private CompiledChange CompileAddForeignKey(
        FileParticipant p,
        CatalogEntry childEntry,
        TableDefinition childTable,
        NewForeignKey fk,
        PreparedForeignKey prepared,
        ulong dateCreateBits,
        ulong dateUpdateBits,
        IReadOnlyList<uint> sessionReserved,
        bool useSessionExtentReservation,
        IReadOnlyList<PageEdit> deferredCloseEdits,
        out ulong extent)
    {
        extent = _pageCount;
        var work = new Work(p);
        foreach (PageEdit deferredEdit in deferredCloseEdits)
        {
            if (!work.Apply(deferredEdit))
            {
                return work.NotWritten();
            }
        }
        var allocator = new PageAllocator(_cache, _d, _pageCount, sessionReserved, allowNonContiguousReserved: true);
        uint firstFreeBefore = 0;
        byte[] globalMapBefore = [];
        bool captureForExtent = useSessionExtentReservation && !allocator.HasSessionReservedPages;
        if (captureForExtent && !allocator.TryCaptureGlobalFreeMap(p.Overlay, out firstFreeBefore, out globalMapBefore, out string? captureFailure))
        {
            return NotWritten(captureFailure);
        }
        if (PinCopy(0) is not { } page0)
        {
            return NotWritten("page 0 could not be read for the SID keystream");
        }
        if (SystemTable("MSysACEs", out string? acesFailure) is not { } aces)
        {
            return NotWritten(acesFailure);
        }
        byte[] keystream = DefaultAdminSecurity.Keystream(page0, _d);
        if (!CompileAttachForeignKey(
            work,
            p.Overlay,
            allocator,
            childEntry.Name,
            childTable.FirstPage,
            childTable.OwnedMap.Page,
            prepared.ChildMapSlot,
            prepared.ChildSpec,
            fk,
            prepared,
            aces,
            keystream,
            dateCreateBits,
            dateUpdateBits,
            existingChildEntryForDateUpdate: childEntry))
        {
            return work.NotWritten();
        }
        foreach (uint gapPage in allocator.ZeroGapPages)
        {
            if (!work.Apply(new PageEdit(gapPage, new WholePage(new byte[_d.PageSize]), PageRole.Data)))
            {
                return work.NotWritten();
            }
        }
        List<uint> releasedAtClose = [];
        List<uint> reservedExtentPages = [];
        if (captureForExtent && allocator.AllocatedCount > 0 && CanReserveWithinBlock(allocator, firstFreeBefore, globalMapBefore))
        {
            List<PageEdit> reserveEdits = [];
            List<uint> reserved = [];
            if (!allocator.TryReserveExtent(firstFreeBefore, globalMapBefore, reserveEdits, reserved, out string? reserveFailure, allowCrossByteWithinBlock: true))
            {
                work.Fail(reserveFailure!);
                return work.NotWritten();
            }
            foreach (PageEdit edit in reserveEdits)
            {
                if (!work.Apply(edit))
                {
                    return work.NotWritten();
                }
            }
            reservedExtentPages.AddRange(reserved);
            releasedAtClose.AddRange(reserved);
        }
        if (allocator.NewlyReservedExtentPages.Count > 0)
        {
            reservedExtentPages.AddRange(allocator.NewlyReservedExtentPages);
            releasedAtClose.AddRange(allocator.NewlyReservedExtentPages);
        }
        extent = PageAllocator.ExtentOf(_cache, Math.Max(_pageCount, allocator.ExtentPages), p.Overlay);
        bool unreservedAlloc = allocator.AllocatedCount > allocator.ConsumedReservedPages.Count;
        return work.Change(
            _cache,
            releasedAtClose,
            hasReservedExtent: reservedExtentPages.Count > 0,
            reservedExtentPages: reservedExtentPages,
            consumedReservedPages: allocator.ConsumedReservedPages,
            allocatedGlobalMapPages: unreservedAlloc ? [.. allocator.AllocatedPages] : null,
            baseExtentPages: unreservedAlloc ? Math.Max(_pageCount, allocator.ExtentPages) : 0);
    }

    /// <summary>
    /// Shared relationship attachment compiled by both <see cref="CompileCreateTable"/> and
    /// <see cref="CompileAddForeignKey"/> (evidence/r-q34-ddl-sweep/fk-*, alt-fk-*; evidence/r-q46-dao-ddl-multi/rel-*;
    /// evidence/r-q47-bigint-expr-edges/rel-*): inserts the Type 8 <c>MSysObjects</c> row, its 2 <c>MSysACEs</c> rows
    /// (<see cref="DefaultAdminSecurity.NewRelationshipAces"/>), and <c>MSysRelationships</c> row(s) BEFORE allocating
    /// any child FK index leaf page. For <see cref="NewForeignKey.DontEnforce"/>, returns immediately leaving TDEFs and
    /// <c>DateUpdate</c> untouched. For enforced relationships, attaches the child FK logical/physical index (sharing an
    /// existing <c>0x81</c> physical index when <see cref="PreparedForeignKey.SharedChildPhysicalNumber"/> is set) and
    /// the parent <c>.r*</c> hidden logical index (combining both on one TDEF rewrite for self-referencing relations),
    /// and updates <c>MSysObjects.DateUpdate</c>.
    /// </summary>
    private bool CompileAttachForeignKey(
        Work work,
        PrivateOverlay overlay,
        PageAllocator allocator,
        string childTableName,
        uint childTdefPage,
        uint childMapPage,
        byte childMapSlot,
        TableDefSpec? childSpecBeforeFk,
        NewForeignKey fk,
        PreparedForeignKey prepared,
        TableDefinition aces,
        byte[] keystream,
        ulong dateCreateBits,
        ulong dateUpdateBits,
        CatalogEntry? existingChildEntryForDateUpdate,
        NewIndex? trailingIndex = null)
    {
        TableDefinition objects = _catalog.ObjectTable;
        NativeValue[] relObjRow = new NativeValue[objects.Columns.Count];
        Array.Fill(relObjRow, NativeValue.Null);
        Set(objects, relObjRow, "Id", Long(prepared.NextRelationshipObjectId));
        Set(objects, relObjRow, "ParentId", Long(RelationshipsContainerId));
        Set(objects, relObjRow, "Name", new NativeValue(NativeKind.Text) { Text = fk.Name });
        Set(objects, relObjRow, "Type", new NativeValue(NativeKind.Integer) { Integer = RelationshipObjectType });
        Set(objects, relObjRow, "Flags", Long(NewTableFlags));
        Set(objects, relObjRow, "DateCreate", new NativeValue(NativeKind.DateTime) { Bits = dateCreateBits });
        Set(objects, relObjRow, "DateUpdate", new NativeValue(NativeKind.DateTime) { Bits = dateCreateBits });
        Set(objects, relObjRow, "Owner", new NativeValue(NativeKind.Binary) { Bytes = DefaultAdminSecurity.Mask(DefaultAdminSecurity.Admin, keystream) });
        if (!work.Insert(this, objects, relObjRow, out _, extent: PageAllocator.ExtentOf(_cache, allocator.ExtentPages, overlay), externalAllocator: allocator))
        {
            return false;
        }

        foreach ((byte[] sid, int acm) in DefaultAdminSecurity.NewRelationshipAces)
        {
            NativeValue[] ace = new NativeValue[aces.Columns.Count];
            Array.Fill(ace, NativeValue.Null);
            Set(aces, ace, "ObjectId", Long(prepared.NextRelationshipObjectId));
            Set(aces, ace, "SID", new NativeValue(NativeKind.Binary) { Bytes = DefaultAdminSecurity.Mask(sid, keystream) });
            Set(aces, ace, "ACM", Long(acm));
            Set(aces, ace, "FInheritable", new NativeValue(NativeKind.Boolean) { Boolean = false });
            if (!work.Insert(this, aces, ace, out _, extent: PageAllocator.ExtentOf(_cache, allocator.ExtentPages, overlay), externalAllocator: allocator))
            {
                return false;
            }
        }

        TableDefinition relTable = prepared.RelationshipsTable;
        int grbit = (fk.Unique ? UniqueRelationGrbit : 0)
            | (fk.DontEnforce ? DontEnforceRelationGrbit : 0)
            | (fk.OnUpdateCascade ? UpdateCascadeGrbit : 0)
            | (fk.OnDeleteCascade ? DeleteCascadeGrbit : 0);
        int colCount = prepared.ChildFieldNames.Count;
        for (int icol = 0; icol < colCount; icol++)
        {
            NativeValue[] relRow = new NativeValue[relTable.Columns.Count];
            Array.Fill(relRow, NativeValue.Null);
            Set(relTable, relRow, "szRelationship", new NativeValue(NativeKind.Text) { Text = fk.Name });
            Set(relTable, relRow, "szObject", new NativeValue(NativeKind.Text) { Text = childTableName });
            Set(relTable, relRow, "szColumn", new NativeValue(NativeKind.Text) { Text = prepared.ChildFieldNames[icol] });
            Set(relTable, relRow, "szReferencedObject", new NativeValue(NativeKind.Text) { Text = prepared.IsSelfRef ? childTableName : prepared.ParentEntry!.Name });
            Set(relTable, relRow, "szReferencedColumn", new NativeValue(NativeKind.Text) { Text = prepared.ParentFieldNames[icol] });
            Set(relTable, relRow, "grbit", Long(grbit));
            Set(relTable, relRow, "icolumn", Long(icol));
            Set(relTable, relRow, "ccolumn", Long(colCount));
            if (!work.Insert(this, relTable, relRow, out _, extent: PageAllocator.ExtentOf(_cache, allocator.ExtentPages, overlay), externalAllocator: allocator))
            {
                return false;
            }
        }

        if (fk.DontEnforce)
        {
            return true;
        }

        uint fkLeaf = 0;
        if (prepared.SharedChildPhysicalNumber is null)
        {
            if (work.Allocate(allocator) is not { } allocatedLeaf)
            {
                return false;
            }
            fkLeaf = allocatedLeaf;
        }

        uint childFkLogicalNumber = LowestUnusedLogicalIndexId(childSpecBeforeFk!.LogicalIndexes);
        uint parentRelLogicalNumber = prepared.IsSelfRef
            ? LowestUnusedLogicalIndexId(childSpecBeforeFk.LogicalIndexes, alsoUsed: childFkLogicalNumber)
            : LowestUnusedLogicalIndexId(prepared.ParentSpec!.LogicalIndexes);
        string parentRelIndexName = ParentRelationshipIndexName(parentRelLogicalNumber);
        byte updateAction = fk.OnUpdateCascade ? ForeignKeyUpdateActionCascade : ForeignKeyUpdateActionNone;
        byte deleteAction = fk.OnDeleteCascade ? ForeignKeyDeleteActionCascade : ForeignKeyDeleteActionNone;
        byte childPhysFlags = fk.Unique ? (byte)(PlainIndexFlags | UniqueIndexFlag) : PlainIndexFlags;

        TableDefSpec childSpecAfterFk = WithForeignKeyIndex(
            childSpecBeforeFk,
            fk.Name,
            childFkLogicalNumber,
            prepared.ChildFieldNames,
            prepared.SharedChildPhysicalNumber,
            childPhysFlags,
            prepared.SharedChildPhysicalNumber is null ? new RowLocator(childMapPage, childMapSlot) : null,
            fkLeaf,
            parentRelLogicalNumber,
            prepared.IsSelfRef ? childTdefPage : prepared.ParentTable!.FirstPage,
            updateAction,
            deleteAction,
            prepared.EntryCount,
            prepared.UniqueEntryCount);

        if (prepared.IsSelfRef)
        {
            childSpecAfterFk = WithParentRelationshipIndex(
                childSpecAfterFk,
                parentRelIndexName,
                parentRelLogicalNumber,
                prepared.ParentTargetLogical is { } selfParentTarget ? (uint)selfParentTarget.PhysicalNumber : 0u,
                childFkLogicalNumber,
                childTdefPage,
                updateAction,
                deleteAction);
        }

        uint trailingLeaf = 0;
        byte trailingMapSlot = (byte)(childMapSlot + 1);
        if (trailingIndex is not null)
        {
            if (work.Allocate(allocator) is not { } allocatedTrailing)
            {
                return false;
            }
            trailingLeaf = allocatedTrailing;
            childSpecAfterFk = WithIndex(childSpecAfterFk, trailingIndex, new RowLocator(childMapPage, trailingMapSlot), trailingLeaf);
        }

        int maxSinglePage = _d.PageSize - _d.TableDef.ContinuationDataOffset;
        int childEncodedLen = EncodedTableDefLength(childSpecAfterFk);
        if (childEncodedLen > maxSinglePage)
        {
            work.Fail($"{childTableName}'s TableDef with FOREIGN KEY '{fk.Name}' needs {childEncodedLen} bytes, exceeding one single-page TableDef ({maxSinglePage} bytes)");
            return false;
        }
        TableDefSpec? parentSpecAfterFk = null;
        if (!prepared.IsSelfRef)
        {
            parentSpecAfterFk = WithParentRelationshipIndex(
                prepared.ParentSpec!,
                parentRelIndexName,
                parentRelLogicalNumber,
                (uint)prepared.ParentTargetLogical!.PhysicalNumber,
                childFkLogicalNumber,
                childTdefPage,
                updateAction,
                deleteAction);
            int parentEncodedLen = EncodedTableDefLength(parentSpecAfterFk);
            if (parentEncodedLen > maxSinglePage)
            {
                string parentName = prepared.ParentEntry?.Name ?? $"TableDef page {prepared.ParentTable!.FirstPage}";
                work.Fail($"{parentName}'s TableDef with FOREIGN KEY '{fk.Name}' needs {parentEncodedLen} bytes, exceeding one single-page TableDef ({maxSinglePage} bytes)");
                return false;
            }
        }

        byte[] childTdefBytes = existingChildEntryForDateUpdate is not null && PinCopy(childTdefPage) is { } priorChildPage
            ? EncodeTableDefPreservingTail(childSpecAfterFk, priorChildPage)
            : EncodeTableDefPreservingTail(childSpecAfterFk, ReadOnlySpan<byte>.Empty);

        if (prepared.SharedChildPhysicalNumber is null)
        {
            byte[] fkLeafBytes = prepared.PopulatedChildLeafBytes ?? EmptyLeaf(childTdefPage);
            if (!ApplyOwnedMapDeclaration(work, allocator, childMapPage, childMapSlot, [fkLeaf])
                || !work.Apply(new PageEdit(fkLeaf, new WholePage(fkLeafBytes), PageRole.Index)))
            {
                return false;
            }
        }
        if (trailingIndex is not null)
        {
            if (!ApplyOwnedMapDeclaration(work, allocator, childMapPage, trailingMapSlot, [trailingLeaf])
                || !work.Apply(new PageEdit(trailingLeaf, new WholePage(EmptyLeaf(childTdefPage)), PageRole.Index)))
            {
                return false;
            }
        }
        if (!work.Apply(new PageEdit(childTdefPage, new WholePage(childTdefBytes), PageRole.Catalog)))
        {
            return false;
        }

        if (parentSpecAfterFk is not null)
        {
            byte[] parentTdefBytes = PinCopy(prepared.ParentTable!.FirstPage) is { } priorParentPage
                ? EncodeTableDefPreservingTail(parentSpecAfterFk, priorParentPage)
                : EncodeTableDefPreservingTail(parentSpecAfterFk, ReadOnlySpan<byte>.Empty);
            if (!work.Apply(new PageEdit(prepared.ParentTable.FirstPage, new WholePage(parentTdefBytes), PageRole.Catalog)))
            {
                return false;
            }
        }

        ulong currentExtent = PageAllocator.ExtentOf(_cache, allocator.ExtentPages, overlay);
        if (prepared.ParentEntry is { } parentEntryForDateUpdate
            && !work.SetDateUpdate(this, parentEntryForDateUpdate, dateUpdateBits, currentExtent))
        {
            return false;
        }
        if (!prepared.IsSelfRef
            && existingChildEntryForDateUpdate is not null
            && !work.SetDateUpdate(this, existingChildEntryForDateUpdate, dateUpdateBits, currentExtent))
        {
            return false;
        }
        return true;
    }

    private TableDefSpec WithForeignKeyIndex(
        TableDefSpec spec,
        string name,
        uint logicalNumber,
        IReadOnlyList<string> fieldNames,
        uint? sharedPhysicalNumber,
        byte physicalFlags,
        RowLocator? map,
        uint leaf,
        uint parentLogicalNumber,
        uint parentTdefPage,
        byte updateAction,
        byte deleteAction,
        uint entryCount = 0,
        uint uniqueEntryCount = 0)
    {
        uint targetPhysicalNumber;
        IReadOnlyList<PhysicalIndexSpec> physicals;
        if (sharedPhysicalNumber is uint sharedPhys)
        {
            targetPhysicalNumber = sharedPhys;
            physicals = spec.PhysicalIndexes;
        }
        else
        {
            string[] specNames = [.. spec.Columns.Select(c => c.Name)];
            List<IndexColumn> keyCols = new(fieldNames.Count);
            foreach (string field in fieldNames)
            {
                if (!TryMatchFieldName(field, specNames, out int idx, out string? undecided) || idx < 0)
                {
                    throw new InvalidOperationException(undecided ?? $"Unchecked FOREIGN KEY field {field}.");
                }
                keyCols.Add(new IndexColumn(spec.Columns[idx].PhysicalNumber, Ascending: true, AscendingColumnFlags));
            }
            targetPhysicalNumber = (uint)spec.PhysicalIndexes.Count;
            var physical = new PhysicalIndexSpec(keyCols, map!.Value, leaf, physicalFlags, entryCount, uniqueEntryCount);
            physicals = [.. spec.PhysicalIndexes, physical];
        }
        var logical = new LogicalIndexSpec(
            name,
            logicalNumber,
            targetPhysicalNumber,
            _d.IndexDescriptor.ForeignKeyType,
            ChildRelatedTableType,
            parentLogicalNumber,
            parentTdefPage,
            updateAction,
            deleteAction);
        List<LogicalIndexSpec> logicals = [.. spec.LogicalIndexes];
        if (logicals.Count == 0)
        {
            logicals.Add(logical);
        }
        else
        {
            int at = logicals.FindIndex(existing => CompareLogicalIndexNames(logical.Name, existing.Name) < 0);
            logicals.Insert(at < 0 ? logicals.Count : at, logical);
        }
        return spec with { PhysicalIndexes = physicals, LogicalIndexes = logicals };
    }

    private TableDefSpec WithParentRelationshipIndex(
        TableDefSpec parentSpec,
        string name,
        uint logicalNumber,
        uint parentTargetPhysicalNumber,
        uint childFkLogicalNumber,
        uint childTdefPage,
        byte updateAction,
        byte deleteAction)
    {
        var logical = new LogicalIndexSpec(
            name,
            logicalNumber,
            parentTargetPhysicalNumber,
            _d.IndexDescriptor.ForeignKeyType,
            ParentRelatedTableType,
            childFkLogicalNumber,
            childTdefPage,
            updateAction,
            deleteAction);
        List<LogicalIndexSpec> logicals = [.. parentSpec.LogicalIndexes];
        int at = logicals.FindIndex(existing => CompareLogicalIndexNames(logical.Name, existing.Name) < 0);
        logicals.Insert(at < 0 ? logicals.Count : at, logical);
        return parentSpec with { LogicalIndexes = logicals };
    }

    private CompiledChange CompileCreateIndex(
        FileParticipant p,
        CatalogEntry entry,
        TableDefinition table,
        NewIndex index,
        byte[] leafBytes,
        List<byte[]>? sortedEntries,
        uint entryCount,
        uint uniqueEntryCount,
        ulong dateUpdateBits,
        IReadOnlyList<uint> sessionReserved,
        bool useSessionExtentReservation,
        out ulong extent,
        IReadOnlyList<uint>? absorbRolledBack = null,
        bool reusableExtentSession = false,
        bool allowFreeInsideExtentForSingleLeafPk = false)
    {
        extent = _pageCount;
        var work = new Work(p);
        if (TableDefEncoder.SpecOf(table, out string? specFailure) is not { } spec)
        {
            return NotWritten($"{entry.Name}'s TableDef: {specFailure}");
        }
        if (PinCopy(table.FirstPage) is not { } stored || !LiveTableDefMatchesStored(stored, spec))
        {
            return NotWritten($"{entry.Name}'s TableDef page {table.FirstPage} holds bytes its live re-encoding does not reproduce: rewriting it would lose them (R-PRESERVE-1)");
        }
        if (table.FreeMap.Page != table.OwnedMap.Page || PinCopy(table.OwnedMap.Page) is not { } mapPage)
        {
            return NotWritten($"{entry.Name}'s maps are not on one readable map page");
        }
        int lvalColumns = table.Columns.Count(c => c.UsesLongValueStorage);
        if (lvalColumns != table.LongValueMaps.Count)
        {
            return NotWritten($"{entry.Name} has {lvalColumns} LVAL columns but {table.LongValueMaps.Count} decoded LVAL map entries");
        }
        ulong mapRowCount = _d.DataPage.RowCount.Read(mapPage);
        if (!TryValidateSinglePageTableMaps(entry, table, mapPage, enforceMapRowLimit: true, out string? mapValidationFail))
        {
            return NotWritten(mapValidationFail!);
        }
        byte mapSlot = (byte)mapRowCount;
        if (_d.DataPage.Owner.Read(mapPage) != 0)
        {
            return NotWritten($"{entry.Name}'s map page {table.OwnedMap.Page} has owner {_d.DataPage.Owner.Read(mapPage)}, expected 0");
        }
        byte[] mapDryRun = mapPage.ToArray();
        if (!DataPages.TryAppendRow(mapDryRun, MapDeclaration.EncodeInline(0, [0], _d), _d, out byte drySlot, out string? mapAppendFailure)
            || drySlot != mapSlot)
        {
            return NotWritten($"{entry.Name}'s map page {table.OwnedMap.Page} cannot append map slot {mapSlot}: {mapAppendFailure ?? $"landed at slot {drySlot}"}");
        }
        TableDefSpec sizedSpec = WithIndex(spec, index, new RowLocator(table.OwnedMap.Page, mapSlot), 0, entryCount, uniqueEntryCount);
        int maxSinglePage = _d.PageSize - _d.TableDef.ContinuationDataOffset;
        int encodedLen = EncodedTableDefLength(sizedSpec);
        if (encodedLen > maxSinglePage)
        {
            return NotWritten($"{entry.Name}'s TableDef with index {index.Name} needs {encodedLen} bytes, exceeding one single-page TableDef ({maxSinglePage} bytes; multi-page TableDef is not recorded)");
        }
        var allocator = new PageAllocator(_cache, _d, _pageCount, sessionReserved, reusableExtentSession: reusableExtentSession);
        if (absorbRolledBack is { Count: > 0 })
        {
            foreach (uint rbPage in absorbRolledBack)
            {
                if (!allocator.TryAllocateFromReserved(p.Overlay, out uint skipped, out string? skipFail) || skipped != rbPage)
                {
                    return NotWritten(skipFail ?? $"rolled-back reserved page {rbPage} did not match reserved slot {skipped}");
                }
                if (allocator.Free(p.Overlay, rbPage, out string? freeFail) is not { } freeEdit || !work.Apply(freeEdit))
                {
                    return NotWritten(freeFail ?? $"freeing rolled-back page {rbPage} failed");
                }
            }
        }
        uint firstFreeBefore = 0;
        byte[] globalMapBefore = [];
        bool captureForExtent = useSessionExtentReservation && !allocator.HasSessionReservedPages;
        bool allowFreeInsideExtent = sortedEntries is not null || allowFreeInsideExtentForSingleLeafPk;
        if (captureForExtent && !allocator.TryCaptureGlobalFreeMap(p.Overlay, out firstFreeBefore, out globalMapBefore, out string? captureFailure, allowFreeInsideExtent: allowFreeInsideExtent))
        {
            return NotWritten(captureFailure);
        }

        uint rootPage;
        List<uint> ownedIndexPages = [];
        if (sortedEntries is null)
        {
            if (work.Allocate(allocator) is not { } leaf)
            {
                return work.NotWritten();
            }
            rootPage = leaf;
            ownedIndexPages.Add(leaf);
            if (!work.Apply(new PageEdit(leaf, new WholePage(leafBytes), PageRole.Index)))
            {
                return work.NotWritten();
            }
        }
        else
        {
            if (!BuildAndApplyMultiLeafIndexTree(work, allocator, table.FirstPage, index.Name, sortedEntries, ownedIndexPages, out rootPage))
            {
                return work.NotWritten();
            }
        }
        byte[] tdef = EncodeTableDefPreservingTail(WithIndex(spec, index, new RowLocator(table.OwnedMap.Page, mapSlot), rootPage, entryCount, uniqueEntryCount), stored);
        if (!ApplyOwnedMapDeclaration(work, allocator, table.OwnedMap.Page, mapSlot, ownedIndexPages)
            || !work.Apply(new PageEdit(table.FirstPage, new WholePage(tdef), PageRole.Catalog)))
        {
            return work.NotWritten();
        }
        if (!work.SetDateUpdate(this, entry, dateUpdateBits))
        {
            return work.NotWritten();
        }
        List<uint> releasedAtClose = [];
        List<uint> reservedExtentPages = [];
        if (captureForExtent && allocator.AllocatedCount > 0 && CanReserveWithinBlock(allocator, firstFreeBefore, globalMapBefore))
        {
            if (firstFreeBefore < _pageCount && !allowFreeInsideExtent)
            {
                return NotWritten($"the lowest free page {firstFreeBefore} lies inside the file extent {_pageCount}: the page-1 reservation extent when free pages lie inside the file is not recorded (R-CRASH-1 CRASH-ORDER Open)");
            }
            List<PageEdit> reserveEdits = [];
            List<uint> reserved = [];
            if (!allocator.TryReserveExtent(firstFreeBefore, globalMapBefore, reserveEdits, reserved, out string? reserveFailure, allowCrossByteWithinBlock: true))
            {
                work.Fail(reserveFailure!);
                return work.NotWritten();
            }
            foreach (PageEdit edit in reserveEdits)
            {
                if (!work.Apply(edit))
                {
                    return work.NotWritten();
                }
            }
            reservedExtentPages.AddRange(reserved);
            releasedAtClose.AddRange(reserved);
        }
        if (allocator.NewlyReservedExtentPages.Count > 0)
        {
            reservedExtentPages.AddRange(allocator.NewlyReservedExtentPages);
            releasedAtClose.AddRange(allocator.NewlyReservedExtentPages);
        }
        extent = PageAllocator.ExtentOf(_cache, Math.Max(_pageCount, allocator.ExtentPages), p.Overlay);
        bool unreservedAlloc = allocator.AllocatedCount > allocator.ConsumedReservedPages.Count;
        return work.Change(
            _cache,
            releasedAtClose,
            hasReservedExtent: reservedExtentPages.Count > 0,
            reservedExtentPages: reservedExtentPages,
            consumedReservedPages: allocator.ConsumedReservedPages,
            allocatedGlobalMapPages: unreservedAlloc ? [.. allocator.AllocatedPages] : null,
            baseExtentPages: unreservedAlloc ? Math.Max(_pageCount, allocator.ExtentPages) : 0);
    }

    private bool BuildAndApplyMultiLeafIndexTree(
        Work work,
        PageAllocator allocator,
        uint tableFirstPage,
        string indexName,
        List<byte[]> sortedEntries,
        List<uint> ownedIndexPages,
        out uint rootPage)
    {
        rootPage = 0;
        int area = _d.IndexPage.EntryAreaBytes;
        List<(int Start, int Count, int Prefix)> leafSlices = [];
        int idx = 0;
        while (idx < sortedEntries.Count)
        {
            // evidence/r-q67-ready-gate/fgi-fgp-fold-and-locale-extra-accdb (2beab66e9a.a1 pg_f2):
            // ACE fills a new leaf with uncompressed entries until the next entry would overflow EntryAreaBytes.
            // It then computes and locks the common key prefix across those entries, compacts in-place, and keeps
            // appending only while subsequent entries share that locked prefix and fit within EntryAreaBytes
            // (so leaf 298 stops at 544 entries / 892 free bytes when g crosses 0x0FFF -> 0x1000, and leaf 299 keeps prefix=0).
            int start = idx;
            int rawSum = sortedEntries[start].Length;
            idx++;
            while (idx < sortedEntries.Count && rawSum + sortedEntries[idx].Length <= area)
            {
                rawSum += sortedEntries[idx].Length;
                idx++;
            }
            int common = 0;
            if (idx < sortedEntries.Count && idx - start > 1)
            {
                common = Math.Max(0, sortedEntries[start].Length - 4);
                for (int k = start + 1; k < idx; k++)
                {
                    int keyCap = Math.Max(0, sortedEntries[k].Length - 4);
                    common = Math.Min(common, Math.Min(keyCap, sortedEntries[start].AsSpan(0, common).CommonPrefixLength(sortedEntries[k])));
                    if (common == 0)
                    {
                        break;
                    }
                }
                if (common > 0)
                {
                    int compressedSum = common;
                    for (int k = start; k < idx; k++)
                    {
                        compressedSum += sortedEntries[k].Length - common;
                    }
                    while (idx < sortedEntries.Count)
                    {
                        byte[] entry = sortedEntries[idx];
                        if (entry.Length - 4 < common || !entry.AsSpan(0, common).SequenceEqual(sortedEntries[start].AsSpan(0, common)))
                        {
                            break;
                        }
                        int nextCost = entry.Length - common;
                        if (compressedSum + nextCost > area)
                        {
                            break;
                        }
                        compressedSum += nextCost;
                        idx++;
                    }
                }
            }
            int sliceCount = idx - start;
            leafSlices.Add((start, sliceCount, sliceCount <= 1 ? 0 : common));
        }

        uint[] leafPages = new uint[leafSlices.Count];
        for (int k = 0; k < leafSlices.Count; k++)
        {
            if (work.Allocate(allocator) is not { } allocated)
            {
                return false;
            }
            leafPages[k] = allocated;
            ownedIndexPages.Add(allocated);
        }

        List<(uint Page, byte[] MaxEntry)> currentLevel = new(leafSlices.Count);
        for (int k = 0; k < leafSlices.Count; k++)
        {
            (int start, int count, int prefix) = leafSlices[k];
            List<byte[]> slice = sortedEntries.GetRange(start, count);
            byte[] pageBytes = new byte[_d.PageSize];
            IndexPages.InitializeLeaf(pageBytes, tableFirstPage, _d);
            IndexPages.SetPeers(pageBytes, k > 0 ? leafPages[k - 1] : 0, k + 1 < leafSlices.Count ? leafPages[k + 1] : 0, _d);
            if (!IndexPages.TryWriteEntries(pageBytes, slice, prefix, _d, out string? leafFail))
            {
                work.Fail($"{indexName}: leaf {k}: {leafFail}");
                return false;
            }
            if (!work.Apply(new PageEdit(leafPages[k], new WholePage(pageBytes), PageRole.Index)))
            {
                return false;
            }
            currentLevel.Add((leafPages[k], slice[^1]));
        }

        int level = 1;
        while (currentLevel.Count > 1)
        {
            int singleCost = 0;
            for (int k = 0; k < currentLevel.Count - 1; k++)
            {
                singleCost += currentLevel[k].MaxEntry.Length + 4;
            }
            if (singleCost <= area)
            {
                if (work.Allocate(allocator) is not { } allocatedRoot)
                {
                    return false;
                }
                rootPage = allocatedRoot;
                ownedIndexPages.Add(rootPage);
                List<byte[]> rootEntries = new(currentLevel.Count - 1);
                for (int k = 0; k < currentLevel.Count - 1; k++)
                {
                    rootEntries.Add(IndexPages.InteriorEntry(currentLevel[k].MaxEntry, currentLevel[k].Page));
                }
                byte[] rootBytes = new byte[_d.PageSize];
                IndexPages.InitializeLeaf(rootBytes, tableFirstPage, _d);
                if (!IndexPages.TryMakeInterior(rootBytes, rootEntries, currentLevel[^1].Page, level, _d, out string? rootFail))
                {
                    work.Fail($"{indexName}: root interior level {level}: {rootFail}");
                    return false;
                }
                return work.Apply(new PageEdit(rootPage, new WholePage(rootBytes), PageRole.Index));
            }

            List<(int Start, int Count)> intGroups = [];
            int pos = 0;
            while (pos < currentLevel.Count)
            {
                int gStart = pos;
                int used = 0;
                pos++;
                while (pos < currentLevel.Count)
                {
                    int nextSepBytes = currentLevel[pos - 1].MaxEntry.Length + 4;
                    if (used + nextSepBytes > area)
                    {
                        break;
                    }
                    used += nextSepBytes;
                    pos++;
                }
                int gCount = pos - gStart;
                if (currentLevel.Count - pos == 1 && gCount >= 3)
                {
                    pos--;
                    gCount--;
                }
                intGroups.Add((gStart, gCount));
            }

            uint[] levelPages = new uint[intGroups.Count];
            for (int g = 0; g < intGroups.Count; g++)
            {
                if (work.Allocate(allocator) is not { } intPage)
                {
                    return false;
                }
                levelPages[g] = intPage;
                ownedIndexPages.Add(intPage);
            }

            List<(uint Page, byte[] MaxEntry)> nextLevel = new(intGroups.Count);
            for (int g = 0; g < intGroups.Count; g++)
            {
                (int gStart, int gCount) = intGroups[g];
                List<byte[]> nodeEntries = new(Math.Max(0, gCount - 1));
                for (int k = 0; k < gCount - 1; k++)
                {
                    var child = currentLevel[gStart + k];
                    nodeEntries.Add(IndexPages.InteriorEntry(child.MaxEntry, child.Page));
                }
                uint tailChild = currentLevel[gStart + gCount - 1].Page;
                byte[] nodeBytes = new byte[_d.PageSize];
                IndexPages.InitializeLeaf(nodeBytes, tableFirstPage, _d);
                if (!IndexPages.TryMakeInterior(nodeBytes, nodeEntries, tailChild, level, _d, out string? nodeFail))
                {
                    work.Fail($"{indexName}: interior level {level}: {nodeFail}");
                    return false;
                }
                IndexPages.SetPeers(nodeBytes, g > 0 ? levelPages[g - 1] : 0, g + 1 < intGroups.Count ? levelPages[g + 1] : 0, _d);
                if (!work.Apply(new PageEdit(levelPages[g], new WholePage(nodeBytes), PageRole.Index)))
                {
                    return false;
                }
                nextLevel.Add((levelPages[g], currentLevel[gStart + gCount - 1].MaxEntry));
            }
            currentLevel = nextLevel;
            level++;
        }

        if (currentLevel.Count == 1)
        {
            rootPage = currentLevel[0].Page;
            return true;
        }
        work.Fail($"{indexName}: multi-leaf index produced no root page");
        return false;
    }

    private bool TryEncodeRebasedInlineMap(ReadOnlySpan<uint> pages, out byte[] encoded, out string? failure)
    {
        if (pages.IsEmpty)
        {
            encoded = MapDeclaration.EncodeInline(0, [], _d);
            failure = null;
            return true;
        }
        uint minPage = pages[0];
        uint maxPage = pages[0];
        for (int i = 1; i < pages.Length; i++)
        {
            uint pg = pages[i];
            if (pg < minPage)
            {
                minPage = pg;
            }
            if (pg > maxPage)
            {
                maxPage = pg;
            }
        }
        uint basePage = maxPage < InlineMapPageLimit ? 0u : (minPage & ~7u);
        if (maxPage - basePage >= InlineMapPageLimit)
        {
            encoded = [];
            failure = $"inline usage map span [{minPage}..{maxPage}] exceeds {InlineMapPageLimit} pages";
            return false;
        }
        encoded = MapDeclaration.EncodeInline(basePage, pages, _d);
        failure = null;
        return true;
    }

    private bool TryInitializeMapPage(Span<byte> page, IReadOnlyList<uint[]> slotPages, out string? failure)
    {
        DataPages.Initialize(page, owner: 0, _d);
        for (int i = 0; i < slotPages.Count; i++)
        {
            if (!TryEncodeRebasedInlineMap(slotPages[i], out byte[] decl, out failure))
            {
                return false;
            }
            if (!DataPages.TryAppendRow(page, decl, _d, out _, out failure))
            {
                return false;
            }
        }
        failure = null;
        return true;
    }

    private bool ApplyOwnedMapDeclaration(Work work, PageAllocator allocator, uint mapPage, byte mapSlot, List<uint> ownedPages)
    {
        ownedPages.Sort();
        if (ownedPages.Count == 0)
        {
            return work.Apply(new PageEdit(mapPage, new DataPageAppendDelta(MapDeclaration.EncodeInline(0, [], _d), mapSlot, _d), PageRole.Map));
        }
        uint minPage = ownedPages[0];
        uint maxPage = ownedPages[^1];
        if (maxPage < InlineMapPageLimit)
        {
            return work.Apply(new PageEdit(mapPage, new DataPageAppendDelta(MapDeclaration.EncodeInline(0, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(ownedPages), _d), mapSlot, _d), PageRole.Map));
        }
        uint rebased = minPage & ~7u;
        if (maxPage - rebased < InlineMapPageLimit)
        {
            return work.Apply(new PageEdit(mapPage, new DataPageAppendDelta(MapDeclaration.EncodeInline(rebased, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(ownedPages), _d), mapSlot, _d), PageRole.Map));
        }
        MapRules m = _d.Map;
        long perBitmap = (long)(_d.PageSize - m.BitmapPageBodyOffset) * 8;
        var byBlock = new SortedDictionary<int, byte[]>();
        int maxBlock = 0;
        foreach (uint pg in ownedPages)
        {
            int block = (int)(pg / perBitmap);
            if (block > maxBlock)
            {
                maxBlock = block;
            }
            if (!byBlock.TryGetValue(block, out byte[]? bmpBytes))
            {
                bmpBytes = new byte[_d.PageSize];
                bmpBytes[0] = 0x05;
                bmpBytes[1] = 0x01;
                byBlock[block] = bmpBytes;
            }
            long within = pg % perBitmap;
            bmpBytes[m.BitmapPageBodyOffset + (int)(within / 8)] |= (byte)(1 << (int)(within % 8));
        }
        int pointerCount = Math.Max(17, maxBlock + 1);
        byte[] refDecl = new byte[m.ReferencePointersOffset + (pointerCount * m.ReferencePointerBytes)];
        m.Type.Write(refDecl, 1);
        foreach ((int block, byte[] bmpBytes) in byBlock)
        {
            if (work.Allocate(allocator) is not { } bmpPage)
            {
                return false;
            }
            if (!work.Apply(new PageEdit(bmpPage, new WholePage(bmpBytes), PageRole.Map)))
            {
                return false;
            }
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(refDecl.AsSpan(m.ReferencePointersOffset + (block * 4), 4), bmpPage);
        }
        return work.Apply(new PageEdit(mapPage, new DataPageAppendDelta(refDecl, mapSlot, _d), PageRole.Map));
    }

    private bool CanReserveWithinBlock(PageAllocator allocator, uint firstFreeBefore, ReadOnlySpan<byte> globalMapBefore)
    {
        if (allocator.PromotedOrExtendedGlobalMap || globalMapBefore.Length != _d.PageSize)
        {
            return false;
        }
        uint blockEnd = ((firstFreeBefore / 8) * 8) + 32;
        if (globalMapBefore[_d.DataPage.Kind.Offset] != 0x05 && blockEnd > InlineMapPageLimit)
        {
            return false;
        }
        foreach (uint pg in allocator.AllocatedPages)
        {
            if (pg >= blockEnd)
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Build the new index's single uncompressed leaf page over <paramref name="table"/>'s committed rows through the
    /// one ISAM index key/leaf writer (<see cref="IndexEntryInsert"/>; evidence/r-q34-ddl-sweep/ix-nonuq-rows-*,
    /// uqix-rows-*, ix-cat1b-rows-chain-accdb-dao). Returns <c>(entries, distinctKeys)</c> for the new physical index's
    /// 12-byte stats block.
    /// </summary>
    private bool BuildIndexLeaf(
        TableDefinition table,
        NewIndex index,
        out byte[] leafBytes,
        out uint entryCount,
        out uint uniqueEntryCount,
        out bool duplicateUnique,
        out bool duplicateMemoUnique,
        out bool nullInDisallowOrPrimary,
        out string? failure)
    {
        if (!BuildIndexLeaf(
            table,
            index,
            out leafBytes,
            out List<byte[]>? sortedEntries,
            out entryCount,
            out uniqueEntryCount,
            out duplicateUnique,
            out duplicateMemoUnique,
            out nullInDisallowOrPrimary,
            out failure))
        {
            return false;
        }
        if (sortedEntries is not null)
        {
            failure = $"{index.Name}: existing rows exceed one compressed index leaf page (multi-leaf FOREIGN KEY index creation is not recorded)";
            return false;
        }
        return true;
    }

    private bool BuildIndexLeaf(
        TableDefinition table,
        NewIndex index,
        out byte[] leafBytes,
        out List<byte[]>? sortedEntries,
        out uint entryCount,
        out uint uniqueEntryCount,
        out bool duplicateUnique,
        out bool duplicateMemoUnique,
        out bool nullInDisallowOrPrimary,
        out string? failure)
    {
        leafBytes = EmptyLeaf(table.FirstPage);
        sortedEntries = null;
        entryCount = 0;
        uniqueEntryCount = 0;
        duplicateUnique = false;
        duplicateMemoUnique = false;
        nullInDisallowOrPrimary = false;
        failure = null;
        if (table.RowCount == 0)
        {
            return true;
        }
        string[] colNames = [.. table.Columns.Select(c => c.Name)];
        var keyCols = new ColumnDescriptor[index.Fields.Count];
        var keySpecs = new IndexColumn[index.Fields.Count];
        for (int i = 0; i < index.Fields.Count; i++)
        {
            if (!TryMatchFieldName(index.Fields[i], colNames, out int colIdx, out string? undecided) || colIdx < 0)
            {
                failure = undecided ?? $"index {index.Name} field {index.Fields[i]} not found";
                return false;
            }
            ColumnDescriptor col = table.Columns[colIdx];
            bool desc = index.Descending is not null && index.Descending[i];
            keyCols[i] = col;
            keySpecs[i] = new IndexColumn((ushort)col.PhysicalNumber, !desc, desc ? DescendingColumnFlags : AscendingColumnFlags);
        }

        List<TraversalFailure> scanFailures = [];
        HashSet<byte[]> seenKeys = new(ByteArrayEqualityComparer.Instance);
        var keyValues = new NativeValue[keyCols.Length];
        uint scannedRows = 0;
        int nullKeyRows = 0;
        string? deferredDuplicateFailure = null;
        List<byte[]>? overflowEntries = null;
        var leafSource = new PageSource(_cache, _overlay);
        foreach (RowView row in RowResolver.Scan(leafSource, _d, table, _pageCount, scanFailures))
        {
            using (row)
            {
                scannedRows++;
                bool allNull = true;
                bool anyNull = false;
                for (int i = 0; i < keyCols.Length; i++)
                {
                    NativeValue v = FieldDecoder.Read(row, table, keyCols[i], leafSource, _d);
                    if (v.Kind == NativeKind.Failed)
                    {
                        failure = $"row {row.Root} column {keyCols[i].Name}: {v.Failure}";
                        return false;
                    }
                    keyValues[i] = v;
                    bool isNull = v.Kind == NativeKind.Null;
                    allNull &= isNull;
                    anyNull |= isNull;
                }
                if (index.IgnoreNull)
                {
                    if (index.DisallowNull && anyNull)
                    {
                        failure = $"{index.Name}: Null row in Required+IgnoreNulls index is not recorded (evidence/r-q60-ready-gate/dao-indexes-flags-and-nonindexable-accdb records empty tables TE3..TE5 only)";
                        return false;
                    }
                    // evidence/r-q54-excl-ddl-ix-cmd/ix-existing-nulls-uniq-multi-accdb, r-q54-excl-ddl-ix-cmd/ix-existing-nulls-uniq-multi-mdb:
                    // WITH IGNORE NULL omits ONLY all-Null tuples; partial-Null tuples in a 2-column ascending Long/Text index ARE stored.
                    if (allNull)
                    {
                        continue;
                    }
                    if (anyNull)
                    {
                        bool recordedPartialIgnoreNull = keyCols.Length == 2
                            && keySpecs.All(k => k.Ascending)
                            && keyCols.All(c => c.TypeCode is NativeTypes.Long or NativeTypes.Text);
                        if (!recordedPartialIgnoreNull)
                        {
                            failure = $"{index.Name}: partial-Null key in multi-column IgnoreNulls index (ACE entry rule is recorded only for 2-column ascending Long/Text in evidence/r-q54-excl-ddl-ix-cmd/ix-existing-nulls-uniq-multi-accdb and ix-existing-nulls-uniq-multi-mdb)";
                            return false;
                        }
                    }
                }
                else if (anyNull)
                {
                    if (index.PrimaryKey || index.DisallowNull)
                    {
                        nullInDisallowOrPrimary = true;
                        failure = $"{index.Name}: existing Null row in {(index.PrimaryKey ? "PRIMARY" : "DISALLOW NULL")} index (3058)";
                        return false;
                    }
                    // evidence/r-q43-schema-lval-index/ix-lval-pk-rows-accdb, ix-lval-pk-rows-mdb, ix-lval-second-uq-rows-accdb;
                    // evidence/r-q51-codecs-props-compact/dec-desc-keys-accdb, dec-desc-keys-mdb, bin-desc-keys-accdb, bin-desc-keys-mdb;
                    // evidence/r-q54-excl-ddl-ix-cmd/ix-existing-nulls-uniq-multi-accdb, ix-existing-nulls-uniq-multi-mdb;
                    // evidence/r-def-cursor-dao/create-main (T.IX_TS unique=8), evidence/r-cursor-1b/create-main (F.IX_S unique=7),
                    // evidence/r-q3-sql/create-main (T9N.IX_T9N_K unique=3 with 5 Nulls), evidence/r-q-fmt-sort/controls-accdb (T.IX_K),
                    // evidence/r-q56-dao-ddl-props/ddl-create-idx-desc-rows-mdb (IX_TND N DESC unique=3, IX_TSD S DESC unique=4, IX_TComp unique=4):
                    // r-q57-ready-gate/idx-bulk-null-unique-counts-accdb (27f3c5d004): bulk CREATE INDEX counts
                    // Null in UniqueEntryCount (= nonNullDistinct + 1) across Long, DateTime (ASC), Text (ASC/DESC), and
                    // ExtendedDateTime (ASC/DESC), including non-IGNORE NULL indexes with multiple Null rows.
                    bool recordedNull =
                        (keyCols.Length == 1 && (
                            (nullKeyRows == 0 && (
                                keyCols[0].TypeCode is NativeTypes.Double or NativeTypes.DateTime or NativeTypes.Guid
                                || (keyCols[0].TypeCode == NativeTypes.Memo && keySpecs[0].Ascending)
                                || (!index.Unique && keyCols[0].TypeCode == NativeTypes.Numeric)))
                            || (!index.Unique && (
                                keyCols[0].TypeCode is NativeTypes.Long or NativeTypes.Text or NativeTypes.ExtendedDateTime or NativeTypes.Binary
                                || (keyCols[0].TypeCode == NativeTypes.DateTime && keySpecs[0].Ascending)))
                            || (keyCols[0].TypeCode == NativeTypes.Text && keySpecs[0].Ascending)
                            || (index.Unique && keyCols[0].TypeCode == NativeTypes.Long && keySpecs[0].Ascending)))
                        || (keyCols.Length == 2
                            && keyCols.All(c => c.TypeCode is NativeTypes.Long or NativeTypes.Text))
                        || (!index.Unique && keySpecs.All(k => k.Ascending)
                            && ((keyCols.Length == 2 && keyCols[0].TypeCode == NativeTypes.Double && keyCols[1].TypeCode == NativeTypes.Text)
                                || (keyCols.Length == 3 && keyCols[0].TypeCode == NativeTypes.Text && keyCols[1].TypeCode == NativeTypes.Long && keyCols[2].TypeCode == NativeTypes.Double)))
                        // r-sql-1/create-accdb-main (#462) & r-sql-1/create-mdb-main (#462): IX_AGI_gd ON AGI (g, d DESC)
                        // over populated 32-row table with 5 Null trailing d values (leading g always non-Null).
                        || (!index.Unique
                            && keyCols.Length == 2
                            && keyCols[0].TypeCode == NativeTypes.Long && keySpecs[0].Ascending
                            && keyCols[1].TypeCode == NativeTypes.Double && !keySpecs[1].Ascending
                            && keyValues[0].Kind != NativeKind.Null);
                    if (!recordedNull)
                    {
                        failure = $"{index.Name}: existing Null row in non-IGNORE NULL index: bulk-built UniqueEntryCount for {(nullKeyRows > 0 ? "multiple" : keyCols.Length != 1 ? "multi-column" : !keySpecs[0].Ascending ? $"DESC 0x{keyCols[0].TypeCode:X2}" : index.Unique ? $"UNIQUE 0x{keyCols[0].TypeCode:X2}" : $"0x{keyCols[0].TypeCode:X2}")} Null keys is not recorded";
                        return false;
                    }
                    nullKeyRows++;
                }
                if (deferredDuplicateFailure is not null)
                {
                    continue;
                }
                byte[]? key = IndexEntryInsert.EncodeKey(keyCols, keySpecs, keyValues, out string? keyFailure);
                if (key is null)
                {
                    failure = $"{index.Name}: {keyFailure}";
                    return false;
                }
                bool isNewKey = seenKeys.Add(key);
                // evidence/r-q54-excl-ddl-ix-cmd/ix-existing-nulls-uniq-multi-accdb, r-q54-excl-ddl-ix-cmd/ix-existing-nulls-uniq-multi-mdb:
                // in UNIQUE indexes, Null tuples (single-col Null, multi-col (Null,Null), and partial Nulls like (10,Null))
                // do NOT collide; only non-Null duplicate keys fail 3022.
                if ((index.PrimaryKey || index.Unique) && !anyNull && !isNewKey)
                {
                    if (!index.PrimaryKey && index.Unique && keyCols.Length == 1 && keyCols[0].TypeCode == NativeTypes.Memo && keySpecs[0].Ascending)
                    {
                        duplicateMemoUnique = true;
                        failure = $"{index.Name}: duplicate 255-character Memo key prefix in UNIQUE index (3022)";
                        return false;
                    }
                    duplicateUnique = true;
                    string dupMsg = $"{index.Name}: existing duplicate key in {(index.PrimaryKey ? "PRIMARY" : "UNIQUE")} index (3022)";
                    if (index.PrimaryKey || index.DisallowNull)
                    {
                        // r-q-cursor-dao/index-build-order-failure (calls #10, #20, #30) &
                        // r-q2-cursor-dao/index-null-sorts-after-duplicate (call #11):
                        // Null refusal (3058) on PRIMARY / WITH DISALLOW NULL precedes duplicate key
                        // detection (3022) regardless of insertion or key sort order; keep scanning for Null.
                        deferredDuplicateFailure ??= dupMsg;
                        continue;
                    }
                    failure = dupMsg;
                    return false;
                }
                byte[] entryBytes = IndexEntryInsert.EncodeEntry(key, row.Root);
                if (overflowEntries is not null)
                {
                    overflowEntries.Add(entryBytes);
                }
                else if (!IndexEntryInsert.TryApply(leafBytes, entryBytes, _d, out _, allowRecompress: false))
                {
                    if (IndexPages.Decode(leafBytes, _d, out string? existingFailure) is not { } existingLeaf)
                    {
                        failure = $"{index.Name}: {existingFailure}";
                        return false;
                    }
                    overflowEntries = [.. IndexPages.Entries(existingLeaf), entryBytes];
                }
                entryCount++;
            }
        }
        if (scanFailures.Count > 0)
        {
            failure = $"table scan: {string.Join("; ", scanFailures.Select(f => $"{f.At}: {f.Predicate}"))}";
            return false;
        }
        if (scannedRows != table.RowCount)
        {
            failure = $"table scan read {scannedRows} live rows but TableDef.RowCount is {table.RowCount}";
            return false;
        }
        if (deferredDuplicateFailure is not null)
        {
            failure = deferredDuplicateFailure;
            return false;
        }
        if (index.IgnoreNull && entryCount == 0)
        {
            failure = $"{index.Name}: WITH IGNORE NULL on a populated table where every row is Null (0 entries) is not recorded (evidence/r-q34-ddl-sweep/ix-cat1b-rows-chain-accdb-dao has 2 non-Null entries)";
            return false;
        }
        if (index.Unique && keyCols.Length == 1 && keyCols[0].TypeCode == NativeTypes.Memo && nullKeyRows > 0)
        {
            // evidence/r-q44-ddl-alter-types/ixtype-memo-rows-accdb-dao and ixtype-memo-rows-mdb-dao have a Null row
            // before a 255-char duplicate prefix that fails 3022; a succeeding UNIQUE Memo index with a Null row is not recorded.
            failure = $"{index.Name}: succeeding UNIQUE Memo index containing a Null row is not recorded (evidence/r-q44-ddl-alter-types/ixtype-memo-rows-accdb-dao and evidence/r-q44-ddl-alter-types/ixtype-memo-rows-mdb-dao fail 3022 on duplicate prefix)";
            return false;
        }
        uniqueEntryCount = (uint)seenKeys.Count;
        if (overflowEntries is not null)
        {
            overflowEntries.Sort((a, b) => IndexKeys.Compare(a, b));
            int common = overflowEntries.Count <= 1 ? 0 : Math.Min(IndexPages.CommonPrefix(overflowEntries), overflowEntries.Min(e => Math.Max(0, e.Length - 4)));
            int used = 0;
            for (int i = 0; i < overflowEntries.Count; i++)
            {
                used += i == 0 ? overflowEntries[i].Length : overflowEntries[i].Length - common;
            }
            if (used <= _d.IndexPage.EntryAreaBytes)
            {
                leafBytes = EmptyLeaf(table.FirstPage);
                if (!IndexPages.TryWriteEntries(leafBytes, overflowEntries, common, _d, out string? compressedFail))
                {
                    failure = $"{index.Name}: {compressedFail}";
                    return false;
                }
            }
            else
            {
                sortedEntries = overflowEntries;
            }
        }
        return true;
    }

    private int EncodedTableDefLength(TableDefSpec spec)
    {
        TableDefRules t = _d.TableDef;
        int pos = t.RealIndexRecordsOffset
            + (spec.PhysicalIndexes.Count * t.RealIndexRecordBytes)
            + (spec.Columns.Count * _d.Column.BlockBytes)
            + (spec.PhysicalIndexes.Count * _d.IndexDescriptor.PhysicalBlockBytes)
            + (spec.LogicalIndexes.Count * _d.IndexDescriptor.LogicalBlockBytes)
            + (spec.LvalColumnMaps.Count * 10)
            + 2;
        foreach (ColumnSpec col in spec.Columns)
        {
            pos += t.NameLengthBytes + System.Text.Encoding.Unicode.GetByteCount(col.Name);
        }
        foreach (LogicalIndexSpec log in spec.LogicalIndexes)
        {
            pos += t.NameLengthBytes + System.Text.Encoding.Unicode.GetByteCount(log.Name);
        }
        return pos;
    }

    private IReadOnlyList<uint>? ReadMapPagesForDrop(RowLocator map, out string? failure)
    {
        var source = new PageSource(_cache, _overlay);
        if (UsageMaps.Pages(source, _d, map, _pageCount, out TraversalFailure? travFail) is not { } pages)
        {
            failure = travFail?.Predicate ?? "usage map could not be read";
            return null;
        }
        using PagePin? pin = source.Pin(map.Page).Pin;
        if (pin is not null && DataPages.CheckedSlot(pin.Bytes, map.Row, _d, out _) is { } slotView)
        {
            MapDeclaration? decl = MapDeclaration.Decode(pin.Bytes.Slice(slotView.Start, slotView.Length), _d, out _);
            if (decl is { IsInline: false })
            {
                List<uint> all = [.. pages];
                foreach (uint bmp in decl.BitmapPages)
                {
                    if (bmp != 0)
                    {
                        all.Add(bmp);
                    }
                }
                failure = null;
                return all;
            }
        }
        failure = null;
        return pages;
    }

    private bool TryValidateInlineFreeMapForDrop(RowLocator freeMap, string label, out string? failure)
    {
        var source = new PageSource(_cache, _overlay);
        using PagePin? pin = source.Pin(freeMap.Page).Pin;
        if (pin is null)
        {
            failure = $"{label}: map page {freeMap.Page} could not be pinned";
            return false;
        }
        if (DataPages.CheckedSlot(pin.Bytes, freeMap.Row, _d, out string? slotFail) is not { Deleted: false } slotView)
        {
            failure = $"{label}: {slotFail ?? $"FreeMap slot {freeMap.Row} is deleted or unreadable"}";
            return false;
        }
        if (MapDeclaration.Decode(pin.Bytes.Slice(slotView.Start, slotView.Length), _d, out string? declFail) is not { } decl)
        {
            failure = $"{label}: {declFail ?? "FreeMap could not be decoded"}";
            return false;
        }
        if (!decl.IsInline)
        {
            int bmpCount = decl.BitmapPages.Count(static p => p != 0);
            failure = $"NotModelled.DropType1FreeMap: {label} uses a type-1 reference usage map ({bmpCount} bitmap page(s)), which is not recorded for DROP TABLE";
            return false;
        }
        failure = null;
        return true;
    }

    private bool TryValidateSinglePageTableMaps(
        CatalogEntry entry,
        TableDefinition table,
        byte[] mapPage,
        bool enforceMapRowLimit,
        out string? failure)
    {
        failure = null;
        int expectedMapRows = 2 + table.PhysicalIndexes.Count + (table.LongValueMaps.Count * 2);
        ulong mapRowCount = _d.DataPage.RowCount.Read(mapPage);
        bool mapsValid = table.OwnedMap.Row == 0 && table.FreeMap.Row == 1
            && _d.DataPage.Owner.Read(mapPage) == 0
            && (!enforceMapRowLimit || mapRowCount < MaxSinglePageMaps)
            && mapRowCount >= (ulong)expectedMapRows;
        if (mapsValid)
        {
            bool[] used = new bool[(int)mapRowCount];
            used[0] = true;
            used[1] = true;
            static bool Claim(RowLocator loc, uint mapPageNum, bool[] usedSlots) =>
                loc.Page == mapPageNum && loc.Row < usedSlots.Length && !usedSlots[loc.Row] && (usedSlots[loc.Row] = true);
            foreach (PhysicalIndex phys in table.PhysicalIndexes)
            {
                mapsValid &= Claim(phys.OwnedMap, table.OwnedMap.Page, used);
            }
            foreach (LvalColumnMapSpec lval in table.LongValueMaps)
            {
                mapsValid &= Claim(lval.OwnedMap, table.OwnedMap.Page, used)
                    && Claim(lval.FreeMap, table.OwnedMap.Page, used);
            }
            for (int slot = 0; mapsValid && slot < used.Length; slot++)
            {
                if (used[slot])
                {
                    if (DataPages.CheckedSlot(mapPage, (byte)slot, _d, out _) is not { Deleted: false })
                    {
                        mapsValid = false;
                    }
                }
                else if (DataPages.CheckedSlot(mapPage, (byte)slot, _d, out _) is not { Deleted: true })
                {
                    mapsValid = false;
                }
            }
        }
        if (!mapsValid)
        {
            failure = $"{entry.Name}'s map page holds {mapRowCount} maps (expected {expectedMapRows} live slots covering table owned/free, {table.PhysicalIndexes.Count} index(es) and {table.LongValueMaps.Count} LVAL column(s))";
            return false;
        }
        return true;
    }

    private sealed record DropTableTargetPlan(
        CatalogEntry Entry,
        TableDefinition Table,
        uint MapPage,
        List<uint> OwnedPages,
        List<byte> SecondaryOwnedSlots,
        List<byte> SecondaryFreeSlots,
        List<(int Offset, byte Mask)>? SameTxnIndexMapClears,
        bool DeleteAces,
        bool InSameTxn);

    private bool TryPrepareSingleTableDropPlan(
        CatalogEntry entry,
        TableDefinition table,
        bool inSameTxn,
        bool clearIndexMapBits,
        bool deleteAces,
        out DropTableTargetPlan? plan,
        out string? failure)
    {
        plan = null;
        if (table.Segments.Count != 1)
        {
            failure = $"NotModelled.DropMultiSegmentTableDef: DROP TABLE of '{entry.Name}' spanning {table.Segments.Count} TableDef pages is not recorded";
            return false;
        }
        uint mapPageNumber = table.OwnedMap.Page;
        if (table.FreeMap.Page != mapPageNumber || PinCopy(mapPageNumber) is not { } mapPage)
        {
            failure = $"{entry.Name}'s maps are not on one readable map page";
            return false;
        }
        if (!TryValidateSinglePageTableMaps(entry, table, mapPage, enforceMapRowLimit: false, out failure))
        {
            return false;
        }
        if (!TryValidateInlineFreeMapForDrop(table.FreeMap, $"{entry.Name}'s FreeMap", out failure))
        {
            return false;
        }

        List<uint> ownedPages = [table.FirstPage, mapPageNumber];
        HashSet<uint> ownedSet = [table.FirstPage, mapPageNumber];
        void AddOwned(IReadOnlyList<uint> pages)
        {
            foreach (uint pg in pages)
            {
                if (ownedSet.Add(pg))
                {
                    ownedPages.Add(pg);
                }
            }
        }

        if (ReadMapPagesForDrop(table.OwnedMap, out string? dataMapFail) is not { } dataPages)
        {
            failure = $"{entry.Name}'s OwnedMap: {dataMapFail}";
            return false;
        }
        AddOwned(dataPages);

        List<byte> secondaryOwnedSlots = [];
        List<byte> secondaryFreeSlots = [];
        List<(int Offset, byte Mask)>? sameTxnIndexMapClears = null;
        foreach (PhysicalIndex pi in table.PhysicalIndexes)
        {
            if (ReadMapPagesForDrop(pi.OwnedMap, out string? idxMapFail) is not { } idxPages)
            {
                failure = $"{entry.Name}'s index {pi.Number} OwnedMap: {idxMapFail}";
                return false;
            }
            AddOwned(idxPages);
            secondaryOwnedSlots.Add(pi.OwnedMap.Row);
            if (inSameTxn || clearIndexMapBits)
            {
                foreach (uint idxPg in idxPages)
                {
                    if (MapPages.TryInlineBit(mapPage, pi.OwnedMap.Row, idxPg, _d, out int bitOff, out byte bitMask, out _))
                    {
                        (sameTxnIndexMapClears ??= []).Add((bitOff, bitMask));
                    }
                }
            }
        }
        foreach (LvalColumnMapSpec lv in table.LongValueMaps)
        {
            if (ReadMapPagesForDrop(lv.OwnedMap, out string? lvMapFail) is not { } lvPages)
            {
                failure = $"{entry.Name}'s LVAL column {lv.PhysicalNumber} OwnedMap: {lvMapFail}";
                return false;
            }
            if (!TryValidateInlineFreeMapForDrop(lv.FreeMap, $"{entry.Name}'s LVAL column {lv.PhysicalNumber} FreeMap", out failure))
            {
                return false;
            }
            AddOwned(lvPages);
            secondaryOwnedSlots.Add(lv.OwnedMap.Row);
            secondaryFreeSlots.Add(lv.FreeMap.Row);
        }
        secondaryOwnedSlots.Sort();
        secondaryFreeSlots.Sort();

        plan = new DropTableTargetPlan(
            entry,
            table,
            mapPageNumber,
            ownedPages,
            secondaryOwnedSlots,
            secondaryFreeSlots,
            sameTxnIndexMapClears,
            deleteAces,
            inSameTxn);
        return true;
    }

    private sealed record ChildRelationDropPlan(
        TableDefinition RelationshipsTable,
        IReadOnlyList<RowId> RelationObjectRows,
        IReadOnlyList<RowId> RelationAceRows,
        IReadOnlyList<RowId> RelationCatalogRows,
        IReadOnlyList<(uint ParentPage, byte[] UpdatedParentTdef)> UpdatedParentTdefs);

    private bool TryPrepareChildRelationDropPlan(
        CatalogEntry childEntry,
        TableDefinition childTable,
        IReadOnlyList<Relationship> childRelationships,
        out ChildRelationDropPlan? plan,
        out SchemaRefusal? refusal)
    {
        plan = null;
        refusal = null;
        if (SystemTable("MSysRelationships", out string? relTableFailure) is not { } relationshipsTable)
        {
            refusal = new SchemaRefusal(null, $"DROP TABLE of '{childEntry.Name}': MSysRelationships could not be read: {relTableFailure}");
            return false;
        }
        IReadOnlyList<SystemRow>? objRows = SystemTables.Read(_cache, _d, _catalog, _pageCount, "MSysObjects",
            [("Id", NativeTypes.Long), ("ParentId", NativeTypes.Long), ("Name", NativeTypes.Text), ("Type", NativeTypes.Integer)], out string? objReadFail, _overlay);
        if (objRows is null)
        {
            refusal = new SchemaRefusal(null, "MSysObjects: " + objReadFail);
            return false;
        }
        IReadOnlyList<SystemRow>? aceRows = SystemTables.Read(_cache, _d, _catalog, _pageCount, "MSysACEs",
            [("ObjectId", NativeTypes.Long)], out string? aceReadFail, _overlay);
        if (aceRows is null)
        {
            refusal = new SchemaRefusal(null, "MSysACEs: " + aceReadFail);
            return false;
        }
        IReadOnlyList<SystemRow>? relRows = SystemTables.Read(_cache, _d, _catalog, _pageCount, "MSysRelationships",
            [("szRelationship", NativeTypes.Text)], out string? relRowsFail, _overlay);
        if (relRows is null)
        {
            refusal = new SchemaRefusal(null, "MSysRelationships: " + relRowsFail);
            return false;
        }

        List<RowId> relObjRows = [];
        List<RowId> relAceRows = [];
        List<RowId> relCatRows = [];
        Dictionary<uint, (CatalogEntry ParentEntry, TableDefinition ParentTable, HashSet<uint> ChildLogicalNumbers)> parentRemovals = [];

        foreach (Relationship rel in childRelationships)
        {
            SystemRow? relObjRow = null;
            foreach (SystemRow r in objRows)
            {
                if (r[1].Kind == NativeKind.Long && (int)r[1].Integer == RelationshipsContainerId
                    && r[3].Kind == NativeKind.Integer && r[3].Integer == RelationshipObjectType
                    && r[2].Kind == NativeKind.Text && r[2].Text is { } n)
                {
                    FieldNameClash clash = FieldNameLookupClashOf(n, rel.Name, _sortOrder, out string? clashUndecided);
                    if (clash == FieldNameClash.Undecided)
                    {
                        refusal = new SchemaRefusal(null, clashUndecided);
                        return false;
                    }
                    if (clash == FieldNameClash.Duplicate)
                    {
                        relObjRow = r;
                        break;
                    }
                }
            }
            if (relObjRow is null || relObjRow[0].Kind != NativeKind.Long)
            {
                refusal = new SchemaRefusal(null, $"DROP TABLE of '{childEntry.Name}': MSysObjects Type 8 row for relationship '{rel.Name}' was not found");
                return false;
            }
            int relObjId = (int)relObjRow[0].Integer;
            relObjRows.Add(relObjRow.Root);
            foreach (SystemRow ace in aceRows)
            {
                if (ace[0].Kind == NativeKind.Long && (int)ace[0].Integer == relObjId)
                {
                    relAceRows.Add(ace.Root);
                }
            }
            int relRowCountBefore = relCatRows.Count;
            foreach (SystemRow rr in relRows)
            {
                if (rr[0].Kind == NativeKind.Text && rr[0].Text is { } rn)
                {
                    FieldNameClash clash = FieldNameLookupClashOf(rn, rel.Name, _sortOrder, out string? clashUndecided);
                    if (clash == FieldNameClash.Undecided)
                    {
                        refusal = new SchemaRefusal(null, clashUndecided);
                        return false;
                    }
                    if (clash == FieldNameClash.Duplicate)
                    {
                        relCatRows.Add(rr.Root);
                    }
                }
            }
            if (relCatRows.Count == relRowCountBefore)
            {
                refusal = new SchemaRefusal(null, $"DROP TABLE of '{childEntry.Name}': MSysRelationships rows for '{rel.Name}' were not found");
                return false;
            }

            string? parentFail = null;
            if (FindTable(rel.Table) is not { } parentEntry || Table(parentEntry, out parentFail) is not { } parentTable)
            {
                refusal = new SchemaRefusal(null, $"DROP TABLE of '{childEntry.Name}': parent table '{rel.Table}' for relationship '{rel.Name}' could not be read: {parentFail}");
                return false;
            }
            LogicalIndex? childFkLogical = null;
            foreach (LogicalIndex li in childTable.LogicalIndexes)
            {
                if (li.IndexType == _d.IndexDescriptor.ForeignKeyType
                    && li.RelatedTableType == ChildRelatedTableType)
                {
                    FieldNameClash clash = FieldNameComparison.ConstraintNameLookupClashOf(li.Name, rel.Name, _sortOrder, out string? clashUndecided);
                    if (clash == FieldNameClash.Undecided)
                    {
                        refusal = new SchemaRefusal(null, clashUndecided);
                        return false;
                    }
                    if (clash == FieldNameClash.Duplicate)
                    {
                        childFkLogical = li;
                        break;
                    }
                }
            }
            if (childFkLogical is null)
            {
                refusal = new SchemaRefusal(null, $"DROP TABLE of '{childEntry.Name}': child table has no FK logical index matching '{rel.Name}'");
                return false;
            }
            if (!parentRemovals.TryGetValue(parentTable.FirstPage, out var entryBucket))
            {
                entryBucket = (parentEntry, parentTable, []);
                parentRemovals[parentTable.FirstPage] = entryBucket;
            }
            entryBucket.ChildLogicalNumbers.Add((uint)childFkLogical.Number);
        }

        List<(uint ParentPage, byte[] UpdatedParentTdef)> updatedParents = [];
        foreach ((uint parentPage, (CatalogEntry parentEntry, TableDefinition parentTable, HashSet<uint> childLogicalNums)) in parentRemovals)
        {
            if (TableDefEncoder.SpecOf(parentTable, out string? pSpecFail) is not { } parentSpec)
            {
                refusal = new SchemaRefusal(null, $"DROP TABLE of '{childEntry.Name}': parent table '{parentEntry.Name}' TableDef: {pSpecFail}");
                return false;
            }
            if (PinCopy(parentPage) is not { } pStored || !LiveTableDefMatchesStored(pStored, parentSpec))
            {
                refusal = new SchemaRefusal(null, $"DROP TABLE of '{childEntry.Name}': parent table '{parentEntry.Name}' TableDef page {parentPage} holds bytes its re-encoding does not reproduce (R-PRESERVE-1)");
                return false;
            }
            List<LogicalIndexSpec> remainingParentLogicals = [];
            int matchedCount = 0;
            foreach (LogicalIndexSpec li in parentSpec.LogicalIndexes)
            {
                if (li.IndexType == _d.IndexDescriptor.ForeignKeyType
                    && li.RelatedTableType == ParentRelatedTableType
                    && li.RelatedTable == childTable.FirstPage
                    && childLogicalNums.Contains(li.RelatedIndex))
                {
                    matchedCount++;
                    continue;
                }
                remainingParentLogicals.Add(li);
            }
            if (matchedCount != childLogicalNums.Count)
            {
                refusal = new SchemaRefusal(null, $"DROP TABLE of '{childEntry.Name}': parent table '{parentEntry.Name}' matched {matchedCount} of {childLogicalNums.Count} hidden relationship logical indexes");
                return false;
            }
            TableDefSpec newParentSpec = parentSpec with { LogicalIndexes = remainingParentLogicals };
            updatedParents.Add((parentPage, EncodeTableDefPreservingTail(newParentSpec, pStored)));
        }

        plan = new ChildRelationDropPlan(relationshipsTable, relObjRows, relAceRows, relCatRows, updatedParents);
        return true;
    }

    private CompiledChange CompileDropTable(
        FileParticipant p,
        CatalogEntry entry,
        TableDefinition table,
        bool inSameTxn = false,
        bool clearIndexMapBits = false,
        TableDefinition? complexColsTable = null,
        IReadOnlyList<SystemRow>? complexRowsToDelete = null,
        IReadOnlyList<(CatalogEntry FlatEntry, TableDefinition FlatTable)>? complexBackingTables = null,
        ChildRelationDropPlan? childRelationPlan = null)
    {
        var work = new Work(p);
        List<DropTableTargetPlan> plans = [];
        if (complexBackingTables is { Count: > 0 })
        {
            foreach ((CatalogEntry flatEntry, TableDefinition flatTable) in complexBackingTables)
            {
                if (!TryPrepareSingleTableDropPlan(flatEntry, flatTable, inSameTxn: false, clearIndexMapBits: false, deleteAces: false, out DropTableTargetPlan? flatPlan, out string? flatFail))
                {
                    return NotWritten(flatFail!);
                }
                plans.Add(flatPlan!);
            }
        }
        if (!TryPrepareSingleTableDropPlan(entry, table, inSameTxn, clearIndexMapBits, deleteAces: true, out DropTableTargetPlan? hostPlan, out string? hostFail))
        {
            return NotWritten(hostFail!);
        }
        plans.Add(hostPlan!);

        if (SystemTable("MSysACEs", out string? acesFailure) is not { } aces)
        {
            return NotWritten(acesFailure);
        }
        IReadOnlyList<SystemRow>? aceRows = SystemTables.Read(_cache, _d, _catalog, _pageCount, "MSysACEs", [("ObjectId", NativeTypes.Long)], out string? readFailure, _overlay);
        if (aceRows is null)
        {
            return NotWritten("MSysACEs: " + readFailure);
        }

        List<uint> releasedPages = [];
        HashSet<uint> releasedSet = [];
        void AddReleasedPage(uint pg)
        {
            if (releasedSet.Add(pg))
            {
                releasedPages.Add(pg);
            }
        }
        foreach (DropTableTargetPlan plan in plans)
        {
            foreach (uint pg in plan.OwnedPages)
            {
                AddReleasedPage(pg);
            }
        }

        if (childRelationPlan is not null)
        {
            // r-def-cat-txn/cat-drop-table-in-relation (call 26), r-fix-cat-txn/cat-drop-table-in-relation
            // (calls 40, 44-51, 82-93), r-def-expr-sql/ddl-drop-and-missing-objects (calls 72, 77):
            // remove foreign/child-side relationship catalog rows and parent hidden .r* logical indexes before dropping the child table.
            foreach (RowId relObjRow in childRelationPlan.RelationObjectRows)
            {
                List<uint> relReleased = [];
                if (!work.Delete(this, _catalog.ObjectTable, relObjRow, catalogDelete: true, releasedAtClose: relReleased))
                {
                    return work.NotWritten();
                }
                foreach (uint pg in relReleased)
                {
                    AddReleasedPage(pg);
                }
            }
            foreach (RowId relAceRow in childRelationPlan.RelationAceRows)
            {
                List<uint> relReleased = [];
                if (!work.Delete(this, aces, relAceRow, catalogDelete: true, releasedAtClose: relReleased))
                {
                    return work.NotWritten();
                }
                foreach (uint pg in relReleased)
                {
                    AddReleasedPage(pg);
                }
            }
            foreach (RowId relRow in childRelationPlan.RelationCatalogRows)
            {
                List<uint> relReleased = [];
                if (!work.Delete(this, childRelationPlan.RelationshipsTable, relRow, catalogDelete: true, releasedAtClose: relReleased))
                {
                    return work.NotWritten();
                }
                foreach (uint pg in relReleased)
                {
                    AddReleasedPage(pg);
                }
            }
            foreach ((uint parentPage, byte[] updatedParentTdef) in childRelationPlan.UpdatedParentTdefs)
            {
                if (!work.Apply(new PageEdit(parentPage, new WholePage(updatedParentTdef), PageRole.Catalog)))
                {
                    return work.NotWritten();
                }
            }
        }

        if (complexColsTable is not null && complexRowsToDelete is { Count: > 0 })
        {
            foreach (SystemRow ccRow in complexRowsToDelete)
            {
                List<uint> ccReleased = [];
                if (!work.Delete(this, complexColsTable, ccRow.Root, releasedAtClose: ccReleased))
                {
                    return work.NotWritten();
                }
                foreach (uint pg in ccReleased)
                {
                    AddReleasedPage(pg);
                }
            }
        }

        foreach (DropTableTargetPlan plan in plans)
        {
            List<uint> objReleased = [];
            // evidence/r-q54-excl-ddl-ix-cmd/qd-deferred-then-ddl-mdb (call 89 DROP TABLE T2):
            // catalogDelete: true allows removing an MSysObjects row with inline LvProp on Jet 4 MDB as well as ACCDB.
            if (!work.Delete(this, _catalog.ObjectTable, plan.Entry.Root, catalogDelete: true, releasedAtClose: objReleased))
            {
                return work.NotWritten();
            }
            foreach (uint pg in objReleased)
            {
                AddReleasedPage(pg);
            }
            if (plan.DeleteAces)
            {
                foreach (SystemRow ace in aceRows.Where(r => r[0].Kind == NativeKind.Long && r[0].Integer == plan.Entry.Id))
                {
                    List<uint> aceReleased = [];
                    if (!work.Delete(this, aces, ace.Root, releasedAtClose: aceReleased))
                    {
                        return work.NotWritten();
                    }
                    foreach (uint pg in aceReleased)
                    {
                        AddReleasedPage(pg);
                    }
                }
            }
        }

        var allocator = new PageAllocator(_cache, _d, _pageCount);
        foreach (uint freed in releasedPages)
        {
            // Verify every owned page is currently allocated in page 1 without editing page 1 during the statement:
            // evidence/r-q15-ddl-open/counter-drop-pages, evidence/r-q54-excl-ddl-ix-cmd/drop-populated-indexed-lval-accdb,
            // r-q54-excl-ddl-ix-cmd/drop-populated-indexed-lval-mdb, r-q73-lab-ready-gate/drop-table-after-drop-index-and-complex-drop-accdb:
            // leave page 1 untouched live and free all owned pages in page 1 at Close.
            if (!allocator.CanFree(p.Overlay, freed, out string? freeFailure))
            {
                return NotWritten(freeFailure);
            }
        }

        foreach (DropTableTargetPlan plan in plans)
        {
            // evidence/r-q54-excl-ddl-ix-cmd/drop-populated-indexed-lval-accdb, r-q54-excl-ddl-ix-cmd/drop-populated-indexed-lval-mdb (page 43 / page 20):
            // ACE deletes secondary OwnedMap slots in ascending slot order (e.g. PK=2, LVAL owned=3, IX=5), then
            // secondary FreeMap slots (LVAL free=4), then table OwnedMap (0) and FreeMap (1).
            if (plan.SameTxnIndexMapClears is not null)
            {
                foreach ((int bitOff, byte bitMask) in plan.SameTxnIndexMapClears)
                {
                    if (!work.Apply(new PageEdit(plan.MapPage, new BitDelta(bitOff, 0, bitMask), PageRole.Map)))
                    {
                        return work.NotWritten();
                    }
                }
            }
            foreach (byte slot in plan.SecondaryOwnedSlots)
            {
                if (!work.Apply(new PageEdit(plan.MapPage, new DataPageDeleteDelta(slot, _d), PageRole.Map)))
                {
                    return work.NotWritten();
                }
            }
            foreach (byte slot in plan.SecondaryFreeSlots)
            {
                if (!work.Apply(new PageEdit(plan.MapPage, new DataPageDeleteDelta(slot, _d), PageRole.Map)))
                {
                    return work.NotWritten();
                }
            }
            IPageDelta tdefDropDelta = plan.InSameTxn
                ? new BytePatch(0, BuildSameTxnDroppedTableDefPage(plan.MapPage))
                : new BytePatch(_d.DataPage.Kind.Offset, [DroppedTableDefKind]);
            if (!work.Apply(new PageEdit(plan.MapPage, new DataPageDeleteDelta(0, _d), PageRole.Map))
                || !work.Apply(new PageEdit(plan.MapPage, new DataPageDeleteDelta(1, _d), PageRole.Map))
                || !work.Apply(new PageEdit(plan.Table.FirstPage, tdefDropDelta, PageRole.Catalog)))
            {
                return work.NotWritten();
            }
        }
        return work.Change(_cache, releasedPages);
    }

    /// <summary>
    /// Empty dropped TableDef image written when a table created inside depth-1 BeginTrans is dropped in the same
    /// transaction before CommitTrans (<c>evidence/r-q53-conv-abspos-subq-loc/txnddl-commit-rollback-accdb</c> page 46,
    /// <c>evidence/r-q53-conv-abspos-subq-loc/txnddl-commit-rollback-mdb</c> page 23).
    /// </summary>
    private byte[] BuildSameTxnDroppedTableDefPage(uint mapPageNumber)
    {
        byte[] page = new byte[_d.PageSize];
        page[0] = DroppedTableDefKind;
        page[1] = 0x01;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(2, 2), 0x0FB7);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(8, 4), 0x00000FF8u);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(12, 4), 0x00000659u);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(24, 4), 1u);
        page[40] = UserTableType;
        page[55] = 0x00;
        page[56] = (byte)(mapPageNumber & 0xFF);
        page[57] = (byte)((mapPageNumber >> 8) & 0xFF);
        page[58] = (byte)((mapPageNumber >> 16) & 0xFF);
        page[59] = 0x01;
        page[60] = (byte)(mapPageNumber & 0xFF);
        page[61] = (byte)((mapPageNumber >> 8) & 0xFF);
        page[62] = (byte)((mapPageNumber >> 16) & 0xFF);
        page[63] = 0xFF;
        page[64] = 0xFF;
        return page;
    }

    /// <summary>
    /// The new table's TableDef (r-q11 create-one-long and create-two-columns; r-q21-ddl-types col-*;
    /// evidence/r-q26-column-order): type 4E, no rows,
    /// the owned and free maps in rows 0 and 1 of its map page, one column block per field in definition order with its
    /// physical number, column id and variable index (a variable column's ordinal among the variable ones, a fixed column's
    /// count of variable ones before it), fixed offsets in definition order (YesNo stays at FixedOffset 0 and advances by 0),
    /// TypeInfo equal to the database's sort order on SQL/ADO (0 for DAO Long; precision | scale &lt;&lt; 8 for ADO Decimal),
    /// AutoNumber header [0x14..0x17] = seed - increment and [0x18..0x1B] = signed increment for COUNTER/AUTOINCREMENT, and
    /// trailing LVAL map entries (2 empty map rows on the map page + 10B TDEF entry each) for Memo/OLE columns.
    /// </summary>
    private TableDefSpec Spec(CreateTableRequest request, uint mapPage)
    {
        uint sortInfo = (uint)_sortOrder.Identifier | ((uint)_sortOrder.Reserved << 16) | ((uint)(byte)_sortOrder.Version << 24);
        List<ColumnSpec> columns = [];
        List<LvalColumnMapSpec> lvalMaps = [];
        ushort fixedOffset = 0;
        ushort variables = 0;
        uint autoNumber = 0;
        int autoNumberIncrement = 1;
        bool anyExplicitOrdinal = false;
        short maxExplicitOrdinal = -1;
        for (int i = 0; i < request.Fields.Count; i++)
        {
            if (request.Fields[i].OrdinalPosition is { } explicitOrd)
            {
                anyExplicitOrdinal = true;
                if (explicitOrd > maxExplicitOrdinal)
                {
                    maxExplicitOrdinal = explicitOrd;
                }
            }
        }
        for (int i = 0; i < request.Fields.Count; i++)
        {
            NewField f = request.Fields[i];
            // evidence/r-q46-dao-ddl-multi/cf-*: on the DAO route, ONLY Text writes sortInfo (09 04 00 00);
            // every other non-Decimal type (including Memo!) writes 00 00 00 00.
            uint typeInfo = request.Route == SchemaRoute.Dao
                ? (f.Type == NewFieldType.Text ? sortInfo : 0u)
                : sortInfo;
            // evidence/r-q49-dt2-draftprops/draft-field-attrs-ordpos-accdb (pages 45 TOrd, 47 TOrdSame) & -mdb (pages 22, 24):
            // explicit OrdinalPosition sets ColumnId (unset trailing field receives max(explicit) + 1) while PhysicalNumber,
            // VariableIndex, and FixedOffset stay in append order and TDEF column descriptors sort stably by ColumnId.
            ushort colId = anyExplicitOrdinal
                ? (ushort)(f.OrdinalPosition ?? (short)(maxExplicitOrdinal + 1))
                : request.IsMakeTable ? (ushort)(i + 1) : (ushort)i;
            if (f.Expression is not null)
            {
                // r-q59-ready-gate/calc-field-expression-accdb (pg1 page 42): on CreateTable (TableDefs.Append),
                // ACE writes NativeTypeOf(f.Type) (e.g. 0x10 for Decimal), whereas attached Fields.Append writes 0x03/0x07 (create-cx-calc).
                // Calculated columns always use Flags=0x02 (variable), ExtendedFlags=0xC0, TypeInfo=0, and Length=509 (Text), 0 (Memo), or 39 (fixed/Decimal).
                byte calcTypeCode = NativeTypeOf(f.Type);
                ushort calcLength = f.Type switch
                {
                    NewFieldType.Text => 509,
                    NewFieldType.Memo => 0,
                    _ => 39,
                };
                columns.Add(new ColumnSpec(f.Name, calcTypeCode, (ushort)i, variables, colId, 0u, VariableColumnFlags, CalculatedColumnExtendedFlags, 0, calcLength));
                variables++;
                if (f.Type == NewFieldType.Memo)
                {
                    byte ownedRow = (byte)(2 + request.AllIndexes.Count + (lvalMaps.Count * 2));
                    byte freeRow = (byte)(ownedRow + 1);
                    lvalMaps.Add(new LvalColumnMapSpec((ushort)i, new RowLocator(mapPage, ownedRow), new RowLocator(mapPage, freeRow)));
                }
                continue;
            }
            switch (f.Type)
            {
                case NewFieldType.YesNo:
                    // Boolean values live in the row's null bitmap: FixedOffset is always 0 and does not advance (r-q21 col-yesno-long, MSysACEs.FInheritable).
                    columns.Add(new ColumnSpec(f.Name, NativeTypes.Boolean, (ushort)i, variables, colId, typeInfo, FixedColumnFlags, 0x00, 0, 1));
                    break;
                case NewFieldType.Byte:
                    columns.Add(new ColumnSpec(f.Name, NativeTypes.Byte, (ushort)i, variables, colId, typeInfo, FixedColumnFlags, 0x00, fixedOffset, 1));
                    fixedOffset += 1;
                    break;
                case NewFieldType.Short:
                    columns.Add(new ColumnSpec(f.Name, NativeTypes.Integer, (ushort)i, variables, colId, typeInfo, FixedColumnFlags, 0x00, fixedOffset, 2));
                    fixedOffset += 2;
                    break;
                case NewFieldType.Long:
                    if (f.VariableLayout)
                    {
                        columns.Add(new ColumnSpec(f.Name, NativeTypes.Long, (ushort)i, variables, colId, typeInfo, VariableColumnFlags, 0x00, 0, 4));
                        variables++;
                    }
                    else
                    {
                        byte longFlags = request.IsAdox && f.Required ? (byte)0x01 : FixedColumnFlags;
                        columns.Add(new ColumnSpec(f.Name, NativeTypes.Long, (ushort)i, variables, colId, typeInfo, longFlags, 0x00, fixedOffset, 4));
                        fixedOffset += 4;
                    }
                    break;
                case NewFieldType.Counter:
                    {
                        int seed = f.Seed ?? 1;
                        int inc = f.Increment ?? 1;
                        autoNumber = unchecked((uint)(seed - inc));
                        autoNumberIncrement = inc;
                        columns.Add(new ColumnSpec(f.Name, NativeTypes.Long, (ushort)i, variables, colId, typeInfo, AutoNumberColumnFlags, 0x00, fixedOffset, 4));
                        fixedOffset += 4;
                        break;
                    }
                case NewFieldType.Currency:
                    if (f.VariableLayout)
                    {
                        columns.Add(new ColumnSpec(f.Name, NativeTypes.Currency, (ushort)i, variables, colId, typeInfo, VariableColumnFlags, 0x00, 0, 8));
                        variables++;
                    }
                    else
                    {
                        columns.Add(new ColumnSpec(f.Name, NativeTypes.Currency, (ushort)i, variables, colId, typeInfo, FixedColumnFlags, 0x00, fixedOffset, 8));
                        fixedOffset += 8;
                    }
                    break;
                case NewFieldType.Single:
                    if (f.VariableLayout)
                    {
                        columns.Add(new ColumnSpec(f.Name, NativeTypes.Single, (ushort)i, variables, colId, typeInfo, VariableColumnFlags, 0x00, 0, 4));
                        variables++;
                    }
                    else
                    {
                        columns.Add(new ColumnSpec(f.Name, NativeTypes.Single, (ushort)i, variables, colId, typeInfo, FixedColumnFlags, 0x00, fixedOffset, 4));
                        fixedOffset += 4;
                    }
                    break;
                case NewFieldType.Double:
                    if (f.VariableLayout)
                    {
                        columns.Add(new ColumnSpec(f.Name, NativeTypes.Double, (ushort)i, variables, colId, typeInfo, VariableColumnFlags, 0x00, 0, 8));
                        variables++;
                    }
                    else
                    {
                        columns.Add(new ColumnSpec(f.Name, NativeTypes.Double, (ushort)i, variables, colId, typeInfo, FixedColumnFlags, 0x00, fixedOffset, 8));
                        fixedOffset += 8;
                    }
                    break;
                case NewFieldType.DateTime:
                    if (f.VariableLayout)
                    {
                        columns.Add(new ColumnSpec(f.Name, NativeTypes.DateTime, (ushort)i, variables, colId, typeInfo, VariableColumnFlags, 0x00, 0, 8));
                        variables++;
                    }
                    else
                    {
                        columns.Add(new ColumnSpec(f.Name, NativeTypes.DateTime, (ushort)i, variables, colId, typeInfo, FixedColumnFlags, 0x00, fixedOffset, 8));
                        fixedOffset += 8;
                    }
                    break;
                case NewFieldType.Binary:
                    columns.Add(new ColumnSpec(f.Name, NativeTypes.Binary, (ushort)i, variables, colId, typeInfo, FixedColumnFlags, 0x00, fixedOffset, (ushort)f.Size));
                    fixedOffset += (ushort)f.Size;
                    break;
                case NewFieldType.VarBinary:
                    columns.Add(new ColumnSpec(f.Name, NativeTypes.Binary, (ushort)i, variables, colId, typeInfo, VariableColumnFlags, 0x00, 0, (ushort)f.Size));
                    variables++;
                    break;
                case NewFieldType.Text:
                    if (f.FixedLayout)
                    {
                        // evidence/r-q77-lab-ready-gate/querydef-action-params-tabledefs-append-and-ansi92-ddl (d131660665.a1 pan1 AnsiT1.C_NChar):
                        // NCHAR(n) is fixed-width Text (Flags=0x03, ExtendedFlags=0x00, Length=n*2).
                        columns.Add(new ColumnSpec(f.Name, NativeTypes.Text, (ushort)i, variables, colId, typeInfo, FixedColumnFlags, 0x00, fixedOffset, (ushort)(f.Size * 2)));
                        fixedOffset += (ushort)(f.Size * 2);
                    }
                    else
                    {
                        columns.Add(new ColumnSpec(f.Name, NativeTypes.Text, (ushort)i, variables, colId, typeInfo, request.IsAdox && f.Required ? (byte)0x00 : VariableColumnFlags, f.UnicodeCompression ? (byte)0x01 : (byte)0x00, 0, (ushort)(f.Size * 2)));
                        variables++;
                    }
                    break;
                case NewFieldType.Ole:
                case NewFieldType.Memo:
                    {
                        byte typeCode = f.Type == NewFieldType.Memo ? NativeTypes.Memo : NativeTypes.Ole;
                        byte extFlags = f.Type == NewFieldType.Memo && f.UnicodeCompression ? (byte)0x01 : (byte)0x00;
                        columns.Add(new ColumnSpec(f.Name, typeCode, (ushort)i, variables, colId, typeInfo, VariableColumnFlags, extFlags, 0, 0));
                        variables++;
                        // Inline constraint index maps take rows 2..2+I-1; LVAL (owned, free) pairs follow (evidence/r-q34-ddl-sweep/lval-pk-*).
                        byte ownedRow = (byte)(2 + request.AllIndexes.Count + (lvalMaps.Count * 2));
                        byte freeRow = (byte)(ownedRow + 1);
                        lvalMaps.Add(new LvalColumnMapSpec((ushort)i, new RowLocator(mapPage, ownedRow), new RowLocator(mapPage, freeRow)));
                        break;
                    }
                case NewFieldType.Guid:
                    if (request.Route == SchemaRoute.Dao || request.IsAdox)
                    {
                        // evidence/r-q46-dao-ddl-multi/cf-guid-accdb, cf-guid-mdb, cf-multi-mixed-*:
                        // DAO/ADOX Guid is fixed 16B; ADOX AutoGenerate writes Flags=0x43, Required writes 0x01.
                        byte guidFlags = f.AutoGenerateGuid
                            ? (byte)(FixedColumnFlags | 0x40)
                            : (request.IsAdox && f.Required ? (byte)0x01 : FixedColumnFlags);
                        columns.Add(new ColumnSpec(f.Name, NativeTypes.Guid, (ushort)i, variables, colId, typeInfo, guidFlags, 0x00, fixedOffset, 16));
                        fixedOffset += 16;
                    }
                    else
                    {
                        columns.Add(new ColumnSpec(f.Name, NativeTypes.Guid, (ushort)i, variables, colId, typeInfo, VariableColumnFlags, 0x00, 0, 16));
                        variables++;
                    }
                    break;
                case NewFieldType.Decimal:
                    {
                        // ADO DECIMAL(p, s): TypeInfo = precision | (scale << 8), fixed 17 bytes (r-q21 col-decimal-ado*, r-q36 create-nullfix-mdb);
                        // SELECT ... INTO computed Decimal: variable Flags 0x02, Length 13 (0x000D) (r-q52-ddl-make-domain/maketable-expr-agg-dao-accdb page 57 offset 0x87, maketable-expr-agg-dao-mdb page 34 offset 0x87).
                        uint decimalInfo = f.Precision | ((uint)f.Scale << 8);
                        if (f.VariableLayout)
                        {
                            columns.Add(new ColumnSpec(f.Name, NativeTypes.Numeric, (ushort)i, variables, colId, decimalInfo, VariableColumnFlags, 0x00, 0, 13));
                            variables++;
                        }
                        else
                        {
                            columns.Add(new ColumnSpec(f.Name, NativeTypes.Numeric, (ushort)i, variables, colId, decimalInfo, FixedColumnFlags, 0x00, fixedOffset, 17));
                            fixedOffset += 17;
                        }
                        break;
                    }
                case NewFieldType.BigInt:
                    if (request.Route == SchemaRoute.Dao)
                    {
                        // evidence/r-q47-bigint-expr-edges/bi-dao-createfield-addnew-accdb (page 42):
                        // DAO CreateField(..., dbBigInt=16) writes TypeCode 0x13, fixed Flags 0x03, Length 8, TypeInfo 0.
                        columns.Add(new ColumnSpec(f.Name, NativeTypes.BigInt, (ushort)i, variables, colId, 0u, FixedColumnFlags, 0x00, fixedOffset, 8));
                        fixedOffset += 8;
                    }
                    else
                    {
                        // ACCDB BIGINT (SQL/ADO): TypeCode 0x13 (19), variable Flags 0x02, Length 8, TypeInfo = sortInfo
                        // (evidence/r-q44-ddl-alter-types/ext-bigint-create-accdb-*, ext-both-accdb-dao, r-q36 create-nullfix-ext-accdb).
                        columns.Add(new ColumnSpec(f.Name, NativeTypes.BigInt, (ushort)i, variables, colId, typeInfo, VariableColumnFlags, 0x00, 0, 8));
                        variables++;
                    }
                    break;
                case NewFieldType.DateTime2:
                    {
                        // ACCDB DATETIME2: TypeCode 0x14 (20), fixed Flags 0x03, Length 42 (0x2A), TypeInfo 0x00000000 on DAO
                        // (evidence/r-q49-dt2-draftprops/dt2-dao-createfield-addnew-accdb page 42) and 0x00000009 on SQL/ADO
                        // (evidence/r-q44-ddl-alter-types/ext-datetime2-create-accdb-*, ext-both-accdb-dao, r-q36 create-nullfix-ext-accdb).
                        uint dt2TypeInfo = request.Route == SchemaRoute.Dao ? 0u : DateTime2TypeInfo;
                        columns.Add(new ColumnSpec(f.Name, NativeTypes.ExtendedDateTime, (ushort)i, variables, colId, dt2TypeInfo, FixedColumnFlags, 0x00, fixedOffset, 42));
                        fixedOffset += 42;
                        break;
                    }
                default:
                    throw new InvalidOperationException($"Unchecked field type {f.Type}.");
            }
        }
        List<ColumnSpec> orderedColumns = anyExplicitOrdinal
            ? [.. columns.OrderBy(static c => c.ColumnId)]
            : columns;
        return new TableDefSpec(
            TableType: UserTableType,
            RowCount: 0,
            AutoNumber: autoNumber,
            MaxColumns: (ushort)orderedColumns.Count,
            VariableColumns: variables,
            OwnedMap: new RowLocator(mapPage, 0),
            FreeMap: new RowLocator(mapPage, 1),
            Columns: orderedColumns,
            PhysicalIndexes: [],
            LogicalIndexes: [],
            LvalColumnMaps: lvalMaps,
            AutoNumberIncrement: autoNumberIncrement);
    }

    private static byte NativeTypeOf(NewFieldType type) => type switch
    {
        NewFieldType.YesNo => NativeTypes.Boolean,
        NewFieldType.Byte => NativeTypes.Byte,
        NewFieldType.Short => NativeTypes.Integer,
        NewFieldType.Long or NewFieldType.Counter => NativeTypes.Long,
        NewFieldType.Currency => NativeTypes.Currency,
        NewFieldType.Single => NativeTypes.Single,
        NewFieldType.Double => NativeTypes.Double,
        NewFieldType.DateTime => NativeTypes.DateTime,
        NewFieldType.Binary or NewFieldType.VarBinary => NativeTypes.Binary,
        NewFieldType.Text => NativeTypes.Text,
        NewFieldType.Ole => NativeTypes.Ole,
        NewFieldType.Memo => NativeTypes.Memo,
        NewFieldType.Guid => NativeTypes.Guid,
        NewFieldType.Decimal => NativeTypes.Numeric,
        NewFieldType.BigInt => NativeTypes.BigInt,
        NewFieldType.DateTime2 => NativeTypes.ExtendedDateTime,
        _ => 0,
    };

    /// <summary>
    /// A TableDef spec with one more index (r-q11 create-primary-key and create-then-index; r-q21-ddl-types ix-*;
    /// r-q34-ddl-sweep/lval-pk-uq-alltypes-*, ix-cat1b-*, ix-nonuq-rows-*, uqix-*): physical indexes and their 12-byte
    /// stats blocks stay in creation order; logical indexes keep their creation-order <c>LogicalNumber</c> while the
    /// logical array and names are sorted in General Legacy (<c>1033/0</c>) name order (FMT1-INDEX-ENUM); per-column
    /// slot flags 0x01 ascending / 0x00 descending; physical flags 0x89 for primary key (logical type 1) or
    /// 0x80 | Unique(0x01) | IgnoreNull(0x02) | DisallowNull(0x08) (logical type 0).
    /// </summary>
    private TableDefSpec WithIndex(
        TableDefSpec spec,
        NewIndex index,
        RowLocator map,
        uint leaf,
        uint entryCount = 0,
        uint uniqueEntryCount = 0)
    {
        string[] specNames = [.. spec.Columns.Select(c => c.Name)];
        List<IndexColumn> keyCols = [];
        for (int i = 0; i < index.Fields.Count; i++)
        {
            if (!TryMatchFieldName(index.Fields[i], specNames, out int idx, out string? undecided) || idx < 0)
            {
                throw new InvalidOperationException(undecided ?? $"Unchecked index field {index.Fields[i]}.");
            }
            ColumnSpec column = spec.Columns[idx];
            bool desc = index.Descending is not null && index.Descending[i];
            keyCols.Add(new IndexColumn(column.PhysicalNumber, !desc, desc ? DescendingColumnFlags : AscendingColumnFlags));
        }
        byte flags = index.PrimaryKey
            ? PrimaryKeyIndexFlags
            : (byte)(PlainIndexFlags
                | (index.Unique ? UniqueIndexFlag : 0)
                | (index.IgnoreNull ? IgnoreNullIndexFlag : 0)
                | (index.DisallowNull ? DisallowNullIndexFlag : 0));
        var physical = new PhysicalIndexSpec(keyCols, map, leaf, flags, entryCount, uniqueEntryCount);
        var logical = new LogicalIndexSpec(
            index.Name,
            (uint)spec.LogicalIndexes.Count,
            (uint)spec.PhysicalIndexes.Count,
            index.PrimaryKey ? _d.IndexDescriptor.PrimaryKeyType : (byte)0);
        List<LogicalIndexSpec> logicals = [.. spec.LogicalIndexes];
        if (logicals.Count == 0)
        {
            logicals.Add(logical);
        }
        else
        {
            int at = logicals.FindIndex(existing => CompareLogicalIndexNames(logical.Name, existing.Name) < 0);
            logicals.Insert(at < 0 ? logicals.Count : at, logical);
        }
        return spec with { PhysicalIndexes = [.. spec.PhysicalIndexes, physical], LogicalIndexes = logicals };
    }

    /// <summary>
    /// Validate adding <paramref name="newIndex"/> beside <paramref name="table"/>'s existing indexes
    /// (evidence/r-q34-ddl-sweep/ix-cat1b-*, ix-nonuq-rows-withpk-*, uqix-*; FMT1-INDEX-ENUM
    /// evidence/r-q-fmt-sort/index-enum-order-accdb): non-relationship 1-to-1 indexes, &lt; 32 total, no duplicate
    /// name or second primary key, and General Legacy (<c>1033/0</c>) with ASCII <c>[A-Za-z0-9_]</c> names when 2+
    /// logical indexes must be ordered.
    /// </summary>
    private bool TryFindMatchingPhysicalIndex(TableDefinition table, NewIndex index, out int physicalNumber)
    {
        physicalNumber = -1;
        string[] colNames = [.. table.Columns.Select(c => c.Name)];
        int[] targetPhysCols = new int[index.Fields.Count];
        byte[] targetColFlags = new byte[index.Fields.Count];
        for (int i = 0; i < index.Fields.Count; i++)
        {
            if (!TryMatchFieldName(index.Fields[i], colNames, out int idx, out _) || idx < 0)
            {
                return false;
            }
            targetPhysCols[i] = table.Columns[idx].PhysicalNumber;
            bool desc = index.Descending is not null && index.Descending[i];
            targetColFlags[i] = desc ? DescendingColumnFlags : AscendingColumnFlags;
        }
        byte targetFlags = index.PrimaryKey
            ? PrimaryKeyIndexFlags
            : (byte)(PlainIndexFlags
                | (index.Unique ? UniqueIndexFlag : 0)
                | (index.IgnoreNull ? IgnoreNullIndexFlag : 0)
                | (index.DisallowNull ? DisallowNullIndexFlag : 0));
        for (int p = 0; p < table.PhysicalIndexes.Count; p++)
        {
            // Restrict alias targets to plain user physical indexes (never PK or FK physical indexes:
            // evidence/r-q52-ddl-make-domain/dao-idx-delete-accdb, dao-idx-delete-mdb records IX_Alias -> IX_K).
            if (table.LogicalIndexes.Any(li => li.PhysicalNumber == p
                && (li.IndexType == _d.IndexDescriptor.PrimaryKeyType || li.IndexType == _d.IndexDescriptor.ForeignKeyType)))
            {
                continue;
            }
            PhysicalIndex existing = table.PhysicalIndexes[p];
            if (existing.Flags != targetFlags || existing.Columns.Count != targetPhysCols.Length)
            {
                continue;
            }
            bool match = true;
            for (int c = 0; c < targetPhysCols.Length; c++)
            {
                if (existing.Columns[c].PhysicalNumber != targetPhysCols[c]
                    || existing.Columns[c].Flags != targetColFlags[c])
                {
                    match = false;
                    break;
                }
            }
            if (match)
            {
                physicalNumber = p;
                return true;
            }
        }
        return false;
    }

    private CompiledChange CompileCreateAliasedIndex(
        FileParticipant p,
        CatalogEntry entry,
        TableDefinition table,
        NewIndex index,
        uint physicalNumber,
        ulong dateUpdateBits)
    {
        var work = new Work(p);
        if (TableDefEncoder.SpecOf(table, out string? specFailure) is not { } spec)
        {
            return NotWritten($"{entry.Name}'s TableDef: {specFailure}");
        }
        if (PinCopy(table.FirstPage) is not { } stored || !LiveTableDefMatchesStored(stored, spec))
        {
            return NotWritten($"{entry.Name}'s TableDef page {table.FirstPage} holds bytes its re-encoding does not reproduce: rewriting it would lose them (R-PRESERVE-1)");
        }
        var logical = new LogicalIndexSpec(index.Name, LowestUnusedLogicalIndexId(spec.LogicalIndexes), physicalNumber, 0);
        List<LogicalIndexSpec> logicals = [.. spec.LogicalIndexes];
        int at = logicals.FindIndex(existing => CompareLogicalIndexNames(logical.Name, existing.Name) < 0);
        logicals.Insert(at < 0 ? logicals.Count : at, logical);
        TableDefSpec newSpec = spec with { LogicalIndexes = logicals };
        int maxSinglePage = _d.PageSize - _d.TableDef.ContinuationDataOffset;
        int encodedLen = EncodedTableDefLength(newSpec);
        if (encodedLen > maxSinglePage)
        {
            return NotWritten($"{entry.Name}'s TableDef with aliased index {index.Name} needs {encodedLen} bytes, exceeding one single-page TableDef ({maxSinglePage} bytes)");
        }
        byte[] tdef = EncodeTableDefPreservingTail(newSpec, stored);
        if (!work.Apply(new PageEdit(table.FirstPage, new WholePage(tdef), PageRole.Catalog)))
        {
            return work.NotWritten();
        }
        if (!work.SetDateUpdate(this, entry, dateUpdateBits))
        {
            return work.NotWritten();
        }
        return work.Change(_cache);
    }

    private CompiledChange CompileDropAliasedIndex(
        FileParticipant p,
        CatalogEntry entry,
        TableDefinition table,
        byte[] newTdefBytes,
        ulong dateUpdateBits)
    {
        var work = new Work(p);
        if (!work.Apply(new PageEdit(table.FirstPage, new WholePage(newTdefBytes), PageRole.Catalog)))
        {
            return work.NotWritten();
        }
        if (!work.SetDateUpdate(this, entry, dateUpdateBits))
        {
            return work.NotWritten();
        }
        return work.Change(_cache);
    }

    private SchemaRefusal? ExistingIndexesRefusal(TableDefinition table, NewIndex newIndex, SchemaRoute route = SchemaRoute.Sql)
    {
        bool isDao = route == SchemaRoute.Dao;
        if (!isDao && table.LogicalIndexes.Count != table.PhysicalIndexes.Count)
        {
            return new SchemaRefusal(null, "CREATE INDEX on a table with relationship or aliased logical indexes is not recorded (DDL-SWEEP-2)");
        }
        if (table.LogicalIndexes.Count >= 32)
        {
            return new SchemaRefusal(null, $"CREATE INDEX {newIndex.Name}: table already has {table.LogicalIndexes.Count} indexes (ACE limit 32)");
        }
        if (table.LogicalIndexes.Count == 0)
        {
            return null;
        }
        if (!SupportsLogicalIndexNameSortOrder())
        {
            return new SchemaRefusal(null, $"CREATE INDEX {newIndex.Name} on a table with existing indexes under sort order {_sortOrder}: logical index name sort order is recorded only for General (1033/0, 1033/1) and supported LocaleTextKeys sort orders (FMT1-INDEX-ENUM)");
        }
        int count = table.LogicalIndexes.Count;
        bool[] seenLogical = new bool[count];
        bool[] seenPhysical = new bool[count];
        string[] existingNames = new string[count];
        for (int i = 0; i < count; i++)
        {
            LogicalIndex li = table.LogicalIndexes[i];
            if (li.Number < 0 || li.Number >= count || seenLogical[li.Number])
            {
                return new SchemaRefusal(null, "CREATE INDEX on a table with non-contiguous logical/physical index numbering (e.g. after DROP INDEX) is not recorded");
            }
            seenLogical[li.Number] = true;
            if (!isDao)
            {
                bool allowedSqlChildFk = route == SchemaRoute.Sql
                    && li.IndexType == _d.IndexDescriptor.ForeignKeyType
                    && li.RelatedTable != 0
                    && li.RelatedTableType == ChildRelatedTableType;
                if (!allowedSqlChildFk
                    && ((li.IndexType != 0 && li.IndexType != _d.IndexDescriptor.PrimaryKeyType)
                        || li.RelatedTable != 0 || li.RelatedTableType != 0 || li.RelatedIndex != 0xFFFFFFFFu))
                {
                    return new SchemaRefusal(null, $"CREATE INDEX on a table with relationship logical index '{li.Name}' (type 0x{li.IndexType:X2}) is not recorded (DDL-SWEEP-2)");
                }
                if (li.PhysicalNumber < 0 || li.PhysicalNumber >= count || seenPhysical[li.PhysicalNumber])
                {
                    return new SchemaRefusal(null, "CREATE INDEX on a table with non-contiguous logical/physical index numbering (e.g. after DROP INDEX) is not recorded");
                }
                seenPhysical[li.PhysicalNumber] = true;
            }
            else if (li.PhysicalNumber < 0 || li.PhysicalNumber >= table.PhysicalIndexes.Count)
            {
                return new SchemaRefusal(null, "CREATE INDEX on a table with non-contiguous logical/physical index numbering (e.g. after DROP INDEX) is not recorded");
            }
            bool isParentRelIndex = isDao && li.IndexType == _d.IndexDescriptor.ForeignKeyType && li.Name.StartsWith(".r", StringComparison.Ordinal);
            bool isSeparatedDaoFk = isDao && li.IndexType == _d.IndexDescriptor.ForeignKeyType && IsSeparatedBeforeHyphen(li.Name, newIndex.Name) && CanEncodeForLogicalIndexSort(li.Name);
            bool prevIsParentRel = i > 0
                && isDao
                && table.LogicalIndexes[i - 1].IndexType == _d.IndexDescriptor.ForeignKeyType
                && table.LogicalIndexes[i - 1].Name.StartsWith(".r", StringComparison.Ordinal);
            bool isSeparatedVersionHistory = li.IndexType == 0
                && li.Name.StartsWith("VersionHistory_", StringComparison.Ordinal)
                && IsSeparatedBeforeHyphen(li.Name, newIndex.Name)
                && (i == 0 || prevIsParentRel || IsSeparatedBeforeHyphen(table.LogicalIndexes[i - 1].Name, li.Name))
                && (i + 1 == count || IsSeparatedBeforeHyphen(li.Name, table.LogicalIndexes[i + 1].Name))
                && CanEncodeForLogicalIndexSort(li.Name);
            if (!isParentRelIndex && !isSeparatedDaoFk && !isSeparatedVersionHistory && !CanCompareLogicalIndexName(li.Name))
            {
                return new SchemaRefusal(null, $"logical index name '{li.Name}': logical index name sort order is recorded only for ASCII [A-Za-z0-9_] names under supported sort orders (FMT1-INDEX-ENUM Open)");
            }
            if (i > 0 && CompareLogicalIndexNames(table.LogicalIndexes[i - 1].Name, li.Name) >= 0)
            {
                return new SchemaRefusal(null, $"existing logical indexes '{table.LogicalIndexes[i - 1].Name}' and '{li.Name}' are not in supported logical index name order");
            }
            existingNames[i] = li.Name;
        }
        if (!TryMatchFieldName(newIndex.Name, existingNames, out int dupIdx, out string? dupUndecided))
        {
            return new SchemaRefusal(null, dupUndecided);
        }
        if (dupIdx >= 0)
        {
            return isDao
                ? new SchemaRefusal(3284, null)
                : new SchemaRefusal(null, $"index {newIndex.Name} already exists on the table");
        }
        if (!CanCompareLogicalIndexName(newIndex.Name))
        {
            return new SchemaRefusal(null, $"logical index name '{newIndex.Name}': logical index name sort order is recorded only for ASCII [A-Za-z0-9_] names under supported sort orders (FMT1-INDEX-ENUM Open)");
        }
        if (newIndex.PrimaryKey && table.LogicalIndexes.Any(li => li.IndexType == _d.IndexDescriptor.PrimaryKeyType))
        {
            return isDao
                ? new SchemaRefusal(3283, null)
                : new SchemaRefusal(null, $"index {newIndex.Name}: table already has a primary key");
        }
        return null;
    }

    private SortDescriptor? GeneralIndexNameSort() =>
        _sortOrder is { Identifier: TextSortOrder.GeneralIdentifier, Reserved: 0, Version: 0 or 1 }
            ? SortDescriptors.For(_sortOrder, out _)
            : null;

    private bool SupportsLogicalIndexNameSortOrder() =>
        GeneralIndexNameSort() is not null
        || (_sortOrder is { Reserved: 0, Version: 0 } && LocaleTextKeys.IsSupported(_sortOrder));

    private bool CanEncodeForLogicalIndexSort(string name)
    {
        if (GeneralIndexNameSort() is not null)
        {
            return true;
        }
        if (_sortOrder is not { Reserved: 0, Version: 0 } || !LocaleTextKeys.IsSupported(_sortOrder))
        {
            return false;
        }
        byte[] buf = new byte[LocaleTextKeys.MaxFieldBytesFor(name.Length)];
        return LocaleTextKeys.TryEncode(_sortOrder, name, ascending: true, buf, out _, TextKeyExtent.IndexedPrefix);
    }

    private bool CanCompareLogicalIndexName(string name) =>
        IsAsciiIndexSortName(name) && CanEncodeForLogicalIndexSort(name);

    private List<LogicalIndexSpec> InsertLogicalIndexInOrder(IReadOnlyList<LogicalIndexSpec> existingLogicals, LogicalIndexSpec added)
    {
        List<LogicalIndexSpec> logicals = [.. existingLogicals];
        if (logicals.Count == 0)
        {
            logicals.Add(added);
            return logicals;
        }
        int at = logicals.FindIndex(existing => CompareLogicalIndexNames(added.Name, existing.Name) < 0);
        logicals.Insert(at < 0 ? logicals.Count : at, added);
        return logicals;
    }

    private SchemaRefusal? ValidateInternalLogicalIndexInsertion(TableDefinition table, string tableName, string newIndexName)
    {
        if (table.LogicalIndexes.Count >= 32)
        {
            return new SchemaRefusal(null, $"adding logical index '{newIndexName}' on table '{tableName}': table already has {table.LogicalIndexes.Count} logical indexes (ACE limit 32)");
        }
        if (table.LogicalIndexes.Count == 0)
        {
            return null;
        }
        if (!SupportsLogicalIndexNameSortOrder())
        {
            return new SchemaRefusal(null, $"adding logical index '{newIndexName}' on '{tableName}' with existing indexes under sort order {_sortOrder}: logical index name sort order is recorded only for General (1033/0, 1033/1) and supported LocaleTextKeys sort orders (FMT1-INDEX-ENUM)");
        }
        bool newAsciiComparable = CanCompareLogicalIndexName(newIndexName);
        bool newEncodable = newAsciiComparable || CanEncodeForLogicalIndexSort(newIndexName);
        bool newStartsAscii = newIndexName.Length > 0 && IsAsciiIndexSortChar(newIndexName[0]);
        int count = table.LogicalIndexes.Count;
        for (int i = 0; i < count; i++)
        {
            LogicalIndex li = table.LogicalIndexes[i];
            bool liIsAscii = CanCompareLogicalIndexName(li.Name);
            bool liIsParentRel = li.Name.StartsWith(".r", StringComparison.Ordinal) && CanEncodeForLogicalIndexSort(li.Name);
            bool prevIsParentRel = i > 0 && table.LogicalIndexes[i - 1].Name.StartsWith(".r", StringComparison.Ordinal);
            bool nextIsParentRel = i + 1 < count && table.LogicalIndexes[i + 1].Name.StartsWith(".r", StringComparison.Ordinal);
            bool liSeparatedFromNeighbors =
                (i == 0 || prevIsParentRel || IsSeparatedBeforeHyphen(table.LogicalIndexes[i - 1].Name, li.Name))
                && (i + 1 == count || nextIsParentRel || IsSeparatedBeforeHyphen(li.Name, table.LogicalIndexes[i + 1].Name));
            bool liComparable = liIsAscii
                || liIsParentRel
                || (IsSeparatedBeforeHyphen(li.Name, newIndexName) && liSeparatedFromNeighbors && CanEncodeForLogicalIndexSort(li.Name));
            if (!liComparable)
            {
                return new SchemaRefusal(null, $"logical index name '{li.Name}' on '{tableName}': logical index name sort order is recorded only for ASCII [A-Za-z0-9_] names under supported sort orders (FMT1-INDEX-ENUM Open)");
            }
            bool pairComparable = newAsciiComparable
                || (newEncodable && (IsSeparatedBeforeHyphen(newIndexName, li.Name) || (liIsParentRel && newStartsAscii)));
            if (!pairComparable)
            {
                return new SchemaRefusal(null, $"logical index name '{newIndexName}' on '{tableName}': logical index name sort order against '{li.Name}' is recorded only for ASCII [A-Za-z0-9_] names or names separated before any punctuation under supported sort orders (FMT1-INDEX-ENUM Open)");
            }
            if (i > 0 && CompareLogicalIndexNames(table.LogicalIndexes[i - 1].Name, li.Name) >= 0)
            {
                return new SchemaRefusal(null, $"existing logical indexes '{table.LogicalIndexes[i - 1].Name}' and '{li.Name}' on '{tableName}' are not in supported logical index name order");
            }
            switch (FieldNameComparison.ConstraintNameLookupClashOf(li.Name, newIndexName, _sortOrder, out string? clashUndecided))
            {
                case FieldNameClash.Duplicate:
                    return new SchemaRefusal(null, $"logical index '{newIndexName}' clashes with existing logical index '{li.Name}' on '{tableName}'");
                case FieldNameClash.Undecided:
                    return new SchemaRefusal(null, clashUndecided);
            }
        }
        return null;
    }

    private int CompareLogicalIndexNames(string left, string right)
    {
        if (GeneralIndexNameSort() is { } sort)
        {
            return TextOrder.Compare(sort, left, right);
        }
        if (_sortOrder is { Reserved: 0, Version: 0 } && LocaleTextKeys.IsSupported(_sortOrder))
        {
            byte[] bufA = new byte[LocaleTextKeys.MaxFieldBytesFor(left.Length)];
            byte[] bufB = new byte[LocaleTextKeys.MaxFieldBytesFor(right.Length)];
            if (LocaleTextKeys.TryEncode(_sortOrder, left, ascending: true, bufA, out int lenA, TextKeyExtent.IndexedPrefix)
                && LocaleTextKeys.TryEncode(_sortOrder, right, ascending: true, bufB, out int lenB, TextKeyExtent.IndexedPrefix))
            {
                return bufA.AsSpan(0, lenA).SequenceCompareTo(bufB.AsSpan(0, lenB));
            }
        }
        throw new InvalidOperationException($"Unchecked sort order {_sortOrder} when sorting logical indexes '{left}' vs '{right}'.");
    }

    /// <summary>
    /// ASCII letters, digits, and underscore: the recorded name-sort domain of <c>FMT1-INDEX-ENUM</c>
    /// (<c>evidence/r-q-fmt-sort/index-enum-order-accdb</c>: <c>_first &lt; 0_ix &lt; a_ix &lt; B_ix &lt; M_ix &lt; PK_T &lt; Z_ix</c>;
    /// other punctuation and non-ASCII letters are Open).
    /// </summary>
    private static bool IsAsciiIndexSortName(string name)
    {
        if (name.Length == 0)
        {
            return false;
        }
        foreach (char c in name)
        {
            if (!IsAsciiIndexSortChar(c))
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsAsciiIndexSortChar(char c) =>
        (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_';

    /// <summary>
    /// Admits an ASCII hyphenated DAO Relation name (e.g. <c>R_update-cascade</c>, <c>R_delete-cascade</c> in
    /// <c>evidence/r-fix-expr-sql/fk-actions-dao-relations</c> calls 64–70, 119–125) under General collation when every
    /// existing logical index on the child table separates from <paramref name="name"/> strictly before any hyphen,
    /// using only ASCII <c>[A-Za-z0-9_]</c> characters whose sort order is decided by <c>FMT1-INDEX-ENUM</c>.
    /// Neighbours whose relative order would depend on where <c>'-'</c> sorts against <c>'_'</c>/<c>'0'</c>/<c>'a'</c>
    /// remain refused.
    /// </summary>
    private bool CanCompareHyphenatedDaoFkNameAgainstExisting(string name, TableDefinition? childTable)
    {
        if (childTable is null
            || GeneralIndexNameSort() is null
            || name.Length == 0
            || name[0] == '-'
            || name[^1] == '-'
            || name.Contains("--", StringComparison.Ordinal))
        {
            return false;
        }
        bool hasHyphen = false;
        foreach (char c in name)
        {
            if (c == '-')
            {
                hasHyphen = true;
            }
            else if (!IsAsciiIndexSortChar(c))
            {
                return false;
            }
        }
        if (!hasHyphen)
        {
            return false;
        }
        foreach (LogicalIndex existing in childTable.LogicalIndexes)
        {
            if (!IsSeparatedBeforeHyphen(name, existing.Name))
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsSeparatedBeforeHyphen(string left, string right)
    {
        int minLen = Math.Min(left.Length, right.Length);
        for (int i = 0; i < minLen; i++)
        {
            char a = left[i];
            char b = right[i];
            if (!IsAsciiIndexSortChar(a) || !IsAsciiIndexSortChar(b))
            {
                return false;
            }
            if (char.ToUpperInvariant(a) != char.ToUpperInvariant(b))
            {
                return true;
            }
        }
        return false;
    }

    private sealed class ByteArrayEqualityComparer : IEqualityComparer<byte[]>
    {
        public static readonly ByteArrayEqualityComparer Instance = new();

        public bool Equals(byte[]? x, byte[]? y) =>
            ReferenceEquals(x, y) || (x is not null && y is not null && x.AsSpan().SequenceEqual(y));

        public int GetHashCode(byte[] obj)
        {
            var hash = new HashCode();
            hash.AddBytes(obj);
            return hash.ToHashCode();
        }
    }

    /// <summary>
    /// Validate an index against the recorded shapes (r-q11, r-q21-ddl-types, r-q44-ddl-alter-types/ixtype-*): valid name,
    /// 1–2 distinct Long or Text columns (or single-column Double, DateTime, GUID ASC/DESC, or ascending Memo for
    /// <c>CREATE [UNIQUE] INDEX</c> without PRIMARY/DISALLOW NULL/IGNORE NULL), recorded option combinations (no WITH PRIMARY
    /// + DISALLOW/IGNORE NULL, no DISALLOW NULL + IGNORE NULL).
    /// </summary>
    private SchemaRefusal? IndexRefusal(NewIndex index, IReadOnlyList<(string Name, byte TypeCode, bool IsCalculated, bool IsFixedText)> fields, bool allowText, bool allowExtendedCreateIndexTypes = false, SchemaRoute route = SchemaRoute.Sql)
    {
        bool isDao = route == SchemaRoute.Dao;
        if (!IsValidName(index.Name))
        {
            return isDao
                ? new SchemaRefusal(3125, null)
                : new SchemaRefusal(null, $"index name {index.Name}: an invalid index name's error is not recorded");
        }
        if (index.PrimaryKey && (index.DisallowNull || index.IgnoreNull))
        {
            return new SchemaRefusal(null, $"index {index.Name} combines WITH PRIMARY with DISALLOW/IGNORE NULL (not recorded in r-q21-ddl-types)");
        }
        if (!isDao && index.DisallowNull && index.IgnoreNull)
        {
            return new SchemaRefusal(null, $"index {index.Name} combines DISALLOW NULL and IGNORE NULL (not recorded in r-q21-ddl-types)");
        }
        bool allAsc = index.Descending is null || index.Descending.All(d => !d);
        bool sqlNonUniqueAsc = route == SchemaRoute.Sql
            && !index.Unique
            && !index.PrimaryKey
            && !index.DisallowNull
            && !index.IgnoreNull
            && allAsc;
        if (index.Fields.Count is < 1 or > 3)
        {
            return isDao && index.Fields.Count == 0
                ? new SchemaRefusal(3264, null)
                : new SchemaRefusal(null, $"index {index.Name} of {index.Fields.Count} fields (r-q11/r-q21 record 1–2 field indexes; r-q58/r-q61 record supported 3-column SQL indexes)");
        }
        if (index.Descending is not null && index.Descending.Count != index.Fields.Count)
        {
            return new SchemaRefusal(null, $"index {index.Name} Descending length {index.Descending.Count} does not match Fields length {index.Fields.Count}");
        }
        string[] fieldNames = [.. fields.Select(f => f.Name)];
        List<string> seen = [];
        var matchedFields = new (string Name, byte TypeCode, bool IsCalculated, bool IsFixedText)[index.Fields.Count];
        for (int i = 0; i < index.Fields.Count; i++)
        {
            string fieldName = index.Fields[i];
            if (!TryMatchFieldName(fieldName, seen, out int seenIdx, out string? dupUndecided))
            {
                return new SchemaRefusal(null, dupUndecided);
            }
            if (seenIdx >= 0)
            {
                return isDao
                    ? new SchemaRefusal(3285, null)
                    : new SchemaRefusal(null, $"index {index.Name} repeats field {fieldName}");
            }
            seen.Add(fieldName);
            if (!TryMatchFieldName(fieldName, fieldNames, out int matchedIdx, out string? lookupUndecided))
            {
                return new SchemaRefusal(null, lookupUndecided);
            }
            if (matchedIdx < 0)
            {
                return isDao
                    ? new SchemaRefusal(3409, fieldName)
                    : new SchemaRefusal(null, $"index {index.Name} names field {fieldName}, which the table does not have once (ACE's refusal is not recorded)");
            }
            matchedFields[i] = fields[matchedIdx];
        }
        bool allowed3ColLong = index.Fields.Count == 3
            && !index.PrimaryKey
            && !index.DisallowNull
            && !index.IgnoreNull
            && route == SchemaRoute.Sql
            && matchedFields.All(f => f.TypeCode == NativeTypes.Long);
        bool allowed3ColTextLongDouble = index.Fields.Count == 3
            && sqlNonUniqueAsc
            && matchedFields[0].TypeCode == NativeTypes.Text
            && matchedFields[1].TypeCode == NativeTypes.Long
            && matchedFields[2].TypeCode == NativeTypes.Double;
        if (index.Fields.Count == 3 && !allowed3ColLong && !allowed3ColTextLongDouble)
        {
            return new SchemaRefusal(null, $"index {index.Name} of {index.Fields.Count} fields (r-q11/r-q21 record 1–2 field indexes; r-q58/r-q61 record supported 3-column SQL indexes)");
        }
        for (int i = 0; i < matchedFields.Length; i++)
        {
            string fieldName = index.Fields[i];
            if (matchedFields[i].IsCalculated)
            {
                return new SchemaRefusal(null, $"index {index.Name} on calculated column '{fieldName}' is not recorded");
            }
            if (matchedFields[i].IsFixedText)
            {
                return new SchemaRefusal(null, $"index {index.Name} on fixed-layout NCHAR/Text column '{fieldName}' is not recorded (evidence/r-q77-lab-ready-gate/querydef-action-params-tabledefs-append-and-ansi92-ddl d131660665.a1 AnsiT1 records unindexed NCHAR only)");
            }
            byte tc = matchedFields[i].TypeCode;
            if (tc == NativeTypes.Long || (allowText && tc == NativeTypes.Text))
            {
                continue;
            }
            if (tc == NativeTypes.Integer
                && !allowExtendedCreateIndexTypes
                && route == SchemaRoute.Sql
                && index.PrimaryKey
                && index.Fields.Count == 1
                && !(index.Descending is { Count: > 0 } && index.Descending[0]))
            {
                // evidence/r-def-cat-txn/cat-rel-type-pairs (faee8cb732.a1 #7: CREATE TABLE P_Int (ID SMALLINT CONSTRAINT PK_PI PRIMARY KEY)).
                continue;
            }
            if (allowExtendedCreateIndexTypes && tc is NativeTypes.Double or NativeTypes.DateTime or NativeTypes.Guid or NativeTypes.Memo
                or NativeTypes.Numeric or NativeTypes.Binary or NativeTypes.BigInt or NativeTypes.ExtendedDateTime
                or NativeTypes.Currency)
            {
                bool ascSingle = index.Fields.Count == 1 && !(index.Descending is { Count: > 0 } && index.Descending[0]);
                bool allowedDoubleIgnoreNull = tc == NativeTypes.Double && index.IgnoreNull && !index.PrimaryKey && !index.DisallowNull && ascSingle
                    && (!index.Unique || route == SchemaRoute.Dao);
                bool allowedMixedLongDouble = tc == NativeTypes.Double && index.Fields.Count == 2 && !index.PrimaryKey && !index.Unique && !index.DisallowNull && !index.IgnoreNull
                    && index.Descending is { Count: 2 }
                    && ((index.Descending[0] && !index.Descending[1])
                        || (route == SchemaRoute.Sql && !index.Descending[0] && index.Descending[1]))
                    && matchedFields[0].TypeCode == NativeTypes.Long
                    && matchedFields[1].TypeCode == NativeTypes.Double;
                bool allowedTextAscDateTimeDesc = tc == NativeTypes.DateTime && route == SchemaRoute.Sql
                    && index.Fields.Count == 2 && !index.PrimaryKey && !index.Unique && !index.DisallowNull && !index.IgnoreNull
                    && index.Descending is { Count: 2 } && !index.Descending[0] && index.Descending[1]
                    && matchedFields[0].TypeCode == NativeTypes.Text
                    && matchedFields[1].TypeCode == NativeTypes.DateTime;
                bool allowedDoubleTextAsc = tc == NativeTypes.Double && index.Fields.Count == 2 && sqlNonUniqueAsc
                    && matchedFields[0].TypeCode == NativeTypes.Double
                    && matchedFields[1].TypeCode == NativeTypes.Text;
                if (!allowedMixedLongDouble && !allowedTextAscDateTimeDesc && !allowedDoubleTextAsc && !(tc == NativeTypes.Double && allowed3ColTextLongDouble)
                    && (index.Fields.Count != 1 || index.PrimaryKey || index.DisallowNull || (index.IgnoreNull && !allowedDoubleIgnoreNull)))
                {
                    return new SchemaRefusal(null, $"index {index.Name} on field {fieldName} (0x{tc:X2}) with multi-column or PRIMARY/DISALLOW NULL/IGNORE NULL options is not recorded (r-q44/r-q47/r-q49/r-q51/r-q59/r-q61 record supported options only)");
                }
                bool desc = index.Descending is not null && index.Descending[i];
                if (tc == NativeTypes.Memo && desc)
                {
                    return new SchemaRefusal(null, $"descending index {index.Name} on Memo field {fieldName} is not recorded (evidence/r-q44-ddl-alter-types/ixtype-memo-* records ascending only)");
                }
                if (tc is NativeTypes.Numeric or NativeTypes.Binary or NativeTypes.BigInt && index.Unique)
                {
                    return new SchemaRefusal(null, $"UNIQUE index {index.Name} on field {fieldName} (0x{tc:X2}) is not recorded (r-q47/r-q51 record non-unique ASC/DESC only)");
                }
                if (tc == NativeTypes.ExtendedDateTime && index.Unique && desc)
                {
                    return new SchemaRefusal(null, $"descending UNIQUE index {index.Name} on DateTime2 field {fieldName} is not recorded (evidence/r-q49-dt2-draftprops/dt2-unique-index-accdb records ascending UNIQUE only)");
                }
                continue;
            }
            if ((isDao || route == SchemaRoute.Sql) && tc == NativeTypes.Ole)
            {
                // evidence/r-q-cursor-dao/index-nonindexable-types (call #31 ixs.Append(IxDaoO) on Ob(O LONGBINARY));
                // evidence/r-q60-ready-gate/dao-indexes-flags-and-nonindexable-accdb (TE IX_DaoOle, TP IX_PopOle, TP IX_SqlOle):
                // Both DAO Indexes.Append and SQL CREATE INDEX reject LONGBINARY/OLE Object fields with 3409 ("Invalid field definition ...").
                return new SchemaRefusal(3409, fieldName);
            }
            return new SchemaRefusal(null, $"index {index.Name} on field {fieldName} of native type 0x{tc:X2} (r-q11/r-q21/r-q44 record Long{(allowText ? ", Text" : "")}{(allowExtendedCreateIndexTypes ? ", Double, DateTime, GUID, and Memo" : "")} keys)");
        }
        return null;
    }

    private bool TryMatchFieldName(string candidate, IReadOnlyList<string> available, out int matchedIndex, out string? undecided)
    {
        matchedIndex = -1;
        undecided = null;
        for (int i = 0; i < available.Count; i++)
        {
            switch (FieldNameLookupClashOf(available[i], candidate, _sortOrder, out string? why))
            {
                case FieldNameClash.Undecided:
                    undecided = why;
                    return false;
                case FieldNameClash.Duplicate:
                    if (matchedIndex >= 0)
                    {
                        undecided = $"field name '{candidate}' matches multiple columns ({available[matchedIndex]} and {available[i]})";
                        return false;
                    }
                    matchedIndex = i;
                    break;
            }
        }
        return true;
    }

    private byte[] EmptyLeaf(uint owner)
    {
        byte[] leaf = new byte[_d.PageSize];
        IndexPages.InitializeLeaf(leaf, owner, _d);
        return leaf;
    }

    /// <summary>
    /// ACCDB is admitted for all recorded catalog changes; Jet 4 MDB is admitted only when <paramref name="allowJet4Mdb"/>
    /// is true (SQL/ADO CREATE TABLE and SQL CREATE INDEX: evidence/r-q11-ddl-closure/mdb-create-one-long,
    /// evidence/r-q34-ddl-sweep/*-mdb-*).
    /// </summary>
    private SchemaRefusal? FileRefusal(bool allowJet4Mdb = false) => FileRefusal(allowJet4Mdb, out _);

    private SchemaRefusal? FileRefusal(bool allowJet4Mdb, out bool isJet4Mdb)
    {
        isJet4Mdb = false;
        if (_catalog.TablesContainer is null)
        {
            return new SchemaRefusal(null, "the catalog has no Tables container");
        }
        byte[] page0 = PinCopy(0) ?? [];
        if (DatabaseHeader.IsAccdb(page0, _d))
        {
            return null;
        }
        if (IsJet4Mdb(page0))
        {
            isJet4Mdb = true;
            return allowJet4Mdb
                ? null
                : new SchemaRefusal(null, "a catalog change in a Jet 4 MDB (only SQL/ADO CREATE TABLE and SQL CREATE INDEX are recorded: evidence/r-q11-ddl-closure/mdb-create-one-long, evidence/r-q34-ddl-sweep/*-mdb-*)");
        }
        return new SchemaRefusal(null, "a catalog change in a non-ACCDB file (only ACCDB and Jet 4 MDB SQL/ADO CREATE TABLE and SQL CREATE INDEX are recorded)");
    }

    private bool IsJet4Mdb(ReadOnlySpan<byte> page0) =>
        ProfileSelector.Select(page0, out FileProfile? profile, _d) == ProfileRefusal.None
        && profile!.Format == FileFormat.Jet4;

    /// <summary>Any object in the Tables container of this name (local/linked/ODBC table or Type 5 QueryDef; composed, trailing-space-trimmed, without case: R-CAT-1 CAT-B, BUG-CRB-037), or null.</summary>
    private CatalogEntry? FindTablesContainerEntry(string name) => FindTablesContainerEntryIn(_catalog, name);

    private static CatalogEntry? FindTablesContainerEntryIn(CatalogSnapshot catalog, string name) =>
        catalog.Entries.FirstOrDefault(e => e.ParentId == catalog.TablesContainer
            && TablesContainerNamesEqual(e.Name, name));

    /// <summary>The local, ODBC, or linked table of this name (composed, trailing-space-trimmed, without case: R-CAT-1 CAT-B; excludes Type 5 QueryDefs, BUG-CRB-037), or null.</summary>
    private CatalogEntry? FindTable(string name) => FindTableIn(_catalog, name);

    private static CatalogEntry? FindTableIn(CatalogSnapshot catalog, string name) =>
        catalog.Entries.FirstOrDefault(e => e.ParentId == catalog.TablesContainer
            && e.Type is TableObjectType or OdbcTableObjectType or AttachedTableObjectType
            && TablesContainerNamesEqual(e.Name, name));

    /// <summary>
    /// Column lookup comparison for constraints, <c>CREATE INDEX</c>, <c>ALTER TABLE</c>, and <see cref="IndexRefusal"/>:
    /// delegates to <see cref="FieldNameComparison.FieldNameLookupClashOf"/>.
    /// </summary>
    public static FieldNameClash FieldNameLookupClashOf(
        string existing,
        string candidate,
        TextSortOrder? sortOrder,
        out string? undecided) =>
        FieldNameComparison.FieldNameLookupClashOf(existing, candidate, sortOrder, out undecided);

    /// <summary>
    /// Shared table field-name collision rule: delegates to <see cref="FieldNameComparison.FieldNameClashOf"/>.
    /// </summary>
    public static FieldNameClash FieldNameClashOf(
        IEnumerable<string> earlier,
        string name,
        TextSortOrder? sortOrder,
        out string? undecided) =>
        FieldNameComparison.FieldNameClashOf(earlier, name, sortOrder, out undecided);

    private TableDefinition? Table(CatalogEntry entry, out string? failure)
    {
        if (entry.Type != TableObjectType || entry.Id < 0)
        {
            failure = $"{entry.Name} is not a local table (type {entry.Type}, id {entry.Id})";
            return null;
        }
        TableDefSegmentView? stream = TableDefSegmentView.Open((uint)entry.Id, page => PinCopy(page), _d, 16, out failure);
        TableDefinition? table = stream is null ? null : TableDefDecoder.Decode(stream, (uint)entry.Id, _d, out failure);
        if (table is not null && table.TableType != UserTableType)
        {
            failure = $"{entry.Name} is not a user table (type {table.TableType:X2})";
            return null;
        }
        if (table is not null && table.Columns.Any(c => ScalarCodecs.IsCalculated(c, _d.Payload)))
        {
            PropertyBlob? propBlob = null;
            if (entry.Properties is { Length: > 0 } cachedProps)
            {
                propBlob = PropertyBlob.Read(cachedProps, out _);
            }
            else if (TryReadTableLvPropRaw(entry) is { Length: > 0 } liveProps)
            {
                propBlob = PropertyBlob.Read(liveProps, out _);
            }
            if (propBlob is not null)
            {
                table = ScalarCodecs.BindCalculatedResults(table, propBlob, _d.Payload);
            }
        }
        return table;
    }

    private byte[]? TryReadTableLvPropRaw(CatalogEntry entry, PrivateOverlay? overlay = null)
    {
        TableDefinition objects = _catalog.ObjectTable;
        ColumnDescriptor? lvPropCol = objects.Columns.FirstOrDefault(static c => c.Name == "LvProp");
        if (lvPropCol is null)
        {
            return null;
        }
        var source = new PageSource(_cache, overlay ?? _overlay);
        using RowView? objResolved = RowResolver.Resolve(source, _d, entry.Root, out _);
        if (objResolved is not { } objRow)
        {
            return null;
        }
        NativeValue lvVal = FieldDecoder.Read(objRow, objects, lvPropCol, source, _d);
        return lvVal.Kind == NativeKind.LongBinary && lvVal.Bytes is { } raw ? raw.ToArray() : null;
    }

    private TableDefinition? SystemTable(string name, out string? failure)
    {
        failure = null;
        if (_catalog.Entries.FirstOrDefault(e => e.Name == name && e.ParentId == _catalog.TablesContainer) is not { } entry)
        {
            failure = $"the catalog lists no {name}";
            return null;
        }
        TableDefSegmentView? stream = TableDefSegmentView.Open((uint)entry.Id, page => PinCopy(page), _d, 16, out failure);
        return stream is null ? null : TableDefDecoder.Decode(stream, (uint)entry.Id, _d, out failure);
    }

    private byte[]? PinCopy(ulong page) => PinCopy(new PageSource(_cache, _overlay), page);

    private static byte[]? PinCopy(PageSource source, ulong page)
    {
        using PagePin? pin = source.Pin(page).Pin;
        return pin?.Bytes.ToArray();
    }

    private static void Set(TableDefinition table, NativeValue[] row, string column, NativeValue value) => row[Ordinal(table, column)] = value;

    private static int Ordinal(TableDefinition table, string column)
    {
        for (int i = 0; i < table.Columns.Count; i++)
        {
            if (table.Columns[i].Name == column)
            {
                return i;
            }
        }
        throw new InvalidOperationException($"The catalog table has no column {column}.");
    }

    private static NativeValue Long(int value) => new(NativeKind.Long) { Integer = value };

    private static CompiledChange NotWritten(string? why) => new(null, why ?? "the catalog change could not be compiled");

    private SameWidthWriter Writer(TableDefinition table, ulong? extent = null) =>
        new(new TableFootprints(_cache, _d, table, extent ?? _pageCount));

    /// <summary>
    /// Update <c>RowCount</c> (by <paramref name="rowCountDelta"/>) and increment <c>UniqueEntryCount</c> (<c>word1</c>)
    /// on the named physical indexes of a TableDef page (<see cref="TableDefUpdater.TryUpdateCounts"/>;
    /// evidence/r-q28-schema-write-open/pair-sql-*, pair-ado-*, evidence/r-q34-ddl-sweep/alt-check-*).
    /// </summary>
    private sealed class TableDefUniqueCountsDelta(int[] physicalIndexes, FormatDescriptor d, int rowCountDelta = 0) : IPageDelta
    {
        public void Apply(Span<byte> decodedPage)
        {
            if (!TableDefUpdater.TryUpdateCounts(decodedPage, rowCountDelta, autoNumberFloor: null, physicalIndexes, d, out string? failure))
            {
                throw new FormatViolationException($"TableDef UniqueEntryCount update: {failure}");
            }
        }
    }

    /// <summary>
    /// Shrink a single-page TableDef in place when removing a column that failed validation during draft
    /// <c>TableDefs.Append</c>, then mark it dropped (<see cref="DroppedTableDefKind"/>, <c>0x08</c>) while preserving
    /// leftover bytes beyond the 4-byte <c>FF FF 00 00</c> stream terminator
    /// (<c>evidence/r-q49-dt2-draftprops/draft-props-errors-accdb</c> pages 48, 50, 56; <c>-mdb</c> pages 25, 27, 33).
    /// </summary>
    private sealed class ShrinkAndDropTableDefDelta(TableDefSpec shrunkSpec, FormatDescriptor d) : IPageDelta
    {
        public void Apply(Span<byte> decodedPage)
        {
            byte[] encoded = new byte[d.PageSize];
            int len = TableDefEncoder.Encode(encoded, shrunkSpec, d);
            encoded.AsSpan(0, len).CopyTo(decodedPage);
            if (len + 2 <= decodedPage.Length)
            {
                decodedPage[len] = 0;
                decodedPage[len + 1] = 0;
            }
            decodedPage[d.DataPage.Kind.Offset] = DroppedTableDefKind;
        }
    }

    /// <summary>
    /// Delete the last live slot of an LVAL page and mark the emptied page released (<c>0x01 -&gt; 0x09</c>,
    /// <see cref="DataPages.MarkReleased"/>; evidence/r-q28-schema-write-open/dao-long30-26, dao-long30-27).
    /// </summary>
    private sealed class LvalDeleteAndReleaseDelta(byte slot, FormatDescriptor d) : IPageDelta
    {
        public void Apply(Span<byte> decodedPage)
        {
            if (!DataPages.TryDeleteSlot(decodedPage, slot, d, out string? failure, lval: true))
            {
                throw new FormatViolationException($"LVAL page delete: {failure}");
            }
            DataPages.MarkReleased(decodedPage, d);
        }
    }

    /// <summary>
    /// Patch the fixed 4-byte <c>Flags</c> column of an <c>MSysObjects</c> live row in place without disturbing vacated
    /// bytes (evidence/r-q39-querydef-bytes: union sets 0x80 immediately after LvProp spill; action/crosstab/DDL/passthrough
    /// set family flags in the 5th commit).
    /// </summary>
    private sealed class ObjectFlagsDelta(byte slot, int flagsFixedOffset, int flags, FormatDescriptor d) : IPageDelta
    {
        public void Apply(Span<byte> decodedPage)
        {
            if (DataPages.CheckedSlot(decodedPage, slot, d, out string? failure) is not { } view)
            {
                throw new FormatViolationException($"MSysObjects Flags patch on slot {slot}: {failure}");
            }
            int offset = view.Start + d.Row.FixedBase + flagsFixedOffset;
            if (offset + 4 > view.End)
            {
                throw new FormatViolationException($"MSysObjects Flags patch on slot {slot} runs past row end");
            }
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(decodedPage.Slice(offset, 4), flags);
        }
    }

    /// <summary>
    /// One catalog change being compiled on its participant: each edit is applied as it is made, so the next compiled
    /// row or allocation sees it, and kept with its lock closure for the change's roles and footprint.
    /// </summary>
    private sealed class Work(FileParticipant participant)
    {
        private readonly List<PageEdit> _edits = [];
        private readonly List<LockResource> _footprint = [];
        private readonly List<uint> _releasedAtClose = [];
        private readonly List<uint> _reservedExtentPages = [];
        private readonly List<uint> _consumedReservedPages = [];
        private readonly List<uint> _releasedFromPendingClose = [];
        private readonly List<uint> _allocatedGlobalMapPages = [];
        private bool _hasReservedExtent;
        private ulong _baseExtentPages;
        private string? _failure;

        public PrivateOverlay Overlay => participant.Overlay;

        public void Fail(string failure) => _failure = failure;

        public bool Apply(PageEdit e)
        {
            EditResult edited = participant.Edit(e.Page, e.Delta);
            if (!edited.Succeeded)
            {
                _failure = $"page {e.Page} could not take the catalog change: {edited.Failure} {edited.Detail}";
                return false;
            }
            _edits.Add(e);
            Lock(new LockResource(e.Page, e.Role switch
            {
                PageRole.Map => LockPurpose.Map,
                PageRole.Index => LockPurpose.IndexLeaf,
                PageRole.Catalog => LockPurpose.TableDef,
                _ => LockPurpose.DataPage,
            }));
            return true;
        }

        public uint? Allocate(PageAllocator allocator, bool skipFirstFree = false, bool allowInteriorReserved = false, bool allowFreeInsideExtent = false)
        {
            if (allocator.HasSessionReservedPages)
            {
                if (!allocator.TryAllocateFromReserved(participant.Overlay, out uint reserved, out _failure, allowInteriorReserved))
                {
                    return null;
                }
                return reserved;
            }
            List<PageEdit> mapEdits = [];
            if (allocator.HadSessionReservedPages)
            {
                if (!allocator.TryAllocateNextExtent(participant.Overlay, mapEdits, out uint nextPage, out _failure, allowFreeInsideExtent: allowFreeInsideExtent))
                {
                    return null;
                }
                foreach (PageEdit mapEdit in mapEdits)
                {
                    if (!Apply(mapEdit))
                    {
                        return null;
                    }
                }
                return nextPage;
            }
            if (!allocator.TryAllocate(participant.Overlay, mapEdits, out uint page, out _failure, skipFirstFree))
            {
                return null;
            }
            foreach (PageEdit mapEdit in mapEdits)
            {
                if (!Apply(mapEdit))
                {
                    return null;
                }
            }
            return page;
        }

        /// <summary>Insert one catalog row through the one row compiler.</summary>
        public bool Insert(
            SchemaWriter owner,
            TableDefinition table,
            NativeValue[] values,
            out RowId inserted,
            ulong? extent = null,
            PageAllocator? externalAllocator = null,
            bool deferTableDefCountUpdate = false)
        {
            inserted = default;
            using MutationSemantics semantics = MutationSemantics.Compile(table.FirstPage.ToString(), table, null, NoRules.Instance, owner._d.IndexDescriptor);
            CompiledChange compiled = owner.Writer(table, extent).CompileInsert(
                semantics,
                values,
                null,
                participant.Overlay,
                externalAllocator: externalAllocator,
                deferTableDefCountUpdate: deferTableDefCountUpdate);
            if (!Take(compiled, $"a row of TableDef {table.FirstPage}"))
            {
                return false;
            }
            if (compiled.Change!.InsertedRow is not { } root)
            {
                _failure = $"a row of TableDef {table.FirstPage}: insert returned no RowId";
                return false;
            }
            inserted = root;
            return true;
        }

        /// <summary>Delete one catalog row through the one row compiler.</summary>
        public bool Delete(
            SchemaWriter owner,
            TableDefinition table,
            RowId root,
            ulong? extent = null,
            bool deferTableDefCounts = false,
            bool catalogDelete = false,
            List<uint>? releasedAtClose = null)
        {
            using MutationSemantics semantics = MutationSemantics.Compile(table.FirstPage.ToString(), table, null, NoRules.Instance, owner._d.IndexDescriptor);
            CompiledChange compiled = owner.Writer(table, extent).CompileDelete(
                semantics,
                root,
                participant.Overlay,
                deferTableDefCounts: deferTableDefCounts,
                catalogDelete: catalogDelete);
            if (!Take(compiled, $"row {root} of TableDef {table.FirstPage}"))
            {
                return false;
            }
            if (releasedAtClose is not null && compiled.Change!.ReleasedAtClose.Count > 0)
            {
                releasedAtClose.AddRange(compiled.Change.ReleasedAtClose);
            }
            return true;
        }

        /// <summary>Update one catalog row in place through the one row compiler (<see cref="SameWidthWriter.Compile"/>).</summary>
        public bool UpdateRow(
            SchemaWriter owner,
            TableDefinition table,
            string tableName,
            RowId root,
            Action<NativeValue[]> mutate,
            ulong? extent = null)
        {
            var source = new PageSource(owner._cache, participant.Overlay);
            using RowView? resolved = RowResolver.Resolve(source, owner._d, root, out TraversalFailure? failure);
            if (resolved is not { } row)
            {
                _failure = $"{tableName} row {root} cannot be read: {failure?.Predicate ?? "deleted"}";
                return false;
            }
            var values = new NativeValue[table.Columns.Count];
            for (int i = 0; i < table.Columns.Count; i++)
            {
                NativeValue read = FieldDecoder.Read(row, table, table.Columns[i], source, owner._d);
                if (read.Kind == NativeKind.Failed)
                {
                    _failure = $"{tableName} row {root} column '{table.Columns[i].Name}': {read.Failure}";
                    return false;
                }
                values[i] = read;
            }
            mutate(values);
            using MutationSemantics semantics = MutationSemantics.Compile(tableName, table, null, NoRules.Instance, owner._d.IndexDescriptor);
            return Take(owner.Writer(table, extent).Compile(semantics, root, values, participant.Overlay), $"{tableName} row {root}");
        }

        /// <summary>The table's MSysObjects DateUpdate set in place, a same-width Edit of its row (r-q11 create-then-index).</summary>
        public bool SetDateUpdate(SchemaWriter owner, CatalogEntry entry, ulong dateUpdateBits, ulong? extent = null, int? updatedFlags = null) =>
            UpdateRow(
                owner,
                owner._catalog.ObjectTable,
                "MSysObjects",
                entry.Root,
                values =>
                {
                    values[Ordinal(owner._catalog.ObjectTable, "DateUpdate")] = new NativeValue(NativeKind.DateTime) { Bits = dateUpdateBits };
                    if (updatedFlags is int nextFlags)
                    {
                        values[Ordinal(owner._catalog.ObjectTable, "Flags")] = Long(nextFlags);
                    }
                },
                extent);

        public CompiledChange NotWritten() => SchemaWriter.NotWritten(_failure);

        public CompiledChange Change(
            PageCache cache,
            IReadOnlyList<uint>? releasedAtClose = null,
            bool hasReservedExtent = false,
            IReadOnlyList<uint>? reservedExtentPages = null,
            IReadOnlyList<uint>? consumedReservedPages = null,
            IReadOnlyList<uint>? releasedFromPendingClose = null,
            bool replacesPendingRetiredChain = false,
            IReadOnlyList<uint>? nextPendingRetiredChainPages = null,
            IReadOnlyList<uint>? allocatedGlobalMapPages = null,
            ulong baseExtentPages = 0)
        {
            ulong mergedBaseExtent = baseExtentPages;
            if (_baseExtentPages > 0 && (mergedBaseExtent == 0 || _baseExtentPages < mergedBaseExtent))
            {
                mergedBaseExtent = _baseExtentPages;
            }
            return new(new PhysicalChange(cache, _edits, _footprint)
            {
                AllocatedGlobalMapPages = MergePages(allocatedGlobalMapPages, _allocatedGlobalMapPages),
                BaseExtentPages = mergedBaseExtent,
                ReleasedAtClose = MergePages(releasedAtClose, _releasedAtClose),
                HasReservedExtent = hasReservedExtent || _hasReservedExtent,
                ReservedExtentPages = MergePages(reservedExtentPages, _reservedExtentPages),
                ConsumedReservedPages = MergePages(consumedReservedPages, _consumedReservedPages),
                ReleasedFromPendingClose = MergePages(releasedFromPendingClose, _releasedFromPendingClose),
                ReplacesPendingRetiredChain = replacesPendingRetiredChain,
                NextPendingRetiredChainPages = nextPendingRetiredChainPages ?? [],
            }, null);
        }

        private bool Take(CompiledChange compiled, string what)
        {
            if (compiled.Change is not { } change)
            {
                _failure = $"{what}: {compiled.NotWritten}";
                return false;
            }
            foreach (PageEdit e in change.Edits)
            {
                EditResult edited = participant.Edit(e.Page, e.Delta);
                if (!edited.Succeeded)
                {
                    _failure = $"{what}: page {e.Page} could not take the catalog change: {edited.Failure} {edited.Detail}";
                    return false;
                }
                _edits.Add(e);
            }
            foreach (LockResource r in change.Footprint)
            {
                Lock(r);
            }
            AppendUnique(_releasedAtClose, change.ReleasedAtClose);
            if (change.HasReservedExtent)
            {
                _hasReservedExtent = true;
            }
            AppendUnique(_reservedExtentPages, change.ReservedExtentPages);
            AppendUnique(_consumedReservedPages, change.ConsumedReservedPages);
            AppendUnique(_releasedFromPendingClose, change.ReleasedFromPendingClose);
            AppendUnique(_allocatedGlobalMapPages, change.AllocatedGlobalMapPages);
            if (change.BaseExtentPages > 0 && (_baseExtentPages == 0 || change.BaseExtentPages < _baseExtentPages))
            {
                _baseExtentPages = change.BaseExtentPages;
            }
            return true;
        }

        private static void AppendUnique(List<uint> target, IReadOnlyList<uint> source)
        {
            foreach (uint page in source)
            {
                if (!target.Contains(page))
                {
                    target.Add(page);
                }
            }
        }

        private static IReadOnlyList<uint> MergePages(IReadOnlyList<uint>? explicitPages, List<uint> accumulated)
        {
            if (accumulated.Count == 0)
            {
                return explicitPages ?? [];
            }
            if (explicitPages is null || explicitPages.Count == 0)
            {
                return [.. accumulated];
            }
            List<uint> merged = [.. explicitPages];
            AppendUnique(merged, accumulated);
            return merged;
        }

        private void Lock(LockResource r)
        {
            if (!_footprint.Contains(r))
            {
                _footprint.Add(r);
            }
        }
    }

    /// <summary>The system tables are compiled without a property blob: no default or rule is ever bound.</summary>
    private sealed class NoRules : IMutationRuleBinder
    {
        public static NoRules Instance { get; } = new();

        public IFieldDefault? BindDefault(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted) => throw new InvalidOperationException("A system table binds no default.");

        public IMutationRule? BindFieldRule(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted) => throw new InvalidOperationException("A system table binds no rule.");

        public IMutationRule? BindTableRule(TableDefinition table, string text, out string? notAdmitted) => throw new InvalidOperationException("A system table binds no rule.");
    }
}
