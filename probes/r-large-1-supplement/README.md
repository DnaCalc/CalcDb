# `probes/r-large-1-supplement/` — Ephemeral ~2 GiB Input Recipes (`P1.5`)

Per repository disk-hygiene rules, multi-GB `.accdb` inputs are **never** frozen into `evidence/artifacts/`.
The three ephemeral ~2 GiB probes in this folder (`lfm-limit-exact-wall-ado-accdb`, `lfm-lock-near2g-ado-row-vs-page-accdb`,
and `lfm-largecapable-near2g-compact-accdb`) are listed in `probes/compare-set-wide.json` under `notComparable` and use
ephemeral inputs generated deterministically on Windows x64 ACE 16 via `calcdb-oracle` on the private desktop:

| Ephemeral Input | Length (bytes) | Pages | Verified SHA-256 (run 2026-12-27) | Deterministic Generator Recipe |
| --- | --- | --- | --- | --- |
| `big-near2g.accdb` (base) | `2,146,381,824` | `524,019` | `6f2f0353813bd5b9ac93bd610556db4b7408dd9a5bb376e60b4087c30d4ce8e8` | Output `work/big.accdb` of `probes/r-large-1/lfm-limit-and-page1-accdb.question.json` (`Near2G` at TableDef `507,125`, Data page `507,128`). |
| `exact-wall-2g.accdb` | `2,147,479,552` | `524,287` | `be7132871cff1c16421a98fc39fa5af344e416b11c1ce72bb41a04abbf33bfb9` | Input `big-near2g.accdb` stepped through `probes/r-large-1/lfm-limit-exact-wall-accdb.question.json` (`INSERT Big <= 7`, 20x `Chunk1P`, DAO `AddNew/Update` `Near2G` 201..214, SQL `Near2G` 900, `CREATE TABLE OverflowT2`). Lands at exact ACE hard ceiling `2,147,479,552` bytes (Block 16 bitmap byte `0x43 = 0x80`). |
| `near2g-marked.accdb` | `2,146,385,920` | `524,020` | `0e52896626a2716e249d01aae81c14e6e63b1db842828dee5a7c2aa726c1bd6e` | From `big-near2g.accdb`: `CREATE INDEX IX_Near2G_V ON Near2G (V)`, insert `Near2G` rows `3` and `4` (all 5 rows `1, 2, 100, 3, 4` on Data page `507,128`), and `db.Properties.Append(db.CreateProperty("CalcDbLargeMode", 1, True))`. |
| `near2g-marked-reloc.accdb` | `2,146,390,016` | `524,021` | `942a746eddeba6b4c7ff977641600c2143e8a2d36209a66889d75d01f13116a5` | Binary patch of `near2g-marked.accdb`: copy `Near2G.FreeMap` (69 B, page `507,126` slot `1` at `0x0F76..0x0FBB`) to fresh dedicated UsageMap page `524,020` slot `0` (`kind=0x01, owner=0`), delete slot `1` on page `507,126` (shifting slots `2..3` up by 69 B and updating `FreeCount`), patch `Near2G` TableDef `507,125[59..62] = (0, 524020)`, and clear bit `244` (`524020 - 523776`) in Block 16 bitmap page `523,776`. |

> Note: ACE embeds live creation/update timestamps (`ace-clock-fields`), so re-running the ACE generator produces structurally identical files with fresh clock hashes; place any regenerated file in `.oracle-runs/cas/<sha256>` and point the local question copy's `inputs[0].sha256` at it.
