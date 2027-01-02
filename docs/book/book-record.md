# The Book of CalcDb — working record

Book **v1.4** · 2027-01-02 · [Release record](00-book-release.md).

## Current state

- **v1.4 empirically grounded design manuscript:** language-neutral systems-language specification targeting **C#/.NET 11** and **Rust** as peer implementation targets (`O-RUST-PEER`). Core Part I/II chapters (32 chapters) remain a 100% pure ACE-compatible specification, with brief seam pointers to the formally demarcated Extension Addendum [A-04](A-04-large-file-mode.md) (64 GiB `.accdb` Large-File Mode, standardized on `CalcDbLargeFile` in v1.3 and extended with `RC-70` leaf-split verification up to `0x00FF_FFFF` in v1.4) and demarcated **`W-14`** unified cost-based query planner slices in [I-11](I-11-sql.md)/[II-11](II-11-sql.md) and [I-16](I-16-development.md)/[II-16](II-16-development.md).
- Scope: [00-scope.md](00-scope.md), §§S1–S7; v1.1 `PRD-01–09` / `PRW-01–58` (PRW-37 dropped), v1.2 `PRD-v1.2-01–08` / `CR-v1.2-01–38`, v1.2.1 errata (`RC-57`–`64`), v1.3 updates (`RC-65`–`66`), and v1.4 updates (`RC-67`–`71`) govern. `W-11`/`W-12` (full multi-user `.laccdb`/`.ldb` + Linux `F_OFD_*`), Linux x64, and `W-L1`–`W-L6` are in core scope; CalcDb delivers a full ACE-compatible OLE DB provider (`W-L5`) and ODBC 3.8 driver (`W-L6`) without building ODBC Driver Manager infrastructure; WASM (`wasm32`, `R-WASM-1`) remains an active target (NetWasm for C#/.NET; native `wasm32` for Rust).
- Sealed empirical baseline: **`5,706` sealed JSON captures across `214` folders** (`evidence/`, `202` comparable folders in `compare-set-wide.json`), adding `r-q117`–`r-q130` (DAO/ADO `RecordCount` & positions, `Find*`/`Seek` recovery, `QueryDef.Fields`, ADO `Field.Properties`/binary `GetRows`, standalone `UNIQUE`, `r-q123` `RC-66` drift witness, `r-q124` exact x64 `GetRows` ceiling/`SafeArrayRedim` cliff, `r-q125`–`r-q129` `M1`–`M5` SQL/agg/UNION/DAO/ADO/DDL/expression matrices, and `r-q130` `gqv4` prefix-leaf splits + `AdoBulk.GetString`) atop the `21` Large-File Mode records (`evidence/r-large-1/` + `r-large-1-supplement/`), real `odbc32.dll` + `ACEODBC.DLL` (`r-odbc-1-dm/`), native `ACEOLEDB.DLL` + `System.Data.OleDb` (`r-oledb-1-native/`), pumped STA `ADO-ASYNC` (`r-ado-async-pumped/`), live Access 16 `R-UDF-1` & reopen preservation (`r-access-udf-context/`, `r-access-reopen-preservation/`), `.NET 4.8`/`.NET 11`/SxS clients (`r-act-real-clients/`), `II-09 §20` mixed-engine locking (`r-lock-mixed-engine/`), ETW `dbForceOSFlush` write-order traces (`r-crash-order-payload/`), 7-LCID `oleaut32.dll` corpus (`r-oleaut-locale-corpus/`), and ADO/ADOX/3-page compact (`r-ado-stream-record-adox/`).
- **Implementation vs qualification distinction:** In C#/.NET 11, all `81/81` core slices have working realizations (`29` complete + `52` partial register rows at the `book-v1.2` audit baseline, advancing through Waves 206–210 Phase A/D1/W-13 closures, unified `ICompanionLockFile` + live two-process Linux `F_OFD_SETLK` across `7,448/7,448` `.NET 11` portable tests, live `ACE 16 ↔ CalcDb` shared-open coexistence, `StaEventDispatcher`, `W-L5`/`W-L6` alignment, and `W-13/large-file-core`), kept distinct from full client parity and unexecuted runtime lanes.
- Explicitly still unexecuted experiments: live browser `R-WASM-1` (OPFS/SAB/Web Locks) and hardware power-loss / kernel-driver `R-CRASH-1` cuts (plus multi-machine SMB `WRITE-NET`). `R-ODBC-1`, `R-OLEDB-1`, pumped STA `ADO-ASYNC`, and ETW `dbForceOSFlush` write-order captures are now **Observed & sealed**.
- Platforms and client lanes: Windows x64 (`.NET Framework 4.8`-family, modern `.NET 10 LTS / 11`, Excel/Access VBA, x64 `.xll`), Linux x64 (`pread`/`pwrite` + `F_OFD_SETLK` via unified `ICompanionLockFile` / `NativeCompanionSession`), and `wasm32` (NetWasm for C#, native `wasm32` for Rust).
- Shared value: platform Automation `VARIANT` and real `BSTR` (**24-byte `VARIANT` on Windows x64 and Linux LP64**; target-ABI `16-byte` `Wasm32Variant` / `24-byte` `Wasm32SafeArray` on `wasm32` ILP32), also used by CalcVBA; Windows C# uses `oleaut32.dll` directly, backed off Windows by the CalcVBA shared `oleaut32`-compatible subset brief (`docs/work/calcvba-oleaut32-brief.md`, anchored by the 7-LCID corpus `evidence/r-oleaut-locale-corpus/`). Transcendentals match ACE 16 SSE2 bit patterns via MIT-licensed `AMD win-libm`.
- COM registration & adapters: DAO, ADO, OLE DB and ODBC are **permanent peer adapters** over common core/metadata services (`CalcDb.Com.Core`), with zero ODBC Driver Manager infrastructure built inside CalcDb. Windows activation uses **dual-pair TypeLibs** (`CalcDb.Dao.tlb`/`CalcDb.Adodb.tlb` Own default + `.compat.tlb` for SxS/host-intercept/HKCU switcher); host-level `PreferAce`/`PreferCalcDb` routing policy lives in DNA Calc outside CalcDb.
- Closed v1.1/v1.2 gaps & empirical refinements: `RQ-TYPE-01` (`DATETIME2` 42-byte layout with `OleEpochDays = 693593`, scale-0 `%019:%019:0\0` 19 whole-second digits, `VT_BSTR` `"MM/DD/YYYY HH:MM:SS.fffffff"` projection accepting ISO strings, successful ADO `VT_DATE` `DBTIMESTAMP` writes per `r-q87-ready-gate`, `CStr` `0x800A0BFF`, year bounds), `ADO-ASYNC` under `D-CALL-1` (synchronous calls block; explicit `adAsyncConnect`/`adAsyncExecute`/`adAsyncFetch` return distinct pending states `2`/`4`/`5`/`9`, fire `WillExecute` synchronously on entry, transition to `adStateOpen` (`1`) on completion, support `Cancel()` & external lock-wait polling, and deliver `ConnectComplete`/`ExecuteComplete`/`FetchProgress`/`FetchComplete` via Win32 STA message pumping per `evidence/r-ado-async-pumped/` and `StaEventDispatcher`), and `II-09 §2` default DAO open lease (superseded by full `.laccdb`/`.ldb` shared admission with sealed `II-09 §20` exact byte-range formulas).
- Verification: [A-03](A-03-reconciliation-audit.md) reconciles all `83` core ACE requirement rows + `6` demarcated `RQ-LARGE-01`–`06` extension rows, the nine criteria, `RC-01`–`66` (preserved) + `RC-67`–`71` (appended), the governed `AcceptedDifference` ledger (`RC66-AD-01..07`), and mechanical verification via `tools/verify-book.ps1` + `book-manifest.v1.4.json` (preserving `book-manifest.v1.3.json`, `book-manifest.v1.2.1.json`, `book-manifest.v1.2.json`, and `book-manifest.v1.1.json` intact). The supplied `A-04-review.claude-fable-5.2.v1.0.md` remains a historical review of v1.0.
- Version policy: generic patch/minor/major manuscript rules; stable IDs and short release entries ([policy](00-book-release.md)).

## Contents and estimates

Original page guidance is descriptive. The retained v1.0 estimates use 600 prose words/page plus table/code/diagram allowance; they are not PDF page counts or length targets. Current scope: 00-scope/I-16; source identity and reading order: the v1.4 release manifest (`book-manifest.v1.4.json`).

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

All **83** stable core ACE requirement IDs are retained (owner applies to I and II); the **6** opt-in Large-File Mode extension requirements (`RQ-LARGE-01`–`06`) are owned by Extension Addendum [A-04](A-04-large-file-mode.md). Full behavior/phase/support map: [I-16](I-16-development.md). Exact owning sections and recorded audit results: [A-03](A-03-reconciliation-audit.md). By v1.4, `RQ-TYPE-01` (`DATETIME2`), `ADO-ASYNC` (including pumped-STA sinks), `R-ODBC-1`, `R-OLEDB-1`, and `r-q123`–`r-q130` are empirically closed; `5,706` captures across `214` folders (`202` comparable) are sealed while live browser `R-WASM-1`, hardware power-loss / kernel-driver `R-CRASH-1`, and multi-machine SMB `WRITE-NET` remain unexecuted.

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
| D-SORT-1 | Decided | Tiered sort coverage (`GeneralFullTable`, `GeneralLegacyFullTableRecorded`, `RecordedSampledNonAscii`, `AsciiOnlyRecorded`, `InvalidSentinelAsciiOnly`; `0x9999` catalog-only `3228` sentinel) + Memo 255-unit prefix indexing; exact Jackcess/derived tables; full-byte long-key CRC; unmodelled orders/chars refuse `NotModelled.SortOrder`. | 05,10,11 |
| D-INDEX-1 | Observed / Decided | High fences, stable root, byte-balanced split, empty-only removal, two-tier leaf prefix policy + general `2..K`-leaf fallback + exact `r-q130` uncovered-start 2-leaf capacity-cap split (`gqv4`, `RC-70`), and `3022` split-rollback 2-page holes (`r-q113`). | 03,04,05,07,08,16 |
| D-CATALOG-1 | Observed / Decided | Typed native catalog, preserved property/query records, `MSysObjects.LvProp` spill rules (`r-q113`), and synthesized initial images (`R-CAT-1/CAT-NEW`). | 06,11,12 |
| D-CURSOR-1 | Observed / Decided | Root/body/occurrence identity; plain-table snapshot incremental whole-row population (`r-q12`) with zero-copy `ReadView`-per-`PublishedSerial` epochs & zero-decode `RowId` standing (`RC-68`), `Move*` clears `NoMatch` (`c1/pos-find`), composite index seek pushdown (`r-q105`), and exact x64 `GetRows` `3035` ceiling/`SafeArrayRedim` cliff (`r-q124`, `RC-71`). | 07,12 |
| D-TXN-1 | Observed / Decided | Concurrent local lockers, finite native conflicts and fresh-base resolution; private rollback preserves siblings; `750 ms` shared ACCDB burst (`r-q113`). | 08,12 |
| D-WRITE-1 | Observed (process-kill); power-loss open | One final image/page per publication unit; `calls.structural@2` 4-view verification + `verify-ace`; process-kill & write/flush reconstruction executed, hardware power-loss open. | 03,04,08,09,16 |
| D-UNDO-1 | Decided | ACE-first baseline and exact conditional recovery predicate retained as U-OWNER-RECOVERY; no planned optional implementation. | 03,08,09,15,16 |
| D-UNDO-2 | Retired | Unplanned idea only; protocol/card/slice removed; reconsider after real programs show a useful window. | 03,08,15,16 |
| D-LOCK-1 | Observed / Decided | All four process-sharing steps in core scope via unified `ICompanionLockFile` / `NativeCompanionSession` across Windows `.laccdb`/`.ldb` (sealed `II-09 §20` exact byte-range formulas & live `ACE 16 ↔ CalcDb` coexistence, `r-lock-mixed-engine/`) and Linux `F_OFD_SETLK` (`PosixLockFile`, live two-process verified); Step 1/2 retained as read-only-directory fallback. | 03,08,09,14 |
| D-SNAPSHOT-1 | Observed / Decided | ACE in-process semantics + live external `.laccdb`/`.ldb` shared read/write (`W-11`/`W-12`); separate lockers, native conflicts/retries, `Idle(8)` refresh ladder and fresh-base rebase. | 03,07,08,09 |
| D-CALL-1 | Decided | Synchronous public calls block with no async runtime required; explicit ADO `adAsyncConnect`/`adAsyncExecute`/`adAsyncFetch` opt-in returns distinct pending states (`2`/`4`/`5`/`9`), fires `WillExecute` synchronously on entry, transitions to `adStateOpen` (`1`) on completion, supports `Cancel()` & external lock-wait polling, and delivers `ConnectComplete`/`ExecuteComplete`/`FetchProgress`/`FetchComplete` via Win32 STA message pumping (`evidence/r-ado-async-pumped/`, `StaEventDispatcher`). | 09,10,12,13 |
| D-EXPR-1 | Observed / Decided | Immutable compiled bytecode `ExpressionProgram` + disposable per-execution `ExpressionEvaluator` (`RC-67`), resumable demand/coercion, `ValidationRule` `Null` admits (`EXPR-MUTATION`), `IIf` short-circuiting (`r-access-host`), `Min`/`Max` empty text `-> VT_NULL` (`r-ado-1b`, `r-q126`), and `r-q129` info/coercion/5-context contracts (`RC-71`). | 10,11 |
| D-UDF-1 | Observed / Decided | Supplied provider reference, Access 16 `R-UDF-1` callbacks across `GROUP BY`/`HAVING`/`ORDER BY`, re-entrant `CurrentDb.OpenRecordset`, `3388` refusal in `DefaultValue`/`ValidationRule`. | 10,13 |
| D-SQL-1 | Observed / Decided | Scalar-demand graph, composite index seek pushdown (`r-q105`), full-row `DISTINCTROW`, exact state/frontier spill, separate crosstab schema, `CHECK` constraints (`r-q100`); v1.3 `W-14` unifies live execution behind `LogicalPlan` + four-part `SemanticContract`, fixpoint optimizer, zero-mutation `CatalogStatisticsProvider`, `SqlCostModel`, `DPccp` join enumerator, spillable `GraceHashJoinOp`, and live `K-PLAN`. | 10,11 |
| D-ACTION-1 | Observed / Decided | Protected action membership, predicate-free `DELETE FROM T` table-page release (`r-q17`/`r-q19`/`r-q20`), `SQL-CONTINUE`, default-Admin `OWNERACCESS`. | 07,08,11 |
| D-PAR-1 | Decided | Workers must preserve accepted serial rows, Double folds, effects and errors. | 09,10,11 |
| D-OBJECT-1 | Decided | Permanent peer adapters (DAO, ADO, OLE DB, ODBC) over shared core/metadata services (ADO not routed through OLE DB); DAO priority; ACE ADO + MSPersist; default-Admin/refusal scope. | 07,12,13,14 |
| D-ACT-1 | Decided | Windows `Apartment` registration (ADO deliberately `Apartment` vs ACE FTM as named difference); dual-pair TypeLibs (`CalcDb.Dao.tlb`/`CalcDb.Adodb.tlb` Own + `.compat.tlb`), saved disk TLBs, HKCU switcher, host ADODB routing outside CalcDb. | 13 |
| D-HOST-1 | Observed / Decided | Retained bootstrap/provider capabilities; host policy (`PreferAce`/ACE-absent/`PreferCalcDb`) outside CalcDb; `ISupportErrorInfo` on all DAO/ADO objects. | 13 |
| D-WASM-1 | Provisional (NetWasm / Rust wasm32 active target) | Active v1.2 target via NetWasm (C#) and native `wasm32` (Rust); portable 8-layer core compiles/runs on NetWasm (`netwasm-status-2026-12-24.md`); live browser `R-WASM-1` (OPFS/SAB/Web Locks, `Wasm32Ilp32` ABI, `oleaut32` shared subset) remains unexecuted. | 03,13,14 |
| D-EVIDENCE-1 | Observed / Decided | Exact evidence classes, `calls.structural@2` 4-view verification + `verify-ace`, long-lived named-pipe oracle broker (`oracle-service.md`), executed-prefix accounting, and blocked-removal 1-minimality (`F-201`). | 04,09,11,15 |
| D-ORACLE-1 | Observed / Decided | One capture service; multi-module Office C2R ACE 16 identities captured per run (`16.0.20527.20196` → `16.0.20729.20116`, `ACEERR`, `ACEINTL`, Access 16 `16.0.20729.20116`). | 15,16 |
| D-PERF-1 | Decided | Actual DAO loops > bulk SQL > WASM; semantic twins, composite index seek pushdown, demand-allocated `PageCache`, paired costs and negative results. | 02,03,07,11,15 |
| D-LATER-1 | Observed / Decided (v1.2.1 scope) | `W-L1`–`W-L6` in core scope (encryption, links, complex/calculated/history, compact/repair, ACE-compatible OLE DB `W-L5` & ODBC 3.8 driver `W-L6` with no Driver Manager infrastructure); `R-OLEDB-1` (`r-oledb-1-native/`) & `R-ODBC-1` (`r-odbc-1-dm/`) now sealed. | 03–14,16 |
| D-LARGE-1..6 *(A-04)* | Oracle-Qualified (`R-LARGE-1` + supplements: `21` sealed records) | Opt-in 64 GiB `.accdb` Large-File Mode extension: 3-state lifecycle + `UnsealedOversizedRecovery` (`524,287`-page wall / `DAO 3049` / `ADO 0x80040E39`), `63`-byte inline `MSysDb.LvProp` `"CalcDbLargeFile"` (`0xFF`, standardized in v1.3 alongside `;CalcDbLargeFile=1\|0`, lookup-by-name-only ADO `"CalcDbLargeFile"`, and `calcdb-oracle large-file`), mandatory Page 0 `0x80` seal (`DAO 3956`/`3343`, `0` B written), 6-state two-phase exclusive OS seal (`FILE_SHARE_NONE`), UsageMap relocation (`owner = 0`), split-band 64-bit locks, bounded `<= 128 MiB` streaming `CompactFile`. | A-04 |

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
| K-PLAN | Inspect installed graph, `SemanticContract`/`RewriteDecision` records and actual continuations wired directly to live execution (`W-14`, .NET/CLI surface only, zero proprietary SQL syntax); spill preserves global accepted frontier; action membership/value views separate. | 11 |
| K-BROWSER | Exact request/session/handle response echoes; supervisor-owned sticky failure; initial EndSession and guarded ReturnError; residual effects/leases remain owned, and timeout proves no settlement. | 03,14 |

## Research and integration tasks

**35 card IDs are reserved in v1.4:** `33` active core ACE cards, `1` retired core card (`R-CRASH-2`), plus `1` Extension Addendum card (`R-LARGE-1`, `15` + `6` supplementary = `21` sealed records in `evidence/r-large-1/` and `evidence/r-large-1-supplement/`). Of the `34` active cards, `32` have sealed ACE 16 / Access 16 / `ACEODBC` / `ACEOLEDB` captures (`5,706` records across `214` folders, `202` comparable); only live browser `R-WASM-1` and hardware power-loss / kernel-driver `R-CRASH-1` cuts (plus multi-machine SMB `WRITE-NET`) remain explicitly unexecuted. Current conditions and branches: [A-02](A-02-experiments.md); `T-COMPACT-1` remains within `R-ORACLE-1`.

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
| R-ADO-1 | Effective provider/refusal, MS-ADTG two-way persistence, UTF-8 Stream/Record/ADOX (`r-ado-stream-record-adox/`), and explicit `adAsync*` state/cancel/lock-wait + pumped-STA sink delivery (`r-ado-async-pumped/`) | 12 / L |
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
| R-OLEDB-1 | Native `ACEOLEDB.DLL` + `System.Data.OleDb` properties, 20 schema GUIDs, accessors, streams, nested/retaining txns (`r-oledb-1-native/`) | 14 / L |
| R-ODBC-1 | Real `odbc32.dll` + `ACEODBC.DLL` + `System.Data.Odbc` states, x64 ABI quirk, 7 catalog funcs (`PrimaryKeys`/`ForeignKeys` `IM001`), block-rowset `SQLGetData` (`r-odbc-1-dm/`) | 14 / L |
| R-LARGE-1 *(A-04)* | `12/12` Large-File Mode probes + live-peer seal + `6` supplementary controls (Complete & Sealed, `evidence/r-large-1/` & `r-large-1-supplement/`) | A-04 / M |

Active affected test counts / retained IDs: T-PAGER **18/18**, T-LOCK **67/67**, T-TXN **44/54**, T-SQL **85/86**, T-OBJ **77/78**, T-EVID **44/45**, T-PLAT **64/65** (core ACE); plus **T-LARGE-01..18** (`18/18`, Extension Addendum [A-04](A-04-large-file-mode.md)); retired T-TXN-43–52, T-SQL-77, T-OBJ-26, T-EVID-30 and T-PLAT-21 remain reserved. New T-SQL-85/86 and T-OBJ-77/78 retain the current default-Admin/refusal, password and action witnesses; active coverage excludes the retired families.

## Development tasks

All `19` core ACE package identities (`81` active slices + retired `W-05/optional-undo`) remain intact and have working realizations in C#/.NET 11 (`29` complete + `52` partial register rows at the `book-v1.2` baseline, with Waves 206–210 closing critical physical/locking/driver/W-13 gaps); Extension Addendum package **`W-13`** holds `5` slices in [A-04](A-04-large-file-mode.md) (`W-13/large-file-oracle` Complete & Sealed; `W-13/large-file-core` core format/allocator/map/index/SQL slice landed in Wave 210). Every construction row names acceptance families and deciding branches. Document coverage, slice realization, and full client qualification remain separate claims.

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
| W-L5 | Full ACE-compatible OLE DB peer adapter (`ACEOLEDB.DLL` parity) and real consumers (in core scope; `R-OLEDB-1` sealed) | XL |
| W-L6 | Full ACE-compatible ODBC 3.8 driver peer adapter (`ACEODBC.DLL` parity; no Driver Manager built inside CalcDb; `R-ODBC-1` sealed) | L |
| W-13 *(A-04)* | Opt-in 64 GiB `.accdb` Large-File Mode extension (`5` slices; `W-13/large-file-oracle` Complete & Sealed, `large-file-core` landed; v1.3 standardized on `"CalcDbLargeFile"`) | XL |
| W-14 *(v1.3)* | Unified modern cost-based query planner (`4` strangler-fig slices in `II-16 §24`: `logical-ir-and-stats`, `access-paths-and-index-extrema`, `dpccp-join-and-spillable-hash`, `plan-cache-kplan-and-cleanup`) | XL |

## Reconciled inventories

These are document definitions reconciled by `tools/verify-book.ps1`, not executed test counts. The full counting method, per-family table and retirement list are in [A-03](A-03-reconciliation-audit.md).

| Inventory | v1.4 count (core ACE + A-04 extension + W-14 planner unification) |
| --- | --- |
| Requirements (`RQ-*`) | `83` core ACE active + `6` Extension Addendum (`RQ-LARGE-01`–`06`) = `89` active. |
| Decisions (`D-*`) | `29` core active + `1` retired (`D-UNDO-2`) + `6` Extension Addendum (`D-LARGE-1`–`6`) = `35` active, `1` retired. |
| Numbered test families | `677` core retained (`663` active, `14` retired; `T-COMPACT-1` counted separately) + `18` Extension Addendum (`T-LARGE-01`–`18`) = `695` retained (`681` active, `14` retired). |
| Research/integration cards | `34` core retained (`33` active, `R-CRASH-2` retired) + `1` Extension Addendum (`R-LARGE-1`, Complete & Sealed) = `35` retained (`34` active, `1` retired). |
| Work packages and construction slices | `19` core packages (`81` active core slices + retired `W-05/optional-undo` = `82` core names) + `1` Extension Addendum package `W-13` (`5` slices in `A-04`) + `1` v1.3 planner unification package `W-14` (`4` slices in `II-16 §24`) = `21` packages, `90` active slices (`91` retained names). |
| Construction edges (core `II-16`) | `147` start + `35` completion additions = `182` unconditional edges; `41` named conditional edges; `223` typed edges, `221` distinct prerequisite/consumer pairs. Five conditional selectors remain unexpanded. |
| Selected observation graph | `24` nodes, `30` edges. |
| Sources (`A-01`) | `631` active rows: `602` Fact, `22` Concept, `7` Code reuse; `10` retired IDs remain reserved, making `641` retained source identities. |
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
| Observed | Supported by an identified, sealed execution/capture in `evidence/` (`5,706` records across `214` folders, `202` comparable in v1.4). Experiments still unexecuted (live browser `R-WASM-1`, hardware power-loss / kernel-driver `R-CRASH-1`, and multi-machine SMB `WRITE-NET`) remain explicitly labelled unexecuted. |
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

In this design manuscript, qualification and establishment name evidence obligations as distinct from bare prose claims: by v1.4, `5,706` sealed ACE 16 / Access 16 / `ACEODBC` / `ACEOLEDB` / `oleaut32` / ETW records across `214` folders (`evidence/`, `202` comparable folders in `probes/compare-set-wide.json`) anchor the core engine, drivers, and `R-LARGE-1` (`21` sealed records), while live browser `R-WASM-1`, hardware power-loss / kernel-driver `R-CRASH-1` cuts, and multi-machine SMB `WRITE-NET` remain explicitly unexecuted. Consequential uses point to the deciding branch or to a local section-to-branch map; II-16 records the construction consequences. PRD-07 leaves the attainable hardware power-loss crash classification and exact comparison rule to implementation, and PRD-08 does the same for the completed-write closed list and precise pass condition (calibrated by `calls.structural@2` + `verify-ace`). Ordinary expressions such as name-qualified or incarnation-qualified refer to identity, not evidence status.

## Sources

**631 active source/provenance rows** (`602` Fact, `22` Concept, `7` Code reuse; `10` retired IDs preserved); complete exact material/version/read extent/licence and citation locations: [A-01-sources.md](A-01-sources.md). Supplied concept-report filenames and reading inventory: [planning reference](00-stage0-plan.md). Selected Apache-2.0 Jackcess sort resources (`6`) and MIT `AMD win-libm` transcendentals (`1`) are recorded under `Code reuse`.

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

Core ACE 16, Access 16, `ACEODBC.DLL` (`R-ODBC-1`), `ACEOLEDB.DLL` (`R-OLEDB-1`), pumped STA `ADO-ASYNC`, `.NET 4.8`/`.NET 11`/SxS clients (`R-ACT-1`), `II-09 §20` mixed-engine locking, ETW `dbForceOSFlush` write-order traces (`r-crash-order-payload/`), 7-LCID `oleaut32` (`r-oleaut-locale-corpus/`), `r-q117`–`r-q130` empirical contracts, and `R-LARGE-1` + supplements (`21` records) are empirically observed and sealed in `evidence/` (`5,706` records across `214` folders, `202` comparable), retiring `O-ODBC` as an unexecuted capture domain. The remaining active open issues for v1.4 are:

| ID | Next action | Owners |
| --- | --- | --- |
| O-PLANNER-W14 | Deliver the four `W-14` unified cost-based query planner slices (`logical-ir-and-stats`, `access-paths-and-index-extrema`, `dpccp-join-and-spillable-hash`, `plan-cache-kplan-and-cleanup`) with four-part `SemanticContract`, live `InstalledPlanDiagnostic` (`K-PLAN`) across DAO/ADO/OLE DB/ODBC, and strangler-fig retirement of duplicated fast paths. | 11,16 |
| O-FOUNDATION-OFFWIN | Complete the shared cross-platform `oleaut32`-compatible subset with CalcVBA against the sealed 7-LCID corpus (`evidence/r-oleaut-locale-corpus/`) and 3-target ABI profiles (`Win64`/`Linux LP64`/`Wasm32 ILP32`) so Linux and `wasm32` replace remaining `CalcDb.Values/Temporary/StandIns*` gaps (`VT_RECORD`, flags, `ByRef`, non-invariant LCIDs). | 02,10,13,14 |
| O-WASM | Execute live browser `R-WASM-1` (`NetWasm` C# and native Rust `wasm32`): OPFS/SAB/Web Locks dynamic acquisition, `Wasm32Ilp32` 16-byte `VARIANT` / 24-byte `SAFEARRAY` FFI boundary, `WASM-MAILBOX`/`WASM-BROKER-LOSS`, and `NetWasm` full-R/W `wasm-opt -Oz` build scaling. | 03,13,14 |
| O-CRASH-POWER | Extend `R-CRASH-1` beyond sealed process-kill, rollback-kill, and ETW `dbForceOSFlush` write-order captures (`evidence/r-crash-order-payload/`) to hardware power-loss / kernel-driver cut verification (`PRD-07`) and multi-machine SMB `WRITE-NET` validation (`R-LOCK-4`). | 08,09,15 |
| O-UNDO | `D-UNDO-2`/`R-CRASH-2` remain retired; reconsider only if real write programs show a useful recovery window. | 03,08 |
| O-LARGE-IMPL *(A-04)* | Complete remaining `W-13` slices (`large-file-com-and-lock`, `large-file-compact`, `large-file-perf-and-stress`, building on landed `large-file-core` and `21` sealed `R-LARGE-1` records) against `T-LARGE-01`–`18`. | A-04,16 |
| O-RUST-PEER | Port the v1.4 specification to the peer Rust target alongside the C#/.NET 11 implementation, sharing the CalcVBA Automation/math substrate cleanly on native and `wasm32`. | 01,02,14,16 |

## Short changelog

- **v1.4 · 2027-01-02:** Substantive refinement over v1.3 (preserving `book-manifest.v1.3.json`, `book-manifest.v1.2.1.json`, `book-manifest.v1.2.json`, and `book-manifest.v1.1.json` intact), appending `RC-67`–`71`: specifies immutable compiled `ExpressionProgram` bytecode VM + per-execution disposable `ExpressionEvaluator` (`RC-67`); zero-copy `ReadView`-per-`PublishedSerial` lazy snapshot epochs (with lossless fallback & zero-decode `RowId` standing) and two-timestamp lock-free `ExternalPollThrottle` (with initial raw Page 0 capture, `RC-68`); on-demand `64 MiB` `LazySqlTempStore`, `PreparedPlanCache` admission/invalidation invariants, and owner-governed `AcceptedDifference` ledger `RC66-AD-01..07` + `r-q122` `DISTINCT` `Null`-collapsing (`RC-69`); two-tier index leaf prefix policy, general `2..K`-leaf split fallback, and live ACE 16's exact `r-q130` uncovered-start 2-leaf capacity-cap rule (`gqv4`, verified up to `64 GiB` page `0x00FF_FFFF` in `A-04`, `RC-70`); and sealed ACE 16 empirical contracts `r-q124`–`r-q130` (`5,706` captures across `214` folders / `202` comparable wide folders, `RC-71`). Verified by `tools/verify-book.ps1` + `book-manifest.v1.4.json`.
- v1.3 · 2026-12-29: Substantive refinement over v1.2.1 (preserving `book-manifest.v1.2.1.json`, `book-manifest.v1.2.json`, and `book-manifest.v1.1.json` intact), appending `RC-65`–`66`: standardizes Extension Addendum [A-04](A-04-large-file-mode.md) and core seams on unified 15-char **`CalcDbLargeFile`** (`63`-byte inline `MSysDb.LvProp`, `;CalcDbLargeFile=1|0`, lookup-by-name-only ADO `"CalcDbLargeFile"`, `calcdb-oracle large-file` CLI; drops unimplemented non-ACE DAO `Option` bits proved rejected by ACE 16 with `DAO 3001`), and specifies **`W-14`** unified modern cost-based query planner (`LogicalPlan` IR, four-part `SemanticContract` separating SQL-observable order from planner freedom, fixpoint optimizer + `RewriteDecision`, zero-mutation `CatalogStatisticsProvider`, `SqlCostModel`, `DPccp` join enumerator, spillable `GraceHashJoinOp`, Prepared Plan Cache, and live `K-PLAN` diagnostics with zero proprietary SQL syntax across 4 demarcated slices in `II-16 §24`). Verified by `tools/verify-book.ps1` + `book-manifest.v1.3.json`.
- v1.2.1 · 2026-12-28: Errata & empirical-sweep refinement over `book-v1.2` (`569c1605`, preserving `book-manifest.v1.2.json` intact), incorporating `85` newly sealed Windows captures (`5,523` records across `200` folders; `4,513/4,513` wide-eligible `Complete`) and post-v1.2 audit corrections (`RC-57`–`64`). Clarifies ACE-only OLE DB/ODBC driver scope with no Driver Manager built inside CalcDb; closes `A-04` Large-File Mode errata (`UnsealedOversizedRecovery`, 6-state two-phase seal state machine, acyclic `W-13` ordering, `T-LARGE-09` fixture size, `<= 128 MiB` compaction budget, removal of silent 4,096-lock escalation, down-conversion predicates, `r-large-1-supplement/`); fixes `DATETIME2` (`OleEpochDays = 693593`, scale-0 19-digit whole seconds, ADO `VT_DATE` `DBTIMESTAMP` writes); introduces explicit collation coverage tiers and `LANGID=0x9999` catalog-only sentinel (`3228`); folds sealed `R-ODBC-1`, `R-OLEDB-1`, pumped-STA `ADO-ASYNC`, Access 16 `R-UDF-1`/reopen preservation, `.NET 4.8`/`.NET 11`/SxS, `II-09 §20` lock formulas, ETW `dbForceOSFlush` traces, 7-LCID `oleaut32` corpus, and dual `CompositeIndexSeek` complexity profiles. Verified by `tools/verify-book.ps1` + `book-manifest.v1.2.1.json`.
- v1.2 · 2026-12-27: Empirically grounded language-neutral revision (`PRD-v1.2-01`–`08`, `CR-v1.2-01`–`38`, `5,438` sealed ACE 16 captures across `186` folders, tag `book-v1.2`, commit `569c1605`). Lists C#/.NET 11 and Rust as peer targets; promotes `W-11`/`W-12`, Linux x64, and `W-L1`–`W-L6` into v1.2 scope while keeping WASM (`NetWasm` C# + native Rust `wasm32`) an active v1.2 target; adopts permanent peer adapters (DAO/ADO/OLE DB/ODBC), dual-pair TypeLibs + HKCU switcher, `oleaut32`/CalcVBA Automation boundary, and MIT `AMD win-libm`; closes `RQ-TYPE-01`, `ADO-ASYNC`, and `II-09 §2` open-lease workaround; promotes all `book-proposals.md` and major `qualified.md` empirical discoveries; adds formally demarcated Extension Addendum [A-04](A-04-large-file-mode.md) (`RQ-LARGE-01`–`06`, `R-LARGE-1` 12/12 sealed, `W-13`) while keeping the 32 Part I/II chapters 100% pure ACE. Verified by `tools/verify-book.ps1` + `book-manifest.v1.2.json` and independent review.
- v1.1 · 2026-11-16: Post-review scope and mechanisms; browser failure/generation protocol, evidence directions and construction index; classified sources, explicit evidence terminology and current companion instructions. The final audit reconciles all 83 requirements, nine criteria, 23 review-named gaps and 58 PRW dispositions; counts and retirement records agree. RC-01–14 are retained and RC-15–39 appended. Native/runtime experiments are unexecuted.
- v1.0 · 2026-11-14: First tracked manuscript, 83-row/nine-criterion author audit and RC-01–14; independent A-04 review now supplies the accepted revision work.
