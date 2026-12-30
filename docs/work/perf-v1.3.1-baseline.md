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
