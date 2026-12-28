# NetWasm (`NetWasm.Sdk 0.17.1`) Exploratory Status Summary

**Date:** 2026-12-28  
**Baseline commit:** `104296c7` (`CalcDb v1.2.1` release preparation, `book-v1.2.1`)  
**Previous check:** [netwasm-status-2026-12-24.md](netwasm-status-2026-12-24.md) (`485adfde`)  
**Toolchain tested:** `NetWasm.Sdk 0.17.1` (`6bb456be`, `net10.0-netwasm`, `-Oz`), Node.js `v25.2.0`, paired with `.NET 11.0.0` (`win-x64`) portable/WASM unit suites

## Context

This records a follow-up exploratory check of CalcDb's 8 portable C# assemblies (`CalcDb.Foundation`, `Format`, `Storage`, `Values`, `Isam`, `Catalog`, `Expressions`, `Sql`) under `NetWasm.Sdk 0.17.1` (`wasm32`) and against the portable/WASM regression suites added since `2026-12-24`. WASM remains an ongoing exploratory check rather than an active delivery target while desktop/Linux C# parity and the eventual Rust engine take priority.

## Measured Results (`2026-12-28` vs `2026-12-24` on `NetWasm 0.17.1`)

All 8 portable assemblies were compiled in a clean temporary `%TEMP%` `net10.0-netwasm` (`OutputType=Exe`, `NetWasmOptimization=Oz`) project with embedded Jackcess sort tables and executed on Node.js `v25.2.0`:

