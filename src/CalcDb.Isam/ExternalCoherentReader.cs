using System.Buffers.Binary;
using CalcDb.Format;
using CalcDb.Isam.Edit;
using CalcDb.Storage;

namespace CalcDb.Isam;

/// <summary>
/// Retained native DAO error codes surfaced across external coherent read transitions (R-LOCK-3, r-q70-rlock3,
/// r-q-cat-txn-lock).
/// </summary>
public static class ExternalCoherentErrors
{
    public const int RecordDeleted = MutationError.RecordDeleted;  // 3167 "Record is deleted." (0x800A0C5F)
    public const int UpdateLocked = 3260;                           // 3260 "Could not update; currently locked..."
    public const int ObjectInvalidOrNoLongerSet = 3420;             // 3420 "Object invalid or no longer set." (0x800A0D5C)
    public const int ReadRecordLocked = 3624;                       // 3624 "Could not read the record; currently locked by another user." (0x800A0E28)
}

/// <summary>
/// Format-aware reference validator for <see cref="ExternalInputCapture.CaptureNativeInput"/> (II-09 §21, T-LOCK-35,
/// T-LOCK-36). Checks page kind, owner TableDef, slot bounds, usage-map bitmap bounds, big-endian index-entry
/// trailers <c>[3B BE page, 1B slot]</c>, little-endian row overflow/LV locators <c>[1B slot, 3B LE page]</c>, and LVAL
/// chain links inside a protected native read window.
/// </summary>
public sealed class IsamExternalReferenceValidator : IExternalReferenceValidator
{
    private readonly FormatDescriptor _format;
    private readonly uint? _expectedTableDefPage;
    private readonly ulong? _maximumPageCount;
    private readonly LongValuePlan? _expectedLongValue;

    public IsamExternalReferenceValidator(
        FormatDescriptor format,
        uint? expectedTableDefPage = null,
        ulong? maximumPageCount = null,
        LongValuePlan? expectedLongValue = null)
    {
        _format = format ?? throw new ArgumentNullException(nameof(format));
        _expectedTableDefPage = expectedTableDefPage;
        _maximumPageCount = maximumPageCount;
        _expectedLongValue = expectedLongValue;
    }

    /// <summary>
    /// Helper that extracts a <see cref="BodyToLongValue"/> capture target and plan from a 12-byte encoded LV field
    /// when the field is an external <see cref="LongValueForm.SingleRow"/> or <see cref="LongValueForm.Chain"/>.
    /// </summary>
    public static bool TryCreateLongValueTarget(
        ReadOnlySpan<byte> fieldBytes,
        ulong sourcePage,
        byte sourceSlot,
        ulong expectedOwnerPage,
        out LongValuePlan? plan,
        out ExternalResourceTarget? target,
        out string? failure)
    {
        plan = LongValuePlan.Inspect(fieldBytes, out failure);
        if (plan is null)
        {
            target = null;
            return false;
        }
        if (plan.Form == LongValueForm.Inline)
        {
            target = null;
            return true;
        }
        if (plan.First.Page == 0)
        {
            failure = "External long-value reference has zero target page.";
            target = null;
            return false;
        }
        target = new ExternalResourceTarget(
            ExternalReferenceKind.BodyToLongValue,
            plan.First.Page,
            plan.First.Row,
            expectedOwnerPage,
            NativeIntentRole.ReadTopology,
            SourcePage: sourcePage,
            SourceSlot: sourceSlot,
            LinkEncoding: ExternalAddressEncoding.OverflowOrLvRowLocatorSlotThenPage,
            LongValueExpectation: new ExternalLongValueExpectation(
                IsChain: plan.Form == LongValueForm.Chain,
                ExpectedLength: plan.Length,
                ExpectedStamp: plan.OpaqueWord));
        return true;
    }

    public ExternalValidationOutcome ValidateAndDiscover(
        in ExternalResourceTarget target,
        ReadOnlySpan<byte> pageBytes,
        in ExternalCaptureContext context)
    {
        if (pageBytes.Length != _format.PageSize || pageBytes.Length != context.PageSize)
        {
            return Fail($"Page {target.PageNumber} length {pageBytes.Length} does not match expected {_format.PageSize}.");
        }
        if (target.PageNumber == 0 || _maximumPageCount == 0 || !IsPageInBounds(target.PageNumber, context.MaximumPageNumber))
        {
            return Fail($"Page {target.PageNumber} is out of file bounds [1, {EffectivePageBound(context.MaximumPageNumber)}].");
        }

        return target.Kind switch
        {
            ExternalReferenceKind.TableDescriptor => ValidateTableDef(target, pageBytes, context),
            ExternalReferenceKind.AllocationMap => ValidateAllocationMap(target, pageBytes, context),
            ExternalReferenceKind.IndexPage => ValidateIndexPage(target, pageBytes, context),
            ExternalReferenceKind.IndexEntryToRoot => ValidateDataPageTarget(target, pageBytes, context, allowOverflowDiscovery: true),
            ExternalReferenceKind.DataRootPage => ValidateDataPageTarget(target, pageBytes, context, allowOverflowDiscovery: true),
            ExternalReferenceKind.RootToRelocatedBody => ValidateDataPageTarget(target, pageBytes, context, allowOverflowDiscovery: false),
            ExternalReferenceKind.BodyToLongValue => ValidateLongValuePage(target, pageBytes, context, isContinuation: false),
            ExternalReferenceKind.LongValueContinuation => ValidateLongValuePage(target, pageBytes, context, isContinuation: true),
            _ => Fail($"NotModelled.ExternalReferenceKind: unsupported kind {target.Kind}."),
        };
    }

    private ExternalValidationOutcome ValidateTableDef(
        in ExternalResourceTarget target,
        ReadOnlySpan<byte> pageBytes,
        in ExternalCaptureContext context)
    {
        byte kind = pageBytes[_format.DataPage.Kind.Offset];
        if (kind != 0x02)
        {
            return Fail($"Page {target.PageNumber} has kind 0x{kind:X2}, expected TableDef 0x02.");
        }
        if (target.SourcePage == 0 && _expectedTableDefPage is uint expected && target.PageNumber != expected)
        {
            return Fail($"TableDef page {target.PageNumber} does not match expected TableDef page {expected}.");
        }

        uint nextPage = (uint)_format.TableDef.NextPage.Read(pageBytes);
        if (nextPage == 0)
        {
            return Valid(BuildLink(target));
        }
        if (!IsPageInBounds(nextPage, context.MaximumPageNumber))
        {
            return Fail($"TableDef continuation from page {target.PageNumber} points out of bounds to page {nextPage}.");
        }
        if (nextPage == target.PageNumber)
        {
            return Fail($"TableDef continuation at page {target.PageNumber} forms a self-cycle.");
        }

        var nextTarget = new ExternalResourceTarget(
            ExternalReferenceKind.TableDescriptor,
            nextPage,
            Slot: null,
            ExpectedOwnerPage: target.ExpectedOwnerPage ?? target.PageNumber,
            RequiredRole: NativeIntentRole.ReadTopology,
            SourcePage: target.PageNumber,
            LinkEncoding: ExternalAddressEncoding.LittleEndianPageNumber32);
        return new ExternalValidationOutcome(true, DiscoveredReferences: [nextTarget], VerifiedLinks: BuildLinkList(target));
    }

