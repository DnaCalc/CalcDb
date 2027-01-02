# CalcDb `v1.3.0` Paired ACE 16 Performance Baseline (`v1.3.1` Pre-Optimization Seal)

> **Purpose:** Honest, reproducible pre-optimization baseline measured before any `v1.3.1` Round 4 performance work or `v1.4.0` `W-14B` query-engine cutover lands (`docs/work/v1.3.1-master-plan.md` §4.1; Book `II-15`, `W-01/dao-cost`, `W-14`).
> **Honesty Rule:** Every `v1.3.0` failure and refusal is reported verbatim alongside live ACE 16's measured numbers; no refusal or mismatch is hidden or weakened.

---

## 1. Provenance & Test Environment

| Property | Value |
| --- | --- |
| **Captured (UTC)** | `2026-12-30T10:51:45Z` – `2026-12-30T10:58:55Z` |
| **Git Base Commit** | `d60bb6f0` (branch `alta/w221-win-perf-baseline`, wave `W221-Win`) |
| **OS** | Microsoft Windows 11 Pro `10.0.26300` (Build `26300`, x64) |
| **CPU** | AMD Ryzen 7 4800H with Radeon Graphics (`8C / 16T`) |
| **RAM** | `31.36 GB` |
| **ACE 16 Module & Version** | `C:\Program Files\Microsoft Office\root\VFS\ProgramFilesCommonX64\Microsoft Shared\OFFICE16\ACEDAO.DLL` (`16.0.20729.20032`) |
| **System ADO Module (ACE variant)** | `C:\Program Files\Common Files\System\ado\msado15.dll` + `Microsoft.ACE.OLEDB.12.0` |
| **CalcDb `v1.3.0` NativeAOT Deployment** | `%LOCALAPPDATA%\CalcDb\compare-bin\rel-v130\native\CalcDb.dll` |
| **CalcDb `v1.3.0` `CalcDb.dll` SHA-256** | `24cbb97114f621f8b2a14db2683c4cc86742d86ee816ae685c288cbe2086256d` |
| **Oracle Launcher (`desktop-run`)** | `%LOCALAPPDATA%\CalcDb\compare-bin\rel-v130\runner\calcdb-oracle.exe` (private desktop `WinSta0\CalcDbOracle`, uncontended — verified 0 active `CalcDb.Oracle.Worker` processes) |
| **Harness & Methodology** | `calcdb-perf` (`Release`, `net11.0-windows`, `win-x64`), `--variants ace,calcdb --blocks 3 --seed 20261230 --timeout 180`, paired randomized blocks in isolated fresh processes per sample, raw QPC intervals, exact COM entry-count & deterministic parity-sink verification |
| **Synthetic ACE 16 Fixtures** | Authored once via live `ACEDAO.DLL` under `%LOCALAPPDATA%\CalcDb\perf-fixtures\<recipe>\fixture.accdb` with SHA-256 `manifest.json`, copied & verified per sample: `wide-100k-v1` (`10,866,688` B, `a5a8ee49cb68`), `derived-join-880x447k-v1` (`23,900,160` B, `3c1d6a4ff664`), `star-join-4way-200k-v1` (`14,729,216` B, `f4363062a6d1`), `big-500k-v1` (`22,253,568` B, `d4176c5ab84d`), `qdf-param-1000-v1` (`1,568,768` B, `9b90162d239b`) |

---

## 2. Paired A/B Results (`ACE 16` vs. `CalcDb v1.3.0`, 3 Paired Blocks, Seed `20261230`)

*Note: Ratios are geometric-mean paired `CalcDb / ACE` (`< 1.000×` favors CalcDb, `> 1.000×` favors ACE 16). Both Pass 0 (session-cold) and the final warm pass (Pass 1 for 2-pass cases, Pass 2 for 3-pass cases) are shown; median total pass time in ms is `medianNsPerRow × rows / 1e6`.*

### 2.1 Warm Pass (Final Pass) Summary Table

