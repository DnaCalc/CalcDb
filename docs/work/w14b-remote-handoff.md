# `w14b/engine-core` Remote Linux Execution Handoff

**Branch:** `w14b/engine-core` (branched from `origin/master` at `d60bb6f0`)  
**Companion Upstream (`DNAKode/RoslynSkills` `main`):** `080de14`, `c7bc73e` (pushed to `origin/main`)  
**Environment:** Ubuntu 24.04.5 LTS x64 · 4 vCPUs · 15 GiB RAM · `.NET 11.0.101` · `pwsh 7.7.1` · unified NativeAOT `roscli 0.2.0-dev+c7bc73e`

---

## 1. Completed Wave Summary (R1–R8)

| Wave | Commits | Projects | Verification | Gate 4 Result |
|---|---|---|---|---|
| **R1** | `bf14742c` (pure split), `afd54c3a` (Perf-3) | `CalcDb.Catalog` (`SchemaWriter.cs` 7-file split), `CalcDb.Format`, `CalcDb.Storage`, `CalcDb.Isam` (`PageCache.PublishReuse` `C-5`, lock-free `SourceHold`, `RowBinding` `H-1`, 68 `Isam` `PinLease`) | `Format.Tests` `377/377`, `Storage.Tests` `344/344` (`50` Win-only skipped), `Isam.Tests` `1,721/1,721`, `Sql.Tests` `3,161/3,161` | `0` Blocking, `0` Major (`3` Minor; applied 32-bit/`wasm32` `PublishedSerial` atomicity) |
| **R2** | `75d03f08` (`SqlBinder` split), `ec81a856` (`BoundExpression` split), `135ec6a6` (Perf-5) | `CalcDb.Sql` (`Binding/` 6-file split + 64 KiB pooled buffered spill `H-2`), `CalcDb.Expressions` (pure file split) | `Expressions.Tests` `1,105/1,105`, `Sql.Tests` `3,167/3,167` | `0` Blocking, `0` Major (`4` Minor; applied `ByteLength - recordOffset` overflow defense) |
| **R3** | `340bb5aa` (`Catalog` `PinLease`), `c22bd331` (`Planning/` `C-1`–`C-4` + on-demand spill) | `CalcDb.Catalog` (33 `PinLease` conversions), `CalcDb.Sql` (`EnableSubqueryUnnesting = false`, derived-outer `INLJ` + 2-table swap + comma-join absorption + `EstimatedNdv`, `SargableBoundSpec`, `TieOrderPolicy`/`RepresentativeSpellingPolicy`/`LazySqlTempStore`/`CreateOnDemand`) | `Isam.Tests` `1,721/1,721`, `Sql.Tests` `3,176/3,176` (`62/62` `W14`) | Pass 1: `2` Blocking, `4` Major, `3` Minor → all fixed + `M-5` fixed on Pass 2 → **`0` Blocking, `0` Major** |
| **R4** | `de470781` | `CalcDb.Expressions` (immutable `ExpressionProgram` with `ReadOnlyMemory<byte>` constants, re-entrant `ExpressionEvaluator`, `ColumnSemanticFlags` 5 tags, `Perf-8` borrowed `DATETIME2`/Binary scratch, thin `TEMPORARY_W14B_SHIM` `BoundExpression`) | `Expressions.Tests` `1,117/1,117`, `Sql.Tests` `3,176/3,176` | Pass 1: `5` Major fixed (`ReleaseHostFunctions`, `Op.LoadConstant` bytes, `VarFormat*` materialize, cross-arena matcher, NULL `Guid` flag) + `8` regression tests |
| **R5** | `eb363cd9` (`ExpressionProgramCache`), `b6dce879` (Family 1 + PlanCache) | `CalcDb.Expressions` (`ExpressionProgramCache`), `CalcDb.Sql` (executable `PhysicalPlanNode`, `RowBatch`/`PullBatch`, `SelectProjectionCoercer`, live Family 1 cutover incl. live `CoveringIndexScanOp`, `PreparedPlanCache` `H-4`/`CompiledQueryTemplate`, `ISqlDatabase.PlanCache`, per-DB `DomainEvaluator` cache) | `Expressions.Tests` `1,121/1,121`, `Sql.Tests` `3,191/3,191` (`77/77` `W14`) | Pass 1: `4` Blocking + `4` Major + `3` Minor all fixed (`AllBoundsEnforced`, host-bound non-caching, per-DB `DomainEvaluator` cache, Boolean/Single/Double exact bounds, `EXPR-STAGE` `1/0`, DDL template check, atomic `CachedFamily1PlanEntry`, Decimal overflow) + `7` regression tests |
| **R6** | `be701a25` | `CalcDb.Sql` (live `SortOp`, `TopNHeapOperator`, `HashDistinctOp`, `StreamDistinctOp`, `HashAggregateOp`, `StreamAggregateOp`, `SpillableAggregateStore` `O(1)` hash, Family 2 live cutover + `-4,223` LOC deleted from `SelectCursor.cs`: `18,449` → `14,226`) | `Sql.Tests` `3,203/3,203` (`89/89` `W14`, `SelectAllocationTests` `9/9`) | Pass 1: `4` Blocking + `4` Major + `2` Minor all fixed (`slot[68] > 3`, `CoveringTupleRecordCursor`, grouped `TOP k` `ProjectOp` lift, single-col 510B composite key, `MaterializedFlags` pack/unpack, `DISTINCTROW` guard, composite hash domain, `StreamAggregate` text alignment) + `5` regression tests |
| **R7** | `4856aa10` | `CalcDb.Sql` (live `DerivedScopeOp`, `NestedLoopJoinOp`, `IndexedNestedLoopJoinOp` incl. derived outer, `GraceHashJoinOperator` with runtime smaller-side build & tight-budget sequential sort-merge fallback, `MergeJoinOp`, Family 3 live cutover, **`17/17` `NotModelled.JoinSize` & `PairBudget` retired**, `SelectCursor.cs` `14,226` → `7,957` LOC) | `Sql.Tests` `3,213/3,213` (`108/108` `W14`+`SelectAllocationTests`, flagship `880×10k` INLJ exact `880` seeks) | Pass 1: `4` Blocking + `4` Major + `5` Minor all fixed (`YESNO` `KeyValue.Boolean`, compound `MergeJoin` order alignment, `ClassifySingleSlotWhere` derived/complex guard, `Array\|UI1`↔`Bstr` GUID congruence, 3VL `NullAwareAnti`, `MergeJoin` mixed-type fallback, K-PLAN join honesty, standalone Filter/INLJ guard) + `5` regression tests |
| **R8** | `01602d13` | `CalcDb.Sql` (live `SetOp`, `SubqueryApplyOp`, `CrosstabOp`, honest live `K-PLAN` with zero retroactive shadow compile, `SelectCursor.TryReadCurrentRow` / `ReadBatch` bulk API, extracted `SelectOpenValidator`/`SelectRowSources`/`SelectCursorPreparer` shrinking **`SelectCursor.cs` → `1,844` LOC**, deleted dead `SqlSpecializationPlanner.cs`/`SpecializedSelectExecutor.cs`, relocated `WorkerCoordinator.cs`/`SqlCostModel.cs`/`InstalledPlanDiagnostic.cs` to `Planning/` preserving `T-SQL-78..83`, fixed `ConditionalPlan` ref cols + derived Rule 5 + `SpillableHashDistinct` post-drain stats) | `Sql.Tests` `3,222/3,222` (`136/136` `W14`+`MeasuredSpecialization`+`SelectAllocationTests`, restored `T-EVID-38` `DemandedBytes > 0`) | Pass 1: `3` Blocking + `3` Major + `4` Minor all fixed (exact 1× spill bytes/files across all 4 spill ops + `SpillableHashDistinct` post-drain stats, `GraceHashJoinOperator` operator ID & deduped `RunSpilled`, `SubqueryApply` `SubqueryIndex`/`NOT EXISTS`/`OR` + `ProjectOp` `UsesSubqueries`, per-operator 3+ table join telemetry, composite-fallback spill bytes, `SetOp` standalone spill props, `ReadBatch` sticky failure & boundaries, `OpenCore` tracker failure state, live `DemandedBytes`) + `4` regression suites |

