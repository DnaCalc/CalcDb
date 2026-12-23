# COM Registration, LIBID, and Host Resolution Architecture

**Status:** Empirically verified on 64-bit Excel 16 Click-to-Run (2026-12-23); Book v1.2 candidate proposal (see [book-proposals.md](book-proposals.md), [activation-routes.md](activation-routes.md))  
**Scope:** Book II-13 §§2, 15–18 (`R-ACT-1`: `ACT-NAME`, `ACT-COEXIST`, `ACT-CLSID`, `ACT-SCOPE`)

---

## 1. Current State and Tension

CalcDb currently emits compatibility-LIBID type libraries beside `CalcDb.dll`:

- `CalcDb.DAO.tlb` — carrying ACE DAO 12.0's compatibility LIBID (`{4AC9E1DA-5BAD-4AC7-86E3-24F4CDCECA28}` `12.0`), Microsoft's interface IIDs, and Microsoft's coclass CLSIDs (`{CD7791B9-43FD-42C5-AE42-8DD2811F0419}`).
- `CalcDb.ADODB.tlb` — carrying ADODB 6.1's compatibility LIBID (`{B691E011-1797-432E-907A-4D8C69339129}` `6.1`), Microsoft's interface IIDs, and `msado15.dll`'s coclass CLSIDs (`{00000514-...}`, etc.).

Because these files reuse ACE's and ADODB's LIBIDs, [PerUserRegistration.cs](../../src/CalcDb.Com/Activation/PerUserRegistration.cs) must skip registering both `TypeLib` keys on any Windows machine where Office/ACE/MDAC is already present (`HKCR\TypeLib\{libid}` exists), because `LoadRegTypeLib` selects the highest minor version of a major version and would shadow ACE/ADO for the current user.

---

## 2. Adopted Dual-Pair TypeLib Architecture (Agreed 2026-12-23)

Generate **two pairs of type libraries** from the same `Dao.g.cs` / `Ado.g.cs` declarations, keeping **all COM interface IIDs identical** so vtable layout, `QueryInterface`, cross-apartment marshaling, and Excel `Range.CopyFromRecordset` stay invariant:

| Artifact | LIBID | Library Name | Coclass CLSIDs | Interface IIDs | Registration / Use |
| --- | --- | --- | --- | --- | --- |
| **`CalcDb.Dao.tlb`** *(default own)* | **CalcDb own LIBID** | `CalcDbDAO` | CalcDb own CLSIDs (`CalcDb.DBEngine`, `{D44A3A3E-...}`) | **Same DAO IIDs** | Registered under `HKCU` in default `own` mode; completely independent COM library running side-by-side with ACE |
| **`CalcDb.Adodb.tlb`** *(default own)* | **CalcDb own LIBID** | `CalcDbADODB` | CalcDb own CLSIDs (`CalcDb.Connection`, `Recordset`, `Command`, `Stream`, `Record`) | **Same ADODB IIDs** | Registered under `HKCU` in default `own` mode; completely independent COM library running side-by-side with MDAC |
| **`CalcDb.Dao.compat.tlb`** | Compatibility (`{4AC9E1DA-5BAD-4AC7-86E3-24F4CDCECA28}`) | `DAO` | Reference CLSIDs (`{CD7791B9-...}`) | **Same DAO IIDs** | Unregistered by default; used for in-process `GetTypeInfo`, DNA Calc fallback/override, SxS manifests, and opt-in `HKCU` `compat` switcher |
| **`CalcDb.Adodb.compat.tlb`** | Compatibility (`{B691E011-1797-432E-907A-4D8C69339129}`) | `ADODB` | Reference CLSIDs (`{00000514-...}`, …) | **Same ADODB IIDs** | Unregistered by default; used for in-process `GetTypeInfo`, DNA Calc fallback/override, SxS manifests, and opt-in `HKCU` `compat` switcher |

DAO and ADODB remain two separate libraries in both pairs because they share top-level type names (`Recordset`, `Field`, `Fields`, `Error`, `Errors`, `Property`, `Properties`, `Parameter`, `Parameters`).

---

## 3. Three Registration / Resolution Scenarios