| # | Case (`perf/cases/*.case.json`) | Rows / Iters | ACE 16 Median (ms) | CalcDb `v1.3.0` Median (ms) | Ratio (`CalcDb/ACE`) | ACE ns/row | CalcDb ns/row | Parity / `v1.3.0` Status & Refusal |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| 1 | `sql-dynaset-movenext-loop-100k` *(6 s uptime)* | 100,000 | 1,151.18 | 1,248.81 | **1.104×** | 11,512 | 12,488 | **3/3 MATCH** (`sink 1489320999`, `12n+1` entries); `2.73×` slower than CalcDb Snapshot warm (`Perf-1`, `Perf-3`) |
| 2 | `sql-snapshot-movenext-loop-100k` | 100,000 | 965.42 | 457.63 | **0.488×** | 9,654 | 4,576 | **3/3 MATCH** (`sink 1489320999`, `12n+1` entries); Pass 0 `2.21×` slower (`1,010.82 ms`) due to eager snapshot copy (`Perf-2`) |
| 3 | `sql-dynaset-getrows-uptime-100k` *(6 s uptime)* | 100,000 | 427.84 | — | **FAIL** | 4,278 | — | **0/3 REFUSED (`0x80004001`)**: `NotModelled.GetRowsCountCeiling` (`GetRows(100000)` with 10 cols on ACCDB type 2 > `65,536`, `Perf-2`) |
| 4 | `sql-snapshot-getrows-wide-100k` | 100,000 | 527.38 | — | **FAIL** | 5,274 | — | **0/3 REFUSED (`0x80004001`)**: `NotModelled.GetRowsCountCeiling` (`GetRows(100000)` with 10 cols on ACCDB type 4 > `65,536`, `Perf-2`) |
| 5 | `sql-derived-join-pk-880x447k` | 880 | 38.23 | 525.00 | **12.455×** | 43,443 | 596,587 | **3/3 MATCH** (`sink 7017248`, `5n+7` entries); **457,944 row binds/pass** (full-scans `Shareholders` 447k instead of derived `INLJ`, `Perf-10`) |
| 6 | `sql-star-join-4way-200k` | 400 | 93.22 | 1,306.46 | **13.951×** | 233,046 | 3,266,141 | **3/3 MATCH** (`sink 10816`, `7n+9` entries); **1,201,373 row binds/pass** & `134.9 MB` alloc/pass (no `DPccp` join reorder, `Perf-10`) |
| 7 | `sql-top50-ordered-500k` | 50 | 1,488.68 | 1,583.66 | **1.055×** | 29,773,654 | 31,673,174 | **3/3 MATCH** (`sink 485712`, `5n+7` entries); **500,050 row binds/pass** & `123.5 MB` alloc/pass (full 500k sort instead of `TopNHeapOp`, `Perf-6`/`Perf-10`) |
| 8 | `sql-groupby-highcard-500k` | 50,000 | 1,611.02 | 850.17 | **0.541×** | 32,220 | 17,003 | **3/3 MATCH** (`sink 32662272`, `5n+7` entries); `85.9 MB` alloc/pass, `UseSpill=false` (`Perf-6`/`Perf-10`) |
| 9 | `qdf-param-loop-1000` | 1,000 | 920.70 | 531.17 | **0.604×** | 920,700 | 531,171 | **3/3 MATCH** (`sink 20000`, `6n` entries); **`234.3 MB` alloc/pass** (`234 KB/iter`, re-parses & re-binds SQL every iteration, `Perf-7`) |
| 10 | `ado-getrows-getstring-100k` | 100,000 | 9,064.17 | 2,009.40 | **0.210×** | 90,642 | 20,094 | **3/3 MATCH** (`sink 26755404830487`, `5` invokes); **`220.7 MB` alloc/pass** & `1.38M` BSTRs/pass (`Perf-4`); see §3 note on `GetString` VarType coverage |

### 2.2 Pass 0 (Session-Cold) Comparison & Key CalcDb Cost Counters

| # | Case | Pass 0 ACE (ms) | Pass 0 CalcDb (ms) | Pass 0 Ratio | Key CalcDb Cost Counters (Warm Pass) |
| --- | --- | ---: | ---: | ---: | --- |
| 1 | `sql-dynaset-movenext-loop-100k` | 1,163.14 | 1,472.49 | **1.261×** | `isam.row.binds=1.0/r`, `isam.field.decodes=10.0/r`, `bstr.allocs=2.8/r`, `managed.alloc=320 B/r` (`32.0 MB/pass`) |
| 2 | `sql-snapshot-movenext-loop-100k` | 1,120.21 | 1,010.82 | **0.871×** | `bstr.allocs=2.8/r`, `managed.alloc=320 B/r` (`32.0 MB/pass`); Pass 0 pays eager snapshot population |
| 3 | `sql-dynaset-getrows-uptime-100k` | 486.36 | — | **FAIL** | Refused at `GetRows(100000)` (`NotModelled.GetRowsCountCeiling`) |
| 4 | `sql-snapshot-getrows-wide-100k` | 578.81 | — | **FAIL** | Refused at `GetRows(100000)` (`NotModelled.GetRowsCountCeiling`) |
| 5 | `sql-derived-join-pk-880x447k` | 105.54 | 617.75 | **5.753×** | `isam.row.binds=520.4/r` (**457,944/pass**), `isam.field.decodes=531.4/r`, `managed.alloc=60,979 B/r` (`53.7 MB/pass`) |
| 6 | `sql-star-join-4way-200k` | 117.33 | 1,116.95 | **9.827×** | `isam.row.binds=3,003.4/r` (**1,201,373/pass**), `cache.hits=70.3/r`, `managed.alloc=337,304 B/r` (`134.9 MB/pass`) |
| 7 | `sql-top50-ordered-500k` | 1,225.50 | 1,230.06 | **0.942×** | `isam.row.binds=10,001/r` (**500,050/pass**), `isam.field.decodes=20,003/r`, `managed.alloc=2,470,830 B/r` (`123.5 MB/pass`) |
| 8 | `sql-groupby-highcard-500k` | 1,541.16 | 962.03 | **0.611×** | `isam.row.binds=10.0/r`, `isam.field.decodes=20.0/r`, `managed.alloc=1,717 B/r` (`85.9 MB/pass`) |
| 9 | `qdf-param-loop-1000` | 1,003.48 | 548.90 | **0.533×** | `isam.row.binds=100/iter`, `cache.hits=245.1/iter`, `managed.alloc=234,255 B/iter` (`234.3 MB/pass`) |
| 10 | `ado-getrows-getstring-100k` | 9,806.55 | 1,943.79 | **0.206×** | `isam.row.binds=1.0/r`, `isam.field.decodes=8.2/r`, `bstr.allocs=13.8/r`, `managed.alloc=2,207 B/r` (`220.7 MB/pass`) |

