using System.Text;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Storage;
using CalcDb.Storage.Browser;

namespace CalcDb.Isam.Browser;

/// <summary>Typed failure classification for browser reader-cursor and catalog operations (W-04/browser-reader-cursor, II-14, II-16 §24).</summary>
public enum BrowserReaderFailureKind
{
    None,
    DomainValidationFailed,
    SessionClosed,
    SessionRevoked,
    MemoryBudgetExhausted,
    LinearMemoryViewInvalid,
    OffsetOutOfRange,
    HeaderRefused,
    NotPlaintext,
    FormatMalformed,
    CatalogMalformed,
    TableNotFound,
    CursorFailure,
    IndexRefusal,
    CloseRefused,
    Cancelled,
    NotModelled,
}

/// <summary>Structured failure returned by browser reader/cursor/catalog operations without throwing invented ACE errors.</summary>
public sealed record BrowserReaderFailure(
    BrowserReaderFailureKind Kind,
    string Code,
    string Detail,
    CursorFailure? CursorFailure = null,
    IndexRefusal? IndexRefusal = null,
    ProfileRefusal? ProfileRefusal = null,
    BrowserLoadFailureKind? StorageFailure = null)
{
    public override string ToString() => $"{Kind} ({Code}): {Detail}";
}

/// <summary>
/// Domain and budget binding options for a browser reader/cursor session (<c>W-04/browser-reader-cursor</c>,
/// <c>W-02/portable-domain</c>, II-14 §§1–12, T-PLAT-01/04/15/16).
/// </summary>
public sealed record BrowserReaderDomainOptions
{
    /// <summary>Target Automation ABI declaration validated against <see cref="TargetDeclarations.Wasm32Ilp32"/> (T-PLAT-01).</summary>
    public TargetDeclaration TargetDeclaration { get; init; } = TargetDeclarations.Wasm32Ilp32;

    /// <summary>Browser worker/supervisor/broker execution profile validated by <see cref="ExecutionModelPolicy"/> (F-160).</summary>
    public required BrowserExecutionProfile ExecutionProfile { get; init; }

    /// <summary>Granular storage capability descriptor validated for <see cref="StorageOperationKind.PositionedRead"/> (II-14 §3).</summary>
    public required StorageProfileDescriptor StorageProfile { get; init; }

    /// <summary>Optional immutable active deployment binding from <see cref="PortableDomainBootstrapper"/> (F-158).</summary>
    public ActiveDeploymentBinding? ActiveBinding { get; init; }

    /// <summary>Optional participant domain context checked via <see cref="DomainPointerGuard"/> when <see cref="ActiveBinding"/> is bound.</summary>
    public DomainParticipantContext? ParticipantContext { get; init; }

    /// <summary>Linear-memory <see cref="BrowserLinearMemoryCategory.QueryState"/> charge per open cursor, released on cursor Close/Dispose (T-PLAT-16).</summary>
    public long CursorStateReservationBytes { get; init; } = 4096;

    /// <summary>Linear-memory <see cref="BrowserLinearMemoryCategory.QueryState"/> charge for index key scratch when an index is active (T-PLAT-16).</summary>
    public long IndexScratchReservationBytes { get; init; } = 1024;

    /// <summary>Transient read-buffer charge for scalar/row reads when a <see cref="BrowserMemoryBudget"/> is attached (T-PLAT-16).</summary>
    public long ReadBufferReservationBytes { get; init; } = 256;

    /// <summary>Maximum long-value payload admitted for a single Memo/OLE read (capped by budget when attached).</summary>
    public long MaxLongValueBytes { get; init; } = FieldDecoder.DefaultLongValueBudget;

    /// <summary>Maximum permitted file extent in bytes (defaults to Jet 4 / ACE 2 GiB limit; rejects <c>0x1_0000_0000</c>; T-PLAT-15).</summary>
    public ulong MaximumFileExtent { get; init; } = BrowserReceiptTranslator.DefaultFormatExtentLimit;

    /// <summary>Validate that <see cref="BrowserFileSession.Route"/> matches <see cref="BrowserExecutionProfile.DefaultDatabaseRoute"/>.</summary>
    public bool ValidateRouteCompatibility { get; init; } = true;

