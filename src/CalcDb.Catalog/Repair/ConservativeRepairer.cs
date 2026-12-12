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
    private const int ReadChunkBytes = 64 * 1024;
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

        // Clean valid source -> separate destination built via DatabaseCompactor.Compact without touching source bytes.
        if (!audit.HasAnyDamage)
        {
            var cleanReq = new CompactRequest(
                TargetFormat: audit.Format!.Value,
                TargetSortOrder: audit.SortOrder,
                TargetCodePage: audit.CodePage == 0 ? NewDatabaseRequest.WesternCodePage : audit.CodePage,
                CreationDateBits: deterministicCreationBits);
            CompactResult cleanCompact = DatabaseCompactor.Compact(sourceImage.ToArray(), cleanReq, d);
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

            // If clean source hits an unmodelled DatabaseCompactor shape (e.g. dropped columns / overflow / multi-page TDef),
            // refuse cleanly rather than pretending repair succeeded.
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

        // Pass 1: clean each retained table's physical & logical indexes (preserving source li.Number for FK remapping).
        var preCleanedTables = new List<(AuditedTable Audited, TableDefinition CleanedDef)>();
        var retainedLogicalByTable = new Dictionary<int, HashSet<uint>>();
        foreach (AuditedTable at in audit.AuditedTables)
        {
            if (at.IsSuppressed || at.Definition is null)
            {
                continue;
            }

            TableDefinition cleanedDef = CleanTableIndexesForSalvage(
                at, audit.SortOrder, d, entries, ref suppressedCount);
            preCleanedTables.Add((at, cleanedDef));
            retainedLogicalByTable[at.ObjectRow.Id] = [.. cleanedDef.LogicalIndexes.Select(static li => (uint)li.Number)];
        }

        // Pass 2: suppress any FK whose RelatedTable or RelatedIndex was suppressed (preserving source li.Number).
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

        // Filter MSysObjects, MSysACEs, MSysQueries, MSysRelationships, and MSysComplexColumns consistently.
        List<DatabaseCompactor.SourceObjectRow> retainedObjects =
        [
            .. audit.SourceObjects.Where(o =>
                !suppressedIds.Contains(o.Id)
                && !(o.Type == d.Catalog.QueryObjectType && audit.SuppressedQueryIds.Contains(o.Id))),
        ];

        List<DatabaseCompactor.SourceAceRow> retainedAces =
        [
            .. audit.SourceAces.Where(a =>
                !suppressedIds.Contains(a.ObjectId)
                && !audit.SuppressedQueryIds.Contains(a.ObjectId)),
        ];

        List<DatabaseCompactor.SourceRawRow> retainedQueries = FilterQueries(
            audit.QueriesDef!, audit.QueriesRows, suppressedIds, audit.SuppressedQueryIds);

        List<DatabaseCompactor.SourceRawRow> retainedRels = FilterRelationships(
            audit.RelationshipsDef!, audit.RelationshipsRows, suppressedNames, d, entries, ref suppressedCount);

        List<DatabaseCompactor.SourceRawRow> retainedComplexCols = FilterComplexColumns(
            audit.ComplexColsDef, audit.ComplexColsRows, suppressedIds);

        ushort requestedCp = audit.CodePage == 0 ? NewDatabaseRequest.WesternCodePage : audit.CodePage;
        if (!NewDatabaseRequest.TryResolveCompactTargetCodePage(audit.SortOrder, requestedCp, out ushort targetCp))
        {
            targetCp = NewDatabaseRequest.WesternCodePage;
        }

        bool isAccdb = audit.Format == FileFormat.Ace2007;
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
            retainedTables);

        if (!buildResult.Succeeded || buildResult.Image is null)
        {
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
    /// Read a source file through <see cref="IPositionedFile"/> verifying initial and final <see cref="FileIdentity"/>,
    /// incarnation, and extent before and after reading (T-PLAT-50). Any access, sharing, permission, replacement,
    /// or short-read transport failure returns <see cref="RepairStatus.AccessOrTransportFailure"/> with
    /// <c>DestinationImage == null</c> and zero corruption diagnoses.
    /// </summary>
    public static ConservativeRepairResult SalvageFile(
        IPositionedFile sourceFile,
        RepairPolicy? policy = null,
        FormatDescriptor? descriptor = null)
    {
        ArgumentNullException.ThrowIfNull(sourceFile);
        policy ??= RepairPolicy.Default;
        policy.Validate();

        long knownLength = 0;
        try
        {
            FileIdentity initialIdentity = sourceFile.Identity;
            ulong initialIncarnation = sourceFile.Incarnation;
            ulong initialExtent = sourceFile.GetExtent();
            if (initialExtent > int.MaxValue)
            {
                return TransportFailure(0, AccessFailureKind.IoFailure, $"Source extent {initialExtent} bytes exceeds maximum single-buffer read size.");
            }
            knownLength = (long)initialExtent;

            byte[] buffer = new byte[knownLength];
            ulong offset = 0;
            while (offset < initialExtent)
            {
                int toRead = (int)Math.Min(ReadChunkBytes, initialExtent - offset);
                TransferReceipt receipt = sourceFile.ReadAt(offset, buffer.AsMemory((int)offset, toRead));

                if (receipt.FileIncarnation != initialIncarnation)
                {
                    return TransportFailure(knownLength, AccessFailureKind.ExternalReplacement,
                        $"File incarnation changed mid-read from {initialIncarnation} to {receipt.FileIncarnation}.");
                }

                switch (receipt.Status)
                {
                    case TransferStatus.Complete:
                        if (receipt.ProvenPrefixBytes < (ulong)toRead)
                        {
                            return TransportFailure(knownLength, AccessFailureKind.InterruptedRead,
                                $"Interrupted short read at offset 0x{offset:X}: proven {receipt.ProvenPrefixBytes} of {toRead} bytes.");
                        }
                        break;

                    case TransferStatus.Cancelled:
                        return TransportFailure(knownLength, AccessFailureKind.InterruptedRead,
                            $"Read cancelled at offset 0x{offset:X}.");

                    case TransferStatus.EndOfFile:
                    {
                        ulong currentExtent = sourceFile.GetExtent();
                        FileIdentity currentIdentity = sourceFile.Identity;
                        if (currentExtent != initialExtent || !Equals(currentIdentity, initialIdentity))
                        {
                            return TransportFailure(knownLength, AccessFailureKind.ExternalReplacement,
                                $"Source replaced or truncated mid-read (extent {initialExtent} -> {currentExtent}).");
                        }
                        return TransportFailure(knownLength, AccessFailureKind.InterruptedRead,
                            $"Unexpected EndOfFile at offset 0x{offset:X} before declared extent {initialExtent} (proven {receipt.ProvenPrefixBytes} bytes).");
                    }

                    case TransferStatus.Failed:
                    default:
                        AccessFailureKind mapped = MapNativeError(receipt.NativeError);
                        return TransportFailure(knownLength, mapped,
                            $"Positioned read failed at offset 0x{offset:X} (status={receipt.Status}, nativeError={receipt.NativeError?.ToString() ?? "none"}).");
                }

                offset += (ulong)toRead;
            }

            FileIdentity afterIdentity = sourceFile.Identity;
            ulong afterIncarnation = sourceFile.Incarnation;
            ulong afterExtent = sourceFile.GetExtent();
            if (!Equals(afterIdentity, initialIdentity) || afterIncarnation != initialIncarnation || afterExtent != initialExtent)
            {
                return TransportFailure(knownLength, AccessFailureKind.ExternalReplacement,
                    $"Source identity or extent changed during read (extent {initialExtent} -> {afterExtent}, incarnation {initialIncarnation} -> {afterIncarnation}).");
            }

            return Salvage(buffer, policy, descriptor);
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
        byte[] keyBuf = new byte[Math.Max(8192, phys.Columns.Count * 4096)];

        foreach ((DatabaseCompactor.SourceRawRow row, _) in rows)
        {
            bool allNull = true;
            bool anyNull = false;
            int pos = 0;
            foreach (IndexColumn ic in phys.Columns)
            {
                if (!colByPhys.TryGetValue(ic.PhysicalNumber, out ColumnDescriptor? col) || keyBuf.Length - pos < 520)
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
                if (!DatabaseCompactor.TryEncodeIndexField(col, f, ic.Ascending, sortOrder, keyBuf.AsSpan(pos), out int w, out _, isCompositeIndex: phys.Columns.Count > 1))
                {
                    return false;
                }
                pos += w;
            }
            if (ignoreNulls && allNull) continue;
            if (seenKeys is not null && !anyNull)
            {
                int finalLen = IndexKeys.FinishComposite(keyBuf, pos);
                string hexKey = Convert.ToHexString(keyBuf.AsSpan(0, finalLen));
                if (!seenKeys.Add(hexKey))
                {
                    uniqueViolation = true;
                    return false;
                }
            }
        }
        return true;
    }

    private static List<DatabaseCompactor.SourceRawRow> FilterQueries(
        TableDefinition queriesDef,
        List<DatabaseCompactor.SourceRawRow> queriesRows,
        HashSet<int> suppressedIds,
        HashSet<int> suppressedQueryIds)
    {
        ColumnDescriptor? colObj = queriesDef.Columns.SingleOrDefault(c => c.Name == "ObjectId");
        if (colObj is null) return queriesRows;
        var filtered = new List<DatabaseCompactor.SourceRawRow>(queriesRows.Count);
        foreach (DatabaseCompactor.SourceRawRow r in queriesRows)
        {
            int objId = DatabaseCompactor.ReadInt32(r, colObj);
            if (suppressedIds.Contains(objId) || suppressedQueryIds.Contains(objId)) continue;
            filtered.Add(r);
        }
        return filtered;
    }

    private static List<DatabaseCompactor.SourceRawRow> FilterRelationships(
        TableDefinition relsDef,
        List<DatabaseCompactor.SourceRawRow> relsRows,
        HashSet<string> suppressedNames,
        FormatDescriptor d,
        List<SalvageEntry> entries,
        ref int suppressedCount)
    {
        if (suppressedNames.Count == 0) return relsRows;
        ColumnDescriptor? colObj = relsDef.Columns.SingleOrDefault(c => c.Name == "szObject");
        ColumnDescriptor? colRef = relsDef.Columns.SingleOrDefault(c => c.Name == "szReferencedObject");
        ColumnDescriptor? colName = relsDef.Columns.SingleOrDefault(c => c.Name == "szRelationship");
        if (colObj is null || colRef is null) return relsRows;

        var filtered = new List<DatabaseCompactor.SourceRawRow>(relsRows.Count);
        foreach (DatabaseCompactor.SourceRawRow r in relsRows)
        {
            string obj = DatabaseCompactor.ReadText(r, colObj) ?? "";
            string refObj = DatabaseCompactor.ReadText(r, colRef) ?? "";
            if (suppressedNames.Contains(obj) || suppressedNames.Contains(refObj))
            {
                string relName = colName is not null ? (DatabaseCompactor.ReadText(r, colName) ?? "<unnamed>") : "<unnamed>";
                suppressedCount++;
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
                continue;
            }
            filtered.Add(r);
        }
        return filtered;
    }

    private static List<DatabaseCompactor.SourceRawRow> FilterComplexColumns(
        TableDefinition? ccDef,
        List<DatabaseCompactor.SourceRawRow> ccRows,
        HashSet<int> suppressedIds)
    {
        if (ccDef is null || ccRows.Count == 0 || suppressedIds.Count == 0) return ccRows;
        ColumnDescriptor? colConc = ccDef.Columns.SingleOrDefault(c => c.Name == "ConceptualTableID");
        ColumnDescriptor? colFlat = ccDef.Columns.SingleOrDefault(c => c.Name == "FlatTableID");
        var filtered = new List<DatabaseCompactor.SourceRawRow>(ccRows.Count);
        foreach (DatabaseCompactor.SourceRawRow r in ccRows)
        {
            int cId = colConc is not null ? DatabaseCompactor.ReadInt32(r, colConc) : 0;
            int fId = colFlat is not null ? DatabaseCompactor.ReadInt32(r, colFlat) : 0;
            if (suppressedIds.Contains(cId) || suppressedIds.Contains(fId)) continue;
            filtered.Add(r);
        }
        return filtered;
    }
}
