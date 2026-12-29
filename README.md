# CalcDb

CalcDb (the DnaCalc/CalcDb repository) is the database engine library of DNA Calc: a
clean-room systems-language implementation of the Jet 4 and ACE database engine,
MIT-licensed. *The Book of CalcDb* specifies it as a language-neutral engine targeting
**C#/.NET 11** (active implementation) and **Rust** (peer target queued after C# v1.2.0);
[The Plan](docs/the-plan.md) sets out how it is built and verified. It reads and writes
Microsoft Access database files (`.mdb` and `.accdb`), runs Access SQL, and exposes
genuine DAO, ADO, ACE-compatible OLE DB (`W-L5`), and ACE-compatible ODBC 3.8 driver
(`W-L6`) surfaces without building ODBC Driver Manager infrastructure. Code that uses the
Access database engine (ACE) inside Excel should work unchanged inside DNA Calc.

This README is the project's charter and its map. It states what CalcDb is and the rules
that hold for all work, then points into the design book, which holds the detail.

## Status

- **Design:** *The Book of CalcDb* **v1.3** (2026-12-29, refining `book-v1.2.1`,
  with `book-manifest.v1.3.json` verified by `tools/verify-book.ps1`) is
  the design authority. Its [scope statement](docs/book/00-scope.md) governs if this
  README and the book ever disagree. The 32 core chapters (Part I and Part II) remain a
  100% pure ACE-compatible specification; opt-in 64 GiB `.accdb` Large-File Mode lives
  separately in formally demarcated Extension Addendum
  [A-04](docs/book/A-04-large-file-mode.md).
- **Evidence & implementation:** **`5,523` sealed JSON black-box captures across `200`
  folders** in [evidence/](evidence) (`188` comparable folders with `4,513/4,513`
  wide-eligible `Complete` and `0` incomplete) anchor the engine against real Windows x64
  Office Click-to-Run ACE 16, `ACEODBC.DLL`, `ACEOLEDB.DLL`, `odbc32.dll`, `oledb32.dll`,
  `.NET Framework 4.8`, live Access 16, 7-LCID `oleaut32.dll`, and ETW traces. In the
  C#/.NET 11 implementation, all `81/81` core slices have working realizations across
  Windows x64 (managed + NativeAOT `CalcDb.dll`) and Linux x64 (`pread`/`pwrite` +
  `F_OFD_SETLK`, `7,448/7,448` portable tests), with exploratory `NetWasm` `wasm32`
  compilation and `W-13/large-file-core` landed; detailed per-slice status and open
  branches live in the [implementation register](docs/work/register.md) and
  [qualification ledger](docs/work/qualified.md). Only live browser `R-WASM-1`, hardware
  power-loss / kernel-driver `R-CRASH-1` cuts, and multi-machine SMB `WRITE-NET` remain
  unexecuted.
- **Approach:** [The Plan](docs/the-plan.md) (companion to *The Book of CalcDb* v1.3)
  says how we undertake the work. Everyone working on CalcDb reads it in full. The book
  stays the authority for scope and design.
