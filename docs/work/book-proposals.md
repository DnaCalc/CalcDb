# Book change proposals

Where a retained ACE observation contradicts the book, implementation follows the evidence and the change is proposed
here for the next book version (The Plan §3: preserve the evidence, propose a specific change, do not rewrite the
specification quietly). Each entry names the book text, the records and the proposed wording.

## II-07 §7 and Figure F-47: a later Move clears NoMatch

- **Book.** "NoMatch starts False. An unsuccessful Find/Seek sets it True and invalidates the current row; the Move
  methods do not clear it." F-47's trace keeps NoMatch True through MoveFirst, MoveLast and MoveNext after a failed
  FindFirst. The source is Microsoft's NoMatch documentation.
- **Evidence.** On the reference build a failed `FindNext`/`FindPrevious` sets NoMatch and leaves the position, and a
  later `Move` resets NoMatch (qualified.md, R-CURSOR-1 CUR-POS; records `c1/pos-find`, `c1b/find-duplicates-sequence`,
  `c1b/find-empty-and-ends`).
- **Implemented.** `CalcDb.Isam.PositionState` clears NoMatch on every movement (W-04/cursor-algorithms).
- **Proposed text.** "An unsuccessful Find/Seek sets NoMatch and keeps the current position; a later Move clears it on
  the reference build (R-CURSOR-1 CUR-POS). Microsoft's documentation says the Move methods do not clear it; the
  native observation decides." F-47's rows after the failed Find change accordingly.

## II-13 §15 (F-149, D-ACT-1) and §17: a context's class mapping changes the CLSID the name gives

- **Book.** F-149's row "Native `CLSIDFromProgID` then `CoCreateInstance`: active ProgID mapping and class mapping"
  treats the context as selecting CalcDb with the class identity unchanged. D-ACT-1 adds host-EXE factory
  registration "only for demonstrated coverage that cannot be supplied by that context".
- **Evidence.** Under any active context that maps a class, `CLSIDFromProgID` of its name returns a configured CLSID
  derived from the manifest file, not the reference CLSID, also when the name comes from the registry; the context's
  class mapping precedes a registered class object; with no context mapping, a host-registered class object gives
  the reference CLSID where the registry names it ([activation-routes.md](activation-routes.md); FactoryHostCoreTests).
- **Implemented.** The candidate worker registers the compatibility classes with `CoRegisterClassObject` when the
  registry already names them, and activates the compatibility context otherwise (W-08/activation-route-matrix vm83).
- **Proposed text.** In F-149's `CLSIDFromProgID` row, add to the last column: "Under a context that maps the class,
  the name yields a configured CLSID derived from the manifest, not the reference CLSID." In D-ACT-1, name this as
  demonstrated coverage for host-EXE registration: "Where the machine's registry already names a compatibility class,
  host registration of its factory without a context mapping gives unchanged clients the reference CLSID; where it
  does not, the context's configured CLSID is the only resolution, and ACT-NAME records it as a named difference.
  Host registration is process-wide and gives up the context's scoping (ACT-SCOPE, ACT-COEXIST)."

## Gaps found in construction (W-03/private-images-coherence, gcvf, 2026-11-19)

These are not contradicted by evidence; the book leaves the case open and the implementation had to choose. Each
choice is in `CalcDb.Storage.PageCache` and its tests.

