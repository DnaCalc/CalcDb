# CalcDb `v1.4.2` Cross-Platform Remote Handoff (`v142/cross-platform-core`)

> **Branch:** `v142/cross-platform-core` (branched from `origin/master` `528139f0`, `v1.4.1`)
> **Environment:** Linux `.NET 11.0.101`, `pwsh 7.7.1`, `roscli 0.2.0-dev+c0d5aad` (`CalcDb.Sql.slnf` warm ReadyToRun `WorkspaceHost` daemon)
> **Scope Discipline:** Strictly cross-platform (`net11.0`) engine & test projects only (`CalcDb.Isam`, `CalcDb.Catalog`, `CalcDb.Values`, `CalcDb.Expressions`, `CalcDb.Sql`, and their unit test projects). **Zero** edits to `CalcDb.Com.*`, `CalcDb.Perf*`, `CalcDb.Benchmarks*`, `CalcDb.Oracle.Worker`, `docs/work/register.md`, `docs/work/process-log.md`, or `docs/work/qualified.md`. **Zero** new `[Trait("Category", "AcceptedDifference")]` entries.
> **Companion Tooling (`DNAKode/RoslynSkills` `origin/main`):** `c0d5aad` (MCP server parity with unified NativeAOT `roscli`: `--format slim|compact|json`, `--slim`, `--no-structured-content`, `ROSCLI_FORMAT`, per-call string `format`, `CliApplication.ResolveCommandAlias`, `daemon.stop { all: true }`, outer non-Git CWD daemon discovery; `167/167` `RoslynSkills.Cli.Tests` passed).

---

## 1. Wave Summary (5 Clean Commits Ahead of `origin/master` `528139f0`)

