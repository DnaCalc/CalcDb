# `W-14` Unified Modern Cost-Based Query Planner — Remote Session Brief (`v1.3.0`)

**Target repository:** `github.com/DnaCalc/CalcDb` (`master`, starting after `v1.2.2` / `d7853d6d`)
**Design authority:** *The Book of CalcDb* **v1.3** (`RC-66`) — read [docs/book/I-11-sql.md](../book/I-11-sql.md), [docs/book/II-11-sql.md](../book/II-11-sql.md) (especially §§3, 17–21, 31–34), and [docs/work/v1.3.0-ideas.md](v1.3.0-ideas.md) alongside [README.md](../../README.md) and [AGENTS.md](../../AGENTS.md).

---

## 1. Mission & Context

`CalcDb v1.2.2` shipped with:
- Full Book `v1.3` already authored and mechanically verified (`docs/book/`, `book-manifest.v1.3.json`, `RC-65` & `RC-66`).
- `CalcDbLargeFile` / `LargeFile` naming unified (`RC-65`).
- Wave 219A (`a25a2907`) already lifting all `NotModelled.RowOrder` and `NotModelled.DynasetOrder.*` throw sites under Book `v1.3` `RC-66` (`SemanticContract`) while preserving every recorded ACE exact-order path (`0` regressions on `537` sealed SQL replay records and `1,360` core structural comparisons).

**`W-14` is the sole remaining work package for `CalcDb v1.3.0`.** It is **100% portable C#** (zero Windows COM, zero ACE oracle runs, zero file-format changes) and can be built, tested, and verified completely on Linux `.NET 11`.

### Problem to Solve (`One of Everything`)
Today, SQL execution is split across three disconnected implementations under `src/CalcDb.Sql/`:
1. **`SelectCursor.cs` (~16.9k lines) + `CompositeIndexSeek.cs` (~1.5k lines):** Executes 100% of live queries across DAO, ADO, OLE DB, and ODBC by layering procedural fast paths over nested-loop execution directly on syntax-shaped `BoundSelect`.
2. **`src/CalcDb.Sql/Specialization/` (~5k lines):** Implements Book `II-11 §§31–34` (`SqlSpecializationPlanner`, `SqlCostModel`, `InstalledPlanDiagnostic`, `WorkerCoordinator`, `SpecializedSelectExecutor`), but has zero live callers outside `MeasuredSpecializationTests.cs`.
3. **`src/CalcDb.Sql/Spill/` (~7.7k lines):** Implements portable `ExternalMergeSort`, `SpillableAggregateStore`, `SpillableHashDistinct`, `RelationalHash`, `TempRecordCodec`, `ISqlTempStore`, and `SqlExecutionBudget`, but live hash joins still hit `PairBudget` / memory ceilings instead of spilling cleanly to `ISqlTempStore`.

**Goal:** Unify all three subsystems into **one** portable, cost-based query planner and physical-operator pipeline under `src/CalcDb.Sql/Planning/` serving all callers identically on Windows x64, Linux x64, and `wasm32`, via a strangler-fig migration that retires duplicated ad-hoc fast paths from `SelectCursor.cs` and `Specialization/` without breaking any of the `3,110+` SQL tests or `537` sealed oracle replay suites.

---

## 2. Remote / Linux Environment Setup & Commands

This session runs standalone on Linux (or a single remote checkout without the Windows sibling worktrees `CalcDb-w1`/`CalcDb-w2`/`CalcDb-check`, without ACE, and without `landing-check.ps1` `-Land`):