- **External inputs** that CalcDb consumes but does not build are listed in
  [II-16 §24](docs/book/II-16-development.md#24-external-inputs-and-the-construction-index).

## Getting oriented

The book is about 4.5 MB of Markdown, roughly 1.2 million tokens. No agent should read
it whole. Sizes below are approximate tokens (bytes / 4), so you can budget context.

**Everyone, first (about 15k tokens):** this README, [AGENTS.md](AGENTS.md),
[The Plan](docs/the-plan.md) (6k, read in full), and
[Scope and context](docs/book/00-scope.md) (2k): the current scope in seven sections.

**Then by task:**

| Task | Read | Look up by ID, don't read whole |
| --- | --- | --- |
| Planning, picking or sizing a slice | [I-16](docs/book/I-16-development.md) (16k): work packages W-01 to W-12 and acceptance; [II-16](docs/book/II-16-development.md) §§1, 14 and 33 (where to begin) | II-16 §24, the construction index: one row per slice with start inputs, tests and deciding experiments |
| Building in one layer | That topic's Part I chapter (3–10k), then the relevant sections of its Part II chapter (12–61k) | Part II by heading or ID; the experiment cards it cites in A-02 |
| Cross-layer design or boundaries | [I-01](docs/book/I-01-architecture.md) (3k), then [II-01](docs/book/II-01-architecture.md) (12k) | — |
| Running or building an experiment | Its card in [A-02](docs/book/A-02-experiments.md) (125k file: search for the card ID, e.g. `R-ORACLE-1`) | The T-… test families it feeds, in the Part II chapters |
| Checking a source, licence or permitted use | — | [A-01](docs/book/A-01-sources.md) (149k): search for the source ID |
| Tracing a requirement | [A-03](docs/book/A-03-reconciliation-audit.md) (46k): the 83 core ACE + 6 `RQ-LARGE` rows and their owning sections | I-16's scope map |
| Opt-in 64 GiB `.accdb` Large-File Mode | [A-04](docs/book/A-04-large-file-mode.md) (26k): `RQ-LARGE-01`–`06`, `D-LARGE-1`–`6`, `R-LARGE-1`, `T-LARGE-01`–`18`, `W-13` | — |

Book IDs are stable and searchable: requirements `RQ-…`, decisions `D-…`, work packages
`W-…`, experiment cards `R-…`/`I-…`, tests `T-…`, figures `F-…`. A requirement is
defined by its row in the "Complete scope map" table of
[I-16](docs/book/I-16-development.md), which gives its authority, phase, required
behaviour and owning chapters; its row in [A-03](docs/book/A-03-reconciliation-audit.md)
gives the owning sections and its state. The
[one-page summary](docs/calcdb-one-pager.md) gives the whole project at a glance for
people new to it; agents do not need it. The [PDF](docs/The-Book-of-CalcDb.v1.1.pdf)
is for people reading the book end to end.

## Repository layout

```
README.md                       charter, orientation and book index (this file)
AGENTS.md                       working rules for agents and contributors
CalcDb.slnx, Directory.Build.props, global.json   .NET 11 solution and shared build settings
src/CalcDb.Evidence/            platform-neutral evidence and job contracts (W-01)
src/CalcDb.Oracle.Runner/       calcdb-oracle: submit, run, seal, show, freeze, retain
src/CalcDb.Oracle.Worker/       Windows x64 ACE worker (raw IDispatch capture)
src/CalcDb.Evidence.Index/      builds the derived .accdb evidence index (never committed)
src/CalcDb.Com.Core/            shared COM layer (vtable/IDispatch, type library, sessions, declarations)
src/CalcDb.Com.Dao/             DAO COM wrappers and generated DAO declarations (W-08)
src/CalcDb.Com.Ado/             ADO COM wrappers and generated ADO declarations (W-09)
src/CalcDb.Com/                 native CalcDb.dll shell (NativeAOT exports, activation, host anchor, manifests)
tests/                          fast unit tests
probes/                         oracle questions, by book card
evidence/                       retained answer records; fixtures and small answer artifacts as <sha256>.gz
docs/work/                      implementation register and tooling notes
docs/the-plan.md                The Plan: implementation approach, companion to the book
docs/book/                      The Book of CalcDb v1.3: 40 book-content files + companion + manifests
docs/The-Book-of-CalcDb.v1.1.pdf  rendered v1.1 PDF (v1.3 PDF build deferred follow-up)
docs/calcdb-one-pager.md/.pdf   one-page project summary
docs/research/cleanroom-r1/     reviewed clean-room concept notes (FrankenSqlite, asupersync)
tools/book-pdf/                 the PDF build for the book (see its README.txt)
tools/one-pager-pdf.py          renders the one-pager to a one-page PDF
tools/cleanroom-reader/         the clean-room reader; it runs on kode-fi, never in an agent harness
```

The book's inputs (generation prompts, the v1.0 review, the post-review decisions
PRD-01 to PRD-09 and the work list PRW-01 to PRW-58) are in git history at tag
`book-v1.1`. Their content is in the book: decisions in
[Scope and context](docs/book/00-scope.md), outcomes in
[A-03](docs/book/A-03-reconciliation-audit.md), identities in
[A-01](docs/book/A-01-sources.md).

