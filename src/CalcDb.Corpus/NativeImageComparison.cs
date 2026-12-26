using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using CalcDb.Catalog;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;

namespace CalcDb.Corpus;

/// <summary>
/// Verdict of comparing two database images under II-15 §14's 4-view structural verification:
/// View 1 (catalog &amp; schema), View 2 (normalized logical row multiset), View 3 (B-tree index consistency),
/// and View 4 (page allocation ownership, free space, LVAL/overflow locators, and header opaque regions).
/// </summary>
public sealed record NativeImageVerdict(
    ComparisonStatus Status,
    NativeImageReport? OracleReport,
    NativeImageReport? CandidateReport,
    IReadOnlyList<StructuralFinding> Findings,
    bool FindingsTruncated,
    IReadOnlyList<string> Notes)
{
    public bool Matched => Status == ComparisonStatus.Matched;

    public StructuralFinding? FirstFinding => Findings.Count > 0 ? Findings[0] : null;
}

/// <summary>
/// II-15 §14 4-view structural comparator for Jet 4 MDB and ACE ACCDB database images.
/// Normalizes away physical RIDs, page/slot placement, physical row order, and ACE clock/SID noise while
/// strictly enforcing structural schema parity, logical row multiset parity (§13), B-tree integrity,
/// allocation ownership, and header invariants.
/// </summary>
public static partial class NativeImageComparison
{
    public delegate ulong RowDigest(ReadOnlySpan<byte> encodedRow);

    public static ulong Sha256Digest(ReadOnlySpan<byte> encoded) =>
        BinaryPrimitives.ReadUInt64BigEndian(SHA256.HashData(encoded));

    public static NativeImageVerdict Compare(
        ReadOnlyMemory<byte> oracleBytes,
        ReadOnlyMemory<byte> candidateBytes,
        FormatDescriptor? descriptor = null,
        int maxFindings = 64,
        RowDigest? digest = null,
        NativeImageInspectionOptions? options = null,
        string? oracleAttemptDirectory = null,
        string? candidateAttemptDirectory = null)
    {
        FormatDescriptor d = descriptor ?? FormatDescriptor.Jet4Family;
        digest ??= Sha256Digest;

        NativeImageReport oracle = NativeImageInspector.VerifyStandalone(oracleBytes, d, options);
        NativeImageReport candidate = NativeImageInspector.VerifyStandalone(candidateBytes, d, options);

        var findings = new List<StructuralFinding>();
        bool truncated = false;
        bool hasFault = false;
        bool hasUnresolved = false;
        void AddFinding(StructuralFinding f)
        {
            if (f.Severity == StructuralSeverity.Fault)
            {
                hasFault = true;
            }
            else if (f.Severity == StructuralSeverity.Unresolved)
            {
                hasUnresolved = true;
            }
            if (findings.Count < maxFindings)
            {
                findings.Add(f);
            }
            else
            {
                truncated = true;
            }
        }

        foreach (StructuralFinding f in oracle.Findings)
        {
            AddFinding(f with { Path = "oracle." + f.Path });
        }
        foreach (StructuralFinding f in candidate.Findings)
        {
            AddFinding(f with { Path = "candidate." + f.Path });
        }

        var notes = new List<string>();
        foreach (string n in oracle.Notes)
        {
            notes.Add("oracle: " + n);
        }
        foreach (string n in candidate.Notes)
        {
            notes.Add("candidate: " + n);
        }
        if (oracle.Profile is not null && candidate.Profile is not null)
        {
            ComplexCatalogMap oracleComplex = ExtractComplexCatalogMap(oracle);
            ComplexCatalogMap candidateComplex = ExtractComplexCatalogMap(candidate);
            CompareCatalogAndSchema(oracle, candidate, oracleComplex, candidateComplex, d, oracleAttemptDirectory, candidateAttemptDirectory, AddFinding, notes);
            CompareLogicalRowMultisets(oracle, candidate, oracleComplex, candidateComplex, digest, AddFinding, notes);
        }
        else if (!hasFault && !hasUnresolved)
        {
            hasFault = true;
        }

        if (!hasFault && !hasUnresolved && (oracle.ProfileRefusal != ProfileRefusal.None || candidate.ProfileRefusal != ProfileRefusal.None))
        {
            hasFault = true;
        }

        ComparisonStatus status;
        if (hasFault)
        {
            status = ComparisonStatus.Mismatched;
        }
        else if (hasUnresolved)
        {
            status = ComparisonStatus.Unresolved;
        }
        else
        {
            status = ComparisonStatus.Matched;
        }

        notes.Insert(0, string.Create(
            CultureInfo.InvariantCulture,
            $"tables={oracle.UserTables.Count}/{candidate.UserTables.Count}, linked={oracle.LinkedTables.Count}/{candidate.LinkedTables.Count}, queries={oracle.Queries.Count}/{candidate.Queries.Count}, relations={oracle.Relationships.Count}/{candidate.Relationships.Count}, checks={oracle.CheckConstraints.Count}/{candidate.CheckConstraints.Count}"));

        return new NativeImageVerdict(status, oracle, candidate, findings, truncated, notes);
    }

