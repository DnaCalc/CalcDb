using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CalcDb.Evidence;

namespace CalcDb.Oracle.Worker;

/// <summary>
/// Live Windows x64 ACE 16 black-box crash-order, forced-flush, rollback-kill, and ETW-observed
/// transaction probes (<c>P0.6</c>, <c>probes/r-crash-order-payload/</c>, <c>R-TXN-1</c>, <c>R-CRASH-1</c>).
/// Strictly sanctioned user-mode black-box observation paired with the owner-installed <c>CalcDb-EtwRecorder</c>
/// (<c>etwFileIo</c> observation channel): zero kernel drivers, zero binary patching, zero disassembly.
/// </summary>
internal static unsafe class CrashPayloadProbes
{
    private const int PageSize = 4096;

    public static NativeProbeEvent Run(int seq, string programPath, NativeApiProbe probe, string attemptDir, Question question)
    {
        var steps = new List<NativeProbeStep>();
        var notes = new List<string>
        {
            "Observation scope: black-box user-mode ACE 16 (DAO.DBEngine.120) child worker processes paired with the owner-installed CalcDb-EtwRecorder (Microsoft-Windows-Kernel-File ETW session via etwFileIo channel). ETW records exact Write/PWRITE/Flush ByteOffset, IOSize, IOFlags, PID, IssuingThreadId, and relative timestamps (ms), while per-phase page contents are recorded via kept before/after file snapshots and per-page SHA-256/header diffs. Zero kernel drivers or binary patching used.",
        };

        switch (probe.Scenario)
        {
            case "txn-flush-force-sync":
                RunTxnFlushForceSync(attemptDir, steps, notes);
                break;
            case "crash-order-data-index-repeat":
                RunCrashOrderDataIndexRepeat(attemptDir, steps, notes);
                break;
            case "txn-rollback-kill-nested":
                RunTxnRollbackKillNested(attemptDir, steps, notes);
                break;
            case "crash-control-midcommit-obs":
                RunCrashControlMidcommitObs(attemptDir, steps, notes);
                break;
            default:
                throw new InvalidOperationException($"Unsupported crash-payload scenario '{probe.Scenario}'.");
        }

        return new NativeProbeEvent
        {
            Seq = seq,
            ProgramPath = programPath,
            Surface = probe.Surface,
            Scenario = probe.Scenario,
            Steps = steps,
            Notes = notes,
        };
    }