## The book

The book has two parts on the same sixteen topics. Part I gives each topic's design
and decisions briefly; Part II gives the full design with algorithms, figures and
tests. [00-book-release.md](docs/book/00-book-release.md) records the release, and
[book-manifest.v1.3.json](docs/book/book-manifest.v1.3.json) gives the reading order
and the SHA-256 of every file (preserving `book-manifest.v1.2.1.json`,
`book-manifest.v1.2.json`, and `book-manifest.v1.1.json` intact).

| # | Topic | Part I | Part II |
| --- | --- | --- | --- |
| 01 | Architecture and compatibility boundaries | [I-01](docs/book/I-01-architecture.md) · 3k | [II-01](docs/book/II-01-architecture.md) · 12k |
| 02 | Values, strings and ownership | [I-02](docs/book/I-02-values.md) · 3k | [II-02](docs/book/II-02-values.md) · 13k |
| 03 | VFS, pager and page cache | [I-03](docs/book/I-03-pager.md) · 4k | [II-03](docs/book/II-03-pager.md) · 22k |
| 04 | Format, rows, long values and allocation | [I-04](docs/book/I-04-format.md) · 5k | [II-04](docs/book/II-04-format.md) · 31k |
| 05 | Indexes and sort-order keys | [I-05](docs/book/I-05-indexes.md) · 4k | [II-05](docs/book/II-05-indexes.md) · 35k |
| 06 | Catalog, properties and QueryDefs | [I-06](docs/book/I-06-catalog.md) · 5k | [II-06](docs/book/II-06-catalog.md) · 39k |
| 07 | ISAM, cursors and constraints | [I-07](docs/book/I-07-isam.md) · 5k | [II-07](docs/book/II-07-isam.md) · 39k |
| 08 | Transactions, write ordering and crash recovery | [I-08](docs/book/I-08-transactions.md) · 5k | [II-08](docs/book/II-08-transactions.md) · 38k |
| 09 | Locking, snapshots and owned work | [I-09](docs/book/I-09-locking.md) · 6k | [II-09](docs/book/II-09-locking.md) · 47k |
| 10 | Expressions, sandbox and CalcVBA functions | [I-10](docs/book/I-10-expressions.md) · 3k | [II-10](docs/book/II-10-expressions.md) · 47k |
| 11 | Access SQL planning and execution | [I-11](docs/book/I-11-sql.md) · 5k | [II-11](docs/book/II-11-sql.md) · 54k |
| 12 | DAO, ADO and observable object behavior | [I-12](docs/book/I-12-object-models.md) · 8k | [II-12](docs/book/II-12-object-models.md) · 61k |
| 13 | COM, activation and DNA Calc integration | [I-13](docs/book/I-13-interop.md) · 10k | [II-13](docs/book/II-13-interop.md) · 55k |
| 14 | WASM and later capabilities | [I-14](docs/book/I-14-platforms.md) · 7k | [II-14](docs/book/II-14-platforms.md) · 58k |
| 15 | Oracle, corpus, tests and performance | [I-15](docs/book/I-15-evidence.md) · 7k | [II-15](docs/book/II-15-evidence.md) · 52k |
| 16 | Research and development sequence | [I-16](docs/book/I-16-development.md) · 16k | [II-16](docs/book/II-16-development.md) · 53k |

