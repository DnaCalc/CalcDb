using System.Globalization;
using CalcDb.Catalog;
using CalcDb.Catalog.Browser;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Browser;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Portable;
using CalcDb.Isam.Transactions;
using CalcDb.Sql.Spill;
using CalcDb.Storage;
using CalcDb.Storage.Browser;
using CalcDb.Values;
using CalcDb.Values.Portable;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Browser;

/// <summary>
/// Configuration options for <see cref="BrowserQueryWriteSeam"/> (<c>W-08/browser-query-write</c>, <c>stzj</c>,
/// <c>II-14 §§4–12</c>, <c>II-16 §24</c> F-221 line 690, <c>T-PLAT-05..17/20/65</c>).
/// </summary>
public sealed record BrowserQueryWriteOptions
{
    /// <summary>
    /// Optional explicit bounded temporary spill backing pool (<c>WASM-SPILL</c>, <c>T-PLAT-06/16</c>).
    /// When omitted and <see cref="SpillBrokerCohort"/> is provided, a pool growing through the broker over the
    /// F-161 mailbox is created automatically up to <see cref="MaxDynamicSpillBackings"/>.
    /// </summary>
    public BrowserSpillBackingPool? SpillBackingPool { get; init; }

    /// <summary>Optional dynamic broker cohort used to grow temporary spill backings on demand over F-161.</summary>
    public BrowserDynamicBrokerCohort? SpillBrokerCohort { get; init; }

    /// <summary>
    /// Optional dynamic provider returning the currently active <see cref="BrowserDynamicBrokerCohort"/>
    /// (preferred over <see cref="SpillBrokerCohort"/> when a replacement cohort may be attached after broker loss;
    /// <c>WASM-BROKER-LOSS</c>, <c>T-PLAT-13</c>).
    /// </summary>
    public Func<BrowserDynamicBrokerCohort?>? SpillBrokerCohortProvider { get; init; }

    /// <summary>Maximum dynamically grown spill backings when building a default broker-backed pool.</summary>
    public int MaxDynamicSpillBackings { get; init; } = 8;

    /// <summary>
    /// Explicit ordinary SQL operator memory ceiling in bytes passed to <see cref="SqlExecutionBudget"/> for
    /// <c>SelectCursor</c> (<c>W-06/relational-spill</c>, <c>WASM-SPILL</c>, <c>WASM-MEMORY</c>).
    /// When null and a spill pool is configured, uses <c>64 KiB</c> (or the available <see cref="BrowserMemoryBudget"/>
    /// headroom if tighter).
    /// </summary>
    public long? SqlOrdinaryBudgetBytes { get; init; }

    /// <summary>Isolated teardown/cleanup reserve in bytes for <see cref="SqlExecutionBudget"/> (<c>T-SQL-58/61</c>).</summary>
    public long SqlCleanupReserveBytes { get; init; } = 8 * 1024;

    /// <summary>
    /// Optional linear-memory <see cref="BrowserLinearMemoryCategory.QueryState"/> reservation held per open SQL
    /// cursor in <see cref="BrowserMemoryBudget"/> (<c>F-165</c>, <c>T-PLAT-16</c>). Defaults to reserving
    /// <see cref="SqlOrdinaryBudgetBytes"/> (when bounded) or <c>4096</c> bytes.
    /// </summary>
    public long? QueryStateReservationBytes { get; init; }

    /// <summary>Optional deterministic OLE Automation <c>DATE</c> provider for DDL and <c>CreateDatabase</c> timestamps.</summary>
    public Func<ulong>? DateBitsProvider { get; init; }

    /// <summary>Format descriptor used for catalog/schema/row decoding (defaults to <see cref="FormatDescriptor.Jet4Family"/>).</summary>
    public FormatDescriptor Descriptor { get; init; } = FormatDescriptor.Jet4Family;
}

/// <summary>
/// Concrete <see cref="IBrowserQueryWriteSeam"/> for Book Construction Slice <c>W-08/browser-query-write</c>
/// (<c>stzj</c>, <c>II-16 §24</c> F-221 line 690, <c>II-14 §§4–12</c>):
/// composes shared <c>CalcDb.Sql</c> (<see cref="BoundSelect"/>, <see cref="SelectCursor"/>, <see cref="ActionExecutor"/>,
/// <see cref="DdlExecutor"/>, <see cref="SqlExecutionBudget"/>, <see cref="BrowserSpillTempStore"/>),
/// <c>CalcDb.Catalog</c> (<see cref="NewDatabaseSynthesizer"/>, <see cref="SchemaWriter"/>, <see cref="CatalogBootstrap"/>),
/// and <c>CalcDb.Isam</c> (<see cref="TransactionCoordinator"/>, <see cref="EditFrame"/>, <see cref="TableCursor"/>,
/// <see cref="PopulationCursor"/>) over <see cref="BrowserReadCacheSession"/> and <see cref="BrowserPositionedFile"/>.
/// Always reports honest constructed-model provenance (<c>IsObservedBrowserRuntime = false</c>).
/// </summary>
public sealed class BrowserQueryWriteSeam : IBrowserQueryWriteSeam
{
    private const string WorkspaceErrorSource = "DAO.Workspace";
    private static long s_nextLockerId = 1;

    private readonly BrowserQueryWriteOptions _options;
    private readonly BrowserSpillBackingPool? _defaultSpillPool;

    public BrowserQueryWriteSeam(BrowserQueryWriteOptions? options = null)
    {
        _options = options ?? new BrowserQueryWriteOptions();
        if (_options.SpillBackingPool is not null)
        {
            _defaultSpillPool = _options.SpillBackingPool;
        }
        else if (_options.SpillBrokerCohortProvider is { } cohortProvider)
        {
            _defaultSpillPool = new BrowserSpillBackingPool(
                preparedBacking: [],
                maxTotalBackings: Math.Max(1, _options.MaxDynamicSpillBackings),
                brokerGrowthAllocator: slot => cohortProvider()?.TryAllocateBrokerSpillBacking(slot));
        }
        else if (_options.SpillBrokerCohort is { } spillCohort)
        {
            _defaultSpillPool = new BrowserSpillBackingPool(
                preparedBacking: [],
                maxTotalBackings: Math.Max(1, _options.MaxDynamicSpillBackings),
                brokerGrowthAllocator: slot => spillCohort.TryAllocateBrokerSpillBacking(slot));
        }
    }

    public BrowserQueryWriteOptions Options => _options;

    public BrowserSpillBackingPool? ActiveSpillPool => _defaultSpillPool;

    public bool SupportsWritableOpen => true;

    public bool SupportsSqlQueries => true;

    public bool SupportsCreateDatabase => true;

    /// <summary>Honest runtime provenance marker: always <c>false</c> for constructed-model runs (<c>R-WASM-1</c>).</summary>
    public bool IsObservedBrowserRuntime => false;

    public IBrowserWorkspaceSession CreateWorkspaceSession(BrowserPortableCallerRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ulong lockerId = (ulong)Interlocked.Increment(ref s_nextLockerId);
        return new BrowserWorkspaceSession(new LockerId(lockerId));
    }

    public PortableServiceResult<IBrowserDatabaseQueryWriteSession> AttachDatabaseSession(
        IBrowserWorkspaceSession workspace,
        BrowserDatabaseReader reader,
        BrowserOpenRouteLease routeLease,
        bool readOnly)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(routeLease);

        if (workspace is not BrowserWorkspaceSession ws)
        {
            return PortableServiceResult.Fail<IBrowserDatabaseQueryWriteSession>(
                PortableDaoErrorBridge.MakeRefusal(
                    "BrowserQueryWrite.ForeignWorkspaceSession",
                    "Workspace session was not created by BrowserQueryWriteSeam.",
                    WorkspaceErrorSource));
        }

