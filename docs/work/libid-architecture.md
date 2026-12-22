# COM Registration, LIBID, and Host Resolution Architecture

**Status:** Design analysis & Book v1.2 candidate proposal (see [book-proposals.md](book-proposals.md), [activation-routes.md](activation-routes.md))  
**Scope:** Book II-13 §§2, 15–18 (`R-ACT-1`: `ACT-NAME`, `ACT-COEXIST`, `ACT-CLSID`, `ACT-SCOPE`)

---

## 1. Current State and Tension

CalcDb currently builds two type libraries beside `CalcDb.dll`:

- `CalcDb.DAO.tlb` — carrying ACE DAO 12.0's compatibility LIBID (`{4AC9E1DA-68C4-4835-94C1-997757CCC29A}` `12.0`), Microsoft's interface IIDs, and Microsoft's coclass CLSIDs (`{CD7791B9-...}`).
- `CalcDb.ADODB.tlb` — carrying ADODB 6.1's compatibility LIBID (`{B691E011-1797-432E-907A-4D8C69339129}` `6.1`), Microsoft's interface IIDs, and `msado15.dll`'s coclass CLSIDs (`{00000514-...}`, etc.).

Because these files reuse ACE's and ADODB's LIBIDs, [PerUserRegistration.cs](../../src/CalcDb.Com/Activation/PerUserRegistration.cs) must skip registering both `TypeLib` keys on any Windows machine where Office/ACE/MDAC is already present (`HKCR\TypeLib\{libid}` exists), because `LoadRegTypeLib` selects the highest minor version of a major version and would shadow ACE/ADO for the current user.

This creates a practical gap for explicit COM clients (such as Excel VBA):
1. Per-user registration registers CalcDb's own ProgIDs and CLSIDs (`CalcDb.DBEngine`, `CalcDb.Connection`, etc.), enabling late-bound `CreateObject("CalcDb.DBEngine")`, but registers **no type library** on machines that have Office/ACE installed — so Excel `Tools → References` cannot list CalcDb for early binding.
2. Conversely, referencing a compatibility-LIBID `.tlb` (`CalcDb.DAO.tlb`) binds `New DAO.DBEngine` to ACE's CLSID `{CD7791B9-...}`, which activates `ACEDAO.DLL` unless an activation context (`CalcDb.Compat.manifest`) or process-wide `CoRegisterClassObject` intercepts it.

---

## 2. Recommended Dual-Track TypeLib Architecture

The cleanest separation keeps **interface IIDs identical** (same binary COM object model and vtable layout) while separating **explicit own-identity registration** from **host-controlled compatibility substitution**:

| Artifact | LIBID | Library Name | Coclass CLSIDs | Interface IIDs | Registry Policy (`HKCU`) | Primary Use |
| --- | --- | --- | --- | --- | --- | --- |
| `CalcDb.OwnDAO.tlb` | **CalcDb own LIBID** | `CalcDbDAO` | CalcDb own CLSIDs (`CalcDb.DBEngine`) | **Same DAO IIDs** | Always safe to register per-user (zero LIBID collision with ACE) | Excel VBA `Tools → References → CalcDb DAO 12.0 Object Library`; explicit early binding (`Dim eng As New CalcDbDAO.DBEngine`) |
| `CalcDb.OwnADODB.tlb` | **CalcDb own LIBID** | `CalcDbADODB` | CalcDb own CLSIDs (`CalcDb.Connection`, `Recordset`, `Command`, `Stream`, `Record`) | **Same ADODB IIDs** | Always safe to register per-user (zero LIBID collision with MDAC) | Excel VBA `Tools → References → CalcDb ActiveX Data Objects 6.1 Library`; explicit early binding |
| `CalcDb.DAO.tlb` | Compatibility (`{4AC9E1DA-...}`) | `DAO` | Reference CLSIDs (`{CD7791B9-...}`) | **Same DAO IIDs** | **Never overwrites ACE**; unregistered when ACE is present | In-process `GetTypeInfo`, `CalcDb.Compat.manifest`, and DNA Calc / CalcVBA fallback or opt-in override |
| `CalcDb.ADODB.tlb` | Compatibility (`{B691E011-...}`) | `ADODB` | Reference CLSIDs (`{00000514-...}`, ...) | **Same ADODB IIDs** | **Never overwrites MDAC**; unregistered when MDAC is present | In-process `GetTypeInfo`, `CalcDb.Compat.manifest`, and DNA Calc / CalcVBA fallback or opt-in override |

### Why Two Separate Own-Identity Libraries (`CalcDbDAO` and `CalcDbADODB`)
DAO and ADODB define colliding top-level type names (`Recordset`, `Field`, `Fields`, `Error`, `Errors`, `Property`, `Properties`, `Parameter`, `Parameters`). Combining them into one TypeLib would either force renamed types (breaking drop-in source compatibility) or collide. Shipping two separate own-LIBID libraries preserves every type name (`CalcDbDAO.Recordset`, `CalcDbADODB.Recordset`) and mirrors Microsoft's split.