1. **Branch discipline:** Work on a clean feature branch created from `master` (e.g., `w14/query-planner`, or sequential phase commits on that branch). **Never** rewrite or force-push `master`. Push your feature branch so the Windows integration machine can run NativeAOT Checkpoint #71 and `calcdb-oracle compare-set` before merging to `master`.
2. **SDK prerequisite (`.NET 11`):** Check `dotnet --version`. [global.json](../../global.json) requires `.NET 11.0.100` (`rollForward: latestFeature`). If `.NET 11` is not preinstalled in the container, install it into `$HOME/.dotnet` via Microsoft's official `dotnet-install.sh --channel 11.0` and prepend `$HOME/.dotnet` to `PATH`.
3. **C# navigation, edits, and live diagnostics (`roslynskills` MCP):**
   - Check whether the `roslynskills` MCP server is available in this remote session (see `AGENTS.md` for exact inline tool call shapes).
   - When available, treat `roslynskills` MCP as your primary C# tool: pass **`workspace_path: "<repo-root>/CalcDb.Sql.slnf"`** for fast, low-memory inner-loop indexing (`roslyn_search`, `roslyn_member`, `roslyn_context`, `roslyn_nav_*`, `roslyn_diag_snapshot`), and use **`roslyn_edit_transaction`** (`format: true`, `abort_on_new_errors: true`, `include_diagnostics: true`) for single-round-trip verified edits without waiting for MSBuild. Use `<repo-root>/CalcDb.slnx` when auditing cross-project callers in `CalcDb.Com.*`. Stop the daemon (`roslyn_run` `daemon.stop` + verify `daemon.list`) when finishing.
   - If `roslynskills` MCP is not available in the remote container (or encounters a Linux-specific issue), fall back cleanly to `rg`/`read_file`/`edit_file` + `dotnet test`, and note the exact behaviour/error in your handback report.
4. **Inner-loop fast build & tests (SQL-focused):**
   ```bash
   dotnet test CalcDb.Sql.slnf --verbosity minimal
   ```
   (Or targeted filters such as `dotnet test tests/CalcDb.Sql.Tests/CalcDb.Sql.Tests.csproj --filter "FullyQualifiedName~W14|FullyQualifiedName~SelectReplayTests"`.)
5. **Full portable Linux verification (all 8 portable test suites — must be 100% green at every phase exit):**
   - `tests/CalcDb.Values.Tests/CalcDb.Values.Tests.csproj`
   - `tests/CalcDb.Format.Tests/CalcDb.Format.Tests.csproj`
   - `tests/CalcDb.Storage.Tests/CalcDb.Storage.Tests.csproj`
   - `tests/CalcDb.Expressions.Tests/CalcDb.Expressions.Tests.csproj`
   - `tests/CalcDb.Isam.Tests/CalcDb.Isam.Tests.csproj`
   - `tests/CalcDb.Sql.Tests/CalcDb.Sql.Tests.csproj`
   - `tests/CalcDb.Evidence.Tests/CalcDb.Evidence.Tests.csproj`
   - `tests/CalcDb.Corpus.Tests/CalcDb.Corpus.Tests.csproj`
   *(Skip Windows-only `CalcDb.Com.Tests` and `CalcDb.Com` NativeAOT on Linux — they will be verified on Windows during integration.)*
6. **Bookkeeping files:** Do **not** edit `docs/work/register.md`, `qualified.md`, `compare-baseline*.tsv`, or `process-log.md` on the feature branch — include your proposed bookkeeping summary in your final report instead (per `AGENTS.md`).

---

## 3. Core Architectural Invariants (Non-Negotiable)