        try
        {
            BrowserSqlDatabaseSession session = new(
                ws,
                reader,
                routeLease,
                readOnly,
                _options,
                _defaultSpillPool);
            return PortableServiceResult.Ok<IBrowserDatabaseQueryWriteSession>(session);
        }
        catch (Exception ex)
        {
            return PortableServiceResult.Fail<IBrowserDatabaseQueryWriteSession>(
                new PortableServiceFailure(
                    PortableHResults.E_FAIL,
                    "BrowserQueryWrite.AttachFailed",
                    $"Failed to initialize browser SQL/write session: {ex.Message}",
                    Source: WorkspaceErrorSource));
        }
    }

    public BrowserCreateDatabaseResult CreateDatabase(
        IBrowserWorkspaceSession workspace,
        BrowserCreateDatabaseRequest request,
        IBrowserDatabaseRouteProvider routeProvider)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(routeProvider);

        // R-CAT-1 CAT-NEW (r-cat-1/create-accdb-in-transaction): DAO 3246, no file created.
        if (workspace.TransactionDepth > 0)
        {
            return new BrowserCreateDatabaseResult(
                false,
                null,
                null,
                PortableDaoErrorBridge.MakeDaoFailure(3246, WorkspaceErrorSource, "Operation not supported in transactions."));
        }

        if (string.IsNullOrWhiteSpace(request.RequestedName))
        {
            return new BrowserCreateDatabaseResult(
                false,
                null,
                null,
                PortableDaoErrorBridge.MakeDaoFailure(3001, WorkspaceErrorSource, PortableDaoErrorBridge.InvalidArgument));
        }

        // II-14 §5.1: validate locale/options and synthesize the native image BEFORE touching the browser namespace!
        PortableServiceFailure? localeFail = ValidateCreateLocale(
            request.Locale,
            out TextSortOrder sortOrder,
            out int? parsedCodePage,
            out bool hasCountry,
            out string? password);
        if (localeFail is not null)
        {
            return new BrowserCreateDatabaseResult(false, null, null, localeFail);
        }

        if (password is not null)
        {
            return new BrowserCreateDatabaseResult(
                false,
                null,
                null,
                PortableDaoErrorBridge.MakeRefusal(
                    "NotModelled.BrowserEncryptedCreate",
                    "Creating an encrypted or password-protected browser database belongs to W-L1/phase-codec-write (II-14 §§13–15).",
                    WorkspaceErrorSource));
        }

        PortableServiceFailure? optFail = ValidateCreateOption(request.Option, out FileFormat format, out bool encryptFlag);
        if (optFail is not null)
        {
            return new BrowserCreateDatabaseResult(false, null, null, optFail);
        }

        if (encryptFlag)
        {
            return new BrowserCreateDatabaseResult(
                false,
                null,
                null,
                PortableDaoErrorBridge.MakeRefusal(
                    "NotModelled.BrowserEncryptedCreate",
                    "Creating an encrypted browser database (dbEncrypt) belongs to W-L1/phase-codec-write (II-14 §§13–15).",
                    WorkspaceErrorSource));
        }

        bool hasCodePage = parsedCodePage is not null;
        if (format == FileFormat.Ace2010)
        {
            format = NewDatabaseRequest.ResolveOption256Format(sortOrder);
        }

        if (format == FileFormat.Ace2010 && (!hasCodePage || !hasCountry))
        {
            return new BrowserCreateDatabaseResult(
                false,
                null,
                null,
                PortableDaoErrorBridge.MakeRefusal(
                    "NotModelled.CreateLocale",
                    $"CreateDatabase with ACE 2010 (option 256) locale '{request.Locale}': only ';LANGID=0x0409;CP=1252;COUNTRY=0' is recorded.",
                    WorkspaceErrorSource));
        }

        if (format == FileFormat.Jet4)
        {
            bool mdbSupported = NewDatabaseRequest.TryGetNativeCodePage(sortOrder, out ushort mdbCp)
                && NewDatabaseRequest.IsSupportedCreateRequest(FileFormat.Jet4, sortOrder, mdbCp)
                && (sortOrder == NewDatabaseRequest.GeneralLegacySort
                    ? hasCodePage == hasCountry && (parsedCodePage is null || parsedCodePage == mdbCp)
                    : hasCodePage && hasCountry && parsedCodePage == mdbCp);
            if (!mdbSupported)
            {
                return new BrowserCreateDatabaseResult(
                    false,
                    null,
                    null,
                    PortableDaoErrorBridge.MakeRefusal(
                        "NotModelled.CreateLocale",
                        $"CreateDatabase with Jet 4 MDB locale '{request.Locale}': only recorded locales are implemented.",
                        WorkspaceErrorSource));
            }
        }

        ulong dateBits = request.CreationDateBitsProvider?.Invoke()
            ?? _options.DateBitsProvider?.Invoke()
            ?? BitConverter.DoubleToUInt64Bits(PortableClock.LocalNow.ToOADate());

        ushort nativeCp = NewDatabaseRequest.TryGetNativeCodePage(sortOrder, out ushort cp)
            ? cp
            : NewDatabaseRequest.WesternCodePage;

        NewDatabaseRequest synthReq = format switch
        {
            FileFormat.Jet4 => new NewDatabaseRequest(FileFormat.Jet4, sortOrder, nativeCp, dateBits, IncrementComplexTypeUpdateUlp: false),
            FileFormat.Ace2010 => new NewDatabaseRequest(FileFormat.Ace2010, NewDatabaseRequest.GeneralSort, NewDatabaseRequest.WesternCodePage, dateBits),
            _ => new NewDatabaseRequest(FileFormat.Ace2007, sortOrder, nativeCp, dateBits),
        };

        byte[][] pages = NewDatabaseSynthesizer.SynthesizePages(synthReq, _options.Descriptor);

        if (routeProvider is not IBrowserDynamicCreateAcquirer creator)
        {
            return new BrowserCreateDatabaseResult(
                false,
                null,
                null,
                PortableDaoErrorBridge.MakeRefusal(
                    "NotImplemented.BrowserCreateDatabase",
                    "Route provider does not implement IBrowserDynamicCreateAcquirer for WASM-CREATE.",
                    WorkspaceErrorSource));
        }

        return creator.TryCreateDynamic(request, pages);
    }

    private static PortableServiceFailure? ValidateCreateLocale(
        string locale,
        out TextSortOrder sortOrder,
        out int? codePage,
        out bool hasCountry,
        out string? password)
    {
        sortOrder = NewDatabaseRequest.GeneralLegacySort;
        codePage = null;
        hasCountry = false;
        password = null;

        // Exact ACE rules from r-sort-3/create-locale-spellings and r-q62-ready-gate/create-locale-remaining-and-lu-accdb:
        if (locale.Length == 0)
        {
            return PortableDaoErrorBridge.MakeDaoFailure(3001, WorkspaceErrorSource, PortableDaoErrorBridge.InvalidArgument);
        }
        if (locale[0] != ';')
        {
            return PortableDaoErrorBridge.MakeDaoFailure(3170, WorkspaceErrorSource, "Could not find installable ISAM.");
        }
        if (locale.AsSpan(1).Trim().IsEmpty)
        {
            return PortableDaoErrorBridge.MakeDaoFailure(3424, WorkspaceErrorSource, "Can't create database because Locale is invalid.");
        }

        int? langId = null;
        int? country = null;
        ReadOnlySpan<char> trimmedTail = locale.AsSpan(1).TrimEnd();
        string body = trimmedTail.EndsWith(";", StringComparison.Ordinal)
            ? trimmedTail[..^1].ToString()
            : trimmedTail.ToString();

        foreach (string rawToken in body.Split(';'))
        {
            string token = rawToken.Trim();
            if (token.Length == 0)
            {
                return PortableDaoErrorBridge.MakeDaoFailure(3001, WorkspaceErrorSource, PortableDaoErrorBridge.InvalidArgument);
            }
            int eq = token.IndexOf('=');
            if (eq <= 0)
            {
                return PortableDaoErrorBridge.MakeRefusal("NotModelled.CreateLocale", $"CreateDatabase with unrecognized locale token '{token}'.", WorkspaceErrorSource);
            }
            string key = token[..eq].Trim();
            string value = token[(eq + 1)..].Trim();
            if (key.Equals("PWD", StringComparison.OrdinalIgnoreCase))
            {
                password = token[(eq + 1)..];
                continue;
            }
            if (key.Equals("LANGID", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryParseLocaleNumber(value, out int parsed))
                {
                    return PortableDaoErrorBridge.MakeDaoFailure(3001, WorkspaceErrorSource, PortableDaoErrorBridge.InvalidArgument);
                }
                langId = parsed;
            }
            else if (key.Equals("CP", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryParseLocaleNumber(value, out int parsed))
                {
                    return PortableDaoErrorBridge.MakeRefusal("NotModelled.CreateLocale", $"CreateDatabase with unparsed CP '{value}'.", WorkspaceErrorSource);
                }
                codePage = parsed;
            }
            else if (key.Equals("COUNTRY", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryParseLocaleNumber(value, out int parsed))
                {
                    return PortableDaoErrorBridge.MakeRefusal("NotModelled.CreateLocale", $"CreateDatabase with unparsed COUNTRY '{value}'.", WorkspaceErrorSource);
                }
                country = parsed;
            }
        }

        if (langId == 0)
        {
            return PortableDaoErrorBridge.MakeDaoFailure(3228, WorkspaceErrorSource, "Selected collating sequence not supported by the operating system.");
        }

        TextSortOrder? matched = langId switch
        {
            0x0409 => NewDatabaseRequest.GeneralLegacySort,
            0x0809 => NewDatabaseRequest.UkEnglishSort,
            0x040A => NewDatabaseRequest.SpanishSort,
            0x041D => NewDatabaseRequest.SwedishSort,
            0x0407 => NewDatabaseRequest.GermanSort,
            0x0405 => NewDatabaseRequest.CzechSort,
            0x0406 => NewDatabaseRequest.DanishSort,
            0x0408 => NewDatabaseRequest.GreekSort,
            0x0411 => NewDatabaseRequest.JapaneseSort,
            0x0419 => NewDatabaseRequest.RussianSort,
            0x041F => NewDatabaseRequest.TurkishSort,
            0x0427 => NewDatabaseRequest.LithuanianSort,
            0x0425 => NewDatabaseRequest.EstonianSort,
            0x0426 => NewDatabaseRequest.LatvianSort,
            0x0414 => NewDatabaseRequest.NorwegianSort,
            0x040B => NewDatabaseRequest.FinnishSort,
            0x040F => NewDatabaseRequest.IcelandicSort,
            0x0415 => NewDatabaseRequest.PolishSort,
            0x040E => NewDatabaseRequest.HungarianSort,
            0x040C => NewDatabaseRequest.FrenchSort,
            0x0413 => NewDatabaseRequest.DutchSort,
            _ => null,
        };

        if (matched is { } resolved)
        {
            sortOrder = resolved;
            hasCountry = country is not null;
            return null;
        }

        return PortableDaoErrorBridge.MakeRefusal("NotModelled.CreateLocale", $"CreateDatabase with locale '{locale}': unrecorded LANGID/CP/COUNTRY combination.", WorkspaceErrorSource);
    }

    private static PortableServiceFailure? ValidateCreateOption(int? option, out FileFormat format, out bool encrypt)
    {
        format = FileFormat.Ace2007;
        encrypt = false;

        if (option is null or 128) // omitted / dbVersion120
        {
            format = FileFormat.Ace2007;
            return null;
        }

        int opt = option.Value;
        // r-dao-1-err-1/create-workspace-route call 36, r-q-cat-txn-lock/cat-new-argument-forms:
        // unknown option bits outside 0x1FF or dbEncrypt (2) alone raise DAO 3001 ("Invalid argument.").
        if (opt == 2 || (opt & ~0x1FF) != 0)
        {
            return PortableDaoErrorBridge.MakeDaoFailure(3001, WorkspaceErrorSource, PortableDaoErrorBridge.InvalidArgument);
        }

        // r-cat-1/create-mdb-version30, r-sort-3/create-version-32: dbVersion30 (32) raises DAO 3170 ("Could not find installable ISAM.").
        if (opt == 32)
        {
            return PortableDaoErrorBridge.MakeDaoFailure(3170, WorkspaceErrorSource, "Could not find installable ISAM.");
        }

        if (opt == 64) // dbVersion40 (Jet 4 MDB)
        {
            format = FileFormat.Jet4;
            return null;
        }
        if (opt == 256) // dbVersion140 (ACE 2010)
        {
            format = FileFormat.Ace2010;
            return null;
        }
        if ((opt & 2) != 0) // dbEncrypt combined with a version constant (e.g. 66 = dbVersion40 | dbEncrypt)
        {
            encrypt = true;
            return null;
        }

        return PortableDaoErrorBridge.MakeRefusal(
            "NotModelled.CreateOption",
            $"CreateDatabase option {opt}: only dbVersion40 (64), dbVersion120 (128 or omitted), and dbVersion140 (256) are implemented.",
            WorkspaceErrorSource);
    }

    private static bool TryParseLocaleNumber(string value, out int number)
    {
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return int.TryParse(value.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out number);
        }
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out number);
    }
}