- **II-09 §12: an unregistered current read during a publication.** §12 holds fresh *registered* views; it does not
  say what a plain current-image read (today's cursors) does once the old source is detached. Implemented as a fresh
  selection that waits for the binding change. Proposed: "A read that selects the current binding without a registered
  view is a fresh selection: after detach it waits for the attempt's publication, or it was preserved as a pending
  target before detach."
- **II-03 §4.2: the writer's own input and preservation.** When the rebase has read the latest committed page, that
  pinned input already is the old image; preservation takes ownership of it instead of reading again. Proposed note:
  "Where the writer's retained input is the old image, preservation is ownership of that input; a preservation read is
  needed only for pages the attempt did not read."
- **II-09 T-LOCK-20: the check assumes selective preservation.** An implementation that keeps every changed page's
  old image until publication never fails it. Proposed: "…with the hold omitted and preservation limited to the
  selected obligations."
- **II-03 §5.2: spill records without an owner.** The book does not say when a spill record is released when its
  image stays resident after the last owner leaves. Implemented: released at once, the frame stays reclaimable.
  Proposed: "A spill record is released when its image has no remaining owner; a resident frame of that image is then
  an ordinary reclaimable frame."

## Gaps found in construction (W-03/native-program-executor, bfsh, 2026-11-20)

- **II-03 §6.1: the repeated fallback's order.** Proposed: "Each prepared revision carries its position in the repeated
  fallback's operation sequence; one-final-image templates order by role and ignore it. Orders that hold only for a
  repeated program are expressed by that position, not as transfer dependencies of the unit, which would form a cycle
  when composed."
- **II-03 §6.2 and II-08 §17: page outcomes after a stopped program.** Proposed: "After a stopped program each page has
  one native outcome from its receipts: unchanged (old native source restored), holding a named revision (transfer
  complete, not published, not durable), a known mixture, or uncertain over named ranges. Only the last two make the
  source uncertain; a stop with no native effect settles as a private failure."
- **II-03 §2.4 and §6.1: extent growth.** Proposed: "Extent growth is a selectable effect: an explicit end-of-file
  change, or a write at the new extent's last byte (the mechanism ACE issues in r-etw-rec). Neither is assumed to have
  the other's crash outcome."
- **II-08 §20: cancellation.** Proposed: "The executor does not propagate cancellation into an in-flight native
  request; it records the request and classifies it at the next checkpoint after settlement."
- **A-02 R-CRASH-1 CRASH-ORDER: payloads.** Add "record write payloads": the ETW traces lack them, so ACE's repeated
  writes of one page in a burst (r-etw-rec) cannot be classified as distinct images or repeats.

## Gap found in construction (W-01/reduction, n764, 2026-11-20)

- **II-15 §23: a removal its prerequisite closure undoes.** F-201 says to retain the rejection of a candidate that
  fails prerequisite closure, but not what a removal is when the closure puts the removed operation back. Implemented:
  it is recorded as blocked, with the operation that requires it, and is not a trial. Proposed, after "retain
  rejection": "A removal that its prerequisite closure undoes is blocked, not a candidate: it is recorded with the
  operation that requires it, and counts toward 1-minimality as resolved."

## II-05 §6: ACE's long-key digest includes the final byte

- **Book.** The candidate long-key rule (from the pinned reference) digests the bytes from offset 508 and omits the
  key's last byte; its witnesses use keys whose final byte is 00.
- **Evidence.** In the retained fixtures every shortened Text entry differed from that rule in byte 508, always by the
  key's final byte; with the final byte included every shortened key matches, and (A×255, Long 1) and (A×255, Long 2)
  are distinct entries (r-sort-3/create-keys-accdb; NativeTextKeyTests).
- **Implemented.** `IndexKeys.FinishComposite` (W-04/weight-tables-per-sort-order, 73vf).
- **Proposed text.** "ACE digests every byte from 508 to the end: the remainder modulo 0x18005, most significant bit
  first, stored low byte first. The pinned reference omits the final byte, a reference limitation; the (A×255, Long 1/2)
  pair does not collide natively." The synthetic witness becomes `30 B8`.

## II-05 §4 and §5.1: which General-family order a file carries; the kana prolonged sound mark

- **Evidence.** Files created with dbVersion 64 and 128 carry sort order 1033 version 0 (General – Legacy); only the
  dbVersion 256 fixture carries 1033 version 1 (General); no retained fixture carries General 97. U+30FC and U+FF70 alone
  carry primary `FF FF` in ACE's entries, where the pinned General – Legacy resource gives the weight of "A"
  (NativeTextKeyTests, 36 entries).
- **Proposed text.** II-05 §4: "Files created with dbVersion 64 and 128 carry 1033/0 (General – Legacy); General 1033/1
  appears with dbVersion 256." II-05 §5.1 or the R-SORT-3 card: "U+30FC and U+FF70 alone carry primary FF FF natively,
  unlike the pinned resource; SORT-DERIVE resolves their context rule."

## II-05 §5: rules the encoder settled from ACE's entries (W-04/weight-tables-per-sort-order, 73vf)

The encoder (`TextKeys.cs`) is written from II-05 §5 and the resources; where §5 is silent it follows ACE's native
entries (NativeTextKeyTests: 15,097 of 15,133 match, the rest the kana residual above).

- **`P` without a preceding secondary.** Proposed: "If no secondary value precedes it, the modifier byte itself becomes
  the first secondary value (ACE: U+0301 alone → `7F 01 0C 00`, General – Legacy). Whether that prefix counts as a
  position for a later unprintable is a SORT-CHECK probe."
- **`Z` flags.** Proposed: "A resource flag field of `1` is flag 2; an empty field is flag 3. Flags pack first-highest,
  three per byte under bits `10`; a partial byte's unused bits are zero (ACE: `ぁ` → `A0`)."
- **Placeholders.** Proposed: "Each S record contributes one `02` placeholder whatever the length of its expansion; an I
  record contributes its secondary bytes as listed. Whether an expansion followed by an accent takes one placeholder or
  one per weight is a SORT-CHECK probe (`Æé`, `Ǣ`)."
- **General 97 secondary section.** Proposed for §5.3: "The secondary section is a leading zero nibble, the nibbles of G
  (2) and I characters (S characters contribute none) with trailing 2s removed, then zero padding to whole bytes, at
  least one byte (`A` → `60 00`, `é` → `66 04 00`). The 255-unit cut and trailing-space removal of §5 apply." No
  retained fixture carries General 97, so this rests on the book's witnesses only.
- **§5.2 positions.** Add the native confirmation "`a\x01` → `80 0B 06 03`" beside the source-derived formula, and state
  that `06` is a constant byte between a position and its code.

## II-03 §1.2 and R-FMT-1: the masked header region and the database sort descriptor

- **Evidence.** Decoding page 0 through the mask, header bytes `[0x6E, 0x72)` hold a u16LE identifier equal to
  `Database.CollatingOrder` in all 134 retained fixtures whose ACE answer is recorded (locales 1029–2057; HeaderFieldTests),
  then a byte that is 0 in all of them, then a signed byte that is 1 only in the dbVersion 256 creation
  (r-sort-3/create-version-256) and 0 in the rest.
- **Implemented.** `HeaderRules` sort identifier, reserved and version; `DatabaseHeader.Decode`; `Database.CollatingOrder`.
- **Proposed text.** II-03 §1.2, after the `B5` sentence: "The masked region is 128 bytes, `[0x18, 0x98)`. In it, at
  decoded `[0x6E, 0x72)`, lies the database sort descriptor, with the column descriptor's shape (II-05 §4): u16LE
  identifier, one uninterpreted byte, one signed version byte. The identifier is the value of `Database.CollatingOrder`
  (R-FMT-1 FMT1-COLLATING)." R-FMT-1: "a dbVersion 256 creation stored database sort version 1 (General); options 64 and
  128 stored 0 (one fixture; to be qualified)." A-01 S-JACK-FMT: record the inspection of the sort-order offset and size.

## II-05 §§6.1, 7.1 and 7.3: DAO Seek keys (nksv, 2026-11-20)

- **Evidence.** r-cursor-1-seek-keys (long-partial-keys-accdb/-mdb, over-length-text-keys, yes-no-null-key), r-sort-3/keys-seek-*,
  r-sort-3b/memo-text255-key and mix-seek-b; qualified.md CUR-SEEK and CUR-SEEK (long keys).
- **Proposed text.** II-05 §6.1, after "the text-input limit is 255 code units": "That limit cuts stored values; a DAO Seek
  argument is encoded whole, less its trailing U+0020, so a longer argument equals no entry and orders after the 255-unit
  entries it extends (R-CURSOR-1 CUR-SEEK)." II-05 §§7.1/7.3, replacing the requirement of an explicitly proved range
  lowering for digest keys in DAO Seek: "DAO Seek finishes every key longer than 510 bytes, complete or of the leading
  fields, with the stored long-key rule and compares bytes: a shortened leading-field key is a prefix of no entry, so `=`
  finds nothing and the other operators land at its digest's place among the entries sharing its first 508 bytes. This is
  ACE's observable order, not semantic text order." II-05 §7.3, beside the explicit-Null paragraph: "A Null or Empty
  argument for a Yes/No component is refused (3162) before the key count is checked."

## II-12 §16 and II-13 §§2, 11: ADO construction (gw6c, 2026-11-20)

- **II-13 §11, type-library image.** Superseded by the 6w9p entry below: the library is now saved and loaded
  (task 77wt), so there is no named difference.
- **II-13 §2 / ACT-DECL, live DISPIDs.** Proposed: "A live IDispatch can answer DISPIDs that differ from its type
  library: ADO's Parameters answers Append 3 and Delete 4 against the declared 1610809344/1610809345. The manifest
  records the live DISPID where the two differ." The describe capture does not record an alias's target type; the
  generator takes them from the public adoint.h (`ADO_LONGPTR` = LONGLONG on x64) and says so.
- **II-12 §16, Properties pinning.** Proposed: "A Properties read pins only an admitted provider. Under the default
  provider it is the NotModelled.AdoProvider refusal and pins nothing, so a later ACE Provider assignment succeeds where
  ACE fails `0x800A0C94`." A deliberate, named difference.

## II-15 §3, F-184 and A-02 OR-REUSE: the long-lived worker (tdt9, 2026-11-20)

- **Declared reset.** Proposed: "A reset declaration names what it releases or restores and what it leaves. A reset is
  qualified for a card when the card's questions give the same raw answers fresh and after the reset in at least two
  prior-case orders, and a positive control that leaves engine-wide state (DBEngine defaults, the Errors collection) is
  either detected or shown not to reach those questions."
- **F-184 Question.** Add "declared effects (`none`, `fixture`, `external`) and isolation (`pooled`,
  `fresh-worker`, `fresh-attempt`)" to its essential fields; oracle-service.md treats them as key fields.
- **Frame integrity.** Proposed: "On a transport without its own integrity a frame carries its digest; on a local pipe
  the answer's capture digest and the returned receipt are the integrity check."
- **Prehistory.** As built, the prehistory is in the capture and checked at seal, not in the QuestionKey, and answers
  are not reused across attempts (the "otherwise noncacheable" branch). Proposed: "A capture's prehistory record
  suffices until a reset is qualified."