1. **`SemanticContract` (4 dimensions, attached to every logical & physical node):**
   - **`OrderRequirement`:** `ExactStorageOrder` · `ExactIndexOrder(index)` · `ExplicitOrderBy(keys)` · `AnyOrder`.
     - Explicit `ORDER BY` guarantees exact key order and Access/ACE collation & Null placement; tie-breaking within equal keys is planner-chosen.
     - Order-sensitive aggregates (`First`, `Last`, `Sum(Double)` per `F-115` `[2^53, 1, -2^53]` serial fold rule) carry explicit input-order obligations and block order-changing rewrites unless proved invariant.
     - `TOP N` (`SELECT TOP N ... ORDER BY ...`) **always preserves Access `WITH TIES` semantics** (emitting the full tie group at the cutoff).
   - **`EffectClass`:** `PureTotal` · `PureFallible` · `Volatile` · `HostCallback`.
     - Only `PureTotal` predicates push across joins, derived tables, and `UNION` arms.
     - `PureFallible` predicates (`1/x`, `CInt(s)`, `DateValue(s)`) preserve ACE error-evaluation order (`r-par-1/err-where-evaluation-order`).
     - `Volatile` / `HostCallback` (`Rnd()`, `Now()`, domain functions, VBA UDFs) stay pinned at their bound scope and multiplicity.
   - **`ProvenanceRequirement`:** `None` · `BaseRowIds(tableSlots)`.
     - Updatable `Dynaset` and `DISTINCTROW` require `BaseRowIds`; read-only `Snapshot`, `ForwardOnly`, `GROUP BY`, `DISTINCT`, and ungrouped aggregates carry `None` (unlocking covering index scans and index-only extrema).
   - **`NullSafety`:** Explicit `IsNullRejecting(sourceSlot)` proof before reducing `LEFT`/`RIGHT JOIN` to `INNER JOIN` or pushing filters through outer joins (excluding `IS NULL`, `Nz(...)`, `IIf(IsNull(...), ...)`).
2. **Preserve all 537 sealed SQL replay records (`0` mismatches):**
   - `SelectReplayTests` in `CalcDb.Sql.Tests` replays `33,655+` actions and `206,716+` values across `537` sealed ACE 16 records. Keep **0 mismatches** at every phase!
   - Never hard-code fixture names, probe row counts, or magic column widths.
3. **Critical Access/Jet correctness traps:**
   - **Never walk an `IgnoreNulls` index for full-table enumeration or nullable predicates** (it omits `NULL`-key rows).
   - **Never reconstruct lossy encoded Text keys from a covering index scan** unless verified lossless for the column type/collation (integer/currency/date/boolean/GUID fixed keys are safe; Jet text index keys fold case/accents/trailing spaces and truncate at 510 bytes!).
   - **3VL `NOT IN` Null awareness (`T-SQL-28`):** Never unnest `x NOT IN (SELECT y ...)` to a naive anti-join without handling `y IS NULL` (which causes `NOT IN` to yield `UNKNOWN`/empty).
   - **Synchronous commit (`II-08`) & zero-mutation stats (`II-11 §33`):** `CatalogStatisticsProvider` is strictly read-only and advisory (never mutates file pages and never authoritative for scan termination).
   - **No proprietary SQL syntax (`II-11 §32`):** Keep `K-PLAN` diagnostics strictly on the .NET API (`InstalledPlanDiagnostic`) and optional `calcdb-oracle explain` CLI — never add `EXPLAIN` or hints to `SqlSyntax.cs`.
   - **Do not break `CalcDb.Com.*` compile surface:** Keep existing public/internal signatures consumed by `CalcDb.Com.Dao`, `CalcDb.Com.Ado`, `CalcDb.Com.Core`, and `CalcDb.Com` (OLE DB / ODBC) compatible — check with `rg` before changing any public/internal member of `BoundSelect`, `SelectCursor`, or `SqlBinder`!

---

## 4. Four-Phase Execution Roadmap

Commit after each phase once all portable tests (and a self-review pass checking invariants, edge cases, and diff cleanliness) are 100% green:

