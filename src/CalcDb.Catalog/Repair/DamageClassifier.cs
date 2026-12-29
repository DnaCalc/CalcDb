using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Storage;

namespace CalcDb.Catalog.Repair;

/// <summary>
/// One audited claim on a physical page by a catalog or user object (II-14 §25, F-175).
/// </summary>
internal sealed record PageOwnerClaim(int ObjectId, string ObjectName, string Role, int? IndexNumber = null);

/// <summary>
/// Audited state of one local table discovered during conservative repair inspection.
/// </summary>
internal sealed class AuditedTable
{
    public required DatabaseCompactor.SourceObjectRow ObjectRow { get; init; }
    public TableDefinition? Definition { get; set; }
    public List<(DatabaseCompactor.SourceRawRow Row, RowId Root)> VerifiedRows { get; } = [];
    public bool AllRowsVerifiedComplete { get; set; }
    public bool HasDataDamage { get; set; }
    public bool HasOwnershipConflict { get; set; }
    public bool IsSuppressed { get; set; }
    public List<int> DamagedIndexPhysicalNumbers { get; } = [];
    public Dictionary<int, (List<uint> Pages, uint FailingPage, string? Failure)> DamagedIndexDetails { get; } = [];
    public List<int> UnsupportedOrCorruptIndexPhysicalNumbers { get; } = [];
    public List<uint> ClaimedPages { get; } = [];
}

/// <summary>
/// Complete deterministic structural audit over an immutable database image snapshot (II-14 §25, T-PLAT-49).
/// </summary>
public sealed class DamageAuditReport
{
    public required FileFormat? Format { get; init; }
    public TextSortOrder SortOrder { get; init; }
    public ushort CodePage { get; init; }
    public ulong CreationDateBits { get; init; }
    public byte[] SidKeystream { get; init; } = [];
    public required long SourceLength { get; init; }
    public required string SourceSha256 { get; init; }
    public required uint PageCount { get; init; }
    public required bool IsUnrecoverable { get; init; }
    public required bool IsEncryptedOrProtected { get; init; }
    public required bool HasAnyDamage { get; init; }
    public required IReadOnlyList<SalvageEntry> Entries { get; init; }
    public required int RebuiltIndexCount { get; init; }
    public required int SuppressedObjectCount { get; init; }

    internal List<DatabaseCompactor.SourceObjectRow> SourceObjects { get; init; } = [];
    internal List<DatabaseCompactor.SourceAceRow> SourceAces { get; init; } = [];
    internal TableDefinition? QueriesDef { get; init; }
    internal List<DatabaseCompactor.SourceRawRow> QueriesRows { get; init; } = [];
    internal TableDefinition? RelationshipsDef { get; init; }
    internal List<DatabaseCompactor.SourceRawRow> RelationshipsRows { get; init; } = [];
    internal TableDefinition? ComplexColsDef { get; init; }
    internal List<DatabaseCompactor.SourceRawRow> ComplexColsRows { get; init; } = [];
    internal List<AuditedTable> AuditedTables { get; init; } = [];
    internal HashSet<int> SuppressedObjectIds { get; init; } = [];
    internal HashSet<string> SuppressedTableNames { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    internal HashSet<int> SuppressedQueryIds { get; init; } = [];
    internal bool SystemIndexNeedsRebuild { get; init; }
}

/// <summary>
/// Deterministic, bounded, cycle-safe ownership and structural classifier over an immutable source snapshot
/// (<c>ReadOnlyMemory&lt;byte&gt;</c>) covering every Figure F-175 row (II-14 §25, T-PLAT-49).
/// Never mutates source bytes and never executes macros, modules, default expressions, or UDFs.
/// </summary>
public static class DamageClassifier
{
    private const int SystemGlobalOwnerId = 1;
    private const string SystemGlobalOwnerName = "<GlobalMap>";
    private const int HeaderOwnerId = 0;
    private const string HeaderOwnerName = "<DatabaseHeader>";

    public static DamageAuditReport Audit(
        ReadOnlyMemory<byte> sourceImage,
        RepairPolicy? policy = null,
        FormatDescriptor? descriptor = null)
    {
        FormatDescriptor d = descriptor ?? FormatDescriptor.Jet4Family;
        return Audit(new MemoryRepairPageSource(sourceImage, d.PageSize), policy, d);
    }

    /// <summary>
    /// Stream-audit an immutable <see cref="IPositionedFile"/> (including sparse or dense <c>&gt; 2 GiB</c>
    /// <see cref="LargeFileState.LargeActive"/> databases up to 64 GiB) using bounded LRU page reads and 2 MiB flat
    /// <see cref="PageBitset"/> trackers without allocating whole-file buffers (A-04 §6.4, <c>P6</c>, <c>T-LARGE-12</c>).
    /// </summary>
    public static DamageAuditReport AuditFile(
        IPositionedFile sourceFile,
        RepairPolicy? policy = null,
        FormatDescriptor? descriptor = null)
    {
        ArgumentNullException.ThrowIfNull(sourceFile);
        policy ??= RepairPolicy.LargeFileDefault;
        policy.Validate();
        FormatDescriptor d = descriptor ?? FormatDescriptor.Jet4Family;

        ulong extent = sourceFile.GetExtent();
        ulong maxAddressable = Math.Min((ulong)policy.MaxSourceBytes, LargeFileMode.LargeFileMaxExtentBytes);
        if (extent > maxAddressable)
        {
            long reported = extent <= (ulong)long.MaxValue ? (long)extent : long.MaxValue;
            return UnrecoverableReport(
                null,
                reported,
                string.Empty,
                0,
                isEncrypted: false,
                [
                    new SalvageEntry(
                        StartOffset: 0,
                        Length: reported,
                        PageNumbers: [],
                        NativeObjectId: null,
                        ObjectName: null,
                        DamageClass: DamageClass.CorruptHeaderOrPageBounds,
                        OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                        RecoveryAction: "RefuseExceedsMaxSourceBytes",
                        DestinationAssociation: null,
                        DefectEvidence: $"Source extent {extent} bytes exceeds audit maximum {maxAddressable} bytes."),
                ],
                suppressedObjectCount: 0);
        }

        BoundedPositionedRepairPageSource bounded = BoundedPositionedRepairPageSource.OpenAndVerifyHash(
            sourceFile,
            d.PageSize,
            policy.MaxCachedPages,
            sourceFile.Identity,
            sourceFile.Incarnation,
            extent,
            static _ => AccessFailureKind.IoFailure,
            static _ => AccessFailureKind.IoFailure,
            computeSha256: policy.ComputeSourceSha256);
        DamageAuditReport report = Audit(bounded, policy, d);
        bounded.VerifyFinalConsistency();
        return report;
    }

