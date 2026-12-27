# Scope and context

Book **v1.2** · 2026-12-27 · [Release record](00-book-release.md).

This preamble states the book's current scope. The source and decision provenance is in [A-01](A-01-sources.md); the detailed requirement map is in [I-16](I-16-development.md). Later owner decisions govern any conflict with an earlier input.

## S1. Product and native files

CalcDb is a clean-room systems-language design for the Jet 4 and ACE database engine, serving DNA Calc and general COM/embedded callers across **C#/.NET 11** and **Rust** as peer implementation targets. Existing VBA, x64 `.xll` and .NET callers use its supported DAO, ADO, OLE DB and ODBC surfaces unchanged. ACE's observable behavior is the compatibility target: results, types, errors, object state and file effects.

The engine creates, reads and writes Jet 4 `.mdb` and ACE `.accdb` files (including encrypted files, linked tables, complex/calculated/history fields and native compact/repair). Tables, indexes, cursors and transactions form one ISAM layer shared by DAO, ADO, OLE DB, ODBC and SQL. One format description drives decoding, writing, validation, inspection and generated fixtures. Unknown content survives supported rewrites byte for byte, with its references preserved. Forms, reports, macros and database modules remain readable stored objects.

## S2. SQL and object-model scope

Access SQL includes joins, subqueries, crosstabs, `PARAMETERS`, `DISTINCTROW`, action queries, DDL (including `CHECK` constraints) and both wildcard modes. QueryDefs use Access's catalog representation. DAO includes its required object/member inventory, table and query recordsets, `Seek`, bookmarks, edits, collections, properties, diagnostics and transactions within the boundaries below. DAO loops retain workload priority; ADO, OLE DB and ODBC share the same underlying engine and core metadata/session services as **permanent peer adapters** (ADO is not routed through OLE DB C-ABI structures).

CalcDb ADO serves ACE provider strings, including `Microsoft.ACE.OLEDB.12.0`, and connectionless Recordsets and Streams. `Provider=MSPersist` is part of supported connectionless persistence. Other non-ACE database providers, including an omitted or default provider, receive a named, counted not-modelled refusal (`NotModelled.AdoProvider`). A connectionless file/Stream operation is not an implicit database-provider selection. The DNA Calc host decides which ADODB uses it routes to CalcDb.

Legacy MDB user-level workgroup security (`.mdw` accounts, groups and ACL enforcement) is excluded: it is a deprecated Jet 4 feature absent from the modern `.accdb` format and lacks a clean-room derivation route for `.mdw` `SID`/password hashing. CalcDb opens unsecured files and files using only default `Admin` with a blank password, preserves existing access-control bytes unchanged, and supports database-level password encryption (`;pwd=...`, RC4 on `.mdb` and Agile AES-256 on `.accdb`). Named logons, explicit workgroup files, account/group changes and operations requiring denied access receive named, counted refusals (`NotModelled.UserLevelSecurity`). `WITH OWNERACCESS OPTION` remains supported on unsecured/default-`Admin` files per captured ACE 16 behavior.

Supported text-index sort orders include General, General–Legacy, General97 and the empirically derived international collations verified against ACE 16 (`Czech`, `German`, `Swedish`, `Danish`, `Spanish-Trad`, `Russian`, `Greek`, `Turkish`, `Japanese`, `Finnish`, `Slovenian`, `Hebrew`, `Arabic`, `Thai`, `Chinese Simplified`, `Korean`, plus `;LANGID=0x9999`), together with Memo 255-unit prefix indexing. Supported native index keys match ACE byte for byte. Exact Jackcess resource tables are recorded under Apache 2.0 with provenance; full UTF-16-unit and contextual capture checks them against ACE. Any unmodelled sort order remains readable by full scans, while indexed Text seeks and key writes receive named, counted refusals (`NotModelled.SortOrder`). Further orders enter by the same derivation procedure.

## S3. Shared values and integration

