using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Browser;
using CalcDb.Storage;
using CalcDb.Storage.Browser;

namespace CalcDb.Catalog.Browser;

/// <summary>Options for opening a read-only database over <see cref="BrowserReadCacheSession"/>.</summary>
public sealed record BrowserDatabaseOpenOptions
{
    /// <summary>Format description used to inspect page 0, catalog, TableDefs, and rows (defaults to <see cref="FormatDescriptor.Jet4Family"/>).</summary>
    public FormatDescriptor Descriptor { get; init; } = FormatDescriptor.Jet4Family;

    /// <summary>Optional explicit <c>W-02/portable-domain</c> binding; defaults to <see cref="BrowserReaderDomainOptions.ForSession"/>.</summary>
    public BrowserReaderDomainOptions? DomainOptions { get; init; }

    /// <summary>
    /// Whether <see cref="CatalogBootstrap.Open"/> eagerly reads every <c>MSysObjects.LvProp</c> blob on open.
    /// Defaults to <c>false</c> to minimize cold page reads (<c>T-PLAT-04</c>); <see cref="BrowserCatalogSession.TryReadPropertyBlob(CatalogEntry, out PropertyBlob?, out BrowserReaderFailure?)"/>
    /// still loads any object's <c>LvProp</c> lazily on demand.
    /// </summary>
    public bool ReadCatalogProperties { get; init; }

    /// <summary>Linear-memory <see cref="BrowserLinearMemoryCategory.QueryState"/> reservation held by <see cref="BrowserCatalogSession"/> while open (T-PLAT-16).</summary>
    public long CatalogReservationBytes { get; init; } = 4096;

    /// <summary>Whether disposing this reader also disposes the underlying <see cref="BrowserReadCacheSession"/>.</summary>
    public bool OwnsCacheSession { get; init; }
}

/// <summary>Outcome of opening a read-only <see cref="BrowserDatabaseReader"/>.</summary>
public sealed record BrowserDatabaseOpenResult(
    bool Succeeded,
    BrowserDatabaseReader? Reader,
    BrowserReaderFailure? Failure);

/// <summary>
/// Read-only browser database reader composing <see cref="BrowserCatalogSession"/> (<c>W-04/row-catalog-algorithms</c>)
/// and <see cref="BrowserCursorSession"/> (<c>W-04/cursor-algorithms</c>) over <see cref="BrowserReadCacheSession"/>
/// (<c>W-03/browser-read-cache</c>) and <c>W-02/portable-domain</c> (<c>II-16 §24</c> row <c>W-04/browser-reader-cursor</c>,
/// <c>II-14</c>, <c>II-04</c>, <c>II-06</c>, <c>II-07</c>).
/// Reads only page 0 and <c>MSysObjects</c> pages on open (<c>T-PLAT-04</c>), never loads the entire file upfront,
/// and never depends on Windows or COM APIs.
/// </summary>
public sealed class BrowserDatabaseReader : IDisposable
{
    private readonly bool _ownsCacheSession;
    private int _closed;

    private BrowserDatabaseReader(
        BrowserReadCacheSession cacheSession,
        BrowserReaderDomainOptions domainOptions,
        BrowserCatalogSession catalog,
        BrowserCursorSession cursors,
        bool ownsCacheSession)
    {
        CacheSession = cacheSession;
        DomainOptions = domainOptions;
        Catalog = catalog;
        Cursors = cursors;
        _ownsCacheSession = ownsCacheSession;
    }

    public BrowserReadCacheSession CacheSession { get; }

    public BrowserReaderDomainOptions DomainOptions { get; }

    public BrowserCatalogSession Catalog { get; }

    public BrowserCursorSession Cursors { get; }

    public FileProfile Profile => Catalog.Profile;

    public FormatDescriptor Descriptor => Catalog.Descriptor;

    public DatabaseHeader Header => Catalog.Header;

    public ulong PageCount => Catalog.PageCount;

