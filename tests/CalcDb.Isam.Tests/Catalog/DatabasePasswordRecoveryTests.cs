using System.Security.Cryptography;
using System.Text.Json;
using CalcDb.Catalog;
using CalcDb.Format;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;

namespace CalcDb.Isam.Tests.Catalog;

/// <summary>
/// Deterministic fault-injection tests for <c>BUG-REKEY-RESTORE</c> (<c>W-L1</c> / <c>R-ENC-1 ENC-FAIL</c> / <c>II-08</c>):
/// verifies that ACCDB <c>Database.NewPassword</c> rollback retains per-page restoration receipts, never discards
/// secondary read/write/flush failures, propagates explicit unresolved recovery failure instead of pretending a clean
/// 3043 rollback, and quarantines the session/cache against further ordinary mutations.
/// </summary>
public sealed class DatabasePasswordRecoveryTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    private static string FindRepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir, "CalcDb.slnx")))
            {
                return dir;
            }
            dir = Path.GetDirectoryName(dir);
        }
        throw new InvalidOperationException("Repository root containing CalcDb.slnx not found.");
    }

    private static byte[] ReadR64Handle(string question, string handle)
    {
        string folder = Path.Combine(FindRepoRoot(), "evidence", "r-q64-ready-gate", question);
        string recordPath = Directory.GetFiles(folder, "*.a1.json").Single();
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(recordPath));
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            if (ev.TryGetProperty("op", out JsonElement op) && op.ValueKind == JsonValueKind.String && op.GetString() == "read"
                && ev.TryGetProperty("handle", out JsonElement h) && h.ValueKind == JsonValueKind.String && h.GetString() == handle
                && ev.TryGetProperty("bytes", out JsonElement hex))
            {
                byte[] bytes = Convert.FromHexString(hex.GetString()!);
                Assert.Equal(ev.GetProperty("bytesSha256").GetString(), Convert.ToHexStringLower(SHA256.HashData(bytes)));
                return bytes;
            }
        }
        throw new InvalidOperationException($"Handle '{handle}' not found in {question}");
    }

    private static TableDefinition OpenTableFromCache(PageCache cache, CatalogSnapshot catalog, string name)
    {
        CatalogEntry entry = catalog.LocalTables(D).Single(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));
        TableDefSegmentView view = TableDefSegmentView.Open((uint)entry.Id, p =>
        {
            using PagePin? pin = cache.Pin(p).Pin;
            return pin?.Bytes.ToArray();
        }, D, 64, out string? fail) ?? throw new InvalidOperationException(fail);
        return TableDefDecoder.Decode(view, (uint)entry.Id, D, out string? decFail) ?? throw new InvalidOperationException(decFail);
    }

    private static void AssertDatabaseReadableWithPassword(byte[] diskImage, string password)
    {
        Assert.True(DatabaseProtection.TryAuthenticate(diskImage.AsSpan(0, D.PageSize), password, out _, out IFormatPageCipher cipher, out _, D));
        using var inner = new MemoryDatabaseFile(diskImage, D.PageSize);
        using var enc = new EncryptedDatabaseFile(inner, inner, D.PageSize, cipher);
        var cache = new PageCache(enc, enc.Incarnation, D.PageSize, 128);
        CatalogSnapshot? reopenedCat = CatalogBootstrap.Open(cache, D, inner.PageCount, out CatalogFailure? openFail);
        Assert.NotNull(reopenedCat);
        Assert.Null(openFail);
        TableDefinition tDef = OpenTableFromCache(cache, reopenedCat!, "T");
        using var cursor = TableCursor.Open(cache, D, tDef, inner.PageCount, 1, out _)!;
        Assert.Equal(MoveOutcome.Moved, cursor.MoveFirst());
    }

    private static void AssertSessionQuarantined(PageCache cache, TransactionCoordinator ws, CatalogSnapshot cat, ulong pageCount, EncryptedDatabaseFile enc)
    {
        Assert.True(cache.IsOrdinaryAdmissionClosed);
        PinResult pinRes = cache.Pin(1);
        Assert.Null(pinRes.Pin);
        Assert.Equal(PinFailureKind.SessionClosed, pinRes.Failure);

        NewPasswordOutcome retry = DatabasePasswordService.ChangePassword(
            cache, ws, cat, pageCount, D, readOnly: false, exclusiveSession: true, "pwl", "pw3", enc);
        Assert.False(retry.Succeeded);
        Assert.Null(retry.ErrorNumber);
        Assert.Equal(MutationOpen.Publication, retry.Accepted.Open);
        Assert.Contains("quarantined", retry.Accepted.Detail, StringComparison.OrdinalIgnoreCase);

        using MutationSemantics sem = MutationSemantics.Compile("MSysObjects", cat.ObjectTable, null, NoRules.Instance, D.IndexDescriptor);
        AcceptOutcome schemaAttempt = ws.AcceptSchemaChange(
            cache,
            sem,
            _ => new CompiledChange(null, "unreachable"));
        Assert.False(schemaAttempt.Accepted);
        Assert.Equal(MutationOpen.Publication, schemaAttempt.Open);
    }

    [Fact]
    public void ForwardWriteFailure_WithCleanRestore_Returns3043WithCleanReceiptAndKeepsSessionActive()
    {
        byte[] pga2 = ReadR64Handle("database-newpassword-and-encryption-accdb-mdb", "pga2");
        Assert.True(DatabaseProtection.TryAuthenticate(pga2.AsSpan(0, D.PageSize), "pwl", out _, out IFormatPageCipher oldCipher, out _, D));

        // Fail forward write on page 3 with partial prefix bytes (triggering RestoreSinglePlainPage + RestoreDiskPages 1..2 + Flush).
        using var inner = new MemoryDatabaseFile([.. pga2], D.PageSize);
        var faultFile = new RekeyFaultFile(inner, D.PageSize)
        {
            FailForwardWritePage = 3,
            ForwardWriteProvenPrefixBytes = 512,
        };
        using var enc = new EncryptedDatabaseFile(faultFile, faultFile, D.PageSize, oldCipher);
        using var ws = new TransactionCoordinator(new LockerId(1)) { Publisher = new FileTarget(enc) };
        var cache = new PageCache(enc, enc.Incarnation, D.PageSize, 128);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, inner.PageCount, out _)!;

        NewPasswordOutcome failed = DatabasePasswordService.ChangePassword(
            cache, ws, cat, inner.PageCount, D, readOnly: false, exclusiveSession: true, "pwl", "pw2", enc);

        Assert.False(failed.Succeeded);
        Assert.False(failed.RecoveryUnresolved);
        Assert.Equal(3043, failed.ErrorNumber);
        Assert.NotNull(failed.RestorationReceipt);
        Assert.True(failed.RestorationReceipt!.Clean);
        Assert.False(failed.RestorationReceipt.Unresolved);
        Assert.Equal(2UL, failed.RestorationReceipt.LastForwardWrittenPage);
        Assert.Equal(3UL, failed.RestorationReceipt.PartialForwardPage);
        Assert.True(failed.RestorationReceipt.FlushAttempted);
        Assert.True(failed.RestorationReceipt.FlushSucceeded);
        Assert.Equal(3, failed.RestorationReceipt.Pages.Count);
        Assert.All(failed.RestorationReceipt.Pages, p => Assert.True(p.Restored));
        Assert.False(cache.IsOrdinaryAdmissionClosed);

        AssertDatabaseReadableWithPassword(inner.Snapshot(), "pwl");
    }

    [Fact]
    public void SecondaryFailure_OnRestorationRead_SurfacesUnresolvedReceiptAndQuarantinesSession()
    {
        byte[] pga2 = ReadR64Handle("database-newpassword-and-encryption-accdb-mdb", "pga2");
        Assert.True(DatabaseProtection.TryAuthenticate(pga2.AsSpan(0, D.PageSize), "pwl", out _, out IFormatPageCipher oldCipher, out _, D));

        // Forward write succeeds on pages 1 and 2, fails on page 3; rollback ReadAt then fails on page 2.
        using var inner = new MemoryDatabaseFile([.. pga2], D.PageSize);
        var faultFile = new RekeyFaultFile(inner, D.PageSize)
        {
            FailForwardWritePage = 3,
            FailRollbackReadPage = 2,
            RollbackReadNativeError = 23,
        };
        using var enc = new EncryptedDatabaseFile(faultFile, faultFile, D.PageSize, oldCipher);
        using var ws = new TransactionCoordinator(new LockerId(1)) { Publisher = new FileTarget(enc) };
        var cache = new PageCache(enc, enc.Incarnation, D.PageSize, 128);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, inner.PageCount, out _)!;

        NewPasswordOutcome outcome = DatabasePasswordService.ChangePassword(
            cache, ws, cat, inner.PageCount, D, readOnly: false, exclusiveSession: true, "pwl", "pw2", enc);

        Assert.False(outcome.Succeeded);
        Assert.True(outcome.RecoveryUnresolved);
        Assert.Null(outcome.ErrorNumber);
        Assert.Equal(MutationOpen.Publication, outcome.Accepted.Open);
        Assert.NotNull(outcome.RestorationReceipt);

        PasswordRestoreReceipt receipt = outcome.RestorationReceipt!;
        Assert.True(receipt.Unresolved);
        Assert.False(receipt.Clean);
        Assert.Equal(2UL, receipt.LastForwardWrittenPage);
        Assert.True(receipt.FlushAttempted);
        Assert.True(receipt.FlushSucceeded);
        Assert.Equal(2, receipt.Pages.Count);

        PasswordPageRestoreEntry p1 = Assert.Single(receipt.Pages, p => p.PageNumber == 1);
        Assert.True(p1.Restored);

        PasswordPageRestoreEntry p2 = Assert.Single(receipt.Pages, p => p.PageNumber == 2);
        Assert.False(p2.Restored);
        Assert.Equal(PasswordRestorePhase.ReadBack, p2.FailurePhase);
        Assert.Equal(TransferStatus.Failed, p2.TransferStatus);
        Assert.Equal(23, p2.NativeError);
        Assert.Contains("page 2", receipt.UnresolvedDetail, StringComparison.Ordinal);

        AssertSessionQuarantined(cache, ws, cat, inner.PageCount, enc);
    }

    [Fact]
    public void SecondaryFailure_OnRestorationWrite_SurfacesUnresolvedReceiptAndQuarantinesSession()
    {
        byte[] pga2 = ReadR64Handle("database-newpassword-and-encryption-accdb-mdb", "pga2");
        Assert.True(DatabaseProtection.TryAuthenticate(pga2.AsSpan(0, D.PageSize), "pwl", out _, out IFormatPageCipher oldCipher, out _, D));

        // Case 1: RestoreDiskPages write-back fails on page 1 after forward write fails on page 3.
        using (var inner = new MemoryDatabaseFile([.. pga2], D.PageSize))
        {
            var faultFile = new RekeyFaultFile(inner, D.PageSize)
            {
                FailForwardWritePage = 3,
                FailRollbackWritePage = 1,
                RollbackWriteNativeError = 29,
            };
            using var enc = new EncryptedDatabaseFile(faultFile, faultFile, D.PageSize, oldCipher);
            using var ws = new TransactionCoordinator(new LockerId(1)) { Publisher = new FileTarget(enc) };
            var cache = new PageCache(enc, enc.Incarnation, D.PageSize, 128);
            CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, inner.PageCount, out _)!;

            NewPasswordOutcome outcome = DatabasePasswordService.ChangePassword(
                cache, ws, cat, inner.PageCount, D, readOnly: false, exclusiveSession: true, "pwl", "pw2", enc);

            Assert.False(outcome.Succeeded);
            Assert.True(outcome.RecoveryUnresolved);
            Assert.Null(outcome.ErrorNumber);
            Assert.Equal(MutationOpen.Publication, outcome.Accepted.Open);
            PasswordRestoreReceipt receipt = Assert.IsType<PasswordRestoreReceipt>(outcome.RestorationReceipt);
            Assert.True(receipt.Unresolved);
            Assert.Equal(2, receipt.Pages.Count);

            PasswordPageRestoreEntry p1 = Assert.Single(receipt.Pages, p => p.PageNumber == 1);
            Assert.False(p1.Restored);
            Assert.Equal(PasswordRestorePhase.WriteBack, p1.FailurePhase);
            Assert.Equal(TransferStatus.Failed, p1.TransferStatus);
            Assert.Equal(29, p1.NativeError);

            PasswordPageRestoreEntry p2 = Assert.Single(receipt.Pages, p => p.PageNumber == 2);
            Assert.True(p2.Restored);

            AssertSessionQuarantined(cache, ws, cat, inner.PageCount, enc);
        }

        // Case 2: RestoreSinglePlainPage write fails on partially written page 2 (defect at :538).
        using (var inner = new MemoryDatabaseFile([.. pga2], D.PageSize))
        {
            var faultFile = new RekeyFaultFile(inner, D.PageSize)
            {
                FailForwardWritePage = 2,
                ForwardWriteProvenPrefixBytes = 256,
                FailRollbackWritePage = 2,
                RollbackWriteNativeError = 112,
            };
            using var enc = new EncryptedDatabaseFile(faultFile, faultFile, D.PageSize, oldCipher);
            using var ws = new TransactionCoordinator(new LockerId(1)) { Publisher = new FileTarget(enc) };
            var cache = new PageCache(enc, enc.Incarnation, D.PageSize, 128);
            CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, inner.PageCount, out _)!;

            NewPasswordOutcome outcome = DatabasePasswordService.ChangePassword(
                cache, ws, cat, inner.PageCount, D, readOnly: false, exclusiveSession: true, "pwl", "pw2", enc);

            Assert.False(outcome.Succeeded);
            Assert.True(outcome.RecoveryUnresolved);
            Assert.Null(outcome.ErrorNumber);
            Assert.Equal(MutationOpen.Publication, outcome.Accepted.Open);
            PasswordRestoreReceipt receipt = Assert.IsType<PasswordRestoreReceipt>(outcome.RestorationReceipt);
            Assert.True(receipt.Unresolved);
            Assert.Equal(2UL, receipt.PartialForwardPage);
            Assert.Equal(1UL, receipt.LastForwardWrittenPage);
            Assert.Equal(2, receipt.Pages.Count);

            PasswordPageRestoreEntry p2 = Assert.Single(receipt.Pages, p => p.PageNumber == 2);
            Assert.False(p2.Restored);
            Assert.Equal(PasswordRestorePhase.PartialPageWrite, p2.FailurePhase);
            Assert.Equal(112, p2.NativeError);

            PasswordPageRestoreEntry p1 = Assert.Single(receipt.Pages, p => p.PageNumber == 1);
            Assert.True(p1.Restored);

            AssertSessionQuarantined(cache, ws, cat, inner.PageCount, enc);
        }
    }

    [Fact]
    public void SecondaryFailure_OnRestorationFlush_SurfacesUnresolvedReceiptAndQuarantinesSession()
    {
        byte[] pga2 = ReadR64Handle("database-newpassword-and-encryption-accdb-mdb", "pga2");
        Assert.True(DatabaseProtection.TryAuthenticate(pga2.AsSpan(0, D.PageSize), "pwl", out _, out IFormatPageCipher oldCipher, out _, D));

        // Forward write fails on page 2 after writing page 1; rollback reads/writes page 1 cleanly, then Flush fails.
        using var inner = new MemoryDatabaseFile([.. pga2], D.PageSize);
        var faultFile = new RekeyFaultFile(inner, D.PageSize)
        {
            FailForwardWritePage = 2,
            FailRollbackFlush = true,
            RollbackFlushNativeError = 29,
        };
        using var enc = new EncryptedDatabaseFile(faultFile, faultFile, D.PageSize, oldCipher);
        using var ws = new TransactionCoordinator(new LockerId(1)) { Publisher = new FileTarget(enc) };
        var cache = new PageCache(enc, enc.Incarnation, D.PageSize, 128);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, inner.PageCount, out _)!;

        NewPasswordOutcome outcome = DatabasePasswordService.ChangePassword(
            cache, ws, cat, inner.PageCount, D, readOnly: false, exclusiveSession: true, "pwl", "pw2", enc);

        Assert.False(outcome.Succeeded);
        Assert.True(outcome.RecoveryUnresolved);
        Assert.Null(outcome.ErrorNumber);
        Assert.Equal(MutationOpen.Publication, outcome.Accepted.Open);
        PasswordRestoreReceipt receipt = Assert.IsType<PasswordRestoreReceipt>(outcome.RestorationReceipt);
        Assert.True(receipt.Unresolved);
        Assert.False(receipt.Clean);
        Assert.True(receipt.FlushAttempted);
        Assert.False(receipt.FlushSucceeded);
        Assert.Equal(29, receipt.FlushNativeError);
        Assert.Equal("FlushFileBuffers", receipt.FlushOperation);
        PasswordPageRestoreEntry p1 = Assert.Single(receipt.Pages);
        Assert.Equal(1UL, p1.PageNumber);
        Assert.True(p1.Restored);
        Assert.Contains("flushing restored pages failed", receipt.UnresolvedDetail, StringComparison.Ordinal);

        AssertSessionQuarantined(cache, ws, cat, inner.PageCount, enc);
    }

    [Fact]
    public void SecondaryFailure_OnSinglePartialPage1Flush_StillFlushesAndQuarantinesOnFlushFault()
    {
        byte[] pga2 = ReadR64Handle("database-newpassword-and-encryption-accdb-mdb", "pga2");
        Assert.True(DatabaseProtection.TryAuthenticate(pga2.AsSpan(0, D.PageSize), "pwl", out _, out IFormatPageCipher oldCipher, out _, D));

        // Page 1 fails with partial bytes (lastWrittenPage == 0, partialPage == 1); restoration MUST still flush and check flush status.
        using var inner = new MemoryDatabaseFile([.. pga2], D.PageSize);
        var faultFile = new RekeyFaultFile(inner, D.PageSize)
        {
            FailForwardWritePage = 1,
            ForwardWriteProvenPrefixBytes = 64,
            FailRollbackFlush = true,
            RollbackFlushNativeError = 1117,
        };
        using var enc = new EncryptedDatabaseFile(faultFile, faultFile, D.PageSize, oldCipher);
        using var ws = new TransactionCoordinator(new LockerId(1)) { Publisher = new FileTarget(enc) };
        var cache = new PageCache(enc, enc.Incarnation, D.PageSize, 128);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, inner.PageCount, out _)!;

        NewPasswordOutcome outcome = DatabasePasswordService.ChangePassword(
            cache, ws, cat, inner.PageCount, D, readOnly: false, exclusiveSession: true, "pwl", "pw2", enc);

        Assert.False(outcome.Succeeded);
        Assert.True(outcome.RecoveryUnresolved);
        Assert.Null(outcome.ErrorNumber);
        PasswordRestoreReceipt receipt = Assert.IsType<PasswordRestoreReceipt>(outcome.RestorationReceipt);
        Assert.Equal(0UL, receipt.LastForwardWrittenPage);
        Assert.Equal(1UL, receipt.PartialForwardPage);
        Assert.True(receipt.FlushAttempted);
        Assert.False(receipt.FlushSucceeded);
        Assert.Equal(1117, receipt.FlushNativeError);
        Assert.Single(receipt.Pages);

        AssertSessionQuarantined(cache, ws, cat, inner.PageCount, enc);
    }

    [Fact]
    public void PasswordRemoval_EncryptedToPlaintext_RollbackDoesNotAliasBuffers_AndQuarantinesOnSecondaryFault()
    {
        byte[] pga2 = ReadR64Handle("database-newpassword-and-encryption-accdb-mdb", "pga2");
        Assert.True(DatabaseProtection.TryAuthenticate(pga2.AsSpan(0, D.PageSize), "pwl", out _, out IFormatPageCipher oldCipher, out _, D));

        // 1. Clean rollback when removing password ("pwl" -> ""): writtenCipher=Identity (Transforms==false), restoreCipher=Agile (Transforms==true).
        // Previously threw ArgumentException("A page is never transformed in place.") in RestoreDiskPages (Gate 4 Finding 1).
        using (var inner = new MemoryDatabaseFile([.. pga2], D.PageSize))
        {
            var faultFile = new RekeyFaultFile(inner, D.PageSize)
            {
                FailForwardWritePage = 3,
            };
            using var enc = new EncryptedDatabaseFile(faultFile, faultFile, D.PageSize, oldCipher);
            using var ws = new TransactionCoordinator(new LockerId(1)) { Publisher = new FileTarget(enc) };
            var cache = new PageCache(enc, enc.Incarnation, D.PageSize, 128);
            CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, inner.PageCount, out _)!;

            NewPasswordOutcome failed = DatabasePasswordService.ChangePassword(
                cache, ws, cat, inner.PageCount, D, readOnly: false, exclusiveSession: true, "pwl", "", enc);

            Assert.False(failed.Succeeded);
            Assert.False(failed.RecoveryUnresolved);
            Assert.Equal(3043, failed.ErrorNumber);
            PasswordRestoreReceipt receipt = Assert.IsType<PasswordRestoreReceipt>(failed.RestorationReceipt);
            Assert.True(receipt.Clean);
            Assert.Equal(2, receipt.Pages.Count);
            Assert.All(receipt.Pages, p => Assert.True(p.Restored));
            Assert.False(cache.IsOrdinaryAdmissionClosed);

            AssertDatabaseReadableWithPassword(inner.Snapshot(), "pwl");
        }

        // 2. Secondary write-back failure during password removal ("pwl" -> "") quarantines session with structured receipt.
        using (var inner = new MemoryDatabaseFile([.. pga2], D.PageSize))
        {
            var faultFile = new RekeyFaultFile(inner, D.PageSize)
            {
                FailForwardWritePage = 3,
                FailRollbackWritePage = 2,
                RollbackWriteNativeError = 29,
            };
            using var enc = new EncryptedDatabaseFile(faultFile, faultFile, D.PageSize, oldCipher);
            using var ws = new TransactionCoordinator(new LockerId(1)) { Publisher = new FileTarget(enc) };
            var cache = new PageCache(enc, enc.Incarnation, D.PageSize, 128);
            CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, inner.PageCount, out _)!;

            NewPasswordOutcome outcome = DatabasePasswordService.ChangePassword(
                cache, ws, cat, inner.PageCount, D, readOnly: false, exclusiveSession: true, "pwl", "", enc);

            Assert.False(outcome.Succeeded);
            Assert.True(outcome.RecoveryUnresolved);
            Assert.Null(outcome.ErrorNumber);
            Assert.Equal(MutationOpen.Publication, outcome.Accepted.Open);
            PasswordRestoreReceipt receipt = Assert.IsType<PasswordRestoreReceipt>(outcome.RestorationReceipt);
            Assert.True(receipt.Unresolved);
            PasswordPageRestoreEntry p2 = Assert.Single(receipt.Pages, p => p.PageNumber == 2);
            Assert.False(p2.Restored);
            Assert.Equal(PasswordRestorePhase.WriteBack, p2.FailurePhase);

            AssertSessionQuarantined(cache, ws, cat, inner.PageCount, enc);
        }
    }

    [Fact]
    public void PostAcceptSchemaChangeFailure_Page0VerifyReadFailOrDivergence_QuarantinesSessionWithUnresolvedReceipt()
    {
        byte[] pga2 = ReadR64Handle("database-newpassword-and-encryption-accdb-mdb", "pga2");
        Assert.True(DatabaseProtection.TryAuthenticate(pga2.AsSpan(0, D.PageSize), "pwl", out _, out IFormatPageCipher oldCipher, out _, D));

        // 1. AcceptSchemaChange refuses pre-publish (lock conflict on page 0), then disk page-0 verify ReadAt fails.
        using (var inner = new MemoryDatabaseFile([.. pga2], D.PageSize))
        {
            var faultFile = new RekeyFaultFile(inner, D.PageSize)
            {
                FailPage0ReadAfterForwardFlush = true,
                RollbackReadNativeError = 23,
            };
            using var enc = new EncryptedDatabaseFile(faultFile, faultFile, D.PageSize, oldCipher);
            using var ws = new TransactionCoordinator(new LockerId(1)) { Publisher = new FileTarget(enc) };
            using var wsOther = new TransactionCoordinator(new LockerId(2)) { Publisher = new FileTarget(enc) };
            var cache = new PageCache(enc, enc.Incarnation, D.PageSize, 128);
            CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, inner.PageCount, out _)!;
            Assert.Null(wsOther.Lock(cache, [new LockResource(0, LockPurpose.TableDef)], LockLifetime.Transaction).Conflict);

            NewPasswordOutcome outcome = DatabasePasswordService.ChangePassword(
                cache, ws, cat, inner.PageCount, D, readOnly: false, exclusiveSession: true, "pwl", "pw2", enc);

            Assert.False(outcome.Succeeded);
            Assert.True(outcome.RecoveryUnresolved);
            Assert.Null(outcome.ErrorNumber);
            Assert.Equal(MutationOpen.Publication, outcome.Accepted.Open);
            PasswordRestoreReceipt receipt = Assert.IsType<PasswordRestoreReceipt>(outcome.RestorationReceipt);
            Assert.True(receipt.Unresolved);
            PasswordPageRestoreEntry p0 = Assert.Single(receipt.Pages);
            Assert.Equal(0UL, p0.PageNumber);
            Assert.False(p0.Restored);
            Assert.Equal(PasswordRestorePhase.ReadBack, p0.FailurePhase);
            Assert.Equal(23, p0.NativeError);

            AssertSessionQuarantined(cache, ws, cat, inner.PageCount, enc);
            wsOther.Dispose();
        }

        // 2. AcceptSchemaChange refuses pre-publish, and disk page 0 diverged unexpectedly without committed receipt -> quarantine.
        using (var inner = new MemoryDatabaseFile([.. pga2], D.PageSize))
        {
            var faultFile = new RekeyFaultFile(inner, D.PageSize)
            {
                MutatePage0AfterForwardFlush = true,
            };
            using var enc = new EncryptedDatabaseFile(faultFile, faultFile, D.PageSize, oldCipher);
            using var ws = new TransactionCoordinator(new LockerId(1)) { Publisher = new FileTarget(enc) };
            using var wsOther = new TransactionCoordinator(new LockerId(2)) { Publisher = new FileTarget(enc) };
            var cache = new PageCache(enc, enc.Incarnation, D.PageSize, 128);
            CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, inner.PageCount, out _)!;
            Assert.Null(wsOther.Lock(cache, [new LockResource(0, LockPurpose.TableDef)], LockLifetime.Transaction).Conflict);

            NewPasswordOutcome outcome = DatabasePasswordService.ChangePassword(
                cache, ws, cat, inner.PageCount, D, readOnly: false, exclusiveSession: true, "pwl", "pw2", enc);

            Assert.False(outcome.Succeeded);
            Assert.True(outcome.RecoveryUnresolved);
            Assert.Null(outcome.ErrorNumber);
            Assert.Equal(MutationOpen.Publication, outcome.Accepted.Open);
            PasswordRestoreReceipt receipt = Assert.IsType<PasswordRestoreReceipt>(outcome.RestorationReceipt);
            Assert.True(receipt.Unresolved);
            Assert.Contains("diverged", receipt.UnresolvedDetail, StringComparison.OrdinalIgnoreCase);

            AssertSessionQuarantined(cache, ws, cat, inner.PageCount, enc);
            wsOther.Dispose();
        }
    }

    private sealed class RekeyFaultFile(IPositionedFile inner, int pageSize) : IPositionedFile, IPageSource
    {
        private bool _inRollback;
        private bool _forwardFlushed;

        public ulong? FailForwardWritePage { get; init; }
        public ulong ForwardWriteProvenPrefixBytes { get; init; }
        public ulong? FailRollbackReadPage { get; init; }
        public int RollbackReadNativeError { get; init; } = 23;
        public ulong? FailRollbackWritePage { get; init; }
        public int RollbackWriteNativeError { get; init; } = 29;
        public bool FailRollbackFlush { get; init; }
        public int RollbackFlushNativeError { get; init; } = 29;
        public bool FailPage0ReadAfterForwardFlush { get; init; }
        public bool MutatePage0AfterForwardFlush { get; init; }

        public ulong Incarnation => inner.Incarnation;
        public FileIdentity Identity => inner.Identity;

        public PageLoad Load(ImageId image, Memory<byte> frame, CancellationToken unwanted) =>
            ((IPageSource)inner).Load(image, frame, unwanted);

        public TransferReceipt ReadAt(ulong offset, Memory<byte> buffer, CancellationToken cancellation = default)
        {
            if (_forwardFlushed && offset == 0)
            {
                if (FailPage0ReadAfterForwardFlush)
                {
                    return new TransferReceipt
                    {
                        FileIncarnation = Incarnation,
                        RequestId = 4,
                        RequestGeneration = 1,
                        Attempted = new ByteRange(offset, offset + (ulong)buffer.Length),
                        Status = TransferStatus.Failed,
                        ProvenPrefixBytes = 0,
                        NativeError = RollbackReadNativeError,
                    };
                }
                if (MutatePage0AfterForwardFlush)
                {
                    TransferReceipt actual = inner.ReadAt(offset, buffer, cancellation);
                    if (actual.Status == TransferStatus.Complete && buffer.Length > 0)
                    {
                        buffer.Span[0] ^= 0xFF;
                    }
                    return actual;
                }
            }
            if (_inRollback && FailRollbackReadPage is { } rp && offset == rp * (ulong)pageSize)
            {
                return new TransferReceipt
                {
                    FileIncarnation = Incarnation,
                    RequestId = 2,
                    RequestGeneration = 1,
                    Attempted = new ByteRange(offset, offset + (ulong)buffer.Length),
                    Status = TransferStatus.Failed,
                    ProvenPrefixBytes = 0,
                    NativeError = RollbackReadNativeError,
                };
            }
            return inner.ReadAt(offset, buffer, cancellation);
        }

        public TransferReceipt WriteAt(ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default)
        {
            if (!_inRollback && FailForwardWritePage is { } fp && offset == fp * (ulong)pageSize)
            {
                _inRollback = true;
                if (ForwardWriteProvenPrefixBytes > 0)
                {
                    int prefix = (int)Math.Min(ForwardWriteProvenPrefixBytes, (ulong)buffer.Length);
                    _ = inner.WriteAt(offset, buffer[..prefix], cancellation);
                }
                return new TransferReceipt
                {
                    FileIncarnation = Incarnation,
                    RequestId = 1,
                    RequestGeneration = 1,
                    Attempted = new ByteRange(offset, offset + (ulong)buffer.Length),
                    Status = TransferStatus.Failed,
                    ProvenPrefixBytes = ForwardWriteProvenPrefixBytes,
                    PossibleEffect = ForwardWriteProvenPrefixBytes > 0 ? new ByteRange(offset, offset + (ulong)buffer.Length) : null,
                    NativeError = 29,
                };
            }
            if (_inRollback && FailRollbackWritePage is { } wp && offset == wp * (ulong)pageSize)
            {
                return new TransferReceipt
                {
                    FileIncarnation = Incarnation,
                    RequestId = 3,
                    RequestGeneration = 1,
                    Attempted = new ByteRange(offset, offset + (ulong)buffer.Length),
                    Status = TransferStatus.Failed,
                    ProvenPrefixBytes = 0,
                    NativeError = RollbackWriteNativeError,
                };
            }
            return inner.WriteAt(offset, buffer, cancellation);
        }

        public FileOperationResult Flush()
        {
            if (_inRollback && FailRollbackFlush)
            {
                return new FileOperationResult(false, RollbackFlushNativeError, "FlushFileBuffers");
            }
            if (!_inRollback)
            {
                _forwardFlushed = true;
            }
            return inner.Flush();
        }

        public ulong GetExtent() => inner.GetExtent();
        public FileOperationResult SetExtent(ulong extent) => inner.SetExtent(extent);
        public void Dispose() { }
    }

    private sealed class FileTarget(IPositionedFile file) : IPublicationTarget
    {
        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            failure = null;
            return file;
        }
    }

    private sealed class NoRules : IMutationRuleBinder
    {
        public static readonly NoRules Instance = new();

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