### Phase 1 — `W-14/logical-ir-and-stats`
- **Deliverables (`src/CalcDb.Sql/Planning/`):**
  1. `SemanticContract.cs`: `OrderRequirement`, `EffectClass`, `ProvenanceRequirement`, `NullSafety` (`IsNullRejecting`), and `SemanticContractClassifier` over `BoundSelect` / `BoundExpression`.
  2. `LogicalPlan.cs` & `LogicalPlanBuilder.cs`: Immutable logical operator tree (`LogicalScan`, `LogicalFilter`, `LogicalProject`, `LogicalJoin` [`Inner|Left|Right|Semi|Anti|Cross`], `LogicalAggregate`, `LogicalDistinct`, `LogicalSort`, `LogicalTop`, `LogicalSetOp`, `LogicalSubqueryApply`, `LogicalCrosstab`, `LogicalValues`) with lossless lowering from `BoundSelect` and deterministic structural `FormatPlan()` string output.
  3. `LogicalOptimizer.cs`: Bounded fixpoint passes recording `RewriteDecision` entries:
     - CNF splitting & `PureTotal` constant folding
     - Equivalence classes & transitive predicate generation (type-safe Access comparison domains)
     - `NullSafety`-proved `LEFT`/`RIGHT -> INNER` join reduction & `PureTotal` filter pushdown across inner joins, derived tables, and `UNION` arms
     - Column/projection pruning respecting `ProvenanceRequirement` and `EffectClass`
     - `EXISTS`/`NOT EXISTS`/`IN`/`NOT IN` & grouped scalar subquery unnesting (strictly guarded by 3VL Null-awareness, cardinality, and `EffectClass`)
  4. `CatalogStatisticsProvider.cs`: Zero-mutation stats reader (`TableDef.RowCount`, index `UniqueEntryCount`, B-tree height/leaf estimates, row width), selectivity estimator, and `(FileIdentity, TableDefPage, SchemaGeneration)` invalidation key (unifying `DisposableTableStatistics`).
- **Exit gate:** Shadow-plan verification test (`W14LogicalIrAndStatsTests.cs`) lowering and optimizing all `BoundSelect` shapes across `CalcDb.Sql.Tests` with zero crashes, full contract-preservation unit tests, and 100% green portable suites.

### Phase 2 — `W-14/access-paths-and-index-extrema`
- **Deliverables (`src/CalcDb.Sql/Planning/` + `SelectCursor.cs` seam):**
  1. Unified `PhysicalPlan.cs` & `IPhysicalOperator.cs` (scalar pull executor with `PlanExecutionTracker` instrumentation and `SqlExecutionBudget` / `ISqlTempStore` plumbing).
  2. Cost-based `AccessPathSelector.cs` (reusing/extending `SqlCostModel`): compares `TableScanOp`, `IndexSeekOp` (unifying `CompositeIndexSeek`), `MultiIndexSeekOp` (`IN`/`OR` deduplicated by `RowId`), `CoveringIndexScanOp` (strictly non-lossy keys only when `ProvenanceRequirement.None`), and `IndexOnlyExtremaOp` (`MIN`/`MAX`/`COUNT(*)`).
  3. `SortElimination` (skipping trailing `Sort` when child physical `OrderProperty` satisfies `OrderRequirement`) and tie-preserving `TopNHeapOp` (`O(N log k)` max-heap retaining the full Access cutoff tie group `T-SQL-35`, spilling via `ExternalMergeSort` when tie group exceeds memory budget).
  4. Route eligible single-table `SelectCursor` queries through the unified physical planner/executor.
- **Exit gate:** `W14AccessPathsAndExtremaTests.cs` (covering `T-SQL-13..18`, `T-SQL-35..37`, lossy-Text-key non-covering guard, `IgnoreNulls` guard, `TOP N` WITH TIES heap + spill, and cost-model monotonicity) + 100% green portable suites (`0` `SelectReplayTests` mismatches).

