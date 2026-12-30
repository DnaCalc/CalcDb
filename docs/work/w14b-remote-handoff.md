# `w14b/engine-core` Remote Linux Execution Handoff

**Branch:** `w14b/engine-core` (branched from `master` at `d60bb6f0`)  
**Environment:** Ubuntu 24.04.5 LTS x64 · 4 vCPUs · 15 GiB RAM · `.NET 11.0.101` · `pwsh 7.7.1` · unified NativeAOT `roscli 0.2.0-dev+c7bc73e`

---

## 1. Completed Wave Summary

| Wave | Commits | Projects | Verification | Gate 4 Result |
|---|---|---|---|---|
| **R1** | `bf14742c` (pure split), `afd54c3a` (Perf-3) | `CalcDb.Catalog` (`SchemaWriter.cs` 7-file split), `CalcDb.Format`, `CalcDb.Storage`, `CalcDb.Isam` | `Format.Tests` pass, `Storage.Tests` `344/344` (`50` Win-only skipped), `Isam.Tests` `1,721/1,721`, `Sql.Tests` `3,161/3,161` (`537/537` sealed SQL replays) | `0` Blocking, `0` Major (`3` Minor; applied 32-bit/`wasm32` `PublishedSerial` atomicity) |
| **R2** | `75d03f08` (`SqlBinder` split), `ec81a856` (`BoundExpression` split), `135ec6a6` (Perf-5) | `CalcDb.Sql`, `CalcDb.Expressions` | `Expressions.Tests` `1,105/1,105`, `Sql.Tests` `3,167/3,167` (`537/537` sealed SQL replays) | `0` Blocking, `0` Major (`4` Minor; applied `ByteLength - recordOffset` overflow defense) |
| **R3** | `340bb5aa` (`Catalog` `PinLease`), `c22bd331` (`Planning/` `C-1`–`C-4` + on-demand spill) | `CalcDb.Catalog`, `CalcDb.Sql` | `Isam.Tests` `1,721/1,721`, `Sql.Tests` `3,176/3,176` (`62/62` `W14`, `537/537` sealed SQL replays) | Pass 1: `2` Blocking, `4` Major, `3` Minor → all fixed + `M-5` fixed on Pass 2 → **`0` Blocking, `0` Major** |
| **R4** | `de470781` | `CalcDb.Expressions` (+ temporary `CS0618` pragmas in `CalcDb.Sql` until R5–R8) | `Expressions.Tests` `1,117/1,117`, `Sql.Tests` `3,176/3,176` (`537/537` sealed SQL replays) | Pass 1: `5` Major fixed (`ReleaseHostFunctions`, `Op.LoadConstant` bytes, `VarFormat*` materialize, cross-arena matcher, NULL `Guid` flag) + `8` regression tests; `[Obsolete("TEMPORARY_W14B_SHIM: ...")]` intentionally retained |
| **R5** | `eb363cd9` (`ExpressionProgramCache`), `b6dce879` (Family 1 + PlanCache) | `CalcDb.Expressions` (`ExpressionProgramCache`), `CalcDb.Sql` (Family 1 live cutover, `RowBatch`/`PullBatch`, `SelectProjectionCoercer`, `PreparedPlanCache` `H-4`/`CompiledQueryTemplate`, `DomainEvaluator` cache) | `Expressions.Tests` `1,121/1,121`, `Sql.Tests` `3,191/3,191` (`77/77` `W14`, `537/537` sealed SQL replays) | Pass 1: `4` Blocking + `4` Major + `3` Minor all fixed (`AllBoundsEnforced`, host-bound non-caching, per-DB `DomainEvaluator` cache, Boolean/Single/Double exact bounds, `EXPR-STAGE` `1/0`, DDL template check, atomic `CachedFamily1PlanEntry`, Decimal overflow) + `7` regression tests |
| **R6** | *(Wave R6 commit)* | `CalcDb.Sql` (`SortOp`, `TopNHeapOperator`, `HashDistinctOp`, `StreamDistinctOp`, `HashAggregateOp`, `StreamAggregateOp`, `SpillableAggregateStore` `O(1)` hash, Family 2 live cutover + `-4,223` LOC deleted from `SelectCursor.cs`) | `Sql.Tests` `3,203/3,203` (`89/89` `W14`, `537/537` sealed SQL replays, `SelectAllocationTests`) | Pass 1: `4` Blocking + `4` Major + `2` Minor all fixed (`slot[68] > 3`, `CoveringTupleRecordCursor`, grouped `TOP k` `ProjectOp` lift, single-col variable-length 510B composite key, `MaterializedFlags` pack/unpack, `DISTINCTROW` guard, composite hash domain, `StreamAggregate` text alignment) + `5` regression tests |

