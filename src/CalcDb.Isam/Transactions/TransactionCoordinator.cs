using System.Diagnostics;
using System.Runtime.InteropServices;

using CalcDb.Format;
using CalcDb.Isam.Edit;
using CalcDb.Storage;

namespace CalcDb.Isam.Transactions;

/// <summary>
/// How a publication interacts with the Jet 4 MDB / ACCDB page-0 commit counter at offset 3586 (R-CRASH-1 CRASH-ORDER;
/// evidence/r-q8-header-counter, evidence/r-q10-commit-counter-edits, evidence/r-q40-mdb-counter).
/// </summary>
public enum CommitMode : byte
{
    /// <summary>
    /// Automatic recordset write or AddNew AutoNumber consumption: starts a lazy burst (+1 on page 0) when none is
    /// active or at least 1 s after the previous burst write; joins the active burst (no page-0 change) below 500 ms;
    /// refuses with <see cref="MutationOpen.CommitBurstGap"/> in the window [500 ms, 1 s), where ACE's deferred write decides.
    /// </summary>
    LazyBurst,

    /// <summary>
    /// Explicit outer CommitTrans with changes, refused 3022 unique insert on AddNew, or action Execute: ends any
    /// active lazy burst and increments page 0 offset 3586 by +1 on its own.
    /// </summary>
    Immediate,
}

/// <summary>A CommitTrans or Rollback outcome: ACE's error, or a named case, with what was resolved.</summary>
public readonly record struct ResolutionOutcome(MutationError? Error = null, MutationOpen Open = MutationOpen.None, string? Detail = null, int ResolvedChanges = 0)
{
    public bool Succeeded => Error is null && Open == MutationOpen.None;
}

/// <summary>
/// Typed refusal exception thrown by the legacy parameterless <see cref="TransactionCoordinator.BeginTrans()"/>
/// overload when flushing pending deferred close catalog edits fails with an unrecorded <see cref="MutationOpen"/>
/// refusal (BUG-CRB-037). Callers that handle <see cref="MutationOpen"/> directly should use
/// <see cref="TransactionCoordinator.BeginTrans(out MutationOpen, out string?)"/>.
/// </summary>
public sealed class BeginTransRefusalException(MutationOpen open, string detail) : Exception(detail)
{
    public MutationOpen Open { get; } = open;

    public string Detail { get; } = detail;
}

/// <summary>
/// An Update's acceptance by the Workspace: whether the change joined the change set, and the error or named case. An
/// accepted automatic operation whose publication did not happen carries <see cref="MutationOpen.Publication"/>.
/// </summary>
public readonly record struct AcceptOutcome(bool Accepted, MutationError? Error = null, MutationOpen Open = MutationOpen.None, string? Detail = null);

/// <summary>
/// A completed publication (T-TXN-54): how many accepted changes it carried and the native program it ran, whose
/// effects and receipts distinguish final images, unique pages, transferred bytes and flushes.
/// </summary>
public sealed record PublicationReceipt(int Changes, NativeProgram Program);

/// <summary>The logical outcome of a <see cref="ResolutionAttempt"/> (II-08 §19, Figure F-61).</summary>
public enum ResolutionLogicalOutcome
{
    Committed,
    RolledBack,
    PrivateFailure,
    PartialFailure,
    Uncertain,
    HandedOff,
    RollbackFailed,
}

/// <summary>Typed nodes executed within a <see cref="ResolutionAttempt"/> (II-08 §19, T-TXN-37).</summary>
public enum ResolutionNodeKind
{
    Claimed,
    PolicyBound,
    Prepared,
    AdmissionHeld,
    NativeExecuted,
    PublishViews,
    ResolveFrames,
    RequestedFlush,
    ReturnPrepared,
    AdapterHandoff,
    DeferredReleasesDrained,
    RollbackCompiled,
    RollbackExecuted,
}

/// <summary>Per-participant resolution outcome in a multi-file vector (II-08 §19, T-TXN-09, T-LOCK-33).</summary>
public enum ParticipantOutcomeKind
{
    Untouched,
    Completed,
    FailedBeforeEffects,
    FailedAfterEffects,
    Uncertain,
    HandedOff,
    RolledBack,
    RollbackFailed,
}

/// <summary>Per-participant state and evidence in <see cref="ResolutionReceipt"/> (II-08 §19, T-TXN-09, T-LOCK-33).</summary>
public sealed record ParticipantResolutionState
{
    public required PageCache Cache { get; init; }

    public FileIdentity? Identity { get; init; }

    public ulong FileIncarnation { get; init; }

    public ParticipantOutcomeKind Outcome { get; init; }

    public PublicationAttempt? Attempt { get; init; }

    public NativeProgram? Program { get; init; }

    public NativeSurvivalEvidence Survival { get; init; } = NativeSurvivalEvidence.Empty();

    public bool DomainRestricted { get; init; }

    public string? Failure { get; init; }
}

/// <summary>
/// Total typed outcome receipt of a <see cref="ResolutionAttempt"/> (II-08 §19, Figure F-61; T-TXN-09, T-TXN-31..37,
/// T-LOCK-33, T-LOCK-65). Preserves completed logical nodes, native survival evidence, per-participant outcome vector,
/// and return milestones even when a later error or marshalling failure occurs.
/// </summary>
public sealed record ResolutionReceipt
{
    public required ulong WorkspaceIncarnation { get; init; }

    public required ulong ResolutionSerial { get; init; }

    public int? FrameId { get; init; }

    public required ResolutionLogicalOutcome LogicalScopeOutcome { get; init; }

    public required IReadOnlyList<ParticipantResolutionState> Participants { get; init; }

    public IReadOnlyList<ulong> PublishedViewSerials { get; init; } = [];

    public IReadOnlyList<ulong> RetainedOldViewSerials { get; init; } = [];

    public required IReadOnlyList<ResolutionNodeKind> CompletedLogicalNodes { get; init; }

    public required NativeSurvivalEvidence NativeSurvivalEvidence { get; init; }

    public bool ForceRequested { get; init; }

    public bool? ForceSucceeded { get; init; }

    public required ReturnEvidence Return { get; init; }

    public int CompletedChangeCount { get; init; }

    public int ResultingDepth { get; init; }

    public string? PrimaryError { get; init; }

    public IReadOnlyList<string> OrderedSecondaryErrors { get; init; } = [];

    public string? PermittedContinuation { get; init; }

    public bool IsEmptyCommit { get; init; }

    public bool IsRollback { get; init; }
}

/// <summary>
/// The single owning resolution attempt allocated and claimed before the first native effect (II-08 §19, T-TXN-35).
/// Joins Workspace frame ownership, compiled per-file publication attempts, deferred interface release storage, and
/// the typed <see cref="ResolutionReceipt"/>.
/// </summary>
public sealed class ResolutionAttempt
{
    internal ResolutionAttempt(
        ulong workspaceIncarnation,
        int? frameId,
        ulong resolutionSerial,
        long ownerGeneration,
        string logicalPolicyId,
        string environmentId,
        bool requestedForceIntent)
    {
        WorkspaceIncarnation = workspaceIncarnation;
        FrameId = frameId;
        ResolutionSerial = resolutionSerial;
        OwnerGeneration = ownerGeneration;
        LogicalPolicyId = logicalPolicyId;
        EnvironmentId = environmentId;
        RequestedForceIntent = requestedForceIntent;
    }

    public ulong WorkspaceIncarnation { get; }

    public int? FrameId { get; }

    public ulong ResolutionSerial { get; }

    public long OwnerGeneration { get; }

    public string LogicalPolicyId { get; internal set; }

    public string EnvironmentId { get; }

    public bool RequestedForceIntent { get; }

    public bool Claimed { get; internal set; }

    public bool Settled { get; internal set; }

    public bool Transferred { get; internal set; }

    public bool CancellationRequested { get; internal set; }

    public bool CloseHandedOff { get; internal set; }

    public string? RequiredNextAction { get; internal set; }

    public DeferredReleaseQueue DeferredReleases { get; } = new();

    public List<ParticipantResolutionState> Participants { get; } = [];

    public List<ResolutionNodeKind> CompletedLogicalNodes { get; } = [];

    public ResolutionReceipt? Receipt { get; internal set; }

    public void RequestCancel() => CancellationRequested = true;
}

/// <summary>Which catalog mutation queued a <see cref="DeferredCatalogCommit"/>.</summary>
public enum DeferredCatalogCommitKind
{
    /// <summary>
    /// Deferred <c>MSysQueries</c> TableDef counts / <c>MSysObjects.Flags</c> commit queued by
    /// <c>SchemaWriter.CreateQueryDef</c> or <c>UpdateQueryDefSql</c> (<c>evidence/r-q39-querydef-bytes</c>).
    /// </summary>
    QueryDef,

    /// <summary>
    /// Deferred TableDef page rewrite queued by DAO <c>TableDefs.Append</c> (<c>evidence/r-q15-ddl-open/counter-dao-append-pages</c>,
    /// <c>evidence/r-q28-schema-write-open/dao-fields-4-timing</c>, <c>evidence/r-q41-create-session-counter/ddl-tabledefs-append-*</c>):
    /// ACE rewrites the newly created TableDef page about 0.5 s after return (+1), absorbs it into the next exclusive
    /// <c>TableDefs.Append</c> when sooner (&lt; 0.50 s), or flushes it first at <c>Database.Close</c> (+1).
    /// </summary>
    TableDefAppend,

    /// <summary>
    /// Deferred TableDef / MSysObjects rewrite queued by DAO <c>TableDefs(t).Fields.Delete</c>
    /// (<c>evidence/r-q57-ready-gate/dao-fields-delete-unindexed-accdb</c>). Must flush before any subsequent
    /// TableDef-modifying DDL or property update so the dropped column is never resurrected (BUG-REV-024).
    /// </summary>
    DaoDropColumn,

    /// <summary>
    /// Deferred draft-index attachment (TableDef + usage map + 1–2 empty leaf pages consuming from the session's
    /// 32-page extent reservation) queued by shared ACCDB DAO <c>TableDefs.Append</c> with 1–2 draft indexes
    /// (<c>evidence/r-q77-lab-ready-gate/querydef-action-params-tabledefs-append-and-ansi92-ddl</c>,
    /// <c>evidence/r-q52-ddl-make-domain/dao-idx-empty-accdb</c>): absorbed by a consecutive same-burst DAO
    /// <c>TableDefs.Append</c> (+0 commits) or flushed before Close (+1 commit).
    /// </summary>
    DraftTableDefIndexes,
}

/// <summary>
/// A deferred catalog commit queued on a <see cref="PageCache"/>:
/// <list type="bullet">
/// <item><see cref="DeferredCatalogCommitKind.QueryDef"/>: queued by <c>SchemaWriter.CreateQueryDef</c> (5th commit) or
/// <c>SchemaWriter.UpdateQueryDefSql</c> (close commit) (<c>evidence/r-q39-querydef-bytes</c>).</item>
/// <item><see cref="DeferredCatalogCommitKind.TableDefAppend"/>: queued by DAO <c>TableDefs.Append</c>
/// (<c>evidence/r-q15-ddl-open/counter-dao-append-pages</c>, <c>evidence/r-q28-schema-write-open/dao-fields-4-timing</c>,
/// <c>evidence/r-q41-create-session-counter/ddl-tabledefs-append-*</c>).</item>
/// </list>
/// </summary>
public sealed record DeferredCatalogCommit(
    IReadOnlyList<PageEdit> Edits,
    IReadOnlyList<LockResource> Footprint,
    int? PendingQueryObjectId = null,
    int? PendingQueryFlags = null,
    DeferredCatalogCommitKind Kind = DeferredCatalogCommitKind.QueryDef,
    TimeSpan? QueuedAt = null,
    uint? PendingTableDefPage = null,
    IReadOnlyList<uint>? ConsumedReservedPages = null);

/// <summary>
/// Where a Workspace's publication writes (II-08 §19; W-05/same-width-mutation): the file session's positioned handle
/// for a cache, under the session's writer lease (II-09 §3 Step 1, taken on the explicit reopen path when the session
/// was admitted as a reader). The platform adapter supplies it; the ISAM decides no admission of its own.
/// </summary>
public interface IPublicationTarget
{
    /// <summary>
    /// The writable handle of the file <paramref name="cache"/> caches, whose committed images of
    /// <paramref name="pages"/> must still be the file's (another writer may have used a gap in the lease); null with
    /// the reason, before any native effect, when it cannot be had.
    /// </summary>
    IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure);

    /// <summary>
    /// Whether the session owning <paramref name="cache"/> opened or created the database exclusively (no
    /// <c>.laccdb</c>/<c>.ldb</c> lock file), selecting page-0 commit counter slot <c>[0x0E00, 0x0E02)</c> instead of
    /// the shared slot <c>[0x0E02, 0x0E04)</c> (R-FMT-2; R-CRASH-1 CRASH-ORDER; evidence/r-q41-create-session-counter).
    /// </summary>
    bool IsExclusiveSession(PageCache cache) => false;

    /// <summary>
    /// Whether this binding writes to the secondary shared commit-counter slot <c>[0x0E04, 0x0E06)</c> because the
    /// process pool's first handle on the file opened read-only and non-exclusively (<c>r-q52/mh-rofirst-dynaset-edit-*</c>).
    /// </summary>
    bool IsSecondaryCommitSlot(PageCache cache) => false;

    /// <summary>
    /// Attempt a live monotonic <c>LargeCapable -&gt; LargeActive</c> Phase 1 Page 0 seal (<c>A-04 §4.3</c>,
    /// <c>PRD-v1.2-04</c>, <c>T-LARGE-04</c>, <c>T-LARGE-11</c>, <c>T-LARGE-18</c>) when a mutation or publication on
    /// <paramref name="cache"/> hits <see cref="Edit.MutationError.DatabaseSizeLimit"/> (<c>DAO 3049</c>).
    /// Returns <see langword="null"/> when the file is not in <see cref="LargeFileState.LargeCapable"/> (e.g.
    /// <c>Standard</c>, Jet 4 MDB, already <c>LargeActive</c>, or <c>UnsealedOversizedRecovery</c>) so callers keep
    /// the original <c>3049</c> error untouched.
    /// </summary>
    LargeFileSealOutcome? TryAutoSealLargeFileMode(PageCache cache) => null;
}

/// <summary>
/// How a publication is written (W-05/same-width-mutation, W-05/growth-structural-closure), with what the records decide
/// and what they leave open:
/// <list type="bullet">
/// <item><b>Timing</b>: an outer CommitTrans publishes before it returns (R-TXN-1 TXN-FLUSH-COMMIT: ACE issues the
/// transaction's writes on the calling thread before the return), and so does an automatic operation at its end
/// (II-08 §12: "Commit-time explicit and operation-end implicit publication are the initial construction choices"). ACE
/// returns from an implicit statement first and its background writer issues the burst 500 to 545 ms later
/// (TXN-FLUSH-OP, TXN-FLUSH-BEHIND): CalcDb's file is final earlier, which is never worse for an opener after a crash,
/// and the write-behind owner is W-05/resolution-live-rollback's.</item>
/// <item><b>Order</b> (R-CRASH-1 CRASH-ORDER): one final image per page in CRASH-ORDER-DATA with MAP-AFTER, data pages
/// before index leaves; a modification writes no new page and no map. When a publication increments the ACCDB page-0
/// commit counter at offset 3586 (new lazy burst or immediate commit), page 0 is transferred as a 2-byte
/// <c>[3586, 3588)</c> bracket before and after the statement's existing pages (after any appended pages).</item>
/// <item><b>Flush</b>: ACE's own calls never flush; one FlushFileBuffers comes from its timer thread 2.33 to 2.89 s after
/// the burst. CalcDb issues none for an ordinary commit; dbForceOSFlush (not yet traced) requests a final flush barrier.
/// The timer's flush is a background owner CalcDb does not have yet.</item>
/// </list>
/// </summary>
public static class PublicationPolicy
{
    /// <summary>The program policy of an ordinary commit or automatic operation.</summary>
    public static ProgramPolicy Ordinary { get; } = ProgramPolicy.CrashOrderData;

    /// <summary>CommitTrans with dbForceOSFlush: the same images, then one flush barrier.</summary>
    public static ProgramPolicy Forced { get; } = ProgramPolicy.CrashOrderData with { Name = "CRASH-ORDER-DATA/MAP-AFTER+FLUSH", FinalFlush = true };
}

/// <summary>
/// Close-commit obligations transferred from a closing Workspace handle when other bindings of the pooled file session
/// stay open, so the final closing binding publishes one closing commit
/// (<c>r-q52/mh-twows-both-close-commit-accdb</c>, <c>r-q52/mh-twows-both-close-commit-mdb</c>).
/// </summary>
public sealed class PooledCloseObligations
{
    public bool AllocatedGlobalMap { get; set; }

    public bool ReservedExtent { get; set; }

    public bool ReusableExtentSession { get; set; }

    public bool CloseCommitRequired { get; set; }

    public bool FoldedCloseCommitRequired { get; set; }

    public bool SplitDeferredCloseEdits { get; set; }

    public bool OrdinalPositionDeferredClose { get; set; }

    public bool PendingReservedGap { get; set; }

    public bool PendingSql3010ReservedGap { get; set; }
    public bool PendingTxnDdlReservedGap { get; set; }
    public List<uint> Pending3022SplitHoles { get; } = [];

    public bool Jet4MdbRollbackPending { get; set; }

    public bool RollbackExtentPending { get; set; }

    public List<uint> SessionReservedExtent { get; } = [];

    public List<uint> ReleaseAtClose { get; } = [];

    public List<PageEdit> DeferredCloseEdits { get; } = [];

    public List<uint> PendingGroup2AllocatedPages { get; } = [];

    public List<uint> PendingRolledBackPages { get; } = [];

    public List<uint> PendingRetiredChainPages { get; } = [];

    public Dictionary<uint, int> PendingDdlRollbackRowCountDeltas { get; } = [];

    public Dictionary<uint, List<int>> PendingDdlRollbackUniqueEntryCounts { get; } = [];

    public bool HasWork => AllocatedGlobalMap
        || ReservedExtent
        || ReusableExtentSession
        || CloseCommitRequired
        || FoldedCloseCommitRequired
        || SplitDeferredCloseEdits
        || PendingReservedGap
        || PendingSql3010ReservedGap
        || PendingTxnDdlReservedGap
        || Pending3022SplitHoles.Count > 0
        || Jet4MdbRollbackPending
        || RollbackExtentPending
        || SessionReservedExtent.Count > 0
        || ReleaseAtClose.Count > 0
        || DeferredCloseEdits.Count > 0
        || PendingGroup2AllocatedPages.Count > 0
        || PendingRolledBackPages.Count > 0
        || PendingRetiredChainPages.Count > 0
        || PendingDdlRollbackRowCountDeltas.Count > 0
        || PendingDdlRollbackUniqueEntryCounts.Count > 0;

    public void Clear()
    {
        AllocatedGlobalMap = false;
        ReservedExtent = false;
        ReusableExtentSession = false;
        CloseCommitRequired = false;
        FoldedCloseCommitRequired = false;
        SplitDeferredCloseEdits = false;
        PendingReservedGap = false;
        PendingSql3010ReservedGap = false;
        PendingTxnDdlReservedGap = false;
        Pending3022SplitHoles.Clear();
        Jet4MdbRollbackPending = false;
        RollbackExtentPending = false;
        SessionReservedExtent.Clear();
        ReleaseAtClose.Clear();
        DeferredCloseEdits.Clear();
        PendingGroup2AllocatedPages.Clear();
        PendingRolledBackPages.Clear();
        PendingRetiredChainPages.Clear();
        PendingDdlRollbackRowCountDeltas.Clear();
        PendingDdlRollbackUniqueEntryCounts.Clear();
    }
}

/// <summary>
/// One explicit BeginTrans level (II-08 §§1–2 <c>ExplicitFrame</c>): its logical deltas, here the accepted row changes in
/// acceptance order. Its page before-images are the participants' <see cref="PrivateOverlay"/> scope-before images, one
/// overlay scope per level, so a level owns no page copies of its own.
/// </summary>
public sealed class ExplicitFrame
{
    internal ExplicitFrame(int level) => Level = level;

    /// <summary>1 for the outermost level.</summary>
    public int Level { get; }

    internal List<AcceptedRowChange> Changes { get; } = [];

    internal int UnwrittenCount { get; set; }

    private PageCache? _singlePhysicalFile;
    private bool _hasMultiplePhysicalFiles;

    internal void NotePhysicalFile(PageCache? file)
    {
        if (file is null || _hasMultiplePhysicalFiles)
        {
            return;
        }
        if (_singlePhysicalFile is null)
        {
            _singlePhysicalFile = file;
        }
        else if (!ReferenceEquals(_singlePhysicalFile, file))
        {
            _hasMultiplePhysicalFiles = true;
        }
    }

    internal void MergePhysicalFilesFrom(ExplicitFrame child)
    {
        if (child._hasMultiplePhysicalFiles)
        {
            _hasMultiplePhysicalFiles = true;
        }
        else if (child._singlePhysicalFile is { } cf)
        {
            NotePhysicalFile(cf);
        }
    }

    /// <summary>
    /// O(1) check whether this frame contains any accepted change not already readable through
    /// <paramref name="readable"/>'s live workspace overlay (Wave 7: COM-03).
    /// </summary>
    public bool HasChangeOutsideOverlay(PageCache readable) =>
        Changes.Count > 0
        && (UnwrittenCount > 0 || _hasMultiplePhysicalFiles || !ReferenceEquals(_singlePhysicalFile, readable));

    internal int StatementCount { get; set; }

    internal bool HasNonInsertSelectWork { get; set; }

    internal Dictionary<(PageCache Cache, uint TableDefPage), AutoNumberMark>? ConsumedAutoNumbers { get; set; }

    public bool HasConsumedAutoNumbers => ConsumedAutoNumbers is { Count: > 0 };

    internal HashSet<(PageCache Cache, uint TableDefPage)>? StatementTableDefPages { get; set; }

    internal HashSet<(PageCache Cache, ulong Page)>? LockedDataPages { get; set; }

    internal bool HasAutoNumberTarget { get; set; }

    internal bool HasGeneratedAutoNumber { get; set; }

    internal HashSet<PageCache>? RolledBackGlobalMapAllocations { get; set; }

    internal HashSet<PageCache>? RolledBackNonAutoCloseCommits { get; set; }

    internal Dictionary<PageCache, HashSet<uint>>? RolledBackNonAutoTableDefPages { get; set; }

    internal Dictionary<AutoNumberCounter, long>? InitialExplicitCounters { get; private set; }

    internal (AutoNumberCounter Counter, long Value)? PendingCounterReseed { get; set; }

    internal bool FlushedTableDefOnPeerConflict { get; set; }

    internal HashSet<PageCache>? SchemaChangedCaches { get; private set; }

    internal List<FileParticipant>? BaselineScopedParticipants { get; set; }

    internal Dictionary<(PageCache Cache, ulong Page), PageRole>? BaselineSideEffectRoles { get; set; }

    internal HashSet<PageCache>? BaselinePendingCloseCommit { get; set; }

    internal HashSet<PageCache>? SchemaAllocatedCaches { get; private set; }

    internal Dictionary<PageCache, int>? SchemaCatalogAllocCounts { get; private set; }

    internal Dictionary<PageCache, ulong>? SchemaBaseExtent { get; set; }

    internal Dictionary<PageCache, HashSet<string>>? TxnCreatedTables { get; set; }

    internal HashSet<PageCache>? TxnDroppedPersistedTableCaches { get; private set; }

    internal HashSet<PageCache>? DaoCreatedTableCaches { get; private set; }

    internal Dictionary<PageCache, PropertyTxnRollbackPlan>? PropertyTxnRollbacks { get; private set; }

    internal sealed class PropertyTxnRollbackPlan
    {
        public List<PageEdit> GlobalMapEdits { get; } = [];
        public List<uint> NewlyClearedPages { get; } = [];
        public HashSet<uint> FreedInTxnPages { get; } = [];
        public uint? AnchorPage { get; set; }
        public bool FreedPendingRetiredChain { get; set; }
    }

    internal bool HasAnySchemaChanges => SchemaChangedCaches is { Count: > 0 };

    internal bool HasSchemaChangesFor(PageCache cache) => SchemaChangedCaches is not null && SchemaChangedCaches.Contains(cache);

    internal bool HasSchemaPageAllocationFor(PageCache cache) => SchemaAllocatedCaches is not null && SchemaAllocatedCaches.Contains(cache);

    internal int SchemaCatalogAllocCountFor(PageCache cache) =>
        SchemaCatalogAllocCounts is not null && SchemaCatalogAllocCounts.TryGetValue(cache, out int c) ? c : 0;

    internal void MarkSchemaChanged(PageCache cache)
    {
        SchemaChangedCaches ??= new HashSet<PageCache>(ReferenceEqualityComparer.Instance);
        SchemaChangedCaches.Add(cache);
    }

    internal void MarkSchemaPageAllocated(PageCache cache)
    {
        SchemaAllocatedCaches ??= new HashSet<PageCache>(ReferenceEqualityComparer.Instance);
        SchemaAllocatedCaches.Add(cache);
    }

    internal void IncrementSchemaCatalogAlloc(PageCache cache)
    {
        SchemaCatalogAllocCounts ??= new Dictionary<PageCache, int>(ReferenceEqualityComparer.Instance);
        SchemaCatalogAllocCounts[cache] = SchemaCatalogAllocCounts.GetValueOrDefault(cache) + 1;
    }

    internal bool HasTxnDroppedPersistedTableFor(PageCache cache) =>
        TxnDroppedPersistedTableCaches is not null && TxnDroppedPersistedTableCaches.Contains(cache);

    internal void MarkTxnDroppedPersistedTable(PageCache cache)
    {
        TxnDroppedPersistedTableCaches ??= new HashSet<PageCache>(ReferenceEqualityComparer.Instance);
        TxnDroppedPersistedTableCaches.Add(cache);
    }

    internal void MergeSchemaFrom(ExplicitFrame inner)
    {
        if (inner.SchemaChangedCaches is { Count: > 0 } changed)
        {
            SchemaChangedCaches ??= new HashSet<PageCache>(ReferenceEqualityComparer.Instance);
            SchemaChangedCaches.UnionWith(changed);
        }
        if (inner.SchemaAllocatedCaches is { Count: > 0 } allocated)
        {
            SchemaAllocatedCaches ??= new HashSet<PageCache>(ReferenceEqualityComparer.Instance);
            SchemaAllocatedCaches.UnionWith(allocated);
        }
        if (inner.SchemaCatalogAllocCounts is { Count: > 0 } counts)
        {
            SchemaCatalogAllocCounts ??= new Dictionary<PageCache, int>(ReferenceEqualityComparer.Instance);
            foreach ((PageCache cache, int count) in counts)
            {
                SchemaCatalogAllocCounts[cache] = SchemaCatalogAllocCounts.GetValueOrDefault(cache) + count;
            }
        }
        if (inner.SchemaBaseExtent is { Count: > 0 } extents)
        {
            SchemaBaseExtent ??= new Dictionary<PageCache, ulong>(ReferenceEqualityComparer.Instance);
            foreach ((PageCache cache, ulong extent) in extents)
            {
                SchemaBaseExtent.TryAdd(cache, extent);
            }
        }
        if (inner.TxnCreatedTables is { Count: > 0 } created)
        {
            TxnCreatedTables ??= new Dictionary<PageCache, HashSet<string>>(ReferenceEqualityComparer.Instance);
            foreach ((PageCache cache, HashSet<string> names) in created)
            {
                if (!TxnCreatedTables.TryGetValue(cache, out HashSet<string>? dest))
                {
                    TxnCreatedTables[cache] = dest = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                }
                dest.UnionWith(names);
            }
        }
        if (inner.TxnDroppedPersistedTableCaches is { Count: > 0 } dropped)
        {
            TxnDroppedPersistedTableCaches ??= new HashSet<PageCache>(ReferenceEqualityComparer.Instance);
            TxnDroppedPersistedTableCaches.UnionWith(dropped);
        }
        if (inner.DaoCreatedTableCaches is { Count: > 0 } daoCreated)
        {
            DaoCreatedTableCaches ??= new HashSet<PageCache>(ReferenceEqualityComparer.Instance);
            DaoCreatedTableCaches.UnionWith(daoCreated);
        }
    }

    internal void RecordTxnCreatedTable(PageCache cache, string tableName, bool isDao = false)
    {
        TxnCreatedTables ??= new Dictionary<PageCache, HashSet<string>>(ReferenceEqualityComparer.Instance);
        if (!TxnCreatedTables.TryGetValue(cache, out HashSet<string>? names))
        {
            TxnCreatedTables[cache] = names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
        names.Add(tableName);
        if (isDao)
        {
            DaoCreatedTableCaches ??= new HashSet<PageCache>(ReferenceEqualityComparer.Instance);
            DaoCreatedTableCaches.Add(cache);
        }
    }

    internal void RecordPropertyTxnOverlay(PageCache cache, PhysicalChange physical)
    {
        PropertyTxnRollbacks ??= new Dictionary<PageCache, PropertyTxnRollbackPlan>(ReferenceEqualityComparer.Instance);
        if (!PropertyTxnRollbacks.TryGetValue(cache, out PropertyTxnRollbackPlan? plan))
        {
            PropertyTxnRollbacks[cache] = plan = new PropertyTxnRollbackPlan();
        }
        uint globalMapPage = FormatDescriptor.Jet4Family.Map.GlobalMapPage;
        for (int i = 0; i < physical.Edits.Count; i++)
        {
            if (physical.Edits[i].Page == globalMapPage && physical.Edits[i].Role == PageRole.Map)
            {
                plan.GlobalMapEdits.Add(physical.Edits[i]);
            }
        }
        HashSet<uint> consumed = [.. physical.ConsumedReservedPages];
        foreach (uint ap in physical.AllocatedGlobalMapPages)
        {
            AnchorPageIfMissing(plan, ap);
            if (!consumed.Contains(ap) && !plan.NewlyClearedPages.Contains(ap))
            {
                plan.NewlyClearedPages.Add(ap);
            }
        }
        foreach (uint rp in physical.ReservedExtentPages)
        {
            if (!plan.NewlyClearedPages.Contains(rp))
            {
                plan.NewlyClearedPages.Add(rp);
            }
        }
        foreach (uint freed in physical.ReleasedFromPendingClose)
        {
            plan.FreedInTxnPages.Add(freed);
        }
        if (physical.ReleasedFromPendingClose.Count > 0)
        {
            plan.FreedPendingRetiredChain = true;
        }
    }

    private static void AnchorPageIfMissing(PropertyTxnRollbackPlan plan, uint ap)
    {
        if (plan.AnchorPage is null || ap < plan.AnchorPage.Value)
        {
            plan.AnchorPage = ap;
        }
    }

    internal bool HasDaoCreatedTableFor(PageCache cache) =>
        DaoCreatedTableCaches is not null && DaoCreatedTableCaches.Contains(cache);

    internal bool IsTxnCreatedTable(PageCache cache, string tableName) =>
        TxnCreatedTables is not null
        && TxnCreatedTables.TryGetValue(cache, out HashSet<string>? names)
        && names.Contains(tableName);

    internal void RemoveTxnCreatedTable(PageCache cache, string tableName)
    {
        if (TxnCreatedTables is not null && TxnCreatedTables.TryGetValue(cache, out HashSet<string>? names))
        {
            names.Remove(tableName);
        }
    }

    internal void SaveExplicitCounterBefore(AutoNumberCounter counter, long? valueBefore = null)
    {
        InitialExplicitCounters ??= new Dictionary<AutoNumberCounter, long>(ReferenceEqualityComparer.Instance);
        InitialExplicitCounters.TryAdd(counter, valueBefore ?? counter.Last);
    }

    internal void MergeExplicitCountersFrom(ExplicitFrame child)
    {
        if (child.InitialExplicitCounters is { Count: > 0 } saved)
        {
            InitialExplicitCounters ??= new Dictionary<AutoNumberCounter, long>(ReferenceEqualityComparer.Instance);
            foreach ((AutoNumberCounter counter, long originalLast) in saved)
            {
                InitialExplicitCounters.TryAdd(counter, originalLast);
            }
        }
        if (child.PendingCounterReseed is { } pending)
        {
            PendingCounterReseed = pending;
        }
    }

    internal void RestoreExplicitCounters()
    {
        PendingCounterReseed = null;
        if (InitialExplicitCounters is not { Count: > 0 } saved)
        {
            return;
        }
        foreach ((AutoNumberCounter counter, long originalLast) in saved)
        {
            counter.Reseed(originalLast);
        }
        saved.Clear();
    }

    internal void ApplyPendingCounterReseed()
    {
        if (PendingCounterReseed is { } pending)
        {
            PendingCounterReseed = null;
            pending.Counter.Reseed(pending.Value);
        }
    }

    /// <summary>
    /// Join <paramref name="mark"/> to the level's mark of its table: the furthest value in the increment's direction (a
    /// reseed sets it), and the first reason a consumption of the level is not the recorded case.
    /// </summary>
    internal void RecordAutoNumber(PageCache cache, uint tableDefPage, AutoNumberMark mark)
    {
        if (!mark.Explicit)
        {
            HasGeneratedAutoNumber = true;
        }
        ConsumedAutoNumbers ??= [];
        var key = (cache, tableDefPage);
        if (!ConsumedAutoNumbers.TryGetValue(key, out AutoNumberMark existing))
        {
            ConsumedAutoNumbers[key] = mark;
            return;
        }
        uint value = mark.Reseed || mark.IsBeyond(existing.Value) ? mark.Value : existing.Value;
        ConsumedAutoNumbers[key] = new AutoNumberMark(
            value,
            mark.Increment,
            existing.Reseed || mark.Reseed,
            existing.Explicit || mark.Explicit,
            existing.Unrecorded ?? mark.Unrecorded,
            existing.CheckConstraintRollbackOnly || mark.CheckConstraintRollbackOnly,
            existing.PlainInsertDuplicateRefusal || mark.PlainInsertDuplicateRefusal);
    }

    /// <summary>
    /// The marks of a resolved inner level join this one; <paramref name="unrecorded"/>, when given, names why they are no
    /// longer the recorded case (a statement level rolled back without its counters written).
    /// </summary>
    internal void MergeAutoNumbersFrom(ExplicitFrame child, string? unrecorded = null)
    {
        if (child.HasGeneratedAutoNumber)
        {
            HasGeneratedAutoNumber = true;
        }
        if (child.ConsumedAutoNumbers is not { Count: > 0 } src)
        {
            return;
        }
        foreach (((PageCache cache, uint tdefPage), AutoNumberMark mark) in src)
        {
            RecordAutoNumber(cache, tdefPage, mark with { Unrecorded = mark.Unrecorded ?? unrecorded });
        }
    }

    public IReadOnlyList<AcceptedRowChange> AcceptedChanges => Changes;

    internal HashSet<PageCache>? GlobalMapAllocatedCaches { get; set; }

    internal StatementFrameCheckpoint CaptureCheckpoint() => new(
        Changes.Count,
        UnwrittenCount,
        StatementCount,
        HasNonInsertSelectWork,
        ConsumedAutoNumbers is { Count: > 0 } ? new Dictionary<(PageCache Cache, uint TableDefPage), AutoNumberMark>(ConsumedAutoNumbers) : null,
        StatementTableDefPages is { Count: > 0 } ? [.. StatementTableDefPages] : null,
        HasAutoNumberTarget,
        HasGeneratedAutoNumber,
        RolledBackGlobalMapAllocations is { Count: > 0 } ? [.. RolledBackGlobalMapAllocations] : null,
        GlobalMapAllocatedCaches is { Count: > 0 } ? [.. GlobalMapAllocatedCaches] : null,
        InitialExplicitCounters is { Count: > 0 } ? new Dictionary<AutoNumberCounter, long>(InitialExplicitCounters, ReferenceEqualityComparer.Instance) : null,
        PendingCounterReseed,
        LockedDataPages is { Count: > 0 } ? [.. LockedDataPages] : null,
        _singlePhysicalFile,
        _hasMultiplePhysicalFiles);

    internal void RestoreCheckpoint(StatementFrameCheckpoint checkpoint)
    {
        if (Changes.Count > checkpoint.ChangesCount)
        {
            Changes.RemoveRange(checkpoint.ChangesCount, Changes.Count - checkpoint.ChangesCount);
        }
        UnwrittenCount = checkpoint.UnwrittenCount;
        _singlePhysicalFile = checkpoint.SinglePhysicalFile;
        _hasMultiplePhysicalFiles = checkpoint.HasMultiplePhysicalFiles;
        StatementCount = checkpoint.StatementCount;
        HasNonInsertSelectWork = checkpoint.HasNonInsertSelectWork;
        ConsumedAutoNumbers = checkpoint.ConsumedAutoNumbers is null
            ? null
            : new Dictionary<(PageCache Cache, uint TableDefPage), AutoNumberMark>(checkpoint.ConsumedAutoNumbers);
        StatementTableDefPages = checkpoint.StatementTableDefPages is null ? null : [.. checkpoint.StatementTableDefPages];
        HasAutoNumberTarget = checkpoint.HasAutoNumberTarget;
        HasGeneratedAutoNumber = checkpoint.HasGeneratedAutoNumber;
        RolledBackGlobalMapAllocations = checkpoint.RolledBackGlobalMapAllocations is null ? null : [.. checkpoint.RolledBackGlobalMapAllocations];
        GlobalMapAllocatedCaches = checkpoint.GlobalMapAllocatedCaches is null ? null : [.. checkpoint.GlobalMapAllocatedCaches];
        InitialExplicitCounters = checkpoint.InitialExplicitCounters is null
            ? null
            : new Dictionary<AutoNumberCounter, long>(checkpoint.InitialExplicitCounters, ReferenceEqualityComparer.Instance);
        PendingCounterReseed = checkpoint.PendingCounterReseed;
        LockedDataPages = checkpoint.LockedDataPages is null ? null : [.. checkpoint.LockedDataPages];
    }
}

internal sealed record StatementFrameCheckpoint(
    int ChangesCount,
    int UnwrittenCount,
    int StatementCount,
    bool HasNonInsertSelectWork,
    Dictionary<(PageCache Cache, uint TableDefPage), AutoNumberMark>? ConsumedAutoNumbers,
    HashSet<(PageCache Cache, uint TableDefPage)>? StatementTableDefPages,
    bool HasAutoNumberTarget,
    bool HasGeneratedAutoNumber,
    HashSet<PageCache>? RolledBackGlobalMapAllocations,
    HashSet<PageCache>? GlobalMapAllocatedCaches,
    Dictionary<AutoNumberCounter, long>? InitialExplicitCounters,
    (AutoNumberCounter Counter, long Value)? PendingCounterReseed,
    HashSet<(PageCache Cache, ulong Page)>? LockedDataPages,
    PageCache? SinglePhysicalFile,
    bool HasMultiplePhysicalFiles);

/// <summary>
/// The AutoNumber a transaction level consumed in one table (R-FMT-2 Generated values), persisted to TableDef 0x14 by
/// outer <see cref="TransactionCoordinator.CommitTrans"/> when not yet written by an accepted insert, and by outer
/// <see cref="TransactionCoordinator.Rollback"/> for recorded cases: unit-increment ACCDB levels on an existing or new
/// page (<c>evidence/r-q18-statements/ins-clean-fail-txn-rollback</c>,
/// <c>evidence/r-q27-autonumber-txn/ins-one-existing-txn-rb</c>, <c>ins-four-existing-txn-rb</c>,
/// <c>rs-addnew-txn-rb-existing</c>, <c>rs-addnew-txn-rb-newpage</c>, <c>ins-dup-plain-txn-rb</c>,
/// <c>ins-nested-inner-rb-outer-rb</c>), Jet 4 MDB clean SQL <c>INSERT ... SELECT</c> taking a new page
/// (<c>ins-txn-rb-mdb</c>), and positive non-1 increment ACCDB multi-row <c>INSERT ... SELECT</c> into an empty table
/// taking a new page (<c>ins-txn-rb-counter-100-5</c>). <see cref="Explicit"/> records whether an explicit AutoNumber
/// value was supplied; <see cref="Unrecorded"/> names any unrecorded consumption of the level: unrecorded non-1
/// increment Rollbacks refuse with <see cref="MutationOpen.AutoNumberIncrement"/>, unrecorded Jet 4 MDB Rollbacks
/// refuse with <see cref="MutationOpen.CounterWrite"/>, and other unrecorded unit-increment ACCDB cases succeed
/// writing nothing (keeping the in-memory counter consumed).
/// </summary>
internal readonly record struct AutoNumberMark(
    uint Value,
    int Increment,
    bool Reseed,
    bool Explicit,
    string? Unrecorded,
    bool CheckConstraintRollbackOnly = false,
    bool PlainInsertDuplicateRefusal = false)
{
    /// <summary>Whether <see cref="Value"/> lies beyond <paramref name="stored"/> in the increment's direction.</summary>
    public bool IsBeyond(uint stored) =>
        Increment < 0 ? unchecked((int)Value) < unchecked((int)stored) : unchecked((int)Value) > unchecked((int)stored);

    /// <summary>Whether a Rollback that writes nothing would lose this mark against the <paramref name="stored"/> word.</summary>
    public bool IsLostAgainst(uint stored) => Reseed ? Value != stored : IsBeyond(stored);
}

/// <summary>
/// A file this Workspace writes (II-08 §1 <c>FileParticipant</c>): keyed by the file's cache, it owns the locker's private
/// overlay of that file. Enlisted at the first accepted mutation, not at open (II-08 §1 "Read registration and write
/// enlistment are distinct"); a file enlisted inside a nested level opens one overlay scope per enclosing level, so its
/// scopes line up with the explicit frames (TXN-NEST: a file opened after a nested begin joins and rolls back with it).
/// </summary>
public sealed class FileParticipant : IDisposable
{
    internal FileParticipant(PageCache cache, PrivateOverlay overlay)
    {
        Cache = cache;
        Overlay = overlay;
    }

    public PageCache Cache { get; }

    public PrivateOverlay Overlay { get; }

    /// <summary>Apply an accepted page delta in the open scope (II-03 §5.1 BeginPageEdit through the overlay).</summary>
    public EditResult Edit(ulong page, IPageDelta delta) => Overlay.Edit(page, delta);

    internal void RollbackScope() => Overlay.RollbackScope();

    internal void Rollback() => Overlay.Rollback();

    internal bool DiscardPage(ulong pageNumber) => Overlay.DiscardPage(pageNumber);

    internal ulong MaxOverlayExtent() => Overlay.MaxChangedPagePlusOne;

    public void Dispose() => Overlay.Dispose();
}

/// <summary>
/// The operation frame of one mutation (II-08 §3 <c>OperationFrame</c>): a scope of its own on every participant, so a
/// failed statement restores its own first-change images and keeps the earlier work of the level (T-TXN-04: page 17 back
/// to 9, not to the level's 7). <see cref="Complete"/> merges it into the current level; <see cref="Abandon"/> undoes it.
/// </summary>
public sealed class OperationFrame : IDisposable
{
    private readonly TransactionCoordinator _owner;
    private bool _done;
    private List<FileParticipant>? _scoped;

    internal OperationFrame(TransactionCoordinator owner, bool scopesOpen = true)
    {
        _owner = owner;
        ScopesOpen = scopesOpen;
    }

    internal bool ScopesOpen { get; set; }

    /// <summary>The participants this operation opened a scope on.</summary>
    internal List<FileParticipant> Scoped => _scoped ??= [];

    internal bool HasScoped => _scoped is { Count: > 0 };

    internal FileParticipant? CreatedWithoutScope { get; set; }

    internal AcceptedRowChange? DeferredSingle { get; set; }

    internal AcceptedRowChange? PromotedSingle { get; set; }

    internal AcceptOutcome? DeferredFailure { get; set; }

    /// <summary>Enlist a file for this operation's page edits; its overlay scopes line up with the frames and this operation.</summary>
    public FileParticipant Enlist(PageCache cache) => _owner.EnlistFor(this, cache);

    public void Complete(AcceptedRowChange? change)
    {
        ObjectDisposedException.ThrowIf(_done, this);
        _done = true;
        _owner.EndOperation(this, change, null, commit: true);
    }

    internal void CompleteBatch(IReadOnlyList<AcceptedRowChange> changes)
    {
        ObjectDisposedException.ThrowIf(_done, this);
        _done = true;
        _owner.EndOperation(this, null, changes, commit: true);
    }

    public void Abandon()
    {
        if (!_done)
        {
            _done = true;
            _owner.EndOperation(this, null, null, commit: false);
        }
    }

    public void Dispose() => Abandon();
}

/// <summary>
/// The publication scope of one SQL action statement (R-TXN-1 TXN-STMT; II-08 §3; task sjws). Outside every BeginTrans
/// level the row changes the statement accepts wait in the change set, and its end publishes them as one commit, where
/// a recordset's automatic operation publishes each change on its own. ACE adds one to the ACCDB page-0 commit counter
/// for each Execute statement that changes rows (qualified.md "the page-0 field at offset 3586":
/// evidence/r-q8-header-counter one-insert-sql, two-statements), so the statement publishes as an immediate commit
/// (<see cref="CommitMode.Immediate"/>, the mode of an action Execute). A statement of many rows is one burst of writes
/// inside one page-0 bracket (qualified.md CRASH-ORDER, TXN-FLUSH-OP: evidence/r-etw-rec/update-in-place-4096,
/// delete-indexed-4096, 4,096 and 2,048 rows). Inside a level its changes join the level
/// and its end publishes nothing. The end publishes what the statement accepted after a failure too: its earlier
/// changes survive the failure (TXN-STMT), and a change refused by name was never accepted (EditFrame). The
/// statement's own reads and its next changes see its earlier ones through the Workspace's overlay. ACE writes an
/// implicit statement about 0.5 s after it returns (TXN-FLUSH-OP, TXN-FLUSH-BEHIND); CalcDb's file is final at the end,
/// earlier, as for an automatic operation (<see cref="PublicationPolicy"/>).
/// </summary>
public sealed class StatementScope : IDisposable
{
    private readonly TransactionCoordinator _owner;
    private bool _done;

    internal StatementScope(TransactionCoordinator owner) => _owner = owner;

    /// <summary>End the statement: outside every level, publish what it accepted; the publication's outcome.</summary>
    public ResolutionOutcome Complete()
    {
        if (_done)
        {
            return default;
        }
        _done = true;
        return _owner.EndStatement();
    }

    /// <summary>
    /// Abort the statement cleanly without publishing: discard its own frame, staged edits, accepted-index entries,
    /// counters, AutoNumber marks, locks, and side-effect roles at depth 0 or back to the enclosing level's checkpoint.
    /// </summary>
    public void Abort()
    {
        if (_done)
        {
            return;
        }
        _done = true;
        _owner.AbortStatement();
    }

    /// <summary>
    /// Abort the statement cleanly if neither <see cref="Complete"/> nor <see cref="Abort"/> was called, so unhandled
    /// exceptions unwinding mid-statement never publish partial multi-row or multi-table edits (II-08, R-TXN-1, BUG-CRB-035).
    /// </summary>
    public void Dispose() => Abort();
}

/// <summary>
/// The logical transaction owner of one Workspace (II-08 §1 <c>WorkspaceCoordinator</c>, D-TXN-1; W-05/edit-frames,
/// R-TXN-1 TXN-NEST, TXN-STMT, TXN-TEMP). It keeps the contiguous stack of explicit frames, the files it writes and their
/// private overlays (W-03's <see cref="PrivateOverlay"/>, one per locker and file), and the edit frames of its recordsets.
/// Resolution acts on the current level only: an inner CommitTrans merges the level into its parent (the overlay keeps
/// the parent's earliest before-image, II-08 F-54), an inner Rollback restores the level's scope-before images, an outer
/// Rollback discards the change set; accepted generated tickets stay consumed (CUR-EDIT, R-FMT-2 Generated values).
/// An outer commit, or an automatic operation outside any level, publishes the change set through one
/// <see cref="PublicationAttempt"/> on the file (W-05/same-width-mutation, <see cref="PublicationPolicy"/>) when every
/// change has a physical form and a <see cref="Publisher"/> is set; otherwise the changes wait as
/// <see cref="PendingPublication"/> and the outcome names why. A SQL action statement publishes once, at its end
/// (<see cref="BeginStatement"/>).
/// The Workspace is one local locker (W-05/local-lockers-rebase; II-09 §28, R-TXN-1 TXN-LOCAL): it takes page grants
/// on each file's <see cref="LocalLockManager"/> with its <see cref="WaitPolicy"/> through its <see cref="Scheduler"/>.
/// A change accepted inside a level holds its pages until the outermost resolution (<see cref="LockLifetime.Transaction"/>;
/// an inner Rollback keeps them, as the records resolve only the outermost level: TXN-LOCAL, TXN-RANGE "Open: lock
/// release at an inner level"); an outer Rollback or Close releases them; an outer CommitTrans or an operation outside
/// every level holds them until the publication releases them (<see cref="ReleasePublished"/>).
/// </summary>
public sealed class TransactionCoordinator(LockerId locker) : IDisposable
{
    internal const string PendingRollbackExtentWriteDetail =
        "allocating or touching page 1 while a rolled-back statement's page-1 extent reservation is pending before Close is not recorded (qualified.md R-TXN-1 TXN-STMT Open)";

    internal const string PendingJet4MdbRollbackWriteDetail =
        "writing to a Jet 4 MDB file after a rolled-back statement took a new page and before Close is not recorded (qualified.md R-TXN-1 TXN-STMT Open)";

    internal const string OtherWorkspaceRollbackExtentDetail =
        "another Workspace holds a pending rollback extent reservation on page 1 before Close (qualified.md R-TXN-1 TXN-STMT Open)";

    /// <summary>
    /// Seven BeginTrans levels; the eighth fails 3003 and starts nothing (qualified.md R-TXN-1 TXN-NEST, also on a second
    /// Workspace independently).
    /// </summary>
    public const int MaxDepth = 7;

    /// <summary>
    /// <b>An operation needs a level of its own beyond the user's.</b> A recordset Update at depth 6 or 7 fails 3003 from
    /// DAO.Recordset while BeginTrans to 7 still succeeds (r-txn-1b/nest-depth-recordset-writes, -mdb; TXN-NEST): the
    /// mutation's operation frame is a nested level and only six user levels leave room for it.
    /// </summary>
    public const int MaxWriteDepth = 5;

    /// <summary>
    /// Below this gap two lazy writes stay in one commit-counter burst: ACE's write-behind window ends about 0.5 s after
    /// the return (R-TXN-1 TXN-FLUSH-BEHIND; ETW background writer delay 500–545 ms, TXN-FLUSH-OP), and a write before it
    /// joins it. Paused 100 to 485 ms apart, three runs each, two Deletes counted once; the records give only the nominal
    /// pause, with no per-call timestamps (evidence/r-q8-header-counter two-deletes-*ms-apart; qualified.md the page-0
    /// commit counter).
    /// </summary>
    public static readonly TimeSpan ObservedSameBurstMax = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// The shortest gap observed always to start a new burst: 1 s (1 to 4 s, two runs each). At 500 ms ACE split the burst
    /// in three runs of four, its deferred write of an automatic operation coming 500–545 ms after it (TXN-FLUSH-OP); a gap
    /// in [500 ms, 1 s) is named <see cref="MutationOpen.CommitBurstGap"/>.
    /// </summary>
    public static readonly TimeSpan ObservedNewBurstMin = TimeSpan.FromSeconds(1);

    /// <summary>Upper bound on elapsed time between same-burst delete commits (evidence/r-q67-ready-gate/sort3-np-and-delete-burst-accdb).</summary>
    public static readonly TimeSpan ObservedDeleteSameBurstMax = TimeSpan.FromMilliseconds(505);

    /// <summary>
    /// Upper bound on elapsed time between same-burst lazy writes in an exclusive session: 12 of 12 runs at 450 ms and
    /// 500 ms stay in the same burst (0x0106) across ACCDB and Jet 4 MDB (evidence/r-q41-create-session-counter/rs-burst-450ms-accdb,
    /// evidence/r-q41-create-session-counter/rs-burst-450ms-mdb, evidence/r-q41-create-session-counter/rs-burst-500ms-accdb,
    /// evidence/r-q41-create-session-counter/rs-burst-500ms-mdb); 550 ms and 600 ms vary across ACE repeats between 0x0106
    /// and 0x0107 and remain refused with <see cref="MutationOpen.CommitBurstGap"/>.
    /// </summary>
    public static readonly TimeSpan ObservedExclusiveSameBurstMax = TimeSpan.FromMilliseconds(505);

    /// <summary>
    /// The shortest pause observed after an automatic Delete to start a new burst and flush prior deletions: 650 ms
    /// (<c>evidence/r-q65-ready-gate/edit-publication-counter-and-rules-accdb-mdb</c>, <c>q65-burst-del.accdb</c> calls 274-304).
    /// </summary>
    public static readonly TimeSpan ObservedDeleteNewBurstMin = TimeSpan.FromMilliseconds(650);

    /// <summary>
    /// The shortest pause observed after a shared ACCDB automatic AddNew/Update insert to start a new burst: 750 ms
    /// (<c>evidence/r-q113-ready-gate/unique-3022-split-rollback-holes-and-rover-accdb</c>,
    /// <c>r-q113-unique-3022-holes-rover-v3.a1.json</c> seq 111-&gt;124, 247-&gt;258, 389-&gt;400, 450-&gt;459:
    /// 0x0109 -&gt; 0x010A -&gt; 0x010B -&gt; 0x010C -&gt; 0x010D).
    /// </summary>
    public static readonly TimeSpan ObservedSharedAccdbInsertNewBurstMin = TimeSpan.FromMilliseconds(750);

    private sealed class TableAcceptedIndex
    {
        public int TotalCount;
        public readonly Dictionary<RowId, int> RowCounts = [];
    }

    private readonly List<ExplicitFrame> _frames = [];
    private readonly Dictionary<PageCache, FileParticipant> _participants = [];
    private readonly List<EditFrame> _edits = [];
    private readonly List<PopulationFamily> _populations = [];
    private readonly List<WeakReference<TableCursor>> _tableCursors = [];
    private readonly List<AcceptedRowChange> _pending = [];
    private readonly Dictionary<MutationSemantics, TableAcceptedIndex> _acceptedByTable = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<PageCache, int> _unpublishedGlobalMapActivity = [];
    private readonly Dictionary<PageCache, int> _unpublishedReservedExtent = [];
    private readonly Dictionary<PageCache, int> _unpublishedReusableExtent = [];
    private readonly Dictionary<PageCache, List<PhysicalChange>> _unpublishedExtentChanges = [];
    private readonly HashSet<PageCache> _locked = [];
    private readonly Dictionary<PageCache, TimeSpan> _lazyBursts = [];
    private readonly HashSet<PageCache> _lastLazyBurstWasInsert = [];
    private readonly Dictionary<PageCache, List<uint>> _releaseAtClose = [];
    private readonly HashSet<PageCache> _allocatedGlobalMap = [];
    private readonly HashSet<PageCache> _reservedExtent = [];
    private readonly HashSet<PageCache> _reusableExtentSession = [];
    private readonly Dictionary<PageCache, List<uint>> _sessionReservedExtent = [];
    private Action<PageCache, List<PhysicalChange>>? _activeBatchExtentChanges;
    private readonly HashSet<PageCache> _rollbackExtentPending = [];
    private readonly Dictionary<PageCache, List<uint>> _pendingGroup2AllocatedPages = [];
    private readonly HashSet<PageCache> _closeCommitRequired = [];
    private readonly HashSet<PageCache> _foldedCloseCommitRequired = [];
    private readonly Dictionary<PageCache, List<PageEdit>> _deferredCloseEdits = [];
    private readonly HashSet<PageCache> _splitDeferredCloseEdits = [];
    private readonly HashSet<PageCache> _ordinalPositionDeferredClose = [];
    private readonly Dictionary<(PageCache Cache, uint Page), int> _pendingDdlRollbackRowCountDeltas = [];
    private readonly Dictionary<(PageCache Cache, uint Page), List<int>> _pendingDdlRollbackUniqueEntryCounts = [];
    private sealed class StagedCommitRemovals
    {
        public bool RemoveRolledBackPages { get; set; }
        public List<(PageCache Cache, uint Page)>? CarryKeys { get; set; }
        public List<PageEdit>? DeferredCloseEdits { get; set; }
        public List<uint>? ReservedExtentUnusedPages { get; set; }
    }

    private readonly Dictionary<PageCache, List<uint>> _pendingRolledBackPages = [];
    private readonly Dictionary<PageCache, StagedCommitRemovals> _stagedCommitRemovals = [];

    private bool IsRolledBackFreeStaged(PageCache cache) =>
        _stagedCommitRemovals.TryGetValue(cache, out StagedCommitRemovals? staged) && staged.RemoveRolledBackPages;

    private bool IsCarryKeyStaged((PageCache Cache, uint Page) key) =>
        _stagedCommitRemovals.TryGetValue(key.Cache, out StagedCommitRemovals? staged)
        && staged.CarryKeys is { } keys
        && keys.Contains(key);

    private bool IsDeferredCloseEditStaged(PageCache cache, PageEdit edit) =>
        _stagedCommitRemovals.TryGetValue(cache, out StagedCommitRemovals? staged)
        && staged.DeferredCloseEdits is { } edits
        && edits.Contains(edit);

    private void MergeStagedCommitRemovals(PageCache cache, StagedCommitRemovals incoming)
    {
        if (!_stagedCommitRemovals.TryGetValue(cache, out StagedCommitRemovals? existing))
        {
            _stagedCommitRemovals[cache] = incoming;
            return;
        }
        if (incoming.RemoveRolledBackPages)
        {
            existing.RemoveRolledBackPages = true;
        }
        if (incoming.CarryKeys is { Count: > 0 } keys)
        {
            existing.CarryKeys ??= [];
            existing.CarryKeys.AddRange(keys);
        }
        if (incoming.DeferredCloseEdits is { Count: > 0 } edits)
        {
            existing.DeferredCloseEdits ??= [];
            existing.DeferredCloseEdits.AddRange(edits);
        }
        if (incoming.ReservedExtentUnusedPages is { Count: > 0 } unusedPages)
        {
            existing.ReservedExtentUnusedPages ??= [];
            for (int ui = 0; ui < unusedPages.Count; ui++)
            {
                if (!existing.ReservedExtentUnusedPages.Contains(unusedPages[ui]))
                {
                    existing.ReservedExtentUnusedPages.Add(unusedPages[ui]);
                }
            }
        }
    }
    private readonly HashSet<PageCache> _pendingReservedGap = [];
    private readonly HashSet<PageCache> _pendingSql3010ReservedGap = [];
    private readonly HashSet<PageCache> _pendingTxnDdlReservedGap = [];
    private readonly Dictionary<PageCache, List<uint>> _pending3022SplitHoles = [];
    private readonly Dictionary<PageCache, List<uint>> _pendingRetiredChainPages = [];
    private readonly Dictionary<(PageCache Cache, ulong Page), PageRole> _sideEffectRoles = [];
    private readonly HashSet<PageCache> _pendingCloseCommit = [];
    private readonly HashSet<PageCache> _jet4MdbRollbackPending = [];
    private readonly Dictionary<PageCache, DeferredCatalogCommit> _deferredCatalogCommit = [];
    private PageCache? _statementRollbackGroup2File;
    private OperationFrame? _operation;
    private StatementScope? _statement;
    private int _statementChanges;
    private bool _statementHasSideEffect;
    private int _statementExternalDepth;
    private bool _statementHasOwnLevel;
    private bool _statementIsInsertSelect;
    private bool _statementSpeculative;
    private int? _statementRefusal;
    private bool _statementRefusalIsCheckConstraint;
    private bool _statementRefusalIsFieldRule;
    private ResolutionOutcome? _statementFailure;
    private int _statementPendingStart;
    private StatementFrameCheckpoint? _statementOuterCheckpoint;
    private List<FileParticipant>? _statementScopedParticipants;
    private Dictionary<(PageCache Cache, ulong Page), PageRole>? _statementSavedSideEffectRoles;
    private HashSet<PageCache>? _statementSavedPendingCloseCommit;
    private Dictionary<(PageCache File, ulong Page, LockLifetime Lifetime), int>? _statementLocks;
    private Dictionary<AutoNumberCounter, long>? _statementInitialCounters;
    private int _unwrittenPendingCount;

    /// <summary>
    /// Invoked after a publication writes a TableDef page to disk (<c>(cache, tableDefPage, publishedAutoNumber)</c>),
    /// so the DAO adapter advances its stored-counter floor only when the value actually reaches the file (CUR-EDIT).
    /// </summary>
    public Action<PageCache, uint, uint>? AutoNumberPublished { get; set; }

    /// <summary>ACE default <c>dbMaxLocksPerFile</c> (evidence/r-q94-ready-gate/maxlocksperfile-and-copyfromrecordset-shape-accdb 53113f13f1.a1 call 132).</summary>
    public const int DefaultMaxLocksPerFile = 9500;

    /// <summary>
    /// Base non-data-page lock overhead held by a bulk <c>UPDATE</c> statement (TableDef + map/header + index/cursor;
    /// matches all five ACE 16 data points: <c>evidence/r-txn-1b/implicit-exhaustion-failonerror</c> and
    /// <c>evidence/r-txn-1b/implicit-exhaustion-nofail</c> <c>Big</c> 2 data pages + 3 = 5 -&gt; 510 rows;
    /// <c>evidence/r-q94-ready-gate/maxlocksperfile-and-copyfromrecordset-shape-accdb</c> <c>53113f13f1.a1</c>
    /// <c>ML</c> 2 + 3 = 5 &lt;= 20, <c>MLW</c> 17 + 3 = 20 -&gt; 22 rows, <c>MLW</c> 47 + 3 = 50 -&gt; 62 rows,
    /// and <c>MLW</c> transactional <c>Edit</c> 2 + 3 = 5).
    /// </summary>
    public const int BulkUpdateBaseLockCount = 3;

    private int _maxLocksPerFile = DefaultMaxLocksPerFile;

    /// <summary>
    /// Per-file lock limit configured via <c>DBEngine.SetOption(dbMaxLocksPerFile=62, value)</c>
    /// (II-09 §26, <c>R-LOCK-1</c>). Non-positive values restore <see cref="DefaultMaxLocksPerFile"/>.
    /// </summary>
    public int MaxLocksPerFile
    {
        get => _maxLocksPerFile;
        set => _maxLocksPerFile = value > 0 ? value : DefaultMaxLocksPerFile;
    }

    /// <summary>
    /// Collects the distinct data pages already locked across active <c>BeginTrans</c> frames for <paramref name="cache"/>
    /// so a subsequent SQL <c>UPDATE</c> inside the same transaction enforces <see cref="MaxLocksPerFile"/> cumulatively.
    /// </summary>
    public HashSet<ulong> SnapshotTxnLockedDataPages(PageCache? cache)
    {
        HashSet<ulong> pages = [];
        if (cache is null || _frames.Count == 0)
        {
            return pages;
        }
        foreach (ExplicitFrame frame in _frames)
        {
            if (frame.LockedDataPages is { Count: > 0 } framePages)
            {
                foreach ((PageCache c, ulong p) in framePages)
                {
                    if (ReferenceEquals(c, cache))
                    {
                        pages.Add(p);
                    }
                }
            }
        }
        return pages;
    }

    /// <summary>
    /// Records data pages locked by a succeeding SQL <c>UPDATE</c> inside an active <c>BeginTrans</c> level
    /// so later statements in the transaction count them against <see cref="MaxLocksPerFile"/>.
    /// </summary>
    public void RecordTxnLockedDataPages(PageCache? cache, IEnumerable<ulong> pages)
    {
        if (cache is null || _frames.Count == 0)
        {
            return;
        }
        ExplicitFrame top = _frames[^1];
        top.LockedDataPages ??= [];
        foreach (ulong page in pages)
        {
            top.LockedDataPages.Add((cache, page));
        }
    }

    /// <summary>Whether a SQL action statement is open (<see cref="BeginStatement"/>): its changes publish at its end.</summary>
    public bool InStatement => _statement is not null;

    /// <summary>Whether the open SQL action statement is a multi-row <c>INSERT ... SELECT</c> (<see cref="BeginStatement"/>).</summary>
    internal bool InInsertSelect => _statement is not null && _statementIsInsertSelect;

    /// <summary>Whether an explicit user <c>BeginTrans</c> level is active (excluding a statement's own <c>dbFailOnError</c> level).</summary>
    internal bool InExplicitTransaction => _statement is not null ? _statementExternalDepth > 0 : _frames.Count > 0;

    /// <summary>
    /// Whether the active SQL action statement opened its own <c>dbFailOnError</c> level (either at external depth 0 or
    /// nested inside an explicit <c>BeginTrans</c>), which rolls back through <see cref="RollbackStatementFrame"/>.
    /// </summary>
    internal bool InStatementOwnLevel => _statement is not null && _statementHasOwnLevel && _frames.Count > _statementExternalDepth;

    /// <summary>
    /// Whether the active SQL action statement started outside any explicit transaction (<c>Depth == 0</c>) and opened
    /// its own <c>dbFailOnError</c> statement level (<c>Depth == 1</c>).
    /// </summary>
    internal bool InAutocommitFailOnErrorStatementLevel => _statement is not null && _statementExternalDepth == 0 && _statementHasOwnLevel && _frames.Count == 1;

    /// <summary>
    /// Whether the active SQL action statement started inside a depth-1 explicit transaction (<c>Depth == 1</c>) and
    /// opened its own <c>dbFailOnError</c> statement level (<c>Depth == 2</c>).
    /// </summary>
    internal bool InExplicitTxnFailOnErrorStatementLevel => _statement is not null && _statementExternalDepth == 1 && _statementHasOwnLevel && _frames.Count == 2;

    /// <summary>
    /// Whether the active SQL action statement started inside a depth-1 explicit transaction (<c>Depth == 1</c>)
    /// without opening its own <c>dbFailOnError</c> statement level.
    /// </summary>
    internal bool InExplicitTxnPlainStatement => _statement is not null && _statementExternalDepth == 1 && !_statementHasOwnLevel && _frames.Count == 1;

    /// <summary>Whether the active statement's current transaction level already allocated a GlobalMap page on <paramref name="cache"/>.</summary>
    internal bool HasStatementGlobalMapAllocation(PageCache cache) => _frames.Count > 0 && TookGlobalMapPage(_frames[^1], cache);

    /// <summary>Whether the active statement's current transaction level already accepted at least one row change.</summary>
    internal bool HasStatementAcceptedChanges => _frames.Count > 0 && _frames[^1].Changes.Count > 0;

    /// <summary>Whether the active statement's current transaction level already consumed at least one AutoNumber ticket.</summary>
    internal bool HasStatementConsumedAutoNumbers => _frames.Count > 0 && _frames[^1].ConsumedAutoNumbers is { Count: > 0 };

    /// <summary>Whether the active statement's current transaction level already accepted a downward explicit AutoNumber reseed.</summary>
    internal bool HasStatementDownwardReseed => _frames.Count > 0 && _frames[^1].ConsumedAutoNumbers?.Values.Any(m => m.Reseed) == true;

    /// <summary>
    /// Whether this Workspace holds a rolled-back statement's pending ACCDB page-1 extent reservation on
    /// <paramref name="cache"/> before Close.
    /// </summary>
    internal bool HasPendingRollbackExtent(PageCache cache) => _rollbackExtentPending.Contains(cache);

    /// <summary>Whether <paramref name="cache"/> stopped after a native effect and requires resolution.</summary>
    internal bool IsUnresolved(PageCache cache) => _unresolved.Contains(cache);

    internal void SaveExplicitCounterBefore(AutoNumberCounter counter, long? valueBefore = null)
    {
        if (_frames.Count > 0)
        {
            _frames[^1].SaveExplicitCounterBefore(counter, valueBefore);
        }
    }

    /// <summary>
    /// Record an <see cref="AutoNumberCounter"/>'s value before the active statement mutates it, so
    /// <see cref="StatementScope.Abort"/> restores the exact pre-statement counter even for non-1 increments.
    /// </summary>
    internal void SaveStatementCounterBefore(AutoNumberCounter counter, long? valueBefore = null)
    {
        if (_statement is not null)
        {
            _statementInitialCounters ??= new Dictionary<AutoNumberCounter, long>(ReferenceEqualityComparer.Instance);
            _statementInitialCounters.TryAdd(counter, valueBefore ?? counter.Last);
        }
    }

    internal void RecordPendingCounterReseed(AutoNumberCounter counter, long value, long? valueBefore = null)
    {
        if (_frames.Count > 0)
        {
            ExplicitFrame top = _frames[^1];
            top.SaveExplicitCounterBefore(counter, valueBefore);
            top.PendingCounterReseed = (counter, value);
        }
    }

    /// <summary>
    /// Whether published changes of this Workspace released data pages, dropped-table pages, or reserved page-1 extent
    /// bits of <paramref name="cache"/> whose global-map free bits its closing commit sets
    /// (<see cref="PhysicalChange.ReleasedAtClose"/>; evidence/r-q17-growth/retire-delete-au1-read-open,
    /// evidence/r-q15-ddl-open/counter-drop-pages, evidence/r-q22-lv-open/lv-free-timing-update-chain-*).
    /// </summary>
    public bool ReleasesAtClose(PageCache cache) => _releaseAtClose.ContainsKey(cache);

    /// <summary>
    /// Whether this Workspace's own publications on <paramref name="cache"/> require a closing commit at Database.Close:
    /// true when a publication cleared a global-map free bit on page 1 (allocated or reserved a page;
    /// evidence/r-q11-ddl-closure, evidence/r-q15-ddl-open, evidence/r-q16-overflow) or scheduled
    /// <see cref="PhysicalChange.ReleasedAtClose"/> bits for Close (evidence/r-q17-growth/retire-delete-au1-read-open,
    /// evidence/r-q15-ddl-open/counter-drop-pages, evidence/r-q20-delete-pages,
    /// evidence/r-q22-lv-open/lv-free-timing-update-chain-*). False when a publication only set global-map bits directly
    /// during a statement (freeing chained long-value pages on DELETE:
    /// evidence/r-q19-growth-open/lv-op-delete-row-chain, evidence/r-q22-lv-open/lv-free-timing-delete-chain) or when
    /// another session changed page 1 on disk.
    /// </summary>
    public bool NeedsCloseCommit(PageCache cache) =>
        _allocatedGlobalMap.Contains(cache)
        || _reservedExtent.Contains(cache)
        || _rollbackExtentPending.Contains(cache)
        || _releaseAtClose.ContainsKey(cache)
        || (_pendingRolledBackPages.TryGetValue(cache, out List<uint>? pendingRb) && pendingRb.Count > 0)
        || _deferredCatalogCommit.ContainsKey(cache)
        || _closeCommitRequired.Contains(cache)
        || _foldedCloseCommitRequired.Contains(cache)
        || _deferredCloseEdits.ContainsKey(cache);

    public bool HasParticipant(PageCache cache) => _participants.ContainsKey(cache);

    public bool HasPendingRollbackGuard(PageCache cache) =>
        _jet4MdbRollbackPending.Contains(cache)
        || _rollbackExtentPending.Contains(cache)
        || _pendingGroup2AllocatedPages.ContainsKey(cache)
        || _pendingRolledBackPages.ContainsKey(cache);

    /// <summary>Flush any pending deferred catalog commit on <paramref name="cache"/> without emitting a counter-only commit.</summary>
    public (MutationOpen Open, string? Detail) FlushDeferredCatalogCommitIfAny(PageCache cache)
    {
        if (!_deferredCatalogCommit.ContainsKey(cache))
        {
            return (MutationOpen.None, null);
        }
        if (_participants.ContainsKey(cache))
        {
            return (MutationOpen.Publication, "this Workspace's accepted changes of the file are not published: a closing commit would publish beside them");
        }
        return FlushDeferredCatalogCommit(cache);
    }

    /// <summary>
    /// Remove and transfer this coordinator's pending close-commit obligations for <paramref name="cache"/> into
    /// <paramref name="target"/> so a non-last Workspace handle can close without emitting a bogus commit
    /// (<c>r-q52/mh-twows-both-close-commit-accdb</c>, <c>r-q52/mh-twows-both-close-commit-mdb</c>).
    /// </summary>
    public void TransferCloseObligationsTo(PageCache cache, PooledCloseObligations target)
    {
        if (_allocatedGlobalMap.Remove(cache))
        {
            target.AllocatedGlobalMap = true;
        }
        if (_reservedExtent.Remove(cache))
        {
            target.ReservedExtent = true;
        }
        if (_reusableExtentSession.Remove(cache))
        {
            target.ReusableExtentSession = true;
        }
        AppendDistinctUnconsumed(_sessionReservedExtent, cache, target.SessionReservedExtent);
        AppendDistinctUnconsumed(_releaseAtClose, cache, target.ReleaseAtClose);
        if (_closeCommitRequired.Remove(cache))
        {
            target.CloseCommitRequired = true;
        }
        if (_foldedCloseCommitRequired.Remove(cache))
        {
            target.FoldedCloseCommitRequired = true;
        }
        if (_deferredCloseEdits.Remove(cache, out List<PageEdit>? closeEdits) && closeEdits.Count > 0)
        {
            target.DeferredCloseEdits.AddRange(closeEdits);
        }
        if (_ordinalPositionDeferredClose.Remove(cache))
        {
            target.OrdinalPositionDeferredClose = true;
        }
        if (_splitDeferredCloseEdits.Remove(cache))
        {
            target.SplitDeferredCloseEdits = true;
        }
        if (_pendingReservedGap.Remove(cache))
        {
            target.PendingReservedGap = true;
        }
        if (_pendingSql3010ReservedGap.Remove(cache))
        {
            target.PendingSql3010ReservedGap = true;
        }
        if (_pendingTxnDdlReservedGap.Remove(cache))
        {
            target.PendingTxnDdlReservedGap = true;
        }
        AppendDistinct(_pending3022SplitHoles, cache, target.Pending3022SplitHoles);
        foreach ((PageCache Cache, uint Page) key in _pendingDdlRollbackRowCountDeltas.Keys.Where(k => ReferenceEquals(k.Cache, cache)).ToArray())
        {
            int delta = _pendingDdlRollbackRowCountDeltas[key];
            _pendingDdlRollbackRowCountDeltas.Remove(key);
            if (delta != 0)
            {
                int combined = target.PendingDdlRollbackRowCountDeltas.GetValueOrDefault(key.Page) + delta;
                if (combined == 0)
                {
                    target.PendingDdlRollbackRowCountDeltas.Remove(key.Page);
                }
                else
                {
                    target.PendingDdlRollbackRowCountDeltas[key.Page] = combined;
                }
            }
        }
        foreach ((PageCache Cache, uint Page) key in _pendingDdlRollbackUniqueEntryCounts.Keys.Where(k => ReferenceEquals(k.Cache, cache)).ToArray())
        {
            List<int> counts = _pendingDdlRollbackUniqueEntryCounts[key];
            _pendingDdlRollbackUniqueEntryCounts.Remove(key);
            if (counts.Count > 0)
            {
                if (!target.PendingDdlRollbackUniqueEntryCounts.TryGetValue(key.Page, out List<int>? dest))
                {
                    target.PendingDdlRollbackUniqueEntryCounts[key.Page] = dest = [];
                }
                dest.AddRange(counts);
            }
        }
        if (_jet4MdbRollbackPending.Remove(cache))
        {
            target.Jet4MdbRollbackPending = true;
        }
        if (_rollbackExtentPending.Remove(cache))
        {
            target.RollbackExtentPending = true;
        }
        AppendDistinct(_pendingGroup2AllocatedPages, cache, target.PendingGroup2AllocatedPages);
        AppendDistinct(_pendingRolledBackPages, cache, target.PendingRolledBackPages);
        AppendDistinct(_pendingRetiredChainPages, cache, target.PendingRetiredChainPages);
        cache.UnregisterRollbackExtentOwner(Locker);
    }

    /// <summary>Adopt transferred close-commit obligations into this coordinator ahead of its final <see cref="PublishCloseCommit"/>.</summary>
    public void AdoptCloseObligations(PageCache cache, PooledCloseObligations source)
    {
        if (source.AllocatedGlobalMap)
        {
            _allocatedGlobalMap.Add(cache);
        }
        if (source.ReservedExtent)
        {
            _reservedExtent.Add(cache);
        }
        if (source.ReusableExtentSession)
        {
            _reusableExtentSession.Add(cache);
        }
        if (source.CloseCommitRequired)
        {
            _closeCommitRequired.Add(cache);
        }
        if (source.FoldedCloseCommitRequired)
        {
            _foldedCloseCommitRequired.Add(cache);
        }
        if (source.SplitDeferredCloseEdits)
        {
            _splitDeferredCloseEdits.Add(cache);
        }
        if (source.PendingReservedGap)
        {
            _pendingReservedGap.Add(cache);
        }
        if (source.PendingSql3010ReservedGap)
        {
            _pendingSql3010ReservedGap.Add(cache);
        }
        if (source.PendingTxnDdlReservedGap)
        {
            _pendingTxnDdlReservedGap.Add(cache);
        }
        RestoreDistinct(source.Pending3022SplitHoles, _pending3022SplitHoles, cache);
        foreach ((uint page, int delta) in source.PendingDdlRollbackRowCountDeltas)
        {
            if (delta == 0)
            {
                continue;
            }
            (PageCache, uint) key = (cache, page);
            int combined = _pendingDdlRollbackRowCountDeltas.GetValueOrDefault(key) + delta;
            if (combined == 0)
            {
                _pendingDdlRollbackRowCountDeltas.Remove(key);
            }
            else
            {
                _pendingDdlRollbackRowCountDeltas[key] = combined;
            }
        }
        foreach ((uint page, List<int> counts) in source.PendingDdlRollbackUniqueEntryCounts)
        {
            if (counts.Count == 0)
            {
                continue;
            }
            (PageCache, uint) key = (cache, page);
            if (!_pendingDdlRollbackUniqueEntryCounts.TryGetValue(key, out List<int>? dest))
            {
                _pendingDdlRollbackUniqueEntryCounts[key] = dest = [];
            }
            dest.AddRange(counts);
        }
        if (source.Jet4MdbRollbackPending)
        {
            _jet4MdbRollbackPending.Add(cache);
        }
        if (source.RollbackExtentPending)
        {
            _rollbackExtentPending.Add(cache);
            cache.RegisterRollbackExtentOwner(Locker);
        }
        RestoreDistinct(source.SessionReservedExtent, _sessionReservedExtent, cache);
        RestoreDistinct(source.ReleaseAtClose, _releaseAtClose, cache);
        RestoreDistinct(source.PendingGroup2AllocatedPages, _pendingGroup2AllocatedPages, cache);
        RestoreDistinct(source.PendingRolledBackPages, _pendingRolledBackPages, cache);
        RestoreDistinct(source.PendingRetiredChainPages, _pendingRetiredChainPages, cache);
        if (source.DeferredCloseEdits.Count > 0)
        {
            AppendDeferredCloseEdits(cache, source.DeferredCloseEdits, isOrdinalPosition: source.OrdinalPositionDeferredClose);
        }
        source.Clear();
    }

    private static void AppendDistinct(Dictionary<PageCache, List<uint>> map, PageCache cache, List<uint> target)
    {
        if (!map.Remove(cache, out List<uint>? items))
        {
            return;
        }
        var seen = new PageDedupSet(target);
        foreach (uint page in items)
        {
            if (seen.Add(page))
            {
                target.Add(page);
            }
        }
    }

    private static void AppendDistinctUnconsumed(Dictionary<PageCache, List<uint>> map, PageCache cache, List<uint> target)
    {
        if (!map.Remove(cache, out List<uint>? items))
        {
            return;
        }
        var seen = new PageDedupSet(target);
        foreach (uint page in items)
        {
            if (!SharedSessionExtent.IsConsumed(cache, page) && seen.Add(page))
            {
                target.Add(page);
            }
        }
    }

    private static void RestoreDistinct(List<uint> items, Dictionary<PageCache, List<uint>> map, PageCache cache)
    {
        if (items.Count == 0)
        {
            return;
        }
        if (!map.TryGetValue(cache, out List<uint>? dest))
        {
            map[cache] = dest = [];
        }
        var seen = new PageDedupSet(dest);
        foreach (uint page in items)
        {
            if (seen.Add(page))
            {
                dest.Add(page);
            }
        }
    }

    /// <summary>
    /// True when this Workspace holds a depth-1 overlay over <paramref name="cache"/> consisting solely of row
    /// modifications with no global-map/extent allocation, deferred close releases, catalog edits, or consumed
    /// AutoNumbers (<c>evidence/r-txn-1b/ws2-reader-after-other-rollback</c>).
    /// </summary>
    public bool IsDepth1OverlayModifyOnly(PageCache cache)
    {
        if (_frames.Count != 1)
        {
            return false;
        }
        ExplicitFrame level = _frames[0];
        if (level.HasConsumedAutoNumbers
            || level.StatementTableDefPages is { Count: > 0 }
            || level.RolledBackGlobalMapAllocations is { Count: > 0 }
            || level.RolledBackNonAutoCloseCommits is { Count: > 0 })
        {
            return false;
        }
        uint globalMapPage = FormatDescriptor.Jet4Family.Map.GlobalMapPage;
        foreach (AcceptedRowChange change in level.Changes)
        {
            if (change.Kind != RowChangeKind.Modify)
            {
                return false;
            }
            if (change.Physical is { } phys)
            {
                if (!ReferenceEquals(phys.File, cache)
                    || phys.AllocatedGlobalMapPages.Count > 0
                    || phys.ReleasedAtClose.Count > 0
                    || phys.HasReservedExtent
                    || phys.ReservedExtentPages.Count > 0
                    || phys.ConsumedReservedPages.Count > 0
                    || AllocatesGlobalMapPage(phys))
                {
                    return false;
                }
                foreach (PageEdit edit in phys.Edits)
                {
                    if (edit.Page == globalMapPage || edit.Role == PageRole.Catalog)
                    {
                        return false;
                    }
                }
            }
        }
        return true;
    }

    /// <summary>
    /// Require a closing counter commit (+1 on page 0) at <see cref="PublishCloseCommit"/> even when page 1 was not
    /// touched (<c>evidence/r-q47-bigint-expr-edges/reldel-noenforce-accdb</c>, <c>reldel-noenforce-mdb</c>).
    /// </summary>
    public void MarkCloseCommitRequired(PageCache cache) => _closeCommitRequired.Add(cache);

    /// <summary>
    /// Marks that <paramref name="cache"/> requires at least one closing page-0 commit (e.g. non-allocating shared-LVAL
    /// <c>ALTER TABLE ADD CONSTRAINT CHECK</c> in <c>evidence/r-oledb-odbc/create-accdb</c>, <c>create-mdb</c>,
    /// <c>create-v2-accdb</c>, <c>create-v2-mdb</c>), folded into the single Close commit if a later statement in the
    /// same session also allocates or frees pages (never triggering an extra second Close commit when <c>frees.Count &gt; 0</c>).
    /// </summary>
    public void MarkFoldedCloseCommitRequired(PageCache cache) => _foldedCloseCommitRequired.Add(cache);

    /// <summary>
    /// Buffer catalog count edits (e.g. rolled-back <c>MSysObjects</c>/<c>MSysACEs</c> increments from failed
    /// <c>Relations.Append</c> 3011/3201/3368: <c>evidence/r-q46-dao-ddl-multi/rel-errors-*</c>,
    /// <c>evidence/r-q47-bigint-expr-edges/rel-mismatch-3368-*</c>) to flush in the next catalog commit or at Close.
    /// </summary>
    public void AppendDeferredCloseEdits(PageCache cache, IReadOnlyList<PageEdit> edits, bool isOrdinalPosition = false)
    {
        if (edits.Count == 0)
        {
            return;
        }
        bool hadExisting = _deferredCloseEdits.TryGetValue(cache, out List<PageEdit>? list) && list.Count > 0;
        if (list is null)
        {
            list = [];
            _deferredCloseEdits[cache] = list;
        }
        list.AddRange(edits);
        if (isOrdinalPosition && (!hadExisting || _ordinalPositionDeferredClose.Contains(cache)))
        {
            _ordinalPositionDeferredClose.Add(cache);
        }
        else
        {
            _ordinalPositionDeferredClose.Remove(cache);
        }
    }

    /// <summary>Inspect buffered deferred close edits on <paramref name="cache"/> without removing them.</summary>
    public IReadOnlyList<PageEdit> PeekDeferredCloseEdits(PageCache cache) =>
        _deferredCloseEdits.TryGetValue(cache, out List<PageEdit>? list) ? [.. list] : [];

    /// <summary>Clear buffered deferred close edits on <paramref name="cache"/> once folded into a published commit.</summary>
    public void ClearDeferredCloseEdits(PageCache cache)
    {
        _deferredCloseEdits.Remove(cache);
        _ordinalPositionDeferredClose.Remove(cache);
    }

    /// <summary>True when all buffered deferred close edits on <paramref name="cache"/> came solely from <c>SetFieldOrdinalPosition</c>.</summary>
    public bool IsOrdinalPositionDeferredClose(PageCache cache) => _ordinalPositionDeferredClose.Contains(cache);

    /// <summary>
    /// True when <paramref name="cache"/> holds a buffered deferred close <see cref="WholePage"/> edit (for example
    /// from <c>SchemaWriter.RenameIndex</c> or <c>SchemaWriter.SetFieldOrdinalPosition</c>), which would overwrite
    /// subsequent TableDef counter or schema mutations if replayed later at Close (BUG-CRB-037).
    /// </summary>
    public bool HasPendingDeferredWholePageEdit(PageCache cache) =>
        _deferredCloseEdits.TryGetValue(cache, out List<PageEdit>? list)
        && list.Any(static e => e.Delta is WholePage);

    private static string PendingDeferredWholePageDetail(string operation) =>
        $"NotModelled.PendingDeferredTableDefCloseEdit: {operation} while deferred TableDef WholePage Close edits (RenameIndex/SetFieldOrdinalPosition) are pending is not recorded (BUG-CRB-037)";

    /// <summary>Rolled-back pages from an earlier failed <c>Relations.Append</c> awaiting page-1 free on the next op or Close.</summary>
    public IReadOnlyList<uint> PendingRolledBackPages(PageCache cache) =>
        _pendingRolledBackPages.TryGetValue(cache, out List<uint>? pages) ? [.. pages] : [];

    /// <summary>Record the current set of rolled-back pages awaiting page-1 free on the next op or Close.</summary>
    public void SetPendingRolledBackPages(PageCache cache, IReadOnlyList<uint> pages)
    {
        if (pages.Count == 0)
        {
            _pendingRolledBackPages.Remove(cache);
        }
        else
        {
            _pendingRolledBackPages[cache] = [.. pages];
        }
    }

    /// <summary>
    /// Mark the session's reserved page-1 extent as having a leading rolled-back gap produced by a SQL
    /// <c>CREATE TABLE</c> 3010 failure so a subsequent same-session plain SQL <c>CREATE TABLE</c> skips the freed
    /// rolled-back pages (zero-filling them) without widening <see cref="AllowNonContiguousReserved"/> to DML
    /// (<c>evidence/r-q91-ready-gate/ddl-same-session-surrogate-3010-then-tilde-accdb</c> <c>60519135b0.a1</c>
    /// <c>db2-p1-after-tilde</c>).
    /// </summary>
    public void MarkPendingSql3010ReservedGap(PageCache cache) => _pendingSql3010ReservedGap.Add(cache);

    /// <summary>Whether <paramref name="cache"/> has a leading rolled-back gap from a same-session SQL <c>CREATE TABLE</c> 3010 failure.</summary>
    public bool HasPendingSql3010ReservedGap(PageCache cache) => _pendingSql3010ReservedGap.Contains(cache);

    /// <summary>
    /// True when a depth-1 transactional DDL rollback on <paramref name="cache"/> left rolled-back pages in
    /// <see cref="PendingRolledBackPages"/> so a subsequent same-session depth-1 ACCDB ADO <c>CREATE TABLE</c>
    /// may skip those rolled-back gap pages without widening <see cref="AllowNonContiguousReserved"/> to DML
    /// or depth-0 SQL <c>CREATE TABLE</c> (<c>evidence/r-oledb-odbc/txn-ddl-rollback</c>,
    /// <c>evidence/r-q63-ready-gate/ado-batch-and-cursor-visibility-accdb</c>).
    /// </summary>
    public bool HasPendingTxnDdlReservedGap(PageCache cache) => _pendingTxnDdlReservedGap.Contains(cache);

    /// <summary>
    /// True when a depth-0 non-AutoNumber ACCDB Recordset AddNew 3022 unique-key refusal freed 2 rolled-back root-split
    /// pages back to Page 1 from the session reserved pool that have not yet been consumed by a subsequent refill
    /// (<c>evidence/r-q113-ready-gate/unique-3022-split-rollback-holes-and-rover-accdb</c>,
    /// <c>evidence/r-q112-ready-gate/len-series-sharp-s-owned-map-and-order-accdb</c>).
    /// </summary>
    public bool Has3022SplitRollbackGap(PageCache cache) =>
        _pending3022SplitHoles.TryGetValue(cache, out List<uint>? holes) && holes.Count > 0;

    /// <summary>
    /// Snapshot of the exact unconsumed Page 1 hole pages freed by depth-0 non-AutoNumber ACCDB Recordset AddNew 3022
    /// unique-key root-leaf split rollbacks on <paramref name="cache"/>, or null when none remain.
    /// </summary>
    public IReadOnlyList<uint>? Pending3022SplitHoles(PageCache cache) =>
        _pending3022SplitHoles.TryGetValue(cache, out List<uint>? holes) && holes.Count > 0
            ? [.. holes]
            : null;

    /// <summary>
    /// Advance the session reserved extent past <paramref name="freedPages"/> after a refused 3022 unique-key split
    /// rollback freed those pages directly back to Page 1, removing them from the reserved pool and Close-release list.
    /// </summary>
    public void Record3022SplitRollbackHoles(PageCache cache, IReadOnlyList<uint> freedPages)
    {
        if (freedPages.Count == 0)
        {
            return;
        }
        if (_sessionReservedExtent.TryGetValue(cache, out List<uint>? reservedPool))
        {
            for (int i = 0; i < freedPages.Count; i++)
            {
                reservedPool.Remove(freedPages[i]);
            }
            if (reservedPool.Count == 0)
            {
                _sessionReservedExtent.Remove(cache);
            }
        }
        SharedSessionExtent.Remove(cache, freedPages);
        RemoveReleasedAtClose(cache, freedPages);
        if (!_pending3022SplitHoles.TryGetValue(cache, out List<uint>? holes))
        {
            holes = [];
            _pending3022SplitHoles[cache] = holes;
        }
        for (int i = 0; i < freedPages.Count; i++)
        {
            if (!holes.Contains(freedPages[i]))
            {
                holes.Add(freedPages[i]);
            }
        }
    }

    /// <summary>Remove pages already freed mid-session from <paramref name="cache"/>'s Close-time release list.</summary>
    public void RemoveReleasedAtClose(PageCache cache, IReadOnlyList<uint> freedPages)
    {
        if (freedPages.Count == 0 || !_releaseAtClose.TryGetValue(cache, out List<uint>? list))
        {
            return;
        }
        for (int i = 0; i < freedPages.Count; i++)
        {
            list.Remove(freedPages[i]);
        }
        if (list.Count == 0)
        {
            _releaseAtClose.Remove(cache);
        }
    }

    /// <summary>
    /// Clear the active extent-reservation marker once every reserved page and rolled-back page of the prior
    /// interior block has been freed, allowing a fresh block reservation (<c>r-q78-dao-inproc-ready-gate/index-null-sorts-after-dup-uxd-pages</c>
    /// <c>a1f032bc49.a1</c> <c>UxD</c>).
    /// </summary>
    public void ClearExhaustedExtentReservation(PageCache cache)
    {
        if ((!_sessionReservedExtent.TryGetValue(cache, out List<uint>? pool) || pool.Count == 0)
            && (!_pendingRolledBackPages.TryGetValue(cache, out List<uint>? rb) || rb.Count == 0)
            && !SharedSessionExtent.HasActive(cache))
        {
            _reservedExtent.Remove(cache);
        }
    }

    /// <summary>
    /// Consume <paramref name="consumedPages"/> from the session's reserved page-1 extent without writing to disk,
    /// queueing them in <see cref="PendingRolledBackPages"/> and recording catalog UniqueEntryCount increments to
    /// carry into the next depth-0 catalog edit (r-q58-ready-gate/ddl-create-table-in-txn-after-globalmap-accdb).
    /// </summary>
    public void RecordReservedPageRollback(
        PageCache cache,
        IReadOnlyList<uint> consumedPages,
        IReadOnlyList<(uint Page, int[] PhysicalIndexes)> catalogUniqueIncrements)
    {
        if (consumedPages.Count > 0)
        {
            if (_sessionReservedExtent.TryGetValue(cache, out List<uint>? reservedPool))
            {
                for (int i = 0; i < consumedPages.Count; i++)
                {
                    reservedPool.Remove(consumedPages[i]);
                }
                if (reservedPool.Count == 0)
                {
                    _sessionReservedExtent.Remove(cache);
                }
            }
            SharedSessionExtent.Remove(cache, consumedPages);
            RemoveReleasedAtClose(cache, consumedPages);
            _pendingReservedGap.Add(cache);
            if (!_pendingRolledBackPages.TryGetValue(cache, out List<uint>? rbList))
            {
                _pendingRolledBackPages[cache] = rbList = [];
            }
            for (int i = 0; i < consumedPages.Count; i++)
            {
                if (!rbList.Contains(consumedPages[i]))
                {
                    rbList.Add(consumedPages[i]);
                }
            }
        }
        for (int i = 0; i < catalogUniqueIncrements.Count; i++)
        {
            (uint page, int[] indexes) = catalogUniqueIncrements[i];
            if (indexes.Length == 0)
            {
                continue;
            }
            (PageCache, uint) key = (cache, page);
            if (!_pendingDdlRollbackUniqueEntryCounts.TryGetValue(key, out List<int>? list))
            {
                _pendingDdlRollbackUniqueEntryCounts[key] = list = [];
            }
            list.AddRange(indexes);
        }
    }

    /// <summary>
    /// Previously retired chained <c>MSysObjects.LvProp</c> pages waiting for one-commit-deferred page-1 freeing
    /// on the next chained edit or at <c>Database.Close</c>
    /// (<c>evidence/r-q56-dao-ddl-props/prop-db-chained-lvprop-accdb</c>).
    /// </summary>
    public IReadOnlyList<uint> PendingRetiredChainPages(PageCache cache) =>
        _pendingRetiredChainPages.TryGetValue(cache, out List<uint>? pages) ? [.. pages] : [];

    /// <summary>
    /// Report which kinds of deferred catalog commit are currently queued across all caches on this Workspace
    /// (for deterministic Workspace-scoped guards such as <c>BeginTrans</c>).
    /// </summary>
    public bool TryGetPendingDeferredKinds(out bool hasQueryDef, out bool hasTableDefAppend)
    {
        hasQueryDef = false;
        hasTableDefAppend = false;
        foreach (DeferredCatalogCommit pending in _deferredCatalogCommit.Values)
        {
            if (pending.Kind is DeferredCatalogCommitKind.TableDefAppend or DeferredCatalogCommitKind.DraftTableDefIndexes)
            {
                hasTableDefAppend = true;
            }
            else
            {
                hasQueryDef = true;
            }
        }
        return hasQueryDef || hasTableDefAppend;
    }

    /// <summary>
    /// Whether any live <see cref="EditFrame"/> registered with this Workspace holds deferred Delete TableDef row
    /// counts on <paramref name="cache"/> awaiting <c>Recordset.Close</c> (<c>evidence/r-q17-growth/retire-rs-delete-au1</c>).
    /// </summary>
    public bool HasDeferredDeleteCounts(PageCache cache)
    {
        for (int i = 0; i < _edits.Count; i++)
        {
            if (_edits[i].HasDeferredCounts && ReferenceEquals(_edits[i].DeferredCountsFile, cache))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Whether <paramref name="cache"/> is opened or created in an exclusive session (no lock file, steps 0x0E00).</summary>
    public bool IsExclusiveSession(PageCache cache) => IsExclusive(cache);

    /// <summary>Queue a deferred catalog commit to flush or fold at the next matching mutation or Database.Close.</summary>
    public void SetDeferredCatalogCommit(PageCache cache, DeferredCatalogCommit commit) =>
        _deferredCatalogCommit[cache] = commit;

    /// <summary>Inspect a queued deferred catalog commit for <paramref name="cache"/> without removing it.</summary>
    public bool TryPeekDeferredCatalogCommit(PageCache cache, out DeferredCatalogCommit? commit) =>
        _deferredCatalogCommit.TryGetValue(cache, out commit);

    /// <summary>Clear the queued deferred catalog commit for <paramref name="cache"/> after folding it into a later commit.</summary>
    public void ClearDeferredCatalogCommit(PageCache cache) =>
        _deferredCatalogCommit.Remove(cache);

    /// <summary>
    /// Flush a queued deferred catalog commit on <paramref name="cache"/> as its own immediate commit (+1 on page 0)
    /// and remove it once published (<c>evidence/r-q41-create-session-counter/ddl-tabledefs-append-accdb</c>,
    /// <c>ddl-tabledefs-append-mdb</c>; <c>evidence/r-q39-querydef-bytes</c>).
    /// </summary>
    public (MutationOpen Open, string? Detail) FlushDeferredCatalogCommit(PageCache cache)
    {
        if (_participants.ContainsKey(cache))
        {
            return (MutationOpen.Publication, "this Workspace's accepted changes of the file are not published: a deferred catalog commit would publish beside them");
        }
        if (!_deferredCatalogCommit.TryGetValue(cache, out DeferredCatalogCommit? deferred))
        {
            return (MutationOpen.None, null);
        }
        if (deferred.ConsumedReservedPages is { Count: > 0 } preConsumed
            && ValidateConsumedReservedPages(cache, preConsumed) is { } reserveError)
        {
            return (MutationOpen.Publication, reserveError);
        }
        (MutationOpen defOpen, string? defDetail) = PublishNonTransactional(
            cache,
            deferred.Edits,
            deferred.Footprint,
            CommitMode.Immediate,
            MutationErrorSource.Workspace,
            out MutationError? defError,
            allowDuringRollbackExtent: true,
            allowPendingDeferredCatalogCommit: true);
        if (defOpen != MutationOpen.None || defError is not null)
        {
            return defError is { } defRefused
                ? (MutationOpen.Publication, $"the deferred catalog commit: {defRefused.Describe()}")
                : (defOpen, defDetail);
        }
        _deferredCatalogCommit.Remove(cache);
        if (deferred.ConsumedReservedPages is { Count: > 0 } consumed)
        {
            if (_sessionReservedExtent.TryGetValue(cache, out List<uint>? reservedPool))
            {
                for (int i = 0; i < consumed.Count; i++)
                {
                    reservedPool.Remove(consumed[i]);
                }
                if (reservedPool.Count == 0)
                {
                    _sessionReservedExtent.Remove(cache);
                }
            }
            SharedSessionExtent.Consume(cache, consumed);
            RemoveReleasedAtClose(cache, consumed);
            uint maxPage = consumed[0];
            for (int i = 1; i < consumed.Count; i++)
            {
                if (consumed[i] > maxPage)
                {
                    maxPage = consumed[i];
                }
            }
            cache.NoteExtent((ulong)maxPage + 1UL);
        }
        return (MutationOpen.None, null);
    }

    private static string PendingDeferredCommitDetail(DeferredCatalogCommit pending, string operation) =>
        pending.Kind switch
        {
            DeferredCatalogCommitKind.TableDefAppend => $"{operation} while a DAO TableDefs.Append deferred TableDef write{(pending.PendingTableDefPage is { } p ? $" (page {p})" : "")} is pending is not recorded (qualified.md R-FMT-2, R-CRASH-1 r-q41)",
            DeferredCatalogCommitKind.DraftTableDefIndexes => $"{operation} while a DAO TableDefs.Append deferred draft-index commit{(pending.PendingTableDefPage is { } dp ? $" (table page {dp})" : "")} is pending is not recorded (evidence/r-q77-lab-ready-gate/querydef-action-params-tabledefs-append-and-ansi92-ddl)",
            DeferredCatalogCommitKind.DaoDropColumn => $"{operation} while a DAO TableDef.Fields.Delete deferred write is pending is not recorded (BUG-REV-024)",
            _ => $"{operation} while a QueryDef deferred catalog commit is pending is not recorded (qualified.md R-CAT-1 CAT-Q r-q39)",
        };

    /// <summary>
    /// Unused pages of this session's active 32-page page-1 reservation on <paramref name="cache"/> available for
    /// contiguous catalog LVAL spills, CREATE TABLE, or INSERT page allocations without re-editing page 1
    /// (evidence/r-q37-valrule-put/long-rule-spill-lval-*, evidence/r-q42-field-rule-and/rule-*, multirow-*).
    /// Excludes pages already consumed by unpublished changes of the current statement.
    /// </summary>
    private bool CanUseSharedRollbackExtent(PageCache cache) =>
        SharedRollbackExtent.IsActiveShared(cache)
        && (!Jet4MdbHeader(cache) || !cache.HasOtherRollbackExtentOwner(Locker));

    /// <summary>
    /// Whether <paramref name="cache"/> currently exposes an active file-level shared rollback extent
    /// (excluding a session's own reserved extent or <see cref="_pendingReservedGap"/>).
    /// </summary>
    public bool HasActiveSharedRollbackExtent(PageCache cache) =>
        !_sessionReservedExtent.ContainsKey(cache) && CanUseSharedRollbackExtent(cache);

    /// <summary>
    /// Whether <paramref name="cache"/> has an active file-level shared pending rollback extent whose unused pages may
    /// be consumed non-contiguously past the freed rolled-back page bit(s)
    /// (<c>cxb6</c>: <c>evidence/r-q45-querydef-stream-rollback/rb-pending-extent-ddl-accdb</c>,
    /// <c>evidence/r-q76-lab-ready-gate/calc-decimal00-avg-currency-and-joined-delete</c>).
    /// </summary>
    public bool AllowNonContiguousReserved(PageCache cache) =>
        (!_sessionReservedExtent.ContainsKey(cache) && CanUseSharedRollbackExtent(cache))
        || _pendingReservedGap.Contains(cache);

    public IReadOnlyList<uint> SessionReservedPages(PageCache cache, bool includeSharedRollbackExtent = false)
    {
        if (!SharedSessionExtent.HasActive(cache)
            && !(_sessionReservedExtent.TryGetValue(cache, out List<uint>? sessionPages) && sessionPages.Count > 0)
            && !(includeSharedRollbackExtent && CanUseSharedRollbackExtent(cache))
            && !_unpublishedExtentChanges.ContainsKey(cache)
            && _activeBatchExtentChanges is null)
        {
            return [];
        }
        return EffectiveSessionReservedPages(cache, includeSharedRollbackExtent, includeActiveBatch: true);
    }

    private List<uint> EffectiveSessionReservedPages(
        PageCache cache,
        bool includeSharedRollbackExtent,
        bool includeActiveBatch)
    {
        List<uint> pool = [];
        List<PhysicalChange>? batchChanges = null;
        if (includeActiveBatch && _activeBatchExtentChanges is { } collector)
        {
            batchChanges = [];
            collector(cache, batchChanges);
        }

        int batchReplayStart = 0;
        bool resetInBatch = false;
        if (batchChanges is { Count: > 0 })
        {
            for (int i = batchChanges.Count - 1; i >= 0; i--)
            {
                if (batchChanges[i].ReservedExtentPages.Count > 0)
                {
                    pool.AddRange(batchChanges[i].ReservedExtentPages);
                    batchReplayStart = i + 1;
                    resetInBatch = true;
                    break;
                }
            }
        }

        if (!resetInBatch)
        {
            int replayStart = 0;
            bool hasUnpublished = _unpublishedExtentChanges.TryGetValue(cache, out List<PhysicalChange>? extChanges) && extChanges.Count > 0;
            if (hasUnpublished)
            {
                for (int i = extChanges!.Count - 1; i >= 0; i--)
                {
                    if (extChanges[i].ReservedExtentPages.Count > 0)
                    {
                        pool.AddRange(extChanges[i].ReservedExtentPages);
                        replayStart = i + 1;
                        break;
                    }
                }
            }
            if (replayStart == 0)
            {
                if (SharedSessionExtent.HasActive(cache))
                {
                    pool.AddRange(SharedSessionExtent.SnapshotRemaining(cache));
                }
                else if (_sessionReservedExtent.TryGetValue(cache, out List<uint>? sessionPages) && sessionPages.Count > 0)
                {
                    pool.AddRange(sessionPages);
                }
                else if (includeSharedRollbackExtent && CanUseSharedRollbackExtent(cache))
                {
                    pool.AddRange(SharedRollbackExtent.SnapshotRemaining(cache));
                }
            }

            if (hasUnpublished)
            {
                for (int i = replayStart; i < extChanges!.Count; i++)
                {
                    IReadOnlyList<uint> consumed = extChanges[i].ConsumedReservedPages;
                    if (consumed.Count > 0 && pool.Count > 0)
                    {
                        for (int ci = 0; ci < consumed.Count; ci++)
                        {
                            pool.Remove(consumed[ci]);
                        }
                    }
                }
            }
        }

        if (batchChanges is { Count: > 0 })
        {
            for (int i = batchReplayStart; i < batchChanges.Count; i++)
            {
                IReadOnlyList<uint> consumed = batchChanges[i].ConsumedReservedPages;
                if (consumed.Count > 0 && pool.Count > 0)
                {
                    for (int ci = 0; ci < consumed.Count; ci++)
                    {
                        pool.Remove(consumed[ci]);
                    }
                }
            }
        }

        return pool;
    }

    private string? ValidateConsumedReservedPages(PageCache file, IReadOnlyList<uint> consumed, bool includeActiveBatch = false)
    {
        List<uint> available = EffectiveSessionReservedPages(file, includeSharedRollbackExtent: true, includeActiveBatch);
        if (consumed.Count > available.Count)
        {
            return "consuming pages from a session page-1 extent reservation that is not active or has fewer pages remaining is not recorded (r-q37-valrule-put, r-q42-field-rule-and)";
        }
        for (int ci = 0; ci < consumed.Count; ci++)
        {
            if (available[ci] != consumed[ci])
            {
                return $"consumed reserved page {consumed[ci]} does not match the session's next reserved page {available[ci]} (r-q37-valrule-put, r-q42-field-rule-and)";
            }
        }
        return null;
    }

    /// <summary>
    /// Whether this Workspace has already published or accepted (unpublished) any global-map allocation, free, deferred
    /// page-1 release, or page-1 extent reservation on <paramref name="cache"/> in the current session.
    /// </summary>
    public bool HasGlobalMapActivity(PageCache cache) =>
        _allocatedGlobalMap.Contains(cache)
        || _releaseAtClose.ContainsKey(cache)
        || _reservedExtent.Contains(cache)
        || _sessionReservedExtent.ContainsKey(cache)
        || _rollbackExtentPending.Contains(cache)
        || (_unpublishedGlobalMapActivity.TryGetValue(cache, out int count) && count > 0);

    /// <summary>
    /// Whether this Workspace has already allocated a page on page 1 or holds an active page-1 extent reservation on
    /// <paramref name="cache"/>. Unlike <see cref="HasGlobalMapActivity"/>, a deferred-only Close release
    /// (<c>DeleteQueryDef</c>, <c>DROP TABLE</c>) that never edited page 1 does not block a later <c>CreateQueryDef</c>
    /// in the same session from taking its 32-page page-1 extent reservation
    /// (<c>evidence/r-q39-querydef-bytes/delete-then-create-accdb</c>).
    /// </summary>
    public bool HasGlobalMapAllocationOrReservation(PageCache cache) =>
        _allocatedGlobalMap.Contains(cache)
        || HasActiveExtentReservation(cache)
        || (_unpublishedGlobalMapActivity.TryGetValue(cache, out int count) && count > 0);

    /// <summary>Clear the unreturned global-map flag after an immediate rollback freed every page it allocated.</summary>
    public void ClearAllocatedGlobalMapForImmediateDrop(PageCache cache) => _allocatedGlobalMap.Remove(cache);

    /// <summary>Whether this Workspace currently holds unpublished global-map activity on <paramref name="cache"/> within the active statement or transaction.</summary>
    public bool HasUnpublishedGlobalMapActivity(PageCache cache) =>
        _unpublishedGlobalMapActivity.TryGetValue(cache, out int count) && count > 0;

    /// <summary>Whether this session has taken a reusable 32-page page-1 extent on <paramref name="cache"/> (even if its current block is exhausted).</summary>
    public bool HasReusableExtentSession(PageCache cache)
    {
        if (_reusableExtentSession.Contains(cache)
            || (_unpublishedReusableExtent.TryGetValue(cache, out int count) && count > 0))
        {
            return true;
        }
        if (_activeBatchExtentChanges is { } collector)
        {
            List<PhysicalChange> batchChanges = [];
            collector(cache, batchChanges);
            for (int i = 0; i < batchChanges.Count; i++)
            {
                if (batchChanges[i].ReservedExtentPages.Count > 0 || batchChanges[i].AllocatedNextExtent)
                {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>Whether the active depth-1 BeginTrans level already freed <see cref="PendingRetiredChainPages"/> in its overlay for <paramref name="cache"/>.</summary>
    public bool HasPropertyTxnFreedRetiredChain(PageCache cache) =>
        _frames.Count == 1
        && _frames[0].PropertyTxnRollbacks is { } plans
        && plans.TryGetValue(cache, out ExplicitFrame.PropertyTxnRollbackPlan? plan)
        && plan.FreedPendingRetiredChain;

    /// <summary>Pages already freed inside the active depth-1 BeginTrans property transaction on <paramref name="cache"/> (r-q72-q2: skipped by subsequent allocations in the same txn).</summary>
    public IReadOnlyCollection<uint>? PropertyTxnFreedPages(PageCache cache) =>
        _frames.Count == 1
        && _frames[0].PropertyTxnRollbacks is { } plans
        && plans.TryGetValue(cache, out ExplicitFrame.PropertyTxnRollbackPlan? plan)
        && plan.FreedInTxnPages.Count > 0
            ? plan.FreedInTxnPages
            : null;

    /// <summary>32-page reservation block end anchored at the first allocated page of the active depth-1 BeginTrans property txn on <paramref name="cache"/> (r-q72-q2: 61 -> 88, capping 4042 at 87).</summary>
    public uint? PropertyTxnAnchorBlockEnd(PageCache cache) =>
        _frames.Count == 1
        && _frames[0].PropertyTxnRollbacks is { } plans
        && plans.TryGetValue(cache, out ExplicitFrame.PropertyTxnRollbackPlan? plan)
        && plan.AnchorPage is { } anchor
            ? ((anchor / 8) * 8) + 32
            : null;

    private bool HasActiveExtentReservation(PageCache cache, bool includeActiveBatch = false)
    {
        if ((_reservedExtent.Contains(cache) && !_reusableExtentSession.Contains(cache))
            || _rollbackExtentPending.Contains(cache))
        {
            return true;
        }
        if ((SharedSessionExtent.HasActive(cache)
                || (_sessionReservedExtent.TryGetValue(cache, out List<uint>? sessionPool) && sessionPool.Count > 0)
                || _unpublishedExtentChanges.ContainsKey(cache)
                || (includeActiveBatch && _activeBatchExtentChanges is not null))
            && EffectiveSessionReservedPages(cache, includeSharedRollbackExtent: false, includeActiveBatch).Count > 0)
        {
            return true;
        }
        if (_unpublishedReservedExtent.TryGetValue(cache, out int count) && count > 0 && !HasReusableExtentSession(cache))
        {
            return true;
        }
        return false;
    }

    private bool ExhaustsSessionReservedExtent(PageCache cache, IReadOnlyList<uint> consumed, bool includeActiveBatch = false)
    {
        List<uint> pool = EffectiveSessionReservedPages(cache, includeSharedRollbackExtent: true, includeActiveBatch);
        return pool.Count > 0
            && consumed.Count == pool.Count
            && ValidateConsumedReservedPages(cache, consumed, includeActiveBatch) is null;
    }

    private static bool TouchesGlobalMapPage(IReadOnlyList<PageEdit> edits)
    {
        uint globalMapPage = FormatDescriptor.Jet4Family.Map.GlobalMapPage;
        for (int i = 0; i < edits.Count; i++)
        {
            if (edits[i].Page == globalMapPage)
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasGlobalMapActivity(PhysicalChange physical)
    {
        if (physical.HasReservedExtent
            || physical.ReservedExtentPages.Count > 0
            || physical.ConsumedReservedPages.Count > 0
            || physical.ReleasedAtClose.Count > 0
            || physical.AllocatedGlobalMapPages.Count > physical.ConsumedReservedPages.Count)
        {
            return true;
        }
        return TouchesGlobalMapPage(physical.Edits);
    }

    private static bool AllocatesGlobalMapPage(PhysicalChange physical)
    {
        if (physical.AllocatedGlobalMapPages.Count > physical.ConsumedReservedPages.Count)
        {
            return true;
        }
        uint globalMapPage = FormatDescriptor.Jet4Family.Map.GlobalMapPage;
        IReadOnlyList<PageEdit> edits = physical.Edits;
        for (int i = 0; i < edits.Count; i++)
        {
            PageEdit e = edits[i];
            if (e.Page == globalMapPage && (e.Delta is BitDelta { Clear: not 0 } or BulkBitDelta { ClearMasks: not null } or DataPageReplaceRowDelta or WholePage))
            {
                return true;
            }
        }
        return false;
    }

    public LockerId Locker { get; } = locker;

    /// <summary>The effective dbLockRetry × dbLockDelay of the engine (the adapter sets it from SetOption; TXN-LOCAL).</summary>
    public LockWaitPolicy WaitPolicy { get; set; } = LockWaitPolicy.Default;

    /// <summary>When true (DAO Workspaces per r-q54/field-meta-and-lockwait-*), lock conflicts fail immediately without retry waits.</summary>
    public bool ImmediateConflict { get; set; }

    /// <summary>Invoked when a lock request outside an explicit transaction hits a <see cref="LockLifetime.Transaction"/> holder conflict (r-q52/mh-twows-3188-step-*).</summary>
    public Func<LockerId, PageCache, bool>? OnTransactionLockConflict { get; set; }

    /// <summary>The time and scheduling seam of this locker's conflict waits.</summary>
    public ILockScheduler Scheduler { get; set; } = ThreadLockScheduler.System;

    /// <summary>Monotonic clock for ACCDB page-0 commit-counter lazy-burst decisions; injectable by tests.</summary>
    public Func<TimeSpan> Clock { get; set; } = static () => Stopwatch.GetElapsedTime(0);

    /// <summary>Where publications write; without one, accepted changes wait unpublished (an outer commit names it).</summary>
    public IPublicationTarget? Publisher { get; set; }

    /// <summary>
    /// When <paramref name="error"/> is <see cref="Edit.MutationError.DatabaseSizeLimit"/> (<c>DAO 3049</c>) on a
    /// <see cref="LargeFileState.LargeCapable"/> ACCDB bound to <paramref name="cache"/>, executes the monotonic
    /// six-state Phase 1 Page 0 seal (<c>A-04 §4.3</c>, <c>PRD-v1.2-04</c>).
    /// Returns <see langword="true"/> when sealing succeeded so the caller retries the triggering mutation once against
    /// the freshly sealed <see cref="LargeFileState.LargeActive"/> base; returns <see langword="false"/> when the file
    /// is not eligible (<paramref name="sealError"/> is <see langword="null"/> and <paramref name="sealOpen"/> is
    /// <see cref="MutationOpen.None"/>, preserve original <c>3049</c>), when exclusive admission is denied
    /// (<paramref name="sealError"/> carries <c>DAO 3704</c>), or when a post-seal / I/O failure occurred
    /// (<paramref name="sealOpen"/> is <see cref="MutationOpen.Publication"/> with <paramref name="sealDetail"/>).
    /// </summary>
    public bool TryAutoSealOnSizeLimit(
        PageCache? cache,
        MutationError error,
        out MutationError? sealError,
        out MutationOpen sealOpen,
        out string? sealDetail)
    {
        sealError = null;
        sealOpen = MutationOpen.None;
        sealDetail = null;
        if (cache is null
            || error.Number != MutationError.DatabaseSizeLimit
            || Publisher is not { } publisher)
        {
            return false;
        }
        LargeFileSealOutcome? outcome = publisher.TryAutoSealLargeFileMode(cache);
        if (outcome is null || outcome.Kind == LargeFileSealOutcomeKind.NotEligible)
        {
            return false;
        }
        if (outcome.Succeeded)
        {
            return true;
        }
        sealDetail = outcome.Detail;
        if (outcome.Kind == LargeFileSealOutcomeKind.ExclusiveDenied)
        {
            sealError = new MutationError(MutationError.ExclusiveAccessRequired, error.Source);
            return false;
        }
        if (!outcome.RequiresQuarantine && outcome.Error is { } concreteErr)
        {
            sealError = concreteErr with { Source = error.Source };
            return false;
        }
        sealOpen = MutationOpen.Publication;
        sealDetail ??= $"Large-File Mode Phase 1 Page 0 seal failed ({outcome.Kind}).";
        return false;
    }

    /// <summary>
    /// Shared one-shot auto-seal retry wrapper for <see cref="EditFrame"/> mutations (<c>Update</c> / <c>Delete</c>):
    /// if <paramref name="outcome"/> fails strictly with <see cref="MutationError.DatabaseSizeLimit"/> (<c>3049</c>),
    /// attempts <see cref="TryAutoSealOnSizeLimit"/> and retries <paramref name="retry"/> at most once.
    /// </summary>
    public UpdateOutcome RetryUpdateWithAutoSeal(PageCache? cache, UpdateOutcome outcome, Func<UpdateOutcome> retry)
    {
        if (outcome.Succeeded
            || outcome.Error is not { Number: MutationError.DatabaseSizeLimit } sizeLimitErr)
        {
            return outcome;
        }
        if (TryAutoSealOnSizeLimit(cache, sizeLimitErr, out MutationError? sealErr, out MutationOpen sealOpen, out string? sealDetail))
        {
            return retry();
        }
        if (sealErr is { } denied)
        {
            return new UpdateOutcome(denied);
        }
        if (sealOpen != MutationOpen.None)
        {
            return new UpdateOutcome(null, sealOpen, sealDetail);
        }
        return outcome;
    }

    /// <summary>Publications this Workspace completed (W-05/same-width-mutation cost and replay reports, T-TXN-54).</summary>
    public IReadOnlyList<PublicationReceipt> Publications => _publications;

    private readonly List<PublicationReceipt> _publications = [];

    // Files whose publication stopped after a native effect: the attempt owns the overlay as resolution owner
    // (W-05/resolution-live-rollback), so this Workspace neither edits nor disposes it.
    private readonly HashSet<PageCache> _unresolved = [];
    private readonly Dictionary<PageCache, PublicationAttempt> _unresolvedAttempts = [];
    private readonly Dictionary<PageCache, long> _participantOrder = [];
    private static long s_nextWorkspaceIncarnation;
    private long _nextParticipantOrder;
    private long _ownerGeneration;
    private ulong _nextResolutionSerial;
    private readonly Lock _resolutionLatch = new();
    private readonly ManualResetEventSlim _resolutionIdle = new(true);
    private ResolutionAttempt? _activeResolutionAttempt;
    private ResolutionAttempt? _retainedUnresolvedAttempt;
    private int _activeCallerThreadId;
    private bool _ordinaryAdmissionClosed;
    private bool _closeAttemptClaimed;
    private bool _reentrantCloseDeferred;
    private ProgramPolicy? _deferredCloseRollbackPolicy;
    private readonly ManualResetEventSlim _closeDone = new(true);
    private readonly List<PageCache> _activeCachesSnapshot = [];
    private readonly DeferredReleaseQueue _pendingDeferredReleases = new();

    /// <summary>Unique incarnation of this Workspace coordinator (II-08 §19, T-TXN-35).</summary>
    public ulong WorkspaceIncarnation { get; } = (ulong)Interlocked.Increment(ref s_nextWorkspaceIncarnation);

    public ResolutionReceipt? LastResolutionReceipt { get; private set; }

    public ResolutionReceipt? LastRollbackReceipt { get; private set; }

    public ResolutionAttempt? ActiveResolutionAttempt
    {
        get
        {
            lock (_resolutionLatch)
            {
                return _activeResolutionAttempt ?? _retainedUnresolvedAttempt;
            }
        }
    }

    public IReadOnlyDictionary<PageCache, PublicationAttempt> UnresolvedAttempts => _unresolvedAttempts;

    public bool IsOrdinaryAdmissionClosed
    {
        get
        {
            lock (_resolutionLatch)
            {
                return _ordinaryAdmissionClosed;
            }
        }
    }

    /// <summary>Optional test/host callback invoked while binding policies inside <see cref="ResolutionAttempt"/> (T-TXN-35).</summary>
    public Action<ResolutionAttempt>? OnPolicyBinding { get; set; }

    /// <summary>Optional test/host callback invoked before preparing participants (T-TXN-35).</summary>
    public Action<ResolutionAttempt>? OnBeforePreparation { get; set; }

    /// <summary>Optional test/host callback invoked after preparing participants and before native writes (T-TXN-35).</summary>
    public Action<ResolutionAttempt>? OnAfterPreparation { get; set; }

    /// <summary>Optional test/host callback invoked when preparing the public return after logical/native nodes (T-TXN-37).</summary>
    public Action<ResolutionAttempt>? OnReturnPreparing { get; set; }

    /// <summary>Optional test/host callback invoked at adapter handoff after return preparation (T-TXN-37).</summary>
    public Action<ResolutionAttempt>? OnAdapterHandingOff { get; set; }

    /// <summary>Advance owner/frame generation (for tests exercising stale generation checks after callbacks/waits, T-TXN-35).</summary>
    internal void BumpOwnerGeneration() => Interlocked.Increment(ref _ownerGeneration);

    /// <summary>Queue an obsolete interface/VARIANT release to drain after success holds/gate/latches release (T-TXN-36, T-LOCK-65).</summary>
    public void QueueDeferredRelease(Action release)
    {
        ArgumentNullException.ThrowIfNull(release);
        lock (_resolutionLatch)
        {
            if (_activeResolutionAttempt is { } active)
            {
                active.DeferredReleases.Enqueue(release);
            }
            else
            {
                _pendingDeferredReleases.Enqueue(release);
            }
        }
    }

    /// <summary>Record externally observed return acknowledgement on <paramref name="receipt"/> without erasing prior survival (T-TXN-37).</summary>
    public ResolutionReceipt RecordCallerObservedReturn(ResolutionReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        ResolutionReceipt updated = receipt with { Return = receipt.Return.WithCallerObserved() };
        if (ReferenceEquals(LastResolutionReceipt, receipt))
        {
            LastResolutionReceipt = updated;
        }
        if (ReferenceEquals(LastRollbackReceipt, receipt))
        {
            LastRollbackReceipt = updated;
        }
        return updated;
    }

    /// <summary>
    /// End any active lazy-burst window for <paramref name="cache"/> (evidence/r-q10-commit-counter-edits: opening a
    /// Snapshot recordset ends the current burst so the next lazy write increments page 0 offset 3586).
    /// </summary>
    public void EndLazyBurst(PageCache cache)
    {
        _lazyBursts.Remove(cache);
        _lastLazyBurstWasInsert.Remove(cache);
    }

    /// <summary>This Workspace's private overlay of <paramref name="cache"/>, if it has changed the file.</summary>
    public PrivateOverlay? OverlayOf(PageCache cache)
    {
        if (_operation is { DeferredSingle: not null })
        {
            PromoteDeferredSingle(_operation);
        }
        return _participants.TryGetValue(cache, out FileParticipant? p) ? p.Overlay : null;
    }

    internal ulong OverlayExtentOf(PageCache cache, ulong baseExtent)
    {
        if (_operation is { DeferredSingle: not null })
        {
            PromoteDeferredSingle(_operation);
        }
        ulong extent = Math.Max(baseExtent, cache.KnownExtentPages);
        if (_participants.TryGetValue(cache, out FileParticipant? p))
        {
            ulong overlayExtent = p.MaxOverlayExtent();
            if (overlayExtent > extent)
            {
                extent = overlayExtent;
            }
        }
        return extent;
    }

    /// <summary>True when this Workspace has already published global-map activity on <paramref name="cache"/> prior to the current explicit transaction.</summary>
    public bool HasPublishedGlobalMapActivity(PageCache cache) =>
        _allocatedGlobalMap.Contains(cache)
        || _releaseAtClose.ContainsKey(cache)
        || _reservedExtent.Contains(cache)
        || _sessionReservedExtent.ContainsKey(cache)
        || _rollbackExtentPending.Contains(cache);

    /// <summary>True when an active explicit transaction has unpublished schema changes on <paramref name="cache"/> (4nfc).</summary>
    public bool HasSchemaChanges(PageCache cache)
    {
        if (_frames.Count == 0 || !_participants.ContainsKey(cache))
        {
            return false;
        }
        for (int i = 0; i < _frames.Count; i++)
        {
            if (_frames[i].HasSchemaChangesFor(cache))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Record a table created inside the active explicit transaction so a same-transaction DROP TABLE is recognized (4nfc).</summary>
    public void RecordTxnCreatedTable(PageCache cache, string tableName, bool isDao = false)
    {
        if (_frames.Count > 0)
        {
            _frames[^1].RecordTxnCreatedTable(cache, tableName, isDao);
        }
    }

    /// <summary>Record that a persisted (pre-existing) table was dropped inside the active explicit transaction level.</summary>
    public void RecordTxnDroppedPersistedTable(PageCache cache)
    {
        if (_frames.Count > 0)
        {
            _frames[^1].MarkTxnDroppedPersistedTable(cache);
        }
    }

    /// <summary>True when <paramref name="tableName"/> was created inside an active explicit transaction on <paramref name="cache"/>.</summary>
    public bool IsTxnCreatedTable(PageCache cache, string tableName)
    {
        for (int i = _frames.Count - 1; i >= 0; i--)
        {
            if (_frames[i].IsTxnCreatedTable(cache, tableName))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Forget a table dropped inside the active explicit transaction.</summary>
    public void RemoveTxnCreatedTable(PageCache cache, string tableName)
    {
        for (int i = _frames.Count - 1; i >= 0; i--)
        {
            _frames[i].RemoveTxnCreatedTable(cache, tableName);
        }
    }

    /// <summary>The lifetime an accepted change holds its pages with: the transaction inside a level, else until published.</summary>
    public LockLifetime ChangeLifetime => _frames.Count > 0 ? LockLifetime.Transaction : LockLifetime.UntilPublished;

    /// <summary>Acquire <paramref name="footprint"/> on <paramref name="file"/> for this locker with its wait policy.</summary>
    public LockAcquisition Lock(PageCache file, ReadOnlySpan<LockResource> footprint, LockLifetime lifetime)
    {
        _locked.Add(file);
        LockWaitPolicy effectiveWait = ImmediateConflict ? LockWaitPolicy.NoWait : WaitPolicy;
        LockAcquisition got = file.Locks.Acquire(Locker, footprint, lifetime, effectiveWait, Scheduler);
        if (got.Conflict is { HolderLifetime: LockLifetime.Transaction } conflict
            && _frames.Count == 0
            && OnTransactionLockConflict is { } onConflict)
        {
            onConflict(conflict.Holder, file);
        }
        if (_statement is not null && got.Conflict is null && lifetime != LockLifetime.PendingEdit)
        {
            RecordStatementLockDelta(file, footprint, lifetime, +1);
        }
        return got;
    }

    /// <summary>Release one count of <paramref name="lifetime"/> on <paramref name="footprint"/>.</summary>
    public void Unlock(PageCache file, ReadOnlySpan<LockResource> footprint, LockLifetime lifetime)
    {
        file.Locks.Release(Locker, footprint, lifetime);
        if (_statement is not null && lifetime != LockLifetime.PendingEdit)
        {
            RecordStatementLockDelta(file, footprint, lifetime, -1);
        }
    }

    private void RecordStatementLockDelta(PageCache file, ReadOnlySpan<LockResource> footprint, LockLifetime lifetime, int delta)
    {
        if (footprint.IsEmpty)
        {
            return;
        }
        _statementLocks ??= [];
        for (int i = 0; i < footprint.Length; i++)
        {
            var key = (file, footprint[i].Page, lifetime);
            int next = _statementLocks.TryGetValue(key, out int existing) ? existing + delta : delta;
            if (next <= 0)
            {
                _statementLocks.Remove(key);
            }
            else
            {
                _statementLocks[key] = next;
            }
        }
    }

    /// <summary>
    /// The publication of this locker's committed changes of <paramref name="file"/> is in the committed images: their
    /// pages are released (W-05/same-width-mutation calls this; ACE releases at the commit, TXN-LOCAL "after the
    /// holder's resolution the retried write succeeds").
    /// </summary>
    public void ReleasePublished(PageCache file) => file.Locks.ReleaseAll(Locker, LockLifetime.UntilPublished);

    /// <summary>
    /// Discard unpublished depth-0 overlay, pending accepted entries, staged commit removals, and publication
    /// locks for <paramref name="cache"/> after a pre-effect publication failure (zero native writes, not
    /// unresolved) when the caller reverts the underlying file (for example <c>DatabasePasswordService</c>
    /// reverting a failed ACCDB Agile re-key).
    /// </summary>
    public bool DiscardUnpublishedDepth0Participant(PageCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        if (_frames.Count > 0 || _unresolved.Contains(cache))
        {
            return false;
        }

        ReleasePublished(cache);
        for (int ci = _pending.Count - 1; ci >= 0; ci--)
        {
            AcceptedRowChange change = _pending[ci];
            if (change.Physical is { } physical && ReferenceEquals(physical.File, cache))
            {
                IndexRemoved(change);
                _pending.RemoveAt(ci);
            }
        }
        _pendingCloseCommit.Remove(cache);
        _pendingGroup2AllocatedPages.Remove(cache);
        _stagedCommitRemovals.Remove(cache);
        foreach ((PageCache Cache, ulong Page) key in _sideEffectRoles.Keys.Where(k => ReferenceEquals(k.Cache, cache)).ToArray())
        {
            _sideEffectRoles.Remove(key);
        }
        if (_participants.Remove(cache, out FileParticipant? participant))
        {
            participant.Dispose();
        }
        return true;
    }

    /// <summary>The number of open BeginTrans levels.</summary>
    public int Depth => _frames.Count;

    public IReadOnlyList<ExplicitFrame> Frames => _frames;

    /// <summary>Accepted changes resolved outside every level (an outer commit, an automatic operation) and not yet published.</summary>
    public IReadOnlyList<AcceptedRowChange> PendingPublication => _pending;

    public IReadOnlyCollection<FileParticipant> Participants => _participants.Values;

    /// <summary>BeginTrans (II-08 §1: a level with no mutation reserves one frame entry and copies nothing).</summary>
    public MutationError? BeginTrans()
    {
        MutationError? error = BeginTrans(out MutationOpen open, out string? detail);
        if (error is not null)
        {
            return error;
        }
        if (open != MutationOpen.None)
        {
            throw new BeginTransRefusalException(open, detail ?? "Deferred close catalog edits could not be published before BeginTrans.");
        }
        return null;
    }

    /// <summary>
    /// BeginTrans (II-08 §1: a level with no mutation reserves one frame entry and copies nothing), surfacing
    /// any unrecorded refusal (<paramref name="open"/>, <paramref name="detail"/>) when flushing pending deferred
    /// close catalog edits before entering depth 1 instead of throwing (BUG-CRB-037).
    /// </summary>
    public MutationError? BeginTrans(out MutationOpen open, out string? detail)
    {
        open = MutationOpen.None;
        detail = null;
        if (_statement is not null && _statementChanges > 0)
        {
            // The level would share the statement's overlay scope, and its Rollback would discard the statement's rows.
            throw new InvalidOperationException("BeginTrans inside a statement after its first change.");
        }
        if (_frames.Count == MaxDepth)
        {
            return new MutationError(MutationError.TooManyTransactions, MutationErrorSource.Workspace);
        }
        if (_frames.Count == 0 && _deferredCloseEdits.Count > 0)
        {
            if (_statement is not null
                && _deferredCloseEdits.Values.Any(static list => list.Any(static e => e.Delta is WholePage or DataPageReplaceRowDelta)))
            {
                open = MutationOpen.Publication;
                detail = PendingDeferredWholePageDetail("a statement transaction");
                return null;
            }
            if (Publisher is not null)
            {
                // r-q59-ready-gate/ordinalposition-neighbors-accdb-mdb: queued deferred close edits
                // (e.g. Field.OrdinalPosition put at depth 0) publish immediately when BeginTrans starts.
                List<PageCache> catalogCaches = [];
                foreach ((PageCache cache, List<PageEdit> closeEdits) in _deferredCloseEdits)
                {
                    if (closeEdits.Any(e => e.Delta is WholePage or DataPageReplaceRowDelta))
                    {
                        catalogCaches.Add(cache);
                    }
                }
                if (catalogCaches.Count > 1)
                {
                    open = MutationOpen.Publication;
                    detail = "NotModelled.MultiFileDeferredCloseFlush: BeginTrans flushing pending deferred close catalog edits across multiple files is not recorded (BUG-CRB-037)";
                    return null;
                }
                foreach (PageCache cache in catalogCaches)
                {
                    List<PageEdit> closeEdits = _deferredCloseEdits[cache];
                    List<PageEdit> flushEdits = [.. closeEdits.Where(e => e.Delta is WholePage or DataPageReplaceRowDelta)];
                    List<LockResource> closeFootprint = [];
                    HashSet<ulong> lockedPages = [];
                    foreach (PageEdit edit in flushEdits)
                    {
                        if (lockedPages.Add(edit.Page))
                        {
                            closeFootprint.Add(new LockResource(edit.Page, LockPurpose.TableDef));
                        }
                    }
                    (MutationOpen flushOpen, string? flushDetail) = PublishNonTransactional(
                        cache,
                        flushEdits,
                        [.. closeFootprint],
                        CommitMode.Immediate,
                        MutationErrorSource.Workspace,
                        out MutationError? flushError,
                        allowDuringRollbackExtent: true,
                        allowPendingDeferredWholePage: true);
                    if (flushError is { } flushRefused)
                    {
                        return flushRefused;
                    }
                    if (flushOpen != MutationOpen.None)
                    {
                        open = flushOpen;
                        detail = flushDetail ?? "Deferred close catalog edits could not be published before BeginTrans.";
                        return null;
                    }
                    closeEdits.RemoveAll(e => e.Delta is WholePage or DataPageReplaceRowDelta);
                    if (closeEdits.Count == 0)
                    {
                        _deferredCloseEdits.Remove(cache);
                        _splitDeferredCloseEdits.Remove(cache);
                        _ordinalPositionDeferredClose.Remove(cache);
                    }
                }
            }
        }
        ExplicitFrame frame = new(_frames.Count + 1);
        _frames.Add(frame);
        if (_statement is not null)
        {
            _statementHasOwnLevel = true;
        }
        if (_frames.Count == 1)
        {
            if (_participants.Count > 0)
            {
                frame.BaselineScopedParticipants = [.. _participants.Values];
                // BUG-CRB-034 (II-09 §25, W-05, R-TXN-1): snapshot depth-0 uncommitted metadata alongside baseline
                // participants so a 1->0 rollback/discard restores surviving depth-0 roles and close-commit flags
                // without clearing live _lazyBursts timestamps from actual disk publications.
                frame.BaselineSideEffectRoles = _sideEffectRoles.Count > 0
                    ? new Dictionary<(PageCache Cache, ulong Page), PageRole>(_sideEffectRoles)
                    : null;
                frame.BaselinePendingCloseCommit = _pendingCloseCommit.Count > 0
                    ? [.. _pendingCloseCommit]
                    : null;
                foreach (FileParticipant p in frame.BaselineScopedParticipants)
                {
                    p.Overlay.BeginScope();
                }
            }
        }
        else if (_frames.Count > 1)
        {
            foreach (FileParticipant p in _participants.Values)
            {
                p.Overlay.BeginScope();
            }
        }
        foreach (PopulationFamily pop in _populations)
        {
            pop.OnTransactionBegin(frame);
        }
        return null;
    }

    private ResolutionOutcome DiscardRefusedFrame(ExplicitFrame top, MutationOpen open, string detail)
    {
        _frames.RemoveAt(_frames.Count - 1);
        top.RestoreExplicitCounters();
        Consume(top.Changes);
        UnindexChanges(top.Changes);
        if (_statement is not null && _statementHasOwnLevel && _frames.Count == _statementExternalDepth)
        {
            _statementHasOwnLevel = false;
        }
        if (_frames.Count > 0)
        {
            foreach (FileParticipant p in _participants.Values)
            {
                p.RollbackScope();
            }
        }
        else
        {
            foreach (EditFrame e in _edits.ToArray())
            {
                e.DropForRollback();
            }
            ReleaseLocks(LockLifetime.Transaction);
            RestoreOrReleaseParticipants(top, _statementScopedParticipants);
            RestoreOrClearDepth0Metadata(top, clearLazyBurstsWhenNoBaseline: false);
        }
        NotifyRollbackObservers(top, _frames.Count);
        return new ResolutionOutcome(null, open, detail);
    }

    /// <summary>
    /// CommitTrans of the current level. <paramref name="options"/> is the adapter's coerced argument: 0 or dbForceOSFlush
    /// (1); anything else is 3001 and leaves the level open (TXN-NEST: 0, Missing, Empty, I2 1, UI1 1, R8 1.0 and "1" are
    /// accepted). Without a level 3034. A pending edit survives (TXN-CLOSE).
    /// </summary>
    public ResolutionOutcome CommitTrans(int options = 0) =>
        CommitTransCore(options, policy: null, classify: null, cancellation: default);

    private ResolutionOutcome CommitTransCore(
        int options,
        ProgramPolicy? policy,
        CancellationClassifier? classify,
        CancellationToken cancellation)
    {
        if (options is not (0 or 1))
        {
            return new ResolutionOutcome(new MutationError(MutationError.InvalidArgument, MutationErrorSource.Workspace));
        }
        if (_frames.Count == 0)
        {
            return new ResolutionOutcome(new MutationError(MutationError.NoTransaction, MutationErrorSource.Workspace));
        }
        ExplicitFrame top = _frames[^1];
        if (_statement is not null
            && _statementHasOwnLevel
            && _frames.Count > _statementExternalDepth
            && top.ConsumedAutoNumbers?.Values.Any(m => m.Reseed) == true
            && !IsRecordedDepth1AccdbExplicitInsertSelectStatement(top))
        {
            // Committed multi-row INSERT ... SELECT with explicit AutoNumber values below the counter is recorded for
            // depth-1 BeginTrans on existing ACCDB pages under unit increment
            // (evidence/r-q114-engine-edges/insert-select-explicit-autonumber-accdb 5a57fa00d9.a1 calls 22..39).
            // Autocommit depth-0 multi-row below-counter commits, Jet 4 MDB, new-page, non-unit increment, and nested
            // depth >= 2 remain refused by name.
            return DiscardRefusedFrame(
                top,
                MutationOpen.AutoNumberReseed,
                "committing a multi-row INSERT ... SELECT with explicit AutoNumber values below the counter is not recorded (qualified.md R-FMT-2 / R-TXN-1 TXN-STMT Open)");
        }
        List<(PageCache Cache, uint TableDefPage, uint Value)>? lostAutoNumbers = null;
        if (_frames.Count == 1)
        {
            if (PlanCommittedAutoNumbers(top, out lostAutoNumbers) is { } refusedCommit)
            {
                return refusedCommit;
            }
            if (lostAutoNumbers is { Count: > 0 })
            {
                foreach ((PageCache cache, uint tdefPage, _) in lostAutoNumbers)
                {
                    LockAcquisition got = Lock(cache, [new LockResource(tdefPage, LockPurpose.TableDef)], LockLifetime.Transaction);
                    if (got.Conflict is { } conflict)
                    {
                        if (conflict.HolderLifetime == LockLifetime.UntilPublished)
                        {
                            return new ResolutionOutcome(null, MutationOpen.UnpublishedChange, $"page {conflict.Resource.Page} ({conflict.Resource.Purpose}) holds locker {conflict.Holder.Value}'s committed change, not yet published");
                        }
                        return new ResolutionOutcome(new MutationError(MutationError.LockedBySession, MutationErrorSource.Workspace));
                    }
                }
            }
        }
        if (_frames.Count == 1 && top.PropertyTxnRollbacks is { Count: > 0 })
        {
            return new ResolutionOutcome(null, MutationOpen.Publication, "committing user-property mutations inside BeginTrans is not recorded (r-q72-q2)", top.Changes.Count);
        }
        // Pre-flight depth-1 CommitTrans staging & planning (extent reservations and freeing pending rolled-back pages)
        // BEFORE popping _frames, committing baseline scopes, or queuing _pending changes (BUG-REV-017).
        List<(PageCache Cache, List<PageEdit> ReserveEdits, List<uint> UnusedPages)>? plannedCommitExtentReservations = null;
        List<(PageCache Cache, FileParticipant Participant, List<PageEdit> FreeEdits)>? plannedCommitFreeEdits = null;
        if (_frames.Count == 1 && _statement is null && (top.Changes.Count > 0 || _participants.Values.Any(p => p.Overlay.ChangedPageCount > 0)))
        {
            if (top.HasAnySchemaChanges && Publisher is not null)
            {
                FormatDescriptor dRes = FormatDescriptor.Jet4Family;
                foreach (FileParticipant p in _participants.Values)
                {
                    if (!top.HasSchemaPageAllocationFor(p.Cache) || IsExclusive(p.Cache) || _allocatedGlobalMap.Contains(p.Cache) || HasActiveExtentReservation(p.Cache) || !HasCommitCounterHeader(p.Cache))
                    {
                        continue;
                    }
                    ulong baseExtent = p.Cache.KnownExtentPages;
                    if (top.SchemaBaseExtent is not null && top.SchemaBaseExtent.TryGetValue(p.Cache, out ulong recordedBase) && recordedBase > baseExtent)
                    {
                        baseExtent = recordedBase;
                    }
                    var allocator = new PageAllocator(p.Cache, dRes, baseExtent);
                    if (allocator.TryPlanOverlayExtentReservation(p.Overlay, out List<PageEdit> reserveEdits, out List<uint> unusedPages, out _))
                    {
                        (plannedCommitExtentReservations ??= []).Add((p.Cache, reserveEdits, unusedPages));
                    }
                }
            }
            if (_pendingRolledBackPages.Count > 0 && top.HasAnySchemaChanges && Publisher is not null)
            {
                FormatDescriptor dRbFree = FormatDescriptor.Jet4Family;
                foreach ((PageCache rbCache, List<uint> rbPages) in _pendingRolledBackPages)
                {
                    if (rbPages.Count == 0 || IsRolledBackFreeStaged(rbCache) || !_participants.TryGetValue(rbCache, out FileParticipant? p))
                    {
                        continue;
                    }
                    var freeAllocator = new PageAllocator(rbCache, dRbFree, rbCache.KnownExtentPages);
                    List<PageEdit> freeEdits = new(rbPages.Count);
                    foreach (uint rbPg in rbPages)
                    {
                        if (freeAllocator.Free(p.Overlay, rbPg, out string? freeFail) is not { } freeEdit)
                        {
                            return new ResolutionOutcome(null, MutationOpen.Publication, $"CommitTrans could not free pending rolled-back page {rbPg}: {freeFail}", top.Changes.Count);
                        }
                        freeEdits.Add(freeEdit);
                    }
                    (plannedCommitFreeEdits ??= []).Add((rbCache, p, freeEdits));
                }
            }
        }
        // Stage all depth-1 pre-publish overlay edits inside per-participant scopes BEFORE popping _frames,
        // committing baseline scopes, or mutating _pending / _pendingRolledBackPages / _pendingDdlRollback* / _deferredCloseEdits
        // (BUG-CRB-078): any pre-effect edit failure rolls back every staged overlay edit cleanly, and removal of
        // pending rollback/close entries (plus commit extent reservations) is deferred until CompletePublishedParticipant runs after native publication.
        if (_frames.Count == 1)
        {
            List<FileParticipant> stagedScoped = [];
            HashSet<FileParticipant> stagedScopedSet = [];
            List<PageCache> stagedNewParticipants = [];
            List<(PageCache Cache, ulong Page, PageRole Role)> stagedRoles = [];
            Dictionary<PageCache, StagedCommitRemovals> localRemovals = [];

            FileParticipant? BeginStagedScope(PageCache cache, bool ensure)
            {
                if (!_participants.TryGetValue(cache, out FileParticipant? fp))
                {
                    if (!ensure)
                    {
                        return null;
                    }
                    fp = EnsureParticipant(cache);
                    stagedNewParticipants.Add(cache);
                }
                if (stagedScopedSet.Add(fp))
                {
                    fp.Overlay.BeginScope();
                    stagedScoped.Add(fp);
                }
                return fp;
            }

            StagedCommitRemovals GetLocalRemoval(PageCache cache)
            {
                if (!localRemovals.TryGetValue(cache, out StagedCommitRemovals? rem))
                {
                    rem = new StagedCommitRemovals();
                    localRemovals[cache] = rem;
                }
                return rem;
            }

            void RollbackStagedEdits()
            {
                for (int si = 0; si < stagedScoped.Count; si++)
                {
                    stagedScoped[si].RollbackScope();
                }
                for (int ni = 0; ni < stagedNewParticipants.Count; ni++)
                {
                    if (_participants.Remove(stagedNewParticipants[ni], out FileParticipant? newFp))
                    {
                        newFp.Dispose();
                    }
                }
            }

            bool stagedCommitted = false;
            try
            {
                // CUR-EDIT (evidence/r-q10-commit-counter-edits/addnew-cancel-once,
                // evidence/r-q-cursor-dao/edit-addnew-counter-rollback-reopen): any unit-increment AutoNumber consumed inside
                // BeginTrans that is not yet reflected in the overlay or on disk must reach TableDef 0x14 on outer CommitTrans
                // so reopening never reissues it (e.g. BeginTrans -> AddNew -> CancelUpdate -> CommitTrans).
                if (lostAutoNumbers is { Count: > 0 })
                {
                    FormatDescriptor d = FormatDescriptor.Jet4Family;
                    foreach ((PageCache cache, uint tdefPage, uint value) in lostAutoNumbers)
                    {
                        FileParticipant participant = BeginStagedScope(cache, ensure: true)!;
                        EditResult edited = participant.Edit(tdefPage, new TableDefCountsDelta(0, value, [], d));
                        if (!edited.Succeeded)
                        {
                            RollbackStagedEdits();
                            return new ResolutionOutcome(null, MutationOpen.Publication, $"TableDef page {tdefPage} could not take the consumed AutoNumber on CommitTrans: {edited.Failure} {edited.Detail}", top.Changes.Count);
                        }
                        stagedRoles.Add((cache, tdefPage, PageRole.Catalog));
                    }
                }

                bool hasOuterWork = _statement is null && (top.Changes.Count > 0 || _participants.Values.Any(p => p.Overlay.ChangedPageCount > 0));
                if (hasOuterWork)
                {
                    if (plannedCommitExtentReservations is not null)
                    {
                        foreach ((PageCache resCache, List<PageEdit> reserveEdits, List<uint> unusedPages) in plannedCommitExtentReservations)
                        {
                            if (BeginStagedScope(resCache, ensure: false) is not { } p)
                            {
                                continue;
                            }
                            foreach (PageEdit re in reserveEdits)
                            {
                                EditResult resEdited = p.Edit(re.Page, re.Delta);
                                if (!resEdited.Succeeded)
                                {
                                    RollbackStagedEdits();
                                    return new ResolutionOutcome(null, MutationOpen.Publication, $"page {re.Page} could not take the CommitTrans extent reservation: {resEdited.Failure} {resEdited.Detail}", top.Changes.Count);
                                }
                                stagedRoles.Add((p.Cache, re.Page, PageRole.Map));
                            }
                            if (unusedPages.Count > 0)
                            {
                                (GetLocalRemoval(p.Cache).ReservedExtentUnusedPages ??= []).AddRange(unusedPages);
                            }
                        }
                    }
                    if (plannedCommitFreeEdits is not null)
                    {
                        foreach ((PageCache rbCache, FileParticipant _, List<PageEdit> freeEdits) in plannedCommitFreeEdits)
                        {
                            if (BeginStagedScope(rbCache, ensure: false) is not { } p)
                            {
                                continue;
                            }
                            foreach (PageEdit freeEdit in freeEdits)
                            {
                                EditResult freeRes = p.Edit(freeEdit.Page, freeEdit.Delta);
                                if (!freeRes.Succeeded)
                                {
                                    RollbackStagedEdits();
                                    return new ResolutionOutcome(null, MutationOpen.Publication, $"CommitTrans could not apply free on page {freeEdit.Page}: {freeRes.Failure} {freeRes.Detail}", top.Changes.Count);
                                }
                                stagedRoles.Add((rbCache, freeEdit.Page, PageRole.Map));
                            }
                            GetLocalRemoval(rbCache).RemoveRolledBackPages = true;
                        }
                    }
                    if (_pendingDdlRollbackRowCountDeltas.Count > 0 || _pendingDdlRollbackUniqueEntryCounts.Count > 0)
                    {
                        FormatDescriptor dCarry = FormatDescriptor.Jet4Family;
                        HashSet<(PageCache Cache, uint Page)> carryKeys = [.. _pendingDdlRollbackRowCountDeltas.Keys, .. _pendingDdlRollbackUniqueEntryCounts.Keys];
                        foreach ((PageCache cCache, uint cPage) key in carryKeys)
                        {
                            if (!IsCarryKeyStaged(key) && _participants.TryGetValue(key.cCache, out FileParticipant? existingP) && existingP.Overlay.ContainsChangedPage(key.cPage))
                            {
                                FileParticipant p = BeginStagedScope(key.cCache, ensure: false)!;
                                int rcDelta = _pendingDdlRollbackRowCountDeltas.GetValueOrDefault(key);
                                int[] uqIncrements = _pendingDdlRollbackUniqueEntryCounts.TryGetValue(key, out List<int>? uqList) ? [.. uqList] : [];
                                EditResult carryEdited = p.Edit(key.cPage, new TableDefCountsDelta(rcDelta, autoNumberFloor: null, uqIncrements, dCarry));
                                if (!carryEdited.Succeeded)
                                {
                                    RollbackStagedEdits();
                                    return new ResolutionOutcome(null, MutationOpen.Publication, $"page {key.cPage} could not apply carried-over DDL rollback counter delta: {carryEdited.Failure} {carryEdited.Detail}", top.Changes.Count);
                                }
                                (GetLocalRemoval(key.cCache).CarryKeys ??= []).Add(key);
                                if (_deferredCloseEdits.TryGetValue(key.cCache, out List<PageEdit>? carriedDeferred))
                                {
                                    for (int di = 0; di < carriedDeferred.Count; di++)
                                    {
                                        PageEdit ce = carriedDeferred[di];
                                        if (ce.Page == key.cPage
                                            && ce.Role == PageRole.Catalog
                                            && ce.Delta is TableDefCounterSnapshotDelta
                                            && !IsDeferredCloseEditStaged(key.cCache, ce))
                                        {
                                            (GetLocalRemoval(key.cCache).DeferredCloseEdits ??= []).Add(ce);
                                        }
                                    }
                                }
                            }
                        }
                    }
                    if (_deferredCloseEdits.Count > 0 && Publisher is not null)
                    {
                        foreach ((PageCache dCache, List<PageEdit> closeEdits) in _deferredCloseEdits.ToArray())
                        {
                            if (_splitDeferredCloseEdits.Contains(dCache)
                                || !_participants.TryGetValue(dCache, out FileParticipant? existingP))
                            {
                                continue;
                            }
                            for (int i = closeEdits.Count - 1; i >= 0; i--)
                            {
                                PageEdit ce = closeEdits[i];
                                if (!IsDeferredCloseEditStaged(dCache, ce) && ce.Role == PageRole.Catalog && ce.Delta is not WholePage and not DataPageReplaceRowDelta and not TableDefCounterSnapshotDelta && existingP.Overlay.ContainsChangedPage(ce.Page))
                                {
                                    FileParticipant p = BeginStagedScope(dCache, ensure: false)!;
                                    EditResult foldEdited = p.Edit(ce.Page, ce.Delta);
                                    if (!foldEdited.Succeeded)
                                    {
                                        RollbackStagedEdits();
                                        return new ResolutionOutcome(null, MutationOpen.Publication, $"page {ce.Page} could not fold deferred close count edit into CommitTrans: {foldEdited.Failure} {foldEdited.Detail}", top.Changes.Count);
                                    }
                                    (GetLocalRemoval(dCache).DeferredCloseEdits ??= []).Add(ce);
                                }
                            }
                        }
                    }
                }

                for (int si = 0; si < stagedScoped.Count; si++)
                {
                    stagedScoped[si].Overlay.CommitScope();
                }
                stagedCommitted = true;
                for (int ri = 0; ri < stagedRoles.Count; ri++)
                {
                    (PageCache rc, ulong rPage, PageRole role) = stagedRoles[ri];
                    _sideEffectRoles[(rc, rPage)] = role;
                }
                foreach ((PageCache remCache, StagedCommitRemovals rem) in localRemovals)
                {
                    MergeStagedCommitRemovals(remCache, rem);
                }
            }
            catch
            {
                if (!stagedCommitted)
                {
                    RollbackStagedEdits();
                }
                throw;
            }
        }
        _frames.RemoveAt(_frames.Count - 1);
        int resolved = top.Changes.Count;
        if (_frames.Count == 0 && top.BaselineScopedParticipants is { Count: > 0 } baselineScoped)
        {
            foreach (FileParticipant p in baselineScoped)
            {
                if (_participants.TryGetValue(p.Cache, out FileParticipant? current) && ReferenceEquals(current, p))
                {
                    p.Overlay.CommitScope();
                }
            }
        }
        if (_frames.Count > 0)
        {
            // Inner commit: the level's deltas and tickets move to the parent; each overlay merges its innermost scope
            // into the parent, which keeps its own earlier before-images (F-54: A17=7 survives, B21=100 is adopted).
            ExplicitFrame parent = _frames[^1];
            parent.Changes.AddRange(top.Changes);
            parent.MergePhysicalFilesFrom(top);
            if (top.GlobalMapAllocatedCaches is { Count: > 0 } childGlobalAllocs)
            {
                (parent.GlobalMapAllocatedCaches ??= []).UnionWith(childGlobalAllocs);
            }
            parent.UnwrittenCount += top.UnwrittenCount;
            parent.StatementCount += top.StatementCount;
            parent.HasNonInsertSelectWork |= top.HasNonInsertSelectWork;
            parent.HasAutoNumberTarget |= top.HasAutoNumberTarget;
            // evidence/r-q114-engine-edges/insert-select-explicit-autonumber-accdb (5a57fa00d9.a1 calls 22..39):
            // depth-1 BeginTrans ACCDB multi-row explicit AutoNumber INSERT ... SELECT on existing pages preserves its
            // reached AutoNumber mark into level 1 so both outer CommitTrans and outer Rollback persist last_explicit + 1.
            bool preserveRecordedExplicitStatement = IsRecordedDepth1AccdbExplicitInsertSelectStatement(top);
            bool cleanExplicitStatement = !preserveRecordedExplicitStatement
                && _statement is not null
                && _statementHasOwnLevel
                && top.ConsumedAutoNumbers?.Values.Any(m => m.Explicit) == true;
            parent.MergeAutoNumbersFrom(top, cleanExplicitStatement ? "an explicit AutoNumber" : null);
            parent.MergeExplicitCountersFrom(top);
            parent.MergeSchemaFrom(top);
            if (top.StatementTableDefPages is { Count: > 0 } sidePages)
            {
                parent.StatementTableDefPages ??= [];
                parent.StatementTableDefPages.UnionWith(sidePages);
            }
            if (top.LockedDataPages is { Count: > 0 } lockedDataPages)
            {
                parent.LockedDataPages ??= [];
                parent.LockedDataPages.UnionWith(lockedDataPages);
            }
            if (top.RolledBackGlobalMapAllocations is { Count: > 0 } rolledAlloc)
            {
                parent.RolledBackGlobalMapAllocations ??= [];
                parent.RolledBackGlobalMapAllocations.UnionWith(rolledAlloc);
            }
            if (top.RolledBackNonAutoCloseCommits is { Count: > 0 } nonAutoClose)
            {
                parent.RolledBackNonAutoCloseCommits ??= [];
                parent.RolledBackNonAutoCloseCommits.UnionWith(nonAutoClose);
                if (top.RolledBackNonAutoTableDefPages is { Count: > 0 } nonAutoPages)
                {
                    parent.RolledBackNonAutoTableDefPages ??= [];
                    foreach ((PageCache c, HashSet<uint> tpages) in nonAutoPages)
                    {
                        if (!parent.RolledBackNonAutoTableDefPages.TryGetValue(c, out HashSet<uint>? dest))
                        {
                            parent.RolledBackNonAutoTableDefPages[c] = dest = [];
                        }
                        dest.UnionWith(tpages);
                    }
                }
            }
            foreach (FileParticipant p in _participants.Values)
            {
                p.Overlay.CommitScope();
            }
            foreach (PopulationFamily pop in _populations)
            {
                pop.OnTransactionCommit(top);
            }
            return new ResolutionOutcome(ResolvedChanges: resolved);
        }
        _pending.AddRange(top.Changes);
        _unwrittenPendingCount += top.UnwrittenCount;
        if (top.RolledBackGlobalMapAllocations is { Count: > 0 } outerRolledAlloc)
        {
            _pendingCloseCommit.UnionWith(outerRolledAlloc);
        }
        if (top.RolledBackNonAutoCloseCommits is { Count: > 0 } outerNonAutoClose)
        {
            _closeCommitRequired.UnionWith(outerNonAutoClose);
        }
        if (_statement is not null)
        {
            foreach (PageCache file in _locked)
            {
                file.Locks.Convert(Locker, LockLifetime.Transaction, LockLifetime.UntilPublished);
            }
            ConvertStatementLocks(LockLifetime.Transaction, LockLifetime.UntilPublished);
            top.ApplyPendingCounterReseed();
            _statementHasOwnLevel = false;
            foreach (PopulationFamily pop in _populations)
            {
                pop.OnTransactionCommit(top);
            }
            return new ResolutionOutcome(ResolvedChanges: resolved);
        }
        bool pages = _participants.Values.Any(p => p.Overlay.ChangedPageCount > 0);
        if (!pages && top.Changes.Count == 0)
        {
            return ResolveEmptyCommit(top, options == 1);
        }
        // The level's pages stay held until its publication writes them (LockLifetime.UntilPublished).
        foreach (PageCache file in _locked)
        {
            file.Locks.Convert(Locker, LockLifetime.Transaction, LockLifetime.UntilPublished);
        }
        ConvertStatementLocks(LockLifetime.Transaction, LockLifetime.UntilPublished);
        // The outer commit publishes the change set before it returns (TXN-FLUSH-COMMIT; PublicationPolicy).
        (MutationOpen open, string? detail) = ResolveOutermostCore(
            forceFlush: options == 1,
            CommitMode.Immediate,
            keepBurstWindow: false,
            skipCommitCounter: false,
            isDelete: false,
            policy,
            classify,
            cancellation);
        if (open == MutationOpen.None)
        {
            top.ApplyPendingCounterReseed();
        }
        foreach (PopulationFamily pop in _populations)
        {
            pop.OnTransactionCommit(top);
        }
        return new ResolutionOutcome(null, open, detail, resolved);
    }

    private ResolutionOutcome? PlanCommittedAutoNumbers(ExplicitFrame top, out List<(PageCache Cache, uint TableDefPage, uint Value)>? lost)
    {
        lost = null;
        if (top.ConsumedAutoNumbers is not { Count: > 0 } marks)
        {
            return null;
        }
        FormatDescriptor d = FormatDescriptor.Jet4Family;
        foreach (((PageCache cache, uint tdefPage), AutoNumberMark mark) in marks)
        {
            if (mark.CheckConstraintRollbackOnly)
            {
                return new ResolutionOutcome(
                    null,
                    MutationOpen.Rule,
                    $"CommitTrans after a CHECK-refused recordset AddNew on TableDef page {tdefPage} inside BeginTrans is not recorded (qualified.md R-CAT-1 II-07 Open)");
            }
            uint current;
            if (_participants.TryGetValue(cache, out FileParticipant? participant) && participant.Overlay.ContainsChangedPage(tdefPage))
            {
                using PagePin? pin = participant.Overlay.Pin(tdefPage).Pin;
                if (pin is null || pin.Bytes.Length != d.PageSize || pin.Bytes[d.DataPage.Kind.Offset] != 0x02)
                {
                    continue;
                }
                current = (uint)d.TableDef.AutoNumber.Read(pin.Bytes);
            }
            else
            {
                using PagePin? pin = cache.Pin(tdefPage).Pin;
                if (pin is null || pin.Bytes.Length != d.PageSize || pin.Bytes[d.DataPage.Kind.Offset] != 0x02)
                {
                    continue;
                }
                current = (uint)d.TableDef.AutoNumber.Read(pin.Bytes);
            }
            if (!mark.IsLostAgainst(current))
            {
                continue;
            }
            if (mark.Increment != 1)
            {
                return new ResolutionOutcome(
                    null,
                    MutationOpen.AutoNumberIncrement,
                    $"CommitTrans after an AutoNumber consumed on TableDef page {tdefPage} under non-1 increment ({mark.Increment}) is not modelled (qualified.md R-CAT-1 CAT-X / R-FMT-2 Open)");
            }
            if (!mark.Reseed && Publisher is not null)
            {
                (lost ??= []).Add((cache, tdefPage, mark.Value));
            }
        }
        return null;
    }

    /// <summary>
    /// Decide whether a publication on <paramref name="cache"/> under <paramref name="mode"/> increments the page-0
    /// commit counter at offset 3584 (exclusive sessions) or 3586 (shared sessions) (R-FMT-2; R-CRASH-1 CRASH-ORDER;
    /// evidence/r-q8-header-counter, evidence/r-q10-commit-counter-edits, evidence/r-q40-mdb-counter,
    /// evidence/r-q41-create-session-counter). Unsupported headers and synthetic caches without a database header
    /// leave page 0 untouched.
    /// </summary>
    private (MutationOpen Open, string? Detail) DecideCommitCounter(PageCache cache, CommitMode mode, out bool incrementPage0, out bool trackLazyBurst, bool isDelete = false, bool isInsert = false)
    {
        incrementPage0 = false;
        trackLazyBurst = false;
        if (!HasCommitCounterHeader(cache))
        {
            return (MutationOpen.None, null);
        }
        if (mode == CommitMode.Immediate)
        {
            incrementPage0 = true;
        }
        else
        {
            trackLazyBurst = true;
            if (!_lazyBursts.TryGetValue(cache, out TimeSpan last))
            {
                incrementPage0 = true;
            }
            else
            {
                TimeSpan elapsed = Clock() - last;
                bool isExclusive = IsExclusive(cache);
                bool isSharedAccdbInsert = !isDelete
                    && isInsert
                    && !isExclusive
                    && !Jet4MdbHeader(cache)
                    && _lastLazyBurstWasInsert.Contains(cache);
                TimeSpan minNewBurst = isDelete
                    ? ObservedDeleteNewBurstMin
                    : isSharedAccdbInsert
                        ? ObservedSharedAccdbInsertNewBurstMin
                        : ObservedNewBurstMin;
                bool sameBurst = isDelete
                    ? elapsed <= ObservedDeleteSameBurstMax
                    : isExclusive
                        ? elapsed <= ObservedExclusiveSameBurstMax
                        : elapsed < ObservedSameBurstMax;
                if (sameBurst)
                {
                    incrementPage0 = false;
                }
                else if (elapsed >= minNewBurst)
                {
                    incrementPage0 = true;
                }
                else
                {
                    TimeSpan maxSameBurst = isDelete
                        ? ObservedDeleteSameBurstMax
                        : isExclusive
                            ? ObservedExclusiveSameBurstMax
                            : ObservedSameBurstMax;
                    bool inclusiveLower = !isDelete && !isExclusive;
                    string citation = isDelete
                        ? "evidence/r-q65-ready-gate/edit-publication-counter-and-rules-accdb-mdb; evidence/r-q67-ready-gate/sort3-np-and-delete-burst-accdb"
                        : isSharedAccdbInsert
                            ? "evidence/r-q113-ready-gate/unique-3022-split-rollback-holes-and-rover-accdb"
                            : isExclusive
                                ? "evidence/r-q41-create-session-counter/rs-burst-500ms-accdb; evidence/r-q41-create-session-counter/rs-burst-500ms-mdb; evidence/r-q41-create-session-counter/rs-burst-550ms-mdb; evidence/r-q41-create-session-counter/rs-burst-600ms-accdb"
                                : "evidence/r-q8-header-counter";
                    return (MutationOpen.CommitBurstGap, $"elapsed {elapsed.TotalSeconds:F3} s since the previous lazy write falls in the unobserved {(inclusiveLower ? "[" : "(")}{maxSameBurst.TotalSeconds:F3} s, {minNewBurst.TotalSeconds:F2} s) commit-counter burst gap ({citation})");
                }
            }
        }
        if (incrementPage0)
        {
            FieldRule rule = CommitCounterRule(cache);
            (bool isAce, ulong current) = CommitCounterStateAt(cache, rule);
            // ACCDB wraps 0xFFFF -> 0x0100 across all 3 counter slots (evidence/r-large-1/lfm-counter-wrap-accdb
            // 50a4cdfd93.a1, R-LARGE-1 LFM-COUNTER-WRAP); Jet 4 MDB wrap past 65,535 remains unobserved.
            if (!isAce && current >= ushort.MaxValue)
            {
                return (MutationOpen.Publication, $"page-0 commit counter at offset {rule.Offset} is already {ushort.MaxValue}: Jet 4 MDB wrap past {ushort.MaxValue} is not observed (evidence/r-q40-mdb-counter/carry-u16-mdb, evidence/r-q41-create-session-counter/carry-u16-create-mdb)");
            }
        }
        return (MutationOpen.None, null);
    }

    /// <summary>
    /// Record the burst state after a publication completes: an immediate commit ends any active lazy burst, and a lazy
    /// write starts its burst clock at the end of publication (after <c>attempt.Run</c>, when the call returns) rather
    /// than before I/O, matching ACE's write-behind window which ends about 0.5 s after the return
    /// (R-TXN-1 TXN-FLUSH-BEHIND; ETW background writer delay 500–545 ms).
    /// </summary>
    private void RecordBurst(PageCache cache, CommitMode mode, bool trackLazyBurst, bool keepBurstWindow = false, bool isInsert = false)
    {
        if (mode == CommitMode.Immediate && !keepBurstWindow)
        {
            _lazyBursts.Remove(cache);
            _lastLazyBurstWasInsert.Remove(cache);
        }
        else if (trackLazyBurst || keepBurstWindow)
        {
            _lazyBursts[cache] = Clock();
            if (isInsert)
            {
                _lastLazyBurstWasInsert.Add(cache);
            }
            else
            {
                _lastLazyBurstWasInsert.Remove(cache);
            }
        }
    }

    /// <summary>
    /// Publish a non-transactional side effect directly to <paramref name="cache"/> outside the Workspace's explicit
    /// transaction overlay (AddNew AutoNumber TableDef persistence, and refused 3022 unique-insert UniqueEntryCount /
    /// page-0 commit-counter persistence; R-FMT-2 Generated values, II-05, evidence/r-q10-commit-counter-edits). Such
    /// writes survive CancelUpdate, subsequent refusals, and explicit Rollback. Beside this Workspace's unpublished changes
    /// of the file (an AddNew or a refused insert after an earlier change of the same statement or level) the write is
    /// named: it would need a second overlay of the locker, and no record shows how ACE orders and counts such a write
    /// against the statement's or level's own commit (a multi-row INSERT into a table with an AutoNumber).
    /// </summary>
    internal (MutationOpen Open, string? Detail) PublishNonTransactional(
        PageCache cache,
        IReadOnlyList<PageEdit> edits,
        IReadOnlyList<LockResource> footprint,
        CommitMode mode,
        MutationErrorSource conflictSource,
        out MutationError? error,
        bool allowDuringRollbackExtent = false,
        bool allowPendingDeferredCatalogCommit = false,
        bool allowBesideParticipants = false,
        bool useTransientOverlay = false,
        bool allowPendingDeferredWholePage = false,
        bool isInsert = false)
    {
        error = null;
        if (Publisher is not { } publisher)
        {
            return (MutationOpen.None, null);
        }
        if (_unresolved.Contains(cache))
        {
            return (MutationOpen.Publication, "the file's last publication of this Workspace needs resolution (W-05/resolution-live-rollback)");
        }
        if (!allowDuringRollbackExtent && _jet4MdbRollbackPending.Contains(cache))
        {
            return (MutationOpen.Publication, PendingJet4MdbRollbackWriteDetail);
        }
        if (Jet4MdbHeader(cache) && cache.HasOtherRollbackExtentOwner(Locker))
        {
            return (MutationOpen.Publication, OtherWorkspaceRollbackExtentDetail);
        }
        if (!allowPendingDeferredWholePage && HasPendingDeferredWholePageEdit(cache))
        {
            return (MutationOpen.Publication, PendingDeferredWholePageDetail("a non-transactional write"));
        }
        if (!allowPendingDeferredCatalogCommit && _deferredCatalogCommit.TryGetValue(cache, out DeferredCatalogCommit? pendingDeferred))
        {
            if (pendingDeferred.Kind is DeferredCatalogCommitKind.TableDefAppend or DeferredCatalogCommitKind.QueryDef
                && _frames.Count == 0
                && !_participants.ContainsKey(cache))
            {
                (MutationOpen defOpen, string? defDetail) = FlushDeferredCatalogCommit(cache);
                if (defOpen != MutationOpen.None)
                {
                    return (defOpen, defDetail);
                }
            }
            else
            {
                return (MutationOpen.Publication, PendingDeferredCommitDetail(pendingDeferred, "a non-transactional write"));
            }
        }
        if (TouchesGlobalMapPage(edits))
        {
            if (cache.HasOtherRollbackExtentOwner(Locker))
            {
                return (MutationOpen.Publication, OtherWorkspaceRollbackExtentDetail);
            }
            if (!allowDuringRollbackExtent && cache.HasPendingRollbackExtent)
            {
                return (MutationOpen.Publication, PendingRollbackExtentWriteDetail);
            }
        }
        (MutationOpen counterOpen, string? counterDetail) = DecideCommitCounter(cache, mode, out bool incrementPage0, out bool trackLazyBurst, isInsert: isInsert);
        if (counterOpen != MutationOpen.None)
        {
            return (counterOpen, counterDetail);
        }
        if (edits.Count == 0 && !incrementPage0)
        {
            RecordBurst(cache, mode, trackLazyBurst, isInsert: isInsert);
            return (MutationOpen.None, null);
        }
        if (!allowBesideParticipants && _participants.ContainsKey(cache))
        {
            return (MutationOpen.Publication, "a non-transactional write (an AddNew's AutoNumber, a refused unique insert's counters) beside this Workspace's unpublished changes of the file: its order and commit count against the statement's or level's commit are not recorded");
        }
        LockResource[] lockResources = footprint.Count > 0 ? [.. footprint] : [];
        if (lockResources.Length > 0)
        {
            LockAcquisition got = Lock(cache, lockResources, LockLifetime.UntilPublished);
            if (got.Conflict is { } conflict)
            {
                if (conflict.HolderLifetime == LockLifetime.UntilPublished)
                {
                    return (MutationOpen.UnpublishedChange, $"page {conflict.Resource.Page} ({conflict.Resource.Purpose}) holds locker {conflict.Holder.Value}'s committed change, not yet published");
                }
                error = new MutationError(MutationError.LockedBySession, conflictSource);
                return (MutationOpen.None, null);
            }
        }
        FormatDescriptor d = FormatDescriptor.Jet4Family;
        PrivateOverlay overlay = useTransientOverlay ? cache.CreateTransientOverlay(Locker) : cache.CreateOverlay(Locker);
        bool keepOverlay = false;
        try
        {
            Dictionary<ulong, PageRole> roles = [];
            foreach (PageEdit e in edits)
            {
                EditResult edited = overlay.Edit(e.Page, e.Delta);
                if (!edited.Succeeded)
                {
                    return (MutationOpen.Publication, $"page {e.Page} could not take the non-transactional revision: {edited.Failure} {edited.Detail}");
                }
                roles[e.Page] = e.Role;
            }
            PageBracket? bracket = null;
            if (incrementPage0)
            {
                bool exclusive = IsExclusive(cache);
                bool secondary = IsSecondarySlot(cache);
                FieldRule counterRule = d.Header.CommitCounterFor(exclusive, secondary);
                EditResult p0Edit = overlay.Edit(0, new CommitCounterDelta(d, exclusive, secondary));
                if (!p0Edit.Succeeded)
                {
                    return (MutationOpen.Publication, $"page 0 could not take the commit-counter revision: {p0Edit.Failure} {p0Edit.Detail}");
                }
                roles[0] = PageRole.NativeState;
                bracket = new PageBracket(0, new PageSpan(counterRule.Offset, counterRule.Offset + d.Header.CommitCounterBracketBytes));
            }
            if (publisher.Writable(cache, overlay.ChangedPages, out string? leaseFailure) is not { } file)
            {
                return (MutationOpen.Publication, "the file cannot be written: " + leaseFailure);
            }
            PublicationStart start = cache.BeginPublication(overlay, retainBeforeImages: true);
            if (start.Attempt is not { } attempt)
            {
                return (MutationOpen.Publication, "the publication could not start: " + start.Failure);
            }
            using (attempt)
            {
                PublicationOutcome outcome = attempt.Run(file, new PublicationOptions
                {
                    Policy = PublicationPolicy.Ordinary,
                    Roles = roles,
                    Bracket = bracket,
                });
                if (!outcome.Succeeded)
                {
                    if (attempt.Step == PublicationStep.NeedsResolution)
                    {
                        lock (_resolutionLatch)
                        {
                            _unresolved.Add(cache);
                            _unresolvedAttempts[cache] = attempt;
                        }
                        keepOverlay = true;
                        return (MutationOpen.Publication, $"the publication stopped after a native effect and needs resolution (W-05/resolution-live-rollback): {outcome.Failure}");
                    }
                    return (MutationOpen.Publication, $"the publication stopped before any native effect: {outcome.Failure}");
                }
                _publications.Add(new PublicationReceipt(0, attempt.Program!));
            }
            NotifyPublishedAutoNumbers(cache, roles);
            RecordBurst(cache, mode, trackLazyBurst, isInsert: isInsert);
            return (MutationOpen.None, null);
        }
        finally
        {
            if (!keepOverlay)
            {
                overlay.Dispose();
                if (lockResources.Length > 0)
                {
                    Unlock(cache, lockResources, LockLifetime.UntilPublished);
                }
            }
        }
    }

    private void NotifyPublishedAutoNumbers(PageCache cache, Dictionary<ulong, PageRole> roles)
    {
        if (AutoNumberPublished is not { } callback)
        {
            return;
        }
        FormatDescriptor d = FormatDescriptor.Jet4Family;
        foreach ((ulong page, PageRole role) in roles)
        {
            if (role != PageRole.Catalog || page > uint.MaxValue)
            {
                continue;
            }
            using PagePin? pin = cache.Pin(page).Pin;
            if (pin is not null && pin.Bytes.Length == d.PageSize && pin.Bytes[d.DataPage.Kind.Offset] == 0x02)
            {
                callback(cache, (uint)page, (uint)d.TableDef.AutoNumber.Read(pin.Bytes));
            }
        }
    }

    private bool IsRecordedDepth1AccdbExplicitInsertSelectStatement(ExplicitFrame top)
    {
        if (_statement is null
            || !_statementHasOwnLevel
            || _statementExternalDepth != 1
            || top.HasGeneratedAutoNumber
            || top.Changes.Count <= 1
            || top.ConsumedAutoNumbers is not { Count: > 0 } marks)
        {
            return false;
        }
        foreach (((PageCache cache, _), AutoNumberMark mark) in marks)
        {
            if (AccdbHeader(cache) is not true
                || mark.Increment != 1
                || !mark.Explicit
                || mark.Unrecorded is not null
                || TookGlobalMapPage(top, cache))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Whether <paramref name="cache"/>'s page 0 is an ACCDB header: <c>false</c> for an MDB, <c>null</c> for a synthetic
    /// cache without a database header.
    /// </summary>
    private static bool? AccdbHeader(PageCache cache)
    {
        using PagePin? page0 = cache.Pin(0).Pin;
        return page0 is null ? null : DatabaseHeader.IsAccdb(page0.Bytes, FormatDescriptor.Jet4Family);
    }

    /// <summary>Whether <paramref name="cache"/>'s page 0 positively selects the Jet 4 MDB profile.</summary>
    private static bool Jet4MdbHeader(PageCache cache)
    {
        using PagePin? page0 = cache.Pin(0).Pin;
        return page0 is not null
            && ProfileSelector.Select(page0.Bytes, out FileProfile? profile, FormatDescriptor.Jet4Family) == ProfileRefusal.None
            && profile!.Format == FileFormat.Jet4;
    }

    /// <summary>Whether <paramref name="cache"/>'s page 0 selects a Jet 4 MDB or ACCDB header carrying the u16LE commit counters at offsets 3584 and 3586.</summary>
    private static bool HasCommitCounterHeader(PageCache cache)
    {
        using PagePin? page0 = cache.Pin(0).Pin;
        return page0 is not null && DatabaseHeader.HasCommitCounter(page0.Bytes, FormatDescriptor.Jet4Family);
    }

    private bool IsExclusive(PageCache cache) => Publisher?.IsExclusiveSession(cache) ?? false;

    private bool IsSecondarySlot(PageCache cache) => Publisher?.IsSecondaryCommitSlot(cache) ?? false;

    private FieldRule CommitCounterRule(PageCache cache) => FormatDescriptor.Jet4Family.Header.CommitCounterFor(IsExclusive(cache), IsSecondarySlot(cache));

    private static (bool IsAce, ulong Current) CommitCounterStateAt(PageCache cache, FieldRule rule)
    {
        using PagePin? page0 = cache.Pin(0).Pin;
        if (page0 is null)
        {
            return (false, 0);
        }
        bool isAce = DatabaseHeader.IsAccdb(page0.Bytes, FormatDescriptor.Jet4Family);
        return (isAce, rule.Read(page0.Bytes));
    }

    /// <summary>
    /// Record an AutoNumber value consumed or reseeded inside an explicit transaction level (<see cref="AutoNumberMark"/>):
    /// outer <see cref="CommitTrans"/> writes any unpersisted unit-increment value to TableDef 0x14, and outer
    /// <see cref="Rollback"/> writes recorded cases (ACCDB unit-increment existing/new page, Jet 4 MDB clean
    /// <c>INSERT ... SELECT</c> new page, ACCDB positive non-1 increment multi-row <c>INSERT ... SELECT</c> into an
    /// empty table taking a new page) while refusing unrecorded non-1 increment (<see cref="MutationOpen.AutoNumberIncrement"/>)
    /// and unrecorded Jet 4 MDB (<see cref="MutationOpen.CounterWrite"/>) Rollbacks before acting.
    /// </summary>
    internal void RecordConsumedAutoNumber(
        PageCache cache,
        uint tableDefPage,
        uint value,
        int increment,
        bool reseed,
        string? unrecorded,
        bool isExplicit = false,
        bool checkConstraintRollbackOnly = false,
        bool isPlainInsertDuplicateRefusal = false)
    {
        if (_frames.Count > 0)
        {
            ExplicitFrame top = _frames[^1];
            top.RecordAutoNumber(cache, tableDefPage, new AutoNumberMark(value, increment, reseed, isExplicit, unrecorded, checkConstraintRollbackOnly, isPlainInsertDuplicateRefusal));
            if (_statement is null)
            {
                top.HasNonInsertSelectWork = true;
            }
        }
    }

    /// <summary>
    /// The error of a refused Update or conversion failure of the open statement (R-TXN-1 TXN-STMT): a Rollback of the
    /// statement's own level at external depth 0 writes the counters the refused ACCDB INSERT reached after 3022
    /// (<c>evidence/r-q18-statements/ins-dup-fail</c>, <c>evidence/r-q27-autonumber-txn/ins-dup-fail-existing</c>,
    /// <c>ins-dup-fail-two-pages</c>), 3201 (<c>ins-fk-3201-fail</c>), 3314 (<c>ins-req-3314-fail</c>), 3316
    /// (<c>ins-val-3316-fail</c>), or 3464 (<c>ins-conv-3464-fail</c>), or in a Jet 4 MDB taking a new page after 3022
    /// (<c>ins-dup-fail-mdb</c>); inside an explicit transaction only ACCDB 3022 (<c>ins-dup-fail-txn</c>) and 3201
    /// (<c>evidence/r-txn-1/stmt-fk-counter-fail-d1</c>, answers only) are admitted.
    /// </summary>
    internal void NoteStatementRefusal(int number, bool isCheckConstraint = false, bool isFieldRule = false)
    {
        if (_statement is not null)
        {
            _statementRefusal = number;
            _statementRefusalIsCheckConstraint = isCheckConstraint;
            _statementRefusalIsFieldRule = isFieldRule;
        }
    }

    /// <summary>
    /// Fold a refused insert's TableDef side effects into the active SQL statement's or transaction's single write group
    /// (R-TXN-1 TXN-STMT, R-CRASH-1 CRASH-ORDER; <c>evidence/r-q18-statements/ins-dup-plain</c>,
    /// <c>ins-dup-plain-txn</c>, <c>ins-dup-fail</c>, <c>ins-dup-fail-txn</c>;
    /// <c>evidence/r-q27-autonumber-txn/ins-fk-3201-fail</c>, <c>ins-req-3314-fail</c>, <c>ins-val-3316-fail</c>,
    /// <c>ins-conv-3464-fail</c>, <c>ins-dup-fail-mdb</c>). When <paramref name="edits"/> is empty, writes nothing:
    /// <c>evidence/r-err-1b/con-pk-duplicate-insert</c> and
    /// <c>evidence/r-fix-cursor-dao/con-pk-duplicate-insert-failonerror</c> keep identical before-open and after-close
    /// file hashes (<c>33192b8c7ea7</c>), unlike a recordset AddNew refused 3022
    /// (<c>evidence/r-q10-commit-counter-edits</c>).
    /// </summary>
    internal (MutationOpen Open, string? Detail) RecordStatementSideEffect(
        PageCache cache,
        IReadOnlyList<PageEdit> edits,
        IReadOnlyList<LockResource> footprint,
        MutationErrorSource conflictSource,
        out MutationError? error,
        bool allowJet4Mdb = false,
        bool targetHasAutoNumber = false,
        bool allowDuringRollbackExtent = false)
    {
        error = null;
        if (Publisher is null)
        {
            return (MutationOpen.None, null);
        }
        if (_unresolved.Contains(cache))
        {
            return (MutationOpen.Publication, "the file's last publication of this Workspace needs resolution (W-05/resolution-live-rollback)");
        }
        if (!allowDuringRollbackExtent && _jet4MdbRollbackPending.Contains(cache))
        {
            return (MutationOpen.Publication, PendingJet4MdbRollbackWriteDetail);
        }
        if (Jet4MdbHeader(cache) && cache.HasOtherRollbackExtentOwner(Locker))
        {
            return (MutationOpen.Publication, OtherWorkspaceRollbackExtentDetail);
        }
        if (_deferredCatalogCommit.TryGetValue(cache, out DeferredCatalogCommit? pendingDeferred))
        {
            if (pendingDeferred.Kind is DeferredCatalogCommitKind.TableDefAppend or DeferredCatalogCommitKind.QueryDef
                && _frames.Count == 0
                && !_participants.ContainsKey(cache))
            {
                (MutationOpen defOpen, string? defDetail) = FlushDeferredCatalogCommit(cache);
                if (defOpen != MutationOpen.None)
                {
                    return (defOpen, defDetail);
                }
            }
            else
            {
                return (MutationOpen.Publication, PendingDeferredCommitDetail(pendingDeferred, "a statement side-effect write"));
            }
        }
        if (TouchesGlobalMapPage(edits))
        {
            if (cache.HasOtherRollbackExtentOwner(Locker))
            {
                return (MutationOpen.Publication, OtherWorkspaceRollbackExtentDetail);
            }
            if (!allowDuringRollbackExtent && cache.HasPendingRollbackExtent)
            {
                return (MutationOpen.Publication, PendingRollbackExtentWriteDetail);
            }
        }
        if (edits.Count == 0)
        {
            // A SQL statement whose refused 3022 unique insert changes no TableDef word writes nothing
            // (evidence/r-err-1b/con-pk-duplicate-insert and
            // evidence/r-fix-cursor-dao/con-pk-duplicate-insert-failonerror keep identical file hashes 33192b8c7ea7).
            return (MutationOpen.None, null);
        }
        if ((_participants.ContainsKey(cache) || _frames.Count > 0) && AccdbHeader(cache) is false && !(allowJet4Mdb && Jet4MdbHeader(cache)))
        {
            return (MutationOpen.CounterWrite, "refused unique insert TableDef counter side effects inside a statement or transaction in an MDB file are not recorded (qualified.md R-TXN-1 TXN-STMT Open)");
        }
        LockResource[] lockResources = footprint.Count > 0 ? [.. footprint] : [];
        LockLifetime lifetime = ChangeLifetime;
        if (lockResources.Length > 0)
        {
            LockAcquisition got = Lock(cache, lockResources, lifetime);
            if (got.Conflict is { } conflict)
            {
                if (conflict.HolderLifetime == LockLifetime.UntilPublished)
                {
                    return (MutationOpen.UnpublishedChange, $"page {conflict.Resource.Page} ({conflict.Resource.Purpose}) holds locker {conflict.Holder.Value}'s committed change, not yet published");
                }
                error = new MutationError(MutationError.LockedBySession, conflictSource);
                return (MutationOpen.None, null);
            }
        }
        FileParticipant participant = EnsureParticipant(cache);
        for (int i = 0; i < edits.Count; i++)
        {
            PageEdit e = edits[i];
            EditResult edited = participant.Edit(e.Page, e.Delta);
            if (!edited.Succeeded)
            {
                if (lockResources.Length > 0)
                {
                    Unlock(cache, lockResources, lifetime);
                }
                return (MutationOpen.Publication, $"page {e.Page} could not take the statement side-effect revision: {edited.Failure} {edited.Detail}");
            }
            _sideEffectRoles[(cache, e.Page)] = e.Role;
            if (_frames.Count > 0 && e.Role == PageRole.Catalog)
            {
                ExplicitFrame top = _frames[^1];
                top.StatementTableDefPages ??= [];
                top.StatementTableDefPages.Add((cache, e.Page));
                if (targetHasAutoNumber)
                {
                    top.HasAutoNumberTarget = true;
                }
            }
        }
        if (_frames.Count == 0)
        {
            _statementHasSideEffect = true;
        }
        return (MutationOpen.None, null);
    }

    private FileParticipant EnsureParticipant(PageCache cache)
    {
        if (!_participants.TryGetValue(cache, out FileParticipant? p))
        {
            PrivateOverlay overlay = cache.CreateOverlay(Locker);
            for (int level = 1; level < _frames.Count; level++)
            {
                overlay.BeginScope();
            }
            p = new FileParticipant(cache, overlay);
            _participants.Add(cache, p);
            _participantOrder.TryAdd(cache, ++_nextParticipantOrder);
        }
        return p;
    }

    private FileParticipant[] OrderParticipantsByIdentity(IEnumerable<FileParticipant> participants) =>
        [.. participants
            .OrderBy(p => p.Cache.Identity?.VolumeSerial ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(p => p.Cache.Identity?.FileId ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(p => p.Cache.Identity?.IdentityKind ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(p => p.Cache.FileIncarnation)
            .ThenBy(p => _participantOrder.GetValueOrDefault(p.Cache))];

    private bool TryClaimResolution(int? frameId, string policyId, bool forceFlush, out ResolutionAttempt? attempt, out string? failure)
    {
        lock (_resolutionLatch)
        {
            if (_ordinaryAdmissionClosed)
            {
                attempt = null;
                failure = "ordinary admission is closed";
                return false;
            }
            if (_activeResolutionAttempt is not null)
            {
                attempt = null;
                failure = "another resolution attempt is already active on this Workspace";
                return false;
            }
            ulong serial = ++_nextResolutionSerial;
            long generation = Volatile.Read(ref _ownerGeneration);
            attempt = new ResolutionAttempt(WorkspaceIncarnation, frameId, serial, generation, policyId, "Local", forceFlush)
            {
                Claimed = true,
            };
            _pendingDeferredReleases.DrainTo(attempt.DeferredReleases);
            _activeResolutionAttempt = attempt;
            _activeCallerThreadId = Environment.CurrentManagedThreadId;
            _resolutionIdle.Reset();
            attempt.CompletedLogicalNodes.Add(ResolutionNodeKind.Claimed);
            failure = null;
            return true;
        }
    }

    private ResolutionOutcome ResolveEmptyCommit(ExplicitFrame top, bool forceFlush)
    {
        if (!TryClaimResolution(top.Level, forceFlush ? PublicationPolicy.Forced.Name : PublicationPolicy.Ordinary.Name, forceFlush, out ResolutionAttempt? attempt, out string? claimFailure))
        {
            _frames.Add(top);
            return new ResolutionOutcome(null, MutationOpen.Publication, claimFailure);
        }

        // Empty commit path (T-TXN-35, T-TXN-37): bind policy before ResolveFrames; if ReturnPrepared or
        // AdapterHandoff fails AFTER ResolveFrames, preserve the completed logical transition and depth 0.
        bool framesResolved = false;
        List<string> secondaryErrors = [];
        try
        {
            OnPolicyBinding?.Invoke(attempt!);
            if (Volatile.Read(ref _ownerGeneration) != attempt!.OwnerGeneration)
            {
                throw new InvalidOperationException("Workspace/frame generation changed after policy binding.");
            }
            attempt.CompletedLogicalNodes.Add(ResolutionNodeKind.PolicyBound);

            OnBeforePreparation?.Invoke(attempt);
            if (Volatile.Read(ref _ownerGeneration) != attempt.OwnerGeneration)
            {
                throw new InvalidOperationException("Workspace/frame generation changed after preparation callback.");
            }
            if (attempt.CloseHandedOff || attempt.CancellationRequested)
            {
                throw new OperationCanceledException("The empty commit was cancelled before ResolveFrames.");
            }

            // ResolveFrames node (nonrepeatable logical transition).
            top.ApplyPendingCounterReseed();
            _sideEffectRoles.Clear();
            _pendingCloseCommit.Clear();
            _lazyBursts.Clear();
            _lastLazyBurstWasInsert.Clear();
            ReleaseLocks(LockLifetime.Transaction);
            ReleaseParticipants();
            foreach (PopulationFamily pop in _populations)
            {
                pop.OnTransactionCommit(top);
            }
            attempt.CompletedLogicalNodes.Add(ResolutionNodeKind.ResolveFrames);
            framesResolved = true;

            DrainDeferredQueueSafely(attempt.DeferredReleases, secondaryErrors);
            if (secondaryErrors.Count > 0 || attempt.DeferredReleases.Count == 0)
            {
                attempt.CompletedLogicalNodes.Add(ResolutionNodeKind.DeferredReleasesDrained);
            }

            ReturnEvidence ret = ExecuteReturnFrontier(attempt, secondaryErrors, out string? returnError);
            attempt.Settled = true;
            attempt.Receipt = new ResolutionReceipt
            {
                WorkspaceIncarnation = WorkspaceIncarnation,
                ResolutionSerial = attempt.ResolutionSerial,
                FrameId = attempt.FrameId,
                LogicalScopeOutcome = ResolutionLogicalOutcome.Committed,
                Participants = [],
                CompletedLogicalNodes = [.. attempt.CompletedLogicalNodes],
                NativeSurvivalEvidence = NativeSurvivalEvidence.Empty(),
                ForceRequested = forceFlush,
                ForceSucceeded = forceFlush ? true : null,
                Return = ret,
                CompletedChangeCount = 0,
                ResultingDepth = _frames.Count,
                PrimaryError = returnError,
                OrderedSecondaryErrors = secondaryErrors,
                PermittedContinuation = returnError is null ? null : "Commit already resolved logically; no rollback permitted.",
                IsEmptyCommit = true,
            };
            LastResolutionReceipt = attempt.Receipt;
            return returnError is null
                ? new ResolutionOutcome()
                : new ResolutionOutcome(null, MutationOpen.Publication, returnError);
        }
        catch (Exception ex)
        {
            if (!framesResolved)
            {
                // Still private before ResolveFrames: re-restore frame so Depth stays intact if called directly, settle claim.
                _frames.Add(top);
                attempt!.DeferredReleases.Clear();
                attempt.Settled = true;
                attempt.Receipt = new ResolutionReceipt
                {
                    WorkspaceIncarnation = WorkspaceIncarnation,
                    ResolutionSerial = attempt.ResolutionSerial,
                    FrameId = attempt.FrameId,
                    LogicalScopeOutcome = ResolutionLogicalOutcome.PrivateFailure,
                    Participants = [],
                    CompletedLogicalNodes = [.. attempt.CompletedLogicalNodes],
                    NativeSurvivalEvidence = NativeSurvivalEvidence.Empty(),
                    ForceRequested = forceFlush,
                    Return = new ReturnEvidence(),
                    ResultingDepth = _frames.Count,
                    PrimaryError = ex.Message,
                    OrderedSecondaryErrors = secondaryErrors,
                    PermittedContinuation = "Private claim settled before ResolveFrames; frame remains open.",
                    IsEmptyCommit = true,
                };
                LastResolutionReceipt = attempt.Receipt;
                return new ResolutionOutcome(null, MutationOpen.Publication, ex.Message);
            }

            attempt!.Settled = true;
            attempt.Receipt = new ResolutionReceipt
            {
                WorkspaceIncarnation = WorkspaceIncarnation,
                ResolutionSerial = attempt.ResolutionSerial,
                FrameId = attempt.FrameId,
                LogicalScopeOutcome = ResolutionLogicalOutcome.Committed,
                Participants = [],
                CompletedLogicalNodes = [.. attempt.CompletedLogicalNodes],
                NativeSurvivalEvidence = NativeSurvivalEvidence.Empty(),
                ForceRequested = forceFlush,
                Return = new ReturnEvidence
                {
                    ReturnPrepared = attempt.CompletedLogicalNodes.Contains(ResolutionNodeKind.ReturnPrepared),
                    AdapterHandoff = attempt.CompletedLogicalNodes.Contains(ResolutionNodeKind.AdapterHandoff),
                    CallerObservedReturn = false,
                    ReturnPreparationError = !attempt.CompletedLogicalNodes.Contains(ResolutionNodeKind.ReturnPrepared) ? ex.Message : null,
                    AdapterHandoffError = attempt.CompletedLogicalNodes.Contains(ResolutionNodeKind.ReturnPrepared) ? ex.Message : null,
                },
                ResultingDepth = _frames.Count,
                PrimaryError = ex.Message,
                OrderedSecondaryErrors = secondaryErrors,
                PermittedContinuation = "Empty commit ResolveFrames completed; subsequent depth is preserved.",
                IsEmptyCommit = true,
            };
            LastResolutionReceipt = attempt.Receipt;
            return new ResolutionOutcome(null, MutationOpen.Publication, ex.Message);
        }
        finally
        {
            ReleaseActiveResolutionSlot(attempt!);
            bool runDeferredClose = false;
            lock (_resolutionLatch)
            {
                if (_reentrantCloseDeferred)
                {
                    _reentrantCloseDeferred = false;
                    runDeferredClose = true;
                }
            }
            if (runDeferredClose)
            {
                if (_unresolvedAttempts.Count > 0)
                {
                    ResolveLiveRollback(cancellation: CancellationToken.None);
                }
                CloseLocalState();
            }
        }
    }

    private ReturnEvidence ExecuteReturnFrontier(ResolutionAttempt attempt, List<string> secondaryErrors, out string? returnError)
    {
        returnError = null;
        bool returnPrepared = false;
        bool adapterHandoff = false;
        string? prepErr = null;
        string? handoffErr = null;
        try
        {
            OnReturnPreparing?.Invoke(attempt);
            returnPrepared = true;
            attempt.CompletedLogicalNodes.Add(ResolutionNodeKind.ReturnPrepared);
        }
        catch (Exception ex)
        {
            prepErr = ex.Message;
            returnError = ex.Message;
            return new ReturnEvidence
            {
                ReturnPrepared = false,
                AdapterHandoff = false,
                CallerObservedReturn = false,
                ReturnPreparationError = prepErr,
            };
        }
        try
        {
            OnAdapterHandingOff?.Invoke(attempt);
            adapterHandoff = true;
            attempt.CompletedLogicalNodes.Add(ResolutionNodeKind.AdapterHandoff);
        }
        catch (Exception ex)
        {
            handoffErr = ex.Message;
            returnError = ex.Message;
        }
        return new ReturnEvidence
        {
            ReturnPrepared = returnPrepared,
            AdapterHandoff = adapterHandoff,
            CallerObservedReturn = false,
            ReturnPreparationError = prepErr,
            AdapterHandoffError = handoffErr,
        };
    }

    private void DrainDeferredQueueSafely(DeferredReleaseQueue queue, List<string> secondaryErrors)
    {
        List<Exception> exceptions = [];
        queue.Drain(exceptions);
        foreach (Exception ex in exceptions)
        {
            secondaryErrors.Add(ex.Message);
        }
    }

    private void ReleaseActiveResolutionSlot(ResolutionAttempt attempt)
    {
        lock (_resolutionLatch)
        {
            if (ReferenceEquals(_activeResolutionAttempt, attempt))
            {
                _activeResolutionAttempt = null;
                _activeCallerThreadId = 0;
                _resolutionIdle.Set();
            }
        }
    }

    /// <summary>
    /// Resolve the outermost frame or pending publication closure through a single owned <see cref="ResolutionAttempt"/>
    /// (II-08 §19, Figure F-61; T-TXN-09, T-TXN-35..37, T-LOCK-33, T-LOCK-65), returning the full
    /// <see cref="ResolutionReceipt"/>.
    /// </summary>
    public ResolutionReceipt ResolveOutermost(
        bool forceFlush = false,
        CommitMode mode = CommitMode.Immediate,
        ProgramPolicy? policy = null,
        CancellationClassifier? classify = null,
        CancellationToken cancellation = default)
    {
        if (_frames.Count > 0)
        {
            ResolutionOutcome outcome = CommitTransCore(forceFlush ? 1 : 0, policy, classify, cancellation);
            if (LastResolutionReceipt is { } receipt)
            {
                return receipt;
            }
            return new ResolutionReceipt
            {
                WorkspaceIncarnation = WorkspaceIncarnation,
                ResolutionSerial = _nextResolutionSerial,
                FrameId = _frames.Count,
                LogicalScopeOutcome = outcome.Succeeded ? ResolutionLogicalOutcome.Committed : ResolutionLogicalOutcome.PrivateFailure,
                Participants = [],
                CompletedLogicalNodes = [],
                NativeSurvivalEvidence = NativeSurvivalEvidence.Empty(),
                ForceRequested = forceFlush,
                Return = new ReturnEvidence(),
                CompletedChangeCount = outcome.ResolvedChanges,
                ResultingDepth = _frames.Count,
                PrimaryError = outcome.Error?.Describe() ?? outcome.Detail,
            };
        }

        ResolveOutermostCore(forceFlush, mode, keepBurstWindow: false, skipCommitCounter: false, isDelete: false, policy, classify, cancellation);
        return LastResolutionReceipt!;
    }

    /// <summary>
    /// Publish the change set awaiting publication (II-08 §19; W-05/same-width-mutation): one PublicationAttempt on the
    /// file through the native-program executor, then the published pages are released (<see cref="ReleasePublished"/>)
    /// and the changes leave the set. Nothing is written unless every change has a physical form; a change set over
    /// several files is W-05/resolution-live-rollback's (its partial outcomes). A publication that stops before any
    /// native effect leaves the set as it was; one that stops after an effect keeps the attempt as resolution owner
    /// (the cache restricts admission) and is named.
    /// </summary>
    private (MutationOpen Open, string? Detail) Publish(bool forceFlush, CommitMode mode, bool keepBurstWindow = false, bool skipCommitCounter = false, bool isDelete = false, bool isInsert = false) =>
        ResolveOutermostCore(forceFlush, mode, keepBurstWindow, skipCommitCounter, isDelete, policy: null, classify: null, cancellation: default, isInsert: isInsert);

    private sealed record PreparedParticipantPlan(
        FileParticipant Participant,
        IPositionedFile File,
        PublicationAttempt Attempt,
        PublicationOptions Options,
        Dictionary<ulong, PageRole> Roles,
        ulong PublishedExtent,
        bool TrackLazyBurst,
        int ChangeCount);

    private (MutationOpen Open, string? Detail) ResolveOutermostCore(
        bool forceFlush,
        CommitMode mode,
        bool keepBurstWindow,
        bool skipCommitCounter,
        bool isDelete,
        ProgramPolicy? policy,
        CancellationClassifier? classify,
        CancellationToken cancellation,
        bool isInsert = false)
    {
        ProgramPolicy basePolicy = policy ?? (forceFlush ? PublicationPolicy.Forced : PublicationPolicy.Ordinary);
        if (!TryClaimResolution(frameId: 0, basePolicy.Name, forceFlush, out ResolutionAttempt? attempt, out string? claimFailure))
        {
            return (MutationOpen.Publication, claimFailure);
        }

        List<PreparedParticipantPlan> preparedPlans = [];
        List<ParticipantResolutionState> participantStates = [];
        List<ulong> publishedViewSerials = [];
        List<ulong> retainedOldViewSerials = [];
        List<string> secondaryErrors = [];
        bool anyNativeEffectOrPublish = false;
        int completedChanges = 0;

        int nextPlanIndex = 0;

        try
        {
            OnPolicyBinding?.Invoke(attempt!);
            if (Volatile.Read(ref _ownerGeneration) != attempt!.OwnerGeneration)
            {
                throw new InvalidOperationException("Workspace/frame generation changed after policy binding.");
            }
            attempt.CompletedLogicalNodes.Add(ResolutionNodeKind.PolicyBound);

            if (_unwrittenPendingCount > 0 && _pending.Find(c => c.Physical is null) is { } unwritten)
            {
                string detail = $"{_pending.Count} accepted changes await publication: {unwritten.NotWritten}";
                SettlePrivateFailureReceipt(attempt, detail, secondaryErrors);
                return (MutationOpen.Publication, detail);
            }

            OnBeforePreparation?.Invoke(attempt);
            if (Volatile.Read(ref _ownerGeneration) != attempt.OwnerGeneration)
            {
                throw new InvalidOperationException("Workspace/frame generation changed after preparation callback.");
            }
            if (attempt.CloseHandedOff || attempt.CancellationRequested || cancellation.IsCancellationRequested)
            {
                const string cancelDetail = "The resolution attempt was cancelled before participant preparation.";
                SettlePrivateFailureReceipt(attempt, cancelDetail, secondaryErrors);
                return (MutationOpen.Publication, cancelDetail);
            }

            FileParticipant[] written = OrderParticipantsByIdentity(_participants.Values.Where(p => p.Overlay.ChangedPageCount > 0));
            lock (_resolutionLatch)
            {
                _activeCachesSnapshot.Clear();
                foreach (FileParticipant fp in _participants.Values)
                {
                    _activeCachesSnapshot.Add(fp.Cache);
                }
            }
            if (written.Length > 0 && Publisher is null)
            {
                string detail = $"{_pending.Count} accepted changes await publication: no publication target";
                SettlePrivateFailureReceipt(attempt, detail, secondaryErrors);
                return (MutationOpen.Publication, detail);
            }

            if (written.Length > 0 && Publisher is { } publisher)
            {
                FormatDescriptor d = FormatDescriptor.Jet4Family;
                // Phase 1: Prepare every participant in stable FileIdentity order up to Detached (zero native writes yet).
                for (int wi = 0; wi < written.Length; wi++)
                {
                    FileParticipant p = written[wi];
                    if (_unresolved.Contains(p.Cache))
                    {
                        AbandonPreparedPlans(preparedPlans, "another participant is already unresolved");
                        string detail = "the file's last publication of this Workspace needs resolution (W-05/resolution-live-rollback)";
                        SettlePrivateFailureReceipt(attempt, detail, secondaryErrors);
                        return (MutationOpen.Publication, detail);
                    }

                    bool incrementPage0 = false;
                    bool trackLazyBurst = false;
                    if (!skipCommitCounter)
                    {
                        (MutationOpen counterOpen, string? counterDetail) = DecideCommitCounter(p.Cache, mode, out incrementPage0, out trackLazyBurst, isDelete, isInsert);
                        if (counterOpen != MutationOpen.None)
                        {
                            AbandonPreparedPlans(preparedPlans, counterDetail ?? "commit counter preflight failed");
                            SettlePrivateFailureReceipt(attempt, counterDetail ?? "commit counter preflight failed", secondaryErrors);
                            return (counterOpen, counterDetail);
                        }
                    }

                    if (!_sessionReservedExtent.ContainsKey(p.Cache))
                    {
                        List<uint>? sharedConsumedForCache = null;
                        for (int ci = 0; ci < _pending.Count; ci++)
                        {
                            if (_pending[ci].Physical is { } phys && ReferenceEquals(phys.File, p.Cache))
                            {
                                if (phys.ConsumedReservedPages.Count > 0)
                                {
                                    sharedConsumedForCache ??= [];
                                    sharedConsumedForCache.AddRange(phys.ConsumedReservedPages);
                                }
                                if (phys.ReservedExtentPages.Count > 0)
                                {
                                    // Subsequent ConsumedReservedPages in _pending consume from this statement's own
                                    // unpublished extent rather than any prior SharedSessionExtent / SharedRollbackExtent.
                                    break;
                                }
                            }
                        }
                        if (sharedConsumedForCache is { Count: > 0 })
                        {
                            if (SharedSessionExtent.HasActive(p.Cache))
                            {
                                if (!SharedSessionExtent.TryValidateAvailable(
                                    p.Cache,
                                    sharedConsumedForCache,
                                    out string? sharedSessionFailure,
                                    allowNonContiguous: AllowNonContiguousReserved(p.Cache)))
                                {
                                    AbandonPreparedPlans(preparedPlans, sharedSessionFailure ?? "shared session extent conflict");
                                    string detail = "shared session extent conflict: " + sharedSessionFailure;
                                    SettlePrivateFailureReceipt(attempt, detail, secondaryErrors);
                                    return (MutationOpen.Publication, detail);
                                }
                            }
                            else if (!SharedRollbackExtent.TryValidateAvailable(p.Cache, sharedConsumedForCache, out string? sharedFailure))
                            {
                                AbandonPreparedPlans(preparedPlans, sharedFailure ?? "shared pending rollback extent conflict");
                                string detail = "shared pending rollback extent conflict: " + sharedFailure;
                                SettlePrivateFailureReceipt(attempt, detail, secondaryErrors);
                                return (MutationOpen.Publication, detail);
                            }
                        }
                    }

                    Dictionary<ulong, PageRole> roles = [];
                    int changeCountForFile = 0;
                    for (int ci = 0; ci < _pending.Count; ci++)
                    {
                        if (_pending[ci].Physical is { } physical && ReferenceEquals(physical.File, p.Cache))
                        {
                            changeCountForFile++;
                            IReadOnlyList<PageEdit> edits = physical.Edits;
                            for (int ei = 0; ei < edits.Count; ei++)
                            {
                                PageEdit e = edits[ei];
                                roles[e.Page] = e.Role;
                            }
                        }
                    }
                    foreach (((PageCache sideCache, ulong sidePage), PageRole sideRole) in _sideEffectRoles)
                    {
                        if (ReferenceEquals(sideCache, p.Cache) && !roles.ContainsKey(sidePage))
                        {
                            roles[sidePage] = sideRole;
                        }
                    }

                    bool page0HadContentEdit = roles.ContainsKey(0UL);
                    PageBracket? bracket = null;
                    if (incrementPage0)
                    {
                        bool exclusive = IsExclusive(p.Cache);
                        bool secondary = IsSecondarySlot(p.Cache);
                        FieldRule counterRule = d.Header.CommitCounterFor(exclusive, secondary);
                        bool needCounterEdit = !p.Overlay.ContainsChangedPage(0UL);
                        if (!needCounterEdit && page0HadContentEdit)
                        {
                            using PagePin? cached0 = p.Cache.Pin(0, AdmissionClass.ReuseCandidate, cancellation).Pin;
                            using PagePin? overlay0 = new PageSource(p.Cache, p.Overlay).Pin(0).Pin;
                            needCounterEdit = cached0 is null || overlay0 is null
                                || counterRule.Read(overlay0.Bytes) == counterRule.Read(cached0.Bytes);
                        }
                        if (needCounterEdit)
                        {
                            EditResult p0Edit = p.Edit(0, new CommitCounterDelta(d, exclusive, secondary));
                            if (!p0Edit.Succeeded)
                            {
                                AbandonPreparedPlans(preparedPlans, p0Edit.Detail ?? "page 0 commit counter edit failed");
                                string detail = $"page 0 could not take the commit-counter revision: {p0Edit.Failure} {p0Edit.Detail}";
                                SettlePrivateFailureReceipt(attempt, detail, secondaryErrors);
                                return (MutationOpen.Publication, detail);
                            }
                        }
                        roles[0] = PageRole.NativeState;
                        if (!page0HadContentEdit)
                        {
                            bracket = new PageBracket(0, new PageSpan(counterRule.Offset, counterRule.Offset + d.Header.CommitCounterBracketBytes));
                        }
                    }

                    IReadOnlyCollection<ulong> pages = p.Overlay.ChangedPages;
                    if (publisher.Writable(p.Cache, pages, out string? leaseFailure) is not { } file)
                    {
                        AbandonPreparedPlans(preparedPlans, leaseFailure ?? "file lease failed");
                        string detail = "the file cannot be written: " + leaseFailure;
                        SettlePrivateFailureReceipt(attempt, detail, secondaryErrors);
                        return (MutationOpen.Publication, detail);
                    }
                    p.Cache.Identity ??= file.Identity;

                    if (Volatile.Read(ref _ownerGeneration) != attempt.OwnerGeneration)
                    {
                        AbandonPreparedPlans(preparedPlans, "Workspace/frame generation changed during writable lease acquisition.");
                        throw new InvalidOperationException("Workspace/frame generation changed during writable lease acquisition.");
                    }

                    ulong publishedExtent = p.Cache.KnownExtentPages;
                    foreach (ulong page in p.Overlay.ChangedPages)
                    {
                        if (page + 1UL > publishedExtent)
                        {
                            publishedExtent = page + 1UL;
                        }
                    }

                    PublicationStart start = p.Cache.BeginPublication(p.Overlay, retainBeforeImages: true);
                    if (start.Attempt is not { } pubAttempt)
                    {
                        AbandonPreparedPlans(preparedPlans, start.Failure ?? "publication could not start");
                        string detail = "the publication could not start: " + start.Failure;
                        SettlePrivateFailureReceipt(attempt, detail, secondaryErrors);
                        return (MutationOpen.Publication, detail);
                    }

                    PublicationOutcome prepOutcome = pubAttempt.PrepareToDetached(retainBeforeImages: true, cancellation);
                    if (!prepOutcome.Succeeded)
                    {
                        pubAttempt.Dispose();
                        AbandonPreparedPlans(preparedPlans, prepOutcome.Failure ?? "preparation failed");
                        string detail = $"the publication stopped before any native effect: {prepOutcome.Failure}";
                        SettlePrivateFailureReceipt(attempt, detail, secondaryErrors);
                        return (MutationOpen.Publication, detail);
                    }

                    retainedOldViewSerials.Add(p.Cache.PublishedSerial);
                    var pubOptions = new PublicationOptions
                    {
                        Policy = basePolicy,
                        Roles = roles,
                        Bracket = bracket,
                        Classify = classify,
                        Cancellation = cancellation,
                        RetainBeforeImages = true,
                    };
                    preparedPlans.Add(new PreparedParticipantPlan(p, file, pubAttempt, pubOptions, roles, publishedExtent, trackLazyBurst, changeCountForFile));
                }

                // Re-sort preparedPlans by FileIdentity in case Writable populated previously-null Cache.Identity.
                preparedPlans.Sort((a, b) => CompareParticipantIdentity(a.Participant.Cache, b.Participant.Cache));
                attempt.CompletedLogicalNodes.Add(ResolutionNodeKind.AdmissionHeld);
                attempt.CompletedLogicalNodes.Add(ResolutionNodeKind.Prepared);
                attempt.DeferredReleases.Reserve(attempt.DeferredReleases.Count + preparedPlans.Count);

                OnAfterPreparation?.Invoke(attempt);
                if (Volatile.Read(ref _ownerGeneration) != attempt.OwnerGeneration)
                {
                    AbandonPreparedPlans(preparedPlans, "Workspace/frame generation changed after preparation.");
                    throw new InvalidOperationException("Workspace/frame generation changed after preparation.");
                }
                if (attempt.CloseHandedOff || attempt.CancellationRequested || cancellation.IsCancellationRequested)
                {
                    AbandonPreparedPlans(preparedPlans, "cancelled before native write submission");
                    const string cancelDetail = "The resolution attempt was cancelled before any native effect.";
                    SettlePrivateFailureReceipt(attempt, cancelDetail, secondaryErrors);
                    return (MutationOpen.Publication, cancelDetail);
                }

                // Phase 2: Execute each participant's native program in stable FileIdentity order.
                for (int i = 0; i < preparedPlans.Count; i++)
                {
                    PreparedParticipantPlan plan = preparedPlans[i];
                    if (attempt.CloseHandedOff || attempt.CancellationRequested || cancellation.IsCancellationRequested)
                    {
                        if (i == 0)
                        {
                            AbandonPreparedPlans(preparedPlans, "cancelled before native write submission");
                            const string cancelDetail = "The resolution attempt was cancelled before any native effect.";
                            SettlePrivateFailureReceipt(attempt, cancelDetail, secondaryErrors);
                            return (MutationOpen.Publication, cancelDetail);
                        }
                        MarkRemainingUntouched(preparedPlans, i, participantStates, "cancelled before reaching this participant");
                        nextPlanIndex = preparedPlans.Count;
                        attempt.Participants.AddRange(participantStates);
                        attempt.CompletedLogicalNodes.Add(ResolutionNodeKind.NativeExecuted);
                        if (publishedViewSerials.Count > 0)
                        {
                            attempt.CompletedLogicalNodes.Add(ResolutionNodeKind.PublishViews);
                        }
                        attempt.Settled = true;
                        string partialCancelDetail = "The resolution attempt was cancelled or closed after earlier participant(s) completed.";
                        ReturnEvidence cancelRet = ExecuteReturnFrontier(attempt, secondaryErrors, out _);
                        attempt.Receipt = BuildAggregateReceipt(
                            attempt,
                            ResolutionLogicalOutcome.PartialFailure,
                            participantStates,
                            publishedViewSerials,
                            retainedOldViewSerials,
                            forceFlush,
                            cancelRet,
                            completedChanges,
                            partialCancelDetail,
                            secondaryErrors,
                            "Earlier participant(s) completed; remaining participant(s) remain private.");
                        LastResolutionReceipt = attempt.Receipt;
                        return (MutationOpen.Publication, partialCancelDetail);
                    }

                    PublicationOutcome writeOutcome;
                    try
                    {
                        writeOutcome = plan.Attempt.Write(plan.File, plan.Options);
                    }
                    catch (Exception ex)
                    {
                        writeOutcome = new PublicationOutcome(false, ex.Message);
                    }

                    NativeSurvivalEvidence survival = plan.Attempt.Program is { } prog
                        ? NativeSurvivalEvidence.FromProgram(prog, forceFlush)
                        : NativeSurvivalEvidence.Empty();

                    if (writeOutcome.Succeeded)
                    {
                        anyNativeEffectOrPublish = true;
                        List<Exception> pubReleaseErrors = [];
                        plan.Attempt.Publish(pubReleaseErrors);
                        foreach (Exception pubEx in pubReleaseErrors)
                        {
                            secondaryErrors.Add(pubEx.Message);
                        }
                        publishedViewSerials.Add(plan.Participant.Cache.PublishedSerial);
                        _publications.Add(new PublicationReceipt(plan.ChangeCount, plan.Attempt.Program!));
                        completedChanges += plan.ChangeCount;

                        NotifyPublishedAutoNumbers(plan.Participant.Cache, plan.Roles);
                        if (plan.PublishedExtent > plan.Participant.Cache.KnownExtentPages)
                        {
                            plan.Participant.Cache.NoteExtent(plan.PublishedExtent);
                        }
                        RecordBurst(plan.Participant.Cache, mode, plan.TrackLazyBurst, keepBurstWindow, isInsert: isInsert);
                        CompletePublishedParticipant(plan.Participant.Cache);
                        nextPlanIndex = i + 1;

                        participantStates.Add(new ParticipantResolutionState
                        {
                            Cache = plan.Participant.Cache,
                            Identity = plan.Participant.Cache.Identity ?? plan.File.Identity,
                            FileIncarnation = plan.File.Incarnation,
                            Outcome = ParticipantOutcomeKind.Completed,
                            Attempt = plan.Attempt,
                            Program = plan.Attempt.Program,
                            Survival = survival,
                            DomainRestricted = false,
                        });
                        continue;
                    }

                    // Stopped or failed on participant i:
                    if (plan.Attempt.Step == PublicationStep.NeedsResolution)
                    {
                        anyNativeEffectOrPublish = true;
                        nextPlanIndex = i + 1;
                        lock (_resolutionLatch)
                        {
                            _unresolved.Add(plan.Participant.Cache);
                            _unresolvedAttempts[plan.Participant.Cache] = plan.Attempt;
                            _participants.Remove(plan.Participant.Cache);
                        }
                        if (attempt.CloseHandedOff)
                        {
                            plan.Attempt.CloseHandedOff = true;
                            plan.Participant.Cache.CloseOrdinaryAdmission();
                        }

                        ParticipantOutcomeKind pKind = plan.Attempt.Outcome?.Kind switch
                        {
                            NativeOutcomeKind.Uncertain => ParticipantOutcomeKind.Uncertain,
                            NativeOutcomeKind.HandedOff => ParticipantOutcomeKind.HandedOff,
                            _ => ParticipantOutcomeKind.FailedAfterEffects,
                        };
                        participantStates.Add(new ParticipantResolutionState
                        {
                            Cache = plan.Participant.Cache,
                            Identity = plan.Participant.Cache.Identity ?? plan.File.Identity,
                            FileIncarnation = plan.File.Incarnation,
                            Outcome = pKind,
                            Attempt = plan.Attempt,
                            Program = plan.Attempt.Program,
                            Survival = survival,
                            DomainRestricted = true,
                            Failure = writeOutcome.Failure,
                        });
                        MarkRemainingUntouched(preparedPlans, i + 1, participantStates, "not reached because an earlier participant stopped after native effects");

                        ResolutionLogicalOutcome logicalOutcome = pKind == ParticipantOutcomeKind.HandedOff
                            ? ResolutionLogicalOutcome.HandedOff
                            : participantStates.Any(s => s.Outcome == ParticipantOutcomeKind.Completed)
                                ? ResolutionLogicalOutcome.PartialFailure
                                : pKind == ParticipantOutcomeKind.Uncertain
                                    ? ResolutionLogicalOutcome.Uncertain
                                    : ResolutionLogicalOutcome.PartialFailure;

                        attempt.Participants.AddRange(participantStates);
                        attempt.CompletedLogicalNodes.Add(ResolutionNodeKind.NativeExecuted);
                        if (publishedViewSerials.Count > 0)
                        {
                            attempt.CompletedLogicalNodes.Add(ResolutionNodeKind.PublishViews);
                        }
                        attempt.Transferred = true;
                        attempt.RequiredNextAction = pKind == ParticipantOutcomeKind.HandedOff
                            ? "Drive ResolveLiveRollback on the retained continuation."
                            : "Resolve restricted participant(s) via ResolveLiveRollback.";
                        _retainedUnresolvedAttempt = attempt;

                        string needsDetail = $"the publication stopped after a native effect and needs resolution (W-05/resolution-live-rollback): {writeOutcome.Failure}";
                        ReturnEvidence stopRet = ExecuteReturnFrontier(attempt, secondaryErrors, out string? stopRetErr);
                        if (stopRetErr is not null)
                        {
                            secondaryErrors.Add(stopRetErr);
                        }
                        attempt.Receipt = BuildAggregateReceipt(
                            attempt,
                            logicalOutcome,
                            participantStates,
                            publishedViewSerials,
                            retainedOldViewSerials,
                            forceFlush,
                            stopRet,
                            completedChanges,
                            needsDetail,
                            secondaryErrors,
                            attempt.RequiredNextAction);
                        LastResolutionReceipt = attempt.Receipt;
                        return (MutationOpen.Publication, needsDetail);
                    }

                    // Pre-effect failure on participant i (Step == Abandoned, 0 native effects on participant i).
                    plan.Attempt.Dispose();
                    participantStates.Add(new ParticipantResolutionState
                    {
                        Cache = plan.Participant.Cache,
                        Identity = plan.Participant.Cache.Identity ?? plan.File.Identity,
                        FileIncarnation = plan.File.Incarnation,
                        Outcome = ParticipantOutcomeKind.FailedBeforeEffects,
                        Attempt = plan.Attempt,
                        Program = plan.Attempt.Program,
                        Survival = survival,
                        DomainRestricted = false,
                        Failure = writeOutcome.Failure,
                    });
                    MarkRemainingUntouched(preparedPlans, i + 1, participantStates, "not reached because an earlier participant failed before native effects");

                    if (i == 0)
                    {
                        string preDetail = $"the publication stopped before any native effect: {writeOutcome.Failure}";
                        attempt.Participants.AddRange(participantStates);
                        SettlePrivateFailureReceipt(attempt, preDetail, secondaryErrors);
                        return (MutationOpen.Publication, preDetail);
                    }

                    // Participant 0..i-1 already completed and published! Keep their completed effects.
                    attempt.Participants.AddRange(participantStates);
                    attempt.CompletedLogicalNodes.Add(ResolutionNodeKind.NativeExecuted);
                    attempt.CompletedLogicalNodes.Add(ResolutionNodeKind.PublishViews);
                    attempt.Settled = true;
                    string partialDetail = $"participant {plan.Participant.Cache.Identity?.FileId ?? plan.File.Incarnation.ToString()} stopped before any native effect after earlier participant(s) completed: {writeOutcome.Failure}";
                    ReturnEvidence partialRet = ExecuteReturnFrontier(attempt, secondaryErrors, out _);
                    attempt.Receipt = BuildAggregateReceipt(
                        attempt,
                        ResolutionLogicalOutcome.PartialFailure,
                        participantStates,
                        publishedViewSerials,
                        retainedOldViewSerials,
                        forceFlush,
                        partialRet,
                        completedChanges,
                        partialDetail,
                        secondaryErrors,
                        "Earlier participant(s) completed; remaining participant(s) remain private.");
                    LastResolutionReceipt = attempt.Receipt;
                    return (MutationOpen.Publication, partialDetail);
                }

                attempt.CompletedLogicalNodes.Add(ResolutionNodeKind.NativeExecuted);
                attempt.CompletedLogicalNodes.Add(ResolutionNodeKind.PublishViews);
                if (forceFlush)
                {
                    attempt.CompletedLogicalNodes.Add(ResolutionNodeKind.RequestedFlush);
                }
            }

            // All participants (or 0-written-file pending set) succeeded.
            foreach (PageCache f in _locked)
            {
                ReleasePublished(f);
            }
            FinalizePendingObligations();
            _pending.Clear();
            _sideEffectRoles.Clear();
            ClearAcceptedIndex();
            ReleaseParticipants();
            attempt.CompletedLogicalNodes.Add(ResolutionNodeKind.ResolveFrames);

            // Success ordering (II-08 §19, II-09 §29, T-TXN-36, T-LOCK-65):
            // ViewAdmissionHold, publication gates, metadata latches, and locks are ALL released BEFORE draining
            // coordinator-level deferred interface/VARIANT releases.
            DrainDeferredQueueSafely(attempt.DeferredReleases, secondaryErrors);
            attempt.CompletedLogicalNodes.Add(ResolutionNodeKind.DeferredReleasesDrained);

            attempt.Participants.AddRange(participantStates);
            attempt.Settled = true;
            ReturnEvidence successRet = ExecuteReturnFrontier(attempt, secondaryErrors, out string? returnError);
            attempt.Receipt = BuildAggregateReceipt(
                attempt,
                ResolutionLogicalOutcome.Committed,
                participantStates,
                publishedViewSerials,
                retainedOldViewSerials,
                forceFlush,
                successRet,
                completedChanges,
                returnError,
                secondaryErrors,
                returnError is null ? null : "Publication succeeded; return delivery failed after commit survival.");
            LastResolutionReceipt = attempt.Receipt;
            return returnError is null ? (MutationOpen.None, null) : (MutationOpen.Publication, returnError);
        }
        catch (Exception ex)
        {
            if (!anyNativeEffectOrPublish)
            {
                AbandonPreparedPlans(preparedPlans, ex.Message);
                SettlePrivateFailureReceipt(attempt!, ex.Message, secondaryErrors);
                return (MutationOpen.Publication, ex.Message);
            }

            if (nextPlanIndex < preparedPlans.Count)
            {
                MarkRemainingUntouched(preparedPlans, nextPlanIndex, participantStates, ex.Message);
                nextPlanIndex = preparedPlans.Count;
            }
            if (attempt!.Participants.Count < participantStates.Count)
            {
                attempt.Participants.Clear();
                attempt.Participants.AddRange(participantStates);
            }
            bool partialFailure = participantStates.Any(s => s.Outcome != ParticipantOutcomeKind.Completed)
                || !attempt.CompletedLogicalNodes.Contains(ResolutionNodeKind.ResolveFrames);

            attempt.Settled = !attempt.Transferred;
            ReturnEvidence errRet = new()
            {
                ReturnPrepared = attempt.CompletedLogicalNodes.Contains(ResolutionNodeKind.ReturnPrepared),
                AdapterHandoff = attempt.CompletedLogicalNodes.Contains(ResolutionNodeKind.AdapterHandoff),
                CallerObservedReturn = false,
                ReturnPreparationError = !attempt.CompletedLogicalNodes.Contains(ResolutionNodeKind.ReturnPrepared) ? ex.Message : null,
                AdapterHandoffError = attempt.CompletedLogicalNodes.Contains(ResolutionNodeKind.ReturnPrepared) ? ex.Message : null,
            };
            attempt.Receipt = BuildAggregateReceipt(
                attempt,
                partialFailure ? ResolutionLogicalOutcome.PartialFailure : ResolutionLogicalOutcome.Committed,
                participantStates,
                publishedViewSerials,
                retainedOldViewSerials,
                forceFlush,
                errRet,
                completedChanges,
                ex.Message,
                secondaryErrors,
                "Preserved completed transitions despite post-transition error.");
            LastResolutionReceipt = attempt.Receipt;
            return (MutationOpen.Publication, ex.Message);
        }
        finally
        {
            bool runDeferredClose = false;
            ProgramPolicy? deferredRollbackPolicy = null;
            lock (_resolutionLatch)
            {
                _activeCachesSnapshot.Clear();
                if (ReferenceEquals(_activeResolutionAttempt, attempt))
                {
                    _activeResolutionAttempt = null;
                    _activeCallerThreadId = 0;
                    _resolutionIdle.Set();
                }
                if (_reentrantCloseDeferred)
                {
                    _reentrantCloseDeferred = false;
                    runDeferredClose = true;
                    deferredRollbackPolicy = _deferredCloseRollbackPolicy;
                    if (!_closeAttemptClaimed)
                    {
                        _closeAttemptClaimed = true;
                        _closeDone.Reset();
                    }
                }
            }
            if (runDeferredClose)
            {
                try
                {
                    if (_unresolvedAttempts.Count > 0)
                    {
                        ResolveLiveRollback(policy: deferredRollbackPolicy, cancellation: CancellationToken.None);
                    }
                    CloseLocalState();
                }
                finally
                {
                    lock (_resolutionLatch)
                    {
                        _closeAttemptClaimed = false;
                        _deferredCloseRollbackPolicy = null;
                    }
                    _closeDone.Set();
                }
            }
        }
    }

    private int CompareParticipantIdentity(PageCache a, PageCache b)
    {
        int cmp = StringComparer.Ordinal.Compare(a.Identity?.VolumeSerial ?? string.Empty, b.Identity?.VolumeSerial ?? string.Empty);
        if (cmp != 0)
        {
            return cmp;
        }
        cmp = StringComparer.Ordinal.Compare(a.Identity?.FileId ?? string.Empty, b.Identity?.FileId ?? string.Empty);
        if (cmp != 0)
        {
            return cmp;
        }
        cmp = StringComparer.Ordinal.Compare(a.Identity?.IdentityKind ?? string.Empty, b.Identity?.IdentityKind ?? string.Empty);
        if (cmp != 0)
        {
            return cmp;
        }
        cmp = a.FileIncarnation.CompareTo(b.FileIncarnation);
        if (cmp != 0)
        {
            return cmp;
        }
        return _participantOrder.GetValueOrDefault(a).CompareTo(_participantOrder.GetValueOrDefault(b));
    }

    private static void AbandonPreparedPlans(List<PreparedParticipantPlan> plans, string reason)
    {
        for (int i = 0; i < plans.Count; i++)
        {
            PublicationAttempt pa = plans[i].Attempt;
            if (pa.Step == PublicationStep.Detached)
            {
                plans[i].Participant.Cache.AbandonDetachedBeforeEffects(pa, reason);
            }
            else
            {
                pa.Dispose();
            }
        }
    }

    private static void MarkRemainingUntouched(
        List<PreparedParticipantPlan> plans,
        int startIndex,
        List<ParticipantResolutionState> states,
        string reason)
    {
        for (int j = startIndex; j < plans.Count; j++)
        {
            PreparedParticipantPlan rem = plans[j];
            if (rem.Attempt.Step == PublicationStep.Detached)
            {
                rem.Participant.Cache.AbandonDetachedBeforeEffects(rem.Attempt, reason);
            }
            else
            {
                rem.Attempt.Dispose();
            }
            states.Add(new ParticipantResolutionState
            {
                Cache = rem.Participant.Cache,
                Identity = rem.Participant.Cache.Identity ?? rem.File.Identity,
                FileIncarnation = rem.File.Incarnation,
                Outcome = ParticipantOutcomeKind.Untouched,
                Attempt = rem.Attempt,
                Survival = NativeSurvivalEvidence.Empty(),
                DomainRestricted = false,
                Failure = reason,
            });
        }
    }

    private void SettlePrivateFailureReceipt(ResolutionAttempt attempt, string error, List<string> secondaryErrors)
    {
        attempt.DeferredReleases.Clear();
        attempt.Settled = true;
        attempt.Receipt = new ResolutionReceipt
        {
            WorkspaceIncarnation = WorkspaceIncarnation,
            ResolutionSerial = attempt.ResolutionSerial,
            FrameId = attempt.FrameId,
            LogicalScopeOutcome = ResolutionLogicalOutcome.PrivateFailure,
            Participants = [.. attempt.Participants],
            CompletedLogicalNodes = [.. attempt.CompletedLogicalNodes],
            NativeSurvivalEvidence = NativeSurvivalEvidence.Empty(),
            ForceRequested = attempt.RequestedForceIntent,
            Return = new ReturnEvidence(),
            CompletedChangeCount = 0,
            ResultingDepth = _frames.Count,
            PrimaryError = error,
            OrderedSecondaryErrors = secondaryErrors,
            PermittedContinuation = "Private claim settled before any native effect; no admission restriction retained.",
        };
        LastResolutionReceipt = attempt.Receipt;
    }

    private ResolutionReceipt BuildAggregateReceipt(
        ResolutionAttempt attempt,
        ResolutionLogicalOutcome logicalOutcome,
        List<ParticipantResolutionState> participants,
        List<ulong> publishedViewSerials,
        List<ulong> retainedOldViewSerials,
        bool forceRequested,
        ReturnEvidence returnEvidence,
        int completedChanges,
        string? primaryError,
        List<string> secondaryErrors,
        string? permittedContinuation,
        bool isRollback = false)
    {
        bool anyEffects = participants.Any(p => p.Survival.HasNativeEffects);
        bool anyUncertain = participants.Any(p => p.Survival.HasUncertainEffects);
        bool allTransfers = participants.Count > 0 && participants.All(p => p.Outcome == ParticipantOutcomeKind.Completed && p.Survival.CompletedAllTransfers);
        bool allFlushCompleted = forceRequested && participants.Count > 0 && participants.All(p => p.Survival.RequiredFlushCompleted);
        bool anyFlushFailed = participants.Any(p => p.Survival.RequiredFlushFailed);
        List<int> completedFlushes = [];
        List<PageEffectOutcome> pageOutcomes = [];
        int? lastFlushErr = null;
        foreach (ParticipantResolutionState p in participants)
        {
            completedFlushes.AddRange(p.Survival.CompletedFlushes);
            pageOutcomes.AddRange(p.Survival.PageOutcomes);
            if (p.Survival.LastFlushError is { } err)
            {
                lastFlushErr = err;
            }
        }
        var aggSurvival = new NativeSurvivalEvidence
        {
            HasNativeEffects = anyEffects,
            HasUncertainEffects = anyUncertain,
            CompletedAllTransfers = allTransfers,
            RequiredFlushRequested = forceRequested,
            RequiredFlushCompleted = allFlushCompleted,
            RequiredFlushFailed = anyFlushFailed,
            AdapterContract = forceRequested ? "FlushFileBuffers" : "BufferedIo",
            CompletedFlushes = completedFlushes,
            PageOutcomes = pageOutcomes,
            LastFlushError = lastFlushErr,
        };
        return new ResolutionReceipt
        {
            WorkspaceIncarnation = WorkspaceIncarnation,
            ResolutionSerial = attempt.ResolutionSerial,
            FrameId = attempt.FrameId,
            LogicalScopeOutcome = logicalOutcome,
            Participants = [.. participants],
            PublishedViewSerials = [.. publishedViewSerials],
            RetainedOldViewSerials = [.. retainedOldViewSerials],
            CompletedLogicalNodes = [.. attempt.CompletedLogicalNodes],
            NativeSurvivalEvidence = aggSurvival,
            ForceRequested = forceRequested,
            ForceSucceeded = forceRequested ? allFlushCompleted && !anyFlushFailed : null,
            Return = returnEvidence,
            CompletedChangeCount = completedChanges,
            ResultingDepth = _frames.Count,
            PrimaryError = primaryError,
            OrderedSecondaryErrors = [.. secondaryErrors],
            PermittedContinuation = permittedContinuation,
            IsRollback = isRollback,
        };
    }

    private void CompletePublishedParticipant(PageCache cache)
    {
        ReleasePublished(cache);
        // Apply physical obligations in forward chronological order so an earlier row's ReservedExtentPages /
        // ReleasedAtClose is registered before a later row's ConsumedReservedPages removes consumed pages from
        // _sessionReservedExtent and _releaseAtClose (evidence/r-enc-link/update-pwd-accdb, update-pwd-mdb).
        for (int ci = 0; ci < _pending.Count; ci++)
        {
            AcceptedRowChange change = _pending[ci];
            if (change.Physical is { } physical && ReferenceEquals(physical.File, cache))
            {
                ApplyPublishedPhysicalObligations(physical);
            }
        }
        for (int ci = _pending.Count - 1; ci >= 0; ci--)
        {
            AcceptedRowChange change = _pending[ci];
            if (change.Physical is { } physical && ReferenceEquals(physical.File, cache))
            {
                IndexRemoved(change);
                _pending.RemoveAt(ci);
            }
        }
        if (_pendingCloseCommit.Remove(cache))
        {
            _allocatedGlobalMap.Add(cache);
        }
        if (_pendingGroup2AllocatedPages.Remove(cache, out List<uint>? allocPages))
        {
            if (_releaseAtClose.TryGetValue(cache, out List<uint>? closePages))
            {
                for (int ai = 0; ai < allocPages.Count; ai++)
                {
                    closePages.Remove(allocPages[ai]);
                }
                if (closePages.Count == 0)
                {
                    _releaseAtClose.Remove(cache);
                }
            }
            if (_rollbackExtentPending.Contains(cache) && !_jet4MdbRollbackPending.Contains(cache))
            {
                SharedRollbackExtent.ActivateAfterGroup2(cache);
            }
        }
        if (_stagedCommitRemovals.Remove(cache, out StagedCommitRemovals? staged))
        {
            if (staged.RemoveRolledBackPages)
            {
                _pendingRolledBackPages.Remove(cache);
                _pendingTxnDdlReservedGap.Remove(cache);
            }
            if (staged.CarryKeys is { Count: > 0 } carryKeys)
            {
                for (int ki = 0; ki < carryKeys.Count; ki++)
                {
                    _pendingDdlRollbackRowCountDeltas.Remove(carryKeys[ki]);
                    _pendingDdlRollbackUniqueEntryCounts.Remove(carryKeys[ki]);
                }
            }
            if (staged.DeferredCloseEdits is { Count: > 0 } foldedCloseEdits
                && _deferredCloseEdits.TryGetValue(cache, out List<PageEdit>? remainingCloseEdits))
            {
                for (int fi = 0; fi < foldedCloseEdits.Count; fi++)
                {
                    remainingCloseEdits.Remove(foldedCloseEdits[fi]);
                }
                if (remainingCloseEdits.Count == 0)
                {
                    _deferredCloseEdits.Remove(cache);
                    _splitDeferredCloseEdits.Remove(cache);
                    _ordinalPositionDeferredClose.Remove(cache);
                }
            }
            if (staged.ReservedExtentUnusedPages is { Count: > 0 } unusedPages)
            {
                _reservedExtent.Add(cache);
                _reusableExtentSession.Add(cache);
                _sessionReservedExtent[cache] = [.. unusedPages];
                SharedSessionExtent.Set(cache, unusedPages);
                if (!_releaseAtClose.TryGetValue(cache, out List<uint>? relList))
                {
                    _releaseAtClose[cache] = relList = [];
                }
                for (int ui = 0; ui < unusedPages.Count; ui++)
                {
                    uint pg = unusedPages[ui];
                    if (!relList.Contains(pg))
                    {
                        relList.Add(pg);
                    }
                }
            }
        }
        foreach ((PageCache Cache, ulong Page) key in _sideEffectRoles.Keys.Where(k => ReferenceEquals(k.Cache, cache)).ToArray())
        {
            _sideEffectRoles.Remove(key);
        }
        if (_participants.Remove(cache, out FileParticipant? participant))
        {
            participant.Dispose();
        }
    }

    private int _allocatedPageTrackingDepth;
    private List<(PageCache File, uint Page)>? _trackedAllocatedPages;

    /// <summary>Begin tracking pages newly allocated by published changes (Wave 17B).</summary>
    public int BeginAllocatedPageTracking()
    {
        _allocatedPageTrackingDepth++;
        return _trackedAllocatedPages?.Count ?? 0;
    }

    /// <summary>End a tracking scope started by <see cref="BeginAllocatedPageTracking"/> and optionally return pages newly allocated for <paramref name="cache"/>.</summary>
    public HashSet<ulong>? EndAllocatedPageTracking(PageCache cache, int startIndex, bool collect)
    {
        HashSet<ulong>? result = null;
        if (collect && _trackedAllocatedPages is { Count: > 0 } list && startIndex < list.Count)
        {
            for (int i = startIndex; i < list.Count; i++)
            {
                if (ReferenceEquals(list[i].File, cache))
                {
                    (result ??= []).Add(list[i].Page);
                }
            }
        }
        if (_allocatedPageTrackingDepth > 0)
        {
            _allocatedPageTrackingDepth--;
            if (_allocatedPageTrackingDepth == 0)
            {
                _trackedAllocatedPages?.Clear();
            }
        }
        return result;
    }

    private void ApplyPublishedPhysicalObligations(PhysicalChange physical)
    {
        if (_allocatedPageTrackingDepth > 0)
        {
            if (physical.AllocatedGlobalMapPages.Count > 0)
            {
                _trackedAllocatedPages ??= [];
                for (int i = 0; i < physical.AllocatedGlobalMapPages.Count; i++)
                {
                    _trackedAllocatedPages.Add((physical.File, physical.AllocatedGlobalMapPages[i]));
                }
            }
            if (physical.ConsumedReservedPages.Count > 0)
            {
                _trackedAllocatedPages ??= [];
                for (int i = 0; i < physical.ConsumedReservedPages.Count; i++)
                {
                    _trackedAllocatedPages.Add((physical.File, physical.ConsumedReservedPages[i]));
                }
            }
        }
        if (AllocatesGlobalMapPage(physical))
        {
            _allocatedGlobalMap.Add(physical.File);
        }
        if (physical.ConsumedReservedPages.Count > 0)
        {
            SharedSessionExtent.Consume(physical.File, physical.ConsumedReservedPages);
            SharedRollbackExtent.Consume(physical.File, physical.ConsumedReservedPages);
            if (_sessionReservedExtent.TryGetValue(physical.File, out List<uint>? reservedPool))
            {
                for (int ci2 = 0; ci2 < physical.ConsumedReservedPages.Count; ci2++)
                {
                    reservedPool.Remove(physical.ConsumedReservedPages[ci2]);
                }
                if (reservedPool.Count == 0)
                {
                    _sessionReservedExtent.Remove(physical.File);
                }
            }
            if (_releaseAtClose.TryGetValue(physical.File, out List<uint>? pendingClose))
            {
                for (int ci2 = 0; ci2 < physical.ConsumedReservedPages.Count; ci2++)
                {
                    pendingClose.Remove(physical.ConsumedReservedPages[ci2]);
                }
                if (pendingClose.Count == 0)
                {
                    _releaseAtClose.Remove(physical.File);
                }
            }
            if (_pending3022SplitHoles.TryGetValue(physical.File, out List<uint>? pending3022))
            {
                for (int ci2 = 0; ci2 < physical.ConsumedReservedPages.Count; ci2++)
                {
                    pending3022.Remove(physical.ConsumedReservedPages[ci2]);
                }
                if (pending3022.Count == 0)
                {
                    _pending3022SplitHoles.Remove(physical.File);
                }
            }
        }
        if (physical.AllocatedNextExtent && _pending3022SplitHoles.TryGetValue(physical.File, out List<uint>? refilled3022))
        {
            // When TryAllocateNextExtent refills from Page 1, the first free interior hole (firstFree) is handed out
            // directly without appearing in ReservedExtentPages or ConsumedReservedPages; drop any hole not carried
            // forward in ReservedExtentPages so _pending3022SplitHoles empties once all 3022 holes are consumed.
            for (int hi = refilled3022.Count - 1; hi >= 0; hi--)
            {
                if (!physical.ReservedExtentPages.Contains(refilled3022[hi]))
                {
                    refilled3022.RemoveAt(hi);
                }
            }
            if (refilled3022.Count == 0)
            {
                _pending3022SplitHoles.Remove(physical.File);
            }
        }
        if (physical.HasReservedExtent || physical.ReservedExtentPages.Count > 0)
        {
            _reservedExtent.Add(physical.File);
        }
        if (physical.ReservedExtentPages.Count > 0 || physical.AllocatedNextExtent)
        {
            _reusableExtentSession.Add(physical.File);
        }
        if (physical.ReservedExtentPages.Count > 0)
        {
            _sessionReservedExtent[physical.File] = [.. physical.ReservedExtentPages];
            SharedSessionExtent.Set(physical.File, physical.ReservedExtentPages);
        }
        if (physical.ReleasedFromPendingClose.Count > 0 && _releaseAtClose.TryGetValue(physical.File, out List<uint>? existingClose))
        {
            for (int ri = 0; ri < physical.ReleasedFromPendingClose.Count; ri++)
            {
                existingClose.Remove(physical.ReleasedFromPendingClose[ri]);
            }
            if (existingClose.Count == 0)
            {
                _releaseAtClose.Remove(physical.File);
            }
        }
        if (physical.ReplacesPendingRetiredChain)
        {
            if (physical.NextPendingRetiredChainPages.Count == 0)
            {
                _pendingRetiredChainPages.Remove(physical.File);
            }
            else
            {
                _pendingRetiredChainPages[physical.File] = [.. physical.NextPendingRetiredChainPages];
            }
        }
        IReadOnlyList<uint> releasedAtClose = physical.ReleasedAtClose;
        if (releasedAtClose.Count > 0)
        {
            SharedSessionExtent.UnmarkConsumed(physical.File, releasedAtClose);
            if (!_releaseAtClose.TryGetValue(physical.File, out List<uint>? pages))
            {
                _releaseAtClose[physical.File] = pages = [];
            }
            var seen = new PageDedupSet(pages);
            for (int ri = 0; ri < releasedAtClose.Count; ri++)
            {
                uint page = releasedAtClose[ri];
                if (seen.Add(page))
                {
                    pages.Add(page);
                }
            }
        }
    }

    private void FinalizePendingObligations()
    {
        for (int ci = 0; ci < _pending.Count; ci++)
        {
            if (_pending[ci].Physical is { } physical)
            {
                ApplyPublishedPhysicalObligations(physical);
            }
        }
        if (_pendingCloseCommit.Count > 0)
        {
            _allocatedGlobalMap.UnionWith(_pendingCloseCommit);
            _pendingCloseCommit.Clear();
        }
        if (_pendingGroup2AllocatedPages.Count > 0)
        {
            foreach ((PageCache g2Cache, List<uint> allocPages) in _pendingGroup2AllocatedPages)
            {
                if (_releaseAtClose.TryGetValue(g2Cache, out List<uint>? closePages))
                {
                    for (int ai = 0; ai < allocPages.Count; ai++)
                    {
                        closePages.Remove(allocPages[ai]);
                    }
                    if (closePages.Count == 0)
                    {
                        _releaseAtClose.Remove(g2Cache);
                    }
                }
                if (_rollbackExtentPending.Contains(g2Cache) && !_jet4MdbRollbackPending.Contains(g2Cache))
                {
                    SharedRollbackExtent.ActivateAfterGroup2(g2Cache);
                }
            }
            _pendingGroup2AllocatedPages.Clear();
        }
    }

    /// <summary>
    /// Compile and run forward live rollback for all unresolved participant domains (or a specific <paramref name="targetCache"/>)
    /// from settled <see cref="ProgramProgress"/> receipts (II-08 §§16–17; T-TXN-31, T-TXN-34). On clean completion,
    /// lifts <see cref="PublicationStep.NeedsResolution"/> and releases locks/restrictions so subsequent transactions
    /// proceed cleanly. On rollback failure/uncertainty, retains <see cref="PublicationStep.NeedsResolution"/> and returns
    /// the rollback's own <see cref="ResolutionReceipt"/>.
    /// </summary>
    public ResolutionReceipt ResolveLiveRollback(
        ProgramPolicy? policy = null,
        CancellationClassifier? classify = null,
        CancellationToken cancellation = default) =>
        ResolveLiveRollbackCore(targetCache: null, overrideFile: null, policy, classify, cancellation);

    public ResolutionReceipt ResolveLiveRollback(
        PageCache targetCache,
        IPositionedFile? overrideFile = null,
        ProgramPolicy? policy = null,
        CancellationClassifier? classify = null,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(targetCache);
        return ResolveLiveRollbackCore(targetCache, overrideFile, policy, classify, cancellation);
    }

    private ResolutionReceipt ResolveLiveRollbackCore(
        PageCache? targetCache,
        IPositionedFile? overrideFile,
        ProgramPolicy? policy,
        CancellationClassifier? classify,
        CancellationToken cancellation)
    {
        ulong serial;
        long gen;
        List<PageCache> targets;
        ResolutionAttempt rbAttempt;
        lock (_resolutionLatch)
        {
            if (_activeResolutionAttempt is not null)
            {
                return new ResolutionReceipt
                {
                    WorkspaceIncarnation = WorkspaceIncarnation,
                    ResolutionSerial = _nextResolutionSerial,
                    FrameId = _retainedUnresolvedAttempt?.FrameId,
                    LogicalScopeOutcome = ResolutionLogicalOutcome.RollbackFailed,
                    Participants = [],
                    CompletedLogicalNodes = [],
                    NativeSurvivalEvidence = NativeSurvivalEvidence.Empty(),
                    ForceRequested = policy?.FinalFlush ?? false,
                    Return = new ReturnEvidence(),
                    ResultingDepth = _frames.Count,
                    PrimaryError = "Another resolution attempt is already active on this Workspace.",
                    IsRollback = true,
                };
            }
            serial = ++_nextResolutionSerial;
            gen = Volatile.Read(ref _ownerGeneration);
            rbAttempt = new ResolutionAttempt(
                WorkspaceIncarnation,
                _retainedUnresolvedAttempt?.FrameId,
                serial,
                gen,
                policy?.Name ?? "LIVE-ROLLBACK",
                "Local",
                policy?.FinalFlush ?? false)
            {
                Claimed = true,
            };
            _activeResolutionAttempt = rbAttempt;
            _activeCallerThreadId = Environment.CurrentManagedThreadId;
            _resolutionIdle.Reset();
            rbAttempt.CompletedLogicalNodes.Add(ResolutionNodeKind.Claimed);
            targets = targetCache is not null
                ? (_unresolved.Contains(targetCache) ? [targetCache] : [])
                : [.. _unresolved
                    .OrderBy(c => c.Identity?.VolumeSerial ?? string.Empty, StringComparer.Ordinal)
                    .ThenBy(c => c.Identity?.FileId ?? string.Empty, StringComparer.Ordinal)
                    .ThenBy(c => c.Identity?.IdentityKind ?? string.Empty, StringComparer.Ordinal)
                    .ThenBy(c => c.FileIncarnation)
                    .ThenBy(c => _participantOrder.GetValueOrDefault(c))];
        }

        try
        {
            if (targets.Count == 0)
            {
                rbAttempt.Settled = true;
                var emptyReceipt = new ResolutionReceipt
                {
                    WorkspaceIncarnation = WorkspaceIncarnation,
                    ResolutionSerial = serial,
                    LogicalScopeOutcome = ResolutionLogicalOutcome.RolledBack,
                    Participants = [],
                    CompletedLogicalNodes = [.. rbAttempt.CompletedLogicalNodes],
                    NativeSurvivalEvidence = NativeSurvivalEvidence.Empty(),
                    Return = new ReturnEvidence { ReturnPrepared = true, AdapterHandoff = true },
                    ResultingDepth = _frames.Count,
                    IsRollback = true,
                };
                LastRollbackReceipt = emptyReceipt;
                return emptyReceipt;
            }

            List<ParticipantResolutionState> states = [];
            List<string> errors = [];
            bool anyFailed = false;
            bool anyUncertain = false;

            foreach (PageCache cache in targets)
            {
                PublicationAttempt? unresolvedAttempt;
                lock (_resolutionLatch)
                {
                    _unresolvedAttempts.TryGetValue(cache, out unresolvedAttempt);
                }
                if (unresolvedAttempt is null)
                {
                    anyFailed = true;
                    string missingMsg = "Unresolved cache has no retained PublicationAttempt owner.";
                    errors.Add(missingMsg);
                    states.Add(new ParticipantResolutionState
                    {
                        Cache = cache,
                        Identity = cache.Identity,
                        FileIncarnation = cache.FileIncarnation,
                        Outcome = ParticipantOutcomeKind.RollbackFailed,
                        DomainRestricted = true,
                        Failure = missingMsg,
                    });
                    continue;
                }

                IPositionedFile? file = overrideFile;
                if (file is null)
                {
                    if (Publisher is null)
                    {
                        anyFailed = true;
                        const string noPub = "Live rollback requires a Publisher or explicit IPositionedFile.";
                        errors.Add(noPub);
                        states.Add(new ParticipantResolutionState
                        {
                            Cache = cache,
                            Identity = cache.Identity,
                            FileIncarnation = cache.FileIncarnation,
                            Outcome = ParticipantOutcomeKind.RollbackFailed,
                            Attempt = unresolvedAttempt,
                            DomainRestricted = true,
                            Failure = noPub,
                        });
                        continue;
                    }
                    if (Publisher.Writable(cache, unresolvedAttempt.PageNumbers.ToArray(), out string? leaseFail) is not { } writable)
                    {
                        anyFailed = true;
                        string msg = "Writable lease unavailable for live rollback: " + leaseFail;
                        errors.Add(msg);
                        states.Add(new ParticipantResolutionState
                        {
                            Cache = cache,
                            Identity = cache.Identity,
                            FileIncarnation = cache.FileIncarnation,
                            Outcome = ParticipantOutcomeKind.RollbackFailed,
                            Attempt = unresolvedAttempt,
                            DomainRestricted = true,
                            Failure = msg,
                        });
                        continue;
                    }
                    file = writable;
                }

                rbAttempt.CompletedLogicalNodes.Add(ResolutionNodeKind.RollbackCompiled);
                NativeProgram? priorRbProg = unresolvedAttempt.LatestRollbackProgram;
                NativeOutcome? priorRbOutcome = unresolvedAttempt.LatestRollbackOutcome;
                PublicationOutcome rbOutcome = cache.ResolveLiveRollback(unresolvedAttempt, file, policy, classify, cancellation);
                if (unresolvedAttempt.LatestRollbackOutcome is not null
                    && (!ReferenceEquals(unresolvedAttempt.LatestRollbackOutcome, priorRbOutcome)
                        || !ReferenceEquals(unresolvedAttempt.LatestRollbackProgram, priorRbProg)))
                {
                    rbAttempt.CompletedLogicalNodes.Add(ResolutionNodeKind.RollbackExecuted);
                }

                NativeSurvivalEvidence survival = unresolvedAttempt.LatestRollbackProgram is { } rbProg
                    ? NativeSurvivalEvidence.FromProgram(rbProg, policy?.FinalFlush ?? false)
                    : NativeSurvivalEvidence.Empty();

                if (rbOutcome.Succeeded)
                {
                    lock (_resolutionLatch)
                    {
                        _unresolved.Remove(cache);
                        _unresolvedAttempts.Remove(cache);
                    }
                    ReleasePublished(cache);
                    cache.Locks.ReleaseAll(Locker, LockLifetime.Transaction);
                    for (int ci = _pending.Count - 1; ci >= 0; ci--)
                    {
                        if (ReferenceEquals(_pending[ci].Physical?.File, cache))
                        {
                            IndexRemoved(_pending[ci]);
                            _pending.RemoveAt(ci);
                        }
                    }
                    foreach ((PageCache Cache, ulong Page) key in _sideEffectRoles.Keys.Where(k => ReferenceEquals(k.Cache, cache)).ToArray())
                    {
                        _sideEffectRoles.Remove(key);
                    }
                    _stagedCommitRemovals.Remove(cache);
                    unresolvedAttempt.Overlay.Dispose();
                    states.Add(new ParticipantResolutionState
                    {
                        Cache = cache,
                        Identity = cache.Identity ?? file.Identity,
                        FileIncarnation = file.Incarnation,
                        Outcome = ParticipantOutcomeKind.RolledBack,
                        Attempt = unresolvedAttempt,
                        Program = unresolvedAttempt.LatestRollbackProgram,
                        Survival = survival,
                        DomainRestricted = false,
                    });
                }
                else
                {
                    anyFailed = true;
                    if (survival.HasUncertainEffects || unresolvedAttempt.LatestRollbackOutcome?.Kind == NativeOutcomeKind.Uncertain)
                    {
                        anyUncertain = true;
                    }
                    errors.Add(rbOutcome.Failure ?? "Live rollback failed.");
                    states.Add(new ParticipantResolutionState
                    {
                        Cache = cache,
                        Identity = cache.Identity ?? file.Identity,
                        FileIncarnation = file.Incarnation,
                        Outcome = ParticipantOutcomeKind.RollbackFailed,
                        Attempt = unresolvedAttempt,
                        Program = unresolvedAttempt.LatestRollbackProgram,
                        Survival = survival,
                        DomainRestricted = true,
                        Failure = rbOutcome.Failure,
                    });
                }
            }

            if (_unresolvedAttempts.Count == 0)
            {
                _retainedUnresolvedAttempt = null;
            }

            rbAttempt.Participants.AddRange(states);
            rbAttempt.Settled = !anyFailed;
            rbAttempt.Transferred = anyFailed;
            ReturnEvidence ret = ExecuteReturnFrontier(rbAttempt, errors, out string? retErr);
            if (retErr is not null)
            {
                errors.Add(retErr);
            }

            ResolutionLogicalOutcome outcomeKind = !anyFailed
                ? ResolutionLogicalOutcome.RolledBack
                : anyUncertain
                    ? ResolutionLogicalOutcome.Uncertain
                    : ResolutionLogicalOutcome.RollbackFailed;

            string? primary = errors.Count > 0 ? errors[0] : null;
            IReadOnlyList<string> secondary = errors.Count > 1 ? errors[1..] : [];

            ResolutionReceipt receipt = BuildAggregateReceipt(
                rbAttempt,
                outcomeKind,
                states,
                publishedViewSerials: [],
                retainedOldViewSerials: [],
                policy?.FinalFlush ?? false,
                ret,
                completedChanges: 0,
                primary,
                [.. secondary],
                anyFailed ? "NeedsResolution retained with rollback receipt; retry ResolveLiveRollback or inspect." : null,
                isRollback: true);

            rbAttempt.Receipt = receipt;
            LastRollbackReceipt = receipt;
            return receipt;
        }
        finally
        {
            ReleaseActiveResolutionSlot(rbAttempt);
        }
    }

    /// <summary>
    /// Rollback of the current level; without a level 3034. Its accepted changes are dropped and their tickets stay
    /// consumed. A pending Edit or AddNew of this Workspace's recordsets is dropped by the outermost Rollback (TXN-CLOSE:
    /// EditMode 0, Update then 3020); at an inner level that is not recorded and is named.
    /// <list type="bullet">
    /// <item><b>Outermost Rollback</b>: writes the AutoNumber the level consumed when the file does not hold it yet
    /// (RowCount and index counts unchanged): for unit increment on ACCDB both on an existing page (+1 on page 0, no
    /// page 1 or Close commit: <c>evidence/r-q27-autonumber-txn/ins-one-existing-txn-rb</c>,
    /// <c>ins-four-existing-txn-rb</c>, <c>rs-addnew-txn-rb-existing</c>) and when the level took a new page (with page
    /// 1 unchanged, +1 on Rollback and +1 at Close: <c>evidence/r-q18-statements/ins-clean-fail-txn-rollback</c>,
    /// <c>evidence/r-q27-autonumber-txn/rs-addnew-txn-rb-newpage</c>, <c>ins-dup-plain-txn-rb</c>,
    /// <c>ins-nested-inner-rb-outer-rb</c>); for a positive non-1 increment on ACCDB SQL INSERT taking a new page
    /// (<c>ins-txn-rb-counter-100-5</c>, +2); and for unit increment on Jet 4 MDB taking a new page
    /// (<c>ins-txn-rb-mdb</c>, +2). Unrecorded non-1 increment cases (negative increment, existing page, recordset
    /// AddNew, MDB, nested level, explicit value) refuse before acting (<see cref="MutationOpen.AutoNumberIncrement"/>).
    /// Other unrecorded unit-increment cases (reseed, inner Rollback at depth &gt;= 3, MDB existing page, explicit
    /// value, several files) succeed and write nothing, keeping the in-memory counter consumed.</item>
    /// <item><b>2-level inner Rollback</b> (<c>ins-nested-inner-rb-outer-commit</c>,
    /// <c>ins-nested-existing-inner-rb-outer-commit</c>, <c>ins-nested-inner-rb-outer-rb</c>): drops level 2's row and
    /// index edits, carries the TableDef counters level 2 reached into level 1's overlay (and page 1 when a new page was
    /// taken) so an outer CommitTrans writes those counters (+2 new page, +1 existing page) while an outer Rollback
    /// discards them and writes only the consumed AutoNumber (+2 new page, +1 existing page).</item>
    /// </list>
    /// The level a SQL statement opened for itself is always rolled back (<see cref="RollbackStatementFrame"/>).
    /// </summary>
    public ResolutionOutcome Rollback()
    {
        if (_frames.Count == 0)
        {
            return new ResolutionOutcome(new MutationError(MutationError.NoTransaction, MutationErrorSource.Workspace));
        }
        if (_frames[^1].FlushedTableDefOnPeerConflict)
        {
            ExplicitFrame conflictFrame = _frames[^1];
            bool recordedPostConflictRollback = _frames.Count == 1
                && _statement is null
                && !conflictFrame.HasAnySchemaChanges
                && conflictFrame.ConsumedAutoNumbers is not { Count: > 0 }
                && conflictFrame.RolledBackNonAutoCloseCommits is not { Count: > 0 }
                && !conflictFrame.Changes.Exists(c => c.Table.AutoNumber is not null);
            if (!recordedPostConflictRollback)
            {
                return new ResolutionOutcome(
                    null,
                    MutationOpen.Publication,
                    "Rollback after a peer lock conflict flushed pending TableDef counts with schema or AutoNumber activity is not recorded (r-q65/c13d226060.a1)");
            }
        }
        if (_statement is null && _edits.Exists(e => e.HasPendingCheckAutoNumberInTxn))
        {
            return new ResolutionOutcome(
                null,
                MutationOpen.Rule,
                "Rollback without CancelUpdate after a CHECK-refused recordset AddNew inside BeginTrans is not recorded (qualified.md R-CAT-1 II-07 Open)");
        }
        ExplicitFrame top = _frames[^1];
        if (_statement is null
            && top.Level == 1
            && top.RolledBackNonAutoCloseCommits is { Count: > 0 }
            && (top.HasAnySchemaChanges || top.HasConsumedAutoNumbers))
        {
            return new ResolutionOutcome(
                null,
                MutationOpen.Publication,
                "outer Rollback after an inner Rollback on a non-AutoNumber table with schema changes or AutoNumbers is not recorded (r-q65/6f38ad30ea.a1)");
        }
        if (_statement is null
            && top.Changes.Exists(c => c.Physical is { ConsumedReservedPages.Count: > 0 } phys
                && !_sessionReservedExtent.ContainsKey(phys.File)
                && (SharedSessionExtent.HasActive(phys.File) || SharedRollbackExtent.IsActiveShared(phys.File))))
        {
            return new ResolutionOutcome(
                null,
                MutationOpen.Publication,
                "rolling back a BeginTrans level that consumed pages from a peer session or pending rollback extent is not recorded (cxb6: rb-pending-extent-begintrans-accdb records CommitTrans only)");
        }
        if (_statement is not null)
        {
            _frames.RemoveAt(_frames.Count - 1);
            ResolutionOutcome stmtOutcome = RollbackStatementFrame(top);
            NotifyRollbackObservers(top, _frames.Count);
            return stmtOutcome;
        }
        // Every refusal and read-only plan is decided before the level is touched: a refused Rollback changes nothing (BUG-REV-017).
        if (PlanRolledBackAutoNumbers(top, out RolledBackAutoNumbers? write, out PageCache? alreadyPersistedGlobalMapFile) is { } refused)
        {
            return refused;
        }
        StatementCounters? nestedCounters = _frames.Count == 2 ? PlanNestedRollbackCounters(top) : null;
        if (_frames.Count > 1 && nestedCounters is not null)
        {
            // Verify parent pages exist in base cache or parent participant before rolling back overlay scopes or popping _frames.
            FormatDescriptor dPre = FormatDescriptor.Jet4Family;
            if (!_participants.TryGetValue(nestedCounters.File, out FileParticipant? preParent))
            {
                return new ResolutionOutcome(null, MutationOpen.Publication, "inner Rollback target file participant is missing", top.Changes.Count);
            }
            foreach ((uint tdefPage, _) in nestedCounters.Snapshots)
            {
                using PagePin? tpin = preParent.Cache.Pin(tdefPage).Pin;
                if (tpin is null && !preParent.Overlay.ContainsChangedPage(tdefPage))
                {
                    return new ResolutionOutcome(null, MutationOpen.Publication, $"TableDef page {tdefPage} has no readable image for inner Rollback", top.Changes.Count);
                }
            }
            if (nestedCounters.TookPage && AccdbHeader(nestedCounters.File) is true)
            {
                using PagePin? gpin = preParent.Cache.Pin(dPre.Map.GlobalMapPage).Pin;
                if (gpin is null && !preParent.Overlay.ContainsChangedPage(dPre.Map.GlobalMapPage))
                {
                    return new ResolutionOutcome(null, MutationOpen.Publication, $"page {dPre.Map.GlobalMapPage} has no readable image for inner Rollback", top.Changes.Count);
                }
            }
        }
        if (_frames.Count > 1)
        {
            _frames.RemoveAt(_frames.Count - 1);
            Consume(top.Changes);
            UnindexChanges(top.Changes);
            if (nestedCounters is not null)
            {
                // R-TXN-1 TXN-STMT, R-CRASH-1 CRASH-ORDER (evidence/r-q27-autonumber-txn/ins-nested-inner-rb-outer-commit,
                // ins-nested-existing-inner-rb-outer-commit, ins-nested-inner-rb-outer-rb): carry level 2's reached
                // TableDef counters into level 1's overlay (written if outer commits, dropped if outer rolls back) and
                // keep the consumed AutoNumbers live for an outer Rollback.
                _frames[^1].MergeAutoNumbersFrom(top);
                foreach (FileParticipant p in _participants.Values)
                {
                    p.RollbackScope();
                }
                FormatDescriptor d = FormatDescriptor.Jet4Family;
                FileParticipant parent = EnsureParticipant(nestedCounters.File);
                foreach ((uint tdefPage, TableDefCounterSnapshotDelta snap) in nestedCounters.Snapshots)
                {
                    EditResult edited = parent.Edit(tdefPage, snap);
                    if (!edited.Succeeded)
                    {
                        foreach (EditFrame e in _edits.ToArray())
                        {
                            e.DropForRollback();
                        }
                        NotifyRollbackObservers(top, _frames.Count);
                        return new ResolutionOutcome(null, MutationOpen.Publication, $"TableDef page {tdefPage} could not take the counters the inner level reached: {edited.Failure} {edited.Detail}", top.Changes.Count);
                    }
                    _sideEffectRoles[(nestedCounters.File, tdefPage)] = PageRole.Catalog;
                }
                if (nestedCounters.TookPage && AccdbHeader(nestedCounters.File) is true)
                {
                    uint globalMapPage = d.Map.GlobalMapPage;
                    if (!parent.Overlay.ContainsChangedPage(globalMapPage))
                    {
                        EditResult mapEdit = parent.Edit(globalMapPage, NoOpPageDelta.Instance);
                        if (!mapEdit.Succeeded)
                        {
                            foreach (EditFrame e in _edits.ToArray())
                            {
                                e.DropForRollback();
                            }
                            NotifyRollbackObservers(top, _frames.Count);
                            return new ResolutionOutcome(null, MutationOpen.Publication, $"page {globalMapPage} could not join the inner Rollback's counters: {mapEdit.Failure} {mapEdit.Detail}", top.Changes.Count);
                        }
                        _sideEffectRoles[(nestedCounters.File, globalMapPage)] = PageRole.Map;
                    }
                    _frames[^1].RolledBackGlobalMapAllocations ??= [];
                    _frames[^1].RolledBackGlobalMapAllocations!.Add(nestedCounters.File);
                }
                if (!nestedCounters.HasAutoNumberTarget)
                {
                    _frames[^1].RolledBackNonAutoCloseCommits ??= [];
                    _frames[^1].RolledBackNonAutoCloseCommits!.Add(nestedCounters.File);
                    _frames[^1].RolledBackNonAutoTableDefPages ??= [];
                    if (!_frames[^1].RolledBackNonAutoTableDefPages!.TryGetValue(nestedCounters.File, out HashSet<uint>? tdefPages))
                    {
                        _frames[^1].RolledBackNonAutoTableDefPages![nestedCounters.File] = tdefPages = [];
                    }
                    foreach ((uint tdefPage, _) in nestedCounters.Snapshots)
                    {
                        tdefPages.Add(tdefPage);
                    }
                }
            }
            else
            {
                _frames[^1].MergeAutoNumbersFrom(top, "an inner Rollback");
                top.RestoreExplicitCounters();
                foreach (FileParticipant p in _participants.Values)
                {
                    p.RollbackScope();
                }
            }
            foreach (EditFrame e in _edits.ToArray())
            {
                e.DropForRollback();
            }
            NotifyRollbackObservers(top, _frames.Count);
            return new ResolutionOutcome(ResolvedChanges: top.Changes.Count);
        }
        // Depth-1 pre-flight: plan ALL DDL/property rollback work and check all 5 depth-1 refusals BEFORE popping _frames,
        // consuming changes, or mutating _pendingDdlRollback* / _pendingRolledBackPages (BUG-REV-017).
        if (top.HasAnySchemaChanges && write is not null)
        {
            return new ResolutionOutcome(null, MutationOpen.Publication, "rolling back a transactional DDL level that also consumed AutoNumbers is not recorded (4nfc)", top.Changes.Count);
        }
        List<(PageCache Cache, List<PageEdit> ReserveEdits, List<uint> ReservedPages, List<uint> RbAllocatedPages, List<PageEdit> CatalogCountEdits, List<(uint Page, int RowCountDelta, int[] UniqueIncrements)> CarryDeltas, bool SplitClose, bool ExtraCloseCommit)>? ddlRollbackPlans = null;
        List<(PageCache Cache, ExplicitFrame.PropertyTxnRollbackPlan Plan)>? propertyTxnRollbackPlans = null;
        List<PageCache>? daoReservedRollbackCounterCaches = null;
        List<((PageCache Cache, uint Page) Key, int Delta)>? plannedDdlRowCountDeltas = null;
        List<(PageCache Cache, List<uint> ConsumedReserved, List<(uint Page, int[] PhysicalIndexes)> UniqueCarry)>? plannedReservedPageRollbacks = null;
        (PageCache File, uint TableDefPage, TableDefCounterSnapshotDelta Snapshot)? depth1NonAutoCloseEdit = null;
        List<(PageCache File, List<PageEdit> Edits)>? outerNonAutoCloseEdits = null;
        if (top.HasAnySchemaChanges && Publisher is not null && write is null)
        {
            FormatDescriptor dRb = FormatDescriptor.Jet4Family;
            uint objectsPage = dRb.Catalog.ObjectTableRoot; // page 2
            uint acesPage = 3u;
            foreach (FileParticipant p in _participants.Values)
            {
                if (!top.HasSchemaChangesFor(p.Cache))
                {
                    continue;
                }
                if (top.PropertyTxnRollbacks is { } propRollbacks && propRollbacks.TryGetValue(p.Cache, out ExplicitFrame.PropertyTxnRollbackPlan? propPlan))
                {
                    if (top.SchemaCatalogAllocCountFor(p.Cache) > 0 || top.TxnCreatedTables?.ContainsKey(p.Cache) == true)
                    {
                        return new ResolutionOutcome(null, MutationOpen.Publication, "rolling back a BeginTrans level that mixes user-property mutations with catalog DDL is not recorded (r-q72-q2)", top.Changes.Count);
                    }
                    if (propPlan.GlobalMapEdits.Count == 0 && propPlan.NewlyClearedPages.Count == 0)
                    {
                        return new ResolutionOutcome(null, MutationOpen.Publication, "rolling back a BeginTrans user-property level that performed no page-1 map work is not recorded (r-q72-q2)", top.Changes.Count);
                    }
                    (propertyTxnRollbackPlans ??= []).Add((p.Cache, propPlan));
                    continue;
                }
                if (top.HasSchemaPageAllocationFor(p.Cache))
                {
                    int catalogAllocs = top.SchemaCatalogAllocCountFor(p.Cache);
                    if (!HasCommitCounterHeader(p.Cache))
                    {
                        continue;
                    }
                    bool indexOnlyAllocRollback = false;
                    bool indexOnlyExtraCloseCommit = false;
                    if (catalogAllocs <= 0)
                    {
                        bool hasIndexPageAlloc = top.Changes.Exists(c =>
                            c.Physical is { } phys
                            && ReferenceEquals(phys.File, p.Cache)
                            && phys.Edits.Any(e => e.Role == PageRole.Index));
                        if (hasIndexPageAlloc)
                        {
                            // evidence/r-q98-ready-gate/ddl-txn-addcol-createindex-parent-table-rollback-commit-accdb-mdb (b5b92e02aa.a1
                            // accdb-after-rb-open, accdb-after-rb-close, mdb-after-rb-open, mdb-after-rb-close):
                            // shared depth-1 single allocating transactional CREATE INDEX (optionally paired with ALTER TABLE ADD COLUMN)
                            // without MSysObjects/MSysACEs TDEF count mutations, page-releasing DDL (e.g. DROP INDEX), or DML
                            // reserves the page-1 extent (+1 on 0xE02) on Rollback and frees it plus one closing commit
                            // (+2 -> +3 total on 0xE02) at Close, on both ACCDB and Jet 4 MDB.
                            // evidence/r-q99-ready-gate/lock-xproc-pessimistic-seechanges-ddl-accdb-mdb (b54d52d4a0.a1
                            // calls 62-78, 155-171; accdb-txn-ddl-open -> accdb-after-close, mdb-txn-ddl-open -> mdb-after-close):
                            // also admits combining non-allocating non-AutoNumber DML INSERT on a disjoint table (U) with
                            // ALTER TABLE ADD COLUMN + single allocating CREATE INDEX on one other table (U2), reserving the
                            // page-1 extent (+1 on 0xE02) on Rollback and freeing it cleanly at Close (no extra Close commit).
                            int indexAllocCount = 0;
                            bool hasReleasedAtClose = false;
                            bool hasDisallowedNonSchemaChange = false;
                            bool hasDmlInsert = false;
                            bool hasAlterAddColumn = false;
                            HashSet<uint>? dmlInsertTables = null;
                            HashSet<uint>? schemaTargetTables = null;
                            for (int ci = 0; ci < top.Changes.Count; ci++)
                            {
                                AcceptedRowChange ch = top.Changes[ci];
                                if (ch.Physical is not { } phys || !ReferenceEquals(phys.File, p.Cache))
                                {
                                    continue;
                                }
                                if (phys.ReleasedAtClose.Count > 0)
                                {
                                    hasReleasedAtClose = true;
                                }
                                bool isSchemaEntry = ch.Original is null
                                    && ch.Inserted is null
                                    && ch.Values.Count == 0
                                    && ch.Table.Table.FirstPage == objectsPage;
                                if (isSchemaEntry)
                                {
                                    bool isIndexAlloc = phys.AllocatedGlobalMapPages.Count > 0 && phys.Edits.Any(e => e.Role == PageRole.Index);
                                    if (isIndexAlloc)
                                    {
                                        indexAllocCount++;
                                    }
                                    if (phys.IsAlterAddColumn && phys.AllocatedGlobalMapPages.Count == 0)
                                    {
                                        hasAlterAddColumn = true;
                                    }
                                    else if (!isIndexAlloc)
                                    {
                                        hasDisallowedNonSchemaChange = true;
                                    }
                                    foreach (PageEdit pe in phys.Edits)
                                    {
                                        if (pe.Role == PageRole.Catalog && pe.Page != objectsPage && pe.Page != acesPage)
                                        {
                                            (schemaTargetTables ??= []).Add(pe.Page);
                                        }
                                    }
                                }
                                else if (ch.Kind == RowChangeKind.Insert
                                    && ch.Original is null
                                    && ch.Inserted is not null
                                    && phys.AllocatedGlobalMapPages.Count == 0
                                    && phys.ReleasedAtClose.Count == 0)
                                {
                                    hasDmlInsert = true;
                                    (dmlInsertTables ??= []).Add(ch.Table.Table.FirstPage);
                                }
                                else
                                {
                                    hasDisallowedNonSchemaChange = true;
                                }
                            }
                            bool admittedDisjointDmlInsert = !hasDmlInsert
                                || (hasAlterAddColumn
                                    && schemaTargetTables is { Count: 1 }
                                    && dmlInsertTables is { Count: 1 }
                                    && !dmlInsertTables.Overlaps(schemaTargetTables));
                            if (top.HasTxnDroppedPersistedTableFor(p.Cache)
                                || p.Overlay.ContainsChangedPage(objectsPage)
                                || p.Overlay.ContainsChangedPage(acesPage)
                                || hasDisallowedNonSchemaChange
                                || !admittedDisjointDmlInsert
                                || hasReleasedAtClose
                                || indexAllocCount != 1)
                            {
                                return new ResolutionOutcome(null, MutationOpen.Publication, "rolling back an allocating transactional CREATE INDEX level combined with DROP TABLE, DROP INDEX, multiple CREATE INDEX allocations, MSysObjects/MSysACEs mutations, or same-table/non-INSERT DML without CREATE TABLE is not recorded (r-q94 / r-q98 / r-q99)", top.Changes.Count);
                            }
                            indexOnlyAllocRollback = true;
                            indexOnlyExtraCloseCommit = !hasDmlInsert;
                        }
                        else
                        {
                            continue;
                        }
                    }
                    if (IsExclusive(p.Cache) || HasPublishedGlobalMapActivity(p.Cache))
                    {
                        return new ResolutionOutcome(null, MutationOpen.Publication, "rolling back an allocating transactional DDL level on an exclusive session or after prior global-map activity is not recorded (4nfc)", top.Changes.Count);
                    }
                    List<PageEdit> countEdits = [];
                    List<(uint Page, int RowCountDelta, int[] UniqueIncrements)> carryDeltas = [];
                    bool trackAccdbExtentReuse = !indexOnlyAllocRollback && !Jet4MdbHeader(p.Cache);
                    foreach (uint catPage in new[] { objectsPage, acesPage })
                    {
                        if (p.Overlay.ContainsChangedPage(catPage))
                        {
                            using PagePin? catPin = p.Overlay.Pin(catPage).Pin;
                            if (catPin is not null && TableDefCounterSnapshotDelta.Capture(catPin.Bytes, dRb) is { } snap)
                            {
                                countEdits.Add(new PageEdit(catPage, snap, PageRole.Catalog));
                                if (trackAccdbExtentReuse)
                                {
                                    using PagePin? baseCatPin = p.Cache.Pin(catPage).Pin;
                                    if (baseCatPin is not null && TableDefCounterSnapshotDelta.Capture(baseCatPin.Bytes, dRb) is { } baseSnap)
                                    {
                                        int rcDelta = (int)snap.RowCount - (int)baseSnap.RowCount;
                                        int idxLimit = Math.Min(baseSnap.UniqueEntryCounts.Count, snap.UniqueEntryCounts.Count);
                                        List<int> uqInc = [];
                                        for (int idx = 0; idx < idxLimit; idx++)
                                        {
                                            int uqDelta = (int)snap.UniqueEntryCounts[idx] - (int)baseSnap.UniqueEntryCounts[idx];
                                            for (int k = 0; k < uqDelta; k++)
                                            {
                                                uqInc.Add(idx);
                                            }
                                        }
                                        if (rcDelta > 0 || uqInc.Count > 0)
                                        {
                                            carryDeltas.Add((catPage, rcDelta, [.. uqInc]));
                                        }
                                    }
                                }
                            }
                        }
                    }
                    ulong baseExtent = p.Cache.KnownExtentPages;
                    if (top.SchemaBaseExtent is not null && top.SchemaBaseExtent.TryGetValue(p.Cache, out ulong recordedBase) && recordedBase > baseExtent)
                    {
                        baseExtent = recordedBase;
                    }
                    var allocator = new PageAllocator(p.Cache, dRb, baseExtent);
                    if (!allocator.TryPlanOverlayExtentReservation(overlay: null, out List<PageEdit> reserveEdits, out List<uint> reservedPages, out string? resFail))
                    {
                        return new ResolutionOutcome(null, MutationOpen.Publication, $"transactional DDL Rollback could not plan page-1 extent reservation: {resFail}", top.Changes.Count);
                    }
                    List<uint> rbAllocatedPages = [];
                    if (trackAccdbExtentReuse)
                    {
                        for (int ci = 0; ci < top.Changes.Count; ci++)
                        {
                            if (top.Changes[ci].Physical is { } phys && ReferenceEquals(phys.File, p.Cache) && phys.AllocatedGlobalMapPages.Count > 0)
                            {
                                for (int pi = 0; pi < phys.AllocatedGlobalMapPages.Count; pi++)
                                {
                                    uint ap = phys.AllocatedGlobalMapPages[pi];
                                    if (!rbAllocatedPages.Contains(ap))
                                    {
                                        rbAllocatedPages.Add(ap);
                                    }
                                }
                            }
                        }
                        if (rbAllocatedPages.Count == 0
                            || rbAllocatedPages.Count >= reservedPages.Count
                            || !rbAllocatedPages.All(reservedPages.Contains))
                        {
                            rbAllocatedPages.Clear();
                            carryDeltas.Clear();
                        }
                    }
                    bool splitClose = catalogAllocs >= 2 || (catalogAllocs >= 1 && top.HasTxnDroppedPersistedTableFor(p.Cache));
                    (ddlRollbackPlans ??= []).Add((p.Cache, reserveEdits, reservedPages, rbAllocatedPages, countEdits, carryDeltas, splitClose, indexOnlyExtraCloseCommit));
                }
                else
                {
                    List<uint> txnConsumedReserved = [];
                    for (int ci = 0; ci < top.Changes.Count; ci++)
                    {
                        if (top.Changes[ci].Physical is { } phys && ReferenceEquals(phys.File, p.Cache) && phys.ConsumedReservedPages.Count > 0)
                        {
                            for (int pi = 0; pi < phys.ConsumedReservedPages.Count; pi++)
                            {
                                txnConsumedReserved.Add(phys.ConsumedReservedPages[pi]);
                            }
                        }
                    }
                    List<(uint Page, int[] PhysicalIndexes)> uniqueCarry = [];
                    foreach (uint catPage in new[] { objectsPage, acesPage })
                    {
                        if (!p.Overlay.ContainsChangedPage(catPage))
                        {
                            continue;
                        }
                        using PagePin? basePin = p.Cache.Pin(catPage).Pin;
                        using PagePin? ovPin = p.Overlay.Pin(catPage).Pin;
                        if (basePin is not null && ovPin is not null
                            && TableDefCounterSnapshotDelta.Capture(basePin.Bytes, dRb) is { } baseSnap
                            && TableDefCounterSnapshotDelta.Capture(ovPin.Bytes, dRb) is { } ovSnap)
                        {
                            int delta = (int)ovSnap.RowCount - (int)baseSnap.RowCount;
                            if (delta < 0 || (txnConsumedReserved.Count > 0 && delta > 0))
                            {
                                (plannedDdlRowCountDeltas ??= []).Add(((p.Cache, catPage), delta));
                            }
                            if (txnConsumedReserved.Count > 0)
                            {
                                int idxLimit = Math.Min(baseSnap.UniqueEntryCounts.Count, ovSnap.UniqueEntryCounts.Count);
                                List<int> idxIncrements = [];
                                for (int idx = 0; idx < idxLimit; idx++)
                                {
                                    int uqDelta = (int)ovSnap.UniqueEntryCounts[idx] - (int)baseSnap.UniqueEntryCounts[idx];
                                    for (int k = 0; k < uqDelta; k++)
                                    {
                                        idxIncrements.Add(idx);
                                    }
                                }
                                if (idxIncrements.Count > 0)
                                {
                                    uniqueCarry.Add((catPage, [.. idxIncrements]));
                                }
                            }
                        }
                    }
                    if (txnConsumedReserved.Count > 0 || uniqueCarry.Count > 0)
                    {
                        (plannedReservedPageRollbacks ??= []).Add((p.Cache, txnConsumedReserved, uniqueCarry));
                        if (txnConsumedReserved.Count > 0 && !IsExclusive(p.Cache) && top.HasDaoCreatedTableFor(p.Cache) && HasCommitCounterHeader(p.Cache))
                        {
                            (daoReservedRollbackCounterCaches ??= []).Add(p.Cache);
                        }
                    }
                }
            }
        }
        else if (!top.HasAnySchemaChanges && Publisher is not null && write is null)
        {
            if (top.RolledBackNonAutoCloseCommits is { Count: > 0 } outerNonAutoClose)
            {
                FormatDescriptor dOuterNonAuto = FormatDescriptor.Jet4Family;
                foreach (PageCache nonAutoCache in outerNonAutoClose)
                {
                    if (!HasCommitCounterHeader(nonAutoCache)
                        || !_participants.TryGetValue(nonAutoCache, out FileParticipant? nonAutoPart)
                        || top.RolledBackNonAutoTableDefPages is null
                        || !top.RolledBackNonAutoTableDefPages.TryGetValue(nonAutoCache, out HashSet<uint>? tpages))
                    {
                        continue;
                    }
                    List<PageEdit> edits = [];
                    foreach (uint tpage in tpages)
                    {
                        using PagePin? tpin = nonAutoPart.Overlay.Pin(tpage).Pin;
                        if (tpin is not null && TableDefCounterSnapshotDelta.Capture(tpin.Bytes, dOuterNonAuto) is { } tsnap)
                        {
                            edits.Add(new PageEdit(tpage, tsnap, PageRole.Catalog));
                        }
                    }
                    if (edits.Count > 0)
                    {
                        (outerNonAutoCloseEdits ??= []).Add((nonAutoCache, edits));
                    }
                }
            }
            else if (top.Changes.Count > 0)
            {
                if (TryPlanNonAutoInsertCounters(top, out PageCache? nonAutoFile, out uint nonAutoTdefPage, out TableDefCounterSnapshotDelta? nonAutoSnap)
                    && NeedsCloseCommit(nonAutoFile!))
                {
                    depth1NonAutoCloseEdit = (nonAutoFile!, nonAutoTdefPage, nonAutoSnap!);
                }
            }
        }
        // All pre-flight checks passed: commit the depth-1 rollback cleanly.
        _frames.RemoveAt(_frames.Count - 1);
        Consume(top.Changes);
        UnindexChanges(top.Changes);
        if (plannedDdlRowCountDeltas is not null)
        {
            foreach (((PageCache Cache, uint Page) key, int delta) in plannedDdlRowCountDeltas)
            {
                _pendingDdlRollbackRowCountDeltas[key] = _pendingDdlRollbackRowCountDeltas.GetValueOrDefault(key) + delta;
            }
        }
        if (plannedReservedPageRollbacks is not null)
        {
            foreach ((PageCache rbCache, List<uint> consumedReserved, List<(uint Page, int[] PhysicalIndexes)> uniqueCarry) in plannedReservedPageRollbacks)
            {
                RecordReservedPageRollback(rbCache, consumedReserved, uniqueCarry);
            }
        }
        if ((plannedDdlRowCountDeltas is not null || plannedReservedPageRollbacks is not null) && _deferredCloseEdits.Count > 0)
        {
            FormatDescriptor dAdvance = FormatDescriptor.Jet4Family;
            foreach ((PageCache dCache, List<PageEdit> deferredList) in _deferredCloseEdits)
            {
                for (int di = 0; di < deferredList.Count; di++)
                {
                    PageEdit ce = deferredList[di];
                    if (ce.Role != PageRole.Catalog || ce.Delta is not TableDefCounterSnapshotDelta snap)
                    {
                        continue;
                    }
                    int rcAdd = 0;
                    if (plannedDdlRowCountDeltas is not null)
                    {
                        for (int ri = 0; ri < plannedDdlRowCountDeltas.Count; ri++)
                        {
                            if (ReferenceEquals(plannedDdlRowCountDeltas[ri].Key.Cache, dCache) && plannedDdlRowCountDeltas[ri].Key.Page == ce.Page)
                            {
                                rcAdd += plannedDdlRowCountDeltas[ri].Delta;
                            }
                        }
                    }
                    uint[]? updatedUq = null;
                    if (plannedReservedPageRollbacks is not null)
                    {
                        for (int pi = 0; pi < plannedReservedPageRollbacks.Count; pi++)
                        {
                            if (!ReferenceEquals(plannedReservedPageRollbacks[pi].Cache, dCache))
                            {
                                continue;
                            }
                            foreach ((uint uqPage, int[] physIdxs) in plannedReservedPageRollbacks[pi].UniqueCarry)
                            {
                                if (uqPage != ce.Page || physIdxs.Length == 0)
                                {
                                    continue;
                                }
                                updatedUq ??= [.. snap.UniqueEntryCounts];
                                for (int ui = 0; ui < physIdxs.Length; ui++)
                                {
                                    int idx = physIdxs[ui];
                                    if ((uint)idx < (uint)updatedUq.Length)
                                    {
                                        updatedUq[idx]++;
                                    }
                                }
                            }
                        }
                    }
                    if (rcAdd != 0 || updatedUq is not null)
                    {
                        uint nextRows = (uint)Math.Max(0L, (long)snap.RowCount + rcAdd);
                        deferredList[di] = new PageEdit(
                            ce.Page,
                            new TableDefCounterSnapshotDelta(nextRows, snap.AutoNumber, updatedUq ?? [.. snap.UniqueEntryCounts], dAdvance, snap.ComplexAutoNumber),
                            PageRole.Catalog);
                    }
                }
            }
        }
        foreach (EditFrame e in _edits.ToArray())
        {
            e.DropForRollback();
        }
        // Purely private changes: no native restore, only this locker's grants end (II-09 §25, T-TXN-31).
        ReleaseLocks(LockLifetime.Transaction);
        RestoreOrReleaseParticipants(top, _statementScopedParticipants);
        RestoreOrClearDepth0Metadata(top, clearLazyBurstsWhenNoBaseline: true);
        NotifyRollbackObservers(top, _frames.Count);
        if (write is { } words)
        {
            return WriteRolledBackAutoNumbers(words, top.Changes.Count);
        }
        if (alreadyPersistedGlobalMapFile is { } gmFile)
        {
            // evidence/r-q27-autonumber-txn/rs-addnew-txn-rb-newpage: when AddNew eagerly persisted TDEF+0x14 (+1 on
            // page 0) before Update allocated a new global-map page and Rollback discarded it, Close still performs
            // the +1 global-map Close commit (+2 total).
            _allocatedGlobalMap.Add(gmFile);
        }
        if (propertyTxnRollbackPlans is { Count: > 0 })
        {
            foreach ((PageCache propCache, ExplicitFrame.PropertyTxnRollbackPlan propPlan) in propertyTxnRollbackPlans)
            {
                LockResource[] footprint = propPlan.GlobalMapEdits.Count > 0
                    ? [new LockResource(FormatDescriptor.Jet4Family.Map.GlobalMapPage, LockPurpose.Map)]
                    : [];
                (MutationOpen rbOpen, string? rbDetail) = PublishNonTransactional(
                    propCache,
                    propPlan.GlobalMapEdits,
                    footprint,
                    CommitMode.Immediate,
                    MutationErrorSource.Workspace,
                    out MutationError? rbError);
                if (rbError is not null)
                {
                    return new ResolutionOutcome(rbError, ResolvedChanges: top.Changes.Count);
                }
                if (rbOpen != MutationOpen.None)
                {
                    return new ResolutionOutcome(null, rbOpen, rbDetail, top.Changes.Count);
                }
                if (propPlan.FreedPendingRetiredChain)
                {
                    _pendingRetiredChainPages.Remove(propCache);
                }
                if (propPlan.FreedInTxnPages.Count > 0 && _releaseAtClose.TryGetValue(propCache, out List<uint>? priorCloseList))
                {
                    priorCloseList.RemoveAll(pg => propPlan.FreedInTxnPages.Contains(pg));
                    if (priorCloseList.Count == 0)
                    {
                        _releaseAtClose.Remove(propCache);
                    }
                }
                if (propPlan.NewlyClearedPages.Count > 0)
                {
                    _reservedExtent.Add(propCache);
                    _reusableExtentSession.Add(propCache);
                    if (!_releaseAtClose.TryGetValue(propCache, out List<uint>? relList))
                    {
                        _releaseAtClose[propCache] = relList = [];
                    }
                    foreach (uint pg in propPlan.NewlyClearedPages)
                    {
                        if (!relList.Contains(pg))
                        {
                            relList.Add(pg);
                        }
                    }
                }
            }
        }
        if (ddlRollbackPlans is { Count: > 0 })
        {
            foreach ((PageCache rbCache, List<PageEdit> reserveEdits, List<uint> reservedPages, List<uint> rbAllocatedPages, List<PageEdit> countEdits, List<(uint Page, int RowCountDelta, int[] UniqueIncrements)> carryDeltas, bool splitClose, bool extraCloseCommit) in ddlRollbackPlans)
            {
                LockResource[] footprint = reserveEdits.Count > 0
                    ? [new LockResource(FormatDescriptor.Jet4Family.Map.GlobalMapPage, LockPurpose.Map)]
                    : [];
                (MutationOpen rbOpen, string? rbDetail) = PublishNonTransactional(
                    rbCache,
                    reserveEdits,
                    footprint,
                    CommitMode.Immediate,
                    MutationErrorSource.Workspace,
                    out MutationError? rbError);
                if (rbError is not null)
                {
                    return new ResolutionOutcome(rbError, ResolvedChanges: top.Changes.Count);
                }
                if (rbOpen != MutationOpen.None)
                {
                    return new ResolutionOutcome(null, rbOpen, rbDetail, top.Changes.Count);
                }
                if (reservedPages.Count > 0)
                {
                    _reservedExtent.Add(rbCache);
                    if (!_releaseAtClose.TryGetValue(rbCache, out List<uint>? relList))
                    {
                        _releaseAtClose[rbCache] = relList = [];
                    }
                    if (rbAllocatedPages.Count > 0 && rbAllocatedPages.Count < reservedPages.Count)
                    {
                        // evidence/r-q63-ready-gate/ado-batch-and-cursor-visibility-accdb (d02599cf7d.a1 calls 82-96) and
                        // evidence/r-oledb-odbc/txn-ddl-rollback (a6ef84f627.a1 & b6e0df0330.a1 calls 10-96, +6 pages):
                        // keep the unused suffix of the reserved 32-page ACCDB extent in _sessionReservedExtent (and _releaseAtClose)
                        // while tracking the rolled-back pages in _pendingRolledBackPages so either an immediate Close frees all
                        // 32 pages identically (r-q28/r-q53/r-q94) or a subsequent same-session BeginTrans skips the rolled-back
                        // gap pages and commits the next pages from the same extent.
                        List<uint> remainingReserved = new(reservedPages.Count - rbAllocatedPages.Count);
                        foreach (uint pg in reservedPages)
                        {
                            if (!rbAllocatedPages.Contains(pg))
                            {
                                remainingReserved.Add(pg);
                                if (!relList.Contains(pg))
                                {
                                    relList.Add(pg);
                                }
                            }
                        }
                        _sessionReservedExtent[rbCache] = remainingReserved;
                        _pendingTxnDdlReservedGap.Add(rbCache);
                        if (!_pendingRolledBackPages.TryGetValue(rbCache, out List<uint>? rbList))
                        {
                            _pendingRolledBackPages[rbCache] = rbList = [];
                        }
                        foreach (uint pg in rbAllocatedPages)
                        {
                            if (!rbList.Contains(pg))
                            {
                                rbList.Add(pg);
                            }
                        }
                        foreach ((uint catPage, int rcDelta, int[] uqInc) in carryDeltas)
                        {
                            (PageCache, uint) key = (rbCache, catPage);
                            if (rcDelta != 0)
                            {
                                _pendingDdlRollbackRowCountDeltas[key] = _pendingDdlRollbackRowCountDeltas.GetValueOrDefault(key) + rcDelta;
                            }
                            if (uqInc.Length > 0)
                            {
                                if (!_pendingDdlRollbackUniqueEntryCounts.TryGetValue(key, out List<int>? list))
                                {
                                    _pendingDdlRollbackUniqueEntryCounts[key] = list = [];
                                }
                                list.AddRange(uqInc);
                            }
                        }
                    }
                    else
                    {
                        foreach (uint pg in reservedPages)
                        {
                            if (!relList.Contains(pg))
                            {
                                relList.Add(pg);
                            }
                        }
                    }
                }
                if (countEdits.Count > 0)
                {
                    AppendDeferredCloseEdits(rbCache, countEdits);
                }
                if (splitClose && countEdits.Count > 0 && reservedPages.Count > 0)
                {
                    _splitDeferredCloseEdits.Add(rbCache);
                }
                if (extraCloseCommit && reservedPages.Count > 0)
                {
                    _closeCommitRequired.Add(rbCache);
                }
            }
        }
        if (daoReservedRollbackCounterCaches is { Count: > 0 })
        {
            foreach (PageCache counterCache in daoReservedRollbackCounterCaches)
            {
                (MutationOpen rbOpen, string? rbDetail) = PublishNonTransactional(
                    counterCache,
                    [],
                    [],
                    CommitMode.Immediate,
                    MutationErrorSource.Workspace,
                    out MutationError? rbError);
                if (rbError is not null)
                {
                    return new ResolutionOutcome(rbError, ResolvedChanges: top.Changes.Count);
                }
                if (rbOpen != MutationOpen.None)
                {
                    return new ResolutionOutcome(null, rbOpen, rbDetail, top.Changes.Count);
                }
            }
        }
        if (depth1NonAutoCloseEdit is { } deferredNonAuto)
        {
            AppendDeferredCloseEdits(deferredNonAuto.File, [new PageEdit(deferredNonAuto.TableDefPage, deferredNonAuto.Snapshot, PageRole.Catalog)]);
            _splitDeferredCloseEdits.Add(deferredNonAuto.File);
        }
        if (outerNonAutoCloseEdits is { Count: > 0 })
        {
            foreach ((PageCache nonAutoFile, List<PageEdit> edits) in outerNonAutoCloseEdits)
            {
                AppendDeferredCloseEdits(nonAutoFile, edits);
                _closeCommitRequired.Add(nonAutoFile);
            }
        }
        top.RestoreExplicitCounters();
        return new ResolutionOutcome(ResolvedChanges: top.Changes.Count);
    }

    /// <summary>The AutoNumber words a Rollback writes: one file, each table's TableDef page, value, and reseed flag, and whether a new page was taken.</summary>
    private sealed record RolledBackAutoNumbers(PageCache File, List<(uint TableDefPage, uint Value, bool Reseed)> Words, bool TookPage);

    /// <summary>
    /// Capture level 2's reached TableDef counters before an inner Rollback from depth 2 to depth 1
    /// (<c>evidence/r-q27-autonumber-txn/ins-nested-inner-rb-outer-commit</c>,
    /// <c>ins-nested-existing-inner-rb-outer-commit</c>, <c>ins-nested-inner-rb-outer-rb</c>). Only recorded when
    /// level 1 is empty and level 2 is a single SQL <c>INSERT ... SELECT</c> into one ACCDB unit-increment AutoNumber
    /// table with no reseed or unrecorded mark; every other inner level returns null.
    /// </summary>
    private bool TryPlanNonAutoInsertCounters(
        ExplicitFrame frame,
        out PageCache? file,
        out uint tableDefPage,
        out TableDefCounterSnapshotDelta? snapshot)
    {
        file = null;
        tableDefPage = 0;
        snapshot = null;
        if (frame.Changes.Count == 0
            || frame.FlushedTableDefOnPeerConflict
            || frame.ConsumedAutoNumbers is { Count: > 0 }
            || frame.StatementTableDefPages is { Count: > 0 }
            || frame.RolledBackGlobalMapAllocations is { Count: > 0 }
            || frame.RolledBackNonAutoCloseCommits is { Count: > 0 })
        {
            return false;
        }
        PageCache? nonAutoFile = null;
        uint? nonAutoTdefPage = null;
        bool hasInsert = false;
        foreach (AcceptedRowChange change in frame.Changes)
        {
            if (change.Physical is not { } physical || AllocatesGlobalMapPage(physical))
            {
                return false;
            }
            if (nonAutoFile is null)
            {
                nonAutoFile = physical.File;
            }
            else if (!ReferenceEquals(physical.File, nonAutoFile))
            {
                return false;
            }
            if (change.Kind is not (RowChangeKind.Insert or RowChangeKind.Modify) || change.Table.AutoNumber is not null)
            {
                return false;
            }
            uint tdefPage = change.Table.Table.FirstPage;
            if (nonAutoTdefPage is null)
            {
                nonAutoTdefPage = tdefPage;
            }
            else if (nonAutoTdefPage.Value != tdefPage)
            {
                return false;
            }
            if (change.Kind == RowChangeKind.Insert)
            {
                hasInsert = true;
            }
        }
        if (!hasInsert
            || nonAutoFile is null
            || nonAutoTdefPage is not uint targetTdefPage
            || !HasCommitCounterHeader(nonAutoFile)
            || !_participants.TryGetValue(nonAutoFile, out FileParticipant? nonAutoParticipant))
        {
            return false;
        }
        FormatDescriptor dNonAuto = FormatDescriptor.Jet4Family;
        using PagePin? pinNonAuto = nonAutoParticipant.Overlay.Pin(targetTdefPage).Pin;
        if (pinNonAuto is not null && TableDefCounterSnapshotDelta.Capture(pinNonAuto.Bytes, dNonAuto) is { } snapNonAuto)
        {
            file = nonAutoFile;
            tableDefPage = targetTdefPage;
            snapshot = snapNonAuto;
            return true;
        }
        return false;
    }

    private StatementCounters? PlanNestedRollbackCounters(ExplicitFrame top)
    {
        if (Publisher is null
            || top.Level != 2
            || _frames.Count != 2
            || top.Changes.Count == 0)
        {
            return null;
        }
        ExplicitFrame outer = _frames[0];
        if (outer.ConsumedAutoNumbers is not { Count: > 0 }
            && outer.StatementTableDefPages is not { Count: > 0 }
            && outer.RolledBackGlobalMapAllocations is not { Count: > 0 }
            && outer.RolledBackNonAutoCloseCommits is not { Count: > 0 }
            && TryPlanNonAutoInsertCounters(top, out PageCache? nonAutoFile, out uint targetTdefPage, out TableDefCounterSnapshotDelta? snapNonAuto))
        {
            return new StatementCounters(nonAutoFile!, [(targetTdefPage, snapNonAuto!)], TookPage: false, HasAutoNumberTarget: false);
        }
        if (top.StatementCount != 1
            || top.HasNonInsertSelectWork
            || top.ConsumedAutoNumbers is not { Count: 1 } marks)
        {
            return null;
        }
        if (outer.Changes.Count > 0
            || outer.StatementCount > 0
            || outer.HasNonInsertSelectWork
            || outer.ConsumedAutoNumbers is { Count: > 0 }
            || outer.StatementTableDefPages is { Count: > 0 }
            || outer.RolledBackGlobalMapAllocations is { Count: > 0 })
        {
            return null;
        }
        ((PageCache file, uint onlyTdefPage), AutoNumberMark mark) = marks.First();
        if (mark.Increment != 1 || mark.Reseed || mark.Unrecorded is not null || AccdbHeader(file) is not true)
        {
            return null;
        }
        bool tookPage = top.RolledBackGlobalMapAllocations?.Contains(file) == true;
        foreach (AcceptedRowChange change in top.Changes)
        {
            if (change.Kind != RowChangeKind.Insert
                || change.Physical is not { } physical
                || !ReferenceEquals(physical.File, file)
                || change.Table.Table.FirstPage != onlyTdefPage)
            {
                return null;
            }
            tookPage |= AllocatesGlobalMapPage(physical);
        }
        if (!_participants.TryGetValue(file, out FileParticipant? participant))
        {
            return null;
        }
        FormatDescriptor d = FormatDescriptor.Jet4Family;
        using PagePin? pin = participant.Overlay.Pin(onlyTdefPage).Pin;
        if (pin is null || TableDefCounterSnapshotDelta.Capture(pin.Bytes, d) is not { } snap)
        {
            return null;
        }
        return new StatementCounters(file, [(onlyTdefPage, snap)], tookPage, HasAutoNumberTarget: true);
    }

    /// <summary>
    /// Decide what Rollback of <paramref name="top"/> writes, before anything is dropped.
    /// <list type="bullet">
    /// <item>Non-1 increment: admitted only on outermost Rollback of one ACCDB file for a single multi-row SQL
    /// <c>INSERT ... SELECT</c> into one empty table under a positive increment taking a new page
    /// (<c>evidence/r-q27-autonumber-txn/ins-txn-rb-counter-100-5</c>); every other non-1 increment Rollback refuses
    /// before acting (<see cref="MutationOpen.AutoNumberIncrement"/>).</item>
    /// <item>Jet 4 MDB: admitted on outermost Rollback for (a) a single clean SQL <c>INSERT ... SELECT</c> or single-row
    /// <c>INSERT ... VALUES</c> into one unit-increment AutoNumber table taking a new page (<c>ins-txn-rb-mdb</c>,
    /// <c>r-q75-lab-ready-gate/mdb-readonly-rollback-large-dynaset-and-lval-accdb</c>, writing TableDef 0x14 + page 1 +
    /// Close, +2 on page 0), (b) existing-page depth-1 plain-INSERT 3022 duplicate refusal, or (c) existing-page depth-1
    /// generated unit-increment AutoNumber inserts across one or more tables in one Jet 4 MDB file (dynaset <c>AddNew</c>
    /// and/or SQL <c>INSERT</c>, writing each table's TableDef 0x14 in one commit, +1 on page 0:
    /// <c>evidence/r-q97-ready-gate/xproc-catalog-visibility-and-relation-type-pairs-accdb-mdb</c> calls 373..416); every
    /// other Jet 4 MDB Rollback whose consumed AutoNumber would be lost refuses before acting
    /// (<see cref="MutationOpen.CounterWrite"/>).</item>
    /// <item>Unit increment on ACCDB: on outermost Rollback of one ACCDB file writes TableDef 0x14 for both new-page
    /// levels (+2 with page 1 and Close: <c>evidence/r-q18-statements/ins-clean-fail-txn-rollback</c>,
    /// <c>evidence/r-q27-autonumber-txn/rs-addnew-txn-rb-newpage</c>, <c>ins-dup-plain-txn-rb</c>,
    /// <c>ins-nested-inner-rb-outer-rb</c>) and existing-page levels (+1, no page 1 or Close:
    /// <c>ins-one-existing-txn-rb</c>, <c>ins-four-existing-txn-rb</c>, <c>rs-addnew-txn-rb-existing</c>). Unrecorded
    /// ACCDB unit-increment cases (reseed, inner Rollback at depth &gt;= 3, explicit value, several files) succeed and
    /// write nothing, keeping the in-memory counter consumed.</item>
    /// </list>
    /// </summary>
    private ResolutionOutcome? PlanRolledBackAutoNumbers(ExplicitFrame top, out RolledBackAutoNumbers? write, out PageCache? alreadyPersistedGlobalMapFile)
    {
        write = null;
        alreadyPersistedGlobalMapFile = null;
        if (top.ConsumedAutoNumbers is not { Count: > 0 } marks)
        {
            return null;
        }
        FormatDescriptor d = FormatDescriptor.Jet4Family;
        foreach (((PageCache cache, uint tdefPage), AutoNumberMark mark) in marks)
        {
            if (mark.Increment != 1)
            {
                bool emptyBeforeTxn = false;
                if (AccdbHeader(cache) is true)
                {
                    using PagePin? tdef = cache.Pin(tdefPage).Pin;
                    if (tdef is not null && tdef.Bytes.Length == d.PageSize && tdef.Bytes[d.DataPage.Kind.Offset] == 0x02)
                    {
                        emptyBeforeTxn = d.TableDef.RowCount.Read(tdef.Bytes) == 0;
                    }
                }
                bool recordedNonUnit = Publisher is not null
                    && top.Level == 1
                    && marks.Count == 1
                    && mark.Increment > 1
                    && !mark.Reseed
                    && mark.Unrecorded is null
                    && AccdbHeader(cache) is true
                    && emptyBeforeTxn
                    && TookGlobalMapPage(top, cache)
                    && top.StatementCount == 1
                    && !top.HasNonInsertSelectWork
                    && top.Changes.Count > 1
                    && top.Changes.TrueForAll(c => c.Kind == RowChangeKind.Insert && c.Table.Table.FirstPage == tdefPage && ReferenceEquals(c.Physical?.File, cache));
                if (!recordedNonUnit)
                {
                    return new ResolutionOutcome(
                        null,
                        MutationOpen.AutoNumberIncrement,
                        $"Rollback after an AutoNumber consumed on TableDef page {tdefPage} under non-1 increment ({mark.Increment}) is not modelled (qualified.md R-CAT-1 CAT-X / R-FMT-2 Open)");
                }
            }
        }
        if (Publisher is null || top.Level > 1)
        {
            return null;
        }
        PageCache? file = null;
        bool tookPage = false;
        List<(uint TableDefPage, uint Value, bool Reseed)> words = [];
        foreach (((PageCache cache, uint tdefPage), AutoNumberMark mark) in marks)
        {
            uint stored;
            using (PagePin? tdef = cache.Pin(tdefPage).Pin)
            {
                if (tdef is null || tdef.Bytes.Length != d.PageSize || tdef.Bytes[d.DataPage.Kind.Offset] != 0x02)
                {
                    return null;
                }
                stored = (uint)d.TableDef.AutoNumber.Read(tdef.Bytes);
            }
            if (!mark.IsLostAgainst(stored))
            {
                if (top.Level == 1
                    && AccdbHeader(cache) is true
                    && mark.Increment == 1
                    && !mark.Reseed
                    && mark.Unrecorded is null
                    && TookGlobalMapPage(top, cache)
                    && HasCommitCounterHeader(cache))
                {
                    alreadyPersistedGlobalMapFile = cache;
                }
                continue;
            }
            bool isAccdb = AccdbHeader(cache) is true;
            bool isJet4Mdb = !isAccdb && Jet4MdbHeader(cache);
            bool cacheTookPage = TookGlobalMapPage(top, cache);
            if (isJet4Mdb)
            {
                // Recorded Jet 4 MDB Rollback AutoNumber cases:
                // - single clean SQL INSERT ... SELECT taking a new page (evidence/r-q27-autonumber-txn/ins-txn-rb-mdb),
                // - single-row SQL INSERT ... VALUES taking a new page in depth-1 BeginTrans
                //   (evidence/r-q75-lab-ready-gate/mdb-readonly-rollback-large-dynaset-and-lval-accdb 1ca78a405e.a1 calls 80-83),
                // - existing-page depth-1 BeginTrans followed by a plain-INSERT 3022 duplicate refusal
                //   (1ca78a405e.a1 calls 52-64), or
                // - existing-page depth-1 BeginTrans with generated unit-increment AutoNumber inserts across one or more
                //   tables on one Jet 4 MDB file via dynaset AddNew and/or SQL INSERT (writing each table's TableDef +0x14
                //   in one commit, +1 on page 0 +3586, no page 1 or Close commit:
                //   evidence/r-q97-ready-gate/xproc-catalog-visibility-and-relation-type-pairs-accdb-mdb e0c88af29b.a1
                //   calls 373..416, mdb-rel-after -> mdb-after-cnt-rb).
                bool recordedJet4MdbSingle = top.Level == 1
                    && marks.Count == 1
                    && mark.Increment == 1
                    && !mark.Reseed
                    && mark.Unrecorded is null
                    && top.Changes.Count > 0
                    && top.Changes.TrueForAll(c => c.Kind == RowChangeKind.Insert && c.Table.Table.FirstPage == tdefPage && ReferenceEquals(c.Physical?.File, cache))
                    && ((cacheTookPage && top.StatementCount == 1 && (!top.HasNonInsertSelectWork || (!mark.Explicit && top.Changes.Count == 1)))
                        || (!cacheTookPage && !mark.Explicit && mark.PlainInsertDuplicateRefusal));
                bool recordedJet4MdbExistingInserts = top.Level == 1
                    && !cacheTookPage
                    && !IsExclusiveSession(cache)
                    && !top.FlushedTableDefOnPeerConflict
                    && top.StatementTableDefPages is not { Count: > 0 }
                    && top.RolledBackNonAutoCloseCommits is not { Count: > 0 }
                    && top.SchemaChangedCaches is not { Count: > 0 }
                    && top.PropertyTxnRollbacks is not { Count: > 0 }
                    && top.Changes.Count > 0
                    && top.Changes.TrueForAll(c =>
                        c.Kind == RowChangeKind.Insert
                        && c.Physical is { File: var changeFile, AllocatedGlobalMapPages.Count: 0, ConsumedReservedPages.Count: 0 }
                        && ReferenceEquals(changeFile, cache)
                        && marks.ContainsKey((cache, c.Table.Table.FirstPage)))
                    && marks.All(kv =>
                        ReferenceEquals(kv.Key.Cache, cache)
                        && kv.Value.Increment == 1
                        && !kv.Value.Reseed
                        && !kv.Value.Explicit
                        && kv.Value.Unrecorded is null
                        && !kv.Value.CheckConstraintRollbackOnly
                        && !kv.Value.PlainInsertDuplicateRefusal
                        && top.Changes.Exists(c =>
                            c.Table.Table.FirstPage == kv.Key.TableDefPage
                            && c.Ticket is { } tk
                            && unchecked((uint)(int)tk.Value) == kv.Value.Value));
                if (!recordedJet4MdbSingle && !recordedJet4MdbExistingInserts)
                {
                    return new ResolutionOutcome(
                        null,
                        MutationOpen.CounterWrite,
                        $"Rollback after an AutoNumber consumed on TableDef page {tdefPage} in a Jet 4 MDB file is recorded only for single-table new-page INSERT (evidence/r-q27-autonumber-txn/ins-txn-rb-mdb), existing-page plain-INSERT 3022 (evidence/r-q75-lab-ready-gate/mdb-readonly-rollback-large-dynaset-and-lval-accdb), or depth-1 existing-page generated AutoNumber inserts (evidence/r-q97-ready-gate/xproc-catalog-visibility-and-relation-type-pairs-accdb-mdb)");
                }
            }
            // cxb6 (evidence/r-q45-querydef-stream-rollback/rb-exp-an-begintrans-rollback-accdb):
            // an explicit unit-increment AutoNumber reseed from a rolled-back 3022 statement on an existing ACCDB
            // page inside depth-1 BeginTrans writes AutoNumber word only (+1 on page 0) on outer Rollback.
            bool admittedReseed = mark.Reseed
                && top.Level == 1
                && isAccdb
                && mark.Increment == 1
                && mark.Unrecorded is null
                && !cacheTookPage;
            if (mark.Unrecorded is not null
                || (mark.Reseed && !admittedReseed)
                || (file is not null && !ReferenceEquals(file, cache))
                || (!isAccdb && !isJet4Mdb))
            {
                return null;
            }
            file = cache;
            tookPage |= cacheTookPage;
            words.Add((tdefPage, mark.Value, admittedReseed));
        }
        if (file is not null)
        {
            write = new RolledBackAutoNumbers(file, words, tookPage);
        }
        return null;
    }

    private static bool TookGlobalMapPage(ExplicitFrame frame, PageCache cache) =>
        frame.GlobalMapAllocatedCaches?.Contains(cache) == true
        || frame.RolledBackGlobalMapAllocations?.Contains(cache) == true;

    /// <summary>
    /// The Rollback's commit: each TableDef's AutoNumber word (+1 on page 0), plus page 1 unchanged and a Close commit
    /// (<see cref="NeedsCloseCommit"/>, +2 total) when <see cref="RolledBackAutoNumbers.TookPage"/> is true
    /// (<c>evidence/r-q18-statements/ins-clean-fail-txn-rollback</c>,
    /// <c>evidence/r-q27-autonumber-txn/ins-one-existing-txn-rb</c>, <c>ins-four-existing-txn-rb</c>,
    /// <c>rs-addnew-txn-rb-existing</c>, <c>rs-addnew-txn-rb-newpage</c>, <c>ins-dup-plain-txn-rb</c>,
    /// <c>ins-txn-rb-counter-100-5</c>, <c>ins-txn-rb-mdb</c>, <c>ins-nested-inner-rb-outer-rb</c>).
    /// </summary>
    private ResolutionOutcome WriteRolledBackAutoNumbers(RolledBackAutoNumbers write, int resolvedChanges)
    {
        FormatDescriptor d = FormatDescriptor.Jet4Family;
        bool page1 = write.TookPage && HasCommitCounterHeader(write.File);
        List<PageEdit> edits = [];
        List<LockResource> footprint = [];
        if (page1)
        {
            edits.Add(new PageEdit(d.Map.GlobalMapPage, NoOpPageDelta.Instance, PageRole.Map));
            footprint.Add(new LockResource(d.Map.GlobalMapPage, LockPurpose.Map));
        }
        foreach ((uint tdefPage, uint value, bool reseed) in write.Words)
        {
            edits.Add(new PageEdit(tdefPage, new TableDefCountsDelta(0, value, [], [], d, reseedAutoNumber: reseed), PageRole.Catalog));
            footprint.Add(new LockResource(tdefPage, LockPurpose.TableDef));
        }
        (MutationOpen open, string? detail) = PublishNonTransactional(write.File, edits, footprint, CommitMode.Immediate, MutationErrorSource.Workspace, out MutationError? pubError);
        if (pubError is not null || open != MutationOpen.None)
        {
            return new ResolutionOutcome(pubError, open, detail, resolvedChanges);
        }
        if (page1)
        {
            _allocatedGlobalMap.Add(write.File);
        }
        return new ResolutionOutcome(ResolvedChanges: resolvedChanges);
    }

    /// <summary>The counters a statement's refused INSERT reached: one file, each TableDef page's words, whether a new page was taken, whether the target has an AutoNumber column, and the planned page-1 extent steps when a new page was taken.</summary>
    private sealed record StatementCounters(
        PageCache File,
        List<(uint TableDefPage, TableDefCounterSnapshotDelta Snapshot)> Snapshots,
        bool TookPage,
        bool HasAutoNumberTarget,
        PageAllocator.RollbackExtentPlan? ExtentPlan = null,
        bool AllowMdbSharedRollbackExtent = false);

    /// <summary>
    /// Rollback of the level a SQL statement opened for itself (a multi-row INSERT ... SELECT or DELETE with
    /// dbFailOnError); it is always rolled back. After a recorded refusal (R-TXN-1 TXN-STMT, R-CRASH-1 CRASH-ORDER;
    /// <c>evidence/r-q18-statements/</c>, <c>evidence/r-q27-autonumber-txn/</c>,
    /// <c>evidence/r-q29-stmt-rollback-counters/</c>), the reached TableDef counters and page-1 extent steps are written
    /// as they stood: outside a transaction, Group 1 inside Execute runs whenever the target has an AutoNumber column or
    /// the statement took a new page (reserving the 32-page extent in page 1 and/or writing TableDef offset 20), Group 2
    /// at statement end frees rolled-back allocated page bit(s) and writes the reached TableDef counters, and Close
    /// returns the unused extent when a page was taken (+1 existing no-AutoNumber, +2 existing AutoNumber, +3 new page).
    /// Inside an explicit transaction, the reached counters join the enclosing level and publish at outer CommitTrans.
    /// Any unrecorded case completes the rollback without writing counters and records the named refusal in
    /// <see cref="_statementFailure"/>.
    /// </summary>
    private ResolutionOutcome RollbackStatementFrame(ExplicitFrame top)
    {
        int resolved = top.Changes.Count;
        FormatDescriptor d = FormatDescriptor.Jet4Family;
        StatementCounters? counters = PlanStatementCounters(top, out ResolutionOutcome? limitation);
        Consume(top.Changes);
        UnindexChanges(top.Changes);
        if (_frames.Count > 0)
        {
            // The statement's AutoNumbers stay consumed in the enclosing level. For an admitted depth-1 ACCDB
            // existing-page explicit AutoNumber 3022 statement (cxb6: rb-exp-an-begintrans-rollback-accdb), preserve
            // the mark as recorded so an outer Rollback writes TableDef offset 20 only (+1 on page 0).
            bool preserveExplicitReseed = limitation is null
                && counters is not null
                && counters.HasAutoNumberTarget
                && !counters.TookPage
                && _frames.Count == 1
                && AccdbHeader(counters.File) is true
                && top.ConsumedAutoNumbers?.Values.Any(m => m.Explicit && m.Reseed && m.Increment == 1 && m.Unrecorded is null) == true;
            _frames[^1].MergeAutoNumbersFrom(top, preserveExplicitReseed ? null : "a SQL statement whose own level was rolled back");
            foreach (FileParticipant p in _participants.Values)
            {
                p.RollbackScope();
            }
            if (limitation is not null)
            {
                top.RestoreExplicitCounters();
                RestoreStatementCounters(_statementInitialCounters);
                _statementFailure = limitation;
                return new ResolutionOutcome(ResolvedChanges: resolved);
            }
            if (counters is null)
            {
                top.RestoreExplicitCounters();
                return new ResolutionOutcome(ResolvedChanges: resolved);
            }
            {
                FileParticipant parent = EnsureParticipant(counters.File);
                foreach ((uint tdefPage, TableDefCounterSnapshotDelta snap) in counters.Snapshots)
                {
                    EditResult edited = parent.Edit(tdefPage, snap);
                    if (!edited.Succeeded)
                    {
                        top.RestoreExplicitCounters();
                        RestoreStatementCounters(_statementInitialCounters);
                        _statementFailure = new ResolutionOutcome(null, MutationOpen.Publication, $"TableDef page {tdefPage} could not take the counters the statement reached: {edited.Failure} {edited.Detail}");
                        return new ResolutionOutcome(ResolvedChanges: resolved);
                    }
                    _sideEffectRoles[(counters.File, tdefPage)] = PageRole.Catalog;
                }
                if (counters.TookPage && AccdbHeader(counters.File) is true)
                {
                    uint globalMapPage = d.Map.GlobalMapPage;
                    if (!parent.Overlay.ContainsChangedPage(globalMapPage))
                    {
                        EditResult mapEdit = parent.Edit(globalMapPage, NoOpPageDelta.Instance);
                        if (!mapEdit.Succeeded)
                        {
                            top.RestoreExplicitCounters();
                            RestoreStatementCounters(_statementInitialCounters);
                            _statementFailure = new ResolutionOutcome(null, MutationOpen.Publication, $"page {globalMapPage} could not join the counters' commit: {mapEdit.Failure} {mapEdit.Detail}");
                            return new ResolutionOutcome(ResolvedChanges: resolved);
                        }
                        _sideEffectRoles[(counters.File, globalMapPage)] = PageRole.Map;
                    }
                    _frames[^1].RolledBackGlobalMapAllocations ??= [];
                    _frames[^1].RolledBackGlobalMapAllocations!.Add(counters.File);
                }
                top.ApplyPendingCounterReseed();
            }
            return new ResolutionOutcome(ResolvedChanges: resolved);
        }

        // Outside a transaction: drop every data, index and map edit.
        // Group 1 (inside Execute) runs whenever the target has an AutoNumber column or the statement took a new page
        // (evidence/r-q29-stmt-rollback-counters/noan-dup-row2-existing-live, noan-dup-row2-newpage-live,
        // exp-sel-eq-dup2-live): on ACCDB it reserves the 32-page extent in page 1 (when a page was taken) and writes
        // the AutoNumber word on TableDef (when the target has an AutoNumber column), leaving RowCount and
        // UniqueEntryCount for Group 2; on Jet 4 MDB (no live record) page 1 stays unchanged. Group 2 (staged for
        // statement end) frees the rolled-back allocated page bit(s) in page 1 (ACCDB) and writes the reached TableDef
        // counter snapshot. Close returns the remaining unused extent bits (+1 existing no-AutoNumber, +2 existing
        // AutoNumber, +3 new page).
        foreach (EditFrame e in _edits.ToArray())
        {
            e.DropForRollback();
        }
        ReleaseLocks(LockLifetime.Transaction);
        RestoreOrReleaseParticipants(top, _statementScopedParticipants);
        RestoreOrClearDepth0Metadata(top, clearLazyBurstsWhenNoBaseline: false);
        if (limitation is not null)
        {
            top.RestoreExplicitCounters();
            RestoreStatementCounters(_statementInitialCounters);
            _statementFailure = limitation;
            return new ResolutionOutcome(ResolvedChanges: resolved);
        }
        if (counters is null)
        {
            top.RestoreExplicitCounters();
            return new ResolutionOutcome(ResolvedChanges: resolved);
        }
        {
            bool isJet4Mdb = Jet4MdbHeader(counters.File);
            bool page1 = counters.TookPage && HasCommitCounterHeader(counters.File);
            List<PageEdit> group1Edits = [];
            List<LockResource> group1Footprint = [];
            List<PageEdit> group2Edits = [];
            List<LockResource> group2Footprint = [];
            if (page1)
            {
                if (counters.ExtentPlan is { } extent)
                {
                    group1Edits.AddRange(extent.ReserveEdits);
                    group2Edits.AddRange(extent.FreeAllocatedEdits);
                }
                else
                {
                    group1Edits.Add(new PageEdit(d.Map.GlobalMapPage, NoOpPageDelta.Instance, PageRole.Map));
                    group2Edits.Add(new PageEdit(d.Map.GlobalMapPage, NoOpPageDelta.Instance, PageRole.Map));
                }
                group1Footprint.Add(new LockResource(d.Map.GlobalMapPage, LockPurpose.Map));
                group2Footprint.Add(new LockResource(d.Map.GlobalMapPage, LockPurpose.Map));
            }
            foreach ((uint tdefPage, TableDefCounterSnapshotDelta snap) in counters.Snapshots)
            {
                if (counters.HasAutoNumberTarget)
                {
                    group1Edits.Add(new PageEdit(tdefPage, new TableDefCountsDelta(0, snap.AutoNumber, [], [], d, reseedAutoNumber: true), PageRole.Catalog));
                    group1Footprint.Add(new LockResource(tdefPage, LockPurpose.TableDef));
                }
                group2Edits.Add(new PageEdit(tdefPage, snap, PageRole.Catalog));
                group2Footprint.Add(new LockResource(tdefPage, LockPurpose.TableDef));
            }
            if (counters.HasAutoNumberTarget || page1)
            {
                (MutationOpen open1, string? detail1) = PublishNonTransactional(counters.File, group1Edits, group1Footprint, CommitMode.Immediate, MutationErrorSource.Database, out MutationError? err1);
                if (err1 is not null || open1 != MutationOpen.None)
                {
                    top.RestoreExplicitCounters();
                    if (!_unresolved.Contains(counters.File))
                    {
                        RestoreStatementCounters(_statementInitialCounters);
                    }
                    _statementFailure = new ResolutionOutcome(err1, open1, detail1);
                    return new ResolutionOutcome(ResolvedChanges: resolved);
                }
            }
            top.ApplyPendingCounterReseed();
            if (page1)
            {
                // Once Group 1 is on disk, track its Close obligation immediately so that even if
                // RecordStatementSideEffect fails, EndStatement's Publish fails, or AbortStatement runs, Close still
                // returns the full extent (ACCDB) or emits the closing commit (Jet 4 MDB). Register rollback-extent
                // ownership on PageCache whenever counters.ExtentPlan holds an unreturned extent on page 1.
                _allocatedGlobalMap.Add(counters.File);
                if (isJet4Mdb && !counters.AllowMdbSharedRollbackExtent)
                {
                    _jet4MdbRollbackPending.Add(counters.File);
                }
                if (counters.ExtentPlan is { } ext)
                {
                    _rollbackExtentPending.Add(counters.File);
                    counters.File.RegisterRollbackExtentOwner(Locker);
                    if (!isJet4Mdb || counters.AllowMdbSharedRollbackExtent)
                    {
                        SharedRollbackExtent.StageGroup1(counters.File, ext.UnusedExtentPages);
                    }
                    _reservedExtent.Add(counters.File);
                    if (!_releaseAtClose.TryGetValue(counters.File, out List<uint>? closePages))
                    {
                        _releaseAtClose[counters.File] = closePages = [];
                    }
                    var closeSeen = new PageDedupSet(closePages);
                    for (int ai = 0; ai < ext.AllocatedPages.Count; ai++)
                    {
                        uint page = ext.AllocatedPages[ai];
                        if (closeSeen.Add(page))
                        {
                            closePages.Add(page);
                        }
                    }
                    for (int ui = 0; ui < ext.UnusedExtentPages.Count; ui++)
                    {
                        uint page = ext.UnusedExtentPages[ui];
                        if (closeSeen.Add(page))
                        {
                            closePages.Add(page);
                        }
                    }
                    _pendingGroup2AllocatedPages[counters.File] = [.. ext.AllocatedPages];
                }
                _statementRollbackGroup2File = counters.File;
            }
            (MutationOpen open2, string? detail2) = RecordStatementSideEffect(counters.File, group2Edits, group2Footprint, MutationErrorSource.Database, out MutationError? err2, allowJet4Mdb: isJet4Mdb, allowDuringRollbackExtent: page1);
            if (err2 is not null || open2 != MutationOpen.None)
            {
                if (page1)
                {
                    _pendingGroup2AllocatedPages.Remove(counters.File);
                    _statementRollbackGroup2File = null;
                }
                if (top.BaselineScopedParticipants is { Count: > 0 } || _statementScopedParticipants is { Count: > 0 })
                {
                    var kept = new HashSet<FileParticipant>(ReferenceEqualityComparer.Instance);
                    if (top.BaselineScopedParticipants is { Count: > 0 } baselineKeep)
                    {
                        kept.UnionWith(baselineKeep);
                    }
                    if (_statementScopedParticipants is { Count: > 0 } stmtKeep)
                    {
                        kept.UnionWith(stmtKeep);
                    }
                    foreach (FileParticipant p in _participants.Values.ToArray())
                    {
                        if (!kept.Contains(p) && !_unresolved.Contains(p.Cache))
                        {
                            p.Dispose();
                            _participants.Remove(p.Cache);
                        }
                    }
                    RestoreOrClearDepth0Metadata(top, clearLazyBurstsWhenNoBaseline: false);
                }
                else
                {
                    ReleaseParticipants();
                    ReleaseLocks(LockLifetime.UntilPublished);
                    _sideEffectRoles.Clear();
                }
                _statementHasSideEffect = false;
                _statementFailure = new ResolutionOutcome(err2, open2, detail2);
                return new ResolutionOutcome(ResolvedChanges: resolved);
            }
        }
        return new ResolutionOutcome(ResolvedChanges: resolved);
    }

    /// <summary>
    /// Decide, before the statement's level is dropped, what its Rollback writes (qualified.md R-TXN-1 TXN-STMT):
    /// nothing for a level with no rows and no counters, or one of UPDATE or DELETE changes; the reached counters
    /// (<see cref="StatementCounters"/>) for:
    /// <list type="bullet">
    /// <item>External depth 0 on ACCDB with no AutoNumber column (existing or new page) after 3022, 3201, 3314, or 3316
    /// (<c>evidence/r-q29-stmt-rollback-counters/noan-dup-row1-uk-existing</c>, <c>noan-dup-row2-uk-existing</c>,
    /// <c>noan-dup-row2-existing-live</c>, <c>noan-req-3314-existing</c>, <c>noan-fk-3201-existing</c>,
    /// <c>noan-val-3316-existing</c>, <c>noan-dup-row2-newpage</c>, <c>noan-dup-row2-newpage-live</c>,
    /// <c>noan-dup-twopages</c>, <c>noan-req-3314-newpage</c>, <c>noan-fk-3201-newpage</c>,
    /// <c>noan-val-3316-newpage</c>);</item>
    /// <item>External depth 0 on Jet 4 MDB with no AutoNumber column (existing or new page) after 3022
    /// (<c>noan-dup-row2-mdb-existing</c>, <c>noan-dup-row2-mdb-newpage</c>);</item>
    /// <item>External depth 0 on ACCDB with a consumed generated unit-increment AutoNumber (existing or new page) after
    /// 3022, 3201, 3314, 3316, or 3464 (<c>evidence/r-q18-statements/ins-dup-fail</c>,
    /// <c>evidence/r-q27-autonumber-txn/ins-dup-fail-existing</c>, <c>ins-dup-fail-two-pages</c>,
    /// <c>ins-fk-3201-fail</c>, <c>ins-req-3314-fail</c>, <c>ins-val-3316-fail</c>, <c>ins-conv-3464-fail</c>);</item>
    /// <item>External depth 0 on Jet 4 MDB with a consumed generated unit-increment AutoNumber taking a new page after
    /// 3022 (<c>ins-dup-fail-mdb</c>);</item>
    /// <item>External depth 0 on ACCDB with all-explicit unit-increment AutoNumbers on an existing page after earlier
    /// accepted row(s) and 3022 (<c>exp-sel-below-dup2-existing</c>, <c>exp-sel-below-pk-dup2-existing</c>,
    /// <c>exp-sel-eq-dup2-existing</c>, <c>exp-sel-eq-dup2-live</c>, <c>exp-sel-above-dup2-existing</c>);</item>
    /// <item>Inside an explicit transaction on ACCDB with no explicit AutoNumber after 3022 or 3201
    /// (<c>ins-dup-fail-txn</c>, <c>evidence/r-txn-1/stmt-fk-counter-fail-d1</c>,
    /// <c>evidence/r-def-cat-txn/txn-stmt-compound-relation-fail</c>).</item>
    /// </list>
    /// Every Open-list and unrecorded neighbour refuses by name (<see cref="MutationOpen.CounterWrite"/>): explicit
    /// AutoNumber values on a new page, in MDB, inside <c>BeginTrans</c>, mixed with generated values, on the first row,
    /// or under another increment; MDB 3314, 3201 and 3316 without an AutoNumber column; MDB with a generated AutoNumber
    /// on an existing page; 3464 without an AutoNumber column; non-1 increment; several files; or an unrecorded refusal.
    /// </summary>
    private StatementCounters? PlanStatementCounters(ExplicitFrame top, out ResolutionOutcome? limitation)
    {
        limitation = null;
        if (Publisher is null
            || (top.Changes.Count == 0 && top.StatementTableDefPages is not { Count: > 0 })
            || top.Changes.Exists(c => c.Kind != RowChangeKind.Insert))
        {
            return null;
        }
        HashSet<PageCache> files = [];
        HashSet<uint> tdefPages = [];
        SortedSet<uint> allocatedPages = [];
        ulong baseExtentPages = 0;
        bool tookPage = false;
        bool consumedReserved = false;
        bool hasAutoNumberTarget = top.HasAutoNumberTarget;
        bool hasExplicitAutoNumber = top.ConsumedAutoNumbers?.Values.Any(m => m.Explicit || m.Reseed) == true;
        bool hasGeneratedAutoNumber = top.HasGeneratedAutoNumber;
        foreach (AcceptedRowChange change in top.Changes)
        {
            if (change.Table.AutoNumber is { } autoCol)
            {
                hasAutoNumberTarget = true;
                if (autoCol.Ordinal < change.Assigned.Count && change.Assigned[autoCol.Ordinal])
                {
                    hasExplicitAutoNumber = true;
                }
                else
                {
                    hasGeneratedAutoNumber = true;
                }
            }
            if (change.Physical is not { } physical)
            {
                continue;
            }
            files.Add(physical.File);
            tookPage |= AllocatesGlobalMapPage(physical);
            if (physical.ConsumedReservedPages.Count > 0)
            {
                consumedReserved = true;
            }
            if (physical.AllocatedGlobalMapPages.Count > physical.ConsumedReservedPages.Count)
            {
                tookPage = true;
                for (int ai = 0; ai < physical.AllocatedGlobalMapPages.Count; ai++)
                {
                    uint pg = physical.AllocatedGlobalMapPages[ai];
                    if (!physical.ConsumedReservedPages.Contains(pg))
                    {
                        allocatedPages.Add(pg);
                    }
                }
                if (physical.BaseExtentPages > 0 && (baseExtentPages == 0 || physical.BaseExtentPages < baseExtentPages))
                {
                    baseExtentPages = physical.BaseExtentPages;
                }
            }
            foreach (PageEdit e in physical.Edits)
            {
                if (e.Role == PageRole.Catalog && e.Delta is TableDefCountsDelta)
                {
                    tdefPages.Add(e.Page);
                }
            }
        }
        foreach ((PageCache sideCache, uint sidePage) in top.StatementTableDefPages ?? [])
        {
            files.Add(sideCache);
            tdefPages.Add(sidePage);
        }
        bool hasConsumedAutoNumber = top.ConsumedAutoNumbers is { Count: > 0 };
        hasAutoNumberTarget |= hasConsumedAutoNumber;
        bool nonUnitIncrement = top.ConsumedAutoNumbers?.Values.Any(m => m.Increment != 1) == true;
        PageCache? file = files.Count == 1 ? files.First() : null;
        bool isAccdbOrHeaderless = file is not null && AccdbHeader(file) is not false;
        bool isJet4Mdb = file is not null && Jet4MdbHeader(file);
        bool inExplicitTxn = _frames.Count > 0;
        // evidence/r-q68-ready-gate/adox-autogenerate-and-ado-ddl-guid-accdb (4081d67d77.a1 calls 121-127):
        // A rolled-back INSERT ... SELECT hitting a CHECK constraint (ACCDB), or 3201/3314/3316 on ACCDB or Jet 4 MDB
        // (evidence/r-q76-lab-ready-gate/calc-decimal00-avg-currency-and-joined-delete 6e2891041b.a1 calls 180-190,
        // 229-240), at external depth 0 after earlier rows took page(s) from an existing session-reserved extent
        // persists the TableDef counters (+1 commit) and leaves the reserved extent untouched for Close.
        bool admittedCheckReserved = !inExplicitTxn
            && !tookPage
            && !hasAutoNumberTarget
            && ((isAccdbOrHeaderless && _statementRefusal == MutationError.RuleWithoutText && _statementRefusalIsCheckConstraint)
                || ((isAccdbOrHeaderless || isJet4Mdb)
                    && _statementRefusal is MutationError.RelatedRecordRequired or MutationError.Required or MutationError.RuleWithText))
            && top.Changes.Count > 0;
        string? unrecorded = file is null ? $"{files.Count} files" : null;
        unrecorded ??= nonUnitIncrement ? "a non-1 AutoNumber increment" : null;
        unrecorded ??= consumedReserved && !admittedCheckReserved
            ? "consuming a session reserved extent page in a rolled-back statement"
            : null;

        if (unrecorded is null && !isAccdbOrHeaderless)
        {
            // Jet 4 MDB statement Rollback counters are recorded at external depth 0 (plus depth-1 non-AutoNumber 3022 after earlier accepted rows):
            // - after 3022: no AutoNumber column (existing or new page: noan-dup-row2-mdb-existing, noan-dup-row2-mdb-newpage;
            //   depth-1 existing page after earlier accepted rows: r-txn-1/stmt-unique-middle-fail-d1-mdb #12),
            //   consumed generated unit-increment AutoNumber taking a new page (ins-dup-fail-mdb), or
            //   all-explicit unit-increment AutoNumbers after earlier accepted row(s) on existing or new page
            //   (cxb6: rb-exp-an-existing-mdb, rb-exp-an-newpage-mdb);
            // - after 3201/3314/3316 without an AutoNumber column after earlier accepted row(s)
            //   (evidence/r-q76-lab-ready-gate/calc-decimal00-avg-currency-and-joined-delete calls 229-244);
            // - after 3317 textless field ValidationRule without an AutoNumber column taking a new page after earlier
            //   accepted row(s) (evidence/r-q42-field-rule-and/multirow-mdb calls 26, 47: +3 commits, TDEF +1/+1).
            bool admittedMdbExplicit = hasExplicitAutoNumber
                && !hasGeneratedAutoNumber
                && top.Changes.Count > 0;
            bool admittedMdbNonAutoOther = !hasAutoNumberTarget
                && (_statementRefusal is MutationError.RelatedRecordRequired or MutationError.Required or MutationError.RuleWithText
                    || (_statementRefusal == MutationError.RuleWithoutText
                        && _statementRefusalIsFieldRule
                        && tookPage
                        && !consumedReserved))
                && top.Changes.Count > 0;
            // evidence/r-txn-1/stmt-unique-middle-fail-d1-mdb (3ae613fae3.a1 #12), backed by kept-page counters in
            // r-q29-stmt-rollback-counters/noan-dup-row2-mdb-existing: depth-1 BeginTrans Jet 4 MDB non-AutoNumber
            // dbFailOnError 3022 after earlier accepted rows on existing pages merges the reached TableDef counter snapshot into the outer level.
            bool admittedMdbDepth1NonAutoDup = isJet4Mdb
                && _frames.Count == 1
                && !tookPage
                && !hasAutoNumberTarget
                && _statementRefusal == MutationError.Duplicate
                && top.Changes.Count > 0;
            bool admittedMdb = admittedMdbDepth1NonAutoDup
                || (isJet4Mdb
                    && !inExplicitTxn
                    && ((_statementRefusal == MutationError.Duplicate
                            && (!hasAutoNumberTarget
                                || (!hasExplicitAutoNumber && hasConsumedAutoNumber && tookPage)
                                || admittedMdbExplicit))
                        || admittedMdbNonAutoOther));
            if (!admittedMdb)
            {
                if (isJet4Mdb && hasExplicitAutoNumber)
                {
                    unrecorded = "an explicit AutoNumber in an MDB file";
                }
                else if (isJet4Mdb && !inExplicitTxn && hasAutoNumberTarget && !tookPage && _statementRefusal == MutationError.Duplicate)
                {
                    unrecorded = "a Jet 4 MDB file with a generated AutoNumber on an existing page";
                }
                else
                {
                    unrecorded = "an MDB file";
                }
            }
        }
        if (unrecorded is null && hasExplicitAutoNumber)
        {
            // Explicit AutoNumber values in a statement Rollback are recorded for unit increment, all-explicit rows
            // after earlier accepted row(s), and 3022:
            // - external depth 0 on ACCDB (existing or new page: exp-sel-*, cxb6 rb-exp-an-newpage-accdb)
            // - external depth 0 on Jet 4 MDB (existing or new page: cxb6 rb-exp-an-existing-mdb, rb-exp-an-newpage-mdb)
            // - depth-1 BeginTrans on ACCDB existing page (cxb6 rb-exp-an-begintrans-commit-accdb, rb-exp-an-begintrans-rollback-accdb).
            // Open: BeginTrans + new-page explicit AutoNumber 3022; depth >= 2 BeginTrans; non-1 increment; mixed with
            // generated values; first row; non-3022 refusal.
            if (inExplicitTxn && (!isAccdbOrHeaderless || _frames.Count > 1 || tookPage))
            {
                unrecorded = tookPage
                    ? "an explicit AutoNumber taking a new data page inside BeginTrans"
                    : "an explicit AutoNumber inside BeginTrans";
            }
            else if (hasGeneratedAutoNumber)
            {
                unrecorded = "an explicit or reseeded AutoNumber mixed with generated AutoNumbers";
            }
            else if (top.Changes.Count == 0)
            {
                unrecorded = "an explicit or reseeded AutoNumber on the first row";
            }
            else if (_statementRefusal != MutationError.Duplicate)
            {
                unrecorded = _statementRefusal is int n
                    ? $"an explicit AutoNumber after refusal {n}"
                    : "an explicit AutoNumber on a stop of the statement itself";
            }
        }
        if (unrecorded is null && !inExplicitTxn && hasAutoNumberTarget && !hasConsumedAutoNumber)
        {
            unrecorded = "an AutoNumber table with no consumed AutoNumber";
        }
        bool isRecordedRefusal = inExplicitTxn
            ? _statementRefusal is MutationError.Duplicate or MutationError.RelatedRecordRequired
            : hasAutoNumberTarget
                ? _statementRefusal is MutationError.Duplicate
                    or MutationError.RelatedRecordRequired
                    or MutationError.Required
                    or MutationError.RuleWithText
                    or 3464
                    or 11 // evidence/r-q18-statements/ins-div0-fail (56cs): division by zero on row 3 persists RowCount=2, AutoNumber=3 & +3 page-0 commits across Execute+Close
                : _statementRefusal is MutationError.Duplicate
                    or MutationError.RelatedRecordRequired
                    or MutationError.Required
                    or MutationError.RuleWithText
                    || (_statementRefusal == MutationError.RuleWithoutText
                        && _statementRefusalIsCheckConstraint
                        && isAccdbOrHeaderless
                        && (tookPage || consumedReserved)
                        && top.Changes.Count > 0)
                    // evidence/r-q42-field-rule-and/multirow-accdb, multirow-mdb (calls 26, 47):
                    // non-AutoNumber depth-0 multi-row INSERT ... SELECT taking a new data page that fails with
                    // textless field ValidationRule 3317 after earlier row(s) writes +3 commits and TDEF counts (+1/+1).
                    // Table-level textless ValidationRule 3317 remains refused (MutationOpen.CounterWrite).
                    || (_statementRefusal == MutationError.RuleWithoutText
                        && _statementRefusalIsFieldRule
                        && (isAccdbOrHeaderless || isJet4Mdb)
                        && tookPage
                        && !consumedReserved
                        && top.Changes.Count > 0);
        unrecorded ??= !isRecordedRefusal
            ? (_statementRefusal is int number
                ? (top.Changes.Count > 0
                    ? $"refusal {number} after earlier rows"
                    : (!hasAutoNumberTarget ? $"refusal {number} on a table with no AutoNumber column" : $"refusal {number}"))
                : "a stop of the statement itself after earlier rows")
            : null;
        if (unrecorded is null && !_participants.TryGetValue(file!, out _))
        {
            unrecorded = "counters this Workspace cannot read";
        }
        if (unrecorded is not null)
        {
            limitation = new ResolutionOutcome(null, MutationOpen.CounterWrite, $"a refused INSERT rolled back with {unrecorded}: its TableDef counters are not recorded, so none are written (qualified.md, the r-q18, r-q27 and r-q29 statement-publication notes)");
            return null;
        }
        FormatDescriptor d = FormatDescriptor.Jet4Family;
        // evidence/r-q76-lab-ready-gate/calc-decimal00-avg-currency-and-joined-delete (6e2891041b.a1 calls 229-247,
        // after-mdb-smp88-open, after-mdb-final-close): a depth-0 non-AutoNumber Jet 4 MDB INSERT ... SELECT failing
        // 3201/3314/3316 after taking a new page reserves the 32-page extent on page 1, frees the rolled-back page in
        // Group 2, and activates the owning Workspace's SharedRollbackExtent for subsequent DML and CreateQueryDef.
        bool allowMdbSharedRollbackExtent = !inExplicitTxn
            && tookPage
            && isJet4Mdb
            && !IsExclusive(file!)
            && !hasAutoNumberTarget
            && _statementRefusal is MutationError.RelatedRecordRequired or MutationError.Required or MutationError.RuleWithText
            && top.Changes.Count > 0;
        PageAllocator.RollbackExtentPlan? extentPlan = null;
        if (!inExplicitTxn && tookPage && (AccdbHeader(file!) is true || (isJet4Mdb && (hasExplicitAutoNumber || allowMdbSharedRollbackExtent))))
        {
            ulong extentBase = Math.Max(baseExtentPages, file!.KnownExtentPages);
            var allocator = new PageAllocator(file!, d, extentBase);
            if (!allocator.TryPlanRollbackExtent(allocatedPages, out extentPlan, out string? extentFailure))
            {
                limitation = new ResolutionOutcome(null, MutationOpen.CounterWrite, $"a refused INSERT rolled back after taking a new page: {extentFailure}");
                return null;
            }
        }
        FileParticipant participant = _participants[file!];
        List<(uint TableDefPage, TableDefCounterSnapshotDelta Snapshot)> snapshots = [];
        foreach (uint tdefPage in tdefPages)
        {
            using PagePin? pin = participant.Overlay.Pin(tdefPage).Pin;
            if (pin is null || TableDefCounterSnapshotDelta.Capture(pin.Bytes, d) is not { } snap)
            {
                limitation = new ResolutionOutcome(null, MutationOpen.Publication, $"TableDef page {tdefPage}: the counters the statement reached cannot be read");
                return null;
            }
            snapshots.Add((tdefPage, snap));
        }
        return new StatementCounters(file!, snapshots, tookPage, hasAutoNumberTarget, extentPlan, allowMdbSharedRollbackExtent);
    }

    /// <summary>Workspace.Close: every level is rolled back (TXN-CLOSE: Close with 1, 2 or 3 levels returns without error).</summary>
    public void Close() => CloseCore(rollbackPolicy: null, driveRollbackIfIdleUnresolved: false);

    /// <summary>
    /// Close the Workspace and, if any participant requires resolution, drive a single owned live rollback under
    /// reserved cleanup I/O without starting a rival rollback (T-LOCK-56).
    /// </summary>
    public ResolutionReceipt? CloseWithResolution(ProgramPolicy? rollbackPolicy = null)
    {
        CloseCore(rollbackPolicy, driveRollbackIfIdleUnresolved: true);
        return LastRollbackReceipt;
    }

    private void CloseCore(ProgramPolicy? rollbackPolicy, bool driveRollbackIfIdleUnresolved)
    {
        ResolutionAttempt? active;
        bool sameThread;
        bool isCloseOwner = false;
        bool waitForExistingCloseOwner = false;
        List<PageCache> cachesToRestrict = [];

        lock (_resolutionLatch)
        {
            active = _activeResolutionAttempt;
            sameThread = active is not null && _activeCallerThreadId == Environment.CurrentManagedThreadId;
            if (active is not null)
            {
                active.CloseHandedOff = true;
                active.CancellationRequested = true;
                _ordinaryAdmissionClosed = true;
                if (rollbackPolicy is not null)
                {
                    _deferredCloseRollbackPolicy = rollbackPolicy;
                }
                Interlocked.Increment(ref _ownerGeneration);
                cachesToRestrict.AddRange(_activeCachesSnapshot);
                cachesToRestrict.AddRange(_unresolved);

                if (sameThread)
                {
                    _reentrantCloseDeferred = true;
                    if (!_closeAttemptClaimed)
                    {
                        _closeAttemptClaimed = true;
                        _closeDone.Reset();
                    }
                }
                else if (!_closeAttemptClaimed)
                {
                    _closeAttemptClaimed = true;
                    isCloseOwner = true;
                    _closeDone.Reset();
                }
                else
                {
                    waitForExistingCloseOwner = true;
                }
            }
            else if (_closeAttemptClaimed)
            {
                _ordinaryAdmissionClosed = true;
                cachesToRestrict.AddRange(_unresolved);
                waitForExistingCloseOwner = true;
            }
            else if (_unresolved.Count > 0 || _unresolvedAttempts.Count > 0)
            {
                _ordinaryAdmissionClosed = true;
                cachesToRestrict.AddRange(_unresolved);
                if (driveRollbackIfIdleUnresolved && _unresolvedAttempts.Count > 0)
                {
                    _closeAttemptClaimed = true;
                    isCloseOwner = true;
                    _deferredCloseRollbackPolicy = rollbackPolicy;
                    _closeDone.Reset();
                }
            }
        }

        foreach (PageCache c in cachesToRestrict)
        {
            c.CloseOrdinaryAdmission();
        }

        if (active is not null && sameThread)
        {
            // Reentrant Close inside active ResolveOutermost (T-LOCK-56, T-LOCK-58): never self-wait.
            return;
        }

        if (waitForExistingCloseOwner)
        {
            if (active is not null)
            {
                _resolutionIdle.Wait();
            }
            _closeDone.Wait();
            return;
        }

        if (active is not null)
        {
            _resolutionIdle.Wait();
        }

        if (isCloseOwner)
        {
            try
            {
                if (_unresolvedAttempts.Count > 0)
                {
                    ProgramPolicy? effectivePolicy;
                    lock (_resolutionLatch)
                    {
                        effectivePolicy = _deferredCloseRollbackPolicy ?? rollbackPolicy;
                    }
                    ResolveLiveRollback(policy: effectivePolicy, cancellation: CancellationToken.None);
                }
                CloseLocalState();
            }
            finally
            {
                lock (_resolutionLatch)
                {
                    _closeAttemptClaimed = false;
                    _deferredCloseRollbackPolicy = null;
                }
                _closeDone.Set();
            }
            return;
        }

        CloseLocalState();
    }

    private void CloseLocalState()
    {
        List<ExplicitFrame>? rolledBack = _frames.Count > 0 ? new List<ExplicitFrame>(_frames.Count) : null;
        while (_frames.Count > 0)
        {
            ExplicitFrame top = _frames[^1];
            _frames.RemoveAt(_frames.Count - 1);
            top.RestoreExplicitCounters();
            rolledBack!.Add(top);
            Consume(top.Changes);
            UnindexChanges(top.Changes);
        }
        foreach (EditFrame e in _edits.ToArray())
        {
            e.DropForRollback();
        }
        _lazyBursts.Clear();
        _lastLazyBurstWasInsert.Clear();
        _sideEffectRoles.Clear();
        _stagedCommitRemovals.Clear();
        _pendingCloseCommit.Clear();
        _pendingGroup2AllocatedPages.Clear();
        _statement = null;
        _statementChanges = 0;
        _statementRollbackGroup2File = null;
        _statementHasSideEffect = false;
        _statementExternalDepth = 0;
        _statementHasOwnLevel = false;
        _statementIsInsertSelect = false;
        _statementSpeculative = false;
        _statementRefusal = null;
        _statementRefusalIsCheckConstraint = false;
        _statementRefusalIsFieldRule = false;
        _statementFailure = null;
        _statementPendingStart = 0;
        _statementOuterCheckpoint = null;
        _statementScopedParticipants = null;
        _statementSavedSideEffectRoles = null;
        _statementSavedPendingCloseCommit = null;
        _statementLocks = null;
        _statementInitialCounters = null;
        ReleaseLocks(LockLifetime.Transaction);
        ReleaseParticipants();
        foreach (PageCache extentCache in _rollbackExtentPending)
        {
            extentCache.AbandonRollbackExtentOwner(Locker);
            SharedRollbackExtent.MarkBlocked(extentCache);
        }
        if (rolledBack is not null)
        {
            foreach (ExplicitFrame frame in rolledBack)
            {
                foreach (PopulationFamily pop in _populations)
                {
                    pop.OnTransactionRollback(frame);
                }
            }
            NotifyTableCursorsRollback();
        }
    }

    /// <summary>
    /// Begin the operation frame of one mutation (II-08 §3): 3003 from DAO.Recordset at depth 6 and 7
    /// (<see cref="MaxWriteDepth"/>). Outside any level it is an automatic operation whose success awaits publication.
    /// </summary>
    public OperationFrame? BeginOperation(out MutationError? refused) => BeginOperation(out refused, openScopes: true);

    private OperationFrame? BeginOperation(out MutationError? refused, bool openScopes)
    {
        if (_operation is not null)
        {
            throw new InvalidOperationException("One operation at a time per Workspace.");
        }
        if (_frames.Count > MaxWriteDepth)
        {
            refused = new MutationError(MutationError.TooManyTransactions, MutationErrorSource.Recordset);
            return null;
        }
        refused = null;
        _operation = new OperationFrame(this, scopesOpen: openScopes);
        if (openScopes)
        {
            foreach (FileParticipant p in _participants.Values)
            {
                p.Overlay.BeginScope();
                _operation.Scoped.Add(p);
            }
        }
        return _operation;
    }

    /// <summary>
    /// Begin the publication scope of one SQL action statement (<see cref="StatementScope"/>). One statement at a time per
    /// Workspace; a BeginTrans inside it comes before its first change.
    /// </summary>
    public StatementScope BeginStatement(bool isInsertSelect = false, bool speculative = false)
    {
        if (_statement is not null)
        {
            throw new InvalidOperationException("One statement at a time per Workspace.");
        }
        _statementChanges = 0;
        _statementHasSideEffect = false;
        _statementExternalDepth = _frames.Count;
        _statementHasOwnLevel = false;
        _statementIsInsertSelect = isInsertSelect;
        _statementSpeculative = speculative;
        _statementRefusal = null;
        _statementRefusalIsCheckConstraint = false;
        _statementRefusalIsFieldRule = false;
        _statementFailure = null;
        _statementPendingStart = _frames.Count == 0 ? _pending.Count : 0;
        _statementOuterCheckpoint = null;
        _statementScopedParticipants = null;
        _statementSavedSideEffectRoles = _sideEffectRoles.Count > 0 ? new Dictionary<(PageCache Cache, ulong Page), PageRole>(_sideEffectRoles) : null;
        _statementSavedPendingCloseCommit = _pendingCloseCommit.Count > 0 ? [.. _pendingCloseCommit] : null;
        _statementLocks = null;
        _statementInitialCounters = null;
        if (_participants.Count > 0)
        {
            _statementScopedParticipants = new List<FileParticipant>(_participants.Count);
            foreach (FileParticipant p in _participants.Values)
            {
                p.Overlay.BeginScope();
                _statementScopedParticipants.Add(p);
            }
        }
        if (_frames.Count > 0)
        {
            ExplicitFrame current = _frames[^1];
            _statementOuterCheckpoint = current.CaptureCheckpoint();
            current.StatementCount++;
            if (!isInsertSelect)
            {
                current.HasNonInsertSelectWork = true;
            }
        }
        return _statement = new StatementScope(this);
    }

    internal ResolutionOutcome EndStatement()
    {
        _statement = null;
        int changes = _statementChanges;
        _statementChanges = 0;
        bool hasSideEffect = _statementHasSideEffect;
        _statementHasSideEffect = false;
        _statementExternalDepth = 0;
        _statementHasOwnLevel = false;
        _statementIsInsertSelect = false;
        _statementSpeculative = false;
        ResolutionOutcome? stmtFailure = _statementFailure;
        _statementFailure = null;
        _statementRefusal = null;
        _statementRefusalIsCheckConstraint = false;
        _statementRefusalIsFieldRule = false;
        _statementPendingStart = 0;
        _statementOuterCheckpoint = null;
        List<FileParticipant>? scopedParticipants = _statementScopedParticipants;
        _statementScopedParticipants = null;
        _statementSavedSideEffectRoles = null;
        _statementSavedPendingCloseCommit = null;
        _statementLocks = null;
        _statementInitialCounters = null;
        PageCache? group2File = _statementRollbackGroup2File;
        _statementRollbackGroup2File = null;
        if (scopedParticipants is not null)
        {
            foreach (FileParticipant p in scopedParticipants)
            {
                if (_participants.TryGetValue(p.Cache, out FileParticipant? current) && ReferenceEquals(current, p))
                {
                    p.Overlay.CommitScope();
                }
            }
        }
        if (stmtFailure is { } failed)
        {
            _pendingGroup2AllocatedPages.Clear();
            return failed with { ResolvedChanges = changes };
        }
        if (_frames.Count > 0 || Publisher is null || _unwrittenPendingCount > 0)
        {
            return new ResolutionOutcome(ResolvedChanges: changes);
        }
        if (_pending.Count > 0 || (hasSideEffect && _participants.Values.Any(p => p.Overlay.ChangedPageCount > 0)))
        {
            (MutationOpen open, string? detail) = Publish(forceFlush: false, CommitMode.Immediate, keepBurstWindow: true);
            if (open != MutationOpen.None && group2File is not null)
            {
                // Group 2 did not publish, so the full Group 1 extent (allocated + unused pages) remains in
                // _releaseAtClose for Close to return. If Publish stopped before any native effect, release the staged
                // Group 2 overlay and locks so PublishCloseCommit is not blocked by _participants.
                _pendingGroup2AllocatedPages.Remove(group2File);
                bool group2WasPreExisting = scopedParticipants is { Count: > 0 }
                    && scopedParticipants.Exists(sp => ReferenceEquals(sp.Cache, group2File));
                if (!_unresolved.Contains(group2File) && !group2WasPreExisting)
                {
                    if (_participants.Remove(group2File, out FileParticipant? staged))
                    {
                        staged.Dispose();
                    }
                    ReleasePublished(group2File);
                    foreach ((PageCache Cache, ulong Page) key in _sideEffectRoles.Keys.Where(k => ReferenceEquals(k.Cache, group2File)).ToArray())
                    {
                        _sideEffectRoles.Remove(key);
                    }
                }
            }
            return new ResolutionOutcome(null, open, detail, changes);
        }
        return new ResolutionOutcome(ResolvedChanges: changes);
    }

    internal void AbortStatement()
    {
        _statement = null;
        _statementChanges = 0;
        _statementHasSideEffect = false;
        int externalDepth = _statementExternalDepth;
        _statementExternalDepth = 0;
        bool hasOwnLevel = _statementHasOwnLevel;
        _statementHasOwnLevel = false;
        _statementIsInsertSelect = false;
        _statementSpeculative = false;
        _statementFailure = null;
        _statementRefusal = null;
        _statementRefusalIsCheckConstraint = false;
        _statementRefusalIsFieldRule = false;
        _statementRollbackGroup2File = null;
        _pendingGroup2AllocatedPages.Clear();
        int pendingStart = _statementPendingStart;
        _statementPendingStart = 0;
        StatementFrameCheckpoint? outerCheckpoint = _statementOuterCheckpoint;
        _statementOuterCheckpoint = null;
        List<FileParticipant>? scopedParticipants = _statementScopedParticipants;
        _statementScopedParticipants = null;
        Dictionary<(PageCache Cache, ulong Page), PageRole>? savedSideEffectRoles = _statementSavedSideEffectRoles;
        _statementSavedSideEffectRoles = null;
        HashSet<PageCache>? savedPendingCloseCommit = _statementSavedPendingCloseCommit;
        _statementSavedPendingCloseCommit = null;
        Dictionary<(PageCache File, ulong Page, LockLifetime Lifetime), int>? statementLocks = _statementLocks;
        _statementLocks = null;
        Dictionary<AutoNumberCounter, long>? initialCounters = _statementInitialCounters;
        _statementInitialCounters = null;

        if (hasOwnLevel && _frames.Count > externalDepth)
        {
            bool hadOwnOverlayScope = _frames.Count > 1;
            ExplicitFrame own = _frames[^1];
            _frames.RemoveAt(_frames.Count - 1);
            own.RestoreExplicitCounters();
            UnindexChanges(own.Changes);
            if (own.BaselineScopedParticipants is { Count: > 0 } ownBaseline)
            {
                foreach (FileParticipant p in ownBaseline)
                {
                    if (_participants.TryGetValue(p.Cache, out FileParticipant? current) && ReferenceEquals(current, p))
                    {
                        p.RollbackScope();
                    }
                }
            }
            else if (hadOwnOverlayScope && scopedParticipants is not null)
            {
                foreach (FileParticipant p in scopedParticipants)
                {
                    if (_participants.TryGetValue(p.Cache, out FileParticipant? current) && ReferenceEquals(current, p))
                    {
                        p.RollbackScope();
                    }
                }
            }
            NotifyRollbackObservers(own, _frames.Count);
        }

        HashSet<FileParticipant>? scopedSet = scopedParticipants is { Count: > 0 }
            ? new HashSet<FileParticipant>(scopedParticipants, ReferenceEqualityComparer.Instance)
            : null;
        if (scopedParticipants is not null)
        {
            foreach (FileParticipant p in scopedParticipants)
            {
                if (_participants.TryGetValue(p.Cache, out FileParticipant? current) && ReferenceEquals(current, p))
                {
                    p.RollbackScope();
                }
            }
        }
        foreach (FileParticipant p in _participants.Values.ToArray())
        {
            if ((scopedSet is null || !scopedSet.Contains(p)) && !_unresolved.Contains(p.Cache))
            {
                p.Dispose();
                _participants.Remove(p.Cache);
            }
        }

        RestoreStatementCounters(initialCounters);

        _sideEffectRoles.Clear();
        if (savedSideEffectRoles is not null)
        {
            foreach (((PageCache Cache, ulong Page) key, PageRole role) in savedSideEffectRoles)
            {
                _sideEffectRoles[key] = role;
            }
        }
        _pendingCloseCommit.Clear();
        if (savedPendingCloseCommit is not null)
        {
            _pendingCloseCommit.UnionWith(savedPendingCloseCommit);
        }

        if (_frames.Count > 0)
        {
            if (outerCheckpoint is not null)
            {
                ExplicitFrame outer = _frames[^1];
                for (int i = outerCheckpoint.ChangesCount; i < outer.Changes.Count; i++)
                {
                    IndexRemoved(outer.Changes[i]);
                }
                outer.RestoreCheckpoint(outerCheckpoint);
            }
            ReleaseStatementLocks(statementLocks);
            return;
        }

        if (pendingStart < _pending.Count)
        {
            for (int i = pendingStart; i < _pending.Count; i++)
            {
                IndexRemoved(_pending[i]);
                if (_pending[i].Physical is null)
                {
                    _unwrittenPendingCount--;
                }
            }
            _pending.RemoveRange(pendingStart, _pending.Count - pendingStart);
        }
        ReleaseStatementLocks(statementLocks);
    }

    private static void RestoreStatementCounters(Dictionary<AutoNumberCounter, long>? counters)
    {
        if (counters is null)
        {
            return;
        }
        foreach ((AutoNumberCounter counter, long originalLast) in counters)
        {
            counter.Restore(originalLast);
        }
    }

    private void ConvertStatementLocks(LockLifetime from, LockLifetime to)
    {
        if (_statement is null || _statementLocks is not { Count: > 0 } locks)
        {
            return;
        }
        List<((PageCache File, ulong Page, LockLifetime Lifetime) Key, int Count)> moved = [];
        foreach (((PageCache File, ulong Page, LockLifetime Lifetime) key, int count) in locks)
        {
            if (key.Lifetime == from)
            {
                moved.Add((key, count));
            }
        }
        foreach (((PageCache File, ulong Page, LockLifetime Lifetime) key, int count) in moved)
        {
            locks.Remove(key);
            var target = (key.File, key.Page, to);
            locks[target] = locks.TryGetValue(target, out int existing) ? existing + count : count;
        }
    }

    private void ReleaseStatementLocks(Dictionary<(PageCache File, ulong Page, LockLifetime Lifetime), int>? locks)
    {
        if (locks is not { Count: > 0 })
        {
            return;
        }
        foreach (((PageCache file, ulong page, LockLifetime lifetime), int count) in locks)
        {
            if (lifetime == LockLifetime.UntilPublished && _unresolved.Contains(file))
            {
                continue;
            }
            LockResource resource = new(page, LockPurpose.DataPage);
            for (int i = 0; i < count; i++)
            {
                file.Locks.Release(Locker, [resource], lifetime);
            }
        }
    }

    /// <summary>
    /// Accept an Update's change through its own operation frame (II-08 §3): its page deltas enter the Workspace's private
    /// overlay in the frame's scope, and the frame merges into the current level. Outside every level the operation is
    /// automatic and publishes at its end (TXN-FLUSH-OP; <see cref="PublicationPolicy"/>), or at the end of its statement
    /// (<see cref="BeginStatement"/>); a Workspace without a <see cref="Publisher"/> keeps the change pending, as does a
    /// change set holding a change of a table without a file. A publication that runs and fails is named at the Update.
    /// A page edit that cannot be made abandons the frame and accepts nothing.
    /// </summary>
    internal AcceptOutcome Accept(AcceptedRowChange change) => AcceptBatch(apply => apply(change));

    /// <summary>
    /// Accept one or more row changes (e.g. a parent change and its recorded cascades) inside a single
    /// <see cref="OperationFrame"/> through the same unresolved-file, extent-reservation, overlay-edit, change-set,
    /// statement-count, and publication path as <see cref="Accept"/>. Each accepted row joins the change set as its own
    /// <see cref="AcceptedRowChange"/> so <see cref="HasAcceptedChange"/> and <see cref="HasAcceptedChanges"/> see every
    /// affected table and row. Any failure abandons the frame and rolls back every private revision in the batch.
    /// </summary>
    internal AcceptOutcome AcceptBatch(Func<Func<AcceptedRowChange, AcceptOutcome>, AcceptOutcome> run)
    {
        if (IsOrdinaryAdmissionClosed)
        {
            return new AcceptOutcome(false, null, MutationOpen.Publication, "ordinary admission is closed");
        }
        OperationFrame? op = BeginOperation(out MutationError? refused, openScopes: false);
        if (op is null)
        {
            return new AcceptOutcome(false, refused);
        }
        List<AcceptedRowChange>? accepted = null;
        void CollectInBatchExtentChanges(PageCache file, List<PhysicalChange> target)
        {
            if (op.DeferredSingle?.Physical is { } dp && ReferenceEquals(dp.File, file)
                && (dp.ConsumedReservedPages.Count > 0 || dp.ReservedExtentPages.Count > 0 || dp.AllocatedNextExtent))
            {
                target.Add(dp);
            }
            if (op.PromotedSingle?.Physical is { } pp && ReferenceEquals(pp.File, file)
                && (pp.ConsumedReservedPages.Count > 0 || pp.ReservedExtentPages.Count > 0 || pp.AllocatedNextExtent))
            {
                target.Add(pp);
            }
            if (accepted is not null)
            {
                for (int ai = 0; ai < accepted.Count; ai++)
                {
                    if (accepted[ai].Physical is { } ap && ReferenceEquals(ap.File, file)
                        && (ap.ConsumedReservedPages.Count > 0 || ap.ReservedExtentPages.Count > 0 || ap.AllocatedNextExtent))
                    {
                        target.Add(ap);
                    }
                }
            }
        }
        AcceptOutcome ApplyOne(AcceptedRowChange change)
        {
            if (op.DeferredFailure is { } priorFailure)
            {
                return priorFailure;
            }
            if (op.DeferredSingle is not null)
            {
                PromoteDeferredSingle(op);
                if (op.DeferredFailure is { } deferredFailure)
                {
                    return deferredFailure;
                }
            }
            if (change.Physical is { } physical)
            {
                if (_unresolved.Contains(physical.File))
                {
                    return new AcceptOutcome(false, null, MutationOpen.Publication, "the file's last publication of this Workspace needs resolution (W-05/resolution-live-rollback)");
                }
                if (_jet4MdbRollbackPending.Contains(physical.File))
                {
                    return new AcceptOutcome(false, null, MutationOpen.Publication, PendingJet4MdbRollbackWriteDetail);
                }
                if (Jet4MdbHeader(physical.File) && physical.File.HasOtherRollbackExtentOwner(Locker))
                {
                    return new AcceptOutcome(false, null, MutationOpen.Publication, OtherWorkspaceRollbackExtentDetail);
                }
                List<PageEdit>? pendingOrdinalFlushEdits = null;
                if (HasPendingDeferredWholePageEdit(physical.File))
                {
                    // evidence/r-fmt-1/create-accdb-ordinal (5224777afe.a1 call 19, r-fmt-1-accdb-ordinal.accdb: 0xE00 = 0x0105,
                    // TDEF page 42 rows=1 [B,A,ID]), evidence/r-fmt-1/create-mdb-ordinal (f7f342061b.a1 call 19,
                    // r-fmt-1-mdb-ordinal.mdb: 0xE00 = 0x0105, TDEF page 19 rows=1 [B,A,ID]):
                    // In a non-speculative exclusive session at depth 0 during SQL INSERT (InStatement) targeting the
                    // same single table whose SetFieldOrdinalPosition WholePage close-edit is pending, validate first and
                    // flush after all refusal guards below so TableDefCountsDelta applies on top of the reordered TableDef.
                    if (InStatement
                        && !_statementSpeculative
                        && _frames.Count == 0
                        && change.Kind == RowChangeKind.Insert
                        && IsExclusive(physical.File)
                        && Publisher is not null
                        && !_participants.ContainsKey(physical.File)
                        && _ordinalPositionDeferredClose.Contains(physical.File)
                        && _deferredCloseEdits.TryGetValue(physical.File, out List<PageEdit>? ordCloseEdits)
                        && ordCloseEdits.Count > 0
                        && ordCloseEdits.All(static e => e.Delta is WholePage or DataPageReplaceRowDelta)
                        && ordCloseEdits.Count(static e => e.Delta is WholePage) == 1
                        && ordCloseEdits.Any(e => e.Delta is WholePage && e.Page == change.Table.Table.FirstPage))
                    {
                        pendingOrdinalFlushEdits = ordCloseEdits;
                    }
                    else
                    {
                        return new AcceptOutcome(false, null, MutationOpen.Publication, PendingDeferredWholePageDetail("a data write"));
                    }
                }
                if (TouchesGlobalMapPage(physical.Edits) && physical.File.HasPendingRollbackExtent)
                {
                    return new AcceptOutcome(
                        false,
                        null,
                        MutationOpen.Publication,
                        physical.File.HasOtherRollbackExtentOwner(Locker) ? OtherWorkspaceRollbackExtentDetail : PendingRollbackExtentWriteDetail);
                }
                bool exhaustsPriorBlock = physical.ConsumedReservedPages.Count > 0
                    && ExhaustsSessionReservedExtent(physical.File, physical.ConsumedReservedPages, includeActiveBatch: true);
                if (AllocatesGlobalMapPage(physical)
                    && ((HasActiveExtentReservation(physical.File, includeActiveBatch: true) && !exhaustsPriorBlock)
                        || (HasReusableExtentSession(physical.File) && !physical.AllocatedNextExtent && physical.ReservedExtentPages.Count == 0)))
                {
                    return new AcceptOutcome(false, null, MutationOpen.Publication, "allocating a page while a session page-1 extent reservation is pending is not recorded (R-CRASH-1 extent reservation Open)");
                }
                if (physical.ReservedExtentPages.Count > 0)
                {
                    if (InExplicitTransaction)
                    {
                        return new AcceptOutcome(false, null, MutationOpen.Publication, "taking a second session page-1 extent reservation inside BeginTrans is not recorded (r-q54-excl-ddl-ix-cmd/second-32page-extent-accdb)");
                    }
                    if (HasActiveExtentReservation(physical.File, includeActiveBatch: true) && !exhaustsPriorBlock)
                    {
                        return new AcceptOutcome(false, null, MutationOpen.Publication, "taking a second session page-1 extent reservation while unused reserved pages remain is not recorded (r-q54-excl-ddl-ix-cmd/second-32page-extent-accdb)");
                    }
                }
                if (physical.ConsumedReservedPages.Count > 0)
                {
                    bool allowSharedRollbackStatementConsume = _frames.Count == 1
                        && InStatement
                        && !Jet4MdbHeader(physical.File)
                        && _rollbackExtentPending.Contains(physical.File)
                        && SharedRollbackExtent.IsActiveShared(physical.File);
                    // evidence/r-oledb-odbc/txn-ddl-rollback (a6ef84f627.a1 & b6e0df0330.a1 call 60: INSERT INTO TxnDdl VALUES (1)
                    // inside depth-1 BeginTrans immediately after CREATE TABLE TxnDdl (ID LONG) consumed reserved pages),
                    // evidence/r-q102-ready-gate/ddl-txn-overlay-inuse-and-draft-props-accdb-mdb (6ca1ce97e1.a1 calls 17, 28, 41, 44, 58, 271):
                    // INSERT into a transaction-created table at depth 1 or 2 consumes reserved pages cleanly.
                    bool allowTxnCreatedTableInsertConsume = _frames.Count is 1 or 2
                        && change.Kind == RowChangeKind.Insert
                        && !IsExclusive(physical.File)
                        && IsTxnCreatedTable(physical.File, change.Table.TableName);
                    if (InExplicitTransaction && !allowSharedRollbackStatementConsume && !allowTxnCreatedTableInsertConsume)
                    {
                        return new AcceptOutcome(false, null, MutationOpen.Publication, "consuming pages from a session page-1 extent reservation inside BeginTrans is not recorded (r-q42-field-rule-and)");
                    }
                    if (ValidateConsumedReservedPages(physical.File, physical.ConsumedReservedPages, includeActiveBatch: true) is { } reserveError)
                    {
                        return new AcceptOutcome(false, null, MutationOpen.Publication, reserveError);
                    }
                }
                if (_deferredCatalogCommit.TryGetValue(physical.File, out DeferredCatalogCommit? pendingDeferred))
                {
                    // evidence/r-q75-lab-ready-gate/createquerydef-params-joins-groupby-accdb (0d71580177.a1 calls 76-82, 120-125):
                    // non-transactional data write flushes pending QueryDef deferred catalog commit before writing;
                    // evidence/r-q-expr-sql/act-owneraccess-routes (1e75ddae31.a1 calls 63, 131, 203, 271):
                    // autocommit dbFailOnError multi-row INSERT ... SELECT (internal statement transaction, external depth 0)
                    // likewise flushes a pending QueryDef deferred catalog commit before its first write.
                    if (((pendingDeferred.Kind is DeferredCatalogCommitKind.TableDefAppend or DeferredCatalogCommitKind.DaoDropColumn or DeferredCatalogCommitKind.QueryDef
                            && _frames.Count == 0)
                        || (pendingDeferred.Kind == DeferredCatalogCommitKind.QueryDef
                            && InAutocommitFailOnErrorStatementLevel))
                        && !_participants.ContainsKey(physical.File))
                    {
                        (MutationOpen defOpen, string? defDetail) = FlushDeferredCatalogCommit(physical.File);
                        if (defOpen != MutationOpen.None)
                        {
                            return new AcceptOutcome(false, null, defOpen, defDetail);
                        }
                    }
                    else
                    {
                        return new AcceptOutcome(false, null, MutationOpen.Publication, PendingDeferredCommitDetail(pendingDeferred, "a data write"));
                    }
                }
                if (pendingOrdinalFlushEdits is not null)
                {
                    List<LockResource> ordFootprint = [];
                    HashSet<ulong> ordLockedPages = [];
                    foreach (PageEdit ordEdit in pendingOrdinalFlushEdits)
                    {
                        if (ordLockedPages.Add(ordEdit.Page))
                        {
                            ordFootprint.Add(new LockResource(ordEdit.Page, LockPurpose.TableDef));
                        }
                    }
                    (MutationOpen ordOpen, string? ordDetail) = PublishNonTransactional(
                        physical.File,
                        [.. pendingOrdinalFlushEdits],
                        [.. ordFootprint],
                        CommitMode.Immediate,
                        MutationErrorSource.Workspace,
                        out MutationError? ordError,
                        allowDuringRollbackExtent: true,
                        allowPendingDeferredWholePage: true);
                    if (ordError is not null || ordOpen != MutationOpen.None)
                    {
                        return new AcceptOutcome(false, ordError, ordOpen, ordDetail);
                    }
                    _deferredCloseEdits.Remove(physical.File);
                    _splitDeferredCloseEdits.Remove(physical.File);
                    _ordinalPositionDeferredClose.Remove(physical.File);
                }
            }
            // A batch of one change with at most one page edit needs no nested overlay scope: a single PrivateOverlay.Edit
            // is atomic (on failure the overlay is unchanged), so defer applying it until either a second change or an
            // OverlayOf read promotes the operation to scoped, or the batch completes with just this change.
            if (!op.ScopesOpen && op.PromotedSingle is null && accepted is null && (change.Physical is null || change.Physical.Edits.Count <= 1))
            {
                op.DeferredSingle = change;
                return new AcceptOutcome(true);
            }
            EnsureScopesOpen(op);
            if (accepted is null)
            {
                accepted = [];
                if (op.PromotedSingle is { } promoted)
                {
                    accepted.Add(promoted);
                    op.PromotedSingle = null;
                }
            }
            AcceptOutcome applied = ApplyPhysical(op, change);
            if (!applied.Accepted)
            {
                return applied;
            }
            accepted.Add(change);
            return new AcceptOutcome(true);
        }

        AcceptOutcome result;
        Action<PageCache, List<PhysicalChange>>? prevBatchExtent = _activeBatchExtentChanges;
        _activeBatchExtentChanges = CollectInBatchExtentChanges;
        try
        {
            result = run(ApplyOne);
        }
        catch
        {
            op.Abandon();
            throw;
        }
        finally
        {
            _activeBatchExtentChanges = prevBatchExtent;
        }
        if (op.DeferredFailure is { } failedDeferred)
        {
            op.Abandon();
            return failedDeferred;
        }
        if (!result.Accepted)
        {
            op.Abandon();
            return result;
        }
        int acceptedCount;
        bool isDelete;
        bool isInsert;
        if (op.DeferredSingle is { } single)
        {
            op.DeferredSingle = null;
            AcceptOutcome applied;
            try
            {
                applied = ApplyPhysical(op, single);
            }
            catch
            {
                op.Abandon();
                throw;
            }
            if (!applied.Accepted)
            {
                op.Abandon();
                return applied;
            }
            op.Complete(single);
            acceptedCount = 1;
            isDelete = single.Kind == RowChangeKind.Delete;
            isInsert = single.Kind == RowChangeKind.Insert;
        }
        else if (accepted is not null)
        {
            op.CompleteBatch(accepted);
            acceptedCount = accepted.Count;
            isDelete = accepted.Count > 0 && accepted.All(static c => c.Kind == RowChangeKind.Delete);
            isInsert = accepted.Count > 0 && accepted.All(static c => c.Kind == RowChangeKind.Insert);
        }
        else if (op.PromotedSingle is { } promoted)
        {
            op.PromotedSingle = null;
            op.Complete(promoted);
            acceptedCount = 1;
            isDelete = promoted.Kind == RowChangeKind.Delete;
            isInsert = promoted.Kind == RowChangeKind.Insert;
        }
        else
        {
            op.Complete(null);
            acceptedCount = 0;
            isDelete = false;
            isInsert = false;
        }
        if (_statement is not null && _frames.Count == 0)
        {
            _statementChanges += acceptedCount;
        }
        if (_frames.Count > 0 || _statement is not null || Publisher is null || _unwrittenPendingCount > 0)
        {
            return new AcceptOutcome(true);
        }
        // A recordset's automatic operation: lazy burst (qualified.md the page-0 counter: recordset edits gather into one
        // lazy commit per burst, evidence/r-q8-header-counter two-deletes-*ms-apart; Delete > 500 ms starts a new burst by 650 ms,
        // evidence/r-q65-ready-gate/edit-publication-counter-and-rules-accdb-mdb q65-burst-del.accdb calls 274-304;
        // shared ACCDB AddNew/Update starts a new burst by 750 ms, evidence/r-q113-ready-gate/unique-3022-split-rollback-holes-and-rover-accdb).
        (MutationOpen open, string? detail) = Publish(forceFlush: false, CommitMode.LazyBurst, isDelete: isDelete, isInsert: isInsert);
        return new AcceptOutcome(true, null, open, detail);
    }

    private static AcceptOutcome ApplyPhysical(OperationFrame op, AcceptedRowChange change)
    {
        if (change.Physical is not { } physical)
        {
            return new AcceptOutcome(true);
        }
        FileParticipant p = op.Enlist(physical.File);
        IReadOnlyList<PageEdit> edits = physical.Edits;
        for (int i = 0; i < edits.Count; i++)
        {
            PageEdit e = edits[i];
            EditResult edited = p.Edit(e.Page, e.Delta);
            if (!edited.Succeeded)
            {
                return new AcceptOutcome(false, null, MutationOpen.Publication, $"page {e.Page} could not take the change's private revision: {edited.Failure} {edited.Detail}");
            }
        }
        return new AcceptOutcome(true);
    }

    private void EnsureScopesOpen(OperationFrame operation)
    {
        if (operation.ScopesOpen)
        {
            return;
        }
        operation.ScopesOpen = true;
        foreach (FileParticipant p in _participants.Values)
        {
            p.Overlay.BeginScope();
            operation.Scoped.Add(p);
        }
    }

    private void PromoteDeferredSingle(OperationFrame operation)
    {
        AcceptedRowChange pending = operation.DeferredSingle!;
        operation.DeferredSingle = null;
        EnsureScopesOpen(operation);
        AcceptOutcome applied = ApplyPhysical(operation, pending);
        if (!applied.Accepted)
        {
            operation.DeferredFailure = applied;
        }
        else
        {
            operation.PromotedSingle = pending;
        }
    }

    /// <summary>
    /// Accept a catalog change through its own operation frame (W-07/native-metadata-write; II-11 §28: DDL lowers to the
    /// catalog mutation service; R-TXN-1 TXN-DDL: catalog changes are transactional). <paramref name="compile"/> makes the
    /// change on the file's participant, applying each page edit through it so that its later reads see the earlier
    /// ones (two rows of one table, a page and the map that allocates it), and returns the whole change for its roles
    /// and lock closure; <paramref name="catalogTable"/> is the catalog table it changes (MSysObjects). A change that
    /// cannot be compiled abandons the frame and accepts nothing. Inside a level the change joins it; outside every level
    /// the statement publishes at its end as an immediate commit (+1 on the Jet 4 MDB or ACCDB page-0 counter per DDL
    /// statement: evidence/r-q11-ddl-closure, evidence/r-q34-ddl-sweep/*-mdb-*, evidence/r-q40-mdb-counter).
    /// </summary>
    public string? PreFlightNonDeferredSchemaChange(PageCache file)
    {
        if (IsOrdinaryAdmissionClosed)
        {
            return "ordinary admission is closed";
        }
        if (_unresolved.Contains(file))
        {
            return "the file's last publication of this Workspace needs resolution (W-05/resolution-live-rollback)";
        }
        if (_jet4MdbRollbackPending.Contains(file))
        {
            return PendingJet4MdbRollbackWriteDetail;
        }
        if (_deferredCatalogCommit.TryGetValue(file, out DeferredCatalogCommit? pendingDeferred))
        {
            return PendingDeferredCommitDetail(pendingDeferred, "a catalog write");
        }
        if (file.HasPendingRollbackExtent)
        {
            return file.HasOtherRollbackExtentOwner(Locker) ? OtherWorkspaceRollbackExtentDetail : PendingRollbackExtentWriteDetail;
        }
        if (HasDeferredDeleteCounts(file))
        {
            return "deferred delete count edits are pending on this file";
        }
        if (PeekDeferredCloseEdits(file).Count > 0)
        {
            return "deferred close edits are pending on this file";
        }
        if (_participants.TryGetValue(file, out FileParticipant? participant) && participant.Overlay.ChangedPageCount > 0)
        {
            return "unpublished overlay edits are pending on this file";
        }
        return null;
    }

    public AcceptOutcome AcceptSchemaChange(
        PageCache file,
        MutationSemantics catalogTable,
        Func<FileParticipant, CompiledChange> compile,
        DeferredCatalogCommitKind? allowPendingDeferredKind = null,
        bool skipCommitCounter = false,
        ulong baseExtentPages = 0,
        CommitMode commitMode = CommitMode.Immediate,
        bool allowDepth1ExtentInRollback = false)
    {
        if (IsOrdinaryAdmissionClosed)
        {
            return new AcceptOutcome(false, null, MutationOpen.Publication, "ordinary admission is closed");
        }
        if (_unresolved.Contains(file))
        {
            return new AcceptOutcome(false, null, MutationOpen.Publication, "the file's last publication of this Workspace needs resolution (W-05/resolution-live-rollback)");
        }
        if (_jet4MdbRollbackPending.Contains(file))
        {
            return new AcceptOutcome(false, null, MutationOpen.Publication, PendingJet4MdbRollbackWriteDetail);
        }
        if (Jet4MdbHeader(file) && file.HasOtherRollbackExtentOwner(Locker))
        {
            return new AcceptOutcome(false, null, MutationOpen.Publication, OtherWorkspaceRollbackExtentDetail);
        }
        if (HasPendingDeferredWholePageEdit(file))
        {
            return new AcceptOutcome(false, null, MutationOpen.Publication, PendingDeferredWholePageDetail("a catalog write"));
        }
        if (_deferredCatalogCommit.TryGetValue(file, out DeferredCatalogCommit? pendingDeferred)
            && pendingDeferred.Kind != allowPendingDeferredKind)
        {
            return new AcceptOutcome(false, null, MutationOpen.Publication, PendingDeferredCommitDetail(pendingDeferred, "a catalog write"));
        }
        OperationFrame? op = BeginOperation(out MutationError? refused);
        if (op is null)
        {
            return new AcceptOutcome(false, refused);
        }
        CompiledChange compiled;
        PhysicalChange physical;
        try
        {
            compiled = compile(op.Enlist(file));
            if (compiled.Change is not { } compiledPhysical)
            {
                op.Abandon();
                return new AcceptOutcome(false, null, MutationOpen.Publication, compiled.NotWritten);
            }
            physical = compiledPhysical;
            if (TouchesGlobalMapPage(physical.Edits) && file.HasPendingRollbackExtent)
            {
                op.Abandon();
                return new AcceptOutcome(
                    false,
                    null,
                    MutationOpen.Publication,
                    file.HasOtherRollbackExtentOwner(Locker) ? OtherWorkspaceRollbackExtentDetail : PendingRollbackExtentWriteDetail);
            }
            bool exhaustsPriorBlock = physical.ConsumedReservedPages.Count > 0 && ExhaustsSessionReservedExtent(file, physical.ConsumedReservedPages);
            if (AllocatesGlobalMapPage(physical)
                && !(allowDepth1ExtentInRollback && _frames.Count == 1)
                && ((HasActiveExtentReservation(file) && !exhaustsPriorBlock)
                    || (HasReusableExtentSession(file) && !physical.AllocatedNextExtent && physical.ReservedExtentPages.Count == 0)))
            {
                op.Abandon();
                return new AcceptOutcome(false, null, MutationOpen.Publication, "allocating a page while a page-1 extent reservation is pending in this session is not recorded (R-CRASH-1 extent reservation Open)");
            }
            if (physical.ReservedExtentPages.Count > 0 || physical.ConsumedReservedPages.Count > 0)
            {
                if (_frames.Count > 0 && physical.ReservedExtentPages.Count > 0 && !(allowDepth1ExtentInRollback && _frames.Count == 1))
                {
                    op.Abandon();
                    return new AcceptOutcome(false, null, MutationOpen.Publication, "taking a session page-1 extent reservation inside BeginTrans is not recorded (r-q37-valrule-put)");
                }
                if (physical.ReservedExtentPages.Count > 0 && HasActiveExtentReservation(file) && !exhaustsPriorBlock && !(allowDepth1ExtentInRollback && _frames.Count == 1))
                {
                    op.Abandon();
                    return new AcceptOutcome(false, null, MutationOpen.Publication, "taking a second session page-1 extent reservation while unused reserved pages remain is not recorded (r-q54-excl-ddl-ix-cmd/second-32page-extent-*)");
                }
                if (physical.ConsumedReservedPages.Count > 0)
                {
                    if (ValidateConsumedReservedPages(file, physical.ConsumedReservedPages) is { } reserveError)
                    {
                        op.Abandon();
                        return new AcceptOutcome(false, null, MutationOpen.Publication, reserveError);
                    }
                }
            }
            LockResource[] footprint = [.. physical.Footprint];
            if (footprint.Length > 0 && Lock(file, footprint, ChangeLifetime).Conflict is { } conflict)
            {
                op.Abandon();
                return new AcceptOutcome(false, null, MutationOpen.Conflict, $"page {conflict.Resource.Page} ({conflict.Resource.Purpose}) is held by locker {conflict.Holder.Value}: a catalog change beside another Workspace's change is R-LOCK-4 WRITE-DDL's");
            }
            op.Complete(new AcceptedRowChange(catalogTable, RowChangeKind.Insert, null, [], [], null, compiled));
        }
        catch
        {
            op.Abandon();
            throw;
        }
        if (_frames.Count > 0)
        {
            ExplicitFrame activeFrame = _frames[^1];
            activeFrame.MarkSchemaChanged(file);
            if (allowDepth1ExtentInRollback && _frames.Count == 1)
            {
                activeFrame.RecordPropertyTxnOverlay(file, physical);
            }
            if (baseExtentPages > 0)
            {
                activeFrame.SchemaBaseExtent ??= new Dictionary<PageCache, ulong>(ReferenceEqualityComparer.Instance);
                activeFrame.SchemaBaseExtent.TryAdd(file, baseExtentPages);
            }
            if (AllocatesGlobalMapPage(physical))
            {
                activeFrame.MarkSchemaPageAllocated(file);
            }
            uint objectsRoot = FormatDescriptor.Jet4Family.Catalog.ObjectTableRoot;
            IReadOnlyList<PageEdit> schemaEdits = physical.Edits;
            for (int ei = 0; ei < schemaEdits.Count; ei++)
            {
                if (schemaEdits[ei].Page == objectsRoot && schemaEdits[ei].Delta is TableDefCountsDelta { RowCountDelta: > 0 })
                {
                    activeFrame.IncrementSchemaCatalogAlloc(file);
                }
            }
            return new AcceptOutcome(true);
        }
        if ((_pendingDdlRollbackRowCountDeltas.Count > 0 || _pendingDdlRollbackUniqueEntryCounts.Count > 0) && _participants.TryGetValue(file, out FileParticipant? depth0Participant))
        {
            FormatDescriptor dCarry = FormatDescriptor.Jet4Family;
            HashSet<(PageCache Cache, uint Page)> carryKeys = [.. _pendingDdlRollbackRowCountDeltas.Keys, .. _pendingDdlRollbackUniqueEntryCounts.Keys];
            StagedCommitRemovals? depth0CarryRemovals = null;
            bool carryScoped = false;
            bool carryCommitted = false;
            try
            {
                foreach ((PageCache cCache, uint cPage) key in carryKeys)
                {
                    if (ReferenceEquals(key.cCache, file) && !IsCarryKeyStaged(key) && depth0Participant.Overlay.ContainsChangedPage(key.cPage))
                    {
                        if (!carryScoped)
                        {
                            depth0Participant.Overlay.BeginScope();
                            carryScoped = true;
                        }
                        int rcDelta = _pendingDdlRollbackRowCountDeltas.GetValueOrDefault(key);
                        int[] uqIncrements = _pendingDdlRollbackUniqueEntryCounts.TryGetValue(key, out List<int>? uqList) ? [.. uqList] : [];
                        EditResult carryEdited = depth0Participant.Edit(key.cPage, new TableDefCountsDelta(rcDelta, autoNumberFloor: null, uqIncrements, dCarry));
                        if (!carryEdited.Succeeded)
                        {
                            depth0Participant.RollbackScope();
                            carryScoped = false;
                            depth0CarryRemovals = null;
                            break;
                        }
                        depth0CarryRemovals ??= new StagedCommitRemovals();
                        (depth0CarryRemovals.CarryKeys ??= []).Add(key);
                        if (_deferredCloseEdits.TryGetValue(file, out List<PageEdit>? depth0Deferred))
                        {
                            for (int di = 0; di < depth0Deferred.Count; di++)
                            {
                                PageEdit ce = depth0Deferred[di];
                                if (ce.Page == key.cPage
                                    && ce.Role == PageRole.Catalog
                                    && ce.Delta is TableDefCounterSnapshotDelta
                                    && !IsDeferredCloseEditStaged(file, ce))
                                {
                                    (depth0CarryRemovals.DeferredCloseEdits ??= []).Add(ce);
                                }
                            }
                        }
                    }
                }
                if (carryScoped)
                {
                    depth0Participant.Overlay.CommitScope();
                    carryCommitted = true;
                }
            }
            catch
            {
                if (carryScoped && !carryCommitted)
                {
                    depth0Participant.RollbackScope();
                }
                throw;
            }
            if (depth0CarryRemovals is not null)
            {
                MergeStagedCommitRemovals(file, depth0CarryRemovals);
            }
        }
        if (Publisher is null || _unwrittenPendingCount > 0)
        {
            return new AcceptOutcome(true);
        }
        (MutationOpen open, string? detail) = Publish(forceFlush: false, commitMode, skipCommitCounter: skipCommitCounter);
        return new AcceptOutcome(true, null, open, detail);
    }

    /// <summary>
    /// Publish a mid-session commit that changes only the Jet 4 MDB / ACCDB page-0 counter (+1, its 2-byte bracket).
    /// Used by catalog multi-commit paths (duplicate-create rollback, fresh-session second CHECK) and Isam tests to show
    /// that a counter-only commit keeps the Close obligation. Does not free <see cref="PhysicalChange.ReleasedAtClose"/>
    /// pages and keeps <see cref="NeedsCloseCommit"/> intact until <see cref="PublishCloseCommit"/> runs. Nothing when
    /// the file has no such counter.
    /// </summary>
    public (MutationOpen Open, string? Detail) PublishCounterCommit(PageCache cache, CommitMode mode = CommitMode.Immediate)
    {
        if (_participants.ContainsKey(cache))
        {
            return (MutationOpen.Publication, "this Workspace's accepted changes of the file are not published: a counter commit would publish beside them");
        }
        if (_deferredCatalogCommit.TryGetValue(cache, out DeferredCatalogCommit? pendingDeferred))
        {
            return (MutationOpen.Publication, PendingDeferredCommitDetail(pendingDeferred, "a counter commit"));
        }
        (MutationOpen open, string? detail) = PublishNonTransactional(cache, [], [], mode, MutationErrorSource.Workspace, out MutationError? error);
        return error is { } refused ? (MutationOpen.Publication, $"the counter commit: {refused.Describe()}") : (open, detail);
    }

    /// <summary>
    /// Publish a session's closing commit for <paramref name="cache"/> (when <see cref="NeedsCloseCommit"/> is true):
    /// sets any <see cref="PhysicalChange.ReleasedAtClose"/> global-map free bits
    /// (<c>evidence/r-q17-growth/retire-delete-au1-read-open</c>, <c>evidence/r-q15-ddl-open/counter-drop-pages</c>,
    /// <c>evidence/r-q20-delete-pages/*</c>, <c>evidence/r-q22-lv-open/lv-free-timing-update-chain-*</c>), increments the
    /// Jet 4 MDB / ACCDB page-0 counter (+1, its 2-byte bracket), and clears the per-cache Close-commit obligation and
    /// extent reservation state. Mid-session commits (catalog changes such as DAO <c>TableDefs.Append</c>'s per-field
    /// commits, and <see cref="PublishCounterCommit"/>) keep the Close-commit obligation and pending
    /// <see cref="ReleasesAtClose"/> intact. Pre-effect failures leave tracking intact without marking
    /// <paramref name="cache"/> unresolved so a retry can succeed; a failure after a native write marks
    /// <paramref name="cache"/> unresolved via <see cref="PublicationStep.NeedsResolution"/> without dropping tracking.
    /// </summary>
    /// <summary>
    /// Publish pending TableDef count increments held in depth 1 when another session hits a <see cref="LockLifetime.Transaction"/>
    /// 3188 conflict on this file (<c>r-q52/mh-twows-3188-step-{accdb,mdb}</c>), leaving remaining overlay changes for CommitTrans.
    /// </summary>
    public bool TryFlushPendingTableDefOnConflict(PageCache cache)
    {
        if (_frames.Count != 1 || _statement is not null || !_participants.TryGetValue(cache, out FileParticipant? participant))
        {
            return false;
        }
        ExplicitFrame top = _frames[0];
        if (top.Level != 1
            || top.FlushedTableDefOnPeerConflict
            || top.Changes.Count == 0
            || top.ConsumedAutoNumbers is { Count: > 0 }
            || top.StatementTableDefPages is { Count: > 0 }
            || !HasCommitCounterHeader(cache))
        {
            return false;
        }
        uint? targetTdefPage = null;
        List<PageEdit> tdefEdits = [];
        for (int i = 0; i < top.Changes.Count; i++)
        {
            AcceptedRowChange change = top.Changes[i];
            if (change.Physical is not { } physical || !ReferenceEquals(physical.File, cache))
            {
                continue;
            }
            IReadOnlyList<PageEdit> edits = physical.Edits;
            for (int ei = 0; ei < edits.Count; ei++)
            {
                PageEdit edit = edits[ei];
                if (edit.Delta is TableDefCountsDelta delta)
                {
                    if (change.Kind != RowChangeKind.Insert || edit.Page > uint.MaxValue || delta.AutoNumberFloor is not null)
                    {
                        return false;
                    }
                    uint page = (uint)edit.Page;
                    if (targetTdefPage is { } existing && existing != page)
                    {
                        return false;
                    }
                    targetTdefPage = page;
                    tdefEdits.Add(new PageEdit(page, delta, PageRole.Catalog));
                }
            }
        }
        if (targetTdefPage is not uint tdefPage || tdefEdits.Count == 0)
        {
            return false;
        }
        for (int i = 0; i < top.Changes.Count; i++)
        {
            if (top.Changes[i].Physical is not { } physical || !ReferenceEquals(physical.File, cache))
            {
                continue;
            }
            foreach (PageEdit edit in physical.Edits)
            {
                if (edit.Page == tdefPage && edit.Delta is not TableDefCountsDelta)
                {
                    return false;
                }
            }
        }
        (MutationOpen open, _) = PublishNonTransactional(
            cache,
            tdefEdits,
            [],
            CommitMode.Immediate,
            MutationErrorSource.Workspace,
            out MutationError? error,
            allowBesideParticipants: true,
            useTransientOverlay: true);
        if (open != MutationOpen.None || error is not null)
        {
            return false;
        }
        participant.DiscardPage(tdefPage);
        top.FlushedTableDefOnPeerConflict = true;
        return true;
    }

    public (MutationOpen Open, string? Detail) PublishCloseCommit(PageCache cache)
    {
        if (_participants.ContainsKey(cache))
        {
            return (MutationOpen.Publication, "this Workspace's accepted changes of the file are not published: a closing commit would publish beside them");
        }
        if (_deferredCatalogCommit.TryGetValue(cache, out DeferredCatalogCommit? pendingDeferred))
        {
            // evidence/r-fix-cat-txn/create-catalog-accdb (f64d431c1e.a1, 8b9d7477... 60p 0x010F) &
            // evidence/r-fix-cat-txn/create-catalog-mdb (9f4fcccda2.a1): in an exclusive session, Database.Close
            // combines a pending DeferredCatalogCommitKind.QueryDef (MSysQueries counts), disjoint deferred Close
            // edits (e.g. SetTableAttributes Flags |= 1), and any remaining session-reserved Page 1 release into a
            // single Close commit (+1 on 0xE00: 0x010E -> 0x010F).
            List<PageEdit>? exclCloseEdits = null;
            bool canCombineExclusiveQueryDefAndCloseEdits = IsExclusive(cache)
                && pendingDeferred.Kind == DeferredCatalogCommitKind.QueryDef
                && !_closeCommitRequired.Contains(cache)
                && !_splitDeferredCloseEdits.Contains(cache)
                && !_rollbackExtentPending.Contains(cache)
                && (!Jet4MdbHeader(cache) || !_releaseAtClose.TryGetValue(cache, out List<uint>? relCheck) || relCheck.Count == 0)
                && (!_pendingRolledBackPages.TryGetValue(cache, out List<uint>? rbCheck) || rbCheck.Count == 0)
                && _deferredCloseEdits.TryGetValue(cache, out exclCloseEdits)
                && exclCloseEdits.Count > 0
                && !pendingDeferred.Edits.Any(pe => exclCloseEdits.Any(ce => ce.Page == pe.Page));
            if (canCombineExclusiveQueryDefAndCloseEdits)
            {
                List<PageEdit> combinedEdits = [.. pendingDeferred.Edits, .. exclCloseEdits!];
                List<LockResource> combinedFootprint = [.. pendingDeferred.Footprint];
                HashSet<ulong> lockedPages = [.. pendingDeferred.Footprint.Select(f => f.Page)];
                foreach (PageEdit edit in exclCloseEdits!)
                {
                    if (lockedPages.Add(edit.Page))
                    {
                        combinedFootprint.Add(new LockResource(edit.Page, LockPurpose.TableDef));
                    }
                }
                if (_releaseAtClose.TryGetValue(cache, out List<uint>? exclRelease) && exclRelease.Count > 0)
                {
                    List<uint> exclReleasePages = [];
                    var exclDedup = new PageDedupSet();
                    foreach (uint page in exclRelease)
                    {
                        if (!SharedSessionExtent.IsConsumed(cache, page) && exclDedup.Add(page))
                        {
                            exclReleasePages.Add(page);
                        }
                    }
                    if (exclReleasePages.Count > 0)
                    {
                        if (cache.HasOtherRollbackExtentOwner(Locker))
                        {
                            return (MutationOpen.Publication, OtherWorkspaceRollbackExtentDetail);
                        }
                        var exclAllocator = new PageAllocator(cache, FormatDescriptor.Jet4Family, cache.KnownExtentPages, allowPendingRollbackExtent: true);
                        List<PageEdit> exclBulkEdits = [];
                        if (!exclAllocator.TryFreeBulk(null, exclReleasePages, exclBulkEdits, out string? freeFail))
                        {
                            return (MutationOpen.Publication, $"the combined closing commit cannot free released pages: {freeFail}");
                        }
                        foreach (PageEdit free in exclBulkEdits)
                        {
                            if (pendingDeferred.Edits.Any(pe => pe.Page == free.Page) || exclCloseEdits!.Any(ce => ce.Page == free.Page))
                            {
                                return (MutationOpen.Publication, $"the combined closing commit cannot merge overlapping map page {free.Page}");
                            }
                            combinedEdits.Add(free);
                            if (lockedPages.Add(free.Page))
                            {
                                combinedFootprint.Add(new LockResource(free.Page, LockPurpose.Map));
                            }
                        }
                    }
                }
                (MutationOpen combOpen, string? combDetail) = PublishNonTransactional(
                    cache,
                    combinedEdits,
                    [.. combinedFootprint],
                    CommitMode.Immediate,
                    MutationErrorSource.Workspace,
                    out MutationError? combError,
                    allowDuringRollbackExtent: true,
                    allowPendingDeferredCatalogCommit: true,
                    allowPendingDeferredWholePage: true);
                if (combError is { } combRefused)
                {
                    return (MutationOpen.Publication, $"the combined closing commit: {combRefused.Describe()}");
                }
                if (combOpen != MutationOpen.None)
                {
                    return (combOpen, combDetail);
                }
                _deferredCatalogCommit.Remove(cache);
                ClearCloseState(cache, ownedRollbackExtent: false);
                return (MutationOpen.None, null);
            }
            (MutationOpen defOpen, string? defDetail) = FlushDeferredCatalogCommit(cache);
            if (defOpen != MutationOpen.None)
            {
                return (defOpen, defDetail);
            }
            if (!NeedsCloseCommit(cache))
            {
                ClearCloseState(cache, ownedRollbackExtent: false);
                return (MutationOpen.None, null);
            }
        }
        bool ownedRollbackExtent = _rollbackExtentPending.Contains(cache);
        List<PageEdit> frees = [];
        List<LockResource> footprint = [];
        List<uint> releasedPages = [];
        var releaseDedup = new PageDedupSet();
        List<uint>? sharedRemaining = null;
        HashSet<uint>? sharedConsumed = null;
        bool hasSharedState = ownedRollbackExtent
            && SharedRollbackExtent.TryGetCloseState(cache, out sharedRemaining, out sharedConsumed);
        if (hasSharedState && sharedRemaining is not null)
        {
            foreach (uint page in sharedRemaining)
            {
                if (releaseDedup.Add(page))
                {
                    releasedPages.Add(page);
                }
            }
        }
        if (_releaseAtClose.TryGetValue(cache, out List<uint>? released))
        {
            foreach (uint page in released)
            {
                if ((!hasSharedState || sharedConsumed is null || !sharedConsumed.Contains(page))
                    && !SharedSessionExtent.IsConsumed(cache, page)
                    && releaseDedup.Add(page))
                {
                    releasedPages.Add(page);
                }
            }
        }
        if (_pendingRolledBackPages.TryGetValue(cache, out List<uint>? rolledBack))
        {
            foreach (uint page in rolledBack)
            {
                if ((!hasSharedState || sharedConsumed is null || !sharedConsumed.Contains(page))
                    && releaseDedup.Add(page))
                {
                    releasedPages.Add(page);
                }
            }
        }
        if (releasedPages.Count > 0)
        {
            if (cache.HasOtherRollbackExtentOwner(Locker))
            {
                return (MutationOpen.Publication, OtherWorkspaceRollbackExtentDetail);
            }
            var allocator = new PageAllocator(cache, FormatDescriptor.Jet4Family, cache.KnownExtentPages, allowPendingRollbackExtent: true);
            if (!allocator.TryFreeBulk(null, releasedPages, frees, out string? failure))
            {
                return (MutationOpen.Publication, $"the closing commit cannot free released pages: {failure}");
            }
            HashSet<ulong> lockedMapPages = [];
            foreach (PageEdit free in frees)
            {
                if (lockedMapPages.Add(free.Page))
                {
                    footprint.Add(new LockResource(free.Page, LockPurpose.Map));
                }
            }
        }
        bool wroteSplitDeferred = false;
        if (_deferredCloseEdits.TryGetValue(cache, out List<PageEdit>? closeEdits) && closeEdits.Count > 0)
        {
            if ((_splitDeferredCloseEdits.Contains(cache)
                || closeEdits.Any(e => e.Delta is WholePage or DataPageReplaceRowDelta))
                && releasedPages.Count > 0)
            {
                // 4nfc (evidence/r-q53-conv-abspos-subq-loc/txnddl-commit-rollback-accdb, txnddl-commit-rollback-mdb,
                // dao-ddl-begintrans-accdb, dao-ddl-begintrans-mdb p1-after-rollback-close): after 2+ catalog-creating DDL ops roll
                // back, Close writes the deferred MSysObjects/MSysACEs counts (+1) and then frees the reserved page-1
                // extent (+1, +2 total on 0xE02).
                List<LockResource> countFootprint = [];
                HashSet<ulong> lockedCat = [];
                foreach (PageEdit edit in closeEdits)
                {
                    if (lockedCat.Add(edit.Page))
                    {
                        countFootprint.Add(new LockResource(edit.Page, LockPurpose.TableDef));
                    }
                }
                (MutationOpen countOpen, string? countDetail) = PublishNonTransactional(
                    cache,
                    closeEdits,
                    [.. countFootprint],
                    CommitMode.Immediate,
                    MutationErrorSource.Workspace,
                    out MutationError? countError,
                    allowDuringRollbackExtent: true,
                    allowPendingDeferredWholePage: true);
                if (countError is { } countRefused)
                {
                    return (MutationOpen.Publication, $"the closing catalog-count commit: {countRefused.Describe()}");
                }
                if (countOpen != MutationOpen.None)
                {
                    return (countOpen, countDetail);
                }
                _deferredCloseEdits.Remove(cache);
                _splitDeferredCloseEdits.Remove(cache);
                _ordinalPositionDeferredClose.Remove(cache);
                wroteSplitDeferred = true;
            }
            else
            {
                HashSet<ulong> lockedCatalogPages = [];
                foreach (PageEdit edit in closeEdits)
                {
                    frees.Add(edit);
                    if (lockedCatalogPages.Add(edit.Page))
                    {
                        footprint.Add(new LockResource(edit.Page, LockPurpose.TableDef));
                    }
                }
            }
        }
        bool hadExtraCloseCommit = _closeCommitRequired.Contains(cache) && !wroteSplitDeferred && frees.Count > 0;
        if (released is { Count: > 0 } && frees.Count == 0 && !_allocatedGlobalMap.Contains(cache) && !_closeCommitRequired.Contains(cache) && !_foldedCloseCommitRequired.Contains(cache))
        {
            ClearCloseState(cache, ownedRollbackExtent);
            return (MutationOpen.None, null);
        }
        (MutationOpen open, string? detail) = PublishNonTransactional(
            cache,
            frees,
            [.. footprint],
            CommitMode.Immediate,
            MutationErrorSource.Workspace,
            out MutationError? error,
            allowDuringRollbackExtent: true,
            allowPendingDeferredWholePage: true);
        if (open == MutationOpen.None && error is null && hadExtraCloseCommit)
        {
            (open, detail) = PublishNonTransactional(
                cache,
                [],
                [],
                CommitMode.Immediate,
                MutationErrorSource.Workspace,
                out error,
                allowDuringRollbackExtent: true,
                allowPendingDeferredWholePage: true);
        }
        if (open == MutationOpen.None && error is null)
        {
            ClearCloseState(cache, ownedRollbackExtent);
        }
        else if (ownedRollbackExtent && _unresolved.Contains(cache))
        {
            SharedRollbackExtent.MarkBlocked(cache);
        }
        return error is { } refused ? (MutationOpen.Publication, $"the closing commit: {refused.Describe()}") : (open, detail);
    }

    private void ClearCloseState(PageCache cache, bool ownedRollbackExtent)
    {
        _releaseAtClose.Remove(cache);
        _allocatedGlobalMap.Remove(cache);
        _jet4MdbRollbackPending.Remove(cache);
        _reservedExtent.Remove(cache);
        _reusableExtentSession.Remove(cache);
        _sessionReservedExtent.Remove(cache);
        SharedSessionExtent.Clear(cache);
        _rollbackExtentPending.Remove(cache);
        _pendingGroup2AllocatedPages.Remove(cache);
        _closeCommitRequired.Remove(cache);
        _foldedCloseCommitRequired.Remove(cache);
        _deferredCloseEdits.Remove(cache);
        _splitDeferredCloseEdits.Remove(cache);
        _ordinalPositionDeferredClose.Remove(cache);
        foreach ((PageCache Cache, uint Page) key in _pendingDdlRollbackRowCountDeltas.Keys.Where(k => ReferenceEquals(k.Cache, cache)).ToArray())
        {
            _pendingDdlRollbackRowCountDeltas.Remove(key);
        }
        foreach ((PageCache Cache, uint Page) key in _pendingDdlRollbackUniqueEntryCounts.Keys.Where(k => ReferenceEquals(k.Cache, cache)).ToArray())
        {
            _pendingDdlRollbackUniqueEntryCounts.Remove(key);
        }
        _pendingRolledBackPages.Remove(cache);
        _stagedCommitRemovals.Remove(cache);
        _pendingReservedGap.Remove(cache);
        _pendingSql3010ReservedGap.Remove(cache);
        _pendingTxnDdlReservedGap.Remove(cache);
        _pending3022SplitHoles.Remove(cache);
        _pendingRetiredChainPages.Remove(cache);
        cache.UnregisterRollbackExtentOwner(Locker);
        if (ownedRollbackExtent && !cache.HasPendingRollbackExtent)
        {
            SharedRollbackExtent.Clear(cache);
        }
    }

    internal FileParticipant EnlistFor(OperationFrame operation, PageCache cache)
    {
        if (!_participants.TryGetValue(cache, out FileParticipant? p))
        {
            PrivateOverlay overlay = cache.CreateOverlay(Locker);
            // Overlay scope 0 is the outermost level (or the automatic operation); one more scope per enclosing level.
            for (int level = 1; level < _frames.Count; level++)
            {
                overlay.BeginScope();
            }
            p = new FileParticipant(cache, overlay);
            _participants.Add(cache, p);
            _participantOrder.TryAdd(cache, ++_nextParticipantOrder);
            if (!operation.ScopesOpen)
            {
                operation.CreatedWithoutScope = p;
            }
        }
        if (operation.ScopesOpen && !operation.Scoped.Contains(p))
        {
            if (_frames.Count > 0)
            {
                p.Overlay.BeginScope();
            }
            operation.Scoped.Add(p);
        }
        return p;
    }

    internal void EndOperation(OperationFrame operation, AcceptedRowChange? single, IReadOnlyList<AcceptedRowChange>? changes, bool commit)
    {
        if (operation.ScopesOpen && operation.HasScoped)
        {
            foreach (FileParticipant p in operation.Scoped)
            {
                if (p.Overlay.Depth > 0)
                {
                    if (commit)
                    {
                        p.Overlay.CommitScope();
                    }
                    else
                    {
                        p.RollbackScope();
                    }
                }
                else if (!commit)
                {
                    p.Rollback();
                    if (_frames.Count == 0 && !_statementHasSideEffect && !_pending.Exists(c => ReferenceEquals(c.Physical?.File, p.Cache)))
                    {
                        p.Dispose();
                        _participants.Remove(p.Cache);
                    }
                }
            }
        }
        else if (!commit && operation.CreatedWithoutScope is { } created)
        {
            created.Dispose();
            _participants.Remove(created.Cache);
        }
        operation.DeferredSingle = null;
        operation.PromotedSingle = null;
        _operation = null;
        if (!commit)
        {
            return;
        }
        if (single is not null)
        {
            RecordAccepted(single);
        }
        else if (changes is not null)
        {
            for (int i = 0; i < changes.Count; i++)
            {
                RecordAccepted(changes[i]);
            }
        }
    }

    /// <summary>Whether this Workspace accepted, and has not published, a change of <paramref name="row"/>.</summary>
    public bool HasAcceptedChange(MutationSemantics table, RowId row) =>
        _acceptedByTable.TryGetValue(table, out TableAcceptedIndex? index) && index.RowCounts.ContainsKey(row);

    /// <summary>Whether this Workspace holds unpublished accepted changes of the table.</summary>
    public bool HasAcceptedChanges(MutationSemantics table) =>
        _acceptedByTable.TryGetValue(table, out TableAcceptedIndex? index) && index.TotalCount > 0;

    internal void Register(EditFrame frame) => _edits.Add(frame);

    internal void Unregister(EditFrame frame) => _edits.Remove(frame);

    internal void Register(PopulationFamily population) => _populations.Add(population);

    internal void Unregister(PopulationFamily population) => _populations.Remove(population);

    internal void Register(TableCursor cursor)
    {
        for (int i = _tableCursors.Count - 1; i >= 0; i--)
        {
            if (!_tableCursors[i].TryGetTarget(out TableCursor? existing))
            {
                _tableCursors.RemoveAt(i);
            }
            else if (ReferenceEquals(existing, cursor))
            {
                return;
            }
        }
        _tableCursors.Add(new WeakReference<TableCursor>(cursor));
    }

    internal void Unregister(TableCursor cursor)
    {
        for (int i = _tableCursors.Count - 1; i >= 0; i--)
        {
            if (!_tableCursors[i].TryGetTarget(out TableCursor? existing) || ReferenceEquals(existing, cursor))
            {
                _tableCursors.RemoveAt(i);
            }
        }
    }

    private void NotifyRollbackObservers(ExplicitFrame frame, int _)
    {
        foreach (PopulationFamily pop in _populations)
        {
            pop.OnTransactionRollback(frame);
        }
        NotifyTableCursorsRollback();
    }

    private void NotifyTableCursorsRollback()
    {
        for (int i = _tableCursors.Count - 1; i >= 0; i--)
        {
            if (_tableCursors[i].TryGetTarget(out TableCursor? cursor))
            {
                cursor.OnTransactionRollback();
            }
            else
            {
                _tableCursors.RemoveAt(i);
            }
        }
    }

    public void Dispose() => Close();

    private void RecordAccepted(AcceptedRowChange change)
    {
        if (_frames.Count > 0)
        {
            ExplicitFrame frame = _frames[^1];
            frame.Changes.Add(change);
            frame.NotePhysicalFile(change.Physical?.File);
            if (change.Physical is { } changePhys && AllocatesGlobalMapPage(changePhys))
            {
                (frame.GlobalMapAllocatedCaches ??= []).Add(changePhys.File);
            }
            if (_statement is null)
            {
                frame.HasNonInsertSelectWork = true;
            }
            if (change.Physical is null)
            {
                frame.UnwrittenCount++;
            }
        }
        else
        {
            _pending.Add(change);
            if (change.Physical is null)
            {
                _unwrittenPendingCount++;
            }
        }
        IndexAdded(change);
    }

    private void IndexAdded(AcceptedRowChange change)
    {
        if (!_acceptedByTable.TryGetValue(change.Table, out TableAcceptedIndex? tableIndex))
        {
            tableIndex = new TableAcceptedIndex();
            _acceptedByTable.Add(change.Table, tableIndex);
        }
        tableIndex.TotalCount++;
        if (change.Original is { } row)
        {
            ref int rowCount = ref CollectionsMarshal.GetValueRefOrAddDefault(tableIndex.RowCounts, row, out _);
            rowCount++;
        }
        if (change.Physical is { } physical)
        {
            if (HasGlobalMapActivity(physical))
            {
                IncrementCount(_unpublishedGlobalMapActivity, physical.File);
            }
            if (physical.HasReservedExtent || physical.ReservedExtentPages.Count > 0)
            {
                IncrementCount(_unpublishedReservedExtent, physical.File);
            }
            if (physical.ReservedExtentPages.Count > 0 || physical.AllocatedNextExtent)
            {
                IncrementCount(_unpublishedReusableExtent, physical.File);
            }
            if (physical.ConsumedReservedPages.Count > 0 || physical.ReservedExtentPages.Count > 0)
            {
                if (!_unpublishedExtentChanges.TryGetValue(physical.File, out List<PhysicalChange>? extList))
                {
                    _unpublishedExtentChanges[physical.File] = extList = [];
                }
                extList.Add(physical);
            }
        }
    }

    private void IndexRemoved(AcceptedRowChange change)
    {
        if (_acceptedByTable.TryGetValue(change.Table, out TableAcceptedIndex? tableIndex))
        {
            tableIndex.TotalCount--;
            if (change.Original is { } row && tableIndex.RowCounts.TryGetValue(row, out int rowCount))
            {
                if (rowCount <= 1)
                {
                    tableIndex.RowCounts.Remove(row);
                }
                else
                {
                    tableIndex.RowCounts[row] = rowCount - 1;
                }
            }
            if (tableIndex.TotalCount <= 0)
            {
                _acceptedByTable.Remove(change.Table);
            }
        }
        if (change.Physical is { } physical)
        {
            if (HasGlobalMapActivity(physical))
            {
                DecrementCount(_unpublishedGlobalMapActivity, physical.File);
            }
            if (physical.HasReservedExtent || physical.ReservedExtentPages.Count > 0)
            {
                DecrementCount(_unpublishedReservedExtent, physical.File);
            }
            if (physical.ReservedExtentPages.Count > 0 || physical.AllocatedNextExtent)
            {
                DecrementCount(_unpublishedReusableExtent, physical.File);
            }
            if ((physical.ConsumedReservedPages.Count > 0 || physical.ReservedExtentPages.Count > 0)
                && _unpublishedExtentChanges.TryGetValue(physical.File, out List<PhysicalChange>? extList))
            {
                for (int ei = extList.Count - 1; ei >= 0; ei--)
                {
                    if (ReferenceEquals(extList[ei], physical))
                    {
                        extList.RemoveAt(ei);
                        break;
                    }
                }
                if (extList.Count == 0)
                {
                    _unpublishedExtentChanges.Remove(physical.File);
                }
            }
        }
    }

    private void UnindexChanges(List<AcceptedRowChange> changes)
    {
        for (int i = 0; i < changes.Count; i++)
        {
            IndexRemoved(changes[i]);
        }
    }

    private void ClearAcceptedIndex()
    {
        Debug.Assert(_frames.Count == 0);
        _acceptedByTable.Clear();
        _unpublishedGlobalMapActivity.Clear();
        _unpublishedReservedExtent.Clear();
        _unpublishedReusableExtent.Clear();
        _unpublishedExtentChanges.Clear();
        _unwrittenPendingCount = 0;
    }

    private static void IncrementCount(Dictionary<PageCache, int> counts, PageCache file)
    {
        ref int count = ref CollectionsMarshal.GetValueRefOrAddDefault(counts, file, out _);
        count++;
    }

    private static void DecrementCount(Dictionary<PageCache, int> counts, PageCache file)
    {
        if (counts.TryGetValue(file, out int count))
        {
            if (count <= 1)
            {
                counts.Remove(file);
            }
            else
            {
                counts[file] = count - 1;
            }
        }
    }

    private static void Consume(List<AcceptedRowChange> changes)
    {
        foreach (AcceptedRowChange c in changes)
        {
            if (c.Ticket is { } ticket)
            {
                ticket.Disposition = TicketDisposition.ConsumedWithoutRow;
            }
        }
    }

    private void ReleaseLocks(LockLifetime lifetime)
    {
        foreach (PageCache file in _locked)
        {
            file.Locks.ReleaseAll(Locker, lifetime);
        }
    }

    private void RestoreOrReleaseParticipants(ExplicitFrame poppedFrame, IReadOnlyCollection<FileParticipant>? keepScoped = null)
    {
        if (poppedFrame.BaselineScopedParticipants is { Count: > 0 } baseline)
        {
            var kept = new HashSet<FileParticipant>(baseline, ReferenceEqualityComparer.Instance);
            foreach (FileParticipant p in baseline)
            {
                if (_participants.TryGetValue(p.Cache, out FileParticipant? current) && ReferenceEquals(current, p))
                {
                    p.RollbackScope();
                }
            }
            if (keepScoped is { Count: > 0 })
            {
                foreach (FileParticipant p in keepScoped)
                {
                    kept.Add(p);
                }
            }
            foreach (FileParticipant p in _participants.Values.ToArray())
            {
                if (!kept.Contains(p) && !_unresolved.Contains(p.Cache))
                {
                    p.Dispose();
                    _participants.Remove(p.Cache);
                }
            }
        }
        else if (keepScoped is { Count: > 0 })
        {
            var kept = new HashSet<FileParticipant>(keepScoped, ReferenceEqualityComparer.Instance);
            foreach (FileParticipant p in _participants.Values.ToArray())
            {
                if (!kept.Contains(p) && !_unresolved.Contains(p.Cache))
                {
                    p.Dispose();
                    _participants.Remove(p.Cache);
                }
            }
        }
        else
        {
            ReleaseParticipants();
        }
    }

    /// <summary>
    /// Restores snapshotted depth-0 metadata when surviving baseline or statement-scoped participants remain after a
    /// depth 1 -> 0 rollback/discard (preserving live <see cref="_lazyBursts"/> timestamps from real disk commits),
    /// or clears it when no depth-0 participants remain (BUG-CRB-034, II-09 §25, W-05, R-TXN-1).
    /// </summary>
    private void RestoreOrClearDepth0Metadata(ExplicitFrame poppedFrame, bool clearLazyBurstsWhenNoBaseline)
    {
        if (poppedFrame.BaselineScopedParticipants is { Count: > 0 })
        {
            _sideEffectRoles.Clear();
            if (poppedFrame.BaselineSideEffectRoles is { Count: > 0 } savedRoles)
            {
                foreach (((PageCache Cache, ulong Page) key, PageRole role) in savedRoles)
                {
                    _sideEffectRoles[key] = role;
                }
            }
            _pendingCloseCommit.Clear();
            if (poppedFrame.BaselinePendingCloseCommit is { Count: > 0 } savedClose)
            {
                _pendingCloseCommit.UnionWith(savedClose);
            }
            return;
        }
        if (_statementScopedParticipants is { Count: > 0 })
        {
            _sideEffectRoles.Clear();
            if (_statementSavedSideEffectRoles is { Count: > 0 } savedRoles)
            {
                foreach (((PageCache Cache, ulong Page) key, PageRole role) in savedRoles)
                {
                    _sideEffectRoles[key] = role;
                }
            }
            _pendingCloseCommit.Clear();
            if (_statementSavedPendingCloseCommit is { Count: > 0 } savedClose)
            {
                _pendingCloseCommit.UnionWith(savedClose);
            }
            return;
        }
        _sideEffectRoles.Clear();
        _pendingCloseCommit.Clear();
        if (clearLazyBurstsWhenNoBaseline)
        {
            _lazyBursts.Clear();
            _lastLazyBurstWasInsert.Clear();
        }
    }

    private void ReleaseParticipants()
    {
        foreach (FileParticipant p in _participants.Values)
        {
            p.Dispose();
        }
        _participants.Clear();
    }
}
