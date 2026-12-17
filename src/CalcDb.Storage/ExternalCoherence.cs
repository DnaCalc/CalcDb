using System.Buffers.Binary;

namespace CalcDb.Storage;

/// <summary>
/// Which native handle namespace a byte-range lock targets (II-09 §7): the same offset in the database file and in the
/// companion lock file names two distinct resources.
/// </summary>
public enum NativeResourceNamespace : byte
{
    DatabaseFile,
    LockFile,
}

/// <summary>The Windows/native range lock mode requested or granted (II-09 §7).</summary>
public enum NativeLockMode : byte
{
    Shared,
    Exclusive,
}

/// <summary>Whether a native range request fails immediately on conflict or waits for completion.</summary>
public enum NativeWaitIntent : byte
{
    Immediate,
    Wait,
}

/// <summary>Terminal or in-flight state of one <see cref="NativeRangeRequest"/> (II-09 §7).</summary>
public enum NativeRangeOutcome : byte
{
    Reserved,
    Submitted,
    Pending,
    Granted,
    Failed,
    Aborted,
}

/// <summary>Release lifecycle of one owned <see cref="NativeGrant"/> (II-09 §§7–9).</summary>
public enum NativeGrantReleaseState : byte
{
    Active,
    Releasing,
    Released,
    ReleaseFailedRetained,
    Transferred,
}

/// <summary>
/// Checked 64-bit unsigned range arithmetic and 32-bit word splitting for native byte-range requests (II-09 §7, F-70).
/// Supports offsets beyond physical EOF without truncating 32-bit low-word wraps.
/// </summary>
public static class NativeRangeAddress
{
    /// <summary>Compute the exclusive end <c>offset + length</c> using checked 64-bit unsigned arithmetic.</summary>
    public static bool TryComputeEnd(ulong offset, ulong length, out ulong end)
    {
        if (length == 0 || offset > ulong.MaxValue - length)
        {
            end = 0;
            return false;
        }
        end = offset + length;
        return true;
    }

    /// <summary>Split a 64-bit unsigned offset or length into explicit 32-bit low and high words (F-70).</summary>
    public static void SplitWords(ulong value, out uint low, out uint high)
    {
        low = unchecked((uint)value);
        high = unchecked((uint)(value >> 32));
    }
}

/// <summary>
/// One native byte-range lock request retaining exact request identity across pending/cancel races (II-09 §§7–8).
/// Never carries a movable page pointer.
/// </summary>
public sealed class NativeRangeRequest
{
    public required ulong RequestId { get; init; }

    public required ulong Generation { get; init; }

    public required LockerId LogicalOwnerId { get; init; }

    public ulong ParentAttemptId { get; init; }

    public required ulong FileSessionIncarnation { get; init; }

    public string TargetHandleOwner { get; init; } = "default";

    public required NativeResourceNamespace ResourceNamespace { get; init; }

    public required ulong Offset { get; init; }

    public required ulong Length { get; init; }

    public required NativeLockMode SharedOrExclusive { get; init; }

    public NativeWaitIntent WaitIntent { get; init; } = NativeWaitIntent.Immediate;

    public bool CancellationRequested { get; set; }

    public NativeRangeOutcome Outcome { get; set; } = NativeRangeOutcome.Reserved;

    public int? FailureError { get; set; }

    public string? FailureDetail { get; set; }
}

/// <summary>
/// An owned native byte-range grant (II-09 §7). Adjacent intervals remain distinct grants and are never merged on
/// release (F-70); overlapping grants retain their individual sequence and native mode; logical borrowers share an
/// adequate grant without inventing extra native acquisitions.
/// </summary>
public sealed class NativeGrant
{
    private readonly Lock _borrowLatch = new();
    private readonly List<LockerId> _logicalBorrowers = [];

    public required ulong GrantId { get; init; }

    public required ulong OriginalRequestId { get; init; }

    public string TargetHandleOwner { get; init; } = "default";

    public required NativeResourceNamespace ResourceNamespace { get; init; }

    public required ulong ExactOffset { get; init; }

    public required ulong ExactLength { get; init; }

    public required NativeLockMode ExactNativeMode { get; init; }

    public required ulong AcquisitionSequence { get; init; }

    public string? CanonicalAliasGroup { get; init; }

    public IReadOnlyList<LockerId> LogicalBorrowers
    {
        get
        {
            lock (_borrowLatch)
            {
                return [.. _logicalBorrowers];
            }
        }
    }

    public NativeGrantReleaseState ReleaseState { get; internal set; } = NativeGrantReleaseState.Active;

    public string? RetainedErrorContext { get; internal set; }

    /// <summary>Checked exclusive end of this grant's byte interval.</summary>
    public ulong ExactEnd => checked(ExactOffset + ExactLength);

    /// <summary>Whether <paramref name="borrower"/> currently holds a borrower registration on this grant.</summary>
    public bool HasBorrower(LockerId borrower)
    {
        lock (_borrowLatch)
        {
            return _logicalBorrowers.Contains(borrower);
        }
    }

    /// <summary>Register a logical borrower sharing this grant without issuing another native lock.</summary>
    public void AddBorrower(LockerId borrower)
    {
        lock (_borrowLatch)
        {
            _logicalBorrowers.Add(borrower);
        }
    }

    /// <summary>Remove one logical borrower registration; returns remaining borrower count.</summary>
    public int RemoveBorrower(LockerId borrower)
    {
        lock (_borrowLatch)
        {
            int idx = _logicalBorrowers.IndexOf(borrower);
            if (idx >= 0)
            {
                _logicalBorrowers.RemoveAt(idx);
            }
            return _logicalBorrowers.Count;
        }
    }

    /// <summary>Transition this grant to <see cref="NativeGrantReleaseState.Releasing"/> before invoking native unlock.</summary>
    public void MarkReleasing()
    {
        lock (_borrowLatch)
        {
            ReleaseState = NativeGrantReleaseState.Releasing;
        }
    }

    /// <summary>Transition this grant to <see cref="NativeGrantReleaseState.Released"/> after native unlock succeeds.</summary>
    public void MarkReleased()
    {
        lock (_borrowLatch)
        {
            ReleaseState = NativeGrantReleaseState.Released;
            RetainedErrorContext = null;
        }
    }

    /// <summary>Retain this grant in <see cref="NativeGrantReleaseState.ReleaseFailedRetained"/> with diagnostic error context.</summary>
    public void MarkReleaseFailedRetained(string? errorContext)
    {
        lock (_borrowLatch)
        {
            ReleaseState = NativeGrantReleaseState.ReleaseFailedRetained;
            RetainedErrorContext = errorContext;
        }
    }

    public bool Intersects(NativeResourceNamespace ns, ulong offset, ulong length)
    {
        if (ns != ResourceNamespace
            || !NativeRangeAddress.TryComputeEnd(offset, length, out ulong otherEnd)
            || !NativeRangeAddress.TryComputeEnd(ExactOffset, ExactLength, out ulong selfEnd))
        {
            return false;
        }
        return ExactOffset < otherEnd && offset < selfEnd;
    }