| Appendix or record | Contents |
| --- | --- |
| [A-01 Source ledger](docs/book/A-01-sources.md) · 149k | Every source, its version, licence and permitted use (fact, exact material, concept). |
| [A-02 Experiments](docs/book/A-02-experiments.md) · 135k | The 34 active experiment cards (33 core + `R-LARGE-1`, plus retired `R-CRASH-2`): questions, fixtures, procedures and sealed empirical outcomes. |
| [A-03 Reconciliation audit](docs/book/A-03-reconciliation-audit.md) · 46k | The 83 core ACE + 6 `RQ-LARGE` requirements with their owning sections, completion criteria and `RC-01`–`66` correction register. |
| [A-04 Large-File Mode](docs/book/A-04-large-file-mode.md) · 26k | Formally demarcated opt-in Extension Addendum (`64 GiB` `.accdb`, `RQ-LARGE-01`–`06`, `D-LARGE-1`–`6`, `T-LARGE-01`–`18`, `W-13`). |
| [Stage-0 plan](docs/book/00-stage0-plan.md) · 25k | The book's planning reference: inputs, decisions and outline. |
| [Working record](docs/book/book-record.md) · 9k | Counts and state of the manuscript. |
| [Render and review guide](docs/book/calcdb-render-and-review-prompts.md) · 9k | Instructions for rendering the PDF and for an independent review. |

## Charter

### Purpose

1. **In-process data access for add-ins.** Custom VBA (run by CalcVBA or by real VBA),
   x64 `.xll` add-ins and .NET add-ins loaded in DNA Calc use CalcDb through DAO and
   ADO, as they use ACE in Excel today. Existing add-ins should not need changes.
2. **Access file compatibility.** CalcDb creates, reads and writes `.mdb` and `.accdb`
   files that Access and ACE accept.
3. **External data for the spreadsheet.** DNA Calc's Excel-compatible features that pull
   data from Access files are backed by CalcDb.
4. **Portable core.** The engine also runs outside Windows, including the browser
   (wasm32) build of DNA Calc.

### Compatibility targets

ACE's observable behaviour is the target: results, types, errors, object state and file
effects.

**Files**

- Jet 4 `.mdb` (Access 2000–2003) and ACE `.accdb` (Access 2007 to current).
- Completed writes leave files that ACE and Access open and accept without repair.
  Which checks catch which damage is settled per kind of write during implementation
  (T-COMPACT-1).
- Anything CalcDb does not model survives a rewrite byte for byte, with its references
  preserved: front-end objects, properties, unsupported field types, access-control
  bytes. A file is never silently degraded.

**SQL**

- Full Access SQL: `SELECT`, joins, unions and subqueries; action queries and DDL;
  crosstabs (`TRANSFORM … PIVOT`), `PARAMETERS`, `DISTINCTROW`; ANSI-89 and ANSI-92
  wildcard modes.
- Saved queries (QueryDefs) use Access's own catalog form in both directions.
- Results, types, Null handling, sort order and error numbers match ACE. CalcDb adds no
  SQL dialect of its own.

**Object models**

- **DAO first.** `DBEngine`, `Workspace`, `Database`; `Recordset` (table, dynaset,
  snapshot, forward-only) with `Seek`, bookmarks, `Edit`/`AddNew`/`Update` and the
  `Find` methods; `TableDef`, `QueryDef`, `Field`, `Index`, `Relation`, `Parameter`;
  `Properties`, `Containers`/`Documents`, `Errors`; transactions.
