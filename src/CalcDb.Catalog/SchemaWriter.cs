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
    short? OrdinalPosition = null,
    bool DefaultBeforeNotNull = false);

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
    bool DontEnforce = false,
    bool IsGeneratedName = false);

/// <summary>A SQL CHECK constraint attached during ADO <c>CREATE TABLE</c> (r-q50-jk44-ddl-vis/ddl-multi-constraint-table-*, evidence/r-q106-ready-gate/ddl-check-constraints-and-syntax-accdb-mdb).</summary>
public sealed record NewCheckConstraint(
    string Name,
    string ColumnName,
    string Expression,
    string? SecondColumnName = null);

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
    string? ValidationText = null,
    IReadOnlyList<NewForeignKey>? ForeignKeys = null)
{
    public IReadOnlyList<NewIndex> AllIndexes => Indexes ?? [];

    public IReadOnlyList<NewForeignKey> AllForeignKeys =>
        ForeignKeys is { Count: > 0 } ? ForeignKeys : (ForeignKey is not null ? [ForeignKey] : []);

    public bool HasForeignKeys => AllForeignKeys.Count > 0;
}

/// <summary>A typed CREATE INDEX request on an existing table (II-11 §28).</summary>
public sealed record CreateIndexRequest(string Table, NewIndex Index, SchemaRoute Route, bool FromAlterTableConstraint = false);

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
    bool SavePassword = false,
    bool AttachExclusive = false);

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
public sealed record AlterAddColumnRequest(
    string Table,
    NewField Field,
    SchemaRoute Route,
    IReadOnlyList<NewField>? AdditionalFields = null,
    NewIndex? InlineUniqueIndex = null,
    NewForeignKey? InlineForeignKey = null);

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
    int? CounterIncrement = null,
    bool SetRequired = false,
    IMutationRuleBinder? RuleBinder = null,
    bool RequireExistingNotNull = false,
    bool ExplicitNull = false);

