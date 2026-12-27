# CalcDb v1.1.0 — Windows x64 Release Bundle

**CalcDb** is a clean-room, MIT-licensed, ACE/Jet-compatible Access database engine (`.accdb` and `.mdb`) exposing full 64-bit COM **DAO** and **ADO** object models.

This release bundle is designed for **safe side-by-side installation** on 64-bit Windows (`HKCU` per-user registration only — no administrator rights required, never modifies `HKLM`, and never interferes with Microsoft Access or ACE).

---

## Quick Start (Excel VBA — Recommended Explicit / Parallel Route)

The recommended way to use CalcDb in 64-bit Excel VBA is via **Tools -> References -> `CalcDb 1.1 DAO Object Library`** (library name `CalcDbDAO`), NOT in-place COM replacement of Microsoft ACE.

1. **Extract** this archive to a permanent local folder, for example:
   ```text
   C:\Tools\CalcDb-v1.1.0\
   ```
   *(Keep `CalcDb.dll` and the `.tlb` files together in this folder; Excel loads them directly from here.)*

2. **Register per-user (`HKCU` only)** from a 64-bit PowerShell prompt in that folder:
   ```powershell
   .\install.ps1
   ```
   *(If your PowerShell execution policy blocks local scripts, run: `powershell -ExecutionPolicy Bypass -File .\install.ps1`)*

3. **Add the VBA reference in 64-bit Excel:**
   - Open Excel and press `Alt+F11` to open the VBA Editor.
   - Go to **Tools -> References...**
   - Check **`CalcDb 1.1 DAO Object Library`** (library identifier: `CalcDbDAO`).
   - *(Optional, for ADO)* Check **`CalcDb 1.1 ActiveX Data Objects Library`** (library identifier: `CalcDbADODB`).

4. **Check status or uninstall cleanly at any time:**
   ```powershell
   .\install.ps1 -Status
   .\uninstall.ps1
   ```

---

## Four Ways to Use CalcDb from Excel VBA

### 1. Explicit Migration (`CalcDbDAO` only)

Replace `DAO` with `CalcDbDAO` (or centralize creation behind a tiny helper function so switching engines is a one-line change):

```vba
Option Explicit

Private Function GetDaoEngine() As CalcDbDAO.DBEngine
    Set GetDaoEngine = New CalcDbDAO.DBEngine
End Function

Public Sub ReadOrders()
    Dim eng As CalcDbDAO.DBEngine
    Dim db As CalcDbDAO.Database
    Dim rs As CalcDbDAO.Recordset

    Set eng = GetDaoEngine()
    Set db = eng.OpenDatabase("C:\Data\Orders.accdb", False, True)
    Set rs = db.OpenRecordset("SELECT OrderId, Customer, Total FROM Orders ORDER BY OrderId", CalcDbDAO.dbOpenSnapshot)

    ActiveSheet.Range("A2").CopyFromRecordset rs

    rs.Close
    db.Close
End Sub
```

This works on machines **with or without** Microsoft Access / ACE installed.

### 2. Parallel Side-by-Side Coexistence (`DAO` + `CalcDbDAO` together)

`CalcDb.Dao.tlb` uses CalcDb's own LIBID and coclass CLSIDs while preserving **100% identical DAO interface IIDs**. You can check **both**:

- `Microsoft Office 16.0 Access database engine Object Library` (`DAO`)
- `CalcDb 1.1 DAO Object Library` (`CalcDbDAO`)

in the **same** VBA project to compare results or migrate one procedure at a time:

