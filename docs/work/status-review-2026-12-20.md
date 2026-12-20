# CalcDb Status Review — 2026-12-20 (Post-Checkpoint #46 / Process Review #18)

**Baseline commit:** `398da467` (Wave 155 / NativeAOT Checkpoint #46 `a764e21f` + Process Review #18 Entry 107).  
**Design authority:** [Book v1.1 Scope & Context](../book/00-scope.md) · [Register](register.md) · [Qualification Report](qualification-report.md) · [Book Proposals](book-proposals.md) · [Process Log](process-log.md).

---

## 1. Waves 153–155, Checkpoint #46 & Process Review #18 Summary

- **Landed through Process Review #18:** `W153-T2` (`844afb86`), `W153-T1` (`7c4154ab`), `W154-T1` (`7cfd7d50`), `r-q88-ready-gate` (`e665e1a5`, `4/4` ACE 16 kept-page probes), `W154-T2` (`65943673`), `W155-T1` (`d6bb9525`), `W155-T2` + **NativeAOT Checkpoint #46** (`a764e21f`, `420 s`, `8/8` unfiltered graph suites **`7,856 / 7,856`** passed including `Com 1,286 / 1,286` with all `49` NativeAOT tests), and **Process Review #18** (`398da467`, [process-log.md](process-log.md)).
- **CP46 Live ACE 16 Targeted Verify (`w155-checkpoint-46-verify` vs CP44 across 10 folders / `226` probes in `244 s`):**
  - **`+12` Gained + `+6` Added Direct Exact `Matched` (`+18` net since CP44; `+9` new since CP45) + `+2` `valid-standalone`, `0` Lost (zero regressions).**
  - **`r-q77-lab-ready-gate`: `5 / 5` (`100%` exact `Matched`)**, **`r-q87-ready-gate`: `5 / 5` (`100%` exact `Matched`)**, **`r-q86-ready-gate`: `4 / 4` (`100%` exact `Matched`)**, **`r-q88-ready-gate`: `2 / 4` call-clean** (`ddl-add-counter-notnull-uq-tilde-numeric-accdb-mdb` exact `Matched`, `sub-corr-exists-top-discriminator-accdb` `valid-standalone`), plus exact `Matched` flips on `r-fix-cat-txn/create-cx-history-accdb`, `r-q-expr-sql/sub-corr-shapes`, and `r-q55-cat-pct/ddl-alter-col-counter-accdb`.
- **Process Review #18 (`Entry 107`) Telemetry & Applied Fix:**
  - **RoslynSkills MCP:** `740` MCP calls across Waves 153–155 (`472` writers + `268` reviewers), **`116 / 121 = 95.9%` `roslyn_edit_transaction`** (`5/6` writers at `100%`), **`0` `ctx.read_window` across 60 consecutive sessions (Waves 141–155)**, `100%` warm-daemon reuse, `0` leaked daemons.
  - **Quality & Self-Check Rule:** Consecutive first-run green streak reached **`57 / 57`** through `r-q88-ready-gate`, snapped on `W154-T2` by 1 `CalcDb.Corpus.Tests` regression (`fb9bb1ee`) because `W154-T2` self-checked `Sql`/`Isam`/`Com` without `Corpus`. Added a standing rule in [landing-check.md](landing-check.md) requiring `CalcDb.Corpus.Tests` in self-checks whenever modifying `CalcDb.Catalog` or `CalcDb.Format`. Gate 4 applied `30` findings across `4,823` LOC (`6.22 / kLOC`), catching 1 Critical multi-Memo AppendOnly descriptor-order bug in `W155-T2` before landing (`0` rules found wrong after landing). Four-day `process-indicators.ps1` (`340` commits): **`86%`** engine share, **`93%`** first-run landing pass rate (`145` landings).

---

## 2. Where CalcDb Stands (C# Reference Implementation)

| Dimension | Standing at Checkpoint #46 (`398da467`) | Source |
|---|---|---|
| **Book Construction Slices (`II-16 §24`)** | **`81 / 81` (`100%`)** implemented as working C# slices (`0` unstarted; mix of `done` and `partial, usable` with open tails detailed in §4) | [register.md](register.md) |
| **Test Suites (Unfiltered, CP46 `a764e21f` + `Format`/`Perf`)** | **`8,151+` unit/replay/NativeAOT tests, `0` failures:** `Sql 2,677`, `Isam 1,610`, `Com 1,286` (incl. `49` NativeAOT & `.NET 4.8`/`.NET 10`/`CalcVBA` `vm3`+`jit` lanes), `Expressions 1,032`, `Corpus 400`, `Storage 326`, `Values 300`, `Format 285`, `Evidence 225`, `Perf 10` | CP46 run + `W153-T1` |
| **In-Process Replay Suites** | `184,544` SQL value checks, `30,442` SQL action checks, `3,189` expression checks, `1,921` ISAM edit checks — **`0` mismatched** (`KnownDifferences` empty) | CP46 `a764e21f` |
| **Wide Structural Parity vs Live ACE 16 (`calls.structural@2`)** | **CP44 Wide (`4,363` probes):** **`2,867` Matched + `10` Accepted + `810` `valid-standalone` = `3,687 / 4,363` (`84.51%`)**, `670` other mismatched, `3` ACE-crash `Missing`, `2` `Unresolved`, `1` `CandidateIncomplete`. **CP45 + CP46 live verify added `+18` net Direct Exact `Matched` + `+2` `valid-standalone` with `0` Lost** (`~85%` call-clean parity; `r-q77`, `r-q79`, `r-q80`, `r-q81..r-q87` all `100%` call-clean) | [process-log.md](process-log.md), CP46 verify |
| **Audit Backlog (`BUG-CRB-*` & `BUG-REV-*`)** | **`246 / 246` (`100%`)** closed (`136` `BUG-CRB-*` + `110` `BUG-REV-*`) | [register.md](register.md) |
| **Hot-Path Performance (`W-01/dao-cost`)** | Resident DAO scan & `Seek`: **`0.0 B/row`** (`PagePinLease`), **`0.0 B/seek`**, **`0.35–0.61×`** of ACE wall time; borrowed text reads reduced ADO/DAO/SQL string allocations by `81–100%`; `TrigKernel` bit-exact `Sin`/`Cos`/`Tan` | [register.md](register.md) |

---

## 3. Known Bugs, Open Behavioral Gaps & Refusal Taxonomy

Of the `676` non-`valid-standalone` entries on the CP44 wide run (`4,363` probes; `~656` after CP45/CP46 gains), they break down into four distinct classes rather than silent corruption bugs:

### 3.1 Honest Named Refusals (`NotModelled.*`, `MutationOpen.*`, `NotImplemented.*`, `NotObserved.*`, `SchemaAccept.*`)
- CalcDb intentionally refuses unrecorded ACE shapes by name (`3,238` call sites / `1,222` distinct refusal names in `src/` at CP46). Top refusal families: `MutationOpen.Publication` (`211`), `NotModelled.Edit` (`98`), `MutationOpen.ColumnType` (`47`), `NotModelled.SortOrder` (`42`), `NotModelled.QueryRecordCount` (`39`), `NotModelled.Storage` (`39`), `NotModelled.LinkedSource` (`36`), `NotModelled.AdoRecordCount` (`35`), `NotModelled.DynasetOrder` (`33`), `NotModelled.DdlAlterTable` (`31`), `MutationOpen.Rule` (`28`), `NotModelled.FieldProperties` (`27`), `NotModelled.Function` (`23`), `NotModelled.FieldType` (`22`), and `NotModelled.Subquery` (`21`).
- Concrete open refusal clusters at CP46:
  - **SQL & Expressions:** `N >= 16` unstable-sort tie order (`NotModelled.RowOrder` / `RepresentativeSpelling`, ~37 stops including `r-def-expr-sql/str-group-distinct-order-union`), `Timer()` (`NotModelled.Function`), `FindIndexedText`, joined/subquery `UPDATE`/`DELETE` edge forms, `DISTINCTROW` over complex joins, `IN 'external'`, `r-q76` remaining `4` probes (`calc-decimal00`, `having-without-groupby`, `jet4-mdb-ddl`, `union-null-param`), and `r-def-expr-sql/expr-nonjet-function-names` (`d=3`, wall-clock `NOW()`).
  - **Catalog / DDL / Complex / Calc:** `r-q88` remaining 2 kept-page probes (`calc-append-after-drop-and-broken-insert-accdb`, `ddl-drop-complex-empty-and-populated-accdb`), `r-def-expr-sql/ddl-type-names-{accdb,mdb}` (`d=3` `Field.Attributes` on `CHAR`), `ddl-alter-column-forms` / `ddl-column-clauses` / `ddl-name-and-size-limits` tails, `ALTER TABLE ADD COLUMN COUNTER` on empty/multi-page/LVAL tables, and `NotModelled.DdlDropComplexColumn`.
  - **Storage / ISAM / Cursors:** Multi-page table `PercentPosition` inverse (`20` `PercentPosition` stops, `x6bq` — 2-page/1-row-per-page exact, 3-page/4-page+ open at CP46), interior-free-page `PageAllocator` layouts beyond `192` pages (`SchemaAccept.Publication`), inner-split 1-page sizing (`split-inner-{below,middle}`), and `update-pwd-{accdb,mdb}` LVAL chain-freeing reservations.
  - **Sort Orders (`R-SORT-3`, `b999`):** `r-sort-3` (`23`) & `r-sort-3b` (`28`) — unprobed kana rows, mixed kana + flagged Latin, General `1033/1` non-ASCII logical index names, General 97 native key write edges, and non-Latin locale key write tables beyond the 15+ implemented locales.

### 3.2 Known Engine / COM Behavioral Differences & Open Bugs
- **ADO Batch / Client Cache (`r-q48-ado-batch-edits`, `24` stops):** `7` documented ACE stale-cache races noted in [qualified.md](qualified.md) plus unrecorded `Update(cols, vals)` / cursor-location / `Resync` combinations; `adPersistADTG` exact binary byte sizes (`5` file-diff cases); `AdoFields` still re-parses SQL in places instead of taking all metadata from `CalcDb.Sql` (`hq95`).
- **Multi-Handle / Multi-Process Locking & Visibility (`r-lock-3-4-txn` `34`, `r-def-cat-txn` `20`, `r-q-cat-txn-lock` `20`, `r-q46` `14`, `r-txn-1b` `13`):** `0x0E04` slot-2 header counter, `mh-rwrw-twows` `0x0E02` counter, depth-`>1` transactional DDL, mid-open `w32=32`, and live COM wiring of `WindowsNativeRangeAdapter` / `SharedWriteCoordinator` for cross-process ACE coexistence (`W-11`/`W-12`).
- **DAO / COM Remaining Edges:** `r-q2-cat-txn-lock` (`14`), `r-q50-jk44-ddl-vis` (`16`), `r-q54-excl-ddl-ix-cmd` (`14`), `r-q49-dt2-draftprops` (`11`), `r-cplx-rebuild` (`18`) — e.g., `DateCreated` on drafts (`5`), `CreateProperty` / `ValidationRule` edge cases, `DBEngine.Idle` depth-0 write-behind timer, and `TableDef`/`QueryDef` inherited properties.
- **File-Diff `stop=files` (`274` on CP44):** A substantial fraction are **ACE 16's asynchronous lazy write-behind** (`after-*-live` mid-run snapshots captured `0 ms` after `Execute` before `pause(1500)`/`Close`, where ACE has not flushed yet while CalcDb writes synchronously; e.g., `r-q45`, `r-q47`, `r-q49`, `r-q57`, `r-etw-rec`), plus unprobed page-allocation/free-map details in older non-kept-page folders (`r-q15`, `r-q19`, `r-q22`).

### 3.3 Harness / Fixture Defects (Not Engine Bugs)
- **`r-enc-link` (`15` stops, audited W150-T1):** `11` downstream probes depend on frozen `r-enc-link-linked.accdb` whose `MSysObjects.Database` hardcodes a deleted `.oracle-runs` absolute path from original capture; needs self-contained re-probing or `notComparable` classification.
- **3 `Missing` workers:** ACE itself crashed during capture on those 3 probes; **1–2 `Unresolved`/`CandidateIncomplete`** & wall-clock `Now()`/`Date()`/`Rnd()` probes (`r-wire/expr-clock-random`, `r-expr-1b` 3 wall-clock probes).

### 3.4 Approved Accepted Differences (`10` probes on CP44)
- **`ado-apartment` (`calls.trace@7`, owner decision 2026-11-20):** CalcDb's ADO is apartment-threaded per `II-13 §18` rather than implementing ACE's free-threaded `IMarshal` (`6` `r-q-wire` + `4` `r-act-1-thread` probes).

---

## 4. Work Items Not Completed Yet, Relative to The Book (`Book v1.1`)

Measured strictly against [00-scope.md](../book/00-scope.md) (`S1–S7`), [register.md](register.md), [qualification-report.md](qualification-report.md), and [book-proposals.md](book-proposals.md):

### S1. Clean-Room Rust Product Implementation (Major Unstarted Milestone)
- **Book scope:** *"CalcDb is a clean-room Rust implementation of the Jet 4 and ACE database engine for DNA Calc."*
- **Status:** **Not started.** Everything built to date is the **C# `.NET 11` / NativeAOT reference implementation** (`The Plan` milestone & design-verification engine). Porting the verified engine and sharing the `oleaut32`-compatible Rust foundation crate (`VARIANT`/`BSTR`/`SAFEARRAY`/`TrigKernel`/scalar conversions) with `CalcVBA` remains ahead.

### S1–S2. Remaining P1 / P2 Core Native Parity & Qualification Tails
- **Immediate parity queue (`w156+`):** Close the remaining 2 sealed `r-q88` probes (`calc-append-after-drop-and-broken-insert-accdb`, `ddl-drop-complex-empty-and-populated-accdb`), `r-def-expr-sql/ddl-type-names-{accdb,mdb}` (`d=3`), remaining `r-q76` (`4` probes), and `r-q89` LVAL chain-freeing probes (`update-pwd-{accdb,mdb}`). *(Note: Waves 156–157 & `r-q89-ready-gate` began working through this exact queue immediately after this snapshot.)*
- **Open algorithmic / specification gaps:**
  - `x6bq` multi-page table `PercentPosition` inverse (`R-CURSOR-1 CUR-POP`).
  - `N >= 16` SQL `RowOrder` / `RepresentativeSpelling` tie-breaking (`37` stops).
  - `b999` / `R-SORT-3` remaining kana / General 97 write-key edges.
  - `hq95` routing ADO field metadata cleanly from `CalcDb.Sql` bound `SELECT`s.
  - `W-08/activation-route-matrix` (`gs33`, `6w9p`): `ACT-NAME` compatibility names & CalcDb's own cross-apartment proxy/stub marshaling on a **machine without ACE installed** (untried), plus non-owned threads.
  - `W-01/dao-cost`: live private-desktop `calcdb-perf` runs across `.NET 4.8` and `CalcVBA` lanes and runtime `sql.plan.*` emission.

### S3. Portable / Off-Windows & Browser WASM (`R-WASM-1`, P3 `9 / 9` Slices)
- **Done:** All `9 / 9` P3 slices (`W-02/portable-domain`, `W-02/portable-services`, `W-03/browser-storage`, `W-03/browser-read-cache`, `W-04/browser-reader-cursor`, `W-08/portable-caller`, `W-10/browser-readers-only`, `W-08/browser-dynamic-path`, `W-08/browser-query-write`) are implemented as zero-Windows-dependency portable C# with full unit & ACCDB/MDB parity tests.
- **Not completed yet:**
  - Every P3 component carries **`IsObservedBrowserRuntime = false`** / **`IsObservedPortableRuntime = false`** — **live `wasm32` compilation, browser OPFS / `SharedArrayBuffer` / Worker / Web Locks runtime qualification (`R-WASM-1`), and real `CalcVBA` `I-FOUNDATION-1` / `I-HOST-1` integration** have not been executed yet.
  - **Linux / non-Windows native (`PortableNativeLp64`):** `W-03/positioned-native` Linux `pread`/`pwrite` adapter is not built; `PortableTargetSelector` explicitly refuses `PortableNativeLp64` (`NotModelled.PortableNativeNonWindowsTarget`).
  - `NotModelled.BrowserEncryptedCreate` (`W-L1` in browser).

### S4. Cross-Process Sharing (`W-11`, `W-12`) & Live Access Host (`W-06/host-extension`)
- **`W-11/external-coherent-read` & `W-12/local-shared-write` / `network-feature-combinations`:** Portable protocol + `WindowsNativeRangeAdapter` (`LockFileEx`) + `NetworkSessionSupervisor` are implemented and unit-tested, **but**:
  - Live COM `TransactionCoordinator` wiring for concurrent **reading beside an active ACE writer (`W-11`)** and **shared writing with ACE through `.laccdb`/`.ldb` lock ranges (`W-12`)** is not wired end-to-end yet.
  - **Multi-host SMB network testing (`R-LOCK-4 / WRITE-NET`)** has not been run (**`IsObservedSmbNetwork = false`**).
- **`W-06/host-extension` (`R-UDF-1`):** Portable expression/SQL/COM `HostContext` plumbing is done, **but** live Access host qualification (`OR-DESKTOP` moved from main desktop to private desktop, `b8sx`) and instrumented VBA callback probes (`UDF-BYREF`, `UDF-ENTRY`, `UDF-OWNERSHIP`, `UDF-REENTRY`, `UDF-THREAD`, `EXPR-EVAL` nested limits) remain open.

### S5. Crash Durability, Fault Injection & Oracle Service (`R-CRASH-1`, `W-01`)
- **Done:** `NativeProgramExecutor`, `ResolutionAttempt` / `CompileLiveRollbackProgram` (`W-05/resolution-live-rollback`), `CrashCutExporter`, `StorageEffectModel` (`W-01/production-effects`), ETW write/flush recorder (`tools/CalcDb.EtwRecorder`), and process-kill captures (`r-crash-1-kill`, `r-crash-1-midcall`).
- **Not completed yet:**
  - **Write-payload capture & hardware power-loss / torn-write oracle runs (`R-CRASH-1 CRASH-ORDER`, `CRASH-FAILURE`, `CRASH-PROGRAM`):** ETW captures offsets/sizes/flushes but not write payloads; `CrashCutExporter` and `StorageEffectModel` carry **`IsObservedAceOutcome = false`** and **`IsObservedWindowsDurability = false`**.
  - **Fault-injection infrastructure:** I/O failure, OOM, and temp-space injection (`ERR-OOM`, `ENC-FAIL`, `RB-FAIL`, `CX-FAIL`, injected `SQL-ACT-FAIL`) is not started ([qualification-report.md](qualification-report.md)).
  - **Oracle Service (`D-ORACLE-1`, [register.md](register.md)):** Steps 1–2 done; **Steps 3 (crash bisection / crash budget), 4 (Linux relay), 5 (private-desktop guard for broker/Office), and 6 (continuous `OR-REUSE` leakage checks)** remain open/blocked.
  - **`W-01/reduction`:** `T-EVID-17` malformed-format reduction, `T-EVID-26` fault-plan reduction, and multi-participant reduction remain open.
  - **`fh8f` (owner policy decision):** Retaining created/mutated DB file bytes in `evidence/` so `calls.trace@8+` compares created files offline on any machine.

### S6. Measured Specialization Calibration (`W-06/measured-specialization`)
- All 9 specialization rules + `WorkerCoordinator` + `SqlCostModel` are implemented and verified for parity, **but** live-hardware benchmark calibration (**`IsObservedLiveHardwareBenchmark = false`**) and expression-layer `T-EXPR-67..70` micro-attribution remain open.

### S7. Later Capabilities (`W-L1`..`W-L6`) Remaining Qualification
- **`W-L6` ODBC (`3 / 3` slices built):** Direct x64 `[UnmanagedCallersOnly]` ODBC 3.8 driver exports (`39` exports, descriptors, DAE, `SQLCancel`, transactions) are implemented and unit-tested, **but** **`IsObservedDriverManager = false`** — live `odbc32.dll` Driver Manager & `ACEODBC.DLL` `R-ODBC-1` (`12/12` branches `T`) are blocked pending an owner decision on DSN/driver-prompt conduct rules.
- **`W-L5` OLE DB (`2 / 2` slices built):** `CalcDb.OLEDB.12.0` / `Microsoft.ACE.OLEDB.12.0` provider implemented in NativeAOT, **but** external `System.Data.OleDb` (`.NET`) and Access OLE DB consumer qualification (`OLE-MANAGED`, `OLE-ACCESS`) remains open.
- **`W-L4` Compact & Conservative Repair:** Clean compact/convert + portable `ConservativeRepairer` salvage engine are built, **but** damaged-database controls, Access UI `Compact & Repair` comparisons (`OR-REPAIR`, `RB-OPAQUE`), and encrypted/fault-injected compact failure paths (`RB-FAIL`) remain open.
- **`W-L1` Encryption:** ACCDB AES-256-CBC/SHA-512 & Jet 4 RC4 read/write/`NewPassword`/`CompactDatabase` rekey are built, **but** Jet 4 `NewPassword` survival edges, protected temp backing (`ENC-TEMP`), and crash/failure paths (`ENC-FAIL`) remain open.
- **`W-L2` Linked Tables:** Native Access-file links work across DAO/SQL/transactions, **but** external non-Access link formats (Excel/CSV/ODBC), remote/ODBC link metadata, and re-probing the 11 stale-path `r-enc-link` fixtures remain open.
- **`W-L3` Complex Fields & History:** Attachment/MVF/Calculated/AppendOnly read/write/compact/DAO/ADO surfaces are built, **but** interrupted child writes (`CX-FAIL`), `r-q88` complex `DROP COLUMN` / `calc-append-after-drop`, and Access UI `ColumnHistory` remain open.

### Book Specification Sync (`Book v1.1` → `v1.2`)
- [book-proposals.md](book-proposals.md) holds **18+ concrete evidence-driven specification updates** (including `NoMatch` reset on `Move`, `CLSIDFromProgID` manifest mapping, `IndexKeys` final-byte digest, `DATETIME2` 42-byte layout, `ResultType` native code, `Null` validation admission, native leaf stored prefix, `SessionFile` deferred writer-lease trade-off needing an owner decision, incremental table-snapshot fixing, and predicate-free `DELETE` page release) waiting to be rolled into **Book v1.2**.
