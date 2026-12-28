# I-02. Values, strings and ownership

Book **v1.2.1** · 2026-12-28 · [Release record](00-book-release.md).

**Requirement trace:** Primary: RQ-VAL-01, RQ-VAL-03, RQ-TYPE-01. Shared obligations: RQ-SEM-01, RQ-COM-01, RQ-LATE-03, RQ-FMT-03, RQ-VAL-02, RQ-CONC-01, RQ-PORT-03, RQ-PERF-01, RQ-PERF-02. Full requirement text and Part II ownership are in I-16.

## Semantic values and physical encodings

**D-VALUE-1 — Decided.** The shared semantic value is the platform's real Automation `VARIANT`, with real BSTRs and the shared CalcVBA conversion/function substrate. On Windows x64 that `VARIANT` is **24 bytes**; on `wasm32` ILP32 (`Wasm32Ilp32`) it uses the target's **16-byte** ABI layout. CalcVBA and CalcDb share the exact platform layout and allocator contract across both **C#/.NET 11** and **Rust** peer implementations. On Windows, the C#/.NET target uses `oleaut32.dll` directly through one declarations boundary for Automation values and conversions, backed off Windows by the CalcVBA shared `oleaut32`-compatible subset brief (`oleaut32-usage.md`, `calcvba-oleaut32-brief.md`), with ACE's own typing, promotion, error mapping and context rules above it. Bit-exact SSE2 transcendentals (`Sin`, `Cos`, `Tan`, `Atn`, `Exp`, `Log`) follow captured ACE 16 bit patterns via MIT-licensed `AMD win-libm` (`6121d02a`, shared with CalcVBA, `r-q84`/`r-q85`).[^values]

This section satisfies **RQ-VAL-01** and **RQ-TYPE-01** through **K-VALUE**. A dependency cycle requires a shared-foundation correction, not duplicated CalcDb coercions.

A physical field view is an encoding reference, not another semantic value system. Its descriptor retains native type, width, precision/scale, flags and collation. Decode into shared values only when an operation needs them. Keep Null, Empty, zero-length text, missing arguments and error values distinct; a row's representation of a database Null does not authorize all those states on disk.

| Native content | Required representation rule |
| --- | --- |
| Yes/No, Byte, Integer, Long and Large Number | Decode native storage according to the field descriptor, then construct the appropriate shared value; no memcpy into a VARIANT. |
| Single, Double, Date, Currency, Decimal | Preserve original storage and exact supported precision; invoke the shared conversion rules only at the requested semantic boundary. |
| Text, Memo, Hyperlink and textual properties | Preserve arbitrary UTF-16 code units, original encoded bytes when untouched, and distinctions between Null and empty text. |
| Binary, OLE, GUID and AutoNumber metadata | Retain native bytes and type/identity semantics; a display string or integer is not their complete representation. |
| Extended date/time (`DATETIME2`) | Empirically closed (`RQ-TYPE-01`, `r-q-fmt-sort/dt2-ticks-accdb`, `r-q49-dt2-draftprops`, `r-q104`, `r-q108`): 42-byte stored ASCII layout (`15` day digits + `:` + `12` whole seconds + `7` fractional digits + `:7` + `5` NULs on Table-type DAO writes; `19`-day-digit `%019:%019:7\0` on SQL `INSERT` literals; scale-0 `%019:%019:0\0` on SQL `UPDATE` and table-opened Dynaset `Edit`), half-up 8th-digit rounding, US-formatted `VT_BSTR` `"MM/DD/YYYY HH:MM:SS.fffffff"` DAO projection (`Field.Type = 26`, `Size = 42`, accepting ISO strings `'YYYY-MM-DD ...'`, `#date#`, `VT_DATE`, and `Null`), `CStr` refusal `0x800A0BFF`, and year `0` / `10000` refusals (`0x80020009` DAO put, `3464` SQL literal). |
| Complex fields (`W-L3`) | Promoted into v1.2 scope: preserve descriptors, raw payloads and child-storage ownership alongside native MVF, Attachment, Calculated and `AppendOnly` history adapters. |

`RQ-TYPE-01` (`DATETIME2`) is empirically closed in v1.2 against sealed ACE 16 captures (`evidence/r-q-fmt-sort/dt2-ticks-accdb`, `r-q49-dt2-draftprops`, `r-q104`, `r-q108`); CalcDb preserves the full 42-byte native temporal representation and never silently narrows it to `Date`. Unknown representations remain preserved, and unsupported operations remain visible failures.

## Four string lifetimes

**D-STRING-1 — Observed / Decided.** Retain encoded row bytes under a page pin, decode fields lazily, and create an owned BSTR when the public contract requires it. Direct final-BSTR construction for single reads and bounded scratch for demonstrated reuse are verified by `R-STRING-1`. Do not convert rows wholesale to UTF-8 or normalize their text. The storage codec handles compressed-Unicode representations; the semantic layer consumes the resulting UTF-16. This implements **RQ-VAL-03**, **K-STRING** and the borrowed-view part of **K-PAGE**.[^physical]

