using System.Buffers;
using System.Buffers.Binary;
using System.Collections;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;

namespace CalcDb.Catalog;

/// <summary>Phase of rollback restoration where a secondary I/O fault occurred (<c>W-L1</c> / <c>R-ENC-1 ENC-FAIL</c> / <c>II-08</c>).</summary>
public enum PasswordRestorePhase
{
    None = 0,
    PartialPageWrite = 1,
    ReadBack = 2,
    WriteBack = 3,
    Flush = 4,
}

/// <summary>Per-page accounting for an attempted ACCDB <c>NewPassword</c> rollback restoration (<c>W-L1</c> / <c>R-ENC-1 ENC-FAIL</c>).</summary>
public sealed record PasswordPageRestoreEntry(
    ulong PageNumber,
    bool Restored,
    PasswordRestorePhase FailurePhase = PasswordRestorePhase.None,
    TransferStatus? TransferStatus = null,
    ulong? ProvenPrefixBytes = null,
    int? NativeError = null,
    string? Detail = null);

/// <summary>
/// Structured restoration receipt retained whenever an ACCDB <c>NewPassword</c> forward rewrite aborts and attempts
/// to restore rewritten pages back to the prior cipher (<c>W-L1</c> / <c>R-ENC-1 ENC-FAIL</c> / <c>II-08</c>).
/// </summary>
public sealed record PasswordRestoreReceipt(
    string TriggerFailure,
    ulong LastForwardWrittenPage,
    ulong? PartialForwardPage,
    IReadOnlyList<PasswordPageRestoreEntry> Pages,
    bool FlushAttempted,
    bool FlushSucceeded,
    int? FlushNativeError,
    string? FlushOperation,
    bool Unresolved,
    string? UnresolvedDetail)
{
    public bool Clean => !Unresolved;
}

/// <summary>Result of <see cref="DatabasePasswordService.ChangePassword"/> (<c>Database.NewPassword</c>, <c>R-ENC-1 ENC-PASSWORD</c>, <c>ENC-FAIL</c>).</summary>
public sealed record NewPasswordOutcome(
    int? ErrorNumber,
    string? ErrorDescription,
    string? NotModelledTag = null,
    string? NotModelledDetail = null,
    AcceptOutcome Accepted = default,
    PasswordRestoreReceipt? RestorationReceipt = null,
    bool RecoveryUnresolved = false)
{
    public bool Succeeded =>
        ErrorNumber is null
        && NotModelledTag is null
        && !RecoveryUnresolved
        && Accepted.Accepted
        && Accepted.Error is null
        && Accepted.Open == MutationOpen.None;
}

/// <summary>
/// Implements <c>Database.NewPassword(oldPassword, newPassword)</c> for Jet 4 MDB (masked header password at
/// <c>[0x42..0x6A)</c> + <c>MSysObjects.Owner</c>/<c>MSysACEs.SID</c> re-masking) and ACE 12/14 ACCDB
/// (Agile XML descriptor at <c>0x299</c>, <c>03 01</c> format flag, and AES-256-CBC/SHA-512 page re-encryption)
/// (<c>R-ENC-1 ENC-PASSWORD</c>, <c>ENC-LIFE</c>; <c>a68320f3ea.a1</c>).
/// </summary>
public static class DatabasePasswordService
{
    /// <summary>Maximum chunk size (<c>4 MiB = 1,024</c> pages) for streaming ACCDB re-key I/O (A-04 §6.4, <c>P10</c>, <c>T-LARGE-10</c>).</summary>
    public const int StreamingRekeyChunkPages = 1024;

    public static NewPasswordOutcome ChangePassword(
        PageCache cache,
        TransactionCoordinator workspace,
        CatalogSnapshot catalog,
        ulong pageCount,
        FormatDescriptor d,
        bool readOnly,
        bool exclusiveSession,
        string oldPassword,
        string newPassword,
        EncryptedDatabaseFile? encryptedFile = null,
        AgileEncryptionMaterial? accdbMaterial = null,
        Func<IReadOnlyCollection<ulong>, string?>? ensureWritable = null,
        bool preserveModernVersion = false)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(d);

        // Order matches R-ENC-1 ENC-PASSWORD (a68320f3ea.a1 calls 22, 26; enc-newpassword-shared-and-readonly-protected-first):
        // read-only (3027) -> shared (3621) -> password/length/semicolon validation (3031).
        if (readOnly)
        {
            return new NewPasswordOutcome(3027, "Cannot update. Database or object is read-only.");
        }
        if (!exclusiveSession)
        {
            return new NewPasswordOutcome(3621, "Cannot change password on a shared open database.");
        }
        if (workspace.Depth > 0)
        {
            return new NewPasswordOutcome(null, null, "NotModelled.NewPasswordInTransaction", "Database.NewPassword inside BeginTrans is not recorded");
        }
        if (!DatabaseProtection.IsValidNewPassword(newPassword))
        {
            return new NewPasswordOutcome(3031, "Not a valid password.");
        }
        if (cache.IsOrdinaryAdmissionClosed)
        {
            return new NewPasswordOutcome(
                null,
                null,
                Accepted: new AcceptOutcome(
                    false,
                    null,
                    MutationOpen.Publication,
                    "ordinary admission is closed; the session is quarantined after an unresolved recovery failure"));
        }