    public BrowserStorageCrossingCounters Crossings => CacheSession.Crossings;

    public BrowserVerificationOrigin VerificationOrigin => CacheSession.VerificationOrigin;

    /// <summary>Honest runtime provenance marker: false for constructed-model and controlled-backend runs (R-WASM-1).</summary>
    public bool IsObservedBrowserRuntime => CacheSession.IsObservedBrowserRuntime;

    public bool IsClosed => Volatile.Read(ref _closed) != 0 || Catalog.IsClosed || Cursors.IsClosed;

    public bool IsFaulted => Cursors.IsFaulted;

    public SupervisorFailureRecord? BrokerLossFailure => Cursors.BrokerLossFailure;

    /// <summary>Deterministically fault this reader, its open cursors, and catalog reservation on broker loss (<c>WASM-BROKER-LOSS</c>).</summary>
    public void FaultFromBrokerLoss(SupervisorFailureRecord failureRecord)
    {
        ArgumentNullException.ThrowIfNull(failureRecord);
        Interlocked.Exchange(ref _closed, 1);
        Cursors.FaultFromBrokerLoss(failureRecord);
        Catalog.Dispose();
    }

    /// <summary>
    /// Open a read-only Access database (Jet 4 MDB or ACE ACCDB) over <paramref name="cacheSession"/>:
    /// validates <c>W-02/portable-domain</c>, extent bounds (<c>T-PLAT-15</c>), page-0 profile &amp; header mask
    /// (<c>T-FMT-01</c>, separate decoded buffer), and bootstraps <c>MSysObjects</c> via <see cref="CatalogBootstrap.Open"/>
    /// without reading user table pages (<c>T-PLAT-04</c>).
    /// </summary>
    public static BrowserDatabaseOpenResult TryOpen(
        BrowserReadCacheSession cacheSession,
        BrowserDatabaseOpenOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(cacheSession);
        options ??= new BrowserDatabaseOpenOptions();
        FormatDescriptor descriptor = options.Descriptor ?? FormatDescriptor.Jet4Family;

        if (options.CatalogReservationBytes < 0)
        {
            return Fail(new BrowserReaderFailure(
                BrowserReaderFailureKind.DomainValidationFailed,
                "BrowserOpen.InvalidCatalogReservation",
                "CatalogReservationBytes cannot be negative."));
        }

        // 1. Verify live browser storage session state and no live JS view held across broker wait.
        if (BrowserReaderFailureClassifier.CheckSessionActive(cacheSession, localClosed: false) is { } activeFailure)
        {
            return Fail(activeFailure);
        }

        if (cacheSession.Cache.PageSize != descriptor.PageSize)
        {
            return Fail(new BrowserReaderFailure(
                BrowserReaderFailureKind.FormatMalformed,
                "BrowserOpen.PageSizeMismatch",
                $"BrowserReadCacheSession page size ({cacheSession.Cache.PageSize}) does not match FormatDescriptor.PageSize ({descriptor.PageSize})."));
        }

        // 2. Validate W-02/portable-domain (TargetDeclarations.Wasm32Ilp32, ExecutionProfile, StorageProfile, ActiveBinding).
        BrowserReaderDomainOptions domainOptions = options.DomainOptions ?? BrowserReaderDomainOptions.ForSession(cacheSession);
        BrowserReaderDomainValidationResult domainCheck = BrowserReaderDomainValidator.Validate(cacheSession, domainOptions);
        if (!domainCheck.IsValid)
        {
            return Fail(domainCheck.Failure!);
        }

        // 3. Query file extent and validate 64-bit bounds (rejects < pageSize and >= 4 GiB / > MaximumFileExtent; T-PLAT-15).
        ulong fileExtent;
        try
        {
            fileExtent = cacheSession.File.GetExtent();
        }
        catch (BrowserCohortAbandonedException)
        {
            throw;
        }
        catch (IOException ex)
        {
            BrowserReaderFailureKind kind = cacheSession.File.Session.IsRevoked
                ? BrowserReaderFailureKind.SessionRevoked
                : (cacheSession.File.Session.IsClosed || cacheSession.File.Session.IsClosing
                    ? BrowserReaderFailureKind.SessionClosed
                    : BrowserReaderFailureKind.FormatMalformed);
            return Fail(new BrowserReaderFailure(kind, "BrowserOpen.GetExtentFailed", ex.Message));
        }

        if (fileExtent < (ulong)descriptor.PageSize)
        {
            return Fail(new BrowserReaderFailure(
                BrowserReaderFailureKind.HeaderRefused,
                "BrowserHeader.TooShort",
                $"File extent ({fileExtent} bytes) is shorter than one {descriptor.PageSize}-byte database page (T-FMT-01).",
                ProfileRefusal: ProfileRefusal.TooShort));
        }

        BrowserRangeValidation extentValidation = BrowserReceiptTranslator.ValidateRange(0, fileExtent, domainOptions.MaximumFileExtent);
        if (!extentValidation.IsValid)
        {
            return Fail(new BrowserReaderFailure(
                BrowserReaderFailureKind.OffsetOutOfRange,
                extentValidation.RefusalReason ?? "BrowserRange.ExceedsFormatExtentLimit",
                extentValidation.Detail));
        }

        ulong pageCount = fileExtent / (ulong)descriptor.PageSize;

        // 4. Pin ONLY page 0 and validate profile + masked header in a separate owned buffer (II-03 §1.2, T-FMT-01, T-PLAT-04).
        FileProfile profile;
        DatabaseHeader header;
        long failedBeforeHeader = cacheSession.Crossings.FailedCalls;
        PinResult page0Pin = cacheSession.Pin(0);
        if (!page0Pin.Succeeded || page0Pin.Pin is null)
        {
            return Fail(BrowserReaderFailureClassifier.FromStorageFailureIfNew(
                cacheSession,
                failedBeforeHeader,
                BrowserReaderFailureKind.FormatMalformed,
                "BrowserOpen.Page0PinFailed",
                page0Pin.Detail ?? $"Failed to pin header page 0 ({page0Pin.Failure})."));
        }

        using (page0Pin.Pin)
        {
            ProfileRefusal profileRefusal = ProfileSelector.Select(page0Pin.Pin.Bytes, out FileProfile? selected, descriptor);
            if (profileRefusal != ProfileRefusal.None || selected is null)
            {
                return Fail(new BrowserReaderFailure(
                    BrowserReaderFailureKind.HeaderRefused,
                    $"BrowserHeader.{profileRefusal}",
                    $"Page 0 header refused by ProfileSelector: {profileRefusal} (T-FMT-01).",
                    ProfileRefusal: profileRefusal));
            }
            profile = selected;

            BrowserMemoryReservation? headerCodecWorkspace = null;
            if (cacheSession.MemoryBudget is { } budget)
            {
                BrowserMemoryReservationResult codecRes = budget.TryReserveLinear(
                    BrowserLinearMemoryCategory.CodecWorkspace,
                    descriptor.PageSize,
                    "BrowserOpen.HeaderMaskDecode");
                if (!codecRes.Admitted)
                {
                    return Fail(new BrowserReaderFailure(
                        BrowserReaderFailureKind.MemoryBudgetExhausted,
                        codecRes.RefusalReason ?? "BrowserMemory.LinearBudgetExhausted",
                        codecRes.Detail));
                }
                headerCodecWorkspace = codecRes.Reservation;
            }

            try
            {
                if (!DatabaseHeader.TryDecode(page0Pin.Pin.Bytes, descriptor, out DatabaseHeader? decodedHeader, out string? headerFailure) ||
                    decodedHeader is null)
                {
                    return Fail(new BrowserReaderFailure(
                        BrowserReaderFailureKind.HeaderRefused,
                        "BrowserHeader.DecodeFailed",
                        headerFailure ?? "Failed to decode page-0 database header."));
                }
                header = decodedHeader;
            }
            finally
            {
                headerCodecWorkspace?.Dispose();
            }
        }

        // 5. Reserve catalog QueryState budget before bootstrapping MSysObjects (released on failure or reader Close/Dispose; T-PLAT-16).
        BrowserMemoryReservation? catalogReservation = null;
        if (cacheSession.MemoryBudget is { } catBudget && options.CatalogReservationBytes > 0)
        {
            BrowserMemoryReservationResult catRes = catBudget.TryReserveLinear(
                BrowserLinearMemoryCategory.QueryState,
                options.CatalogReservationBytes,
                $"BrowserCatalogSession({cacheSession.File.Session.Binding.CanonicalEntryKey})");
            if (!catRes.Admitted)
            {
                return Fail(new BrowserReaderFailure(
                    BrowserReaderFailureKind.MemoryBudgetExhausted,
                    catRes.RefusalReason ?? "BrowserMemory.LinearBudgetExhausted",
                    catRes.Detail));
            }
            catalogReservation = catRes.Reservation;
        }

        try
        {
            // 6. Bootstrap MSysObjects through shared CatalogBootstrap.Open (only touches page 2 + MSysObjects pages; T-PLAT-04).
            long failedBeforeCatalog = cacheSession.Crossings.FailedCalls;
            CatalogSnapshot? snapshot = CatalogBootstrap.Open(
                cacheSession.Cache,
                descriptor,
                pageCount,
                out CatalogFailure? catalogFailure,
                readProperties: options.ReadCatalogProperties);
            if (snapshot is null)
            {
                catalogReservation?.Dispose();
                if (catalogFailure?.Kind == CatalogFailureKind.NotPlaintext &&
                    cacheSession.Crossings.FailedCalls == failedBeforeCatalog)
                {
                    return Fail(new BrowserReaderFailure(
                        BrowserReaderFailureKind.NotPlaintext,
                        "BrowserCatalog.NotPlaintext",
                        catalogFailure.Detail));
                }

                return Fail(BrowserReaderFailureClassifier.FromStorageFailureIfNew(
                    cacheSession,
                    failedBeforeCatalog,
                    BrowserReaderFailureKind.CatalogMalformed,
                    "BrowserCatalog.BootstrapFailed",
                    catalogFailure?.ToString() ?? "CatalogBootstrap.Open failed."));
            }

            // 7. Create BrowserCursorSession bound to the validated domain and observed pageCount.
            BrowserCursorSessionCreateResult cursorSessionResult = BrowserCursorSession.TryCreate(
                cacheSession,
                descriptor,
                pageCount,
                domainOptions);
            if (!cursorSessionResult.Succeeded || cursorSessionResult.Session is null)
            {
                catalogReservation?.Dispose();
                return Fail(cursorSessionResult.Failure!);
            }

            BrowserCatalogSession catalogSession = new(
                cacheSession,
                domainOptions,
                profile,
                header,
                snapshot,
                pageCount,
                catalogReservation);

            BrowserDatabaseReader reader = new(
                cacheSession,
                domainOptions,
                catalogSession,
                cursorSessionResult.Session,
                options.OwnsCacheSession);
            return new BrowserDatabaseOpenResult(true, reader, null);
        }
        catch
        {
            catalogReservation?.Dispose();
            throw;
        }
    }