- **ADO, OLE DB, and ODBC as permanent peer adapters (DAO has priority).** CalcDb's ADO
  serves ACE provider strings (`Microsoft.ACE.OLEDB.12.0`), connectionless Recordsets
  and Streams, and `Provider=MSPersist` persistence (other and omitted database providers
  receive named, counted `NotModelled.AdoProvider` refusals). CalcDb also delivers a full
  ACE-compatible OLE DB provider (`W-L5`, `ACEOLEDB.DLL` parity) and a full
  ACE-compatible ODBC 3.8 driver (`W-L6`, `ACEODBC.DLL` parity) across targeted platforms
  without building ODBC Driver Manager infrastructure (binding through Windows
  `odbc32.dll`, Linux `unixODBC`/`iODBC` or direct C-API, and `wasm32` direct C-API/JS).
  DAO, ADO, OLE DB and ODBC share one engine and core metadata/session layer as permanent
  peer adapters; ADO is not routed through OLE DB C-ABI structures. The DNA Calc host
  decides which ADODB uses it routes to CalcDb.
- **.NET DAO interop.** .NET add-ins using the DAO primary interop assembly work on
  `.NET Framework 4.8`-family and modern `.NET` (`.NET 10 LTS` / `.NET 11`). CalcDb
  implements DAO's real COM interfaces, IIDs, live DISPIDs and dual-pair TypeLibs
  (`CalcDb.Dao.tlb`/`CalcDb.Adodb.tlb` Own + `.compat.tlb`).

**Security and sort orders**

- MDB user-level (workgroup) security is excluded, not deferred. CalcDb opens unsecured
  files and files that need only the default Admin with a blank password, as ACE does
  with no workgroup file. `WITH OWNERACCESS OPTION` works on those files. Named logons,
  workgroup files and account changes receive named, counted refusals
  (`NotModelled.UserLevelSecurity`, surfaced as `OleDbWorkgroupSecurity` /
  `OdbcWorkgroupSecurity` at provider/driver boundaries).
- Text index sort orders follow explicit per-order coverage tiers (`GeneralFullTable`
  General / General–Legacy / General97, `GeneralLegacyFullTableRecorded`,
  `RecordedSampledNonAscii` with fail-closed `NotModelled.SortOrder` on unrecorded
  non-ASCII code units, `AsciiOnlyRecorded`, `InvalidSentinelAsciiOnly` `0xFFFF/0`, with
  `LANGID=0x9999` as a catalog-only unsupported-OS sentinel failing DAO `3228`), plus
  Memo 255-unit prefix indexing. Keys match ACE byte for byte; unmodelled orders and
  unrecorded non-ASCII characters remain readable by full scan while indexed Text seeks
  and key writes refuse with `NotModelled.SortOrder`.

**COM identity and platforms**

- On Windows, CalcDb registers side by side with ACE under its own identities using
  dual-pair TypeLibs sharing identical Microsoft interface IIDs. Inside DNA Calc, the
  host maps `DAO.DBEngine.120` and ACE strings to CalcDb (`PreferAce` / ACE-absent /
  `PreferCalcDb`) without touching the machine registry. Outside DNA Calc, redirection
  uses Win32 SxS manifests or an explicit reversible per-user `HKCU` switcher. Nothing
  ever touches `HKLM`.
- Threading follows ACE's `Apartment` registration (ADO stays deliberately `Apartment`
  as an owner-approved named difference). Public calls block (`D-CALL-1`), explicit ADO
  `adAsync*` opt-in delivers Win32 pumped-STA callbacks, and the first workload to
  optimize is a single caller on one STA, CalcVBA or real VBA in Excel. CalcDb adds no
  thread policy of its own.
- COM is the object-model boundary on every platform. Off Windows, CalcDb consumes the
  portable COM services and shared `oleaut32`-compatible Automation subset (`Win64` /
  `Linux LP64` / `Wasm32 ILP32`) coordinated with CalcVBA.
- The engine builds and runs on **Windows x64**, **Linux x64** (`pread`/`pwrite` +
  `F_OFD_SETLK` multi-user locking), and **`wasm32`** (`NetWasm` for C#/.NET; native
  `wasm32` for Rust; live browser `R-WASM-1` pending).

### Out of scope and demarcated extensions

- Running the Access front end. Forms, reports, macros and modules are preserved and
  readable as stored objects (for example VBA source for CalcVBA tools), never run.