    private ExternalValidationOutcome ValidateAllocationMap(
        in ExternalResourceTarget target,
        ReadOnlySpan<byte> pageBytes,
        in ExternalCaptureContext context)
    {
        byte kind = pageBytes[_format.DataPage.Kind.Offset];
        if (target.Slot is not byte slot)
        {
            return kind == 0x05
                ? Valid(BuildLink(target))
                : Fail($"Allocation bitmap page {target.PageNumber} has kind 0x{kind:X2}, expected 0x05.");
        }

        if (kind != 0x01 || DataPages.IsLvalPage(pageBytes, _format))
        {
            return Fail($"Usage-map container page {target.PageNumber} must be an ordinary data page (got kind 0x{kind:X2}).");
        }
        SlotView? sv = DataPages.CheckedSlot(pageBytes, slot, _format, out string? slotFailure);
        if (sv is not { } s)
        {
            return Fail($"Usage-map slot {slot} on page {target.PageNumber}: {slotFailure}");
        }
        MapDeclaration? decl = MapDeclaration.Decode(pageBytes.Slice(s.Start, s.Length), _format, out string? declFailure);
        if (decl is null)
        {
            return Fail($"Usage-map declaration on page {target.PageNumber} slot {slot}: {declFailure}");
        }

        List<ExternalResourceTarget>? discovered = null;
        if (!decl.IsInline)
        {
            foreach (uint bitmapPage in decl.BitmapPages)
            {
                if (bitmapPage == 0)
                {
                    continue;
                }
                if (!IsPageInBounds(bitmapPage, context.MaximumPageNumber))
                {
                    return Fail($"Usage-map bitmap page {bitmapPage} is out of file bounds.");
                }
                discovered ??= [];
                discovered.Add(new ExternalResourceTarget(
                    ExternalReferenceKind.AllocationMap,
                    bitmapPage,
                    Slot: null,
                    ExpectedOwnerPage: target.ExpectedOwnerPage,
                    RequiredRole: NativeIntentRole.ReadTopology,
                    SourcePage: target.PageNumber,
                    SourceSlot: slot,
                    LinkEncoding: ExternalAddressEncoding.LittleEndianPageNumber32));
            }
        }
        return new ExternalValidationOutcome(true, DiscoveredReferences: discovered, VerifiedLinks: BuildLinkList(target));
    }

    private ExternalValidationOutcome ValidateIndexPage(
        in ExternalResourceTarget target,
        ReadOnlySpan<byte> pageBytes,
        in ExternalCaptureContext context)
    {
        IndexPage? page = IndexPages.Decode(pageBytes, _format, out string? decodeFailure);
        if (page is null)
        {
            return Fail($"Index page {target.PageNumber} failed decode: {decodeFailure}");
        }
        ulong? expectedOwner = target.ExpectedOwnerPage ?? _expectedTableDefPage;
        if (expectedOwner is ulong owner && page.Owner != owner)
        {
            return Fail($"Index page {target.PageNumber} owner {page.Owner} does not match expected TableDef {owner}.");
        }

        var discovered = new List<ExternalResourceTarget>();
        if (!page.IsLeaf)
        {
            var seenChildren = new HashSet<uint>();
            for (int i = 0; i < page.Count; i++)
            {
                IndexEntryView entry = page.Entry(i);
                if (entry.ChildPage is uint child && child != 0)
                {
                    if (!IsPageInBounds(child, context.MaximumPageNumber))
                    {
                        return Fail($"Interior index page {target.PageNumber} child {child} is out of file bounds.");
                    }
                    // BUG-CRB-018 (II-09 §21, T-LOCK-35): reject 1-hop self-cycles and duplicate child pointers on an interior page.
                    if (child == target.PageNumber)
                    {
                        return Fail($"Interior index page {target.PageNumber} forms a self-cycle.");
                    }
                    if (!seenChildren.Add(child))
                    {
                        return Fail($"Interior index page {target.PageNumber} references child page {child} more than once.");
                    }
                    discovered.Add(new ExternalResourceTarget(
                        ExternalReferenceKind.IndexPage,
                        child,
                        Slot: null,
                        ExpectedOwnerPage: expectedOwner,
                        RequiredRole: NativeIntentRole.ReadTopology,
                        SourcePage: target.PageNumber,
                        LinkEncoding: ExternalAddressEncoding.BigEndianIndexChildPage32));
                }
            }
            if (page.TailChild != 0)
            {
                if (!IsPageInBounds(page.TailChild, context.MaximumPageNumber))
                {
                    return Fail($"Interior index page {target.PageNumber} tail child {page.TailChild} is out of file bounds.");
                }
                if (page.TailChild == target.PageNumber)
                {
                    return Fail($"Interior index page {target.PageNumber} tail child forms a self-cycle.");
                }
                if (!seenChildren.Add(page.TailChild))
                {
                    return Fail($"Interior index page {target.PageNumber} tail child references page {page.TailChild} more than once.");
                }
                discovered.Add(new ExternalResourceTarget(
                    ExternalReferenceKind.IndexPage,
                    page.TailChild,
                    Slot: null,
                    ExpectedOwnerPage: expectedOwner,
                    RequiredRole: NativeIntentRole.ReadTopology,
                    SourcePage: target.PageNumber,
                    LinkEncoding: ExternalAddressEncoding.BigEndianIndexChildPage32));
            }
        }
        else
        {
            for (int i = 0; i < page.Count; i++)
            {
                IndexEntryView entry = page.Entry(i);
                if (entry.DataPage == 0 || !IsPageInBounds(entry.DataPage, context.MaximumPageNumber))
                {
                    return Fail($"Leaf index page {target.PageNumber} entry {i} points to out-of-bounds data page {entry.DataPage}.");
                }
                discovered.Add(new ExternalResourceTarget(
                    ExternalReferenceKind.IndexEntryToRoot,
                    entry.DataPage,
                    entry.RowSlot,
                    ExpectedOwnerPage: expectedOwner,
                    RequiredRole: NativeIntentRole.ReadTopology,
                    SourcePage: target.PageNumber,
                    LinkEncoding: ExternalAddressEncoding.IndexEntrySuffixPageThenSlot));
            }
        }
        return new ExternalValidationOutcome(true, DiscoveredReferences: discovered, VerifiedLinks: BuildLinkList(target));
    }