    /// <summary>Whether this grant covers the entire byte interval <c>[offset, offset + length)</c> in <paramref name="ns"/> (BUG-CRB-102).</summary>
    public bool Covers(NativeResourceNamespace ns, ulong offset, ulong length)
    {
        if (ns != ResourceNamespace
            || !NativeRangeAddress.TryComputeEnd(offset, length, out ulong requestEnd)
            || !NativeRangeAddress.TryComputeEnd(ExactOffset, ExactLength, out ulong selfEnd))
        {
            return false;
        }
        return ExactOffset <= offset && requestEnd <= selfEnd;
    }
}

/// <summary>Outcome of submitting one <see cref="NativeRangeRequest"/> through <see cref="INativeRangeAdapter"/>.</summary>
public readonly record struct NativeRangeAcquireResult(
    bool Granted,
    NativeGrant? Grant,
    NativeRangeOutcome Outcome,
    bool BorrowedExisting = false,
    string? FailureDetail = null,
    int? NativeError = null,
    bool GrantedAfterCancellation = false);

/// <summary>Outcome of releasing one exact <see cref="NativeGrant"/> (never merged with adjacent grants).</summary>
public readonly record struct NativeRangeReleaseResult(
    bool Succeeded,
    NativeGrantReleaseState State,
    string? FailureDetail = null,
    int? NativeError = null);

/// <summary>Portable seam for acquiring and releasing exact <see cref="NativeRangeRequest"/> / <see cref="NativeGrant"/> records.</summary>
public interface INativeRangeAdapter
{
    NativeRangeAcquireResult Acquire(NativeRangeRequest request, string? canonicalAliasGroup = null, CancellationToken cancellation = default);

    NativeRangeReleaseResult Release(NativeGrant grant);

    /// <summary>
    /// Release one logical borrower registration (defaulting to <see cref="Release(NativeGrant)"/> for adapters
    /// without per-borrower tracking).
    /// </summary>
    NativeRangeReleaseResult Release(NativeGrant grant, LockerId? borrower) => Release(grant);
}

/// <summary>
/// Portable, deterministic in-memory implementation of <see cref="INativeRangeAdapter"/> for tests and simulated
/// external interleavings. Enforces namespace isolation, shared-vs-exclusive conflict rules, adjacent-grant
/// non-merging (II-09 §7 F-70), canonical alias borrowing, cancellation settlement, and optional release failures.
/// </summary>
public sealed class PortableNativeRangeAdapter : INativeRangeAdapter
{
    private readonly Lock _latch = new();
    private readonly List<NativeGrant> _active = [];
    private ulong _nextGrantId;
    private ulong _sequence;

    /// <summary>Optional fault hook invoked on release; returning non-null simulates a failed native unlock.</summary>
    public Func<NativeGrant, string?>? FailReleaseWhen { get; set; }

    /// <summary>Optional conflict/failure hook invoked on acquire before granting.</summary>
    public Func<NativeRangeRequest, (bool Fail, int? NativeError, string? Detail)>? FailAcquireWhen { get; set; }

    public IReadOnlyList<NativeGrant> ActiveGrants
    {
        get
        {
            lock (_latch)
            {
                return [.. _active];
            }
        }
    }

    public NativeRangeAcquireResult Acquire(NativeRangeRequest request, string? canonicalAliasGroup = null, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!NativeRangeAddress.TryComputeEnd(request.Offset, request.Length, out _))
        {
            request.Outcome = NativeRangeOutcome.Failed;
            request.FailureDetail = $"Invalid 64-bit native range offset=0x{request.Offset:X} length=0x{request.Length:X}.";
            return new NativeRangeAcquireResult(false, null, NativeRangeOutcome.Failed, FailureDetail: request.FailureDetail);
        }

        request.Outcome = NativeRangeOutcome.Submitted;
        if (cancellation.IsCancellationRequested || request.CancellationRequested)
        {
            request.CancellationRequested = true;
            request.Outcome = NativeRangeOutcome.Aborted;
            request.FailureDetail = "Range acquisition cancelled before native grant.";
            return new NativeRangeAcquireResult(false, null, NativeRangeOutcome.Aborted, FailureDetail: request.FailureDetail);
        }

        if (FailAcquireWhen?.Invoke(request) is { Fail: true } injected)
        {
            request.Outcome = NativeRangeOutcome.Failed;
            request.FailureError = injected.NativeError;
            request.FailureDetail = injected.Detail ?? "Injected native range acquisition failure.";
            return new NativeRangeAcquireResult(false, null, NativeRangeOutcome.Failed, FailureDetail: request.FailureDetail, NativeError: injected.NativeError);
        }

        lock (_latch)
        {
            // Canonical alias borrowing: if an active grant already covers the canonical alias group or exact same
            // handle owner + mode + range for this session, borrow it rather than acquiring a second kernel lock.
            foreach (NativeGrant existing in _active)
            {
                if (existing.ReleaseState != NativeGrantReleaseState.Active)
                {
                    continue;
                }
                if (canonicalAliasGroup is not null
                    && string.Equals(existing.CanonicalAliasGroup, canonicalAliasGroup, StringComparison.Ordinal)
                    && existing.TargetHandleOwner == request.TargetHandleOwner
                    && existing.Covers(request.ResourceNamespace, request.Offset, request.Length))
                {
                    bool sameOwner = existing.HasBorrower(request.LogicalOwnerId);
                    bool compatibleMode = existing.ExactNativeMode == NativeLockMode.Shared
                        ? request.SharedOrExclusive == NativeLockMode.Shared
                        : sameOwner;
                    if (compatibleMode)
                    {
                        existing.AddBorrower(request.LogicalOwnerId);
                        request.Outcome = NativeRangeOutcome.Granted;
                        return new NativeRangeAcquireResult(true, existing, NativeRangeOutcome.Granted, BorrowedExisting: true);
                    }
                    request.Outcome = NativeRangeOutcome.Failed;
                    request.FailureDetail = $"Canonical alias group '{canonicalAliasGroup}' conflicts with {existing.ExactNativeMode} grant {existing.GrantId}.";
                    return new NativeRangeAcquireResult(false, null, NativeRangeOutcome.Failed, FailureDetail: request.FailureDetail);
                }
                if (!existing.Intersects(request.ResourceNamespace, request.Offset, request.Length))
                {
                    continue;
                }
                bool incompatible = existing.ExactNativeMode == NativeLockMode.Exclusive
                    || request.SharedOrExclusive == NativeLockMode.Exclusive;
                if (incompatible)
                {
                    request.Outcome = NativeRangeOutcome.Failed;
                    request.FailureDetail = $"Range [0x{request.Offset:X}, +0x{request.Length:X}) in {request.ResourceNamespace} conflicts with grant {existing.GrantId}.";
                    return new NativeRangeAcquireResult(false, null, NativeRangeOutcome.Failed, FailureDetail: request.FailureDetail);
                }
            }

            var grant = new NativeGrant
            {
                GrantId = ++_nextGrantId,
                OriginalRequestId = request.RequestId,
                TargetHandleOwner = request.TargetHandleOwner,
                ResourceNamespace = request.ResourceNamespace,
                ExactOffset = request.Offset,
                ExactLength = request.Length,
                ExactNativeMode = request.SharedOrExclusive,
                AcquisitionSequence = ++_sequence,
                CanonicalAliasGroup = canonicalAliasGroup,
            };
            grant.AddBorrower(request.LogicalOwnerId);
            _active.Add(grant);
            request.Outcome = NativeRangeOutcome.Granted;
            return new NativeRangeAcquireResult(true, grant, NativeRangeOutcome.Granted);
        }
    }

    public NativeRangeReleaseResult Release(NativeGrant grant)
    {
        ArgumentNullException.ThrowIfNull(grant);
        return Release(grant, borrower: null);
    }

    public NativeRangeReleaseResult Release(NativeGrant grant, LockerId? borrower)
    {
        ArgumentNullException.ThrowIfNull(grant);
        lock (_latch)
        {
            if (!_active.Contains(grant))
            {
                return new NativeRangeReleaseResult(
                    grant.ReleaseState == NativeGrantReleaseState.Released,
                    grant.ReleaseState,
                    grant.RetainedErrorContext);
            }
            if (borrower is { } b && grant.RemoveBorrower(b) > 0)
            {
                return new NativeRangeReleaseResult(true, grant.ReleaseState);
            }
            grant.ReleaseState = NativeGrantReleaseState.Releasing;
            if (FailReleaseWhen?.Invoke(grant) is { } reason)
            {
                grant.ReleaseState = NativeGrantReleaseState.ReleaseFailedRetained;
                grant.RetainedErrorContext = reason;
                return new NativeRangeReleaseResult(false, NativeGrantReleaseState.ReleaseFailedRetained, reason);
            }
            _active.Remove(grant);
            grant.ReleaseState = NativeGrantReleaseState.Released;
            return new NativeRangeReleaseResult(true, NativeGrantReleaseState.Released);
        }
    }
}