        byte[] currentPage0;
        using (PinLeaseResult pin0 = new PageSource(cache, workspace).PinLease(0))
        {
            if (!pin0.Succeeded)
            {
                return new NewPasswordOutcome(null, null, "NotModelled.NewPassword", "page 0 could not be pinned");
            }
            currentPage0 = pin0.Bytes.ToArray();
        }

        if (DatabaseProtection.Inspect(currentPage0, d) is not { } info)
        {
            return new NewPasswordOutcome(null, null, "NotModelled.NewPassword", "unrecognized database header");
        }
        if (info.Kind == DatabaseProtectionKind.UnsupportedProvider)
        {
            return new NewPasswordOutcome(null, null, "NotModelled.UnsupportedCryptoProvider", info.FailureDetail ?? "unsupported encryption provider");
        }

        // Old password must match exact current protection (empty for unprotected / dbEncrypt-without-pwd).
        bool oldMatches = info.Kind switch
        {
            DatabaseProtectionKind.None => string.IsNullOrEmpty(oldPassword),
            DatabaseProtectionKind.Jet4Encrypted when string.IsNullOrEmpty(info.Jet4Password) => string.IsNullOrEmpty(oldPassword),
            DatabaseProtectionKind.Jet4PasswordOnly or DatabaseProtectionKind.Jet4Encrypted =>
                string.Equals(oldPassword, info.Jet4Password, StringComparison.Ordinal),
            DatabaseProtectionKind.AccdbAgileEncrypted =>
                !string.IsNullOrEmpty(oldPassword)
                && DatabaseProtection.TryAuthenticate(currentPage0, oldPassword, out _, out _, out _, d),
            _ => false,
        };
        if (!oldMatches)
        {
            return new NewPasswordOutcome(3031, "Not a valid password.");
        }

        if (!info.Profile.IsAce)
        {
            return ChangeJet4Password(cache, workspace, catalog, pageCount, d, currentPage0, info, newPassword);
        }