    private ExternalValidationOutcome ValidateDataPageTarget(
        in ExternalResourceTarget target,
        ReadOnlySpan<byte> pageBytes,
        in ExternalCaptureContext context,
        bool allowOverflowDiscovery)
    {
        byte kind = pageBytes[_format.DataPage.Kind.Offset];
        if (kind != 0x01 || DataPages.IsLvalPage(pageBytes, _format))
        {
            return Fail($"Data page {target.PageNumber} must be ordinary kind 0x01 (got 0x{kind:X2}, lval={DataPages.IsLvalPage(pageBytes, _format)}).");
        }
        ulong? expectedOwner = target.ExpectedOwnerPage ?? _expectedTableDefPage;
        if (expectedOwner is ulong owner)
        {
            ulong pageOwner = _format.DataPage.Owner.Read(pageBytes);
            if (pageOwner != owner)
            {
                return Fail($"Data page {target.PageNumber} owner {pageOwner} does not match expected TableDef {owner}.");
            }
        }
        if (target.Slot is not byte slot)
        {
            return Valid(BuildLink(target));
        }

        SlotView? sv = DataPages.CheckedSlot(pageBytes, slot, _format, out string? slotFailure);
        if (sv is not { } s)
        {
            return Fail($"Data page {target.PageNumber} slot {slot}: {slotFailure}");
        }
        if (allowOverflowDiscovery)
        {
            if (s.Deleted)
            {
                return Fail($"Data page {target.PageNumber} slot {slot} is marked deleted.");
            }
            if (!s.Overflow)
            {
                return Valid(BuildLink(target));
            }
            if (s.Length < 4)
            {
                return Fail($"Overflow pointer at page {target.PageNumber} slot {slot} has only {s.Length} bytes.");
            }

            (uint bodyPage, byte bodySlot) = ExternalAddressCodec.DecodeRowLocator(pageBytes.Slice(s.Start, 4));
            if (bodyPage == 0 || !IsPageInBounds(bodyPage, context.MaximumPageNumber))
            {
                return Fail($"Overflow pointer from page {target.PageNumber} slot {slot} points out of bounds to page {bodyPage}.");
            }
            var next = new ExternalResourceTarget(
                ExternalReferenceKind.RootToRelocatedBody,
                bodyPage,
                bodySlot,
                ExpectedOwnerPage: expectedOwner,
                RequiredRole: NativeIntentRole.ReadTopology,
                SourcePage: target.PageNumber,
                SourceSlot: slot,
                LinkEncoding: ExternalAddressEncoding.OverflowOrLvRowLocatorSlotThenPage);
            return new ExternalValidationOutcome(true, DiscoveredReferences: [next], VerifiedLinks: BuildLinkList(target));
        }

        // II-04 §8: a relocated overflow body slot carries DeletedFlag (0x8000) with Overflow == false and Length > 0
        // (DataPages.MarkOverflowTarget, RowResolver.Resolve). Truly deleted slots carry 0xC000 (Deleted && Overflow,
        // Length == 0).
        if (s.Overflow)
        {
            return Fail(s.Deleted
                ? $"Relocated data body at page {target.PageNumber} slot {slot} is marked deleted (0xC000)."
                : $"Relocated data body at page {target.PageNumber} slot {slot} unexpectedly carries another overflow bit.");
        }
        if (s.Length == 0)
        {
            return Fail($"Relocated data body at page {target.PageNumber} slot {slot} has zero length.");
        }
        return Valid(BuildLink(target));
    }

    private ExternalValidationOutcome ValidateLongValuePage(
        in ExternalResourceTarget target,
        ReadOnlySpan<byte> pageBytes,
        in ExternalCaptureContext context,
        bool isContinuation)
    {
        byte kind = pageBytes[_format.DataPage.Kind.Offset];
        if (kind != 0x01 || !DataPages.IsLvalPage(pageBytes, _format))
        {
            return Fail($"Long-value target page {target.PageNumber} is not an LVAL data page.");
        }
        if (target.Slot is not byte slot)
        {
            return Fail($"Long-value page {target.PageNumber} target requires a slot index.");
        }
        SlotView? sv = DataPages.CheckedSlot(pageBytes, slot, _format, out string? slotFailure);
        if (sv is not { } s)
        {
            return Fail($"LVAL page {target.PageNumber} slot {slot}: {slotFailure}");
        }
        if (s.Deleted)
        {
            return Fail($"LVAL page {target.PageNumber} slot {slot} is marked deleted.");
        }

        ExternalLongValueExpectation? expectation = target.LongValueExpectation
            ?? (_expectedLongValue is { } fallback
                ? new ExternalLongValueExpectation(
                    IsChain: fallback.Form == LongValueForm.Chain,
                    ExpectedLength: fallback.Length,
                    ExpectedStamp: fallback.OpaqueWord)
                : null);

        if (!isContinuation && expectation is { IsChain: true } chainPlan)
        {
            uint pageStamp = (uint)_format.DataPage.Stamp.Read(pageBytes);
            if (chainPlan.ExpectedStamp != 0 && pageStamp != chainPlan.ExpectedStamp)
            {
                return Fail($"LVAL root page {target.PageNumber} stamp 0x{pageStamp:X8} does not match expected chain stamp 0x{chainPlan.ExpectedStamp:X8}.");
            }
        }

        bool expectChainLink = isContinuation || expectation is { IsChain: true };
        if (!expectChainLink)
        {
            if (expectation is { IsChain: false } single && s.Length < single.ExpectedLength)
            {
                return Fail($"Single-row LVAL slot {slot} on page {target.PageNumber} length {s.Length} is shorter than expected {single.ExpectedLength}.");
            }
            return Valid(BuildLink(target));
        }

        if (s.Length < 4)
        {
            return Fail($"Chained LVAL slot {slot} on page {target.PageNumber} has only {s.Length} bytes; 4-byte continuation locator missing.");
        }
        int chunkPayload = s.Length - 4;
        if (chunkPayload == 0)
        {
            return Fail($"Chained LVAL slot {slot} on page {target.PageNumber} makes zero payload progress.");
        }

        (uint nextPage, byte nextSlot) = ExternalAddressCodec.DecodeRowLocator(pageBytes.Slice(s.Start, 4));
        if (nextPage == 0)
        {
            return Valid(BuildLink(target));
        }
        if (!IsPageInBounds(nextPage, context.MaximumPageNumber))
        {
            return Fail($"Chained LVAL continuation from page {target.PageNumber} slot {slot} points out of bounds to page {nextPage}.");
        }
        if (nextPage == target.PageNumber && nextSlot == slot)
        {
            return Fail($"Chained LVAL continuation at page {target.PageNumber} slot {slot} forms a self-cycle.");
        }

        var continuation = new ExternalResourceTarget(
            ExternalReferenceKind.LongValueContinuation,
            nextPage,
            nextSlot,
            ExpectedOwnerPage: target.ExpectedOwnerPage,
            RequiredRole: NativeIntentRole.ReadTopology,
            SourcePage: target.PageNumber,
            SourceSlot: slot,
            LinkEncoding: ExternalAddressEncoding.OverflowOrLvRowLocatorSlotThenPage,
            LongValueExpectation: expectation);
        return new ExternalValidationOutcome(true, DiscoveredReferences: [continuation], VerifiedLinks: BuildLinkList(target));
    }

    private ulong EffectivePageBound(ulong requestMaxPage)
    {
        if (_maximumPageCount is not ulong maxCount)
        {
            return requestMaxPage;
        }
        return maxCount == 0
            ? 0UL
            : Math.Min(maxCount - 1, requestMaxPage);
    }

    private bool IsPageInBounds(ulong pageNumber, ulong requestMaxPage) =>
        pageNumber <= EffectivePageBound(requestMaxPage);