/// <summary>CalcDb logical sharing intents (II-09 §20). These name CalcDb intents, never asserted ACE kernel lock classes.</summary>
public enum NativeIntentRole : byte
{
    ReadTopology,
    EditOwner,
    PagePublication,
    Allocator,
    IndexStructure,
    CatalogChange,
}

/// <summary>Active file open mode of a <see cref="NativeSharingProfile"/>.</summary>
public enum NativeOpenMode : byte
{
    SharedReadOnly,
    SharedReadWrite,
    Exclusive,
    DenyRead,
    DenyWrite,
}

/// <summary>Engine, format, and first-opener context selecting a <see cref="NativeSharingProfile"/> (II-09 §20).</summary>
public sealed record NativeEngineAndFileContext(
    string EngineFamily,
    string FormatKind,
    string FirstOpenerLockGranularity,
    int? PageToTablePromotionThreshold = null);

/// <summary>
/// Qualification status of a profile policy dimension (II-09 §20). Unqualified dimensions must fail or report
/// <c>NotModelled</c> rather than substituting guessed offsets.
/// </summary>
public sealed record NativeRecipePolicyStatus(
    string Name,
    bool IsQualified,
    IReadOnlyList<string> SupportingCaptureIds,
    string? UnqualifiedReason = null);

/// <summary>
/// One executable lock/coordination recipe inside a <see cref="NativeSharingProfile"/> (II-09 §20). Every recipe
/// records its explicit <see cref="SupportingCaptureIds"/> and <see cref="QualifiedEnvironment"/>, plus its
/// canonical alias group so two logical requests targeting aliases of one native lock do not unlock independently.
/// </summary>
public sealed record NativeResourceRecipe
{
    public required NativeIntentRole Role { get; init; }

    public required string CanonicalAliasGroup { get; init; }

    public required NativeResourceNamespace NativeHandleRole { get; init; }

    /// <summary>Strict acquisition order rank within the profile (lower ranks acquire before higher ranks).</summary>
    public required int OrderRank { get; init; }

    public IReadOnlyList<NativeIntentRole> OrderConstraints { get; init; } = [];

    public string AcquisitionPreconditions { get; init; } = string.Empty;

    public required string OffsetAndLengthRuleDescription { get; init; }

    public required Func<ExternalResourceTarget, (ulong Offset, ulong Length)> OffsetAndLengthRule { get; init; }

    public required NativeLockMode Mode { get; init; }

    public string RetainedOwnerKind { get; init; } = "ReadWindow";

    public IReadOnlyList<string> ProtectedChangeClasses { get; init; } = [];

    public string RequiredBookkeeping { get; init; } = string.Empty;

    public string ReleaseTransition { get; init; } = "WindowClose";

    public required IReadOnlyList<string> SupportingCaptureIds { get; init; }

    public required string QualifiedEnvironment { get; init; }

    public bool IsQualified => SupportingCaptureIds.Count > 0 && !string.IsNullOrWhiteSpace(QualifiedEnvironment);
}

/// <summary>
/// Executable protocol profile selected for an engine/file/open-mode context (II-09 §20). Keeps requested public
/// settings, effective observed settings, and any inferred internal recipe strictly separate.
/// </summary>
public sealed record NativeSharingProfile
{
    public required NativeEngineAndFileContext EngineAndFileContext { get; init; }

    public required NativeOpenMode ActiveOpenMode { get; init; }

    public required ulong ProfileGeneration { get; init; }

    /// <summary>What the public API caller requested (e.g. DAO LockEdits=True, Form RecordLocks=NoLocks).</summary>
    public required string RequestedPublicSetting { get; init; }

    /// <summary>What the active file session actually enforces (e.g. FirstOpener=PageMode, ReaderOnlyLease).</summary>
    public required string EffectiveObservedSetting { get; init; }

    /// <summary>Optional inferred internal recipe label, kept separate from observed/qualified facts.</summary>
    public string? InferredRecipe { get; init; }

    public required IReadOnlyList<NativeResourceRecipe> ResourceRecipes { get; init; }