    internal static DamageAuditReport Audit(
        IRepairPageSource sourceImage,
        RepairPolicy? policy = null,
        FormatDescriptor? descriptor = null)
    {
        policy ??= RepairPolicy.Default;
        policy.Validate();
        FormatDescriptor d = descriptor ?? FormatDescriptor.Jet4Family;

        long sourceLength = sourceImage.SourceLength;
        string sha256 = sourceImage.SourceSha256;
        var entries = new List<SalvageEntry>();
        int rebuiltIndexCount = 0;
        int suppressedObjectCount = 0;

        // 1. Header and file-extent bounds (CorruptHeaderOrPageBounds).
        if (sourceLength < d.PageSize)
        {
            entries.Add(new SalvageEntry(
                StartOffset: 0,
                Length: sourceLength,
                PageNumbers: sourceLength > 0 ? [0u] : [],
                NativeObjectId: null,
                ObjectName: null,
                DamageClass: DamageClass.CorruptHeaderOrPageBounds,
                OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                RecoveryAction: "RefuseTruncatedHeader",
                DestinationAssociation: null,
                DefectEvidence: $"Source length {sourceLength} is shorter than one {d.PageSize}-byte page."));
            return UnrecoverableReport(null, sourceLength, sha256, 0, isEncrypted: false, entries, suppressedObjectCount);
        }

        ulong pageCountLong = (ulong)(sourceLength / d.PageSize);
        if (pageCountLong > uint.MaxValue)
        {
            entries.Add(new SalvageEntry(
                StartOffset: 0,
                Length: sourceLength,
                PageNumbers: [],
                NativeObjectId: null,
                ObjectName: null,
                DamageClass: DamageClass.CorruptHeaderOrPageBounds,
                OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                RecoveryAction: "RefuseUnaddressablePageCount",
                DestinationAssociation: null,
                DefectEvidence: $"Source page count {pageCountLong} exceeds maximum addressable 32-bit page number ({uint.MaxValue})."));
            return UnrecoverableReport(null, sourceLength, sha256, 0, isEncrypted: false, entries, suppressedObjectCount);
        }
        uint pageCount = (uint)pageCountLong;
        int trailingBytes = (int)(sourceLength % d.PageSize);
        if (trailingBytes != 0)
        {
            long trailingOffset = (long)pageCount * d.PageSize;
            entries.Add(new SalvageEntry(
                StartOffset: trailingOffset,
                Length: trailingBytes,
                PageNumbers: [pageCount],
                NativeObjectId: null,
                ObjectName: null,
                DamageClass: DamageClass.CorruptHeaderOrPageBounds,
                OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                RecoveryAction: "DropIncompleteTrailingPage",
                DestinationAssociation: null,
                DefectEvidence: $"Source has {trailingBytes} trailing bytes past page {pageCount - 1}."));
        }

        ReadOnlySpan<byte> srcPage0 = sourceImage.GetPage(0).Span;
        ProfileRefusal refusal = ProfileSelector.Select(srcPage0, out FileProfile? profile, d);
        if (refusal != ProfileRefusal.None || profile is null)
        {
            entries.Add(new SalvageEntry(
                StartOffset: 0,
                Length: d.PageSize,
                PageNumbers: [0u],
                NativeObjectId: null,
                ObjectName: null,
                DamageClass: DamageClass.CorruptHeaderOrPageBounds,
                OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                RecoveryAction: "RefuseUnrecognizedHeader",
                DestinationAssociation: null,
                DefectEvidence: $"Header profile selection failed: {refusal}."));
            return UnrecoverableReport(null, sourceLength, sha256, pageCount, isEncrypted: false, entries, suppressedObjectCount);
        }

        if (profile.Format != FileFormat.Jet4 && !profile.IsAce)
        {
            entries.Add(new SalvageEntry(
                StartOffset: 0,
                Length: d.PageSize,
                PageNumbers: [0u],
                NativeObjectId: null,
                ObjectName: null,
                DamageClass: DamageClass.CorruptHeaderOrPageBounds,
                OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                RecoveryAction: "RefuseUnsupportedFormatProfile",
                DestinationAssociation: null,
                DefectEvidence: $"Format profile {profile.Format} is outside the plaintext ACCDB / Jet 4 audit boundary."));
            return UnrecoverableReport(profile.Format, sourceLength, sha256, pageCount, isEncrypted: false, entries, suppressedObjectCount);
        }

        DatabaseProtectionInfo? protection = DatabaseProtection.Inspect(srcPage0, d);
        if (protection is null || protection.Kind != DatabaseProtectionKind.None)
        {
            entries.Add(new SalvageEntry(
                StartOffset: 0,
                Length: d.PageSize,
                PageNumbers: [0u],
                NativeObjectId: null,
                ObjectName: null,
                DamageClass: DamageClass.CorruptHeaderOrPageBounds,
                OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                RecoveryAction: "RefuseEncryptedOrProtectedSource",
                DestinationAssociation: null,
                DefectEvidence: protection?.FailureDetail ?? $"Source uses protection mode {protection?.Kind}; plaintext/decrypted input is required."));
            return UnrecoverableReport(profile.Format, sourceLength, sha256, pageCount, isEncrypted: true, entries, suppressedObjectCount);
        }

        DatabaseHeader srcHeader = DatabaseHeader.Decode(srcPage0, d);
        byte[] decodedPage0 = HeaderMask.Decode(srcPage0, d);
        ushort srcCodePage = BinaryPrimitives.ReadUInt16LittleEndian(decodedPage0.AsSpan(DatabaseHeaderEncoder.CodePageOffset));
        ulong creationDateBits = BinaryPrimitives.ReadUInt64LittleEndian(decodedPage0.AsSpan(DatabaseHeaderEncoder.CreationDateOffset));
        byte[] srcSidKeystream = new byte[2];
        DatabaseHeaderEncoder.DeriveSidKeystream(decodedPage0, srcSidKeystream);

        uint catalogRoot = d.Catalog.ObjectTableRoot;
        if (pageCount <= catalogRoot)
        {
            entries.Add(new SalvageEntry(
                StartOffset: 0,
                Length: sourceLength,
                PageNumbers: [0u],
                NativeObjectId: (int)catalogRoot,
                ObjectName: "MSysObjects",
                DamageClass: DamageClass.CorruptHeaderOrPageBounds,
                OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                RecoveryAction: "RefuseMissingCatalogRoot",
                DestinationAssociation: null,
                DefectEvidence: $"File has only {pageCount} pages; catalog root page {catalogRoot} is missing."));
            return UnrecoverableReport(profile.Format, sourceLength, sha256, pageCount, isEncrypted: false, entries, suppressedObjectCount);
        }

        ReadOnlySpan<byte> page2Span = PageSpan(sourceImage, catalogRoot, d);
        if (page2Span[d.DataPage.Kind.Offset] != 0x02)
        {
            entries.Add(new SalvageEntry(
                StartOffset: (long)catalogRoot * d.PageSize,
                Length: d.PageSize,
                PageNumbers: [catalogRoot],
                NativeObjectId: (int)catalogRoot,
                ObjectName: "MSysObjects",
                DamageClass: DamageClass.CorruptHeaderOrPageBounds,
                OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                RecoveryAction: "RefuseNonPlaintextOrCorruptCatalogRoot",
                DestinationAssociation: null,
                DefectEvidence: $"Catalog root page {catalogRoot} has kind 0x{page2Span[d.DataPage.Kind.Offset]:X2}, expected 0x02 (TableDef)."));
            return UnrecoverableReport(profile.Format, sourceLength, sha256, pageCount, isEncrypted: false, entries, suppressedObjectCount);
        }

        // Physical page ownership map: every owned page -> all competing owner claims (deduplicated),
        // paired with a 2 MiB flat PageBitset for O(1) membership and 64-pages/instruction orphan scanning (A-04 §6.4, P6).
        var pageOwnership = new Dictionary<uint, List<PageOwnerClaim>>();
        var claimedBitset = new PageBitset(pageCount);
        void AddClaim(uint p, int objId, string objName, string role, int? indexNumber = null)
        {
            if (p >= pageCount) return;
            claimedBitset.Set(p);
            if (!pageOwnership.TryGetValue(p, out List<PageOwnerClaim>? list))
            {
                list = [];
                pageOwnership[p] = list;
            }
            var claim = new PageOwnerClaim(objId, objName, role, indexNumber);
            if (!list.Contains(claim))
            {
                list.Add(claim);
            }
        }

        AddClaim(0, HeaderOwnerId, HeaderOwnerName, "Header");
        AddClaim(d.Map.GlobalMapPage, SystemGlobalOwnerId, SystemGlobalOwnerName, "GlobalMap");

        // 1b. Large-File Mode Page 0 0x80 seal invariant (A-04 §§2.3, 6.4, Astra C1):
        //     unsealed ACCDB > 524,287 pages is a hazard state (UnsealedOversizedRecovery).
        if (profile.IsAce && !profile.IsLargeFileSealed && pageCount > LargeFileMode.StandardMaxPages)
        {
            entries.Add(new SalvageEntry(
                StartOffset: 0,
                Length: d.PageSize,
                PageNumbers: [0u],
                NativeObjectId: HeaderOwnerId,
                ObjectName: HeaderOwnerName,
                DamageClass: DamageClass.AllocationMismatch,
                OutcomeKind: SalvageOutcomeKind.Uncertain,
                RecoveryAction: "ReportUnsealedOversizedAccdb",
                DestinationAssociation: null,
                DefectEvidence: $"ACCDB has {pageCount} pages (> {LargeFileMode.StandardMaxPages}) without Page 0 0x80 LargeActive safety seal (Astra C1 UnsealedOversizedRecovery)."));
        }
        if (profile.IsAce && pageCount > LargeFileMode.LargeFileMaxPages)
        {
            entries.Add(new SalvageEntry(
                StartOffset: 0,
                Length: d.PageSize,
                PageNumbers: [0u],
                NativeObjectId: HeaderOwnerId,
                ObjectName: HeaderOwnerName,
                DamageClass: DamageClass.CorruptHeaderOrPageBounds,
                OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                RecoveryAction: "RefuseExceeds64GiBCeiling",
                DestinationAssociation: null,
                DefectEvidence: $"ACCDB has {pageCount} pages exceeding the 64 GiB ({LargeFileMode.LargeFileMaxPages}-page) RowLocator ceiling."));
            return UnrecoverableReport(profile.Format, sourceLength, sha256, pageCount, isEncrypted: false, entries, suppressedObjectCount);
        }

        // 2. Audit Page 1 global allocation map using a 2 MiB flat PageBitset (no multi-million-element HashSet).
        var globalFreePages = new PageBitset(pageCount);
        var globalMapBitmaps = new HashSet<uint>();
        bool globalMapValid = AuditGlobalAllocationMap(
            sourceImage, pageCount, d, globalFreePages, globalMapBitmaps, entries);
        foreach (uint bmp in globalMapBitmaps)
        {
            AddClaim(bmp, SystemGlobalOwnerId, SystemGlobalOwnerName, "GlobalMapBitmap");
        }

        // 3. Decode & audit MSysObjects (page 2).
        long totalSalvageBudget = policy.MaxTotalSalvageBytes;
        TableDefinition? objectsDef = TryDecodeTableDef(sourceImage, catalogRoot, pageCount, d, out string? objTdefFail);
        if (objectsDef is null)
        {
            entries.Add(new SalvageEntry(
                StartOffset: (long)catalogRoot * d.PageSize,
                Length: d.PageSize,
                PageNumbers: [catalogRoot],
                NativeObjectId: (int)catalogRoot,
                ObjectName: "MSysObjects",
                DamageClass: DamageClass.CorruptHeaderOrPageBounds,
                OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                RecoveryAction: "RefuseCorruptCatalogTableDef",
                DestinationAssociation: null,
                DefectEvidence: $"MSysObjects TableDef decode failed: {objTdefFail}."));
            claimedBitset.Set(catalogRoot);
            AuditOrphanPages(sourceImage, pageCount, d, claimedBitset, globalFreePages, entries, ref suppressedObjectCount);
            return UnrecoverableReport(profile.Format, sourceLength, sha256, pageCount, isEncrypted: false, entries, suppressedObjectCount);
        }

        // Record ownership of MSysObjects and audit its rows (handling per-row/LVAL damage conservatively).
        bool srcIsAccdb = profile.IsAce;
        var srcObjects = new List<DatabaseCompactor.SourceObjectRow>();
        var suppressedObjectIds = new HashSet<int>();
        var suppressedTableNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var suppressedQueryIds = new HashSet<int>();
        bool systemIndexNeedsRebuild = false;

        bool msysObjectsReadable = AuditMSysObjectsTable(
            sourceImage, pageCount, objectsDef, srcHeader.SortOrder, srcSidKeystream, srcIsAccdb, policy, d,
            ref totalSalvageBudget, AddClaim, entries, srcObjects, suppressedObjectIds, suppressedTableNames,
            ref rebuiltIndexCount, ref suppressedObjectCount, out bool msysObjectsIndexRebuilt);
        if (msysObjectsIndexRebuilt)
        {
            systemIndexNeedsRebuild = true;
        }
        if (!msysObjectsReadable)
        {
            AuditOrphanPages(sourceImage, pageCount, d, claimedBitset, globalFreePages, entries, ref suppressedObjectCount);
            return UnrecoverableReport(profile.Format, sourceLength, sha256, pageCount, isEncrypted: false, entries, suppressedObjectCount);
        }

        // 3b. Sealed LargeActive ACCDB orphan-property check (A-04 §2.3): flag missing CalcDbLargeFile property on MSysDb.
        if (profile.IsAce && profile.IsLargeFileSealed)
        {
            DatabaseCompactor.SourceObjectRow? msysDbRow = srcObjects.FirstOrDefault(static o =>
                o.Id == 0x10000000 && string.Equals(o.Name, "MSysDb", StringComparison.Ordinal));
            bool hasLargeProp = msysDbRow?.LvPropPayload is { Length: > 0 } propBytes
                && LargeFileProperty.TryReadFromBlob(propBytes, out bool? propVal, out _)
                && propVal == true;
            if (!hasLargeProp)
            {
                entries.Add(new SalvageEntry(
                    StartOffset: 2L * d.PageSize,
                    Length: d.PageSize,
                    PageNumbers: [2u],
                    NativeObjectId: 0x10000000,
                    ObjectName: "MSysDb",
                    DamageClass: DamageClass.BrokenCatalogLink,
                    OutcomeKind: SalvageOutcomeKind.Uncertain,
                    RecoveryAction: "ReportMissingCalcDbLargeFileOnSealedFile",
                    DestinationAssociation: null,
                    DefectEvidence: "Page 0 carries the 0x80 LargeActive safety seal, but MSysDb.LvProp is missing CalcDbLargeFile = True."));
            }
        }

        // 4. Audit remaining core system tables: MSysACEs (3), MSysQueries (4), MSysRelationships (5), MSysComplexColumns (18).
        TableDefinition? acesDef = TryDecodeTableDef(sourceImage, 3, pageCount, d, out string? acesTdefFail);
        string? acesColFail = null;
        var srcAces = new List<DatabaseCompactor.SourceAceRow>();
        if (acesDef is null || !HasRequiredUniqueColumns(acesDef, out acesColFail, "ObjectId", "ACM", "FInheritable", "SID"))
        {
            entries.Add(new SalvageEntry(
                StartOffset: 3L * d.PageSize,
                Length: d.PageSize,
                PageNumbers: [3u],
                NativeObjectId: 3,
                ObjectName: "MSysACEs",
                DamageClass: DamageClass.CorruptHeaderOrPageBounds,
                OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                RecoveryAction: "RefuseCorruptSystemTableDef",
                DestinationAssociation: null,
                DefectEvidence: $"MSysACEs TableDef invalid: {acesTdefFail ?? acesColFail}."));
            return UnrecoverableReport(profile.Format, sourceLength, sha256, pageCount, isEncrypted: false, entries, suppressedObjectCount);
        }
        if (!AuditCoreSystemTable(
                sourceImage, pageCount, acesDef, 3, "MSysACEs", srcHeader.SortOrder, policy, d,
                ref totalSalvageBudget, AddClaim, entries, out List<(DatabaseCompactor.SourceRawRow Row, RowId Root)> aceRawRows,
                ref rebuiltIndexCount, out bool acesIndexRebuilt))
        {
            return UnrecoverableReport(profile.Format, sourceLength, sha256, pageCount, isEncrypted: false, entries, suppressedObjectCount);
        }
        if (acesIndexRebuilt) systemIndexNeedsRebuild = true;
        PopulateSourceAces(acesDef, aceRawRows, srcSidKeystream, srcAces);

        TableDefinition? queriesDef = TryDecodeTableDef(sourceImage, 4, pageCount, d, out string? qTdefFail);
        string? qColFail = null;
        var srcQueries = new List<DatabaseCompactor.SourceRawRow>();
        if (queriesDef is null || !HasRequiredUniqueColumns(queriesDef, out qColFail, "ObjectId", "Attribute", "Expression"))
        {
            entries.Add(new SalvageEntry(
                StartOffset: 4L * d.PageSize,
                Length: d.PageSize,
                PageNumbers: [4u],
                NativeObjectId: 4,
                ObjectName: "MSysQueries",
                DamageClass: DamageClass.CorruptHeaderOrPageBounds,
                OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                RecoveryAction: "SuppressDamagedSystemQueriesTable",
                DestinationAssociation: null,
                DefectEvidence: $"MSysQueries TableDef invalid: {qTdefFail ?? qColFail}."));
            return UnrecoverableReport(profile.Format, sourceLength, sha256, pageCount, isEncrypted: false, entries, suppressedObjectCount);
        }
        AuditMSysQueriesTable(
            sourceImage, pageCount, queriesDef, srcHeader.SortOrder, policy, d,
            ref totalSalvageBudget, AddClaim, entries, srcQueries, suppressedQueryIds,
            ref rebuiltIndexCount, ref suppressedObjectCount, out bool qIndexRebuilt);
        if (qIndexRebuilt) systemIndexNeedsRebuild = true;

        TableDefinition? relsDef = TryDecodeTableDef(sourceImage, 5, pageCount, d, out string? rTdefFail);
        string? rColFail = null;
        var srcRels = new List<DatabaseCompactor.SourceRawRow>();
        if (relsDef is null || !HasRequiredUniqueColumns(relsDef, out rColFail, "szRelationship", "szObject", "szColumn", "szReferencedObject", "szReferencedColumn", "grbit", "icolumn", "ccolumn"))
        {
            entries.Add(new SalvageEntry(
                StartOffset: 5L * d.PageSize,
                Length: d.PageSize,
                PageNumbers: [5u],
                NativeObjectId: 5,
                ObjectName: "MSysRelationships",
                DamageClass: DamageClass.CorruptHeaderOrPageBounds,
                OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                RecoveryAction: "RefuseCorruptSystemRelationshipsTable",
                DestinationAssociation: null,
                DefectEvidence: $"MSysRelationships TableDef invalid: {rTdefFail ?? rColFail}."));
            return UnrecoverableReport(profile.Format, sourceLength, sha256, pageCount, isEncrypted: false, entries, suppressedObjectCount);
        }
        if (!AuditCoreSystemTable(
                sourceImage, pageCount, relsDef, 5, "MSysRelationships", srcHeader.SortOrder, policy, d,
                ref totalSalvageBudget, AddClaim, entries, out List<(DatabaseCompactor.SourceRawRow Row, RowId Root)> relRawRows,
                ref rebuiltIndexCount, out bool relIndexRebuilt))
        {
            return UnrecoverableReport(profile.Format, sourceLength, sha256, pageCount, isEncrypted: false, entries, suppressedObjectCount);
        }
        if (relIndexRebuilt) systemIndexNeedsRebuild = true;
        foreach ((DatabaseCompactor.SourceRawRow r, _) in relRawRows)
        {
            srcRels.Add(r);
        }

        TableDefinition? complexColsDef = null;
        var srcComplexCols = new List<DatabaseCompactor.SourceRawRow>();
        if (srcIsAccdb)
        {
            foreach (DatabaseCompactor.SourceObjectRow obj in srcObjects)
            {
                if (obj.Type != d.Catalog.LocalTableType) continue;
                if (!DatabaseCompactor.AccdbComplexSystemTableIds.Contains(obj.Id)) continue;
                if (!obj.Name.StartsWith("MSysComplex", StringComparison.Ordinal)) continue;

                TableDefinition? cdef = TryDecodeTableDef(sourceImage, (uint)obj.Id, pageCount, d, out string? cFail);
                string? cColFail = null;
                if (cdef is null
                    || (obj.Id == 18
                        && obj.Name == "MSysComplexColumns"
                        && !HasRequiredUniqueColumns(cdef, out cColFail, "ComplexID", "ComplexTypeObjectID", "ConceptualTableID", "FlatTableID", "ColumnName")))
                {
                    entries.Add(new SalvageEntry(
                        StartOffset: (long)obj.Id * d.PageSize,
                        Length: d.PageSize,
                        PageNumbers: [(uint)obj.Id],
                        NativeObjectId: obj.Id,
                        ObjectName: obj.Name,
                        DamageClass: DamageClass.CorruptHeaderOrPageBounds,
                        OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                        RecoveryAction: "RecordDamagedComplexSystemTable",
                        DestinationAssociation: null,
                        DefectEvidence: $"Complex system table '{obj.Name}' (page {obj.Id}) decode failed: {cFail ?? cColFail}."));
                    continue;
                }
                if (AuditCoreSystemTable(
                        sourceImage, pageCount, cdef, obj.Id, obj.Name, srcHeader.SortOrder, policy, d,
                        ref totalSalvageBudget, AddClaim, entries, out List<(DatabaseCompactor.SourceRawRow Row, RowId Root)> cRawRows,
                        ref rebuiltIndexCount, out bool cIndexRebuilt))
                {
                    if (cIndexRebuilt) systemIndexNeedsRebuild = true;
                    if (obj.Id == 18 && obj.Name == "MSysComplexColumns")
                    {
                        complexColsDef = cdef;
                        foreach ((DatabaseCompactor.SourceRawRow r, _) in cRawRows)
                        {
                            srcComplexCols.Add(r);
                        }
                    }
                }
            }
        }

        // 5. Audit all user local tables referenced in MSysObjects.
        var auditedTables = new List<AuditedTable>();
        foreach (DatabaseCompactor.SourceObjectRow obj in srcObjects)
        {
            if (obj.Type != d.Catalog.LocalTableType) continue;
            if (DatabaseCompactor.CoreSystemTableIds.Contains(obj.Id)) continue;
            if (srcIsAccdb && DatabaseCompactor.AccdbComplexSystemTableIds.Contains(obj.Id) && obj.Name.StartsWith("MSysComplex", StringComparison.Ordinal)) continue;
            if (suppressedObjectIds.Contains(obj.Id)) continue;

            AuditedTable audited = AuditUserTable(
                sourceImage, pageCount, obj, srcHeader.SortOrder, policy, d,
                ref totalSalvageBudget, AddClaim, entries, ref suppressedObjectCount);
            auditedTables.Add(audited);
        }

        // 6. Cross-object duplicate physical page ownership audit (F-175: preserve ALL competing claims, never traversal-first!).
        var contestedObjects = new HashSet<int>();
        var contestedIndexKeys = new HashSet<(int ObjectId, int IndexNumber)>();
        foreach ((uint pageNum, List<PageOwnerClaim> claims) in pageOwnership.OrderBy(static kv => kv.Key))
        {
            if (claims.Count <= 1) continue;

            // Distinct owners: either different ObjectIds, OR different non-overlapping roles/indexes on the same object.
            // Note: Table.OwnedMap may include its own Table's LVAL/Index pages per RowResolver.Scan, so we only
            // emit Data claims when a page is not an LVAL/Index page of that same table. Any remaining multi-claim is genuine conflict.
            bool hasDistinctConflict = HasCompetingOwnershipConflict(claims);
            if (!hasDistinctConflict) continue;

            string competingSummary = string.Join("; ", claims
                .OrderBy(static c => c.ObjectId)
                .ThenBy(static c => c.ObjectName, StringComparer.Ordinal)
                .ThenBy(static c => c.Role, StringComparer.Ordinal)
                .Select(static c => c.IndexNumber is int ix ? $"{c.ObjectName}(id={c.ObjectId},{c.Role}#{ix})" : $"{c.ObjectName}(id={c.ObjectId},{c.Role})"));

            foreach (PageOwnerClaim claim in claims
                .OrderBy(static c => c.ObjectId)
                .ThenBy(static c => c.ObjectName, StringComparer.Ordinal)
                .ThenBy(static c => c.Role, StringComparer.Ordinal)
                .ThenBy(static c => c.IndexNumber ?? -1))
            {
                entries.Add(new SalvageEntry(
                    StartOffset: (long)pageNum * d.PageSize,
                    Length: d.PageSize,
                    PageNumbers: [pageNum],
                    NativeObjectId: claim.ObjectId,
                    ObjectName: claim.ObjectName,
                    DamageClass: DamageClass.DuplicatePageOwnership,
                    OutcomeKind: SalvageOutcomeKind.Uncertain,
                    RecoveryAction: "PreserveCompetingOwnershipClaims",
                    DestinationAssociation: null,
                    DefectEvidence: $"Physical page {pageNum} has competing ownership claims [{competingSummary}]; first traversal order is not trusted."));

                if (claim.Role is "Data" or "Lval" or "TableDef" or "UsageMap" or "UsageBitmap")
                {
                    contestedObjects.Add(claim.ObjectId);
                }
                else if (claim.Role == "Index" && claim.IndexNumber is int ixNum)
                {
                    contestedIndexKeys.Add((claim.ObjectId, ixNum));
                }
            }
        }

        // Apply ownership conflict results to audited tables BEFORE deciding index rebuilds!
        foreach (AuditedTable at in auditedTables)
        {
            if (contestedObjects.Contains(at.ObjectRow.Id))
            {
                at.HasOwnershipConflict = true;
                at.AllRowsVerifiedComplete = false;
                if (!at.IsSuppressed)
                {
                    at.IsSuppressed = true;
                    suppressedObjectCount++;
                }
                suppressedObjectIds.Add(at.ObjectRow.Id);
                suppressedTableNames.Add(at.ObjectRow.Name);
            }
            else if (at.Definition is not null)
            {
                foreach (PhysicalIndex phys in at.Definition.PhysicalIndexes)
                {
                    if (contestedIndexKeys.Contains((at.ObjectRow.Id, phys.Number)))
                    {
                        at.HasOwnershipConflict = true;
                        if (!at.UnsupportedOrCorruptIndexPhysicalNumbers.Contains(phys.Number))
                        {
                            at.UnsupportedOrCorruptIndexPhysicalNumbers.Add(phys.Number);
                        }
                    }
                }
            }

            if (at.IsSuppressed)
            {
                suppressedObjectIds.Add(at.ObjectRow.Id);
                suppressedTableNames.Add(at.ObjectRow.Name);
            }
        }

        // Never trust first traversal order on DuplicatePageOwnership for core system tables (F-175):
        // MSysObjects (2), MSysACEs (3), MSysQueries (4), MSysRelationships (5), or MSysComplexColumns (18).
        List<int> contestedCoreIds =
        [
            .. DatabaseCompactor.CoreSystemTableIds.Where(contestedObjects.Contains).Order(),
        ];
        if (srcIsAccdb && contestedObjects.Contains(18))
        {
            contestedCoreIds.Add(18);
        }
        if (contestedCoreIds.Count > 0)
        {
            string coreNames = string.Join(", ", contestedCoreIds.Select(static id => id switch
            {
                2 => "MSysObjects",
                3 => "MSysACEs",
                4 => "MSysQueries",
                5 => "MSysRelationships",
                18 => "MSysComplexColumns",
                _ => $"SystemTable#{id}",
            }));
            entries.Add(new SalvageEntry(
                StartOffset: (long)contestedCoreIds[0] * d.PageSize,
                Length: d.PageSize,
                PageNumbers: [.. contestedCoreIds.Select(static id => (uint)id)],
                NativeObjectId: contestedCoreIds[0],
                ObjectName: coreNames,
                DamageClass: DamageClass.DuplicatePageOwnership,
                OutcomeKind: SalvageOutcomeKind.Uncertain,
                RecoveryAction: "RefuseContestedCoreSystemTableOwnership",
                DestinationAssociation: null,
                DefectEvidence: $"Core system table(s) [{coreNames}] have contested physical page ownership; first traversal order is not trusted and contested system rows cannot be safely published (F-175)."));
            AuditOrphanPages(sourceImage, pageCount, d, claimedBitset, globalFreePages, entries, ref suppressedObjectCount);
            return UnrecoverableReport(profile.Format, sourceLength, sha256, pageCount, isEncrypted: false, entries, suppressedObjectCount);
        }

        // 7. Decide damaged index rebuilds ONLY when AllRowsVerifiedComplete && !HasDataDamage && !HasOwnershipConflict on table data!
        foreach (AuditedTable at in auditedTables)
        {
            if (at.IsSuppressed || at.Definition is null) continue;
            foreach (int physNum in at.DamagedIndexPhysicalNumbers)
            {
                if (contestedIndexKeys.Contains((at.ObjectRow.Id, physNum)))
                {
                    // Contested index page: suppress index rather than silently resolving ownership.
                    suppressedObjectCount++;
                    continue;
                }

                PhysicalIndex phys = at.Definition.PhysicalIndexes[physNum];
                string logicalNames = string.Join(",",
                    at.Definition.LogicalIndexes
                        .Where(li => li.PhysicalNumber == physNum)
                        .Select(li => li.Name)
                        .Order(StringComparer.Ordinal));
                if (string.IsNullOrEmpty(logicalNames))
                {
                    logicalNames = $"phys#{physNum}";
                }

                at.DamagedIndexDetails.TryGetValue(physNum, out (List<uint> Pages, uint FailingPage, string? Failure) ixDetail);
                uint[] ixPages = ixDetail.Pages is { Count: > 0 }
                    ? [.. ixDetail.Pages.Where(p => p > 0 && p < pageCount).Distinct().Order()]
                    : [];
                if (ixPages.Length == 0)
                {
                    ixPages = phys.RootPage > 0 && phys.RootPage < pageCount
                        ? [phys.RootPage]
                        : [(uint)at.ObjectRow.Id];
                }
                uint errPage = ixDetail.FailingPage > 0 && ixDetail.FailingPage < pageCount
                    ? ixDetail.FailingPage
                    : ixPages[0];
                string failSuffix = string.IsNullOrEmpty(ixDetail.Failure) ? string.Empty : $" ({ixDetail.Failure})";

                if (at.AllRowsVerifiedComplete && !at.HasDataDamage && policy.AllowIndexRebuildOnVerifiedRows)
                {
                    rebuiltIndexCount++;
                    entries.Add(new SalvageEntry(
                        StartOffset: (long)errPage * d.PageSize,
                        Length: d.PageSize,
                        PageNumbers: ixPages,
                        NativeObjectId: at.ObjectRow.Id,
                        ObjectName: at.ObjectRow.Name,
                        DamageClass: DamageClass.DamagedIndexWithVerifiedRows,
                        OutcomeKind: SalvageOutcomeKind.VerifiedRetained,
                        RecoveryAction: "RebuildIndexFromVerifiedRows",
                        DestinationAssociation: $"table:{at.ObjectRow.Name};index:{logicalNames}",
                        DefectEvidence: $"Physical index {physNum} ({logicalNames}) on table '{at.ObjectRow.Name}' was damaged{failSuffix} while all {at.VerifiedRows.Count} table rows verified complete."));
                }
                else
                {
                    // Data rows also damaged or rebuild disabled -> do NOT claim complete verified rows!
                    suppressedObjectCount++;
                    if (!at.UnsupportedOrCorruptIndexPhysicalNumbers.Contains(physNum))
                    {
                        at.UnsupportedOrCorruptIndexPhysicalNumbers.Add(physNum);
                    }
                    entries.Add(new SalvageEntry(
                        StartOffset: (long)errPage * d.PageSize,
                        Length: d.PageSize,
                        PageNumbers: ixPages,
                        NativeObjectId: at.ObjectRow.Id,
                        ObjectName: at.ObjectRow.Name,
                        DamageClass: DamageClass.DamagedIndexWithVerifiedRows,
                        OutcomeKind: SalvageOutcomeKind.Uncertain,
                        RecoveryAction: "SuppressDamagedIndexWithoutCompleteRowClaim",
                        DestinationAssociation: null,
                        DefectEvidence: $"Physical index {physNum} ({logicalNames}) on table '{at.ObjectRow.Name}' is damaged{failSuffix} and table rows are not independently verified complete; index not rebuilt as complete."));
                }
            }
        }

        // 7b. Audit cross-table catalog references against srcObjects (MSysQueries, MSysRelationships, MSysACEs, MSysComplexColumns, SQL CHECK).
        AuditCrossTableCatalogLinks(
            srcObjects,
            srcAces,
            queriesDef,
            srcQueries,
            relsDef,
            srcRels,
            complexColsDef,
            srcComplexCols,
            suppressedObjectIds,
            suppressedQueryIds,
            d,
            entries);

        // 8. Check Global Free Map discrepancies against claimed pages (O(owned) via flat 2 MiB PageBitset).
        if (globalMapValid)
        {
            foreach (uint ownedPage in pageOwnership.Keys.Order())
            {
                if (globalFreePages.Test(ownedPage))
                {
                    List<PageOwnerClaim> claimants = pageOwnership[ownedPage];
                    string who = string.Join(", ", claimants.Select(c => $"{c.ObjectName}({c.Role})"));
                    entries.Add(new SalvageEntry(
                        StartOffset: (long)ownedPage * d.PageSize,
                        Length: d.PageSize,
                        PageNumbers: [ownedPage],
                        NativeObjectId: claimants[0].ObjectId,
                        ObjectName: claimants[0].ObjectName,
                        DamageClass: DamageClass.AllocationMismatch,
                        OutcomeKind: SalvageOutcomeKind.Uncertain,
                        RecoveryAction: "ReportOwnedPageMarkedFreeInGlobalMap",
                        DestinationAssociation: null,
                        DefectEvidence: $"Page {ownedPage} is marked free in Page 1 global map yet claimed by {who}."));
                }
            }
        }

        // 9. Audit unvisited pages: recognizable orphan TDEF/data pages -> BrokenCatalogLink (Uncertain),
        //    other unvisited allocated pages -> AllocationMismatch (Uncertain, never blindly assumed free!).
        AuditOrphanPages(sourceImage, pageCount, d, claimedBitset, globalFreePages, entries, ref suppressedObjectCount);

        bool hasAnyDamage = entries.Count > 0;
        return new DamageAuditReport
        {
            Format = profile.Format,
            SortOrder = srcHeader.SortOrder,
            CodePage = srcCodePage,
            CreationDateBits = creationDateBits,
            SidKeystream = srcSidKeystream,
            SourceLength = sourceLength,
            SourceSha256 = sha256,
            PageCount = pageCount,
            IsUnrecoverable = false,
            IsEncryptedOrProtected = false,
            HasAnyDamage = hasAnyDamage,
            Entries = entries,
            RebuiltIndexCount = rebuiltIndexCount,
            SuppressedObjectCount = suppressedObjectCount,
            SourceObjects = srcObjects,
            SourceAces = srcAces,
            QueriesDef = queriesDef,
            QueriesRows = srcQueries,
            RelationshipsDef = relsDef,
            RelationshipsRows = srcRels,
            ComplexColsDef = complexColsDef,
            ComplexColsRows = srcComplexCols,
            AuditedTables = auditedTables,
            SuppressedObjectIds = suppressedObjectIds,
            SuppressedTableNames = suppressedTableNames,
            SuppressedQueryIds = suppressedQueryIds,
            SystemIndexNeedsRebuild = systemIndexNeedsRebuild,
        };
    }

