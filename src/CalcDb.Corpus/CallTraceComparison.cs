using System.Text;
using System.Text.Json.Nodes;
using CalcDb.Evidence;
using System.Buffers.Binary;

namespace CalcDb.Corpus;

/// <summary>
/// The call-trace relation (II-15 §12; W-08/native-read, T-OBJ-02): an unchanged native question replayed against a
/// candidate implementation must give the same events in the same order — every call, its HRESULT, result value,
/// EXCEPINFO and IErrorInfo channels, enumerations and file effects. Capture-local object labels are assigned in order
/// of first appearance, so equal labels mean the same identity graph. Strict by default; each relaxation is named.
/// </summary>
/// <remarks>
/// A file a question created or changed is compared by its bytes outside ACE's clock fields when both files' bytes are
/// available — directly or reconstructed from the capture's kept <c>nativeRead</c> pages and verified against its
/// recorded SHA-256 (revision 8 task c4rv; revision 10 task 4t24; revision 11 task 6qw5; revision 12 task q3mv;
/// revision 13 task tpjw; revision 14 task t9vc, normalization <c>ace-clock-fields</c>) — and kept page-aligned
/// <c>nativeRead</c> observations are compared by the same clock-field rule; otherwise by SHA-256, as before.
/// </remarks>
public static partial class CallTraceComparison
{
    public static ComparisonRule Rule { get; } = new()
    {
        RuleId = "calls.trace",
        Revision = 14,
        Relation = Relation.IdentityGraph,
        Applicability = "An unchanged native question run against a candidate implementation, compared with the retained oracle capture of the same question key; or (revision 6, R-ORACLE-1 OR-REUSE) the same question asked of the native installation twice, fresh and after a prehistory, compared with each other.",
        RequirementIds = ["RQ-ORACLE-02", "RQ-DAO-02", "RQ-COM-01"],
        RequiredChannels = ["hresult", "result", "excepinfo", "errorinfo", "identity", "files"],
        Normalizations =
        [
            new("attempt-directory", "Each attempt works on its own copy of the inputs; the attempt directory is part of every path the question passes.",
                "Only the exact attempt directory of each capture is replaced, in both backslash and forward-slash forms (revision 9, task fgx5), in text, BSTR bytes and their length together, across arguments and results.",
                "A different file name, relative path, or slash style after the directory still differs.", ["II-15 §4 attempt-local copies"]),
            new("run-time-fields", "Times, waits, thread and process identifiers, the file identities of each attempt's own copies and the class-registration view describe the run, not the behaviour.",
                "atUtc, lastWriteUtc, startedUtc, waitedMs, threadId, processId, fileId, volumeSerial, registration, and ephemeral OS process ID digits inside suspend/kill SyncEvent.Name are not compared.",
                "Event order, kinds and all results are still compared.", ["II-15 §5"]),
            new("release-count", "IUnknown::Release returns a count COM documents for test purposes only; internal references differ by implementation.",
                "The returned count of a release event, and of an activation step's Release (\"Release N\"), is not compared (revision 4, task 2nqn: ACE's activation Release gives 2, then 0 at the next Release).",
                "A missing, extra or misplaced release still differs.", ["COM IUnknown::Release"]),
            new("module-observations", "Module lists are environment; provenance is checked separately.",
                "Module events are not compared as events.", "A candidate run that loaded the native engine (ACE's DAO, core or OLE DB provider, or system ADO: revision 5, W-09/construction-policy), or not the candidate module, is a provenance mismatch. Between two native runs (revision 6, OR-REUSE) a candidate implementation on either side, or a different set of loaded native engine module paths, is a provenance mismatch; a reused worker's modules loaded before the question are environment, not answer.", ["II-13 §15", "R-ACT-1 ACT-ADO-SCOPE", "R-ORACLE-1 OR-REUSE"]),
            new("held-identity", "An identity label means one object only while the client holds a reference to it (CapturedValue.Identity); ACE reuses a freed object's address, so its capture can give a new object an old label (r-cursor-1/seek-arguments: each new recordset's Fields is u4).",
                "Labels are renumbered per lifetime in order of first appearance: a label that appears while the program holds no bound reference to it starts a new lifetime.",
                "Two results the program holds at the same time still differ when one implementation returns the same object and the other a different one.", ["COM identity rules", "R-DAO-1 DAO-ID"]),
            new(LegacyComArrayElementsNormalization, "Worker BUG-CRB-106 upgraded Dispatch.CaptureElements to capture VT_DISPATCH (9) and VT_UNKNOWN (13) SAFEARRAY elements, making new candidate captures strictly more informative than older retained 2026-11 oracle SinkCallEvent captures that recorded only elementVt, bounds, and the legacy unsupported message (evidence/r-q2-cursor-dao/errnest-ado-recordset-event-error, evidence/r-q2-wire/events-ado-recordset, evidence/r-q64-ready-gate/dao-ado-event-sinks-and-activation-accdb, evidence/r-q2-ado-misc/ado-events-recordset-edit, evidence/r-q2-ado-misc/ado-events-recordset-batch).",
                "On matching SinkCallEvent SAFEARRAY arguments whose outer vt, elementVt (9 or 13), and bounds match exactly, when the oracle capture omitted array.elements and array.elementOrder with the exact legacy element-wise refusal and the candidate captured every element cleanly with vt == elementVt (and elementOrder absent or \"dim1-fastest\") without refusals, the extra candidate elements/elementOrder and legacy oracle unsupported marker are set aside before held-identity renumbering.",
                "All scalar, BSTR, DECIMAL, and VARIANT SAFEARRAY element comparisons, any array whose oracle capture lacks the exact legacy refusal or already includes elements/elementOrder, any outer vt/elementVt/dimensions/bounds/elementOrder mismatch, any cross-type/non-COM or refused candidate element, and every other SinkCallEvent field remain strictly compared.", ["II-15 §12", "W-01/corpus-comparison"]),
            new(GeneratedConstraintNamesNormalization, "ACE generates a random 64-bit hex suffix when SQL DDL creates an unnamed PRIMARY KEY, UNIQUE, FOREIGN KEY, or table-level CHECK constraint (Index_<8HEX>_<4HEX>_<4HEX>, Rel_<8HEX>_<4HEX>_<4HEX>, or Check_<8HEX>_<4HEX>_<4HEX>; evidence/r-q55-cat-pct/ddl-unnamed-pk-accdb, evidence/r-q86-ready-gate/ddl-fk-unique-no-pk-empty-multidrop-accdb, evidence/r-def-expr-sql/ddl-column-clauses, evidence/r-q89-ready-gate/ddl-char-fixed-and-zero-col-fk-ref-accdb-mdb, evidence/r-q106-ready-gate/ddl-check-constraints-and-syntax-accdb-mdb, evidence/r-q107-ready-gate/ddl-fk-multi-unnamed-and-notnull-accdb-mdb). Because DAO Relations and ADO OpenSchema(27/8/10) enumerate in alphabetical Name/FK_NAME/CONSTRAINT_NAME order, consecutive unnamed Rel_<GUID> items/rows also appear in random-GUID order across live runs. This is ACE's own nondeterminism, not a CalcDb difference.",
                "Within DAO _Relation ({00000089-0000-0010-8000-00AA006D2EA4}) item-loops, any maximal contiguous run of >= 2 items whose Name is a generated Rel_<8HEX>_<4HEX>_<4HEX> is canonically ordered by its full structural tuple (Table, ForeignTable, Attributes, Fields, etc., excluding Name, loop index, seq, and COM identity) before ordinal assignment. Within 2D SAFEARRAY GetRows results of ADO OpenSchema(27 adSchemaForeignKeys / 8 adSchemaKeyColumnUsage / 10 adSchemaTableConstraints), any maximal contiguous run of >= 2 distinct generated Rel_<8HEX>_<4HEX>_<4HEX> constraint groups (ordered in strictly ascending FK_NAME/CONSTRAINT_NAME order) is canonically ordered by its non-GUID column tuple before ordinal assignment. Standalone BSTR values matching the exact uppercase shape Index_<8HEX>_<4HEX>_<4HEX> (24 chars), Rel_<8HEX>_<4HEX>_<4HEX> (22 chars), or Check_<8HEX>_<4HEX>_<4HEX> (24 chars) — plus ACE's exact CHECK violation error description sentence ('One or more values are prohibited by the validation rule ''Check_<8HEX>_<4HEX>_<4HEX>'' set for ...') in excepInfo/errorInfo description fields — are then replaced per capture by first-seen ordinal (Index_<generated#N> / Rel_<generated#N> / Check_<generated#N>) in bytes, byteLength, and text together.",
                "All user-authored or named index/relation/CHECK constraint names (never reordered, and named/unnamed boundaries are never crossed), non-_Relation collections (TableDefs/Fields/Indexes/QueryDefs), non-OpenSchema(27/8/10) GetRows results, unsorted Rel_<GUID> runs, lowercase or malformed hex suffixes, names embedded inside arbitrary strings outside ACE's exact CHECK violation error description sentence, every Table/ForeignTable/Attributes/Fields/ForeignName/PK/FK/ORDINAL/UPDATE_RULE/DELETE_RULE/CHECK_CLAUSE property, and within-capture identity consistency across Database.Relations, TableDef.Indexes, and OpenSchema or between an unnamed CHECK constraint's OpenSchema name and its violation error description remain strictly compared.", ["II-15 §12", "R-CAT-1", "R-SQL-2"]),
            new(LiveClockValuesNormalization, "ACE returns live wall-clock VT_DATE values when reading DATE_CREATED/DATE_MODIFIED from ADO OpenSchema(16/20/23) (schemas 16 and 23 in evidence/r-q111-ready-gate/ado-openschema-extended-and-command-refresh-accdb-mdb 46c36f97ba.a1; schema 20 layout in evidence/r-q54-excl-ddl-ix-cmd/ado-openschema-accdb) or DAO DateCreated/LastUpdated on _TableDef/_QueryDef/Document objects in a database created or catalog-mutated during the run (evidence/r-q-fmt-sort/query-props-accdb 06338a8d15.a1), and when evaluating bare non-UNION SQL SELECT Now() or Date() projection columns (evidence/r-ado-1b/fields-meta-expressions 79b112b382.a1; evidence/r-cplx-rebuild/calc-admission 5dd6393f7b.a1). This is ACE's own live-clock nondeterminism, not a CalcDb difference.",
                "When both captures independently prove the exact live-clock slot (OpenSchema(16/20/23) DATE_CREATED/DATE_MODIFIED or DAO _TableDef/_QueryDef/Document DateCreated/LastUpdated on a database created or catalog-mutated earlier in the run, or a bare non-UNION non-shadowed SQL SELECT Now() or Date() projection column) and both succeed (hr=0x00000000) with finite modern VT_DATE values (vt == 7, OLE Automation date in [36526.0, 73051.0], and exact integer midnight for Date()) whose bits differ, bits and display are replaced with <live-clock-date> (or <live-clock-date-only> for Date()).",
                "Fixed-fixture OpenSchema/DateCreated/LastUpdated (including untouched fixtures in mixed multi-database captures, draft CreateTableDef without Append, and unnamed CreateQueryDef(\"\")), non-date columns/properties, custom properties on Field/Index/Database, UNION/INTO queries, shadowed or post-wildcard Now()/Date() aliases, reused Fields/Field handles after Recordset Close/Open, non-Now()/non-Date() date expressions (CDate(0), #2024-01-02#, etc.), fractional time components on Date(), VT_NULL/VT_BSTR/zero/out-of-range dates, field metadata (Name/Type/DefinedSize/ActualSize), and any HRESULT or error difference remain strictly compared.", ["II-15 §12", "R-ADO-1", "R-DAO-1"]),
            new(GeneratedAutonumberGuidsNormalization, "ACE generates a fresh random 128-bit GUID on each inserted row for a GUID AutoNumber column created via SQL DDL (UNIQUEIDENTIFIER/GUID DEFAULT GenGUID() or AUTOINCREMENT; evidence/r-q2-fmt-sort/ado-ddl-guid-accdb 064df3018d.a1 calls 17-21, 75-76, 107-108, 139-140), ADOX (adGUID 72 with Jet OLEDB:AutoGenerate or Autoincrement; evidence/r-q2-fmt-sort/adox-autogenerate-accdb 683bf498b2.a1 calls 36-52, 109-110), or DAO (dbGUID 15 with DefaultValue GenGUID(); note ACE refuses dbGUID + dbAutoIncrField 16 on TableDefs.Append with DAO 3001 in evidence/r-q-fmt-sort/auto-guid-random-accdb 00f1388de4.a1). This is ACE's own random-GUID nondeterminism, not a CalcDb difference.",
                "When both captures independently create/alter a table with an auto-generated GUID column (succeeding hr=0x00000000), auto-populate rows without supplying an explicit GUID literal, and read that column in a single-table non-UNION non-INTO SELECT (or direct table open) with hr=0x00000000 returning matching non-empty wire-format GUID values (strict uppercase {guid {HEX-HEX-HEX-HEX-HEX}} BSTR, strict uppercase {HEX-HEX-HEX-HEX-HEX} BSTR, or 16-byte VT_ARRAY|VT_UI1), each capture maps its observed GUIDs to capture-local 1-based ordinals in order of first appearance (preserving within-capture identity across reads and distinctness across rows).",
                "Explicitly inserted or updated literal GUIDs, failed DDL/Append statements (evidence/r-q-fmt-sort/auto-guid-random-accdb 00f1388de4.a1), tables without auto-populated GUID inserts, empty/zero GUIDs, lowercase or malformed GUID strings, cross-format (BSTR vs 16-byte array) mismatches, duplicate-GUID bugs within a capture, UNION/INTO/joined queries, shadowed aliases, reused Fields/Field handles after Recordset Close/Open, non-GUID columns, and any HRESULT or error difference remain strictly compared.", ["II-15 §12", "R-FMT-1", "R-ADO-1", "R-DAO-1"]),
            new(ClockNormalization, "ACE writes its clock into a file it creates or changes, so two ACE runs of one question give files and kept pages that differ there and nowhere else (ACE 2007: r-fmt-1/create-accdb-empty a1/a3, r-q11-ddl-closure/create-one-long, r-q13-new-file-interop/ace-created a2/a3, r-q28-schema-write-open/pair-dao-Aa-aA, dao-fields-7, dao-long30-26, r-q39-querydef-bytes/action-update-accdb, pause-open-accdb, union-accdb, sql-put-type-change-accdb; Jet 4: r-fmt-1-mdb-empty/r-cat-1-mdb-empty/r-cat-1-accdb-ext-v40, r-q30-sql-check/mdb-viol-ado-exec, r-q31-sql-check-2/mdb-*, r-q34-ddl-sweep/*-mdb-* including nn-two-cols-mdb-dao, r-q38-mdb-new-image/eng-general-full, r-q38-mdb-new-image/eng-langid-only, r-q38-mdb-new-image/ws-general-full, r-q39-querydef-bytes/delete-querydef-mdb; ACE 2010: r-fmt-1/create-accdb-calculated a1/a2; ACE 2016: r-fmt-1/create-accdb-bigint a1/a2; ACE 2019: r-fmt-1/create-accdb-datetime2 a1/a2). This is ACE's own nondeterminism, not a CalcDb difference.",
                "Revision 8 (task c4rv), revision 10 (task 4t24), revision 11 (task 6qw5), revision 12 (task q3mv), revision 13 (task tpjw), and revision 14 (task t9vc): where the SHA-256 of a file observation differs and both files' bytes are available — directly or reconstructed from the capture's kept nativeRead pages (covering the whole file directly with no base file, or overlaid onto an earlier retained file or the other side's verified full file, from an adjacent HandleEvent block or forward across only ReleaseEvents and same-file same-length same-SHA-256 FilesEvents as in r-q38-mdb-new-image/eng-general-full, eng-langid-only and ws-general-full) and verified against its recorded SHA-256 — the files are compared byte for byte outside the clock fields each file's own structure locates (AceClockFields, Jet 4 and ACE 2007/2010/2016/2019 profiles); kept page-aligned nativeRead observations are compared by the same rule from each capture's own kept pages and input. Across all five profiles, the page-0 creation DATE and live MSysObjects DateCreate and DateUpdate are set aside, and the page-0 password and 2-byte SIDs of MSysObjects.Owner and MSysACEs.SID are compared with each file's creation day and SID keystream removed. Across all five profiles (ACE 2007 dao-fields-7, r-q39-querydef-bytes/action-update-accdb, r-q45-querydef-stream-rollback/qd-put-name-accdb, r-q51-codecs-props-compact/prop-errors-accdb, r-q54-excl-ddl-ix-cmd/qd-deferred-then-ddl-accdb; Jet 4 nn-two-cols-mdb-dao, r-q39-querydef-bytes/delete-querydef-mdb, qd-put-name-mdb, prop-errors-mdb, qd-deferred-then-ddl-mdb; ACE 2010 create-accdb-calculated; ACE 2016 r-q47-bigint-expr-edges/bi-dao-createfield-addnew-accdb, bi-params-ado-cmd-accdb, bi-params-dao-querydef-accdb; ACE 2019 r-q49-dt2-draftprops/dt2-dao-createfield-addnew-accdb, dt2-params-ado-cmd-accdb), vacated MSysObjects prefix copies (including renamed or truncated copies down to DateCreate) — recognised by C, Id, ParentId, Type without Flags (which remains unmasked and compared) — are normalized; intact and truncated deleted MSysObjects rows are normalized on ACE 2007, Jet 4, ACE 2016, and ACE 2019 (pair-dao-Aa-aA, r-q39-querydef-bytes/delete-querydef-accdb, delete-querydef-mdb, r-q44-ddl-alter-types/dropcon-check-accdb-ado, dropcon-check-mdb-ado, r-q47-bigint-expr-edges/bi-select-into-accdb, r-q49-dt2-draftprops/dt2-select-into-accdb, draft-props-errors-accdb, draft-props-errors-mdb); for ACE 2007 and Jet 4, a chained long value's tick stamp (its definition's word and its first LVAL page's stamp, where they agree and are not zero, including freed data/LVAL page pairs left after DROP TABLE as in r-q54-excl-ddl-ix-cmd/drop-populated-indexed-lval-accdb and drop-populated-indexed-lval-mdb) is set aside; and for ACE 2007, Jet 4, ACE 2016, and ACE 2019, compiled query plans in MSysObjects.Lv (Type 5 rows' descriptor length and non-zero chained stamp, and compiled-plan LVAL pages identified by their 10-byte magic header as in r-q50-jk44-ddl-vis/ddl-proc-create-exec-drop-accdb, ddl-proc-create-exec-drop-mdb, r-q54-excl-ddl-ix-cmd/ado-cmd-exec-noparam-accdb, ado-cmd-exec-noparam-mdb, r-q47-bigint-expr-edges/bi-params-dao-querydef-accdb, and r-q49-dt2-draftprops/dt2-params-dao-querydef-accdb) are set aside. Each kind of field whose bytes differed is a note; refused or mismatched profiles stay strict, named in the comparison note.",
                "Any other byte (including Flags in vacated or live MSysObjects rows, uninitialized DAO trailing bytes such as r-q49-dt2-draftprops/dt2-index-keys-asc-desc-accdb page 46 offset 0x289, Lv flags/(slot, page) pointers, and compiled-plan LVAL page kind/marker/rowCount), a different list of clock fields, a different length, a cross-profile mismatch, deleted MSysObjects rows or compiled-plan LVALs on ACE 2010, chained long-value stamps on ACE 2010, ACE 2016 or ACE 2019, any unrecognized/refused profile, a non-page-aligned or non-MSysObjects/non-compiled-plan kept read difference, kept nativeRead pages separated from the observation by an InvokeEvent/CreateEvent/other non-release step or a FilesEvent whose file changed or is absent, kept nativeRead pages that do not cover the whole file when no base file verifies, and a file whose bytes are not available or do not hash to its recorded SHA-256 (compared by SHA-256, with a note) still differ.",
                ["R-FMT-1 FMT1-CREATE", "R-CAT-1 CAT-NEW", "II-04 §7.1", "II-15 §12"]),
        ],
        AcceptedDifferences =
        [
            new(AdoApartment, "Owner, 2026-11-20 (register; II-13 §18): CalcDb's ADO is apartment-threaded on top of CalcDb with correct COM apartment contracts; ACE's ADO objects aggregate the free-threaded marshaler although registered Apartment (ACT-THREAD MTA-CREATE).",
                "On an object created from an ADODB class, or obtained through one, the QueryInterface answers for the marshaling and proxy interfaces (IMarshal, IMarshal2, IAgileObject, IClientSecurity, IMultiQI, IRpcOptions, IProxyManager) in an interfaces event (revision 7), and direct activation of an ADODB class requesting one of those interfaces (plus the unbound cleanup Release when it was never used).",
                "Every other interface of the same event, every DAO object's answers and everything after the event are compared as before.", ["II-13 §18", "R-ACT-1 ACT-THREAD"]),
        ],
    };

    /// <summary>The normalization of ACE's clock fields in a file a question created or changed (revision 8).</summary>
    public const string ClockNormalization = "ace-clock-fields";

    /// <summary>The normalization accepting candidate VT_DISPATCH/VT_UNKNOWN SAFEARRAY element capture against legacy element-omitted SinkCallEvent captures (W-01/corpus-comparison).</summary>
    public const string LegacyComArrayElementsNormalization = "legacy-com-array-elements";

    /// <summary>The normalization canonicalizing ACE's random-hex unnamed constraint names (<c>Index_&lt;8HEX&gt;_&lt;4HEX&gt;_&lt;4HEX&gt;</c>, <c>Rel_&lt;8HEX&gt;_&lt;4HEX&gt;_&lt;4HEX&gt;</c>, and <c>Check_&lt;8HEX&gt;_&lt;4HEX&gt;_&lt;4HEX&gt;</c>) by capture-local first-seen ordinal.</summary>
    public const string GeneratedConstraintNamesNormalization = "generated-constraint-names";

    /// <summary>The normalization of live wall-clock <c>VT_DATE</c> call results (run-created <c>OpenSchema(16/20/23)</c> <c>DATE_CREATED</c>/<c>DATE_MODIFIED</c>, run-created DAO <c>DateCreated</c>/<c>LastUpdated</c>, and bare SQL <c>SELECT Now()</c>/<c>Date()</c> columns).</summary>
    public const string LiveClockValuesNormalization = "live-clock-values";

    /// <summary>The normalization canonicalizing random freshly generated AutoNumber GUID values (<c>{guid {HEX...}}</c> / <c>{HEX...}</c> BSTR or 16-byte <c>VT_ARRAY|VT_UI1</c>) by capture-local first-seen ordinal while preserving within-capture GUID identity.</summary>
    public const string GeneratedAutonumberGuidsNormalization = "generated-autonumber-guids";

    /// <summary>The SHA-256 rendering of two files equal outside ACE's clock fields.</summary>
    public const string EqualOutsideClock = "(equal outside ACE clock fields)";

    /// <summary>The normalization of database file images by 4-view structural verification (<see cref="StructuralRule"/>).</summary>
    public const string StructuralNormalization = "structural-file-image";

