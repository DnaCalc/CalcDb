# The Book of CalcDb: PDF rendering and independent Claude review

Book **v1.4** · 2027-01-02 · PDF and independent-review companion.

## 1. Edition and evidence

The v1.4 manuscript contains **40 book-content Markdown files plus this companion: 41 Markdown files**. The scope preamble, `00-scope.md`, follows the release record, and the formally demarcated Extension Addendum `A-04-large-file-mode.md` follows `A-03-reconciliation-audit.md` so the 32 Part I/II chapters remain a 100% pure ACE-compatible specification. A packaged edition also has `book-manifest.v1.4.json` (preserving `book-manifest.v1.3.json`, `book-manifest.v1.2.1.json`, `book-manifest.v1.2.json`, and `book-manifest.v1.1.json` intact); the manifest is the forty-second archive member, not a chapter. Use the supplied v1.4 sources as the baseline and read `00-book-release.md` for the version policy.

`A-03-reconciliation-audit.md` is the v1.4 author reconciliation. It records all **83 core ACE requirement outcomes** plus the **6 demarcated Extension Addendum outcomes (`RQ-LARGE-01`–`06`)** owned by `A-04-large-file-mode.md`, nine completion criteria, preserved historical `RC-01`–`66`, appended `RC-67`–`71`, and the governed `AcceptedDifference` ledger (`RC66-AD-01..07`). Challenge its stated closures, gaps and limits as well as its covered designs; document completion does not substitute for independent verification. The separately supplied `A-04-review.claude-fable-5.2.v1.0.md` remains the external historical independent review of v1.0, distinct from Extension Addendum `A-04-large-file-mode.md`. It is a historical revision input, not a review of v1.4, and is not overwritten by the new review described here (`A-05-review.v1.4.md`).

**Evidence boundary.** Book v1.4 rests on **`5,706` sealed JSON black-box captures across `214` folders** (`evidence/`, `202` comparable folders in `probes/compare-set-wide.json`, including `21` Large-File Mode records in `evidence/r-large-1/` + `r-large-1-supplement/`, real `odbc32.dll` + `ACEODBC.DLL` `r-odbc-1-dm/`, native `ACEOLEDB.DLL` `r-oledb-1-native/`, pumped-STA `ADO-ASYNC` `r-ado-async-pumped/`, Access 16 `R-UDF-1` & reopen preservation, `.NET 4.8`/`.NET 11`/SxS, `II-09 §20` mixed-engine locking, ETW `dbForceOSFlush` write-order traces, 7-LCID `oleaut32.dll`, and `r-q117`–`r-q130` empirical contracts) and working C#/.NET 11 realizations of the `81/81` core construction slices plus `W-14` planner unification and `RC-67`–`71`. Only **two** experiment domains remain **explicitly specified and unexecuted** in v1.4: live browser `R-WASM-1` (OPFS/SAB/Web Locks) and hardware power-loss / kernel-driver `R-CRASH-1` cuts (plus multi-machine SMB `WRITE-NET`). Figures are rendered by the PDF build. The rendering report records the pages and assets actually inspected; a version update does not establish visual inspection or close the remaining unexecuted domains.

Preserve the original v1.4 archive and any supplied manifest unchanged. The tasks below create derived PDFs and a separate review appendix. They do not authorize automatic changes to the manuscript or reversion to the v1.0, v1.1, v1.2, v1.2.1, or v1.3 packs.

## 2. Recommended sequence

1. Preserve the v1.2 archive and extract a working copy.
2. Run the rendering prompt below. It asks for a representative pilot, followed by the complete PDF and verification materials.
3. Start an independent Claude Fable 5.2 review in a fresh session using the Markdown and governing inputs. Content review can run while the PDF is being prepared.
4. Supply chapter PDFs or figure images for a separate visual pass. Keep technical findings and rendering observations distinct inside the same review appendix.
5. After the review is complete, decide which recommendations to accept in a separate authoring task. A later edition can include the review appendix as back matter while preserving the reviewed baseline's identity.

## 3. Rendering approach

Prefer an existing maintained project build if one is supplied. Otherwise, the recommended fallback is **Pandoc with LuaLaTeX**, with Mermaid diagrams rendered to vector assets before typesetting. Pandoc supports PDF generation through LaTeX; its documented multi-file behavior requires deliberate handling of footnotes and links. `--file-scope` helps with repeated per-file identifiers but does not, by itself, solve cross-file links. [1]

Mermaid CLI supports SVG, PNG and PDF output. Run any Markdown transformation on derived copies only. Pin a compatible tool version and inspect its current options rather than copying an old command line. [2] Multi-page tables can use LaTeX's `longtable`, with repeated headers and consistent column widths; exceptionally wide tables still need layout decisions. [3]