/// <summary>
/// Workspace transaction session bridging <see cref="IBrowserWorkspaceSession"/> and <see cref="IPublicationTarget"/>
/// over one shared <see cref="TransactionCoordinator"/> (<c>W-05/resolution-live-rollback</c>, <c>W-08/browser-query-write</c>).
/// </summary>
internal sealed class BrowserWorkspaceSession : IBrowserWorkspaceSession, IPublicationTarget
{
    private const string WorkspaceErrorSource = "DAO.Workspace";

    private readonly Lock _gate = new();
    private readonly Dictionary<PageCache, BrowserPositionedFile> _writableTargets = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<PageCache, SupervisorFailureRecord> _faultedCaches = new(ReferenceEqualityComparer.Instance);
    private readonly List<Action> _deferredClosedDatabaseCleanups = [];
    private SupervisorFailureRecord? _activeTransactionBrokerLoss;
    private int _disposed;

    public BrowserWorkspaceSession(LockerId lockerId)
    {
        Scheduler = new InstantLockScheduler();
        Coordinator = new TransactionCoordinator(lockerId)
        {
            Publisher = this,
            Scheduler = Scheduler,
        };
    }

    public TransactionCoordinator Coordinator { get; }

    public InstantLockScheduler Scheduler { get; }

    public int TransactionDepth => Coordinator.Depth;

    public bool IsFaulted => Volatile.Read(ref _activeTransactionBrokerLoss) is not null;

    public void RegisterDatabaseTarget(PageCache cache, BrowserPositionedFile file)
    {
        lock (_gate)
        {
            _faultedCaches.Remove(cache);
            _writableTargets[cache] = file;
        }
    }

    public void UnregisterDatabaseTarget(PageCache cache)
    {
        lock (_gate)
        {
            _writableTargets.Remove(cache);
            _faultedCaches.Remove(cache);
        }
    }

    /// <summary>
    /// Scopes broker-loss faulting to <paramref name="cache"/> so unrelated sibling databases in the same
    /// <c>DBEngine</c> remain healthy and a fresh replacement cohort can reopen/write cleanly once any broken
    /// in-flight transaction unwinds (<c>WASM-BROKER-LOSS</c>, <c>CRASH-RELATION</c>, <c>T-PLAT-13</c>).
    /// </summary>
    public void NotifyCacheBrokerLoss(PageCache cache, SupervisorFailureRecord failureRecord)
    {
        bool participatedInOpenTxn = Coordinator.Depth > 0 && Coordinator.OverlayOf(cache) is not null;
        lock (_gate)
        {
            _writableTargets.Remove(cache);
            _faultedCaches[cache] = failureRecord;
        }

        if (participatedInOpenTxn)
        {
            Interlocked.CompareExchange(ref _activeTransactionBrokerLoss, failureRecord, null);
        }
    }

    public void DeferClosedDatabaseCleanup(Action onSettled)
    {
        ArgumentNullException.ThrowIfNull(onSettled);
        lock (_gate)
        {
            _deferredClosedDatabaseCleanups.Add(onSettled);
        }
    }

    public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
    {
        _ = pages;
        lock (_gate)
        {
            if (_faultedCaches.TryGetValue(cache, out SupervisorFailureRecord? loss))
            {
                failure = $"Browser storage cohort failed ({loss.ObservationKind}): {loss.Detail}";
                return null;
            }
            if (_writableTargets.TryGetValue(cache, out BrowserPositionedFile? file))
            {
                if (file.Session.IsRevoked || file.Session.IsClosed)
                {
                    failure = "Browser file session is revoked or closed.";
                    return null;
                }
                if (file.Session.EffectiveRights == BrowserAccessRights.ReadOnly)
                {
                    failure = "Browser file session is read-only.";
                    return null;
                }
                failure = null;
                return file;
            }
        }
        failure = "No writable BrowserPositionedFile registered for this PageCache.";
        return null;
    }

    public PortableServiceFailure? BeginTrans()
    {
        if (CreateTransactionFaultFailure() is { } fault)
        {
            return fault;
        }
        // II-08 (BUG-CRB-037): surface deferred-close flush refusals cleanly as PortableServiceFailure instead of throwing.
        MutationError? err = Coordinator.BeginTrans(out MutationOpen open, out string? reason);
        if (err is not null || open != MutationOpen.None)
        {
            return BrowserSqlVariantBridge.FromMutationOutcome(err, open, reason, WorkspaceErrorSource);
        }
        return null;
    }

    public PortableServiceFailure? CommitTrans(int options = 0)
    {
        if (Interlocked.Exchange(ref _activeTransactionBrokerLoss, null) is { } loss)
        {
            UnwindBrokenTransaction();
            return MakeBrokerLossFailure(loss);
        }
        ResolutionOutcome res = Coordinator.CommitTrans(options);
        if (Coordinator.Depth == 0)
        {
            RunDeferredClosedDatabaseCleanups();
        }
        if (res.Error is not null || res.Open != MutationOpen.None)
        {
            return BrowserSqlVariantBridge.FromMutationOutcome(res.Error, res.Open, res.Detail, WorkspaceErrorSource);
        }
        return null;
    }

    public PortableServiceFailure? Rollback()
    {
        if (Interlocked.Exchange(ref _activeTransactionBrokerLoss, null) is { } loss)
        {
            UnwindBrokenTransaction();
            return MakeBrokerLossFailure(loss);
        }
        ResolutionOutcome res = Coordinator.Rollback();
        if (Coordinator.Depth == 0)
        {
            RunDeferredClosedDatabaseCleanups();
        }
        if (res.Error is not null || res.Open != MutationOpen.None)
        {
            return BrowserSqlVariantBridge.FromMutationOutcome(res.Error, res.Open, res.Detail, WorkspaceErrorSource);
        }
        return null;
    }

    public void FaultFromBrokerLoss(SupervisorFailureRecord failureRecord)
    {
        if (Coordinator.Depth > 0)
        {
            Interlocked.CompareExchange(ref _activeTransactionBrokerLoss, failureRecord, null);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            try
            {
                if (Interlocked.Exchange(ref _activeTransactionBrokerLoss, null) is not null)
                {
                    UnwindBrokenTransaction();
                }
                else
                {
                    Coordinator.Close();
                    RunDeferredClosedDatabaseCleanups();
                }
            }
            catch
            {
                // Avoid masking shutdown or broker-loss state during workspace disposal.
            }
            finally
            {
                lock (_gate)
                {
                    _writableTargets.Clear();
                    _faultedCaches.Clear();
                }
            }
        }
    }