---

## 2. `TEMPORARY_W14B_SHIM` Catalogue (Migrate `CalcDb.Com.*` & Delete on Windows Integration)

> **Windows integration note (`TreatWarningsAsErrors=true`):** `[Obsolete("TEMPORARY_W14B_SHIM: ...")]` deliberately emits `CS0618` as an error on Windows COM callers so every legacy site is surfaced cleanly during Windows integration. Migrate the listed `CalcDb.Com.*` callers to the target replacement API and delete each shim (`rg "TEMPORARY_W14B_SHIM" src/` = `0`).

| Shim Symbol & File | Legacy Caller(s) in `CalcDb.Com.*` | Clean Target Replacement API | Status |
|---|---|---|---|
| `BoundExpression.Bind` / `Compile` / `CompileCalculated` (`src/CalcDb.Expressions/BoundExpression.cs`) | `Database.cs:763-764`, `FieldValidationRuleValidator.cs:102,261,454`, `SelectRecordset.cs:468,3064,3103,3476,3598,3654,4049,4067` (~12 lines) | `ExpressionProgram.Compile` / `Bind` (cached via `ExpressionProgramCache` per `SchemaGeneration`) + per-cursor/per-eval `ExpressionEvaluator` (`Program.CreateEvaluator()`) + `Program.ReleaseHostFunctions()` on teardown | Active shim (Wave R4) |

---

## 3. Windows COM Integration Hooks (Ready for Windows Integration Branch)

- **Wave R3 (`C-4` / `Perf-6`):** `SqlExecutionOptions.CreateOnDemand(budgetBytes, lazyTempStoreFactory)` + `LazySqlTempStore` (`src/CalcDb.Sql/Spill/SqlExecutionBudget.cs`, `SqlTempStore.cs`) are ready for Windows DAO (`DatabaseSql.cs:1602`), ADO (`Ado/Recordset.cs:282`, `Ado/Command.cs:2151`), and ODBC (`OdbcStatementExecution.cs`) wiring without breaking resident `537`-replay tie/spelling paths.
- **Wave R3 (`Perf-3`):** Two remaining `.Pin(` sites in `src/CalcDb.Catalog/Browser/{BrowserCatalogSession,BrowserDatabaseReader}.cs` await `BrowserReadCacheSession.PinLease(...)` in `CalcDb.Storage`.
- **Wave R5 (`Perf-7` / `H-4`):**
  - `ISqlDatabase.PlanCache` (`PreparedPlanCache?`) now accepts a per-database `PreparedPlanCache` instance with `H-4` `Log2(RowCount)` cardinality bucketing and `CompiledQueryTemplate` reuse; wire one `PreparedPlanCache` per `ComDatabaseSession` (`DatabaseSql.cs`, `QueryDefs.cs`, `Ado/Command.cs`, `Ado/Recordset.cs`, `OdbcStatementExecution.cs`) and call `InvalidateSchema()` / `InvalidateTable(name)` on DDL.
  - `ExpressionProgramCache` (`src/CalcDb.Expressions/ExpressionProgramCache.cs`) is ready for `FieldValidationRuleValidator.cs`, `DefaultValue`, and `Database.CompileExpression` (`CalcDb.Com.Dao`), automatically refusing to retain host-bound programs (`BoundHostFunctions.Count > 0`).
  - `SelectCursor.Open(CompiledQueryTemplate, ...)` overloads are available alongside existing `SelectCursor.Open(BoundSelect, ...)` signatures (zero breaking COM changes).

---

## 4. Process Introspection & Improvement Reviews

### Review #1 — After Wave R3 (Stage 1 Complete, 2026-12-30)

- **Elapsed & throughput:** Stage 1 (Waves R1–R3, 7 atomic commits, `~40k+` lines cleanly split with verified 0-diff parity + `Perf-3`, `Perf-5`, `C-1`–`C-4`, 4 new test files) completed in **`~70 min`** wall-clock with **`0` regressions** across `6,346+` portable tests (`537/537` sealed SQL replays).
- **`roscli` / `WorkspaceHost` Linux telemetry:**
  - `roscli daemon.list --slim`: `active=1` (`pid=75684`), uptime `01:10:51`, steady-state RSS **`1,262 MB`** (Workstation GC, `0` daemon reloads across all 3 waves!).
  - Warm `roscli search`: **`1–8 ms`** across `501` live overlay docs (automatic `FileSystemWatcher` pickup of all 17 newly split files).
  - Warm `roscli diag`: **`17 ms – 3.8 s`** per changed file set.