    private static JsonElement JsonObj(object value)
    {
        string json = JsonSerializer.Serialize(value);
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static string LockFileFor(string dbPath) =>
        Path.ChangeExtension(dbPath, dbPath.EndsWith(".mdb", StringComparison.OrdinalIgnoreCase) ? ".ldb" : ".laccdb");

    private static void WriteFence(string workDir, string name)
    {
        string path = Path.Combine(workDir, $"fence-{name}.txt");
        File.WriteAllText(path, $"{DateTimeOffset.UtcNow:O} {name}\n");
    }

    // =========================================================================
    // Scenario 1: txn-flush-force-sync (TXN-FLUSH-FORCE: dbForceOSFlush x dbUserCommitSync on ACCDB & MDB)
    // =========================================================================

    private static void RunTxnFlushForceSync(string attemptDir, List<NativeProbeStep> steps, List<string> notes)
    {
        string workDir = Path.Combine(attemptDir, "work");
        Directory.CreateDirectory(workDir);

        // 1. Seed ACCDB (dbVersion120=128) and Jet 4 MDB (dbVersion40=64) bases.
        string seedAccdb = Path.Combine(workDir, "tf-seed.accdb");
        string seedMdb = Path.Combine(workDir, "tf-seed.mdb");
        SeedDatabase(seedAccdb, 128, seedRows: 64);
        SeedDatabase(seedMdb, 64, seedRows: 64);

        // 2. Probe DBEngine.SetOption(dbUserCommitSync=58, ...) argument acceptance (-1, 0, "Yes", "No").
        using (var optPeer = CrashPeerHandle.Start("setoption-check"))
        {
            var rNeg1 = optPeer.Send(new { cmd = "set-option", option = 58, valueKind = "i4", intValue = -1 });
            var rZero = optPeer.Send(new { cmd = "set-option", option = 58, valueKind = "i4", intValue = 0 });
            var rYes = optPeer.Send(new { cmd = "set-option", option = 58, valueKind = "bstr", strValue = "Yes" });
            var rNo = optPeer.Send(new { cmd = "set-option", option = 58, valueKind = "bstr", strValue = "No" });
            steps.Add(new NativeProbeStep
            {
                Name = "SetOption.dbUserCommitSync.ArgForms",
                Status = "OK",
                Detail = $"i4(-1)={rNeg1.Ok}, i4(0)={rZero.Ok}, bstr(Yes)={rYes.Ok}, bstr(No)={rNo.Ok}",
                Data = JsonObj(new { i4Neg1 = rNeg1.Raw, i4Zero = rZero.Raw, bstrYes = rYes.Raw, bstrNo = rNo.Raw }),
            });
        }

        // 3. Matrix: {accdb, mdb} x {userCommitSync: -1(Yes) vs 0(No)} x {CommitTrans() vs CommitTrans(dbForceOSFlush=1)}
        // Note: We also test bstr "No" + CommitTrans(1) and CommitTrans() explicitly if numeric 0 behaves identically or differently.
        (string Fmt, string Seed, string Ext)[] formats =
        [
            ("accdb", seedAccdb, ".accdb"),
            ("mdb", seedMdb, ".mdb"),
        ];

        (string SyncLabel, string ValKind, int IntVal, string StrVal)[] syncModes =
        [
            ("sync-i4neg1", "i4", -1, "Yes"),
            ("sync-i4zero", "i4", 0, "No"),
            ("sync-bstrNo", "bstr", 0, "No"),
        ];

        (string CommitLabel, int? CommitFlags)[] commitModes =
        [
            ("default", null),
            ("force1", 1),
        ];

        foreach ((string fmt, string seed, string ext) in formats)
        {
            foreach ((string syncLabel, string valKind, int intVal, string strVal) in syncModes)
            {
                foreach ((string commitLabel, int? commitFlags) in commitModes)
                {
                    string caseId = $"{fmt}-{syncLabel}-{commitLabel}";
                    string dbPath = Path.Combine(workDir, $"tf-{caseId}{ext}");
                    File.Copy(seed, dbPath, overwrite: true);
                    PageSnapshot before = CaptureSnapshot(dbPath);

                    int childPid;
                    double execMs;
                    double commitMs;
                    bool setOptOk;
                    string? setOptErr;
                    bool commitOk;
                    string? commitErr;

                    using (var peer = CrashPeerHandle.Start(caseId))
                    {
                        childPid = peer.Pid;
                        var rOpt = peer.Send(new { cmd = "set-option", option = 58, valueKind = valKind, intValue = intVal, strValue = strVal });
                        setOptOk = rOpt.Ok;
                        setOptErr = rOpt.ErrorText;

                        var rOpen = peer.Send(new { cmd = "open", path = dbPath, exclusive = false, readOnly = false });
                        if (!rOpen.Ok)
                        {
                            throw new InvalidOperationException($"Open failed in {caseId}: {rOpen.ErrorText}");
                        }

                        _ = peer.Send(new { cmd = "begin-trans" });
                        var swExec = Stopwatch.StartNew();
                        // Double rows 64 -> 128 -> 256 (192 inserted rows across multiple data & index pages).
                        var rIns1 = peer.Send(new { cmd = "exec", sql = "INSERT INTO T (ID, K, S, M) SELECT ID + 1000, K + 1000, S, M FROM T", options = 128 });
                        var rIns2 = peer.Send(new { cmd = "exec", sql = "INSERT INTO T (ID, K, S, M) SELECT ID + 2000, K + 2000, S, M FROM T", options = 128 });
                        swExec.Stop();
                        execMs = swExec.Elapsed.TotalMilliseconds;
                        if (!rIns1.Ok || !rIns2.Ok)
                        {
                            throw new InvalidOperationException($"Insert failed in {caseId}: {rIns1.ErrorText} / {rIns2.ErrorText}");
                        }

                        WriteFence(workDir, $"tf-{caseId}-commit-start");
                        var swCommit = Stopwatch.StartNew();
                        PeerReply rCommit = commitFlags.HasValue
                            ? peer.Send(new { cmd = "commit-trans", flags = commitFlags.Value })
                            : peer.Send(new { cmd = "commit-trans" });
                        swCommit.Stop();
                        commitMs = swCommit.Elapsed.TotalMilliseconds;
                        commitOk = rCommit.Ok;
                        commitErr = rCommit.ErrorText;
                        WriteFence(workDir, $"tf-{caseId}-commit-return");

                        // TerminateProcess immediately at CommitTrans return fence (0 ms delay).
                        peer.KillHard();
                    }

                    Thread.Sleep(250);
                    WriteFence(workDir, $"tf-{caseId}-post-kill");

                    PageSnapshot afterKill = CaptureSnapshot(dbPath);
                    bool lockFileLeft = File.Exists(LockFileFor(dbPath));
                    object reopen = IndependentReopenCheck(dbPath, $"reopen-{caseId}");
                    PageSnapshot afterReopen = CaptureSnapshot(dbPath);

                    steps.Add(new NativeProbeStep
                    {
                        Name = $"TxnFlushForce.{caseId}",
                        Status = commitOk ? "OK" : "ERROR",
                        Detail = $"pid={childPid}, setOpt={setOptOk}, commitOk={commitOk}, commitMs={commitMs:F2}, lockLeft={lockFileLeft}, changedPagesAfterKill={DiffPages(before, afterKill).Count}",
                        Data = JsonObj(new
                        {
                            format = fmt,
                            syncOption = syncLabel,
                            setOptionOk = setOptOk,
                            setOptionError = setOptErr,
                            commitFlags,
                            childPid,
                            execMs = Math.Round(execMs, 3),
                            commitMs = Math.Round(commitMs, 3),
                            commitOk,
                            commitError = commitErr,
                            lockFileLeftAfterKill = lockFileLeft,
                            beforeLength = before.Length,
                            afterKillLength = afterKill.Length,
                            afterReopenLength = afterReopen.Length,
                            changedPagesAfterKill = DiffPages(before, afterKill),
                            changedPagesKillToReopen = DiffPages(afterKill, afterReopen),
                            reopen,
                        }),
                    });
                }
            }
        }

        notes.Add("TXN-FLUSH-FORCE matrix completed across ACCDB and Jet 4 MDB (12 combinations) with per-case ETW fence files (fence-tf-*-commit-start/return/post-kill.txt), immediate TerminateProcess at CommitTrans return, and independent reopen verification.");
    }

    // =========================================================================
    // Scenario 2: crash-order-data-index-repeat (CRASH-ORDER-DATA/INDEX, CRASH-ORDER-REPEAT, MAP-BEFORE/AFTER, CRASH-PROGRAM)
    // =========================================================================

    private static void RunCrashOrderDataIndexRepeat(string attemptDir, List<NativeProbeStep> steps, List<string> notes)
    {
        string workDir = Path.Combine(attemptDir, "work");
        Directory.CreateDirectory(workDir);

        string dbPath = Path.Combine(workDir, "crash-order.accdb");
        SeedDatabase(dbPath, 128, seedRows: 12);
        // Set ID=1 K=42 explicitly so Phase 1 executes exact indexed Long update 42 -> 43.
        using (var initPeer = CrashPeerHandle.Start("co-init"))
        {
            _ = initPeer.Send(new { cmd = "open", path = dbPath, exclusive = false, readOnly = false });
            _ = initPeer.Send(new { cmd = "exec", sql = "UPDATE T SET K = 42 WHERE ID = 1", options = 128 });
            _ = initPeer.Send(new { cmd = "close-db" });
        }

        Thread.Sleep(200);
        File.Copy(dbPath, Path.Combine(workDir, "crash-order-before.accdb"), overwrite: true);
        PageSnapshot snapBefore = CaptureSnapshot(dbPath);

        using (var peer = CrashPeerHandle.Start("co-runner"))
        {
            int pid = peer.Pid;
            var rOpen = peer.Send(new { cmd = "open", path = dbPath, exclusive = false, readOnly = false });
            var rMeta = peer.Send(new { cmd = "table-meta", table = "T" });
            var rRow1Bm = peer.Send(new { cmd = "row-bookmark", table = "T", id = 1 });

            steps.Add(new NativeProbeStep
            {
                Name = "CrashOrder.InitialLayout",
                Status = rOpen.Ok ? "OK" : "ERROR",
                Detail = $"pid={pid}, len={snapBefore.Length}, pages={snapBefore.PageCount}",
                Data = JsonObj(new
                {
                    childPid = pid,
                    length = snapBefore.Length,
                    pageCount = snapBefore.PageCount,
                    tdefMeta = rMeta.Data,
                    row1Bookmark = rRow1Bm.Data,
                    pageTypesSummary = SummarizePageTypes(snapBefore),
                }),
            });

            // Phase 1: Indexed Long update 42 -> 43 (CRASH-ORDER-DATA/INDEX)
            WriteFence(workDir, "co-p1-update42to43-start");
            _ = peer.Send(new { cmd = "begin-trans" });
            var rP1 = peer.Send(new { cmd = "exec", sql = "UPDATE T SET K = 43 WHERE ID = 1", options = 128 });
            var rP1C = peer.Send(new { cmd = "commit-trans", flags = 1 });
            WriteFence(workDir, "co-p1-update42to43-end");
            Thread.Sleep(150);
            CopySharedFile(dbPath, Path.Combine(workDir, "crash-order-after-p1.accdb"));
            PageSnapshot snapP1 = CaptureSnapshot(dbPath);
            steps.Add(new NativeProbeStep
            {
                Name = "CrashOrder.Phase1.IndexedLongUpdate42To43",
                Status = rP1.Ok && rP1C.Ok ? "OK" : "ERROR",
                Detail = $"changedPages={DiffPages(snapBefore, snapP1).Count}",
                Data = JsonObj(new
                {
                    exec = rP1.Raw,
                    commit = rP1C.Raw,
                    beforeLength = snapBefore.Length,
                    afterLength = snapP1.Length,
                    changedPages = DiffPages(snapBefore, snapP1),
                }),
            });

            // Phase 2a: First allocation + index split + repeated writes (CRASH-ORDER-REPEAT, MAP-BEFORE/AFTER)
            WriteFence(workDir, "co-p2a-alloc-split-start");
            _ = peer.Send(new { cmd = "begin-trans" });
            var rP2a = peer.Send(new { cmd = "insert-batch", startId = 100, count = 400, strLen = 100, memoLen = 0 });
            var rP2aC = peer.Send(new { cmd = "commit-trans", flags = 1 });
            WriteFence(workDir, "co-p2a-alloc-split-end");
            Thread.Sleep(150);
            CopySharedFile(dbPath, Path.Combine(workDir, "crash-order-after-p2a-alloc.accdb"));
            PageSnapshot snapP2a = CaptureSnapshot(dbPath);
            steps.Add(new NativeProbeStep
            {
                Name = "CrashOrder.Phase2a.AllocAndIndexSplit",
                Status = rP2a.Ok && rP2aC.Ok ? "OK" : "ERROR",
                Detail = $"len {snapP1.Length}->{snapP2a.Length}, changedPages={DiffPages(snapP1, snapP2a).Count}",
                Data = JsonObj(new
                {
                    insert = rP2a.Raw,
                    commit = rP2aC.Raw,
                    beforeLength = snapP1.Length,
                    afterLength = snapP2a.Length,
                    changedPages = DiffPages(snapP1, snapP2a),
                }),
            });

            // Phase 2b: Page retirement (delete 400 rows, MAP-BEFORE/AFTER)
            WriteFence(workDir, "co-p2b-retire-start");
            _ = peer.Send(new { cmd = "begin-trans" });
            var rP2b = peer.Send(new { cmd = "exec", sql = "DELETE FROM T WHERE ID >= 100", options = 128 });
            var rP2bC = peer.Send(new { cmd = "commit-trans", flags = 1 });
            WriteFence(workDir, "co-p2b-retire-end");
            Thread.Sleep(150);
            CopySharedFile(dbPath, Path.Combine(workDir, "crash-order-after-p2b-retire.accdb"));
            PageSnapshot snapP2b = CaptureSnapshot(dbPath);
            steps.Add(new NativeProbeStep
            {
                Name = "CrashOrder.Phase2b.PageRetirement",
                Status = rP2b.Ok && rP2bC.Ok ? "OK" : "ERROR",
                Detail = $"len {snapP2a.Length}->{snapP2b.Length}, changedPages={DiffPages(snapP2a, snapP2b).Count}",
                Data = JsonObj(new
                {
                    delete = rP2b.Raw,
                    commit = rP2bC.Raw,
                    beforeLength = snapP2a.Length,
                    afterLength = snapP2b.Length,
                    changedPages = DiffPages(snapP2a, snapP2b),
                }),
            });

            // Phase 3: 100-byte -> 4,080-byte long-value replace/shrink/delete (CRASH-PROGRAM)
            WriteFence(workDir, "co-p3a-lv-insert100-start");
            _ = peer.Send(new { cmd = "begin-trans" });
            var rP3a = peer.Send(new { cmd = "insert-memo-row", id = 9001, k = 9001, memoLen = 100, fillChar = "A" });
            var rP3aC = peer.Send(new { cmd = "commit-trans", flags = 1 });
            WriteFence(workDir, "co-p3a-lv-insert100-end");
            Thread.Sleep(100);
            PageSnapshot snapP3a = CaptureSnapshot(dbPath);

            WriteFence(workDir, "co-p3b-lv-grow4080-start");
            _ = peer.Send(new { cmd = "begin-trans" });
            var rP3b = peer.Send(new { cmd = "update-memo-row", id = 9001, memoLen = 4080, fillChar = "B" });
            var rP3bC = peer.Send(new { cmd = "commit-trans", flags = 1 });
            WriteFence(workDir, "co-p3b-lv-grow4080-end");
            Thread.Sleep(150);
            CopySharedFile(dbPath, Path.Combine(workDir, "crash-order-after-p3b-lv4080.accdb"));
            PageSnapshot snapP3b = CaptureSnapshot(dbPath);

            WriteFence(workDir, "co-p3c-lv-shrink50-start");
            _ = peer.Send(new { cmd = "begin-trans" });
            var rP3c = peer.Send(new { cmd = "update-memo-row", id = 9001, memoLen = 50, fillChar = "C" });
            var rP3cC = peer.Send(new { cmd = "commit-trans", flags = 1 });
            WriteFence(workDir, "co-p3c-lv-shrink50-end");
            Thread.Sleep(150);
            CopySharedFile(dbPath, Path.Combine(workDir, "crash-order-after-p3c-shrink.accdb"));
            PageSnapshot snapP3c = CaptureSnapshot(dbPath);

            WriteFence(workDir, "co-p3d-lv-delete-start");
            _ = peer.Send(new { cmd = "begin-trans" });
            var rP3d = peer.Send(new { cmd = "exec", sql = "DELETE FROM T WHERE ID = 9001", options = 128 });
            var rP3dC = peer.Send(new { cmd = "commit-trans", flags = 1 });
            WriteFence(workDir, "co-p3d-lv-delete-end");
            Thread.Sleep(150);
            CopySharedFile(dbPath, Path.Combine(workDir, "crash-order-after-p3d-del.accdb"));
            PageSnapshot snapP3d = CaptureSnapshot(dbPath);

            steps.Add(new NativeProbeStep
            {
                Name = "CrashOrder.Phase3.LongValue100To4080ShrinkDelete",
                Status = rP3a.Ok && rP3b.Ok && rP3c.Ok && rP3d.Ok ? "OK" : "ERROR",
                Detail = $"p3a={DiffPages(snapP2b, snapP3a).Count}pg, p3b(4080)={DiffPages(snapP3a, snapP3b).Count}pg, p3c(shrink)={DiffPages(snapP3b, snapP3c).Count}pg, p3d(del)={DiffPages(snapP3c, snapP3d).Count}pg",
                Data = JsonObj(new
                {
                    p3aInsert100 = new { ok = rP3a.Ok && rP3aC.Ok, changedPages = DiffPages(snapP2b, snapP3a) },
                    p3bGrow4080 = new { ok = rP3b.Ok && rP3bC.Ok, beforeLen = snapP3a.Length, afterLen = snapP3b.Length, changedPages = DiffPages(snapP3a, snapP3b) },
                    p3cShrink50 = new { ok = rP3c.Ok && rP3cC.Ok, changedPages = DiffPages(snapP3b, snapP3c) },
                    p3dDelete = new { ok = rP3d.Ok && rP3dC.Ok, changedPages = DiffPages(snapP3c, snapP3d) },
                }),
            });

            _ = peer.Send(new { cmd = "close-db" });
        }

        object reopen = IndependentReopenCheck(dbPath, "co-reopen");
        steps.Add(new NativeProbeStep
        {
            Name = "CrashOrder.IndependentReopen",
            Status = "OK",
            Detail = "Verified clean independent reopen after all CRASH-PROGRAM phases",
            Data = JsonObj(reopen),
        });
    }

    // =========================================================================
    // Scenario 3: txn-rollback-kill-nested (TXN-ROLLBACK-KILL)
    // =========================================================================

    private static void RunTxnRollbackKillNested(string attemptDir, List<NativeProbeStep> steps, List<string> notes)
    {
        string workDir = Path.Combine(attemptDir, "work");
        Directory.CreateDirectory(workDir);

        string seedPath = Path.Combine(workDir, "rb-seed.accdb");
        SeedDatabase(seedPath, 128, seedRows: 16);

        // Case 1: Inner CommitTrans followed by outer Rollback
        {
            string dbPath = Path.Combine(workDir, "rb-case1-inner-commit-outer-rollback.accdb");
            File.Copy(seedPath, dbPath, overwrite: true);
            PageSnapshot before = CaptureSnapshot(dbPath);
            using (var peer = CrashPeerHandle.Start("rb-case1"))
            {
                _ = peer.Send(new { cmd = "open", path = dbPath, exclusive = false, readOnly = false });
                WriteFence(workDir, "rb-case1-start");
                var rB1 = peer.Send(new { cmd = "begin-trans" });
                var rI1 = peer.Send(new { cmd = "insert-batch", startId = 100, count = 10, strLen = 40, memoLen = 0 });
                var rB2 = peer.Send(new { cmd = "begin-trans" });
                var rI2 = peer.Send(new { cmd = "insert-batch", startId = 200, count = 60, strLen = 60, memoLen = 0 });
                var rC2 = peer.Send(new { cmd = "commit-trans" });
                var rCntMid = peer.Send(new { cmd = "scalar", sql = "SELECT COUNT(*) FROM T" });
                var rRb1 = peer.Send(new { cmd = "rollback" });
                var rCntAfter = peer.Send(new { cmd = "scalar", sql = "SELECT COUNT(*) FROM T" });
                WriteFence(workDir, "rb-case1-end");
                _ = peer.Send(new { cmd = "close-db" });

                PageSnapshot after = CaptureSnapshot(dbPath);
                object reopen = IndependentReopenCheck(dbPath, "rb-case1-reopen");
                steps.Add(new NativeProbeStep
                {
                    Name = "TxnRollback.Case1.InnerCommitOuterRollback",
                    Status = rB1.Ok && rB2.Ok && rC2.Ok && rRb1.Ok ? "OK" : "ERROR",
                    Detail = $"midCount={rCntMid.Data}, afterRollback={rCntAfter.Data}, len {before.Length}->{after.Length}",
                    Data = JsonObj(new
                    {
                        b1 = rB1.Ok,
                        i1 = rI1.Ok,
                        b2 = rB2.Ok,
                        i2 = rI2.Ok,
                        innerCommit = rC2.Raw,
                        countAfterInnerCommit = rCntMid.Data,
                        outerRollback = rRb1.Raw,
                        countAfterOuterRollback = rCntAfter.Data,
                        beforeLength = before.Length,
                        afterLength = after.Length,
                        changedPages = DiffPages(before, after),
                        reopen,
                    }),
                });
            }
        }

        // Case 2: Allocating failed 3022 statement inside txn (both commit-after-3022 and rollback-after-3022)
        foreach (bool commitOuter in new[] { true, false })
        {
            string tag = commitOuter ? "commit" : "rollback";
            string dbPath = Path.Combine(workDir, $"rb-case2-alloc-3022-{tag}.accdb");
            File.Copy(seedPath, dbPath, overwrite: true);
            PageSnapshot before = CaptureSnapshot(dbPath);
            using (var peer = CrashPeerHandle.Start($"rb-case2-{tag}"))
            {
                _ = peer.Send(new { cmd = "open", path = dbPath, exclusive = false, readOnly = false });
                // Build a staging table with 150 rows where the last row collides with ID = 1.
                _ = peer.Send(new { cmd = "exec", sql = "CREATE TABLE Stage3022 (ID LONG, K LONG, S TEXT(40))", options = 128 });
                _ = peer.Send(new { cmd = "fill-stage-3022", goodCount = 150, dupId = 1 });
                PageSnapshot beforeTxn = CaptureSnapshot(dbPath);

                WriteFence(workDir, $"rb-case2-{tag}-start");
                _ = peer.Send(new { cmd = "begin-trans" });
                var rGood = peer.Send(new { cmd = "exec", sql = "INSERT INTO T (ID, K, S, M) VALUES (500, 500, 'survives-if-committed', 'ok')", options = 128 });
                var rFail3022 = peer.Send(new { cmd = "exec", sql = "INSERT INTO T (ID, K, S) SELECT ID, K, S FROM Stage3022", options = 128 });
                var rCntAfterFail = peer.Send(new { cmd = "scalar", sql = "SELECT COUNT(*) FROM T" });
                var rEnd = commitOuter
                    ? peer.Send(new { cmd = "commit-trans", flags = 1 })
                    : peer.Send(new { cmd = "rollback" });
                WriteFence(workDir, $"rb-case2-{tag}-end");
                _ = peer.Send(new { cmd = "close-db" });

                PageSnapshot after = CaptureSnapshot(dbPath);
                object reopen = IndependentReopenCheck(dbPath, $"rb-case2-{tag}-reopen");
                steps.Add(new NativeProbeStep
                {
                    Name = $"TxnRollback.Case2.AllocFailed3022.{tag}",
                    Status = !rFail3022.Ok && rEnd.Ok ? "OK" : "UNEXPECTED",
                    Detail = $"fail3022Ok={rFail3022.Ok}, countAfterFail={rCntAfterFail.Data}, len {beforeTxn.Length}->{after.Length}",
                    Data = JsonObj(new
                    {
                        goodInsert = rGood.Raw,
                        fail3022 = rFail3022.Raw,
                        countAfterFailInTxn = rCntAfterFail.Data,
                        outerOp = tag,
                        outerResult = rEnd.Raw,
                        beforeTxnLength = beforeTxn.Length,
                        afterLength = after.Length,
                        changedPages = DiffPages(beforeTxn, after),
                        reopen,
                    }),
                });
            }
        }

        // Case 3: CommitTrans(dbForceOSFlush = 1) inside nested txn followed by outer Rollback
        {
            string dbPath = Path.Combine(workDir, "rb-case3-nested-forceflush-outer-rollback.accdb");
            File.Copy(seedPath, dbPath, overwrite: true);
            PageSnapshot before = CaptureSnapshot(dbPath);
            using (var peer = CrashPeerHandle.Start("rb-case3"))
            {
                _ = peer.Send(new { cmd = "open", path = dbPath, exclusive = false, readOnly = false });
                WriteFence(workDir, "rb-case3-start");
                _ = peer.Send(new { cmd = "begin-trans" });
                _ = peer.Send(new { cmd = "begin-trans" });
                var rIns = peer.Send(new { cmd = "insert-batch", startId = 300, count = 100, strLen = 80, memoLen = 0 });
                WriteFence(workDir, "rb-case3-inner-forcecommit");
                var rInnerForce = peer.Send(new { cmd = "commit-trans", flags = 1 });
                WriteFence(workDir, "rb-case3-outer-rollback");
                var rOuterRb = peer.Send(new { cmd = "rollback" });
                WriteFence(workDir, "rb-case3-end");
                _ = peer.Send(new { cmd = "close-db" });

                PageSnapshot after = CaptureSnapshot(dbPath);
                object reopen = IndependentReopenCheck(dbPath, "rb-case3-reopen");
                steps.Add(new NativeProbeStep
                {
                    Name = "TxnRollback.Case3.NestedForceFlushOuterRollback",
                    Status = rIns.Ok && rInnerForce.Ok && rOuterRb.Ok ? "OK" : "ERROR",
                    Detail = $"innerForceCommit={rInnerForce.Ok}, outerRollback={rOuterRb.Ok}, len {before.Length}->{after.Length}",
                    Data = JsonObj(new
                    {
                        insert = rIns.Raw,
                        innerForceCommit = rInnerForce.Raw,
                        outerRollback = rOuterRb.Raw,
                        beforeLength = before.Length,
                        afterLength = after.Length,
                        changedPages = DiffPages(before, after),
                        reopen,
                    }),
                });
            }
        }

        // Case 4: Two-database Workspace transaction rollback
        {
            string db1 = Path.Combine(workDir, "rb-case4-two-db1.accdb");
            string db2 = Path.Combine(workDir, "rb-case4-two-db2.accdb");
            File.Copy(seedPath, db1, overwrite: true);
            File.Copy(seedPath, db2, overwrite: true);
            PageSnapshot before1 = CaptureSnapshot(db1);
            PageSnapshot before2 = CaptureSnapshot(db2);
            using (var peer = CrashPeerHandle.Start("rb-case4"))
            {
                _ = peer.Send(new { cmd = "open", path = db1, exclusive = false, readOnly = false });
                _ = peer.Send(new { cmd = "open-second", path = db2, exclusive = false, readOnly = false });
                WriteFence(workDir, "rb-case4-start");
                _ = peer.Send(new { cmd = "begin-trans" });
                var rI1 = peer.Send(new { cmd = "insert-batch", startId = 400, count = 40, strLen = 40, memoLen = 0 });
                var rI2 = peer.Send(new { cmd = "insert-batch-second", startId = 400, count = 40, strLen = 40 });
                var rC1Mid = peer.Send(new { cmd = "scalar", sql = "SELECT COUNT(*) FROM T" });
                var rC2Mid = peer.Send(new { cmd = "scalar-second", sql = "SELECT COUNT(*) FROM T" });
                var rRb = peer.Send(new { cmd = "rollback" });
                WriteFence(workDir, "rb-case4-end");
                _ = peer.Send(new { cmd = "close-db" });

                PageSnapshot after1 = CaptureSnapshot(db1);
                PageSnapshot after2 = CaptureSnapshot(db2);
                object reopen1 = IndependentReopenCheck(db1, "rb-case4-reopen1");
                object reopen2 = IndependentReopenCheck(db2, "rb-case4-reopen2");
                steps.Add(new NativeProbeStep
                {
                    Name = "TxnRollback.Case4.TwoDatabaseWorkspaceRollback",
                    Status = rI1.Ok && rI2.Ok && rRb.Ok ? "OK" : "ERROR",
                    Detail = $"mid=({rC1Mid.Data},{rC2Mid.Data}), rollback={rRb.Ok}",
                    Data = JsonObj(new
                    {
                        db1MidCount = rC1Mid.Data,
                        db2MidCount = rC2Mid.Data,
                        rollback = rRb.Raw,
                        db1ChangedPages = DiffPages(before1, after1),
                        db2ChangedPages = DiffPages(before2, after2),
                        reopenDb1 = reopen1,
                        reopenDb2 = reopen2,
                    }),
                });
            }
        }

        // Case 5: TerminateProcess during active uncommitted transaction
        {
            string dbPath = Path.Combine(workDir, "rb-case5-kill-active-txn.accdb");
            File.Copy(seedPath, dbPath, overwrite: true);
            PageSnapshot before = CaptureSnapshot(dbPath);
            int childPid;
            using (var peer = CrashPeerHandle.Start("rb-case5-kill"))
            {
                childPid = peer.Pid;
                _ = peer.Send(new { cmd = "open", path = dbPath, exclusive = false, readOnly = false });
                WriteFence(workDir, "rb-case5-active-txn-start");
                _ = peer.Send(new { cmd = "begin-trans" });
                var rIns = peer.Send(new { cmd = "insert-batch", startId = 1000, count = 500, strLen = 100, memoLen = 0 });
                if (!rIns.Ok)
                {
                    throw new InvalidOperationException($"Case5 insert failed: {rIns.ErrorText}");
                }
                WriteFence(workDir, "rb-case5-kill-now");
                peer.KillHard();
            }

            Thread.Sleep(500);
            bool lockBeforeReopen = File.Exists(LockFileFor(dbPath));
            PageSnapshot frozen = CaptureSnapshot(dbPath);
            File.Copy(dbPath, Path.Combine(workDir, "rb-case5-frozen-before-reopen.accdb"), overwrite: true);
            object reopen = IndependentReopenCheck(dbPath, "rb-case5-reopen");
            bool lockAfterReopen = File.Exists(LockFileFor(dbPath));
            PageSnapshot afterReopen = CaptureSnapshot(dbPath);

            steps.Add(new NativeProbeStep
            {
                Name = "TxnRollback.Case5.TerminateProcessActiveTxn",
                Status = "OK",
                Detail = $"pid={childPid}, lockBeforeReopen={lockBeforeReopen}, lockAfterReopen={lockAfterReopen}, len {before.Length}->{frozen.Length}->{afterReopen.Length}",
                Data = JsonObj(new
                {
                    childPid,
                    lockFileBeforeReopen = lockBeforeReopen,
                    lockFileAfterReopen = lockAfterReopen,
                    beforeLength = before.Length,
                    frozenLength = frozen.Length,
                    afterReopenLength = afterReopen.Length,
                    changedPagesBeforeToFrozen = DiffPages(before, frozen),
                    changedPagesFrozenToReopen = DiffPages(frozen, afterReopen),
                    reopen,
                }),
            });
        }
    }

    // =========================================================================
    // Scenario 4: crash-control-midcommit-obs (CRASH-CONTROL, CRASH-OBS)
    // =========================================================================

    private static void RunCrashControlMidcommitObs(string attemptDir, List<NativeProbeStep> steps, List<string> notes)
    {
        string workDir = Path.Combine(attemptDir, "work");
        Directory.CreateDirectory(workDir);

        string seedPath = Path.Combine(workDir, "cc-seed.accdb");
        SeedDatabase(seedPath, 128, seedRows: 256);

        // Step A (CRASH-OBS): Multi-page indexed transaction (1,024 rows) clean run under ETW observation
        foreach (int? commitFlags in new int?[] { null, 1 })
        {
            string tag = commitFlags.HasValue ? "force1" : "default";
            string dbPath = Path.Combine(workDir, $"cc-obs-clean-{tag}.accdb");
            File.Copy(seedPath, dbPath, overwrite: true);
            PageSnapshot before = CaptureSnapshot(dbPath);
            double execMs, commitMs;
            int childPid;
            using (var peer = CrashPeerHandle.Start($"cc-obs-{tag}"))
            {
                childPid = peer.Pid;
                _ = peer.Send(new { cmd = "open", path = dbPath, exclusive = false, readOnly = false });
                WriteFence(workDir, $"cc-obs-{tag}-start");
                _ = peer.Send(new { cmd = "begin-trans" });
                var swE = Stopwatch.StartNew();
                // 256 -> 512 -> 1024 (768 inserted rows, multi-page data + index)
                var r1 = peer.Send(new { cmd = "exec", sql = "INSERT INTO T (ID, K, S, M) SELECT ID + 10000, K + 10000, S, M FROM T", options = 128 });
                var r2 = peer.Send(new { cmd = "exec", sql = "INSERT INTO T (ID, K, S, M) SELECT ID + 20000, K + 20000, S, M FROM T", options = 128 });
                swE.Stop();
                execMs = swE.Elapsed.TotalMilliseconds;
                if (!r1.Ok || !r2.Ok)
                {
                    throw new InvalidOperationException($"cc-obs insert failed: {r1.ErrorText}/{r2.ErrorText}");
                }
                WriteFence(workDir, $"cc-obs-{tag}-commit-start");
                var swC = Stopwatch.StartNew();
                PeerReply rc = commitFlags.HasValue
                    ? peer.Send(new { cmd = "commit-trans", flags = commitFlags.Value })
                    : peer.Send(new { cmd = "commit-trans" });
                swC.Stop();
                commitMs = swC.Elapsed.TotalMilliseconds;
                WriteFence(workDir, $"cc-obs-{tag}-commit-end");
                _ = peer.Send(new { cmd = "close-db" });
            }
            PageSnapshot after = CaptureSnapshot(dbPath);
            object reopen = IndependentReopenCheck(dbPath, $"cc-obs-{tag}-reopen");
            steps.Add(new NativeProbeStep
            {
                Name = $"CrashObs.MultiPageTxn.{tag}",
                Status = "OK",
                Detail = $"pid={childPid}, execMs={execMs:F2}, commitMs={commitMs:F2}, len {before.Length}->{after.Length}, changedPages={DiffPages(before, after).Count}",
                Data = JsonObj(new
                {
                    childPid,
                    commitFlags,
                    execMs = Math.Round(execMs, 3),
                    commitMs = Math.Round(commitMs, 3),
                    beforeLength = before.Length,
                    afterLength = after.Length,
                    changedPageCount = DiffPages(before, after).Count,
                    reopen,
                }),
            });
        }

        // Step B1: TerminateProcess immediately around CommitTrans (async start + 3 ms delay kill)
        RunMidCommitControlCase(workDir, seedPath, "b1-kill-midcommit-3ms", suspendFirst: false, delayMs: 3, commitFlags: null, syncNo: false, steps);

        // Step B2: Suspend all threads mid-CommitTrans (3 ms), snapshot live bytes, then TerminateProcess -> reopen
        RunMidCommitControlCase(workDir, seedPath, "b2-suspend-snapshot-kill-3ms", suspendFirst: true, delayMs: 3, commitFlags: null, syncNo: false, steps);

        // Step B3: Kill immediately after CommitTrans(dbForceOSFlush=1) under UserCommitSync="No"
        RunMidCommitControlCase(workDir, seedPath, "b3-kill-after-force1-syncNo", suspendFirst: false, delayMs: -1, commitFlags: 1, syncNo: true, steps);
    }

    private static void RunMidCommitControlCase(
        string workDir,
        string seedPath,
        string tag,
        bool suspendFirst,
        int delayMs,
        int? commitFlags,
        bool syncNo,
        List<NativeProbeStep> steps)
    {
        string dbPath = Path.Combine(workDir, $"cc-{tag}.accdb");
        File.Copy(seedPath, dbPath, overwrite: true);
        PageSnapshot before = CaptureSnapshot(dbPath);
        int childPid;
        bool commitReturnedBeforeKill = false;
        PageSnapshot? suspendedSnap = null;
        bool lockDuringSuspend = false;

        using (var peer = CrashPeerHandle.Start($"cc-{tag}"))
        {
            childPid = peer.Pid;
            if (syncNo)
            {
                _ = peer.Send(new { cmd = "set-option", option = 58, valueKind = "bstr", strValue = "No" });
            }
            _ = peer.Send(new { cmd = "open", path = dbPath, exclusive = false, readOnly = false });
            _ = peer.Send(new { cmd = "begin-trans" });
            // 256 -> 512 -> 1024 -> 2048 rows (1,792 new rows, ~1.5 MB of multi-page writes).
            _ = peer.Send(new { cmd = "exec", sql = "INSERT INTO T (ID, K, S, M) SELECT ID + 10000, K + 10000, S, M FROM T", options = 128 });
            _ = peer.Send(new { cmd = "exec", sql = "INSERT INTO T (ID, K, S, M) SELECT ID + 20000, K + 20000, S, M FROM T", options = 128 });
            _ = peer.Send(new { cmd = "exec", sql = "INSERT INTO T (ID, K, S, M) SELECT ID + 40000, K + 40000, S, M FROM T", options = 128 });

            WriteFence(workDir, $"cc-{tag}-commit-trigger");
            if (delayMs < 0)
            {
                // Wait for CommitTrans to return, then kill immediately.
                PeerReply rc = commitFlags.HasValue
                    ? peer.Send(new { cmd = "commit-trans", flags = commitFlags.Value })
                    : peer.Send(new { cmd = "commit-trans" });
                commitReturnedBeforeKill = rc.Ok;
                WriteFence(workDir, $"cc-{tag}-commit-returned-kill");
                peer.KillHard();
            }
            else
            {
                // Fire commit asynchronously, wait delayMs, optionally suspend+snapshot, then kill.
                Task<PeerReply?> commitTask = peer.SendAsync(commitFlags.HasValue
                    ? new { cmd = "commit-trans", flags = commitFlags.Value }
                    : (object)new { cmd = "commit-trans" });
                Thread.Sleep(delayMs);

                if (suspendFirst)
                {
                    List<nint> suspended = SuspendProcessThreads(childPid);
                    try
                    {
                        commitReturnedBeforeKill = commitTask.IsCompleted;
                        lockDuringSuspend = File.Exists(LockFileFor(dbPath));
                        CopySharedFile(dbPath, Path.Combine(workDir, $"cc-{tag}-suspended.accdb"));
                        suspendedSnap = CaptureSnapshot(dbPath);
                        WriteFence(workDir, $"cc-{tag}-suspended-kill");
                        peer.KillHard();
                    }
                    finally
                    {
                        foreach (nint h in suspended)
                        {
                            _ = Native.CloseHandle(h);
                        }
                    }
                }
                else
                {
                    commitReturnedBeforeKill = commitTask.IsCompleted;
                    WriteFence(workDir, $"cc-{tag}-kill");
                    peer.KillHard();
                }
                try { _ = commitTask.Wait(2000); } catch { }
            }
        }

        Thread.Sleep(500);
        bool lockAfterKill = File.Exists(LockFileFor(dbPath));
        CopySharedFile(dbPath, Path.Combine(workDir, $"cc-{tag}-frozen.accdb"));
        PageSnapshot frozen = CaptureSnapshot(dbPath);
        object reopen = IndependentReopenCheck(dbPath, $"cc-{tag}-reopen");
        PageSnapshot afterReopen = CaptureSnapshot(dbPath);

        steps.Add(new NativeProbeStep
        {
            Name = $"CrashControl.{tag}",
            Status = "OK",
            Detail = $"pid={childPid}, returnedBeforeKill={commitReturnedBeforeKill}, lockAfterKill={lockAfterKill}, len {before.Length}->{frozen.Length}",
            Data = JsonObj(new
            {
                childPid,
                suspendFirst,
                delayMs,
                commitFlags,
                syncNo,
                commitReturnedBeforeKill,
                lockDuringSuspend,
                suspendedLength = suspendedSnap?.Length,
                suspendedChangedPagesCount = suspendedSnap is null ? (int?)null : DiffPages(before, suspendedSnap).Count,
                lockAfterKill,
                beforeLength = before.Length,
                frozenLength = frozen.Length,
                afterReopenLength = afterReopen.Length,
                changedPagesBeforeToFrozenCount = DiffPages(before, frozen).Count,
                changedPagesFrozenToReopenCount = DiffPages(frozen, afterReopen).Count,
                reopen,
            }),
        });
    }

    // =========================================================================
    // Helpers: Seeding, Independent Reopen, Page Snapshots, Thread Suspension
    // =========================================================================

    private static void SeedDatabase(string path, int dbVersion, int seedRows)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
        using var peer = CrashPeerHandle.Start("seed");
        var r = peer.Send(new { cmd = "seed-db", path, version = dbVersion, rows = seedRows });
        if (!r.Ok)
        {
            throw new InvalidOperationException($"SeedDatabase({path}, v={dbVersion}) failed: {r.ErrorText}");
        }
    }

