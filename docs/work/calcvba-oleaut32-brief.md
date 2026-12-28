# Brief for CalcVBA: an oleaut32-compatible subset for Windows, Linux and wasm32

From CalcDb (W-02/shared-scalar-services, task `685w`; updated for Book **v1.2.1**, 2026-12-28), for the CalcVBA project. Owner decision of 2026-11-20 ([oleaut32-usage.md](oleaut32-usage.md); Book v1.2.1 `II-02`, `II-13`, `A-01` `W-OLEAUT32-BRIEF`, `O-FOUNDATION-OFFWIN`). The owner passes it on; CalcDb does not build this library.

## What we ask for

A library that implements a subset of Windows `oleaut32.dll`, **bit-compatible** with it and **of the same big-O
cost**, built across **three explicit target ABI profiles**:

| Target Profile | Pointer Width | `VARIANT` Size & Record Pair | `SAFEARRAY` Header + 1st Bound | `BSTR` / `SAFEARRAY` Element Stride | Allocator & Swap Rule |
| --- | --- | --- | --- | --- | --- |
| **Windows x64 (`Win64`)** | 64-bit (`LP64`/`LLP64` Win64) | **24 bytes** (`vt` + 6 B reserved + 16 B union / `DECIMAL` overlay; `VT_RECORD` pair `pvRecord` at `+8`, `pRecInfo` at `+16`) | **32 bytes** (`cDims` 2 + `fFeatures` 2 + `cbElements` 4 + `cLocks` 4 + 4 B pad + `pvData` 8 + `rgsabound[0]` 8; hidden 4 B VARTYPE or 16 B IID before header) | 8-byte pointers (`BSTR`, `IUnknown*`, `IDispatch*`); 24-byte `VARIANT` stride | Swappable with system `oleaut32.dll` (primarily for Windows differential tests); one process allocator per lifetime (`II-13 §8`). |
| **Linux x64 (`Linux LP64`)** | 64-bit (System V LP64) | **24 bytes** (identical byte layout to `Win64` so C# `NativeVariant` binds without marshaling changes; 4-byte `HRESULT`/32-bit `LCID`/`int` widths preserved explicitly, never C `long`) | **32 bytes** (identical byte layout to `Win64`; `rgsabound` stored in reverse API dimension order) | 8-byte pointers; 24-byte `VARIANT` stride | Single process allocator; replaces `CalcDb.Values/Temporary/StandIns*` on Linux x64. |
| **WebAssembly (`Wasm32 ILP32`)** | 32-bit linear-memory addresses | **16 bytes** (`Wasm32Variant`: `vt` at `+0`, 6 B reserved, 8 B payload / `Wasm32Record` pair `pvRecord` at `+8` + `pRecInfo` at `+12`; `DECIMAL` overlays all 16 bytes; C# ref: `src/CalcDb.Values/Portable/Wasm32Abi.cs`) | **24 bytes** (`Wasm32SafeArray`: 16-byte `Wasm32SafeArrayHeader` — `cDims` 2 + `fFeatures` 2 + `cbElements` 4 + `cLocks` 4 + `pvData32` 4 — plus 8-byte `Wasm32SafeArrayBound` entries starting at `+16` in reverse API dimension order) | 4-byte pointers (`BSTR`, `IUnknown*`, `IDispatch*`); 16-byte `Wasm32Variant` stride | Single linear-memory allocator shared by CalcVBA and CalcDb inside the worker domain (`D-WASM-1`, `K-BROWSER`). |

Across all three targets:
- the same function names and C signatures as `oleaut32` (using fixed-width types rather than host C `long`), so CalcDb's declarations table (`OleAut`, [src/CalcDb.Values/OleAut.cs](../../src/CalcDb.Values/OleAut.cs)) binds `Win64`/`Linux LP64` directly and `Wasm32Abi` packs/unpacks losslessly for `wasm32-ilp32`;
- the same results: output bytes, result `VARTYPE`s, `HRESULT`s and their order of precedence when several apply;
- one process allocator per target: a `BSTR`, `SAFEARRAY`, or `VT_RECORD` allocated by the library is freed exclusively by it (`II-13 §8`).

Why: the CalcDb C#/.NET 11 target treats `oleaut32.dll` as the formal Automation value/conversion boundary on Windows. ACE's own rules (its typing, promotion and errors, and functions `oleaut32` lacks) sit above that interface. CalcVBA needs the same conversions and arithmetic for VBA; one shared library serves both C#/.NET 11 off Windows and the peer Rust CalcDb target.

## Sealed 7-LCID Oracle Corpus (`evidence/r-oleaut-locale-corpus/`, Book v1.2.1)

Phase B Batch 4 (`022499b8`, `3/3` Complete & Sealed on Windows 11 x64 with `userDefault=en-ZA 0x1C09`, `systemDefault=en-US 0x0409`, `ACP=1252`) now provides a ground-truth, byte-exact calibration corpus for this library across **7 explicit LCIDs** (`en-ZA` `0x1C09`, `en-US` `0x0409`, `en-GB` `0x0809`, `de-DE` `0x0407`, `fr-FR` `0x040C`, `tr-TR` `0x041F`, `ja-JP` `0x0411`):
1. **`oleaut-conversions-and-operators-7lcids`:** 35 inputs × 6 target `VARTYPE`s × 7 LCIDs (`VariantChangeTypeEx`), explicit conversion flags (`0`, `VARIANT_ALPHABOOL`, `VARIANT_NOUSEROVERRIDE`, `VARIANT_LOCALBOOL`), banker's rounding, `VarCmp` (including `NORM_IGNORECASE`), arithmetic operators (`VarAdd`/`VarSub`/`VarMul`/`VarDiv`/`VarIdiv`/`VarMod`/`VarPow`/`VarNeg`/`VarAbs`/`VarInt`/`VarFix`/`VarRound`), paired with 31 ACE 16 SQL expressions.
2. **`oleaut-dates-and-formatting-7lcids`:** `VarDateFromStr`, `VarUdateFromDate`/`VarDateFromUdate`, `VarFormat*`, paired with 105 ACE 16 SQL expressions covering the full `firstdayofweek × firstweekofyear` matrix across all 7 LCIDs.
3. **`oleaut-strings-strconv-and-record-byref`:** `LCMapStringEx` Turkish dotted/dotless-I, German `ß`/umlaut, and Japanese kana/width mappings, code pages `1252`/`1254`/`932`/`65001`, 14 `VT_BYREF` cases, `SafeArray*` descriptor/bounds/access operations, and `VariantClear`/`VariantCopy`/`VariantCopyInd` `VT_RECORD` precedence (`M-07`).

## The subset

The authoritative list is [oleaut32-usage.md](oleaut32-usage.md), kept by hand as CalcDb code calls oleaut32. Today:

| Group | Functions | Priority |
| --- | --- | --- |
| BSTR | `SysAllocStringByteLen`, `SysAllocStringLen`, `SysAllocString`, `SysFreeString`, `SysStringLen`, `SysStringByteLen` | P1 |
| VARIANT lifetime | `VariantInit`, `VariantClear`, `VariantCopy`, `VariantCopyInd` | P1/P2 |
| SAFEARRAY | `SafeArrayCreate`, `SafeArrayCreateVector`, `SafeArrayDestroy`, `SafeArrayGetDim`, `SafeArrayGetLBound`, `SafeArrayGetUBound`, `SafeArrayGetElemsize`, `SafeArrayGetVartype`, `SafeArrayAccessData`, `SafeArrayUnaccessData`, `SafeArrayLock`, `SafeArrayUnlock`, `SafeArrayPtrOfIndex`, `SafeArrayGetElement`, `SafeArrayRedim` | P2 |
| Conversion | `VariantChangeType`, `VariantChangeTypeEx` (flags 0, explicit LCID) | P1 |
| Arithmetic and comparison | `VarAdd`, `VarSub`, `VarMul`, `VarCmp` (P1); `VarDiv`, `VarIdiv`, `VarMod`, `VarPow`, `VarNeg`, `VarAbs`, `VarInt`, `VarFix`, `VarRound` (P2) | P1/P2 |
| Decimal text | `VarDecFromStr`, `VarBstrFromDec` | P3 |
| Not part of the conversion subset | `CreateErrorInfo`, `SetErrorInfo`, `CreateTypeLib2`, `LoadTypeLibEx` (COM platform services, W-02/portable-services): CalcVBA decides whether this library carries them | — |

CalcDb deliberately does not call `VarCat` or the bitwise `VarAnd`/`VarOr`/`VarXor`/`VarEqv`/`VarImp`/`VarNot`
(ACE's `&` formats under an explicit locale, its logical operators are not bitwise). VBA needs them; they are not
CalcDb's requirement. Later CalcDb additions (`VarParseNumFromStr`, `VarFormat*`, date functions) are added to the
list as CalcDb first calls them.

## Behaviours CalcDb relies on

Each row of the usage list says what CalcDb relies on. The ones that are easy to get wrong:

- **Locale.** Text conversions take the LCID given, never the thread's or the process's: CalcDb's oracle runs at
  LCID 7177 (en-ZA), with its own number and date grammar (`'1 2'`, `'(12)'`, `'&H10'`, `#2024-03-05#` as
  "2024/03/05"). The locale data a non-Windows build uses must give Windows's answers for the locales CalcDb asks;
  which locales those are is part of the agreement, not an open-ended NLS port.
- **Rounding and widening.** Halves to even in every integer conversion and in `\`/`Mod` operand rounding; Byte to
  Integer to Long widening on overflow, Long overflow to Double in `VarAdd`/`VarSub`/`VarMul`; Single / Single stays
  Single; Currency + Double is Currency; Date + Decimal is Decimal.
- **Failures.** DISP_E_TYPEMISMATCH, DISP_E_OVERFLOW (0/0 included), DISP_E_DIVBYZERO, E_INVALIDARG from `VarPow`, as
  oleaut32 returns them.
- **Exact payloads.** BSTR byte lengths, odd lengths and embedded NUL kept; all 96 Decimal magnitude bits and the
  scale; Single and Double bits.
- **Layout facts found by measurement** (CalcDb's `StandInComparisonTests`): `VariantInit` writes all 24 bytes;
  `SafeArrayPtrOfIndex` pairs index *i* with dimension *i* + 1 and the leftmost dimension varies fastest;
  `VARIANT_TRUE` to Byte is 255, not an overflow; `SafeArrayCreate` sets `FADF_HAVEVARTYPE` with the VARTYPE in the four
  bytes before the descriptor, or `FADF_HAVEIID` with IID_IUnknown or IID_IDispatch in the sixteen.

## How compatibility is checked

CalcDb's method, which we suggest the library adopts: the same calls run through the library and through Windows
oleaut32 in one Windows process, each allocation freed by its own allocator, and the bytes compared
([tests/CalcDb.Values.Tests/StandInComparisonTests.cs](../../tests/CalcDb.Values.Tests/StandInComparisonTests.cs)).
CalcDb can run its own suite against the library once it exists: its scalar kernel's 768 cases read ACE's answers
from retained records, and every operator in them goes through these functions.

## Until then: current stand-in boundary and explicit refusal inventory

CalcDb carries temporary C# stand-ins in [src/CalcDb.Values/Temporary/StandIns.cs](../../src/CalcDb.Values/Temporary/StandIns.cs), bound only where no `oleaut32.dll` loads, together with a machine-checked capability and ownership inventory in [src/CalcDb.Values/Portable/OffWindowsAutomationInventory.cs](../../src/CalcDb.Values/Portable/OffWindowsAutomationInventory.cs) (`W-02/offwin-automation-inventory`, `M-07`):
- **Supported & byte-verified against `oleaut32.dll`:** `BSTR` lifetime (including odd byte lengths and embedded NULs), `VariantInit` (zeroing all 24 bytes), scalar `VariantClear`/`VariantCopy`/`VariantCopyInd`, `SAFEARRAY` create/destroy/bounds/access/element ops, and profiled-LCID scalar conversions/arithmetic/comparisons.
- **Explicitly refused (`E_NOTIMPL` / `NotAvailableOnPlatform`, never approximated):** `VT_RECORD` (including `FADF_RECORD` arrays and `VT_BYREF|VT_RECORD`, with `VariantCopy`/`VariantClear` dead-code ordering fixed under `M-07` so `VT_RECORD` returns `NotAvailableOnPlatform` rather than `DISP_E_BADVARTYPE`), `VT_BYREF` indirection/nested `VT_BYREF` in conversion/arithmetic/comparison, non-zero conversion/comparison flags outside `{0, VARIANT_ALPHABOOL}` / `{0, NORM_IGNORECASE}`, unprofiled LCIDs (such as `ja-JP` `1041`), non-ASCII/embedded-NUL BSTR collation in `VarCmp`, locale-decimal-comma BSTR arithmetic, `VarFormat*`, and `LCMapStringEx` locale-specific transforms.

All temporary stand-ins are removed once the shared CalcVBA library satisfies `StandInComparisonTests` and the sealed 7-LCID corpus (`evidence/r-oleaut-locale-corpus/`) across `Win64`, `Linux LP64`, and `Wasm32 ILP32`.

## Open for the agreement

- Prioritized non-Windows LCID set beyond the 7 sealed corpus profiles (`en-ZA`, `en-US`, `en-GB`, `de-DE`, `fr-FR`, `tr-TR`, `ja-JP`).
- Whether COM platform services (`CreateErrorInfo`, `SetErrorInfo`, `CreateTypeLib2`, `LoadTypeLibEx`) live in this library or in `W-02/portable-services`.
- Exact `wasm32-ilp32` packaging (`Wasm32Variant` 16 B / `Wasm32SafeArray` 24 B linear-memory exports, one module vs linked into CalcVBA's) and `NetWasm` / Rust binding seam.