---

## 2. Final Cross-Platform `.NET 11` Verification & Exit Gates

### All `8/8` Cross-Platform `.NET 11` Test Suites (`7,755` Passed, `0` Failed)

| Project / Suite | Passed | Failed | Skipped (Win-only) | Duration |
|---|---:|---:|---:|---:|
| `CalcDb.Storage.Linux` (build) | 0 warnings / 0 errors | 0 | — | 2.3 s |
| `CalcDb.Values.Tests` | **309** | 0 | 26 | 0.9 s |
| `CalcDb.Format.Tests` | **377** | 0 | 0 | 26 s |
| `CalcDb.Storage.Tests` | **344** | 0 | 50 | 12 s |
| `CalcDb.Isam.Tests` | **1,721** | 0 | 0 | 1 m 36 s |
| `CalcDb.Expressions.Tests` | **1,121** | 0 | 0 | 1 s |
| `CalcDb.Evidence.Tests` | **216** | 0 | 17 | 13 s |
| `CalcDb.Corpus.Tests` | **445** | 0 | 8 | 39 s |
| `CalcDb.Sql.Tests` (incl. `537/537` sealed SQL replays = `206,716` values, `T-SQL-78..83`, `W14`, `880×10k` INLJ, spill-budget, `SelectAllocationTests`) | **3,222** | 0 | 0 | 1 m 56 s |
| **Total** | **7,755** | **0** | **101** | — |

