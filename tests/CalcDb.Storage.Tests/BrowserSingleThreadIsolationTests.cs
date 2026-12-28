using System.Text;
using System.Text.RegularExpressions;
using CalcDb.Storage.Browser;

namespace CalcDb.Storage.Tests;

/// <summary>
/// Automated regression guard and runtime tests enforcing single-thread-safe execution across all browser-targeted
/// production paths (<c>src/CalcDb.Storage/Browser/</c>, <c>src/CalcDb.Sql/Browser/</c>,
/// <c>src/CalcDb.Catalog/Browser/</c>, <c>src/CalcDb.Isam/Browser/</c>; <c>II-14 §§4, 6</c>, <c>W-08</c>).
/// Fails if any browser production file introduces <c>Task.Run</c>, <c>Thread.Sleep</c>, <c>ThreadPool</c>,
/// <c>new Thread</c>, <c>Task.Factory.StartNew</c>, or <c>Parallel.*</c>.
/// </summary>
public sealed partial class BrowserSingleThreadIsolationTests
{
    private static readonly string[] BrowserProductionDirectories =
    [
        Path.Combine("src", "CalcDb.Storage", "Browser"),
        Path.Combine("src", "CalcDb.Sql", "Browser"),
        Path.Combine("src", "CalcDb.Catalog", "Browser"),
        Path.Combine("src", "CalcDb.Isam", "Browser"),
    ];

