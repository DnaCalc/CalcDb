using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using CalcDb.Evidence;
using Microsoft.Win32.SafeHandles;

namespace CalcDb.Oracle.Worker;

/// <summary>
/// Live Windows x64 multi-process oracle probes for <c>P0.7</c> (<c>probes/r-lock-mixed-engine/</c>,
/// <c>II-09 §20</c>, <c>R-LOCK-2/3/4</c>): spawns real isolated x64 child processes (<c>--mixed-lock-peer</c>)
/// running either real ACE 16 (<c>DAO.DBEngine.120</c> / <c>ADODB.Connection</c>) or published
/// <c>artifacts/native/CalcDb.dll</c> (<c>CalcDb.DBEngine</c> via SxS <c>CalcDb.Own.manifest</c>, zero HKCU mutation),
/// performs Win32 <c>LockFileEx</c> bisection scans across <c>[0, 2^62)</c> (distinguishing shared vs exclusive locks),
/// captures exact <c>.laccdb</c>/<c>.ldb</c> slot records, page/TDEF numbers, Page 1 allocation bits, and verifies
/// <c>READ-REFRESH</c>, <c>READ-ID</c>, <c>READ-SCHEMA</c>, <c>WRITE-REBASE</c>, <c>WRITE-ALLOC/LV</c>,
/// <c>WRITE-PROMOTE</c>, and <c>WRITE-FAIL</c> across <c>ACE/ACE</c>, <c>ACE/CalcDb</c>, <c>CalcDb/ACE</c>, and
/// <c>CalcDb/CalcDb</c>.
/// </summary>
internal static unsafe class MixedLockProbes
{
    private static readonly string[] TablesTUL = ["T", "U", "L"];
    private static readonly int[] Ids1264 = [1, 2, 64];
    private static readonly int[] Ids12999 = [1, 2, 999];
    private static readonly string[] FieldsIdV = ["ID", "V"];
    private static readonly string[] FieldsV = ["V"];
    private static readonly string[] FieldsIdNV = ["ID", "N", "V"];
    public static NativeProbeEvent Run(int seq, string programPath, NativeApiProbe probe, string attemptDir, Question question)
    {
        var steps = new List<NativeProbeStep>();
        var notes = new List<string>();
        switch (probe.Scenario)
        {
            case "slot-and-table-ranges":
                RunSlotAndTableRanges(attemptDir, question, steps, notes);
                break;
            case "read-refresh-id-schema":
                RunReadRefreshIdSchema(attemptDir, question, steps, notes);
                break;
            case "write-rebase-alloc-promote":
                RunWriteRebaseAllocPromote(attemptDir, question, steps, notes);
                break;
            case "write-fail-kill":
                RunWriteFailKill(attemptDir, question, steps, notes);
                break;
            default:
                throw new InvalidOperationException($"Unsupported mixed-lock scenario '{probe.Scenario}'.");
        }

        return new NativeProbeEvent
        {
            Seq = seq,
            ProgramPath = programPath,
            Surface = probe.Surface,
            Scenario = probe.Scenario,
            Steps = steps,
            Notes = notes.Count > 0 ? notes : null,
        };
    }

    private static string InputPath(string attemptDir, Question question, string role)
    {
        FixtureInput fi = question.Inputs.First(i => i.Role == role);
        return Path.Combine(attemptDir, "inputs", fi.FileName);
    }

    private static string LockFileFor(string dbPath) =>
        Path.ChangeExtension(dbPath, dbPath.EndsWith(".mdb", StringComparison.OrdinalIgnoreCase) ? ".ldb" : ".laccdb");

