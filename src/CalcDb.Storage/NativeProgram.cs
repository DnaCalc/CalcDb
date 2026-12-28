using System.Buffers;

namespace CalcDb.Storage;

/// <summary>
/// The role a preparer declares for a physical page revision (II-03 §6.1 F-22, II-08 §9). The executor uses it only to
/// order existing pages under the selected policy; it never derives a role from bytes.
/// </summary>
public enum PageRole
{
    /// <summary>No role declared (the cache's own publication of an overlay does not know page roles).</summary>
    Unclassified,
    Data,
    Index,
    Catalog,

    /// <summary>An ownership, usage or global free map.</summary>
    Map,

    /// <summary>A native marking field, once R-CRASH-1/CRASH-PROGRAM establishes its real meaning (II-03 §6.1).</summary>
    NativeState,
}

/// <summary>The purpose of a native write (II-03 §6.1 <c>NativeWrite.purpose</c>).</summary>
public enum WritePurpose
{
    Unclassified,
    Initialize,
    Allocate,
    RemoveReference,
    RowPayload,
    InstallReference,
    Catalog,
    Free,
    NativeState,
}

/// <summary>A half-open byte range <c>[Start, End)</c> of one page image.</summary>
public readonly record struct PageSpan(int Start, int End)
{
    public int Length => End - Start;
}

/// <summary>
/// One sealed, encoded revision of one physical page (II-08 §10 <c>PageRevision</c>): complete stored bytes, owned by
/// the preparer until the program that transfers them settles. A page with several revisions forms a chain through
/// <see cref="Previous"/>; each revision derives from its predecessor, never independently from the base (II-08 §10).
/// </summary>
public sealed record PreparedRevision(int Id, ulong PageNumber, ReadOnlyMemory<byte> StoredImage)
{
    /// <summary>The immediate predecessor revision of the same page, or null for the first revision of the unit.</summary>
    public int? Previous { get; init; }

    public PageRole Role { get; init; }

    public WritePurpose Purpose { get; init; }

    /// <summary>
    /// A new target initialized by this unit even inside the old extent (an ExistingFree page, II-08 §10). Pages beyond
    /// the extent are Append targets without being marked.
    /// </summary>
    public bool Initialize { get; init; }

    /// <summary>
    /// The position of this revision in the repeated fallback's operation sequence (II-03 §6.1 CRASH-ORDER-REPEAT:
    /// initialize, reserve, remove old key, change row, install new key, catalog, release). Used only when the selected
    /// shape is <see cref="ProgramShape.Repeated"/>.
    /// </summary>
    public int Phase { get; init; }

    /// <summary>The changed ranges, for a policy that transfers declared spans; null means the complete page.</summary>
    public IReadOnlyList<PageSpan>? Spans { get; init; }

    /// <summary>
    /// Keep this revision as its own transfer even under <see cref="ProgramShape.OneFinalImage"/> and expand its
    /// <see cref="Spans"/> (R-CRASH-1 CRASH-ORDER: a page-0 bracket transfers the same 2-byte span before and after a
    /// publication's existing pages).
    /// </summary>
    public bool TransferSeparately { get; init; }
}

/// <summary>
/// The three dependency meanings of II-08 §9, kept apart (T-TXN-21). A build dependency orders private construction
/// and is only recorded; a transfer dependency requires the predecessor's native requests to settle before the
/// successor is submitted; a persistence dependency constrains survival and needs a named barrier or backend
/// property, otherwise it stays an explicit hypothesis.
/// </summary>
public enum DependencyKind
{
    Build,
    Transfer,
    Persistence,
}

/// <summary>A typed dependency between two revisions of a unit (by revision id).</summary>
public readonly record struct Dependency(int From, int To, DependencyKind Kind);

/// <summary>A requested flush barrier (II-03 §6.1 <c>NativeBarrier</c>): after the named revisions, before the others.</summary>
public sealed record PreparedBarrier(int Id, IReadOnlyList<int> After, IReadOnlyList<int> Before, string Capability);

/// <summary>
/// A publication unit's prepared input to the executor: immutable stored images and typed dependencies, composed by the
/// layers above over the latest committed base (II-09 §23). W-05 supplies concrete units; the executor decides no
/// transaction semantics.
/// </summary>
public sealed record PreparedUnit(int PageSize, IReadOnlyList<PreparedRevision> Revisions)
{
    public IReadOnlyList<Dependency> Dependencies { get; init; } = [];

    public IReadOnlyList<PreparedBarrier> Barriers { get; init; } = [];

    /// <summary>Optional target extent to truncate to after transfers settle (used by compiled live rollback).</summary>
    public ulong? TargetExtent { get; init; }
}

/// <summary>Which revisions the program transfers (II-03 §6.1).</summary>
public enum ProgramShape
{
    /// <summary>The starting candidate: one final stored image per physical page per publication unit.</summary>
    OneFinalImage,

    /// <summary>CRASH-ORDER-REPEAT, the evidence-selectable fallback: every revision, each a distinct transfer.</summary>
    Repeated,
}

/// <summary>How the program grows the file for Append targets; growth is always its own effect (II-03 §6.1).</summary>
public enum ExtentGrowth
{
    /// <summary>One explicit end-of-file change (FileEndOfFileInfo on Windows, II-03 §2.4).</summary>
    SetEndOfFile,

    /// <summary>
    /// A 1-byte write at the last byte of the new extent, the mechanism ACE issues (r-etw-rec: 2 to 4 such writes before
    /// the new pages of a burst). The byte ACE writes is not traced; this program writes 0x00 once.
    /// </summary>
    WriteLastByte,
}

/// <summary>Whether a persistence dependency without a requested barrier gets one (T-TXN-21).</summary>
public enum PersistenceBacking
{
    /// <summary>Record the edge as an explicit hypothesis; add no flush (II-08 §9: no forced flush at every arrow).</summary>
    Hypothesis,

    /// <summary>Insert a flush barrier between the predecessor and the successor.</summary>
    FlushBarrier,
}