## II-13 §§11, 16–18 and 20: activation route matrix (6w9p, 2026-11-20)

- **II-13 §11 and §16, the library is a saved image.** Evidence: ACE's DAO library reports SYS_WIN32 and ADO's
  SYS_WIN64, both LIBFLAG_FHASDISKIMAGE, in an x64 process (`r-str-ado-act/act-dao120`, `ado-describe`,
  `act-ado-classes`). Measured (TypeLibraryTests): a library used in memory reports LIBFLAGS 0 whatever SetLibFlags
  asked, and a SYS_WIN32 one its vtable offsets in 4-byte units; loaded from a saved image it reports the flags, and
  oleaut32 scales a SYS_WIN32 image's offsets to 8 bytes. Implemented: the published module saves `CalcDb.DAO.tlb` and
  `CalcDb.ADODB.tlb` beside itself and serves type information only from them; all three questions match. Proposed
  text, §11 after "This graph can be serialized as a build artifact": "On Windows the deployment image carries the
  graph as saved type libraries in the captured system kind, with the captured library flags, help strings and type
  order; type information is served from the loaded image, never from a library built in memory, whose attributes and,
  for SYS_WIN32, vtable offsets differ from what callers see of ACE." §16's deployment-image sentence: "…the native
  module, its saved type-library images and a manifest…".
- **II-13 §11, the whole declaration graph.** Implemented: types CalcDb does not implement (ADO's event dispinterfaces,
  *EventsVt sinks and ADO*Construction interfaces) and DAO's LanguageConstants module are published as declarations, so
  the library's type count and indexes are ACE's. Proposed, §11 after "not only the names currently called by a smoke
  test": "A declared type that no object implements yet is still published; implementing it is the member work."
- **II-13 §17, host registration is per apartment.** Evidence: with the factory registered on the main STA, DAO and
  ADO created from an MTA or a second STA loaded ACE (`r-act-1-thread` candidate runs before this change). Implemented
  in the worker's host role: each apartment the host enters registers too, an STA with the module's own factories, the
  MTA with the factory COM hands out under the compatibility context (a proxy from COM's host STA). DAO then matches
  ACE's placement: direct on a second STA, proxy from the MTA. Proposed text, §17 after "Use a separate record for every
  successful registration": "Registration is visible only in the registering apartment. A host that registers enters
  every apartment it owns and registers there; for the MTA it registers the factory obtained under the compatibility
  context, so an Apartment class is still served from COM's host STA. Threads the host does not own see no
  registration, and their creation falls to the registry: that route stays open (ACT-PROPAGATE)."
- **II-13 §18, ADO's free-threaded shape (conflict, owner decision).** Evidence (qualified ACT-THREAD SAME-STA and
  MTA-CREATE): ACE's ADO Connection, Recordset, Command and Stream answer IMarshal on every apartment and are never
  proxied from an MTA, also the Apartment-registered classes; `CoCreateInstance` for IMarshal succeeds
  (`r-q2-wire/act-ado-clsctx-iids`). §18 says "Do not advertise Both, Free, agility or a free-threaded marshaler". CalcDb
  follows the book, so all ADO thread questions keep this first difference. **Decided (owner, 2026-11-20): keep §18.**
  CalcDb's ADO talks to CalcDb directly, not through OLE DB, and is apartment-threaded; for the initial use (CalcVBA in
  DNA Calc, Excel/VBA, single-threaded scripting) it behaves as ACE's ADO does. Proposed text for §18, after the
  registration paragraph: "ACE's ADO objects aggregate the free-threaded marshaler although registered Apartment
  (ACT-THREAD MTA-CREATE). CalcDb's ADO is deliberately Apartment: a cross-apartment caller gets a COM proxy to the
  owner STA. This is a named difference; a later version may add OLE DB interfaces with an ADO layer over them, or
  free-threaded ADO where real use requires it."
- **II-13 §20, ISupportErrorInfo.** Evidence: every ACE DAO and ADO object answers ISupportErrorInfo
  (`r-act-1-meta/support-dao-objects`, `support-ado-objects`). Without it the .NET runtime discarded CalcDb's
  IErrorInfo (the PIA lane's exception had the runtime's generic text). Implemented on every CalcDb dispatch object.
  Proposed, §20 after "HRESULT, EXCEPINFO, logical-thread IErrorInfo … are not interchangeable": "A runtime reads
  IErrorInfo only from an object that answers ISupportErrorInfo for the interface called; every DAO and ADO object
  answers it." Open: ACE's per-IID InterfaceSupportsErrorInfo answers (a vtable call the harness cannot make).

## README charter, II-02 §8 and II-16 §7: the conversion service of the C# reference (owner decision, 685w, 2026-11-20)

- **Book.** README: "Conversions, scalar behaviour and the VBA function library come from shared foundation services";
  II-16 §7: W-02 connects the shared conversions and functions, and CalcDb "neither silently implements a second value
  system". CalcVBA keeps coercion, arithmetic, comparison and dates in its Rust runtime with no C interface, so the C#
  reference has no shared service to consume.
- **Decision.** Windows `oleaut32.dll` is the formal interface for Automation values and conversions in the C#
  reference: called directly through one declarations class, no abstraction layer, with everything above it (ACE's
  typing, promotion, error mapping and context rules; the functions oleaut32 lacks) in CalcDb's C#. A cross-platform,
  oleaut32-compatible library (bit-compatible, same big-O cost; Windows, Linux, wasm) is to be extracted by CalcVBA
  from a brief CalcDb writes; until then small, marked C# stand-ins cover allocators, VARIANT lifetime, SAFEARRAY access
  and a few conversions where no oleaut32 loads. A later Rust CalcDb consolidates the code above oleaut32 it shares with
  CalcVBA. Usage list: docs/work/oleaut32-usage.md.
- **Proposed text.** II-16 §7, after "the missing service and consuming slices remain explicit": "The C# reference
  consumes the platform Automation service (oleaut32) as that interface on Windows and records what it relies on; the
  shared foundation's oleaut32-compatible subset replaces it on other targets. ACE's own scalar rules are CalcDb's,
  above that interface." README, Values and expressions: add "(for the C# reference, through the oleaut32 interface;
  see II-16 §7)".

## II-04 §5.5: ACE's Extended Date/Time digits are not the pinned layout (open, reported by W-04/private-codecs)

- **Book.** "0 / 19 ASCII decimal digits, zero-padded: day count since 0001-01-01 … 19 / 1 colon … 20 / 12 whole seconds
  … 32 / 7 fraction … 39 / 3 `3A 37 00`", from the pinned reference.
- **Evidence.** The three non-Null values of NU.DX in r-sort-3/create-nums-accdb's fixture (2ec61b52…) are 15 day digits,
  a colon at 15, 12 second and 7 fraction digits at 16 to 34, `:7` at 35 and five NUL bytes:
  `000000000693594:0000000432000000000:7` (1899-12-30 12:00:00) and `000000000730119:0000000432005000000:7`
  (2000-01-01 12:00:00.5). The 42-byte width holds; the field widths and trailer do not. The index key frames the 42
  bytes as they are (II-05 §4.4's chunked framing; IX_DX's 84 entries match, NativeTextKeyTests).