| Wave / Track | Commit | Owned Projects | Sealed Oracle Evidence | Deliverables & Key Findings | Gate 4 Yield |
| --- | --- | --- | --- | --- | --- |
| **R1-A (`gqv4`)** | `c08b738a` | `CalcDb.Isam`, `CalcDb.Isam.Tests` | Live field bug `gqv4` (`W-05/growth-structural-closure`, `A-04`) | Two-tier prefix policy in `RowWriter.TryPickLeafSplit` (Tier 1 key-only cap `LeafTrailerBytes = 4`, Tier 2 full `CommonPrefixLength` up to `min(len)-1`), general `2..K`-leaf split (`TryPartitionLeafEntries`, `SplitRootMulti`, `SplitLeafMulti` re-resolving via `FindPathToIndexPage`), full `A-04` Large-File Mode `RowId` suffix audit (verified up to `64 GiB` page `0x00FF_FFFF` & exact 1,802-entry 11B-prefix leaf `353,649`), `27` new tests (`Wave226Gqv4LeafSplitTests`). | `0B / 0M / 3m` |
| **R1-B (`M2-core`)** | `98274eb1` | `CalcDb.Sql`, `CalcDb.Sql.Tests` | `evidence/r-q126-order-agg-union/` (12 records) | Complete cross-type `RelationalOrder`/`RelationalHash` Decimal order & hash congruence; mixed `IIf`/`Switch` static unification across `ORDER BY`/`GROUP BY`/`DISTINCT`/`PIVOT`/`DomainEvaluator`; exact `ColumnSemanticFlags.Guid`; unified mixed-VT aggregate coercion (`MinEmptyText` `""` -> `Null` in both `MIN` and `MAX`, `MinMaxSpelling` first-seen spelling, `TDec38` non-null reads); full `UNION`/`UNION ALL` type/Decimal rescaling (`3761` overflow, 4-digit Currency) + row-failure delivery (`Snapshot`/`Dynaset`/`ForwardOnly`, `MovePrevious` skip, `GetRows(N)` good prefix); zero-decode, 0-byte-alloc **`SelectCursor.TryStandCurrentRowId`** (incl. `CoveringIndexScanOp`); `12` new tests (`Wave225BOrderAggUnionAndStandRowIdTests`). | `3B / 5M / 2m` (all 10 fixed) |
| **R2-B (`M5` Values/Expr)** | `6488be2b` | `CalcDb.Values`, `CalcDb.Expressions`, `CalcDb.Values.Tests`, `CalcDb.Expressions.Tests` | `evidence/r-q129-expr-funcs/` (14 records) | Unified `VarType`/`TypeName`/`IsDate`/`IsNumeric` tags (incl. `DATETIME2` `3071` on non-Null); `InStr`/`InStrRev`/`InStrB`/`Replace` bounds (`compare = 3, 4`, `InStrB` compare-Null precedence); 5-context function & parameter-marker availability (`Cos`/`Tan`, 2-arg `CDec`, `Input`, `GenGUID -> 3313`, `FunctionAvailability.Unknown -> 3388` in `ValidationRule`/`DefaultValue`, `3072` in `Find`, `3085` in `Query`, `3859` in `Calculated`); host-clock defaults on `Binary`/`Ole`/`DateTime2` + new 5-arg `ExpressionRuleBinder.BindDefault(..., out bindFailure)` surfacing ACE `13`; clean `FindFirst("CLng = ?")` refusal (avoiding ACE `0xC0000005` crash); retired `StoredDecimalArithmetic`, `BigIntWithDecimal`, `DateAgainstText`, `DateTruthValue`, `TextTruthValue`, `NullArgument`; completed `BooleanComparison` origin matrix; new `RQ129ScalarCoercionsAndDecimalTests` & `RQ129ExprAndScalarGatesTests`. | `2B / 1M / 3m` (all 6 fixed; #3 in R2-A) |
| **R2-A (`M1` + `M5` SQL)** | `31be6511` | `CalcDb.Sql`, `CalcDb.Sql.Tests` | `evidence/r-q125-sql-clauses/` (14 records) + `r-q129` SQL/Domain | Recursive `CollectNullExtendedSlots` join-tree binder (ACE `3296` on all 9 invalid parenthesized join trees); parenthesized outer-join preserved-side `ON` pre-filter & `WHERE` -> ACE `3072` (incl. joined `UPDATE`/`DELETE`); general `GROUP BY` expressions; `HAVING` without `GROUP BY` via dedicated `BoundSelect.HavingPreFilter` (keeping `CompositeIndexSeek`, `FilterOp`, `LogicalPlanBuilder`, and parameter-only `HAVING` exact); positional `ORDER BY N` (`UNION 1.5 -> 3351`); general `@@IDENTITY` detection; action subqueries (`3067`/`3073`) & joined/derived `UPDATE`/`DELETE` (`LEFT JOIN` NULL-extended `DELETE SPk.*` `RecordsAffected=1`, `0` deleted); complete `DomainEvaluator` (`DFirst`/`DLast`/`DStDev`/`DStDevP`/`DVar`/`DVarP`); `SqlBinder` `@/:`/`?` `ParameterMarker` guards across `UNION`/subqueries/derived/`PARAMETERS [@p]`; exact `StoredDecimal` SQL `Precision`/`Scale`; `[SELECT ...].` & `db.table` syntax; `WaveM1M5SqlClausesAndDomainTests`. | `1B / 2M / 4m` (all 7 fixed) |
| **R3 (`M4-targeted` DDL)** | `2774d5d4` | `CalcDb.Catalog`, `CalcDb.Sql`, `CalcDb.Isam.Tests`, `CalcDb.Sql.Tests` | `evidence/r-q128-ddl-targeted/` (16 records, full `keep: true` catalog pages) | 1–3 col `UNIQUE` (`Long`/`Text`/`DateTime`/`Currency`/`Double`/`Guid`, named & unnamed `Index_<8HEX>_<4HEX>_<4HEX>`, after PK & standalone, `CREATE TABLE`/`ALTER TABLE ADD CONSTRAINT`/`ADD UNIQUE`/`CREATE UNIQUE INDEX`, physical aliasing `UIX_CP_T123 -> UQ_CP_T123`, consecutive `3022` exhausted-extent rollback); 1–3 col `FOREIGN KEY` referencing PK & non-PK `UNIQUE`, composite 2/3-col, self-ref, ADO `ON UPDATE CASCADE` (`256`, incl. standalone), `ON DELETE CASCADE` (`4096`), combined (`4352`) on 1–2 cols, DAO `CASCADE` -> `3289` (`0` B), orphan child rows -> `3379` with post-publish `MSysObjects`/`MSysACEs` close-count buffering & `PendingRolledBackPages` flush; fixed `ParentRelationshipIndexName` for logical IDs `16..31` to ACE's little-endian base-16 letter encoding (`.rAB..rPB`); uniform `DROP CONSTRAINT` (FK/UNIQUE/PK/CHECK) & cross-route `SchemaWriter` DAO API parity verified byte-for-byte outside `CatalogDate` across all 14 mutating ACCDB & MDB records (intermediate + closed snapshots, Page 0 `0xE02`, Page 1 bitmap, catalog counts) in `WaveR3TargetedDdlTests` (`19` tests); synced retired `NotWritten` assertions in `SchemaWriterTests.cs` & 10 SQL DDL test files while preserving adjacent unrecorded boundaries. | `1B / 2M / 2m` (all 5 fixed) |

---

## 2. Full Cross-Platform `.NET 11` Verification Matrix

Executed sequentially after commit `2774d5d4` with `--no-restore`:

| Project / Suite | Passed | Failed | Skipped (Win-only) | Total | Duration |
| --- | ---: | ---: | ---: | ---: | ---: |
| `CalcDb.Storage.Linux` (`dotnet build`) | — | 0 errors / 0 warnings | — | — | 5.09 s |
| `CalcDb.Values.Tests` | 312 | 0 | 26 | 338 | 1 s |
| `CalcDb.Format.Tests` | 377 | 0 | 0 | 377 | 1 m 9 s |
| `CalcDb.Storage.Tests` | 344 | 0 | 50 | 394 | 17 s |
| `CalcDb.Isam.Tests` | 1,748 | 0 | 0 | 1,748 | 52 s |
| `CalcDb.Expressions.Tests` | 1,121 | 0 | 0 | 1,121 | 1 s |
| `CalcDb.Evidence.Tests` | 216 | 0 | 17 | 233 | 13 s |
| `CalcDb.Corpus.Tests` | 445 | 0 | 8 | 453 | 43 s |
| `CalcDb.Sql.Tests` (incl. `537/537` sealed SQL replays, `206,716` values) | 3,269 | 0 | 0 | 3,269 | 2 m 5 s |
| **Total (`8/8` portable suites)** | **7,832** | **0** | **101** | **7,933** | **~5 m 21 s** |

- **Scope Audit (`git diff --name-only origin/master..HEAD`):** `100%` engine & portable test files (`6,927` engine / `6,444` tests; `0` Windows projects; `0` bookkeeping files).
- **Honesty Audit:** `AcceptedDifference` tests/corpus rules unchanged (`5; 1`; `0` additions); `537/537` sealed SQL replays `0` mismatches; all 14 mutating `r-q128-ddl-targeted` ACCDB & MDB replays `0` `NativeImageComparison` findings.

---

## 3. Retired & Narrowed `NotModelled.*` Tags + `tests/CalcDb.Com.Tests/` Pre-Grep

### 3.1 Fully Retired Tags (`0` remaining sites in `src/CalcDb.{Catalog,Isam,Values,Expressions,Sql}`)
- `NotModelled.MinEmptyText` (R1-B)
- `NotModelled.MinMaxSpelling` (R1-B)
- `NotModelled.UnionAllRowFailure` (R1-B)
- `NotModelled.JoinNesting` (R2-A)
- `NotModelled.OuterJoinPreservedSideOnPredicate` (R2-A)
- `NotModelled.JoinedAction` (R2-A)
- `NotModelled.NullExtendedDeleteTarget` (R2-A)
- `NotModelled.GroupByExpression` (R2-A)
- `NotModelled.DomainFunction` / `NotModelled.DomainStatCurrencyDecimal` (R2-A)
- `NotModelled.StoredDecimalArithmetic` (R2-B)
- `NotModelled.BigIntWithDecimal` (R2-B)
- `NotModelled.DateAgainstText` (R2-B)
- `NotModelled.DateTruthValue` (R2-B)
- `NotModelled.TextTruthValue` (R2-B)
- `NotModelled.InStrStartBound` (R2-B)
- `NotModelled.ReplaceCount` (R2-B)
- `NotModelled.ExtendedDateTimeIsNumeric` (R2-B)
- `NotModelled.CalculatedColumnFunction` (R2-B)
- `NotModelled.NullArgument` (R2-B)
- `NotModelled.VarTypeTag.*` (R2-B)

### 3.2 Narrowed Tags (Probed `r-q125`/`r-q126`/`r-q128`/`r-q129` Shapes Admitted; Unprobed Neighbours Retained)
- `NotModelled.MixedOrderTypes` (`24` remaining), `NotModelled.AggregateArgumentType` (`8`), `NotModelled.UnionType` (`3`), `NotModelled.UnionConversion` (`4`)
- `NotModelled.HavingField` (`1`), `NotModelled.OrderByNumber`, `NotModelled.ParameterMarker` (`3`), `NotModelled.Subquery`
- `NotModelled.BooleanComparison` (`2`), `NotModelled.Function`, `NotModelled.DefaultHostFunction`, `NotModelled.ExtendedDateTimeClockDefault`, `NotModelled.FieldType`
- `NotModelled.DdlUniqueConstraint` (`12`), `NotModelled.DdlUnnamedConstraint` (`3`), `NotModelled.DdlForeignKey` (`27`), `NotModelled.DdlForeignKeyAction` (`5`), `NotModelled.DdlAlterTable` (`32`), `NotModelled.DdlIndexKeyType`, `NotModelled.DdlIndexShape`

### 3.3 Exact `tests/CalcDb.Com.Tests/` Negative Assertions to Inspect / Sync on Windows Integration
Pre-grepped across `tests/CalcDb.Com.Tests/` against the tags above:

| File & Line(s) | Current Assertion / Comment | Likely Integration Action |
| --- | --- | --- |
| `tests/CalcDb.Com.Tests/Wave102ComFastParityTests.cs:194,207` | Asserts `"NotModelled.UnionAllRowFailure"` on non-Snapshot `UNION ALL` | **Must update:** retired in R1-B (`98274eb1`); non-Snapshot `UNION ALL` now delivers ACE `3071` / ForwardOnly per-field errors (`r-q126`). |
| `tests/CalcDb.Com.Tests/Wave39ComDaoIdentityAndQueryDefTests.cs:250` | Asserts `"NotModelled.ParameterMarker"` on `SELECT @@IDENTITY AS [Ident]` | **Must update:** R2-A (`31be6511`) detects `@@IDENTITY` generally (emits `NotModelled.IdentityQuery` or resolves per `r-q125`). |
| `tests/CalcDb.Com.Tests/Wave81ComDaoAceParityTests.cs:230-231` | Asserts `"NotModelled.ParameterMarker"` on `SELECT @@IDENTITY FROM One` / `AS [v]` | **Must update:** same R2-A `@@IDENTITY` reclassification. |
| `tests/CalcDb.Com.Tests/ComHostExtensionTests.cs:711,1098,1149` | Asserts `FindFirst` unknown function fails `"NotModelled.Function:"` | **Likely update:** R2-B (`6488be2b`, `r-q129`) raises ACE `3072` directly for unknown functions in `Find` context. |
| `tests/CalcDb.Com.Tests/Wave45ComAdoDaoR63Tests.cs:409,432` & `Wave186MultiUserLockingWave2Tests.cs:622,627,633,638,643` | Asserts `NotModelled.ExtendedDateTimeClockDefault` / `NotModelled.Function` on `Date()`/`Now()`/`Timer()` defaults | **Check on Windows:** `Now()` on `DATETIME2` and `Date()`/`Timer()` on `Binary` are now admitted by `r-q129` (R2-B `6488be2b`); `Date()` on `DATETIME2` remains refused. Also sync with `FieldValidationRuleValidator.cs` wiring below. |
| `tests/CalcDb.Com.Tests/DaoFieldValidationPutTests.cs:376,389`, `Wave116DaoAdoLifecycleSelectRsTests.cs:482,487`, `DaoIdleDynasetMetaTests.cs:480`, `Wave202Track2Tests.cs:151,157` | Asserts `NotModelled.Function` / `NotModelled.Subquery` / `NotModelled.FieldType` | **Verify on Windows:** check whether any case shifted to ACE `3388`/`3313`/`3072` after R2-B `FunctionAvailability.Unknown` & `GenGUID`. |
| `tests/CalcDb.Com.Tests/DaoSeekExtendedTests.cs:351,363`, `Wave195ComSetOptionLockAndCheckTests.cs:568` | Asserts `NotModelled.DdlAlterTable` (bare `DECIMAL` column, DAO `DROP CONSTRAINT` on `CHECK`) | **Verify on Windows:** `Wave195` DAO `DROP CONSTRAINT` on `CHECK` may now succeed per `r-q128` uniform `DROP CONSTRAINT` (`2774d5d4`). |

---

## 4. Windows COM Wiring Checklist (`CalcDb Local`)

1. **Zero-Decode Contested-Snapshot RowId Helper (`W225B` Gate 4 Minor #3):**
   - Exposed in `src/CalcDb.Sql/SelectCursor.cs:559-568`:
     ```csharp
     public bool TryStandCurrentRowId(out RowId rowId) => TryStandCurrentRowId(0, out rowId);
     public bool TryStandCurrentRowId(int sourceIndex, out RowId rowId)
     ```
   - Zero-decode, 0-byte-allocated, works across both `TableScanOp` and `CoveringIndexScanOp` tuple rows.
   - Wire into `SelectRecordset.ResolveIsolatedSnapshotRowId` (`CalcDb.Com.Dao`) to eliminate the live-cache base-column decode on contested deferred/epoch snapshots.
2. **`FieldValidationRuleValidator.cs` (`src/CalcDb.Com.Dao/Dao/FieldValidationRuleValidator.cs:199` & `Database.cs:5223`):**
   - Handle structured `ExpressionFailure` (`bindFailure is { Phase: ExpressionPhase.Bind, Number: 3388 or 3313 or 3072 }`) now emitted directly by `ExpressionCompiler` for `ValidationRule` / `DefaultValue` / `Find` contexts (`r-q129`).
   - Switch `ValidateDefaultValue` to the new 5-argument overload in `src/CalcDb.Expressions/ExpressionRuleBinder.cs:98-103`:
     ```csharp
     public IFieldDefault? BindDefault(
         TableDefinition table,
         ColumnDescriptor column,
         string text,
         out string? notAdmitted,
         out ExpressionFailure? bindFailure)
     ```
     so ACE `13` (`Type mismatch`: `GUID + clock`, non-text bare `Date`/`Time`) surfaces as a structured DAO/ADO error instead of falling back to `NotWritten`.
   - Extend `ValidateDefaultValue`'s host-clock allowlist to permit `Date()`/`Timer()` on `Binary` and `Now()` on `LongBinary`/`ExtendedDateTime` (`DateTime2`), matching `ExpressionRuleBinder` (`r-q129`).
3. **Merge & NativeAOT Verification Sequence on Windows:**
   - `git merge --no-ff origin/v142/cross-platform-core` into integration `master` (zero conflicts expected on `CalcDb.Com.*` and `docs/work/{register,process-log,qualified}.md`).
   - Sync the `tests/CalcDb.Com.Tests/` negative assertions listed in §3.3 and wire items 1–2 above.
   - Run NativeAOT checkpoint (`-PublishNative -Snapshot`, all `10/10` unfiltered Windows suites incl. all `48` NativeAOT tests) + targeted `calls.structural@2` compare across `r-q125`, `r-q126`, `r-q128`, `r-q129`.

---

## 5. Process Introspection & Improvement Review (Forty-Third Process Review — Post-Wave R3)

### 5.1 Quantitative Indicators (`pwsh tools/process-indicators.ps1`, 5 commits on `v142/cross-platform-core`)
- **Engine share of changed lines:** **`100%`** (`13,371 / 13,371`: `6,927` engine / `6,444` tests / `0` tooling / `0` process / `0` bookkeeping; threshold: `< 66%`).
- **Gate 4 Review Yield & Finding Density:**
  - `R1-A` (`gqv4`): `0` Blocking, `0` Major, `3` Minor (`0` regressions).
  - `R1-B` (`M2-core`): `3` Blocking, `5` Major, `2` Minor -> **`10/10` applied** before commit.
  - `R2-B` (`M5` Values/Expr): `2` Blocking, `1` Major, `3` Minor -> **`6/6` applied** (`#3` resolved in R2-A).
  - `R2-A` (`M1` + `M5` SQL): `1` Blocking, `2` Major, `4` Minor -> **`7/7` applied** before commit.
  - `R3` (`M4-targeted` DDL): `1` Blocking (4-part exhausted-extent `3022`/`3379` rollback state machine + premature close-count mutation), `2` Major (3 rule-to-record boundary tightens + intermediate-snapshot/`0xE02`/Page-1/aliasing tests), `2` Minor -> **`5/5` applied** before commit.
  - **Pooled:** **`7` Blocking + `10` Major + `11` Minor = `28` findings applied across `6.9k` engine lines (`~4.0 / 1,000` lines)**, catching real state-machine bugs (`3022`/`3379` 1-page-left & EOF extent drain, `CoveringIndexScanOp` `TryStandCurrentRowId`, `HavingPreFilter` vs `CompositeIndexSeek`, `FunctionAvailability.Unknown -> 3388`) and over-generalizations BEFORE commit, yielding **`0` post-commit regressions** across `7,832` passing `.NET 11` tests!
- **Cross-Platform Test Hygiene:** `8/8` portable suites (`7,832/7,832` passed, `0` failed, `101` Windows-only skipped) + `CalcDb.Storage.Linux` (`0` warnings, `0` errors) in `~5m 21s` sequential wall-clock on a 4-vCPU / 15 GiB Linux VM.
- **Governance:** `0` unauthorized `AcceptedDifference` (`5; 1` unchanged); `0` Windows or bookkeeping files touched.

### 5.2 Tooling & Linux Remote Workflow Observations
1. **Warm `roscli` Daemon (`CalcDb.Sql.slnf`, `0.2.0-dev+c0d5aad`) Performed Strongly:**
   - Preload: `~44.6 s` cold (`14` projects, `584` docs, `541` overlay docs), settling at `~1.17–1.40 GB` RSS (well inside 15 GiB VM budget).
   - Warm operations: `roscli search` regex `~31 ms`, `roscli diag` across 3 projects / 17 files `~1.6–2.3 s` (single-project `16–152 ms`), giving instant compile-truth without MSBuild startup overhead.
   - Upstream fix landed on `DNAKode/RoslynSkills` `main` (`c0d5aad`): full MCP parity with slim NativeAOT `roscli`, `daemon.stop --all`, and outer non-Git CWD daemon resolution.
2. **Pre-Digesting Sealed Oracle Records on Linux (`calcdb-oracle.dll show`) Paid Off Heavily:**
   - Building `CalcDb.Oracle.Runner` once on Linux and pre-digesting all `16` `r-q128-ddl-targeted` ACCDB & MDB records into `scratch/` saved dozens of subagent turns and enabled exact byte-level inspection (uncovering ACE's `.rAB..rPB` little-endian base-16 letter encoding and Page 0 `0xE02` / Page 1 bitmap rollback semantics on the first pass).
3. **Subagent Resumption via `send_message` Saved Full Research Context:**
   - Resuming `calcdb-writer` (`4f177ee374576256fa5d56f747cce862`) after both a quota pause AND after Gate 4 review preserved all `r-q128` research and `DdlBinder`/`SchemaWriter` state, cutting fix-pass wall-clock to ~10 minutes for all 5 findings + intermediate-snapshot tests.
4. **Concrete Improvements to Carry Forward:**
   - **Pre-digest BOTH ACCDB and MDB records up front:** Pre-digesting only ACCDB initially missed MDB-specific `r-q128` nuances until MDB transcripts were generated; make a one-liner loop over `*-accdb` and `*-mdb` standard at wave start.
   - **Include intermediate-snapshot + Page 0 `0xE02` + Page 1 bitmap checks in DDL writer briefs by default:** Wave R3's Gate 4 Major #3 caught that `closed`-only `NativeImageComparison` misses intermediate rollback counters/bitmaps and physical index aliasing; add this explicitly to the standard DDL writer checklist.
   - **Run `tests/CalcDb.Com.Tests/` pre-grep automatically on Linux remote branches:** Even when Windows projects aren't compiled on Linux, grepping `tests/CalcDb.Com.Tests/` for every retired `NotModelled.*` tag caught 5–8 exact COM assertions before Windows merge day.

---

## 6. Ready-to-Append Bookkeeping Entries (Organizer Applies on `master` Merge)

### 6.1 `docs/work/register.md` Rows (Ready to Append / Update)
- `W-05/growth-structural-closure` (`gqv4` Large-File Mode index leaf split): **done** (`c08b738a`) — two-tier prefix policy in `RowWriter.TryPickLeafSplit`, general `2..K`-leaf partition & multi-separator interior promotion, `A-04` Large-File Mode `RowId` suffix audit, `27` regression tests (`Wave226Gqv4LeafSplitTests`).
- `W-06/M2-core` (`r-q126-order-agg-union` + `TryStandCurrentRowId`): **done (cross-platform core; COM `ResolveIsolatedSnapshotRowId` wiring pending on Windows)** (`98274eb1`) — cross-type `RelationalOrder`/`RelationalHash`, mixed-VT aggregates (`MinEmptyText`/`MinMaxSpelling`), full `UNION`/`UNION ALL` unification & row-failure delivery, zero-decode `SelectCursor.TryStandCurrentRowId`.
- `W-06/M5` (`r-q129-expr-funcs` Values/Expressions/SQL/DomainEvaluator): **done (cross-platform core; `FieldValidationRuleValidator` COM wiring pending on Windows)** (`6488be2b`, `31be6511`) — unified VARIANT info tags, 5-context function & parameter-marker matrix, complete `DomainEvaluator`, `InStr`/`Replace` bounds, `Scalar.*` coercions & `StoredDecimal` arithmetic/typing.
- `W-06/W-07/M1` (`r-q125-sql-clauses`): **done (cross-platform core)** (`31be6511`) — recursive join-tree binder (`3296`), preserved-side `ON`/`WHERE` (`3072`), general `GROUP BY`/`HAVING` without `GROUP BY`, positional `ORDER BY`, action subqueries & joined/derived `UPDATE`/`DELETE`, `[SELECT ...].` & `db.table`.
- `W-05/W-07/M4-targeted` (`r-q128-ddl-targeted`): **done (cross-platform core)** (`2774d5d4`) — 1–3 col `UNIQUE`/`FK` across `Long`/`Text`/`DateTime`/`Currency`/`Double`/`Guid`, ADO `CASCADE` vs DAO `3289`, orphan FK `3379` + `MSysObjects`/`MSysACEs` rollback counters, `.rAB..rPB` parent logical index naming, uniform `DROP CONSTRAINT` + cross-route DAO API parity (`14/14` ACCDB & MDB replays `0` `NativeImageComparison` findings).

### 6.2 `docs/work/process-log.md` Entry (Ready to Append as Entry 132)
```markdown
## Entry 132 (2027-01-02) — `v1.4.2` Cross-Platform Remote Core (`v142/cross-platform-core`: `gqv4`, `M1`, `M2-core`, `M4-targeted`, `M5`) & Forty-Third Process Review

- **Scope Completed (`528139f0 -> 2774d5d4` on `v142/cross-platform-core`, 5 engine/test commits + handoff):**
  - **Wave R1-A (`c08b738a`, `CalcDb.Isam`):** Fixed urgent field bug `gqv4` via two-tier prefix policy in `RowWriter.TryPickLeafSplit`, general `2..K`-leaf split + interior cascade, and `A-04` Large-File Mode `RowId` suffix audit (`Wave226Gqv4LeafSplitTests`, `27` tests; Gate 4 `0B/0M/3m`).
  - **Wave R1-B (`98274eb1`, `CalcDb.Sql`):** Completed `M2-core` (`r-q126-order-agg-union`, 12 records) + zero-decode `SelectCursor.TryStandCurrentRowId` (`Wave225BOrderAggUnionAndStandRowIdTests`, `12` tests; Gate 4 `3B/5M/2m`, `10/10` applied).
  - **Wave R2-B (`6488be2b`, `CalcDb.Values`/`CalcDb.Expressions`):** Completed `M5` core (`r-q129-expr-funcs`, 14 records), retiring `StoredDecimalArithmetic`, `BigIntWithDecimal`, `DateAgainstText`, `DateTruthValue`, `TextTruthValue`, `InStrStartBound`, `ReplaceCount`, `ExtendedDateTimeIsNumeric`, `CalculatedColumnFunction`, `NullArgument`, and adding 5-arg `ExpressionRuleBinder.BindDefault(..., out bindFailure)` (Gate 4 `2B/1M/3m`, `6/6` applied).
  - **Wave R2-A (`31be6511`, `CalcDb.Sql`):** Completed `M1` (`r-q125-sql-clauses`, 14 records) + `M5` SQL/`DomainEvaluator`/`ParameterMarker`/`StoredDecimal` typing (Gate 4 `1B/2M/4m`, `7/7` applied).
  - **Wave R3 (`2774d5d4`, `CalcDb.Catalog`/`CalcDb.Sql`):** Completed `M4-targeted` (`r-q128-ddl-targeted`, 16 records with kept pages) including ACE's `.rAB..rPB` little-endian base-16 parent logical index encoding, consecutive `3022`/`3379` exhausted-extent rollback state machine, and `14/14` ACCDB/MDB byte-exact `NativeImageComparison` replays (`WaveR3TargetedDdlTests`, `19` tests; Gate 4 `1B/2M/2m`, `5/5` applied).
  - **Upstream Tooling (`DNAKode/RoslynSkills` `c0d5aad`):** Shipped MCP server parity with slim NativeAOT `roscli` (`167/167` `RoslynSkills.Cli.Tests`).
- **Verification (`8/8` cross-platform `.NET 11` suites):** `7,832` passed, `0` failed, `101` Windows-only skipped (`CalcDb.Sql.Tests` `3,269/3,269` incl. `537/537` sealed SQL replays `0` mismatches; `CalcDb.Isam.Tests` `1,748/1,748`; `CalcDb.Expressions.Tests` `1,121/1,121`; `CalcDb.Values.Tests` `312/312`; `CalcDb.Format.Tests` `377/377`; `CalcDb.Storage.Tests` `344/344`; `CalcDb.Evidence.Tests` `216/216`; `CalcDb.Corpus.Tests` `445/445`; `CalcDb.Storage.Linux` build `0` warnings/`0` errors).
- **Forty-Third Process Review (`tools/process-indicators.ps1`, 5 commits):**
  - *Engine share:* **`100%`** (`13,371 / 13,371`: `6,927` engine / `6,444` tests / `0` tooling / `0` process / `0` bookkeeping).
  - *Gate 4 Review Yield:* **`28 / 28` findings applied** (`7B / 10M / 11m`, `~4.0 / 1,000` engine lines), catching state-machine and boundary defects before commit with **`0` regressions**.
  - *Improvements Captured:* (1) Pre-digest BOTH ACCDB and MDB records up front via `calcdb-oracle.dll show`; (2) require intermediate-snapshot + Page 0 `0xE02` + Page 1 bitmap + aliasing assertions in DDL writer briefs by default; (3) run automated `tests/CalcDb.Com.Tests/` pre-grep for retired `NotModelled.*` tags on Linux remote handoffs (detailed in `docs/work/v142-remote-handoff.md`).
  - *Governance & Hygiene:* `AcceptedDifference` `5; 1` (`0` new); `0` Windows or bookkeeping files touched; `roscli daemon.list active=0`.
```