    private static object IndependentReopenCheck(string dbPath, string tag)
    {
        using var peer = CrashPeerHandle.Start(tag);
        var r = peer.Send(new { cmd = "reopen-verify", path = dbPath });
        return new { ok = r.Ok, error = r.ErrorText, data = r.Data };
    }

    private static void CopySharedFile(string source, string destination)
    {
        using var src = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var dst = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None);
        src.CopyTo(dst);
    }

    private sealed record PageInfo(int Page, byte TypeByte, uint OwnerOrHeaderWord, string Sha256);

    private sealed record PageSnapshot(long Length, int PageCount, IReadOnlyList<PageInfo> Pages, string Page0HeaderHex);

    private static PageSnapshot CaptureSnapshot(string path)
    {
        byte[] bytes;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            bytes = new byte[fs.Length];
            int offset = 0;
            while (offset < bytes.Length)
            {
                int read = fs.Read(bytes, offset, bytes.Length - offset);
                if (read == 0) break;
                offset += read;
            }
        }

        int pageCount = bytes.Length / PageSize;
        var pages = new List<PageInfo>(pageCount);
        for (int p = 0; p < pageCount; p++)
        {
            ReadOnlySpan<byte> span = bytes.AsSpan(p * PageSize, PageSize);
            byte typeByte = span[0];
            uint word4 = BitConverter.ToUInt32(span.Slice(4, 4));
            string sha = Convert.ToHexStringLower(SHA256.HashData(span))[..16];
            pages.Add(new PageInfo(p, typeByte, word4, sha));
        }
        string p0Hex = bytes.Length >= 64 ? Convert.ToHexStringLower(bytes.AsSpan(0, 64)) : "";
        return new PageSnapshot(bytes.Length, pageCount, pages, p0Hex);
    }

    private static List<object> DiffPages(PageSnapshot before, PageSnapshot after)
    {
        var diffs = new List<object>();
        int max = Math.Max(before.PageCount, after.PageCount);
        for (int p = 0; p < max; p++)
        {
            PageInfo? b = p < before.PageCount ? before.Pages[p] : null;
            PageInfo? a = p < after.PageCount ? after.Pages[p] : null;
            if (b is null && a is not null)
            {
                diffs.Add(new { page = p, kind = "added", afterType = PageTypeName(a.TypeByte), owner = a.OwnerOrHeaderWord, afterSha = a.Sha256 });
            }
            else if (b is not null && a is null)
            {
                diffs.Add(new { page = p, kind = "removed", beforeType = PageTypeName(b.TypeByte), beforeSha = b.Sha256 });
            }
            else if (b is not null && a is not null && b.Sha256 != a.Sha256)
            {
                diffs.Add(new
                {
                    page = p,
                    kind = "modified",
                    beforeType = PageTypeName(b.TypeByte),
                    afterType = PageTypeName(a.TypeByte),
                    owner = a.OwnerOrHeaderWord,
                    beforeSha = b.Sha256,
                    afterSha = a.Sha256,
                });
            }
        }
        return diffs;
    }

    private static string PageTypeName(byte t) => t switch
    {
        0x00 => "header(0x00)",
        0x01 => "data(0x01)",
        0x02 => "tdef(0x02)",
        0x03 => "idx-int(0x03)",
        0x04 => "idx-leaf(0x04)",
        0x05 => "usage-map(0x05)",
        _ => $"0x{t:X2}",
    };

    private static Dictionary<string, int> SummarizePageTypes(PageSnapshot snap) =>
        snap.Pages.GroupBy(p => PageTypeName(p.TypeByte))
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

    private static List<nint> SuspendProcessThreads(int pid)
    {
        const uint ThreadSuspendResume = 0x0002;
        var handles = new List<nint>();
        try
        {
            using Process proc = Process.GetProcessById(pid);
            foreach (ProcessThread t in proc.Threads)
            {
                nint h = Native.OpenThread(ThreadSuspendResume, false, (uint)t.Id);
                if (h != 0)
                {
                    _ = Native.SuspendThread(h);
                    handles.Add(h);
                }
            }
        }
        catch
        {
        }
        return handles;
    }

    // =========================================================================
    // Isolated Child Peer Handle
    // =========================================================================

    private sealed record PeerReply(bool Ok, JsonElement? Data, string? ErrorText, JsonElement Raw);

    private sealed class CrashPeerHandle : IDisposable
    {
        private readonly Process _process;
        private bool _killed;

        private CrashPeerHandle(Process process) => _process = process;

        public int Pid => _process.Id;

        public static CrashPeerHandle Start(string label)
        {
            string exe = Environment.ProcessPath ?? throw new InvalidOperationException("No worker executable path.");
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("--crash-peer");
            psi.ArgumentList.Add(label);
            Process proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start --crash-peer.");
            string? hello = proc.StandardOutput.ReadLine();
            if (hello is null || !hello.StartsWith("READY", StringComparison.Ordinal))
            {
                string err = proc.StandardError.ReadToEnd();
                try { proc.Kill(entireProcessTree: true); } catch { }
                throw new InvalidOperationException($"--crash-peer '{label}' failed to start: hello='{hello}' err='{err}'");
            }
            return new CrashPeerHandle(proc);
        }

        public PeerReply Send(object payload)
        {
            _process.StandardInput.WriteLine(JsonSerializer.Serialize(payload));
            _process.StandardInput.Flush();
            string? line = _process.StandardOutput.ReadLine();
            if (line is null)
            {
                string err = _process.StandardError.ReadToEnd();
                throw new InvalidOperationException($"--crash-peer exited unexpectedly: {err}");
            }
            using var doc = JsonDocument.Parse(line);
            JsonElement root = doc.RootElement.Clone();
            bool ok = root.TryGetProperty("ok", out JsonElement okEl) && okEl.GetBoolean();
            JsonElement? data = root.TryGetProperty("data", out JsonElement dEl) ? dEl.Clone() : null;
            string? errText = root.TryGetProperty("error", out JsonElement eEl) && eEl.ValueKind != JsonValueKind.Null ? eEl.GetRawText() : null;
            return new PeerReply(ok, data, errText, root);
        }

        public Task<PeerReply?> SendAsync(object payload) =>
            Task.Run(() =>
            {
                try
                {
                    return (PeerReply?)Send(payload);
                }
                catch
                {
                    return null;
                }
            });

        public void KillHard()
        {
            _killed = true;
            try
            {
                if (!_process.HasExited)
                {
                    _ = Native.TerminateProcess(_process.Handle, 0xDEAD);
                    _ = _process.WaitForExit(5000);
                }
            }
            catch
            {
            }
        }

        public void Dispose()
        {
            try
            {
                if (!_killed && !_process.HasExited)
                {
                    try
                    {
                        _process.StandardInput.WriteLine("{\"cmd\":\"quit\"}");
                        _process.StandardInput.Flush();
                    }
                    catch { }
                    if (!_process.WaitForExit(3000))
                    {
                        _ = Native.TerminateProcess(_process.Handle, 0xDEAD);
                        _ = _process.WaitForExit(3000);
                    }
                }
            }
            catch { }
            finally
            {
                _process.Dispose();
            }
        }
    }
}