    /// <summary>
    /// Construct an honest, route-matched W-02/portable-domain binding for <paramref name="cacheSession"/> without
    /// claiming live browser runtime observation (<see cref="BrowserVerificationOrigin.ConstructedModel"/>).
    /// </summary>
    public static BrowserReaderDomainOptions ForSession(
        BrowserReadCacheSession cacheSession,
        ActiveDeploymentBinding? activeBinding = null,
        DomainParticipantContext? participantContext = null,
        string callerWorkerId = "caller-worker-1",
        string lifecycleSupervisorId = "window-supervisor",
        string storageBrokerId = "storage-broker-1")
    {
        ArgumentNullException.ThrowIfNull(cacheSession);

        if (activeBinding is not null)
        {
            return new BrowserReaderDomainOptions
            {
                TargetDeclaration = activeBinding.TargetDeclaration,
                ExecutionProfile = activeBinding.ExecutionProfile,
                StorageProfile = activeBinding.StorageProfile,
                ActiveBinding = activeBinding,
                ParticipantContext = participantContext ?? DomainParticipantContext.FromBinding(activeBinding),
            };
        }

        BrowserFileSession fileSession = cacheSession.File.Session;
        StorageRouteKind mappedRoute = MapRoute(fileSession.Route);
        bool prestaged = fileSession.Route == BrowserRouteKind.PrestagedDirectOnly
            || fileSession.AdmissionProfile == BrowserAdmissionProfile.PrestagedFallbackNoSab;

        BrowserExecutionProfile execProfile = new()
        {
            CallerWorkerId = callerWorkerId,
            LifecycleSupervisorId = lifecycleSupervisorId,
            StorageBrokerId = prestaged ? null : storageBrokerId,
            StorageBrokerCanInvokeRuntime = false,
            SuspensionPolicy = SuspensionPolicy.BlockedCallerLocal,
            IsPrestagedOnly = prestaged,
            DefaultDatabaseRoute = mappedRoute,
        };

        LockAdmissionSemantics lockAdmission = fileSession.AdmissionProfile switch
        {
            BrowserAdmissionProfile.QualifiedNativeReaders => LockAdmissionSemantics.CooperatingHostWebLockWithNativeReadOnly,
            BrowserAdmissionProfile.CooperatingReaderFallback => LockAdmissionSemantics.CooperatingHostWebLockOnly,
            _ => LockAdmissionSemantics.BrowserExclusiveSyncHandle,
        };

        IncarnationIdentitySemantics identitySemantics = fileSession.Binding.IsSameEntryLocatorOnly
            ? IncarnationIdentitySemantics.LocatorOnlyUnqualified
            : IncarnationIdentitySemantics.CanonicalEntryKeyAndSessionIncarnation;

        StorageProfileDescriptor storageProfile = new()
        {
            RouteKind = mappedRoute,
            ByteTransfers = fileSession.EffectiveRights == BrowserAccessRights.ReadOnly
                ? ByteTransferSemantics.PositionedReadOnly
                : (fileSession.FaultProfile.QualifiedExactWritePrefix
                    ? ByteTransferSemantics.PositionedReadWriteWithProvedPrefix
                    : ByteTransferSemantics.PositionedReadWriteConservative),
            LockAdmission = lockAdmission,
            IncarnationIdentity = identitySemantics,
            Enumeration = prestaged
                ? NamespaceEnumerationSemantics.FixedPrestagedSetOnly
                : NamespaceEnumerationSemantics.DynamicNamespaceEnumeration,
            Updates = fileSession.EffectiveRights == BrowserAccessRights.ReadOnly
                ? UpdateMutationSemantics.ReadOnly
                : UpdateMutationSemantics.InPlacePositionedWrite,
            TransactionScope = TransactionScopeSemantics.SingleDomainLocalLockersOnly,
            ObservedDurability = ObservedDurabilitySemantics.CloseDoesNotFlush,
            SupportsTruncate = fileSession.EffectiveRights != BrowserAccessRights.ReadOnly,
            EvidenceProvenance = fileSession.FaultProfile.EvidenceProvenance,
        };

        return new BrowserReaderDomainOptions
        {
            TargetDeclaration = TargetDeclarations.Wasm32Ilp32,
            ExecutionProfile = execProfile,
            StorageProfile = storageProfile,
            ParticipantContext = participantContext,
        };
    }