    private static ExternalReferenceLink? BuildLink(in ExternalResourceTarget target) =>
        target.SourcePage == 0
            ? null
            : new ExternalReferenceLink(
                target.Kind,
                target.SourcePage,
                target.SourceSlot,
                target.PageNumber,
                target.Slot,
                target.LinkEncoding ?? ExternalAddressEncoding.OverflowOrLvRowLocatorSlotThenPage);

    private static IReadOnlyList<ExternalReferenceLink>? BuildLinkList(in ExternalResourceTarget target) =>
        BuildLink(target) is { } link ? [link] : null;

    private static ExternalValidationOutcome Valid(ExternalReferenceLink? link) =>
        new(true, VerifiedLinks: link is { } l ? [l] : null);

    private static ExternalValidationOutcome Fail(string reason) =>
        new(false, FailureReason: reason);
}

/// <summary>Reader cursor kind under <c>R-LOCK-3</c> (<c>READ-REFRESH</c>, <c>READ-SNAPSHOT</c>).</summary>
public enum ExternalCursorKind : byte
{
    TableDirect,
    Dynaset,
    Snapshot,
}

/// <summary>Observed <c>DBEngine.Idle</c> hint passed on a read/refresh check (<c>r-q2-cat-txn-lock</c>).</summary>
public enum DbIdleKind : byte
{
    None,
    Idle0,
    IdleRefreshCache8,
}

/// <summary>Outcome of evaluating <see cref="ExternalRefreshPolicy"/> before reading or invalidating external cache bindings.</summary>
public enum ExternalRefreshDecisionKind : byte
{
    KeepCached,
    RefreshFromExternal,
    ImmutableSnapshotUntilRequery,
    TransitionBand,
}

public sealed record ExternalRefreshDecision(
    ExternalRefreshDecisionKind Kind,
    bool MustInvalidateUnprotectedCache,
    string AuthorityRecord,
    string? Detail = null);

/// <summary>
/// External cache refresh policy grounding <c>R-LOCK-3</c> <c>READ-REFRESH</c>, <c>READ-SNAPSHOT</c>, and
/// <c>r-q70-rlock3</c> (II-09 §22, T-LOCK-37, T-LOCK-38, T-LOCK-40).
/// </summary>
public sealed class ExternalRefreshPolicy
{
    public const int DefaultPageTimeoutMs = 5000;
    public const int QualifiedReducedPageTimeoutMs = 2000;

    public ExternalRefreshPolicy(
        int configuredPageTimeoutMs = DefaultPageTimeoutMs,
        bool allowIdle8ImmediateBypass = false)
    {
        ConfiguredPageTimeoutMs = configuredPageTimeoutMs;
        AllowIdle8ImmediateBypass = allowIdle8ImmediateBypass;
    }

    public int ConfiguredPageTimeoutMs { get; }

    /// <summary>
    /// When true, reflects single-shot <c>DBEngine.Idle(8)</c> refresh (<c>evidence/r-q-cat-txn-lock/read-refresh-grid</c>);
    /// when false, reflects cooled-down/repeated <c>Idle(8)</c> obeying the ~4.66-4.88s page-timeout band
    /// (<c>evidence/r-lock-3-4-txn/read-refresh-elapsed</c>).
    /// </summary>
    public bool AllowIdle8ImmediateBypass { get; }

    public ExternalRefreshDecision Evaluate(
        ExternalCursorKind cursorKind,
        double elapsedSinceWindowMs,
        DbIdleKind idleKind,
        bool explicitRequery)
    {
        if (explicitRequery)
        {
            return new ExternalRefreshDecision(
                ExternalRefreshDecisionKind.RefreshFromExternal,
                MustInvalidateUnprotectedCache: true,
                AuthorityRecord: "evidence/r-lock-3-4-txn/read-refresh-elapsed",
                Detail: "Explicit Requery forces immediate external refresh regardless of cursor kind or dbPageTimeout.");
        }

        if (cursorKind == ExternalCursorKind.Snapshot)
        {
            return new ExternalRefreshDecision(
                ExternalRefreshDecisionKind.ImmutableSnapshotUntilRequery,
                MustInvalidateUnprotectedCache: false,
                AuthorityRecord: "evidence/r-q-cat-txn-lock/read-snapshot-unread-rows; evidence/r-q70-rlock3/read-path-index-relocate-coherence",
                Detail: "Snapshot cursors keep open-time rows/snapshot pages until explicit Requery even after elapsed timeout and Idle(8).");
        }

        if (idleKind == DbIdleKind.IdleRefreshCache8 && AllowIdle8ImmediateBypass)
        {
            return new ExternalRefreshDecision(
                ExternalRefreshDecisionKind.RefreshFromExternal,
                MustInvalidateUnprotectedCache: true,
                AuthorityRecord: "evidence/r-q-cat-txn-lock/read-refresh-grid",
                Detail: "Idle(8) (dbRefreshCache) with unconsumed refresh budget forces refresh without waiting for dbPageTimeout.");
        }

        if (ConfiguredPageTimeoutMs == DefaultPageTimeoutMs)
        {
            if (idleKind == DbIdleKind.IdleRefreshCache8 && elapsedSinceWindowMs >= 4660 && elapsedSinceWindowMs <= 4880)
            {
                return new ExternalRefreshDecision(
                    ExternalRefreshDecisionKind.TransitionBand,
                    MustInvalidateUnprotectedCache: false,
                    AuthorityRecord: "evidence/r-lock-3-4-txn/read-refresh-elapsed",
                    Detail: $"Elapsed {elapsedSinceWindowMs:0.#} ms sits in the observed Idle(8) transition band [4660, 4880] ms.");
            }
            if (elapsedSinceWindowMs <= 4500)
            {
                return new ExternalRefreshDecision(
                    ExternalRefreshDecisionKind.KeepCached,
                    MustInvalidateUnprotectedCache: false,
                    AuthorityRecord: "evidence/r-q2-cat-txn-lock/read-refresh-fine-grid; evidence/r-q-cat-txn-lock/read-refresh-grid",
                    Detail: "Default dbPageTimeout=5000 stays stale through 4500 ms (Idle(0) does not refresh).");
            }
            if (elapsedSinceWindowMs >= 4800)
            {
                return new ExternalRefreshDecision(
                    ExternalRefreshDecisionKind.RefreshFromExternal,
                    MustInvalidateUnprotectedCache: true,
                    AuthorityRecord: "evidence/r-q2-cat-txn-lock/read-refresh-fine-grid; evidence/r-q70-rlock3/read-path-index-relocate-coherence",
                    Detail: "Elapsed >= 4800 ms on default dbPageTimeout=5000 admits external refresh.");
            }
            return new ExternalRefreshDecision(
                ExternalRefreshDecisionKind.TransitionBand,
                MustInvalidateUnprotectedCache: false,
                AuthorityRecord: "evidence/r-q2-cat-txn-lock/read-refresh-fine-grid",
                Detail: $"Elapsed {elapsedSinceWindowMs:0.#} ms sits in the observed default dbPageTimeout=5000 transition band (4500, 4800) ms.");
        }

        if (ConfiguredPageTimeoutMs == QualifiedReducedPageTimeoutMs)
        {
            if (elapsedSinceWindowMs <= 3500)
            {
                return new ExternalRefreshDecision(
                    ExternalRefreshDecisionKind.KeepCached,
                    MustInvalidateUnprotectedCache: false,
                    AuthorityRecord: "evidence/r-q2-cat-txn-lock/read-refresh-fine-grid",
                    Detail: "Reduced dbPageTimeout=2000 still stays stale through ~3.5s (minimum observed ~3.54-4.04s).");
            }
            if (elapsedSinceWindowMs >= 4100)
            {
                return new ExternalRefreshDecision(
                    ExternalRefreshDecisionKind.RefreshFromExternal,
                    MustInvalidateUnprotectedCache: true,
                    AuthorityRecord: "evidence/r-q2-cat-txn-lock/read-refresh-fine-grid",
                    Detail: "Elapsed >= 4100 ms exceeds observed dbPageTimeout=2000 upper transition boundary (4040 ms).");
            }
            return new ExternalRefreshDecision(
                ExternalRefreshDecisionKind.TransitionBand,
                MustInvalidateUnprotectedCache: false,
                AuthorityRecord: "evidence/r-q2-cat-txn-lock/read-refresh-fine-grid",
                Detail: $"Elapsed {elapsedSinceWindowMs:0.#} ms sits in the observed dbPageTimeout=2000 transition band (3500, 4100) ms.");
        }

        return new ExternalRefreshDecision(
            ExternalRefreshDecisionKind.TransitionBand,
            MustInvalidateUnprotectedCache: false,
            AuthorityRecord: "R-LOCK-3 READ-REFRESH",
            Detail: $"NotModelled.UnobservedPageTimeout: dbPageTimeout={ConfiguredPageTimeoutMs} ms has no qualified threshold record.");
    }
}