    /// <summary>The SHA-256 rendering of two database files equal under <see cref="NativeImageComparison"/>.</summary>
    public const string EqualStructurally = "(structurally equal)";

    /// <summary>
    /// True when <paramref name="difference"/> is a <c>calls.structural@2</c> file or handle-read difference whose
    /// candidate database image passed standalone 4-view structural verification and differed only because oracle bytes
    /// were not retained.
    /// </summary>
    public static bool IsValidStandaloneFileDifference(Difference difference) =>
        difference.Kind is "files" or "HandleEvent"
        && difference.Expected.Contains("oracle bytes not retained", StringComparison.Ordinal)
        && difference.Actual.Contains("candidate-valid-standalone", StringComparison.Ordinal);

    /// <summary>
    /// True when <paramref name="difference"/> is a <c>calls.structural@2</c> file or handle-read difference produced
    /// by an <see cref="ComparisonStatus.Unresolved"/> structural comparison (for example unauthenticated encryption
    /// or an unmodelled sort order/codec).
    /// </summary>
    public static bool IsUnresolvedStructuralDifference(Difference difference) =>
        difference.Kind is "files" or "HandleEvent"
        && difference.Expected.Contains("unresolved-structural:", StringComparison.Ordinal)
        && difference.Actual.Contains("unresolved-structural:", StringComparison.Ordinal);

    /// <summary>
    /// Structural trace rule (<c>calls.structural@2</c>; II-15 §14): preserves all call-level API, value, error,
    /// and identity-graph comparisons of <see cref="Rule"/>, while judging database file-image observations
    /// (<see cref="FilesEvent"/> and mid-run <see cref="HandleEvent"/> <c>nativeRead</c>s) by
    /// <see cref="NativeImageComparison.Compare"/> across all 4 structural views instead of byte/page-SHA-256 identity.
    /// </summary>
    public static ComparisonRule StructuralRule { get; } = new()
    {
        RuleId = "calls.structural",
        Revision = 2,
        Relation = Relation.Structural,
        Applicability = "A native question run against a candidate implementation whose database file outputs and mid-run nativeRead observations may differ in physical page allocation, row placement, header counters, or compaction layout while remaining structurally equivalent across II-15 §14's 4 views.",
        RequirementIds = ["RQ-ORACLE-02", "RQ-PROD-04", "RQ-STORE-04", "RQ-DAO-02", "RQ-COM-01"],
        RequiredChannels = ["hresult", "result", "excepinfo", "errorinfo", "identity", "files"],
        Normalizations =
        [
            .. Rule.Normalizations.Where(n => n.Name != ClockNormalization),
            new(ClockNormalization,
                "ACE writes its clock and SID keystream into isolated kept page-aligned nativeRead observations (HandleEvent) even when no enclosing full database image is verifiable (e.g. r-q15-ddl-open, r-q8-header-counter).",
                "Under calls.structural@2, isolated partial page-aligned nativeRead HandleEvent observations with no enclosing verified database observation fall back to comparison outside ACE's clock fields.",
                "Isolated non-page-aligned or non-clock kept-read byte differences still differ.",
                ["II-15 §12", "II-15 §14"]),
            new(StructuralNormalization,
                "Physical page numbers, slot offsets, allocation bitmaps, header counters, and row placement can legitimately differ between equivalent database writes (II-15 §14).",
                "Database file observations (.accdb, .mdb) in FilesEvent and mid-run HandleEvent nativeRead blocks whose lengths or SHA-256 hashes differ are verified standalone and compared across all 4 structural views (catalog/schema, logical row multiset, B-tree index consistency, page allocation/opaque regions) when both full images are available directly, reconstructed from kept reads, or reused by exact verified SHA-256 within the capture; reads verified to slice a structurally matched or standalone-valid enclosing observation are normalized accordingly; when only candidate bytes are available, standalone 4-view verification runs without faking Matched and scans the full trace so later real faults are never truncated.",
                "Any schema mismatch, logical row multiset mismatch, B-tree key/RID/link fault, allocation live-page-free or unrecorded unreachable-page fault, dangling LVAL/overflow locator, header invariant violation, non-database file diff, or lock/IO error still fails.",
                ["II-15 §14", "RQ-PROD-04", "RQ-STORE-04"]),
        ],
        AcceptedDifferences = Rule.AcceptedDifferences,
    };

    /// <summary>The accepted difference of CalcDb's apartment-threaded ADO (owner, 2026-11-20).</summary>
    public const string AdoApartment = "ado-apartment";

    /// <summary>The interfaces whose answers show free-threaded marshaling or a proxy, set aside on ADO objects only.</summary>
    private static readonly HashSet<string> AdoApartmentIids = new(StringComparer.OrdinalIgnoreCase)
    {
        "{00000003-0000-0000-C000-000000000046}", // IMarshal
        "{000001CF-0000-0000-C000-000000000046}", // IMarshal2
        "{94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90}", // IAgileObject
        "{0000013D-0000-0000-C000-000000000046}", // IClientSecurity
        "{00000020-0000-0000-C000-000000000046}", // IMultiQI
        "{00000144-0000-0000-C000-000000000046}", // IRpcOptions
        "{00000008-0000-0000-C000-000000000046}", // IProxyManager
    };

    private static readonly HashSet<string> RunTimeFields = new(StringComparer.Ordinal)
    {
        "atUtc", "lastWriteUtc", "startedUtc", "waitedMs", "threadId", "processId", "fileId", "volumeSerial", "registration",
    };

    /// <summary>
    /// Modules whose presence in a candidate run means the native engine answered (II-13 §15): ACE's DAO and core, its OLE
    /// DB provider, Jet 4, and system ADO/ADOX/JRO/ADCE, which compatibility classes replace (a connectionless Recordset or
    /// Stream loads no ACE module, R-ACT-1 ACT-ADO-SCOPE; BUG-CRB-115).
    /// </summary>
    private static readonly string[] NativeEngineModules =
    [
        "ACEDAO.DLL", "ACECORE.DLL", "ACEOLEDB.DLL", "MSADO15.DLL",
        "MSADOX.DLL", "MSJET40.DLL", "MSJRO.DLL", "MSADCE.DLL",
    ];