- Jet 3 (Access 97) files, 32-bit and ARM64 COM builds, standalone server daemon roles,
  ODBC Driver Manager infrastructure, MDB user-level security, and any SQL dialect of
  CalcDb's own.
- Full multi-user `.laccdb`/`.ldb` + Linux `F_OFD_SETLK` locking (`W-11`/`W-12`),
  encryption (`W-L1`), linked tables (`W-L2`), complex/calculated/history fields (`W-L3`),
  native compact and repair (`W-L4`), ACE-compatible OLE DB (`W-L5`), and ACE-compatible
  ODBC 3.8 driver (`W-L6`) are all in core scope. Opt-in 64 GiB `.accdb` Large-File Mode
  (`W-13`) is formally demarcated outside the core ACE specification in Extension Addendum
  [A-04](docs/book/A-04-large-file-mode.md).

### Architecture

Jet is ISAM-first: tables, indexes and cursors come first, and SQL is a client of that
layer. CalcDb follows the same order:

```
DAO / ADO / OLE DB / ODBC   Permanent peer adapters over shared core/metadata services (C#/.NET 11 & Rust)
SQL                         Access SQL parser, binder, planner, executor
Expression service          Access expression context over shared VBA values and functions
Catalog                     system tables, QueryDefs, relationships, properties
ISAM                        tables, indexes, cursors, Seek, bookmarks, transactions, constraints
Locking and versions        file, page and record locks; local lockers and private change sets
File format                 Jet 4 / ACE pages, usage maps, table definitions, rows,
                            long values, index B-trees and sort-order keys
Pager and VFS               page cache, write ordering, native and browser storage
```

- Each layer has a narrow interface and depends only on the layers below it.
- One format description drives the reader, writer, validator, inspector and generated
  fixtures, so they cannot drift apart.
- The object models are thin. Recordset behaviour lives in the ISAM layer, so DAO, ADO
  and SQL share one implementation of each behaviour.
- Components declare whether they are portable or native-only. Portable components do
  no direct I/O; in the book's Rust design they build for wasm32.

### Values and expressions

- The shared value is the platform Automation VARIANT with real BSTR strings (24 bytes
  on Windows x64), the representation CalcVBA uses. Conversions, scalar behaviour and
  the VBA function library come from shared foundation services, so a value behaves the
  same in a query as in VBA.
- Query expressions follow ACE's expression service: Access context, VBA semantics and
  ACE's sandbox rules. Host functions (for example VBA user-defined functions) are an
  explicit opt-in; queries that use them are marked as not portable to Access.
- The executor starts simple. Faster execution comes only where measurements show the
  need, and the plan shown is the plan run.

### Concurrency, writes and crashes

- **In one process:** full ACE in-process semantics from the first version. Each
  Workspace or Connection is a separate locker and several private change sets may be
  open at once. Conflicts follow ACE's page or record granularity, retry settings and
  errors; black-box experiments define visibility and conflict policy.
- **Across processes:** all four process-sharing steps (bidirectional exclusion, many
  concurrent readers, coherent reading beside an ACE writer `W-11`, and full shared
  writing `W-12`) run through one unified `ICompanionLockFile` / `NativeCompanionSession`
  interface across Windows `.laccdb`/`.ldb` (live `ACE 16 ↔ CalcDb` verified) and Linux
  `F_OFD_SETLK` (live two-process verified).
- **The file is the truth.** There is no side format and no private write-ahead log;
  every completed write leaves a valid Access file. The starting write order writes one
  final image per page per publication unit, with experiments deciding order and timing.
- **Crash parity.** After a crash, the next opener must find a state no worse than an
  ACE crash at the corresponding point, with the same commit-survival rules. The
  preferred method records ACE's writes and flushes, rebuilds crash states offline and
  runs both engines' states through the same openers. Exact classification is ambitious;
  its method and limits are settled during implementation. Optional undo (D-UNDO-2) is
  not planned.
