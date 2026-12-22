# Temporary Work Plan — Waves 163+

**Created:** 2026-12-22  
**Baseline:** `master` at `ac7573bf` · NativeAOT CP49 (`w162-checkpoint-49`) · Wide structural compare CP48 (`2,978 / 4,383` Direct Matched/Accepted + `834` valid-standalone = `87.0%` call-clean, `0` regressions) · YahooFinance Excel VBA defects 1–5 closed (`r-q92-ready-gate` `4/4`).

---

## Guiding Scope & Cadence

- **Reference implementation depth:** Continue building out the C# implementation to full functional completeness and oracle parity before beginning the Rust port, so the later Rust implementation has a complete, bit-verified reference and test corpus.
- **Specification discipline:** Implement against Book v1.1 scope; record every verified behavioral divergence, registration finding, and candidate spec update in [book-proposals.md](book-proposals.md) for a carefully audited Book v1.2 pass.
- **Oracle capture urgency:** Prioritize capturing remaining ACE 16 behaviors into sealed `evidence/` rounds while developing on Windows, so later work can proceed cleanly off Windows against retained records.
- **Process cadence:** Retain the every-third-wave process review ([process-log.md](process-log.md); Process Review #21 due immediately after Wave 164), full `roslynskills` MCP usage, max-2-builder concurrency (with zero-build probers in `CalcDb-probe`), and twice-daily NativeAOT rebuild + compare checkpoints.

---

## Phase 1 — Immediate Backlog, Mechanical COM Sweeps & Oracle Round `r-q93` (Wave 163)

### Wave 163 Track 1 (`CalcDb-w1` — COM Hardening & Wave 161/162 Tails)
1. **Early-bound vtable default-argument sweep:** Systematically test every DAO and ADO COM interface method/property that takes optional arguments across both late-bound (`cArgs = 0`, `VT_ERROR` / `DISP_E_PARAMNOTFOUND`) and early-bound IDL default forms (explicit `0`, `""`, `Missing`, pointer-vs-value `VARIANT`), catching any remaining `MoveLast(0)`-class bugs.
2. **Adversarial out-of-order COM lifetime & chained `For Each` fuzzer:** Exercise every DAO and ADO parent→collection→item chain (`TableDefs("T").Indexes`, `TableDefs("T").Fields`, `QueryDefs("Q").Parameters`, `Relations("R").Fields`, `Recordset.Fields`, `Properties`, `Errors`, `Workspaces`, `Databases`, `Connections`, `Commands`, `Parameters`) with transient parents released before enumeration and out-of-order release sequences; assert zero host crashes, `ModuleLifetime.LifecycleViolations == 0`, and `ModuleLifetime.Objects == 0`.
3. **Fix defects uncovered by the sweeps**, plus two carried-over parity items:
   - `r-q90-ready-gate/ddl-alter-long-null-and-surrogate-tilde-accdb` call 135: preserve `RecordsAffected` across databases on the same `Workspace`/`DBEngine` for preserving DDL (`CREATE TABLE`), closing `r-q90` to `4/4`.
   - `Database.cs:1894` (`p0+0xE02`): verify unmoved read-only table snapshot lazy-burst flush behavior against `r-q92/dao-collect-put-table-and-select-accdb-mdb`.

### Wave 163 Track 2 (`CalcDb-w2` — High-Leverage Parity Closers)
1. **`r-par-1` remaining 4 probes (`56/60` → `60/60`):**
   - `create-fold` & `create-fold2` (call 203: `CREATE TABLE FN (...)` after bulk `INSERT INTO FGI ... SELECT`).
   - `err-write-statements-bad-row` (call 22: `INSERT INTO SINK ... SELECT id, 1 / zm FROM ER` → DAO error `11` `"Division by zero"`, `RecordsAffected = 0`).
   - `order-recordset-types` (call 70: `SELECT TOP 20 ins FROM OT3 ORDER BY k` with `dbOpenForwardOnly` + tie-preserving `GetRows`).
2. **`r-q76-lab-ready-gate` final probe (`4/5` → `5/5`):**
   - `calc-decimal00-avg-currency-and-joined-delete` call 132: align open-database on-disk flush visibility after joined `DELETE T.* FROM T INNER JOIN P ...` with ACE's lazy write timing.
3. **`r-ado-1b/conn-cs-bare-path`:**
   - Bare file path passed to `ADODB.Connection.Open` without `Provider=` routes through default `MSDASQL` error reporting (`0x80004005`, `SQLState = "IM010"`).

### Oracle Capture `r-q93-ready-gate` (`CalcDb-probe`, zero builds)
Seal ACE 16 evidence immediately for Phase 2 & Phase 3 unblockers:
1. **Bit-exact `NotModelled.Function` & financial/math vectors:** Capture IEEE-754 bit patterns, `VarType`, and error codes from ACE 16 for financial (`FV`, `PV`, `Pmt`, `IPmt`, `PPmt`, `NPer`, `Rate`, `DDB`, `SLN`, `SYD`, `IRR`, `MIRR`, `NPV`), math/trig edge vectors (`Sqr`, `Exp`, `Log`, `Sin`, `Cos`, `Tan`, `Atn`, `Round`), and open `NotModelled.Function` contexts (`Find` availability of `QueryOnlyUnknownFunctions` & `ColumnHistory`, `Date()`/`Now()`/`Time()` in `ValidationRule` & non-DateTime `DefaultValue`, 2-arg `CDec` outside standalone Query, 2-arg `IIf` omitted false branch, `Collect` GET during `SELECT` `AddNew`).
2. **`Memo` indexing & `ORDER BY Memo` (kept pages):** `CREATE INDEX` on `Memo` (DDL & DAO), `ORDER BY Memo`, `DISTINCT Memo`, `GROUP BY Memo`, and `LIKE` on indexed `Memo` (`r-sort-3b/memo-order-sql` closure).
3. **`ADO` `TableDirect`, optimistic conflict, and persist bytes:** `adCmdTableDirect` + `Index` + `Seek`, `r-oledb-odbc/update-optimistic-conflict`, kept-page discriminator for `r-q48-ado-batch-edits`, and exact persist byte outputs for `r-ado-1b/persist-roundtrip-typed` (`t.xml`) and `r-str-ado-act/ado-persist` (`k.adtg`).

---

## Phase 2 — Core Foundations, CalcVBA Alignment, LIBID Decision & Oracle Capture Campaign (Waves 164–166)

### 2.1 `NotModelled.Function` Closure & Bit-Exact ACE / VBA / CalcVBA Alignment
- Diff the sealed `r-q93` ACE 16 bit patterns against `C:\Work\DnaCalc\CalcVBA` (`calcvba-runtime`, `calcvba-eval`, `calcvba-bundle`) and live VBA checks to confirm bit-exact identity between ACE 16 and VBA.
- Reuse and align exact machine-code-verified numeric kernels (extending the MIT AMD `win-libm` `TrigKernel` pattern where applicable) so CalcDb and CalcVBA produce identical bit patterns across math, trig, and financial functions.
- Close remaining `NotModelled.Function` branches in `CalcDb.Expressions`, and upstream verified test vectors, edge cases, and fixes back to `CalcVBA`.

### 2.2 CalcDb ↔ CalcVBA Shared Base & Values (Cross-Platform)
- Audit and unify core scalar/value semantics (`CalcDb.Values` vs. `CalcVBA`'s `calcvba-runtime` & `calcvba-rt-abi`): `Variant` subtypes (`Empty`, `Null`, `Currency`, `Decimal`, `Date`, `Error`, `Boolean`), coercion/rounding rules, locale-sensitive `Format`/`StrComp`/`Like`, and error-number mapping.
- Define a clean cross-platform value and host-interop contract that works identically on Windows COM and non-Windows native/managed hosts without divergent semantics.

### 2.3 COM Registration & LIBID Architecture (`ACT-NAME`, Book v1.2 Proposal)
- Resolve the LIBID / TypeLib strategy through an empirical Excel VBA & COM activation study:
  - Keep CalcDb's own ProgIDs and CLSIDs (`CalcDb.DBEngine.*`, `CalcDb.Connection.*`) registered under CalcDb's own identity so system ACE is never overwritten or broken.
  - Evaluate shipping dedicated own-LIBID TypeLibs (`CalcDbDAO`, `CalcDbADODB` — separated to avoid `Recordset`/`Field`/`Error`/`Property` collisions) for explicit Excel `Tools → References` binding alongside unregistered compatibility TypeLibs (`CalcDb.DAO.tlb`, `CalcDb.ADODB.tlb`) for host-controlled loading.
  - Formalize the DNA Calc / CalcVBA host resolution policy: resolve `ACEDAO` to real ACE by default on Windows when present, falling back to CalcDb when ACE is unavailable or on non-Windows platforms, with an explicit opt-in Windows override.
  - Record the verified findings and proposed specification updates in [book-proposals.md](book-proposals.md).

### 2.4 High-Priority ACE 16 Oracle Capture Rounds (`r-q94` – `r-q97`)
Capture all major remaining ACE 16 behaviors on Windows into sealed `evidence/`:
- **`r-q94` (Real-World VBA DAO/ADO Idioms & Excel Host Boundary):** Harvest representative real-world VBA DAO/ADO usage patterns and seal ACE 16 behavior for `Worksheet.Range.CopyFromRecordset`, early-bound vtable defaults, `QueryDef` parameter binding, bang-operator `DISPID 0` puts, MDB/ACCDB parity, and common Access/Excel add-in idioms.
- **`r-q95` (Transactional DDL, `MaxLocksPerFile` & Multi-Process Locking):** Kept pages for `CREATE`/`ALTER`/`DROP` `TABLE`/`INDEX` inside `BeginTrans`/`CommitTrans`/`Rollback`, `MaxLocksPerFile` (`3052`) threshold behavior, and multi-process `.laccdb` locking/conflict traces (`W-11`/`W-12`).
- **`r-q96` (Allocator, B-Tree Inner Splits & Non-Latin Collation):** Kept pages for `split-inner-below`, `split-inner-middle`, `>192` interior-free global/usage map allocation, bulk-insert packing (`r-sort-3/create-*`), and remaining `r-sort-3b` non-Latin sort orders.
- **`r-q97` (`W-01` Oracle Tails):** `R-CRASH-1` write-payload/recovery edges, `R-SORT-3` `SORT-DERIVE` kana (`U+30FC`/`U+FF70`) and accent/expansion discriminators, and remaining MDB/Jet 4 parity edges.

### Process Review Checkpoint
- **Process Review #21 (Entry 110)** runs immediately after **Wave 164** (closing the Waves 162–164 triad) to audit cycle metrics, MCP utilization, Gate 4 density, and `tools/process-indicators.ps1`.

---

## Phase 3 — Windows Wide-Scope Engine Closures (Book v1.1 Early-to-Mid Sections)

Ordered to maximize functional coverage on Windows using the Phase 1–2 sealed records:
1. **`Memo` Indexing & `ORDER BY Memo`:** Close `r-sort-3b/memo-order-sql`, DDL/DAO `Memo` index creation, and `DISTINCT`/`GROUP BY`/`LIKE` on `Memo`.
2. **ADO Batch Edits, `TableDirect` & Persistence Edges:** Close `r-q48-ado-batch-edits` (`24` probes), `adCmdTableDirect` `Index`/`Seek`, `r-oledb-odbc/update-optimistic-conflict`, and `t.xml`/`k.adtg` persist byte parity.
3. **Storage Allocator, B-Tree Splits & Packing:** Close `split-inner-below`, `split-inner-middle`, `>192` interior-free allocation, bulk-insert packing, `r-sort-3/create-*`, and non-Latin `r-sort-3b` locales.
4. **Transactional DDL, `MaxLocksPerFile` & Live COM Concurrency (`W-11`/`W-12`):** Commit/rollback DDL page parity, `MaxLocksPerFile` (`3052`), and live multi-process COM `.laccdb` lock/conflict suites.
5. **Remaining SQL Action Queries & Harvested VBA Corpus Tails:** Close `act-upd-join`, `act-ins-mapping`, `act-make`, and any remaining failures surfaced by the harvested real-world VBA DAO/ADO test suite.

---

## Phase 4 — Subsequent Milestones

Once Windows wide-scope parity and oracle captures are complete:
- **Cross-platform runtime qualification:** Live Linux (`PortableNativeLp64`) and browser `wasm32` builds and verification against the sealed `evidence/` archive.
- **Performance pass:** Benchmark and optimize hot paths (`W-14` baselines) once functional parity tails are closed.
- **Book v1.2 consolidation:** Carefully audit and integrate the verified proposals in [book-proposals.md](book-proposals.md) into Book v1.2.
- **Rust implementation:** Port the completed, oracle-verified C# architecture to Rust, sharing the aligned CalcVBA base and value crates.