    /// <summary>Logical aliases mapped to canonical alias group names (II-09 §20).</summary>
    public IReadOnlyDictionary<string, string> CanonicalAliases { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    public required NativeRecipePolicyStatus ReadWindowRecipe { get; init; }

    public required NativeRecipePolicyStatus SourceRefreshRecipe { get; init; }

    public required NativeRecipePolicyStatus IdentityRecipe { get; init; }

    public required NativeRecipePolicyStatus EditAndUpdateRecipes { get; init; }

    public required NativeRecipePolicyStatus StructuralAndAllocationRecipes { get; init; }

    public required NativeRecipePolicyStatus PublicationAndRollbackRecipes { get; init; }

    public required NativeRecipePolicyStatus FailureAndClosePolicy { get; init; }

    public string CanonicalizeAlias(string logicalAliasOrGroup) =>
        CanonicalAliases.TryGetValue(logicalAliasOrGroup, out string? canonical) ? canonical : logicalAliasOrGroup;

    public bool TryResolveRecipe(NativeIntentRole role, out NativeResourceRecipe? recipe)
    {
        foreach (NativeResourceRecipe candidate in ResourceRecipes)
        {
            if (candidate.Role == role)
            {
                recipe = candidate;
                return true;
            }
        }
        recipe = null;
        return false;
    }

    public bool AreAliasesOfSameGroup(NativeIntentRole roleA, NativeIntentRole roleB) =>
        TryResolveRecipe(roleA, out NativeResourceRecipe? a)
        && TryResolveRecipe(roleB, out NativeResourceRecipe? b)
        && string.Equals(CanonicalizeAlias(a!.CanonicalAliasGroup), CanonicalizeAlias(b!.CanonicalAliasGroup), StringComparison.Ordinal);

    public bool IsReadFootprintQualified(out string? reason)
    {
        if (!ReadWindowRecipe.IsQualified || ReadWindowRecipe.SupportingCaptureIds.Count == 0)
        {
            reason = ReadWindowRecipe.UnqualifiedReason ?? "NotModelled.UnqualifiedSharingProfile: ReadWindowRecipe has no supporting oracle captures.";
            return false;
        }
        if (!TryResolveRecipe(NativeIntentRole.ReadTopology, out NativeResourceRecipe? topology) || !topology!.IsQualified)
        {
            reason = "NotModelled.UnqualifiedSharingProfile: ReadTopology recipe is missing or unqualified.";
            return false;
        }
        foreach (NativeResourceRecipe recipe in ResourceRecipes)
        {
            if (!recipe.IsQualified)
            {
                reason = $"NotModelled.UnqualifiedSharingProfile: recipe for {recipe.Role} lacks SupportingCaptureIds or QualifiedEnvironment.";
                return false;
            }
        }
        reason = null;
        return true;
    }
}

/// <summary>Schema and topology boundary sealed into a <see cref="NativeReadCertificate"/> (II-09 §20).</summary>
public sealed record SchemaAndTopologyEvidence(
    ulong TableDefPage,
    ImageId? TableDefImage,
    ulong SchemaGeneration,
    ulong OwnedMapPage,
    IReadOnlyList<ulong> IndexRootPages);

/// <summary>Physical read boundary sealed into a <see cref="NativeReadCertificate"/> (II-09 §20).</summary>
public sealed record AdmittedReadBoundary(
    ulong BoundaryEpoch,
    ulong MaximumPageNumber,
    ulong FileExtentBytes,
    bool CoversPublicationBoundary,
    long CapturedTimestampTicks);

/// <summary>External row-identity evidence status carried by a <see cref="NativeReadCertificate"/> (II-09 §§20, 22).</summary>
public sealed record RetainedIdentityEvidence(
    bool IsIdentityQualified,
    string QualificationDetail,
    IReadOnlyList<string> SupportingCaptureIds);

/// <summary>Validity horizon of a <see cref="NativeReadCertificate"/>.</summary>
public enum CertificateValidityBoundary : byte
{
    UntilWindowRelease,
    UntilRefreshBoundary,
    UntilProfileTransition,
    Revoked,
}

/// <summary>
/// How a 4-byte physical reference is encoded in Jet 4 / ACE (II-09 §21, F-74): an index entry trailer encodes
/// <c>[3B BE page, 1B slot]</c>, whereas a data/LVAL overflow target encodes <c>[1B slot, 3B LE page]</c>.
/// </summary>
public enum ExternalAddressEncoding : byte
{
    IndexEntrySuffixPageThenSlot,
    OverflowOrLvRowLocatorSlotThenPage,
    LittleEndianPageNumber32,
    BigEndianIndexChildPage32,
}

/// <summary>Distinct encoding decoder keeping index-entry suffixes apart from row overflow/LV targets (II-09 §21, F-74).</summary>
public static class ExternalAddressCodec
{
    public static (uint Page, byte Slot) DecodeIndexSuffix(ReadOnlySpan<byte> fourBytes)
    {
        if (fourBytes.Length != 4)
        {
            throw new ArgumentException("Index suffix locator requires exactly 4 bytes.", nameof(fourBytes));
        }
        uint page = (uint)((fourBytes[0] << 16) | (fourBytes[1] << 8) | fourBytes[2]);
        byte slot = fourBytes[3];
        return (page, slot);
    }

    public static (uint Page, byte Slot) DecodeRowLocator(ReadOnlySpan<byte> fourBytes)
    {
        if (fourBytes.Length != 4)
        {
            throw new ArgumentException("Row overflow/LV locator requires exactly 4 bytes.", nameof(fourBytes));
        }
        byte slot = fourBytes[0];
        uint page = (uint)(fourBytes[1] | (fourBytes[2] << 8) | (fourBytes[3] << 16));
        return (page, slot);
    }

    public static (uint Page, byte Slot) Decode(ReadOnlySpan<byte> fourBytes, ExternalAddressEncoding encoding) => encoding switch
    {
        ExternalAddressEncoding.IndexEntrySuffixPageThenSlot => DecodeIndexSuffix(fourBytes),
        ExternalAddressEncoding.OverflowOrLvRowLocatorSlotThenPage => DecodeRowLocator(fourBytes),
        ExternalAddressEncoding.LittleEndianPageNumber32 => DecodePageNumber32(fourBytes, bigEndian: false),
        ExternalAddressEncoding.BigEndianIndexChildPage32 => DecodePageNumber32(fourBytes, bigEndian: true),
        _ => throw new ArgumentOutOfRangeException(nameof(encoding), encoding, "Unknown ExternalAddressEncoding."),
    };

    private static (uint Page, byte Slot) DecodePageNumber32(ReadOnlySpan<byte> fourBytes, bool bigEndian)
    {
        if (fourBytes.Length != 4)
        {
            throw new ArgumentException("32-bit page locator requires exactly 4 bytes.", nameof(fourBytes));
        }
        uint page = bigEndian
            ? BinaryPrimitives.ReadUInt32BigEndian(fourBytes)
            : BinaryPrimitives.ReadUInt32LittleEndian(fourBytes);
        return (page, 0);
    }
}

/// <summary>A verified reference edge discovered during <see cref="ExternalInputCapture.CaptureNativeInput"/>.</summary>
public readonly record struct ExternalReferenceLink(
    ExternalReferenceKind Kind,
    ulong SourcePage,
    byte? SourceSlot,
    ulong TargetPage,
    byte? TargetSlot,
    ExternalAddressEncoding Encoding);

/// <summary>
/// Certificate binding cached native inputs and descriptors to the exact native protection and publication boundary
/// that guarantees their coherence (II-09 §§20, 22; T-LOCK-37).
/// </summary>
public sealed class NativeReadCertificate
{
    private readonly HashSet<ulong> _protectedPages;
    private readonly Dictionary<ulong, ImageId> _capturedByPage;
    private int _revoked;