- **Gate 4 finding density & value:**
  - Wave R1: `0` Blocking, `0` Major (`3` Minor — caught 32-bit/`wasm32` `Volatile.Read(ref ulong)` atomicity).
  - Wave R2: `0` Blocking, `0` Major (`4` Minor — caught `recordOffset + totalLen` overflow check).
  - Wave R3: `2` Blocking, `4` Major + `1` Major on pass 2 (`B-1`, `B-2` literal domain + `r-par-1` unindexed barrier + correlated outer column `PureExpr`, `M-1` derived non-identity order, `M-2` `DetachForCache` BSTR scrub, `M-3` positional `?` AST offsets, `M-4` `CreateSubqueryCache`, `M-5` `ExecutedGraceHashJoin` unexecuted guard) — **100% real soundness catches before commit!**
- **`tools/process-indicators.ps1` on Linux:** Failed at line 43 because `$env:LOCALAPPDATA` is Windows-only (expected on Linux; Windows landing ledger does not exist on this remote VM).
- **Concrete workflow improvements applied immediately for Stage 2 (Waves R4–R8):**
  1. **Pre-stage unified diffs for read-only Gate 4 reviewers:** Read-only `calcdb-reviewer` sandboxes only have `view_file` + `send_message`; pre-staging `git diff` into `<artifact>/scratch/wave-r<N>.diff` eliminated the extra Wave R1 round-trip on Waves R2 & R3. Keep doing this for every wave.
  2. **Catch NuGet Roslyn analyzers (`xUnit2031`, `CA1847`, `CA1001`) before full test runs:** `roscli diag` runs compiler diagnostics in `~1.5 s` without NuGet analyzers enforced by `TreatWarningsAsErrors`, causing 2 small build retries in Wave R3. For Stage 2 single-writer waves (R4–R8), include strict analyzer rules in writer briefs (`Assert.Single(seq, pred)`, `Contains('c')`, no owned disposable fields on non-disposable options classes) and run a quick `dotnet build --no-restore -v q` (`~4 s`) before full `dotnet test`.
  3. **Use `roscli setup --no-wait-warmup` if a daemon ever needs restarting:** Initial full-warmup wait took `179.5 s`; overlay searches work immediately once loaded while background semantic warmup completes.