### Scenario 1 — Windows Default (`own`): Standalone Independent COM Library
- Writes **only** to `HKCU\Software\Classes` (tracked under `HKCU\Software\CalcDb\Registration`, never touching `HKLM` or Office/ACE keys).
- Registers CalcDb's own ProgIDs/CLSIDs (`CalcDb.DBEngine`, `CalcDb.Connection`, …) and `CalcDb.Dao.tlb` / `CalcDb.Adodb.tlb`.
- Writes `Interface\{iid}` marshaling keys only where absent in `HKCR` (reusing ACE/MDAC's identical IID marshaling when installed; providing complete marshaling on ACE-free Windows).
- Any COM client (Excel VBA, .NET, PowerShell, VBScript) can load CalcDb normally and even run CalcDb and ACE side-by-side inside the same process and VBA project.

### Scenario 2 — Unmodified VBA Add-Ins on Windows (Two Clean Paths)
1. **Inside DNA Calc / CalcVBA (`PreferAce` default):**
   - Windows default resolves `{4AC9E1DA-5BAD-4AC7-86E3-24F4CDCECA28}` / `{B691E011-1797-432E-907A-4D8C69339129}` to real `ACEDAO.DLL` / `msado15.dll` when installed.
   - If ACE is absent (`TYPE_E_LIBNOTREGISTERED` / `REGDB_E_CLASSNOTREG`), DNA Calc transparently falls back to unregistered `CalcDb.Dao.compat.tlb` + CalcDb's in-process factory.
   - An explicit host configuration switch (`PreferCalcDb` / `CalcDbOnly`) routes `ACEDAO` to CalcDb in-process on ACE-present Windows without touching the Windows Registry.
2. **Inside real Microsoft Excel (`HKCU` Reversible Compatibility Switcher, opt-in `compat`):**
   - External manifests cannot redirect Click-to-Run `EXCEL.EXE` (embedded signed manifest + existing default activation context + `LoadRegTypeLib` registry resolution).
   - Instead, an explicit opt-in `HKCU` switcher mode (`compat`) writes `HKCU\Software\Classes` overrides for `{CD7791B9-...}` / `{4AC9E1DA-...}` (and optionally ADODB) plus a recorded `HKCU\Software\CalcDb\Registration\CompatMode = 1` marker checked by `ActivationProfile.Resolve`, enabling unmodified Excel VBA add-ins (like YahooFinance) to run directly on CalcDb.
   - Switching back to `own` or `off` deletes every recorded `HKCU` override key, cleanly restoring real ACE on the next Excel restart.

### Scenario 3 — Linux / macOS / WASM (Cross-Platform Compatible Runtime)
- No Windows Registry exists; `DNA Calc` / `CalcVBA`'s in-process metadata catalog registers CalcDb as the provider for **both** Microsoft's compatibility LIBIDs/ProgIDs (`DAO.DBEngine.120`, `ADODB.*`) **and** CalcDb's own LIBIDs/ProgIDs (`CalcDbDAO`, `CalcDb.DBEngine`, …).
- Both unmodified Excel workbooks referencing `ACEDAO` and new code targeting `CalcDbDAO` run identically across platforms.

---

## 4. Empirical Verification on 64-Bit Excel 16 Click-to-Run (2026-12-23)

All six tests ran on an isolated private desktop (`EXCEL.EXE /x` 64-bit Click-to-Run, `HKCU`-only, restoring every registry key cleanly afterward):

| Test | Setup | Verified Outcome | Loaded DLLs |
| --- | --- | --- | --- |
| **A2 (Own standalone)** | `CalcDb.Dao.tlb` (`CalcDbDAO`, own LIBID/CLSID, same DAO IIDs) registered in `HKCU` | `New CalcDbDAO.DBEngine` opened `Yahoo.mdb`, `RecordCount = 2409`, `TypeName(rs) = "Recordset2"`, `Range("A1").CopyFromRecordset(rs, 5)` copied `5` rows (`^300400-ILS-GRTR`, `MSCI ISRAEL GRTR ILS`). | `CalcDb.dll` only (`ACEDAO.DLL` never loaded) |
| **B (Dual-reference coexistence)** | Both Microsoft `DAO` (`ACEDAO.DLL`) and `CalcDbDAO` (`CalcDb.Dao.tlb`) checked in the **same** VBA project | VBE7 compiled and ran cleanly with identical interface IIDs across both TypeLibs. Both engines ran side-by-side (`aceVer = 16.0`, `calcVer = 16.0`); bidirectional cross-assignment succeeded (`DAO.Recordset ← CalcDbDAO.Recordset` and `CalcDbDAO.Recordset ← DAO.Recordset` both returned `^300400-ILS-GRTR`); `CopyFromRecordset` succeeded for both (`2` rows each). | Both `ACEDAO.DLL` and `CalcDb.dll` |
| **C (`HKCU` compat override vs Office C2R)** | `HKCU\Software\Classes` overriding CLSID `{CD7791B9-...}` → `CalcDb.dll` + TypeLib `{4AC9E1DA-...}` → `CalcDb.Dao.compat.tlb` | **`HKCU` beat Office 16 Click-to-Run:** Excel resolved `DAO` to `CalcDb.Dao.compat.tlb` and loaded `CalcDb.dll` (not `ACEDAO.DLL`). `DllGetClassObject` returned `0x80040111` strictly due to CalcDb's own `ActivationProfile.Resolve` guard (`ActivationRole.Compatibility => HostAnchor.Active`). | `CalcDb.dll` only (`ACEDAO.DLL` never loaded) |
| **F (`CLSID`-only `HKCU` override)** | `HKCU` overriding only CLSID `{CD7791B9-...}` → `CalcDb.dll`, leaving ACE's TypeLib key untouched | VBE7 read TypeLib metadata from `ACEDAO.DLL` without loading it as a COM server, and `New DAO.DBEngine` loaded `CalcDb.dll` directly. | `CalcDb.dll` only (`ACEDAO.DLL` never loaded) |
| **D & E (VBE7 `.xlsm` caching roundtrip)** | Saved `TestD.xlsm` under ACE → switched `HKCU` to compat → reopened without recompile. Saved `TestE.xlsm` under `HKCU` compat (`CalcDb.Dao.compat.tlb`) → deleted `HKCU` override → reopened with `.tlb` on disk (E2) and deleted (E3). | **Zero stale `.xlsm` cache poisoning across restarts:** On every fresh `EXCEL.EXE` launch, VBE7 ignored the stored path in `.xlsm` and re-resolved `{4AC9E1DA-5BAD-4AC7-86E3-24F4CDCECA28} c.0` via `HKCR` (`IsBroken = False`): ACE → `CalcDb.Dao.compat.tlb` in D2, and `CalcDb.Dao.compat.tlb` → `ACEDAO.DLL` in both E2 and E3 (`ver = 16.0`, `code = ^300400-ILS-GRTR`, `CalcDb.dll` never loaded). | Exact expected DLL in every phase |

*Operational note:* An already-running `EXCEL.EXE` process retains whichever TypeLib/DLL it has loaded until restarted; switching `own` ↔ `compat` takes effect cleanly on the next Excel launch.
