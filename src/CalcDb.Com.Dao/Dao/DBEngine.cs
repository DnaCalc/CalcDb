using System.Globalization;
using System.Text;
using CalcDb.Catalog;
using CalcDb.Com.Com;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Expressions.Host;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Storage.Windows;

namespace CalcDb.Com.Dao;

/// <summary>
/// The engine state of one binding on one apartment thread: what survives the release of every DBEngine reference
/// (R-ACT-1 ACT-RETAIN: a DBEngine created again still reports the earlier Errors), the Errors list (R-ORACLE-1 OR-OBS)
/// and the default session, created at its first touch (R-DAO-1 DAO-BOOT).
/// </summary>
internal sealed class EngineState(HostBinding binding) : IPublicationTarget
{
    private WorkspaceObject? _defaultWorkspace;
    private string _defaultUser = "admin";
    private ErrorsObject? _errors;
    private ulong _nextSeq;

    // Per-engine temp-DB page allocator for table-opened dynaset (2) and snapshot (4) families
    // (r-q24-bookmarks/q1a-snap-w-beside-dynaset-unmoved, r-q24-bookmarks/q1b-snap-w-beside-2-dynasets,
    // r-q24-bookmarks/r2-q1-gap-reuse, r-q24-bookmarks/r2-q1-snap-t-beside-big-dynaset,
    // r-q24-bookmarks/r2-q1-snap-t-beside-big-snapshot, r-cursor-1/life-requery,
    // r-cursor-1b/clone-bookmark-sharing).
    // Each family allocates 2 overhead pages + its data pages (minimum 1 data page = 3 pages initial, so first
    // data page is startPage + 2 -> 0x0300, 0x0600, 0x0900 for small families, 0x0a00 beside a 2048-row dynaset
    // spanning 2 + 5 = 7 pages, 0x4200 beside a 2048-row Big snapshot spanning 2 + 61 = 63 pages). Clones share
    // their family root's allocation; table-type (1), forward-only (8) and SELECT query recordsets take no pages.
    private readonly Dictionary<uint, RecordsetObject> _tempAllocations = [];

    /// <summary>The open Database sessions of this engine, whose caches its Workspaces publish into (W-05/same-width-mutation).</summary>
    public List<DatabaseObject> Sessions { get; } = [];

    /// <summary>True when at least one table-opened dynaset or snapshot family currently holds temp-DB pages.</summary>
    public bool HasOpenTempAllocations => _tempAllocations.Count > 0;

    /// <summary>
    /// Lowest free 3-page start page (&gt;= 1) in ACE's per-engine temp-DB page allocator, excluding
    /// <paramref name="excludingFamilyRoot"/> (for Requery). Sets <paramref name="hasMultiPageNeighbour"/> when any
    /// other family occupies more than 3 pages and <paramref name="hasUnrecordedMultiPageNeighbour"/> when a
    /// multi-page neighbour's exact page span is not recorded (e.g. partially populated, MDB, LVAL, or interleaved).
    /// </summary>
    public uint PeekFreeTempStartPage(
        RecordsetObject? excludingFamilyRoot,
        out bool hasMultiPageNeighbour,
        out bool hasUnrecordedMultiPageNeighbour)
    {
        hasMultiPageNeighbour = false;
        hasUnrecordedMultiPageNeighbour = false;
        if (_tempAllocations.Count == 0)
        {
            return 1;
        }
        var intervals = new List<(uint Start, uint End)>(_tempAllocations.Count);
        foreach ((uint startPage, RecordsetObject holder) in _tempAllocations)
        {
            if (ReferenceEquals(holder, excludingFamilyRoot))
            {
                continue;
            }
            if (holder.IsPastFirstTempPage())
            {
                hasMultiPageNeighbour = true;
            }
            if (!holder.TryGetOccupiedTempPageCount(startPage, out uint pageCount))
            {
                hasUnrecordedMultiPageNeighbour = true;
                pageCount = 3;
            }
            intervals.Add((startPage, startPage + pageCount - 1));
        }
        if (intervals.Count == 0)
        {
            return 1;
        }
        intervals.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        for (int i = 1; i < intervals.Count; i++)
        {
            if (intervals[i].Start <= intervals[i - 1].End)
            {
                hasUnrecordedMultiPageNeighbour = true;
            }
        }
        uint candidate = 1;
        foreach ((uint start, uint end) in intervals)
        {
            if (candidate + 2 < start)
            {
                break;
            }
            if (end >= candidate)
            {
                candidate = end + 1;
            }
        }
        return candidate;
    }