### Hard Exit Gates Verified
- `wc -l src/CalcDb.Sql/SelectCursor.cs`: **`1,844` LOC** (`≤ 3,000` target — down **`-16,605` LOC / `-90.0%`** from `18,449` LOC!).
- `rg -c "NotModelled\.JoinSize" src/`: **`0`** (`17/17` retired cleanly along with `PairBudget`).
- Dead shadow files: `src/CalcDb.Sql/Specialization/SqlSpecializationPlanner.cs` and `SpecializedSelectExecutor.cs` **deleted** (directory removed).
- Preserved Book `W-06` core files (`C-9`): `WorkerCoordinator.cs`, `SqlCostModel.cs`, and `InstalledPlanDiagnostic.cs` cleanly relocated to `src/CalcDb.Sql/Planning/` (keeping `namespace CalcDb.Sql.Specialization;`); all `T-SQL-78..83`, `T-EVID-38/43`, and `T-EXPR-31` tests pass live on `W-14B`.
- Scope integrity: **0** files touched in `net11.0-windows` projects (`CalcDb.Com.*`, `CalcDb.Perf*`, `CalcDb.Benchmarks*`, `CalcDb.Oracle.Worker`) or `docs/work/{register,process-log,qualified}.md`; **0** `[Trait("Category", "AcceptedDifference")]` added.
- `roscli daemon.list --slim`: **`active=0`** verified before handoff.

---

## 3. `TEMPORARY_W14B_SHIM` Catalogue (Migrate `CalcDb.Com.*` & Delete on Windows Integration)

> **Windows integration note (`TreatWarningsAsErrors=true`):** `[Obsolete("TEMPORARY_W14B_SHIM: migrate CalcDb.Com.* and delete on Windows integration")]` intentionally emits `CS0618` as an error on Windows COM callers so every legacy site is surfaced cleanly during Windows integration. Migrate the listed callers and remove the shim + `#pragma`s so `rg "TEMPORARY_W14B_SHIM" src/` = `0`.

| Shim Symbol & File | Legacy Callers | Clean Target Replacement API | Status |
|---|---|---|---|
| `BoundExpression` (`Bind` / `Compile` / `CompileCalculated` wrapper in `src/CalcDb.Expressions/BoundExpression.cs`) | **`CalcDb.Com.Dao` (12 sites):** `Dao/Database.cs:763-764`, `Dao/FieldValidationRuleValidator.cs:102,261,454`, `Dao/SelectRecordset.cs:468,3064,3103,3476,3598,3654,4049,4067` | `ExpressionProgram.Compile` / `Bind` (cached per `SchemaGeneration` via `ExpressionProgramCache`) + disposable `ExpressionEvaluator` (`Program.CreateEvaluator()`) + `Program.ReleaseHostFunctions()` on teardown | Active shim (Wave R4) |
| Internal `#pragma warning disable CS0618` wrappers constructing `BoundExpression` around `ExpressionProgram` | **`CalcDb.Sql` (16 sites):** `SqlBinder.cs:280,304,366,400,905,1467,1584,1622,1699,1715`, `Binding/SqlBinder.Subqueries.cs:92,555,605,647`, `Binding/SqlBinder.Joins.cs:1218`, `ActionBinder.cs:923` | Remove once `BoundExpression` is deleted and `BoundSelect`/`ActionBinder` store `ExpressionProgram` directly without compatibility wrapper properties | Active internal pragmas (Wave R4) |

*(Note: All existing public `SelectCursor.Open(...)` signatures were preserved cleanly alongside the new `CompiledQueryTemplate` and `SqlExecutionOptions` overloads, so **zero** `SelectCursor.Open` shims were required.)*

---

## 4. Windows COM Integration & Wiring Checklist