    private static void CompareCatalogAndSchema(
        NativeImageReport oracle,
        NativeImageReport candidate,
        ComplexCatalogMap oracleComplex,
        ComplexCatalogMap candidateComplex,
        FormatDescriptor d,
        string? oracleAttemptDirectory,
        string? candidateAttemptDirectory,
        Action<StructuralFinding> addFinding,
        List<string> notes)
    {
        if (oracle.Profile!.IsAce != candidate.Profile!.IsAce)
        {
            addFinding(new StructuralFinding(
                StructuralView.CatalogAndSchema,
                "SchemaFormatFamilyMismatch",
                "database.format",
                $"Format family differs: expected {oracle.Profile.Format}, actual {candidate.Profile.Format}.",
                Expected: oracle.Profile.Format.ToString(),
                Actual: candidate.Profile.Format.ToString()));
        }
        if (oracle.SortOrder != candidate.SortOrder)
        {
            addFinding(new StructuralFinding(
                StructuralView.CatalogAndSchema,
                "SchemaDatabaseSortOrderMismatch",
                "database.sortOrder",
                $"Database sort order differs: expected {oracle.SortOrder}, actual {candidate.SortOrder}.",
                Expected: oracle.SortOrder?.ToString(),
                Actual: candidate.SortOrder?.ToString()));
        }
        if (oracle.CodePage != candidate.CodePage)
        {
            addFinding(new StructuralFinding(
                StructuralView.CatalogAndSchema,
                "SchemaDatabaseCodePageMismatch",
                "database.codePage",
                $"Database code page differs: expected {oracle.CodePage}, actual {candidate.CodePage}.",
                Expected: oracle.CodePage?.ToString(CultureInfo.InvariantCulture),
                Actual: candidate.CodePage?.ToString(CultureInfo.InvariantCulture)));
        }

        ComparePropertyBlobs("MSysDb.Properties", oracle.DatabaseProperties, candidate.DatabaseProperties, addFinding);

        var oraclePageToName = ToSafeLookup(oracle.UserTables, t => t.Definition.FirstPage, oracleComplex.CanonicalTableName);
        var candidatePageToName = ToSafeLookup(candidate.UserTables, t => t.Definition.FirstPage, candidateComplex.CanonicalTableName);

        var oracleByName = ToSafeLookup(oracle.UserTables, oracleComplex.CanonicalTableName, StringComparer.OrdinalIgnoreCase,
            dup => addFinding(new StructuralFinding(StructuralView.CatalogAndSchema, "SchemaDuplicateTableName", $"oracle.table[{dup.Entry.Name}]", $"Oracle catalog contains duplicate user table name '{dup.Entry.Name}'.")));
        var candidateByName = ToSafeLookup(candidate.UserTables, candidateComplex.CanonicalTableName, StringComparer.OrdinalIgnoreCase,
            dup => addFinding(new StructuralFinding(StructuralView.CatalogAndSchema, "SchemaDuplicateTableName", $"table[{dup.Entry.Name}]", $"Candidate catalog contains duplicate user table name '{dup.Entry.Name}'.")));

        foreach (string name in oracleByName.Keys.Union(candidateByName.Keys, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
        {
            bool hasOracle = oracleByName.TryGetValue(name, out InspectedTable? ot);
            bool hasCandidate = candidateByName.TryGetValue(name, out InspectedTable? ct);
            if (!hasOracle)
            {
                addFinding(new StructuralFinding(
                    StructuralView.CatalogAndSchema,
                    "SchemaExtraTable",
                    $"table[{ct!.Entry.Name}]",
                    $"Candidate contains extra user table '{ct.Entry.Name}'.",
                    Expected: "(absent)",
                    Actual: ct.Entry.Name));
                continue;
            }
            if (!hasCandidate)
            {
                addFinding(new StructuralFinding(
                    StructuralView.CatalogAndSchema,
                    "SchemaMissingTable",
                    $"table[{ot!.Entry.Name}]",
                    $"Candidate is missing user table '{ot.Entry.Name}'.",
                    Expected: ot.Entry.Name,
                    Actual: "(absent)"));
                continue;
            }

            bool isCanonicalComplexFlat = oracleComplex.IsCanonicalFlatTable(ot!.Entry.Id) && candidateComplex.IsCanonicalFlatTable(ct!.Entry.Id);
            if (isCanonicalComplexFlat
                ? !string.Equals(ot!.Entry.Name[35..], ct!.Entry.Name[35..], StringComparison.Ordinal)
                : !string.Equals(ot!.Entry.Name, ct!.Entry.Name, StringComparison.Ordinal))
            {
                addFinding(new StructuralFinding(
                    StructuralView.CatalogAndSchema,
                    "SchemaTableNameMismatch",
                    $"table[{ot!.Entry.Name}]",
                    $"Table name casing differs: expected '{ot.Entry.Name}', actual '{ct!.Entry.Name}'.",
                    Expected: ot.Entry.Name,
                    Actual: ct.Entry.Name));
            }

            CompareTableSchema(ot!, ct!, d, oracle.Profile!.IsAce && candidate.Profile!.IsAce, isCanonicalComplexFlat, oraclePageToName, candidatePageToName, addFinding);
            ComparePropertyBlobs($"table[{ot!.Entry.Name}].Properties", ot.Properties, ct!.Properties, addFinding, allowGeneratedCheckConstraints: true);
        }

        CompareComplexColumns(oracleComplex, candidateComplex, addFinding);

        MvfHelperQueryMap oracleHelpers = ExtractMvfHelperQueryMap(oracle, oracleComplex);
        MvfHelperQueryMap candidateHelpers = ExtractMvfHelperQueryMap(candidate, candidateComplex);

        CompareLinkedTables(oracle.LinkedTables, candidate.LinkedTables, oracleAttemptDirectory, candidateAttemptDirectory, addFinding);
        CompareQueries(oracle.Queries, candidate.Queries, oracleComplex, candidateComplex, oracleHelpers, candidateHelpers, addFinding);
        CompareRelationships(oracle.Relationships, candidate.Relationships, oracleComplex, candidateComplex, addFinding);
        CompareCheckConstraints(oracle.CheckConstraints, candidate.CheckConstraints, addFinding);
        VerifyGeneratedCheckConstraintCrossViewIdentity(oracle, "oracle.", addFinding);
        VerifyGeneratedCheckConstraintCrossViewIdentity(candidate, "", addFinding);
        CompareSecurityDescriptors(oracle, candidate, oracleComplex, candidateComplex, oracleHelpers, candidateHelpers, addFinding, notes);
    }

    private static void CompareTableSchema(
        InspectedTable ot,
        InspectedTable ct,
        FormatDescriptor d,
        bool isAccdb,
        bool isCanonicalComplexFlat,
        Dictionary<uint, string> oraclePageToName,
        Dictionary<uint, string> candidatePageToName,
        Action<StructuralFinding> addFinding)
    {
        string tablePath = $"table[{ot.Entry.Name}]";
        TableDefinition od = ot.Definition;
        TableDefinition cd = ct.Definition;

        if (ot.Entry.Flags != ct.Entry.Flags)
        {
            addFinding(new StructuralFinding(
                StructuralView.CatalogAndSchema,
                "SchemaTableFlagsMismatch",
                $"{tablePath}.Flags",
                $"MSysObjects.Flags differs on '{ot.Entry.Name}'.",
                Expected: $"0x{unchecked((uint)ot.Entry.Flags):X8}",
                Actual: $"0x{unchecked((uint)ct.Entry.Flags):X8}"));
        }

        if (od.TableType != cd.TableType)
        {
            addFinding(new StructuralFinding(
                StructuralView.CatalogAndSchema,
                "SchemaTableTypeMismatch",
                $"{tablePath}.TableType",
                $"TableType differs on '{ot.Entry.Name}'.",
                Expected: od.TableType.ToString(CultureInfo.InvariantCulture),
                Actual: cd.TableType.ToString(CultureInfo.InvariantCulture)));
        }

        if (!isCanonicalComplexFlat && od.AutoNumber != cd.AutoNumber)
        {
            addFinding(new StructuralFinding(
                StructuralView.CatalogAndSchema,
                "SchemaAutoNumberMismatch",
                $"{tablePath}.AutoNumber",
                $"AutoNumber counter differs on '{ot.Entry.Name}'.",
                Expected: od.AutoNumber.ToString(CultureInfo.InvariantCulture),
                Actual: cd.AutoNumber.ToString(CultureInfo.InvariantCulture)));
        }

        if (od.AutoNumberIncrement != cd.AutoNumberIncrement)
        {
            addFinding(new StructuralFinding(
                StructuralView.CatalogAndSchema,
                "SchemaAutoNumberIncrementMismatch",
                $"{tablePath}.AutoNumberIncrement",
                $"AutoNumberIncrement differs on '{ot.Entry.Name}'.",
                Expected: od.AutoNumberIncrement.ToString(CultureInfo.InvariantCulture),
                Actual: cd.AutoNumberIncrement.ToString(CultureInfo.InvariantCulture)));
        }

        if (isAccdb && !isCanonicalComplexFlat && od.ComplexAutoNumber != cd.ComplexAutoNumber)
        {
            addFinding(new StructuralFinding(
                StructuralView.CatalogAndSchema,
                "SchemaComplexAutoNumberMismatch",
                $"{tablePath}.ComplexAutoNumber",
                $"ComplexAutoNumber counter differs on '{ot.Entry.Name}'.",
                Expected: od.ComplexAutoNumber.ToString(CultureInfo.InvariantCulture),
                Actual: cd.ComplexAutoNumber.ToString(CultureInfo.InvariantCulture)));
        }

        if (od.Columns.Count != cd.Columns.Count)
        {
            addFinding(new StructuralFinding(
                StructuralView.CatalogAndSchema,
                "SchemaColumnCountMismatch",
                $"{tablePath}.Columns",
                $"Column count differs on '{ot.Entry.Name}': expected {od.Columns.Count}, actual {cd.Columns.Count}.",
                Expected: od.Columns.Count.ToString(CultureInfo.InvariantCulture),
                Actual: cd.Columns.Count.ToString(CultureInfo.InvariantCulture)));
        }
        else
        {
            for (int i = 0; i < od.Columns.Count; i++)
            {
                ColumnDescriptor oc = od.Columns[i];
                ColumnDescriptor cc = cd.Columns[i];
                string colPath = $"{tablePath}.col[{i}:{oc.Name}]";
                string expColSig = ColumnSignature(oc);
                string actColSig = ColumnSignature(cc);
                if (expColSig != actColSig)
                {
                    addFinding(new StructuralFinding(
                        StructuralView.CatalogAndSchema,
                        "SchemaColumnMismatch",
                        colPath,
                        $"Column definition differs at ordinal {i} of '{ot.Entry.Name}'.",
                        Expected: expColSig,
                        Actual: actColSig));
                }
            }
        }

        // Compare logical indexes by canonical Name (physical/logical index ordinals, random hex unnamed-PK/UNIQUE/FK
        // names, and random 32-hex complex/VersionHistory column index names may differ across ACE and CalcDb).
        var oColsByPhys = ToSafeLookup(od.Columns, c => c.PhysicalNumber, c => c.Name);
        var cColsByPhys = ToSafeLookup(cd.Columns, c => c.PhysicalNumber, c => c.Name);
        var oIndexes = ToSafeLookup(od.LogicalIndexes, l => CanonicalIndexName(od, l, oColsByPhys, oraclePageToName), StringComparer.OrdinalIgnoreCase,
            dup => addFinding(new StructuralFinding(StructuralView.CatalogAndSchema, "SchemaDuplicateIndexName", $"oracle.{tablePath}.index[{dup.Name}]", $"Oracle table '{ot.Entry.Name}' has duplicate index name '{dup.Name}'.")));
        var cIndexes = ToSafeLookup(cd.LogicalIndexes, l => CanonicalIndexName(cd, l, cColsByPhys, candidatePageToName), StringComparer.OrdinalIgnoreCase,
            dup => addFinding(new StructuralFinding(StructuralView.CatalogAndSchema, "SchemaDuplicateIndexName", $"{tablePath}.index[{dup.Name}]", $"Candidate table '{ot.Entry.Name}' has duplicate index name '{dup.Name}'.")));

        foreach (string ixName in oIndexes.Keys.Union(cIndexes.Keys, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
        {
            bool hasO = oIndexes.TryGetValue(ixName, out LogicalIndex? ol);
            bool hasC = cIndexes.TryGetValue(ixName, out LogicalIndex? cl);
            if (!hasO)
            {
                addFinding(new StructuralFinding(
                    StructuralView.CatalogAndSchema,
                    "SchemaExtraIndex",
                    $"{tablePath}.index[{cl!.Name}]",
                    $"Candidate table '{ot.Entry.Name}' has extra index '{cl.Name}'.",
                    Expected: "(absent)",
                    Actual: cl.Name));
                continue;
            }
            if (!hasC)
            {
                addFinding(new StructuralFinding(
                    StructuralView.CatalogAndSchema,
                    "SchemaMissingIndex",
                    $"{tablePath}.index[{ol!.Name}]",
                    $"Candidate table '{ot.Entry.Name}' is missing index '{ol.Name}'.",
                    Expected: ol.Name,
                    Actual: "(absent)"));
                continue;
            }

            PhysicalIndex? op = od.PhysicalOf(ol!);
            PhysicalIndex? cp = cd.PhysicalOf(cl!);
            string expSig = IndexSignature(od, ol!, op, oColsByPhys, oraclePageToName, d);
            string actSig = IndexSignature(cd, cl!, cp, cColsByPhys, candidatePageToName, d);
            if (expSig != actSig)
            {
                addFinding(new StructuralFinding(
                    StructuralView.CatalogAndSchema,
                    "SchemaIndexMismatch",
                    $"{tablePath}.index[{ol!.Name}]",
                    $"Index '{ol!.Name}' on '{ot.Entry.Name}' differs structurally.",
                    Expected: expSig,
                    Actual: actSig));
            }
        }
    }

    private static string ColumnSignature(ColumnDescriptor c) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"ord={c.Ordinal};name={c.Name};type={c.TypeCode};flags=0x{c.Flags:X2};ext=0x{c.ExtendedFlags:X2};fixed={c.IsFixed};auto={c.IsAutoNumber};fixOff={c.FixedOffset};varIdx={c.VariableIndex};len={c.Length};prec={c.NumericPrecision};scale={c.NumericScale};calc={c.CalculatedResultType?.ToString(CultureInfo.InvariantCulture) ?? "-"};sort={c.TextSort?.Identifier.ToString(CultureInfo.InvariantCulture) ?? "-"}/{c.TextSort?.Reserved.ToString(CultureInfo.InvariantCulture) ?? "-"}/{c.TextSort?.Version.ToString(CultureInfo.InvariantCulture) ?? "-"}");

    private static string IndexSignature(
        TableDefinition table,
        LogicalIndex l,
        PhysicalIndex? p,
        Dictionary<int, string> colsByPhys,
        Dictionary<uint, string> pageToTableName,
        FormatDescriptor d)
    {
        string relTable = l.RelatedTable == 0 ? "-" : pageToTableName.GetValueOrDefault(l.RelatedTable, $"page:{l.RelatedTable}");
        string cols = p is null
            ? "(none)"
            : string.Join(",", p.Columns.Select(c => $"{colsByPhys.GetValueOrDefault(c.PhysicalNumber, $"#{c.PhysicalNumber}")}:{(c.Ascending ? "ASC" : "DESC")}:0x{c.Flags:X2}"));
        bool unique = p?.Unique(d.IndexDescriptor) ?? false;
        bool ignoreNulls = p?.IgnoreNulls(d.IndexDescriptor) ?? false;
        bool required = p?.Required(d.IndexDescriptor) ?? false;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"name={CanonicalIndexName(table, l, colsByPhys, pageToTableName)};type={l.IndexType};unique={unique};ignoreNulls={ignoreNulls};disallowNull={required};relType={l.RelatedTableType};relTable={relTable};upd=0x{l.UpdateAction:X2};del=0x{l.DeleteAction:X2};cols=[{cols}]");
    }

    private static string CanonicalIndexName(
        TableDefinition table,
        LogicalIndex index,
        Dictionary<int, string> colsByPhys,
        Dictionary<uint, string> pageToTableName)
    {
        if (IsGeneratedUnnamedPrimaryKeyName(index.Name))
        {
            if (index.IndexType == 1)
            {
                return "(unnamed-primary-key)";
            }
            PhysicalIndex? p = table.PhysicalOf(index);
            string cols = p is null
                ? "(none)"
                : string.Join(",", p.Columns.Select(c => colsByPhys.GetValueOrDefault(c.PhysicalNumber, $"#{c.PhysicalNumber}")));
            return $"(unnamed-index:{cols})";
        }
        if (index.IndexType == 2 && IsGeneratedUnnamedForeignKeyName(index.Name))
        {
            string relTable = index.RelatedTable == 0 ? "-" : pageToTableName.GetValueOrDefault(index.RelatedTable, $"page:{index.RelatedTable}");
            PhysicalIndex? p = table.PhysicalOf(index);
            string cols = p is null
                ? "(none)"
                : string.Join(",", p.Columns.Select(c => colsByPhys.GetValueOrDefault(c.PhysicalNumber, $"#{c.PhysicalNumber}")));
            return $"(unnamed-foreign-key:{relTable}:{cols})";
        }
        if (TryGetComplexIndexColumnName(table, index, out string? columnName))
        {
            return $"(complex-index:{columnName})";
        }
        return index.Name;
    }

    private static bool TryGetComplexIndexColumnName(
        TableDefinition table,
        LogicalIndex index,
        out string? columnName)
    {
        columnName = null;
        if (index.IndexType != 0)
        {
            return false;
        }
        PhysicalIndex? phys = table.PhysicalOf(index);
        if (phys is null || phys.Columns.Count != 1)
        {
            return false;
        }
        int physCol = phys.Columns[0].PhysicalNumber;
        ColumnDescriptor? col = null;
        for (int i = 0; i < table.Columns.Count; i++)
        {
            if (table.Columns[i].PhysicalNumber == physCol)
            {
                col = table.Columns[i];
                break;
            }
        }
        if (col is null || col.TypeCode != NativeTypes.Complex)
        {
            return false;
        }
        if (IsGeneratedVersionHistoryColumnName(col.Name)
            && (col.ExtendedFlags & 0x20) != 0
            && IsGeneratedVersionHistoryIndexName(index.Name, col.Name))
        {
            // Keep the exact VersionHistory_<GUID36> column name (ACE 16 emits the constant
            // VersionHistory_F5F8918F-0A3F-4DA9-AE71-184EE5012880); only the trailing random 32-hex index suffix varies.
            columnName = col.Name;
            return true;
        }
        if (!IsGeneratedComplexColumnIndexName(index.Name, col.Name))
        {
            return false;
        }
        columnName = col.Name;
        return true;
    }

    private static bool IsHex32(ReadOnlySpan<char> value)
    {
        if (value.Length != 32)
        {
            return false;
        }
        for (int i = 0; i < 32; i++)
        {
            if (!Uri.IsHexDigit(value[i]))
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsHyphenatedGuid36(ReadOnlySpan<char> value)
    {
        if (value.Length != 36
            || value[8] != '-'
            || value[13] != '-'
            || value[18] != '-'
            || value[23] != '-')
        {
            return false;
        }
        for (int i = 0; i < 36; i++)
        {
            if (i is 8 or 13 or 18 or 23)
            {
                continue;
            }
            if (!Uri.IsHexDigit(value[i]))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Generated hidden VersionHistory complex column name on a host table with an AppendOnly Memo column:
    /// <c>VersionHistory_{GUID36}</c> (<c>evidence/r-q77-lab-ready-gate/compactor-complex-self-fk-insert-select-and-group-expr</c>
    /// <c>354891b4ce.a1</c>, <c>evidence/r-fix-cat-txn/create-cx-history-accdb</c>).
    /// </summary>
    internal static bool IsGeneratedVersionHistoryColumnName(string columnName) =>
        columnName.Length == 51
        && columnName.StartsWith("VersionHistory_", StringComparison.Ordinal)
        && IsHyphenatedGuid36(columnName.AsSpan(15));

    /// <summary>
    /// Generated dynamic VersionHistory complex type system table: <c>MSysComplexTypeVH_{32-HEX}</c>
    /// (<c>evidence/r-q77-lab-ready-gate/compactor-complex-self-fk-insert-select-and-group-expr</c> <c>354891b4ce.a1</c>).
    /// </summary>
    internal static bool IsGeneratedVersionHistoryTypeTableName(string tableName) =>
        tableName.Length == 50
        && tableName.StartsWith("MSysComplexTypeVH_", StringComparison.Ordinal)
        && IsHex32(tableName.AsSpan(18));

    /// <summary>
    /// Generated VersionHistory timestamp column inside <c>MSysComplexTypeVH_*</c> and <c>f_*_VersionHistory_*</c>:
    /// <c>Modified_{GUID36}</c>.
    /// </summary>
    internal static bool IsGeneratedVersionHistoryModifiedColumnName(string columnName) =>
        columnName.Length == 45
        && columnName.StartsWith("Modified_", StringComparison.Ordinal)
        && IsHyphenatedGuid36(columnName.AsSpan(9));

    /// <summary>
    /// Generated hidden index name for a VersionHistory complex column on its host table:
    /// <c>VersionHistory_{GUID36[..16]}_{32-HEX}</c> (64 chars; recorded across all retained ACE 16 AppendOnly images,
    /// e.g. <c>VersionHistory_F5F8918F-0A3F-4D_&lt;32-HEX&gt;</c> in
    /// <c>evidence/r-q77-lab-ready-gate/compactor-complex-self-fk-insert-select-and-group-expr</c> <c>354891b4ce.a1</c>
    /// and <c>evidence/r-fix-cat-txn/create-cx-history-accdb</c> <c>f1375ec3f6.a1</c>).
    /// </summary>
    internal static bool IsGeneratedVersionHistoryIndexName(string indexName, string vhColumnName) =>
        IsGeneratedVersionHistoryColumnName(vhColumnName)
        && indexName.Length == 64
        && indexName.AsSpan(0, 31).Equals(vhColumnName.AsSpan(0, 31), StringComparison.Ordinal)
        && indexName[31] == '_'
        && IsHex32(indexName.AsSpan(32, 32));

    /// <summary>
    /// Generated hidden index name for a complex column: <c>{ColumnName}_{32-HEX}</c> truncated to 64 characters
    /// (<c>evidence/r-q2-ado-misc/create-cx</c>: e.g. <c>Tags_B55F6569CB0546C6A58DBE66FCB74779</c>).
    /// </summary>
    internal static bool IsGeneratedComplexColumnIndexName(string indexName, string columnName)
    {
        if (columnName.Length == 0 || indexName.Length <= columnName.Length + 1 || indexName.Length > 64)
        {
            return false;
        }
        if (!indexName.StartsWith(columnName, StringComparison.OrdinalIgnoreCase) || indexName[columnName.Length] != '_')
        {
            return false;
        }
        int hexStart = columnName.Length + 1;
        int hexLen = indexName.Length - hexStart;
        int expectedHexLen = Math.Min(32, 64 - hexStart);
        if (hexLen != expectedHexLen || hexLen == 0)
        {
            return false;
        }
        for (int i = hexStart; i < indexName.Length; i++)
        {
            if (!Uri.IsHexDigit(indexName[i]))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Generated hidden flat backing table name for a complex column: <c>f_{32-HEX}_{ColumnName}</c> truncated to 64
    /// characters (<c>evidence/r-q2-ado-misc/create-cx</c>: e.g. <c>f_01FC41F822EC46FBB2AA258B0BE6F2F9_Tags</c>).
    /// </summary>
    internal static bool IsGeneratedComplexFlatTableName(string tableName, string columnName)
    {
        const int PrefixLen = 35; // "f_" (2) + 32 hex + "_" (1)
        if (columnName.Length == 0 || tableName.Length <= PrefixLen || tableName.Length > 64)
        {
            return false;
        }
        if (!tableName.StartsWith("f_", StringComparison.Ordinal) || tableName[34] != '_')
        {
            return false;
        }
        for (int i = 2; i < 34; i++)
        {
            if (!Uri.IsHexDigit(tableName[i]))
            {
                return false;
            }
        }
        int expectedLen = Math.Min(64, PrefixLen + columnName.Length);
        if (tableName.Length != expectedLen)
        {
            return false;
        }
        return columnName.AsSpan(0, expectedLen - PrefixLen).Equals(tableName.AsSpan(PrefixLen), StringComparison.OrdinalIgnoreCase);
    }

    private sealed record ComplexColumnEntry(
        string Key,
        string CanonicalFlatName,
        string Signature,
        InspectedTable? VhTypeTable = null);

    private sealed record ComplexTableBinding(
        InspectedTable ParentTable,
        string ColumnName,
        int ParentColumnIndex,
        InspectedTable FlatTable,
        int FlatIdColIndex,
        int FlatFkColIndex,
        int[] FlatPayloadColIndices,
        int AttachmentFileDataColIndex = -1,
        int VersionHistoryModifiedColIndex = -1);

    private sealed class ComplexCatalogMap
    {
        public Dictionary<int, string> CanonicalFlatNamesById { get; } = [];
        public Dictionary<int, string> CanonicalVhTypeNamesById { get; } = [];
        public Dictionary<string, string> CanonicalFlatNamesByRawName { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, ComplexColumnEntry> EntriesByKey { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<int, List<ComplexTableBinding>> BindingsByParentId { get; } = [];
        public Dictionary<int, ComplexTableBinding> BindingsByFlatId { get; } = [];
        public List<(string ErrorCode, string Path, string Message)> MalformedEntries { get; } = [];

        public string CanonicalTableName(InspectedTable table) =>
            CanonicalFlatNamesById.TryGetValue(table.Entry.Id, out string? canonical) ? canonical : table.Entry.Name;

        public bool IsCanonicalFlatTable(int tableId) => CanonicalFlatNamesById.ContainsKey(tableId);

        public string CanonicalizeFlatName(string tableName) =>
            CanonicalFlatNamesByRawName.TryGetValue(tableName, out string? canonical) ? canonical : tableName;

        public string CanonicalizeFlatNameInText(string text)
        {
            if (string.IsNullOrEmpty(text) || CanonicalFlatNamesByRawName.Count == 0)
            {
                return text;
            }
            if (CanonicalFlatNamesByRawName.TryGetValue(text, out string? exact))
            {
                return exact;
            }
            string result = text;
            foreach (KeyValuePair<string, string> kv in CanonicalFlatNamesByRawName.OrderByDescending(p => p.Key.Length))
            {
                if (result.Contains(kv.Key, StringComparison.OrdinalIgnoreCase))
                {
                    result = result.Replace(kv.Key, kv.Value, StringComparison.OrdinalIgnoreCase);
                }
            }
            return result;
        }
    }

    private static bool TryFindFlatKeyColumns(
        TableDefinition flatDef,
        out int idColIndex,
        out int fkColIndex,
        out int[] payloadColIndices)
    {
        idColIndex = -1;
        fkColIndex = -1;
        int idCount = 0;
        int fkCount = 0;
        for (int i = 0; i < flatDef.Columns.Count; i++)
        {
            ColumnDescriptor col = flatDef.Columns[i];
            if (col.TypeCode == NativeTypes.Long)
            {
                bool isId = (col.ExtendedFlags & 0x08) != 0 && (col.ExtendedFlags & 0x04) == 0;
                bool isFk = (col.ExtendedFlags & 0x04) != 0 && (col.ExtendedFlags & 0x08) == 0;
                if (isId)
                {
                    idColIndex = i;
                    idCount++;
                }
                else if (isFk)
                {
                    fkColIndex = i;
                    fkCount++;
                }
            }
        }
        if (idCount != 1 || fkCount != 1)
        {
            idColIndex = -1;
            fkColIndex = -1;
            payloadColIndices = [];
            return false;
        }
        var payload = new List<int>(flatDef.Columns.Count - 2);
        for (int i = 0; i < flatDef.Columns.Count; i++)
        {
            if (i != idColIndex && i != fkColIndex)
            {
                payload.Add(i);
            }
        }
        payloadColIndices = [.. payload];
        return payloadColIndices.Length > 0;
    }

    private static ComplexCatalogMap ExtractComplexCatalogMap(NativeImageReport report)
    {
        var map = new ComplexCatalogMap();
        InspectedTable? cc = null;
        int attachmentTypeObjectId = -1;
        var systemTablesById = new Dictionary<int, InspectedTable>(report.SystemTables.Count);
        for (int i = 0; i < report.SystemTables.Count; i++)
        {
            InspectedTable sysTable = report.SystemTables[i];
            systemTablesById.TryAdd(sysTable.Entry.Id, sysTable);
            string sysName = sysTable.Entry.Name;
            if (string.Equals(sysName, "MSysComplexColumns", StringComparison.OrdinalIgnoreCase))
            {
                cc = sysTable;
            }
            else if (string.Equals(sysName, "MSysComplexType_Attachment", StringComparison.OrdinalIgnoreCase))
            {
                attachmentTypeObjectId = sysTable.Entry.Id;
            }
        }
        if (cc is null)
        {
            return map;
        }

        int conceptualIdx = FindColumnValueIndex(cc.Definition, "ConceptualTableID");
        int flatIdx = FindColumnValueIndex(cc.Definition, "FlatTableID");
        int colNameIdx = FindColumnValueIndex(cc.Definition, "ColumnName");
        int complexIdIdx = FindColumnValueIndex(cc.Definition, "ComplexID");
        int complexTypeIdx = FindColumnValueIndex(cc.Definition, "ComplexTypeObjectID");
        if (conceptualIdx < 0 || flatIdx < 0 || colNameIdx < 0 || complexIdIdx < 0 || complexTypeIdx < 0)
        {
            map.MalformedEntries.Add(("SchemaComplexColumnsMalformed", "MSysComplexColumns", "MSysComplexColumns is missing expected schema columns."));
            return map;
        }

        var userTablesById = new Dictionary<int, InspectedTable>();
        foreach (InspectedTable ut in report.UserTables)
        {
            userTablesById[ut.Entry.Id] = ut;
        }

        foreach (InspectedRow row in cc.Rows)
        {
            NativeValue vConc = row.Values[conceptualIdx];
            NativeValue vFlat = row.Values[flatIdx];
            NativeValue vCol = row.Values[colNameIdx];
            NativeValue vCid = row.Values[complexIdIdx];
            NativeValue vType = row.Values[complexTypeIdx];
            if (vConc.Kind != NativeKind.Long || vFlat.Kind != NativeKind.Long || vCol.Kind != NativeKind.Text || string.IsNullOrEmpty(vCol.Text)
                || vCid.Kind != NativeKind.Long || vType.Kind != NativeKind.Long)
            {
                map.MalformedEntries.Add((
                    "SchemaComplexColumnsMalformed",
                    "MSysComplexColumns",
                    $"MSysComplexColumns contains a row with unexpected value types (conc={vConc.Kind}, flat={vFlat.Kind}, col={vCol.Kind}, cid={vCid.Kind}, type={vType.Kind})."));
                continue;
            }

            int conceptualId = (int)vConc.Integer;
            int flatId = (int)vFlat.Integer;
            string colName = vCol.Text;
            long complexId = vCid.Integer;
            long complexTypeId = vType.Integer;

            if (!userTablesById.TryGetValue(conceptualId, out InspectedTable? parentTable)
                || !userTablesById.TryGetValue(flatId, out InspectedTable? flatTable))
            {
                map.MalformedEntries.Add(("SchemaComplexColumnsDangling", "MSysComplexColumns", $"MSysComplexColumns entry for '{colName}' (conceptual={conceptualId}, flat={flatId}) does not resolve to user tables."));
                continue;
            }

            ColumnDescriptor? complexCol = null;
            int complexColIndex = -1;
            for (int cIdx = 0; cIdx < parentTable.Definition.Columns.Count; cIdx++)
            {
                ColumnDescriptor cd = parentTable.Definition.Columns[cIdx];
                if (string.Equals(cd.Name, colName, StringComparison.OrdinalIgnoreCase) && cd.TypeCode == NativeTypes.Complex)
                {
                    complexCol = cd;
                    complexColIndex = cIdx;
                    break;
                }
            }
            if (complexCol is null)
            {
                map.MalformedEntries.Add((
                    "SchemaComplexColumnsMissingColumn",
                    $"MSysComplexColumns[{parentTable.Entry.Name}.{colName}]",
                    $"Conceptual table '{parentTable.Entry.Name}' has no Complex column '{colName}' for MSysComplexColumns entry."));
                continue;
            }
            if ((long)complexCol.TypeInfo != complexId)
            {
                map.MalformedEntries.Add((
                    "SchemaComplexColumnsIdMismatch",
                    $"MSysComplexColumns[{parentTable.Entry.Name}.{colName}]",
                    $"Complex column '{parentTable.Entry.Name}.{colName}' has TypeInfo={complexCol.TypeInfo}, expected MSysComplexColumns ComplexID={complexId}."));
                continue;
            }
            if (!IsGeneratedComplexFlatTableName(flatTable.Entry.Name, colName))
            {
                map.MalformedEntries.Add((
                    "SchemaComplexColumnsBadFlatName",
                    $"MSysComplexColumns[{parentTable.Entry.Name}.{colName}]",
                    $"Flat table '{flatTable.Entry.Name}' does not match expected generated f_<32hex>_{colName} name."));
                continue;
            }

            bool isVersionHistory = IsGeneratedVersionHistoryColumnName(colName) && (complexCol.ExtendedFlags & 0x20) != 0;
            string typeObjSig = complexTypeId.ToString(CultureInfo.InvariantCulture);
            InspectedTable? vhTypeTable = null;
            string? vhTypeModifiedColName = null;
            int vhFlatModifiedColIndex = -1;

            if (isVersionHistory)
            {
                if (!systemTablesById.TryGetValue((int)complexTypeId, out vhTypeTable)
                    || !IsGeneratedVersionHistoryTypeTableName(vhTypeTable.Entry.Name)
                    || (vhTypeTable.Entry.Flags & unchecked((int)0x80000000)) == 0)
                {
                    map.MalformedEntries.Add((
                        "SchemaComplexColumnsBadTypeObject",
                        $"MSysComplexColumns[{parentTable.Entry.Name}.{colName}]",
                        $"VersionHistory entry '{parentTable.Entry.Name}.{colName}' ComplexTypeObjectID={complexTypeId} does not resolve to a valid MSysComplexTypeVH_<32hex> system table."));
                    continue;
                }
                if (!TryBuildVersionHistoryTypeSignature(vhTypeTable, out string vhTypeSchemaSig, out vhTypeModifiedColName, out string? vhTypeError))
                {
                    map.MalformedEntries.Add((
                        "SchemaComplexColumnsBadTypeObject",
                        $"MSysComplexColumns[{parentTable.Entry.Name}.{colName}]",
                        $"VersionHistory type table '{vhTypeTable.Entry.Name}' is malformed: {vhTypeError}"));
                    continue;
                }

                typeObjSig = $"MSysComplexTypeVH({vhTypeSchemaSig})";

                string canonicalVhType = $"(complex-vh-type:{parentTable.Entry.Name})";
                if (!map.CanonicalVhTypeNamesById.TryAdd(vhTypeTable.Entry.Id, canonicalVhType))
                {
                    map.MalformedEntries.Add((
                        "SchemaComplexColumnsDuplicate",
                        $"MSysComplexColumns[{parentTable.Entry.Name}.{colName}]",
                        $"Duplicate MSysComplexColumns VersionHistory type table id {vhTypeTable.Entry.Id}."));
                    continue;
                }
            }

            string canonicalFlat = $"(complex-flat:{parentTable.Entry.Name}.{colName})";
            string key = $"{parentTable.Entry.Name}.{colName}";
            string sig = string.Create(
                CultureInfo.InvariantCulture,
                $"parent={parentTable.Entry.Name};col={colName};complexId={complexId};typeObjId={typeObjSig};flat={canonicalFlat}");
            if (!map.CanonicalFlatNamesById.TryAdd(flatId, canonicalFlat))
            {
                map.MalformedEntries.Add(("SchemaComplexColumnsDuplicate", $"MSysComplexColumns[{key}]", $"Duplicate MSysComplexColumns flat table id {flatId}."));
                continue;
            }
            map.CanonicalFlatNamesByRawName.TryAdd(flatTable.Entry.Name, canonicalFlat);
            if (!map.EntriesByKey.TryAdd(key, new ComplexColumnEntry(key, canonicalFlat, sig, vhTypeTable)))
            {
                map.MalformedEntries.Add(("SchemaComplexColumnsDuplicate", $"MSysComplexColumns[{key}]", $"Duplicate MSysComplexColumns entry '{key}'."));
                continue;
            }
            if (isVersionHistory && vhTypeModifiedColName is not null)
            {
                int modCount = 0;
                for (int fi = 0; fi < flatTable.Definition.Columns.Count; fi++)
                {
                    ColumnDescriptor fc = flatTable.Definition.Columns[fi];
                    if (string.Equals(fc.Name, vhTypeModifiedColName, StringComparison.Ordinal)
                        && fc.TypeCode == NativeTypes.DateTime
                        && (fc.ExtendedFlags & 0x0C) == 0)
                    {
                        vhFlatModifiedColIndex = fi;
                        modCount++;
                    }
                }
                if (modCount != 1)
                {
                    vhFlatModifiedColIndex = -1;
                }
            }
            if (TryFindFlatKeyColumns(flatTable.Definition, out int flatIdCol, out int flatFkCol, out int[] flatPayloadCols))
            {
                int attachmentFileDataCol = -1;
                if (attachmentTypeObjectId > 0 && complexTypeId == attachmentTypeObjectId)
                {
                    int fdIdx = FindColumnValueIndex(flatTable.Definition, "FileData");
                    if (fdIdx >= 0
                        && flatTable.Definition.Columns[fdIdx].TypeCode == NativeTypes.Ole
                        && flatPayloadCols.Contains(fdIdx))
                    {
                        attachmentFileDataCol = fdIdx;
                    }
                }
                int vhModifiedCol = isVersionHistory && vhFlatModifiedColIndex >= 0 && flatPayloadCols.Contains(vhFlatModifiedColIndex)
                    ? vhFlatModifiedColIndex
                    : -1;
                var binding = new ComplexTableBinding(
                    parentTable,
                    colName,
                    complexColIndex,
                    flatTable,
                    flatIdCol,
                    flatFkCol,
                    flatPayloadCols,
                    attachmentFileDataCol,
                    vhModifiedCol);
                map.BindingsByFlatId[flatId] = binding;
                if (!map.BindingsByParentId.TryGetValue(conceptualId, out List<ComplexTableBinding>? parentList))
                {
                    map.BindingsByParentId[conceptualId] = parentList = [];
                }
                parentList.Add(binding);
            }
        }
        return map;
    }

    private static bool TryBuildVersionHistoryTypeSignature(
        InspectedTable vhTypeTable,
        out string signature,
        out string? modifiedColName,
        out string? error)
    {
        signature = string.Empty;
        modifiedColName = null;
        error = null;
        TableDefinition def = vhTypeTable.Definition;
        int modCount = 0;
        var colSigs = new List<string>(def.Columns.Count);
        for (int i = 0; i < def.Columns.Count; i++)
        {
            ColumnDescriptor col = def.Columns[i];
            if (IsGeneratedVersionHistoryModifiedColumnName(col.Name) && col.TypeCode == NativeTypes.DateTime)
            {
                modCount++;
                modifiedColName = col.Name;
            }
            // Keep exact column names (ACE 16 emits the constant Modified_F9B5E312-4155-4c59-9AAE-391C1B295827).
            colSigs.Add(ColumnSignature(col));
        }
        if (modCount != 1)
        {
            error = $"expected exactly 1 Modified_<GUID> DateTime column, found {modCount}.";
            return false;
        }
        string indexSig = string.Join(
            "|",
            def.LogicalIndexes
                .OrderBy(static ix => ix.Name, StringComparer.OrdinalIgnoreCase)
                .Select(static ix => string.Create(CultureInfo.InvariantCulture, $"{ix.Name}:type={ix.IndexType}")));
        signature = string.Create(
            CultureInfo.InvariantCulture,
            $"flags=0x{unchecked((uint)vhTypeTable.Entry.Flags):X8};tableType={def.TableType};rows={vhTypeTable.Rows.Count};cols=[{string.Join("|", colSigs)}];indexes=[{indexSig}]");
        return true;
    }

    private static int FindColumnValueIndex(TableDefinition def, string name)
    {
        for (int i = 0; i < def.Columns.Count; i++)
        {
            if (string.Equals(def.Columns[i].Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }
        return -1;
    }

    private static void CompareComplexColumns(
        ComplexCatalogMap oracle,
        ComplexCatalogMap candidate,
        Action<StructuralFinding> addFinding)
    {
        foreach ((string code, string path, string msg) in oracle.MalformedEntries)
        {
            addFinding(new StructuralFinding(StructuralView.CatalogAndSchema, code, $"oracle.{path}", msg));
        }
        foreach ((string code, string path, string msg) in candidate.MalformedEntries)
        {
            addFinding(new StructuralFinding(StructuralView.CatalogAndSchema, code, path, msg));
        }
        foreach (string key in oracle.EntriesByKey.Keys.Union(candidate.EntriesByKey.Keys, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
        {
            bool hasO = oracle.EntriesByKey.TryGetValue(key, out ComplexColumnEntry? oe);
            bool hasC = candidate.EntriesByKey.TryGetValue(key, out ComplexColumnEntry? ce);
            if (!hasO)
            {
                addFinding(new StructuralFinding(
                    StructuralView.CatalogAndSchema,
                    "SchemaExtraComplexColumn",
                    $"MSysComplexColumns[{ce!.Key}]",
                    $"Candidate has extra MSysComplexColumns binding '{ce.Key}'.",
                    Expected: "(absent)",
                    Actual: ce.Signature));
                continue;
            }
            if (!hasC)
            {
                addFinding(new StructuralFinding(
                    StructuralView.CatalogAndSchema,
                    "SchemaMissingComplexColumn",
                    $"MSysComplexColumns[{oe!.Key}]",
                    $"Candidate is missing MSysComplexColumns binding '{oe.Key}'.",
                    Expected: oe.Signature,
                    Actual: "(absent)"));
                continue;
            }
            if (!string.Equals(oe!.Signature, ce!.Signature, StringComparison.Ordinal))
            {
                addFinding(new StructuralFinding(
                    StructuralView.CatalogAndSchema,
                    "SchemaComplexColumnMismatch",
                    $"MSysComplexColumns[{oe.Key}]",
                    $"MSysComplexColumns binding '{oe.Key}' differs.",
                    Expected: oe.Signature,
                    Actual: ce.Signature));
            }
            if (oe.VhTypeTable is not null || ce.VhTypeTable is not null)
            {
                ComparePropertyBlobs(
                    $"MSysComplexColumns[{oe.Key}].MSysComplexTypeVH.Properties",
                    oe.VhTypeTable?.Properties,
                    ce.VhTypeTable?.Properties,
                    addFinding);
            }
        }
    }

    internal static bool IsGeneratedUnnamedPrimaryKeyName(string name)
    {
        if (name.Length != 24 || !name.StartsWith("Index_", StringComparison.Ordinal) || name[14] != '_' || name[19] != '_')
        {
            return false;
        }
        for (int i = 6; i < 24; i++)
        {
            if (i == 14 || i == 19)
            {
                continue;
            }
            if (!Uri.IsHexDigit(name[i]))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Generated unnamed FOREIGN KEY logical index / <c>MSysRelationships</c> name:
    /// <c>Rel_&lt;8HEX&gt;_&lt;4HEX&gt;_&lt;4HEX&gt;</c>
    /// (<c>evidence/r-q86-ready-gate/ddl-fk-unique-no-pk-empty-multidrop-accdb</c> <c>fe54e1aabd.a1</c> <c>FkAnon</c>).
    /// </summary>
    internal static bool IsGeneratedUnnamedForeignKeyName(string name)
    {
        if (name.Length != 22 || !name.StartsWith("Rel_", StringComparison.Ordinal) || name[12] != '_' || name[17] != '_')
        {
            return false;
        }
        for (int i = 4; i < 22; i++)
        {
            if (i == 12 || i == 17)
            {
                continue;
            }
            if (!Uri.IsHexDigit(name[i]))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Generated unnamed table-level CHECK constraint name:
    /// <c>Check_&lt;8HEX&gt;_&lt;4HEX&gt;_&lt;4HEX&gt;</c> (uppercase hex;
    /// <c>evidence/r-q106-ready-gate/ddl-check-constraints-and-syntax-accdb-mdb</c> <c>09167f3967.a1</c> <c>C2U</c>).
    /// </summary>
    internal static bool IsGeneratedUnnamedCheckConstraintName(string name)
    {
        if (name.Length != 24 || !name.StartsWith("Check_", StringComparison.Ordinal) || name[14] != '_' || name[19] != '_')
        {
            return false;
        }
        for (int i = 6; i < 24; i++)
        {
            if (i == 14 || i == 19)
            {
                continue;
            }
            char c = name[i];
            if (!((c >= '0' && c <= '9') || (c >= 'A' && c <= 'F')))
            {
                return false;
            }
        }
        return true;
    }

    private static string CanonicalRelationshipName(Relationship r, ComplexCatalogMap complex)
    {
        if (IsGeneratedUnnamedForeignKeyName(r.Name))
        {
            string cols = string.Join(",", r.Columns.Select(c => $"{c.Ordinal}:{c.Referenced}<-{c.Foreign}"));
            return $"(unnamed-relation:{complex.CanonicalizeFlatName(r.Table)}<-{complex.CanonicalizeFlatName(r.ForeignTable)}:[{cols}])";
        }
        return complex.CanonicalizeFlatNameInText(r.Name);
    }

    private sealed class MvfHelperQueryMap
    {
        public Dictionary<int, string> CanonicalNamesById { get; } = [];
        public Dictionary<string, string> CanonicalNamesByRawName { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<int, string> ParentPrefixById { get; } = [];
        public Dictionary<int, List<(string Raw, string Canonical)>> TokenReplacementsById { get; } = [];

        public bool IsCanonicalHelper(int queryId) => CanonicalNamesById.ContainsKey(queryId);

        public string CanonicalQueryName(SavedQuery query) =>
            CanonicalNamesById.TryGetValue(query.Entry.Id, out string? canonical) ? canonical : query.Name;

        public string? CanonicalizeHelperName(string? name) =>
            name is not null && CanonicalNamesByRawName.TryGetValue(name, out string? canonical) ? canonical : name;

        public string? CanonicalizeHelperText(int queryId, string? text, ComplexCatalogMap complex)
        {
            if (text is null)
            {
                return null;
            }
            string result = complex.CanonicalizeFlatNameInText(text);
            if (TokenReplacementsById.TryGetValue(queryId, out List<(string Raw, string Canonical)>? tokens))
            {
                foreach ((string raw, string canonical) in tokens)
                {
                    if (result.Contains(raw, StringComparison.OrdinalIgnoreCase))
                    {
                        result = result.Replace(raw, canonical, StringComparison.OrdinalIgnoreCase);
                    }
                }
            }
            return result;
        }
    }

    private static bool TrySplitUpperGuidSuffix(string name, out string prefix)
    {
        prefix = "";
        if (name.Length < 34 || name[^33] != '_')
        {
            return false;
        }
        ReadOnlySpan<char> hex = name.AsSpan(name.Length - 32);
        for (int i = 0; i < hex.Length; i++)
        {
            char c = hex[i];
            if (c is not ((>= '0' and <= '9') or (>= 'A' and <= 'F')))
            {
                return false;
            }
        }
        prefix = name[..^33];
        return prefix.Length > 0;
    }

    private static MvfHelperQueryMap ExtractMvfHelperQueryMap(NativeImageReport report, ComplexCatalogMap complex)
    {
        var map = new MvfHelperQueryMap();
        var byName = new Dictionary<string, SavedQuery>(report.Queries.Count, StringComparer.OrdinalIgnoreCase);
        foreach (SavedQuery q in report.Queries)
        {
            byName.TryAdd(q.Name, q);
        }

        foreach (SavedQuery q in report.Queries)
        {
            if (q.Entry.Flags != QueryCatalog.InternalMvfHelperFlags
                || !TrySplitUpperGuidSuffix(q.Name, out string parentPrefix))
            {
                continue;
            }
            // Verify mutual 0x0D (helper -> parent) and 0x0C (parent -> helper) links recorded in
            // evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb (be9be34e8c.a1).
            bool hasParentLink = q.Role(QueryAttributes.MvfParentLink)
                .Any(r => r.Flag == 1 && string.Equals(r.Name1, parentPrefix, StringComparison.OrdinalIgnoreCase));
            if (!hasParentLink
                || !byName.TryGetValue(parentPrefix, out SavedQuery? parent)
                || parent.Entry.Flags == QueryCatalog.InternalMvfHelperFlags)
            {
                continue;
            }
            bool parentLinksBack = parent.Role(QueryAttributes.MvfHelperLink)
                .Any(r => r.Flag == 1 && string.Equals(r.Name1, q.Name, StringComparison.OrdinalIgnoreCase));
            if (!parentLinksBack)
            {
                continue;
            }

            string canonicalName = $"{parentPrefix}_<mvf-helper>";
            map.CanonicalNamesById[q.Entry.Id] = canonicalName;
            map.CanonicalNamesByRawName[q.Name] = canonicalName;
            map.ParentPrefixById[q.Entry.Id] = parentPrefix;

            var tokens = new List<(string Raw, string Canonical)>();
            var seenTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void AddToken(string raw, string canonical)
            {
                if (seenTokens.Add(raw))
                {
                    tokens.Add((raw, canonical));
                }
            }

            foreach (QueryRow s in q.Role(QueryAttributes.Source))
            {
                if (s.Name2 is { } alias && TrySplitUpperGuidSuffix(alias, out string aliasPrefix))
                {
                    if (s.Name1 is null && string.Equals(aliasPrefix, "QESubquery", StringComparison.Ordinal))
                    {
                        AddToken(alias, "QESubquery_<guid>");
                    }
                    else if (s.Name1 is not null && complex.CanonicalFlatNamesByRawName.ContainsKey(s.Name1))
                    {
                        AddToken(alias, $"{aliasPrefix}_<guid>");
                    }
                }
                if (s.Name1 is null && s.Expression is { } expr)
                {
                    foreach (Match m in MvfSubqueryFlatAliasPattern().Matches(expr))
                    {
                        string flatRaw = m.Groups["flat"].Value;
                        string flatAlias = m.Groups["alias"].Value;
                        if (complex.CanonicalFlatNamesByRawName.ContainsKey(flatRaw)
                            && TrySplitUpperGuidSuffix(flatAlias, out string colPrefix))
                        {
                            AddToken(flatAlias, $"{colPrefix}_<guid>");
                        }
                    }
                }
            }
            tokens.Sort(static (a, b) => b.Raw.Length.CompareTo(a.Raw.Length));
            map.TokenReplacementsById[q.Entry.Id] = tokens;
        }

        return map;
    }

    [GeneratedRegex(@"\b(?<flat>f_[0-9A-F]{32}_[A-Za-z0-9_]+)\s+AS\s+(?<alias>[A-Za-z0-9_]+_[0-9A-F]{32})\b", RegexOptions.CultureInvariant)]
    private static partial Regex MvfSubqueryFlatAliasPattern();

    private static void CompareQueries(
        IReadOnlyList<SavedQuery> oracle,
        IReadOnlyList<SavedQuery> candidate,
        ComplexCatalogMap oracleComplex,
        ComplexCatalogMap candidateComplex,
        MvfHelperQueryMap oracleHelpers,
        MvfHelperQueryMap candidateHelpers,
        Action<StructuralFinding> addFinding)
    {
        var oByName = ToSafeLookup(oracle, oracleHelpers.CanonicalQueryName, StringComparer.OrdinalIgnoreCase,
            dup => addFinding(new StructuralFinding(StructuralView.CatalogAndSchema, "SchemaDuplicateQueryDef", $"oracle.query[{dup.Name}]", $"Oracle contains duplicate QueryDef '{dup.Name}'.")));
        var cByName = ToSafeLookup(candidate, candidateHelpers.CanonicalQueryName, StringComparer.OrdinalIgnoreCase,
            dup => addFinding(new StructuralFinding(StructuralView.CatalogAndSchema, "SchemaDuplicateQueryDef", $"query[{dup.Name}]", $"Candidate contains duplicate QueryDef '{dup.Name}'.")));

        foreach (string name in oByName.Keys.Union(cByName.Keys, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
        {
            bool hasO = oByName.TryGetValue(name, out SavedQuery? oq);
            bool hasC = cByName.TryGetValue(name, out SavedQuery? cq);
            if (!hasO)
            {
                addFinding(new StructuralFinding(
                    StructuralView.CatalogAndSchema,
                    "SchemaExtraQueryDef",
                    $"query[{cq!.Name}]",
                    $"Candidate contains extra QueryDef '{cq.Name}'.",
                    Expected: "(absent)",
                    Actual: cq.Name));
                continue;
            }
            if (!hasC)
            {
                addFinding(new StructuralFinding(
                    StructuralView.CatalogAndSchema,
                    "SchemaMissingQueryDef",
                    $"query[{oq!.Name}]",
                    $"Candidate is missing QueryDef '{oq.Name}'.",
                    Expected: oq.Name,
                    Actual: "(absent)"));
                continue;
            }

            bool isCanonicalHelper = oracleHelpers.IsCanonicalHelper(oq!.Entry.Id) && candidateHelpers.IsCanonicalHelper(cq!.Entry.Id);
            string qPath = $"query[{oq.Name}]";
            bool nameMatches = isCanonicalHelper
                ? string.Equals(oracleHelpers.ParentPrefixById[oq.Entry.Id], candidateHelpers.ParentPrefixById[cq!.Entry.Id], StringComparison.Ordinal)
                : string.Equals(oq.Name, cq!.Name, StringComparison.Ordinal);
            if (!nameMatches)
            {
                addFinding(new StructuralFinding(
                    StructuralView.CatalogAndSchema,
                    "SchemaQueryNameMismatch",
                    qPath,
                    $"QueryDef name casing differs: expected '{oq.Name}', actual '{cq.Name}'.",
                    Expected: oq.Name,
                    Actual: cq.Name));
            }
            if (oq.FlagClass != cq.FlagClass)
            {
                addFinding(new StructuralFinding(
                    StructuralView.CatalogAndSchema,
                    "SchemaQueryFamilyMismatch",
                    $"{qPath}.Family",
                    $"QueryDef '{oq.Name}' family differs.",
                    Expected: $"0x{oq.FlagClass:X2}",
                    Actual: $"0x{cq.FlagClass:X2}"));
            }

            if (oq.Entry.Flags != cq.Entry.Flags)
            {
                addFinding(new StructuralFinding(
                    StructuralView.CatalogAndSchema,
                    "SchemaQueryFlagsMismatch",
                    $"{qPath}.Flags",
                    $"QueryDef '{oq.Name}' MSysObjects.Flags differs.",
                    Expected: $"0x{unchecked((uint)oq.Entry.Flags):X8}",
                    Actual: $"0x{unchecked((uint)cq.Entry.Flags):X8}"));
            }

            string expRows = QueryRowsSignature(oq.Rows, oq.Entry.Id, oracleComplex, oracleHelpers);
            string actRows = QueryRowsSignature(cq.Rows, cq.Entry.Id, candidateComplex, candidateHelpers);
            if (expRows != actRows)
            {
                addFinding(new StructuralFinding(
                    StructuralView.CatalogAndSchema,
                    "SchemaQueryRowsMismatch",
                    $"{qPath}.Rows",
                    $"QueryDef '{oq.Name}' MSysQueries definition rows differ.",
                    Expected: expRows,
                    Actual: actRows));
            }

            PropertyBlob? oBlob = oq.Entry.Properties is { Length: > 0 } ob ? PropertyBlob.Read(ob, out _) : null;
            PropertyBlob? cBlob = cq.Entry.Properties is { Length: > 0 } cb ? PropertyBlob.Read(cb, out _) : null;
            ComparePropertyBlobs($"{qPath}.Properties", oBlob, cBlob, addFinding);
        }
    }

    internal static string QueryRowsSignature(IReadOnlyList<QueryRow> rows) =>
        QueryRowsSignature(rows, queryId: 0, complex: null, helpers: null);

    private static string QueryRowsSignature(
        IReadOnlyList<QueryRow> rows,
        int queryId,
        ComplexCatalogMap? complex,
        MvfHelperQueryMap? helpers)
    {
        bool isHelper = helpers is not null && complex is not null && helpers.IsCanonicalHelper(queryId);
        return string.Join(" | ", rows
            .Select((r, idx) => (Row: r, Index: idx))
            .OrderBy(x => QueryAttributeRank(x.Row.Attribute))
            .ThenBy(x => x.Index)
            .Select(x =>
            {
                QueryRow r = x.Row;
                // r-ado-1b/create-main & create-mdb: ACE stores volatile runtime LvExtra values on QSet Where (attr=0x08) rows.
                string lv = r.Attribute == 0x08
                    ? "-"
                    : r.LvExtra?.ToString(CultureInfo.InvariantCulture) ?? "-";
                string? expr = isHelper ? helpers!.CanonicalizeHelperText(queryId, r.Expression, complex!) : r.Expression;
                string? n1 = r.Attribute == QueryAttributes.MvfHelperLink && helpers is not null
                    ? helpers.CanonicalizeHelperName(r.Name1)
                    : isHelper ? helpers!.CanonicalizeHelperText(queryId, r.Name1, complex!) : r.Name1;
                string? n2 = isHelper ? helpers!.CanonicalizeHelperText(queryId, r.Name2, complex!) : r.Name2;
                return string.Create(
                    CultureInfo.InvariantCulture,
                    $"attr=0x{r.Attribute:X2};flag={r.Flag?.ToString(CultureInfo.InvariantCulture) ?? "-"};lv={lv};expr={expr ?? "-"};n1={n1 ?? "-"};n2={n2 ?? "-"};ord={(r.Order is null ? "-" : Convert.ToHexStringLower(r.Order))}");
            }));
    }

    private static int QueryAttributeRank(byte attribute) =>
        attribute == 0x00 ? 0 : attribute == 0xFF ? 1 : 2 + attribute;

    private static void CompareRelationships(
        IReadOnlyList<Relationship> oracle,
        IReadOnlyList<Relationship> candidate,
        ComplexCatalogMap oracleComplex,
        ComplexCatalogMap candidateComplex,
        Action<StructuralFinding> addFinding)
    {
        var oByName = ToSafeLookup(oracle, r => CanonicalRelationshipName(r, oracleComplex), StringComparer.OrdinalIgnoreCase,
            dup => addFinding(new StructuralFinding(StructuralView.CatalogAndSchema, "SchemaDuplicateRelation", $"oracle.relation[{dup.Name}]", $"Oracle contains duplicate relationship '{dup.Name}'.")));
        var cByName = ToSafeLookup(candidate, r => CanonicalRelationshipName(r, candidateComplex), StringComparer.OrdinalIgnoreCase,
            dup => addFinding(new StructuralFinding(StructuralView.CatalogAndSchema, "SchemaDuplicateRelation", $"relation[{dup.Name}]", $"Candidate contains duplicate relationship '{dup.Name}'.")));

        foreach (string name in oByName.Keys.Union(cByName.Keys, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
        {
            bool hasO = oByName.TryGetValue(name, out Relationship? orRel);
            bool hasC = cByName.TryGetValue(name, out Relationship? crRel);
            if (!hasO)
            {
                addFinding(new StructuralFinding(
                    StructuralView.CatalogAndSchema,
                    "SchemaExtraRelation",
                    $"relation[{crRel!.Name}]",
                    $"Candidate contains extra relationship '{crRel.Name}'.",
                    Expected: "(absent)",
                    Actual: crRel.Name));
                continue;
            }
            if (!hasC)
            {
                addFinding(new StructuralFinding(
                    StructuralView.CatalogAndSchema,
                    "SchemaMissingRelation",
                    $"relation[{orRel!.Name}]",
                    $"Candidate is missing relationship '{orRel.Name}'.",
                    Expected: orRel.Name,
                    Actual: "(absent)"));
                continue;
            }

            string expSig = RelationSignature(orRel!, oracleComplex);
            string actSig = RelationSignature(crRel!, candidateComplex);
            if (expSig != actSig)
            {
                addFinding(new StructuralFinding(
                    StructuralView.CatalogAndSchema,
                    "SchemaRelationMismatch",
                    $"relation[{orRel!.Name}]",
                    $"Relationship '{orRel.Name}' differs.",
                    Expected: expSig,
                    Actual: actSig));
            }
        }
    }

    private static void CompareLinkedTables(
        IReadOnlyList<InspectedLinkedTable> oracle,
        IReadOnlyList<InspectedLinkedTable> candidate,
        string? oracleAttemptDirectory,
        string? candidateAttemptDirectory,
        Action<StructuralFinding> addFinding)
    {
        var oByName = ToSafeLookup(oracle, t => t.Entry.Name, StringComparer.OrdinalIgnoreCase,
            dup => addFinding(new StructuralFinding(StructuralView.CatalogAndSchema, "SchemaDuplicateLinkedTable", $"oracle.linkedTable[{dup.Entry.Name}]", $"Oracle catalog contains duplicate linked table '{dup.Entry.Name}'.")));
        var cByName = ToSafeLookup(candidate, t => t.Entry.Name, StringComparer.OrdinalIgnoreCase,
            dup => addFinding(new StructuralFinding(StructuralView.CatalogAndSchema, "SchemaDuplicateLinkedTable", $"linkedTable[{dup.Entry.Name}]", $"Candidate catalog contains duplicate linked table '{dup.Entry.Name}'.")));

        foreach (string name in oByName.Keys.Union(cByName.Keys, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
        {
            bool hasO = oByName.TryGetValue(name, out InspectedLinkedTable? ol);
            bool hasC = cByName.TryGetValue(name, out InspectedLinkedTable? cl);
            if (!hasO)
            {
                addFinding(new StructuralFinding(
                    StructuralView.CatalogAndSchema,
                    "SchemaExtraLinkedTable",
                    $"linkedTable[{cl!.Entry.Name}]",
                    $"Candidate contains extra linked table '{cl.Entry.Name}'.",
                    Expected: "(absent)",
                    Actual: LinkedTableSignature(cl, candidateAttemptDirectory)));
                continue;
            }
            if (!hasC)
            {
                addFinding(new StructuralFinding(
                    StructuralView.CatalogAndSchema,
                    "SchemaMissingLinkedTable",
                    $"linkedTable[{ol!.Entry.Name}]",
                    $"Candidate is missing linked table '{ol.Entry.Name}'.",
                    Expected: LinkedTableSignature(ol, oracleAttemptDirectory),
                    Actual: "(absent)"));
                continue;
            }

            string linkPath = $"linkedTable[{ol!.Entry.Name}]";
            if (!string.Equals(ol.Entry.Name, cl!.Entry.Name, StringComparison.Ordinal))
            {
                addFinding(new StructuralFinding(
                    StructuralView.CatalogAndSchema,
                    "SchemaLinkedTableNameMismatch",
                    linkPath,
                    $"Linked table name casing differs: expected '{ol.Entry.Name}', actual '{cl.Entry.Name}'.",
                    Expected: ol.Entry.Name,
                    Actual: cl.Entry.Name));
            }

            string expSig = LinkedTableSignature(ol, oracleAttemptDirectory);
            string actSig = LinkedTableSignature(cl, candidateAttemptDirectory);
            if (!string.Equals(expSig, actSig, StringComparison.Ordinal))
            {
                addFinding(new StructuralFinding(
                    StructuralView.CatalogAndSchema,
                    "SchemaLinkedTableMismatch",
                    linkPath,
                    $"Linked table '{ol.Entry.Name}' metadata differs.",
                    Expected: expSig,
                    Actual: actSig));
            }

            ComparePropertyBlobs($"{linkPath}.Properties", ol.Properties, cl.Properties, addFinding);
        }
    }

    private static string LinkedTableSignature(InspectedLinkedTable t, string? attemptDirectory) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"type={t.Entry.Type};flags=0x{unchecked((uint)t.Entry.Flags):X8};connect={NormalizeLinkedPathText(t.Connect, attemptDirectory)};database={NormalizeLinkedPathText(t.Database, attemptDirectory)};foreignName={t.ForeignName ?? "-"}");

    /// <summary>
    /// Normalize attempt-work-dir path prefixes inside linked-table <c>MSysObjects.Database</c> and
    /// <c>MSysObjects.Connect</c> strings (<c>...\attempts\&lt;attemptId&gt;\work\...</c> and
    /// <c>...\attempts\&lt;attemptId&gt;\inputs\...</c> -&gt; <c>&lt;work&gt;</c> / <c>&lt;inputs&gt;</c>) while
    /// preserving the trailing slash style, subpath, filename, and all other connect-string attributes
    /// (II-15 §§4, 14; <c>r-q78-dao-inproc-ready-gate/link-clear-savepwd-pages</c>).
    /// </summary>
    internal static string NormalizeLinkedPathText(string? value, string? attemptDirectory = null)
    {
        if (value is null)
        {
            return "-";
        }
        string result = value;
        if (!string.IsNullOrWhiteSpace(attemptDirectory))
        {
            string trimmed = attemptDirectory.TrimEnd('\\', '/');
            if (trimmed.Length > 0)
            {
                string backslash = trimmed.Replace('/', '\\');
                string forward = trimmed.Replace('\\', '/');
                result = ReplaceAttemptSubdirs(result, backslash);
                if (!string.Equals(forward, backslash, StringComparison.Ordinal))
                {
                    result = ReplaceAttemptSubdirs(result, forward);
                }
            }
        }
        result = AttemptSubdirPattern().Replace(result, static m => $"<{m.Groups["dir"].Value.ToLowerInvariant()}>");
        return result;
    }

    private static string ReplaceAttemptSubdirs(string text, string dirPrefix)
    {
        text = ReplaceBoundedPrefix(text, dirPrefix + "\\work", "<work>");
        text = ReplaceBoundedPrefix(text, dirPrefix + "/work", "<work>");
        text = ReplaceBoundedPrefix(text, dirPrefix + "\\inputs", "<inputs>");
        text = ReplaceBoundedPrefix(text, dirPrefix + "/inputs", "<inputs>");
        text = ReplaceBoundedPrefix(text, dirPrefix + "\\artifacts", "<artifacts>");
        text = ReplaceBoundedPrefix(text, dirPrefix + "/artifacts", "<artifacts>");
        text = ReplaceBoundedPrefix(text, dirPrefix, "<attempt>");
        return text;
    }

    private static string ReplaceBoundedPrefix(string text, string prefix, string replacement)
    {
        int idx = text.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
        {
            return text;
        }
        var sb = new StringBuilder(text.Length);
        int pos = 0;
        while (idx >= 0)
        {
            int end = idx + prefix.Length;
            bool bounded = end == text.Length || text[end] is '\\' or '/' or ';' or '"' or '\'';
            if (bounded)
            {
                sb.Append(text, pos, idx - pos);
                sb.Append(replacement);
                pos = end;
            }
            else
            {
                sb.Append(text, pos, end - pos);
                pos = end;
            }
            idx = text.IndexOf(prefix, pos, StringComparison.OrdinalIgnoreCase);
        }
        sb.Append(text, pos, text.Length - pos);
        return sb.ToString();
    }

    [GeneratedRegex(@"(?:[A-Za-z]:[\\/][^;=\r\n""']*?|(?<=^|[;=""'])/[^;=\r\n""']*?)[\\/]attempts[\\/][^\\/;\r\n""']+[\\/](?<dir>work|inputs|artifacts)(?=[\\/]|$|;|""|')", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AttemptSubdirPattern();

    private static void CompareSecurityDescriptors(
        NativeImageReport oracle,
        NativeImageReport candidate,
        ComplexCatalogMap oracleComplex,
        ComplexCatalogMap candidateComplex,
        MvfHelperQueryMap oracleHelpers,
        MvfHelperQueryMap candidateHelpers,
        Action<StructuralFinding> addFinding,
        List<string> notes)
    {
        SecurityCatalog? oSec = ExtractSecurityCatalog(oracle, oracleComplex, oracleHelpers, "oracle", allowStaleOwnerDelta: true, notes);
        SecurityCatalog? cSec = ExtractSecurityCatalog(candidate, candidateComplex, candidateHelpers, "candidate", allowStaleOwnerDelta: oSec?.HasStaleOwnerDelta ?? false, notes);
        if (oSec is null && cSec is null)
        {
            return;
        }
        if (oSec is null || cSec is null)
        {
            addFinding(new StructuralFinding(
                StructuralView.CatalogAndSchema,
                "SchemaAcesMalformed",
                "MSysACEs",
                $"MSysObjects/MSysACEs security catalog is missing on {(oSec is null ? "oracle" : "candidate")}."));
            return;
        }

        // Compare unmasked MSysObjects.Owner on objects present on both sides (canonicalized by parent/type/name).
        foreach (string key in oSec.ObjectsByKey.Keys.Intersect(cSec.ObjectsByKey.Keys, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
        {
            (string oName, string oOwner) = oSec.ObjectsByKey[key];
            (_, string cOwner) = cSec.ObjectsByKey[key];
            if (!string.Equals(oOwner, cOwner, StringComparison.Ordinal))
            {
                addFinding(new StructuralFinding(
                    StructuralView.CatalogAndSchema,
                    "SchemaObjectOwnerMismatch",
                    $"MSysObjects[{oName}].Owner",
                    $"MSysObjects.Owner differs on '{oName}'.",
                    Expected: oOwner,
                    Actual: cOwner));
            }
        }

        if (oSec.AcesMalformed || cSec.AcesMalformed)
        {
            addFinding(new StructuralFinding(
                StructuralView.CatalogAndSchema,
                "SchemaAcesMalformed",
                "MSysACEs",
                $"MSysACEs is missing expected schema columns on {(oSec.AcesMalformed ? "oracle" : "candidate")}."));
            return;
        }

        // Compare MSysACEs as an order-independent multiset of (canonicalObjectKey, ACM, FInheritable, unmaskedSID).
        foreach (string aceSig in oSec.AceCounts.Keys.Union(cSec.AceCounts.Keys, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
        {
            int oCount = oSec.AceCounts.GetValueOrDefault(aceSig);
            int cCount = cSec.AceCounts.GetValueOrDefault(aceSig);
            if (oCount == cCount)
            {
                continue;
            }
            string code = oCount == 0 ? "SchemaExtraAce"
                : cCount == 0 ? "SchemaMissingAce"
                : "SchemaAceMultiplicityMismatch";
            addFinding(new StructuralFinding(
                StructuralView.CatalogAndSchema,
                code,
                "MSysACEs",
                $"MSysACEs descriptor mismatch for ({aceSig}).",
                Expected: string.Create(CultureInfo.InvariantCulture, $"{oCount} occurrence(s)"),
                Actual: string.Create(CultureInfo.InvariantCulture, $"{cCount} occurrence(s)")));
        }
    }

    private sealed record SecurityCatalog(
        Dictionary<string, (string DisplayName, string OwnerHex)> ObjectsByKey,
        Dictionary<string, int> AceCounts,
        bool AcesMalformed,
        bool HasStaleOwnerDelta);

    private static SecurityCatalog? ExtractSecurityCatalog(
        NativeImageReport report,
        ComplexCatalogMap complex,
        MvfHelperQueryMap helpers,
        string side,
        bool allowStaleOwnerDelta,
        List<string> notes)
    {
        InspectedTable? objects = report.SystemTables.FirstOrDefault(t => string.Equals(t.Entry.Name, "MSysObjects", StringComparison.OrdinalIgnoreCase));
        if (objects is null)
        {
            return null;
        }
        int idIdx = FindColumnValueIndex(objects.Definition, "Id");
        int parentIdx = FindColumnValueIndex(objects.Definition, "ParentId");
        int nameIdx = FindColumnValueIndex(objects.Definition, "Name");
        int typeIdx = FindColumnValueIndex(objects.Definition, "Type");
        int ownerIdx = FindColumnValueIndex(objects.Definition, "Owner");
        if (idIdx < 0 || parentIdx < 0 || nameIdx < 0 || typeIdx < 0 || ownerIdx < 0)
        {
            return null;
        }

        const int TablesContainerId = 0x0F000001;
        const int DatabasesContainerId = 0x0F000002;
        const int RootContainerId = 0x0F000000;

        var generatedRelNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Relationship rel in report.Relationships)
        {
            if (IsGeneratedUnnamedForeignKeyName(rel.Name))
            {
                generatedRelNames.TryAdd(rel.Name, CanonicalRelationshipName(rel, complex));
            }
        }

        var rawRows = new List<(int Id, int ParentId, string RawName, string CanonicalName, short Type, NativeValue OwnerValue, byte[]? UnmaskedOwner2)>(objects.Rows.Count);
        var idToName = new Dictionary<int, string>(objects.Rows.Count);
        foreach (InspectedRow row in objects.Rows)
        {
            if (row.Values[idIdx].Kind != NativeKind.Long
                || row.Values[parentIdx].Kind != NativeKind.Long
                || row.Values[nameIdx].Kind != NativeKind.Text
                || row.Values[typeIdx].Kind != NativeKind.Integer)
            {
                continue;
            }
            int id = (int)row.Values[idIdx].Integer;
            int parentId = (int)row.Values[parentIdx].Integer;
            string rawName = row.Values[nameIdx].Text ?? "";
            short type = (short)row.Values[typeIdx].Integer;
            string canonicalName = complex.CanonicalFlatNamesById.TryGetValue(id, out string? flat)
                ? flat
                : complex.CanonicalVhTypeNamesById.TryGetValue(id, out string? vhType)
                    ? vhType
                    : type == 5 && helpers.CanonicalNamesById.TryGetValue(id, out string? helperName)
                        ? helperName
                        : type == 8 && generatedRelNames.TryGetValue(rawName, out string? canonicalRel)
                            ? canonicalRel
                            : rawName;
            NativeValue ownerVal = row.Values[ownerIdx];
            byte[]? unmasked2 = ownerVal.Kind != NativeKind.Null
                && ownerVal.Bytes is { Length: 2 } ob
                && report.SidKeystream is { Length: 2 } ks
                ? [(byte)(ob[0] ^ ks[0]), (byte)(ob[1] ^ ks[1])]
                : null;
            rawRows.Add((id, parentId, rawName, canonicalName, type, ownerVal, unmasked2));
            idToName.TryAdd(id, canonicalName);
        }

        // ACE 16 ACCDB Database.NewPassword scans MSysObjects in ParentIdName order and exits early upon hitting
        // MSysComplexColumns (Owner = NULL), re-masking Databases, Relationships, Tables, and MSysACEs (plus all
        // MSysACEs.SID rows) while leaving every later MSysObjects.Owner row shifted by a uniform non-zero
        // stale-keystream delta (oldKs ^ newKs) that also propagates across subsequent CompactDatabase calls
        // (evidence/r-enc-link/create-enc-accdb-newpwd 9137038646.a1;
        //  evidence/r-q64-ready-gate/database-newpassword-and-encryption-accdb-mdb a68320f3ea.a1 pga2/pga3/pga4/pg256b).
        // Verify all 8 built-in system anchors before normalizing post-MSysComplexColumns rows, and only allow
        // stale-delta normalization on the candidate when the oracle image itself exhibits the ACE NewPassword
        // stale-owner signature so a buggy candidate shift against a clean oracle is never masked.
        byte staleDelta0 = 0;
        byte staleDelta1 = 0;
        bool hasStaleOwnerDelta = allowStaleOwnerDelta
            && TryDetectAceNewPasswordStaleOwnerDelta(
                report, rawRows, RootContainerId, TablesContainerId, DatabasesContainerId, out staleDelta0, out staleDelta1);
        if (hasStaleOwnerDelta)
        {
            notes.Add(string.Create(CultureInfo.InvariantCulture, $"{side}: ace-newpassword-stale-owner-delta(0x{staleDelta0:x2}{staleDelta1:x2})"));
        }

        var objectsByKey = new Dictionary<string, (string DisplayName, string OwnerHex)>(StringComparer.OrdinalIgnoreCase);
        var idToCanonicalKey = new Dictionary<int, string>(rawRows.Count);
        foreach ((int id, int parentId, string rawName, string name, short type, NativeValue ownerVal, byte[]? unmasked2) in rawRows)
        {
            string ownerHex;
            if (hasStaleOwnerDelta
                && unmasked2 is { Length: 2 } u2
                && IsAfterComplexColumnsInParentIdNameOrder(parentId, rawName, TablesContainerId))
            {
                bool isPostAnchor =
                    (parentId == TablesContainerId && (string.Equals(rawName, "MSysObjects", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(rawName, "MSysQueries", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(rawName, "MSysRelationships", StringComparison.OrdinalIgnoreCase)))
                    || (parentId == DatabasesContainerId && string.Equals(rawName, "MSysDb", StringComparison.OrdinalIgnoreCase));
                byte fixed0 = (byte)(u2[0] ^ staleDelta0);
                byte fixed1 = (byte)(u2[1] ^ staleDelta1);
                // For non-anchor post-MSysComplexColumns rows (user tables/queries), undo staleDelta only when
                // u2 is not already a valid built-in SID and (u2 ^ staleDelta) is one. Note the conservative
                // 6-of-65535 collision boundary (staleDelta in 0x0002, 0x0005, 0x0007, 0x0100, 0x0102, 0x0105),
                // where XOR maps one built-in SID onto another so a newly-created post-NewPassword object is
                // indistinguishable from a stale one; those 6 deltas stay unshifted on non-anchor rows rather
                // than risking false normalization.
                if (isPostAnchor || (!IsBuiltInSid(u2[0], u2[1]) && IsBuiltInSid(fixed0, fixed1)))
                {
                    Span<byte> fixedSid = [fixed0, fixed1];
                    ownerHex = Convert.ToHexStringLower(fixedSid);
                }
                else
                {
                    ownerHex = Convert.ToHexStringLower(u2);
                }
            }
            else
            {
                ownerHex = FormatUnmaskedSid(ownerVal, report.SidKeystream);
            }

            string parentLabel = parentId == RootContainerId
                ? "root"
                : idToName.TryGetValue(parentId, out string? pn) ? pn : $"parent:0x{unchecked((uint)parentId):X8}";
            string key = string.Create(CultureInfo.InvariantCulture, $"{parentLabel}|{type}|{name}");
            idToCanonicalKey.TryAdd(id, key);
            objectsByKey.TryAdd(key, (name, ownerHex));
        }

        InspectedTable? aces = report.SystemTables.FirstOrDefault(t => string.Equals(t.Entry.Name, "MSysACEs", StringComparison.OrdinalIgnoreCase));
        var aceCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (aces is null)
        {
            return new SecurityCatalog(objectsByKey, aceCounts, AcesMalformed: true, hasStaleOwnerDelta);
        }
        int aceObjIdx = FindColumnValueIndex(aces.Definition, "ObjectId");
        int aceAcmIdx = FindColumnValueIndex(aces.Definition, "ACM");
        int aceInhIdx = FindColumnValueIndex(aces.Definition, "FInheritable");
        int aceSidIdx = FindColumnValueIndex(aces.Definition, "SID");
        if (aceObjIdx < 0 || aceAcmIdx < 0 || aceInhIdx < 0 || aceSidIdx < 0)
        {
            return new SecurityCatalog(objectsByKey, aceCounts, AcesMalformed: true, hasStaleOwnerDelta);
        }

        foreach (InspectedRow row in aces.Rows)
        {
            if (row.Values[aceObjIdx].Kind != NativeKind.Long || row.Values[aceAcmIdx].Kind != NativeKind.Long)
            {
                continue;
            }
            int objId = (int)row.Values[aceObjIdx].Integer;
            int acm = (int)row.Values[aceAcmIdx].Integer;
            bool inh = row.Values[aceInhIdx].Kind == NativeKind.Boolean && row.Values[aceInhIdx].Boolean;
            string sidHex = FormatUnmaskedSid(row.Values[aceSidIdx], report.SidKeystream);
            string objKey = idToCanonicalKey.TryGetValue(objId, out string? resolved)
                ? resolved
                : string.Create(CultureInfo.InvariantCulture, $"orphan:{objId}");
            string sig = string.Create(CultureInfo.InvariantCulture, $"{objKey}|acm=0x{unchecked((uint)acm):X8}|inh={inh}|sid={sidHex}");
            aceCounts[sig] = aceCounts.GetValueOrDefault(sig) + 1;
        }
        return new SecurityCatalog(objectsByKey, aceCounts, AcesMalformed: false, hasStaleOwnerDelta);
    }

    private static string FormatUnmaskedSid(NativeValue value, byte[]? sidKeystream)
    {
        if (value.Kind == NativeKind.Null || value.Bytes is null)
        {
            return "(null)";
        }
        if (value.Bytes.Length == 2 && sidKeystream is { Length: 2 })
        {
            Span<byte> unmasked = [(byte)(value.Bytes[0] ^ sidKeystream[0]), (byte)(value.Bytes[1] ^ sidKeystream[1])];
            return Convert.ToHexStringLower(unmasked);
        }
        return Convert.ToHexStringLower(value.Bytes);
    }

    private static void CompareCheckConstraints(
        IReadOnlyList<CheckConstraintCatalogEntry> oracle,
        IReadOnlyList<CheckConstraintCatalogEntry> candidate,
        Action<StructuralFinding> addFinding)
    {
        var oAll = ToSafeLookup(oracle, c => c.Name, StringComparer.OrdinalIgnoreCase,
            dup => addFinding(new StructuralFinding(StructuralView.CatalogAndSchema, "SchemaDuplicateCheckConstraint", $"oracle.check[{dup.Name}]", $"Oracle catalog contains duplicate CHECK constraint '{dup.Name}'.")));
        var cAll = ToSafeLookup(candidate, c => c.Name, StringComparer.OrdinalIgnoreCase,
            dup => addFinding(new StructuralFinding(StructuralView.CatalogAndSchema, "SchemaDuplicateCheckConstraint", $"check[{dup.Name}]", $"Candidate catalog contains duplicate CHECK constraint '{dup.Name}'.")));

        var oNamed = new Dictionary<string, CheckConstraintCatalogEntry>(StringComparer.OrdinalIgnoreCase);
        var cNamed = new Dictionary<string, CheckConstraintCatalogEntry>(StringComparer.OrdinalIgnoreCase);
        var oGenerated = new Dictionary<string, List<CheckConstraintCatalogEntry>>(StringComparer.Ordinal);
        var cGenerated = new Dictionary<string, List<CheckConstraintCatalogEntry>>(StringComparer.Ordinal);

        foreach (CheckConstraintCatalogEntry oc in oAll.Values)
        {
            if (IsGeneratedUnnamedCheckConstraintName(oc.Name))
            {
                string sig = GeneratedCheckConstraintSignature(oc);
                if (!oGenerated.TryGetValue(sig, out List<CheckConstraintCatalogEntry>? list))
                {
                    list = [];
                    oGenerated[sig] = list;
                }
                list.Add(oc);
            }
            else
            {
                oNamed[oc.Name] = oc;
            }
        }
        foreach (CheckConstraintCatalogEntry cc in cAll.Values)
        {
            if (IsGeneratedUnnamedCheckConstraintName(cc.Name))
            {
                string sig = GeneratedCheckConstraintSignature(cc);
                if (!cGenerated.TryGetValue(sig, out List<CheckConstraintCatalogEntry>? list))
                {
                    list = [];
                    cGenerated[sig] = list;
                }
                list.Add(cc);
            }
            else
            {
                cNamed[cc.Name] = cc;
            }
        }

        foreach (string name in oNamed.Keys.Union(cNamed.Keys, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
        {
            bool hasO = oNamed.TryGetValue(name, out CheckConstraintCatalogEntry? oc);
            bool hasC = cNamed.TryGetValue(name, out CheckConstraintCatalogEntry? cc);
            if (!hasO)
            {
                addFinding(new StructuralFinding(
                    StructuralView.CatalogAndSchema,
                    "SchemaExtraCheckConstraint",
                    $"check[{cc!.Name}]",
                    $"Candidate contains extra CHECK constraint '{cc.Name}'.",
                    Expected: "(absent)",
                    Actual: CheckConstraintSignature(cc)));
                continue;
            }
            if (!hasC)
            {
                addFinding(new StructuralFinding(
                    StructuralView.CatalogAndSchema,
                    "SchemaMissingCheckConstraint",
                    $"check[{oc!.Name}]",
                    $"Candidate is missing CHECK constraint '{oc.Name}'.",
                    Expected: CheckConstraintSignature(oc),
                    Actual: "(absent)"));
                continue;
            }

            string expSig = CheckConstraintSignature(oc!);
            string actSig = CheckConstraintSignature(cc!);
            if (!string.Equals(expSig, actSig, StringComparison.Ordinal))
            {
                addFinding(new StructuralFinding(
                    StructuralView.CatalogAndSchema,
                    "SchemaCheckConstraintMismatch",
                    $"check[{oc!.Name}]",
                    $"CHECK constraint '{oc.Name}' differs.",
                    Expected: expSig,
                    Actual: actSig));
            }
        }

        foreach (string sig in oGenerated.Keys.Union(cGenerated.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            int oCount = oGenerated.TryGetValue(sig, out List<CheckConstraintCatalogEntry>? oList) ? oList.Count : 0;
            int cCount = cGenerated.TryGetValue(sig, out List<CheckConstraintCatalogEntry>? cList) ? cList.Count : 0;
            if (oCount > cCount)
            {
                for (int i = cCount; i < oCount; i++)
                {
                    CheckConstraintCatalogEntry missing = oList![i];
                    addFinding(new StructuralFinding(
                        StructuralView.CatalogAndSchema,
                        "SchemaMissingCheckConstraint",
                        $"check[{missing.Name}]",
                        $"Candidate is missing unnamed CHECK constraint on '{missing.TableName}'.",
                        Expected: sig,
                        Actual: "(absent)"));
                }
            }
            else if (cCount > oCount)
            {
                for (int i = oCount; i < cCount; i++)
                {
                    CheckConstraintCatalogEntry extra = cList![i];
                    addFinding(new StructuralFinding(
                        StructuralView.CatalogAndSchema,
                        "SchemaExtraCheckConstraint",
                        $"check[{extra.Name}]",
                        $"Candidate contains extra unnamed CHECK constraint on '{extra.TableName}'.",
                        Expected: "(absent)",
                        Actual: sig));
                }
            }
        }
    }

    private static string CheckConstraintSignature(CheckConstraintCatalogEntry c) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"name={c.Name};table={c.TableName};expr={c.Expression};flags=0x{unchecked((uint)c.Flags):X8};parent=0x{unchecked((uint)c.ParentId):X8};notAdmitted={NormalizeCheckNotAdmitted(c.NotAdmitted)}");

    private static string GeneratedCheckConstraintSignature(CheckConstraintCatalogEntry c) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"name=<Check_generated>;table={c.TableName};expr={c.Expression};flags=0x{unchecked((uint)c.Flags):X8};parent=0x{unchecked((uint)c.ParentId):X8};notAdmitted={NormalizeCheckNotAdmitted(c.NotAdmitted)}");

    private static string NormalizeCheckNotAdmitted(string? notAdmitted)
    {
        if (notAdmitted is null)
        {
            return "-";
        }
        // CheckConstraintCatalog.Read prefixes NotAdmitted with "MSysObjects Type 9 row <page>:<slot>...: <reasons>";
        // strip the physical RowId prefix so structural comparison stays invariant to physical row placement (II-15 §14).
        if (notAdmitted.StartsWith("MSysObjects Type 9 row ", StringComparison.Ordinal)
            && notAdmitted.IndexOf(": ", StringComparison.Ordinal) is int colon and >= 0)
        {
            return notAdmitted[(colon + 2)..];
        }
        return notAdmitted;
    }

    private static string RelationSignature(Relationship r, ComplexCatalogMap complex) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"name={CanonicalRelationshipName(r, complex)};table={complex.CanonicalizeFlatName(r.Table)};foreign={complex.CanonicalizeFlatName(r.ForeignTable)};attrs=0x{r.Attributes:X8};cols=[{string.Join(",", r.Columns.Select(c => $"{c.Ordinal}:{c.Referenced}<-{c.Foreign}"))}]");

    private static string CatalogName(string name) => name.ToUpperInvariant();

    private static string PropertyMapLabel(string path, PropertySectionKind kind, string mapName) =>
        mapName.Length == 0 ? $"{path}.{kind}" : $"{path}.{kind}[{mapName}]";

    private static void ComparePropertyBlobs(
        string path,
        PropertyBlob? oracle,
        PropertyBlob? candidate,
        Action<StructuralFinding> addFinding,
        bool allowGeneratedCheckConstraints = false)
    {
        if (oracle is null && candidate is null)
        {
            return;
        }
        var oMaps = ToSafeLookup(oracle?.Maps ?? [], m => (m.Kind, MapName: CatalogName(m.MapName)),
            onDuplicate: dup => addFinding(new StructuralFinding(
                StructuralView.CatalogAndSchema,
                "SchemaDuplicatePropertyMap",
                $"oracle.{PropertyMapLabel(path, dup.Kind, dup.MapName)}",
                $"Oracle property blob '{path}' has duplicate property map {dup.Kind} '{dup.MapName}'.")));
        var cMaps = ToSafeLookup(candidate?.Maps ?? [], m => (m.Kind, MapName: CatalogName(m.MapName)),
            onDuplicate: dup => addFinding(new StructuralFinding(
                StructuralView.CatalogAndSchema,
                "SchemaDuplicatePropertyMap",
                PropertyMapLabel(path, dup.Kind, dup.MapName),
                $"Candidate property blob '{path}' has duplicate property map {dup.Kind} '{dup.MapName}'.")));

        foreach ((PropertySectionKind Kind, string MapName) key in oMaps.Keys.Union(cMaps.Keys).OrderBy(k => k.Kind).ThenBy(k => k.MapName, StringComparer.Ordinal))
        {
            bool hasO = oMaps.TryGetValue(key, out PropertyMap? om);
            bool hasC = cMaps.TryGetValue(key, out PropertyMap? cm);
            string displayMapName = om?.MapName ?? cm!.MapName;
            string mapLabel = PropertyMapLabel(path, key.Kind, displayMapName);
            if (!hasO)
            {
                if (cm!.Properties.Count > 0)
                {
                    addFinding(new StructuralFinding(
                        StructuralView.CatalogAndSchema,
                        "SchemaExtraPropertyMap",
                        mapLabel,
                        $"Candidate has extra property map {key.Kind} '{displayMapName}' with {cm.Properties.Count} property(ies)."));
                }
                continue;
            }
            if (!hasC)
            {
                if (om!.Properties.Count > 0)
                {
                    addFinding(new StructuralFinding(
                        StructuralView.CatalogAndSchema,
                        "SchemaMissingPropertyMap",
                        mapLabel,
                        $"Candidate is missing property map {key.Kind} '{displayMapName}' with {om.Properties.Count} property(ies)."));
                }
                continue;
            }

            var oProps = ToSafeLookup(om!.Properties, p => CatalogName(p.Name), StringComparer.Ordinal,
                dup => addFinding(new StructuralFinding(StructuralView.CatalogAndSchema, "SchemaDuplicateProperty", $"oracle.{mapLabel}.{dup.Name}", $"Oracle property map '{mapLabel}' has duplicate property '{dup.Name}'.")));
            var cProps = ToSafeLookup(cm!.Properties, p => CatalogName(p.Name), StringComparer.Ordinal,
                dup => addFinding(new StructuralFinding(StructuralView.CatalogAndSchema, "SchemaDuplicateProperty", $"{mapLabel}.{dup.Name}", $"Candidate property map '{mapLabel}' has duplicate property '{dup.Name}'.")));
            foreach (string propKey in oProps.Keys.Union(cProps.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
            {
                bool hasOp = oProps.TryGetValue(propKey, out StoredProperty? op);
                bool hasCp = cProps.TryGetValue(propKey, out StoredProperty? cp);
                string propName = op?.Name ?? cp!.Name;
                string propPath = $"{mapLabel}.{propName}";
                if (!hasOp)
                {
                    addFinding(new StructuralFinding(
                        StructuralView.CatalogAndSchema,
                        "SchemaExtraProperty",
                        propPath,
                        $"Candidate has extra property '{propName}'.",
                        Expected: "(absent)",
                        Actual: PropertySummary(cp!)));
                    continue;
                }
                if (!hasCp)
                {
                    addFinding(new StructuralFinding(
                        StructuralView.CatalogAndSchema,
                        "SchemaMissingProperty",
                        propPath,
                        $"Candidate is missing property '{propName}'.",
                        Expected: PropertySummary(op!),
                        Actual: "(absent)"));
                    continue;
                }
                bool payloadsEqual = op!.Payload.AsSpan().SequenceEqual(cp!.Payload);
                if (!payloadsEqual
                    && allowGeneratedCheckConstraints
                    && op.Flags == cp.Flags
                    && op.NativeType == cp.NativeType
                    && key.Kind == PropertySectionKind.ObjectValues
                    && key.MapName.Length == 0
                    && string.Equals(propName, "CheckConstraints", StringComparison.Ordinal))
                {
                    payloadsEqual = AreCheckConstraintsPropertyPayloadsEquivalent(op.Payload, cp.Payload);
                }
                if (op.Flags != cp.Flags || op.NativeType != cp.NativeType || !payloadsEqual)
                {
                    addFinding(new StructuralFinding(
                        StructuralView.CatalogAndSchema,
                        "SchemaPropertyMismatch",
                        propPath,
                        $"Property '{propName}' differs.",
                        Expected: PropertySummary(op),
                        Actual: PropertySummary(cp)));
                }
            }
        }
    }

    private static string PropertySummary(StoredProperty p) =>
        $"flags=0x{p.Flags:X2};type={p.NativeType};bytes={Convert.ToHexStringLower(p.Payload)}";

    /// <summary>
    /// Structurally compare <c>ObjectValues.CheckConstraints</c> UTF-16LE NUL-separated <c>(name, expression)</c>
    /// payloads when at least one side contains an ACE auto-generated unnamed CHECK name
    /// (<c>Check_&lt;8HEX&gt;_&lt;4HEX&gt;_&lt;4HEX&gt;</c>;
    /// <c>evidence/r-q106-ready-gate/ddl-check-constraints-and-syntax-accdb-mdb</c> <c>09167f3967.a1</c> <c>C2U</c>).
    /// Explicitly named CHECK constraints must match by exact <c>(Name, Expression)</c>; auto-generated CHECK
    /// constraints are compared by exact expression multiset and count; named and auto-generated entries never match
    /// across categories. Purely named payloads are never relaxed here and require exact byte equality.
    /// </summary>
    internal static bool AreCheckConstraintsPropertyPayloadsEquivalent(ReadOnlySpan<byte> oraclePayload, ReadOnlySpan<byte> candidatePayload)
    {
        if (!CheckConstraintsPayload.TryDecode(oraclePayload, out List<(string Name, string Expression)> oraclePairs, out _)
            || !CheckConstraintsPayload.TryDecode(candidatePayload, out List<(string Name, string Expression)> candidatePairs, out _))
        {
            return false;
        }
        if (oraclePairs.Count != candidatePairs.Count)
        {
            return false;
        }

        var oracleNamed = new List<(string Name, string Expression)>();
        var oracleGeneratedExprs = new List<string>();
        var oracleSeenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach ((string name, string expr) in oraclePairs)
        {
            if (!oracleSeenNames.Add(name))
            {
                return false;
            }
            if (IsGeneratedUnnamedCheckConstraintName(name))
            {
                oracleGeneratedExprs.Add(expr);
            }
            else
            {
                oracleNamed.Add((name, expr));
            }
        }

        var candidateNamed = new List<(string Name, string Expression)>();
        var candidateGeneratedExprs = new List<string>();
        var candidateSeenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach ((string name, string expr) in candidatePairs)
        {
            if (!candidateSeenNames.Add(name))
            {
                return false;
            }
            if (IsGeneratedUnnamedCheckConstraintName(name))
            {
                candidateGeneratedExprs.Add(expr);
            }
            else
            {
                candidateNamed.Add((name, expr));
            }
        }

        if (oracleGeneratedExprs.Count == 0 && candidateGeneratedExprs.Count == 0)
        {
            return false;
        }
        if (oracleNamed.Count != candidateNamed.Count || oracleGeneratedExprs.Count != candidateGeneratedExprs.Count)
        {
            return false;
        }
        for (int i = 0; i < oracleNamed.Count; i++)
        {
            if (!string.Equals(oracleNamed[i].Name, candidateNamed[i].Name, StringComparison.Ordinal)
                || !string.Equals(oracleNamed[i].Expression, candidateNamed[i].Expression, StringComparison.Ordinal))
            {
                return false;
            }
        }
        oracleGeneratedExprs.Sort(StringComparer.Ordinal);
        candidateGeneratedExprs.Sort(StringComparer.Ordinal);
        for (int i = 0; i < oracleGeneratedExprs.Count; i++)
        {
            if (!string.Equals(oracleGeneratedExprs[i], candidateGeneratedExprs[i], StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Enforce within-image cross-view identity for every auto-generated <c>Check_&lt;8HEX&gt;_&lt;4HEX&gt;_&lt;4HEX&gt;</c>
    /// constraint: the exact generated <c>(Name, Expression)</c> pairs in <c>MSysObjects</c> Type 9 for table <c>T</c>
    /// must match the exact generated <c>(Name, Expression)</c> pairs in <c>table[T].Properties.ObjectValues.CheckConstraints</c>.
    /// Prevents a buggy writer that emits two distinct random GUIDs across the two catalog locations from passing
    /// structural normalization.
    /// </summary>
    private static void VerifyGeneratedCheckConstraintCrossViewIdentity(
        NativeImageReport report,
        string pathPrefix,
        Action<StructuralFinding> addFinding)
    {
        var type9ByTable = new Dictionary<string, List<(string Name, string Expression)>>(StringComparer.OrdinalIgnoreCase);
        foreach (CheckConstraintCatalogEntry entry in report.CheckConstraints)
        {
            if (!IsGeneratedUnnamedCheckConstraintName(entry.Name))
            {
                continue;
            }
            if (!type9ByTable.TryGetValue(entry.TableName, out List<(string Name, string Expression)>? list))
            {
                list = [];
                type9ByTable[entry.TableName] = list;
            }
            list.Add((entry.Name, entry.Expression));
        }

        var checkedTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (InspectedTable table in report.UserTables)
        {
            List<(string Name, string Expression)> propGenerated = [];
            bool propertyDecodeFailed = false;
            if (table.Properties is { } blob)
            {
                foreach (PropertyMap map in blob.Maps)
                {
                    if (map.Kind != PropertySectionKind.ObjectValues || map.MapName.Length != 0)
                    {
                        continue;
                    }
                    foreach (StoredProperty prop in map.Properties)
                    {
                        if (!string.Equals(prop.Name, "CheckConstraints", StringComparison.Ordinal))
                        {
                            continue;
                        }
                        if (CheckConstraintsPayload.TryDecode(prop.Payload, out List<(string Name, string Expression)> pairs, out _))
                        {
                            foreach ((string name, string expr) in pairs)
                            {
                                if (IsGeneratedUnnamedCheckConstraintName(name))
                                {
                                    propGenerated.Add((name, expr));
                                }
                            }
                        }
                        else
                        {
                            propertyDecodeFailed = true;
                        }
                    }
                }
            }

            type9ByTable.TryGetValue(table.Entry.Name, out List<(string Name, string Expression)>? type9Generated);
            type9Generated ??= [];
            if (propGenerated.Count == 0 && type9Generated.Count == 0)
            {
                continue;
            }
            checkedTables.Add(table.Entry.Name);

            if (propertyDecodeFailed)
            {
                addFinding(new StructuralFinding(
                    StructuralView.CatalogAndSchema,
                    "SchemaCheckConstraintPropertyMismatch",
                    $"{pathPrefix}table[{table.Entry.Name}].Properties.ObjectValues.CheckConstraints",
                    $"Table '{table.Entry.Name}' has generated CHECK constraint(s) in MSysObjects Type 9, but its CheckConstraints property blob could not be decoded."));
                continue;
            }

            string[] type9Sorted = [.. type9Generated.Select(p => $"{p.Name}={p.Expression}").Order(StringComparer.Ordinal)];
            string[] propSorted = [.. propGenerated.Select(p => $"{p.Name}={p.Expression}").Order(StringComparer.Ordinal)];
            if (!type9Sorted.SequenceEqual(propSorted, StringComparer.Ordinal))
            {
                addFinding(new StructuralFinding(
                    StructuralView.CatalogAndSchema,
                    "SchemaCheckConstraintPropertyMismatch",
                    $"{pathPrefix}table[{table.Entry.Name}].Properties.ObjectValues.CheckConstraints",
                    $"Generated CHECK constraint names/expressions disagree between MSysObjects Type 9 and table '{table.Entry.Name}' ObjectValues.CheckConstraints.",
                    Expected: string.Join("; ", type9Sorted),
                    Actual: string.Join("; ", propSorted)));
            }
        }

        foreach ((string tableName, List<(string Name, string Expression)> orphanType9) in type9ByTable)
        {
            if (checkedTables.Contains(tableName))
            {
                continue;
            }
            addFinding(new StructuralFinding(
                StructuralView.CatalogAndSchema,
                "SchemaCheckConstraintPropertyMismatch",
                $"{pathPrefix}check[{orphanType9[0].Name}]",
                $"Generated CHECK constraint(s) in MSysObjects Type 9 reference '{tableName}', which has no matching user table ObjectValues.CheckConstraints.",
                Expected: string.Join("; ", orphanType9.Select(p => $"{p.Name}={p.Expression}")),
                Actual: "(absent)"));
        }
    }

    private static void CompareLogicalRowMultisets(
        NativeImageReport oracle,
        NativeImageReport candidate,
        ComplexCatalogMap oracleComplex,
        ComplexCatalogMap candidateComplex,
        RowDigest digest,
        Action<StructuralFinding> addFinding,
        List<string> notes)
    {
        var candidateByName = ToSafeLookup(candidate.UserTables, candidateComplex.CanonicalTableName, StringComparer.OrdinalIgnoreCase);
        foreach (InspectedTable ot in oracle.UserTables.OrderBy(oracleComplex.CanonicalTableName, StringComparer.OrdinalIgnoreCase))
        {
            string canonName = oracleComplex.CanonicalTableName(ot);
            if (!candidateByName.TryGetValue(canonName, out InspectedTable? ct))
            {
                continue;
            }
            if (ot.Definition.Columns.Count != ct.Definition.Columns.Count
                || !ot.Definition.Columns.Select(c => c.TypeCode).SequenceEqual(ct.Definition.Columns.Select(c => c.TypeCode)))
            {
                continue;
            }

            List<(ulong Digest, byte[] Bytes, InspectedRow Row)> left;
            List<(ulong Digest, byte[] Bytes, InspectedRow Row)> right;
            if (oracleComplex.BindingsByFlatId.TryGetValue(ot.Entry.Id, out ComplexTableBinding? oFlat)
                && candidateComplex.BindingsByFlatId.TryGetValue(ct.Entry.Id, out ComplexTableBinding? cFlat)
                && oFlat.FlatPayloadColIndices.SequenceEqual(cFlat.FlatPayloadColIndices))
            {
                // Verify referential integrity / symmetric orphan flat rows on both sides, then compare payload columns only
                // so internal ComplexID and flat-table surrogate PK numbering differences never cause false mismatches.
                CheckComplexFlatOrphans(oFlat, cFlat, digest, addFinding);
                left = BuildSortedFlatPayloadRowKeys(ot.Rows, oFlat.FlatPayloadColIndices, oFlat.AttachmentFileDataColIndex, oFlat.VersionHistoryModifiedColIndex, digest);
                right = BuildSortedFlatPayloadRowKeys(ct.Rows, cFlat.FlatPayloadColIndices, cFlat.AttachmentFileDataColIndex, cFlat.VersionHistoryModifiedColIndex, digest);
            }
            else if (oracleComplex.BindingsByParentId.TryGetValue(ot.Entry.Id, out List<ComplexTableBinding>? oParentBindings)
                && candidateComplex.BindingsByParentId.TryGetValue(ct.Entry.Id, out List<ComplexTableBinding>? cParentBindings)
                && oParentBindings.Count == cParentBindings.Count)
            {
                left = BuildSortedComplexParentRowKeys(ot.Rows, oParentBindings, digest);
                right = BuildSortedComplexParentRowKeys(ct.Rows, cParentBindings, digest);
            }
            else
            {
                left = BuildSortedRowKeys(ot.Rows, digest);
                right = BuildSortedRowKeys(ct.Rows, digest);
            }

            int i = 0, j = 0;
            while (i < left.Count || j < right.Count)
            {
                int order = i >= left.Count ? 1 : j >= right.Count ? -1 : CompareKeys(left[i], right[j]);
                int li = i, rj = j;
                if (order <= 0)
                {
                    while (i < left.Count && CompareKeys(left[i], left[li]) == 0)
                    {
                        i++;
                    }
                }
                if (order >= 0)
                {
                    while (j < right.Count && CompareKeys(right[j], right[rj]) == 0)
                    {
                        j++;
                    }
                }
                int countLeft = order <= 0 ? i - li : 0;
                int countRight = order >= 0 ? j - rj : 0;
                if (countLeft != countRight)
                {
                    InspectedRow sample = order <= 0 ? left[li].Row : right[rj].Row;
                    string renderedRow = RenderRow(ot.Definition.Columns, sample.Values);
                    string code = order == 0 ? "RowMultiplicityMismatch"
                        : order < 0 ? "RowMissingInCandidate"
                        : "RowExcessInCandidate";
                    addFinding(new StructuralFinding(
                        StructuralView.LogicalRows,
                        code,
                        $"table[{ot.Entry.Name}].rows",
                        $"Logical row multiset mismatch in '{ot.Entry.Name}' for row ({renderedRow}).",
                        Expected: string.Create(CultureInfo.InvariantCulture, $"{countLeft} occurrence(s){(order <= 0 ? $" (first at {left[li].Row.Root})" : "")}"),
                        Actual: string.Create(CultureInfo.InvariantCulture, $"{countRight} occurrence(s){(order >= 0 ? $" (first at {right[rj].Row.Root})" : "")}")));
                }
            }

            notes.Add(string.Create(CultureInfo.InvariantCulture, $"table '{ot.Entry.Name}': {ot.Rows.Count}/{ct.Rows.Count} logical rows"));
        }
    }

    private static List<(ulong Digest, byte[] Bytes, InspectedRow Row)> BuildSortedRowKeys(IReadOnlyList<InspectedRow> rows, RowDigest digest)
    {
        var list = new List<(ulong, byte[], InspectedRow)>(rows.Count);
        foreach (InspectedRow r in rows)
        {
            byte[] encoded = EncodeCanonicalRow(r.Values);
            list.Add((digest(encoded), encoded, r));
        }
        list.Sort(static (x, y) => CompareKeys(x, y));
        return list;
    }

    private static void CheckComplexFlatOrphans(
        ComplexTableBinding oracleBinding,
        ComplexTableBinding candidateBinding,
        RowDigest digest,
        Action<StructuralFinding> addFinding)
    {
        List<OrphanFlatRow> oracleOrphans = CollectComplexFlatOrphans(oracleBinding, digest);
        List<OrphanFlatRow> candidateOrphans = CollectComplexFlatOrphans(candidateBinding, digest);
        if (oracleOrphans.Count == 0 && candidateOrphans.Count == 0)
        {
            return;
        }

        // R-COMPLEX-1 (evidence/r-q80-ready-gate/compact-complex-all-deleted-rows-accdb d1d4396056.a1):
        // ACE 16's unfiltered DELETE FROM T fast-path legitimately leaves orphan rows in f_*_Tags (preserved across
        // CompactDatabase). Match orphan flat rows symmetrically by exact (ComplexID, canonical payload): only
        // candidate-only orphans or oracle-only/mismatched orphans fail ComplexOrphanFlatRow.
        oracleOrphans.Sort(CompareOrphanFlatRows);
        candidateOrphans.Sort(CompareOrphanFlatRows);

        int oi = 0;
        int ci = 0;
        while (oi < oracleOrphans.Count || ci < candidateOrphans.Count)
        {
            int cmp = oi >= oracleOrphans.Count
                ? 1
                : ci >= candidateOrphans.Count
                    ? -1
                    : CompareOrphanFlatRows(oracleOrphans[oi], candidateOrphans[ci]);
            if (cmp == 0)
            {
                oi++;
                ci++;
                continue;
            }
            if (cmp < 0)
            {
                OrphanFlatRow o = oracleOrphans[oi++];
                addFinding(new StructuralFinding(
                    StructuralView.LogicalRows,
                    "ComplexOrphanFlatRow",
                    $"oracle.table[{oracleBinding.FlatTable.Entry.Name}].rows",
                    $"Oracle complex flat table '{oracleBinding.FlatTable.Entry.Name}' has orphan row at {o.Row.Root} with ComplexID={o.IdVal} not matched by candidate '{candidateBinding.FlatTable.Entry.Name}'.",
                    Expected: $"orphan ComplexID={o.IdVal} at {o.Row.Root}",
                    Actual: "missing matching orphan flat row in candidate"));
            }
            else
            {
                OrphanFlatRow c = candidateOrphans[ci++];
                addFinding(new StructuralFinding(
                    StructuralView.LogicalRows,
                    "ComplexOrphanFlatRow",
                    $"table[{candidateBinding.FlatTable.Entry.Name}].rows",
                    $"Complex flat table '{candidateBinding.FlatTable.Entry.Name}' has orphan row at {c.Row.Root} with ComplexID={c.IdVal} not referenced by '{candidateBinding.ParentTable.Entry.Name}.{candidateBinding.ColumnName}'.",
                    Expected: "referenced ComplexID",
                    Actual: $"orphan ComplexID={c.IdVal} at {c.Row.Root}"));
            }
        }
    }

    private readonly record struct OrphanFlatRow(
        bool HasLongId,
        long ComplexId,
        NativeValue IdVal,
        ulong Digest,
        byte[] PayloadBytes,
        InspectedRow Row);

    private static List<OrphanFlatRow> CollectComplexFlatOrphans(ComplexTableBinding binding, RowDigest digest)
    {
        var referencedIds = new HashSet<long>();
        foreach (InspectedRow parentRow in binding.ParentTable.Rows)
        {
            NativeValue v = parentRow.Values[binding.ParentColumnIndex];
            if (v.Kind == NativeKind.Long)
            {
                referencedIds.Add(v.Integer);
            }
        }
        var orphans = new List<OrphanFlatRow>();
        foreach (InspectedRow flatRow in binding.FlatTable.Rows)
        {
            NativeValue idVal = flatRow.Values[binding.FlatIdColIndex];
            if (idVal.Kind != NativeKind.Long || !referencedIds.Contains(idVal.Integer))
            {
                byte[] payload = EncodeProjectedRow(flatRow.Values, binding.FlatPayloadColIndices, binding.AttachmentFileDataColIndex, binding.VersionHistoryModifiedColIndex);
                orphans.Add(new OrphanFlatRow(
                    idVal.Kind == NativeKind.Long,
                    idVal.Kind == NativeKind.Long ? idVal.Integer : 0L,
                    idVal,
                    digest(payload),
                    payload,
                    flatRow));
            }
        }
        return orphans;
    }

    private static int CompareOrphanFlatRows(OrphanFlatRow x, OrphanFlatRow y)
    {
        int c = x.HasLongId.CompareTo(y.HasLongId);
        if (c != 0)
        {
            return c;
        }
        if (x.HasLongId)
        {
            c = x.ComplexId.CompareTo(y.ComplexId);
            if (c != 0)
            {
                return c;
            }
        }
        else
        {
            c = EncodeCanonicalRow([x.IdVal]).AsSpan().SequenceCompareTo(EncodeCanonicalRow([y.IdVal]));
            if (c != 0)
            {
                return c;
            }
        }
        c = x.Digest.CompareTo(y.Digest);
        return c != 0 ? c : x.PayloadBytes.AsSpan().SequenceCompareTo(y.PayloadBytes);
    }

    private static byte[] EncodeProjectedRow(
        NativeValue[] values,
        int[] indices,
        int attachmentFileDataColIndex = -1,
        int versionHistoryModifiedColIndex = -1)
    {
        NativeValue[] projected = new NativeValue[indices.Length];
        int projectedFileDataIdx = -1;
        int projectedVhModifiedIdx = -1;
        for (int i = 0; i < indices.Length; i++)
        {
            projected[i] = values[indices[i]];
            if (indices[i] == attachmentFileDataColIndex)
            {
                projectedFileDataIdx = i;
            }
            if (indices[i] == versionHistoryModifiedColIndex)
            {
                projectedVhModifiedIdx = i;
            }
        }
        return EncodeCanonicalRowCore(projected, projectedFileDataIdx, projectedVhModifiedIdx);
    }

    private static List<(ulong Digest, byte[] Bytes, InspectedRow Row)> BuildSortedFlatPayloadRowKeys(
        IReadOnlyList<InspectedRow> rows,
        int[] payloadIndices,
        int attachmentFileDataColIndex,
        int versionHistoryModifiedColIndex,
        RowDigest digest)
    {
        var list = new List<(ulong, byte[], InspectedRow)>(rows.Count);
        foreach (InspectedRow r in rows)
        {
            byte[] encoded = EncodeProjectedRow(r.Values, payloadIndices, attachmentFileDataColIndex, versionHistoryModifiedColIndex);
            list.Add((digest(encoded), encoded, r));
        }
        list.Sort(static (x, y) => CompareKeys(x, y));
        return list;
    }

    private static List<(ulong Digest, byte[] Bytes, InspectedRow Row)> BuildSortedComplexParentRowKeys(
        IReadOnlyList<InspectedRow> parentRows,
        List<ComplexTableBinding> bindings,
        RowDigest digest)
    {
        var flatGroupsByCol = new Dictionary<int, Dictionary<long, List<byte[]>>>(bindings.Count);
        foreach (ComplexTableBinding b in bindings)
        {
            var byId = new Dictionary<long, List<byte[]>>();
            foreach (InspectedRow flatRow in b.FlatTable.Rows)
            {
                NativeValue idVal = flatRow.Values[b.FlatIdColIndex];
                if (idVal.Kind != NativeKind.Long)
                {
                    continue;
                }
                if (!byId.TryGetValue(idVal.Integer, out List<byte[]>? payloads))
                {
                    byId[idVal.Integer] = payloads = [];
                }
                payloads.Add(EncodeProjectedRow(flatRow.Values, b.FlatPayloadColIndices, b.AttachmentFileDataColIndex, b.VersionHistoryModifiedColIndex));
            }
            foreach (List<byte[]> payloads in byId.Values)
            {
                payloads.Sort(static (a, c) => a.AsSpan().SequenceCompareTo(c));
            }
            flatGroupsByCol[b.ParentColumnIndex] = byId;
        }

        var list = new List<(ulong, byte[], InspectedRow)>(parentRows.Count);
        foreach (InspectedRow r in parentRows)
        {
            byte[] encoded = EncodeComplexParentRow(r.Values, flatGroupsByCol);
            list.Add((digest(encoded), encoded, r));
        }
        list.Sort(static (x, y) => CompareKeys(x, y));
        return list;
    }

    private static byte[] EncodeComplexParentRow(
        NativeValue[] values,
        Dictionary<int, Dictionary<long, List<byte[]>>> flatGroupsByCol)
    {
        using var stream = new MemoryStream();
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteInt32BigEndian(buf, values.Length);
        stream.Write(buf[..4]);

        for (int i = 0; i < values.Length; i++)
        {
            if (flatGroupsByCol.TryGetValue(i, out Dictionary<long, List<byte[]>>? byId))
            {
                // Canonical tag 0xFE for resolved complex multi-value multiset (independent of raw ComplexID numbering).
                stream.WriteByte(0xFE);
                List<byte[]>? items = values[i].Kind == NativeKind.Long && byId.TryGetValue(values[i].Integer, out List<byte[]>? found)
                    ? found
                    : null;
                int count = items?.Count ?? 0;
                BinaryPrimitives.WriteInt32BigEndian(buf, count);
                stream.Write(buf[..4]);
                if (items is not null)
                {
                    foreach (byte[] payload in items)
                    {
                        BinaryPrimitives.WriteInt32BigEndian(buf, payload.Length);
                        stream.Write(buf[..4]);
                        stream.Write(payload);
                    }
                }
            }
            else
            {
                stream.WriteByte(0xFD);
                byte[] single = EncodeCanonicalRow([values[i]]);
                BinaryPrimitives.WriteInt32BigEndian(buf, single.Length);
                stream.Write(buf[..4]);
                stream.Write(single);
            }
        }
        return stream.ToArray();
    }

    private static int CompareKeys((ulong Digest, byte[] Bytes, InspectedRow Row) x, (ulong Digest, byte[] Bytes, InspectedRow Row) y)
    {
        int c = x.Digest.CompareTo(y.Digest);
        return c != 0 ? c : x.Bytes.AsSpan().SequenceCompareTo(y.Bytes);
    }

    /// <summary>
    /// Self-delimiting canonical encoding of a decoded logical row (II-15 §13): preserves exact <see cref="NativeKind"/>
    /// tags, exact float/date bits, Decimal sign/magnitude/scale, exact UTF-16 code units, and exact binary payloads.
    /// </summary>
    public static byte[] EncodeCanonicalRow(IReadOnlyList<NativeValue> values) =>
        EncodeCanonicalRowCore(values, attachmentFileDataIndex: -1, versionHistoryModifiedColIndex: -1);

    private static byte[] EncodeCanonicalRowCore(
        IReadOnlyList<NativeValue> values,
        int attachmentFileDataIndex,
        int versionHistoryModifiedColIndex)
    {
        using var stream = new MemoryStream();
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteInt32BigEndian(buf, values.Count);
        stream.Write(buf[..4]);

        for (int idx = 0; idx < values.Count; idx++)
        {
            NativeValue v = values[idx];
            if (idx == versionHistoryModifiedColIndex
                && v.Kind == NativeKind.DateTime)
            {
                double oaDate = BitConverter.Int64BitsToDouble(unchecked((long)v.Bits));
                if (double.IsFinite(oaDate) && oaDate > -657435.0 && oaDate < 2958466.0)
                {
                    // Canonical tag 0xFB (distinct from all NativeKind tags, 0xFC, 0xFD, and 0xFE) for a valid
                    // OLE Automation DateTime wall-clock timestamp in a verified VersionHistory Modified_<GUID> column
                    // (R-COMPLEX-1, II-15 §14; evidence/r-q77-lab-ready-gate/compactor-complex-self-fk-insert-select-and-group-expr
                    // 354891b4ce.a1 after-cx-src-close & after-cx-compact). Null, NaN/Inf, out-of-OA-range doubles, or
                    // non-DateTime values fall through to raw encoding so nullability or corruption is never hidden.
                    stream.WriteByte(0xFB);
                    continue;
                }
            }
            if (idx == attachmentFileDataIndex
                && TryCanonicalizeCompressedAttachmentFileData(v, out uint uncompressedLen, out byte[]? decompressed))
            {
                // Canonical tag 0xFC (distinct from all NativeKind tags, 0xFD, and 0xFE) for a valid compressedFlag==1
                // Attachment FileData blob decoded through AttachmentBlobCodec (R-COMPLEX-1, II-15 §14;
                // evidence/r-q79-ready-gate/complex-child-delete-and-attachment-put f910b433a2.a1,
                // evidence/r-q80-ready-gate/complex-row-sql-delete-pages-accdb c83dc94e25.a1).
                // Normalizes zlib encoder stream differences while strictly enforcing compressedFlag==1, valid ZLib
                // decompression, exact uncompressedLength match, and exact decompressed Access wrapper header + raw
                // file bytes. Any compressedFlag!=1, truncated, oversized, or corrupt blob falls through to exact
                // raw NativeKind.LongBinary encoding so corruption or flag differences are never hidden.
                stream.WriteByte(0xFC);
                BinaryPrimitives.WriteUInt32BigEndian(buf, 1u);
                stream.Write(buf[..4]);
                BinaryPrimitives.WriteUInt32BigEndian(buf, uncompressedLen);
                stream.Write(buf[..4]);
                WriteBytes(stream, decompressed, buf);
                continue;
            }

            stream.WriteByte((byte)v.Kind);
            switch (v.Kind)
            {
                case NativeKind.Null:
                    break;
                case NativeKind.Boolean:
                    stream.WriteByte(v.Boolean ? (byte)1 : (byte)0);
                    break;
                case NativeKind.Byte:
                case NativeKind.Integer:
                case NativeKind.Long:
                case NativeKind.Currency:
                case NativeKind.BigInt:
                case NativeKind.CalculatedError:
                    BinaryPrimitives.WriteInt64BigEndian(buf, v.Integer);
                    stream.Write(buf);
                    break;
                case NativeKind.Single:
                case NativeKind.Double:
                case NativeKind.DateTime:
                    BinaryPrimitives.WriteUInt64BigEndian(buf, v.Bits);
                    stream.Write(buf);
                    break;
                case NativeKind.Decimal:
                    stream.WriteByte(v.Boolean ? (byte)1 : (byte)0);
                    stream.WriteByte(v.Scale);
                    BinaryPrimitives.WriteInt64BigEndian(buf, v.Integer);
                    stream.Write(buf);
                    BinaryPrimitives.WriteUInt64BigEndian(buf, v.Bits);
                    stream.Write(buf);
                    break;
                case NativeKind.Text:
                    if (v.Text is null)
                    {
                        BinaryPrimitives.WriteInt32BigEndian(buf, -1);
                        stream.Write(buf[..4]);
                    }
                    else
                    {
                        // Write exact UTF-16 LE code units without replacement so unpaired surrogates stay distinct (II-15 §§5, 13).
                        BinaryPrimitives.WriteInt32BigEndian(buf, v.Text.Length * 2);
                        stream.Write(buf[..4]);
                        foreach (char ch in v.Text)
                        {
                            BinaryPrimitives.WriteUInt16LittleEndian(buf, ch);
                            stream.Write(buf[..2]);
                        }
                    }
                    break;
                case NativeKind.ExtendedDateTime:
                    if (v.Bytes is { Length: ExtendedDateTimeCodec.PayloadBytes } dt2Bytes && ExtendedDateTimeCodec.TryDecode(dt2Bytes, out ExtendedDateTimeValue dt2))
                    {
                        stream.WriteByte(1);
                        BinaryPrimitives.WriteInt64BigEndian(buf, dt2.Days);
                        stream.Write(buf);
                        BinaryPrimitives.WriteInt64BigEndian(buf, dt2.Ticks100ns);
                        stream.Write(buf);
                    }
                    else
                    {
                        stream.WriteByte(0);
                        WriteBytes(stream, v.Bytes, buf);
                    }
                    break;
                case NativeKind.Binary:
                case NativeKind.LongBinary:
                case NativeKind.Guid:
                    WriteBytes(stream, v.Bytes, buf);
                    break;
                case NativeKind.Failed:
                    byte[] failBytes = Encoding.UTF8.GetBytes(v.Failure ?? "");
                    BinaryPrimitives.WriteInt32BigEndian(buf, failBytes.Length);
                    stream.Write(buf[..4]);
                    stream.Write(failBytes);
                    break;
                default:
                    throw new UnreachableException($"Unhandled NativeKind '{v.Kind}'.");
            }
        }
        return stream.ToArray();
    }

    private static bool TryCanonicalizeCompressedAttachmentFileData(
        NativeValue v,
        out uint uncompressedLength,
        out byte[]? decompressed)
    {
        uncompressedLength = 0;
        decompressed = null;
        if (v.Kind != NativeKind.LongBinary || v.Bytes is not { Length: >= 14 } raw)
        {
            return false;
        }
        return AttachmentBlobCodec.TryDecodeCompressedExact(raw, out uncompressedLength, out decompressed);
    }

    private static void WriteBytes(MemoryStream stream, byte[]? bytes, Span<byte> buf)
    {
        if (bytes is null)
        {
            BinaryPrimitives.WriteInt32BigEndian(buf, -1);
            stream.Write(buf[..4]);
            return;
        }
        BinaryPrimitives.WriteInt32BigEndian(buf, bytes.Length);
        stream.Write(buf[..4]);
        stream.Write(bytes);
    }

    private static Dictionary<TKey, TVal> ToSafeLookup<TSource, TKey, TVal>(
        IEnumerable<TSource> items,
        Func<TSource, TKey> keySelector,
        Func<TSource, TVal> valueSelector,
        IEqualityComparer<TKey>? comparer = null)
        where TKey : notnull
    {
        var map = new Dictionary<TKey, TVal>(comparer);
        foreach (TSource item in items)
        {
            map.TryAdd(keySelector(item), valueSelector(item));
        }
        return map;
    }

    private static Dictionary<TKey, TSource> ToSafeLookup<TSource, TKey>(
        IEnumerable<TSource> items,
        Func<TSource, TKey> keySelector,
        IEqualityComparer<TKey>? comparer = null,
        Action<TSource>? onDuplicate = null)
        where TKey : notnull
    {
        var map = new Dictionary<TKey, TSource>(comparer);
        foreach (TSource item in items)
        {
            if (!map.TryAdd(keySelector(item), item))
            {
                onDuplicate?.Invoke(item);
            }
        }
        return map;
    }

    private static string RenderRow(IReadOnlyList<ColumnDescriptor> columns, NativeValue[] values)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < Math.Min(columns.Count, values.Length); i++)
        {
            if (i > 0)
            {
                sb.Append(", ");
            }
            sb.Append(columns[i].Name).Append('=').Append(values[i]);
        }
        return sb.ToString();
    }

    private static bool TryDetectAceNewPasswordStaleOwnerDelta(
        NativeImageReport report,
        List<(int Id, int ParentId, string RawName, string CanonicalName, short Type, NativeValue OwnerValue, byte[]? UnmaskedOwner2)> rows,
        int rootContainerId,
        int tablesContainerId,
        int databasesContainerId,
        out byte delta0,
        out byte delta1)
    {
        delta0 = 0;
        delta1 = 0;
        if (report.Profile is not { IsAce: true } || report.SidKeystream is not { Length: 2 })
        {
            return false;
        }

        bool hasNullComplexCols = false;
        byte[]? tables = null, databases = null, relationships = null, msysAces = null;
        byte[]? msysObjects = null, msysQueries = null, msysRelationships = null, msysDb = null;

        foreach ((_, int parentId, string rawName, _, _, NativeValue ownerVal, byte[]? u2) in rows)
        {
            if (parentId == rootContainerId)
            {
                if (string.Equals(rawName, "Tables", StringComparison.OrdinalIgnoreCase)) tables = u2;
                else if (string.Equals(rawName, "Databases", StringComparison.OrdinalIgnoreCase)) databases = u2;
                else if (string.Equals(rawName, "Relationships", StringComparison.OrdinalIgnoreCase)) relationships = u2;
            }
            else if (parentId == tablesContainerId)
            {
                if (string.Equals(rawName, "MSysACEs", StringComparison.OrdinalIgnoreCase)) msysAces = u2;
                else if (string.Equals(rawName, "MSysComplexColumns", StringComparison.OrdinalIgnoreCase) && ownerVal.Kind == NativeKind.Null) hasNullComplexCols = true;
                else if (string.Equals(rawName, "MSysObjects", StringComparison.OrdinalIgnoreCase)) msysObjects = u2;
                else if (string.Equals(rawName, "MSysQueries", StringComparison.OrdinalIgnoreCase)) msysQueries = u2;
                else if (string.Equals(rawName, "MSysRelationships", StringComparison.OrdinalIgnoreCase)) msysRelationships = u2;
            }
            else if (parentId == databasesContainerId)
            {
                if (string.Equals(rawName, "MSysDb", StringComparison.OrdinalIgnoreCase)) msysDb = u2;
            }
        }

        if (!hasNullComplexCols
            || !IsSid(tables, 0x02, 0x03)
            || !IsSid(databases, 0x02, 0x03)
            || !IsSid(relationships, 0x02, 0x03)
            || !IsSid(msysAces, 0x02, 0x03)
            || msysObjects is null
            || msysQueries is null
            || msysRelationships is null
            || msysDb is null)
        {
            return false;
        }

        byte d0 = (byte)(msysObjects[0] ^ 0x02);
        byte d1 = (byte)(msysObjects[1] ^ 0x03);
        if ((d0 | d1) == 0)
        {
            return false;
        }
        if ((byte)(msysQueries[0] ^ d0) != 0x02 || (byte)(msysQueries[1] ^ d1) != 0x03
            || (byte)(msysRelationships[0] ^ d0) != 0x02 || (byte)(msysRelationships[1] ^ d1) != 0x03
            || (byte)(msysDb[0] ^ d0) != 0x03 || (byte)(msysDb[1] ^ d1) != 0x01)
        {
            return false;
        }

        delta0 = d0;
        delta1 = d1;
        return true;
    }

    // Matches ACE 16's MSysObjects ParentIdName index order for ASCII and General-Legacy object names;
    // non-ASCII locale collations that order a custom name between MSysACEs and MSysComplexColumns are
    // outside the recorded ACE NewPassword corpus.
    private static bool IsAfterComplexColumnsInParentIdNameOrder(int parentId, string rawName, int tablesContainerId) =>
        parentId > tablesContainerId
        || (parentId == tablesContainerId && StringComparer.OrdinalIgnoreCase.Compare(rawName, "MSysComplexColumns") > 0);

    private static bool IsSid(byte[]? sid, byte b0, byte b1) =>
        sid is { Length: 2 } && sid[0] == b0 && sid[1] == b1;

    private static bool IsBuiltInSid(byte b0, byte b1) =>
        (b0 == 0x02 && b1 is 0x01 or 0x03 or 0x04)
        || (b0 == 0x03 && b1 == 0x01);
}
