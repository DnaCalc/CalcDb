using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Browser;
using CalcDb.Storage;
using CalcDb.Storage.Browser;

namespace CalcDb.Catalog.Browser;

/// <summary>
/// Read-only browser catalog session (<c>W-04/browser-reader-cursor</c>, II-16 §24, II-06 §§1–8, II-14 §§4–12):
/// exposes the validated header/profile (<see cref="FileProfile"/>, <see cref="DatabaseHeader"/>) and bootstrapped
/// <see cref="CatalogSnapshot"/> (<c>MSysObjects</c>), plus on-demand <c>TableDef</c>, <c>MR2</c> property blobs,
/// <c>MSysQueries</c>, <c>MSysRelationships</c>, and system-table reads through the exact shared
/// <see cref="CatalogBootstrap"/>, <see cref="SystemTables"/>, <see cref="QueryCatalog"/>,
/// <see cref="RelationshipCatalog"/>, <see cref="PropertyBlob"/>, and <see cref="TableDefDecoder"/> decoders
/// over <see cref="BrowserReadCacheSession"/> — with zero duplicated catalog decoders and no full-file upfront read
/// (<c>T-PLAT-04</c>).
/// </summary>
public sealed class BrowserCatalogSession : IDisposable
{
    private readonly BrowserReadCacheSession _cacheSession;
    private readonly BrowserReaderDomainOptions _domainOptions;
    private readonly BrowserMemoryReservation? _catalogReservation;
    private int _closed;

    internal BrowserCatalogSession(
        BrowserReadCacheSession cacheSession,
        BrowserReaderDomainOptions domainOptions,
        FileProfile profile,
        DatabaseHeader header,
        CatalogSnapshot snapshot,
        ulong pageCount,
        BrowserMemoryReservation? catalogReservation)
    {
        _cacheSession = cacheSession;
        _domainOptions = domainOptions;
        Profile = profile;
        Header = header;
        Snapshot = snapshot;
        PageCount = pageCount;
        _catalogReservation = catalogReservation;
    }

    public FileProfile Profile { get; }

    public FormatDescriptor Descriptor => Profile.Descriptor;

    public DatabaseHeader Header { get; }

    public CatalogSnapshot Snapshot { get; }

    public ulong PageCount { get; }

    public BrowserVerificationOrigin VerificationOrigin => _cacheSession.VerificationOrigin;

    /// <summary>Honest runtime provenance marker: false for constructed-model and controlled-backend runs (R-WASM-1).</summary>
    public bool IsObservedBrowserRuntime => _cacheSession.IsObservedBrowserRuntime;

    public bool IsClosed => Volatile.Read(ref _closed) != 0 || _cacheSession.IsClosed;

    /// <summary>All local tables (type 1) under the discovered Tables container.</summary>
    public IReadOnlyList<CatalogEntry> LocalTables => [.. Snapshot.LocalTables(Descriptor)];

    /// <summary>All attached/linked tables (type 6) under the discovered Tables container.</summary>
    public IReadOnlyList<CatalogEntry> AttachedTables => [.. Snapshot.AttachedTables()];

    /// <summary>Find a local table entry by exact or case-insensitive Access table name.</summary>
    public CatalogEntry? FindLocalTable(string tableName, bool ignoreCase = false)
    {
        if (string.IsNullOrEmpty(tableName))
        {
            return null;
        }

        StringComparison comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (CatalogEntry entry in Snapshot.LocalTables(Descriptor))
        {
            if (string.Equals(entry.Name, tableName, comparison))
            {
                return entry;
            }
        }
        return null;
    }