    private void UnwindBrokenTransaction()
    {
        while (Coordinator.Depth > 0)
        {
            try
            {
                _ = Coordinator.Rollback();
            }
            catch
            {
                break;
            }
        }
        RunDeferredClosedDatabaseCleanups();
    }

    private void RunDeferredClosedDatabaseCleanups()
    {
        Action[] pending;
        lock (_gate)
        {
            if (_deferredClosedDatabaseCleanups.Count == 0)
            {
                return;
            }
            pending = [.. _deferredClosedDatabaseCleanups];
            _deferredClosedDatabaseCleanups.Clear();
        }
        foreach (Action cleanup in pending)
        {
            try
            {
                cleanup();
            }
            catch
            {
                // Best-effort settlement of previously closed database transports.
            }
        }
    }

    private PortableServiceFailure? CreateTransactionFaultFailure() =>
        Volatile.Read(ref _activeTransactionBrokerLoss) is { } loss
            ? MakeBrokerLossFailure(loss)
            : null;

    private static PortableServiceFailure MakeBrokerLossFailure(SupervisorFailureRecord loss)
    {
        string code = loss.SelectedExit == BrowserFailureExitKind.ReturnError
            ? "BrowserRead.BrokerLossReturnError"
            : "BrowserRead.BrokerCohortAbandoned";
        return new PortableServiceFailure(PortableHResults.E_FAIL, code, loss.Detail, Source: WorkspaceErrorSource);
    }

    internal sealed class InstantLockScheduler : ILockScheduler
    {
        public int Waits { get; private set; }
        public void Wait(LockerId waiter, LockConflict conflict, TimeSpan delay) => Waits++;
    }
}

/// <summary>
/// Browser SQL &amp; writable database session implementing <see cref="ISqlSchemaDatabase"/> and
/// <see cref="IBrowserDatabaseQueryWriteSession"/> over <see cref="BrowserReadCacheSession"/>,
/// <see cref="BrowserPositionedFile"/>, <see cref="TransactionCoordinator"/>, <see cref="BrowserSpillBackingPool"/>,
/// and <see cref="BrowserMemoryBudget"/> (<c>W-08/browser-query-write</c>, <c>stzj</c>).
/// </summary>
internal sealed class BrowserSqlDatabaseSession : ISqlSchemaDatabase, IBrowserDatabaseQueryWriteSession
{
    private const string DatabaseErrorSource = "DAO.Database";

    private readonly Lock _gate = new();
    private readonly BrowserWorkspaceSession _workspace;
    private readonly BrowserDatabaseReader _reader;
    private readonly BrowserOpenRouteLease _routeLease;
    private readonly BrowserQueryWriteOptions _options;
    private readonly BrowserSpillBackingPool? _spillPool;
    private readonly FormatDescriptor _d;
    private readonly PageCache _cache;
    private readonly TextSortOrder _sortOrder;
    private readonly ExpressionRuleBinder _ruleBinder;
    private readonly Dictionary<string, TableDefinition?> _tables = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TableEditContext> _editContexts = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<MutationSemantics> _retiredSemantics = [];
    private readonly Dictionary<string, int> _openTableCursorCounts = new(StringComparer.OrdinalIgnoreCase);
    private CatalogSnapshot _catalog;
    private QueryCatalog? _queries;
    private IReadOnlyList<Relationship> _relationships;
    private IReadOnlyList<CheckConstraintCatalogEntry> _checkConstraints;
    private CatalogRelationshipContext _relationshipContext;
    private ulong _pageCount;
    private long _schemaPublishVersion;
    private SupervisorFailureRecord? _brokerLossFailure;
    private int _closed;

    public BrowserSqlDatabaseSession(
        BrowserWorkspaceSession workspace,
        BrowserDatabaseReader reader,
        BrowserOpenRouteLease routeLease,
        bool readOnly,
        BrowserQueryWriteOptions options,
        BrowserSpillBackingPool? spillPool)
    {
        _workspace = workspace;
        _reader = reader;
        _routeLease = routeLease;
        _options = options;
        _spillPool = spillPool;
        _d = reader.Descriptor;
        _cache = reader.CacheSession.Cache;
        _sortOrder = reader.Header.SortOrder;
        _pageCount = reader.PageCount;
        ReadOnly = readOnly;

        // Portable ExpressionContext: hostTextOrder is null in browser (zero Windows P/Invoke), DatabaseCollation supplies exact Jet/ACE Database-mode order.
        Context = new ExpressionContext(
            7177,
            TextCompareMode.Database,
            DatabaseCollation.For(_sortOrder),
            ExpressionUse.Query);
        _ruleBinder = new ExpressionRuleBinder(Context);

        if (!readOnly)
        {
            _workspace.RegisterDatabaseTarget(_cache, reader.CacheSession.File);
        }

        PrivateOverlay? initialOverlay = _workspace.Coordinator.OverlayOf(_cache);
        ulong initialExtent = PageCount;
        _catalog = CatalogBootstrap.Open(_cache, _d, initialExtent, out _, readProperties: true, overlay: initialOverlay)
            ?? reader.Catalog.Snapshot;
        _queries = QueryCatalog.Read(_cache, _d, _catalog, initialExtent, out _, initialOverlay);
        _relationships = RelationshipCatalog.Read(_cache, _d, _catalog, initialExtent, out _, initialOverlay) ?? [];
        _checkConstraints = CheckConstraintCatalog.Read(_cache, _d, _catalog, initialExtent, out _, initialOverlay) ?? [];
        _relationshipContext = new CatalogRelationshipContext(_cache, _d, _relationships, initialExtent, name => EditContext(name, out _));
    }

    public bool ReadOnly { get; }
    public bool IsWritable => !ReadOnly && !IsClosed && !IsFaulted;
    public bool IsFaulted => Volatile.Read(ref _brokerLossFailure) is not null || _reader.IsFaulted || (_routeLease.LifecycleSupervisor?.IsSessionFailed ?? false);
    public bool IsClosed => Volatile.Read(ref _closed) != 0;
    public ExpressionContext Context { get; }
    public TransactionCoordinator Workspace => _workspace.Coordinator;
    public DatabaseHeader Header => _reader.Header;
    public FileProfile Profile => _reader.Profile;
    public CatalogSnapshot CurrentCatalog => _catalog;
    public TextSortOrder? SchemaSortOrder => _sortOrder;

    public ulong PageCount
    {
        get
        {
            ulong observedPages = _reader.CacheSession.File.Session.ObservedExtent / (ulong)_d.PageSize;
            ulong basePages = Math.Max(_pageCount, observedPages);
            return PageAllocator.ExtentOf(_cache, basePages, Workspace.OverlayOf(_cache));
        }
    }

    public ulong CurrentPageCount => PageCount;

    private static bool NamesEqual(string a, string b) =>
        string.Equals(DdlBinder.NameKey(a), DdlBinder.NameKey(b), StringComparison.OrdinalIgnoreCase);

    public void RefreshCatalog()
    {
        if (IsClosed || IsFaulted)
        {
            return;
        }
        PlanCache.InvalidateSchema();
        ReloadCatalogCore(PageCount);
    }

    public SchemaWriter? OpenSchemaWriter(out string? failure)
    {
        if (ReadOnly)
        {
            failure = "Database is read-only.";
            return null;
        }
        if (IsFaulted || IsClosed)
        {
            failure = "Browser database session is closed or faulted.";
            return null;
        }
        failure = null;
        return new SchemaWriter(_cache, _d, _catalog, PageCount, _sortOrder, Workspace.OverlayOf(_cache));
    }

    public CalcDb.Sql.Planning.PreparedPlanCache PlanCache { get; } = new();

    public long SchemaGeneration => PlanCache.CurrentSchemaGeneration;

    public void OnSchemaPublished(ulong extentPages)
    {
        Interlocked.Increment(ref _schemaPublishVersion);
        PlanCache.InvalidateSchema();
        PrivateOverlay? overlay = Workspace.OverlayOf(_cache);
        if (overlay is null)
        {
            ulong filePages = _reader.CacheSession.File.Session.ObservedExtent / (ulong)_d.PageSize;
            _pageCount = Math.Max(Math.Max(_pageCount, filePages), extentPages);
        }
        ReloadCatalogCore(PageCount);
    }

    public ulong NowDateBits() => _options.DateBitsProvider?.Invoke() ?? SchemaWriter.DateBits(PortableClock.LocalNow);

    public bool IsLinkedTable(string name) =>
        _catalog.TablesContainer is int container
        && _catalog.Entries.Any(e => e.ParentId == container && (e.Type == 4 || e.Type == 6) && NamesEqual(e.Name, name));

    public string? SavedSelectSql(string name)
    {
        SavedQuery? q = _queries?.Queries.FirstOrDefault(x => NamesEqual(x.Name, name));
        return q is { Family: QueryFamily.Select } ? QuerySql.Render(q).Text : null;
    }