### 4.1 `tests/CalcDb.Com.Tests/` Pre-Grep Audit
- `rg -n "JoinSize|PairBudget|SqlSpecializationPlanner|SpecializedSelectExecutor" tests/CalcDb.Com.Tests/`: **`0` matches**.
- Retiring `17/17` `NotModelled.JoinSize` sites and deleting `SqlSpecializationPlanner.cs` / `SpecializedSelectExecutor.cs` breaks **zero** negative assertions in `tests/CalcDb.Com.Tests/`.

### 4.2 High-Value Windows Integration Hooks Ready to Wire
1. **On-Demand Spill Budget (`Perf-6` / `C-4`, Wave R3):**
   - Wire `SqlExecutionOptions.CreateOnDemand(budgetBytes: 64 * 1024 * 1024, lazyTempStoreFactory)` + `LazySqlTempStore` (`src/CalcDb.Sql/Spill/SqlExecutionBudget.cs`, `SqlTempStore.cs`) into:
     - DAO: `src/CalcDb.Com.Dao/Dao/DatabaseSql.cs:1602`
     - ADO: `src/CalcDb.Com.Ado/Ado/Recordset.cs:282`, `src/CalcDb.Com.Ado/Ado/Command.cs:2151`, `AdoClientBatch.cs:510`, `AdoEdit.cs:524`
     - OLE DB / ODBC: `src/CalcDb.Com/OleDb/OleDbCommand.cs:740`, `src/CalcDb.Com/Odbc/OdbcStatementExecution.cs:3420`
   - Guaranteed NOT to alter resident `537`-replay tie-order or representative-spelling paths (`OnDemandSpillOnly = true`, spills ONLY on `Budget.TryReserve` overflow).
2. **`PreparedPlanCache` (`H-4` / `Perf-7`, Wave R5) & `ExpressionProgramCache`:**
   - Attach one `PreparedPlanCache` instance per `ComDatabaseSession` onto `ISqlDatabase.PlanCache` (`DatabaseSql.cs`, `QueryDefs.cs:1378`, `Ado/Command.cs`, `Ado/Recordset.cs`, `OdbcStatementExecution.cs`), calling `InvalidateSchema()` / `InvalidateTable(name)` on DDL.
   - Use `SelectCursor.Open(CompiledQueryTemplate, ...)` directly from `QueryDef.OpenRecordset()` and parameterized ADO `Command.Execute()` loops (enabling `> 99%` plan-cache hit rate + parameterized `SargableBoundSpec` `IndexSeek`).
   - Attach one `ExpressionProgramCache` per `ComDatabaseSession` for `FieldValidationRuleValidator.cs` (3 sites), `DefaultValue`, `Database.CompileExpression`, and `SelectRecordset.BindSelectCriteria` (automatically refuses to retain host-bound programs).
3. **Bulk Row / Batch Read API (`Perf-4`, Wave R8):**
   - Wire `SelectCursor.ReadBatch(int maxRows, Span<NativeVariant> destination, out int rowsRead, out SqlFailure? failure)` and `SelectCursor.TryReadCurrentRow(Span<NativeVariant> destination, out SqlFailure? failure)` (`src/CalcDb.Sql/SelectCursor.cs`) directly into `DaoGetRowsWriter` and `AdoBulk.GetRows` (zero per-row managed heap allocations, exact DAO/ADO `GetRows` cursor advancement, automatic cleanup of partial-row variants on error, caller owns returned variants).
4. **Remaining Windows-Side `v1.3.1` Perf Items (Out of Linux Scope):**
   - `Perf-1` (`_nextExternalPollTickMs` + configured `PageTimeoutMs` in `CalcDb.Com.Core`/`Dao`/`Ado`),
   - `Perf-2` (`PageCache.ReadView`-per-serial zero-copy lazy Snapshot retention + lifting `GetRowsCountCeiling` / `GetRowsUnshrunkArray` after `r-q124-getrows-ceiling` probe),
   - `Perf-3` tail: 2 remaining `.Pin(` sites in `src/CalcDb.Catalog/Browser/{BrowserCatalogSession,BrowserDatabaseReader}.cs` awaiting `BrowserReadCacheSession.PinLease(...)` in `CalcDb.Storage`,
   - NativeAOT checkpoint + full `CalcDb.Com.Tests` + `1,360` `calls.structural@2` compare + `CalcDb.Perf` A/B run.

---

## 5. Upstream `DNAKode/RoslynSkills` Improvements Pushed to `origin/main`

