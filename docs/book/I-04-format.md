# I-04. Format, rows, long values and allocation

Book **v1.2.1** · 2026-12-28 · [Release record](00-book-release.md).

**Requirement trace:** Primary: RQ-PROD-03, RQ-PROD-04, RQ-PROD-05, RQ-STORE-03, RQ-FMT-01, RQ-FMT-02, RQ-FMT-03. Shared obligations: RQ-LATE-01, RQ-LATE-03, RQ-LATE-04, RQ-OUT-01, RQ-OUT-02, RQ-SRC-01, RQ-ORACLE-02, RQ-STORE-01, RQ-STORE-02, RQ-TYPE-01. Full requirement text and Part II ownership are in I-16.

## One description, independently checked

**D-FMT-1 — Observed / Decided.** Maintain one machine-readable format description for each evidenced Jet 4/ACE variant. A rule names its byte order, location, width, conditions, bounds, reference/ownership meaning and evidence source. Generate or specialize reader, writer, validator, inspector and structured fuzz generators from it. Specialization produces direct checked field access; a DAO loop should not interpret a general schema language for every field.

That description includes index envelopes and key framing as well as data pages and rows. It also owns catalog bootstrap/schema records, the property grammar and the new-database recipe. II-04 §1.1 gives a worked index-prefix rule whose generated accessors, emitter, validator, inspector and malformed generators share one source. Sort weight tables have their own explicit identity; no index or catalog writer keeps an independent set of format literals.

Select an immutable `FormatDescriptor` from verified file-header facts, then pass it explicitly. Keep file-format features, sort descriptors and executable ACE build provenance separate. Jackcess's descriptor defines 4096-byte Jet 4 pages and derives later Access layouts from that family; this supports a common layout framework, not the assumption that all future or unknown variants are understood.[^format] R-FMT-1 confirms the supported signatures, layouts and feature combinations using independently generated Access files. A generated reader, writer and validator can agree on the same wrong description: only independent evidence establishes compatibility.

## Bounded row and text decoding

**Figure F-05a — candidate data-page byte regions.** Numeric hypothesis from the pinned Jet 4-family reference; emitted as a Markdown table, not ACE-confirmed. II-03 gives complete page and map examples; II-04 binds their record bodies to real column descriptors.[^format][^table]

| Page region / offset | Candidate interpretation | Required checks |
| --- | --- | --- |
| `+0`, `+2..3` | Kind byte; little-endian free-byte count | Kind01 alone does not distinguish ordinary, map-declaration and LVAL data. |
| `+4..7`, `+8..11` | Ordinary TableDef owner or subtype-specific bytes; opaque/write-stamp area | Interpret by subtype; preserve unexplained bytes. LVAL uses literal `4C 56 41 4C`. |
| `+12..13` | u16LE slot count | Structural reader capacity 256; provisional writer limit 255. Directory and actual page bounds are checked separately. |
| `[14,14+2N)` | Two-byte slot entries | Offset mask 1FFF; deleted 8000 and overflow 4000 need contextual root/target interpretation. |
| Masked slot start to preceding start, or 4096 for slot 0 | Candidate row extent | Validate boundaries, overlap and contextual ownership before exposing a slice. |
| Other ranges | Padding, admitted free space or protected bytes | Neither zeros nor a missing known reference proves reusable space. |

**Figure F-05b — candidate stored-record regions.** Numeric hypothesis for the ordinary Jet 4-family table-row envelope; emitted table, not ACE-confirmed. Let L be its checked extent, C the initial u16LE physical-column count, M=ceil(C/8), T=L−M and V its stored variable-slot count when that trailer exists.[^table][^column]