    public bool IsQuery(string name) =>
        _catalog.TablesContainer is int container
        && _catalog.Entries.Any(e => e.ParentId == container && e.Type == 5 && NamesEqual(e.Name, name));

    public bool IsSavedQuery(string name) => IsQuery(name);

    public bool IsSystemTable(string name, TableDefinition table) =>
        table.TableType == 0x53
        || CatalogObjectClassifier.IsRestrictedComplexSystemTableName(name)
        || (_catalog.LocalTables(_d).FirstOrDefault(e => NamesEqual(e.Name, name)) is { } entry
            && (entry.Flags & unchecked((int)0x80000000)) != 0);

    public bool IsTableInRelationship(string tableName) =>
        _relationships.Any(r => NamesEqual(r.Table, tableName) || NamesEqual(r.ForeignTable, tableName));

    public bool IsColumnInRelationship(string tableName, string columnName) =>
        _relationships.Any(r =>
            (NamesEqual(r.Table, tableName) && r.Columns.Any(c => NamesEqual(c.Referenced, columnName)))
            || (NamesEqual(r.ForeignTable, tableName) && r.Columns.Any(c => NamesEqual(c.Foreign, columnName))));

    public bool IsIndexInRelationship(string tableName, string indexName)
    {
        TableDefinition? table = Table(tableName);
        if (table is null)
        {
            return false;
        }
        LogicalIndex? li = table.LogicalIndexes.FirstOrDefault(x => NamesEqual(x.Name, indexName));
        if (li is null)
        {
            return false;
        }
        if (li.IndexType == 2)
        {
            return true;
        }
        PhysicalIndex? pi = table.PhysicalIndexes.FirstOrDefault(x => x.Number == li.PhysicalNumber);
        if (pi is null)
        {
            return false;
        }
        string[] indexCols = [.. pi.Columns.Select(ic => table.Columns.FirstOrDefault(c => c.PhysicalNumber == ic.PhysicalNumber)?.Name ?? "")];
        return _relationships.Any(r =>
            (NamesEqual(r.Table, tableName) && r.Columns.Count == indexCols.Length && Enumerable.Range(0, indexCols.Length).All(i => NamesEqual(r.Columns[i].Referenced, indexCols[i])))
            || (NamesEqual(r.ForeignTable, tableName) && r.Columns.Count == indexCols.Length && Enumerable.Range(0, indexCols.Length).All(i => NamesEqual(r.Columns[i].Foreign, indexCols[i]))));
    }

    public bool IsTableInUse(string tableName)
    {
        string key = DdlBinder.NameKey(tableName);
        lock (_gate)
        {
            return _openTableCursorCounts.TryGetValue(key, out int count) && count > 0;
        }
    }

    private void TrackTableCursorOpen(string tableName)
    {
        string key = DdlBinder.NameKey(tableName);
        lock (_gate)
        {
            _openTableCursorCounts.TryGetValue(key, out int count);
            _openTableCursorCounts[key] = count + 1;
        }
    }

    private void TrackTableCursorClosed(string tableName)
    {
        string key = DdlBinder.NameKey(tableName);
        lock (_gate)
        {
            if (_openTableCursorCounts.TryGetValue(key, out int count))
            {
                if (count <= 1)
                {
                    _openTableCursorCounts.Remove(key);
                }
                else
                {
                    _openTableCursorCounts[key] = count - 1;
                }
            }
        }
    }

    public bool HasRelationshipNamed(string tableName, string constraintName) =>
        _relationships.Any(r =>
            NamesEqual(r.Name, constraintName)
            && (NamesEqual(r.Table, tableName) || NamesEqual(r.ForeignTable, tableName)));

    public TableDefinition? Table(string name)
    {
        string key = DdlBinder.NameKey(name);
        lock (_gate)
        {
            if (_tables.TryGetValue(key, out TableDefinition? cached))
            {
                return cached;
            }
        }

        CatalogEntry? entry = _catalog.LocalTables(_d).FirstOrDefault(e => NamesEqual(e.Name, name));
        if (entry is null)
        {
            lock (_gate)
            {
                _tables[key] = null;
            }
            return null;
        }

        TableDefinition? decoded = DecodeTableDefinitionCore(entry, out _);
        lock (_gate)
        {
            _tables[key] = decoded;
        }
        return decoded;
    }

    public bool TryDecodeTableDefinition(CatalogEntry entry, out TableDefinition? table, out PortableServiceFailure? failure)
    {
        ArgumentNullException.ThrowIfNull(entry);
        table = DecodeTableDefinitionCore(entry, out string? detail);
        if (table is null)
        {
            failure = new PortableServiceFailure(
                PortableHResults.E_FAIL,
                "BrowserCatalog.TableDefDecodeFailed",
                detail ?? $"Failed to decode table '{entry.Name}'.",
                Source: DatabaseErrorSource);
            return false;
        }
        failure = null;
        return true;
    }

    public PropertyBlob? TryReadPropertyBlob(CatalogEntry entry)
    {
        if (entry.Properties is { Length: > 0 } raw)
        {
            return PropertyBlob.Read(raw, out _);
        }
        return null;
    }

    public RowReader? OpenRows(TableDefinition table, out string? failure)
    {
        PrivateOverlay? overlay = Workspace.OverlayOf(_cache);
        ulong extent = PageAllocator.ExtentOf(_cache, PageCount, overlay);
        RowReader? reader = RowReader.Open(new PageSource(_cache, overlay), _d, table, extent, out TraversalFailure? f);
        failure = f?.Predicate;
        return reader;
    }

    public IndexNavigator? OpenIndex(TableDefinition table, PhysicalIndex index, out string? failure)
    {
        failure = null;
        return new IndexNavigator(new PageSource(_cache, Workspace.OverlayOf(_cache)), _d, index, table.FirstPage);
    }

    public TableEditContext? EditContext(string tableName, out string? failure)
    {
        string key = DdlBinder.NameKey(tableName);
        lock (_gate)
        {
            if (_editContexts.TryGetValue(key, out TableEditContext? cached))
            {
                failure = null;
                return cached;
            }
        }

        CatalogEntry? entry = _catalog.LocalTables(_d).FirstOrDefault(e => NamesEqual(e.Name, tableName));
        if (entry is null)
        {
            failure = $"table '{tableName}' not found";
            return null;
        }
        TableDefinition? table = Table(entry.Name);
        if (table is null)
        {
            failure = $"table '{tableName}' cannot be decoded";
            return null;
        }

        PropertyBlob? blob = null;
        if (entry.Properties is { Length: > 0 } raw)
        {
            blob = PropertyBlob.Read(raw, out failure);
            if (failure is not null)
            {
                return null;
            }
        }

        IReadOnlyList<CatalogCheckConstraint> catalogChecks = CheckConstraintCatalog.ForTable(_checkConstraints, entry.Name);
        MutationSemantics semantics = MutationSemantics.Compile(
            entry.Name,
            table,
            blob,
            _ruleBinder,
            _d.IndexDescriptor,
            catalogChecks);

        IRelationshipProbe? relProbe = _relationshipContext.ForTable(entry.Name, table);
        var ctx = new TableEditContext(
            semantics,
            new StoredUniqueProbe(_cache, _d, table, PageCount),
            7177,
            relProbe is not null,
            new TableFootprints(_cache, _d, table, PageCount),
            relProbe);

        lock (_gate)
        {
            if (_editContexts.TryGetValue(key, out TableEditContext? raced))
            {
                semantics.Dispose();
                failure = null;
                return raced;
            }
            _editContexts[key] = ctx;
        }

        failure = null;
        return ctx;
    }

    public TableCursor? OpenCursor(TableDefinition table, out string? failure)
    {
        PrivateOverlay? overlay = Workspace.OverlayOf(_cache);
        ulong extent = PageAllocator.ExtentOf(_cache, PageCount, overlay);
        TableCursor? cursor = TableCursor.Open(new PageSource(_cache, overlay), _d, table, extent, 0, out TraversalFailure? f);
        failure = f?.Predicate;
        return cursor;
    }

    public IReadOnlyList<ComplexColumnInfo>? ComplexColumns(string tableName, TableDefinition table, out string? failure) =>
        ComplexColumnsCatalog.ReadForTable(
            _cache,
            _d,
            _catalog,
            PageCount,
            (int)table.FirstPage,
            out failure,
            Workspace.OverlayOf(_cache));

    public TableDefinition? OpenComplexFlatTable(int flatTableId, out string? failure) =>
        ComplexColumnsCatalog.OpenFlatTable(
            _cache,
            _d,
            flatTableId,
            out failure,
            Workspace.OverlayOf(_cache));

