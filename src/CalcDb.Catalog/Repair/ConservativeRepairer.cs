using System.Security.Cryptography;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Storage;

namespace CalcDb.Catalog.Repair;

/// <summary>
/// Result of a conservative separate-destination repair/salvage operation (II-14 §25, T-PLAT-49, T-PLAT-50).
/// </summary>
public sealed record ConservativeRepairResult(byte[]? DestinationImage, SalvageManifest Manifest);

/// <summary>
/// Portable, conservative, separate-destination salvage engine over <c>CalcDb.Catalog</c> and <c>CalcDb.Format</c>
/// (II-14 §25, Figure F-175, T-PLAT-49, T-PLAT-50, R-REBUILD-1).
/// Never mutates source bytes, never inserts repair into ordinary open/read/write paths, and never alters
/// <c>DBEngine.RepairDatabase</c> (ACE 3251).
/// </summary>
public static class ConservativeRepairer
{
    private const ulong FallbackCreationDateBits = 0x40E6000000000000UL;

    // Win32 / POSIX error codes mapped to T-PLAT-50 AccessFailureKind.
    private const int Win32AccessDenied = 5;
    private const int Win32SharingViolation = 32;
    private const int Win32LockViolation = 33;
    private const int Win32LockFailed = 167;
    private const int Win32OperationAborted = 995;
    private const int PosixEperm = 1;
    private const int PosixEintr = 4;
    private const int PosixEagain = 11;
    private const int PosixEacces = 13;
    private const int PosixEbusy = 16;

    /// <summary>
    /// Audit and conservatively salvage an immutable database snapshot into a separate destination image.
    /// </summary>
    public static ConservativeRepairResult Salvage(
        ReadOnlyMemory<byte> sourceImage,
        RepairPolicy? policy = null,
        FormatDescriptor? descriptor = null)
    {
        policy ??= RepairPolicy.Default;
        policy.Validate();
        FormatDescriptor d = descriptor ?? FormatDescriptor.Jet4Family;
        if (sourceImage.Length > policy.MaxSourceBytes)
        {
            return TransportFailure(
                sourceImage.Length,
                AccessFailureKind.CapacityExceeded,
                $"Source extent {sourceImage.Length} bytes exceeds repairer maximum source limit of {policy.MaxSourceBytes} bytes.");
        }
        var pageSource = new MemoryRepairPageSource(sourceImage, d.PageSize);
        return SalvageCore(pageSource, policy, d);
    }

    private static ConservativeRepairResult SalvageCore(
        IRepairPageSource sourceImage,
        RepairPolicy policy,
        FormatDescriptor d)
    {
        DamageAuditReport audit = DamageClassifier.Audit(sourceImage, policy, d);
        if (audit.IsUnrecoverable)
        {
            SalvageManifest unrecManifest = SalvageManifest.Create(
                audit.Format,
                audit.SourceLength,
                audit.SourceSha256,
                RepairStatus.UnrecoverableFormat,
                isLossless: false,
                AccessFailureKind.None,
                null,
                audit.Entries,
                audit.RebuiltIndexCount,
                audit.SuppressedObjectCount);
            return new ConservativeRepairResult(null, unrecManifest);
        }

        ulong deterministicCreationBits = audit.CreationDateBits != 0
            ? audit.CreationDateBits
            : FallbackCreationDateBits;

        // Clean valid source -> separate destination built via DatabaseCompactor.CompactFromSource without touching
        // source bytes or allocating a whole-file contiguous copy (W-L4/bounded-repair, M-03).
        if (!audit.HasAnyDamage)
        {
            var cleanReq = new CompactRequest(
                TargetFormat: audit.Format!.Value,
                TargetSortOrder: audit.SortOrder,
                TargetCodePage: audit.CodePage == 0 ? NewDatabaseRequest.WesternCodePage : audit.CodePage,
                CreationDateBits: deterministicCreationBits,
                ResolveRelativeLinks: false);
            CompactResult cleanCompact = DatabaseCompactor.CompactFromSource(
                sourceImage.AsPositionedFile,
                sourceImage,
                checked((ulong)sourceImage.SourceLength),
                cleanReq,
                d,
                maxCachePages: policy.MaxCachedPages);
            if (cleanCompact.Succeeded && cleanCompact.Image is not null)
            {
                SalvageManifest cleanManifest = SalvageManifest.Create(
                    audit.Format,
                    audit.SourceLength,
                    audit.SourceSha256,
                    RepairStatus.CleanNoRepairNeeded,
                    isLossless: true,
                    AccessFailureKind.None,
                    null,
                    audit.Entries,
                    rebuiltIndexCount: 0,
                    suppressedObjectCount: 0);
                return new ConservativeRepairResult(cleanCompact.Image, cleanManifest);
            }

            // If clean source hits an unmodelled DatabaseCompactor format/shape (e.g. Ace2016/Ace2019, non-agile
            // Ace2010, or multi-page TableDef), emit an explicit capability refusal without claiming corrupt headers (BUG-CRB-085).
            if (cleanCompact.FailureKind is CompactFailureKind.NotModelled or CompactFailureKind.SortOrderNotModelled)
            {
                SalvageManifest capManifest = SalvageManifest.Create(
                    audit.Format,
                    audit.SourceLength,
                    audit.SourceSha256,
                    RepairStatus.UnsupportedCapability,
                    isLossless: false,
                    AccessFailureKind.None,
                    null,
                    audit.Entries,
                    rebuiltIndexCount: 0,
                    suppressedObjectCount: 0,
                    notModelledTag: cleanCompact.NotModelledTag ?? "NotModelled.SalvageDestinationBuild",
                    capabilityRefusalDetail: cleanCompact.Detail);
                return new ConservativeRepairResult(null, capManifest);
            }

            var cleanFailEntries = new List<SalvageEntry>(audit.Entries)
            {
                new(
                    StartOffset: 0,
                    Length: audit.SourceLength,
                    PageNumbers: [],
                    NativeObjectId: null,
                    ObjectName: null,
                    DamageClass: DamageClass.CorruptHeaderOrPageBounds,
                    OutcomeKind: SalvageOutcomeKind.Uncertain,
                    RecoveryAction: "RefuseUnmodelledCleanDestinationBuild",
                    DestinationAssociation: null,
                    DefectEvidence: $"{cleanCompact.NotModelledTag ?? cleanCompact.FailureKind.ToString()}: {cleanCompact.Detail}"),
            };
            SalvageManifest cleanFailManifest = SalvageManifest.Create(
                audit.Format,
                audit.SourceLength,
                audit.SourceSha256,
                RepairStatus.UnrecoverableFormat,
                isLossless: false,
                AccessFailureKind.None,
                null,
                cleanFailEntries,
                rebuiltIndexCount: 0,
                suppressedObjectCount: 0);
            return new ConservativeRepairResult(null, cleanFailManifest);
        }

        // Damaged source -> build separate destination containing verified intact tables/rows + rebuilt indexes,
        // suppressing irreparably damaged objects/rows/constraints while preserving every entry in SalvageManifest.
        return SalvageDamagedFromAudit(sourceImage, audit, deterministicCreationBits, d, allowModernFormats: false);
    }