Two clean commits were verified (`166/166` `RoslynSkills.Cli.Tests`) and pushed to `DNAKode/RoslynSkills` `origin/main`:
- `080de14`: Enabled `RollForward=LatestMajor` for `.NET 11+` and filtered transient `auto_restore:` workspace diagnostics in `DaemonEnvelopeParityTests`.
- `c7bc73e`: Consolidated unified NativeAOT `bin/roscli` (`0.2.0-dev+c7bc73e`) with lock-free `fast/search` (`1–15 ms` warm), raw UTF-8 streaming, in-process `CliBridge`, `--slim` / `ROSCLI_FORMAT=slim`, `roscli setup`, short verb aliases, `daemon.stop --all`, and `-AllowUntestedWindowsBuild` safety gate for Windows testing before release.

---

## 6. Process Introspection & Improvement Reviews

### Review #1 — After Wave R3 (Stage 1 Complete, 2026-12-30)

- **Elapsed & throughput:** Stage 1 (Waves R1–R3, 7 atomic commits, `~40k+` lines split with verified 0-diff parity + `Perf-3`, `Perf-5`, `C-1`–`C-4`, 4 new test files) completed in **`~70 min`** wall-clock with **`0` regressions** across `6,346+` portable tests (`537/537` sealed SQL replays).
- **`roscli` / `WorkspaceHost` Linux telemetry:**
  - `roscli daemon.list --slim`: `active=1` (`pid=75684`), uptime `01:10:51`, steady-state RSS **`1,262 MB`** (Workstation GC, `0` daemon reloads across all 3 waves!).
  - Warm `roscli search`: **`1–8 ms`** across `501` live overlay docs (automatic `FileSystemWatcher` pickup of all 17 newly split files).
  - Warm `roscli diag`: **`17 ms – 3.8 s`** per changed file set.
- **Gate 4 finding density & value:**
  - Wave R1: `0` Blocking, `0` Major (`3` Minor — caught 32-bit/`wasm32` `Volatile.Read(ref ulong)` atomicity).
  - Wave R2: `0` Blocking, `0` Major (`4` Minor — caught `recordOffset + totalLen` overflow check).
  - Wave R3: `2` Blocking, `4` Major + `1` Major on pass 2 (`B-1`, `B-2` literal domain + `r-par-1` unindexed barrier + correlated outer column `PureExpr`, `M-1` derived non-identity order, `M-2` `DetachForCache` BSTR scrub, `M-3` positional `?` AST offsets, `M-4` `CreateSubqueryCache`, `M-5` `ExecutedGraceHashJoin` unexecuted guard).
- **`tools/process-indicators.ps1` on Linux:** Failed at line 43 because `$env:LOCALAPPDATA` is Windows-only (expected on Linux; Windows landing ledger does not exist on this remote VM).
- **Workflow improvements applied immediately for Stage 2 (R4–R8):**
  1. Pre-stage unified diffs into `<artifact>/scratch/wave-r<N>.diff` for read-only Gate 4 reviewers (eliminated extra round-trip on R2–R8).
  2. Enforce NuGet analyzer hygiene (`xUnit2031`, `CA1847`, `CA1001`) in writer briefs + fast `dotnet build --no-restore -v q` (`~4 s`) before full `dotnet test`.
  3. Keep single `CalcDb.Sql.slnf` daemon warm across all waves.

---

### Review #2 — After Wave R6 (Stage 2 Halfway: R4–R6 Complete, 2026-12-30)

- **Elapsed & throughput:** Waves R4–R6 (`ExpressionProgram`/`ExpressionEvaluator` + `Perf-8` + `ExpressionProgramCache` + Family 1 live cutover + `PreparedPlanCache` `H-4` + Family 2 live cutover + `-4,223` LOC retired from `SelectCursor.cs`) completed in **`~150 min`** wall-clock with **0 build-retry analyzer failures**.
- **`roscli` / `WorkspaceHost` Linux telemetry:**
  - `roscli daemon.list --slim`: `active=1` (`pid=75684`), uptime **`03:22:36`**, steady-state RSS **`1,322 MB`** (`+60 MB` across 3.3 h and 30+ new files; **`0` daemon reloads across all 6 waves**).
  - Warm `roscli diag`: **`78 ms – 3.95 s`** across `src/CalcDb.Sql` (`65` files); **`1–15 ms`** warm `roscli search`.
- **Gate 4 finding density:**
  - Wave R4: `5` Major caught & fixed before commit.
  - Wave R5: `4` Blocking + `4` Major + `3` Minor caught & fixed before commit.
  - Wave R6: `4` Blocking + `4` Major + `2` Minor caught & fixed before commit.