    public PortableServiceResult<IBrowserQueryWriteCursor> OpenRecordset(
        string source,
        short recordsetType,
        bool typeOmitted,
        bool readOnlyOption,
        CancellationToken cancellation = default)
    {
        if (CheckBrokerLoss(DatabaseErrorSource) is { } fault)
        {
            return PortableServiceResult.Fail<IBrowserQueryWriteCursor>(fault);
        }
        if (IsClosed)
        {
            return PortableServiceResult.Fail<IBrowserQueryWriteCursor>(
                PortableDaoErrorBridge.MakeDaoFailure(3420, DatabaseErrorSource, PortableDaoErrorBridge.ObjectInvalid));
        }

        // 1. Check whether source names a local table first.
        CatalogEntry? localTableEntry = _catalog.LocalTables(_d).FirstOrDefault(e => NamesEqual(e.Name, source));
        if (localTableEntry is not null)
        {
            if ((localTableEntry.Flags & unchecked((int)0x80000000)) != 0)
            {
                return PortableServiceResult.Fail<IBrowserQueryWriteCursor>(
                    PortableDaoErrorBridge.MakeDaoFailure(3112, DatabaseErrorSource, PortableDaoErrorBridge.NoReadPermission(localTableEntry.Name)));
            }
            short effectiveTableType = typeOmitted ? PortableDaoTypeCatalog.DbOpenTable : recordsetType;
            return OpenTableCursor(localTableEntry, effectiveTableType, readOnlyOption);
        }

        // 2. Check whether source names a saved QueryDef or is a SQL SELECT / TRANSFORM / UNION statement.
        if (!typeOmitted && recordsetType == PortableDaoTypeCatalog.DbOpenTable)
        {
            return PortableServiceResult.Fail<IBrowserQueryWriteCursor>(
                PortableDaoErrorBridge.MakeDaoFailure(3011, DatabaseErrorSource, PortableDaoErrorBridge.ObjectNotFound(source)));
        }

        string effectiveSql = source;
        if (IsQuery(source))
        {
            SavedQuery? saved = _queries?.Queries.FirstOrDefault(q => NamesEqual(q.Name, source));
            if (saved is null)
            {
                return PortableServiceResult.Fail<IBrowserQueryWriteCursor>(
                    PortableDaoErrorBridge.MakeDaoFailure(3078, DatabaseErrorSource, PortableDaoErrorBridge.NoInputTable(source)));
            }
            if (saved.Family is not (QueryFamily.Select or QueryFamily.Crosstab or QueryFamily.Union))
            {
                return PortableServiceResult.Fail<IBrowserQueryWriteCursor>(
                    PortableDaoErrorBridge.MakeDaoFailure(3219, DatabaseErrorSource, PortableDaoErrorBridge.InvalidOperation));
            }
            RenderedSql rendered = QuerySql.Render(saved);
            if (rendered.Text is not { } renderedSql)
            {
                return PortableServiceResult.Fail<IBrowserQueryWriteCursor>(
                    PortableDaoErrorBridge.MakeRefusal("NotModelled.QuerySqlShape", $"Saved query '{source}' SQL shape is not modelled: {rendered.NotModelled}", DatabaseErrorSource));
            }
            effectiveSql = renderedSql;
        }

        short effectiveSqlType = typeOmitted ? PortableDaoTypeCatalog.DbOpenDynaset : recordsetType;
        ResultKind resultKind = effectiveSqlType switch
        {
            PortableDaoTypeCatalog.DbOpenDynaset => ResultKind.Dynaset,
            PortableDaoTypeCatalog.DbOpenSnapshot => ResultKind.Snapshot,
            PortableDaoTypeCatalog.DbOpenForwardOnly => ResultKind.ForwardOnly,
            _ => (ResultKind)255,
        };
        if ((byte)resultKind == 255)
        {
            return PortableServiceResult.Fail<IBrowserQueryWriteCursor>(
                PortableDaoErrorBridge.MakeDaoFailure(3001, DatabaseErrorSource, PortableDaoErrorBridge.InvalidArgument));
        }

        return OpenSqlSelectCursor(source, effectiveSql, effectiveSqlType, resultKind, cancellation);
    }

    public BrowserSqlExecuteResult ExecuteSql(string sql, int options = 0, CancellationToken cancellation = default)
    {
        if (CheckBrokerLoss(DatabaseErrorSource) is { } fault)
        {
            return new BrowserSqlExecuteResult(false, 0, false, fault);
        }
        if (IsClosed)
        {
            return new BrowserSqlExecuteResult(
                false,
                0,
                false,
                PortableDaoErrorBridge.MakeDaoFailure(3420, DatabaseErrorSource, PortableDaoErrorBridge.ObjectInvalid));
        }

        long schemaVersionBefore = Volatile.Read(ref _schemaPublishVersion);
        string normalized = sql;
        bool textMayChangeSchema = SqlParser.NormalizeSource(ref normalized, out _) &&
            (DdlParser.IsDdlLeadingKeyword(normalized) || ActionParser.IsMakeTable(normalized));

        ActionOutcome outcome = ActionExecutor.Execute(
            sql,
            this,
            options,
            parameters: null,
            ActionErrorSource.Database,
            cancellationToken: cancellation);

        if (!outcome.Succeeded)
        {
            return new BrowserSqlExecuteResult(
                false,
                0,
                false,
                BrowserSqlVariantBridge.FromSqlFailure(outcome.Failure!, DatabaseErrorSource));
        }

        bool schemaChanged = textMayChangeSchema || Volatile.Read(ref _schemaPublishVersion) != schemaVersionBefore;
        if (schemaChanged)
        {
            ReloadCatalogCore(PageCount);
        }

        return new BrowserSqlExecuteResult(
            true,
            outcome.RecordsAffected,
            outcome.PreservesRecordsAffected,
            null,
            SchemaChanged: schemaChanged);
    }

    public PortableServiceResult<byte[]> ExportPhysicalBytes()
    {
        if (CheckBrokerLoss(DatabaseErrorSource) is { } fault)
        {
            return PortableServiceResult.Fail<byte[]>(fault);
        }
        if (IsClosed)
        {
            return PortableServiceResult.Fail<byte[]>(
                PortableDaoErrorBridge.MakeDaoFailure(3420, DatabaseErrorSource, PortableDaoErrorBridge.ObjectInvalid));
        }

        BrowserPositionedFile file = _reader.CacheSession.File;
        ulong extent;
        try
        {
            extent = file.ExecuteWithMailboxGate(() => file.GetExtent());
        }
        catch (BrowserCohortAbandonedException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return PortableServiceResult.Fail<byte[]>(
                new PortableServiceFailure(PortableHResults.E_FAIL, "BrowserExport.GetExtentFailed", ex.Message, Source: DatabaseErrorSource));
        }

        if (extent > int.MaxValue)
        {
            return PortableServiceResult.Fail<byte[]>(
                new PortableServiceFailure(PortableHResults.E_OUTOFMEMORY, "BrowserExport.ExtentTooLarge", $"File extent {extent} exceeds export buffer limit.", Source: DatabaseErrorSource));
        }

        BrowserMemoryReservation? chunkReservation = null;
        if (_reader.CacheSession.MemoryBudget is { } budget && extent > 0)
        {
            long chunkCharge = Math.Min((long)extent, _d.PageSize);
            BrowserMemoryReservationResult res = budget.TryReserveHost(
                BrowserHostMemoryCategory.ImportExportChunkBuffers,
                chunkCharge,
                "BrowserExport.ChunkBuffer");
            if (!res.Admitted)
            {
                return PortableServiceResult.Fail<byte[]>(
                    new PortableServiceFailure(PortableHResults.E_OUTOFMEMORY, res.RefusalReason ?? "BrowserMemory.HostBudgetExhausted", res.Detail, Source: DatabaseErrorSource));
            }
            chunkReservation = res.Reservation;
        }

        try
        {
            byte[] output = new byte[extent];
            ulong pos = 0;
            while (pos < extent)
            {
                int toRead = (int)Math.Min((ulong)_d.PageSize, extent - pos);
                ulong readOffset = pos;
                TransferReceipt read = file.ExecuteWithMailboxGate(() => file.ReadAt(readOffset, output.AsMemory((int)readOffset, toRead)));
                if (read.Status != TransferStatus.Complete || read.ProvenPrefixBytes != (ulong)toRead)
                {
                    return PortableServiceResult.Fail<byte[]>(
                        new PortableServiceFailure(
                            PortableHResults.E_FAIL,
                            "BrowserExport.TruncatedOrFailedRead",
                            $"Physical export failed at offset {pos} (status={read.Status}, proven={read.ProvenPrefixBytes}/{toRead}).",
                            Source: DatabaseErrorSource));
                }
                pos += (ulong)toRead;
            }
            return PortableServiceResult.Ok(output);
        }
        finally
        {
            chunkReservation?.Dispose();
        }
    }

    public bool HasActiveTransactionParticipation =>
        !ReadOnly && !IsFaulted && Workspace.Depth > 0 && Workspace.OverlayOf(_cache) is not null;

    public void FaultFromBrokerLoss(SupervisorFailureRecord failureRecord)
    {
        Interlocked.CompareExchange(ref _brokerLossFailure, failureRecord, null);
        _workspace.NotifyCacheBrokerLoss(_cache, failureRecord);
        _ = CloseInternal(flushDeferredEdits: false);
    }

    public PortableServiceFailure? Close() => CloseInternal(flushDeferredEdits: true);