    /// <summary>True when any open Database on this engine holds another open <see cref="SelectRecordsetObject"/>.</summary>
    public bool HasOtherOpenSelectRecordsets(SelectRecordsetObject self)
    {
        foreach (DatabaseObject session in Sessions)
        {
            foreach (IDatabaseRecordset rs in session.OpenRecordsets)
            {
                if (rs is SelectRecordsetObject other && !ReferenceEquals(other, self) && !other.Closed)
                {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>Claim <paramref name="startPage"/> for the table-opened dynaset or snapshot family rooted at <paramref name="familyRoot"/>.</summary>
    public void OccupyTempPages(uint startPage, RecordsetObject familyRoot)
    {
        foreach ((uint existingStart, RecordsetObject holder) in _tempAllocations)
        {
            if (!ReferenceEquals(holder, familyRoot) && existingStart < startPage && !holder.IsFullyPopulated())
            {
                holder.MarkHigherAllocationOpenedWhileUnpopulated();
            }
        }
        _tempAllocations[startPage] = familyRoot;
    }

    /// <summary>Release <paramref name="startPage"/> if still held by <paramref name="familyRoot"/>.</summary>
    public void ReleaseTempPages(uint startPage, RecordsetObject familyRoot)
    {
        if (_tempAllocations.TryGetValue(startPage, out RecordsetObject? holder) && ReferenceEquals(holder, familyRoot))
        {
            _tempAllocations.Remove(startPage);
        }
    }

    /// <summary>
    /// True when any other open family has an unrecorded multi-page span or intersects
    /// <c>[startPage, startPage + pageCount - 1]</c>, indicating potentially non-contiguous interleaved growth (unrecorded).
    /// </summary>
    public bool HasInterleavedTempPages(uint startPage, uint pageCount, RecordsetObject familyRoot)
    {
        uint endPage = startPage + pageCount - 1;
        foreach ((uint otherStart, RecordsetObject holder) in _tempAllocations)
        {
            if (ReferenceEquals(holder, familyRoot))
            {
                continue;
            }
            if (!holder.TryGetOccupiedTempPageCount(otherStart, out uint otherCount))
            {
                return true;
            }
            uint otherEnd = otherStart + otherCount - 1;
            if (otherStart <= endPage && otherEnd >= startPage)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// The writable file of the open Database whose cache a Workspace publishes (II-08 §19): that session's writer lease
    /// (<see cref="DatabaseObject.Writable"/>). A cache with no open Database (closed while its level stayed open,
    /// TXN-CLOSE) is not written.
    /// </summary>
    private ComDatabaseSession? FindOpenSession(PageCache cache)
    {
        foreach (DatabaseObject d in Sessions)
        {
            if (ReferenceEquals(d.Cache, cache))
            {
                return d.Session;
            }
            if (d.FindLinkedSession(cache) is { } linked)
            {
                return linked;
            }
        }
        return null;
    }

    public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
    {
        if (FindOpenSession(cache) is { } session)
        {
            return session.Writable(pages, out failure);
        }
        failure = "no open Database of this engine caches the file";
        return null;
    }

    /// <summary>
    /// Whether the open Database owning <paramref name="cache"/> is an exclusive session (DAO CreateDatabase or
    /// OpenDatabase with Exclusive=True), selecting page-0 commit counter slot <c>[0x0E00, 0x0E02)</c>
    /// (R-FMT-2; R-CRASH-1 CRASH-ORDER; evidence/r-q41-create-session-counter).
    /// </summary>
    public bool IsExclusiveSession(PageCache cache) => FindOpenSession(cache)?.Exclusive ?? false;

    /// <summary>
    /// Whether the pooled session owning <paramref name="cache"/> opened read-only and non-exclusively first,
    /// routing shared commits to page-0 slot <c>[0x0E04, 0x0E06)</c> (<c>r-q52/mh-rofirst-dynaset-edit-*</c>).
    /// </summary>
    public bool IsSecondaryCommitSlot(PageCache cache) =>
        FindOpenSession(cache) is { } session && ((IPublicationTarget)session).IsSecondaryCommitSlot(cache);

    public LargeFileSealOutcome? TryAutoSealLargeFileMode(PageCache cache) =>
        FindOpenSession(cache)?.TryAutoSealLargeFileMode(cache);

    /// <summary>ACE default <c>dbPageTimeout</c> in milliseconds (evidence/r-fix-cat-txn/cat-xproc-catalog-visibility 8a01a7b908.a1 call 19).</summary>
    internal const int DefaultPageTimeoutMs = 5000;

    /// <summary>
    /// Minimum effective <c>dbPageTimeout</c> floor in milliseconds: sealed ACE 16 evidence proves
    /// <c>SetOption(dbPageTimeout=6, 100)</c> stays stale after 300 ms
    /// (<c>evidence/r-q100-ready-gate/lock-xproc-pessimistic-page-vs-row-and-timeout-accdb-mdb</c> <c>9e1e971ea2.a1</c>),
    /// whereas <c>500 ms</c> and <c>1000 ms</c> refresh on schedule
    /// (<c>evidence/r-lock-mixed-engine/lock-mixed-read-refresh-id-schema-accdb</c>).
    /// </summary>
    internal const int MinEffectivePageTimeoutMs = 500;

    private int _pageTimeoutMs = DefaultPageTimeoutMs;

    /// <summary>Current effective <c>dbPageTimeout</c> in milliseconds (option 6), configured via <c>DBEngine.SetOption(dbPageTimeout=6, value)</c>.</summary>
    public int PageTimeoutMs => Volatile.Read(ref _pageTimeoutMs);

    /// <summary>Set <c>dbPageTimeout</c> (option 6, in milliseconds); non-positive values (<c>&lt;= 0</c>) restore ACE's default (<see cref="DefaultPageTimeoutMs"/>), and positive values clamp to <see cref="MinEffectivePageTimeoutMs"/>.</summary>
    public void SetPageTimeoutMs(int value) =>
        Volatile.Write(ref _pageTimeoutMs, value > 0 ? Math.Max(MinEffectivePageTimeoutMs, value) : DefaultPageTimeoutMs);

    /// <summary>True once <c>DBEngine.Idle</c> has been called since the last <c>CreateQueryDef</c> deferred commit (<c>r-q54-excl-ddl-ix-cmd/dao-dbengine-idle-*</c>).</summary>
    internal bool IdleCalledForDeferredQueryDef { get; set; }

    /// <summary>Opt-in host extension context attached to this engine (null keeps standalone ACE 3085 behavior; W-06/host-extension I-HOST-1).</summary>
    public ExpressionHostContext? HostContext { get; set; }

    private List<ComHostExtensionSession>? _hostExtensionSessions;
    private int _liveEngines;
    private int _engineGeneration;
    private ulong _lastIdentityWorkspaceId;
    private int _lastIdentityEngineGeneration;

    internal int EngineGeneration => Volatile.Read(ref _engineGeneration);

    public void IncrementLiveEngines()
    {
        if (Interlocked.Increment(ref _liveEngines) == 1)
        {
            Interlocked.Increment(ref _engineGeneration);
        }
    }

    public void DecrementLiveEngines()
    {
        if (Interlocked.Decrement(ref _liveEngines) <= 0)
        {
            ReleaseHostExtensionsIfUnused();
        }
    }

    internal void MarkWorkspaceRecordedIdentity(WorkspaceObject workspace)
    {
        _lastIdentityWorkspaceId = workspace.WorkspaceId;
        _lastIdentityEngineGeneration = EngineGeneration;
    }

    internal bool HasLastIdentityFromPriorEngineGeneration() =>
        _lastIdentityWorkspaceId != 0 && _lastIdentityEngineGeneration != EngineGeneration;

    internal bool HasLastIdentityOnOtherWorkspace(ulong workspaceId) =>
        _lastIdentityWorkspaceId != 0 && _lastIdentityWorkspaceId != workspaceId;

    public void AttachHostExtension(ComHostExtensionSession session, bool setAsHostContext = true)
    {
        ArgumentNullException.ThrowIfNull(session);
        _hostExtensionSessions ??= [];
        if (!_hostExtensionSessions.Contains(session))
        {
            _hostExtensionSessions.Add(session);
        }
        if (setAsHostContext)
        {
            HostContext = session.Context;
        }
    }

    public void ReleaseHostExtensionsIfUnused()
    {
        if (Volatile.Read(ref _liveEngines) > 0 || Sessions.Count > 0)
        {
            return;
        }
        HostContext = null;
        if (_hostExtensionSessions is { Count: > 0 } sessions)
        {
            for (int i = 0; i < sessions.Count; i++)
            {
                sessions[i].Dispose();
            }
            sessions.Clear();
            _hostExtensionSessions = null;
        }
    }

    /// <summary>Monotonic sequence for ordering recordset opens against Workspace BeginTrans frames (<c>r-txn-1b/ws2-reader-after-other-rollback</c>).</summary>
    public ulong NextSequence() => ++_nextSeq;

    public HostBinding Binding { get; } = binding;

    /// <summary>The latest failure, replacing the earlier one; a success never clears it.</summary>
    public List<Failure> Errors { get; } = [];

    /// <summary>The engine's singleton Errors collection, surviving DBEngine release and re-creation (r-q-wire/retain-errors-after-engine-release).</summary>
    public ErrorsObject ErrorsCollection => _errors ??= new ErrorsObject(this);

    public void Record(Failure failure)
    {
        Errors.Clear();
        if (failure.Preceding is { } preceding)
        {
            Errors.Add(preceding);
        }
        Errors.Add(failure);
    }

    /// <summary>The default Workspace, created by the first touch; the engine state keeps it for its lifetime.</summary>
    public WorkspaceObject DefaultWorkspace => _defaultWorkspace ??= new WorkspaceObject(this, "#Default Workspace#", _defaultUser, isDefault: true);

    /// <summary>Set the default user name before the default Workspace is created (r-dao-1-err-1/sec-logon-defaults call 8).</summary>
    public void SetDefaultUser(string user) => _defaultUser = user;

    /// <summary>Whether the default session exists yet (DAO-BOOT: SystemDB reads "" before it).</summary>
    public bool Touched => _defaultWorkspace is not null;

    /// <summary>
    /// The Workspaces after the default one, in Append order; duplicates allowed (DAO-BOOT). Not references: each stays
    /// while a client holds it and leaves at its last release or Close (R-ACT-1 ENGINE-IDENTITY).
    /// </summary>
    public List<WorkspaceObject> Appended { get; } = [];

    /// <summary>The accepted, unpublished changes of this engine's Workspaces, as its reads ask for them (W-05/edit-frames).</summary>
    public UnpublishedChanges Changes { get; } = new();

    /// <summary>ACE default <c>dbMaxLocksPerFile</c> (evidence/r-q94-ready-gate/maxlocksperfile-and-copyfromrecordset-shape-accdb 53113f13f1.a1 call 132).</summary>
    internal const int DefaultMaxLocksPerFile = 9500;

    /// <summary>Default <see cref="PageCache"/> frame cap (16,384 × 4 KiB = 64 MiB demand-allocated slabs).</summary>
    internal const int DefaultMaxBufferFrames = 16_384;

    /// <summary>Minimum <see cref="PageCache"/> frame cap (64 × 4 KiB = 256 KiB) when configured via <c>dbMaxBufferSize</c>.</summary>
    internal const int MinMaxBufferFrames = 64;

    /// <summary>Maximum <see cref="PageCache"/> frame cap on 32-bit hosts (131,072 × 4 KiB = 512 MiB).</summary>
    internal const int MaxMaxBufferFrames32 = 131_072;

    /// <summary>Maximum <see cref="PageCache"/> frame cap on 64-bit hosts (1,048,576 × 4 KiB = 4 GiB; A-04 §§6.2, 6.6, P5).</summary>
    internal const int MaxMaxBufferFrames64 = 1_048_576;

    /// <summary>Maximum <see cref="PageCache"/> frame cap for the current host process width when configured via <c>dbMaxBufferSize</c>.</summary>
    internal static int MaxMaxBufferFrames => Environment.Is64BitProcess ? MaxMaxBufferFrames64 : MaxMaxBufferFrames32;

    /// <summary>Current per-file lock limit configured via <c>DBEngine.SetOption(dbMaxLocksPerFile=62, value)</c>.</summary>
    public int MaxLocksPerFile { get; private set; } = DefaultMaxLocksPerFile;

    /// <summary>Current <c>dbMaxBufferSize</c> value in KiB (<c>0</c> = default), configured via <c>DBEngine.SetOption(dbMaxBufferSize=8, value)</c>.</summary>
    public int MaxBufferSizeKb { get; private set; }

    /// <summary>
    /// Effective <see cref="PageCache"/> frame cap for newly opened DAO sessions, derived from <see cref="MaxBufferSizeKb"/>:
    /// <c>0</c> restores <see cref="DefaultMaxBufferFrames"/> (16,384 frames = 64 MiB); positive KiB maps to
    /// <c>Math.Clamp(kb / 4, MinMaxBufferFrames, MaxMaxBufferFrames)</c> frames (up to 1,048,576 frames = 4 GiB on 64-bit hosts).
    /// </summary>
    public int CacheFrames => MaxBufferSizeKb > 0
        ? Math.Clamp(MaxBufferSizeKb / 4, MinMaxBufferFrames, MaxMaxBufferFrames)
        : DefaultMaxBufferFrames;

    /// <summary>
    /// Set <c>dbMaxBufferSize</c> (option 8, in KiB) for newly opened DAO sessions; non-positive values (<c>&lt;= 0</c>)
    /// restore the default (<see cref="DefaultMaxBufferFrames"/>).
    /// </summary>
    public void SetMaxBufferSizeKb(int value) => MaxBufferSizeKb = value > 0 ? value : 0;

    /// <summary>Set <c>dbMaxLocksPerFile</c> on this engine and on every Workspace's coordinator (those made later included); non-positive values restore ACE's default (<see cref="DefaultMaxLocksPerFile"/>).</summary>
    public void SetMaxLocksPerFile(int value)
    {
        MaxLocksPerFile = value > 0 ? value : DefaultMaxLocksPerFile;
        foreach (TransactionCoordinator w in Changes.Workspaces)
        {
            w.MaxLocksPerFile = MaxLocksPerFile;
        }
    }

    /// <summary>
    /// The conflict wait every Workspace of this engine uses: dbLockRetry × dbLockDelay as SetOption last set them, ACE's
    /// 20 × 100 ms until then (qualified.md R-TXN-1 TXN-LOCAL; W-05/local-lockers-rebase). Several DBEngine objects of one
    /// process are one engine (TXN-LOCAL), as they are one engine state here.
    /// </summary>
    public LockWaitPolicy LockWait { get; private set; } = LockWaitPolicy.Default;

    /// <summary>Set the wait of this engine and of each of its Workspaces' coordinators, those made later included.</summary>
    public void SetLockWait(LockWaitPolicy policy)
    {
        LockWait = policy;
        foreach (TransactionCoordinator w in Changes.Workspaces)
        {
            w.WaitPolicy = policy;
        }
    }

    /// <summary>A locker identity for a new Workspace: each Workspace is a locker of its own (II-09; D-TXN-1), unique in the process.</summary>
    public static LockerId NextLocker() => ComDatabaseSession.NextLocker();
}

/// <summary>
/// DBEngine (_DBEngine, dual). Engine identity follows R-ACT-1 ACT-THREAD ENGINE-IDENTITY and ACT-FACTORY: within one
/// apartment every creation route returns the one live engine. Aggregation is refused as ACT-AGGREGATE observed:
/// CLASS_E_NOAGGREGATION while no engine exists yet, E_UNEXPECTED once one does (<see cref="AggregationRefusal"/>).
/// </summary>
internal sealed unsafe class DBEngineObject : DaoObject
{
    /// <summary>DBEngine.Version on the reference build (r-dao-1-err-1/manifest-library: "16.0").</summary>
    public const string AceVersion = "16.0";

    private static readonly InterfaceDecl Decl = DaoTypes.DBEngine;
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Version", (self, args) => Text(AceVersion))
        .Get("Workspaces", (self, args) => Object(((DBEngineObject)self).WorkspacesCollection))
        .Get("Errors", (self, args) => Object(((DBEngineObject)self).ErrorsCollection))
        .Get("Properties", (self, args) => ((DBEngineObject)self).PropertiesCollection())
        .Get("LoginTimeout", (self, args) => Int16(20))
        .Get("IniPath", (self, args) => Text(""))
        .Get("DefaultType", (self, args) => Int32(2))
        .Put("DefaultType", (self, args) => ((DBEngineObject)self).PutDefaultType(args[^1]))
        .Put("DefaultUser", (self, args) => ((DBEngineObject)self).PutDefaultUser(args[^1]))
        .Put("DefaultPassword", (self, args) => ((DBEngineObject)self).PutDefaultPassword(args[^1]))
        .Get("SystemDB", (self, args) => Text(((DBEngineObject)self).Engine.Touched ? "system.mdb" : ""))
        .Method("CreateWorkspace", (self, args) => ((DBEngineObject)self).CreateWorkspace(args))
        .Method("CompactDatabase", (self, args) => ((DBEngineObject)self).CompactDatabase(args))
        .Method("RepairDatabase", (self, args) => ((DBEngineObject)self).RepairDatabase(args[0]))
        .Method("Idle", (self, args) => ((DBEngineObject)self).Idle(args))
        .Method("SetOption", (self, args) => ((DBEngineObject)self).SetOption(args[0], args[1]))
        .Method("OpenDatabase", (self, args) => ((DBEngineObject)self).Engine.DefaultWorkspace.OpenDatabase(args))
        .Method("CreateDatabase", (self, args) => ((DBEngineObject)self).Engine.DefaultWorkspace.CreateDatabase(args))
        // DBEngine's transaction members are the default Workspace's: the first touch creates it (DAO-BOOT) and its
        // failures come from DAO.Workspace (r-dao-1-err-1/boot-first-begintrans: eng.Rollback 3034 "DAO.Workspace").
        .Method("BeginTrans", (self, args) => ((DBEngineObject)self).Engine.DefaultWorkspace.BeginTrans())
        .Method("CommitTrans", (self, args) => ((DBEngineObject)self).Engine.DefaultWorkspace.CommitTrans(args.Length > 0 ? args[0] : 0))
        .Method("Rollback", (self, args) => ((DBEngineObject)self).Engine.DefaultWorkspace.Rollback());

    [ThreadStatic]
    private static Apartment? t_apartment;

    private readonly Apartment _apartment;
    private WorkspacesObject? _workspaces;

    private PropertiesObject? _properties;

    /// <summary>The error source is "DAO.DbEngine", in ACE's spelling (r-dao-1b/eng-properties-enumerated: DefaultUser 3251).</summary>
    private DBEngineObject(EngineState state, Apartment apartment) : base(Decl, Vtable, state, "DAO.DbEngine")
    {
        _apartment = apartment;
        Engine.IncrementLiveEngines();
    }

    protected override OperationTable Table => Operations;

    /// <summary>Opt-in host extension context (null keeps standalone ACE 3085 behavior; W-06/host-extension I-HOST-1).</summary>
    public ExpressionHostContext? HostContext
    {
        get => Engine.HostContext;
        set => Engine.HostContext = value;
    }

    public void AttachHostExtension(ComHostExtensionSession session, bool setAsHostContext = true) =>
        Engine.AttachHostExtension(session, setAsHostContext);

    /// <summary>An argument-count or conversion failure of DBEngine's transaction members is not recorded (the Workspace's is); CreateDatabase and CreateWorkspace report 3001 from DAO.DbEngine with IErrorInfo (r-wire/opt-createdatabase, r-dao-1-err-1/err-bind-arity-member call 8).</summary>
    protected override Failure? ArgumentCountFailure(MemberDecl member) => member.Name switch
    {
        "BeginTrans" or "CommitTrans" or "Rollback" => Failure.NotModelled("NotModelled.EngineTransactionArguments", $"DBEngine.{member.Name} with a wrong argument count (recorded on Workspace only)"),
        "CreateDatabase" or "CreateWorkspace" => InvalidArgumentCount(),
        _ => null,
    };

    /// <summary>
    /// By-reference scalar arguments (typed VT_BYREF|T and VT_BYREF|VT_VARIANT) behave as by-value for
    /// DBEngine.CommitTrans Option (p0, ACCDB only: r-q35-byref-args/dao-ws-committrans calls 74, 78) and
    /// DBEngine.CreateDatabase Name/Locale (p0/p1, ACCDB with omitted/Missing/Empty/VT_I4 128 Option only:
    /// r-q35-byref-args/dao-eng-createdatabase calls 7, 11, 15, 19, 23, 27, 31, 35). CreateDatabase Option (p2) ByRef
    /// and every non-ACCDB Option (Jet 4 MDB option 64, non-VT_I4 64, 192, 66, 256, 32, etc.) keep ByRef refused by name.
    /// </summary>
    protected override bool AdmitsByRefScalarArgument(MemberDecl member, int parameter, ReadOnlySpan<nint> args) => (member.Name, parameter) switch
    {
        ("CommitTrans", 0) => !(Engine.Touched && Engine.DefaultWorkspace.HasOpenMdbDatabase),
        ("CreateDatabase", 0 or 1) => WorkspaceObject.IsRecordedAccdbByRefOption(args),
        _ => false,
    };

    protected override Failure? ScalarArgumentRefusal(MemberDecl member, int parameter, VarType sourceType) => (member.Name, parameter) switch
    {
        ("CreateDatabase", 0) when sourceType != VarType.Bstr =>
            Failure.NotModelled("NotModelled.CreateDatabaseArgumentType", $"DBEngine.CreateDatabase Name with {sourceType} argument (only BSTR is recorded)"),
        ("CreateDatabase", 1) when sourceType is not (VarType.Bstr or VarType.Empty or VarType.Null) =>
            Failure.NotModelled("NotModelled.CreateDatabaseArgumentType", $"DBEngine.CreateDatabase Locale with {sourceType} argument (only BSTR, Empty and Null are recorded)"),
        ("CommitTrans", 0) when sourceType != VarType.I4 =>
            Failure.NotModelled("NotModelled.EngineTransactionArguments", $"DBEngine.CommitTrans Option with {sourceType} argument (recorded on Workspace only)"),
        _ => null,
    };

    protected override Failure? ArgumentConversionFailure(MemberDecl member, ArgumentConversion conversion) => member.Name switch
    {
        "CommitTrans" => Failure.NotModelled("NotModelled.EngineTransactionArguments", "DBEngine.CommitTrans with an Options value that does not convert (recorded on Workspace only)"),
        "SetOption" when conversion is { Parameter: 0, Reason: ArgumentConversionReason.TypeMismatch } =>
            Failure.Dao(3421, Source, DaoErrors.ConversionError) with { PublishesErrorInfo = true },
        "CreateDatabase" when conversion is { Parameter: 1, Reason: ArgumentConversionReason.Missing } => InvalidArgumentCount(),
        "CreateDatabase" when conversion is { Parameter: 1, Reason: ArgumentConversionReason.TypeMismatch } =>
            Failure.Dao(3421, Source, DaoErrors.ConversionError) with { PublishesErrorInfo = true },
        "CreateDatabase" => Failure.NotModelled(
            "NotModelled.CreateDatabaseArgumentConversion",
            $"DBEngine.CreateDatabase parameter {conversion.Parameter} ({conversion.SourceType}) failed coercion with 0x{conversion.HResult:X8} (only Locale Missing/Null is recorded)"),
        "CreateWorkspace" when conversion is { Parameter: 1 or 2, Reason: ArgumentConversionReason.Missing } => InvalidArgumentCount(),
        "CreateWorkspace" when conversion is { Parameter: 1 or 2, Reason: ArgumentConversionReason.TypeMismatch } =>
            Failure.Dao(3421, Source, DaoErrors.ConversionError) with { PublishesErrorInfo = true },
        _ => null,
    };

    private WorkspacesObject WorkspacesCollection => _workspaces ??= new WorkspacesObject(Engine);

    private static readonly Operation WorkspacesItem = static (self, args) => args.Length == 1
        ? ((DBEngineObject)self).WorkspacesCollection.Item(args)
        : CallResult.Fail(Failure.NotImplemented($"DBEngine.Workspaces with {args.Length} index arguments (only one is recorded)"));

    /// <summary>
    /// <c>DBEngine.Workspaces(Index)</c>: a get of Workspaces with an index is the collection's Item (r-lock-1-2/*-inproc-*,
    /// r-q46-dao-ddl-multi/mh-*, r-q47-bigint-expr-edges/mh-*: <c>eng.Workspaces(VT_I4 0)</c> returns the default
    /// Workspace). Only Workspaces is recorded with extra arguments; every other member keeps DISP_E_BADPARAMCOUNT.
    /// </summary>
    protected override Operation? ExtraArgumentGet(MemberDecl member) => member.Name == "Workspaces" ? WorkspacesItem : null;

    private ErrorsObject ErrorsCollection => Engine.ErrorsCollection;

    /// <summary>
    /// The 7 built-ins (r-dao-1b/eng-properties-enumerated). Reading them touches the default session: SystemDB read
    /// through Properties first gives "system.mdb" (DAO-BOOT, r-q-cursor-dao/boot-systemdb-properties-first).
    /// </summary>
    private CallResult PropertiesCollection()
    {
        _ = Engine.DefaultWorkspace;
        return Object(_properties ??= new PropertiesObject(this, BuiltInProperties.Engine));
    }

    /// <summary>
    /// CreateWorkspace(Name, UserName, Password, UseType): the default Admin with a blank password and the Jet type (2)
    /// only (R-DAO-1 DAO-SEC; README charter: named logons, wrong passwords and workgroup files are named refusals, where
    /// ACE without a workgroup file answers 3028). The new Workspace is not appended (DAO-BOOT: Count unchanged).
    /// </summary>
    private CallResult CreateWorkspace(ReadOnlySpan<nint> args)
    {
        string? name = Args.Text(args[0]);
        string? user = Args.Text(args[1]);
        string? password = Args.Text(args[2]);
        int? type;
        if (args.Length <= 3 || args[3] == 0)
        {
            type = 2;
        }
        else
        {
            VarType useTypeVt = Args.TypeOf(args[3]);
            if (useTypeVt == VarType.Empty)
            {
                // r-wire/opt-createworkspace call 13: VT_EMPTY UseType fails DAO 3001 ("Invalid argument.") from DAO.DbEngine without IErrorInfo.
                return Fail(3001, DaoErrors.InvalidArgument);
            }
            type = useTypeVt == VarType.Null
                // r-wire/opt-createworkspace calls 18-21: VT_NULL UseType defaults to dbUseJet (2).
                ? 2
                : Args.Int32(args[3], omitted: 2);
        }
        if (name is null || user is null || password is null || type is null)
        {
            return CallResult.Fail(Failure.NotImplemented("CreateWorkspace with a null or non-text argument"));
        }
        if (type == 1)
        {
            // r-wire/opt-createworkspace call 63: dbUseODBC (1) fails DAO 3847 (0x800A0F07) from DAO.DbEngine
            // with HelpFile absent and HelpContext -1 (4294967295), without IErrorInfo.
            return CallResult.Fail(Failure.Dao(3847, Source, DaoErrors.OdbcDirectNotSupported) with { HelpFile = null, HelpContext = -1 });
        }
        if (type != 2)
        {
            return CallResult.Fail(Failure.NotImplemented($"CreateWorkspace of type {type}"));
        }
        if (user.Length == 0 && password.Length == 0)
        {
            // r-wire/opt-createworkspace call 43: blank UserName (VT_EMPTY coerced to "") fails DAO 3029 from DAO.Workspace without IErrorInfo.
            return CallResult.Fail(Failure.Dao(3029, "DAO.Workspace", DaoErrors.InvalidAccountOrPassword));
        }
        if (!string.Equals(user, "admin", StringComparison.OrdinalIgnoreCase) || password.Length != 0)
        {
            // r-dao-1-err-1/sec-logon-defaults calls 14, 24: without a workgroup file, named user or wrong password fails 3028 from DAO.Workspace.
            return CallResult.Fail(Failure.Dao(3028, "DAO.Workspace", DaoErrors.WorkgroupMissingOrExclusive));
        }
        var workspace = new WorkspaceObject(Engine, name, user, isDefault: false);
        CallResult result = Object(workspace);
        workspace.Release();
        return result;
    }

    private CallResult PutDefaultType(nint value) =>
        Args.Int32(value, omitted: null) is 2
            ? CallResult.Nothing // r-dao-1-err-1/sec-logon-defaults call 7: DefaultType = 2 (dbUseJet)
            : CallResult.Fail(Failure.NotModelled("NotModelled.DefaultType", "DBEngine.DefaultType put with a value other than 2 (dbUseJet) is not recorded"));

    private CallResult PutDefaultUser(nint value)
    {
        if (Args.Text(value) is not { } user)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.DefaultUser", "DBEngine.DefaultUser put with a non-string value is not recorded"));
        }
        if (!string.Equals(user, "admin", StringComparison.OrdinalIgnoreCase))
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.DefaultUser", "DBEngine.DefaultUser put with a user other than Admin is not recorded"));
        }
        if (Engine.Touched)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.DefaultUserAfterBoot", "DBEngine.DefaultUser put after the default Workspace has been created is not recorded"));
        }
        // r-dao-1-err-1/sec-logon-defaults call 8: sets DefaultWorkspace.UserName when called before first touch.
        Engine.SetDefaultUser(user);
        return CallResult.Nothing;
    }

    private CallResult PutDefaultPassword(nint value) =>
        Args.Text(value) is ""
            ? CallResult.Nothing // r-dao-1-err-1/sec-logon-defaults call 9: DefaultPassword = ""
            : CallResult.Fail(Failure.NotModelled("NotModelled.DefaultPassword", "DBEngine.DefaultPassword put with a non-empty or non-string value is not recorded"));

    /// <summary>SetOptionEnum constants (SET-OPTION; evidence/r-q51-codecs-props-compact/setoption-matrix-accdb, setoption-matrix-mdb,
    /// evidence/r-q106-ready-gate/dao-setoption-maxbuffersize-and-engine-options-accdb-mdb).</summary>
    private const int PageTimeoutOption = 6;
    private const int MaxBufferSizeOption = 8;
    private const int LockRetryOption = 57;
    private const int UserCommitSyncOption = 58;
    private const int ImplicitCommitSyncOption = 59;
    private const int MaxLocksPerFileOption = 62;
    private const int LockDelayOption = 63;
    private const int RecycleLvsOption = 65;
    private const int FlushTransactionTimeoutOption = 66;

    private const string NetworkInterruptedError =
        "Your network access was interrupted. To continue, close the database, and then open it again.";
    private const string ComplexDowngradeError =
        "Operation cannot be completed on this database because it uses attachments or multi-valued lookup fields.";
    private const string CollatingNotSupportedForFormatError =
        "Selected collating sequence not supported with the specified file format.";
    private const string InvalidPasswordError = "Not a valid password.";

    /// <summary>
    /// RepairDatabase(Name): unconditionally refused with DAO 3251 "Operation is not supported for this type of object."
    /// from DAO.DbEngine with no IErrorInfo and 0 bytes changed (RB-REPAIR; evidence/r-cplx-rebuild/repair-clean-control,
    /// evidence/r-q-ado-misc/rebuild-repair-variants).
    /// </summary>
    private CallResult RepairDatabase(nint nameArg)
    {
        _ = nameArg;
        return Fail(3251, DaoErrors.NotSupportedForType);
    }

    /// <summary>
    /// Idle([Action]) (R-DAO-1, R-LOCK-2; evidence/r-q54-excl-ddl-ix-cmd/dao-dbengine-idle-accdb,
    /// dao-dbengine-idle-mdb): accepts omitted or any integer Action (0, 1 dbFreeLocks, 2, 8 dbRefreshCache, 9, -1, 999
    /// -> VT_EMPTY), rejects non-coercible BSTR ("bad") and Null with DAO 3421 from DAO.DbEngine without IErrorInfo,
    /// and ends active lazy-write bursts on open sessions so pending deferred DML writes are flushed (0xE02 +1) without
    /// committing explicit transactions or flushing deferred QueryDef catalog commits.
    /// </summary>
    private CallResult Idle(ReadOnlySpan<nint> args)
    {
        int? idleAction = null;
        if (args.Length > 0 && args[0] != 0)
        {
            NativeVariant* cell = Args.Cell(args[0]);
            if (!TypedCall.IsMissing(cell))
            {
                VarType vt = (VarType)cell->Vt;
                switch (vt)
                {
                    case VarType.I4:
                        idleAction = Args.Int32(args[0], omitted: 0);
                        break;
                    case VarType.Null:
                        return Fail(3421, DaoErrors.ConversionError);
                    case VarType.Bstr:
                        if (!OwnedVariant.TryChangeScalar(cell, VarType.I4, SessionLocale.Lcid, out _, out _))
                        {
                            return Fail(3421, DaoErrors.ConversionError);
                        }
                        return CallResult.Fail(Failure.NotModelled(
                            "NotModelled.IdleArgumentType",
                            "DBEngine.Idle with a numeric-text BSTR argument (only omitted, I4, non-numeric BSTR and Null are recorded)"));
                    default:
                        return CallResult.Fail(Failure.NotModelled(
                            "NotModelled.IdleArgumentType",
                            $"DBEngine.Idle with {vt} argument (only omitted, I4, non-numeric BSTR and Null are recorded)"));
                }
            }
        }
        bool refreshCache = idleAction == 8; // dbRefreshCache (r-q50-jk44-ddl-vis/vis-ado-txn-dao-read-accdb, vis-cross-cursors-dml-accdb, vis-cross-ddl-accdb)
        for (int si = 0; si < Engine.Sessions.Count; si++)
        {
            DatabaseObject session = Engine.Sessions[si];
            if (!session.Closed)
            {
                session.Workspace.Transactions.EndLazyBurst(session.Cache);
                if (refreshCache)
                {
                    session.RefreshFromDisk();
                }
            }
        }
        Engine.IdleCalledForDeferredQueryDef = true;
        return CallResult.Nothing;
    }

    /// <summary>
    /// CompactDatabase(SrcName, DstName, DstLocale, Options, SrcLocale): clean offline rebuild across ACCDB 2007 and
    /// Jet 4 MDB (same-format, cross-format, and recorded DstLocale 0x0409/0x040A/0x041D/0x0407) with exact refusal
    /// matrix (RB-CLEAN, RB-OPTIONS, RB-PUBLISH, RB-NEGATIVE; evidence/r-q51-codecs-props-compact/compact-*,
    /// evidence/r-cplx-rebuild/*, evidence/r-def-cat-txn/rb-compact-*, evidence/r-fix-cat-txn/*).
    /// </summary>
    private CallResult CompactDatabase(ReadOnlySpan<nint> args)
    {
        string? srcName = args.Length > 0 ? ReadBstrOrEmpty(args[0]) : null;
        string? dstName = args.Length > 1 ? ReadBstrOrEmpty(args[1]) : null;
        if (srcName is null || dstName is null)
        {
            return CallResult.Fail(Failure.NotImplemented("CompactDatabase with a non-text SrcName or DstName argument"));
        }

        // 1. Existing destination file or source==destination alias -> 3204 "Database already exists."
        // Checked before \\?\ SrcName check and BEFORE opening/streaming (A-04 §6.6 N13/N19) so
        // CompactDatabase(src, "\\?\...\existing") returns 3204
        // (evidence/r-cplx-rebuild/publish-existing-and-aliases step 103; r-q51-codecs-props-compact/compact-errors-accdb, compact-errors-mdb).
        if (dstName.Length > 0 && File.Exists(dstName))
        {
            return Fail(3204, DaoErrors.DatabaseAlreadyExists);
        }

        // 2. \\?\ extended-length prefix on SrcName -> 3043 (evidence/r-cplx-rebuild/publish-existing-and-aliases).
        if (srcName.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            return Fail(3043, NetworkInterruptedError);
        }

        string fullSrc;
        try
        {
            fullSrc = Path.GetFullPath(srcName);
        }
        catch (ArgumentException)
        {
            return Fail(3044, DaoErrors.NotAValidPath(srcName));
        }

        string fullDst;
        try
        {
            fullDst = Path.GetFullPath(dstName);
        }
        catch (ArgumentException)
        {
            return Fail(3044, DaoErrors.NotAValidPath(dstName));
        }

        // Check resolved alias against existing destination (handles ./ and case/slash variants) BEFORE opening/streaming.
        if (File.Exists(fullDst))
        {
            return Fail(3204, DaoErrors.DatabaseAlreadyExists);
        }

        // 3. Missing source -> 3024 "Could not find file '<srcName>'."
        if (!File.Exists(fullSrc))
        {
            return Fail(3024, DaoErrors.FileNotFound(srcName));
        }

        // 4. Parse DstLocale (optional arg 2).
        if (ParseCompactDstLocale(args.Length > 2 ? args[2] : 0, out TextSortOrder? dstSortOrder, out ushort? dstCodePage, out bool dstInvalidLocaleSentinel, out string? dstPassword, out bool clearPassword, out bool? dstLargeFileMode) is { } dstLocaleFail)
        {
            return dstLocaleFail;
        }

        // 5. Parse Options (optional arg 3).
        if (ParseCompactOptions(args.Length > 3 ? args[3] : 0, out int optionFlags) is { } optFail)
        {
            return optFail;
        }

        // 6. Parse SrcLocale (optional arg 4).
        if (ParseCompactSrcLocale(args.Length > 4 ? args[4] : 0, out string? srcPassword) is { } srcLocaleFail)
        {
            return srcLocaleFail;
        }

        // 7. In-process hold check via FileSessionPool
        // (evidence/r-cplx-rebuild/publish-held-inproc; evidence/r-q51-codecs-props-compact/compact-errors-accdb, compact-errors-mdb; A-04 §6.6 N13):
        // ACCDB (any ACE format via Profile.IsAce) held shared -> 3704 AlreadyOpenedByUser;
        // ACCDB held exclusive or Jet 4 MDB held in any mode -> 3045 FileAlreadyInUse.
        if (FileSessionPool.Find(fullSrc, Engine.Binding.Identity) is { } pooled)
        {
            if (pooled.Session.Profile.IsAce && !pooled.First.Exclusive)
            {
                return Fail(3704, DaoErrors.AlreadyOpenedByUser(pooled.First.UserName, Environment.MachineName));
            }
            return Fail(3045, DaoErrors.FileAlreadyInUse(srcName));
        }

        // 8. Cross-process hold check + exclusive OS admission held throughout compaction
        // (evidence/r-cplx-rebuild/publish-held-xproc; A-04 §6.6 N13/N19):
        // Sharing violation on an ACE database (sniffed from Page 0 rather than file extension) with an active
        // .laccdb slot -> 3704 (user, machine from lock file); sharing violation on MDB, exclusive ACCDB, or
        // OS-locked handle -> 3045.
        OpenResult srcOpen = WindowsFile.Open(fullSrc, Admission.Exclusive);
        if (!srcOpen.Succeeded || srcOpen.File is null)
        {
            if (srcOpen.NativeError == 2 /* ERROR_FILE_NOT_FOUND */)
            {
                return Fail(3024, DaoErrors.FileNotFound(srcName));
            }
            if (srcOpen.PathNotFound)
            {
                return Fail(3044, DaoErrors.NotAValidPath(srcName));
            }
            if (srcOpen.SharingViolation
                && TrySniffIsAcePage0(fullSrc)
                && LockFile.TryReadActiveSharedHolder(fullSrc, out string? lockUser, out string? lockMachine))
            {
                return Fail(3704, DaoErrors.AlreadyOpenedByUser(lockUser!, lockMachine!));
            }
            return Fail(3045, DaoErrors.FileAlreadyInUse(srcName));
        }

        using WindowsFile srcFile = srcOpen.File;
        ulong srcLength = srcFile.GetExtent();
        int pageSize = FormatDescriptor.Jet4Family.PageSize;

        // 9. Inspect source Page 0 format to validate format-dependent options before compacting.
        if (srcLength < (ulong)pageSize || (srcLength % (ulong)pageSize) != 0)
        {
            return Fail(3343, $"Unrecognized database format '{srcName}'.");
        }
        byte[] srcPage0 = new byte[pageSize];
        TransferReceipt page0Receipt = srcFile.ReadAt(0, srcPage0);
        if (page0Receipt.Status != TransferStatus.Complete
            || page0Receipt.ProvenPrefixBytes < (ulong)pageSize
            || ProfileSelector.Select(srcPage0, out FileProfile? srcProfile) != ProfileRefusal.None
            || srcProfile is null)
        {
            return Fail(3343, $"Unrecognized database format '{srcName}'.");
        }

        bool srcIsAccdb = srcProfile.IsAce;
        bool srcIsMdb = srcProfile.Format == FileFormat.Jet4;
        if (!srcIsAccdb && !srcIsMdb)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.CompactSourceFormat", $"CompactDatabase source format {srcProfile.Format} is not recorded"));
        }

        // Route through bounded-memory streaming DatabaseCompactor.CompactFile (A-04 §6.4/§6.6 N13/N19) whenever:
        // (a) explicit Large-File Mode transition (;CalcDbLargeFile=1|0),
        // (b) source exceeds StandardMaxExtentBytes (> 524,287 pages) or Page 0 has bit 0x80 (LargeActive), OR
        // (c) source is Ace2016/Ace2019.
        // Keep the existing small Standard Ace2007/Ace2010/Jet 4 in-memory Compact path 100% intact when none
        // of (a)-(c) apply (zero regressions on r-cplx-rebuild, r-q80, r-large-1 standard compares).
        bool useStreaming = dstLargeFileMode.HasValue
            || srcLength > LargeFileMode.StandardMaxExtentBytes
            || srcProfile.IsLargeFileSealed
            || srcProfile.Format is FileFormat.Ace2016 or FileFormat.Ace2019;

        // Option bit rules (RB-OPTIONS; evidence/r-cplx-rebuild/options-version, negative-open-and-compact;
        // evidence/r-large-1/lfm-opts-accdb 62acdb5b77.a1; evidence/r-large-1-supplement/lfm-opts-create-matrix-accdb 2c8268e005.a1;
        // A-04 §6.6 N13/N19):
        // - High Large-File-Mode bit masks 0x20000000 / 0x40000000 / 0x60000000 -> 3001 InvalidArgument.
        // - ACCDB + dbEncrypt(2) or dbDecrypt(4) -> 3001 InvalidArgument.
        // - MDB + dbVersion140(256) -> 3914 CollatingNotSupportedForFormat.
        // - ACCDB + dbVersion140(256): admitted on the streaming CompactFile path (-> Ace2010); kept
        //   NotModelled.CompactAce2010 on the legacy small Standard path to preserve existing boundary coverage.
        // - Undefined option bit 1024 -> ignored, keeps source format (negative-open-and-compact step 84).
        if ((optionFlags & (0x2000_0000 | 0x4000_0000)) != 0)
        {
            return Fail(3001, DaoErrors.InvalidArgument);
        }
        if (srcIsAccdb && (optionFlags & 6) != 0)
        {
            return Fail(3001, DaoErrors.InvalidArgument);
        }
        bool encryptJet4 = false;
        bool decryptJet4 = false;
        if (srcIsMdb && (optionFlags & 6) != 0)
        {
            encryptJet4 = (optionFlags & 2) != 0;
            decryptJet4 = (optionFlags & 4) != 0;
            if (encryptJet4 && decryptJet4)
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.CompactEncryptDecrypt", $"CompactDatabase Jet 4 MDB with combined encrypt+decrypt option {optionFlags} is not recorded"));
            }
        }
        if ((optionFlags & 256) != 0)
        {
            if (srcIsMdb)
            {
                return Fail(3914, CollatingNotSupportedForFormatError);
            }
            if (!useStreaming)
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.CompactAce2010", "CompactDatabase option 256 (ACE 2010) is not implemented"));
            }
        }

        // Strip ignored undefined bit 1024 (observed in negative-open-and-compact step 84) and Jet 4 encrypt/decrypt bits (2, 4).
        int versionBits = optionFlags & ~(srcIsMdb ? (1024 | 6) : 1024);
        FileFormat targetFormat;
        switch (versionBits)
        {
            case 0:
                targetFormat = srcProfile.Format;
                break;
            case 64:
                targetFormat = FileFormat.Jet4;
                break;
            case 128:
                targetFormat = FileFormat.Ace2007;
                break;
            case 256 when useStreaming && srcIsAccdb:
                targetFormat = FileFormat.Ace2010;
                break;
            default:
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.CompactOption",
                    $"CompactDatabase option {optionFlags}: only 0/omitted, 64 (Jet 4 MDB), 66/68 (Jet 4 encrypt/decrypt), 128 (ACCDB 2007), 256 (ACCDB 2010 on Large-File/streaming path), and ignored 1024 are implemented"));
        }
        if ((encryptJet4 || decryptJet4) && targetFormat != FileFormat.Jet4)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.CompactEncryptDecrypt", $"CompactDatabase Jet 4 MDB to {targetFormat} with encrypt/decrypt option {optionFlags} is not recorded"));
        }
        if (targetFormat == FileFormat.Jet4 && dstLargeFileMode == true)
        {
            // A-04 §§1.2, 3.2: Large-File Mode is ACCDB-only; Jet 4 MDB opt-in fails DAO 3001.
            return Fail(3001, DaoErrors.InvalidArgument);
        }

        // Ace2010 sources on the legacy in-memory path are admitted for:
        // - 3818 complex/calculated downgrade check to Jet 4 MDB (option 64; r-cplx-rebuild/compact-complex-fixtures),
        // - Agile-flagged encrypted ACCDBs (header byte 0x15 == 0x01; a68320f3ea.a1 calls 95, 100 with Options=128),
        // - plaintext Ace2010 (03 00) -> Ace2007 (option 128; b99afe390d.a1 call 59, post-drop 0 calc/complex cols),
        // - plaintext Ace2010 (03 00) -> same-format Ace2010 (Options=0; evidence/r-q114-engine-edges/
        //   compact-multipage-tdef-and-calcmemo-accdb 3786ef449a.a1 call 50, Calculated Memo databases),
        // delegated to DatabaseCompactor.Compact so unrecorded Ace2010 feature shapes still fail NotModelled.CompactSourceFormat.
        bool srcIsAgileFlagged = srcProfile.Format == FileFormat.Ace2010 && srcPage0[FormatDescriptor.Jet4Family.Header.Version.Offset + 1] == 0x01;
        if (!useStreaming && srcProfile.Format == FileFormat.Ace2010 && targetFormat is not (FileFormat.Jet4 or FileFormat.Ace2007 or FileFormat.Ace2010) && !srcIsAgileFlagged)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.CompactSourceFormat", $"CompactDatabase source format {srcProfile.Format} is not recorded"));
        }

        if (dstInvalidLocaleSentinel)
        {
            // evidence/r-q101-ready-gate/sort-remaining-locales-and-collations-accdb-mdb (6c8cade405.a1 call 447):
            // CompactDatabase(..., ";LANGID=0xFFFF;CP=1252;COUNTRY=0", 128) on ACCDB fails DAO 3228 from DAO.DbEngine.
            return srcIsAccdb && targetFormat == FileFormat.Ace2007
                ? Fail(3228, DaoErrors.CollatingSequenceNotSupported)
                : CallResult.Fail(Failure.NotModelled(
                    "NotModelled.CompactLocale",
                    $"CompactDatabase DstLocale 0xFFFF on source={srcProfile.Format} target={targetFormat} is not recorded"));
        }

        TargetLargeFileMode targetLargeFileMode = dstLargeFileMode switch
        {
            true => TargetLargeFileMode.Enable,
            false => TargetLargeFileMode.Disable,
            null => TargetLargeFileMode.Preserve,
        };

        if (useStreaming)
        {
            string? streamDstDir = Path.GetDirectoryName(fullDst);
            if (string.IsNullOrEmpty(streamDstDir) || !Directory.Exists(streamDstDir))
            {
                return Fail(3044, DaoErrors.NotAValidPath(dstName));
            }

            var streamRequest = new CompactRequest(
                TargetFormat: targetFormat,
                TargetSortOrder: dstSortOrder,
                TargetCodePage: dstCodePage,
                CreationDateBits: 0,
                WorkingDirectory: Environment.CurrentDirectory,
                SourcePassword: srcPassword,
                TargetPassword: dstPassword,
                ClearPassword: clearPassword,
                EncryptJet4: encryptJet4,
                DecryptJet4: decryptJet4,
                TargetLargeFileMode: targetLargeFileMode,
                AvailableDestinationBytes: TryGetAvailableDestinationBytes(streamDstDir));

            string dstFileName = Path.GetFileName(fullDst);
            string tmpPath = Path.Combine(streamDstDir, $"{dstFileName}.calcdb-compact-{Guid.NewGuid():N}.tmp");
            OpenResult tmpOpen = WindowsFile.CreateFresh(tmpPath, Admission.Exclusive);
            if (!tmpOpen.Succeeded || tmpOpen.File is null)
            {
                return CallResult.Fail(Failure.NotImplemented($"CompactDatabase failed to create temporary destination '{tmpPath}' (Win32 error {tmpOpen.NativeError})."));
            }

            int scratchSeq = 0;
            Func<IPositionedFile> scratchFactory = () =>
            {
                int seq = Interlocked.Increment(ref scratchSeq);
                string scratchPath = Path.Combine(streamDstDir, $"{dstFileName}.calcdb-sort-{Guid.NewGuid():N}-{seq}.tmp");
                OpenResult scratchOpen = WindowsFile.CreateTemporary(scratchPath, Admission.Exclusive, deleteOnClose: true);
                if (!scratchOpen.Succeeded || scratchOpen.File is null)
                {
                    throw new IOException($"CompactDatabase failed to create scratch file '{scratchPath}' (Win32 error {scratchOpen.NativeError}).");
                }
                return scratchOpen.File;
            };

            bool published = false;
            try
            {
                CompactFileResult streamed;
                using (WindowsFile dstTempFile = tmpOpen.File)
                {
                    streamed = DatabaseCompactor.CompactFile(srcFile, dstTempFile, streamRequest, scratchFactory);
                    if (streamed.Succeeded)
                    {
                        FileOperationResult flushRes = dstTempFile.Flush();
                        if (!flushRes.Succeeded)
                        {
                            return CallResult.Fail(Failure.NotImplemented($"CompactDatabase flush failed (Win32 error {flushRes.NativeError})."));
                        }
                    }
                }

                if (!streamed.Succeeded)
                {
                    return MapCompactFailure(streamed.FailureKind, streamed.NotModelledTag, streamed.Detail, srcName, dstName);
                }

                // Atomic no-clobber publish into fullDst while holding source exclusive admission (A-04 §6.6 N13/N19).
                try
                {
                    File.Move(tmpPath, fullDst, overwrite: false);
                    published = true;
                }
                catch (IOException) when (File.Exists(fullDst))
                {
                    return Fail(3204, DaoErrors.DatabaseAlreadyExists);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return CallResult.Fail(Failure.NotImplemented($"CompactDatabase streaming write failed: {ex.Message}"));
            }
            finally
            {
                if (!published)
                {
                    try { File.Delete(tmpPath); } catch { /* best-effort cleanup */ }
                }
            }

            LockFile.TryDeleteOrphaned(fullSrc);
            return CallResult.Nothing;
        }

        // 10. Legacy in-memory DatabaseCompactor path for small Standard Ace2007/Ace2010/Jet 4
        // (zero bytes written to disk until validated & complete).
        byte[] srcBytes = new byte[checked((int)srcLength)];
        srcPage0.CopyTo(srcBytes, 0);
        ulong readOffset = (ulong)pageSize;
        while (readOffset < srcLength)
        {
            int chunk = (int)Math.Min(16UL * 1024UL * 1024UL, srcLength - readOffset);
            TransferReceipt chunkReceipt = srcFile.ReadAt(readOffset, srcBytes.AsMemory(checked((int)readOffset), chunk));
            if (chunkReceipt.Status != TransferStatus.Complete || chunkReceipt.ProvenPrefixBytes < (ulong)chunk)
            {
                return CallResult.Fail(Failure.NotImplemented($"CompactDatabase failed to read source '{srcName}' at offset {readOffset} (status={chunkReceipt.Status}, err={chunkReceipt.NativeError})."));
            }
            readOffset += (ulong)chunk;
        }

        var compactRequest = new CompactRequest(
            TargetFormat: targetFormat,
            TargetSortOrder: dstSortOrder,
            TargetCodePage: dstCodePage,
            CreationDateBits: 0,
            WorkingDirectory: Environment.CurrentDirectory,
            SourcePassword: srcPassword,
            TargetPassword: dstPassword,
            ClearPassword: clearPassword,
            EncryptJet4: encryptJet4,
            DecryptJet4: decryptJet4,
            TargetLargeFileMode: targetLargeFileMode);

        CompactResult compacted = DatabaseCompactor.Compact(srcBytes, compactRequest);
        if (!compacted.Succeeded)
        {
            return MapCompactFailure(compacted.FailureKind, compacted.NotModelledTag, compacted.Detail, srcName, dstName);
        }

        // 11. Publish output file atomically (never overwrite existing, delete partial on write failure).
        string? dstDir = Path.GetDirectoryName(fullDst);
        if (string.IsNullOrEmpty(dstDir) || !Directory.Exists(dstDir))
        {
            return Fail(3044, DaoErrors.NotAValidPath(dstName));
        }
        bool created = false;
        try
        {
            using var outStream = new FileStream(fullDst, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            created = true;
            outStream.Write(compacted.Image!);
            outStream.Flush(flushToDisk: true);
        }
        catch (IOException) when (!created && File.Exists(fullDst))
        {
            return Fail(3204, DaoErrors.DatabaseAlreadyExists);
        }
        catch (Exception ex)
        {
            if (created)
            {
                try { File.Delete(fullDst); } catch { /* best-effort cleanup */ }
            }
            return CallResult.Fail(Failure.NotImplemented($"CompactDatabase write failed: {ex.Message}"));
        }

        // R-CRASH-1 CRASH-KILL: evidence/r-crash-1-kill/accdb-kill-addnew-pending-compact-first,
        // mdb-kill-addnew-pending-compact-first, accdb-kill-txn-uncommitted-compact-first,
        // mdb-kill-txn-uncommitted-compact-first (b:34): remove any orphaned .laccdb/.ldb lock file
        // left behind by a crashed writer once compaction succeeds (never deleting a lock file held live).
        LockFile.TryDeleteOrphaned(fullSrc);

        return CallResult.Nothing;
    }

    private CallResult? ParseCompactDstLocale(
        nint arg,
        out TextSortOrder? sortOrder,
        out ushort? dstCodePage,
        out bool dstInvalidLocaleSentinel,
        out string? dstPassword,
        out bool clearPassword,
        out bool? largeFileMode)
    {
        sortOrder = null;
        dstCodePage = null;
        dstInvalidLocaleSentinel = false;
        dstPassword = null;
        clearPassword = false;
        largeFileMode = null;
        if (arg == 0)
        {
            return null;
        }
        var cell = Args.Cell(arg);
        if (TypedCall.IsMissing(cell))
        {
            return null;
        }
        VarType vt = (VarType)cell->Vt;
        if (vt == VarType.Empty)
        {
            return null;
        }
        string? locale = ReadBstrOrEmpty(arg);
        if (locale is null)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.CompactLocale", $"CompactDatabase DstLocale with non-text argument ({vt})"));
        }
        if (locale.Length == 0)
        {
            return null;
        }
        if (locale[0] != ';')
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.CompactLocale", $"CompactDatabase DstLocale '{locale}' without leading ';' is not recorded"));
        }

        int? langId = null;
        int? codePage = null;
        int? country = null;
        foreach (string token in locale.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int eq = token.IndexOf('=');
            if (eq <= 0)
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.CompactLocale", $"CompactDatabase DstLocale unrecognized token '{token}'"));
            }
            string key = token[..eq].Trim();
            string rawValue = token[(eq + 1)..];
            string value = rawValue.Trim();
            if (key.Equals("PWD", StringComparison.OrdinalIgnoreCase))
            {
                if (rawValue.Length == 0)
                {
                    clearPassword = true;
                    dstPassword = null;
                }
                else
                {
                    clearPassword = false;
                    dstPassword = rawValue;
                }
                continue;
            }
            if (key.Equals("CalcDbLargeFile", StringComparison.OrdinalIgnoreCase))
            {
                // A-04 §§3.1, 3.2; evidence/r-large-1/lfm-opts-accdb 62acdb5b77.a1;
                // evidence/r-large-1-supplement/lfm-opts-create-matrix-accdb 2c8268e005.a1:
                // standalone or combined ;CalcDbLargeFile=1|0 (last-wins on duplicates; invalid values fail DAO 3001).
                if (value == "1")
                {
                    largeFileMode = true;
                }
                else if (value == "0")
                {
                    largeFileMode = false;
                }
                else
                {
                    return Fail(3001, DaoErrors.InvalidArgument);
                }
                continue;
            }
            if (key.Equals("LANGID", StringComparison.OrdinalIgnoreCase))
            {
                if (!WorkspaceObject.TryParseLocaleNumber(value, out int parsed))
                {
                    return CallResult.Fail(Failure.NotModelled("NotModelled.CompactLocale", $"CompactDatabase DstLocale unparsed LANGID '{value}'"));
                }
                langId = parsed;
            }
            else if (key.Equals("CP", StringComparison.OrdinalIgnoreCase))
            {
                if (!WorkspaceObject.TryParseLocaleNumber(value, out int parsed))
                {
                    return CallResult.Fail(Failure.NotModelled("NotModelled.CompactLocale", $"CompactDatabase DstLocale unparsed CP '{value}'"));
                }
                codePage = parsed;
            }
            else if (key.Equals("COUNTRY", StringComparison.OrdinalIgnoreCase))
            {
                if (!WorkspaceObject.TryParseLocaleNumber(value, out int parsed))
                {
                    return CallResult.Fail(Failure.NotModelled("NotModelled.CompactLocale", $"CompactDatabase DstLocale unparsed COUNTRY '{value}'"));
                }
                country = parsed;
            }
            else
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.CompactLocale", $"CompactDatabase DstLocale parameter '{key}' is not recorded"));
            }
        }

        if (langId == 0)
        {
            return Fail(3228, DaoErrors.CollatingSequenceNotSupported);
        }
        if (langId == 0xFFFF)
        {
            if (codePage == NewDatabaseRequest.WesternCodePage && country == 0)
            {
                dstInvalidLocaleSentinel = true;
                return null;
            }
            return CallResult.Fail(Failure.NotModelled("NotModelled.CompactLocale", $"CompactDatabase DstLocale '{locale}' (LANGID 0xFFFF): only ';LANGID=0xFFFF;CP=1252;COUNTRY=0' on ACCDB is recorded"));
        }
        if (langId is null)
        {
            if (codePage is null && country is null && (dstPassword is not null || clearPassword || largeFileMode is not null))
            {
                return null;
            }
            return CallResult.Fail(Failure.NotModelled("NotModelled.CompactLocale", $"CompactDatabase DstLocale '{locale}' without LANGID is not recorded"));
        }
        if (country is not (null or 0))
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.CompactLocale", $"CompactDatabase DstLocale '{locale}' uses unrecorded COUNTRY"));
        }

        // evidence/r-q51-codecs-props-compact/compact-*, evidence/r-q61-ready-gate/compact-locales-and-sortorder-accdb-mdb (384812b39c.a1),
        // evidence/r-q63-ready-gate/sort-non-general-collation-keys-accdb (0185fad55b.a1 fr-040C),
        // evidence/r-q101-ready-gate/sort-remaining-locales-and-collations-accdb-mdb (6c8cade405.a1 calls 395-446):
        (TextSortOrder? matchedSort, ushort? matchedCp) = (langId, codePage, country) switch
        {
            (0x0409, null or 1252, null or 0) => (NewDatabaseRequest.GeneralLegacySort, (ushort?)NewDatabaseRequest.WesternCodePage),
            (0x040A, 1252, 0) => (NewDatabaseRequest.SpanishSort, (ushort?)NewDatabaseRequest.WesternCodePage),
            (0x041D, 1252, 0) => (NewDatabaseRequest.SwedishSort, (ushort?)NewDatabaseRequest.WesternCodePage),
            (0x0407, 1252, 0) or (0x0407, null, null) => (NewDatabaseRequest.GermanSort, (ushort?)NewDatabaseRequest.WesternCodePage),
            (0x040B, 1252, 0) => (NewDatabaseRequest.FinnishSort, (ushort?)NewDatabaseRequest.WesternCodePage),
            (0x040C, 1252, 0) => (NewDatabaseRequest.FrenchSort, (ushort?)NewDatabaseRequest.WesternCodePage),
            (0x0405, 1250 or 1252, 0) => (NewDatabaseRequest.CzechSort, (ushort?)codePage.Value),
            (0x0424, 1250, 0) => (NewDatabaseRequest.SlovenianSort, (ushort?)1250),
            (0x040D, 1255, 0) => (NewDatabaseRequest.HebrewSort, (ushort?)1255),
            (0x0411, 932 or 1252, 0) => (NewDatabaseRequest.JapaneseSort, (ushort?)codePage.Value),
            _ => ((TextSortOrder?)null, (ushort?)null),
        };
        if (matchedSort is null)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.CompactLocale", $"CompactDatabase DstLocale '{locale}' (LANGID 0x{langId:X4}) is not recorded"));
        }
        sortOrder = matchedSort;
        dstCodePage = matchedCp;
        return null;
    }

    private CallResult? ParseCompactOptions(nint arg, out int options)
    {
        options = 0;
        if (arg == 0)
        {
            return null;
        }
        var cell = Args.Cell(arg);
        if (TypedCall.IsMissing(cell) || (VarType)cell->Vt == VarType.Empty)
        {
            return null;
        }
        if (Args.Int32(arg, omitted: 0) is not int value)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.CompactOption", $"CompactDatabase Options with non-integer argument ({(VarType)cell->Vt})"));
        }
        options = value;
        return null;
    }

    private CallResult? ParseCompactSrcLocale(nint arg, out string? srcPassword)
    {
        srcPassword = null;
        if (arg == 0)
        {
            return null;
        }
        var cell = Args.Cell(arg);
        if (TypedCall.IsMissing(cell) || (VarType)cell->Vt == VarType.Empty)
        {
            return null;
        }
        string? srcLocale = ReadBstrOrEmpty(arg);
        if (srcLocale is null)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.CompactSrcLocale", $"CompactDatabase SrcLocale with non-text argument ({(VarType)cell->Vt})"));
        }
        if (srcLocale.Length == 0)
        {
            return null;
        }
        if (srcLocale[0] != ';')
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.CompactSrcLocale", $"CompactDatabase SrcLocale '{srcLocale}' without leading ';' is not recorded"));
        }
        foreach (string token in srcLocale.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int eq = token.IndexOf('=');
            if (eq <= 0)
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.CompactSrcLocale", $"CompactDatabase SrcLocale unrecognized token '{token}'"));
            }
            string key = token[..eq].Trim();
            if (key.Equals("PWD", StringComparison.OrdinalIgnoreCase))
            {
                srcPassword = token[(eq + 1)..];
            }
            else
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.CompactSrcLocale", $"CompactDatabase SrcLocale parameter '{key}' is not recorded"));
            }
        }
        return null;
    }

    private static string? ReadBstrOrEmpty(nint arg)
    {
        if (Args.Text(arg) is { } text)
        {
            return text;
        }
        return arg != 0 && Args.TypeOf(arg) == VarType.Bstr ? "" : null;
    }

    /// <summary>
    /// SetOption(Option, Value) (SET-OPTION; qualified.md L3024-3026;
    /// evidence/r-q51-codecs-props-compact/setoption-matrix-accdb, setoption-matrix-mdb, r-txn-1/local-option-retry,
    /// r-lock-3-4-txn/txn-local-xproc-conflict-settings,
    /// evidence/r-q106-ready-gate/dao-setoption-maxbuffersize-and-engine-options-accdb-mdb 340374bda5.a1 calls 3-64):
    /// - Integer options 6, 8, 57, 62, 63, 65, 66 accept numeric/Bool/Empty/numeric-BSTR values and reject Null or
    ///   non-numeric BSTR with 3421 (IErrorInfo absent). Options 57 (dbLockRetry) and 63 (dbLockDelay) update
    ///   <see cref="EngineState.LockWait"/>; 62 (dbMaxLocksPerFile) updates <see cref="EngineState.MaxLocksPerFile"/>;
    ///   8 (dbMaxBufferSize) updates <see cref="EngineState.MaxBufferSizeKb"/>; 66 (dbFlushTransactionTimeout) accepts
    ///   the same integer coercion domain.
    /// - Yes/No options 58 (dbUserCommitSync) and 59 (dbImplicitCommitSync) accept only BSTR "Yes"/"No"
    ///   (case-insensitive) and reject any other string, Null, integer, Bool, or Empty with 3001 (IErrorInfo absent).
    /// - Unknown integer option codes not in SetOptionEnum (e.g. 999, 0, -1, 3) fail 3001 (IErrorInfo absent).
    /// - Unrecorded valid SetOptionEnum codes (60, 61, 70, 80, 81, 82) return NotModelled.EngineOption.
    /// - Non-numeric Option (parameter 0) fails 3421 with IErrorInfo present in <see cref="ArgumentConversionFailure"/>.
    /// - Changes 0 bytes on any database file and never clears DBEngine.Errors on success.
    /// </summary>
    private CallResult SetOption(nint optionArg, nint valueArg)
    {
        int? option = Args.Int32(optionArg, omitted: null);
        if (option is null)
        {
            return Fail(3421, DaoErrors.ConversionError);
        }

        switch (option.Value)
        {
            case PageTimeoutOption:
            case MaxBufferSizeOption:
            case LockRetryOption:
            case MaxLocksPerFileOption:
            case LockDelayOption:
            case RecycleLvsOption:
            case FlushTransactionTimeoutOption:
                {
                    if (!TryCoerceSetOptionInt32(valueArg, out int value))
                    {
                        return Fail(3421, DaoErrors.ConversionError);
                    }
                    if (option.Value == PageTimeoutOption)
                    {
                        Engine.SetPageTimeoutMs(value);
                    }
                    else if (option.Value == LockRetryOption)
                    {
                        Engine.SetLockWait(Engine.LockWait with { Retries = Math.Max(0, value) });
                    }
                    else if (option.Value == LockDelayOption)
                    {
                        Engine.SetLockWait(Engine.LockWait with { Delay = TimeSpan.FromMilliseconds(Math.Max(0, value)) });
                    }
                    else if (option.Value == MaxLocksPerFileOption)
                    {
                        Engine.SetMaxLocksPerFile(value);
                    }
                    else if (option.Value == MaxBufferSizeOption)
                    {
                        Engine.SetMaxBufferSizeKb(value);
                    }
                    return CallResult.Nothing;
                }

            case UserCommitSyncOption:
            case ImplicitCommitSyncOption:
                {
                    if (valueArg == 0)
                    {
                        return Fail(3001, DaoErrors.InvalidArgument);
                    }
                    var cell = Args.Cell(valueArg);
                    if ((VarType)cell->Vt != VarType.Bstr)
                    {
                        return Fail(3001, DaoErrors.InvalidArgument);
                    }
                    string s = ReadBstrOrEmpty(valueArg) ?? "";
                    if (!s.Equals("Yes", StringComparison.OrdinalIgnoreCase) && !s.Equals("No", StringComparison.OrdinalIgnoreCase))
                    {
                        return Fail(3001, DaoErrors.InvalidArgument);
                    }
                    return CallResult.Nothing;
                }

            // Valid SetOptionEnum codes whose value domain is not yet recorded in evidence.
            case 60 or 61 or 70 or 80 or 81 or 82:
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.EngineOption",
                    $"DBEngine.SetOption {option.Value} is a valid SetOptionEnum code whose value rules are not recorded"));

            // Unknown option code not in SetOptionEnum (e.g. 999, 0, -1, 3) -> 3001 InvalidArgument (IErrorInfo absent).
            default:
                return Fail(3001, DaoErrors.InvalidArgument);
        }
    }

    private static bool TryCoerceSetOptionInt32(nint valueArg, out int value)
    {
        value = 0;
        if (valueArg == 0)
        {
            return true;
        }
        var cell = Args.Cell(valueArg);
        if (TypedCall.IsMissing(cell))
        {
            return false;
        }
        VarType vt = (VarType)cell->Vt;
        switch (vt)
        {
            case VarType.Empty:
                value = 0;
                return true;
            case VarType.Null:
                return false;
            case VarType.I4:
                value = (int)cell->Int64;
                return true;
            case VarType.I2:
                value = (short)cell->Int64;
                return true;
            case VarType.UI1:
                value = (byte)cell->Int64;
                return true;
            case VarType.Bool:
                value = (short)cell->Int64;
                return true;
            case VarType.R4:
                {
                    float f = BitConverter.Int32BitsToSingle((int)cell->Int64);
                    if (!float.IsFinite(f) || f < int.MinValue || f > int.MaxValue)
                    {
                        return false;
                    }
                    value = (int)Math.Round(f, MidpointRounding.ToEven);
                    return true;
                }
            case VarType.R8:
                {
                    double d = BitConverter.Int64BitsToDouble(cell->Int64);
                    if (!double.IsFinite(d) || d < int.MinValue || d > int.MaxValue)
                    {
                        return false;
                    }
                    value = (int)Math.Round(d, MidpointRounding.ToEven);
                    return true;
                }
            case VarType.Bstr:
                {
                    string? s = ReadBstrOrEmpty(valueArg);
                    return s is not null && int.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
                }
            default:
                return false;
        }
    }

    /// <summary>The engines and engine states of one apartment thread, by binding.</summary>
    private sealed class Apartment
    {
        public Dictionary<ulong, EngineState> States { get; } = [];

        public Dictionary<ulong, DBEngineObject> Live { get; } = [];
    }

    /// <summary>The refusal of an outer unknown, as ACE gives it (ACT-AGGREGATE): it depends on whether an engine exists.</summary>
    public static int AggregationRefusal(bool engineExists) => engineExists ? HResults.E_UNEXPECTED : HResults.CLASS_E_NOAGGREGATION;

    public static int Create(HostBinding binding, nint outer, in Guid iid, nint* result)
    {
        *result = 0;
        Apartment apartment = t_apartment ??= new Apartment();
        if (outer != 0)
        {
            return AggregationRefusal(apartment.States.ContainsKey(binding.Identity));
        }
        if (apartment.Live.TryGetValue(binding.Identity, out DBEngineObject? live))
        {
            return live.QueryInterface(iid, result);
        }
        if (!apartment.States.TryGetValue(binding.Identity, out EngineState? state))
        {
            state = new EngineState(binding);
            apartment.States[binding.Identity] = state;
        }
        var engine = new DBEngineObject(state, apartment);
        apartment.Live[binding.Identity] = engine;
        return engine.Publish(iid, result);
    }

    protected override void OnFinalRelease()
    {
        MarkFinalReleased();
        _apartment.Live.Remove(Engine.Binding.Identity);
        _workspaces?.Release();
        _properties?.DetachOwner();
        _properties?.Release();
        _properties = null;
        Engine.DecrementLiveEngines();
    }

    private CallResult MapCompactFailure(CompactFailureKind kind, string? notModelledTag, string? detail, string srcName, string dstName) =>
        kind switch
        {
            CompactFailureKind.UnrecognizedFormat or CompactFailureKind.Malformed =>
                Fail(3343, $"Unrecognized database format '{srcName}'."),
            CompactFailureKind.NotPlaintext =>
                Fail(3031, InvalidPasswordError),
            CompactFailureKind.ComplexToJet4 =>
                Fail(3818, ComplexDowngradeError),
            CompactFailureKind.SizeLimitExceeded =>
                Fail(3049, detail ?? $"Cannot open database '{dstName}'. It may not be a database that your application recognizes, or the file may be corrupt."),
            CompactFailureKind.InsufficientSpace =>
                Fail(3049, detail ?? $"Insufficient disk space on destination volume for '{dstName}'."),
            CompactFailureKind.InvalidArgument =>
                Fail(3001, DaoErrors.InvalidArgument),
            _ => CallResult.Fail(Failure.NotModelled(
                notModelledTag ?? "NotModelled.Compact",
                detail ?? "CompactDatabase failed on unmodelled feature")),
        };

    private static bool TrySniffIsAcePage0(string fullPath)
    {
        try
        {
            using var peek = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            int pageSize = FormatDescriptor.Jet4Family.PageSize;
            if (peek.Length < pageSize)
            {
                return false;
            }
            byte[] page0 = new byte[pageSize];
            peek.ReadExactly(page0);
            return ProfileSelector.Select(page0, out FileProfile? profile) == ProfileRefusal.None
                && profile is { IsAce: true };
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static long? TryGetAvailableDestinationBytes(string directoryPath)
    {
        try
        {
            string? root = Path.GetPathRoot(directoryPath);
            if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal))
            {
                return null;
            }
            return new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

/// <summary>
/// A Workspace (R-DAO-1 DAO-BOOT, DAO-SEC): the default one is "#Default Workspace#", user "admin"; one made by
/// CreateWorkspace has the given name and user. Type 2, IsolateODBCTrans VT_I2 0 (a Boolean property read as VT_I2,
/// r-dao-1b/ws-members-explicit), DefaultCursorDriver, LoginTimeout and Connections 3251, Users and Groups empty;
/// Databases is the live list of its open Databases (DAO-CREATE: a member at once, gone at its Close).
/// </summary>
internal sealed unsafe class WorkspaceObject : DaoObject
{
    private static readonly InterfaceDecl Decl = DaoTypes.Workspace;
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Name", (self, args) => Live(self, w => Text(w.Name)))
        .Get("UserName", (self, args) => Live(self, w => Text(w.UserName)))
        .Get("Type", (self, args) => Live(self, w => Int32(2)))
        .Get("IsolateODBCTrans", (self, args) => Live(self, w => Int16(w._isolateOdbcTrans)))
        .Put("IsolateODBCTrans", (self, args) => { nint value = args.Length > 0 ? args[^1] : 0; return Live(self, w => w.PutIsolateOdbcTrans(value)); })
        .Get("DefaultCursorDriver", (self, args) => Live(self, w => w.Fail(3251, DaoErrors.NotSupportedForType)))
        .Get("LoginTimeout", (self, args) => Live(self, w => w.Fail(3251, DaoErrors.NotSupportedForType)))
        .Get("Connections", (self, args) => Live(self, w => w.Fail(3251, DaoErrors.NotSupportedForType)))
        .Get("Databases", (self, args) => Live(self, w => Object(w._databasesCollection ??= new DatabasesObject(w))))
        .Get("Users", (self, args) => Live(self, w => Object(w._users ??= new EmptyCollection(DaoTypes.Users, "DAO.Users", w))))
        .Get("Groups", (self, args) => Live(self, w => Object(w._groups ??= new EmptyCollection(DaoTypes.Groups, "DAO.Groups", w))))
        .Get("Properties", (self, args) => Live(self, w => Object(w._properties ??= new PropertiesObject(w, BuiltInProperties.Workspace))))
        .Method("OpenDatabase", static (self, args) => (WorkspaceObject)self is { Invalid: true } closed ? closed.Fail(3420, DaoErrors.ObjectInvalid) : ((WorkspaceObject)self).OpenDatabase(args))
        .Method("CreateDatabase", static (self, args) => (WorkspaceObject)self is { Invalid: true } closed ? closed.Fail(3420, DaoErrors.ObjectInvalid) : ((WorkspaceObject)self).CreateDatabase(args))
        .Method("CreateUser", (self, args) =>
        {
            nint name = args.Length > 0 ? args[0] : 0;
            nint pid = args.Length > 1 ? args[1] : 0;
            nint password = args.Length > 2 ? args[2] : 0;
            return Live(self, w => w.CreateUser(name, pid, password));
        })
        .Method("BeginTrans", (self, args) => Live(self, w => w.BeginTrans()))
        .Method("CommitTrans", (self, args) => { nint options = args.Length > 0 ? args[0] : 0; return Live(self, w => w.CommitTrans(options)); })
        .Method("Rollback", (self, args) => Live(self, w => w.Rollback()))
        .Method("Close", (self, args) => Live(self, w => w.Close()));

    private sealed class ClosedTransactionSession(ComDatabaseSession session, PooledFileSession? heldPooled, bool isOwnWriter)
    {
        public ComDatabaseSession Session { get; } = session;
        public PooledFileSession? HeldPooled { get; set; } = heldPooled;
        public int DeferredHolders { get; set; } = heldPooled is not null ? 1 : 0;
        public int DeferredOwnWriters { get; set; } = heldPooled is not null && isOwnWriter ? 1 : 0;
    }

    private readonly List<DatabaseObject> _databases = [];
    private readonly List<ClosedTransactionSession> _closedTransactionSessions = [];
    private readonly bool _isDefault;
    private bool _closed;
    private DatabasesObject? _databasesCollection;
    private EmptyCollection? _users;
    private EmptyCollection? _groups;
    private PropertiesObject? _properties;
    private readonly Dictionary<ExplicitFrame, ulong> _frameBeginSeq = [];
    private int _txnEditLocksHeld;
    private Dictionary<ExplicitFrame, int>? _txnEditLocksByFrame;
    private Dictionary<ExplicitFrame, List<(ComDatabaseSession Session, ulong Page)>>? _txnExternalPageLocksByFrame;
    private Dictionary<ExplicitFrame, List<(ComDatabaseSession Session, ulong Page, int RowSlot)>>? _txnExternalRowLocksByFrame;
    private HashSet<(ComDatabaseSession Session, ulong Page)>? _txnLockedPages;
    private Dictionary<ExplicitFrame, List<(ComDatabaseSession Session, ulong Page)>>? _txnLockedPagesByFrame;
    private HashSet<(ComDatabaseSession Session, ulong TableDefPage)>? _txnDmlTableHolds;
    private Dictionary<ExplicitFrame, List<(ComDatabaseSession Session, ulong TableDefPage)>>? _txnDmlTableHoldsByFrame;
    private HashSet<(ComDatabaseSession Session, ulong TableDefPage)>? _txnDdlTableLocks;
    private Dictionary<ExplicitFrame, List<(ComDatabaseSession Session, ulong TableDefPage)>>? _txnDdlTableLocksByFrame;
    private Dictionary<ExplicitFrame, List<(ComDatabaseSession Session, ulong TableDefPage)>>? _txnExternalTableOpenLocksByFrame;
    private Dictionary<ExplicitFrame, List<(ComDatabaseSession Session, ulong TableDefPage)>>? _txnExternalTableExclusiveLocksByFrame;

    internal bool TryReserveTxnEditLocks(int count)
    {
        if (count <= 0)
        {
            return true;
        }
        if ((long)_txnEditLocksHeld + count > Engine.MaxLocksPerFile)
        {
            return false;
        }
        _txnEditLocksHeld += count;
        if (Transactions.Depth > 0)
        {
            ExplicitFrame frame = Transactions.Frames[^1];
            _txnEditLocksByFrame ??= [];
            _txnEditLocksByFrame[frame] = _txnEditLocksByFrame.GetValueOrDefault(frame) + count;
        }
        return true;
    }

    internal void ReleaseTxnEditLocks(int count)
    {
        if (count <= 0)
        {
            return;
        }
        _txnEditLocksHeld = Math.Max(0, _txnEditLocksHeld - count);
        if (Transactions.Depth > 0 && _txnEditLocksByFrame is not null)
        {
            ExplicitFrame frame = Transactions.Frames[^1];
            if (_txnEditLocksByFrame.TryGetValue(frame, out int frameCount))
            {
                int remaining = frameCount - count;
                if (remaining > 0)
                {
                    _txnEditLocksByFrame[frame] = remaining;
                }
                else
                {
                    _txnEditLocksByFrame.Remove(frame);
                }
            }
        }
    }

    internal int CountNewTxnPages(ComDatabaseSession session, IReadOnlyCollection<ulong> pages)
    {
        if (pages.Count == 0)
        {
            return 0;
        }
        if (_txnLockedPages is not { Count: > 0 })
        {
            return pages.Count;
        }
        int added = 0;
        foreach (ulong page in pages)
        {
            if (!_txnLockedPages.Contains((session, page)))
            {
                added++;
            }
        }
        return added;
    }

    internal bool TryReserveTxnPages(ComDatabaseSession session, IReadOnlyCollection<ulong> pages)
    {
        if (pages.Count == 0 || Transactions.Depth == 0)
        {
            return true;
        }
        int added = CountNewTxnPages(session, pages);
        if (!TryReserveTxnEditLocks(added))
        {
            return false;
        }
        if (added > 0)
        {
            ExplicitFrame frame = Transactions.Frames[^1];
            _txnLockedPages ??= [];
            _txnLockedPagesByFrame ??= [];
            if (!_txnLockedPagesByFrame.TryGetValue(frame, out List<(ComDatabaseSession Session, ulong Page)>? framePages))
            {
                _txnLockedPagesByFrame[frame] = framePages = [];
            }
            foreach (ulong page in pages)
            {
                if (_txnLockedPages.Add((session, page)))
                {
                    framePages.Add((session, page));
                }
            }
        }
        return true;
    }

    internal void TrackTxnExternalPageLock(ComDatabaseSession session, ulong page)
    {
        if (Transactions.Depth == 0)
        {
            session.ReleaseExternalPageLock(page);
            return;
        }
        ExplicitFrame frame = Transactions.Frames[^1];
        _txnExternalPageLocksByFrame ??= [];
        if (!_txnExternalPageLocksByFrame.TryGetValue(frame, out List<(ComDatabaseSession Session, ulong Page)>? list))
        {
            _txnExternalPageLocksByFrame[frame] = list = [];
        }
        list.Add((session, page));
    }

    internal void TrackTxnExternalRowLock(ComDatabaseSession session, ulong page, int rowSlot)
    {
        if (Transactions.Depth == 0)
        {
            session.ReleaseExternalRowLock(page, rowSlot);
            return;
        }
        ExplicitFrame frame = Transactions.Frames[^1];
        _txnExternalRowLocksByFrame ??= [];
        if (!_txnExternalRowLocksByFrame.TryGetValue(frame, out List<(ComDatabaseSession Session, ulong Page, int RowSlot)>? list))
        {
            _txnExternalRowLocksByFrame[frame] = list = [];
        }
        list.Add((session, page, rowSlot));
    }

    /// <summary>
    /// Whether this Workspace currently holds an uncommitted DML-first table hold on <paramref name="tableDefPage"/>
    /// (<c>evidence/r-lock-3-4-txn/write-ddl-vs-open-transaction</c> <c>bc9e5dc345.a1</c> calls 13, 18:
    /// same-transaction DDL after DML on a pre-existing table fails DAO <c>3211</c>).
    /// </summary>
    internal bool HasTxnDmlTableHold(ComDatabaseSession session, ulong tableDefPage) =>
        Transactions.Depth > 0
        && tableDefPage != 0
        && _txnDmlTableHolds is { Count: > 0 } holds
        && holds.Contains((session, tableDefPage));

    internal bool HasTxnDdlTableLock(ComDatabaseSession session, ulong tableDefPage) =>
        Transactions.Depth > 0
        && tableDefPage != 0
        && _txnDdlTableLocks is { Count: > 0 } locks
        && locks.Contains((session, tableDefPage));

    /// <summary>
    /// Record an uncommitted DML hold on <paramref name="tableDefPage"/> inside the active transaction, acquiring an
    /// external OS table-open lock so concurrent processes' DDL fails DAO <c>3262</c> while <c>SELECT</c> stays admitted
    /// (<c>evidence/r-lock-3-4-txn/write-ddl-vs-open-transaction</c> <c>bc9e5dc345.a1</c> calls 13, 18, b:6, b:11, b:16).
    /// Skipped when DDL already ran first on <paramref name="tableDefPage"/> in this transaction
    /// (<c>evidence/r-fix-cat-txn/write-ddl-vs-open-transaction-ddl-first</c> <c>b883d321ff.a1</c>).
    /// </summary>
    internal void TrackTxnDmlTableHold(ComDatabaseSession session, ulong tableDefPage)
    {
        if (Transactions.Depth == 0 || tableDefPage == 0 || HasTxnDdlTableLock(session, tableDefPage))
        {
            return;
        }
        _txnDmlTableHolds ??= [];
        if (!_txnDmlTableHolds.Add((session, tableDefPage)))
        {
            return;
        }
        ExplicitFrame frame = Transactions.Frames[^1];
        _txnDmlTableHoldsByFrame ??= [];
        if (!_txnDmlTableHoldsByFrame.TryGetValue(frame, out List<(ComDatabaseSession Session, ulong TableDefPage)>? holds))
        {
            _txnDmlTableHoldsByFrame[frame] = holds = [];
        }
        holds.Add((session, tableDefPage));

        if (session.HasExternalLockFile && session.AcquireExternalTableOpenLock(tableDefPage))
        {
            _txnExternalTableOpenLocksByFrame ??= [];
            if (!_txnExternalTableOpenLocksByFrame.TryGetValue(frame, out List<(ComDatabaseSession Session, ulong TableDefPage)>? ext))
            {
                _txnExternalTableOpenLocksByFrame[frame] = ext = [];
            }
            ext.Add((session, tableDefPage));
        }
    }

    /// <summary>
    /// Record a DDL-first exclusive table lock on <paramref name="tableDefPage"/> inside the active transaction
    /// (transferring any acquired external OS exclusive lock until transaction resolution).
    /// </summary>
    internal void TrackTxnDdlTableLock(ComDatabaseSession session, ulong tableDefPage, bool holdsExternalExclusiveLock)
    {
        if (tableDefPage == 0)
        {
            return;
        }
        if (Transactions.Depth == 0)
        {
            if (holdsExternalExclusiveLock)
            {
                session.ReleaseExternalTableExclusiveLock(tableDefPage);
            }
            return;
        }
        ExplicitFrame frame = Transactions.Frames[^1];
        _txnDdlTableLocks ??= [];
        if (_txnDdlTableLocks.Add((session, tableDefPage)))
        {
            _txnDdlTableLocksByFrame ??= [];
            if (!_txnDdlTableLocksByFrame.TryGetValue(frame, out List<(ComDatabaseSession Session, ulong TableDefPage)>? ddlList))
            {
                _txnDdlTableLocksByFrame[frame] = ddlList = [];
            }
            ddlList.Add((session, tableDefPage));
        }
        if (holdsExternalExclusiveLock)
        {
            _txnExternalTableExclusiveLocksByFrame ??= [];
            if (!_txnExternalTableExclusiveLocksByFrame.TryGetValue(frame, out List<(ComDatabaseSession Session, ulong TableDefPage)>? ext))
            {
                _txnExternalTableExclusiveLocksByFrame[frame] = ext = [];
            }
            ext.Add((session, tableDefPage));
        }
    }

    private void CommitInnerTxnLockFrame(ExplicitFrame inner)
    {
        ExplicitFrame? parent = Transactions.Depth > 0 ? Transactions.Frames[^1] : null;
        if (parent is null)
        {
            ResetTxnLockState();
            return;
        }
        if (_txnEditLocksByFrame is not null && _txnEditLocksByFrame.Remove(inner, out int innerCount) && innerCount > 0)
        {
            _txnEditLocksByFrame[parent] = _txnEditLocksByFrame.GetValueOrDefault(parent) + innerCount;
        }
        MergeInnerFrameEntries(_txnLockedPagesByFrame, inner, parent);
        MergeInnerFrameEntries(_txnExternalPageLocksByFrame, inner, parent);
        if (_txnExternalRowLocksByFrame is not null && _txnExternalRowLocksByFrame.Remove(inner, out List<(ComDatabaseSession Session, ulong Page, int RowSlot)>? innerRowLocks) && innerRowLocks.Count > 0)
        {
            if (!_txnExternalRowLocksByFrame.TryGetValue(parent, out List<(ComDatabaseSession Session, ulong Page, int RowSlot)>? parentRowLocks))
            {
                _txnExternalRowLocksByFrame[parent] = innerRowLocks;
            }
            else
            {
                parentRowLocks.AddRange(innerRowLocks);
            }
        }
        MergeInnerFrameEntries(_txnDmlTableHoldsByFrame, inner, parent);
        MergeInnerFrameEntries(_txnDdlTableLocksByFrame, inner, parent);
        MergeInnerFrameEntries(_txnExternalTableOpenLocksByFrame, inner, parent);
        MergeInnerFrameEntries(_txnExternalTableExclusiveLocksByFrame, inner, parent);
    }

    private static void MergeInnerFrameEntries(
        Dictionary<ExplicitFrame, List<(ComDatabaseSession Session, ulong Page)>>? map,
        ExplicitFrame inner,
        ExplicitFrame parent)
    {
        if (map is not null && map.Remove(inner, out List<(ComDatabaseSession Session, ulong Page)>? innerItems) && innerItems.Count > 0)
        {
            if (!map.TryGetValue(parent, out List<(ComDatabaseSession Session, ulong Page)>? parentItems))
            {
                map[parent] = innerItems;
            }
            else
            {
                parentItems.AddRange(innerItems);
            }
        }
    }

    private void RollbackInnerTxnLockFrame(ExplicitFrame inner)
    {
        if (_txnEditLocksByFrame is not null && _txnEditLocksByFrame.Remove(inner, out int innerCount) && innerCount > 0)
        {
            _txnEditLocksHeld = Math.Max(0, _txnEditLocksHeld - innerCount);
        }
        if (_txnLockedPagesByFrame is not null && _txnLockedPagesByFrame.Remove(inner, out List<(ComDatabaseSession Session, ulong Page)>? innerPages))
        {
            if (_txnLockedPages is not null)
            {
                foreach ((ComDatabaseSession Session, ulong Page) item in innerPages)
                {
                    _txnLockedPages.Remove(item);
                }
            }
        }
        if (_txnExternalPageLocksByFrame is not null && _txnExternalPageLocksByFrame.Remove(inner, out List<(ComDatabaseSession Session, ulong Page)>? innerExt))
        {
            for (int i = innerExt.Count - 1; i >= 0; i--)
            {
                innerExt[i].Session.ReleaseExternalPageLock(innerExt[i].Page);
            }
        }
        if (_txnExternalRowLocksByFrame is not null && _txnExternalRowLocksByFrame.Remove(inner, out List<(ComDatabaseSession Session, ulong Page, int RowSlot)>? innerRowExt))
        {
            for (int i = innerRowExt.Count - 1; i >= 0; i--)
            {
                innerRowExt[i].Session.ReleaseExternalRowLock(innerRowExt[i].Page, innerRowExt[i].RowSlot);
            }
        }
        if (_txnDmlTableHoldsByFrame is not null && _txnDmlTableHoldsByFrame.Remove(inner, out List<(ComDatabaseSession Session, ulong TableDefPage)>? innerDmlHolds))
        {
            if (_txnDmlTableHolds is not null)
            {
                foreach ((ComDatabaseSession Session, ulong TableDefPage) item in innerDmlHolds)
                {
                    _txnDmlTableHolds.Remove(item);
                }
            }
        }
        if (_txnDdlTableLocksByFrame is not null && _txnDdlTableLocksByFrame.Remove(inner, out List<(ComDatabaseSession Session, ulong TableDefPage)>? innerDdlLocks))
        {
            if (_txnDdlTableLocks is not null)
            {
                foreach ((ComDatabaseSession Session, ulong TableDefPage) item in innerDdlLocks)
                {
                    _txnDdlTableLocks.Remove(item);
                }
            }
        }
        if (_txnExternalTableOpenLocksByFrame is not null && _txnExternalTableOpenLocksByFrame.Remove(inner, out List<(ComDatabaseSession Session, ulong TableDefPage)>? innerTableOpens))
        {
            for (int i = innerTableOpens.Count - 1; i >= 0; i--)
            {
                innerTableOpens[i].Session.ReleaseExternalTableOpenLock(innerTableOpens[i].TableDefPage);
            }
        }
        if (_txnExternalTableExclusiveLocksByFrame is not null && _txnExternalTableExclusiveLocksByFrame.Remove(inner, out List<(ComDatabaseSession Session, ulong TableDefPage)>? innerTableExcl))
        {
            for (int i = innerTableExcl.Count - 1; i >= 0; i--)
            {
                innerTableExcl[i].Session.ReleaseExternalTableExclusiveLock(innerTableExcl[i].TableDefPage);
            }
        }
    }

    internal void ResetTxnLockState()
    {
        _txnEditLocksHeld = 0;
        _txnEditLocksByFrame?.Clear();
        _txnLockedPages?.Clear();
        _txnLockedPagesByFrame?.Clear();
        _txnDmlTableHolds?.Clear();
        _txnDmlTableHoldsByFrame?.Clear();
        _txnDdlTableLocks?.Clear();
        _txnDdlTableLocksByFrame?.Clear();
        if (_txnExternalPageLocksByFrame is { Count: > 0 } byFrame)
        {
            foreach (List<(ComDatabaseSession Session, ulong Page)> held in byFrame.Values)
            {
                for (int i = held.Count - 1; i >= 0; i--)
                {
                    held[i].Session.ReleaseExternalPageLock(held[i].Page);
                }
            }
            byFrame.Clear();
        }
        if (_txnExternalRowLocksByFrame is { Count: > 0 } rowByFrame)
        {
            foreach (List<(ComDatabaseSession Session, ulong Page, int RowSlot)> held in rowByFrame.Values)
            {
                for (int i = held.Count - 1; i >= 0; i--)
                {
                    held[i].Session.ReleaseExternalRowLock(held[i].Page, held[i].RowSlot);
                }
            }
            rowByFrame.Clear();
        }
        if (_txnExternalTableOpenLocksByFrame is { Count: > 0 } openByFrame)
        {
            foreach (List<(ComDatabaseSession Session, ulong TableDefPage)> held in openByFrame.Values)
            {
                for (int i = held.Count - 1; i >= 0; i--)
                {
                    held[i].Session.ReleaseExternalTableOpenLock(held[i].TableDefPage);
                }
            }
            openByFrame.Clear();
        }
        if (_txnExternalTableExclusiveLocksByFrame is { Count: > 0 } exclByFrame)
        {
            foreach (List<(ComDatabaseSession Session, ulong TableDefPage)> held in exclByFrame.Values)
            {
                for (int i = held.Count - 1; i >= 0; i--)
                {
                    held[i].Session.ReleaseExternalTableExclusiveLock(held[i].TableDefPage);
                }
            }
            exclByFrame.Clear();
        }
    }
    private short _isolateOdbcTrans;
    private int _lastIdentity;
    private bool _hasRecordedIdentity;
    private bool _lastIdentityNotModelled;
    private DatabaseObject? _lastIdentityDatabase;
    private bool _lastIdentityDatabaseClosed;
    private bool _lastIdentitySourceIsAce;
    private ulong _lastIdentityClosedSequence;
    private string? _lastIdentityFilePath;
    private int _lastDmlAffected;
    private bool _hasRecordedDmlAffected;
    private DatabaseObject? _lastDmlDatabase;
    private bool _lastDmlDatabaseClosed;
    private bool _lastDmlSourceAllowed;
    private ulong _lastDmlClosedSequence;

    internal ulong WorkspaceId { get; }

    private static string NormalizeIdentityPath(string path) =>
        string.IsNullOrEmpty(path) ? string.Empty : Path.GetFullPath(path);

    internal void RecordDmlAffected(DatabaseObject source, int recordsAffected)
    {
        _lastDmlAffected = recordsAffected;
        _hasRecordedDmlAffected = true;
        _lastDmlDatabase = source;
        _lastDmlDatabaseClosed = false;
        _lastDmlSourceAllowed = source.Profile.IsAce && (!source.Exclusive || source.CreatedByCreateDatabase);
        _lastDmlClosedSequence = 0;
    }

    /// <summary>
    /// Clear workspace-level cross-reopen DML count when a <c>QueryDef.Execute</c> DML runs (same-handle DDL
    /// inheritance stays on <see cref="DatabaseObject"/>; cross-reopen inheritance after <c>QueryDef.Execute</c> is
    /// not recorded).
    /// </summary>
    internal void ClearDmlAffected()
    {
        _lastDmlAffected = 0;
        _hasRecordedDmlAffected = false;
        _lastDmlDatabase = null;
        _lastDmlDatabaseClosed = false;
        _lastDmlSourceAllowed = false;
        _lastDmlClosedSequence = 0;
    }

    /// <summary>
    /// Resolve the inherited DML <c>RecordsAffected</c> for a preserving DDL (<see cref="ActionOutcome.PreservesRecordsAffected"/>)
    /// executed on <paramref name="reader"/> before <paramref name="reader"/> has run its own DML.
    /// <c>evidence/r-q89-ready-gate/ddl-alter-col-datetime-drop-constraint-and-fk-accdb</c> (<c>5fb76f825f.a1</c>
    /// calls 18, 42, 58, 60, 79, 81) and <c>evidence/r-q90-ready-gate/ddl-alter-long-null-and-surrogate-tilde-accdb</c>
    /// (<c>f9cdda17fc.a1</c> calls 135, 137, 146, 148, 150): on the default Workspace, a shared read/write
    /// <c>OpenDatabase</c> of an ACCDB (same file or another ACCDB on the same default Workspace) after closing the
    /// prior ACCDB session preserves that prior session's last <c>Database.Execute</c> DML (or row-rewriting
    /// <c>ALTER COLUMN</c>) affected count (from <c>CreateDatabase</c> or shared read/write <c>OpenDatabase</c>) across
    /// subsequent preserving DDL statements. Unrecorded <c>CreateDatabase</c> reader, MDB, non-default Workspace,
    /// exclusive <c>OpenDatabase</c>, <c>QueryDef.Execute</c>, or concurrent-handle cases stay at 0.
    /// </summary>
    internal int ResolveInheritedDdlRecordsAffected(DatabaseObject reader)
    {
        if (!_hasRecordedDmlAffected)
        {
            return 0;
        }
        bool soleOpenDatabase = _databases.All(d => ReferenceEquals(d, reader) || d.Closed);
        if (_isDefault
            && _lastDmlSourceAllowed
            && reader.Profile.IsAce
            && !reader.ReadOnly
            && !reader.Exclusive
            && _lastDmlDatabaseClosed
            && reader.OpenSequence > _lastDmlClosedSequence
            && soleOpenDatabase)
        {
            return _lastDmlAffected;
        }
        return 0;
    }

    internal void RecordLastIdentity(DatabaseObject source, int value)
    {
        _lastIdentity = value;
        _hasRecordedIdentity = true;
        _lastIdentityNotModelled = false;
        _lastIdentityDatabase = source;
        _lastIdentityDatabaseClosed = false;
        _lastIdentitySourceIsAce = source.Profile.IsAce;
        _lastIdentityClosedSequence = 0;
        _lastIdentityFilePath = NormalizeIdentityPath(source.Name);
        Engine.MarkWorkspaceRecordedIdentity(this);
    }

    internal void RecordLastIdentityNotModelled(DatabaseObject source)
    {
        _hasRecordedIdentity = true;
        _lastIdentityNotModelled = true;
        _lastIdentityDatabase = source;
        _lastIdentityDatabaseClosed = false;
        _lastIdentitySourceIsAce = source.Profile.IsAce;
        _lastIdentityClosedSequence = 0;
        _lastIdentityFilePath = NormalizeIdentityPath(source.Name);
        Engine.MarkWorkspaceRecordedIdentity(this);
    }

    /// <summary>
    /// Resolve <c>SELECT @@IDENTITY</c> for <paramref name="reader"/> on this Workspace:
    /// <list type="bullet">
    /// <item>Fresh Workspace with no AutoNumber insert on any Workspace of this engine returns <c>0</c>
    /// (<c>evidence/r-q83-ready-gate/select-identity-dao-and-ado-accdb</c> <c>30b822f478.a1</c> calls 12-23).</item>
    /// <item>Same <see cref="DatabaseObject"/> handle returns its last recorded AutoNumber (or refuses after explicit
    /// AutoNumber <c>AddNew</c>; <c>r-q-fmt-sort/auto-*</c>, <c>r-fix-cat-txn/write-alloc-counter-rollback-readid</c>,
    /// <c>r-q31-sql-check-2/autonum-viol-dao-nofail-identity</c>).</item>
    /// <item>Default Workspace (<c>Workspaces(0)</c>), ACCDB, shared read/write close-then-reopen of the same file on the
    /// same live <see cref="DBEngineObject"/> generation persists the prior AutoNumber
    /// (<c>evidence/r-q55-cat-pct/ddl-alter-col-counter-accdb</c> <c>r-q55-cat-pct-ddl-alter-col-counter-accdb-v2.a1</c> calls 6-42;
    /// <c>evidence/r-q76-lab-ready-gate/union-null-param-and-insert-note-coercion</c> <c>b14a7ad016.a1</c> calls 23-100).</item>
    /// <item>Unrecorded post-DBEngine-release (<c>NotModelled.IdentityAfterEngineRelease</c>), cross-workspace
    /// (<c>NotModelled.IdentityCrossWorkspaceScope</c>), and other cross-handle neighbours (different file, concurrent
    /// open handle, concurrent-open-then-close, exclusive reopen, read-only reopen, Jet 4 MDB source or reopen,
    /// non-default Workspace reopen: <c>NotModelled.IdentityCrossDatabaseScope</c>) refuse by name.</item>
    /// </list>
    /// </summary>
    internal bool TryResolveLastIdentity(DatabaseObject reader, out int value, out Failure? refusal)
    {
        if (Engine.HasLastIdentityFromPriorEngineGeneration())
        {
            value = 0;
            refusal = Failure.NotModelled(
                "NotModelled.IdentityAfterEngineRelease",
                "SELECT @@IDENTITY after releasing all DBEngine references and creating a new DBEngine on the same apartment is not recorded");
            return false;
        }

        if (Engine.HasLastIdentityOnOtherWorkspace(WorkspaceId))
        {
            value = 0;
            refusal = Failure.NotModelled(
                "NotModelled.IdentityCrossWorkspaceScope",
                "SELECT @@IDENTITY on a Workspace after another Workspace on the same DBEngine recorded an AutoNumber is not recorded");
            return false;
        }

        if (!_hasRecordedIdentity)
        {
            value = 0;
            refusal = null;
            return true;
        }

        if (ReferenceEquals(_lastIdentityDatabase, reader))
        {
            if (_lastIdentityNotModelled)
            {
                value = 0;
                refusal = Failure.NotModelled(
                    "NotModelled.IdentityAfterExplicitAutoNumberAddNew",
                    "SELECT @@IDENTITY after an explicit AutoNumber assignment via Recordset.AddNew is not recorded");
                return false;
            }
            value = _lastIdentity;
            refusal = null;
            return true;
        }

        bool soleOpenDatabase = _databases.All(d => ReferenceEquals(d, reader) || d.Closed);
        if (_isDefault
            && _lastIdentitySourceIsAce
            && reader.Profile.IsAce
            && !reader.ReadOnly
            && !reader.Exclusive
            && _lastIdentityDatabaseClosed
            && reader.OpenSequence > _lastIdentityClosedSequence
            && soleOpenDatabase
            && string.Equals(_lastIdentityFilePath, NormalizeIdentityPath(reader.Name), StringComparison.OrdinalIgnoreCase))
        {
            if (_lastIdentityNotModelled)
            {
                value = 0;
                refusal = Failure.NotModelled(
                    "NotModelled.IdentityAfterExplicitAutoNumberAddNew",
                    "SELECT @@IDENTITY after an explicit AutoNumber assignment via Recordset.AddNew is not recorded");
                return false;
            }
            value = _lastIdentity;
            refusal = null;
            return true;
        }

        value = 0;
        refusal = Failure.NotModelled(
            "NotModelled.IdentityCrossDatabaseScope",
            "SELECT @@IDENTITY on a different Database handle without an intervening AutoNumber insert (outside default-Workspace ACCDB shared read/write close-then-reopen of the same file) is not recorded");
        return false;
    }

    private CallResult PutIsolateOdbcTrans(nint value)
    {
        if (Args.Int32(value, omitted: null) is int parsed)
        {
            _isolateOdbcTrans = parsed != 0 ? (short)-1 : (short)0;
            return CallResult.Nothing;
        }
        CalcDb.Foundation.VarType vt = Args.TypeOf(value);
        if (vt is CalcDb.Foundation.VarType.Null or CalcDb.Foundation.VarType.Bstr)
        {
            return Fail(3421, DaoErrors.ConversionError);
        }
        return CallResult.Fail(Failure.NotImplemented($"Workspace.IsolateODBCTrans put of variant type {vt}"));
    }

    public WorkspaceObject(EngineState engine, string name, string userName, bool isDefault)
        : base(Decl, Vtable, engine, "DAO.Workspace", new ConnectionPointHub())
    {
        WorkspaceId = engine.NextSequence();
        Name = name;
        UserName = userName;
        _isDefault = isDefault;
        LockerId locker = EngineState.NextLocker();
        Transactions = new TransactionCoordinator(locker)
        {
            Publisher = new LockerAttributedPublicationTarget(engine, locker),
            WaitPolicy = engine.LockWait,
            MaxLocksPerFile = engine.MaxLocksPerFile,
            ImmediateConflict = true,
            AutoNumberPublished = engine.Changes.MarkAutoNumberPublished,
            OnTransactionLockConflict = engine.Changes.TryFlushPendingTableDefOnConflict,
        };
        engine.Changes.Add(Transactions);
    }

    /// <summary>
    /// The Workspace's transaction owner (II-08 §1 WorkspaceCoordinator; W-05/edit-frames): its BeginTrans levels, its
    /// recordsets' edit frames and its accepted changes. One per Workspace; a second Workspace nests independently (TXN-NEST).
    /// </summary>
    public TransactionCoordinator Transactions { get; }

    public string Name { get; }

    public string UserName { get; }

    /// <summary>The open Databases in open order.</summary>
    public IReadOnlyList<DatabaseObject> Databases => _databases;

    /// <summary>An appended Workspace that was closed or final-released: every member 3420 (CAT-V). The default one stays usable (DAO-BOOT).</summary>
    public override bool Invalid => _closed || IsFinalReleased;

    protected override OperationTable Table => Operations;

    protected override bool IsCollectionPropertyGet(MemberDecl member) => member.Name == "Databases";

    /// <summary>
    /// BeginTrans(1), CommitTrans(0, 0) and Rollback(1) are 3001 "Invalid argument." from DAO.Workspace with an IErrorInfo
    /// (r-txn-1b/txn-call-argument-counts; R-ERR-1 ERR-EXCEP); BeginTrans(1) starts no level (TXN-NEST). Other members'
    /// argument counts are not recorded here.
    /// </summary>
    protected override Failure? ArgumentCountFailure(MemberDecl member) => member.Name is "BeginTrans" or "CommitTrans" or "Rollback" ? InvalidArgumentCount() : null;

    /// <summary>Whether any currently open database in this Workspace is Jet 4 MDB (used to keep ACCDB-only ByRef rules off MDB).</summary>
    internal bool HasOpenMdbDatabase => _databases.Any(static d => !d.Closed && d.Profile.Format == FileFormat.Jet4);

    /// <summary>
    /// True only when a CreateDatabase call passes an Option form recorded for ACCDB ByRef Name/Locale
    /// (omitted, DISP_E_PARAMNOTFOUND missing, VT_EMPTY, or VT_I4 128; r-q35-byref-args/dao-eng-createdatabase).
    /// Every other Option form (Jet 4 MDB option 64, non-VT_I4 64, 192, 66, 256, 32, ByRef Option, etc.) keeps ByRef
    /// Name/Locale refused by name before argument coercion runs.
    /// </summary>
    internal static bool IsRecordedAccdbByRefOption(ReadOnlySpan<nint> args)
    {
        if (args.Length > 1 && args[1] != 0)
        {
            NativeVariant rawLoc = ByRefValues.Dereference(Args.Cell(args[1]));
            if (rawLoc.Type == VarType.Bstr && rawLoc.Pointer != 0)
            {
                ReadOnlySpan<char> locText = Bstrs.Chars(rawLoc.Pointer);
                if (locText.Contains("9999", StringComparison.OrdinalIgnoreCase)
                    || locText.Contains("39321", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
        }
        if (args.Length <= 2 || args[2] == 0)
        {
            return true;
        }
        var v = Args.Cell(args[2]);
        if (TypedCall.IsMissing(v))
        {
            return true;
        }
        VarType vt = (VarType)v->Vt;
        return vt == VarType.Empty || (vt == VarType.I4 && (int)v->Int64 == 128);
    }

    /// <summary>
    /// By-reference scalar arguments (typed VT_BYREF|T and VT_BYREF|VT_VARIANT) behave as by-value for
    /// Workspace.CommitTrans Options (p0, ACCDB only: r-q35-byref-args/dao-ws-committrans calls 10-62) and
    /// Workspace.CreateDatabase Name/Connect (p0/p1, ACCDB with omitted/Missing/Empty/VT_I4 128 Option only:
    /// r-q35-byref-args/dao-eng-createdatabase calls 39, 43, 47, 51). CreateDatabase Option (p2) ByRef and every
    /// non-ACCDB Option (Jet 4 MDB option 64, non-VT_I4 64, 192, 66, 256, 32, etc.) keep ByRef refused by name.
    /// </summary>
    protected override bool AdmitsByRefScalarArgument(MemberDecl member, int parameter, ReadOnlySpan<nint> args) => (member.Name, parameter) switch
    {
        ("CommitTrans", 0) => !HasOpenMdbDatabase,
        ("CreateDatabase", 0 or 1) => IsRecordedAccdbByRefOption(args),
        _ => false,
    };

    /// <summary>
    /// Refuse unrecorded source VarTypes before VariantChangeType runs: CommitTrans(Options) admits only the VarTypes
    /// recorded in r-txn-1b/commit-option-vartypes (ByRef on ACCDB: r-q35-byref-args/dao-ws-committrans);
    /// Workspace.CreateDatabase admits only BSTR on Name and Connect (ByRef: r-q35-byref-args/dao-eng-createdatabase).
    /// </summary>
    protected override Failure? ScalarArgumentRefusal(MemberDecl member, int parameter, VarType sourceType) => (member.Name, parameter) switch
    {
        ("CommitTrans", 0) when sourceType is not (
            VarType.I4 or VarType.I2 or VarType.UI1 or VarType.Bool or
            VarType.Empty or VarType.Null or VarType.R8 or VarType.Bstr) =>
            Failure.NotModelled(
                "NotModelled.CommitTransArgumentType",
                $"Workspace.CommitTrans Options vt=0x{(ushort)sourceType:X4} (only Empty, Null, I2, I4, R8, Bstr, Bool and UI1 are recorded)"),
        ("CreateDatabase", 0 or 1) when sourceType != VarType.Bstr =>
            Failure.NotModelled(
                "NotModelled.CreateDatabaseArgumentType",
                $"Workspace.CreateDatabase parameter {parameter} with {sourceType} argument (only BSTR is recorded)"),
        _ => null,
    };

    /// <summary>
    /// CommitTrans(Null) is 3421 from DAO.Workspace with an IErrorInfo (r-txn-1b/commit-option-vartypes).
    /// Coercion overflow and other HRESULTs on CommitTrans are not recorded and are refused by name.
    /// </summary>
    protected override Failure? ArgumentConversionFailure(MemberDecl member, ArgumentConversion conversion) => member.Name switch
    {
        "CommitTrans" when conversion.Reason == ArgumentConversionReason.TypeMismatch =>
            Failure.Dao(3421, Source, DaoErrors.ConversionError) with { PublishesErrorInfo = true },
        "CommitTrans" when !conversion.Missing => Failure.NotModelled(
            "NotModelled.CommitTransArgumentConversion",
            $"Workspace.CommitTrans Options ({conversion.SourceType}) failed coercion with 0x{conversion.HResult:X8} (not recorded)"),
        _ => null,
    };

    private static CallResult Live(ComObject self, Func<WorkspaceObject, CallResult> op)
    {
        var w = (WorkspaceObject)self;
        return w.Invalid ? w.Fail(3420, DaoErrors.ObjectInvalid) : op(w);
    }

    /// <summary>BeginTrans: a new level, or 3003 at the eighth (R-TXN-1 TXN-NEST, nest-exhaustion).</summary>
    public CallResult BeginTrans()
    {
        if (Transactions.TryGetPendingDeferredKinds(out bool hasQueryDef, out bool hasTableDefAppend))
        {
            if (hasTableDefAppend)
            {
                return hasQueryDef
                    ? CallResult.Fail(Failure.NotModelled("NotModelled.BeginTransWithPendingDeferredCatalogCommit", "BeginTrans while both QueryDef and DAO TableDefs.Append deferred catalog commits are pending is not recorded"))
                    : CallResult.Fail(Failure.NotModelled("NotModelled.BeginTransAfterTableDefsAppend", "BeginTrans while a DAO TableDefs.Append deferred TableDef write is pending is not recorded (qualified.md R-FMT-2, R-CRASH-1 r-q41)"));
            }
            if (hasQueryDef)
            {
                if (!Engine.IdleCalledForDeferredQueryDef)
                {
                    return CallResult.Fail(Failure.NotModelled("NotModelled.BeginTransAfterCreateQueryDef", "BeginTrans while a QueryDef deferred catalog commit is pending is not recorded (qualified.md R-CAT-1 CAT-Q r-q39)"));
                }
                // evidence/r-q54-excl-ddl-ix-cmd/dao-dbengine-idle-accdb, dao-dbengine-idle-mdb (calls 101-146):
                // BeginTrans after CreateQueryDef + Idle succeeds and flushes the deferred QueryDef catalog commit.
                Engine.IdleCalledForDeferredQueryDef = false;
                foreach (DatabaseObject db in _databases)
                {
                    if (!db.Closed)
                    {
                        (MutationOpen defOpen, string? defDetail) = Transactions.FlushDeferredCatalogCommitIfAny(db.Cache);
                        if (defOpen != MutationOpen.None)
                        {
                            return EditPublication.Open(defOpen, defDetail);
                        }
                    }
                }
            }
        }
        if (Transactions.BeginTrans(out MutationOpen beginOpen, out string? beginDetail) is { } refused)
        {
            return EditPublication.Published(refused);
        }
        if (beginOpen != MutationOpen.None)
        {
            return EditPublication.Open(beginOpen, beginDetail);
        }
        _frameBeginSeq[Transactions.Frames[^1]] = Engine.NextSequence();
        return CallResult.Nothing;
    }

    /// <summary>
    /// CommitTrans(Options): the declared Long, coerced by the binder (TXN-NEST, commit-option-vartypes: Missing, Empty,
    /// I2 1, UI1 1, R8 1.0 and "1" are accepted; BOOL True is -1, refused 3001 with the level open; Null 3421 at the
    /// binder). Without a level 3034. An outer commit with changes answers the named publication case (EditPublication).
    /// </summary>
    public CallResult CommitTrans(nint options)
    {
        ExplicitFrame? level = Transactions.Depth > 0 ? Transactions.Frames[^1] : null;
        AcceptedRowChange[]? outermost = Transactions.Depth == 1 ? [.. Transactions.Frames[0].AcceptedChanges] : null;
        DatabaseObject[]? databasesWithOverlay = level is not null
            ? [.. _databases.Where(d => !d.Closed && Transactions.OverlayOf(d.Cache) is not null)]
            : null;
        DatabaseObject[]? databasesWithSchemaChanges = level is not null
            ? [.. _databases.Where(d => !d.Closed && Transactions.HasSchemaChanges(d.Cache))]
            : null;
        if (Transactions.Depth == 1)
        {
            foreach (DatabaseObject d in _databases)
            {
                if (!d.Closed)
                {
                    d.RefreshAllOverlaysBeforeWrite(Transactions);
                }
            }
            foreach (ClosedTransactionSession closedEntry in _closedTransactionSessions)
            {
                ComDatabaseSession closedSession = closedEntry.Session;
                if (!closedSession.Closed && Transactions.OverlayOf(closedSession.Cache) is not null)
                {
                    closedSession.RefreshBeforeWrite(allPages: false);
                }
            }
        }
        ResolutionOutcome outcome = Transactions.CommitTrans(Args.Int32(options, omitted: 0) ?? 0);
        if (outcome.Succeeded)
        {
            if (level is not null)
            {
                _frameBeginSeq.Remove(level);
            }
            if (level is { Level: 1 })
            {
                ResetTxnLockState();
            }
            else if (level is not null)
            {
                CommitInnerTxnLockFrame(level);
            }
            if (outermost is not null)
            {
                Engine.Changes.MarkPublished(outermost);
            }
            if (level is not null)
            {
                foreach (DatabaseObject d in _databases.ToArray())
                {
                    bool hadOverlay = databasesWithOverlay is not null && Array.IndexOf(databasesWithOverlay, d) >= 0;
                    bool hadSchema = databasesWithSchemaChanges is not null && Array.IndexOf(databasesWithSchemaChanges, d) >= 0;
                    d.Committed(level, outermost: level.Level == 1, hadOverlay, hadSchema);
                }
            }
            SettleClosedTransactionSessions();
        }
        return EditPublication.Of(outcome);
    }

    /// <summary>
    /// Rollback of the current level; without a level 3034 (nest-resolve-without-level). The outermost drops pending edits,
    /// and each recordset of the Workspace's Databases learns which level ended (TXN-CLOSE, the recordset after the
    /// resolution). A Rollback the coordinator refused or named changes no recordset.
    /// </summary>
    public CallResult Rollback()
    {
        ExplicitFrame? level = Transactions.Depth > 0 ? Transactions.Frames[^1] : null;
        if (level is not null && CrossWorkspaceCursorRefusal(level) is { } refused)
        {
            return refused;
        }
        List<RecordsetObject>? pendingAddNew = null;
        List<SelectRecordsetObject>? pendingSelectAddNew = null;
        Dictionary<PageCache, ulong[]>? rolledBackDirtyPages = null;
        if (level is { Level: 1 })
        {
            foreach (DatabaseObject d in _databases)
            {
                if (d.Closed)
                {
                    continue;
                }
                foreach (ComDatabaseSession session in d.OpenSessions())
                {
                    if ((rolledBackDirtyPages is null || !rolledBackDirtyPages.ContainsKey(session.Cache))
                        && Transactions.OverlayOf(session.Cache) is { ChangedPages.Count: > 0 } dirtyOverlay)
                    {
                        (rolledBackDirtyPages ??= new Dictionary<PageCache, ulong[]>(ReferenceEqualityComparer.Instance))[session.Cache] = [.. dirtyOverlay.ChangedPages];
                    }
                }
                foreach (IDatabaseRecordset r in d.OpenRecordsets)
                {
                    if (r is RecordsetObject rs)
                    {
                        rs.CollectPendingAddNewForRollback(pendingAddNew ??= []);
                    }
                    else if (r is SelectRecordsetObject srs)
                    {
                        srs.CollectPendingAddNewForRollback(pendingSelectAddNew ??= []);
                    }
                }
            }
        }
        ResolutionOutcome outcome = Transactions.Rollback();
        if (level is not null && outcome.Error is null && outcome.Open == MutationOpen.None)
        {
            _frameBeginSeq.Remove(level);
            if (level.Level == 1)
            {
                ResetTxnLockState();
                if (rolledBackDirtyPages is not null)
                {
                    // R-LOCK-4 (evidence/r-lock-3-4-txn/write-promote-bulk-update cdad26b040.a1 calls a:15, a:28, a:32-33;
                    // evidence/r-lock-3-4-txn/write-alloc-counter-rollback e2ab27fc67.a1 calls a:23, a:42-43):
                    // evicting clean frames of pages modified by an outermost rolled-back transaction leaves unrelated
                    // tables and untouched far pages stale while preventing post-rollback reads from shadowing peer
                    // writes to the released pages.
                    foreach ((PageCache cache, ulong[] pages) in rolledBackDirtyPages)
                    {
                        cache.EvictUnpinnedCleanFramesIfNoActiveViews(pages);
                    }
                }
            }
            else
            {
                RollbackInnerTxnLockFrame(level);
            }
            foreach (DatabaseObject d in _databases.ToArray())
            {
                d.RolledBack(level, outermost: level.Level == 1);
            }
            if (pendingAddNew is not null)
            {
                foreach (RecordsetObject rs in pendingAddNew)
                {
                    rs.MarkReadsNullAfterAddNewRollback();
                }
            }
            if (pendingSelectAddNew is not null)
            {
                foreach (SelectRecordsetObject srs in pendingSelectAddNew)
                {
                    srs.MarkReadsNullAfterAddNewRollback();
                }
            }
            SettleClosedTransactionSessions();
        }
        return EditPublication.Of(outcome);
    }

    private IDatabaseRecordset? _skipRollbackFor;

    /// <summary>
    /// A Rollback of a level whose changes sit on a file that a Database of another Workspace has open with a recordset:
    /// admitted for depth-1 ACCDB overlay-only rollback beside single-table SELECT dynasets/snapshots opened on an
    /// idle peer Workspace before BeginTrans (<c>evidence/r-txn-1b/ws2-reader-after-other-rollback</c>); every other
    /// cross-Workspace cursor combination remains refused by name (<c>NotModelled.CrossWorkspaceRollbackBesideCursor</c>).
    /// </summary>
    private CallResult? CrossWorkspaceCursorRefusal(ExplicitFrame level)
    {
        ulong? frameSeq = _frameBeginSeq.TryGetValue(level, out ulong seq) ? seq : null;
        foreach (DatabaseObject d in _databases)
        {
            if (d.Closed)
            {
                continue;
            }
            foreach (ComDatabaseSession session in d.OpenSessions())
            {
                if (Transactions.OverlayOf(session.Cache) is null)
                {
                    continue;
                }
                bool accdbOverlayOnly = level.Level == 1
                    && session.Profile.Format != FileFormat.Jet4
                    && Transactions.IsDepth1OverlayModifyOnly(session.Cache)
                    && frameSeq is not null;
                foreach (DatabaseObject other in Engine.Sessions)
                {
                    if (!other.Closed && !ReferenceEquals(other.Workspace, this) && other.HoldsSessionCache(session.Cache) && other.HasOpenRecordsets)
                    {
                        if (other.Workspace.Transactions.Depth == 0
                            && ((accdbOverlayOnly && other.AllowsOtherWorkspaceRollback(frameSeq!.Value))
                                || (level.Level == 1 && session.Profile.Format != FileFormat.Jet4 && other.AllOpenRecordsetsInvalidatedByRollback())))
                        {
                            continue;
                        }
                        return CallResult.Fail(Failure.NotModelled(
                            "NotModelled.CrossWorkspaceRollbackBesideCursor",
                            "Rollback of changes to a file that a Database of another Workspace holds a recordset on is not recorded (qualified.md R-LOCK-1 EX-PUBLIC 6xzx Open)"));
                    }
                }
            }
        }
        return null;
    }

    /// <summary>True when <paramref name="recordset"/> is the surviving clone family during a clone-release transaction abort.</summary>
    public bool SkipsRollback(IDatabaseRecordset recordset) => ReferenceEquals(_skipRollbackFor, recordset);

    /// <summary>True while a rollback notification comes from <see cref="AbortTransactionsForCloneClose"/> rather than an explicit <see cref="Rollback"/>.</summary>
    public bool IsCloneCloseAbort => _skipRollbackFor is not null;

    /// <summary>
    /// Abort all open transaction levels when a member of a depth-0 cloned dynaset family is finally released inside a
    /// transaction after Close failed 3246 (r-txn-1/clone-close-in-transaction, r-fix-cat-txn/clone-close-read-between,
    /// r-def-cat-txn/txn-close-original-recordset-while-clone-holds-level, r-q-cursor-dao/life-clone-close-transaction-nested,
    /// r-q2-cursor-dao/life-clone-before-begintrans-commit, -rollback, -no-update, -two-levels). Notifies non-family
    /// recordsets via <see cref="DatabaseObject.RolledBack"/> while skipping <paramref name="survivingFamilyRoot"/>,
    /// because ACE leaves surviving members of the family readable and open.
    /// </summary>
    public void AbortTransactionsForCloneClose(IDatabaseRecordset survivingFamilyRoot)
    {
        IDatabaseRecordset? previous = _skipRollbackFor;
        _skipRollbackFor = survivingFamilyRoot;
        try
        {
            while (Transactions.Depth > 0)
            {
                ExplicitFrame level = Transactions.Frames[^1];
                ResolutionOutcome outcome = Transactions.Rollback();
                if (!outcome.Succeeded)
                {
                    break;
                }
                foreach (DatabaseObject d in _databases.ToArray())
                {
                    d.RolledBack(level, outermost: level.Level == 1);
                }
            }
        }
        finally
        {
            _skipRollbackFor = previous;
            ResetTxnLockState();
            SettleClosedTransactionSessions();
        }
    }

    /// <summary>
    /// Abort all active Workspace transaction levels when a pre-transaction parent recordset (<c>_openLevels.Length == 0</c>)
    /// calls <c>Update()</c> after a complex child edit inside an active transaction
    /// (<c>evidence/r-cplx-rebuild/edit-workspace-transactions</c> calls 20-31, 67-71;
    /// <c>evidence/r-fix-cat-txn/edit-workspace-transactions-with-parent-update</c> calls 21-31).
    /// Leaves <paramref name="survivingParent"/> live and open while dropping the transaction levels so subsequent
    /// <c>Rollback</c>/<c>CommitTrans</c> fails DAO 3034 and the child edit is not persisted.
    /// </summary>
    internal void AbortTransactionsForComplexParentUpdate(IDatabaseRecordset survivingParent)
    {
        IDatabaseRecordset? previous = _skipRollbackFor;
        _skipRollbackFor = survivingParent;
        try
        {
            while (Transactions.Depth > 0)
            {
                ExplicitFrame level = Transactions.Frames[^1];
                ResolutionOutcome outcome = Transactions.Rollback();
                if (!outcome.Succeeded)
                {
                    break;
                }
                _frameBeginSeq.Remove(level);
                foreach (DatabaseObject d in _databases.ToArray())
                {
                    d.RolledBack(level, outermost: level.Level == 1);
                }
            }
        }
        finally
        {
            _skipRollbackFor = previous;
            ResetTxnLockState();
            SettleClosedTransactionSessions();
        }
    }

    /// <summary>
    /// OpenDatabase(Name, Options, ReadOnly, Connect): the shared operation of DBEngine and Workspace (source
    /// DAO.Workspace). ReadOnly counts only when Options is given (R-ORACLE-1 OR-WIRE: with Options Missing every
    /// ReadOnly form opens updatable).
    /// </summary>
    public CallResult OpenDatabase(ReadOnlySpan<nint> args)
    {
        string? name = Args.Text(args[0]);
        if (name is null)
        {
            return CallResult.Fail(Failure.NotImplemented("OpenDatabase with a null name"));
        }
        bool optionsGiven = args.Length > 1 && args[1] != 0;
        bool exclusive = false;
        bool effectiveReadOnly = false;
        if (optionsGiven)
        {
            bool? parsedExclusive = Args.Bool(args[1], omitted: false);
            if (parsedExclusive is null)
            {
                VarType optVt = Args.TypeOf(args[1]);
                if (optVt is VarType.Null or VarType.Bstr)
                {
                    // r-fix-wire-ado/opt-opendatabase-all-null, opt-opendatabase-options-bstr-x,
                    // r-q-wire/opt-opendatabase-options-null-alone, r-dao-1-err-1/err-bind-types call 57:
                    // Null or non-Boolean BSTR Options fails 3421 from DAO.Workspace without IErrorInfo.
                    return Fail(3421, DaoErrors.ConversionError);
                }
                return CallResult.Fail(Failure.NotImplemented($"OpenDatabase with an Options argument of type {optVt} that is not Boolean"));
            }
            exclusive = parsedExclusive.Value;
            bool? readOnly = Args.Bool(args.Length > 2 ? args[2] : 0, omitted: false);
            if (readOnly is null)
            {
                return CallResult.Fail(Failure.NotImplemented("OpenDatabase with a ReadOnly argument that is not Boolean"));
            }
            effectiveReadOnly = readOnly.Value;
        }
        else if (args.Length > 2 && args[2] != 0)
        {
            // R-ORACLE-1 OR-WIRE (r-fix-wire-ado/opt-opendatabase-options-missing-readonly-null,
            // opt-opendatabase-options-missing-readonly-true, -empty): with Options omitted/Missing,
            // ReadOnly (Boolean, Empty, or Null) is ignored and the database opens updatable.
            if (Args.TypeOf(args[2]) != VarType.Null && Args.Bool(args[2], omitted: false) is null)
            {
                return CallResult.Fail(Failure.NotImplemented($"OpenDatabase with Options omitted and ReadOnly of type {Args.TypeOf(args[2])}"));
            }
        }
        string? password = null;
        if (args.Length > 3 && args[3] != 0)
        {
            var connectCell = Args.Cell(args[3]);
            if (!TypedCall.IsMissing(connectCell) && (VarType)connectCell->Vt is not (VarType.Empty or VarType.Null))
            {
                string? connect = ReadBstrOrEmpty(args[3]);
                if (connect is not null && DatabaseObject.TryExtractOdbcDsn(connect, out _))
                {
                    // r-dao-1-err-1/err-dao-order call 4, r-q66-ready-gate/create-props-rich-and-parameter-values-accdb calls 117-122:
                    // missing ODBC DSN fails 3146 from DAO.Workspace with preceding ODBC.Workspace error 0 in DBEngine.Errors.
                    return CallResult.Fail(Failure.Dao(3146, Source, "ODBC--call failed.") with
                    {
                        Preceding = new Failure(
                            FailureKind.Dao,
                            0,
                            "ODBC.Workspace",
                            "[Microsoft][ODBC Driver Manager] Data source name not found and no default driver specified",
                            "",
                            0),
                    });
                }
                switch (TryParseOpenConnectPassword(connect, out password))
                {
                    case OpenConnectParseResult.Ok:
                        break;
                    case OpenConnectParseResult.InvalidPassword:
                        // r-def-cat-txn/enc-password-ladder-accdb (189afe2bcf.a1 #149/#161),
                        // r-def-cat-txn/enc-password-ladder-mdb (604ea7bc93.a1 #149/#161):
                        // ;pwd= longer than 20 chars fails 3031 ("Not a valid password.", DAO.Workspace, no IErrorInfo) even on an unencrypted file.
                        return Fail(3031, "Not a valid password.");
                    case OpenConnectParseResult.InvalidArgument:
                        // r-def-cat-txn/enc-password-ladder-accdb (189afe2bcf.a1 #329/#341),
                        // r-def-cat-txn/enc-password-ladder-mdb (604ea7bc93.a1 #329/#341):
                        // ;pwd=semi;colon (token without '=' after PWD) fails 3001 ("Invalid argument.", DAO.Workspace, no IErrorInfo).
                        return Fail(3001, DaoErrors.InvalidArgument);
                    default:
                        return CallResult.Fail(Failure.NotImplemented("OpenDatabase with a Connect string"));
                }
            }
        }
        CallResult result = DatabaseObject.Open(this, name, exclusive, effectiveReadOnly, password, out DatabaseObject? database);
        if (database is not null)
        {
            _databases.Add(database);
            result = Object(database);
            database.Release(); // the result holds it; the Workspace keeps it in its list until Close
        }
        return result;
    }

    private enum OpenConnectParseResult : byte
    {
        Ok,
        InvalidPassword,
        InvalidArgument,
        NotModelled,
    }

    private static OpenConnectParseResult TryParseOpenConnectPassword(string? connect, out string? password)
    {
        password = null;
        if (connect is null)
        {
            return OpenConnectParseResult.NotModelled;
        }
        if (connect.Length == 0)
        {
            return OpenConnectParseResult.Ok;
        }
        if (connect[0] != ';')
        {
            return OpenConnectParseResult.NotModelled;
        }
        bool sawPwd = false;
        bool overlongPwd = false;
        bool sawBareAfterPwd = false;
        foreach (string rawToken in connect.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            if (string.IsNullOrWhiteSpace(rawToken))
            {
                return OpenConnectParseResult.NotModelled;
            }
            int eq = rawToken.IndexOf('=');
            if (eq <= 0)
            {
                if (!sawPwd)
                {
                    return OpenConnectParseResult.NotModelled;
                }
                sawBareAfterPwd = true;
                continue;
            }
            string key = rawToken[..eq].Trim();
            if (key.Equals("CalcDbLargeFile", StringComparison.OrdinalIgnoreCase))
            {
                // A-04 §3.1: accept and strip ;CalcDbLargeFile=1|0 cleanly on OpenDatabase Connect strings.
                string largeVal = rawToken[(eq + 1)..].Trim();
                if (largeVal is not ("0" or "1"))
                {
                    return OpenConnectParseResult.InvalidArgument;
                }
                continue;
            }
            if (!key.Equals("PWD", StringComparison.OrdinalIgnoreCase) || sawPwd)
            {
                return OpenConnectParseResult.NotModelled;
            }
            string value = rawToken[(eq + 1)..];
            sawPwd = true;
            if (value.Length > DatabaseProtection.MaxPasswordLength)
            {
                overlongPwd = true;
            }
            else
            {
                password = value;
            }
        }
        if (overlongPwd && sawBareAfterPwd)
        {
            return OpenConnectParseResult.NotModelled;
        }
        if (overlongPwd)
        {
            return OpenConnectParseResult.InvalidPassword;
        }
        if (sawBareAfterPwd)
        {
            password = null;
            return OpenConnectParseResult.InvalidArgument;
        }
        return OpenConnectParseResult.Ok;
    }

    /// <summary>
    /// CreateDatabase(Name, Locale/Connect, Option): the shared operation of DBEngine and Workspace (source
    /// DAO.Workspace; R-CAT-1 CAT-NEW, R-DAO-1 DAO-CREATE, R-LOCK-1 EX-CREATE, W-07/new-database-image).
    /// Supports ACCDB 2007 (<c>dbVersion120 = 128</c> or omitted) with <c>dbLangGeneral</c> (<c>;LANGID=0x0409</c>,
    /// optional <c>CP=1252</c>, optional <c>COUNTRY=0</c>) and Jet 4 MDB (<c>dbVersion40 = 64</c>, <c>VT_I4</c> only;
    /// <c>r-q38-mdb-new-image</c>, <c>r-fmt-1/create-mdb-empty</c>, <c>r-cat-1/create-mdb-empty</c>,
    /// <c>r-cat-1/create-accdb-ext-v40</c>) with the two recorded locale spellings
    /// (<c>;LANGID=0x0409;CP=1252;COUNTRY=0</c> and <c>;LANGID=0x0409</c>). Recorded ACE errors return ACE's exact
    /// error numbers and texts; valid-in-ACE-but-out-of-stretch forms return named <c>NotModelled</c> refusals.
    /// </summary>
    public CallResult CreateDatabase(ReadOnlySpan<nint> args)
    {
        // R-CAT-1 CAT-NEW (r-cat-1/create-accdb-in-transaction): 3246, no file created.
        if (Transactions.Depth > 0)
        {
            return Fail(3246, DaoErrors.NotSupportedInTransactions);
        }

        string? name = args.Length > 0 ? ReadBstrOrEmpty(args[0]) : null;
        if (name is null)
        {
            return CallResult.Fail(Failure.NotImplemented("CreateDatabase with a non-text Name argument"));
        }

        string? locale = args.Length > 1 ? ReadBstrOrEmpty(args[1]) : null;
        if (locale is null)
        {
            return CallResult.Fail(Failure.NotImplemented("CreateDatabase with a non-text Locale argument"));
        }

        if (ValidateCreateLocale(locale, out TextSortOrder sortOrder, out int? parsedCodePage, out int? parsedCountry, out bool hasCountry, out bool hasUnparsedCp, out bool hasUnparsedCountry, out string? password, out bool? largeFileMode) is { } localeFailure)
        {
            return localeFailure;
        }

        if (ValidateCreateOption(args.Length > 2 ? args[2] : 0, out FileFormat format, out bool encryptJet4) is { } optionFailure)
        {
            return optionFailure;
        }

        if (format == FileFormat.Jet4 && largeFileMode == true)
        {
            // A-04 §§1.2, 3.1, 3.2: Jet 4 MDB (dbVersion40 / Option 64 / 66 / 192) refuses ;CalcDbLargeFile=1 with DAO 3001.
            return Fail(3001, DaoErrors.InvalidArgument);
        }

        bool hasCodePage = parsedCodePage is not null;

        // Jet 4 MDB General is recorded with ';LANGID=0x0409;CP=1252;COUNTRY=0' and ';LANGID=0x0409'
        // (r-q38-mdb-new-image); partial spellings such as ';LANGID=0x0409;CP=1252' stay refused for Jet 4 MDB.
        // Non-General Jet 4 MDB locales are recorded with full ';LANGID=0x....;CP=...;COUNTRY=0' for 0x040A, 0x041D,
        // 0x0407 (r-q51, r-q53), 0x0809 (CP=1252), 0x0427 (CP=1257; r-q62-ready-gate/create-locale-remaining-and-lu-accdb),
        // 0x0C0A, 0x0410, 0x040E (CP=1250), 0x0405 (CP=1250), 0x0406, 0x040F, 0x0413, 0x040C
        // (evidence/r-q96-ready-gate/r-sort-3-bulk-insert-packing-and-mdb-sort-orders-kept-pages c313cd5030.a1),
        // and 0x040B (CP=1252), 0x0424 (CP=1250), 0x040D (CP=1255), 0x0401 (CP=1256), 0x041E (CP=874),
        // 0x0804 (CP=936), 0x0412 (CP=949), 0xFFFF (CP=1252 -> page 0 CP=0; evidence/r-q101-ready-gate/sort-remaining-locales-and-collations-accdb-mdb 6c8cade405.a1).
        // ACCDB (dbVersion120 and dbVersion140): Option=256 resolves to Ace2010 only for General (0x0409) and stays
        // Ace2007 ("12.0") for explicit non-General locales (NewDatabaseRequest.ResolveOption256Format, 3cdb3850c2.a1).
        bool requestedOption256 = format == FileFormat.Ace2010;
        if (hasUnparsedCp || hasUnparsedCountry)
        {
            // evidence/r-q101-ready-gate/sort-remaining-locales-and-collations-accdb-mdb (6c8cade405.a1 calls 20, 24):
            // only ';LANGID=0x0409;CP=BAD;COUNTRY=0' and ';LANGID=0x0409;CP=1252;COUNTRY=BAD' with Option=128/omitted are recorded.
            bool recordedUnparsedShape = format == FileFormat.Ace2007
                && !requestedOption256
                && sortOrder == NewDatabaseRequest.GeneralLegacySort
                && ((hasUnparsedCp && !hasUnparsedCountry && parsedCountry == 0)
                    || (hasUnparsedCountry && !hasUnparsedCp && parsedCodePage == NewDatabaseRequest.WesternCodePage));
            if (!recordedUnparsedShape)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.CreateLocale",
                    $"CreateDatabase with unparsed CP or COUNTRY in locale '{locale}': only ACCDB Option=128 ';LANGID=0x0409;CP=BAD;COUNTRY=0' and ';LANGID=0x0409;CP=1252;COUNTRY=BAD' are recorded"));
            }
        }
        if (sortOrder == NewDatabaseRequest.InvalidLocaleSort && requestedOption256)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.CreateLocale",
                $"CreateDatabase with invalid-locale sentinel 0xFFFF and Option=256 ('{locale}') is not recorded"));
        }
        if (sortOrder == NewDatabaseRequest.UnsupportedLang9999Sort)
        {
            // evidence/r-q109-ready-gate/sort-memo-indexing-and-collation-corners-accdb-mdb (88d96758fb.a1 call 6) &
            // evidence/r-q101-ready-gate/sort-remaining-locales-and-collations-accdb-mdb (6c8cade405.a1 call 31):
            // only exact ';LANGID=0x9999;CP=1252;COUNTRY=0' with explicit VT_I4 Option=128 on ACCDB 2007 is recorded.
            bool isExplicitI4Option128 = args.Length > 2
                && args[2] != 0
                && (VarType)Args.Cell(args[2])->Vt == VarType.I4
                && (int)Args.Cell(args[2])->Int64 == 128;
            if (format != FileFormat.Ace2007
                || requestedOption256
                || !isExplicitI4Option128
                || !string.Equals(locale, ";LANGID=0x9999;CP=1252;COUNTRY=0", StringComparison.Ordinal)
                || password is not null
                || encryptJet4)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.CreateLocale",
                    $"CreateDatabase with unsupported-OS sentinel locale '{locale}': only ACCDB 2007 exact ';LANGID=0x9999;CP=1252;COUNTRY=0' with explicit VT_I4 Option=128 without password is recorded"));
            }
        }
        if (sortOrder == NewDatabaseRequest.GermanPhonebookSort
            && (requestedOption256 || !hasCodePage || !hasCountry || parsedCodePage != 1252 || parsedCountry != 0))
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.CreateLocale",
                $"CreateDatabase with German Phonebook locale '{locale}': only ';LANGID=0x00010407;CP=1252;COUNTRY=0' with Option=128/omitted is recorded"));
        }
        if ((sortOrder == NewDatabaseRequest.SpanishModernSort || sortOrder == NewDatabaseRequest.ItalianSort)
            && (requestedOption256 || !hasCodePage || !hasCountry || parsedCodePage != 1252 || parsedCountry != 0))
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.CreateLocale",
                $"CreateDatabase with locale '{locale}': only full ';LANGID=0x...;CP=1252;COUNTRY=0' with Option=128/omitted or Option=64 is recorded"));
        }
        bool isQ101RemainingLocale = sortOrder == NewDatabaseRequest.SlovenianSort
            || sortOrder == NewDatabaseRequest.HebrewSort
            || sortOrder == NewDatabaseRequest.ArabicSort
            || sortOrder == NewDatabaseRequest.ThaiSort
            || sortOrder == NewDatabaseRequest.ChineseSimplifiedSort
            || sortOrder == NewDatabaseRequest.KoreanSort;
        if (isQ101RemainingLocale
            && (requestedOption256
                || !hasCodePage
                || !hasCountry
                || parsedCountry != 0
                || !NewDatabaseRequest.TryGetNativeCodePage(sortOrder, out ushort q101NativeCp)
                || parsedCodePage != q101NativeCp))
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.CreateLocale",
                $"CreateDatabase with locale '{locale}': only full ';LANGID=0x...;CP=...;COUNTRY=0' with native CP and Option=128/omitted or Option=64 is recorded"));
        }
        if (requestedOption256 && (!hasCodePage || !hasCountry))
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.CreateLocale",
                $"CreateDatabase with ACE 2010 (option 256) locale '{locale}': partial locale spellings with Option=256 are not recorded"));
        }
        if (format == FileFormat.Ace2010)
        {
            format = NewDatabaseRequest.ResolveOption256Format(sortOrder);
        }
        if (format == FileFormat.Jet4)
        {
            bool mdbSupported = NewDatabaseRequest.TryGetNativeCodePage(sortOrder, out ushort mdbCp)
                && NewDatabaseRequest.IsSupportedCreateRequest(FileFormat.Jet4, sortOrder, mdbCp)
                && (sortOrder == NewDatabaseRequest.GeneralLegacySort
                    ? hasCodePage == hasCountry
                        && (parsedCodePage is null || parsedCodePage == mdbCp)
                        && (parsedCountry is null || parsedCountry == 0)
                    : sortOrder == NewDatabaseRequest.InvalidLocaleSort
                        ? hasCodePage && hasCountry && parsedCodePage == NewDatabaseRequest.WesternCodePage && parsedCountry == 0
                        : hasCodePage && hasCountry && parsedCodePage == mdbCp && parsedCountry == 0);
            if (!mdbSupported)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.CreateLocale",
                    $"CreateDatabase with Jet 4 MDB locale '{locale}': only recorded locales (0x0409 full or ';LANGID=0x0409', and recorded non-General MDB locales with full native CP and COUNTRY=0) are implemented"));
            }
        }

        NewDatabaseRequest request = format switch
        {
            FileFormat.Jet4 => NewDatabaseRequest.Jet4Mdb(
                sortOrder,
                NewDatabaseRequest.TryGetNativeCodePage(sortOrder, out ushort jet4Cp) ? jet4Cp : NewDatabaseRequest.WesternCodePage),
            FileFormat.Ace2010 => NewDatabaseRequest.Accdb2010(),
            _ => NewDatabaseRequest.Accdb(sortOrder),
        };
        if (password is not null || encryptJet4 || largeFileMode == true)
        {
            request = request with
            {
                Password = password,
                EncryptJet4 = encryptJet4,
                LargeFileMode = largeFileMode == true,
            };
        }
        CallResult result = DatabaseObject.Create(this, name, request, out DatabaseObject? database);
        if (database is not null)
        {
            _databases.Add(database);
            result = Object(database);
            database.Release(); // the result holds it; the Workspace keeps it in its list until Close
        }
        return result;
    }

    private static string? ReadBstrOrEmpty(nint arg)
    {
        if (Args.Text(arg) is { } text)
        {
            return text;
        }
        return arg != 0 && Args.TypeOf(arg) == VarType.Bstr ? "" : null;
    }

    private CallResult? ValidateCreateLocale(string locale, out TextSortOrder sortOrder, out int? codePage, out int? parsedCountry, out bool hasCountry, out bool hasUnparsedCp, out bool hasUnparsedCountry, out string? password, out bool? largeFileMode)
    {
        sortOrder = NewDatabaseRequest.GeneralLegacySort;
        codePage = null;
        parsedCountry = null;
        hasCountry = false;
        hasUnparsedCp = false;
        hasUnparsedCountry = false;
        password = null;
        largeFileMode = null;

        // r-sort-3/create-locale-spellings: "" -> 3001, missing leading ';' -> 3170.
        // r-q62-ready-gate/create-locale-remaining-and-lu-accdb (3cdb3850c2.a1): bare ';' -> 3424,
        // consecutive ';;' or empty middle token -> 3001 (while a single trailing ';' after parameters is valid),
        // unparsed LANGID -> 3001, unknown keys (FOO=bar) / arbitrary numeric CP / COUNTRY=1 accepted cleanly,
        // decimal LANGID (1033) & 0xFFFF supported.
        // evidence/r-q101-ready-gate/sort-remaining-locales-and-collations-accdb-mdb (6c8cade405.a1 calls 20-30):
        // ';BOGUS=1' (no LANGID/CP/COUNTRY/PWD) -> 3424; ';LANGID=0x0409;CP=BAD;COUNTRY=0' & 'COUNTRY=BAD' -> succeeds (1033).
        if (locale.Length == 0)
        {
            return Fail(3001, DaoErrors.InvalidArgument);
        }
        if (locale[0] != ';')
        {
            return Fail(3170, DaoErrors.CouldNotFindInstallableIsam);
        }
        if (locale.AsSpan(1).Trim().IsEmpty)
        {
            return Fail(3424, DaoErrors.InvalidLocale);
        }

        int? langId = null;
        int? country = null;
        bool sawCountryKey = false;

        ReadOnlySpan<char> trimmedTail = locale.AsSpan(1).TrimEnd();
        string body = trimmedTail.EndsWith(";", StringComparison.Ordinal)
            ? trimmedTail[..^1].ToString()
            : trimmedTail.ToString();
        foreach (string rawToken in body.Split(';'))
        {
            string token = rawToken.Trim();
            if (token.Length == 0)
            {
                return Fail(3001, DaoErrors.InvalidArgument);
            }
            int eq = token.IndexOf('=');
            if (eq <= 0)
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.CreateLocale", $"CreateDatabase with unrecognized locale token '{token}'"));
            }
            string key = token[..eq].Trim();
            string value = token[(eq + 1)..].Trim();
            if (key.Equals("PWD", StringComparison.OrdinalIgnoreCase))
            {
                string rawPwd = token[(eq + 1)..];
                if (!DatabaseProtection.IsValidNewPassword(rawPwd))
                {
                    return Fail(3031, "Not a valid password.");
                }
                password = rawPwd;
                continue;
            }
            if (key.Equals("CalcDbLargeFile", StringComparison.OrdinalIgnoreCase))
            {
                // A-04 §§3.1, 3.2; evidence/r-large-1/lfm-opts-accdb 62acdb5b77.a1;
                // evidence/r-large-1-supplement/lfm-opts-create-matrix-accdb 2c8268e005.a1:
                // must accompany a valid LANGID (standalone ;CalcDbLargeFile=1|0 falls through to DAO 3424);
                // duplicate/conflicting 0/1 tokens use last-wins; invalid values fail DAO 3001.
                if (value == "1")
                {
                    largeFileMode = true;
                }
                else if (value == "0")
                {
                    largeFileMode = false;
                }
                else
                {
                    return Fail(3001, DaoErrors.InvalidArgument);
                }
                continue;
            }
            if (key.Equals("LANGID", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryParseLocaleNumber(value, out int parsed))
                {
                    return Fail(3001, DaoErrors.InvalidArgument);
                }
                langId = parsed;
            }
            else if (key.Equals("CP", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryParseLocaleNumber(value, out int parsed))
                {
                    hasUnparsedCp = true;
                }
                else
                {
                    codePage = parsed;
                }
            }
            else if (key.Equals("COUNTRY", StringComparison.OrdinalIgnoreCase))
            {
                sawCountryKey = true;
                if (!TryParseLocaleNumber(value, out int parsed))
                {
                    hasUnparsedCountry = true;
                }
                else
                {
                    country = parsed;
                }
            }
        }

        if (langId is null && password is null && codePage is null && !sawCountryKey && !hasUnparsedCp && !hasUnparsedCountry)
        {
            // evidence/r-q101-ready-gate/sort-remaining-locales-and-collations-accdb-mdb (6c8cade405.a1 call 28):
            // ';BOGUS=1' (no LANGID) fails DAO 3424 ("Cannot create database because the locale is invalid.").
            return Fail(3424, DaoErrors.InvalidLocale);
        }
        if (langId == 0)
        {
            // r-sort-3/create-locale-spellings: ;LANGID=0x0000;CP=1252;COUNTRY=0 -> 3228.
            return Fail(3228, DaoErrors.CollatingSequenceNotSupported);
        }
        TextSortOrder? matched = langId switch
        {
            0x0409 => NewDatabaseRequest.GeneralLegacySort,
            0x0809 => NewDatabaseRequest.UkEnglishSort,            // r-q62-ready-gate/create-locale-remaining-and-lu-accdb
            0x040A => NewDatabaseRequest.SpanishSort,              // r-q51-codecs-props-compact/locale-create-spanish-*
            0x0C0A => NewDatabaseRequest.SpanishModernSort,        // evidence/r-q96-ready-gate/r-sort-3-bulk-insert-packing-and-mdb-sort-orders-kept-pages (c313cd5030.a1)
            0x041D => NewDatabaseRequest.SwedishSort,              // r-q53-conv-abspos-subq-loc/createdb-swedish-041d-*
            0x0407 => NewDatabaseRequest.GermanSort,               // r-q53-conv-abspos-subq-loc/createdb-german-0407-*
            0x00010407 => NewDatabaseRequest.GermanPhonebookSort,  // evidence/r-q96-ready-gate/r-sort-3-bulk-insert-packing-and-mdb-sort-orders-kept-pages (c313cd5030.a1)
            0x0405 => NewDatabaseRequest.CzechSort,                // r-q60-ready-gate/locale-v256-and-extra-locales-accdb
            0x0406 => NewDatabaseRequest.DanishSort,               // r-q60-ready-gate/locale-v256-and-extra-locales-accdb
            0x0408 => NewDatabaseRequest.GreekSort,                // r-q60-ready-gate/locale-v256-and-extra-locales-accdb
            0x0410 => NewDatabaseRequest.ItalianSort,              // evidence/r-q96-ready-gate/r-sort-3-bulk-insert-packing-and-mdb-sort-orders-kept-pages (c313cd5030.a1)
            0x0411 => NewDatabaseRequest.JapaneseSort,             // r-q60-ready-gate/locale-v256-and-extra-locales-accdb
            0x0419 => NewDatabaseRequest.RussianSort,              // r-q60-ready-gate/locale-v256-and-extra-locales-accdb
            0x041F => NewDatabaseRequest.TurkishSort,              // r-q60-ready-gate/locale-v256-and-extra-locales-accdb
            0x0427 => NewDatabaseRequest.LithuanianSort,           // r-q60-ready-gate, r-q62-ready-gate
            0x0425 => NewDatabaseRequest.EstonianSort,             // r-q62-ready-gate/create-locale-remaining-and-lu-accdb
            0x0426 => NewDatabaseRequest.LatvianSort,              // r-q62-ready-gate/create-locale-remaining-and-lu-accdb
            0x0414 => NewDatabaseRequest.NorwegianSort,            // r-q62-ready-gate/create-locale-remaining-and-lu-accdb
            0x040B => NewDatabaseRequest.FinnishSort,              // r-q62-ready-gate, r-q101-ready-gate (6c8cade405.a1)
            0x040F => NewDatabaseRequest.IcelandicSort,            // r-q62-ready-gate/create-locale-remaining-and-lu-accdb
            0x0415 => NewDatabaseRequest.PolishSort,               // r-q62-ready-gate/create-locale-remaining-and-lu-accdb
            0x040E => NewDatabaseRequest.HungarianSort,            // r-q62-ready-gate/create-locale-remaining-and-lu-accdb
            0x040C => NewDatabaseRequest.FrenchSort,               // r-q62-ready-gate/create-locale-remaining-and-lu-accdb
            0x0413 => NewDatabaseRequest.DutchSort,                // r-q62-ready-gate/create-locale-remaining-and-lu-accdb
            0x0424 => NewDatabaseRequest.SlovenianSort,            // evidence/r-q101-ready-gate/sort-remaining-locales-and-collations-accdb-mdb (6c8cade405.a1)
            0x040D => NewDatabaseRequest.HebrewSort,               // evidence/r-q101-ready-gate/sort-remaining-locales-and-collations-accdb-mdb (6c8cade405.a1)
            0x0401 => NewDatabaseRequest.ArabicSort,               // evidence/r-q101-ready-gate/sort-remaining-locales-and-collations-accdb-mdb (6c8cade405.a1)
            0x041E => NewDatabaseRequest.ThaiSort,                 // evidence/r-q101-ready-gate/sort-remaining-locales-and-collations-accdb-mdb (6c8cade405.a1)
            0x0804 => NewDatabaseRequest.ChineseSimplifiedSort,    // evidence/r-q101-ready-gate/sort-remaining-locales-and-collations-accdb-mdb (6c8cade405.a1)
            0x0412 => NewDatabaseRequest.KoreanSort,               // evidence/r-q101-ready-gate/sort-remaining-locales-and-collations-accdb-mdb (6c8cade405.a1)
            0xFFFF => NewDatabaseRequest.InvalidLocaleSort,        // r-q62-ready-gate (bad-ffff-cp1), r-q101-ready-gate (6c8cade405.a1 calls 4-19)
            0x9999 => NewDatabaseRequest.UnsupportedLang9999Sort,  // evidence/r-q109-ready-gate/sort-memo-indexing-and-collation-corners-accdb-mdb (88d96758fb.a1 calls 6-15), evidence/r-q101-ready-gate/sort-remaining-locales-and-collations-accdb-mdb (6c8cade405.a1 calls 31-33)
            _ => null,
        };
        if (matched is { } resolved)
        {
            sortOrder = resolved;
            parsedCountry = country;
            hasCountry = country is not null || sawCountryKey;
            return null;
        }
        return CallResult.Fail(Failure.NotModelled("NotModelled.CreateLocale", $"CreateDatabase with locale '{locale}': unrecorded LANGID/CP/COUNTRY combination"));
    }

    internal static bool TryParseLocaleNumber(string value, out int number)
    {
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return int.TryParse(value.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out number);
        }
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out number);
    }

    private CallResult? ValidateCreateOption(nint optionArg, out FileFormat format, out bool encryptJet4)
    {
        format = FileFormat.Ace2007;
        encryptJet4 = false;
        if (optionArg == 0)
        {
            return null; // Omitted or Missing -> dbVersion120 (Ace2007)
        }
        VarType rawVt = (VarType)Args.Cell(optionArg)->Vt;
        if ((rawVt & VarType.ByRef) != 0)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.CreateDatabaseArgumentType",
                $"CreateDatabase Option with {rawVt} argument (ByRef Option is not recorded)"));
        }
        VarType vt = rawVt;
        if (vt == VarType.Empty)
        {
            return null; // r-wire/opt-createdatabase (o2): VT_EMPTY -> default dbVersion120 (Ace2007)
        }
        if (vt == VarType.Null)
        {
            return Fail(3421, DaoErrors.ConversionError); // r-wire/opt-createdatabase (o3): VT_NULL -> 3421 DAO.Workspace
        }
        int? option = Args.Int32(optionArg, omitted: 128);
        switch (option)
        {
            case 128:
                format = FileFormat.Ace2007;
                return null; // dbVersion120 (Ace2007)
            case 256 when vt == VarType.I4:
                format = FileFormat.Ace2010;
                return null; // dbVersion140 (ACE 2010; r-q60-ready-gate/locale-v256-and-extra-locales-accdb)
            case 256:
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.CreateDatabaseArgumentType",
                    $"CreateDatabase Option 256 with {vt} argument (only VT_I4 256 is recorded for ACCDB 2010)"));
            case 64 when vt == VarType.I4:
                format = FileFormat.Jet4;
                return null; // dbVersion40 (Jet 4 MDB; r-q38-mdb-new-image)
            case 66 when vt == VarType.I4:
                format = FileFormat.Jet4;
                encryptJet4 = true;
                return null; // dbVersion40 | dbEncrypt (a68320f3ea.a1 call 48)
            case 64 or 66:
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.CreateDatabaseArgumentType",
                    $"CreateDatabase Option {option.Value} with {vt} argument (only VT_I4 {option.Value} is recorded for Jet 4 MDB)"));
            case 32:
                // r-cat-1/create-mdb-version30 (#4), r-sort-3/create-version-32 (#4, #8[0].0):
                // dbVersion30 (32) fails 3170 (0x800A0C62, DAO.Workspace) without creating a file.
                return Fail(3170, DaoErrors.CouldNotFindInstallableIsam);
            case 2:
                return Fail(3001, DaoErrors.InvalidArgument); // r-q-cat-txn-lock/cat-new-argument-forms: dbEncrypt alone -> 3001
            case 130 when vt == VarType.I4:
                // r-enc-link/create-enc-accdb-enc call 4: dbVersion120 | dbEncrypt (130) fails DAO 3001 from DAO.Workspace without creating a file.
                return Fail(3001, DaoErrors.InvalidArgument);
            case 192 when vt == VarType.I4:
                format = FileFormat.Jet4;
                return null; // dbVersion40 | dbVersion120 -> Jet 4.0 (r-q-cat-txn-lock/cat-new-argument-forms call 73)
            case 192:
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.CreateDatabaseArgumentType",
                    $"CreateDatabase Option 192 with {vt} argument (only VT_I4 192 is recorded for Jet 4.0)"));
            case null:
                return CallResult.Fail(Failure.NotModelled("NotModelled.CreateOption", "CreateDatabase with a non-integer Option argument"));
            default:
                if ((option.Value & ~0x1FF) != 0)
                {
                    // r-dao-1-err-1/create-workspace-route call 36: unknown option flags (e.g. 12345) fail 3001 from DAO.Workspace.
                    return Fail(3001, DaoErrors.InvalidArgument);
                }
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.CreateOption",
                    $"CreateDatabase option {option}: only dbVersion40 (64), dbVersion120 (128 or omitted), and dbVersion140 (256) are implemented"));
        }
    }

    /// <summary>
    /// CreateUser([Name], [PID], [Password]) (r-dao-1-err-1/sec-default-admin-accdb, -mdb call 12):
    /// returns an unappended <see cref="UserObject"/> without altering files or <c>Workspace.Users</c>.
    /// </summary>
    private CallResult CreateUser(nint nameArg, nint pidArg, nint passwordArg)
    {
        static bool TryOptionalText(nint arg, out string text)
        {
            text = "";
            if (arg == 0)
            {
                return true;
            }
            NativeVariant* cell = Args.Cell(arg);
            if (TypedCall.IsMissing(cell) || ((VarType)cell->Vt & ~VarType.ByRef) == VarType.Empty)
            {
                return true;
            }
            if (Args.Text(arg) is not { } read)
            {
                return false;
            }
            text = read;
            return true;
        }
        if (!TryOptionalText(nameArg, out string name)
            || !TryOptionalText(pidArg, out _)
            || !TryOptionalText(passwordArg, out _))
        {
            return CallResult.Fail(Failure.NotImplemented("Workspace.CreateUser with a non-string argument"));
        }
        var user = new UserObject(Engine, name);
        CallResult result = Object(user);
        user.Release();
        return result;
    }

    internal void TrackClosedTransactionSession(ComDatabaseSession session, PooledFileSession? heldPooled = null, bool isOwnWriter = false)
    {
        for (int i = 0; i < _closedTransactionSessions.Count; i++)
        {
            ClosedTransactionSession existing = _closedTransactionSessions[i];
            if (ReferenceEquals(existing.Session, session))
            {
                if (heldPooled is not null)
                {
                    existing.HeldPooled ??= heldPooled;
                    existing.DeferredHolders++;
                    if (isOwnWriter)
                    {
                        existing.DeferredOwnWriters++;
                    }
                }
                return;
            }
        }
        _closedTransactionSessions.Add(new ClosedTransactionSession(session, heldPooled, isOwnWriter));
    }

    private void SettleClosedTransactionSessions()
    {
        for (int i = _closedTransactionSessions.Count - 1; i >= 0; i--)
        {
            ClosedTransactionSession entry = _closedTransactionSessions[i];
            ComDatabaseSession session = entry.Session;
            if (session.Closed)
            {
                _closedTransactionSessions.RemoveAt(i);
                continue;
            }
            if (Transactions.HasParticipant(session.Cache) || Transactions.HasPendingRollbackGuard(session.Cache))
            {
                continue;
            }
            _closedTransactionSessions.RemoveAt(i);
            bool stillHeld = _databases.Any(d => !d.Closed && d.HoldsSessionCache(session.Cache));
            if (entry.HeldPooled is { } heldPooled && entry.DeferredHolders > 0)
            {
                if (!stillHeld)
                {
                    session.NotifyTransactionSettled(Transactions.Locker);
                }
                int remainingHolders = entry.DeferredHolders;
                int remainingWriters = entry.DeferredOwnWriters;
                for (int r = 0; r < remainingHolders; r++)
                {
                    bool releaseAsWriter = remainingWriters > 0;
                    if (releaseAsWriter)
                    {
                        remainingWriters--;
                    }
                    bool stillMore = stillHeld || (r + 1) < remainingHolders;
                    DatabaseObject.ReleaseDeferredPooledSession(heldPooled, releaseAsWriter, Transactions, stillMore);
                }
            }
            else if (!stillHeld)
            {
                session.NotifyTransactionSettled(Transactions.Locker);
                session.FileCoordinator?.UnregisterLocker(Transactions.Locker);
            }
        }
    }

    public void Forget(DatabaseObject database)
    {
        _databases.Remove(database);
        if (ReferenceEquals(_lastIdentityDatabase, database))
        {
            _lastIdentityDatabase = null;
            _lastIdentityDatabaseClosed = true;
            _lastIdentityClosedSequence = Engine.NextSequence();
        }
        if (ReferenceEquals(_lastDmlDatabase, database))
        {
            _lastDmlDatabase = null;
            _lastDmlDatabaseClosed = true;
            _lastDmlClosedSequence = Engine.NextSequence();
        }
    }

    /// <summary>Close: its Databases close; an appended Workspace leaves Workspaces and is invalid; the default one stays (DAO-BOOT, CAT-V).</summary>
    private CallResult Close()
    {
        // Close with open levels rolls every level back and returns without error (TXN-CLOSE, workspace-close-depth-1 and -3).
        Transactions.Close();
        ResetTxnLockState();
        SettleClosedTransactionSessions();
        foreach (DatabaseObject d in _databases.ToArray())
        {
            d.Run(DaoTypes.Database.Member("Close", InvokeKind.Method), []);
        }
        if (!_isDefault)
        {
            _closed = true;
            Engine.Appended.RemoveAll(w => ReferenceEquals(w, this));
        }
        return CallResult.Nothing;
    }

    /// <summary>Releasing a Workspace without Close also rolls back (TXN-CLOSE, wsrelease-no-close-depth-1).</summary>
    protected override void OnFinalRelease()
    {
        MarkFinalReleased();
        Engine.Appended.RemoveAll(w => ReferenceEquals(w, this)); // it leaves Workspaces (ENGINE-IDENTITY)
        Transactions.Close();
        ResetTxnLockState();
        SettleClosedTransactionSessions();
        Engine.Changes.Remove(Transactions);
        _databasesCollection?.Release();
        _users?.Release();
        _groups?.Release();
        _properties?.DetachOwner();
        _properties?.Release();
        _properties = null;
    }
}

