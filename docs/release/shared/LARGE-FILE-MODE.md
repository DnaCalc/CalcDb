# Large-File Mode

*Available from CalcDb 1.2.1.*

Access and ACE stop every `.accdb` file at 2 GB. Large-File Mode is an optional CalcDb feature that raises that
limit to **64 GB** for the files you choose. A file stays fully readable by Access for as long as it is under 2 GB.

## The three states of a file

| State | What it means | Can Access/ACE open it? |
|---|---|---|
| **Standard** | A normal `.accdb`, limited to 2 GB. This is the default. | Yes |
| **Large-capable** | You have switched the mode on, but the file is still under 2 GB. | Yes, unchanged; Access just keeps a small property on the file |
| **Large-active** | The file has grown past 2 GB. Its header is now marked so ACE refuses it. | No: ACE refuses it safely without changing anything |

You only take the first step yourself. CalcDb moves the file from large-capable to large-active automatically, the
first time a write would take it past 2 GB.

## Switching it on

Large-File Mode works with `.accdb` files only, not `.mdb`.

**For a new database:** add `;CalcDbLargeFile=1` to the locale argument.

```vba
Set db = DBEngine.CreateDatabase("C:\Data\Big.accdb", dbLangGeneral & ";CalcDbLargeFile=1")
```

**For an existing database:** add the `CalcDbLargeMode` property. Do this outside any transaction, because inside
one it fails with error 3246.

```vba
Set db = DBEngine.OpenDatabase("C:\Data\Existing.accdb")
db.Properties.Append db.CreateProperty("CalcDbLargeMode", dbBoolean, True)
```

**While compacting:**

```vba
DBEngine.CompactDatabase "C:\Data\Old.accdb", "C:\Data\New.accdb", ";CalcDbLargeFile=1"
```

**From ADO:** add `;CalcDbLargeFile=1` to the connection string of an exclusive read-write connection.

Access ignores these tokens, so the same code runs unchanged against real ACE.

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

## Going back to a normal Access file

Compaction can always shrink a file back once the data it holds fits under 2 GB.

| Call | Result |
|---|---|
| `DBEngine.CompactDatabase src, dst` | Keeps the mode. If the compacted file fits under 2 GB, the seal is cleared automatically: the file becomes large-capable again and Access can open it. |
| `DBEngine.CompactDatabase src, dst, ";CalcDbLargeFile=0"` | Turns the mode off and produces a Standard file. It fails cleanly, leaving the source untouched, if the data won't fit in 2 GB. |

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
  grown beyond 2 GB has been sealed. The repository's `calcdb-oracle large-mode status <file.accdb>` command shows
  the exact state; it is a developer tool and is not in the release bundle.
