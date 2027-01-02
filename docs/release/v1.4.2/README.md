# CalcDb v1.4.2 — Windows x64 Release Bundle

**CalcDb** is a clean-room, MIT-licensed, ACE/Jet-compatible Access database engine (`.accdb` and `.mdb`) exposing full 64-bit COM **DAO**, **ADO/ADOX/MSPersist**, **OLE DB**, and **ODBC 3.8** surfaces.

`CalcDb 1.4 DAO Object Library` (`CalcDb.Dao.tlb`) is a **complete, standalone DAO object library** containing every DAO type, interface, enum, and constant (`DBEngine`, `Workspace`, `Database`, `Recordset`, `TableDef`, `QueryDef`, `Field`, `Index`, `Relation`, `dbOpenSnapshot`, `dbFailOnError`, `dbLangGeneral`, `dbVersion120`, etc.). You do **not** need Microsoft Access or ACE installed to use it, and installing CalcDb registers per-user (`HKCU` only — no admin rights, never modifies `HKLM`, and never interferes with Office or ACE).

### What's new in v1.4.2

- **Principled `NotModelled` Completeness (`M1`–`M5`, grounded in `r-q125`–`r-q130`, `5,706` sealed ACE 16 captures):**
  - **`M1` SQL Clauses (`r-q125`):** Recursive join-tree binder (`ACE 3296`), preserved-side `ON`/`WHERE` scoping (`ACE 3072`), general `GROUP BY` expressions, `HAVING` without `GROUP BY`, positional `ORDER BY N`, action subqueries (`SET`/`VALUES`) & joined/derived `UPDATE`/`DELETE` (incl. `LEFT JOIN` NULL-extended `DELETE SPk.*` → `RecordsAffected=1`, `0` deleted), and `[SELECT ...].` / `db.table` syntax.
  - **`M2-core` Ordering, Aggregates & `UNION` (`r-q126`):** Cross-type `RelationalOrder`/`RelationalHash` Decimal congruence, mixed-VT aggregate coercion (`""` treated as `Null` in both `MIN` and `MAX`), full `UNION`/`UNION ALL` type unification & Decimal rescaling (`3761`), and `UNION ALL` row-failure delivery (`Snapshot`/`Dynaset`/`ForwardOnly` `GetRows` good-prefix stop & `MovePrevious` skip).
  - **`M3-core` DAO/ADO Cursors & `GetString` (`r-q127` & `r-q130`):** Shared `DaoChunkReader` & `DaoPositionController`, unified DAO `Collect` error-source policy (`DAO.Recordset` vs `DAO.Field`, no `IErrorInfo`), non-bookmark `DAO-position` edge states, `ADODB.Recordset.Open(actionSql)` across DML/DDL/`Command`/saved action QueryDefs (`adStateClosed`, refusing `adExecuteNoRecords` `0x800A0BB9`), `Connection.Properties("Jet OLEDB:Page Timeout")` put/get/close validation (`0x80040E21`/`0x800A0D5D`/`0x800A0D5C`) + live session propagation, and `ADODB.Recordset.GetString` scalar/binary formatting (`Double`, `Single`, `Currency`, `Decimal`, `Date`, `YesNo` `"0"`/`"-1"`, `Binary` → `NullExpr`, `GUID`).
  - **`M4-targeted` Constraints & Uniform `DROP CONSTRAINT` (`r-q128`):** 1–3 column `UNIQUE` and `FOREIGN KEY` constraints (`Long`, `Text`, `DateTime`, `Currency`, `Double`, `Guid`), ADO `ON UPDATE`/`ON DELETE CASCADE` vs DAO `3289`, orphan FK DDL `3379` + deferred `MSysObjects`/`MSysACEs` rollback-counter flush, ACE's `.rAB..rPB` little-endian base-16 parent logical index naming, and uniform `DROP CONSTRAINT` across DAO/SQL/ADO verified byte-for-byte outside `CatalogDate`.
  - **`M5` Expressions, Functions & Coercions (`r-q129`):** Unified VARIANT type-tag table (`VarType`/`TypeName`/`IsDate`/`IsNumeric`), 5-context function & parameter-marker availability matrix (`ValidationRule`/`DefaultValue`/`Find`/`Query`/`Calculated`, cleanly refusing ACE 16's `FindFirst("CLng = ?")` `0xC0000005` crash), complete `DomainEvaluator` (`DFirst`/`DLast`/`DStDev`/`DVar`), `InStr`/`Replace` bounds, and `Scalar.*` coercions & `StoredDecimal` arithmetic.
- **Large-File Mode Prefix-Compressed Index Leaf-Split Fix (`gqv4` + `r-q130`):** Two-tier index leaf prefix policy, general `2..K`-leaf split fallback, `A-04` 64 GiB `RowId` suffix audit, and exact ACE 16 uncovered-start 2-leaf capacity-cap split parity (`278` entries `prefix=0` + remaining under original `prefix=11`) across ACCDB and Jet 4 MDB.
- **Remaining COM Performance Tails (`W226-Win` Phase L1B + `TryStandCurrentRowId`):**
  - Deferred `ReadOnlyFirstView` overlay, `HasAnyPendingExternalPages` fast-path, raw Page 0 open capture (eliminating phantom `dbPageTimeout` refreshes), and `PreboundSelectMetadata` caching cut `qdf-param-loop-1000` managed allocations by **`-89%`** (`192.5 → 21.1 KB/iter`, `rowBinds 80 → 40/iter`) and cut 100k × 10 Dynaset `GetRows` wall time by **`-31%`** (`DirectBaseGetRows`, `0.00 MB` `GetRows` alloc).
  - Zero-decode `SelectCursor.TryStandCurrentRowId` wired into contested deferred/epoch snapshots.
- ***The Book of CalcDb* `v1.4` (`book-v1.4`):** Cut with `RC-67`–`RC-71` and `book-manifest.v1.4.json` (`0` warnings, `0` errors), ready for the peer Rust implementation (`O-RUST-PEER`).
- **All `v1.4.0` / `v1.4.1` capabilities included:** Complete `W-14B` query-engine cutover & compiled `ExpressionProgram` VM (`0` shims), Family 1–4 spillable operators, on-demand `64 MiB` `LazySqlTempStore`, cross-surface `PreparedPlanCache`, `CalcDb 1.4` standalone TypeLibs (preserving `DBEngine.Version = "16.0"`), 64 GiB Large-File Mode (`CalcDbLargeFile`), OLE DB & ODBC 3.8, and cross-process `.laccdb`/`.ldb` & Linux OFD locking.

---

## Installation (64-bit Windows / 64-bit Excel)

1. **Extract** this archive to a permanent local folder, for example:
   ```text
   C:\Tools\CalcDb-v1.4.2\
   ```
   *(Keep `CalcDb.dll` and the `.tlb` files together in this folder; Excel loads them directly from here.)*

2. **Register per-user (`HKCU` only)** from a 64-bit PowerShell prompt in that folder:
   ```powershell
   .\install.ps1
   ```
   *(If PowerShell blocks local scripts, run: `powershell -ExecutionPolicy Bypass -File .\install.ps1`)*

3. **Check status or uninstall cleanly at any time:**
   ```powershell
   .\install.ps1 -Status
   .\uninstall.ps1
   ```

---

## Scenario 1: Trying CalcDb in an Existing ACE DAO Project

How much you need to change depends on how your existing VBA code references DAO:

### A. Your code uses unqualified DAO names (`Database`, `Recordset`, `DBEngine`, `dbOpenSnapshot`) — **0 code changes**

1. Open the VBA Editor (`Alt+F11`) → **Tools → References…**
2. **Uncheck** `Microsoft Office 16.0 Access database engine Object Library`.
3. **Check** **`CalcDb 1.4 DAO Object Library`**.

Because `CalcDbDAO.DBEngine` carries the same global application-object flags as ACE's `DAO.DBEngine`, unqualified `Database`, `Recordset`, `TableDef`, `QueryDef`, `db*` constants, `DBEngine.OpenDatabase(...)`, and `OpenDatabase(...)` all resolve to CalcDb automatically with **no source edits** — and the workbook no longer depends on Microsoft ACE.

### B. Your code uses `DAO.` prefixes everywhere (`DAO.Database`, `DAO.Recordset`, …) — **1-line swap** (fastest trial when ACE is installed)

Because CalcDb implements the **exact same COM interface IIDs and vtables** as ACE DAO, a CalcDb engine assigns directly into an existing `DAO.DBEngine` variable. Every `Database`, `Recordset`, `TableDef`, `QueryDef`, and `Field` it creates runs inside `CalcDb.dll` at full early-bound speed (`ACEDAO.DLL` is never loaded), while every `DAO.*` declaration in your project stays untouched.

- Keep `Microsoft Office 16.0 Access database engine Object Library` checked.
- Change **only where the engine is created**:

```vba
' Before:
Dim eng As DAO.DBEngine
Set eng = New DAO.DBEngine          ' or CreateObject("DAO.DBEngine.120")

' After (no extra VBA reference required):
Dim eng As DAO.DBEngine
Set eng = CreateObject("CalcDb.DBEngine")
```

If your code calls the global `DBEngine` singleton directly (`DBEngine.OpenDatabase(...)`, `DBEngine.Workspaces(0)`, `DBEngine.CompactDatabase(...)`) across many modules, you can intercept all of them without editing existing modules by adding one small standard module:

```vba
Option Explicit

Private mEngine As DAO.DBEngine

Public Property Get DBEngine() As DAO.DBEngine
    If mEngine Is Nothing Then Set mEngine = CreateObject("CalcDb.DBEngine")
    Set DBEngine = mEngine
End Property
```

*(Note: this keeps the compile-time ACE type-library reference, so it is for machines that have ACE installed. Bare global `OpenDatabase(...)` without `DBEngine.`, explicit `DAO.DBEngine` / `New DAO.DBEngine` / `New DAO.TableDef`, and `CreateObject("DAO.DBEngine.120")` still need to go through your `DBEngine` helper.)*

### C. Your code uses `DAO.` prefixes and you want **zero ACE dependency** (runs on ACE-free PCs)

1. In **Tools → References…**, uncheck `Microsoft Office 16.0 Access database engine Object Library` and check **`CalcDb 1.4 DAO Object Library`**.
2. Run one VBA Editor Find & Replace (`Ctrl+H`, Scope: **Current Project**):
   - Find: `DAO.` → Replace with: `CalcDbDAO.`
   - *(If any late-bound creation exists, replace `"DAO.DBEngine.120"` with `"CalcDb.DBEngine"`.)*

---

## Scenario 2: Starting a New Project with CalcDb (Easy to Switch to ACE DAO Later)

If you are starting a new Excel VBA project on CalcDb and want the option to switch back to Microsoft ACE DAO cleanly if you ever hit a snag:

1. In **Tools → References…**, check **only** **`CalcDb 1.4 DAO Object Library`** (do not check ACE DAO).
2. Write **unqualified DAO types and constants** (`Database`, `Recordset`, `DBEngine`, `dbOpenSnapshot`, `dbFailOnError`, `dbLangGeneral`, `dbVersion120`):

```vba
Option Explicit

Public Sub ReadOrders()
    Dim db As Database
    Dim rs As Recordset

    Set db = DBEngine.OpenDatabase("C:\Data\Orders.accdb", False, True)
    Set rs = db.OpenRecordset("SELECT OrderId, Customer, Total FROM Orders ORDER BY OrderId", dbOpenSnapshot)

    ActiveSheet.Range("A2").CopyFromRecordset rs

    rs.Close
    db.Close
End Sub
```

3. **Switching to ACE DAO later takes 0 code changes:** simply uncheck `CalcDb 1.4 DAO Object Library` and check `Microsoft Office 16.0 Access database engine Object Library` in **Tools → References…**.

*(Tip: if the same workbook also references `ADODB` — which defines its own `Recordset` and `Field` — either place `CalcDb 1.4 DAO Object Library` above `ADODB` in the References priority list, or qualify with `CalcDbDAO.` and switch back later with a single `Ctrl+H` from `CalcDbDAO.` to `DAO.`.)*

---

## Other Usage Modes

### Late Binding (Zero VBA References Required)

```vba
Option Explicit

Public Sub LateBoundExample()
    Dim eng As Object
    Dim db As Object
    Dim rs As Object

    Set eng = CreateObject("CalcDb.DBEngine")
    Set db = eng.OpenDatabase("C:\Data\Orders.accdb", False, True)
    Set rs = db.OpenRecordset("SELECT TOP 5 * FROM Orders", 4) ' 4 = dbOpenSnapshot

    Do While Not rs.EOF
        Debug.Print rs.Fields(0).Value
        rs.MoveNext
    Loop

    rs.Close
    db.Close
End Sub
```

### Explicit ADO (`CalcDbADODB` or Late-Bound `CalcDb.Connection`)

Check **`CalcDb 1.4 ActiveX Data Objects Library`** (`CalcDbADODB`) in **Tools → References…** (or use `CreateObject("CalcDb.Connection")` for late binding):

```vba
Option Explicit

Public Sub AdoQueryExample()
    Dim cn As New CalcDbADODB.Connection
    Dim rs As CalcDbADODB.Recordset

    cn.Open "Provider=Microsoft.ACE.OLEDB.12.0;Data Source=C:\Data\Orders.accdb;"
    Set rs = cn.Execute("SELECT COUNT(*) AS Cnt FROM Orders")
    Debug.Print "Rows =", rs.Fields("Cnt").Value

    rs.Close
    cn.Close
End Sub
```

*(CalcDb's ADO accepts `Provider=Microsoft.ACE.OLEDB.12.0`, `Provider=Microsoft.ACE.OLEDB.16.0`, `Provider=MSPersist`, and connectionless Recordsets/Streams.)*

### Running CalcDb and ACE DAO Side-by-Side (A/B Comparison)

Because `CalcDb.Dao.tlb` uses CalcDb's own LIBID and coclass CLSIDs while sharing identical DAO interface IIDs, you can also check both `Microsoft Office 16.0 Access database engine Object Library` (`DAO`) and `CalcDb 1.4 DAO Object Library` (`CalcDbDAO`) in the same VBA project to compare results side-by-side:

```vba
Option Explicit

Public Sub CompareAceAndCalcDb()
    Dim aceEng As New DAO.DBEngine
    Dim calcEng As New CalcDbDAO.DBEngine
    Dim aceDb As DAO.Database, calcDb As CalcDbDAO.Database
    Dim aceRs As DAO.Recordset, calcRs As CalcDbDAO.Recordset

    Set aceDb = aceEng.OpenDatabase("C:\Data\Orders.accdb", False, True)
    Set calcDb = calcEng.OpenDatabase("C:\Data\Orders.accdb", False, True)

    Set aceRs = aceDb.OpenRecordset("SELECT COUNT(*) FROM Orders", DAO.dbOpenSnapshot)
    Set calcRs = calcDb.OpenRecordset("SELECT COUNT(*) FROM Orders", CalcDbDAO.dbOpenSnapshot)

    Debug.Print "ACE count    =", aceRs.Fields(0).Value
    Debug.Print "CalcDb count =", calcRs.Fields(0).Value

    aceRs.Close: aceDb.Close
    calcRs.Close: calcDb.Close
End Sub
```

---

## Importing and Running the Included VBA Examples

Three ready-to-import VBA modules are included in `examples\` (they use explicit `CalcDbDAO.` / `CalcDbADODB.` qualifiers so they compile cleanly even in workbooks that also reference `DAO` or `ADODB`):

| File | VBA Reference Needed | What It Demonstrates |
| --- | --- | --- |
| `examples\CalcDbVbaQuickStart.bas` | `CalcDb 1.4 DAO Object Library` | `QuickStart_CreateAndQuery`, `QuickStart_CopyToWorksheet`, `QuickStart_LateBound`, `QuickStart_SideBySideWithAce` |
| `examples\CalcDbVbaSmokeTest.bas` | `CalcDb 1.4 DAO Object Library` | `RunCalcDbSmokeTest` — 8 end-to-end checks (CRUD, `Seek`, parameterized `QueryDef`, transactions, `CompactDatabase`, optional ACE cross-read) |
| `examples\CalcDbAdoExample.bas` | `CalcDb 1.4 ActiveX Data Objects Library` | `AdoExample_EarlyBound` (parameterized `Command` + `Recordset`) and `AdoExample_LateBound` |

To import a module into Excel:

1. Press `Alt+F11` in 64-bit Excel.
2. Add the required reference via **Tools → References…**
3. Choose **File → Import File…** and select a `.bas` file from `examples\`.
4. Open the Immediate Window (`Ctrl+G`) and run a macro via `Alt+F8` (or `F5` inside a `Sub`).

---

## COM Identity Reference (Registered by `install.ps1`)

### Type Libraries (`HKCU\Software\Classes\TypeLib`)

| File | Library Name | LIBID | Version | VBA `Tools → References` Display Name |
| --- | --- | --- | --- | --- |
| `CalcDb.Dao.tlb` | `CalcDbDAO` | `{8F1A6C2E-9D41-4E53-B712-3A94D0C8E601}` | `12.0` (`c.0`) | `CalcDb 1.4 DAO Object Library` |
| `CalcDb.Adodb.tlb` | `CalcDbADODB` | `{8F1A6C2E-9D41-4E53-B712-3A94D0C8E602}` | `6.1` (`6.1`) | `CalcDb 1.4 ActiveX Data Objects Library` |

### Creatable COM Classes (`HKCU\Software\Classes\CLSID` and ProgIDs)

| ProgID | CLSID | Description |
| --- | --- | --- |
| `CalcDb.DBEngine` | `{D44A3A3E-4FD9-4426-A7B7-8351E8421EBF}` | `CalcDb 1.4 DAO DBEngine` |
| `CalcDb.Connection` | `{B29F5595-8BF1-4AA8-9397-1F2F10F3A101}` | `CalcDb 1.4 ADO Connection` |
| `CalcDb.Recordset` | `{892D19AC-84CA-4F73-8A3E-00B7C066245A}` | `CalcDb 1.4 ADO Recordset` |
| `CalcDb.Command` | `{7AF35BF5-1686-4FB7-AA3E-9DC4EF68ECD5}` | `CalcDb 1.4 ADO Command` |
| `CalcDb.Stream` | `{95C5FB19-3B72-4FFA-868F-12A68495FF37}` | `CalcDb 1.4 ADO Stream` |
| `CalcDb.Record` | `{2CA37905-9986-469E-8E8D-8E14E85E606E}` | `CalcDb 1.4 ADO Record` |
| `CalcDb.OLEDB.12.0` | `{E8C7F4D1-7A2B-4E93-9C41-6B8D2A15F012}` | `CalcDb 1.4 OLE DB Provider` |

All classes use `ThreadingModel = Apartment` (STA). `DBEngine.Version` reports `"16.0"` for ACE DAO compatibility.

---

## Optional Files in This Bundle (Not Registered by `install.ps1`)

The archive also includes `CalcDb.Dao.compat.tlb`, `CalcDb.Adodb.compat.tlb`, `CalcDb.Own.manifest`, and `CalcDb.Compat.manifest`. These are provided only for advanced registration-free SxS manifest activation and host-embedding scenarios (such as DNA Calc). They are **not** registered by `install.ps1`.

---

## Troubleshooting

- **64-bit Excel is required.** `CalcDb.dll` is a native Windows x64 (`amd64`) module. 32-bit Office / 32-bit Excel cannot load 64-bit in-process COM DLLs. Check **File → Account → About Excel** to confirm 64-bit Excel.
- **Keep the extracted folder in place.** Per-user registration records the full path to `CalcDb.dll`, `CalcDb.Dao.tlb`, and `CalcDb.Adodb.tlb`. If you move the folder, run `.\install.ps1` again from the new location (it replaces the previous recorded registration cleanly).
- **Restart Excel after installing, moving, or uninstalling.** An already-running `EXCEL.EXE` caches loaded type libraries and DLLs until it is closed and restarted.
- **Verify file integrity.** Every file in this bundle is listed in `SHA256SUMS.txt`. You can verify hashes in PowerShell with `Get-FileHash <file> -Algorithm SHA256`.
- **Clean removal.** Run `.\uninstall.ps1` before deleting the extracted folder. It deletes only the exact `HKCU` keys created by `install.ps1` (tracked under `HKCU\Software\CalcDb\Registration`) and leaves Microsoft Office/ACE/MDAC registration completely untouched.

---

## Licence

MIT License — see [LICENSE](LICENSE).