        return ChangeAccdbPassword(cache, workspace, catalog, pageCount, d, currentPage0, info, newPassword, encryptedFile, accdbMaterial, ensureWritable, preserveModernVersion);
    }

    private static NewPasswordOutcome ChangeJet4Password(
        PageCache cache,
        TransactionCoordinator workspace,
        CatalogSnapshot catalog,
        ulong pageCount,
        FormatDescriptor d,
        byte[] currentPage0,
        DatabaseProtectionInfo info,
        string newPassword)
    {
        if (workspace.PreFlightNonDeferredSchemaChange(cache) is { } preFail)
        {
            return new NewPasswordOutcome(null, null, Accepted: new AcceptOutcome(false, null, MutationOpen.Publication, preFail));
        }

        byte[] oldDecoded = HeaderMask.Decode(currentPage0, d);
        Span<byte> oldSidKeystream = stackalloc byte[2];
        DatabaseHeaderEncoder.DeriveSidKeystream(oldDecoded, oldSidKeystream);

        byte[] newPage0 = currentPage0.ToArray();
        Span<byte> newSidKeystream = stackalloc byte[2];
        DatabaseProtection.ApplyJet4HeaderProtection(
            newPage0,
            newPassword,
            info.EncodingKey ?? ReadOnlySpan<byte>.Empty,
            d,
            newSidKeystream);

        byte xor0 = (byte)(oldSidKeystream[0] ^ newSidKeystream[0]);
        byte xor1 = (byte)(oldSidKeystream[1] ^ newSidKeystream[1]);

        var edits = new List<PageEdit>
        {
            new(0, new BytePatch(d.Header.MaskStart, newPage0[d.Header.MaskStart..(d.Header.MaskStart + d.Header.MaskLength)]), PageRole.NativeState),
        };
        var footprint = new List<LockResource>
        {
            new(0, LockPurpose.TableDef),
        };

        var source = new PageSource(cache, workspace);
        if (!TryCollectSidPatches(source, catalog, catalog.ObjectTable, "Owner", pageCount, d, xor0, xor1, edits, footprint, out string? objTag, out string? objFail))
        {
            return new NewPasswordOutcome(null, null, objTag ?? "NotModelled.NewPassword", objFail);
        }
        if (catalog.TablesContainer is { } tablesContainer
            && catalog.ByName(tablesContainer, "MSysACEs").Single is { } acesEntry
            && TableDefSegmentView.Open((uint)acesEntry.Id, p =>
            {
                using PinLeaseResult pin = source.PinLease(p);
                return pin.Succeeded ? pin.Bytes.ToArray() : null;
            }, d, 64, out _) is { } acesView
            && TableDefDecoder.Decode(acesView, (uint)acesEntry.Id, d, out _) is { } acesTable)
        {
            if (!TryCollectSidPatches(source, catalog, acesTable, "SID", pageCount, d, xor0, xor1, edits, footprint, out string? aceTag, out string? aceFail))
            {
                return new NewPasswordOutcome(null, null, aceTag ?? "NotModelled.NewPassword", aceFail);
            }
        }
        else
        {
            return new NewPasswordOutcome(null, null, "NotModelled.NewPassword", "MSysACEs table could not be opened for SID validation/re-masking");
        }

        using MutationSemantics objectSemantics = MutationSemantics.Compile(
            "MSysObjects",
            catalog.ObjectTable,
            null,
            NoPasswordMutationRules.Instance,
            d.IndexDescriptor);
        AcceptOutcome accepted = workspace.AcceptSchemaChange(
            cache,
            objectSemantics,
            p =>
            {
                foreach (PageEdit edit in edits)
                {
                    EditResult edited = p.Edit(edit.Page, edit.Delta);
                    if (!edited.Succeeded)
                    {
                        return new CompiledChange(null, $"Database.NewPassword (Jet 4 MDB) failed on page {edit.Page}: {edited.Failure} {edited.Detail}");
                    }
                }
                return new CompiledChange(
                    new PhysicalChange(
                        cache,
                        edits,
                        footprint),
                    NotWritten: null);
            });
        return new NewPasswordOutcome(null, null, Accepted: accepted);
    }

    private static bool TryCollectSidPatches(
        PageSource source,
        CatalogSnapshot catalog,
        TableDefinition table,
        string columnName,
        ulong pageCount,
        FormatDescriptor d,
        byte xor0,
        byte xor1,
        List<PageEdit> edits,
        List<LockResource> footprint,
        out string? notModelledTag,
        out string? failure)
    {
        notModelledTag = null;
        failure = null;
        ColumnDescriptor? col = table.Columns.FirstOrDefault(c => string.Equals(c.Name, columnName, StringComparison.Ordinal));
        if (col is null)
        {
            failure = $"{table.FirstPage} missing column '{columnName}'";
            return false;
        }
        var seenPages = new HashSet<ulong>();
        var scanFailures = new List<TraversalFailure>();
        foreach (RowView row in RowResolver.Scan(source, d, table, pageCount, scanFailures))
        {
            using (row)
            {
                if (row.Data != row.Root)
                {
                    failure = $"overflow catalog row {row.Root} is not recorded for NewPassword";
                    return false;
                }
                ReadOnlySpan<byte> body = row.Body;
                if (!RowEnvelope.TryOpen(body, d, out RowEnvelope env, out string? envFail))
                {
                    failure = envFail;
                    return false;
                }
                int knownFixedEnd = table.KnownFixedEnd(env.ColumnCount, d);
                FieldRead fr = env.ReadField(col, knownFixedEnd);
                if (fr.Outcome == FieldOutcome.Malformed)
                {
                    failure = fr.Failure;
                    return false;
                }
                if (fr.Outcome != FieldOutcome.Bytes)
                {
                    continue;
                }
                int sidLen = fr.End - fr.Start;
                if (sidLen == 0)
                {
                    continue;
                }
                if (sidLen != 2)
                {
                    notModelledTag = "NotModelled.NewPasswordCustomSid";
                    failure = $"custom {sidLen}-byte {columnName} SID on row {row.Root} is not recorded for NewPassword";
                    return false;
                }
                if ((xor0 | xor1) == 0)
                {
                    continue;
                }
                using PinLeaseResult pagePin = source.PinLease(row.Data.Page);
                if (!pagePin.Succeeded || DataPages.CheckedSlot(pagePin.Bytes, row.Data.Row, d, out failure) is not { } slot)
                {
                    failure ??= $"could not pin page {row.Data.Page}";
                    return false;
                }
                int byteOffset = slot.Start + fr.Start;
                byte[] patched =
                [
                    (byte)(pagePin.Bytes[byteOffset] ^ xor0),
                    (byte)(pagePin.Bytes[byteOffset + 1] ^ xor1),
                ];
                edits.Add(new PageEdit(row.Data.Page, new BytePatch(byteOffset, patched), PageRole.Catalog));
                if (seenPages.Add(row.Data.Page))
                {
                    footprint.Add(new LockResource(row.Data.Page, LockPurpose.DataPage));
                }
            }
        }
        if (scanFailures.Count > 0)
        {
            failure = scanFailures[0].Predicate;
            return false;
        }
        return true;
    }

    private static NewPasswordOutcome ChangeAccdbPassword(
        PageCache cache,
        TransactionCoordinator workspace,
        CatalogSnapshot catalog,
        ulong pageCount,
        FormatDescriptor d,
        byte[] currentPage0,
        DatabaseProtectionInfo info,
        string newPassword,
        EncryptedDatabaseFile? encryptedFile,
        AgileEncryptionMaterial? accdbMaterial,
        Func<IReadOnlyCollection<ulong>, string?>? ensureWritable,
        bool preserveModernVersion)
    {
        if (encryptedFile is null)
        {
            return new NewPasswordOutcome(
                null,
                null,
                "NotModelled.AccdbPasswordWithoutEncryptedFile",
                "ACCDB NewPassword requires an EncryptedDatabaseFile backing so pages 1..N are re-encrypted/decrypted on disk");
        }

        if (workspace.PreFlightNonDeferredSchemaChange(cache) is { } preFail)
        {
            return new NewPasswordOutcome(null, null, Accepted: new AcceptOutcome(false, null, MutationOpen.Publication, preFail));
        }

        if (ensureWritable is not null)
        {
            if (ensureWritable(new PageRangeCollection(pageCount)) is { } writeFail)
            {
                return new NewPasswordOutcome(3043, $"Disk or network error. ({writeFail})");
            }
        }

        var source = new PageSource(cache, workspace);

        byte[] oldDecoded = HeaderMask.Decode(currentPage0, d);
        Span<byte> oldSidKeystream = stackalloc byte[2];
        DatabaseHeaderEncoder.DeriveSidKeystream(oldDecoded, oldSidKeystream);

        byte[] newPage0 = currentPage0.ToArray();
        IFormatPageCipher oldCipher = encryptedFile.ActiveCipher;
        // A-04 §§2.3, 6.4 (N2, P10, T-LARGE-10): preserve Page 0 0x80 seal unconditionally, and preserve Ace2016/Ace2019
        // base versions (0x05/0x06) via UpgradePreservingSeal on sealed LargeActive files or when explicitly requested.
        bool keepModernVersion = preserveModernVersion || info.Profile.IsLargeFileSealed;
        IFormatPageCipher newCipher = DatabaseProtection.ApplyAccdbAgileHeaderProtection(
            newPage0, newPassword, d, accdbMaterial, preserveModernVersion: keepModernVersion);

        byte[] newDecoded = HeaderMask.Decode(newPage0, d);
        Span<byte> newSidKeystream = stackalloc byte[2];
        DatabaseHeaderEncoder.DeriveSidKeystream(newDecoded, newSidKeystream);
        byte xor0 = (byte)(oldSidKeystream[0] ^ newSidKeystream[0]);
        byte xor1 = (byte)(oldSidKeystream[1] ^ newSidKeystream[1]);

        const int HeaderUpdateStart = 0x0014;
        var edits = new List<PageEdit>
        {
            new(0, new BytePatch(HeaderUpdateStart, newPage0[HeaderUpdateStart..DatabaseHeaderEncoder.TrailingTableOffset]), PageRole.NativeState),
        };
        var footprint = new List<LockResource>
        {
            new(0, LockPurpose.TableDef),
        };

        // Re-mask MSysObjects.Owner and MSysACEs.SID under the new Agile header's SID keystream before modifying disk
        // pages (evidence/r-enc-link/create-enc-accdb-newpwd 9137038646.a1;
        // evidence/r-q64-ready-gate/database-newpassword-and-encryption-accdb-mdb a68320f3ea.a1 pga2/pga5/pg256b).
        if (!TryCollectSidPatches(source, catalog, catalog.ObjectTable, "Owner", pageCount, d, xor0, xor1, edits, footprint, out string? objTag, out string? objFail))
        {
            return new NewPasswordOutcome(null, null, objTag ?? "NotModelled.NewPassword", objFail);
        }
        if (catalog.TablesContainer is { } tablesContainer
            && catalog.ByName(tablesContainer, "MSysACEs").Single is { } acesEntry
            && TableDefSegmentView.Open((uint)acesEntry.Id, p =>
            {
                using PinLeaseResult pin = source.PinLease(p);
                return pin.Succeeded ? pin.Bytes.ToArray() : null;
            }, d, 64, out _) is { } acesView
            && TableDefDecoder.Decode(acesView, (uint)acesEntry.Id, d, out _) is { } acesTable)
        {
            if (!TryCollectSidPatches(source, catalog, acesTable, "SID", pageCount, d, xor0, xor1, edits, footprint, out string? aceTag, out string? aceFail))
            {
                return new NewPasswordOutcome(null, null, aceTag ?? "NotModelled.NewPassword", aceFail);
            }
        }
        else
        {
            return new NewPasswordOutcome(null, null, "NotModelled.NewPassword", "MSysACEs table could not be opened for SID validation/re-masking");
        }

        // Streaming sequential re-key over encryptedFile.InnerFile (A-04 §6.4, P10, T-LARGE-10):
        // - For large files (> 4 MiB / > 1,024 pages), stream in 4 MiB (1,024-page) chunks directly over InnerFile
        //   bypassing PageCache double-pinning (zero 192 GiB thrash, zero 64 GiB buffer copy).
        // - For small files (<= 1,024 pages), stream 1 page per WriteAt directly over InnerFile (preserving exact
        //   per-page fault-injection and PasswordRestoreReceipt semantics for R-ENC-1 ENC-FAIL).
        int pageSize = d.PageSize;
        int chunkPages = pageCount > StreamingRekeyChunkPages ? StreamingRekeyChunkPages : 1;
        int chunkBufBytes = checked(chunkPages * pageSize);
        byte[] rawChunkBuf = ArrayPool<byte>.Shared.Rent(chunkBufBytes);
        byte[] plainChunkBuf = ArrayPool<byte>.Shared.Rent(chunkBufBytes);
        byte[] encodedChunkBuf = ArrayPool<byte>.Shared.Rent(chunkBufBytes);
        ulong lastWrittenPage = 0;
        try
        {
            for (ulong chunkStart = 1; chunkStart < pageCount;)
            {
                int pagesInChunk = (int)Math.Min((ulong)chunkPages, pageCount - chunkStart);
                int bytesInChunk = pagesInChunk * pageSize;
                ulong chunkOffset = chunkStart * (ulong)pageSize;

                TransferReceipt readReceipt = encryptedFile.InnerFile.ReadAt(chunkOffset, rawChunkBuf.AsMemory(0, bytesInChunk));
                if (readReceipt.Status != TransferStatus.Complete || readReceipt.ProvenPrefixBytes < (ulong)bytesInChunk)
                {
                    ulong failedPg = chunkStart + (readReceipt.ProvenPrefixBytes / (ulong)pageSize);
                    string trigger = $"could not read page {failedPg} during ACCDB NewPassword ({readReceipt.Status}, proven={readReceipt.ProvenPrefixBytes}/{bytesInChunk}, err={readReceipt.NativeError})";
                    if (lastWrittenPage == 0)
                    {
                        return new NewPasswordOutcome(null, null, "NotModelled.NewPassword", trigger);
                    }
                    PasswordRestoreReceipt restore = RestoreDiskPages(
                        trigger,
                        encryptedFile.InnerFile,
                        pageSize,
                        lastWrittenPage,
                        partialPage: null,
                        partialPlain: default,
                        newCipher,
                        oldCipher);
                    return restore.Unresolved
                        ? UnresolvedRecoveryOutcome(cache, restore)
                        : new NewPasswordOutcome(3043, $"Disk or network error. ({trigger})", RestorationReceipt: restore);
                }

                for (int i = 0; i < pagesInChunk; i++)
                {
                    ulong pg = chunkStart + (ulong)i;
                    int off = i * pageSize;
                    ReadOnlySpan<byte> rawPage = rawChunkBuf.AsSpan(off, pageSize);
                    Span<byte> plainPage = plainChunkBuf.AsSpan(off, pageSize);
                    Span<byte> encodedPage = encodedChunkBuf.AsSpan(off, pageSize);

                    if (oldCipher.Transforms(pg))
                    {
                        oldCipher.Decode(pg, rawPage, plainPage);
                    }
                    else
                    {
                        rawPage.CopyTo(plainPage);
                    }

                    if (newCipher.Transforms(pg))
                    {
                        newCipher.Encode(pg, plainPage, encodedPage);
                    }
                    else
                    {
                        plainPage.CopyTo(encodedPage);
                    }
                }

                TransferReceipt receipt = encryptedFile.InnerFile.WriteAt(chunkOffset, encodedChunkBuf.AsMemory(0, bytesInChunk));
                if (receipt.Status != TransferStatus.Complete || receipt.ProvenPrefixBytes != (ulong)bytesInChunk)
                {
                    ulong completedPagesInChunk = receipt.ProvenPrefixBytes / (ulong)pageSize;
                    ulong partialOffsetInPage = receipt.ProvenPrefixBytes % (ulong)pageSize;
                    ulong finalCompleted = completedPagesInChunk > 0 ? chunkStart + completedPagesInChunk - 1 : lastWrittenPage;
                    ulong failingPg = chunkStart + completedPagesInChunk;
                    ulong chunkEndExclusive = chunkStart + (ulong)pagesInChunk;
                    string trigger = $"writing re-keyed page {failingPg} failed: {receipt.Status} (proven={receipt.ProvenPrefixBytes}/{bytesInChunk}, err={receipt.NativeError})";

                    // Gate 4 Finding #1: compute EVERY page in [failingPg .. maxAffectedEnd) that may have been
                    // touched by a multi-page chunk WriteAt (partial page, PossibleEffect span, or Cancelled) and
                    // restore all of them directly from plainChunkBuf under oldCipher so no trailing chunk page
                    // is left encrypted under newCipher without triggering Unresolved/quarantine.
                    ulong? affectedFirst = null;
                    ulong affectedCount = 0;
                    if (failingPg < chunkEndExclusive)
                    {
                        ulong maxAffectedEnd = failingPg;
                        if (partialOffsetInPage > 0)
                        {
                            maxAffectedEnd = Math.Max(maxAffectedEnd, failingPg + 1);
                        }
                        if (receipt.PossibleEffect is { } pe && pe.End > chunkOffset)
                        {
                            ulong peEndPage = (pe.End + (ulong)pageSize - 1UL) / (ulong)pageSize;
                            maxAffectedEnd = Math.Max(maxAffectedEnd, Math.Min(chunkEndExclusive, peEndPage));
                        }
                        if (receipt.Status == TransferStatus.Cancelled)
                        {
                            maxAffectedEnd = chunkEndExclusive;
                        }
                        if (maxAffectedEnd > failingPg)
                        {
                            affectedFirst = failingPg;
                            affectedCount = maxAffectedEnd - failingPg;
                        }
                    }

                    ReadOnlySpan<byte> affectedPlainSpan = affectedFirst is { } af
                        ? plainChunkBuf.AsSpan((int)(af - chunkStart) * pageSize, (int)affectedCount * pageSize)
                        : default;
                    PasswordRestoreReceipt restore = RestoreDiskPages(
                        trigger,
                        encryptedFile.InnerFile,
                        pageSize,
                        finalCompleted,
                        affectedFirst,
                        affectedPlainSpan,
                        newCipher,
                        oldCipher);
                    return restore.Unresolved
                        ? UnresolvedRecoveryOutcome(cache, restore)
                        : new NewPasswordOutcome(3043, $"Disk or network error. ({trigger})", RestorationReceipt: restore);
                }
                lastWrittenPage = chunkStart + (ulong)pagesInChunk - 1;
                chunkStart += (ulong)pagesInChunk;
            }

            FileOperationResult flushPages = encryptedFile.InnerFile.Flush();
            if (!flushPages.Succeeded)
            {
                string trigger = $"flushing re-keyed pages failed: {flushPages.Operation} err={flushPages.NativeError}";
                PasswordRestoreReceipt restore = RestoreDiskPages(
                    trigger,
                    encryptedFile.InnerFile,
                    pageSize,
                    lastWrittenPage,
                    partialPage: null,
                    partialPlain: default,
                    newCipher,
                    oldCipher);
                return restore.Unresolved
                    ? UnresolvedRecoveryOutcome(cache, restore)
                    : new NewPasswordOutcome(3043, $"Disk or network error. ({trigger})", RestorationReceipt: restore);
            }

            encryptedFile.SwapCipher(newCipher);

            using MutationSemantics objectSemantics = MutationSemantics.Compile(
                "MSysObjects",
                catalog.ObjectTable,
                null,
                NoPasswordMutationRules.Instance,
                d.IndexDescriptor);
            ResolutionReceipt? priorReceipt = workspace.LastResolutionReceipt;
            AcceptOutcome accepted = workspace.AcceptSchemaChange(
                cache,
                objectSemantics,
                p =>
                {
                    foreach (PageEdit edit in edits)
                    {
                        EditResult edited = p.Edit(edit.Page, edit.Delta);
                        if (!edited.Succeeded)
                        {
                            return new CompiledChange(null, $"Database.NewPassword (ACCDB Agile) failed on page {edit.Page}: {edited.Failure} {edited.Detail}");
                        }
                    }
                    return new CompiledChange(
                        new PhysicalChange(
                            cache,
                            edits,
                            footprint),
                        NotWritten: null);
                });
            if (!accepted.Accepted || accepted.Error is not null || accepted.Open != MutationOpen.None)
            {
                // BUG-CRB-098: Never revert SwapCipher or re-encrypt pages 1..N back to oldCipher if newPage0
                // already landed on disk (NeedsResolution after page-0 write/flush fault or post-publish
                // return error where newPage0 is committed on disk and in PageCache).
                // Compare receipt identity against priorReceipt so a committed receipt from an earlier
                // unrelated operation on this workspace never suppresses pre-publish rollback.
                ResolutionReceipt? currentReceipt = workspace.LastResolutionReceipt;
                bool thisAttemptCommitted = currentReceipt is not null
                    && !ReferenceEquals(currentReceipt, priorReceipt)
                    && currentReceipt.LogicalScopeOutcome == ResolutionLogicalOutcome.Committed;
                bool canSafelyRevertToOldCipher = false;
                TransferReceipt? page0VerifyRead = null;
                if (!workspace.UnresolvedAttempts.ContainsKey(cache)
                    && !thisAttemptCommitted)
                {
                    byte[] diskPage0 = ArrayPool<byte>.Shared.Rent(pageSize);
                    try
                    {
                        TransferReceipt read0 = encryptedFile.InnerFile.ReadAt(0, diskPage0.AsMemory(0, pageSize));
                        page0VerifyRead = read0;
                        canSafelyRevertToOldCipher = read0.Status == TransferStatus.Complete
                            && read0.ProvenPrefixBytes == (ulong)pageSize
                            && diskPage0.AsSpan(0, pageSize).SequenceEqual(currentPage0);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(diskPage0, clearArray: true);
                    }
                }
                if (canSafelyRevertToOldCipher)
                {
                    if (accepted.Accepted)
                    {
                        workspace.DiscardUnpublishedDepth0Participant(cache);
                    }
                    encryptedFile.SwapCipher(oldCipher);
                    string trigger = $"page-0 schema change failed ({accepted.Open}: {accepted.Detail ?? accepted.Error?.Describe()})";
                    PasswordRestoreReceipt restore = RestoreDiskPages(
                        trigger,
                        encryptedFile.InnerFile,
                        pageSize,
                        lastWrittenPage,
                        partialPage: null,
                        partialPlain: default,
                        newCipher,
                        oldCipher);
                    if (restore.Unresolved)
                    {
                        return UnresolvedRecoveryOutcome(cache, restore);
                    }
                    return new NewPasswordOutcome(null, null, Accepted: accepted, RestorationReceipt: restore);
                }
                if (page0VerifyRead is { } verifyRead)
                {
                    string trigger = $"page-0 schema change failed ({accepted.Open}: {accepted.Detail ?? accepted.Error?.Describe()})";
                    bool readFailed = verifyRead.Status != TransferStatus.Complete || verifyRead.ProvenPrefixBytes != (ulong)pageSize;
                    string p0Detail = readFailed
                        ? $"reading page 0 to verify rollback safety failed ({verifyRead.Status}, proven={verifyRead.ProvenPrefixBytes}/{pageSize}, err={verifyRead.NativeError})"
                        : "disk page 0 diverged from pre-operation bytes without a committed resolution receipt; cannot safely revert pages 1..N";
                    var p0Entry = new PasswordPageRestoreEntry(
                        0,
                        Restored: false,
                        FailurePhase: PasswordRestorePhase.ReadBack,
                        TransferStatus: verifyRead.Status,
                        ProvenPrefixBytes: verifyRead.ProvenPrefixBytes,
                        NativeError: verifyRead.NativeError,
                        Detail: p0Detail);
                    var uncertainReceipt = new PasswordRestoreReceipt(
                        TriggerFailure: trigger,
                        LastForwardWrittenPage: lastWrittenPage,
                        PartialForwardPage: null,
                        Pages: [p0Entry],
                        FlushAttempted: false,
                        FlushSucceeded: false,
                        FlushNativeError: null,
                        FlushOperation: null,
                        Unresolved: true,
                        UnresolvedDetail: $"ACCDB NewPassword rollback is unresolved after {trigger}: {p0Detail}");
                    return UnresolvedRecoveryOutcome(cache, uncertainReceipt);
                }
                return new NewPasswordOutcome(null, null, Accepted: accepted);
            }
            return new NewPasswordOutcome(null, null, Accepted: accepted);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rawChunkBuf, clearArray: true);
            ArrayPool<byte>.Shared.Return(plainChunkBuf, clearArray: true);
            ArrayPool<byte>.Shared.Return(encodedChunkBuf, clearArray: true);
        }
    }

    private static NewPasswordOutcome UnresolvedRecoveryOutcome(PageCache cache, PasswordRestoreReceipt receipt)
    {
        // BUG-REKEY-RESTORE (W-L1 / R-ENC-1 ENC-FAIL / II-08): quarantine the cache against further ordinary
        // mutation whenever rollback restoration hits a secondary read/write/flush fault.
        cache.CloseOrdinaryAdmission();
        return new NewPasswordOutcome(
            ErrorNumber: null,
            ErrorDescription: null,
            Accepted: new AcceptOutcome(
                Accepted: false,
                Error: null,
                Open: MutationOpen.Publication,
                Detail: receipt.UnresolvedDetail ?? $"ACCDB NewPassword rollback restoration is unresolved after {receipt.TriggerFailure}"),
            RestorationReceipt: receipt,
            RecoveryUnresolved: true);
    }

    private static PasswordPageRestoreEntry RestoreSinglePlainPage(
        IPositionedFile innerFile,
        ulong pageNumber,
        int pageSize,
        ReadOnlySpan<byte> plain,
        IFormatPageCipher oldCipher)
    {
        byte[] buf = ArrayPool<byte>.Shared.Rent(pageSize);
        try
        {
            Span<byte> dst = buf.AsSpan(0, pageSize);
            if (oldCipher.Transforms(pageNumber))
            {
                oldCipher.Encode(pageNumber, plain, dst);
            }
            else
            {
                plain.CopyTo(dst);
            }
            TransferReceipt write = innerFile.WriteAt(pageNumber * (ulong)pageSize, buf.AsMemory(0, pageSize));
            if (write.Status == TransferStatus.Complete && write.ProvenPrefixBytes == (ulong)pageSize)
            {
                return new PasswordPageRestoreEntry(pageNumber, Restored: true);
            }
            return new PasswordPageRestoreEntry(
                pageNumber,
                Restored: false,
                FailurePhase: PasswordRestorePhase.PartialPageWrite,
                TransferStatus: write.Status,
                ProvenPrefixBytes: write.ProvenPrefixBytes,
                NativeError: write.NativeError,
                Detail: $"restoring partially written page {pageNumber} failed ({write.Status}, proven={write.ProvenPrefixBytes}/{pageSize}, err={write.NativeError})");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf, clearArray: true);
        }
    }

    private static PasswordRestoreReceipt RestoreDiskPages(
        string triggerFailure,
        IPositionedFile innerFile,
        int pageSize,
        ulong lastWrittenPage,
        ulong? partialPage,
        ReadOnlySpan<byte> partialPlain,
        IFormatPageCipher writtenCipher,
        IFormatPageCipher restoreCipher)
    {
        var entries = new List<PasswordPageRestoreEntry>();
        var failureNotes = new List<string>();

        if (partialPage is { } partialPg && partialPlain.Length >= pageSize)
        {
            int affectedPages = partialPlain.Length / pageSize;
            for (int i = 0; i < affectedPages; i++)
            {
                PasswordPageRestoreEntry partialEntry = RestoreSinglePlainPage(
                    innerFile,
                    partialPg + (ulong)i,
                    pageSize,
                    partialPlain.Slice(i * pageSize, pageSize),
                    restoreCipher);
                entries.Add(partialEntry);
                if (!partialEntry.Restored && partialEntry.Detail is not null)
                {
                    failureNotes.Add(partialEntry.Detail);
                }
            }
        }

        if (lastWrittenPage > 0)
        {
            byte[] diskBuf = ArrayPool<byte>.Shared.Rent(pageSize);
            byte[] plainBuf = ArrayPool<byte>.Shared.Rent(pageSize);
            try
            {
                for (ulong rp = 1; rp <= lastWrittenPage; rp++)
                {
                    ulong offset = rp * (ulong)pageSize;
                    TransferReceipt read = innerFile.ReadAt(offset, diskBuf.AsMemory(0, pageSize));
                    if (read.Status != TransferStatus.Complete || read.ProvenPrefixBytes != (ulong)pageSize)
                    {
                        string detail = $"reading page {rp} during rollback failed ({read.Status}, proven={read.ProvenPrefixBytes}/{pageSize}, err={read.NativeError})";
                        entries.Add(new PasswordPageRestoreEntry(
                            rp,
                            Restored: false,
                            FailurePhase: PasswordRestorePhase.ReadBack,
                            TransferStatus: read.Status,
                            ProvenPrefixBytes: read.ProvenPrefixBytes,
                            NativeError: read.NativeError,
                            Detail: detail));
                        failureNotes.Add(detail);
                        continue;
                    }

                    // Never alias decoded and stored spans (AccdbAgilePageCipher forbids in-place transforms;
                    // Gate 4 Finding 1: rolling back encrypted -> unencrypted has !writtenCipher.Transforms && restoreCipher.Transforms).
                    ReadOnlyMemory<byte> toWrite;
                    if (writtenCipher.Transforms(rp))
                    {
                        writtenCipher.Decode(rp, diskBuf.AsSpan(0, pageSize), plainBuf.AsSpan(0, pageSize));
                        if (restoreCipher.Transforms(rp))
                        {
                            restoreCipher.Encode(rp, plainBuf.AsSpan(0, pageSize), diskBuf.AsSpan(0, pageSize));
                            toWrite = diskBuf.AsMemory(0, pageSize);
                        }
                        else
                        {
                            toWrite = plainBuf.AsMemory(0, pageSize);
                        }
                    }
                    else if (restoreCipher.Transforms(rp))
                    {
                        restoreCipher.Encode(rp, diskBuf.AsSpan(0, pageSize), plainBuf.AsSpan(0, pageSize));
                        toWrite = plainBuf.AsMemory(0, pageSize);
                    }
                    else
                    {
                        toWrite = diskBuf.AsMemory(0, pageSize);
                    }

                    TransferReceipt write = innerFile.WriteAt(offset, toWrite);
                    if (write.Status != TransferStatus.Complete || write.ProvenPrefixBytes != (ulong)pageSize)
                    {
                        string detail = $"writing restored page {rp} failed ({write.Status}, proven={write.ProvenPrefixBytes}/{pageSize}, err={write.NativeError})";
                        entries.Add(new PasswordPageRestoreEntry(
                            rp,
                            Restored: false,
                            FailurePhase: PasswordRestorePhase.WriteBack,
                            TransferStatus: write.Status,
                            ProvenPrefixBytes: write.ProvenPrefixBytes,
                            NativeError: write.NativeError,
                            Detail: detail));
                        failureNotes.Add(detail);
                        continue;
                    }

                    entries.Add(new PasswordPageRestoreEntry(rp, Restored: true));
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(diskBuf, clearArray: true);
                ArrayPool<byte>.Shared.Return(plainBuf, clearArray: true);
            }
        }

        bool flushAttempted = entries.Count > 0;
        bool flushSucceeded = true;
        int? flushNativeError = null;
        string? flushOperation = null;
        if (flushAttempted)
        {
            FileOperationResult flush = innerFile.Flush();
            flushSucceeded = flush.Succeeded;
            flushNativeError = flush.NativeError;
            flushOperation = flush.Operation;
            if (!flushSucceeded)
            {
                failureNotes.Add($"flushing restored pages failed ({flush.Operation}, err={flush.NativeError})");
            }
        }

        bool unresolved = failureNotes.Count > 0;
        string? unresolvedDetail = unresolved
            ? $"ACCDB NewPassword rollback restoration is unresolved after {triggerFailure}: {string.Join("; ", failureNotes)}"
            : null;

        return new PasswordRestoreReceipt(
            TriggerFailure: triggerFailure,
            LastForwardWrittenPage: lastWrittenPage,
            PartialForwardPage: partialPage,
            Pages: entries,
            FlushAttempted: flushAttempted,
            FlushSucceeded: flushSucceeded,
            FlushNativeError: flushNativeError,
            FlushOperation: flushOperation,
            Unresolved: unresolved,
            UnresolvedDetail: unresolvedDetail);
    }

    private sealed class PageRangeCollection(ulong count) : IReadOnlyCollection<ulong>
    {
        public int Count => count > int.MaxValue ? int.MaxValue : (int)count;

        public IEnumerator<ulong> GetEnumerator()
        {
            for (ulong i = 0; i < count; i++)
            {
                yield return i;
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class NoPasswordMutationRules : IMutationRuleBinder
    {
        public static readonly NoPasswordMutationRules Instance = new();

        public IFieldDefault? BindDefault(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted)
        {
            notAdmitted = null;
            return null;
        }

        public IMutationRule? BindFieldRule(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted)
        {
            notAdmitted = null;
            return null;
        }

        public IMutationRule? BindTableRule(TableDefinition table, string text, out string? notAdmitted)
        {
            notAdmitted = null;
            return null;
        }
    }
}
