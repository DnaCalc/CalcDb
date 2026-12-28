# Qualification report

**State on 2026-12-28** — *The Book of CalcDb* `v1.2.1` (`0b9babb5`, tag `book-v1.2.1`), Phase B Windows Oracle Capture Sweep (`84/84` new sealed records across Batches 1–5A), Performance Campaign Rounds 1 & 2 (`6fb2afa4`, `104296c7`), full `W-13` Large-File Mode (`91af3a5b`..`9d1d40ec`), and **`CalcDb v1.2.1` Release Checkpoint #69** (`w214-v121-release` @ `3344fd33`, `calls.structural@2`).

## Current Qualification & Parity Summary (`2026-12-28`, CP69 / `CalcDb v1.2.1`)

- **Retained Windows Oracle Corpus (`evidence/`):** **`5,523` sealed JSON captures across `200` folders** against Microsoft Office Click-to-Run x64 (`ACE 16` / `Access 16` / `ACEODBC.DLL` `16.0.20729.20032` + `odbc32.dll` `10.0.26100.9818` / `ACEOLEDB.DLL` `16.0.20729.20032` + `oledb32.dll` / `oleaut32.dll` / `kernel32.dll` / live ETW `Microsoft-Windows-Kernel-File`, `windowsOnUserDesktop = []`).
- **Wide Compare-Set Hygiene (`probes/compare-set-wide.json`):** **`188/200` comparable folders, `4,513/4,513` wide-eligible records `Complete` (`0` missing, `0` incomplete; `43` formally documented `notComparable` entries)**, including `22/22` `keep: true` + `nativeRead` structural recaptures in `probes/r-ado-1b-keep/`.
- **NativeAOT Checkpoint #69 (`w214-v121-release` @ `3344fd33`, `calls.structural@2`, post-Perf Rounds 1 & 2 + `W-13` + Wave 214):**
  - **Core Compare Baseline ([compare-baseline-structural.tsv](compare-baseline-structural.tsv), `1,360` cases):** **`845` Direct Exact `Matched` + `10` `AcceptedDifference` + `415` `(valid-standalone)` = `1,270 / 1,360` (`93.4%` call-clean / structurally valid parity)** (`86` other mismatches, `1` incomplete, `3` missing; up `+161` valid cases vs CP10's `1,109/1,360` = `81.5%`, `0` real regressions vs CP67).
  - **Full Wide Compare Baseline ([compare-baseline-wide.tsv](compare-baseline-wide.tsv), `4,513` wide-eligible cases across `188` folders):** **`3,126` Direct Exact `Matched` (`69.3%`) + `10` `AcceptedDifference` + `911` `(valid-standalone)` = `4,047 / 4,513` (`89.7%` call-clean / structurally valid parity)** (`466` other mismatches, **`0` incomplete, `0` missing**; `+3` Direct Exact `Matched` gained vs CP67 with `0` real regressions from Performance Campaign Rounds 1 & 2 and all of `W-13`; `r-ado-1b-keep` **`21/22` (`95.5%`)** Direct Exact `Matched` with only 1 documented ACE 16 transient `3218` race; `r-q114-engine-edges` **`6/7` (`85.7%`)** call-clean; `r-large-1` **`7/11`** call-clean).
  - **Windows Managed & NativeAOT Test Suites (`3344fd33`):** `10/10` managed suites **`9,274 / 9,274`** (`0` failed); unfiltered `CalcDb.Com.Tests` **`48/48` CalcDb NativeAOT tests + `1,590/1,590` managed COM tests = `1,638/1,638`** passed (`MultiClientLaneTests` requires optional sibling `CalcVBA\target\debug\calcvba-cli.exe`).
  - **Windows Release Bundle (`CalcDb-v1.2.1-win-x64.zip`, `10.97 MB`):** Verified PE `FileVersion=1.2.1.0`, `ProductName=CalcDb`, all 4 `oleaut32!LoadTypeLibEx` HelpStrings (`CalcDb 1.2 DAO Object Library`, `CalcDb 1.2 ActiveX Data Objects Library`, plus Microsoft compat TypeLibs), `SHA256SUMS.txt`, and live HKCU `install.ps1` -> `CalcDb.DBEngine` (`Version=16.0`) -> `uninstall.ps1` smoke test.
  - **Live Linux `.NET 11.0.101` Verification (`kode-fi` @ `3344fd33`, 8 portable suites):** **`7,572 / 7,572 = 100.0%` PASS** (`0` failed, `101` explicit Win-skip), including Performance Campaign Rounds 1 & 2, live two-process `PosixLockFile` `F_OFD_SETLK` split-band locks, and `ext4` sparse `40 GiB` `CompactFile` & `W-13` tests.
  - **Live `NetWasm 0.17.1` Status Check ([netwasm-status-2026-12-28.md](../research/netwasm-status-2026-12-28.md)):** All 8 portable assemblies build (`0` C# errors, `6.26 MiB` raw / `1.91 MiB` gzip) and run live on Node.js `v25.2.0` (`292 ms`) with zero `System.IO`/`DateTime`/`Task.Run` leaks, `16 B` `Wasm32Variant`, and live profiled-LCID `CCur`/`CDbl`/`CDate`/`Format` (`de-DE` `0x0407`) without ICU.
- **Phase B Windows Oracle Gaps Settled (Batches 1–5A, `84/84` Sealed):**
  - **Batch 1 (`4fc8f882`, `22/22`):** `r-ado-async-pumped/` (`P0.3` Controls 1–4 STA message pumping), `r-large-1-supplement/` (`P1.5` exact-wall ADO `0x80040E39`, `CreateDatabase` token/`0x20000000` matrix, Agile `0x85`/`0x86` seals, near-2G ADO row-vs-page lock, near-2G `LargeCapable` compact), `r-q114-engine-edges/` (`P1.4`).
  - **Batch 2 (`43c1a98f`, `11/11` + 2 frozen fixtures):** `r-access-udf-context/` (`P0.5` + `P1.2` `UDF-NAME`/`BYREF`/`EFFECT`/`REENTRY`/`CLOSE` `3252`, `EXPR-EVAL`, `EXPR-DOMAIN` + `qualified.md` domain-function reconciliation), `r-access-reopen-preservation/` (`P0.8` byte-identical `SaveAsText` SHA-256 across Forms/Reports/Macros/Modules + damaged-file control `OR-REPAIR`).
  - **Batch 3A (`bdf2d1b2`, `10/10`):** `r-odbc-1-dm/` (`P0.1` real `odbc32.dll` + `ACEODBC.DLL` + `.NET 4.8` `System.Data.Odbc`: x64 `ROWS_FETCHED` 32-bit write quirk, all 14 stmt attrs, block-rowset `SQLGetData`, 7 supported / 2 `IM001` catalog functions), `r-oledb-1-native/` (`P0.2` real `ACEOLEDB.DLL` + `oledb32.dll` + `.NET 4.8` `System.Data.OleDb`: 20 `IDBSchemaRowset` GUIDs, `ITransactionLocal`, `IRowsetUpdate`).
  - **Batch 3B (`68576ac7`, `8/8`):** `r-act-real-clients/` (`P0.4` `.NET 4.8`/NoPIA/PIA/`.NET 11`/SxS/cross-apartment marshaling/`9fkt` PIA `Requery` `0xC0000005`), `r-lock-mixed-engine/` (`P0.7` settled every `II-09 §20` `.laccdb`/`.ldb` byte-range formula identically on ACCDB & Jet 4 MDB + all 4 lock refusal policies + `WRITE-FAIL`).
  - **Batch 4 (`022499b8`, `11/11`):** `r-crash-order-payload/` (`P0.6` live ETW `etw:file-io` `dbForceOSFlush` × `dbUserCommitSync` & `@0xE02` write brackets), `r-oleaut-locale-corpus/` (`P1.1` 7-LCID `oleaut32.dll` + `kernel32.dll` + ACE SQL), `r-ado-stream-record-adox/` (`P1.3` + `M-03` `ADODB.Stream` UTF-8 surrogates, `Record`/`MSPersist`, live `ADOX.Catalog`/`OpenSchema`, true 3-page 250-col `Wide250` compact).
  - **Batch 5A (`69c5ca96`, `22/22`):** `r-ado-1b-keep/` structural recaptures & complete wide-set hygiene (`0` incomplete).
- **Remaining Unexecuted / Out-of-Box Oracle Capabilities (explicitly documented in *The Book* `v1.2.1`):**
  1. `R-WASM-1` live browser OPFS/SAB/Worker/Web Locks measurements (C# `NetWasm` portable model realized; live browser host telemetry deferred).
  2. Hardware power-loss / kernel torn-write injection beyond OS `FlushFileBuffers` ETW traces (`R-CRASH-1` hardware cuts).
  3. Real SMB network share multi-host lock tests (`WRITE-NET` / `R-LOCK-4` SMB) and clean Windows-without-ACE VM activation (`ACT-NAME` without ACE installed).

---

## Historical Baseline Snapshot (`2026-11-17`, Initial Two Qualification Rounds)

**State on 2026-11-17**, after two qualification rounds, the worker operations, the ETW recorder and the first owned
Access host (The Plan §8.1). The reference build is
Office Click-to-Run 16.0.20527.20196 x64, through the raw IDispatch lane. Sources:
- [qualified.md](qualified.md) holds the 259 qualification notes, each citing its records.
- `evidence/` holds the retained records. The rounds added `r-q-*`, `r-q2-*`, `r-ops`, `r-sample-rec`, `r-etw-rec` and `r-access-host`.
- The construction index of [II-16 §24](../book/II-16-development.md) (F-218 to F-222) gives each slice's deciding
  experiment branches.

The branch statuses were drafted by six Sonnet sub-agents from the records, completed with three rounds of follow-up
probes, and spot-checked against the records. Statuses:

| Status | Meaning |
| --- | --- |
| **Q** | qualified: designed probes established the behaviour's shape |
| **Q+T** | qualified, with a troublesome remainder |
| **F** | still needs one or two named follow-up probes |
| **T** | troublesome: cannot be settled without a capability we lack |
| **N** | not an ACE question (CalcDb side, browser lane, retired) |

## Summary

- **479 branch rows across 30 cards** (R-UDF-1's 11 rows are counted from the Access host on):

  | | Rows | Q | Q+T | F | T | N | unclear |
  | --- | --- | --- | --- | --- | --- | --- | --- |
  | After the first round | 468 | 164 | 103 | 30 | 122 | 44 | 4 |
  | After the worker operations | 468 | 186 | 120 | 10 | 104 | 44 | 4 |
  | Now | 479 | 187 | 125 | 10 | 109 | 44 | 4 |

  The last line: RO-NATIVE T to Q and EXPR-SANDBOX T to Q+T; R-UDF-1 gets UDF-NAME, UDF-SIGNATURE, UDF-CONTEXT and,
  with dialog handling, UDF-ERROR as Q+T, and its seven other branches as T.

  The notes record about 20 draft claims that later records corrected, among them the tie order under equal keys,
  TXN-CLOSE, the Double fold and the engine-identity note.
- **New worker operations made many troublesome rows ordinary questions:** `IEnumVARIANT` enumeration, by-reference and
  named arguments, raw activation with class factories and aggregation, `ITypeInfo::CreateInstance`, a recording event
  sink, and freezing a participant mid-call. Among the branches they settled are ACT-CLSID, ACT-FACTORY,
  ACT-AGGREGATE, ACT-TYPECREATE, STR-BYREF, DAO-ENUM, ADO-EVENT, ADO-RESULTS and READ-PATH.
- **ACE's writes and flushes are recorded exactly (ETW, `r-etw-rec`):** every WriteFile and FlushFileBuffers with offset,
  size and thread. A shared-session statement's pages are written by a background thread about 0.5 s later; an
  explicit CommitTrans writes them itself. One FlushFileBuffers follows each burst, from a timer thread 2.3 to 2.9 s
  later. Close, CompactDatabase and the exclusive creation session never flush. The sampling recorder (`r-sample-rec`)
  saw the same at the file-cache level.
- **The owned Access host runs (`r-access-host`),** on the main desktop by the owner's instruction for now: Eval and
  CurrentDb contexts, generated VBA functions in queries, and the standalone-DAO contrast. VBA errors and MsgBox open
  modal dialogs; the runner describes each by UI Automation and answers it by the question's policy (`r-access-dialog`).
- **How far construction can go:** the whole read path up to the first joined goal, W-08/native-read, is clear of
  unsettled ACE facts except one follow-up (CUR-POP) and our own byte analysis. The first wall is still durable
  writes: the exact order in which ACE writes data and index pages (CRASH-ORDER).

## Book order: the cards

| Card | Rows | Q | Q+T | F | T | N | What the T rows still need |
| --- | --- | --- | --- | --- | --- | --- | --- |
| R-ORACLE-1 | 21 | 7 | 7 | 0 | 3 | 4 | Access lane, ODBC-dialog name variants |
| R-STRING-1 | 11 | 7 | 0 | 0 | 3 | 1 | Native test objects, compression bytes |
| R-ACT-1 | 31 | 6 | 5 | 0 | 16 | 4 | Managed and XLL lanes, Access, an ACE-absent machine state |
| R-FMT-1 | 19 | 12 | 1 | 0 | 5 | 1 | Page and column-block bytes (W-04), Access reopen, patched files |
| R-FMT-2 | 29 | 5 | 8 | 0 | 13 | 3 | Row, LV and index-page bytes (W-04) |
| R-PRESERVE-1 | 12 | 7 | 1 | 0 | 3 | 1 | Bytes; Access objects |
| R-SORT-3 | 18 | 11 | 4 | 0 | 3 | 0 | Key bytes and the weight derivation (SORT-DERIVE) |
| R-LOCK-1 | 12 | 5 | 4 | 0 | 2 | 1 | ACLs, file mapping |
| R-LOCK-2 | 8 | 5 | 1 | 1 | 0 | 1 | — |
| R-LOCK-3 | 7 | 4 | 1 | 2 | 0 | 0 | — |
| R-LOCK-4 | 11 | 7 | 1 | 1 | 1 | 1 | SMB network |
| R-CAT-1 | 9 | 1 | 7 | 0 | 1 | 0 | CAT-X (Access and crash route); MSys rows refused to the default Admin |
| R-CURSOR-1 | 10 | 3 | 5 | 1 | 0 | 1 | — |
| R-TXN-1 | 14 | 7 | 4 | 2 | 1 | 0 | ODBC transactions |
| R-CRASH-1 | 16 | 1 | 2 | 1 | 5 | 7 | Page roles of the recorded writes (W-04), injection, power loss |
| R-EXPR-1 | 31 | 17 | 10 | 1 | 3 | 0 | The full function-by-context inventory |
| R-UDF-1 | 11 | 0 | 4 | 0 | 7 | 0 | ByRef, entry, ownership, effect, reentry, close and thread need instrumented callbacks |
| R-SQL-1 | 43 | 19 | 7 | 0 | 3 | 14 | Access contexts; overflow past $2^{31}$ rows |
| R-SQL-2 | 23 | 9 | 10 | 0 | 4 | 0 | Injected failures, storage-closure bytes |
| R-SQL-3 | 17 | 13 | 3 | 0 | 1 | 0 | Trace |
| R-DAO-1 | 15 | 5 | 6 | 1 | 3 | 0 | Member manifest, Access forms and reports |
| R-ERR-1 | 13 | 2 | 7 | 0 | 4 | 0 | VBA `Err`, a deferred-fill test object |
| R-ADO-1 | 25 | 15 | 7 | 0 | 3 | 0 | Network persistence |
| R-PAR-1 | 10 | 2 | 1 | 0 | 3 | 4 | Host contexts |
| R-ENC-1 | 8 | 3 | 2 | 0 | 3 | 0 | Protected temp backing, failures |
| R-LINK-1 | 11 | 3 | 6 | 0 | 1 | 1 | No cancel route in DAO; ODBC sources |
| R-COMPLEX-1 | 8 | 5 | 2 | 0 | 1 | 0 | Interrupted child writes |
| R-REBUILD-1 | 8 | 3 | 2 | 0 | 3 | 0 | Access Compact & Repair of forms and modules; failures |
| R-OLEDB-1 | 12 | 3 | 7 | 0 | 2 | 0 | Managed clients |
| R-ODBC-1 | 12 | 0 | 0 | 0 | 12 | 0 | ODBC entirely (DSN and driver prompts are forbidden by the conduct rules) |

R-UDF-1's rows come from the owned Access host (`r-access-host`). R-WASM-1 and R-CRASH-2 are not ACE questions. R-FMT-1, R-PRESERVE-1 and R-STRING-1 have no branch tables in the book; their rows use labels the
agents chose from the card's paragraphs.

## Dependency order: how far construction can go

The levels follow the start inputs of F-218 to F-222. As F-220 says, a deciding observation is not an unconditional
construction dependency: it selects a slice's policy and decides its completion. A slice is therefore judged by its own
deciding branches, and by whether a remaining T concerns its first scope.

### Clear to build now

- **W-01** capture-core and corpus-comparison. The remaining T items (the Access lane, and the ODBC-dialog name
  variants of OR-DESKTOP) are oracle capabilities, not behaviour CalcDb must match.
- **W-02** target-declarations, native-declarations-values and the scalar services. The DAO type library is captured
  whole, and activation is qualified. What ACT-META and ACT-DECL keep open is loading the library by GUID, version and
  path, and a machine without ACE.
- **W-PROBE/basic-native-effects** and **W-03** positioned-native and read-cache. The crash-trace branch of
  W-03/cache-algorithms decides write ordering, not reading.
- **W-04**, from the description inspector through rows-catalog-read, key-navigation and the cursors. Two kinds of
  work remain, and neither needs new ACE runs. One is byte interpretation of the retained images, the slices' own
  work. The other is the weight tables for Text keys (SORT-DERIVE), the largest piece of own analysis.
- **W-08/factory-host-core.** The activation branches (ACT-CLSID, ACT-FACTORY, ACT-AGGREGATE, ACT-TYPECREATE) are
  qualified.
- **W-08/native-read, the first joined goal.** One follow-up remains: CUR-POP, on when the unvisited rows of a
  500-row prefetch take their values.
- **W-05/edit-frames**, the in-memory edit state.
- **W-06** restricted-scalar, parser-binder-scan and relational-spill. The function-by-context inventory (EXPR-INVENTORY)
  grows with the evaluator. EXPR-SANDBOX is Q+T: in the Access contexts Environ and CurDir are refused by name and run
  inside VBA; other machine sandbox modes are not asked.

### The first wall: durable writes

**W-05/same-width-mutation, and everything that publishes to the file after it,** needs CRASH-ORDER: the order in
which ACE writes data and index pages. The ETW traces now give the issued order of every write and flush for inserts,
updates, deletes, commits and compaction (qualified.md, CRASH-ORDER issued order). What keeps the CRASH-ORDER rows T is
the page roles: which written page is data, index or map needs our W-04 byte analysis of the same files, not new
ACE runs. Power-loss and torn-write behaviour stay out of reach of a trace. The transaction flush branches
(TXN-FLUSH-COMMIT, -OP, -BEHIND) are qualified, and the traces show their mechanism.

### Later walls

| Area | What it needs |
| --- | --- |
| Sharing: W-10/native-readers-only, W-11, W-12 | RO-NATIVE is Q now; the rest of R-LOCK-2/3/4 is Q or F; SMB for the network combinations |
| Host extension, W-06/host-extension (R-UDF-1) | the owned Access host runs, with dialog handling; instrumented callbacks (reentry, close, ByRef) |
| ADO events and persistence, W-09/events-persistence-inventory | network persistence only; the event branches are qualified |
| Encryption: W-L1 | protected temp backing and failures |
| Links: W-L2 | cancel has no DAO route |
| Complex fields: W-L3 | interrupted child writes |
| Rebuild and repair: W-L4 | Access objects and failures |
| OLE DB: W-L5 | managed clients |
| ODBC: W-L6 | everything, under the conduct rules |

## Troublesome cases, by what would unblock them

| Capability | Unblocks | State |
| --- | --- | --- |
| Worker operations: enumeration, ByRef and named arguments, raw activation, aggregation, `ITypeInfo::CreateInstance`, an event sink, suspend and resume | DAO-ENUM, ACT-*, STR-BYREF, ADO-EVENT, ADO-RESULTS, READ-PATH, ERR-SNAPSHOT and others | **done** (`b2be2637`) |
| A sampling write recorder (suspend, page hashes, resume) | CRASH-ORDER at the file-cache level, CRASH-OBS | **done** (`r-sample-rec`); needs repeats per mutation class |
| A per-write and flush recorder (ETW, Microsoft-Windows-Kernel-File) | exact write and flush order, RO-NATIVE, CRASH-TRACE | **done** (`r-etw-rec`, installed 2026-11-17); paging (disk) writes are attributed only in part |
| Fault injection (I/O failures, memory, temp space) | ERR-OOM, ENC-FAIL, RB-FAIL, CX-FAIL, the injected parts of SQL-ACT-FAIL | large; not started |
| An owned Access host with dialog handling (UI Automation on the private desktop) | R-UDF-1, EXPR-SANDBOX, the Access contexts of R-EXPR-1 and R-SQL-1, CAT-X, RB-OPAQUE, the VBA lane of OR-OBS | **host and dialog handling done** (`r-access-host`, `r-access-dialog`, main desktop by owner instruction); the private desktop remains; task `b8sx` |
| Managed caller lanes (ExcelDna.Interop.Dao on .NET Framework 4.8 and .NET 10) | the OR-OBS managed lanes, OLE-MANAGED, ACT-MANAGED | medium; task `9fkt` |
| Byte-level interpretation of the retained images | FMT-*, II-05 index pages, SORT-DERIVE, STR-COMPRESS, slot reuse, the meaning of the sampled pages | our W-04 work; no new ACE run |
| An SMB share | WRITE-NET, network persistence, network combinations | setup |
| ODBC with DSNs or driver prompts | R-ODBC-1, LINK-SESSION ODBC sources, TXN-SUPPORT ODBC | forbidden by the conduct rules as they stand; an owner decision |

## Open follow-ups (F)

Ten rows keep a named follow-up probe, each in its note's **Open** line. Examples:
- CUR-POP: whether unvisited rows of a 500-row prefetch take their values at the first move or at their visit.
- DAO-CREATE: a Databases collection held before `CreateDatabase` did not reproduce its earlier count.
- TXN-CLOSE and TXN-SUPPORT (the ADO Rollback that raises 3001).
- RO-FAIL, READ-LIFE and CRASH-CONTROL each rest on one freeze sample.

## Notes on evidence and tooling

- Retained evidence is the answer records plus the bytes development reads back (fixtures, traces, lock files), all in
  the repository (The Plan §2.4, [evidence-storage.md](evidence-storage.md), 2026-11-18). Database images before and
  after a question are kept as facts only: role, length and SHA-256.
- Every probe ran on the private desktop with the window guard; no window was recorded.
- Designed kills are retained with notes taken from the killing participant's capture. Since `45e4fe85` the seal
  itself names the kill. The evidence log has an erratum for twelve earlier notes that named the wrong mechanism.

## Appendix: every slice of the construction index

Computed from the branch statuses. "Status" is the worst of a slice's deciding branches:
- **clear:** every deciding branch is Q or N;
- **clear with remainders:** some Q+T, or a T that needs only our own byte analysis;
- **follow-ups:** some F;
- **blocked:** some branch is entirely T of a kind that needs a new capability.

The judgement in "Dependency order" above weighs whether a blocked branch concerns the slice's first scope; this table
does not.

### F-218: Foundations and external effects

| Level | Slice | Status of its deciding branches | Follow-ups (F) | Troublesome remainder (T, and what it needs) |
| --- | --- | --- | --- | --- |
| 0 | W-01/capture-core | blocked | — | R-ORACLE-1 OR-DESKTOP [ODBC] |
| 0 | W-02/target-declarations | blocked | — | R-ACT-1 ACT-META [other]; R-ACT-1 ACT-DECL [other] |
| 0 | W-03/cache-algorithms | blocked | — | R-CRASH-1 CRASH-TRACE [fault/recording tooling] |
| 1 | W-01/corpus-comparison | blocked | — | R-ORACLE-1 OR-REPAIR [Access host] |
| 1 | W-02/native-declarations-values | clear with remainders | — | — |
| 1 | W-02/portable-domain | clear | — | — |
| 1 | W-03/private-images-coherence | clear with remainders | — | — |
| 1 | W-PROBE/basic-native-effects | clear with remainders | — | — |
| 2 | W-01/production-effects | blocked | — | R-CRASH-1 CRASH-TRACE [fault/recording tooling] |
| 2 | W-01/reduction | clear | — | — |
| 2 | W-02/portable-services | clear | — | — |
| 2 | W-02/shared-scalar-services | clear with remainders | — | — |
| 2 | W-03/browser-storage | clear | — | — |
| 2 | W-03/native-program-executor | blocked | — | R-CRASH-1 CRASH-FAILURE [fault/recording tooling] |
| 2 | W-03/positioned-native | clear with remainders | — | — |
| 2 | W-PROBE/crash-observation-control | blocked | R-CRASH-1 CRASH-CONTROL | R-CRASH-1 CRASH-OBS [fault/recording tooling]; R-CRASH-1 CRASH-TRACE [fault/recording tooling] |
| 3 | W-03/browser-read-cache | clear | — | — |
| 3 | W-03/read-cache | clear with remainders | — | — |
| 7 | W-01/dao-cost | clear with remainders | — | — |

### F-219: Native formats, local lockers and mutation

| Level | Slice | Status of its deciding branches | Follow-ups (F) | Troublesome remainder (T, and what it needs) |
| --- | --- | --- | --- | --- |
| 2 | W-04/description-inspector | clear with remainders | — | own analysis: R-FMT-2 FMT-SLOTS256 |
| 3 | W-04/row-catalog-algorithms | clear with remainders | — | — |
| 3 | W-04/weight-tables-per-sort-order | clear with remainders | — | own analysis: R-SORT-3 SORT-DERIVE |
| 4 | W-04/cursor-algorithms | follow-ups | R-CURSOR-1 CUR-POP | — |
| 4 | W-04/rows-catalog-read | clear with remainders | — | own analysis: R-FMT-2 FMT-SLOTS256 |
| 5 | W-04/browser-reader-cursor | follow-ups | R-CURSOR-1 CUR-POP | — |
| 5 | W-04/table-cursor | follow-ups | R-CURSOR-1 CUR-POP | — |
| 6 | W-04/key-navigation | clear with remainders | — | own analysis: R-SORT-3 SORT-DERIVE |
| 6 | W-05/edit-frames | clear with remainders | — | — |
| 7 | W-04/private-codecs | clear with remainders | — | own analysis: R-FMT-2 FMT-SHORTROOT |
| 8 | W-05/local-lockers-rebase | clear with remainders | — | — |
| 9 | W-05/same-width-mutation | blocked | — | R-CRASH-1 CRASH-ORDER-DATA [fault/recording tooling]; R-CRASH-1 CRASH-ORDER-INDEX [fault/recording tooling]; R-CRASH-1 CRASH-ORDER-REPEAT-REMOVE [fault/recording tooling]; R-CRASH-1 CRASH-ORDER-REPEAT-ADD [fault/recording tooling] |
| 10 | W-05/growth-structural-closure | blocked | — | R-CAT-1 CAT-X [Access host]; R-CRASH-1 CRASH-PROGRAM [other] |
| 10 | W-05/resolution-live-rollback | blocked | R-TXN-1 TXN-CLOSE | R-CRASH-1 CRASH-FAILURE [fault/recording tooling] |

### F-220: Expressions, SQL and native catalog writes

| Level | Slice | Status of its deciding branches | Follow-ups (F) | Troublesome remainder (T, and what it needs) |
| --- | --- | --- | --- | --- |
| 3 | W-06/restricted-scalar | blocked | — | R-EXPR-1 EXPR-INVENTORY [large matrix] |
| 4 | W-06/host-extension | blocked | R-EXPR-1 EXPR-DOMAIN | R-UDF-1 UDF-BYREF [instrumented callbacks]; R-UDF-1 UDF-ENTRY [instrumented callbacks]; R-UDF-1 UDF-OWNERSHIP [instrumented callbacks]; R-UDF-1 UDF-REENTRY [instrumented callbacks]; R-UDF-1 UDF-THREAD [instrumented callbacks]; R-EXPR-1 EXPR-EVAL [nested Eval limits]. UDF-NAME, UDF-SIGNATURE, UDF-CONTEXT and UDF-ERROR are Q+T (`r-access-host`, `r-access-dialog`) |
| 6 | W-06/parser-binder-scan | follow-up | R-CURSOR-1 CUR-POP | - |
| 7 | W-06/relational-spill | clear with remainders | — | — |
| 8 | W-06/measured-specialization | clear with remainders | — | — |
| 8 | W-07/new-database-image | follow-ups | R-DAO-1 DAO-CREATE | — |
| 10 | W-07/actions | clear with remainders | — | — |
| 10 | W-07/native-metadata-write | blocked | — | R-CAT-1 CAT-X [Access host] |
| 11 | W-07/ddl-full-coverage | blocked | — | R-CAT-1 CAT-X [Access host] |
| 11 | W-07/saved-definition | blocked | — | R-CAT-1 CAT-X [Access host] |

### F-221: Actual callers and visibility

| Level | Slice | Status of its deciding branches | Follow-ups (F) | Troublesome remainder (T, and what it needs) |
| --- | --- | --- | --- | --- |
| 2 | W-08/factory-host-core | clear with remainders | — | — |
| 2 | W-08/portable-caller | clear | — | — |
| 3 | W-08/activation-route-matrix | blocked | — | R-ACT-1 ACT-META [other]; R-ACT-1 ACT-DECL [other]; R-ACT-1 ACT-PROJECT [managed lanes]; R-ACT-1 ACT-MANAGED [Access host]; R-ACT-1 ACT-XLL [Access host] |
| 3 | W-08/browser-dynamic-path | clear | — | — |
| 3 | W-08/dao-inventory | blocked | — | R-DAO-1 DAO-MANIFEST [large matrix]; R-ACT-1 ACT-META [other]; R-ACT-1 ACT-DECL [other] |
| 3 | W-09/construction-policy | clear with remainders | — | — |
| 3 | W-10/browser-readers-only | clear | — | — |
| 4 | W-08/browser-query-write | clear | — | — |
| 4 | W-09/events-persistence-inventory | blocked | — | R-ADO-1 ADO-REENTRY [other] |
| 6 | W-08/native-read | follow-ups | R-CURSOR-1 CUR-POP | — |
| 6 | W-10/native-readers-only | follow-up | R-LOCK-2 RO-FAIL | - |
| 7 | W-09/native-read-query | clear with remainders | — | — |
| 8 | W-09/edit-client-batch | blocked | R-TXN-1 TXN-SUPPORT | R-ADO-1 ADO-DISCONNECT [network] |
| 10 | W-08/same-width-edit | blocked | — | R-ERR-1 ERR-OOM [fault/recording tooling] |
| 10 | W-09/immediate-edit | clear with remainders | — | — |
| 11 | W-08/edit-transaction-breadth | follow-ups | R-TXN-1 TXN-CLOSE | — |
| 11 | W-10/inprocess-visibility | follow-ups | R-CURSOR-1 CUR-POP | — |
| 12 | W-11/external-coherent-read | follow-ups | R-LOCK-3 READ-PATH; R-LOCK-3 READ-LIFE | — |
| 13 | W-12/local-shared-write | blocked | R-LOCK-4 WRITE-FAIL | R-CRASH-1 CRASH-PROGRAM [other] |
| 14 | W-12/network-feature-combinations | follow-ups | R-LOCK-4 WRITE-FAIL | — |

### F-222: Later native features and external consumers

| Level | Slice | Status of its deciding branches | Follow-ups (F) | Troublesome remainder (T, and what it needs) |
| --- | --- | --- | --- | --- |
| 0 | W-L6/manager-handles-descriptors | blocked | — | R-ODBC-1 ODBC-LOAD [ODBC]; R-ODBC-1 ODBC-ABI [ODBC]; R-ODBC-1 ODBC-STATE [ODBC]; R-ODBC-1 ODBC-DESC [ODBC]; R-ODBC-1 ODBC-DIAG [ODBC]; R-ODBC-1 ODBC-CLIENT [ODBC] |
| 5 | W-L1/native-codec-read | blocked | — | R-ENC-1 ENC-TEMP [other] |
| 6 | W-L2/native-link-read | blocked | — | R-LINK-1 LINK-CANCEL [other] |
| 6 | W-L5/factory-rowset | blocked | — | R-OLEDB-1 OLE-ACCESS [Access host] |
| 7 | W-L2/pushdown-source-outcomes | blocked | — | R-LINK-1 LINK-CANCEL [other] |
| 7 | W-L3/association-core | clear with remainders | — | — |
| 7 | W-L4/ownership-survey | blocked | — | R-REBUILD-1 RB-OPAQUE [Access host] |
| 7 | W-L5/commands-updates-consumers | blocked | — | R-OLEDB-1 OLE-MANAGED [managed lanes] |
| 7 | W-L6/bound-query-streams | blocked | — | R-ODBC-1 ODBC-ARRAY [ODBC]; R-ODBC-1 ODBC-FETCH [ODBC]; R-ODBC-1 ODBC-GETDATA [ODBC]; R-ODBC-1 ODBC-NEEDDATA [ODBC]; R-ODBC-1 ODBC-DESC [ODBC] |
| 8 | W-L3/ado-child-interface | clear with remainders | — | — |
| 8 | W-L3/dao-child-interface | clear with remainders | — | — |
| 10 | W-L1/phase-codec-write | blocked | — | R-ENC-1 ENC-FAIL [fault/recording tooling]; R-ENC-1 ENC-TEMP [other]; R-CRASH-1 CRASH-PROGRAM [other] |
| 10 | W-L3/child-calculated-history | blocked | — | R-COMPLEX-1 CX-FAIL [fault/recording tooling]; R-CRASH-1 CRASH-PROGRAM [other] |
| 11 | W-L1/credential-conversion | blocked | — | R-ENC-1 ENC-FAIL [fault/recording tooling]; R-ENC-1 ENC-TEMP [other] |
| 11 | W-L2/relink-metadata | blocked | — | R-CAT-1 CAT-X [Access host] |
| 11 | W-L4/destination-publication | blocked | — | R-REBUILD-1 RB-FAIL [fault/recording tooling] |
| 11 | W-L6/mutation-transaction-cancel | blocked | — | R-ODBC-1 ODBC-NEEDDATA [ODBC]; R-ODBC-1 ODBC-TXN [ODBC]; R-ODBC-1 ODBC-CANCEL [ODBC]; R-ODBC-1 ODBC-DIAG [ODBC]; R-ODBC-1 ODBC-CLIENT [ODBC] |
| 12 | W-L4/conservative-repair | blocked | — | R-REBUILD-1 RB-FAIL [fault/recording tooling]; R-ORACLE-1 OR-REPAIR [Access host] |
