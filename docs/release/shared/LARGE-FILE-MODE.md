# Large-File Mode

*Available from CalcDb 1.2.1.*

Access and ACE stop every `.accdb` file at 2 GB. Large-File Mode is an optional CalcDb feature that raises that
limit to **64 GB** for the files you choose. A file stays fully readable by Access for as long as it is under 2 GB.

You switch the mode on and off with one database property, `CalcDbLargeMode`.

## The three states of a file

| State | What it means | Can Access/ACE open it? |
|---|---|---|
| **Standard** | A normal `.accdb`, limited to 2 GB. This is the default. | Yes |
| **Large-capable** | `CalcDbLargeMode` is `True`, but the file is still under 2 GB. | Yes, unchanged; Access just keeps the property on the file |
| **Large-active** | The file has grown past 2 GB. Its header is now marked so ACE refuses it. | No: ACE refuses it safely without changing anything |

You only take the first step yourself. CalcDb moves the file from large-capable to large-active automatically, the
first time a write would take it past 2 GB.

## Switching it on

Add the `CalcDbLargeMode` property to the database and set it to `True`. This works for a database you have just
created and for an existing one. Large-File Mode works with `.accdb` files only, not `.mdb`.

```vba
Set db = DBEngine.OpenDatabase("C:\Data\Big.accdb")
db.Properties.Append db.CreateProperty("CalcDbLargeMode", dbBoolean, True)
```

If the property already exists, set its value instead:

```vba
db.Properties("CalcDbLargeMode") = True
```

Change the property outside any transaction; inside one it fails with error 3246.

Access keeps the property like any other custom database property, through opening, editing and compacting. Once it
is set, DAO, ADO, OLE DB and ODBC open the file in Large-File Mode automatically, with no other code changes.

## What happens at 2 GB

- **Sealing needs the file to yourself for a moment.** When a write would cross 2 GB, CalcDb briefly takes
  exclusive access to the file and marks the header.
  - If any other program has the file open, Access included, the write fails with **error 3704** and nothing is
    written. Close the other users and retry.
  - Alternatively, do the big load while you hold the file open exclusively.
- **The seal is permanent until you compact.** Rolling back the transaction that triggered it does not undo it. A
  crash afterwards can't leave a half-converted file that Access would misread.
- **After sealing, Access refuses the file cleanly.**
  - A plain file gets error 3956, *"requires a newer version of Microsoft Access"*.
  - An encrypted file gets error 3343.
  - Linked tables in an Access front end are refused the same way.
  - In every case ACE changes nothing in the file.
- **CalcDb keeps working as normal.** Several CalcDb processes can still share the file through the usual
  `.laccdb` lock file, on Windows and Linux.

## Switching it off and going back to a normal Access file

- **While the file is under 2 GB** (large-capable), set `CalcDbLargeMode` to `False` or delete the property. The file
  is a Standard `.accdb` again.
- **Once the file is past 2 GB** (large-active), switching off fails with error 3219. Compact it first:

  ```vba
  DBEngine.CompactDatabase "C:\Data\Big.accdb", "C:\Data\Big-compacted.accdb"
  ```

  If the compacted file fits under 2 GB, the seal is cleared automatically: the file is large-capable again and
  Access can open it. You can then set `CalcDbLargeMode` to `False` if you want a Standard file. If the data still
  needs more than 2 GB, the compacted file stays large-active.

Compaction runs in about 128 MB of memory whatever the file size. The destination drive needs room for the data the
file actually holds, not its full on-disk size.

## Limits and tips

- **Rows per table:** at most about 2.1 billion (2,147,483,647). Record counts and bookmarks stay within the 32-bit
  ranges that DAO and ADO expect.
- **Lock limit:** ACE's default limit of 9,500 locks per file still applies; past it you get error 3035. For bulk
  updates on very large tables, open the database exclusively or commit in batches.
- **ADO persistence:** `ADODB.Stream` and `Recordset.Save` are still capped at 2 GB.
- **Encrypted files** are supported. To change the password on a multi-GB file, compact to a new file with
  `;pwd=...`. That is safe against a crash, whereas an in-place `NewPassword` is not.
- **Checking a file's state:** `db.Properties("CalcDbLargeMode")` tells you whether the mode is on. A file that has
  grown beyond 2 GB has been sealed.