- **Not decided.** Whether the reference layout is ever written (the R-SORT-3 open note on two write routes ordering
  apart suggests a second form), and which day origin and width rules hold at the range ends. CalcDb keeps the bytes and
  does not interpret them (`NativeKind.ExtendedDateTime`) until designed probes settle the layout.
- **Proposed text.** II-04 §5.5's table becomes "0 / 15 day digits; 15 / 1 colon; 16 / 12 whole seconds; 28 / 7
  fraction; 35 / 2 `3A 37`; 37 / 5 zero bytes" once R-FMT-2 asks both write routes and the range ends.

## II-04 §5.6: ResultType holds the native type code; the stored type code is not the result type

- **Book.** "reads the named column's ResultType property when present, and resolves the effective kind from that
  property before dispatch."
- **Evidence.** r-cplx-rebuild-cx-calc.accdb (da6db6ad…): ResultType is a Byte holding the native code (C_bool 01, C_dec
  10, C_text 0A), while the column blocks store C_bool under 03 and C_dec under 07. With the result type bound, every
  value of the four rows equals what r-cplx-rebuild/calc-schema-change read through DAO, -0 and the calculated Decimal's
  own scale (14, 15, 0) included; an empty result payload reads Null (NativeScalarValueTests).
- **Proposed text.** After "before dispatch": "The property is a Byte with the native type code (NUMERIC is 10, not
  dbDecimal 20); the column block's type code need not equal it. An empty result payload is Null for every fixed result
  type."

## II-10 §21: a field or table validation rule whose result is Null admits the value (W-05/edit-frames, 7htc, 2026-11-20)

- **Book.** II-10 §21, "Preferred provisional validation adapter": "a rule result of Null rejects under the initial field
  policy", with R-EXPR-1's Null/Empty/error matrix to confirm or change each adapter.
- **Evidence.** qualified.md "R-EXPR-1 EXPR-MUTATION, Branch D: validation rules and Required": a rule that evaluates to
  Null admits the value, False rejects (3316/3317), an evaluation error is 3802. W-05/edit-frames implements that, and its
  replays of the edit records match ACE.
- **Proposed text.** In §21's adapter paragraph, replace "a rule result of Null rejects under the initial field policy" with
  "a rule result of Null admits the value (R-EXPR-1 EXPR-MUTATION); False rejects and an evaluation error fails with its
  own error", and keep the table policy separately selectable as the paragraph says.

## II-08 §12 and Figure F-58: a native leaf's stored prefix is not its entries' common prefix (W-05/same-width-mutation, mpvx, 2026-11-20)

- **Book.** F-58's witness leaves (prefix 4 for two entries, 0 for one) and §12's "Build every fallback leaf independently
  from its full entry set, including prefix, boundaries and free count" treat the prefix as derived from the entries.
- **Evidence.** `NativeLeafEncodingTests` (tests/CalcDb.Format.Tests) rebuilds all 5,006 native index pages of the 269
  retained fixtures byte for byte only under each page's own stored prefix. 2,316 of them store a prefix shorter than
  their entries' common prefix, often 0 where every entry shares 4 bytes. ACE also leaves old bytes after the used part
  of the entry area.
- **Implemented.** `IndexPages.TryWriteEntries` keeps the page's stored prefix; a replacement the stored prefix no longer
  covers is not written (named, W-05/growth-structural-closure). Task `gqv4` probes the rule that fixes the prefix.
