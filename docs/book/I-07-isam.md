# I-07. ISAM, cursors and constraints

Book **v1.2.1** · 2026-12-28 · [Release record](00-book-release.md).

**Requirement trace:** Primary RQ-DAO-02 and RQ-ISAM-01. Shared obligations: RQ-PROD-02, RQ-SQL-04, RQ-SQL-05, RQ-DAO-01, RQ-DAO-03, RQ-ADO-01, RQ-LATE-02, RQ-LATE-03, RQ-ORACLE-02, RQ-FMT-03, RQ-VAL-03, RQ-CONC-01, RQ-CALL-01, RQ-CALL-03, RQ-CALL-04, RQ-PERF-01 and RQ-PERF-02. Full scope text is in I-16; II-07 supplies the native byte witnesses and algorithms.

## One mechanism with explicit cursor policies

**D-CURSOR-1 — Observed / Decided.** The shared navigation/mutation mechanism is qualified against sealed ACE 16 captures (`evidence/`, `R-CURSOR-1`, `R-DAO-1`). Under K-CURSOR, each cursor owns its position, observation counters, selected access path, pins/scratch, optional edit and LastModified history. A family can share result backing and eligible bookmark identity without sharing current position. DAO, SQL and ADO consume the same physical operations with their own surface policies.

| Policy | Qualified mechanism | Key empirical rule (`R-CURSOR-1`) |
| --- | --- | --- |
| Table | Direct owned-map/root scan or selected native index; rebind by logical root after physical movement. | `CUR-POS/ID/SEEK` confirms order, full-entry continuation and `Seek` bounds/long-key rules. |
| Dynaset | Incrementally retained result occurrences from an opening membership view (500-row prefetch frontier), with separately refreshable source values; PK order for unordered single-table queries. | `CUR-POP` confirms incremental keyset population, `AddNew` full population, and `r-q105` cursor-order parity. |
| Snapshot | Plain-table `dbOpenSnapshot` populates incrementally against the published state, fixing each whole row when first populated (at open, chunk advance, `Find` or jump) via version retention or result-store copy; ordered `SELECT ... ORDER BY` snapshots populate completely at open. | `CUR-POP` (`c1/pop-visibility-snapshot`, `r-q12-snapshot-fix`): populated rows keep population-time values (even if deleted later), while unpopulated rows reflect later commits. |
| Forward-only | Forward producer with current values and bounded lookahead, without a backward identity directory; physical storage order where unordered. | `CUR-POS/POP` confirms restricted forward transitions and `-1` `RecordCount` at EOF (`r-q109`). |
| Dynamic/provider | Explicit capability dispatch; provider mechanics where the native context supports them. | `R-DAO-1`/`R-LINK-1` confirms acceptance/error; no silent conversion to a local dynaset. |

Omitted OpenRecordset arguments use the evidenced source/type defaults. Explicit types, read-only/append-only flags and conflicting options retain their native result/error behavior. Updateability is derived separately from type. The full member inventory includes contexts in which a member is rejected or ignored; it is not reduced to four successful open modes.[^types]

