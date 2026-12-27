# The Book of CalcDb — working record

Book **v1.2** · 2026-12-27 · [Release record](00-book-release.md).

## Current state

- **v1.2 empirically grounded design manuscript:** language-neutral systems-language specification targeting **C#/.NET 11** and **Rust** as peer implementation targets. Core Part I/II chapters (32 chapters) remain a 100% pure ACE-compatible specification, with brief seam pointers to the formally demarcated Extension Addendum [A-04](A-04-large-file-mode.md) (64 GiB `.accdb` Large-File Mode).
- Scope: [00-scope.md](00-scope.md), §§S1–S7; v1.1 `PRD-01–09` / `PRW-01–58` (PRW-37 dropped) and v1.2 `PRD-v1.2-01–08` / `CR-v1.2-01–38` govern. `W-11`/`W-12` (full multi-user `.laccdb`/`.ldb` + Linux `F_OFD_*`), Linux x64, and `W-L1`–`W-L6` are promoted into v1.2 scope; WASM (`wasm32`, `R-WASM-1`) remains an active v1.2 target (NetWasm for C#/.NET; native `wasm32` for Rust).
- Sealed empirical baseline: **`5,438` sealed JSON ACE 16 captures across `186` folders** (`evidence/`), including all `12/12` `R-LARGE-1` probes + live-peer seal discriminator (`evidence/r-large-1/`), captured against real Windows x64 Office Click-to-Run ACE 16 module builds (`ACEDAO`/`ACECORE`/`ACEES`/`ACEWSTR` `16.0.20527.20196` → `16.0.20729.20116`, `ACEERR` `16.0.20527.20016`, `ACEINTL` `16.0.20326.20022`, plus live Access 16 `16.0.20729.20116` for `R-UDF-1`). All `81/81` v1.1 slices have working realizations in C#/.NET 11 (`CalcDb v1.1.0` verified in Excel 16 x64 and Linux x64 `.NET 11`).
- Explicitly still unexecuted experiments: live browser `R-WASM-1` (OPFS/SAB/Web Locks), live `odbc32.dll` Driver Manager `R-ODBC-1`, and hardware power-loss / kernel-driver `R-CRASH-1` cuts (process-kill and write/flush reconstruction are executed).
- Platforms and client lanes: Windows x64 (`.NET Framework 4.8`-family, modern `.NET 10 LTS / 11`, Excel/Access VBA, x64 `.xll`), Linux x64 (`pread`/`pwrite` + `F_OFD_SETLK`), and `wasm32` (NetWasm for C#, native `wasm32` for Rust).
- Shared value: platform Automation `VARIANT` and real `BSTR` (**24-byte `VARIANT` on Windows x64**; target-ABI `16-byte` ILP32 on `wasm32`), also used by CalcVBA; Windows C# uses `oleaut32.dll` directly, backed off Windows by the CalcVBA shared `oleaut32`-compatible subset brief. Transcendentals match ACE 16 SSE2 bit patterns via MIT-licensed `AMD win-libm`.
- COM registration & adapters: DAO, ADO, OLE DB and ODBC are **permanent peer adapters** over common core/metadata services. Windows activation uses **dual-pair TypeLibs** (`CalcDb.Dao.tlb`/`CalcDb.Adodb.tlb` Own default + `.compat.tlb` for SxS/host-intercept/HKCU switcher).
- Closed v1.1 gaps: `RQ-TYPE-01` (`DATETIME2` 42-byte layout, scale-0 dynaset form, `VT_BSTR` `"MM/DD/YYYY HH:MM:SS.fffffff"` projection accepting ISO strings as inputs, `CStr` `0x800A0BFF`, year bounds), `ADO-ASYNC` under `D-CALL-1` (synchronous calls block; explicit `adAsync*` returns `adStateExecuting` (`5`), fires `WillExecute` synchronously on entry, transitions back to `adStateOpen` (`1`) upon completion, and supports `Cancel()` & external `.laccdb` lock-wait polling, while asynchronous `ExecuteComplete`/`FetchProgress`/`FetchComplete` sink delivery on a message-pumping STA remains an open/unobserved edge), and `II-09 §2` default DAO open lease (superseded by full `.laccdb`/`.ldb` shared admission).
- Verification: [A-03](A-03-reconciliation-audit.md) reconciles all `83` core ACE requirement rows + `6` demarcated `RQ-LARGE-01`–`06` extension rows, the nine criteria, `RC-01`–`39` (preserved) + `RC-40`–`56` (appended), and mechanical verification via `tools/verify-book.ps1` + `book-manifest.v1.2.json`. The supplied `A-04-review.claude-fable-5.2.v1.0.md` remains a historical review of v1.0.
- Version policy: generic patch/minor/major manuscript rules; stable IDs and short release entries ([policy](00-book-release.md)).

## Contents and estimates

Original page guidance is descriptive. The retained v1.0 estimates use 600 prose words/page plus table/code/diagram allowance; they are not PDF page counts or length targets. Current scope: 00-scope/I-16; source identity and reading order: the v1.2 release manifest (`book-manifest.v1.2.json`).

| No. | Section / matching II chapter | Original I / II pages | Estimated written I / II | State |
| --- | --- | --- | --- | --- |
| 01 | Architecture and compatibility boundaries | 0.75 / 3 | 1.9 / 9.9 | Scope, local concurrency, structural values and COM delivery |
| 02 | Values, strings and ownership | 1.25 / 7 | 2.7 / 10.5 | Platform values, structural copy and reentrant ownership |
| 03 | VFS, pager and page cache | 1.25 / 7 | 3.4 / 20.8 | Pager, slot/creation boundaries and browser generation/failure ownership |
| 04 | Format, rows, long values and allocation | 1.75 / 10 | 3.5 / 30.5 | Shared format description, short-root growth and new-database creation |
| 05 | Indexes and sort-order keys | 1.25 / 8 | 2.9 / 33.6 | General-family resources, derivation, refusal boundary and profile-driven decoder |
| 06 | Catalog, properties and QueryDefs | 0.75 / 5 | 2.9 / 29.7 | Catalog/creation, structural parameter capture and default-Admin preservation/refusals |
| 07 | ISAM, cursors and constraints | 1.5 / 9 | 3.3 / 34.2 | Traversal, sort consumers, default-Admin admission and owned action outcomes |
| 08 | Transactions, write ordering and crash recovery | 1.5 / 9 | 4.7 / 42.9 | Transaction/crash/completed-write directions, continuation and evidence witnesses |
| 09 | Locking, snapshots and owned work | 1.25 / 7 | 3.5 / 41.1 | Local lockers, leases, creation and COM-delivered work/cleanup |
| 10 | Expressions, sandbox and CalcVBA functions | 1.25 / 7 | 2.0 / 41.4 | Provider-reference context, structural capture and worker boundaries |
| 11 | Access SQL and execution | 2 / 12 | 3.8 / 45.9 | Action continuation, General-family planning and default-Admin SQL/refusals |
| 12 | DAO, ADO and observable object behavior | 1.5 / 8 | 4.7 / 46.4 | DAO/security, effective ADO providers, MS-ADTG and public action outcomes |
| 13 | COM, activation and DNA Calc integration | 1 / 5 | 6.1 / 42.9 | COM delivery/lifetime and external ADODB routing/inventory boundary |
| 14 | Platforms, WASM and extended v1.2 capabilities | 0.75 / 4 | 4.5 / 44.4 | Linux x64, active NetWasm/Rust WASM, promoted W-L1–W-L6, broker supervision, echoes and failure exits |
| 15 | Oracle, corpus, tests and performance | 1.25 / 5 | 5.8 / 45.8 | Crash/completed-write witnesses, SDK/thread probes and executed-prefix accounting |
| 16 | Research and development sequence | 1 / 4 | 12.6 / 40.3 | Construction acceptance/branch columns, inventory definitions and shared results |

Part I ≈ **68.3 pages**; Part II ≈ **560.3**. Appendices separate: A-01 sources ≈ **118.8**, A-02 experiments ≈ **98.6**, A-03 audit ≈ **18.5**, plus demarcated Extension Addendum [A-04](A-04-large-file-mode.md); retained v1.0 estimates, not final v1.2 page counts.

## Scope owner index

All **83** stable core ACE requirement IDs are retained (owner applies to I and II); the **6** opt-in Large-File Mode extension requirements (`RQ-LARGE-01`–`06`) are owned by Extension Addendum [A-04](A-04-large-file-mode.md). Full behavior/phase/support map: [I-16](I-16-development.md). Exact owning sections and recorded audit results: [A-03](A-03-reconciliation-audit.md). In v1.2, `RQ-TYPE-01` (`DATETIME2`) and `ADO-ASYNC` are empirically closed; `5,438` ACE 16 captures are sealed while `R-WASM-1`, `R-ODBC-1` Driver Manager, and power-loss `R-CRASH-1` remain unexecuted.

| Owner | Requirement IDs |
| --- | --- |
| 01 | RQ-PROD-01, RQ-OUT-01, RQ-OUT-02, RQ-SRC-01, RQ-SRC-02, RQ-PORT-01, RQ-ARCH-01 |
| 02 | RQ-VAL-01, RQ-VAL-03, RQ-TYPE-01 |
| 03 |  |
| 04 | RQ-PROD-03, RQ-PROD-04, RQ-PROD-05, RQ-STORE-03, RQ-FMT-01, RQ-FMT-02, RQ-FMT-03 |
| 05 | RQ-SEM-02 |
| 06 | RQ-SQL-08 |
| 07 | RQ-DAO-02, RQ-ISAM-01 |
| 08 | RQ-STORE-01, RQ-STORE-02, RQ-STORE-04, RQ-STORE-05 |
| 09 | RQ-LOCK-01, RQ-LOCK-02, RQ-LOCK-03, RQ-LOCK-04, RQ-CONC-01, RQ-CONC-02, RQ-CALL-04 |
| 10 | RQ-SQL-07, RQ-SEM-01, RQ-VAL-02, RQ-EXPR-01, RQ-EXPR-02, RQ-EXPR-03, RQ-CALL-03 |
| 11 | RQ-SQL-01, RQ-SQL-02, RQ-SQL-03, RQ-SQL-04, RQ-SQL-05, RQ-SQL-06, RQ-CALL-02, RQ-PLAN-01 |
| 12 | RQ-SEM-03, RQ-DAO-01, RQ-DAO-03, RQ-DAO-04, RQ-ADO-01, RQ-ADO-02 |
| 13 | RQ-PROD-02, RQ-COM-01, RQ-COM-02, RQ-COM-03, RQ-CALL-01, RQ-PORT-02, RQ-PORT-03, RQ-HOST-01 |
| 14 | RQ-PROD-06, RQ-LATE-01, RQ-LATE-02, RQ-LATE-03, RQ-LATE-04, RQ-LATE-05, RQ-LATE-06 |
| 15 | RQ-SRC-03, RQ-ORACLE-01, RQ-ORACLE-02, RQ-ORACLE-03, RQ-ORACLE-04, RQ-SIM-01, RQ-SIM-02, RQ-PERF-01, RQ-PERF-02, RQ-LEDGER-01, RQ-ORACLE-05, RQ-TEST-01 |
| 16 | RQ-PROCESS-01, RQ-DEV-01, RQ-DEV-02 |
| A-04 *(Extension Addendum)* | RQ-LARGE-01, RQ-LARGE-02, RQ-LARGE-03, RQ-LARGE-04, RQ-LARGE-05, RQ-LARGE-06 |


## Decisions

Status labels match chapters; reasons/conditions/reopening rules live there and in the plan.

| ID | Status | Current choice / next probe | Owners |
| --- | --- | --- | --- |
| D-ARCH-1 | Decided | One format, ISAM, evaluator, oracle and harness. | 01,07,11,12 |
| D-VALUE-1 | Decided | Platform VARIANT/BSTR (24 B Windows x64; target-ABI `16 B` wasm32); Windows C# uses `oleaut32.dll`, backed off Windows by CalcVBA shared subset; `DATETIME2` 42-byte layout & `AMD win-libm` transcendentals empirically qualified. | 02,10,13 |
| D-STRING-1 | Observed / Decided | Pinned fields; owned BSTR results; direct output with bounded decode reuse verified on DAO read loop (`R-STRING-1`). | 02,03,07,12 |
| D-FMT-1 | Observed / Decided | One page/row/value/map/index/key/catalog/property description and creation recipes (`R-FMT-1/2`, `CAT-NEW`, `134`+ fixtures); `0x6E..0x71` sort descriptor and `ResultType` native type codes qualified. | 04,06 |
| D-OPAQUE-1 | Observed / Decided | Preserve unknown bytes and references; preflight unsafe relocation before mutation (`R-PRESERVE-1`, `calls.structural@2`). | 04,06,14 |
| D-PAGER-1 | Observed / Decided | Buffered positioned VFS (`Win32` + Linux `pread`/`pwrite`); demand-allocated `PageCache` (`64`-frame lazy blocks, `dbMaxBufferSize`), stable pins, private images and bounded spill. | 03,08,09 |
| D-SORT-1 | Decided | General family + 15+ empirically verified international collations + `;LANGID=0x9999` + Memo 255-unit prefix indexing; exact Jackcess/derived tables; full-byte long-key CRC; unmodelled orders refuse `NotModelled.SortOrder`. | 05,10,11 |
| D-INDEX-1 | Observed / Decided | High fences, stable root, byte-balanced split, empty-only removal, native short-prefix selection (`F-58` constructed prefixes vs native leaves), and `3022` split-rollback 2-page holes (`r-q113`). | 03,04,05,07,08,16 |
| D-CATALOG-1 | Observed / Decided | Typed native catalog, preserved property/query records, `MSysObjects.LvProp` spill rules (`r-q113`), and synthesized initial images (`R-CAT-1/CAT-NEW`). | 06,11,12 |
| D-CURSOR-1 | Observed / Decided | Root/body/occurrence identity; plain-table snapshot incremental whole-row population (`r-q12`), `Move*` clears `NoMatch` (`c1/pos-find`), composite index seek pushdown (`r-q105`), `GetRows` large blocks (`65,536`). | 07,12 |
| D-TXN-1 | Observed / Decided | Concurrent local lockers, finite native conflicts and fresh-base resolution; private rollback preserves siblings; `750 ms` shared ACCDB burst (`r-q113`). | 08,12 |
| D-WRITE-1 | Observed (process-kill); power-loss open | One final image/page per publication unit; `calls.structural@2` 4-view verification + `verify-ace`; process-kill & write/flush reconstruction executed, hardware power-loss open. | 03,04,08,09,16 |
| D-UNDO-1 | Decided | ACE-first baseline and exact conditional recovery predicate retained as U-OWNER-RECOVERY; no planned optional implementation. | 03,08,09,15,16 |
| D-UNDO-2 | Retired | Unplanned idea only; protocol/card/slice removed; reconsider after real programs show a useful window. | 03,08,15,16 |
| D-LOCK-1 | Observed / Decided | All four process-sharing steps in v1.2 core via `.laccdb`/`.ldb` (`r-lock-1-2`, `r-lock-perm`, `r-lock-3-4-txn`, `r-q96`–`r-q109`) + Linux `F_OFD_SETLK` (`PosixLockFile`); Step 1/2 retained as read-only-directory fallback. | 03,08,09,14 |
| D-SNAPSHOT-1 | Observed / Decided | ACE in-process semantics + live external `.laccdb`/`.ldb` shared read/write (`W-11`/`W-12`); separate lockers, native conflicts/retries, `Idle(8)` refresh ladder and fresh-base rebase. | 03,07,08,09 |
| D-CALL-1 | Decided | Synchronous public calls block with no async runtime required; explicit ADO `adAsync*` opt-in returns `adStateExecuting` (`5`), fires `WillExecute` synchronously on entry, transitions back to `adStateOpen` (`1`) upon completion, and supports `Cancel()` & external `.laccdb` lock-wait polling (`r-str-ado-act/ado-async`, `r-q2-ado-misc/ado-events-async-execute` `e1d912d59c.a1`, `r-q2-ado-misc/async-lock-wait-cancel` `fbc13f5702.a1`, `r-q62-ready-gate/ado-async-and-open-schema-edges-accdb` `b4f49df021.a1`); async `ExecuteComplete`/`FetchProgress`/`FetchComplete` sink delivery on a message-pumping STA remains an open/unobserved edge. | 09,10,12,13 |
| D-EXPR-1 | Observed / Decided | Shared typed nodes, resumable demand/coercion, `ValidationRule` `Null` admits (`EXPR-MUTATION`), `IIf` short-circuiting (`r-access-host`), `Min(Text) == "" -> VT_NULL` (`r-ado-1b`). | 10,11 |
| D-UDF-1 | Observed / Decided | Supplied provider reference, Access 16 `R-UDF-1` callbacks across `GROUP BY`/`HAVING`/`ORDER BY`, re-entrant `CurrentDb.OpenRecordset`, `3388` refusal in `DefaultValue`/`ValidationRule`. | 10,13 |
| D-SQL-1 | Observed / Decided | Scalar-demand graph, composite index seek pushdown (`r-q105`), full-row `DISTINCTROW`, exact state/frontier spill, separate crosstab schema, `CHECK` constraints (`r-q100`). | 10,11 |
| D-ACTION-1 | Observed / Decided | Protected action membership, predicate-free `DELETE FROM T` table-page release (`r-q17`/`r-q19`/`r-q20`), `SQL-CONTINUE`, default-Admin `OWNERACCESS`. | 07,08,11 |
| D-PAR-1 | Decided | Workers must preserve accepted serial rows, Double folds, effects and errors. | 09,10,11 |
| D-OBJECT-1 | Decided | Permanent peer adapters (DAO, ADO, OLE DB, ODBC) over shared core/metadata services (ADO not routed through OLE DB); DAO priority; ACE ADO + MSPersist; default-Admin/refusal scope. | 07,12,13,14 |
| D-ACT-1 | Decided | Windows `Apartment` registration (ADO deliberately `Apartment` vs ACE FTM as named difference); dual-pair TypeLibs (`CalcDb.Dao.tlb`/`CalcDb.Adodb.tlb` Own + `.compat.tlb`), saved disk TLBs, HKCU switcher, host ADODB routing outside CalcDb. | 13 |
| D-HOST-1 | Observed / Decided | Retained bootstrap/provider capabilities; host policy (`PreferAce`/ACE-absent/`PreferCalcDb`) outside CalcDb; `ISupportErrorInfo` on all DAO/ADO objects. | 13 |
| D-WASM-1 | Provisional (NetWasm / Rust wasm32 active target) | Active v1.2 target via NetWasm (C#) and native `wasm32` (Rust); portable 8-layer core compiles/runs on NetWasm (`netwasm-status-2026-12-24.md`); live browser `R-WASM-1` (OPFS/SAB/Web Locks, `Wasm32Ilp32` ABI, `oleaut32` shared subset) remains unexecuted. | 03,13,14 |
| D-EVIDENCE-1 | Observed / Decided | Exact evidence classes, `calls.structural@2` 4-view verification + `verify-ace`, long-lived named-pipe oracle broker (`oracle-service.md`), executed-prefix accounting, and blocked-removal 1-minimality (`F-201`). | 04,09,11,15 |
| D-ORACLE-1 | Observed / Decided | One capture service; multi-module Office C2R ACE 16 identities captured per run (`16.0.20527.20196` → `16.0.20729.20116`, `ACEERR`, `ACEINTL`, Access 16 `16.0.20729.20116`). | 15,16 |
| D-PERF-1 | Decided | Actual DAO loops > bulk SQL > WASM; semantic twins, composite index seek pushdown, demand-allocated `PageCache`, paired costs and negative results. | 02,03,07,11,15 |
| D-LATER-1 | Observed / Decided (v1.2 scope) | `W-L1`–`W-L6` promoted into v1.2 scope (encryption, links, complex/calculated/history, compact/repair, OLE DB, ODBC); `R-ODBC-1` Driver Manager remains unexecuted. | 03–14,16 |
| D-LARGE-1..6 *(A-04)* | Oracle-Qualified (`R-LARGE-1` 12/12) | Opt-in 64 GiB `.accdb` Large-File Mode extension: 3-state lifecycle (`524,287`-page wall / `DAO 3049`), `63`-byte inline `MSysDb.LvProp` `"CalcDbLargeMode"` (`0xFF`), mandatory Page 0 `0x80` seal (`DAO 3956`/`3343`, `0` B written), exclusive OS file admission (`FILE_SHARE_NONE`) for Phase 1 seal, UsageMap relocation (`owner = 0`), split-band 64-bit locks, streaming `CompactFile`. | A-04 |

## Shared contracts

| ID | Current invariant | Owners |
| --- | --- | --- |
| K-VALUE | Real platform Automation layout; structural copy branches own backing/partial outputs; native precision lasts until evidenced conversion. | 02 |
| K-STRING | Exact-length real BSTR; pinned/scratch borrows never escape as owned results; matching allocator/copy rules. | 02 |
| K-PAGE | Immutable pins/private images; preserve registered lazy-reader sources before overwrite; concurrent overlays grant no external write permission. | 03 |
| K-FORMAT | One evidenced description; preserve unknown content/references or refuse unsafe mutation before publication. | 04 |
| K-KEY | Byte-exact native keys; no generic host collation substitute. | 05 |
| K-CATALOG | Native metadata/raw records authoritative; typed identity, owned bindings and object/namespace/context validity. | 06 |
| K-CURSOR | Root/body/occurrence distinct; independent state; family owns issued bookmarks; lifecycle follows captured policy. | 07 |
| K-TXN | Separate Workspace/Connection lockers and accepted deltas; fresh-base resolution/rollback preserves siblings and exact receipts. | 08 |
| K-LOCK | External leases, local lockers, finite conflict retries and short publication gate are distinct; no latch across waits or foreign code. | 09 |
| K-WORK | Register ownership before submission; one CloseAttempt; cancellation retains exact work/grants through settlement. | 09 |
| K-THREAD | Blocking calls; supplied-reference COM delivery; structural argument/cleanup ownership, no latch across foreign code, effect replay or ancestor wait. | 10,13 |
| K-PAR | Workers preserve serial semantic steps, exact state, demand and bounded completion owners; ordered partial sums insufficient. | 11 |
| K-ERROR | Owned effects and independent channels; capture first, bounded diagnostic retirement, no replay through failure. | 12,13 |
| K-COM | Real target ABI/type graph; proven activation, retained host/code/allocator owners and complete portable services. | 13 |
| K-EVIDENCE | Exact input/history and raw attempts; versioned comparisons; refused/missing/unresolved stay visible; evidence classes distinct. | 15 |
| K-IO | Raw count differs from proved prefix; retain possible effects; no unqualified suffix retry or cancellation rollback. | 03 |
| K-ADMISSION | Checked bounds then reservation; separately account owned capacity, pins/history, dirty images and spill. | 02,03 |
| K-CRASH | ACE-first parity; D-UNDO-1 conditional predicate retained, D-UNDO-2 unplanned; exact acceptance left to implementation. | 03,08 |
| K-PREFLIGHT | Prepare references/allocations before publication; never move or repeat user effects to do so. | 04 |
| K-EXPR | Declared origin and shared values; resumable demand/coercion/errors, explicit acceptance, occurrences and pattern state. | 10 |
| K-PLAN | Inspect installed graph/actual continuation; spill preserves global accepted frontier; action membership/value views separate. | 11 |
| K-BROWSER | Exact request/session/handle response echoes; supervisor-owned sticky failure; initial EndSession and guarded ReturnError; residual effects/leases remain owned, and timeout proves no settlement. | 03,14 |

## Research and integration tasks

**35 card IDs are reserved in v1.2:** `33` active core ACE cards, `1` retired core card (`R-CRASH-2`), plus `1` Extension Addendum card (`R-LARGE-1`, 12 probes + live-peer seal discriminator, Complete & Sealed in `evidence/r-large-1/`). Of the `34` active cards, `31` have sealed ACE 16 / Access 16 captures (`5,438` records across `186` folders); `R-WASM-1`, `R-ODBC-1` (Driver Manager), and hardware power-loss `R-CRASH-1` cuts remain explicitly unexecuted. Current conditions and branches: [A-02](A-02-experiments.md); `T-COMPACT-1` remains within `R-ORACLE-1`.

| Task | Next result | Owner / size |
| --- | --- | --- |
| R-ORACLE-1 | Exact questions, owned attempts, lossless capture and calibrated comparison | 15 / M |
| R-STRING-1 | DAO value/materialisation cost and ownership | 02 / M |
| R-FMT-1 | Format families and minimal valid files | 04 / L |
| R-FMT-2 | Rows/LV/maps, FMT-SLOTS256 and FMT-SHORTROOT; read-only index extraction | 04 / L |
| R-PRESERVE-1 | Unknown objects and shared opaque references | 04 / M |
| R-SORT-3 | SORT-DERIVE full-unit/context tables and SORT-CHECK exact General-family keys | 05 / L |
| R-CAT-1 | CAT-NEW initial images; catalog/property/query recipes and public lifetimes | 06 / L |
| R-CURSOR-1 | Native cursor state, population, identity, search, edit, provenance and lifetime | 07 / L |
| R-TXN-1 | Workspace frames, participant outcomes, force, visibility and lifetime | 08 / L |
| R-CRASH-1 | Capture/reconstruct crash states and compare openers; precise acceptance settled in implementation | 08 / L |
| R-CRASH-2 | Retired; FAIL-OWNER→R-TXN-1, FAIL-FRONTIER/OWNERS and CRASH-FAILURE→R-CRASH-1 | 08 / — |
| R-LOCK-1 | Mutual exclusion, identity/authority and owned release | 09 / M |
| R-LOCK-2 | Reader coexistence and continuous writer exclusion | 09 / M |
| R-LOCK-3 | Protected input graphs and refresh beside ACE | 09 / L |
| R-LOCK-4 | Shared rebase, rollback and local/SMB ownership | 09 / XL |
| R-EXPR-1 | Declared/value types, staged evaluation, patterns, mutation and context capabilities | 10 / L |
| R-UDF-1 | Host resolution, signature ownership, current admission and reentrant continuation | 10 / M |
| R-SQL-1 | Parser/binder, ranges/joins, relational domains, aggregates and owned execution | 11 / L |
| R-SQL-2 | Protected actions, SQL-CONTINUE counts/receipts and default-Admin SQL-OWNERACCESS | 11 / L |
| R-SQL-3 | DISTINCTROW classes/provenance, TOP and independent schema/population timing | 11 / L |
| R-DAO-1 | Default-Admin DAO, protected bytes, named security refusals and member lifecycle | 12 / XL |
| R-ADO-1 | Effective provider/refusal, MS-ADTG two-way persistence, and explicit `adAsync*` state/cancel/lock-wait captures (async STA `ExecuteComplete`/`Fetch*` sink delivery remains open) | 12 / L |
| R-ACT-1 | Apartment activation/lifetime and ACT-ADO-SCOPE with external routing inputs | 13 / M |
| R-PAR-1 | Serial semantic frontier, bounded worker ownership and measured benefit | 11 / M |
| R-WASM-1 | Actual portable domain, exact mailbox echoes, supervised failure exits, dynamic storage and readers | 14 / M |
| R-ERR-1 | Owned error channels, dispatch binding and publication under reentry | 12 / M |
| I-FOUNDATION-1 | FOUND-SDK native capture; structural copies and actual shared/portable service closure | 13 / S |
| I-HOST-1 | Explicit host bootstrap, actual runtime/caller capability and residual ownership | 13 / M |
| R-ENC-1 | Native codec profiles, password/SID changes and stored-byte outcomes | 14 / L |
| R-LINK-1 | Native link identity, demand-safe pushdown and source outcomes | 14 / L |
| R-COMPLEX-1 | Parent/child identity, attachment grammar and calculated/history policy | 14 / L |
| R-REBUILD-1 | Typed relocation, destination publication and conservative salvage | 14 / L |
| R-OLEDB-1 | Actual provider properties, accessor buffers and retained rows/errors | 14 / L |
| R-ODBC-1 | Driver Manager states, descriptor buffers and staged execution (still unexecuted) | 14 / L |
| R-LARGE-1 *(A-04)* | 12 Large-File Mode ACE 16 probes + live-peer seal discriminator (Complete & Sealed, `evidence/r-large-1/`) | A-04 / M |

Active affected test counts / retained IDs: T-PAGER **18/18**, T-LOCK **67/67**, T-TXN **44/54**, T-SQL **85/86**, T-OBJ **77/78**, T-EVID **44/45**, T-PLAT **64/65** (core ACE); plus **T-LARGE-01..18** (`18/18`, Extension Addendum [A-04](A-04-large-file-mode.md)); retired T-TXN-43–52, T-SQL-77, T-OBJ-26, T-EVID-30 and T-PLAT-21 remain reserved. New T-SQL-85/86 and T-OBJ-77/78 retain the current default-Admin/refusal, password and action witnesses; active coverage excludes the retired families.

## Development tasks

All `19` core ACE package identities (`81` active slices + retired `W-05/optional-undo`) remain intact and have working realizations in C#/.NET 11; v1.2 adds Extension Addendum package **`W-13`** (`5` slices in [A-04](A-04-large-file-mode.md), with `W-13/large-file-oracle` Complete & Sealed). Every construction row names acceptance families and deciding branches. Document coverage and implementation qualification remain separate claims.

| Work | Result | Size |
| --- | --- | --- |
| W-01 | Oracle capture core, immutable native histories, comparison/reduction and cost records | L |
| W-02 | Shared target declarations, values and consumed Automation services | M |
| W-PROBE | Native I/O/exclusion basics and external ACE crash observation | M |
| W-03 | Blocking VFS/pager, native exclusion and browser storage qualified by R-WASM-1 | L |
| W-04 | One format, native read ISAM/catalog path and weight tables per sort order | XL |
| W-05 | Native mutation, concurrent local frames, fresh-base resolution and compatible persistence; optional undo removed | XL |
| W-06 | Read-only SELECT and shared expression service | L |
| W-07 | Actions, DDL, native QueryDefs and new-database image synthesis | XL |
| W-08 | DAO activation/host, native read/edit and actual portable-client slices | XL |
| W-09 | Effective ACE/MSPersist routes, counted other/default-provider refusals and peer-adapter ADO/persistence | L |
| W-10 | Reader-only process admission and ACE in-process visibility; local rebase is core work | L |
| W-11 | Reading beside ACE writer (promoted into v1.2 core) | L |
| W-12 | Full shared writing with ACE + Linux `F_OFD_*` (promoted into v1.2 core) | XL |
| W-L1 | Native encryption and credential/conversion operations (promoted into v1.2 scope) | L |
| W-L2 | Native links and source-specific execution (promoted into v1.2 scope) | XL |
| W-L3 | Multivalue, attachment, calculated and history preservation (promoted into v1.2 scope) | XL |
| W-L4 | Native compaction, publication and conservative repair (promoted into v1.2 scope) | XL |
| W-L5 | Genuine OLE DB peer adapter and real consumers (promoted into v1.2 scope) | XL |
| W-L6 | ODBC driver peer adapter and actual Driver Manager clients (promoted into v1.2 scope; `R-ODBC-1` open) | L |
| W-13 *(A-04)* | Opt-in 64 GiB `.accdb` Large-File Mode extension (`5` slices; `W-13/large-file-oracle` Complete & Sealed) | XL |

## Reconciled inventories

These are document definitions reconciled by `tools/verify-book.ps1`, not executed test counts. The full counting method, per-family table and retirement list are in [A-03](A-03-reconciliation-audit.md).

| Inventory | v1.2 count (core ACE + A-04 extension) |
| --- | --- |
| Requirements (`RQ-*`) | `83` core ACE active + `6` Extension Addendum (`RQ-LARGE-01`–`06`) = `89` active. |
| Decisions (`D-*`) | `29` core active + `1` retired (`D-UNDO-2`) + `6` Extension Addendum (`D-LARGE-1`–`6`) = `35` active, `1` retired. |
| Numbered test families | `677` core retained (`663` active, `14` retired; `T-COMPACT-1` counted separately) + `18` Extension Addendum (`T-LARGE-01`–`18`) = `695` retained (`681` active, `14` retired). |
| Research/integration cards | `34` core retained (`33` active, `R-CRASH-2` retired) + `1` Extension Addendum (`R-LARGE-1`, Complete & Sealed) = `35` retained (`34` active, `1` retired). |
| Work packages and construction slices | `19` core packages (`81` active slices + retired `W-05/optional-undo` = `82` core names) + `1` Extension Addendum package `W-13` (`5` slices) = `20` packages, `86` active slices (`87` retained names). |
| Construction edges (core `II-16`) | `147` start + `35` completion additions = `182` unconditional edges; `41` named conditional edges; `223` typed edges, `221` distinct prerequisite/consumer pairs. Five conditional selectors remain unexpanded. |
| Selected observation graph | `24` nodes, `30` edges. |
| Sources (`A-01`) | `629` active rows: `601` Fact, `21` Concept, `7` Code reuse; `10` retired IDs remain reserved, making `639` retained source identities. |
| Figures | `227` reserved core IDs: `224` active, `3` retired (`F-64`–`F-66`); `226` active captions. |

The named construction graphs and the selected observation graph are acyclic. Unexpanded selectors and actual native/portable qualification remain outside that document check.

## Terminology

| Term | Current meaning |
| --- | --- |
| Initial / Core v1.2 scope | Scope §§S1–S6, including full ACE in-process semantics, all four process-sharing steps (`.laccdb`/`.ldb` + Linux `F_OFD_SETLK`), Linux x64, active `wasm32`, and promoted `W-L1`–`W-L6`. |
| Sharing step | One of four external process protocols; separate from ACE in-process locker/visibility behavior. |
| Exclusive fast path | Simplification under genuine external file exclusion; other local lockers may still exist. |
| Snapshot | A particular visibility/view mechanism; ACE object behavior decides where it applies. |
| Authoritative database | The Jet/ACE Access file; no CalcDb side database or WAL. |
| Private undo | Recorded, unplanned D-UNDO-2 idea; D-UNDO-1 constraints remain if reconsidered. |
| Canonical Variant | Current platform Automation VARIANT shared with CalcVBA, real BSTR; 24 bytes on Windows x64. |
| Borrowed view | Non-owning field/page/string access whose pin/buffer/generation lifetime is explicit. |
| Serial equivalence | Worker result equals the selected serial path, including row order and Double sums. |
| Observed | Supported by an identified, sealed execution/capture in `evidence/` (`5,438` records across `186` folders in v1.2). Experiments still unexecuted (`R-WASM-1`, `R-ODBC-1` Driver Manager, power-loss `R-CRASH-1`) remain explicitly labelled unexecuted. |
| Documented | A named public reference states it; target-build verification may still be required. |
| Qualified | The implementer accepts the named implementation, profile, caller and failure context against its deciding experiment branch and acceptance families. The branch result record links the decision, captures/comparison and limits through its evidence manifest; the implementation profile records the selected policy. Qualification applies only within that recorded scope. |
| Established | The implementer records a supported conclusion from named documentary evidence or repeatable controlled observations, together with its scope, contrary evidence and unresolved limits in the branch result record. A native-behavior conclusion requires native evidence; documentation alone does not establish parity. |
| Recommended / provisional | A design choice supported by reasoning / a choice awaiting a named experiment or product condition. |
| Opaque preservation | Required unknown payload bytes are retained with safe references; whole-file identity after an edit is not implied. |
| Pass | Matched the named actual oracle comparison; refused, missing, mismatched or unresolved required cases remain non-matches. |
| S / M / L / XL | Relative complexity definitions in I-16; never elapsed durations. |
| Persistence cut | A recorded interruption boundary with a defined failure model and persistence frontier; compared by semantic milestones, not equal engine write ordinals. |
| File incarnation | The identity of the actual file object and its relevant lifetime, not merely a path or matching byte content. |
| Population state | How much of a cursor result has been discovered; separate from total cardinality, current position and NoMatch. |
| Statement frame | Internal rollback/progress scope for one edit/action; distinct from a user-visible Workspace nesting level and from durability. |
| Row provenance | Contributing source identities and required values carried through operators for updateability and Access-specific duplicate behavior. |
| Evaluation context | Expression use, bindings, locale/collation, wildcard mode, sandbox, function generation and injected effects; part of binding/continuation validity. |
| Initial-scope coverage | All applicable initial members/contexts, with deferred product capabilities still separately visible. |
| Work slice | A named subset with its own prerequisites; package completion is not implied. |
| VFS broker | Host storage-only worker for asynchronous acquisition and blocking rendezvous; never COM object transport. |
| Image identity | An immutable per-page image; distinct from a database view token, native allocation lifetime and RAM-slot generation. |
| Native-source permit | An owned read-source lifetime that drains before overwrite; metadata latches are released during I/O. |
| Stored image | The bytes actually encoded for the file; distinct from a decoded header or logical native-page view. |
| Physical column coordinate | Stored column number/variable index/fixed offset, distinct from column ID, active position and display order. |
| Calculated-result wrapper | Native envelope and type-specific inner codec, selected from flags/ResultType; Memo resolves LV content before unwrap. |
| Physical index data | One native tree/root/owner map; several logical index names or relationships may reference it. |
| High fence | Inclusive maximum user-key-plus-row-root-locator for a child; excludes the child pointer. |
| Shortened native key | Potentially lossy whole-key representation; exact bytes, semantic equality/order and constraint behavior need separate evidence. |
| Native property map | Kind plus native name identity within a scoped property dictionary; raw records/flags remain distinct from semantic values. |
| Query definition / execution binding | Native rows/properties and declaration metadata versus separately owned reusable values and a captured execution frame. |
| Catalog validity certificate | Owner/view/context validation of derived bindings, including positive and negative namespace dependencies; not an on-disk generation field. |
| Row root / final body | Stable native logical-row locator versus the currently resolved data extent; both are view-qualified. |
| Result occurrence | One position in a result, retaining source row lineage independently of projected values or repeated base identities. |
| Issued bookmark mapping | Family-owned identity/tombstone lookup until expiry selected by R-CURSOR-1/CUR-ID and CUR-LIFE; copied public Byte arrays/BSTRs send no release notification. |
| Generated-value ticket | Accepted per-attempt generated scalar and reservation disposition, retained across physical reprepare without regeneration. |
| Scheduled constraint overlay | The logical row state visible at the check stage selected by R-EXPR-1/EXPR-STAGE and R-SQL-2’s constraint/cascade cases; planned final images do not imply deferred uniqueness. |
| ScopeBefore | Owner-scoped prior images/logical obligations for rollback; never authority to overwrite a sibling’s committed changes. |
| ResolutionAttempt | One incarnation-qualified owner of frame transitions, native participant progress, publication, force and public-outcome storage. |
| Phase dependency | Build, settled-transfer or persistence ordering between native revisions/effects; one kind does not establish another. |
| ViewAdmissionHold | Logical ownership that closes fresh current-view selection before preservation, released or converted at the selected outcome. |
| Native read certificate | Identity-qualified source/protection evidence for a coherent captured input graph; local generation alone supplies none. |
| HeldGrantSet | Logical grouping of exact native acquisitions/borrows, preserving every original release identity. |
| Shared physical rebase | Rebuild accepted effect-free deltas over the current base; initial local lockers first, later external protection uses the same result. |
| CloseAttempt | Single incarnation-qualified owner of Close admission, semantic handoff, drain and exact cleanup outcomes. |
| Operand contract | Declared/bound origin and possible runtime tags selecting a shared scalar operation; metadata outside VARIANT. |
| Evaluation occurrence | One logical demand of a node, distinct from repeated syntax/rows; completed receipts prevent only replay of that occurrence. |
| Pattern program | Counted wildcard instructions with ordered class members, diagnostic facts and text/control state selected by R-EXPR-1/PAT-01–18. |
| InvocationAttempt | Registered owner of one foreign occurrence, exact provider, arguments/results/errors, admission and cleanup. |
| Relational equality domain | Bound types/conversions/Null/text equality with separately proved congruent hash and compatible order. |
| Enumeration cut | Protected structural membership/order for a lazy action walk, independent of predicate/assignment value visibility. |
| Accepted contribution frontier | Exact input and within-row aggregate progress; spilling cannot move later demand before an earlier required failure. |
| Member recipe | Captured interface/member/invocation declaration plus typed implementation and observable state/diagnostic cases. |
| Collection image | Owned ordered membership and lookup state, separate from native catalog freshness and held-child identity. |
| Diagnostic snapshot | Owned ordered entries and original numeric/text evidence, separate from live collection and thread-slot publication. |
| Target ABI description | Published scalar widths, pointer/call convention, offsets/stride and allocation domain for the actual shared target. |
| Activation profile | Owned requested-class mappings and route/scope selection, independent of genuine interface identity. |
| HostBinding | Immutable retained host/runtime/service capabilities captured by issued factories and objects; admission and residual lifetime separate. |
| Question / attempt / comparison | Exact reproducible input, one owned execution, and one versioned interpretation of immutable captures. |
| Fault plan | Prerequisite faults and controlling schedule plus the next typed site; coverage is contextual, not just a site count. |

In this design manuscript, qualification and establishment name evidence obligations as distinct from bare prose claims: by v1.2, `5,438` sealed ACE 16 / Access 16 records across `186` folders (`evidence/`) anchor the core engine and `R-LARGE-1` (`12/12`), while three experiment domains remain explicitly unexecuted (`R-WASM-1`, `R-ODBC-1` Driver Manager, and hardware power-loss / kernel-driver `R-CRASH-1` cuts). Consequential uses point to the deciding branch or to a local section-to-branch map; II-16 records the construction consequences. PRD-07 leaves the attainable hardware power-loss crash classification and exact comparison rule to implementation, and PRD-08 does the same for the completed-write closed list and precise pass condition (calibrated by `calls.structural@2` + `verify-ace`). Ordinary expressions such as name-qualified or incarnation-qualified refer to identity, not evidence status.

## Sources

**629 active source/provenance rows** (`601` Fact, `21` Concept, `7` Code reuse; `10` retired IDs preserved); complete exact material/version/read extent/licence and citation locations: [A-01-sources.md](A-01-sources.md). Supplied concept-report filenames and reading inventory: [planning reference](00-stage0-plan.md). Selected Apache-2.0 Jackcess sort resources (`6`) and MIT `AMD win-libm` transcendentals (`1`) are recorded under `Code reuse`.

## Figures

**227 figure IDs remain reserved: 224 active IDs / 226 captions; F-64–F-66 are retired.** The PDF build renders figures. Full purposes/forms and retirements: [planning reference](00-stage0-plan.md#figure-inventory). This table counts active figures by chapter.

| Chapter | Figure IDs | Active IDs / captions |
| --- | --- | --- |
| I-01 | F-1 | 1 / 1 |
| I-02 | F-2–F-3 | 2 / 2 |
| I-03 | F-4 | 1 / 1 |
| I-04 | F-5–F-6 | 2 / 3 |
| I-05 | F-7 | 1 / 2 |
| I-06 | F-8 | 1 / 1 |
| I-07 | F-9 | 1 / 1 |
| I-08 | F-10 | 1 / 1 |
| I-09 | F-11 | 1 / 1 |
| I-11 | F-12–F-13 | 2 / 2 |
| I-13 | F-14 | 1 / 1 |
| I-14 | F-15 | 1 / 1 |
| I-15 | F-16 | 1 / 1 |
| I-16 | F-17–F-18 | 2 / 2 |
| II-03 | F-19–F-22 | 4 / 4 |
| II-04 | F-23–F-28 | 6 / 6 |
| II-05 | F-29–F-36 | 8 / 8 |
| II-06 | F-37–F-44 | 8 / 8 |
| II-07 | F-45–F-53 | 9 / 9 |
| II-08 | F-54–F-63; F-64–F-66 retired | 10 / 10 |
| II-09 | F-67–F-79 | 13 / 13 |
| II-10 | F-80–F-96 | 17 / 17 |
| II-11 | F-97–F-116 | 20 / 20 |
| II-12 | F-117–F-136 | 20 / 20 |
| II-13 | F-137–F-157 | 21 / 21 |
| II-14 | F-158–F-182 | 25 / 25 |
| II-15 | F-183–F-206 | 24 / 24 |
| II-16 | F-207–F-227 | 21 / 21 |

## Open issues / next actions

Most v1.1 native ACE 16 probe items (`R-ORACLE-1`, `R-STRING-1`, `R-FMT-1/2`, `R-PRESERVE-1`, `R-SORT-3`, `R-CAT-1`, `R-CURSOR-1`, `R-TXN-1`, `R-LOCK-1..4`, `R-EXPR-1`, `R-UDF-1`, `R-SQL-1..3`, `R-DAO-1`, `R-ADO-1`, `R-ERR-1`, `R-ACT-1`, `R-ENC-1`, `R-LINK-1`, `R-COMPLEX-1`, `R-REBUILD-1`, `R-OLEDB-1`, and `R-LARGE-1`) are now empirically observed and sealed in `evidence/` (`5,438` records across `186` folders), closing `O-FOUNDATION` (`RQ-TYPE-01`) and `O-ADO-ASYNC`. The remaining active open issues for v1.2 are:

| ID | Next action | Owners |
| --- | --- | --- |
| O-FOUNDATION-OFFWIN | Complete the shared cross-platform `oleaut32`-compatible subset with CalcVBA so non-Windows targets (Linux and `wasm32`) replace the remaining `CalcDb.Values/Temporary/StandIns*` gaps (`CCur`/`CDbl`/`CDate`/`Format` under non-invariant LCIDs). | 02,10,13,14 |
| O-WASM | Execute live browser `R-WASM-1` (`NetWasm` C# and native Rust `wasm32`): OPFS/SAB/Web Locks dynamic acquisition, `Wasm32Ilp32` 16-byte `VARIANT` FFI boundary, `WASM-MAILBOX`/`WASM-BROKER-LOSS`, and `NetWasm` full-R/W `wasm-opt -Oz` build scaling. | 03,13,14 |
| O-ODBC | Execute live `odbc32.dll` Driver Manager captures (`R-ODBC-1`) and verify `CalcDb.Com.Odbc` against real Driver Manager consumers. | 14,15 |
| O-CRASH-POWER | Extend `R-CRASH-1` beyond executed process-kill / write-flush reconstruction to hardware power-loss / kernel-driver cut verification (`PRD-07`). | 08,15 |
| O-UNDO | `D-UNDO-2`/`R-CRASH-2` remain retired; reconsider only if real write programs show a useful recovery window. | 03,08 |
| O-LARGE-IMPL *(A-04)* | Implement `W-13/large-file-{core,compact,com-and-lock,perf-and-stress}` against the `12/12` sealed `R-LARGE-1` records and `T-LARGE-01`–`18`. | A-04,16 |
| O-RUST-PEER | Port the v1.2 specification to the peer Rust target alongside the C#/.NET 11 implementation, sharing the CalcVBA Automation/math substrate cleanly on native and `wasm32`. | 01,02,14,16 |

## Short changelog

- **v1.2 · 2026-12-27:** Empirically grounded language-neutral revision (`PRD-v1.2-01`–`08`, `CR-v1.2-01`–`38`, `5,438` sealed ACE 16 captures across `186` folders). Lists C#/.NET 11 and Rust as peer targets; promotes `W-11`/`W-12`, Linux x64, and `W-L1`–`W-L6` into v1.2 scope while keeping WASM (`NetWasm` C# + native Rust `wasm32`) an active v1.2 target; adopts permanent peer adapters (DAO/ADO/OLE DB/ODBC), dual-pair TypeLibs + HKCU switcher, `oleaut32`/CalcVBA Automation boundary, and MIT `AMD win-libm`; closes `RQ-TYPE-01`, `ADO-ASYNC`, and `II-09 §2` open-lease workaround; promotes all `book-proposals.md` and major `qualified.md` empirical discoveries; adds formally demarcated Extension Addendum [A-04](A-04-large-file-mode.md) (`RQ-LARGE-01`–`06`, `R-LARGE-1` 12/12 sealed, `W-13`) while keeping the 32 Part I/II chapters 100% pure ACE. Verified by `tools/verify-book.ps1` + `book-manifest.v1.2.json` and independent review.
- v1.1 · 2026-11-16: Post-review scope and mechanisms; browser failure/generation protocol, evidence directions and construction index; classified sources, explicit evidence terminology and current companion instructions. The final audit reconciles all 83 requirements, nine criteria, 23 review-named gaps and 58 PRW dispositions; counts and retirement records agree. RC-01–14 are retained and RC-15–39 appended. Native/runtime experiments are unexecuted.
- v1.0 · 2026-11-14: First tracked manuscript, 83-row/nine-criterion author audit and RC-01–14; independent A-04 review now supplies the accepted revision work.