| Record region / coordinate | Candidate interpretation | Required distinction |
| --- | --- | --- |
| `[0,2)` | Row's own physical-column count C | Historical/deleted positions differ from today's active count and display order. |
| `2 + fixedOffset` | Fixed field extent from its column descriptor | Ordinary Null fixed fields retain their storage; payload width is type/wrapper dependent. |
| Payload end EOD through trailer start D | Possible padding | EOD can be less than D; padding is not variable-field content. |
| `T−2`, `T−4−2j`, `T−6−2j` | V, start[j], end[j], all u16LE | The variable directory stores reversed starts; final end is EOD at D=T−2V−4. |
| `[T,L)` | Low-bit-first physical-column mask | Ordinary fields use presence; ordinary Boolean uses the value bit. Calculated Boolean has a wrapped payload. |

An old row can predate the current variable columns and lack a variable trailer. Check row presence before a variable lookup; do not infer a trailer from today's schema alone. Neither the reference's active-column limit nor its provisional 255-slot writer policy bounds the row's u16 historical count to 255. The reader's independent slot domain is 0–255, giving 256 addressable slots. II-04 supplies two complete row fixtures, safe lookup/encoding and the calculated-field exceptions; R-FMT-1/2 confirm the coordinates and valid native shapes.

**Decoder obligations.** The following checks apply after selecting the evidenced physical layout.

| Component | Decoder obligation |
| --- | --- |
| Page header and row-slot directory | Check page kind, directory bounds, slot flags and row extent before exposing a slice. |
| Physical column metadata | Distinguish stored column identifiers/positions from current display order and names. |
| Fixed values | Validate field extent and type-specific encoding; return a bounded physical view. |
| Variable-value directory | Check counts, arithmetic, offsets and overlap rules before indexing or allocating. |
| Null/Boolean metadata | Interpret with the field type; do not apply one generic Null rule to every bit. |
| Overflow/long-value reference | Validate the locator, ownership and traversal budget before following it. |
| Unknown spans | Retain bytes with their containing structure and relocation restrictions. |

The table describes required checks, not new rejection semantics. A malformed-input outcome carries enough detail for the boundary to reproduce the oracle's error; accepting damaged data must never permit an out-of-bounds access.