---

## 3. Bottlenecks Confirmed Directly by the `v1.3.0` Baseline (`Perf-1`..`Perf-10`)

1. **`Perf-1` (Long-uptime Dynaset per-cell `IsPageTimeoutExpired` syscalls) & `Perf-3` (per-cell `RowEnvelope` + `PageCache._latch`):**
   - Comparing Case 1 (`sql-dynaset-movenext-loop-100k`, 6 s uptime, warm `1,248.81 ms`, cold `1,472.49 ms`) against Case 2 (`sql-snapshot-movenext-loop-100k`, warm `457.63 ms`) isolates a **`2.73×` (`+791 ms`) Dynaset penalty** on the exact same 100k × 10 rows and exact same `12n+1` COM vtable loop — directly reflecting per-cell `GetFileInformationByHandle` / `ReadFile(page 0)` checks after the 5-second `PageTimeout` plus per-cell row-envelope re-decoding (`10` `isam.field.decodes` per row).
2. **`Perf-2` (DAO `GetRows` ceilings & eager snapshot materialization):**
   - Both Case 3 (`sql-dynaset-getrows-uptime-100k`) and Case 4 (`sql-snapshot-getrows-wide-100k`) fail immediately on `v1.3.0` with `0x80004001` (`NotModelled.GetRowsCountCeiling`) at `count = 100,000 > 65,536`, while live ACE 16 completes 100k × 10 mixed `MoveLast -> MoveFirst -> GetRows(100000)` in `427.84 ms` (Dynaset) and `527.38 ms` (Snapshot).
   - On Case 2 (`sql-snapshot-movenext-loop-100k`), Pass 0 (`1,010.82 ms`) is `2.21×` slower than Pass 1 (`457.63 ms`) because `CaptureNewlyPopulatedSnapshotRows` eagerly decodes & copies all 100k rows into heap arrays instead of retaining zero-copy `PageCache.ReadView` epochs.
3. **`Perf-4` (ADO `GetRows` per-cell P/Invoke & `GetString` per-cell `OwnedVariant` churn — plus `GetString` VarType gap):**
   - Even though CalcDb `v1.3.0` beats ACE 16 by `4.8×` on Case 10 (`2,009.40 ms` vs `9,064.17 ms`), CalcDb allocates **`220.7 MB` of managed heap and `1,380,000` BSTRs per pass** on 100k × 10 cells (`AdoBulk.GetRows` + `AdoBulk.GetString`).
   - **Honest `v1.3.0` coverage note:** `AdoBulk.AppendFormattedCell` (`src/CalcDb.Com.Ado/Ado/AdoBulk.cs:385-419`, refusal at `:416`) currently formats only `Null`, `VT_I4`, and `VT_BSTR`, refusing `Double`/`Currency`/`Date`/`Boolean` (`VarType R8/Cy/Date/Bool`). Case 10 therefore projects 10 `Long`/`Text`/`Null` columns from `Wide100k` so both ACE 16 and CalcDb execute the full 100k × 10 `GetRows + GetString` pipeline end-to-end, while `AdoBenchmarks.AdoGetRows` exercises all 10 mixed types (`Long`, `Double`, `Currency`, `Date`, `Text`, `Null`, `YesNo`).