/// <summary>
/// A typed SQL/ADO <c>ALTER TABLE ... DROP COLUMN ...</c> request (W-07 / R-CAT-1;
/// evidence/r-q44-ddl-alter-types/dropcol-*).
/// </summary>
public sealed record AlterDropColumnRequest(
    string Table,
    string ColumnName,
    SchemaRoute Route,
    IReadOnlyList<string>? AdditionalColumnNames = null);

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
public readonly record struct SchemaOutcome(SchemaRefusal? Refused, AcceptOutcome Accepted, ulong ExtentPages, bool PublishedAny = false, int RowsAffected = 0)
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
    // evidence/r-q47-bigint-expr-edges/rel-multi-parent-* (0..15 -> ".rA"..".rP"),
    // evidence/r-q128-ddl-targeted/fk-create-and-alter-{dao,ado}-{accdb,mdb} (16..23 -> ".rAB"..".rHB"):
    // ACE encodes parent logical index IDs in little-endian base-16 letters ('A'..'P'):
    // 0..15 -> ".rA"..".rP"; 16..31 -> ".r" + ('A' + (id & 0xF)) + ('A' + (id >> 4)) (".rAB"..".rPB").
    private static string ParentRelationshipIndexName(uint logicalId) =>
        logicalId < 16
            ? $".r{(char)('A' + logicalId)}"
            : $".r{(char)('A' + (logicalId & 0xF))}{(char)('A' + (logicalId >> 4))}";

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
    /// and Map ownership" Open; tightened by <c>evidence/r-q102-ready-gate/querydef-mvf-join-delimited-and-params-accdb</c>
    /// <c>3ecc609562.a1</c> <c>after-mvf-qd</c> page 68 and <c>evidence/r-q113-ready-gate/msys-objects-lvprop-shared-spill-accdb</c>
    /// <c>r-q113-msys-objects-lvprop-spill-v2.a1.json</c> <c>PT17</c> step 3 page 44 free 235 B):
    /// &lt;= 235 leaves the LV free map, &gt;= 264 stays/rejoins, and 236..263 is undecided and refused.
    /// </summary>
    private const int LvalFreeMapLeavesAtOrBelow = 235;
    private const int LvalFreeMapStaysAtOrAbove = 264;

    /// <summary>
    /// Two-page <c>MSysObjects.LvProp</c> LV free-map placement bounds (R-FMT-2 / R-CAT-1):
    /// payloads &lt;= 252 B pick the lowest free-map page with room (<c>evidence/r-q22-lv-open/lv-two-free-lower-looser-100</c>,
    /// <c>evidence/r-q22-lv-open/lv-two-free-lower-looser-250</c>, <c>evidence/r-q113-ready-gate/msys-objects-lvprop-shared-spill-accdb</c>
    /// <c>r-q113-msys-objects-lvprop-spill-v2.a1.json</c> <c>CTD6</c> steps 2..7 up to 252 B, <c>PT17..PT20</c>);
    /// payloads &gt;= 261 B pick the highest free-map page with room (<c>CTD6</c> steps 8..11 261..465 B, <c>CTD4</c>
    /// steps 9..11 369..499 B, <c>evidence/r-q22-lv-open/lv-two-free-lower-looser-400</c>, <c>lv-two-free-lower-looser-1400</c>,
    /// <c>lv-two-free-lower-looser</c>). Payloads in 253..260 B stay undecided and refused by name.
    /// </summary>
    private const int LvalMultiFreeLowestAtOrBelow = 252;
    private const int LvalMultiFreeHighestAtOrAbove = 261;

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
    /// Synthesise ACE's unnamed table-level CHECK constraint name (<c>Check_XXXXXXXX_XXXX_XXXX</c>;
    /// evidence/r-q106-ready-gate/ddl-check-constraints-and-syntax-accdb-mdb 09167f3967.a1 calls 31, 52, 59, 192, 210, 214).
    /// </summary>
    public static string GenerateUnnamedCheckConstraintName()
    {
        string hex = Guid.NewGuid().ToString("N").ToUpperInvariant();
        return $"Check_{hex[..8]}_{hex[8..12]}_{hex[12..16]}";
    }

    /// <summary>
    /// Generate ACE's unnamed <c>FOREIGN KEY</c> logical index and <c>MSysRelationships</c> name
    /// (<c>Rel_&lt;8HEX&gt;_&lt;4HEX&gt;_&lt;4HEX&gt;</c>;
    /// <c>evidence/r-q86-ready-gate/ddl-fk-unique-no-pk-empty-multidrop-accdb</c> <c>fe54e1aabd.a1</c> <c>FkAnon</c>).
    /// </summary>
    public static string GenerateUnnamedForeignKeyName()
    {
        string hex = Guid.NewGuid().ToString("N").ToUpperInvariant();
        return $"Rel_{hex[..8]}_{hex[8..12]}_{hex[12..16]}";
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

    /// <summary>OLE Automation DATE bits of a local clock reading, as MSysObjects stores DateCreate and DateUpdate.</summary>
    public static ulong DateBits(DateTime local) => BitConverter.DoubleToUInt64Bits(local.ToOADate());

    private DeferredCatalogCommitKind? AllowedNoOpTableDef(TransactionCoordinator workspace, bool isDao) =>
        isDao
        && workspace.Depth == 0
        && workspace.TryPeekDeferredCatalogCommit(_cache, out DeferredCatalogCommit? priorTableDef)
        && priorTableDef!.Kind == DeferredCatalogCommitKind.TableDefAppend
        && priorTableDef.Edits.All(e => e.Delta is NoOpPageDelta)
            ? DeferredCatalogCommitKind.TableDefAppend
            : null;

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
    /// ACCDB is admitted for all recorded catalog changes; Jet 4 MDB is admitted only when <paramref name="allowJet4Mdb"/>
    /// is true (SQL/ADO CREATE TABLE and SQL CREATE INDEX: evidence/r-q11-ddl-closure/mdb-create-one-long,
    /// evidence/r-q34-ddl-sweep/*-mdb-*).
    /// </summary>
    /// <summary>Whether the attached database file header identifies an ACCDB format (as opposed to Jet 4 MDB or other).</summary>
    public bool IsVerifiedAccdb => DatabaseHeader.IsAccdb(PinCopy(0) ?? [], _d);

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
        using PinLeaseResult pin = source.PinLease(page);
        return pin.Succeeded ? pin.Bytes.ToArray() : null;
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
        new(new TableFootprints(_cache, _d, table, extent ?? _pageCount), allowCatalogUnsupportedSentinel: table.FirstPage == _catalog.ObjectTable.FirstPage);
}