    /// <summary>Decode one table's <see cref="TableDefinition"/> on demand via the shared <see cref="TableDefSegmentView"/> and <see cref="TableDefDecoder"/>.</summary>
    public bool TryDecodeTableDefinition(
        string tableName,
        out TableDefinition? table,
        out BrowserReaderFailure? failure,
        bool bindCalculatedResults = true,
        bool ignoreCase = false)
    {
        table = null;
        if (CheckActive() is { } closed)
        {
            failure = closed;
            return false;
        }

        CatalogEntry? entry = FindLocalTable(tableName, ignoreCase);
        if (entry is null)
        {
            failure = new BrowserReaderFailure(
                BrowserReaderFailureKind.TableNotFound,
                "BrowserCatalog.TableNotFound",
                $"Local table '{tableName}' was not found in MSysObjects.");
            return false;
        }

        return TryDecodeTableDefinition(entry, out table, out failure, bindCalculatedResults);
    }

    /// <summary>Decode the <see cref="TableDefinition"/> for <paramref name="entry"/> on demand via the shared decoders.</summary>
    public bool TryDecodeTableDefinition(
        CatalogEntry entry,
        out TableDefinition? table,
        out BrowserReaderFailure? failure,
        bool bindCalculatedResults = true)
    {
        ArgumentNullException.ThrowIfNull(entry);
        table = null;
        if (CheckActive() is { } closed)
        {
            failure = closed;
            return false;
        }

        if (entry.Id <= 0)
        {
            failure = new BrowserReaderFailure(
                BrowserReaderFailureKind.CatalogMalformed,
                "BrowserCatalog.InvalidTableDefPage",
                $"Catalog entry '{entry.Name}' has non-positive TableDef page id {entry.Id}.");
            return false;
        }

        uint firstPage = (uint)entry.Id;
        BrowserRangeValidation pageCheck = BrowserFileOffsetValidation.ValidatePageRange(
            firstPage,
            checked((uint)Descriptor.PageSize),
            maximumPageNumber: 0xFF_FFFFUL,
            maximumFileExtent: _domainOptions.MaximumFileExtent,
            observedFileExtent: checked(PageCount * (ulong)Descriptor.PageSize));
        if (!pageCheck.IsValid)
        {
            failure = new BrowserReaderFailure(
                BrowserReaderFailureKind.OffsetOutOfRange,
                pageCheck.RefusalReason ?? "BrowserRange.PageBeyondFileExtent",
                pageCheck.Detail);
            return false;
        }

        if (!TryReserveTransientWorkspace(BrowserLinearMemoryCategory.CodecWorkspace, Descriptor.PageSize, $"BrowserCatalog.TableDef({entry.Name})", out BrowserMemoryReservation? tdefWorkspace, out failure))
        {
            return false;
        }

        TableDefinition? decoded;
        try
        {
            long failedBefore = _cacheSession.Crossings.FailedCalls;
            long cancelledBefore = _cacheSession.Crossings.CancelledCalls;
            TableDefSegmentView? view = TableDefSegmentView.Open(firstPage, ReadPageCopy, Descriptor, 64, out string? viewFailure);
            if (view is null)
            {
                failure = BrowserReaderFailureClassifier.FromStorageFailureIfNew(
                    _cacheSession,
                    failedBefore,
                    BrowserReaderFailureKind.FormatMalformed,
                    "BrowserCatalog.TableDefOpenFailed",
                    $"Table '{entry.Name}' (page {firstPage}): {viewFailure}",
                    cancelledCallsBefore: cancelledBefore);
                return false;
            }

            decoded = TableDefDecoder.Decode(view, firstPage, Descriptor, out string? decodeFailure);
            if (decoded is null)
            {
                failure = new BrowserReaderFailure(
                    BrowserReaderFailureKind.FormatMalformed,
                    "BrowserCatalog.TableDefDecodeFailed",
                    $"Table '{entry.Name}' (page {firstPage}): {decodeFailure}");
                return false;
            }
        }
        finally
        {
            tdefWorkspace?.Dispose();
        }

        if (bindCalculatedResults && decoded.Columns.Any(c => ScalarCodecs.IsCalculated(c, Descriptor.Payload)))
        {
            if (TryReadPropertyBlob(entry, out PropertyBlob? blob, out BrowserReaderFailure? propFailure))
            {
                if (blob is not null)
                {
                    decoded = ScalarCodecs.BindCalculatedResults(decoded, blob, Descriptor.Payload);
                }
            }
            else
            {
                failure = propFailure;
                return false;
            }
        }

        table = decoded;
        failure = null;
        return true;
    }

