using System.Buffers.Binary;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;

namespace CalcDb.Catalog;

/// <summary>Result of <see cref="DatabasePasswordService.ChangePassword"/> (<c>Database.NewPassword</c>, <c>R-ENC-1 ENC-PASSWORD</c>).</summary>
public sealed record NewPasswordOutcome(
    int? ErrorNumber,
    string? ErrorDescription,
    string? NotModelledTag = null,
    string? NotModelledDetail = null,
    AcceptOutcome Accepted = default)
{
    public bool Succeeded => ErrorNumber is null && NotModelledTag is null && Accepted.Accepted && Accepted.Error is null && Accepted.Open == MutationOpen.None;
}

/// <summary>
/// Implements <c>Database.NewPassword(oldPassword, newPassword)</c> for Jet 4 MDB (masked header password at
/// <c>[0x42..0x6A)</c> + <c>MSysObjects.Owner</c>/<c>MSysACEs.SID</c> re-masking) and ACE 12/14 ACCDB
/// (Agile XML descriptor at <c>0x299</c>, <c>03 01</c> format flag, and AES-256-CBC/SHA-512 page re-encryption)
/// (<c>R-ENC-1 ENC-PASSWORD</c>, <c>ENC-LIFE</c>; <c>a68320f3ea.a1</c>).
/// </summary>
public static class DatabasePasswordService
{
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
        Func<IReadOnlyCollection<ulong>, string?>? ensureWritable = null)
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

        byte[] currentPage0;
        using (PagePin? pin0 = new PageSource(cache, workspace).Pin(0).Pin)
        {
            if (pin0 is null)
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

        return ChangeAccdbPassword(cache, workspace, catalog, pageCount, d, currentPage0, newPassword, encryptedFile, accdbMaterial, ensureWritable);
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

        if ((xor0 | xor1) != 0)
        {
            if (!TryCollectSidPatches(cache, catalog, catalog.ObjectTable, "Owner", pageCount, d, xor0, xor1, edits, footprint, out string? objFail))
            {
                return new NewPasswordOutcome(null, null, "NotModelled.NewPassword", objFail);
            }
            if (catalog.TablesContainer is { } tablesContainer
                && catalog.ByName(tablesContainer, "MSysACEs").Single is { } acesEntry
                && TableDefSegmentView.Open((uint)acesEntry.Id, p =>
                {
                    using PagePin? pin = cache.Pin(p).Pin;
                    return pin?.Bytes.ToArray();
                }, d, 64, out _) is { } acesView
                && TableDefDecoder.Decode(acesView, (uint)acesEntry.Id, d, out _) is { } acesTable)
            {
                if (!TryCollectSidPatches(cache, catalog, acesTable, "SID", pageCount, d, xor0, xor1, edits, footprint, out string? aceFail))
                {
                    return new NewPasswordOutcome(null, null, "NotModelled.NewPassword", aceFail);
                }
            }
            else
            {
                return new NewPasswordOutcome(null, null, "NotModelled.NewPassword", "MSysACEs table could not be opened for SID re-masking");
            }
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
        PageCache cache,
        CatalogSnapshot catalog,
        TableDefinition table,
        string columnName,
        ulong pageCount,
        FormatDescriptor d,
        byte xor0,
        byte xor1,
        List<PageEdit> edits,
        List<LockResource> footprint,
        out string? failure)
    {
        failure = null;
        ColumnDescriptor? col = table.Columns.FirstOrDefault(c => string.Equals(c.Name, columnName, StringComparison.Ordinal));
        if (col is null)
        {
            failure = $"{table.FirstPage} missing column '{columnName}'";
            return false;
        }
        var seenPages = new HashSet<ulong>();
        var scanFailures = new List<TraversalFailure>();
        var source = new PageSource(cache);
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
                if (fr.Outcome != FieldOutcome.Bytes || fr.End - fr.Start != 2)
                {
                    continue;
                }
                using PagePin? pagePin = cache.Pin(row.Data.Page).Pin;
                if (pagePin is null || DataPages.CheckedSlot(pagePin.Bytes, row.Data.Row, d, out failure) is not { } slot)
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
        string newPassword,
        EncryptedDatabaseFile? encryptedFile,
        AgileEncryptionMaterial? accdbMaterial,
        Func<IReadOnlyCollection<ulong>, string?>? ensureWritable)
    {
        if (encryptedFile is null)
        {
            return new NewPasswordOutcome(
                null,
                null,
                "NotModelled.AccdbPasswordWithoutEncryptedFile",
                "ACCDB NewPassword requires an EncryptedDatabaseFile backing so pages 1..N are re-encrypted/decrypted on disk");
        }

        if (ensureWritable is not null)
        {
            var allPages = new ulong[pageCount];
            for (ulong pg = 0; pg < pageCount; pg++)
            {
                allPages[pg] = pg;
            }
            if (ensureWritable(allPages) is { } writeFail)
            {
                return new NewPasswordOutcome(null, null, "NotModelled.NewPasswordIo", writeFail);
            }
        }

        byte[] newPage0 = currentPage0.ToArray();
        IFormatPageCipher newCipher = DatabaseProtection.ApplyAccdbAgileHeaderProtection(newPage0, newPassword, d, accdbMaterial);

        // Pin and snapshot plaintext pages 1..pageCount-1 before swapping the disk cipher.
        // Because PageCache holds plaintext frames while EncryptedDatabaseFile transforms disk I/O,
        // held Dynaset cursors remain valid across NewPassword (R-ENC-1 ENC-LIFE, a68320f3ea.a1 calls 66..78).
        var plainPages = new byte[(int)(pageCount - 1)][];
        for (ulong pg = 1; pg < pageCount; pg++)
        {
            using PagePin? pin = cache.Pin(pg).Pin;
            if (pin is null)
            {
                return new NewPasswordOutcome(null, null, "NotModelled.NewPassword", $"could not read page {pg} during ACCDB NewPassword");
            }
            plainPages[pg - 1] = pin.Bytes.ToArray();
        }

        // Write pages 1..pageCount-1 under the new cipher to the underlying file, swap active cipher,
        // then publish page 0 through TransactionCoordinator so PageCache frame 0 + disk page 0 + 0xE00 update together.
        byte[] scratch = new byte[d.PageSize];
        for (ulong pg = 1; pg < pageCount; pg++)
        {
            byte[] plain = plainPages[pg - 1];
            if (newCipher.Transforms(pg))
            {
                newCipher.Encode(pg, plain, scratch);
            }
            else
            {
                plain.CopyTo(scratch);
            }
            TransferReceipt receipt = encryptedFile.InnerFile.WriteAt(pg * (ulong)d.PageSize, scratch);
            if (receipt.Status != TransferStatus.Complete)
            {
                return new NewPasswordOutcome(null, null, "NotModelled.NewPasswordIo", $"writing re-keyed page {pg} failed: {receipt.Status}");
            }
        }
        encryptedFile.SwapCipher(newCipher);

        const int HeaderUpdateStart = 0x0014;
        var headerEdit = new PageEdit(0, new BytePatch(HeaderUpdateStart, newPage0[HeaderUpdateStart..DatabaseHeaderEncoder.TrailingTableOffset]), PageRole.NativeState);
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
                EditResult edited = p.Edit(headerEdit.Page, headerEdit.Delta);
                if (!edited.Succeeded)
                {
                    return new CompiledChange(null, $"Database.NewPassword (ACCDB Agile) failed on page 0: {edited.Failure} {edited.Detail}");
                }
                return new CompiledChange(
                    new PhysicalChange(
                        cache,
                        [headerEdit],
                        [new LockResource(0, LockPurpose.TableDef)]),
                    NotWritten: null);
            });
        return new NewPasswordOutcome(null, null, Accepted: accepted);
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