    public NativeReadCertificate(
        FileIdentity fileIdentity,
        ulong sessionIncarnation,
        ulong profileGeneration,
        IReadOnlyList<NativeGrant> nativeLeaseReceipts,
        SchemaAndTopologyEvidence schemaAndTopologyEvidence,
        AdmittedReadBoundary admittedReadBoundary,
        IReadOnlyDictionary<ulong, ImageId> capturedPageImages,
        IReadOnlyList<ExternalReferenceLink> protectedReferenceSet,
        RetainedIdentityEvidence retainedIdentityEvidence,
        CertificateValidityBoundary validUntilTransition)
    {
        FileIdentity = fileIdentity;
        SessionIncarnation = sessionIncarnation;
        ProfileGeneration = profileGeneration;
        NativeLeaseReceipts = nativeLeaseReceipts;
        SchemaAndTopologyEvidence = schemaAndTopologyEvidence;
        AdmittedReadBoundary = admittedReadBoundary;
        CapturedPageImages = capturedPageImages;
        CapturedPageImageIds = [.. capturedPageImages.Values];
        ProtectedReferenceSet = protectedReferenceSet;
        RetainedIdentityEvidence = retainedIdentityEvidence;
        ValidUntilTransition = validUntilTransition;

        _capturedByPage = new Dictionary<ulong, ImageId>(capturedPageImages);
        _protectedPages = [.. capturedPageImages.Keys];
        foreach (ExternalReferenceLink link in protectedReferenceSet)
        {
            _protectedPages.Add(link.SourcePage);
            _protectedPages.Add(link.TargetPage);
        }
        if (validUntilTransition == CertificateValidityBoundary.Revoked)
        {
            _revoked = 1;
        }
    }

    public FileIdentity FileIdentity { get; }

    public ulong SessionIncarnation { get; }

    public ulong ProfileGeneration { get; }

    public IReadOnlyList<NativeGrant> NativeLeaseReceipts { get; }

    public SchemaAndTopologyEvidence SchemaAndTopologyEvidence { get; }

    public AdmittedReadBoundary AdmittedReadBoundary { get; }

    public IReadOnlyDictionary<ulong, ImageId> CapturedPageImages { get; }

    public IReadOnlyList<ImageId> CapturedPageImageIds { get; }

    public IReadOnlyList<ExternalReferenceLink> ProtectedReferenceSet { get; }

    public RetainedIdentityEvidence RetainedIdentityEvidence { get; }

    public CertificateValidityBoundary ValidUntilTransition { get; private set; }

    public string? RevocationReason { get; private set; }

    public bool IsLive
    {
        get
        {
            if (Volatile.Read(ref _revoked) != 0)
            {
                return false;
            }
            if (ValidUntilTransition == CertificateValidityBoundary.UntilWindowRelease)
            {
                foreach (NativeGrant grant in NativeLeaseReceipts)
                {
                    if (grant.ReleaseState != NativeGrantReleaseState.Active)
                    {
                        return false;
                    }
                }
            }
            return true;
        }
    }

    public bool ProtectsPage(ulong pageNumber) => IsLive && _protectedPages.Contains(pageNumber);

    public bool HasCapturedImage(ImageId image) =>
        IsLive && _capturedByPage.TryGetValue(image.Page.PageNumber, out ImageId captured) && captured == image;

    public void Revoke(string reason)
    {
        RevocationReason ??= reason;
        ValidUntilTransition = CertificateValidityBoundary.Revoked;
        Interlocked.Exchange(ref _revoked, 1);
    }
}

/// <summary>Kind of physical/logical reference followed during coherent external input capture (II-09 §21).</summary>
public enum ExternalReferenceKind : byte
{
    TableDescriptor,
    AllocationMap,
    IndexPage,
    IndexEntryToRoot,
    DataRootPage,
    RootToRelocatedBody,
    BodyToLongValue,
    LongValueContinuation,
}

/// <summary>
/// Per-target long-value expectation metadata carried on <see cref="ExternalResourceTarget"/> so coherent
/// capture validates chained continuations, stamps, and single-row lengths independently per column/target
/// without relying on validator-wide state (II-09 §21, T-LOCK-35, T-LOCK-36).
/// </summary>
public readonly record struct ExternalLongValueExpectation(
    bool IsChain,
    uint ExpectedLength,
    uint ExpectedStamp = 0);

/// <summary>One pending target to validate and capture under a <see cref="NativeSharingProfile"/>.</summary>
public readonly record struct ExternalResourceTarget(
    ExternalReferenceKind Kind,
    ulong PageNumber,
    byte? Slot,
    ulong? ExpectedOwnerPage,
    NativeIntentRole RequiredRole,
    string? LogicalAlias = null,
    ulong SourcePage = 0,
    byte? SourceSlot = null,
    ExternalAddressEncoding? LinkEncoding = null,
    ExternalLongValueExpectation? LongValueExpectation = null);

/// <summary>Context passed to a format-layer <see cref="IExternalReferenceValidator"/> during capture.</summary>
public readonly record struct ExternalCaptureContext(
    ulong MaximumPageNumber,
    ulong FileExtentBytes,
    int PageSize,
    int HopsCompleted,
    int MaxHops,
    long RemainingByteBudget);

/// <summary>Result of validating one native page image and discovering child targets within the same read window.</summary>
public sealed record ExternalValidationOutcome(
    bool IsValid,
    string? FailureReason = null,
    IReadOnlyList<ExternalResourceTarget>? DiscoveredReferences = null,
    IReadOnlyList<ExternalReferenceLink>? VerifiedLinks = null,
    bool ResourceLimit = false);

/// <summary>Format-agnostic seam implemented by <c>CalcDb.Isam</c> (and tests) to validate page kinds, owners, and links.</summary>
public interface IExternalReferenceValidator
{
    ExternalValidationOutcome ValidateAndDiscover(
        in ExternalResourceTarget target,
        ReadOnlySpan<byte> pageBytes,
        in ExternalCaptureContext context);
}

/// <summary>Bounded ownership limits for <see cref="ExternalInputCapture.CaptureNativeInput"/> (II-09 §21).</summary>
public readonly record struct ExternalCaptureBudget(
    int MaxPages,
    long MaxOwnedBytes,
    int MaxHops);

/// <summary>Request describing the initial external read footprint to capture coherently.</summary>
public sealed record ExternalCaptureRequest(
    LockerId LogicalOwnerId,
    ulong RequestIncarnation,
    ulong TableDefPage,
    ulong OwnedMapPage,
    IReadOnlyList<ulong> IndexRootPages,
    IReadOnlyList<ExternalResourceTarget> InitialTargets,
    ulong MaximumPageNumber,
    ulong FileExtentBytes,
    bool ReleaseRolesOnSeal = true,
    string TargetHandleOwner = "default");

public enum ExternalCaptureOutcomeKind : byte
{
    Captured,
    ReplanCapture,
    FailedBeforeEffect,
    FailedAfterSettlementIssue,
}

/// <summary>Immutable owned page images and certificate produced by <see cref="ExternalInputCapture.CaptureNativeInput"/>.</summary>
public sealed class OwnedNativeInput
{
    internal OwnedNativeInput(
        NativeReadCertificate certificate,
        IReadOnlyDictionary<ulong, ReadOnlyMemory<byte>> ownedPages,
        IReadOnlyList<ExternalReferenceLink> validatedLinks,
        ExternalInvalidationReceipt invalidationReceipt)
    {
        Certificate = certificate;
        OwnedPages = ownedPages;
        ValidatedLinks = validatedLinks;
        InvalidationReceipt = invalidationReceipt;
    }

    public NativeReadCertificate Certificate { get; }