    private static ConservativeRepairResult SalvageDamagedFromAudit(
        IRepairPageSource sourceImage,
        DamageAuditReport audit,
        ulong deterministicCreationBits,
        FormatDescriptor d,
        bool allowModernFormats)
    {
        var entries = new List<SalvageEntry>(audit.Entries);
        int rebuiltIndexes = audit.RebuiltIndexCount;
        int suppressedCount = audit.SuppressedObjectCount;
        var suppressedIds = new HashSet<int>(audit.SuppressedObjectIds);
        var suppressedNames = new HashSet<string>(audit.SuppressedTableNames, StringComparer.OrdinalIgnoreCase);

        // Identify tables that cannot be retained (suppressed due to corrupt TDef, ownership conflict, or no verified rows on non-empty damage).
        foreach (AuditedTable at in audit.AuditedTables)
        {
            if (at.IsSuppressed || at.Definition is null)
            {
                suppressedIds.Add(at.ObjectRow.Id);
                suppressedNames.Add(at.ObjectRow.Name);
            }
            else if (at.HasDataDamage && at.VerifiedRows.Count == 0 && at.Definition.RowCount > 0)
            {
                at.IsSuppressed = true;
                suppressedIds.Add(at.ObjectRow.Id);
                suppressedNames.Add(at.ObjectRow.Name);
                suppressedCount++;
                entries.Add(new SalvageEntry(
                    StartOffset: (long)at.ObjectRow.Id * d.PageSize,
                    Length: d.PageSize,
                    PageNumbers: [(uint)at.ObjectRow.Id],
                    NativeObjectId: at.ObjectRow.Id,
                    ObjectName: at.ObjectRow.Name,
                    DamageClass: DamageClass.CorruptHeaderOrPageBounds,
                    OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                    RecoveryAction: "SuppressTableWithNoVerifiedRows",
                    DestinationAssociation: $"table:{at.ObjectRow.Name}",
                    DefectEvidence: $"Table '{at.ObjectRow.Name}' reported RowCount={at.Definition.RowCount} with data damage and 0 verified rows; table suppressed."));
            }
        }

        // Propagate suppression atomically between (ConceptualTableID, FlatTableID) complex-column pairs
        // so DestinationImage never retains orphaned NativeTypes.Complex columns or orphaned f_<hex>_* flat helper tables (F-175).
        PropagateAtomicComplexTableSuppression(
            audit,
            d,
            suppressedIds,
            suppressedNames,
            entries,
            ref suppressedCount);

        // Pass 1: clean each retained table's physical & logical indexes (preserving source li.Number for FK remapping).
        var preCleanedTables = new List<(AuditedTable Audited, TableDefinition CleanedDef)>();
        var retainedLogicalByTable = new Dictionary<int, HashSet<uint>>();
        var suppressedRelationshipNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (AuditedTable at in audit.AuditedTables)
        {
            if (at.IsSuppressed || at.Definition is null)
            {
                continue;
            }

            TableDefinition cleanedDef = CleanTableIndexesForSalvage(
                at, audit.SortOrder, d, entries, suppressedRelationshipNames, ref suppressedCount);
            preCleanedTables.Add((at, cleanedDef));
            retainedLogicalByTable[at.ObjectRow.Id] = [.. cleanedDef.LogicalIndexes.Select(static li => (uint)li.Number)];
        }

        // Pass 2: suppress any FK whose RelatedTable or RelatedIndex was suppressed (preserving source li.Number),
        // recording its relationship name so FilterRelationships strips dangling MSysRelationships rows (BUG-CRB-085).
        var retainedTables = new List<DatabaseCompactor.SourceUserTable>(preCleanedTables.Count);
        foreach ((AuditedTable at, TableDefinition cleanedDef) in preCleanedTables)
        {
            var finalLog = new List<LogicalIndex>(cleanedDef.LogicalIndexes.Count);
            foreach (LogicalIndex li in cleanedDef.LogicalIndexes)
            {
                if (li.RelatedTable != 0
                    && (!retainedLogicalByTable.TryGetValue((int)li.RelatedTable, out HashSet<uint>? parentLog)
                        || (li.RelatedIndex != 0xFFFFFFFFu && !parentLog.Contains(li.RelatedIndex))))
                {
                    if (!string.IsNullOrEmpty(li.Name))
                    {
                        suppressedRelationshipNames.Add(li.Name);
                    }
                    suppressedCount++;
                    entries.Add(new SalvageEntry(
                        StartOffset: (long)at.ObjectRow.Id * d.PageSize,
                        Length: d.PageSize,
                        PageNumbers: [(uint)at.ObjectRow.Id],
                        NativeObjectId: at.ObjectRow.Id,
                        ObjectName: at.ObjectRow.Name,
                        DamageClass: DamageClass.BrokenCatalogLink,
                        OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                        RecoveryAction: "SuppressBrokenForeignKeyConstraint",
                        DestinationAssociation: $"table:{at.ObjectRow.Name};fk:{li.Name}",
                        DefectEvidence: $"Foreign key '{li.Name}' on '{at.ObjectRow.Name}' referenced suppressed table {li.RelatedTable} / index {li.RelatedIndex}; constraint suppressed."));
                    continue;
                }
                finalLog.Add(li);
            }

            List<PhysicalIndex> finalPhys = [.. cleanedDef.PhysicalIndexes];
            if (finalLog.Count != cleanedDef.LogicalIndexes.Count)
            {
                // Prune any physical index left unreferenced after Pass 2 FK suppression, preserving ACCDB hidden-index entries (ExtendedFlags & 0x02).
                var referencedPhys = new HashSet<int>(finalLog.Select(static li => li.PhysicalNumber));
                var prunedPhys = new List<PhysicalIndex>(cleanedDef.PhysicalIndexes.Count);
                var physOldToNew = new Dictionary<int, int>();
                foreach (PhysicalIndex phys in cleanedDef.PhysicalIndexes)
                {
                    if (!referencedPhys.Contains(phys.Number) && (phys.ExtendedFlags & 0x02) == 0)
                    {
                        continue;
                    }
                    int newNum = prunedPhys.Count;
                    physOldToNew[phys.Number] = newNum;
                    prunedPhys.Add(phys with { Number = newNum });
                }
                finalPhys = prunedPhys;
                for (int i = 0; i < finalLog.Count; i++)
                {
                    finalLog[i] = finalLog[i] with { PhysicalNumber = physOldToNew[finalLog[i].PhysicalNumber] };
                }
            }

            TableDefinition finalDef = cleanedDef with { PhysicalIndexes = finalPhys, LogicalIndexes = finalLog };
            List<DatabaseCompactor.SourceRawRow> rows = [.. at.VerifiedRows.Select(static v => v.Row)];
            retainedTables.Add(new DatabaseCompactor.SourceUserTable(at.ObjectRow, finalDef, rows));
        }

        // Build positive allowlist of retained table names (retained user tables + retained linked tables + retained system tables),
        // plus sourceTableNames (all table names present in MSysObjects before salvage suppression) to avoid duplicate manifest entries
        // for links already reported as pre-existing orphans by DamageClassifier.Audit.
        var sourceTableNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var retainedTableNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (DatabaseCompactor.SourceUserTable t in retainedTables)
        {
            retainedTableNames.Add(t.Object.Name);
        }
        bool isAccdb = audit.Format is not null && audit.Format != FileFormat.Jet4;
        foreach (DatabaseCompactor.SourceObjectRow o in audit.SourceObjects)
        {
            if (o.Type == d.Catalog.LocalTableType || o.Type is 4 or 6)
            {
                sourceTableNames.Add(o.Name);
            }
            if (suppressedIds.Contains(o.Id))
            {
                continue;
            }
            if (o.Type is 4 or 6)
            {
                retainedTableNames.Add(o.Name);
            }
            else if (o.Type == d.Catalog.LocalTableType
                && (DatabaseCompactor.CoreSystemTableIds.Contains(o.Id)
                    || (isAccdb
                        && DatabaseCompactor.AccdbComplexSystemTableIds.Contains(o.Id)
                        && o.Name.StartsWith("MSysComplex", StringComparison.Ordinal))))
            {
                retainedTableNames.Add(o.Name);
            }
        }

        // Filter orphaned Type = 9 SQL CHECK constraints against positive retainedTableNames allowlist (never relying on suppressedNames).
        foreach (DatabaseCompactor.SourceObjectRow o in audit.SourceObjects)
        {
            if (suppressedIds.Contains(o.Id) || o.Type != CheckConstraintCatalog.ObjectType)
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
            if (string.IsNullOrEmpty(targetTable) || !retainedTableNames.Contains(targetTable))
            {
                suppressedIds.Add(o.Id);
                suppressedCount++;
                // Pre-existing orphans (target absent from sourceTableNames) were already logged by DamageClassifier.Audit.
                if (!string.IsNullOrEmpty(targetTable) && sourceTableNames.Contains(targetTable))
                {
                    entries.Add(new SalvageEntry(
                        StartOffset: 2L * d.PageSize,
                        Length: d.PageSize,
                        PageNumbers: [2u],
                        NativeObjectId: o.Id,
                        ObjectName: o.Name,
                        DamageClass: DamageClass.BrokenCatalogLink,
                        OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                        RecoveryAction: "SuppressOrphanedCheckConstraint",
                        DestinationAssociation: null,
                        DefectEvidence: $"SQL CHECK constraint '{o.Name}' (id={o.Id}) references table '{targetTable}' which was suppressed; constraint suppressed."));
                }
            }
        }

        // Filter MSysRelationships first so every suppressed relationship (whether from suppressed endpoint tables or
        // suppressed Pass 1/Pass 2 FK indexes) also strips its MSysObjects Type = 8 row and MSysACEs rows atomically.
        List<DatabaseCompactor.SourceRawRow> retainedRels = FilterRelationships(
            audit.RelationshipsDef!, audit.RelationshipsRows, retainedTableNames, sourceTableNames, suppressedRelationshipNames, d, entries, ref suppressedCount);

        if (suppressedRelationshipNames.Count > 0)
        {
            const short RelationshipObjectType = 8;
            const int RelationshipsContainerId = 0x0F000003;
            foreach (DatabaseCompactor.SourceObjectRow o in audit.SourceObjects)
            {
                if (o.Type == RelationshipObjectType
                    && o.ParentId == RelationshipsContainerId
                    && suppressedRelationshipNames.Contains(o.Name))
                {
                    suppressedIds.Add(o.Id);
                }
            }
        }

        // Filter MSysObjects, then build positive allowlists for MSysACEs, MSysQueries, and MSysComplexColumns.
        List<DatabaseCompactor.SourceObjectRow> retainedObjects =
        [
            .. audit.SourceObjects.Where(o =>
                !suppressedIds.Contains(o.Id)
                && !(o.Type == d.Catalog.QueryObjectType && audit.SuppressedQueryIds.Contains(o.Id))),
        ];
        var retainedObjectIds = new HashSet<int>(retainedObjects.Select(static o => o.Id));
        var retainedQueryIds = new HashSet<int>(retainedObjects.Where(o => o.Type == d.Catalog.QueryObjectType).Select(static o => o.Id));
        var retainedLocalTableIds = new HashSet<int>(retainedTables.Select(static t => t.Object.Id));

        List<DatabaseCompactor.SourceAceRow> retainedAces =
        [
            .. audit.SourceAces.Where(a => retainedObjectIds.Contains(a.ObjectId)),
        ];

        List<DatabaseCompactor.SourceRawRow> retainedQueries = FilterQueries(
            audit.QueriesDef!, audit.QueriesRows, retainedQueryIds);

        List<DatabaseCompactor.SourceRawRow> retainedComplexCols = FilterComplexColumns(
            audit.ComplexColsDef, audit.ComplexColsRows, retainedLocalTableIds, suppressedIds);

        ushort requestedCp = audit.CodePage == 0 ? NewDatabaseRequest.WesternCodePage : audit.CodePage;
        ushort targetCp = 0;
        bool targetCpOk = audit.Format is { } auditFormat
            && (allowModernFormats
                ? NewDatabaseRequest.TryResolveStreamingCompactTargetCodePage(auditFormat, audit.SortOrder, requestedCp, out targetCp)
                : NewDatabaseRequest.TryResolveCompactTargetCodePage(auditFormat, audit.SortOrder, requestedCp, out targetCp));
        if (!targetCpOk)
        {
            SalvageManifest sortCapManifest = SalvageManifest.Create(
                audit.Format,
                audit.SourceLength,
                audit.SourceSha256,
                RepairStatus.UnsupportedCapability,
                isLossless: false,
                AccessFailureKind.None,
                null,
                entries,
                rebuiltIndexes,
                suppressedCount,
                notModelledTag: "NotModelled.SortOrder",
                capabilityRefusalDetail: $"Salvage target sort order {audit.SortOrder} CP {requestedCp} is not recorded.");
            return new ConservativeRepairResult(null, sortCapManifest);
        }

        // Modern ACCDB formats whose legacy in-memory destination header synthesis is not recorded (Ace2016, Ace2019,
        // or non-agile Ace2010) return an explicit capability refusal for the in-memory Salvage API while preserving
        // the real audit entries (BUG-CRB-085). Streaming SalvageFile(source, destination) admits all four ACE formats
        // (A-04 §6.4, P6, T-LARGE-12).
        bool srcIsAgileFlaggedAce2010 = audit.Format == FileFormat.Ace2010
            && sourceImage.SourceLength >= d.PageSize
            && sourceImage.GetPage(0).Span[d.Header.Version.Offset + 1] == 0x01;
        bool canSynthesizeTarget = allowModernFormats
            ? audit.Format is FileFormat.Jet4 or FileFormat.Ace2007 or FileFormat.Ace2010 or FileFormat.Ace2016 or FileFormat.Ace2019
            : audit.Format is FileFormat.Jet4 or FileFormat.Ace2007 || srcIsAgileFlaggedAce2010;
        if (!canSynthesizeTarget)
        {
            SalvageManifest capManifest = SalvageManifest.Create(
                audit.Format,
                audit.SourceLength,
                audit.SourceSha256,
                RepairStatus.UnsupportedCapability,
                isLossless: false,
                AccessFailureKind.None,
                null,
                entries,
                rebuiltIndexes,
                suppressedCount,
                notModelledTag: "NotModelled.SalvageTargetFormat",
                capabilityRefusalDetail: $"Salvage destination header synthesis for {audit.Format} is not recorded.");
            return new ConservativeRepairResult(null, capManifest);
        }

        CompactResult buildResult = DatabaseCompactor.BuildImageFromModel(
            d,
            audit.Format!.Value,
            audit.SortOrder,
            targetCp,
            deterministicCreationBits,
            workingDirectory: null,
            srcIsAccdb: isAccdb,
            dstIsAccdb: isAccdb,
            isMdbToAccdb: false,
            dstPassword: null,
            dstJet4Encrypt: false,
            dstJet4EncKey: null,
            accdbEncryptionMaterial: null,
            retainedObjects,
            retainedAces,
            audit.QueriesDef!,
            retainedQueries,
            audit.RelationshipsDef!,
            retainedRels,
            audit.ComplexColsDef,
            retainedComplexCols,
            retainedTables,
            resolveRelativeLinks: false,
            dstAce2010AgileFlag: srcIsAgileFlaggedAce2010);

        if (!buildResult.Succeeded || buildResult.Image is null)
        {
            if (buildResult.FailureKind is CompactFailureKind.NotModelled or CompactFailureKind.SortOrderNotModelled)
            {
                SalvageManifest capManifest = SalvageManifest.Create(
                    audit.Format,
                    audit.SourceLength,
                    audit.SourceSha256,
                    RepairStatus.UnsupportedCapability,
                    isLossless: false,
                    AccessFailureKind.None,
                    null,
                    entries,
                    rebuiltIndexes,
                    suppressedCount,
                    notModelledTag: buildResult.NotModelledTag ?? "NotModelled.SalvageDestinationBuild",
                    capabilityRefusalDetail: buildResult.Detail);
                return new ConservativeRepairResult(null, capManifest);
            }

            entries.Add(new SalvageEntry(
                StartOffset: 0,
                Length: audit.SourceLength,
                PageNumbers: [],
                NativeObjectId: null,
                ObjectName: null,
                DamageClass: DamageClass.CorruptHeaderOrPageBounds,
                OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                RecoveryAction: "RefuseUnbuildableSalvageDestination",
                DestinationAssociation: null,
                DefectEvidence: $"{buildResult.NotModelledTag ?? buildResult.FailureKind.ToString()}: {buildResult.Detail}"));

            SalvageManifest failManifest = SalvageManifest.Create(
                audit.Format,
                audit.SourceLength,
                audit.SourceSha256,
                RepairStatus.UnrecoverableFormat,
                isLossless: false,
                AccessFailureKind.None,
                null,
                entries,
                rebuiltIndexes,
                suppressedCount);
            return new ConservativeRepairResult(null, failManifest);
        }

        SalvageManifest salvageManifest = SalvageManifest.Create(
            audit.Format,
            audit.SourceLength,
            audit.SourceSha256,
            RepairStatus.SalvagedWithManifest,
            isLossless: false,
            AccessFailureKind.None,
            null,
            entries,
            rebuiltIndexes,
            suppressedCount);
        return new ConservativeRepairResult(buildResult.Image, salvageManifest);
    }