```vba
Option Explicit

Public Sub CompareAceAndCalcDb()
    Dim aceEng As New DAO.DBEngine
    Dim calcEng As New CalcDbDAO.DBEngine

    Dim aceDb As DAO.Database
    Dim calcDb As CalcDbDAO.Database
    Dim aceRs As DAO.Recordset
    Dim calcRs As CalcDbDAO.Recordset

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

Because the underlying COM interface IIDs are identical, `Range.CopyFromRecordset` works identically on `CalcDbDAO.Recordset` and `DAO.Recordset`, and you can even pass a `CalcDbDAO.Recordset` into existing helper procedures typed as `DAO.Recordset`.

### 3. Late Binding (Zero VBA References Required)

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

### 4. Explicit ADO (`CalcDbADODB` or Late-Bound `CalcDb.Connection`)

Check **`CalcDb 1.1 ActiveX Data Objects Library`** (`CalcDbADODB`) in **Tools -> References...** (or use `CreateObject("CalcDb.Connection")` for late binding):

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

---

## Importing and Running the Included VBA Examples

Three ready-to-import VBA modules are included in `examples\`:

| File | VBA Reference Needed | What It Demonstrates |
| --- | --- | --- |
| `examples\CalcDbVbaQuickStart.bas` | `CalcDb 1.1 DAO Object Library` | `QuickStart_CreateAndQuery`, `QuickStart_CopyToWorksheet`, `QuickStart_LateBound`, `QuickStart_SideBySideWithAce` |
| `examples\CalcDbVbaSmokeTest.bas` | `CalcDb 1.1 DAO Object Library` | `RunCalcDbSmokeTest` — 8 end-to-end checks (CRUD, `Seek`, parameterized `QueryDef`, transactions, `CompactDatabase`, optional ACE cross-read) |
| `examples\CalcDbAdoExample.bas` | `CalcDb 1.1 ActiveX Data Objects Library` | `AdoExample_EarlyBound` (parameterized `Command` + `Recordset`) and `AdoExample_LateBound` |

To import a module into Excel:

1. Press `Alt+F11` in 64-bit Excel.
2. Add the required reference via **Tools -> References...**
3. Choose **File -> Import File...** and select a `.bas` file from `examples\`.
4. Open the Immediate Window (`Ctrl+G`) and run a macro via `Alt+F8` (or `F5` inside a `Sub`).

---

## COM Identity Reference (Registered by `install.ps1`)

### Type Libraries (`HKCU\Software\Classes\TypeLib`)

| File | Library Name | LIBID | Version | VBA `Tools -> References` Display Name |
| --- | --- | --- | --- | --- |
| `CalcDb.Dao.tlb` | `CalcDbDAO` | `{8F1A6C2E-9D41-4E53-B712-3A94D0C8E601}` | `12.0` (`c.0`) | `CalcDb 1.1 DAO Object Library` |
| `CalcDb.Adodb.tlb` | `CalcDbADODB` | `{8F1A6C2E-9D41-4E53-B712-3A94D0C8E602}` | `6.1` (`6.1`) | `CalcDb 1.1 ActiveX Data Objects Library` |

### Creatable COM Classes (`HKCU\Software\Classes\CLSID` and ProgIDs)

| ProgID | CLSID | Description |
| --- | --- | --- |
| `CalcDb.DBEngine` | `{D44A3A3E-4FD9-4426-A7B7-8351E8421EBF}` | `CalcDb 1.1 DAO DBEngine` |
| `CalcDb.Connection` | `{B29F5595-8BF1-4AA8-9397-1F2F10F3A101}` | `CalcDb 1.1 ADO Connection` |
| `CalcDb.Recordset` | `{892D19AC-84CA-4F73-8A3E-00B7C066245A}` | `CalcDb 1.1 ADO Recordset` |
| `CalcDb.Command` | `{7AF35BF5-1686-4FB7-AA3E-9DC4EF68ECD5}` | `CalcDb 1.1 ADO Command` |
| `CalcDb.Stream` | `{95C5FB19-3B72-4FFA-868F-12A68495FF37}` | `CalcDb 1.1 ADO Stream` |
| `CalcDb.Record` | `{2CA37905-9986-469E-8E8D-8E14E85E606E}` | `CalcDb 1.1 ADO Record` |
| `CalcDb.OLEDB.12.0` | `{E8C7F4D1-7A2B-4E93-9C41-6B8D2A15F012}` | `CalcDb 1.1 OLE DB Provider` |

All classes use `ThreadingModel = Apartment` (STA). `DBEngine.Version` reports `"16.0"` for ACE DAO compatibility.

---

## Optional Files in This Bundle (Not Registered by `install.ps1`)

The archive also includes `CalcDb.Dao.compat.tlb`, `CalcDb.Adodb.compat.tlb`, `CalcDb.Own.manifest`, and `CalcDb.Compat.manifest`. These are provided **only** for advanced registration-free SxS manifest activation and host-embedding scenarios (such as DNA Calc). They are **not** registered by `install.ps1`.

---

## Troubleshooting

- **64-bit Excel is required.** `CalcDb.dll` is a native Windows x64 (`amd64`) module. 32-bit Office / 32-bit Excel cannot load 64-bit in-process COM DLLs. Check **File -> Account -> About Excel** to confirm 64-bit Excel.
- **Keep the extracted folder in place.** Per-user registration records the full path to `CalcDb.dll`, `CalcDb.Dao.tlb`, and `CalcDb.Adodb.tlb`. If you move the folder, run `.\install.ps1` again from the new location (it replaces the previous recorded registration cleanly).
- **Restart Excel after installing, moving, or uninstalling.** An already-running `EXCEL.EXE` caches loaded type libraries and DLLs until it is closed and restarted.
- **Verify file integrity.** Every file in this bundle is listed in `SHA256SUMS.txt`. You can verify hashes in PowerShell with `Get-FileHash <file> -Algorithm SHA256`.
- **Clean removal.** Run `.\uninstall.ps1` before deleting the extracted folder. It deletes only the exact `HKCU` keys created by `install.ps1` (tracked under `HKCU\Software\CalcDb\Registration`) and leaves Microsoft Office/ACE/MDAC registration completely untouched.

---

## Licence

MIT License — see [LICENSE](LICENSE).