/// <summary>
/// Workspaces: the default session, then the appended ones (DAO-BOOT: a duplicate name appends and Item(name) returns
/// the first; an empty name gives 3271 at Append, r-dao-1-err-1/boot-createworkspace).
/// </summary>
internal sealed unsafe class WorkspacesObject : DaoObject, IDaoEnumerableCollection
{
    private static readonly InterfaceDecl Decl = DaoTypes.Workspaces;
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Count", (self, args) => Int16(1 + ((WorkspacesObject)self).Engine.Appended.Count))
        .Get("Item", (self, args) => ((WorkspacesObject)self).Item(args))
        .Method("_NewEnum", (self, args) => NewEnumResult((WorkspacesObject)self))
        .Method("Append", (self, args) => ((WorkspacesObject)self).Append(args[0]))
        .Method("Delete", (self, args) => ((WorkspacesObject)self).Fail(3273, DaoErrors.MethodNotApplicable))
        .Method("Refresh", (self, args) => CallResult.Nothing);

    public WorkspacesObject(EngineState engine) : base(Decl, Vtable, engine, "DAO.Workspaces")
    {
        _ = engine.DefaultWorkspace; // reading Workspaces touches the default session (DAO-BOOT)
    }

    protected override OperationTable Table => Operations;

    private WorkspaceObject[] Members => [Engine.DefaultWorkspace, .. Engine.Appended];