The shared value is the platform Automation `VARIANT` with real `BSTR` strings (`24` bytes for `VARIANT` on Windows x64; target-ABI width such as `16` bytes on `wasm32` ILP32). CalcVBA uses this layout. Shared foundation services supply conversions, scalar behavior and VBA functions; on Windows the C#/.NET target uses `oleaut32.dll` directly as its Automation value/conversion boundary, backed off Windows by the CalcVBA shared `oleaut32`-compatible subset brief. Bit-exact transcendentals (`Sin`, `Cos`, `Tan`, `Atn`, `Exp`, `Log`) follow captured ACE 16 SSE2 bit patterns via MIT-licensed `AMD win-libm` shared with CalcVBA. CalcDb applies the Access expression context and matches ACE's observable results. ACE sandbox rules apply. Host functions (`R-UDF-1`) are explicit opt-in capabilities, and queries using them carry nonportability metadata.

The core builds and runs on **Windows x64**, **Linux x64** (`pread`/`pwrite` and `F_OFD_SETLK` companion locks), and **`wasm32`** — realized via **NetWasm** for the C#/.NET target and native `wasm32` for the Rust target (live browser `R-WASM-1` qualification remains pending). Platform adapters supply I/O and host services. Genuine COM interfaces, IIDs, dispids and Automation ownership rules remain the object-model boundary. Windows activation uses **dual-pair TypeLibs** sharing identical Microsoft interface IIDs: an **Own** pair (`CalcDb.Dao.tlb` / `CalcDb.Adodb.tlb`, fresh LIBIDs and coclass CLSIDs) for safe per-user HKCU registration alongside Office/ACE, and a **Compat** pair (`CalcDb.Dao.compat.tlb` / `CalcDb.Adodb.compat.tlb`, ACE/MDAC LIBIDs) for in-process `GetTypeInfo`, SxS manifests, host interception policies (`PreferAce` / ACE-absent / `PreferCalcDb`) and an explicit reversible HKCU switcher. Portable COM supplies consumed type information, dispatch, errors, enumeration, factories, ADO connection points, allocation and BSTR/VARIANT/SAFEARRAY services. Windows client checks cover `.NET Framework 4.8`-family and modern `.NET` (`.NET 10 LTS` / `.NET 11`) lanes alongside real Excel/Access VBA and x64 `.xll` hosts.

## S4. Calls, threads and concurrency

Synchronous public object calls block (`D-CALL-1`); no async runtime is required for normal DAO/ADO calls. Explicit ADO `adAsyncConnect`/`adAsyncExecute`/`adAsyncFetch` opt-in follows observed ACE 16 behavior (returning immediately with `State = adStateExecuting` (`5`), firing `WillExecute` synchronously on entry, transitioning back to `adStateOpen` (`1`) upon completion, and supporting `Cancel()` and external `.laccdb` lock-wait polling; asynchronous `ExecuteComplete`/`FetchProgress`/`FetchComplete` sink delivery on a message-pumping STA remains an open/unobserved edge). The first workload to optimize is a single caller on one STA, whether CalcVBA or real VBA in Excel. Windows classes follow ACE's `Apartment` registration (ADO stays `Apartment` rather than FTM as an owner-approved named difference); ordinary COM delivery governs cross-apartment calls and supplied provider references. CalcDb adds no CalcVBA-specific thread policy and holds no internal latch across foreign code. Worker assistance preserves serial rows, exact `Double` results, effects and errors; retained work has a lifetime, budget and cancellation protocol.

Full ACE in-process semantics apply: each Workspace or Connection is a separate locker; several private change sets coexist; conflicts follow ACE's page or record granularity and retry settings, then its error behavior; later publication rebuilds over the newly published base without replaying accepted effects.

Across processes, v1.2 core scope encompasses all **four process-sharing steps** through one locking interface: bidirectional exclusion (Step 1), multiple concurrent readers with writers excluded (Step 2), coherent reading beside a live ACE writer (Step 3, `W-11`), and full shared writing through the native `.laccdb`/`.ldb` lock-file protocol (Step 4, `W-12`, mirrored onto Linux via `F_OFD_SETLK` per-open-file-description locks).

## S5. Writes, preservation and crash behavior