- **Workflow improvements applied for R7–R8:**
  1. Always launch fresh `calcdb-writer` for Gate 4 fix passes if prior writer idled out (connects to warm daemon in `~15 ms`, zero reload cost).
  2. Enforce immediate procedural code retirement in `SelectCursor.cs` in R7 (`-6,330` LOC) and R8 (`-6,113` LOC) so `SelectCursor.cs ≤ 3,000` LOC lands cleanly.

---

### Review #3 — Final Completion Audit (After Wave R8, Full R1–R8 Complete, 2026-12-30)

- **Elapsed & end-to-end throughput:** Waves R7–R8 (`Family 3` live joins + `17/17` `NotModelled.JoinSize` retirement + `Family 4` live `SetOp`/`SubqueryApplyOp`/`CrosstabOp` + honest live `K-PLAN` + `ReadBatch` bulk API + `SelectCursor.cs` `18,449` → `1,844` LOC + dead shadow planner deletion + full `8/8` cross-platform test verification) completed in **`~135 min`** wall-clock (`~5.9 h` total across all 8 waves, 13 clean commits pushed to `origin/w14b/engine-core`, `0` failed commits, `0` reverts).
- **`roscli` / `WorkspaceHost` Linux telemetry (all 8 waves on ONE daemon):**
  - Single warm `WorkspaceHost` daemon (`pid=75684`, `CalcDb.Sql.slnf`) ran continuously across **all 8 waves (`~5.8 h` total)** with **`0` daemon crashes and `0` workspace reloads**, ending at **`1,307 MB` RSS** (15 MB *lower* than at Wave R6 despite +20 new execution files and 2 deleted shadow files — proving Workstation GC + `FileSystemWatcher` incremental sync held memory flat!).
  - Warm `roscli diag` stayed **`208 ms` on `src/CalcDb.Sql` (`75` files)** and **`5.6 s` on `tests/CalcDb.Sql.Tests` (`181` files)**; warm `roscli search` stayed **`1–15 ms`**.
  - Analyzer hygiene rule from Review #1 kept NuGet analyzer build retries at **`0`** across all of Waves R4–R8!
- **Gate 4 ROI across all 8 waves (the single highest-leverage quality gate in the entire run):**
  - **Total real bugs caught before commit across R1–R8:** **`17` Blocking + `24` Major + `24` Minor = `65` findings**, **100% resolved and regression-tested** before merging each wave!
  - Wave R7 Gate 4 alone prevented 4 silent wrong-result bugs (`YESNO` `KeyValue.Boolean` seeking `False` for `True`, compound `MergeJoin` order alignment, `ClassifySingleSlotWhere` derived-slot pre-join filtering, and `Array|UI1`↔`Bstr` GUID join mismatch).
  - Wave R8 Gate 4 prevented 3 silent telemetry/correctness bugs (2× `SpillFiles`/`SpillBytes` double-counting + bonus `SpillableHashDistinct` post-drain stats loss, `GraceHashJoinOperator` defaulting `HashOperatorId` to `1` leaf scan, and `PhysicalPlanBuilder` `SubqueryApply` mis-filtering `WHERE NOT EXISTS` / `EXISTS OR ...`), and ensured `T-EVID-38` `DemandedBytes > 0` was restored honestly with zero weakened assertions.
- **Concrete follow-up recommendations for Windows integration & future remote runs:**
  1. **Cross-platform `tools/process-indicators.ps1`:** Guard `$env:LOCALAPPDATA` with `if (-not $IsWindows)` so Linux remote runs can still print git-derived metrics (commit count, diff stats, LOC trend) cleanly.
  2. **Add `CalcDb.Evidence.Tests` & `CalcDb.Corpus.Tests` to the Linux pre-restore list in `docs/work/linux-remote-setup.md`:** Both built and ran cleanly on Linux (`216` & `445` passed) after a fast `0.7 s` restore; pre-restoring them alongside `CalcDb.Sql.slnf` makes `--no-restore` uniform across all 8 portable test projects.
  3. **Preserve mandatory read-only Gate 4 review on every Stage 2/3 wave:** With pre-staged unified diffs (`<artifact>/scratch/wave-r<N>.diff`), each Gate 4 pass cost only `~5–6 min` and caught an average of `3.6` Blocking + `4.0` Major real bugs per wave in R5–R8.

---

## 7. Ready-to-Append Bookkeeping Entries (For Windows Organizer Only)