### Phase 3 — `W-14/dpccp-join-and-spillable-hash`
- **Deliverables (`src/CalcDb.Sql/Planning/` + `src/CalcDb.Sql/Spill/`):**
  1. `DpccpJoinEnumerator.cs`: Connected-subgraph `DPccp` join-order enumerator for `<= 10` connected inner-join relations with deterministic greedy minimum-cost fallback for `> 10`, respecting outer-join syntactic barriers (unless reduced to inner by `NullSafety`) and evaluating `IndexedNestedLoopJoinOp`, `GraceHashJoinOp`, `MergeJoinOp` (when both inputs provide matching index order), and `NestedLoopJoinOp` fallback.
  2. `GraceHashJoinOp.cs`: General compound-key spillable hash join supporting `INNER`, `LEFT`, `RIGHT`, `SEMI`, and `ANTI` joins, full Access scalar key equivalence (`RelationalHash` + `SqlValueComparer` collision check, respecting database collation), and partitioned Grace-Hash spill through `ISqlTempStore` + `SqlExecutionBudget` — eliminating `HashJoinMemoryLimit` / unnecessary `NotModelled.JoinSize` failures on large equi-joins (including 64 GiB Large-File Mode datasets).
  3. Route multi-table joins and unnested subqueries (`EXISTS`/`NOT EXISTS`/`IN`/`NOT IN`/scalar) through the unified physical executor.
- **Exit gate:** `W14DpccpAndSpillableHashTests.cs` (star/snowflake 3–10 table joins, compound-key `INNER`/`LEFT`/`RIGHT`/`SEMI`/`ANTI` Grace-Hash in-memory + forced-budget spill, 3VL `NOT IN` Null cases, correlated subquery unnesting, and `Sum(Double)` / `First`/`Last` order-preservation tests) + 100% green portable suites (`0` `SelectReplayTests` mismatches).

### Phase 4 — `W-14/plan-cache-kplan-and-cleanup`
- **Deliverables (`src/CalcDb.Sql/Planning/`, `SelectCursor.cs`, `Specialization/`, optional `CalcDb.Oracle.Runner` CLI):**
  1. `PreparedPlanCache.cs`: Bounded LRU cache of immutable `InstalledPlanTemplate` keyed by `(NormalizedSql/QueryDefId, SchemaGeneration, WildcardMode, SessionLocale, CursorKind, WorkloadFamily)`, cleanly invalidated on schema/DDL changes.
  2. Wire live `InstalledPlanDiagnostic` (`SchemaVersion = 1`, `K-PLAN` metadata including `LogicalRewrites`, chosen physical operators, estimated vs. actual rows/spills via `PlanExecutionTracker`) into live `SelectCursor` execution (accessible via .NET API on `SelectCursor` / `Database` and optional `calcdb-oracle explain` CLI verb — zero proprietary SQL syntax).
  3. **Strangler-fig cleanup:** Retire superseded ad-hoc fast paths from `SelectCursor.cs` and dead duplicated scaffolding in `src/CalcDb.Sql/Specialization/` (repointing `MeasuredSpecializationTests.cs` to the single unified planner/cost-model/diagnostic path so there is truly **one of everything**).
- **Exit gate:** `W14PlanCacheAndKPlanTests.cs` (`T-SQL-82`, `T-SQL-83`, cache hit/invalidation across `ALTER TABLE`/`CREATE INDEX`, `K-PLAN` live diagnostic verification), clean diff audit confirming zero broken `CalcDb.Com.*` references (`rg`), and **100% green across all 8 portable Linux test suites** (`0` failures, `0` `SelectReplayTests` mismatches).

---

## 5. Handoff Back to Windows Integration

When all 4 phases are complete on your feature branch and pushed to `origin`:
1. Confirm `git status` is clean, all commits have clear `W-14 / RC-66:` messages, and all 8 portable Linux test suites pass 100%.
2. Provide a concise completion report listing:
   - Branch name & per-phase commit SHAs
   - Summary of unified architecture, retired ad-hoc paths, and net line delta in `SelectCursor.cs` / `Specialization/`
   - Exact test counts across all 8 portable suites (including `SelectReplayTests` matched/mismatched)
   - Any `CalcDb.Com.*` signature touches or new tests to verify on Windows NativeAOT Checkpoint #71
   - **`roslynskills` MCP on Linux report:** whether `roslynskills` MCP was available, whether `WorkspaceHost` loaded `CalcDb.Sql.slnf` cleanly on Linux `.NET 11`, call usage/responsiveness, and any Linux-specific issues observed
   - Proposed `docs/work/register.md` row(s)