Use a readable single-column technical-book layout. The original page estimates are not pagination targets. Keep technical bytes, numbers, pseudocode, IDs and qualifications intact. Any necessary presentation transformations belong in the build layer.

### Prompt 1: build and verify the PDF

Give this prompt to an agent with filesystem access and the ability to run a PDF toolchain. Supply the archive or its extracted directory. Replace the input location if needed.

```text
Render The Book of CalcDb, using the v1.4 sources from
calcdb-book.v1.4.zip, into a professional, searchable PDF.

This is a rendering task. Treat all existing book and input files as
read-only. Do not revise technical content, update book-record.md,
renumber established IDs, shorten chapters, remove uncertainty labels,
or apply editorial corrections. Record suspected source defects in the
rendering report. Make layout changes in derived build inputs, filters,
templates and generated assets only.

INPUTS AND ORDER

Read 00-book-release.md, 00-scope.md, book-manifest.v1.4.json,
book-record.md and 00-stage0-plan.md. Verify the actual archive contents
against the supplied manifest and record SHA-256 hashes before building.
If no manifest is supplied, record that limitation and derive an explicit
build inventory from the actual v1.4 files and the order below; do not
claim a manifest comparison. Do not use a filename glob or the archive's
incidental order as the reading order.

Build one complete edition in this order:
1. A generated title page and table of contents identifying Book v1.4,
   followed by 00-book-release.md and 00-scope.md as release front matter.
2. Part I: I-01 through I-16, in numeric chapter order.
3. Part II: II-01 through II-16, in numeric chapter order.
4. Core appendices A-01-sources.md, A-02-experiments.md and
   A-03-reconciliation-audit.md, followed by the explicitly demarcated
   Extension Addendum A-04-large-file-mode.md, in that order.
5. Clearly labelled Project records back matter containing
   00-stage0-plan.md and book-record.md, unchanged.

Account for all 40 book-content Markdown files. The companion prompt
guide and JSON manifest are build inputs, not book chapters; all 41
Markdown files must match their supplied manifest hashes when that
comparison is available (42 archive members including
book-manifest.v1.2.json). Do not include old archives, unrelated inputs,
the historical external review A-04-review.claude-fable-5.2.v1.0.md, or
this guide as book chapters. Preserve the edition identity of historical
v1.0 and v1.1 audit and review material. Do not present v1.0 or v1.1
audit counts as v1.2 checks, still-unexecuted experiments (R-WASM-1,
R-ODBC-1 Driver Manager, power-loss R-CRASH-1) as executed results, or a
PDF build as proof of visual review.

BUILD

Inspect the available build environment. Reuse a maintained project
build if it supports the requirements below; otherwise establish a
reproducible Pandoc/LuaLaTeX build with a pinned, compatible Mermaid CLI.
Use a separate build directory and record tool, browser and font versions.
Check the installed tools' current options instead of assuming old flags.

Use A4, single-column pages as the default, with readable body and mono
fonts, contents, PDF bookmarks, page numbers and clear part/chapter breaks.
Use fonts that cover the actual Unicode text. Preserve existing chapter
and figure labels without a second automatic numbering scheme.

Resolve footnotes and links deliberately. Parse chapters with independent
identifier namespaces or an equivalent document-aware method. Map each
(source filename, source anchor) to a unique PDF destination. Rewrite
local chapter.md and chapter.md#anchor links in the build layer. Preserve
external URLs and validate destinations. Do not assume --file-scope alone
repairs cross-file links. Preserve the meaning of source citations.

Inventory Mermaid fences separately from all figures and captions. Render
every Mermaid diagram as a real diagram, preferably a cropped vector PDF
asset suitable for the selected engine; retain useful SVG/source assets.
Preserve caption text and IDs. Report any raster fallback. Reconcile the
book's figure inventory without treating all figures as Mermaid diagrams
or silently changing intentional caption reuse.

Keep tables readable. Allow multi-page tables with repeated headers;
use landscape or a wider presentation for exceptional cases. Do not
shrink whole pages to illegible text. Inspect tall rows and long URLs.

Preserve code, numeric literals, hex bytes, offset alignment, mathematical
symbols and pseudocode. Permit page breaks where needed. Any visual line
wrap must be clear and must not corrupt copied technical content. Do not
change the algorithm or bytes merely to fit the page.

PILOT, THEN COMPLETE BUILD

First render a representative pilot containing the widest table, a
multi-page A-01/A-02 section, the 83-row core + 6-row Extension Addendum
A-03 audit tables, A-04-large-file-mode.md (including its state diagram
and wide audit tables), a large Mermaid figure, a long code/hex block,
Unicode-heavy text, dense footnotes, and genuine cross-file links.
Include repeated per-file footnote labels if present. Select stress cases
from the actual files, not only easy opening pages.

Render the pilot PDF pages to images and inspect them. Correct build-layer
problems, then continue automatically to the full edition. Do not add an
approval pause between a successful pilot and the complete build.

Verify chapter order, input coverage, headings/IDs, citation and footnote
presence, figure/caption mappings, internal destinations, missing glyphs,
missing images and layout warnings. Check searchable extracted text for
content loss, but do not use text extraction as a substitute for visual QA.

Generate all-page contact sheets and inspect them; inspect dense, unusual
or flagged pages at full resolution. Include figure/table-heavy pages and
chapter boundaries. Record exactly what was visually inspected. Never
claim every page was checked at full resolution if only samples were.

DELIVERABLES

- The-Book-of-CalcDb.v1.4.pdf, with all canonical material accounted for.
- A rerunnable build command/script, configuration, filters/templates,
  manifest, required assets and recorded tool/font versions.
- A concise rendering report: actual page count, structural checks,
  visual-inspection coverage, remaining defects and source-hash comparison.

Verify the original source hashes are unchanged. A rerunnable build is
required; claim byte-identical reproducibility only if demonstrated.
If blocked, preserve completed work and state the concrete blocker and
remaining task. Do not present an unchecked build as a finished edition.
```

