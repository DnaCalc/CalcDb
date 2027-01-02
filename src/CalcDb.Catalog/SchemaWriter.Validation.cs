using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;

namespace CalcDb.Catalog;

public sealed partial class SchemaWriter
{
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
    /// Canonical TablesContainer object-name key under ACE's <c>MSysObjects.ParentIdName</c> General Legacy (<c>1033/0</c>)
    /// rule: UTF-16 surrogates stripped (zero-weight in General Legacy, <c>qualified.md</c> R-SORT-3;
    /// <c>evidence/r-q87-ready-gate/ddl-drop-index-populated-surrogate-and-text0-accdb</c> <c>9d43a9f66d.a1</c> p2,
    /// <c>evidence/r-def-expr-sql/ddl-name-and-size-limits</c> <c>24eb350589.a1</c> calls 342 &amp; 347),
    /// trailing ASCII spaces stripped after surrogate removal, and Unicode FormC composed
    /// (r-cat-1/names, r-fix-expr-sql/querydef-name-space-then-plain).
    /// </summary>
    public static string TablesContainerNameKey(string name) =>
        SafeNormalizeFormC(StripSurrogates(name).TrimEnd(' '));

    /// <summary>
    /// True when two TablesContainer object names collide under <see cref="TablesContainerNameKey"/>
    /// (General Legacy <c>MSysObjects.ParentIdName</c>, case-insensitive).
    /// </summary>
    public static bool TablesContainerNamesEqual(string left, string right) =>
        string.Equals(
            TablesContainerNameKey(left),
            TablesContainerNameKey(right),
            StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when <paramref name="name"/> collides with an existing local table, linked table, or saved QueryDef
    /// in the catalog's <c>Tables</c> container under <see cref="TablesContainerNamesEqual"/>.
    /// </summary>
    public bool HasTablesContainerCollision(string name) => FindTablesContainerEntry(name) is not null;

    private static string StripSurrogates(string value)
    {
        int firstSurrogate = -1;
        for (int i = 0; i < value.Length; i++)
        {
            if (char.IsSurrogate(value[i]))
            {
                firstSurrogate = i;
                break;
            }
        }
        if (firstSurrogate < 0)
        {
            return value;
        }
        Span<char> buffer = value.Length <= 128 ? stackalloc char[value.Length] : new char[value.Length];
        value.AsSpan(0, firstSurrogate).CopyTo(buffer);
        int written = firstSurrogate;
        for (int i = firstSurrogate + 1; i < value.Length; i++)
        {
            if (!char.IsSurrogate(value[i]))
            {
                buffer[written++] = value[i];
            }
        }
        return new string(buffer[..written]);
    }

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
        out IReadOnlyList<PreparedForeignKey> preparedFks,
        bool exclusiveSession = false,
        IReadOnlyList<uint>? sessionReserved = null,
        bool allowExclusiveMultiFieldRollbackPrefix = false,
        bool inTransaction = false) =>
        CheckCore(request, out preparedFks, out _, exclusiveSession, sessionReserved, allowExclusiveMultiFieldRollbackPrefix, inTransaction);