**Figure F-03 — string ownership and lifetime mapping.** The table identifies where a borrow becomes an owned public value.

| Representation | Owner and lifetime | Allocation/copy rule |
| --- | --- | --- |
| Encoded field slice | Cursor's pinned page version and row generation | Borrow after bounds checks; no field allocation. |
| Decoded UTF-16 view | Cursor or operator scratch, with explicit generation | Reuse capacity; invalidate before overwrite or movement. |
| Native index-key bytes | Key buffer or pinned decoded index page | Independent of a BSTR; preserve native key encoding. |
| Public BSTR/SAFEARRAY/VARIANT | Caller or callee as specified by the COM contract | Allocate/copy/transfer through the matching Automation service; release through the same service. |

On Windows the BSTR allocator is OLE Automation (`oleaut32.dll`); elsewhere it uses the CalcVBA shared `oleaut32`-compatible subset (covered in the interim on Linux/`wasm32` by marked stand-ins verified byte-for-byte against Windows `oleaut32.dll`). Native text decoding/construction uses explicit lengths, preserving embedded U+0000 rather than scanning for a terminator. General inbound BSTR capture/copy additionally preserves exact byte length, including odd-length binary payloads; II-02 separates that ABI obligation from text coercion. Public strings never alias page frames or reusable decode scratch. Copies of owned Automation values follow their proper deep-copy/reference rules; an object-valued result has the required COM reference. An incoming by-reference value is used only within its documented lifetime. Its pointer must not become retained cursor or plan storage, and an operation's required by-reference writeback must not be replaced by an unrelated value copy.[^values][^automation]

Each cursor carries a row-generation stamp, field offsets and a compact validity bitmap for decoded fields, with checked growth when a schema exceeds inline capacity. Repeated `Fields("x")` lookup may cache the resolved ordinal against the collection/schema generation and applicable comparison context. The cache memoizes ACE's resolution behavior, including ambiguity or duplicate-name behavior selected by R-DAO-1/DAO-COLL; a strict host-language dictionary must not redefine it.

## Allocation and boundary costs

**Figure F-02 — one DAO field call from VBA to native storage.** This is the proposed ownership path, not an observed ACE trace. A pin retains bytes; an internal latch protects a short state transition; neither authorizes a foreign writer or extends a public value's borrow.

```mermaid
sequenceDiagram
    participant V as VBA caller
    participant D as COM and DAO
    participant C as ISAM cursor
    participant P as Pager
    participant F as Format and page
    V->>D: Field.Value through COM delivery
    D->>C: Resolve field and public read source
    alt Edit buffer supplies the field
        C->>C: Read retained accepted cell or original span
    else Navigation row supplies the field
        C->>P: Acquire stable version pin
        P->>F: Validate page and record bounds
        F-->>C: Borrow encoded field under pin
    end
    C->>C: Materialize selected value or unset state
    C-->>D: Owned real VARIANT and BSTR
    C->>C: Settle temporary owners and pins
    Note over D,C: No VBA or external release under internal latches
    D-->>V: Transfer owned result
```

An edit-field getter selects the accepted cell, retained original or native unset state before considering navigation storage; it does not rerun a default. II-01 §5 and II-07 §13 give this branch. The public result survives cursor movement and Close. A callback, when an operation requires one, receives stable values after internal latches are released; reentry is followed by generation validation. The figure omits query planning because an ordinary DAO field read reaches the shared cursor directly. **K-COM**, **K-THREAD** and **K-CURSOR** supply the corresponding boundary and continuation rules; II-02 gives the construction algorithms.

For a resident scalar field, the design target after cursor initialization is a checked offset load and construction of a scalar shared value, without heap allocation or an atomic reference-count operation for the field. This is a path hypothesis to measure, not a benchmark claim. `Fields("x").Value` also incurs the object's actual name lookup and COM calls; early-bound and dispatch paths are measured separately, with their observed crossing counts.

For a text value needed once as a BSTR, prefer sizing and decoding directly into the final owned result. Where the same value feeds comparisons, predicates or repeated reads, cursor-local UTF-16 scratch may avoid repeated decoding at the cost of retained capacity and a later BSTR copy. R-STRING-1 compares those paths using short, long, mixed-compression and repeatedly accessed values, recording allocations, decoded units, copied bytes and pinned working set. Choose the cheaper path for the priority DAO loop without changing ownership or returned values; SQL may retain its own bounded batch scratch.

Under **K-ADMISSION**, reserve the output budget before allocating a large value. Charge an allocation once to its owner and separately account for page bytes retained by borrowed slices. A Memo can be consumed in bounded chunks by an interface permitting streaming; a property requiring one BSTR still requires a complete owned result. Never pretend a streaming internal reader removes that obligation.[^memory]

Register preparation and cleanup ownership before any potentially reentrant retention or copy. II-02's `CaptureValueStructural` has three branches. A copy that calls no foreign code is stable on the calling thread under the normal valid-argument contract. A single object uses one AddRef. An array or record copy that calls foreign code proceeds element by element with protected backing and checks after each call, or receives an explicit unsupported disposition; an in-scope unsupported form remains a coverage gap. An array lock preserves storage, not an immutable snapshot of its elements. Legal ByRef arguments retain their referent lifetime, alias groups and actual writeback rules.