    /// <summary>Read saved queries (<c>MSysQueries</c>) on demand via the shared <see cref="QueryCatalog.Read"/> decoder (<c>T-CAT-13/14</c>).</summary>
    public bool TryReadSavedQueries(out QueryCatalog? queries, out BrowserReaderFailure? failure)
    {
        queries = null;
        if (CheckActive() is { } closed)
        {
            failure = closed;
            return false;
        }

        if (!TryReserveTransientWorkspace(BrowserLinearMemoryCategory.QueryState, _domainOptions.ReadBufferReservationBytes, "BrowserCatalog.SavedQueries", out BrowserMemoryReservation? workspace, out failure))
        {
            return false;
        }

        try
        {
            long failedBefore = _cacheSession.Crossings.FailedCalls;
            QueryCatalog? result = QueryCatalog.Read(_cacheSession.Cache, Descriptor, Snapshot, PageCount, out string? readFailure);
            if (result is null)
            {
                failure = BrowserReaderFailureClassifier.FromStorageFailureIfNew(
                    _cacheSession,
                    failedBefore,
                    BrowserReaderFailureKind.CatalogMalformed,
                    "BrowserCatalog.SavedQueriesFailed",
                    readFailure ?? "Failed to read MSysQueries.");
                return false;
            }

            queries = result;
            failure = null;
            return true;
        }
        finally
        {
            workspace?.Dispose();
        }
    }

    /// <summary>Read relationships (<c>MSysRelationships</c>) on demand via the shared <see cref="RelationshipCatalog.Read"/> decoder.</summary>
    public bool TryReadRelationships(out IReadOnlyList<Relationship>? relationships, out BrowserReaderFailure? failure)
    {
        relationships = null;
        if (CheckActive() is { } closed)
        {
            failure = closed;
            return false;
        }

        if (!TryReserveTransientWorkspace(BrowserLinearMemoryCategory.QueryState, _domainOptions.ReadBufferReservationBytes, "BrowserCatalog.Relationships", out BrowserMemoryReservation? workspace, out failure))
        {
            return false;
        }

        try
        {
            long failedBefore = _cacheSession.Crossings.FailedCalls;
            IReadOnlyList<Relationship>? result = RelationshipCatalog.Read(_cacheSession.Cache, Descriptor, Snapshot, PageCount, out string? readFailure);
            if (result is null)
            {
                failure = BrowserReaderFailureClassifier.FromStorageFailureIfNew(
                    _cacheSession,
                    failedBefore,
                    BrowserReaderFailureKind.CatalogMalformed,
                    "BrowserCatalog.RelationshipsFailed",
                    readFailure ?? "Failed to read MSysRelationships.");
                return false;
            }

            relationships = result;
            failure = null;
            return true;
        }
        finally
        {
            workspace?.Dispose();
        }
    }

    /// <summary>Read any local catalog system table via the shared <see cref="SystemTables.Read"/> scanner.</summary>
    public bool TryReadSystemTable(
        string name,
        IReadOnlyList<(string Name, byte Type)> projection,
        out IReadOnlyList<SystemRow>? rows,
        out BrowserReaderFailure? failure)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(projection);
        rows = null;
        if (CheckActive() is { } closed)
        {
            failure = closed;
            return false;
        }

        if (!TryReserveTransientWorkspace(BrowserLinearMemoryCategory.QueryState, _domainOptions.ReadBufferReservationBytes, $"BrowserCatalog.SystemTable({name})", out BrowserMemoryReservation? workspace, out failure))
        {
            return false;
        }