    private static DamageAuditReport UnrecoverableReport(
        FileFormat? format,
        long sourceLength,
        string sha256,
        uint pageCount,
        bool isEncrypted,
        List<SalvageEntry> entries,
        int suppressedObjectCount) =>
        new()
        {
            Format = format,
            SourceLength = sourceLength,
            SourceSha256 = sha256,
            PageCount = pageCount,
            IsUnrecoverable = true,
            IsEncryptedOrProtected = isEncrypted,
            HasAnyDamage = true,
            Entries = entries,
            RebuiltIndexCount = 0,
            SuppressedObjectCount = suppressedObjectCount,
        };

    private static ReadOnlySpan<byte> PageSpan(IRepairPageSource source, uint pageNumber, FormatDescriptor d) =>
        source.GetPage(pageNumber).Span;

    private static bool HasRequiredUniqueColumns(TableDefinition table, out string? failure, params string[] requiredNames)
    {
        failure = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (ColumnDescriptor col in table.Columns)
        {
            if (!seen.Add(col.Name))
            {
                failure = $"duplicate column '{col.Name}'";
                return false;
            }
        }
        foreach (string req in requiredNames)
        {
            if (!seen.Contains(req))
            {
                failure = $"missing required column '{req}'";
                return false;
            }
        }
        return true;
    }

    private static bool HasCompetingOwnershipConflict(List<PageOwnerClaim> claims)
    {
        int firstObj = claims[0].ObjectId;
        string firstName = claims[0].ObjectName;
        string firstRole = claims[0].Role;
        int? firstIx = claims[0].IndexNumber;
        foreach (PageOwnerClaim c in claims)
        {
            if (c.ObjectId != firstObj
                || !string.Equals(c.ObjectName, firstName, StringComparison.Ordinal)
                || !string.Equals(c.Role, firstRole, StringComparison.Ordinal)
                || c.IndexNumber != firstIx)
            {
                return true;
            }
        }
        return false;
    }

    private static bool AuditGlobalAllocationMap(
        IRepairPageSource image,
        uint pageCount,
        FormatDescriptor d,
        PageBitset freePages,
        HashSet<uint> bitmapPages,
        List<SalvageEntry> entries)
    {
        ReadOnlySpan<byte> page1 = PageSpan(image, d.Map.GlobalMapPage, d);
        if (page1[d.DataPage.Kind.Offset] != 0x01 || DataPages.IsLvalPage(page1, d) || d.DataPage.Owner.Read(page1) != 1)
        {
            entries.Add(new SalvageEntry(
                StartOffset: (long)d.Map.GlobalMapPage * d.PageSize,
                Length: d.PageSize,
                PageNumbers: [d.Map.GlobalMapPage],
                NativeObjectId: SystemGlobalOwnerId,
                ObjectName: SystemGlobalOwnerName,
                DamageClass: DamageClass.AllocationMismatch,
                OutcomeKind: SalvageOutcomeKind.Uncertain,
                RecoveryAction: "AuditGlobalMapFallbackToObjectOwnership",
                DestinationAssociation: null,
                DefectEvidence: $"Page {d.Map.GlobalMapPage} header is invalid for global usage map (kind 0x{page1[d.DataPage.Kind.Offset]:X2}, owner {d.DataPage.Owner.Read(page1)})."));
            return false;
        }

        if (!ResolveGlobalUsageMapToBitset(image, new RowLocator(d.Map.GlobalMapPage, d.Map.GlobalFreeSlot), pageCount, d,
                bitmapPages, freePages, entries, out string? mapFail))
        {
            entries.Add(new SalvageEntry(
                StartOffset: (long)d.Map.GlobalMapPage * d.PageSize,
                Length: d.PageSize,
                PageNumbers: [d.Map.GlobalMapPage, .. bitmapPages],
                NativeObjectId: SystemGlobalOwnerId,
                ObjectName: SystemGlobalOwnerName,
                DamageClass: DamageClass.AllocationMismatch,
                OutcomeKind: SalvageOutcomeKind.Uncertain,
                RecoveryAction: "AuditGlobalMapFallbackToObjectOwnership",
                DestinationAssociation: null,
                DefectEvidence: $"Global allocation map slot {d.Map.GlobalFreeSlot} failed validation: {mapFail}."));
            return false;
        }

        return true;
    }

    private static bool ResolveUsageMap(
        IRepairPageSource image,
        RowLocator locator,
        uint pageCount,
        FormatDescriptor d,
        HashSet<uint> bitmapPagesOut,
        out List<uint> pagesInBounds,
        out List<uint> pagesOutOfBounds,
        out string? failure)
    {
        pagesInBounds = [];
        pagesOutOfBounds = [];
        failure = null;

        if (locator.Page == 0 || locator.Page >= pageCount)
        {
            failure = $"map page {locator.Page} is outside [1, {pageCount})";
            return false;
        }

        ReadOnlySpan<byte> mapPage = PageSpan(image, locator.Page, d);
        if (mapPage[d.DataPage.Kind.Offset] != 0x01 || DataPages.IsLvalPage(mapPage, d))
        {
            failure = $"map page {locator.Page} is not a map/data page (kind 0x{mapPage[d.DataPage.Kind.Offset]:X2})";
            return false;
        }

        SlotView? slot = DataPages.CheckedSlot(mapPage, locator.Row, d, out string? slotFailure);
        if (slot is not { } s)
        {
            failure = $"map slot ({locator.Page},{locator.Row}): {slotFailure}";
            return false;
        }

        MapDeclaration? decl = MapDeclaration.Decode(mapPage.Slice(s.Start, s.Length), d, out string? declFailure);
        if (decl is null)
        {
            failure = $"map declaration ({locator.Page},{locator.Row}): {declFailure}";
            return false;
        }

        if (decl.IsInline)
        {
            for (long bit = 0; bit < decl.InlineBitmap.Length * 8L; bit++)
            {
                if ((decl.InlineBitmap[bit / 8] & (1 << (int)(bit % 8))) != 0)
                {
                    ulong pg = decl.InlineBase + (ulong)bit;
                    if (pg < pageCount)
                    {
                        pagesInBounds.Add((uint)pg);
                    }
                    else
                    {
                        pagesOutOfBounds.Add((uint)Math.Min(pg, uint.MaxValue));
                    }
                }
            }
            return true;
        }

        if (decl.BitmapPages.Count > LargeFileMode.MaxReferenceMapPointers)
        {
            failure = $"reference usage map has {decl.BitmapPages.Count} bitmap pointers exceeding 64 GiB limit ({LargeFileMode.MaxReferenceMapPointers})";
            return false;
        }

        long perBitmap = (long)(d.PageSize - d.Map.BitmapPageBodyOffset) * 8;
        for (int i = 0; i < decl.BitmapPages.Count; i++)
        {
            uint bmpPageNum = decl.BitmapPages[i];
            if (bmpPageNum == 0)
            {
                // A-04 §6.4, N5: bmpPageNum == 0 in a Type 0x01 usage map is a valid sparse zero-hole (matching ACE and UsageMaps.Pages), never corruption.
                continue;
            }
            if (bmpPageNum >= pageCount)
            {
                failure = $"reference bitmap page {bmpPageNum} is outside [1, {pageCount})";
                return false;
            }
            if (!bitmapPagesOut.Add(bmpPageNum))
            {
                failure = $"reference bitmap page {bmpPageNum} is referenced more than once (cycle/duplicate)";
                return false;
            }
            ReadOnlySpan<byte> bmp = PageSpan(image, bmpPageNum, d);
            if (bmp[d.DataPage.Kind.Offset] != 0x05 || bmp[1] != 0x01)
            {
                failure = $"bitmap page {bmpPageNum} has kind/subtype 0x{bmp[0]:X2} 0x{bmp[1]:X2}, expected 0x05 0x01";
                return false;
            }
            ReadOnlySpan<byte> body = bmp[d.Map.BitmapPageBodyOffset..];
            long basePage = i * perBitmap;
            for (int byteIdx = 0; byteIdx < body.Length; byteIdx++)
            {
                byte v = body[byteIdx];
                if (v == 0)
                {
                    continue;
                }
                long byteBase = basePage + (byteIdx * 8L);
                for (int b = 0; b < 8; b++)
                {
                    if ((v & (1 << b)) != 0)
                    {
                        long pg = byteBase + b;
                        if ((ulong)pg < pageCount)
                        {
                            pagesInBounds.Add((uint)pg);
                        }
                        else
                        {
                            pagesOutOfBounds.Add((uint)Math.Min(pg, uint.MaxValue));
                        }
                    }
                }
            }
        }
        return true;
    }

    private static TableDefinition? TryDecodeTableDef(
        IRepairPageSource image,
        uint tdefPage,
        uint pageCount,
        FormatDescriptor d,
        out string? failure)
    {
        if (tdefPage == 0 || tdefPage >= pageCount)
        {
            failure = $"TableDef page {tdefPage} is outside [1, {pageCount})";
            return null;
        }
        ReadOnlyMemory<byte>? PageAt(uint p) => p < pageCount ? image.GetPage(p) : null;
        TableDefSegmentView? view = TableDefSegmentView.Open(tdefPage, PageAt, d, 64, out failure);
        if (view is null)
        {
            return null;
        }
        return TableDefDecoder.Decode(view, tdefPage, d, out failure);
    }