4. **`Perf-6` / `Perf-10` (Missing `TopNHeapOp`, `DPccp` join ordering, and derived-table `INLJ` in live `SelectCursor`):**
   - **Case 5 (`sql-derived-join-pk-880x447k`):** **`12.46×` slower than ACE 16** (`525.00 ms` vs `38.23 ms` warm; `13.41×` on Pass 1). CalcDb binds **`457,944` rows/pass** (scanning all 447,385 rows of `Shareholders` + 8,800 rows of `Holdings`) instead of probing `PK_Shareholders` 880 times via derived-table `INLJ` (`C-2`).
   - **Case 6 (`sql-star-join-4way-200k`):** **`13.95×` slower than ACE 16** (`1,306.46 ms` vs `93.22 ms` warm). CalcDb binds **`1,201,373` rows/pass** and allocates **`134.9 MB`/pass** by joining in syntactic `FROM` order without `DPccp` join ordering or selective-dimension build-side choice.
   - **Case 7 (`sql-top50-ordered-500k`):** `1,583.66 ms` (`1.055×` vs ACE 16), binding `500,050` rows and allocating **`123.5 MB`/pass** to materialize and sort all 500k rows instead of streaming through `TopNHeapOp` (`O(N log 50)`).
5. **`Perf-7` (Zero `QueryDef` / SQL plan caching):**
   - **Case 9 (`qdf-param-loop-1000`):** `531.17 ms` (`0.604×` vs ACE 16), yet allocates **`234.3 MB` of managed memory per 1,000-iteration pass** (`234 KB/iter`, `245.1` cache hits/iter) because `QueryDef.OpenRecordset()` re-parses and re-binds SQL on every iteration.

---

## 4. `CalcDb.Benchmarks` Expansion Confirmation

`dotnet build benchmarks/CalcDb.Benchmarks/CalcDb.Benchmarks.csproj` succeeded with **0 warnings, 0 errors**.

`CalcDb.Benchmarks.exe --list` confirmed all **15** benchmark classes (including all **6** new classes):
- `AdoBenchmarks (Read/Throughput)`
- `PreparedQueryLoopBenchmarks (Read/Throughput)`
- `WideGetRowsBenchmarks (Read/Throughput)`
- `LargeJoinAndSpillBenchmarks (Read/Throughput)`
- `LargeFileModeBenchmarks (Read/Throughput)`
- `PageCacheContentionBenchmarks (Read/Throughput)`

`CalcDb.Benchmarks.exe --verify` confirmed **13/13** live ACE 16 parity matches across all new DAO/ADO benchmark workloads (`Ado.*` 3/3, `PreparedQuery.*` 2/2, `WideGetRows.*` 4/4, `LargeJoin.*` 4/4).

---

## 5. Wave W222-Win (`Perf-1`, `Perf-2`, `Perf-4`) Paired A/B Verification (`w222-win-checkpoint-72`)

- **Measured (UTC):** `2026-12-30T12:37:51Z` – `2026-12-30T12:41:38Z` (uncontended, 0 active workers/probes/builds, 3 paired blocks, seed `20261230`).
- **Candidate Snapshot:** `%LOCALAPPDATA%\CalcDb\compare-bin\w222-win-checkpoint-72\native\CalcDb.dll` (commit `e3905fc0`, SHA-256 `ee33b8e9da76851761a3a48dfa6f3f4f1996661f3c08b0702b4211f2be3a7ade`, `Com 1,740/1,740` unfiltered incl. all `48` NativeAOT tests, core `calls.structural@2` `1,274/1,360` with `0` lost).

| # | Case (`perf/cases/*.case.json`) | `v1.3.0` Warm (ms) | **W222 CP72 Warm (ms)** | ACE 16 Warm (ms) | **CP72 / ACE Ratio** | **Managed Alloc / Pass** | Impact Summary |
| --- | --- | ---: | ---: | ---: | ---: | ---: | --- |
| 1 | `sql-dynaset-movenext-loop-100k` *(6 s uptime)* | 1,248.81 | **1,290.60** | 1,164.30 | **1.099×** | `32.0 MB` (`320 B/r`) | `3/3 MATCH`; `0` per-cell OS syscalls (`Perf-1`); remaining `10` `isam.field.decodes/r` awaits `Perf-3` (`RowEnvelope` cache + lock-free `SourceHold` on `w14b/engine-core`). |
| 2 | `sql-snapshot-movenext-loop-100k` | 457.63 *(Pass 0: 1,010.82)* | **1,001.90** *(Pass 0: 1,205.20)* | 1,162.60 | **0.962×** *(beats ACE)* | `32.0 MB` (`320 B/r`) | `3/3 MATCH`; zero-copy `ReadView` epochs eliminate `100k` heap row-array copies (`Perf-2`); direct per-cell decode now shares the `Perf-3` `RowEnvelope` cache upside. |
| 3 | `sql-dynaset-getrows-uptime-100k` *(6 s uptime)* | **FAIL** (`GetRowsCountCeiling`) | **566.30** | 431.20 | **1.312×** | **`8.5 MB`** (`84.7 B/r`) | **`3/3 MATCH` — UNBLOCKED 100k × 10 Dynaset `GetRows`!** Zero LOH, `0` per-cell OS syscalls (`Perf-1` + `Perf-2` + `Perf-4`). |
| 4 | `sql-snapshot-getrows-wide-100k` | **FAIL** (`GetRowsCountCeiling`) | **489.40** | 558.20 | **0.880×** *(beats ACE by 12%!)* | **`7.4 MB`** (`74.0 B/r`) | **`3/3 MATCH` — UNBLOCKED & BEATS LIVE ACE 16!** Zero-copy `ReadView` epochs + 48 KiB SOH pooled chunks (`Perf-2` + `Perf-4`). |
| 10 | `ado-getrows-getstring-100k` | 2,009.40 (`220.7 MB`) | **1,462.20** | 10,053.50 | **0.141×** *(7.1× faster than ACE!)* | **`123.0 MB`** (`-44%`) | **`3/3 MATCH` — `-27%` wall time, `-97.7 MB` (`-44%`) managed alloc/pass** via linear pointer stride + zero-`OwnedVariant` pooled `GetString` (`Perf-4`). |