/// <summary>
/// Full logical index-key and row-identity anchor retained across external refresh boundaries instead of trusting
/// saved physical <c>(Leaf, Ordinal)</c> offsets (II-09 §22, r-q70-rlock3/read-path-index-relocate-coherence, T-LOCK-35).
/// </summary>
public sealed record ExternalIndexAnchor(
    int IndexNumber,
    string LogicalIndexName,
    byte[] KeyBytes,
    RowToken RowIdentity,
    ulong SchemaGeneration,
    ulong ExternalBindingGeneration,
    IndexPosition? AdvisoryLeafHint = null);

public enum ExternalAnchorResumeStatus : byte
{
    ExactMatch,
    ExactMatchAfterRelocation,
    AdvancedToSuccessor,
    EndOfIndex,
    CertificateNotLive,
    SchemaChanged,
    TraversalFailed,
}

public sealed record ExternalAnchorResumeResult(
    ExternalAnchorResumeStatus Status,
    IndexPosition? Position,
    byte[]? ResolvedKeyBytes,
    string? Detail = null);

/// <summary>
/// Resumes an <see cref="IndexNavigator"/> across protected external read windows from full encoded key bytes and
/// <see cref="RowToken"/> identity, descending from the index root whenever external cache invalidation or leaf
/// relocation invalidates an advisory leaf hint (II-09 §22, T-LOCK-35).
/// </summary>
public static class ExternalAnchorResumption
{
    public static ExternalIndexAnchor? CaptureAnchor(
        IndexNavigator navigator,
        IndexPosition position,
        RowToken rowIdentity,
        int indexNumber,
        string logicalIndexName,
        ulong schemaGeneration,
        ulong externalBindingGeneration)
    {
        ArgumentNullException.ThrowIfNull(navigator);
        if (navigator.KeyBytes(position) is not byte[] copiedKey)
        {
            return null;
        }
        return new ExternalIndexAnchor(
            indexNumber,
            logicalIndexName,
            copiedKey,
            rowIdentity,
            schemaGeneration,
            externalBindingGeneration,
            position);
    }

    public static ExternalAnchorResumeResult ResumeFromAnchor(
        PageSource source,
        FormatDescriptor format,
        PhysicalIndex physicalIndex,
        uint tableDefPage,
        NativeReadCertificate certificate,
        ulong currentSchemaGeneration,
        ulong currentBindingGeneration,
        ExternalIndexAnchor anchor,
        Func<byte[], KeyBound> buildLowerBound)
    {
        ArgumentNullException.ThrowIfNull(format);
        ArgumentNullException.ThrowIfNull(physicalIndex);
        ArgumentNullException.ThrowIfNull(certificate);
        ArgumentNullException.ThrowIfNull(anchor);
        ArgumentNullException.ThrowIfNull(buildLowerBound);

        if (!certificate.IsLive)
        {
            return new ExternalAnchorResumeResult(
                ExternalAnchorResumeStatus.CertificateNotLive,
                null,
                null,
                certificate.RevocationReason ?? "NativeReadCertificate is not live.");
        }
        if (certificate.SchemaAndTopologyEvidence.TableDefPage != tableDefPage
            || (physicalIndex.RootPage != 0 && !certificate.ProtectsPage(physicalIndex.RootPage)))
        {
            return new ExternalAnchorResumeResult(
                ExternalAnchorResumeStatus.CertificateNotLive,
                null,
                null,
                $"NativeReadCertificate does not protect TableDef {tableDefPage} / index root {physicalIndex.RootPage}.");
        }
        if (currentSchemaGeneration != anchor.SchemaGeneration)
        {
            return new ExternalAnchorResumeResult(
                ExternalAnchorResumeStatus.SchemaChanged,
                null,
                null,
                $"Schema generation changed from {anchor.SchemaGeneration} to {currentSchemaGeneration}; rebind table descriptor.");
        }

        var nav = new IndexNavigator(source, format, physicalIndex, tableDefPage);
        KeyBound bound = buildLowerBound(anchor.KeyBytes);
        IndexPosition? pos = nav.LowerBound(bound);
        if (nav.LastFailure is { } fail)
        {
            return new ExternalAnchorResumeResult(
                ExternalAnchorResumeStatus.TraversalFailed,
                null,
                null,
                fail.Predicate);
        }
        if (pos is null)
        {
            return new ExternalAnchorResumeResult(ExternalAnchorResumeStatus.EndOfIndex, null, null, "No entry >= anchor key.");
        }

        // Scan entries sharing the anchored key bytes in case duplicates exist, matching RowToken.Root before advancing.
        IndexPosition? firstSuccessor = pos;
        bool bindingInvalidated = currentBindingGeneration != anchor.ExternalBindingGeneration;
        while (pos is { } cur)
        {
            if (nav.KeyEquals(cur, anchor.KeyBytes))
            {
                if (cur.Row == anchor.RowIdentity.Root)
                {
                    bool relocated = bindingInvalidated
                        || anchor.AdvisoryLeafHint is not { } hint
                        || hint.Leaf != cur.Leaf
                        || hint.Ordinal != cur.Ordinal;
                    return new ExternalAnchorResumeResult(
                        relocated ? ExternalAnchorResumeStatus.ExactMatchAfterRelocation : ExternalAnchorResumeStatus.ExactMatch,
                        cur,
                        nav.KeyBytes(cur));
                }
                pos = nav.Next(cur);
                if (nav.LastFailure is { } nextFail)
                {
                    return new ExternalAnchorResumeResult(ExternalAnchorResumeStatus.TraversalFailed, null, null, nextFail.Predicate);
                }
                continue;
            }
            break;
        }

        return new ExternalAnchorResumeResult(
            ExternalAnchorResumeStatus.AdvancedToSuccessor,
            firstSuccessor.Value,
            nav.KeyBytes(firstSuccessor.Value),
            "Anchored entry relocated or removed; positioned cleanly at successor.");
    }
}