    internal static StorageRouteKind MapRoute(BrowserRouteKind route) => route switch
    {
        BrowserRouteKind.DirectPreparedHandle => StorageRouteKind.DirectPreparedHandle,
        BrowserRouteKind.BrokerOwnedHandle => StorageRouteKind.BrokerOwnedHandle,
        BrowserRouteKind.PrestagedDirectOnly => StorageRouteKind.PrestagedDirectOnly,
        _ => throw new ArgumentOutOfRangeException(nameof(route), route, null),
    };
}

/// <summary>Outcome of validating a <see cref="BrowserReaderDomainOptions"/> binding against W-02/portable-domain rules.</summary>
public sealed record BrowserReaderDomainValidationResult(bool IsValid, BrowserReaderFailure? Failure)
{
    public static BrowserReaderDomainValidationResult Valid { get; } = new(true, null);

    public static BrowserReaderDomainValidationResult Refuse(string code, string detail) =>
        new(false, new BrowserReaderFailure(BrowserReaderFailureKind.DomainValidationFailed, code, detail));
}

/// <summary>
/// Validates <c>W-02/portable-domain</c> compatibility before any browser reader or cursor decodes pages
/// (II-14 §§1–4, 9–10; T-PLAT-01/02/04/15/16).
/// </summary>
public static class BrowserReaderDomainValidator
{
    public static BrowserReaderDomainValidationResult Validate(
        BrowserReadCacheSession cacheSession,
        BrowserReaderDomainOptions options)
    {
        ArgumentNullException.ThrowIfNull(cacheSession);
        ArgumentNullException.ThrowIfNull(options);

        if (options.CursorStateReservationBytes < 0 ||
            options.IndexScratchReservationBytes < 0 ||
            options.ReadBufferReservationBytes < 0 ||
            options.MaxLongValueBytes <= 0)
        {
            return BrowserReaderDomainValidationResult.Refuse(
                "BrowserDomain.InvalidBudgetOptions",
                "CursorStateReservationBytes, IndexScratchReservationBytes, and ReadBufferReservationBytes must be non-negative, and MaxLongValueBytes must be positive.");
        }

        // 1. Validate wasm32 ILP32 target declaration compatibility (T-PLAT-01, II-14 §1).
        TargetCompatibilityResult abi = TargetDeclarationValidator.ValidateCompatibility(
            TargetDeclarations.Wasm32Ilp32,
            options.TargetDeclaration);
        if (!abi.IsCompatible)
        {
            TargetDeclarationMismatch first = abi.Mismatches[0];
            return BrowserReaderDomainValidationResult.Refuse(
                "BrowserDomain.TargetAbiMismatch",
                $"TargetDeclaration '{options.TargetDeclaration.Target}' is incompatible with wasm32-ilp32 ({first.Field}: expected '{first.Expected}', actual '{first.Actual}').");
        }

        // 2. Validate F-160 execution profile & storage profile (blocks JSPI, broker-invoking-runtime, unlabelled prestaged).
        ExecutionPolicyValidationResult execCheck = ExecutionModelPolicy.ValidateProfile(
            options.ExecutionProfile,
            options.StorageProfile);
        if (!execCheck.IsAdmitted)
        {
            return BrowserReaderDomainValidationResult.Refuse(
                execCheck.RefusalCode ?? "BrowserDomain.ExecutionPolicyRefused",
                execCheck.Detail);
        }

        // 3. Validate positioned-read capability on the storage descriptor (II-14 §3).
        StorageOperationAdmission readAdmission = options.StorageProfile.EvaluateOperation(StorageOperationKind.PositionedRead);
        if (!readAdmission.IsAdmitted)
        {
            return BrowserReaderDomainValidationResult.Refuse(
                readAdmission.RefusalReason ?? "BrowserDomain.PositionedReadRefused",
                readAdmission.Detail);
        }

        // 4. Reject readwrite-unsafe handle mode unconditionally (II-14 §9).
        EntryBinding entryBinding = cacheSession.File.Session.Binding;
        BrowserAdmissionDecision handleMode = BrowserAdmissionPolicy.ValidateRequestedHandleMode(
            entryBinding.HandleModeRequested,
            entryBinding.HandleModeEffective);
        if (!handleMode.IsAdmitted)
        {
            return BrowserReaderDomainValidationResult.Refuse(
                handleMode.RefusalReason ?? "NotModelled.ReadWriteUnsafeSelection",
                handleMode.Detail);
        }

        // 5. Enforce route agreement between the live BrowserFileSession and the declared ExecutionProfile.
        if (options.ValidateRouteCompatibility)
        {
            StorageRouteKind sessionRoute = BrowserReaderDomainOptions.MapRoute(cacheSession.File.Session.Route);
            if (options.ExecutionProfile.DefaultDatabaseRoute != sessionRoute)
            {
                return BrowserReaderDomainValidationResult.Refuse(
                    "BrowserDomain.SessionRouteMismatch",
                    $"Live BrowserFileSession route {cacheSession.File.Session.Route} does not match ExecutionProfile.DefaultDatabaseRoute {options.ExecutionProfile.DefaultDatabaseRoute}.");
            }
        }

        // 6. If an ActiveDeploymentBinding is provided, verify Wasm32Browser target + DomainPointerGuard consistency (T-PLAT-01/02).
        if (options.ActiveBinding is { } binding)
        {
            if (binding.TargetKind != DeploymentTargetKind.Wasm32Browser)
            {
                return BrowserReaderDomainValidationResult.Refuse(
                    "BrowserDomain.DeploymentTargetMismatch",
                    $"Browser reader requires DeploymentTargetKind.Wasm32Browser, not {binding.TargetKind}.");
            }

            TargetCompatibilityResult bindingAbi = TargetDeclarationValidator.ValidateCompatibility(
                TargetDeclarations.Wasm32Ilp32,
                binding.TargetDeclaration);
            if (!bindingAbi.IsCompatible)
            {
                TargetDeclarationMismatch first = bindingAbi.Mismatches[0];
                return BrowserReaderDomainValidationResult.Refuse(
                    "BrowserDomain.BindingTargetAbiMismatch",
                    $"ActiveDeploymentBinding target '{binding.TargetDeclaration.Target}' is incompatible with wasm32-ilp32 ({first.Field}).");
            }

            DomainParticipantContext bindingContext = DomainParticipantContext.FromBinding(binding);
            DomainParticipantContext callerContext = options.ParticipantContext ?? bindingContext;
            DomainTransferResult pointerCheck = DomainPointerGuard.ValidateDirectPointerTransfer(
                callerContext,
                bindingContext,
                rawPointerAddress: 0x1000,
                resourceKind: "BrowserReaderCursor",
                sourceTarget: options.TargetDeclaration,
                targetTarget: binding.TargetDeclaration);
            if (!pointerCheck.IsAdmitted)
            {
                return BrowserReaderDomainValidationResult.Refuse(
                    pointerCheck.Refusal?.Code ?? "BrowserDomain.DomainTransferRefused",
                    pointerCheck.Refusal?.Message ?? "Participant domain does not match ActiveDeploymentBinding.");
            }
        }

        return BrowserReaderDomainValidationResult.Valid;
    }
}