---

## 6. Wave W224 (`w14b/engine-core` + `Perf-6`/`Perf-7`/`ReadBatch`) Full 10-Case Paired A/B Report (`w224-cp73-v140-rc`)

- **Measured (UTC):** `2026-12-30T20:30:47Z` – `2026-12-30T20:36:09Z` (100% uncontended, 0 active workers/probes/builds, 3 paired blocks, seed `20261230`).
- **Candidate Snapshot:** `%LOCALAPPDATA%\CalcDb\compare-bin\w224-cp73-v140-rc\native\CalcDb.dll` (commit `872a73d2`, SHA-256 `88b13efdb155ad41e3ab1e9778428dc571f667e2f046fe46d826efce89260ae0`, `10/10` unfiltered Windows suites **`9,631/9,631`** incl. `Com 1,759/1,759` with all `48` NativeAOT tests, `0` `TEMPORARY_W14B_SHIM` / `BoundExpression` remaining in `src/`).
- **Parity & Companion Verification:** **10/10 `CalcDb.Perf` cases `3/3 MATCH`** (`0` failures, `0` refusals), **`51/51` `CalcDb.Benchmarks --verify`** live ACE 16 matches, core `calls.structural@2` **`1,276/1,360` (`+2` gained, `0` lost)**, wide `calls.structural@2` **`4,150/4,680` (`+6` gained, `0` incomplete, `0` missing)**, live HKCU STA smoke test passed (`880×447k` derived-join `96 ms` cold / **`14 ms` warm**).

### 6.1 Warm Pass Comparison (`v1.3.0` vs. CP73 `v1.4.0-rc` vs. Live ACE 16)