    public bool TryDecodeTableDefinition(
        string tableName,
        out TableDefinition? table,
        out BrowserReaderFailure? failure,
        bool bindCalculatedResults = true,
        bool ignoreCase = false)
    {
        if (CheckActive() is { } closed)
        {
            table = null;
            failure = closed;
            return false;
        }
        return Catalog.TryDecodeTableDefinition(tableName, out table, out failure, bindCalculatedResults, ignoreCase);
    }

    /// <summary>Decode <paramref name="tableName"/> and open a read-only <see cref="BrowserTableCursor"/> over it.</summary>
    public BrowserTableCursorOpenResult TryOpenTableCursor(
        string tableName,
        bool bindCalculatedResults = true,
        bool ignoreCase = false)
    {
        if (CheckActive() is { } closed)
        {
            return new BrowserTableCursorOpenResult(false, null, closed);
        }

        if (!Catalog.TryDecodeTableDefinition(tableName, out TableDefinition? table, out BrowserReaderFailure? defFailure, bindCalculatedResults, ignoreCase) ||
            table is null)
        {
            return new BrowserTableCursorOpenResult(false, null, defFailure);
        }

        return Cursors.TryOpenTableCursor(table, tableIncarnation: table.FirstPage);
    }

    /// <summary>Decode <paramref name="tableName"/> and open a read-only <see cref="BrowserPopulationCursor"/> (Dynaset/Snapshot/ForwardOnly) over it.</summary>
    public BrowserPopulationCursorOpenResult TryOpenPopulationCursor(
        string tableName,
        BrowserPopulationCursorMode mode = BrowserPopulationCursorMode.Dynaset,
        uint? bookmarkBase = KeysetBookmark.FirstBase,
        bool bindCalculatedResults = true,
        bool ignoreCase = false,
        IComparer<string>? databaseOrder = null)
    {
        if (CheckActive() is { } closed)
        {
            return new BrowserPopulationCursorOpenResult(false, null, closed);
        }

        if (!Catalog.TryDecodeTableDefinition(tableName, out TableDefinition? table, out BrowserReaderFailure? defFailure, bindCalculatedResults, ignoreCase) ||
            table is null)
        {
            return new BrowserPopulationCursorOpenResult(false, null, defFailure);
        }

        return Cursors.TryOpenPopulationCursor(table, mode, bookmarkBase, databaseOrder);
    }