    [GeneratedRegex(
        @"\bTask\s*\.\s*Run\b"
        + @"|\bThread\s*\.\s*Sleep\b"
        + @"|\bThreadPool\s*\."
        + @"|\bnew\s+(?:System\.Threading\.)?Thread\s*\("
        + @"|\bTask\s*\.\s*Factory\s*\.\s*StartNew\b"
        + @"|\bParallel\s*\.\s*(?:For|ForEach|Invoke)\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex ForbiddenThreadingRegex();

    [Fact]
    public void Browser_production_paths_contain_zero_Task_Run_Thread_Sleep_or_ThreadPool_calls()
    {
        string repoRoot = LocateRepoRoot();
        var violations = new List<string>();
        int scannedFiles = 0;

        foreach (string relDir in BrowserProductionDirectories)
        {
            string fullDir = Path.Combine(repoRoot, relDir);
            Assert.True(Directory.Exists(fullDir), $"Expected browser production directory '{fullDir}'.");

            foreach (string filePath in Directory.EnumerateFiles(fullDir, "*.cs", SearchOption.AllDirectories))
            {
                scannedFiles++;
                string relative = Path.GetRelativePath(repoRoot, filePath);
                string source = File.ReadAllText(filePath);
                foreach ((int line, string match) in FindViolations(source))
                {
                    violations.Add($"{relative}:{line}: forbidden browser threading call '{match}'");
                }
            }
        }

        Assert.True(scannedFiles >= 12, $"Expected to scan browser production files, found only {scannedFiles}.");
        Assert.True(
            violations.Count == 0,
            "Forbidden background-thread / blocking-sleep call(s) found in browser production code:"
            + Environment.NewLine
            + string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void Scanner_catches_real_threading_calls_and_ignores_comments_and_string_literals()
    {
        string sample = """"
            // Task.Run(() => {}); Thread.Sleep(10); ThreadPool.QueueUserWorkItem(_ => {});
            /* new Thread(() => {}); Task.Factory.StartNew(() => {}); Parallel.For(0, 1, _ => {}); */
            class Demo
            {
                public string S1 => "Task.Run Thread.Sleep ThreadPool.QueueUserWorkItem";
                public string S2 => @"new Thread(() => {})";
                public string S3 => $"live={Task.Run(() => 1)}";
                public void Bad()
                {
                    _ = Task.Run(() => {});
                    Thread.Sleep(5);
                    ThreadPool.QueueUserWorkItem(_ => {});
                    _ = new Thread(() => {});
                    _ = Task.Factory.StartNew(() => {});
                    Parallel.For(0, 1, _ => {});
                }
            }
            """";

        List<(int Line, string Match)> hits = FindViolations(sample);
        Assert.Equal(7, hits.Count);
        Assert.Contains(hits, h => h.Match == "Task.Run");
        Assert.Contains(hits, h => h.Match == "Thread.Sleep");
        Assert.Contains(hits, h => h.Match.StartsWith("ThreadPool", StringComparison.Ordinal));
        Assert.Contains(hits, h => h.Match.StartsWith("new Thread", StringComparison.Ordinal));
        Assert.Contains(hits, h => h.Match.Contains("Task.Factory.StartNew"));
        Assert.Contains(hits, h => h.Match.Contains("Parallel.For"));
    }

    [Fact]
    public async Task InlineBrowserWorkDispatcher_executes_full_broker_lifecycle_on_caller_thread_without_ThreadPool()
    {
        int callerThreadId = Environment.CurrentManagedThreadId;
        List<int> observedThreadIds = [];

        BrowserFaultProfile profile = BrowserFaultProfile.ConservativeConstructedModel();
        BrowserMount mount = new("opfs-st", "https://app.example", "/opfs", mountIncarnation: 1);
        InMemoryBrowserNamespaceBackend nsBackend = new(mount);
        byte[] pageBytes = new byte[4096];
        pageBytes[0] = 0x42;
        pageBytes[4095] = 0x99;
        nsBackend.RegisterFile("work/single.accdb", pageBytes, BrowserAccessRights.ReadWrite);
        nsBackend.OnBeforeAcquireAsync = (_, _) =>
        {
            observedThreadIds.Add(Environment.CurrentManagedThreadId);
            return Task.CompletedTask;
        };

        BrowserMailbox mailbox = new(sessionGeneration: 1, sessionNonce: 0x1122_3344UL);
        BrokerHandleTable table = new(sessionNonce: 0x1122_3344UL, maxSlots: 8);
        BrowserLifecycleSupervisor supervisor = new("wasm-caller", "wasm-broker", mailbox, profile);
        BrowserStorageBroker broker = new(mailbox, mount, table, profile, nsBackend, supervisor);

        Assert.Same(InlineBrowserWorkDispatcher.Instance, broker.WorkDispatcher);
        Assert.True(broker.WorkDispatcher.IsSingleThreaded);

        BrowserMailboxTransferClient client = new(
            mailbox,
            supervisor,
            sendWakeHint: (sessGen, reqGen) =>
            {
                observedThreadIds.Add(Environment.CurrentManagedThreadId);
                broker.WorkDispatcher.Dispatch(() => broker.OnBrokerWake(mailbox, sessGen, reqGen));
                return true;
            });

        byte[] pathUtf8 = Encoding.UTF8.GetBytes("work/single.accdb");
        BrowserTransferResult openRes = client.ExecuteSingleRequest(
            BrowserMailboxOp.AcquireHandle,
            BrokerHandle.Absent,
            fileIncarnation: 0,
            canonicalEntryKey: "opfs-st:1/work/single.accdb",
            fileOffset: 0,
            requestedByteCount: 0,
            writeOrPathPayload: pathUtf8,
            readDestination: Span<byte>.Empty);

        Assert.Equal(BrowserTransferOutcomeKind.Completed, openRes.OutcomeKind);
        Assert.NotNull(openRes.AcquiredHandle);

        byte[] readBuf = new byte[4096];
        BrowserTransferResult readRes = client.ExecuteSingleRequest(
            BrowserMailboxOp.Read,
            openRes.AcquiredHandle!.Value,
            fileIncarnation: 1,
            canonicalEntryKey: "opfs-st:1/work/single.accdb",
            fileOffset: 0,
            requestedByteCount: 4096,
            writeOrPathPayload: ReadOnlySpan<byte>.Empty,
            readDestination: readBuf);

        Assert.Equal(BrowserTransferOutcomeKind.Completed, readRes.OutcomeKind);
        Assert.Equal(0x42, readBuf[0]);
        Assert.Equal(0x99, readBuf[4095]);

        BrowserTransferResult closeRes = client.ExecuteSingleRequest(
            BrowserMailboxOp.CloseHandle,
            openRes.AcquiredHandle.Value,
            fileIncarnation: 1,
            canonicalEntryKey: "opfs-st:1/work/single.accdb",
            fileOffset: 0,
            requestedByteCount: 0,
            writeOrPathPayload: ReadOnlySpan<byte>.Empty,
            readDestination: Span<byte>.Empty);

        Assert.Equal(BrowserTransferOutcomeKind.Completed, closeRes.OutcomeKind);
        Assert.Equal(0, table.ActiveCount);

        // Single-thread-safe async drain completes without blocking.
        await broker.DrainAsyncContinuationsAsync();
        BrowserCallerLossReclamationReport reclaim = await broker.ReclaimOrphanedHandlesAfterCallerLossAsync();
        Assert.True(reclaim.DrainCompletedWithinTimeout);
        Assert.Equal(0, reclaim.RemainingActiveHandles);

        // Every single wake and async acquisition step ran strictly on the caller's managed thread!
        Assert.NotEmpty(observedThreadIds);
        Assert.All(observedThreadIds, tid => Assert.Equal(callerThreadId, tid));
    }

    [Fact]
    public async Task CooperativeBrowserWorkDispatcher_and_DelegateBrowserWorkDispatcher_schedule_deterministically()
    {
        int callerThread = Environment.CurrentManagedThreadId;
        CooperativeBrowserWorkDispatcher coop = new();
        Assert.True(coop.IsSingleThreaded);

        List<string> trace = [];
        coop.Dispatch(() =>
        {
            Assert.Equal(callerThread, Environment.CurrentManagedThreadId);
            trace.Add("sync-1");
        });
        Task asyncWork = coop.DispatchAsync(async () =>
        {
            Assert.Equal(callerThread, Environment.CurrentManagedThreadId);
            trace.Add("async-start");
            await Task.Yield();
            trace.Add("async-end");
        });

        Assert.Equal(2, coop.PendingCount);
        Assert.Empty(trace);

        Assert.True(coop.TryStepOne());
        Assert.Equal(["sync-1"], trace);
        Assert.Equal(1, coop.PendingCount);

        Assert.Equal(1, coop.DrainPending());
        await asyncWork;
        Assert.Equal(["sync-1", "async-start", "async-end"], trace);
        Assert.Equal(2, coop.ExecutedCount);

        // DelegateBrowserWorkDispatcher allows explicit host-provided scheduling when opted in.
        int syncCalls = 0, asyncCalls = 0;
        DelegateBrowserWorkDispatcher custom = new(
            dispatchSync: action => { syncCalls++; action(); },
            dispatchAsync: func => { asyncCalls++; return func(); },
            isSingleThreaded: false);
        Assert.False(custom.IsSingleThreaded);
        custom.Dispatch(() => { });
        await custom.DispatchAsync(() => Task.CompletedTask);
        Assert.Equal(1, syncCalls);
        Assert.Equal(1, asyncCalls);
    }

    private static List<(int Line, string Match)> FindViolations(string source)
    {
        string stripped = StripCommentsAndLiterals(source);
        var results = new List<(int, string)>();
        string[] lines = stripped.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            foreach (Match m in ForbiddenThreadingRegex().Matches(lines[i]))
            {
                results.Add((i + 1, m.Value));
            }
        }
        return results;
    }

    private static string StripCommentsAndLiterals(string source)
    {
        var sb = new StringBuilder(source.Length);
        int i = 0;
        LexCode(source, ref i, sb, stopAtCloseBraceCount: 0, stopAtColon: false);
        return sb.ToString();
    }

    private static void LexCode(string source, ref int i, StringBuilder sb, int stopAtCloseBraceCount, bool stopAtColon)
    {
        int n = source.Length;
        int parenDepth = 0, bracketDepth = 0, braceDepth = 0;

        while (i < n)
        {
            char c = source[i];
            char next = i + 1 < n ? source[i + 1] : '\0';

            if (stopAtCloseBraceCount > 0 && parenDepth == 0 && bracketDepth == 0 && braceDepth == 0)
            {
                if (stopAtColon && c == ':') return;
                if (c == '}' && CountRun(source, i, '}') >= stopAtCloseBraceCount) return;
            }

            if (c == '/' && next == '/')
            {
                i += 2;
                while (i < n && source[i] != '\n') i++;
                continue;
            }

            if (c == '/' && next == '*')
            {
                i += 2;
                while (i + 1 < n && !(source[i] == '*' && source[i + 1] == '/'))
                {
                    if (source[i] == '\n') sb.Append('\n');
                    i++;
                }
                i = Math.Min(n, i + 2);
                sb.Append(' ');
                continue;
            }

            if (c == '$')
            {
                int dollars = CountRun(source, i, '$');
                int afterDollars = i + dollars;
                if (afterDollars + 2 < n && source[afterDollars] == '"' && source[afterDollars + 1] == '"' && source[afterDollars + 2] == '"')
                {
                    int quotes = CountRun(source, afterDollars, '"');
                    i = afterDollars + quotes;
                    LexRawString(source, ref i, sb, quotes, dollars);
                    continue;
                }
                if (dollars == 1 && next == '@' && i + 2 < n && source[i + 2] == '"')
                {
                    i += 3;
                    LexString(source, ref i, sb, verbatim: true, interpolated: true);
                    continue;
                }
                if (dollars == 1 && next == '"')
                {
                    i += 2;
                    LexString(source, ref i, sb, verbatim: false, interpolated: true);
                    continue;
                }
            }

            if (c == '@' && next == '$' && i + 2 < n && source[i + 2] == '"')
            {
                i += 3;
                LexString(source, ref i, sb, verbatim: true, interpolated: true);
                continue;
            }
            if (c == '@' && next == '"')
            {
                i += 2;
                LexString(source, ref i, sb, verbatim: true, interpolated: false);
                continue;
            }
            if (c == '"' && next == '"' && i + 2 < n && source[i + 2] == '"')
            {
                int quotes = CountRun(source, i, '"');
                i += quotes;
                LexRawString(source, ref i, sb, quotes, dollarCount: 0);
                continue;
            }
            if (c == '"')
            {
                i++;
                LexString(source, ref i, sb, verbatim: false, interpolated: false);
                continue;
            }
            if (c == '\'')
            {
                i++;
                while (i < n && source[i] != '\'')
                {
                    if (source[i] == '\\' && i + 1 < n) i += 2;
                    else i++;
                }
                if (i < n) i++;
                sb.Append(' ');
                continue;
            }

            if (stopAtCloseBraceCount > 0)
            {
                if (c == '(') parenDepth++;
                else if (c == ')' && parenDepth > 0) parenDepth--;
                else if (c == '[') bracketDepth++;
                else if (c == ']' && bracketDepth > 0) bracketDepth--;
                else if (c == '{') braceDepth++;
                else if (c == '}' && braceDepth > 0) braceDepth--;
            }

            sb.Append(c);
            i++;
        }
    }

    private static void LexString(string source, ref int i, StringBuilder sb, bool verbatim, bool interpolated)
    {
        int n = source.Length;
        sb.Append(' ');
        while (i < n)
        {
            char c = source[i];
            if (c == '\n') { sb.Append('\n'); i++; continue; }
            if (verbatim)
            {
                if (c == '"')
                {
                    if (i + 1 < n && source[i + 1] == '"') { i += 2; continue; }
                    i++; return;
                }
            }
            else
            {
                if (c == '\\') { i = Math.Min(n, i + 2); continue; }
                if (c == '"') { i++; return; }
            }

            if (interpolated && c == '{')
            {
                if (i + 1 < n && source[i + 1] == '{') { i += 2; continue; }
                i++;
                sb.Append(' ');
                LexCode(source, ref i, sb, stopAtCloseBraceCount: 1, stopAtColon: true);
                if (i < n && source[i] == ':')
                {
                    while (i < n && source[i] != '}')
                    {
                        if (source[i] == '\n') sb.Append('\n');
                        i++;
                    }
                }
                if (i < n && source[i] == '}') i++;
                sb.Append(' ');
                continue;
            }
            if (interpolated && c == '}' && i + 1 < n && source[i + 1] == '}') { i += 2; continue; }
            i++;
        }
    }

    private static void LexRawString(string source, ref int i, StringBuilder sb, int quoteCount, int dollarCount)
    {
        int n = source.Length;
        sb.Append(' ');
        while (i < n)
        {
            char c = source[i];
            if (c == '\n') { sb.Append('\n'); i++; continue; }
            if (c == '"' && CountRun(source, i, '"') >= quoteCount) { i += quoteCount; return; }
            if (dollarCount > 0 && c == '{')
            {
                int run = CountRun(source, i, '{');
                if (run >= dollarCount)
                {
                    i += dollarCount;
                    sb.Append(' ');
                    LexCode(source, ref i, sb, stopAtCloseBraceCount: dollarCount, stopAtColon: true);
                    if (i < n && source[i] == ':')
                    {
                        while (i < n && !(source[i] == '}' && CountRun(source, i, '}') >= dollarCount))
                        {
                            if (source[i] == '\n') sb.Append('\n');
                            i++;
                        }
                    }
                    if (i < n && source[i] == '}') i += dollarCount;
                    sb.Append(' ');
                    continue;
                }
                i += run;
                continue;
            }
            i++;
        }
    }

    private static int CountRun(string s, int index, char ch)
    {
        int count = 0;
        while (index + count < s.Length && s[index + count] == ch) count++;
        return count;
    }

    private static string LocateRepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir, "CalcDb.slnx")))
            {
                return dir;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        throw new DirectoryNotFoundException("Could not locate CalcDb.slnx repository root.");
    }