    bool IDaoEnumerableCollection.IsEnumInvalid => false;
    string IDaoEnumerableCollection.EnumClosedSource => Source;
    int IDaoEnumerableCollection.EnumCount => 1 + Engine.Appended.Count;
    void IDaoEnumerableCollection.AddRefCollection() => AddRef();
    void IDaoEnumerableCollection.ReleaseCollection() => Release();

    nint IDaoEnumerableCollection.EnumDispatchAt(int index)
    {
        WorkspaceObject member = index == 0 ? Engine.DefaultWorkspace : Engine.Appended[index - 1];
        nint dispatch;
        member.QueryInterface(ComIids.IDispatch, &dispatch);
        return dispatch;
    }

    internal CallResult Item(ReadOnlySpan<nint> args)
    {
        WorkspaceObject[] members = Members;
        int? found = CollectionLookup.Find(args[0], new CollectionNames([.. members.Select(w => w.Name)]), out bool objectIndex);
        if (objectIndex)
        {
            return CallResult.Fail(Failure.NotImplemented("Workspaces.Item with an object index"));
        }
        return found is int i ? Object(members[i]) : Fail(3265, DaoErrors.ItemNotFound);
    }

    private CallResult Append(nint arg)
    {
        if (Args.ObjectOf<WorkspaceObject>(arg) is not { } workspace)
        {
            if (Args.ObjectOf<DatabaseObject>(arg) is not null)
            {
                // r-dao-1b/coll-append-delete-unsupported call 32: wss.Append(db) -> 3219 from DAO.Workspaces.
                return Fail(3219, DaoErrors.InvalidOperation);
            }
            return CallResult.Fail(Failure.NotImplemented("Workspaces.Append of an argument that is not a CalcDb Workspace"));
        }
        if (workspace.Name.Length == 0)
        {
            return Fail(3271, DaoErrors.InvalidPropertyValue);
        }
        // The collection holds no reference: an appended Workspace leaves it at its last release (qualified.md R-ACT-1
        // ENGINE-IDENTITY; r-q2-wire/act-factory-dao-identity, act-typecreate-dao-identity: Count 2, then 1 after the release).
        Engine.Appended.Add(workspace);
        return CallResult.Nothing;
    }
}

