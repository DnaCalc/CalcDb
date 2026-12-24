# NetWasm (`NetWasm.Sdk 0.17.1`) Exploratory Status Summary

**Date:** 2026-12-24  
**Baseline commit:** `485adfde` (after Waves 181–182 & NativeAOT Checkpoint #58)  
**Toolchain tested:** `NetWasm.Sdk 0.17.1` (`net10.0-netwasm`), Node.js `v25.2.0`, compared side-by-side against `.NET 11.0.0` (`win-x64`)

## Context

This records a periodic exploratory check of compiling and running CalcDb's 8 portable C# layers (`CalcDb.Foundation`, `Format`, `Storage`, `Values`, `Isam`, `Catalog`, `Expressions`, `Sql`) under `NetWasm.Sdk 0.17.1` against 8 sealed ACE 16 fixtures (ACCDB, Jet 4 MDB, RC4/AES-256 encrypted files, Complex Attachment, Complex MVF, and SQL suites). WASM remains an ongoing exploratory check rather than an active delivery target while desktop/Linux C# parity and the eventual Rust engine take priority.

## Measured Results (`NetWasm 0.17.1` vs `.NET 11.0 win-x64`)

| Area | Status on `NetWasm 0.17.1` (`wasm32`) | Notes / Timings |
| --- | --- | --- |
| **Compilation (8 portable layers, `Oz`)** | Pass (`0` C# errors) | `OutputType=JsModule` (`worker`, Synth + Compact + SQL): `142 s` total (`79.3 s` `nwc` + `40.8 s` `wasm-opt -Oz`). |
| **Bundle size (`Worker` `.wasm`)** | `7.17 MiB` raw / **`2.14 MiB` gzip** / **`1.47 MiB` brotli** | Standalone AOT WASM with typed `worker-client.d.mts` and `mount`/`unmount`/`sync` OPFS/FileSystemHandle glue. |
| **ABI / `BSTR` / `SAFEARRAY` / `OwnedVariant`** | Pass (`2.4 ms`) | Basic round-trips work via `Temporary/StandIns`; exposed `IntPtr.Size=4` vs `sizeof(NativeVariant)=24` (`Wasm32Ilp32` expects `16 B`). |
| **Embedded Jackcess sort tables & 7 collations** | Pass (`89.5 ms`), bit-identical | `General`, `GeneralLegacy`, `German`, `Spanish`, `SpanishModern`, `Czech`, `Dutch` + SHA-256 verification all matched `.NET 11`. |
| **Crypto & encrypted sealed fixtures** | Pass (`412.7 ms` vs `184 ms` `.NET 11`) | `SHA1`, `SHA256`, `SHA512`, `Aes` work natively; `enc-mdb-enc.mdb` (RC4), `enc-mdb-pwd.mdb` (RC4+pwd), and `enc-accdb-pwd.accdb` (AES-256/SHA-512 Agile) all decrypted cleanly. |
| **Inspector + ISAM scan (5 sealed fixtures)** | Pass (`130.4 ms`), bit-identical | `rb-rich2-accdb`, `rb-rich2-mdb`, `cx-attach`, `cx-mv-text`, `r-sql-13b-main`: `0` Inspector problems and identical FNV-1a cell hashes. |
| **Access SQL (`WHERE`, `ORDER BY DESC`, `GROUP BY`, `TOP N UNION`, `LIKE`)** | Pass (`60.5 ms` vs `78 ms` `.NET 11`), bit-identical | All 4 query result hashes matched `.NET 11`. |
| **Expressions: arithmetic, strings, IEEE-754 trig** | Pass, bit-identical | `Sin(1)`, `Cos(1)`, `Tan(1)`, `Atn(1)`, `Exp(1)`, `Log(2)`, `Sqr(2)` matched every IEEE-754 hex bit (`0x844FF18C84B0E1CB`). |
| **Expressions: `CCur`, `CDbl`, `CDate`, `Format`** | **Fail** (`UnmappedAutomationFailure`) | Blocked by `56` `NotAvailableOnPlatform` (`E_NOTIMPL`) holes in `CalcDb.Values/Temporary/StandIns*.cs` and invariant-only globalization (`CultureNotFoundException`). |
| **Fresh synthesis + `DatabaseCompactor.Compact`** | Pass (`37.1 ms`), bit-identical | Both `Ace2007` and `Jet4` synthesized and compacted with `0` problems and identical SHA-256 hashes. |
| **Threading / Clock / Cultures** | Constrained | `Thread.Start` & `Task.Run` throw `PlatformNotSupportedException`; `CultureInfo("en-US"|"de-DE"|"en-ZA")` throws `CultureNotFoundException`; `TimeZoneInfo.Local` is `UTC`. |

## Key Trouble Areas Observed

1. **Missing non-Windows Automation (`oleaut32`) coverage:** Without `oleaut32.dll`, `CalcDb.Values/Temporary/StandIns*.cs` leaves `56` `NotAvailableOnPlatform` gaps (`CCur`, `CDbl`, `CDate`, `Format`/`CStr` under non-invariant LCIDs), and `ScalarFormat.cs` probes `kernel32.dll`. Solving this cross-platform (via a shared/ported CalcVBA Automation kernel) unblocks Linux first and WASM later.
2. **Invariant globalization & UTC-only runtime:** `NetWasm` ships without ICU culture data or local timezones; locale formatting and local-time semantics must be table-driven and host-supplied rather than delegating to `.NET` `CultureInfo`/`TimeZoneInfo`.
3. **Single-threaded WASM vs `Task.Run` / `ManualResetEventSlim`:** `BrowserDynamicPath.cs` and `BrowserBrokerAndTransfer.cs` use `Task.Run(...)` for their constructed-model broker simulation, which throws `PlatformNotSupportedException` in `NetWasm`. Real browser builds need either a JS `SharedArrayBuffer`/`Atomics.wait` worker bridge or prestaged synchronous OPFS handles.
4. **Hard-coded x64 `NativeVariant` (`24 B`) on `wasm32` (`IntPtr.Size == 4`):** Safe inside standalone C#, but incompatible with a `16 B` `Wasm32Ilp32` FFI boundary.
5. **`NetWasm 0.17.1` compiler (`nwc`) bugs & `wasm-opt -Oz` cliff on full R/W:**
   - Three `NW1011` structured-control-flow lowering crashes appear at `O0`/`None`/`O1` (`PageCache.Detach`, `SelectCursor+Preparer.CrosstabMaterialize`, `SelectCursor+Preparer.SpilledSorted`); only `Oz` lowers all methods cleanly.
   - Rooting `BrowserQueryWriteSeam` + `SchemaWriter` + `ActionExecutor` grew pre-opt `.core.wasm` from `13.8 MB` to `34.4 MB`, pushing `nwc` reachability analysis to `214 s` and stalling `wasm-opt -Oz` (>5 min, `1,452+` CPU-s, `1.88 GB` RAM).
6. **Residual host-filesystem calls in portable assemblies:** `SystemTables.cs` (`File.ReadAllBytes`), `SqlTempStore.cs` (`FileStream`), and `CrashCutExporter.cs` (`File.WriteAllBytes`).

## Architectural Implications

- The portable 8-layer architecture already compiles and runs fast in WASM (`~1.5 MiB` brotli for read/SQL/compact).
- The main cross-platform blocker (`CalcDb.Values` Automation conversions & formatting without `oleaut32.dll`, plus host filesystem/path assumptions) is shared with **Linux** and is much simpler to solve and qualify on Linux first.
- When CalcDb eventually moves to Rust alongside `CalcVBA`, a single linked `wasm32` image (`D-WASM-1`) avoids the separate-linear-memory and `NetWasm` toolchain constraints altogether.