    private static JsonElement JsonObj(object value)
    {
        string json = JsonSerializer.Serialize(value);
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    // =========================================================================
    // Scenario 1: slot-and-table-ranges (II-09 §20 Multi-Slot, MDB .ldb, Pessimistic Page/Row & DDL Byte Ranges)
    // =========================================================================

    private static void RunSlotAndTableRanges(string attemptDir, Question question, List<NativeProbeStep> steps, List<string> notes)
    {
        string workDir = Path.Combine(attemptDir, "work");
        Directory.CreateDirectory(workDir);

        string accdbSrc = InputPath(attemptDir, question, "accdb");
        string mdbSrc = InputPath(attemptDir, question, "mdb");

        ProbeFormatLockRanges("accdb", accdbSrc, workDir, steps);
        ProbeFormatLockRanges("mdb", mdbSrc, workDir, steps);

        // Mixed ACE + CalcDb slot coexistence observation on ACCDB
        string mixedPath = Path.Combine(workDir, "slot-mixed-ace-calcdb.accdb");
        string mixedLock = LockFileFor(mixedPath);
        File.Copy(accdbSrc, mixedPath, overwrite: true);
        try
        {
            using var acePeer = PeerHandle.Start("ace", "ace-slot1");
            using var calcPeer = PeerHandle.Start("calcdb", "calcdb-slot2");
            var rAceOpen = acePeer.Send(new { cmd = "open", path = mixedPath, exclusive = false, readOnly = false });
            var scanAfterAce = ScanFileLocks(mixedLock);
            var rCalcOpen = calcPeer.Send(new { cmd = "open", path = mixedPath, exclusive = false, readOnly = false });
            var scanAfterBoth = ScanFileLocks(mixedLock);
            var lockBytesBoth = ReadLockFileSlots(mixedLock);
            var rCalcRead = calcPeer.Send(new { cmd = "scalar", sql = "SELECT COUNT(*) FROM T" });
            var rAceRead = acePeer.Send(new { cmd = "scalar", sql = "SELECT COUNT(*) FROM T" });
            var aceMods = acePeer.Send(new { cmd = "modules" });
            var calcMods = calcPeer.Send(new { cmd = "modules" });
            _ = calcPeer.Send(new { cmd = "close-db" });
            _ = acePeer.Send(new { cmd = "close-db" });

            steps.Add(new NativeProbeStep
            {
                Name = "MixedSlot.AceAndCalcDb.SharedOpen",
                Status = "OK",
                Detail = $"aceOpen={rAceOpen.Ok}, calcOpen={rCalcOpen.Ok}, lockLen={lockBytesBoth.Length}",
                Data = JsonObj(new
                {
                    aceOpen = rAceOpen.Raw,
                    calcDbOpen = rCalcOpen.Raw,
                    scanAfterAce,
                    scanAfterBoth,
                    lockFile = lockBytesBoth,
                    aceCountT = rAceRead.Raw,
                    calcDbCountT = rCalcRead.Raw,
                    aceModules = aceMods.Raw,
                    calcDbModules = calcMods.Raw,
                }),
            });
        }
        finally
        {
            TryDeleteDbAndLock(mixedPath);
        }
    }

    private static void ProbeFormatLockRanges(string flavor, string srcPath, string workDir, List<NativeProbeStep> steps)
    {
        string dbPath = Path.Combine(workDir, $"ranges-{flavor}" + Path.GetExtension(srcPath));
        string lockPath = LockFileFor(dbPath);
        File.Copy(srcPath, dbPath, overwrite: true);

        try
        {
            // 0. Discover exact TDEF page numbers (MSysObjects.Id) and Row 1 / Row 2 / Row 64 physical Bookmark (slot, page)
            using (var metaPeer = PeerHandle.Start("ace", $"{flavor}-meta"))
            {
                _ = metaPeer.Send(new { cmd = "open", path = dbPath, exclusive = false, readOnly = true });
                var tdefs = metaPeer.Send(new { cmd = "table-meta", tables = TablesTUL });
                var bms = metaPeer.Send(new { cmd = "row-bookmarks", table = "T", ids = Ids1264 });
                var mods = metaPeer.Send(new { cmd = "modules" });
                _ = metaPeer.Send(new { cmd = "close-db" });

                steps.Add(new NativeProbeStep
                {
                    Name = $"{flavor}.PhysicalLayout.TdefsAndBookmarks",
                    Status = "OK",
                    Detail = $"Captured TDEF page IDs and row bookmarks for {flavor}",
                    Data = JsonObj(new { tdefs = tdefs.Raw, rowBookmarks = bms.Raw, modules = mods.Raw }),
                });
            }

            // 1. 3 concurrent ACE processes (slots 1, 2, 3) + slot-2 release + slot reuse by proc 4
            using (var p1 = PeerHandle.Start("ace", $"{flavor}-s1"))
            using (var p2 = PeerHandle.Start("ace", $"{flavor}-s2"))
            using (var p3 = PeerHandle.Start("ace", $"{flavor}-s3"))
            {
                _ = p1.Send(new { cmd = "open", path = dbPath, exclusive = false, readOnly = false });
                var scanS1 = ScanFileLocks(lockPath);
                var dbScanS1 = ScanFileLocks(dbPath);
                var slotsS1 = ReadLockFileSlots(lockPath);

                _ = p2.Send(new { cmd = "open", path = dbPath, exclusive = false, readOnly = false });
                var scanS12 = ScanFileLocks(lockPath);
                var slotsS12 = ReadLockFileSlots(lockPath);

                _ = p3.Send(new { cmd = "open", path = dbPath, exclusive = false, readOnly = false });
                var scanS123 = ScanFileLocks(lockPath);
                var slotsS123 = ReadLockFileSlots(lockPath);

                // Table locks across slots 1, 2, 3 on T and U
                _ = p1.Send(new { cmd = "open-rs", name = "rsT1", source = "T", type = 1 /* dbOpenTable */, options = 0 });
                var scanS1TableT = ScanFileLocks(lockPath);

                _ = p2.Send(new { cmd = "open-rs", name = "rsT2", source = "T", type = 1, options = 0 });
                var scanS12TableT = ScanFileLocks(lockPath);

                _ = p3.Send(new { cmd = "open-rs", name = "rsT3", source = "T", type = 1, options = 0 });
                _ = p3.Send(new { cmd = "open-rs", name = "rsU3", source = "U", type = 1, options = 0 });
                var scanS123TableTU = ScanFileLocks(lockPath);

                // Close p1/p2/p3 recordsets
                _ = p3.Send(new { cmd = "rs-close", name = "rsU3" });
                _ = p3.Send(new { cmd = "rs-close", name = "rsT3" });
                _ = p2.Send(new { cmd = "rs-close", name = "rsT2" });
                _ = p1.Send(new { cmd = "rs-close", name = "rsT1" });

                // Slot reuse: close p2 (slot 2), observe lock file, then open p4 and check if it reuses slot 2!
                _ = p2.Send(new { cmd = "close-db" });
                var scanAfterP2Close = ScanFileLocks(lockPath);
                var slotsAfterP2Close = ReadLockFileSlots(lockPath);

                object scanAfterP4Reuse;
                object slotsAfterP4Reuse;
                using (var p4 = PeerHandle.Start("ace", $"{flavor}-s4"))
                {
                    _ = p4.Send(new { cmd = "open", path = dbPath, exclusive = false, readOnly = false });
                    scanAfterP4Reuse = ScanFileLocks(lockPath);
                    slotsAfterP4Reuse = ReadLockFileSlots(lockPath);
                    _ = p4.Send(new { cmd = "close-db" });
                }

                _ = p3.Send(new { cmd = "close-db" });
                _ = p1.Send(new { cmd = "close-db" });

                steps.Add(new NativeProbeStep
                {
                    Name = $"{flavor}.MultiSlot.And.TableLocks",
                    Status = "OK",
                    Detail = "3-slot shared open, slot-2 reuse, and T/U table locks with shared-vs-exclusive lock scan",
                    Data = JsonObj(new
                    {
                        slot1Open = new { lockScan = scanS1, dbFileLockScan = dbScanS1, lockFile = slotsS1 },
                        slot12Open = new { lockScan = scanS12, lockFile = slotsS12 },
                        slot123Open = new { lockScan = scanS123, lockFile = slotsS123 },
                        slot1TableT = scanS1TableT,
                        slot12TableT = scanS12TableT,
                        slot123TableTAndU = scanS123TableTU,
                        afterSlot2Close = new { lockScan = scanAfterP2Close, lockFile = slotsAfterP2Close },
                        afterSlot4Reopen = new { lockScan = scanAfterP4Reuse, lockFile = slotsAfterP4Reuse },
                    }),
                });
            }

            // 2. Pessimistic Edit on Row 1 under Page locking (ADO mode=0 / DAO default) vs Row locking (ADO mode=1)
            foreach (int lockMode in new[] { 0, 1 })
            {
                string modeLabel = lockMode == 0 ? "PageMode" : "RowMode";
                using var pAdoAnchor = PeerHandle.Start("ace", $"{flavor}-anchor-{modeLabel}");
                using var pWriter = PeerHandle.Start("ace", $"{flavor}-writer-{modeLabel}");
                // First opener via ADO sets the database's active Page vs Row locking mode!
                var adoAnchorOpen = pAdoAnchor.Send(new { cmd = "ado-open", path = dbPath, lockingMode = lockMode });
                var scanAnchor = ScanFileLocks(lockPath);

                _ = pWriter.Send(new { cmd = "open", path = dbPath, exclusive = false, readOnly = false });
                _ = pWriter.Send(new { cmd = "open-rs", name = "ed", source = "SELECT ID, N, V FROM T WHERE ID = 1", type = 2 /* dynaset */, options = 0, lockEdits = true });
                var scanBeforeEdit = ScanFileLocks(lockPath);
                var editRes = pWriter.Send(new { cmd = "rs-edit", name = "ed" });
                var putRes = pWriter.Send(new { cmd = "rs-put", name = "ed", field = "V", value = 10 + lockMode });
                var scanDuringEdit = ScanFileLocks(lockPath);
                var dbScanDuringEdit = ScanFileLocks(dbPath);
                var cancelRes = pWriter.Send(new { cmd = "rs-cancel", name = "ed" });
                var scanAfterCancel = ScanFileLocks(lockPath);

                // Also scan during uncommitted BeginTrans + UPDATE on row 1 (slot 2)
                _ = pWriter.Send(new { cmd = "begin" });
                var updRes = pWriter.Send(new { cmd = "exec", sql = "UPDATE T SET V = V + 1 WHERE ID = 1" });
                var scanDuringTxnUpdate = ScanFileLocks(lockPath);
                _ = pWriter.Send(new { cmd = "rollback" });
                var scanAfterRollback = ScanFileLocks(lockPath);

                _ = pWriter.Send(new { cmd = "rs-close", name = "ed" });
                _ = pWriter.Send(new { cmd = "close-db" });
                _ = pAdoAnchor.Send(new { cmd = "ado-close" });

                steps.Add(new NativeProbeStep
                {
                    Name = $"{flavor}.PessimisticEditAndTxn.{modeLabel}",
                    Status = "OK",
                    Detail = $"ADO first-opener lockingMode={lockMode} ({modeLabel}), Edit & BeginTrans UPDATE lock scans",
                    Data = JsonObj(new
                    {
                        adoAnchorOpen = adoAnchorOpen.Raw,
                        scanAfterAdoAnchor = scanAnchor,
                        scanBeforeEdit,
                        editRes = editRes.Raw,
                        putRes = putRes.Raw,
                        scanDuringEdit,
                        dbFileScanDuringEdit = dbScanDuringEdit,
                        cancelRes = cancelRes.Raw,
                        scanAfterCancel,
                        txnUpdateRes = updRes.Raw,
                        scanDuringTxnUpdate,
                        scanAfterRollback,
                    }),
                });
            }

            // 3. Exclusive table opens (dbDenyWrite=1, dbDenyRead=2) and ALTER TABLE DDL inside BeginTrans
            using (var pDdl = PeerHandle.Start("ace", $"{flavor}-ddl"))
            {
                _ = pDdl.Send(new { cmd = "open", path = dbPath, exclusive = false, readOnly = false });
                var scanBase = ScanFileLocks(lockPath);

                var denyW = pDdl.Send(new { cmd = "open-rs", name = "dw", source = "T", type = 1, options = 1 /* dbDenyWrite */ });
                var scanDenyWrite = ScanFileLocks(lockPath);
                _ = pDdl.Send(new { cmd = "rs-close", name = "dw" });

                var denyR = pDdl.Send(new { cmd = "open-rs", name = "dr", source = "T", type = 1, options = 2 /* dbDenyRead */ });
                var scanDenyRead = ScanFileLocks(lockPath);
                _ = pDdl.Send(new { cmd = "rs-close", name = "dr" });

                var denyRW = pDdl.Send(new { cmd = "open-rs", name = "drw", source = "T", type = 1, options = 3 /* dbDenyWrite|dbDenyRead */ });
                var scanDenyReadWrite = ScanFileLocks(lockPath);
                _ = pDdl.Send(new { cmd = "rs-close", name = "drw" });

                _ = pDdl.Send(new { cmd = "begin" });
                var alterRes = pDdl.Send(new { cmd = "exec", sql = "ALTER TABLE U ADD COLUMN DdlLockCol LONG" });
                var scanDuringAlterTxn = ScanFileLocks(lockPath);
                var dbScanDuringAlterTxn = ScanFileLocks(dbPath);
                _ = pDdl.Send(new { cmd = "rollback" });
                var scanAfterAlterRollback = ScanFileLocks(lockPath);

                _ = pDdl.Send(new { cmd = "close-db" });

                steps.Add(new NativeProbeStep
                {
                    Name = $"{flavor}.DenyTableAndDdlLocks",
                    Status = "OK",
                    Detail = "dbDenyWrite, dbDenyRead, dbDenyRead|dbDenyWrite, and BeginTrans ALTER TABLE lock scans",
                    Data = JsonObj(new
                    {
                        scanBase,
                        denyWrite = new { open = denyW.Raw, lockScan = scanDenyWrite },
                        denyRead = new { open = denyR.Raw, lockScan = scanDenyRead },
                        denyReadWrite = new { open = denyRW.Raw, lockScan = scanDenyReadWrite },
                        alterInTxn = new { exec = alterRes.Raw, lockScan = scanDuringAlterTxn, dbFileLockScan = dbScanDuringAlterTxn },
                        scanAfterAlterRollback,
                    }),
                });
            }
        }
        finally
        {
            TryDeleteDbAndLock(dbPath);
        }
    }

    // =========================================================================
    // Scenario 2: read-refresh-id-schema (READ-REFRESH, READ-ID, READ-SCHEMA,
    //             UnobservedPageTimeout, UnqualifiedExternalSlotReuse)
    // =========================================================================

    private static void RunReadRefreshIdSchema(string attemptDir, Question question, List<NativeProbeStep> steps, List<string> notes)
    {
        string accdbSrc = InputPath(attemptDir, question, "accdb");
        string workDir = Path.Combine(attemptDir, "work");
        Directory.CreateDirectory(workDir);

        // Part A: UnobservedPageTimeout threshold sweeps in ACE/ACE for dbPageTimeout = 500 ms and 1000 ms
        foreach (int pageTimeoutMs in new[] { 500, 1000 })
        {
            string dbPath = Path.Combine(workDir, $"timeout-{pageTimeoutMs}.accdb");
            File.Copy(accdbSrc, dbPath, overwrite: true);
            try
            {
                using var reader = PeerHandle.Start("ace", $"to-r-{pageTimeoutMs}");
                using var writer = PeerHandle.Start("ace", $"to-w-{pageTimeoutMs}");
                _ = reader.Send(new { cmd = "set-option", option = 6 /* dbPageTimeout */, value = pageTimeoutMs });
                _ = reader.Send(new { cmd = "open", path = dbPath, exclusive = false, readOnly = true });
                _ = reader.Send(new { cmd = "open-rs", name = "tbl", source = "T", type = 1 });
                _ = reader.Send(new { cmd = "open-rs", name = "dyn", source = "SELECT ID, V FROM T WHERE ID = 1", type = 2 });
                _ = reader.Send(new { cmd = "open-rs", name = "snp", source = "SELECT ID, V FROM T WHERE ID = 1", type = 4 });
                var beforeDyn = reader.Send(new { cmd = "rs-read", name = "dyn", fields = FieldsIdV });

                _ = writer.Send(new { cmd = "open", path = dbPath, exclusive = false, readOnly = false });
                _ = writer.Send(new { cmd = "begin" });
                _ = writer.Send(new { cmd = "exec", sql = "UPDATE T SET V = 777 WHERE ID = 1" });
                _ = writer.Send(new { cmd = "commit", flags = 1 /* dbForceOSFlush */ });
                var sw = Stopwatch.StartNew();

                var timeline = new List<object>();
                int[] probesMs = [0, 300, 700, 1200, 2000, 3000];
                foreach (int targetMs in probesMs)
                {
                    int wait = targetMs - (int)sw.ElapsedMilliseconds;
                    if (wait > 0) Thread.Sleep(wait);
                    long elapsed = sw.ElapsedMilliseconds;
                    var rDyn = reader.Send(new { cmd = "rs-read", name = "dyn", fields = FieldsV });
                    var rTbl = reader.Send(new { cmd = "rs-read", name = "tbl", fields = FieldsV });
                    var rSnp = reader.Send(new { cmd = "rs-read", name = "snp", fields = FieldsV });
                    var rFresh = reader.Send(new { cmd = "scalar", sql = "SELECT V FROM T WHERE ID = 1" });
                    timeline.Add(new { targetMs, actualElapsedMs = elapsed, dyn = rDyn.Raw, tbl = rTbl.Raw, heldSnp = rSnp.Raw, freshSnp = rFresh.Raw });
                }

                // Also observe Idle(8) (dbRefreshCache) right after
                _ = reader.Send(new { cmd = "idle", action = 8 });
                var afterIdleDyn = reader.Send(new { cmd = "rs-read", name = "dyn", fields = FieldsV });
                var afterIdleSnp = reader.Send(new { cmd = "rs-read", name = "snp", fields = FieldsV });
                var afterIdleFresh = reader.Send(new { cmd = "scalar", sql = "SELECT V FROM T WHERE ID = 1" });

                _ = writer.Send(new { cmd = "close-db" });
                _ = reader.Send(new { cmd = "close-db" });

                steps.Add(new NativeProbeStep
                {
                    Name = $"ReadRefresh.UnobservedPageTimeout.{pageTimeoutMs}ms",
                    Status = "OK",
                    Detail = $"dbPageTimeout={pageTimeoutMs} ms sweep after dbForceOSFlush commit",
                    Data = JsonObj(new { pageTimeoutMs, beforeDyn = beforeDyn.Raw, timeline, afterIdle = new { dyn = afterIdleDyn.Raw, heldSnp = afterIdleSnp.Raw, freshSnp = afterIdleFresh.Raw } }),
                });
            }
            finally
            {
                TryDeleteDbAndLock(dbPath);
            }
        }

        // Part B: 3 pairings (ACE/ACE, ACE/CalcDb, CalcDb/ACE) covering READ-REFRESH, READ-ID (delete+reinsert & slot reuse), READ-SCHEMA (held QueryDef executed & rows read!)
        (string Label, string ReaderEngine, string WriterEngine)[] pairings =
        [
            ("ACE_ACE", "ace", "ace"),
            ("ACE_CalcDb", "ace", "calcdb"),
            ("CalcDb_ACE", "calcdb", "ace"),
        ];

        foreach (var pair in pairings)
        {
            string dbPath = Path.Combine(workDir, $"rris-{pair.Label}.accdb");
            File.Copy(accdbSrc, dbPath, overwrite: true);
            try
            {
                // Prepare a saved QueryDef QSchemaProbe using ACE before starting the pair
                using (var prep = PeerHandle.Start("ace", $"prep-{pair.Label}"))
                {
                    _ = prep.Send(new { cmd = "open", path = dbPath, exclusive = false, readOnly = false });
                    _ = prep.Send(new { cmd = "create-qd", name = "QSchemaProbe", sql = "SELECT ID, N FROM U ORDER BY ID" });
                    _ = prep.Send(new { cmd = "close-db" });
                }

                using var reader = PeerHandle.Start(pair.ReaderEngine, $"r-{pair.Label}");
                using var writer = PeerHandle.Start(pair.WriterEngine, $"w-{pair.Label}");

                var rOpen = reader.Send(new { cmd = "open", path = dbPath, exclusive = false, readOnly = false });
                var wOpen = writer.Send(new { cmd = "open", path = dbPath, exclusive = false, readOnly = false });

                // 1. READ-REFRESH
                _ = reader.Send(new { cmd = "open-rs", name = "refDyn", source = "SELECT ID, V FROM T WHERE ID = 1", type = 2 });
                _ = reader.Send(new { cmd = "open-rs", name = "refSnp", source = "SELECT ID, V FROM T WHERE ID = 1", type = 4 });
                var refBefore = reader.Send(new { cmd = "rs-read", name = "refDyn", fields = FieldsIdV });
                var wUpd = writer.Send(new { cmd = "exec", sql = "UPDATE T SET V = 555 WHERE ID = 1" });
                // Force flush if ACE via commit/close? Or check immediate + after Idle(8) + fresh open
                var refImmDyn = reader.Send(new { cmd = "rs-read", name = "refDyn", fields = FieldsV });
                Thread.Sleep(600); // wait past ACE's 500ms write-behind flush
                _ = reader.Send(new { cmd = "idle", action = 8 });
                var refAfterIdleDyn = reader.Send(new { cmd = "rs-read", name = "refDyn", fields = FieldsV });
                var refAfterIdleSnp = reader.Send(new { cmd = "rs-read", name = "refSnp", fields = FieldsV });
                var refFreshScalar = reader.Send(new { cmd = "scalar", sql = "SELECT V FROM T WHERE ID = 1" });
                _ = reader.Send(new { cmd = "rs-close", name = "refDyn" });
                _ = reader.Send(new { cmd = "rs-close", name = "refSnp" });

                // 2. READ-ID (delete ID=2 + reinsert ID=2, delete ID=3 + insert ID=999, check bookmarks, Field.Value, Edit/Update error, Requery)
                _ = reader.Send(new { cmd = "open-rs", name = "idDyn", source = "SELECT ID, N, V FROM T WHERE ID <= 5 ORDER BY ID", type = 2 });
                _ = reader.Send(new { cmd = "rs-find", name = "idDyn", criteria = "ID = 2" });
                var bm2Before = reader.Send(new { cmd = "rs-bookmark", name = "idDyn" });
                var val2Before = reader.Send(new { cmd = "rs-read", name = "idDyn", fields = FieldsIdNV });

                var del2 = writer.Send(new { cmd = "exec", sql = "DELETE FROM T WHERE ID = 2" });
                var ins2 = writer.Send(new { cmd = "exec", sql = "INSERT INTO T (ID, N, V, S) VALUES (2, 222, 22, 'reinserted-2')" });
                var del3 = writer.Send(new { cmd = "exec", sql = "DELETE FROM T WHERE ID = 3" });
                var ins999 = writer.Send(new { cmd = "exec", sql = "INSERT INTO T (ID, N, V, S) VALUES (999, 999, 99, 'slot-reuse-999')" });
                var newBms = writer.Send(new { cmd = "row-bookmarks", table = "T", ids = Ids12999 });

                Thread.Sleep(600);
                _ = reader.Send(new { cmd = "idle", action = 8 });
                var bm2After = reader.Send(new { cmd = "rs-bookmark", name = "idDyn" });
                var val2Stale = reader.Send(new { cmd = "rs-read", name = "idDyn", fields = FieldsIdNV });
                var edit2Stale = reader.Send(new { cmd = "rs-edit", name = "idDyn" });
                var req2 = reader.Send(new { cmd = "rs-requery", name = "idDyn" });
                _ = reader.Send(new { cmd = "rs-find", name = "idDyn", criteria = "ID = 2" });
                var bm2AfterReq = reader.Send(new { cmd = "rs-bookmark", name = "idDyn" });
                var val2AfterReq = reader.Send(new { cmd = "rs-read", name = "idDyn", fields = FieldsIdNV });
                _ = reader.Send(new { cmd = "rs-close", name = "idDyn" });

                // 3. READ-SCHEMA (held QueryDef executed & actual rows/columns read after peer ALTER TABLE and DROP+CREATE!)
                var holdQd = reader.Send(new { cmd = "hold-qd", name = "QSchemaProbe" });
                var execQdBefore = reader.Send(new { cmd = "exec-held-qd" });

                var wAlter = writer.Send(new { cmd = "exec", sql = "ALTER TABLE U ADD COLUMN ExtraCol LONG" });
                Thread.Sleep(600);
                _ = reader.Send(new { cmd = "idle", action = 8 });
                var execQdAfterAlter = reader.Send(new { cmd = "exec-held-qd" });

                var wDrop = writer.Send(new { cmd = "exec", sql = "DROP TABLE U" });
                var wRecreate = writer.Send(new { cmd = "exec", sql = "CREATE TABLE U (ID LONG PRIMARY KEY, N LONG, ExtraCol LONG)" });
                var wInsU = writer.Send(new { cmd = "exec", sql = "INSERT INTO U (ID, N, ExtraCol) VALUES (1, 888, 77)" });
                Thread.Sleep(600);
                _ = reader.Send(new { cmd = "idle", action = 8 });
                var execQdAfterDropRecreate = reader.Send(new { cmd = "exec-held-qd" });

                var rMods = reader.Send(new { cmd = "modules" });
                var wMods = writer.Send(new { cmd = "modules" });
                _ = writer.Send(new { cmd = "close-db" });
                _ = reader.Send(new { cmd = "close-db" });

                steps.Add(new NativeProbeStep
                {
                    Name = $"MixedReadRefreshIdSchema.{pair.Label}",
                    Status = "OK",
                    Detail = $"reader={pair.ReaderEngine}, writer={pair.WriterEngine}",
                    Data = JsonObj(new
                    {
                        pairing = pair.Label,
                        readerOpen = rOpen.Raw,
                        writerOpen = wOpen.Raw,
                        readRefresh = new
                        {
                            before = refBefore.Raw,
                            writerUpdate = wUpd.Raw,
                            immediateDyn = refImmDyn.Raw,
                            afterIdleDyn = refAfterIdleDyn.Raw,
                            afterIdleSnp = refAfterIdleSnp.Raw,
                            freshScalar = refFreshScalar.Raw,
                        },
                        readId = new
                        {
                            bm2Before = bm2Before.Raw,
                            val2Before = val2Before.Raw,
                            writerOps = new { del2 = del2.Raw, ins2 = ins2.Raw, del3 = del3.Raw, ins999 = ins999.Raw },
                            writerPhysicalBookmarks = newBms.Raw,
                            bm2After = bm2After.Raw,
                            val2Stale = val2Stale.Raw,
                            edit2Stale = edit2Stale.Raw,
                            requery = req2.Raw,
                            bm2AfterRequery = bm2AfterReq.Raw,
                            val2AfterRequery = val2AfterReq.Raw,
                        },
                        readSchema = new
                        {
                            holdQd = holdQd.Raw,
                            execBefore = execQdBefore.Raw,
                            writerAlter = wAlter.Raw,
                            execAfterAlter = execQdAfterAlter.Raw,
                            writerDrop = wDrop.Raw,
                            writerRecreate = wRecreate.Raw,
                            writerInsU = wInsU.Raw,
                            execAfterDropRecreate = execQdAfterDropRecreate.Raw,
                        },
                        readerModules = rMods.Raw,
                        writerModules = wMods.Raw,
                    }),
                });
            }
            finally
            {
                TryDeleteDbAndLock(dbPath);
            }
        }
    }

    // =========================================================================
    // Scenario 3: write-rebase-alloc-promote (WRITE-REBASE, WRITE-ALLOC/LV,
    //             WRITE-PROMOTE, UnqualifiedRetiredPagePolicy, UnqualifiedPromotionPolicy)
    // =========================================================================

    private static void RunWriteRebaseAllocPromote(string attemptDir, Question question, List<NativeProbeStep> steps, List<string> notes)
    {
        string accdbSrc = InputPath(attemptDir, question, "accdb");
        string workDir = Path.Combine(attemptDir, "work");
        Directory.CreateDirectory(workDir);

        // Part A: WRITE-REBASE across ACE/ACE, ACE/CalcDb, CalcDb/ACE (keep final verified .accdb in work/ for ACE_ACE!)
        (string Label, string EngA, string EngB, bool KeepAfter)[] rebasePairs =
        [
            ("ACE_ACE", "ace", "ace", true),
            ("ACE_CalcDb", "ace", "calcdb", false),
            ("CalcDb_ACE", "calcdb", "ace", false),
        ];

        foreach (var pair in rebasePairs)
        {
            string dbPath = Path.Combine(workDir, $"rebase-{pair.Label}.accdb");
            File.Copy(accdbSrc, dbPath, overwrite: true);
            try
            {
                using var pA = PeerHandle.Start(pair.EngA, $"rb-a-{pair.Label}");
                using var pB = PeerHandle.Start(pair.EngB, $"rb-b-{pair.Label}");
                var openA = pA.Send(new { cmd = "open", path = dbPath, exclusive = false, readOnly = false });
                var openB = pB.Send(new { cmd = "open", path = dbPath, exclusive = false, readOnly = false });

                // Order 1: A updates ID=1, B updates ID=64 -> A commits first, B commits second
                _ = pA.Send(new { cmd = "begin" });
                _ = pB.Send(new { cmd = "begin" });
                var o1A = pA.Send(new { cmd = "exec", sql = "UPDATE T SET N = 1111 WHERE ID = 1" });
                var o1B = pB.Send(new { cmd = "exec", sql = "UPDATE T SET N = 6464 WHERE ID = 64" });
                var o1CommitA = pA.Send(new { cmd = "commit", flags = 1 });
                var o1CommitB = pB.Send(new { cmd = "commit", flags = 1 });

                // Order 2: A updates ID=1, B updates ID=64 -> B commits first, A commits second
                _ = pA.Send(new { cmd = "begin" });
                _ = pB.Send(new { cmd = "begin" });
                var o2A = pA.Send(new { cmd = "exec", sql = "UPDATE T SET V = 111 WHERE ID = 1" });
                var o2B = pB.Send(new { cmd = "exec", sql = "UPDATE T SET V = 644 WHERE ID = 64" });
                var o2CommitB = pB.Send(new { cmd = "commit", flags = 1 });
                var o2CommitA = pA.Send(new { cmd = "commit", flags = 1 });

                // Order 3: A updates ID=1 (will rollback), B updates ID=64 (will commit)
                _ = pA.Send(new { cmd = "begin" });
                _ = pB.Send(new { cmd = "begin" });
                var o3A = pA.Send(new { cmd = "exec", sql = "UPDATE T SET V = 999 WHERE ID = 1" });
                var o3B = pB.Send(new { cmd = "exec", sql = "UPDATE T SET V = 888 WHERE ID = 64" });
                var o3RollbackA = pA.Send(new { cmd = "rollback" });
                var o3CommitB = pB.Send(new { cmd = "commit", flags = 1 });

                // Competing page allocation (both insert new rows into T)
                var allocA = pA.Send(new { cmd = "exec", sql = "INSERT INTO T (ID, N, V, S) VALUES (701, 701, 7, 'alloc-a')" });
                var allocB = pB.Send(new { cmd = "exec", sql = "INSERT INTO T (ID, N, V, S) VALUES (702, 702, 7, 'alloc-b')" });

                var modsA = pA.Send(new { cmd = "modules" });
                var modsB = pB.Send(new { cmd = "modules" });
                _ = pA.Send(new { cmd = "close-db" });
                _ = pB.Send(new { cmd = "close-db" });

                // Independent ACE reopen verification!
                using var ver = PeerHandle.Start("ace", $"rb-ver-{pair.Label}");
                _ = ver.Send(new { cmd = "open", path = dbPath, exclusive = false, readOnly = true });
                var verRows = ver.Send(new { cmd = "query-rows", sql = "SELECT ID, N, V FROM T WHERE ID IN (1, 64, 701, 702) ORDER BY ID" });
                _ = ver.Send(new { cmd = "close-db" });

                steps.Add(new NativeProbeStep
                {
                    Name = $"WriteRebaseAndAlloc.{pair.Label}",
                    Status = "OK",
                    Detail = $"A={pair.EngA}, B={pair.EngB}, 3 rebase orders + competing inserts",
                    Data = JsonObj(new
                    {
                        pairing = pair.Label,
                        openA = openA.Raw,
                        openB = openB.Raw,
                        order1_AFirst = new { updA = o1A.Raw, updB = o1B.Raw, commitA = o1CommitA.Raw, commitB = o1CommitB.Raw },
                        order2_BFirst = new { updA = o2A.Raw, updB = o2B.Raw, commitB = o2CommitB.Raw, commitA = o2CommitA.Raw },
                        order3_ARollbackBCommit = new { updA = o3A.Raw, updB = o3B.Raw, rollbackA = o3RollbackA.Raw, commitB = o3CommitB.Raw },
                        competingInserts = new { allocA = allocA.Raw, allocB = allocB.Raw },
                        independentAceReopen = verRows.Raw,
                        fileLengthAfter = new FileInfo(dbPath).Length,
                        modulesA = modsA.Raw,
                        modulesB = modsB.Raw,
                    }),
                });
            }
            finally
            {
                if (!pair.KeepAfter)
                {
                    TryDeleteDbAndLock(dbPath);
                }
            }
        }

        // Part B: WRITE-LV / UnqualifiedRetiredPagePolicy (exact LVAL page numbers & Page 1 global map free bits!)
        {
            string lvPath = Path.Combine(workDir, "retired-lv-policy.accdb");
            File.Copy(accdbSrc, lvPath, overwrite: true);
            var lvBefore = InspectLvalPagesAndGlobalMap(lvPath);

            using var pPeer = PeerHandle.Start("ace", "lv-peer");
            using var pWriter = PeerHandle.Start("ace", "lv-writer");
            _ = pPeer.Send(new { cmd = "open", path = lvPath, exclusive = false, readOnly = false });
            _ = pWriter.Send(new { cmd = "open", path = lvPath, exclusive = false, readOnly = false });

            // 1. Delete ID=4 (long memo) while peer holds database open (no cursor on L)
            _ = pWriter.Send(new { cmd = "begin" });
            var delLv = pWriter.Send(new { cmd = "exec", sql = "DELETE FROM L WHERE ID = 4" });
            _ = pWriter.Send(new { cmd = "commit", flags = 1 });
            var lvAfterDeleteWithPeer = InspectLvalPagesAndGlobalMap(lvPath);

            // 2. While peer STILL open, insert a new 6000-char memo (ID=10) -> does it reuse the retired LVAL pages?
            string memo6kA = new('a', 6000);
            _ = pWriter.Send(new { cmd = "begin" });
            var ins10 = pWriter.Send(new { cmd = "exec", sql = $"INSERT INTO L (ID, M) VALUES (10, '{memo6kA}')" });
            _ = pWriter.Send(new { cmd = "commit", flags = 1 });
            var lvAfterIns10WithPeer = InspectLvalPagesAndGlobalMap(lvPath);

            // 3. Peer closes (writer is now sole opener), delete ID=10, then insert ID=11 (default dbRecycleLVs=0)
            _ = pPeer.Send(new { cmd = "close-db" });
            _ = pWriter.Send(new { cmd = "begin" });
            var del10 = pWriter.Send(new { cmd = "exec", sql = "DELETE FROM L WHERE ID = 10" });
            _ = pWriter.Send(new { cmd = "commit", flags = 1 });
            var lvAfterDel10Sole = InspectLvalPagesAndGlobalMap(lvPath);

            string memo6kB = new('b', 6000);
            _ = pWriter.Send(new { cmd = "begin" });
            var ins11 = pWriter.Send(new { cmd = "exec", sql = $"INSERT INTO L (ID, M) VALUES (11, '{memo6kB}')" });
            _ = pWriter.Send(new { cmd = "commit", flags = 1 });
            var lvAfterIns11SoleDefault = InspectLvalPagesAndGlobalMap(lvPath);

            // 4. Enable dbRecycleLVs = 1 (option 65), delete ID=11, insert ID=12 -> check exact page reuse!
            var setRecycle = pWriter.Send(new { cmd = "set-option", option = 65 /* dbRecycleLVs */, value = 1 });
            _ = pWriter.Send(new { cmd = "begin" });
            var del11 = pWriter.Send(new { cmd = "exec", sql = "DELETE FROM L WHERE ID = 11" });
            _ = pWriter.Send(new { cmd = "commit", flags = 1 });
            var lvAfterDel11RecycleOn = InspectLvalPagesAndGlobalMap(lvPath);

            string memo6kC = new('c', 6000);
            _ = pWriter.Send(new { cmd = "begin" });
            var ins12 = pWriter.Send(new { cmd = "exec", sql = $"INSERT INTO L (ID, M) VALUES (12, '{memo6kC}')" });
            _ = pWriter.Send(new { cmd = "commit", flags = 1 });
            var lvAfterIns12RecycleOn = InspectLvalPagesAndGlobalMap(lvPath);

            _ = pWriter.Send(new { cmd = "close-db" });
            var lvAfterAllClosed = InspectLvalPagesAndGlobalMap(lvPath);

            steps.Add(new NativeProbeStep
            {
                Name = "WriteLv.UnqualifiedRetiredPagePolicy.GlobalMapAndReuse",
                Status = "OK",
                Detail = "Exact LVAL pages and Page 1 global map bits across delete/reinsert (peer open vs sole opener, dbRecycleLVs 0 vs 1)",
                Data = JsonObj(new
                {
                    initial = lvBefore,
                    afterDelete4WithPeer = new { exec = delLv.Raw, map = lvAfterDeleteWithPeer },
                    afterInsert10WithPeer = new { exec = ins10.Raw, map = lvAfterIns10WithPeer },
                    afterDelete10Sole = new { exec = del10.Raw, map = lvAfterDel10Sole },
                    afterInsert11SoleDefault = new { exec = ins11.Raw, map = lvAfterIns11SoleDefault },
                    setRecycleLVs = setRecycle.Raw,
                    afterDelete11RecycleOn = new { exec = del11.Raw, map = lvAfterDel11RecycleOn },
                    afterInsert12RecycleOn = new { exec = ins12.Raw, map = lvAfterIns12RecycleOn },
                    afterAllClosed = lvAfterAllClosed,
                }),
            });
        }

        // Part C: WRITE-PROMOTE / UnqualifiedPromotionPolicy & Nested Transaction Lock Release (with .laccdb lock scans!)
        {
            string promoPath = Path.Combine(workDir, "promote-and-nested.accdb");
            string promoLock = LockFileFor(promoPath);
            File.Copy(accdbSrc, promoPath, overwrite: true);
            try
            {
                using var pA = PeerHandle.Start("ace", "promo-a");
                using var pB = PeerHandle.Start("ace", "promo-b");

                // 1. dbMaxLocksPerFile = 10: scan .laccdb before/during incremental updates & bulk update hitting 3035
                _ = pA.Send(new { cmd = "set-option", option = 62 /* dbMaxLocksPerFile */, value = 10 });
                _ = pA.Send(new { cmd = "open", path = promoPath, exclusive = false, readOnly = false });
                _ = pB.Send(new { cmd = "open", path = promoPath, exclusive = false, readOnly = false });

                var scanBeforePromo = ScanFileLocks(promoLock);
                _ = pA.Send(new { cmd = "begin" });
                var upd3Rows = pA.Send(new { cmd = "exec", sql = "UPDATE T SET V = V + 1 WHERE ID IN (1, 20, 40)" });
                var scanAfter3Pages = ScanFileLocks(promoLock);
                var bulkAll = pA.Send(new { cmd = "exec", sql = "UPDATE T SET V = V + 1" });
                var scanAfterBulkError = ScanFileLocks(promoLock);
                // While A holds its pre-error page locks, does B still get admitted on table U and untouched page of T?
                var bOnU = pB.Send(new { cmd = "exec", sql = "UPDATE U SET N = N + 1 WHERE ID = 1" });
                var bOnT64 = pB.Send(new { cmd = "exec", sql = "UPDATE T SET V = V + 1 WHERE ID = 64" });
                _ = pA.Send(new { cmd = "rollback" });
                var scanAfterPromoRollback = ScanFileLocks(promoLock);

                // 2. Nested transaction lock release: outer BeginTrans (row 1) -> inner BeginTrans (row 64) -> inner CommitTrans -> scan + peer probe -> outer CommitTrans / outer Rollback!
                _ = pA.Send(new { cmd = "set-option", option = 62, value = 9500 });
                _ = pA.Send(new { cmd = "begin" }); // level 1
                var outerUpd = pA.Send(new { cmd = "exec", sql = "UPDATE T SET V = V + 10 WHERE ID = 1" });
                var scanOuterOnly = ScanFileLocks(promoLock);

                _ = pA.Send(new { cmd = "begin" }); // level 2
                var innerUpd = pA.Send(new { cmd = "exec", sql = "UPDATE T SET V = V + 20 WHERE ID = 64" });
                var scanOuterAndInner = ScanFileLocks(promoLock);

                var innerCommit = pA.Send(new { cmd = "commit", flags = 0 }); // inner commit -> back to level 1
                var scanAfterInnerCommit = ScanFileLocks(promoLock);
                var bTryRow64AfterInnerCommit = pB.Send(new { cmd = "exec", sql = "UPDATE T SET V = V + 1 WHERE ID = 64" });
                var bTryRow1AfterInnerCommit = pB.Send(new { cmd = "exec", sql = "UPDATE T SET V = V + 1 WHERE ID = 1" });

                var outerRollback = pA.Send(new { cmd = "rollback" }); // outer rollback should revert BOTH inner & outer and release ALL locks!
                var scanAfterOuterRollback = ScanFileLocks(promoLock);
                var bTryRow64AfterOuterRollback = pB.Send(new { cmd = "exec", sql = "UPDATE T SET V = V + 1 WHERE ID = 64" });

                _ = pB.Send(new { cmd = "close-db" });
                _ = pA.Send(new { cmd = "close-db" });

                steps.Add(new NativeProbeStep
                {
                    Name = "WritePromote.And.NestedTxnLockRelease.AceAce",
                    Status = "OK",
                    Detail = "dbMaxLocksPerFile=10 lock scan + nested BeginTrans/CommitTrans/Rollback .laccdb scan & peer probes",
                    Data = JsonObj(new
                    {
                        maxLocksPerFile10 = new
                        {
                            scanBefore = scanBeforePromo,
                            upd3Rows = upd3Rows.Raw,
                            scanAfter3Pages,
                            bulkUpdateAll64 = bulkAll.Raw,
                            scanAfterBulkError,
                            peerBOnU = bOnU.Raw,
                            peerBOnT64 = bOnT64.Raw,
                            scanAfterRollback = scanAfterPromoRollback,
                        },
                        nestedTxn = new
                        {
                            outerUpd = outerUpd.Raw,
                            scanOuterOnly,
                            innerUpd = innerUpd.Raw,
                            scanOuterAndInner,
                            innerCommit = innerCommit.Raw,
                            scanAfterInnerCommit,
                            peerBTryRow64AfterInnerCommit = bTryRow64AfterInnerCommit.Raw,
                            peerBTryRow1AfterInnerCommit = bTryRow1AfterInnerCommit.Raw,
                            outerRollback = outerRollback.Raw,
                            scanAfterOuterRollback,
                            peerBTryRow64AfterOuterRollback = bTryRow64AfterOuterRollback.Raw,
                        },
                    }),
                });
            }
            finally
            {
                TryDeleteDbAndLock(promoPath);
            }
        }
    }

    // =========================================================================
    // Scenario 4: write-fail-kill (WRITE-FAIL across ALL 4 pairings:
    //             ACE/ACE, ACE/CalcDb, CalcDb/ACE, CalcDb/CalcDb)
    // =========================================================================

    private static void RunWriteFailKill(string attemptDir, Question question, List<NativeProbeStep> steps, List<string> notes)
    {
        string accdbSrc = InputPath(attemptDir, question, "accdb");
        string workDir = Path.Combine(attemptDir, "work");
        Directory.CreateDirectory(workDir);

        (string Label, string HolderEngine, string SurvivorEngine)[] pairings =
        [
            ("ACE_ACE", "ace", "ace"),
            ("ACE_CalcDb", "ace", "calcdb"),
            ("CalcDb_ACE", "calcdb", "ace"),
            ("CalcDb_CalcDb", "calcdb", "calcdb"),
        ];

        foreach (var pair in pairings)
        {
            string dbPath = Path.Combine(workDir, $"kill-{pair.Label}.accdb");
            string lockPath = LockFileFor(dbPath);
            File.Copy(accdbSrc, dbPath, overwrite: true);

            using var survivor = PeerHandle.Start(pair.SurvivorEngine, $"surv-{pair.Label}");
            PeerHandle? holder = PeerHandle.Start(pair.HolderEngine, $"hold-{pair.Label}");
            try
            {
                var hOpen = holder.Send(new { cmd = "open", path = dbPath, exclusive = false, readOnly = false });
                var hMods = holder.Send(new { cmd = "modules" });
                var sOpen = survivor.Send(new { cmd = "open", path = dbPath, exclusive = false, readOnly = false });
                var sMods = survivor.Send(new { cmd = "modules" });

                // Holder begins transaction + uncommitted UPDATE ID=1, AND opens pessimistic Edit on ID=64
                var hBegin = holder.Send(new { cmd = "begin" });
                var hUpd1 = holder.Send(new { cmd = "exec", sql = "UPDATE T SET N = 9999 WHERE ID = 1" });
                var hOpenRs = holder.Send(new { cmd = "open-rs", name = "ed64", source = "SELECT ID, V FROM T WHERE ID = 64", type = 2, lockEdits = true });
                var hEdit64 = holder.Send(new { cmd = "rs-edit", name = "ed64" });
                var hPut64 = holder.Send(new { cmd = "rs-put", name = "ed64", field = "V", value = 7777 });

                var scanBeforeKill = ScanFileLocks(lockPath);
                var slotsBeforeKill = ReadLockFileSlots(lockPath);
                var sConflictBeforeKill = survivor.Send(new { cmd = "exec", sql = "UPDATE T SET V = 555 WHERE ID = 1" });

                // Hard-kill holder (TerminateProcess via Process.Kill) — zero cleanup!
                var swKill = Stopwatch.StartNew();
                holder.HardKill();
                long killWaitMs = swKill.ElapsedMilliseconds;
                holder.Dispose();
                holder = null;

                // Immediately scan .laccdb intervals & raw slot bytes post-kill
                var scanAfterKill = ScanFileLocks(lockPath);
                var slotsAfterKill = ReadLockFileSlots(lockPath);

                // Survivor immediately acquires lock, updates ID=1 & ID=64, commits, closes
                var sBegin = survivor.Send(new { cmd = "begin" });
                var sUpd1 = survivor.Send(new { cmd = "exec", sql = "UPDATE T SET V = 555 WHERE ID = 1" });
                var sUpd64 = survivor.Send(new { cmd = "exec", sql = "UPDATE T SET V = 666 WHERE ID = 64" });
                var sCommit = survivor.Send(new { cmd = "commit", flags = 1 });
                long recoveryElapsedMs = swKill.ElapsedMilliseconds;
                var sClose = survivor.Send(new { cmd = "close-db" });
                bool lockExistsAfterSurvivorClose = File.Exists(lockPath);

                // Independent ACE reopen verification!
                using var ver = PeerHandle.Start("ace", $"ver-{pair.Label}");
                var verOpen = ver.Send(new { cmd = "open", path = dbPath, exclusive = false, readOnly = true });
                var verRows = ver.Send(new { cmd = "query-rows", sql = "SELECT ID, N, V FROM T WHERE ID IN (1, 64) ORDER BY ID" });
                _ = ver.Send(new { cmd = "close-db" });

                steps.Add(new NativeProbeStep
                {
                    Name = $"WriteFailKill.{pair.Label}",
                    Status = "OK",
                    Detail = $"holder={pair.HolderEngine} killed, survivor={pair.SurvivorEngine}, lockAfterClose={lockExistsAfterSurvivorClose}, recoveryMs={recoveryElapsedMs}",
                    Data = JsonObj(new
                    {
                        pairing = pair.Label,
                        holderOpen = hOpen.Raw,
                        survivorOpen = sOpen.Raw,
                        holderTxnAndEdit = new { begin = hBegin.Raw, upd1 = hUpd1.Raw, openRs = hOpenRs.Raw, edit64 = hEdit64.Raw, put64 = hPut64.Raw },
                        beforeKill = new { lockScan = scanBeforeKill, lockFile = slotsBeforeKill, survivorConflict = sConflictBeforeKill.Raw },
                        killWaitMs,
                        afterKill = new { lockScan = scanAfterKill, lockFile = slotsAfterKill },
                        survivorRecovery = new { begin = sBegin.Raw, upd1 = sUpd1.Raw, upd64 = sUpd64.Raw, commit = sCommit.Raw, close = sClose.Raw, recoveryElapsedMs, lockExistsAfterSurvivorClose },
                        independentAceReopen = new { open = verOpen.Raw, rows = verRows.Raw },
                        holderModules = hMods.Raw,
                        survivorModules = sMods.Raw,
                    }),
                });
            }
            finally
            {
                if (holder is not null)
                {
                    holder.HardKill();
                    holder.Dispose();
                }
                // Keep final verified .accdb files in work/ (KeepFinalFiles archives them cleanly as artifacts!)
                try { File.Delete(lockPath); } catch { }
            }
        }
    }

    // =========================================================================
    // Low-level Win32 lock scanner (shared vs exclusive!) & Page 1 / LVAL inspector
    // =========================================================================

    private static object ScanFileLocks(string filePath)
    {
        if (!File.Exists(filePath))
        {
            return new { exists = false };
        }
        using SafeFileHandle handle = CreateFileW(
            filePath,
            0x80000000u /* GENERIC_READ */ | 0x40000000u /* GENERIC_WRITE */,
            0x00000007u /* FILE_SHARE_READ | WRITE | DELETE */,
            0,
            3u /* OPEN_EXISTING */,
            0x80u,
            0);
        SafeFileHandle? active = handle;
        SafeFileHandle? fallback = null;
        if (active.IsInvalid)
        {
            fallback = CreateFileW(filePath, 0x80000000u, 0x00000007u, 0, 3u, 0x80u, 0);
            if (fallback.IsInvalid)
            {
                int err = Marshal.GetLastWin32Error();
                fallback.Dispose();
                return new { exists = true, openError = err };
            }
            active = fallback;
        }
        try
        {
            long fileLen = RandomAccess.GetLength(active);
            const long scanLen = 1L << 62;
            const int maxProbes = 4096;

            var locked = new List<(long Start, long Length)>();
            int probes = 0;
            bool incomplete = false;
            int otherError = 0;
            var pending = new Stack<(long Start, long Length)>();
            pending.Push((0L, scanLen));
            while (pending.Count > 0)
            {
                (long start, long length) = pending.Pop();
                if (probes >= maxProbes)
                {
                    incomplete = true;
                    break;
                }
                probes++;
                var ov = new NativeOverlapped { OffsetLow = (int)(uint)start, OffsetHigh = (int)(uint)(start >> 32) };
                if (LockFileEx(active, 3u /* EXCLUSIVE | FAIL_IMMEDIATELY */, 0, (uint)length, (uint)(length >> 32), &ov))
                {
                    _ = UnlockFileEx(active, 0, (uint)length, (uint)(length >> 32), &ov);
                    continue;
                }
                int err = Marshal.GetLastWin32Error();
                if (err != 33) // ERROR_LOCK_VIOLATION
                {
                    otherError = err;
                    break;
                }
                if (length <= 1)
                {
                    if (locked.Count > 0 && locked[^1].Start + locked[^1].Length == start)
                    {
                        locked[^1] = (locked[^1].Start, locked[^1].Length + 1);
                    }
                    else
                    {
                        locked.Add((start, 1));
                    }
                    continue;
                }
                long half = length / 2;
                pending.Push((start + half, length - half));
                pending.Push((start, half));
            }

            // Classify each locked interval as "shared" vs "exclusive" by issuing a SHARED FAIL_IMMEDIATELY probe!
            var classified = new List<object>();
            foreach ((long start, long length) in locked)
            {
                var ov = new NativeOverlapped { OffsetLow = (int)(uint)start, OffsetHigh = (int)(uint)(start >> 32) };
                bool sharedGranted = LockFileEx(active, 1u /* SHARED | FAIL_IMMEDIATELY */, 0, (uint)length, (uint)(length >> 32), &ov);
                if (sharedGranted)
                {
                    _ = UnlockFileEx(active, 0, (uint)length, (uint)(length >> 32), &ov);
                }
                classified.Add(new
                {
                    range = $"0x{start:X}+{length}",
                    offsetHex = $"0x{start:X}",
                    length,
                    holderMode = sharedGranted ? "shared" : "exclusive",
                });
            }

            return new
            {
                exists = true,
                fileLength = fileLen,
                probes,
                incomplete,
                otherError = otherError == 0 ? (int?)null : otherError,
                locks = classified,
            };
        }
        finally
        {
            fallback?.Dispose();
        }
    }

    private static LockFileSnapshot ReadLockFileSlots(string lockPath)
    {
        if (!File.Exists(lockPath))
        {
            return new LockFileSnapshot(false, 0, []);
        }
        using var fs = new FileStream(lockPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        byte[] bytes = new byte[fs.Length];
        int read = fs.Read(bytes, 0, bytes.Length);
        var slots = new List<object>();
        for (int off = 0; off + 64 <= read; off += 64)
        {
            string host = ReadNulTerminatedAscii(bytes.AsSpan(off, 32));
            string user = ReadNulTerminatedAscii(bytes.AsSpan(off + 32, 32));
            slots.Add(new
            {
                slot = (off / 64) + 1,
                offset = off,
                host,
                user,
                hex = Convert.ToHexStringLower(bytes.AsSpan(off, 64)),
            });
        }
        return new LockFileSnapshot(true, read, slots);
    }

    private sealed record LockFileSnapshot(bool Exists, int Length, List<object> Slots);

    private static string ReadNulTerminatedAscii(ReadOnlySpan<byte> span)
    {
        int nul = span.IndexOf((byte)0);
        ReadOnlySpan<byte> slice = nul >= 0 ? span[..nul] : span;
        return Encoding.ASCII.GetString(slice).TrimEnd();
    }

    /// <summary>
    /// Reads Page 1 (Jet 4 / ACE Global Usage Map, 4096 B pages) and locates every page whose header starts with
    /// <c>01 01 .. .. 4C 56 41 4C</c> ("LVAL"), reporting each LVAL page's number, free-space word, slot count,
    /// and its exact bit in Page 1 (where bit 1 = free, bit 0 = allocated in Jet/ACE global usage map).
    /// </summary>
    private static object InspectLvalPagesAndGlobalMap(string dbPath)
    {
        using var fs = new FileStream(dbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        long len = fs.Length;
        int pageCount = (int)(len / 4096);
        byte[] page1 = new byte[4096];
        fs.Seek(4096, SeekOrigin.Begin);
        _ = fs.Read(page1, 0, 4096);

        bool GlobalMapBitFree(int pageNum)
        {
            int byteIdx = 4 + (pageNum >> 3);
            if (byteIdx >= page1.Length) return false;
            return ((page1[byteIdx] >> (pageNum & 7)) & 1) != 0;
        }

        var lvalPages = new List<object>();
        var freePages = new List<int>();
        byte[] buf = new byte[16];
        for (int p = 0; p < pageCount; p++)
        {
            bool isFree = GlobalMapBitFree(p);
            if (isFree) freePages.Add(p);

            fs.Seek((long)p * 4096, SeekOrigin.Begin);
            if (fs.Read(buf, 0, 16) == 16
                && buf[0] == 0x01 && buf[1] == 0x01
                && buf[4] == (byte)'L' && buf[5] == (byte)'V' && buf[6] == (byte)'A' && buf[7] == (byte)'L')
            {
                ushort freeSpace = (ushort)(buf[2] | (buf[3] << 8));
                ushort slotCount = (ushort)(buf[12] | (buf[13] << 8));
                lvalPages.Add(new
                {
                    page = p,
                    globalMapBitFree = isFree,
                    freeSpaceBytes = freeSpace,
                    slotCount,
                });
            }
        }

        return new
        {
            fileLength = len,
            pageCount,
            page0FreeBit = GlobalMapBitFree(0),
            page1FreeBit = GlobalMapBitFree(1),
            freePagesInGlobalMap = freePages,
            lvalPages,
        };
    }

    private static void TryDeleteDbAndLock(string dbPath)
    {
        try { File.Delete(dbPath); } catch { }
        try { File.Delete(LockFileFor(dbPath)); } catch { }
    }

    // =========================================================================
    // Child peer process handle (spawns CalcDb.Oracle.Worker.exe --mixed-lock-peer)
    // =========================================================================

    private sealed class PeerHandle : IDisposable
    {
        private readonly Process _proc;
        private readonly string _tag;
        private bool _killed;

        private PeerHandle(Process proc, string tag)
        {
            _proc = proc;
            _tag = tag;
        }

        public static PeerHandle Start(string engine, string tag)
        {
            string workerExe = Environment.ProcessPath
                ?? throw new InvalidOperationException("Cannot locate current CalcDb.Oracle.Worker.exe.");
            var psi = new ProcessStartInfo(workerExe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                StandardOutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                StandardErrorEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            };
            psi.ArgumentList.Add("--mixed-lock-peer");
            psi.ArgumentList.Add(engine);
            psi.ArgumentList.Add(tag);

            Process p = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start peer {tag}.");
            string? ready = p.StandardOutput.ReadLine();
            if (ready is null || !ready.StartsWith("READY ", StringComparison.Ordinal))
            {
                string err = p.StandardError.ReadToEnd();
                try { p.Kill(); } catch { }
                throw new InvalidOperationException($"Peer {tag} failed to start: ready='{ready}' stderr='{err}'");
            }
            return new PeerHandle(p, tag);
        }

        public PeerReply Send(object command)
        {
            string line = JsonSerializer.Serialize(command);
            _proc.StandardInput.WriteLine(line);
            _proc.StandardInput.Flush();

            Task<string?> readTask = _proc.StandardOutput.ReadLineAsync();
            if (!readTask.Wait(TimeSpan.FromSeconds(45)))
            {
                HardKill();
                throw new TimeoutException($"Peer {_tag} timed out on command: {line}");
            }
            string? resp = readTask.GetAwaiter().GetResult();
            if (resp is null)
            {
                string err = _proc.StandardError.ReadToEnd();
                throw new InvalidOperationException($"Peer {_tag} closed stdout unexpectedly on {line}. stderr={err}");
            }
            using var doc = JsonDocument.Parse(resp);
            JsonElement root = doc.RootElement.Clone();
            bool ok = root.TryGetProperty("ok", out JsonElement okEl) && okEl.ValueKind == JsonValueKind.True;
            return new PeerReply(ok, root);
        }

        public void HardKill()
        {
            _killed = true;
            try
            {
                if (!_proc.HasExited)
                {
                    _proc.Kill(entireProcessTree: true);
                    _proc.WaitForExit(5000);
                }
            }
            catch { }
        }

        public void Dispose()
        {
            if (!_killed)
            {
                try
                {
                    if (!_proc.HasExited)
                    {
                        _proc.StandardInput.WriteLine("{\"cmd\":\"exit\"}");
                        _proc.StandardInput.Flush();
                        if (!_proc.WaitForExit(5000))
                        {
                            _proc.Kill(entireProcessTree: true);
                            _proc.WaitForExit(3000);
                        }
                    }
                }
                catch
                {
                    try { _proc.Kill(entireProcessTree: true); } catch { }
                }
            }
            _proc.Dispose();
        }
    }

    private readonly record struct PeerReply(bool Ok, JsonElement Raw);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LockFileEx(SafeFileHandle file, uint flags, uint reserved, uint lengthLow, uint lengthHigh, NativeOverlapped* overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnlockFileEx(SafeFileHandle file, uint reserved, uint lengthLow, uint lengthHigh, NativeOverlapped* overlapped);
}

/// <summary>
/// Isolated STA child process (<c>CalcDb.Oracle.Worker.exe --mixed-lock-peer &lt;ace|calcdb&gt; &lt;tag&gt;</c>)
/// driven over stdin/stdout JSON lines by <see cref="MixedLockProbes"/>.
/// </summary>
internal static unsafe class MixedLockPeerProcess
{
    private static readonly Guid IidIDispatch = new("00020400-0000-0000-C000-000000000046");

    public static int Run(string[] args)
    {
        string engine = args[0];
        string tag = args.Length > 1 ? args[1] : "peer";

        Console.InputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        nint actCtx = 0;
        nuint actCookie = 0;
        object? engObj = null;
        dynamic? eng = null;
        dynamic? ws = null;
        dynamic? db = null;
        dynamic? adoConn = null;
        dynamic? heldQd = null;
        var recordsets = new Dictionary<string, dynamic>(StringComparer.Ordinal);

        try
        {
            if (engine == "calcdb")
            {
                string? nativeDir = FindNativeDir();
                if (nativeDir is null)
                {
                    Console.Error.WriteLine("artifacts/native/CalcDb.dll not found.");
                    return 2;
                }
                string manifest = Path.Combine(nativeDir, "CalcDb.Own.manifest");
                fixed (char* src = manifest)
                {
                    var ctx = new ActCtxW { Size = (uint)sizeof(ActCtxW), Source = src };
                    actCtx = CreateActCtxW(&ctx);
                    if (actCtx == -1)
                    {
                        Console.Error.WriteLine($"CreateActCtxW failed: {Marshal.GetLastWin32Error()}");
                        return 3;
                    }
                }
                if (!ActivateActCtx(actCtx, out actCookie))
                {
                    Console.Error.WriteLine($"ActivateActCtx failed: {Marshal.GetLastWin32Error()}");
                    return 4;
                }
                int hr1 = Native.CLSIDFromProgID("CalcDb.DBEngine", out Guid clsid);
                if (hr1 < 0)
                {
                    Console.Error.WriteLine($"CLSIDFromProgID(CalcDb.DBEngine) failed: 0x{hr1:X8}");
                    return 5;
                }
                int hr2 = Native.CoCreateInstance(clsid, 0, 1, IidIDispatch, out nint disp);
                if (hr2 < 0 || disp == 0)
                {
                    Console.Error.WriteLine($"CoCreateInstance(CalcDb.DBEngine) failed: 0x{hr2:X8}");
                    return 6;
                }
                engObj = Marshal.GetObjectForIUnknown(disp);
                Native.Release(disp);
                eng = engObj;
                ws = eng.Workspaces[0];
            }
            else
            {
                engObj = Activator.CreateInstance(Type.GetTypeFromProgID("DAO.DBEngine.120", true)!)!;
                eng = engObj;
                ws = eng.Workspaces[0];
            }

            Console.WriteLine($"READY {engine} {tag} pid={Environment.ProcessId}");
            Console.Out.Flush();

            string? line;
            while ((line = Console.In.ReadLine()) is not null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                using var doc = JsonDocument.Parse(line);
                JsonElement root = doc.RootElement;
                string cmd = root.GetProperty("cmd").GetString() ?? "";
                if (cmd == "exit")
                {
                    break;
                }

                try
                {
                    object result = HandleCommand(cmd, root, engine, eng!, ws!, ref db, ref adoConn, ref heldQd, recordsets);
                    Console.WriteLine(JsonSerializer.Serialize(new { ok = true, result }));
                }
                catch (Exception ex)
                {
                    object errPayload = DescribeError(ex, eng);
                    Console.WriteLine(JsonSerializer.Serialize(new { ok = false, error = errPayload }));
                }
                Console.Out.Flush();
            }
            return 0;
        }
        finally
        {
            foreach (var rs in recordsets.Values)
            {
                try { rs.Close(); } catch { }
                try { Marshal.FinalReleaseComObject((object)rs); } catch { }
            }
            recordsets.Clear();
            if (heldQd is not null)
            {
                try { Marshal.FinalReleaseComObject((object)heldQd); } catch { }
            }
            if (db is not null)
            {
                try { db.Close(); } catch { }
                try { Marshal.FinalReleaseComObject((object)db); } catch { }
            }
            if (adoConn is not null)
            {
                try { adoConn.Close(); } catch { }
                try { Marshal.FinalReleaseComObject((object)adoConn); } catch { }
            }
            if (ws is not null)
            {
                try { Marshal.FinalReleaseComObject((object)ws); } catch { }
            }
            if (engObj is not null)
            {
                try { Marshal.FinalReleaseComObject(engObj); } catch { }
            }
            if (actCookie != 0)
            {
                DeactivateActCtx(0, actCookie);
            }
            if (actCtx != 0 && actCtx != -1)
            {
                ReleaseActCtx(actCtx);
            }
        }
    }

    private static object HandleCommand(
        string cmd,
        JsonElement root,
        string engine,
        dynamic eng,
        dynamic ws,
        ref dynamic? db,
        ref dynamic? adoConn,
        ref dynamic? heldQd,
        Dictionary<string, dynamic> recordsets)
    {
        switch (cmd)
        {
            case "open":
            {
                string path = root.GetProperty("path").GetString()!;
                bool exclusive = root.GetProperty("exclusive").GetBoolean();
                bool readOnly = root.GetProperty("readOnly").GetBoolean();
                db = ws.OpenDatabase(path, exclusive, readOnly);
                return new { opened = true, version = (string)db.Version };
            }
            case "close-db":
            {
                foreach (var rs in recordsets.Values)
                {
                    try { rs.Close(); } catch { }
                    try { Marshal.FinalReleaseComObject((object)rs); } catch { }
                }
                recordsets.Clear();
                if (heldQd is not null)
                {
                    try { Marshal.FinalReleaseComObject((object)heldQd); } catch { }
                    heldQd = null;
                }
                if (db is not null)
                {
                    db.Close();
                    Marshal.FinalReleaseComObject((object)db);
                    db = null;
                }
                return new { closed = true };
            }
            case "ado-open":
            {
                string path = root.GetProperty("path").GetString()!;
                int lockingMode = root.GetProperty("lockingMode").GetInt32();
                adoConn = Activator.CreateInstance(Type.GetTypeFromProgID("ADODB.Connection", true)!)!;
                adoConn.Open($"Provider=Microsoft.ACE.OLEDB.12.0;Data Source={path};Jet OLEDB:Database Locking Mode={lockingMode};");
                return new { opened = true, lockingMode, state = (int)adoConn.State };
            }
            case "ado-close":
            {
                if (adoConn is not null)
                {
                    adoConn.Close();
                    Marshal.FinalReleaseComObject((object)adoConn);
                    adoConn = null;
                }
                return new { closed = true };
            }
            case "set-option":
            {
                int opt = root.GetProperty("option").GetInt32();
                int val = root.GetProperty("value").GetInt32();
                eng.SetOption(opt, val);
                return new { opt, val };
            }
            case "idle":
            {
                int action = root.GetProperty("action").GetInt32();
                eng.Idle(action);
                return new { action };
            }
            case "begin":
            {
                ws.BeginTrans();
                return new { began = true };
            }
            case "commit":
            {
                int flags = root.TryGetProperty("flags", out var f) ? f.GetInt32() : 0;
                ws.CommitTrans(flags);
                return new { committed = true, flags };
            }
            case "rollback":
            {
                ws.Rollback();
                return new { rolledBack = true };
            }
            case "exec":
            {
                string sql = root.GetProperty("sql").GetString()!;
                db!.Execute(sql, 128 /* dbFailOnError */);
                int affected = (int)db.RecordsAffected;
                return new { recordsAffected = affected };
            }
            case "scalar":
            {
                string sql = root.GetProperty("sql").GetString()!;
                dynamic rs = db!.OpenRecordset(sql, 4);
                object? val = (bool)rs.EOF ? null : NormalizeVal(rs.Fields[0].Value);
                rs.Close();
                Marshal.FinalReleaseComObject((object)rs);
                return new { value = val };
            }
            case "query-rows":
            {
                string sql = root.GetProperty("sql").GetString()!;
                dynamic rs = db!.OpenRecordset(sql, 4);
                var rows = new List<Dictionary<string, object?>>();
                int fieldCount = (int)rs.Fields.Count;
                while (!(bool)rs.EOF)
                {
                    var row = new Dictionary<string, object?>(StringComparer.Ordinal);
                    for (int i = 0; i < fieldCount; i++)
                    {
                        dynamic fld = rs.Fields[i];
                        row[(string)fld.Name] = NormalizeVal(fld.Value);
                        Marshal.FinalReleaseComObject((object)fld);
                    }
                    rows.Add(row);
                    rs.MoveNext();
                }
                rs.Close();
                Marshal.FinalReleaseComObject((object)rs);
                return new { rowCount = rows.Count, rows };
            }
            case "open-rs":
            {
                string name = root.GetProperty("name").GetString()!;
                string source = root.GetProperty("source").GetString()!;
                int type = root.GetProperty("type").GetInt32();
                int options = root.TryGetProperty("options", out var o) ? o.GetInt32() : 0;
                dynamic rs = options == 0
                    ? db!.OpenRecordset(source, type)
                    : db!.OpenRecordset(source, type, options);
                if (root.TryGetProperty("lockEdits", out var le))
                {
                    rs.LockEdits = le.GetBoolean();
                }
                recordsets[name] = rs;
                return new { opened = name, eof = (bool)rs.EOF };
            }
            case "rs-read":
            {
                string name = root.GetProperty("name").GetString()!;
                dynamic rs = recordsets[name];
                var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (JsonElement fEl in root.GetProperty("fields").EnumerateArray())
                {
                    string fn = fEl.GetString()!;
                    dict[fn] = NormalizeVal(rs.Fields[fn].Value);
                }
                return dict;
            }
            case "rs-bookmark":
            {
                string name = root.GetProperty("name").GetString()!;
                dynamic rs = recordsets[name];
                byte[] bm = (byte[])rs.Bookmark;
                int slot = bm.Length >= 1 ? bm[0] : -1;
                int page = bm.Length >= 4 ? (bm[1] | (bm[2] << 8) | (bm[3] << 16)) : -1;
                return new { hex = Convert.ToHexStringLower(bm), slot, page };
            }
            case "rs-find":
            {
                string name = root.GetProperty("name").GetString()!;
                string criteria = root.GetProperty("criteria").GetString()!;
                dynamic rs = recordsets[name];
                rs.FindFirst(criteria);
                return new { noMatch = (bool)rs.NoMatch };
            }
            case "rs-edit":
            {
                string name = root.GetProperty("name").GetString()!;
                recordsets[name].Edit();
                return new { editMode = (int)recordsets[name].EditMode };
            }
            case "rs-put":
            {
                string name = root.GetProperty("name").GetString()!;
                string field = root.GetProperty("field").GetString()!;
                int val = root.GetProperty("value").GetInt32();
                recordsets[name].Fields[field].Value = val;
                return new { put = true };
            }
            case "rs-update":
            {
                string name = root.GetProperty("name").GetString()!;
                recordsets[name].Update();
                return new { updated = true };
            }
            case "rs-cancel":
            {
                string name = root.GetProperty("name").GetString()!;
                recordsets[name].CancelUpdate();
                return new { cancelled = true };
            }
            case "rs-requery":
            {
                string name = root.GetProperty("name").GetString()!;
                recordsets[name].Requery();
                return new { requeried = true };
            }
            case "rs-close":
            {
                string name = root.GetProperty("name").GetString()!;
                if (recordsets.Remove(name, out dynamic? rs))
                {
                    rs.Close();
                    Marshal.FinalReleaseComObject((object)rs);
                }
                return new { closed = name };
            }
            case "create-qd":
            {
                string name = root.GetProperty("name").GetString()!;
                string sql = root.GetProperty("sql").GetString()!;
                dynamic qd = db!.CreateQueryDef(name, sql);
                Marshal.FinalReleaseComObject((object)qd);
                return new { created = name };
            }
            case "hold-qd":
            {
                string name = root.GetProperty("name").GetString()!;
                heldQd = db!.QueryDefs[name];
                return new { name = (string)heldQd.Name, sql = (string)heldQd.SQL };
            }
            case "exec-held-qd":
            {
                dynamic rs = heldQd!.OpenRecordset(4 /* dbOpenSnapshot */);
                var cols = new List<string>();
                int fc = (int)rs.Fields.Count;
                for (int i = 0; i < fc; i++)
                {
                    dynamic f = rs.Fields[i];
                    cols.Add((string)f.Name);
                    Marshal.FinalReleaseComObject((object)f);
                }
                var rows = new List<Dictionary<string, object?>>();
                while (!(bool)rs.EOF)
                {
                    var row = new Dictionary<string, object?>(StringComparer.Ordinal);
                    for (int i = 0; i < fc; i++)
                    {
                        dynamic f = rs.Fields[i];
                        row[(string)f.Name] = NormalizeVal(f.Value);
                        Marshal.FinalReleaseComObject((object)f);
                    }
                    rows.Add(row);
                    rs.MoveNext();
                }
                rs.Close();
                Marshal.FinalReleaseComObject((object)rs);
                return new { columns = cols, rowCount = rows.Count, rows };
            }
            case "table-meta":
            {
                var names = root.GetProperty("tables").EnumerateArray().Select(e => e.GetString()!).ToList();
                var list = new List<object>();
                foreach (string tn in names)
                {
                    dynamic rs = db!.OpenRecordset($"SELECT Name, Id FROM MSysObjects WHERE Name = '{tn}' AND Type = 1", 4);
                    if (!(bool)rs.EOF)
                    {
                        int id = Convert.ToInt32(rs.Fields["Id"].Value, CultureInfo.InvariantCulture);
                        list.Add(new { table = tn, tdefPage = id, tdefPageHex = $"0x{id:X}" });
                    }
                    rs.Close();
                    Marshal.FinalReleaseComObject((object)rs);
                }
                return list;
            }
            case "row-bookmarks":
            {
                string table = root.GetProperty("table").GetString()!;
                var wantedIds = new HashSet<int>(root.GetProperty("ids").EnumerateArray().Select(e => e.GetInt32()));
                var list = new List<object>();
                dynamic rs = db!.OpenRecordset(table, 1 /* dbOpenTable */);
                while (!(bool)rs.EOF)
                {
                    int id = Convert.ToInt32(rs.Fields["ID"].Value, CultureInfo.InvariantCulture);
                    if (wantedIds.Contains(id))
                    {
                        byte[] bm = (byte[])rs.Bookmark;
                        int slot = bm.Length >= 1 ? bm[0] : -1;
                        int page = bm.Length >= 4 ? (bm[1] | (bm[2] << 8) | (bm[3] << 16)) : -1;
                        list.Add(new { id, bookmarkHex = Convert.ToHexStringLower(bm), slot, page, pageHex = $"0x{page:X}" });
                    }
                    rs.MoveNext();
                }
                rs.Close();
                Marshal.FinalReleaseComObject((object)rs);
                return list;
            }
            case "modules":
                return RealClientProbes.CaptureRelevantModules();
            default:
                throw new InvalidOperationException($"Unknown peer command '{cmd}'.");
        }
    }

    private static object? NormalizeVal(object? v)
    {
        if (v is null || v == DBNull.Value) return null;
        if (v is byte[] b) return Convert.ToHexStringLower(b);
        if (v is DateTime dt) return dt.ToString("O", CultureInfo.InvariantCulture);
        if (v is int or long or short or byte or bool or double or float or decimal or string) return v;
        return Convert.ToString(v, CultureInfo.InvariantCulture);
    }

    private static object DescribeError(Exception ex, dynamic? eng)
    {
        var daoErrors = new List<object>();
        if (eng is not null)
        {
            try
            {
                dynamic errs = eng.Errors;
                int count = (int)errs.Count;
                for (int i = 0; i < count; i++)
                {
                    dynamic e = errs[i];
                    daoErrors.Add(new { number = (int)e.Number, source = (string)e.Source, description = (string)e.Description });
                    Marshal.FinalReleaseComObject((object)e);
                }
                Marshal.FinalReleaseComObject((object)errs);
            }
            catch { }
        }
        return new
        {
            type = ex.GetType().FullName,
            hresult = $"0x{unchecked((uint)ex.HResult):X8}",
            errorCode = ex is COMException cex ? cex.ErrorCode : (int?)null,
            message = ex.Message,
            daoErrors,
        };
    }

    private static string? FindNativeDir()
    {
        for (string? dir = AppContext.BaseDirectory; dir is not null; dir = Path.GetDirectoryName(dir))
        {
            string candidate = Path.Combine(dir, "artifacts", "native");
            if (File.Exists(Path.Combine(dir, "CalcDb.slnx")) && File.Exists(Path.Combine(candidate, "CalcDb.dll")))
            {
                return candidate;
            }
        }
        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ActCtxW
    {
        public uint Size;
        public uint Flags;
        public char* Source;
        public ushort ProcessorArchitecture;
        public ushort LangId;
        public char* AssemblyDirectory;
        public char* ResourceName;
        public char* ApplicationName;
        public nint Module;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint CreateActCtxW(ActCtxW* pActCtx);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ActivateActCtx(nint hActCtx, out nuint lpCookie);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeactivateActCtx(uint dwFlags, nuint ulCookie);

    [DllImport("kernel32.dll")]
    private static extern void ReleaseActCtx(nint hActCtx);
}
