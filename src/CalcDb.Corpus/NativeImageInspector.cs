using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using CalcDb.Catalog;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;

namespace CalcDb.Corpus;

/// <summary>The four structural verification views of II-15 §14 (F-193).</summary>
public enum StructuralView
{
    CatalogAndSchema = 1,
    LogicalRows = 2,
    BTreeIndexes = 3,
    AllocationAndOpaque = 4,
}

/// <summary>Whether a structural finding is a definite structural fault or an unmodelled/unresolved boundary.</summary>
public enum StructuralSeverity
{
    Fault,
    Unresolved,
}

/// <summary>One finding from standalone inspection or structural image comparison (II-15 §14).</summary>
public sealed record StructuralFinding(
    StructuralView View,
    string Code,
    string Path,
    string Message,
    string? Expected = null,
    string? Actual = null,
    StructuralSeverity Severity = StructuralSeverity.Fault);

/// <summary>One decoded logical row of a table with its physical root and exact column values.</summary>
public sealed record InspectedRow(RowId Root, NativeValue[] Values);

/// <summary>One inspected table (system or user): its catalog entry, bound TableDef, properties, and decoded rows.</summary>
public sealed record InspectedTable(
    CatalogEntry Entry,
    TableDefinition Definition,
    PropertyBlob? Properties,
    IReadOnlyList<InspectedRow> Rows,
    bool IsSystemTable);

/// <summary>
/// One inspected linked table (<c>MSysObjects.Type == 4</c> ODBC or <c>Type == 6</c> Access/ISAM) in the Tables
/// container (II-15 §14, F-193).
/// </summary>
public sealed record InspectedLinkedTable(
    CatalogEntry Entry,
    string? Connect,
    string? Database,
    string? ForeignName,
    PropertyBlob? Properties);

/// <summary>Options controlling standalone 4-view verification (<see cref="NativeImageInspector.VerifyStandalone"/>).</summary>
public sealed record NativeImageInspectionOptions(
    bool RequireExactTableDefRowCount = false,
    bool AllowDeferredGlobalFreeOnOpenDatabase = false,
    IReadOnlyList<string>? Passwords = null)
{
    public static NativeImageInspectionOptions Default { get; } = new();

    public static NativeImageInspectionOptions Strict { get; } = new(RequireExactTableDefRowCount: true);
}

/// <summary>The complete 4-view standalone verification result for a Jet 4 / ACE database image (II-15 §14).</summary>
public sealed record NativeImageReport
{
    public required ProfileRefusal ProfileRefusal { get; init; }
    public FileProfile? Profile { get; init; }
    public required long Length { get; init; }
    public required int PageCount { get; init; }
    public TextSortOrder? SortOrder { get; init; }
    public ushort? CodePage { get; init; }
    public byte[]? SidKeystream { get; init; }
    public PropertyBlob? DatabaseProperties { get; init; }
    public IReadOnlyList<InspectedTable> SystemTables { get; init; } = [];
    public IReadOnlyList<InspectedTable> UserTables { get; init; } = [];
    public IReadOnlyList<InspectedLinkedTable> LinkedTables { get; init; } = [];
    public IReadOnlyList<SavedQuery> Queries { get; init; } = [];
    public IReadOnlyList<Relationship> Relationships { get; init; } = [];
    public IReadOnlyList<CheckConstraintCatalogEntry> CheckConstraints { get; init; } = [];
    public IReadOnlyList<StructuralFinding> Findings { get; init; } = [];
    public IReadOnlyList<string> Notes { get; init; } = [];

    public IEnumerable<StructuralFinding> Faults => Findings.Where(f => f.Severity == StructuralSeverity.Fault);

    public IEnumerable<StructuralFinding> Unresolved => Findings.Where(f => f.Severity == StructuralSeverity.Unresolved);

    public bool IsValid => Findings.Count == 0;
}

/// <summary>
/// Standalone 4-view structural inspector for Jet 4 MDB and ACE ACCDB images (II-15 §14, F-193), reusing
/// <see cref="CalcDb.Format"/>, <see cref="CalcDb.Storage"/>, <see cref="CalcDb.Isam"/>, and <see cref="CalcDb.Catalog"/>.
/// Never modifies the input image.
/// </summary>
public static class NativeImageInspector
{
    private const long MaxLongValueBudget = FieldDecoder.DefaultLongValueBudget;
    private const int MaxTableDefPages = 64;
    private const uint MSysObjectsPage = 2;
    private const int MSysDbId = 0x10000000;

    // Decoded page-0 header bytes [0x18..0x3C) observed constant in Jet 4 and ACE images (DatabaseHeaderEncoder).
    private static readonly (int Offset, byte Value)[] HeaderVersionInvariants =
    [
        (0x0019, 0x01),
        (0x001C, 0x01),
        (0x001D, 0x01),
        (0x0020, 0x02),
        (0x0024, 0x03),
        (0x0028, 0x04),
        (0x002C, 0x05),
    ];