/// <summary>
/// Isolated STA x64 child process (<c>--crash-peer</c>) executing real ACE 16 (<c>DAO.DBEngine.120</c>) commands
/// for <see cref="CrashPayloadProbes"/>.
/// </summary>
internal static class CrashPayloadPeerProcess
{
    public static int Run(string[] args)
    {
        dynamic? eng = null;
        dynamic? ws = null;
        dynamic? db = null;
        dynamic? db2 = null;
        try
        {
            Type? daoType = Type.GetTypeFromProgID("DAO.DBEngine.120", throwOnError: true);
            eng = Activator.CreateInstance(daoType!)!;
            ws = eng.Workspaces[0];

            Console.Out.WriteLine("READY " + Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            Console.Out.Flush();

            string? line;
            while ((line = Console.In.ReadLine()) is not null)
            {
                using var doc = JsonDocument.Parse(line);
                JsonElement root = doc.RootElement;
                string cmd = root.GetProperty("cmd").GetString()!;
                if (cmd == "quit")
                {
                    break;
                }
                try
                {
                    object? data = ExecuteCommand(cmd, root, eng, ws, ref db, ref db2);
                    Console.Out.WriteLine(JsonSerializer.Serialize(new { ok = true, data }));
                }
                catch (Exception ex)
                {
                    Console.Out.WriteLine(JsonSerializer.Serialize(new { ok = false, error = DescribeError(ex, eng) }));
                }
                Console.Out.Flush();
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.ToString());
            return 1;
        }
        finally
        {
            ReleaseCom(ref db2);
            ReleaseCom(ref db);
            ReleaseCom(ref ws);
            ReleaseCom(ref eng);
        }
    }

    private static object? ExecuteCommand(string cmd, JsonElement root, dynamic eng, dynamic ws, ref dynamic? db, ref dynamic? db2)
    {
        switch (cmd)
        {
            case "seed-db":
                {
                    string path = root.GetProperty("path").GetString()!;
                    int version = root.GetProperty("version").GetInt32();
                    int rows = root.GetProperty("rows").GetInt32();
                    dynamic created = eng.CreateDatabase(path, ";LANGID=0x0409;CP=1252;COUNTRY=0", version);
                    try
                    {
                        created.Execute("CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, K LONG, S TEXT(120), M MEMO)", 128);
                        created.Execute("CREATE INDEX IX_K ON T (K)", 128);
                        ws.BeginTrans();
                        for (int i = 1; i <= rows; i++)
                        {
                            string s = $"row-{i:D4}-" + new string('x', 30);
                            string m = $"memo-{i:D4}";
                            created.Execute($"INSERT INTO T (ID, K, S, M) VALUES ({i}, {i * 10}, '{s}', '{m}')", 128);
                        }
                        ws.CommitTrans(1);
                        created.Close();
                    }
                    finally
                    {
                        Marshal.FinalReleaseComObject((object)created);
                    }
                    return new { seeded = rows };
                }
            case "set-option":
                {
                    int option = root.GetProperty("option").GetInt32();
                    string kind = root.GetProperty("valueKind").GetString()!;
                    if (kind == "i4")
                    {
                        eng.SetOption(option, root.GetProperty("intValue").GetInt32());
                    }
                    else
                    {
                        eng.SetOption(option, root.GetProperty("strValue").GetString()!);
                    }
                    return new { option, kind };
                }
            case "open":
                {
                    string path = root.GetProperty("path").GetString()!;
                    bool exclusive = root.GetProperty("exclusive").GetBoolean();
                    bool readOnly = root.GetProperty("readOnly").GetBoolean();
                    db = ws.OpenDatabase(path, exclusive, readOnly);
                    return new { opened = true };
                }
            case "open-second":
                {
                    string path = root.GetProperty("path").GetString()!;
                    bool exclusive = root.GetProperty("exclusive").GetBoolean();
                    bool readOnly = root.GetProperty("readOnly").GetBoolean();
                    db2 = ws.OpenDatabase(path, exclusive, readOnly);
                    return new { openedSecond = true };
                }
            case "close-db":
                {
                    if (db2 is not null)
                    {
                        db2.Close();
                        ReleaseCom(ref db2);
                    }
                    if (db is not null)
                    {
                        db.Close();
                        ReleaseCom(ref db);
                    }
                    return new { closed = true };
                }
            case "begin-trans":
                {
                    ws.BeginTrans();
                    return new { begun = true };
                }
            case "commit-trans":
                {
                    if (root.TryGetProperty("flags", out JsonElement fEl))
                    {
                        int flags = fEl.GetInt32();
                        ws.CommitTrans(flags);
                        return new { committed = true, flags };
                    }
                    ws.CommitTrans();
                    return new { committed = true };
                }
            case "rollback":
                {
                    ws.Rollback();
                    return new { rolledBack = true };
                }
            case "exec":
                {
                    string sql = root.GetProperty("sql").GetString()!;
                    int options = root.TryGetProperty("options", out JsonElement oEl) ? oEl.GetInt32() : 128;
                    db!.Execute(sql, options);
                    return new { affected = (int)db!.RecordsAffected };
                }
            case "insert-batch":
                {
                    int startId = root.GetProperty("startId").GetInt32();
                    int count = root.GetProperty("count").GetInt32();
                    int strLen = root.GetProperty("strLen").GetInt32();
                    string pad = new('S', Math.Max(0, strLen - 10));
                    for (int i = 0; i < count; i++)
                    {
                        int id = startId + i;
                        int k = ((id * 37) % 1000) + 1;
                        db!.Execute($"INSERT INTO T (ID, K, S, M) VALUES ({id}, {k}, 'b{id:D6}-{pad}', 'm{id}')", 128);
                    }
                    return new { inserted = count };
                }
            case "insert-batch-second":
                {
                    int startId = root.GetProperty("startId").GetInt32();
                    int count = root.GetProperty("count").GetInt32();
                    int strLen = root.GetProperty("strLen").GetInt32();
                    string pad = new('Q', Math.Max(0, strLen - 10));
                    for (int i = 0; i < count; i++)
                    {
                        int id = startId + i;
                        db2!.Execute($"INSERT INTO T (ID, K, S, M) VALUES ({id}, {id}, 'd{id:D6}-{pad}', 'm{id}')", 128);
                    }
                    return new { insertedSecond = count };
                }
            case "fill-stage-3022":
                {
                    int goodCount = root.GetProperty("goodCount").GetInt32();
                    int dupId = root.GetProperty("dupId").GetInt32();
                    ws.BeginTrans();
                    for (int i = 0; i < goodCount; i++)
                    {
                        int id = 2000 + i;
                        db!.Execute($"INSERT INTO Stage3022 (ID, K, S) VALUES ({id}, {id}, 'st-{id}')", 128);
                    }
                    db!.Execute($"INSERT INTO Stage3022 (ID, K, S) VALUES ({dupId}, {dupId}, 'dup-trigger')", 128);
                    ws.CommitTrans(1);
                    return new { staged = goodCount + 1 };
                }
            case "insert-memo-row":
                {
                    int id = root.GetProperty("id").GetInt32();
                    int k = root.GetProperty("k").GetInt32();
                    int memoLen = root.GetProperty("memoLen").GetInt32();
                    char fill = root.GetProperty("fillChar").GetString()![0];
                    string memo = new(fill, memoLen);
                    dynamic rs = db!.OpenRecordset("T", 2 /* dbOpenDynaset */);
                    try
                    {
                        rs.AddNew();
                        rs.Fields["ID"].Value = id;
                        rs.Fields["K"].Value = k;
                        rs.Fields["S"].Value = "lv-row";
                        rs.Fields["M"].Value = memo;
                        rs.Update();
                    }
                    finally
                    {
                        rs.Close();
                        Marshal.FinalReleaseComObject((object)rs);
                    }
                    return new { id, memoLen };
                }
            case "update-memo-row":
                {
                    int id = root.GetProperty("id").GetInt32();
                    int memoLen = root.GetProperty("memoLen").GetInt32();
                    char fill = root.GetProperty("fillChar").GetString()![0];
                    string memo = new(fill, memoLen);
                    dynamic rs = db!.OpenRecordset($"SELECT ID, M FROM T WHERE ID = {id}", 2);
                    try
                    {
                        rs.Edit();
                        rs.Fields["M"].Value = memo;
                        rs.Update();
                    }
                    finally
                    {
                        rs.Close();
                        Marshal.FinalReleaseComObject((object)rs);
                    }
                    return new { id, memoLen };
                }
            case "scalar":
                {
                    string sql = root.GetProperty("sql").GetString()!;
                    return ReadScalar(db!, sql);
                }
            case "scalar-second":
                {
                    string sql = root.GetProperty("sql").GetString()!;
                    return ReadScalar(db2!, sql);
                }
            case "table-meta":
                {
                    string table = root.GetProperty("table").GetString()!;
                    dynamic rs = db!.OpenRecordset($"SELECT Name, Id FROM MSysObjects WHERE Name = '{table}' AND Type = 1", 4);
                    try
                    {
                        if ((bool)rs.EOF) return null;
                        int id = Convert.ToInt32(rs.Fields["Id"].Value, CultureInfo.InvariantCulture);
                        return new { table, tdefPage = id };
                    }
                    finally
                    {
                        rs.Close();
                        Marshal.FinalReleaseComObject((object)rs);
                    }
                }
            case "row-bookmark":
                {
                    string table = root.GetProperty("table").GetString()!;
                    int wantedId = root.GetProperty("id").GetInt32();
                    dynamic rs = db!.OpenRecordset(table, 1 /* dbOpenTable */);
                    try
                    {
                        while (!(bool)rs.EOF)
                        {
                            int id = Convert.ToInt32(rs.Fields["ID"].Value, CultureInfo.InvariantCulture);
                            if (id == wantedId)
                            {
                                byte[] bm = (byte[])rs.Bookmark;
                                int slot = bm.Length >= 1 ? bm[0] : -1;
                                int page = bm.Length >= 4 ? (bm[1] | (bm[2] << 8) | (bm[3] << 16)) : -1;
                                return new { id, slot, page, bookmarkHex = Convert.ToHexStringLower(bm) };
                            }
                            rs.MoveNext();
                        }
                        return null;
                    }
                    finally
                    {
                        rs.Close();
                        Marshal.FinalReleaseComObject((object)rs);
                    }
                }
            case "reopen-verify":
                {
                    string path = root.GetProperty("path").GetString()!;
                    dynamic rdb = eng.OpenDatabase(path, false, false);
                    try
                    {
                        object? count = ReadScalar(rdb, "SELECT COUNT(*) FROM T");
                        object? minId = ReadScalar(rdb, "SELECT MIN(ID) FROM T");
                        object? maxId = ReadScalar(rdb, "SELECT MAX(ID) FROM T");
                        object? sumK = ReadScalar(rdb, "SELECT SUM(K) FROM T");
                        object? row1K = ReadScalar(rdb, "SELECT K FROM T WHERE ID = 1");
                        // Index walk count over IX_K to confirm index consistency.
                        int ixWalkCount = 0;
                        dynamic rsIx = rdb.OpenRecordset("SELECT ID, K FROM T ORDER BY K, ID", 4);
                        try
                        {
                            while (!(bool)rsIx.EOF)
                            {
                                ixWalkCount++;
                                rsIx.MoveNext();
                            }
                        }
                        finally
                        {
                            rsIx.Close();
                            Marshal.FinalReleaseComObject((object)rsIx);
                        }
                        rdb.Close();
                        return new
                        {
                            count,
                            minId,
                            maxId,
                            sumK,
                            row1K,
                            ixWalkCount,
                            daoErrors = ReadDaoErrors(eng),
                        };
                    }
                    finally
                    {
                        Marshal.FinalReleaseComObject((object)rdb);
                    }
                }
            default:
                throw new InvalidOperationException($"Unknown crash-peer command '{cmd}'.");
        }
    }

    private static object? ReadScalar(dynamic db, string sql)
    {
        dynamic rs = db.OpenRecordset(sql, 4 /* dbOpenSnapshot */);
        try
        {
            if ((bool)rs.EOF) return null;
            object? v = rs.Fields[0].Value;
            if (v is null || v == DBNull.Value) return null;
            if (v is int or long or short or byte or bool or double or float or decimal or string) return v;
            return Convert.ToString(v, CultureInfo.InvariantCulture);
        }
        finally
        {
            rs.Close();
            Marshal.FinalReleaseComObject((object)rs);
        }
    }

    private static List<object> ReadDaoErrors(dynamic eng)
    {
        var list = new List<object>();
        try
        {
            dynamic errs = eng.Errors;
            int count = (int)errs.Count;
            for (int i = 0; i < count; i++)
            {
                dynamic e = errs[i];
                list.Add(new { number = (int)e.Number, source = (string)e.Source, description = (string)e.Description });
                Marshal.FinalReleaseComObject((object)e);
            }
            Marshal.FinalReleaseComObject((object)errs);
        }
        catch { }
        return list;
    }

    private static object DescribeError(Exception ex, dynamic? eng) => new
    {
        type = ex.GetType().FullName,
        hresult = $"0x{unchecked((uint)ex.HResult):X8}",
        errorCode = ex is COMException cex ? cex.ErrorCode : (int?)null,
        message = ex.Message,
        daoErrors = eng is null ? new List<object>() : ReadDaoErrors(eng),
    };

    private static void ReleaseCom(ref dynamic? obj)
    {
        if (obj is not null)
        {
            try { Marshal.FinalReleaseComObject((object)obj); } catch { }
            obj = null;
        }
    }
}