    private static bool AuditMSysObjectsTable(
        IRepairPageSource image,
        uint pageCount,
        TableDefinition table,
        TextSortOrder sortOrder,
        ReadOnlySpan<byte> srcSidKeystream,
        bool srcIsAccdb,
        RepairPolicy policy,
        FormatDescriptor d,
        ref long totalSalvageBudget,
        Action<uint, int, string, string, int?> addClaim,
        List<SalvageEntry> entries,
        List<DatabaseCompactor.SourceObjectRow> objectsOut,
        HashSet<int> suppressedObjectIds,
        HashSet<string> suppressedTableNames,
        ref int rebuiltIndexCount,
        ref int suppressedObjectCount,
        out bool indexRebuilt)
    {
        indexRebuilt = false;
        RegisterTableDefAndMapOwnership(image, pageCount, table, (int)table.FirstPage, "MSysObjects", addClaim, entries, d,
            out List<uint> dataOwnedPages, out HashSet<uint> lvalOwnedPages, out _);

        ColumnDescriptor? FindCol(string name) => table.Columns.SingleOrDefault(c => c.Name == name);
        ColumnDescriptor? colId = FindCol("Id");
        ColumnDescriptor? colParent = FindCol("ParentId");
        ColumnDescriptor? colName = FindCol("Name");
        ColumnDescriptor? colType = FindCol("Type");
        ColumnDescriptor? colFlags = FindCol("Flags");
        if (colId is null || colParent is null || colName is null || colType is null || colFlags is null)
        {
            entries.Add(new SalvageEntry(
                StartOffset: (long)table.FirstPage * d.PageSize,
                Length: d.PageSize,
                PageNumbers: [table.FirstPage],
                NativeObjectId: (int)table.FirstPage,
                ObjectName: "MSysObjects",
                DamageClass: DamageClass.CorruptHeaderOrPageBounds,
                OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                RecoveryAction: "RefuseMissingRequiredCatalogColumns",
                DestinationAssociation: null,
                DefectEvidence: "MSysObjects is missing one or more required columns (Id, ParentId, Name, Type, Flags)."));
            return false;
        }

        ColumnDescriptor? colDateCreate = FindCol("DateCreate");
        ColumnDescriptor? colDateUpdate = FindCol("DateUpdate");
        ColumnDescriptor? colOwner = FindCol("Owner");
        ColumnDescriptor? colConnect = FindCol("Connect");
        ColumnDescriptor? colDatabase = FindCol("Database");
        ColumnDescriptor? colForeignName = FindCol("ForeignName");
        ColumnDescriptor? colLv = FindCol("Lv");
        ColumnDescriptor? colLvExtra = FindCol("LvExtra");
        ColumnDescriptor? colLvModule = FindCol("LvModule");
        ColumnDescriptor? colLvProp = FindCol("LvProp");
        ColumnDescriptor? colRmtLong = FindCol("RmtInfoLong");
        ColumnDescriptor? colRmtShort = FindCol("RmtInfoShort");

        bool allRowsVerified = true;
        var verifiedRows = new List<(DatabaseCompactor.SourceRawRow Row, RowId Root)>();
        var indexOwnedGuess = new HashSet<uint>();
        foreach (PhysicalIndex phys in table.PhysicalIndexes)
        {
            if (ResolveUsageMap(image, phys.OwnedMap, pageCount, d, new HashSet<uint>(), out List<uint> ixPages, out _, out _))
            {
                foreach (uint p in ixPages) indexOwnedGuess.Add(p);
            }
        }

        foreach (uint dp in dataOwnedPages)
        {
            if (dp == 0 || dp >= pageCount)
            {
                allRowsVerified = false;
                continue;
            }
            ReadOnlySpan<byte> page = PageSpan(image, dp, d);
            byte kind = page[d.DataPage.Kind.Offset];
            if (kind == 0x01 && DataPages.IsLvalPage(page, d) && lvalOwnedPages.Contains(dp))
            {
                continue;
            }
            if ((kind == 0x03 || kind == 0x04) && indexOwnedGuess.Contains(dp))
            {
                continue;
            }
            if (kind != 0x01 || DataPages.IsLvalPage(page, d))
            {
                allRowsVerified = false;
                entries.Add(new SalvageEntry(
                    StartOffset: (long)dp * d.PageSize,
                    Length: d.PageSize,
                    PageNumbers: [dp],
                    NativeObjectId: (int)table.FirstPage,
                    ObjectName: "MSysObjects",
                    DamageClass: kind == d.DataPage.ReleasedDataKind ? DamageClass.AllocationMismatch : DamageClass.CorruptHeaderOrPageBounds,
                    OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                    RecoveryAction: "SuppressInvalidDataPage",
                    DestinationAssociation: null,
                    DefectEvidence: $"MSysObjects OwnedMap page {dp} has unexpected kind 0x{kind:X2} (not an ordinary data page)."));
                continue;
            }
            uint owner = (uint)d.DataPage.Owner.Read(page);
            if (owner != table.FirstPage)
            {
                allRowsVerified = false;
                entries.Add(new SalvageEntry(
                    StartOffset: (long)dp * d.PageSize,
                    Length: d.PageSize,
                    PageNumbers: [dp],
                    NativeObjectId: (int)table.FirstPage,
                    ObjectName: "MSysObjects",
                    DamageClass: DamageClass.BrokenCatalogLink,
                    OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                    RecoveryAction: "RejectForeignCatalogDataPage",
                    DestinationAssociation: null,
                    DefectEvidence: $"Catalog data page {dp} has owner {owner}, expected {table.FirstPage}."));
                continue;
            }
            addClaim(dp, (int)table.FirstPage, "MSysObjects", "Data", null);

            int rowCount = (int)d.DataPage.RowCount.Read(page);
            if (rowCount > d.DataPage.ReaderSlotCapacity)
            {
                allRowsVerified = false;
                entries.Add(new SalvageEntry(
                    StartOffset: (long)dp * d.PageSize,
                    Length: d.PageSize,
                    PageNumbers: [dp],
                    NativeObjectId: (int)table.FirstPage,
                    ObjectName: "MSysObjects",
                    DamageClass: DamageClass.CorruptHeaderOrPageBounds,
                    OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                    RecoveryAction: "RefuseCorruptCatalogPageSlotCount",
                    DestinationAssociation: null,
                    DefectEvidence: $"MSysObjects data page {dp} has {rowCount} slots exceeding {d.DataPage.ReaderSlotCapacity}."));
                return false;
            }

            for (int slotIdx = 0; slotIdx < rowCount; slotIdx++)
            {
                var root = new RowId(dp, (byte)slotIdx);
                if (!TryResolveRowBody(image, pageCount, table.FirstPage, root, d, out byte[]? body, out bool deleted, out List<uint> overflowPages, out string? resFail))
                {
                    allRowsVerified = false;
                    entries.Add(new SalvageEntry(
                        StartOffset: (long)dp * d.PageSize,
                        Length: d.PageSize,
                        PageNumbers: [dp, .. overflowPages],
                        NativeObjectId: (int)table.FirstPage,
                        ObjectName: "MSysObjects",
                        DamageClass: DamageClass.CorruptHeaderOrPageBounds,
                        OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                        RecoveryAction: "SuppressUnreadableCatalogRow",
                        DestinationAssociation: null,
                        DefectEvidence: $"MSysObjects row {root} overflow/slot resolution failed: {resFail}."));
                    suppressedObjectCount++;
                    continue;
                }
                if (deleted || body is null) continue;
                foreach (uint op in overflowPages)
                {
                    addClaim(op, (int)table.FirstPage, "MSysObjects", "Data", null);
                }

                if (!RowEnvelope.TryOpen(body, d, out RowEnvelope env, out string? envFail))
                {
                    allRowsVerified = false;
                    entries.Add(new SalvageEntry(
                        StartOffset: (long)dp * d.PageSize,
                        Length: d.PageSize,
                        PageNumbers: [dp],
                        NativeObjectId: (int)table.FirstPage,
                        ObjectName: "MSysObjects",
                        DamageClass: DamageClass.CorruptHeaderOrPageBounds,
                        OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                        RecoveryAction: "SuppressCorruptCatalogRowEnvelope",
                        DestinationAssociation: null,
                        DefectEvidence: $"MSysObjects row {root} envelope failed: {envFail}."));
                    suppressedObjectCount++;
                    continue;
                }

                int knownFixedEnd = RowEnvelope.KnownFixedEnd(table.Columns, env.ColumnCount, d);
                var fields = new Dictionary<int, DatabaseCompactor.SourceFieldData>(table.Columns.Count);
                var lvalIssues = new List<(ColumnDescriptor Col, byte[]? Fragment, List<uint> Pages, string Failure, bool IsCycle)>();
                bool scalarFailed = false;
                string? scalarFailReason = null;

                foreach (ColumnDescriptor col in table.Columns)
                {
                    FieldRead read = env.ReadField(col, knownFixedEnd);
                    switch (read.Outcome)
                    {
                        case FieldOutcome.Null:
                            fields[col.PhysicalNumber] = new DatabaseCompactor.SourceFieldData(true, false, null, false);
                            break;
                        case FieldOutcome.Boolean:
                            fields[col.PhysicalNumber] = new DatabaseCompactor.SourceFieldData(false, read.Value, null, false);
                            break;
                        case FieldOutcome.Bytes:
                            {
                                ReadOnlySpan<byte> slice = body.AsSpan(read.Start, read.End - read.Start);
                                if (col.UsesLongValueStorage)
                                {
                                    if (AuditLongValue(image, pageCount, slice, policy, d, ref totalSalvageBudget,
                                            out byte[]? payload, out byte[]? frag, out List<uint> lvPages, out string? lvFail, out bool isCycle, out LongValueForm? lvalForm))
                                    {
                                        foreach (uint lvp in lvPages)
                                        {
                                            addClaim(lvp, (int)table.FirstPage, "MSysObjects", "Lval", null);
                                            if (!lvalOwnedPages.Contains(lvp))
                                            {
                                                entries.Add(new SalvageEntry(
                                                    StartOffset: (long)lvp * d.PageSize,
                                                    Length: d.PageSize,
                                                    PageNumbers: [lvp],
                                                    NativeObjectId: (int)table.FirstPage,
                                                    ObjectName: "MSysObjects",
                                                    DamageClass: DamageClass.AllocationMismatch,
                                                    OutcomeKind: SalvageOutcomeKind.Uncertain,
                                                    RecoveryAction: "RecordUnlistedLvalPage",
                                                    DestinationAssociation: null,
                                                    DefectEvidence: $"MSysObjects row {root} col '{col.Name}' LVAL page {lvp} is not listed in LVAL OwnedMap."));
                                            }
                                        }
                                        fields[col.PhysicalNumber] = new DatabaseCompactor.SourceFieldData(false, false, payload, true, lvalForm);
                                    }
                                    else
                                    {
                                        lvalIssues.Add((col, frag, lvPages, lvFail!, isCycle));
                                        fields[col.PhysicalNumber] = new DatabaseCompactor.SourceFieldData(true, false, null, true);
                                    }
                                }
                                else
                                {
                                    fields[col.PhysicalNumber] = new DatabaseCompactor.SourceFieldData(false, false, slice.ToArray(), false);
                                }
                                break;
                            }
                        default:
                            scalarFailed = true;
                            scalarFailReason = $"col '{col.Name}': {read.Failure}";
                            break;
                    }
                }

                if (scalarFailed)
                {
                    allRowsVerified = false;
                    entries.Add(new SalvageEntry(
                        StartOffset: (long)dp * d.PageSize,
                        Length: d.PageSize,
                        PageNumbers: [dp],
                        NativeObjectId: (int)table.FirstPage,
                        ObjectName: "MSysObjects",
                        DamageClass: DamageClass.CorruptHeaderOrPageBounds,
                        OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                        RecoveryAction: "SuppressCorruptCatalogRow",
                        DestinationAssociation: null,
                        DefectEvidence: $"MSysObjects row {root}: {scalarFailReason}."));
                    suppressedObjectCount++;
                    continue;
                }

                var rawRow = new DatabaseCompactor.SourceRawRow(fields);
                int id = DatabaseCompactor.ReadInt32(rawRow, colId);
                int parentId = DatabaseCompactor.ReadInt32(rawRow, colParent);
                if (!DatabaseCompactor.TryReadText(rawRow, colName, out string? decodedName, out string? nameFail))
                {
                    allRowsVerified = false;
                    entries.Add(new SalvageEntry(
                        StartOffset: (long)dp * d.PageSize,
                        Length: d.PageSize,
                        PageNumbers: [dp],
                        NativeObjectId: id,
                        ObjectName: "MSysObjects",
                        DamageClass: DamageClass.CorruptHeaderOrPageBounds,
                        OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                        RecoveryAction: "SuppressCorruptCatalogRow",
                        DestinationAssociation: null,
                        DefectEvidence: $"MSysObjects row {root} (id={id}) Name decode failed: {nameFail}."));
                    suppressedObjectIds.Add(id);
                    suppressedObjectCount++;
                    continue;
                }
                string name = decodedName ?? "";
                short type = DatabaseCompactor.ReadInt16(rawRow, colType);
                int flags = DatabaseCompactor.ReadInt32(rawRow, colFlags);
                ulong dateCreate = colDateCreate is not null ? DatabaseCompactor.ReadUInt64(rawRow, colDateCreate) : 0;
                ulong dateUpdate = colDateUpdate is not null ? DatabaseCompactor.ReadUInt64(rawRow, colDateUpdate) : 0;
                byte[]? ownerMasked = colOwner is not null ? DatabaseCompactor.ReadBytes(rawRow, colOwner) : null;
                byte[]? ownerUnmasked = ownerMasked is null ? null : DatabaseCompactor.XorSid(ownerMasked, srcSidKeystream);

                bool isOpaqueFrontEnd = type < 0 || IsOpaqueFrontEndName(name);
                byte[]? lvPropPayload = colLvProp is not null ? DatabaseCompactor.ReadBytes(rawRow, colLvProp) : null;

                if (lvalIssues.Count > 0)
                {
                    allRowsVerified = false;
                    bool hasSemanticLvalDamage = lvalIssues.Any(static i => i.Col.Name is "Connect" or "Database" or "LvProp" or "LvExtra");
                    bool isSuppressibleCatalogObject = !isOpaqueFrontEnd
                        && type is 1 or 4 or 5 or 6 or 9
                        && !DatabaseCompactor.CoreSystemTableIds.Contains(id)
                        && !(srcIsAccdb && DatabaseCompactor.AccdbComplexSystemTableIds.Contains(id) && name.StartsWith("MSysComplex", StringComparison.Ordinal));
                    bool suppressSemanticLvalObject = hasSemanticLvalDamage && isSuppressibleCatalogObject;

                    foreach ((ColumnDescriptor col, byte[]? frag, List<uint> lvPages, string lvFail, bool isCycle) in lvalIssues)
                    {
                        uint[] errPages = lvPages.Count > 0 ? [dp, .. lvPages] : [dp];
                        if (isOpaqueFrontEnd)
                        {
                            entries.Add(new SalvageEntry(
                                StartOffset: (long)errPages[0] * d.PageSize,
                                Length: d.PageSize,
                                PageNumbers: errPages,
                                NativeObjectId: id,
                                ObjectName: name,
                                DamageClass: DamageClass.OpaqueFrontEndDamage,
                                OutcomeKind: isCycle ? SalvageOutcomeKind.Uncertain : SalvageOutcomeKind.EvidencedLoss,
                                RecoveryAction: "PreserveOpaqueSourceBytesAndReportUnresolved",
                                DestinationAssociation: null,
                                DefectEvidence: $"Opaque front-end object '{name}' (id={id}, type={type}) column '{col.Name}' LVAL damaged: {lvFail}. No macros/modules executed.",
                                RetainedFragmentBytes: policy.PreserveOpaqueFrontEndBytes ? frag : null));
                        }
                        else
                        {
                            entries.Add(new SalvageEntry(
                                StartOffset: (long)errPages[0] * d.PageSize,
                                Length: d.PageSize,
                                PageNumbers: errPages,
                                NativeObjectId: id,
                                ObjectName: name,
                                DamageClass: DamageClass.TruncatedLongValueChain,
                                OutcomeKind: isCycle ? SalvageOutcomeKind.Uncertain : SalvageOutcomeKind.EvidencedLoss,
                                RecoveryAction: suppressSemanticLvalObject
                                    ? "SuppressCatalogObjectWithDamagedSemanticLval"
                                    : "RetainVerifiedLvalPrefixAndSuppressDamagedBlob",
                                DestinationAssociation: suppressSemanticLvalObject ? null : $"msysobjects:{name}:{col.Name}",
                                DefectEvidence: $"MSysObjects '{name}' (id={id}) column '{col.Name}' LVAL failed: {lvFail}. Prefix not published as intact.",
                                RetainedFragmentBytes: frag));
                        }
                    }

                    if (isOpaqueFrontEnd)
                    {
                        // Suppress broken front-end object whose opaque blob chain failed, preserving raw bytes in manifest.
                        suppressedObjectIds.Add(id);
                        suppressedObjectCount++;
                        continue;
                    }
                    if (suppressSemanticLvalObject)
                    {
                        // Suppress catalog object with damaged semantic LVAL (Connect, Database, LvProp, LvExtra)
                        // rather than stripping the field to NULL and publishing a broken catalog row (F-175, T-PLAT-49).
                        suppressedObjectIds.Add(id);
                        if (type == d.Catalog.LocalTableType && !string.IsNullOrEmpty(name))
                        {
                            suppressedTableNames.Add(name);
                        }
                        suppressedObjectCount++;
                        continue;
                    }
                    suppressedObjectCount++;
                }

                // Check readable opaque front-end LvProp blob integrity (without ever executing macros/modules/UDFs).
                if (isOpaqueFrontEnd && lvPropPayload is { Length: > 0 })
                {
                    if (PropertyBlob.Read(lvPropPayload, out string? propFail) is null)
                    {
                        entries.Add(new SalvageEntry(
                            StartOffset: (long)dp * d.PageSize,
                            Length: d.PageSize,
                            PageNumbers: [dp],
                            NativeObjectId: id,
                            ObjectName: name,
                            DamageClass: DamageClass.OpaqueFrontEndDamage,
                            OutcomeKind: SalvageOutcomeKind.Uncertain,
                            RecoveryAction: "PreserveOpaqueSourceBytesAndReportUnresolved",
                            DestinationAssociation: $"msysobjects:{name}",
                            DefectEvidence: $"Opaque front-end object '{name}' (id={id}, type={type}) carries damaged/non-MR2 LvProp payload ({propFail}); source bytes preserved unresolved without execution.",
                            RetainedFragmentBytes: policy.PreserveOpaqueFrontEndBytes ? lvPropPayload : null));
                    }
                }

                verifiedRows.Add((rawRow, root));
                objectsOut.Add(new DatabaseCompactor.SourceObjectRow(
                    Id: id,
                    ParentId: parentId,
                    Name: name,
                    Type: type,
                    DateCreateBits: dateCreate,
                    DateUpdateBits: dateUpdate,
                    Flags: flags,
                    OwnerUnmasked: ownerUnmasked,
                    ConnectPayload: colConnect is not null ? DatabaseCompactor.ReadBytes(rawRow, colConnect) : null,
                    DatabasePayload: colDatabase is not null ? DatabaseCompactor.ReadBytes(rawRow, colDatabase) : null,
                    ForeignNameBytes: colForeignName is not null ? DatabaseCompactor.ReadBytes(rawRow, colForeignName) : null,
                    LvPayload: colLv is not null ? DatabaseCompactor.ReadBytes(rawRow, colLv) : null,
                    LvExtraPayload: colLvExtra is not null ? DatabaseCompactor.ReadBytes(rawRow, colLvExtra) : null,
                    LvModulePayload: colLvModule is not null ? DatabaseCompactor.ReadBytes(rawRow, colLvModule) : null,
                    LvPropPayload: lvPropPayload,
                    RmtInfoLongPayload: colRmtLong is not null ? DatabaseCompactor.ReadBytes(rawRow, colRmtLong) : null,
                    RmtInfoShortBytes: colRmtShort is not null ? DatabaseCompactor.ReadBytes(rawRow, colRmtShort) : null,
                    ConnectLvalForm: colConnect is not null ? DatabaseCompactor.ReadLvalForm(rawRow, colConnect) : null,
                    DatabaseLvalForm: colDatabase is not null ? DatabaseCompactor.ReadLvalForm(rawRow, colDatabase) : null,
                    ForeignNameAllowCompressed: colForeignName is not null && (colForeignName.ExtendedFlags & 0x01) != 0));
            }
        }

        // Audit MSysObjects B-tree indexes.
        foreach (PhysicalIndex phys in table.PhysicalIndexes)
        {
            bool ixOk = AuditPhysicalIndex(
                image, pageCount, table, phys, verifiedRows, allRowsVerified,
                sortOrder, policy, d, out List<uint> ixPages, out uint ixFailPage, out string? ixFail);
            foreach (uint p in ixPages)
            {
                addClaim(p, (int)table.FirstPage, "MSysObjects", "Index", phys.Number);
            }
            if (!ixOk)
            {
                uint errPage = ixFailPage > 0 && ixFailPage < pageCount
                    ? ixFailPage
                    : (phys.RootPage > 0 && phys.RootPage < pageCount ? phys.RootPage : table.FirstPage);
                if (allRowsVerified && policy.AllowIndexRebuildOnVerifiedRows)
                {
                    rebuiltIndexCount++;
                    indexRebuilt = true;
                    entries.Add(new SalvageEntry(
                        StartOffset: (long)errPage * d.PageSize,
                        Length: d.PageSize,
                        PageNumbers: ixPages.Count > 0 ? ixPages : [errPage],
                        NativeObjectId: (int)table.FirstPage,
                        ObjectName: "MSysObjects",
                        DamageClass: DamageClass.DamagedIndexWithVerifiedRows,
                        OutcomeKind: SalvageOutcomeKind.VerifiedRetained,
                        RecoveryAction: "RebuildIndexFromVerifiedRows",
                        DestinationAssociation: $"table:MSysObjects;index:phys#{phys.Number}",
                        DefectEvidence: $"MSysObjects physical index {phys.Number} damaged ({ixFail}); rebuilt from {verifiedRows.Count} verified catalog rows."));
                }
                else
                {
                    entries.Add(new SalvageEntry(
                        StartOffset: (long)errPage * d.PageSize,
                        Length: d.PageSize,
                        PageNumbers: ixPages.Count > 0 ? ixPages : [errPage],
                        NativeObjectId: (int)table.FirstPage,
                        ObjectName: "MSysObjects",
                        DamageClass: DamageClass.DamagedIndexWithVerifiedRows,
                        OutcomeKind: SalvageOutcomeKind.Uncertain,
                        RecoveryAction: "RebuildCatalogIndexAfterPartialCatalogAudit",
                        DestinationAssociation: "table:MSysObjects",
                        DefectEvidence: $"MSysObjects physical index {phys.Number} damaged ({ixFail}) alongside partial catalog damage."));
                }
            }
        }

        return objectsOut.Count > 0;
    }