/// <summary>Databases of a Workspace: its open Databases, live (DAO-CREATE; r-dao-1-err-1/boot-open-twice: Item by full path is the first).</summary>
internal sealed unsafe class DatabasesObject : DaoObject, IDaoEnumerableCollection
{
    private static readonly InterfaceDecl Decl = DaoTypes.Databases;
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Count", (self, args) => Live(self, d => Int16(d._workspace.Databases.Count)))
        .Get("Item", (self, args) => { nint index = args[0]; return Live(self, d => d.Item(index)); })
        .Method("_NewEnum", (self, args) => Live(self, d => NewEnumResult(d)))
        .Method("Refresh", (self, args) => Live(self, d => CallResult.Nothing));

    private readonly WorkspaceObject _workspace;

    public DatabasesObject(WorkspaceObject workspace) : base(Decl, Vtable, workspace.Engine, "DAO.Databases")
    {
        _workspace = workspace;
    }

    public override bool Invalid => _workspace.Invalid;

    protected override OperationTable Table => Operations;

    bool IDaoEnumerableCollection.IsEnumInvalid => Invalid;
    string IDaoEnumerableCollection.EnumClosedSource => Source;
    int IDaoEnumerableCollection.EnumCount => _workspace.Databases.Count;
    void IDaoEnumerableCollection.AddRefCollection() => AddRef();
    void IDaoEnumerableCollection.ReleaseCollection() => Release();