/// <summary>Observed state of a held physical slot in a refreshed external read window (<c>R-LOCK-3</c> <c>READ-ID</c>).</summary>
public enum ExternalSlotObservationKind : byte
{
    LiveMatchingSlot,
    SlotDeleted,
    PageOrSlotMissing,
    ExternallyReusedWithoutIdentityProof,
}

public sealed record ExternalObservedSlotState(
    ExternalSlotObservationKind Kind,
    long? ObservedPrimaryKey = null);

public enum ExternalIdentityStatus : byte
{
    Live,
    Deleted,              // DAO 3167 "Record is deleted." (0x800A0C5F) while bookmark stays valid
    UnqualifiedReuse,     // T-LOCK-39 honest refusal: external same-slot reuse without qualified external identity
    CertificateNotLive,
}

public sealed record ExternalHeldKeysetEntry(
    byte[] BookmarkBytes,
    RowToken OriginalToken,
    long PrimaryKeyValue);

public sealed record ExternalIdentityResolution(
    ExternalIdentityStatus Status,
    byte[] BookmarkBytes,
    RowToken? ActiveToken,
    int? ErrorCode = null,
    int? HResult = null,
    string? ErrorMessage = null);

/// <summary>
/// External identity reconciliation for held dynaset keyset entries (<c>R-LOCK-3</c> <c>READ-ID</c>,
/// <c>r-q-cat-txn-lock/read-id-delete-reinsert-late</c>, T-LOCK-39). Never relies on primary-key equality or a
/// fabricated local allocation-incarnation counter to declare a deleted/reinserted or reused slot identical.
/// </summary>
public sealed class ExternalIdentityTracker
{
    private readonly List<ExternalHeldKeysetEntry> _entries;

    public ExternalIdentityTracker(IEnumerable<ExternalHeldKeysetEntry> initialEntries)
    {
        ArgumentNullException.ThrowIfNull(initialEntries);
        _entries = [.. initialEntries];
    }

    public IReadOnlyList<ExternalHeldKeysetEntry> Entries => _entries;

    public ExternalIdentityResolution ResolveHeldEntry(
        int entryIndex,
        IReadOnlyDictionary<RowId, ExternalObservedSlotState> observedSlots,
        IReadOnlySet<long> activePrimaryKeysInTable,
        NativeReadCertificate certificate)
    {
        ArgumentNullException.ThrowIfNull(observedSlots);
        ArgumentNullException.ThrowIfNull(activePrimaryKeysInTable);
        ArgumentNullException.ThrowIfNull(certificate);
        if (entryIndex < 0 || entryIndex >= _entries.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(entryIndex));
        }

        ExternalHeldKeysetEntry entry = _entries[entryIndex];
        if (!certificate.IsLive)
        {
            return new ExternalIdentityResolution(
                ExternalIdentityStatus.CertificateNotLive,
                entry.BookmarkBytes,
                null,
                ErrorMessage: "NativeReadCertificate is not live for held identity reconciliation.");
        }

        if (!observedSlots.TryGetValue(entry.OriginalToken.Root, out ExternalObservedSlotState? obs)
            || obs.Kind is ExternalSlotObservationKind.SlotDeleted or ExternalSlotObservationKind.PageOrSlotMissing)
        {
            // Even when activePrimaryKeysInTable contains entry.PrimaryKeyValue (same PK reinserted at a new slot,
            // e.g. r-q-cat-txn-lock/read-id-delete-reinsert-late where ID=5 moved from 01070000 to 01030000), the held
            // keyset bookmark retains 01070000 and reading fields throws 3167 "Record is deleted." until Requery.
            return new ExternalIdentityResolution(
                ExternalIdentityStatus.Deleted,
                entry.BookmarkBytes,
                null,
                ErrorCode: ExternalCoherentErrors.RecordDeleted,
                HResult: unchecked((int)0x800A0C5F),
                ErrorMessage: "Record is deleted.");
        }

        if (obs.Kind == ExternalSlotObservationKind.ExternallyReusedWithoutIdentityProof
            || !certificate.RetainedIdentityEvidence.IsIdentityQualified
            || (obs.ObservedPrimaryKey is long observedPk && observedPk != entry.PrimaryKeyValue))
        {
            return new ExternalIdentityResolution(
                ExternalIdentityStatus.UnqualifiedReuse,
                entry.BookmarkBytes,
                null,
                ErrorMessage: "NotModelled.UnqualifiedExternalSlotReuse: external slot reuse lacks qualified external identity evidence (T-LOCK-39).");
        }

        return new ExternalIdentityResolution(
            ExternalIdentityStatus.Live,
            entry.BookmarkBytes,
            entry.OriginalToken);
    }

    /// <summary>Rebuild the keyset on explicit <c>Requery</c>, binding freshly captured bookmarks/tokens.</summary>
    public void RebuildOnRequery(IReadOnlyList<ExternalHeldKeysetEntry> refreshedEntries)
    {
        ArgumentNullException.ThrowIfNull(refreshedEntries);
        _entries.Clear();
        _entries.AddRange(refreshedEntries);
    }
}

public sealed record ExternalSpooledRow(
    RowToken Token,
    ReadOnlyMemory<byte> OwnedRowBytes,
    ulong CapturedAtGeneration);

/// <summary>
/// Bounded immutable snapshot/source spool captured strictly inside a live <see cref="NativeReadCertificate"/> without
/// eagerly evaluating query predicates or user callbacks during native protection (II-09 §22, T-LOCK-38, T-LOCK-41).
/// </summary>
public sealed class ExternalSourceSpool
{
    private readonly int _maxRows;
    private readonly long _maxBytes;
    private readonly List<ExternalSpooledRow> _rows = [];
    private long _ownedBytes;