    public IReadOnlyDictionary<ulong, ReadOnlyMemory<byte>> OwnedPages { get; }

    public IReadOnlyList<ExternalReferenceLink> ValidatedLinks { get; }

    public ExternalInvalidationReceipt InvalidationReceipt { get; }

    public ReadOnlySpan<byte> GetPageBytes(ulong pageNumber) => OwnedPages[pageNumber].Span;
}

/// <summary>Terminal result of <see cref="ExternalInputCapture.CaptureNativeInput"/> (II-09 §21).</summary>
public sealed record ExternalCaptureResult(
    ExternalCaptureOutcomeKind Kind,
    OwnedNativeInput? OwnedInput,
    string? FailureReason,
    bool HasExecutedPublicEffect,
    IReadOnlyList<NativeGrant> RetainedObligations,
    IReadOnlyList<ulong> ReleasedGrantIds);

/// <summary>
/// Active native read window tracking profile-ordered <see cref="NativeGrant"/> acquisitions, canonical alias
/// borrowing, and clean settlement on seal or failure (II-09 §§20–21).
/// </summary>
public sealed class ExternalReadWindow : IDisposable
{
    private readonly INativeRangeAdapter _adapter;
    private readonly NativeSharingProfile _profile;
    private readonly LockerId _owner;
    private readonly ulong _sessionIncarnation;
    private readonly string _handleOwner;
    private readonly List<(NativeResourceRecipe Recipe, NativeGrant Grant, bool Borrowed)> _acquired = [];
    private readonly Dictionary<string, List<NativeGrant>> _grantsByCanonicalGroup = new(StringComparer.Ordinal);
    private readonly List<ulong> _releasedGrantIds = [];
    private readonly List<NativeGrant> _retainedObligations = [];
    private ulong _requestSeq;
    private int _highestRank = int.MinValue;
    private bool _settled;

    public ExternalReadWindow(
        INativeRangeAdapter adapter,
        NativeSharingProfile profile,
        LockerId owner,
        ulong sessionIncarnation,
        string handleOwner = "default")
    {
        _adapter = adapter ?? throw new ArgumentNullException(nameof(adapter));
        _profile = profile ?? throw new ArgumentNullException(nameof(profile));
        _owner = owner;
        _sessionIncarnation = sessionIncarnation;
        _handleOwner = handleOwner;
    }

    public IReadOnlyList<NativeGrant> Grants => [.. _acquired.Select(static x => x.Grant)];

    public IReadOnlyList<ulong> ReleasedGrantIds => _releasedGrantIds;

    public IReadOnlyList<NativeGrant> RetainedObligations => _retainedObligations;

    /// <summary>
    /// Acquire or borrow the native role for <paramref name="target"/> in profile order. Returns
    /// <see cref="ExternalCaptureOutcomeKind.ReplanCapture"/> if late discovery requires a lower-rank role after a
    /// higher-rank role is already held.
    /// </summary>
    public (bool Ok, ExternalCaptureOutcomeKind FailureKind, string? Reason) AcquireRole(
        in ExternalResourceTarget target,
        CancellationToken cancellation = default)
    {
        if (!_profile.TryResolveRecipe(target.RequiredRole, out NativeResourceRecipe? recipe) || recipe is null)
        {
            return (false, ExternalCaptureOutcomeKind.FailedBeforeEffect,
                $"NotModelled.UnqualifiedRole: no recipe for intent {target.RequiredRole} in profile generation {_profile.ProfileGeneration}.");
        }
        if (!recipe.IsQualified)
        {
            return (false, ExternalCaptureOutcomeKind.FailedBeforeEffect,
                $"NotModelled.UnqualifiedRole: recipe {recipe.Role} lacks SupportingCaptureIds or QualifiedEnvironment.");
        }

        // BUG-CRB-102: evaluate exact (offset, length) and incorporate LogicalAlias before checking borrowable grants
        // so an active grant on one page never satisfies an uncovered range on another page.
        (ulong offset, ulong length) = recipe.OffsetAndLengthRule(target);
        if (!NativeRangeAddress.TryComputeEnd(offset, length, out _))
        {
            return (false, ExternalCaptureOutcomeKind.FailedBeforeEffect,
                $"Invalid 64-bit native range offset=0x{offset:X} length=0x{length:X} for role {recipe.Role}.");
        }

        string canonicalGroup = !string.IsNullOrWhiteSpace(target.LogicalAlias)
            && _profile.CanonicalAliases.TryGetValue(target.LogicalAlias, out string? mappedAlias)
            ? mappedAlias
            : _profile.CanonicalizeAlias(recipe.CanonicalAliasGroup);

        if (_grantsByCanonicalGroup.TryGetValue(canonicalGroup, out List<NativeGrant>? existingGrants))
        {
            foreach (NativeGrant existing in existingGrants)
            {
                if (existing.ReleaseState == NativeGrantReleaseState.Active
                    && existing.Covers(recipe.NativeHandleRole, offset, length)
                    && (existing.ExactNativeMode == NativeLockMode.Exclusive || recipe.Mode == NativeLockMode.Shared))
                {
                    return (true, ExternalCaptureOutcomeKind.Captured, null);
                }
            }
        }

        if (recipe.OrderRank < _highestRank)
        {
            return (false, ExternalCaptureOutcomeKind.ReplanCapture,
                $"Late discovery of role {recipe.Role} (rank {recipe.OrderRank}) violates retained native order (rank {_highestRank}).");
        }

        foreach (NativeIntentRole prereq in recipe.OrderConstraints)
        {
            if (!_acquired.Exists(a => a.Recipe.Role == prereq))
            {
                return (false, ExternalCaptureOutcomeKind.ReplanCapture,
                    $"Role {recipe.Role} requires prerequisite {prereq} before acquisition.");
            }
        }

        var req = new NativeRangeRequest
        {
            RequestId = ++_requestSeq,
            Generation = _profile.ProfileGeneration,
            LogicalOwnerId = _owner,
            FileSessionIncarnation = _sessionIncarnation,
            TargetHandleOwner = _handleOwner,
            ResourceNamespace = recipe.NativeHandleRole,
            Offset = offset,
            Length = length,
            SharedOrExclusive = recipe.Mode,
        };

        NativeRangeAcquireResult acquired = _adapter.Acquire(req, canonicalGroup, cancellation);
        if (!acquired.Granted || acquired.Grant is null)
        {
            return (false, ExternalCaptureOutcomeKind.FailedBeforeEffect,
                acquired.FailureDetail ?? $"Native role {recipe.Role} acquisition ended {acquired.Outcome}.");
        }

        _acquired.Add((recipe, acquired.Grant, acquired.BorrowedExisting));
        if (!_grantsByCanonicalGroup.TryGetValue(canonicalGroup, out List<NativeGrant>? groupGrants))
        {
            _grantsByCanonicalGroup[canonicalGroup] = groupGrants = [];
        }
        if (!groupGrants.Contains(acquired.Grant))
        {
            groupGrants.Add(acquired.Grant);
        }
        if (recipe.OrderRank > _highestRank)
        {
            _highestRank = recipe.OrderRank;
        }
        return (true, ExternalCaptureOutcomeKind.Captured, null);
    }

