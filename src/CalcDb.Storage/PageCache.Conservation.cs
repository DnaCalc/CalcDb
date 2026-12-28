using System.Numerics;

namespace CalcDb.Storage;

/// <summary>
/// The conservation state of a cache after a trace (II-03 §8): every count the book asks to be conserved, and the
/// invariant violations found. A quiescent cache has no pins, tokens, permits, reservations, hold or gate.
/// </summary>
public sealed record CacheConservation
{
    public required int Pins { get; init; }
    public required int LoadTokens { get; init; }
    public required int NativePermits { get; init; }
    public required int ReservedFrames { get; init; }
    public required int Views { get; init; }

    /// <summary>Image records whose source is a spill record; equal to the store's live records when conserved.</summary>
    public required int SpillRecords { get; init; }

    /// <summary>Owner references held (overlay revisions, scope-before images, view history, preservation).</summary>
    public required int Owners { get; init; }

    public required bool AdmissionHeld { get; init; }
    public required bool GateHeld { get; init; }
    public required string? Restriction { get; init; }
    public required IReadOnlyList<string> Violations { get; init; }

    public bool Quiescent => Pins == 0 && LoadTokens == 0 && NativePermits == 0 && ReservedFrames == 0 && !AdmissionHeld && !GateHeld;
}