    public ExternalSourceSpool(int maxRows, long maxBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRows);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        _maxRows = maxRows;
        _maxBytes = maxBytes;
    }

    public bool IsSealed { get; private set; }

    public NativeReadCertificate? BoundCertificate { get; private set; }

    public IReadOnlyList<ExternalSpooledRow> Rows => IsSealed ? _rows : [];

    public long OwnedBytes => IsSealed ? _ownedBytes : 0;

    /// <summary>
    /// Capture owned immutable row slices under a live <see cref="NativeReadCertificate"/> without executing any query
    /// predicates or expressions. Exceeding <c>maxRows</c> or <c>maxBytes</c> clears any partial rows cleanly.
    /// </summary>
    public bool TryCaptureUnderProtection(
        NativeReadCertificate certificate,
        IEnumerable<(RowToken Token, ReadOnlyMemory<byte> SourceBytes)> sourceRows,
        out string? failureReason)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        ArgumentNullException.ThrowIfNull(sourceRows);

        _rows.Clear();
        _ownedBytes = 0;
        IsSealed = false;
        BoundCertificate = null;

        if (!certificate.IsLive)
        {
            failureReason = "Cannot capture snapshot source spool under an uncertified or revoked read window.";
            return false;
        }

        ulong generation = certificate.AdmittedReadBoundary.BoundaryEpoch;
        try
        {
            foreach ((RowToken token, ReadOnlyMemory<byte> slice) in sourceRows)
            {
                if (!certificate.IsLive)
                {
                    AbortCapture();
                    failureReason = "Native read protection lapsed mid-spool capture.";
                    return false;
                }
                if (_rows.Count + 1 > _maxRows)
                {
                    AbortCapture();
                    failureReason = $"External source spool exceeded MaxRows={_maxRows}.";
                    return false;
                }
                if (_ownedBytes + slice.Length > _maxBytes)
                {
                    AbortCapture();
                    failureReason = $"External source spool exceeded MaxBytes={_maxBytes}.";
                    return false;
                }
                byte[] ownedCopy = slice.ToArray();
                _rows.Add(new ExternalSpooledRow(token, ownedCopy, generation));
                _ownedBytes += ownedCopy.Length;
            }
        }
        catch
        {
            AbortCapture();
            throw;
        }

        BoundCertificate = certificate;
        IsSealed = true;
        failureReason = null;
        return true;
    }

    public void ResetForRequery()
    {
        _rows.Clear();
        _ownedBytes = 0;
        IsSealed = false;
        BoundCertificate = null;
    }

    /// <summary>
    /// Evaluate a predicate or projection strictly AFTER native capture has sealed and outside any internal cache
    /// latch, revalidating cursor/database lifetime around each callback (T-LOCK-38, T-LOCK-41).
    /// </summary>
    public (ExternalContinuationStatus Status, IReadOnlyList<TResult> Results) EvaluateAfterSeal<TResult>(
        Func<ExternalSpooledRow, TResult> projector,
        ExternalCursorLifetime? cursorLifetime = null)
    {
        ArgumentNullException.ThrowIfNull(projector);
        if (!IsSealed)
        {
            return (ExternalContinuationStatus.Invalidated3420, []);
        }
        ExternalSpooledRow[] snapshot = [.. _rows];
        if (cursorLifetime is null)
        {
            var outputs = new List<TResult>(snapshot.Length);
            foreach (ExternalSpooledRow row in snapshot)
            {
                outputs.Add(projector(row));
            }
            return (ExternalContinuationStatus.Completed, outputs);
        }

        var collected = new List<TResult>(snapshot.Length);
        ExternalContinuationStatus status = cursorLifetime.InvokeWithRevalidation(
            snapshot,
            row =>
            {
                collected.Add(projector(row));
            });
        return (status, collected);
    }

    private void AbortCapture()
    {
        _rows.Clear();
        _ownedBytes = 0;
        IsSealed = false;
        BoundCertificate = null;
    }
}

public enum ExternalContinuationStatus : byte
{
    Completed,
    Invalidated3420,
    InterruptedByRequery,
    InterruptedBySchemaChange,
}

/// <summary>
/// Coordinated database lifetime tracking all open <see cref="ExternalCursorLifetime"/> instances (parent and
/// clones) so <c>Database.Close</c> invalidates all active cursors with <c>3420</c> and releases any pending locks
/// (<c>r-q70-rlock3/read-life-close-clone-rollback</c>).
/// </summary>
public sealed class ExternalDatabaseLifetime
{
    private readonly object _latch = new();
    private readonly List<ExternalCursorLifetime> _cursors = [];
    private readonly LocalLockManager? _lockManager;
    private long _schemaGeneration = 1;
    private bool _closed;

    public ExternalDatabaseLifetime(ulong databaseIncarnation, LocalLockManager? lockManager = null)
    {
        DatabaseIncarnation = databaseIncarnation;
        _lockManager = lockManager;
    }

    public ulong DatabaseIncarnation { get; }

    public ulong SchemaGeneration => (ulong)Volatile.Read(ref _schemaGeneration);

    public bool IsOpen
    {
        get
        {
            lock (_latch)
            {
                return !_closed;
            }
        }
    }

    internal LocalLockManager? LockManager => _lockManager;

    public ExternalCursorLifetime OpenCursor(LockerId lockerId, ExternalCursorKind kind)
    {
        lock (_latch)
        {
            ThrowIfClosedLocked();
            var cursor = new ExternalCursorLifetime(this, lockerId, kind, isClone: false, SchemaGeneration);
            _cursors.Add(cursor);
            return cursor;
        }
    }

    internal ExternalCursorLifetime RegisterClone(ExternalCursorLifetime parent, LockerId cloneLockerId)
    {
        lock (_latch)
        {
            ThrowIfClosedLocked();
            var clone = new ExternalCursorLifetime(this, cloneLockerId, parent.CursorKind, isClone: true, SchemaGeneration);
            _cursors.Add(clone);
            return clone;
        }
    }

    internal void UnregisterCursor(ExternalCursorLifetime cursor)
    {
        lock (_latch)
        {
            _cursors.Remove(cursor);
        }
    }

    public void AdvanceSchemaGeneration() => Interlocked.Increment(ref _schemaGeneration);

    /// <summary>
    /// Record an external <c>Rollback</c>; open reader cursors (table, dynaset, snapshot, clone) remain valid
    /// (<c>r-q70-rlock3/read-life-close-clone-rollback</c> calls 19..24).
    /// </summary>
    public void NotifyExternalRollback()
    {
        // Deliberately preserves open cursor lifetimes and their bookmarks/snapshots.
    }

    /// <summary>Close the database and invalidate all held cursors and their pending locks (<c>3420</c>).</summary>
    public void CloseDatabase()
    {
        ExternalCursorLifetime[] toClose;
        lock (_latch)
        {
            if (_closed)
            {
                return;
            }
            _closed = true;
            toClose = [.. _cursors];
        }
        foreach (ExternalCursorLifetime cursor in toClose)
        {
            cursor.Close();
        }
    }

    private void ThrowIfClosedLocked()
    {
        if (_closed)
        {
            throw new InvalidOperationException("Database is closed (3420 Object invalid or no longer set.).");
        }
    }
}

/// <summary>
/// Independent parent/clone cursor lifetime supporting <c>Close</c> (<c>3420</c> on the closed handle only while
/// clones remain usable), immediate pending-edit lock release on <c>Close</c>, and zero-latch post-callout
/// revalidation (R-LOCK-3 <c>READ-LIFE</c>, <c>r-q70-rlock3/read-life-close-clone-rollback</c>, T-LOCK-41).
/// </summary>
public sealed class ExternalCursorLifetime
{
    private readonly ExternalDatabaseLifetime _database;
    private readonly object _latch = new();
    private bool _closed;
    private ulong _requeryGeneration = 1;
    private List<LockResource>? _heldPendingEditResources;