    /// <summary>Release all acquired grants in reverse acquisition order, retaining any whose unlock failed.</summary>
    public bool SettleAll()
    {
        if (_settled)
        {
            return _retainedObligations.Count == 0;
        }
        _settled = true;
        bool allSettled = true;
        for (int i = _acquired.Count - 1; i >= 0; i--)
        {
            NativeGrant grant = _acquired[i].Grant;
            NativeRangeReleaseResult release = _adapter.Release(grant, _owner);
            if (release.Succeeded)
            {
                if (release.State == NativeGrantReleaseState.Released && !_releasedGrantIds.Contains(grant.GrantId))
                {
                    _releasedGrantIds.Add(grant.GrantId);
                }
            }
            else
            {
                allSettled = false;
                if (!_retainedObligations.Contains(grant))
                {
                    _retainedObligations.Add(grant);
                }
            }
        }
        return allSettled;
    }

    public void Dispose() => SettleAll();
}

/// <summary>
/// Implements <c>CaptureNativeInput</c> (II-09 §21): reserves bounded ownership, enters a profile-ordered
/// <see cref="ExternalReadWindow"/>, invalidates unprotected cache bindings, validates bounds/kind/owner/links across
/// the full reference footprint, and seals owned bytes plus a <see cref="NativeReadCertificate"/> without ever
/// exposing partial public output.
/// </summary>
public static class ExternalInputCapture
{
    public static ExternalCaptureResult CaptureNativeInput(
        ExternalCaptureRequest request,
        PageCache cache,
        NativeSharingProfile profile,
        INativeRangeAdapter adapter,
        IExternalReferenceValidator validator,
        ExternalCaptureBudget budget,
        TimeProvider? time = null,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(adapter);
        ArgumentNullException.ThrowIfNull(validator);

        if (budget.MaxPages <= 0 || budget.MaxOwnedBytes <= 0 || budget.MaxHops <= 0)
        {
            return new ExternalCaptureResult(
                ExternalCaptureOutcomeKind.FailedBeforeEffect,
                null,
                "Resource budget does not permit reserving a bounded capture.",
                HasExecutedPublicEffect: false,
                [],
                []);
        }

        if (!profile.IsReadFootprintQualified(out string? qualificationReason))
        {
            return new ExternalCaptureResult(
                ExternalCaptureOutcomeKind.FailedBeforeEffect,
                null,
                qualificationReason,
                HasExecutedPublicEffect: false,
                [],
                []);
        }

        if (request.InitialTargets.Count == 0)
        {
            return new ExternalCaptureResult(
                ExternalCaptureOutcomeKind.FailedBeforeEffect,
                null,
                "CaptureNativeInput requires at least one initial target.",
                HasExecutedPublicEffect: false,
                [],
                []);
        }

        var window = new ExternalReadWindow(adapter, profile, request.LogicalOwnerId, cache.FileIncarnation, request.TargetHandleOwner);
        var ownedPages = new Dictionary<ulong, ReadOnlyMemory<byte>>();
        var capturedImageIds = new Dictionary<ulong, ImageId>();
        var validatedLinks = new List<ExternalReferenceLink>();
        var visitedTargets = new HashSet<(ExternalReferenceKind Kind, ulong Page, byte? Slot, ExternalLongValueExpectation? LongValue)>();
        var lvalChainNodes = new HashSet<(ulong Page, byte? Slot)>();
        var tableDefChainPages = new HashSet<ulong>();
        var indexTreePages = new HashSet<ulong>();
        var pending = new Queue<ExternalResourceTarget>();
        long usedOwnedBytes = 0;
        int hops = 0;

        static ExternalCaptureResult SettleAndFail(
            ExternalReadWindow readWindow,
            ExternalCaptureOutcomeKind kind,
            string? reason)
        {
            bool clean = readWindow.SettleAll();
            return new ExternalCaptureResult(
                clean ? kind : ExternalCaptureOutcomeKind.FailedAfterSettlementIssue,
                null,
                reason,
                HasExecutedPublicEffect: false,
                readWindow.RetainedObligations,
                readWindow.ReleasedGrantIds);
        }

        try
        {
            // Step 1: Acquire discovery role before reading descriptors or invalidating stale native cache bindings.
            var discoveryTarget = new ExternalResourceTarget(
                ExternalReferenceKind.TableDescriptor,
                request.TableDefPage,
                null,
                request.TableDefPage,
                NativeIntentRole.ReadTopology,
                "discovery-topology");
            (bool ok, ExternalCaptureOutcomeKind failKind, string? reason) = window.AcquireRole(discoveryTarget, cancellation);
            if (!ok)
            {
                return SettleAndFail(window, failKind, reason);
            }

            // Step 2: Invalidate unprotected native-backed bindings for this read boundary without revoking ReadViews.
            ExternalInvalidationReceipt invalidation = cache.InvalidateUnprotectedExternalBindings(activeCertificate: null);
            if (invalidation.SessionClosed)
            {
                return SettleAndFail(window, ExternalCaptureOutcomeKind.FailedBeforeEffect, "PageCache session is closed.");
            }

            foreach (ExternalResourceTarget initial in request.InitialTargets)
            {
                if (initial.Kind is ExternalReferenceKind.BodyToLongValue or ExternalReferenceKind.LongValueContinuation)
                {
                    lvalChainNodes.Add((initial.PageNumber, initial.Slot));
                }
                else if (initial.Kind == ExternalReferenceKind.TableDescriptor)
                {
                    tableDefChainPages.Add(initial.PageNumber);
                }
                else if (initial.Kind == ExternalReferenceKind.IndexPage)
                {
                    indexTreePages.Add(initial.PageNumber);
                }
                pending.Enqueue(initial);
            }

            // Step 3: Walk and seal the complete reference footprint in profile order.
            while (pending.Count > 0)
            {
                if (cancellation.IsCancellationRequested)
                {
                    return SettleAndFail(window, ExternalCaptureOutcomeKind.FailedBeforeEffect, "Capture cancelled before sealing owned input.");
                }

                ExternalResourceTarget target = pending.Dequeue();
                if (!visitedTargets.Add((target.Kind, target.PageNumber, target.Slot, target.LongValueExpectation)))
                {
                    continue;
                }

                if (++hops > budget.MaxHops)
                {
                    return SettleAndFail(window, ExternalCaptureOutcomeKind.FailedBeforeEffect, $"Capture hop budget exceeded ({budget.MaxHops} hops).");
                }

                if (target.PageNumber > request.MaximumPageNumber
                    || checked((target.PageNumber + 1) * (ulong)cache.PageSize) > request.FileExtentBytes)
                {
                    return SettleAndFail(window, ExternalCaptureOutcomeKind.FailedBeforeEffect,
                        $"Target page {target.PageNumber} is outside extent {request.FileExtentBytes} / max page {request.MaximumPageNumber}.");
                }

                (bool roleOk, ExternalCaptureOutcomeKind roleFailKind, string? roleReason) = window.AcquireRole(target, cancellation);
                if (!roleOk)
                {
                    return SettleAndFail(window, roleFailKind, roleReason);
                }

                if (!ownedPages.TryGetValue(target.PageNumber, out ReadOnlyMemory<byte> ownedPage))
                {
                    if (ownedPages.Count >= budget.MaxPages)
                    {
                        return SettleAndFail(window, ExternalCaptureOutcomeKind.FailedBeforeEffect, $"Capture page budget exceeded ({budget.MaxPages} pages).");
                    }
                    if (usedOwnedBytes + cache.PageSize > budget.MaxOwnedBytes)
                    {
                        return SettleAndFail(window, ExternalCaptureOutcomeKind.FailedBeforeEffect, $"Capture byte budget exceeded ({budget.MaxOwnedBytes} bytes).");
                    }

                    PinResult pinned = cache.Pin(target.PageNumber, AdmissionClass.ReuseCandidate, cancellation);
                    if (!pinned.Succeeded || pinned.Pin is not { } pin)
                    {
                        return SettleAndFail(window, ExternalCaptureOutcomeKind.FailedBeforeEffect, $"Page {target.PageNumber} pin failed ({pinned.Failure}): {pinned.Detail}");
                    }
                    using (pin)
                    {
                        byte[] copy = new byte[pin.Bytes.Length];
                        if (cache.Codec.Transforms(target.PageNumber))
                        {
                            cache.Codec.Decode(target.PageNumber, pin.Bytes, copy);
                        }
                        else
                        {
                            pin.Bytes.CopyTo(copy);
                        }
                        ownedPage = copy;
                        ownedPages[target.PageNumber] = ownedPage;
                        capturedImageIds[target.PageNumber] = pin.Image;
                        usedOwnedBytes += copy.Length;
                    }
                }

                var context = new ExternalCaptureContext(
                    request.MaximumPageNumber,
                    request.FileExtentBytes,
                    cache.PageSize,
                    hops,
                    budget.MaxHops,
                    budget.MaxOwnedBytes - usedOwnedBytes);
                ExternalValidationOutcome validation = validator.ValidateAndDiscover(in target, ownedPage.Span, in context);
                if (!validation.IsValid)
                {
                    return SettleAndFail(window, ExternalCaptureOutcomeKind.FailedBeforeEffect,
                        validation.FailureReason ?? $"Validation failed for {target.Kind} page {target.PageNumber}.");
                }

                if (validation.VerifiedLinks is { } links)
                {
                    validatedLinks.AddRange(links);
                }
                if (validation.DiscoveredReferences is { } discovered)
                {
                    foreach (ExternalResourceTarget child in discovered)
                    {
                        if (child.Kind == ExternalReferenceKind.BodyToLongValue)
                        {
                            lvalChainNodes.Add((child.PageNumber, child.Slot));
                        }
                        else if (child.Kind == ExternalReferenceKind.LongValueContinuation
                            && !lvalChainNodes.Add((child.PageNumber, child.Slot)))
                        {
                            return SettleAndFail(window, ExternalCaptureOutcomeKind.FailedBeforeEffect,
                                $"Long-value continuation cycle detected at page {child.PageNumber} slot {child.Slot}.");
                        }
                        else if (child.Kind == ExternalReferenceKind.TableDescriptor
                            && !tableDefChainPages.Add(child.PageNumber))
                        {
                            // BUG-CRB-018 (II-09 §21, T-LOCK-35): reject 1-hop and multi-hop TableDef continuation cycles.
                            return SettleAndFail(window, ExternalCaptureOutcomeKind.FailedBeforeEffect,
                                $"TableDef continuation cycle detected at page {child.PageNumber} (from page {target.PageNumber}).");
                        }
                        else if (child.Kind == ExternalReferenceKind.IndexPage
                            && !indexTreePages.Add(child.PageNumber))
                        {
                            // BUG-CRB-018 (II-09 §21, T-LOCK-35): reject 1-hop/multi-hop Index B-tree cycles and shared-child diamonds.
                            return SettleAndFail(window, ExternalCaptureOutcomeKind.FailedBeforeEffect,
                                $"Index B-tree cycle or duplicate child reference detected at page {child.PageNumber} (from page {target.PageNumber}).");
                        }
                        pending.Enqueue(child);
                    }
                }
            }

            // Step 4: Seal owned input and its read certificate before releasing transient protection.
            capturedImageIds.TryGetValue(request.TableDefPage, out ImageId tableDefImage);
            var schemaEvidence = new SchemaAndTopologyEvidence(
                request.TableDefPage,
                tableDefImage == default ? null : tableDefImage,
                cache.ExternalBindingGeneration,
                request.OwnedMapPage,
                request.IndexRootPages);
            var boundary = new AdmittedReadBoundary(
                cache.ExternalBindingGeneration,
                request.MaximumPageNumber,
                request.FileExtentBytes,
                CoversPublicationBoundary: profile.ReadWindowRecipe.IsQualified,
                CapturedTimestampTicks: (time ?? TimeProvider.System).GetTimestamp());
            var identityEvidence = new RetainedIdentityEvidence(
                profile.IdentityRecipe.IsQualified,
                profile.IdentityRecipe.UnqualifiedReason ?? profile.IdentityRecipe.Name,
                profile.IdentityRecipe.SupportingCaptureIds);

            var certificate = new NativeReadCertificate(
                cache.Identity ?? new FileIdentity("portable", $"inc-{cache.FileIncarnation}", "portable"),
                cache.FileIncarnation,
                profile.ProfileGeneration,
                window.Grants,
                schemaEvidence,
                boundary,
                capturedImageIds,
                validatedLinks,
                identityEvidence,
                request.ReleaseRolesOnSeal ? CertificateValidityBoundary.UntilRefreshBoundary : CertificateValidityBoundary.UntilWindowRelease);

            if (!cache.BindExternalCertificate(certificate, out string? bindRefusal))
            {
                certificate.Revoke(bindRefusal ?? "Cache refused certificate binding.");
                return SettleAndFail(window, ExternalCaptureOutcomeKind.FailedBeforeEffect,
                    bindRefusal ?? "PageCache refused binding the NativeReadCertificate.");
            }

            if (request.ReleaseRolesOnSeal)
            {
                bool settled = window.SettleAll();
                if (!settled)
                {
                    certificate.Revoke("Native role release failed during window settlement.");
                    return new ExternalCaptureResult(
                        ExternalCaptureOutcomeKind.FailedAfterSettlementIssue,
                        null,
                        "One or more native grants failed to release cleanly.",
                        HasExecutedPublicEffect: false,
                        window.RetainedObligations,
                        window.ReleasedGrantIds);
                }
            }

            var ownedInput = new OwnedNativeInput(certificate, ownedPages, validatedLinks, invalidation);
            return new ExternalCaptureResult(
                ExternalCaptureOutcomeKind.Captured,
                ownedInput,
                null,
                HasExecutedPublicEffect: false,
                window.RetainedObligations,
                window.ReleasedGrantIds);
        }
        catch (Exception ex)
        {
            return SettleAndFail(window, ExternalCaptureOutcomeKind.FailedBeforeEffect, ex.Message);
        }
    }
}