- Time, I/O, scheduling and randomness enter only through explicit interfaces, so any
  interleaving can be replayed from a seed with injected faults. Background work has an
  owner, a budget and a cancellation protocol, and never runs foreign code under an
  internal lock.

### Oracles and evidence

- The oracles are 64-bit ACE and Access on Windows. Retained
  observations are committed keyed by their inputs; the ACE/Access build is
  provenance, never a condition. [The Plan](docs/the-plan.md) §2 says how evidence is
  captured, retained and indexed.
- One oracle, one corpus and one differential harness compare typed values, errors,
  object transitions and bytes. The file corpus is a product in its own right.
- Office automation drives only processes our scripts started, never changes Trust
  Center, macro security or HKLM, and handles dialogs through UI Automation.
- Allowed sources: black-box observation of Access and ACE and of the files they write;
  public documentation and published research; Jackcess (Apache 2.0) as exact material,
  with attribution in a licence ledger; mdbtools (LGPL/GPL) for facts only. Observation
  and control tooling for ACE, including a kernel driver, is allowed.
- **Decompiling or disassembling proprietary binaries is never allowed.**

### Clean room

FrankenSqlite and its sibling projects (asupersync and others) are successful embedded
engine reimplementations that CalcDb learns from. Their licence excludes OpenAI and
Anthropic, whose models build much of DNA Calc. So:

- CalcDb does not depend on, vendor or port code from those projects.
- Their sources are read only by people and by non-excluded models, outside this
  repository ([tools/cleanroom-reader](tools/cleanroom-reader/README.md) runs on kode-fi).
- Their findings enter only as reviewed conceptual notes under `docs/research/`, with a
  provenance line. They supply concepts, never code, identifiers or copied text.
- No agent working in this repository reads those projects or the kode-fi `~/cleanroom`
  workspace.

### Relation to other DNA Calc projects

- **CalcVBA** is the main caller (through DAO and ADO) and uses the same shared VARIANT
  representation. CalcDb's specification is decoupled from CalcVBA's: CalcDb behaves as
  ACE does and does not depend on how a VBA host is built or threaded.
- **Shared foundation services** supply conversions, VBA functions and portable COM.
- **DNA Calc host** loads add-ins, routes DAO/ADO activation to CalcDb, supplies storage
  and provider references, and uses CalcDb for external-data features.
- **Add-ins** (VBA projects, `.xll` add-ins, .NET add-ins using the DAO interop
  assembly) call CalcDb inside the DNA Calc process, unchanged.

### Quality rules

- Matching ACE is the definition of correct. Every corrected difference becomes a test.
- A refusal (a feature CalcDb does not model) is a typed result that names what is
  missing. Pass means matched the oracle; fail means mismatched, refused or missing,
  counted over all cases.
- No hard-coded answers, weakened assertions or regenerated expected results.
- One of everything: one format description, one ISAM, one evaluator, one oracle, one
  harness. Extend it rather than duplicate it.
- Prefer working code and clear tests over process apparatus.

### Order of work and open questions

How the work is undertaken is in [The Plan](docs/the-plan.md). The work packages W-01 to
W-12, their slices and dependencies are in
[I-16](docs/book/I-16-development.md) and [II-16](docs/book/II-16-development.md). In
priority order: obstacles on the actual DAO/VBA path first, then bulk SQL, then browser
performance; ADO may proceed alongside DAO. The first joined goal is an unchanged caller
reading real field values from a native file through CalcDb's COM object model.

Open questions are native facts that experiments will settle, each with its card in
A-02. II-16 §33 lists the most consequential: crash and flush classification, lock and
visibility protocols, exact format and key variants, object and error policies, and the
host, portable and browser mechanisms.

## Licence

MIT; see [LICENSE](LICENSE). Third-party exact material (Jackcess, Apache 2.0) is
recorded in the licence ledger when it enters the code.