    [Fact]
    public async Task ReclaimOrphanedHandlesAfterCallerLossAsync_handles_pending_continuations_and_cancellation_without_blocking()
    {
        BrowserFaultProfile profile = BrowserFaultProfile.ConservativeConstructedModel();
        BrowserMount mount = new("opfs-async-reclaim", "https://app.example", "/opfs", mountIncarnation: 1);
        InMemoryBrowserNamespaceBackend nsBackend = new(mount);
        nsBackend.RegisterFile("work/late.accdb", new byte[4096], BrowserAccessRights.ReadOnly);

        TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        nsBackend.OnBeforeAcquireAsync = (_, _) => gate.Task;

        BrowserMailbox mailbox = new(sessionGeneration: 2, sessionNonce: 0x5566_7788UL);
        BrokerHandleTable table = new(sessionNonce: 0x5566_7788UL, maxSlots: 8);
        BrowserLifecycleSupervisor supervisor = new("wasm-caller", "wasm-broker", mailbox, profile);
        BrowserStorageBroker broker = new(mailbox, mount, table, profile, nsBackend, supervisor);

        // Publish an AcquireHandle request directly and wake the broker inline; it suspends on gate.Task.
        byte[] pathUtf8 = Encoding.UTF8.GetBytes("work/late.accdb");
        Assert.True(mailbox.TryAllocateNextRequestGeneration(out uint reqGen));
        BrowserMailboxRequestFields req = new(
            RequestGeneration: reqGen,
            SessionGeneration: mailbox.SessionGeneration,
            HandleSlot: 0,
            HandleGeneration: 0,
            Operation: BrowserMailboxOp.AcquireHandle,
            Flags: BrowserMailboxRequestOptions.ReadOnly,
            FileOffset: 0,
            RequestedByteCount: 0,
            PayloadDescriptor: (uint)pathUtf8.Length,
            ProtocolVersion: mailbox.ProtocolVersion,
            ReservedContext: 0);
        Assert.True(mailbox.TryPublishRequest(in req, pathUtf8));
        Assert.True(broker.OnBrokerWake(mailbox, mailbox.SessionGeneration, reqGen));
        Assert.Equal(1, table.ReservedCount);

        // 1. Cancelled async reclamation returns DrainCompletedWithinTimeout=false without calling Task.WaitAll.
        _ = supervisor.DeclareFailure(FailureObservationKind.WorkerError, "caller lost", BrowserFailureExitKind.EndSession);
        using CancellationTokenSource preCancelled = new();
        preCancelled.Cancel();
        BrowserCallerLossReclamationReport timedOut = await broker.ReclaimOrphanedHandlesAfterCallerLossAsync(preCancelled.Token);
        Assert.False(timedOut.DrainCompletedWithinTimeout);
        Assert.True(timedOut.MailboxQuarantined);

        // 2. Completing gate settles the late handle cleanly under async reclamation.
        gate.SetResult();
        BrowserCallerLossReclamationReport settled = await broker.ReclaimOrphanedHandlesAfterCallerLossAsync();
        Assert.True(settled.DrainCompletedWithinTimeout);
        Assert.Equal(1, settled.LateAcquisitionsSettledCount);
        Assert.Equal(0, settled.RemainingActiveHandles);
        Assert.Equal(0, settled.RemainingReservedSlots);
    }

    [Fact]
    public async Task CooperativeBrowserWorkDispatcher_propagates_async_exceptions_handles_null_tasks_and_counts_throwing_sync_work()
    {
        CooperativeBrowserWorkDispatcher coop = new();
        coop.Dispatch(() => throw new InvalidOperationException("sync-boom"));
        Task nullTask = coop.DispatchAsync(() => null!);
        Task faultedTask = coop.DispatchAsync(async () =>
        {
            await Task.Yield();
            throw new InvalidOperationException("async-boom");
        });

        Assert.Throws<InvalidOperationException>(() => coop.TryStepOne());
        Assert.Equal(1, coop.ExecutedCount);

        Assert.Equal(2, coop.DrainPending());
        Assert.Equal(3, coop.ExecutedCount);
        await nullTask;
        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() => faultedTask);
        Assert.Equal("async-boom", ex.Message);
    }
}