    internal ExternalCursorLifetime(
        ExternalDatabaseLifetime database,
        LockerId lockerId,
        ExternalCursorKind cursorKind,
        bool isClone,
        ulong schemaGeneration)
    {
        _database = database;
        LockerId = lockerId;
        CursorKind = cursorKind;
        IsClone = isClone;
        BoundSchemaGeneration = schemaGeneration;
    }

    public LockerId LockerId { get; }

    public ExternalCursorKind CursorKind { get; }

    public bool IsClone { get; }

    public ulong BoundSchemaGeneration { get; private set; }

    public ulong RequeryGeneration
    {
        get
        {
            lock (_latch)
            {
                return _requeryGeneration;
            }
        }
    }

    public bool IsUsable => _database.IsOpen && !IsClosed;

    public bool IsClosed
    {
        get
        {
            lock (_latch)
            {
                return _closed;
            }
        }
    }

    public ExternalCursorLifetime Clone(LockerId cloneLockerId)
    {
        if (!TryValidateUsable(out int? error, out string? msg))
        {
            throw new InvalidOperationException($"{error}: {msg}");
        }
        return _database.RegisterClone(this, cloneLockerId);
    }

    public bool TryValidateUsable(out int? errorCode, out string? message)
    {
        if (!_database.IsOpen || IsClosed)
        {
            errorCode = ExternalCoherentErrors.ObjectInvalidOrNoLongerSet;
            message = "Object invalid or no longer set.";
            return false;
        }
        errorCode = null;
        message = null;
        return true;
    }

    public bool TryEnterPendingEdit(ReadOnlySpan<LockResource> resources, ILockScheduler? scheduler = null)
    {
        if (!TryValidateUsable(out _, out _))
        {
            return false;
        }
        LockResource[] requested = resources.ToArray();
        if (_database.LockManager is { } manager)
        {
            LockAcquisition result = manager.Acquire(
                LockerId,
                requested,
                LockLifetime.PendingEdit,
                LockWaitPolicy.NoWait,
                scheduler ?? ImmediateNoWaitScheduler.Instance);
            if (!result.Granted)
            {
                return false;
            }
            bool closedRace = false;
            lock (_latch)
            {
                if (_closed || !_database.IsOpen)
                {
                    closedRace = true;
                }
                else
                {
                    _heldPendingEditResources ??= [];
                    _heldPendingEditResources.AddRange(requested);
                }
            }
            if (closedRace)
            {
                manager.Release(LockerId, requested, LockLifetime.PendingEdit);
                return false;
            }
            return true;
        }
        lock (_latch)
        {
            if (_closed || !_database.IsOpen)
            {
                return false;
            }
            _heldPendingEditResources ??= [];
            _heldPendingEditResources.AddRange(requested);
        }
        return true;
    }

    /// <summary>Release only this cursor's pending-edit lock resources on Update/CancelUpdate, preserving sibling/clone locks.</summary>
    public void ExitPendingEdit()
    {
        LockResource[]? toRelease;
        lock (_latch)
        {
            if (_heldPendingEditResources is not { Count: > 0 })
            {
                return;
            }
            toRelease = [.. _heldPendingEditResources];
            _heldPendingEditResources.Clear();
        }
        if (_database.LockManager is { } manager)
        {
            manager.Release(LockerId, toRelease, LockLifetime.PendingEdit);
        }
    }

    public void NotifyRequery()
    {
        lock (_latch)
        {
            if (!_closed)
            {
                _requeryGeneration++;
                BoundSchemaGeneration = _database.SchemaGeneration;
            }
        }
    }

    /// <summary>
    /// Close ONLY this cursor handle (parent or clone) and immediately release any pending-edit lock owned by it,
    /// leaving sibling parent/clone handles and their pending-edit locks intact (<c>r-q70-rlock3/read-life-close-clone-rollback</c>).
    /// </summary>
    public void Close()
    {
        LockResource[]? toRelease;
        lock (_latch)
        {
            if (_closed)
            {
                return;
            }
            _closed = true;
            toRelease = _heldPendingEditResources is { Count: > 0 } ? [.. _heldPendingEditResources] : null;
            _heldPendingEditResources?.Clear();
        }
        if (toRelease is not null && _database.LockManager is { } manager)
        {
            manager.Release(LockerId, toRelease, LockLifetime.PendingEdit);
        }
        _database.UnregisterCursor(this);
    }

    /// <summary>
    /// Deliver owned immutable items to an external callback/provider with ZERO internal latches held during the
    /// callback, and revalidate database/cursor usability, requery generation, and schema generation after every
    /// callback before continuing (T-LOCK-41).
    /// </summary>
    public ExternalContinuationStatus InvokeWithRevalidation<T>(
        IEnumerable<T> ownedItems,
        Action<T> callback,
        Action? verifyNoInternalLocksHeldDuringCallback = null)
    {
        ArgumentNullException.ThrowIfNull(ownedItems);
        ArgumentNullException.ThrowIfNull(callback);

        ulong expectedRequery;
        ulong expectedSchema;
        lock (_latch)
        {
            if (!_database.IsOpen || _closed)
            {
                return ExternalContinuationStatus.Invalidated3420;
            }
            expectedRequery = _requeryGeneration;
            expectedSchema = BoundSchemaGeneration;
            if (_database.SchemaGeneration != expectedSchema)
            {
                return ExternalContinuationStatus.InterruptedBySchemaChange;
            }
        }

        foreach (T item in ownedItems)
        {
            if (!TryValidateContinuation(expectedRequery, expectedSchema, out ExternalContinuationStatus preStatus))
            {
                return preStatus;
            }

            // Deliberately outside _latch: zero internal locks/latches are held across the provider/UDF callback.
            System.Diagnostics.Debug.Assert(!Monitor.IsEntered(_latch));
            verifyNoInternalLocksHeldDuringCallback?.Invoke();
            callback(item);

            if (!TryValidateContinuation(expectedRequery, expectedSchema, out ExternalContinuationStatus postStatus))
            {
                return postStatus;
            }
        }
        return ExternalContinuationStatus.Completed;
    }

    private bool TryValidateContinuation(
        ulong expectedRequery,
        ulong expectedSchema,
        out ExternalContinuationStatus failureStatus)
    {
        if (!_database.IsOpen)
        {
            failureStatus = ExternalContinuationStatus.Invalidated3420;
            return false;
        }
        lock (_latch)
        {
            if (_closed)
            {
                failureStatus = ExternalContinuationStatus.Invalidated3420;
                return false;
            }
            if (_requeryGeneration != expectedRequery)
            {
                failureStatus = ExternalContinuationStatus.InterruptedByRequery;
                return false;
            }
            if (_database.SchemaGeneration != expectedSchema)
            {
                failureStatus = ExternalContinuationStatus.InterruptedBySchemaChange;
                return false;
            }
        }
        failureStatus = ExternalContinuationStatus.Completed;
        return true;
    }

    private sealed class ImmediateNoWaitScheduler : ILockScheduler
    {
        public static ImmediateNoWaitScheduler Instance { get; } = new();
        public void Wait(LockerId waiter, LockConflict conflict, TimeSpan delay) { }
    }
}