        try
        {
            long failedBefore = _cacheSession.Crossings.FailedCalls;
            IReadOnlyList<SystemRow>? result = SystemTables.Read(_cacheSession.Cache, Descriptor, Snapshot, PageCount, name, projection, out string? readFailure);
            if (result is null)
            {
                failure = BrowserReaderFailureClassifier.FromStorageFailureIfNew(
                    _cacheSession,
                    failedBefore,
                    BrowserReaderFailureKind.CatalogMalformed,
                    "BrowserCatalog.SystemTableFailed",
                    readFailure ?? $"Failed to read system table '{name}'.");
                return false;
            }

            rows = result;
            failure = null;
            return true;
        }
        finally
        {
            workspace?.Dispose();
        }
    }

    /// <summary>Decode the MR2 <see cref="PropertyBlob"/> for the named <c>MSysObjects</c> entry on demand (<c>T-CAT-06..08</c>).</summary>
    public bool TryReadPropertyBlob(string objectName, out PropertyBlob? blob, out BrowserReaderFailure? failure)
    {
        blob = null;
        if (CheckActive() is { } closed)
        {
            failure = closed;
            return false;
        }

        CatalogEntry[] matches = [.. Snapshot.Entries.Where(e => string.Equals(e.Name, objectName, StringComparison.Ordinal))];
        if (matches.Length == 0)
        {
            failure = new BrowserReaderFailure(
                BrowserReaderFailureKind.TableNotFound,
                "BrowserCatalog.ObjectNotFound",
                $"Catalog object '{objectName}' was not found in MSysObjects.");
            return false;
        }
        if (matches.Length > 1)
        {
            failure = new BrowserReaderFailure(
                BrowserReaderFailureKind.CatalogMalformed,
                "BrowserCatalog.AmbiguousObjectName",
                $"Catalog object '{objectName}' matches {matches.Length} rows in MSysObjects; use the CatalogEntry overload.");
            return false;
        }

        return TryReadPropertyBlob(matches[0], out blob, out failure);
    }

    /// <summary>
    /// Decode the MR2 <see cref="PropertyBlob"/> for <paramref name="entry"/> via the shared <see cref="PropertyBlob.Read"/>
    /// grammar. When bootstrap ran without <c>readProperties</c>, resolves only <paramref name="entry"/>'s <c>LvProp</c>
    /// lazily via the shared <see cref="RowResolver"/> and <see cref="FieldDecoder"/> (<c>T-PLAT-04</c>).
    /// </summary>
    public bool TryReadPropertyBlob(CatalogEntry entry, out PropertyBlob? blob, out BrowserReaderFailure? failure)
    {
        ArgumentNullException.ThrowIfNull(entry);
        blob = null;
        if (CheckActive() is { } closed)
        {
            failure = closed;
            return false;
        }

        byte[]? raw = entry.Properties;
        if (raw is null)
        {
            if (!TryLoadRawLvPropLazily(entry, out raw, out failure))
            {
                return false;
            }
        }

        if (raw is null || raw.Length == 0)
        {
            blob = null;
            failure = null;
            return true;
        }

        PropertyBlob? parsed = PropertyBlob.Read(raw, out string? parseFailure);
        if (parsed is null)
        {
            failure = new BrowserReaderFailure(
                BrowserReaderFailureKind.CatalogMalformed,
                "BrowserCatalog.MalformedPropertyBlob",
                $"Catalog entry '{entry.Name}' LvProp: {parseFailure}");
            return false;
        }

        blob = parsed;
        failure = null;
        return true;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0)
        {
            _catalogReservation?.Dispose();
        }
    }

    internal BrowserReaderFailure? CheckActive() =>
        BrowserReaderFailureClassifier.CheckSessionActive(_cacheSession, Volatile.Read(ref _closed) != 0);

    private bool TryLoadRawLvPropLazily(CatalogEntry entry, out byte[]? raw, out BrowserReaderFailure? failure)
    {
        raw = null;
        failure = null;

        ColumnDescriptor? lvProp = Snapshot.ObjectTable.Columns.SingleOrDefault(c => c.Name == "LvProp");
        if (lvProp is null)
        {
            return true;
        }

        long failedBefore = _cacheSession.Crossings.FailedCalls;
        using RowView? row = RowResolver.Resolve(_cacheSession.Cache, Descriptor, entry.Root, out TraversalFailure? resolveFailure);
        if (row is not { } resolved)
        {
            failure = BrowserReaderFailureClassifier.FromStorageFailureIfNew(
                _cacheSession,
                failedBefore,
                BrowserReaderFailureKind.CatalogMalformed,
                "BrowserCatalog.ObjectRowResolveFailed",
                resolveFailure?.Predicate ?? $"MSysObjects row {entry.Root} for '{entry.Name}' could not be resolved.");
            return false;
        }

        long lvBytes = _domainOptions.ReadBufferReservationBytes;
        if (RowEnvelope.TryOpen(resolved.Body, Descriptor, out RowEnvelope env, out _))
        {
            FieldRead fr = env.ReadField(lvProp, Snapshot.ObjectTable.KnownFixedEnd(env.ColumnCount, Descriptor));
            if (fr.Outcome == FieldOutcome.Bytes && LongValuePlan.Inspect(resolved.Body[fr.Start..fr.End], out _) is { } plan)
            {
                if (plan.Length > _domainOptions.MaxLongValueBytes)
                {
                    failure = new BrowserReaderFailure(
                        BrowserReaderFailureKind.MemoryBudgetExhausted,
                        "BrowserMemory.LongValueExceedsLimit",
                        $"LvProp of {plan.Length} bytes exceeds MaxLongValueBytes={_domainOptions.MaxLongValueBytes}.");
                    return false;
                }
                lvBytes = Math.Max(plan.Length, lvBytes);
            }
        }

        if (!TryReserveTransientWorkspace(BrowserLinearMemoryCategory.LongValueWorkspace, lvBytes, $"BrowserCatalog.LvProp({entry.Name})", out BrowserMemoryReservation? lvWorkspace, out failure))
        {
            return false;
        }

        try
        {
            NativeValue val = FieldDecoder.Read(resolved, Snapshot.ObjectTable, lvProp, _cacheSession.Cache, Descriptor, _domainOptions.MaxLongValueBytes);
            if (val.Kind == NativeKind.Failed)
            {
                failure = BrowserReaderFailureClassifier.FromStorageFailureIfNew(
                    _cacheSession,
                    failedBefore,
                    BrowserReaderFailureKind.CatalogMalformed,
                    "BrowserCatalog.LvPropReadFailed",
                    $"MSysObjects row {entry.Root} LvProp: {val.Failure}");
                return false;
            }
            raw = val.Kind == NativeKind.Null ? null : val.Bytes;
            return true;
        }
        finally
        {
            lvWorkspace?.Dispose();
        }
    }

    private ReadOnlyMemory<byte>? ReadPageCopy(uint page)
    {
        using PagePin? pin = _cacheSession.Pin(page).Pin;
        return pin?.Bytes.ToArray();
    }

    private bool TryReserveTransientWorkspace(
        BrowserLinearMemoryCategory category,
        long bytes,
        string ownerLabel,
        out BrowserMemoryReservation? reservation,
        out BrowserReaderFailure? failure)
    {
        reservation = null;
        failure = null;
        if (_cacheSession.MemoryBudget is null || bytes <= 0)
        {
            return true;
        }

        BrowserMemoryReservationResult res = _cacheSession.MemoryBudget.TryReserveLinear(category, bytes, ownerLabel);
        if (!res.Admitted)
        {
            failure = new BrowserReaderFailure(
                BrowserReaderFailureKind.MemoryBudgetExhausted,
                res.RefusalReason ?? "BrowserMemory.LinearBudgetExhausted",
                res.Detail);
            return false;
        }

        reservation = res.Reservation;
        return true;
    }
}