/// <summary>
/// The selectable program policy (D-WRITE-1, Provisional): shape, order, extent growth, transfer granularity and
/// barriers. No preset is ACE's protocol; R-CRASH-1 and R-TXN-1 select among them.
/// </summary>
/// <remarks>
/// What the retained records show (R-TXN-1 TXN-FLUSH-LIVE through R-CRASH-1 CRASH-ORDER, evidence/r-etw-rec, 11 ETW
/// records; read with <c>calcdb-oracle show --etw</c>), and what they leave open:
/// <list type="bullet">
/// <item>A statement, a CommitTrans or the background writer issues one burst: 1-byte writes at the last byte of the new
/// extent, the new pages in ascending order, 2 bytes of page 0 (0xE00 or 0xE02), the existing pages, the same 2 bytes
/// again. That supports <see cref="NewTargetsFirst"/> and names <see cref="ExtentGrowth.WriteLastByte"/>; it does not
/// order the existing pages (the trace has no roles, and e.g. 17, 41, 2, 3, 7, 8, 10 is not page order), so
/// <see cref="ExistingOrder"/> stays the book's provisional candidate.</item>
/// <item>A page is sometimes written twice in one burst (page 49 in insert-implicit-256 and lazy-writer-window, page 1 in
/// option-implicitcommitsync-yes). The trace has no payloads, so whether these are distinct images is unknown: the
/// one-final-image candidate is not established as ACE's, and <see cref="ProgramShape.Repeated"/> stays selectable.</item>
/// <item>No call flushes: one FlushFileBuffers comes from an ACE timer thread 2.33 to 2.89 s after the burst; Close,
/// CompactDatabase and the exclusive creation session never flush. So no preset adds a flush
/// (<see cref="FinalFlush"/> false); a forced flush (dbForceOSFlush, not yet traced) is a barrier a caller requests.</item>
/// <item>The meaning of the 2-byte page-0 field is not established (W-04): no preset emits it. A caller can supply it
/// as NativeState revisions with spans under the repeated shape once R-CRASH-1/CRASH-PROGRAM establishes it.</item>
/// <item>When a burst runs (at the call, or about 0.5 s later on a background thread; evidence/r-txn-flush, 40 kill
/// records without ETW traces) is TXN-FLUSH-COMMIT/OP/BEHIND timing: the caller decides when to run a program.</item>
/// </list>
/// </remarks>
public sealed record ProgramPolicy(string Name)
{
    public ProgramShape Shape { get; init; } = ProgramShape.OneFinalImage;

    /// <summary>Initialize new targets (Append or <see cref="PreparedRevision.Initialize"/>) before existing pages.</summary>
    public bool NewTargetsFirst { get; init; } = true;

    /// <summary>The submission order of existing pages by role; ties go by page number, then chain position.</summary>
    public IReadOnlyList<PageRole> ExistingOrder { get; init; } = MapAfterOrder;

    public ExtentGrowth Growth { get; init; } = ExtentGrowth.SetEndOfFile;

    /// <summary>Transfer a revision's declared spans instead of the complete page (R-FMT-2/R-CRASH-1 select granularity).</summary>
    public bool UseDeclaredSpans { get; init; }

    /// <summary>Append one flush barrier after every other effect.</summary>
    public bool FinalFlush { get; init; }

    public PersistenceBacking Persistence { get; init; } = PersistenceBacking.Hypothesis;

    /// <summary>The bound on detailed per-request capture; the per-effect receipts are always kept (II-03 §6.2).</summary>
    public int CaptureLimit { get; init; } = 4096;

    /// <summary>D-WRITE-1's preferred existing order with MAP-AFTER: data, indexes, catalog, then maps (II-08 §9).</summary>
    public static IReadOnlyList<PageRole> MapAfterOrder { get; } = [PageRole.Unclassified, PageRole.Data, PageRole.Index, PageRole.Catalog, PageRole.Map, PageRole.NativeState];

    /// <summary>The named MAP-BEFORE variant (II-08 §9): final existing maps before the references.</summary>
    public static IReadOnlyList<PageRole> MapBeforeOrder { get; } = [PageRole.Map, PageRole.Unclassified, PageRole.Data, PageRole.Index, PageRole.Catalog, PageRole.NativeState];

    /// <summary>CRASH-ORDER-DATA with MAP-AFTER, the book's starting candidate (II-03 §6.1).</summary>
    public static ProgramPolicy CrashOrderData { get; } = new("CRASH-ORDER-DATA/MAP-AFTER");

    /// <summary>CRASH-ORDER-INDEX: the same final images with indexes before data.</summary>
    public static ProgramPolicy CrashOrderIndex { get; } = new("CRASH-ORDER-INDEX/MAP-AFTER")
    {
        ExistingOrder = [PageRole.Unclassified, PageRole.Index, PageRole.Data, PageRole.Catalog, PageRole.Map, PageRole.NativeState],
    };

    /// <summary>CRASH-ORDER-REPEAT: the earlier compiler as a fallback, in the revisions' phase order.</summary>
    public static ProgramPolicy CrashOrderRepeat { get; } = new("CRASH-ORDER-REPEAT") { Shape = ProgramShape.Repeated };
}

/// <summary>The kinds of native effect (II-08 §10 <c>NativeEffect = ResizeExtent | TransferSpan | FlushHandle</c>).</summary>
public enum EffectKind
{
    Transfer,
    ResizeExtent,
    Flush,
}

/// <summary>Whether a transfer's target existed before the program (its before bytes are real) or is appended (ABSENT).</summary>
public enum PageOrigin
{
    Existing,
    Append,
}

/// <summary>
/// One effect of a compiled program (II-03 §6.1 <c>NativeWrite</c>/<c>NativeBarrier</c>). A transfer names its revision,
/// the range of that revision's stored image and the file range; the source is the revision's own immutable bytes,
/// never a copy.
/// </summary>
public sealed record NativeEffect(int Step, EffectKind Kind)
{
    public ulong? PageNumber { get; init; }

    public int? RevisionId { get; init; }

    public WritePurpose Purpose { get; init; }

    public PageOrigin Origin { get; init; }

    public int ImageOffset { get; init; }

    public ByteRange FileRange { get; init; }

    public ReadOnlyMemory<byte> Source { get; init; }

    /// <summary>For <see cref="EffectKind.ResizeExtent"/>: the extent after the effect, and how it is reached.</summary>
    public ulong NewExtent { get; init; }

    public ExtentGrowth Growth { get; init; }

    /// <summary>For a barrier: the requested durability capability (FlushFileBuffers on this handle, II-08 §18).</summary>
    public string? Capability { get; init; }

    /// <summary>Steps that must settle before this one is submitted.</summary>
    public IReadOnlyList<int> Predecessors { get; init; } = [];
}

/// <summary>What backs a persistence dependency (T-TXN-21).</summary>
public enum PersistenceBasis
{
    /// <summary>A flush barrier of this program completes after the predecessor and before the successor is submitted.</summary>
    Barrier,