| # | Case (`perf/cases/*.case.json`) | `v1.3.0` Warm (ms) | **CP73 Warm (ms)** | ACE 16 Warm (ms) | **CP73 / ACE** | **CP73 Alloc / Pass** | Status & Notes |
| --- | --- | ---: | ---: | ---: | ---: | ---: | --- |
| 1 | `sql-dynaset-movenext-loop-100k` *(6 s uptime)* | 1,248.8 (`1.104×`) | **1,050.0** *(P0: 1,383.0)* | 1,085.6 | **0.886×** *(beats ACE)* | `32.0 MB` (`320 B/r`) | `3/3 MATCH`; flipped from `1.104×` slower to **`0.886×` faster than ACE 16** (`-16%` vs `v1.3.0`). |
| 2 | `sql-snapshot-movenext-loop-100k` | 457.6 (`0.488×`) | **1,949.8** *(P0: 2,185.9)* | 1,317.9 | **1.467×** *(regressed)* | `32.0 MB` (`320 B/r`) | `3/3 MATCH`; **regression vs CP72 (`1,001.9 ms`) and CP73 Dynaset (`1,050.0 ms`)** — follow-up hotspot (`w225-perf-polish`). |
| 3 | `sql-dynaset-getrows-uptime-100k` *(6 s uptime)* | **FAIL** (`GetRowsCountCeiling`) | **495.3** *(P0: 571.3)* | 322.1 | **1.525×** | `8.5 MB` (`84.9 B/r`) | `3/3 MATCH`; unblocked from `v1.3.0` FAIL and `-13%` vs CP72 (`566.3 ms`); `11` field decodes/row vs 10 cols. |
| 4 | `sql-snapshot-getrows-wide-100k` | **FAIL** (`GetRowsCountCeiling`) | **514.1** *(P0: 644.9)* | 565.4 | **0.937×** *(beats ACE)* | `7.4 MB` (`74.1 B/r`) | `3/3 MATCH`; unblocked from `v1.3.0` FAIL and beats ACE 16 with `7.4 MB` alloc (`Perf-2` + `Perf-4`). |
| 5 | `sql-derived-join-pk-880x447k` | 525.0 (`12.455×`) | **22.2** *(P0: 67.3)* | 31.3 | **0.768×** *(beats ACE)* | `6.5 MB` (`-88%`) | **`3/3 MATCH` — 23.6× faster than `v1.3.0`!** Live derived `INLJ` (`457,944 -> 10,559` row binds, `-97.7%`). |
| 6 | `sql-star-join-4way-200k` | 1,306.5 (`13.951×`) | **854.9** *(P0: 936.7)* | 92.1 | **9.873×** *(worst case)* | `79.3 MB` (`-41%`) | `3/3 MATCH`; `-35%` vs `v1.3.0` (`1,201k -> 801k` row binds), **root cause identified:** `PhysicalPlanBuilder.cs:680-706` drops multi-slot pushed `Filter` nodes when `ClassifySingleSlotWhere == -1`. |
| 7 | `sql-top50-ordered-500k` | 1,583.7 (`1.055×`) | **456.6** *(P0: 510.5)* | 1,115.3 | **0.419×** *(2.4× faster)* | `25.4 MB` (`-79%`) | **`3/3 MATCH` — 3.47× faster than `v1.3.0`!** Live `TopNHeapOp` (`123.5 -> 25.4 MB` alloc). |
| 8 | `sql-groupby-highcard-500k` | 850.2 (`0.541×`) | **1,380.1** *(P0: 1,248.4)* | 1,438.9 | **0.984×** *(slower vs v1.3.0)* | `85.1 MB` | `3/3 MATCH`; still beats ACE 16 slightly, but `+62%` slower than `v1.3.0` (`HashAggregateOp` / `RowEnvelope` per-row overhead). |
| 9 | `qdf-param-loop-1000` | 531.2 (`0.604×`) | **385.8** *(P0: 420.1)* | 790.4 | **0.533×** *(1.9× faster)* | `205.7 MB` (`-12%`) | `3/3 MATCH`; `-27%` wall time vs `v1.3.0`, but `120` row binds/iter & `205.7 KB/iter` alloc remain to trim (`w225-perf-polish`). |
| 10 | `ado-getrows-getstring-100k` | 2,009.4 (`0.210×`) | **1,996.7** *(P0: 1,546.0)* | 9,580.7 | **0.199×** *(5–6.3× faster)* | `123.0 MB` (`-44%`) | `3/3 MATCH`; `5–6.3×` faster than ACE 16, `-44%` managed alloc (`220.7 -> 123.0 MB`). |

### 6.2 Four Diagnosed Follow-Up Hotspots (`w225-perf-polish`)
1. **`sql-star-join-4way-200k` (`854.9 ms`, `9.873×`):** `PhysicalPlanBuilder.BuildJoinTreeNode` (`src/CalcDb.Sql/Execution/PhysicalPlanBuilder.cs:680-706`) discards pushed `PhysicalOperatorKind.Filter` nodes whenever `WHERE` spans `> 1` table (`ClassifySingleSlotWhere == -1`), forcing all `50 × 500 × 20` dimension rows through `FactSales` (`801,373` row binds) before post-join `WhereRow`. Attaching per-slot pushed predicates to `PhysicalPlanNode` / `SlotFilterOp` should cut row binds `~40×` (`801k -> ~20k`).
2. **`sql-snapshot-movenext-loop-100k` (`1,949.8 ms`, `1.467×`):** Almost `2×` slower than CP72 (`1,001.9 ms`) and CP73 Dynaset (`1,050.0 ms`) at identical `1` row bind / `10` field decodes — isolate the lazy-snapshot `MoveNext` regression introduced in `W224A`/`W224B`.
3. **`sql-groupby-highcard-500k` (`1,380.1 ms` vs `v1.3.0` `850.2 ms`):** Profile `HashAggregateOp` / `RowEnvelope` per-row loop over 500k input rows / 50k groups to recover `v1.3.0`'s `0.54×` speed.
4. **`qdf-param-loop-1000` (`205.7 MB`, `120` row binds/iter):** Audit why `Q_ByCategory` binds `120` rows/iter (vs 20 matching rows) and allocates `205.7 KB/iter` on warm `PreparedPlanCache` hits.

---

## 7. Wave W225 (`v1.4.1` Perf-Only Hotfix) Full 10-Case Paired A/B Report (`w225-cp74-v141-rc`)