| Area | `2026-12-24` (`485adfde`) | `2026-12-28` (`104296c7`, `v1.2.1`) | Notes / Measured Output |
| --- | --- | --- | --- |
| **Compilation (8 portable layers, `Oz`)** | Pass (`0` C# errors, `142 s`) | **Pass (`0` C# errors, `0` warnings)** | `159.01 s` wall (`71.5 s` `nwc` managed compilation + `38.3 s` `wasm-opt -Oz` on `11.4 MB` pre-opt `.core.wasm`). |
| **Executable `.wasm` size (`Oz`)** | `7.17 MiB` raw / `2.14 MiB` gzip (worker) | **`6.26 MiB` raw / `1.91 MiB` gzip** (`Exe`) | `6,566,189 B` raw (`2,001,320 B` gzip) including all 8 portable layers and embedded Jackcess sort tables. |
| **Portable effect isolation (`RQ-PORT-01`, `H-05`)** | 3 residual host-FS calls (`SystemTables`, `SqlTempStore`, `CrashCutExporter`) | **Pass — `0` direct FS / ambient clock calls** | Enforced continuously by `PortableEffectIsolationTests` (`9/9` with `BrowserSingleThreadIsolationTests`) across all 8 portable assemblies. |
| **Single-threaded Browser broker (`II-14 §§4, 6`)** | **Fail** (`Task.Run` threw `PlatformNotSupportedException`) | **Pass (`isST=True`, `sameTid=True`)** | `IBrowserWorkDispatcher` / `InlineBrowserWorkDispatcher` executed `AcquireHandle` + `Read` (`0x5A`..`0xA5`) on the caller thread in live `wasm32`; `0` `Task.Run`/`ThreadPool` calls enforced by `BrowserSingleThreadIsolationTests`. |
| **`Wasm32Ilp32` ABI (`W-02`, `H-06`)** | Hard-coded `24 B` `NativeVariant` only | **Pass (`16 B` `Wasm32Variant`, `24 B` `Wasm32SafeArray`)** | Verified live in `wasm32` (`IntPtr=4`, `VerifyTargetDeclaration(Wasm32Ilp32)=True`, `Wasm32LinearPointerArena` `BSTR` round-trip `S_OK`) + `Wasm32Ilp32AbiTests` & `OffWindowsAutomationInventoryTests` (`16/16` `.NET 11`). |
| **Expressions: `Sin(1)`** | Pass | **Pass** | `0.8414709848078965` (`0x3FEAED548F090CEE`). |
| **Expressions: `CCur`, `CDbl`, `CDate`, `Format`** | **Fail** (`UnmappedAutomationFailure` / `CultureNotFoundException`) | **Pass (profiled LCIDs, incl. `de-DE` `0x0407`)** | Live `wasm32`: `CCur("123.45")` -> `CY:1234500`, `CDbl("123.45")` -> `123.45`, `CDate("2026-12-28")` -> `46384`, `Format(1234.5, "#,##0.00")` -> `'1,234.50'` (`en-US`) and `'1.234,50'` (`de-DE`), `CCur("123,45")` / `CDbl("123,45")` (`de-DE`) -> exact match without ICU. |
| **`OffWindowsAutomationInventory` (`W-02`, `M-07`)** | Uncataloged `56` `E_NOTIMPL` holes | **Cataloged & tightened** | Live `wasm32`: `13` canonical profiled LCIDs + `4` default aliases, `13` supported scalar `VarType`s, `13` supported entries, `13` explicitly refused entries (`12` `E_NOTIMPL`, `1` `DISP_E_BADVARTYPE`, never approximated). |
| **Fresh synthesis + `Inspector` + `DatabaseCompactor.Compact`** | Pass (`Ace2007`, `Jet4`) | **Pass (`Ace2007`, `Jet4`, `LargeFileMode=true`)** | `Ace2007` (`172,032 B`, `0` problems -> compact `172,032 B`, `0` problems), `Jet4` (`77,824 B`, `0` problems -> compact `77,824 B`), `LargeFileMode=true` (`172,032 B`, `0` problems) in `204 ms` (`292 ms` total Node.js run). |

## Resolved Since `2026-12-24`

1. **Zero direct `System.IO` / ambient `DateTime` leaks across all 8 portable assemblies:** All three residual host-filesystem calls noted on `2026-12-24` (`SystemTables.cs`, `SqlTempStore.cs`, `CrashCutExporter.cs`) are gone. `PortableEffectIsolationTests` continuously scans all 8 portable projects for direct OS filesystem APIs and ambient wall-clock reads (`0` violations).
2. **Zero `Task.Run` / `ThreadPool` / `Thread.Sleep` in `Browser/` production paths:** `IBrowserWorkDispatcher` (`InlineBrowserWorkDispatcher`) replaced background broker dispatch in `src/CalcDb.{Storage,Sql,Catalog,Isam}/Browser/`, verified both statically (`BrowserSingleThreadIsolationTests`) and live inside single-threaded Node.js `wasm32`.
3. **True `Wasm32Ilp32` ABI (`W-02/wasm-variant-abi`):** `Wasm32Variant` (`16 B`), `Wasm32Decimal` (`16 B`), `Wasm32SafeArray` (`24 B`, 4-byte `pvData` and pointer strides), and `Wasm32LinearPointerArena` provide lossless bidirectional marshaling across the `wasm32-ilp32` FFI boundary while keeping x64/LP64 `NativeVariant` (`24 B`) untouched.
4. **Tightened off-Windows Automation `StandIns` + `OffWindowsAutomationInventory` + 7-LCID `oleaut32` oracle corpus:** `CalcDb.Values/Temporary/StandIns*.cs` now provides table-driven locale profiles for `13` canonical LCIDs (`0x007F`, `0x0407`, `0x0409`, `0x040C`, `0x0410`, `0x0413`, `0x0416`, `0x0419`, `0x041D`, `0x041F`, `0x0809`, `0x0C0A`, `0x1C09`) and `4` default aliases without ICU (`CCur`, `CDbl`, `CDate`, `Format` now pass in live `wasm32` even under `de-DE`), paired with the `evidence/r-oleaut-locale-corpus/` 7-LCID captures (`oleaut-conversions-and-operators-7lcids`, `oleaut-dates-and-formatting-7lcids`, `oleaut-strings-strconv-and-record-byref`) ready for shared CalcVBA Automation integration.

## Remaining Gaps & Constraints

1. **Off-Windows Automation `StandIns` boundary (shared CalcVBA Automation kernel):** `OffWindowsAutomationInventory` explicitly refuses `13` unverified/out-of-scope or invalid Automation slices (`12` `E_NOTIMPL` for `VT_RECORD`, `FADF_RECORD`, untyped `SafeArrayCopy`, unprofiled LCIDs such as `ja-JP` `0x0411`, COM/type-info services, and specialized flag/format edge cases, plus `1` `DISP_E_BADVARTYPE` for `VariantClear` on invalid/unknown `VARTYPE` tags) rather than approximating them. Full coverage awaits the shared off-Windows Automation kernel with CalcVBA.
2. **Residual non-invariant `CultureInfo.GetCultureInfo(...)` & UTC-only runtime:** Static inspection across the 8 portable assemblies shows zero `[DllImport]`/`[LibraryImport]` P/Invokes (only two guarded `NativeLibrary.TryLoad` checks in `OleAut.cs` and `ScalarFormat.cs`) and zero `TimeZoneInfo` calls, leaving only two files that still call `CultureInfo.GetCultureInfo(...)`: `CalcDb.Values/Scalar/PortableTextCollation.cs` (lines 230, 268, 272) and `CalcDb.Expressions/BoundExpression.Functions.cs` (line 2655, Gregorian calendar check). Under invariant-only WASM runtimes, those paths require table-driven data to avoid `CultureNotFoundException`, and host-supplied local time offsets remain necessary because `TimeZoneInfo.Local` is `UTC`.
3. **Upstream `NetWasm.Sdk 0.17.1` compiler (`NW1011`) & `wasm-opt -Oz` scaling:** The toolchain version tested (`0.17.1`, `6bb456be`) is unchanged from `2026-12-24`; the three `NW1011` structured-control-flow crashes at `O0`/`None`/`O1` and the `wasm-opt -Oz` scaling cliff when rooting full R/W (`BrowserQueryWriteSeam` + `SchemaWriter` + `ActionExecutor`) remain upstream `NetWasm` constraints.

## Architectural Takeaway

Every CalcDb-side WASM blocker identified on `2026-12-24` (effect isolation, single-threaded browser dispatch, 16-byte `Wasm32Ilp32` ABI, and core profiled-LCID `CCur`/`CDbl`/`CDate`/`Format` evaluation) is now resolved and verified live in `wasm32` (`6.26 MiB` raw / `1.91 MiB` gzip, `292 ms` total run). Remaining work aligns directly with the shared cross-platform Linux/CalcVBA Automation kernel, table-driven calendar/collation lookup under invariant globalization, and the eventual linked Rust `wasm32` image (`D-WASM-1`).
