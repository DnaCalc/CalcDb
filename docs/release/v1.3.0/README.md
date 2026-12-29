# CalcDb v1.3.0 — Windows x64 Release Bundle

**CalcDb** is a clean-room, MIT-licensed, ACE/Jet-compatible Access database engine (`.accdb` and `.mdb`) exposing full 64-bit COM **DAO**, **ADO/ADOX/MSPersist**, **OLE DB**, and **ODBC 3.8** surfaces.

`CalcDb 1.3 DAO Object Library` (`CalcDb.Dao.tlb`) is a **complete, standalone DAO object library** containing every DAO type, interface, enum, and constant (`DBEngine`, `Workspace`, `Database`, `Recordset`, `TableDef`, `QueryDef`, `Field`, `Index`, `Relation`, `dbOpenSnapshot`, `dbFailOnError`, `dbLangGeneral`, `dbVersion120`, etc.). You do **not** need Microsoft Access or ACE installed to use it, and installing CalcDb registers per-user (`HKCU` only — no admin rights, never modifies `HKLM`, and never interferes with Office or ACE).

### What's new in v1.3.0

- ***The Book of CalcDb* `v1.3` (`book-v1.3`, `5,602` sealed oracle captures):** Full alignment with Book `v1.3` (`RC-65` & `RC-66`) across `.accdb` and Jet 4 `.mdb`.
- **Unified Modern Cost-Based Query Planner (`W-14`, `RC-66`):**
  - **Logical IR, `SemanticContract`, & Fixpoint Optimizer:** Immutable `LogicalPlan` IR, 4-part `SemanticContract` (`OrderRequirement`, `EffectClass`, `ProvenanceRequirement`, 3VL-sound `NullSafety`), bounded fixpoint rewrites (CNF folding, equivalence classes, outer-to-inner join reduction, `PureTotal` filter pushdown, projection pruning, 3VL-safe subquery unnesting), and zero-mutation `CatalogStatisticsProvider`.
  - **Cost-Based Access Paths, Covering Index Scan, & Spillable `TopNHeap`:** Unified `SqlCostModel` choosing among `TableScan`, `IndexSeek`, `MultiIndexSeek` (`IN`/`OR`), lossless `CoveringIndexScan` (all 10 lossless fixed scalar types), `IndexOnlyExtrema` (`MIN`/`MAX`/`COUNT(*)`), sort elimination, and tie-preserving `O(N log k)` spillable `TopNHeapOp`.
  - **`DPccp` Join Enumeration & Compound-Key Spillable `GraceHashJoinOp`:** Exact connected-subgraph `DPccp` join-order optimizer (`<= 10` relations + greedy fallback) and general compound-key spillable `GraceHashJoinOp` (`INNER`/`LEFT`/`RIGHT`/`SEMI`/`ANTI`, 3VL `NullAwareAnti`, skew sort-merge fallback), including **derived-table equi-joins with smaller-side hash build** — eliminating quadratic `NotModelled.JoinSize` limits on large `derived × base` joins (such as `880 × 447,385` `Holdings` × `Shareholders` queries).
  - **Prepared Plan Cache & Live `K-PLAN` Diagnostics:** Thread-safe bounded-LRU `PreparedPlanCache` with automatic DDL invalidation (`CREATE`/`ALTER`/`DROP`), plus honest live `SelectCursor.ExplainPlan` / `CaptureInstalledPlanDiagnostic` (`T-SQL-82`, `T-EVID-38`).
- **Book `v1.3 RC-66` Pragmatic Order-Freedom Relaxation & Governed `AcceptedDifference` Tracking:**
  - Lifted `NotModelled.RowOrder`, `NotModelled.DynasetOrder.*` (with strict `IgnoreNulls` `NULL`-row completeness), `NotModelled.FeedOrderIndex`, `NotModelled.FeedOrderJoin`, `NotModelled.FeedOrderDerived`, `NotModelled.JoinTop`, and `NotModelled.RepresentativeSpelling` while keeping all `537` sealed SQL replay records at `0` mismatches (`206,716` values matched).
  - Every intentionally accepted divergence from ACE's non-semantic internal order/float-cancellation/spelling artifacts is explicitly cataloged (`RC66-AD-01..07`), witnessed against live sealed ACE 16 captures (`r-q123-rc66-accepted-drift`), and governed by a 4-gate `AcceptedDifferenceRegistry`.
- **Unified Large-File Mode (`CalcDbLargeFile` / `LargeFile`, `RC-65`):** Standardized on `CalcDbLargeFile`, `LargeFile`, `calcdb-oracle large-file`, and [LARGE-FILE-MODE.md](LARGE-FILE-MODE.md) with zero legacy shims.
- **Principled `NotModelled` Infill (`v1.2.1 -> v1.3.0`, `-90` refusal categories):** Closed DAO/ADO `RecordCount` & DAO `AbsolutePosition`/`PercentPosition`, DAO `Find*`/`Seek` recovery & SQL `Find`, `QueryDef.Fields` lifecycle & `DAO-field-info`, ADO `Field.Properties` & Binary/OLE `GetRows`, standalone Text & Long `UNIQUE` DDL without `PRIMARY KEY`, and the `flk-bdp` cross-platform browser storage race.
- **All `v1.2.x` capabilities included:** `CalcDb 1.3` standalone TypeLibs (preserving `DBEngine.Version = "16.0"`), 64 GiB Large-File Mode (`W-13`), OLE DB & ODBC 3.8 (`W-L5`/`W-L6`), cross-process `.laccdb`/`.ldb` & Linux OFD locking (`W-11`/`W-12`), and Performance Campaign Rounds 1–3.