#### Ready-to-Append `docs/work/process-log.md` Entry (Review #1)
```markdown
### Entry (Remote Linux W-14B Stage 1 — Waves R1–R3, 2026-12-30)
- **Scope:** Cross-platform `.NET 11` Linux remote VM (`4 vCPU / 15 GiB`), branch `w14b/engine-core` (`bf14742c`..`c22bd331`): `SchemaWriter.cs`, `SqlBinder.cs`, and `BoundExpression.cs` pure zero-behavior-change splits; Perf-3 (`PageCache.PublishReuse` `C-5`, lock-free `SourceHold`, cached `RowBinding` `RowEnvelope` `H-1`, 101 `.Pin(` -> `.PinLease(` conversions across `Isam`+`Catalog`); Perf-5 (`GraceHashJoinOp` 64 KiB pooled buffered spill `H-2`); and Planning core repairs `C-1`–`C-4` + on-demand spill decoupling.
- **Tooling & Cadence:** Unified NativeAOT `roscli 0.2.0-dev+c7bc73e` backed by one shared `CalcDb.Sql.slnf` `WorkspaceHost` daemon (`1,262 MB` RSS, `0` reloads over `71 min`, `1–8 ms` search, `17 ms–3.8 s` diag). Disjoint-project parallel writers (R1, R2, R3) + pre-staged diff read-only Gate 4 reviews caught `2` Blocking + `5` Major real soundness bugs in Wave R3 before commit.
- **Actions for Stage 2 (Waves R4–R8):** Continue pre-staging unified diffs for Gate 4; add explicit analyzer rules (`xUnit2031`/`CA1847`/`CA1001`) + fast `dotnet build --no-restore -v q` check prior to full `CalcDb.Sql.Tests` runs.
```

---

### Review #2 — After Wave R6 (Stage 2 Halfway: R4–R6 Complete, 2026-12-30)

- **Elapsed & throughput:** Waves R4–R6 (`ExpressionProgram`/`ExpressionEvaluator` + `Perf-8` + `ExpressionProgramCache` + Family 1 live cutover + `PreparedPlanCache` `H-4` + Family 2 live cutover + `-4,223` LOC retired from `SelectCursor.cs`) completed in **`~150 min`** wall-clock with **0 build-retry analyzer failures** after adopting Review #1's fast `dotnet build --no-restore -v q` pre-check!
- **`roscli` / `WorkspaceHost` Linux telemetry:**
  - `roscli daemon.list --slim`: `active=1` (`pid=75684`), uptime **`03:22:36`**, steady-state RSS **`1,322 MB`** (only `+60 MB` growth across 3.3 hours and 30+ new files added across 4 projects; **`0` daemon reloads across all 6 waves!**).
  - Warm `roscli diag`: **`78 ms – 3.95 s`** across `src/CalcDb.Sql` (`65` files); **`1–15 ms`** warm `roscli search`.
- **Gate 4 finding density & ROI (highest value lever in Stage 2):**
  - Wave R4: `5` Major real bugs caught before commit (`ReleaseHostFunctions`, `Op.LoadConstant` bytes, `VarFormat*` materialize, cross-arena matcher, NULL `Guid` flag).
  - Wave R5: `4` Blocking + `4` Major caught before commit (`CoveringIndexScanOp` `AllBoundsEnforced`, host-bound non-caching, per-DB `DomainEvaluator` cache & semicolon ACE 3075, Boolean/Single/Double exact narrowing, `EXPR-STAGE` `1/0`, DDL template validation, atomic `CachedFamily1PlanEntry`).
  - Wave R6: `4` Blocking + `4` Major caught before commit (`SpillableAggregateStore` `slot[68] > 3` for `SpellingAmbiguous`, `CoveringTupleRecordCursor` for covering-index `Aggregate`/`Sort`/`TopN`, grouped `TOP k` `ProjectOp` lifting, single-column 510-byte composite key, `MaterializedFlags` pack/unpack, `DISTINCTROW` guard, composite hash domain, `StreamAggregate` text alignment).
- **Concrete workflow improvements applied for Waves R7–R8:**
  1. **Keep Gate 4 on every wave with pre-staged diffs + full new-file lists:** Every single Stage 2 wave caught 4–5 real soundness bugs that unit tests alone did not hit.
  2. **Note on idle subagent reclamation:** Long Gate 4 reviews can cause the preceding writer subagent to unload (`recipient not found` on `send_message`); launching a fresh `calcdb-writer` fix pass against the same warm `CalcDb.Sql.slnf` daemon incurs zero workspace reload (`175 ms` diag) and finished all 10 Wave R6 fixes in ~14 minutes.
  3. **Targeted `SelectCursor.cs` shrinking discipline for R7–R8:** `SelectCursor.cs` dropped from `18,449` → `14,226` LOC in Wave R6 (`-4,223` LOC). Wave R7 must retire ALL procedural 2-table/multi-table join code (`~4,000–5,000` LOC) and `17/17` `NotModelled.JoinSize` sites immediately, and Wave R8 must retire `UNION`/`Subquery`/`Crosstab` + extract `SelectOpenValidator` + delete `SqlSpecializationPlanner.cs` & `SpecializedSelectExecutor.cs` so `SelectCursor.cs` lands cleanly at `≤ 3,000` LOC.

#### Ready-to-Append `docs/work/process-log.md` Entry (Review #2)
```markdown
### Entry (Remote Linux W-14B Stage 2 Part 1 — Waves R4–R6, 2026-12-30)
- **Scope:** Immutable `ExpressionProgram` + re-entrant `ExpressionEvaluator` + `ColumnSemanticFlags` + `Perf-8` scratch borrow (`de470781`), `ExpressionProgramCache` + Family 1 live cutover + `PreparedPlanCache` `H-4`/`CompiledQueryTemplate` + per-DB `DomainEvaluator` cache (`eb363cd9`, `b6dce879`), and Family 2 live cutover (`SortOp`, `TopNHeapOperator`, `HashDistinctOp`, `StreamDistinctOp`, `HashAggregateOp`, `StreamAggregateOp`, `SpillableAggregateStore` `O(1)` hash) retiring `-4,223` LOC from `SelectCursor.cs` (`18,449` -> `14,226`).
- **Tooling & Quality:** Review #1's fast `dotnet build --no-restore -v q` rule dropped analyzer build-retry failures to `0` across R4–R6. Single warm `CalcDb.Sql.slnf` `WorkspaceHost` daemon held `1,322 MB` RSS with `0` reloads over `3h 22m`. Gate 4 reviews caught `8` Blocking + `13` Major real correctness defects across R4–R6 before commit; all fixed with regression tests (`3,203/3,203` `Sql.Tests`, `537/537` sealed SQL replays, `0` regressions).
- **Actions for R7–R8:** Enforce immediate procedural join/setop/subquery/crosstab retirement in `SelectCursor.cs` to reach `<= 3,000` LOC cleanly in R8 while retiring `17/17` `NotModelled.JoinSize` sites.
```