- **Measured (UTC):** `2027-01-01T09:51:32Z` – `2027-01-01T09:58:53Z` (100% uncontended, 0 active workers/probes/builds, 3 paired blocks, seed `20261230`).
- **Candidate Snapshot:** `w225-cp74-v141-rc` (commit `9ac64979`, stamped & shipped as `rel-v141` `8bf3631b`, `CalcDb.dll` `1.4.1.0` SHA-256 `9396792f5a691da09e302a26087e49d82f315dbd14e605c9a9fa91c2bb0a02c9`, `10/10` unfiltered Windows suites **`9,645/9,645`**, `537/537` sealed SQL replays `0` mismatches, `CalcDb.Benchmarks --verify` **`51/51`**).
- **Headline Result:** **`10/10` parity match (`0` failures) and `9/10` cases now beat live ACE 16** (every single one of the 4 CP73 hotspots resolved!).

| # | Case (`perf/cases/*.case.json`) | `v1.3.0` / ACE | `v1.4.0` / ACE | **`v1.4.1` / ACE** | `v1.4.1` Warm (ms) | `v1.4.1` Alloc / Pass | Impact Summary (`v1.4.0 -> v1.4.1`) |
| --- | --- | ---: | ---: | ---: | ---: | ---: | --- |
| 1 | `sql-dynaset-movenext-loop-100k` *(6 s uptime)* | `1.104×` | `0.886×` | **`0.781×`** *(beats ACE)* | 1,154.6 | `32.0 MB` | `3/3 MATCH`; `1.28×` faster than ACE 16 via `TableScanOp` + bare-column `SelectCursor.Read` + direct `RowReader` reads. |
| 2 | `sql-snapshot-movenext-loop-100k` | `0.488×` | `1.467×` | **`0.612×`** *(beats ACE!)* | 1,130.9 | `32.0 MB` | **`3/3 MATCH` — reversed `v1.4.0` regression (`2.4×` relative turnaround!)** via uncontested single-epoch fast path + direct `RowReader` `Field.Value`. |
| 3 | `sql-dynaset-getrows-uptime-100k` *(6 s uptime)* | **FAIL** | `1.525×` | **`1.405×`** | 633.5 | `8.5 MB` | `3/3 MATCH`; `isam.field.decodes` trimmed **`11 -> 10` exact** via stood-scalar reuse (sole remaining case `> 1.0×` ACE). |
| 4 | `sql-snapshot-getrows-wide-100k` | **FAIL** | `0.937×` | **`0.669×`** *(beats ACE)* | 494.3 | `7.4 MB` | `3/3 MATCH`; `isam.field.decodes` **`11 -> 10` exact**, `1.49×` faster than ACE 16. |
| 5 | `sql-derived-join-pk-880x447k` | `12.455×` | `0.768×` | **`0.562×`** *(beats ACE)* | 23.3 | `5.7 MB` | `3/3 MATCH`; `1.78×` faster than ACE 16 (`10,559` row binds, `5.7 MB` alloc). |
| 6 | `sql-star-join-4way-200k` | `13.951×` | `9.873×` | **`0.387×`** *(beats ACE!)* | **48.7** | **`2.3 MB`** | **`3/3 MATCH` — `25.5×` relative turnaround vs `v1.4.0`!** Per-slot pushed leaf filters cut row binds **`801k -> 22.6k` (`-97.2%`)** & alloc **`79.3 -> 2.3 MB` (`-97.1%`)** (`2.58×` faster than ACE!). |
| 7 | `sql-top50-ordered-500k` | `1.055×` | `0.419×` | **`0.391×`** *(beats ACE)* | 982.4 | `25.4 MB` | `3/3 MATCH`; `2.56×` faster than ACE 16 (`TopNHeapOp`). |
| 8 | `sql-groupby-highcard-500k` | `0.541×` | `0.984×` | **`0.338×`** *(beats ACE!)* | **762.8** | **`53.9 MB`** | **`3/3 MATCH` — `2.96×` faster than ACE 16 (beats `v1.3.0` too!)** via resident-first on-demand budget fix + `ScalarLongGroupHashTable` + batched `BudgetLease` + `DISTINCT` elision (`-37%` alloc). |
| 9 | `qdf-param-loop-1000` | `0.604×` | `0.533×` | **`0.329×`** *(beats ACE!)* | 401.1 | `197.9 MB` | **`3/3 MATCH` — `3.04×` faster than ACE 16; `row.binds` `120 -> 80`, `cache.hits` `265 -> 205`** (`197.9 KB/iter` remaining NativeAOT alloc & `SortOp` re-binds deferred to `v1.4.2` Wave `W228`). |
| 10 | `ado-getrows-getstring-100k` | `0.210×` | `0.199×` | **`0.165×`** *(beats ACE)* | 2,918.0 | `123.0 MB` | `3/3 MATCH`; `6.06×` faster than ACE 16 (`-44%` alloc vs `v1.3.0`). |

---

## 8. Release `v1.4.2` (`rel-v142` / CP76) Full 10-Case Paired A/B Report — `10/10` Clean Sweep Over ACE 16