    private static bool IsOpaqueFrontEndName(string name) =>
        name.StartsWith("MSysAccess", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("MSysNavPane", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("MSysIMEX", StringComparison.OrdinalIgnoreCase);

    private static bool AuditCoreSystemTable(
        IRepairPageSource image,
        uint pageCount,
        TableDefinition table,
        int objectId,
        string tableName,
        TextSortOrder sortOrder,
        RepairPolicy policy,
        FormatDescriptor d,
        ref long totalSalvageBudget,
        Action<uint, int, string, string, int?> addClaim,
        List<SalvageEntry> entries,
        out List<(DatabaseCompactor.SourceRawRow Row, RowId Root)> rowsOut,
        ref int rebuiltIndexCount,
        out bool indexRebuilt)
    {
        indexRebuilt = false;
        rowsOut = [];
        RegisterTableDefAndMapOwnership(image, pageCount, table, objectId, tableName, addClaim, entries, d,
            out List<uint> dataOwnedPages, out HashSet<uint> lvalOwnedPages, out _);

        bool allRowsOk = ReadTableDataRows(
            image, pageCount, table, objectId, tableName, dataOwnedPages, lvalOwnedPages, policy, d,
            ref totalSalvageBudget, addClaim, entries, rowsOut, out bool anyRowFailed);

        foreach (PhysicalIndex phys in table.PhysicalIndexes)
        {
            bool ixOk = AuditPhysicalIndex(
                image, pageCount, table, phys, rowsOut, allRowsOk && !anyRowFailed,
                sortOrder, policy, d, out List<uint> ixPages, out uint ixFailPage, out string? ixFail);
            foreach (uint p in ixPages)
            {
                addClaim(p, objectId, tableName, "Index", phys.Number);
            }
            if (!ixOk)
            {
                uint errPage = ixFailPage > 0 && ixFailPage < pageCount
                    ? ixFailPage
                    : (phys.RootPage > 0 && phys.RootPage < pageCount ? phys.RootPage : (uint)objectId);
                if (allRowsOk && !anyRowFailed && policy.AllowIndexRebuildOnVerifiedRows)
                {
                    rebuiltIndexCount++;
                    indexRebuilt = true;
                    entries.Add(new SalvageEntry(
                        StartOffset: (long)errPage * d.PageSize,
                        Length: d.PageSize,
                        PageNumbers: ixPages.Count > 0 ? ixPages : [errPage],
                        NativeObjectId: objectId,
                        ObjectName: tableName,
                        DamageClass: DamageClass.DamagedIndexWithVerifiedRows,
                        OutcomeKind: SalvageOutcomeKind.VerifiedRetained,
                        RecoveryAction: "RebuildIndexFromVerifiedRows",
                        DestinationAssociation: $"table:{tableName};index:phys#{phys.Number}",
                        DefectEvidence: $"{tableName} physical index {phys.Number} damaged ({ixFail}); rebuilt from {rowsOut.Count} verified rows."));
                }
                else
                {
                    entries.Add(new SalvageEntry(
                        StartOffset: (long)errPage * d.PageSize,
                        Length: d.PageSize,
                        PageNumbers: ixPages.Count > 0 ? ixPages : [errPage],
                        NativeObjectId: objectId,
                        ObjectName: tableName,
                        DamageClass: DamageClass.DamagedIndexWithVerifiedRows,
                        OutcomeKind: SalvageOutcomeKind.Uncertain,
                        RecoveryAction: policy.AllowIndexRebuildOnVerifiedRows
                            ? "RecordDamagedSystemIndexAfterPartialTableAudit"
                            : "RecordDamagedSystemIndexRebuildDisabled",
                        DestinationAssociation: $"table:{tableName};index:phys#{phys.Number}",
                        DefectEvidence: $"{tableName} physical index {phys.Number} damaged ({ixFail}); {(policy.AllowIndexRebuildOnVerifiedRows ? "table rows were not independently verified complete" : "index rebuild is disabled by policy")}."));
                }
            }
        }

        return !anyRowFailed || rowsOut.Count > 0 || dataOwnedPages.Count == 0;
    }

    private static void AuditMSysQueriesTable(
        IRepairPageSource image,
        uint pageCount,
        TableDefinition table,
        TextSortOrder sortOrder,
        RepairPolicy policy,
        FormatDescriptor d,
        ref long totalSalvageBudget,
        Action<uint, int, string, string, int?> addClaim,
        List<SalvageEntry> entries,
        List<DatabaseCompactor.SourceRawRow> queriesOut,
        HashSet<int> suppressedQueryIds,
        ref int rebuiltIndexCount,
        ref int suppressedObjectCount,
        out bool indexRebuilt)
    {
        indexRebuilt = false;
        RegisterTableDefAndMapOwnership(image, pageCount, table, 4, "MSysQueries", addClaim, entries, d,
            out List<uint> dataOwnedPages, out HashSet<uint> lvalOwnedPages, out _);

        var rawRows = new List<(DatabaseCompactor.SourceRawRow Row, RowId Root)>();
        ColumnDescriptor? colObj = table.Columns.SingleOrDefault(c => c.Name == "ObjectId");
        var damagedQueryIds = new HashSet<int>();
        bool anyUnidentifiedRowFailed = false;
        bool allRowsOk = ReadTableDataRows(
            image, pageCount, table, 4, "MSysQueries", dataOwnedPages, lvalOwnedPages, policy, d,
            ref totalSalvageBudget, addClaim, entries, rawRows, out bool anyRowFailed,
            damagedFields =>
            {
                if (colObj is not null && damagedFields.TryGetValue(colObj.PhysicalNumber, out DatabaseCompactor.SourceFieldData f)
                    && !f.IsNull && f.RawBytes is { Length: >= 4 })
                {
                    damagedQueryIds.Add(BinaryPrimitives.ReadInt32LittleEndian(f.RawBytes));
                }
                else
                {
                    anyUnidentifiedRowFailed = true;
                }
            });

        foreach (int qid in damagedQueryIds)
        {
            if (suppressedQueryIds.Add(qid))
            {
                suppressedObjectCount++;
            }
        }
        if (anyUnidentifiedRowFailed && damagedQueryIds.Count == 0)
        {
            suppressedObjectCount++;
        }

        foreach ((DatabaseCompactor.SourceRawRow r, _) in rawRows)
        {
            if (colObj is not null)
            {
                int qid = DatabaseCompactor.ReadInt32(r, colObj);
                if (suppressedQueryIds.Contains(qid)) continue;
            }
            queriesOut.Add(r);
        }

        foreach (PhysicalIndex phys in table.PhysicalIndexes)
        {
            bool ixOk = AuditPhysicalIndex(
                image, pageCount, table, phys, rawRows, allRowsOk && !anyRowFailed,
                sortOrder, policy, d, out List<uint> ixPages, out uint ixFailPage, out string? ixFail);
            foreach (uint p in ixPages)
            {
                addClaim(p, 4, "MSysQueries", "Index", phys.Number);
            }
            if (!ixOk)
            {
                uint errPage = ixFailPage > 0 && ixFailPage < pageCount
                    ? ixFailPage
                    : (phys.RootPage > 0 && phys.RootPage < pageCount ? phys.RootPage : 4u);
                if (allRowsOk && !anyRowFailed && policy.AllowIndexRebuildOnVerifiedRows)
                {
                    rebuiltIndexCount++;
                    indexRebuilt = true;
                    entries.Add(new SalvageEntry(
                        StartOffset: (long)errPage * d.PageSize,
                        Length: d.PageSize,
                        PageNumbers: ixPages.Count > 0 ? ixPages : [errPage],
                        NativeObjectId: 4,
                        ObjectName: "MSysQueries",
                        DamageClass: DamageClass.DamagedIndexWithVerifiedRows,
                        OutcomeKind: SalvageOutcomeKind.VerifiedRetained,
                        RecoveryAction: "RebuildIndexFromVerifiedRows",
                        DestinationAssociation: $"table:MSysQueries;index:phys#{phys.Number}",
                        DefectEvidence: $"MSysQueries physical index {phys.Number} damaged ({ixFail}); rebuilt from {rawRows.Count} verified rows."));
                }
                else
                {
                    entries.Add(new SalvageEntry(
                        StartOffset: (long)errPage * d.PageSize,
                        Length: d.PageSize,
                        PageNumbers: ixPages.Count > 0 ? ixPages : [errPage],
                        NativeObjectId: 4,
                        ObjectName: "MSysQueries",
                        DamageClass: DamageClass.DamagedIndexWithVerifiedRows,
                        OutcomeKind: SalvageOutcomeKind.Uncertain,
                        RecoveryAction: policy.AllowIndexRebuildOnVerifiedRows
                            ? "RecordDamagedSystemIndexAfterPartialTableAudit"
                            : "RecordDamagedSystemIndexRebuildDisabled",
                        DestinationAssociation: $"table:MSysQueries;index:phys#{phys.Number}",
                        DefectEvidence: $"MSysQueries physical index {phys.Number} damaged ({ixFail}); {(policy.AllowIndexRebuildOnVerifiedRows ? "table rows were not independently verified complete" : "index rebuild is disabled by policy")}."));
                }
            }
        }
    }

    private static void PopulateSourceAces(
        TableDefinition table,
        List<(DatabaseCompactor.SourceRawRow Row, RowId Root)> rawRows,
        ReadOnlySpan<byte> srcSidKeystream,
        List<DatabaseCompactor.SourceAceRow> acesOut)
    {
        ColumnDescriptor colObj = table.Columns.Single(c => c.Name == "ObjectId");
        ColumnDescriptor colAcm = table.Columns.Single(c => c.Name == "ACM");
        ColumnDescriptor colInh = table.Columns.Single(c => c.Name == "FInheritable");
        ColumnDescriptor colSid = table.Columns.Single(c => c.Name == "SID");

        foreach ((DatabaseCompactor.SourceRawRow r, _) in rawRows)
        {
            int objId = DatabaseCompactor.ReadInt32(r, colObj);
            int acm = DatabaseCompactor.ReadInt32(r, colAcm);
            bool inh = r.FieldsByPhysicalNumber.TryGetValue(colInh.PhysicalNumber, out DatabaseCompactor.SourceFieldData inhField) && inhField.Boolean;
            byte[] sidMasked = DatabaseCompactor.ReadBytes(r, colSid) ?? [];
            acesOut.Add(new DatabaseCompactor.SourceAceRow(objId, acm, inh, DatabaseCompactor.XorSid(sidMasked, srcSidKeystream)));
        }
    }

    private static AuditedTable AuditUserTable(
        IRepairPageSource image,
        uint pageCount,
        DatabaseCompactor.SourceObjectRow obj,
        TextSortOrder sortOrder,
        RepairPolicy policy,
        FormatDescriptor d,
        ref long totalSalvageBudget,
        Action<uint, int, string, string, int?> addClaim,
        List<SalvageEntry> entries,
        ref int suppressedObjectCount)
    {
        var result = new AuditedTable { ObjectRow = obj };

        if (obj.Id <= 0 || (uint)obj.Id >= pageCount)
        {
            result.IsSuppressed = true;
            result.HasDataDamage = true;
            suppressedObjectCount++;
            entries.Add(new SalvageEntry(
                StartOffset: 0,
                Length: 0,
                PageNumbers: [],
                NativeObjectId: obj.Id,
                ObjectName: obj.Name,
                DamageClass: DamageClass.BrokenCatalogLink,
                OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                RecoveryAction: "SuppressDanglingCatalogTable",
                DestinationAssociation: null,
                DefectEvidence: $"MSysObjects entry '{obj.Name}' (id={obj.Id}) points outside file bounds [1, {pageCount})."));
            return result;
        }

        ReadOnlySpan<byte> tdefPageSpan = PageSpan(image, (uint)obj.Id, d);
        if (tdefPageSpan[d.DataPage.Kind.Offset] != 0x02)
        {
            result.IsSuppressed = true;
            result.HasDataDamage = true;
            suppressedObjectCount++;
            entries.Add(new SalvageEntry(
                StartOffset: (long)obj.Id * d.PageSize,
                Length: d.PageSize,
                PageNumbers: [(uint)obj.Id],
                NativeObjectId: obj.Id,
                ObjectName: obj.Name,
                DamageClass: DamageClass.BrokenCatalogLink,
                OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                RecoveryAction: "SuppressDanglingCatalogTable",
                DestinationAssociation: null,
                DefectEvidence: $"MSysObjects entry '{obj.Name}' points to page {obj.Id} with kind 0x{tdefPageSpan[d.DataPage.Kind.Offset]:X2}, expected 0x02 (TableDef)."));
            return result;
        }

        TableDefinition? tdef = TryDecodeTableDef(image, (uint)obj.Id, pageCount, d, out string? tdefFail);
        if (tdef is null)
        {
            addClaim((uint)obj.Id, obj.Id, obj.Name, "TableDef", null);
            result.IsSuppressed = true;
            result.HasDataDamage = true;
            suppressedObjectCount++;
            entries.Add(new SalvageEntry(
                StartOffset: (long)obj.Id * d.PageSize,
                Length: d.PageSize,
                PageNumbers: [(uint)obj.Id],
                NativeObjectId: obj.Id,
                ObjectName: obj.Name,
                DamageClass: DamageClass.CorruptHeaderOrPageBounds,
                OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                RecoveryAction: "SuppressCorruptTableDefinition",
                DestinationAssociation: null,
                DefectEvidence: $"Table '{obj.Name}' (page {obj.Id}) TableDef decode failed: {tdefFail}."));
            return result;
        }

        if (tdef.Columns.Any(c => ScalarCodecs.IsCalculated(c, d.Payload))
            && obj.LvPropPayload is { Length: > 0 } lvPropBytes
            && PropertyBlob.Read(lvPropBytes, out _) is { } propBlob)
        {
            tdef = ScalarCodecs.BindCalculatedResults(tdef, propBlob, d.Payload);
        }

        result.Definition = tdef;
        RegisterTableDefAndMapOwnership(image, pageCount, tdef, obj.Id, obj.Name, addClaim, entries, d,
            out List<uint> dataOwnedPages, out HashSet<uint> lvalOwnedPages, out bool mapHadMismatch);

        bool allRowsOk = ReadTableDataRows(
            image, pageCount, tdef, obj.Id, obj.Name, dataOwnedPages, lvalOwnedPages, policy, d,
            ref totalSalvageBudget, addClaim, entries, result.VerifiedRows, out bool anyRowFailed);

        if (IsOpaqueFrontEndName(obj.Name) && anyRowFailed)
        {
            // Front-end system table (e.g. MSysAccessStorage) damage -> also record OpaqueFrontEndDamage.
            entries.Add(new SalvageEntry(
                StartOffset: (long)obj.Id * d.PageSize,
                Length: d.PageSize,
                PageNumbers: [(uint)obj.Id],
                NativeObjectId: obj.Id,
                ObjectName: obj.Name,
                DamageClass: DamageClass.OpaqueFrontEndDamage,
                OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                RecoveryAction: "PreserveOpaqueSourceBytesAndReportUnresolved",
                DestinationAssociation: null,
                DefectEvidence: $"Opaque front-end table '{obj.Name}' had row/LVAL damage; raw fragments retained without executing macros/modules."));
        }

        result.HasDataDamage = anyRowFailed || !allRowsOk || mapHadMismatch;
        result.AllRowsVerifiedComplete = allRowsOk && !anyRowFailed && !mapHadMismatch;

        if (anyRowFailed)
        {
            suppressedObjectCount++;
        }

        // Audit every physical index of this table.
        foreach (PhysicalIndex phys in tdef.PhysicalIndexes)
        {
            bool ixOk = AuditPhysicalIndex(
                image, pageCount, tdef, phys, result.VerifiedRows, result.AllRowsVerifiedComplete,
                sortOrder, policy, d, out List<uint> ixPages, out uint ixFailPage, out string? ixFail);
            foreach (uint p in ixPages)
            {
                addClaim(p, obj.Id, obj.Name, "Index", phys.Number);
                result.ClaimedPages.Add(p);
            }
            if (!ixOk)
            {
                result.DamagedIndexPhysicalNumbers.Add(phys.Number);
                result.DamagedIndexDetails[phys.Number] = (ixPages, ixFailPage, ixFail);
            }
        }

        return result;
    }

    private static void RegisterTableDefAndMapOwnership(
        IRepairPageSource image,
        uint pageCount,
        TableDefinition table,
        int objectId,
        string objectName,
        Action<uint, int, string, string, int?> addClaim,
        List<SalvageEntry> entries,
        FormatDescriptor d,
        out List<uint> dataOwnedPages,
        out HashSet<uint> lvalOwnedPages,
        out bool mapHadMismatch)
    {
        mapHadMismatch = false;
        dataOwnedPages = [];
        lvalOwnedPages = [];

        foreach (StreamSegment seg in table.Segments)
        {
            addClaim(seg.Page, objectId, objectName, "TableDef", null);
        }

        // OwnedMap
        var ownedBitmaps = new HashSet<uint>();
        if (table.OwnedMap.Page != 0)
        {
            addClaim(table.OwnedMap.Page, objectId, objectName, "UsageMap", null);
        }
        if (!ResolveUsageMap(image, table.OwnedMap, pageCount, d, ownedBitmaps,
                out List<uint> ownedPages, out List<uint> ownedOob, out string? ownedFail))
        {
            mapHadMismatch = true;
            entries.Add(new SalvageEntry(
                StartOffset: (long)Math.Min(table.OwnedMap.Page, pageCount - 1) * d.PageSize,
                Length: d.PageSize,
                PageNumbers: [table.OwnedMap.Page],
                NativeObjectId: objectId,
                ObjectName: objectName,
                DamageClass: DamageClass.AllocationMismatch,
                OutcomeKind: SalvageOutcomeKind.Uncertain,
                RecoveryAction: "RecordInvalidTableOwnedMap",
                DestinationAssociation: null,
                DefectEvidence: $"Table '{objectName}' OwnedMap ({table.OwnedMap.Page},{table.OwnedMap.Row}) failed: {ownedFail}."));
        }
        else
        {
            dataOwnedPages = ownedPages;
            foreach (uint bmp in ownedBitmaps) addClaim(bmp, objectId, objectName, "UsageBitmap", null);
            if (ownedOob.Count > 0)
            {
                mapHadMismatch = true;
                entries.Add(new SalvageEntry(
                    StartOffset: (long)table.OwnedMap.Page * d.PageSize,
                    Length: d.PageSize,
                    PageNumbers: [table.OwnedMap.Page],
                    NativeObjectId: objectId,
                    ObjectName: objectName,
                    DamageClass: DamageClass.AllocationMismatch,
                    OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                    RecoveryAction: "RejectOutOfBoundsMapPages",
                    DestinationAssociation: null,
                    DefectEvidence: $"Table '{objectName}' OwnedMap references out-of-range pages [{string.Join(",", ownedOob.Take(8))}] >= {pageCount}."));
            }
        }

        // FreeMap
        var freeBitmaps = new HashSet<uint>();
        if (table.FreeMap.Page != 0)
        {
            addClaim(table.FreeMap.Page, objectId, objectName, "UsageMap", null);
        }
        if (!ResolveUsageMap(image, table.FreeMap, pageCount, d, freeBitmaps,
                out List<uint> freePages, out List<uint> freeOob, out string? freeFail))
        {
            mapHadMismatch = true;
            entries.Add(new SalvageEntry(
                StartOffset: (long)Math.Min(table.FreeMap.Page, pageCount - 1) * d.PageSize,
                Length: d.PageSize,
                PageNumbers: [table.FreeMap.Page],
                NativeObjectId: objectId,
                ObjectName: objectName,
                DamageClass: DamageClass.AllocationMismatch,
                OutcomeKind: SalvageOutcomeKind.Uncertain,
                RecoveryAction: "RecordInvalidTableFreeMap",
                DestinationAssociation: null,
                DefectEvidence: $"Table '{objectName}' FreeMap ({table.FreeMap.Page},{table.FreeMap.Row}) failed: {freeFail}."));
        }
        else
        {
            foreach (uint bmp in freeBitmaps) addClaim(bmp, objectId, objectName, "UsageBitmap", null);
            var ownedSet = new HashSet<uint>(dataOwnedPages);
            foreach (uint fp in freePages)
            {
                if (!ownedSet.Contains(fp))
                {
                    mapHadMismatch = true;
                    entries.Add(new SalvageEntry(
                        StartOffset: (long)fp * d.PageSize,
                        Length: d.PageSize,
                        PageNumbers: [fp],
                        NativeObjectId: objectId,
                        ObjectName: objectName,
                        DamageClass: DamageClass.AllocationMismatch,
                        OutcomeKind: SalvageOutcomeKind.Uncertain,
                        RecoveryAction: "AuditFreeMapPageOutsideOwnedMap",
                        DestinationAssociation: null,
                        DefectEvidence: $"Table '{objectName}' FreeMap lists page {fp} not present in its OwnedMap."));
                }
            }
            if (freeOob.Count > 0)
            {
                mapHadMismatch = true;
                entries.Add(new SalvageEntry(
                    StartOffset: (long)table.FreeMap.Page * d.PageSize,
                    Length: d.PageSize,
                    PageNumbers: [table.FreeMap.Page],
                    NativeObjectId: objectId,
                    ObjectName: objectName,
                    DamageClass: DamageClass.AllocationMismatch,
                    OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                    RecoveryAction: "RejectOutOfBoundsMapPages",
                    DestinationAssociation: null,
                    DefectEvidence: $"Table '{objectName}' FreeMap references out-of-range pages [{string.Join(",", freeOob.Take(8))}] >= {pageCount}."));
            }
        }

        // LvalColumnMaps
        foreach (LvalColumnMapSpec lm in table.LongValueMaps)
        {
            if (lm.OwnedMap.Page != 0) addClaim(lm.OwnedMap.Page, objectId, objectName, "UsageMap", null);
            if (lm.FreeMap.Page != 0) addClaim(lm.FreeMap.Page, objectId, objectName, "UsageMap", null);

            var lmBitmaps = new HashSet<uint>();
            if (ResolveUsageMap(image, lm.OwnedMap, pageCount, d, lmBitmaps,
                    out List<uint> lmPages, out List<uint> lmOob, out string? lmFail))
            {
                foreach (uint bmp in lmBitmaps) addClaim(bmp, objectId, objectName, "UsageBitmap", null);
                foreach (uint lp in lmPages)
                {
                    lvalOwnedPages.Add(lp);
                    addClaim(lp, objectId, objectName, "Lval", null);
                }
                if (lmOob.Count > 0)
                {
                    mapHadMismatch = true;
                    entries.Add(new SalvageEntry(
                        StartOffset: (long)lm.OwnedMap.Page * d.PageSize,
                        Length: d.PageSize,
                        PageNumbers: [lm.OwnedMap.Page],
                        NativeObjectId: objectId,
                        ObjectName: objectName,
                        DamageClass: DamageClass.AllocationMismatch,
                        OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                        RecoveryAction: "RejectOutOfBoundsMapPages",
                        DestinationAssociation: null,
                        DefectEvidence: $"Table '{objectName}' LVAL OwnedMap (col {lm.PhysicalNumber}) references out-of-range pages [{string.Join(",", lmOob.Take(8))}] >= {pageCount}."));
                }
            }
            else
            {
                mapHadMismatch = true;
                entries.Add(new SalvageEntry(
                    StartOffset: (long)Math.Min(lm.OwnedMap.Page, pageCount - 1) * d.PageSize,
                    Length: d.PageSize,
                    PageNumbers: [lm.OwnedMap.Page],
                    NativeObjectId: objectId,
                    ObjectName: objectName,
                    DamageClass: DamageClass.AllocationMismatch,
                    OutcomeKind: SalvageOutcomeKind.Uncertain,
                    RecoveryAction: "RecordInvalidLvalOwnedMap",
                    DestinationAssociation: null,
                    DefectEvidence: $"Table '{objectName}' LVAL OwnedMap (col {lm.PhysicalNumber}) failed: {lmFail}."));
            }

            var lmFreeBitmaps = new HashSet<uint>();
            if (!ResolveUsageMap(image, lm.FreeMap, pageCount, d, lmFreeBitmaps,
                    out List<uint> lmFreePages, out List<uint> lmFreeOob, out string? lmFreeFail))
            {
                mapHadMismatch = true;
                entries.Add(new SalvageEntry(
                    StartOffset: (long)Math.Min(lm.FreeMap.Page, pageCount - 1) * d.PageSize,
                    Length: d.PageSize,
                    PageNumbers: [lm.FreeMap.Page],
                    NativeObjectId: objectId,
                    ObjectName: objectName,
                    DamageClass: DamageClass.AllocationMismatch,
                    OutcomeKind: SalvageOutcomeKind.Uncertain,
                    RecoveryAction: "RecordInvalidLvalFreeMap",
                    DestinationAssociation: null,
                    DefectEvidence: $"Table '{objectName}' LVAL FreeMap (col {lm.PhysicalNumber}) failed: {lmFreeFail}."));
            }
            else
            {
                foreach (uint bmp in lmFreeBitmaps) addClaim(bmp, objectId, objectName, "UsageBitmap", null);
                foreach (uint fp in lmFreePages)
                {
                    if (!lvalOwnedPages.Contains(fp))
                    {
                        mapHadMismatch = true;
                        entries.Add(new SalvageEntry(
                            StartOffset: (long)fp * d.PageSize,
                            Length: d.PageSize,
                            PageNumbers: [fp],
                            NativeObjectId: objectId,
                            ObjectName: objectName,
                            DamageClass: DamageClass.AllocationMismatch,
                            OutcomeKind: SalvageOutcomeKind.Uncertain,
                            RecoveryAction: "AuditLvalFreeMapPageOutsideOwnedMap",
                            DestinationAssociation: null,
                            DefectEvidence: $"Table '{objectName}' LVAL FreeMap (col {lm.PhysicalNumber}) lists page {fp} outside LVAL OwnedMap."));
                    }
                }
                if (lmFreeOob.Count > 0)
                {
                    mapHadMismatch = true;
                }
            }
        }

        // PhysicalIndexes OwnedMap registration
        foreach (PhysicalIndex phys in table.PhysicalIndexes)
        {
            if (phys.OwnedMap.Page != 0) addClaim(phys.OwnedMap.Page, objectId, objectName, "UsageMap", null);
            var ixBitmaps = new HashSet<uint>();
            if (ResolveUsageMap(image, phys.OwnedMap, pageCount, d, ixBitmaps,
                    out List<uint> ixOwnedPages, out List<uint> ixOob, out string? ixMapFail))
            {
                foreach (uint bmp in ixBitmaps) addClaim(bmp, objectId, objectName, "UsageBitmap", null);
                foreach (uint ip in ixOwnedPages)
                {
                    addClaim(ip, objectId, objectName, "Index", phys.Number);
                }
                if (ixOob.Count > 0)
                {
                    mapHadMismatch = true;
                    entries.Add(new SalvageEntry(
                        StartOffset: (long)phys.OwnedMap.Page * d.PageSize,
                        Length: d.PageSize,
                        PageNumbers: [phys.OwnedMap.Page],
                        NativeObjectId: objectId,
                        ObjectName: objectName,
                        DamageClass: DamageClass.AllocationMismatch,
                        OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                        RecoveryAction: "RejectOutOfBoundsMapPages",
                        DestinationAssociation: null,
                        DefectEvidence: $"Table '{objectName}' Index #{phys.Number} OwnedMap references out-of-range pages [{string.Join(",", ixOob.Take(8))}] >= {pageCount}."));
                }
            }
            else
            {
                mapHadMismatch = true;
                entries.Add(new SalvageEntry(
                    StartOffset: (long)Math.Min(phys.OwnedMap.Page, pageCount - 1) * d.PageSize,
                    Length: d.PageSize,
                    PageNumbers: [phys.OwnedMap.Page],
                    NativeObjectId: objectId,
                    ObjectName: objectName,
                    DamageClass: DamageClass.AllocationMismatch,
                    OutcomeKind: SalvageOutcomeKind.Uncertain,
                    RecoveryAction: "RecordInvalidIndexOwnedMap",
                    DestinationAssociation: null,
                    DefectEvidence: $"Table '{objectName}' Index #{phys.Number} OwnedMap failed: {ixMapFail}."));
            }
        }
    }

    private static bool ReadTableDataRows(
        IRepairPageSource image,
        uint pageCount,
        TableDefinition table,
        int objectId,
        string tableName,
        IReadOnlyList<uint> dataOwnedPages,
        HashSet<uint> lvalOwnedPages,
        RepairPolicy policy,
        FormatDescriptor d,
        ref long totalSalvageBudget,
        Action<uint, int, string, string, int?> addClaim,
        List<SalvageEntry> entries,
        List<(DatabaseCompactor.SourceRawRow Row, RowId Root)> rowsOut,
        out bool anyRowOrPageFailed,
        Action<Dictionary<int, DatabaseCompactor.SourceFieldData>>? onDamagedRowFields = null)
    {
        anyRowOrPageFailed = false;
        var lvalPhysCols = new HashSet<int>(table.LongValueMaps.Select(static m => (int)m.PhysicalNumber));
        var indexOwnedGuess = new HashSet<uint>();
        foreach (PhysicalIndex phys in table.PhysicalIndexes)
        {
            if (ResolveUsageMap(image, phys.OwnedMap, pageCount, d, new HashSet<uint>(), out List<uint> ixPages, out _, out _))
            {
                foreach (uint p in ixPages) indexOwnedGuess.Add(p);
            }
        }

        foreach (uint dp in dataOwnedPages)
        {
            if (dp == 0 || dp >= pageCount)
            {
                anyRowOrPageFailed = true;
                continue;
            }
            ReadOnlySpan<byte> page = PageSpan(image, dp, d);
            byte kind = page[d.DataPage.Kind.Offset];
            if (kind == 0x01 && DataPages.IsLvalPage(page, d) && lvalOwnedPages.Contains(dp))
            {
                continue; // Same table's OwnedMap may include its own LVAL pages.
            }
            if ((kind == 0x03 || kind == 0x04) && indexOwnedGuess.Contains(dp))
            {
                continue; // Same table's OwnedMap may include its own index pages.
            }
            if (kind != 0x01 || DataPages.IsLvalPage(page, d))
            {
                anyRowOrPageFailed = true;
                entries.Add(new SalvageEntry(
                    StartOffset: (long)dp * d.PageSize,
                    Length: d.PageSize,
                    PageNumbers: [dp],
                    NativeObjectId: objectId,
                    ObjectName: tableName,
                    DamageClass: kind == d.DataPage.ReleasedDataKind ? DamageClass.AllocationMismatch : DamageClass.CorruptHeaderOrPageBounds,
                    OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                    RecoveryAction: "SuppressInvalidDataPage",
                    DestinationAssociation: null,
                    DefectEvidence: $"Table '{tableName}' OwnedMap page {dp} has unexpected kind 0x{kind:X2} (not an ordinary data page)."));
                continue;
            }

            uint owner = (uint)d.DataPage.Owner.Read(page);
            if (owner != table.FirstPage)
            {
                anyRowOrPageFailed = true;
                addClaim(dp, objectId, tableName, "Data", null);
                entries.Add(new SalvageEntry(
                    StartOffset: (long)dp * d.PageSize,
                    Length: d.PageSize,
                    PageNumbers: [dp],
                    NativeObjectId: objectId,
                    ObjectName: tableName,
                    DamageClass: DamageClass.BrokenCatalogLink,
                    OutcomeKind: SalvageOutcomeKind.Uncertain,
                    RecoveryAction: "RejectMismatchedDataPageOwner",
                    DestinationAssociation: null,
                    DefectEvidence: $"Data page {dp} claimed by table '{tableName}' (tdef={table.FirstPage}) carries owner={owner}."));
                continue;
            }

            addClaim(dp, objectId, tableName, "Data", null);

            int rowCount = (int)d.DataPage.RowCount.Read(page);
            if (rowCount > d.DataPage.ReaderSlotCapacity)
            {
                anyRowOrPageFailed = true;
                entries.Add(new SalvageEntry(
                    StartOffset: (long)dp * d.PageSize,
                    Length: d.PageSize,
                    PageNumbers: [dp],
                    NativeObjectId: objectId,
                    ObjectName: tableName,
                    DamageClass: DamageClass.CorruptHeaderOrPageBounds,
                    OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                    RecoveryAction: "SuppressOverfullDataPageSlots",
                    DestinationAssociation: null,
                    DefectEvidence: $"Data page {dp} of '{tableName}' declares {rowCount} slots exceeding {d.DataPage.ReaderSlotCapacity}."));
                continue;
            }

            for (int slotIdx = 0; slotIdx < rowCount; slotIdx++)
            {
                var root = new RowId(dp, (byte)slotIdx);
                if (!TryResolveRowBody(image, pageCount, table.FirstPage, root, d, out byte[]? body, out bool deleted, out List<uint> overflowPages, out string? resFail))
                {
                    anyRowOrPageFailed = true;
                    entries.Add(new SalvageEntry(
                        StartOffset: (long)dp * d.PageSize,
                        Length: d.PageSize,
                        PageNumbers: [dp, .. overflowPages],
                        NativeObjectId: objectId,
                        ObjectName: tableName,
                        DamageClass: DamageClass.CorruptHeaderOrPageBounds,
                        OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                        RecoveryAction: "SuppressUnreadableDataRow",
                        DestinationAssociation: null,
                        DefectEvidence: $"Table '{tableName}' row {root} failed resolution: {resFail}."));
                    continue;
                }
                if (deleted || body is null) continue;
                foreach (uint op in overflowPages) addClaim(op, objectId, tableName, "Data", null);

                if (!RowEnvelope.TryOpen(body, d, out RowEnvelope env, out string? envFail))
                {
                    anyRowOrPageFailed = true;
                    entries.Add(new SalvageEntry(
                        StartOffset: (long)dp * d.PageSize,
                        Length: d.PageSize,
                        PageNumbers: [dp],
                        NativeObjectId: objectId,
                        ObjectName: tableName,
                        DamageClass: DamageClass.CorruptHeaderOrPageBounds,
                        OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                        RecoveryAction: "SuppressCorruptRowEnvelope",
                        DestinationAssociation: null,
                        DefectEvidence: $"Table '{tableName}' row {root} envelope failed: {envFail}."));
                    continue;
                }

                int knownFixedEnd = RowEnvelope.KnownFixedEnd(table.Columns, env.ColumnCount, d);
                var fields = new Dictionary<int, DatabaseCompactor.SourceFieldData>(table.Columns.Count);
                bool rowHasError = false;

                foreach (ColumnDescriptor col in table.Columns)
                {
                    FieldRead read = env.ReadField(col, knownFixedEnd);
                    switch (read.Outcome)
                    {
                        case FieldOutcome.Null:
                            fields[col.PhysicalNumber] = new DatabaseCompactor.SourceFieldData(true, false, null, false);
                            break;
                        case FieldOutcome.Boolean:
                            fields[col.PhysicalNumber] = new DatabaseCompactor.SourceFieldData(false, read.Value, null, false);
                            break;
                        case FieldOutcome.Bytes:
                            {
                                ReadOnlySpan<byte> slice = body.AsSpan(read.Start, read.End - read.Start);
                                if (col.UsesLongValueStorage || lvalPhysCols.Contains(col.PhysicalNumber))
                                {
                                    if (AuditLongValue(image, pageCount, slice, policy, d, ref totalSalvageBudget,
                                            out byte[]? payload, out byte[]? frag, out List<uint> lvPages, out string? lvFail, out bool isCycle, out LongValueForm? lvalForm))
                                    {
                                        foreach (uint lvp in lvPages)
                                        {
                                            addClaim(lvp, objectId, tableName, "Lval", null);
                                            if (!lvalOwnedPages.Contains(lvp))
                                            {
                                                entries.Add(new SalvageEntry(
                                                    StartOffset: (long)lvp * d.PageSize,
                                                    Length: d.PageSize,
                                                    PageNumbers: [lvp],
                                                    NativeObjectId: objectId,
                                                    ObjectName: tableName,
                                                    DamageClass: DamageClass.AllocationMismatch,
                                                    OutcomeKind: SalvageOutcomeKind.Uncertain,
                                                    RecoveryAction: "RecordUnlistedLvalPage",
                                                    DestinationAssociation: null,
                                                    DefectEvidence: $"Table '{tableName}' row {root} col '{col.Name}' LVAL page {lvp} is not listed in LVAL OwnedMap."));
                                            }
                                        }
                                        fields[col.PhysicalNumber] = new DatabaseCompactor.SourceFieldData(false, false, payload, true, lvalForm);
                                    }
                                    else
                                    {
                                        rowHasError = true;
                                        anyRowOrPageFailed = true;
                                        uint[] errPages = lvPages.Count > 0 ? [dp, .. lvPages] : [dp];
                                        entries.Add(new SalvageEntry(
                                            StartOffset: (long)errPages[0] * d.PageSize,
                                            Length: d.PageSize,
                                            PageNumbers: errPages,
                                            NativeObjectId: objectId,
                                            ObjectName: tableName,
                                            DamageClass: DamageClass.TruncatedLongValueChain,
                                            OutcomeKind: isCycle ? SalvageOutcomeKind.Uncertain : SalvageOutcomeKind.EvidencedLoss,
                                            RecoveryAction: "RetainVerifiedPrefixFragmentsAndSuppressDamagedRow",
                                            DestinationAssociation: null,
                                            DefectEvidence: $"Table '{tableName}' row {root} col '{col.Name}' LVAL failed: {lvFail}. Prefix not zero-padded or published as intact.",
                                            RetainedFragmentBytes: frag));
                                    }
                                }
                                else
                                {
                                    fields[col.PhysicalNumber] = new DatabaseCompactor.SourceFieldData(false, false, slice.ToArray(), false);
                                }
                                break;
                            }
                        default:
                            rowHasError = true;
                            anyRowOrPageFailed = true;
                            entries.Add(new SalvageEntry(
                                StartOffset: (long)dp * d.PageSize,
                                Length: d.PageSize,
                                PageNumbers: [dp],
                                NativeObjectId: objectId,
                                ObjectName: tableName,
                                DamageClass: DamageClass.CorruptHeaderOrPageBounds,
                                OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                                RecoveryAction: "SuppressCorruptRowField",
                                DestinationAssociation: null,
                                DefectEvidence: $"Table '{tableName}' row {root} col '{col.Name}': {read.Failure}."));
                            break;
                    }
                }

                if (!rowHasError)
                {
                    rowsOut.Add((new DatabaseCompactor.SourceRawRow(fields), root));
                }
                else
                {
                    onDamagedRowFields?.Invoke(fields);
                }
            }
        }

        return !anyRowOrPageFailed;
    }

    private static bool TryResolveRowBody(
        IRepairPageSource image,
        uint pageCount,
        uint tableDefPage,
        RowId root,
        FormatDescriptor d,
        out byte[]? body,
        out bool deleted,
        out List<uint> overflowPages,
        out string? failure)
    {
        body = null;
        deleted = false;
        overflowPages = [];
        failure = null;

        Span<RowId> seen = stackalloc RowId[RowResolver.MaxOverflowHops + 1];
        RowId at = root;
        bool atRoot = true;

        for (int hop = 0; hop <= RowResolver.MaxOverflowHops; hop++)
        {
            if (seen[..hop].Contains(at))
            {
                failure = $"overflow cycle at {at}";
                return false;
            }
            seen[hop] = at;

            if (at.Page == 0 || at.Page >= pageCount)
            {
                failure = $"overflow target page {at.Page} outside [1, {pageCount})";
                return false;
            }
            ReadOnlySpan<byte> page = PageSpan(image, at.Page, d);
            if (atRoot && page[d.DataPage.Kind.Offset] == d.DataPage.ReleasedDataKind)
            {
                deleted = true;
                return true;
            }
            if (page[d.DataPage.Kind.Offset] != 0x01 || DataPages.IsLvalPage(page, d))
            {
                failure = $"page {at.Page} is not an ordinary data page";
                return false;
            }
            if ((uint)d.DataPage.Owner.Read(page) != tableDefPage)
            {
                failure = $"page {at.Page} owner is {d.DataPage.Owner.Read(page)}, expected {tableDefPage}";
                return false;
            }
            SlotView? slot = DataPages.CheckedSlot(page, at.Row, d, out string? slotFail);
            if (slot is not { } s)
            {
                failure = slotFail;
                return false;
            }
            if (atRoot && s.Deleted)
            {
                deleted = true;
                return true;
            }
            if (!atRoot)
            {
                overflowPages.Add(at.Page);
            }
            if (!s.Overflow)
            {
                body = page.Slice(s.Start, s.Length).ToArray();
                return true;
            }
            if (s.Length < 4)
            {
                failure = $"overflow slot {at} of {s.Length} bytes cannot hold a locator";
                return false;
            }
            RowLocator next = RowLocator.Decode(page.Slice(s.Start, 4));
            at = RowId.From(next);
            atRoot = false;
        }
        failure = $"exceeded {RowResolver.MaxOverflowHops} overflow hops";
        return false;
    }

    private static bool AuditLongValue(
        IRepairPageSource image,
        uint pageCount,
        ReadOnlySpan<byte> fieldSlice,
        RepairPolicy policy,
        FormatDescriptor d,
        ref long totalSalvageBudget,
        out byte[]? fullPayload,
        out byte[]? fragmentBytes,
        out List<uint> visitedPages,
        out string? failure,
        out bool isCycle,
        out LongValueForm? lvalForm)
    {
        fullPayload = null;
        fragmentBytes = null;
        visitedPages = [];
        failure = null;
        isCycle = false;
        lvalForm = null;

        LongValuePlan? plan = LongValuePlan.Inspect(fieldSlice, out string? planFail);
        if (plan is null)
        {
            failure = planFail ?? "invalid long-value descriptor";
            fragmentBytes = CaptureCappedFragment(fieldSlice, ref totalSalvageBudget);
            return false;
        }
        lvalForm = plan.Form;

        if (plan.Length > totalSalvageBudget)
        {
            failure = $"declared LVAL length {plan.Length} exceeds remaining salvage budget ({totalSalvageBudget} of MaxTotalSalvageBytes {policy.MaxTotalSalvageBytes})";
            return false;
        }

        if (plan.Form == LongValueForm.Inline)
        {
            fullPayload = fieldSlice.Slice(plan.InlineStart, (int)plan.Length).ToArray();
            totalSalvageBudget -= fullPayload.Length;
            return true;
        }

        if (plan.Form == LongValueForm.SingleRow)
        {
            uint p = plan.First.Page;
            if (p == 0 || p >= pageCount)
            {
                failure = $"single-row LVAL page {p} is outside [1, {pageCount})";
                return false;
            }
            visitedPages.Add(p);
            ReadOnlySpan<byte> page = PageSpan(image, p, d);
            if (page[d.DataPage.Kind.Offset] != 0x01 || !DataPages.IsLvalPage(page, d))
            {
                failure = $"page {p} is not an LVAL page (kind 0x{page[d.DataPage.Kind.Offset]:X2})";
                return false;
            }
            SlotView? slot = DataPages.CheckedSlot(page, plan.First.Row, d, out string? slotFail);
            if (slot is not { } s)
            {
                failure = $"LVAL slot ({p},{plan.First.Row}): {slotFail}";
                return false;
            }
            if (s.Deleted || s.Overflow)
            {
                failure = $"LVAL slot ({p},{plan.First.Row}) is deleted or overflow";
                return false;
            }
            ReadOnlySpan<byte> row = page.Slice(s.Start, s.Length);
            if (row.Length != plan.Length)
            {
                failure = $"single-row LVAL holds {row.Length} of declared {plan.Length} bytes";
                fragmentBytes = CaptureCappedFragment(row, ref totalSalvageBudget);
                return false;
            }
            fullPayload = row.ToArray();
            totalSalvageBudget -= fullPayload.Length;
            return true;
        }

        // Chained LVAL: bounded, cycle-safe traversal retaining verified prefix fragments without zero-padding.
        var seen = new HashSet<RowId>();
        var accumulated = new List<byte>((int)Math.Min(plan.Length, 4096));
        RowId at = RowId.From(plan.First);

        for (int step = 0; step < policy.MaxLvalChainPages; step++)
        {
            if (at.Page == 0 || at.Page >= pageCount)
            {
                failure = $"chained LVAL page {at.Page} is outside [1, {pageCount}) after {accumulated.Count} of {plan.Length} bytes";
                fragmentBytes = FinalizeFragment(accumulated, ref totalSalvageBudget);
                return false;
            }
            if (!seen.Add(at))
            {
                isCycle = true;
                failure = $"LVAL chain cycle detected at ({at.Page},{at.Row}) after {accumulated.Count} of {plan.Length} bytes";
                fragmentBytes = FinalizeFragment(accumulated, ref totalSalvageBudget);
                return false;
            }
            visitedPages.Add(at.Page);

            ReadOnlySpan<byte> page = PageSpan(image, at.Page, d);
            if (page[d.DataPage.Kind.Offset] != 0x01 || !DataPages.IsLvalPage(page, d))
            {
                failure = $"chained LVAL page {at.Page} is not an LVAL page (kind 0x{page[d.DataPage.Kind.Offset]:X2}) after {accumulated.Count} of {plan.Length} bytes";
                fragmentBytes = FinalizeFragment(accumulated, ref totalSalvageBudget);
                return false;
            }
            SlotView? slot = DataPages.CheckedSlot(page, at.Row, d, out string? slotFail);
            if (slot is not { } s)
            {
                failure = $"chained LVAL slot ({at.Page},{at.Row}): {slotFail} after {accumulated.Count} of {plan.Length} bytes";
                fragmentBytes = FinalizeFragment(accumulated, ref totalSalvageBudget);
                return false;
            }
            if (s.Deleted || s.Overflow)
            {
                failure = $"chained LVAL slot ({at.Page},{at.Row}) is deleted or overflow after {accumulated.Count} of {plan.Length} bytes";
                fragmentBytes = FinalizeFragment(accumulated, ref totalSalvageBudget);
                return false;
            }

            ReadOnlySpan<byte> row = page.Slice(s.Start, s.Length);
            if (row.Length < 4)
            {
                failure = $"chained LVAL row ({at.Page},{at.Row}) of {row.Length} bytes has no next locator";
                fragmentBytes = FinalizeFragment(accumulated, ref totalSalvageBudget);
                return false;
            }

            RowLocator next = RowLocator.Decode(row[..4]);
            ReadOnlySpan<byte> payload = row[4..];
            long remaining = plan.Length - accumulated.Count;
            if (payload.Length > remaining)
            {
                failure = $"chained LVAL chunk on page {at.Page} carries {payload.Length} bytes exceeding remaining {remaining}";
                fragmentBytes = FinalizeFragment(accumulated, ref totalSalvageBudget);
                return false;
            }
            if ((long)accumulated.Count + payload.Length > totalSalvageBudget)
            {
                failure = $"LVAL chain exceeded remaining salvage budget ({totalSalvageBudget} of MaxTotalSalvageBytes {policy.MaxTotalSalvageBytes})";
                fragmentBytes = FinalizeFragment(accumulated, ref totalSalvageBudget);
                return false;
            }

            accumulated.AddRange(payload);
            if (accumulated.Count == plan.Length)
            {
                fullPayload = [.. accumulated];
                totalSalvageBudget -= fullPayload.Length;
                return true;
            }
            if (payload.Length == 0)
            {
                failure = $"chained LVAL row ({at.Page},{at.Row}) carries 0 payload bytes (no progress) after {accumulated.Count} of {plan.Length} bytes";
                fragmentBytes = FinalizeFragment(accumulated, ref totalSalvageBudget);
                return false;
            }
            if (next.Page == 0)
            {
                failure = $"chained LVAL terminated early after {accumulated.Count} of {plan.Length} declared bytes";
                fragmentBytes = FinalizeFragment(accumulated, ref totalSalvageBudget);
                return false;
            }

            at = RowId.From(next);
        }

        isCycle = true;
        failure = $"chained LVAL exceeded MaxLvalChainPages ({policy.MaxLvalChainPages}) after {accumulated.Count} of {plan.Length} bytes";
        fragmentBytes = FinalizeFragment(accumulated, ref totalSalvageBudget);
        return false;
    }

    private static byte[]? CaptureCappedFragment(ReadOnlySpan<byte> span, ref long budget)
    {
        if (span.IsEmpty || budget <= 0) return null;
        int take = (int)Math.Min(span.Length, budget);
        budget -= take;
        return span[..take].ToArray();
    }

    private static byte[]? FinalizeFragment(List<byte> accumulated, ref long budget)
    {
        if (accumulated.Count == 0 || budget <= 0) return null;
        int take = (int)Math.Min(accumulated.Count, budget);
        budget -= take;
        return accumulated.GetRange(0, take).ToArray();
    }

    private static bool AuditPhysicalIndex(
        IRepairPageSource image,
        uint pageCount,
        TableDefinition table,
        PhysicalIndex phys,
        List<(DatabaseCompactor.SourceRawRow Row, RowId Root)> verifiedRows,
        bool allRowsVerifiedComplete,
        TextSortOrder sortOrder,
        RepairPolicy policy,
        FormatDescriptor d,
        out List<uint> visitedPages,
        out uint failingPage,
        out string? failure)
    {
        visitedPages = [];
        failingPage = 0;
        failure = null;

        if (phys.RootPage == 0 || phys.RootPage >= pageCount)
        {
            failure = $"index root page {phys.RootPage} is outside [1, {pageCount})";
            return false;
        }

        var visited = new HashSet<uint>();
        var leafEntries = new List<(byte[] Key, RowId Row)>();
        var leavesInOrder = new List<(uint Page, IndexPage Decoded, byte[][] FullEntries)>();

        if (!TraverseIndexSubtree(
            image, pageCount, table, phys.RootPage, depth: 0, expectedLevel: null,
            policy, d, visited, visitedPages, leavesInOrder, leafEntries,
            out _, out _, out failingPage, out failure))
        {
            return false;
        }

        // Enforce left-to-right leaf peer-chain correspondence and cross-leaf strict entry ordering (II-05 §2, F-175).
        byte[]? prevNonEmptyLast = null;
        uint prevNonEmptyPage = 0;
        for (int i = 0; i < leavesInOrder.Count; i++)
        {
            (uint leafPage, IndexPage leaf, byte[][] leafFullEntries) = leavesInOrder[i];
            uint expectedPrev = i == 0 ? 0u : leavesInOrder[i - 1].Page;
            uint expectedNext = i == leavesInOrder.Count - 1 ? 0u : leavesInOrder[i + 1].Page;
            if (leaf.PreviousPeer != expectedPrev || leaf.NextPeer != expectedNext)
            {
                failingPage = leafPage;
                failure = $"index leaf {leafPage} peer links (prev={leaf.PreviousPeer}, next={leaf.NextPeer}) disagree with left-to-right tree order (expected prev={expectedPrev}, next={expectedNext})";
                return false;
            }
            if (leafFullEntries.Length > 0)
            {
                if (prevNonEmptyLast is not null && IndexKeys.Compare(prevNonEmptyLast, leafFullEntries[0]) >= 0)
                {
                    failingPage = leafPage;
                    failure = $"index leaf {leafPage} first entry does not strictly follow last entry of previous non-empty leaf {prevNonEmptyPage}";
                    return false;
                }
                prevNonEmptyLast = leafFullEntries[^1];
                prevNonEmptyPage = leafPage;
            }
        }

        // Cross-check completeness against verified rows when all table rows are known complete.
        if (allRowsVerifiedComplete)
        {
            bool ignoreNulls = (phys.Flags & 0x02) != 0;
            var colByPhys = table.Columns.ToDictionary(c => c.PhysicalNumber);
            var expectedRows = new HashSet<RowId>();
            var expectedKeysByRow = new Dictionary<RowId, byte[]>();
            byte[] colScratch = DatabaseCompactor.AllocateSingleFieldKeyScratch(phys.Columns, colByPhys, sortOrder);
            Span<byte> finalKeyBuf = stackalloc byte[IndexKeys.MaxUnshortenedKey];
            bool allKeysEncoded = true;

            foreach ((DatabaseCompactor.SourceRawRow row, RowId rowId) in verifiedRows)
            {
                bool allNull = true;
                foreach (IndexColumn ic in phys.Columns)
                {
                    if (row.FieldsByPhysicalNumber.TryGetValue(ic.PhysicalNumber, out DatabaseCompactor.SourceFieldData f) && !f.IsNull)
                    {
                        allNull = false;
                        break;
                    }
                }
                if (ignoreNulls && allNull) continue;

                expectedRows.Add(rowId);
                if (allKeysEncoded)
                {
                    if (DatabaseCompactor.TryEncodeCompositeIndexKey(
                        phys.Columns, colByPhys, row, sortOrder, ref colScratch, finalKeyBuf, out int finalLen, out _))
                    {
                        expectedKeysByRow[rowId] = finalKeyBuf[..finalLen].ToArray();
                    }
                    else
                    {
                        allKeysEncoded = false;
                    }
                }
            }

            if (leafEntries.Count != expectedRows.Count)
            {
                failingPage = phys.RootPage;
                failure = $"index leaf entry count {leafEntries.Count} disagrees with verified row count {expectedRows.Count}";
                return false;
            }

            var seenRows = new HashSet<RowId>();
            foreach ((byte[] key, RowId rid) in leafEntries)
            {
                if (!expectedRows.Contains(rid) || !seenRows.Add(rid))
                {
                    failingPage = phys.RootPage;
                    failure = $"index leaf references unexpected or duplicate row {rid}";
                    return false;
                }
                if (allKeysEncoded && expectedKeysByRow.TryGetValue(rid, out byte[]? expectedKey) && !key.AsSpan().SequenceEqual(expectedKey))
                {
                    failingPage = phys.RootPage;
                    failure = $"index leaf key for row {rid} disagrees with encoded column value";
                    return false;
                }
            }
        }

        return true;
    }

    private static bool TraverseIndexSubtree(
        IRepairPageSource image,
        uint pageCount,
        TableDefinition table,
        uint pg,
        int depth,
        int? expectedLevel,
        RepairPolicy policy,
        FormatDescriptor d,
        HashSet<uint> visited,
        List<uint> visitedPages,
        List<(uint Page, IndexPage Decoded, byte[][] FullEntries)> leavesInOrder,
        List<(byte[] Key, RowId Row)> leafEntries,
        out byte[]? minEntry,
        out byte[]? maxEntry,
        out uint failingPage,
        out string? failure)
    {
        minEntry = null;
        maxEntry = null;
        failingPage = pg < pageCount ? pg : 0u;
        failure = null;

        if (depth >= policy.MaxBTreeDepth)
        {
            failure = $"B-tree depth {depth} reached MaxBTreeDepth ({policy.MaxBTreeDepth})";
            return false;
        }
        if (!visited.Add(pg))
        {
            failure = $"B-tree cycle or shared page at page {pg}";
            return false;
        }
        visitedPages.Add(pg);

        if (pg == 0 || pg >= pageCount)
        {
            failure = $"index page {pg} is outside [1, {pageCount})";
            return false;
        }
        IndexPage? decoded = IndexPages.Decode(PageSpan(image, pg, d), d, out string? decFail);
        if (decoded is null)
        {
            failure = $"index page {pg} decode failed: {decFail}";
            return false;
        }
        if (decoded.Owner != table.FirstPage)
        {
            failure = $"index page {pg} has owner {decoded.Owner}, expected {table.FirstPage}";
            return false;
        }
        if (expectedLevel is int expLvl && decoded.Level != expLvl)
        {
            failure = $"index page {pg} has level {decoded.Level}, expected {expLvl}";
            return false;
        }
        if (decoded.IsLeaf != (decoded.Level == 0))
        {
            failure = $"index page {pg} leaf flag ({decoded.IsLeaf}) disagrees with level {decoded.Level}";
            return false;
        }

        // Validate peer pointers when present.
        if (decoded.PreviousPeer != 0)
        {
            if (decoded.PreviousPeer >= pageCount)
            {
                failure = $"index page {pg} PreviousPeer {decoded.PreviousPeer} out of bounds";
                return false;
            }
            IndexPage? prev = IndexPages.Decode(PageSpan(image, decoded.PreviousPeer, d), d, out string? pf);
            if (prev is null || prev.Owner != table.FirstPage || prev.Level != decoded.Level || prev.NextPeer != pg)
            {
                failure = $"index page {pg} PreviousPeer {decoded.PreviousPeer} invalid or non-reciprocal ({pf})";
                return false;
            }
        }
        if (decoded.NextPeer != 0)
        {
            if (decoded.NextPeer >= pageCount)
            {
                failure = $"index page {pg} NextPeer {decoded.NextPeer} out of bounds";
                return false;
            }
            IndexPage? next = IndexPages.Decode(PageSpan(image, decoded.NextPeer, d), d, out string? nf);
            if (next is null || next.Owner != table.FirstPage || next.Level != decoded.Level || next.PreviousPeer != pg)
            {
                failure = $"index page {pg} NextPeer {decoded.NextPeer} invalid or non-reciprocal ({nf})";
                return false;
            }
        }

        // Validate intra-page strict entry ordering and collect full entry bytes.
        var pageEntries = new byte[decoded.Count][];
        byte[]? prevEntryCmp = null;
        for (int i = 0; i < decoded.Count; i++)
        {
            IndexEntryView e = decoded.Entry(i);
            byte[] full = e.FullBytes();
            if (full.Length < 4)
            {
                failure = $"index page {pg} entry {i} length {full.Length} is shorter than 4-byte trailer";
                return false;
            }
            ReadOnlySpan<byte> cmpSpan = decoded.IsLeaf ? full : full.AsSpan(0, full.Length - 4);
            if (prevEntryCmp is not null && IndexKeys.Compare(prevEntryCmp, cmpSpan) >= 0)
            {
                failure = $"index page {pg} entry {i} is out of key order";
                return false;
            }
            prevEntryCmp = cmpSpan.ToArray();
            pageEntries[i] = full;

            if (decoded.IsLeaf)
            {
                uint dataPg = e.DataPage;
                byte rowSlot = e.RowSlot;
                if (dataPg == 0 || dataPg >= pageCount)
                {
                    failure = $"index leaf {pg} entry {i} references out-of-range data page {dataPg}";
                    return false;
                }
                ReadOnlySpan<byte> dataPageSpan = PageSpan(image, dataPg, d);
                if (dataPageSpan[d.DataPage.Kind.Offset] != 0x01 || DataPages.IsLvalPage(dataPageSpan, d)
                    || (uint)d.DataPage.Owner.Read(dataPageSpan) != table.FirstPage)
                {
                    failure = $"index leaf {pg} entry {i} references invalid data page {dataPg}";
                    return false;
                }
                SlotView? slot = DataPages.CheckedSlot(dataPageSpan, rowSlot, d, out string? sf);
                if (slot is null || slot.Value.Deleted)
                {
                    failure = $"index leaf {pg} entry {i} references missing/deleted row ({dataPg},{rowSlot}): {sf}";
                    return false;
                }
                leafEntries.Add((e.Key.ToArray(), new RowId(dataPg, rowSlot)));
            }
        }

        if (decoded.IsLeaf)
        {
            leavesInOrder.Add((pg, decoded, pageEntries));
            if (pageEntries.Length > 0)
            {
                minEntry = pageEntries[0];
                maxEntry = pageEntries[^1];
            }
            return true;
        }

        // Interior page: traverse children left-to-right and enforce Jet/ACE separator fence bounds (II-05 §2).
        if (decoded.TailChild == 0 || decoded.TailChild >= pageCount)
        {
            failure = decoded.TailChild == 0
                ? $"index interior page {pg} has TailChild=0"
                : $"index interior {pg} TailChild {decoded.TailChild} out of bounds";
            return false;
        }

        int childLevel = decoded.Level - 1;
        for (int i = 0; i < decoded.Count; i++)
        {
            if (decoded.Entry(i).ChildPage is not uint child || child == 0 || child >= pageCount)
            {
                failure = $"index interior {pg} entry {i} has invalid child page";
                return false;
            }
            if (!TraverseIndexSubtree(
                image, pageCount, table, child, depth + 1, childLevel,
                policy, d, visited, visitedPages, leavesInOrder, leafEntries,
                out byte[]? cMin, out byte[]? cMax, out uint childFailPage, out failure))
            {
                failingPage = childFailPage != 0 ? childFailPage : pg;
                return false;
            }
            minEntry ??= cMin;
            // Interior entry i's leaf-portion (full[..^4]) is the high fence for child i and strict lower bound for child i+1.
            if (i > 0 && cMin is not null)
            {
                ReadOnlySpan<byte> prevFence = pageEntries[i - 1].AsSpan(0, pageEntries[i - 1].Length - 4);
                if (IndexKeys.Compare(cMin, prevFence) <= 0)
                {
                    failingPage = pg;
                    failure = $"index interior {pg} child {child} min entry is not strictly above previous fence [{i - 1}]";
                    return false;
                }
            }
            ReadOnlySpan<byte> fence = pageEntries[i].AsSpan(0, pageEntries[i].Length - 4);
            if (cMax is not null && IndexKeys.Compare(cMax, fence) > 0)
            {
                failingPage = pg;
                failure = $"index interior {pg} child {child} max entry exceeds fence [{i}]";
                return false;
            }
            if (cMax is not null)
            {
                maxEntry = cMax;
            }
        }

        if (!TraverseIndexSubtree(
            image, pageCount, table, decoded.TailChild, depth + 1, childLevel,
            policy, d, visited, visitedPages, leavesInOrder, leafEntries,
            out byte[]? tailMin, out byte[]? tailMax, out uint tailFailPage, out failure))
        {
            failingPage = tailFailPage != 0 ? tailFailPage : pg;
            return false;
        }
        if (pageEntries.Length > 0 && tailMin is not null)
        {
            ReadOnlySpan<byte> lastFence = pageEntries[^1].AsSpan(0, pageEntries[^1].Length - 4);
            if (IndexKeys.Compare(tailMin, lastFence) <= 0)
            {
                failingPage = pg;
                failure = $"index interior {pg} tail child {decoded.TailChild} min entry is not strictly above last fence";
                return false;
            }
        }
        minEntry ??= tailMin;
        if (tailMax is not null)
        {
            maxEntry = tailMax;
        }
        return true;
    }

    private static void AuditCrossTableCatalogLinks(
        List<DatabaseCompactor.SourceObjectRow> srcObjects,
        List<DatabaseCompactor.SourceAceRow> srcAces,
        TableDefinition? queriesDef,
        List<DatabaseCompactor.SourceRawRow> srcQueries,
        TableDefinition? relsDef,
        List<DatabaseCompactor.SourceRawRow> srcRels,
        TableDefinition? complexColsDef,
        List<DatabaseCompactor.SourceRawRow> srcComplexCols,
        HashSet<int> suppressedObjectIds,
        HashSet<int> suppressedQueryIds,
        FormatDescriptor d,
        List<SalvageEntry> entries)
    {
        var allSourceObjectIds = new HashSet<int>(srcObjects.Count);
        var allSourceQueryIds = new HashSet<int>();
        var allSourceTableNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var allSourceLocalTableIds = new HashSet<int>();
        foreach (DatabaseCompactor.SourceObjectRow o in srcObjects)
        {
            allSourceObjectIds.Add(o.Id);
            if (o.Type == d.Catalog.QueryObjectType)
            {
                allSourceQueryIds.Add(o.Id);
            }
            if (o.Type == d.Catalog.LocalTableType)
            {
                allSourceLocalTableIds.Add(o.Id);
                allSourceTableNames.Add(o.Name);
            }
            else if (o.Type is 4 or 6)
            {
                allSourceTableNames.Add(o.Name);
            }
        }

        // 1. MSysACEs.ObjectId must reference an object present in MSysObjects.
        var reportedOrphanAceIds = new HashSet<int>();
        foreach (DatabaseCompactor.SourceAceRow ace in srcAces)
        {
            if (!allSourceObjectIds.Contains(ace.ObjectId)
                && !suppressedObjectIds.Contains(ace.ObjectId)
                && reportedOrphanAceIds.Add(ace.ObjectId))
            {
                entries.Add(new SalvageEntry(
                    StartOffset: 3L * d.PageSize,
                    Length: d.PageSize,
                    PageNumbers: [3u],
                    NativeObjectId: ace.ObjectId,
                    ObjectName: "MSysACEs",
                    DamageClass: DamageClass.BrokenCatalogLink,
                    OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                    RecoveryAction: "ReportOrphanedAceCatalogLink",
                    DestinationAssociation: null,
                    DefectEvidence: $"MSysACEs references ObjectId={ace.ObjectId} which is absent from MSysObjects."));
            }
        }

        // 2. MSysQueries.ObjectId must reference a Query object present in MSysObjects.
        if (queriesDef is not null && srcQueries.Count > 0)
        {
            ColumnDescriptor? colObj = queriesDef.Columns.SingleOrDefault(c => c.Name == "ObjectId");
            if (colObj is not null)
            {
                var reportedOrphanQueryIds = new HashSet<int>();
                foreach (DatabaseCompactor.SourceRawRow q in srcQueries)
                {
                    int objId = DatabaseCompactor.ReadInt32(q, colObj);
                    if (!allSourceQueryIds.Contains(objId)
                        && !suppressedObjectIds.Contains(objId)
                        && !suppressedQueryIds.Contains(objId)
                        && reportedOrphanQueryIds.Add(objId))
                    {
                        entries.Add(new SalvageEntry(
                            StartOffset: 4L * d.PageSize,
                            Length: d.PageSize,
                            PageNumbers: [4u],
                            NativeObjectId: objId,
                            ObjectName: "MSysQueries",
                            DamageClass: DamageClass.BrokenCatalogLink,
                            OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                            RecoveryAction: "ReportOrphanedQueryCatalogLink",
                            DestinationAssociation: null,
                            DefectEvidence: $"MSysQueries references ObjectId={objId} which does not match any Query object in MSysObjects."));
                    }
                }
            }
        }

        // 3. MSysRelationships.(szObject, szReferencedObject) must reference tables present in MSysObjects.
        if (relsDef is not null && srcRels.Count > 0)
        {
            ColumnDescriptor? colObj = relsDef.Columns.SingleOrDefault(c => c.Name == "szObject");
            ColumnDescriptor? colRef = relsDef.Columns.SingleOrDefault(c => c.Name == "szReferencedObject");
            ColumnDescriptor? colName = relsDef.Columns.SingleOrDefault(c => c.Name == "szRelationship");
            if (colObj is not null && colRef is not null)
            {
                foreach (DatabaseCompactor.SourceRawRow rel in srcRels)
                {
                    bool objOk = DatabaseCompactor.TryReadText(rel, colObj, out string? obj, out _);
                    bool refOk = DatabaseCompactor.TryReadText(rel, colRef, out string? refObj, out _);
                    if (!objOk || !refOk
                        || string.IsNullOrEmpty(obj) || !allSourceTableNames.Contains(obj)
                        || string.IsNullOrEmpty(refObj) || !allSourceTableNames.Contains(refObj))
                    {
                        string relName = colName is not null ? (DatabaseCompactor.ReadText(rel, colName) ?? "<unnamed>") : "<unnamed>";
                        entries.Add(new SalvageEntry(
                            StartOffset: 5L * d.PageSize,
                            Length: d.PageSize,
                            PageNumbers: [5u],
                            NativeObjectId: 5,
                            ObjectName: relName,
                            DamageClass: DamageClass.BrokenCatalogLink,
                            OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                            RecoveryAction: "ReportOrphanedRelationshipCatalogLink",
                            DestinationAssociation: null,
                            DefectEvidence: $"MSysRelationships '{relName}' references missing table(s) ({obj ?? "<invalid>"} -> {refObj ?? "<invalid>"}) absent from MSysObjects."));
                    }
                }
            }
        }

        // 4. MSysComplexColumns.(ConceptualTableID, FlatTableID, ComplexTypeObjectID) must reference local tables present in MSysObjects.
        if (complexColsDef is not null && srcComplexCols.Count > 0)
        {
            ColumnDescriptor? colConc = complexColsDef.Columns.SingleOrDefault(c => c.Name == "ConceptualTableID");
            ColumnDescriptor? colFlat = complexColsDef.Columns.SingleOrDefault(c => c.Name == "FlatTableID");
            ColumnDescriptor? colType = complexColsDef.Columns.SingleOrDefault(c => c.Name == "ComplexTypeObjectID");
            if (colConc is not null && colFlat is not null)
            {
                foreach (DatabaseCompactor.SourceRawRow cc in srcComplexCols)
                {
                    int cId = DatabaseCompactor.ReadInt32(cc, colConc);
                    int fId = DatabaseCompactor.ReadInt32(cc, colFlat);
                    int tId = colType is not null ? DatabaseCompactor.ReadInt32(cc, colType) : 0;
                    bool typeMissing = colType is not null && !allSourceLocalTableIds.Contains(tId);
                    if (!allSourceLocalTableIds.Contains(cId) || !allSourceLocalTableIds.Contains(fId) || typeMissing)
                    {
                        entries.Add(new SalvageEntry(
                            StartOffset: 18L * d.PageSize,
                            Length: d.PageSize,
                            PageNumbers: [18u],
                            NativeObjectId: 18,
                            ObjectName: "MSysComplexColumns",
                            DamageClass: DamageClass.BrokenCatalogLink,
                            OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                            RecoveryAction: "ReportOrphanedComplexColumnCatalogLink",
                            DestinationAssociation: null,
                            DefectEvidence: $"MSysComplexColumns references ConceptualTableID={cId} / FlatTableID={fId} / ComplexTypeObjectID={tId} not present as local tables in MSysObjects."));
                    }
                }
            }
        }

        // 5. Type = 9 SQL CHECK constraints must reference a table present in MSysObjects.
        foreach (DatabaseCompactor.SourceObjectRow o in srcObjects)
        {
            if (o.Type != CheckConstraintCatalog.ObjectType || suppressedObjectIds.Contains(o.Id))
            {
                continue;
            }
            string? targetTable = null;
            if (o.ForeignNameBytes is { Length: > 0 })
            {
                TextDecode dec = TextCodec.Decode(o.ForeignNameBytes, allowCompressed: o.ForeignNameAllowCompressed);
                if (dec.Succeeded && dec.Text is not null)
                {
                    targetTable = dec.Text.TrimEnd('\0');
                }
            }
            if (string.IsNullOrEmpty(targetTable) || !allSourceTableNames.Contains(targetTable))
            {
                entries.Add(new SalvageEntry(
                    StartOffset: 2L * d.PageSize,
                    Length: d.PageSize,
                    PageNumbers: [2u],
                    NativeObjectId: o.Id,
                    ObjectName: o.Name,
                    DamageClass: DamageClass.BrokenCatalogLink,
                    OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                    RecoveryAction: "ReportOrphanedCheckConstraintCatalogLink",
                    DestinationAssociation: null,
                    DefectEvidence: $"SQL CHECK constraint '{o.Name}' (id={o.Id}) references missing table '{targetTable ?? "<invalid>"}' absent from MSysObjects."));
            }
        }
    }

    private static void AuditOrphanPages(
        IRepairPageSource image,
        uint pageCount,
        FormatDescriptor d,
        PageBitset claimedPages,
        PageBitset globalFreePages,
        List<SalvageEntry> entries,
        ref int suppressedObjectCount)
    {
        var orphanTdefPages = new List<uint>();
        var orphanClaimedSubPages = new PageBitset(pageCount);

        bool CanClaimUnclaimed(uint sub) =>
            sub > 0 && sub < pageCount && !claimedPages.Test(sub) && !globalFreePages.Test(sub);

        bool IsOrphanOwnedDataOrIndexPage(uint sub, uint ownerTdef)
        {
            if (!CanClaimUnclaimed(sub)) return false;
            ReadOnlySpan<byte> subPage = PageSpan(image, sub, d);
            byte subKind = subPage[d.DataPage.Kind.Offset];
            if (subKind == 0x01 && !DataPages.IsLvalPage(subPage, d))
            {
                return (uint)d.DataPage.Owner.Read(subPage) == ownerTdef;
            }
            if (subKind is 0x03 or 0x04)
            {
                return (uint)d.IndexPage.Owner.Read(subPage) == ownerTdef;
            }
            return false;
        }

        bool IsOrphanOwnedIndexPage(uint sub, uint ownerTdef)
        {
            if (!CanClaimUnclaimed(sub)) return false;
            ReadOnlySpan<byte> subPage = PageSpan(image, sub, d);
            byte subKind = subPage[d.DataPage.Kind.Offset];
            return subKind is 0x03 or 0x04 && (uint)d.IndexPage.Owner.Read(subPage) == ownerTdef;
        }

        bool IsOrphanMapContainerPage(uint sub)
        {
            if (!CanClaimUnclaimed(sub)) return false;
            ReadOnlySpan<byte> subPage = PageSpan(image, sub, d);
            return subPage[d.DataPage.Kind.Offset] == 0x01
                && !DataPages.IsLvalPage(subPage, d)
                && (uint)d.DataPage.Owner.Read(subPage) == 0;
        }

        bool IsOrphanLvalPage(uint sub)
        {
            if (!CanClaimUnclaimed(sub)) return false;
            ReadOnlySpan<byte> subPage = PageSpan(image, sub, d);
            return subPage[d.DataPage.Kind.Offset] == 0x01 && DataPages.IsLvalPage(subPage, d);
        }

        bool IsOrphanBitmapPage(uint sub)
        {
            if (!CanClaimUnclaimed(sub)) return false;
            ReadOnlySpan<byte> subPage = PageSpan(image, sub, d);
            return subPage.Length >= d.Map.BitmapPageBodyOffset && subPage[0] == 0x05 && subPage[1] == 0x01;
        }

        const int MaxLargeOrphanScanPages = 16_384;
        bool isLargeExtent = pageCount > LargeFileMode.StandardMaxPages;
        int scannedPass1 = 0;

        foreach (uint p in globalFreePages.EnumerateUnsetNotIn(2u, claimedPages))
        {
            if (isLargeExtent && ++scannedPass1 > MaxLargeOrphanScanPages)
            {
                entries.Add(new SalvageEntry(
                    StartOffset: (long)p * d.PageSize,
                    Length: d.PageSize,
                    PageNumbers: [p],
                    NativeObjectId: SystemGlobalOwnerId,
                    ObjectName: SystemGlobalOwnerName,
                    DamageClass: DamageClass.AllocationMismatch,
                    OutcomeKind: SalvageOutcomeKind.Uncertain,
                    RecoveryAction: "TruncateLargeFileOrphanScan",
                    DestinationAssociation: null,
                    DefectEvidence: $"Large-file orphan scan exceeded {MaxLargeOrphanScanPages} unvisited non-free pages at page {p} (of {pageCount}); remaining unvisited pages were not read."));
                return;
            }
            ReadOnlySpan<byte> page = PageSpan(image, p, d);
            if (page[d.DataPage.Kind.Offset] != 0x02) continue;

            TableDefinition? orphanDef = TryDecodeTableDef(image, p, pageCount, d, out _);
            if (orphanDef is not null)
            {
                orphanTdefPages.Add(p);
                var pagesForOrphan = new List<uint>();
                var orphanMapBitmaps = new HashSet<uint>();
                foreach (StreamSegment seg in orphanDef.Segments)
                {
                    if (seg.Page == p
                        || (CanClaimUnclaimed(seg.Page) && PageSpan(image, seg.Page, d)[d.DataPage.Kind.Offset] == 0x02))
                    {
                        pagesForOrphan.Add(seg.Page);
                        orphanClaimedSubPages.Set(seg.Page);
                    }
                }
                if (IsOrphanMapContainerPage(orphanDef.OwnedMap.Page))
                {
                    pagesForOrphan.Add(orphanDef.OwnedMap.Page);
                    orphanClaimedSubPages.Set(orphanDef.OwnedMap.Page);
                    if (ResolveUsageMap(image, orphanDef.OwnedMap, pageCount, d, orphanMapBitmaps, out List<uint> dataPages, out _, out _))
                    {
                        foreach (uint dp in dataPages)
                        {
                            if (IsOrphanOwnedDataOrIndexPage(dp, p))
                            {
                                pagesForOrphan.Add(dp);
                                orphanClaimedSubPages.Set(dp);
                            }
                        }
                    }
                }
                if (IsOrphanMapContainerPage(orphanDef.FreeMap.Page))
                {
                    orphanClaimedSubPages.Set(orphanDef.FreeMap.Page);
                    ResolveUsageMap(image, orphanDef.FreeMap, pageCount, d, orphanMapBitmaps, out _, out _, out _);
                }
                foreach (LvalColumnMapSpec lm in orphanDef.LongValueMaps)
                {
                    if (IsOrphanMapContainerPage(lm.OwnedMap.Page))
                    {
                        orphanClaimedSubPages.Set(lm.OwnedMap.Page);
                        if (ResolveUsageMap(image, lm.OwnedMap, pageCount, d, orphanMapBitmaps, out List<uint> lvPages, out _, out _))
                        {
                            foreach (uint lp in lvPages)
                            {
                                if (IsOrphanLvalPage(lp))
                                {
                                    pagesForOrphan.Add(lp);
                                    orphanClaimedSubPages.Set(lp);
                                }
                            }
                        }
                    }
                    if (IsOrphanMapContainerPage(lm.FreeMap.Page))
                    {
                        orphanClaimedSubPages.Set(lm.FreeMap.Page);
                        ResolveUsageMap(image, lm.FreeMap, pageCount, d, orphanMapBitmaps, out _, out _, out _);
                    }
                }
                foreach (PhysicalIndex pix in orphanDef.PhysicalIndexes)
                {
                    if (IsOrphanMapContainerPage(pix.OwnedMap.Page))
                    {
                        orphanClaimedSubPages.Set(pix.OwnedMap.Page);
                        if (ResolveUsageMap(image, pix.OwnedMap, pageCount, d, orphanMapBitmaps, out List<uint> ixPages, out _, out _))
                        {
                            foreach (uint ip in ixPages)
                            {
                                if (IsOrphanOwnedIndexPage(ip, p))
                                {
                                    pagesForOrphan.Add(ip);
                                    orphanClaimedSubPages.Set(ip);
                                }
                            }
                        }
                    }
                    if (IsOrphanOwnedIndexPage(pix.RootPage, p))
                    {
                        pagesForOrphan.Add(pix.RootPage);
                        orphanClaimedSubPages.Set(pix.RootPage);
                    }
                }
                foreach (uint bmp in orphanMapBitmaps)
                {
                    if (IsOrphanBitmapPage(bmp))
                    {
                        orphanClaimedSubPages.Set(bmp);
                    }
                }

                suppressedObjectCount++;
                entries.Add(new SalvageEntry(
                    StartOffset: (long)p * d.PageSize,
                    Length: d.PageSize,
                    PageNumbers: [.. pagesForOrphan.Distinct().Order()],
                    NativeObjectId: null,
                    ObjectName: null,
                    DamageClass: DamageClass.BrokenCatalogLink,
                    OutcomeKind: SalvageOutcomeKind.Uncertain,
                    RecoveryAction: "RecordCandidateOrphanAssociationWithoutSynthesizingCatalogObject",
                    DestinationAssociation: $"candidate-orphan-tdef-page:{p}",
                    DefectEvidence: $"Recognizable uncatalogued TableDef at page {p} ({orphanDef.Columns.Count} columns, declared RowCount={orphanDef.RowCount}) has no MSysObjects link; object name, security, and complete ownership cannot be inferred."));
            }
        }

        int scannedPass2 = 0;
        foreach (uint p in globalFreePages.EnumerateUnsetNotIn(2u, claimedPages, orphanClaimedSubPages))
        {
            if (isLargeExtent && ++scannedPass2 > MaxLargeOrphanScanPages)
            {
                entries.Add(new SalvageEntry(
                    StartOffset: (long)p * d.PageSize,
                    Length: d.PageSize,
                    PageNumbers: [p],
                    NativeObjectId: SystemGlobalOwnerId,
                    ObjectName: SystemGlobalOwnerName,
                    DamageClass: DamageClass.AllocationMismatch,
                    OutcomeKind: SalvageOutcomeKind.Uncertain,
                    RecoveryAction: "TruncateLargeFileOrphanScan",
                    DestinationAssociation: null,
                    DefectEvidence: $"Large-file orphan detail scan exceeded {MaxLargeOrphanScanPages} unvisited non-free pages at page {p} (of {pageCount}); remaining unvisited pages were not read."));
                return;
            }
            ReadOnlySpan<byte> page = PageSpan(image, p, d);
            byte kind = page[d.DataPage.Kind.Offset];
            if (kind == 0x01 && !DataPages.IsLvalPage(page, d))
            {
                uint owner = (uint)d.DataPage.Owner.Read(page);
                int rowCount = (int)d.DataPage.RowCount.Read(page);
                bool hasValidSlot = rowCount > 0 && rowCount <= d.DataPage.ReaderSlotCapacity
                    && DataPages.CheckedSlot(page, 0, d, out _) is not null;
                if (hasValidSlot)
                {
                    suppressedObjectCount++;
                    entries.Add(new SalvageEntry(
                        StartOffset: (long)p * d.PageSize,
                        Length: d.PageSize,
                        PageNumbers: [p],
                        NativeObjectId: null,
                        ObjectName: null,
                        DamageClass: DamageClass.BrokenCatalogLink,
                        OutcomeKind: SalvageOutcomeKind.Uncertain,
                        RecoveryAction: "RecordCandidateOrphanAssociationWithoutSynthesizingCatalogObject",
                        DestinationAssociation: $"candidate-orphan-data-page:{p};declared-owner:{owner}",
                        DefectEvidence: $"Recognizable uncatalogued data page {p} (declared owner page {owner}, {rowCount} slots) has no MSysObjects link; object name and ownership remain uncertain."));
                    continue;
                }
            }

            entries.Add(new SalvageEntry(
                StartOffset: (long)p * d.PageSize,
                Length: d.PageSize,
                PageNumbers: [p],
                NativeObjectId: null,
                ObjectName: null,
                DamageClass: DamageClass.AllocationMismatch,
                OutcomeKind: SalvageOutcomeKind.Uncertain,
                RecoveryAction: "AuditUnvisitedAllocatedPageWithoutAssumingFree",
                DestinationAssociation: null,
                DefectEvidence: $"Allocated page {p} (kind 0x{kind:X2}, not free in Page 1 global map) was unvisited by any catalog object; never assumed free."));
        }
    }

    private static bool ResolveGlobalUsageMapToBitset(
        IRepairPageSource image,
        RowLocator locator,
        uint pageCount,
        FormatDescriptor d,
        HashSet<uint> bitmapPagesOut,
        PageBitset freePagesBitset,
        List<SalvageEntry> entries,
        out string? failure)
    {
        failure = null;
        if (locator.Page == 0 || locator.Page >= pageCount)
        {
            failure = $"map page {locator.Page} is outside [1, {pageCount})";
            return false;
        }
        ReadOnlySpan<byte> mapPage = PageSpan(image, locator.Page, d);
        if (mapPage[d.DataPage.Kind.Offset] != 0x01 || DataPages.IsLvalPage(mapPage, d))
        {
            failure = $"map page {locator.Page} is not a map/data page (kind 0x{mapPage[d.DataPage.Kind.Offset]:X2})";
            return false;
        }
        SlotView? slot = DataPages.CheckedSlot(mapPage, locator.Row, d, out string? slotFailure);
        if (slot is not { } s)
        {
            failure = $"map slot ({locator.Page},{locator.Row}): {slotFailure}";
            return false;
        }
        MapDeclaration? decl = MapDeclaration.Decode(mapPage.Slice(s.Start, s.Length), d, out string? declFailure);
        if (decl is null)
        {
            failure = $"map declaration ({locator.Page},{locator.Row}): {declFailure}";
            return false;
        }
        if (decl.IsInline)
        {
            for (long bit = 0; bit < decl.InlineBitmap.Length * 8L; bit++)
            {
                if ((decl.InlineBitmap[bit / 8] & (1 << (int)(bit % 8))) != 0)
                {
                    ulong pg = decl.InlineBase + (ulong)bit;
                    if (pg < pageCount)
                    {
                        freePagesBitset.Set((uint)pg);
                    }
                }
            }
            return true;
        }

        if (decl.BitmapPages.Count > LargeFileMode.MaxReferenceMapPointers)
        {
            failure = $"global reference map has {decl.BitmapPages.Count} bitmap pointers exceeding 64 GiB limit ({LargeFileMode.MaxReferenceMapPointers})";
            return false;
        }

        long perBitmap = (long)(d.PageSize - d.Map.BitmapPageBodyOffset) * 8;
        for (int i = 0; i < decl.BitmapPages.Count; i++)
        {
            uint bmpPageNum = decl.BitmapPages[i];
            if (bmpPageNum == 0)
            {
                continue;
            }
            if (bmpPageNum >= pageCount)
            {
                failure = $"reference bitmap page {bmpPageNum} is outside [1, {pageCount})";
                return false;
            }
            if (!bitmapPagesOut.Add(bmpPageNum))
            {
                failure = $"reference bitmap page {bmpPageNum} is referenced more than once (cycle/duplicate)";
                return false;
            }
            ReadOnlySpan<byte> bmp = PageSpan(image, bmpPageNum, d);
            if (bmp[d.DataPage.Kind.Offset] != 0x05 || bmp[1] != 0x01)
            {
                failure = $"bitmap page {bmpPageNum} has kind/subtype 0x{bmp[0]:X2} 0x{bmp[1]:X2}, expected 0x05 0x01";
                return false;
            }
            ReadOnlySpan<byte> body = bmp[d.Map.BitmapPageBodyOffset..];
            if (i == LargeFileMode.MaxReferenceMapPointers - 1)
            {
                int tailStartByte = LargeFileMode.LastBlockValidBits / 8;
                bool hasNonZeroTail = false;
                for (int b = tailStartByte; b < body.Length; b++)
                {
                    if (body[b] != 0)
                    {
                        hasNonZeroTail = true;
                        break;
                    }
                }
                if (hasNonZeroTail)
                {
                    entries.Add(new SalvageEntry(
                        StartOffset: (long)bmpPageNum * d.PageSize,
                        Length: d.PageSize,
                        PageNumbers: [bmpPageNum],
                        NativeObjectId: SystemGlobalOwnerId,
                        ObjectName: SystemGlobalOwnerName,
                        DamageClass: DamageClass.AllocationMismatch,
                        OutcomeKind: SalvageOutcomeKind.Uncertain,
                        RecoveryAction: "ReportBlock512TailBitsSet",
                        DestinationAssociation: null,
                        DefectEvidence: $"Global bitmap block 512 (page {bmpPageNum}) has non-zero tail bits >= {LargeFileMode.LastBlockValidBits} beyond the 64 GiB ceiling."));
                }
            }

            long basePage = i * perBitmap;
            if ((ulong)basePage >= pageCount)
            {
                continue;
            }
            int limitBits = (int)Math.Min(perBitmap, (long)pageCount - basePage);
            int limitBytes = (limitBits + 7) / 8;
            for (int byteIdx = 0; byteIdx < limitBytes; byteIdx++)
            {
                byte v = body[byteIdx];
                if (v == 0)
                {
                    continue;
                }
                long byteBase = basePage + (byteIdx * 8L);
                for (int b = 0; b < 8; b++)
                {
                    if ((v & (1 << b)) != 0)
                    {
                        long pg = byteBase + b;
                        if ((ulong)pg < pageCount)
                        {
                            freePagesBitset.Set((uint)pg);
                        }
                    }
                }
            }
        }
        return true;
    }
}