/// <summary>
/// Disposable owned-value lease charging <see cref="BrowserLinearMemoryCategory.OwnedValues"/> in
/// <see cref="BrowserMemoryBudget"/> while a caller retains materialized field bytes/strings alongside resident
/// page images and mailbox buffers (II-14 §10, T-PLAT-16).
/// </summary>
public sealed class BrowserOwnedValueLease : IDisposable
{
    private readonly BrowserMemoryReservation? _reservation;
    private int _disposed;

    internal BrowserOwnedValueLease(NativeValue value, long chargedBytes, BrowserMemoryReservation? reservation)
    {
        Value = value;
        ChargedBytes = chargedBytes;
        _reservation = reservation;
    }

    public NativeValue Value { get; }

    public long ChargedBytes { get; }

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>Estimate linear-memory owned-value footprint using wasm32 ILP32 VARIANT/BSTR layout rules (II-14 §§1, 10).</summary>
    public static long EstimateOwnedValueBytes(in NativeValue value)
    {
        int variantSize = TargetDeclarations.Wasm32Ilp32.Variant.Size; // 16 bytes
        int bstrOverhead = TargetDeclarations.Wasm32Ilp32.Bstr.LengthPrefixSize + TargetDeclarations.Wasm32Ilp32.Bstr.TerminatorSize; // 6 bytes
        return value.Kind switch
        {
            NativeKind.Text => variantSize + bstrOverhead + ((long)(value.Text?.Length ?? 0) * 2),
            NativeKind.Binary or NativeKind.LongBinary or NativeKind.Guid or NativeKind.ExtendedDateTime =>
                variantSize + (value.Bytes?.Length ?? 0),
            _ => variantSize,
        };
    }