    public void Dispose() => _ = Close();

    private PortableServiceFailure? CloseInternal(bool flushDeferredEdits)
    {
        PortableServiceFailure? closeCommitFailure = null;
        if (Interlocked.Exchange(ref _closed, 1) == 0)
        {
            try
            {
                if (flushDeferredEdits && !ReadOnly && !IsFaulted)
                {
                    try
                    {
                        // Flush deferred catalog/delete/TableDef close edits while handle is still open (II-14 §8).
                        (MutationOpen open, string? detail) = Workspace.PublishCloseCommit(_cache);
                        if (open != MutationOpen.None)
                        {
                            closeCommitFailure = BrowserSqlVariantBridge.FromMutationOutcome(null, open, detail, DatabaseErrorSource);
                        }
                    }
                    catch (BrowserCohortAbandonedException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        closeCommitFailure = new PortableServiceFailure(
                            PortableHResults.E_FAIL,
                            "BrowserClose.CloseCommitFailed",
                            ex.Message,
                            Source: DatabaseErrorSource);
                    }
                }
            }
            finally
            {
                if (!ReadOnly)
                {
                    _workspace.UnregisterDatabaseTarget(_cache);
                }

                lock (_gate)
                {
                    foreach (TableEditContext ctx in _editContexts.Values)
                    {
                        ctx.Semantics.Dispose();
                    }
                    _editContexts.Clear();
                    foreach (MutationSemantics retired in _retiredSemantics)
                    {
                        retired.Dispose();
                    }
                    _retiredSemantics.Clear();
                    _openTableCursorCounts.Clear();
                    _tables.Clear();
                }
            }
        }
        return closeCommitFailure;
    }

    private PortableServiceResult<IBrowserQueryWriteCursor> OpenSqlSelectCursor(
        string displaySource,
        string sql,
        short recordsetType,
        ResultKind kind,
        CancellationToken cancellation)
    {
        BrowserMemoryReservation? queryReservation = null;
        BrowserSpillTempStore? spillStore = null;
        BoundSelect? plan = null;
        CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);