    /// <summary>Nothing in this program establishes the order of survival: an explicit, unresolved assumption.</summary>
    Hypothesis,
}

/// <summary>One persistence dependency of the unit and what the program says about it.</summary>
public sealed record PersistenceClaim(int From, int To, PersistenceBasis Basis, int? BarrierStep, string Note);

/// <summary>The compiled program, or why there is none (no effect has run in either case).</summary>
public sealed record ProgramCompilation(NativeProgram? Program, string? Failure)
{
    public bool Succeeded => Program is not null;
}

/// <summary>
/// An immutable compiled native program (II-08 §11 <c>CompileNativeProgram</c>) and its reserved progress: the effects
/// in their one serial order, the revisions they transfer, the coalesced revisions, every dependency kept by kind,
/// and the receipts. It stays inspectable after it runs, stops or is handed off.
/// </summary>
public sealed class NativeProgram
{
    internal NativeProgram(ProgramPolicy policy, ulong fileIncarnation, int pageSize, NativeEffect[] effects)
    {
        Policy = policy;
        FileIncarnation = fileIncarnation;
        PageSize = pageSize;
        Effects = effects;
        Progress = new ProgramProgress(effects.Length);
    }

    public ProgramPolicy Policy { get; }

    public ulong FileIncarnation { get; }

    public int PageSize { get; }

    public IReadOnlyList<NativeEffect> Effects { get; }

    /// <summary>The revisions the program transfers, in submission order.</summary>
    public IReadOnlyList<PreparedRevision> Selected { get; internal init; } = [];

    /// <summary>Revisions the one-final-image shape composed into their page's final revision (none under Repeated).</summary>
    public IReadOnlyList<int> Coalesced { get; internal init; } = [];

    public IReadOnlyList<Dependency> BuildDependencies { get; internal init; } = [];

    /// <summary>Transfer dependencies between selected revisions, after composition, including chain edges.</summary>
    public IReadOnlyList<Dependency> TransferDependencies { get; internal init; } = [];

    public IReadOnlyList<PersistenceClaim> Persistence { get; internal init; } = [];

    public ulong ExtentBefore { get; internal init; }

    public ulong ExtentAfter { get; internal init; }

    public ProgramProgress Progress { get; }