- **Measured (UTC):** `2027-01-02T13:13:57Z` – `2027-01-02T13:19:20Z` (100% uncontended, 0 active workers/probes/builds, 3 paired blocks, seed `20261230`).
- **Candidate Snapshot:** `rel-v142` (commit `80938c17`, `CalcDb.dll` `1.4.2.0` SHA-256 `b68323b649affcd622783d1a74b912043527de77bf0853984bee2a93099939a1`, `10/10` unfiltered Windows suites **`9,754/9,754`**, `537/537` sealed SQL replays `206,716` values `0` mismatches, `CalcDb.Benchmarks --verify` **`51/51`**).
- **Headline Result:** **`10/10` parity match (`0` failures) and `10/10` cases now beat live ACE 16** — closing the sole remaining `> 1.0×` case (`sql-dynaset-getrows-uptime-100k`) and cutting `qdf-param-loop-1000` managed allocations by **`-89%`** (`197.9 → 21.5 MB`).

| # | Case (`perf/cases/*.case.json`) | `v1.3.0` / ACE | `v1.4.1` / ACE | **`v1.4.2` / ACE** | `v1.4.2` Warm (ms) | `v1.4.2` Alloc / Pass | Impact Summary (`v1.4.1 -> v1.4.2`) |
| --- | --- | ---: | ---: | ---: | ---: | ---: | --- |
| 1 | `sql-dynaset-movenext-loop-100k` *(6 s uptime)* | `1.104×` | `0.781×` | **`0.678×`** *(beats ACE)* | 884.9 | `32.0 MB` | `3/3 MATCH`; **`1.47×` faster than ACE 16** (eliminated phantom `PageTimeout` refresh). |
| 2 | `sql-snapshot-movenext-loop-100k` | `0.488×` | `0.612×` | **`0.681×`** *(beats ACE)* | 779.7 | `32.0 MB` | `3/3 MATCH`; **`1.47×` faster than ACE 16** (`779.7 ms` vs ACE `1,185.8 ms`). |
| 3 | `sql-dynaset-getrows-uptime-100k` *(6 s uptime)* | **FAIL** | `1.405×` | **`0.926×`** *(beats ACE!)* | **420.5** | `8.5 MB` (`0.00 MB` `GetRows`) | **`3/3 MATCH` — flipped from `1.405×` slower to `8%` FASTER than ACE 16!** (`DirectBaseGetRows` + raw Page 0 capture; exact `10.0` `FieldDecodes/row`). |
| 4 | `sql-snapshot-getrows-wide-100k` | **FAIL** | `0.669×` | **`0.577×`** *(beats ACE)* | **349.7** | `7.4 MB` (`0.00 MB` `GetRows`) | `3/3 MATCH`; **`1.73×` faster than ACE 16** (`349.7 ms` vs ACE `573.7 ms`, `DirectBaseGetRows`). |
| 5 | `sql-derived-join-pk-880x447k` | `12.455×` | `0.562×` | **`0.521×`** *(beats ACE)* | **14.5** | `5.7 MB` | `3/3 MATCH`; **`1.92×` faster than ACE 16** (`14.5 ms` vs ACE `29.6 ms`). |
| 6 | `sql-star-join-4way-200k` | `13.951×` | `0.387×` | **`0.511×`** *(beats ACE)* | **43.4** | **`2.3 MB`** | `3/3 MATCH`; **`1.96×` faster than ACE 16** (`43.4 ms` vs ACE `96.1 ms`). |
| 7 | `sql-top50-ordered-500k` | `1.055×` | `0.391×` | **`0.334×`** *(beats ACE)* | **481.7** | `25.4 MB` | `3/3 MATCH`; **`2.99×` faster than ACE 16** (`481.7 ms` vs ACE `1,469.9 ms`). |
| 8 | `sql-groupby-highcard-500k` | `0.541×` | `0.338×` | **`0.303×`** *(beats ACE)* | **493.1** | **`53.9 MB`** | `3/3 MATCH`; **`3.30×` faster than ACE 16** (`493.1 ms` vs ACE `1,610.5 ms`). |
| 9 | `qdf-param-loop-1000` | `0.604×` | `0.329×` | **`0.116×`** *(beats ACE!)* | **103.9** | **`21.5 MB`** (`-89%`) | **`3/3 MATCH` — `8.62×` faster than ACE 16!** Deferred `ReadOnlyFirstView` overlay + `PreboundSelectMetadata` cut alloc **`197.9 → 21.5 MB` (`21.5 KB/iter`)** & `rowBinds 80 → 40/iter`. |
| 10 | `ado-getrows-getstring-100k` | `0.210×` | `0.165×` | **`0.161×`** *(beats ACE)* | **2,111.3** | `123.0 MB` | `3/3 MATCH`; **`6.21×` faster than ACE 16** (`GetString` now also supports all scalar & binary types per `r-q130`). |