    nint IDaoEnumerableCollection.EnumDispatchAt(int index)
    {
        nint dispatch;
        _workspace.Databases[index].QueryInterface(ComIids.IDispatch, &dispatch);
        return dispatch;
    }

    private static CallResult Live(ComObject self, Func<DatabasesObject, CallResult> op)
    {
        var d = (DatabasesObject)self;
        return d.Invalid ? d.Fail(3420, DaoErrors.ObjectInvalid) : op(d);
    }

    private CallResult Item(nint index)
    {
        IReadOnlyList<DatabaseObject> members = _workspace.Databases;
        int? found = CollectionLookup.Find(index, new CollectionNames([.. members.Select(m => m.Name)]), out bool objectIndex);
        if (objectIndex)
        {
            return CallResult.Fail(Failure.NotImplemented("Databases.Item with an object index"));
        }
        return found is int i ? Object(members[i]) : Fail(3265, DaoErrors.ItemNotFound);
    }
}

/// <summary>Users and Groups of the default-Admin context: empty (R-DAO-1 DAO-SEC: Count 0, Item 3265).</summary>
internal sealed unsafe class EmptyCollection : DaoObject, IDaoEnumerableCollection
{
    private static readonly Dictionary<InterfaceDecl, (nint Vtable, OperationTable Operations)> Shapes = new(ReferenceEqualityComparer.Instance);