    /// <summary>Encode a <see cref="NativeValue"/> into deterministic little-endian bytes for checked linear-memory transfer tests (T-PLAT-15).</summary>
    internal static byte[] EncodeTransferPayload(in NativeValue value) => value.Kind switch
    {
        NativeKind.Null => [],
        NativeKind.Boolean => [value.Boolean ? (byte)0xFF : (byte)0x00],
        NativeKind.Byte => [(byte)value.Integer],
        NativeKind.Integer => BitConverter.GetBytes((short)value.Integer),
        NativeKind.Long => BitConverter.GetBytes((int)value.Integer),
        NativeKind.Currency or NativeKind.BigInt => BitConverter.GetBytes(value.Integer),
        NativeKind.Single => BitConverter.GetBytes((uint)value.Bits),
        NativeKind.Double or NativeKind.DateTime => BitConverter.GetBytes(value.Bits),
        NativeKind.Text => Encoding.Unicode.GetBytes(value.Text ?? string.Empty),
        NativeKind.Binary or NativeKind.LongBinary or NativeKind.Guid or NativeKind.ExtendedDateTime =>
            value.Bytes is { } b ? [.. b] : [],
        NativeKind.Decimal => EncodeDecimalPayload(value),
        _ => [],
    };

    private static byte[] EncodeDecimalPayload(in NativeValue value)
    {
        byte[] buf = new byte[16];
        buf[2] = value.Scale;
        buf[3] = value.Boolean ? TargetDeclarations.Wasm32Ilp32.Decimal.NegativeSign : (byte)0;
        UInt128 mag = value.Decimal.Magnitude;
        uint hi = (uint)(mag >> 64);
        ulong lo = (ulong)mag;
        BitConverter.GetBytes(hi).CopyTo(buf, 4);
        BitConverter.GetBytes(lo).CopyTo(buf, 8);
        return buf;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _reservation?.Dispose();
        }
    }
}

/// <summary>Maps storage, cursor, index, and traversal errors into typed <see cref="BrowserReaderFailure"/> values without using stale failure details.</summary>
public static class BrowserReaderFailureClassifier
{
    public static BrowserReaderFailure? CheckSessionActive(BrowserReadCacheSession cacheSession, bool localClosed)
    {
        if (localClosed || cacheSession.IsClosed || cacheSession.File.Session.IsClosed || cacheSession.File.Session.IsClosing)
        {
            return new BrowserReaderFailure(
                BrowserReaderFailureKind.SessionClosed,
                "BrowserReader.SessionClosed",
                "Browser reader session is closing or closed; post-close operations are refused (II-14 §8).");
        }

        if (cacheSession.File.Session.IsRevoked)
        {
            return new BrowserReaderFailure(
                BrowserReaderFailureKind.SessionRevoked,
                "BrowserReader.SessionRevoked",
                $"Browser reader session was revoked ({cacheSession.File.Session.RevocationReason ?? "SessionRevoked"}).");
        }

        if (cacheSession.File.Session.Lease is { IsHeld: false })
        {
            return new BrowserReaderFailure(
                BrowserReaderFailureKind.SessionRevoked,
                "BrowserReader.LeaseExpiredOrReleased",
                "Browser session lease was released or expired; reload and navigation are refused (II-14 §9).");
        }

        if (cacheSession.File.Session.Route == BrowserRouteKind.BrokerOwnedHandle &&
            cacheSession.LinearMemory is { } linear &&
            !linear.CanCrossAsyncBoundary(out string? viewRefusal))
        {
            return new BrowserReaderFailure(
                BrowserReaderFailureKind.LinearMemoryViewInvalid,
                viewRefusal ?? "WasmMemory.LiveViewHeldAcrossAsyncBoundary",
                "Cannot perform broker-backed cursor/storage operation while a live LinearMemoryViewGuard view is held (II-14 §10, T-PLAT-15).");
        }

        return null;
    }

    public static bool HasNewStorageFailure(BrowserReadCacheSession cacheSession, long failedCallsBefore, long cancelledCallsBefore) =>
        cacheSession.Crossings.FailedCalls > failedCallsBefore || cacheSession.Crossings.CancelledCalls > cancelledCallsBefore;

