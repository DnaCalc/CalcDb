using System.Diagnostics;
using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage.Linux;
using CalcDb.Storage.Windows;
using CalcDb.Values;

namespace CalcDb.Storage.Tests;

/// <summary>
/// Wave 207 Track 1 (<c>W-12/portable-companion-session</c>, <c>H-01</c>, <c>H5</c>; <c>R-LARGE-1 LFM-COUNTER-WRAP</c>
/// <c>50a4cdfd93.a1</c>) end-to-end tests covering:
/// <list type="bullet">
///   <item>Wrap-aware ACCDB commit-counter freshness math (<see cref="CommitCounterMath"/>, <see cref="Page0CommitCounters"/>)
///     across <c>0xFFFE -&gt; 0xFFFF -&gt; 0x0100 -&gt; 0x0101</c> (period 65,280, skipping <c>0x0000..0x00FF</c>).</item>
///   <item>Unified <see cref="ICompanionLockFile"/> contract and fail-closed <see cref="NativeCompanionSession"/>
///     admission (non-exclusive writable session requires live <see cref="ICompanionLockFile"/> and
///     <see cref="INativeRangeAdapter"/>).</item>
///   <item>Live two-session <see cref="NativeCompanionSession"/> ISAM/Catalog row commit + Page 0 commit-counter wrap
///     (<c>0xFFFF -&gt; 0x0100</c>) + peer detection &amp; refresh on real <c>.accdb</c> fixtures (Windows
///     <see cref="WindowsCompanionOpener"/> on Windows; Linux <see cref="PosixCompanionOpener"/> on Linux).</item>
///   <item>Live two-handle AND real two-OS-process page-write &amp; table-exclusive mutual exclusion, release,
///     holder attribution, and <c>.laccdb</c> cleanup when the last session departs.</item>
/// </list>
/// </summary>
public sealed class Wave207NativeCompanionSessionTests : IDisposable
{
    private const string AccdbT1Fixture = "486e67a3af61f4fedf267d3345b50d0b3dc6e10db7dea76bc93a2aad8fc57b32";
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    private readonly string _dir = Directory.CreateTempSubdirectory("calcdb-w207-companion-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            try
            {
                Directory.Delete(_dir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private sealed class EmptyRuleBinder : IMutationRuleBinder
    {
        public static readonly EmptyRuleBinder Instance = new();
        public IFieldDefault? BindDefault(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted) { notAdmitted = null; return null; }
        public IMutationRule? BindFieldRule(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted) { notAdmitted = null; return null; }
        public IMutationRule? BindTableRule(TableDefinition table, string text, out string? notAdmitted) { notAdmitted = null; return null; }
    }

    private sealed class PortableMockCompanionLockFile(
        string path,
        int slot,
        IPositionedFile backingFile,
        PortableNativeRangeAdapter sharedAdapter,
        string peerUser = "peeruser",
        string peerMachine = "PEER-HOST") : ICompanionLockFile
    {
        public string Path { get; } = path;
        public int Slot { get; } = slot;
        public IPositionedFile BackingFile { get; } = backingFile;
        public bool Disposed { get; private set; }

        public INativeRangeAdapter CreateRangeAdapter(string targetHandleOwner = "session", bool disposeLockFileWithAdapter = false) =>
            sharedAdapter;

        public bool TryReadSlotRecord(int s, out string? user, out string? machine)
        {
            user = peerUser;
            machine = peerMachine;
            return s >= 1 && s <= CompanionLockOffsets.MaxSlots;
        }

        public bool TryReadOtherActiveHolder(out string? user, out string? machine)
        {
            user = peerUser;
            machine = peerMachine;
            return true;
        }

        public bool TryFindTableLockHolder(ulong tableDefPage, out string? user, out string? machine)
        {
            user = peerUser;
            machine = peerMachine;
            return true;
        }

        public void Dispose() => Disposed = true;
    }

    private static byte[] LoadArtifactBytes(string sha256)
    {
        for (string? dir = AppContext.BaseDirectory; dir is not null; dir = Path.GetDirectoryName(dir))
        {
            if (File.Exists(Path.Combine(dir, "CalcDb.slnx")))
            {
                return ArtifactStore.ForRepository(dir).ReadAll(sha256);
            }
        }
        throw new InvalidOperationException("Repository root not found.");
    }

    private static CompanionOpenResult OpenPlatformCompanion(
        string dbPath,
        bool readOnly = false,
        bool exclusive = false,
        string? computerName = null,
        string? userName = null)
    {
        if (OperatingSystem.IsWindows())
        {
            return WindowsCompanionOpener.Open(dbPath, readOnly, exclusive, computerName, userName);
        }
        if (OperatingSystem.IsLinux())
        {
            return PosixCompanionOpener.Open(dbPath, readOnly, exclusive, computerName, userName);
        }
        throw new PlatformNotSupportedException("Native companion opener tests require Windows or Linux.");
    }

    private static string CompanionLockPathFor(string dbPath)
    {
        if (OperatingSystem.IsWindows())
        {
            return LockFile.PathFor(dbPath);
        }
        return PosixLockFile.PathFor(dbPath);
    }

    private static TableDefinition DecodeTable(PageCache cache, CatalogEntry entry)
    {
        TableDefSegmentView? view = TableDefSegmentView.Open(
            (uint)entry.Id,
            p => cache.Pin(p).Pin is { } pin ? Copy(pin) : null,
            D,
            8,
            out string? segErr);
        Assert.True(view is not null, segErr);
        TableDefinition? def = TableDefDecoder.Decode(view, (uint)entry.Id, D, out string? decErr);
        Assert.True(def is not null, decErr);
        return def;
    }

    private static ReadOnlyMemory<byte> Copy(PagePin pin)
    {
        using (pin)
        {
            return pin.Bytes.ToArray();
        }
    }

    private static List<(int Id, string Text)> ReadAllT1Rows(NativeCompanionSession session, TableDefinition t1)
    {
        using TableCursor? cursor = TableCursor.Open(new PageSource(session.Cache, session.Transactions), D, t1, session.PageCount, 0, out TraversalFailure? openErr);
        Assert.True(cursor is not null, openErr?.ToString());
        var rows = new List<(int Id, string Text)>();
        for (MoveOutcome step = cursor.MoveFirst(); step == MoveOutcome.Moved; step = cursor.MoveNext())
        {
            int id = (int)cursor.Read("ID").Value!.Integer;
            string text = cursor.Read("S").Value!.Text ?? string.Empty;
            rows.Add((id, text));
        }
        return rows;
    }

    private static NativeVariant I4(int value) => new() { Vt = (ushort)VarType.I4, Int64 = (uint)value };

    private static unsafe NativeVariant Bstr(string text, List<OwnedVariant> cleanup)
    {
        OwnedVariant owned = OwnedVariant.FromText(text);
        cleanup.Add(owned);
        return *owned.Pointer;
    }

    // -------------------------------------------------------------------------
    // 1. Wrap-aware ACCDB commit-counter freshness math (H5; 50a4cdfd93.a1)
    // -------------------------------------------------------------------------

    [Fact]
    public void CommitCounterMath_and_Page0CommitCounters_handle_accdb_wrap_0xFFFF_to_0x0100_without_ordering_bugs()
    {
        Assert.Equal((ushort)0x0100, CommitCounterMath.WrapEpoch);
        Assert.Equal(65_280, CommitCounterMath.WrapPeriod);

        // Linear ramp-up through 0x0000..0x0100.
        Assert.Equal((ushort)0x0001, CommitCounterMath.NextAccdb(0x0000));
        Assert.Equal((ushort)0x0100, CommitCounterMath.NextAccdb(0x00FF));
        Assert.Equal(1, CommitCounterMath.AdvanceDistance(0x0000, 0x0001));
        Assert.Equal(2, CommitCounterMath.AdvanceDistance(0x00FF, 0x0101));

        // Cyclic wrap boundary: 0xFFFE -> 0xFFFF -> 0x0100 -> 0x0101 (period 65,280).
        Assert.Equal((ushort)0xFFFF, CommitCounterMath.NextAccdb(0xFFFE));
        Assert.Equal((ushort)0x0100, CommitCounterMath.NextAccdb(0xFFFF));
        Assert.Equal((ushort)0x0101, CommitCounterMath.NextAccdb(0x0100));

        Assert.True(CommitCounterMath.HasChanged(0xFFFF, 0x0100));
        Assert.False(CommitCounterMath.HasChanged(0x0100, 0x0100));

        Assert.Equal(0, CommitCounterMath.AdvanceDistance(0xFFFF, 0xFFFF));
        Assert.Equal(1, CommitCounterMath.AdvanceDistance(0xFFFE, 0xFFFF));
        Assert.Equal(1, CommitCounterMath.AdvanceDistance(0xFFFF, 0x0100));
        Assert.Equal(2, CommitCounterMath.AdvanceDistance(0xFFFE, 0x0100));
        Assert.Equal(3, CommitCounterMath.AdvanceDistance(0xFFFE, 0x0101));
        Assert.Equal(1, CommitCounterMath.AdvanceDistance(0x0100, 0x0101));
        Assert.Equal(65_279, CommitCounterMath.AdvanceDistance(0x0100, 0xFFFF));

        // 0x0100 after 0xFFFF MUST be recognized as strictly ahead, NEVER older.
        Assert.True(CommitCounterMath.IsStrictlyAhead(0xFFFF, 0x0100));
        Assert.True(CommitCounterMath.IsStrictlyAhead(0xFFFE, 0x0101));
        Assert.False(CommitCounterMath.IsStrictlyAhead(0x0100, 0xFFFF)); // 65,279 > half-period (32,640)
        Assert.False(CommitCounterMath.IsStrictlyAhead(0x0100, 0x0100));

        // Returning to unreachable [0x0000, 0x00FF] after crossing 0x0100 reports TryAdvanceDistance=false,
        // while HasChanged still returns true so freshness invalidation never misses a replaced/reset file.
        Assert.False(CommitCounterMath.TryAdvanceDistance(0xFFFF, 0x0000, out _));
        Assert.False(CommitCounterMath.TryAdvanceDistance(0x0100, 0x00FF, out _));
        Assert.False(CommitCounterMath.TryAdvanceDistance(0x0005, 0x0002, out _));
        Assert.True(CommitCounterMath.HasChanged(0xFFFF, 0x0000));
        Assert.Throws<ArgumentOutOfRangeException>(() => CommitCounterMath.AdvanceDistance(0xFFFF, 0x0000));

        // Page0CommitCounters round-trip across all three slots (0x0E00, 0x0E02, 0x0E04).
        byte[] page0 = LoadArtifactBytes(AccdbT1Fixture)[..D.PageSize];
        D.Header.ExclusiveCommitCounter.Write(page0, 0xFFFE);
        D.Header.CommitCounter.Write(page0, 0xFFFF);
        D.Header.ReadOnlyFirstCommitCounter!.Write(page0, 0x0100);

        Page0CommitCounters before = Page0CommitCounters.Read(page0, D);
        Assert.Equal(new Page0CommitCounters(0xFFFE, 0xFFFF, 0x0100), before);

        Assert.True(DatabaseHeader.TryIncrementCommitCounter(page0, D, exclusive: false, secondarySlot: false, out string? incErr), incErr);
        Page0CommitCounters after = Page0CommitCounters.Read(page0, D);
        Assert.Equal(new Page0CommitCounters(0xFFFE, 0x0100, 0x0100), after);
        Assert.True(after.DiffersFrom(before));
        Assert.True(after.TryTotalAdvanceDistanceFrom(before, out int totalSteps));
        Assert.Equal(1, totalSteps);
    }

    // -------------------------------------------------------------------------
    // 2. Unified ICompanionLockFile fail-closed & portable session invariants
    // -------------------------------------------------------------------------

    [Fact]
    public void NativeCompanionSession_refuses_shared_writable_without_lock_file_and_enforces_locks_over_portable_adapter()
    {
        byte[] fixtureBytes = LoadArtifactBytes(AccdbT1Fixture);
        using var memFile = new MemoryDatabaseFile(fixtureBytes, D.PageSize);

        // Fail-closed: shared writable session without ICompanionLockFile MUST be refused (BUG-PEER-LOCK-ADMISSION).
        Assert.False(NativeCompanionSession.TryOpen(
            memFile,
            lockFile: null,
            readOnly: false,
            exclusive: false,
            out NativeCompanionSession? failed,
            out string? refusal,
            ownsHandles: false));
        Assert.Null(failed);
        Assert.Contains("ICompanionLockFile", refusal, StringComparison.Ordinal);

        // Exclusive writable session with lockFile: null IS admitted.
        Assert.True(NativeCompanionSession.TryOpen(
            memFile,
            lockFile: null,
            readOnly: false,
            exclusive: true,
            out NativeCompanionSession? exclSession,
            out string? exclErr,
            ownsHandles: false), exclErr);
        using (exclSession)
        {
            Assert.NotNull(exclSession);
            Assert.False(exclSession!.HasExternalLockFile);
            Assert.True(exclSession.Exclusive);
        }

        // Portable shared adapter wired through ICompanionLockFile enforces cross-locker mutual exclusion cleanly.
        var sharedAdapter = new PortableNativeRangeAdapter();
        using var lockA = new PortableMockCompanionLockFile("synthetic.laccdb", slot: 1, memFile, sharedAdapter, "userB", "HOST-B");
        using var lockB = new PortableMockCompanionLockFile("synthetic.laccdb", slot: 2, memFile, sharedAdapter, "userA", "HOST-A");

        Assert.True(NativeCompanionSession.TryOpen(memFile, lockA, readOnly: false, exclusive: false, out NativeCompanionSession? sessionA, out string? errA, locker: new LockerId(101), ownsHandles: false), errA);
        Assert.True(NativeCompanionSession.TryOpen(memFile, lockB, readOnly: false, exclusive: false, out NativeCompanionSession? sessionB, out string? errB, locker: new LockerId(102), ownsHandles: false), errB);
        using (sessionA)
        using (sessionB)
        {
            Assert.NotNull(sessionA);
            Assert.NotNull(sessionB);
            Assert.True(sessionA!.HasExternalLockFile);
            Assert.True(sessionB!.HasExternalLockFile);

            // Page write lock mutual exclusion.
            Assert.True(sessionA.TryAcquirePageWriteLock(pageNumber: 7, LockWaitPolicy.NoWait, out _, out _));
            Assert.False(sessionB.TryAcquirePageWriteLock(pageNumber: 7, LockWaitPolicy.NoWait, out string holderUser, out string holderMachine));
            Assert.Equal("userA", holderUser);
            Assert.Equal("HOST-A", holderMachine);

            sessionA.ReleasePageWriteLock(7);
            Assert.True(sessionB.TryAcquirePageWriteLock(pageNumber: 7, LockWaitPolicy.NoWait, out _, out _));
            sessionB.ReleasePageWriteLock(7);

            // Table open vs table exclusive lock mutual exclusion.
            Assert.True(sessionA.TryAcquireTableOpenLock(tableDefPage: 42, LockWaitPolicy.NoWait, readOnly: false, isTableType: true, out _, out _, out _, out _));
            Assert.False(sessionB.TryAcquireTableExclusiveLock(tableDefPage: 42, LockWaitPolicy.NoWait, out _, out _, out _));
            sessionA.ReleaseTableOpenLock(42);
            Assert.True(sessionB.TryAcquireTableExclusiveLock(tableDefPage: 42, LockWaitPolicy.NoWait, out bool acquiredExcl, out _, out _));
            Assert.True(acquiredExcl);
            Assert.False(sessionA.TryProbeTableForWrite(tableDefPage: 42, LockWaitPolicy.NoWait, out CompanionTableLockConflict probeConflict, out _, out _));
            Assert.Equal(CompanionTableLockConflict.Exclusive, probeConflict);
            sessionB.ReleaseTableExclusiveLock(42);
            Assert.True(sessionA.TryProbeTableForWrite(tableDefPage: 42, LockWaitPolicy.NoWait, out _, out _, out _));

            // Gate 4 Finding #4: TableExclusive -> TableOpen -> ReleaseTableExclusive must restore deferred ReadGrant
            // so peer TableExclusive is STILL refused until ReleaseTableOpenLock releases the open handle.
            Assert.True(sessionA.TryAcquireTableExclusiveLock(tableDefPage: 55, LockWaitPolicy.NoWait, out bool gotExcl55, out _, out _));
            Assert.True(gotExcl55);
            Assert.True(sessionA.TryAcquireTableOpenLock(tableDefPage: 55, LockWaitPolicy.NoWait, readOnly: true, isTableType: false, out _, out _, out _, out _));
            sessionA.ReleaseTableExclusiveLock(55);
            Assert.False(sessionB.TryAcquireTableExclusiveLock(tableDefPage: 55, LockWaitPolicy.NoWait, out _, out _, out _));
            sessionA.ReleaseTableOpenLock(55, releaseRead: true, releaseIntent: false);
            Assert.True(sessionB.TryAcquireTableExclusiveLock(tableDefPage: 55, LockWaitPolicy.NoWait, out bool gotExcl55B, out _, out _));
            Assert.True(gotExcl55B);
            sessionB.ReleaseTableExclusiveLock(55);
        }
    }

    // -------------------------------------------------------------------------
    // 3. End-to-end live two-session ISAM write + 0xFFFF -> 0x0100 wrap + refresh
    // -------------------------------------------------------------------------

    [Fact]
    public void NativeCompanionSession_two_live_sessions_commit_row_across_0xFFFF_to_0x0100_wrap_and_peer_refreshes_cleanly()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
        {
            return;
        }

        string dbPath = Path.Combine(_dir, "wrap-two-sessions.accdb");
        byte[] bytes = LoadArtifactBytes(AccdbT1Fixture);
        // Seed the ACCDB shared Page 0 commit counter (0x0E02) to 0xFFFF so the very next shared commit wraps 0xFFFF -> 0x0100!
        D.Header.CommitCounter.Write(bytes.AsSpan(0, D.PageSize), 0xFFFF);
        File.WriteAllBytes(dbPath, bytes);

        string lockPath = CompanionLockPathFor(dbPath);

        CompanionOpenResult openA = OpenPlatformCompanion(dbPath, readOnly: false, exclusive: false, "HOST-A", "Alice");
        Assert.True(openA.Succeeded, openA.Detail);
        Assert.True(NativeCompanionSession.TryOpen(openA.Handles!, out NativeCompanionSession? sessionA, out string? errA), errA);

        CompanionOpenResult openB = OpenPlatformCompanion(dbPath, readOnly: false, exclusive: false, "HOST-B", "Bob");
        Assert.True(openB.Succeeded, openB.Detail);
        Assert.True(NativeCompanionSession.TryOpen(openB.Handles!, out NativeCompanionSession? sessionB, out string? errB), errB);

        using (sessionA)
        using (sessionB)
        {
            Assert.NotNull(sessionA);
            Assert.NotNull(sessionB);
            Assert.True(File.Exists(lockPath));
            Assert.Equal(1, sessionA!.LockFile!.Slot);
            Assert.Equal(2, sessionB!.LockFile!.Slot);
            Assert.Equal((ushort)0xFFFF, sessionA.LastObservedCounters.Shared0E02);
            Assert.Equal((ushort)0xFFFF, sessionB.LastObservedCounters.Shared0E02);

            // Both sessions bootstrap catalog & read initial T1 rows (warms Session B's PageCache!).
            CatalogSnapshot catA = CatalogBootstrap.Open(sessionA.Cache, D, sessionA.PageCount, out CatalogFailure? catFailA)!;
            Assert.Null(catFailA);
            CatalogEntry entryA = catA.LocalTables(D).Single(e => e.Name == "T1");
            TableDefinition t1A = DecodeTable(sessionA.Cache, entryA);

            CatalogSnapshot catB = CatalogBootstrap.Open(sessionB.Cache, D, sessionB.PageCount, out CatalogFailure? catFailB)!;
            Assert.Null(catFailB);
            CatalogEntry entryB = catB.LocalTables(D).Single(e => e.Name == "T1");
            TableDefinition t1B = DecodeTable(sessionB.Cache, entryB);

            List<(int Id, string Text)> initialRowsB = ReadAllT1Rows(sessionB, t1B);
            Assert.Equal([(1, "alpha"), (2, "Bä€")], initialRowsB);

            // Session A acquires page lock on T1's free data page and inserts row (3, "Gamma-Wrap") via real EditFrame + TransactionCoordinator.
            ulong targetDataPage = UsageMaps.Pages(new PageSource(sessionA.Cache), D, t1A.OwnedMap, sessionA.PageCount, out _)![0];
            Assert.True(sessionA.TryAcquirePageWriteLock(targetDataPage, LockWaitPolicy.NoWait, out _, out _));
            try
            {
                // While Session A holds the page write lock, Session B MUST be denied by the OS kernel!
                Assert.False(sessionB.TryAcquirePageWriteLock(targetDataPage, LockWaitPolicy.NoWait, out string lockUser, out string lockHost));
                Assert.Equal("Alice", lockUser);
                Assert.Equal("HOST-A", lockHost);

                PropertyBlob? propBlob = entryA.Properties is { Length: > 0 } raw ? PropertyBlob.Read(raw, out _) : null;
                using MutationSemantics semA = MutationSemantics.Compile("T1", t1A, propBlob, EmptyRuleBinder.Instance, D.IndexDescriptor);
                var editCtxA = new TableEditContext(
                    semA,
                    new StoredUniqueProbe(sessionA.Cache, D, t1A, sessionA.PageCount),
                    1033,
                    hasRelationships: false,
                    footprints: new TableFootprints(sessionA.Cache, D, t1A, sessionA.PageCount));
                using TableCursor cursorA = TableCursor.Open(new PageSource(sessionA.Cache, sessionA.Transactions), D, t1A, sessionA.PageCount, 0, out TraversalFailure? curErr)!;
                Assert.Null(curErr);
                using var frameA = new EditFrame(editCtxA, cursorA, sessionA.Transactions);

                var variantCleanup = new List<OwnedVariant>();
                try
                {
                    ColumnDescriptor idCol = t1A.Columns.Single(c => c.Name == "ID");
                    ColumnDescriptor sCol = t1A.Columns.Single(c => c.Name == "S");
                    frameA.AddNew();
                    Assert.True(frameA.Assign(idCol, I4(3)).Succeeded);
                    Assert.True(frameA.Assign(sCol, Bstr("Gamma-Wrap", variantCleanup)).Succeeded);
                    UpdateOutcome outcome = frameA.Update();
                    Assert.True(outcome.Succeeded, $"{outcome.Open}: {outcome.Detail}");
                }
                finally
                {
                    foreach (OwnedVariant ov in variantCleanup)
                    {
                        ov.Dispose();
                    }
                }
            }
            finally
            {
                sessionA.ReleasePageWriteLock(targetDataPage);
            }

            // Session A wrapped 0xFFFF -> 0x0100 locally and knows its own counter (so DetectPeerChange is false for Session A!).
            Assert.Equal((ushort)0x0100, sessionA.LastObservedCounters.Shared0E02);
            Assert.False(sessionA.DetectPeerChange(out _, out _, out _, out _));

            // Session B detects the wrapped counter 0xFFFF -> 0x0100 as an advance (distance == 1), NEVER treating 0x0100 < 0xFFFF as older!
            Assert.True(sessionB.DetectPeerChange(out Page0CommitCounters observedByB, out bool countersChanged, out _, out _));
            Assert.True(countersChanged);
            Assert.Equal((ushort)0x0100, observedByB.Shared0E02);
            Assert.Equal(1, CommitCounterMath.AdvanceDistance(sessionB.LastObservedCounters.Shared0E02, observedByB.Shared0E02));
            Assert.True(CommitCounterMath.IsStrictlyAhead(sessionB.LastObservedCounters.Shared0E02, observedByB.Shared0E02));

            // Refresh Session B and verify it reads back the committed row cleanly!
            Assert.True(sessionB.RefreshIfPeerChanged());
            Assert.Equal((ushort)0x0100, sessionB.LastObservedCounters.Shared0E02);
            Assert.False(sessionB.DetectPeerChange(out _, out _, out _, out _));

            TableDefinition t1BRefreshed = DecodeTable(sessionB.Cache, entryB);
            List<(int Id, string Text)> rowsAfterRefresh = ReadAllT1Rows(sessionB, t1BRefreshed);
            Assert.Equal([(1, "alpha"), (2, "Bä€"), (3, "Gamma-Wrap")], rowsAfterRefresh);
        }

        // Last session departure deletes the companion .laccdb file cleanly on both Windows and Linux.
        Assert.False(File.Exists(lockPath));
    }

    // -------------------------------------------------------------------------
    // 4. Live two-handle exclusion & .laccdb cleanup
    // -------------------------------------------------------------------------

    [Fact]
    public void NativeCompanionSession_two_live_handles_enforce_page_and_table_exclusion_and_cleanup_laccdb_on_last_close()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
        {
            return;
        }

        string dbPath = Path.Combine(_dir, "two-handles.accdb");
        File.WriteAllBytes(dbPath, LoadArtifactBytes(AccdbT1Fixture));
        string lockPath = CompanionLockPathFor(dbPath);

        CompanionOpenResult openA = OpenPlatformCompanion(dbPath, readOnly: false, exclusive: false, "NODE-1", "UserOne");
        Assert.True(openA.Succeeded, openA.Detail);
        Assert.True(NativeCompanionSession.TryOpen(openA.Handles!, out NativeCompanionSession? sessionA, out string? errA), errA);

        CompanionOpenResult openB = OpenPlatformCompanion(dbPath, readOnly: false, exclusive: false, "NODE-2", "UserTwo");
        Assert.True(openB.Succeeded, openB.Detail);
        Assert.True(NativeCompanionSession.TryOpen(openB.Handles!, out NativeCompanionSession? sessionB, out string? errB), errB);

        try
        {
            Assert.True(File.Exists(lockPath));
            Assert.Equal(1, sessionA!.LockFile!.Slot);
            Assert.Equal(2, sessionB!.LockFile!.Slot);

            // Page-write exclusion.
            Assert.True(sessionA.TryAcquirePageWriteLock(15, LockWaitPolicy.NoWait, out _, out _));
            Assert.False(sessionB.TryAcquirePageWriteLock(15, LockWaitPolicy.NoWait, out string pageUser, out string pageHost));
            Assert.Equal("UserOne", pageUser);
            Assert.Equal("NODE-1", pageHost);

            sessionA.ReleasePageWriteLock(15);
            Assert.True(sessionB.TryAcquirePageWriteLock(15, LockWaitPolicy.NoWait, out _, out _));
            sessionB.ReleasePageWriteLock(15);

            // Table open vs table exclusive exclusion.
            Assert.True(sessionA.TryAcquireTableOpenLock(42, LockWaitPolicy.NoWait, readOnly: false, isTableType: true, out _, out _, out _, out _));
            Assert.False(sessionB.TryAcquireTableExclusiveLock(42, LockWaitPolicy.NoWait, out _, out string tblUser, out string tblHost));
            Assert.Equal("UserOne", tblUser);
            Assert.Equal("NODE-1", tblHost);

            sessionA.ReleaseTableOpenLock(42);
            Assert.True(sessionB.TryAcquireTableExclusiveLock(42, LockWaitPolicy.NoWait, out bool gotExcl, out _, out _));
            Assert.True(gotExcl);
            Assert.False(sessionA.TryProbeTableForWrite(42, LockWaitPolicy.NoWait, out CompanionTableLockConflict conflict, out string exclUser, out string exclHost));
            Assert.Equal(CompanionTableLockConflict.Exclusive, conflict);
            Assert.Equal("UserTwo", exclUser);
            Assert.Equal("NODE-2", exclHost);
            sessionB.ReleaseTableExclusiveLock(42);
            Assert.True(sessionA.TryProbeTableForWrite(42, LockWaitPolicy.NoWait, out _, out _, out _));

            // Closing Session A keeps .laccdb alive while Session B still holds slot 2.
            sessionA.Dispose();
            sessionA = null;
            Assert.True(File.Exists(lockPath));

            // Closing Session B removes .laccdb as last holder.
            sessionB.Dispose();
            sessionB = null;
            Assert.False(File.Exists(lockPath));

            // Gate 4 Finding #5: (readOnly: true, exclusive: true) opens a read-only file cleanly via ReaderOnly admission.
            File.SetAttributes(dbPath, FileAttributes.ReadOnly);
            try
            {
                CompanionOpenResult roExclOpen = OpenPlatformCompanion(dbPath, readOnly: true, exclusive: true);
                Assert.True(roExclOpen.Succeeded, roExclOpen.Detail);
                Assert.Null(roExclOpen.Handles!.LockFile);
                Assert.True(NativeCompanionSession.TryOpen(roExclOpen.Handles!, out NativeCompanionSession? roExclSession, out string? roExclErr), roExclErr);
                using (roExclSession)
                {
                    Assert.NotNull(roExclSession);
                    Assert.True(roExclSession!.ReadOnly);
                    Assert.True(roExclSession.Exclusive);
                }
            }
            finally
            {
                File.SetAttributes(dbPath, FileAttributes.Normal);
            }
        }
        finally
        {
            sessionA?.Dispose();
            sessionB?.Dispose();
        }
    }

    // -------------------------------------------------------------------------
    // 5. Real two-OS-process live exclusion test (runs natively on Windows & Linux)
    // -------------------------------------------------------------------------

    [Fact]
    public void CrossProcessChildWorker()
    {
        string? mode = Environment.GetEnvironmentVariable("CALCDB_W207_CHILD_MODE");
        if (!string.Equals(mode, "HOLD_LOCKS", StringComparison.Ordinal))
        {
            return;
        }

        string dbPath = Environment.GetEnvironmentVariable("CALCDB_W207_DB_PATH")!;
        string readyFile = Environment.GetEnvironmentVariable("CALCDB_W207_READY_FILE")!;
        string releaseFile = Environment.GetEnvironmentVariable("CALCDB_W207_RELEASE_FILE")!;
        ulong tablePage = ulong.Parse(Environment.GetEnvironmentVariable("CALCDB_W207_TABLE_PAGE")!, System.Globalization.CultureInfo.InvariantCulture);
        ulong dataPage = ulong.Parse(Environment.GetEnvironmentVariable("CALCDB_W207_DATA_PAGE")!, System.Globalization.CultureInfo.InvariantCulture);

        CompanionOpenResult opened = OpenPlatformCompanion(dbPath, readOnly: false, exclusive: false, "CHILD-PROC", "childuser");
        Assert.True(opened.Succeeded, opened.Detail);
        Assert.True(NativeCompanionSession.TryOpen(opened.Handles!, out NativeCompanionSession? session, out string? err), err);
        using (session)
        {
            Assert.NotNull(session);
            Assert.True(session!.TryAcquirePageWriteLock(dataPage, LockWaitPolicy.NoWait, out _, out _));
            Assert.True(session.TryAcquireTableOpenLock(tablePage, LockWaitPolicy.NoWait, readOnly: false, isTableType: true, out _, out _, out _, out _));

            string readyTmp = readyFile + ".tmp";
            File.WriteAllText(readyTmp, session.LockFile!.Slot.ToString(System.Globalization.CultureInfo.InvariantCulture));
            File.Move(readyTmp, readyFile);

            var sw = Stopwatch.StartNew();
            while (!File.Exists(releaseFile) && sw.Elapsed < TimeSpan.FromSeconds(30))
            {
                Thread.Sleep(25);
            }

            session.ReleaseTableOpenLock(tablePage);
            session.ReleasePageWriteLock(dataPage);
        }
    }

    [Fact]
    public async Task NativeCompanionSession_two_real_os_processes_enforce_page_and_table_exclusion_and_laccdb_cleanup()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
        {
            return;
        }

        string dbPath = Path.Combine(_dir, "two-proc.accdb");
        File.WriteAllBytes(dbPath, LoadArtifactBytes(AccdbT1Fixture));
        string lockPath = CompanionLockPathFor(dbPath);
        string readyFile = Path.Combine(_dir, "child.ready");
        string releaseFile = Path.Combine(_dir, "child.release");
        const ulong tablePage = 42UL;
        const ulong dataPage = 19UL;

        string testAssembly = typeof(Wave207NativeCompanionSessionTests).Assembly.Location;
        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("vstest");
        psi.ArgumentList.Add(testAssembly);
        psi.ArgumentList.Add("--TestCaseFilter:FullyQualifiedName~Wave207NativeCompanionSessionTests.CrossProcessChildWorker");
        psi.Environment["CALCDB_W207_CHILD_MODE"] = "HOLD_LOCKS";
        psi.Environment["CALCDB_W207_DB_PATH"] = dbPath;
        psi.Environment["CALCDB_W207_READY_FILE"] = readyFile;
        psi.Environment["CALCDB_W207_RELEASE_FILE"] = releaseFile;
        psi.Environment["CALCDB_W207_TABLE_PAGE"] = tablePage.ToString(System.Globalization.CultureInfo.InvariantCulture);
        psi.Environment["CALCDB_W207_DATA_PAGE"] = dataPage.ToString(System.Globalization.CultureInfo.InvariantCulture);

        using Process child = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start child vstest process.");
        Task<string> stdoutTask = child.StandardOutput.ReadToEndAsync();
        Task<string> stderrTask = child.StandardError.ReadToEndAsync();

        try
        {
            var sw = Stopwatch.StartNew();
            while (!File.Exists(readyFile))
            {
                if (child.HasExited)
                {
                    string stdOut = await stdoutTask;
                    string stdErr = await stderrTask;
                    Assert.Fail($"Child process exited early with code {child.ExitCode}.\nSTDOUT:\n{stdOut}\nSTDERR:\n{stdErr}");
                }
                Assert.True(sw.Elapsed < TimeSpan.FromSeconds(30), "Timed out waiting for child process to acquire locks.");
                await Task.Delay(25);
            }

            Assert.Equal("1", File.ReadAllText(readyFile).Trim());
            Assert.True(File.Exists(lockPath));

            CompanionOpenResult openParent = OpenPlatformCompanion(dbPath, readOnly: false, exclusive: false, "PARENT-PROC", "parentuser");
            Assert.True(openParent.Succeeded, openParent.Detail);
            Assert.True(NativeCompanionSession.TryOpen(openParent.Handles!, out NativeCompanionSession? parentSession, out string? err), err);
            using (parentSession)
            {
                Assert.NotNull(parentSession);
                Assert.Equal(2, parentSession!.LockFile!.Slot);

                // Real cross-process OS kernel exclusion on both page-write lock and table-exclusive lock.
                Assert.False(parentSession.TryAcquirePageWriteLock(dataPage, LockWaitPolicy.NoWait, out string pageUser, out string pageHost));
                Assert.Equal("childuser", pageUser);
                Assert.Equal("CHILD-PROC", pageHost);

                Assert.False(parentSession.TryAcquireTableExclusiveLock(tablePage, LockWaitPolicy.NoWait, out _, out string tblUser, out string tblHost));
                Assert.Equal("childuser", tblUser);
                Assert.Equal("CHILD-PROC", tblHost);

                // Signal child to release and exit; .laccdb MUST remain while parent holds slot 2.
                File.WriteAllText(releaseFile, "go");
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
                Assert.Equal(0, child.ExitCode);
                Assert.True(File.Exists(lockPath));

                // Now parent acquires both page-write and table-exclusive locks cleanly!
                Assert.True(parentSession.TryAcquirePageWriteLock(dataPage, LockWaitPolicy.NoWait, out _, out _));
                Assert.True(parentSession.TryAcquireTableExclusiveLock(tablePage, LockWaitPolicy.NoWait, out bool gotExcl, out _, out _));
                Assert.True(gotExcl);
                parentSession.ReleaseTableExclusiveLock(tablePage);
                parentSession.ReleasePageWriteLock(dataPage);
            }

            // Once parent (the last holder) disposes, .laccdb is deleted cleanly!
            Assert.False(File.Exists(lockPath));
        }
        finally
        {
            if (!File.Exists(releaseFile))
            {
                try { File.WriteAllText(releaseFile, "cleanup"); } catch (IOException) { }
            }
            if (!child.HasExited)
            {
                try { child.Kill(entireProcessTree: true); } catch { }
            }
        }
    }
}