---

## Installation (64-bit Windows / 64-bit Excel)

1. **Extract** this archive to a permanent local folder, for example:
   ```text
   C:\Tools\CalcDb-v1.3.0\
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
3. **Check** **`CalcDb 1.3 DAO Object Library`**.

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

1. In **Tools → References…**, uncheck `Microsoft Office 16.0 Access database engine Object Library` and check **`CalcDb 1.3 DAO Object Library`**.
2. Run one VBA Editor Find & Replace (`Ctrl+H`, Scope: **Current Project**):
   - Find: `DAO.` → Replace with: `CalcDbDAO.`
   - *(If any late-bound creation exists, replace `"DAO.DBEngine.120"` with `"CalcDb.DBEngine"`.)*

---

## Scenario 2: Starting a New Project with CalcDb (Easy to Switch to ACE DAO Later)

If you are starting a new Excel VBA project on CalcDb and want the option to switch back to Microsoft ACE DAO cleanly if you ever hit a snag:

1. In **Tools → References…**, check **only** **`CalcDb 1.3 DAO Object Library`** (do not check ACE DAO).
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

3. **Switching to ACE DAO later takes 0 code changes:** simply uncheck `CalcDb 1.3 DAO Object Library` and check `Microsoft Office 16.0 Access database engine Object Library` in **Tools → References…**.

*(Tip: if the same workbook also references `ADODB` — which defines its own `Recordset` and `Field` — either place `CalcDb 1.3 DAO Object Library` above `ADODB` in the References priority list, or qualify with `CalcDbDAO.` and switch back later with a single `Ctrl+H` from `CalcDbDAO.` to `DAO.`.)*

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

Check **`CalcDb 1.3 ActiveX Data Objects Library`** (`CalcDbADODB`) in **Tools → References…** (or use `CreateObject("CalcDb.Connection")` for late binding):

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

Because `CalcDb.Dao.tlb` uses CalcDb's own LIBID and coclass CLSIDs while sharing identical DAO interface IIDs, you can also check both `Microsoft Office 16.0 Access database engine Object Library` (`DAO`) and `CalcDb 1.3 DAO Object Library` (`CalcDbDAO`) in the same VBA project to compare results side-by-side:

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
| `examples\CalcDbVbaQuickStart.bas` | `CalcDb 1.3 DAO Object Library` | `QuickStart_CreateAndQuery`, `QuickStart_CopyToWorksheet`, `QuickStart_LateBound`, `QuickStart_SideBySideWithAce` |
| `examples\CalcDbVbaSmokeTest.bas` | `CalcDb 1.3 DAO Object Library` | `RunCalcDbSmokeTest` — 8 end-to-end checks (CRUD, `Seek`, parameterized `QueryDef`, transactions, `CompactDatabase`, optional ACE cross-read) |
| `examples\CalcDbAdoExample.bas` | `CalcDb 1.3 ActiveX Data Objects Library` | `AdoExample_EarlyBound` (parameterized `Command` + `Recordset`) and `AdoExample_LateBound` |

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
| `CalcDb.Dao.tlb` | `CalcDbDAO` | `{8F1A6C2E-9D41-4E53-B712-3A94D0C8E601}` | `12.0` (`c.0`) | `CalcDb 1.3 DAO Object Library` |
| `CalcDb.Adodb.tlb` | `CalcDbADODB` | `{8F1A6C2E-9D41-4E53-B712-3A94D0C8E602}` | `6.1` (`6.1`) | `CalcDb 1.3 ActiveX Data Objects Library` |

### Creatable COM Classes (`HKCU\Software\Classes\CLSID` and ProgIDs)

| ProgID | CLSID | Description |
| --- | --- | --- |
| `CalcDb.DBEngine` | `{D44A3A3E-4FD9-4426-A7B7-8351E8421EBF}` | `CalcDb 1.3 DAO DBEngine` |
| `CalcDb.Connection` | `{B29F5595-8BF1-4AA8-9397-1F2F10F3A101}` | `CalcDb 1.3 ADO Connection` |
| `CalcDb.Recordset` | `{892D19AC-84CA-4F73-8A3E-00B7C066245A}` | `CalcDb 1.3 ADO Recordset` |
| `CalcDb.Command` | `{7AF35BF5-1686-4FB7-AA3E-9DC4EF68ECD5}` | `CalcDb 1.3 ADO Command` |
| `CalcDb.Stream` | `{95C5FB19-3B72-4FFA-868F-12A68495FF37}` | `CalcDb 1.3 ADO Stream` |
| `CalcDb.Record` | `{2CA37905-9986-469E-8E8D-8E14E85E606E}` | `CalcDb 1.3 ADO Record` |
| `CalcDb.OLEDB.12.0` | `{E8C7F4D1-7A2B-4E93-9C41-6B8D2A15F012}` | `CalcDb 1.3 OLE DB Provider` |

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