### 7.1 Ready-to-Append `docs/work/process-log.md` Entries

```markdown
### Entry (Remote Linux W-14B Stage 1 — Waves R1–R3, 2026-12-30)
- **Scope:** Cross-platform `.NET 11` Linux remote VM (`4 vCPU / 15 GiB`), branch `w14b/engine-core` (`bf14742c`..`c22bd331`): `SchemaWriter.cs`, `SqlBinder.cs`, and `BoundExpression.cs` pure zero-behavior-change splits; Perf-3 (`PageCache.PublishReuse` `C-5`, lock-free `SourceHold`, cached `RowBinding` `RowEnvelope` `H-1`, 101 `.Pin(` -> `.PinLease(` conversions across `Isam`+`Catalog`); Perf-5 (`GraceHashJoinOp` 64 KiB pooled buffered spill `H-2`); and Planning core repairs `C-1`–`C-4` + on-demand spill decoupling.
- **Tooling & Cadence:** Unified NativeAOT `roscli 0.2.0-dev+c7bc73e` backed by one shared `CalcDb.Sql.slnf` `WorkspaceHost` daemon (`1,262 MB` RSS, `0` reloads over `71 min`, `1–8 ms` search, `17 ms–3.8 s` diag). Disjoint-project parallel writers (R1, R2, R3) + pre-staged diff read-only Gate 4 reviews caught `2` Blocking + `5` Major real soundness bugs in Wave R3 before commit.
- **Actions for Stage 2 (Waves R4–R8):** Continue pre-staging unified diffs for Gate 4; add explicit analyzer rules (`xUnit2031`/`CA1847`/`CA1001`) + fast `dotnet build --no-restore -v q` check prior to full `CalcDb.Sql.Tests` runs.

### Entry (Remote Linux W-14B Stage 2 Part 1 — Waves R4–R6, 2026-12-30)
- **Scope:** Immutable `ExpressionProgram` + re-entrant `ExpressionEvaluator` + `ColumnSemanticFlags` + `Perf-8` scratch borrow (`de470781`), `ExpressionProgramCache` + Family 1 live cutover + `PreparedPlanCache` `H-4`/`CompiledQueryTemplate` + per-DB `DomainEvaluator` cache (`eb363cd9`, `b6dce879`), and Family 2 live cutover (`SortOp`, `TopNHeapOperator`, `HashDistinctOp`, `StreamDistinctOp`, `HashAggregateOp`, `StreamAggregateOp`, `SpillableAggregateStore` `O(1)` hash) retiring `-4,223` LOC from `SelectCursor.cs` (`18,449` -> `14,226`, `be701a25`).
- **Tooling & Quality:** Review #1's fast `dotnet build --no-restore -v q` rule dropped analyzer build-retry failures to `0` across R4–R6. Single warm `CalcDb.Sql.slnf` `WorkspaceHost` daemon held `1,322 MB` RSS with `0` reloads over `3h 22m`. Gate 4 reviews caught `8` Blocking + `13` Major real correctness defects across R4–R6 before commit; all fixed with regression tests (`3,203/3,203` `Sql.Tests`, `537/537` sealed SQL replays, `0` regressions).
- **Actions for R7–R8:** Enforce immediate procedural join/setop/subquery/crosstab retirement in `SelectCursor.cs` to reach `<= 3,000` LOC cleanly in R8 while retiring `17/17` `NotModelled.JoinSize` sites.

### Entry (Remote Linux W-14B Stage 2 Completion — Waves R7–R8, 2026-12-30)
- **Scope:** Operator Family 3 live cutover (`DerivedScopeOp`, `NestedLoopJoinOp`, live base & derived-outer `IndexedNestedLoopJoinOp`, pipelined/spillable `GraceHashJoinOperator`, `MergeJoinOp`, retiring `17/17` `NotModelled.JoinSize` & `PairBudget`, `SelectCursor.cs` -> `7,957` LOC, `4856aa10`); Operator Family 4 live cutover (`SetOp`, `SubqueryApplyOp`, `CrosstabOp`), honest live `K-PLAN` (zero retroactive shadow compile), `SelectCursor.TryReadCurrentRow`/`ReadBatch` bulk API, monolith retirement (`SelectCursor.cs` -> `1,844` LOC), and deletion of dead `SqlSpecializationPlanner.cs`/`SpecializedSelectExecutor.cs` with `WorkerCoordinator.cs`/`SqlCostModel.cs`/`InstalledPlanDiagnostic.cs` relocated to `Planning/` (`01602d13`).
- **Tooling & Quality:** Single warm `WorkspaceHost` daemon (`pid=75684`, `CalcDb.Sql.slnf`) ran across all 8 waves (`~5.8 h`) with `0` reloads and `1,307 MB` steady-state RSS (`208 ms` `CalcDb.Sql` diag, `1–15 ms` search). Gate 4 caught `7` Blocking + `7` Major + `9` Minor defects across R7–R8 (`17` Blocking + `24` Major across R1–R8 total) — all fixed & regression-tested. Full cross-platform verification: `7,755/7,755` passed (`0` failed, `101` Windows-only skipped) across all `8/8` `net11.0` test projects (`3,222/3,222` `Sql.Tests`, `537/537` sealed SQL replays `0` mismatches, `T-SQL-78..83` green).
- **Follow-ups:** Guard `$env:LOCALAPPDATA` in `tools/process-indicators.ps1` for Linux; pre-restore `CalcDb.Evidence.Tests` & `CalcDb.Corpus.Tests` in `linux-remote-setup.md`; execute Windows COM wiring (`Perf-1/2/4/6/7`, delete `TEMPORARY_W14B_SHIM` `BoundExpression`, run `CalcDb.Com.Tests` + NativeAOT + `1,360` structural compare).
```

### 7.2 Ready-to-Append `docs/work/register.md` Summary Entry

```markdown
- **`w14b/engine-core` (Remote Linux Cross-Platform Core, Waves R1–R8 — Ready for Windows Integration):**
  - **Delivered on `origin/w14b/engine-core` (`bf14742c`..`01602d13`):**
    - Stage 1 (`v1.3.1` portable foundations): `SchemaWriter.cs`, `SqlBinder.cs`, and `BoundExpression.cs` pure splits; Perf-3 (`PageCache.PublishReuse` `C-5`, lock-free `SourceHold`, `RowBinding` `RowEnvelope` `H-1`, 101 `PinLease` conversions); Perf-5 (`GraceHashJoinOp` 64 KiB buffered spill `H-2`); Planning core fixes `C-1`–`C-4` + on-demand spill decoupling (`CreateOnDemand` + `LazySqlTempStore`).
    - Stage 2 (`v1.4.0` `W-14B` unified query engine): Immutable `ExpressionProgram` + re-entrant `ExpressionEvaluator` + `Perf-8` scratch borrow + `ExpressionProgramCache`; live `IPhysicalOperator` cutovers across all 4 operator families (Family 1 Scan/Seek/Covering/Extrema/Filter/Project/ComplexUnnest + `PreparedPlanCache` `H-4`; Family 2 Sort/TopN/HashDistinct/StreamDistinct/HashAggregate/StreamAggregate; Family 3 DerivedScope/NLJ/INLJ incl. `880×10k` derived×PK in `880` seeks/GraceHashJoin/MergeJoin + **`17/17` `NotModelled.JoinSize` retired**; Family 4 SetOp/SubqueryApply/Crosstab); honest live `K-PLAN` telemetry; `SelectCursor.TryReadCurrentRow` / `ReadBatch` bulk API; **`SelectCursor.cs` shrunk `18,449` → `1,844` LOC**; dead `SqlSpecializationPlanner.cs` & `SpecializedSelectExecutor.cs` deleted (`WorkerCoordinator.cs`/`SqlCostModel.cs`/`InstalledPlanDiagnostic.cs` relocated to `Planning/`, `T-SQL-78..83` green).
  - **Verified:** `7,755/7,755` passed (`0` failed, `101` Windows-only skipped) across all `8/8` `net11.0` test suites (`3,222/3,222` `Sql.Tests`, `537/537` sealed SQL replays `206,716` values `0` mismatches); `0` Windows projects or bookkeeping files modified; `0` `NotModelled.JoinSize` in `src/`; `0` `CalcDb.Com.Tests` negative assertions broken.
  - **Open branch (Windows integration):** Merge `w14b/engine-core` on Windows, wire `Perf-6`/`Perf-7`/`ReadBatch`, migrate 12 `CalcDb.Com.Dao` `BoundExpression` sites and delete `TEMPORARY_W14B_SHIM`, complete `Perf-1`/`Perf-2`/`Perf-4` COM items, and run NativeAOT + `CalcDb.Com.Tests` + `1,360` `calls.structural@2` + `CalcDb.Perf` A/B compare (full checklist in `docs/work/w14b-remote-handoff.md`).
```