The Access file is authoritative. Within the core ACE specification, CalcDb has no alternative database format or private WAL. Completed writes leave files that ordinary ACE and Access opens accept, with preserved content and no required repair. `T-COMPACT-1` and `calls.structural@2` verify completed writes through four structural views (headers/catalog, schemas, rows/LVALs, indexes/bitmaps) and independent `verify-ace` opens.

After a crash, the next ACE, Access or CalcDb opener must find a state no worse than an ACE crash at the corresponding point, with the same commit-survival rules, including `dbForceOSFlush`. Process-kill and write/flush reconstruction (`R-CRASH-1`) are in place; hardware power-loss and kernel-driver cut qualification remain explicitly open. The write program uses one final image per page per publication unit, with repeated-image programs as a fallback. Optional undo `D-UNDO-2` remains retired/unplanned; `D-UNDO-1`'s ACE-first baseline and conditional recovery constraints remain unchanged.

An explicit opt-in extension for `.accdb` files larger than ACE's `524,287`-page (`2 GiB - 4 KiB`) ceiling up to `64 GiB` is specified separately in Extension Addendum [A-04](A-04-large-file-mode.md) so the core chapters remain a 100% ACE-compatible specification.

## S6. Evidence, sources and performance

ACE and Access black-box captures define behavior. By v1.2, `5,438` sealed JSON records across `186` evidence folders (`evidence/`) anchor the core engine against real Windows x64 Office Click-to-Run ACE 16 builds (and live Access 16 for `R-UDF-1`). Public documentation, reference-code facts, constructed examples, sealed observations and still-unexecuted experiments (`R-WASM-1`, `R-ODBC-1` Driver Manager, power-loss `R-CRASH-1`) keep distinct evidence labels. One oracle, corpus and differential harness compare typed values, errors, object transitions and structural file views. Refusals, missing cases and mismatches remain visible in compatibility accounting.

Time, I/O, scheduling and randomness enter through explicit interfaces for replay and fault injection. Performance work measures DAO/VBA row loops first, bulk SQL second and WASM third, with actual plans, costs and retained negative results.

Permitted sources are public documents and observation, exact licensed Jackcess material (Apache 2.0), MIT-licensed `AMD win-libm` math kernels (via CalcVBA), and mdbtools format facts only. Proprietary decompilation is prohibited. The cleared FrankenSqlite and asupersync reports, including their first-stage parts, supply concepts only. CalcDb retains one format, ISAM and evaluator rather than adopting engine-specific semantics from external reports.

## S7. Purpose, non-purposes, exclusions and extensions

CalcDb's purpose is to provide an embedded, file-backed, ACE-compatible Jet 4 and ACE database engine over Access SQL with genuine DAO, ADO, OLE DB and ODBC surfaces across Windows, Linux and `wasm32` (for peer C#/.NET 11 and Rust implementations). CalcDb is not a standalone client-server database daemon and does not define a proprietary SQL dialect (`RQ-OUT-02`).

Excluded legacy or non-engine Access features:
- **Access front-end execution (`RQ-OUT-01`):** forms, reports, macros and stored database modules are preserved byte-for-byte as readable catalog objects and are never executed by CalcDb.
- **Jet 3 files (`RQ-OUT-02`):** Jet 3 `.mdb` files are excluded (General97 sort support does not admit Jet 3).
- **MDB user-level workgroup security (`RQ-OUT-02`):** deprecated Jet 4 `.mdw` accounts, groups and ACL enforcement are excluded rather than deferred, as the feature is absent from modern `.accdb` and lacks a clean-room `.mdw` derivation route.

Capabilities that extend beyond ACE's native specification are strictly opt-in and documented in demarcated extension addenda rather than mixed into the core ACE chapters. In v1.2, the sole extension addendum is [A-04 — Large-File Mode (64 GiB `.accdb`)](A-04-large-file-mode.md) (`RQ-LARGE-01`–`06`, `W-13`), fully oracle-qualified by `R-LARGE-1`. The external inputs needed by the plan are listed, with their purposes, in [II-16 §24](II-16-development.md).