### Interface Marshaling (`HKCR\Interface\{iid}\TypeLib`) Invariant
Because every COM IID maps to a single `Interface\{iid}\TypeLib` entry in `HKCR`:
- **Windows with ACE/MDAC installed:** `HKCR\Interface\{iid}\TypeLib` already points to Microsoft's registered `DAO`/`ADODB` TypeLib, which declares the exact same IID and vtable layout. `PerUserRegistration` leaves existing `Interface\{iid}` keys untouched (`ACT-COEXIST`), and cross-apartment marshaling (`PSOAInterface`) works cleanly for both ACE and CalcDb objects (already verified in `PerUserRegistrationTests`).
- **Windows without ACE installed:** `PerUserRegistration` writes missing `Interface\{iid}` keys pointing to CalcDb's registered `CalcDb.OwnDAO.tlb` / `CalcDb.OwnADODB.tlb`, enabling full cross-apartment marshaling without ACE on the machine.

---

## 3. DNA Calc / CalcVBA Host Resolution Policy

In DNA Calc (`CalcVBA` host, `calcvba-com` + `calcvba-symbol` + `calcvba-host`), a workbook or VBA project typically carries an existing TypeLib reference to Microsoft's compatibility LIBID (`{4AC9E1DA-68C4-4835-94C1-997757CCC29A}` for `ACEDAO` or `{B691E011-1797-432E-907A-4D8C69339129}` for `ADODB`).

Resolution is controlled by an explicit host engine policy without touching the Windows registry:

1. **Windows Default (`PreferAce`):**
   - `calcvba-com` (`windows_typelib_loader.rs`) resolves `{4AC9E1DA-...}` / `{B691E011-...}` via standard `LoadRegTypeLib` and activates real `ACEDAO.DLL` / `msado15.dll` via standard `CoCreateInstance`.
   - If ACE is **not installed** on that Windows machine (`LoadRegTypeLib` / `CoCreateInstance` fails with `TYPE_E_LIBNOTREGISTERED` or `REGDB_E_CLASSNOTREG`), the host transparently falls back to CalcDb: loading the unregistered `CalcDb.DAO.tlb` / `CalcDb.ADODB.tlb` by path (`LoadTypeLibEx`) and instantiating CalcDb's in-process factory directly (or via process-scoped `CoRegisterClassObject` / host binding).
2. **Non-Windows Platforms (`Linux`, `macOS`, `WASM` — `CalcDbOnly`):**
   - `calcvba-symbol` (`CatalogTypeLibResolver`) resolves the compatibility LIBID against CalcDb's built-in TypeLib metadata catalog, and object creation routes directly to CalcDb's native/managed/WASM ABI without COM registry dependency.
3. **Explicit Windows Override (`PreferCalcDb` / `CalcDbOnly`):**
   - For testing, CI, or deterministic deployment on Windows hosts where ACE is installed, DNA Calc can opt into loading CalcDb in-process to satisfy `{4AC9E1DA-...}` / `{B691E011-...}` via `LoadTypeLibEx(CalcDb.DAO.tlb)` + direct CalcDb factory dispatch, leaving system ACE completely untouched for all other processes.

---

## 4. Empirical Verification Required Before Locking Book v1.2

Before emitting `CalcDb.OwnDAO.tlb` / `CalcDb.OwnADODB.tlb` and updating Book II-13 in v1.2, run one focused live verification on Windows 11 with 64-bit Excel:

1. **Single-reference test (Excel VBA):** Register `CalcDb.OwnDAO.tlb` per-user (`HKCU`), open Excel `Tools → References`, check `CalcDb DAO 12.0 Object Library`, compile `Dim eng As New CalcDbDAO.DBEngine`, `Dim db As CalcDbDAO.Database`, `Dim rs As CalcDbDAO.Recordset`, open `Yahoo.mdb`, run `MoveLast`/`GetRows`/`IndexLoop`, and pass `rs` to `Worksheet.Range("A1").CopyFromRecordset rs`. Confirm `ACEDAO.DLL` never loads.
2. **Dual-reference coexistence test (Excel VBA):** In the **same** VBA project, check **both** `Microsoft Office 16.0 Access database engine Object Library` (`DAO`) and `CalcDb DAO 12.0 Object Library` (`CalcDbDAO`). Verify:
   - Whether VBE7 compiles cleanly when both TypeLibs define interfaces with identical IIDs (`_DBEngine`, `Database`, `Recordset`).
   - Whether a `CalcDbDAO.Recordset` can be assigned to a `DAO.Recordset` variable (same IID `QueryInterface`) and vice versa without VBE7 rejecting duplicate IID declarations in two referenced TypeLibs.
   - If VBE7 flags any duplicate-IID conflict under dual reference, measure the exact VBE7 behavior and evaluate whether `CalcDb.OwnDAO.tlb` should use `importlib` when ACE is present or keep standalone interface definitions (note: single-reference projects — the real-world target — have only one checked).
3. **ACE-free Windows test (or isolated HKCR test):** Verify per-user registration writes `Interface\{iid}\TypeLib` pointing to `CalcDb.OwnDAO.tlb` when ACE is absent, and verify STA↔MTA marshaling (`PSOAInterface`) succeeds without `ACEDAO.DLL`.