    public static NativeImageReport VerifyStandalone(
        ReadOnlyMemory<byte> imageBytes,
        FormatDescriptor? descriptor = null,
        NativeImageInspectionOptions? options = null)
    {
        FormatDescriptor d = descriptor ?? FormatDescriptor.Jet4Family;
        NativeImageInspectionOptions opts = options ?? NativeImageInspectionOptions.Default;
        ReadOnlySpan<byte> bytes = imageBytes.Span;
        var findings = new List<StructuralFinding>();
        var notes = new List<string>();
        int minHeaderBytes = Math.Max(d.Header.MaskStart + d.Header.MaskLength, DatabaseHeaderEncoder.PasswordOffset + DatabaseHeaderEncoder.PasswordBytes);
        if (d.PageSize <= 0 || d.PageSize < minHeaderBytes)
        {
            findings.Add(new StructuralFinding(
                StructuralView.AllocationAndOpaque,
                "OpaqueHeaderInvalidExtent",
                "file",
                $"Format descriptor page size {d.PageSize} is invalid (must be at least {minHeaderBytes} bytes)."));
            return new NativeImageReport
            {
                ProfileRefusal = ProfileRefusal.TooShort,
                Length = bytes.Length,
                PageCount = 0,
                Findings = findings,
            };
        }

        int pageCount = bytes.Length / d.PageSize;

        // View 4 (prefix): File extent and page-0 header / opaque signature invariants.
        if (bytes.Length < d.PageSize || bytes.Length % d.PageSize != 0)
        {
            findings.Add(new StructuralFinding(
                StructuralView.AllocationAndOpaque,
                "OpaqueHeaderInvalidExtent",
                "file",
                $"Database length {bytes.Length} is {(bytes.Length < d.PageSize ? $"shorter than one {d.PageSize}-byte page" : $"not a multiple of {d.PageSize} (trailing {bytes.Length % d.PageSize} bytes)")}."));

            ProfileRefusal partialRefusal = ProfileRefusal.TooShort;
            if (bytes.Length >= 8 && bytes.Slice(0, 8).SequenceEqual((ReadOnlySpan<byte>)[0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1]))
            {
                findings.Add(new StructuralFinding(
                    StructuralView.AllocationAndOpaque,
                    "NotModelled.Encryption",
                    "page[0]",
                    "CFBF-encrypted ACCDB container is not plaintext.",
                    Severity: StructuralSeverity.Unresolved));
                partialRefusal = ProfileRefusal.BadMagic;
            }
            else if (bytes.Length >= ProfileSelector.MinimumPrefix)
            {
                ProfileRefusal probedRefusal = ProfileSelector.Select(bytes[..Math.Min(bytes.Length, d.PageSize)], out _, d);
                if (probedRefusal != ProfileRefusal.None)
                {
                    partialRefusal = probedRefusal;
                    findings.Add(new StructuralFinding(
                        StructuralView.AllocationAndOpaque,
                        "OpaqueHeaderProfileRefused",
                        "page[0]",
                        $"Database header profile refused: {probedRefusal}.",
                        Expected: "Jet4/Ace2007/Ace2010/Ace2016/Ace2019",
                        Actual: probedRefusal.ToString()));
                }
            }

            return new NativeImageReport
            {
                ProfileRefusal = partialRefusal,
                Length = bytes.Length,
                PageCount = pageCount,
                Findings = findings,
            };
        }

        ReadOnlySpan<byte> page0 = bytes[..d.PageSize];
        // CFBF-wrapped encrypted Office/ACE container (D0 CF 11 E0 A1 B1 1A E1) is outside plaintext scope.
        if (page0.Slice(0, 8).SequenceEqual((ReadOnlySpan<byte>)[0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1]))
        {
            findings.Add(new StructuralFinding(
                StructuralView.AllocationAndOpaque,
                "NotModelled.Encryption",
                "page[0]",
                "CFBF-encrypted ACCDB container is not plaintext.",
                Severity: StructuralSeverity.Unresolved));
            return new NativeImageReport
            {
                ProfileRefusal = ProfileRefusal.BadMagic,
                Length = bytes.Length,
                PageCount = pageCount,
                Findings = findings,
            };
        }

        ProfileRefusal refusal = ProfileSelector.Select(page0, out FileProfile? profile, d);
        if (refusal != ProfileRefusal.None || profile is null)
        {
            findings.Add(new StructuralFinding(
                StructuralView.AllocationAndOpaque,
                "OpaqueHeaderProfileRefused",
                "page[0]",
                $"Database header profile refused: {refusal}.",
                Expected: "Jet4/Ace2007/Ace2010/Ace2016/Ace2019",
                Actual: refusal.ToString()));
            return new NativeImageReport
            {
                ProfileRefusal = refusal,
                Length = bytes.Length,
                PageCount = pageCount,
                Findings = findings,
            };
        }

        bool authenticatedProtection = false;
        if (DatabaseProtection.Inspect(page0, d) is { } protInfo
            && protInfo.Kind is DatabaseProtectionKind.Jet4PasswordOnly or DatabaseProtectionKind.Jet4Encrypted or DatabaseProtectionKind.AccdbAgileEncrypted)
        {
            IFormatPageCipher? authenticatedCipher = null;
            // BUG-CRB-022: passwordless Jet 4 dbEncrypt (Option=66) has Jet4Encrypted with RequiresPassword == false;
            // authenticate with suppliedPassword: null even when opts.Passwords is null/empty or [""].
            if (protInfo.Kind == DatabaseProtectionKind.Jet4Encrypted && !protInfo.RequiresPassword)
            {
                if (DatabaseProtection.TryAuthenticate(page0, suppliedPassword: null, out _, out IFormatPageCipher cipher, out _, d))
                {
                    authenticatedCipher = cipher;
                }
            }
            else if (protInfo.RequiresPassword && opts.Passwords is { Count: > 0 } candidatePasswords)
            {
                foreach (string pwd in candidatePasswords)
                {
                    if (string.IsNullOrEmpty(pwd))
                    {
                        continue;
                    }
                    if (DatabaseProtection.TryAuthenticate(page0, pwd, out _, out IFormatPageCipher cipher, out _, d))
                    {
                        authenticatedCipher = cipher;
                        break;
                    }
                }
            }

            if (authenticatedCipher is not null)
            {
                authenticatedProtection = true;
                if (authenticatedCipher.Transforms(1))
                {
                    byte[] decrypted = imageBytes.ToArray();
                    for (int p = 1; p < pageCount; p++)
                    {
                        long off = (long)p * d.PageSize;
                        authenticatedCipher.Decode((uint)p, bytes.Slice(checked((int)off), d.PageSize), decrypted.AsSpan(checked((int)off), d.PageSize));
                    }
                    imageBytes = decrypted;
                    bytes = decrypted;
                    page0 = bytes[..d.PageSize];
                }
                notes.Add($"decrypted-image ({protInfo.Kind})");
            }
        }

        var image = new ImagePageSource(imageBytes, d.PageSize);
        var cache = new PageCache(image, 1, d.PageSize, Math.Max(64, Math.Min(pageCount + 8, 2048)));
        var source = new PageSource(cache);

        // View 1: Catalog bootstrap runs before page-1 map parsing so encrypted/non-plaintext pages resolve as NotModelled.Encryption (Unresolved), never a false AllocationGlobalMapInvalidPage Fault.
        CatalogSnapshot? catalog = CatalogBootstrap.Open(cache, d, (ulong)pageCount, out CatalogFailure? catalogFailure, readProperties: true);
        if (catalog is null)
        {
            VerifyPage0HeaderMeta(page0, d, out TextSortOrder earlySort, out ushort earlyCp, out bool hasPassword);
            bool isEncrypted = catalogFailure?.Kind == CatalogFailureKind.NotPlaintext || (hasPassword && !authenticatedProtection);
            findings.Add(new StructuralFinding(
                StructuralView.CatalogAndSchema,
                isEncrypted ? "NotModelled.Encryption" : "CatalogMalformed",
                "catalog",
                catalogFailure?.ToString() ?? "Failed to open catalog.",
                Severity: isEncrypted ? StructuralSeverity.Unresolved : StructuralSeverity.Fault));
            return new NativeImageReport
            {
                ProfileRefusal = refusal,
                Profile = profile,
                Length = bytes.Length,
                PageCount = pageCount,
                SortOrder = earlySort,
                CodePage = earlyCp,
                Findings = findings,
            };
        }

        VerifyPage0OpaqueRegions(page0, d, findings, authenticatedProtection, out TextSortOrder sortOrder, out ushort codePage, out _, out byte[]? sidKeystream);

        // View 4: Global usage map on page 1.
        var pageOwnership = new OwnershipTracker(pageCount);
        var verifiedSlotPages = new HashSet<uint>();
        pageOwnership.Claim(0, "page0:header");
        pageOwnership.ClaimMapContainer(1, "page1:global-usage-map", findings);

        HashSet<uint> globalFreePages = VerifyGlobalUsageMap(bytes, source, d, pageCount, pageOwnership, verifiedSlotPages, findings);

        foreach (string anomaly in catalog.Anomalies)
        {
            findings.Add(new StructuralFinding(
                StructuralView.CatalogAndSchema,
                "CatalogAnomaly",
                "MSysObjects",
                anomaly));
        }

        PropertyBlob? dbProperties = null;
        if (catalog.ById(MSysDbId) is { Kind: LookupKind.Unique } dbLookup && dbLookup.Single.Properties is { Length: > 0 } dbPropBytes)
        {
            dbProperties = PropertyBlob.Read(dbPropBytes, out string? dbPropFail);
            if (dbProperties is null)
            {
                findings.Add(new StructuralFinding(
                    StructuralView.CatalogAndSchema,
                    "CatalogInvalidPropertyBlob",
                    "MSysDb.LvProp",
                    dbPropFail ?? "Invalid database property blob."));
            }
        }

        foreach (CatalogEntry entry in catalog.Entries)
        {
            if (entry.Properties is { Length: > 0 } rawProp && PropertyBlob.Read(rawProp, out string? propFail) is null)
            {
                findings.Add(new StructuralFinding(
                    StructuralView.CatalogAndSchema,
                    "CatalogInvalidPropertyBlob",
                    $"MSysObjects[{entry.Id}:{entry.Name}].LvProp",
                    propFail ?? "Invalid property blob."));
            }
        }

        IReadOnlyList<SavedQuery> queries = [];
        QueryCatalog? queryCatalog = QueryCatalog.Read(cache, d, catalog, (ulong)pageCount, out string? queryFail, includeInternalHelpers: true);
        if (queryCatalog is null)
        {
            findings.Add(new StructuralFinding(
                StructuralView.CatalogAndSchema,
                "CatalogQueryMalformed",
                "MSysQueries",
                queryFail ?? "Failed to read saved queries."));
        }
        else
        {
            queries = queryCatalog.Queries;
            foreach (SavedQuery sq in queries)
            {
                if (sq.OrderingFailure is { } ordFail)
                {
                    findings.Add(new StructuralFinding(
                        StructuralView.CatalogAndSchema,
                        "CatalogQueryMalformed",
                        $"query[{sq.Name}]",
                        $"Saved query '{sq.Name}' has invalid MSysQueries ordering: {ordFail}"));
                }
            }
            if (queryCatalog.Orphans.Count > 0)
            {
                findings.Add(new StructuralFinding(
                    StructuralView.CatalogAndSchema,
                    "CatalogQueryOrphans",
                    "MSysQueries",
                    $"{queryCatalog.Orphans.Count} orphan MSysQueries role row(s) with no matching MSysObjects query."));
            }
        }

        IReadOnlyList<Relationship> relationships = [];
        IReadOnlyList<Relationship>? rels = RelationshipCatalog.Read(cache, d, catalog, (ulong)pageCount, out string? relFail);
        if (rels is null)
        {
            findings.Add(new StructuralFinding(
                StructuralView.CatalogAndSchema,
                "CatalogRelationshipMalformed",
                "MSysRelationships",
                relFail ?? "Failed to read relationships."));
        }
        else
        {
            relationships = rels;
        }

        IReadOnlyList<CheckConstraintCatalogEntry> checkConstraints = [];
        IReadOnlyList<CheckConstraintCatalogEntry>? checks = CheckConstraintCatalog.Read(cache, d, catalog, (ulong)pageCount, out string? checkFail);
        if (checks is null)
        {
            findings.Add(new StructuralFinding(
                StructuralView.CatalogAndSchema,
                "CatalogCheckConstraintMalformed",
                "MSysObjects.CheckConstraints",
                checkFail ?? "Failed to read SQL CHECK constraints."));
        }
        else
        {
            checkConstraints = checks;
        }

        List<InspectedLinkedTable> linkedTables = ReadLinkedTables(source, d, catalog, findings);

        // Decode every local table (system and user) and run Views 1, 2, 3, and 4 on each.
        var systemTables = new List<InspectedTable>();
        var userTables = new List<InspectedTable>();
        var liveTableOwners = new HashSet<uint>();
        var objectFreePages = new HashSet<uint>();

        foreach (CatalogEntry entry in catalog.LocalTables(d))
        {
            string tablePath = $"table[{entry.Name}]";
            if (entry.Id <= 0 || entry.Id >= pageCount)
            {
                findings.Add(new StructuralFinding(
                    StructuralView.CatalogAndSchema,
                    "SchemaTableDefOutOfRange",
                    tablePath,
                    $"TableDef page {entry.Id} is outside [1, {pageCount})."));
                continue;
            }

            uint tdefPage = (uint)entry.Id;
            TableDefSegmentView? segView = TableDefSegmentView.Open(
                tdefPage,
                p => p < (uint)pageCount ? imageBytes.Slice((int)(p * (long)d.PageSize), d.PageSize) : null,
                d,
                MaxTableDefPages,
                out string? segFail);
            if (segView is null)
            {
                findings.Add(new StructuralFinding(
                    StructuralView.CatalogAndSchema,
                    "SchemaTableDefMalformed",
                    tablePath,
                    $"TableDef stream at page {tdefPage}: {segFail}"));
                continue;
            }

            TableDefinition? rawTable = TableDefDecoder.Decode(segView, tdefPage, d, out string? decFail);
            if (rawTable is null)
            {
                findings.Add(new StructuralFinding(
                    StructuralView.CatalogAndSchema,
                    "SchemaTableDefMalformed",
                    tablePath,
                    $"TableDef decode at page {tdefPage}: {decFail}"));
                continue;
            }

            PropertyBlob? tableProps = entry.Properties is { Length: > 0 } tb ? PropertyBlob.Read(tb, out _) : null;
            TableDefinition table = ScalarCodecs.BindCalculatedResults(rawTable, tableProps, d.Payload);
            bool isSystem = IsBuiltInSystemTable(entry, table);
            liveTableOwners.Add(table.FirstPage);

            foreach (StreamSegment seg in table.Segments)
            {
                pageOwnership.Claim(seg.Page, $"tdef:{entry.Name}");
            }

            VerifyTableSchema(table, entry.Name, findings);

            // View 4: Verify table OwnedMap, FreeMap, and LVAL maps + data page free-space invariants.
            (HashSet<uint> tableDataOwned, Dictionary<int, HashSet<uint>> lvalOwnedByCol) = VerifyTableAndLvalMaps(
                bytes, source, d, pageCount, table, entry.Name, pageOwnership, verifiedSlotPages, objectFreePages, findings);

            // View 2: Scan & decode logical rows, verify overflow & LVAL locators.
            List<InspectedRow> decodedRows = VerifyTableRowsAndLongValues(
                bytes, source, d, pageCount, table, entry.Name, tableDataOwned, lvalOwnedByCol, globalFreePages, pageOwnership, verifiedSlotPages, findings, opts, notes);

            // View 3: Verify every B-tree index on this table.
            VerifyTableIndexes(
                bytes, source, d, profile.Format, pageCount, table, entry.Name, decodedRows, pageOwnership, verifiedSlotPages, findings);

            var inspected = new InspectedTable(entry, table, tableProps, decodedRows, isSystem);
            if (isSystem)
            {
                systemTables.Add(inspected);
            }
            else
            {
                userTables.Add(inspected);
            }
        }

        // View 4: Reconcile page ownership, global free map, and all data/LVAL/map page headers.
        ReconcileAllocationAndFreeSpace(bytes, d, pageCount, globalFreePages, pageOwnership, liveTableOwners, objectFreePages, opts, findings, notes);

        return new NativeImageReport
        {
            ProfileRefusal = refusal,
            Profile = profile,
            Length = bytes.Length,
            PageCount = pageCount,
            SortOrder = sortOrder,
            CodePage = codePage,
            SidKeystream = sidKeystream,
            DatabaseProperties = dbProperties,
            SystemTables = systemTables,
            UserTables = userTables,
            LinkedTables = linkedTables,
            Queries = queries,
            Relationships = relationships,
            CheckConstraints = checkConstraints,
            Findings = findings,
            Notes = notes,
        };
    }