    /// <summary>ADODB and ADOX coclass CLSIDs whose activation and bound instances carry the <see cref="AdoApartment"/> accepted difference (R-ACT-1, II-13 §18).</summary>
    private static readonly HashSet<string> AdoClassIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "{00000514-0000-0010-8000-00AA006D2EA4}", // ADODB.Connection
        "{00000535-0000-0010-8000-00AA006D2EA4}", // ADODB.Recordset
        "{00000507-0000-0010-8000-00AA006D2EA4}", // ADODB.Command
        "{0000050B-0000-0010-8000-00AA006D2EA4}", // ADODB.Parameter
        "{00000560-0000-0010-8000-00AA006D2EA4}", // ADODB.Record
        "{00000566-0000-0010-8000-00AA006D2EA4}", // ADODB.Stream
        "{00000602-0000-0010-8000-00AA006D2EA4}", // ADOX.Catalog
        "{00000609-0000-0010-8000-00AA006D2EA4}", // ADOX.Table
        "{0000061B-0000-0010-8000-00AA006D2EA4}", // ADOX.Column
        "{0000061E-0000-0010-8000-00AA006D2EA4}", // ADOX.Index
        "{00000621-0000-0010-8000-00AA006D2EA4}", // ADOX.Key
        "{00000615-0000-0010-8000-00AA006D2EA4}", // ADOX.Group
        "{00000618-0000-0010-8000-00AA006D2EA4}", // ADOX.User
    };

    /// <param name="candidateModule">The candidate implementation's module, or null when the candidate is another native run
    /// of the same question (OR-REUSE: a reused worker compared with a fresh one).</param>
    /// <param name="oracleFiles">The bytes of a file the oracle capture observed, by SHA-256 (revision 8); without it files compare by hash.</param>
    /// <param name="candidateFiles">The same for the candidate capture.</param>
    public static ComparisonRecord Compare(string caseId, string oracleId, Capture oracle, string candidateId, Capture candidate, string? candidateModule, int maxDifferences = 16,
        Func<string, byte[]?>? oracleFiles = null, Func<string, byte[]?>? candidateFiles = null) =>
        Compare(caseId, oracleId, oracle, candidateId, candidate, candidateModule, Rule, maxDifferences, oracleFiles, candidateFiles);

    /// <summary>
    /// Compare an oracle and candidate capture under an explicit <see cref="ComparisonRule"/>
    /// (<see cref="Rule"/> for <c>calls.trace@14</c> or <see cref="StructuralRule"/> for <c>calls.structural@2</c>).
    /// </summary>
    public static ComparisonRecord Compare(string caseId, string oracleId, Capture oracle, string candidateId, Capture candidate, string? candidateModule, ComparisonRule rule, int maxDifferences = 16,
        Func<string, byte[]?>? oracleFiles = null, Func<string, byte[]?>? candidateFiles = null)
    {
        bool structural;
        if (rule.RuleId == Rule.RuleId && rule.Revision == Rule.Revision)
        {
            structural = false;
        }
        else if (rule.RuleId == StructuralRule.RuleId && rule.Revision == StructuralRule.Revision)
        {
            structural = true;
        }
        else
        {
            throw new ArgumentException($"Unsupported comparison rule '{rule.Key}'. Supported rules: {Rule.Key}, {StructuralRule.Key}.", nameof(rule));
        }

        ComparisonRecord Result(ComparisonStatus status, List<Difference> differences, bool truncated = false, params string[] notes) => new()
        {
            CaseId = caseId,
            OracleCapture = oracleId,
            CandidateCapture = candidateId,
            Rule = rule.Key,
            Status = status,
            FirstDifference = differences.FirstOrDefault(),
            Differences = differences,
            DifferencesTruncated = truncated,
            Notes = notes,
        };
        if (oracle.CaptureErrors.Count > 0 || candidate.CaptureErrors.Count > 0)
        {
            return Result(ComparisonStatus.EvidenceIncomplete, [], false, [.. oracle.CaptureErrors.Select(e => "oracle: " + e), .. candidate.CaptureErrors.Select(e => "candidate: " + e)]);
        }
        var differences = new List<Difference>();
        differences.AddRange(candidateModule is null ? NativeProvenance(oracle, candidate) : Provenance(candidate, candidateModule));
        CaptureEvent[] expected = oracle.Events.Where(e => e is not ModulesEvent).ToArray();
        CaptureEvent[] actual = candidate.Events.Where(e => e is not ModulesEvent).ToArray();
        // Accepted differences describe CalcDb against ACE; two native runs (OR-REUSE) have none.
        var accepted = new List<string>();
        if (candidateModule is not null)
        {
            SetAsideAdoApartmentActivations(ref expected, ref actual, accepted);
        }
        var normalized = new List<string>();
        JsonNode[] expectedRaw = [.. expected.Select(e => Normalized(e, oracle.Environment.AttemptDirectory))];
        JsonNode[] actualRaw = [.. actual.Select(e => Normalized(e, candidate.Environment.AttemptDirectory))];
        NormalizeLegacyComArrayElements(expected, actual, expectedRaw, actualRaw, normalized);
        CanonicalizeGeneratedConstraintNames(expected, actual, expectedRaw, actualRaw, normalized);
        NormalizeLiveClockValues(expected, actual, expectedRaw, actualRaw, oracle.Environment.AttemptDirectory, candidate.Environment.AttemptDirectory, normalized);
        CanonicalizeGeneratedAutonumberGuids(expected, actual, expectedRaw, actualRaw, oracle.Environment.AttemptDirectory, candidate.Environment.AttemptDirectory, normalized);
        JsonNode[] expectedNodes = HeldIdentities(expectedRaw);
        JsonNode[] actualNodes = HeldIdentities(actualRaw);
        bool truncated = false;
        bool[] adoInterfaceEvents = candidateModule is null ? [] : FindAdoInterfaceEvents(expected);
        var blockFiles = new Dictionary<string, VerifiedFilePair>(StringComparer.OrdinalIgnoreCase);
        bool anyUnresolvedStructural = false;
        int minLen = Math.Min(expected.Length, actual.Length);
        if (!structural)
        {
            for (int i = 0; i < minLen; i++)
            {
                if (expected[i] is not HandleEvent || actual[i] is not HandleEvent)
                {
                    blockFiles.Clear();
                }
                if (expected[i] is InterfacesEvent && i < adoInterfaceEvents.Length && adoInterfaceEvents[i])
                {
                    SetAsideAdoApartment(expectedNodes[i], actualNodes[i], $"{expected[i].ProgramPath}", accepted);
                }
                if (expected[i] is FilesEvent && actual[i] is FilesEvent)
                {
                    CompareFileBytes(expected, actual, i, expectedNodes[i], actualNodes[i], oracleFiles, candidateFiles, blockFiles, normalized);
                }
                else if (expected[i] is HandleEvent eh && actual[i] is HandleEvent ah)
                {
                    CompareKeptRead(expected, actual, i, eh, ah, expectedNodes[i], actualNodes[i], oracleFiles, candidateFiles, blockFiles, normalized);
                }
            }
        }
        else
        {
            var reconstructedOracleBySha = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            var reconstructedCandidateBySha = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < minLen;)
            {
                if (expected[i] is InterfacesEvent && i < adoInterfaceEvents.Length && adoInterfaceEvents[i])
                {
                    SetAsideAdoApartment(expectedNodes[i], actualNodes[i], $"{expected[i].ProgramPath}", accepted);
                    i++;
                    continue;
                }
                if (!IsObservationBlockStart(expected[i], actual[i]))
                {
                    i++;
                    continue;
                }

                int subStart = i;
                int subEnd = FindObservationSubBlockEnd(expected, actual, subStart, minLen);
                blockFiles.Clear();
                var blockStructural = new Dictionary<string, StructuralBlockVerdict>(StringComparer.OrdinalIgnoreCase);

                // Phase 1: compare FilesEvents in the sub-block first so HandleEvents in the same observation point
                // (whether recorded before or after FilesEvent) can verify against the enclosing structural verdict.
                for (int k = subStart; k <= subEnd; k++)
                {
                    if (expected[k] is FilesEvent && actual[k] is FilesEvent)
                    {
                        if (CompareFileBytesStructural(
                            expected,
                            actual,
                            k,
                            expectedNodes[k],
                            actualNodes[k],
                            oracleFiles,
                            candidateFiles,
                            oracle.Environment.AttemptDirectory,
                            candidate.Environment.AttemptDirectory,
                            reconstructedOracleBySha,
                            reconstructedCandidateBySha,
                            blockFiles,
                            blockStructural,
                            normalized))
                        {
                            anyUnresolvedStructural = true;
                        }
                    }
                }

                // Phase 2: compare read-only HandleEvents in the sub-block structurally (or fall back to clock-field slice comparison).
                for (int k = subStart; k <= subEnd; k++)
                {
                    if (expected[k] is HandleEvent eh && actual[k] is HandleEvent ah)
                    {
                        CompareKeptReadStructural(
                            expected,
                            actual,
                            subStart,
                            subEnd,
                            k,
                            eh,
                            ah,
                            expectedNodes[k],
                            actualNodes[k],
                            oracleFiles,
                            candidateFiles,
                            oracle.Environment.AttemptDirectory,
                            candidate.Environment.AttemptDirectory,
                            reconstructedOracleBySha,
                            reconstructedCandidateBySha,
                            blockFiles,
                            blockStructural,
                            normalized,
                            ref anyUnresolvedStructural);
                    }
                }

                i = subEnd + 1;
            }
        }
        bool IsSoftStructural(Difference d) =>
            structural && (IsValidStandaloneFileDifference(d) || IsUnresolvedStructuralDifference(d));
        bool anyDefiniteMismatch = differences.Any(d => !IsSoftStructural(d));
        for (int i = 0; i < Math.Max(expected.Length, actual.Length); i++)
        {
            if (differences.Count >= maxDifferences && (!structural || anyDefiniteMismatch))
            {
                truncated = true;
                break;
            }
            if (i >= expected.Length || i >= actual.Length)
            {
                CaptureEvent present = i < expected.Length ? expected[i] : actual[i];
                var countDiff = new Difference($"event {i} ({present.ProgramPath})", i < expected.Length ? Render(expected[i]) : "(none)", i < actual.Length ? Render(actual[i]) : "(none)", "event-count");
                anyDefiniteMismatch = true;
                if (differences.Count < maxDifferences)
                {
                    differences.Add(countDiff);
                }
                else
                {
                    if (maxDifferences > 0)
                    {
                        differences.Add(countDiff);
                    }
                    truncated = true;
                    break;
                }
                continue;
            }
            if (FirstDifference(expectedNodes[i], actualNodes[i], "$") is { } path)
            {
                var diff = new Difference($"{expected[i].ProgramPath} {path.Path}", path.Expected, path.Actual, KindOf(expected[i]));
                bool isSoft = IsSoftStructural(diff);
                if (!isSoft)
                {
                    anyDefiniteMismatch = true;
                }
                if (differences.Count < maxDifferences || (maxDifferences > 0 && isSoft && !anyDefiniteMismatch))
                {
                    differences.Add(diff);
                }
                else
                {
                    if (maxDifferences > 0 && !isSoft)
                    {
                        differences.Add(diff);
                    }
                    truncated = true;
                    break;
                }
                if (isSoft
                    && expectedNodes[i]["files"] is JsonArray ea && actualNodes[i]["files"] is JsonArray aa)
                {
                    // Ensure a secondary non-soft file difference (either on another files[f] entry or on a
                    // non-sha256 field such as attributes/error on the same files[f] entry) is never hidden behind a
                    // valid-standalone or unresolved-structural diff.
                    bool stopExtra = false;
                    for (int f = 0; f < Math.Max(ea.Count, aa.Count) && !stopExtra; f++)
                    {
                        string entryPath = $"$.files[{f}]";
                        if (entryPath == path.Path || path.Path.StartsWith(entryPath + ".", StringComparison.Ordinal))
                        {
                            if (f < ea.Count && f < aa.Count && ea[f] is JsonObject eo && aa[f] is JsonObject ao)
                            {
                                foreach (string key in eo.Select(p => p.Key).Union(ao.Select(p => p.Key)))
                                {
                                    if (key == "sha256")
                                    {
                                        continue;
                                    }
                                    if (FirstDifference(eo[key], ao[key], entryPath + "." + key) is { } sibling)
                                    {
                                        var siblingDiff = new Difference($"{expected[i].ProgramPath} {sibling.Path}", sibling.Expected, sibling.Actual, KindOf(expected[i]));
                                        if (!IsSoftStructural(siblingDiff))
                                        {
                                            anyDefiniteMismatch = true;
                                            if (differences.Count < maxDifferences)
                                            {
                                                differences.Add(siblingDiff);
                                            }
                                            else
                                            {
                                                if (maxDifferences > 0)
                                                {
                                                    differences.Add(siblingDiff);
                                                }
                                                truncated = true;
                                                stopExtra = true;
                                                break;
                                            }
                                        }
                                    }
                                }
                            }
                            continue;
                        }
                        if (FirstDifference(f < ea.Count ? ea[f] : null, f < aa.Count ? aa[f] : null, entryPath) is { } extra)
                        {
                            var extraDiff = new Difference($"{expected[i].ProgramPath} {extra.Path}", extra.Expected, extra.Actual, KindOf(expected[i]));
                            if (!IsSoftStructural(extraDiff))
                            {
                                anyDefiniteMismatch = true;
                                if (differences.Count < maxDifferences)
                                {
                                    differences.Add(extraDiff);
                                }
                                else
                                {
                                    if (maxDifferences > 0)
                                    {
                                        differences.Add(extraDiff);
                                    }
                                    truncated = true;
                                    break;
                                }
                            }
                            else if (IsUnresolvedStructuralDifference(extraDiff) && !anyDefiniteMismatch && maxDifferences > 0)
                            {
                                differences.Add(extraDiff);
                            }
                        }
                    }
                }
            }
        }
        if (!anyDefiniteMismatch && anyUnresolvedStructural && differences.Count > 1 && !IsUnresolvedStructuralDifference(differences[0]))
        {
            int unresolvedIdx = differences.FindIndex(IsUnresolvedStructuralDifference);
            if (unresolvedIdx > 0)
            {
                Difference firstUnresolved = differences[unresolvedIdx];
                differences.RemoveAt(unresolvedIdx);
                differences.Insert(0, firstUnresolved);
            }
        }
        ComparisonStatus status = anyDefiniteMismatch ? ComparisonStatus.Mismatched
            : anyUnresolvedStructural ? ComparisonStatus.Unresolved
            : differences.Count > 0 ? ComparisonStatus.Mismatched
            : accepted.Count > 0 ? ComparisonStatus.AcceptedDifference
            : ComparisonStatus.Matched;
        return Result(status, differences, truncated, [.. accepted, .. normalized]);
    }

    private sealed class VerifiedFilePair(byte[] expected, byte[] actual)
    {
        public byte[] Expected { get; } = expected;
        public byte[] Actual { get; } = actual;
        public bool MapsComputed { get; set; }
        public ClockFieldMap? ExpectedMap { get; set; }
        public ClockFieldMap? ActualMap { get; set; }
    }

    private readonly record struct VerifiedReadSlice(long Offset, byte[] Bytes);

    private enum ReadReconstructionOutcome
    {
        NoReads,
        IncompleteCoverage,
        ShaMismatch,
        Reconstructed,
    }

    /// <summary>
    /// Normalization <see cref="ClockNormalization"/>: each pair of observations of one file whose SHA-256 and nothing else
    /// differs is compared by its bytes outside ACE's clock fields (<see cref="FileImageComparison"/>). Where a side's whole
    /// file was not retained, it may be reconstructed from the capture's kept <c>nativeRead</c> slices for the same file
    /// and observation point (an adjacent <see cref="HandleEvent"/> block, or forward across only <see cref="ReleaseEvent"/>s
    /// and intervening <see cref="FilesEvent"/>s recording the exact same path, length and SHA-256) — assembled directly when
    /// the slices cover the entire file, or overlaid onto an earlier retained observation of the same file or the other side's
    /// verified full file — accepted only when the reconstructed bytes hash to the exact recorded SHA-256 (revision 10, task
    /// 4t24; revision 12, task q3mv). Equal outside clock fields, both hashes read <see cref="EqualOutsideClock"/> and each
    /// kind of clock field that differed is a note; otherwise each hash carries the first byte that differs outside them. Page
    /// hashes give way to the byte comparison.
    /// </summary>
    private static void CompareFileBytes(CaptureEvent[] expectedEvents, CaptureEvent[] actualEvents, int eventIndex,
        JsonNode expected, JsonNode actual, Func<string, byte[]?>? oracleFiles, Func<string, byte[]?>? candidateFiles,
        Dictionary<string, VerifiedFilePair> blockFiles, List<string> notes)
    {
        if (expected["files"] is not JsonArray e || actual["files"] is not JsonArray a)
        {
            return;
        }
        string at = $"{expectedEvents[eventIndex].ProgramPath}";
        for (int i = 0; i < Math.Min(e.Count, a.Count); i++)
        {
            if (e[i] is not JsonObject x || a[i] is not JsonObject y
                || x["relativePath"]?.ToJsonString() != y["relativePath"]?.ToJsonString()
                || x["length"]?.ToJsonString() != y["length"]?.ToJsonString()
                || x["relativePath"]?.GetValue<string>() is not { } relPath
                || x["length"]?.GetValue<long>() is not { } length
                || x["sha256"]?.GetValue<string>() is not { } xs || y["sha256"]?.GetValue<string>() is not { } ys
                || string.Equals(xs, ys, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            string label = $"{ClockNormalization} {at} files[{i}] {relPath}";
            byte[]? xb = Verified(oracleFiles, xs), yb = Verified(candidateFiles, ys);
            ReadReconstructionOutcome xOutcome = xb is null ? ReadReconstructionOutcome.NoReads : ReadReconstructionOutcome.Reconstructed;
            ReadReconstructionOutcome yOutcome = yb is null ? ReadReconstructionOutcome.NoReads : ReadReconstructionOutcome.Reconstructed;
            if (xb is null)
            {
                xb = ReconstructFromReads(expectedEvents, eventIndex, relPath, length, xs, oracleFiles, otherFullFile: null, out xOutcome);
            }
            if (yb is null)
            {
                yb = ReconstructFromReads(actualEvents, eventIndex, relPath, length, ys, candidateFiles, otherFullFile: null, out yOutcome);
            }
            if (xb is null && yb is not null && xOutcome == ReadReconstructionOutcome.IncompleteCoverage)
            {
                xb = ReconstructFromReads(expectedEvents, eventIndex, relPath, length, xs, oracleFiles, otherFullFile: yb, out xOutcome);
            }
            if (yb is null && xb is not null && yOutcome == ReadReconstructionOutcome.IncompleteCoverage)
            {
                yb = ReconstructFromReads(actualEvents, eventIndex, relPath, length, ys, candidateFiles, otherFullFile: xb, out yOutcome);
            }
            if (xb is null || yb is null)
            {
                bool bothMissing = xb is null && yb is null;
                string missing = bothMissing ? "expected and actual" : xb is null ? "expected" : "actual";
                string? detail = DescribeReconstructionFailure(
                    xb is null ? xOutcome : ReadReconstructionOutcome.Reconstructed,
                    yb is null ? yOutcome : ReadReconstructionOutcome.Reconstructed,
                    bothMissing);
                notes.Add(detail is null
                    ? $"{label}: the bytes of the {missing} file are not available; compared by SHA-256"
                    : $"{label}: the bytes of the {missing} file are not available; compared by SHA-256 ({detail})");
                continue;
            }
            blockFiles[relPath] = new VerifiedFilePair(xb, yb);
            FileImageVerdict verdict = FileImageComparison.Compare(xb, yb);
            x.Remove("pageHashes");
            y.Remove("pageHashes");
            if (verdict.EqualOutsideClock)
            {
                x["sha256"] = EqualOutsideClock;
                y["sha256"] = EqualOutsideClock;
                notes.AddRange(verdict.Notes.Select(n => $"{label}: {n}"));
            }
            else
            {
                x["sha256"] = $"{xs}; at {verdict.Difference}: {verdict.Expected}";
                y["sha256"] = $"{ys}; at {verdict.Difference}: {verdict.Actual}";
                notes.AddRange(verdict.Notes.Select(n => $"{label}: {n}"));
            }
        }
    }

    private enum StructuralBlockKind
    {
        Matched,
        Unresolved,
        Fault,
        CandidateValidStandalone,
        CandidateUnresolvedStandalone,
    }

    private sealed record StructuralBlockVerdict(
        StructuralBlockKind Kind,
        byte[]? ExpectedBytes,
        byte[]? ActualBytes,
        long? ExpectedLength,
        bool EmittedFilesEventDiff,
        int FilesEventIndex = -1,
        string? FaultSummary = null);

    private static bool IsDatabasePath(string relativePath) =>
        relativePath.EndsWith(".accdb", StringComparison.OrdinalIgnoreCase)
        || relativePath.EndsWith(".mdb", StringComparison.OrdinalIgnoreCase);

    private static bool IsReadOnlyHandleOp(string op) =>
        op is "open" or "read" or "close";

    private static bool IsObservationBlockStart(CaptureEvent expected, CaptureEvent actual) =>
        (expected is FilesEvent && actual is FilesEvent)
        || (expected is HandleEvent eh && actual is HandleEvent ah && IsReadOnlyHandleOp(eh.Op) && IsReadOnlyHandleOp(ah.Op));

    private static int FindObservationSubBlockEnd(CaptureEvent[] expected, CaptureEvent[] actual, int start, int limit)
    {
        var seenExpectedDb = new Dictionary<string, (long? Length, string? Sha256)>(StringComparer.OrdinalIgnoreCase);
        var seenActualDb = new Dictionary<string, (long? Length, string? Sha256)>(StringComparer.OrdinalIgnoreCase);
        bool seenHandleEvent = false;
        int end = start;
        for (int j = start; j < limit; j++)
        {
            if (expected[j] is FilesEvent fe && actual[j] is FilesEvent fa)
            {
                if (j > start && (HasDatabaseStateChanged(fe, seenExpectedDb) || HasDatabaseStateChanged(fa, seenActualDb)))
                {
                    break;
                }
                RecordDatabaseStates(fe, seenExpectedDb);
                RecordDatabaseStates(fa, seenActualDb);
                end = j;
                continue;
            }
            if (expected[j] is HandleEvent eh && actual[j] is HandleEvent ah && IsReadOnlyHandleOp(eh.Op) && IsReadOnlyHandleOp(ah.Op))
            {
                seenHandleEvent = true;
                end = j;
                continue;
            }
            if (expected[j] is ReleaseEvent && actual[j] is ReleaseEvent)
            {
                // Preserve FilesEvent -> ReleaseEvent -> FilesEvent -> HandleEvent (r-q38), but never merge a
                // pre-release HandleEvent with a post-release FilesEvent/HandleEvent.
                if (seenHandleEvent)
                {
                    break;
                }
                end = j;
                continue;
            }
            break;
        }
        return end;
    }

    private static bool HasDatabaseStateChanged(FilesEvent fe, Dictionary<string, (long? Length, string? Sha256)> seen)
    {
        if (seen.Count == 0)
        {
            return false;
        }
        foreach (FileObservation obs in fe.Files)
        {
            if (!IsDatabasePath(obs.RelativePath))
            {
                continue;
            }
            if (seen.TryGetValue(obs.RelativePath, out (long? Length, string? Sha256) prev)
                && (prev.Length != obs.Length || !string.Equals(prev.Sha256, obs.Sha256, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }
        return false;
    }

    private static void RecordDatabaseStates(FilesEvent fe, Dictionary<string, (long? Length, string? Sha256)> seen)
    {
        foreach (FileObservation obs in fe.Files)
        {
            if (IsDatabasePath(obs.RelativePath))
            {
                seen[obs.RelativePath] = (obs.Length, obs.Sha256);
            }
        }
    }

    private static byte[]? ResolveStructuralFileBytes(
        CaptureEvent[] events,
        int eventIndex,
        string relPath,
        long length,
        string sha256,
        Func<string, byte[]?>? filesResolver,
        Dictionary<string, byte[]> verifiedBySha,
        out ReadReconstructionOutcome outcome)
    {
        if (Verified(filesResolver, sha256) is { } direct)
        {
            verifiedBySha[sha256] = direct;
            outcome = ReadReconstructionOutcome.Reconstructed;
            return direct;
        }
        if (verifiedBySha.TryGetValue(sha256, out byte[]? cached) && cached.Length == length)
        {
            outcome = ReadReconstructionOutcome.Reconstructed;
            return cached;
        }
        byte[]? reconstructed = ReconstructFromReads(events, eventIndex, relPath, length, sha256, filesResolver, otherFullFile: null, out outcome);
        if (reconstructed is not null)
        {
            verifiedBySha[sha256] = reconstructed;
            return reconstructed;
        }
        // Fallback: if any full-file offset-0 nativeRead anywhere in the capture recorded exact bytes hashing to sha256,
        // SHA-256 verification guarantees byte-exact identity (e.g., multi-database tests like r-q61-ready-gate where an
        // unchanged earlier database appears in later FilesEvents without repeating nativeRead).
        for (int k = 0; k < events.Length; k++)
        {
            if (events[k] is HandleEvent h && h.Op == "read" && h.Success
                && h.Offset == 0 && h.BytesRead == length
                && h.Bytes is not null && h.BytesSha256 is not null
                && string.Equals(h.BytesSha256, sha256, StringComparison.OrdinalIgnoreCase)
                && VerifiedHex(h.Bytes, sha256, (int)length) is { } exact)
            {
                verifiedBySha[sha256] = exact;
                outcome = ReadReconstructionOutcome.Reconstructed;
                return exact;
            }
        }
        return null;
    }

    /// <summary>
    /// File comparison for <see cref="StructuralRule"/> (<c>calls.structural@2</c>): compares database files
    /// (<c>.accdb</c>, <c>.mdb</c>) whose lengths or SHA-256 hashes differ using <see cref="NativeImageComparison.Compare"/>.
    /// Returns true if any file comparison was <see cref="ComparisonStatus.Unresolved"/>.
    /// </summary>
    private static bool CompareFileBytesStructural(
        CaptureEvent[] expectedEvents,
        CaptureEvent[] actualEvents,
        int eventIndex,
        JsonNode expected,
        JsonNode actual,
        Func<string, byte[]?>? oracleFiles,
        Func<string, byte[]?>? candidateFiles,
        string? oracleAttemptDirectory,
        string? candidateAttemptDirectory,
        Dictionary<string, byte[]> reconstructedOracleBySha,
        Dictionary<string, byte[]> reconstructedCandidateBySha,
        Dictionary<string, VerifiedFilePair> blockFiles,
        Dictionary<string, StructuralBlockVerdict> blockStructural,
        List<string> notes)
    {
        if (expected["files"] is not JsonArray e || actual["files"] is not JsonArray a)
        {
            return false;
        }
        bool anyUnresolved = false;
        string at = $"{expectedEvents[eventIndex].ProgramPath}";
        for (int i = 0; i < Math.Min(e.Count, a.Count); i++)
        {
            if (e[i] is not JsonObject x || a[i] is not JsonObject y
                || x["relativePath"]?.ToJsonString() != y["relativePath"]?.ToJsonString()
                || x["relativePath"]?.GetValue<string>() is not { } relPath
                || x["length"]?.GetValue<long>() is not { } xLength
                || y["length"]?.GetValue<long>() is not { } yLength
                || x["sha256"]?.GetValue<string>() is not { } xs
                || y["sha256"]?.GetValue<string>() is not { } ys)
            {
                continue;
            }
            if (xLength == yLength && string.Equals(xs, ys, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (!IsDatabasePath(relPath))
            {
                continue;
            }
            string label = $"{StructuralNormalization} {at} files[{i}] {relPath}";
            byte[]? xb = ResolveStructuralFileBytes(expectedEvents, eventIndex, relPath, xLength, xs, oracleFiles, reconstructedOracleBySha, out ReadReconstructionOutcome xOutcome);
            byte[]? yb = ResolveStructuralFileBytes(actualEvents, eventIndex, relPath, yLength, ys, candidateFiles, reconstructedCandidateBySha, out ReadReconstructionOutcome yOutcome);
            if (xLength == yLength && xb is null && yb is not null && xOutcome == ReadReconstructionOutcome.IncompleteCoverage)
            {
                xb = ReconstructFromReads(expectedEvents, eventIndex, relPath, xLength, xs, oracleFiles, otherFullFile: yb, out xOutcome);
                if (xb is not null)
                {
                    reconstructedOracleBySha[xs] = xb;
                }
            }
            if (xLength == yLength && yb is null && xb is not null && yOutcome == ReadReconstructionOutcome.IncompleteCoverage)
            {
                yb = ReconstructFromReads(actualEvents, eventIndex, relPath, yLength, ys, candidateFiles, otherFullFile: xb, out yOutcome);
                if (yb is not null)
                {
                    reconstructedCandidateBySha[ys] = yb;
                }
            }
            if (xb is null && yb is not null)
            {
                // Oracle bytes were not retained (or could not be reconstructed), so we cannot claim structural parity;
                // still verify the candidate image standalone so structural faults are surfaced separately from missing oracle bytes.
                string? detail = DescribeReconstructionFailure(xOutcome, ReadReconstructionOutcome.Reconstructed, bothMissing: false);
                bool candidateOpen = HasCompanionLockFile(a, relPath);
                IReadOnlyList<string> tracePasswords = ExtractTracePasswords(actualEvents, expectedEvents, eventIndex);
                NativeImageReport standalone = NativeImageInspector.VerifyStandalone(
                    yb,
                    options: new NativeImageInspectionOptions(AllowDeferredGlobalFreeOnOpenDatabase: candidateOpen, Passwords: tracePasswords));
                x.Remove("pageHashes");
                y.Remove("pageHashes");
                if (xLength != yLength)
                {
                    x["length"] = "(structural-compare)";
                    y["length"] = "(structural-compare)";
                }
                x["sha256"] = $"oracle bytes not retained; {xs}";
                if (standalone.Faults.FirstOrDefault() is { } ff)
                {
                    string summary = $"{ff.Code} at {ff.Path}: {ff.Message}";
                    blockStructural[relPath] = new StructuralBlockVerdict(StructuralBlockKind.Fault, null, yb, xLength, EmittedFilesEventDiff: true, FilesEventIndex: eventIndex, FaultSummary: summary);
                    y["sha256"] = $"candidate-structural-fault: {summary}; {ys}";
                    notes.AddRange(standalone.Findings.Take(8).Select(f => $"{label}: candidate-standalone {f.View}/{f.Code} at {f.Path}: {f.Message}"));
                }
                else if (standalone.Findings.Count > 0)
                {
                    StructuralFinding uf = standalone.Findings[0];
                    string summary = $"{uf.Code} at {uf.Path}: {uf.Message}";
                    blockStructural[relPath] = new StructuralBlockVerdict(StructuralBlockKind.CandidateUnresolvedStandalone, null, yb, xLength, EmittedFilesEventDiff: true, FilesEventIndex: eventIndex, FaultSummary: summary);
                    y["sha256"] = $"candidate-unresolved-standalone: {summary}; oracle bytes not retained; {ys}";
                    notes.AddRange(standalone.Findings.Take(8).Select(f => $"{label}: candidate-standalone [{f.Severity}] {f.View}/{f.Code} at {f.Path}: {f.Message}"));
                }
                else
                {
                    blockStructural[relPath] = new StructuralBlockVerdict(StructuralBlockKind.CandidateValidStandalone, null, yb, xLength, EmittedFilesEventDiff: true, FilesEventIndex: eventIndex);
                    y["sha256"] = $"candidate-valid-standalone; oracle bytes not retained; {ys}";
                    notes.Add(detail is null
                        ? $"{label}: candidate-valid-standalone; oracle bytes not retained"
                        : $"{label}: candidate-valid-standalone; oracle bytes not retained ({detail})");
                    foreach (string n in standalone.Notes)
                    {
                        notes.Add($"{label}: candidate-standalone {n}");
                    }
                }
                continue;
            }
            if (xb is null || yb is null)
            {
                bool bothMissing = xb is null && yb is null;
                string missing = bothMissing ? "expected and actual" : xb is null ? "expected" : "actual";
                string? detail = DescribeReconstructionFailure(
                    xb is null ? xOutcome : ReadReconstructionOutcome.Reconstructed,
                    yb is null ? yOutcome : ReadReconstructionOutcome.Reconstructed,
                    bothMissing);
                notes.Add(detail is null
                    ? $"{label}: the bytes of the {missing} file are not available; compared by SHA-256"
                    : $"{label}: the bytes of the {missing} file are not available; compared by SHA-256 ({detail})");
                continue;
            }

            blockFiles[relPath] = new VerifiedFilePair(xb, yb);
            bool bothOpen = HasCompanionLockFile(e, relPath) && HasCompanionLockFile(a, relPath);
            IReadOnlyList<string> pairPasswords = ExtractTracePasswords(actualEvents, expectedEvents, eventIndex);
            NativeImageVerdict verdict = NativeImageComparison.Compare(
                xb,
                yb,
                options: new NativeImageInspectionOptions(AllowDeferredGlobalFreeOnOpenDatabase: bothOpen, Passwords: pairPasswords),
                oracleAttemptDirectory: oracleAttemptDirectory,
                candidateAttemptDirectory: candidateAttemptDirectory);
            x.Remove("pageHashes");
            y.Remove("pageHashes");
            if (verdict.Matched)
            {
                blockStructural[relPath] = new StructuralBlockVerdict(StructuralBlockKind.Matched, xb, yb, xLength, EmittedFilesEventDiff: false, FilesEventIndex: eventIndex);
                if (xLength != yLength)
                {
                    x["length"] = EqualStructurally;
                    y["length"] = EqualStructurally;
                }
                x["sha256"] = EqualStructurally;
                y["sha256"] = EqualStructurally;
                notes.Add($"{label}: matched structurally ({string.Join("; ", verdict.Notes)})");
            }
            else if (verdict.Status == ComparisonStatus.Unresolved)
            {
                anyUnresolved = true;
                StructuralFinding? uf = verdict.FirstFinding;
                string summary = uf is null ? "Unresolved" : $"{uf.Code} at {uf.Path}: {uf.Message}";
                blockStructural[relPath] = new StructuralBlockVerdict(StructuralBlockKind.Unresolved, xb, yb, xLength, EmittedFilesEventDiff: true, FilesEventIndex: eventIndex, FaultSummary: summary);
                if (xLength != yLength)
                {
                    x["length"] = "(structural-compare)";
                    y["length"] = "(structural-compare)";
                }
                x["sha256"] = $"unresolved-structural: {summary}; {xs}";
                y["sha256"] = $"unresolved-structural: {summary}; {ys}";
                notes.AddRange(verdict.Findings.Select(f => $"{label}: [{f.Severity}] {f.Code} at {f.Path}: {f.Message}"));
            }
            else
            {
                StructuralFinding? ff = verdict.FirstFinding;
                string summary = ff is null ? verdict.Status.ToString() : $"{ff.Code} at {ff.Path}: {ff.Message}";
                blockStructural[relPath] = new StructuralBlockVerdict(StructuralBlockKind.Fault, xb, yb, xLength, EmittedFilesEventDiff: true, FilesEventIndex: eventIndex, FaultSummary: summary);
                if (xLength != yLength)
                {
                    x["length"] = "(structural-compare)";
                    y["length"] = "(structural-compare)";
                }
                x["sha256"] = $"structural-fault: {summary}{(ff?.Expected is not null ? $" ({ff.Expected})" : "")}; {xs}";
                y["sha256"] = $"structural-fault: {summary}{(ff?.Actual is not null ? $" ({ff.Actual})" : "")}; {ys}";
                notes.AddRange(verdict.Findings.Take(8).Select(f => $"{label}: {f.View}/{f.Code} at {f.Path}: {f.Message}"));
            }
        }
        return anyUnresolved;
    }

    /// <summary>
    /// Mid-run <see cref="HandleEvent"/> <c>nativeRead</c> comparison for <see cref="StructuralRule"/>
    /// (<c>calls.structural@2</c>):
    /// <list type="number">
    /// <item>When the enclosing observation sub-block already structurally verified <c>relPath</c> (matched,
    /// unresolved, or candidate-valid-standalone), verifies the read slices against the verified image(s) and
    /// normalizes accordingly.</item>
    /// <item>When no enclosing <see cref="FilesEvent"/> verdict exists for <c>relPath</c> and this read (or the
    /// sub-block's reads) forms a full database image on both sides, runs <see cref="NativeImageComparison.Compare"/>
    /// directly (surfacing real logical diffs as <c>structural-fault:</c>).</item>
    /// <item>Otherwise falls back to honest <see cref="ClockNormalization"/> slice comparison
    /// (<see cref="CompareKeptRead"/>).</item>
    /// </list>
    /// </summary>
    private static void CompareKeptReadStructural(
        CaptureEvent[] expectedEvents,
        CaptureEvent[] actualEvents,
        int subStart,
        int subEnd,
        int eventIndex,
        HandleEvent eh,
        HandleEvent ah,
        JsonNode expectedNode,
        JsonNode actualNode,
        Func<string, byte[]?>? oracleFiles,
        Func<string, byte[]?>? candidateFiles,
        string? oracleAttemptDirectory,
        string? candidateAttemptDirectory,
        Dictionary<string, byte[]> reconstructedOracleBySha,
        Dictionary<string, byte[]> reconstructedCandidateBySha,
        Dictionary<string, VerifiedFilePair> blockFiles,
        Dictionary<string, StructuralBlockVerdict> blockStructural,
        List<string> notes,
        ref bool anyUnresolvedStructural)
    {
        if (eh.Op != "read" || ah.Op != "read" || !eh.Success || !ah.Success
            || eh.RelativePath is not { } relPath
            || !string.Equals(relPath, ah.RelativePath, StringComparison.OrdinalIgnoreCase)
            || eh.Offset is not { } offset || offset < 0 || offset != ah.Offset
            || eh.BytesRead is not { } eLen || eLen < 0
            || ah.BytesRead is not { } aLen || aLen < 0)
        {
            return;
        }
        if (eLen == aLen
            && string.Equals(eh.BytesSha256, ah.BytesSha256, StringComparison.OrdinalIgnoreCase)
            && string.Equals(eh.Bytes, ah.Bytes, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        if (!IsDatabasePath(relPath))
        {
            return;
        }
        if (expectedNode is not JsonObject xo || actualNode is not JsonObject yo)
        {
            return;
        }

        string label = $"{StructuralNormalization} {eh.ProgramPath} read {relPath}@{offset}";

        // Case A: Enclosing observation sub-block already produced a structural verdict for relPath.
        if (blockStructural.TryGetValue(relPath, out StructuralBlockVerdict? blockVerdict))
        {
            if (blockVerdict.Kind == StructuralBlockKind.Matched
                && blockVerdict.ExpectedBytes is not null
                && blockVerdict.ActualBytes is not null
                && VerifyHandleReadMatchesImage(eh, blockVerdict.ExpectedBytes)
                && VerifyHandleReadMatchesImage(ah, blockVerdict.ActualBytes))
            {
                NormalizeHandleReadEqual(xo, yo, eLen != aLen, EqualStructurally);
                notes.Add($"{label}: covered by structurally matched observation");
                return;
            }
            if (blockVerdict.Kind == StructuralBlockKind.Unresolved
                && blockVerdict.ExpectedBytes is not null
                && blockVerdict.ActualBytes is not null
                && VerifyHandleReadMatchesImage(eh, blockVerdict.ExpectedBytes)
                && VerifyHandleReadMatchesImage(ah, blockVerdict.ActualBytes))
            {
                anyUnresolvedStructural = true;
                if (blockVerdict.EmittedFilesEventDiff && (blockVerdict.FilesEventIndex < 0 || eventIndex > blockVerdict.FilesEventIndex))
                {
                    NormalizeHandleReadEqual(xo, yo, eLen != aLen, "(covered by unresolved-structural observation)");
                }
                else
                {
                    if (eLen != aLen)
                    {
                        xo["bytesRead"] = "(structural-compare)";
                        yo["bytesRead"] = "(structural-compare)";
                    }
                    xo.Remove("bytes");
                    yo.Remove("bytes");
                    string summary = blockVerdict.FaultSummary ?? "Unresolved";
                    xo["bytesSha256"] = $"unresolved-structural: {summary}; {eh.BytesSha256 ?? "(eof)"}";
                    yo["bytesSha256"] = $"unresolved-structural: {summary}; {ah.BytesSha256 ?? "(eof)"}";
                }
                return;
            }
            if (blockVerdict.Kind == StructuralBlockKind.CandidateValidStandalone
                && blockVerdict.ActualBytes is not null
                && VerifyHandleReadMatchesImage(ah, blockVerdict.ActualBytes)
                && VerifyOracleReadBounds(eh, blockVerdict.ExpectedLength))
            {
                if (blockVerdict.EmittedFilesEventDiff)
                {
                    NormalizeHandleReadEqual(xo, yo, eLen != aLen, "(covered by candidate-valid-standalone observation)");
                    notes.Add($"{label}: covered by candidate-valid-standalone observation");
                }
                else
                {
                    if (eLen != aLen)
                    {
                        xo["bytesRead"] = "(structural-compare)";
                        yo["bytesRead"] = "(structural-compare)";
                    }
                    xo.Remove("bytes");
                    yo.Remove("bytes");
                    xo["bytesSha256"] = $"oracle bytes not retained; {eh.BytesSha256 ?? "(eof)"}";
                    yo["bytesSha256"] = $"candidate-valid-standalone; oracle bytes not retained; {ah.BytesSha256 ?? "(eof)"}";
                    notes.Add($"{label}: candidate-valid-standalone; oracle bytes not retained");
                }
                return;
            }
            if (blockVerdict.Kind == StructuralBlockKind.CandidateUnresolvedStandalone)
            {
                if (blockVerdict.FilesEventIndex >= 0 && eventIndex < blockVerdict.FilesEventIndex && blockVerdict.FaultSummary is { } unresolvedSummary)
                {
                    if (eLen != aLen)
                    {
                        xo["bytesRead"] = "(structural-compare)";
                        yo["bytesRead"] = "(structural-compare)";
                    }
                    xo.Remove("bytes");
                    yo.Remove("bytes");
                    xo["bytesSha256"] = $"oracle bytes not retained; {eh.BytesSha256 ?? "(eof)"}";
                    yo["bytesSha256"] = $"candidate-unresolved-standalone: {unresolvedSummary}; oracle bytes not retained; {ah.BytesSha256 ?? "(eof)"}";
                }
                return;
            }
            if (blockVerdict.Kind == StructuralBlockKind.Fault)
            {
                // Enclosing FilesEvent already recorded a real structural fault; never normalize away.
                // When this HandleEvent precedes the FilesEvent in the sub-block, annotate it with the fault summary
                // so FirstDifference carries the structural-fault marker rather than raw bytesSha256.
                if (blockVerdict.FilesEventIndex >= 0 && eventIndex < blockVerdict.FilesEventIndex && blockVerdict.FaultSummary is { } faultSummary)
                {
                    if (eLen != aLen)
                    {
                        xo["bytesRead"] = "(structural-compare)";
                        yo["bytesRead"] = "(structural-compare)";
                    }
                    xo.Remove("bytes");
                    yo.Remove("bytes");
                    xo["bytesSha256"] = $"structural-fault: {faultSummary}; {eh.BytesSha256 ?? "(eof)"}";
                    yo["bytesSha256"] = $"structural-fault: {faultSummary}; {ah.BytesSha256 ?? "(eof)"}";
                }
                return;
            }
        }

        // Case B: No enclosing FilesEvent verdict (or read did not match it): check whether this full-file read
        // (or the contiguous HandleEvent segment's reads) yields full database images on both sides, and verify
        // that eh and ah genuinely match those images before normalizing or caching.
        if (!blockStructural.ContainsKey(relPath)
            && TryExtractFullDatabaseImagesForBlock(expectedEvents, actualEvents, subStart, subEnd, eventIndex, eh, ah, relPath, out byte[]? ebFull, out byte[]? abFull)
            && ebFull is not null && abFull is not null
            && VerifyHandleReadMatchesImage(eh, ebFull)
            && VerifyHandleReadMatchesImage(ah, abFull))
        {
            if (offset == 0 && eLen == ebFull.Length && eh.BytesSha256 is not null)
            {
                reconstructedOracleBySha[eh.BytesSha256] = ebFull;
            }
            if (offset == 0 && aLen == abFull.Length && ah.BytesSha256 is not null)
            {
                reconstructedCandidateBySha[ah.BytesSha256] = abFull;
            }
            bool bothOpen = IsDatabaseOpenAt(expectedEvents, actualEvents, eventIndex, relPath);
            IReadOnlyList<string> passwords = ExtractTracePasswords(actualEvents, expectedEvents, eventIndex);
            NativeImageVerdict verdict = NativeImageComparison.Compare(
                ebFull,
                abFull,
                options: new NativeImageInspectionOptions(AllowDeferredGlobalFreeOnOpenDatabase: bothOpen, Passwords: passwords),
                oracleAttemptDirectory: oracleAttemptDirectory,
                candidateAttemptDirectory: candidateAttemptDirectory);
            if (verdict.Matched)
            {
                blockStructural[relPath] = new StructuralBlockVerdict(StructuralBlockKind.Matched, ebFull, abFull, ebFull.Length, EmittedFilesEventDiff: false, FilesEventIndex: eventIndex);
                NormalizeHandleReadEqual(xo, yo, eLen != aLen, EqualStructurally);
                notes.Add($"{label}: matched structurally ({string.Join("; ", verdict.Notes)})");
                return;
            }
            if (verdict.Status == ComparisonStatus.Unresolved)
            {
                anyUnresolvedStructural = true;
                StructuralFinding? uf = verdict.FirstFinding;
                string summary = uf is null ? "Unresolved" : $"{uf.Code} at {uf.Path}: {uf.Message}";
                blockStructural[relPath] = new StructuralBlockVerdict(StructuralBlockKind.Unresolved, ebFull, abFull, ebFull.Length, EmittedFilesEventDiff: true, FilesEventIndex: eventIndex, FaultSummary: summary);
                if (eLen != aLen)
                {
                    xo["bytesRead"] = "(structural-compare)";
                    yo["bytesRead"] = "(structural-compare)";
                }
                xo.Remove("bytes");
                yo.Remove("bytes");
                xo["bytesSha256"] = $"unresolved-structural: {summary}; {eh.BytesSha256}";
                yo["bytesSha256"] = $"unresolved-structural: {summary}; {ah.BytesSha256}";
                notes.AddRange(verdict.Findings.Select(f => $"{label}: [{f.Severity}] {f.Code} at {f.Path}: {f.Message}"));
                return;
            }
            StructuralFinding? ff = verdict.FirstFinding;
            string faultSummary = ff is null ? verdict.Status.ToString() : $"{ff.Code} at {ff.Path}: {ff.Message}";
            blockStructural[relPath] = new StructuralBlockVerdict(StructuralBlockKind.Fault, ebFull, abFull, ebFull.Length, EmittedFilesEventDiff: true, FilesEventIndex: eventIndex, FaultSummary: faultSummary);
            if (eLen != aLen)
            {
                xo["bytesRead"] = "(structural-compare)";
                yo["bytesRead"] = "(structural-compare)";
            }
            xo.Remove("bytes");
            yo.Remove("bytes");
            xo["bytesSha256"] = $"structural-fault: {faultSummary}{(ff?.Expected is not null ? $" ({ff.Expected})" : "")}; {eh.BytesSha256}";
            yo["bytesSha256"] = $"structural-fault: {faultSummary}{(ff?.Actual is not null ? $" ({ff.Actual})" : "")}; {ah.BytesSha256}";
            notes.AddRange(verdict.Findings.Take(8).Select(f => $"{label}: {f.View}/{f.Code} at {f.Path}: {f.Message}"));
            return;
        }

        // Case C: Truly isolated partial read (or non-matching slice) — fall back to honest clock-field slice comparison.
        CompareKeptRead(expectedEvents, actualEvents, eventIndex, eh, ah, expectedNode, actualNode, oracleFiles, candidateFiles, blockFiles, notes);
    }

    private static void NormalizeHandleReadEqual(JsonObject xo, JsonObject yo, bool lengthDiffers, string marker)
    {
        if (lengthDiffers)
        {
            xo["bytesRead"] = marker;
            yo["bytesRead"] = marker;
        }
        if (xo.ContainsKey("bytesSha256") || yo.ContainsKey("bytesSha256"))
        {
            xo["bytesSha256"] = marker;
            yo["bytesSha256"] = marker;
        }
        if (xo.ContainsKey("bytes") || yo.ContainsKey("bytes"))
        {
            xo["bytes"] = marker;
            yo["bytes"] = marker;
        }
    }

    private static bool VerifyHandleReadMatchesImage(HandleEvent h, byte[] fullImage)
    {
        if (h.Offset is not { } offset || offset < 0 || h.BytesRead is not { } len || len < 0)
        {
            return false;
        }
        if (len == 0)
        {
            return offset >= fullImage.Length && string.IsNullOrEmpty(h.Bytes);
        }
        if (offset > fullImage.Length - len)
        {
            return false;
        }
        ReadOnlySpan<byte> slice = fullImage.AsSpan((int)offset, len);
        if (h.Bytes is not null)
        {
            if (h.BytesSha256 is null || VerifiedHex(h.Bytes, h.BytesSha256, len) is not { } decoded)
            {
                return false;
            }
            return slice.SequenceEqual(decoded);
        }
        if (h.BytesSha256 is not null)
        {
            string actualSha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(slice));
            return actualSha.Equals(h.BytesSha256, StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    private static bool VerifyOracleReadBounds(HandleEvent eh, long? expectedLength)
    {
        if (eh.Offset is not { } offset || offset < 0 || eh.BytesRead is not { } len || len < 0)
        {
            return false;
        }
        if (expectedLength is long expLen)
        {
            if (len == 0)
            {
                if (offset < expLen)
                {
                    return false;
                }
            }
            else if (offset > expLen - len)
            {
                return false;
            }
        }
        if (len > 0 && eh.Bytes is not null)
        {
            return eh.BytesSha256 is not null && VerifiedHex(eh.Bytes, eh.BytesSha256, len) is not null;
        }
        return true;
    }

    private static bool TryExtractFullDatabaseImagesForBlock(
        CaptureEvent[] expectedEvents,
        CaptureEvent[] actualEvents,
        int subStart,
        int subEnd,
        int eventIndex,
        HandleEvent eh,
        HandleEvent ah,
        string relPath,
        out byte[]? expectedFull,
        out byte[]? actualFull)
    {
        const int PageSize = 4096;
        const int MinFullDatabaseBytes = 16 * PageSize;
        expectedFull = null;
        actualFull = null;

        // Fast path: single full-file read starting at offset 0 on both sides (even if lengths differ).
        if (eh.Offset == 0 && ah.Offset == 0
            && eh.BytesRead is { } eLen && eLen >= MinFullDatabaseBytes && eLen % PageSize == 0
            && ah.BytesRead is { } aLen && aLen >= MinFullDatabaseBytes && aLen % PageSize == 0
            && eh.Bytes is not null && ah.Bytes is not null
            && eh.BytesSha256 is not null && ah.BytesSha256 is not null
            && VerifiedHex(eh.Bytes, eh.BytesSha256, eLen) is { } eb
            && VerifiedHex(ah.Bytes, ah.BytesSha256, aLen) is { } ab
            && HasDatabaseHeaderSignature(eb)
            && HasDatabaseHeaderSignature(ab))
        {
            expectedFull = eb;
            actualFull = ab;
            return true;
        }

        // Multi-read assembly within the contiguous read-only HandleEvent segment containing eventIndex
        // (never crossing ReleaseEvents or FilesEvents).
        int segStart = eventIndex;
        while (segStart > subStart
            && expectedEvents[segStart - 1] is HandleEvent ePrev && IsReadOnlyHandleOp(ePrev.Op)
            && actualEvents[segStart - 1] is HandleEvent aPrev && IsReadOnlyHandleOp(aPrev.Op))
        {
            segStart--;
        }
        int segEnd = eventIndex;
        while (segEnd < subEnd
            && expectedEvents[segEnd + 1] is HandleEvent eNext && IsReadOnlyHandleOp(eNext.Op)
            && actualEvents[segEnd + 1] is HandleEvent aNext && IsReadOnlyHandleOp(aNext.Op))
        {
            segEnd++;
        }

        byte[]? eAssembled = TryAssembleContiguousBlockImage(expectedEvents, segStart, segEnd, relPath, MinFullDatabaseBytes);
        byte[]? aAssembled = TryAssembleContiguousBlockImage(actualEvents, segStart, segEnd, relPath, MinFullDatabaseBytes);
        if (eAssembled is not null && aAssembled is not null
            && HasDatabaseHeaderSignature(eAssembled)
            && HasDatabaseHeaderSignature(aAssembled))
        {
            expectedFull = eAssembled;
            actualFull = aAssembled;
            return true;
        }

        return false;
    }

    private static byte[]? TryAssembleContiguousBlockImage(
        CaptureEvent[] events,
        int segStart,
        int segEnd,
        string relPath,
        int minBytes)
    {
        const int PageSize = 4096;
        var reads = new List<VerifiedReadSlice>();
        long maxEnd = 0;
        for (int k = segStart; k <= segEnd; k++)
        {
            if (events[k] is HandleEvent h)
            {
                int prevCount = reads.Count;
                TryAddRead(reads, h, relPath);
                if (reads.Count > prevCount && reads[^1].Offset + reads[^1].Bytes.Length > maxEnd)
                {
                    maxEnd = reads[^1].Offset + reads[^1].Bytes.Length;
                }
            }
        }
        if (reads.Count < 2 || maxEnd < minBytes || maxEnd % PageSize != 0 || maxEnd > int.MaxValue)
        {
            return null;
        }
        long? lastKnownLength = LastKnownFileLength(events, segStart, relPath);
        if (lastKnownLength is long known && maxEnd < known)
        {
            return null;
        }
        if (!CoversFullFile(maxEnd, reads))
        {
            return null;
        }
        var rebuilt = new byte[maxEnd];
        var written = new bool[maxEnd];
        foreach (VerifiedReadSlice slice in reads)
        {
            if (!SliceFitsFile(slice, rebuilt.Length))
            {
                continue;
            }
            int dst = (int)slice.Offset;
            for (int b = 0; b < slice.Bytes.Length; b++)
            {
                if (written[dst + b])
                {
                    if (rebuilt[dst + b] != slice.Bytes[b])
                    {
                        // Conflicting overlapping reads within the same segment: refuse assembly rather than silently overwriting.
                        return null;
                    }
                }
                else
                {
                    rebuilt[dst + b] = slice.Bytes[b];
                    written[dst + b] = true;
                }
            }
        }
        return rebuilt;
    }

    private static long? LastKnownFileLength(CaptureEvent[] events, int beforeIndex, string relPath)
    {
        for (int k = Math.Min(beforeIndex - 1, events.Length - 1); k >= 0; k--)
        {
            if (events[k] is not FilesEvent fe)
            {
                continue;
            }
            foreach (FileObservation obs in fe.Files)
            {
                if (string.Equals(obs.RelativePath, relPath, StringComparison.OrdinalIgnoreCase))
                {
                    return obs.Length;
                }
            }
        }
        return null;
    }

    private static ReadOnlySpan<byte> CfbfHeaderMagic => [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];

    private static bool HasDatabaseHeaderSignature(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 24)
        {
            return false;
        }
        // "Standard Jet DB\0" or "Standard ACE DB\0" at offset 4, or CFBF encrypted ACCDB header at offset 0.
        return bytes.Slice(4, 16).SequenceEqual("Standard Jet DB\0"u8)
            || bytes.Slice(4, 16).SequenceEqual("Standard ACE DB\0"u8)
            || bytes.Slice(0, 8).SequenceEqual(CfbfHeaderMagic);
    }

    private static bool IsDatabaseOpenAt(CaptureEvent[] expectedEvents, CaptureEvent[] actualEvents, int eventIndex, string relPath) =>
        IsDatabaseOpenOnSide(expectedEvents, eventIndex, relPath) && IsDatabaseOpenOnSide(actualEvents, eventIndex, relPath);

    private static bool IsDatabaseOpenOnSide(CaptureEvent[] events, int eventIndex, string relPath)
    {
        string lockExtension = relPath.EndsWith(".accdb", StringComparison.OrdinalIgnoreCase)
            ? ".laccdb"
            : relPath.EndsWith(".mdb", StringComparison.OrdinalIgnoreCase)
                ? ".ldb"
                : "";
        if (lockExtension.Length == 0)
        {
            return false;
        }
        int dot = relPath.LastIndexOf('.');
        string expectedLock = ((dot >= 0 ? relPath[..dot] : relPath) + lockExtension).Replace('\\', '/');

        for (int k = Math.Min(eventIndex - 1, events.Length - 1); k >= 0; k--)
        {
            if (events[k] is ReleaseEvent)
            {
                // A COM Release may implicitly close a database; stay conservative unless a later FilesEvent confirms the lock file.
                return false;
            }
            if (events[k] is InvokeEvent inv
                && string.Equals(inv.Member, "Close", StringComparison.OrdinalIgnoreCase)
                && (inv.InvokeHresult is null || string.Equals(inv.InvokeHresult, EvidenceSlim.SOk, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }
            if (events[k] is FilesEvent fe)
            {
                bool hasDb = false;
                bool hasLock = false;
                foreach (FileObservation obs in fe.Files)
                {
                    string norm = obs.RelativePath.Replace('\\', '/');
                    if (string.Equals(norm, relPath.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase))
                    {
                        hasDb = true;
                    }
                    else if (string.Equals(norm, expectedLock, StringComparison.OrdinalIgnoreCase))
                    {
                        hasLock = true;
                    }
                }
                if (hasDb)
                {
                    return hasLock;
                }
            }
        }
        return false;
    }

    private static bool HasCompanionLockFile(JsonArray files, string databaseRelativePath)
    {
        string lockExtension = databaseRelativePath.EndsWith(".accdb", StringComparison.OrdinalIgnoreCase)
            ? ".laccdb"
            : databaseRelativePath.EndsWith(".mdb", StringComparison.OrdinalIgnoreCase)
                ? ".ldb"
                : "";
        if (lockExtension.Length == 0)
        {
            return false;
        }
        int dot = databaseRelativePath.LastIndexOf('.');
        string expectedLock = (dot >= 0 ? databaseRelativePath[..dot] : databaseRelativePath) + lockExtension;
        string expectedNormalized = expectedLock.Replace('\\', '/');
        foreach (JsonNode? item in files)
        {
            if (item is JsonObject obj && obj["relativePath"]?.GetValue<string>() is { } p
                && string.Equals(p.Replace('\\', '/'), expectedNormalized, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Extract candidate database passwords observed in one or two captures (from <c>NewPassword</c> calls,
    /// connection-string arguments/writebacks/results including <c>PWD</c>, <c>Password</c>,
    /// <c>Jet OLEDB:Database Password</c>, and <c>Jet OLEDB:New Database Password</c>, with brace- and quote-aware
    /// key/value parsing). Reused across <see cref="CallTraceComparison"/> and runner verification commands.
    /// </summary>
    public static IReadOnlyList<string> ExtractTracePasswords(Capture? primary, Capture? secondary = null)
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (primary is not null)
        {
            CollectTracePasswords(primary.Events, primary.Events.Count - 1, seen, list);
        }
        if (secondary is not null)
        {
            CollectTracePasswords(secondary.Events, secondary.Events.Count - 1, seen, list);
        }
        return list;
    }

    private static IReadOnlyList<string> ExtractTracePasswords(CaptureEvent[] primaryEvents, CaptureEvent[] secondaryEvents, int upToIndex)
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        CollectTracePasswords(primaryEvents, upToIndex, seen, list);
        CollectTracePasswords(secondaryEvents, upToIndex, seen, list);
        return list;
    }

    private static void CollectTracePasswords(IReadOnlyList<CaptureEvent> events, int upToIndex, HashSet<string> seen, List<string> list)
    {
        int limit = Math.Min(upToIndex, events.Count - 1);
        for (int i = 0; i <= limit; i++)
        {
            if (events[i] is not InvokeEvent inv)
            {
                continue;
            }
            if (inv.InvokeHresult is { } hr && !string.Equals(hr, EvidenceSlim.SOk, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (string.Equals(inv.Member, "NewPassword", StringComparison.OrdinalIgnoreCase))
            {
                // NewPassword(oldPassword, newPassword): add newPassword first, then oldPassword (so earlier snapshots in the same attempt also authenticate).
                if (inv.Args.Count >= 2 && inv.Args[1].Text is { Length: > 0 } newPwd && seen.Add(newPwd))
                {
                    list.Add(newPwd);
                }
                if (inv.Args.Count >= 1 && inv.Args[0].Text is { Length: > 0 } oldPwd && seen.Add(oldPwd))
                {
                    list.Add(oldPwd);
                }
            }
            foreach (CapturedValue arg in inv.Args)
            {
                if (arg.Text is { Length: > 0 } text)
                {
                    ExtractConnectStringPasswords(text, seen, list);
                }
            }
            if (inv.ByRefAfter is { Count: > 0 } writebacks)
            {
                foreach (ByRefWriteback wb in writebacks)
                {
                    if (wb.After.Text is { Length: > 0 } wbText)
                    {
                        ExtractConnectStringPasswords(wbText, seen, list);
                    }
                }
            }
            if (inv.Result?.Text is { Length: > 0 } resultText)
            {
                ExtractConnectStringPasswords(resultText, seen, list);
            }
        }
    }

    internal static void ExtractConnectStringPasswords(string text, HashSet<string> seen, List<string> list)
    {
        if (!text.Contains('='))
        {
            return;
        }
        int start = 0;
        bool seenEquals = false;
        bool atValueStart = false;
        char quote = '\0';
        bool inBraces = false;
        for (int i = 0; i <= text.Length; i++)
        {
            if (i < text.Length)
            {
                char ch = text[i];
                if (quote != '\0')
                {
                    if (ch == quote)
                    {
                        if (i + 1 < text.Length && text[i + 1] == quote)
                        {
                            i++;
                        }
                        else
                        {
                            quote = '\0';
                        }
                    }
                    continue;
                }
                if (inBraces)
                {
                    if (ch == '}')
                    {
                        if (i + 1 < text.Length && text[i + 1] == '}')
                        {
                            i++;
                        }
                        else
                        {
                            inBraces = false;
                        }
                    }
                    continue;
                }
                if (!seenEquals)
                {
                    if (ch == '=')
                    {
                        seenEquals = true;
                        atValueStart = true;
                        continue;
                    }
                    if (ch != ';')
                    {
                        continue;
                    }
                }
                else if (atValueStart)
                {
                    if (char.IsWhiteSpace(ch))
                    {
                        continue;
                    }
                    atValueStart = false;
                    if (ch is '\'' or '"')
                    {
                        quote = ch;
                        continue;
                    }
                    if (ch == '{')
                    {
                        inBraces = true;
                        continue;
                    }
                    if (ch != ';')
                    {
                        continue;
                    }
                }
                else if (ch != ';')
                {
                    continue;
                }
            }

            ReadOnlySpan<char> part = text.AsSpan(start, i - start);
            start = i + 1;
            seenEquals = false;
            atValueStart = false;
            quote = '\0';
            inBraces = false;
            int eq = part.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }
            ReadOnlySpan<char> key = part[..eq].Trim();
            if (key.Equals("pwd", StringComparison.OrdinalIgnoreCase)
                || key.Equals("password", StringComparison.OrdinalIgnoreCase)
                || key.Equals("jet oledb:database password", StringComparison.OrdinalIgnoreCase)
                || key.Equals("jet oledb:new database password", StringComparison.OrdinalIgnoreCase))
            {
                string value = UnwrapConnectValue(part[(eq + 1)..].Trim());
                if (value.Length > 0 && seen.Add(value))
                {
                    list.Add(value);
                }
            }
        }
    }

    private static string UnwrapConnectValue(ReadOnlySpan<char> rawVal)
    {
        if (rawVal.Length >= 2 && rawVal[0] == '\'' && rawVal[^1] == '\'')
        {
            return rawVal[1..^1].ToString().Replace("''", "'", StringComparison.Ordinal);
        }
        if (rawVal.Length >= 2 && rawVal[0] == '"' && rawVal[^1] == '"')
        {
            return rawVal[1..^1].ToString().Replace("\"\"", "\"", StringComparison.Ordinal);
        }
        if (rawVal.Length >= 2 && rawVal[0] == '{' && rawVal[^1] == '}')
        {
            return rawVal[1..^1].ToString().Replace("}}", "}", StringComparison.Ordinal);
        }
        return rawVal.ToString();
    }

    /// <summary>
    /// Normalization <see cref="ClockNormalization"/> for kept page-aligned <c>nativeRead</c> events (revision 10, task 4t24):
    /// compares the kept pages outside ACE's clock fields using the full-file maps when verified for this block, or each
    /// capture's own <see cref="PageClockContext"/> derived from its kept pages and retained input.
    /// </summary>
    private static void CompareKeptRead(CaptureEvent[] expectedEvents, CaptureEvent[] actualEvents, int eventIndex,
        HandleEvent eh, HandleEvent ah, JsonNode expectedNode, JsonNode actualNode,
        Func<string, byte[]?>? oracleFiles, Func<string, byte[]?>? candidateFiles,
        Dictionary<string, VerifiedFilePair> blockFiles, List<string> notes)
    {
        const int pageSize = 4096;
        if (eh.Op != "read" || ah.Op != "read" || !eh.Success || !ah.Success
            || eh.RelativePath is not { } relPath || !string.Equals(relPath, ah.RelativePath, StringComparison.OrdinalIgnoreCase)
            || eh.Offset is not { } offset || offset < 0 || offset != ah.Offset
            || eh.BytesRead is not { } len || len <= 0 || len != ah.BytesRead
            || offset % pageSize != 0 || len % pageSize != 0
            || eh.Bytes is null || ah.Bytes is null
            || eh.BytesSha256 is null || ah.BytesSha256 is null
            || string.Equals(eh.BytesSha256, ah.BytesSha256, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        byte[]? eb = VerifiedHex(eh.Bytes, eh.BytesSha256, len);
        byte[]? ab = VerifiedHex(ah.Bytes, ah.BytesSha256, len);
        if (eb is null || ab is null)
        {
            return;
        }
        string label = $"{ClockNormalization} {eh.ProgramPath} read {relPath}@{offset}";
        FileImageVerdict? verdict = null;
        if (blockFiles.TryGetValue(relPath, out VerifiedFilePair? pair)
            && offset + len <= pair.Expected.Length && offset + len <= pair.Actual.Length
            && pair.Expected.AsSpan((int)offset, len).SequenceEqual(eb)
            && pair.Actual.AsSpan((int)offset, len).SequenceEqual(ab))
        {
            if (!pair.MapsComputed)
            {
                pair.ExpectedMap = AceClockFields.Find(pair.Expected, out _);
                pair.ActualMap = AceClockFields.Find(pair.Actual, out _);
                pair.MapsComputed = true;
            }
            if (pair.ExpectedMap is not null && pair.ActualMap is not null)
            {
                verdict = FileImageComparison.CompareSliceFromMaps(offset, eb, ab, pair.ExpectedMap, pair.ActualMap);
            }
        }
        if (verdict is null)
        {
            PageClockContext? eCtx = BuildPageContext(expectedEvents, eventIndex, relPath, oracleFiles, out string? eRefusal);
            PageClockContext? aCtx = BuildPageContext(actualEvents, eventIndex, relPath, candidateFiles, out string? aRefusal);
            if (eCtx is null || aCtx is null)
            {
                string? eWhy = eCtx is null ? eRefusal : null;
                string? aWhy = aCtx is null ? aRefusal : null;
                if (eWhy is not null || aWhy is not null)
                {
                    notes.Add($"{label}: compared strictly ({FileImageComparison.FormatRefusal(eWhy, aWhy)})");
                }
                return;
            }
            verdict = FileImageComparison.CompareSlice(offset, eb, ab, eCtx, aCtx);
        }
        if (expectedNode is not JsonObject xo || actualNode is not JsonObject yo)
        {
            return;
        }
        if (verdict.EqualOutsideClock)
        {
            xo["bytesSha256"] = EqualOutsideClock;
            yo["bytesSha256"] = EqualOutsideClock;
            xo["bytes"] = EqualOutsideClock;
            yo["bytes"] = EqualOutsideClock;
            notes.AddRange(verdict.Notes.Select(n => $"{label}: {n}"));
        }
        else
        {
            xo["bytesSha256"] = $"{eh.BytesSha256}; at {verdict.Difference}: {verdict.Expected}";
            yo["bytesSha256"] = $"{ah.BytesSha256}; at {verdict.Difference}: {verdict.Actual}";
            notes.AddRange(verdict.Notes.Select(n => $"{label}: {n}"));
        }
    }

    private static byte[]? ReconstructFromReads(CaptureEvent[] events, int filesEventIndex, string relativePath, long length,
        string expectedSha256, Func<string, byte[]?>? filesResolver, byte[]? otherFullFile, out ReadReconstructionOutcome outcome)
    {
        outcome = ReadReconstructionOutcome.NoReads;
        if (length <= 0 || length > int.MaxValue)
        {
            return null;
        }
        List<VerifiedReadSlice> reads = ReadsForObservation(events, filesEventIndex, relativePath, length, expectedSha256);
        if (reads.Count == 0)
        {
            return null;
        }
        if (TryAssembleFullFromReads(length, reads, expectedSha256, out bool fullCoverage) is { } direct)
        {
            outcome = ReadReconstructionOutcome.Reconstructed;
            return direct;
        }
        if (fullCoverage)
        {
            outcome = ReadReconstructionOutcome.ShaMismatch;
            return null;
        }
        byte[]? earliest = EarliestRetainedFile(events, filesEventIndex, relativePath, filesResolver);
        if (earliest is not null && TryOverlayReads(earliest, length, reads, expectedSha256) is { } fromEarliest)
        {
            outcome = ReadReconstructionOutcome.Reconstructed;
            return fromEarliest;
        }
        if (otherFullFile is not null && TryOverlayReads(otherFullFile, length, reads, expectedSha256) is { } fromOther)
        {
            outcome = ReadReconstructionOutcome.Reconstructed;
            return fromOther;
        }
        outcome = ReadReconstructionOutcome.IncompleteCoverage;
        return null;
    }

    private static string? DescribeReconstructionFailure(ReadReconstructionOutcome expectedOutcome, ReadReconstructionOutcome actualOutcome, bool bothMissing)
    {
        static string? Text(ReadReconstructionOutcome o) => o switch
        {
            ReadReconstructionOutcome.IncompleteCoverage => "kept nativeRead pages do not cover the file",
            ReadReconstructionOutcome.ShaMismatch => "kept nativeRead pages do not verify against the recorded SHA-256",
            _ => null,
        };
        string? e = Text(expectedOutcome);
        string? a = Text(actualOutcome);
        return (e, a) switch
        {
            (null, null) => null,
            ({ } x, null) => bothMissing ? $"expected: {x}; actual: no kept nativeRead pages" : x,
            (null, { } y) => bothMissing ? $"expected: no kept nativeRead pages; actual: {y}" : y,
            ({ } x, { } y) when x == y => x,
            ({ } x, { } y) => $"expected: {x}; actual: {y}",
        };
    }

    private static bool SliceFitsFile(VerifiedReadSlice slice, long length) =>
        slice.Offset >= 0 && slice.Bytes.Length > 0 && slice.Bytes.Length <= length && slice.Offset <= length - slice.Bytes.Length;

    private static byte[]? TryAssembleFullFromReads(long length, List<VerifiedReadSlice> reads, string expectedSha256, out bool fullCoverage)
    {
        fullCoverage = CoversFullFile(length, reads);
        if (!fullCoverage)
        {
            return null;
        }
        var rebuilt = new byte[length];
        foreach (VerifiedReadSlice slice in reads)
        {
            if (SliceFitsFile(slice, rebuilt.Length))
            {
                Array.Copy(slice.Bytes, 0, rebuilt, slice.Offset, slice.Bytes.Length);
            }
        }
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(rebuilt)).Equals(expectedSha256, StringComparison.OrdinalIgnoreCase)
            ? rebuilt
            : null;
    }

    private static bool CoversFullFile(long length, List<VerifiedReadSlice> reads)
    {
        var spans = new List<(long Start, long End)>(reads.Count);
        foreach (VerifiedReadSlice slice in reads)
        {
            if (SliceFitsFile(slice, length))
            {
                spans.Add((slice.Offset, slice.Offset + slice.Bytes.Length));
            }
        }
        if (spans.Count == 0)
        {
            return false;
        }
        spans.Sort((a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : a.End.CompareTo(b.End));
        long covered = 0;
        foreach ((long start, long end) in spans)
        {
            if (start > covered)
            {
                return false;
            }
            if (end > covered)
            {
                covered = end;
            }
        }
        return covered == length;
    }

    private static byte[]? TryOverlayReads(byte[] baseBytes, long length, List<VerifiedReadSlice> reads, string expectedSha256)
    {
        var rebuilt = new byte[length];
        Array.Copy(baseBytes, 0, rebuilt, 0, Math.Min(baseBytes.Length, rebuilt.Length));
        foreach (VerifiedReadSlice slice in reads)
        {
            if (SliceFitsFile(slice, rebuilt.Length))
            {
                Array.Copy(slice.Bytes, 0, rebuilt, slice.Offset, slice.Bytes.Length);
            }
        }
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(rebuilt)).Equals(expectedSha256, StringComparison.OrdinalIgnoreCase)
            ? rebuilt
            : null;
    }

    private static List<VerifiedReadSlice> ReadsForObservation(CaptureEvent[] events, int filesEventIndex, string relativePath, long length, string expectedSha256)
    {
        var reads = new List<VerifiedReadSlice>();
        for (int k = filesEventIndex + 1; k < events.Length && events[k] is HandleEvent h; k++)
        {
            TryAddRead(reads, h, relativePath);
        }
        if (reads.Count > 0)
        {
            return reads;
        }
        int start = filesEventIndex - 1;
        while (start >= 0 && events[start] is HandleEvent)
        {
            start--;
        }
        for (int k = start + 1; k < filesEventIndex; k++)
        {
            TryAddRead(reads, (HandleEvent)events[k], relativePath);
        }
        if (reads.Count > 0)
        {
            return reads;
        }
        // Revision 12 (task q3mv, r-q38-mdb-new-image): a file observed after db.Close() may be followed by
        // ReleaseEvent(s) (e.g. release ws/eng) and another FilesEvent witnessing the exact same (relativePath,
        // length, sha256) before the kept nativeRead block. Stop on any other event or any differing FilesEvent.
        int pos = filesEventIndex + 1;
        while (pos < events.Length)
        {
            if (events[pos] is ReleaseEvent)
            {
                pos++;
                continue;
            }
            if (events[pos] is FilesEvent fe && MatchesObservation(fe, relativePath, length, expectedSha256))
            {
                pos++;
                continue;
            }
            break;
        }
        for (int k = pos; k < events.Length && events[k] is HandleEvent h; k++)
        {
            TryAddRead(reads, h, relativePath);
        }
        return reads;
    }

    private static bool MatchesObservation(FilesEvent fe, string relativePath, long length, string expectedSha256)
    {
        foreach (FileObservation obs in fe.Files)
        {
            if (string.Equals(obs.RelativePath, relativePath, StringComparison.OrdinalIgnoreCase))
            {
                return obs.Length == length
                    && obs.Sha256 is { } sha
                    && string.Equals(sha, expectedSha256, StringComparison.OrdinalIgnoreCase);
            }
        }
        return false;
    }

    private static void TryAddRead(List<VerifiedReadSlice> reads, HandleEvent h, string relativePath)
    {
        if (h.Op == "read" && h.Success && string.Equals(h.RelativePath, relativePath, StringComparison.OrdinalIgnoreCase)
            && h.Offset is { } offset and >= 0 && h.BytesRead is { } len and > 0
            && h.Bytes is not null && h.BytesSha256 is not null
            && VerifiedHex(h.Bytes, h.BytesSha256, len) is { } bytes)
        {
            reads.Add(new VerifiedReadSlice(offset, bytes));
        }
    }

    private static byte[]? EarliestRetainedFile(CaptureEvent[] events, int upToExclusive, string relativePath, Func<string, byte[]?>? filesResolver)
    {
        if (filesResolver is null)
        {
            return null;
        }
        for (int k = 0; k < Math.Min(upToExclusive, events.Length); k++)
        {
            if (events[k] is not FilesEvent fe)
            {
                continue;
            }
            foreach (FileObservation obs in fe.Files)
            {
                if (string.Equals(obs.RelativePath, relativePath, StringComparison.OrdinalIgnoreCase)
                    && obs.Sha256 is { } sha
                    && Verified(filesResolver, sha) is { } bytes)
                {
                    return bytes;
                }
            }
        }
        return null;
    }

    private static PageClockContext? BuildPageContext(CaptureEvent[] events, int handleIndex, string relativePath, Func<string, byte[]?>? filesResolver, out string? refusal)
    {
        const int pageSize = 4096;
        var blockPages = new Dictionary<uint, ReadOnlyMemory<byte>>();
        int blockStart = handleIndex;
        while (blockStart > 0 && events[blockStart - 1] is HandleEvent)
        {
            blockStart--;
        }
        int blockEnd = handleIndex;
        while (blockEnd + 1 < events.Length && events[blockEnd + 1] is HandleEvent)
        {
            blockEnd++;
        }
        void CollectReads(int from, int toInclusive)
        {
            for (int k = from; k <= toInclusive; k++)
            {
                if (events[k] is not HandleEvent h || h.Op != "read" || !h.Success
                    || !string.Equals(h.RelativePath, relativePath, StringComparison.OrdinalIgnoreCase)
                    || h.Offset is not { } offset || offset < 0 || offset % pageSize != 0
                    || h.BytesRead is not { } len || len <= 0 || len % pageSize != 0
                    || h.Bytes is null || h.BytesSha256 is null
                    || VerifiedHex(h.Bytes, h.BytesSha256, len) is not { } bytes)
                {
                    continue;
                }
                int count = len / pageSize;
                for (int p = 0; p < count; p++)
                {
                    uint pageNumber = (uint)((offset / pageSize) + p);
                    blockPages.TryAdd(pageNumber, bytes.AsMemory(p * pageSize, pageSize));
                }
            }
        }
        CollectReads(blockStart, blockEnd);
        CollectReads(0, blockStart - 1);
        byte[]? retained = EarliestRetainedFile(events, events.Length, relativePath, filesResolver);
        ReadOnlyMemory<byte>? PageAt(uint pageNumber)
        {
            if (blockPages.TryGetValue(pageNumber, out ReadOnlyMemory<byte> kept))
            {
                return kept;
            }
            long byteOffset = (long)pageNumber * pageSize;
            return retained is not null && byteOffset + pageSize <= retained.Length
                ? retained.AsMemory((int)byteOffset, pageSize)
                : null;
        }
        return AceClockFields.TryBuildPageContext(PageAt, out PageClockContext? ctx, out refusal) ? ctx : null;
    }

    private static byte[]? VerifiedHex(string hex, string sha256, int expectedLength)
    {
        if (hex.Length != expectedLength * 2)
        {
            return null;
        }
        byte[] bytes;
        try
        {
            bytes = Convert.FromHexString(hex);
        }
        catch (FormatException)
        {
            return null;
        }
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).Equals(sha256, StringComparison.OrdinalIgnoreCase)
            ? bytes
            : null;
    }

    /// <summary>The bytes a resolver gives for a SHA-256, only when they hash to it.</summary>
    private static byte[]? Verified(Func<string, byte[]?>? files, string sha256) =>
        files?.Invoke(sha256) is { } bytes && Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).Equals(sha256, StringComparison.OrdinalIgnoreCase) ? bytes : null;

    private static bool IsAdoClsid(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }
        if (AdoClassIds.Contains(text))
        {
            return true;
        }
        return Guid.TryParse(text, out Guid g) && AdoClassIds.Contains(g.ToString("B"));
    }

    private static bool IsAdoClass(string? classOrProgId, string? clsid)
    {
        if (!string.IsNullOrEmpty(classOrProgId))
        {
            if (classOrProgId.StartsWith("ADODB.", StringComparison.OrdinalIgnoreCase)
                || classOrProgId.StartsWith("ADOX.", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (Guid.TryParse(classOrProgId, out Guid parsed))
            {
                return AdoClassIds.Contains(parsed.ToString("B"));
            }
            return false;
        }
        return IsAdoClsid(clsid);
    }

    /// <summary>
    /// Computes, for each event in <paramref name="events"/>, whether an <see cref="InterfacesEvent"/> targets a binding
    /// currently holding an ADODB or ADOX object at that point in the trace (BUG-CRB-115). Tracks live binding lifetimes
    /// per thread scope: <see cref="ReleaseEvent"/> clears the binding, any non-ADO <see cref="CreateEvent"/>,
    /// <see cref="ActivationEvent"/>, <see cref="InvokeEvent"/>, or <see cref="EnumEvent"/> rebinding removes it, and
    /// <see cref="EnumEvent"/> iterations over an ADO collection propagate ADO ownership to the enumerated item binding.
    /// </summary>
    private static bool[] FindAdoInterfaceEvents(CaptureEvent[] events)
    {
        bool[] result = new bool[events.Length];
        var scopes = new Stack<(HashSet<string> Ado, HashSet<string> Live)>();
        scopes.Push((new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal)));

        for (int i = 0; i < events.Length; i++)
        {
            (HashSet<string> ado, HashSet<string> live) = scopes.Peek();
            switch (events[i])
            {
                case ThreadEvent { Kind: "start" }:
                    scopes.Push((new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal)));
                    break;
                case ThreadEvent { Kind: "end" }:
                    if (scopes.Count > 1)
                    {
                        scopes.Pop();
                    }
                    break;
                case ReleaseEvent { Target: var target }:
                    ado.Remove(target);
                    live.Remove(target);
                    break;
                case CreateEvent { Bind: { } bind, ProgId: var progId, Clsid: var clsid }:
                    live.Add(bind);
                    if (IsAdoClass(progId, clsid))
                    {
                        ado.Add(bind);
                    }
                    else
                    {
                        ado.Remove(bind);
                    }
                    break;
                case ActivationEvent { Bind: { } bind, Class: var cls, Clsid: var clsid }:
                    live.Add(bind);
                    if (IsAdoClass(cls, clsid))
                    {
                        ado.Add(bind);
                    }
                    else
                    {
                        ado.Remove(bind);
                    }
                    break;
                case InvokeEvent { Bind: { } bind, Target: var target }:
                    live.Add(bind);
                    if (ado.Contains(target))
                    {
                        ado.Add(bind);
                    }
                    else
                    {
                        ado.Remove(bind);
                    }
                    break;
                case EnumEvent { Target: var target, ProgramPath: var progPath, Steps: var steps }
                    when progPath.EndsWith(".next", StringComparison.Ordinal)
                        && steps.Count > 0
                        && steps[0].Op == "Next"
                        && steps[0].Hresult == EvidenceSlim.SOk
                        && steps[0].Fetched > 0
                        && steps[0].Item is { Vt: 9 or 13 }:
                    if (FindEnumItemBinding(events, i, progPath, target, live) is { } itemBind)
                    {
                        live.Add(itemBind);
                        if (ado.Contains(target))
                        {
                            ado.Add(itemBind);
                        }
                        else
                        {
                            ado.Remove(itemBind);
                        }
                    }
                    break;
                case InterfacesEvent { Target: var target }:
                    result[i] = ado.Contains(target);
                    break;
            }
        }
        return result;
    }

    /// <summary>
    /// Infers the loop item binding name for an <see cref="EnumEvent"/> <c>Next</c> step at <paramref name="nextIndex"/>:
    /// prefers the worker's implicit <c>&lt;itemPrefix&gt;release</c> event (or any sibling iteration's implicit release),
    /// falling back to the first target used inside the iteration body that is neither already live nor bound inside the body.
    /// </summary>
    private static string? FindEnumItemBinding(
        CaptureEvent[] events,
        int nextIndex,
        string nextProgramPath,
        string collectionTarget,
        HashSet<string> live)
    {
        string itemPrefix = nextProgramPath[..^"next".Length];
        string implicitReleasePath = itemPrefix + "release";

        // 1. Direct implicit release at <itemPrefix>release.
        for (int j = nextIndex + 1; j < events.Length; j++)
        {
            string p = events[j].ProgramPath;
            if (!p.StartsWith(itemPrefix, StringComparison.Ordinal))
            {
                break;
            }
            if (events[j] is ReleaseEvent { ProgramPath: var rp, Target: var rt } && rp == implicitReleasePath)
            {
                return rt;
            }
        }

        // 2. Direct sibling iteration implicit release in the same Enumerate (when this iteration explicitly released early).
        //    Require strictly ASCII digits between enumBase ("7[") and "].release" so nested loops ("7[0].0[0].release") never match.
        int openBracket = itemPrefix.LastIndexOf('[');
        if (openBracket > 0)
        {
            string enumBase = itemPrefix[..(openBracket + 1)];
            const string releaseTail = "].release";
            for (int j = nextIndex + 1; j < events.Length; j++)
            {
                string p = events[j].ProgramPath;
                if (p.StartsWith(enumBase, StringComparison.Ordinal)
                    && p.EndsWith(releaseTail, StringComparison.Ordinal)
                    && p.Length > enumBase.Length + releaseTail.Length
                    && events[j] is ReleaseEvent { Implicit: true, Target: var rt })
                {
                    ReadOnlySpan<char> indexSpan = p.AsSpan(enumBase.Length, p.Length - enumBase.Length - releaseTail.Length);
                    if (indexSpan.IndexOfAnyExceptInRange('0', '9') < 0)
                    {
                        return rt;
                    }
                }
            }
        }

        // 3. Fallback when body released explicitly or in synthetic traces without implicit release:
        //    first target referenced in the iteration body that was not bound within the body itself.
        var bodyBound = new HashSet<string>(StringComparer.Ordinal);
        string? shadowedRelease = null;
        for (int j = nextIndex + 1; j < events.Length; j++)
        {
            if (!events[j].ProgramPath.StartsWith(itemPrefix, StringComparison.Ordinal))
            {
                break;
            }
            string? used = events[j] switch
            {
                InterfacesEvent ie => ie.Target,
                InvokeEvent inv => inv.Target,
                ReleaseEvent rel => rel.Target,
                EnumEvent en => en.Target,
                TypeEvent ty => ty.Target,
                ConnectionEvent conn => conn.Target,
                ClaimEvent cl => cl.Target,
                _ => null,
            };
            if (used is not null && !bodyBound.Contains(used))
            {
                if (!live.Contains(used))
                {
                    return used;
                }
                if (events[j] is ReleaseEvent && used != collectionTarget)
                {
                    shadowedRelease ??= used;
                }
            }
            string? created = events[j] switch
            {
                CreateEvent c => c.Bind,
                ActivationEvent a => a.Bind,
                InvokeEvent inv => inv.Bind,
                _ => null,
            };
            if (created is not null)
            {
                bodyBound.Add(created);
            }
        }
        return shadowedRelease;
    }

    /// <summary>
    /// Removes the ADO apartment interfaces from both renderings of an interfaces event (accepted difference
    /// <see cref="AdoApartment"/>), noting each one whose answers differed; the rest of the event is compared as before.
    /// </summary>
    private static void SetAsideAdoApartment(JsonNode expected, JsonNode actual, string at, List<string> accepted)
    {
        if (expected["results"] is not JsonObject e || actual["results"] is not JsonObject a)
        {
            return;
        }
        foreach (string iid in AdoApartmentIids)
        {
            string? x = e[iid]?.ToJsonString(), y = a[iid]?.ToJsonString();
            if (x != y)
            {
                accepted.Add($"accepted difference {AdoApartment} at {at} {iid}: expected {x ?? "(absent)"}, actual {y ?? "(absent)"}");
            }
            e.Remove(iid);
            a.Remove(iid);
        }
    }

    private static void SetAsideAdoApartmentActivations(
        ref CaptureEvent[] expected,
        ref CaptureEvent[] actual,
        List<string> accepted)
    {
        var adoUnboundTargets = new Dictionary<string, bool>(StringComparer.Ordinal);
        CaptureEvent[]? expCopy = null;
        CaptureEvent[]? actCopy = null;
        for (int i = 0; i < Math.Min(expected.Length, actual.Length); i++)
        {
            if (expected[i] is ActivationEvent ea && actual[i] is ActivationEvent aa
                && TryNormalizeAdoApartmentActivation(ea, aa, out ActivationEvent normEa, out ActivationEvent normAa, out string? note, out string? boundTarget, out bool boundOnExpected))
            {
                expCopy ??= [.. expected];
                actCopy ??= [.. actual];
                expCopy[i] = normEa;
                actCopy[i] = normAa;
                accepted.Add(note!);
                if (boundTarget is not null)
                {
                    adoUnboundTargets[boundTarget] = boundOnExpected;
                }
            }
        }
        if (adoUnboundTargets.Count == 0 && expCopy is null)
        {
            return;
        }
        expected = expCopy!;
        actual = actCopy!;

        for (int i = 0; i < Math.Min(expected.Length, actual.Length); i++)
        {
            if (expected[i] is ReleaseEvent er && !er.Implicit
                && actual[i] is SkippedEvent askip
                && adoUnboundTargets.TryGetValue(er.Target, out bool boundOnExpected) && boundOnExpected
                && er.ProgramPath == askip.ProgramPath
                && string.Equals(askip.Reason, $"Release of unbound '{er.Target}'.", StringComparison.Ordinal))
            {
                var normRel = new ReleaseEvent { Seq = er.Seq, ProgramPath = er.ProgramPath, Target = er.Target, ReturnedCount = 0, Implicit = false };
                expected[i] = normRel;
                actual[i] = normRel with { Seq = askip.Seq };
            }
            else if (actual[i] is ReleaseEvent ar && !ar.Implicit
                && expected[i] is SkippedEvent eskip
                && adoUnboundTargets.TryGetValue(ar.Target, out bool boundOnExp2) && !boundOnExp2
                && ar.ProgramPath == eskip.ProgramPath
                && string.Equals(eskip.Reason, $"Release of unbound '{ar.Target}'.", StringComparison.Ordinal))
            {
                var normRel = new ReleaseEvent { Seq = ar.Seq, ProgramPath = ar.ProgramPath, Target = ar.Target, ReturnedCount = 0, Implicit = false };
                expected[i] = normRel with { Seq = eskip.Seq };
                actual[i] = normRel;
            }
        }

        var dropFromExpected = new HashSet<string>(StringComparer.Ordinal);
        var dropFromActual = new HashSet<string>(StringComparer.Ordinal);
        foreach ((string target, bool boundOnExpected) in adoUnboundTargets)
        {
            CaptureEvent[] boundSide = boundOnExpected ? expected : actual;
            CaptureEvent[] refusedSide = boundOnExpected ? actual : expected;
            if (boundSide.Any(e => e is ReleaseEvent r && r.Implicit && string.Equals(r.Target, target, StringComparison.Ordinal))
                && !refusedSide.Any(e => e is ReleaseEvent r && string.Equals(r.Target, target, StringComparison.Ordinal)))
            {
                (boundOnExpected ? dropFromExpected : dropFromActual).Add(target);
            }
        }
        if (dropFromExpected.Count > 0)
        {
            expected = DropImplicitReleasesAndShiftSeq(expected, dropFromExpected);
        }
        if (dropFromActual.Count > 0)
        {
            actual = DropImplicitReleasesAndShiftSeq(actual, dropFromActual);
        }
    }

    private static CaptureEvent[] DropImplicitReleasesAndShiftSeq(CaptureEvent[] events, HashSet<string> targets)
    {
        var droppedSeqs = new List<int>();
        var kept = new List<CaptureEvent>(events.Length);
        foreach (CaptureEvent e in events)
        {
            if (e is ReleaseEvent r && r.Implicit && targets.Contains(r.Target))
            {
                droppedSeqs.Add(e.Seq);
            }
            else
            {
                kept.Add(e);
            }
        }
        for (int i = 0; i < kept.Count; i++)
        {
            int shift = 0;
            int seq = kept[i].Seq;
            foreach (int d in droppedSeqs)
            {
                if (d < seq)
                {
                    shift++;
                }
            }
            if (shift > 0)
            {
                kept[i] = kept[i] with { Seq = seq - shift };
            }
        }
        return [.. kept];
    }

    private static bool TryNormalizeAdoApartmentActivation(
        ActivationEvent expected,
        ActivationEvent actual,
        out ActivationEvent normExpected,
        out ActivationEvent normActual,
        out string? note,
        out string? boundTarget,
        out bool boundOnExpected)
    {
        normExpected = expected;
        normActual = actual;
        note = null;
        boundTarget = null;
        boundOnExpected = false;

        if (expected.ProgramPath != actual.ProgramPath
            || !IsAdoClass(expected.Class, expected.Clsid)
            || !string.Equals(expected.Class, actual.Class, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(expected.Route, actual.Route, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(expected.Clsid, actual.Clsid, StringComparison.OrdinalIgnoreCase)
            || expected.ClsCtx != actual.ClsCtx
            || !AdoApartmentIids.Contains(expected.Iid)
            || !string.Equals(expected.Iid, actual.Iid, StringComparison.OrdinalIgnoreCase)
            || expected.Aggregate != actual.Aggregate)
        {
            return false;
        }
        if ((expected.OuterQueries is null) != (actual.OuterQueries is null)
            || (expected.OuterQueries is not null && !expected.OuterQueries.SequenceEqual(actual.OuterQueries!)))
        {
            return false;
        }
        int stepIdx = -1;
        string? verb = null;
        int minSteps = Math.Min(expected.Steps.Count, actual.Steps.Count);
        for (int i = 0; i < minSteps; i++)
        {
            string es = expected.Steps[i];
            string asStep = actual.Steps[i];
            if (es == asStep)
            {
                continue;
            }
            string? candidateVerb = es.StartsWith("CoCreateInstance ", StringComparison.Ordinal) ? "CoCreateInstance"
                : es.StartsWith("CreateInstance ", StringComparison.Ordinal) ? "CreateInstance"
                : es.StartsWith("ITypeInfo.CreateInstance ", StringComparison.Ordinal) ? "ITypeInfo.CreateInstance"
                : null;
            if (candidateVerb is not null && asStep.StartsWith(candidateVerb + " ", StringComparison.Ordinal))
            {
                stepIdx = i;
                verb = candidateVerb;
            }
            break;
        }
        if (stepIdx < 0 || verb is null)
        {
            return false;
        }
        string expStep = expected.Steps[stepIdx];
        string actStep = actual.Steps[stepIdx];
        bool expOk = expStep == $"{verb} {EvidenceSlim.SOk}";
        bool actOk = actStep == $"{verb} {EvidenceSlim.SOk}";
        bool expNoIf = expStep == $"{verb} 0x80004002";
        bool actNoIf = actStep == $"{verb} 0x80004002";
        if (!((expOk && actNoIf) || (actOk && expNoIf)))
        {
            return false;
        }
        ActivationEvent refused = expNoIf ? expected : actual;
        ActivationEvent activated = expNoIf ? actual : expected;
        if (refused.Object is not null || refused.Bind is not null)
        {
            return false;
        }
        if (activated.Steps.Count < refused.Steps.Count)
        {
            return false;
        }
        for (int j = stepIdx + 1; j < refused.Steps.Count; j++)
        {
            if (refused.Steps[j] != activated.Steps[j])
            {
                return false;
            }
        }
        string[] normSteps = [.. refused.Steps];
        normSteps[stepIdx] = $"{verb} {AdoApartment}";
        normExpected = expected with { Steps = normSteps, Object = null, Bind = null };
        normActual = actual with { Steps = normSteps, Object = null, Bind = null };
        note = $"accepted difference {AdoApartment} at {expected.ProgramPath} {expected.Class} {expected.Iid}: expected {expStep}, actual {actStep}";
        boundTarget = activated.Bind;
        boundOnExpected = ReferenceEquals(activated, expected);
        return true;
    }

    private static IEnumerable<Difference> Provenance(Capture candidate, string candidateModule)
    {
        if (candidate.Environment.Implementation is null)
        {
            yield return new Difference("environment.implementation", "a candidate implementation", "(none: a native run)", "provenance");
        }
        IReadOnlyList<string> loaded = candidate.Events.OfType<ModulesEvent>().Where(m => !m.Deliberate).SelectMany(m => m.ModulePaths).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (string engine in NativeEngineModules)
        {
            if (loaded.FirstOrDefault(p => ModuleFileName(p).Equals(engine, StringComparison.OrdinalIgnoreCase)) is { } path)
            {
                yield return new Difference("modules", "no native engine module", path, "provenance");
            }
        }
        if (!loaded.Any(p => ModuleFileName(p).Equals(candidateModule, StringComparison.OrdinalIgnoreCase)))
        {
            yield return new Difference("modules", candidateModule + " loaded", "not loaded", "provenance");
        }
    }

    /// <summary>Two native runs: neither ran a candidate, and both loaded the same native engine modules (same paths).</summary>
    private static IEnumerable<Difference> NativeProvenance(Capture first, Capture second)
    {
        foreach ((string side, Capture capture) in new[] { ("expected", first), ("actual", second) })
        {
            if (capture.Environment.Implementation is { } implementation)
            {
                yield return new Difference("environment.implementation", "(none: a native run)", $"{side}: {implementation}", "provenance");
            }
        }
        string a = string.Join(";", EngineModules(first)), b = string.Join(";", EngineModules(second));
        if (a != b)
        {
            yield return new Difference("modules", a, b, "provenance");
        }
    }

    private static IEnumerable<string> EngineModules(Capture capture) =>
        capture.Events.OfType<ModulesEvent>().Where(m => !m.Deliberate).SelectMany(m => m.ModulePaths)
            .Where(p => NativeEngineModules.Contains(ModuleFileName(p), StringComparer.OrdinalIgnoreCase))
            .Select(p => p.ToUpperInvariant()).Distinct().Order(StringComparer.Ordinal);

    /// <summary>Extracts the trailing file name from either Windows (<c>\</c>) or POSIX (<c>/</c>) module paths.</summary>
    private static string ModuleFileName(string path)
    {
        int slash = path.LastIndexOfAny(['\\', '/']);
        return slash >= 0 ? path[(slash + 1)..] : path;
    }

    private static string KindOf(CaptureEvent e) => e switch
    {
        InvokeEvent => "call",
        CreateEvent => "create",
        FilesEvent => "files",
        ReleaseEvent => "release",
        _ => e.GetType().Name,
    };

    private static string Render(CaptureEvent e) => Clip(EvidenceJson.Serialize(e));

    private static string Clip(string s) => s.Length <= 400 ? s : s[..400] + "…";

    /// <summary>The event as a JSON tree with the named normalizations applied.</summary>
    internal static JsonNode Normalized(CaptureEvent e, string attemptDirectory)
    {
        JsonNode node = JsonNode.Parse(EvidenceJson.Serialize(e))!;
        if (e is ReleaseEvent && node is JsonObject release)
        {
            release.Remove("returnedCount");
        }
        if (e is ActivationEvent && node is JsonObject activation && activation["steps"] is JsonArray steps)
        {
            for (int i = 0; i < steps.Count; i++)
            {
                if (steps[i] is JsonValue step && step.TryGetValue(out string? text) && text.StartsWith("Release ", StringComparison.Ordinal)
                    && text.AsSpan(8).IndexOfAnyExceptInRange('0', '9') < 0 && text.Length > 8)
                {
                    steps[i] = "Release";
                }
            }
        }
        if (e is SyncEvent { Kind: "suspend" or "kill" } && node is JsonObject sync
            && sync["name"] is JsonValue syncNameVal && syncNameVal.TryGetValue(out string? syncName))
        {
            sync["name"] = NormalizeSyncEventPid(syncName);
        }
        string trimmed = attemptDirectory.TrimEnd('\\', '/');
        string backslash = trimmed.Replace('/', '\\');
        string forward = trimmed.Replace('\\', '/');
        Walk(node, backslash, forward);
        return node;
    }

    private static void Walk(JsonNode? node, string backslash, string forward)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (string name in o.Select(p => p.Key).ToArray())
                {
                    if (RunTimeFields.Contains(name))
                    {
                        o.Remove(name);
                    }
                }
                bool isBstrObject = o.ContainsKey("byteLength")
                    || (o["vt"] is JsonValue vtVal && vtVal.TryGetValue(out int vt) && (vt & 0x0FFF) == 8);
                if (isBstrObject && o["bytes"] is JsonValue bv && bv.TryGetValue(out string? rawHex)
                    && TrySpliceAttemptBytes(rawHex, backslash, forward, out byte[] splicedBytes))
                {
                    // A BSTR naming an attempt path: splice UTF-16LE <attempt> bytes directly into raw bytes so
                    // unpaired UTF-16 surrogates (0xD800..0xDFFF) and any trailing odd byte survive intact (II-15 §5).
                    o["bytes"] = Convert.ToHexStringLower(splicedBytes);
                    if (o.ContainsKey("byteLength"))
                    {
                        o["byteLength"] = splicedBytes.Length;
                    }
                    if (o["text"] is JsonValue tv && tv.TryGetValue(out string? text) && ContainsDirectory(text, backslash, forward))
                    {
                        o["text"] = Replace(text, backslash, forward);
                    }
                }
                else if (o["text"] is JsonValue tv && tv.TryGetValue(out string? text) && ContainsDirectory(text, backslash, forward))
                {
                    // Fallback when a BSTR node carries text without raw hex bytes.
                    string replaced = Replace(text, backslash, forward);
                    o["text"] = replaced;
                    if (o.ContainsKey("byteLength"))
                    {
                        o["byteLength"] = replaced.Length * 2;
                    }
                }
                foreach (KeyValuePair<string, JsonNode?> p in o.ToArray())
                {
                    if (isBstrObject && p.Key == "bytes")
                    {
                        continue;
                    }
                    if (p.Value is JsonValue v && v.TryGetValue(out string? s) && ContainsDirectory(s, backslash, forward))
                    {
                        o[p.Key] = Replace(s, backslash, forward);
                    }
                    else
                    {
                        Walk(p.Value, backslash, forward);
                    }
                }
                break;
            case JsonArray a:
                for (int i = 0; i < a.Count; i++)
                {
                    if (a[i] is JsonValue v && v.TryGetValue(out string? s) && ContainsDirectory(s, backslash, forward))
                    {
                        a[i] = Replace(s, backslash, forward);
                    }
                    else
                    {
                        Walk(a[i], backslash, forward);
                    }
                }
                break;
        }
    }

    /// <summary>
    /// The held-identity normalization: renumber identity labels per lifetime. The program holds a label from an event
    /// that binds an object result until the release of that binding (or a rebinding of the name); a label met while not
    /// held starts a new lifetime across events, while multiple appearances of the same unheld label within a single
    /// event keep the same lifetime label so intra-event COM identity aliasing is preserved (II-15 §12).
    /// </summary>
    public static JsonNode[] HeldIdentities(JsonNode[] events)
    {
        var current = new Dictionary<string, string>(StringComparer.Ordinal);
        var held = new Dictionary<string, int>(StringComparer.Ordinal);
        var bindings = new Dictionary<string, string>(StringComparer.Ordinal);
        int lifetimes = 0;
        for (int idx = 0; idx < events.Length; idx++)
        {
            if (events[idx] is not JsonObject o)
            {
                continue;
            }
            string? eventKind = o["event"] is JsonValue ev && ev.TryGetValue(out string? ek) ? ek : null;
            var withinEvent = new Dictionary<string, string>(StringComparer.Ordinal);
            string? boundLabel = null;
            void Relabel(JsonNode? n)
            {
                switch (n)
                {
                    case JsonObject obj:
                        if (obj["identity"] is JsonValue v && v.TryGetValue(out string? raw))
                        {
                            if (!current.TryGetValue(raw, out string? life) || held.GetValueOrDefault(raw) == 0)
                            {
                                if (!withinEvent.TryGetValue(raw, out life))
                                {
                                    life = "o" + (++lifetimes).ToString(System.Globalization.CultureInfo.InvariantCulture);
                                    withinEvent[raw] = life;
                                    current[raw] = life;
                                }
                            }
                            obj["identity"] = life;
                            boundLabel ??= raw;
                        }
                        foreach (KeyValuePair<string, JsonNode?> p in obj.ToArray())
                        {
                            if (p.Key != "identity")
                            {
                                Relabel(p.Value);
                            }
                        }
                        break;
                    case JsonArray a:
                        foreach (JsonNode? item in a)
                        {
                            Relabel(item);
                        }
                        break;
                }
            }
            // A release ends the binding's hold before anything else of the event is read.
            // Match strictly on "event": "release" so InterfacesEvent, TypeEvent, ConnectionEvent, etc. never unbind.
            if (eventKind == "release" && o["target"] is JsonValue t && t.TryGetValue(out string? target) && bindings.Remove(target, out string? released))
            {
                held[released] = Math.Max(0, held.GetValueOrDefault(released) - 1);
            }

            string? enumBindName = null;
            string? enumRawIdentity = null;
            if (eventKind == "enum" && TryGetEnumNextItemRawIdentity(o, out string? rawEnumItem))
            {
                enumBindName = ResolveEnumBindName(events, idx, o);
                enumRawIdentity = rawEnumItem;
            }

            Relabel(o["result"] ?? o["object"]);
            foreach (KeyValuePair<string, JsonNode?> p in o.ToArray())
            {
                if (p.Key is not ("result" or "object"))
                {
                    Relabel(p.Value);
                }
            }

            if (enumBindName is not null && enumRawIdentity is not null)
            {
                if (bindings.Remove(enumBindName, out string? previous))
                {
                    held[previous] = Math.Max(0, held.GetValueOrDefault(previous) - 1);
                }
                bindings[enumBindName] = enumRawIdentity;
                held[enumRawIdentity] = held.GetValueOrDefault(enumRawIdentity) + 1;
            }
            else if (eventKind != "enum" && o["bind"] is JsonValue b && b.TryGetValue(out string? name) && (o["result"] ?? o["object"]) is JsonObject value && value["identity"] is not null)
            {
                string raw = boundLabel!;
                if (bindings.Remove(name, out string? previous))
                {
                    held[previous] = Math.Max(0, held.GetValueOrDefault(previous) - 1);
                }
                bindings[name] = raw;
                held[raw] = held.GetValueOrDefault(raw) + 1;
            }
        }
        return events;
    }

    private static bool TryGetEnumNextItemRawIdentity(JsonObject o, out string? rawIdentity)
    {
        rawIdentity = null;
        if (o["steps"] is not JsonArray { Count: 1 } steps
            || steps[0] is not JsonObject step
            || step["op"] is not JsonValue opVal || !opVal.TryGetValue(out string? op) || op != "Next"
            || step["hresult"] is not JsonValue hrVal || !hrVal.TryGetValue(out string? hr) || hr != EvidenceSlim.SOk
            || step["fetched"] is not JsonValue fetchedVal || !fetchedVal.TryGetValue(out int fetched) || fetched <= 0
            || step["item"] is not JsonObject item
            || item["identity"] is not JsonValue idVal || !idVal.TryGetValue(out string? raw) || string.IsNullOrEmpty(raw))
        {
            return false;
        }
        rawIdentity = raw;
        return true;
    }

    private static string? ResolveEnumBindName(JsonNode[] events, int enumIndex, JsonObject enumObj)
    {
        if (enumObj["bind"] is JsonValue b && b.TryGetValue(out string? explicitBind) && !string.IsNullOrEmpty(explicitBind))
        {
            return explicitBind;
        }
        // Retained EnumEvent JSON carries no "bind" property; RunComOps.DoEnumerate emits an implicit ReleaseEvent
        // at "<itemPath>release" matching "<itemPath>next" whose "target" is en.Bind.
        if (enumObj["programPath"] is not JsonValue pathVal || !pathVal.TryGetValue(out string? path)
            || !path.EndsWith(".next", StringComparison.Ordinal))
        {
            return null;
        }
        string itemPrefix = path[..^"next".Length];
        string expectedReleasePath = itemPrefix + "release";
        for (int j = enumIndex + 1; j < events.Length; j++)
        {
            if (events[j] is not JsonObject next)
            {
                continue;
            }
            string? nextPath = next["programPath"] is JsonValue np && np.TryGetValue(out string? nps) ? nps : null;
            if (nextPath is null || !nextPath.StartsWith(itemPrefix, StringComparison.Ordinal))
            {
                break;
            }
            if (nextPath == expectedReleasePath
                && next["event"] is JsonValue ev && ev.TryGetValue(out string? ek) && ek == "release"
                && next["target"] is JsonValue tv && tv.TryGetValue(out string? target) && !string.IsNullOrEmpty(target))
            {
                return target;
            }
        }
        return null;
    }

    /// <summary>
    /// Accept strictly more informative candidate <c>VT_DISPATCH</c> (9) / <c>VT_UNKNOWN</c> (13) <c>SAFEARRAY</c>
    /// element captures on <see cref="SinkCallEvent"/> arguments when the retained oracle capture omitted
    /// <c>array.elements</c> under the pre-BUG-CRB-106 worker (W-01/corpus-comparison,
    /// <c>evidence/r-q2-cursor-dao/errnest-ado-recordset-event-error</c>). Runs before <see cref="HeldIdentities"/>
    /// so candidate-only object identities inside normalized elements never shift subsequent lifetime numbering.
    /// </summary>
    private static void NormalizeLegacyComArrayElements(
        CaptureEvent[] expectedEvents,
        CaptureEvent[] actualEvents,
        JsonNode[] expectedNodes,
        JsonNode[] actualNodes,
        List<string> notes)
    {
        int count = Math.Min(expectedEvents.Length, actualEvents.Length);
        for (int i = 0; i < count; i++)
        {
            if (expectedEvents[i] is not SinkCallEvent || actualEvents[i] is not SinkCallEvent)
            {
                continue;
            }
            if (expectedNodes[i] is not JsonObject eo || actualNodes[i] is not JsonObject ao
                || eo["args"] is not JsonArray ea || ao["args"] is not JsonArray aa)
            {
                continue;
            }
            int argCount = Math.Min(ea.Count, aa.Count);
            for (int a = 0; a < argCount; a++)
            {
                if (ea[a] is not JsonObject ev || aa[a] is not JsonObject av
                    || ev["array"] is not JsonObject eArr || av["array"] is not JsonObject aArr)
                {
                    continue;
                }
                if (ev["vt"] is not JsonValue eOuterVtVal || !eOuterVtVal.TryGetValue(out int eOuterVt)
                    || av["vt"] is not JsonValue aOuterVtVal || !aOuterVtVal.TryGetValue(out int aOuterVt)
                    || aOuterVt != eOuterVt)
                {
                    continue;
                }
                if (eArr["elements"] is not null || aArr["elements"] is not JsonArray aElems)
                {
                    continue;
                }
                if (eArr["elementOrder"] is not null)
                {
                    continue;
                }
                if (aArr["elementOrder"] is JsonNode aOrderNode
                    && (aOrderNode is not JsonValue aOrderVal
                        || !aOrderVal.TryGetValue(out string? aOrder)
                        || !string.Equals(aOrder, "dim1-fastest", StringComparison.Ordinal)))
                {
                    continue;
                }
                if (eArr["elementVt"] is not JsonValue eVtVal || !eVtVal.TryGetValue(out int eElemVt)
                    || eElemVt is not (9 or 13)
                    || aArr["elementVt"] is not JsonValue aVtVal || !aVtVal.TryGetValue(out int aElemVt)
                    || aElemVt != eElemVt)
                {
                    continue;
                }
                if (eArr["bounds"] is not JsonArray eBounds || aArr["bounds"] is not JsonArray aBounds
                    || !string.Equals(eBounds.ToJsonString(), aBounds.ToJsonString(), StringComparison.Ordinal))
                {
                    continue;
                }
                if (!TryComputeJsonArrayBoundCount(eBounds, out long expectedCount) || aElems.Count != expectedCount)
                {
                    continue;
                }
                if (av["unsupported"] is not null)
                {
                    continue;
                }
                if (ev["unsupported"] is not JsonValue uv || !uv.TryGetValue(out string? unsupportedText)
                    || !IsLegacyComArrayRefusal(unsupportedText, eElemVt, eBounds.Count, expectedCount))
                {
                    continue;
                }
                if (!AreAllCleanComInterfaceElements(aElems, eElemVt))
                {
                    continue;
                }
                aArr.Remove("elements");
                aArr.Remove("elementOrder");
                ev.Remove("unsupported");
                notes.Add($"{LegacyComArrayElementsNormalization} {expectedEvents[i].ProgramPath} $.args[{a}]: accepted {aElems.Count} captured VT_{(eElemVt == 9 ? "DISPATCH" : "UNKNOWN")} SAFEARRAY element(s) against legacy element-omitted oracle capture");
            }
        }
    }

    private static bool TryComputeJsonArrayBoundCount(JsonArray bounds, out long total)
    {
        total = 0;
        if (bounds.Count == 0)
        {
            return false;
        }
        bool hasZero = false;
        long product = 1;
        foreach (JsonNode? boundNode in bounds)
        {
            if (boundNode is not JsonObject bObj
                || bObj["count"] is not JsonValue countVal
                || !countVal.TryGetValue(out long c)
                || c < 0)
            {
                return false;
            }
            if (c == 0)
            {
                hasZero = true;
                continue;
            }
            if (!hasZero)
            {
                if (product > long.MaxValue / c)
                {
                    return false;
                }
                product *= c;
            }
        }
        total = hasZero ? 0 : product;
        return true;
    }

    private const string DaoRelationIid = "{00000089-0000-0010-8000-00AA006D2EA4}";
    private const string AdoRecordsetIid = "{00001556-0000-0010-8000-00AA006D2EA4}";

    /// <summary>
    /// Canonicalize ACE's random-hex unnamed constraint names (<c>Index_&lt;8HEX&gt;_&lt;4HEX&gt;_&lt;4HEX&gt;</c>,
    /// <c>Rel_&lt;8HEX&gt;_&lt;4HEX&gt;_&lt;4HEX&gt;</c>, and <c>Check_&lt;8HEX&gt;_&lt;4HEX&gt;_&lt;4HEX&gt;</c>) independently per capture:
    /// <list type="number">
    /// <item>Canonically order maximal contiguous runs of <c>&gt;= 2</c> generated <c>Rel_...</c> items inside DAO
    /// <c>_Relation</c> (<c>{00000089-0000-0010-8000-00AA006D2EA4}</c>) item-loops by their full structural tuple
    /// (excluding <c>Name</c>, loop index, <c>seq</c>, and COM <c>identity</c>) because ACE enumerates <c>Relations</c>
    /// alphabetically by random-GUID name (<c>evidence/r-q89-ready-gate/ddl-char-fixed-and-zero-col-fk-ref-accdb-mdb</c>
    /// <c>f7209ae831.a1</c> calls <c>61[0..2]</c>, <c>144[0..2]</c>).</item>
    /// <item>Canonically order maximal contiguous runs of <c>&gt;= 2</c> distinct generated <c>Rel_...</c> constraint
    /// groups inside 2D <c>SAFEARRAY</c> <c>GetRows</c> results of ADO <c>OpenSchema(27)</c> (<c>adSchemaForeignKeys</c>),
    /// <c>OpenSchema(8)</c> (<c>adSchemaKeyColumnUsage</c>), and <c>OpenSchema(10)</c> (<c>adSchemaTableConstraints</c>)
    /// by their non-GUID column tuple because ACE orders those rowsets by <c>FK_NAME ASC</c>/<c>CONSTRAINT_NAME ASC</c>
    /// (<c>evidence/r-q107-ready-gate/ddl-fk-multi-unnamed-and-notnull-accdb-mdb</c> <c>193db78bf7.a1</c> calls
    /// <c>52</c>, <c>178</c>).</item>
    /// <item>Replace each standalone generated name — plus ACE's exact CHECK violation error description sentence in
    /// <c>excepInfo</c>/<c>errorInfo</c> <c>description</c> fields — by first-seen capture-local ordinal
    /// (<c>Index_&lt;generated#N&gt;</c> / <c>Rel_&lt;generated#N&gt;</c> / <c>Check_&lt;generated#N&gt;</c>), preserving
    /// exact non-generated names and verifying within-capture name identity across <c>OpenSchema</c>,
    /// <c>Database.Relations</c>, <c>TableDef.Indexes</c>, and CHECK violation error descriptions.</item>
    /// </list>
    /// </summary>
    private static void CanonicalizeGeneratedConstraintNames(
        CaptureEvent[] expectedEvents,
        CaptureEvent[] actualEvents,
        JsonNode[] expectedNodes,
        JsonNode[] actualNodes,
        List<string> notes)
    {
        int expectedReordered = CanonicalizeGeneratedRelationLoopsInCapture(expectedEvents, expectedNodes);
        int actualReordered = CanonicalizeGeneratedRelationLoopsInCapture(actualEvents, actualNodes);
        int expectedSchemaReordered = CanonicalizeGeneratedOpenSchemaGetRowsInCapture(expectedEvents, expectedNodes);
        int actualSchemaReordered = CanonicalizeGeneratedOpenSchemaGetRowsInCapture(actualEvents, actualNodes);
        int expectedReplaced = CanonicalizeGeneratedConstraintNamesInCapture(expectedNodes);
        int actualReplaced = CanonicalizeGeneratedConstraintNamesInCapture(actualNodes);
        if (expectedReordered > 0 || actualReordered > 0)
        {
            notes.Add($"{GeneratedConstraintNamesNormalization}: canonically ordered {expectedReordered}/{actualReordered} contiguous generated Rel_ Relations-loop item(s) by structural tuple");
        }
        if (expectedSchemaReordered > 0 || actualSchemaReordered > 0)
        {
            notes.Add($"{GeneratedConstraintNamesNormalization}: canonically ordered {expectedSchemaReordered}/{actualSchemaReordered} contiguous generated Rel_ OpenSchema GetRows row(s) by non-GUID tuple");
        }
        if (expectedReplaced > 0 || actualReplaced > 0)
        {
            notes.Add($"{GeneratedConstraintNamesNormalization}: canonicalized {expectedReplaced}/{actualReplaced} generated Index_/Rel_/Check_ constraint name occurrence(s) by capture-local ordinal");
        }
    }

    private readonly record struct RelationLoopItemBlock(
        int ItemIndex,
        int StartEvent,
        int EndEvent,
        bool IsGeneratedRelation,
        string RawRelName,
        string SortKey);

    private static int CanonicalizeGeneratedRelationLoopsInCapture(CaptureEvent[] events, JsonNode[] nodes)
    {
        int canonicalizedItems = 0;
        int i = 0;
        while (i < events.Length)
        {
            if (!TryParseLoopItemPath(events[i].ProgramPath, out string loopPrefix, out int firstIndex, out string firstSuffix)
                || firstSuffix != ".item")
            {
                i++;
                continue;
            }

            var items = new List<RelationLoopItemBlock>();
            int cursor = i;
            int expectedItemIndex = firstIndex;
            while (cursor < events.Length
                && TryParseLoopItemPath(events[cursor].ProgramPath, out string curPrefix, out int curIndex, out string curSuffix)
                && string.Equals(curPrefix, loopPrefix, StringComparison.Ordinal)
                && curIndex == expectedItemIndex
                && curSuffix == ".item")
            {
                int blockStart = cursor;
                cursor++;
                while (cursor < events.Length
                    && TryParseLoopItemPath(events[cursor].ProgramPath, out string innerPrefix, out int innerIndex, out _)
                    && string.Equals(innerPrefix, loopPrefix, StringComparison.Ordinal)
                    && innerIndex == curIndex)
                {
                    cursor++;
                }
                int blockEnd = cursor;
                bool isGeneratedRel = TryClassifyGeneratedRelationBlock(
                    events,
                    nodes,
                    loopPrefix,
                    curIndex,
                    blockStart,
                    blockEnd,
                    out string rawRelName,
                    out string sortKey);
                items.Add(new RelationLoopItemBlock(curIndex, blockStart, blockEnd, isGeneratedRel, rawRelName, sortKey));
                expectedItemIndex++;
            }

            int runStart = 0;
            while (runStart < items.Count)
            {
                if (!items[runStart].IsGeneratedRelation)
                {
                    runStart++;
                    continue;
                }
                int runEnd = runStart + 1;
                while (runEnd < items.Count && items[runEnd].IsGeneratedRelation)
                {
                    runEnd++;
                }
                int runLen = runEnd - runStart;
                if (runLen >= 2 && IsNonDecreasingRelNameOrder(items, runStart, runEnd))
                {
                    ReorderGeneratedRelationRun(events, nodes, loopPrefix, items, runStart, runEnd);
                    canonicalizedItems += runLen;
                }
                runStart = runEnd;
            }

            i = cursor > i ? cursor : i + 1;
        }
        return canonicalizedItems;
    }

    private static bool TryParseLoopItemPath(string programPath, out string prefix, out int index, out string suffix)
    {
        prefix = "";
        index = -1;
        suffix = "";
        int openBracket = programPath.IndexOf('[');
        if (openBracket <= 0)
        {
            return false;
        }
        int closeBracket = programPath.IndexOf(']', openBracket + 1);
        if (closeBracket <= openBracket + 1 || closeBracket + 1 >= programPath.Length || programPath[closeBracket + 1] != '.')
        {
            return false;
        }
        if (!int.TryParse(programPath.AsSpan(openBracket + 1, closeBracket - openBracket - 1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out index))
        {
            return false;
        }
        prefix = programPath[..openBracket];
        suffix = programPath[(closeBracket + 1)..];
        return true;
    }

    private static bool IsNonDecreasingRelNameOrder(List<RelationLoopItemBlock> items, int runStart, int runEnd)
    {
        for (int k = runStart + 1; k < runEnd; k++)
        {
            if (StringComparer.Ordinal.Compare(items[k - 1].RawRelName, items[k].RawRelName) > 0)
            {
                return false;
            }
        }
        return true;
    }

    private static bool TryClassifyGeneratedRelationBlock(
        CaptureEvent[] events,
        JsonNode[] nodes,
        string loopPrefix,
        int itemIndex,
        int blockStart,
        int blockEnd,
        out string rawRelName,
        out string sortKey)
    {
        rawRelName = "";
        sortKey = "";
        if (events[blockStart] is not InvokeEvent itemInvoke
            || !string.Equals(itemInvoke.Member, "Item", StringComparison.Ordinal)
            || !string.Equals(itemInvoke.InvokeHresult, EvidenceSlim.SOk, StringComparison.OrdinalIgnoreCase)
            || itemInvoke.Args.Count != 1
            || !string.Equals(itemInvoke.Args[0].Integer, itemIndex.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
            || itemInvoke.Result is not { TypeIid: { } typeIid }
            || !string.Equals(typeIid, DaoRelationIid, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrEmpty(itemInvoke.Bind))
        {
            return false;
        }

        string itemBind = itemInvoke.Bind;
        int nameEventIndex = -1;
        for (int idx = blockStart; idx < blockEnd; idx++)
        {
            if (events[idx] is not (InvokeEvent or ReleaseEvent))
            {
                return false;
            }
            if (idx > blockStart
                && events[idx] is InvokeEvent inv
                && string.Equals(inv.Target, itemBind, StringComparison.Ordinal)
                && string.Equals(inv.Member, "Name", StringComparison.Ordinal)
                && inv.Args.Count == 0)
            {
                if (nameEventIndex >= 0
                    || !string.Equals(inv.InvokeHresult, EvidenceSlim.SOk, StringComparison.OrdinalIgnoreCase)
                    || inv.Result is not { Vt: 8 } res
                    || !TryReadGeneratedRelNameFromValue(res, out string decodedRelName))
                {
                    return false;
                }
                rawRelName = decodedRelName;
                nameEventIndex = idx;
            }
        }
        if (nameEventIndex < 0)
        {
            return false;
        }

        string itemPrefix = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{loopPrefix}[{itemIndex}].");
        var keyNodes = new JsonArray();
        for (int idx = blockStart; idx < blockEnd; idx++)
        {
            JsonNode clone = nodes[idx].DeepClone();
            if (clone is JsonObject o)
            {
                o.Remove("seq");
                if (o["programPath"] is JsonValue ppv && ppv.TryGetValue(out string? pp) && pp.StartsWith(itemPrefix, StringComparison.Ordinal))
                {
                    o["programPath"] = "[]." + pp[itemPrefix.Length..];
                }
                if (idx == blockStart)
                {
                    o.Remove("args");
                }
                if (idx == nameEventIndex)
                {
                    o["result"] = "<Rel_generated>";
                }
                StripIdentitiesForSortKey(o);
            }
            keyNodes.Add(clone);
        }
        sortKey = keyNodes.ToJsonString();
        return true;
    }

    private static bool TryReadGeneratedRelNameFromValue(CapturedValue val, out string decodedRelName) =>
        TryReadGeneratedConstraintNameFromValue(val, GeneratedConstraintKind.Relation, out decodedRelName);

    private static bool TryReadGeneratedConstraintNameFromValue(
        CapturedValue val,
        GeneratedConstraintKind expectedKind,
        out string decodedName)
    {
        if (val.Bytes is { } rawHex)
        {
            if (TryDecodeGeneratedConstraintNameHex(rawHex, out string decoded, out GeneratedConstraintKind kind)
                && kind == expectedKind)
            {
                decodedName = decoded;
                return true;
            }
            decodedName = "";
            return false;
        }
        if (val.Text is { } text
            && TryClassifyGeneratedConstraintName(text, out GeneratedConstraintKind textKind)
            && textKind == expectedKind)
        {
            decodedName = text;
            return true;
        }
        decodedName = "";
        return false;
    }

    private readonly record struct OpenSchemaRelRowGroup(
        string RawRelName,
        int StartRow,
        int EndRow,
        string SortKey);

    private static bool TryGetOpenSchemaGeneratedRelLayout(int schemaId, out int columnCount, out int nameColumn)
    {
        switch (schemaId)
        {
            case 27: // adSchemaForeignKeys (18 cols, col 16 = FK_NAME, ordered by FK_NAME ASC, ORDINAL ASC)
                columnCount = 18;
                nameColumn = 16;
                return true;
            case 8: // adSchemaKeyColumnUsage (10 cols, col 2 = CONSTRAINT_NAME, ordered by CONSTRAINT_NAME ASC, TABLE_NAME ASC, ORDINAL_POSITION ASC)
                columnCount = 10;
                nameColumn = 2;
                return true;
            case 10: // adSchemaTableConstraints (10 cols, col 2 = CONSTRAINT_NAME, ordered by CONSTRAINT_NAME ASC, TABLE_NAME ASC, CONSTRAINT_TYPE ASC)
                columnCount = 10;
                nameColumn = 2;
                return true;
            default:
                columnCount = 0;
                nameColumn = -1;
                return false;
        }
    }

    private static int CanonicalizeGeneratedOpenSchemaGetRowsInCapture(CaptureEvent[] events, JsonNode[] nodes)
    {
        var openSchemaByBind = new Dictionary<string, int>(StringComparer.Ordinal);
        int canonicalizedRows = 0;

        for (int i = 0; i < events.Length; i++)
        {
            switch (events[i])
            {
                case CreateEvent create when !string.IsNullOrEmpty(create.Bind):
                    openSchemaByBind.Remove(create.Bind);
                    break;
                case ReleaseEvent release when !string.IsNullOrEmpty(release.Target):
                    openSchemaByBind.Remove(release.Target);
                    break;
                case InvokeEvent inv:
                    if (!string.IsNullOrEmpty(inv.Bind))
                    {
                        if (string.Equals(inv.Member, "OpenSchema", StringComparison.OrdinalIgnoreCase)
                            && string.Equals(inv.InvokeHresult, EvidenceSlim.SOk, StringComparison.OrdinalIgnoreCase)
                            && inv.Args.Count >= 1
                            && inv.Args[0].Vt is 2 or 3 or 20
                            && int.TryParse(inv.Args[0].Integer, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int schemaId)
                            && TryGetOpenSchemaGeneratedRelLayout(schemaId, out _, out _)
                            && inv.Result is { TypeIid: { } typeIid }
                            && string.Equals(typeIid, AdoRecordsetIid, StringComparison.OrdinalIgnoreCase))
                        {
                            openSchemaByBind[inv.Bind] = schemaId;
                        }
                        else
                        {
                            openSchemaByBind.Remove(inv.Bind);
                        }
                    }

                    if ((string.Equals(inv.Member, "Close", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(inv.Member, "Open", StringComparison.OrdinalIgnoreCase)
                            || (string.Equals(inv.Member, "Sort", StringComparison.OrdinalIgnoreCase) && inv.Args.Count >= 1))
                        && !string.IsNullOrEmpty(inv.Target))
                    {
                        openSchemaByBind.Remove(inv.Target);
                    }
                    else if (string.Equals(inv.Member, "GetRows", StringComparison.OrdinalIgnoreCase)
                        && string.Equals(inv.InvokeHresult, EvidenceSlim.SOk, StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrEmpty(inv.Target)
                        && openSchemaByBind.TryGetValue(inv.Target, out int activeSchemaId)
                        && (inv.Args.Count < 3 || inv.Args[2].Vt is 0 or 10))
                    {
                        canonicalizedRows += TryCanonicalizeOpenSchemaGetRowsEvent(events, nodes, i, inv, activeSchemaId);
                    }
                    break;
            }
        }

        return canonicalizedRows;
    }

    private static int TryCanonicalizeOpenSchemaGetRowsEvent(
        CaptureEvent[] events,
        JsonNode[] nodes,
        int eventIndex,
        InvokeEvent inv,
        int schemaId)
    {
        if (!TryGetOpenSchemaGeneratedRelLayout(schemaId, out int expectedCols, out int nameCol))
        {
            return 0;
        }
        if (inv.Result is not { Vt: 8204, Unsupported: null, Array: { } arr }
            || arr.ElementVt != 12
            || arr.ElementOrder is not (null or "dim1-fastest")
            || arr.Bounds.Count != 2
            || arr.Bounds[0].LowerBound != 0
            || arr.Bounds[0].Count != expectedCols
            || arr.Bounds[1].LowerBound != 0
            || arr.Bounds[1].Count < 2
            || arr.Elements is null)
        {
            return 0;
        }

        int rowCount = checked((int)arr.Bounds[1].Count);
        int expectedTotal = checked(expectedCols * rowCount);
        if (arr.Elements.Count != expectedTotal)
        {
            return 0;
        }

        if (nodes[eventIndex] is not JsonObject nodeObj
            || nodeObj["result"] is not JsonObject resObj
            || resObj["array"] is not JsonObject arrObj
            || arrObj["elements"] is not JsonArray elemNodes
            || elemNodes.Count != expectedTotal)
        {
            return 0;
        }

        // Classify each row by whether its FK_NAME/CONSTRAINT_NAME column is an exact generated Rel_<8HEX>_<4HEX>_<4HEX>.
        string?[] rowRelNames = new string?[rowCount];
        for (int r = 0; r < rowCount; r++)
        {
            CapturedValue nameCell = arr.Elements[(r * expectedCols) + nameCol];
            if (nameCell.Vt == 8 && TryReadGeneratedRelNameFromValue(nameCell, out string relName))
            {
                rowRelNames[r] = relName;
            }
        }

        List<CapturedValue>? reorderedCaptured = null;
        int canonicalizedRows = 0;
        int runStart = 0;
        while (runStart < rowCount)
        {
            if (rowRelNames[runStart] is null)
            {
                runStart++;
                continue;
            }

            int runEnd = runStart + 1;
            while (runEnd < rowCount && rowRelNames[runEnd] is not null)
            {
                runEnd++;
            }

            // Group consecutive rows sharing the exact same Rel_<GUID> so multi-column unnamed FKs stay intact.
            var groups = new List<OpenSchemaRelRowGroup>();
            int gStart = runStart;
            while (gStart < runEnd)
            {
                string rawRel = rowRelNames[gStart]!;
                int gEnd = gStart + 1;
                while (gEnd < runEnd && string.Equals(rowRelNames[gEnd], rawRel, StringComparison.Ordinal))
                {
                    gEnd++;
                }

                string sortKey = BuildOpenSchemaRelGroupSortKey(arr.Elements, elemNodes, schemaId, expectedCols, nameCol, gStart, gEnd);
                groups.Add(new OpenSchemaRelRowGroup(rawRel, gStart, gEnd, sortKey));
                gStart = gEnd;
            }

            // Only canonicalize runs with >= 2 distinct Rel_<GUID> groups already in strictly ascending Rel_ name order
            // so any OpenSchema sorting or grouping defect surfaces immediately.
            if (groups.Count >= 2 && IsStrictlyIncreasingRelGroupOrder(groups))
            {
                var sorted = new List<OpenSchemaRelRowGroup>(groups);
                sorted.Sort(static (a, b) =>
                {
                    int cmp = StringComparer.Ordinal.Compare(a.SortKey, b.SortKey);
                    return cmp != 0 ? cmp : a.StartRow.CompareTo(b.StartRow);
                });

                int spanElems = (runEnd - runStart) * expectedCols;
                var reorderedNodeSlice = new JsonNode?[spanElems];
                reorderedCaptured ??= [.. arr.Elements];
                var reorderedCapSlice = new CapturedValue[spanElems];

                int writeElem = 0;
                for (int g = 0; g < sorted.Count; g++)
                {
                    OpenSchemaRelRowGroup grp = sorted[g];
                    for (int r = grp.StartRow; r < grp.EndRow; r++)
                    {
                        int srcBase = r * expectedCols;
                        for (int c = 0; c < expectedCols; c++)
                        {
                            reorderedNodeSlice[writeElem] = elemNodes[srcBase + c]?.DeepClone();
                            reorderedCapSlice[writeElem] = arr.Elements[srcBase + c];
                            writeElem++;
                        }
                    }
                }

                int dstBase = runStart * expectedCols;
                for (int k = 0; k < spanElems; k++)
                {
                    elemNodes[dstBase + k] = reorderedNodeSlice[k];
                    reorderedCaptured[dstBase + k] = reorderedCapSlice[k];
                }

                canonicalizedRows += runEnd - runStart;
            }

            runStart = runEnd;
        }

        if (reorderedCaptured is not null)
        {
            events[eventIndex] = inv with
            {
                Result = inv.Result with
                {
                    Array = arr with { Elements = reorderedCaptured },
                },
            };
        }

        return canonicalizedRows;
    }

    private static bool IsStrictlyIncreasingRelGroupOrder(List<OpenSchemaRelRowGroup> groups)
    {
        for (int g = 1; g < groups.Count; g++)
        {
            if (StringComparer.Ordinal.Compare(groups[g - 1].RawRelName, groups[g].RawRelName) >= 0)
            {
                return false;
            }
        }
        return true;
    }

    private static string BuildOpenSchemaRelGroupSortKey(
        IReadOnlyList<CapturedValue> capturedElements,
        JsonArray elemNodes,
        int schemaId,
        int expectedCols,
        int nameCol,
        int startRow,
        int endRow)
    {
        var keyRows = new JsonArray();
        for (int r = startRow; r < endRow; r++)
        {
            var rowArr = new JsonArray();
            int rowBase = r * expectedCols;
            for (int c = 0; c < expectedCols; c++)
            {
                if (c == nameCol)
                {
                    rowArr.Add("<Rel_generated>");
                }
                else if (schemaId == 27
                    && c == 15
                    && capturedElements[rowBase + c].Vt == 8
                    && TryReadGeneratedConstraintNameFromValue(capturedElements[rowBase + c], GeneratedConstraintKind.Index, out _))
                {
                    rowArr.Add("<Index_generated>");
                }
                else
                {
                    JsonNode? clone = elemNodes[rowBase + c]?.DeepClone();
                    StripIdentitiesForSortKey(clone);
                    rowArr.Add(clone);
                }
            }
            keyRows.Add(rowArr);
        }
        return keyRows.ToJsonString();
    }

    private static void StripIdentitiesForSortKey(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject o:
                o.Remove("identity");
                foreach (KeyValuePair<string, JsonNode?> kv in o.ToArray())
                {
                    StripIdentitiesForSortKey(kv.Value);
                }
                break;
            case JsonArray a:
                for (int i = 0; i < a.Count; i++)
                {
                    StripIdentitiesForSortKey(a[i]);
                }
                break;
        }
    }

    private static void ReorderGeneratedRelationRun(
        CaptureEvent[] events,
        JsonNode[] nodes,
        string loopPrefix,
        List<RelationLoopItemBlock> items,
        int runStart,
        int runEnd)
    {
        int runLen = runEnd - runStart;
        var sorted = new List<RelationLoopItemBlock>(runLen);
        for (int r = runStart; r < runEnd; r++)
        {
            sorted.Add(items[r]);
        }
        sorted.Sort(static (a, b) =>
        {
            int cmp = StringComparer.Ordinal.Compare(a.SortKey, b.SortKey);
            return cmp != 0 ? cmp : a.ItemIndex.CompareTo(b.ItemIndex);
        });

        int eventSpanStart = items[runStart].StartEvent;
        int eventSpanEnd = items[runEnd - 1].EndEvent;
        int totalEvents = eventSpanEnd - eventSpanStart;

        int[] originalSeqs = new int[totalEvents];
        for (int p = 0; p < totalEvents; p++)
        {
            originalSeqs[p] = events[eventSpanStart + p].Seq;
        }

        var reorderedEvents = new CaptureEvent[totalEvents];
        var reorderedNodes = new JsonNode[totalEvents];
        int writePos = 0;
        for (int r = 0; r < sorted.Count; r++)
        {
            RelationLoopItemBlock blk = sorted[r];
            int newItemIndex = items[runStart + r].ItemIndex;
            string oldPrefix = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{loopPrefix}[{blk.ItemIndex}].");
            string newPrefix = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{loopPrefix}[{newItemIndex}].");
            string newIndexText = newItemIndex.ToString(System.Globalization.CultureInfo.InvariantCulture);

            for (int srcIdx = blk.StartEvent; srcIdx < blk.EndEvent; srcIdx++)
            {
                int newSeq = originalSeqs[writePos];
                CaptureEvent srcEv = events[srcIdx];
                string newPath = srcEv.ProgramPath.StartsWith(oldPrefix, StringComparison.Ordinal)
                    ? newPrefix + srcEv.ProgramPath[oldPrefix.Length..]
                    : srcEv.ProgramPath;

                CaptureEvent updatedEv;
                if (srcIdx == blk.StartEvent && srcEv is InvokeEvent itemInv && itemInv.Args.Count == 1)
                {
                    CapturedValue updatedArg = itemInv.Args[0] with
                    {
                        Integer = newIndexText,
                        Display = itemInv.Args[0].Display is null ? null : newIndexText,
                    };
                    updatedEv = itemInv with { Seq = newSeq, ProgramPath = newPath, Args = [updatedArg] };
                }
                else
                {
                    updatedEv = srcEv with { Seq = newSeq, ProgramPath = newPath };
                }

                JsonNode srcNode = nodes[srcIdx];
                if (srcNode is JsonObject obj)
                {
                    obj["seq"] = newSeq;
                    obj["programPath"] = newPath;
                    if (srcIdx == blk.StartEvent
                        && obj["args"] is JsonArray argsArr
                        && argsArr.Count == 1
                        && argsArr[0] is JsonObject arg0)
                    {
                        arg0["integer"] = newIndexText;
                        if (arg0["display"] is JsonValue)
                        {
                            arg0["display"] = newIndexText;
                        }
                    }
                }

                reorderedEvents[writePos] = updatedEv;
                reorderedNodes[writePos] = srcNode;
                writePos++;
            }
        }

        for (int p = 0; p < totalEvents; p++)
        {
            events[eventSpanStart + p] = reorderedEvents[p];
            nodes[eventSpanStart + p] = reorderedNodes[p];
        }
    }

    private static int CanonicalizeGeneratedConstraintNamesInCapture(JsonNode[] nodes)
    {
        var indexOrdinals = new Dictionary<string, int>(StringComparer.Ordinal);
        var relOrdinals = new Dictionary<string, int>(StringComparer.Ordinal);
        var checkOrdinals = new Dictionary<string, int>(StringComparer.Ordinal);
        int replaced = 0;

        void Visit(JsonNode? node, string? parentPropertyName)
        {
            switch (node)
            {
                case JsonObject o:
                    bool isBstrObject = o.ContainsKey("byteLength")
                        || (o["vt"] is JsonValue vtVal && vtVal.TryGetValue(out int vt) && (vt & 0x0FFF) == 8);
                    if (isBstrObject)
                    {
                        if (o["bytes"] is JsonValue bv && bv.TryGetValue(out string? rawHex))
                        {
                            if (TryDecodeGeneratedConstraintNameHex(rawHex, out string decodedName, out GeneratedConstraintKind kind))
                            {
                                string canonical = FormatCanonicalGeneratedConstraintName(decodedName, kind, indexOrdinals, relOrdinals, checkOrdinals);
                                byte[] canonicalBytes = Encoding.Unicode.GetBytes(canonical);
                                o["bytes"] = Convert.ToHexStringLower(canonicalBytes);
                                if (o.ContainsKey("byteLength"))
                                {
                                    o["byteLength"] = canonicalBytes.Length;
                                }
                                if (o["text"] is JsonValue)
                                {
                                    o["text"] = canonical;
                                }
                                replaced++;
                                return;
                            }
                            if (string.Equals(parentPropertyName, "description", StringComparison.Ordinal)
                                && TryCanonicalizeCheckViolationDescriptionHex(rawHex, checkOrdinals, out string canonicalDesc))
                            {
                                byte[] canonicalBytes = Encoding.Unicode.GetBytes(canonicalDesc);
                                o["bytes"] = Convert.ToHexStringLower(canonicalBytes);
                                if (o.ContainsKey("byteLength"))
                                {
                                    o["byteLength"] = canonicalBytes.Length;
                                }
                                if (o["text"] is JsonValue)
                                {
                                    o["text"] = canonicalDesc;
                                }
                                replaced++;
                                return;
                            }
                        }
                        if (o["bytes"] is null && o["text"] is JsonValue tv && tv.TryGetValue(out string? text))
                        {
                            if (TryClassifyGeneratedConstraintName(text, out GeneratedConstraintKind textKind))
                            {
                                string canonical = FormatCanonicalGeneratedConstraintName(text, textKind, indexOrdinals, relOrdinals, checkOrdinals);
                                o["text"] = canonical;
                                if (o.ContainsKey("byteLength"))
                                {
                                    o["byteLength"] = canonical.Length * 2;
                                }
                                replaced++;
                                return;
                            }
                            if (string.Equals(parentPropertyName, "description", StringComparison.Ordinal)
                                && TryCanonicalizeCheckViolationDescriptionText(text, checkOrdinals, out string canonicalDescText))
                            {
                                o["text"] = canonicalDescText;
                                if (o.ContainsKey("byteLength"))
                                {
                                    o["byteLength"] = canonicalDescText.Length * 2;
                                }
                                replaced++;
                                return;
                            }
                        }
                    }
                    foreach (KeyValuePair<string, JsonNode?> p in o.ToArray())
                    {
                        Visit(p.Value, p.Key);
                    }
                    break;
                case JsonArray a:
                    for (int i = 0; i < a.Count; i++)
                    {
                        Visit(a[i], null);
                    }
                    break;
            }
        }

        for (int i = 0; i < nodes.Length; i++)
        {
            Visit(nodes[i], null);
        }
        return replaced;
    }

    private enum GeneratedConstraintKind : byte
    {
        Index,
        Relation,
        Check,
    }

    private static string FormatCanonicalGeneratedConstraintName(
        string rawName,
        GeneratedConstraintKind kind,
        Dictionary<string, int> indexOrdinals,
        Dictionary<string, int> relOrdinals,
        Dictionary<string, int> checkOrdinals)
    {
        Dictionary<string, int> map = kind switch
        {
            GeneratedConstraintKind.Relation => relOrdinals,
            GeneratedConstraintKind.Check => checkOrdinals,
            _ => indexOrdinals,
        };
        if (!map.TryGetValue(rawName, out int ordinal))
        {
            ordinal = map.Count + 1;
            map[rawName] = ordinal;
        }
        string prefix = kind switch
        {
            GeneratedConstraintKind.Relation => "Rel",
            GeneratedConstraintKind.Check => "Check",
            _ => "Index",
        };
        return string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{prefix}_<generated#{ordinal}>");
    }

    private static bool TryDecodeGeneratedConstraintNameHex(string rawHex, out string name, out GeneratedConstraintKind kind)
    {
        name = "";
        kind = GeneratedConstraintKind.Index;
        // 24 UTF-16LE chars (48 bytes = 96 hex chars) for Index_<8HEX>_<4HEX>_<4HEX> or Check_<8HEX>_<4HEX>_<4HEX>,
        // or 22 UTF-16LE chars (44 bytes = 88 hex chars) for Rel_<8HEX>_<4HEX>_<4HEX>.
        if (rawHex.Length is not (96 or 88))
        {
            return false;
        }
        byte[] bytes;
        try
        {
            bytes = Convert.FromHexString(rawHex);
        }
        catch (FormatException)
        {
            return false;
        }
        string decoded = Encoding.Unicode.GetString(bytes);
        if (!TryClassifyGeneratedConstraintName(decoded, out kind))
        {
            return false;
        }
        name = decoded;
        return true;
    }

    private static bool TryClassifyGeneratedConstraintName(string name, out GeneratedConstraintKind kind)
    {
        if (NativeImageComparison.IsGeneratedUnnamedPrimaryKeyName(name) && HasOnlyUppercaseHex(name, 6, 14, 19))
        {
            kind = GeneratedConstraintKind.Index;
            return true;
        }
        if (NativeImageComparison.IsGeneratedUnnamedForeignKeyName(name) && HasOnlyUppercaseHex(name, 4, 12, 17))
        {
            kind = GeneratedConstraintKind.Relation;
            return true;
        }
        if (NativeImageComparison.IsGeneratedUnnamedCheckConstraintName(name))
        {
            kind = GeneratedConstraintKind.Check;
            return true;
        }
        kind = GeneratedConstraintKind.Index;
        return false;
    }

    private const string CheckViolationDescriptionPrefix = "One or more values are prohibited by the validation rule '";
    private const string CheckViolationDescriptionMiddle = "' set for '";
    private const string CheckViolationDescriptionSuffix = "'. Enter a value that the expression for this field can accept.";

    private static bool TryCanonicalizeCheckViolationDescriptionHex(
        string rawHex,
        Dictionary<string, int> checkOrdinals,
        out string canonicalDescription)
    {
        canonicalDescription = "";
        if ((rawHex.Length & 3) != 0 || rawHex.Length < (CheckViolationDescriptionPrefix.Length + 24 + CheckViolationDescriptionMiddle.Length + 1 + CheckViolationDescriptionSuffix.Length) * 4)
        {
            return false;
        }
        byte[] bytes;
        try
        {
            bytes = Convert.FromHexString(rawHex);
        }
        catch (FormatException)
        {
            return false;
        }
        return TryCanonicalizeCheckViolationDescriptionText(Encoding.Unicode.GetString(bytes), checkOrdinals, out canonicalDescription);
    }

    private static bool TryCanonicalizeCheckViolationDescriptionText(
        string text,
        Dictionary<string, int> checkOrdinals,
        out string canonicalDescription)
    {
        canonicalDescription = "";
        if (!text.StartsWith(CheckViolationDescriptionPrefix, StringComparison.Ordinal)
            || !text.EndsWith(CheckViolationDescriptionSuffix, StringComparison.Ordinal))
        {
            return false;
        }
        int nameStart = CheckViolationDescriptionPrefix.Length;
        int nameEnd = nameStart + 24;
        if (text.Length <= nameEnd + CheckViolationDescriptionMiddle.Length + CheckViolationDescriptionSuffix.Length)
        {
            return false;
        }
        if (!text.AsSpan(nameEnd).StartsWith(CheckViolationDescriptionMiddle, StringComparison.Ordinal))
        {
            return false;
        }
        string rawName = text[nameStart..nameEnd];
        if (!NativeImageComparison.IsGeneratedUnnamedCheckConstraintName(rawName))
        {
            return false;
        }
        string canonical = FormatCanonicalGeneratedConstraintOrdinal(rawName, "Check", checkOrdinals);
        canonicalDescription = string.Concat(text.AsSpan(0, nameStart), canonical, text.AsSpan(nameEnd));
        return true;
    }

    private static string FormatCanonicalGeneratedConstraintOrdinal(
        string rawName,
        string prefix,
        Dictionary<string, int> ordinals)
    {
        if (!ordinals.TryGetValue(rawName, out int ordinal))
        {
            ordinal = ordinals.Count + 1;
            ordinals[rawName] = ordinal;
        }
        return string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{prefix}_<generated#{ordinal}>");
    }

    private static bool HasOnlyUppercaseHex(string name, int start, int sep1, int sep2)
    {
        for (int i = start; i < name.Length; i++)
        {
            if (i == sep1 || i == sep2)
            {
                continue;
            }
            char c = name[i];
            if (!((c >= '0' && c <= '9') || (c >= 'A' && c <= 'F')))
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsLegacyComArrayRefusal(string text, int elementVt, int dimensions, long elementCount) =>
        string.Equals(
            text,
            $"SAFEARRAY of VARTYPE {elementVt} with {dimensions} dimension(s) and {elementCount} element(s) is not captured element-wise.",
            StringComparison.Ordinal);

    private static bool AreAllCleanComInterfaceElements(JsonArray elements, int expectedElementVt)
    {
        foreach (JsonNode? elem in elements)
        {
            if (elem is not JsonObject elemObj
                || elemObj["unsupported"] is not null
                || elemObj["vt"] is not JsonValue vtVal
                || !vtVal.TryGetValue(out int vt)
                || vt != expectedElementVt)
            {
                return false;
            }
        }
        return true;
    }

    private static bool ContainsDirectory(string s, string backslash, string forward) =>
        backslash.Length > 0 && (s.Contains(backslash, StringComparison.OrdinalIgnoreCase)
            || (forward != backslash && s.Contains(forward, StringComparison.OrdinalIgnoreCase)));

    private static string Replace(string s, string backslash, string forward)
    {
        if (backslash.Length == 0)
        {
            return s;
        }
        string replaced = s.Replace(backslash, "<attempt>", StringComparison.OrdinalIgnoreCase);
        return forward == backslash ? replaced : replaced.Replace(forward, "<attempt>", StringComparison.OrdinalIgnoreCase);
    }

    private sealed record PathDifference(string Path, string Expected, string Actual);

    private static PathDifference? FirstDifference(JsonNode? expected, JsonNode? actual, string path)
    {
        switch (expected, actual)
        {
            case (null, null):
                return null;
            case (JsonObject e, JsonObject a):
                foreach (string key in e.Select(p => p.Key).Union(a.Select(p => p.Key)))
                {
                    if (FirstDifference(e[key], a[key], path + "." + key) is { } d)
                    {
                        return d;
                    }
                }
                return null;
            case (JsonArray e, JsonArray a):
                for (int i = 0; i < Math.Max(e.Count, a.Count); i++)
                {
                    if (FirstDifference(i < e.Count ? e[i] : null, i < a.Count ? a[i] : null, $"{path}[{i}]") is { } d)
                    {
                        return d;
                    }
                }
                return null;
            default:
                string x = expected?.ToJsonString() ?? "(absent)";
                string y = actual?.ToJsonString() ?? "(absent)";
                return x == y ? null : new PathDifference(path, Clip(x), Clip(y));
        }
    }

    private static bool TrySpliceAttemptBytes(string rawHex, string backslash, string forward, out byte[] spliced)
    {
        spliced = [];
        if (backslash.Length == 0 || rawHex.Length < 2 || (rawHex.Length & 1) != 0)
        {
            return false;
        }
        byte[] raw;
        try
        {
            raw = Convert.FromHexString(rawHex);
        }
        catch (FormatException)
        {
            return false;
        }

        int charCount = raw.Length / 2;
        if (charCount == 0)
        {
            return false;
        }
        char[] units = new char[charCount];
        for (int i = 0; i < charCount; i++)
        {
            units[i] = (char)BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(i * 2, 2));
        }
        string rawText = new(units);
        if (!ContainsDirectory(rawText, backslash, forward))
        {
            return false;
        }

        string replaced = Replace(rawText, backslash, forward);
        bool hasOddByte = (raw.Length & 1) != 0;
        byte[] result = new byte[(replaced.Length * 2) + (hasOddByte ? 1 : 0)];
        for (int i = 0; i < replaced.Length; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(i * 2, 2), replaced[i]);
        }
        if (hasOddByte)
        {
            result[^1] = raw[^1];
        }
        spliced = result;
        return true;
    }

    /// <summary>
    /// Normalize only ephemeral OS process ID digits inside <c>suspend</c>/<c>kill</c> <see cref="SyncEvent.Name"/>
    /// strings emitted by <c>CalcDb.Oracle.Worker</c> (<c>evidence/r-q2-cat-txn-lock/ex-race-suspend-opener-mid-open-5ms</c>
    /// and <c>25ms</c>, participant <c>b:4</c>), preserving participant labels, delays, thread counts, failure counts,
    /// outcomes, and exit codes.
    /// </summary>
    internal static string NormalizeSyncEventPid(string name) =>
        SyncEventPidPattern().Replace(name, "<pid>");

    [System.Text.RegularExpressions.GeneratedRegex(
        @"(?<=of process )\d+(?= suspended)|(?<=: process )\d+(?= had already exited)|(?<=refused: process )\d+(?= is not this attempt's worker)|(?<=TerminateProcess\()\d+(?=\) )|(?<=Process with an Id of )\d+(?= is not running\.)",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex SyncEventPidPattern();
}