    private readonly (nint Vtable, OperationTable Operations) _shape;
    private readonly DaoObject _owner;

    public EmptyCollection(InterfaceDecl decl, string source, DaoObject owner) : this(decl, Shape(decl), source, owner)
    {
    }

    private EmptyCollection(InterfaceDecl decl, (nint Vtable, OperationTable Operations) shape, string source, DaoObject owner) : base(decl, shape.Vtable, owner.Engine, source)
    {
        _shape = shape;
        _owner = owner;
    }

    public override bool Invalid => _owner.Invalid;

    protected override OperationTable Table => _shape.Operations;

    bool IDaoEnumerableCollection.IsEnumInvalid => Invalid;
    string IDaoEnumerableCollection.EnumClosedSource => Source;
    int IDaoEnumerableCollection.EnumCount => 0;
    void IDaoEnumerableCollection.AddRefCollection() => AddRef();
    void IDaoEnumerableCollection.ReleaseCollection() => Release();
    nint IDaoEnumerableCollection.EnumDispatchAt(int index) => throw new ArgumentOutOfRangeException(nameof(index));

    private static (nint, OperationTable) Shape(InterfaceDecl decl)
    {
        lock (Shapes)
        {
            if (!Shapes.TryGetValue(decl, out (nint, OperationTable) shape))
            {
                shape = (DualEntries.Build(decl), new OperationTable(decl)
                    .Get("Count", (self, args) => Live(self, c => Int16(0)))
                    .Get("Item", (self, args) => Live(self, c => c.Fail(3265, DaoErrors.ItemNotFound)))
                    .Method("_NewEnum", (self, args) => Live(self, c => NewEnumResult(c)))
                    .Method("Refresh", (self, args) => Live(self, c => CallResult.Nothing)));
                Shapes[decl] = shape;
            }
            return shape;
        }
    }

    private static CallResult Live(ComObject self, Func<EmptyCollection, CallResult> op)
    {
        var c = (EmptyCollection)self;
        return c.Invalid ? c.Fail(3420, DaoErrors.ObjectInvalid) : op(c);
    }
}

/// <summary>An unappended User returned by Workspace.CreateUser (r-dao-1-err-1/sec-default-admin-accdb, -mdb calls 12-13).</summary>
internal sealed unsafe class UserObject : DaoObject
{
    private static readonly InterfaceDecl Decl = DaoTypes.User;
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Name", (self, args) => Text(((UserObject)self)._name));

    private readonly string _name;

    public UserObject(EngineState engine, string name) : base(Decl, Vtable, engine, "DAO.User")
    {
        _name = name;
    }

    protected override OperationTable Table => Operations;
}