Position validity, DeletedCurrent, BOF/EOF, NoMatch, population and EditMode are independent. An unsuccessful `Find`/`Seek` sets `NoMatch=True` and preserves the current position, while any later `Move*` clears `NoMatch` on the reference ACE 16 build (contradicting Microsoft's `NoMatch` documentation; native ACE observation governs under `R-CURSOR-1/CUR-POS`: `c1/pos-find`, `c1b/find-duplicates-sequence`, `c1b/find-empty-and-ends`). RecordCount can describe partial population or a stale post-rollback observation; a property getter must not complete the query to manufacture an exact cardinality. AbsolutePosition and PercentPosition follow the policies qualified by `R-CURSOR-1/CUR-POS` and `CUR-POP` rather than a universal ordinal formula.[^state]

**Figure F-09 — independent position and edit state.** This cursor state model separates position validity, `NoMatch`, edit buffer state, population, open-resource lifetime and shared bookmark-family incarnation under `R-CURSOR-1`/`R-TXN-1`.

```mermaid
stateDiagram-v2
    direction TB
    state "Open cursor mechanism" as Open {
        state "Position" as Position {
            state "No current row" as NoCurrent
            state "Current row token" as Current
            NoCurrent --> Current: successful positioning
            Current --> NoCurrent: policy invalidates position
            Current --> Current: next valid position
        }
        --
        state "Editing" as Editing {
            state "No edit buffer" as Idle
            state "Private edit buffer" as Buffered
            state "Prepared mutation" as Prepared
            Idle --> Buffered: accepted Edit or AddNew
            Buffered --> Prepared: Update preparation
            Prepared --> Idle: successful publication
            Prepared --> Buffered: failure policy retains edit
            Prepared --> Idle: failure policy ends edit
            Buffered --> Idle: accepted CancelUpdate
        }
    }
```

The failure edges select the captured operation/phase outcome. Releasing a pin does not decide whether an edit survives; ordinary movement's abandonment rule does not establish every failed movement's behavior. GetRows uses one retained occurrence binding for all fields of each returned row, then advances through the same navigation primitive. Its documented deleted-row short return leaves that row current; other failures retain their own disposition. Large `GetRows` requests succeed across large blocks (`65,536` rows per batch and beyond), while extreme counts crossing the native VARIANT allocation ceiling (`cols * NumRows * 24 > 2^32 - 1`, including `int.MaxValue`) fail immediately with DAO `3035` (`"System resource exceeded."`) before empty-recordset `3021` checks, leaving position unchanged (`r-q32-dao-select-lv`, `r-q105`).[^getrows]

## Physical identity, search and retained results

A native row token contains file/table/root incarnation and the logical root locator. Its final body can be on another page; the token does not become the body address after growth. Enumerate the ordinary owned-page map, then root slots; the available-space map is not a row directory. After loading each page, return to the slot-exhaustion test so a zero-slot page is skipped in either direction, with page work still charged. R-CURSOR-1/CUR-EMPTY-PAGES checks empty, suppressed-only and live-page sequences. Suppress deleted roots and independently encountered overflow bodies, while following a live root through its body under one coherent view. Keep field binding lazy and retain the root identity for index mutation. An old three-byte ordinary root remains readable. Its growing update uses II-04's same-page expansion before installing a four-byte overflow stub; R-FMT-2/FMT-SHORTROOT decides the native packing and failure rule without guessing a replacement root identity. An old snapshot consults its retained identity/view, not only the current slot registry. Local generations do not establish external-ACE freshness. For opt-in 64 GiB Large-File Mode beyond ACE's `524,287`-page ceiling, multi-segment usage-map cursor relocation, transactional `PrivateOverlay` locator resolution and checked 64-bit keyset bookmarks are specified separately in Extension Addendum [A-04](A-04-large-file-mode.md).

An indexed position owns its full native entry, including the row-root locator. Restoring a particular duplicate seeks that entry, not the first equal user key. After deletion, the old entry may remain an ordering boundary even though its row is unavailable. A reseek already returns a candidate; a second increment would skip it. Own-key changes, splits, relocation and EOF insertion visibility select distinct refresh transitions.

The native Text-key inventory covers General, General–Legacy, applicable General97 and the empirically verified international collations plus Memo 255-unit prefix indexing within admitted Jet4/ACE files (II-05, `D-SORT-1`). An unmodelled Text sort order leaves ordinary reading and full table scans available but returns the named, counted `NotModelled.SortOrder` for indexed Text Seek or key writes (`TextSeek`/`TextKeyWrite` detail). Check that capability before selecting a native index path; a tree's existence does not supply its encoder. II-05 and R-SORT-3 own the table identity and derivation.

Seek binds typed arguments and the complete actual index descriptor, then lowers comparisons qualified by R-CURSOR-1/CUR-SEEK and R-SORT-3/SORT-CHECK to inclusive/exclusive bounds and any required residual search. For SQL cursor/query opening, `O(log N + K)` `CompositeIndexSeek` pushdown descends multi-column indexes directly while preserving observed ACE cursor row order (Dynaset PK order versus Snapshot/ForwardOnly storage order; `r-q105`). Omitted trailing arguments are Null-default inputs (or prefix bounds where qualified by `CUR-SEEK`); long Text keys past 510 bytes use the stored long-key finish rule directly (`r-cursor-1-seek-keys`, `r-sort-3*`). Duplicate choice and long-key collisions remain separate from physical tie order.[^seek]

Find evaluates in result occurrence order through the shared expression service. An index can accelerate it only while preserving membership, selected first/last match, comparisons and effects/errors. Repeated criteria and field names cache against descriptor/context generations. Filter and Sort configure a subsequently created Recordset; a child has its own cursor/family and retains the parent's admitted provenance/backing through an explicit creation recipe, without accidental query or callback replay.[^derived]

Scrollable results retain occurrence identities, source lineage and an ordinal directory, spilling within an owned budget. Snapshots charge retained page/LV versions or actual stored values. Memory pressure cannot force early expression evaluation just to release old pages. The priority resident MoveNext/scalar-read path reuses its cursor, page image and scratch without a per-row dictionary.

## Bookmarks, clones and query provenance

Public bookmarks own their actual Automation value and validate family/incarnation before resolving a row or result occurrence. Capture native VARIANT type, array bounds or BSTR length; do not reuse the four-byte disk locator as a guessed public format. Documentation permits clone interchange but distinguishes independent recordsets and contains Byte-array/String wording differences.[^bookmark]

Copied Byte arrays or BSTRs do not notify the engine when copied or destroyed. Issued-ticket mappings and stale-identity evidence therefore belong to the live family until invalidation/expiry selected by R-CURSOR-1/CUR-ID and CUR-LIFE, with budgeted storage; they cannot be reclaimed by presumed public-copy reference counts. Client bytes do not keep a closed database alive. Clone owns position/edit/history, sharing only eligible backing. Requery provisionally gives its caller a new incarnation while clones retain old backing; CUR-LIFE selects any different native sharing rule. LastModified carries its owner and successful-operation receipt, never silently retargeting a new family. Close/Requery reach Workspace policy, including the documented pending-transaction clone-close rollback effect.[^clone]

A query occurrence stores its base row tokens separately from projected values. Multiple join occurrences can reference one parent; multiple aliases can reference one physical field; an outer-join absent side is not a new all-Null row. The binder supplies per-field origins and edit/add/delete target maps. Recordset.Updatable can be true while some Fields.DataUpdatable values are false. Consistent/inconsistent options select an evidenced route, not a bypass of declared integrity. In the unsecured/default-Admin scope, capture the actual per-field capability and access refusal. A required denying workgroup-permission check produces counted `NotModelled.UserLevelSecurity`; it does not introduce account/group enforcement. Admitted writes preserve access-control bytes.[^scope-boundary] DISTINCTROW retains the required source-row distinction; projected-value deduplication alone cannot implement it.[^updatable]

## Editing, generation and one constraint service

Edit captures original identity/comparison evidence and a private buffer. AddNew records Unset separately from explicit Null, initializes admitted defaults/generated values at the phase selected by R-CURSOR-1/CUR-EDIT and R-EXPR-1/EXPR-STAGE and retains the previous position. Unchanged large fields remain retained native references until copying is required. Assignment converts into owned temporary storage, performs assignment-phase checks and installs only the accepted value. Track assigned columns separately from semantic changes. CancelUpdate resolves the pending edit; it is not implemented by calling Workspace.Rollback.[^edit]

Generated values have per-attempt tickets containing the accepted scalar and reservation disposition. Physical reprepare reuses tickets and completed effects. CancelUpdate, failed validation, rollback and reopen select native counter/gap behavior; no MAX(id)+1 allocator or automatic regeneration is allowed. Calculated-field support (`W-L3`, promoted into v1.2 scope) occupies a descriptor/dependency slot without becoming a prerequisite for unrelated ordinary edits; preserve unaffected wrappers/results and expose any affected unsupported work.

Workspace and Connection identities supply distinct local lockers. Native page/record conflict claims and bounded retries belong to the common lock service. Physical preparation may resume on a newer committed base, but reuses accepted values and effects. Two accepted edits to distinct records on one page must preserve both records when record-level locking admits them; page-level locking may instead produce the captured conflict. Rollback removes only the resolving locker’s work. R-TXN-1/TXN-LOCAL decides these cases without an initial single-writer restriction.

The shared service owns Required/AllowZeroLength, defaults, field/table validation, unique indexes, relationships and cascades. ValidateOnSet provisionally chooses immediate versus deferred field checks; paired failures select exact precedence, Null acceptance and error phase. Validation is not WHERE predicate acceptance. Bind expression contexts separately and admit functions by those contexts; a default cannot use an otherwise forbidden UDF merely because SQL can call it.

Pessimistic policy acquires edit ownership early; optimistic policy compares originals at the Update point selected by R-CURSOR-1/CUR-EDIT and R-TXN-1/TXN-LOCAL. Prefer whole-row logical evidence provisionally, excluding another row's change on the same page. Page-generation change triggers revalidation, not an automatic conflict verdict. A failed conflict and an explicit second Update have their own continuation; the engine never silently forces overwrite or repeats semantic effects after uncertain persistence.[^edit]

Prepare accepted row/LV changes, distinct physical-tree deltas, maps/counters and relationship work as one native operation or the evidenced sequence of publication units. Cascades retain child identities before moving their lookup keys and process a scheduled logical overlay. Immediate uniqueness remains immediate unless native evidence says otherwise. Repeated paths compose row changes while retaining logical obligations; prefer an identical-image fixed point for idempotent cycles and the failure selected by R-SQL-2’s cascade/failure cases and R-TXN-1/TXN-STMT for conflicting/changing cycles. Ordered spill bounds the work without inventing a public depth limit. DAO edits and actions share this service; action candidate stabilization is permitted only at its evidenced selection/evaluation boundary. The service returns an owned mutation outcome. II-11's action policy can settle a native-classified failure as `SkipCandidate` and continue, retaining the generated/effect receipts and publishing no error for that skipped failure. A direct DAO Update keeps its separately captured edit/error continuation; it does not inherit the action's skip policy.

Delete retains its captured deleted-current continuation rather than automatically moving. The current method reference conflicts with detailed DAO deletion guidance; reproduce the supported target operation and errors. Physical retirement respects root/body/LV ownership and retained views. Transaction/persistent failure scope and ACE-first crash parity remain I-08's rules.[^delete]

## Costs, dependencies and deciding evidence

Count scalar/name/COM crossings, conversions, BSTR/SAFEARRAY allocation, decoded/copied bytes, row/LV/index/map reads, reseeks, identity/spool/history retention, constraint probes and generated tickets without surviving rows. A one-byte assignment can still copy a page image and move an index entry. Logical index aliases share physical work; unchanged keys can avoid deltas only where native count/constraint policy permits. Public ODBC CacheSize/CacheStart/FillCache are provider features, not controls for the native page cache.

W-04 implements table/index reads and identity/state; W-05 adds edits, defaults/validation, generated values and constraints/cascades using native-created fixtures. Query producers/provenance and actions extend those mechanisms under W-06/07. W-08/09 attach permanent peer DAO/ADO adapters as available; ADO has no full-DAO prerequisite. Completed native writes are verified through `T-COMPACT-1` and `calls.structural@2`'s four-view structural checks plus `verify-ace`; interrupted images go through the same ACE/Access/Compact & Repair branches as reconstructed ACE states (process-kill `R-CRASH-1` is executed; hardware power-loss cuts remain open under PRD-07).

**R-CURSOR-1 (L) — Observed & sealed (`evidence/`).** Sealed ACE 16 captures (`5,438` records across `186` folders, including `c1/*`, `c1b/*`, `r-q12-snapshot-fix`, `r-q32-dao-select-lv`, `r-q53`, `r-q54`, `r-q105`, `r-q109`) establish `CUR-POS/POP/ID/SEEK/EDIT/PROV/BULK/LIFE` transitions; branch-specific key, expression, write, transaction and provider dependencies are in [A-02](A-02-experiments.md#r-cursor-1--identity-population-and-cursor-transitions).

**R-SQL-2/R-TXN-1 — Observed & sealed (`evidence/`).** Captured ACE 16 runs settle action/cascade scheduling, generated-value disposition, conflict continuations and rollback/partial-progress scope. Their full cards remain in A-02; source material and exact-use classification remain in A-01.

[^types]: [S-MS-RST, S-MS-DAO-RST-TYPES, S-MS-DAO-OPEN-RST] Microsoft Recordset/RecordsetTypeEnum/Database.OpenRecordset references; II-07 cites exact URLs and contexts. Documentary contracts, not an ACE execution result.
[^state]: [S-MS-NOMATCH, S-MS-COUNT, S-MS-DAO-BOF, S-MS-DAO-ABS-POS, S-MS-DAO-PCT-POS] Microsoft cursor state/position references, additionally inspected 2026-11-13; method conflicts retained in CUR-POS/POP.
[^getrows]: [S-MS-DAO-GETROWS] Microsoft, [Recordset.GetRows](https://learn.microsoft.com/en-us/office/client-developer/access/desktop-database-reference/recordset-getrows-method-dao), remarks inspected 2026-11-13.
[^seek]: [S-MS-DAO-SEEK, S-MS-DAO-SEEK-GUIDE] Microsoft Seek reference and table-search tutorial; direction/omission disagreement remains a native probe.
[^derived]: [S-MS-DAO-FILTER, S-MS-DAO-SORT, S-MS-DAO-DERIVED-OPEN] Microsoft Filter/Sort/Recordset.OpenRecordset references, inspected 2026-11-13; signatures also follow the actual interface manifest.
[^bookmark]: [S-MS-BOOKMARK, S-MS-MARK] Microsoft Bookmark reference and Mark a position guidance; actual typed return remains CUR-ID.
[^clone]: [S-MS-CLONE, S-MS-REQUERY, S-MS-LASTMODIFIED] Microsoft Clone/Requery/LastModified references; public lifetime and Workspace effects need context-specific capture.
[^updatable]: [S-MS-DAO-UPDATABLE, S-MS-FIELD-DATAUPDATABLE, S-MS-PREDICATES, S-MS-DAO-INCONSISTENT] Microsoft field/recordset updateability, SQL predicates and inconsistent dynaset guidance, inspected 2026-11-13.
[^edit]: [S-MS-EDIT, S-MS-ADD, S-MS-UPDATE, S-MS-CANCELUPDATE, S-MS-VALIDATEONSET] Microsoft edit-buffer, conflict and validation references; contradictory/general wording is not promoted into a native observation.
[^delete]: [S-MS-DELETE, S-MS-DELETE-GUIDE] Microsoft Delete reference versus detailed DAO deletion guidance; target Delete remains required.

[^scope-boundary]: [B-SCOPE-12, U-PRD-01-09, U-PRW-01-58] PRD-04 and PRW-10/52; [Scope and context](00-scope.md), §S2. The default-Admin/preservation/refusal boundary applies to cursor capability checks as well as DAO security members.