public sealed partial class PageCache
{
    /// <summary>Audit the cache's ownership state: counts, and every invariant it breaks (none when conserved).</summary>
    public CacheConservation CheckConservation()
    {
        lock (_latch)
        {
            List<string> violations = [];
            int pins = 0, reserved = 0, free = 0, scanFrames = 0;
            if (_allocatedSlots < 0 || _allocatedSlots > _slots.Length)
            {
                violations.Add($"Allocated slot count {_allocatedSlots} is outside 0..{_slots.Length}.");
            }
            int boundedAllocated = Math.Clamp(_allocatedSlots, 0, _slots.Length);
            for (int i = 0; i < boundedAllocated; i++)
            {
                FrameSlot? f = _slots[i];
                if (f is null)
                {
                    violations.Add($"Allocated slot {i} has no FrameSlot instance.");
                    continue;
                }
                pins += f.Pins;
                if (BitOperations.PopCount(f.LeaseMask) > f.Pins)
                {
                    violations.Add($"Frame {i} tracks {BitOperations.PopCount(f.LeaseMask)} active leases for {f.Pins} pins.");
                }
                if (f.State == FrameState.Immutable && f.Class == AdmissionClass.Scan)
                {
                    scanFrames++;
                }
                switch (f.State)
                {
                    case FrameState.Free:
                        free++;
                        if (f.Record is not null || f.Pins != 0 || f.LeaseMask != 0 || f.IoReferences != 0 || f.Handoff != 0)
                        {
                            violations.Add($"Free frame {i} still has a binding, pins, I/O or a handoff.");
                        }
                        break;
                    case FrameState.Reserved:
                        reserved++;
                        break;
                    case FrameState.Loading:
                        if (f.Record?.Loading is not { } token || token.Frame.Slot != i)
                        {
                            violations.Add($"Loading frame {i} has no load token naming it.");
                        }
                        break;
                    default:
                        if (f.Record?.Ready is not { } ready || ready.Slot != i || ready.Generation != f.Generation)
                        {
                            violations.Add($"Resident frame {i} is not the ready frame of its image.");
                        }
                        if (f.IoReferences != 0 && f.State != FrameState.SpillInFlight)
                        {
                            violations.Add($"Frame {i} keeps an I/O reference outside I/O.");
                        }
                        break;
                }
            }
            for (int i = boundedAllocated; i < _slots.Length; i++)
            {
                if (_slots[i] is not null)
                {
                    violations.Add($"Unallocated tail slot {i} already holds a FrameSlot instance.");
                }
            }
            if (free != _free.Count)
            {
                violations.Add($"{free} free frames but {_free.Count} on the free list.");
            }
            if (pins != _livePins)
            {
                violations.Add($"Frames hold {pins} pins but {_livePins} pins are live.");
            }
            if (reserved != _reserved)
            {
                violations.Add($"{reserved} reserved frames but {_reserved} reservations.");
            }
            if (scanFrames != _scanFrames)
            {
                violations.Add($"{scanFrames} Scan-class immutable frames but _scanFrames is {_scanFrames}.");
            }

            // Audit the intrusive _reclaimablePrivateHead doubly-linked list for cycles, reciprocal links, bounds,
            // exact membership, and eligibility (Wave 18).
            HashSet<int>? visitedReclaimable = null;
            int expectedPrev = -1;
            int cur = _reclaimablePrivateHead;
            while (cur >= 0)
            {
                if (cur >= boundedAllocated || _slots[cur] is not { } rf)
                {
                    violations.Add($"Reclaimable-private list node {cur} is outside allocated slots 0..{boundedAllocated - 1}.");
                    break;
                }
                visitedReclaimable ??= [];
                if (!visitedReclaimable.Add(cur))
                {
                    violations.Add($"Reclaimable-private list contains a cycle at slot {cur}.");
                    break;
                }
                if (!rf.InReclaimablePrivate)
                {
                    violations.Add($"Reclaimable-private list slot {cur} has InReclaimablePrivate=false.");
                }
                if (rf.ReclaimablePrivatePrev != expectedPrev)
                {
                    violations.Add($"Reclaimable-private list slot {cur} has Prev={rf.ReclaimablePrivatePrev}, expected {expectedPrev}.");
                }
                if (rf.Pins != 0 || rf.IoReferences != 0 || rf.Handoff != 0
                    || rf.State is not (FrameState.Immutable or FrameState.MutablePrivate)
                    || rf.Record is not { Source: ImageSource.ResidentOnly, Owners: 0, Loading: null, Spill: null, Ready: { } rr } rec
                    || rr.Slot != cur
                    || rr.Generation != rf.Generation)
                {
                    violations.Add($"Reclaimable-private list slot {cur} is not eligible for private recycling (state={rf.State}, pins={rf.Pins}, io={rf.IoReferences}, handoff={rf.Handoff}).");
                }
                else
                {
                    ulong pg = rec.Id.Page.PageNumber;
                    ImageId currImg = _pages.TryGetValue(pg, out PageEntry? pe) ? pe.Current : DefaultImage(pg);
                    if (rec.Id == currImg || NativeBacks(rec.Id))
                    {
                        violations.Add($"Reclaimable-private list slot {cur} holds current or native-backed image {rec.Id}.");
                    }
                }
                expectedPrev = cur;
                cur = rf.ReclaimablePrivateNext;
            }
            for (int i = 0; i < boundedAllocated; i++)
            {
                if (_slots[i] is not { } f)
                {
                    continue;
                }
                bool inWalk = visitedReclaimable is not null && visitedReclaimable.Contains(i);
                if (f.InReclaimablePrivate && !inWalk)
                {
                    violations.Add($"Slot {i} has InReclaimablePrivate=true but is not reachable from _reclaimablePrivateHead.");
                }
                if (!f.InReclaimablePrivate && (f.ReclaimablePrivatePrev != -1 || f.ReclaimablePrivateNext != -1))
                {
                    violations.Add($"Slot {i} has InReclaimablePrivate=false but non-sentinel links ({f.ReclaimablePrivatePrev}, {f.ReclaimablePrivateNext}).");
                }
            }

            int tokens = 0, nativeTokens = 0, spillRecords = 0, owners = 0;
            foreach (ImageRecord record in _directory.Values)
            {
                if (record.Loading is { } token)
                {
                    tokens++;
                    nativeTokens += token.Kind == LoadKind.Native ? 1 : 0;
                }
                if (record.Source == ImageSource.Spill)
                {
                    spillRecords++;
                    if (record.Spill is null)
                    {
                        violations.Add($"Image {record.Id} has a spill source but no locator.");
                    }
                }
                owners += record.Owners;
                if (record.Owners > 0 && record.Ready is null && record.Loading is null && record.Source != ImageSource.Spill)
                {
                    violations.Add($"Image {record.Id} is owned but has no frame, load or spill record: its bytes are lost.");
                }
                if (record.Ready is { } ready && (ready.Slot < 0 || ready.Slot >= boundedAllocated || _slots[ready.Slot]?.Record != record))
                {
                    violations.Add($"Image {record.Id} names frame {ready.Slot}, which is bound elsewhere.");
                }
            }
            if (tokens != _liveTokens)
            {
                violations.Add($"{tokens} load tokens installed but {_liveTokens} live.");
            }
            int permits = _pages.Values.Sum(e => e.ActiveLoads);
            if (permits != nativeTokens)
            {
                violations.Add($"{permits} native-source permits for {nativeTokens} native loads.");
            }
            if (_spill is not null && _spill.LiveRecords != spillRecords)
            {
                violations.Add($"The spill store holds {_spill.LiveRecords} records but {spillRecords} images name one.");
            }

            // Every owner reference has a holder: an overlay revision or scope-before, a non-current history version,
            // or a publication's preservation.
            Dictionary<ImageId, int> expected = [];
            void Expect(ImageId image) => expected[image] = expected.GetValueOrDefault(image) + 1;
            void AuditOverlay(PrivateOverlay overlay)
            {
                Dictionary<int, HashSet<ulong>> expectedScopePages = [];
                foreach ((ulong pageNumber, OverlayPage page) in overlay.Pages)
                {
                    Expect(page.Current);
                    int actualStructural = 0;
                    int expectedAnchor = -1;
                    for (int d = 0; d < page.Deltas.Count; d++)
                    {
                        (IPageDelta delta, byte[]? seen) = page.Deltas[d];
                        if (!delta.PreservesTableDefMapLocators)
                        {
                            actualStructural++;
                        }
                        if (delta.ReplacesPage || !delta.IsDeterministicWholePageCompactable)
                        {
                            expectedAnchor = -1;
                        }
                        else if (ReferenceEquals(seen, OverlayPage.DerivedWholePageSeen))
                        {
                            if (expectedAnchor < 0 || delta.Footprint != DeltaFootprint.WholePage)
                            {
                                violations.Add($"Overlay page {pageNumber} delta {d} has DerivedWholePageSeen without a preceding concrete whole-page anchor.");
                            }
                        }
                        else if (expectedAnchor < 0
                            && delta.Footprint == DeltaFootprint.WholePage
                            && seen is not null
                            && seen.Length == PageSize)
                        {
                            expectedAnchor = d;
                        }
                    }
                    if (page.StructuralDeltaCount != actualStructural)
                    {
                        violations.Add($"Overlay page {pageNumber} StructuralDeltaCount {page.StructuralDeltaCount} differs from actual {actualStructural}.");
                    }
                    if (page.WholePageAnchorIndex != expectedAnchor)
                    {
                        violations.Add($"Overlay page {pageNumber} WholePageAnchorIndex {page.WholePageAnchorIndex} differs from actual {expectedAnchor}.");
                    }
                    int prevScope = 0;
                    int prevDeltaStart = 0;
                    int prevStructuralStart = 0;
                    foreach (ScopeBefore entry in page.Befores)
                    {
                        if (entry.Scope <= prevScope || entry.Scope > overlay.Depth)
                        {
                            violations.Add($"Overlay page {pageNumber} has out-of-order scope-before {entry.Scope} (prev {prevScope}, depth {overlay.Depth}).");
                        }
                        if (entry.DeltaStart < prevDeltaStart || entry.DeltaStart > page.Deltas.Count)
                        {
                            violations.Add($"Overlay page {pageNumber} scope {entry.Scope} has invalid DeltaStart {entry.DeltaStart} (prev {prevDeltaStart}, count {page.Deltas.Count}).");
                        }
                        if (entry.StructuralDeltaStart < prevStructuralStart || entry.StructuralDeltaStart > page.StructuralDeltaCount)
                        {
                            violations.Add($"Overlay page {pageNumber} scope {entry.Scope} has invalid StructuralDeltaStart {entry.StructuralDeltaStart} (prev {prevStructuralStart}, count {page.StructuralDeltaCount}).");
                        }
                        else if (entry.DeltaStart >= 0 && entry.DeltaStart <= page.Deltas.Count)
                        {
                            int expectedPrefixStructural = 0;
                            int expectedPrefixAnchor = -1;
                            for (int d = 0; d < entry.DeltaStart; d++)
                            {
                                (IPageDelta delta, byte[]? seen) = page.Deltas[d];
                                if (!delta.PreservesTableDefMapLocators)
                                {
                                    expectedPrefixStructural++;
                                }
                                if (delta.ReplacesPage || !delta.IsDeterministicWholePageCompactable)
                                {
                                    expectedPrefixAnchor = -1;
                                }
                                else if (expectedPrefixAnchor < 0
                                    && delta.Footprint == DeltaFootprint.WholePage
                                    && seen is not null
                                    && !ReferenceEquals(seen, OverlayPage.DerivedWholePageSeen)
                                    && seen.Length == PageSize)
                                {
                                    expectedPrefixAnchor = d;
                                }
                            }
                            if (entry.StructuralDeltaStart != expectedPrefixStructural)
                            {
                                violations.Add($"Overlay page {pageNumber} scope {entry.Scope} StructuralDeltaStart {entry.StructuralDeltaStart} differs from prefix structural count {expectedPrefixStructural} before delta {entry.DeltaStart}.");
                            }
                            if (entry.WholePageAnchorStart != expectedPrefixAnchor)
                            {
                                violations.Add($"Overlay page {pageNumber} scope {entry.Scope} WholePageAnchorStart {entry.WholePageAnchorStart} differs from prefix anchor {expectedPrefixAnchor} before delta {entry.DeltaStart}.");
                            }
                        }
                        prevScope = entry.Scope;
                        prevDeltaStart = entry.DeltaStart;
                        prevStructuralStart = entry.StructuralDeltaStart;
                        if (!expectedScopePages.TryGetValue(entry.Scope, out HashSet<ulong>? set))
                        {
                            expectedScopePages[entry.Scope] = set = [];
                        }
                        set.Add(pageNumber);
                        if (entry.Before is { } image)
                        {
                            Expect(image);
                        }
                    }
                }
                for (int i = 0; i < overlay.ScopePages.Count; i++)
                {
                    int scope = i + 1;
                    List<ulong> recorded = overlay.ScopePages[i];
                    if (scope > overlay.Depth)
                    {
                        if (recorded.Count != 0)
                        {
                            violations.Add($"Overlay inactive scope {scope} retains {recorded.Count} pages (depth {overlay.Depth}).");
                        }
                        continue;
                    }
                    HashSet<ulong>? expectedForScope = expectedScopePages.GetValueOrDefault(scope);
                    int expectedCount = expectedForScope?.Count ?? 0;
                    if (recorded.Count != expectedCount || (expectedForScope is not null && !expectedForScope.SetEquals(recorded)))
                    {
                        violations.Add($"Overlay scope {scope} tracked {recorded.Count} pages but {expectedCount} pages hold a scope-before for it.");
                    }
                }
            }
            foreach (PrivateOverlay overlay in _overlays)
            {
                AuditOverlay(overlay);
            }
            foreach (PrivateOverlay overlay in _transientOverlays)
            {
                AuditOverlay(overlay);
            }
            foreach (ulong pageNumber in _historyPages)
            {
                List<PageVersion> versions = _pages[pageNumber].Versions!;
                for (int i = 0; i < versions.Count - 1; i++)
                {
                    Expect(versions[i].Image);
                }
            }
            if (_gate is { } attempt)
            {
                foreach (AttemptPage page in attempt.Pages)
                {
                    if (page.OwnsOld)
                    {
                        Expect(page.Old);
                    }
                    if (page.FinalImage is { } finalImage)
                    {
                        Expect(finalImage);
                    }
                }
            }
            foreach (ImageRecord record in _directory.Values)
            {
                if (record.Owners != expected.GetValueOrDefault(record.Id))
                {
                    violations.Add($"Image {record.Id} has {record.Owners} owners; its holders account for {expected.GetValueOrDefault(record.Id)}.");
                }
                expected.Remove(record.Id);
            }
            foreach (ImageId missing in expected.Keys)
            {
                violations.Add($"Image {missing} is held but has no record.");
            }

            int views = _viewSerials.Values.Sum();
            if (views != _viewCount)
            {
                violations.Add($"{views} view registrations by serial but {_viewCount} views.");
            }
            return new CacheConservation
            {
                Pins = pins,
                LoadTokens = tokens,
                NativePermits = permits,
                ReservedFrames = reserved,
                Views = _viewCount,
                SpillRecords = spillRecords,
                Owners = owners,
                AdmissionHeld = _hold is not null,
                GateHeld = _gate is not null,
                Restriction = _restriction,
                Violations = violations,
            };
        }
    }
}