### Prompt 2: resume rendering or fix the derived PDF

```text
Continue the v1.2 PDF build from its existing manifest and rendering
report. Keep every canonical source unchanged. Resolve the remaining
layout, diagram, font, footnote or navigation problems in the build layer,
rerender affected material and run the final full build. Repeat the checks
needed for those changes, then update the rendering report with exact
inspection coverage, remaining limitations and unchanged source hashes.
Deliver the completed PDF and the rerunnable build materials.
```

## 4. How to give the book to Claude Fable 5.2

The intended independent reviewer is **Claude Fable 5.2**. Use a fresh Claude Code session in an isolated extracted review copy, with the sources read-only and a separate writable output directory. Verify the requested model's availability and exact identifier against the selected provider before starting. The model-configuration documentation describes exact identifiers, aliases and provider differences. [4][5]

Select the verified identifier with Claude Code's `--model` option. Record the actual model and provider exposed by the running session, including any change during the review. An alias or a requested command-line name alone is not evidence that the intended model served every step. If the account/provider cannot serve Fable 5.2, record that blocker rather than silently substituting another model.

### Inputs to provide

| Input | Purpose |
| --- | --- |
| All 40 book-content files from `book-manifest.v1.4.json` | The reviewed baseline, including `00-scope.md`, `A-01`/`A-02`/`A-03`, Extension Addendum `A-04-large-file-mode.md`, release front matter, plan and record; this guide is companion instruction material |
| `gpt6pro-book-prompt.md` | Original assignment and completion criteria; its authoring commands are not review write authority |
| `decisions.md`, `work.md`, and `docs/work/book-v1.2-change-ledger.md` | Settled v1.1 `PRD-01`–`09` / `PRW-01`–`58` (`PRW-37` dropped) and v1.2 `PRD-v1.2-01`–`08` / `CR-v1.2-01`–`38` owner decisions |
| `A-04-review.claude-fable-5.2.v1.0.md` | Historical external v1.0 review and finding provenance (distinct from Book v1.2's Extension Addendum `A-04-large-file-mode.md`) |
| `CHARTER.md`, `calcvba-integration-note.md`, and `docs/work/qualified.md`, when supplied | Compatible context, integration input, and sealed ACE 16 / driver / Access 16 qualification ledger (`5,706` records across `214` folders, `202` comparable), subject to final owner decisions and `00-scope.md` |
| The settled premises reproduced in Prompt 3 | Current v1.2 scope, language-neutrality, multi-user locking, peer-adapter, crash, evidence-boundary and Extension Addendum rules |
| `synthesis.md`, `frankensqlite-report.md`, `asupersync-report.md` and the nine cleared first-stage parts | Permitted concept input, when supplied; not requirements or ACE observations |
| Rendered PDF/chapter PDFs or figure exports | Optional visual review, with the inspected edition and coverage recorded separately |

The original scope source remains in A-01 as provenance. Use `00-scope.md`, sections S1–S7, for substantive scope references.

The nine first-stage files are `frankensqlite-report.stage1-part1.md` through `frankensqlite-report.stage1-part3.md`, and `asupersync-report.stage1-part1.md` through `asupersync-report.stage1-part6.md`. Do not assume the book archive contains these original inputs. A missing permitted report must be recorded as a limitation, not replaced by excluded online source material.

A-03's conclusions apply only to the edition and evidence it names. The independent reviewer checks the current v1.4 files and tests the audit's applicable conclusions rather than treating an earlier edition's result as current proof. The reviewer writes a separate v1.4 review appendix (`A-05-review.v1.4.md`) and leaves `A-03`, Extension Addendum `A-04-large-file-mode.md`, and the historical v1.0 review `A-04-review.claude-fable-5.2.v1.0.md` unchanged.

Keep an untouched archive elsewhere. Use genuine read-only permissions or a read-only mount where practical, plus a before/after hash comparison. Give the reviewer a writable output location for `A-05-review.v1.4.md`. Temporary analysis files may live outside the source tree; the sole final review deliverable is that appendix.

### If using claude.ai instead

Create a fresh project, select Fable 5.2, and provide extracted files or clearly delimited text bundles. If a surface does not accept Markdown, make `.txt` copies with original filenames and start/end markers; leave the originals intact. Do not assume an uploaded ZIP has been extracted.

Check the selected product's current upload, context and PDF-processing limits before choosing bundles or chapter PDFs. Supply images or page sets the selected surface can actually inspect for a visual pass. Project retrieval and a successful upload do not establish that every file or page was read; require the coverage table in the prompt. [6][7]

For an API review, check the chosen model, account and endpoint's current context and PDF limits, measure the actual inputs, and reserve room for analysis and output. A file reference does not remove context limits. Record any splitting, retrieval or visual-processing limitations in the review. [8][9]

## 5. Main review prompt

### Prompt 3: independent review, appendix only

Copy the complete prompt below. It intentionally overrides the original author's edit-and-update instructions for this separate review task.

```text
Conduct an independent technical review of The Book of CalcDb, baseline
Book v1.4, using Claude Fable 5.2.

Your sole final deliverable is one new Markdown review appendix:
A-05-review.v1.4.md

WRITE AUTHORITY

Treat every existing chapter, appendix, extension addendum, planning file,
working record, build file and source input as read-only. Do not edit,
patch, annotate inline, reformat, rename or replace any of them. Do not
update the record or integrate the review into the book. Proposed wording,
pseudocode and small illustrative patches belong inside your review
appendix only, clearly labelled as proposals.

The original gpt6pro-book-prompt.md directs the book's author to revise
chapters and update book-record.md. In this review those clauses are
evaluation criteria and background, not instructions granting write
authority. This review prompt governs your actions and output.

Use a separate writable output location and, if needed, temporary analysis
files outside the source tree. Record source-file hashes before starting
and compare them at the end if the environment permits. Do not claim
integrity verification that you could not perform.

BASELINE, AUTHORITY AND APPROVED CORRECTIONS

Inventory the supplied files against book-manifest.v1.2.json, when present,
and read 00-book-release.md and 00-scope.md. Record a missing manifest
rather than inventing a comparison. Identify the exact v1.2 files (40
book-content Markdown files plus companion guide = 41 Markdown files),
review date, available tools and actual selected model/provider where
exposed. A-03-reconciliation-audit.md is the v1.2 author audit to
challenge. Check its 83 core ACE requirement outcomes plus 6 demarcated
Extension Addendum outcomes (RQ-LARGE-01..06 in A-04-large-file-mode.md),
nine criteria, closure of v1.1's RQ-TYPE-01 (DATETIME2) and ADO-ASYNC
named gaps, preserved RC-01..39, appended RC-40..56, and mechanical counts.
Note that A-04-large-file-mode.md is Book v1.2's Extension Addendum,
distinct from the separately supplied historical v1.0 review input
A-04-review.claude-fable-5.2.v1.0.md; neither is the output filename for
this review.

Read the original assignment, current scope, compatible charter and
integration note, book record, settled v1.1 PRD-01..09 / PRW-01..58 and
v1.2 PRD-v1.2-01..08 / CR-v1.2-01..38 decisions, and supplied evidence
summaries. Report missing inputs. Authority follows later explicit owner
decisions; 00-scope.md states the book's current scope. The assignment
supplies the book's evaluation standard. Compatible charter/integration
material elaborates that scope; cleared reports supply concepts only.
Completion labels and audit records are claims to examine, not independent
proof of design correctness. Do not reopen settled PRD-01..09 or
PRD-v1.2-01..08 decisions.

Apply these settled v1.2 premises:

1. The Book is a language-neutral systems-language specification targeting
   C#/.NET 11 and Rust as peer implementation targets (target-specific
   notes such as Windows oleaut32.dll or NetWasm vs native Rust wasm32
   are clearly labelled). Keep one native file-format description, one
   ISAM, one evaluator and one oracle/harness. The 32 Part I/II chapters
   remain a 100% pure ACE-compatible specification; the opt-in 64 GiB
   .accdb extension lives cleanly in demarcated Extension Addendum
   A-04-large-file-mode.md (RQ-LARGE-01..06, D-LARGE-1..6, R-LARGE-1,
   T-LARGE-01..18, W-13). Do not introduce Jet 3, a server role or a
   private SQL dialect. Preserve all 83 core RQ-* + 6 RQ-LARGE-*
   identities and retired IDs without reuse.

2. Full ACE in-process semantics AND all four cross-process sharing steps
   (W-11/W-12: bidirectional exclusion, reader-only sharing, coherent
   reading beside an ACE writer, and full shared writing via native
   .laccdb/.ldb + Linux F_OFD_SETLK) are in v1.2 core scope, with Step 1/2
   retained as the read-only-directory fallback ladder. Each Workspace or
   Connection is a distinct locker; conflicts follow ACE's page/record
   granularity and configured finite retry-then-error behavior; commit and
   rollback rebuild over the newest base without replaying user effects.

3. Linux x64 and W-L1..W-L6 (encryption, linked tables, complex/calculated/
   history fields, native compact/repair, OLE DB and ODBC) are promoted
   into v1.2 scope (with live odbc32.dll Driver Manager R-ODBC-1 still
   explicitly unexecuted). WASM (wasm32, R-WASM-1) remains an active v1.2
   target realized via NetWasm (C#/.NET) and native wasm32 (Rust), with
   live browser R-WASM-1 explicitly unexecuted. Preserve front-end objects
   without execution. Explicit host UDF callbacks (R-UDF-1) are empirically
   qualified against live Access 16.

4. DAO, ADO, OLE DB and ODBC are permanent peer adapters over shared core
   and metadata services (ADO is not routed through OLE DB C-ABI structs).
   DAO retains workload priority. CalcDb ADO handles ACE database-provider
   strings, connectionless Recordsets/Streams and Provider=MSPersist; other
   and omitted/default database providers receive named, counted
   NotModelled.AdoProvider refusals. DNA Calc supplies external ADODB
   routing.

5. MDB user-level workgroup security (.mdw accounts, groups, ACLs) remains
   excluded (NotModelled.UserLevelSecurity). Unsecured/default-Admin
   blank-password opening, byte preservation, database password encryption
   (RC4 on .mdb, Agile AES-256 on .accdb), and unsecured/default-Admin
   WITH OWNERACCESS OPTION remain supported. T-OBJ-26 and T-SQL-77 remain
   retired.

6. Supported exact Text-key orders include General, General-Legacy,
   General97 and the 15+ empirically derived international collations
   verified against ACE 16 (R-SORT-3), plus ;LANGID=0x9999 and Memo
   255-unit prefix indexing. Other orders remain full-scan readable, with
   named, counted NotModelled.SortOrder refusals for indexed Text seeks
   and key writes. General97 does not admit Jet 3.

7. Sealed ACE 16 / driver / Access 16 / `oleaut32` / ETW evidence comprises 5,706 JSON captures across 214 folders (202 comparable)
   (evidence/) on Windows x64 Office Click-to-Run ACE 16 multi-module
   builds (ACEDAO/ACECORE/ACEES/ACEWSTR 16.0.20527.20196 -> 16.0.20729.20116,
   ACEERR 16.0.20527.20016, ACEINTL 16.0.20326.20022, plus live Access 16
   16.0.20729.20116 for R-UDF-1 and all 12/12 R-LARGE-1 probes). Windows
   managed-client lanes cover .NET Framework 4.8-family and modern .NET
   (.NET 10 LTS / .NET 11) alongside Excel/Access VBA and x64 .xll hosts.

8. CalcVBA and CalcDb share the platform Automation VARIANT and real BSTR
   (24-byte VARIANT on Windows x64; target-ABI 16-byte ILP32 on wasm32).
   On Windows the C#/.NET target uses oleaut32.dll directly, backed off
   Windows by the CalcVBA shared oleaut32-compatible subset brief.
   Transcendentals follow ACE 16 SSE2 bit patterns via MIT AMD win-libm.
   RQ-TYPE-01 (DATETIME2 42-byte stored layout & public semantics) is
   empirically closed in v1.2; verify its consistency across II-02, II-04,
   II-12 and A-03.

9. Synchronous public object calls block with no async runtime required
   (D-CALL-1); explicit ADO adAsyncConnect/adAsyncExecute/adAsyncFetch
   opt-in returns early with State = adStateExecuting (5), fires
   WillExecute synchronously on entry, transitions back to adStateOpen
   (1) upon completion, and supports Connection.Cancel/Command.Cancel
   and external lock-wait polling (asynchronous ExecuteComplete/
   FetchProgress/FetchComplete sink delivery on a message-pumping STA
   remains an open/unobserved edge, qualified.md). Windows activation
   uses dual-pair TypeLibs (CalcDb.Dao.tlb / CalcDb.Adodb.tlb Own
   default + .compat.tlb for SxS/host-intercept/HKCU switcher) and
   Apartment registration (ADO deliberately Apartment vs ACE FTM as an
   owner-approved named difference). No internal latch spans foreign code.

10. Completed writes are verified via calls.structural@2 (four structural
    views) and independent verify-ace opens alongside T-COMPACT-1. After a
    CalcDb crash, ACE-first reopening must find a state no worse than an
    ACE crash at the corresponding point. Process-kill and write/flush
    reconstruction (R-CRASH-1) are executed; hardware power-loss and
    kernel-driver cut qualification remain explicitly unexecuted. D-UNDO-1
    retains its conditional recovery predicate (U-OWNER-RECOVERY); D-UNDO-2
    and R-CRASH-2 remain retired.

11. Evidence honesty is paramount: distinguish Observed & sealed in
    evidence/ (5,706 captures across 214 folders, 202 comparable) from Still unexecuted
    (live browser R-WASM-1, live odbc32.dll Driver Manager R-ODBC-1, and
    hardware power-loss R-CRASH-1 cuts). Challenge any claim that blurs
    sealed observations, implementation realizations and unexecuted
    experiments, or that leaks stale v1.1 "no native experiments run"
    boilerplate.

12. Check Extension Addendum A-04-large-file-mode.md both internally and
    against the core ACE seam pointers: verify the 524,287-page Standard
    ceiling (DAO 3049), 63-byte inline MSysDb.LvProp "CalcDbLargeFile"
    (0xFF), mandatory Page 0 0x80 seal (DAO 3956 plaintext / 3343
    encrypted, 0 bytes modified), exclusive OS file admission
    (FILE_SHARE_NONE / Linux exclusive whole-file gate) for one-time
    LargeCapable -> LargeActive sealing (PRD-v1.2-04), 0xFFFF -> 0x0100
    commit-counter wrap, D-LARGE-5 UsageMap relocation, split-band 64-bit
    .laccdb locks, streaming CompactFile, and 12/12 sealed R-LARGE-1
    provenance.

SOURCE BOUNDARIES

Use the supplied cleared synthesis.md and FrankenSqlite/asupersync reports,
including the nine stage1-part files, as concept input only, never as
requirements or ACE observations. Do not consult the projects' direct
repositories, source, packages, mirrors, documentation or external extracts.
If a cleared input is unavailable, record that gap and its impact instead
of fetching an excluded substitute. Respect Jackcess's Apache 2.0
exact-material provenance/licensing, MIT AMD win-libm provenance, and
mdbtools facts-only permission. A permission is not evidence that a source
was consulted; use A-01's recorded read scope. U, U-V11-PLAN and U-V11-R2
are retired aliases; use the specific source and owner-input IDs recorded
by A-01, including U-PRD-01-09, U-PRW-01-58, U-PRD-V12-01-08 and
L-REVIEW-F52-V10. Do not decompile or disassemble proprietary code.

Use permitted primary sources for new factual verification. Cite exact
URLs and inspected sections. Distinguish documentary facts, sealed native
observations, inference, constructed examples and proposed designs.
Do not invent ACE error numbers, page fields, lock ranges or write rules.
This review does not authorize live database mutation or native crash tests.
Propose experiments rather than claiming to have executed them.

READING AND COVERAGE

Read in manageable passes suited to actual file/context/tool limits.
Do not equate upload, project retrieval, summaries or ID inventories with
a complete reading. Maintain a coverage table in the appendix for every
book file (all 40 book-content files) and supplied governing input:
full/partial/unread, actual extent reviewed, relevant cross-checks and
limitations. For partial reads name headings or ranges. Track external-
source verification separately from reading A-01's ledger entries.

Read all Part I, then clusters of Part II with their relevant sources and
experiment cards: storage/format/index/catalog/ISAM; transactions/locking;
expressions/SQL/object models/interop; platforms/evidence/development.
Cover A-01, A-02, A-03 and Extension Addendum A-04-large-file-mode.md,
then do a cross-book pass against the nine II-16 §32 criteria. Test
whether v1.2's claimed closures of RQ-TYPE-01 (DATETIME2) and ADO-ASYNC,
its pure-ACE vs A-04 separation, its language-neutral framing, and its
evidence-boundary labels hold across every chapter. Do not infer closure
from a feature name, unchanged stable ID or an old PASS label. Adapt the
batch size as needed without losing coverage. Preserve state in this same
appendix. If coverage is incomplete, label the review PARTIAL prominently
and identify the exact next task. Do not issue an unqualified whole-book
verdict from a partial review.

REVIEW OBJECTIVE

Assess whether an implementation team (in either C#/.NET 11 or Rust) can
build and qualify the intended product from this book without
unacknowledged contradictions, missing mechanisms or circular evidence
dependencies. Prioritize material defects over style. Do not redesign the
product around your preferred architecture and do not manufacture a quota
of findings.

Check all nine assignment criteria: scope in both parts; usable standalone
Part I; consistent shared semantics/interfaces; performance rationale;
consequential unknowns covered by experiments; experiment outcomes linked
to design changes; executable work dependencies/acceptance; permitted and
cited sources; remaining issues with concrete next steps.

Trace complete operations across chapters, including:
- A retained DAO Field/BSTR through MoveNext, reentry and Close.
- Structural VARIANT copying, ByRef aliases, parameter capture, reentry
  into later source elements, DATETIME2 42-byte/BSTR projection and
  result publication.
- An indexed update with relocation, long values, usage maps, catalog,
  transaction frames, rollback and every relevant persistence cut.
- Two local lockers committing and rolling back in both orders, preserved
  old pages not yet acquired by a registered reader, and fresh-base
  publication without repeated effects.
- Full .laccdb/.ldb shared admission (and Linux F_OFD_SETLK mirror),
  external ACE mutation, Idle(8) refresh ladder, native shared-writing
  rebase and independent calls.structural@2 / verify-ace comparison.
- UDF demand (Access 16 R-UDF-1 callbacks), IIf short-circuiting, action
  enumeration, predicate-free DELETE FROM T page release, spill/failure
  and exactly which effects are accepted or may be repeated.
- Activation through dual-pair TypeLibs (Own vs Compat, HKCU switcher),
  VBA/.xll/managed/portable callers, ADO adAsync* State/Cancel()/lock-wait
  and final lifetime retirement.
- Browser storage acquisition/spill (NetWasm / native Rust wasm32),
  model versus target-qualified exact prefixes, sticky broker failure with
  or without a delivered event, caller/supervisor ownership and the
  initial EndSession exit.
- Opt-in Large-File Mode (A-04): LargeCapable ACE interop, exclusive OS
  Phase 1 Page 0 0x80 seal transition, D-LARGE-5 UsageMap relocation
  across multi-segment TableDefs, split-band 64-bit .laccdb locks and
  reversible streaming CompactFile back to Standard/LargeCapable.

Check concrete structures and pseudocode: bounds, units, widths, endian
assumptions, page/row/reference identities, arithmetic in byte examples,
allocation, termination, ownership transfer, cleanup, reentrancy, retry
semantics, collision handling, budgets and exact serial/parallel behavior.

For dependencies distinguish start from completion, discovery from CalcDb
comparison, optional from required work, conditional targets from proved
graphs, and accepted early slices from full-scope completion. Acyclicity
alone does not prove a plan executable.

An explicitly labelled unrun experiment (R-WASM-1, R-ODBC-1 Driver
Manager, power-loss R-CRASH-1) is not automatically a design defect.
Assess whether the preferred provisional mechanism, fallback, deciding
experiment and outcome branches give implementation a usable direction.
Conversely, the labels "provisional" and "measure ACE" do not fix an
impossible predicate or an experiment that cannot distinguish the proposed
alternatives.

FINDINGS

Re-read the relevant complete sections and cross-references before
retaining a candidate finding. Remove or reject candidates resolved
elsewhere. Group repeated manifestations of the same underlying problem.

Use stable finding IDs in a distinct v1.2 review namespace; do not reuse
or relabel the historical v1.0 review IDs or A-04's Carbon/Neon review IDs
(C1..C8, H1..H9, N1..N21). Each substantive finding must include:
- Title, severity and confidence, with severity independent of confidence.
- Canonical filename, heading and algorithm/table/figure locator; relevant
  requirement, decision, contract and experiment/work IDs where applicable.
- The precise claim or steps challenged and a short locating excerpt.
- Preconditions and a minimal counterexample, failure trace or clear
  demonstration of the missing required mechanism.
- Expected obligation, evidence class and remaining native uncertainty.
- Consequence, affected chapters and implementation impact.
- The smallest proposed correction, entirely inside this appendix.
- A confirming/discriminating test or experiment and affected dependencies.
- Classification: contradiction/algorithm defect, missing mechanism,
  evidence or experiment gap, unresolved choice, optimization, or editorial
  issue; say whether a user-level scope decision is required.

Use source filenames/headings as primary locators. PDF page numbers may
be secondary locators only for an identified edition. Review rendered
appearance only where you actually inspect PDF pages/images. Mermaid
source inspection is not proof of legible diagrams or correct pagination.

APPENDIX STRUCTURE

1. Review identity, baseline, capabilities and complete/partial status.
2. Concise assessment and summary of material findings.
3. Reading coverage and method; external-source coverage separately.
4. Prioritized findings with the format above.
5. Cross-book consistency, experiment, evidence-boundary and dependency
   assessment (including pure-ACE vs A-04 separation).
6. Figure/rendering observations, limited to inspected material.
7. Prioritized proposed follow-up and any remaining user decisions.
8. Limitations, unread inputs and unexecuted validation.
9. Final source-integrity check and list of created/modified files.

Use the length required for a useful review, with no page target. Finish
by naming the appendix, summarizing the highest-consequence findings and
coverage limits, and stating whether original hashes were verified
unchanged. Do not apply recommendations to the book.
```

### Prompt 4: continue the same review

```text
Continue the independent v1.4 review from the coverage table and open
cross-references in A-05-review.v1.4.md. Preserve the
baseline, approved corrections, source restrictions and appendix-only
write rule. Read the next unreviewed material in full, update this same
appendix, and continue the cross-book checks. Do not restart, create
competing final reviews, edit canonical files or claim coverage of unseen
material. Retain the PARTIAL label until actual coverage supports removing
it.
```

### Prompt 5: challenge the findings before final delivery

```text
Perform the final challenge pass on A-05-review.v1.4.md.
Re-read the complete source context behind every retained major or
critical finding. Look for false positives caused by ignored corrections,
provisional status, experiment conditions, cross-chapter resolutions or the
distinction between sealed evidence and still-unexecuted experiments.
Reconcile duplicates, check cited primary sources where accessible and
state remaining coverage limits. Verify original hashes where possible.
Make changes only to the review appendix, then deliver it with a concise
account of substantive findings, unread material and the source-integrity
check.
```

## 6. What a useful review should establish

The strongest review supplies concrete counterexamples, names the exact mechanism or requirement at issue, and proposes the smallest useful correction or deciding experiment. It should leave adequate existing decisions intact. Where v1.4 cites sealed ACE 16 / driver / Access 16 captures (`5,706` records across `214` folders, `202` comparable), the reviewer should verify that promoted mechanisms are consistent across Parts I/II, `A-02`, `A-03` and `A-04-large-file-mode.md`; where experiments remain unexecuted (`R-WASM-1`, hardware power-loss `R-CRASH-1`, multi-machine SMB `WRITE-NET`), the reviewer should test whether the specified probes actually settle the remaining choices.

A final appendix should state both manuscript coverage and external-source verification coverage. Reading every source-ledger row is not the same as checking every referenced document. Likewise, a PDF successfully opening is not evidence that its tables, diagrams and navigation are correct.

This guide specifies rendering and a new independent v1.2 review; it does not claim that either task has been executed. The separately supplied `A-04-review.claude-fable-5.2.v1.0.md` remains a historical external v1.0 review input (distinct from Book v1.2's Extension Addendum `A-04-large-file-mode.md`). Record actual build, inspection and review results in their own deliverables.

## Primary documentation

The Pandoc file-scope, Mermaid CLI output/transformation, longtable and Claude Code model-selection documentation below was checked on 16 November 2026 for the stated build and selection behavior. The other Claude pages are operational references to check when the review is run. This guide makes no fixed upload, context or PDF-page-limit claim; product availability and limits are recorded for the actual review environment.

1. [Pandoc User's Guide: PDF creation and file scope](https://pandoc.org/MANUAL.html#option--file-scope).
2. [Mermaid CLI: output and Markdown transformation](https://github.com/mermaid-js/mermaid-cli/blob/master/README.md).
3. [CTAN: longtable](https://ctan.org/pkg/longtable).
4. [Anthropic: Claude Fable 5.2](https://www.anthropic.com/claude/fable).
5. [Claude Code: model configuration and checking the current model](https://code.claude.com/docs/en/model-config).
6. [Claude Help: uploading files and PDF processing](https://support.claude.com/en/articles/8241126-upload-files-to-claude).
7. [Claude Help: projects and retrieval](https://support.claude.com/en/articles/9517075-what-are-projects).
8. [Claude Platform: context windows](https://platform.claude.com/docs/en/build-with-claude/context-windows).
9. [Claude Platform: PDF support](https://platform.claude.com/docs/en/build-with-claude/pdf-support).