    /// <summary>
    /// The exact outcome for each page the program touches, from the receipts (II-03 §6.2): unchanged, holding one
    /// revision, a known mixture, or uncertain over named ranges.
    /// </summary>
    public IReadOnlyList<PageEffectOutcome> PageOutcomes()
    {
        EffectReceipt? writeLastByteGrowth = null;
        int effectCount = Effects.Count;
        if (ExtentAfter > ExtentBefore)
        {
            for (int i = 0; i < effectCount; i++)
            {
                NativeEffect effect = Effects[i];
                if (effect.Kind == EffectKind.ResizeExtent && effect.Growth == ExtentGrowth.WriteLastByte)
                {
                    writeLastByteGrowth = Progress[effect.Step];
                    break;
                }
            }
        }

        if (effectCount == 0)
        {
            return Array.Empty<PageEffectOutcome>();
        }

        (ulong Page, int Step)[] rented = ArrayPool<(ulong Page, int Step)>.Shared.Rent(effectCount);
        try
        {
            int transferCount = 0;
            bool sorted = true;
            ulong prevPage = 0;
            for (int i = 0; i < effectCount; i++)
            {
                NativeEffect effect = Effects[i];
                if (effect.Kind == EffectKind.Transfer && effect.RevisionId is not null)
                {
                    ulong pageNumber = effect.PageNumber!.Value;
                    if (transferCount > 0 && pageNumber < prevPage)
                    {
                        sorted = false;
                    }
                    prevPage = pageNumber;
                    rented[transferCount++] = (pageNumber, i);
                }
            }
            if (transferCount == 0)
            {
                return Array.Empty<PageEffectOutcome>();
            }
            Span<(ulong Page, int Step)> transfers = rented.AsSpan(0, transferCount);
            if (!sorted)
            {
                transfers.Sort(static (a, b) =>
                {
                    int cmp = a.Page.CompareTo(b.Page);
                    return cmp != 0 ? cmp : a.Step.CompareTo(b.Step);
                });
            }

            var outcomes = new List<PageEffectOutcome>(transferCount);
            Dictionary<int, int>? revToGroup = null;
            List<(int RevId, bool Complete, bool Any, ulong Proven, List<ByteRange>? Possible)>? revGroups = null;
            int runStart = 0;
            while (runStart < transferCount)
            {
                ulong pageKey = transfers[runStart].Page;
                int runEnd = runStart + 1;
                while (runEnd < transferCount && transfers[runEnd].Page == pageKey)
                {
                    runEnd++;
                }

                List<ByteRange>? possible = null;
                ulong proven = 0;
                int? held = null;
                bool partialAfterHeld = false;
                bool incompleteAfterCompleted = false;

                if (runEnd - runStart == 1)
                {
                    NativeEffect effect = Effects[transfers[runStart].Step];
                    EffectReceipt receipt = Progress[effect.Step];
                    proven = receipt.ProvenBytes;
                    if (receipt.PossibleEffect is { } range)
                    {
                        (possible ??= []).Add(range);
                    }
                    if (receipt.State == EffectState.Completed)
                    {
                        held = effect.RevisionId!.Value;
                    }
                    else if (receipt.ProvenBytes > 0 || receipt.State == EffectState.Uncertain)
                    {
                        partialAfterHeld = true;
                    }
                }
                else
                {
                    // Single O(M) pass preserving exact revision encounter order and PossibleEffects order (Astra Wave 20 #1).
                    revToGroup ??= [];
                    revGroups ??= [];
                    revToGroup.Clear();
                    revGroups.Clear();
                    for (int k = runStart; k < runEnd; k++)
                    {
                        NativeEffect effect = Effects[transfers[k].Step];
                        int revId = effect.RevisionId!.Value;
                        EffectReceipt receipt = Progress[effect.Step];
                        bool isComplete = receipt.State == EffectState.Completed;
                        bool isAny = receipt.ProvenBytes > 0 || receipt.State == EffectState.Uncertain;
                        if (!revToGroup.TryGetValue(revId, out int gIdx))
                        {
                            gIdx = revGroups.Count;
                            revToGroup[revId] = gIdx;
                            List<ByteRange>? gPossible = receipt.PossibleEffect is { } r0 ? [r0] : null;
                            revGroups.Add((revId, isComplete, isAny, receipt.ProvenBytes, gPossible));
                        }
                        else
                        {
                            var g = revGroups[gIdx];
                            g.Complete &= isComplete;
                            g.Any |= isAny;
                            g.Proven += receipt.ProvenBytes;
                            if (receipt.PossibleEffect is { } rk)
                            {
                                (g.Possible ??= []).Add(rk);
                            }
                            revGroups[gIdx] = g;
                        }
                    }
                    for (int gIdx = 0; gIdx < revGroups.Count; gIdx++)
                    {
                        var g = revGroups[gIdx];
                        proven += g.Proven;
                        if (g.Possible is { Count: > 0 } gp)
                        {
                            (possible ??= []).AddRange(gp);
                        }
                        if (g.Complete)
                        {
                            held = g.RevId;
                            partialAfterHeld = false;
                            incompleteAfterCompleted = false;
                        }
                        else
                        {
                            if (g.Any)
                            {
                                partialAfterHeld = true;
                            }
                            if (held is not null)
                            {
                                incompleteAfterCompleted = true;
                            }
                        }
                    }
                }

                if (writeLastByteGrowth is { } growth)
                {
                    ulong pageStart = checked(pageKey * (ulong)PageSize);
                    ulong pageEnd = checked(pageStart + (ulong)PageSize);
                    if (pageEnd > ExtentBefore && pageStart < ExtentAfter)
                    {
                        if (growth.State == EffectState.Uncertain || growth.PossibleEffect is not null)
                        {
                            ByteRange growthRange = growth.PossibleEffect ?? new ByteRange(ExtentBefore, ExtentAfter);
                            ulong overlapStart = Math.Max(pageStart, growthRange.Start);
                            ulong overlapEnd = Math.Min(pageEnd, growthRange.End);
                            if (overlapEnd > overlapStart)
                            {
                                (possible ??= []).Add(new ByteRange(overlapStart, overlapEnd));
                            }
                        }
                        else if (growth.State == EffectState.Completed && (held is null || partialAfterHeld || incompleteAfterCompleted))
                        {
                            // WriteLastByte physically extended [ExtentBefore, ExtentAfter) on disk, so an append page
                            // whose full transfer did not complete is Mixed rather than Unchanged (II-03 §6.2, T-PAGER-13).
                            partialAfterHeld = true;
                        }
                    }
                }

                PageDisposition disposition = possible is { Count: > 0 } ? PageDisposition.Uncertain
                    : (partialAfterHeld || incompleteAfterCompleted) ? PageDisposition.Mixed
                    : held is not null ? PageDisposition.HoldsRevision
                    : PageDisposition.Unchanged;
                outcomes.Add(new PageEffectOutcome(pageKey, disposition, held, proven, (IReadOnlyList<ByteRange>?)possible ?? Array.Empty<ByteRange>()));
                runStart = runEnd;
            }
            return outcomes;
        }
        finally
        {
            ArrayPool<(ulong Page, int Step)>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// Compile a unit under a policy against the file's current extent (II-08 §11): validate the revision chains, select
    /// the revisions the shape transfers, order them with a deterministic topological traversal (stable ties from the
    /// policy), expand extent growth, spans and barriers, and validate every predecessor and range. A dependency cycle
    /// returns unsupported-transition evidence without writing.
    /// </summary>
    public static ProgramCompilation Compile(PreparedUnit unit, ProgramPolicy policy, ulong fileIncarnation, ulong extent)
    {
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(policy);
        return ProgramCompiler.Compile(unit, policy, fileIncarnation, extent);
    }
}

/// <summary>The exact native disposition of one page after a program ran or stopped.</summary>
public enum PageDisposition
{
    /// <summary>No byte of the page was requested: the file still holds its old image.</summary>
    Unchanged,

    /// <summary>Every transfer of every selected revision of the page completed, ending at <see cref="PageEffectOutcome.Revision"/> (a transfer, not durability).</summary>
    HoldsRevision,

    /// <summary>A known mixture: some transfers or earlier revisions of the page completed and a later transfer or revision definitely did not start.</summary>
    Mixed,

    /// <summary>Some range may have changed: the file can hold a third image (II-03 §6.2).</summary>
    Uncertain,
}

public sealed record PageEffectOutcome(ulong PageNumber, PageDisposition Disposition, int? Revision, ulong ProvenBytes, IReadOnlyList<ByteRange> PossibleEffects);

/// <summary>Compilation internals (II-08 §11).</summary>
internal static class ProgramCompiler
{
    private static readonly ReadOnlyMemory<byte> s_zeroByte = new byte[1];

    /// <summary>Compact per-page revision chain avoiding a <see cref="List{T}"/> allocation for single-revision pages (Wave 20A).</summary>
    private struct RevisionChain
    {
        public PreparedRevision First;
        public List<PreparedRevision>? Extra;

        public RevisionChain(PreparedRevision first)
        {
            First = first;
            Extra = null;
        }

        public readonly int Count => Extra is null ? 1 : 1 + Extra.Count;

        public readonly PreparedRevision Last => Extra is null ? First : Extra[^1];

        public readonly PreparedRevision this[int index] => index == 0 ? First : Extra![index - 1];

        public void Add(PreparedRevision revision) => (Extra ??= []).Add(revision);

        public readonly bool AnyTransferSeparately()
        {
            if (First.TransferSeparately)
            {
                return true;
            }
            if (Extra is { } extra)
            {
                for (int i = 0; i < extra.Count; i++)
                {
                    if (extra[i].TransferSeparately)
                    {
                        return true;
                    }
                }
            }
            return false;
        }
    }

    private sealed class Node
    {
        private Node? _firstSuccessor;
        private List<Node>? _moreSuccessors;
        private HashSet<Node>? _successorSet;
        private Node? _firstPredecessor;
        private List<Node>? _morePredecessors;
        private int _firstStep = -1;
        private List<int>? _moreSteps;

        public required int Order { get; init; }
        public EffectKind Kind { get; init; }
        public PreparedRevision? Revision { get; init; }
        public RevisionChain Chain { get; init; }
        public string? Capability { get; init; }
        public (int Class, int Phase, int Role, ulong Page, int Chain, int Order) Key { get; init; }
        public int Pending { get; set; }
        public bool Append { get; set; }

        public int SuccessorCount => _firstSuccessor is null ? 0 : (_moreSuccessors is null ? 1 : 1 + _moreSuccessors.Count);

        public Node GetSuccessor(int index) => index == 0 ? _firstSuccessor! : _moreSuccessors![index - 1];

        public int PredecessorCount => _firstPredecessor is null ? 0 : (_morePredecessors is null ? 1 : 1 + _morePredecessors.Count);

        public Node GetPredecessor(int index) => index == 0 ? _firstPredecessor! : _morePredecessors![index - 1];

        public bool HasSteps => _firstStep >= 0;

        public int FirstStep => _firstStep;

        public int LastStep => _moreSteps is null ? _firstStep : _moreSteps[^1];

        public void AddStep(int step)
        {
            if (_firstStep < 0)
            {
                _firstStep = step;
            }
            else
            {
                (_moreSteps ??= []).Add(step);
            }
        }

        public void AddPredecessor(Node from)
        {
            if (_firstPredecessor is null)
            {
                _firstPredecessor = from;
            }
            else
            {
                (_morePredecessors ??= []).Add(from);
            }
        }

        public bool TryAddSuccessor(Node to)
        {
            if (_successorSet is not null)
            {
                if (!_successorSet.Add(to))
                {
                    return false;
                }
                _moreSuccessors!.Add(to);
                return true;
            }
            if (_firstSuccessor is null)
            {
                _firstSuccessor = to;
                return true;
            }
            if (ReferenceEquals(_firstSuccessor, to))
            {
                return false;
            }
            if (_moreSuccessors is not null && _moreSuccessors.Contains(to))
            {
                return false;
            }
            _moreSuccessors ??= [];
            _moreSuccessors.Add(to);
            if (_moreSuccessors.Count >= 7)
            {
                _successorSet = new HashSet<Node>(_moreSuccessors.Count + 1, ReferenceEqualityComparer.Instance) { _firstSuccessor };
                for (int i = 0; i < _moreSuccessors.Count; i++)
                {
                    _successorSet.Add(_moreSuccessors[i]);
                }
            }
            return true;
        }
    }

    public static ProgramCompilation Compile(PreparedUnit unit, ProgramPolicy policy, ulong fileIncarnation, ulong extent)
    {
        int pageSize = unit.PageSize;
        int revCount = unit.Revisions.Count;
        Dictionary<int, PreparedRevision> byId = new(revCount);
        for (int i = 0; i < revCount; i++)
        {
            PreparedRevision r = unit.Revisions[i];
            if (!byId.TryAdd(r.Id, r))
            {
                return Fail($"Revision id {r.Id} appears twice.");
            }
            if (r.StoredImage.Length != pageSize)
            {
                return Fail($"Revision {r.Id} of page {r.PageNumber} has {r.StoredImage.Length} bytes, not a {pageSize}-byte page.");
            }
            if (r.Spans is { } spans)
            {
                if (spans.Count == 0)
                {
                    return Fail($"Revision {r.Id} declares an empty span list.");
                }
                int last = 0;
                for (int sIdx = 0; sIdx < spans.Count; sIdx++)
                {
                    PageSpan s = spans[sIdx];
                    if (s.Start < last || s.End <= s.Start || s.End > pageSize)
                    {
                        return Fail($"Revision {r.Id} declares span [{s.Start}, {s.End}) outside the page or out of order.");
                    }
                    last = s.End;
                }
            }
        }

        // Chains: each page's revisions form one line from its first revision (II-08 §11: a unique immediate predecessor).
        Dictionary<ulong, RevisionChain> chains = new(revCount);
        Dictionary<int, PreparedRevision>? successorByPrev = null;
        for (int i = 0; i < revCount; i++)
        {
            PreparedRevision r = unit.Revisions[i];
            if (r.Previous is { } previous)
            {
                if (!byId.TryGetValue(previous, out PreparedRevision? p) || p.PageNumber != r.PageNumber)
                {
                    return Fail($"Revision {r.Id} names predecessor {previous}, which is not a revision of page {r.PageNumber}.");
                }
                successorByPrev ??= new Dictionary<int, PreparedRevision>();
                if (!successorByPrev.TryAdd(previous, r))
                {
                    return Fail($"Revision {previous} of page {r.PageNumber} has two successors.");
                }
            }
        }
        int chainedCount = 0;
        for (int i = 0; i < revCount; i++)
        {
            PreparedRevision first = unit.Revisions[i];
            if (first.Previous is not null)
            {
                continue;
            }
            if (chains.ContainsKey(first.PageNumber))
            {
                return Fail($"Page {first.PageNumber} has two first revisions.");
            }
            var chain = new RevisionChain(first);
            if (successorByPrev is not null)
            {
                int tailId = first.Id;
                while (successorByPrev.TryGetValue(tailId, out PreparedRevision? successor))
                {
                    chain.Add(successor);
                    tailId = successor.Id;
                }
            }
            chains[first.PageNumber] = chain;
            chainedCount += chain.Count;
        }
        if (chainedCount != revCount)
        {
            return Fail("A revision chain has a cycle or no first revision.");
        }

        // Sort chains by ascending page number without LINQ OrderBy allocation.
        var sortedChains = new (ulong Page, RevisionChain Chain)[chains.Count];
        int chainIdx = 0;
        foreach (KeyValuePair<ulong, RevisionChain> kv in chains)
        {
            sortedChains[chainIdx++] = (kv.Key, kv.Value);
        }
        Array.Sort(sortedChains, static (a, b) => a.Page.CompareTo(b.Page));

        // Select: the final revision of each page (the candidate), or every revision (the repeated fallback).
        bool repeated = policy.Shape == ProgramShape.Repeated;
        Dictionary<int, Node> nodeOf = new(revCount);
        List<Node> nodes = new(revCount + 2);
        List<int>? coalesced = null;
        int order = 0;
        Dictionary<PageRole, int> roleRank = new(policy.ExistingOrder.Count);
        for (int i = 0; i < policy.ExistingOrder.Count; i++)
        {
            roleRank.TryAdd(policy.ExistingOrder[i], i);
        }
        for (int cIdx = 0; cIdx < sortedChains.Length; cIdx++)
        {
            (ulong page, RevisionChain chain) = sortedChains[cIdx];
            bool append = PageEnd(page, pageSize) > extent;
            bool keepAll = repeated || chain.AnyTransferSeparately();
            int chainCount = chain.Count;
            if (!keepAll)
            {
                for (int k = 0; k < chainCount - 1; k++)
                {
                    (coalesced ??= []).Add(chain[k].Id);
                }
                PreparedRevision revision = chain.Last;
                bool isNew = append || chain.First.Initialize;
                int cls = policy.NewTargetsFirst && isNew ? 1 : 2;
                int role = roleRank.TryGetValue(revision.Role, out int rank) ? rank : roleRank.Count;
                var node = new Node
                {
                    Order = order++,
                    Kind = EffectKind.Transfer,
                    Revision = revision,
                    Chain = chain,
                    Append = append,
                    Key = (repeated ? 1 : cls, repeated ? revision.Phase : 0, repeated ? cls * 1000 + role : role, page, chainCount - 1, 0),
                };
                nodes.Add(node);
                for (int k = 0; k < chainCount; k++)
                {
                    nodeOf[chain[k].Id] = node;
                }
            }
            else
            {
                bool firstInit = chain.First.Initialize;
                for (int k = 0; k < chainCount; k++)
                {
                    PreparedRevision revision = chain[k];
                    bool isNew = append || firstInit;
                    int cls = policy.NewTargetsFirst && isNew ? 1 : 2;
                    int role = roleRank.TryGetValue(revision.Role, out int rank) ? rank : roleRank.Count;
                    var node = new Node
                    {
                        Order = order++,
                        Kind = EffectKind.Transfer,
                        Revision = revision,
                        Chain = new RevisionChain(revision),
                        Append = append,
                        Key = (repeated ? 1 : cls, repeated ? revision.Phase : 0, repeated ? cls * 1000 + role : role, page, k, 0),
                    };
                    nodes.Add(node);
                    nodeOf[revision.Id] = node;
                }
            }
        }

        List<Dependency>? transfers = null;
        void Edge(Node from, Node to)
        {
            if (!ReferenceEquals(from, to) && from.TryAddSuccessor(to))
            {
                to.AddPredecessor(from);
                to.Pending++;
            }
        }
        // Chain edges: a later revision of a page is submitted only after the earlier one settled.
        // Enumerate chains.Values in input encounter order to preserve exact TransferDependencies ordering (Astra Wave 20 #2).
        foreach (RevisionChain chain in chains.Values)
        {
            if (chain.Count <= 1 || (!repeated && !chain.AnyTransferSeparately()))
            {
                continue;
            }
            for (int i = 1; i < chain.Count; i++)
            {
                int prevId = chain[i - 1].Id;
                int curId = chain[i].Id;
                Edge(nodeOf[prevId], nodeOf[curId]);
                (transfers ??= []).Add(new Dependency(prevId, curId, DependencyKind.Transfer));
            }
        }
        List<Dependency>? build = null;
        List<(Dependency Dependency, Node From, Node To)>? persistence = null;
        for (int i = 0; i < unit.Dependencies.Count; i++)
        {
            Dependency d = unit.Dependencies[i];
            if (!nodeOf.TryGetValue(d.From, out Node? from) || !nodeOf.TryGetValue(d.To, out Node? to))
            {
                return Fail($"Dependency {d.From} -> {d.To} names a revision the unit does not have.");
            }
            switch (d.Kind)
            {
                case DependencyKind.Build:
                    (build ??= []).Add(d); // private construction order: never a native ordering edge (II-08 §9)
                    break;
                case DependencyKind.Transfer:
                    Edge(from, to);
                    (transfers ??= []).Add(new Dependency(from.Revision!.Id, to.Revision!.Id, DependencyKind.Transfer));
                    break;
                default:
                    (persistence ??= []).Add((d, from, to));
                    break;
            }
        }

        // Extent growth: its own effect before the first Append transfer.
        ulong extentAfter = extent;
        int appendCount = 0;
        for (int i = 0; i < nodes.Count; i++)
        {
            if (nodes[i].Append)
            {
                appendCount++;
                ulong end = PageEnd(nodes[i].Revision!.PageNumber, pageSize);
                if (end > extentAfter)
                {
                    extentAfter = end;
                }
            }
        }
        if (appendCount > 0)
        {
            var grow = new Node { Order = order++, Kind = EffectKind.ResizeExtent, Key = (0, 0, 0, 0, 0, 0) };
            int existingNodeCount = nodes.Count;
            nodes.Add(grow);
            for (int i = 0; i < existingNodeCount; i++)
            {
                if (nodes[i].Append)
                {
                    Edge(grow, nodes[i]);
                }
            }
        }

        // Barriers: requested ones, then those inserted for unbacked persistence dependencies, then the final flush.
        List<(PreparedBarrier Barrier, Node Node)>? requested = null;
        for (int bIdx = 0; bIdx < unit.Barriers.Count; bIdx++)
        {
            PreparedBarrier b = unit.Barriers[bIdx];
            var node = new Node { Order = order++, Kind = EffectKind.Flush, Capability = b.Capability, Key = (0, 0, 0, 0, 0, 1) };
            nodes.Add(node);
            for (int aIdx = 0; aIdx < b.After.Count; aIdx++)
            {
                int after = b.After[aIdx];
                if (!nodeOf.TryGetValue(after, out Node? n))
                {
                    return Fail($"Barrier {b.Id} names revision {after}, which the unit does not have.");
                }
                Edge(n, node);
            }
            for (int befIdx = 0; befIdx < b.Before.Count; befIdx++)
            {
                int before = b.Before[befIdx];
                if (!nodeOf.TryGetValue(before, out Node? n))
                {
                    return Fail($"Barrier {b.Id} names revision {before}, which the unit does not have.");
                }
                Edge(node, n);
            }
            (requested ??= []).Add((b, node));
        }
        List<(Dependency Dependency, Node? Barrier, string Note)>? claims = null;
        if (persistence is not null)
        {
            claims = new List<(Dependency, Node?, string)>(persistence.Count);
            for (int pIdx = 0; pIdx < persistence.Count; pIdx++)
            {
                (Dependency d, Node from, Node to) = persistence[pIdx];
                if (ReferenceEquals(from, to))
                {
                    claims.Add((d, null, "Composed into one page transfer: a multi-sector transfer gives no order or atomicity between its bytes (T-TXN-24)."));
                    continue;
                }
                (PreparedBarrier Barrier, Node Node) backing = default;
                if (requested is not null)
                {
                    for (int rIdx = 0; rIdx < requested.Count; rIdx++)
                    {
                        var candidate = requested[rIdx];
                        bool matchesAfter = false;
                        for (int aIdx = 0; aIdx < candidate.Barrier.After.Count; aIdx++)
                        {
                            if (ReferenceEquals(nodeOf[candidate.Barrier.After[aIdx]], from))
                            {
                                matchesAfter = true;
                                break;
                            }
                        }
                        if (!matchesAfter)
                        {
                            continue;
                        }
                        bool matchesBefore = false;
                        for (int befIdx = 0; befIdx < candidate.Barrier.Before.Count; befIdx++)
                        {
                            if (ReferenceEquals(nodeOf[candidate.Barrier.Before[befIdx]], to))
                            {
                                matchesBefore = true;
                                break;
                            }
                        }
                        if (matchesBefore)
                        {
                            backing = candidate;
                            break;
                        }
                    }
                }
                if (backing.Barrier is not null)
                {
                    claims.Add((d, backing.Node, $"Requested barrier {backing.Barrier.Id}: {backing.Barrier.Capability}."));
                }
                else if (policy.Persistence == PersistenceBacking.FlushBarrier)
                {
                    var node = new Node { Order = order++, Kind = EffectKind.Flush, Capability = FlushCapability, Key = (0, 0, 0, 0, 0, 1) };
                    nodes.Add(node);
                    Edge(from, node);
                    Edge(node, to);
                    claims.Add((d, node, "Inserted flush barrier: " + FlushCapability + "."));
                }
                else
                {
                    Edge(from, to); // the submission order still follows the dependency
                    claims.Add((d, null, "No barrier: a settled buffered transfer gives no survival order after power loss (II-08 §9)."));
                }
            }
        }
        if (unit.TargetExtent is { } targetExtent && targetExtent < extent)
        {
            if (appendCount > 0)
            {
                return Fail($"Cannot both append pages beyond 0x{extent:X} and truncate to 0x{targetExtent:X}.");
            }
            for (int i = 0; i < nodes.Count; i++)
            {
                Node n = nodes[i];
                if (n.Kind == EffectKind.Transfer && PageEnd(n.Revision!.PageNumber, pageSize) > targetExtent)
                {
                    return Fail($"A transfer targets a page beyond the truncation target extent 0x{targetExtent:X}.");
                }
            }
            extentAfter = targetExtent;
            var truncate = new Node { Order = order++, Kind = EffectKind.ResizeExtent, Key = (8, 0, 0, 0, 0, 0) };
            for (int i = 0; i < nodes.Count; i++)
            {
                Edge(nodes[i], truncate);
            }
            nodes.Add(truncate);
        }
        if (policy.FinalFlush)
        {
            var final = new Node { Order = order++, Kind = EffectKind.Flush, Capability = FlushCapability, Key = (9, 0, 0, 0, 0, 0) };
            for (int i = 0; i < nodes.Count; i++)
            {
                Edge(nodes[i], final);
            }
            nodes.Add(final);
        }

        // Deterministic topological traversal with the policy's stable tie order: O(V + E log V).
        var ready = new PriorityQueue<Node, (int, int, int, ulong, int, int, int)>(nodes.Count);
        for (int i = 0; i < nodes.Count; i++)
        {
            Node n = nodes[i];
            if (n.Pending == 0)
            {
                ready.Enqueue(n, Priority(n));
            }
        }
        List<Node> sorted = new(nodes.Count);
        while (ready.TryDequeue(out Node? n, out _))
        {
            sorted.Add(n);
            int succCount = n.SuccessorCount;
            for (int sIdx = 0; sIdx < succCount; sIdx++)
            {
                Node s = n.GetSuccessor(sIdx);
                if (--s.Pending == 0)
                {
                    ready.Enqueue(s, Priority(s));
                }
            }
        }
        if (sorted.Count != nodes.Count)
        {
            IEnumerable<string> stuck = nodes.Where(n => n.Pending > 0).Select(n => n.Revision is { } r ? $"page {r.PageNumber} revision {r.Id}" : n.Kind.ToString());
            return Fail($"Unsupported transition: the dependencies form a cycle under {policy.Name} ({string.Join(", ", stuck)}); an evidenced intermediate transition must break it.");
        }

        // Expand nodes into effects.
        List<NativeEffect> effects = new(sorted.Count);
        List<PreparedRevision> selectedRevisions = new(revCount);
        for (int i = 0; i < sorted.Count; i++)
        {
            Node n = sorted[i];
            IReadOnlyList<int> predecessors = BuildPredecessors(n);
            switch (n.Kind)
            {
                case EffectKind.ResizeExtent:
                    n.AddStep(effects.Count);
                    if (extentAfter < extent)
                    {
                        effects.Add(new NativeEffect(effects.Count, EffectKind.ResizeExtent)
                        {
                            NewExtent = extentAfter,
                            Growth = ExtentGrowth.SetEndOfFile,
                            FileRange = new ByteRange(extentAfter, extent),
                            Predecessors = predecessors,
                        });
                    }
                    else
                    {
                        effects.Add(policy.Growth == ExtentGrowth.SetEndOfFile
                            ? new NativeEffect(effects.Count, EffectKind.ResizeExtent) { NewExtent = extentAfter, Growth = ExtentGrowth.SetEndOfFile, FileRange = new ByteRange(extent, extentAfter), Predecessors = predecessors }
                            : new NativeEffect(effects.Count, EffectKind.ResizeExtent) { NewExtent = extentAfter, Growth = ExtentGrowth.WriteLastByte, FileRange = new ByteRange(extentAfter - 1, extentAfter), Source = s_zeroByte, Origin = PageOrigin.Append, Predecessors = predecessors });
                    }
                    break;
                case EffectKind.Flush:
                    n.AddStep(effects.Count);
                    effects.Add(new NativeEffect(effects.Count, EffectKind.Flush) { Capability = n.Capability, Predecessors = predecessors });
                    break;
                default:
                    PreparedRevision r = n.Revision!;
                    selectedRevisions.Add(r);
                    ulong pageStart = (ulong)pageSize * r.PageNumber;
                    bool useDeclared = policy.UseDeclaredSpans || r.TransferSeparately;
                    List<PageSpan>? customSpans = useDeclared ? TryMergeDeclaredSpans(n.Chain) : null;
                    if (customSpans is null)
                    {
                        n.AddStep(effects.Count);
                        effects.Add(new NativeEffect(effects.Count, EffectKind.Transfer)
                        {
                            PageNumber = r.PageNumber,
                            RevisionId = r.Id,
                            Purpose = r.Purpose,
                            Origin = n.Append ? PageOrigin.Append : PageOrigin.Existing,
                            ImageOffset = 0,
                            FileRange = new ByteRange(pageStart, pageStart + (ulong)pageSize),
                            Source = r.StoredImage.Slice(0, pageSize),
                            Predecessors = predecessors,
                        });
                    }
                    else
                    {
                        for (int sIdx = 0; sIdx < customSpans.Count; sIdx++)
                        {
                            PageSpan span = customSpans[sIdx];
                            n.AddStep(effects.Count);
                            effects.Add(new NativeEffect(effects.Count, EffectKind.Transfer)
                            {
                                PageNumber = r.PageNumber,
                                RevisionId = r.Id,
                                Purpose = r.Purpose,
                                Origin = n.Append ? PageOrigin.Append : PageOrigin.Existing,
                                ImageOffset = span.Start,
                                FileRange = new ByteRange(pageStart + (ulong)span.Start, pageStart + (ulong)span.End),
                                Source = r.StoredImage.Slice(span.Start, span.Length),
                                Predecessors = predecessors,
                            });
                            predecessors = [effects.Count - 1];
                        }
                    }
                    break;
            }
        }

        // Validate the program metadata (II-08 §11): every predecessor is earlier, every transfer inside the extent.
        for (int i = 0; i < effects.Count; i++)
        {
            NativeEffect e = effects[i];
            IReadOnlyList<int> preds = e.Predecessors;
            for (int pIdx = 0; pIdx < preds.Count; pIdx++)
            {
                if (preds[pIdx] >= e.Step)
                {
                    return Fail($"Step {e.Step} depends on a later step.");
                }
            }
            if (e.Kind == EffectKind.Transfer && e.FileRange.End > extentAfter)
            {
                return Fail($"Step {e.Step} writes {e.FileRange}, beyond the program's extent 0x{extentAfter:X}.");
            }
        }

        IReadOnlyList<PersistenceClaim> persistenceClaims;
        if (claims is null || claims.Count == 0)
        {
            persistenceClaims = Array.Empty<PersistenceClaim>();
        }
        else
        {
            var claimList = new PersistenceClaim[claims.Count];
            for (int i = 0; i < claims.Count; i++)
            {
                (Dependency dep, Node? barrier, string note) = claims[i];
                claimList[i] = new PersistenceClaim(dep.From, dep.To, barrier is null ? PersistenceBasis.Hypothesis : PersistenceBasis.Barrier, barrier?.FirstStep, note);
            }
            persistenceClaims = claimList;
        }

        var program = new NativeProgram(policy, fileIncarnation, pageSize, [.. effects])
        {
            Selected = selectedRevisions,
            Coalesced = (IReadOnlyList<int>?)coalesced ?? Array.Empty<int>(),
            BuildDependencies = (IReadOnlyList<Dependency>?)build ?? Array.Empty<Dependency>(),
            TransferDependencies = (IReadOnlyList<Dependency>?)transfers ?? Array.Empty<Dependency>(),
            Persistence = persistenceClaims,
            ExtentBefore = extent,
            ExtentAfter = extentAfter,
        };
        return new ProgramCompilation(program, null);

        static (int, int, int, ulong, int, int, int) Priority(Node n) => (n.Key.Class, n.Key.Phase, n.Key.Role, n.Key.Page, n.Key.Chain, n.Key.Order, n.Order);
    }

    /// <summary>Zero-LINQ predecessor step list builder handling 0, 1, and multi-predecessor nodes compactly (Wave 20A).</summary>
    private static IReadOnlyList<int> BuildPredecessors(Node n)
    {
        int count = n.PredecessorCount;
        if (count == 0)
        {
            return Array.Empty<int>();
        }
        if (count == 1)
        {
            Node p0 = n.GetPredecessor(0);
            return p0.HasSteps ? [p0.LastStep] : Array.Empty<int>();
        }
        var list = new List<int>(count);
        for (int i = 0; i < count; i++)
        {
            Node p = n.GetPredecessor(i);
            if (p.HasSteps)
            {
                list.Add(p.LastStep);
            }
        }
        if (list.Count == 0)
        {
            return Array.Empty<int>();
        }
        if (list.Count == 1)
        {
            return list;
        }
        list.Sort();
        int write = 1;
        for (int read = 1; read < list.Count; read++)
        {
            if (list[read] != list[write - 1])
            {
                list[write++] = list[read];
            }
        }
        if (write < list.Count)
        {
            list.RemoveRange(write, list.Count - write);
        }
        return list;
    }

    internal const string FlushCapability = "FlushFileBuffers on this handle completes after its predecessors' transfers and before its successors are submitted (II-08 §18)";

    private static ulong PageEnd(ulong page, int pageSize) => checked(((ulong)pageSize * page) + (ulong)pageSize);

    /// <summary>
    /// Merged declared spans for a chain when every revision declares explicit spans; returns <see langword="null"/>
    /// to signal the full-page <c>[0, pageSize)</c> fast path without allocating a single-element list (Wave 20A).
    /// Merges already-sorted per-revision span lists incrementally so memory stays bounded by disjoint spans within
    /// a single page regardless of chain length (Astra Wave 20 #5).
    /// </summary>
    private static List<PageSpan>? TryMergeDeclaredSpans(RevisionChain chain)
    {
        int count = chain.Count;
        for (int i = 0; i < count; i++)
        {
            if (chain[i].Spans is null)
            {
                return null;
            }
        }
        IReadOnlyList<PageSpan> firstSpans = chain.First.Spans!;
        var merged = new List<PageSpan>(firstSpans.Count);
        for (int j = 0; j < firstSpans.Count; j++)
        {
            PageSpan s = firstSpans[j];
            if (merged.Count > 0 && s.Start <= merged[^1].End)
            {
                merged[^1] = merged[^1] with { End = Math.Max(merged[^1].End, s.End) };
            }
            else
            {
                merged.Add(s);
            }
        }
        if (count == 1)
        {
            return merged;
        }
        var next = new List<PageSpan>(merged.Count);
        for (int i = 1; i < count; i++)
        {
            IReadOnlyList<PageSpan> rhs = chain[i].Spans!;
            next.Clear();
            int a = 0;
            int b = 0;
            while (a < merged.Count || b < rhs.Count)
            {
                PageSpan s = b >= rhs.Count || (a < merged.Count && merged[a].Start <= rhs[b].Start)
                    ? merged[a++]
                    : rhs[b++];
                if (next.Count > 0 && s.Start <= next[^1].End)
                {
                    next[^1] = next[^1] with { End = Math.Max(next[^1].End, s.End) };
                }
                else
                {
                    next.Add(s);
                }
            }
            (merged, next) = (next, merged);
        }
        return merged;
    }

    private static ProgramCompilation Fail(string failure) => new(null, failure);
}