Release internal latches before invoking the supplied provider reference. COM determines where the provider runs; CalcDb adds no CalcVBA-specific thread policy (PRD-02; scope §S4). After foreign preparation, invocation or cleanup, validate the enclosing continuation before publishing or using the result. Retain each accepted value and effect without recapturing or retrying it; a valid copied value can outlive an invalidated cursor operation. R-STRING-1, R-EXPR-1 and R-DAO-1 test values, ownership, error behavior and allocation traces; ABI tests cover `.NET Framework 4.8`-family, modern `.NET` (`.NET 10 LTS` / `.NET 11`) and the portable stand-in. Passing a scalar round trip alone does not establish BSTR, Decimal, SAFEARRAY or object lifetime correctness.

## Experiment summary

The full card is in [Appendix A-02](A-02-experiments.md); I-15 defines evidence discipline. By v1.2, Windows x64 ACE 16 value, BSTR, `DATETIME2`, and transcendental captures (`5,438` records across `186` folders in `evidence/`, including `R-STRING-1`, `r-q-fmt-sort/dt2-ticks-accdb`, `r-q49-dt2-draftprops`, `r-q84`/`r-q85`, `r-q104`, `r-q108`) are sealed alongside byte-for-byte `oleaut32.dll` stand-in verification; live browser `R-WASM-1` (`Wasm32Ilp32` 16-byte `VARIANT`) remains unexecuted.

### R-STRING-1 — DAO value materialization, reuse and ownership

Use direct owned BSTR construction for single field reads and bounded scratch where measured reuse pays, validated on ACE 16 captures without changing values, errors or lifetime behavior. The full fixture, sealed captures and outcome branches are in **A-02, R-STRING-1**.

[^values]: [B-SCOPE-12] [Scope and context](00-scope.md), §S3, and [U-PRW-01-58] `work.md`, PRW-43, state the shared platform VARIANT/BSTR contract. `docs/work/oleaut32-usage.md` and `docs/work/calcvba-oleaut32-brief.md` specify the Windows `oleaut32.dll` / off-Windows shared-subset boundary; `docs/work/licence-ledger.md` records MIT-licensed `AMD win-libm` (`6121d02a`) provenance. [U-PRD-01-09] `decisions.md`, PRD-02, governs COM threading. Microsoft [VARIANT structure](https://learn.microsoft.com/en-us/windows/win32/api/oaidl/ns-oaidl-variant), S-MS-VARIANT, and [x64 ABI conventions](https://learn.microsoft.com/en-us/cpp/build/x64-software-conventions?view=msvc-170), S-MS-X64ABI, accessed 2026-11-13, support the Windows x64 layout derivation in II-02, now verified against Windows `oleaut32.dll`.
[^automation]: Microsoft [BSTR](https://learn.microsoft.com/en-us/previous-versions/windows/desktop/automat/bstr), S-MS-BSTR; [SysAllocStringByteLen](https://learn.microsoft.com/en-us/windows/win32/api/oleauto/nf-oleauto-sysallocstringbytelen), S-MS-SYSALLOCSTRINGBYTELEN; [SysStringByteLen](https://learn.microsoft.com/en-us/windows/win32/api/oleauto/nf-oleauto-sysstringbytelen), S-MS-SYSSTRINGBYTELEN; [VariantCopy](https://learn.microsoft.com/en-us/windows/win32/api/oleauto/nf-oleauto-variantcopy), S-MS-VARIANTCOPY; [VariantCopyInd](https://learn.microsoft.com/en-us/windows/win32/api/oleauto/nf-oleauto-variantcopyind), S-MS-VARIANTCOPYIND; [VariantClear](https://learn.microsoft.com/en-us/windows/win32/api/oleauto/nf-oleauto-variantclear), S-MS-VARIANTCLEAR. Documentary ownership contracts, accessed 2026-11-13; exact-material reuse status is recorded in A-01, with no code adopted.
[^physical]: [S-JACK-COL] Jackcess, [ColumnImpl.java](https://github.com/jahlborn/jackcess/blob/be0a2139b087a227d14cafd4ea231306a5a3a862/src/main/java/com/healthmarketscience/jackcess/impl/ColumnImpl.java), immutable commit `be0a2139b087a227d14cafd4ea231306a5a3a862`; selected Boolean and text codec passages. A-01 records the pinned identity and inspected extent, separately from the earlier live-page reading. Reference facts, not target-ACE observations or adopted Java coercions. See I-04 for the bounded decoder.
[^memory]: Supplied `asupersync-report.stage1-part2.md` §2 and `asupersync-report.stage1-part4.md` §§4–5; `frankensqlite-report.stage1-part2.md` §§4–7. Reviewed concept input for admission, scratch reuse and ownership costs, not requirements or measured CalcDb performance.