    /// <summary>Snapshot page-boundary crossings, warm hits, mailbox copy bytes, queue occupancy, and memory peaks (II-14 §12).</summary>
    public BrowserStorageCrossingSnapshot SnapshotMetrics() => CacheSession.SnapshotMetrics();

    /// <summary>
    /// Controlled database close via <see cref="BrowserCloseCoordinator"/> (II-14 §8, WASM-CLOSE):
    /// drains open cursors (when <paramref name="drainOpenCursors"/> is true), refuses close if ancestor/self-wait or
    /// unclosed reload sources remain, closes cache admission, and releases all catalog/cursor memory reservations.
    /// </summary>
    public BrowserCloseObservation Close(
        bool drainOpenCursors = true,
        string? currentCallbackOwner = null,
        IReadOnlySet<string>? suspendedAncestorOwners = null,
        Func<BrowserPrimitiveResult>? closeBackendHandle = null,
        Action? releaseLease = null,
        bool uiReplyDiscarded = false)
    {
        BrowserCloseObservation obs = Cursors.Close(
            drainOpenCursors: drainOpenCursors,
            currentCallbackOwner: currentCallbackOwner,
            suspendedAncestorOwners: suspendedAncestorOwners,
            closeBackendHandle: closeBackendHandle,
            releaseLease: releaseLease,
            uiReplyDiscarded: uiReplyDiscarded);

        if (obs.Succeeded)
        {
            Interlocked.Exchange(ref _closed, 1);
            Catalog.Dispose();
            if (_ownsCacheSession)
            {
                CacheSession.Dispose();
            }
        }

        return obs;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0)
        {
            Cursors.Dispose();
            Catalog.Dispose();
            if (_ownsCacheSession)
            {
                CacheSession.Dispose();
            }
        }
    }

    private BrowserReaderFailure? CheckActive() =>
        Cursors.CreateBrokerLossFailure() ??
        BrowserReaderFailureClassifier.CheckSessionActive(CacheSession, Volatile.Read(ref _closed) != 0);

    private static BrowserDatabaseOpenResult Fail(BrowserReaderFailure failure) =>
        new(false, null, failure);
}