        try
        {
            // F-165 joint linear-memory budget accounting for QueryState BEFORE opening the query (T-PLAT-16).
            long reserveBytes = _options.QueryStateReservationBytes
                ?? _options.SqlOrdinaryBudgetBytes
                ?? 4096;
            if (_reader.CacheSession.MemoryBudget is { } budget && reserveBytes > 0)
            {
                BrowserMemoryReservationResult res = budget.TryReserveLinear(
                    BrowserLinearMemoryCategory.QueryState,
                    reserveBytes,
                    $"BrowserSqlSelect({displaySource})");
                if (!res.Admitted)
                {
                    linkedCts.Dispose();
                    return PortableServiceResult.Fail<IBrowserQueryWriteCursor>(
                        new PortableServiceFailure(
                            PortableHResults.E_OUTOFMEMORY,
                            res.RefusalReason ?? "BrowserMemory.LinearBudgetExhausted",
                            res.Detail,
                            Source: DatabaseErrorSource));
                }
                queryReservation = res.Reservation;
            }

            plan = BoundSelect.Prepare(sql, this, out SqlFailure? bindFail);
            if (plan is null)
            {
                queryReservation?.Dispose();
                linkedCts.Dispose();
                return PortableServiceResult.Fail<IBrowserQueryWriteCursor>(
                    BrowserSqlVariantBridge.FromSqlFailure(bindFail!, DatabaseErrorSource));
            }

            SqlExecutionOptions? execOptions = null;
            if (_spillPool is not null || _options.SqlOrdinaryBudgetBytes is not null)
            {
                long ordinaryBytes = _options.SqlOrdinaryBudgetBytes ?? (64 * 1024);
                if (_spillPool is not null)
                {
                    spillStore = new BrowserSpillTempStore(_spillPool, _routeLease.LifecycleSupervisor);
                }
                int maxPoolBackings = _spillPool?.MaxTotalBackings ?? 16;
                int maxDirEntries = maxPoolBackings <= 2 ? 2 : Math.Clamp(maxPoolBackings - 2, 2, 64);
                int maxMergeFanIn = maxPoolBackings <= 2 ? 2 : Math.Clamp(Math.Min(maxDirEntries, maxPoolBackings / 2), 2, 16);
                execOptions = new SqlExecutionOptions
                {
                    Budget = new SqlExecutionBudget(ordinaryBytes, _options.SqlCleanupReserveBytes),
                    TempStore = spillStore,
                    MaxDirectoryEntries = maxDirEntries,
                    MaxMergeFanIn = maxMergeFanIn,
                };
            }

            SelectCursor? cursor = SelectCursor.Open(
                plan,
                this,
                kind,
                parameters: null,
                execOptions,
                out SqlFailure? openFail,
                derived: false,
                cancellationToken: linkedCts.Token);

            if (cursor is null)
            {
                plan.Dispose();
                spillStore?.CancelAndSettle();
                spillStore?.Dispose();
                queryReservation?.Dispose();
                linkedCts.Dispose();
                return PortableServiceResult.Fail<IBrowserQueryWriteCursor>(
                    BrowserSqlVariantBridge.FromSqlFailure(openFail!, DatabaseErrorSource));
            }

            BrowserSqlSelectCursor wrapped = new(
                displaySource,
                recordsetType,
                plan,
                cursor,
                spillStore,
                queryReservation,
                _routeLease.LifecycleSupervisor,
                linkedCts);
            return PortableServiceResult.Ok<IBrowserQueryWriteCursor>(wrapped);
        }
        catch
        {
            plan?.Dispose();
            spillStore?.CancelAndSettle();
            spillStore?.Dispose();
            queryReservation?.Dispose();
            linkedCts.Dispose();
            throw;
        }
    }

    private PortableServiceResult<IBrowserQueryWriteCursor> OpenTableCursor(
        CatalogEntry entry,
        short recordsetType,
        bool readOnlyOption)
    {
        TableDefinition? table = Table(entry.Name);
        if (table is null)
        {
            return PortableServiceResult.Fail<IBrowserQueryWriteCursor>(
                new PortableServiceFailure(PortableHResults.E_FAIL, "BrowserCatalog.TableDefDecodeFailed", $"Cannot decode table '{entry.Name}'.", Source: DatabaseErrorSource));
        }

        TableEditContext? editCtx = EditContext(entry.Name, out string? editFail);
        if (editCtx is null)
        {
            return PortableServiceResult.Fail<IBrowserQueryWriteCursor>(
                new PortableServiceFailure(PortableHResults.E_FAIL, "BrowserTable.EditContextFailed", editFail ?? $"Cannot create EditContext for '{entry.Name}'.", Source: DatabaseErrorSource));
        }

        BrowserMemoryReservation? cursorReservation = null;
        if (_reader.CacheSession.MemoryBudget is { } budget)
        {
            BrowserMemoryReservationResult res = budget.TryReserveLinear(
                BrowserLinearMemoryCategory.QueryState,
                4096,
                $"BrowserWritableTableCursor({entry.Name})");
            if (!res.Admitted)
            {
                return PortableServiceResult.Fail<IBrowserQueryWriteCursor>(
                    new PortableServiceFailure(PortableHResults.E_OUTOFMEMORY, res.RefusalReason ?? "BrowserMemory.LinearBudgetExhausted", res.Detail, Source: DatabaseErrorSource));
            }
            cursorReservation = res.Reservation;
        }

        PageSource dynamicSource = new(_cache, Workspace);
        ulong extent = PageCount;
        PropertyBlob? propBlob = TryReadPropertyBlob(entry);
        bool updatable = !ReadOnly && !readOnlyOption && recordsetType is PortableDaoTypeCatalog.DbOpenTable or PortableDaoTypeCatalog.DbOpenDynaset;

        try
        {
            switch (recordsetType)
            {
                case PortableDaoTypeCatalog.DbOpenTable:
                    {
                        TableCursor? inner = TableCursor.Open(dynamicSource, _d, table, extent, table.FirstPage, out TraversalFailure? fail);
                        if (inner is null)
                        {
                            cursorReservation?.Dispose();
                            return PortableServiceResult.Fail<IBrowserQueryWriteCursor>(
                                new PortableServiceFailure(PortableHResults.E_FAIL, "BrowserTable.CursorOpenFailed", fail?.Predicate ?? $"Failed to open TableCursor on '{entry.Name}'.", Source: DatabaseErrorSource));
                        }
                        TrackTableCursorOpen(entry.Name);
                        BrowserWritableTableCursor wrapped = new(
                            entry.Name,
                            recordsetType,
                            table,
                            propBlob,
                            editCtx,
                            Workspace,
                            inner,
                            populationCursor: null,
                            updatable,
                            _reader.Profile.IsAce,
                            cursorReservation,
                            _routeLease.LifecycleSupervisor,
                            CloneWritableCursor,
                            ReopenTableCursor,
                            () => TrackTableCursorClosed(entry.Name));
                        return PortableServiceResult.Ok<IBrowserQueryWriteCursor>(wrapped);
                    }

                case PortableDaoTypeCatalog.DbOpenDynaset:
                case PortableDaoTypeCatalog.DbOpenSnapshot:
                case PortableDaoTypeCatalog.DbOpenForwardOnly:
                    {
                        bool forwardOnly = recordsetType == PortableDaoTypeCatalog.DbOpenForwardOnly;
                        bool snapshot = recordsetType == PortableDaoTypeCatalog.DbOpenSnapshot;
                        PopulationCursor? inner = PopulationCursor.Open(
                            dynamicSource,
                            _d,
                            table,
                            extent,
                            forwardOnly,
                            out TraversalFailure? fail,
                            snapshot: snapshot);
                        if (inner is null)
                        {
                            cursorReservation?.Dispose();
                            return PortableServiceResult.Fail<IBrowserQueryWriteCursor>(
                                new PortableServiceFailure(PortableHResults.E_FAIL, "BrowserTable.PopulationCursorOpenFailed", fail?.Predicate ?? $"Failed to open PopulationCursor on '{entry.Name}'.", Source: DatabaseErrorSource));
                        }
                        TrackTableCursorOpen(entry.Name);
                        BrowserWritableTableCursor wrapped = new(
                            entry.Name,
                            recordsetType,
                            table,
                            propBlob,
                            editCtx,
                            Workspace,
                            tableCursor: null,
                            inner,
                            updatable,
                            _reader.Profile.IsAce,
                            cursorReservation,
                            _routeLease.LifecycleSupervisor,
                            CloneWritableCursor,
                            onClosed: () => TrackTableCursorClosed(entry.Name));
                        return PortableServiceResult.Ok<IBrowserQueryWriteCursor>(wrapped);
                    }

                default:
                    cursorReservation?.Dispose();
                    return PortableServiceResult.Fail<IBrowserQueryWriteCursor>(
                        PortableDaoErrorBridge.MakeDaoFailure(3001, DatabaseErrorSource, PortableDaoErrorBridge.InvalidArgument));
            }
        }
        catch
        {
            cursorReservation?.Dispose();
            throw;
        }
    }

    private PortableServiceResult<IBrowserQueryWriteCursor> CloneWritableCursor(BrowserWritableTableCursor source)
    {
        CatalogEntry? entry = _catalog.LocalTables(_d).FirstOrDefault(e => NamesEqual(e.Name, source.SourceName));
        if (entry is null || source.UnderlyingTable is not { } table)
        {
            return PortableServiceResult.Fail<IBrowserQueryWriteCursor>(
                PortableDaoErrorBridge.MakeDaoFailure(3420, "DAO.Recordset", PortableDaoErrorBridge.ObjectInvalid));
        }
        TableEditContext? editCtx = EditContext(entry.Name, out _);
        if (editCtx is null)
        {
            return PortableServiceResult.Fail<IBrowserQueryWriteCursor>(
                PortableDaoErrorBridge.MakeDaoFailure(3420, "DAO.Recordset", PortableDaoErrorBridge.ObjectInvalid));
        }

        BrowserMemoryReservation? cloneReservation = null;
        if (_reader.CacheSession.MemoryBudget is { } budget)
        {
            BrowserMemoryReservationResult res = budget.TryReserveLinear(
                BrowserLinearMemoryCategory.QueryState,
                4096,
                $"BrowserWritableTableCursor.Clone({entry.Name})");
            if (!res.Admitted)
            {
                return PortableServiceResult.Fail<IBrowserQueryWriteCursor>(
                    new PortableServiceFailure(PortableHResults.E_OUTOFMEMORY, res.RefusalReason ?? "BrowserMemory.LinearBudgetExhausted", res.Detail, Source: "DAO.Recordset"));
            }
            cloneReservation = res.Reservation;
        }

        PropertyBlob? propBlob = TryReadPropertyBlob(entry);
        if (source.InnerTableCursor is { } tc)
        {
            TableCursor? cloned = tc.Clone(out TraversalFailure? fail, new PageSource(_cache, Workspace), PageCount);
            if (cloned is null)
            {
                cloneReservation?.Dispose();
                return PortableServiceResult.Fail<IBrowserQueryWriteCursor>(
                    new PortableServiceFailure(PortableHResults.E_FAIL, "BrowserTable.CloneFailed", fail?.Predicate ?? "Clone failed.", Source: "DAO.Recordset"));
            }
            TrackTableCursorOpen(entry.Name);
            return PortableServiceResult.Ok<IBrowserQueryWriteCursor>(new BrowserWritableTableCursor(
                source.SourceName,
                source.RecordsetType,
                table,
                propBlob,
                editCtx,
                Workspace,
                cloned,
                populationCursor: null,
                source.Updatable,
                _reader.Profile.IsAce,
                cursorReservation: cloneReservation,
                _routeLease.LifecycleSupervisor,
                CloneWritableCursor,
                ReopenTableCursor,
                () => TrackTableCursorClosed(entry.Name)));
        }
        else if (source.InnerPopulationCursor is { } pc)
        {
            PopulationCursor? cloned = pc.Clone();
            if (cloned is null)
            {
                cloneReservation?.Dispose();
                return PortableServiceResult.Fail<IBrowserQueryWriteCursor>(
                    PortableDaoErrorBridge.MakeDaoFailure(3219, "DAO.Recordset", PortableDaoErrorBridge.InvalidOperation));
            }
            TrackTableCursorOpen(entry.Name);
            return PortableServiceResult.Ok<IBrowserQueryWriteCursor>(new BrowserWritableTableCursor(
                source.SourceName,
                source.RecordsetType,
                table,
                propBlob,
                editCtx,
                Workspace,
                tableCursor: null,
                cloned,
                source.Updatable,
                _reader.Profile.IsAce,
                cursorReservation: cloneReservation,
                _routeLease.LifecycleSupervisor,
                CloneWritableCursor,
                onClosed: () => TrackTableCursorClosed(entry.Name)));
        }

        cloneReservation?.Dispose();
        return PortableServiceResult.Fail<IBrowserQueryWriteCursor>(
            PortableDaoErrorBridge.MakeDaoFailure(3219, "DAO.Recordset", PortableDaoErrorBridge.InvalidOperation));
    }

    private TableCursor? ReopenTableCursor(TableDefinition table) =>
        TableCursor.Open(new PageSource(_cache, Workspace), _d, table, PageCount, table.FirstPage, out _);

    private void ReloadCatalogCore(ulong extent)
    {
        PrivateOverlay? overlay = Workspace.OverlayOf(_cache);
        lock (_gate)
        {
            _tables.Clear();
            // Retain retired MutationSemantics until CloseInternal so open EditFrames/cursors never dereference
            // disposed native compiled expressions/BSTRs across CommitTrans, Rollback, or DDL (mirrors Database.cs).
            foreach (TableEditContext ctx in _editContexts.Values)
            {
                _retiredSemantics.Add(ctx.Semantics);
            }
            _editContexts.Clear();
        }

        if (CatalogBootstrap.Open(_cache, _d, extent, out _, readProperties: true, overlay: overlay) is { } freshCatalog)
        {
            _catalog = freshCatalog;
        }
        _queries = QueryCatalog.Read(_cache, _d, _catalog, extent, out _, overlay);
        _relationships = RelationshipCatalog.Read(_cache, _d, _catalog, extent, out _, overlay) ?? [];
        _checkConstraints = CheckConstraintCatalog.Read(_cache, _d, _catalog, extent, out _, overlay) ?? [];
        _relationshipContext = new CatalogRelationshipContext(_cache, _d, _relationships, extent, name => EditContext(name, out _));
    }

    private TableDefinition? DecodeTableDefinitionCore(CatalogEntry entry, out string? failure)
    {
        var source = new PageSource(_cache, Workspace.OverlayOf(_cache));
        TableDefSegmentView? seg = TableDefSegmentView.Open(
            (uint)entry.Id,
            p => source.Pin(p).Pin is { } pin ? CopyPin(pin) : null,
            _d,
            64,
            out failure);
        if (seg is null)
        {
            return null;
        }
        TableDefinition? table = TableDefDecoder.Decode(seg, (uint)entry.Id, _d, out failure);
        if (table is not null && entry.Properties is { Length: > 0 } rawProps && PropertyBlob.Read(rawProps, out _) is { } blob)
        {
            table = ScalarCodecs.BindCalculatedResults(table, blob, _d.Payload);
        }
        return table;
    }

    private PortableServiceFailure? CheckBrokerLoss(string source)
    {
        if (Volatile.Read(ref _brokerLossFailure) is { } local)
        {
            string code = local.SelectedExit == BrowserFailureExitKind.ReturnError
                ? "BrowserRead.BrokerLossReturnError"
                : "BrowserRead.BrokerCohortAbandoned";
            return new PortableServiceFailure(PortableHResults.E_FAIL, code, local.Detail, Source: source);
        }
        return BrowserSqlVariantBridge.CreateBrokerLossFailure(_routeLease.LifecycleSupervisor, source);
    }

    private static ReadOnlyMemory<byte> CopyPin(PagePin pin)
    {
        using (pin)
        {
            return pin.Bytes.ToArray();
        }
    }
}