- **Proposed text.** In §12: "Build every fallback leaf from its full entry set, boundaries and free count, under the
  prefix the native rule selects (R-FMT-2; the stored prefix of a native leaf is not the entries' common prefix)". Mark
  F-58's witness prefixes as constructed.

## II-09 §2 admission table: the DAO default open takes the writer lease at its first publication (mpvx, 2026-11-20; owner decision needed)

- **Book.** The §2 table row "DAO default `OpenDatabase(name)`; shared, read/write" says: "Step 1, RW access and share
  zero. Physically exclusive across processes, even for a caller that only reads; the second default open is a named,
  counted R-LOCK-1/EX-DEFAULT mismatch." §3 adds that there is no in-place promotion from Step 2: additional rights take
  the explicit reopen path.
- **Implemented (deviation).** W-05/same-width-mutation opens the default DAO session under Step 2 (reader-only, as
  W-10/native-readers-only does). It takes Step 1 on the explicit reopen path at the session's first publication
  (`SessionFile`): it closes the reader handle, opens read/write with share zero, and checks the file identity and the bytes
  of every page it will overwrite. On a refusal it restores the reader handle and names the publication outcome.
- **Trade.** Under the book's rule a second opener fails at open, even when the first session never writes. Under the
  implementation, readers are admitted until the first write, and that write then fails (named) while another open
  exists. The implementation matches more of ACE's answers when a default open is only read, as most VBA code does. The
  book's rule fails earlier and more predictably. ACE answers both cases with success.
- **Proposed text, if the owner keeps the implementation.** Row "DAO default OpenDatabase": "Step 2 at open; Step 1 on the
  explicit reopen path at the session's first publication (§3), after the file identity and the pages to be overwritten
  are checked; while another open holds the file, the publication is a named, counted R-LOCK-1/EX-DEFAULT refusal."

## II-07 §6: a table snapshot keeps what it read, not a view fixed at its open (52qh, 2026-11-21)

- **Book.** "For a snapshot, prefer one retained source view plus lazy result production. Produced values are owned by
  its result store; unproduced values retain enough input versions to be computed consistently." Under D-CURSOR-1
  (Provisional), this reads as one view fixed at the snapshot's open.
- **Evidence.** A snapshot over a plain table fixes each whole row when it populates it, and shows a later publication
  in every row it had not yet populated (qualified.md, R-CURSOR-1 CUR-POP). `c1/pop-visibility-snapshot`: only row 1
  is populated at open; a dynaset sets its K to 111, and both later walks read 10. Unpopulated ID 4 reads 444, deleted
  ID 3 is skipped and inserted ID 6 is shown. `q12/*` (r-q12-snapshot-fix): a populated row keeps its values with no
  field read, a chunk row changed after the first `MoveNext` reads its old value, a populated row deleted later is still
  shown, and rows a `FindFirst` populated stay as they were. Only a snapshot over `SELECT ... ORDER BY` is complete at
  open.
- **Implemented.** `CalcDb.Isam.SnapshotValues` (9964a534) stamps each occurrence with the publication serial at which
  it was populated and fixes values read at that serial through registered `ReadView`s or owned copies. Reads of
  unread fields after a publication are NotObserved. The q12 records decide those cases: whole rows at population.
- **Proposed text.** "A snapshot over a table populates incrementally against the published state. Each row is fixed
  whole when it is populated (at open, by the first move's chunk, by a Find or a jump), kept by the pager's version
  retention or copied into its result store; a row deleted later is still produced. A row not yet populated shows the
  state published when it is populated. A snapshot whose definition orders its rows is produced completely at open
  (R-CURSOR-1 CUR-POP)."

## II-11 §26 (DELETE, cascades and counts) and T-SQL-69: a DELETE without a predicate releases the table's pages (zfrp, 2026-11-21)

- **Book.** "The sink does not substitute a table truncation or discard constraint traversal merely because the
  predicate is absent." T-SQL-69 repeats "no table truncation substitute".
- **Evidence.** On the reference build `DELETE FROM T` with no WHERE writes a different file form from a delete of
  the same rows with a WHERE (qualified.md, R-FMT-2 "Overflow / deletion and Map ownership" and the DELETE-without-WHERE
  note). It releases every data page, every long-value page and every non-root index page without writing them,
  rewrites each index root as an empty leaf and zeroes the TableDef's counts; page 1 marks the pages free at Close.
  A WHERE that removes the same rows deletes them row by row and releases an emptied page only when the table's
  FreeMap already holds a lower page. Records: `r-q17-growth/retire-delete-au1`, `retire-delete-au1-where-all`;
  `r-q19-growth-open/delete-all-*`; `r-q20-delete-pages/where-empty-*`.
- **Implemented.** `EditFrame.DeleteEveryRow` (CalcDb.Isam), called by `ActionExecutor` for a single-table DELETE
  without WHERE or join; every other DELETE keeps the row path. A related table is refused by name until relationship
  checks exist (`r8dm`), so no constraint traversal is skipped.
- **Proposed text.** "A DELETE target is a bound base-row route ... The sink still applies the constraint and
  disposition rules to every target row. When the statement has no predicate and a single base table, its file effect
  follows the native whole-table form: the table's data, long-value and non-root index pages are released and each
  index root becomes an empty leaf (R-FMT-2). A predicate that selects every row keeps the row-by-row form." In
  T-SQL-69, replace "no table truncation substitute" with "the whole-table form only for a predicate-free single-table
  DELETE, with every constraint still applied".

## II-13 §§2, 15–18 (COM Identity, TypeLibs, and Host Resolution): separate own-LIBID TypeLibs for per-user registration from compatibility TypeLibs + reversible HKCU switcher (2026-12-22; empirically verified 2026-12-23)

- **Book.** II-13 §2 emits one pair of type libraries (`CalcDb.DAO.tlb` and `CalcDb.ADODB.tlb`) carrying ACE DAO's and
  ADODB's compatibility LIBIDs (`{4AC9E1DA-5BAD-4AC7-86E3-24F4CDCECA28}`, `{B691E011-1797-432E-907A-4D8C69339129}`) and
  interface IIDs, and II-13 §15 refuses standalone activation of compatibility CLSIDs. Under per-user registration
  ([activation-routes.md](activation-routes.md)), both `TypeLib` keys must therefore be skipped whenever ACE/MDAC is
  installed so `LoadRegTypeLib` does not shadow ACE.
- **Gap / Finding.** Skipping TypeLib registration on machines with Office/ACE means Excel VBA `Tools → References`
  cannot early-bind to CalcDb under CalcDb's own identity (`CalcDb.DBEngine`), and external manifests cannot redirect
  Click-to-Run `EXCEL.EXE`. Meanwhile, in DNA Calc / CalcVBA (`calcvba-com`), Windows hosts should resolve `ACEDAO`
  references to real ACE by default when present, falling back to CalcDb when ACE is absent or on non-Windows
  platforms, or under an explicit opt-in Windows override.
- **Proposed design (detailed and empirically verified in [libid-architecture.md](libid-architecture.md)).**
  1. Keep all COM interface **IIDs identical** to DAO and ADODB so binary vtable layout, `QueryInterface`, marshaling,
     and host interop (`Range.CopyFromRecordset`) stay invariant.
  2. Emit two pairs of TypeLibs from `Dao.g.cs` / `Ado.g.cs`:
     - **Own (default):** `CalcDb.Dao.tlb` (`library CalcDbDAO`) and `CalcDb.Adodb.tlb` (`library CalcDbADODB`) with
       fresh LIBIDs and CalcDb's own coclass CLSIDs, registered safely under `HKCU\Software\Classes` alongside ACE/MDAC
       (writing `Interface\{iid}` only where absent in `HKCR`).
     - **Compat:** `CalcDb.Dao.compat.tlb` (`library DAO`, `{4AC9E1DA-5BAD-4AC7-86E3-24F4CDCECA28}`) and
       `CalcDb.Adodb.compat.tlb` (`library ADODB`, `{B691E011-1797-432E-907A-4D8C69339129}`), unregistered by default for
       in-process `GetTypeInfo`, SxS manifests, and DNA Calc (`PreferAce` default / ACE-absent fallback / `PreferCalcDb`
       override; on Linux/macOS/WASM CalcVBA's in-process catalog maps both own and compat identities to CalcDb).
  3. Support an explicit, reversible `HKCU`-only compatibility switcher (`own` / `compat` / `off`, tracked under
     `HKCU\Software\CalcDb\Registration`, with a `CompatMode = 1` gate checked by `ActivationProfile.Resolve`) so real
     Excel VBA add-ins can be tested unmodified against CalcDb and cleanly switched back to ACE.
- **Empirical 64-bit Excel 16 Click-to-Run verification (2026-12-23):**
  - Single-reference `CalcDb.Dao.tlb` (`CalcDbDAO`) opened `Yahoo.mdb` and completed `Range.CopyFromRecordset` with
    `CalcDb.dll` only (`ACEDAO.DLL` never loaded).
  - Dual-reference coexistence (`DAO` + `CalcDbDAO` checked together in one VBA project) compiled and ran with zero
    duplicate-IID conflicts, bidirectional `DAO.Recordset` ↔ `CalcDbDAO.Recordset` assignment, and `CopyFromRecordset`
    for both engines in the same process.
  - `HKCU\Software\Classes` compat overrides beat Office 16 Click-to-Run for both `TypeLib` and `CLSID` (loading
    `CalcDb.dll` instead of `ACEDAO.DLL`), and saved `.xlsm` workbooks cleanly re-resolved across ACE ↔ CalcDb ↔ ACE
    switches on fresh Excel launches with zero stale VBE7 path caching.

## 00-scope.md, I-09, II-09, and I-16 (W-10 / W-11 / W-12): expand Book v1.2 scope to full ACE multi-user and cross-process locking parity (owner steering, 2026-12-25)

- **Book v1.1.** `00-scope.md` and `I-16` place cross-process reading beside an active ACE writer (`W-11`) and shared
  cross-process writing through the `.laccdb`/`.ldb` lock-file protocol (`W-12`) in "later" work packages (`P4`),
  scoping initial native delivery to in-process concurrency, exclusive opens, and readers-only sharing (`W-10`).
- **Owner steering (2026-12-25).** Expand the target scope for Book v1.2 to full ACE multi-user and cross-process
  locking parity across both CalcDb-to-CalcDb and CalcDb-beside-ACE sessions:
  1. Complete `.laccdb`/`.ldb` 64-byte slot allocation, reuse, and last-opener deletion across ACCDB and Jet 4 MDB
     (`r-lock-1-2` 144/144, `r-lock-perm` 10/10, `r-lock-3-4-txn` multi-file & flush lifecycle).
  2. Full cross-process byte-range locking (`0x10000000` / `0x40005401` / `0x50005401` / page & record lock offsets),
     covering `dbPessimistic`, `dbOptimistic`, `dbSeeChanges`, `dbDenyWrite`/`dbDenyRead`, ADO page vs row lock mode,
     bulk-update lock escalation, and `SetOption` (`dbLockRetry`, `dbLockDelay`, `dbMaxLocksPerFile`, `dbPageTimeout`).
  3. Cross-process DDL and schema-change invalidation (`3211` table locked by open transaction/cursor, external table
     or index drop invalidating held `TableDef`/`Index`/`Recordset` descriptors) and `dbPageTimeout` / `DBEngine.Idle(8)`
     refresh ladders (`read-refresh-elapsed`, `read-refresh-ladder`).
  4. Cross-platform positioned storage & OFD locking foundation (`CalcDb.Storage.Linux` `PosixFile` using Linux
     `F_OFD_SETLK`/`F_OFD_SETLKW` per-open-file-description locks so multi-handle and multi-process locking semantics
     extend cleanly to Linux alongside Windows).
- **Evidence & tracking.** Grounded in retained `evidence/r-lock-1-2`, `evidence/r-lock-perm`, `evidence/r-lock-3-4-txn`,
  `evidence/r-q96-ready-gate/lock-multiprocess-*`, and follow-up multi-user discriminator probes (`r-q99-ready-gate`).

## I-12, I-13, and II-12 §16 (ADO vs OLE DB architecture): keep DAO, ADO, and OLE DB as peer adapters over the shared engine (owner decision, 2026-12-25)

- **Book v1.1.** `I-12` and `I-13` describe CalcDb ADO's direct native-file adapter as an interim route that should stay
  separable so ADO can later be refactored onto CalcDb's OLE DB provider.
- **Decision (owner, 2026-12-25).** Keep DAO and ADO as first-class peer adapters tightly integrated directly over the
  shared engine (`CalcDb.Com.Core`, `CalcDb.Isam`, `CalcDb.Sql`, `CalcDb.Catalog`, `CalcDb.Storage`) rather than
  layering CalcDb ADO on top of CalcDb's OLE DB COM ABI:
  1. ADO is a mainstream primary ACE/CalcDb interface requiring tight engine integration, full performance, and exact
     compatibility (including `ADOX`, `Seek`/`Index`, `MSPersist`, `Stream`, 16 `OpenSchema` rowsets, and locking/staleness
     semantics), whereas OLE DB is a specialized late-COM consumer surface.
  2. CalcDb ADO is not a general-purpose multi-provider library (`PRD-03`); routing it through `DBBINDING`/`HACCESSOR`/`HROW`
     marshaling adds unnecessary double-hop overhead and ties portable ADO semantics to Windows-only OLE DB C-ABI structs
     ahead of Linux/CalcVBA and future Rust ports.
  3. Deduplicate shared metadata and session logic *underneath* both adapters in `CalcDb.Com.Core` (for example, shared
     schema rowset builders and Jet/ACE property/connection-string helpers), while keeping OLE DB as a peer adapter for
     direct OLE DB consumers (`System.Data.OleDb`, native OLE DB clients, or Windows `msado15.dll` pointed at
     `CalcDb.OLEDB.12.0`).

## Book v1.2 Addendum A-04: Proprietary Large-File Mode (64 GiB `.accdb`, owner decision, 2026-12-27)

- **Book v1.1.** Keeps ACE's 2 GiB file-size ceiling and forbids proprietary format extensions (`00-scope.md` S1, S5).
- **Decision (owner, 2026-12-27).** Incorporate **Large-File Mode** into Book v1.2 as an explicit, per-file opt-in
  proprietary extension for `.accdb` files raising the ceiling to **64 GiB** ($16,777,216 \times 4,096$ bytes,
  preserving the 4-byte `RowLocator`, 4 KiB page size, and COM ABI), keeping `<= 2 GiB` opted-in files (`LargeCapable`)
  100% ACE-compatible and reversible back to `Standard` via streaming `CompactDatabase`.
- **Standalone Book Addendum (double-audited by Gemini Carbon High [`20bd50c1`] & Gemini Neon XHigh [`186ae564`]):**
  See [docs/book-addenda/A-04-large-file-mode-v1.2.md](../book-addenda/A-04-large-file-mode-v1.2.md) for the complete
  specification (`RQ-LARGE-01..06`, `D-LARGE-1..6`, 12 ACE 16 oracle probes `R-LARGE-1`, full component-by-component
  CalcDb impact, 18 scaling/operational risks `P1..P18`, 7 core optimizations `O1..O7`, sparse-file test families
  `T-LARGE-01..18`, and phased roadmap `W-13`).

## II-11 (SQL `SELECT DISTINCT` over nullable `UNIQUE` index): ACE `ORDER BY k ASC` uncollapsed-`Null` quirk (Wave 218, 2026-12-29)

- **Evidence.** In `evidence/r-q122-standalone-unique-ddl/text-unique-nulls-and-drop-{accdb,mdb}` and
  `long-unique-nulls-and-drop-{accdb,mdb}`, when a table has a nullable standalone `UNIQUE` index (`flags=0x81`,
  `IgnoreNulls=False`) containing multiple rows with `k IS NULL`, ACE 16 evaluates `SELECT DISTINCT k FROM T ORDER BY k ASC`
  using the `UNIQUE` index without deduplicating `Null` keys, returning every `Null` row uncollapsed, whereas
  `SELECT DISTINCT k FROM T ORDER BY k DESC` and `SELECT k FROM T GROUP BY k` collapse `Null` to a single row.
- **Decision (intentional accepted difference).** This is an ACE query-optimizer defect (assuming a `UNIQUE` index scan
  already guarantees `DISTINCT` uniqueness despite SQL `Null != Null` index multiplicity), not a SQL semantic rule to
  emulate. CalcDb preserves standard SQL `SELECT DISTINCT` `Null`-collapsing across both `ASC` and `DESC`, consistent
  with `GROUP BY` and Book `v1.3` `II-11` (`SemanticContract` / `W-14`).
- **Proposed text.** Record in `II-11` / `A-03` accepted differences: "When a nullable `UNIQUE` index holds multiple
  `Null` entries, ACE's index-elided `SELECT DISTINCT ... ORDER BY k ASC` returns duplicate `Null` rows; CalcDb collapses
  `Null` to one row uniformly in `ASC`, `DESC`, and `GROUP BY`."

## II-11 & A-03 (`Book v1.3 RC-66`): Pragmatic Order-Freedom Accepted Differences (Waves 219A & 219B, owner-approved 2026-12-29)

- **Context & honesty boundary.** Prior to Waves 219A (`a25a2907`) and 219B (`cb8c0c2e`), CalcDb refused with
  `NotModelled.*` whenever ACE's internal scan, join, sort-tie, or representative-spelling choice was not proven
  bit-for-bit. Under owner-approved Book `v1.3` `RC-66` (`SemanticContract`), CalcDb preserves every already-recorded
  ACE exact-order rule (`0` mismatches across all `537` sealed SQL replay records / `206,716` values) and relieves the
  7 pre-`v1.3` order/artifact refusals below so ordinary Access / Excel VBA queries execute deterministically rather
  than failing. **This is an explicit, documented drift from bit-for-bit ACE emulation (or refusing when unsure).**
- **Sealed live ACE 16 drift witness:** `evidence/r-q123-rc66-accepted-drift/` (`rc66-accepted-drift-accdb`
  `f3c9872cd8.a1`, `rc66-accepted-drift-mdb` `f0ff317e1e.a1`, frozen fixtures `r-q123-rc66-drift-{accdb,mdb}`).
- **Governance:** Every `[Trait("Category", "AcceptedDifference")]` test MUST be registered in
  `AcceptedDifferenceRegistry` (`tests/CalcDb.Sql.Tests/AcceptedDifferenceGovernance.cs`), link to one of the exact
  anchors below (`RC66-AD-01..07`) and a sealed `evidence/` record, and assert both the bounded divergence and all
  mandatory relational invariants. Only the owner may approve new entries (`AGENTS.md` Honesty rules).

| Anchor | Relieved `NotModelled.*` | Where CalcDb May Deviate from ACE (or Remains Unsure) | Invariants CalcDb Still Guarantees |
| --- | --- | --- | --- |
| **`RC66-AD-01`** | `NotModelled.RowOrder` (`Wave 219A`) | Unordered multi-table joins/unions/derived tables and tie-break order within equal `ORDER BY` keys (witnessed live in `r-q123` Q4: on Snapshot CalcDb preserves the recorded `r-par-1` `ApplyAceQuicksort` sequence, while on Dynaset ACE's unstable quicksort scrambles 18/21/21 tied rows non-monotonically across `GId`/`FId` and CalcDb emits deterministic order). | Exact row multiset; exact `ORDER BY` key ordering and Null placement; exact `TOP N` WITH TIES inclusion counts; all recorded ACE exact-order paths preserved. |
| **`RC66-AD-02`** | `NotModelled.DynasetOrder.*` (`Wave 219A`) | Unordered dynaset iteration order on tables with compound non-PK indexes, `IgnoreNulls` indexes, competing unique vs higher-`DistinctCount` indexes, stale `DistinctCount`, `OR` equalities, parameterized ranges, leading-wildcard `LIKE`, and both-sides-multi-page joins (exact ACE index heuristic remains unprobed for several of these combinations). | 100% row-multiset completeness (`IgnoreNulls` indexes are never walked for full-table enumeration, so `NULL`-key rows are never dropped); deterministic iteration; all recorded PK and single-col rules preserved. |
| **`RC66-AD-03`** | `NotModelled.FeedOrderIndex` (`Wave 219B`) | Multi-page filtered (`WHERE`) or non-Snapshot indexed `GROUP BY` feeding `First`/`Last` or floating-point `Sum`/`Avg`/`Var`/`VarP`/`StDev`/`StDevP`: if ACE walks a `WHERE` index in key order while CalcDb sorts candidate `RowId`s to physical `(Page, Row)` order, pathological cancellation (`[+2^53, -2^53, 1.0]`, `r-q123` Q1) or `First`/`Last` can differ; normal non-cancellation float sums agree within 1–2 ULPs. | Exact group keys and counts; exact integer/Currency/Decimal aggregates; deterministic physical `(Page, Row)` serial accumulation; `0` mismatches on all `537` sealed SQL replays. |
| **`RC66-AD-04`** | `NotModelled.FeedOrderJoin` (`Wave 219B`) | Joins (`> 16` rows, `RIGHT JOIN`, multi-table, or hash joins) feeding `First`/`Last` or floating-point `Sum`/`Avg`/`Var`/`VarP`/`StDev`/`StDevP`: different join orders yield different `First`/`Last` rows or last-ULP / catastrophic-cancellation float sums (witnessed live in `r-q123` Q2b where ACE's ascending `DimG` order cancels `Bucket 0,1,2` sums to `(0,0,0)` vs exact mathematical `(6,7,7)`). | Exact joined row multiset; exact integer/Currency/Decimal aggregates; deterministic serial fold in CalcDb's join order. |
| **`RC66-AD-05`** | `NotModelled.FeedOrderDerived` (`Wave 219B`) | Derived subqueries with `ORDER BY` + `WHERE`/`TOP`/`HAVING` feeding outer `First`/`Last` or floating-point aggregates: witnessed live in `r-q123` Q3 where ACE 16 elides `ORDER BY Seq ASC` and `ORDER BY Seq DESC` on a filtered derived subquery (`Grp=1 -> 1.0, Grp=2 -> 0.0` for both), whereas CalcDb honors the derived `ORDER BY` when `WHERE` is present (`ORDER BY Seq ASC` yields `Grp=1 -> 0.0, Grp=2 -> 1.0`). | Exact group keys and counts; exact non-float aggregates; recorded unfiltered bare-column ACE elision (`CanElideDerivedOrderForAggregate`) preserved. |
| **`RC66-AD-06`** | `NotModelled.JoinTop` (`Wave 219B`) | `SELECT TOP N` over a join without `ORDER BY` (`r-q123` Q5): SQL leaves which `N` rows come first undefined; CalcDb returns a deterministic `N`-row prefix of its join output (which can differ from ACE's nested-loop prefix once hash join or join reordering runs). | Exact row count `min(N, totalJoinRows)`; every returned row is a valid member of the full join; `TOP 0` remains ACE `3141`. |
| **`RC66-AD-07`** | `NotModelled.RepresentativeSpelling` (`Wave 219B`) | `GROUP BY`, `SELECT DISTINCT`, distinct `UNION`, and `TRANSFORM` over collation-equal strings with differing case/accent/trailing-space spelling outside recorded single-table General Snapshot shapes (`r-q123` Q6: even ACE 16 itself emits `("alpha", "Äpfel", "beta")` for `GROUP BY` vs `("alpha", "äpfel", "BETA")` for `SELECT DISTINCT` on the same 24-row join). | Exact group/distinct counts and aggregates; returned spelling is always one of the actual collation-equal input values; Memo `> 255` ACE `3163` (`DISTINCT`) and 255-char truncation (`UNION`) preserved. |

## II-10 (Expressions): Immutable compiled `ExpressionProgram` bytecode VM & per-execution evaluator (v1.4.0, 2026-12-30; **folded into Book v1.4 `RC-67`, tag `book-v1.4`**)

- **Book v1.3.** `I-10`/`II-10` specifies expression binding, type promotion, error propagation, and host-function
  resolution, leaving the execution representation open (earlier CalcDb builds interpreted bound AST nodes directly per
  row).
- **Implemented (`W-14B`, `origin/w14b/engine-core` + `154ad113`).** Expressions compile once at bind/template time into
  an immutable, shareable bytecode `ExpressionProgram` (flat instruction array + constant pool + static `UsesSubqueries` /
  `UsesDomainFunctions` / `HasVolatileOrHostCall` / `HasHostBoundPrograms` flags) and execute through a lightweight,
  per-execution disposable `ExpressionEvaluator` holding transient scratch slots and host-function bindings with explicit
  `ReleaseHostFunctions()` cleanup. Programs without host bindings are safely shared across `PreparedPlanCache` entries
  and concurrent cursors; host-bound programs bypass plan caching cleanly.
- **Proposed text (for Book v1.4 `I-10`/`II-10`).** Specify the split between **immutable compiled `ExpressionProgram`**
  (shareable across cached plans and concurrent executions, carrying static purity/host-binding metadata for
  `SemanticContract` and `PreparedPlanCache` admission) and **per-execution disposable `ExpressionEvaluator`** (owning
  evaluation scratch state and explicit host-callback lifetime release).

## II-07 & II-12 (Snapshots & External Refresh): Zero-copy `ReadView`-per-`PublishedSerial` snapshots and lock-free `ExternalPollThrottle` (v1.4.0, 2026-12-30; **folded into Book v1.4 `RC-68`, tag `book-v1.4`**)

- **Book v1.3.** `II-07` (`CUR-POP`) requires Snapshot cursors to freeze each row at the moment it is populated while
  avoiding blocking concurrent publications, and `II-09` (`PageTimeout`) requires Dynaset cursors to refresh externally
  committed disk pages once `dbPageTimeout` elapses. Book v1.3 does not separate disk-refresh timestamps from external
  poll-scheduling state or specify COW `ReadView` epoch retention for unordered SQL snapshots.
- **Implemented (`W222-Win`, `e3905fc0`, `Perf-1` & `Perf-2`).**
  1. **Zero-copy snapshot epochs:** Eligible lazy unordered SQL snapshots retain one copy-on-write `PageCache.ReadView`
     per distinct `PublishedSerial` across populated ordinal ranges `[StartOrdinal, EndOrdinal)` instead of eagerly
     copying decoded cells into per-row heap arrays. When no newer publication has occurred, reads hit live pages
     directly; when a publication advances `PublishedSerial`, reads resolve through the epoch's retained `ReadView`
     overlay (preserving full `CUR-POP` isolation with zero cell copies on `MoveLast` and single-pass decode on
     `GetRows`). If `RegisterView()` cannot register a new view, existing epochs materialize cleanly into fallback
     row buffers with no gaps.
  2. **Lock-free `ExternalPollThrottle`:** Separate `_lastDiskRefreshTickMs` (updated strictly when `RefreshFromDisk`
     runs) from `_nextExternalPollTickMs` (reset on local writes). A clean check schedules the next OS metadata probe
     at `now + pageTimeoutMs`, and a pending external-write check schedules the next probe at
     `now + (pageTimeoutMs - ageMs)`, reducing long-uptime Dynaset per-cell OS syscalls to zero while preserving exact
     `dbPageTimeout` visibility (clamping positive `DBEngine.SetOption(dbPageTimeout)` to `MinEffectivePageTimeoutMs = 500`
     per `r-q100` / `r-lock-mixed-engine`).
- **Proposed text (for Book v1.4 `II-07`, `II-09`, `II-12`).** Document `ReadView`-per-`PublishedSerial` epoch retention
  (with lossless fallback materialization on view-registration failure) as the reference realization of `CUR-POP` lazy
  snapshots, and document two-timestamp `ExternalPollThrottle` scheduling for `dbPageTimeout` refresh checks.

## II-03 & II-11 (Spillable Operators): On-demand `64 MiB` resident budget with `LazySqlTempStore` (v1.4.0, 2026-12-30; **folded into Book v1.4 `RC-69`, tag `book-v1.4`**)

- **Book v1.3.** `II-11` specifies spillable `GraceHashJoin`, `TopNHeap`, `HashAggregate`, and external `Sort` over
  `ISqlTempStore` (`W-14`), but does not mandate lazy temp-store instantiation or a default resident budget decoupled
  from forced spill.
- **Implemented (`W224B`, `42d3c780` & `872a73d2`, `Perf-6` & `Perf-7`).** Every COM execution surface (DAO, ADO, OLE DB,
  and ODBC) opens `SelectCursor` with on-demand `SqlExecutionOptions` (`64 MiB` default resident budget,
  `OnDemandSpillOnly = true`) backed by a `LazySqlTempStore` wrapping an OS temporary file
  (`FILE_ATTRIBUTE_TEMPORARY | FILE_FLAG_DELETE_ON_CLOSE` on Windows). Resident queries create **zero** OS temp files;
  only operators that exceed the resident budget instantiate the backing temp store, which callers deterministically
  dispose strictly *after* `SelectCursor.Dispose()` on both success and open-failure paths. Paired with session-scoped
  `PreparedPlanCache` (bypassed inside `Transactions.Depth > 0`, on linked-table databases, and on host-bound or
  transaction-prepared `BoundSchemaGeneration == 0` queries, and invalidated across sibling sessions on any DDL
  including deferred DAO catalog mutations).
- **Proposed text (for Book v1.4 `II-03`, `II-11`, `II-12`).** Record the on-demand `64 MiB` `LazySqlTempStore` contract
  (zero OS files for resident queries; caller-owned disposal strictly after cursor disposal) and the `PreparedPlanCache`
  admission/invalidation invariants (`Depth == 0`, `BoundSchemaGeneration > 0`, non-host-bound, cross-session & deferred
  DDL invalidation, and direct prebound `QueryDef` execution without SQL re-rendering).

## II-12, A-02, & A-03: Sealed ACE 16 empirical contracts (`r-q124..r-q129`, `5,523 -> 5,690` captures) (v1.4.0, 2026-12-30; **folded into Book v1.4 `RC-71` [`5,706` captures incl. `r-q130`], tag `book-v1.4`**)

- **Book v1.3.** Records `5,523` sealed ACE 16 captures across `200` folders in `00-book-release.md`, `A-02`, and `A-03`.
- **Evidence (`W221-Win` & `W223-Win`, `88` new `Complete` captures + `12` frozen fixtures, all in `probes/compare-set-wide.json` and `docs/work/qualified.md`):**
  - **`r-q124-getrows-ceiling` (`16` records, `1,298` calls, `0` ACCDB/MDB diffs — implemented in `v1.4.0`):** Exact x64
    `GetRows` `3035` ceiling (`cols * NumRows * 24 > uint.MaxValue`), `SafeArrayRedim` unshrunk cliff
    (`rows > 0 && (NumRows - actualRows) * cols * 24 >= 2^31`), `rows == 0` never unshrinks, and `3035` precedes
    `3021` on empty/BOF/EOF across `1..10` cols × cursors `1, 2, 4, 8` & `Options=256`.
  - **`r-q125-sql-clauses` (`14`), `r-q126-order-agg-union` (`12`), `r-q127-dao-ado-cursor` (`16`),
    `r-q128-ddl-targeted` (`16`, full kept pages), `r-q129-expr-funcs` (`14`) — ready-gated for `v1.4.1` (`M1`–`M5`):**
    Qualify parenthesized preserved-side `ON` + `WHERE` (`3072`), all 9 invalid parenthesized join trees (`3296`),
    `LEFT JOIN` NULL-extended `DELETE SPk.*` (`RecordsAffected=1`, `0` deleted), `MinEmptyText` (`""` treated as `Null`
    in both `MIN` and `MAX`), `UNION ALL` `MovePrevious` / `GetRows(N)` row-failure delivery,
    `ADODB.Recordset.Open(actionSql)` refusing `adExecuteNoRecords` (`0x800A0BB9`), `Jet OLEDB:Page Timeout = 0`
    refusal (`0x80040E21`), orphan FK DDL `3379` + deferred `MSysObjects`/`MSysACEs` rollback-counter flush, byte-identical
    DAO vs ADO `DROP CONSTRAINT` images outside `CatalogDate`, and ACE 16's `0xC0000005` crash on
    `Recordset.FindFirst("CLng = ?")` (which CalcDb refuses cleanly).
- **Proposed text (for Book v1.4 `00-book-release.md`, `II-11`, `II-12`, `A-02`, `A-03`).** Update the sealed capture
  inventory (`5,523 -> 5,690+` captures), fold the `r-q124` `GetRows` ceiling/unshrunk-array equations into `II-12`,
  fold `RC66-AD-01..07` + `AcceptedDifferenceRegistry` governance into `II-11`/`A-03`, and incorporate the `r-q125..r-q129`
  rules once `M1`–`M5` land in `v1.4.1`.