    private SchemaRefusal? CheckCore(
        CreateTableRequest request,
        out IReadOnlyList<PreparedForeignKey> preparedFks,
        out DaoDraftErrorInfo draftError,
        bool exclusiveSession = false,
        IReadOnlyList<uint>? sessionReserved = null,
        bool allowExclusiveMultiFieldRollbackPrefix = false,
        bool inTransaction = false)
    {
        preparedFks = [];
        draftError = default;
        if (request.ForeignKey is not null && request.ForeignKeys is { Count: > 0 })
        {
            return new SchemaRefusal(null, "CreateTableRequest cannot specify both ForeignKey and ForeignKeys");
        }
        IReadOnlyList<NewForeignKey> requestFks = request.AllForeignKeys;
        if (FileRefusal(allowJet4Mdb: true, out bool isJet4Mdb) is { } file)
        {
            return file;
        }
        if (!IsValidName(request.Name) || request.Name.Length > 64)
        {
            return new SchemaRefusal(3125, null);
        }
        if (FindTablesContainerEntry(request.Name) is not null)
        {
            return new SchemaRefusal(3010, null);
        }
        if (request.Fields.Count == 0)
        {
            // evidence/r-q89-ready-gate/ddl-char-fixed-and-zero-col-fk-ref-accdb-mdb (f7209ae831.a1 accdb-p2, mdb-p2 Cc19),
            // evidence/r-def-expr-sql/ddl-column-clauses (Cc19): shared ACCDB & Jet 4 MDB SQL CREATE TABLE without columns.
            if (exclusiveSession
                || request.Route != SchemaRoute.Sql
                || request.IsMakeTable
                || request.IsAdox
                || request.AllIndexes.Count > 0
                || request.HasForeignKeys
                || request.CheckConstraint is not null
                || request.ValidationRule is not null
                || request.ValidationText is not null)
            {
                return new SchemaRefusal(null, "a table without fields outside shared SQL CREATE TABLE is not recorded (evidence/r-q89-ready-gate/ddl-char-fixed-and-zero-col-fk-ref-accdb-mdb)");
            }
        }
        bool isExcl1Long = request.Fields.Count == 1 && request.Fields[0].Type == NewFieldType.Long;
        bool isExclCounterText = !isJet4Mdb
            && request.Fields.Count == 2
            && request.Fields[0].Type == NewFieldType.Counter
            && request.Fields[1].Type == NewFieldType.Text;
        // evidence/r-q64-ready-gate/schema-accept-publication-and-legacy-pages-accdb-mdb (897d2eb44b.a1 calls 63-86 TP),
        // evidence/r-q65-ready-gate/percent-position-small-and-outer-rollback-accdb (6f38ad30ea.a1 calls 308-332 MDef),
        // and evidence/r-q95-ready-gate/calcvba-shared-values-format-coercion-and-errors-accdb (bf094a5daa.a1 calls 133 TIifDv,
        // 150 TIifVr, 197 TDvShortTime, 222 TDvDouble, 247 TDvCur, 272 TDvText):
        // exclusive ACCDB TableDefs.Append starting with Counter or Long plus non-indexed scalar columns and draft field properties.
        bool isExclCounterScalarProps = !isJet4Mdb
            && request.Fields.Count >= 2
            && request.Fields[0].Type is NewFieldType.Counter or NewFieldType.Long
            && request.AllIndexes.Count == 0
            && !request.HasForeignKeys
            && request.CheckConstraint is null
            && request.Fields.Skip(1).All(f =>
                f.Expression is null
                && !f.AutoIncr
                && (request.Fields[0].Type == NewFieldType.Counter
                    ? f.Type is NewFieldType.Text or NewFieldType.Long or NewFieldType.Memo or NewFieldType.DateTime
                        or NewFieldType.Byte or NewFieldType.Short or NewFieldType.Single or NewFieldType.Double
                        or NewFieldType.Currency or NewFieldType.YesNo or NewFieldType.Decimal
                    : f.Type is NewFieldType.Memo or NewFieldType.DateTime or NewFieldType.Text
                        || (f.Type == NewFieldType.Long && (f.DefaultValue is not null || f.ValidationRule is not null))
                        || (f.Type is NewFieldType.Short or NewFieldType.Double or NewFieldType.Currency && f.DefaultValue is not null)));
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
            && !request.HasForeignKeys
            && request.CheckConstraint is null
            && request.AllIndexes.Count == 1
            && request.AllIndexes[0] is { PrimaryKey: true, Unique: true }
            && request.Fields.Skip(1).All(f =>
                f.Expression is null
                && !f.AutoIncr
                && f.Type is NewFieldType.Text or NewFieldType.Long or NewFieldType.Memo or NewFieldType.DateTime);
        // evidence/r-q77-lab-ready-gate/querydef-action-params-tabledefs-append-and-ansi92-ddl (d131660665.a1 calls 113 T1Ix, 163 T2Ix):
        // exclusive ACCDB TableDefs.Append with Counter + Byte/Short/Double/DateTime/Text columns and 1-2 draft indexes
        // (PrimaryKey on Counter, optionally followed by a named ascending non-unique Text index).
        bool isExclCounterWithDraftIndexes = !isJet4Mdb
            && request.Fields.Count >= 2
            && request.Fields[0].Type == NewFieldType.Counter
            && request.Fields[0].Seed is null
            && request.Fields[0].Increment is null
            && !request.HasForeignKeys
            && request.CheckConstraint is null
            && request.ValidationRule is null
            && request.ValidationText is null
            && request.AllIndexes.Count is 1 or 2
            && request.AllIndexes[0] is { PrimaryKey: true, Unique: true, DisallowNull: false, IgnoreNull: false, IsGeneratedName: false, Fields.Count: 1 }
            && request.Fields.All(static f =>
                f.Expression is null
                && !f.Required
                && !f.AllowZeroLength
                && f.DefaultValue is null
                && f.ValidationRule is null
                && f.ValidationText is null
                && !f.UnicodeCompression)
            && request.Fields.Skip(1).All(static f =>
                !f.AutoIncr
                && f.Type is NewFieldType.Byte or NewFieldType.Short or NewFieldType.Double or NewFieldType.DateTime or NewFieldType.Text);
        // evidence/r-q110-ready-gate/ddl-compact-and-field-properties-edges-accdb-mdb (ac089f671a.a1 calls 289-324, hfpm0 TFp):
        // exclusive Jet 4 MDB DAO TableDefs.Append starting with Long plus non-indexed scalar Text/Currency/DateTime columns
        // and draft field properties (Required, AllowZeroLength, DefaultValue, ValidationRule, ValidationText).
        bool isExclJet4MdbLongScalarProps = isJet4Mdb
            && request.Fields.Count >= 2
            && request.Fields[0].Type == NewFieldType.Long
            && !request.Fields[0].Required
            && !request.Fields[0].AllowZeroLength
            && request.Fields[0].DefaultValue is null
            && request.Fields[0].ValidationRule is null
            && request.Fields[0].ValidationText is null
            && request.AllIndexes.Count == 0
            && !request.HasForeignKeys
            && request.CheckConstraint is null
            && request.ValidationRule is null
            && request.ValidationText is null
            && request.Fields.Skip(1).All(static f =>
                f.Expression is null
                && !f.AutoIncr
                && (f.Type == NewFieldType.Text
                    || (f.Type is NewFieldType.Currency or NewFieldType.DateTime && f.DefaultValue is not null)));
        if (exclusiveSession && request.Route == SchemaRoute.Dao && !isExcl1Long && !isExclCounterText && !isExclCounterScalarProps && !isExclJet4MdbLongScalarProps && !isExclGuidAutoIncr && !isExclCalculated && !isExclLongWithDraftPk && !isExclCounterWithDraftIndexes && !allowExclusiveMultiFieldRollbackPrefix)
        {
            return new SchemaRefusal(null, $"DAO TableDefs.Append with {request.Fields.Count} field(s) (first {request.Fields[0].Type}) in an exclusive session is not recorded (evidence/r-q41-create-session-counter/ddl-tabledefs-append-* records 1 Long field; r-q57-ready-gate/tdef-append-excl-counter-accdb records ACCDB Counter + Text; r-q61 records ACCDB calculated and GUID AutoIncr 3001; r-q77 records ACCDB Counter + scalar with 1-2 draft indexes)");
        }
        for (int i = 0; i < request.Fields.Count; i++)
        {
            string name = request.Fields[i].Name;
            if (!IsValidName(name) || name.Length > 64)
            {
                if (request.Route == SchemaRoute.Dao && (i > 0 || exclusiveSession || isJet4Mdb))
                {
                    return new SchemaRefusal(null, $"DAO TableDefs.Append invalid field name '{name}' at index {i} (excl={exclusiveSession}, mdb={isJet4Mdb}) is not recorded (evidence/r-q103-ready-gate/sql-syntax-roworder-and-ddl-fieldname-pair-accdb-mdb d0faa914be.a1 calls 248-254 TDaoSpc records shared ACCDB index 0)");
                }
                return new SchemaRefusal(3125, null);
            }
            if (i == 0)
            {
                continue;
            }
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
        if (request.IsAdox && (isJet4Mdb || request.Route != SchemaRoute.Ado || request.IsMakeTable || request.AllIndexes.Count > 0 || request.HasForeignKeys || request.CheckConstraint is not null || exclusiveSession))
        {
            return new SchemaRefusal(null, $"ADOX CreateTable {request.Name} (mdb={isJet4Mdb}, route={request.Route}, makeTable={request.IsMakeTable}, idx={request.AllIndexes.Count}, fk={request.HasForeignKeys}, chk={request.CheckConstraint is not null}, excl={exclusiveSession}) is recorded only for plain shared ACCDB tables without draft constraints (r-q68-ready-gate/adox-autogenerate-and-ado-ddl-guid-accdb)");
        }
        if (request.ValidationRule is not null || request.ValidationText is not null)
        {
            if (request.Route != SchemaRoute.Dao || exclusiveSession || request.AllIndexes.Count > 0 || request.HasForeignKeys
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
            if (request.Route != SchemaRoute.Dao || exclusiveSession || request.IsMakeTable || request.AllIndexes.Count > 0 || request.HasForeignKeys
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
            && !request.HasForeignKeys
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
            bool bypassExclPropCheck = allowExclusiveMultiFieldRollbackPrefix || isExclCalculated || isExclCounterScalarProps || isExclJet4MdbLongScalarProps;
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
                    // evidence/r-q57-ready-gate/tdef-append-defaultvalue-accdb,
                    // evidence/r-q60-ready-gate/dao-props-and-rich-tables-accdb-mdb,
                    // evidence/r-q102-ready-gate/ddl-txn-overlay-inuse-and-draft-props-accdb-mdb (6ca1ce97e1.a1 calls 192-200, DraftT.N2):
                    // shared DAO TableDefs.Append Required=True is recorded for Text (ACCDB/MDB), Long (ACCDB), and Decimal(38,0).
                    bool allowedDaoRequired = f.Type == NewFieldType.Decimal
                        || (!(exclusiveSession && !bypassExclPropCheck)
                            && (f.Type == NewFieldType.Text || (!isJet4Mdb && f.Type == NewFieldType.Long)));
                    if (!allowedDaoRequired)
                    {
                        return new SchemaRefusal(null, $"DAO-appended field {f.Name} ({f.Type}) with Required=True is recorded only for shared ACCDB/MDB Text, shared ACCDB Long, or Decimal(38,0) (evidence/r-q57-ready-gate/tdef-append-defaultvalue-accdb, evidence/r-q60-ready-gate/dao-props-and-rich-tables-accdb-mdb, evidence/r-q102-ready-gate/ddl-txn-overlay-inuse-and-draft-props-accdb-mdb)");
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
                    // evidence/r-q34-ddl-sweep/nn-*, r-q73-lab-ready-gate/create-table-notnull-pk-lvprop-spill-accdb-mdb,
                    // evidence/r-q82-ready-gate/ddl-short-pk-3col-pk-and-notnull-double-accdb (1eef0c664e.a1 after-tnotnullnums pages 51, 54):
                    // ACCDB SQL CREATE TABLE NOT NULL is recorded across Byte, Short, Long, Single, Double, Currency, DateTime, YesNo, Text, and Memo.
                    bool isRecordedSqlAccdbNotNullNum = request.Route == SchemaRoute.Sql
                        && !isJet4Mdb
                        && f.Type is NewFieldType.Byte or NewFieldType.Short or NewFieldType.Single
                            or NewFieldType.Double or NewFieldType.Currency;
                    if (f.Type is not (NewFieldType.Long or NewFieldType.Text or NewFieldType.Memo)
                        && !(request.Route == SchemaRoute.Sql && f.Type is NewFieldType.DateTime or NewFieldType.YesNo)
                        && !isRecordedSqlAccdbNotNullNum)
                    {
                        return new SchemaRefusal(null, $"NOT NULL on {f.Type} field {f.Name} on {request.Route} route is not recorded (evidence/r-q34-ddl-sweep/nn-*, r-q73-lab-ready-gate/create-table-notnull-pk-lvprop-spill-accdb-mdb, r-q82-ready-gate/ddl-short-pk-3col-pk-and-notnull-double-accdb)");
                    }
                    requiredFields.Add(f);
                }
            }
            if (f.UnicodeCompression && (request.Route != SchemaRoute.Ado
                || f.Type is not (NewFieldType.Text or NewFieldType.Memo)
                || (f.Required && !request.IsAdox && f.Type != NewFieldType.Text)))
            {
                return new SchemaRefusal(null, $"WITH COMPRESSION on {request.Route} {f.Type} field {f.Name}{(f.Required ? " (Required)" : "")}: recorded only for ADO Text (nullable or Required) and nullable ADO Memo (evidence/r-q36-publication-bytes/create-feff-*, evidence/r-q100-ready-gate/ddl-alter-and-multidrop-edges-accdb-mdb)");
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
                        bool admittedAdoFixedText = !isJet4Mdb
                            && !exclusiveSession
                            && request.Route == SchemaRoute.Ado
                            && !f.Required
                            && !f.UnicodeCompression
                            && f.Expression is null
                            && f.DefaultValue is null;
                        // evidence/r-q89-ready-gate/ddl-char-fixed-and-zero-col-fk-ref-accdb-mdb (f7209ae831.a1 accdb-p1, mdb-p1 Dt34/Dt35),
                        // evidence/r-def-expr-sql/ddl-type-names-accdb, ddl-type-names-mdb (Dt34/Dt35):
                        // shared ACCDB & Jet 4 MDB SQL CREATE TABLE with CHAR / CHAR(n) (unindexed, nullable, uncompressed, no default/FK/check).
                        bool admittedSqlFixedText = !exclusiveSession
                            && request.Route == SchemaRoute.Sql
                            && !request.IsMakeTable
                            && !request.IsAdox
                            && request.AllIndexes.Count == 0
                            && !request.HasForeignKeys
                            && request.CheckConstraint is null
                            && !f.Required
                            && !f.UnicodeCompression
                            && f.Expression is null
                            && f.DefaultValue is null;
                        if (!admittedAdoFixedText && !admittedSqlFixedText)
                        {
                            return new SchemaRefusal(null, $"fixed-layout Text field {f.Name} on {(isJet4Mdb ? "Jet 4 MDB" : "ACCDB")} {request.Route} (excl={exclusiveSession}, idx={request.AllIndexes.Count}, fk={request.HasForeignKeys}, req={f.Required}, comp={f.UnicodeCompression}, def={f.DefaultValue is not null}) is not recorded (evidence/r-q77-lab-ready-gate/querydef-action-params-tabledefs-append-and-ansi92-ddl, evidence/r-q89-ready-gate/ddl-char-fixed-and-zero-col-fk-ref-accdb-mdb)");
                        }
                        fixedBytes += f.Size * 2;
                    }
                    break;
                case NewFieldType.Binary:
                case NewFieldType.VarBinary:
                    if (isJet4Mdb && f.Type == NewFieldType.VarBinary && request.Route == SchemaRoute.Ado)
                    {
                        // evidence/r-q104-ready-gate/dao-recordcount-fetchfailure-and-fieldtype-edges-accdb-mdb (db321fee93.a1
                        // step 280, mdb-seeded): Jet 4 MDB ADO CREATE TABLE admits plain nullable unindexed VARBINARY(n).
                        bool admittedJet4MdbAdoVarBinary = !exclusiveSession
                            && !request.IsMakeTable
                            && !request.IsAdox
                            && !request.HasForeignKeys
                            && request.CheckConstraint is null
                            && !f.Required
                            && f.DefaultValue is null
                            && f.Expression is null
                            && !request.AllIndexes.Any(idx => idx.Fields.Any(col => FieldNameLookupClashOf(col, f.Name, _sortOrder, out _) != FieldNameClash.None));
                        if (!admittedJet4MdbAdoVarBinary)
                        {
                            return new SchemaRefusal(null, $"VarBinary field {f.Name} in a Jet 4 MDB on {request.Route} route is not recorded (evidence/r-q51-codecs-props-compact/bin-desc-keys-mdb records VarBinary on SQL; evidence/r-q46-dao-ddl-multi/cf-binary16-mdb records variable Binary on DAO; evidence/r-q104-ready-gate/dao-recordcount-fetchfailure-and-fieldtype-edges-accdb-mdb records plain nullable unindexed VarBinary on ADO)");
                        }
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
                    if (request.Route != SchemaRoute.Ado && !(request.IsMakeTable && request.Route == SchemaRoute.Sql))
                    {
                        return new SchemaRefusal(null, $"Decimal field {f.Name} on {request.Route} route: DECIMAL is recorded only on the ADO route (r-q21-ddl-types col-decimal-ado*, col-decimal-dao, r-q36-publication-bytes/create-nullfix-mdb), DAO draft CreateField(..., 20) (r-q53-conv-abspos-subq-loc/dao-draft-decimal-*), and SQL MakeTable (r-q52-ddl-make-domain/maketable-expr-agg-dao-*, r-q96-ready-gate/action-queries-upd-join-ins-mapping-make-kept-pages-accdb-mdb)");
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
                            && request.AllIndexes.Count == 0 && !request.HasForeignKeys)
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
            if (request.AllIndexes.Count > 1 || (request.AllIndexes.Count == 1 && !request.AllIndexes[0].PrimaryKey) || request.HasForeignKeys)
            {
                return new SchemaRefusal(null, "CREATE TABLE combining BIGINT/DATETIME2 with UNIQUE or FOREIGN KEY constraints is not recorded (r-q44-ddl-alter-types/ext-* and r-q36-publication-bytes/create-nullfix-ext-accdb record optional PRIMARY KEY only)");
            }
            if (lvalCount > 0)
            {
                // evidence/r-q110-ready-gate/ddl-compact-and-field-properties-edges-accdb-mdb (ac089f671a.a1 call 403 accdb-excl-ddl TAgg):
                // exclusive (CreateDatabase) ACCDB SQL CREATE TABLE combining 1-col PK + 1 Memo column (no OLE/calculated) + 1 BIGINT + 1 DATETIME2 (BIGINT before DATETIME2).
                bool isRecordedSqlExtWithMemo = exclusiveSession
                    && request.Route == SchemaRoute.Sql
                    && !isJet4Mdb
                    && !request.IsMakeTable
                    && !request.IsAdox
                    && lvalCount == 1
                    && bigIntCount == 1
                    && dateTime2Count == 1
                    && !sawDateTime2BeforeBigInt
                    && request.Fields.Any(static f => f.Type == NewFieldType.Memo)
                    && !request.Fields.Any(static f => f.Type == NewFieldType.Ole || f.Expression is not null)
                    && request.AllIndexes.Count == 1
                    && request.AllIndexes[0].PrimaryKey
                    && request.AllIndexes[0].Fields.Count == 1
                    && !request.HasForeignKeys
                    && request.CheckConstraint is null
                    && requiredFields.Count == 0;
                if (!isRecordedSqlExtWithMemo)
                {
                    return new SchemaRefusal(null, "CREATE TABLE combining BIGINT/DATETIME2 with Memo/OLE columns outside exclusive ACCDB SQL 1-col PK + Memo + BIGINT + DATETIME2 is not recorded (evidence/r-q110-ready-gate/ddl-compact-and-field-properties-edges-accdb-mdb)");
                }
            }
        }
        if (request.Route == SchemaRoute.Sql && request.Fields.Any(static f => f.FixedLayout))
        {
            if (requiredFields.Count > 0 || lvalCount > 0 || bigIntCount > 0 || dateTime2Count > 0)
            {
                return new SchemaRefusal(null, $"CREATE TABLE combining SQL fixed-layout CHAR with NOT NULL ({requiredFields.Count}), Memo/OLE ({lvalCount}), or BIGINT/DATETIME2 ({bigIntCount + dateTime2Count}) columns is not recorded (evidence/r-q89-ready-gate/ddl-char-fixed-and-zero-col-fk-ref-accdb-mdb)");
            }
            if (fixedBytes > _d.PageSize - 64)
            {
                return new SchemaRefusal(null, $"CREATE TABLE SQL fixed-layout CHAR row width ({fixedBytes} bytes) exceeds ordinary single-page row capacity ({_d.PageSize - 64} bytes)");
            }
        }
        if (fixedBytes > ushort.MaxValue)
        {
            return new SchemaRefusal(null, $"fixed column bytes ({fixedBytes}) exceed 16-bit FixedOffset range");
        }
        int totalMapRows = 2 + request.AllIndexes.Count + requestFks.Count + (lvalCount * 2);
        if (totalMapRows > MaxSinglePageMaps)
        {
            return new SchemaRefusal(null, $"{totalMapRows} usage-map rows ({request.AllIndexes.Count + requestFks.Count} index(es) and {lvalCount} LVAL column(s)) exceed single-page map capacity ({MaxSinglePageMaps})");
        }
        (string Name, byte TypeCode, bool IsCalculated, bool IsFixedText)[] fieldTypes = [.. request.Fields.Select(f => (f.Name, NativeTypeOf(f.Type), f.Expression is not null, f.FixedLayout))];
        string[] fieldNames = [.. request.Fields.Select(f => f.Name)];
        if (request.AllIndexes.Count > 0)
        {
            if (request.Route == SchemaRoute.Dao)
            {
                if (request.AllIndexes.Count != 1 && (isJet4Mdb || request.AllIndexes.Count != 2))
                {
                    return new SchemaRefusal(null, $"DAO draft TableDef with {request.AllIndexes.Count} indexes on {(isJet4Mdb ? "Jet 4 MDB" : "ACCDB")} is not recorded (evidence/r-q52-ddl-make-domain/dao-idx-empty-* records 1 PRIMARY KEY index on ACCDB/MDB; evidence/r-q77-lab-ready-gate/querydef-action-params-tabledefs-append-and-ansi92-ddl records 2 draft indexes on ACCDB)");
                }
            }
            else if (request.Route is not (SchemaRoute.Sql or SchemaRoute.Ado)
                || request.AllIndexes.Count > 5
                || (request.AllIndexes.Count >= 3
                    && (request.HasForeignKeys
                        || request.CheckConstraint is not null
                        || firstLvalIdx >= 0
                        || requiredFields.Count > 0)))
            {
                return new SchemaRefusal(null, "CREATE TABLE with indexes other than one SQL/ADO PRIMARY KEY (optionally followed by 1–4 ascending UNIQUE constraints without LVAL/FK/NOT NULL/CHECK, or one named UNIQUE with LVAL/FK/NOT NULL) is not recorded (r-q11 create-primary-key, r-q34-ddl-sweep, r-q104, r-q128-ddl-targeted)");
            }
            NewIndex pk = request.AllIndexes[0];
            // evidence/r-q86-ready-gate/ddl-fk-unique-no-pk-empty-multidrop-accdb (fe54e1aabd.a1 p2 UqAnon, p3 UqNamed),
            // evidence/r-q87-ready-gate/ddl-multi-add-col-and-2col-unique-accdb (ce8b1c4425.a1 p2 Cc9),
            // evidence/r-q88-ready-gate/ddl-add-counter-notnull-uq-tilde-numeric-accdb-mdb (6b9988aeca.a1 p3 Cc11),
            // evidence/r-q122-standalone-unique-ddl/text-unique-ddl-*, long-unique-ddl-*,
            // evidence/r-q128-ddl-targeted/unique-create-and-alter-{dao,ado}-{accdb,mdb} (TUqSaDate, TUqSaCur, TUqSaDbl, TUqSaGuid):
            // shared ACCDB & Jet 4 MDB SQL/ADO CREATE TABLE with one standalone ascending UNIQUE constraint (no PK):
            //   - 1-column Text or Long (named or unnamed, nullable or NOT NULL on the UNIQUE column);
            //   - 1-column DateTime, Currency, Double, or Guid (named or unnamed, nullable);
            //   - 2-column composite Long (named or unnamed, nullable).
            bool isRecordedStandaloneUnique = !exclusiveSession
                && request.Route is SchemaRoute.Sql or SchemaRoute.Ado
                && !request.IsAdox
                && !request.IsMakeTable
                && request.ValidationRule is null
                && request.ValidationText is null
                && request.AllIndexes.Count == 1
                && !request.HasForeignKeys
                && request.CheckConstraint is null
                && !hasDefault
                && firstLvalIdx < 0
                && request.Fields.All(f =>
                    !f.UnicodeCompression
                    && !f.FixedLayout
                    && f.Type is not (NewFieldType.Counter or NewFieldType.Decimal or NewFieldType.Binary or NewFieldType.VarBinary)
                    && (f.Type != NewFieldType.Guid || (pk.Fields.Count == 1 && requiredFields.Count == 0)))
                && !pk.PrimaryKey
                && pk.Unique
                && !pk.DisallowNull
                && !pk.IgnoreNull
                && (pk.Descending is null || pk.Descending.All(d => !d))
                && ((pk.Fields.Count == 1 && requiredFields.Count is 0 or 1)
                    || (pk.Fields.Count == 2 && requiredFields.Count == 0));
            // evidence/r-sort-3b/memo-index-ddl (0507afe592.a1 call 74 MI4; frozen r-sort-3b-memo-index-ddl.accdb p56):
            // shared ACCDB SQL single-column Memo table with a named ascending UNIQUE constraint (no PK).
            bool isRecordedStandaloneSqlMemoUnique = !isJet4Mdb
                && !exclusiveSession
                && request.Route == SchemaRoute.Sql
                && !request.IsAdox
                && !request.IsMakeTable
                && request.ValidationRule is null
                && request.ValidationText is null
                && request.Fields.Count == 1
                && request.Fields[0].Type == NewFieldType.Memo
                && !request.Fields[0].AllowZeroLength
                && request.Fields[0].DefaultValue is null
                && request.Fields[0].ValidationRule is null
                && request.Fields[0].ValidationText is null
                && request.AllIndexes.Count == 1
                && !request.HasForeignKeys
                && request.CheckConstraint is null
                && requiredFields.Count == 0
                && !pk.PrimaryKey
                && pk.Unique
                && !pk.DisallowNull
                && !pk.IgnoreNull
                && !pk.IsGeneratedName
                && pk.Fields.Count == 1
                && (pk.Descending is null || !pk.Descending[0]);
            if (isRecordedStandaloneUnique || isRecordedStandaloneSqlMemoUnique)
            {
                if (IndexRefusal(pk, fieldTypes, allowText: isRecordedStandaloneUnique && pk.Fields.Count == 1, route: request.Route) is { } uqAloneRefused)
                {
                    return uqAloneRefused;
                }
                foreach (string uqAloneFieldName in pk.Fields)
                {
                    if (!TryMatchFieldName(uqAloneFieldName, fieldNames, out int uqAloneIdx, out string? uqAloneUndecided) || uqAloneIdx < 0)
                    {
                        return new SchemaRefusal(null, uqAloneUndecided ?? $"index {pk.Name} names field {uqAloneFieldName}, which the table does not have once");
                    }
                    NewField uqAloneField = request.Fields[uqAloneIdx];
                    bool requiredMismatch = requiredFields.Count == 1 ? !uqAloneField.Required : uqAloneField.Required;
                    bool expectedTypeMatch = isRecordedStandaloneSqlMemoUnique
                        ? uqAloneField.Type == NewFieldType.Memo
                        : pk.Fields.Count == 1
                            ? (requiredFields.Count == 0
                                ? uqAloneField.Type is NewFieldType.Long or NewFieldType.Text or NewFieldType.DateTime or NewFieldType.Currency or NewFieldType.Double or NewFieldType.Guid
                                : uqAloneField.Type is NewFieldType.Long or NewFieldType.Text)
                              && !uqAloneField.FixedLayout
                            : uqAloneField.Type == NewFieldType.Long;
                    if (uqAloneField.Expression is not null || !expectedTypeMatch || requiredMismatch || uqAloneField.UnicodeCompression)
                    {
                        return new SchemaRefusal(null, $"standalone UNIQUE index {pk.Name} on {uqAloneField.Type} column '{uqAloneField.Name}' with Required={uqAloneField.Required} is not recorded (evidence/r-q122-standalone-unique-ddl, evidence/r-q128-ddl-targeted, evidence/r-q86-ready-gate, evidence/r-q87-ready-gate, evidence/r-q88-ready-gate, and evidence/r-sort-3b/memo-index-ddl)");
                    }
                }
            }
            else
            {
                bool isRecorded3ColSqlPk = !isJet4Mdb
                    && request.Route == SchemaRoute.Sql
                    && pk.PrimaryKey
                    && !pk.Unique
                    && !pk.DisallowNull
                    && !pk.IgnoreNull
                    && !pk.IsGeneratedName
                    && pk.Fields.Count == 3
                    && (pk.Descending is null || pk.Descending.All(d => !d));
                if (!pk.PrimaryKey || (pk.Unique && request.Route != SchemaRoute.Dao) || pk.DisallowNull || pk.IgnoreNull
                    || (pk.Fields.Count is < 1 or > 2 && !isRecorded3ColSqlPk) || (pk.Descending is not null && pk.Descending.Any(d => d)))
                {
                    return new SchemaRefusal(null, "CREATE TABLE with first index other than one SQL/ADO PRIMARY KEY constraint on 1-2 ascending Long, Counter, or (Text, Long) columns or a named 3-column ACCDB SQL PRIMARY KEY on (Long, Short, Text) columns (r-q11, r-q34, r-q61 NP3, r-q82 1eef0c664e.a1)");
                }
                if (pk.Fields.Count > 1 && (request.AllIndexes.Count > 1 || firstLvalIdx >= 0 || request.HasForeignKeys || (requiredFields.Count > 0 && request.Route != SchemaRoute.Ado)))
                {
                    return new SchemaRefusal(null, "CREATE TABLE combining a multi-column PRIMARY KEY with UNIQUE, FOREIGN KEY, NOT NULL (non-ADO), or Memo/Ole columns is not recorded (evidence/r-q34-ddl-sweep/fk-table-2col-accdb-dao and evidence/r-q82-ready-gate/ddl-short-pk-3col-pk-and-notnull-double-accdb record standalone composite PRIMARY KEYs)");
                }
                if (IndexRefusal(pk, fieldTypes, allowText: pk.Fields.Count is 2 or 3 || (pk.Fields.Count == 1 && request.Route == SchemaRoute.Sql), route: request.Route) is { } pkRefused)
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
                    if (pk.Fields.Count == 3 && request.Fields[pkIdx].Type == NewFieldType.Counter)
                    {
                        return new SchemaRefusal(null, $"3-column PRIMARY KEY index {pk.Name} containing Counter column '{request.Fields[pkIdx].Name}' is not recorded (evidence/r-q82-ready-gate/ddl-short-pk-3col-pk-and-notnull-double-accdb records Long/Short/Text columns)");
                    }
                    if (pk.Fields.Count == 2
                        && request.Fields[pkIdx].Type == NewFieldType.DateTime
                        && pk.Fields.Any(fn => TryMatchFieldName(fn, fieldNames, out int otherIdx, out _) && otherIdx >= 0 && request.Fields[otherIdx].Type == NewFieldType.Counter))
                    {
                        return new SchemaRefusal(null, $"2-column PRIMARY KEY index {pk.Name} combining Counter and DateTime is not recorded (evidence/r-q105-ready-gate/ddl-datetime-and-composite-pk-index-accdb-mdb records Long/Text with DateTime)");
                    }
                    if (request.Fields[pkIdx].Type is NewFieldType.Short or NewFieldType.Guid or NewFieldType.DateTime)
                    {
                        if (isJet4Mdb && request.Fields[pkIdx].Type is NewFieldType.Short or NewFieldType.Guid
                            && (request.Route != SchemaRoute.Sql || pk.Fields.Count != 1 || pk.IsGeneratedName))
                        {
                            return new SchemaRefusal(null, $"PRIMARY KEY index {pk.Name} on {request.Fields[pkIdx].Type} column '{request.Fields[pkIdx].Name}' in a Jet 4 MDB is recorded only for single-column named SQL PRIMARY KEYs (evidence/r-q97-ready-gate/xproc-catalog-visibility-and-relation-type-pairs-accdb-mdb e0c88af29b.a1 P_Int, P_Guid)");
                        }
                        if (request.Fields[pkIdx].Type == NewFieldType.Guid && pk.IsGeneratedName)
                        {
                            return new SchemaRefusal(null, $"unnamed PRIMARY KEY on GUID column '{request.Fields[pkIdx].Name}' is not recorded (evidence/r-q81-ready-gate/alter-table-add-fk-text-column-accdb 032a4b69bb.a1 call 11 records named GUID PRIMARY KEY)");
                        }
                        if (request.AllIndexes.Count > 1 || firstLvalIdx >= 0 || request.HasForeignKeys || requiredFields.Count > 0)
                        {
                            return new SchemaRefusal(null, $"PRIMARY KEY index {pk.Name} on {request.Fields[pkIdx].Type} column '{request.Fields[pkIdx].Name}' combined with UNIQUE, FOREIGN KEY, NOT NULL, or Memo/Ole columns is not recorded");
                        }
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
                if (request.AllIndexes.Count >= 2)
                {
                    if (!SupportsLogicalIndexNameSortOrder())
                    {
                        return new SchemaRefusal(null, $"CREATE TABLE with multiple indexes under sort order {_sortOrder}: logical index name sort order is recorded only for General (1033/0, 1033/1) and supported LocaleTextKeys sort orders (FMT1-INDEX-ENUM)");
                    }
                    if (!CanCompareLogicalIndexName(pk.Name))
                    {
                        return new SchemaRefusal(null, $"CREATE TABLE index '{pk.Name}': logical index name sort order is recorded only for ASCII [A-Za-z0-9_] names under supported sort orders (FMT1-INDEX-ENUM Open)");
                    }
                    for (int idxPos = 1; idxPos < request.AllIndexes.Count; idxPos++)
                    {
                        NewIndex uq = request.AllIndexes[idxPos];
                        // evidence/r-q77-lab-ready-gate/querydef-action-params-tabledefs-append-and-ansi92-ddl (d131660665.a1 calls 163, 263 T2Ix):
                        // ACCDB DAO TableDefs.Append (exclusive and shared) records a 2nd named ascending non-unique single-column Text
                        // draft index (IX_T on T, Flags=0x80) after a single-column PrimaryKey on Counter.
                        bool isRecordedDaoSecondDraftIndex = !isJet4Mdb
                            && request.AllIndexes.Count == 2
                            && request.Route == SchemaRoute.Dao
                            && firstPkIdx == 0
                            && pk.PrimaryKey && pk.Unique && pk.Fields.Count == 1
                            && request.Fields[firstPkIdx].Type == NewFieldType.Counter
                            && request.Fields[firstPkIdx].Seed is null
                            && request.Fields[firstPkIdx].Increment is null
                            && !uq.PrimaryKey && !uq.Unique && !uq.DisallowNull && !uq.IgnoreNull && !uq.IsGeneratedName
                            && uq.Fields.Count == 1
                            && (uq.Descending is null || !uq.Descending[0])
                            && firstLvalIdx < 0
                            && !request.HasForeignKeys
                            && request.CheckConstraint is null
                            && request.ValidationRule is null
                            && request.ValidationText is null
                            && request.Fields.All(static f => !f.Required && !f.AllowZeroLength && f.DefaultValue is null && f.ValidationRule is null && f.ValidationText is null && !f.UnicodeCompression && f.Expression is null)
                            && TryMatchFieldName(uq.Fields[0], fieldNames, out int daoSecondIdx, out _)
                            && daoSecondIdx > firstPkIdx
                            && request.Fields[daoSecondIdx].Type == NewFieldType.Text;
                        // evidence/r-q104-ready-gate/ddl-unique-fk-and-alter-constraints-accdb-mdb (6ff0510799.a1 calls 12 U2, 13 U2M, 55/174 PUniq),
                        // evidence/r-q128-ddl-targeted/create-ddl-targeted-{accdb,mdb} (DropTarget),
                        // evidence/r-q128-ddl-targeted/unique-create-and-alter-{dao,ado}-{accdb,mdb}:
                        // SQL & ADO CREATE TABLE admits 1-4 ascending UNIQUE constraints (named or unnamed when no LVAL/FK/NOT NULL)
                        // on 1-3 Long/Text/DateTime/Currency/Double/Guid columns after PRIMARY KEY.
                        bool plainTrailingContext = firstLvalIdx < 0
                            && !request.HasForeignKeys
                            && requiredFields.Count == 0
                            && request.CheckConstraint is null
                            && !hasDefault;
                        bool isRecordedTrailingUnique = request.Route is SchemaRoute.Sql or SchemaRoute.Ado
                            && !uq.PrimaryKey && uq.Unique && !uq.DisallowNull && !uq.IgnoreNull
                            && (plainTrailingContext ? uq.Fields.Count is >= 1 and <= 3 : uq.Fields.Count is >= 1 and <= 2)
                            && (uq.Descending is null || uq.Descending.All(d => !d))
                            && (!uq.IsGeneratedName || (plainTrailingContext && !exclusiveSession));
                        if (!isRecordedDaoSecondDraftIndex && !isRecordedTrailingUnique)
                        {
                            return new SchemaRefusal(null, "CREATE TABLE with additional indexes other than 1–4 ascending UNIQUE constraints on 1–3 recorded columns after PRIMARY KEY (or ACCDB DAO TableDefs.Append with a 2nd named ascending non-unique Text index after a Counter PrimaryKey: evidence/r-q77-lab-ready-gate/querydef-action-params-tabledefs-append-and-ansi92-ddl) is not recorded (evidence/r-q34-ddl-sweep/uq-*, lval-pk-uq-alltypes-*, r-q104, r-q128-ddl-targeted)");
                        }
                        if (IndexRefusal(uq, fieldTypes, allowText: true, route: request.Route) is { } uqRefused)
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
                            if (request.Fields[uqIdx].Required
                                && request.Route != SchemaRoute.Ado
                                && !(request.Route == SchemaRoute.Sql && !exclusiveSession && requestFks.Count == 1 && request.AllIndexes.Count == 2 && request.AllIndexes[0].PrimaryKey && request.AllIndexes[0].Fields.Count == 1 && uq.Fields.Count == 1 && firstLvalIdx < 0))
                            {
                                return new SchemaRefusal(null, $"NOT NULL on UNIQUE column {request.Fields[uqIdx].Name} on {request.Route} route is not recorded (evidence/r-q50-jk44-ddl-vis/ddl-multi-constraint-table-* records ADO; evidence/r-q107-ready-gate/ddl-fk-multi-unnamed-and-notnull-accdb-mdb records shared SQL PK+FK+UNIQUE+NOT NULL)");
                            }
                            if (request.Fields[uqIdx].Type is NewFieldType.DateTime or NewFieldType.Currency or NewFieldType.Double or NewFieldType.Guid
                                && !plainTrailingContext)
                            {
                                return new SchemaRefusal(null, $"CREATE TABLE UNIQUE index {uq.Name} on {request.Fields[uqIdx].Type} column '{request.Fields[uqIdx].Name}' is recorded only without LVAL, FOREIGN KEY, or NOT NULL (evidence/r-q105, evidence/r-q128-ddl-targeted)");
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
                        if (!CanCompareLogicalIndexName(uq.Name))
                        {
                            return new SchemaRefusal(null, $"CREATE TABLE indexes '{pk.Name}', '{uq.Name}': logical index name sort order is recorded only for ASCII [A-Za-z0-9_] names under supported sort orders (FMT1-INDEX-ENUM Open)");
                        }
                        for (int prevPos = 0; prevPos < idxPos; prevPos++)
                        {
                            NewIndex prevIdx = request.AllIndexes[prevPos];
                            switch (FieldNameComparison.ConstraintNameLookupClashOf(prevIdx.Name, uq.Name, _sortOrder, out string? idxNameUndecided))
                            {
                                case FieldNameClash.Duplicate:
                                    return new SchemaRefusal(null, $"CREATE TABLE index {uq.Name} clashes with index {prevIdx.Name}: duplicate constraint names in CREATE TABLE are not recorded");
                                case FieldNameClash.Undecided:
                                    return new SchemaRefusal(null, idxNameUndecided);
                            }
                        }
                    }
                }
                // evidence/r-sort-3b/memo-index-ddl (0507afe592.a1 calls 72 MI3, 76 MI5; frozen r-sort-3b-memo-index-ddl.accdb p53, p59):
                // shared ACCDB SQL single-column Memo table with a named ascending PRIMARY KEY.
                bool isRecordedSingleMemoSqlPk = !isJet4Mdb
                    && !exclusiveSession
                    && request.Route == SchemaRoute.Sql
                    && !request.IsAdox
                    && !request.IsMakeTable
                    && request.ValidationRule is null
                    && request.ValidationText is null
                    && request.Fields.Count == 1
                    && request.Fields[0].Type == NewFieldType.Memo
                    && !request.Fields[0].AllowZeroLength
                    && request.Fields[0].DefaultValue is null
                    && request.Fields[0].ValidationRule is null
                    && request.Fields[0].ValidationText is null
                    && request.AllIndexes.Count == 1
                    && !request.HasForeignKeys
                    && request.CheckConstraint is null
                    && requiredFields.Count == 0
                    && pk.PrimaryKey
                    && !pk.Unique
                    && !pk.DisallowNull
                    && !pk.IgnoreNull
                    && !pk.IsGeneratedName
                    && pk.Fields.Count == 1
                    && (pk.Descending is null || !pk.Descending[0]);
                if (firstLvalIdx >= 0 && firstLvalIdx <= lastIndexedIdx && !isRecordedSingleMemoSqlPk)
                {
                    return new SchemaRefusal(null, "CREATE TABLE with a Memo/Ole column declared before an indexed column is not recorded (evidence/r-q34-ddl-sweep/lval-pk-memo-accdb-dao and lval-pk-uq-alltypes-accdb-dao declare every LVAL column after every indexed column)");
                }
            }
        }
        if (requestFks.Count > 0)
        {
            if (requestFks.Count > 2)
            {
                return new SchemaRefusal(null, $"CREATE TABLE with {requestFks.Count} FOREIGN KEY constraints is not recorded (evidence/r-q107-ready-gate/ddl-fk-multi-unnamed-and-notnull-accdb-mdb records up to 2)");
            }
            if (request.Route is not (SchemaRoute.Sql or SchemaRoute.Ado))
            {
                return new SchemaRefusal(null, $"CREATE TABLE with FOREIGN KEY on {request.Route} route is not recorded (evidence/r-q34-ddl-sweep/fk-*)");
            }
            if (requestFks.Count == 2)
            {
                // evidence/r-q107-ready-gate/ddl-fk-multi-unnamed-and-notnull-accdb-mdb (193db78bf7.a1
                // C_Multi_Dao, C_MultiT_Dao, C_Multi_Ado on ACCDB & Jet 4 MDB):
                // shared SQL/ADO CREATE TABLE with 1-col PK + 2 named single-column Long FKs referencing distinct parents.
                if (exclusiveSession
                    || request.AllIndexes.Count != 1
                    || !request.AllIndexes[0].PrimaryKey
                    || request.AllIndexes[0].IsGeneratedName
                    || request.AllIndexes[0].Fields.Count != 1
                    || lvalCount > 0
                    || requiredFields.Count > 0
                    || request.CheckConstraint is not null
                    || hasDefault)
                {
                    return new SchemaRefusal(null, "CREATE TABLE with 2 FOREIGN KEY constraints outside shared SQL/ADO 1-col PK + 2 named single-column Long FKs without UNIQUE/NOT NULL/DEFAULT/CHECK/LVAL is not recorded (evidence/r-q107-ready-gate/ddl-fk-multi-unnamed-and-notnull-accdb-mdb)");
                }
                if (FieldNameComparison.ConstraintNameLookupClashOf(requestFks[0].Name, requestFks[1].Name, _sortOrder, out string? dupFkUndecided) is var dupFkClash
                    && dupFkClash != FieldNameClash.None)
                {
                    return new SchemaRefusal(null, dupFkUndecided ?? $"CREATE TABLE FOREIGN KEY '{requestFks[1].Name}' clashes with '{requestFks[0].Name}': duplicate constraint names in CREATE TABLE are not recorded");
                }
                if (CatalogRelationshipContext.NamesEqual(requestFks[0].ReferencedTable, requestFks[1].ReferencedTable))
                {
                    return new SchemaRefusal(null, $"CREATE TABLE with 2 FOREIGN KEY constraints referencing the same parent table '{requestFks[0].ReferencedTable}' is not recorded (evidence/r-q107-ready-gate/ddl-fk-multi-unnamed-and-notnull-accdb-mdb references distinct parent tables P and P2)");
                }
            }
            var preparedFkList = new List<PreparedForeignKey>(requestFks.Count);
            (string Name, byte TypeCode, bool IsAutoNumber)[] fkFieldInfos =
                [.. request.Fields.Select(f => (f.Name, NativeTypeOf(f.Type), f.Type == NewFieldType.Counter))];
            for (int fkIdx = 0; fkIdx < requestFks.Count; fkIdx++)
            {
                NewForeignKey fk = requestFks[fkIdx];
                if (requestFks.Count == 2
                    && (fk.IsGeneratedName
                        || fk.Fields.Count != 1
                        || fk.OnDeleteCascade
                        || fk.OnUpdateCascade
                        || fk.Unique
                        || fk.DontEnforce
                        || CatalogRelationshipContext.NamesEqual(request.Name, fk.ReferencedTable)))
                {
                    return new SchemaRefusal(null, $"CREATE TABLE with 2 FOREIGN KEY constraints requires named non-cascading single-column non-self-ref FKs (evidence/r-q107-ready-gate/ddl-fk-multi-unnamed-and-notnull-accdb-mdb)");
                }
                if (requestFks.Count == 2 && fkIdx == 1)
                {
                    if (FieldNameLookupClashOf(requestFks[0].Fields[0], fk.Fields[0], _sortOrder, out string? sameColUndecided) is var sameColClash
                        && sameColClash != FieldNameClash.None)
                    {
                        return new SchemaRefusal(null, sameColUndecided ?? $"CREATE TABLE with 2 FOREIGN KEY constraints on the same column '{fk.Fields[0]}' is not recorded");
                    }
                }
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
                // evidence/r-q86-ready-gate/ddl-fk-unique-no-pk-empty-multidrop-accdb (fe54e1aabd.a1 p1): shared ACCDB SQL named/unnamed 1-col Long FK without PK;
                // evidence/r-q89-ready-gate/ddl-char-fixed-and-zero-col-fk-ref-accdb-mdb (f7209ae831.a1 mdb-p3 Cc29/Cc30/Cc31): shared Jet 4 MDB SQL unnamed 1-col Long FK without PK.
                bool isRecordedNoPkFk = requestFks.Count == 1
                    && (!isJet4Mdb || fk.IsGeneratedName)
                    && !exclusiveSession
                    && request.Route == SchemaRoute.Sql
                    && request.AllIndexes.Count == 0
                    && fk.Fields.Count == 1
                    && !fk.OnDeleteCascade
                    && !fk.OnUpdateCascade
                    && !fk.Unique
                    && !fk.DontEnforce
                    && !CatalogRelationshipContext.NamesEqual(request.Name, fk.ReferencedTable)
                    && firstLvalIdx < 0
                    && requiredFields.Count == 0;
                // evidence/r-q107-ready-gate/ddl-fk-multi-unnamed-and-notnull-accdb-mdb (193db78bf7.a1
                // C_UnnIn_Dao, C_UnnTb_Dao, C_UnnIn_Ado, C_UnnTb_Ado on ACCDB & Jet 4 MDB):
                // shared SQL/ADO unnamed 1-col Long FK alongside 1-col PK.
                bool isRecordedUnnamedPkFk = requestFks.Count == 1
                    && !exclusiveSession
                    && request.Route is SchemaRoute.Sql or SchemaRoute.Ado
                    && request.AllIndexes.Count == 1
                    && request.AllIndexes[0].PrimaryKey
                    && !request.AllIndexes[0].IsGeneratedName
                    && request.AllIndexes[0].Fields.Count == 1
                    && fk.Fields.Count == 1
                    && !fk.OnDeleteCascade
                    && !fk.OnUpdateCascade
                    && !fk.Unique
                    && !fk.DontEnforce
                    && !CatalogRelationshipContext.NamesEqual(request.Name, fk.ReferencedTable)
                    && firstLvalIdx < 0
                    && requiredFields.Count == 0
                    && request.CheckConstraint is null
                    && !hasDefault;
                if (fk.IsGeneratedName && !isRecordedNoPkFk && !isRecordedUnnamedPkFk)
                {
                    return new SchemaRefusal(null, $"unnamed FOREIGN KEY '{fk.Name}' outside shared ACCDB/Jet 4 MDB SQL/ADO 1-col Long FK (without PK, or with 1-col PK) is not recorded (evidence/r-q86-ready-gate/ddl-fk-unique-no-pk-empty-multidrop-accdb, evidence/r-q89-ready-gate/ddl-char-fixed-and-zero-col-fk-ref-accdb-mdb, evidence/r-q107-ready-gate/ddl-fk-multi-unnamed-and-notnull-accdb-mdb)");
                }
                // evidence/r-q110-ready-gate/ddl-compact-and-field-properties-edges-accdb-mdb (ac089f671a.a1 calls 402 & 419
                // accdb-excl-ddl / mdb-excl-ddl TDrop_Ado): SQL CREATE TABLE with 1-col PK + 1-col UNIQUE + 1-col named
                // non-cascading non-self-ref FK is recorded on both shared and exclusive (CreateDatabase) ACCDB & Jet 4 MDB sessions.
                bool isRecordedPkFkUnique = requestFks.Count == 1
                    && request.AllIndexes.Count == 2
                    && (request.Route == SchemaRoute.Ado
                        || (request.Route == SchemaRoute.Sql
                            && lvalCount == 0
                            && request.CheckConstraint is null
                            && !hasDefault
                            && !fk.IsGeneratedName
                            && !fk.OnDeleteCascade
                            && !fk.OnUpdateCascade
                            && !fk.Unique
                            && !fk.DontEnforce
                            && !CatalogRelationshipContext.NamesEqual(request.Name, fk.ReferencedTable)));
                if (request.AllIndexes.Count != 1 && !isRecordedPkFkUnique && !isRecordedNoPkFk)
                {
                    return new SchemaRefusal(null, "CREATE TABLE with FOREIGN KEY requires one single-column PRIMARY KEY (or PRIMARY KEY + UNIQUE on ADO/shared SQL, or shared ACCDB SQL 1-col Long FK / unnamed Jet 4 MDB SQL 1-col Long FK without PK: evidence/r-q34-ddl-sweep/fk-*, evidence/r-q50-jk44-ddl-vis/ddl-multi-constraint-table-*, evidence/r-q86-ready-gate/ddl-fk-unique-no-pk-empty-multidrop-accdb, evidence/r-q89-ready-gate/ddl-char-fixed-and-zero-col-fk-ref-accdb-mdb, evidence/r-q107-ready-gate/ddl-fk-multi-unnamed-and-notnull-accdb-mdb)");
                }
                if (lvalCount > 0 && request.AllIndexes.Count > 1)
                {
                    return new SchemaRefusal(null, "CREATE TABLE combining FOREIGN KEY, UNIQUE, and Memo/Ole columns is not recorded (evidence/r-q54-excl-ddl-ix-cmd/second-fk-negid-and-lvalchild-accdb and r-q54-excl-ddl-ix-cmd/second-fk-negid-and-lvalchild-mdb record PK + FK + Memo/LongBinary)");
                }
                bool isRecordedSqlFkNotNull = request.Route == SchemaRoute.Sql
                    && !exclusiveSession
                    && requestFks.Count == 1
                    && request.AllIndexes.Count is 1 or 2
                    && request.AllIndexes[0].PrimaryKey
                    && request.AllIndexes[0].Fields.Count == 1
                    && lvalCount == 0
                    && fk.Fields.Count == 1
                    && !fk.Unique
                    && !fk.DontEnforce
                    && !fk.IsGeneratedName
                    && !fk.OnDeleteCascade
                    && !fk.OnUpdateCascade
                    && !CatalogRelationshipContext.NamesEqual(request.Name, fk.ReferencedTable);
                if (requiredFields.Count > 0 && request.Route != SchemaRoute.Ado && !isRecordedSqlFkNotNull)
                {
                    return new SchemaRefusal(null, "CREATE TABLE combining FOREIGN KEY with NOT NULL columns on non-ADO route outside shared SQL 1-col PK + named non-self-ref FK is not recorded (evidence/r-q50-jk44-ddl-vis/ddl-multi-constraint-table-*, evidence/r-q107-ready-gate/ddl-fk-multi-unnamed-and-notnull-accdb-mdb)");
                }
                foreach (string fkField in fk.Fields)
                {
                    if (TryMatchFieldName(fkField, fieldNames, out int fkColMatchIdx, out _) && fkColMatchIdx >= 0)
                    {
                        if (request.Fields[fkColMatchIdx].Expression is not null)
                        {
                            return new SchemaRefusal(null, $"FOREIGN KEY '{fk.Name}' on calculated column '{request.Fields[fkColMatchIdx].Name}' is not recorded");
                        }
                        // evidence/r-q104-ready-gate/ddl-unique-fk-and-alter-constraints-accdb-mdb,
                        // evidence/r-q128-ddl-targeted/fk-create-and-alter-{dao,ado}-{accdb,mdb}:
                        // named 1-3 non-cascading (or 1-2 cascading) column SQL & ADO CREATE TABLE FKs without CHECK/DEFAULT
                        // admit Long, Text, DateTime, Currency, Double, and Guid.
                        bool isRecordedCreateFkType = request.Route is SchemaRoute.Sql or SchemaRoute.Ado
                            && requestFks.Count == 1
                            && fk.Fields.Count is >= 1 and <= 3
                            && (fk.Fields.Count <= 2 || (!fk.OnDeleteCascade && !fk.OnUpdateCascade))
                            && !fk.IsGeneratedName
                            && !fk.Unique
                            && !fk.DontEnforce
                            && firstLvalIdx < 0
                            && requiredFields.Count == 0
                            && request.CheckConstraint is null
                            && !hasDefault
                            && request.AllIndexes.Count == 1
                            && request.AllIndexes[0].PrimaryKey
                            && request.Fields[fkColMatchIdx].Type is NewFieldType.Text or NewFieldType.DateTime or NewFieldType.Currency or NewFieldType.Double or NewFieldType.Guid;
                        if (request.Fields[fkColMatchIdx].Type != NewFieldType.Long && !isRecordedCreateFkType)
                        {
                            return new SchemaRefusal(null, $"FOREIGN KEY '{fk.Name}' on {request.Fields[fkColMatchIdx].Type} column '{request.Fields[fkColMatchIdx].Name}' is not recorded (evidence/r-q34-ddl-sweep, r-q104, and r-q128-ddl-targeted record Long, Text, DateTime, Currency, Double, and Guid)");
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
                int? overrideNextRelId = null;
                if (fkIdx > 0)
                {
                    int prevNegId = preparedFkList[fkIdx - 1].NextRelationshipObjectId;
                    if (prevNegId == -1)
                    {
                        return new SchemaRefusal(null, "MSysObjects negative Id range exhausted (0xFFFFFFFF)");
                    }
                    overrideNextRelId = prevNegId + 1;
                }
                if (PrepareForeignKeyState(request.Name, childTable: null, fkFieldInfos, fk, isAlterTable: false, request.Route, out PreparedForeignKey? onePreparedFk, request.AllIndexes, overrideNextRelationshipId: overrideNextRelId) is { } fkRefusal)
                {
                    return fkRefusal;
                }
                preparedFkList.Add(onePreparedFk!);
            }
            preparedFks = preparedFkList;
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
            bool isRecordedMultiShape = hasDefault && requestFks.Count == 1 && request.AllIndexes.Count == 2;
            // evidence/r-q68-ready-gate/adox-autogenerate-and-ado-ddl-guid-accdb,
            // evidence/r-q106-ready-gate/ddl-check-constraints-and-syntax-accdb-mdb (09167f3967.a1 calls 29-31 ACCDB, 190-192 MDB):
            // ADO CREATE TABLE with 1-col PK + named/unnamed single- or 2-column CHECK on both ACCDB and Jet 4 MDB.
            bool isRecordedPkCheckShape = !hasDefault
                && !request.HasForeignKeys
                && requiredFields.Count == 0
                && request.AllIndexes.Count == 1
                && request.AllIndexes[0].PrimaryKey;
            if (!isRecordedMultiShape && !isRecordedPkCheckShape)
            {
                return new SchemaRefusal(null, $"ADO CREATE TABLE with CHECK constraint '{chk.Name}' outside the recorded 6-constraint or PK+CHECK shape is not recorded (evidence/r-q50-jk44-ddl-vis/ddl-multi-constraint-table-accdb, ddl-multi-constraint-table-mdb; evidence/r-q68-ready-gate/adox-autogenerate-and-ado-ddl-guid-accdb; evidence/r-q106-ready-gate/ddl-check-constraints-and-syntax-accdb-mdb)");
            }
            if (!IsValidName(chk.Name))
            {
                return new SchemaRefusal(null, $"CHECK constraint name '{chk.Name}' is invalid");
            }
            if (!TryMatchFieldName(chk.ColumnName, fieldNames, out int chkColIdx, out string? chkColUndecided) || chkColIdx < 0)
            {
                return new SchemaRefusal(null, chkColUndecided ?? $"CHECK constraint '{chk.Name}' names column '{chk.ColumnName}', which table '{request.Name}' does not have");
            }
            // II-11 §28 (BUG-REV-035): parse the CHECK expression and verify its column(s) and literal kind match
            // the target column native type(s) (mirroring AddCheckConstraint and MutationSemantics) before persisting
            // any MSysObjects Type 9 CHECK row.
            if (!CheckConstraintExpression.TryParse(chk.Expression, out CheckConstraintExpression? parsedChk, out string? chkExprFailure, allowCompoundAnd: true, allowTwoColumn: true))
            {
                return new SchemaRefusal(null, $"CHECK constraint '{chk.Name}': {chkExprFailure}");
            }
            if (!TryMatchFieldName(parsedChk!.ColumnName, fieldNames, out int chkExprColIdx, out string? chkExprColUndecided) || chkExprColIdx != chkColIdx)
            {
                return new SchemaRefusal(null, chkExprColUndecided ?? $"CHECK constraint '{chk.Name}' expression column '{parsedChk.ColumnName}' does not match '{chk.ColumnName}'");
            }
            byte chkColType = NativeTypeOf(request.Fields[chkColIdx].Type);
            string chkDbText;
            if (parsedChk.LiteralKind == CheckLiteralKind.Column)
            {
                string? chkCol2Undecided = null;
                int chkCol2Idx = -1;
                if (chk.SecondColumnName is null
                    || !TryMatchFieldName(chk.SecondColumnName, fieldNames, out chkCol2Idx, out chkCol2Undecided)
                    || chkCol2Idx < 0)
                {
                    return new SchemaRefusal(null, chkCol2Undecided ?? $"two-column CHECK constraint '{chk.Name}' requires a valid second column name on table '{request.Name}'");
                }
                if (!TryMatchFieldName(parsedChk.RightColumnName!, fieldNames, out int chkExprCol2Idx, out string? chkExprCol2Undecided) || chkExprCol2Idx != chkCol2Idx)
                {
                    return new SchemaRefusal(null, chkExprCol2Undecided ?? $"CHECK constraint '{chk.Name}' expression second column '{parsedChk.RightColumnName}' does not match '{chk.SecondColumnName}'");
                }
                if (chkColIdx >= chkCol2Idx)
                {
                    return new SchemaRefusal(null, $"two-column CHECK constraint '{chk.Name}' referencing columns out of declaration order ('{request.Fields[chkColIdx].Name}', '{request.Fields[chkCol2Idx].Name}') is not recorded (evidence/r-q106-ready-gate/ddl-check-constraints-and-syntax-accdb-mdb)");
                }
                byte chkCol2Type = NativeTypeOf(request.Fields[chkCol2Idx].Type);
                if (chkColType != NativeTypes.Long || chkCol2Type != NativeTypes.Long)
                {
                    return new SchemaRefusal(null, $"two-column CHECK constraint '{chk.Name}' on ({request.Fields[chkColIdx].Name}: 0x{chkColType:X2}, {request.Fields[chkCol2Idx].Name}: 0x{chkCol2Type:X2}) is recorded only for Long columns");
                }
                string c1 = request.Fields[chkColIdx].Name;
                string c2 = request.Fields[chkCol2Idx].Name;
                chkDbText = $"\u0001{(char)request.Name.Length}{request.Name}\u0002{(char)c1.Length}{c1}{(char)c2.Length}{c2}";
            }
            else
            {
                if ((parsedChk.LiteralKind == CheckLiteralKind.Long && chkColType != NativeTypes.Long)
                    || (parsedChk.LiteralKind == CheckLiteralKind.Text && chkColType != NativeTypes.Text))
                {
                    return new SchemaRefusal(null, $"CHECK constraint '{chk.Name}' on {request.Fields[chkColIdx].Name} (type 0x{chkColType:X2}) does not match {parsedChk.LiteralKind} literal");
                }
                chkDbText = $"\u0001{(char)request.Name.Length}{request.Name}\u0001{(char)request.Fields[chkColIdx].Name.Length}{request.Fields[chkColIdx].Name}";
            }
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
        if (request.Route is SchemaRoute.Sql or SchemaRoute.Ado && requestFks.Count == 1 && request.AllIndexes.Count == 2)
        {
            NewForeignKey singleFk = requestFks[0];
            NewIndex idx0 = request.AllIndexes[0];
            NewIndex idx1 = request.AllIndexes[1];
            int fkColOrd = -1;
            int uqColOrd = -1;
            bool baseShapeOk = singleFk.Fields.Count == 1
                && idx0.PrimaryKey && !idx1.PrimaryKey && idx1.Unique && idx1.Fields.Count == 1
                && TryMatchFieldName(singleFk.Fields[0], fieldNames, out fkColOrd, out _)
                && TryMatchFieldName(idx1.Fields[0], fieldNames, out uqColOrd, out _)
                && fkColOrd >= 0 && uqColOrd >= 0;
            // evidence/r-q110-ready-gate/ddl-compact-and-field-properties-edges-accdb-mdb (ac089f671a.a1 calls 402 & 419
            // TDrop_Ado on ACCDB & Jet 4 MDB): exclusive (CreateDatabase) named SQL 1-col PK + 1-col UNIQUE + 1-col non-cascading FK
            // also records UNIQUE-before-FK declaration order (without LVAL, CHECK, DEFAULT, or NOT NULL).
            bool uqBeforeFkOk = exclusiveSession
                && baseShapeOk
                && uqColOrd < fkColOrd
                && request.Route == SchemaRoute.Sql
                && !idx0.IsGeneratedName
                && !idx1.IsGeneratedName
                && !singleFk.IsGeneratedName
                && !singleFk.OnDeleteCascade
                && !singleFk.OnUpdateCascade
                && !singleFk.Unique
                && !singleFk.DontEnforce
                && lvalCount == 0
                && request.CheckConstraint is null
                && !hasDefault
                && requiredFields.Count == 0;
            bool fkOrdOk = (baseShapeOk && fkColOrd < uqColOrd) || uqBeforeFkOk;
            if (!fkOrdOk)
            {
                return new SchemaRefusal(null, $"{request.Route} CREATE TABLE combining FOREIGN KEY and UNIQUE outside single-column PK + FK-before-UNIQUE (or named SQL PK + UNIQUE-before-FK) declaration order is not recorded (evidence/r-q50-jk44-ddl-vis/ddl-multi-constraint-table-accdb, ddl-multi-constraint-table-mdb, evidence/r-q107-ready-gate/ddl-fk-multi-unnamed-and-notnull-accdb-mdb, evidence/r-q110-ready-gate/ddl-compact-and-field-properties-edges-accdb-mdb)");
            }
        }
        if (hasDefault)
        {
            if (exclusiveSession)
            {
                return new SchemaRefusal(null, "ADO CREATE TABLE with DEFAULT in an exclusive session is not recorded (evidence/r-q49-dt2-draftprops/ddl-default-* records shared sessions only)");
            }
            bool hasUnrecordedDefaultLval = request.Fields.Any(static f => f.Type == NewFieldType.Ole || (f.Type == NewFieldType.Memo && !f.UnicodeCompression));
            if (bigIntCount > 0 || dateTime2Count > 0 || hasUnrecordedDefaultLval)
            {
                return new SchemaRefusal(null, "ADO CREATE TABLE combining DEFAULT with BIGINT/DATETIME2, uncompressed Memo, or OLE is not recorded (evidence/r-q49-dt2-draftprops/ddl-default-*, evidence/r-q100-ready-gate/ddl-alter-and-multidrop-edges-accdb-mdb)");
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
            if (daoSteps.Count > 0 && CheckLvPropSteps(request, daoSteps, allowMultiLvalWrite: true, allowWithIndexesAndSharedLval: exclusiveSession || request.AllIndexes.Count > 0, sessionReserved: sessionReserved, allowSharedLval: true, allowSharedLvalSpill: !inTransaction && !isJet4Mdb && request.AllIndexes.Count == 0) is { } daoLvRefusal)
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
                && !request.HasForeignKeys
                && (request.AllIndexes.Count == 0 || (request.AllIndexes.Count == 1 && request.AllIndexes[0].PrimaryKey && request.AllIndexes[0].Fields.Count == 1));
            // evidence/r-q50-jk44-ddl-vis/ddl-multi-constraint-table-accdb, ddl-multi-constraint-table-mdb (after-parent):
            // shared ADO CREATE TABLE with 1-col PK + 1-col UNIQUE and NOT NULL columns (no DEFAULT/FK/CHECK/LVAL/BIGINT/DATETIME2)
            // allocates PK leaf, writes MSysObjects.LvProp (spilling LvProp LVAL when > 64B), then attaches UNIQUE leaf.
            // Refuse unrecorded ADO PK + UNIQUE + NOT NULL neighbours here (before CheckLvPropSteps) so inline LvProp cannot bypass them.
            bool allowAdoPkUniqueNotNullLvProp = IsRecordedAdoPkUniqueNotNullShape(request, exclusiveSession);
            // evidence/r-q107-ready-gate/ddl-fk-multi-unnamed-and-notnull-accdb-mdb (193db78bf7.a1 C_Comb_Dao, C_FkNN_Dao, C_Comb_Ado):
            // shared SQL/ADO CREATE TABLE combining 1-col PK + 1-col FK (+ optional 1-col UNIQUE) + NOT NULL columns.
            bool allowFkNotNullLvProp = !exclusiveSession
                && !useMultiSteps
                && requestFks.Count == 1
                && request.Route is SchemaRoute.Sql or SchemaRoute.Ado
                && request.AllIndexes.Count is 1 or 2
                && request.AllIndexes[0].PrimaryKey
                && request.AllIndexes[0].Fields.Count == 1
                && requiredFields.Count > 0
                && lvalCount == 0
                && bigIntCount == 0
                && dateTime2Count == 0;
            if (request.Route == SchemaRoute.Ado
                && !useMultiSteps
                && !request.HasForeignKeys
                && request.AllIndexes.Count == 2
                && requiredFields.Count > 0
                && !allowAdoPkUniqueNotNullLvProp)
            {
                return new SchemaRefusal(null, "ADO CREATE TABLE combining PRIMARY KEY, UNIQUE, and NOT NULL outside a shared 1-col PK + 1-col UNIQUE scalar table is not recorded (evidence/r-q50-jk44-ddl-vis/ddl-multi-constraint-table-accdb, evidence/r-q50-jk44-ddl-vis/ddl-multi-constraint-table-mdb)");
            }
            List<DaoPropertyStep> sqlSteps = request.IsAdox
                ? BuildAdoxPropertySteps(request.Fields)
                : useMultiSteps
                    ? BuildSqlAdoPropertySteps(request.Fields, checkConstraint: request.CheckConstraint)
                    : BuildSinglePropertySteps(requiredFields, SqlFieldRequired);
            if (CheckLvPropSteps(request, sqlSteps, allowMultiLvalWrite: useMultiSteps || sqlSteps.Count > 1, allowWithIndexesAndSharedLval: useMultiSteps || allowSingleSqlPkLvProp || allowAdoPkUniqueNotNullLvProp || allowFkNotNullLvProp, sessionReserved: sessionReserved) is { } sqlLvRefusal)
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

    private static bool IsRecordedAdoPkUniqueNotNullShape(CreateTableRequest request, bool exclusiveSession) =>
        request.Route == SchemaRoute.Ado
        && !exclusiveSession
        && !request.IsAdox
        && !request.HasForeignKeys
        && request.CheckConstraint is null
        && !request.Fields.Any(static f => f.DefaultValue is not null)
        && request.Fields.Any(static f => f.Required)
        && request.AllIndexes.Count == 2
        && request.AllIndexes[0].PrimaryKey && request.AllIndexes[0].Fields.Count == 1
        && !request.AllIndexes[1].PrimaryKey && request.AllIndexes[1].Unique && request.AllIndexes[1].Fields.Count == 1
        && !request.Fields.Any(static f => f.Type is NewFieldType.Memo or NewFieldType.Ole or NewFieldType.BigInt or NewFieldType.DateTime2);

    private static byte CalculatedStorageTypeCode(NewFieldType type) => type switch
    {
        NewFieldType.YesNo => NativeTypes.Integer,
        NewFieldType.Decimal => NativeTypes.Double,
        // evidence/r-q81-ready-gate/chained-calc-column-and-zero-len-ole-accdb (0ed0144840.a1 after-writes page 42):
        // attached DAO Fields.Append of a calculated Memo (ResultType=12) writes TypeCode=0x0A (Text), Length=0,
        // Flags=0x02, ExtendedFlags=0xC0, plus trailing LVAL column maps.
        NewFieldType.Memo => NativeTypes.Text,
        _ => NativeTypeOf(type),
    };

    /// <summary>
    /// TableDef storage <c>TypeCode</c> written by <c>DAO TableDefs.Append</c> for a calculated field
    /// (<c>evidence/r-q59-ready-gate/calc-field-expression-accdb</c> <c>311fba15b3.a1</c> page 42,
    /// <c>evidence/r-q76-lab-ready-gate/calc-decimal00-avg-currency-and-joined-delete</c> <c>6e2891041b.a1</c>
    /// <c>after-accdb-setup-close</c> pages 44 and 49): when a <see cref="NewFieldType.Decimal"/> calculated field's
    /// expression is an unsigned <see cref="int"/>-range decimal literal or a <see cref="NewFieldType.Long"/> column
    /// multiplied by an unsigned <see cref="int"/>-range decimal literal (<c>12</c>, <c>[A] * 2</c>), ACE writes
    /// storage <c>TypeCode = 0x04</c> (<see cref="NativeTypes.Long"/>) while <c>MSysObjects.LvProp.ResultType</c>
    /// remains <c>0x10</c> (Decimal).
    /// </summary>
    private static byte CalculatedCreateTableTypeCode(NewField field, IReadOnlyList<NewField> allFields)
    {
        if (field.Type == NewFieldType.Memo)
        {
            // evidence/r-q113-ready-gate/msys-objects-lvprop-shared-spill-accdb (r-q113-msys-objects-lvprop-spill-v2.a1.json
            // calc-after-ctd1-open CTM1 page 51 offset 0x00A2 = 0x0A, Length = 0, LVAL maps rows 2..3):
            // DAO TableDefs.Append of a calculated Memo (ResultType=12) writes TypeCode=0x0A (Text), matching Fields.Append.
            return NativeTypes.Text;
        }
        if (field.Type == NewFieldType.Decimal && field.Expression is { } rawExpr)
        {
            ReadOnlySpan<char> expr = rawExpr.AsSpan().Trim();
            if (int.TryParse(expr, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _))
            {
                return NativeTypes.Long;
            }
            int opIndex = -1;
            bool inBracket = false;
            bool validOp = true;
            for (int i = 0; i < expr.Length; i++)
            {
                char c = expr[i];
                if (c == '[')
                {
                    inBracket = true;
                }
                else if (c == ']')
                {
                    inBracket = false;
                }
                else if (!inBracket && c == '*')
                {
                    if (opIndex >= 0)
                    {
                        validOp = false;
                        break;
                    }
                    opIndex = i;
                }
            }
            if (validOp && opIndex > 0 && opIndex < expr.Length - 1)
            {
                ReadOnlySpan<char> lhs = expr[..opIndex].Trim();
                ReadOnlySpan<char> rhs = expr[(opIndex + 1)..].Trim();
                bool lhsInt = int.TryParse(lhs, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _);
                bool rhsInt = int.TryParse(rhs, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _);
                if ((IsLongFieldRef(lhs, allFields) && rhsInt) || (lhsInt && IsLongFieldRef(rhs, allFields)))
                {
                    return NativeTypes.Long;
                }
            }
        }
        return NativeTypeOf(field.Type);

        static bool IsLongFieldRef(ReadOnlySpan<char> token, IReadOnlyList<NewField> fields)
        {
            if (token.Length >= 2 && token[0] == '[' && token[^1] == ']')
            {
                token = token[1..^1];
            }
            for (int i = 0; i < fields.Count; i++)
            {
                NewField candidate = fields[i];
                if (candidate.Expression is null
                    && candidate.Type == NewFieldType.Long
                    && token.Equals(candidate.Name.AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }
    }

    private SchemaRefusal? ValidateAddedCalculatedField(
        CatalogEntry entry,
        TableDefinition table,
        NewField f,
        string expr,
        IMutationRuleBinder binder,
        PrivateOverlay? overlay)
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
            PhysicalNumber = (ushort)table.MaxColumns,
            VariableIndex = (ushort)table.VariableColumns,
            ColumnId = NextUserColumnId(table),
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
            if (bound is not null
                && HasAddedCalculatedCycle(entry, table, probeTable, newCol.Ordinal, bound.ReferencedColumnOrdinals, binder, overlay))
            {
                return new SchemaRefusal(
                    null,
                    $"NotModelled.CircularCalculatedColumn: appending calculated column '{f.Name}' creates a circular dependency with an existing calculated column");
            }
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

    private bool HasAddedCalculatedCycle(
        CatalogEntry entry,
        TableDefinition table,
        TableDefinition probeTable,
        int newOrdinal,
        IReadOnlyList<int> newRefs,
        IMutationRuleBinder binder,
        PrivateOverlay? overlay)
    {
        if (newRefs.Count == 0)
        {
            return false;
        }
        bool refsExistingCalc = false;
        for (int i = 0; i < newRefs.Count; i++)
        {
            int ord = newRefs[i];
            if ((uint)ord < (uint)table.Columns.Count
                && (table.Columns[ord].CalculatedResultType is not null || ScalarCodecs.IsCalculated(table.Columns[ord], _d.Payload)))
            {
                refsExistingCalc = true;
                break;
            }
        }
        if (!refsExistingCalc)
        {
            return false;
        }

        byte[]? rawLvProp = TryReadTableLvPropRaw(entry, overlay);
        if (rawLvProp is not { Length: > 0 } || PropertyBlob.Read(rawLvProp, out _) is not { } blob)
        {
            return false;
        }

        var edges = new Dictionary<int, int[]>();
        for (int i = 0; i < table.Columns.Count; i++)
        {
            ColumnDescriptor col = table.Columns[i];
            if (col.CalculatedResultType is null && !ScalarCodecs.IsCalculated(col, _d.Payload))
            {
                continue;
            }
            PropertyMap? map = blob.Map(PropertySectionKind.ColumnValues, col.Name);
            StoredProperty? exprProp = map?.Properties.FirstOrDefault(static p => string.Equals(p.Name, "Expression", StringComparison.OrdinalIgnoreCase));
            if (exprProp is null)
            {
                continue;
            }
            PropertyValue decoded = PropertyBlob.Decode(exprProp);
            string? existingExpr = decoded.Failure is null ? decoded.Text?.TrimEnd('\0') : null;
            if (string.IsNullOrWhiteSpace(existingExpr))
            {
                continue;
            }
            using ICalculatedExpression? existingBound = binder.BindCalculated(
                probeTable,
                probeTable.Columns[i],
                existingExpr,
                admissionOnly: false,
                out CalculatedBindStatus existingStatus,
                out _);
            if (existingStatus == CalculatedBindStatus.Admitted && existingBound is not null && existingBound.ReferencedColumnOrdinals.Count > 0)
            {
                edges[i] = [.. existingBound.ReferencedColumnOrdinals];
            }
        }

        var visited = new HashSet<int>();
        var stack = new Stack<int>();
        for (int i = 0; i < newRefs.Count; i++)
        {
            stack.Push(newRefs[i]);
        }
        while (stack.Count > 0)
        {
            int curr = stack.Pop();
            if (curr == newOrdinal)
            {
                return true;
            }
            if (!visited.Add(curr) || !edges.TryGetValue(curr, out int[]? nexts))
            {
                continue;
            }
            for (int i = 0; i < nexts.Length; i++)
            {
                stack.Push(nexts[i]);
            }
        }
        return false;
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
                CalculatedResultType = request.Fields[i].Expression is not null ? NativeTypeOf(request.Fields[i].Type) : null,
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
                if (col.TypeCode is NativeTypes.Integer or NativeTypes.Byte or NativeTypes.Boolean)
                {
                    bool isClockDefault = MutationSemantics.ContainsHostClockFunctionCall(defSource);
                    if (!boundDef.Sample(out CalcDb.Values.NativeVariant sampledDef, out string? sampleFail))
                    {
                        if (isClockDefault && sampleFail is not null)
                        {
                            // evidence/r-q99-ready-gate/expr-clock-default-and-find-accdb (c68b9d07f5.a1 calls 60, 72, 108, 120, 144, 180, 204, 240, 264, 300):
                            // ExpressionRuleBinder.CheckClockDefaultRange rejects out-of-range Byte/YesNo clock defaults
                            // with ACE 6 ("Overflow") and refuses the unprobed YesNo intermediate band with NotModelled.YesNoClockDefaultRange.
                            if (sampleFail.StartsWith("6:", StringComparison.Ordinal))
                            {
                                return new SchemaRefusal(6, null, "Overflow");
                            }
                            if (sampleFail.StartsWith("NotModelled.", StringComparison.Ordinal))
                            {
                                return new SchemaRefusal(null, sampleFail);
                            }
                        }
                    }
                    else if ((col.TypeCode == NativeTypes.Integer && sampledDef.Type == CalcDb.Foundation.VarType.Date)
                        || (isClockDefault && col.TypeCode is NativeTypes.Byte or NativeTypes.Boolean))
                    {
                        // evidence/r-q95-ready-gate/calcvba-shared-values-format-coercion-and-errors-accdb (bf094a5daa.a1 calls 163, 176) and
                        // evidence/r-q99-ready-gate/expr-clock-default-and-find-accdb (c68b9d07f5.a1 calls 60, 72, 108, 120, 144, 180, 204, 240, 264, 300):
                        // Integer (Int16 Date/Now/Time defaults), Byte (0..255), and YesNo ([0..255] ok, outside Int16 -> 6,
                        // unprobed [-32768..-1] / (255..32767] -> NotModelled.YesNoClockDefaultRange, mirroring ExpressionRuleBinder.CheckClockDefaultRange)
                        // fail draft TableDefs.Append with DAO 6 ("Overflow", DAO.Field) without creating the table when out of range.
                        double? numericValue = sampledDef.Type switch
                        {
                            CalcDb.Foundation.VarType.Date or CalcDb.Foundation.VarType.R8 => sampledDef.Double,
                            CalcDb.Foundation.VarType.R4 => BitConverter.Int32BitsToSingle((int)sampledDef.Int64),
                            CalcDb.Foundation.VarType.UI1 => (byte)sampledDef.Int64,
                            CalcDb.Foundation.VarType.I2 or CalcDb.Foundation.VarType.Bool => (short)sampledDef.Int64,
                            CalcDb.Foundation.VarType.I4 => (int)sampledDef.Int64,
                            CalcDb.Foundation.VarType.I8 => (double)sampledDef.Int64,
                            CalcDb.Foundation.VarType.Currency => sampledDef.Int64 / 10000.0,
                            CalcDb.Foundation.VarType.Decimal => (double)CalcDb.Values.OwnedVariant.ReadDecimal(sampledDef).ToDecimal(),
                            _ => null,
                        };
                        if (numericValue is double rawNum)
                        {
                            double rounded = Math.Round(rawNum, MidpointRounding.ToEven);
                            (double minVal, double maxVal) = col.TypeCode == NativeTypes.Byte
                                ? ((double)byte.MinValue, (double)byte.MaxValue)
                                : ((double)short.MinValue, (double)short.MaxValue);
                            if (double.IsNaN(rounded) || rounded < minVal || rounded > maxVal)
                            {
                                return new SchemaRefusal(6, null, "Overflow");
                            }
                            if (col.TypeCode == NativeTypes.Boolean && (rounded < 0 || rounded > byte.MaxValue))
                            {
                                return new SchemaRefusal(null, $"NotModelled.YesNoClockDefaultRange: YesNo clock default value {rounded} is in an unprobed range");
                            }
                        }
                    }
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
        bool allowSharedLval = false,
        bool allowSharedLvalSpill = false)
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
        if (allowSharedLvalSpill)
        {
            // ACCDB DAO TableDefs.Append multi-page FreeMap placement and shared LVAL spill
            // (evidence/r-q113-ready-gate/msys-objects-lvprop-shared-spill-accdb r-q113-msys-objects-lvprop-spill-v2.a1.json,
            // evidence/r-q67-ready-gate/calc-recompute-and-text-date-accdb 69ae3fe147.a1.json):
            // simulate each incremental LvProp step across all FreeMap LVAL pages, tracking FreeMap leave/rejoin
            // (<= 235 leaves, >= 264 stays/rejoins, 236..263 refused) and 2-page selection (<= 252 lowest, >= 261 highest,
            // 253..260 and >= 3 fitting pages refused).
            if (freePages.Count >= 3)
            {
                return new SchemaRefusal(null, $"MSysObjects.LvProp free map holds {freePages.Count} pages ({string.Join(", ", freePages)}): choosing among 3+ free MSysObjects.LvProp LVAL pages is not recorded");
            }
            List<SimLvalPage> simPages = [];
            foreach (uint fp in freePages)
            {
                byte[]? sharedBytes = PinCopy(fp);
                if (sharedBytes is null || !DataPages.IsLvalPage(sharedBytes, _d))
                {
                    return new SchemaRefusal(null, $"MSysObjects.LvProp shared LVAL page {fp} could not be read");
                }
                int slots = (int)_d.DataPage.RowCount.Read(sharedBytes);
                int free = (int)_d.DataPage.FreeCount.Read(sharedBytes);
                int otherLive = pageDataCapacity - (slots * _d.DataPage.SlotEntryBytes) - free;
                if (otherLive <= 0)
                {
                    return new SchemaRefusal(null, $"MSysObjects.LvProp shared LVAL page {fp} holds no live bytes ({otherLive}): reusing an empty free-map LVAL page is not recorded");
                }
                simPages.Add(new SimLvalPage(fp, isExisting: true, inFreeMap: true, slots, free, otherLive));
            }
            int currentPageIdx = -1;
            for (int k = 0; k < steps.Count; k++)
            {
                DaoPropertyStep step = steps[k];
                int blobBytes = PropertyBlob.Encode(step.Names, step.Maps).Length;
                if (blobBytes <= LongValuePlan.InlinePayloadMax)
                {
                    if (currentPageIdx >= 0)
                    {
                        return new SchemaRefusal(null, "MSysObjects.LvProp shrinking from SingleRow to inline is not recorded");
                    }
                    continue;
                }
                int needed = blobBytes + _d.DataPage.SlotEntryBytes;
                List<int> inFreeIndices = [];
                List<int> withRoom = [];
                for (int i = 0; i < simPages.Count; i++)
                {
                    SimLvalPage sp = simPages[i];
                    if (sp.Retired || !sp.InFreeMap)
                    {
                        continue;
                    }
                    inFreeIndices.Add(i);
                    if (sp.Free >= needed && sp.Slots < _d.DataPage.WriterSlotLimit)
                    {
                        withRoom.Add(i);
                    }
                }
                inFreeIndices.Sort((a, b) => simPages[a].Page.CompareTo(simPages[b].Page));
                withRoom.Sort((a, b) => simPages[a].Page.CompareTo(simPages[b].Page));

                int targetIdx = -1;
                if (inFreeIndices.Count >= 3)
                {
                    return new SchemaRefusal(null, $"MSysObjects.LvProp free map holds {inFreeIndices.Count} pages for {routeLabel} step {k + 1} ({step.FieldName}): choosing among 3 or more free MSysObjects.LvProp LVAL pages is not recorded");
                }
                if (withRoom.Count == 0 && inFreeIndices.Count >= 2)
                {
                    return new SchemaRefusal(null, $"MSysObjects.LvProp free map already holds {inFreeIndices.Count} non-fitting pages for {routeLabel} step {k + 1} ({step.FieldName}): allocating a 3rd concurrent MSysObjects.LvProp LVAL page is not recorded");
                }
                if (withRoom.Count == 2)
                {
                    if (blobBytes <= LvalMultiFreeLowestAtOrBelow)
                    {
                        targetIdx = withRoom[0];
                    }
                    else if (blobBytes >= LvalMultiFreeHighestAtOrAbove)
                    {
                        targetIdx = withRoom[1];
                    }
                    else
                    {
                        return new SchemaRefusal(null, $"MSysObjects.LvProp blob ({blobBytes} bytes) for {routeLabel} step {k + 1} ({step.FieldName}) with 2 free-map pages having room falls in the undecided {LvalMultiFreeLowestAtOrBelow + 1}..{LvalMultiFreeHighestAtOrAbove - 1}-byte band");
                    }
                }
                else if (withRoom.Count == 1)
                {
                    int only = withRoom[0];
                    if (inFreeIndices.Count > 1)
                    {
                        bool expectedLowest = blobBytes <= LvalMultiFreeLowestAtOrBelow && only == inFreeIndices[0];
                        bool expectedHighest = blobBytes >= LvalMultiFreeHighestAtOrAbove && only == inFreeIndices[^1];
                        if (!expectedLowest && !expectedHighest)
                        {
                            return new SchemaRefusal(null, $"MSysObjects.LvProp LVAL page {simPages[inFreeIndices[0]].Page} lacks room and page {simPages[only].Page} follows for {routeLabel} step {k + 1} ({step.FieldName}, {blobBytes} bytes): walking past a non-fitting MSysObjects.LvProp LVAL page is not recorded");
                        }
                    }
                    targetIdx = only;
                }

                if (targetIdx < 0)
                {
                    int freshFree = pageDataCapacity - needed;
                    if (freshFree < LvalFreeMapStaysAtOrAbove)
                    {
                        return new SchemaRefusal(null, $"MSysObjects.LvProp new LVAL page after step {k + 1} ({step.FieldName}) would keep {freshFree} free bytes (< {LvalFreeMapStaysAtOrAbove}): leaving or uncertain MSysObjects.LvProp free map is not recorded");
                    }
                    lvalPagesNeeded++;
                    // Synthetic page numbers sort strictly above all existing pages and in ascending allocation order.
                    uint syntheticPage = (uint)InlineMapPageLimit + (uint)lvalPagesNeeded;
                    SimLvalPage added = new(syntheticPage, isExisting: false, inFreeMap: true, slots: 1, free: freshFree, otherLiveBytes: 0)
                    {
                        CurrentRowBytes = blobBytes,
                    };
                    simPages.Add(added);
                    targetIdx = simPages.Count - 1;
                }
                else if (targetIdx == currentPageIdx)
                {
                    SimLvalPage cur = simPages[targetIdx];
                    cur.Slots++;
                    cur.Free = pageDataCapacity - (cur.Slots * _d.DataPage.SlotEntryBytes) - cur.OtherLiveBytes - blobBytes;
                    cur.CurrentRowBytes = blobBytes;
                    if (cur.Free <= LvalFreeMapLeavesAtOrBelow)
                    {
                        cur.InFreeMap = false;
                    }
                    else if (cur.Free < LvalFreeMapStaysAtOrAbove)
                    {
                        return new SchemaRefusal(null, $"MSysObjects.LvProp LVAL page after step {k + 1} ({step.FieldName}) would keep {cur.Free} free bytes (between {LvalFreeMapLeavesAtOrBelow + 1} and {LvalFreeMapStaysAtOrAbove - 1}): whether it leaves the long-value free map is not recorded (R-FMT-2 LV form selection Open)");
                    }
                }
                else
                {
                    SimLvalPage dst = simPages[targetIdx];
                    dst.Slots++;
                    dst.Free -= needed;
                    dst.CurrentRowBytes = blobBytes;
                    if (dst.Free <= LvalFreeMapLeavesAtOrBelow)
                    {
                        dst.InFreeMap = false;
                    }
                    else if (dst.Free < LvalFreeMapStaysAtOrAbove)
                    {
                        return new SchemaRefusal(null, $"MSysObjects.LvProp LVAL page after step {k + 1} ({step.FieldName}) would keep {dst.Free} free bytes (between {LvalFreeMapLeavesAtOrBelow + 1} and {LvalFreeMapStaysAtOrAbove - 1}): whether it leaves the long-value free map is not recorded (R-FMT-2 LV form selection Open)");
                    }
                }

                if (currentPageIdx >= 0 && targetIdx != currentPageIdx)
                {
                    SimLvalPage old = simPages[currentPageIdx];
                    if (old.OtherLiveBytes == 0)
                    {
                        old.Retired = true;
                        old.InFreeMap = false;
                        old.CurrentRowBytes = 0;
                    }
                    else
                    {
                        old.Free += old.CurrentRowBytes;
                        old.CurrentRowBytes = 0;
                        if (!old.InFreeMap)
                        {
                            if (old.Free >= LvalFreeMapStaysAtOrAbove)
                            {
                                old.InFreeMap = true;
                            }
                            else if (old.Free > LvalFreeMapLeavesAtOrBelow)
                            {
                                return new SchemaRefusal(null, $"MSysObjects.LvProp LVAL page {old.Page} after step {k + 1} ({step.FieldName}) deletion would keep {old.Free} free bytes (between {LvalFreeMapLeavesAtOrBelow + 1} and {LvalFreeMapStaysAtOrAbove - 1}): whether it rejoins the long-value free map is not recorded (R-FMT-2 LV form selection Open)");
                            }
                        }
                    }
                }
                currentPageIdx = targetIdx;
            }
        }
        else
        {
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

    private static bool IsSingleMemoIndexedTable(CreateTableRequest request) =>
        request.Route == SchemaRoute.Sql
        && request.Fields.Count == 1
        && request.Fields[0].Type == NewFieldType.Memo
        && request.AllIndexes.Count == 1;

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
}