    private static bool IsBuiltInSystemTable(CatalogEntry entry, TableDefinition table)
    {
        if (entry.Name.Equals("MSysObjects", StringComparison.OrdinalIgnoreCase)
            || entry.Name.Equals("MSysACEs", StringComparison.OrdinalIgnoreCase)
            || entry.Name.Equals("MSysQueries", StringComparison.OrdinalIgnoreCase)
            || entry.Name.Equals("MSysRelationships", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        // ACCDB built-in complex system tables (TableType 0x4E, Flags has dbSystemObject 0x80000000;
        // MSysComplexColumns + MSysComplexType_*). MSysComplexColumns is compared explicitly in NativeImageComparison.
        if (entry.Name.StartsWith("MSysComplex", StringComparison.OrdinalIgnoreCase)
            && (entry.Flags & unchecked((int)0x80000000)) != 0)
        {
            return true;
        }
        // Other Access internal system tables (TableType 0x53 'S' with dbSystemObject flag).
        // Non-core MSys* tables with TableType == 0x4E (such as MSysCompactError / MSysCompactErrors or user-created
        // MSys* tables) stay in UserTables so schema and logical row multisets are strictly compared (II-15 §14).
        return table.TableType == 0x53
            && entry.Name.StartsWith("MSys", StringComparison.OrdinalIgnoreCase)
            && (entry.Flags & unchecked((int)0x80000000)) != 0;
    }

    private static List<InspectedLinkedTable> ReadLinkedTables(
        PageSource source,
        FormatDescriptor d,
        CatalogSnapshot catalog,
        List<StructuralFinding> findings)
    {
        var linked = new List<InspectedLinkedTable>();
        if (catalog.TablesContainer is not int tablesContainer)
        {
            return linked;
        }

        TableDefinition objectTable = catalog.ObjectTable;
        ColumnDescriptor? connectCol = objectTable.Columns.SingleOrDefault(c => c.Name == "Connect" && c.TypeCode == NativeTypes.Memo);
        ColumnDescriptor? databaseCol = objectTable.Columns.SingleOrDefault(c => c.Name == "Database" && c.TypeCode == NativeTypes.Memo);
        ColumnDescriptor? foreignNameCol = objectTable.Columns.SingleOrDefault(c => c.Name == "ForeignName" && c.TypeCode == NativeTypes.Text);

        foreach (CatalogEntry entry in catalog.Entries)
        {
            if (entry.ParentId != tablesContainer || entry.Type is not (4 or 6))
            {
                continue;
            }

            string? connect = entry.Connect;
            string? database = entry.Database;
            string? foreignName = entry.ForeignName;

            // CatalogBootstrap.Open currently populates Connect, Database, and ForeignName only for Type == 6;
            // decode them directly from MSysObjects for Type == 4 (ODBC linked tables) as well.
            if (entry.Type == 4)
            {
                using RowView? row = RowResolver.Resolve(source, d, entry.Root, out TraversalFailure? rowFail);
                if (row is not { } resolvedRow || rowFail is not null)
                {
                    findings.Add(new StructuralFinding(
                        StructuralView.CatalogAndSchema,
                        "CatalogLinkedTableMalformed",
                        $"linkedTable[{entry.Name}]",
                        $"Failed to resolve MSysObjects row {entry.Root} for ODBC linked table '{entry.Name}': {rowFail?.Predicate ?? "row deleted or missing"}."));
                    continue;
                }
                if (!TryReadLinkedField(resolvedRow, objectTable, connectCol, source, d, entry.Name, "Connect", findings, out connect)
                    || !TryReadLinkedField(resolvedRow, objectTable, databaseCol, source, d, entry.Name, "Database", findings, out database)
                    || !TryReadLinkedField(resolvedRow, objectTable, foreignNameCol, source, d, entry.Name, "ForeignName", findings, out foreignName))
                {
                    continue;
                }
            }

            PropertyBlob? props = entry.Properties is { Length: > 0 } rawProp ? PropertyBlob.Read(rawProp, out _) : null;
            linked.Add(new InspectedLinkedTable(entry, connect, database, foreignName, props));
        }

        return linked;
    }

    private static bool TryReadLinkedField(
        RowView row,
        TableDefinition objectTable,
        ColumnDescriptor? column,
        PageSource source,
        FormatDescriptor d,
        string tableName,
        string columnName,
        List<StructuralFinding> findings,
        out string? value)
    {
        value = null;
        if (column is null)
        {
            return true;
        }
        NativeValue decoded = FieldDecoder.Read(row, objectTable, column, source, d);
        if (decoded.Kind == NativeKind.Failed)
        {
            findings.Add(new StructuralFinding(
                StructuralView.CatalogAndSchema,
                "CatalogLinkedTableMalformed",
                $"linkedTable[{tableName}].{columnName}",
                $"Failed to read MSysObjects.{columnName} for linked table '{tableName}': {decoded.Failure}"));
            return false;
        }
        value = decoded.Kind == NativeKind.Text ? decoded.Text : null;
        return true;
    }

    private static void VerifyPage0HeaderMeta(
        ReadOnlySpan<byte> page0,
        FormatDescriptor d,
        out TextSortOrder sortOrder,
        out ushort codePage,
        out bool hasNonEmptyPassword)
    {
        try
        {
            byte[] decoded = HeaderMask.Decode(page0, d);
            sortOrder = TextSortOrder.Read(decoded, d.Header);
            codePage = BinaryPrimitives.ReadUInt16LittleEndian(decoded.AsSpan(DatabaseHeaderEncoder.CodePageOffset));
            hasNonEmptyPassword = CheckNonEmptyHeaderPassword(decoded);
        }
        catch (FormatViolationException)
        {
            sortOrder = default;
            codePage = 0;
            hasNonEmptyPassword = false;
        }
    }

    private static bool CheckNonEmptyHeaderPassword(ReadOnlySpan<byte> decodedHeader)
    {
        ulong dateBits = BinaryPrimitives.ReadUInt64LittleEndian(decodedHeader[DatabaseHeaderEncoder.CreationDateOffset..]);
        double dateVal = BitConverter.UInt64BitsToDouble(dateBits);
        if (!double.IsFinite(dateVal) || dateVal < int.MinValue || dateVal > int.MaxValue)
        {
            return false;
        }
        uint creationDay = unchecked((uint)(int)dateVal);
        Span<byte> dayMask = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(dayMask, creationDay);
        for (int i = 0; i < DatabaseHeaderEncoder.PasswordBytes; i++)
        {
            if ((decodedHeader[DatabaseHeaderEncoder.PasswordOffset + i] ^ dayMask[i & 3]) != 0)
            {
                return true;
            }
        }
        return false;
    }

    private static void VerifyPage0OpaqueRegions(
        ReadOnlySpan<byte> page0,
        FormatDescriptor d,
        List<StructuralFinding> findings,
        bool allowAuthenticatedHeaderPassword,
        out TextSortOrder sortOrder,
        out ushort codePage,
        out bool hasNonEmptyPassword,
        out byte[]? sidKeystream)
    {
        sidKeystream = null;
        // Unmasked reserved bytes between version byte (0x14) and MaskStart (0x18).
        // Ace2010+ (version >= 0x03) sets 0x15 = 0x01 after Agile encryption (kept after clear/compact, evidence/r-q64-ready-gate/database-newpassword-and-encryption-accdb-mdb).
        int reservedStart = d.Header.Version.Offset + d.Header.Version.Width;
        bool isAce2010Plus = page0[d.Header.Version.Offset] >= 0x03;
        for (int off = reservedStart; off < d.Header.MaskStart; off++)
        {
            bool ok = off == reservedStart && isAce2010Plus
                ? page0[off] is 0x00 or 0x01
                : page0[off] == 0x00;
            if (!ok)
            {
                findings.Add(new StructuralFinding(
                    StructuralView.AllocationAndOpaque,
                    "OpaqueHeaderReservedPrefixNonZero",
                    $"page[0]@0x{off:X4}",
                    $"Unmasked header reserved byte at 0x{off:X4} is 0x{page0[off]:X2}, expected {(off == reservedStart && isAce2010Plus ? "0x00 or 0x01" : "0x00")}.",
                    Expected: off == reservedStart && isAce2010Plus ? "00|01" : "00",
                    Actual: page0[off].ToString("X2", CultureInfo.InvariantCulture)));
                break;
            }
        }

        byte[] decoded;
        try
        {
            decoded = HeaderMask.Decode(page0, d);
            sortOrder = TextSortOrder.Read(decoded, d.Header);
        }
        catch (FormatViolationException ex)
        {
            sortOrder = default;
            codePage = 0;
            hasNonEmptyPassword = false;
            findings.Add(new StructuralFinding(
                StructuralView.AllocationAndOpaque,
                "OpaqueHeaderProfileRefused",
                "page[0]",
                $"Database header could not be decoded: {ex.Message}"));
            return;
        }
        codePage = BinaryPrimitives.ReadUInt16LittleEndian(decoded.AsSpan(DatabaseHeaderEncoder.CodePageOffset));
        hasNonEmptyPassword = CheckNonEmptyHeaderPassword(decoded);
        // Creation DATE at decoded 0x72..0x7A must be finite; also used to derive the SID RC4 keystream.
        double creationDate = BitConverter.UInt64BitsToDouble(BinaryPrimitives.ReadUInt64LittleEndian(decoded.AsSpan(DatabaseHeaderEncoder.CreationDateOffset)));
        bool validCreationDate = double.IsFinite(creationDate) && creationDate >= int.MinValue && creationDate <= int.MaxValue;
        if (validCreationDate)
        {
            byte[] ks = new byte[2];
            DatabaseHeaderEncoder.DeriveSidKeystream(decoded, ks);
            sidKeystream = ks;
        }
        if (hasNonEmptyPassword && !allowAuthenticatedHeaderPassword)
        {
            findings.Add(new StructuralFinding(
                StructuralView.AllocationAndOpaque,
                "NotModelled.Encryption",
                "page[0]@0x0042",
                "Database has a non-empty header password (password/encryption is not modelled).",
                Severity: StructuralSeverity.Unresolved));
        }

        if (!validCreationDate)
        {
            findings.Add(new StructuralFinding(
                StructuralView.AllocationAndOpaque,
                "OpaqueHeaderInvalidCreationDate",
                "page[0]@0x0072",
                "Page 0 creation DATE is not a finite day number."));
        }

        // Decoded version invariants in [0x18..0x3C).
        foreach ((int offset, byte expected) in HeaderVersionInvariants)
        {
            if (decoded[offset] != expected)
            {
                findings.Add(new StructuralFinding(
                    StructuralView.AllocationAndOpaque,
                    "OpaqueHeaderVersionBytesMismatch",
                    $"page[0]@0x{offset:X4}",
                    $"Decoded page-0 header invariant at 0x{offset:X4} is 0x{decoded[offset]:X2}, expected 0x{expected:X2}.",
                    Expected: expected.ToString("X2", CultureInfo.InvariantCulture),
                    Actual: decoded[offset].ToString("X2", CultureInfo.InvariantCulture)));
                break;
            }
        }

        // Unmasked post-mask signature words [0x98..0x9A) = 0x0654 and [0x9C..0xA0) = "4.0\0".
        ushort postMask = BinaryPrimitives.ReadUInt16LittleEndian(page0[DatabaseHeaderEncoder.UnconfirmedPostMaskWordOffset..]);
        if (postMask != DatabaseHeaderEncoder.UnconfirmedPostMaskWord)
        {
            findings.Add(new StructuralFinding(
                StructuralView.AllocationAndOpaque,
                "OpaqueHeaderSignatureMismatch",
                $"page[0]@0x{DatabaseHeaderEncoder.UnconfirmedPostMaskWordOffset:X4}",
                $"Page-0 post-mask word is 0x{postMask:X4}, expected 0x{DatabaseHeaderEncoder.UnconfirmedPostMaskWord:X4}.",
                Expected: $"0x{DatabaseHeaderEncoder.UnconfirmedPostMaskWord:X4}",
                Actual: $"0x{postMask:X4}"));
        }

        if (!page0.Slice(DatabaseHeaderEncoder.FormatStringOffset, 4).SequenceEqual("4.0\0"u8))
        {
            findings.Add(new StructuralFinding(
                StructuralView.AllocationAndOpaque,
                "OpaqueHeaderSignatureMismatch",
                $"page[0]@0x{DatabaseHeaderEncoder.FormatStringOffset:X4}",
                "Page-0 format compatibility string at 0x009C is not \"4.0\\0\".",
                Expected: "342E3000 (4.0\\0)",
                Actual: Convert.ToHexString(page0.Slice(DatabaseHeaderEncoder.FormatStringOffset, 4))));
        }
    }

    private static HashSet<uint> VerifyGlobalUsageMap(
        ReadOnlySpan<byte> bytes,
        PageSource source,
        FormatDescriptor d,
        int pageCount,
        OwnershipTracker ownership,
        HashSet<uint> verifiedSlotPages,
        List<StructuralFinding> findings)
    {
        var freePages = new HashSet<uint>();
        ReadOnlySpan<byte> page1 = bytes.Slice(d.PageSize, d.PageSize);
        if (page1[d.DataPage.Kind.Offset] != 0x01 || DataPages.IsLvalPage(page1, d))
        {
            findings.Add(new StructuralFinding(
                StructuralView.AllocationAndOpaque,
                "AllocationGlobalMapInvalidPage",
                "page[1]",
                $"Global usage map page 1 has kind 0x{page1[d.DataPage.Kind.Offset]:X2} (expected 0x01 non-LVAL)."));
            return freePages;
        }

        if (verifiedSlotPages.Add(1))
        {
            VerifyDataPageHeaderAndSlots(page1, 1, d, findings, checkFreeGap: true);
        }

        var globalLocator = new RowLocator(d.Map.GlobalMapPage, d.Map.GlobalFreeSlot);
        IReadOnlyList<uint>? pages = ReadMapPagesAndBitmaps(
            bytes, source, d, pageCount, globalLocator, "global-free-map", allowBeyondEofBits: true,
            ownership, verifiedSlotPages, trackBitmapAsOwned: true, findings);

        if (pages is not null)
        {
            foreach (uint p in pages)
            {
                freePages.Add(p);
            }
        }

        return freePages;
    }

    private static void VerifyTableSchema(TableDefinition table, string tableName, List<StructuralFinding> findings)
    {
        var physColNums = new HashSet<int>();
        foreach (ColumnDescriptor col in table.Columns)
        {
            if (!physColNums.Add(col.PhysicalNumber))
            {
                findings.Add(new StructuralFinding(
                    StructuralView.CatalogAndSchema,
                    "SchemaDuplicatePhysicalColumn",
                    $"table[{tableName}].col[{col.Name}]",
                    $"Duplicate physical column number {col.PhysicalNumber}."));
            }
        }

        foreach (PhysicalIndex phys in table.PhysicalIndexes)
        {
            foreach (IndexColumn ixCol in phys.Columns)
            {
                if (!physColNums.Contains(ixCol.PhysicalNumber))
                {
                    findings.Add(new StructuralFinding(
                        StructuralView.CatalogAndSchema,
                        "SchemaIndexUnknownColumn",
                        $"table[{tableName}].physIndex[{phys.Number}]",
                        $"Physical index {phys.Number} references unknown physical column {ixCol.PhysicalNumber}."));
                }
            }
        }
    }

    private static (HashSet<uint> DataPages, Dictionary<int, HashSet<uint>> LvalPagesByCol) VerifyTableAndLvalMaps(
        ReadOnlySpan<byte> bytes,
        PageSource source,
        FormatDescriptor d,
        int pageCount,
        TableDefinition table,
        string tableName,
        OwnershipTracker ownership,
        HashSet<uint> verifiedSlotPages,
        HashSet<uint> objectFreePages,
        List<StructuralFinding> findings)
    {
        var ownedDataPages = new HashSet<uint>();
        var lvalOwnedByCol = new Dictionary<int, HashSet<uint>>();

        IReadOnlyList<uint>? dataPages = ReadMapPagesAndBitmaps(
            bytes, source, d, pageCount, table.OwnedMap, $"table[{tableName}].owned", allowBeyondEofBits: false,
            ownership, verifiedSlotPages, trackBitmapAsOwned: true, findings);
        if (dataPages is not null)
        {
            foreach (uint p in dataPages)
            {
                ownedDataPages.Add(p);
                ownership.Claim(p, $"data:{tableName}", findings, StructuralView.AllocationAndOpaque, $"table[{tableName}].owned");
            }
        }

        IReadOnlyList<uint>? freeDataPages = ReadMapPagesAndBitmaps(
            bytes, source, d, pageCount, table.FreeMap, $"table[{tableName}].free", allowBeyondEofBits: false,
            ownership, verifiedSlotPages, trackBitmapAsOwned: true, findings);
        if (freeDataPages is not null)
        {
            foreach (uint p in freeDataPages)
            {
                objectFreePages.Add(p);
                if (dataPages is not null && !ownedDataPages.Contains(p))
                {
                    findings.Add(new StructuralFinding(
                        StructuralView.AllocationAndOpaque,
                        "AllocationFreeNotOwned",
                        $"table[{tableName}].free",
                        $"Page {p} is marked in table '{tableName}' FreeMap but not in its OwnedMap."));
                }
            }
        }

        // Note: LVAL columns on the same table can share LVAL usage-map container pages and potentially LVAL pages,
        // but must never overlap another table's pages or data/index pages.
        var tableLvalPages = new HashSet<uint>();
        foreach (LvalColumnMapSpec lvalMap in table.LongValueMaps)
        {
            IReadOnlyList<uint>? lvalOwned = ReadMapPagesAndBitmaps(
                bytes, source, d, pageCount, lvalMap.OwnedMap, $"table[{tableName}].lval[{lvalMap.PhysicalNumber}].owned",
                allowBeyondEofBits: false, ownership, verifiedSlotPages, trackBitmapAsOwned: true, findings);
            var lvalOwnedSet = new HashSet<uint>();
            if (lvalOwned is not null)
            {
                foreach (uint p in lvalOwned)
                {
                    lvalOwnedSet.Add(p);
                    tableLvalPages.Add(p);
                    ReadOnlySpan<byte> page = bytes.Slice((int)(p * (long)d.PageSize), d.PageSize);
                    if (page[d.DataPage.Kind.Offset] != 0x01 || !DataPages.IsLvalPage(page, d))
                    {
                        findings.Add(new StructuralFinding(
                            StructuralView.AllocationAndOpaque,
                            "AllocationInvalidLvalPage",
                            $"table[{tableName}].lval[{lvalMap.PhysicalNumber}].page[{p}]",
                            $"Page {p} in LVAL OwnedMap is kind 0x{page[d.DataPage.Kind.Offset]:X2} (not a valid LVAL page)."));
                    }
                }
                if (!lvalOwnedByCol.TryAdd(lvalMap.PhysicalNumber, lvalOwnedSet))
                {
                    findings.Add(new StructuralFinding(
                        StructuralView.AllocationAndOpaque,
                        "AllocationDuplicateLvalMap",
                        $"table[{tableName}].lval[{lvalMap.PhysicalNumber}]",
                        $"Duplicate LVAL map declaration for physical column {lvalMap.PhysicalNumber} on '{tableName}'."));
                }
            }

            IReadOnlyList<uint>? lvalFree = ReadMapPagesAndBitmaps(
                bytes, source, d, pageCount, lvalMap.FreeMap, $"table[{tableName}].lval[{lvalMap.PhysicalNumber}].free",
                allowBeyondEofBits: false, ownership, verifiedSlotPages, trackBitmapAsOwned: true, findings);
            if (lvalFree is not null)
            {
                foreach (uint p in lvalFree)
                {
                    objectFreePages.Add(p);
                    if (lvalOwned is not null && !lvalOwnedSet.Contains(p))
                    {
                        findings.Add(new StructuralFinding(
                            StructuralView.AllocationAndOpaque,
                            "AllocationFreeNotOwned",
                            $"table[{tableName}].lval[{lvalMap.PhysicalNumber}].free",
                            $"Page {p} is marked in LVAL FreeMap of column {lvalMap.PhysicalNumber} on '{tableName}' but not in its OwnedMap."));
                    }
                }
            }
        }

        foreach (uint p in tableLvalPages)
        {
            ownership.Claim(p, $"lval:{tableName}", findings, StructuralView.AllocationAndOpaque, $"table[{tableName}].lval");
        }

        return (ownedDataPages, lvalOwnedByCol);
    }

    private static IReadOnlyList<uint>? ReadMapPagesAndBitmaps(
        ReadOnlySpan<byte> bytes,
        PageSource source,
        FormatDescriptor d,
        int pageCount,
        RowLocator mapLocator,
        string ownerTag,
        bool allowBeyondEofBits,
        OwnershipTracker ownership,
        HashSet<uint> verifiedSlotPages,
        bool trackBitmapAsOwned,
        List<StructuralFinding> findings)
    {
        if (mapLocator.Page == 0)
        {
            return [];
        }
        if (mapLocator.Page >= (uint)pageCount)
        {
            findings.Add(new StructuralFinding(
                StructuralView.AllocationAndOpaque,
                "AllocationMapPageOutOfRange",
                ownerTag,
                $"Map locator {mapLocator} points beyond the {pageCount}-page file."));
            return null;
        }

        ReadOnlySpan<byte> mapPage = bytes.Slice((int)(mapLocator.Page * (long)d.PageSize), d.PageSize);
        if (mapPage[d.DataPage.Kind.Offset] != 0x01 || DataPages.IsLvalPage(mapPage, d))
        {
            findings.Add(new StructuralFinding(
                StructuralView.AllocationAndOpaque,
                "AllocationInvalidMapPage",
                ownerTag,
                $"Map page {mapLocator.Page} has kind 0x{mapPage[d.DataPage.Kind.Offset]:X2} (expected 0x01 non-LVAL)."));
            return null;
        }

        // Multiple slots on a map page (page 1 or owner-0 usage map page) belong to that map container; record shared container.
        ownership.ClaimMapContainer(mapLocator.Page, $"map:{ownerTag}", findings);
        if (verifiedSlotPages.Add(mapLocator.Page))
        {
            VerifyDataPageHeaderAndSlots(mapPage, mapLocator.Page, d, findings, checkFreeGap: true);
        }

        SlotView? slot = DataPages.CheckedSlot(mapPage, mapLocator.Row, d, out string? slotFail);
        if (slot is not { } s)
        {
            findings.Add(new StructuralFinding(
                StructuralView.AllocationAndOpaque,
                "AllocationInvalidMapSlot",
                ownerTag,
                $"Map slot {mapLocator} invalid: {slotFail}."));
            return null;
        }
        if (s.Deleted || s.Overflow)
        {
            findings.Add(new StructuralFinding(
                StructuralView.AllocationAndOpaque,
                "AllocationInvalidMapSlot",
                ownerTag,
                $"Map slot {mapLocator} invalid: {(s.Deleted ? "deleted" : "overflow")}."));
            return null;
        }

        MapDeclaration? decl = MapDeclaration.Decode(mapPage.Slice(s.Start, s.Length), d, out string? declFail);
        if (decl is null)
        {
            findings.Add(new StructuralFinding(
                StructuralView.AllocationAndOpaque,
                "AllocationInvalidMapDeclaration",
                ownerTag,
                $"Map declaration at {mapLocator}: {declFail}"));
            return null;
        }

        if (decl.IsInline && !allowBeyondEofBits)
        {
            for (int bit = 0; bit < decl.InlineBitmap.Length * 8; bit++)
            {
                if ((decl.InlineBitmap[bit / 8] & (1 << (bit % 8))) != 0)
                {
                    ulong pageNum = (ulong)decl.InlineBase + (uint)bit;
                    if (pageNum >= (ulong)pageCount)
                    {
                        findings.Add(new StructuralFinding(
                            StructuralView.AllocationAndOpaque,
                            "AllocationPageOutOfRange",
                            ownerTag,
                            $"Map {mapLocator} claims page {pageNum} beyond the {pageCount}-page file."));
                        return null;
                    }
                }
            }
        }
        else if (!decl.IsInline && trackBitmapAsOwned)
        {
            int bodyOffset = d.Map.BitmapPageBodyOffset;
            long pagesPerBitmap = (long)(d.PageSize - bodyOffset) * 8;
            for (int k = 0; k < decl.BitmapPages.Count; k++)
            {
                uint bmpPage = decl.BitmapPages[k];
                if (bmpPage == 0)
                {
                    continue;
                }
                if (bmpPage >= (uint)pageCount)
                {
                    findings.Add(new StructuralFinding(
                        StructuralView.AllocationAndOpaque,
                        "AllocationBitmapPageOutOfRange",
                        ownerTag,
                        $"Reference map {mapLocator} names bitmap page {bmpPage} beyond {pageCount}."));
                    return null;
                }
                ReadOnlySpan<byte> bmp = bytes.Slice((int)(bmpPage * (long)d.PageSize), d.PageSize);
                if (bmp[d.DataPage.Kind.Offset] != 0x05)
                {
                    findings.Add(new StructuralFinding(
                        StructuralView.AllocationAndOpaque,
                        "AllocationInvalidBitmapPage",
                        ownerTag,
                        $"Bitmap page {bmpPage} has kind 0x{bmp[d.DataPage.Kind.Offset]:X2}, expected 0x05."));
                }
                else if (!allowBeyondEofBits)
                {
                    long basePage = k * pagesPerBitmap;
                    for (int byteIdx = bodyOffset; byteIdx < d.PageSize; byteIdx++)
                    {
                        byte b = bmp[byteIdx];
                        if (b == 0)
                        {
                            continue;
                        }
                        for (int bit = 0; bit < 8; bit++)
                        {
                            if ((b & (1 << bit)) == 0)
                            {
                                continue;
                            }
                            long pageNum = basePage + ((long)(byteIdx - bodyOffset) * 8) + bit;
                            if (pageNum >= pageCount)
                            {
                                findings.Add(new StructuralFinding(
                                    StructuralView.AllocationAndOpaque,
                                    "AllocationPageOutOfRange",
                                    ownerTag,
                                    $"Reference map {mapLocator} bitmap page {bmpPage} claims page {pageNum} beyond the {pageCount}-page file."));
                                return null;
                            }
                        }
                    }
                }
                ownership.Claim(bmpPage, $"bitmap:{ownerTag}", findings, StructuralView.AllocationAndOpaque, ownerTag);
            }
        }

        IReadOnlyList<uint>? pages = UsageMaps.Pages(source, d, mapLocator, (ulong)pageCount, out TraversalFailure? mapFail);
        if (pages is null)
        {
            findings.Add(new StructuralFinding(
                StructuralView.AllocationAndOpaque,
                "AllocationMapTraversalFailed",
                ownerTag,
                mapFail?.Predicate ?? "Failed to traverse usage map."));
        }
        return pages;
    }

    private static List<InspectedRow> VerifyTableRowsAndLongValues(
        ReadOnlySpan<byte> bytes,
        PageSource source,
        FormatDescriptor d,
        int pageCount,
        TableDefinition table,
        string tableName,
        HashSet<uint> tableDataOwned,
        Dictionary<int, HashSet<uint>> lvalOwnedByCol,
        HashSet<uint> globalFreePages,
        OwnershipTracker ownership,
        HashSet<uint> verifiedSlotPages,
        List<StructuralFinding> findings,
        NativeImageInspectionOptions options,
        List<string> notes)
    {
        var decodedRows = new List<InspectedRow>();

        foreach (uint pageNum in tableDataOwned)
        {
            ReadOnlySpan<byte> page = bytes.Slice((int)(pageNum * (long)d.PageSize), d.PageSize);
            byte kind = page[d.DataPage.Kind.Offset];
            if (kind != 0x01 || DataPages.IsLvalPage(page, d))
            {
                if (kind == d.DataPage.ReleasedDataKind)
                {
                    findings.Add(new StructuralFinding(
                        StructuralView.AllocationAndOpaque,
                        "AllocationReleasedPageStillOwned",
                        $"table[{tableName}].page[{pageNum}]",
                        $"Page {pageNum} is marked released (0x{kind:X2}) while still listed in '{tableName}' OwnedMap."));
                }
                else
                {
                    findings.Add(new StructuralFinding(
                        StructuralView.AllocationAndOpaque,
                        "AllocationInvalidDataPage",
                        $"table[{tableName}].page[{pageNum}]",
                        $"Page {pageNum} in '{tableName}' OwnedMap has kind 0x{kind:X2}{(DataPages.IsLvalPage(page, d) ? " (LVAL)" : "")}, expected an ordinary data page (0x01)."));
                }
                continue;
            }
            uint pageOwner = (uint)d.DataPage.Owner.Read(page);
            if (pageOwner != table.FirstPage)
            {
                findings.Add(new StructuralFinding(
                    StructuralView.AllocationAndOpaque,
                    "AllocationDataPageWrongOwner",
                    $"table[{tableName}].page[{pageNum}]",
                    $"Data page {pageNum} has Owner={pageOwner}, expected TableDef {table.FirstPage}."));
            }

            if (verifiedSlotPages.Add(pageNum))
            {
                VerifyDataPageHeaderAndSlots(page, pageNum, d, findings, checkFreeGap: true);
            }

            // Check any overflow root slots explicitly so dangling overflow locators or wrong-table overflow targets are caught.
            int slotCount = Math.Min((int)d.DataPage.RowCount.Read(page), d.DataPage.ReaderSlotCapacity);
            for (int s = 0; s < slotCount; s++)
            {
                if (DataPages.CheckedSlot(page, s, d, out _) is { Deleted: false, Overflow: true } ovSlot)
                {
                    if (ovSlot.Length < 4)
                    {
                        findings.Add(new StructuralFinding(
                            StructuralView.AllocationAndOpaque,
                            "OverflowInvalidLocator",
                            $"table[{tableName}].row({pageNum},{s})",
                            $"Overflow root has {ovSlot.Length} bytes, fewer than 4."));
                        continue;
                    }
                    RowLocator target = RowLocator.Decode(page.Slice(ovSlot.Start, 4));
                    if (target.Page == 0 || target.Page >= (uint)pageCount)
                    {
                        findings.Add(new StructuralFinding(
                            StructuralView.AllocationAndOpaque,
                            "OverflowDanglingLocator",
                            $"table[{tableName}].row({pageNum},{s})",
                            $"Overflow locator points to out-of-range page {target.Page} slot {target.Row}."));
                    }
                    else if (!tableDataOwned.Contains(target.Page))
                    {
                        findings.Add(new StructuralFinding(
                            StructuralView.AllocationAndOpaque,
                            "OverflowTargetNotOwned",
                            $"table[{tableName}].row({pageNum},{s})",
                            $"Overflow target {target} is not in '{tableName}' OwnedMap."));
                    }
                }
            }
        }

        var scanFailures = new List<TraversalFailure>();
        foreach (RowView rowView in RowResolver.Scan(source, d, table, (ulong)pageCount, scanFailures))
        {
            using (rowView)
            {
                if (rowView.Data.Page != rowView.Root.Page && !tableDataOwned.Contains(rowView.Data.Page))
                {
                    findings.Add(new StructuralFinding(
                        StructuralView.AllocationAndOpaque,
                        "OverflowTargetNotOwned",
                        $"table[{tableName}].row{rowView.Root}",
                        $"Resolved overflow target {rowView.Data} is not owned by table '{tableName}'."));
                }

                var values = new NativeValue[table.Columns.Count];
                for (int i = 0; i < table.Columns.Count; i++)
                {
                    ColumnDescriptor col = table.Columns[i];
                    if (col.UsesLongValueStorage || col.CalculatedResultType == NativeTypes.Ole)
                    {
                        VerifyLongValueField(bytes, d, pageCount, rowView, table, tableName, col,
                            lvalOwnedByCol.GetValueOrDefault(col.PhysicalNumber), globalFreePages, ownership, verifiedSlotPages, findings);
                    }

                    NativeValue val = FieldDecoder.Read(rowView, table, col, source, d);
                    if (val.Kind == NativeKind.Failed)
                    {
                        bool isNotModelledPrefix = val.Failure?.StartsWith("NotModelled.", StringComparison.Ordinal) ?? false;
                        bool isUnmodelledCodec = val.Failure?.Contains("has no qualified codec yet", StringComparison.Ordinal) ?? false;
                        string failCode = isUnmodelledCodec ? "NotModelled.FieldCodec"
                            : isNotModelledPrefix ? "RowNotModelledField"
                            : "RowDecodeFailed";
                        findings.Add(new StructuralFinding(
                            StructuralView.LogicalRows,
                            failCode,
                            $"table[{tableName}].row{rowView.Root}.{col.Name}",
                            val.Failure ?? "Failed to decode field.",
                            Severity: (isNotModelledPrefix || isUnmodelledCodec) ? StructuralSeverity.Unresolved : StructuralSeverity.Fault));
                    }
                    values[i] = val;
                }
                decodedRows.Add(new InspectedRow(rowView.Root, values));
            }
        }

        foreach (TraversalFailure f in scanFailures)
        {
            findings.Add(new StructuralFinding(
                StructuralView.LogicalRows,
                "RowScanFailure",
                $"table[{tableName}]@{f.At}",
                f.Predicate));
        }

        if ((uint)decodedRows.Count != table.RowCount)
        {
            if (options.RequireExactTableDefRowCount)
            {
                findings.Add(new StructuralFinding(
                    StructuralView.CatalogAndSchema,
                    "SchemaRowCountMismatch",
                    $"table[{tableName}].RowCount",
                    $"TableDef declares RowCount={table.RowCount}, but scan yielded {decodedRows.Count} live rows.",
                    Expected: table.RowCount.ToString(CultureInfo.InvariantCulture),
                    Actual: decodedRows.Count.ToString(CultureInfo.InvariantCulture)));
            }
            else
            {
                notes.Add($"SchemaRowCountMismatch (informational): table[{tableName}].RowCount={table.RowCount}, liveRows={decodedRows.Count}");
            }
        }

        return decodedRows;
    }

    private static void VerifyLongValueField(
        ReadOnlySpan<byte> bytes,
        FormatDescriptor d,
        int pageCount,
        RowView rowView,
        TableDefinition table,
        string tableName,
        ColumnDescriptor col,
        HashSet<uint>? ownedSet,
        HashSet<uint> globalFreePages,
        OwnershipTracker ownership,
        HashSet<uint> verifiedSlotPages,
        List<StructuralFinding> findings)
    {
        if (!RowEnvelope.TryOpen(rowView.Body, d, out RowEnvelope env, out _))
        {
            return;
        }
        FieldRead read = env.ReadField(col, table.KnownFixedEnd(env.ColumnCount, d));
        if (read.Outcome != FieldOutcome.Bytes)
        {
            return;
        }
        ReadOnlySpan<byte> field = rowView.Body.Slice(read.Start, read.End - read.Start);
        LongValuePlan? plan = LongValuePlan.Inspect(field, out string? planFail);
        if (plan is null)
        {
            findings.Add(new StructuralFinding(
                StructuralView.AllocationAndOpaque,
                "LvalInvalidPlan",
                $"table[{tableName}].row{rowView.Root}.{col.Name}",
                planFail ?? "Malformed long-value descriptor."));
            return;
        }
        if (plan.Form == LongValueForm.Inline)
        {
            return;
        }

        // Walk LVAL row(s) and check locator bounds, LVAL page header, free-map status, and ownership.
        var seen = new HashSet<RowId>();
        RowId at = RowId.From(plan.First);
        long filled = 0;
        while (true)
        {
            if (!seen.Add(at))
            {
                findings.Add(new StructuralFinding(
                    StructuralView.AllocationAndOpaque,
                    "LvalChainCycle",
                    $"table[{tableName}].row{rowView.Root}.{col.Name}",
                    $"Long-value chain cycle at {at}."));
                return;
            }
            if (at.Page == 0 || at.Page >= (uint)pageCount)
            {
                findings.Add(new StructuralFinding(
                    StructuralView.AllocationAndOpaque,
                    "LvalDanglingLocator",
                    $"table[{tableName}].row{rowView.Root}.{col.Name}",
                    $"Long-value locator points to out-of-range page {at.Page} slot {at.Row}."));
                return;
            }
            ReadOnlySpan<byte> page = bytes.Slice((int)(at.Page * (long)d.PageSize), d.PageSize);
            if (page[d.DataPage.Kind.Offset] != 0x01 || !DataPages.IsLvalPage(page, d))
            {
                findings.Add(new StructuralFinding(
                    StructuralView.AllocationAndOpaque,
                    "LvalDanglingLocator",
                    $"table[{tableName}].row{rowView.Root}.{col.Name}",
                    $"Long-value page {at.Page} is kind 0x{page[d.DataPage.Kind.Offset]:X2}, not an LVAL page."));
                return;
            }
            if (globalFreePages.Contains(at.Page))
            {
                findings.Add(new StructuralFinding(
                    StructuralView.AllocationAndOpaque,
                    "AllocationLivePageMarkedFree",
                    $"table[{tableName}].row{rowView.Root}.{col.Name}",
                    $"Live LVAL page {at.Page} is marked free in page-1 global usage map."));
            }
            if (ownedSet is not null && !ownedSet.Contains(at.Page))
            {
                findings.Add(new StructuralFinding(
                    StructuralView.AllocationAndOpaque,
                    "AllocationUnownedLvalPage",
                    $"table[{tableName}].row{rowView.Root}.{col.Name}",
                    $"Live LVAL page {at.Page} is not listed in LVAL OwnedMap for column '{col.Name}' on '{tableName}'."));
            }
            ownership.Claim(at.Page, $"lval:{tableName}", findings, StructuralView.AllocationAndOpaque, $"table[{tableName}].row{rowView.Root}.{col.Name}");
            if (verifiedSlotPages.Add(at.Page))
            {
                VerifyDataPageHeaderAndSlots(page, at.Page, d, findings, checkFreeGap: true);
            }

            SlotView? slot = DataPages.CheckedSlot(page, at.Row, d, out string? slotFail);
            if (slot is not { } s)
            {
                findings.Add(new StructuralFinding(
                    StructuralView.AllocationAndOpaque,
                    "LvalDanglingLocator",
                    $"table[{tableName}].row{rowView.Root}.{col.Name}",
                    $"Long-value slot {at}: {slotFail}."));
                return;
            }
            if (s.Deleted || s.Overflow)
            {
                findings.Add(new StructuralFinding(
                    StructuralView.AllocationAndOpaque,
                    "LvalDanglingLocator",
                    $"table[{tableName}].row{rowView.Root}.{col.Name}",
                    $"Long-value slot {at}: {(s.Deleted ? "deleted" : "overflow")}."));
                return;
            }
            ReadOnlySpan<byte> lvalRow = page.Slice(s.Start, s.Length);
            if (plan.Form == LongValueForm.SingleRow)
            {
                if (lvalRow.Length != plan.Length)
                {
                    findings.Add(new StructuralFinding(
                        StructuralView.AllocationAndOpaque,
                        "LvalLengthMismatch",
                        $"table[{tableName}].row{rowView.Root}.{col.Name}",
                        $"Single-row LVAL payload is {lvalRow.Length} bytes, declared {plan.Length}."));
                }
                return;
            }
            if (lvalRow.Length < 4)
            {
                findings.Add(new StructuralFinding(
                    StructuralView.AllocationAndOpaque,
                    "LvalTruncatedChunk",
                    $"table[{tableName}].row{rowView.Root}.{col.Name}",
                    $"Chained LVAL row {at} has {lvalRow.Length} bytes (< 4)."));
                return;
            }
            int chunkPayload = lvalRow.Length - 4;
            long remaining = plan.Length - filled;
            if (chunkPayload > remaining)
            {
                findings.Add(new StructuralFinding(
                    StructuralView.AllocationAndOpaque,
                    "LvalLengthMismatch",
                    $"table[{tableName}].row{rowView.Root}.{col.Name}",
                    $"Chained LVAL chunk at {at} has {chunkPayload} bytes, exceeding remaining {remaining}."));
                return;
            }
            filled += chunkPayload;
            if (filled == plan.Length)
            {
                return;
            }
            RowLocator next = RowLocator.Decode(lvalRow[..4]);
            if (chunkPayload == 0 || next.Page == 0)
            {
                findings.Add(new StructuralFinding(
                    StructuralView.AllocationAndOpaque,
                    "LvalDanglingLocator",
                    $"table[{tableName}].row{rowView.Root}.{col.Name}",
                    $"Chained LVAL ends prematurely after {filled} of {plan.Length} bytes."));
                return;
            }
            at = RowId.From(next);
        }
    }

    private static void VerifyTableIndexes(
        ReadOnlySpan<byte> bytes,
        PageSource source,
        FormatDescriptor d,
        FileFormat format,
        int pageCount,
        TableDefinition table,
        string tableName,
        List<InspectedRow> decodedRows,
        OwnershipTracker ownership,
        HashSet<uint> verifiedSlotPages,
        List<StructuralFinding> findings)
    {
        var rowsByRid = new Dictionary<RowId, NativeValue[]>(decodedRows.Count);
        foreach (InspectedRow r in decodedRows)
        {
            rowsByRid[r.Root] = r.Values;
        }

        foreach (PhysicalIndex phys in table.PhysicalIndexes)
        {
            string idxPath = $"table[{tableName}].index[{phys.Number}]";
            if (phys.RootPage == 0 || phys.RootPage >= (uint)pageCount)
            {
                findings.Add(new StructuralFinding(
                    StructuralView.BTreeIndexes,
                    "BTreeRootOutOfRange",
                    idxPath,
                    $"Index root page {phys.RootPage} is outside [1, {pageCount})."));
                continue;
            }

            IReadOnlyList<uint>? indexOwned = ReadMapPagesAndBitmaps(
                bytes, source, d, pageCount, phys.OwnedMap, $"{idxPath}.owned", allowBeyondEofBits: false,
                ownership, verifiedSlotPages, trackBitmapAsOwned: true, findings);

            var indexOwnedSet = new HashSet<uint>();
            if (indexOwned is not null)
            {
                foreach (uint p in indexOwned)
                {
                    indexOwnedSet.Add(p);
                    ownership.Claim(p, $"index:{tableName}:{phys.Number}", findings, StructuralView.AllocationAndOpaque, $"{idxPath}.owned");
                }
            }

            var visitedTreePages = new HashSet<uint>();
            var leavesInOrder = new List<(uint Page, IndexPage Decoded, byte[][] Entries)>();
            bool treeValid = TraverseAndCheckSubtree(
                bytes, d, pageCount, table.FirstPage, idxPath, phys.RootPage, expectedLevel: null,
                visitedTreePages, leavesInOrder, findings, out byte[]? _, out byte[]? _);

            if (indexOwned is not null)
            {
                foreach (uint p in visitedTreePages)
                {
                    if (!indexOwnedSet.Contains(p))
                    {
                        findings.Add(new StructuralFinding(
                            StructuralView.AllocationAndOpaque,
                            "AllocationUnownedIndexPage",
                            $"{idxPath}.page[{p}]",
                            $"Reachable index page {p} is not listed in index OwnedMap."));
                    }
                }
                foreach (uint p in indexOwnedSet)
                {
                    if (!visitedTreePages.Contains(p))
                    {
                        findings.Add(new StructuralFinding(
                            StructuralView.AllocationAndOpaque,
                            "AllocationUnreachableIndexPage",
                            $"{idxPath}.page[{p}]",
                            $"Allocated index page {p} in OwnedMap is unreachable from root {phys.RootPage}."));
                    }
                }
            }

            if (!treeValid)
            {
                continue;
            }

            // Check leaf peer links across left-to-right tree order.
            for (int i = 0; i < leavesInOrder.Count; i++)
            {
                (uint leafPage, IndexPage leaf, byte[][] leafEntries) = leavesInOrder[i];
                uint expectedPrev = i == 0 ? 0u : leavesInOrder[i - 1].Page;
                uint expectedNext = i == leavesInOrder.Count - 1 ? 0u : leavesInOrder[i + 1].Page;
                if (leaf.PreviousPeer != expectedPrev || leaf.NextPeer != expectedNext)
                {
                    findings.Add(new StructuralFinding(
                        StructuralView.BTreeIndexes,
                        "BTreeBrokenPeerLink",
                        $"{idxPath}.leaf[{leafPage}]",
                        $"Leaf {leafPage} peer links (prev={leaf.PreviousPeer}, next={leaf.NextPeer}) disagree with tree order (expected prev={expectedPrev}, next={expectedNext})."));
                }
                if (i > 0 && leavesInOrder[i - 1].Entries.Length > 0 && leafEntries.Length > 0)
                {
                    byte[] prevLast = leavesInOrder[i - 1].Entries[^1];
                    byte[] currFirst = leafEntries[0];
                    if (IndexKeys.Compare(prevLast, currFirst) >= 0)
                    {
                        findings.Add(new StructuralFinding(
                            StructuralView.BTreeIndexes,
                            "BTreeOutOfOrderLeaves",
                            $"{idxPath}.leaf[{leafPage}]",
                            $"First entry of leaf {leafPage} does not follow last entry of previous leaf {leavesInOrder[i - 1].Page}."));
                    }
                }
            }

            // Check index column codecs.
            bool isAce2007 = format == FileFormat.Ace2007;
            bool isMSysObjects = table.FirstPage == MSysObjectsPage;
            bool isEmptyIndex = decodedRows.Count == 0 && leavesInOrder.All(static l => l.Entries.Length == 0);
            bool allowCatalogUnsupportedSentinel = isAce2007 && isMSysObjects;
            var keyColumns = new ColumnDescriptor[phys.Columns.Count];
            bool allColumnsValid = true;
            string? unmodelledCodecCode = null;
            string? unmodelledCodecReason = null;
            for (int c = 0; c < phys.Columns.Count; c++)
            {
                ColumnDescriptor? col = table.Columns.FirstOrDefault(col => col.PhysicalNumber == phys.Columns[c].PhysicalNumber);
                if (col is null)
                {
                    allColumnsValid = false;
                    break;
                }
                keyColumns[c] = col;
                if (unmodelledCodecReason is null && IndexKeys.CodecFor(col, out KeyCodecRefusal codecRefusal, phys.Columns[c].Ascending) is null)
                {
                    // Supported LocaleTextKeys version-0 sort orders (including 0xFFFF InvalidId whose ASCII
                    // MSysObjects keys match ACE 16 byte-for-byte in r-q101 6c8cade405.a1 after-bad-ffff-accdb/mdb
                    // and r-dao-1-err-1/create-workspace-route) encode via LocaleTextKeys.TryEncodeField inside
                    // IndexEntryInsert.EncodeKey; any unrecorded character in a row value resolves below as
                    // NotModelled.SortOrder (Unresolved) rather than a false fault.
                    // evidence/r-q109-ready-gate/sort-memo-indexing-and-collation-corners-accdb-mdb (88d96758fb.a1
                    // h9999 lang-9999.accdb): 0x9999/0 (IsCatalogOnlyUnsupportedSentinel) is admitted only on
                    // ACCDB 2007 MSysObjects (whose ASCII ParentIdName keys use General-Legacy weights) and on
                    // empty ACCDB 2007 indexes (e.g., T9.IX_S whose INSERTs all failed ACE 3228); Jet 4 MDB and
                    // non-empty user-table text indexes under 0x9999/0 stay refused as NotModelled.SortOrder (Unresolved).
                    bool supportedLocale = codecRefusal == KeyCodecRefusal.SortOrderNotModelled
                        && col.TextSort is { Version: 0 } localeSort
                        && (LocaleTextKeys.IsSupported(localeSort)
                            || (isAce2007
                                && LocaleTextKeys.IsCatalogOnlyUnsupportedSentinel(localeSort)
                                && (isMSysObjects || isEmptyIndex)));
                    if (!supportedLocale)
                    {
                        unmodelledCodecCode = codecRefusal == KeyCodecRefusal.SortOrderNotModelled
                            ? "NotModelled.SortOrder"
                            : "NotModelled.KeyCodec";
                        unmodelledCodecReason = $"{unmodelledCodecCode}: column '{col.Name}' " + (codecRefusal == KeyCodecRefusal.SortOrderNotModelled
                            ? $"sort order {col.TextSort}"
                            : $"type {col.TypeCode}");
                    }
                }
            }
            if (!allColumnsValid)
            {
                continue;
            }
            if (unmodelledCodecReason is not null)
            {
                findings.Add(new StructuralFinding(
                    StructuralView.BTreeIndexes,
                    unmodelledCodecCode!,
                    idxPath,
                    unmodelledCodecReason,
                    Severity: StructuralSeverity.Unresolved));
            }

            // Verify every leaf entry -> valid live row RID & key bytes, uniqueness, and row coverage.
            var seenRids = new HashSet<RowId>();
            bool isUnique = phys.Unique(d.IndexDescriptor);
            bool disallowNull = phys.Required(d.IndexDescriptor);
            byte[]? previousKey = null;
            bool previousRowHasNull = false;
            bool reportedUnrecordedSortValue = false;

            foreach ((uint leafPage, IndexPage leaf, byte[][] leafEntries) in leavesInOrder)
            {
                for (int i = 0; i < leaf.Count; i++)
                {
                    IndexEntryView entryView = leaf.Entry(i);
                    var rid = new RowId(entryView.DataPage, entryView.RowSlot);
                    byte[] actualKey = entryView.Key.ToArray();

                    if (!seenRids.Add(rid))
                    {
                        findings.Add(new StructuralFinding(
                            StructuralView.BTreeIndexes,
                            "BTreeDuplicateRid",
                            $"{idxPath}.leaf[{leafPage}][{i}]",
                            $"RID {rid} appears more than once in index {phys.Number}."));
                    }

                    if (!rowsByRid.TryGetValue(rid, out NativeValue[]? rowValues))
                    {
                        findings.Add(new StructuralFinding(
                            StructuralView.BTreeIndexes,
                            "BTreeDanglingRid",
                            $"{idxPath}.leaf[{leafPage}][{i}]",
                            $"Index entry on leaf {leafPage} slot {i} references non-live or invalid RID {rid}."));
                        continue;
                    }

                    bool rowHasNull = false;
                    for (int c = 0; c < keyColumns.Length; c++)
                    {
                        if (rowValues[keyColumns[c].Ordinal].Kind == NativeKind.Null)
                        {
                            rowHasNull = true;
                            break;
                        }
                    }

                    if (disallowNull && rowHasNull)
                    {
                        findings.Add(new StructuralFinding(
                            StructuralView.BTreeIndexes,
                            "BTreeDisallowedNullRow",
                            $"{idxPath}.leaf[{leafPage}][{i}]",
                            $"Index {phys.Number} has DisallowNull/Required set, yet RID {rid} has a Null key component."));
                    }

                    // In ACE/Jet 4, non-DisallowNull UNIQUE indexes allow multiple Null tuples (single or composite partial Null);
                    // duplicate key bytes violate uniqueness only when neither tuple contains Null.
                    if (isUnique && !rowHasNull && !previousRowHasNull && previousKey is not null && previousKey.AsSpan().SequenceEqual(actualKey))
                    {
                        findings.Add(new StructuralFinding(
                            StructuralView.BTreeIndexes,
                            "BTreeDuplicateUniqueKey",
                            $"{idxPath}.leaf[{leafPage}][{i}]",
                            $"Unique index {phys.Number} contains duplicate non-null key bytes at leaf {leafPage} slot {i} (RID {rid})."));
                    }
                    previousKey = actualKey;
                    previousRowHasNull = rowHasNull;

                    if (unmodelledCodecReason is null)
                    {
                        byte[]? expectedKey = IndexEntryInsert.EncodeKey(
                            keyColumns,
                            phys.Columns,
                            rowValues,
                            out string? keyFail,
                            valuesByColumnOrdinal: true,
                            allowCatalogUnsupportedSentinel: allowCatalogUnsupportedSentinel);
                        if (expectedKey is null)
                        {
                            if (TryDescribeUnrecordedLocaleKeyValue(keyColumns, rowValues, allowCatalogUnsupportedSentinel, out string? sortReason))
                            {
                                if (!reportedUnrecordedSortValue)
                                {
                                    reportedUnrecordedSortValue = true;
                                    findings.Add(new StructuralFinding(
                                        StructuralView.BTreeIndexes,
                                        "NotModelled.SortOrder",
                                        idxPath,
                                        sortReason!,
                                        Severity: StructuralSeverity.Unresolved));
                                }
                            }
                            else
                            {
                                findings.Add(new StructuralFinding(
                                    StructuralView.BTreeIndexes,
                                    "BTreeKeyEncodeFailed",
                                    $"{idxPath}.leaf[{leafPage}][{i}]",
                                    keyFail ?? $"Failed to encode expected key for RID {rid}."));
                            }
                        }
                        else if (!actualKey.AsSpan().SequenceEqual(expectedKey))
                        {
                            findings.Add(new StructuralFinding(
                                StructuralView.BTreeIndexes,
                                "BTreeKeyMismatch",
                                $"{idxPath}.leaf[{leafPage}][{i}]",
                                $"Index key bytes for RID {rid} on leaf {leafPage} slot {i} do not match the row's encoded key.",
                                Expected: Convert.ToHexStringLower(expectedKey),
                                Actual: Convert.ToHexStringLower(actualKey)));
                        }
                    }
                }
            }

            // Reverse coverage: every qualifying live row must appear in the index.
            bool ignoreNulls = phys.IgnoreNulls(d.IndexDescriptor);
            foreach (InspectedRow row in decodedRows)
            {
                bool allNull = true;
                bool anyNull = false;
                for (int c = 0; c < keyColumns.Length; c++)
                {
                    bool isNull = row.Values[keyColumns[c].Ordinal].Kind == NativeKind.Null;
                    allNull &= isNull;
                    anyNull |= isNull;
                }

                if (ignoreNulls && allNull)
                {
                    if (seenRids.Contains(row.Root))
                    {
                        findings.Add(new StructuralFinding(
                            StructuralView.BTreeIndexes,
                            "BTreeUnexpectedNullEntry",
                            $"{idxPath}.row{row.Root}",
                            $"All-Null row {row.Root} is present in IgnoreNulls index {phys.Number}."));
                    }
                    continue;
                }

                if (ignoreNulls && anyNull)
                {
                    bool recordedPartialIgnoreNull = keyColumns.Length == 2
                        && phys.Columns.All(k => k.Ascending)
                        && keyColumns.All(c => c.TypeCode is NativeTypes.Long or NativeTypes.Text);
                    if (!recordedPartialIgnoreNull)
                    {
                        if (!seenRids.Contains(row.Root))
                        {
                            findings.Add(new StructuralFinding(
                                StructuralView.BTreeIndexes,
                                "NotModelled.IgnoreNullsPartial",
                                $"{idxPath}.row{row.Root}",
                                $"Partial-Null row {row.Root} in multi-column IgnoreNulls index {phys.Number} has unestablished ACE entry rule.",
                                Severity: StructuralSeverity.Unresolved));
                        }
                        continue;
                    }
                }

                if (!seenRids.Contains(row.Root))
                {
                    findings.Add(new StructuralFinding(
                        StructuralView.BTreeIndexes,
                        "BTreeMissingEntry",
                        $"{idxPath}.row{row.Root}",
                        $"Live row {row.Root} is missing from index {phys.Number}."));
                }
            }
        }
    }

    private static bool TryDescribeUnrecordedLocaleKeyValue(
        ColumnDescriptor[] keyColumns,
        NativeValue[] rowValues,
        bool allowCatalogUnsupportedSentinel,
        out string? reason)
    {
        byte[] probe = new byte[1 + LocaleTextKeys.MaxPayloadBytes()];
        for (int c = 0; c < keyColumns.Length; c++)
        {
            ColumnDescriptor col = keyColumns[c];
            if (!IndexKeys.IsText(col.TypeCode)
                || IndexKeys.CodecFor(col, out KeyCodecRefusal refusal, ascending: true) is not null
                || refusal != KeyCodecRefusal.SortOrderNotModelled
                || col.TextSort is not { Version: 0 } sortOrder
                || !(allowCatalogUnsupportedSentinel ? LocaleTextKeys.IsCatalogSupported(sortOrder) : LocaleTextKeys.IsSupported(sortOrder)))
            {
                continue;
            }
            NativeValue v = rowValues[col.Ordinal];
            if (EntryKeys.ValueOf(v) is { } kv
                && !LocaleTextKeys.TryEncodeField(sortOrder, kv, ascending: true, probe, out _, TextKeyExtent.IndexedPrefix))
            {
                reason = $"NotModelled.SortOrder: column '{col.Name}' sort order {sortOrder} contains an unrecorded text character.";
                return true;
            }
        }
        reason = null;
        return false;
    }

    private static bool TraverseAndCheckSubtree(
        ReadOnlySpan<byte> bytes,
        FormatDescriptor d,
        int pageCount,
        uint expectedOwner,
        string idxPath,
        uint pageNumber,
        int? expectedLevel,
        HashSet<uint> visited,
        List<(uint Page, IndexPage Decoded, byte[][] Entries)> leavesInOrder,
        List<StructuralFinding> findings,
        out byte[]? minEntry,
        out byte[]? maxEntry)
    {
        minEntry = null;
        maxEntry = null;
        if (pageNumber == 0 || pageNumber >= (uint)pageCount)
        {
            findings.Add(new StructuralFinding(
                StructuralView.BTreeIndexes,
                "BTreePageOutOfRange",
                $"{idxPath}.page[{pageNumber}]",
                $"Index page {pageNumber} is outside [1, {pageCount})."));
            return false;
        }
        if (!visited.Add(pageNumber))
        {
            findings.Add(new StructuralFinding(
                StructuralView.BTreeIndexes,
                "BTreeCycle",
                $"{idxPath}.page[{pageNumber}]",
                $"Cycle or shared node detected at index page {pageNumber}."));
            return false;
        }

        ReadOnlySpan<byte> rawPage = bytes.Slice((int)(pageNumber * (long)d.PageSize), d.PageSize);
        IndexPage? ip = IndexPages.Decode(rawPage, d, out string? decFail);
        if (ip is null)
        {
            findings.Add(new StructuralFinding(
                StructuralView.BTreeIndexes,
                "BTreeInvalidPage",
                $"{idxPath}.page[{pageNumber}]",
                decFail ?? $"Index page {pageNumber} failed to decode."));
            return false;
        }
        if (ip.Owner != expectedOwner)
        {
            findings.Add(new StructuralFinding(
                StructuralView.BTreeIndexes,
                "BTreeWrongOwner",
                $"{idxPath}.page[{pageNumber}]",
                $"Index page {pageNumber} has Owner={ip.Owner}, expected TableDef {expectedOwner}."));
        }
        if (expectedLevel is int expLvl && ip.Level != expLvl)
        {
            findings.Add(new StructuralFinding(
                StructuralView.BTreeIndexes,
                "BTreeInvalidLevel",
                $"{idxPath}.page[{pageNumber}]",
                $"Index page {pageNumber} has Level={ip.Level}, expected {expLvl}."));
        }
        if (ip.IsLeaf && ip.Level != 0)
        {
            findings.Add(new StructuralFinding(
                StructuralView.BTreeIndexes,
                "BTreeInvalidLevel",
                $"{idxPath}.page[{pageNumber}]",
                $"Leaf index page {pageNumber} has Level={ip.Level}, expected 0."));
        }
        if (!ip.IsLeaf && ip.Level <= 0)
        {
            findings.Add(new StructuralFinding(
                StructuralView.BTreeIndexes,
                "BTreeInvalidLevel",
                $"{idxPath}.page[{pageNumber}]",
                $"Interior index page {pageNumber} has Level={ip.Level}, expected > 0."));
        }

        int usedBytes = ip.Count == 0 ? 0 : ip.Entry(ip.Count - 1).End;
        int expectedFree = d.IndexPage.EntryAreaBytes - usedBytes;
        if (ip.FreeCount != expectedFree)
        {
            findings.Add(new StructuralFinding(
                StructuralView.AllocationAndOpaque,
                "BTreeInvalidFreeCount",
                $"{idxPath}.page[{pageNumber}]",
                $"Index page {pageNumber} FreeCount={ip.FreeCount}, expected {expectedFree}.",
                Expected: expectedFree.ToString(CultureInfo.InvariantCulture),
                Actual: ip.FreeCount.ToString(CultureInfo.InvariantCulture)));
        }

        byte[][] entries = IndexPages.Entries(ip);
        for (int i = 1; i < entries.Length; i++)
        {
            if (IndexKeys.Compare(entries[i - 1], entries[i]) >= 0)
            {
                findings.Add(new StructuralFinding(
                    StructuralView.BTreeIndexes,
                    "BTreeOutOfOrderEntries",
                    $"{idxPath}.page[{pageNumber}][{i}]",
                    $"Index page {pageNumber} entry {i} does not strictly follow entry {i - 1}."));
                break;
            }
        }

        if (ip.IsLeaf)
        {
            leavesInOrder.Add((pageNumber, ip, entries));
            if (entries.Length > 0)
            {
                minEntry = entries[0];
                maxEntry = entries[^1];
            }
            return true;
        }

        bool ok = true;
        int childLevel = ip.Level - 1;
        for (int i = 0; i < ip.Count; i++)
        {
            uint child = ip.Entry(i).ChildPage ?? 0;
            if (child == 0)
            {
                findings.Add(new StructuralFinding(
                    StructuralView.BTreeIndexes,
                    "BTreeInvalidChildLink",
                    $"{idxPath}.page[{pageNumber}][{i}]",
                    $"Interior page {pageNumber} entry {i} has null/zero ChildPage."));
                ok = false;
                continue;
            }
            if (!TraverseAndCheckSubtree(bytes, d, pageCount, expectedOwner, idxPath, child, childLevel, visited, leavesInOrder, findings, out byte[]? cMin, out byte[]? cMax))
            {
                ok = false;
                continue;
            }
            minEntry ??= cMin;
            // Interior entry i's leaf-portion is the high fence for child i and strict lower bound for child i+1.
            if (i > 0 && cMin is not null)
            {
                ReadOnlySpan<byte> prevFence = entries[i - 1].AsSpan(0, entries[i - 1].Length - 4);
                if (IndexKeys.Compare(cMin, prevFence) <= 0)
                {
                    findings.Add(new StructuralFinding(
                        StructuralView.BTreeIndexes,
                        "BTreeFenceViolation",
                        $"{idxPath}.page[{pageNumber}][{i}]",
                        $"Child page {child} min entry is not strictly above previous interior fence at {pageNumber}[{i - 1}]."));
                }
            }
            ReadOnlySpan<byte> fence = entries[i].AsSpan(0, entries[i].Length - 4);
            if (cMax is not null && IndexKeys.Compare(cMax, fence) > 0)
            {
                findings.Add(new StructuralFinding(
                    StructuralView.BTreeIndexes,
                    "BTreeFenceViolation",
                    $"{idxPath}.page[{pageNumber}][{i}]",
                    $"Child page {child} max entry exceeds interior fence at {pageNumber}[{i}]."));
            }
            if (cMax is not null)
            {
                maxEntry = cMax;
            }
        }

        if (ip.TailChild == 0)
        {
            findings.Add(new StructuralFinding(
                StructuralView.BTreeIndexes,
                "BTreeInvalidChildLink",
                $"{idxPath}.page[{pageNumber}]",
                $"Interior page {pageNumber} has TailChild=0."));
            return false;
        }

        if (!TraverseAndCheckSubtree(bytes, d, pageCount, expectedOwner, idxPath, ip.TailChild, childLevel, visited, leavesInOrder, findings, out byte[]? tailMin, out byte[]? tailMax))
        {
            return false;
        }
        if (entries.Length > 0 && tailMin is not null)
        {
            ReadOnlySpan<byte> lastFence = entries[^1].AsSpan(0, entries[^1].Length - 4);
            if (IndexKeys.Compare(tailMin, lastFence) <= 0)
            {
                findings.Add(new StructuralFinding(
                    StructuralView.BTreeIndexes,
                    "BTreeFenceViolation",
                    $"{idxPath}.page[{pageNumber}].tail",
                    $"Tail child {ip.TailChild} min entry does not strictly follow last fence on interior page {pageNumber}."));
            }
        }
        minEntry ??= tailMin;
        if (tailMax is not null)
        {
            maxEntry = tailMax;
        }
        return ok;
    }

    private const byte ReleasedTableDefKind = 0x08;

    private static void ReconcileAllocationAndFreeSpace(
        ReadOnlySpan<byte> bytes,
        FormatDescriptor d,
        int pageCount,
        HashSet<uint> globalFreePages,
        OwnershipTracker ownership,
        HashSet<uint> liveTableOwners,
        HashSet<uint> objectFreePages,
        NativeImageInspectionOptions options,
        List<StructuralFinding> findings,
        List<string> notes)
    {
        HashSet<uint>? releasedTableOwners = null;
        HashSet<uint>? releasedTableDefPages = null;
        if (options.AllowDeferredGlobalFreeOnOpenDatabase)
        {
            (releasedTableOwners, releasedTableDefPages) = CollectReleasedTableDefPages(bytes, d, pageCount, globalFreePages, ownership);
        }
        for (uint p = 0; p < (uint)pageCount; p++)
        {
            bool isFreeInGlobal = globalFreePages.Contains(p);
            bool isOwned = ownership.IsOwned(p);
            if (isOwned && isFreeInGlobal)
            {
                findings.Add(new StructuralFinding(
                    StructuralView.AllocationAndOpaque,
                    "AllocationLivePageMarkedFree",
                    $"page[{p}]",
                    $"Live owned page {p} ({ownership.DescribeOwner(p)}) is marked free in page-1 global usage map."));
            }
            else if (!isOwned && !isFreeInGlobal)
            {
                if (options.AllowDeferredGlobalFreeOnOpenDatabase
                    && TryDescribeDeferredObjectFree(bytes, d, p, liveTableOwners, releasedTableOwners, releasedTableDefPages, objectFreePages, out string? deferredReason))
                {
                    // R-FMT-2 / r-q17-growth/retire-delete-au1-read-open / r-q20-delete-pages/dynaset-empty-all-asc /
                    // r-q37-valrule-put/long-rule-spill-lval-accdb / r-q37-valrule-put/long-rule-spill-lval-mdb /
                    // r-q39-querydef-bytes/delete-querydef-accdb / r-q39-querydef-bytes/delete-querydef-mdb /
                    // r-q45-querydef-stream-rollback/qd-del-expr-lval-accdb / r-q45-querydef-stream-rollback/qd-del-expr-lval-mdb /
                    // r-q49-dt2-draftprops/draft-props-errors-accdb / r-q49-dt2-draftprops/draft-props-errors-mdb /
                    // r-q49-dt2-draftprops/held-tabledefs-dao-mutations-accdb / r-q49-dt2-draftprops/held-tabledefs-sql-ddl-accdb /
                    // r-q53-conv-abspos-subq-loc/txnddl-commit-rollback-accdb / r-q53-conv-abspos-subq-loc/txnddl-commit-rollback-mdb /
                    // r-q54-excl-ddl-ix-cmd/drop-populated-indexed-lval-accdb / r-q54-excl-ddl-ix-cmd/qd-deferred-then-ddl-accdb /
                    // r-q72-polish-ready-gate/interior-free-multi-ddl-and-index-accdb / r-q72-polish-ready-gate/lvprop-3page-chain-and-second-extent-accdb:
                    // While a database lock file is open, ACE clears object ownership / marks released TableDef (0x08) or
                    // LVAL/data (0x09) pages / empties usage-map containers / holds zeroed reserved extent pages and defers
                    // freeing them in page-1 GlobalUsageMap until Database.Close().
                    notes.Add($"AllocationUnreachableAllocatedPage (informational, deferred-global-free): page[{p}] ({deferredReason}) awaits Database.Close() global-map free.");
                }
                else
                {
                    findings.Add(new StructuralFinding(
                        StructuralView.AllocationAndOpaque,
                        "AllocationUnreachableAllocatedPage",
                        $"page[{p}]",
                        $"Allocated page {p} (not marked free in page-1 global usage map) is not owned by any live catalog/table/LVAL/index/map structure."));
                }
            }
        }
    }

    private static (HashSet<uint>? HeadOwners, HashSet<uint>? AllPages) CollectReleasedTableDefPages(
        ReadOnlySpan<byte> bytes,
        FormatDescriptor d,
        int pageCount,
        HashSet<uint> globalFreePages,
        OwnershipTracker ownership)
    {
        HashSet<uint>? headOwners = null;
        HashSet<uint>? allPages = null;
        for (uint p = 1; p < (uint)pageCount; p++)
        {
            if (ownership.IsOwned(p) || globalFreePages.Contains(p))
            {
                continue;
            }
            ReadOnlySpan<byte> page = bytes.Slice((int)(p * (long)d.PageSize), d.PageSize);
            if (page[d.DataPage.Kind.Offset] != ReleasedTableDefKind || page[1] != 0x01)
            {
                continue;
            }
            headOwners ??= [];
            allPages ??= [];
            headOwners.Add(p);
            uint curr = p;
            int guard = 0;
            while (curr != 0 && curr < (uint)pageCount && guard++ < pageCount && allPages.Add(curr))
            {
                ReadOnlySpan<byte> currPage = bytes.Slice((int)(curr * (long)d.PageSize), d.PageSize);
                uint next = (uint)d.TableDef.NextPage.Read(currPage);
                if (next == 0 || next >= (uint)pageCount || ownership.IsOwned(next) || globalFreePages.Contains(next))
                {
                    break;
                }
                ReadOnlySpan<byte> nextPage = bytes.Slice((int)(next * (long)d.PageSize), d.PageSize);
                byte nextKind = nextPage[d.DataPage.Kind.Offset];
                if ((nextKind != ReleasedTableDefKind && nextKind != 0x02) || nextPage[1] != 0x01)
                {
                    break;
                }
                curr = next;
            }
        }
        return (headOwners, allPages);
    }

    private static bool TryDescribeDeferredObjectFree(
        ReadOnlySpan<byte> bytes,
        FormatDescriptor d,
        uint pageNumber,
        HashSet<uint> liveTableOwners,
        HashSet<uint>? releasedTableOwners,
        HashSet<uint>? releasedTableDefPages,
        HashSet<uint> objectFreePages,
        out string? reason)
    {
        if (objectFreePages.Contains(pageNumber))
        {
            reason = "marked free in object FreeMap";
            return true;
        }
        ReadOnlySpan<byte> page = bytes.Slice((int)(pageNumber * (long)d.PageSize), d.PageSize);
        if (page.IndexOfAnyExcept((byte)0) < 0)
        {
            // r-q72-polish-ready-gate/interior-free-multi-ddl-and-index-accdb (after-zdn1, page 127):
            // ACE pre-reserves zeroed pages from page-1 GlobalUsageMap in session extent batches while open.
            reason = "zeroed reserved-extent page";
            return true;
        }
        byte kind = page[d.DataPage.Kind.Offset];
        if (releasedTableDefPages is not null && releasedTableDefPages.Contains(pageNumber))
        {
            reason = $"released TableDef page (0x{kind:X2})";
            return true;
        }
        if ((kind == d.DataPage.ReleasedDataKind || kind == 0x01)
            && page[1] == 0x01
            && DataPages.IsLvalPage(page, d)
            && (int)d.DataPage.RowCount.Read(page) <= d.DataPage.ReaderSlotCapacity)
        {
            // Released LVAL (0x09 + "LVAL": r-q37-valrule-put/long-rule-spill-lval-accdb, r-q39-querydef-bytes/delete-querydef-accdb,
            // r-q45-querydef-stream-rollback/qd-del-expr-lval-accdb, r-q49-dt2-draftprops/draft-props-errors-accdb) or unreferenced
            // superseded/dropped LVAL (0x01 + "LVAL": r-q54-excl-ddl-ix-cmd/drop-populated-indexed-lval-accdb,
            // r-q72-polish-ready-gate/lvprop-3page-chain-and-second-extent-accdb).
            reason = kind == d.DataPage.ReleasedDataKind
                ? $"released LVAL page (0x{kind:X2})"
                : "unreferenced LVAL page (0x01)";
            return true;
        }
        if ((kind == 0x01 && !DataPages.IsLvalPage(page, d)) || kind == d.DataPage.ReleasedDataKind)
        {
            uint owner = (uint)d.DataPage.Owner.Read(page);
            if (liveTableOwners.Contains(owner))
            {
                reason = kind == d.DataPage.ReleasedDataKind
                    ? $"released data page (0x{kind:X2}) OwnedMap-freed by TableDef[{owner}]"
                    : $"data page OwnedMap-freed by TableDef[{owner}]";
                return true;
            }
            if (releasedTableOwners is not null && releasedTableOwners.Contains(owner))
            {
                reason = kind == d.DataPage.ReleasedDataKind
                    ? $"released data page (0x{kind:X2}) of released TableDef[{owner}]"
                    : $"data page of released TableDef[{owner}]";
                return true;
            }
            if (kind == 0x01 && page[1] == 0x01 && owner == 0 && IsEmptiedUsageMapContainerPage(page, d))
            {
                // r-q49-dt2-draftprops/draft-props-errors-accdb, r-q49-dt2-draftprops/held-tabledefs-dao-mutations-accdb,
                // r-q53-conv-abspos-subq-loc/txnddl-commit-rollback-accdb, r-q54-excl-ddl-ix-cmd/drop-populated-indexed-lval-accdb,
                // r-q54-excl-ddl-ix-cmd/qd-deferred-then-ddl-accdb: dropped/aborted TableDef's usage-map page with owner=0 and all slots deleted.
                reason = "emptied usage-map container page";
                return true;
            }
        }
        else if (kind is 0x03 or 0x04)
        {
            IndexPage? ip = IndexPages.Decode(page, d, out _);
            if (ip is not null && liveTableOwners.Contains(ip.Owner))
            {
                reason = $"index page (0x{kind:X2}) OwnedMap-freed by TableDef[{ip.Owner}]";
                return true;
            }
            if (ip is not null && releasedTableOwners is not null && releasedTableOwners.Contains(ip.Owner))
            {
                reason = $"index page (0x{kind:X2}) of released TableDef[{ip.Owner}]";
                return true;
            }
        }
        reason = null;
        return false;
    }

    private static bool IsEmptiedUsageMapContainerPage(ReadOnlySpan<byte> page, FormatDescriptor d)
    {
        DataPageRules r = d.DataPage;
        int count = (int)r.RowCount.Read(page);
        if (count <= 0 || count > r.ReaderSlotCapacity)
        {
            return false;
        }
        int directoryEnd = r.SlotBase + (count * r.SlotEntryBytes);
        if (directoryEnd > d.PageSize)
        {
            return false;
        }
        for (int s = 0; s < count; s++)
        {
            ushort raw = BinaryPrimitives.ReadUInt16LittleEndian(page.Slice(r.SlotBase + (s * r.SlotEntryBytes), 2));
            if ((raw & r.DeletedFlag) == 0)
            {
                return false;
            }
        }
        return true;
    }

    private static void VerifyDataPageHeaderAndSlots(
        ReadOnlySpan<byte> page,
        uint pageNumber,
        FormatDescriptor d,
        List<StructuralFinding> findings,
        bool checkFreeGap)
    {
        DataPageRules r = d.DataPage;
        int count = (int)r.RowCount.Read(page);
        if (count > r.ReaderSlotCapacity)
        {
            findings.Add(new StructuralFinding(
                StructuralView.AllocationAndOpaque,
                "AllocationInvalidSlotCount",
                $"page[{pageNumber}]",
                $"Page {pageNumber} has slot count {count} exceeding {r.ReaderSlotCapacity}."));
            return;
        }
        int directoryEnd = r.SlotBase + (count * r.SlotEntryBytes);
        if (directoryEnd > d.PageSize)
        {
            findings.Add(new StructuralFinding(
                StructuralView.AllocationAndOpaque,
                "AllocationSlotDirectoryOverflow",
                $"page[{pageNumber}]",
                $"Page {pageNumber} slot directory ends at {directoryEnd} > {d.PageSize}."));
            return;
        }
        int minStart = d.PageSize;
        for (int s = 0; s < count; s++)
        {
            SlotView? slot = DataPages.CheckedSlot(page, s, d, out string? slotFail);
            if (slot is not { } sv)
            {
                findings.Add(new StructuralFinding(
                    StructuralView.AllocationAndOpaque,
                    "AllocationCorruptSlot",
                    $"page[{pageNumber}].slot[{s}]",
                    slotFail ?? $"Page {pageNumber} slot {s} is invalid."));
                return;
            }
            if (sv.Start < minStart)
            {
                minStart = sv.Start;
            }
        }
        if (checkFreeGap)
        {
            int free = (int)r.FreeCount.Read(page);
            int expected = minStart - directoryEnd;
            if (free != expected)
            {
                findings.Add(new StructuralFinding(
                    StructuralView.AllocationAndOpaque,
                    "AllocationInvalidFreeCount",
                    $"page[{pageNumber}]",
                    $"Page {pageNumber} FreeCount={free}, expected {expected} (minStart={minStart}, directoryEnd={directoryEnd}).",
                    Expected: expected.ToString(CultureInfo.InvariantCulture),
                    Actual: free.ToString(CultureInfo.InvariantCulture)));
            }
        }
    }

    private sealed class OwnershipTracker(int pageCount)
    {
        private readonly string?[] _owners = new string?[pageCount];
        private readonly bool[] _isMapContainer = new bool[pageCount];
        private readonly HashSet<(uint Page, string Owner)> _reportedDouble = [];

        public void ClaimMapContainer(uint page, string owner, List<StructuralFinding> findings)
        {
            if (page >= _owners.Length)
            {
                return;
            }
            if (_owners[page] is null)
            {
                _owners[page] = owner;
                _isMapContainer[page] = true;
            }
            else if (!_isMapContainer[page])
            {
                ReportDouble(page, _owners[page]!, owner, findings, $"page[{page}]");
            }
        }

        public void Claim(uint page, string owner, List<StructuralFinding>? findings = null, StructuralView view = StructuralView.AllocationAndOpaque, string? path = null)
        {
            if (page >= _owners.Length)
            {
                return;
            }
            if (_owners[page] is null)
            {
                _owners[page] = owner;
            }
            else if (_owners[page] != owner && findings is not null)
            {
                ReportDouble(page, _owners[page]!, owner, findings, path ?? $"page[{page}]", view);
            }
        }

        private void ReportDouble(uint page, string firstOwner, string secondOwner, List<StructuralFinding> findings, string path, StructuralView view = StructuralView.AllocationAndOpaque)
        {
            if (_reportedDouble.Add((page, secondOwner)))
            {
                findings.Add(new StructuralFinding(
                    view,
                    "AllocationDoubleOwnedPage",
                    path,
                    $"Page {page} is claimed by both '{firstOwner}' and '{secondOwner}'.",
                    Expected: firstOwner,
                    Actual: secondOwner));
            }
        }

        public bool IsOwned(uint page) => page < _owners.Length && _owners[page] is not null;

        public string DescribeOwner(uint page) => page < _owners.Length ? (_owners[page] ?? "(none)") : "(out-of-range)";
    }
}