    public static BrowserReaderFailure FromStorageFailureIfNew(
        BrowserReadCacheSession cacheSession,
        long failedCallsBefore,
        BrowserReaderFailureKind fallbackKind,
        string fallbackCode,
        string fallbackDetail,
        CursorFailure? cursorFailure = null,
        IndexRefusal? indexRefusal = null,
        long cancelledCallsBefore = long.MaxValue)
    {
        if (HasNewStorageFailure(cacheSession, failedCallsBefore, cancelledCallsBefore) &&
            cacheSession.Source.LastFailureDetail is { } loadDetail &&
            loadDetail.FailureKind != BrowserLoadFailureKind.None)
        {
            BrowserReaderFailureKind kind = loadDetail.FailureKind switch
            {
                BrowserLoadFailureKind.MemoryBudgetExhausted => BrowserReaderFailureKind.MemoryBudgetExhausted,
                BrowserLoadFailureKind.LinearMemoryViewInvalid => BrowserReaderFailureKind.LinearMemoryViewInvalid,
                BrowserLoadFailureKind.RangeRefused or BrowserLoadFailureKind.BeyondExtent => BrowserReaderFailureKind.OffsetOutOfRange,
                BrowserLoadFailureKind.SessionClosed => BrowserReaderFailureKind.SessionClosed,
                BrowserLoadFailureKind.Cancelled => BrowserReaderFailureKind.Cancelled,
                BrowserLoadFailureKind.SessionRevoked
                    or BrowserLoadFailureKind.LeaseExpiredOrReleased
                    or BrowserLoadFailureKind.StaleFileSource
                    or BrowserLoadFailureKind.BrokerCohortAbandoned
                    or BrowserLoadFailureKind.BrokerLossReturnError
                    or BrowserLoadFailureKind.BrokerProtocolFailure => BrowserReaderFailureKind.SessionRevoked,
                _ => fallbackKind,
            };
            return new BrowserReaderFailure(
                kind,
                loadDetail.RefusalReason ?? $"BrowserRead.{loadDetail.FailureKind}",
                fallbackDetail,
                CursorFailure: cursorFailure,
                IndexRefusal: indexRefusal,
                StorageFailure: loadDetail.FailureKind);
        }

        return new BrowserReaderFailure(
            fallbackKind,
            fallbackCode,
            fallbackDetail,
            CursorFailure: cursorFailure,
            IndexRefusal: indexRefusal);
    }

    public static BrowserReaderFailure FromCursorFailure(
        BrowserReadCacheSession cacheSession,
        long failedCallsBefore,
        CursorFailure failure,
        string? detail,
        long cancelledCallsBefore = long.MaxValue)
    {
        if (failure == CursorFailure.Storage)
        {
            return FromStorageFailureIfNew(
                cacheSession,
                failedCallsBefore,
                BrowserReaderFailureKind.FormatMalformed,
                "BrowserCursor.StorageOrFormatFailure",
                detail ?? "Cursor storage or format failure.",
                cursorFailure: failure,
                cancelledCallsBefore: cancelledCallsBefore);
        }

        return new BrowserReaderFailure(
            BrowserReaderFailureKind.CursorFailure,
            $"BrowserCursor.{failure}",
            detail ?? $"Cursor failure: {failure}.",
            CursorFailure: failure);
    }

    public static BrowserReaderFailure FromIndexRefusal(
        BrowserReadCacheSession cacheSession,
        long failedCallsBefore,
        IndexRefusal refusal,
        string? detail,
        long cancelledCallsBefore = long.MaxValue)
    {
        if (refusal == IndexRefusal.Storage)
        {
            return FromStorageFailureIfNew(
                cacheSession,
                failedCallsBefore,
                BrowserReaderFailureKind.FormatMalformed,
                "BrowserIndex.StorageOrFormatFailure",
                detail ?? "Index traversal storage or format failure.",
                indexRefusal: refusal,
                cancelledCallsBefore: cancelledCallsBefore);
        }

        BrowserReaderFailureKind kind = refusal == IndexRefusal.SortOrderNotModelled
            ? BrowserReaderFailureKind.NotModelled
            : BrowserReaderFailureKind.IndexRefusal;
        string code = refusal == IndexRefusal.SortOrderNotModelled
            ? "NotModelled.SortOrder"
            : $"BrowserIndex.{refusal}";
        return new BrowserReaderFailure(
            kind,
            code,
            detail ?? $"Index refusal: {refusal}.",
            IndexRefusal: refusal);
    }
}