    /// <summary>
    /// Read and conservatively salvage a source file through <see cref="IPositionedFile"/> using bounded streaming
    /// hashing and a bounded LRU page cache (W-L4/bounded-repair, M-03, T-PLAT-50), verifying initial and final
    /// <see cref="FileIdentity"/>, incarnation, and extent before, during, and after reading. Never allocates a
    /// whole-file contiguous <c>byte[]</c> buffer. Any extent exceeding <see cref="RepairPolicy.MaxSourceBytes"/>
    /// returns <see cref="RepairStatus.AccessOrTransportFailure"/> with <see cref="AccessFailureKind.CapacityExceeded"/>;
    /// any access, sharing, permission, replacement, or short-read transport failure returns
    /// <see cref="RepairStatus.AccessOrTransportFailure"/> with <c>DestinationImage == null</c> and zero corruption diagnoses.
    /// </summary>
    public static ConservativeRepairResult SalvageFile(
        IPositionedFile sourceFile,
        RepairPolicy? policy = null,
        FormatDescriptor? descriptor = null)
    {
        ArgumentNullException.ThrowIfNull(sourceFile);
        policy ??= RepairPolicy.Default;
        policy.Validate();
        FormatDescriptor d = descriptor ?? FormatDescriptor.Jet4Family;

        long knownLength = 0;
        try
        {
            FileIdentity initialIdentity = sourceFile.Identity;
            ulong initialIncarnation = sourceFile.Incarnation;
            ulong initialExtent = sourceFile.GetExtent();
            ulong maxAddressable = Math.Min((ulong)policy.MaxSourceBytes, (ulong)uint.MaxValue * (ulong)d.PageSize);
            if (initialExtent > maxAddressable)
            {
                long reportedLength = initialExtent <= (ulong)long.MaxValue ? (long)initialExtent : long.MaxValue;
                return TransportFailure(
                    reportedLength,
                    AccessFailureKind.CapacityExceeded,
                    $"Source extent {initialExtent} bytes exceeds repairer maximum addressable source limit of {maxAddressable} bytes.");
            }
            knownLength = (long)initialExtent;

            BoundedPositionedRepairPageSource boundedSource = BoundedPositionedRepairPageSource.OpenAndVerifyHash(
                sourceFile,
                d.PageSize,
                policy.MaxCachedPages,
                initialIdentity,
                initialIncarnation,
                initialExtent,
                MapNativeError,
                MapIoException,
                computeSha256: policy.ComputeSourceSha256);

            ConservativeRepairResult result = SalvageCore(boundedSource, policy, d);
            boundedSource.VerifyFinalConsistency();
            return result;
        }
        catch (RepairTransportException ex)
        {
            return TransportFailure(knownLength, ex.Kind, ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            return TransportFailure(knownLength, AccessFailureKind.AccessDenied, ex.Message);
        }
        catch (OperationCanceledException ex)
        {
            return TransportFailure(knownLength, AccessFailureKind.InterruptedRead, ex.Message);
        }
        catch (IOException ex)
        {
            return TransportFailure(knownLength, MapIoException(ex), ex.Message);
        }
    }

    /// <summary>
    /// Stream-audit and conservatively salvage a source file (including <c>&gt; 2 GiB</c>
    /// <see cref="LargeFileState.LargeActive"/> databases up to 64 GiB across all four ACE formats) into a separate
    /// positioned <paramref name="destinationFile"/> using bounded LRU reads, 2 MiB flat <see cref="PageBitset"/>
    /// ownership tracking, and <see cref="DatabaseCompactor.CompactFile"/> for clean images (A-04 §6.4, <c>P6</c>,
    /// <c>T-LARGE-12</c>, <c>T-LARGE-17</c>).
    /// </summary>
    public static SalvageManifest SalvageFile(
        IPositionedFile sourceFile,
        IPositionedFile destinationFile,
        RepairPolicy? policy = null,
        Func<IPositionedFile>? scratchFactory = null,
        FormatDescriptor? descriptor = null)
    {
        ArgumentNullException.ThrowIfNull(sourceFile);
        ArgumentNullException.ThrowIfNull(destinationFile);
        policy ??= RepairPolicy.LargeFileDefault;
        policy.Validate();
        FormatDescriptor d = descriptor ?? FormatDescriptor.Jet4Family;

        long knownLength = 0;
        try
        {
            FileIdentity initialIdentity = sourceFile.Identity;
            ulong initialIncarnation = sourceFile.Incarnation;
            ulong initialExtent = sourceFile.GetExtent();
            ulong maxAddressable = Math.Min((ulong)policy.MaxSourceBytes, LargeFileMode.LargeFileMaxExtentBytes);
            if (initialExtent > maxAddressable)
            {
                long reportedLength = initialExtent <= (ulong)long.MaxValue ? (long)initialExtent : long.MaxValue;
                return TransportFailure(
                    reportedLength,
                    AccessFailureKind.CapacityExceeded,
                    $"Source extent {initialExtent} bytes exceeds repairer maximum addressable source limit of {maxAddressable} bytes.").Manifest;
            }
            knownLength = (long)initialExtent;

            BoundedPositionedRepairPageSource boundedSource = BoundedPositionedRepairPageSource.OpenAndVerifyHash(
                sourceFile,
                d.PageSize,
                policy.MaxCachedPages,
                initialIdentity,
                initialIncarnation,
                initialExtent,
                MapNativeError,
                MapIoException,
                computeSha256: policy.ComputeSourceSha256);

            DamageAuditReport audit = DamageClassifier.Audit(boundedSource, policy, d);
            if (audit.IsUnrecoverable)
            {
                boundedSource.VerifyFinalConsistency();
                return SalvageManifest.Create(
                    audit.Format,
                    audit.SourceLength,
                    audit.SourceSha256,
                    RepairStatus.UnrecoverableFormat,
                    isLossless: false,
                    AccessFailureKind.None,
                    null,
                    audit.Entries,
                    audit.RebuiltIndexCount,
                    audit.SuppressedObjectCount);
            }

            ulong deterministicCreationBits = audit.CreationDateBits != 0
                ? audit.CreationDateBits
                : FallbackCreationDateBits;

            if (!audit.HasAnyDamage)
            {
                var cleanReq = new CompactRequest(
                    TargetFormat: audit.Format!.Value,
                    TargetSortOrder: audit.SortOrder,
                    TargetCodePage: audit.CodePage == 0 ? NewDatabaseRequest.WesternCodePage : audit.CodePage,
                    CreationDateBits: deterministicCreationBits,
                    ResolveRelativeLinks: false,
                    TargetLargeFileMode: TargetLargeFileMode.Preserve);
                CompactFileResult cleanCompact = DatabaseCompactor.CompactFile(
                    sourceFile,
                    destinationFile,
                    cleanReq,
                    scratchFactory,
                    d);
                if (cleanCompact.Succeeded)
                {
                    boundedSource.VerifyFinalConsistency();
                    return SalvageManifest.Create(
                        audit.Format,
                        audit.SourceLength,
                        audit.SourceSha256,
                        RepairStatus.CleanNoRepairNeeded,
                        isLossless: true,
                        AccessFailureKind.None,
                        null,
                        audit.Entries,
                        rebuiltIndexCount: 0,
                        suppressedObjectCount: 0);
                }

                if (cleanCompact.FailureKind is CompactFailureKind.NotModelled or CompactFailureKind.SortOrderNotModelled)
                {
                    boundedSource.VerifyFinalConsistency();
                    return SalvageManifest.Create(
                        audit.Format,
                        audit.SourceLength,
                        audit.SourceSha256,
                        RepairStatus.UnsupportedCapability,
                        isLossless: false,
                        AccessFailureKind.None,
                        null,
                        audit.Entries,
                        rebuiltIndexCount: 0,
                        suppressedObjectCount: 0,
                        notModelledTag: cleanCompact.NotModelledTag ?? "NotModelled.SalvageDestinationBuild",
                        capabilityRefusalDetail: cleanCompact.Detail);
                }

                var cleanFailEntries = new List<SalvageEntry>(audit.Entries)
                {
                    new(
                        StartOffset: 0,
                        Length: audit.SourceLength,
                        PageNumbers: [],
                        NativeObjectId: null,
                        ObjectName: null,
                        DamageClass: DamageClass.CorruptHeaderOrPageBounds,
                        OutcomeKind: SalvageOutcomeKind.Uncertain,
                        RecoveryAction: "RefuseUnmodelledCleanDestinationBuild",
                        DestinationAssociation: null,
                        DefectEvidence: $"{cleanCompact.NotModelledTag ?? cleanCompact.FailureKind.ToString()}: {cleanCompact.Detail}"),
                };
                boundedSource.VerifyFinalConsistency();
                return SalvageManifest.Create(
                    audit.Format,
                    audit.SourceLength,
                    audit.SourceSha256,
                    RepairStatus.UnrecoverableFormat,
                    isLossless: false,
                    AccessFailureKind.None,
                    null,
                    cleanFailEntries,
                    rebuiltIndexCount: 0,
                    suppressedObjectCount: 0);
            }

            // Gate 4 Finding #7: damaged salvage rebuilds retained verified rows via BuildImageFromModel (bounded
            // by StandardMaxExtentBytes in-memory). Guard cleanly if retained live data exceeds StandardMaxExtentBytes.
            long retainedRowCount = audit.AuditedTables.Sum(static t => t.IsSuppressed ? 0L : t.VerifiedRows.Count);
            if (retainedRowCount > 0 && policy.MaxTotalSalvageBytes > (long)LargeFileMode.StandardMaxExtentBytes
                && audit.AuditedTables.Sum(static t => t.IsSuppressed ? 0L : (long)t.VerifiedRows.Count * 16L) > (long)LargeFileMode.StandardMaxExtentBytes)
            {
                boundedSource.VerifyFinalConsistency();
                return SalvageManifest.Create(
                    audit.Format,
                    audit.SourceLength,
                    audit.SourceSha256,
                    RepairStatus.UnsupportedCapability,
                    isLossless: false,
                    AccessFailureKind.None,
                    null,
                    audit.Entries,
                    audit.RebuiltIndexCount,
                    audit.SuppressedObjectCount,
                    notModelledTag: "NotModelled.LargeDamagedStreamingRebuild",
                    capabilityRefusalDetail: "Salvaging a damaged database with > 2 GiB of live verified rows requires streaming damaged rebuild.");
            }

            ConservativeRepairResult damaged = SalvageDamagedFromAudit(
                boundedSource,
                audit,
                deterministicCreationBits,
                d,
                allowModernFormats: true);
            if (damaged.DestinationImage is { } destBytes)
            {
                WriteWholeImageToFile(destinationFile, destBytes);
            }
            boundedSource.VerifyFinalConsistency();
            return damaged.Manifest;
        }
        catch (RepairTransportException ex)
        {
            return TransportFailure(knownLength, ex.Kind, ex.Message).Manifest;
        }
        catch (UnauthorizedAccessException ex)
        {
            return TransportFailure(knownLength, AccessFailureKind.AccessDenied, ex.Message).Manifest;
        }
        catch (OperationCanceledException ex)
        {
            return TransportFailure(knownLength, AccessFailureKind.InterruptedRead, ex.Message).Manifest;
        }
        catch (IOException ex)
        {
            return TransportFailure(knownLength, MapIoException(ex), ex.Message).Manifest;
        }
    }

    private static void WriteWholeImageToFile(IPositionedFile destination, byte[] image)
    {
        const int ChunkBytes = 1024 * 1024;
        ulong offset = 0;
        while (offset < (ulong)image.Length)
        {
            int len = (int)Math.Min((ulong)ChunkBytes, (ulong)image.Length - offset);
            TransferReceipt receipt = destination.WriteAt(offset, image.AsMemory((int)offset, len));
            if (receipt.Status != TransferStatus.Complete || receipt.ProvenPrefixBytes != (ulong)len)
            {
                throw new RepairTransportException(
                    AccessFailureKind.IoFailure,
                    $"Salvage destination WriteAt failed at offset {offset}: status={receipt.Status}, proven={receipt.ProvenPrefixBytes}/{len}, err={receipt.NativeError}.");
            }
            offset += (ulong)len;
        }
        FileOperationResult ext = destination.SetExtent((ulong)image.Length);
        if (!ext.Succeeded)
        {
            throw new RepairTransportException(
                AccessFailureKind.IoFailure,
                $"Salvage destination SetExtent({image.Length}) failed (err={ext.NativeError}).");
        }
        FileOperationResult flush = destination.Flush();
        if (!flush.Succeeded)
        {
            throw new RepairTransportException(
                AccessFailureKind.IoFailure,
                $"Salvage destination Flush failed (err={flush.NativeError}).");
        }
    }

    private static ConservativeRepairResult TransportFailure(long sourceLength, AccessFailureKind kind, string detail)
    {
        SalvageManifest manifest = SalvageManifest.Create(
            format: null,
            sourceLength: sourceLength,
            sourceSha256: string.Empty,
            status: RepairStatus.AccessOrTransportFailure,
            isLossless: false,
            accessFailureKind: kind,
            accessFailureDetail: detail,
            entries: [],
            rebuiltIndexCount: 0,
            suppressedObjectCount: 0);
        return new ConservativeRepairResult(null, manifest);
    }

    private static AccessFailureKind MapNativeError(int? nativeError) => nativeError switch
    {
        Win32AccessDenied or PosixEperm or PosixEacces => AccessFailureKind.AccessDenied,
        Win32SharingViolation or Win32LockViolation or Win32LockFailed or PosixEagain or PosixEbusy => AccessFailureKind.BusyOrLocked,
        Win32OperationAborted or PosixEintr => AccessFailureKind.InterruptedRead,
        _ => AccessFailureKind.IoFailure,
    };

    private static AccessFailureKind MapIoException(IOException ex)
    {
        int code = ex.HResult & 0xFFFF;
        if (ex.HResult == unchecked((int)0x80070020)
            || ex.HResult == unchecked((int)0x80070021)
            || ex.HResult == unchecked((int)0x800700A7)
            || code is Win32SharingViolation or Win32LockViolation or Win32LockFailed)
        {
            return AccessFailureKind.BusyOrLocked;
        }
        if (ex.HResult == unchecked((int)0x80070005) || code == Win32AccessDenied)
        {
            return AccessFailureKind.AccessDenied;
        }
        string msg = ex.Message;
        if (msg.Contains("lock", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("sharing violation", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("used by another process", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("busy", StringComparison.OrdinalIgnoreCase))
        {
            return AccessFailureKind.BusyOrLocked;
        }
        if (msg.Contains("denied", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("permission", StringComparison.OrdinalIgnoreCase))
        {
            return AccessFailureKind.AccessDenied;
        }
        return AccessFailureKind.IoFailure;
    }

    private static TableDefinition CleanTableIndexesForSalvage(
        AuditedTable at,
        TextSortOrder sortOrder,
        FormatDescriptor d,
        List<SalvageEntry> entries,
        HashSet<string> suppressedRelationshipNames,
        ref int suppressedCount)
    {
        TableDefinition def = at.Definition!;
        var dropPhysNums = new HashSet<int>(at.UnsupportedOrCorruptIndexPhysicalNumbers);

        // Also check whether any retained/rebuilt index uses an unmodelled codec or has duplicate keys on a Unique index.
        foreach (PhysicalIndex phys in def.PhysicalIndexes)
        {
            if (dropPhysNums.Contains(phys.Number)) continue;

            if (!CanBuildPhysicalIndex(def, phys, at.VerifiedRows, sortOrder, d, out bool uniqueViolation))
            {
                dropPhysNums.Add(phys.Number);
                suppressedCount++;
                entries.Add(new SalvageEntry(
                    StartOffset: (long)at.ObjectRow.Id * d.PageSize,
                    Length: d.PageSize,
                    PageNumbers: [(uint)at.ObjectRow.Id],
                    NativeObjectId: at.ObjectRow.Id,
                    ObjectName: at.ObjectRow.Name,
                    DamageClass: DamageClass.DamagedIndexWithVerifiedRows,
                    OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                    RecoveryAction: uniqueViolation
                        ? "SuppressUniqueConstraintViolatedByRetainedRows"
                        : "SuppressUnmodelledPhysicalIndex",
                    DestinationAssociation: $"table:{at.ObjectRow.Name};index:phys#{phys.Number}",
                    DefectEvidence: uniqueViolation
                        ? $"Unique index phys#{phys.Number} on '{at.ObjectRow.Name}' has duplicate keys among retained rows; index suppressed."
                        : $"Physical index phys#{phys.Number} on '{at.ObjectRow.Name}' uses an unmodelled key codec; index suppressed."));
            }
        }

        // Filter physical indexes and remap physical numbers 0..M-1.
        var keptPhys = new List<PhysicalIndex>();
        var physOldToNew = new Dictionary<int, int>();
        foreach (PhysicalIndex phys in def.PhysicalIndexes)
        {
            if (dropPhysNums.Contains(phys.Number)) continue;
            int newNum = keptPhys.Count;
            physOldToNew[phys.Number] = newNum;
            keptPhys.Add(phys with { Number = newNum });
        }

        // Keep only logical indexes whose physical tree survived; preserve source Number so
        // DatabaseCompactor.BuildUserTable builds logicalOldToNew accurately for FK RelatedIndex remapping.
        var keptLog = new List<LogicalIndex>();
        foreach (LogicalIndex li in def.LogicalIndexes)
        {
            if (!physOldToNew.TryGetValue(li.PhysicalNumber, out int mappedPhys))
            {
                if (li.RelatedTable != 0 && !string.IsNullOrEmpty(li.Name))
                {
                    suppressedRelationshipNames.Add(li.Name);
                }
                continue;
            }
            keptLog.Add(li with { PhysicalNumber = mappedPhys });
        }

        return def with
        {
            PhysicalIndexes = keptPhys,
            LogicalIndexes = keptLog,
        };
    }

    private static bool CanBuildPhysicalIndex(
        TableDefinition table,
        PhysicalIndex phys,
        List<(DatabaseCompactor.SourceRawRow Row, RowId Root)> rows,
        TextSortOrder sortOrder,
        FormatDescriptor d,
        out bool uniqueViolation)
    {
        uniqueViolation = false;
        bool isUnique = phys.Unique(d.IndexDescriptor);
        bool ignoreNulls = phys.IgnoreNulls(d.IndexDescriptor);
        var colByPhys = table.Columns.ToDictionary(c => c.PhysicalNumber);
        var seenKeys = isUnique ? new HashSet<string>(StringComparer.Ordinal) : null;
        byte[] colScratch = DatabaseCompactor.AllocateSingleFieldKeyScratch(phys.Columns, colByPhys, sortOrder);
        Span<byte> finalKeyBuf = stackalloc byte[IndexKeys.MaxUnshortenedKey];

        foreach ((DatabaseCompactor.SourceRawRow row, _) in rows)
        {
            bool allNull = true;
            bool anyNull = false;
            foreach (IndexColumn ic in phys.Columns)
            {
                if (!colByPhys.TryGetValue(ic.PhysicalNumber, out ColumnDescriptor? col))
                {
                    return false;
                }
                DatabaseCompactor.SourceFieldData f = DatabaseCompactor.GetFieldOrNull(row, col.PhysicalNumber);
                if (f.IsNull)
                {
                    anyNull = true;
                }
                else
                {
                    allNull = false;
                }
            }
            if (ignoreNulls && allNull) continue;
            if (!DatabaseCompactor.TryEncodeCompositeIndexKey(
                phys.Columns, colByPhys, row, sortOrder, ref colScratch, finalKeyBuf, out int finalLen, out _))
            {
                return false;
            }
            if (seenKeys is not null && !anyNull)
            {
                string hexKey = Convert.ToHexString(finalKeyBuf[..finalLen]);
                if (!seenKeys.Add(hexKey))
                {
                    uniqueViolation = true;
                    return false;
                }
            }
        }
        return true;
    }

    private static void PropagateAtomicComplexTableSuppression(
        DamageAuditReport audit,
        FormatDescriptor d,
        HashSet<int> suppressedIds,
        HashSet<string> suppressedNames,
        List<SalvageEntry> entries,
        ref int suppressedCount)
    {
        var auditedById = new Dictionary<int, AuditedTable>(audit.AuditedTables.Count);
        foreach (AuditedTable at in audit.AuditedTables)
        {
            auditedById.TryAdd(at.ObjectRow.Id, at);
        }
        var objectById = new Dictionary<int, DatabaseCompactor.SourceObjectRow>(audit.SourceObjects.Count);
        foreach (DatabaseCompactor.SourceObjectRow obj in audit.SourceObjects)
        {
            objectById.TryAdd(obj.Id, obj);
        }

        var complexPairs = new List<(int ConceptualId, int FlatId, int TypeId, string? ColumnName)>();
        if (audit.ComplexColsDef is { } ccDef && audit.ComplexColsRows.Count > 0)
        {
            ColumnDescriptor? colConc = ccDef.Columns.SingleOrDefault(c => c.Name == "ConceptualTableID");
            ColumnDescriptor? colFlat = ccDef.Columns.SingleOrDefault(c => c.Name == "FlatTableID");
            ColumnDescriptor? colType = ccDef.Columns.SingleOrDefault(c => c.Name == "ComplexTypeObjectID");
            ColumnDescriptor? colName = ccDef.Columns.SingleOrDefault(c => c.Name == "ColumnName");
            if (colConc is not null && colFlat is not null)
            {
                foreach (DatabaseCompactor.SourceRawRow row in audit.ComplexColsRows)
                {
                    int cId = DatabaseCompactor.ReadInt32(row, colConc);
                    int fId = DatabaseCompactor.ReadInt32(row, colFlat);
                    int tId = colType is not null ? DatabaseCompactor.ReadInt32(row, colType) : 0;
                    string? colNameVal = colName is not null ? DatabaseCompactor.ReadText(row, colName) : null;
                    complexPairs.Add((cId, fId, tId, colNameVal));
                }
            }
        }

        bool IsRetainedTable(int tableId) =>
            tableId > 0
            && !suppressedIds.Contains(tableId)
            && auditedById.TryGetValue(tableId, out AuditedTable? at)
            && !at.IsSuppressed
            && at.Definition is not null;

        bool IsRetainedComplexType(int typeId) =>
            typeId == 0
            || (!suppressedIds.Contains(typeId)
                && (DatabaseCompactor.AccdbComplexSystemTableIds.Contains(typeId)
                    || IsRetainedTable(typeId)));

        bool IsDynamicComplexTypeTable(int tableId) =>
            tableId > 0 && !DatabaseCompactor.AccdbComplexSystemTableIds.Contains(tableId);

        bool SuppressTableById(int tableId, string recoveryAction, string defectEvidence, ref int count)
        {
            if (tableId <= 0 || !suppressedIds.Add(tableId))
            {
                return false;
            }
            string objName = $"Table#{tableId}";
            if (auditedById.TryGetValue(tableId, out AuditedTable? at))
            {
                at.IsSuppressed = true;
                objName = at.ObjectRow.Name;
                suppressedNames.Add(objName);
            }
            else if (objectById.TryGetValue(tableId, out DatabaseCompactor.SourceObjectRow? obj))
            {
                objName = obj.Name;
                suppressedNames.Add(objName);
            }
            count++;
            entries.Add(new SalvageEntry(
                StartOffset: (long)tableId * d.PageSize,
                Length: d.PageSize,
                PageNumbers: [(uint)tableId],
                NativeObjectId: tableId,
                ObjectName: objName,
                DamageClass: DamageClass.BrokenCatalogLink,
                OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                RecoveryAction: recoveryAction,
                DestinationAssociation: null,
                DefectEvidence: defectEvidence));
            return true;
        }

        bool changed = true;
        while (changed)
        {
            changed = false;

            // 1. Propagate suppression atomically across MSysComplexColumns (ConceptualTableID <-> FlatTableID <-> dynamic ComplexTypeObjectID).
            foreach ((int cId, int fId, int tId, _) in complexPairs)
            {
                bool concAlive = IsRetainedTable(cId);
                bool flatAlive = IsRetainedTable(fId);
                bool typeAlive = IsRetainedComplexType(tId);
                bool allAlive = concAlive && flatAlive && typeAlive;
                if (allAlive)
                {
                    continue;
                }

                if (flatAlive)
                {
                    string flatName = auditedById.TryGetValue(fId, out AuditedTable? flatAt) ? flatAt.ObjectRow.Name : $"Table#{fId}";
                    if (SuppressTableById(
                        fId,
                        "SuppressOrphanedComplexFlatTable",
                        $"Hidden complex backing table '{flatName}' (id={fId}) suppressed atomically because conceptual table id={cId} or complex type table id={tId} is suppressed or absent.",
                        ref suppressedCount))
                    {
                        changed = true;
                    }
                }
                if (concAlive)
                {
                    string concName = auditedById.TryGetValue(cId, out AuditedTable? concAt) ? concAt.ObjectRow.Name : $"Table#{cId}";
                    if (SuppressTableById(
                        cId,
                        "SuppressComplexConceptualTableWithDamagedBacking",
                        $"Conceptual table '{concName}' (id={cId}) suppressed atomically because its complex backing table id={fId} or complex type table id={tId} is suppressed or absent.",
                        ref suppressedCount))
                    {
                        changed = true;
                    }
                }
                if (IsDynamicComplexTypeTable(tId) && IsRetainedTable(tId))
                {
                    string typeName = auditedById.TryGetValue(tId, out AuditedTable? typeAt) ? typeAt.ObjectRow.Name : $"Table#{tId}";
                    if (SuppressTableById(
                        tId,
                        "SuppressOrphanedComplexTypeTable",
                        $"Dynamic complex type table '{typeName}' (id={tId}) suppressed atomically because conceptual table id={cId} or flat table id={fId} is suppressed or absent.",
                        ref suppressedCount))
                    {
                        changed = true;
                    }
                }
            }

            // 2. Any retained table still carrying a NativeTypes.Complex column must have a retained MSysComplexColumns backing pair.
            foreach (AuditedTable at in audit.AuditedTables)
            {
                if (!IsRetainedTable(at.ObjectRow.Id))
                {
                    continue;
                }
                foreach (ColumnDescriptor col in at.Definition!.Columns)
                {
                    if (col.TypeCode != NativeTypes.Complex)
                    {
                        continue;
                    }
                    bool hasRetainedBacking = audit.ComplexColsDef is not null
                        && complexPairs.Any(p =>
                            p.ConceptualId == at.ObjectRow.Id
                            && IsRetainedTable(p.FlatId)
                            && IsRetainedComplexType(p.TypeId)
                            && (string.IsNullOrEmpty(p.ColumnName) || string.Equals(p.ColumnName, col.Name, StringComparison.OrdinalIgnoreCase)));
                    if (!hasRetainedBacking)
                    {
                        if (SuppressTableById(
                            at.ObjectRow.Id,
                            "SuppressComplexConceptualTableWithMissingBacking",
                            audit.ComplexColsDef is null
                                ? $"Table '{at.ObjectRow.Name}' (id={at.ObjectRow.Id}) column '{col.Name}' (NativeTypes.Complex) suppressed because MSysComplexColumns (page 18) could not be recovered."
                                : $"Table '{at.ObjectRow.Name}' (id={at.ObjectRow.Id}) column '{col.Name}' (NativeTypes.Complex) lacks a retained backing flat table in MSysComplexColumns; table suppressed atomically.",
                            ref suppressedCount))
                        {
                            changed = true;
                        }
                        break;
                    }
                }
            }

            // 3. Any hidden f_<32hex>_* complex flat table or dynamic MSysComplexTypeVH_* table requires a recovered
            //    MSysComplexColumns and a retained conceptual+flat pair referencing it.
            if (audit.Format is not null && audit.Format != FileFormat.Jet4)
            {
                foreach (AuditedTable at in audit.AuditedTables)
                {
                    if (!IsRetainedTable(at.ObjectRow.Id))
                    {
                        continue;
                    }
                    if (CatalogObjectClassifier.IsHiddenComplexFlatTableName(at.ObjectRow.Name))
                    {
                        bool hasRetainedConceptual = audit.ComplexColsDef is not null
                            && complexPairs.Any(p => p.FlatId == at.ObjectRow.Id && IsRetainedTable(p.ConceptualId) && IsRetainedComplexType(p.TypeId));
                        if (!hasRetainedConceptual)
                        {
                            if (SuppressTableById(
                                at.ObjectRow.Id,
                                audit.ComplexColsDef is null
                                    ? "SuppressOrphanedComplexFlatTableWithoutComplexCatalog"
                                    : "SuppressOrphanedComplexFlatTable",
                                audit.ComplexColsDef is null
                                    ? $"Hidden complex flat table '{at.ObjectRow.Name}' (id={at.ObjectRow.Id}) suppressed because MSysComplexColumns (page 18) could not be recovered."
                                    : $"Hidden complex flat table '{at.ObjectRow.Name}' (id={at.ObjectRow.Id}) lacks a retained conceptual table in MSysComplexColumns; suppressed atomically.",
                                ref suppressedCount))
                            {
                                changed = true;
                            }
                        }
                    }
                    else if (at.ObjectRow.Name.StartsWith("MSysComplexTypeVH_", StringComparison.OrdinalIgnoreCase))
                    {
                        bool hasRetainedPair = audit.ComplexColsDef is not null
                            && complexPairs.Any(p => p.TypeId == at.ObjectRow.Id && IsRetainedTable(p.ConceptualId) && IsRetainedTable(p.FlatId));
                        if (!hasRetainedPair)
                        {
                            if (SuppressTableById(
                                at.ObjectRow.Id,
                                audit.ComplexColsDef is null
                                    ? "SuppressOrphanedComplexTypeTableWithoutComplexCatalog"
                                    : "SuppressOrphanedComplexTypeTable",
                                audit.ComplexColsDef is null
                                    ? $"Dynamic complex type table '{at.ObjectRow.Name}' (id={at.ObjectRow.Id}) suppressed because MSysComplexColumns (page 18) could not be recovered."
                                    : $"Dynamic complex type table '{at.ObjectRow.Name}' (id={at.ObjectRow.Id}) lacks a retained complex column pair in MSysComplexColumns; suppressed atomically.",
                                ref suppressedCount))
                            {
                                changed = true;
                            }
                        }
                    }
                }
            }
        }
    }

    private static List<DatabaseCompactor.SourceRawRow> FilterQueries(
        TableDefinition queriesDef,
        List<DatabaseCompactor.SourceRawRow> queriesRows,
        HashSet<int> retainedQueryIds)
    {
        ColumnDescriptor? colObj = queriesDef.Columns.SingleOrDefault(c => c.Name == "ObjectId");
        if (colObj is null) return [];
        var filtered = new List<DatabaseCompactor.SourceRawRow>(queriesRows.Count);
        foreach (DatabaseCompactor.SourceRawRow r in queriesRows)
        {
            int objId = DatabaseCompactor.ReadInt32(r, colObj);
            if (!retainedQueryIds.Contains(objId)) continue;
            filtered.Add(r);
        }
        return filtered;
    }

    private static List<DatabaseCompactor.SourceRawRow> FilterRelationships(
        TableDefinition relsDef,
        List<DatabaseCompactor.SourceRawRow> relsRows,
        HashSet<string> retainedTableNames,
        HashSet<string> sourceTableNames,
        HashSet<string> suppressedRelationshipNames,
        FormatDescriptor d,
        List<SalvageEntry> entries,
        ref int suppressedCount)
    {
        if (relsRows.Count == 0) return relsRows;
        ColumnDescriptor? colObj = relsDef.Columns.SingleOrDefault(c => c.Name == "szObject");
        ColumnDescriptor? colRef = relsDef.Columns.SingleOrDefault(c => c.Name == "szReferencedObject");
        ColumnDescriptor? colName = relsDef.Columns.SingleOrDefault(c => c.Name == "szRelationship");
        if (colObj is null || colRef is null) return [];

        var filtered = new List<DatabaseCompactor.SourceRawRow>(relsRows.Count);
        foreach (DatabaseCompactor.SourceRawRow r in relsRows)
        {
            bool objOk = DatabaseCompactor.TryReadText(r, colObj, out string? obj, out _);
            bool refOk = DatabaseCompactor.TryReadText(r, colRef, out string? refObj, out _);
            string? relNameVal = colName is not null && DatabaseCompactor.TryReadText(r, colName, out string? rn, out _) ? rn : null;
            if (!objOk || !refOk
                || string.IsNullOrEmpty(obj) || !retainedTableNames.Contains(obj)
                || string.IsNullOrEmpty(refObj) || !retainedTableNames.Contains(refObj))
            {
                if (!string.IsNullOrEmpty(relNameVal))
                {
                    suppressedRelationshipNames.Add(relNameVal);
                }
                suppressedCount++;
                // Pre-existing orphaned relationships (endpoint absent from sourceTableNames) were already logged by DamageClassifier.Audit.
                bool bothExistedInSource = objOk && refOk
                    && !string.IsNullOrEmpty(obj) && sourceTableNames.Contains(obj)
                    && !string.IsNullOrEmpty(refObj) && sourceTableNames.Contains(refObj);
                if (bothExistedInSource)
                {
                    string relName = relNameVal ?? "<unnamed>";
                    entries.Add(new SalvageEntry(
                        StartOffset: 5L * d.PageSize,
                        Length: d.PageSize,
                        PageNumbers: [5u],
                        NativeObjectId: 5,
                        ObjectName: relName,
                        DamageClass: DamageClass.BrokenCatalogLink,
                        OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                        RecoveryAction: "SuppressBrokenRelationship",
                        DestinationAssociation: null,
                        DefectEvidence: $"Relationship '{relName}' ({obj} -> {refObj}) references a suppressed table; relationship suppressed."));
                }
                continue;
            }
            if (!string.IsNullOrEmpty(relNameVal) && suppressedRelationshipNames.Contains(relNameVal))
            {
                suppressedCount++;
                entries.Add(new SalvageEntry(
                    StartOffset: 5L * d.PageSize,
                    Length: d.PageSize,
                    PageNumbers: [5u],
                    NativeObjectId: 5,
                    ObjectName: relNameVal,
                    DamageClass: DamageClass.BrokenCatalogLink,
                    OutcomeKind: SalvageOutcomeKind.EvidencedLoss,
                    RecoveryAction: "SuppressRelationshipWithSuppressedForeignKey",
                    DestinationAssociation: null,
                    DefectEvidence: $"Relationship '{relNameVal}' ({obj} -> {refObj}) had its backing foreign-key index suppressed; MSysRelationships row suppressed."));
                continue;
            }
            filtered.Add(r);
        }
        return filtered;
    }

    private static List<DatabaseCompactor.SourceRawRow> FilterComplexColumns(
        TableDefinition? ccDef,
        List<DatabaseCompactor.SourceRawRow> ccRows,
        HashSet<int> retainedLocalTableIds,
        HashSet<int> suppressedIds)
    {
        if (ccDef is null || ccRows.Count == 0) return [];
        ColumnDescriptor? colConc = ccDef.Columns.SingleOrDefault(c => c.Name == "ConceptualTableID");
        ColumnDescriptor? colFlat = ccDef.Columns.SingleOrDefault(c => c.Name == "FlatTableID");
        ColumnDescriptor? colType = ccDef.Columns.SingleOrDefault(c => c.Name == "ComplexTypeObjectID");
        if (colConc is null || colFlat is null) return [];
        var filtered = new List<DatabaseCompactor.SourceRawRow>(ccRows.Count);
        foreach (DatabaseCompactor.SourceRawRow r in ccRows)
        {
            int cId = DatabaseCompactor.ReadInt32(r, colConc);
            int fId = DatabaseCompactor.ReadInt32(r, colFlat);
            int tId = colType is not null ? DatabaseCompactor.ReadInt32(r, colType) : 0;
            bool typeRetained = colType is null
                || (!suppressedIds.Contains(tId)
                    && (DatabaseCompactor.AccdbComplexSystemTableIds.Contains(tId)
                        || retainedLocalTableIds.Contains(tId)));
            if (suppressedIds.Contains(cId) || suppressedIds.Contains(fId)
                || !retainedLocalTableIds.Contains(cId) || !retainedLocalTableIds.Contains(fId) || !typeRetained)
            {
                continue;
            }
            filtered.Add(r);
        }
        return filtered;
    }
}