For ordinary noncalculated Boolean fields, Jackcess and ACE store the value through the row mask. Calculated fields instead use a result wrapper selected by native flags and the `ResultType` property (a `Byte` carrying the native type code — `0x01` Boolean, `0x0A` Text/Memo, `0x10` Decimal — even where the column block's stored type code differs; empty payload is `Null`, and calculated Memo writes `TypeCode = 0x0A` with `Length = 0` plus trailing LVAL maps, `evidence/r-cplx-rebuild/`, `evidence/r-q113-ready-gate/`).[^calculated] Extended Date/Time (`DATETIME2`, `0x14`) uses ACE's observed 42-byte ASCII layouts (15 day digits for table-type DAO puts, 19 day digits for SQL `INSERT`, and 19 day digits with `:0` scale for SQL `UPDATE`/Dynaset `Edit`), closing `RQ-TYPE-01` (`evidence/r-q-fmt-sort/dt2-ticks-accdb/`, `r-q49-dt2-draftprops/`, `r-q104-ready-gate/`). The ordinary compressed-text reader handles alternating compressed and uncompressed segments.[^column] Accordingly, CalcDb uses a checked state machine for native text, preserving arbitrary UTF-16 units and checking segment boundaries. It neither assumes a whole value has one compression state nor rewrites untouched text into a preferred encoding. Null, empty text, embedded zero units, unpaired surrogates and malformed transitions receive separate corpus cases. Reader acceptance and writer encoding policy are separate evidenced rules.

## Long values and space ownership

Long values use explicit native forms and location references. The inspected reference implementation supports inline, single-external and chained forms; usage maps have inline and reference forms.[^long] CalcDb models those structures directly. A chunk iterator owns its current pin, validates each next locator and cumulative length, and has bounded traversal with cycle detection. Consumers may stream when their contract permits; materialization reserves its complete budget first. Premature chain termination, contradictory lengths and duplicate ownership produce a typed damaged-data result for oracle mapping, never silent truncation adopted from a reference reader.

Separate the database's allocation view, each object's ownership map and its available-space candidates. LVAL ownership is described by per-column owned and available maps distinct from the table's data maps; a reference reader's legacy buffer fallback does not establish native ownership.[^long][^table] “Owned” does not mean “has room,” and “has room” does not mean “free.” Sealed ACE 16 observations refine LVAL reclamation and spill: on Jet 4 MDB, removing the top slot from a full LVAL page (`!inFreeMap`) returns that page to the LV `FreeMap` (`evidence/r-q112-ready-gate/mdb-lv-replace-full-page-committed-mdb/`); on ACCDB, `MSysObjects.LvProp` shared page-44 spills follow exact 2-page `FreeMap` thresholds (`evidence/r-q113-ready-gate/msys-objects-lvprop-shared-spill-accdb/`). Allocation reserves candidate pages/slots privately, checks the encoded result's capacity, and updates all required native maps and references in the mutation plan. Usage-map expansion and inline-to-reference transitions are structural operations; within the pure ACE `.accdb` specification, Page 1's 69-byte global free-map declaration covers up to ACE's hard `524,287`-page ceiling (`2 GiB - 4 KiB`, `DAO 3049`), while the opt-in `64 GiB` Large-File Mode extension (UsageMap relocation, Page 0 `0x80` seal, `MSysDb.LvProp` `"CalcDbLargeMode"`) is specified separately in Extension Addendum [A-04](A-04-large-file-mode.md). R-FMT-2 exercises boundaries, reuse after deletion and long-value growth/shrinkage rather than only small round trips.

**Figure F-06 — row, long-value and allocation relationships.** The graph distinguishes ordinary table maps from the applicable LVAL-column maps identified in native metadata. R-FMT-2 confirms each reference and ownership edge for the target.

```mermaid
flowchart TD
    T["Table descriptor"] --> O["Owned-page map"]
    T --> A["Available-space candidates"]
    T --> P["Data page"]
    O -->|"owns under native rules"| P
    A -.->|"candidate, not ownership proof"| P
    P --> R["Stored row"]
    R --> D["Long-value descriptor"]
    D --> I["Inline bytes"]
    D --> X["External chunk"]
    X -->|"checked next locator"| N["Next chunk or terminator"]
    T --> C["LVAL column map descriptors"]
    C --> L["Applicable LVAL owner and available maps"]
    L -->|"native membership"| X
```

The allocator's global free-space view is checked separately before any reservation. A next pointer proves reachability only after bounds and identity checks; it does not alone prove exclusive ownership, and any sharing rule remains explicit.

## Preservation is part of every mutation

**D-OPAQUE-1 — Observed / Decided.** Represent understood fields alongside retained raw spans, opaque objects and reference constraints. Preserve unmodelled properties and front-end payload bytes exactly. Do not reconstruct the database from understood tables alone. Moving an opaque region is permitted only when R-PRESERVE-1’s protected-reference and relocation cases establish its reference/ownership rules; copying its bytes to a different place is not automatically preservation.

Every row, index or catalog edit builds a `MutationPlan`: expected identities/generations, read dependencies, changed byte ranges, new/free allocations, reference changes, preserved ranges, memory/spill reservations and required persistence steps. Preflight the complete physical mutation before publishing any part. Preparation must not invoke or repeat VBA callbacks speculatively, or change ACE-visible evaluation/error order. On application, validate that its dependencies still match. This uses the reports' preflight and generation concepts without importing whole-file replacement or rename-based publication.[^preflight]

For insertion, choose an owned page with sufficient encoded space or reserve a new page, then plan row/slot, index and map changes together. For a growing update, calculate relocation/overflow effects before overwriting the old row. A three-byte Boolean-only root first needs a locator-sized extent: provisionally repack its original page while retaining the same slot and every neighboring identity, then install the complete four-byte stub. Native-permitted movement of an eligible larger neighboring body can supply space when ordinary compaction cannot; unknown spans remain protected. R-FMT-2/FMT-SHORTROOT selects that expansion or changes the writer rule, including the no-fit outcome. An inability to establish the required transition remains a compatibility gap, not a successful implementation of growth. For deletion, remove required references and account for associated long-value storage according to native ownership rules. Repack only structures whose complete relocation rules are known; preserve protected spans. If a required reference remains unknown, refuse before mutation and record the missing compatibility case.

These plans provide logical mutation preparation under **K-PREFLIGHT**; **K-FORMAT** supplies their checked physical interpretation. D-WRITE-1 starts with one final image per physical page in each publication unit. Initialize new targets, then provisionally publish changed data, final indexes and catalog references, final existing map images, any permitted tail change, and the evidenced resolution/flush work. A map can combine allocation and retirement, so this candidate does not promise allocation-before-reference and retirement-after-reference at every cut. R-CRASH-1 tests the order alternatives and selects repeated images if needed. Local lockers compose their accepted changes over the current base under the short publication gate; rollback preserves other lockers and retained reader sources. No own WAL, replacement database or automatic repair supplies correctness (I-08/II-08/II-09).

For a new database, synthesize an image from `profile.creation.recipe` through these same row/index/catalog/property encoders. II-06 maps CreateDatabase's locale/options to an admitted format and General-family sort, lists each profile's system objects and closes the initial allocation graph. R-CAT-1/CAT-NEW supplies an empty native control for every admitted option and classifies every page. The creation lease, partial-file failure, native reopen and completed-write checks are part of that design; an unexplained seed blob is not the implementation.

Database-level encryption (`W-L1`: Jet 4 RC4 and ACCDB Agile AES-256-CBC/SHA-512), complex/calculated/history fields (`W-L3`), and native compact-and-repair (`W-L4`) are promoted into v1.2 scope (I-14/II-14). Encryption wraps physical page access through a format-specific codec, with keys owned by the connection and no plaintext persisted accidentally. Complex fields retain descriptors and ownership hooks; unknown chains constrain edits. The compact-and-repair engine reuses checked traversal and relocation, while ordinary reads never silently repair. Front-end objects remain readable raw content and are never executed.

## Cost and acceptance

For a scan, cost is pages visited plus requested field decoding, rather than allocation per row or per column. A scalar update's logical write set includes its data page, affected indexes, maps and any long-value changes; measure distinct pages, rewritten bytes, repeated writes and flushes separately. Preflight buffers grow with the mutation's touched structures, with bounded spill for large actions; they do not require a full-file image.

R-FMT-1/2 and R-PRESERVE-1 compare ACE-created fixtures, CalcDb mutations, ACE/Access reopen and Compact & Repair outcomes, plus protected-region byte identity. T-COMPACT-1 links write kinds to possible structural damage and detecting checks; its closed per-write list and precise acceptance are completed during implementation. Full-file byte identity is neither expected after a legitimate edit nor used as a substitute for structural and behavioral checks. Exact source-file/resource licensing remains recorded before any future port; the present design reuses no reference code.

## Deciding experiments

The full fixtures, captures, branch choices and effort estimates are in [A-02](A-02-experiments.md); the complete source ledger is in [A-01](A-01-sources.md). By v1.2.1, `R-FMT-1`, `R-FMT-2`, and `R-PRESERVE-1` are empirically observed and sealed against real ACE 16 builds in `evidence/` (including `r-fmt-1/`, `r-fmt-2*`, `r-preserve-1/`, `r-q-fmt-sort/`, `r-q44`–`r-q115`, `r-access-reopen-preservation/`), while `R-WASM-1`, hardware power-loss `R-CRASH-1` cuts, and SMB `WRITE-NET` remain unexecuted.

**R-FMT-1 (L)** selects file-visible descriptor boundaries from independently created Jet 4/ACE fixtures, starting after R-ORACLE-1. Unexplained signatures or byte ranges remain explicit and block claims of support for affected writes; the [full card](A-02-experiments.md#r-fmt-1--format-families-descriptors-and-minimal-valid-files) defines the discriminating creation and inspection cases.

**R-FMT-2 (L)** establishes complete row, long-value, ownership, allocation and index mutation obligations for each R-FMT-1 descriptor. FMT-SLOTS256 distinguishes read bounds from writer limits; FMT-SHORTROOT selects short-root expansion. Its [full card](A-02-experiments.md#r-fmt-2--rows-long-values-allocation-and-native-mutations) separates ordinary mutation evidence from R-CRASH-1, with cursor and transaction observations added to the branches that need them.

**R-PRESERVE-1 (M)** permits a mutation only after protected bytes and their identity, references, ownership and reachability survive the independent interoperability checks. It builds on R-FMT-1/2; unknown relocation keeps the affected write refused and counted as missing compatibility, under the [full card](A-02-experiments.md#r-preserve-1--opaque-objects-protected-bytes-and-shared-references).

[^format]: [S-JACK-FMT] Jackcess, [JetFormat.java at be0a2139b087a227d14cafd4ea231306a5a3a862](https://github.com/jahlborn/jackcess/blob/be0a2139b087a227d14cafd4ea231306a5a3a862/src/main/java/com/healthmarketscience/jackcess/impl/JetFormat.java), selected profile constants; exact pinned licence/header/hash/read extent in A-01. Earlier unpinned readings are separately retained there; no target ACE observation is claimed.
[^table]: [S-JACK-TABLE, S-JACK-NULLMASK] Jackcess, [TableImpl.java](https://github.com/jahlborn/jackcess/blob/be0a2139b087a227d14cafd4ea231306a5a3a862/src/main/java/com/healthmarketscience/jackcess/impl/TableImpl.java) and [NullMask.java](https://github.com/jahlborn/jackcess/blob/be0a2139b087a227d14cafd4ea231306a5a3a862/src/main/java/com/healthmarketscience/jackcess/impl/NullMask.java), same pin; row, overflow, mask and column-map facts, not native writer-policy evidence.
[^column]: [S-JACK-COL] Jackcess, [ColumnImpl.java](https://github.com/jahlborn/jackcess/blob/be0a2139b087a227d14cafd4ea231306a5a3a862/src/main/java/com/healthmarketscience/jackcess/impl/ColumnImpl.java), same pin; selected ordinary Boolean/text and descriptor facts; no Java coercion or source adaptation.
[^calculated]: [S-JACK-CALC] Jackcess, [CalculatedColumnUtil.java](https://github.com/jahlborn/jackcess/blob/be0a2139b087a227d14cafd4ea231306a5a3a862/src/main/java/com/healthmarketscience/jackcess/impl/CalculatedColumnUtil.java), same pin; wrapper/Boolean/numeric distinctions, with native qualification in R-FMT-2.
[^long]: [S-JACK-LONG, S-JACK-MAP] Jackcess, [LongValueColumnImpl.java](https://github.com/jahlborn/jackcess/blob/be0a2139b087a227d14cafd4ea231306a5a3a862/src/main/java/com/healthmarketscience/jackcess/impl/LongValueColumnImpl.java) and [UsageMap.java](https://github.com/jahlborn/jackcess/blob/be0a2139b087a227d14cafd4ea231306a5a3a862/src/main/java/com/healthmarketscience/jackcess/impl/UsageMap.java), same pin; native forms/map descriptors; reference truncation and allocation choices are not adopted as ACE behavior.
[^preflight]: Supplied `asupersync-report.stage1-part2.md` §§2, 4, 8; `asupersync-report.stage1-part4.md` §5; `frankensqlite-report.stage1-part1.md` §7 and `frankensqlite-report.stage1-part2.md` §§4–7. Concept input only; generated-test agreement does not establish ACE semantics.
